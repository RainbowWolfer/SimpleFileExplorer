using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Framework.Utilities;
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SimpleFileExplorer.Framework.Services;

public readonly record struct ThumbnailVisualSnapshot(
	BitmapSource? Thumbnail,
	int NaturalWidth,
	int NaturalHeight,
	bool IsImageCandidate,
	bool IsPending
) {
	public bool HasDimensions => NaturalWidth > 0 && NaturalHeight > 0;

	public string DimensionsBadgeText => HasDimensions ? $"{NaturalWidth}×{NaturalHeight}" : string.Empty;
}

public readonly record struct ThumbnailDiskCacheStats(
	int FileCount,
	long TotalBytes,
	string DirectoryPath
);

public readonly record struct ThumbnailPreGenProgress(
	int CompletedCount,
	int TotalCount,
	bool IsRunning
);

public interface IThumbnailCacheService {
	bool IsThumbnailSupportedExtension(string? extension);

	bool IsRasterImageExtension(string? extension);

	ThumbnailVisualSnapshot ResolveThumbnail(
		in FileEntry entry,
		int requestedDecodePixelEdge,
		bool autoQueue = true,
		bool isSearchContext = false
	);

	bool TryReadImageDimensionsFast(string fullPath, string? extension, out int width, out int height);

	void StartFolderPreGeneration(
		IReadOnlyList<FileEntry> entries,
		int requestedDecodePixelEdge,
		bool isSearchContext = false,
		bool forceAll = false
	);

	void CancelFolderPreGeneration();

	void CancelPendingUnderDirectory(string directoryPath);

	Task QuiescePathsAsync(IReadOnlyList<string> normalizedTargets, int timeoutMilliseconds = 600);

	string GetEffectiveDiskCacheDirectory(AppSettingsModel? settingsOverride = null);

	Task<ThumbnailDiskCacheStats> QueryDiskCacheStatsAsync(AppSettingsModel? settingsOverride = null);

	Task<int> ClearDiskCacheAsync(AppSettingsModel? settingsOverride = null);

	void ClearCache();

	event Action<IReadOnlyList<string>>? ThumbnailsUpdated;

	event Action<ThumbnailPreGenProgress>? PreGenerationProgressChanged;
}

/// <summary>
/// 零文件锁高帧率缩略图异步解码、内存 LRU + 集中式分片磁盘缓存及全目录预生成服务（M10 / M22）：
/// 1. 图像一律以 <c>FileShare.ReadWrite | FileShare.Delete</c> 打开，解码入内存并 <c>Freeze()</c> 后立即释放句柄；
/// 2. 集中式分片磁盘缓存（<c>ThumbnailCache\xx\*.sfet</c>）在 24B 文件头内联记录原图 <c>NaturalWidth × NaturalHeight</c> 与透明通道格式，冷启动无需重读原图即可秒出缩略图与分辨率角标；
/// 3. 双优先级队列：视口可见请求走高优先级实时插队通道，后台“一次性生成全目录缩略图”走可随时取消的低优先级批量通道。
/// </summary>
public sealed class ThumbnailCacheService : IThumbnailCacheService {
	private const int MaxCacheEntries = 768;
	private const long MaxMemoryBufferedImageBytes = 20L * 1024L * 1024L;
	private const long MaxDecodableImageBytes = 128L * 1024L * 1024L;

	// "SFET" = 0x54454653 LE
	private const uint DiskCacheMagic = 0x54454653U;
	private const int DiskCacheVersion = 1;
	private const int DiskCacheHeaderSize = 24;
	private const byte PayloadFormatJpeg = 1;
	private const byte PayloadFormatPng = 2;

	private static readonly FrozenSet<string> RasterImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".ico", ".tif", ".tiff", ".heic", ".jfif",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private static readonly FrozenSet<string> AlphaCapableExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".png", ".webp", ".ico", ".gif", ".tif", ".tiff",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private static readonly FrozenSet<string> ShellThumbnailFallbackExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".mp4", ".mkv", ".mov", ".avi", ".wmv", ".webm", ".m4v",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	public static ThumbnailCacheService Instance { get; } = new();

	private readonly record struct ThumbnailRequest(
		string FullPath,
		string Extension,
		long ModifiedTicks,
		long SizeBytes,
		int DecodeBucketPx,
		bool IsSearchContext
	);

	private sealed class BatchPreGenSession {
		public required CancellationTokenSource Cts { get; init; }
		public required ConcurrentQueue<ThumbnailRequest> Queue { get; init; }
		public required int TotalCount { get; init; }
		public int CompletedCount;
		public int ActiveWorkers;
	}

	private sealed class CachedThumbnailRecord {
		public required string FullPath { get; init; }
		public required long ModifiedTicks { get; set; }
		public required long SizeBytes { get; set; }
		public required int DecodedEdgePx { get; set; }
		public required BitmapSource? Bitmap { get; set; }
		public required int NaturalWidth { get; set; }
		public required int NaturalHeight { get; set; }
	}

	private readonly object lruGate = new();
	private readonly Dictionary<string, LinkedListNode<CachedThumbnailRecord>> lruMap =
		new(MaxCacheEntries, StringComparer.OrdinalIgnoreCase);
	private readonly LinkedList<CachedThumbnailRecord> lruOrder = new();

	private readonly ConcurrentDictionary<string, int> pendingHighPriorityBuckets = new(StringComparer.OrdinalIgnoreCase);
	private readonly Channel<ThumbnailRequest> highPriorityChannel;
	private readonly SemaphoreSlim workerWakeSignal = new(0, int.MaxValue);
	private readonly string?[] activeWorkerPaths = new string?[2];

	private readonly object batchGate = new();
	private BatchPreGenSession? activeBatchSession;
	private int progressUiScheduled;
	private ThumbnailPreGenProgress latestProgressSnapshot;

	private readonly object notifyGate = new();
	private readonly List<string> pendingUiNotifications = [];
	private int uiFlushScheduled;

