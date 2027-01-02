using Microsoft.Win32.SafeHandles;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Framework.Utilities;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Media.Imaging;

namespace SimpleFileExplorer.Framework.Services;

internal readonly record struct ThumbnailPackKey(ulong KeyHash, ulong LengthMix) {
	public override int GetHashCode() => (int)(KeyHash ^ (KeyHash >> 32) ^ (LengthMix * 0x9E3779B1U));
}

internal readonly record struct ThumbnailPackEntry(
	ushort PackId,
	byte PayloadFormat,
	byte Flags,
	uint PayloadOffset,
	int PayloadLength,
	int DecodedEdgePx,
	int NaturalWidth,
	int NaturalHeight
);

/// <summary>
/// 集中式分卷连续包（<c>thumbpack_XXXX.pak</c>）+ 内存常驻哈希索引（<c>thumbpack.idx</c> + <c>thumbpack.jnl</c>）存储引擎：
/// 1. 读路径使用 <see cref="RandomAccess.Read(SafeFileHandle, Span{byte}, long)"/> 按偏移无锁并发定位读取，消除几十万个独立小文件的 <c>CreateFile</c> / <c>File.Exists</c> 开销；
/// 2. 存在性判定与原图宽高查询 100% 走内存哈希表（零系统调用、零 GC 分配），30 万+ 条目重启瞬间就绪；
/// 3. 写路径采用自描述 <c>.pak</c> 记录头 + 追加式 <c>.jnl</c> 日志 + 原子 <c>.idx</c> 快照，断电或调试强退零损坏；
/// 4. 内置低优先级后台归并器，自动将旧版散落的 <c>00..FF\*.sfet</c> 原地免重编码吸纳进 <c>.pak</c> 并清理空分片目录。
/// </summary>
internal sealed class ThumbnailPackStore : IDisposable {
	// "SFPK" = 0x4B504653, "SFPR" = 0x52504653, "SFIX" = 0x58494653, "SJNL" = 0x4C4E4A53
	private const uint PackFileMagic = 0x4B504653U;
	private const uint PackRecordMagic = 0x52504653U;
	private const uint IndexFileMagic = 0x58494653U;
	private const uint JournalFileMagic = 0x4C4E4A53U;
	private const int FormatVersion = 1;

	private const int PackFileHeaderSize = 16;
	private const int PackRecordHeaderSize = 36;
	private const int IndexFileHeaderSize = 32;
	private const int JournalFileHeaderSize = 16;
	private const int IndexRecordSize = 40;

	private const uint LegacySfetMagic = 0x54454653U;
	private const int LegacySfetVersion = 1;
	private const int LegacySfetHeaderSize = 24;

	internal const byte EntryFlagNone = 0;
	internal const byte EntryFlagLegacyBucket = 1;
	internal const byte EntryFlagUnreadable = 2;

	public const long DefaultMaxPackFileBytes = 512L * 1024L * 1024L;
	private const long HardMaxPackFileBytes = 3584L * 1024L * 1024L;
	private const int JournalCheckpointThreshold = 16384;
	private const int CompactionBatchSize = 256;
	private const int MaxPayloadBytes = 16 * 1024 * 1024;

	// 按用户实盘分布优先探测 768 与 384，使旧版分桶键首次探测命中率最大化
	private static readonly int[] LegacyBucketsProbeOrder = [768, 384, 512, 256, 1024];

	private readonly string rootDirectory;
	private readonly long maxPackFileBytes;
	private readonly ReaderWriterLockSlim indexRwLock = new(LockRecursionPolicy.NoRecursion);
	private readonly object writeGate = new();
	private readonly ReaderWriterLockSlim ioRwLock = new(LockRecursionPolicy.NoRecursion);
	private volatile bool rootDirEnsured;

	private readonly Dictionary<ThumbnailPackKey, ThumbnailPackEntry> indexMap = new(4096);
	private readonly ConcurrentDictionary<ushort, SafeFileHandle> readHandles = new();
	private readonly Dictionary<ushort, long> knownPackFileLengths = new();

	private FileStream? activePackWriteStream;
	private ushort activePackId;
	private long activePackLength;

	private FileStream? journalWriteStream;
	private int journalEntriesSinceCheckpoint;
	private int dirtyFlushPending;
	private Timer? periodicFlushTimer;

	private int legacyBucketEntryCount;
	private int unreadableEntryCount;
	private volatile bool hasPendingLegacySfetFiles;
	private volatile bool isDisposed;

	private CancellationTokenSource? compactionCts;
	private int compactionRunning;

	public string RootDirectory => rootDirectory;

	public bool HasPendingLegacySfetFiles => hasPendingLegacySfetFiles;

	public ThumbnailPackStore(string cacheRootDirectory, long maxPackBytes = DefaultMaxPackFileBytes, bool autoStartCompaction = true) {
		rootDirectory = cacheRootDirectory;
		maxPackFileBytes = Math.Clamp(maxPackBytes, 32L * 1024L, HardMaxPackFileBytes);

		InitializeFromDisk();

		periodicFlushTimer = new Timer(OnPeriodicFlushTick, null, Timeout.Infinite, Timeout.Infinite);

		if (autoStartCompaction && hasPendingLegacySfetFiles) {
			StartBackgroundLegacyCompactionIfNeeded();
		}
	}

	public int EntryCount {
		get {
			if (isDisposed) {
				return 0;
			}
			try {
				indexRwLock.EnterReadLock();
				try {
					return Math.Max(0, indexMap.Count - unreadableEntryCount);
				} finally {
					indexRwLock.ExitReadLock();
				}
			} catch (ObjectDisposedException) {
				return 0;
			}
		}
	}

	public bool IsKnownUnreadable(string fullPath, long sizeBytes, long modifiedTicks) {
		if (isDisposed || string.IsNullOrEmpty(fullPath) || sizeBytes <= 0) {
			return false;
		}
		ThumbnailPackKey unifiedKey = ComputeKey(fullPath, sizeBytes, modifiedTicks, optionalBucketPx: 0);
		try {
			indexRwLock.EnterReadLock();
			try {
				return indexMap.TryGetValue(unifiedKey, out ThumbnailPackEntry entry)
					&& (entry.Flags & EntryFlagUnreadable) != 0;
			} finally {
				indexRwLock.ExitReadLock();
			}
		} catch (ObjectDisposedException) {
			return false;
		}
	}

	public static ThumbnailPackKey ComputeKey(string fullPath, long sizeBytes, long modifiedTicks, int optionalBucketPx = 0) {
		int maxChars = fullPath.Length + 64;
		char[]? rentedChars = null;
		byte[]? rentedUtf8 = null;
		try {
			Span<char> charBuf = maxChars <= 512
				? stackalloc char[512]
				: (rentedChars = ArrayPool<char>.Shared.Rent(maxChars));

			int pos = fullPath.AsSpan().ToUpperInvariant(charBuf);
			charBuf[pos++] = '|';
			_ = sizeBytes.TryFormat(charBuf[pos..], out int n1, provider: CultureInfo.InvariantCulture);
			pos += n1;
			charBuf[pos++] = '|';
			_ = modifiedTicks.TryFormat(charBuf[pos..], out int n2, provider: CultureInfo.InvariantCulture);
			pos += n2;

			if (optionalBucketPx > 0) {
				charBuf[pos++] = '|';
				_ = optionalBucketPx.TryFormat(charBuf[pos..], out int n3, provider: CultureInfo.InvariantCulture);
				pos += n3;
			}

			int maxUtf8 = Encoding.UTF8.GetMaxByteCount(pos);
			Span<byte> utf8Buf = maxUtf8 <= 1024
				? stackalloc byte[1024]
				: (rentedUtf8 = ArrayPool<byte>.Shared.Rent(maxUtf8));

			int utf8Len = Encoding.UTF8.GetBytes(charBuf[..pos], utf8Buf);
			ulong keyHash = XxHash3Algorithm.HashToUInt64(utf8Buf[..utf8Len]);
			ulong lengthMix = (ulong)sizeBytes ^ ((ulong)modifiedTicks * 0x9E3779B185EBCA87UL);
			return new ThumbnailPackKey(keyHash, lengthMix);
		} finally {
			if (rentedChars is not null) {
				ArrayPool<char>.Shared.Return(rentedChars);
			}
			if (rentedUtf8 is not null) {
				ArrayPool<byte>.Shared.Return(rentedUtf8);
			}
		}
	}

