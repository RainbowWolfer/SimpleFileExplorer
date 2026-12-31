using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Utilities;
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SimpleFileExplorer.Framework.Services;

public enum FileHashAlgorithm : byte {
	XxHash3 = 0,
	Sha256 = 1,
}

public readonly record struct FileExtendedMetadata(
	string DimensionsText,
	long PixelArea,
	string MediaInfoText,
	long DurationTicks,
	string FileVersionText,
	string? XxHash3Hex,
	string? Sha256Hex,
	bool IsHashing
) {
	public string? GetHashHex(FileHashAlgorithm algorithm) => algorithm == FileHashAlgorithm.Sha256 ? Sha256Hex : XxHash3Hex;
}

public interface IFileExtendedMetadataService {
	FileExtendedMetadata QueryMetadata(
		in FileEntry entry,
		bool needDimensions,
		bool needMediaInfo,
		bool needFileVersion,
		bool autoQueue = true
	);

	string? GetCachedHash(in FileEntry entry, FileHashAlgorithm algorithm, out bool isHashing);

	Task<int> CalculateHashesAsync(
		IReadOnlyList<FileEntry> entries,
		FileHashAlgorithm algorithm,
		Action<int, int, string>? progressCallback = null,
		CancellationToken cancellationToken = default
	);

	void ClearHashCache();

	void ClearAllCaches();

	Task QuiescePathsAsync(IReadOnlyList<string> normalizedTargets, int timeoutMilliseconds = 600);

	event Action? MetadataUpdated;
}

/// <summary>
/// 按需动态扩展元数据服务（M10）：
/// 1. 仅在对应列开启或排序需要时才向后台队列投递提取任务，常规浏览 0 额外磁盘开销；
/// 2. 支持图像/视频分辨率与简化宽高比（如 <c>1920×1080 (16:9)</c>）、音视频时长与码率（纯 C# WAV/MP4 头直读 + Windows Property Store 回退）、PE 程序文件版本；
/// 3. 文件哈希列（<c>XXH3-64 / SHA-256</c>）严格按需触发，绝不静默后台扫大文件，且全部走 <c>FileShare.ReadWrite | FileShare.Delete</c> 零锁流式读取。
/// </summary>
public sealed class FileExtendedMetadataService : IFileExtendedMetadataService {
	private const int MaxMetadataCacheSize = 4096;

	private static readonly FrozenSet<string> MediaExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".mp3", ".flac", ".wav", ".ogg", ".m4a", ".aac", ".wma", ".opus",
		".mp4", ".mkv", ".webm", ".mov", ".avi", ".wmv", ".m4v", ".ts",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private static readonly FrozenSet<string> VideoExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".mp4", ".mkv", ".webm", ".mov", ".avi", ".wmv", ".m4v", ".ts",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private static readonly FrozenSet<string> VersionedBinaryExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".exe", ".dll", ".sys", ".ocx", ".cpl", ".scr", ".drv", ".mui",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	public static FileExtendedMetadataService Instance { get; } = new();

	[Flags]
	private enum MetadataFieldMask : byte {
		None = 0,
		Dimensions = 1 << 0,
		MediaInfo = 1 << 1,
		FileVersion = 1 << 2,
	}

	private readonly record struct MetadataWorkItem(
		string FullPath,
		string Extension,
		long ModifiedTicks,
		long SizeBytes,
		MetadataFieldMask RequestedMask
	);

	private sealed class CachedMetadataRecord {
		public required string FullPath { get; init; }
		public long ModifiedTicks { get; set; }
		public long SizeBytes { get; set; }
		public MetadataFieldMask ResolvedMask { get; set; }

		public string DimensionsText { get; set; } = string.Empty;
		public long PixelArea { get; set; }
		public string MediaInfoText { get; set; } = string.Empty;
		public long DurationTicks { get; set; }
		public string FileVersionText { get; set; } = string.Empty;

		public string? XxHash3Hex { get; set; }
		public string? Sha256Hex { get; set; }
	}

	private readonly object cacheGate = new();
	private readonly Dictionary<string, LinkedListNode<CachedMetadataRecord>> lruMap =
		new(MaxMetadataCacheSize, StringComparer.OrdinalIgnoreCase);
	private readonly LinkedList<CachedMetadataRecord> lruOrder = new();

	private sealed class ActiveHashRunScope {
		public required CancellationTokenSource QuiesceCts { get; init; }
		public required IReadOnlyList<string> FilePaths { get; init; }
		public string? CurrentFilePath;
	}

	private readonly ConcurrentDictionary<string, MetadataFieldMask> pendingMasks = new(StringComparer.OrdinalIgnoreCase);
	private readonly ConcurrentDictionary<string, byte> activeHashingPaths = new(StringComparer.OrdinalIgnoreCase);
	private readonly ConcurrentDictionary<ActiveHashRunScope, byte> activeHashScopes = new();
	private readonly string?[] activeWorkerPaths = new string?[2];
	private readonly Channel<MetadataWorkItem> workChannel;
	private int uiNotifyScheduled;

	public event Action? MetadataUpdated;