	private readonly ConcurrentDictionary<char, DriveType> cachedDriveTypes = new();

	public event Action<IReadOnlyList<string>>? ThumbnailsUpdated;

	public event Action<ThumbnailPreGenProgress>? PreGenerationProgressChanged;

	private ThumbnailCacheService() {
		highPriorityChannel = Channel.CreateBounded<ThumbnailRequest>(new BoundedChannelOptions(384) {
			SingleReader = false,
			SingleWriter = false,
			FullMode = BoundedChannelFullMode.DropOldest,
		});

		for (int i = 0; i < 2; i++) {
			int workerSlot = i;
			Thread worker = new(() => RunDecodeWorkerLoop(workerSlot)) {
				Name = $"SFE-ThumbnailWorker-{i + 1}",
				IsBackground = true,
			};
			worker.SetApartmentState(ApartmentState.STA);
			worker.Start();
		}
	}

	public bool IsRasterImageExtension(string? extension) {
		return !string.IsNullOrEmpty(extension) && RasterImageExtensions.Contains(extension);
	}

	public bool IsThumbnailSupportedExtension(string? extension) {
		return !string.IsNullOrEmpty(extension)
			&& (RasterImageExtensions.Contains(extension) || ShellThumbnailFallbackExtensions.Contains(extension));
	}

	public ThumbnailVisualSnapshot ResolveThumbnail(
		in FileEntry entry,
		int requestedDecodePixelEdge,
		bool autoQueue = true,
		bool isSearchContext = false
	) {
		if (entry.Kind != FileEntryKind.File || entry.SizeBytes <= 0 || string.IsNullOrEmpty(entry.FullPath)) {
			return default;
		}

		string ext = entry.Extension;
		bool isRaster = IsRasterImageExtension(ext);
		bool isShellThumb = !isRaster && ShellThumbnailFallbackExtensions.Contains(ext);
		if (!isRaster && !isShellThumb) {
			return default;
		}

		int bucketPx = QuantizeDecodeBucket(requestedDecodePixelEdge);
		long modTicks = entry.ModifiedTime.Ticks;
		long sizeBytes = entry.SizeBytes;

		if (TryGetCachedInMemory(entry.FullPath, modTicks, sizeBytes, bucketPx, out BitmapSource? existingBitmap, out int natW, out int natH, out bool foundExactOrHigher)
			&& foundExactOrHigher) {
			return new ThumbnailVisualSnapshot(existingBitmap, natW, natH, isRaster, IsPending: false);
		}

		if (autoQueue && !ExplorerSelfHandleCoordinator.IsPathBlocked(entry.FullPath)) {
			QueueHighPriorityDecode(entry.FullPath, ext, modTicks, sizeBytes, bucketPx, isSearchContext);
		}

		return new ThumbnailVisualSnapshot(existingBitmap, natW, natH, isRaster, IsPending: true);
	}

	private bool TryGetCachedInMemory(
		string fullPath,
		long modTicks,
		long sizeBytes,
		int bucketPx,
		out BitmapSource? existingBitmap,
		out int natW,
		out int natH,
		out bool foundExactOrHigher
	) {
		existingBitmap = null;
		natW = 0;
		natH = 0;
		foundExactOrHigher = false;

		lock (lruGate) {
			if (!lruMap.TryGetValue(fullPath, out LinkedListNode<CachedThumbnailRecord>? node)) {
				return false;
			}

			CachedThumbnailRecord rec = node.Value;
			if (rec.ModifiedTicks == modTicks && rec.SizeBytes == sizeBytes) {
				lruOrder.Remove(node);
				lruOrder.AddFirst(node);
				existingBitmap = rec.Bitmap;
				natW = rec.NaturalWidth;
				natH = rec.NaturalHeight;
				bool alreadyFullRes = natW > 0 && natH > 0 && rec.DecodedEdgePx >= Math.Max(natW, natH);
				foundExactOrHigher = rec.DecodedEdgePx >= bucketPx || alreadyFullRes || (rec.Bitmap is null && rec.DecodedEdgePx > 0);
				return true;
			}

			lruOrder.Remove(node);
			_ = lruMap.Remove(fullPath);
			return false;
		}
	}

	public void StartFolderPreGeneration(
		IReadOnlyList<FileEntry> entries,
		int requestedDecodePixelEdge,
		bool isSearchContext = false,
		bool forceAll = false
	) {
		CancelFolderPreGeneration();

		if (entries is null || entries.Count == 0) {
			return;
		}

		int bucketPx = QuantizeDecodeBucket(requestedDecodePixelEdge);
		ConcurrentQueue<ThumbnailRequest> batchQueue = new();
		int queuedCount = 0;

		for (int i = 0; i < entries.Count; i++) {
			FileEntry entry = entries[i];
			if (entry.Kind != FileEntryKind.File || entry.SizeBytes <= 0 || string.IsNullOrEmpty(entry.FullPath)) {
				continue;
			}
			if (!IsThumbnailSupportedExtension(entry.Extension)) {
				continue;
			}

			long modTicks = entry.ModifiedTime.Ticks;
			if (!forceAll
				&& TryGetCachedInMemory(entry.FullPath, modTicks, entry.SizeBytes, bucketPx, out _, out _, out _, out bool exact)
				&& exact) {
				continue;
			}

			batchQueue.Enqueue(new ThumbnailRequest(
				FullPath: entry.FullPath,
				Extension: entry.Extension,
				ModifiedTicks: modTicks,
				SizeBytes: entry.SizeBytes,
				DecodeBucketPx: bucketPx,
				IsSearchContext: isSearchContext
			));
			queuedCount++;
		}

		if (queuedCount == 0) {
			PublishPreGenProgress(new ThumbnailPreGenProgress(0, 0, IsRunning: false));
			return;
		}

		BatchPreGenSession session = new() {
			Cts = new CancellationTokenSource(),
			Queue = batchQueue,
			TotalCount = queuedCount,
		};

		lock (batchGate) {
			activeBatchSession = session;
		}

		PublishPreGenProgress(new ThumbnailPreGenProgress(0, queuedCount, IsRunning: true));
		ReleaseWorkerSignals(Math.Min(2, queuedCount));
	}