	public bool ContainsSatisfying(string fullPath, long sizeBytes, long modifiedTicks, int minBucketPx) =>
		TryLookupBestEntry(fullPath, sizeBytes, modifiedTicks, minBucketPx, out _);

	public bool TryLookupDimensions(string fullPath, long sizeBytes, long modifiedTicks, out int naturalWidth, out int naturalHeight) {
		naturalWidth = 0;
		naturalHeight = 0;
		if (isDisposed || string.IsNullOrEmpty(fullPath) || sizeBytes <= 0) {
			return false;
		}

		ThumbnailPackKey unifiedKey = ComputeKey(fullPath, sizeBytes, modifiedTicks, optionalBucketPx: 0);
		bool hasLegacy;
		try {
			indexRwLock.EnterReadLock();
			try {
				if (indexMap.TryGetValue(unifiedKey, out ThumbnailPackEntry entry) && entry.NaturalWidth > 0 && entry.NaturalHeight > 0) {
					naturalWidth = entry.NaturalWidth;
					naturalHeight = entry.NaturalHeight;
					return true;
				}
				hasLegacy = legacyBucketEntryCount > 0;
			} finally {
				indexRwLock.ExitReadLock();
			}
		} catch (ObjectDisposedException) {
			return false;
		}

		if (!hasLegacy) {
			return false;
		}

		Span<ThumbnailPackKey> legacyKeys = stackalloc ThumbnailPackKey[LegacyBucketsProbeOrder.Length];
		for (int i = 0; i < LegacyBucketsProbeOrder.Length; i++) {
			legacyKeys[i] = ComputeKey(fullPath, sizeBytes, modifiedTicks, LegacyBucketsProbeOrder[i]);
		}

		try {
			indexRwLock.EnterReadLock();
			try {
				for (int i = 0; i < legacyKeys.Length; i++) {
					if (indexMap.TryGetValue(legacyKeys[i], out ThumbnailPackEntry legacyEntry)
						&& legacyEntry.NaturalWidth > 0
						&& legacyEntry.NaturalHeight > 0) {
						naturalWidth = legacyEntry.NaturalWidth;
						naturalHeight = legacyEntry.NaturalHeight;
						return true;
					}
				}
			} finally {
				indexRwLock.ExitReadLock();
			}
		} catch (ObjectDisposedException) {
			return false;
		}

		return false;
	}

	private bool TryLookupBestEntry(
		string fullPath,
		long sizeBytes,
		long modifiedTicks,
		int minBucketPx,
		out ThumbnailPackEntry foundEntry
	) {
		foundEntry = default;
		if (isDisposed) {
			return false;
		}

		ThumbnailPackKey unifiedKey = ComputeKey(fullPath, sizeBytes, modifiedTicks, optionalBucketPx: 0);
		bool hasLegacyEntries;
		try {
			indexRwLock.EnterReadLock();
			try {
				if (indexMap.TryGetValue(unifiedKey, out ThumbnailPackEntry unified) && IsSatisfyingEntry(in unified, minBucketPx)) {
					foundEntry = unified;
					return true;
				}
				hasLegacyEntries = legacyBucketEntryCount > 0;
			} finally {
				indexRwLock.ExitReadLock();
			}
		} catch (ObjectDisposedException) {
			return false;
		}

		if (hasLegacyEntries) {
			Span<ThumbnailPackKey> legacyKeys = stackalloc ThumbnailPackKey[LegacyBucketsProbeOrder.Length];
			int candidateCount = 0;
			for (int i = 0; i < LegacyBucketsProbeOrder.Length; i++) {
				int bucket = LegacyBucketsProbeOrder[i];
				if (bucket < minBucketPx) {
					continue;
				}
				legacyKeys[candidateCount++] = ComputeKey(fullPath, sizeBytes, modifiedTicks, bucket);
			}

			if (candidateCount > 0) {
				try {
					indexRwLock.EnterReadLock();
					try {
						for (int i = 0; i < candidateCount; i++) {
							if (indexMap.TryGetValue(legacyKeys[i], out ThumbnailPackEntry legacy) && IsSatisfyingEntry(in legacy, minBucketPx)) {
								foundEntry = legacy;
								return true;
							}
						}
					} finally {
						indexRwLock.ExitReadLock();
					}
				} catch (ObjectDisposedException) {
					return false;
				}
			}
		}

		return false;
	}

	private static bool IsSatisfyingEntry(in ThumbnailPackEntry entry, int minBucketPx) {
		if ((entry.Flags & EntryFlagUnreadable) != 0) {
			return true;
		}
		if (entry.PayloadLength <= 0) {
			return false;
		}
		if (entry.DecodedEdgePx >= minBucketPx) {
			return true;
		}
		// 若原图本身小于请求分桶且已按原图满分辨率解码，同样视为完全满足
		return entry.NaturalWidth > 0
			&& entry.NaturalHeight > 0
			&& entry.DecodedEdgePx >= Math.Max(entry.NaturalWidth, entry.NaturalHeight);
	}

