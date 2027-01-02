using Flyleaf.FFmpeg;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using static Flyleaf.FFmpeg.Raw;

namespace SimpleFileExplorer.Controls;

internal readonly record struct WaterfallMediaCandidate(
	int ItemIndex,
	string FullPath,
	string Extension,
	long SizeBytes,
	double DistanceToViewportCenter,
	bool IsHovered
);

/// <summary>
/// 瀑布流视图专用零文件锁、零 Airspace 穿透的轻量动图（GIF / 动态 WebP）与静音视频帧流预览控制器：
/// 1. 基于已内置的 <c>Flyleaf.FFmpeg.ABI</c> 自定义 <c>AVIOContext</c> + <c>FileShare.ReadWrite | FileShare.Delete</c> 读取，预览期间不锁死原文件，并联动 <see cref="ExplorerSelfHandleCoordinator"/> 在重命名/删除前瞬间让位；
/// 2. 后台线程直接 <c>sws_scale</c> 降采样到卡片预览分辨率（BGRA32），UI 线程低频批量拷贝至复用 <see cref="WriteableBitmap"/>，直接通过 <see cref="DrawingContext.DrawImage"/> 绘制——天然支持圆角、悬浮名、选中框、2D 框选与滚动裁切；
/// 3. 内置静态 WebP 快速头嗅探、单帧 GIF 自动止损、悬停防抖与并发槽位上限（自动播放动图 ≤ 6、视频 ≤ 2），失焦/隐藏/快速滚动时即时冻结零耗电。
/// </summary>
internal sealed class WaterfallMediaPreviewController : IDisposable {
	private const int MaxAutoPlayGifs = 6;
	private const int MaxAutoPlayVideos = 2;
	private const int HoverDwellMilliseconds = 140;
	private const int HoverMaxPreviewEdgePx = 420;
	private const int AutoPlayMaxPreviewEdgePx = 300;
	private const long MaxAnimatedImageBytes = 48L * 1024L * 1024L;
	private const long TransientFailureCooldownMs = 3000L;
	private const int AvioBufferSize = 32768;
	private const int AvSeekSize = 0x10000;
	private const int AvErrorEagain = -11;
	private const long AvNoPtsValue = long.MinValue;

	private static readonly FrozenSet<string> AnimatedImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".gif", ".webp",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private static readonly FrozenSet<string> VideoExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".mp4", ".mkv", ".mov", ".avi", ".wmv", ".webm", ".m4v", ".flv", ".ts",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private readonly Dispatcher dispatcher;
	private readonly DispatcherTimer uiFrameTimer;
	private readonly DispatcherTimer hoverDwellTimer;
	private readonly Dictionary<string, MediaSlot> activeSlots = new(StringComparer.OrdinalIgnoreCase);
	private readonly ConcurrentDictionary<string, long> staticImagePathSizes = new(StringComparer.OrdinalIgnoreCase);
	private readonly ConcurrentDictionary<string, long> transientFailureCooldownUntilTickMs = new(StringComparer.OrdinalIgnoreCase);
	private readonly IDisposable selfHandleHook;

	private bool isPaused;
	private bool isDisposed;
	private string? pendingHoverPath;
	private string? confirmedHoverPath;
	private List<WaterfallMediaCandidate> lastCandidates = [];
	private int lastHoveredIndex = -1;
	private WaterfallMediaPlaybackMode lastGifMode = WaterfallMediaPlaybackMode.Off;
	private WaterfallMediaPlaybackMode lastVideoMode = WaterfallMediaPlaybackMode.Off;

	public event Action? FramesUpdated;

	public WaterfallMediaPreviewController(Dispatcher ownerDispatcher) {
		dispatcher = ownerDispatcher;
		uiFrameTimer = new DispatcherTimer(
			TimeSpan.FromMilliseconds(33),
			DispatcherPriority.Render,
			OnUiFrameTick,
			dispatcher
		) {
			IsEnabled = false,
		};

		hoverDwellTimer = new DispatcherTimer(
			TimeSpan.FromMilliseconds(HoverDwellMilliseconds),
			DispatcherPriority.Normal,
			OnHoverDwellTick,
			dispatcher
		) {
			IsEnabled = false,
		};

		selfHandleHook = ExplorerSelfHandleCoordinator.RegisterTransientReleaseHook(HandleSelfHandleReleaseAsync);
	}

	public static bool IsAnimatedImageExtension(string? extension) =>
		!string.IsNullOrEmpty(extension) && AnimatedImageExtensions.Contains(extension);

	public static bool IsVideoExtension(string? extension) =>
		!string.IsNullOrEmpty(extension) && VideoExtensions.Contains(extension);

	public static bool IsPlayableMediaExtension(string? extension) =>
		IsAnimatedImageExtension(extension) || IsVideoExtension(extension);

	public bool HasActiveSlots => activeSlots.Count > 0;

	internal bool IsPaused => isPaused;

	internal string? PendingHoverPath => pendingHoverPath;

	internal string? ConfirmedHoverPath => confirmedHoverPath;

	internal bool IsHoverDwellTimerEnabled => hoverDwellTimer.IsEnabled;

	internal bool IsStaticImageCached(string fullPath) =>
		!string.IsNullOrEmpty(fullPath) && staticImagePathSizes.ContainsKey(fullPath);