	public void CancelFolderPreGeneration() {
		BatchPreGenSession? old;
		lock (batchGate) {
			old = activeBatchSession;
			activeBatchSession = null;
		}

		if (old is not null) {
			try {
				old.Cts.Cancel();
				old.Cts.Dispose();
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
			PublishPreGenProgress(new ThumbnailPreGenProgress(0, 0, IsRunning: false));
		}
	}

	public void CancelPendingUnderDirectory(string directoryPath) {
		string normDir = ExplorerSelfHandleCoordinator.ExtractLocalBackingPath(directoryPath);
		if (string.IsNullOrEmpty(normDir)) {
			return;
		}
		FilterQueuedRequests([normDir]);
	}

	public async Task QuiescePathsAsync(IReadOnlyList<string> normalizedTargets, int timeoutMilliseconds = 600) {
		if (normalizedTargets is null || normalizedTargets.Count == 0) {
			return;
		}

		FilterQueuedRequests(normalizedTargets);

		long deadline = Environment.TickCount64 + Math.Max(50, timeoutMilliseconds);
		while (HasInFlightWorkerTouching(normalizedTargets) && Environment.TickCount64 < deadline) {
			await Task.Delay(12).ConfigureAwait(false);
		}
	}

	private void FilterQueuedRequests(IReadOnlyList<string> normalizedTargets) {
		List<ThumbnailRequest> retainedHigh = [];
		while (highPriorityChannel.Reader.TryRead(out ThumbnailRequest req)) {
			if (ExplorerSelfHandleCoordinator.IsSameOrDescendantOfAny(req.FullPath, normalizedTargets)) {
				_ = pendingHighPriorityBuckets.TryRemove(req.FullPath, out _);
			} else {
				retainedHigh.Add(req);
			}
		}

		for (int i = 0; i < retainedHigh.Count; i++) {
			if (highPriorityChannel.Writer.TryWrite(retainedHigh[i])) {
				ReleaseWorkerSignals(1);
			}
		}

		BatchPreGenSession? batch;
		lock (batchGate) {
			batch = activeBatchSession;
		}
		if (batch is not null && !batch.Cts.IsCancellationRequested) {
			List<ThumbnailRequest> retainedBatch = [];
			bool removedAny = false;
			while (batch.Queue.TryDequeue(out ThumbnailRequest bReq)) {
				if (ExplorerSelfHandleCoordinator.IsSameOrDescendantOfAny(bReq.FullPath, normalizedTargets)) {
					removedAny = true;
				} else {
					retainedBatch.Add(bReq);
				}
			}

			if (removedAny && retainedBatch.Count == 0) {
				CancelFolderPreGeneration();
			} else {
				for (int i = 0; i < retainedBatch.Count; i++) {
					batch.Queue.Enqueue(retainedBatch[i]);
				}
				if (retainedBatch.Count > 0) {
					ReleaseWorkerSignals(1);
				}
			}
		}
	}

	private bool HasInFlightWorkerTouching(IReadOnlyList<string> normalizedTargets) {
		for (int i = 0; i < activeWorkerPaths.Length; i++) {
			string? active = Volatile.Read(ref activeWorkerPaths[i]);
			if (!string.IsNullOrEmpty(active)
				&& ExplorerSelfHandleCoordinator.IsSameOrDescendantOfAny(active, normalizedTargets)) {
				return true;
			}
		}
		return false;
	}

	public static int QuantizeDecodeBucket(int requestedPx) {
		if (requestedPx <= 256) {
			return 256;
		}
		if (requestedPx <= 384) {
			return 384;
		}
		return 512;
	}

	private void QueueHighPriorityDecode(
		string fullPath,
		string ext,
		long modTicks,
		long sizeBytes,
		int bucketPx,
		bool isSearchContext
	) {
		while (true) {
			if (pendingHighPriorityBuckets.TryGetValue(fullPath, out int queuedBucket)) {
				if (queuedBucket >= bucketPx) {
					return;
				}
				if (pendingHighPriorityBuckets.TryUpdate(fullPath, bucketPx, queuedBucket)) {
					break;
				}
			} else if (pendingHighPriorityBuckets.TryAdd(fullPath, bucketPx)) {
				break;
			}
		}

		if (highPriorityChannel.Writer.TryWrite(new ThumbnailRequest(fullPath, ext, modTicks, sizeBytes, bucketPx, isSearchContext))) {
			ReleaseWorkerSignals(1);
		}
	}

	private void ReleaseWorkerSignals(int count) {
		try {
			workerWakeSignal.Release(count);
		} catch (SemaphoreFullException ex) {
			Debug.WriteLine(ex);
		}
	}

	public void ClearCache() {
		CancelFolderPreGeneration();
		lock (lruGate) {
			lruMap.Clear();
			lruOrder.Clear();
		}
		pendingHighPriorityBuckets.Clear();
	}

	public string GetEffectiveDiskCacheDirectory(AppSettingsModel? settingsOverride = null) {
		AppSettingsModel settings = settingsOverride ?? AppSettingsService.Instance.Model;
		string custom = (settings.CustomThumbnailCacheDirectory ?? string.Empty).Trim();
		if (!string.IsNullOrEmpty(custom)) {
			try {
				string expanded = Environment.ExpandEnvironmentVariables(custom);
				if (Path.IsPathRooted(expanded)) {
					return ExplorerLocation.NormalizeLocalPath(expanded);
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
		return FolderConfig.DefaultThumbnailCacheFolder;
	}

	public Task<ThumbnailDiskCacheStats> QueryDiskCacheStatsAsync(AppSettingsModel? settingsOverride = null) {
		string dir = GetEffectiveDiskCacheDirectory(settingsOverride);
		return Task.Run(() => {
			int count = 0;
			long bytes = 0;
			try {
				if (Directory.Exists(dir)) {
					foreach (string file in Directory.EnumerateFiles(dir, "*.sfet", SearchOption.AllDirectories)) {
						try {
							FileInfo fi = new(file);
							if (fi.Exists) {
								count++;
								bytes += fi.Length;
							}
						} catch (Exception ex) {
							Debug.WriteLine(ex);
						}
					}
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
			return new ThumbnailDiskCacheStats(count, bytes, dir);
		});
	}

	public Task<int> ClearDiskCacheAsync(AppSettingsModel? settingsOverride = null) {
		string dir = GetEffectiveDiskCacheDirectory(settingsOverride);
		return Task.Run(() => {
			int deleted = 0;
			try {
				if (Directory.Exists(dir)) {
					foreach (string file in Directory.EnumerateFiles(dir, "*.sfet", SearchOption.AllDirectories)) {
						try {
							File.SetAttributes(file, FileAttributes.Normal);
							File.Delete(file);
							deleted++;
						} catch (Exception ex) {
							Debug.WriteLine(ex);
						}
					}
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
			return deleted;
		});
	}

	private void RunDecodeWorkerLoop(int workerSlot) {
		ChannelReader<ThumbnailRequest> highReader = highPriorityChannel.Reader;
		while (true) {
			try {
				// 1. 始终优先排空视口高优先级请求
				bool didWork = false;
				while (highReader.TryRead(out ThumbnailRequest highReq)) {
					didWork = true;
					if (pendingHighPriorityBuckets.TryGetValue(highReq.FullPath, out int latestBucket) && latestBucket > highReq.DecodeBucketPx) {
						highReq = highReq with { DecodeBucketPx = latestBucket };
					}
					_ = pendingHighPriorityBuckets.TryRemove(new KeyValuePair<string, int>(highReq.FullPath, highReq.DecodeBucketPx));
					if (ExplorerSelfHandleCoordinator.IsPathBlocked(highReq.FullPath)) {
						continue;
					}
					Volatile.Write(ref activeWorkerPaths[workerSlot], highReq.FullPath);
					try {
						if (!ExplorerSelfHandleCoordinator.IsPathBlocked(highReq.FullPath)) {
							DecodeSingleThumbnailSafe(in highReq);
						}
					} finally {
						Volatile.Write(ref activeWorkerPaths[workerSlot], null);
					}
				}

				// 2. 高优排空后，从当前活跃的全目录预生成低优队列取 1 项执行（每做完 1 项立刻回头检查高优队列）
				BatchPreGenSession? batch;
				lock (batchGate) {
					batch = activeBatchSession;
				}

				if (batch is not null && !batch.Cts.IsCancellationRequested) {
					_ = Interlocked.Increment(ref batch.ActiveWorkers);
					try {
						if (batch.Queue.TryDequeue(out ThumbnailRequest lowReq)) {
							didWork = true;
							if (!ExplorerSelfHandleCoordinator.IsPathBlocked(lowReq.FullPath)
								&& (!TryGetCachedInMemory(lowReq.FullPath, lowReq.ModifiedTicks, lowReq.SizeBytes, lowReq.DecodeBucketPx, out _, out _, out _, out bool already) || !already)) {
								Volatile.Write(ref activeWorkerPaths[workerSlot], lowReq.FullPath);
								try {
									if (!ExplorerSelfHandleCoordinator.IsPathBlocked(lowReq.FullPath)) {
										DecodeSingleThumbnailSafe(in lowReq);
									}
								} finally {
									Volatile.Write(ref activeWorkerPaths[workerSlot], null);
								}
							}

							int done = Interlocked.Increment(ref batch.CompletedCount);
							bool stillHasMore = !batch.Queue.IsEmpty;
							if (stillHasMore) {
								ReleaseWorkerSignals(1);
							}

							if (!batch.Cts.IsCancellationRequested) {
								PublishPreGenProgress(new ThumbnailPreGenProgress(done, batch.TotalCount, IsRunning: done < batch.TotalCount));
							}
						}
					} finally {
						int remWorkers = Interlocked.Decrement(ref batch.ActiveWorkers);
						if (batch.Queue.IsEmpty && remWorkers == 0 && !batch.Cts.IsCancellationRequested) {
							lock (batchGate) {
								if (ReferenceEquals(activeBatchSession, batch)) {
									activeBatchSession = null;
								}
							}
							PublishPreGenProgress(new ThumbnailPreGenProgress(batch.TotalCount, batch.TotalCount, IsRunning: false));
						}
					}
				}

				if (!didWork) {
					workerWakeSignal.Wait();
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
	}

	private void PublishPreGenProgress(ThumbnailPreGenProgress progress) {
		latestProgressSnapshot = progress;
		if (PreGenerationProgressChanged is null) {
			return;
		}

		if (Interlocked.CompareExchange(ref progressUiScheduled, 1, 0) == 0) {
			Dispatcher? uiDisp = Application.Current?.Dispatcher;
			if (uiDisp is not null && !uiDisp.HasShutdownStarted) {
				_ = uiDisp.BeginInvoke(() => {
					_ = Interlocked.Exchange(ref progressUiScheduled, 0);
					PreGenerationProgressChanged?.Invoke(latestProgressSnapshot);
				}, DispatcherPriority.Background);
			} else {
				_ = Interlocked.Exchange(ref progressUiScheduled, 0);
				PreGenerationProgressChanged?.Invoke(latestProgressSnapshot);
			}
		}
	}

	private void DecodeSingleThumbnailSafe(in ThumbnailRequest req) {
		if (req.SizeBytes <= 0 || req.SizeBytes > MaxDecodableImageBytes) {
			StoreInCache(req.FullPath, req.ModifiedTicks, req.SizeBytes, req.DecodeBucketPx, null, 0, 0);
			return;
		}

		AppSettingsModel settings = AppSettingsService.Instance.Model;
		bool allowDiskCache = ShouldUseDiskCacheForRequest(in req, settings);
		string? diskCacheFilePath = allowDiskCache ? BuildDiskCacheFilePath(in req, settings) : null;

		// 1. 先查集中式磁盘缓存（命中直接还原缩略图与内联原图宽高，免访问原文件）
		if (diskCacheFilePath is not null
			&& TryReadFromDiskCache(diskCacheFilePath, out BitmapSource? diskBmp, out int cachedNatW, out int cachedNatH, out int cachedEdgePx)
			&& diskBmp is not null
			&& cachedEdgePx >= req.DecodeBucketPx) {
			StoreInCache(req.FullPath, req.ModifiedTicks, req.SizeBytes, cachedEdgePx, diskBmp, cachedNatW, cachedNatH);
			AppLogger.Trace(AppLogCategory.Preview, $"缩略图磁盘缓存命中: \"{req.FullPath}\" ({cachedNatW}x{cachedNatH}, edge={cachedEdgePx}px)");
			EnqueueUiNotification(req.FullPath);
			return;
		}

		int natW = 0;
		int natH = 0;
		BitmapSource? decoded = null;

		if (ExplorerLocation.TryParseArchiveVirtualPath(req.FullPath, out string archFile, out string archInner)) {
			if (IsRasterImageExtension(req.Extension) && req.SizeBytes <= MaxMemoryBufferedImageBytes) {
				byte[]? archBytes = ArchiveFileSystemProvider.Instance.ReadEntryHeadBytes(
					archFile,
					archInner,
					(int)MaxMemoryBufferedImageBytes,
					out _,
					out bool archTruncated,
					out _
				);
				if (archBytes is not null && !archTruncated && archBytes.Length > 0) {
					try {
						using MemoryStream archMs = new(archBytes, writable: false);
						decoded = DecodeBitmapFromStream(archMs, req.DecodeBucketPx, ref natW, ref natH);
					} catch (Exception ex) {
						Debug.WriteLine(ex);
					}
				}
			}

			StoreInCache(req.FullPath, req.ModifiedTicks, req.SizeBytes, req.DecodeBucketPx, decoded, natW, natH);
			if (decoded is not null && diskCacheFilePath is not null) {
				TryWriteToDiskCache(diskCacheFilePath, decoded, req.Extension, req.DecodeBucketPx, natW, natH);
			}
			EnqueueUiNotification(req.FullPath);
			return;
		}

		if (IsRasterImageExtension(req.Extension)) {
			_ = TryReadImageDimensionsFast(req.FullPath, req.Extension, out natW, out natH);
			decoded = TryDecodeWicThumbnailZeroLock(req.FullPath, req.SizeBytes, req.DecodeBucketPx, ref natW, ref natH);
		}

		if (decoded is null && ShellThumbnailFallbackExtensions.Contains(req.Extension)) {
			decoded = TryExtractShellThumbnailOnly(req.FullPath, req.DecodeBucketPx);
		}

		StoreInCache(req.FullPath, req.ModifiedTicks, req.SizeBytes, req.DecodeBucketPx, decoded, natW, natH);
		if (decoded is not null) {
			AppLogger.Trace(AppLogCategory.Preview, $"缩略图解码完成: \"{req.FullPath}\" ({natW}x{natH}, bucket={req.DecodeBucketPx}px)");
			if (diskCacheFilePath is not null) {
				TryWriteToDiskCache(diskCacheFilePath, decoded, req.Extension, req.DecodeBucketPx, natW, natH);
			}
		}
		EnqueueUiNotification(req.FullPath);
	}

	private bool ShouldUseDiskCacheForRequest(in ThumbnailRequest req, AppSettingsModel settings) {
		if (!settings.EnableThumbnailDiskCache) {
			return false;
		}
		if (req.IsSearchContext && !settings.CacheThumbnailsSearchResults) {
			return false;
		}

		string path = req.FullPath;
		if (ExplorerLocation.TryParseArchiveVirtualPath(path, out string archHost, out _)) {
			path = archHost;
		}

		if (path.StartsWith(@"\\", StringComparison.Ordinal)) {
			return settings.CacheThumbnailsRemovableAndNetwork;
		}

		if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':') {
			char driveLetter = char.ToUpperInvariant(path[0]);
			DriveType dt = cachedDriveTypes.GetOrAdd(driveLetter, static ch => {
				try {
					return new DriveInfo($"{ch}:\\").DriveType;
				} catch (Exception ex) {
					Debug.WriteLine(ex);
					return DriveType.Fixed;
				}
			});

			if (dt is DriveType.Network or DriveType.Removable or DriveType.CDRom) {
				return settings.CacheThumbnailsRemovableAndNetwork;
			}
		}

		return settings.CacheThumbnailsLocalDisk;
	}

	private string BuildDiskCacheFilePath(in ThumbnailRequest req, AppSettingsModel? settingsOverride = null) {
		return BuildDiskCacheFilePathCore(
			req.FullPath,
			req.SizeBytes,
			req.ModifiedTicks,
			req.DecodeBucketPx,
			GetEffectiveDiskCacheDirectory(settingsOverride)
		);
	}

	public static string BuildDiskCacheFilePathCore(
		string fullPath,
		long sizeBytes,
		long modifiedTicks,
		int decodeBucketPx,
		string cacheRootDir
	) {
		string keyString = $"{fullPath.ToUpperInvariant()}|{sizeBytes}|{modifiedTicks}|{decodeBucketPx}";
		byte[] utf8 = Encoding.UTF8.GetBytes(keyString);
		string hashHex = XxHash3Algorithm.HashToHex(utf8);
		string shard = hashHex[..2];
		ulong lengthMix = (ulong)sizeBytes ^ ((ulong)modifiedTicks * 0x9E3779B185EBCA87UL);
		string fileName = $"{hashHex}_{lengthMix:x16}_{decodeBucketPx}.sfet";
		return Path.Combine(cacheRootDir, shard, fileName);
	}

	public static bool TryWriteToDiskCache(
		string cacheFilePath,
		BitmapSource bitmap,
		string? sourceExtension,
		int decodedEdgePx,
		int naturalWidth,
		int naturalHeight
	) {
		try {
			string? parentDir = Path.GetDirectoryName(cacheFilePath);
			if (string.IsNullOrEmpty(parentDir)) {
				return false;
			}
			_ = Directory.CreateDirectory(parentDir);

			bool keepAlpha = !string.IsNullOrEmpty(sourceExtension)
				&& AlphaCapableExtensions.Contains(sourceExtension)
				&& HasAlphaChannel(bitmap.Format);

			byte payloadFormat = keepAlpha ? PayloadFormatPng : PayloadFormatJpeg;
			BitmapEncoder encoder = keepAlpha
				? new PngBitmapEncoder()
				: new JpegBitmapEncoder { QualityLevel = 84 };
			encoder.Frames.Add(BitmapFrame.Create(bitmap));

			using MemoryStream payloadStream = new();
			encoder.Save(payloadStream);
			if (payloadStream.Length <= 0 || payloadStream.Length > 16 * 1024 * 1024) {
				return false;
			}

			Span<byte> hdr = stackalloc byte[DiskCacheHeaderSize];
			hdr.Clear();
			BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(0, 4), DiskCacheMagic);
			BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(4, 4), DiskCacheVersion);
			BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(8, 4), decodedEdgePx);
			BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(12, 4), naturalWidth);
			BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(16, 4), naturalHeight);
			hdr[20] = payloadFormat;

			string tempPath = $"{cacheFilePath}.{Environment.CurrentManagedThreadId}.{Guid.NewGuid():N}.tmp";
			try {
				using (FileStream fs = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 16384)) {
					fs.Write(hdr);
					payloadStream.Position = 0;
					payloadStream.CopyTo(fs);
				}
				File.Move(tempPath, cacheFilePath, overwrite: true);
				return true;
			} finally {
				if (File.Exists(tempPath)) {
					try {
						File.Delete(tempPath);
					} catch (Exception ex) {
						Debug.WriteLine(ex);
					}
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		}
	}

	public static bool TryReadFromDiskCache(
		string cacheFilePath,
		out BitmapSource? bitmap,
		out int naturalWidth,
		out int naturalHeight,
		out int decodedEdgePx
	) {
		bitmap = null;
		naturalWidth = 0;
		naturalHeight = 0;
		decodedEdgePx = 0;

		try {
			if (!File.Exists(cacheFilePath)) {
				return false;
			}

			byte[] allBytes;
			using (FileStream fs = new(
				cacheFilePath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete,
				bufferSize: 16384,
				FileOptions.SequentialScan
			)) {
				if (fs.Length <= DiskCacheHeaderSize || fs.Length > 16 * 1024 * 1024) {
					return false;
				}
				allBytes = new byte[(int)fs.Length];
				int offset = 0;
				while (offset < allBytes.Length) {
					int r = fs.Read(allBytes, offset, allBytes.Length - offset);
					if (r <= 0) {
						break;
					}
					offset += r;
				}
			}

			ReadOnlySpan<byte> hdr = allBytes.AsSpan(0, DiskCacheHeaderSize);
			if (BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(0, 4)) != DiskCacheMagic
				|| BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(4, 4)) != DiskCacheVersion) {
				return false;
			}

			decodedEdgePx = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(8, 4));
			naturalWidth = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(12, 4));
			naturalHeight = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(16, 4));

			using MemoryStream payloadMs = new(allBytes, DiskCacheHeaderSize, allBytes.Length - DiskCacheHeaderSize, writable: false);
			BitmapImage bmp = new();
			bmp.BeginInit();
			bmp.CacheOption = BitmapCacheOption.OnLoad;
			bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
			bmp.StreamSource = payloadMs;
			bmp.EndInit();
			bmp.Freeze();

			bitmap = bmp;
			return true;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		}
	}

	private static bool HasAlphaChannel(PixelFormat format) {
		return format == PixelFormats.Bgra32
			|| format == PixelFormats.Pbgra32
			|| format == PixelFormats.Rgba64
			|| format == PixelFormats.Prgba64
			|| format == PixelFormats.Rgba128Float
			|| format == PixelFormats.Indexed8
			|| format == PixelFormats.Indexed4
			|| format == PixelFormats.Indexed2
			|| format == PixelFormats.Indexed1;
	}

	private static BitmapSource? TryDecodeWicThumbnailZeroLock(
		string fullPath,
		long sizeBytes,
		int targetEdgePx,
		ref int naturalWidth,
		ref int naturalHeight
	) {
		try {
			if (sizeBytes <= MaxMemoryBufferedImageBytes) {
				byte[] rawBytes;
				using (FileStream fs = new(
					fullPath,
					FileMode.Open,
					FileAccess.Read,
					FileShare.ReadWrite | FileShare.Delete,
					bufferSize: 32768,
					FileOptions.SequentialScan
				)) {
					int len = (int)Math.Min(fs.Length, MaxMemoryBufferedImageBytes);
					rawBytes = new byte[len];
					int offset = 0;
					while (offset < len) {
						int r = fs.Read(rawBytes, offset, len - offset);
						if (r <= 0) {
							break;
						}
						offset += r;
					}
				}

				using MemoryStream ms = new(rawBytes, writable: false);
				return DecodeBitmapFromStream(ms, targetEdgePx, ref naturalWidth, ref naturalHeight);
			}

			using FileStream largeStream = new(
				fullPath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete,
				bufferSize: 65536,
				FileOptions.SequentialScan
			);
			return DecodeBitmapFromStream(largeStream, targetEdgePx, ref naturalWidth, ref naturalHeight);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return null;
		}
	}

	private static BitmapSource? DecodeBitmapFromStream(
		Stream stream,
		int targetEdgePx,
		ref int naturalWidth,
		ref int naturalHeight
	) {
		if (naturalWidth <= 0 || naturalHeight <= 0) {
			BitmapDecoder headerDecoder = BitmapDecoder.Create(
				stream,
				BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
				BitmapCacheOption.None
			);
			if (headerDecoder.Frames.Count > 0) {
				naturalWidth = headerDecoder.Frames[0].PixelWidth;
				naturalHeight = headerDecoder.Frames[0].PixelHeight;
			}
			stream.Position = 0;
		}

		BitmapImage bmp = new();
		bmp.BeginInit();
		bmp.CacheOption = BitmapCacheOption.OnLoad;
		bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
		bmp.StreamSource = stream;

		if (naturalWidth > 0 && naturalHeight > 0) {
			int maxNatural = Math.Max(naturalWidth, naturalHeight);
			if (maxNatural > targetEdgePx) {
				if (naturalWidth >= naturalHeight) {
					bmp.DecodePixelWidth = targetEdgePx;
				} else {
					bmp.DecodePixelHeight = targetEdgePx;
				}
			}
		} else {
			bmp.DecodePixelWidth = targetEdgePx;
		}

		bmp.EndInit();
		bmp.Freeze();

		if (naturalWidth <= 0 || naturalHeight <= 0) {
			naturalWidth = bmp.PixelWidth;
			naturalHeight = bmp.PixelHeight;
		}

		return bmp;
	}

	private void StoreInCache(
		string fullPath,
		long modTicks,
		long sizeBytes,
		int decodedEdgePx,
		BitmapSource? bitmap,
		int natW,
		int natH
	) {
		lock (lruGate) {
			if (lruMap.TryGetValue(fullPath, out LinkedListNode<CachedThumbnailRecord>? existingNode)) {
				CachedThumbnailRecord existing = existingNode.Value;
				existing.ModifiedTicks = modTicks;
				existing.SizeBytes = sizeBytes;
				if (decodedEdgePx >= existing.DecodedEdgePx || existing.Bitmap is null) {
					existing.DecodedEdgePx = decodedEdgePx;
					existing.Bitmap = bitmap;
				}
				if (natW > 0 && natH > 0) {
					existing.NaturalWidth = natW;
					existing.NaturalHeight = natH;
				}
				lruOrder.Remove(existingNode);
				lruOrder.AddFirst(existingNode);
				return;
			}

			if (lruMap.Count >= MaxCacheEntries && lruOrder.Last is not null) {
				LinkedListNode<CachedThumbnailRecord> evicted = lruOrder.Last;
				lruOrder.RemoveLast();
				_ = lruMap.Remove(evicted.Value.FullPath);
			}

			CachedThumbnailRecord record = new() {
				FullPath = fullPath,
				ModifiedTicks = modTicks,
				SizeBytes = sizeBytes,
				DecodedEdgePx = decodedEdgePx,
				Bitmap = bitmap,
				NaturalWidth = natW,
				NaturalHeight = natH,
			};
			lruMap[fullPath] = lruOrder.AddFirst(record);
		}
	}

	private void EnqueueUiNotification(string fullPath) {
		if (ThumbnailsUpdated is null) {
			return;
		}

		lock (notifyGate) {
			pendingUiNotifications.Add(fullPath);
		}

		if (Interlocked.CompareExchange(ref uiFlushScheduled, 1, 0) == 0) {
			Dispatcher? uiDisp = Application.Current?.Dispatcher;
			if (uiDisp is not null && !uiDisp.HasShutdownStarted) {
				_ = uiDisp.BeginInvoke(FlushUiNotifications, DispatcherPriority.Background);
			} else {
				FlushUiNotifications();
			}
		}
	}

	private void FlushUiNotifications() {
		_ = Interlocked.Exchange(ref uiFlushScheduled, 0);
		string[] batch;
		lock (notifyGate) {
			if (pendingUiNotifications.Count == 0) {
				return;
			}
			batch = pendingUiNotifications.ToArray();
			pendingUiNotifications.Clear();
		}
		ThumbnailsUpdated?.Invoke(batch);
	}

	/// <summary>
	/// 纯二进制文件头微秒级分辨率嗅探（仅读取前 64B ~ 32KB，零像素解码开销，覆盖 PNG / JPEG / GIF / BMP / WebP / ICO）。
	/// </summary>
	public bool TryReadImageDimensionsFast(string fullPath, string? extension, out int width, out int height) {
		width = 0;
		height = 0;

		if (string.IsNullOrWhiteSpace(fullPath)) {
			return false;
		}

		try {
			using FileStream fs = new(
				fullPath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete,
				bufferSize: 4096,
				FileOptions.SequentialScan
			);

			Span<byte> hdr = stackalloc byte[64];
			int read = fs.Read(hdr);
			if (read < 16) {
				return false;
			}

			if (read >= 24
				&& hdr[0] == 0x89 && hdr[1] == 0x50 && hdr[2] == 0x4E && hdr[3] == 0x47
				&& hdr[4] == 0x0D && hdr[5] == 0x0A && hdr[6] == 0x1A && hdr[7] == 0x0A) {
				int w = BinaryPrimitives.ReadInt32BigEndian(hdr.Slice(16, 4));
				int h = BinaryPrimitives.ReadInt32BigEndian(hdr.Slice(20, 4));
				if (w > 0 && h > 0) {
					width = w;
					height = h;
					return true;
				}
			}

			if (hdr[0] == (byte)'G' && hdr[1] == (byte)'I' && hdr[2] == (byte)'F' && hdr[3] == (byte)'8') {
				int w = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(6, 2));
				int h = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(8, 2));
				if (w > 0 && h > 0) {
					width = w;
					height = h;
					return true;
				}
			}

			if (read >= 26 && hdr[0] == (byte)'B' && hdr[1] == (byte)'M') {
				uint dibSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(14, 4));
				if (dibSize >= 40) {
					int w = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(18, 4));
					int h = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(22, 4)));
					if (w > 0 && h > 0 && w <= 65536 && h <= 65536) {
						width = w;
						height = h;
						return true;
					}
				}
			}

			if (read >= 30
				&& hdr[0] == (byte)'R' && hdr[1] == (byte)'I' && hdr[2] == (byte)'F' && hdr[3] == (byte)'F'
				&& hdr[8] == (byte)'W' && hdr[9] == (byte)'E' && hdr[10] == (byte)'B' && hdr[11] == (byte)'P') {
				if (hdr[12] == (byte)'V' && hdr[13] == (byte)'P' && hdr[14] == (byte)'8' && hdr[15] == (byte)' ' && hdr[23] == 0x9D && hdr[24] == 0x01 && hdr[25] == 0x2A) {
					width = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(26, 2)) & 0x3FFF;
					height = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(28, 2)) & 0x3FFF;
					return width > 0 && height > 0;
				}
				if (hdr[12] == (byte)'V' && hdr[13] == (byte)'P' && hdr[14] == (byte)'8' && hdr[15] == (byte)'L' && hdr[20] == 0x2F) {
					uint bits = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(21, 4));
					width = (int)(bits & 0x3FFF) + 1;
					height = (int)((bits >> 14) & 0x3FFF) + 1;
					return width > 0 && height > 0;
				}
				if (hdr[12] == (byte)'V' && hdr[13] == (byte)'P' && hdr[14] == (byte)'8' && hdr[15] == (byte)'X') {
					width = 1 + (hdr[24] | (hdr[25] << 8) | (hdr[26] << 16));
					height = 1 + (hdr[27] | (hdr[28] << 8) | (hdr[29] << 16));
					return width > 0 && height > 0;
				}
			}

			if (string.Equals(extension, ".ico", StringComparison.OrdinalIgnoreCase)
				&& hdr[0] == 0 && hdr[1] == 0 && hdr[2] == 1 && hdr[3] == 0) {
				int count = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(4, 2));
				if (count > 0 && count <= 64) {
					fs.Position = 6;
					Span<byte> dirEntry = stackalloc byte[16];
					int bestW = 0;
					int bestH = 0;
					for (int i = 0; i < count; i++) {
						if (fs.Read(dirEntry) < 16) {
							break;
						}
						int fw = dirEntry[0] == 0 ? 256 : dirEntry[0];
						int fh = dirEntry[1] == 0 ? 256 : dirEntry[1];
						if (fw * fh > bestW * bestH) {
							bestW = fw;
							bestH = fh;
						}
					}
					if (bestW > 0 && bestH > 0) {
						width = bestW;
						height = bestH;
						return true;
					}
				}
			}

			if (hdr[0] == 0xFF && hdr[1] == 0xD8) {
				return TryScanJpegSofDimensions(fs, out width, out height);
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		return false;
	}

	private static bool TryScanJpegSofDimensions(FileStream fs, out int width, out int height) {
		width = 0;
		height = 0;
		fs.Position = 2;
		Span<byte> markerBuf = stackalloc byte[9];

		for (int guard = 0; guard < 256 && fs.Position < fs.Length - 8; guard++) {
			int b = fs.ReadByte();
			if (b < 0) {
				return false;
			}
			if (b != 0xFF) {
				continue;
			}

			int marker;
			do {
				marker = fs.ReadByte();
			} while (marker == 0xFF);

			if (marker < 0 || marker is 0xD9 or 0xDA) {
				return false;
			}
			if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD8)) {
				continue;
			}

			if (fs.Read(markerBuf.Slice(0, 2)) < 2) {
				return false;
			}
			int segLen = BinaryPrimitives.ReadUInt16BigEndian(markerBuf.Slice(0, 2));
			if (segLen < 2) {
				return false;
			}

			bool isSof = (marker >= 0xC0 && marker <= 0xC3)
				|| (marker >= 0xC5 && marker <= 0xC7)
				|| (marker >= 0xC9 && marker <= 0xCB)
				|| (marker >= 0xCD && marker <= 0xCF);

			if (isSof && segLen >= 7) {
				if (fs.Read(markerBuf.Slice(0, 5)) < 5) {
					return false;
				}
				int h = BinaryPrimitives.ReadUInt16BigEndian(markerBuf.Slice(1, 2));
				int w = BinaryPrimitives.ReadUInt16BigEndian(markerBuf.Slice(3, 2));
				if (w > 0 && h > 0) {
					width = w;
					height = h;
					return true;
				}
				return false;
			}

			fs.Position += segLen - 2;
		}

		return false;
	}

	private static BitmapSource? TryExtractShellThumbnailOnly(string fullPath, int edgePx) {
		nint hBitmap = nint.Zero;
		IShellItemImageFactory? factory = null;
		try {
			Guid iid = typeof(IShellItemImageFactory).GUID;
			int hr = SHCreateItemFromParsingName(fullPath, nint.Zero, ref iid, out factory);
			if (hr != 0 || factory is null) {
				return null;
			}

			NativeSize sz = new() { cx = edgePx, cy = edgePx };
			hr = factory.GetImage(sz, 0x08, out hBitmap);
			if (hr != 0 || hBitmap == nint.Zero) {
				return null;
			}

			BitmapSource bmp = Imaging.CreateBitmapSourceFromHBitmap(
				hBitmap,
				nint.Zero,
				Int32Rect.Empty,
				BitmapSizeOptions.FromEmptyOptions()
			);
			bmp.Freeze();
			return bmp;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return null;
		} finally {
			if (hBitmap != nint.Zero) {
				_ = DeleteObject(hBitmap);
			}
			if (factory is not null && Marshal.IsComObject(factory)) {
				_ = Marshal.FinalReleaseComObject(factory);
			}
		}
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct NativeSize {
		public int cx;
		public int cy;
	}

	[ComImport]
	[Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	private interface IShellItemImageFactory {
		[PreserveSig]
		int GetImage([In] NativeSize size, [In] int flags, out nint phbm);
	}

	[DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	private static extern int SHCreateItemFromParsingName(
		[MarshalAs(UnmanagedType.LPWStr)] string pszPath,
		nint pbc,
		ref Guid riid,
		out IShellItemImageFactory? ppv
	);

	[DllImport("gdi32.dll", ExactSpelling = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool DeleteObject(nint hObject);
}
