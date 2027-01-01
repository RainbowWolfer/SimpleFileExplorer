using RW.Icons;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SimpleFileExplorer.Controls;

/// <summary>
/// 自研像素级虚拟化瀑布流视图：
/// 1. 统一承载「横向等高齐边（Justified）」与「纵向等宽错落（Masonry）」两种排版方向，完整支持分组折叠、颜色过滤与 Git 状态角标；
/// 2. 命中 SQLite / 内存索引原图比例秒级排版，未缓存图后台解码后节流重排并锁定视口顶边锚点零跳动；
/// 3. 内置零锁、零 Airspace 穿透的 GIF / 动态 WebP 与视频悬停或视口自动播放，以及键鼠 2D 框选、空间方向键、原位 F2 重命名、OLE 拖拽与 Surface 触屏双指缩放。
/// </summary>
public sealed class ExplorerWaterfallView : FrameworkElement, IScrollInfo {
	private const double DefaultOuterPadding = 10.0;
	private const double DefaultTileGap = 8.0;
	private const double TileCornerRadius = 6.0;
	private const double AlwaysBottomFooterHeight = 26.0;
	private const double MarqueeStartThreshold = 4.0;

	public static readonly DependencyProperty EntriesProperty = DependencyProperty.Register(
		nameof(Entries),
		typeof(FileEntry[]),
		typeof(ExplorerWaterfallView),
		new PropertyMetadata(Array.Empty<FileEntry>(), OnEntriesChanged)
	);

	public static readonly DependencyProperty HighlightQueryProperty = DependencyProperty.Register(
		nameof(HighlightQuery),
		typeof(string),
		typeof(ExplorerWaterfallView),
		new PropertyMetadata(string.Empty, OnHighlightQueryChanged)
	);

	public static readonly DependencyProperty HighlightMatcherProperty = DependencyProperty.Register(
		nameof(HighlightMatcher),
		typeof(FileQueryMatcher),
		typeof(ExplorerWaterfallView),
		new PropertyMetadata(null, OnHighlightQueryChanged)
	);

	public static readonly DependencyProperty SelectionModelProperty = DependencyProperty.Register(
		nameof(SelectionModel),
		typeof(FileSelectionModel),
		typeof(ExplorerWaterfallView),
		new PropertyMetadata(null, OnSelectionModelChanged)
	);

	public static readonly DependencyProperty EmptyMessageProperty = DependencyProperty.Register(
		nameof(EmptyMessage),
		typeof(string),
		typeof(ExplorerWaterfallView),
		new FrameworkPropertyMetadata("此文件夹为空", FrameworkPropertyMetadataOptions.AffectsRender)
	);