	internal bool IsInTransientFailureCooldown(string fullPath) =>
		!string.IsNullOrEmpty(fullPath)
		&& transientFailureCooldownUntilTickMs.TryGetValue(fullPath, out long until)
		&& Environment.TickCount64 < until;

	internal bool CanStartCandidateForTest(WaterfallMediaCandidate candidate) =>
		CanStartCandidate(in candidate, IsVideoExtension(candidate.Extension));

	internal void RecordSlotFailureOutcomeForTest(string fullPath, bool isConfirmedStaticImage, long sizeBytes, bool wasCancelled) {
		if (wasCancelled) {
			return;
		}
		if (isConfirmedStaticImage) {
			staticImagePathSizes[fullPath] = sizeBytes;
		} else {
			transientFailureCooldownUntilTickMs[fullPath] = Environment.TickCount64 + TransientFailureCooldownMs;
		}
	}

	internal void CompleteHoverDwellForTest() => OnHoverDwellTick(this, EventArgs.Empty);

	public bool TryGetActiveFrame(string fullPath, out BitmapSource? frame, out double progressRatio, out bool isVideo) {
		frame = null;
		progressRatio = 0.0;
		isVideo = false;
		if (string.IsNullOrEmpty(fullPath) || !activeSlots.TryGetValue(fullPath, out MediaSlot? slot)) {
			return false;
		}
		frame = slot.UiBitmap;
		progressRatio = slot.LatestProgressRatio;
		isVideo = slot.IsVideo;
		return frame is not null;
	}

	public void SetPaused(bool paused) {
		if (isDisposed || isPaused == paused) {
			return;
		}
		isPaused = paused;
		foreach (MediaSlot slot in activeSlots.Values) {
			slot.SetPaused(paused);
		}
		if (paused) {
			uiFrameTimer.Stop();
			hoverDwellTimer.Stop();
		} else {
			if (activeSlots.Count > 0) {
				uiFrameTimer.Start();
			}
			ReapplySyncTargets();
		}
	}

	public void SyncActiveTargets(
		IReadOnlyList<WaterfallMediaCandidate> visibleCandidates,
		int hoveredItemIndex,
		WaterfallMediaPlaybackMode gifMode,
		WaterfallMediaPlaybackMode videoMode
	) {
		if (isDisposed) {
			return;
		}

		lastCandidates = visibleCandidates is List<WaterfallMediaCandidate> list ? [.. list] : [.. visibleCandidates];
		lastHoveredIndex = hoveredItemIndex;
		lastGifMode = gifMode;
		lastVideoMode = videoMode;

		if (gifMode == WaterfallMediaPlaybackMode.Off && videoMode == WaterfallMediaPlaybackMode.Off) {
			hoverDwellTimer.Stop();
			pendingHoverPath = null;
			confirmedHoverPath = null;
			StopAllSlots();
			return;
		}

		// 处理 Hover 防抖
		WaterfallMediaCandidate? hoveredCand = null;
		if (hoveredItemIndex >= 0) {
			for (int i = 0; i < lastCandidates.Count; i++) {
				if (lastCandidates[i].ItemIndex == hoveredItemIndex) {
					hoveredCand = lastCandidates[i];
					break;
				}
			}
		}

		if (hoveredCand is WaterfallMediaCandidate hc) {
			bool isVid = IsVideoExtension(hc.Extension);
			WaterfallMediaPlaybackMode effectiveMode = isVid ? videoMode : gifMode;
			if (effectiveMode == WaterfallMediaPlaybackMode.Hover) {
				if (string.Equals(confirmedHoverPath, hc.FullPath, StringComparison.OrdinalIgnoreCase)) {
					pendingHoverPath = null;
					hoverDwellTimer.Stop();
				} else {
					// 切到新卡片时立刻释放旧悬停槽位，避免旧视频在防抖期间继续占用解码器
					confirmedHoverPath = null;
					bool targetChanged = !string.Equals(pendingHoverPath, hc.FullPath, StringComparison.OrdinalIgnoreCase);
					if (targetChanged) {
						pendingHoverPath = hc.FullPath;
						hoverDwellTimer.Stop();
					}
					// 修复暂停/失焦/滚动稳定后 pendingHoverPath 已相同但定时器已停导致永久不播的死锁
					if (!isPaused && !hoverDwellTimer.IsEnabled) {
						hoverDwellTimer.Start();
					}
				}
			} else if (effectiveMode == WaterfallMediaPlaybackMode.AutoPlayVisible) {
				pendingHoverPath = null;
				confirmedHoverPath = hc.FullPath;
				hoverDwellTimer.Stop();
			} else {
				pendingHoverPath = null;
				confirmedHoverPath = null;
				hoverDwellTimer.Stop();
			}
		} else {
			pendingHoverPath = null;
			confirmedHoverPath = null;
			hoverDwellTimer.Stop();
		}

		ApplyDesiredSlots();
	}

	private void OnHoverDwellTick(object? sender, EventArgs e) {
		hoverDwellTimer.Stop();
		if (isDisposed || isPaused || string.IsNullOrEmpty(pendingHoverPath)) {
			return;
		}
		confirmedHoverPath = pendingHoverPath;
		pendingHoverPath = null;
		ApplyDesiredSlots();
	}