	public bool TryReadBestThumbnail(
		string fullPath,
		long sizeBytes,
		long modifiedTicks,
		int minBucketPx,
		out BitmapSource? bitmap,
		out int naturalWidth,
		out int naturalHeight,
		out int decodedEdgePx
	) {
		bitmap = null;
		naturalWidth = 0;
		naturalHeight = 0;
		decodedEdgePx = 0;

		if (!TryLookupBestEntry(fullPath, sizeBytes, modifiedTicks, minBucketPx, out ThumbnailPackEntry entry)) {
			return false;
		}

		if (entry.PayloadLength is <= 0 or > MaxPayloadBytes) {
			return false;
		}

		byte[] rented = ArrayPool<byte>.Shared.Rent(entry.PayloadLength);
		try {
			bool readSucceeded = false;
			ioRwLock.EnterReadLock();
			try {
				if (!isDisposed) {
					SafeFileHandle? handle = GetOrOpenReadHandleLocked(entry.PackId);
					if (handle is not null && !handle.IsClosed && !handle.IsInvalid) {
						Span<byte> targetSpan = rented.AsSpan(0, entry.PayloadLength);
						int totalRead = 0;
						while (totalRead < entry.PayloadLength) {
							int r = RandomAccess.Read(handle, targetSpan[totalRead..], (long)entry.PayloadOffset + totalRead);
							if (r <= 0) {
								break;
							}
							totalRead += r;
						}
						readSucceeded = totalRead == entry.PayloadLength;
					}
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				readSucceeded = false;
			} finally {
				ioRwLock.ExitReadLock();
			}

			if (!readSucceeded) {
				return false;
			}

			using MemoryStream payloadMs = new(rented, 0, entry.PayloadLength, writable: false);
			BitmapImage bmp = new();
			bmp.BeginInit();
			bmp.CacheOption = BitmapCacheOption.OnLoad;
			bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
			bmp.StreamSource = payloadMs;
			bmp.EndInit();
			bmp.Freeze();

			bitmap = bmp;
			naturalWidth = entry.NaturalWidth;
			naturalHeight = entry.NaturalHeight;
			decodedEdgePx = entry.DecodedEdgePx;
			return true;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		} finally {
			ArrayPool<byte>.Shared.Return(rented);
		}
	}

	private bool HasIndexEntryWithAtLeastEdge(ThumbnailPackKey key, int minDecodedEdgePx, bool requireNaturalDimensions = false) {
		try {
			indexRwLock.EnterReadLock();
			try {
				return indexMap.TryGetValue(key, out ThumbnailPackEntry existing)
					&& (existing.Flags & EntryFlagUnreadable) == 0
					&& existing.DecodedEdgePx >= minDecodedEdgePx
					&& (!requireNaturalDimensions || existing.NaturalWidth > 0);
			} finally {
				indexRwLock.ExitReadLock();
			}
		} catch (ObjectDisposedException) {
			return false;
		}
	}

	private bool HasRecordedTombstoneOrPayload(ThumbnailPackKey key) {
		try {
			indexRwLock.EnterReadLock();
			try {
				return indexMap.TryGetValue(key, out ThumbnailPackEntry existing)
					&& ((existing.Flags & EntryFlagUnreadable) != 0 || existing.PayloadLength > 0);
			} finally {
				indexRwLock.ExitReadLock();
			}
		} catch (ObjectDisposedException) {
			return false;
		}
	}

	private void EnsureRootDirectoryCreatedNoLock() {
		if (rootDirEnsured) {
			return;
		}
		_ = Directory.CreateDirectory(rootDirectory);
		rootDirEnsured = true;
	}

	public bool TryAppendPayload(
		ThumbnailPackKey key,
		ReadOnlySpan<byte> encodedPayload,
		byte payloadFormat,
		byte flags,
		int decodedEdgePx,
		int naturalWidth,
		int naturalHeight,
		bool flushImmediately = false
	) {
		if (isDisposed || encodedPayload.Length is <= 0 or > MaxPayloadBytes) {
			return false;
		}

		if (HasIndexEntryWithAtLeastEdge(key, decodedEdgePx)) {
			return true;
		}

		lock (writeGate) {
			if (isDisposed) {
				return false;
			}

			if (HasIndexEntryWithAtLeastEdge(key, decodedEdgePx)) {
				return true;
			}

			try {
				ThumbnailPackEntry writtenEntry = WriteSingleRecordCoreNoLock(
					key,
					encodedPayload,
					payloadFormat,
					flags,
					decodedEdgePx,
					naturalWidth,
					naturalHeight
				);

				UpsertIndexMemoryEntry(key, writtenEntry);
				AppendJournalRecordNoLock(key, in writtenEntry);

				if (flushImmediately || journalEntriesSinceCheckpoint >= JournalCheckpointThreshold) {
					FlushStreamsAndMaybeCheckpointNoLock(forceCheckpoint: journalEntriesSinceCheckpoint >= JournalCheckpointThreshold);
				} else {
					ScheduleDeferredFlushNoLock();
				}
				return true;
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				return false;
			}
		}
	}

	public bool TryRecordUnreadable(ThumbnailPackKey key, int naturalWidth = 0, int naturalHeight = 0, bool flushImmediately = false) {
		if (isDisposed) {
			return false;
		}

		if (HasRecordedTombstoneOrPayload(key)) {
			return true;
		}

		lock (writeGate) {
			if (isDisposed) {
				return false;
			}

			if (HasRecordedTombstoneOrPayload(key)) {
				return true;
			}

			try {
				ThumbnailPackEntry tombstone = new(
					PackId: 0,
					PayloadFormat: 0,
					Flags: EntryFlagUnreadable,
					PayloadOffset: 0,
					PayloadLength: 0,
					DecodedEdgePx: ushort.MaxValue,
					NaturalWidth: naturalWidth,
					NaturalHeight: naturalHeight
				);
				UpsertIndexMemoryEntry(key, in tombstone);
				AppendJournalRecordNoLock(key, in tombstone);

				if (flushImmediately || journalEntriesSinceCheckpoint >= JournalCheckpointThreshold) {
					FlushStreamsAndMaybeCheckpointNoLock(forceCheckpoint: journalEntriesSinceCheckpoint >= JournalCheckpointThreshold);
				} else {
					ScheduleDeferredFlushNoLock();
				}
				return true;
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				return false;
			}
		}
	}

	private void UpsertIndexMemoryEntry(ThumbnailPackKey key, in ThumbnailPackEntry entry) {
		indexRwLock.EnterWriteLock();
		try {
			bool hadExisting = indexMap.TryGetValue(key, out ThumbnailPackEntry prev);
			if (hadExisting) {
				if ((prev.Flags & EntryFlagLegacyBucket) != 0) {
					legacyBucketEntryCount = Math.Max(0, legacyBucketEntryCount - 1);
				}
				if ((prev.Flags & EntryFlagUnreadable) != 0) {
					unreadableEntryCount = Math.Max(0, unreadableEntryCount - 1);
				}
			}

			if ((entry.Flags & EntryFlagLegacyBucket) != 0) {
				legacyBucketEntryCount++;
			}
			if ((entry.Flags & EntryFlagUnreadable) != 0) {
				unreadableEntryCount++;
			}
			indexMap[key] = entry;
		} finally {
			indexRwLock.ExitWriteLock();
		}
	}

	private ThumbnailPackEntry WriteSingleRecordCoreNoLock(
		ThumbnailPackKey key,
		ReadOnlySpan<byte> encodedPayload,
		byte payloadFormat,
		byte flags,
		int decodedEdgePx,
		int naturalWidth,
		int naturalHeight
	) {
		EnsureRootDirectoryCreatedNoLock();

		long neededBytes = PackRecordHeaderSize + encodedPayload.Length;
		if (activePackWriteStream is not null
			&& ((activePackLength >= maxPackFileBytes && activePackLength > PackFileHeaderSize)
				|| (activePackLength + neededBytes > HardMaxPackFileBytes))) {
			activePackWriteStream.Flush();
			activePackWriteStream.Dispose();
			activePackWriteStream = null;
			activePackId++;
			activePackLength = 0;
		}

		FileStream packFs = EnsureActivePackWriteStreamNoLock();
		long recordStart = activePackLength;
		uint payloadOffset = checked((uint)(recordStart + PackRecordHeaderSize));
		ushort clampedEdge = (ushort)Math.Clamp(decodedEdgePx, 1, ushort.MaxValue);

		Span<byte> recHdr = stackalloc byte[PackRecordHeaderSize];
		recHdr.Clear();
		BinaryPrimitives.WriteUInt32LittleEndian(recHdr[..4], PackRecordMagic);
		BinaryPrimitives.WriteUInt64LittleEndian(recHdr.Slice(4, 8), key.KeyHash);
		BinaryPrimitives.WriteUInt64LittleEndian(recHdr.Slice(12, 8), key.LengthMix);
		BinaryPrimitives.WriteInt32LittleEndian(recHdr.Slice(20, 4), encodedPayload.Length);
		BinaryPrimitives.WriteUInt16LittleEndian(recHdr.Slice(24, 2), clampedEdge);
		recHdr[26] = payloadFormat;
		recHdr[27] = flags;
		BinaryPrimitives.WriteInt32LittleEndian(recHdr.Slice(28, 4), naturalWidth);
		BinaryPrimitives.WriteInt32LittleEndian(recHdr.Slice(32, 4), naturalHeight);

		packFs.Write(recHdr);
		packFs.Write(encodedPayload);
		activePackLength += neededBytes;
		knownPackFileLengths[activePackId] = activePackLength;

		return new ThumbnailPackEntry(
			PackId: activePackId,
			PayloadFormat: payloadFormat,
			Flags: flags,
			PayloadOffset: payloadOffset,
			PayloadLength: encodedPayload.Length,
			DecodedEdgePx: decodedEdgePx,
			NaturalWidth: naturalWidth,
			NaturalHeight: naturalHeight
		);
	}

	private FileStream EnsureActivePackWriteStreamNoLock() {
		if (activePackWriteStream is not null) {
			return activePackWriteStream;
		}

		EnsureRootDirectoryCreatedNoLock();
		string packPath = BuildPackFilePath(activePackId);
		FileStream fs = new(
			packPath,
			FileMode.OpenOrCreate,
			FileAccess.ReadWrite,
			FileShare.ReadWrite | FileShare.Delete,
			bufferSize: 65536
		);

		if (fs.Length < PackFileHeaderSize) {
			fs.SetLength(0);
			Span<byte> hdr = stackalloc byte[PackFileHeaderSize];
			hdr.Clear();
			BinaryPrimitives.WriteUInt32LittleEndian(hdr[..4], PackFileMagic);
			BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(4, 4), FormatVersion);
			BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(8, 2), activePackId);
			fs.Write(hdr);
			fs.Flush();
			activePackLength = PackFileHeaderSize;
		} else {
			fs.Seek(0, SeekOrigin.End);
			activePackLength = fs.Position;
		}