	private FileExtendedMetadataService() {
		workChannel = Channel.CreateBounded<MetadataWorkItem>(new BoundedChannelOptions(512) {
			SingleReader = false,
			SingleWriter = false,
			FullMode = BoundedChannelFullMode.DropOldest,
		});

		for (int i = 0; i < 2; i++) {
			int workerSlot = i;
			Thread worker = new(() => RunMetadataWorkerLoop(workerSlot)) {
				Name = $"SFE-MetadataWorker-{i + 1}",
				IsBackground = true,
			};
			worker.SetApartmentState(ApartmentState.STA);
			worker.Start();
		}
	}

	public FileExtendedMetadata QueryMetadata(
		in FileEntry entry,
		bool needDimensions,
		bool needMediaInfo,
		bool needFileVersion,
		bool autoQueue = true
	) {
		if (entry.Kind != FileEntryKind.File || string.IsNullOrEmpty(entry.FullPath)) {
			return default;
		}

		string ext = entry.Extension;
		MetadataFieldMask applicableMask = MetadataFieldMask.None;
		if (needDimensions && (ThumbnailCacheService.Instance.IsRasterImageExtension(ext) || VideoExtensions.Contains(ext))) {
			applicableMask |= MetadataFieldMask.Dimensions;
		}
		if (needMediaInfo && MediaExtensions.Contains(ext)) {
			applicableMask |= MetadataFieldMask.MediaInfo;
		}
		if (needFileVersion && VersionedBinaryExtensions.Contains(ext)) {
			applicableMask |= MetadataFieldMask.FileVersion;
		}

		long modTicks = entry.ModifiedTime.Ticks;
		long sizeBytes = entry.SizeBytes;
		bool isHashing = activeHashingPaths.ContainsKey(entry.FullPath);

		MetadataFieldMask missingMask = applicableMask;
		FileExtendedMetadata snapshot = new(
			DimensionsText: string.Empty,
			PixelArea: 0,
			MediaInfoText: string.Empty,
			DurationTicks: 0,
			FileVersionText: string.Empty,
			XxHash3Hex: null,
			Sha256Hex: null,
			IsHashing: isHashing
		);

		lock (cacheGate) {
			if (lruMap.TryGetValue(entry.FullPath, out LinkedListNode<CachedMetadataRecord>? node)) {
				CachedMetadataRecord rec = node.Value;
				if (rec.ModifiedTicks == modTicks && rec.SizeBytes == sizeBytes) {
					lruOrder.Remove(node);
					lruOrder.AddFirst(node);
					missingMask = applicableMask & ~rec.ResolvedMask;
					snapshot = new FileExtendedMetadata(
						DimensionsText: rec.DimensionsText,
						PixelArea: rec.PixelArea,
						MediaInfoText: rec.MediaInfoText,
						DurationTicks: rec.DurationTicks,
						FileVersionText: rec.FileVersionText,
						XxHash3Hex: rec.XxHash3Hex,
						Sha256Hex: rec.Sha256Hex,
						IsHashing: isHashing
					);
				} else {
					lruOrder.Remove(node);
					_ = lruMap.Remove(entry.FullPath);
				}
			}
		}

		if ((missingMask & MetadataFieldMask.Dimensions) != 0
			&& ThumbnailCacheService.Instance.IsRasterImageExtension(ext)
			&& ThumbnailCacheService.Instance.TryLookupCachedDimensions(entry.FullPath, sizeBytes, modTicks, out int idxW, out int idxH)) {
			string resolvedDimText = FormatDimensionsWithAspectRatio(idxW, idxH);
			long resolvedPixelArea = (long)idxW * idxH;
			lock (cacheGate) {
				CachedMetadataRecord rec = GetOrCreateRecordLocked(entry.FullPath, modTicks, sizeBytes);
				rec.DimensionsText = resolvedDimText;
				rec.PixelArea = resolvedPixelArea;
				rec.ResolvedMask |= MetadataFieldMask.Dimensions;
			}
			missingMask &= ~MetadataFieldMask.Dimensions;
			snapshot = snapshot with {
				DimensionsText = resolvedDimText,
				PixelArea = resolvedPixelArea,
			};
		}

		if (missingMask != MetadataFieldMask.None && autoQueue && !ExplorerSelfHandleCoordinator.IsPathBlocked(entry.FullPath)) {
			QueueMetadataExtraction(entry.FullPath, ext, modTicks, sizeBytes, missingMask);
		}

		return snapshot;
	}

	public string? GetCachedHash(in FileEntry entry, FileHashAlgorithm algorithm, out bool isHashing) {
		isHashing = false;
		if (entry.Kind != FileEntryKind.File || string.IsNullOrEmpty(entry.FullPath)) {
			return null;
		}

		isHashing = activeHashingPaths.ContainsKey(entry.FullPath);
		long modTicks = entry.ModifiedTime.Ticks;
		long sizeBytes = entry.SizeBytes;

		lock (cacheGate) {
			if (lruMap.TryGetValue(entry.FullPath, out LinkedListNode<CachedMetadataRecord>? node)) {
				CachedMetadataRecord rec = node.Value;
				if (rec.ModifiedTicks == modTicks && rec.SizeBytes == sizeBytes) {
					return algorithm == FileHashAlgorithm.Sha256 ? rec.Sha256Hex : rec.XxHash3Hex;
				}
			}
		}
		return null;
	}