	private void ReapplySyncTargets() {
		if (!isDisposed) {
			SyncActiveTargets(lastCandidates, lastHoveredIndex, lastGifMode, lastVideoMode);
		}
	}

	private void ApplyDesiredSlots() {
		if (isDisposed) {
			return;
		}

		Dictionary<string, (WaterfallMediaCandidate Candidate, bool IsVideo, bool IsPriority)> desired = new(StringComparer.OrdinalIgnoreCase);

		// 1. 优先槽位：已确认悬停项
		if (!string.IsNullOrEmpty(confirmedHoverPath)) {
			for (int i = 0; i < lastCandidates.Count; i++) {
				WaterfallMediaCandidate c = lastCandidates[i];
				if (!string.Equals(c.FullPath, confirmedHoverPath, StringComparison.OrdinalIgnoreCase)) {
					continue;
				}
				bool isVid = IsVideoExtension(c.Extension);
				WaterfallMediaPlaybackMode m = isVid ? lastVideoMode : lastGifMode;
				if (m != WaterfallMediaPlaybackMode.Off && CanStartCandidate(in c, isVid)) {
					desired[c.FullPath] = (c, isVid, IsPriority: true);
				}
				break;
			}
		}

		// 2. 视口内自动播放槽位（按距视口中心从近到远排序并严格限流）
		if (lastGifMode == WaterfallMediaPlaybackMode.AutoPlayVisible || lastVideoMode == WaterfallMediaPlaybackMode.AutoPlayVisible) {
			List<WaterfallMediaCandidate> sorted = [.. lastCandidates];
			sorted.Sort(static (a, b) => a.DistanceToViewportCenter.CompareTo(b.DistanceToViewportCenter));

			int gifCount = 0;
			int vidCount = 0;
			foreach ((WaterfallMediaCandidate _, bool isVid, bool _) in desired.Values) {
				if (isVid) {
					vidCount++;
				} else {
					gifCount++;
				}
			}

			for (int i = 0; i < sorted.Count; i++) {
				WaterfallMediaCandidate c = sorted[i];
				if (desired.ContainsKey(c.FullPath)) {
					continue;
				}
				bool isVid = IsVideoExtension(c.Extension);
				if (isVid) {
					if (lastVideoMode != WaterfallMediaPlaybackMode.AutoPlayVisible || vidCount >= MaxAutoPlayVideos) {
						continue;
					}
					if (CanStartCandidate(in c, isVideo: true)) {
						desired[c.FullPath] = (c, true, IsPriority: false);
						vidCount++;
					}
				} else {
					if (lastGifMode != WaterfallMediaPlaybackMode.AutoPlayVisible || gifCount >= MaxAutoPlayGifs) {
						continue;
					}
					if (CanStartCandidate(in c, isVideo: false)) {
						desired[c.FullPath] = (c, false, IsPriority: false);
						gifCount++;
					}
				}
			}
		}

		// 3. 停止不再需要的槽位
		List<string>? toRemove = null;
		foreach (string existingPath in activeSlots.Keys) {
			if (!desired.ContainsKey(existingPath)) {
				toRemove ??= [];
				toRemove.Add(existingPath);
			}
		}
		if (toRemove is not null) {
			for (int i = 0; i < toRemove.Count; i++) {
				string p = toRemove[i];
				if (activeSlots.Remove(p, out MediaSlot? slot)) {
					slot.Dispose();
				}
			}
		}

		// 4. 启动新增槽位（跳过正在执行文件操作的路径）
		foreach (KeyValuePair<string, (WaterfallMediaCandidate Candidate, bool IsVideo, bool IsPriority)> kv in desired) {
			if (activeSlots.TryGetValue(kv.Key, out MediaSlot? existing)) {
				existing.IsPriority = kv.Value.IsPriority;
				existing.SetPaused(isPaused);
				continue;
			}
			MediaSlot slot = new(
				fullPath: kv.Value.Candidate.FullPath,
				extension: kv.Value.Candidate.Extension,
				expectedSizeBytes: kv.Value.Candidate.SizeBytes,
				isVideo: kv.Value.IsVideo,
				isPriority: kv.Value.IsPriority,
				maxEdgePx: kv.Value.IsPriority ? HoverMaxPreviewEdgePx : AutoPlayMaxPreviewEdgePx,
				initiallyPaused: isPaused,
				onSlotEndedOrFailed: OnSlotEndedOrFailed
			);
			activeSlots[kv.Key] = slot;
			slot.Start();
		}

		if (activeSlots.Count > 0 && !isPaused) {
			if (!uiFrameTimer.IsEnabled) {
				uiFrameTimer.Start();
			}
		} else {
			uiFrameTimer.Stop();
		}
	}

