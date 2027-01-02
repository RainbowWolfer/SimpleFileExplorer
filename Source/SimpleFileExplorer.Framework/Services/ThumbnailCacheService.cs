using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Framework.Utilities;
using System;
using System.Buffers;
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

	bool TryLookupCachedDimensions(string fullPath, long sizeBytes, long modifiedTicks, out int width, out int height);

	void PopulateKnownAspectRatios(FileEntry[] entries, double[] destinationRatios, Func<string, bool> isVideoExtension);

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

	void FlushDiskCacheToDisk();

	event Action<IReadOnlyList<string>>? ThumbnailsUpdated;

	event Action<ThumbnailPreGenProgress>? PreGenerationProgressChanged;
}

/// <summary>
/// 零文件锁高帧率缩略图异步解码、内存 LRU + 集中式分片磁盘缓存及全目录预生成服务（M10 / M22）：
/// 1. 图像一律以 <c>FileShare.ReadWrite | FileShare.Delete</c> 单次顺序读取至 <c>ArrayPool&lt;byte&gt;</c> 复用缓冲，内存内嗅探分辨率后直接 WIC 解码并 <c>Freeze()</c>，零重复打开文件、零 LOH 抖动；
/// 2. 集中式分片磁盘缓存（<c>ThumbnailCache\xx\*.sfet</c>）由独立后台写盘线程异步编码落盘，自动检测真实透明像素：纯不透明 PNG/WebP 改用高速 JPEG 编码，不阻塞视口解码线程；
/// 3. 自适应多核解码池 + 零卡顿全目录流式游标预生成，视口高优完成实时计入预生成进度且低优预生成不挤出视口热区缓存。
/// </summary>
public sealed class ThumbnailCacheService : IThumbnailCacheService {
	private const int MaxCacheEntries = 1536;
	private const int MinGuaranteedRamEntries = 96;
	private const long MaxRamCachePixelBytes = 384L * 1024L * 1024L;
	private const int WarmRamDuringPreGenCap = 256;
	private const int MaxViewportQueueDepth = 96;
	private const long MaxMemoryBufferedImageBytes = 20L * 1024L * 1024L;
	private const long MaxDecodableImageBytes = 128L * 1024L * 1024L;
	private const int SyncPreGenCountThreshold = 4096;
	private const int ProgressUiMinIntervalMs = 50;

	private static readonly int[] AllDecodeBucketsAscending = [256, 384, 512, 768, 1024];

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

	private static readonly int ViewportWorkerCount = Math.Clamp(Environment.ProcessorCount / 4, 2, 4);
	private static readonly int BatchWorkerCount = Math.Clamp(Environment.ProcessorCount / 4, 2, 4);
	private static readonly int TotalDecodeWorkerCount = ViewportWorkerCount + BatchWorkerCount;
	private static readonly int DiskWriterWorkerCount = 2;

	private static readonly ConcurrentDictionary<string, byte> EnsuredShardDirectories = new(StringComparer.OrdinalIgnoreCase);
	private static readonly ConcurrentDictionary<uint, byte> SessionUnsupportedOptionalBrands = new();

	internal enum SniffedHeaderKind : byte {
		UnrecognizedOrCorrupt = 0,
		StandardWicImage = 1,
		OptionalWicCodecImage = 2,
		MisnamedVideoContainer = 3,
	}

	private enum WicDecodeFailureKind : byte {
		None = 0,
		InvalidImageData = 1,
		MisnamedVideoContainer = 2,
		MissingOptionalCodec = 3,
		IoOrTransientError = 4,
	}

	public static ThumbnailCacheService Instance { get; } = new();

	private readonly record struct ThumbnailRequest(
		string FullPath,
		string Extension,
		long ModifiedTicks,
		long SizeBytes,
		int DecodeBucketPx,
		bool IsSearchContext
	);

	private readonly record struct DiskCacheWriteJob(
		string CacheRootDirectory,
		ThumbnailPackKey Key,
		BitmapSource Bitmap,
		string SourceExtension,
		int DecodedEdgePx,
		int NaturalWidth,
		int NaturalHeight
	);

	private sealed class BatchPreGenSession {
		public required CancellationTokenSource Cts { get; init; }
		public required IReadOnlyList<FileEntry> SourceEntries { get; init; }
		public required int DecodeBucketPx { get; init; }
		public required bool IsSearchContext { get; init; }
		public required bool ForceAll { get; init; }
		public required int MaxItemsCap { get; init; }
		public ConcurrentDictionary<string, byte> HighPriorityCredited { get; } = new(StringComparer.OrdinalIgnoreCase);
		public ConcurrentQueue<string> BlockedPrefixes { get; } = new();
		public int NextScanIndex = -1;
		public int DispatchedCount;
		public int TotalCount;
		public int TotalCountReady;
		public int ScanExhausted;
		public int CompletedCount;
		public int ActiveWorkers;
		public int Finalized;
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
	private long currentRamPixelBytes;

	private string? cachedCustomDirRaw;
	private string? cachedEffectiveCacheDir;

	private readonly object viewportGate = new();
	private readonly LinkedList<ThumbnailRequest> viewportStack = new();
	private readonly Dictionary<string, LinkedListNode<ThumbnailRequest>> viewportMap =
		new(MaxViewportQueueDepth + 8, StringComparer.OrdinalIgnoreCase);

	private readonly Channel<DiskCacheWriteJob> diskWriteChannel;
	private int activeDiskWriteJobs;
	private readonly object packStoreGate = new();
	private ThumbnailPackStore? activePackStore;
	private int asyncPackStoreInitScheduled;
	private readonly SemaphoreSlim batchWakeSignal = new(0, int.MaxValue);
	private readonly string?[] activeWorkerPaths;

	private readonly object batchGate = new();
	private BatchPreGenSession? activeBatchSession;
	private int progressUiScheduled;
	private long lastProgressUiTickMs;
	private ThumbnailPreGenProgress latestProgressSnapshot;

	private readonly object notifyGate = new();
	private readonly List<string> pendingUiNotifications = [];
	private int uiFlushScheduled;

	private readonly ConcurrentDictionary<char, DriveType> cachedDriveTypes = new();

	public event Action<IReadOnlyList<string>>? ThumbnailsUpdated;

	public event Action<ThumbnailPreGenProgress>? PreGenerationProgressChanged;

	private ThumbnailCacheService() {
		activeWorkerPaths = new string?[TotalDecodeWorkerCount];

		diskWriteChannel = Channel.CreateBounded<DiskCacheWriteJob>(new BoundedChannelOptions(256) {
			SingleReader = false,
			SingleWriter = false,
			FullMode = BoundedChannelFullMode.DropOldest,
		});

		for (int i = 0; i < ViewportWorkerCount; i++) {
			int workerSlot = i;
			Thread worker = new(() => RunViewportWorkerLoop(workerSlot)) {
				Name = $"SFE-ThumbViewport-{i + 1}",
				IsBackground = true,
			};
			worker.SetApartmentState(ApartmentState.STA);
			worker.Start();
		}

		for (int i = 0; i < BatchWorkerCount; i++) {
			int workerSlot = ViewportWorkerCount + i;
			Thread worker = new(() => RunBatchWorkerLoop(workerSlot)) {
				Name = $"SFE-ThumbPreGen-{i + 1}",
				IsBackground = true,
				Priority = ThreadPriority.BelowNormal,
			};
			worker.SetApartmentState(ApartmentState.STA);
			worker.Start();
		}

		for (int i = 0; i < DiskWriterWorkerCount; i++) {
			Thread writer = new(RunDiskCacheWriterLoop) {
				Name = $"SFE-ThumbnailDiskWriter-{i + 1}",
				IsBackground = true,
				Priority = ThreadPriority.BelowNormal,
			};
			writer.Start();
		}
	}

	public bool IsRasterImageExtension(string? extension) => !string.IsNullOrEmpty(extension) && RasterImageExtensions.Contains(extension);

	public bool IsThumbnailSupportedExtension(string? extension) => !string.IsNullOrEmpty(extension)
			&& (RasterImageExtensions.Contains(extension)
				|| ShellThumbnailFallbackExtensions.Contains(extension)
				|| PluginManagerService.Instance.HasThumbnailPluginForExtension(extension));