	public async Task<int> CalculateHashesAsync(
		IReadOnlyList<FileEntry> entries,
		FileHashAlgorithm algorithm,
		Action<int, int, string>? progressCallback = null,
		CancellationToken cancellationToken = default
	) {
		if (entries is null || entries.Count == 0) {
			return 0;
		}

		List<FileEntry> fileTargets = new(entries.Count);
		List<string> fileTargetPaths = new(entries.Count);
		for (int i = 0; i < entries.Count; i++) {
			if (entries[i].Kind == FileEntryKind.File && !string.IsNullOrEmpty(entries[i].FullPath)) {
				fileTargets.Add(entries[i]);
				fileTargetPaths.Add(entries[i].FullPath);
			}
		}

		if (fileTargets.Count == 0 || cancellationToken.IsCancellationRequested) {
			return 0;
		}

		using CancellationTokenSource quiesceCts = new();
		CancellationTokenSource? rawLinkedCts = null;
		try {
			rawLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quiesceCts.Token);
		} catch (ObjectDisposedException) {
			return 0;
		}
		using CancellationTokenSource linkedCts = rawLinkedCts;
		ActiveHashRunScope runScope = new() {
			QuiesceCts = quiesceCts,
			FilePaths = fileTargetPaths,
		};
		_ = activeHashScopes.TryAdd(runScope, 0);

		for (int i = 0; i < fileTargets.Count; i++) {
			_ = activeHashingPaths.TryAdd(fileTargets[i].FullPath, 0);
		}
		ScheduleUiMetadataNotification();

		int completed = 0;
		try {
			for (int i = 0; i < fileTargets.Count; i++) {
				cancellationToken.ThrowIfCancellationRequested();
				if (quiesceCts.IsCancellationRequested) {
					break;
				}
				FileEntry item = fileTargets[i];
				if (ExplorerSelfHandleCoordinator.IsPathBlocked(item.FullPath)) {
					_ = activeHashingPaths.TryRemove(item.FullPath, out _);
					continue;
				}
				progressCallback?.Invoke(i + 1, fileTargets.Count, item.Name);

				string? existing = GetCachedHash(in item, algorithm, out _);
				if (!string.IsNullOrEmpty(existing)) {
					_ = activeHashingPaths.TryRemove(item.FullPath, out _);
					completed++;
					ScheduleUiMetadataNotification();
					continue;
				}

				string? computedHex = null;
				Volatile.Write(ref runScope.CurrentFilePath, item.FullPath);
				try {
					if (algorithm == FileHashAlgorithm.Sha256) {
						computedHex = await XxHash3Algorithm.HashFileSha256HexAsync(item.FullPath, linkedCts.Token).ConfigureAwait(false);
					} else {
						ulong xxh = await XxHash3Algorithm.HashFileXxHash3Async(item.FullPath, linkedCts.Token).ConfigureAwait(false);
						computedHex = xxh.ToString("X16", System.Globalization.CultureInfo.InvariantCulture);
					}
				} catch (OperationCanceledException) when (quiesceCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested) {
					break;
				} catch (OperationCanceledException) {
					throw;
				} catch (Exception ex) {
					Debug.WriteLine(ex);
				} finally {
					Volatile.Write(ref runScope.CurrentFilePath, null);
					_ = activeHashingPaths.TryRemove(item.FullPath, out _);
				}

				if (!string.IsNullOrEmpty(computedHex)) {
					StoreHashResult(item.FullPath, item.ModifiedTime.Ticks, item.SizeBytes, algorithm, computedHex);
					completed++;
				}
				ScheduleUiMetadataNotification();
			}
		} finally {
			Volatile.Write(ref runScope.CurrentFilePath, null);
			_ = activeHashScopes.TryRemove(runScope, out _);
			for (int i = 0; i < fileTargets.Count; i++) {
				_ = activeHashingPaths.TryRemove(fileTargets[i].FullPath, out _);
			}
			ScheduleUiMetadataNotification();
		}