	private bool CanStartCandidate(in WaterfallMediaCandidate c, bool isVideo) {
		if (string.IsNullOrEmpty(c.FullPath) || c.SizeBytes <= 0) {
			return false;
		}
		if (!isVideo
			&& staticImagePathSizes.TryGetValue(c.FullPath, out long cachedStaticSize)
			&& cachedStaticSize == c.SizeBytes) {
			return false;
		}
		if (transientFailureCooldownUntilTickMs.TryGetValue(c.FullPath, out long cooldownUntilTick)) {
			if (Environment.TickCount64 < cooldownUntilTick) {
				return false;
			}
			_ = transientFailureCooldownUntilTickMs.TryRemove(c.FullPath, out _);
		}
		if (ExplorerSelfHandleCoordinator.IsPathBlocked(c.FullPath)) {
			return false;
		}
		if (!isVideo && c.SizeBytes > MaxAnimatedImageBytes) {
			return false;
		}
		if (string.Equals(c.Extension, ".webp", StringComparison.OrdinalIgnoreCase) && !IsAnimatedWebpQuickCheck(c.FullPath)) {
			staticImagePathSizes[c.FullPath] = c.SizeBytes;
			return false;
		}
		return true;
	}

	private void OnSlotEndedOrFailed(MediaSlot senderSlot, string path, bool isConfirmedStaticImage, long sizeBytes) {
		if (isConfirmedStaticImage) {
			staticImagePathSizes[path] = sizeBytes;
		} else {
			transientFailureCooldownUntilTickMs[path] = Environment.TickCount64 + TransientFailureCooldownMs;
		}
		if (!isDisposed) {
			_ = dispatcher.BeginInvoke(DispatcherPriority.Background, () => {
				if (isDisposed) {
					return;
				}
				// 必须比对槽位引用，防止旧槽位延迟回调误杀刚刚重新悬停创建的新槽位
				if (activeSlots.TryGetValue(path, out MediaSlot? current) && ReferenceEquals(current, senderSlot)) {
					_ = activeSlots.Remove(path);
					current.Dispose();
					if (activeSlots.Count == 0) {
						uiFrameTimer.Stop();
					}
					FramesUpdated?.Invoke();
				}
			});
		}
	}

	private void OnUiFrameTick(object? sender, EventArgs e) {
		if (isDisposed || isPaused || activeSlots.Count == 0) {
			uiFrameTimer.Stop();
			return;
		}

		bool anyUpdated = false;
		foreach (MediaSlot slot in activeSlots.Values) {
			if (slot.TryPullLatestFrameToUiBitmap()) {
				anyUpdated = true;
			}
		}

		if (anyUpdated) {
			FramesUpdated?.Invoke();
		}
	}

	private async Task<Action?> HandleSelfHandleReleaseAsync(IReadOnlyList<string> normalizedTargets, bool releaseAll) {
		if (isDisposed || normalizedTargets is null || normalizedTargets.Count == 0) {
			return null;
		}

		TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
		_ = dispatcher.BeginInvoke(DispatcherPriority.Send, () => {
			try {
				if (!isDisposed) {
					List<string>? hitPaths = null;
					foreach (string path in activeSlots.Keys) {
						if (releaseAll || ExplorerSelfHandleCoordinator.IsSameOrDescendantOfAny(path, normalizedTargets)) {
							hitPaths ??= [];
							hitPaths.Add(path);
						}
					}
					if (hitPaths is not null) {
						for (int i = 0; i < hitPaths.Count; i++) {
							if (activeSlots.Remove(hitPaths[i], out MediaSlot? slot)) {
								slot.DisposeAndWaitBrief();
							}
						}
						if (activeSlots.Count == 0) {
							uiFrameTimer.Stop();
						}
					}
				}
			} finally {
				_ = tcs.TrySetResult();
			}
		});

		await tcs.Task.ConfigureAwait(false);
		return null;
	}

	public void StopAll() {
		hoverDwellTimer.Stop();
		pendingHoverPath = null;
		confirmedHoverPath = null;
		lastCandidates.Clear();
		lastHoveredIndex = -1;
		transientFailureCooldownUntilTickMs.Clear();
		StopAllSlots();
	}

	public void ClearStaticCache() {
		staticImagePathSizes.Clear();
		transientFailureCooldownUntilTickMs.Clear();
	}

	private void StopAllSlots() {
		uiFrameTimer.Stop();
		if (activeSlots.Count == 0) {
			return;
		}
		foreach (MediaSlot slot in activeSlots.Values) {
			slot.Dispose();
		}
		activeSlots.Clear();
	}

	public void Dispose() {
		if (isDisposed) {
			return;
		}
		isDisposed = true;
		selfHandleHook.Dispose();
		StopAll();
	}