		knownPackFileLengths[activePackId] = activePackLength;
		activePackWriteStream = fs;
		return fs;
	}

	private void AppendJournalRecordNoLock(ThumbnailPackKey key, in ThumbnailPackEntry entry) {
		FileStream jnl = EnsureJournalWriteStreamNoLock();
		Span<byte> rec = stackalloc byte[IndexRecordSize];
		WriteIndexRecordToSpan(key, in entry, rec);
		jnl.Write(rec);
		journalEntriesSinceCheckpoint++;
	}

	private FileStream EnsureJournalWriteStreamNoLock() {
		if (journalWriteStream is not null) {
			return journalWriteStream;
		}

		EnsureRootDirectoryCreatedNoLock();
		string jnlPath = BuildJournalFilePath();
		FileStream fs = new(
			jnlPath,
			FileMode.OpenOrCreate,
			FileAccess.ReadWrite,
			FileShare.ReadWrite | FileShare.Delete,
			bufferSize: 16384
		);

		if (fs.Length < JournalFileHeaderSize) {
			fs.SetLength(0);
			Span<byte> hdr = stackalloc byte[JournalFileHeaderSize];
			hdr.Clear();
			BinaryPrimitives.WriteUInt32LittleEndian(hdr[..4], JournalFileMagic);
			BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(4, 4), FormatVersion);
			fs.Write(hdr);
		} else {
			fs.Seek(0, SeekOrigin.End);
		}

		journalWriteStream = fs;
		return fs;
	}

	private void ScheduleDeferredFlushNoLock() {
		if (Interlocked.CompareExchange(ref dirtyFlushPending, 1, 0) == 0) {
			try {
				_ = periodicFlushTimer?.Change(dueTime: 450, period: Timeout.Infinite);
			} catch (ObjectDisposedException) {
			}
		}
	}

	private void OnPeriodicFlushTick(object? state) {
		_ = Interlocked.Exchange(ref dirtyFlushPending, 0);
		if (isDisposed) {
			return;
		}
		lock (writeGate) {
			if (isDisposed) {
				return;
			}
			try {
				FlushStreamsAndMaybeCheckpointNoLock(forceCheckpoint: journalEntriesSinceCheckpoint >= JournalCheckpointThreshold);
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
	}

	private void FlushStreamsAndMaybeCheckpointNoLock(bool forceCheckpoint) {
		activePackWriteStream?.Flush();
		journalWriteStream?.Flush();

		if (forceCheckpoint && journalEntriesSinceCheckpoint > 0) {
			WriteIndexSnapshotCheckpointNoLock();
		}
	}

	public void FlushAndReleaseHandles(bool forceCheckpoint = false) {
		lock (writeGate) {
			try {
				FlushStreamsAndMaybeCheckpointNoLock(forceCheckpoint);
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}

			ioRwLock.EnterWriteLock();
			try {
				CloseAllFileHandlesCoreNoLock();
			} finally {
				ioRwLock.ExitWriteLock();
			}
		}
	}

	internal void SimulateUngracefulCloseWithoutCheckpointForTesting() {
		if (isDisposed) {
			return;
		}
		isDisposed = true;

		try {
			periodicFlushTimer?.Dispose();
			periodicFlushTimer = null;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		StopCompactionAndWait();

		lock (writeGate) {
			try {
				activePackWriteStream?.Flush();
				journalWriteStream?.Flush();
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}

			ioRwLock.EnterWriteLock();
			try {
				CloseAllFileHandlesCoreNoLock();
			} finally {
				ioRwLock.ExitWriteLock();
			}
		}

		ioRwLock.Dispose();
		indexRwLock.Dispose();
	}

	private void CloseAllFileHandlesCoreNoLock() {
		try {
			activePackWriteStream?.Flush();
			activePackWriteStream?.Dispose();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		} finally {
			activePackWriteStream = null;
		}

		try {
			journalWriteStream?.Flush();
			journalWriteStream?.Dispose();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		} finally {
			journalWriteStream = null;
		}

		foreach (KeyValuePair<ushort, SafeFileHandle> kvp in readHandles) {
			try {
				kvp.Value.Dispose();
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
		readHandles.Clear();
	}

	private SafeFileHandle? GetOrOpenReadHandleLocked(ushort packId) {
		if (readHandles.TryGetValue(packId, out SafeFileHandle? existing) && !existing.IsClosed && !existing.IsInvalid) {
			return existing;
		}

		string packPath = BuildPackFilePath(packId);
		if (!File.Exists(packPath)) {
			return null;
		}

		SafeFileHandle opened = File.OpenHandle(
			packPath,
			FileMode.Open,
			FileAccess.Read,
			FileShare.ReadWrite | FileShare.Delete,
			FileOptions.RandomAccess
		);
		if (readHandles.TryAdd(packId, opened)) {
			return opened;
		}
		opened.Dispose();
		return readHandles.TryGetValue(packId, out SafeFileHandle? winner) ? winner : null;
	}

	private void InitializeFromDisk() {
		if (!Directory.Exists(rootDirectory)) {
			activePackId = 0;
			hasPendingLegacySfetFiles = false;
			return;
		}

		ScanExistingPackFilesOnDisk(out ushort maxFoundPackId, out bool anyPackFilesExist);
		bool loadedIdx = TryLoadIndexSnapshot(out ushort idxActivePackId, out bool idxCompactionDone);
		if (!loadedIdx && anyPackFilesExist) {
			// 自愈恢复：若索引文件缺失或损坏，直接顺序扫描所有 .pak 内的 36B 自描述记录头重建内存索引
			RebuildIndexFromExistingPackFiles();
			activePackId = maxFoundPackId;
			idxCompactionDone = false;
		} else {
			activePackId = Math.Max(idxActivePackId, maxFoundPackId);
		}

		if (knownPackFileLengths.TryGetValue(activePackId, out long curLen)) {
			activePackLength = curLen;
		}

		int replayed = ReplayJournalIfPresent();

		bool quickHasSfet = !idxCompactionDone || QuickDetectAnyLegacySfetOnDisk(rootDirectory);
		hasPendingLegacySfetFiles = quickHasSfet;

		if ((!loadedIdx && anyPackFilesExist) || replayed >= JournalCheckpointThreshold) {
			lock (writeGate) {
				WriteIndexSnapshotCheckpointNoLock();
			}
		}
	}

	private void ScanExistingPackFilesOnDisk(out ushort maxFoundPackId, out bool anyPackFilesExist) {
		maxFoundPackId = 0;
		anyPackFilesExist = false;
		knownPackFileLengths.Clear();

		try {
			foreach (string file in Directory.EnumerateFiles(rootDirectory, "thumbpack_*.pak", SearchOption.TopDirectoryOnly)) {
				ReadOnlySpan<char> stem = Path.GetFileNameWithoutExtension(file.AsSpan());
				if (stem.Length >= 11 && stem.StartsWith("thumbpack_", StringComparison.OrdinalIgnoreCase)) {
					if (ushort.TryParse(stem[10..], NumberStyles.None, CultureInfo.InvariantCulture, out ushort pid)) {
						FileInfo fi = new(file);
						if (fi.Exists && fi.Length >= PackFileHeaderSize) {
							knownPackFileLengths[pid] = fi.Length;
							anyPackFilesExist = true;
							if (pid > maxFoundPackId) {
								maxFoundPackId = pid;
							}
						}
					}
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private bool TryLoadIndexSnapshot(out ushort idxActivePackId, out bool compactionDone) {
		idxActivePackId = 0;
		compactionDone = false;

		string idxPath = BuildIndexFilePath();
		if (!File.Exists(idxPath)) {
			return false;
		}

		byte[]? rented = null;
		try {
			int fileLen;
			using (FileStream fs = new(
				idxPath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete,
				bufferSize: 65536,
				FileOptions.SequentialScan
			)) {
				if (fs.Length < IndexFileHeaderSize || fs.Length > 512L * 1024L * 1024L) {
					return false;
				}
				fileLen = (int)fs.Length;
				rented = ArrayPool<byte>.Shared.Rent(fileLen);
				int offset = 0;
				while (offset < fileLen) {
					int r = fs.Read(rented, offset, fileLen - offset);
					if (r <= 0) {
						break;
					}
					offset += r;
				}
				fileLen = offset;
			}

			if (fileLen < IndexFileHeaderSize) {
				return false;
			}

			ReadOnlySpan<byte> hdr = rented.AsSpan(0, IndexFileHeaderSize);
			if (BinaryPrimitives.ReadUInt32LittleEndian(hdr[..4]) != IndexFileMagic
				|| BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(4, 4)) != FormatVersion) {
				return false;
			}

			int expectedCount = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(8, 4));
			idxActivePackId = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(12, 2));
			compactionDone = hdr[14] == 1;

			if (expectedCount < 0 || IndexFileHeaderSize + ((long)expectedCount * IndexRecordSize) > fileLen) {
				return false;
			}

			indexRwLock.EnterWriteLock();
			try {
				indexMap.Clear();
				indexMap.EnsureCapacity(expectedCount + 256);
				legacyBucketEntryCount = 0;
				unreadableEntryCount = 0;

				int cursor = IndexFileHeaderSize;
				for (int i = 0; i < expectedCount; i++) {
					ReadOnlySpan<byte> rec = rented.AsSpan(cursor, IndexRecordSize);
					cursor += IndexRecordSize;
					ReadIndexRecordFromSpan(rec, out ThumbnailPackKey key, out ThumbnailPackEntry entry);
					if (IsEntryWithinKnownPackBounds(in entry)) {
						indexMap[key] = entry;
						if ((entry.Flags & EntryFlagLegacyBucket) != 0) {
							legacyBucketEntryCount++;
						}
						if ((entry.Flags & EntryFlagUnreadable) != 0) {
							unreadableEntryCount++;
						}
					}
				}
			} finally {
				indexRwLock.ExitWriteLock();
			}

			return true;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		} finally {
			if (rented is not null) {
				ArrayPool<byte>.Shared.Return(rented);
			}
		}
	}

	private int ReplayJournalIfPresent() {
		string jnlPath = BuildJournalFilePath();
		if (!File.Exists(jnlPath)) {
			return 0;
		}

		byte[]? rented = null;
		try {
			int fileLen;
			using (FileStream fs = new(
				jnlPath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete,
				bufferSize: 32768,
				FileOptions.SequentialScan
			)) {
				if (fs.Length <= JournalFileHeaderSize || fs.Length > 128L * 1024L * 1024L) {
					return 0;
				}
				fileLen = (int)fs.Length;
				rented = ArrayPool<byte>.Shared.Rent(fileLen);
				int offset = 0;
				while (offset < fileLen) {
					int r = fs.Read(rented, offset, fileLen - offset);
					if (r <= 0) {
						break;
					}
					offset += r;
				}
				fileLen = offset;
			}

			if (fileLen <= JournalFileHeaderSize) {
				return 0;
			}

			ReadOnlySpan<byte> hdr = rented.AsSpan(0, JournalFileHeaderSize);
			if (BinaryPrimitives.ReadUInt32LittleEndian(hdr[..4]) != JournalFileMagic
				|| BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(4, 4)) != FormatVersion) {
				return 0;
			}

			int validRecords = (fileLen - JournalFileHeaderSize) / IndexRecordSize;
			int applied = 0;
			int cursor = JournalFileHeaderSize;
			for (int i = 0; i < validRecords; i++) {
				ReadOnlySpan<byte> rec = rented.AsSpan(cursor, IndexRecordSize);
				cursor += IndexRecordSize;
				ReadIndexRecordFromSpan(rec, out ThumbnailPackKey key, out ThumbnailPackEntry entry);
				if (IsEntryWithinKnownPackBounds(in entry)) {
					UpsertIndexMemoryEntry(key, in entry);
					if (entry.PackId > activePackId) {
						activePackId = entry.PackId;
					}
					applied++;
				}
			}

			journalEntriesSinceCheckpoint = applied;
			return applied;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return 0;
		} finally {
			if (rented is not null) {
				ArrayPool<byte>.Shared.Return(rented);
			}
		}
	}

	private void RebuildIndexFromExistingPackFiles() {
		List<ushort> packIds = [.. knownPackFileLengths.Keys];
		packIds.Sort();

		Span<byte> fileHdr = stackalloc byte[PackFileHeaderSize];
		Span<byte> recHdr = stackalloc byte[PackRecordHeaderSize];

		for (int i = 0; i < packIds.Count; i++) {
			ushort packId = packIds[i];
			string packPath = BuildPackFilePath(packId);
			try {
				using FileStream fs = new(
					packPath,
					FileMode.Open,
					FileAccess.Read,
					FileShare.ReadWrite | FileShare.Delete,
					bufferSize: 65536,
					FileOptions.SequentialScan
				);
				if (fs.Length < PackFileHeaderSize) {
					continue;
				}
				if (ReadExact(fs, fileHdr) < PackFileHeaderSize
					|| BinaryPrimitives.ReadUInt32LittleEndian(fileHdr[..4]) != PackFileMagic
					|| BinaryPrimitives.ReadInt32LittleEndian(fileHdr.Slice(4, 4)) != FormatVersion) {
					continue;
				}

				long pos = PackFileHeaderSize;
				long fileLen = fs.Length;
				while (pos + PackRecordHeaderSize <= fileLen) {
					fs.Position = pos;
					if (ReadExact(fs, recHdr) < PackRecordHeaderSize) {
						break;
					}
					if (BinaryPrimitives.ReadUInt32LittleEndian(recHdr[..4]) != PackRecordMagic) {
						break;
					}
					ulong keyHash = BinaryPrimitives.ReadUInt64LittleEndian(recHdr.Slice(4, 8));
					ulong lengthMix = BinaryPrimitives.ReadUInt64LittleEndian(recHdr.Slice(12, 8));
					int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(recHdr.Slice(20, 4));
					ushort edgePx = BinaryPrimitives.ReadUInt16LittleEndian(recHdr.Slice(24, 2));
					byte payloadFmt = recHdr[26];
					byte flags = recHdr[27];
					int natW = BinaryPrimitives.ReadInt32LittleEndian(recHdr.Slice(28, 4));
					int natH = BinaryPrimitives.ReadInt32LittleEndian(recHdr.Slice(32, 4));

					long payloadStart = pos + PackRecordHeaderSize;
					if (payloadLen <= 0 || payloadLen > MaxPayloadBytes || payloadStart + payloadLen > fileLen) {
						break;
					}

					ThumbnailPackKey key = new(keyHash, lengthMix);
					ThumbnailPackEntry entry = new(
						PackId: packId,
						PayloadFormat: payloadFmt,
						Flags: flags,
						PayloadOffset: (uint)payloadStart,
						PayloadLength: payloadLen,
						DecodedEdgePx: edgePx,
						NaturalWidth: natW,
						NaturalHeight: natH
					);
					UpsertIndexMemoryEntry(key, in entry);
					pos = payloadStart + payloadLen;
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
	}

	private static int ReadExact(Stream stream, Span<byte> buffer) {
		int total = 0;
		while (total < buffer.Length) {
			int r = stream.Read(buffer[total..]);
			if (r <= 0) {
				break;
			}
			total += r;
		}
		return total;
	}

	private bool IsEntryWithinKnownPackBounds(in ThumbnailPackEntry entry) {
		if ((entry.Flags & EntryFlagUnreadable) != 0) {
			return entry.PayloadLength == 0;
		}
		if (entry.PayloadLength is <= 0 or > MaxPayloadBytes) {
			return false;
		}
		if (!knownPackFileLengths.TryGetValue(entry.PackId, out long packLen)) {
			return false;
		}
		return (long)entry.PayloadOffset + entry.PayloadLength <= packLen;
	}

	private void WriteIndexSnapshotCheckpointNoLock() {
		try {
			EnsureRootDirectoryCreatedNoLock();
			KeyValuePair<ThumbnailPackKey, ThumbnailPackEntry>[] snapshot;
			indexRwLock.EnterReadLock();
			try {
				snapshot = new KeyValuePair<ThumbnailPackKey, ThumbnailPackEntry>[indexMap.Count];
				int idx = 0;
				foreach (KeyValuePair<ThumbnailPackKey, ThumbnailPackEntry> kvp in indexMap) {
					snapshot[idx++] = kvp;
				}
			} finally {
				indexRwLock.ExitReadLock();
			}

			string idxPath = BuildIndexFilePath();
			string tmpPath = $"{idxPath}.{Environment.CurrentManagedThreadId}.{Guid.NewGuid():N}.tmp";

			try {
				using (FileStream fs = new(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536)) {
					Span<byte> hdr = stackalloc byte[IndexFileHeaderSize];
					hdr.Clear();
					BinaryPrimitives.WriteUInt32LittleEndian(hdr[..4], IndexFileMagic);
					BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(4, 4), FormatVersion);
					BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(8, 4), snapshot.Length);
					BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(12, 2), activePackId);
					hdr[14] = hasPendingLegacySfetFiles ? (byte)0 : (byte)1;
					fs.Write(hdr);

					Span<byte> rec = stackalloc byte[IndexRecordSize];
					for (int i = 0; i < snapshot.Length; i++) {
						WriteIndexRecordToSpan(snapshot[i].Key, snapshot[i].Value, rec);
						fs.Write(rec);
					}
					fs.Flush();
				}

				File.Move(tmpPath, idxPath, overwrite: true);
			} finally {
				if (File.Exists(tmpPath)) {
					try {
						File.Delete(tmpPath);
					} catch (Exception ex) {
						Debug.WriteLine(ex);
					}
				}
			}

			// 快照原子替换成功后重置增量日志
			if (journalWriteStream is not null) {
				journalWriteStream.SetLength(JournalFileHeaderSize);
				journalWriteStream.Seek(JournalFileHeaderSize, SeekOrigin.Begin);
				journalWriteStream.Flush();
			} else {
				string jnlPath = BuildJournalFilePath();
				if (File.Exists(jnlPath)) {
					try {
						File.Delete(jnlPath);
					} catch (Exception ex) {
						Debug.WriteLine(ex);
					}
				}
			}
			journalEntriesSinceCheckpoint = 0;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private static void WriteIndexRecordToSpan(ThumbnailPackKey key, in ThumbnailPackEntry entry, Span<byte> dst) {
		BinaryPrimitives.WriteUInt64LittleEndian(dst[..8], key.KeyHash);
		BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(8, 8), key.LengthMix);
		BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(16, 2), entry.PackId);
		dst[18] = entry.PayloadFormat;
		dst[19] = entry.Flags;
		BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(20, 4), entry.PayloadOffset);
		BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(24, 4), entry.PayloadLength);
		BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(28, 4), entry.DecodedEdgePx);
		BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(32, 4), entry.NaturalWidth);
		BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(36, 4), entry.NaturalHeight);
	}

	private static void ReadIndexRecordFromSpan(ReadOnlySpan<byte> src, out ThumbnailPackKey key, out ThumbnailPackEntry entry) {
		ulong keyHash = BinaryPrimitives.ReadUInt64LittleEndian(src[..8]);
		ulong lengthMix = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(8, 8));
		ushort packId = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(16, 2));
		byte payloadFmt = src[18];
		byte flags = src[19];
		uint payloadOffset = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(20, 4));
		int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(src.Slice(24, 4));
		int decodedEdge = BinaryPrimitives.ReadInt32LittleEndian(src.Slice(28, 4));
		int natW = BinaryPrimitives.ReadInt32LittleEndian(src.Slice(32, 4));
		int natH = BinaryPrimitives.ReadInt32LittleEndian(src.Slice(36, 4));

		key = new ThumbnailPackKey(keyHash, lengthMix);
		entry = new ThumbnailPackEntry(
			PackId: packId,
			PayloadFormat: payloadFmt,
			Flags: flags,
			PayloadOffset: payloadOffset,
			PayloadLength: payloadLen,
			DecodedEdgePx: decodedEdge,
			NaturalWidth: natW,
			NaturalHeight: natH
		);
	}

	public static bool QuickDetectAnyLegacySfetOnDisk(string directory) {
		if (!Directory.Exists(directory)) {
			return false;
		}
		try {
			foreach (string _ in Directory.EnumerateFiles(directory, "*.sfet", SearchOption.AllDirectories)) {
				return true;
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		return false;
	}

	public void NotifyExternalLegacySfetAdded(bool triggerCompaction = false) {
		hasPendingLegacySfetFiles = true;
		if (triggerCompaction) {
			StartBackgroundLegacyCompactionIfNeeded();
		}
	}

	public void StartBackgroundLegacyCompactionIfNeeded() {
		if (isDisposed || !Directory.Exists(rootDirectory)) {
			return;
		}
		if (Interlocked.CompareExchange(ref compactionRunning, 1, 0) != 0) {
			return;
		}

		CancellationTokenSource cts = new();
		compactionCts = cts;
		Thread compactor = new(() => RunLegacySfetCompactionLoop(cts.Token)) {
			Name = "SFE-ThumbPackCompactor",
			IsBackground = true,
			Priority = ThreadPriority.Lowest,
		};
		compactor.Start();
	}

	/// <summary>
	/// 同步执行一次完整的旧版 <c>*.sfet</c> 归并（供单元测试确定性校验及后台线程复用）。
	/// </summary>
	public int CompactAllLegacySfetFilesSynchronously(CancellationToken cancellationToken = default) {
		if (isDisposed || !Directory.Exists(rootDirectory)) {
			return 0;
		}

		int totalMigrated = 0;
		List<string> batchPaths = new(CompactionBatchSize);
		List<string> candidateShardDirs = [];

		try {
			foreach (string subDir in Directory.EnumerateDirectories(rootDirectory, "*", SearchOption.TopDirectoryOnly)) {
				string dirName = Path.GetFileName(subDir);
				if (dirName.Length == 2 && IsAsciiHexPair(dirName)) {
					candidateShardDirs.Add(subDir);
				}
			}

			foreach (string sfetFile in Directory.EnumerateFiles(rootDirectory, "*.sfet", SearchOption.AllDirectories)) {
				if (cancellationToken.IsCancellationRequested || isDisposed) {
					return totalMigrated;
				}
				batchPaths.Add(sfetFile);
				if (batchPaths.Count >= CompactionBatchSize) {
					totalMigrated += CompactSfetBatchCore(batchPaths, cancellationToken);
					batchPaths.Clear();
				}
			}

			if (batchPaths.Count > 0 && !cancellationToken.IsCancellationRequested && !isDisposed) {
				totalMigrated += CompactSfetBatchCore(batchPaths, cancellationToken);
				batchPaths.Clear();
			}

			if (!cancellationToken.IsCancellationRequested && !isDisposed) {
				// 清理已腾空的 00..FF 分片空文件夹
				for (int i = 0; i < candidateShardDirs.Count; i++) {
					TryDeleteDirectoryIfEmpty(candidateShardDirs[i]);
				}

				bool stillAnySfet = QuickDetectAnyLegacySfetOnDisk(rootDirectory);
				hasPendingLegacySfetFiles = stillAnySfet;
				lock (writeGate) {
					if (!isDisposed) {
						FlushStreamsAndMaybeCheckpointNoLock(forceCheckpoint: true);
					}
				}
				if (totalMigrated > 0) {
					AppLogger.Info(AppLogCategory.Preview, $"Thumbnail pack compaction completed: migrated {totalMigrated:N0} legacy .sfet files into .pak volumes.");
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		return totalMigrated;
	}

	private void RunLegacySfetCompactionLoop(CancellationToken ct) {
		try {
			_ = CompactAllLegacySfetFilesSynchronously(ct);
		} finally {
			_ = Interlocked.Exchange(ref compactionRunning, 0);
		}
	}

	private readonly record struct ParsedSfetMigrationItem(
		string FilePath,
		ThumbnailPackKey Key,
		byte Flags,
		byte PayloadFormat,
		int DecodedEdgePx,
		int NaturalWidth,
		int NaturalHeight,
		byte[] RentedBuffer,
		int PayloadOffsetInBuffer,
		int PayloadLength
	);

	private int CompactSfetBatchCore(List<string> sfetPaths, CancellationToken ct) {
		List<ParsedSfetMigrationItem> parsedItems = new(sfetPaths.Count);
		List<string> redundantOrMigratedToDelete = new(sfetPaths.Count);

		try {
			for (int i = 0; i < sfetPaths.Count; i++) {
				if (ct.IsCancellationRequested || isDisposed) {
					break;
				}

				string path = sfetPaths[i];
				if (!TryParseLegacySfetFileName(path, out ThumbnailPackKey key, out byte flags, out int nameBucketPx)) {
					continue;
				}

				// 若内存索引中已有同键且分辨率 >= 文件名分桶的记录，无需重读负载，直接列入待清理冗余文件
				if (nameBucketPx > 0) {
					if (HasIndexEntryWithAtLeastEdge(key, nameBucketPx, requireNaturalDimensions: true)) {
						redundantOrMigratedToDelete.Add(path);
						continue;
					}
				}

				if (TryReadRawSfetEnvelope(
					path,
					out byte[]? rentedBuf,
					out int payloadLen,
					out byte payloadFmt,
					out int decodedEdgePx,
					out int natW,
					out int natH) && rentedBuf is not null) {
					parsedItems.Add(new ParsedSfetMigrationItem(
						FilePath: path,
						Key: key,
						Flags: flags,
						PayloadFormat: payloadFmt,
						DecodedEdgePx: decodedEdgePx,
						NaturalWidth: natW,
						NaturalHeight: natH,
						RentedBuffer: rentedBuf,
						PayloadOffsetInBuffer: LegacySfetHeaderSize,
						PayloadLength: payloadLen
					));
				}
			}

			if (parsedItems.Count > 0 && !ct.IsCancellationRequested && !isDisposed) {
				lock (writeGate) {
					if (!isDisposed) {
						for (int i = 0; i < parsedItems.Count; i++) {
							ParsedSfetMigrationItem item = parsedItems[i];
							bool skipWrite = false;
							indexRwLock.EnterReadLock();
							try {
								if (indexMap.TryGetValue(item.Key, out ThumbnailPackEntry existing)
									&& existing.DecodedEdgePx >= item.DecodedEdgePx) {
									skipWrite = true;
								}
							} finally {
								indexRwLock.ExitReadLock();
							}

							if (!skipWrite) {
								ReadOnlySpan<byte> payloadSpan = item.RentedBuffer.AsSpan(item.PayloadOffsetInBuffer, item.PayloadLength);
								ThumbnailPackEntry written = WriteSingleRecordCoreNoLock(
									item.Key,
									payloadSpan,
									item.PayloadFormat,
									item.Flags,
									item.DecodedEdgePx,
									item.NaturalWidth,
									item.NaturalHeight
								);
								UpsertIndexMemoryEntry(item.Key, in written);
								AppendJournalRecordNoLock(item.Key, in written);
							}
							redundantOrMigratedToDelete.Add(item.FilePath);
						}

						// 必须先将 .pak 与 .jnl 落盘并更新完内存索引，随后再删除旧 .sfet，确保零空窗、断电零丢数据
						FlushStreamsAndMaybeCheckpointNoLock(forceCheckpoint: journalEntriesSinceCheckpoint >= JournalCheckpointThreshold);
					}
				}
			}
		} finally {
			for (int i = 0; i < parsedItems.Count; i++) {
				ArrayPool<byte>.Shared.Return(parsedItems[i].RentedBuffer);
			}
		}

		int deletedCount = 0;
		for (int i = 0; i < redundantOrMigratedToDelete.Count; i++) {
			try {
				string p = redundantOrMigratedToDelete[i];
				if (File.Exists(p)) {
					File.Delete(p);
					deletedCount++;
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}

		return deletedCount;
	}

	internal static bool TryParseLegacySfetFileName(
		string filePath,
		out ThumbnailPackKey key,
		out byte flags,
		out int bucketPx
	) {
		key = default;
		flags = EntryFlagNone;
		bucketPx = 0;

		ReadOnlySpan<char> stem = Path.GetFileNameWithoutExtension(filePath.AsSpan());
		// 统一格式: {16hex}_{16hex} (长度 33)
		// 旧分桶格式: {16hex}_{16hex}_{bucket} (长度 >= 35)
		if (stem.Length < 33 || stem[16] != '_') {
			return false;
		}

		if (!ulong.TryParse(stem[..16], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong keyHash)
			|| !ulong.TryParse(stem.Slice(17, 16), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong lengthMix)) {
			return false;
		}

		if (stem.Length == 33) {
			key = new ThumbnailPackKey(keyHash, lengthMix);
			flags = EntryFlagNone;
			return true;
		}

		if (stem.Length >= 35 && stem[33] == '_'
			&& int.TryParse(stem[34..], NumberStyles.None, CultureInfo.InvariantCulture, out int parsedBucket)
			&& parsedBucket > 0) {
			key = new ThumbnailPackKey(keyHash, lengthMix);
			flags = EntryFlagLegacyBucket;
			bucketPx = parsedBucket;
			return true;
		}

		return false;
	}

	private static bool TryReadRawSfetEnvelope(
		string sfetPath,
		out byte[]? rentedBuffer,
		out int payloadLength,
		out byte payloadFormat,
		out int decodedEdgePx,
		out int naturalWidth,
		out int naturalHeight
	) {
		rentedBuffer = null;
		payloadLength = 0;
		payloadFormat = 1;
		decodedEdgePx = 0;
		naturalWidth = 0;
		naturalHeight = 0;

		if (!File.Exists(sfetPath)) {
			return false;
		}

		byte[]? rented = null;
		try {
			int totalLen;
			using (FileStream fs = new(
				sfetPath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete,
				bufferSize: 16384,
				FileOptions.SequentialScan
			)) {
				if (fs.Length is <= LegacySfetHeaderSize or > (LegacySfetHeaderSize + MaxPayloadBytes)) {
					return false;
				}
				totalLen = (int)fs.Length;
				rented = ArrayPool<byte>.Shared.Rent(totalLen);
				int offset = 0;
				while (offset < totalLen) {
					int r = fs.Read(rented, offset, totalLen - offset);
					if (r <= 0) {
						break;
					}
					offset += r;
				}
				totalLen = offset;
			}

			if (totalLen <= LegacySfetHeaderSize) {
				ArrayPool<byte>.Shared.Return(rented);
				return false;
			}

			ReadOnlySpan<byte> hdr = rented.AsSpan(0, LegacySfetHeaderSize);
			if (BinaryPrimitives.ReadUInt32LittleEndian(hdr[..4]) != LegacySfetMagic
				|| BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(4, 4)) != LegacySfetVersion) {
				ArrayPool<byte>.Shared.Return(rented);
				return false;
			}

			decodedEdgePx = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(8, 4));
			naturalWidth = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(12, 4));
			naturalHeight = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(16, 4));
			payloadFormat = hdr[20] is 1 or 2 ? hdr[20] : (byte)1;
			payloadLength = totalLen - LegacySfetHeaderSize;
			if (decodedEdgePx <= 0 || payloadLength <= 0) {
				ArrayPool<byte>.Shared.Return(rented);
				return false;
			}

			rentedBuffer = rented;
			return true;
		} catch {
			if (rented is not null) {
				ArrayPool<byte>.Shared.Return(rented);
			}
			return false;
		}
	}

	private static bool IsAsciiHexPair(string name) =>
		name.Length == 2 && Uri.IsHexDigit(name[0]) && Uri.IsHexDigit(name[1]);

	private static void TryDeleteDirectoryIfEmpty(string dirPath) {
		try {
			if (!Directory.Exists(dirPath)) {
				return;
			}
			using IEnumerator<string> enumerator = Directory.EnumerateFileSystemEntries(dirPath).GetEnumerator();
			if (!enumerator.MoveNext()) {
				Directory.Delete(dirPath, recursive: false);
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	public ThumbnailDiskCacheStats QueryStats() {
		int packedEntries = EntryCount;

		long totalBytes = 0;
		int remainingSfetCount = 0;

		lock (writeGate) {
			foreach (KeyValuePair<ushort, long> kvp in knownPackFileLengths) {
				totalBytes += kvp.Value;
			}
			if (journalWriteStream is not null) {
				try {
					totalBytes += journalWriteStream.Length;
				} catch (Exception ex) {
					Debug.WriteLine(ex);
				}
			} else {
				string jnlPath = BuildJournalFilePath();
				if (File.Exists(jnlPath)) {
					try {
						totalBytes += new FileInfo(jnlPath).Length;
					} catch (Exception ex) {
						Debug.WriteLine(ex);
					}
				}
			}
		}

		try {
			string idxPath = BuildIndexFilePath();
			if (File.Exists(idxPath)) {
				totalBytes += new FileInfo(idxPath).Length;
			}

			if (hasPendingLegacySfetFiles && Directory.Exists(rootDirectory)) {
				foreach (string sfet in Directory.EnumerateFiles(rootDirectory, "*.sfet", SearchOption.AllDirectories)) {
					try {
						FileInfo fi = new(sfet);
						if (fi.Exists) {
							remainingSfetCount++;
							totalBytes += fi.Length;
						}
					} catch (Exception ex) {
						Debug.WriteLine(ex);
					}
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		return new ThumbnailDiskCacheStats(packedEntries + remainingSfetCount, totalBytes, rootDirectory);
	}

	public int ClearAllDiskFiles() {
		StopCompactionAndWait();

		int removedCount = 0;
		lock (writeGate) {
			ioRwLock.EnterWriteLock();
			try {
				CloseAllFileHandlesCoreNoLock();
			} finally {
				ioRwLock.ExitWriteLock();
			}

			indexRwLock.EnterWriteLock();
			try {
				removedCount += Math.Max(0, indexMap.Count - unreadableEntryCount);
				indexMap.Clear();
				legacyBucketEntryCount = 0;
				unreadableEntryCount = 0;
			} finally {
				indexRwLock.ExitWriteLock();
			}

			rootDirEnsured = false;
			knownPackFileLengths.Clear();
			activePackId = 0;
			activePackLength = 0;
			journalEntriesSinceCheckpoint = 0;
			hasPendingLegacySfetFiles = false;

			if (Directory.Exists(rootDirectory)) {
				try {
					foreach (string packOrIdx in Directory.EnumerateFiles(rootDirectory, "thumbpack*", SearchOption.TopDirectoryOnly)) {
						try {
							File.SetAttributes(packOrIdx, FileAttributes.Normal);
							File.Delete(packOrIdx);
						} catch (Exception ex) {
							Debug.WriteLine(ex);
						}
					}

					foreach (string sfet in Directory.EnumerateFiles(rootDirectory, "*.sfet", SearchOption.AllDirectories)) {
						try {
							File.SetAttributes(sfet, FileAttributes.Normal);
							File.Delete(sfet);
							removedCount++;
						} catch (Exception ex) {
							Debug.WriteLine(ex);
						}
					}

					foreach (string subDir in Directory.EnumerateDirectories(rootDirectory, "*", SearchOption.TopDirectoryOnly)) {
						string name = Path.GetFileName(subDir);
						if (name.Length == 2 && IsAsciiHexPair(name)) {
							TryDeleteDirectoryIfEmpty(subDir);
						}
					}
				} catch (Exception ex) {
					Debug.WriteLine(ex);
				}
			}
		}

		return removedCount;
	}

	private void StopCompactionAndWait() {
		CancellationTokenSource? cts = Interlocked.Exchange(ref compactionCts, null);
		if (cts is not null) {
			try {
				cts.Cancel();
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}

		long deadline = Environment.TickCount64 + 3000;
		while (Volatile.Read(ref compactionRunning) != 0 && Environment.TickCount64 < deadline) {
			Thread.Sleep(10);
		}

		cts?.Dispose();
	}

	private string BuildPackFilePath(ushort packId) => Path.Combine(rootDirectory, $"thumbpack_{packId:D4}.pak");

	private string BuildIndexFilePath() => Path.Combine(rootDirectory, "thumbpack.idx");

	private string BuildJournalFilePath() => Path.Combine(rootDirectory, "thumbpack.jnl");

	public void Dispose() {
		if (isDisposed) {
			return;
		}
		isDisposed = true;

		try {
			periodicFlushTimer?.Dispose();
			periodicFlushTimer = null;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		StopCompactionAndWait();

		lock (writeGate) {
			try {
				if (journalEntriesSinceCheckpoint > 0) {
					activePackWriteStream?.Flush();
					journalWriteStream?.Flush();
					WriteIndexSnapshotCheckpointNoLock();
				} else {
					activePackWriteStream?.Flush();
					journalWriteStream?.Flush();
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}

			ioRwLock.EnterWriteLock();
			try {
				CloseAllFileHandlesCoreNoLock();
			} finally {
				ioRwLock.ExitWriteLock();
			}
		}

		ioRwLock.Dispose();
		indexRwLock.Dispose();
	}
}