		return completed;
	}

	public void ClearHashCache() {
		lock (cacheGate) {
			foreach (CachedMetadataRecord rec in lruOrder) {
				rec.XxHash3Hex = null;
				rec.Sha256Hex = null;
			}
		}
		ScheduleUiMetadataNotification();
	}

	public void ClearAllCaches() {
		lock (cacheGate) {
			lruMap.Clear();
			lruOrder.Clear();
		}
		pendingMasks.Clear();
		ScheduleUiMetadataNotification();
	}

	private void QueueMetadataExtraction(
		string fullPath,
		string extension,
		long modTicks,
		long sizeBytes,
		MetadataFieldMask mask
	) {
		while (true) {
			if (pendingMasks.TryGetValue(fullPath, out MetadataFieldMask existing)) {
				if ((existing & mask) == mask) {
					return;
				}
				if (pendingMasks.TryUpdate(fullPath, existing | mask, existing)) {
					break;
				}
			} else if (pendingMasks.TryAdd(fullPath, mask)) {
				break;
			}
		}

		_ = workChannel.Writer.TryWrite(new MetadataWorkItem(fullPath, extension, modTicks, sizeBytes, mask));
	}

	public async Task QuiescePathsAsync(IReadOnlyList<string> normalizedTargets, int timeoutMilliseconds = 600) {
		if (normalizedTargets is null || normalizedTargets.Count == 0) {
			return;
		}

		List<MetadataWorkItem> retained = [];
		while (workChannel.Reader.TryRead(out MetadataWorkItem queued)) {
			if (ExplorerSelfHandleCoordinator.IsSameOrDescendantOfAny(queued.FullPath, normalizedTargets)) {
				_ = pendingMasks.TryRemove(queued.FullPath, out _);
			} else {
				retained.Add(queued);
			}
		}
		for (int i = 0; i < retained.Count; i++) {
			_ = workChannel.Writer.TryWrite(retained[i]);
		}

		foreach (ActiveHashRunScope scope in activeHashScopes.Keys) {
			bool touchesAny = false;
			for (int i = 0; i < scope.FilePaths.Count; i++) {
				if (ExplorerSelfHandleCoordinator.IsSameOrDescendantOfAny(scope.FilePaths[i], normalizedTargets)) {
					touchesAny = true;
					break;
				}
			}
			if (touchesAny) {
				try {
					scope.QuiesceCts.Cancel();
				} catch (Exception ex) {
					Debug.WriteLine(ex);
				}
			}
		}

		long deadline = Environment.TickCount64 + Math.Max(50, timeoutMilliseconds);
		while (HasInFlightWorkerOrHashTouching(normalizedTargets) && Environment.TickCount64 < deadline) {
			await Task.Delay(12).ConfigureAwait(false);
		}
	}

	private bool HasInFlightWorkerOrHashTouching(IReadOnlyList<string> normalizedTargets) {
		for (int i = 0; i < activeWorkerPaths.Length; i++) {
			string? active = Volatile.Read(ref activeWorkerPaths[i]);
			if (!string.IsNullOrEmpty(active)
				&& ExplorerSelfHandleCoordinator.IsSameOrDescendantOfAny(active, normalizedTargets)) {
				return true;
			}
		}
		foreach (ActiveHashRunScope scope in activeHashScopes.Keys) {
			string? hashingFile = Volatile.Read(ref scope.CurrentFilePath);
			if (!string.IsNullOrEmpty(hashingFile)
				&& ExplorerSelfHandleCoordinator.IsSameOrDescendantOfAny(hashingFile, normalizedTargets)) {
				return true;
			}
		}
		return false;
	}

	private void RunMetadataWorkerLoop(int workerSlot) {
		ChannelReader<MetadataWorkItem> reader = workChannel.Reader;
		while (true) {
			try {
				if (!reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult()) {
					break;
				}

				while (reader.TryRead(out MetadataWorkItem item)) {
					MetadataFieldMask combinedMask = item.RequestedMask;
					if (pendingMasks.TryRemove(item.FullPath, out MetadataFieldMask pending)) {
						combinedMask |= pending;
					}
					if (ExplorerSelfHandleCoordinator.IsPathBlocked(item.FullPath)) {
						continue;
					}
					Volatile.Write(ref activeWorkerPaths[workerSlot], item.FullPath);
					try {
						if (!ExplorerSelfHandleCoordinator.IsPathBlocked(item.FullPath)) {
							ExtractMetadataItemSafe(item.FullPath, item.Extension, item.ModifiedTicks, item.SizeBytes, combinedMask);
						}
					} finally {
						Volatile.Write(ref activeWorkerPaths[workerSlot], null);
					}
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
	}

	private void ExtractMetadataItemSafe(
		string fullPath,
		string extension,
		long modTicks,
		long sizeBytes,
		MetadataFieldMask mask
	) {
		string? dimText = null;
		long pixelArea = 0;
		string? mediaText = null;
		long durationTicks = 0;
		string? versionText = null;

		bool needDim = (mask & MetadataFieldMask.Dimensions) != 0;
		bool needMedia = (mask & MetadataFieldMask.MediaInfo) != 0;
		bool needVer = (mask & MetadataFieldMask.FileVersion) != 0;

		int videoW = 0;
		int videoH = 0;

		if (needMedia || (needDim && VideoExtensions.Contains(extension))) {
			if (TryReadMediaMetadataFastOrShell(fullPath, extension, sizeBytes, out long dur100ns, out uint bitrateBps, out videoW, out videoH)) {
				durationTicks = dur100ns;
				mediaText = FormatMediaDurationAndBitrate(dur100ns, bitrateBps);
			} else {
				mediaText = string.Empty;
			}
		}

		if (needDim) {
			if (ThumbnailCacheService.Instance.IsRasterImageExtension(extension)) {
				if (!ThumbnailCacheService.Instance.TryReadImageDimensionsFast(fullPath, extension, out int imgW, out int imgH)) {
					_ = TryReadWicHeaderDimensions(fullPath, out imgW, out imgH);
				}
				if (imgW > 0 && imgH > 0) {
					pixelArea = (long)imgW * imgH;
					dimText = FormatDimensionsWithAspectRatio(imgW, imgH);
				} else {
					dimText = string.Empty;
				}
			} else if (videoW > 0 && videoH > 0) {
				pixelArea = (long)videoW * videoH;
				dimText = FormatDimensionsWithAspectRatio(videoW, videoH);
			} else {
				dimText = string.Empty;
			}
		}

		if (needVer) {
			versionText = TryReadCleanFileVersion(fullPath);
		}

		lock (cacheGate) {
			CachedMetadataRecord rec = GetOrCreateRecordLocked(fullPath, modTicks, sizeBytes);
			if (needDim && dimText is not null) {
				rec.DimensionsText = dimText;
				rec.PixelArea = pixelArea;
				rec.ResolvedMask |= MetadataFieldMask.Dimensions;
			}
			if (needMedia && mediaText is not null) {
				rec.MediaInfoText = mediaText;
				rec.DurationTicks = durationTicks;
				rec.ResolvedMask |= MetadataFieldMask.MediaInfo;
			}
			if (needVer && versionText is not null) {
				rec.FileVersionText = versionText;
				rec.ResolvedMask |= MetadataFieldMask.FileVersion;
			}
		}

		ScheduleUiMetadataNotification();
	}

	private void StoreHashResult(string fullPath, long modTicks, long sizeBytes, FileHashAlgorithm algorithm, string hex) {
		lock (cacheGate) {
			CachedMetadataRecord rec = GetOrCreateRecordLocked(fullPath, modTicks, sizeBytes);
			if (algorithm == FileHashAlgorithm.Sha256) {
				rec.Sha256Hex = hex;
			} else {
				rec.XxHash3Hex = hex;
			}
		}
	}

	private CachedMetadataRecord GetOrCreateRecordLocked(string fullPath, long modTicks, long sizeBytes) {
		if (lruMap.TryGetValue(fullPath, out LinkedListNode<CachedMetadataRecord>? node)) {
			CachedMetadataRecord existing = node.Value;
			if (existing.ModifiedTicks != modTicks || existing.SizeBytes != sizeBytes) {
				existing.ModifiedTicks = modTicks;
				existing.SizeBytes = sizeBytes;
				existing.ResolvedMask = MetadataFieldMask.None;
				existing.DimensionsText = string.Empty;
				existing.PixelArea = 0;
				existing.MediaInfoText = string.Empty;
				existing.DurationTicks = 0;
				existing.FileVersionText = string.Empty;
				existing.XxHash3Hex = null;
				existing.Sha256Hex = null;
			}
			lruOrder.Remove(node);
			lruOrder.AddFirst(node);
			return existing;
		}

		if (lruMap.Count >= MaxMetadataCacheSize && lruOrder.Last is not null) {
			LinkedListNode<CachedMetadataRecord> evicted = lruOrder.Last;
			lruOrder.RemoveLast();
			_ = lruMap.Remove(evicted.Value.FullPath);
		}

		CachedMetadataRecord created = new() {
			FullPath = fullPath,
			ModifiedTicks = modTicks,
			SizeBytes = sizeBytes,
		};
		lruMap[fullPath] = lruOrder.AddFirst(created);
		return created;
	}

	private void ScheduleUiMetadataNotification() {
		if (MetadataUpdated is null) {
			return;
		}
		if (Interlocked.CompareExchange(ref uiNotifyScheduled, 1, 0) == 0) {
			Dispatcher? uiDisp = Application.Current?.Dispatcher;
			if (uiDisp is not null && !uiDisp.HasShutdownStarted) {
				_ = uiDisp.BeginInvoke(() => {
					_ = Interlocked.Exchange(ref uiNotifyScheduled, 0);
					MetadataUpdated?.Invoke();
				}, DispatcherPriority.Background);
			} else {
				_ = Interlocked.Exchange(ref uiNotifyScheduled, 0);
				MetadataUpdated?.Invoke();
			}
		}
	}

	public static string FormatDimensionsWithAspectRatio(int width, int height) {
		if (width <= 0 || height <= 0) {
			return string.Empty;
		}

		int g = GreatestCommonDivisor(width, height);
		int rw = width / g;
		int rh = height / g;

		// 常见标准显示宽高比近邻识别（如 1366x768 -> 16:9）
		string ratioStr;
		double aspect = (double)width / height;
		if (rw <= 32 && rh <= 32) {
			ratioStr = $"{rw}:{rh}";
		} else if (Math.Abs(aspect - (16.0 / 9.0)) < 0.015) {
			ratioStr = "16:9";
		} else if (Math.Abs(aspect - (16.0 / 10.0)) < 0.015) {
			ratioStr = "16:10";
		} else if (Math.Abs(aspect - (4.0 / 3.0)) < 0.015) {
			ratioStr = "4:3";
		} else if (Math.Abs(aspect - (3.0 / 2.0)) < 0.015) {
			ratioStr = "3:2";
		} else if (Math.Abs(aspect - (21.0 / 9.0)) < 0.03) {
			ratioStr = "21:9";
		} else {
			ratioStr = $"{aspect:F2}:1";
		}

		return $"{width}×{height} ({ratioStr})";
	}

	private static int GreatestCommonDivisor(int a, int b) {
		while (b != 0) {
			int t = a % b;
			a = b;
			b = t;
		}
		return Math.Max(1, a);
	}

	public static string FormatMediaDurationAndBitrate(long duration100Ns, uint bitrateBps) {
		if (duration100Ns <= 0 && bitrateBps == 0) {
			return string.Empty;
		}

		string durPart = string.Empty;
		if (duration100Ns > 0) {
			TimeSpan ts = TimeSpan.FromTicks(duration100Ns);
			int totalSeconds = Math.Max(1, (int)Math.Round(ts.TotalSeconds));
			TimeSpan rounded = TimeSpan.FromSeconds(totalSeconds);
			durPart = rounded.TotalHours >= 1.0
				? $"{(int)rounded.TotalHours:D2}:{rounded.Minutes:D2}:{rounded.Seconds:D2}"
				: $"{rounded.Minutes:D2}:{rounded.Seconds:D2}";
		}

		string ratePart = string.Empty;
		if (bitrateBps > 0) {
			double kbps = bitrateBps / 1000.0;
			ratePart = kbps >= 2500.0
				? $"{kbps / 1000.0:F1} Mbps"
				: $"{Math.Round(kbps):F0} kbps";
		}

		if (durPart.Length > 0 && ratePart.Length > 0) {
			return $"{durPart} ({ratePart})";
		}
		return durPart.Length > 0 ? durPart : ratePart;
	}

	private static bool TryReadWicHeaderDimensions(string fullPath, out int width, out int height) {
		width = 0;
		height = 0;
		try {
			using FileStream fs = new(
				fullPath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete,
				bufferSize: 8192,
				FileOptions.SequentialScan
			);
			BitmapDecoder decoder = BitmapDecoder.Create(
				fs,
				BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
				BitmapCacheOption.None
			);
			if (decoder.Frames.Count > 0) {
				width = decoder.Frames[0].PixelWidth;
				height = decoder.Frames[0].PixelHeight;
				return width > 0 && height > 0;
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		return false;
	}

	private static string TryReadCleanFileVersion(string fullPath) {
		try {
			FileVersionInfo info = FileVersionInfo.GetVersionInfo(fullPath);
			string? raw = !string.IsNullOrWhiteSpace(info.FileVersion) ? info.FileVersion : info.ProductVersion;
			if (string.IsNullOrWhiteSpace(raw)) {
				return string.Empty;
			}

			string trimmed = raw.Trim();
			int parenIdx = trimmed.IndexOf('(');
			if (parenIdx > 0) {
				trimmed = trimmed[..parenIdx].Trim();
			}
			int plusIdx = trimmed.IndexOf('+');
			if (plusIdx > 0 && trimmed.Length - plusIdx > 12) {
				// 裁剪冗长 Git commit SHA 后缀（如 1.0.0+a995ad012345... -> 1.0.0+a995ad0）
				trimmed = trimmed[..(plusIdx + 8)];
			}
			return trimmed;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return string.Empty;
		}
	}

	internal static bool TryReadMediaMetadataFastOrShell(
		string fullPath,
		string extension,
		long fileSizeBytes,
		out long duration100Ns,
		out uint bitrateBps,
		out int videoWidth,
		out int videoHeight
	) {
		duration100Ns = 0;
		bitrateBps = 0;
		videoWidth = 0;
		videoHeight = 0;

		// 1. 纯 C# WAV (RIFF/WAVE) 微秒级无锁头解析
		if (string.Equals(extension, ".wav", StringComparison.OrdinalIgnoreCase)) {
			if (TryReadWavHeaderFast(fullPath, out duration100Ns, out bitrateBps)) {
				return true;
			}
		}

		// 2. 纯 C# MP4 / M4A / MOV (ISO BMFF moov/mvhd) 微秒级无锁头解析
		if (extension is ".mp4" or ".m4a" or ".mov" or ".m4v") {
			_ = TryReadIsoBmffDurationFast(fullPath, fileSizeBytes, out duration100Ns, out bitrateBps);
		}

		// 3. Windows Shell Property System 补充时长/码率/视频帧宽高
		if (TryQueryWindowsShellMediaProperties(fullPath, out long shellDur, out uint shellRate, out int shellW, out int shellH)) {
			if (duration100Ns <= 0) {
				duration100Ns = shellDur;
			}
			if (bitrateBps == 0) {
				bitrateBps = shellRate;
			}
			videoWidth = shellW;
			videoHeight = shellH;
		}

		return duration100Ns > 0 || bitrateBps > 0 || (videoWidth > 0 && videoHeight > 0);
	}

	private static bool TryReadWavHeaderFast(string fullPath, out long duration100Ns, out uint bitrateBps) {
		duration100Ns = 0;
		bitrateBps = 0;
		try {
			using FileStream fs = new(
				fullPath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete,
				bufferSize: 4096,
				FileOptions.SequentialScan
			);

			Span<byte> hdr = stackalloc byte[16];
			if (fs.Read(hdr[..12]) < 12) {
				return false;
			}
			if (hdr[0] != (byte)'R' || hdr[1] != (byte)'I' || hdr[2] != (byte)'F' || hdr[3] != (byte)'F'
				|| hdr[8] != (byte)'W' || hdr[9] != (byte)'A' || hdr[10] != (byte)'V' || hdr[11] != (byte)'E') {
				return false;
			}

			uint byteRate = 0;
			uint dataBytes = 0;
			for (int chunkIdx = 0; chunkIdx < 16 && fs.Position <= fs.Length - 8; chunkIdx++) {
				if (fs.Read(hdr[..8]) < 8) {
					break;
				}
				uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4));
				if (hdr[0] == (byte)'f' && hdr[1] == (byte)'m' && hdr[2] == (byte)'t' && hdr[3] == (byte)' ' && chunkSize >= 16) {
					if (fs.Read(hdr[..16]) < 16) {
						break;
					}
					byteRate = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(8, 4));
					long skip = (long)chunkSize - 16;
					if (skip > 0) {
						fs.Position += skip;
					}
				} else if (hdr[0] == (byte)'d' && hdr[1] == (byte)'a' && hdr[2] == (byte)'t' && hdr[3] == (byte)'a') {
					dataBytes = chunkSize;
					break;
				} else {
					fs.Position += chunkSize;
				}

				if ((chunkSize & 1) != 0 && fs.Position < fs.Length) {
					fs.Position++;
				}
			}

			if (byteRate > 0) {
				bitrateBps = byteRate * 8U;
				if (dataBytes > 0) {
					double seconds = (double)dataBytes / byteRate;
					duration100Ns = (long)(seconds * 10_000_000.0);
				}
				return true;
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		return false;
	}

	private static bool TryReadIsoBmffDurationFast(string fullPath, long fileSizeBytes, out long duration100Ns, out uint bitrateBps) {
		duration100Ns = 0;
		bitrateBps = 0;
		try {
			using FileStream fs = new(
				fullPath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete,
				bufferSize: 4096,
				FileOptions.SequentialScan
			);

			Span<byte> boxHdr = stackalloc byte[32];
			long len = fs.Length;

			for (int guard = 0; guard < 64 && fs.Position <= len - 8; guard++) {
				long boxStart = fs.Position;
				if (fs.Read(boxHdr[..8]) < 8) {
					break;
				}

				long boxSize = BinaryPrimitives.ReadUInt32BigEndian(boxHdr[..4]);
				uint boxType = BinaryPrimitives.ReadUInt32BigEndian(boxHdr.Slice(4, 4));
				int headerLen = 8;

				if (boxSize == 1) {
					if (fs.Read(boxHdr.Slice(8, 8)) < 8) {
						break;
					}
					boxSize = (long)BinaryPrimitives.ReadUInt64BigEndian(boxHdr.Slice(8, 8));
					headerLen = 16;
				} else if (boxSize == 0) {
					boxSize = len - boxStart;
				}

				if (boxSize < headerLen || boxStart + boxSize > len) {
					break;
				}

				// 'moov' == 0x6D6F6F76
				if (boxType == 0x6D6F6F76U) {
					long moovEnd = boxStart + boxSize;
					while (fs.Position <= moovEnd - 8) {
						long childStart = fs.Position;
						if (fs.Read(boxHdr[..8]) < 8) {
							break;
						}
						long childSize = BinaryPrimitives.ReadUInt32BigEndian(boxHdr[..4]);
						uint childType = BinaryPrimitives.ReadUInt32BigEndian(boxHdr.Slice(4, 4));
						if (childSize < 8 || childStart + childSize > moovEnd) {
							break;
						}

						// 'mvhd' == 0x6D766864
						if (childType == 0x6D766864U && childSize >= 32) {
							if (fs.Read(boxHdr[..24]) < 24) {
								break;
							}
							byte version = boxHdr[0];
							uint timescale;
							ulong units;
							if (version == 1) {
								if (fs.Read(boxHdr.Slice(24, 8)) < 8) {
									break;
								}
								timescale = BinaryPrimitives.ReadUInt32BigEndian(boxHdr.Slice(20, 4));
								units = BinaryPrimitives.ReadUInt64BigEndian(boxHdr.Slice(24, 8));
							} else {
								timescale = BinaryPrimitives.ReadUInt32BigEndian(boxHdr.Slice(12, 4));
								units = BinaryPrimitives.ReadUInt32BigEndian(boxHdr.Slice(16, 4));
							}

							if (timescale > 0 && units > 0) {
								double seconds = (double)units / timescale;
								duration100Ns = (long)(seconds * 10_000_000.0);
								if (seconds >= 0.1 && fileSizeBytes > 0) {
									bitrateBps = (uint)Math.Min(uint.MaxValue, Math.Round(fileSizeBytes * 8.0 / seconds));
								}
								return true;
							}
							break;
						}

						fs.Position = childStart + childSize;
					}
					break;
				}

				fs.Position = boxStart + boxSize;
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		return false;
	}

	private static bool TryQueryWindowsShellMediaProperties(
		string fullPath,
		out long duration100Ns,
		out uint bitrateBps,
		out int videoWidth,
		out int videoHeight
	) {
		duration100Ns = 0;
		bitrateBps = 0;
		videoWidth = 0;
		videoHeight = 0;

		if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA) {
			return false;
		}

		IPropertyStore? store = null;
		try {
			Guid iid = typeof(IPropertyStore).GUID;
			// GPS_DEFAULT = 0（只读查询，绝不写锁目标文件）
			int hr = SHGetPropertyStoreFromParsingName(fullPath, nint.Zero, 0, ref iid, out store);
			if (hr != 0 || store is null) {
				return false;
			}

			Guid mediaFmt = new("64440490-4C8B-11D1-8B70-080036B11A03");
			Guid videoFmt = new("64440491-4C8B-11D1-8B70-080036B11A03");

			if (TryGetPropUInt64(store, new PropertyKey(mediaFmt, 3), out ulong dur)) {
				duration100Ns = (long)dur;
			}

			if (TryGetPropUInt32(store, new PropertyKey(videoFmt, 43), out uint totalVideoRate) && totalVideoRate > 0) {
				bitrateBps = totalVideoRate;
			} else if (TryGetPropUInt32(store, new PropertyKey(mediaFmt, 4), out uint audioRate) && audioRate > 0) {
				bitrateBps = audioRate;
			} else if (TryGetPropUInt32(store, new PropertyKey(videoFmt, 8), out uint videoRate) && videoRate > 0) {
				bitrateBps = videoRate;
			}

			if (TryGetPropUInt32(store, new PropertyKey(videoFmt, 3), out uint frameW)
				&& TryGetPropUInt32(store, new PropertyKey(videoFmt, 4), out uint frameH)
				&& frameW > 0 && frameW <= 65536 && frameH > 0 && frameH <= 65536) {
				videoWidth = (int)frameW;
				videoHeight = (int)frameH;
			}

			return duration100Ns > 0 || bitrateBps > 0 || (videoWidth > 0 && videoHeight > 0);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		} finally {
			if (store is not null && Marshal.IsComObject(store)) {
				_ = Marshal.FinalReleaseComObject(store);
			}
		}
	}

	private static bool TryGetPropUInt64(IPropertyStore store, PropertyKey key, out ulong value) {
		value = 0;
		PropVariant pv = default;
		try {
			if (store.GetValue(ref key, out pv) == 0) {
				if (pv.vt == 21) { // VT_UI8
					value = pv.uhVal;
					return true;
				}
				if (pv.vt == 20 && pv.hVal > 0) { // VT_I8
					value = (ulong)pv.hVal;
					return true;
				}
			}
		} finally {
			_ = PropVariantClear(ref pv);
		}
		return false;
	}

	private static bool TryGetPropUInt32(IPropertyStore store, PropertyKey key, out uint value) {
		value = 0;
		PropVariant pv = default;
		try {
			if (store.GetValue(ref key, out pv) == 0) {
				if (pv.vt == 19) { // VT_UI4
					value = pv.ulVal;
					return true;
				}
				if (pv.vt == 3 && pv.lVal > 0) { // VT_I4
					value = (uint)pv.lVal;
					return true;
				}
			}
		} finally {
			_ = PropVariantClear(ref pv);
		}
		return false;
	}

	[StructLayout(LayoutKind.Sequential, Pack = 4)]
	private struct PropertyKey {
		public Guid fmtid;
		public uint pid;

		public PropertyKey(Guid fmtid, uint pid) {
			this.fmtid = fmtid;
			this.pid = pid;
		}
	}

	[StructLayout(LayoutKind.Explicit, Size = 24)]
	private struct PropVariant {
		[FieldOffset(0)]
		public ushort vt;

		[FieldOffset(8)]
		public int lVal;

		[FieldOffset(8)]
		public uint ulVal;

		[FieldOffset(8)]
		public long hVal;

		[FieldOffset(8)]
		public ulong uhVal;
	}

	[ComImport]
	[Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	private interface IPropertyStore {
		[PreserveSig]
		int GetCount(out uint cProps);

		[PreserveSig]
		int GetAt(uint iProp, out PropertyKey pkey);

		[PreserveSig]
		int GetValue(ref PropertyKey key, out PropVariant pv);

		[PreserveSig]
		int SetValue(ref PropertyKey key, ref PropVariant propvar);

		[PreserveSig]
		int Commit();
	}

	[DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	private static extern int SHGetPropertyStoreFromParsingName(
		[MarshalAs(UnmanagedType.LPWStr)] string pszPath,
		nint pbc,
		int flags,
		ref Guid riid,
		out IPropertyStore? ppv
	);

	[DllImport("ole32.dll", ExactSpelling = true)]
	private static extern int PropVariantClear(ref PropVariant pvar);
}