	private static string ToExtendedLengthPath(string path) {
		if (string.IsNullOrEmpty(path) || path.StartsWith(@"\\?\", StringComparison.Ordinal)) {
			return path;
		}
		if (path.StartsWith(@"\\", StringComparison.Ordinal)) {
			return @"\\?\UNC\" + path[2..];
		}
		return path.Length >= 240 ? @"\\?\" + path : path;
	}

	/// <summary>
	/// 32 字节零锁快速嗅探 WebP 是否含 VP8X 动画标志位（第 20 字节 bit 1），避免对静态 WebP 照片无效拉起 FFmpeg。
	/// </summary>
	private static bool IsAnimatedWebpQuickCheck(string fullPath) {
		try {
			string extPath = ToExtendedLengthPath(fullPath);
			using FileStream fs = new(extPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64);
			Span<byte> header = stackalloc byte[32];
			int read = fs.Read(header);
			if (read < 21) {
				return false;
			}
			// "RIFF" .... "WEBP"
			if (header[0] != 'R' || header[1] != 'I' || header[2] != 'F' || header[3] != 'F'
				|| header[8] != 'W' || header[9] != 'E' || header[10] != 'B' || header[11] != 'P') {
				return false;
			}
			// "VP8X" 扩展头标志位：bit 1 (0x02) 表示包含 ANIM 动图帧
			if (header[12] == 'V' && header[13] == 'P' && header[14] == '8' && header[15] == 'X') {
				return (header[20] & 0x02) != 0;
			}
			return false;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		}
	}

	private sealed unsafe class MediaSlot : IDisposable {
		private readonly string fullPath;
		private readonly string extension;
		private readonly long expectedSizeBytes;
		private readonly bool isVideo;
		private readonly int maxEdgePx;
		private readonly Action<MediaSlot, string, bool, long> onSlotEndedOrFailed;
		private readonly CancellationTokenSource cts = new();
		private readonly ManualResetEventSlim resumeSignal;
		private readonly object frameGate = new();

		private byte[]? pendingPixels;
		private int pendingWidth;
		private int pendingHeight;
		private int pendingStride;
		private bool hasNewFrame;
		private double latestProgressRatio;
		private Task? workerTask;
		private volatile bool isPriority;
		private int disposedFlag;

		public WriteableBitmap? UiBitmap { get; private set; }

		public bool IsVideo => isVideo;

		public bool IsPriority {
			get => isPriority;
			set => isPriority = value;
		}

		public double LatestProgressRatio => Volatile.Read(ref latestProgressRatio);

		public MediaSlot(
			string fullPath,
			string extension,
			long expectedSizeBytes,
			bool isVideo,
			bool isPriority,
			int maxEdgePx,
			bool initiallyPaused,
			Action<MediaSlot, string, bool, long> onSlotEndedOrFailed
		) {
			this.fullPath = fullPath;
			this.extension = extension;
			this.expectedSizeBytes = expectedSizeBytes;
			this.isVideo = isVideo;
			this.isPriority = isPriority;
			this.maxEdgePx = maxEdgePx;
			this.onSlotEndedOrFailed = onSlotEndedOrFailed;
			resumeSignal = new ManualResetEventSlim(!initiallyPaused);
		}

		public void Start() => workerTask = Task.Run(DecodeLoop);

		public void SetPaused(bool paused) {
			if (Volatile.Read(ref disposedFlag) != 0) {
				return;
			}
			try {
				if (paused) {
					resumeSignal.Reset();
				} else {
					resumeSignal.Set();
				}
			} catch (ObjectDisposedException) {
			}
		}

		public bool TryPullLatestFrameToUiBitmap() {
			byte[]? buffer;
			int w;
			int h;
			int stride;

			lock (frameGate) {
				if (!hasNewFrame || pendingPixels is null || pendingWidth <= 0 || pendingHeight <= 0) {
					return false;
				}
				buffer = pendingPixels;
				w = pendingWidth;
				h = pendingHeight;
				stride = pendingStride;
				hasNewFrame = false;
			}

			if (UiBitmap is null || UiBitmap.PixelWidth != w || UiBitmap.PixelHeight != h) {
				UiBitmap = new WriteableBitmap(w, h, 96.0, 96.0, PixelFormats.Bgra32, null);
			}

			UiBitmap.WritePixels(new Int32Rect(0, 0, w, h), buffer, stride, 0);
			return true;
		}

		public void DisposeAndWaitBrief() {
			Dispose();
			try {
				_ = workerTask?.Wait(250);
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}

		public void Dispose() {
			if (Interlocked.Exchange(ref disposedFlag, 1) != 0) {
				return;
			}
			try {
				cts.Cancel();
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
			try {
				resumeSignal.Set();
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}

		private void ReportNonCancelledFailure(CancellationToken ct, bool isConfirmedStaticImage, string reason) {
			if (ct.IsCancellationRequested || Volatile.Read(ref disposedFlag) != 0) {
				return;
			}
			if (!isConfirmedStaticImage) {
				AppLogger.Debug(AppLogCategory.Preview, $"Waterfall preview decode exited: \"{Path.GetFileName(fullPath)}\" ({reason})");
			}
			onSlotEndedOrFailed(this, fullPath, isConfirmedStaticImage, expectedSizeBytes);
		}

		private void DecodeLoop() {
			CancellationToken ct = cts.Token;
			FileStream? stream = null;
			AVFormatContext* fmtCtx = null;
			AVIOContext* avioCtx = null;
			AVCodecContext* codecCtx = null;
			SwsContext* swsCtx = null;
			AVFrame* frame = null;
			AVPacket* packet = null;

			avio_alloc_context_read_packet? readDelegate = null;
			avio_alloc_context_seek? seekDelegate = null;

			try {
				if (!FlyleafMediaEngine.EnsureStarted()) {
					ReportNonCancelledFailure(ct, isConfirmedStaticImage: false, "engine-unavailable");
					return;
				}
				if (ct.IsCancellationRequested) {
					return;
				}

				string extPath = ToExtendedLengthPath(fullPath);
				stream = new FileStream(
					extPath,
					FileMode.Open,
					FileAccess.Read,
					FileShare.ReadWrite | FileShare.Delete,
					AvioBufferSize
				);

				byte[] ioScratch = new byte[AvioBufferSize];
				FileStream localStream = stream;

				readDelegate = (void* _, byte* buf, int bufSize) => {
					if (ct.IsCancellationRequested) {
						return AVERROR_EOF;
					}
					try {
						int toRead = Math.Min(bufSize, ioScratch.Length);
						int n = localStream.Read(ioScratch, 0, toRead);
						if (n <= 0) {
							return AVERROR_EOF;
						}
						Marshal.Copy(ioScratch, 0, (nint)buf, n);
						return n;
					} catch {
						return AVERROR_EOF;
					}
				};

				seekDelegate = (void* _, long offset, IOSeekFlags whence) => {
					if (ct.IsCancellationRequested) {
						return -1;
					}
					try {
						int rawWhence = (int)whence;
						if ((rawWhence & AvSeekSize) != 0) {
							return localStream.Length;
						}
						SeekOrigin origin = (rawWhence & 0x3) switch {
							1 => SeekOrigin.Current,
							2 => SeekOrigin.End,
							_ => SeekOrigin.Begin,
						};
						return localStream.Seek(offset, origin);
					} catch {
						return -1;
					}
				};

				byte* avioBuffer = (byte*)av_malloc(AvioBufferSize);
				if (avioBuffer == null) {
					ReportNonCancelledFailure(ct, isConfirmedStaticImage: false, "avio-malloc-failed");
					return;
				}

				avioCtx = avio_alloc_context(avioBuffer, AvioBufferSize, 0, null, readDelegate, null, seekDelegate);
				if (avioCtx == null) {
					av_freep(&avioBuffer);
					ReportNonCancelledFailure(ct, isConfirmedStaticImage: false, "avio-alloc-failed");
					return;
				}

				fmtCtx = avformat_alloc_context();
				if (fmtCtx == null) {
					ReportNonCancelledFailure(ct, isConfirmedStaticImage: false, "avformat-alloc-failed");
					return;
				}
				fmtCtx->pb = avioCtx;
				fmtCtx->flags |= FmtFlags2.CustomIO;

				string formatHint = $"preview{extension}";
				AVDictionary* openOpts = null;
				int openRet = avformat_open_input(ref fmtCtx, formatHint, null, ref openOpts);
				if (openRet < 0 || fmtCtx == null) {
					ReportNonCancelledFailure(ct, isConfirmedStaticImage: false, $"avformat_open_input={openRet}");
					return;
				}

				int streamInfoRet = avformat_find_stream_info(fmtCtx, null);
				if (streamInfoRet < 0) {
					ReportNonCancelledFailure(ct, isConfirmedStaticImage: false, $"avformat_find_stream_info={streamInfoRet}");
					return;
				}

				AVCodec* decoder = null;
				int videoStreamIndex = av_find_best_stream(fmtCtx, AVMediaType.Video, -1, -1, &decoder, 0);
				if (videoStreamIndex < 0 || decoder == null) {
					ReportNonCancelledFailure(ct, isConfirmedStaticImage: false, $"no-video-stream={videoStreamIndex}");
					return;
				}

				// 丢弃音频与字幕流，预览阶段零音频解码开销
				for (uint s = 0; s < fmtCtx->nb_streams; s++) {
					if ((int)s != videoStreamIndex && fmtCtx->streams[s] != null) {
						fmtCtx->streams[s]->discard = AVDiscard.All;
					}
				}

				AVStream* vStream = fmtCtx->streams[videoStreamIndex];
				codecCtx = avcodec_alloc_context3(decoder);
				if (codecCtx == null) {
					ReportNonCancelledFailure(ct, isConfirmedStaticImage: false, "avcodec-alloc-failed");
					return;
				}
				int paramRet = avcodec_parameters_to_context(codecCtx, vStream->codecpar);
				if (paramRet < 0) {
					ReportNonCancelledFailure(ct, isConfirmedStaticImage: false, $"avcodec_parameters_to_context={paramRet}");
					return;
				}
				codecCtx->thread_count = isPriority ? 2 : 1;

				AVDictionary* codecOpts = null;
				int codecOpenRet = avcodec_open2(codecCtx, decoder, ref codecOpts);
				if (codecOpenRet < 0) {
					ReportNonCancelledFailure(ct, isConfirmedStaticImage: false, $"avcodec_open2={codecOpenRet}");
					return;
				}

				frame = av_frame_alloc();
				packet = av_packet_alloc();
				if (frame == null || packet == null) {
					ReportNonCancelledFailure(ct, isConfirmedStaticImage: false, "frame-or-packet-alloc-failed");
					return;
				}

				double timeBaseSec = (vStream->time_base.Den > 0 && vStream->time_base.Num > 0)
					? ((double)vStream->time_base.Num / vStream->time_base.Den)
					: (1.0 / 1000.0);

				double defaultFrameMs = ResolveDefaultFrameDurationMs(vStream, isVideo);
				double totalDurationSec = ResolveTotalDurationSeconds(fmtCtx, vStream, timeBaseSec);

				int dstW = 0;
				int dstH = 0;
				int dstStride = 0;
				int srcW = 0;
				int srcH = 0;
				AVPixelFormat srcFmt = AVPixelFormat.None;
				byte[]? dstWorkBuffer = null;
				byte[]? dstSwapBuffer = null;

				int framesDecodedInPass = 0;
				int framesPresentedInPass = 0;
				double prevPtsSec = double.NaN;
				double accumulatedMediaMs = 0.0;
				double lastPresentedMediaMs = double.NegativeInfinity;
				Stopwatch passWallClock = new();

				void DrainDecodedFrames() {
					while (!ct.IsCancellationRequested) {
						int recvRet = avcodec_receive_frame(codecCtx, frame);
						if (recvRet == AvErrorEagain || recvRet == AVERROR_EOF || recvRet < 0) {
							break;
						}

						framesDecodedInPass++;
						int fw = frame->width;
						int fh = frame->height;
						AVPixelFormat ffmt = (AVPixelFormat)frame->format;
						if (fw <= 0 || fh <= 0 || ffmt == AVPixelFormat.None) {
							av_frame_unref(frame);
							continue;
						}

						// 基于 PTS / 帧时长累积媒体时间，与墙钟严格 1.0x 对齐，避免高帧率视频快进跳帧
						double minIntervalMs = isPriority
							? (isVideo ? 33.0 : 25.0)
							: (isVideo ? 62.0 : 48.0);
						double frameDelayMs = defaultFrameMs;

						long bestTs = frame->best_effort_timestamp != AvNoPtsValue ? frame->best_effort_timestamp : frame->pts;
						double ptsSec = bestTs != AvNoPtsValue ? (bestTs * timeBaseSec) : double.NaN;
						if (!double.IsNaN(ptsSec)) {
							if (!double.IsNaN(prevPtsSec) && ptsSec > prevPtsSec) {
								double deltaMs = (ptsSec - prevPtsSec) * 1000.0;
								if (deltaMs is >= 4.0 and <= 2000.0) {
									frameDelayMs = deltaMs;
								}
							}
							prevPtsSec = ptsSec;
							if (totalDurationSec > 0.1) {
								Volatile.Write(ref latestProgressRatio, Math.Clamp(ptsSec / totalDurationSec, 0.0, 1.0));
							}
						} else if (frame->duration > 0) {
							double durMs = frame->duration * timeBaseSec * 1000.0;
							if (durMs is >= 4.0 and <= 2000.0) {
								frameDelayMs = durMs;
							}
						}

						if (framesDecodedInPass == 1) {
							accumulatedMediaMs = 0.0;
							passWallClock.Restart();
						} else {
							accumulatedMediaMs += Math.Clamp(frameDelayMs, 4.0, 2000.0);
						}

						// 仅在高帧率视频（如 60fps）相邻媒体帧间隔小于目标展示周期时跳过冗余 sws_scale，保持 1.0x 原速
						if (isVideo && framesPresentedInPass > 0 && (accumulatedMediaMs - lastPresentedMediaMs) < (minIntervalMs * 0.85)) {
							av_frame_unref(frame);
							continue;
						}

						if (swsCtx == null || fw != srcW || fh != srcH || ffmt != srcFmt) {
							if (swsCtx != null) {
								sws_freeContext(swsCtx);
								swsCtx = null;
							}
							srcW = fw;
							srcH = fh;
							srcFmt = ffmt;

							double scale = Math.Min(1.0, (double)maxEdgePx / Math.Max(fw, fh));
							dstW = Math.Max(2, ((int)Math.Round(fw * scale)) & ~1);
							dstH = Math.Max(2, ((int)Math.Round(fh * scale)) & ~1);
							dstStride = dstW * 4;
							int bytesNeeded = dstStride * dstH;
							dstWorkBuffer = new byte[bytesNeeded];
							dstSwapBuffer = new byte[bytesNeeded];

							swsCtx = sws_getContext(
								srcW,
								srcH,
								srcFmt,
								dstW,
								dstH,
								AVPixelFormat.BGRA,
								SwsFlags.Bilinear,
								null,
								null,
								null
							);
						}

						if (swsCtx != null && dstWorkBuffer is not null && dstSwapBuffer is not null) {
							fixed (byte* dstPtr = dstWorkBuffer) {
								byte*[] srcData = [
									(byte*)frame->data[0], (byte*)frame->data[1], (byte*)frame->data[2], (byte*)frame->data[3],
									(byte*)frame->data[4], (byte*)frame->data[5], (byte*)frame->data[6], (byte*)frame->data[7],
								];
								int[] srcLines = [
									frame->linesize[0], frame->linesize[1], frame->linesize[2], frame->linesize[3],
									frame->linesize[4], frame->linesize[5], frame->linesize[6], frame->linesize[7],
								];
								byte*[] dstData = [dstPtr, null, null, null];
								int[] dstLines = [dstStride, 0, 0, 0];

								fixed (byte** pSrc = srcData)
								fixed (int* pSrcLines = srcLines)
								fixed (byte** pDst = dstData)
								fixed (int* pDstLines = dstLines) {
									_ = sws_scale(swsCtx, pSrc, pSrcLines, 0, srcH, pDst, pDstLines);
								}
							}

							lock (frameGate) {
								(dstWorkBuffer, dstSwapBuffer) = (dstSwapBuffer, dstWorkBuffer);
								pendingPixels = dstSwapBuffer;
								pendingWidth = dstW;
								pendingHeight = dstH;
								pendingStride = dstStride;
								hasNewFrame = true;
							}
							framesPresentedInPass++;
							lastPresentedMediaMs = accumulatedMediaMs;
						}

						av_frame_unref(frame);

						double waitMs = accumulatedMediaMs - passWallClock.Elapsed.TotalMilliseconds;
						if (waitMs > 2.0) {
							int remainingMs = (int)Math.Min(1500.0, Math.Round(waitMs));
							if (remainingMs > 0) {
								_ = ct.WaitHandle.WaitOne(remainingMs);
							}
						}
					}
				}

				while (!ct.IsCancellationRequested) {
					if (!resumeSignal.IsSet) {
						passWallClock.Stop();
						try {
							resumeSignal.Wait(ct);
						} catch (OperationCanceledException) {
							break;
						}
						if (framesDecodedInPass > 0) {
							passWallClock.Start();
						}
						continue;
					}

					int readRet = av_read_frame(fmtCtx, packet);
					if (readRet == AVERROR_EOF) {
						if (ct.IsCancellationRequested) {
							break;
						}

						// 冲刷解码器中尚未吐出的 B 帧缓冲，避免极短视频误判为无帧
						_ = avcodec_send_packet(codecCtx, null);
						DrainDecodedFrames();
						if (ct.IsCancellationRequested) {
							break;
						}

						if (!isVideo && framesDecodedInPass <= 1) {
							// 确认是静态单帧 GIF / WebP，立即止损并记录
							ReportNonCancelledFailure(ct, isConfirmedStaticImage: true, "static-single-frame");
							break;
						}
						if (framesDecodedInPass <= 0) {
							ReportNonCancelledFailure(ct, isConfirmedStaticImage: false, "eof-zero-frames");
							break;
						}

						// 循环重播：安全回到开头
						_ = av_seek_frame(fmtCtx, videoStreamIndex, 0, SeekFlags.Backward);
						avcodec_flush_buffers(codecCtx);
						framesDecodedInPass = 0;
						framesPresentedInPass = 0;
						prevPtsSec = double.NaN;
						accumulatedMediaMs = 0.0;
						lastPresentedMediaMs = double.NegativeInfinity;
						passWallClock.Reset();
						Volatile.Write(ref latestProgressRatio, 0.0);
						continue;
					}

					if (readRet < 0) {
						ReportNonCancelledFailure(ct, isConfirmedStaticImage: false, $"av_read_frame={readRet}");
						break;
					}

					if (packet->stream_index != videoStreamIndex) {
						av_packet_unref(packet);
						continue;
					}

					int sendRet = avcodec_send_packet(codecCtx, packet);
					av_packet_unref(packet);
					if (sendRet < 0 && sendRet != AvErrorEagain) {
						continue;
					}

					DrainDecodedFrames();
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				ReportNonCancelledFailure(ct, isConfirmedStaticImage: false, ex.GetType().Name);
			} finally {
				if (swsCtx != null) {
					sws_freeContext(swsCtx);
				}
				if (frame != null) {
					av_frame_free(ref frame);
				}
				if (packet != null) {
					av_packet_free(ref packet);
				}
				if (codecCtx != null) {
					avcodec_free_context(ref codecCtx);
				}
				if (fmtCtx != null) {
					avformat_close_input(ref fmtCtx);
				}
				if (avioCtx != null) {
					av_freep(&avioCtx->buffer);
					avio_context_free(ref avioCtx);
				}
				GC.KeepAlive(readDelegate);
				GC.KeepAlive(seekDelegate);
				try {
					stream?.Dispose();
				} catch (Exception ex) {
					Debug.WriteLine(ex);
				}
				try {
					cts.Dispose();
					resumeSignal.Dispose();
				} catch (Exception ex) {
					Debug.WriteLine(ex);
				}
			}
		}

		private static double ResolveDefaultFrameDurationMs(AVStream* vStream, bool isVideo) {
			AVRational rate = vStream->avg_frame_rate.Den > 0 && vStream->avg_frame_rate.Num > 0
				? vStream->avg_frame_rate
				: vStream->r_frame_rate;
			if (rate.Den > 0 && rate.Num > 0) {
				double fps = (double)rate.Num / rate.Den;
				if (fps is >= 1.0 and <= 120.0) {
					return 1000.0 / fps;
				}
			}
			return isVideo ? 41.6 : 80.0;
		}

		private static double ResolveTotalDurationSeconds(AVFormatContext* fmtCtx, AVStream* vStream, double timeBaseSec) {
			if (vStream->duration > 0 && vStream->duration != AvNoPtsValue) {
				double s = vStream->duration * timeBaseSec;
				if (s is > 0.05 and < 864000.0) {
					return s;
				}
			}
			if (fmtCtx->duration > 0 && fmtCtx->duration != AvNoPtsValue) {
				double s = fmtCtx->duration / 1_000_000.0;
				if (s is > 0.05 and < 864000.0) {
					return s;
				}
			}
			return 0.0;
		}
	}
}