	public static readonly DependencyProperty IsErrorStateProperty = DependencyProperty.Register(
		nameof(IsErrorState),
		typeof(bool),
		typeof(ExplorerWaterfallView),
		new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender)
	);

	public static readonly DependencyProperty BaseSizeProperty = DependencyProperty.Register(
		nameof(BaseSize),
		typeof(int),
		typeof(ExplorerWaterfallView),
		new FrameworkPropertyMetadata(WaterfallViewLimits.DefaultBaseSize, FrameworkPropertyMetadataOptions.AffectsRender, OnLayoutAffectingPropertyChanged)
	);

	public static readonly DependencyProperty OrientationProperty = DependencyProperty.Register(
		nameof(Orientation),
		typeof(WaterfallOrientation),
		typeof(ExplorerWaterfallView),
		new FrameworkPropertyMetadata(WaterfallOrientation.Horizontal, FrameworkPropertyMetadataOptions.AffectsRender, OnLayoutAffectingPropertyChanged)
	);

	public static readonly DependencyProperty LabelModeProperty = DependencyProperty.Register(
		nameof(LabelMode),
		typeof(WaterfallLabelMode),
		typeof(ExplorerWaterfallView),
		new FrameworkPropertyMetadata(WaterfallLabelMode.HoverOverlay, FrameworkPropertyMetadataOptions.AffectsRender, OnLayoutAffectingPropertyChanged)
	);

	public WaterfallOrientation Orientation {
		get => (WaterfallOrientation)GetValue(OrientationProperty);
		set => SetValue(OrientationProperty, value);
	}

	public WaterfallLabelMode LabelMode {
		get => (WaterfallLabelMode)GetValue(LabelModeProperty);
		set => SetValue(LabelModeProperty, value);
	}

	public static readonly DependencyProperty CurrentDirectoryPathProperty = DependencyProperty.Register(
		nameof(CurrentDirectoryPath),
		typeof(string),
		typeof(ExplorerWaterfallView),
		new PropertyMetadata(null)
	);

	public static readonly DependencyProperty GitSnapshotProperty = DependencyProperty.Register(
		nameof(GitSnapshot),
		typeof(GitRepositorySnapshot),
		typeof(ExplorerWaterfallView),
		new FrameworkPropertyMetadata(GitRepositorySnapshot.NotARepository, FrameworkPropertyMetadataOptions.AffectsRender)
	);

	public static readonly DependencyProperty GroupSectionsProperty = DependencyProperty.Register(
		nameof(GroupSections),
		typeof(FileEntryGroupSection[]),
		typeof(ExplorerWaterfallView),
		new PropertyMetadata(Array.Empty<FileEntryGroupSection>(), OnGroupSectionsChanged)
	);

	private static readonly Typeface CachedMonoTypeface = new(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

	private const int MaxFullPathMapEntries = 32768;

	private Size extent;
	private Size viewport;

	private FileEntry[]? aspectRatioCachedEntries;
	private double[] itemAspectRatios = [];
	private readonly Dictionary<string, int> pathToIndexMap = new(StringComparer.OrdinalIgnoreCase);
	private WaterfallLayoutSnapshot layoutSnapshot = WaterfallLayoutSnapshot.Empty;
	private WaterfallScrollAnchor savedScrollAnchor = WaterfallScrollAnchor.AtTop;
	private bool hasStructuralChangeSinceAnchor;
	private bool preserveAnchorOnNextBuild;
	private bool coalescedMediaSyncPending;
	private bool isLayoutDirty = true;
	private double lastLayoutWidth = -1.0;

	private readonly List<int> visibleTileBuffer = new(64);
	private readonly List<int> nearViewportTileBuffer = new(256);
	private readonly HashSet<int> visibleTileDedup = [];
	private readonly List<WaterfallMediaCandidate> visibleMediaCandidates = new(32);

	private int hoverIndex = -1;
	private int hoverGroupIndex = -1;
	private double preferredNavAnchorX = double.NaN;
	private int pendingDeferredSingleSelectIndex = -1;
	private bool isFileDragCandidate;
	private Point fileDragStartPoint;
	private bool isDropViewportActive;
	private int dropTargetIndex = -1;

	private bool isMarqueeCandidate;
	private bool isMarqueeDragging;
	private bool marqueeInvertBaseline;
	private bool[] marqueeBaseline = [];
	private bool[] marqueeHitMask = [];
	private int marqueePrevHitMin = -1;
	private int marqueePrevHitMax = -1;
	private Point marqueeMouseDownScreen;
	private Point marqueeStartDoc;
	private Point marqueeCurrentScreen;
	private DispatcherTimer? autoScrollTimer;

	private readonly DispatcherTimer reflowDebounceTimer;
	private readonly DispatcherTimer scrollSettleTimer;
	private bool isScrollSettling;
	private Window? hookedHostWindow;

	private readonly TypeAheadFindController typeAhead = new();
	private readonly VirtualItemToolTipController toolTipController;
	private readonly TouchTapHoldRecognizer touchRecognizer;
	private readonly WaterfallMediaPreviewController mediaController;
	private readonly List<TextHighlightSpan> highlightSpanBuffer = [];
	private FileQueryMatcher highlightMatcher = FileQueryMatcher.Empty;
	private double pinchBaseSizeAccumulator;

	private ExplorerPalette cachedPalette;
	private WaterfallPaletteBrushes? paletteBrushes;
	private Typeface cachedTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
	private Typeface cachedSemiBoldTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

	public event Action<string, bool>? TypeAheadStateChanged;

	public event Action<FileEntry>? ItemActivated;

	public event Action<ExplorerLocation>? OpenInNewTabRequested;

	public event Action? NavigateUpRequested;

	public event Action<int>? BaseSizeZoomDeltaRequested;

	public event Action? ViewportOrLayoutChanged;

	public event Action<FileDropRequest>? FilesDropped;

	public event Action<DragDropEffects>? DragOutCompleted;

	public event Action<DetailsContextMenuRequest>? ContextMenuRequested;

	public event Action<string>? GroupToggleCollapseRequested;

	public event Action<bool>? AllGroupsCollapseStateRequested;

	public event Action<GroupHeaderContextMenuRequest>? GroupHeaderContextMenuRequested;

	public FileEntry[] Entries {
		get => (FileEntry[])GetValue(EntriesProperty);
		set => SetValue(EntriesProperty, value);
	}

	public string HighlightQuery {
		get => (string)GetValue(HighlightQueryProperty);
		set => SetValue(HighlightQueryProperty, value);
	}

	public FileQueryMatcher? HighlightMatcher {
		get => (FileQueryMatcher?)GetValue(HighlightMatcherProperty);
		set => SetValue(HighlightMatcherProperty, value);
	}

	public FileSelectionModel? SelectionModel {
		get => (FileSelectionModel?)GetValue(SelectionModelProperty);
		set => SetValue(SelectionModelProperty, value);
	}

	public string EmptyMessage {
		get => (string)GetValue(EmptyMessageProperty);
		set => SetValue(EmptyMessageProperty, value);
	}

	public bool IsErrorState {
		get => (bool)GetValue(IsErrorStateProperty);
		set => SetValue(IsErrorStateProperty, value);
	}

	public int BaseSize {
		get => (int)GetValue(BaseSizeProperty);
		set => SetValue(BaseSizeProperty, value);
	}

	public string? CurrentDirectoryPath {
		get => (string?)GetValue(CurrentDirectoryPathProperty);
		set => SetValue(CurrentDirectoryPathProperty, value);
	}

	public GitRepositorySnapshot GitSnapshot {
		get => (GitRepositorySnapshot)GetValue(GitSnapshotProperty);
		set => SetValue(GitSnapshotProperty, value);
	}

	public FileEntryGroupSection[] GroupSections {
		get => (FileEntryGroupSection[])GetValue(GroupSectionsProperty);
		set => SetValue(GroupSectionsProperty, value);
	}

	public int EditingRowIndex {
		get;
		set {
			if (field != value) {
				field = value;
				InvalidateVisual();
			}
		}
	} = -1;

	public int ItemCount => Entries?.Length ?? 0;

	public int SelectedCount => SelectionModel?.SelectedCount ?? 0;

	public bool IsPointerInteracting => isMarqueeCandidate || isMarqueeDragging || isFileDragCandidate;

	private static double OuterPadding => Math.Max(4.0, AppSettingsService.Instance.Model.UiSpacing.ThumbnailOuterPadding > 0 ? AppSettingsService.Instance.Model.UiSpacing.ThumbnailOuterPadding : DefaultOuterPadding);

	private static double TileGap => Math.Max(4.0, AppSettingsService.Instance.Model.UiSpacing.ThumbnailCardGap > 0 ? AppSettingsService.Instance.Model.UiSpacing.ThumbnailCardGap : DefaultTileGap);

	public ExplorerWaterfallView() {
		Focusable = true;
		AllowDrop = true;
		FocusVisualStyle = null;
		IsManipulationEnabled = true;
		SnapsToDevicePixels = true;
		UseLayoutRounding = true;
		ClipToBounds = true;

		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
		IsVisibleChanged += OnIsVisibleChanged;
		InputMethod.SetIsInputMethodEnabled(this, false);

		typeAhead.StateChanged += OnTypeAheadStateChanged;
		toolTipController = new VirtualItemToolTipController(this, () => isMarqueeCandidate || isMarqueeDragging || isFileDragCandidate || EditingRowIndex >= 0);
		touchRecognizer = new TouchTapHoldRecognizer(
			this,
			onTap: pos => HandleTouchTap(pos, isDoubleTap: false),
			onDoubleTap: pos => HandleTouchTap(pos, isDoubleTap: true),
			onLongPress: pos => OpenContextMenuAt(pos, preferNativeShellMenu: false)
		);

		mediaController = new WaterfallMediaPreviewController(Dispatcher);
		mediaController.FramesUpdated += OnMediaFramesUpdated;

		reflowDebounceTimer = new DispatcherTimer(
			TimeSpan.FromMilliseconds(120),
			DispatcherPriority.Background,
			OnReflowDebounceTick,
			Dispatcher
		) {
			IsEnabled = false,
		};

		scrollSettleTimer = new DispatcherTimer(
			TimeSpan.FromMilliseconds(160),
			DispatcherPriority.Background,
			OnScrollSettleTick,
			Dispatcher
		) {
			IsEnabled = false,
		};
	}

	private void OnTypeAheadStateChanged() {
		TypeAheadStateChanged?.Invoke(typeAhead.Query, typeAhead.HasMatch);
		InvalidateVisual();
	}

	private void OnMediaFramesUpdated() {
		if (IsVisible) {
			InvalidateVisual();
		}
	}

	private void OnReflowDebounceTick(object? sender, EventArgs e) {
		reflowDebounceTimer.Stop();
		if (ItemCount == 0 || RenderSize.Width <= 1.0) {
			return;
		}
		RebuildLayoutPreservingAnchor(RenderSize);
		RefreshHoverFromPointerPosition(syncMedia: false);
		InvalidateVisual();
		SyncVisibleMediaTargets();
	}

	private void OnScrollSettleTick(object? sender, EventArgs e) {
		scrollSettleTimer.Stop();
		isScrollSettling = false;
		RefreshHoverFromPointerPosition(syncMedia: false);
		UpdateMediaPauseState();
		SyncVisibleMediaTargets();
	}

	private void OnLoaded(object sender, RoutedEventArgs e) {
		ThemeManager.Instance.ThemeChanged += OnThemeChanged;
		ThumbnailCacheService.Instance.ThumbnailsUpdated += OnAsyncThumbnailsUpdated;
		FileIconService.Instance.NativeIconsLoaded += OnSimpleRepaintNeeded;
		ExplorerClipboardService.Instance.CutPathsChanged += OnSimpleRepaintNeeded;
		FileNameColorFilterService.Instance.StructureCacheUpdated += OnSimpleRepaintNeeded;
		AppSettingsService.Instance.SettingsChanged += OnSettingsChanged;

		AttachHostWindowHooks();

		FontFamily family = TextBlock.GetFontFamily(this);
		cachedTypeface = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
		cachedSemiBoldTypeface = new Typeface(family, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

		isLayoutDirty = true;
		if (IsVisible) {
			EnsureAspectRatioCacheReady();
			UpdateScrollMetrics();
			UpdateMediaPauseState();
			InvalidateVisual();
			ScheduleCoalescedMediaSync();
		}
	}

	private void OnUnloaded(object sender, RoutedEventArgs e) {
		ThemeManager.Instance.ThemeChanged -= OnThemeChanged;
		ThumbnailCacheService.Instance.ThumbnailsUpdated -= OnAsyncThumbnailsUpdated;
		FileIconService.Instance.NativeIconsLoaded -= OnSimpleRepaintNeeded;
		ExplorerClipboardService.Instance.CutPathsChanged -= OnSimpleRepaintNeeded;
		FileNameColorFilterService.Instance.StructureCacheUpdated -= OnSimpleRepaintNeeded;
		AppSettingsService.Instance.SettingsChanged -= OnSettingsChanged;

		DetachHostWindowHooks();
		reflowDebounceTimer.Stop();
		scrollSettleTimer.Stop();
		isScrollSettling = false;
		StopAutoScrollTimer();
		mediaController.StopAll();
		typeAhead.Clear();
		typeAhead.Dispose();
	}

	public void DisposeMediaResources() {
		reflowDebounceTimer.Stop();
		scrollSettleTimer.Stop();
		mediaController.Dispose();
	}

	private void AttachHostWindowHooks() {
		DetachHostWindowHooks();
		Window? win = Window.GetWindow(this);
		if (win is not null) {
			hookedHostWindow = win;
			win.Activated += OnHostWindowStateChanged;
			win.Deactivated += OnHostWindowStateChanged;
			win.StateChanged += OnHostWindowStateChanged;
		}
	}

	private void DetachHostWindowHooks() {
		if (hookedHostWindow is not null) {
			hookedHostWindow.Activated -= OnHostWindowStateChanged;
			hookedHostWindow.Deactivated -= OnHostWindowStateChanged;
			hookedHostWindow.StateChanged -= OnHostWindowStateChanged;
			hookedHostWindow = null;
		}
	}

	private void OnHostWindowStateChanged(object? sender, EventArgs e) {
		UpdateMediaPauseState();
		if (hookedHostWindow is { IsActive: true, WindowState: not WindowState.Minimized }) {
			RefreshHoverFromPointerPosition(syncMedia: true);
		}
	}

	private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) {
		if (!IsVisible) {
			toolTipController.Hide();
			reflowDebounceTimer.Stop();
			scrollSettleTimer.Stop();
			isScrollSettling = false;
			mediaController.StopAll();
		} else {
			if (hookedHostWindow is null) {
				AttachHostWindowHooks();
			}
			EnsureAspectRatioCacheReady();
			InvalidateMeasure();
			UpdateScrollMetrics();
			UpdateMediaPauseState();
			InvalidateVisual();
			ScheduleCoalescedMediaSync();
		}
	}

	private void ScheduleCoalescedMediaSync() {
		if (coalescedMediaSyncPending || !IsVisible) {
			return;
		}
		coalescedMediaSyncPending = true;
		_ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => {
			coalescedMediaSyncPending = false;
			if (IsVisible && IsLoaded) {
				RefreshHoverFromPointerPosition(syncMedia: false);
				SyncVisibleMediaTargets();
			}
		});
	}

	private void RefreshHoverFromPointerPosition(bool syncMedia) {
		if (!IsVisible || !IsLoaded || isMarqueeDragging || isFileDragCandidate) {
			return;
		}
		if (!IsMouseOver || Entries is not { Length: > 0 } || RenderSize.Width <= 1.0 || RenderSize.Height <= 1.0) {
			return;
		}

		Point pos = Mouse.GetPosition(this);
		HitTestBodyPoint(pos, out int hit, out int hitGroup);
		bool changed = hit != hoverIndex || hitGroup != hoverGroupIndex;
		if (changed) {
			hoverIndex = hit;
			hoverGroupIndex = hitGroup;
			UpdateHoverTooltip(hit, hitGroup, pos);
			InvalidateVisual();
		}
		if (syncMedia) {
			SyncVisibleMediaTargets();
		}
	}

	private void UpdateMediaPauseState() {
		bool windowActive = hookedHostWindow is null || (hookedHostWindow.IsActive && hookedHostWindow.WindowState != WindowState.Minimized);
		bool shouldPause = !IsVisible || !IsLoaded || !windowActive || isScrollSettling || isMarqueeDragging;
		mediaController.SetPaused(shouldPause);
	}

	private void OnThemeChanged() {
		paletteBrushes = null;
		InvalidateVisual();
	}

	private void OnSettingsChanged() {
		if (!Dispatcher.CheckAccess()) {
			_ = Dispatcher.BeginInvoke(DispatcherPriority.Render, OnSettingsChanged);
			return;
		}
		isLayoutDirty = true;
		hasStructuralChangeSinceAnchor = true;
		savedScrollAnchor = savedScrollAnchor.InvalidateExactWidthMatch();
		if (!IsVisible) {
			return;
		}
		RebuildLayoutPreservingAnchor(RenderSize);
		InvalidateVisual();
		ScheduleCoalescedMediaSync();
		ViewportOrLayoutChanged?.Invoke();
	}

	private void OnSimpleRepaintNeeded() {
		if (!Dispatcher.CheckAccess()) {
			_ = Dispatcher.BeginInvoke(DispatcherPriority.Render, InvalidateVisual);
			return;
		}
		if (IsVisible) {
			InvalidateVisual();
		}
	}

	private void OnSimpleRepaintNeeded(IReadOnlyList<string> _) => OnSimpleRepaintNeeded();

	private void OnAsyncThumbnailsUpdated(IReadOnlyList<string> updatedPaths) {
		FileEntry[] items = Entries;
		if (items is null || items.Length == 0 || !IsVisible || updatedPaths.Count == 0) {
			return;
		}

		bool anyRatioChanged = false;
		bool anyVisibleUpdated = false;
		double viewTop = VerticalOffset;
		double viewBottom = VerticalOffset + RenderSize.Height;

		if (pathToIndexMap.Count > 0) {
			for (int k = 0; k < updatedPaths.Count; k++) {
				if (!pathToIndexMap.TryGetValue(updatedPaths[k], out int idx) || (uint)idx >= (uint)items.Length) {
					continue;
				}

				ref readonly FileEntry entry = ref items[idx];
				double newRatio = ResolveKnownAspectRatio(in entry, allowThumbnailPixelFallback: true);
				if (idx < itemAspectRatios.Length && Math.Abs(newRatio - itemAspectRatios[idx]) > 0.03) {
					itemAspectRatios[idx] = newRatio;
					anyRatioChanged = true;
				}

				if ((uint)idx < (uint)layoutSnapshot.Tiles.Length) {
					ref readonly WaterfallTileLayout tile = ref layoutSnapshot.Tiles[idx];
					if (tile.IsVisible && tile.Bounds.Bottom >= viewTop && tile.Bounds.Top <= viewBottom) {
						anyVisibleUpdated = true;
					}
				}
			}
		} else if (layoutSnapshot.Tiles.Length == items.Length) {
			// 超大目录（> 3.2 万项）免构建大字典，仅检查当前视口及上下缓冲区内的可见卡片，避免后台远端预生成频繁引发全量重排
			layoutSnapshot.CollectVisibleTiles(viewTop - 1536.0, viewBottom + 2560.0, nearViewportTileBuffer, visibleTileDedup);
			HashSet<string>? updatedSet = updatedPaths.Count > 6
				? new HashSet<string>(updatedPaths, StringComparer.OrdinalIgnoreCase)
				: null;

			for (int i = 0; i < nearViewportTileBuffer.Count; i++) {
				int idx = nearViewportTileBuffer[i];
				if ((uint)idx >= (uint)items.Length) {
					continue;
				}
				string itemPath = items[idx].FullPath;
				bool matched = false;
				if (updatedSet is not null) {
					matched = updatedSet.Contains(itemPath);
				} else {
					for (int k = 0; k < updatedPaths.Count; k++) {
						if (string.Equals(itemPath, updatedPaths[k], StringComparison.OrdinalIgnoreCase)) {
							matched = true;
							break;
						}
					}
				}
				if (!matched) {
					continue;
				}

				ref readonly FileEntry entry = ref items[idx];
				double newRatio = ResolveKnownAspectRatio(in entry, allowThumbnailPixelFallback: true);
				if (idx < itemAspectRatios.Length && Math.Abs(newRatio - itemAspectRatios[idx]) > 0.03) {
					itemAspectRatios[idx] = newRatio;
					anyRatioChanged = true;
				}

				ref readonly WaterfallTileLayout tile = ref layoutSnapshot.Tiles[idx];
				if (tile.IsVisible && tile.Bounds.Bottom >= viewTop && tile.Bounds.Top <= viewBottom) {
					anyVisibleUpdated = true;
				}
			}
		}

		if (anyRatioChanged) {
			hasStructuralChangeSinceAnchor = true;
			savedScrollAnchor = savedScrollAnchor.InvalidateExactWidthMatch();
			isLayoutDirty = true;
			if (!reflowDebounceTimer.IsEnabled) {
				reflowDebounceTimer.Start();
			}
		}

		if (anyVisibleUpdated) {
			InvalidateVisual();
		}
	}

	private static void OnHighlightQueryChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is ExplorerWaterfallView view) {
			FileQueryMatcher? explicitMatcher = view.HighlightMatcher;
			if (explicitMatcher is not null) {
				view.highlightMatcher = explicitMatcher;
			} else {
				string raw = view.HighlightQuery ?? string.Empty;
				view.highlightMatcher = string.IsNullOrWhiteSpace(raw) ? FileQueryMatcher.Empty : new FileQueryMatcher(raw);
			}
			view.InvalidateVisual();
		}
	}

	private static void OnEntriesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is ExplorerWaterfallView view) {
			view.typeAhead.Clear();
			view.hoverIndex = -1;
			view.hoverGroupIndex = -1;
			view.preferredNavAnchorX = double.NaN;
			view.toolTipController.Hide();
			view.reflowDebounceTimer.Stop();
			view.scrollSettleTimer.Stop();
			view.isScrollSettling = false;
			view.mediaController.StopAll();
			view.aspectRatioCachedEntries = null;
			view.itemAspectRatios = [];
			view.pathToIndexMap.Clear();
			view.layoutSnapshot = WaterfallLayoutSnapshot.Empty;
			view.lastLayoutWidth = -1.0;
			view.isLayoutDirty = true;
			view.VerticalOffset = 0.0;
			view.savedScrollAnchor = WaterfallScrollAnchor.AtTop;
			view.hasStructuralChangeSinceAnchor = false;
			view.preserveAnchorOnNextBuild = false;

			if (!view.IsVisible) {
				return;
			}

			view.InvalidateMeasure();
			view.InvalidateVisual();
			view.ScheduleCoalescedMediaSync();
		}
	}

	private static void OnGroupSectionsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is ExplorerWaterfallView view) {
			view.hoverIndex = -1;
			view.hoverGroupIndex = -1;
			view.preferredNavAnchorX = double.NaN;
			view.toolTipController.Hide();
			view.hasStructuralChangeSinceAnchor = true;
			if (view.VerticalOffset > 1.0
				&& !view.savedScrollAnchor.IsValid
				&& view.layoutSnapshot.Tiles.Length == view.ItemCount
				&& view.lastLayoutWidth > 0.0) {
				view.savedScrollAnchor = view.layoutSnapshot.CaptureScrollAnchor(view.VerticalOffset, view.lastLayoutWidth);
			}
			view.savedScrollAnchor = view.savedScrollAnchor.InvalidateExactWidthMatch();
			view.preserveAnchorOnNextBuild = view.VerticalOffset > 1.0;
			view.isLayoutDirty = true;

			if (!view.IsVisible) {
				return;
			}

			view.InvalidateMeasure();
			view.InvalidateVisual();
			view.ScheduleCoalescedMediaSync();
		}
	}

	private static void OnLayoutAffectingPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is ExplorerWaterfallView view) {
			view.isLayoutDirty = true;
			view.hasStructuralChangeSinceAnchor = true;
			view.savedScrollAnchor = view.savedScrollAnchor.InvalidateExactWidthMatch();
			if (!view.IsVisible) {
				return;
			}
			view.RebuildLayoutPreservingAnchor(view.RenderSize);
			view.InvalidateVisual();
			view.ScheduleCoalescedMediaSync();
			view.ViewportOrLayoutChanged?.Invoke();
		}
	}

	private static void OnSelectionModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is not ExplorerWaterfallView view) {
			return;
		}
		if (e.OldValue is FileSelectionModel oldSel) {
			oldSel.SelectionChanged -= view.OnSelectionChanged;
		}
		if (e.NewValue is FileSelectionModel newSel) {
			newSel.SelectionChanged += view.OnSelectionChanged;
		}
		view.InvalidateVisual();
	}

	private void OnSelectionChanged() {
		InvalidateVisual();
		ViewportOrLayoutChanged?.Invoke();
	}

	private void EnsureAspectRatioCacheReady() {
		FileEntry[] items = Entries ?? [];
		if (ReferenceEquals(aspectRatioCachedEntries, items) && itemAspectRatios.Length == items.Length) {
			return;
		}

		aspectRatioCachedEntries = items;
		pathToIndexMap.Clear();
		if (items.Length == 0) {
			itemAspectRatios = [];
			return;
		}

		itemAspectRatios = new double[items.Length];
		ThumbnailCacheService.Instance.PopulateKnownAspectRatios(items, itemAspectRatios, WaterfallMediaPreviewController.IsVideoExtension);

		if (items.Length <= MaxFullPathMapEntries) {
			pathToIndexMap.EnsureCapacity(items.Length);
			for (int i = 0; i < items.Length; i++) {
				string path = items[i].FullPath;
				if (!string.IsNullOrEmpty(path)) {
					pathToIndexMap[path] = i;
				}
			}
		}
	}

	private static double ResolveKnownAspectRatio(in FileEntry entry, bool allowThumbnailPixelFallback) {
		if (entry.Kind != FileEntryKind.File || entry.SizeBytes <= 0 || string.IsNullOrEmpty(entry.FullPath)) {
			return 1.0;
		}

		string ext = entry.Extension;
		bool isVideo = WaterfallMediaPreviewController.IsVideoExtension(ext);
		bool isSupportedThumb = ThumbnailCacheService.Instance.IsThumbnailSupportedExtension(ext);
		if (!isSupportedThumb && !isVideo) {
			return 1.0;
		}

		if (ThumbnailCacheService.Instance.TryLookupCachedDimensions(entry.FullPath, entry.SizeBytes, entry.ModifiedTime.Ticks, out int w, out int h)
			&& w > 0 && h > 0) {
			return (double)w / h;
		}

		if (allowThumbnailPixelFallback) {
			ThumbnailVisualSnapshot snap = ThumbnailCacheService.Instance.ResolveThumbnail(in entry, 256, autoQueue: false);
			if (snap.HasDimensions) {
				return (double)snap.NaturalWidth / snap.NaturalHeight;
			}
			if (snap.Thumbnail is { PixelWidth: > 0, PixelHeight: > 0 } bmp) {
				return (double)bmp.PixelWidth / bmp.PixelHeight;
			}
		}

		return isVideo ? 1.5 : 1.0;
	}

	private WaterfallLayoutParameters BuildLayoutParameters(double viewWidth) {
		double footerH = LabelMode == WaterfallLabelMode.AlwaysBottom
			? AlwaysBottomFooterHeight
			: 0.0;

		return new WaterfallLayoutParameters(
			ViewportWidth: Math.Max(120.0, viewWidth),
			OuterPadding: OuterPadding,
			Gap: TileGap,
			BaseSize: WaterfallViewLimits.ClampBaseSize(BaseSize),
			Orientation: Orientation,
			FooterHeight: footerH,
			GroupHeaderHeight: ExplorerGroupHeaderRenderer.GroupHeaderHeight
		);
	}

	private void EnsureLayoutBuilt(double viewWidth) {
		double safeW = Math.Max(120.0, viewWidth);
		if (!isLayoutDirty && Math.Abs(lastLayoutWidth - safeW) < 0.5) {
			return;
		}

		EnsureAspectRatioCacheReady();
		FileEntry[] items = Entries ?? [];
		WaterfallLayoutParameters p = BuildLayoutParameters(safeW);
		layoutSnapshot = WaterfallLayoutEngine.Build(items.Length, itemAspectRatios, GroupSections, in p);
		lastLayoutWidth = safeW;
		isLayoutDirty = false;
	}

	private void CaptureCurrentScrollAnchor() {
		if (VerticalOffset <= 1.0 || ItemCount == 0) {
			savedScrollAnchor = WaterfallScrollAnchor.AtTop;
			hasStructuralChangeSinceAnchor = false;
			return;
		}
		if (layoutSnapshot.Tiles.Length == ItemCount && lastLayoutWidth > 0.0) {
			savedScrollAnchor = layoutSnapshot.CaptureScrollAnchor(VerticalOffset, lastLayoutWidth);
			hasStructuralChangeSinceAnchor = false;
		}
	}

	private void RebuildLayoutPreservingAnchor(Size viewSize) {
		if (viewSize.Width <= 1.0 || viewSize.Height <= 1.0) {
			return;
		}

		if (VerticalOffset > 1.0
			&& !savedScrollAnchor.IsValid
			&& layoutSnapshot.Tiles.Length == ItemCount
			&& lastLayoutWidth > 0.0) {
			savedScrollAnchor = layoutSnapshot.CaptureScrollAnchor(VerticalOffset, lastLayoutWidth);
		}
		hasStructuralChangeSinceAnchor = true;
		savedScrollAnchor = savedScrollAnchor.InvalidateExactWidthMatch();
		preserveAnchorOnNextBuild = VerticalOffset > 1.0;
		isLayoutDirty = true;
		UpdateScrollMetricsCore(viewSize);
	}

	public (double Horizontal, double Vertical) GetScrollOffsets() => (0.0, VerticalOffset);

	public void SetScrollOffsets(double horizontal, double vertical) => SetVerticalOffset(vertical);

	public bool TryGetNameCellTextBounds(int itemIndex, out Rect textBounds) {
		textBounds = default;
		FileEntry[] items = Entries;
		if (items is null || (uint)itemIndex >= (uint)items.Length || RenderSize.Width <= 0.0) {
			return false;
		}

		EnsureLayoutBuilt(RenderSize.Width);
		if ((uint)itemIndex >= (uint)layoutSnapshot.Tiles.Length || !layoutSnapshot.Tiles[itemIndex].IsVisible) {
			return false;
		}

		ref readonly WaterfallTileLayout tile = ref layoutSnapshot.Tiles[itemIndex];
		Rect cardRect = new(tile.Bounds.X, tile.Bounds.Y - VerticalOffset, tile.Bounds.Width, tile.Bounds.Height);
		double footerH = LabelMode == WaterfallLabelMode.AlwaysBottom
			? AlwaysBottomFooterHeight
			: 26.0;
		double labelTop = cardRect.Bottom - footerH;
		textBounds = new Rect(cardRect.X + 4.0, labelTop, Math.Max(72.0, cardRect.Width - 8.0), Math.Max(24.0, footerH));
		return true;
	}

	public void ScrollRowIntoView(int itemIndex) {
		FileEntry[] items = Entries;
		if (items is null || (uint)itemIndex >= (uint)items.Length || viewport.Height <= 0.0) {
			return;
		}

		EnsureLayoutBuilt(Math.Max(120.0, viewport.Width));
		if ((uint)itemIndex < (uint)layoutSnapshot.Tiles.Length && !layoutSnapshot.Tiles[itemIndex].IsVisible && GroupSections is { Length: > 0 } secs) {
			for (int i = 0; i < secs.Length; i++) {
				if (itemIndex >= secs[i].StartIndex && itemIndex < secs[i].EndIndexExclusive && secs[i].IsCollapsed) {
					GroupToggleCollapseRequested?.Invoke(secs[i].Key);
					break;
				}
			}
			return;
		}

		if ((uint)itemIndex >= (uint)layoutSnapshot.Tiles.Length || !layoutSnapshot.Tiles[itemIndex].IsVisible) {
			return;
		}

		Rect docRect = layoutSnapshot.Tiles[itemIndex].Bounds;
		double topMargin = docRect.Top - OuterPadding;
		double bottomMargin = docRect.Bottom + OuterPadding;

		if ((docRect.Height + (OuterPadding * 2.0)) >= viewport.Height || topMargin < VerticalOffset) {
			SetVerticalOffset(Math.Max(0.0, topMargin));
		} else if (bottomMargin > VerticalOffset + viewport.Height) {
			SetVerticalOffset(bottomMargin - viewport.Height);
		}
	}

	protected override Size MeasureOverride(Size availableSize) {
		double w = double.IsInfinity(availableSize.Width) ? 640.0 : availableSize.Width;
		double h = double.IsInfinity(availableSize.Height) ? 480.0 : availableSize.Height;
		UpdateScrollMetricsCore(new Size(w, h));
		return new Size(w, h);
	}

	protected override Size ArrangeOverride(Size finalSize) {
		UpdateScrollMetricsCore(finalSize);
		return finalSize;
	}

	private void UpdateScrollMetrics() {
		if (RenderSize.Width > 0.0 && RenderSize.Height > 0.0) {
			UpdateScrollMetricsCore(RenderSize);
		}
	}

	private void UpdateScrollMetricsCore(Size viewSize) {
		if (!IsVisible && !isLayoutDirty && lastLayoutWidth < 0.0) {
			return;
		}

		// 大目录规避 ScrollViewer (VerticalScrollBarVisibility=Auto) 第一遍无滚动条宽度的探路废排，待纵向滚动条就位后单次精确排版
		if (ItemCount >= 4096
			&& ScrollOwner is { VerticalScrollBarVisibility: ScrollBarVisibility.Auto, ComputedVerticalScrollBarVisibility: Visibility.Collapsed }
			&& viewSize.Height > 0.0) {
			Size probeViewport = new(Math.Max(0.0, viewSize.Width), Math.Max(0.0, viewSize.Height));
			Size probeExtent = new(probeViewport.Width, Math.Max(probeViewport.Height + 2048.0, extent.Height));
			if (probeViewport != viewport || probeExtent != extent) {
				viewport = probeViewport;
				extent = probeExtent;
				ScrollOwner.InvalidateScrollInfo();
			}
			return;
		}

		double safeW = Math.Max(120.0, viewSize.Width);
		bool widthChanged = lastLayoutWidth > 0.0 && Math.Abs(safeW - lastLayoutWidth) >= 0.5;
		bool shouldRestoreAnchor = (widthChanged || preserveAnchorOnNextBuild) && ItemCount > 0;
		if (shouldRestoreAnchor
			&& !savedScrollAnchor.IsValid
			&& VerticalOffset > 1.0
			&& layoutSnapshot.Tiles.Length == ItemCount
			&& lastLayoutWidth > 0.0) {
			savedScrollAnchor = layoutSnapshot.CaptureScrollAnchor(VerticalOffset, lastLayoutWidth);
		}
		preserveAnchorOnNextBuild = false;

		EnsureLayoutBuilt(safeW);
		double totalH = ItemCount > 0 ? layoutSnapshot.TotalExtentHeight : viewSize.Height;

		Size nextViewport = new(Math.Max(0.0, viewSize.Width), Math.Max(0.0, viewSize.Height));
		Size nextExtent = new(nextViewport.Width, Math.Max(nextViewport.Height, totalH));

		bool changed = nextViewport != viewport || nextExtent != extent;
		viewport = nextViewport;
		extent = nextExtent;

		double maxV = Math.Max(0.0, extent.Height - viewport.Height);
		if (shouldRestoreAnchor && savedScrollAnchor.IsValid) {
			double anchoredOffset = layoutSnapshot.ResolveAnchoredVerticalOffset(
				in savedScrollAnchor,
				safeW,
				viewport.Height,
				allowExactWidthShortcut: !hasStructuralChangeSinceAnchor
			);
			if (Math.Abs(anchoredOffset - VerticalOffset) > 0.25) {
				VerticalOffset = anchoredOffset;
				changed = true;
			}
		} else if (VerticalOffset > maxV) {
			VerticalOffset = maxV;
			changed = true;
		}

		if (changed) {
			ScrollOwner?.InvalidateScrollInfo();
		}
	}

	protected override void OnRender(DrawingContext dc) {
		Size size = RenderSize;
		if (size.Width <= 1.0 || size.Height <= 1.0) {
			return;
		}

		WaterfallPaletteBrushes brushes = EnsurePaletteBrushes();
		double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

		dc.DrawRectangle(brushes.Surface, null, new Rect(0.0, 0.0, size.Width, size.Height));

		if (isDropViewportActive && dropTargetIndex < 0) {
			dc.DrawRectangle(null, brushes.DropTargetPen, new Rect(1.0, 1.0, Math.Max(0.0, size.Width - 2.0), Math.Max(0.0, size.Height - 2.0)));
		}

		FileEntry[] items = Entries;
		if (items is null || items.Length == 0) {
			DrawEmptyOrErrorOverlay(dc, brushes, size, pixelsPerDip);
			return;
		}

		EnsureLayoutBuilt(size.Width);
		FileSelectionModel? sel = SelectionModel;
		bool controlFocused = IsKeyboardFocusWithin;
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		bool useColorFilter = settings.EnableColorFilters && settings.ApplyColorFilterToFileList;
		bool isDarkTheme = ThemeManager.Instance.IsDark;
		DateTime nowLocal = DateTime.Now;
		double vTop = VerticalOffset;
		double vBottom = VerticalOffset + size.Height;

		// 1. 绘制可见分组标题头
		if (layoutSnapshot.HasGroups && GroupSections is { Length: > 0 } sections) {
			int startGroup = layoutSnapshot.FindFirstVisibleGroupIndex(vTop);
			for (int g = startGroup; g < layoutSnapshot.GroupMetrics.Length && g < sections.Length; g++) {
				ref readonly WaterfallGroupMetric m = ref layoutSnapshot.GroupMetrics[g];
				if (m.HeaderTop > vBottom) {
					break;
				}
				if (m.HeaderBottom >= vTop && m.HeaderTop <= vBottom) {
					Rect hdrRect = new(4.0, m.HeaderTop - vTop, Math.Max(32.0, size.Width - 8.0), ExplorerGroupHeaderRenderer.GroupHeaderHeight);
					bool grpHovered = g == hoverGroupIndex;
					ExplorerGroupHeaderRenderer.DrawGroupHeader(
						dc,
						hdrRect,
						in sections[g],
						grpHovered,
						cachedSemiBoldTypeface,
						cachedTypeface,
						brushes.RowHover,
						grpHovered ? brushes.Accent : brushes.TextPrimary,
						brushes.TextMuted,
						grpHovered ? brushes.TextPrimary : brushes.TextSecondary,
						brushes.SubtleBorderPen,
						pixelsPerDip
					);
				}
			}
		}

		// 2. O(visible) 绘制视口内所有可见瀑布流卡片
		layoutSnapshot.CollectVisibleTiles(vTop - 2.0, vBottom + 2.0, visibleTileBuffer, visibleTileDedup);
		int baseSizeClamped = WaterfallViewLimits.ClampBaseSize(BaseSize);
		int targetDecodeEdgePx = ThumbnailCacheService.QuantizeDecodeBucket((int)Math.Ceiling(Math.Max(baseSizeClamped * 1.4, 240.0) * Math.Max(1.0, pixelsPerDip)));
		bool isSearchCtx = string.IsNullOrEmpty(CurrentDirectoryPath);

		for (int t = 0; t < visibleTileBuffer.Count; t++) {
			int idx = visibleTileBuffer[t];
			if ((uint)idx >= (uint)items.Length || (uint)idx >= (uint)layoutSnapshot.Tiles.Length) {
				continue;
			}
			ref readonly WaterfallTileLayout tile = ref layoutSnapshot.Tiles[idx];
			Rect cardRect = new(tile.Bounds.X, tile.Bounds.Y - vTop, tile.Bounds.Width, tile.Bounds.Height);
			Rect imgRect = new(tile.ImageBounds.X, tile.ImageBounds.Y - vTop, tile.ImageBounds.Width, tile.ImageBounds.Height);

			DrawSingleWaterfallTile(
				dc,
				brushes,
				idx,
				in items[idx],
				cardRect,
				imgRect,
				sel,
				controlFocused,
				useColorFilter,
				isDarkTheme,
				nowLocal,
				settings,
				targetDecodeEdgePx,
				isSearchCtx,
				pixelsPerDip
			);
		}

		if (isMarqueeDragging) {
			Rect marqueeRect = GetCurrentMarqueeScreenRect();
			if (marqueeRect.Width > 0.5 && marqueeRect.Height > 0.5) {
				dc.DrawRectangle(brushes.MarqueeFill, brushes.MarqueeBorderPen, marqueeRect);
			}
		}
	}

	private void DrawSingleWaterfallTile(
		DrawingContext dc,
		WaterfallPaletteBrushes brushes,
		int index,
		in FileEntry entry,
		Rect cardRect,
		Rect imgRect,
		FileSelectionModel? sel,
		bool controlFocused,
		bool useColorFilter,
		bool isDarkTheme,
		DateTime nowLocal,
		AppSettingsModel settings,
		int targetDecodeEdgePx,
		bool isSearchCtx,
		double pixelsPerDip
	) {
		bool isSelected = sel is not null && sel.IsSelected(index);
		bool isFocused = sel is not null && sel.FocusedIndex == index;
		bool isHovered = index == hoverIndex;
		bool isDropTarget = index == dropTargetIndex;
		bool alwaysBottom = LabelMode == WaterfallLabelMode.AlwaysBottom;

		bool isPendingCut = ExplorerClipboardService.Instance.IsPendingCut(entry.FullPath);
		bool dimmed = entry.IsHidden || isPendingCut;
		if (dimmed) {
			dc.PushOpacity(isPendingCut ? 0.48 : 0.62);
		}

		// 卡片整体圆角裁剪与底色
		RectangleGeometry cardClip = new(cardRect, TileCornerRadius, TileCornerRadius);
		cardClip.Freeze();

		dc.PushClip(cardClip);
		dc.DrawRectangle(alwaysBottom ? brushes.CardFooterBg : brushes.PreviewWell, null, cardRect);

		// 判断媒体类型与动态帧
		string ext = entry.Extension;
		bool isVideo = entry.Kind == FileEntryKind.File && WaterfallMediaPreviewController.IsVideoExtension(ext);
		bool isGifExt = entry.Kind == FileEntryKind.File && string.Equals(ext, ".gif", StringComparison.OrdinalIgnoreCase);
		BitmapSource? liveFrame = null;
		double mediaProgress = 0.0;
		bool liveIsVideo = false;
		bool hasLiveMediaFrame = entry.Kind == FileEntryKind.File
			&& mediaController.TryGetActiveFrame(entry.FullPath, out liveFrame, out mediaProgress, out liveIsVideo)
			&& liveFrame is not null;

		ThumbnailVisualSnapshot thumbSnap = ThumbnailCacheService.Instance.ResolveThumbnail(
			in entry,
			targetDecodeEdgePx,
			autoQueue: true,
			isSearchContext: isSearchCtx
		);

		// 自愈兜底：若刚渲染到已解码的真实尺寸（含缓存命中或视频缩略图），立即校准纵横比并触发一次节流重排
		if ((uint)index < (uint)itemAspectRatios.Length) {
			double resolvedRatio = 0.0;
			if (thumbSnap.HasDimensions) {
				resolvedRatio = (double)thumbSnap.NaturalWidth / thumbSnap.NaturalHeight;
			} else if (thumbSnap.Thumbnail is { PixelWidth: > 0, PixelHeight: > 0 } decodedThumb) {
				resolvedRatio = (double)decodedThumb.PixelWidth / decodedThumb.PixelHeight;
			}
			if (resolvedRatio > 0.0 && Math.Abs(resolvedRatio - itemAspectRatios[index]) > 0.03) {
				itemAspectRatios[index] = resolvedRatio;
				hasStructuralChangeSinceAnchor = true;
				savedScrollAnchor = savedScrollAnchor.InvalidateExactWidthMatch();
				isLayoutDirty = true;
				if (!reflowDebounceTimer.IsEnabled) {
					reflowDebounceTimer.Start();
				}
			}
		}

		BitmapSource? visualBitmap = hasLiveMediaFrame ? liveFrame : thumbSnap.Thumbnail;
		bool hasVisualMedia = visualBitmap is { PixelWidth: > 0, PixelHeight: > 0 };

		if (hasVisualMedia && visualBitmap is not null) {
			// 在图像区域内以 UniformToFill 贴边绘制（由于卡片已按真实宽高比排布，几乎无裁切且完全无黑边）
			double bmpW = visualBitmap.PixelWidth;
			double bmpH = visualBitmap.PixelHeight;
			double scale = Math.Max(imgRect.Width / bmpW, imgRect.Height / bmpH);
			double drawW = Math.Max(1.0, bmpW * scale);
			double drawH = Math.Max(1.0, bmpH * scale);
			Rect imgDest = new(
				imgRect.X + ((imgRect.Width - drawW) * 0.5),
				imgRect.Y + ((imgRect.Height - drawH) * 0.5),
				drawW,
				drawH
			);

			if (alwaysBottom) {
				dc.PushClip(new RectangleGeometry(imgRect));
				dc.DrawImage(visualBitmap, imgDest);
				dc.Pop();
			} else {
				dc.DrawImage(visualBitmap, imgDest);
			}

			// 可选左下角小文件类型图标（避免与纯图悬浮名撞车，底部有遮罩时略微上移）
			bool showHoverOverlayBar = !alwaysBottom && ShouldShowHoverOverlayLabel(index, isHovered, isSelected, entry.Name);
			if (settings.ShowThumbnailTypeIconOverlay && imgRect.Width >= 60.0) {
				FileIconVisual overlayVis = FileIconService.Instance.ResolveVisual(in entry);
				double overlayBottom = showHoverOverlayBar ? (imgRect.Bottom - 28.0) : (imgRect.Bottom - 4.0);
				if (overlayBottom - 18.0 >= imgRect.Top + 4.0) {
					Rect overlayBg = new(imgRect.X + 4.0, overlayBottom - 18.0, 18.0, 18.0);
					dc.DrawRoundedRectangle(brushes.BadgeBackdrop, null, overlayBg, 3.0, 3.0);
					Rect overlayGlyph = new(overlayBg.X + 1.0, overlayBg.Y + 1.0, 16.0, 16.0);
					if (overlayVis.NativeIcon is not null) {
						dc.DrawImage(overlayVis.NativeIcon, overlayGlyph);
					} else {
						IconLibrary.Draw(dc, overlayVis.FallbackIcon, overlayVis.CustomFallbackBrush ?? brushes.GetIconTintBrush(overlayVis.TintKind), overlayGlyph);
					}
				}
			}

			// 顶左角视频 / GIF 标识微徽章
			if ((isVideo || isGifExt) && imgRect.Width >= 64.0 && imgRect.Height >= 48.0) {
				DrawMediaKindBadge(dc, brushes, imgRect, isVideo, isPlaying: hasLiveMediaFrame, ext, pixelsPerDip);
			}

			// 播放中视频底部 2px 进度细条
			if (hasLiveMediaFrame && liveIsVideo && mediaProgress > 0.001) {
				double barY = imgRect.Bottom - 2.0;
				dc.DrawRectangle(brushes.ProgressTrack, null, new Rect(imgRect.X, barY, imgRect.Width, 2.0));
				dc.DrawRectangle(brushes.Accent, null, new Rect(imgRect.X, barY, Math.Max(2.0, imgRect.Width * mediaProgress), 2.0));
			}

			// 分辨率角标（纯图悬浮名展开时自动避让，防止与文件名文字叠字）
			if (settings.ShowThumbnailDimensionBadge && thumbSnap.HasDimensions && imgRect.Width >= 76.0 && !showHoverOverlayBar) {
				DrawDimensionBadge(dc, brushes, imgRect, thumbSnap.DimensionsBadgeText, pixelsPerDip);
			}

			// 纯图悬浮名：悬停、选中或命中筛选/首字母定位时，底部浮出半透明渐变名条
			if (showHoverOverlayBar && index != EditingRowIndex) {
				DrawHoverOverlayFilename(dc, brushes, imgRect, index, in entry, isSelected, pixelsPerDip);
			}
		} else {
			// 非图片项（文件夹、文档、压缩包、可执行程序等）：紧凑 1:1 图标卡片，默认可见清晰图标与名称
			dc.DrawRectangle(isHovered ? brushes.RowHover : brushes.PreviewWell, null, imgRect);
			FileIconVisual iconVis = FileIconService.Instance.ResolveVisual(in entry);

			double reservedBottomForInlineName = alwaysBottom ? 0.0 : 28.0;
			double iconAreaH = Math.Max(24.0, imgRect.Height - reservedBottomForInlineName);
			double minEdge = Math.Min(imgRect.Width, iconAreaH);
			int evenGlyphSize = ((int)Math.Round(Math.Clamp(minEdge * 0.42, 20.0, 56.0))) & ~1;
			evenGlyphSize = Math.Max(16, evenGlyphSize);
			Rect iconRect = new(
				imgRect.X + ((imgRect.Width - evenGlyphSize) * 0.5),
				imgRect.Y + ((iconAreaH - evenGlyphSize) * 0.5),
				evenGlyphSize,
				evenGlyphSize
			);
			if (iconVis.NativeIcon is not null) {
				dc.DrawImage(iconVis.NativeIcon, iconRect);
			} else {
				IconLibrary.Draw(dc, iconVis.FallbackIcon, iconVis.CustomFallbackBrush ?? brushes.GetIconTintBrush(iconVis.TintKind), iconRect);
			}

			// 在纯图悬浮模式下，非图片卡片内部底栏常驻清晰单行名（文件夹/文档无需悬停即可识别）
			if (!alwaysBottom && index != EditingRowIndex) {
				Rect inlineLabelRect = new(imgRect.X, imgRect.Bottom - 26.0, imgRect.Width, 26.0);
				DrawCardFooterLabel(
					dc,
					brushes,
					inlineLabelRect,
					index,
					in entry,
					isSelected,
					useColorFilter,
					isDarkTheme,
					nowLocal,
					settings,
					pixelsPerDip
				);
			}
		}

		// Git 状态右上角徽章（未选中时显示，选中态让位给勾选圆标防遮挡）
		GitRepositorySnapshot? gitSnap = GitSnapshot;
		if (!isSelected && gitSnap is not null && gitSnap.IsRepository && gitSnap.TryGetBadge(entry.FullPath, out GitEntryBadgeKind gitBadge)) {
			DrawGitBadge(dc, brushes, imgRect, gitBadge, pixelsPerDip);
		}

		// 底部常驻单行名模式
		if (alwaysBottom && index != EditingRowIndex) {
			Rect footerRect = new(cardRect.X, imgRect.Bottom, cardRect.Width, Math.Max(0.0, cardRect.Bottom - imgRect.Bottom));
			DrawCardFooterLabel(
				dc,
				brushes,
				footerRect,
				index,
				in entry,
				isSelected,
				useColorFilter,
				isDarkTheme,
				nowLocal,
				settings,
				pixelsPerDip
			);
		}

		// 选中态半透明微色罩 + 右上角勾选圆标
		if (isSelected) {
			dc.DrawRectangle(controlFocused ? brushes.SelectedTintOverlay : brushes.SelectedInactiveTintOverlay, null, cardRect);
			if (cardRect.Width >= 44.0 && cardRect.Height >= 44.0) {
				const double checkDiameter = 18.0;
				Rect checkCircle = new(cardRect.Right - checkDiameter - 6.0, cardRect.Top + 6.0, checkDiameter, checkDiameter);
				dc.DrawRoundedRectangle(controlFocused ? brushes.Accent : brushes.MutedSelectionBadge, null, checkCircle, checkDiameter * 0.5, checkDiameter * 0.5);
				Rect glyphRect = new(checkCircle.X + 3.0, checkCircle.Y + 3.0, 12.0, 12.0);
				IconLibrary.Draw(dc, IconNameEnum.Checkmark_Regular, Brushes.White, glyphRect);
			}
		} else if (isDropTarget) {
			dc.DrawRectangle(brushes.DropTargetFill, null, cardRect);
		}

		dc.Pop(); // end cardClip

		// 卡片外框描边（清晰呈现选中 / 拖放 / 悬停 / 焦点层次）
		Rect borderRect = new(cardRect.X + 0.5, cardRect.Y + 0.5, Math.Max(0.0, cardRect.Width - 1.0), Math.Max(0.0, cardRect.Height - 1.0));
		if (isDropTarget) {
			dc.DrawRoundedRectangle(null, brushes.DropTargetPen, borderRect, TileCornerRadius, TileCornerRadius);
		} else if (isSelected) {
			Pen selPen = controlFocused ? brushes.SelectedBorderPen : brushes.FocusOutlinePen;
			dc.DrawRoundedRectangle(null, selPen, new Rect(cardRect.X + 1.0, cardRect.Y + 1.0, Math.Max(0.0, cardRect.Width - 2.0), Math.Max(0.0, cardRect.Height - 2.0)), TileCornerRadius, TileCornerRadius);
		} else if (isHovered) {
			dc.DrawRoundedRectangle(null, brushes.HoverBorderPen, borderRect, TileCornerRadius, TileCornerRadius);
		} else if (isFocused && controlFocused) {
			dc.DrawRoundedRectangle(null, brushes.FocusOutlinePen, borderRect, TileCornerRadius, TileCornerRadius);
		} else {
			dc.DrawRoundedRectangle(null, brushes.TileBorderPen, borderRect, TileCornerRadius, TileCornerRadius);
		}

		if (dimmed) {
			dc.Pop();
		}
	}

	private bool ShouldShowHoverOverlayLabel(int index, bool isHovered, bool isSelected, string fileName) {
		if (isHovered || isSelected) {
			return true;
		}
		if (typeAhead.IsActive && typeAhead.HasMatch && typeAhead.MatchedIndex == index) {
			return true;
		}
		if (!highlightMatcher.IsEmpty) {
			highlightMatcher.CollectHighlightSpans(fileName.AsSpan(), highlightSpanBuffer);
			return highlightSpanBuffer.Count > 0;
		}
		return false;
	}

	private void DrawMediaKindBadge(
		DrawingContext dc,
		WaterfallPaletteBrushes brushes,
		Rect imgRect,
		bool isVideo,
		bool isPlaying,
		string extension,
		double pixelsPerDip
	) {
		string badgeLabel = isVideo
			? (extension.Length > 1 ? extension[1..].ToUpperInvariant() : "VID")
			: "GIF";

		FormattedText ft = new(
			badgeLabel,
			CultureInfo.InvariantCulture,
			FlowDirection.LeftToRight,
			cachedSemiBoldTypeface,
			10.0,
			brushes.BadgeForeground,
			pixelsPerDip
		);

		double iconSpace = isVideo ? 12.0 : 0.0;
		double pillW = ft.WidthIncludingTrailingWhitespace + iconSpace + 10.0;
		double pillH = Math.Max(16.0, ft.Height + 3.0);
		Rect pillRect = new(imgRect.X + 6.0, imgRect.Y + 6.0, pillW, pillH);

		dc.DrawRoundedRectangle(isPlaying ? brushes.PlayingBadgeBackdrop : brushes.BadgeBackdrop, null, pillRect, 3.0, 3.0);
		double textX = pillRect.X + 5.0;
		if (isVideo) {
			Rect playGlyph = new(pillRect.X + 4.0, pillRect.Y + ((pillH - 10.0) * 0.5), 10.0, 10.0);
			IconLibrary.Draw(dc, IconNameEnum.Play_Filled, brushes.BadgeForeground, playGlyph);
			textX += 11.0;
		}
		dc.DrawText(ft, new Point(textX, pillRect.Y + ((pillH - ft.Height) * 0.5)));
	}

	private void DrawDimensionBadge(
		DrawingContext dc,
		WaterfallPaletteBrushes brushes,
		Rect imgRect,
		string dimText,
		double pixelsPerDip
	) {
		FormattedText dimFt = new(
			dimText,
			CultureInfo.InvariantCulture,
			FlowDirection.LeftToRight,
			cachedSemiBoldTypeface,
			10.0,
			brushes.BadgeForeground,
			pixelsPerDip
		) {
			MaxTextWidth = Math.Max(32.0, imgRect.Width - 16.0),
			MaxLineCount = 1,
			Trimming = TextTrimming.CharacterEllipsis,
		};

		double pillW = dimFt.WidthIncludingTrailingWhitespace + 8.0;
		double pillH = dimFt.Height + 2.0;
		Rect pillRect = new(
			imgRect.Right - pillW - 5.0,
			imgRect.Bottom - pillH - 5.0,
			pillW,
			pillH
		);
		dc.DrawRoundedRectangle(brushes.BadgeBackdrop, null, pillRect, 3.0, 3.0);
		dc.DrawText(dimFt, new Point(pillRect.X + 4.0, pillRect.Y + 1.0));
	}

	private void DrawGitBadge(
		DrawingContext dc,
		WaterfallPaletteBrushes brushes,
		Rect imgRect,
		GitEntryBadgeKind gitBadge,
		double pixelsPerDip
	) {
		(string gitSym, Brush gitBrush) = gitBadge switch {
			GitEntryBadgeKind.Modified => ("M", brushes.GitModified),
			GitEntryBadgeKind.Added => ("+", brushes.GitAdded),
			GitEntryBadgeKind.Deleted => ("D", brushes.GitDeleted),
			GitEntryBadgeKind.Conflicted => ("!", brushes.GitDeleted),
			_ => ("?", brushes.GitUntracked),
		};

		FormattedText gitFt = new(
			gitSym,
			CultureInfo.InvariantCulture,
			FlowDirection.LeftToRight,
			CachedMonoTypeface,
			12.0,
			gitBrush,
			pixelsPerDip
		);
		double gx = imgRect.Right - gitFt.WidthIncludingTrailingWhitespace - 9.0;
		double gy = imgRect.Top + 5.0;
		Rect gitBg = new(gx - 4.0, gy, gitFt.WidthIncludingTrailingWhitespace + 8.0, gitFt.Height);
		dc.DrawRoundedRectangle(brushes.GitBadgeBackdrop, null, gitBg, 3.0, 3.0);
		dc.DrawText(gitFt, new Point(gx, gy));
	}

	private void DrawHoverOverlayFilename(
		DrawingContext dc,
		WaterfallPaletteBrushes brushes,
		Rect imgRect,
		int index,
		in FileEntry entry,
		bool isSelected,
		double pixelsPerDip
	) {
		double scrimH = Math.Min(imgRect.Height * 0.55, 36.0);
		Rect scrimRect = new(imgRect.X, imgRect.Bottom - scrimH, imgRect.Width, scrimH);
		dc.DrawRectangle(brushes.HoverLabelScrim, null, scrimRect);

		double maxW = Math.Max(16.0, imgRect.Width - 14.0);
		FormattedText nameFt = new(
			entry.Name,
			CultureInfo.CurrentUICulture,
			FlowDirection.LeftToRight,
			cachedTypeface,
			12.0,
			brushes.BadgeForeground,
			pixelsPerDip
		) {
			MaxTextWidth = maxW,
			MaxLineCount = 1,
			Trimming = TextTrimming.CharacterEllipsis,
		};

		Point origin = new(imgRect.X + 7.0, imgRect.Bottom - nameFt.Height - 5.0);
		DrawTextWithActiveHighlights(dc, brushes, nameFt, origin, index, entry.Name, isSelected);
	}

	private void DrawCardFooterLabel(
		DrawingContext dc,
		WaterfallPaletteBrushes brushes,
		Rect footerRect,
		int index,
		in FileEntry entry,
		bool isSelected,
		bool useColorFilter,
		bool isDarkTheme,
		DateTime nowLocal,
		AppSettingsModel settings,
		double pixelsPerDip
	) {
		if (footerRect.Width <= 12.0 || footerRect.Height <= 8.0) {
			return;
		}

		ResolvedColorFilterStyle colorStyle = useColorFilter
			? FileNameColorFilterService.Instance.ResolveEntryStyle(in entry, settings, isDarkTheme, nowLocal)
			: ResolvedColorFilterStyle.None;

		Brush nameBrush = colorStyle.ForegroundBrush
			?? (entry.IsOverlongPath ? brushes.DangerText : brushes.TextPrimary);
		Typeface nameTypeface = (colorStyle.IsBold || (!colorStyle.IsMatched && entry.IsOverlongPath))
			? cachedSemiBoldTypeface
			: cachedTypeface;

		double maxW = Math.Max(16.0, footerRect.Width - 12.0);
		FormattedText nameFt = new(
			entry.Name,
			CultureInfo.CurrentUICulture,
			FlowDirection.LeftToRight,
			nameTypeface,
			12.0,
			nameBrush,
			pixelsPerDip
		) {
			MaxTextWidth = maxW,
			MaxLineCount = 1,
			TextAlignment = TextAlignment.Center,
			Trimming = TextTrimming.CharacterEllipsis,
		};

		double textY = footerRect.Y + ((footerRect.Height - nameFt.Height) * 0.5);
		Point origin = new(footerRect.X + 6.0, textY);
		DrawTextWithActiveHighlights(dc, brushes, nameFt, origin, index, entry.Name, isSelected);
	}

	private void DrawTextWithActiveHighlights(
		DrawingContext dc,
		WaterfallPaletteBrushes brushes,
		FormattedText ft,
		Point origin,
		int index,
		string name,
		bool isSelected
	) {
		if (typeAhead.IsActive && typeAhead.HasMatch && typeAhead.MatchedIndex == index) {
			TextHighlightRenderer.DrawFormattedTextWithHighlight(
				dc,
				ft,
				origin,
				name.Length,
				typeAhead.MatchedSpan,
				brushes.HighlightStrongBg,
				brushes.HighlightStrongText
			);
		} else if (!highlightMatcher.IsEmpty) {
			highlightMatcher.CollectHighlightSpans(name.AsSpan(), highlightSpanBuffer);
			if (highlightSpanBuffer.Count > 0) {
				TextHighlightRenderer.DrawFormattedTextWithHighlights(
					dc,
					ft,
					origin,
					name.Length,
					highlightSpanBuffer,
					isSelected ? brushes.HighlightStrongBg : brushes.HighlightSoftBg,
					isSelected ? brushes.HighlightStrongText : brushes.HighlightSoftText
				);
			} else {
				dc.DrawText(ft, origin);
			}
		} else {
			dc.DrawText(ft, origin);
		}
	}

	private void DrawEmptyOrErrorOverlay(DrawingContext dc, WaterfallPaletteBrushes brushes, Size size, double pixelsPerDip) {
		if (string.IsNullOrEmpty(EmptyMessage)) {
			return;
		}
		Brush fg = IsErrorState ? brushes.DangerText : brushes.TextMuted;
		FormattedText ft = new(
			EmptyMessage,
			CultureInfo.CurrentUICulture,
			FlowDirection.LeftToRight,
			cachedTypeface,
			14.0,
			fg,
			pixelsPerDip
		) {
			MaxTextWidth = Math.Max(80.0, size.Width - 48.0),
			TextAlignment = TextAlignment.Center,
		};
		double x = (size.Width - ft.WidthIncludingTrailingWhitespace) * 0.5;
		double y = Math.Max(24.0, (size.Height - ft.Height) * 0.38);
		dc.DrawText(ft, new Point(Math.Max(16.0, x), y));
	}

	private void SyncVisibleMediaTargets() {
		if (!IsVisible || !IsLoaded) {
			mediaController.StopAll();
			return;
		}

		AppSettingsModel settings = AppSettingsService.Instance.Model;
		WaterfallMediaPlaybackMode gifMode = settings.WaterfallGifPlaybackMode;
		WaterfallMediaPlaybackMode videoMode = settings.WaterfallVideoPlaybackMode;
		if (gifMode == WaterfallMediaPlaybackMode.Off && videoMode == WaterfallMediaPlaybackMode.Off) {
			mediaController.StopAll();
			return;
		}

		FileEntry[] items = Entries;
		if (items is null || items.Length == 0 || RenderSize.Width <= 1.0 || RenderSize.Height <= 1.0) {
			mediaController.StopAll();
			return;
		}

		EnsureLayoutBuilt(RenderSize.Width);
		double vTop = VerticalOffset;
		double vBottom = VerticalOffset + RenderSize.Height;
		double vCenter = vTop + (RenderSize.Height * 0.5);

		layoutSnapshot.CollectVisibleTiles(vTop, vBottom, visibleTileBuffer, visibleTileDedup);
		visibleMediaCandidates.Clear();
		for (int i = 0; i < visibleTileBuffer.Count; i++) {
			int idx = visibleTileBuffer[i];
			if ((uint)idx >= (uint)items.Length || (uint)idx >= (uint)layoutSnapshot.Tiles.Length) {
				continue;
			}
			ref readonly FileEntry entry = ref items[idx];
			if (entry.Kind != FileEntryKind.File || entry.SizeBytes <= 0) {
				continue;
			}
			if (!WaterfallMediaPreviewController.IsPlayableMediaExtension(entry.Extension)) {
				continue;
			}
			if (ExplorerLocation.TryParseArchiveVirtualPath(entry.FullPath, out _, out _)) {
				continue;
			}
			ref readonly WaterfallTileLayout tile = ref layoutSnapshot.Tiles[idx];
			double dist = Math.Abs(tile.CenterY - vCenter);
			visibleMediaCandidates.Add(new WaterfallMediaCandidate(
				ItemIndex: idx,
				FullPath: entry.FullPath,
				Extension: entry.Extension,
				SizeBytes: entry.SizeBytes,
				DistanceToViewportCenter: dist,
				IsHovered: idx == hoverIndex
			));
		}

		mediaController.SyncActiveTargets(visibleMediaCandidates, hoverIndex, gifMode, videoMode);
	}

	public int HitTestCardIndex(Point screenPos) {
		HitTestBodyPoint(screenPos, out int cardIdx, out _);
		return cardIdx;
	}

	private void HitTestBodyPoint(Point screenPos, out int hitCardIndex, out int hitGroupIndex) {
		hitCardIndex = -1;
		hitGroupIndex = -1;
		FileEntry[] items = Entries;
		if (items is null || items.Length == 0 || screenPos.X < 0.0 || screenPos.Y < 0.0 || screenPos.X > RenderSize.Width || screenPos.Y > RenderSize.Height) {
			return;
		}

		EnsureLayoutBuilt(RenderSize.Width);
		Point docPt = new(screenPos.X, screenPos.Y + VerticalOffset);
		if (layoutSnapshot.HasGroups) {
			int g = layoutSnapshot.HitTestGroupHeader(docPt.Y);
			if (g >= 0) {
				hitGroupIndex = g;
				return;
			}
		}

		hitCardIndex = layoutSnapshot.HitTestTile(docPt);
	}

	#region Mouse, Pinch Scaling, 2D Marquee & OLE Drag-Drop

	protected override void OnPreviewMouseWheel(MouseWheelEventArgs e) {
		base.OnPreviewMouseWheel(e);
		if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && e.Delta != 0) {
			int step = e.Delta > 0
				? Math.Max(6, (int)Math.Round(e.Delta / 8.0))
				: Math.Min(-6, (int)Math.Round(e.Delta / 8.0));
			BaseSizeZoomDeltaRequested?.Invoke(step);
			e.Handled = true;
		}
	}

	protected override void OnPreviewTouchDown(TouchEventArgs e) {
		base.OnPreviewTouchDown(e);
		touchRecognizer.HandlePreviewTouchDown(e);
	}

	protected override void OnPreviewTouchMove(TouchEventArgs e) {
		base.OnPreviewTouchMove(e);
		touchRecognizer.HandlePreviewTouchMove(e);
	}

	protected override void OnPreviewTouchUp(TouchEventArgs e) {
		base.OnPreviewTouchUp(e);
		touchRecognizer.HandlePreviewTouchUp(e);
	}

	private void HandleTouchTap(Point pos, bool isDoubleTap) {
		typeAhead.Clear();
		_ = Focus();
		FileSelectionModel? sel = SelectionModel;
		FileEntry[] items = Entries;
		if (sel is null || items is null) {
			return;
		}
		HitTestBodyPoint(pos, out int hitIdx, out int hitGroup);
		if (hitGroup >= 0 && (uint)hitGroup < (uint)GroupSections.Length) {
			ref readonly FileEntryGroupSection groupSec = ref GroupSections[hitGroup];
			if (ExplorerGroupHeaderRenderer.IsChevronHit(pos.X - 4.0, groupSec.Depth) || isDoubleTap) {
				GroupToggleCollapseRequested?.Invoke(groupSec.Key);
			} else {
				sel.SelectContiguousGroup(groupSec.StartIndex, groupSec.Count, appendOrToggle: false);
			}
			return;
		}
		if (hitIdx < 0) {
			sel.ClearSelection(keepFocus: true);
			return;
		}
		sel.SelectSingle(hitIdx);
		if (isDoubleTap) {
			ItemActivated?.Invoke(items[hitIdx]);
		}
	}

	protected override void OnManipulationStarting(ManipulationStartingEventArgs e) {
		e.ManipulationContainer = this;
		e.Mode = ManipulationModes.TranslateY | ManipulationModes.Scale;
		pinchBaseSizeAccumulator = BaseSize;
		pendingDeferredSingleSelectIndex = -1;
		isFileDragCandidate = false;
		e.Handled = true;
	}

	protected override void OnManipulationDelta(ManipulationDeltaEventArgs e) {
		double scaleFactor = (e.DeltaManipulation.Scale.X + e.DeltaManipulation.Scale.Y) * 0.5;
		double dy = e.DeltaManipulation.Translation.Y;
		if (Math.Abs(scaleFactor - 1.0) > 0.01 || Math.Abs(dy) > 1.0) {
			touchRecognizer.NotifyManipulationMovement();
		}
		if (Math.Abs(scaleFactor - 1.0) > 0.004) {
			pinchBaseSizeAccumulator = Math.Clamp(pinchBaseSizeAccumulator * scaleFactor, WaterfallViewLimits.MinBaseSize, WaterfallViewLimits.MaxBaseSize);
			int targetSize = (int)Math.Round(pinchBaseSizeAccumulator);
			int delta = targetSize - BaseSize;
			if (Math.Abs(delta) >= 2) {
				BaseSizeZoomDeltaRequested?.Invoke(delta);
			}
		}

		if (Math.Abs(dy) > 0.01) {
			SetVerticalOffset(VerticalOffset - dy);
		}
		e.Handled = true;
	}

	protected override void OnManipulationInertiaStarting(ManipulationInertiaStartingEventArgs e) {
		e.TranslationBehavior.DesiredDeceleration = 10.0 * 96.0 / (1000.0 * 1000.0);
		e.Handled = true;
	}

	protected override void OnMouseMove(MouseEventArgs e) {
		base.OnMouseMove(e);
		Point pos = e.GetPosition(this);

		if (isFileDragCandidate) {
			if (e.LeftButton != MouseButtonState.Pressed) {
				isFileDragCandidate = false;
			} else if (Math.Abs(pos.X - fileDragStartPoint.X) >= ExplorerDropHelper.TouchSafeDragThresholdDip
				|| Math.Abs(pos.Y - fileDragStartPoint.Y) >= ExplorerDropHelper.TouchSafeDragThresholdDip) {
				isFileDragCandidate = false;
				pendingDeferredSingleSelectIndex = -1;
				TryStartNativeOleDragOut();
				return;
			}
		}

		if (isMarqueeCandidate || isMarqueeDragging) {
			if (e.LeftButton != MouseButtonState.Pressed) {
				FinishMarqueeDrag();
				return;
			}

			if (!isMarqueeDragging) {
				Vector diff = pos - marqueeMouseDownScreen;
				if (Math.Abs(diff.X) >= MarqueeStartThreshold || Math.Abs(diff.Y) >= MarqueeStartThreshold) {
					isMarqueeDragging = true;
					pendingDeferredSingleSelectIndex = -1;
					SelectionModel?.SetMarqueeSelecting(true);
					UpdateMediaPauseState();
				}
			}

			if (isMarqueeDragging) {
				marqueeCurrentScreen = pos;
				Update2DMarqueeSelection(pos);
				UpdateAutoScrollTimer(pos);
				InvalidateVisual();
			}
			return;
		}

		HitTestBodyPoint(pos, out int hit, out int hitGroup);
		if (hit != hoverIndex || hitGroup != hoverGroupIndex) {
			hoverIndex = hit;
			hoverGroupIndex = hitGroup;
			UpdateHoverTooltip(hit, hitGroup, pos);
			SyncVisibleMediaTargets();
			InvalidateVisual();
		} else if (hit >= 0 || hitGroup >= 0) {
			toolTipController.OnPointerMovedInCurrentItem(pos);
		}
	}

	private void UpdateHoverTooltip(int idx, int grpIdx, Point pointerPos) {
		if (grpIdx >= 0 && GroupSections is { Length: > 0 } && (uint)grpIdx < (uint)GroupSections.Length) {
			ref readonly FileEntryGroupSection groupSec = ref GroupSections[grpIdx];
			string groupTip = ExplorerGroupHeaderRenderer.BuildGroupHeaderTooltipText(in groupSec, Entries);
			toolTipController.UpdateHover(("group", groupSec.Key), groupTip, pointerPos);
			return;
		}

		FileEntry[] items = Entries;
		if (items is null || (uint)idx >= (uint)items.Length) {
			toolTipController.Hide();
			return;
		}

		ref readonly FileEntry entry = ref items[idx];
		string tipText;
		if (entry.Kind == FileEntryKind.File && entry.SizeBytes >= 0) {
			ThumbnailVisualSnapshot snap = ThumbnailCacheService.Instance.ResolveThumbnail(in entry, 256, autoQueue: false);
			string dimLine = snap.HasDimensions ? $"\n分辨率: {snap.NaturalWidth} × {snap.NaturalHeight}" : string.Empty;
			tipText = $"{entry.Name}{dimLine}\n大小: {FileFormatHelper.FormatSize(entry.SizeBytes)}";
		} else {
			tipText = entry.Name;
		}
		toolTipController.UpdateHover((idx, entry.FullPath), tipText, pointerPos);
	}

	protected override void OnMouseLeave(MouseEventArgs e) {
		base.OnMouseLeave(e);
		toolTipController.Hide();
		if (!isMarqueeDragging && (hoverIndex != -1 || hoverGroupIndex != -1)) {
			hoverIndex = -1;
			hoverGroupIndex = -1;
			SyncVisibleMediaTargets();
			InvalidateVisual();
		}
	}

	protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) {
		base.OnMouseLeftButtonDown(e);
		if (TouchTapHoldStateMachine.IsTouchPromotedMouseEvent(e)) {
			return;
		}
		typeAhead.Clear();
		_ = Focus();
		Point pos = e.GetPosition(this);
		pendingDeferredSingleSelectIndex = -1;

		FileSelectionModel? sel = SelectionModel;
		FileEntry[] items = Entries;
		if (sel is null || items is null) {
			return;
		}

		ModifierKeys mods = Keyboard.Modifiers;
		bool ctrl = (mods & ModifierKeys.Control) != 0;
		bool shift = (mods & ModifierKeys.Shift) != 0;
		bool alt = (mods & ModifierKeys.Alt) != 0;

		HitTestBodyPoint(pos, out int hitIdx, out int hitGroup);
		if (hitIdx != hoverIndex || hitGroup != hoverGroupIndex) {
			hoverIndex = hitIdx;
			hoverGroupIndex = hitGroup;
			SyncVisibleMediaTargets();
			InvalidateVisual();
		}
		if (!alt && hitGroup >= 0 && (uint)hitGroup < (uint)GroupSections.Length) {
			ref readonly FileEntryGroupSection groupSec = ref GroupSections[hitGroup];
			if (ExplorerGroupHeaderRenderer.IsChevronHit(pos.X - 4.0, groupSec.Depth) || e.ClickCount >= 2) {
				GroupToggleCollapseRequested?.Invoke(groupSec.Key);
			} else {
				sel.SelectContiguousGroup(groupSec.StartIndex, groupSec.Count, appendOrToggle: ctrl);
			}
			e.Handled = true;
			return;
		}
		if (alt || hitIdx < 0) {
			if (!ctrl && !shift) {
				sel.ClearSelection(keepFocus: true);
			}
			if (e.StylusDevice is null) {
				BeginMarqueeCandidate(pos, invertBaseline: ctrl);
				e.Handled = true;
			}
			return;
		}

		if ((uint)hitIdx < (uint)layoutSnapshot.Tiles.Length) {
			preferredNavAnchorX = layoutSnapshot.Tiles[hitIdx].CenterX;
		}

		if (e.ClickCount == 2 && !ctrl && !shift) {
			sel.SelectSingle(hitIdx);
			ItemActivated?.Invoke(items[hitIdx]);
			e.Handled = true;
			return;
		}

		if (shift) {
			sel.SelectRangeTo(hitIdx, keepExisting: ctrl);
		} else if (ctrl) {
			sel.ToggleAt(hitIdx);
		} else {
			if (sel.IsSelected(hitIdx) && sel.SelectedCount > 1) {
				pendingDeferredSingleSelectIndex = hitIdx;
				sel.MoveFocusOnly(hitIdx);
			} else {
				sel.SelectSingle(hitIdx);
			}
		}

		if (e.StylusDevice is null && !string.IsNullOrEmpty(CurrentDirectoryPath) && sel.IsSelected(hitIdx)) {
			isFileDragCandidate = true;
			fileDragStartPoint = pos;
		}

		e.Handled = e.StylusDevice is null;
	}

	protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) {
		base.OnMouseLeftButtonUp(e);
		isFileDragCandidate = false;

		if (isMarqueeCandidate || isMarqueeDragging) {
			FinishMarqueeDrag();
			e.Handled = true;
			return;
		}

		if (pendingDeferredSingleSelectIndex >= 0) {
			SelectionModel?.SelectSingle(pendingDeferredSingleSelectIndex);
			pendingDeferredSingleSelectIndex = -1;
			e.Handled = true;
		}
	}

	protected override void OnLostMouseCapture(MouseEventArgs e) {
		base.OnLostMouseCapture(e);
		isFileDragCandidate = false;
		if (isMarqueeCandidate || isMarqueeDragging) {
			FinishMarqueeDrag();
		}
	}

	private bool shiftHeldOnRightButtonDown;

	protected override void OnMouseRightButtonDown(MouseButtonEventArgs e) {
		base.OnMouseRightButtonDown(e);
		shiftHeldOnRightButtonDown = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
	}

	protected override void OnMouseRightButtonUp(MouseButtonEventArgs e) {
		base.OnMouseRightButtonUp(e);
		if (TouchTapHoldStateMachine.IsTouchPromotedMouseEvent(e)) {
			return;
		}
		bool shiftHeld = shiftHeldOnRightButtonDown || (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
		shiftHeldOnRightButtonDown = false;
		OpenContextMenuAt(e.GetPosition(this), shiftHeld);
		e.Handled = true;
	}

	private void OpenContextMenuAt(Point pos, bool preferNativeShellMenu) {
		_ = Focus();
		HitTestBodyPoint(pos, out int hitIdx, out int hitGroup);
		if (hitGroup >= 0 && (uint)hitGroup < (uint)GroupSections.Length) {
			if (GroupHeaderContextMenuRequested is not null) {
				GroupHeaderContextMenuRequested.Invoke(new GroupHeaderContextMenuRequest(
					PlacementTarget: this,
					Section: GroupSections[hitGroup],
					SelectionModel: SelectionModel,
					Entries: Entries,
					ScreenPixelPoint: SafePointToScreenPixels(pos),
					PreferNativeShellMenu: preferNativeShellMenu
				));
			} else {
				ExplorerGroupHeaderRenderer.OpenGroupHeaderContextMenu(
					this,
					in GroupSections[hitGroup],
					SelectionModel,
					key => GroupToggleCollapseRequested?.Invoke(key),
					collapseAll => AllGroupsCollapseStateRequested?.Invoke(collapseAll)
				);
			}
			return;
		}
		bool isBlank = hitIdx < 0;

		FileSelectionModel? sel = SelectionModel;
		if (!isBlank) {
			if (sel is not null) {
				if (!sel.IsSelected(hitIdx)) {
					sel.SelectSingle(hitIdx);
				} else {
					sel.MoveFocusOnly(hitIdx);
				}
			}
		} else {
			sel?.ClearSelection(keepFocus: true);
		}

		ContextMenuRequested?.Invoke(new DetailsContextMenuRequest(
			IsBlankArea: isBlank,
			LocalPoint: pos,
			ScreenPixelPoint: SafePointToScreenPixels(pos),
			PreferNativeShellMenu: preferNativeShellMenu
		));
	}

	protected override void OnMouseUp(MouseButtonEventArgs e) {
		base.OnMouseUp(e);
		if (e.ChangedButton == MouseButton.Middle) {
			Point pos = e.GetPosition(this);
			HitTestBodyPoint(pos, out int hitIdx, out int hitGroup);
			if (hitGroup >= 0 && (uint)hitGroup < (uint)GroupSections.Length) {
				string? dirPath = ExplorerGroupHeaderRenderer.ResolveGroupDirectoryPath(in GroupSections[hitGroup], Entries);
				if (ExplorerGroupHeaderRenderer.TryResolveNavigableGroupLocation(dirPath, out ExplorerLocation groupLoc, out _, out _)) {
					OpenInNewTabRequested?.Invoke(groupLoc);
					e.Handled = true;
				}
				return;
			}
			FileEntry[] items = Entries;
			if (items is not null && (uint)hitIdx < (uint)items.Length && items[hitIdx].IsDirectoryLike) {
				OpenInNewTabRequested?.Invoke(items[hitIdx].ToLocation());
				e.Handled = true;
			}
		}
	}

	private Point SafePointToScreenPixels(Point localPoint) {
		try {
			return PointToScreen(localPoint);
		} catch {
			return localPoint;
		}
	}

	private void BeginMarqueeCandidate(Point screenPos, bool invertBaseline) {
		FileSelectionModel? sel = SelectionModel;
		if (sel is null) {
			return;
		}
		isMarqueeCandidate = true;
		isMarqueeDragging = false;
		marqueeInvertBaseline = invertBaseline;
		marqueeBaseline = invertBaseline ? sel.CaptureBaselineSnapshot() : [];
		marqueeMouseDownScreen = screenPos;
		marqueeCurrentScreen = screenPos;
		marqueeStartDoc = new Point(screenPos.X, screenPos.Y + VerticalOffset);
		_ = CaptureMouse();
	}

	private void Update2DMarqueeSelection(Point currentScreenPos) {
		FileSelectionModel? sel = SelectionModel;
		int count = ItemCount;
		if (sel is null || count == 0) {
			return;
		}

		if (marqueeHitMask.Length < count) {
			marqueeHitMask = new bool[Math.Max(count, 256)];
			marqueePrevHitMin = -1;
			marqueePrevHitMax = -1;
		} else if (marqueePrevHitMin >= 0 && marqueePrevHitMax >= marqueePrevHitMin) {
			int clrLo = Math.Clamp(marqueePrevHitMin, 0, count - 1);
			int clrHi = Math.Clamp(marqueePrevHitMax, clrLo, count - 1);
			Array.Clear(marqueeHitMask, clrLo, clrHi - clrLo + 1);
		}

		Point curDoc = new(currentScreenPos.X, currentScreenPos.Y + VerticalOffset);
		Rect boxDoc = new(
			Math.Min(marqueeStartDoc.X, curDoc.X),
			Math.Min(marqueeStartDoc.Y, curDoc.Y),
			Math.Abs(curDoc.X - marqueeStartDoc.X),
			Math.Abs(curDoc.Y - marqueeStartDoc.Y)
		);

		EnsureLayoutBuilt(RenderSize.Width);
		layoutSnapshot.CollectIntersectingTiles(boxDoc, marqueeHitMask, out int firstHit, out int lastHit);
		marqueePrevHitMin = firstHit;
		marqueePrevHitMax = lastHit;

		int focusIdx = curDoc.Y >= marqueeStartDoc.Y ? lastHit : firstHit;
		sel.ApplyMarqueeMaskRange(marqueeHitMask.AsSpan(0, count), firstHit, lastHit, marqueeInvertBaseline, marqueeBaseline, focusIdx);
	}

	private Rect GetCurrentMarqueeScreenRect() {
		double startScreenY = marqueeStartDoc.Y - VerticalOffset;
		double left = Math.Max(0.0, Math.Min(marqueeStartDoc.X, marqueeCurrentScreen.X));
		double right = Math.Min(RenderSize.Width, Math.Max(marqueeStartDoc.X, marqueeCurrentScreen.X));
		double top = Math.Max(0.0, Math.Min(startScreenY, marqueeCurrentScreen.Y));
		double bottom = Math.Min(RenderSize.Height, Math.Max(startScreenY, marqueeCurrentScreen.Y));
		return new Rect(left, top, Math.Max(0.0, right - left), Math.Max(0.0, bottom - top));
	}

	private void UpdateAutoScrollTimer(Point pos) {
		if (pos.Y >= 0.0 && pos.Y <= RenderSize.Height) {
			StopAutoScrollTimer();
			return;
		}
		if (autoScrollTimer is null) {
			autoScrollTimer = new DispatcherTimer(DispatcherPriority.Render) {
				Interval = TimeSpan.FromMilliseconds(16),
			};
			autoScrollTimer.Tick += OnAutoScrollTick;
		}
		if (!autoScrollTimer.IsEnabled) {
			autoScrollTimer.Start();
		}
	}

	private void OnAutoScrollTick(object? sender, EventArgs e) {
		if (!isMarqueeDragging) {
			StopAutoScrollTimer();
			return;
		}
		double dy = 0.0;
		if (marqueeCurrentScreen.Y < 0.0) {
			dy = -Math.Max(8.0, Math.Min(120.0, -marqueeCurrentScreen.Y) * 0.35);
		} else if (marqueeCurrentScreen.Y > RenderSize.Height) {
			dy = Math.Max(8.0, Math.Min(120.0, marqueeCurrentScreen.Y - RenderSize.Height) * 0.35);
		}
		if (Math.Abs(dy) > 0.1) {
			SetVerticalOffset(VerticalOffset + dy);
		}
		Update2DMarqueeSelection(marqueeCurrentScreen);
		InvalidateVisual();
	}

	private void StopAutoScrollTimer() {
		if (autoScrollTimer is not null) {
			autoScrollTimer.Stop();
			autoScrollTimer.Tick -= OnAutoScrollTick;
			autoScrollTimer = null;
		}
	}

	private void FinishMarqueeDrag() {
		StopAutoScrollTimer();
		isMarqueeCandidate = false;
		bool wasDragging = isMarqueeDragging;
		isMarqueeDragging = false;
		marqueeBaseline = [];
		if (marqueePrevHitMin >= 0 && marqueePrevHitMax >= marqueePrevHitMin && marqueeHitMask.Length > 0) {
			int clrLo = Math.Clamp(marqueePrevHitMin, 0, marqueeHitMask.Length - 1);
			int clrHi = Math.Clamp(marqueePrevHitMax, clrLo, marqueeHitMask.Length - 1);
			Array.Clear(marqueeHitMask, clrLo, clrHi - clrLo + 1);
		}
		marqueePrevHitMin = -1;
		marqueePrevHitMax = -1;
		if (IsMouseCaptured) {
			ReleaseMouseCapture();
		}
		SelectionModel?.SetMarqueeSelecting(false);
		UpdateMediaPauseState();
		if (wasDragging) {
			InvalidateVisual();
		}
	}

	private void TryStartNativeOleDragOut() {
		FileSelectionModel? sel = SelectionModel;
		FileEntry[] items = Entries;
		if (sel is null || items is null || sel.SelectedCount == 0 || string.IsNullOrEmpty(CurrentDirectoryPath)) {
			return;
		}

		List<FileEntry> selectedEntries = sel.GetSelectedEntries(items);
		List<string> filePaths = new(selectedEntries.Count);
		string? archiveDragSource = null;
		List<string>? archiveInnerSelections = null;

		foreach (FileEntry entry in selectedEntries) {
			if (string.IsNullOrWhiteSpace(entry.FullPath) || entry.Kind == FileEntryKind.Drive) {
				continue;
			}
			if (ExplorerLocation.TryParseArchiveVirtualPath(entry.FullPath, out string archFile, out string archInner)) {
				archiveDragSource ??= archFile;
				archiveInnerSelections ??= [];
				if (archInner.Length > 0) {
					archiveInnerSelections.Add(archInner);
				}
			} else {
				filePaths.Add(entry.FullPath);
			}
		}

		DragDropEffects allowed = DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link;
		if (!string.IsNullOrEmpty(archiveDragSource) && archiveInnerSelections is { Count: > 0 }) {
			string? curInner = null;
			if (ExplorerLocation.TryParseArchiveVirtualPath(CurrentDirectoryPath, out _, out string parsedCurInner)) {
				curInner = parsedCurInner;
			}
			_ = ArchiveFileSystemProvider.Instance.StageEntriesToTempForDragDrop(
				archiveDragSource,
				archiveInnerSelections,
				curInner,
				out IReadOnlyList<string> staged
			);
			filePaths.Clear();
			filePaths.AddRange(staged);
			allowed = DragDropEffects.Copy;
		}

		if (filePaths.Count == 0) {
			return;
		}

		DataObject dataObj;
		if (!string.IsNullOrEmpty(archiveDragSource)) {
			System.Collections.Specialized.StringCollection dropList = [];
			foreach (string p in filePaths) {
				_ = dropList.Add(p);
			}
			dataObj = ExplorerClipboardService.BuildFileDropDataObject(dropList, isCut: false);
		} else {
			dataObj = new DataObject(DataFormats.FileDrop, filePaths.ToArray());
		}
		DragDropEffects finalEffect = DragDrop.DoDragDrop(this, dataObj, allowed);
		DragOutCompleted?.Invoke(finalEffect);
	}

	protected override void OnDragEnter(DragEventArgs e) {
		base.OnDragEnter(e);
		EvaluateIncomingDrag(e);
	}

	protected override void OnDragOver(DragEventArgs e) {
		base.OnDragOver(e);
		EvaluateIncomingDrag(e);
	}

	protected override void OnDragLeave(DragEventArgs e) {
		base.OnDragLeave(e);
		ClearIncomingDropHighlight();
	}

	protected override void OnDrop(DragEventArgs e) {
		base.OnDrop(e);
		Point pos = e.GetPosition(this);
		(string? targetDir, _) = ResolveDropTargetDirectoryAtPoint(pos);
		DragDropEffects resolved = ExplorerDropHelper.ResolveDropEffect(
			e.Data,
			e.KeyStates,
			e.AllowedEffects,
			targetDir,
			out List<string> sourcePaths
		);

		ClearIncomingDropHighlight();
		e.Effects = resolved;
		e.Handled = true;

		if (resolved is DragDropEffects.Copy or DragDropEffects.Move
			&& !string.IsNullOrEmpty(targetDir)
			&& sourcePaths.Count > 0) {
			FilesDropped?.Invoke(new FileDropRequest(
				SourcePaths: sourcePaths,
				TargetDirectory: targetDir,
				IsMove: resolved == DragDropEffects.Move
			));
		}
	}

	private void EvaluateIncomingDrag(DragEventArgs e) {
		Point pos = e.GetPosition(this);
		(string? targetDir, int candidateIndex) = ResolveDropTargetDirectoryAtPoint(pos);
		DragDropEffects resolved = ExplorerDropHelper.ResolveDropEffect(
			e.Data,
			e.KeyStates,
			e.AllowedEffects,
			targetDir,
			out _
		);

		bool nextActive = resolved != DragDropEffects.None;
		int nextIdx = nextActive ? candidateIndex : -1;
		if (nextActive != isDropViewportActive || nextIdx != dropTargetIndex) {
			isDropViewportActive = nextActive;
			dropTargetIndex = nextIdx;
			InvalidateVisual();
		}

		e.Effects = resolved;
		e.Handled = true;
	}

	private (string? TargetDirectory, int HighlightCardIndex) ResolveDropTargetDirectoryAtPoint(Point pos) {
		FileEntry[] items = Entries;
		int hitIdx = HitTestCardIndex(pos);
		if (items is not null && (uint)hitIdx < (uint)items.Length && items[hitIdx].Kind == FileEntryKind.Directory) {
			return (items[hitIdx].FullPath, hitIdx);
		}
		return (CurrentDirectoryPath, -1);
	}

	private void ClearIncomingDropHighlight() {
		if (isDropViewportActive || dropTargetIndex != -1) {
			isDropViewportActive = false;
			dropTargetIndex = -1;
			InvalidateVisual();
		}
	}

	#endregion

	#region 2D Spatial Keyboard Navigation & Type-Ahead

	protected override void OnKeyDown(KeyEventArgs e) {
		base.OnKeyDown(e);
		FileSelectionModel? sel = SelectionModel;
		FileEntry[] items = Entries;
		if (sel is null || items is null) {
			return;
		}

		ModifierKeys mods = Keyboard.Modifiers;
		bool ctrl = (mods & ModifierKeys.Control) != 0;
		bool shift = (mods & ModifierKeys.Shift) != 0;

		if (ctrl && !shift && e.Key == Key.A) {
			sel.SelectAll();
			e.Handled = true;
			return;
		}

		if (e.Key == Key.Escape) {
			if (typeAhead.IsActive) {
				typeAhead.Clear();
				e.Handled = true;
				return;
			}
			sel.ClearSelection(keepFocus: true);
			e.Handled = true;
			return;
		}

		if (e.Key == Key.Back && mods == ModifierKeys.None) {
			if (typeAhead.IsActive) {
				TypeAheadMatchResult backRes = typeAhead.HandleBackspace(
					items.Length,
					sel.FocusedIndex,
					idx => items[idx].Name
				);
				if (backRes.HasMatch && backRes.MatchedIndex >= 0) {
					sel.SelectSingle(backRes.MatchedIndex);
					ScrollRowIntoView(backRes.MatchedIndex);
				}
				e.Handled = true;
				return;
			}
			NavigateUpRequested?.Invoke();
			e.Handled = true;
			return;
		}

		if (e.Key == Key.Apps || (shift && !ctrl && (e.Key == Key.F10 || e.SystemKey == Key.F10))) {
			bool hasSelectedFocus = sel.SelectedCount > 0 && (uint)sel.FocusedIndex < (uint)items.Length;
			Point localAnchor = new(36.0, 36.0);
			if (hasSelectedFocus) {
				ScrollRowIntoView(sel.FocusedIndex);
				if (TryGetNameCellTextBounds(sel.FocusedIndex, out Rect bounds)) {
					localAnchor = new Point(
						Math.Clamp(bounds.X + 16.0, 8.0, Math.Max(8.0, RenderSize.Width - 16.0)),
						Math.Clamp(bounds.Bottom, 8.0, Math.Max(8.0, RenderSize.Height - 8.0))
					);
				}
			}

			ContextMenuRequested?.Invoke(new DetailsContextMenuRequest(
				IsBlankArea: !hasSelectedFocus,
				LocalPoint: localAnchor,
				ScreenPixelPoint: SafePointToScreenPixels(localAnchor),
				PreferNativeShellMenu: e.Key == Key.Apps && shift && !ctrl
			));
			e.Handled = true;
			return;
		}

		if (items.Length == 0) {
			return;
		}

		EnsureLayoutBuilt(RenderSize.Width);
		int cur = sel.FocusedIndex >= 0 && sel.FocusedIndex < items.Length ? sel.FocusedIndex : -1;
		int target = -1;

		switch (e.Key) {
			case Key.Right:
				target = layoutSnapshot.FindNavigationTarget(cur, WaterfallNavDirection.Right, RenderSize.Height, ref preferredNavAnchorX);
				break;
			case Key.Left:
				target = layoutSnapshot.FindNavigationTarget(cur, WaterfallNavDirection.Left, RenderSize.Height, ref preferredNavAnchorX);
				break;
			case Key.Down:
				target = layoutSnapshot.FindNavigationTarget(cur, WaterfallNavDirection.Down, RenderSize.Height, ref preferredNavAnchorX);
				break;
			case Key.Up:
				target = layoutSnapshot.FindNavigationTarget(cur, WaterfallNavDirection.Up, RenderSize.Height, ref preferredNavAnchorX);
				break;
			case Key.Home:
				target = layoutSnapshot.FindNavigationTarget(cur, WaterfallNavDirection.Home, RenderSize.Height, ref preferredNavAnchorX);
				break;
			case Key.End:
				target = layoutSnapshot.FindNavigationTarget(cur, WaterfallNavDirection.End, RenderSize.Height, ref preferredNavAnchorX);
				break;
			case Key.PageDown:
				target = layoutSnapshot.FindNavigationTarget(cur, WaterfallNavDirection.PageDown, RenderSize.Height, ref preferredNavAnchorX);
				break;
			case Key.PageUp:
				target = layoutSnapshot.FindNavigationTarget(cur, WaterfallNavDirection.PageUp, RenderSize.Height, ref preferredNavAnchorX);
				break;
			case Key.Space:
				if (cur >= 0) {
					if (ctrl) {
						sel.ToggleAt(cur);
					} else if (!sel.IsSelected(cur)) {
						sel.SelectSingle(cur);
					}
					e.Handled = true;
				}
				return;
			case Key.Enter:
				if ((uint)cur < (uint)items.Length) {
					if (ctrl && items[cur].IsDirectoryLike) {
						OpenInNewTabRequested?.Invoke(items[cur].ToLocation());
					} else {
						ItemActivated?.Invoke(items[cur]);
					}
					e.Handled = true;
				}
				return;
		}

		if (target >= 0) {
			typeAhead.Clear();
			if (shift) {
				sel.SelectRangeTo(target, keepExisting: ctrl);
			} else if (ctrl) {
				sel.MoveFocusOnly(target);
			} else {
				sel.SelectSingle(target);
			}
			ScrollRowIntoView(target);
			e.Handled = true;
		}
	}

	protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e) {
		base.OnGotKeyboardFocus(e);
		InvalidateVisual();
	}

	protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e) {
		base.OnLostKeyboardFocus(e);
		typeAhead.Clear();
		InvalidateVisual();
	}

	protected override void OnTextInput(TextCompositionEventArgs e) {
		base.OnTextInput(e);
		if (string.IsNullOrEmpty(e.Text) || (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0) {
			return;
		}

		FileEntry[] items = Entries;
		FileSelectionModel? sel = SelectionModel;
		if (items is null || items.Length == 0 || sel is null) {
			return;
		}

		TypeAheadMatchResult res = typeAhead.HandleTextInput(
			e.Text,
			items.Length,
			sel.FocusedIndex,
			idx => items[idx].Name
		);
		if (!res.WasHandled) {
			return;
		}

		if (res.HasMatch && res.MatchedIndex >= 0) {
			sel.SelectSingle(res.MatchedIndex);
			ScrollRowIntoView(res.MatchedIndex);
		}
		e.Handled = true;
	}

	#endregion

	#region IScrollInfo

	public bool CanVerticallyScroll { get; set; }

	public bool CanHorizontallyScroll { get; set; }

	public double ExtentWidth => extent.Width;

	public double ExtentHeight => extent.Height;

	public double ViewportWidth => viewport.Width;

	public double ViewportHeight => viewport.Height;

	public double HorizontalOffset => 0.0;

	public double VerticalOffset { get; private set; }

	public ScrollViewer? ScrollOwner { get; set; }

	private double WheelScrollStep => Math.Max(72.0, WaterfallViewLimits.ClampBaseSize(BaseSize) * 0.55);

	public void LineUp() => SetVerticalOffset(VerticalOffset - 36.0);

	public void LineDown() => SetVerticalOffset(VerticalOffset + 36.0);

	public void LineLeft() {
	}

	public void LineRight() {
	}

	public void PageUp() => SetVerticalOffset(VerticalOffset - Math.Max(96.0, viewport.Height - 48.0));

	public void PageDown() => SetVerticalOffset(VerticalOffset + Math.Max(96.0, viewport.Height - 48.0));

	public void PageLeft() {
	}

	public void PageRight() {
	}

	public void MouseWheelUp() => SetVerticalOffset(VerticalOffset - WheelScrollStep);

	public void MouseWheelDown() => SetVerticalOffset(VerticalOffset + WheelScrollStep);

	public void MouseWheelLeft() {
	}

	public void MouseWheelRight() {
	}

	public void SetHorizontalOffset(double offset) {
	}

	public void SetVerticalOffset(double offset) {
		if (isLayoutDirty && RenderSize.Width > 1.0 && RenderSize.Height > 1.0) {
			UpdateScrollMetricsCore(RenderSize);
		}

		double max = Math.Max(0.0, extent.Height - viewport.Height);
		double clamped = Math.Clamp(double.IsNaN(offset) ? 0.0 : offset, 0.0, max);
		if (Math.Abs(clamped - VerticalOffset) > 0.01) {
			VerticalOffset = clamped;
			CaptureCurrentScrollAnchor();
			ScrollOwner?.InvalidateScrollInfo();
			InvalidateVisual();
			ViewportOrLayoutChanged?.Invoke();

			isScrollSettling = true;
			UpdateMediaPauseState();
			scrollSettleTimer.Stop();
			scrollSettleTimer.Start();
		} else if (clamped <= 1.0) {
			savedScrollAnchor = WaterfallScrollAnchor.AtTop;
			hasStructuralChangeSinceAnchor = false;
		}
	}

	public Rect MakeVisible(Visual visual, Rect rectangle) => rectangle;

	#endregion

	private WaterfallPaletteBrushes EnsurePaletteBrushes() {
		ExplorerPalette p = ThemeManager.Instance.Palette;
		if (paletteBrushes is not null && p == cachedPalette) {
			return paletteBrushes;
		}
		cachedPalette = p;
		paletteBrushes = new WaterfallPaletteBrushes(p, ThemeManager.Instance.IsDark);
		return paletteBrushes;
	}

	private sealed class WaterfallPaletteBrushes {
		public SolidColorBrush Surface { get; }
		public SolidColorBrush PreviewWell { get; }
		public SolidColorBrush CardFooterBg { get; }
		public SolidColorBrush RowHover { get; }
		public SolidColorBrush SelectedTintOverlay { get; }
		public SolidColorBrush SelectedInactiveTintOverlay { get; }
		public SolidColorBrush MutedSelectionBadge { get; }
		public SolidColorBrush MarqueeFill { get; }
		public SolidColorBrush DropTargetFill { get; }
		public SolidColorBrush TextPrimary { get; }
		public SolidColorBrush TextSecondary { get; }
		public SolidColorBrush TextMuted { get; }
		public SolidColorBrush Accent { get; }
		public SolidColorBrush DangerText { get; }
		public SolidColorBrush WarningIcon { get; }
		public SolidColorBrush BadgeBackdrop { get; }
		public SolidColorBrush PlayingBadgeBackdrop { get; }
		public SolidColorBrush BadgeForeground { get; }
		public SolidColorBrush ProgressTrack { get; }
		public SolidColorBrush GitBadgeBackdrop { get; }
		public SolidColorBrush GitModified { get; }
		public SolidColorBrush GitAdded { get; }
		public SolidColorBrush GitUntracked { get; }
		public SolidColorBrush GitDeleted { get; }
		public SolidColorBrush HighlightStrongBg { get; }
		public SolidColorBrush HighlightStrongText { get; }
		public SolidColorBrush HighlightSoftBg { get; }
		public SolidColorBrush HighlightSoftText { get; }
		public LinearGradientBrush HoverLabelScrim { get; }

		private readonly SolidColorBrush folderTint;
		private readonly SolidColorBrush driveTint;
		private readonly SolidColorBrush codeTint;
		private readonly SolidColorBrush configTint;
		private readonly SolidColorBrush dataTint;
		private readonly SolidColorBrush documentTint;
		private readonly SolidColorBrush archiveTint;
		private readonly SolidColorBrush mediaTint;
		private readonly SolidColorBrush executableTint;

		public Pen SubtleBorderPen { get; }
		public Pen TileBorderPen { get; }
		public Pen HoverBorderPen { get; }
		public Pen SelectedBorderPen { get; }
		public Pen FocusOutlinePen { get; }
		public Pen MarqueeBorderPen { get; }
		public Pen DropTargetPen { get; }

		public WaterfallPaletteBrushes(ExplorerPalette p, bool isDark) {
			Surface = CreateFrozen(p.Surface);
			PreviewWell = CreateFrozen(isDark ? Color.FromRgb(26, 29, 36) : Color.FromRgb(243, 245, 248));
			CardFooterBg = CreateFrozen(isDark ? Color.FromRgb(32, 36, 44) : Color.FromRgb(247, 248, 250));
			RowHover = CreateFrozen(p.RowHover);
			SelectedTintOverlay = CreateFrozen(Color.FromArgb((byte)(isDark ? 44 : 36), p.Accent.R, p.Accent.G, p.Accent.B));
			SelectedInactiveTintOverlay = CreateFrozen(Color.FromArgb((byte)(isDark ? 36 : 28), 120, 128, 144));
			MutedSelectionBadge = CreateFrozen(isDark ? Color.FromRgb(96, 104, 120) : Color.FromRgb(128, 136, 152));
			MarqueeFill = CreateFrozen(p.SelectionMarqueeFill);
			DropTargetFill = CreateFrozen(Color.FromArgb((byte)(isDark ? 64 : 44), p.Accent.R, p.Accent.G, p.Accent.B));
			TextPrimary = CreateFrozen(p.TextPrimary);
			TextSecondary = CreateFrozen(p.TextSecondary);
			TextMuted = CreateFrozen(p.TextMuted);
			Accent = CreateFrozen(p.Accent);
			DangerText = CreateFrozen(isDark ? Color.FromRgb(248, 113, 113) : Color.FromRgb(220, 38, 38));
			WarningIcon = CreateFrozen(isDark ? Color.FromRgb(251, 191, 36) : Color.FromRgb(217, 119, 6));

			BadgeBackdrop = CreateFrozen(Color.FromArgb(196, 15, 17, 23));
			PlayingBadgeBackdrop = CreateFrozen(Color.FromArgb(216, p.Accent.R, p.Accent.G, p.Accent.B));
			BadgeForeground = CreateFrozen(Color.FromRgb(248, 250, 252));
			ProgressTrack = CreateFrozen(Color.FromArgb(110, 0, 0, 0));
			GitBadgeBackdrop = CreateFrozen(isDark ? Color.FromArgb(196, 16, 18, 24) : Color.FromArgb(224, 255, 255, 255));

			GitModified = CreateFrozen(isDark ? Color.FromRgb(251, 191, 36) : Color.FromRgb(180, 83, 9));
			GitAdded = CreateFrozen(isDark ? Color.FromRgb(52, 211, 153) : Color.FromRgb(21, 128, 61));
			GitUntracked = CreateFrozen(isDark ? Color.FromRgb(96, 165, 250) : Color.FromRgb(37, 99, 235));
			GitDeleted = CreateFrozen(isDark ? Color.FromRgb(248, 113, 113) : Color.FromRgb(220, 38, 38));
			HighlightStrongBg = CreateFrozen(isDark ? Color.FromRgb(234, 179, 8) : Color.FromRgb(253, 224, 71));
			HighlightStrongText = CreateFrozen(Color.FromRgb(17, 24, 39));
			HighlightSoftBg = CreateFrozen(isDark ? Color.FromRgb(90, 70, 20) : Color.FromRgb(254, 240, 138));
			HighlightSoftText = CreateFrozen(isDark ? Color.FromRgb(254, 240, 138) : Color.FromRgb(113, 63, 18));

			HoverLabelScrim = new LinearGradientBrush(
				new GradientStopCollection {
					new GradientStop(Color.FromArgb(0, 10, 12, 16), 0.0),
					new GradientStop(Color.FromArgb(156, 10, 12, 16), 0.48),
					new GradientStop(Color.FromArgb(216, 10, 12, 16), 1.0),
				},
				new Point(0.5, 0.0),
				new Point(0.5, 1.0)
			);
			HoverLabelScrim.Freeze();

			folderTint = CreateFrozen(p.FolderIcon);
			driveTint = CreateFrozen(p.Accent);
			codeTint = CreateFrozen(isDark ? Color.FromRgb(56, 189, 248) : Color.FromRgb(2, 132, 199));
			configTint = CreateFrozen(isDark ? Color.FromRgb(148, 163, 184) : Color.FromRgb(100, 116, 139));
			dataTint = CreateFrozen(isDark ? Color.FromRgb(52, 211, 153) : Color.FromRgb(21, 128, 61));
			documentTint = CreateFrozen(isDark ? Color.FromRgb(147, 197, 253) : Color.FromRgb(37, 99, 235));
			archiveTint = CreateFrozen(isDark ? Color.FromRgb(251, 146, 60) : Color.FromRgb(194, 65, 12));
			mediaTint = CreateFrozen(isDark ? Color.FromRgb(244, 114, 182) : Color.FromRgb(190, 24, 93));
			executableTint = CreateFrozen(isDark ? Color.FromRgb(192, 132, 252) : Color.FromRgb(126, 34, 206));

			SubtleBorderPen = CreateFrozenPen(p.GridBorder, 1.0);
			TileBorderPen = CreateFrozenPen(isDark ? Color.FromArgb(72, 255, 255, 255) : Color.FromArgb(36, 0, 0, 0), 1.0);
			HoverBorderPen = CreateFrozenPen(isDark ? Color.FromArgb(160, 255, 255, 255) : Color.FromArgb(110, 0, 0, 0), 1.0);
			SelectedBorderPen = CreateFrozenPen(p.Accent, 2.0);
			FocusOutlinePen = CreateFrozenPen(Color.FromArgb(160, p.Accent.R, p.Accent.G, p.Accent.B), 1.5);
			MarqueeBorderPen = CreateFrozenPen(p.SelectionMarqueeStroke, 1.0);
			DropTargetPen = CreateFrozenPen(p.Accent, 2.0);
		}

		public Brush GetIconTintBrush(FileIconTintKind kind) => kind switch {
			FileIconTintKind.Folder => folderTint,
			FileIconTintKind.Drive => driveTint,
			FileIconTintKind.Code => codeTint,
			FileIconTintKind.Config => configTint,
			FileIconTintKind.Data => dataTint,
			FileIconTintKind.Document => documentTint,
			FileIconTintKind.Archive => archiveTint,
			FileIconTintKind.Media => mediaTint,
			FileIconTintKind.Executable => executableTint,
			FileIconTintKind.Warning => WarningIcon,
			_ => TextSecondary,
		};

		private static SolidColorBrush CreateFrozen(Color color) {
			SolidColorBrush brush = new(color);
			brush.Freeze();
			return brush;
		}

		private static Pen CreateFrozenPen(Color color, double thickness) {
			Pen pen = new(CreateFrozen(color), thickness);
			pen.Freeze();
			return pen;
		}
	}
}