	/// <summary>
	/// 统一视口绘制与后台预生成的解码分辨率分桶，避免两者命中不同分桶造成双倍读盘与重复解码。
	/// </summary>
	public static int ComputeTargetDecodeEdgePx(int cardWidthDip, int cardHeightDip, double pixelsPerDip) {
		double dpi = pixelsPerDip > 0.5 ? pixelsPerDip : 1.0;
		int w = ThumbnailSizePresetModel.ClampDimension(cardWidthDip);
		int h = ThumbnailSizePresetModel.ResolveHeight(w, cardHeightDip);
		int requestedPx = (int)Math.Ceiling(Math.Max(w, h) * dpi);
		return QuantizeDecodeBucket(requestedPx);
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
		bool isPluginThumb = !isRaster && PluginManagerService.Instance.HasThumbnailPluginForExtension(ext);
		bool isShellThumb = !isRaster && !isPluginThumb && ShellThumbnailFallbackExtensions.Contains(ext);
		if (!isRaster && !isShellThumb && !isPluginThumb) {
			return default;
		}

		int bucketPx = QuantizeDecodeBucket(requestedDecodePixelEdge);
		long modTicks = entry.ModifiedTime.Ticks;
		long sizeBytes = entry.SizeBytes;

		if (TryGetCachedInMemory(entry.FullPath, modTicks, sizeBytes, bucketPx, out BitmapSource? existingBitmap, out int natW, out int natH, out bool foundExactOrHigher)
			&& foundExactOrHigher) {
			return new ThumbnailVisualSnapshot(existingBitmap, natW, natH, isRaster, IsPending: false);
		}

		if ((natW <= 0 || natH <= 0) && isRaster) {
			_ = TryLookupCachedDimensions(entry.FullPath, sizeBytes, modTicks, out natW, out natH);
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

			currentRamPixelBytes = Math.Max(0L, currentRamPixelBytes - EstimateBitmapPixelBytes(rec.Bitmap));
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
		if (entries is null || entries.Count == 0) {
			CancelFolderPreGeneration();
			return;
		}

		int bucketPx = QuantizeDecodeBucket(requestedDecodePixelEdge);
		if (!forceAll && entries is FileEntry[] incomingArray) {
			lock (batchGate) {
				if (activeBatchSession is not null
					&& !activeBatchSession.Cts.IsCancellationRequested
					&& Volatile.Read(ref activeBatchSession.Finalized) == 0
					&& ReferenceEquals(activeBatchSession.SourceEntries, incomingArray)
					&& activeBatchSession.DecodeBucketPx >= bucketPx) {
					return;
				}
			}
		}

		CancelFolderPreGeneration();

		IReadOnlyList<FileEntry> snapshot = entries is FileEntry[] ? entries : [.. entries];
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		int maxCap = (!forceAll && !settings.EnableThumbnailDiskCache) ? MaxCacheEntries : int.MaxValue;

		BatchPreGenSession session = new() {
			Cts = new CancellationTokenSource(),
			SourceEntries = snapshot,
			DecodeBucketPx = bucketPx,
			IsSearchContext = isSearchContext,
			ForceAll = forceAll,
			MaxItemsCap = maxCap,
		};

		if (snapshot.Count <= SyncPreGenCountThreshold) {
			int eligible = CountEligibleEntries(snapshot, maxCap, CancellationToken.None);
			if (eligible == 0) {
				session.Cts.Dispose();
				PublishPreGenProgress(new ThumbnailPreGenProgress(0, 0, IsRunning: false), forceImmediate: true);
				return;
			}
			session.TotalCount = eligible;
			session.TotalCountReady = 1;
		}

		lock (batchGate) {
			activeBatchSession = session;
		}

		if (session.TotalCountReady == 1) {
			PublishPreGenProgress(new ThumbnailPreGenProgress(0, session.TotalCount, IsRunning: true), forceImmediate: true);
		} else {
			// 超大目录（如 36 万文件展开视图）零阻塞后台统计总数，同时立刻唤醒解码线程开工
			_ = Task.Run(() => {
				int eligible = CountEligibleEntries(snapshot, maxCap, session.Cts.Token);
				if (session.Cts.IsCancellationRequested) {
					return;
				}
				Volatile.Write(ref session.TotalCount, eligible);
				Volatile.Write(ref session.TotalCountReady, 1);

				if (eligible == 0) {
					TryFinalizeBatchSession(session);
					return;
				}

				int curDone = Math.Min(Volatile.Read(ref session.CompletedCount), eligible);
				if (Volatile.Read(ref session.ScanExhausted) == 1 && Volatile.Read(ref session.ActiveWorkers) == 0) {
					TryFinalizeBatchSession(session);
				} else {
					PublishPreGenProgress(new ThumbnailPreGenProgress(curDone, eligible, IsRunning: curDone < eligible), forceImmediate: true);
				}
			});
		}

		ReleaseBatchSignals(BatchWorkerCount);
	}

	private int CountEligibleEntries(IReadOnlyList<FileEntry> entries, int maxCap, CancellationToken ct) {
		int count = 0;
		for (int i = 0; i < entries.Count; i++) {
			if ((i & 4095) == 0 && ct.IsCancellationRequested) {
				return 0;
			}
			FileEntry entry = entries[i];
			if (entry.Kind != FileEntryKind.File || entry.SizeBytes <= 0 || string.IsNullOrEmpty(entry.FullPath)) {
				continue;
			}
			if (!IsThumbnailSupportedExtension(entry.Extension)) {
				continue;
			}
			count++;
			if (count >= maxCap) {
				return maxCap;
			}
		}
		return count;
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
			PublishPreGenProgress(new ThumbnailPreGenProgress(0, 0, IsRunning: false), forceImmediate: true);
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
		lock (viewportGate) {
			LinkedListNode<ThumbnailRequest>? node = viewportStack.First;
			while (node is not null) {
				LinkedListNode<ThumbnailRequest>? next = node.Next;
				if (ExplorerSelfHandleCoordinator.IsSameOrDescendantOfAny(node.Value.FullPath, normalizedTargets)) {
					viewportStack.Remove(node);
					_ = viewportMap.Remove(node.Value.FullPath);
				}
				node = next;
			}
		}

		BatchPreGenSession? batch;
		lock (batchGate) {
			batch = activeBatchSession;
		}
		if (batch is not null && !batch.Cts.IsCancellationRequested) {
			for (int i = 0; i < normalizedTargets.Count; i++) {
				if (!string.IsNullOrWhiteSpace(normalizedTargets[i])) {
					batch.BlockedPrefixes.Enqueue(normalizedTargets[i]);
				}
			}
		}
	}

	private static bool IsBlockedByBatchPrefixes(BatchPreGenSession batch, string fullPath) {
		if (batch.BlockedPrefixes.IsEmpty) {
			return false;
		}
		foreach (string prefix in batch.BlockedPrefixes) {
			if (ExplorerSelfHandleCoordinator.IsSameOrDescendantOfAny(fullPath, [prefix])) {
				return true;
			}
		}
		return false;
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
		if (requestedPx <= 512) {
			return 512;
		}
		if (requestedPx <= 768) {
			return 768;
		}
		return 1024;
	}

	private void QueueHighPriorityDecode(
		string fullPath,
		string ext,
		long modTicks,
		long sizeBytes,
		int bucketPx,
		bool isSearchContext
	) {
		ThumbnailRequest req = new(fullPath, ext, modTicks, sizeBytes, bucketPx, isSearchContext);
		lock (viewportGate) {
			if (viewportMap.TryGetValue(fullPath, out LinkedListNode<ThumbnailRequest>? existing)) {
				if (existing.Value.DecodeBucketPx < bucketPx) {
					existing.Value = req;
				}
				if (!ReferenceEquals(viewportStack.First, existing)) {
					viewportStack.Remove(existing);
					viewportStack.AddFirst(existing);
				}
				return;
			}

			if (viewportMap.Count >= MaxViewportQueueDepth && viewportStack.Last is not null) {
				LinkedListNode<ThumbnailRequest> oldest = viewportStack.Last;
				viewportStack.RemoveLast();
				_ = viewportMap.Remove(oldest.Value.FullPath);
			}

			viewportMap[fullPath] = viewportStack.AddFirst(req);
			Monitor.Pulse(viewportGate);
		}
	}

	private bool TryPopViewportRequest(bool waitIfEmpty, out ThumbnailRequest request) {
		lock (viewportGate) {
			if (!waitIfEmpty) {
				if (viewportStack.First is null) {
					request = default;
					return false;
				}
			} else {
				while (viewportStack.First is null) {
					Monitor.Wait(viewportGate);
				}
			}

			LinkedListNode<ThumbnailRequest> top = viewportStack.First!;
			viewportStack.RemoveFirst();
			_ = viewportMap.Remove(top.Value.FullPath);
			request = top.Value;
			return true;
		}
	}

	private void ReleaseBatchSignals(int count) {
		if (count <= 0) {
			return;
		}
		try {
			batchWakeSignal.Release(count);
		} catch (SemaphoreFullException ex) {
			Debug.WriteLine(ex);
		}
	}

	public void ClearCache() {
		CancelFolderPreGeneration();
		lock (lruGate) {
			lruMap.Clear();
			lruOrder.Clear();
			currentRamPixelBytes = 0L;
		}
		lock (viewportGate) {
			viewportStack.Clear();
			viewportMap.Clear();
		}
		SessionUnsupportedOptionalBrands.Clear();

		WaitForPendingDiskWrites(timeoutMs: 300);
		ThumbnailPackStore? oldStore;
		lock (packStoreGate) {
			oldStore = activePackStore;
			activePackStore = null;
		}
		oldStore?.Dispose();
	}

	public void FlushDiskCacheToDisk() {
		WaitForPendingDiskWrites(timeoutMs: 400);
		ThumbnailPackStore? current;
		lock (packStoreGate) {
			current = activePackStore;
		}
		current?.FlushAndReleaseHandles(forceCheckpoint: true);
	}

	private void WaitForPendingDiskWrites(int timeoutMs) {
		long deadline = Environment.TickCount64 + Math.Max(10, timeoutMs);
		while ((diskWriteChannel.Reader.Count > 0 || Volatile.Read(ref activeDiskWriteJobs) > 0)
			&& Environment.TickCount64 < deadline) {
			Thread.Sleep(8);
		}
	}

	internal ThumbnailPackStore GetOrOpenPackStore(string cacheRootDir, bool autoStartCompaction = true) {
		if (AppManagerEx.Instance.IsIsolatedVerifySession) {
			autoStartCompaction = false;
		}
		string normalized = ExplorerLocation.NormalizeLocalPath(cacheRootDir);
		lock (packStoreGate) {
			if (activePackStore is not null
				&& string.Equals(activePackStore.RootDirectory, normalized, StringComparison.OrdinalIgnoreCase)) {
				if (autoStartCompaction && activePackStore.HasPendingLegacySfetFiles) {
					activePackStore.StartBackgroundLegacyCompactionIfNeeded();
				}
				return activePackStore;
			}

			ThumbnailPackStore? replaced = activePackStore;
			activePackStore = new ThumbnailPackStore(normalized, ThumbnailPackStore.DefaultMaxPackFileBytes, autoStartCompaction);
			replaced?.Dispose();
			return activePackStore;
		}
	}

	private ThumbnailPackStore? TryGetReadyPackStoreNonBlocking(string cacheRootDir) {
		ThumbnailPackStore? ready;
		lock (packStoreGate) {
			ready = activePackStore;
		}
		if (ready is not null && string.Equals(ready.RootDirectory, cacheRootDir, StringComparison.OrdinalIgnoreCase)) {
			return ready;
		}

		if (Interlocked.CompareExchange(ref asyncPackStoreInitScheduled, 1, 0) == 0) {
			string targetDir = cacheRootDir;
			_ = Task.Run(() => {
				try {
					_ = GetOrOpenPackStore(targetDir, autoStartCompaction: true);
				} catch (Exception ex) {
					Debug.WriteLine(ex);
				} finally {
					_ = Interlocked.Exchange(ref asyncPackStoreInitScheduled, 0);
				}
			});
		}
		return null;
	}

	public bool TryLookupCachedDimensions(string fullPath, long sizeBytes, long modifiedTicks, out int width, out int height) {
		width = 0;
		height = 0;
		if (string.IsNullOrEmpty(fullPath) || sizeBytes <= 0) {
			return false;
		}

		if (TryLookupInMemoryDimensionsOnly(fullPath, modifiedTicks, sizeBytes, out width, out height)) {
			return true;
		}

		AppSettingsModel settings = AppSettingsService.Instance.Model;
		if (!settings.EnableThumbnailDiskCache) {
			return false;
		}

		string cacheDir = GetEffectiveDiskCacheDirectory(settings);
		ThumbnailPackStore? readyStore = TryGetReadyPackStoreNonBlocking(cacheDir);
		return readyStore is not null && readyStore.TryLookupDimensions(fullPath, sizeBytes, modifiedTicks, out width, out height);
	}

	private bool TryLookupInMemoryDimensionsOnly(string fullPath, long modifiedTicks, long sizeBytes, out int width, out int height) {
		width = 0;
		height = 0;
		lock (lruGate) {
			if (lruMap.TryGetValue(fullPath, out LinkedListNode<CachedThumbnailRecord>? node)) {
				CachedThumbnailRecord rec = node.Value;
				if (rec.ModifiedTicks == modifiedTicks && rec.SizeBytes == sizeBytes && rec.NaturalWidth > 0 && rec.NaturalHeight > 0) {
					width = rec.NaturalWidth;
					height = rec.NaturalHeight;
					return true;
				}
			}
		}
		return false;
	}

	/// <summary>
	/// 批量高速填充瀑布流原图宽高比：单次解析缓存目录与分卷内存索引引用，大目录自动多核无锁并发查询，消除逐项重复锁与系统调用开销。
	/// </summary>
	public void PopulateKnownAspectRatios(FileEntry[] entries, double[] destinationRatios, Func<string, bool> isVideoExtension) {
		if (entries is null || destinationRatios is null || isVideoExtension is null) {
			return;
		}
		int count = Math.Min(entries.Length, destinationRatios.Length);
		if (count <= 0) {
			return;
		}

		AppSettingsModel settings = AppSettingsService.Instance.Model;
		ThumbnailPackStore? readyStore = settings.EnableThumbnailDiskCache
			? TryGetReadyPackStoreNonBlocking(GetEffectiveDiskCacheDirectory(settings))
			: null;
		bool hasAnyLru;
		lock (lruGate) {
			hasAnyLru = lruMap.Count > 0;
		}

		double ResolveSingle(in FileEntry entry) {
			if (entry.Kind != FileEntryKind.File || entry.SizeBytes <= 0 || string.IsNullOrEmpty(entry.FullPath)) {
				return 1.0;
			}
			string ext = entry.Extension;
			bool isVideo = isVideoExtension(ext);
			bool isSupportedThumb = !string.IsNullOrEmpty(ext)
				&& (RasterImageExtensions.Contains(ext)
					|| ShellThumbnailFallbackExtensions.Contains(ext)
					|| PluginManagerService.Instance.HasThumbnailPluginForExtension(ext));
			if (!isSupportedThumb && !isVideo) {
				return 1.0;
			}

			long modTicks = entry.ModifiedTime.Ticks;
			if (readyStore is not null
				&& readyStore.TryLookupDimensions(entry.FullPath, entry.SizeBytes, modTicks, out int pw, out int ph)
				&& pw > 0 && ph > 0) {
				return (double)pw / ph;
			}

			if (hasAnyLru && TryLookupInMemoryDimensionsOnly(entry.FullPath, modTicks, entry.SizeBytes, out int mw, out int mh)) {
				return (double)mw / mh;
			}

			return isVideo ? 1.5 : 1.0;
		}

		if (count >= 4096) {
			_ = Parallel.ForEach(Partitioner.Create(0, count, 2048), range => {
				for (int i = range.Item1; i < range.Item2; i++) {
					destinationRatios[i] = ResolveSingle(in entries[i]);
				}
			});
		} else {
			for (int i = 0; i < count; i++) {
				destinationRatios[i] = ResolveSingle(in entries[i]);
			}
		}
	}

	public string GetEffectiveDiskCacheDirectory(AppSettingsModel? settingsOverride = null) {
		AppSettingsModel settings = settingsOverride ?? AppSettingsService.Instance.Model;
		string rawCustom = settings.CustomThumbnailCacheDirectory ?? string.Empty;
		if (rawCustom.Length == 0) {
			return FolderConfig.DefaultThumbnailCacheFolder;
		}

		string? snapRaw = Volatile.Read(ref cachedCustomDirRaw);
		string? snapEffective = Volatile.Read(ref cachedEffectiveCacheDir);
		if (snapEffective is not null && string.Equals(snapRaw, rawCustom, StringComparison.Ordinal)) {
			return snapEffective;
		}

		string custom = rawCustom.Trim();
		string resolved = FolderConfig.DefaultThumbnailCacheFolder;
		if (!string.IsNullOrEmpty(custom)) {
			try {
				string expanded = Environment.ExpandEnvironmentVariables(custom);
				if (Path.IsPathRooted(expanded)) {
					resolved = ExplorerLocation.NormalizeLocalPath(expanded);
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}

		Volatile.Write(ref cachedCustomDirRaw, rawCustom);
		Volatile.Write(ref cachedEffectiveCacheDir, resolved);
		return resolved;
	}

	public Task<ThumbnailDiskCacheStats> QueryDiskCacheStatsAsync(AppSettingsModel? settingsOverride = null) {
		string dir = ExplorerLocation.NormalizeLocalPath(GetEffectiveDiskCacheDirectory(settingsOverride));
		return Task.Run(() => {
			ThumbnailPackStore? active;
			lock (packStoreGate) {
				active = activePackStore;
			}
			if (active is not null && string.Equals(active.RootDirectory, dir, StringComparison.OrdinalIgnoreCase)) {
				return active.QueryStats();
			}

			using ThumbnailPackStore tempStore = new(dir, ThumbnailPackStore.DefaultMaxPackFileBytes, autoStartCompaction: false);
			return tempStore.QueryStats();
		});
	}

	public Task<int> ClearDiskCacheAsync(AppSettingsModel? settingsOverride = null) {
		string dir = ExplorerLocation.NormalizeLocalPath(GetEffectiveDiskCacheDirectory(settingsOverride));
		return Task.Run(() => {
			WaitForPendingDiskWrites(timeoutMs: 300);
			EnsuredShardDirectories.Clear();

			ThumbnailPackStore? active;
			lock (packStoreGate) {
				active = activePackStore;
			}
			if (active is not null && string.Equals(active.RootDirectory, dir, StringComparison.OrdinalIgnoreCase)) {
				return active.ClearAllDiskFiles();
			}

			using ThumbnailPackStore tempStore = new(dir, ThumbnailPackStore.DefaultMaxPackFileBytes, autoStartCompaction: false);
			return tempStore.ClearAllDiskFiles();
		});
	}

	private void RunViewportWorkerLoop(int workerSlot) {
		while (true) {
			try {
				if (TryPopViewportRequest(waitIfEmpty: true, out ThumbnailRequest highReq)) {
					ProcessHighPriorityRequest(workerSlot, highReq);
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
	}

	private void ProcessHighPriorityRequest(int workerSlot, ThumbnailRequest highReq) {
		try {
			if (ExplorerSelfHandleCoordinator.IsPathBlocked(highReq.FullPath)) {
				return;
			}
			Volatile.Write(ref activeWorkerPaths[workerSlot], highReq.FullPath);
			try {
				if (!ExplorerSelfHandleCoordinator.IsPathBlocked(highReq.FullPath)) {
					DecodeSingleThumbnailSafe(in highReq, isHighPriority: true, forceDiskReencode: false);
					CreditHighPriorityCompletionToActiveBatch(in highReq);
				}
			} finally {
				Volatile.Write(ref activeWorkerPaths[workerSlot], null);
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private void RunBatchWorkerLoop(int workerSlot) {
		while (true) {
			try {
				// 1. 后台预生成线程每次开工前同样先协助排空当前屏幕可见的 LIFO 视口栈
				while (TryPopViewportRequest(waitIfEmpty: false, out ThumbnailRequest highReq)) {
					ProcessHighPriorityRequest(workerSlot, highReq);
				}

				BatchPreGenSession? batch;
				lock (batchGate) {
					batch = activeBatchSession;
				}

				bool didWork = false;
				if (batch is not null && !batch.Cts.IsCancellationRequested && Volatile.Read(ref batch.ScanExhausted) == 0) {
					_ = Interlocked.Increment(ref batch.ActiveWorkers);
					try {
						if (TryClaimNextBatchRequest(batch, out ThumbnailRequest lowReq)) {
							didWork = true;
							bool alreadyCreditedByViewport = batch.HighPriorityCredited.TryRemove(lowReq.FullPath, out _);
							if (!alreadyCreditedByViewport) {
								if (!ExplorerSelfHandleCoordinator.IsPathBlocked(lowReq.FullPath)
									&& !IsBlockedByBatchPrefixes(batch, lowReq.FullPath)
									&& (batch.ForceAll
										|| !TryGetCachedInMemory(lowReq.FullPath, lowReq.ModifiedTicks, lowReq.SizeBytes, lowReq.DecodeBucketPx, out _, out _, out _, out bool already)
										|| !already)) {
									Volatile.Write(ref activeWorkerPaths[workerSlot], lowReq.FullPath);
									try {
										if (!ExplorerSelfHandleCoordinator.IsPathBlocked(lowReq.FullPath)
											&& !IsBlockedByBatchPrefixes(batch, lowReq.FullPath)) {
											DecodeSingleThumbnailSafe(in lowReq, isHighPriority: false, forceDiskReencode: batch.ForceAll);
										}
									} finally {
										Volatile.Write(ref activeWorkerPaths[workerSlot], null);
									}
								}

								int done = Interlocked.Increment(ref batch.CompletedCount);
								ReportBatchProgressIfReady(batch, done);
							}

							if (Volatile.Read(ref batch.ScanExhausted) == 0 && !batch.Cts.IsCancellationRequested) {
								ReleaseBatchSignals(1);
							}
						}
					} finally {
						int remWorkers = Interlocked.Decrement(ref batch.ActiveWorkers);
						if (Volatile.Read(ref batch.ScanExhausted) == 1 && remWorkers == 0 && !batch.Cts.IsCancellationRequested) {
							if (Volatile.Read(ref batch.TotalCountReady) == 1) {
								TryFinalizeBatchSession(batch);
							}
						}
					}
				}

				if (!didWork) {
					batchWakeSignal.Wait();
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
	}

	private bool TryClaimNextBatchRequest(BatchPreGenSession batch, out ThumbnailRequest request) {
		request = default;
		IReadOnlyList<FileEntry> entries = batch.SourceEntries;
		int count = entries.Count;

		while (!batch.Cts.IsCancellationRequested) {
			int idx = Interlocked.Increment(ref batch.NextScanIndex);
			if (idx >= count) {
				Volatile.Write(ref batch.ScanExhausted, 1);
				return false;
			}

			FileEntry entry = entries[idx];
			if (entry.Kind != FileEntryKind.File || entry.SizeBytes <= 0 || string.IsNullOrEmpty(entry.FullPath)) {
				continue;
			}
			if (!IsThumbnailSupportedExtension(entry.Extension)) {
				continue;
			}

			if (batch.MaxItemsCap < int.MaxValue) {
				int dispatched = Interlocked.Increment(ref batch.DispatchedCount);
				if (dispatched > batch.MaxItemsCap) {
					Volatile.Write(ref batch.ScanExhausted, 1);
					return false;
				}
			}

			request = new ThumbnailRequest(
				FullPath: entry.FullPath,
				Extension: entry.Extension,
				ModifiedTicks: entry.ModifiedTime.Ticks,
				SizeBytes: entry.SizeBytes,
				DecodeBucketPx: batch.DecodeBucketPx,
				IsSearchContext: batch.IsSearchContext
			);
			return true;
		}

		return false;
	}

	private void CreditHighPriorityCompletionToActiveBatch(in ThumbnailRequest highReq) {
		BatchPreGenSession? batch;
		lock (batchGate) {
			batch = activeBatchSession;
		}
		if (batch is null || batch.Cts.IsCancellationRequested || highReq.DecodeBucketPx < batch.DecodeBucketPx) {
			return;
		}
		if (batch.HighPriorityCredited.TryAdd(highReq.FullPath, 0)) {
			int done = Interlocked.Increment(ref batch.CompletedCount);
			ReportBatchProgressIfReady(batch, done);
		}
	}

	private void ReportBatchProgressIfReady(BatchPreGenSession batch, int completed) {
		if (batch.Cts.IsCancellationRequested || Volatile.Read(ref batch.TotalCountReady) == 0) {
			return;
		}
		int total = Volatile.Read(ref batch.TotalCount);
		if (total <= 0) {
			return;
		}
		int clamped = Math.Min(completed, total);
		PublishPreGenProgress(new ThumbnailPreGenProgress(clamped, total, IsRunning: clamped < total), forceImmediate: clamped <= 1 || clamped >= total);
	}

	private void TryFinalizeBatchSession(BatchPreGenSession batch) {
		if (Interlocked.CompareExchange(ref batch.Finalized, 1, 0) != 0) {
			return;
		}
		lock (batchGate) {
			if (ReferenceEquals(activeBatchSession, batch)) {
				activeBatchSession = null;
			}
		}
		int total = Volatile.Read(ref batch.TotalCount);
		PublishPreGenProgress(new ThumbnailPreGenProgress(total, total, IsRunning: false), forceImmediate: true);
	}

	private void RunDiskCacheWriterLoop() {
		ChannelReader<DiskCacheWriteJob> reader = diskWriteChannel.Reader;
		using MemoryStream reusableEncodeStream = new(32768);
		try {
			while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult()) {
				while (reader.TryRead(out DiskCacheWriteJob job)) {
					_ = Interlocked.Increment(ref activeDiskWriteJobs);
					try {
						WriteThumbnailToPackStore(in job, reusableEncodeStream);
					} catch (Exception ex) {
						Debug.WriteLine(ex);
					} finally {
						_ = Interlocked.Decrement(ref activeDiskWriteJobs);
					}
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private void WriteThumbnailToPackStore(in DiskCacheWriteJob job, MemoryStream payloadStream) {
		ThumbnailPackStore store = GetOrOpenPackStore(job.CacheRootDirectory, autoStartCompaction: true);
		payloadStream.Position = 0;
		payloadStream.SetLength(0);

		if (!TryEncodeThumbnailPayload(job.Bitmap, job.SourceExtension, payloadStream, out byte payloadFormat)) {
			return;
		}

		if (!payloadStream.TryGetBuffer(out ArraySegment<byte> seg) || seg.Array is null || seg.Count <= 0) {
			return;
		}

		_ = store.TryAppendPayload(
			job.Key,
			seg.Array.AsSpan(seg.Offset, seg.Count),
			payloadFormat,
			ThumbnailPackStore.EntryFlagNone,
			job.DecodedEdgePx,
			job.NaturalWidth,
			job.NaturalHeight
		);
	}

	private void PublishPreGenProgress(ThumbnailPreGenProgress progress, bool forceImmediate = false) {
		latestProgressSnapshot = progress;
		if (PreGenerationProgressChanged is null) {
			return;
		}

		long now = Environment.TickCount64;
		if (!forceImmediate && (now - Volatile.Read(ref lastProgressUiTickMs)) < ProgressUiMinIntervalMs) {
			return;
		}

		if (Interlocked.CompareExchange(ref progressUiScheduled, 1, 0) == 0) {
			Volatile.Write(ref lastProgressUiTickMs, now);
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

	private int GetCurrentRamCacheCount() {
		lock (lruGate) {
			return lruMap.Count;
		}
	}

	private void DecodeSingleThumbnailSafe(in ThumbnailRequest req, bool isHighPriority, bool forceDiskReencode) {
		if (req.SizeBytes is <= 0 or > MaxDecodableImageBytes) {
			StoreInCache(req.FullPath, req.ModifiedTicks, req.SizeBytes, req.DecodeBucketPx, null, 0, 0, isHighPriority, hasDiskCacheBackup: false);
			return;
		}

		AppSettingsModel settings = AppSettingsService.Instance.Model;
		bool allowDiskCache = ShouldUseDiskCacheForRequest(in req, settings);
		string? cacheRootDir = allowDiskCache ? GetEffectiveDiskCacheDirectory(settings) : null;

		if (cacheRootDir is not null && !forceDiskReencode) {
			// 1A. 低优后台预生成且内存首屏热区已满时：通过常驻内存索引表 0 系统调用判定是否已有 >= 当前分桶的缓存，瞬间跳过！
			if (!isHighPriority
				&& GetCurrentRamCacheCount() >= WarmRamDuringPreGenCap
				&& HasSatisfyingDiskCache(in req, cacheRootDir)) {
				return;
			}

			// 1B. 视口高优请求（或预生成前 256 项暖机）：优先从分卷 .pak 按偏移无锁并发读取，已知损坏文件直接命中负缓存跳过重读
			if (IsKnownUnreadableInDiskCache(in req, cacheRootDir)) {
				StoreInCache(req.FullPath, req.ModifiedTicks, req.SizeBytes, req.DecodeBucketPx, null, 0, 0, isHighPriority, hasDiskCacheBackup: true);
				EnqueueUiNotification(req.FullPath);
				return;
			}

			if (TryReadBestDiskCache(in req, cacheRootDir, out BitmapSource? diskBmp, out int cachedNatW, out int cachedNatH, out int cachedEdgePx)
				&& diskBmp is not null) {
				StoreInCache(req.FullPath, req.ModifiedTicks, req.SizeBytes, cachedEdgePx, diskBmp, cachedNatW, cachedNatH, isHighPriority, hasDiskCacheBackup: true);
				AppLogger.Trace(AppLogCategory.Preview, $"Thumbnail disk cache hit: \"{req.FullPath}\" ({cachedNatW}x{cachedNatH}, edge={cachedEdgePx}px)");
				EnqueueUiNotification(req.FullPath);
				return;
			}
		}

		int natW = 0;
		int natH = 0;
		BitmapSource? decoded = null;
		WicDecodeFailureKind wicFailure = WicDecodeFailureKind.None;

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
					SniffedHeaderKind archKind = SniffImageOrMediaHeader(archBytes, out uint archBrand);
					if (archKind == SniffedHeaderKind.StandardWicImage
						|| (archKind == SniffedHeaderKind.OptionalWicCodecImage && !SessionUnsupportedOptionalBrands.ContainsKey(archBrand))) {
						try {
							_ = TryReadImageDimensionsFromSpan(archBytes, req.Extension, out natW, out natH);
							using MemoryStream archMs = new(archBytes, writable: false);
							decoded = DecodeBitmapFromStream(archMs, req.DecodeBucketPx, ref natW, ref natH);
						} catch (NotSupportedException) {
							if (archKind == SniffedHeaderKind.OptionalWicCodecImage && archBrand != 0) {
								_ = SessionUnsupportedOptionalBrands.TryAdd(archBrand, 0);
							}
							wicFailure = WicDecodeFailureKind.MissingOptionalCodec;
						} catch (Exception ex) when (ex is FileFormatException or ArgumentException or OverflowException) {
							wicFailure = WicDecodeFailureKind.InvalidImageData;
						} catch (Exception ex) {
							Debug.WriteLine(ex);
							wicFailure = WicDecodeFailureKind.IoOrTransientError;
						}
					} else if (archKind == SniffedHeaderKind.UnrecognizedOrCorrupt) {
						wicFailure = WicDecodeFailureKind.InvalidImageData;
					}
				}
			}

			StoreInCache(req.FullPath, req.ModifiedTicks, req.SizeBytes, req.DecodeBucketPx, decoded, natW, natH, isHighPriority, hasDiskCacheBackup: cacheRootDir is not null);
			EnqueueUiNotification(req.FullPath);
			if (decoded is not null && cacheRootDir is not null && !AppManagerEx.Instance.IsIsolatedVerifySession) {
				EnqueueDiskCacheWrite(cacheRootDir, in req, decoded, natW, natH);
			} else if (decoded is null && wicFailure == WicDecodeFailureKind.InvalidImageData && cacheRootDir is not null && !AppManagerEx.Instance.IsIsolatedVerifySession) {
				RecordUnreadableInDiskCache(cacheRootDir, in req, natW, natH);
			}
			return;
		}

		if (IsRasterImageExtension(req.Extension)) {
			decoded = TryDecodeWicThumbnailZeroLock(req.FullPath, req.Extension, req.SizeBytes, req.DecodeBucketPx, ref natW, ref natH, out wicFailure);
		}

		if (decoded is null && PluginManagerService.Instance.HasThumbnailPluginForExtension(req.Extension)) {
			PluginSdk.PluginThumbnailResult? pluginThumb = PluginManagerService.Instance
				.TryDecodePluginThumbnailAsync(req.FullPath, req.Extension, req.DecodeBucketPx)
				.GetAwaiter()
				.GetResult();
			if (pluginThumb?.Bitmap is not null) {
				decoded = pluginThumb.Bitmap;
				natW = pluginThumb.NaturalWidth;
				natH = pluginThumb.NaturalHeight;
			}
		}

		// 原生视频后缀、被错误改名为 .gif/.jpg/.png 的 WebM/MP4 视频容器、或系统未装 WIC 插件但可能装有 Shell 缩略图扩展的格式，交由 Shell 提取缩略图
		if (decoded is null
			&& (ShellThumbnailFallbackExtensions.Contains(req.Extension)
				|| wicFailure is WicDecodeFailureKind.MisnamedVideoContainer or WicDecodeFailureKind.MissingOptionalCodec)) {
			decoded = TryExtractShellThumbnailOnly(req.FullPath, req.DecodeBucketPx);
		}

		StoreInCache(req.FullPath, req.ModifiedTicks, req.SizeBytes, req.DecodeBucketPx, decoded, natW, natH, isHighPriority, hasDiskCacheBackup: cacheRootDir is not null);
		EnqueueUiNotification(req.FullPath);

		if (decoded is not null) {
			AppLogger.Trace(AppLogCategory.Preview, $"Thumbnail decoded: \"{req.FullPath}\" ({natW}x{natH}, bucket={req.DecodeBucketPx}px)");
			if (cacheRootDir is not null && !AppManagerEx.Instance.IsIsolatedVerifySession) {
				EnqueueDiskCacheWrite(cacheRootDir, in req, decoded, natW, natH);
			}
		} else if (wicFailure == WicDecodeFailureKind.InvalidImageData && cacheRootDir is not null && !AppManagerEx.Instance.IsIsolatedVerifySession) {
			// 对确认文件头非图像或像素流损坏的文件写入 40B 负缓存墓碑记录（大小或修改时间不变时重启不再重复扫盘与抛异常）
			RecordUnreadableInDiskCache(cacheRootDir, in req, natW, natH);
		}
	}

	private bool IsKnownUnreadableInDiskCache(in ThumbnailRequest req, string cacheRootDir) {
		ThumbnailPackStore store = GetOrOpenPackStore(cacheRootDir, autoStartCompaction: true);
		return store.IsKnownUnreadable(req.FullPath, req.SizeBytes, req.ModifiedTicks);
	}

	private void RecordUnreadableInDiskCache(string cacheRootDir, in ThumbnailRequest req, int natW, int natH) {
		try {
			ThumbnailPackStore store = GetOrOpenPackStore(cacheRootDir, autoStartCompaction: true);
			ThumbnailPackKey key = ThumbnailPackStore.ComputeKey(req.FullPath, req.SizeBytes, req.ModifiedTicks, optionalBucketPx: 0);
			_ = store.TryRecordUnreadable(key, natW, natH);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private bool HasSatisfyingDiskCache(in ThumbnailRequest req, string cacheRootDir) {
		ThumbnailPackStore store = GetOrOpenPackStore(cacheRootDir, autoStartCompaction: true);
		if (store.ContainsSatisfying(req.FullPath, req.SizeBytes, req.ModifiedTicks, req.DecodeBucketPx)) {
			return true;
		}
		return store.HasPendingLegacySfetFiles && HasSatisfyingLegacySfetOnDisk(in req, cacheRootDir);
	}

	private bool TryReadBestDiskCache(
		in ThumbnailRequest req,
		string cacheRootDir,
		out BitmapSource? bitmap,
		out int naturalWidth,
		out int naturalHeight,
		out int decodedEdgePx
	) {
		ThumbnailPackStore store = GetOrOpenPackStore(cacheRootDir, autoStartCompaction: true);
		if (store.TryReadBestThumbnail(
			req.FullPath,
			req.SizeBytes,
			req.ModifiedTicks,
			req.DecodeBucketPx,
			out bitmap,
			out naturalWidth,
			out naturalHeight,
			out decodedEdgePx) && bitmap is not null) {
			return true;
		}

		if (!store.HasPendingLegacySfetFiles) {
			bitmap = null;
			naturalWidth = 0;
			naturalHeight = 0;
			decodedEdgePx = 0;
			return false;
		}

		if (TryReadBestLegacySfetForRequest(in req, cacheRootDir, out bitmap, out naturalWidth, out naturalHeight, out decodedEdgePx)
			&& bitmap is not null) {
			return true;
		}

		// 防后台归并瞬态切换：若该 .sfet 恰好刚迁入 .pak 并删除原文件，重查一次内存索引即可零漏读命中
		return store.TryReadBestThumbnail(
			req.FullPath,
			req.SizeBytes,
			req.ModifiedTicks,
			req.DecodeBucketPx,
			out bitmap,
			out naturalWidth,
			out naturalHeight,
			out decodedEdgePx) && bitmap is not null;
	}

	private static bool HasSatisfyingLegacySfetOnDisk(in ThumbnailRequest req, string cacheRootDir) {
		string unifiedPath = BuildUnifiedDiskCacheFilePathCore(req.FullPath, req.SizeBytes, req.ModifiedTicks, cacheRootDir);
		if (TryReadDiskCacheHeaderEdgePx(unifiedPath, out int unifiedEdge) && unifiedEdge >= req.DecodeBucketPx) {
			return true;
		}

		for (int i = AllDecodeBucketsAscending.Length - 1; i >= 0; i--) {
			int bucket = AllDecodeBucketsAscending[i];
			if (bucket < req.DecodeBucketPx) {
				break;
			}
			string legacyPath = BuildDiskCacheFilePathCore(req.FullPath, req.SizeBytes, req.ModifiedTicks, bucket, cacheRootDir);
			if (File.Exists(legacyPath)) {
				return true;
			}
		}

		return false;
	}

	private static bool TryReadBestLegacySfetForRequest(
		in ThumbnailRequest req,
		string cacheRootDir,
		out BitmapSource? bitmap,
		out int naturalWidth,
		out int naturalHeight,
		out int decodedEdgePx
	) {
		string unifiedPath = BuildUnifiedDiskCacheFilePathCore(req.FullPath, req.SizeBytes, req.ModifiedTicks, cacheRootDir);
		if (TryReadFromDiskCache(unifiedPath, out bitmap, out naturalWidth, out naturalHeight, out decodedEdgePx)
			&& bitmap is not null
			&& decodedEdgePx >= req.DecodeBucketPx) {
			return true;
		}

		// 兼容并直接复用尚未归并完毕的分桶缓存文件（优先精确分桶，其次向上复用更高清分桶如 _768.sfet）
		for (int i = 0; i < AllDecodeBucketsAscending.Length; i++) {
			int bucket = AllDecodeBucketsAscending[i];
			if (bucket < req.DecodeBucketPx) {
				continue;
			}
			string legacyPath = BuildDiskCacheFilePathCore(req.FullPath, req.SizeBytes, req.ModifiedTicks, bucket, cacheRootDir);
			if (TryReadFromDiskCache(legacyPath, out bitmap, out naturalWidth, out naturalHeight, out decodedEdgePx)
				&& bitmap is not null
				&& decodedEdgePx >= req.DecodeBucketPx) {
				return true;
			}
		}

		bitmap = null;
		naturalWidth = 0;
		naturalHeight = 0;
		decodedEdgePx = 0;
		return false;
	}

	private static bool TryReadDiskCacheHeaderEdgePx(string cacheFilePath, out int decodedEdgePx) {
		decodedEdgePx = 0;
		if (!File.Exists(cacheFilePath)) {
			return false;
		}
		try {
			using FileStream fs = new(
				cacheFilePath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete,
				bufferSize: DiskCacheHeaderSize,
				FileOptions.SequentialScan
			);
			Span<byte> hdr = stackalloc byte[DiskCacheHeaderSize];
			int offset = 0;
			while (offset < DiskCacheHeaderSize) {
				int r = fs.Read(hdr[offset..]);
				if (r <= 0) {
					return false;
				}
				offset += r;
			}
			if (BinaryPrimitives.ReadUInt32LittleEndian(hdr[..4]) != DiskCacheMagic
				|| BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(4, 4)) != DiskCacheVersion) {
				return false;
			}
			decodedEdgePx = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(8, 4));
			return decodedEdgePx > 0;
		} catch {
			return false;
		}
	}

	private void EnqueueDiskCacheWrite(
		string cacheRootDirectory,
		in ThumbnailRequest req,
		BitmapSource bitmap,
		int naturalWidth,
		int naturalHeight
	) {
		ThumbnailPackKey key = ThumbnailPackStore.ComputeKey(req.FullPath, req.SizeBytes, req.ModifiedTicks, optionalBucketPx: 0);
		_ = diskWriteChannel.Writer.TryWrite(new DiskCacheWriteJob(
			cacheRootDirectory,
			key,
			bitmap,
			req.Extension,
			req.DecodeBucketPx,
			naturalWidth,
			naturalHeight
		));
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

	public static string BuildUnifiedDiskCacheFilePathCore(
		string fullPath,
		long sizeBytes,
		long modifiedTicks,
		string cacheRootDir
	) {
		string keyString = $"{fullPath.ToUpperInvariant()}|{sizeBytes}|{modifiedTicks}";
		byte[] utf8 = Encoding.UTF8.GetBytes(keyString);
		string hashHex = XxHash3Algorithm.HashToHex(utf8);
		string shard = hashHex[..2];
		ulong lengthMix = (ulong)sizeBytes ^ ((ulong)modifiedTicks * 0x9E3779B185EBCA87UL);
		string fileName = $"{hashHex}_{lengthMix:x16}.sfet";
		return Path.Combine(cacheRootDir, shard, fileName);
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

	private static bool TryEncodeThumbnailPayload(
		BitmapSource bitmap,
		string? sourceExtension,
		MemoryStream payloadStream,
		out byte payloadFormat
	) {
		// 仅在真正包含半透明/全透明像素时使用 PNG，纯不透明 PNG/WebP 改用高速 JPEG 编码（体积减 4~10 倍、编码快 10 倍）
		bool keepAlpha = !string.IsNullOrEmpty(sourceExtension)
			&& AlphaCapableExtensions.Contains(sourceExtension)
			&& HasAlphaChannel(bitmap.Format)
			&& HasAnyTransparentPixel(bitmap);

		payloadFormat = keepAlpha ? PayloadFormatPng : PayloadFormatJpeg;
		BitmapEncoder encoder = keepAlpha
			? new PngBitmapEncoder()
			: new JpegBitmapEncoder { QualityLevel = 84 };
		encoder.Frames.Add(BitmapFrame.Create(bitmap));
		encoder.Save(payloadStream);
		return payloadStream.Length is > 0 and <= (16 * 1024 * 1024);
	}

	private void NotifyExternalLegacySfetWritten(string sfetPath) {
		ThumbnailPackStore? current;
		lock (packStoreGate) {
			current = activePackStore;
		}
		if (current is not null && sfetPath.StartsWith(current.RootDirectory, StringComparison.OrdinalIgnoreCase)) {
			current.NotifyExternalLegacySfetAdded(triggerCompaction: false);
		}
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
			// 若统一缓存文件已存在更高分辨率版本，不降级覆盖
			if (TryReadDiskCacheHeaderEdgePx(cacheFilePath, out int existingEdge) && existingEdge > decodedEdgePx) {
				return true;
			}

			string? parentDir = Path.GetDirectoryName(cacheFilePath);
			if (string.IsNullOrEmpty(parentDir)) {
				return false;
			}
			if (EnsuredShardDirectories.TryAdd(parentDir, 0)) {
				_ = Directory.CreateDirectory(parentDir);
			}

			using MemoryStream payloadStream = new(32768);
			if (!TryEncodeThumbnailPayload(bitmap, sourceExtension, payloadStream, out byte payloadFormat)) {
				return false;
			}

			Span<byte> hdr = stackalloc byte[DiskCacheHeaderSize];
			hdr.Clear();
			BinaryPrimitives.WriteUInt32LittleEndian(hdr[..4], DiskCacheMagic);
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
				Instance.NotifyExternalLegacySfetWritten(cacheFilePath);
				return true;
			} catch (DirectoryNotFoundException) {
				_ = Directory.CreateDirectory(parentDir);
				_ = EnsuredShardDirectories.TryAdd(parentDir, 0);
				using (FileStream fs = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 16384)) {
					fs.Write(hdr);
					payloadStream.Position = 0;
					payloadStream.CopyTo(fs);
				}
				File.Move(tempPath, cacheFilePath, overwrite: true);
				Instance.NotifyExternalLegacySfetWritten(cacheFilePath);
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

	private static bool HasAnyTransparentPixel(BitmapSource bitmap) {
		try {
			int w = bitmap.PixelWidth;
			int h = bitmap.PixelHeight;
			if (w <= 0 || h <= 0) {
				return false;
			}
			// 仅直接扫描 32bpp BGRA / PBGRA，其余索引或高色深带透明格式保守保留 PNG
			if (bitmap.Format != PixelFormats.Bgra32 && bitmap.Format != PixelFormats.Pbgra32) {
				return true;
			}
			int stride = w * 4;
			int totalBytes = stride * h;
			if (totalBytes > 4 * 1024 * 1024) {
				return true;
			}
			byte[] rented = ArrayPool<byte>.Shared.Rent(totalBytes);
			try {
				bitmap.CopyPixels(rented, stride, 0);
				ReadOnlySpan<byte> pixels = rented.AsSpan(0, totalBytes);
				for (int i = 3; i < pixels.Length; i += 4) {
					if (pixels[i] < 255) {
						return true;
					}
				}
				return false;
			} finally {
				ArrayPool<byte>.Shared.Return(rented);
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return true;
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

		if (!File.Exists(cacheFilePath)) {
			return false;
		}

		try {
			byte[]? rented = null;
			int totalLen;
			try {
				using (FileStream fs = new(
					cacheFilePath,
					FileMode.Open,
					FileAccess.Read,
					FileShare.ReadWrite | FileShare.Delete,
					bufferSize: 16384,
					FileOptions.SequentialScan
				)) {
					if (fs.Length is <= DiskCacheHeaderSize or > (16 * 1024 * 1024)) {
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

				if (totalLen <= DiskCacheHeaderSize) {
					return false;
				}

				ReadOnlySpan<byte> hdr = rented.AsSpan(0, DiskCacheHeaderSize);
				if (BinaryPrimitives.ReadUInt32LittleEndian(hdr[..4]) != DiskCacheMagic
					|| BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(4, 4)) != DiskCacheVersion) {
					return false;
				}

				decodedEdgePx = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(8, 4));
				naturalWidth = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(12, 4));
				naturalHeight = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(16, 4));

				using MemoryStream payloadMs = new(rented, DiskCacheHeaderSize, totalLen - DiskCacheHeaderSize, writable: false);
				BitmapImage bmp = new();
				bmp.BeginInit();
				bmp.CacheOption = BitmapCacheOption.OnLoad;
				bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
				bmp.StreamSource = payloadMs;
				bmp.EndInit();
				bmp.Freeze();

				bitmap = bmp;
				return true;
			} finally {
				if (rented is not null) {
					ArrayPool<byte>.Shared.Return(rented);
				}
			}
		} catch (FileNotFoundException) {
			return false;
		} catch (DirectoryNotFoundException) {
			return false;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		}
	}

	private static bool HasAlphaChannel(PixelFormat format) => format == PixelFormats.Bgra32
			|| format == PixelFormats.Pbgra32
			|| format == PixelFormats.Rgba64
			|| format == PixelFormats.Prgba64
			|| format == PixelFormats.Rgba128Float
			|| format == PixelFormats.Indexed8
			|| format == PixelFormats.Indexed4
			|| format == PixelFormats.Indexed2
			|| format == PixelFormats.Indexed1;

	/// <summary>
	/// 零异常容器魔数嗅探：在进入 WPF WIC <see cref="BitmapDecoder"/> 前预先甄别非图像坏头、伪装成图片后缀的 WebM/MP4 视频及可选编解码器格式，
	/// 彻底避免海量坏文件/假后缀触发 <c>0x88982F61</c> / <c>0x88982F50</c> 首次机会异常刷屏。
	/// </summary>
	internal static SniffedHeaderKind SniffImageOrMediaHeader(ReadOnlySpan<byte> head, out uint optionalCodecBrand) {
		optionalCodecBrand = 0;
		if (head.Length < 4) {
			return SniffedHeaderKind.UnrecognizedOrCorrupt;
		}

		// JPEG / JFIF / Exif: FF D8 FF
		if (head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF) {
			return SniffedHeaderKind.StandardWicImage;
		}

		// PNG: 89 50 4E 47 0D 0A 1A 0A
		if (head.Length >= 8
			&& head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47
			&& head[4] == 0x0D && head[5] == 0x0A && head[6] == 0x1A && head[7] == 0x0A) {
			return SniffedHeaderKind.StandardWicImage;
		}

		// GIF87a / GIF89a
		if (head.Length >= 6
			&& head[0] == (byte)'G' && head[1] == (byte)'I' && head[2] == (byte)'F'
			&& head[3] == (byte)'8' && (head[4] == (byte)'7' || head[4] == (byte)'9') && head[5] == (byte)'a') {
			return SniffedHeaderKind.StandardWicImage;
		}

		// RIFF 容器: WebP 图像 vs AVI 视频
		if (head.Length >= 12
			&& head[0] == (byte)'R' && head[1] == (byte)'I' && head[2] == (byte)'F' && head[3] == (byte)'F') {
			if (head[8] == (byte)'W' && head[9] == (byte)'E' && head[10] == (byte)'B' && head[11] == (byte)'P') {
				return SniffedHeaderKind.StandardWicImage;
			}
			if (head[8] == (byte)'A' && head[9] == (byte)'V' && head[10] == (byte)'I' && head[11] == (byte)' ') {
				return SniffedHeaderKind.MisnamedVideoContainer;
			}
		}

		// BMP: 'BM' + 合法 DIB 头尺寸
		if (head.Length >= 26 && head[0] == (byte)'B' && head[1] == (byte)'M') {
			uint dibSize = BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(14, 4));
			if (dibSize is 12 or 16 or 40 or 52 or 56 or 64 or 108 or 124) {
				return SniffedHeaderKind.StandardWicImage;
			}
		}

		// TIFF (LE/BE/BigTIFF) 与 JPEG XR (II BC 00/01)
		if (head[0] == 0x49 && head[1] == 0x49) {
			if ((head[2] == 0x2A || head[2] == 0x2B) && head[3] == 0x00) {
				return SniffedHeaderKind.StandardWicImage;
			}
			if (head[2] == 0xBC && (head[3] == 0x00 || head[3] == 0x01)) {
				return SniffedHeaderKind.StandardWicImage;
			}
		}
		if (head[0] == 0x4D && head[1] == 0x4D && head[2] == 0x00 && (head[3] == 0x2A || head[3] == 0x2B)) {
			return SniffedHeaderKind.StandardWicImage;
		}

		// ICO / CUR: 00 00 01/02 00 + 合法图标目录边界
		if (head.Length >= 22
			&& head[0] == 0x00 && head[1] == 0x00 && (head[2] == 0x01 || head[2] == 0x02) && head[3] == 0x00) {
			ushort iconCount = BinaryPrimitives.ReadUInt16LittleEndian(head.Slice(4, 2));
			uint bytesInRes = BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(14, 4));
			uint imgOffset = BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(18, 4));
			if (iconCount is >= 1 and <= 256 && bytesInRes > 0 && imgOffset >= 6U + ((uint)iconCount * 16U)) {
				return SniffedHeaderKind.StandardWicImage;
			}
		}

		// DirectDraw Surface (DDS ): Windows 内置 WIC DdsDecoder
		if (head.Length >= 12
			&& head[0] == (byte)'D' && head[1] == (byte)'D' && head[2] == (byte)'S' && head[3] == (byte)' '
			&& BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(4, 4)) == 124U) {
			return SniffedHeaderKind.StandardWicImage;
		}

		// Matroska / WebM EBML (常被网页/下载器存成 .gif/.webp/.png)
		if (head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3) {
			return SniffedHeaderKind.MisnamedVideoContainer;
		}

		// FLV / Ogg 视频容器
		if ((head[0] == (byte)'F' && head[1] == (byte)'L' && head[2] == (byte)'V' && head[3] == 0x01)
			|| (head[0] == (byte)'O' && head[1] == (byte)'g' && head[2] == (byte)'g' && head[3] == (byte)'S')) {
			return SniffedHeaderKind.MisnamedVideoContainer;
		}

		// ISO Base Media File Format (....ftyp): 区分 HEIF/AVIF 图像与 MP4/MOV 视频
		if (head.Length >= 12
			&& head[4] == (byte)'f' && head[5] == (byte)'t' && head[6] == (byte)'y' && head[7] == (byte)'p') {
			uint brand = BinaryPrimitives.ReadUInt32BigEndian(head.Slice(8, 4));
			if (IsIsoImageBrand(brand)) {
				optionalCodecBrand = brand;
				return SniffedHeaderKind.OptionalWicCodecImage;
			}
			return SniffedHeaderKind.MisnamedVideoContainer;
		}

		// JPEG XL 裸码流或容器 (可选 WIC 扩展)
		if ((head[0] == 0xFF && head[1] == 0x0A)
			|| (head.Length >= 12
				&& head[0] == 0x00 && head[1] == 0x00 && head[2] == 0x00 && head[3] == 0x0C
				&& head[4] == (byte)'J' && head[5] == (byte)'X' && head[6] == (byte)'L' && head[7] == (byte)' ')) {
			optionalCodecBrand = 0x6A786C20U; // "jxl "
			return SniffedHeaderKind.OptionalWicCodecImage;
		}

		return SniffedHeaderKind.UnrecognizedOrCorrupt;
	}

	private static bool IsIsoImageBrand(uint brand) => brand
		is 0x68656963U // "heic"
		or 0x68656978U // "heix"
		or 0x68657663U // "hevc"
		or 0x68657678U // "hevx"
		or 0x68656973U // "heis"
		or 0x6865696DU // "heim"
		or 0x6D696631U // "mif1"
		or 0x6D736631U // "msf1"
		or 0x61766966U // "avif"
		or 0x61766973U // "avis"
		or 0x6176696FU; // "avio"

	private static BitmapSource? TryDecodeWicThumbnailZeroLock(
		string fullPath,
		string? extension,
		long sizeBytes,
		int targetEdgePx,
		ref int naturalWidth,
		ref int naturalHeight,
		out WicDecodeFailureKind failureKind
	) {
		failureKind = WicDecodeFailureKind.None;
		SniffedHeaderKind headerKind = SniffedHeaderKind.UnrecognizedOrCorrupt;
		uint optionalBrand = 0;

		try {
			if (sizeBytes <= MaxMemoryBufferedImageBytes) {
				byte[]? rented = null;
				int actualRead = 0;
				try {
					using (FileStream fs = new(
						fullPath,
						FileMode.Open,
						FileAccess.Read,
						FileShare.ReadWrite | FileShare.Delete,
						bufferSize: 65536,
						FileOptions.SequentialScan
					)) {
						int len = (int)Math.Min(fs.Length, MaxMemoryBufferedImageBytes);
						if (len <= 0) {
							failureKind = WicDecodeFailureKind.InvalidImageData;
							return null;
						}
						rented = ArrayPool<byte>.Shared.Rent(len);
						int offset = 0;
						while (offset < len) {
							int r = fs.Read(rented, offset, len - offset);
							if (r <= 0) {
								break;
							}
							offset += r;
						}
						actualRead = offset;
					}

					if (actualRead <= 0 || rented is null) {
						failureKind = WicDecodeFailureKind.InvalidImageData;
						return null;
					}

					ReadOnlySpan<byte> fileSpan = rented.AsSpan(0, actualRead);
					headerKind = SniffImageOrMediaHeader(fileSpan, out optionalBrand);
					if (headerKind == SniffedHeaderKind.UnrecognizedOrCorrupt) {
						failureKind = WicDecodeFailureKind.InvalidImageData;
						return null;
					}
					if (headerKind == SniffedHeaderKind.MisnamedVideoContainer) {
						failureKind = WicDecodeFailureKind.MisnamedVideoContainer;
						return null;
					}
					if (headerKind == SniffedHeaderKind.OptionalWicCodecImage
						&& optionalBrand != 0
						&& SessionUnsupportedOptionalBrands.ContainsKey(optionalBrand)) {
						failureKind = WicDecodeFailureKind.MissingOptionalCodec;
						return null;
					}

					// 内存内零 syscall 嗅探原图分辨率，彻底消除二次打开文件
					if (naturalWidth <= 0 || naturalHeight <= 0) {
						_ = TryReadImageDimensionsFromSpan(fileSpan, extension, out naturalWidth, out naturalHeight);
					}

					using MemoryStream ms = new(rented, 0, actualRead, writable: false);
					return DecodeBitmapFromStream(ms, targetEdgePx, ref naturalWidth, ref naturalHeight);
				} finally {
					if (rented is not null) {
						ArrayPool<byte>.Shared.Return(rented);
					}
				}
			}

			using FileStream largeStream = new(
				fullPath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete,
				bufferSize: 131072,
				FileOptions.SequentialScan
			);
			Span<byte> headBuf = stackalloc byte[32];
			int headRead = 0;
			while (headRead < headBuf.Length) {
				int r = largeStream.Read(headBuf[headRead..]);
				if (r <= 0) {
					break;
				}
				headRead += r;
			}
			largeStream.Position = 0;

			headerKind = SniffImageOrMediaHeader(headBuf[..headRead], out optionalBrand);
			if (headerKind == SniffedHeaderKind.UnrecognizedOrCorrupt) {
				failureKind = WicDecodeFailureKind.InvalidImageData;
				return null;
			}
			if (headerKind == SniffedHeaderKind.MisnamedVideoContainer) {
				failureKind = WicDecodeFailureKind.MisnamedVideoContainer;
				return null;
			}
			if (headerKind == SniffedHeaderKind.OptionalWicCodecImage
				&& optionalBrand != 0
				&& SessionUnsupportedOptionalBrands.ContainsKey(optionalBrand)) {
				failureKind = WicDecodeFailureKind.MissingOptionalCodec;
				return null;
			}

			if (naturalWidth <= 0 || naturalHeight <= 0) {
				_ = TryReadImageDimensionsFromStream(largeStream, extension, out naturalWidth, out naturalHeight);
				largeStream.Position = 0;
			}
			return DecodeBitmapFromStream(largeStream, targetEdgePx, ref naturalWidth, ref naturalHeight);
		} catch (NotSupportedException ex) {
			if (headerKind == SniffedHeaderKind.OptionalWicCodecImage && optionalBrand != 0) {
				_ = SessionUnsupportedOptionalBrands.TryAdd(optionalBrand, 0);
			}
			failureKind = WicDecodeFailureKind.MissingOptionalCodec;
			AppLogger.Trace(AppLogCategory.Preview, $"Missing optional OS image codec; skipping WIC decode: \"{fullPath}\" ({ex.Message})");
			return null;
		} catch (Exception ex) when (ex is FileFormatException or ArgumentException or OverflowException) {
			failureKind = WicDecodeFailureKind.InvalidImageData;
			AppLogger.Trace(AppLogCategory.Preview, $"Corrupt image data; cached negative result to skip retries: \"{fullPath}\" ({ex.Message})");
			return null;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			failureKind = WicDecodeFailureKind.IoOrTransientError;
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

	private static long EstimateBitmapPixelBytes(BitmapSource? bitmap) =>
		bitmap is null ? 0L : Math.Max(0L, (long)bitmap.PixelWidth * bitmap.PixelHeight * 4L);

	private void StoreInCache(
		string fullPath,
		long modTicks,
		long sizeBytes,
		int decodedEdgePx,
		BitmapSource? bitmap,
		int natW,
		int natH,
		bool isHighPriority,
		bool hasDiskCacheBackup
	) {
		long incomingBytes = EstimateBitmapPixelBytes(bitmap);
		lock (lruGate) {
			if (lruMap.TryGetValue(fullPath, out LinkedListNode<CachedThumbnailRecord>? existingNode)) {
				CachedThumbnailRecord existing = existingNode.Value;
				existing.ModifiedTicks = modTicks;
				existing.SizeBytes = sizeBytes;
				if (decodedEdgePx >= existing.DecodedEdgePx || existing.Bitmap is null) {
					long oldBytes = EstimateBitmapPixelBytes(existing.Bitmap);
					existing.DecodedEdgePx = decodedEdgePx;
					existing.Bitmap = bitmap;
					currentRamPixelBytes = Math.Max(0L, currentRamPixelBytes - oldBytes + incomingBytes);
				}
				if (natW > 0 && natH > 0) {
					existing.NaturalWidth = natW;
					existing.NaturalHeight = natH;
				}
				if (isHighPriority) {
					lruOrder.Remove(existingNode);
					lruOrder.AddFirst(existingNode);
				}
				return;
			}

			// 低优后台预生成且已启用磁盘缓存时，内存条目数或像素字节上限满后不再挤出视口热区条目
			bool overBudget = lruMap.Count >= MaxCacheEntries
				|| (lruMap.Count >= MinGuaranteedRamEntries && (currentRamPixelBytes + incomingBytes) > MaxRamCachePixelBytes);
			if (!isHighPriority && hasDiskCacheBackup && overBudget) {
				return;
			}

			while (lruOrder.Last is not null
				&& (lruMap.Count >= MaxCacheEntries
					|| (lruMap.Count >= MinGuaranteedRamEntries && (currentRamPixelBytes + incomingBytes) > MaxRamCachePixelBytes))) {
				LinkedListNode<CachedThumbnailRecord> evicted = lruOrder.Last;
				currentRamPixelBytes = Math.Max(0L, currentRamPixelBytes - EstimateBitmapPixelBytes(evicted.Value.Bitmap));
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
			currentRamPixelBytes += incomingBytes;
			lruMap[fullPath] = isHighPriority
				? lruOrder.AddFirst(record)
				: lruOrder.AddLast(record);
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
				_ = uiDisp.BeginInvoke(FlushUiNotifications, DispatcherPriority.Loaded);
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
			return TryReadImageDimensionsFromStream(fs, extension, out width, out height);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		}
	}

	private static bool TryReadImageDimensionsFromSpan(ReadOnlySpan<byte> data, string? extension, out int width, out int height) {
		width = 0;
		height = 0;
		if (data.Length < 16) {
			return false;
		}

		if (data.Length >= 24
			&& data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47
			&& data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A) {
			int w = BinaryPrimitives.ReadInt32BigEndian(data.Slice(16, 4));
			int h = BinaryPrimitives.ReadInt32BigEndian(data.Slice(20, 4));
			if (w > 0 && h > 0) {
				width = w;
				height = h;
				return true;
			}
		}

		if (data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'8') {
			int w = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6, 2));
			int h = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(8, 2));
			if (w > 0 && h > 0) {
				width = w;
				height = h;
				return true;
			}
		}

		if (data.Length >= 26 && data[0] == (byte)'B' && data[1] == (byte)'M') {
			uint dibSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(14, 4));
			if (dibSize >= 40) {
				int w = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(18, 4));
				int h = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(data.Slice(22, 4)));
				if (w > 0 && h > 0 && w <= 65536 && h <= 65536) {
					width = w;
					height = h;
					return true;
				}
			}
		}

		if (data.Length >= 30
			&& data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F'
			&& data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P') {
			if (data[12] == (byte)'V' && data[13] == (byte)'P' && data[14] == (byte)'8' && data[15] == (byte)' ' && data[23] == 0x9D && data[24] == 0x01 && data[25] == 0x2A) {
				width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(26, 2)) & 0x3FFF;
				height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(28, 2)) & 0x3FFF;
				return width > 0 && height > 0;
			}
			if (data[12] == (byte)'V' && data[13] == (byte)'P' && data[14] == (byte)'8' && data[15] == (byte)'L' && data[20] == 0x2F) {
				uint bits = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(21, 4));
				width = (int)(bits & 0x3FFF) + 1;
				height = (int)((bits >> 14) & 0x3FFF) + 1;
				return width > 0 && height > 0;
			}
			if (data[12] == (byte)'V' && data[13] == (byte)'P' && data[14] == (byte)'8' && data[15] == (byte)'X') {
				width = 1 + (data[24] | (data[25] << 8) | (data[26] << 16));
				height = 1 + (data[27] | (data[28] << 8) | (data[29] << 16));
				return width > 0 && height > 0;
			}
		}

		if (string.Equals(extension, ".ico", StringComparison.OrdinalIgnoreCase)
			&& data[0] == 0 && data[1] == 0 && data[2] == 1 && data[3] == 0) {
			int count = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4, 2));
			if (count is > 0 and <= 64 && data.Length >= 6 + (count * 16)) {
				int bestW = 0;
				int bestH = 0;
				for (int i = 0; i < count; i++) {
					int entryOff = 6 + (i * 16);
					int fw = data[entryOff] == 0 ? 256 : data[entryOff];
					int fh = data[entryOff + 1] == 0 ? 256 : data[entryOff + 1];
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

		if (data[0] == 0xFF && data[1] == 0xD8) {
			return TryScanJpegSofDimensionsFromSpan(data, out width, out height);
		}

		return false;
	}

	private static bool TryScanJpegSofDimensionsFromSpan(ReadOnlySpan<byte> data, out int width, out int height) {
		width = 0;
		height = 0;
		int pos = 2;
		int len = data.Length;

		for (int guard = 0; guard < 256 && pos < len - 8; guard++) {
			if (data[pos] != 0xFF) {
				pos++;
				continue;
			}
			while (pos < len && data[pos] == 0xFF) {
				pos++;
			}
			if (pos >= len) {
				return false;
			}
			byte marker = data[pos++];
			if (marker is 0xD9 or 0xDA) {
				return false;
			}
			if (marker is 0x00 or (>= 0xD0 and <= 0xD8)) {
				continue;
			}
			if (pos + 2 > len) {
				return false;
			}
			int segLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
			pos += 2;
			if (segLen < 2 || pos + segLen - 2 > len) {
				return false;
			}

			bool isSof = marker is (>= 0xC0 and <= 0xC3) or (>= 0xC5 and <= 0xC7) or (>= 0xC9 and <= 0xCB) or (>= 0xCD and <= 0xCF);
			if (isSof && segLen >= 7 && pos + 5 <= len) {
				int h = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 1, 2));
				int w = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 3, 2));
				if (w > 0 && h > 0) {
					width = w;
					height = h;
					return true;
				}
				return false;
			}

			pos += segLen - 2;
		}
		return false;
	}

	private static bool TryReadImageDimensionsFromStream(FileStream fs, string? extension, out int width, out int height) {
		width = 0;
		height = 0;
		Span<byte> hdr = stackalloc byte[64];
		int read = fs.Read(hdr);
		if (read < 16) {
			return false;
		}

		if (hdr[0] == 0xFF && hdr[1] == 0xD8) {
			return TryScanJpegSofDimensions(fs, out width, out height);
		}
		if (string.Equals(extension, ".ico", StringComparison.OrdinalIgnoreCase)
			&& hdr[0] == 0 && hdr[1] == 0 && hdr[2] == 1 && hdr[3] == 0) {
			int count = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(4, 2));
			if (count is > 0 and <= 64) {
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
			return false;
		}

		return TryReadImageDimensionsFromSpan(hdr[..read], extension, out width, out height);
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

			if (marker is < 0 or 0xD9 or 0xDA) {
				return false;
			}
			if (marker is 0x00 or (>= 0xD0 and <= 0xD8)) {
				continue;
			}

			if (fs.Read(markerBuf[..2]) < 2) {
				return false;
			}
			int segLen = BinaryPrimitives.ReadUInt16BigEndian(markerBuf[..2]);
			if (segLen < 2) {
				return false;
			}

			bool isSof = marker is (>= 0xC0 and <= 0xC3) or (>= 0xC5 and <= 0xC7) or (>= 0xC9 and <= 0xCB) or (>= 0xCD and <= 0xCF);

			if (isSof && segLen >= 7) {
				if (fs.Read(markerBuf[..5]) < 5) {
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
