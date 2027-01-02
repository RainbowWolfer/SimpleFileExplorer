using RW.Icons;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SimpleFileExplorer.Controls;

public readonly record struct DetailsContextMenuRequest(
	bool IsBlankArea,
	Point LocalPoint,
	Point ScreenPixelPoint,
	bool PreferNativeShellMenu
);

/// <summary>
/// 自研像素级滚动虚拟化详细信息文件列表控件：
/// 1. 顶部固定列头条 + 下方像素级虚拟化行视口（10 万文件仅绘制屏幕内 ~25 行，零 DataGridRow/Cell 容器开销）；
/// 2. 支持 1-based 行号列、“此电脑”磁盘容量进度条列、列宽拖拽与双击自适应、右键列显隐菜单与正反排序；
/// 3. 内置文档坐标级无漂移虚线框选（Marquee Selection + 边缘自动平滑滚屏）、完整键盘流（方向键/翻页/全选/回车/退格/首字母快跳）与 Surface 触控惯性滚动。
/// </summary>
public sealed class ExplorerDetailsView : FrameworkElement, IScrollInfo {
	public static double HeaderHeight => AppSettingsService.Instance.Model.UiSpacing.EffectiveDetailsHeaderHeight;
	private const double ColumnDividerHitRadius = 6.0;
	private static double CellHorizontalPadding => AppSettingsService.Instance.Model.UiSpacing.DetailsCellHorizontalPadding;
	private const double RowIconSize = 16.0;
	private const double MarqueeStartThreshold = 4.0;
	private const double SizeGraphicZoneWidth = 36.0;
	private const double SizeGraphicTextGap = 6.0;
	private const double SizeBlockWidth = 6.0;
	private const double SizeBlockHeight = 8.0;
	private const double SizeBlockGap = 1.0;

	public static readonly DependencyProperty EntriesProperty = DependencyProperty.Register(
		nameof(Entries),
		typeof(FileEntry[]),
		typeof(ExplorerDetailsView),
		new PropertyMetadata(Array.Empty<FileEntry>(), OnEntriesChanged)
	);

	public static readonly DependencyProperty HighlightQueryProperty = DependencyProperty.Register(
		nameof(HighlightQuery),
		typeof(string),
		typeof(ExplorerDetailsView),
		new PropertyMetadata(string.Empty, OnHighlightQueryChanged)
	);

	public static readonly DependencyProperty HighlightMatcherProperty = DependencyProperty.Register(
		nameof(HighlightMatcher),
		typeof(FileQueryMatcher),
		typeof(ExplorerDetailsView),
		new PropertyMetadata(null, OnHighlightQueryChanged)
	);

	public static readonly DependencyProperty ColumnLayoutProperty = DependencyProperty.Register(
		nameof(ColumnLayout),
		typeof(DetailsColumnLayout),
		typeof(ExplorerDetailsView),
		new PropertyMetadata(null, OnColumnLayoutChanged)
	);

	public static readonly DependencyProperty SelectionModelProperty = DependencyProperty.Register(
		nameof(SelectionModel),
		typeof(FileSelectionModel),
		typeof(ExplorerDetailsView),
		new PropertyMetadata(null, OnSelectionModelChanged)
	);

	public static readonly DependencyProperty SortOptionsProperty = DependencyProperty.Register(
		nameof(SortOptions),
		typeof(FileSortOptions),
		typeof(ExplorerDetailsView),
		new FrameworkPropertyMetadata(FileSortOptions.Default, FrameworkPropertyMetadataOptions.AffectsRender)
	);

	public static readonly DependencyProperty EmptyMessageProperty = DependencyProperty.Register(
		nameof(EmptyMessage),
		typeof(string),
		typeof(ExplorerDetailsView),
		new FrameworkPropertyMetadata("此文件夹为空", FrameworkPropertyMetadataOptions.AffectsRender)
	);

	public static readonly DependencyProperty IsErrorStateProperty = DependencyProperty.Register(
		nameof(IsErrorState),
		typeof(bool),
		typeof(ExplorerDetailsView),
		new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender)
	);

	public static readonly DependencyProperty RowFontSizeProperty = DependencyProperty.Register(
		nameof(RowFontSize),
		typeof(int),
		typeof(ExplorerDetailsView),
		new FrameworkPropertyMetadata(14, FrameworkPropertyMetadataOptions.AffectsRender, OnRowFontSizeChanged)
	);

	public static readonly DependencyProperty CurrentDirectoryPathProperty = DependencyProperty.Register(
		nameof(CurrentDirectoryPath),
		typeof(string),
		typeof(ExplorerDetailsView),
		new PropertyMetadata(null)
	);

	public static readonly DependencyProperty SearchBaseDirectoryPathProperty = DependencyProperty.Register(
		nameof(SearchBaseDirectoryPath),
		typeof(string),
		typeof(ExplorerDetailsView),
		new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender)
	);

	public static readonly DependencyProperty IsBranchTreeIndentEnabledProperty = DependencyProperty.Register(
		nameof(IsBranchTreeIndentEnabled),
		typeof(bool),
		typeof(ExplorerDetailsView),
		new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender)
	);

	public static readonly DependencyProperty GitSnapshotProperty = DependencyProperty.Register(
		nameof(GitSnapshot),
		typeof(GitRepositorySnapshot),
		typeof(ExplorerDetailsView),
		new FrameworkPropertyMetadata(GitRepositorySnapshot.NotARepository, FrameworkPropertyMetadataOptions.AffectsRender)
	);

	public static readonly DependencyProperty GroupSectionsProperty = DependencyProperty.Register(
		nameof(GroupSections),
		typeof(FileEntryGroupSection[]),
		typeof(ExplorerDetailsView),
		new PropertyMetadata(Array.Empty<FileEntryGroupSection>(), OnGroupSectionsChanged)
	);

	private readonly record struct DetailsGroupMetric(
		int GroupIndex,
		double HeaderTop,
		double HeaderBottom,
		double RowsTop,
		double RowsBottom,
		int StartIndex,
		int Count,
		bool IsCollapsed
	);

	private Size extent;
	private Size viewport;

	private int hoverRowIndex = -1;
	private int hoverGroupIndex = -1;
	private int hoverHeaderIndex = -1;
	private DetailsGroupMetric[] groupMetrics = [];
	private bool areMetricsDirty = true;
	private double groupedTotalBodyHeight;
	private bool[] marqueeHitMask = [];
	private int marqueePrevHitMin = -1;
	private int marqueePrevHitMax = -1;

	// 列分隔线拖拽调宽与列头拖拽换位状态
	private bool isResizingColumn;
	private DetailsColumnKind resizingColumnKind;
	private double resizeStartScreenX;
	private double resizeInitialWidth;
	private int headerPressColIndex = -1;
	private Point headerPressStartPoint;
	private bool isReorderingColumn;
	private int reorderInsertVisIndex = -1;
	private double reorderGhostScreenX;

	// 点击延迟单选（保留多选以便直接拖拽多个已选文件）、序列号列 Ctrl 延迟切换、触屏安全拖拽源与虚线框选状态
	private int pendingDeferredSingleSelectIndex = -1;
	private int pendingGutterCtrlToggleRow = -1;
	private readonly VirtualItemToolTipController toolTipController;
	private readonly DetailsTextLayoutCache textLayoutCache = new();
	private bool isFileDragCandidate;
	private Point fileDragStartPoint;
	private bool isDropViewportActive;
	private int dropTargetRowIndex = -1;
	private bool isMarqueeCandidate;
	private bool isMarqueeDragging;
	private bool marqueeInvertBaseline;
	private bool[] marqueeBaseline = [];
	private Point marqueeMouseDownScreen;
	private Point marqueeStartDoc;
	private Point marqueeCurrentScreen;
	private DispatcherTimer? autoScrollTimer;

	// 打字跳转与高亮控制器（1.5s 自动消退、前缀优先+包含回退）
	private readonly TypeAheadFindController typeAhead = new();
	private readonly List<TextHighlightSpan> highlightSpanBuffer = [];
	private FileQueryMatcher highlightMatcher = FileQueryMatcher.Empty;
	private double touchScaleAccumulator = 1.0;
	private long cachedMaxEntryBytes;

	public event Action<string, bool>? TypeAheadStateChanged;

	public string HighlightQuery {
		get => (string)GetValue(HighlightQueryProperty);
		set => SetValue(HighlightQueryProperty, value);
	}

	public FileQueryMatcher? HighlightMatcher {
		get => (FileQueryMatcher?)GetValue(HighlightMatcherProperty);
		set => SetValue(HighlightMatcherProperty, value);
	}

	private ExplorerPalette cachedPalette;
	private DetailsPaletteBrushes? paletteBrushes;
	private static readonly Typeface CachedMonoTypeface = new(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
	private Typeface cachedTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
	private Typeface cachedSemiBoldTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

	public FileEntry[] Entries {
		get => (FileEntry[])GetValue(EntriesProperty);
		set => SetValue(EntriesProperty, value);
	}

	public DetailsColumnLayout? ColumnLayout {
		get => (DetailsColumnLayout?)GetValue(ColumnLayoutProperty);
		set => SetValue(ColumnLayoutProperty, value);
	}

	public FileSelectionModel? SelectionModel {
		get => (FileSelectionModel?)GetValue(SelectionModelProperty);
		set => SetValue(SelectionModelProperty, value);
	}

	public FileSortOptions SortOptions {
		get => (FileSortOptions)GetValue(SortOptionsProperty);
		set => SetValue(SortOptionsProperty, value);
	}

	public string EmptyMessage {
		get => (string)GetValue(EmptyMessageProperty);
		set => SetValue(EmptyMessageProperty, value);
	}

	public bool IsErrorState {
		get => (bool)GetValue(IsErrorStateProperty);
		set => SetValue(IsErrorStateProperty, value);
	}

	public int RowFontSize {
		get => (int)GetValue(RowFontSizeProperty);
		set => SetValue(RowFontSizeProperty, value);
	}

	public string? CurrentDirectoryPath {
		get => (string?)GetValue(CurrentDirectoryPathProperty);
		set => SetValue(CurrentDirectoryPathProperty, value);
	}

	public string? SearchBaseDirectoryPath {
		get => (string?)GetValue(SearchBaseDirectoryPathProperty);
		set => SetValue(SearchBaseDirectoryPathProperty, value);
	}

	public bool IsBranchTreeIndentEnabled {
		get => (bool)GetValue(IsBranchTreeIndentEnabledProperty);
		set => SetValue(IsBranchTreeIndentEnabledProperty, value);
	}

	private double GetBranchNameIndent(in FileEntry entry) {
		if (!IsBranchTreeIndentEnabled || string.IsNullOrEmpty(SearchBaseDirectoryPath)) {
			return 0.0;
		}
		int depth = BranchPathHelper.ComputeRelativeDepth(entry.FullPath, SearchBaseDirectoryPath);
		return Math.Min(Math.Max(0, depth), 10) * 14.0;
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

	public double RowHeight => AppSettingsService.Instance.Model.UiSpacing.ComputeEffectiveDetailsRowHeight(RowFontSize);

	public int ItemCount => Entries?.Length ?? 0;

	public int SelectedCount => SelectionModel?.SelectedCount ?? 0;

	public bool IsPointerInteracting => isResizingColumn || isReorderingColumn || headerPressColIndex >= 0 || isMarqueeCandidate || isMarqueeDragging || isFileDragCandidate;

	public string? FocusedItemPath {
		get {
			FileSelectionModel? sel = SelectionModel;
			FileEntry[] items = Entries;
			if (sel is null || items is null || (uint)sel.FocusedIndex >= (uint)items.Length) {
				return null;
			}
			return items[sel.FocusedIndex].FullPath;
		}
	}

	public event Action<FileEntry>? ItemActivated;

	public event Action<ExplorerLocation>? OpenInNewTabRequested;

	public event Action? NavigateUpRequested;

	public event Action<FileSortColumn>? SortColumnClicked;

	public event Action<int>? FontZoomStepRequested;

	public event Action? ViewportOrLayoutChanged;

	public event Action<FileDropRequest>? FilesDropped;

	public event Action<DragDropEffects>? DragOutCompleted;

	public event Action<DetailsContextMenuRequest>? ContextMenuRequested;

	public event Action? CalculateFolderSizesRequested;

	public event Action? ClearCurrentFolderSizeCacheRequested;

	public event Action? ClearAllFolderSizeCacheRequested;

	public event Action? ManageNtfsIndexRequested;

	public event Action? CalculateAllHashesRequested;

	public event Action? CalculateSelectedHashesRequested;

	public event Action? CopySelectedHashesRequested;

	public event Action? ClearHashCacheRequested;

	public event Action<string>? GroupToggleCollapseRequested;

	public event Action<bool>? AllGroupsCollapseStateRequested;

	private readonly TouchTapHoldRecognizer touchRecognizer;

	public event Action<GroupHeaderContextMenuRequest>? GroupHeaderContextMenuRequested;

	public ExplorerDetailsView() {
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
		toolTipController = new VirtualItemToolTipController(this, () => IsPointerInteracting || EditingRowIndex >= 0);
		touchRecognizer = new TouchTapHoldRecognizer(
			this,
			onTap: pos => HandleTouchTap(pos, isDoubleTap: false),
			onDoubleTap: pos => HandleTouchTap(pos, isDoubleTap: true),
			onLongPress: pos => OpenContextMenuAt(pos, preferNativeShellMenu: false)
		);
	}

	private void OnTypeAheadStateChanged() {
		TypeAheadStateChanged?.Invoke(typeAhead.Query, typeAhead.HasMatch);
		InvalidateVisual();
	}

	private static void OnHighlightQueryChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is ExplorerDetailsView view) {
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

	private void OnLoaded(object sender, RoutedEventArgs e) {
		ThemeManager.Instance.ThemeChanged += OnThemeChanged;
		FileIconService.Instance.NativeIconsLoaded += OnNativeIconsLoaded;
		ExplorerClipboardService.Instance.CutPathsChanged += OnClipboardCutPathsChanged;
		FolderSizeService.Instance.CacheUpdated += OnFolderSizeOrSettingsUpdated;
		FileExtendedMetadataService.Instance.MetadataUpdated += OnVisualOnlyMetadataUpdated;
		FileNameColorFilterService.Instance.StructureCacheUpdated += OnVisualOnlyMetadataUpdated;
		AppSettingsService.Instance.SettingsChanged += OnFolderSizeOrSettingsUpdated;

		FontFamily family = TextBlock.GetFontFamily(this);
		cachedTypeface = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
		cachedSemiBoldTypeface = new Typeface(family, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
		if (IsVisible) {
			FlushDirtyMetricsIfNeeded();
			InvalidateVisual();
		} else {
			areMetricsDirty = true;
		}
	}

	private void OnUnloaded(object sender, RoutedEventArgs e) {
		ThemeManager.Instance.ThemeChanged -= OnThemeChanged;
		FileIconService.Instance.NativeIconsLoaded -= OnNativeIconsLoaded;
		ExplorerClipboardService.Instance.CutPathsChanged -= OnClipboardCutPathsChanged;
		FolderSizeService.Instance.CacheUpdated -= OnFolderSizeOrSettingsUpdated;
		FileExtendedMetadataService.Instance.MetadataUpdated -= OnVisualOnlyMetadataUpdated;
		FileNameColorFilterService.Instance.StructureCacheUpdated -= OnVisualOnlyMetadataUpdated;
		AppSettingsService.Instance.SettingsChanged -= OnFolderSizeOrSettingsUpdated;
		textLayoutCache.Clear();
		StopAutoScrollTimer();
		typeAhead.Clear();
		typeAhead.Dispose();
	}

	private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) {
		if (!IsVisible) {
			toolTipController.Hide();
		} else {
			FlushDirtyMetricsIfNeeded();
			UpdateScrollMetrics();
			InvalidateVisual();
		}
	}

	private void FlushDirtyMetricsIfNeeded() {
		if (!areMetricsDirty) {
			return;
		}
		areMetricsDirty = false;
		ColumnLayout?.EnsureRowNumberWidthForCount(Entries?.Length ?? 0, RowFontSize);
		RecomputeMaxEntryBytes();
		RebuildGroupMetrics();
	}

	private void OnVisualOnlyMetadataUpdated() {
		if (!Dispatcher.CheckAccess()) {
			_ = Dispatcher.BeginInvoke(DispatcherPriority.Render, OnVisualOnlyMetadataUpdated);
			return;
		}
		if (!IsVisible) {
			return;
		}
		if (hoverRowIndex >= 0) {
			RefreshHoverTooltipContent(hoverRowIndex);
		}
		InvalidateVisual();
	}

	private void OnFolderSizeOrSettingsUpdated() {
		if (!Dispatcher.CheckAccess()) {
			_ = Dispatcher.BeginInvoke(DispatcherPriority.Render, OnFolderSizeOrSettingsUpdatedOnUi);
			return;
		}
		OnFolderSizeOrSettingsUpdatedOnUi();
	}

	private void OnFolderSizeOrSettingsUpdatedOnUi() {
		if (!IsVisible) {
			areMetricsDirty = true;
			return;
		}
		areMetricsDirty = false;
		RebuildGroupMetrics();
		UpdateScrollMetrics();
		RecomputeMaxEntryBytes();
		if (hoverRowIndex >= 0) {
			RefreshHoverTooltipContent(hoverRowIndex);
		}
		InvalidateVisual();
		ViewportOrLayoutChanged?.Invoke();
	}

	private void OnClipboardCutPathsChanged() => _ = Dispatcher.BeginInvoke(DispatcherPriority.Render, InvalidateVisual);

	private void OnThemeChanged() {
		paletteBrushes = null;
		textLayoutCache.Clear();
		InvalidateVisual();
	}

	private int FindFirstVisibleDetailsGroupIndex(double documentY) {
		int lo = 0;
		int hi = groupMetrics.Length - 1;
		int result = groupMetrics.Length;
		while (lo <= hi) {
			int mid = (lo + hi) >> 1;
			ref readonly DetailsGroupMetric gm = ref groupMetrics[mid];
			if (Math.Max(gm.RowsBottom, gm.HeaderBottom) >= documentY) {
				result = mid;
				hi = mid - 1;
			} else {
				lo = mid + 1;
			}
		}
		return result;
	}

	private void OnNativeIconsLoaded(IReadOnlyList<string> loadedPaths) {
		if (!IsVisible || loadedPaths.Count == 0) {
			return;
		}
		FileEntry[] items = Entries;
		if (items is null || items.Length == 0 || RenderSize.Height <= HeaderHeight) {
			return;
		}

		double rh = RowHeight;
		double bodyHeight = Math.Max(0.0, RenderSize.Height - HeaderHeight);
		int first;
		int last;
		if (!HasActiveGroups || groupMetrics.Length == 0) {
			first = Math.Max(0, (int)Math.Floor(VerticalOffset / rh));
			last = Math.Min(items.Length - 1, (int)Math.Ceiling((VerticalOffset + bodyHeight) / rh));
		} else {
			double vTop = VerticalOffset;
			double vBottom = VerticalOffset + bodyHeight;
			first = items.Length;
			last = -1;
			int startGroup = FindFirstVisibleDetailsGroupIndex(vTop);
			for (int g = startGroup; g < groupMetrics.Length; g++) {
				ref readonly DetailsGroupMetric gm = ref groupMetrics[g];
				if (gm.HeaderTop > vBottom) {
					break;
				}
				if (gm.IsCollapsed || gm.Count <= 0 || gm.RowsBottom < vTop || gm.RowsTop > vBottom) {
					continue;
				}
				int firstLocal = Math.Max(0, (int)Math.Floor((vTop - gm.RowsTop) / rh));
				int lastLocal = Math.Min(gm.Count - 1, (int)Math.Ceiling((vBottom - gm.RowsTop) / rh));
				int gFirst = gm.StartIndex + firstLocal;
				int gLast = gm.StartIndex + lastLocal;
				if (gFirst < first) {
					first = gFirst;
				}
				if (gLast > last) {
					last = gLast;
				}
			}
			if (first > last) {
				return;
			}
			first = Math.Max(0, first);
			last = Math.Min(items.Length - 1, last);
		}

		for (int i = first; i <= last; i++) {
			string rowPath = items[i].FullPath;
			for (int k = 0; k < loadedPaths.Count; k++) {
				if (string.Equals(rowPath, loadedPaths[k], StringComparison.OrdinalIgnoreCase)) {
					InvalidateVisual();
					return;
				}
			}
		}
	}

	private static void OnEntriesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is ExplorerDetailsView view) {
			view.typeAhead.Clear();
			view.hoverRowIndex = -1;
			view.hoverGroupIndex = -1;
			view.toolTipController.Hide();
			if (!view.IsVisible) {
				view.areMetricsDirty = true;
				return;
			}
			view.areMetricsDirty = false;
			view.ColumnLayout?.EnsureRowNumberWidthForCount(view.Entries?.Length ?? 0, view.RowFontSize);
			view.RecomputeMaxEntryBytes();
			view.RebuildGroupMetrics();
			view.UpdateScrollMetrics();
			view.InvalidateVisual();
		}
	}

	private static void OnGroupSectionsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is ExplorerDetailsView view) {
			view.hoverRowIndex = -1;
			view.hoverGroupIndex = -1;
			view.toolTipController.Hide();
			if (!view.IsVisible) {
				view.areMetricsDirty = true;
				return;
			}
			view.areMetricsDirty = false;
			view.RebuildGroupMetrics();
			view.UpdateScrollMetrics();
			view.InvalidateVisual();
		}
	}

	private bool HasActiveGroups => GroupSections is { Length: > 0 };

	private void RebuildGroupMetrics() {
		FileEntryGroupSection[] sections = GroupSections;
		if (sections is null || sections.Length == 0) {
			groupMetrics = [];
			groupedTotalBodyHeight = Math.Max(0.0, ItemCount * RowHeight);
			return;
		}

		double rh = RowHeight;
		DetailsGroupMetric[] metrics = new DetailsGroupMetric[sections.Length];
		double curY = 0.0;
		for (int i = 0; i < sections.Length; i++) {
			ref readonly FileEntryGroupSection sec = ref sections[i];
			double hdrTop = curY;
			double hdrBottom = hdrTop + ExplorerGroupHeaderRenderer.GroupHeaderHeight;
			double rowsTop = hdrBottom;
			double rowsHeight = sec.IsCollapsed ? 0.0 : (sec.Count * rh);
			double rowsBottom = rowsTop + rowsHeight;
			metrics[i] = new DetailsGroupMetric(
				GroupIndex: i,
				HeaderTop: hdrTop,
				HeaderBottom: hdrBottom,
				RowsTop: rowsTop,
				RowsBottom: rowsBottom,
				StartIndex: sec.StartIndex,
				Count: sec.Count,
				IsCollapsed: sec.IsCollapsed
			);
			curY = rowsBottom + (sec.IsCollapsed ? 2.0 : 6.0);
		}
		groupMetrics = metrics;
		groupedTotalBodyHeight = Math.Max(0.0, curY);
	}

	private bool TryGetRowDocumentTop(int rowIndex, out double docTop) {
		int total = ItemCount;
		if ((uint)rowIndex >= (uint)total) {
			docTop = 0.0;
			return false;
		}

		double rh = RowHeight;
		if (!HasActiveGroups || groupMetrics.Length == 0) {
			docTop = rowIndex * rh;
			return true;
		}

		int lo = 0;
		int hi = groupMetrics.Length - 1;
		while (lo <= hi) {
			int mid = (lo + hi) >> 1;
			ref readonly DetailsGroupMetric gm = ref groupMetrics[mid];
			if (rowIndex < gm.StartIndex) {
				hi = mid - 1;
			} else if (rowIndex >= gm.StartIndex + gm.Count) {
				lo = mid + 1;
			} else {
				if (gm.IsCollapsed) {
					docTop = gm.HeaderTop;
					return false;
				}
				docTop = gm.RowsTop + ((rowIndex - gm.StartIndex) * rh);
				return true;
			}
		}

		docTop = rowIndex * rh;
		return true;
	}

	private void HitTestBodyDocumentY(double docY, out int hitRowIndex, out int hitGroupIndex) {
		hitRowIndex = -1;
		hitGroupIndex = -1;
		if (docY < 0.0 || ItemCount == 0) {
			return;
		}

		double rh = RowHeight;
		if (!HasActiveGroups || groupMetrics.Length == 0) {
			int idx = (int)Math.Floor(docY / rh);
			if ((uint)idx < (uint)ItemCount) {
				hitRowIndex = idx;
			}
			return;
		}

		for (int i = FindFirstVisibleDetailsGroupIndex(docY); i < groupMetrics.Length; i++) {
			ref readonly DetailsGroupMetric gm = ref groupMetrics[i];
			if (docY < gm.HeaderTop) {
				return;
			}
			if (docY < gm.HeaderBottom) {
				hitGroupIndex = i;
				return;
			}
			if (!gm.IsCollapsed && docY < gm.RowsBottom) {
				int localIdx = (int)Math.Floor((docY - gm.RowsTop) / rh);
				if ((uint)localIdx < (uint)gm.Count) {
					hitRowIndex = gm.StartIndex + localIdx;
				}
				return;
			}
		}
	}

	private void RecomputeMaxEntryBytes() {
		FileEntry[] items = Entries;
		if (items is null || items.Length == 0) {
			cachedMaxEntryBytes = 0;
			return;
		}

		long maxVal = 0;
		bool checkDirCache = FolderSizeService.Instance.CachedCount > 0;
		for (int i = 0; i < items.Length; i++) {
			ref readonly FileEntry entry = ref items[i];
			long b = -1;
			if (entry.Kind == FileEntryKind.Directory) {
				if (checkDirCache && FolderSizeService.Instance.TryGetCachedMetrics(entry.FullPath, out FolderSizeMetrics m)) {
					b = m.TotalBytes;
				}
			} else {
				b = entry.SizeBytes;
			}
			if (b > maxVal) {
				maxVal = b;
			}
		}
		cachedMaxEntryBytes = maxVal;
	}

	private static void OnRowFontSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is ExplorerDetailsView view) {
			view.RebuildGroupMetrics();
			view.UpdateScrollMetrics();
			view.InvalidateVisual();
		}
	}

	private static void OnColumnLayoutChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is not ExplorerDetailsView view) {
			return;
		}
		if (e.OldValue is DetailsColumnLayout oldLayout) {
			oldLayout.LayoutChanged -= view.OnLayoutOrSelectionChanged;
		}
		if (e.NewValue is DetailsColumnLayout newLayout) {
			newLayout.LayoutChanged += view.OnLayoutOrSelectionChanged;
			newLayout.EnsureRowNumberWidthForCount(view.Entries?.Length ?? 0, view.RowFontSize);
		}
		view.UpdateScrollMetrics();
		view.InvalidateVisual();
	}

	private static void OnSelectionModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is not ExplorerDetailsView view) {
			return;
		}
		if (e.OldValue is FileSelectionModel oldSel) {
			oldSel.SelectionChanged -= view.OnLayoutOrSelectionChanged;
		}
		if (e.NewValue is FileSelectionModel newSel) {
			newSel.SelectionChanged += view.OnLayoutOrSelectionChanged;
		}
		view.InvalidateVisual();
	}

	private void OnLayoutOrSelectionChanged() {
		UpdateScrollMetrics();
		InvalidateVisual();
		ViewportOrLayoutChanged?.Invoke();
	}

	public bool TryGetNameCellTextBounds(int rowIndex, out Rect textBounds) {
		textBounds = default;
		FileEntry[] items = Entries;
		IReadOnlyList<DetailsColumnDefinition> cols = ColumnLayout?.VisibleColumns ?? [];
		if (items is null || (uint)rowIndex >= (uint)items.Length || cols.Count == 0) {
			return false;
		}

		double rh = RowHeight;
		if (!TryGetRowDocumentTop(rowIndex, out double docTop)) {
			return false;
		}
		double rowY = HeaderHeight + docTop - VerticalOffset;
		double colX = -HorizontalOffset;

		for (int i = 0; i < cols.Count; i++) {
			DetailsColumnDefinition col = cols[i];
			if (col.Kind == DetailsColumnKind.Name) {
				double branchIndent = (uint)rowIndex < (uint)items.Length ? GetBranchNameIndent(in items[rowIndex]) : 0.0;
				double textLeft = colX + CellHorizontalPadding + branchIndent + RowIconSize + 8.0;
				double textRight = colX + col.Width - CellHorizontalPadding;
				double width = Math.Max(64.0, textRight - textLeft);
				textBounds = new Rect(textLeft, rowY, width, rh);
				return true;
			}
			colX += col.Width;
		}

		return false;
	}

	public void ScrollToTop() => SetVerticalOffset(0.0);

	public (double Horizontal, double Vertical) GetScrollOffsets() => (HorizontalOffset, VerticalOffset);

	public void SetScrollOffsets(double horizontal, double vertical) {
		SetHorizontalOffset(horizontal);
		SetVerticalOffset(vertical);
	}

	public void ScrollRowIntoView(int rowIndex) {
		FileEntry[] items = Entries;
		if (items is null || (uint)rowIndex >= (uint)items.Length) {
			return;
		}

		double rh = RowHeight;
		double bodyHeight = Math.Max(0.0, viewport.Height);
		if (bodyHeight <= 0) {
			return;
		}

		if (HasActiveGroups && !TryGetRowDocumentTop(rowIndex, out _)) {
			FileEntryGroupSection[] secs = GroupSections;
			for (int i = 0; i < secs.Length; i++) {
				if (rowIndex >= secs[i].StartIndex && rowIndex < secs[i].EndIndexExclusive && secs[i].IsCollapsed) {
					GroupToggleCollapseRequested?.Invoke(secs[i].Key);
					break;
				}
			}
		}

		if (!TryGetRowDocumentTop(rowIndex, out double rowTop)) {
			return;
		}
		double rowBottom = rowTop + rh;
		if (rowTop < VerticalOffset) {
			SetVerticalOffset(rowTop);
		} else if (rowBottom > VerticalOffset + bodyHeight) {
			SetVerticalOffset(rowBottom - bodyHeight);
		}
	}

	protected override Size MeasureOverride(Size availableSize) {
		double w = double.IsInfinity(availableSize.Width) ? 800.0 : availableSize.Width;
		double h = double.IsInfinity(availableSize.Height) ? 500.0 : availableSize.Height;
		UpdateViewportAndExtent(new Size(w, h));
		return new Size(w, h);
	}

	protected override Size ArrangeOverride(Size finalSize) {
		UpdateViewportAndExtent(finalSize);
		return finalSize;
	}

	private void UpdateScrollMetrics() => UpdateViewportAndExtent(RenderSize);

	private void UpdateViewportAndExtent(Size controlSize) {
		double bodyHeight = Math.Max(0.0, controlSize.Height - HeaderHeight);
		double totalRowsHeight = HasActiveGroups && groupMetrics.Length > 0
			? groupedTotalBodyHeight
			: Math.Max(0.0, ItemCount * RowHeight);
		double totalColsWidth = ColumnLayout?.TotalVisibleWidth ?? 0.0;

		Size newViewport = new(Math.Max(0.0, controlSize.Width), bodyHeight);
		Size newExtent = new(Math.Max(newViewport.Width, totalColsWidth), totalRowsHeight);

		bool changed = newViewport != viewport || newExtent != extent;
		viewport = newViewport;
		extent = newExtent;

		double maxV = Math.Max(0.0, extent.Height - viewport.Height);
		if (VerticalOffset > maxV) {
			VerticalOffset = maxV;
			changed = true;
		}

		double maxH = Math.Max(0.0, extent.Width - viewport.Width);
		if (HorizontalOffset > maxH) {
			HorizontalOffset = maxH;
			changed = true;
		}

		if (changed) {
			ScrollOwner?.InvalidateScrollInfo();
			ViewportOrLayoutChanged?.Invoke();
		}
	}

	protected override void OnRender(DrawingContext dc) {
		DetailsPaletteBrushes brushes = EnsurePaletteBrushes();
		Rect fullRect = new(RenderSize);
		if (fullRect.Width <= 0 || fullRect.Height <= 0) {
			return;
		}

		dc.DrawRectangle(brushes.Surface, null, fullRect);

		DetailsColumnLayout? layout = ColumnLayout;
		IReadOnlyList<DetailsColumnDefinition> cols = layout?.VisibleColumns ?? [];
		FileEntry[] items = Entries ?? [];
		FileSelectionModel? sel = SelectionModel;
		double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
		double bodyHeight = Math.Max(0.0, fullRect.Height - HeaderHeight);

		// ==================== 1. 行内容区（严格裁剪在 HeaderHeight 下方） ====================
		if (bodyHeight > 0) {
			Rect bodyClipRect = new(0.0, HeaderHeight, fullRect.Width, bodyHeight);
			dc.PushClip(new RectangleGeometry(bodyClipRect));

			if (items.Length == 0) {
				DrawEmptyOrErrorOverlay(dc, brushes, bodyClipRect, pixelsPerDip);
			} else {
				double rh = RowHeight;
				double totalVisibleColsWidth = layout?.TotalVisibleWidth ?? 0.0;
				double rowDocRight = cols.Count > 0 && totalVisibleColsWidth > 0.0 ? totalVisibleColsWidth : fullRect.Width;
				double highlightDocLeft = GetRowHighlightDocumentLeft(cols, rowDocRight);
				double highlightWidth = Math.Max(0.0, rowDocRight - highlightDocLeft);
				double horizontalGridLineEndX = cols.Count > 0
					? Math.Min(fullRect.Width, Math.Max(0.0, Math.Floor(totalVisibleColsWidth - HorizontalOffset)))
					: 0.0;
				bool hasFocus = IsKeyboardFocusWithin;
				double primaryFontSize = Math.Max(12, RowFontSize);
				const double metaFontSize = 12.0;
				AppSettingsModel settings = AppSettingsService.Instance.Model;
				bool isDarkSurface = ThemeManager.Instance.IsDark;
				bool applyListColorFilter = settings.EnableColorFilters && settings.ApplyColorFilterToFileList;
				bool showAlternatingRows = settings.ShowAlternatingRowColors;
				DetailsGridLinesMode gridLinesMode = settings.DetailsGridLines;
				bool drawHorizontalGridLines = gridLinesMode is DetailsGridLinesMode.Horizontal or DetailsGridLinesMode.Both;
				bool drawVerticalGridLines = gridLinesMode is DetailsGridLinesMode.Vertical or DetailsGridLinesMode.Both;
				DateTime nowLocal = DateTime.Now;

				void DrawVerticalGridLinesBand(double bandTop, double bandBottom) {
					if (!drawVerticalGridLines || bandBottom <= bandTop || cols.Count == 0) {
						return;
					}
					double gx = -HorizontalOffset;
					for (int c = 0; c < cols.Count; c++) {
						gx += cols[c].Width;
						if (gx < 0.0) {
							continue;
						}
						if (gx > fullRect.Width) {
							break;
						}
						double lineX = Math.Floor(gx) - 0.5;
						dc.DrawLine(brushes.GridLinePen, new Point(lineX, bandTop), new Point(lineX, bandBottom));
					}
				}

				void DrawSingleRowAt(int rowIndex, double rowY) {
					ref readonly FileEntry entry = ref items[rowIndex];
					Rect zebraRect = new(-HorizontalOffset, rowY, rowDocRight, rh);
					double highlightScreenLeft = highlightDocLeft - HorizontalOffset;
					Rect highlightRect = new(highlightScreenLeft, rowY, highlightWidth, rh);

					bool isSelected = sel is not null && sel.IsSelected(rowIndex);
					bool isFocused = sel is not null && sel.FocusedIndex == rowIndex;
					bool isHovered = rowIndex == hoverRowIndex;
					bool isDropRow = isDropViewportActive && rowIndex == dropTargetRowIndex;
					bool isPendingCut = ExplorerClipboardService.Instance.IsPendingCut(entry.FullPath);

					ResolvedColorFilterStyle rowColorStyle = applyListColorFilter
						? FileNameColorFilterService.Instance.ResolveEntryStyle(in entry, settings, isDarkSurface, nowLocal)
						: ResolvedColorFilterStyle.None;

					if (showAlternatingRows && (rowIndex & 1) == 1) {
						dc.DrawRectangle(brushes.RowAlternate, null, zebraRect);
					}

					if (highlightWidth > 0.0) {
						if (isDropRow) {
							dc.DrawRectangle(brushes.DropTargetFill, null, highlightRect);
						} else if (isSelected) {
							dc.DrawRectangle(hasFocus ? brushes.RowSelected : brushes.RowSelectedInactive, null, highlightRect);
						} else if (isHovered) {
							dc.DrawRectangle(brushes.RowHover, null, highlightRect);
						}
					}

					if (drawHorizontalGridLines && horizontalGridLineEndX > 0.0) {
						double lineY = Math.Floor(rowY + rh) - 0.5;
						dc.DrawLine(brushes.GridLinePen, new Point(0.0, lineY), new Point(horizontalGridLineEndX, lineY));
					}

					if (highlightWidth > 1.0) {
						double snappedLeft = Math.Floor(highlightScreenLeft);
						double snappedRight = Math.Floor(highlightScreenLeft + highlightWidth);
						if (isDropRow && snappedRight - snappedLeft > 2.0) {
							Rect dropOutline = new(snappedLeft + 1.0, rowY + 1.0, snappedRight - snappedLeft - 2.0, Math.Max(1.0, rh - 2.0));
							dc.DrawRoundedRectangle(null, brushes.DropTargetPen, dropOutline, 3.0, 3.0);
						} else if (hasFocus && isFocused && snappedRight - snappedLeft > 1.0) {
							Rect focusRect = new(snappedLeft + 0.5, rowY + 0.5, snappedRight - snappedLeft - 1.0, Math.Max(1.0, rh - 1.0));
							dc.DrawRectangle(null, brushes.FocusOutlinePen, focusRect);
						}
					}

					if (isPendingCut) {
						dc.PushOpacity(0.45);
					}

					double colX = -HorizontalOffset;
					for (int c = 0; c < cols.Count; c++) {
						DetailsColumnDefinition col = cols[c];
						double colW = col.Width;
						if (colX + colW >= 0 && colX <= fullRect.Width) {
							Rect cellRect = new(colX, rowY, colW, rh);
							DrawCell(dc, brushes, in entry, rowIndex, col, cellRect, settings, in rowColorStyle, primaryFontSize, metaFontSize, pixelsPerDip);
						}
						colX += colW;
					}

					if (isPendingCut) {
						dc.Pop();
					}
				}

				if (!HasActiveGroups || groupMetrics.Length == 0) {
					int firstRow = Math.Max(0, (int)Math.Floor(VerticalOffset / rh));
					int lastRow = Math.Min(items.Length - 1, (int)Math.Ceiling((VerticalOffset + bodyHeight) / rh));
					for (int rowIndex = firstRow; rowIndex <= lastRow; rowIndex++) {
						double rowY = HeaderHeight + (rowIndex * rh) - VerticalOffset;
						DrawSingleRowAt(rowIndex, rowY);
					}
					DrawVerticalGridLinesBand(HeaderHeight, fullRect.Height);
				} else {
					FileEntryGroupSection[] sections = GroupSections;
					double viewDocTop = VerticalOffset;
					double viewDocBottom = VerticalOffset + bodyHeight;
					int startGroup = FindFirstVisibleDetailsGroupIndex(viewDocTop);

					for (int g = startGroup; g < groupMetrics.Length && g < sections.Length; g++) {
						ref readonly DetailsGroupMetric gm = ref groupMetrics[g];
						if (gm.RowsBottom < viewDocTop && gm.HeaderBottom < viewDocTop) {
							continue;
						}
						if (gm.HeaderTop > viewDocBottom) {
							break;
						}

						if (gm.HeaderBottom >= viewDocTop && gm.HeaderTop <= viewDocBottom) {
							Rect hdrRect = new(
								0.0,
								HeaderHeight + gm.HeaderTop - VerticalOffset,
								fullRect.Width,
								ExplorerGroupHeaderRenderer.GroupHeaderHeight
							);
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
								brushes.HeaderDividerPen,
								pixelsPerDip
							);
						}

						if (!gm.IsCollapsed && gm.Count > 0 && gm.RowsBottom >= viewDocTop && gm.RowsTop <= viewDocBottom) {
							int firstLocal = Math.Max(0, (int)Math.Floor((viewDocTop - gm.RowsTop) / rh));
							int lastLocal = Math.Min(gm.Count - 1, (int)Math.Ceiling((viewDocBottom - gm.RowsTop) / rh));
							for (int local = firstLocal; local <= lastLocal; local++) {
								int entryIdx = gm.StartIndex + local;
								if ((uint)entryIdx < (uint)items.Length) {
									double rowY = HeaderHeight + gm.RowsTop + (local * rh) - VerticalOffset;
									DrawSingleRowAt(entryIdx, rowY);
								}
							}
							double groupVisTop = Math.Max(HeaderHeight, HeaderHeight + gm.RowsTop - VerticalOffset);
							double groupVisBottom = Math.Min(fullRect.Height, HeaderHeight + gm.RowsBottom - VerticalOffset);
							DrawVerticalGridLinesBand(groupVisTop, groupVisBottom);
						}
					}
				}
			}

			// 虚线框选浮层矩形
			if (isMarqueeDragging) {
				Rect marqueeRect = GetCurrentMarqueeScreenRect();
				if (marqueeRect.Width > 1.0 && marqueeRect.Height > 1.0) {
					dc.DrawRectangle(brushes.MarqueeFill, brushes.MarqueeBorderPen, marqueeRect);
				}
			}

			// 整个当前目录作为 OLE 拖入目标时的内描边高亮
			if (isDropViewportActive && dropTargetRowIndex < 0) {
				Rect viewportDropRect = new(1.0, HeaderHeight + 1.0, Math.Max(1.0, fullRect.Width - 2.0), Math.Max(1.0, bodyHeight - 2.0));
				dc.DrawRoundedRectangle(null, brushes.DropTargetPen, viewportDropRect, 3.0, 3.0);
			}

			dc.Pop();
		}

		// ==================== 2. 顶部固定列头条 ====================
		DrawColumnHeaderStrip(dc, brushes, cols, fullRect.Width, pixelsPerDip);
	}

	private void DrawCell(
		DrawingContext dc,
		DetailsPaletteBrushes brushes,
		in FileEntry entry,
		int rowIndex,
		DetailsColumnDefinition col,
		Rect cellRect,
		AppSettingsModel settings,
		in ResolvedColorFilterStyle rowColorStyle,
		double primaryFontSize,
		double metaFontSize,
		double pixelsPerDip
	) {
		Brush secondaryColBrush = brushes.TextSecondary;

		switch (col.Kind) {
			case DetailsColumnKind.RowNumber: {
				string numText = (rowIndex + 1).ToString(CultureInfo.InvariantCulture);
				DrawAlignedSingleLineText(
					dc,
					numText,
					cachedTypeface,
					metaFontSize,
					brushes.TextMuted,
					cellRect,
					rightAligned: true,
					pixelsPerDip
				);
				break;
			}

			case DetailsColumnKind.Name: {
				double branchIndent = GetBranchNameIndent(in entry);
				if (branchIndent > 0.0) {
					double maxTickX = cellRect.Right - CellHorizontalPadding - RowIconSize - 4.0;
					int stepCount = (int)Math.Round(branchIndent / 14.0);
					for (int d = 0; d < stepCount; d++) {
						double tickX = Math.Floor(cellRect.X + CellHorizontalPadding + (d * 14.0) + 5.0) + 0.5;
						if (tickX < maxTickX) {
							dc.DrawLine(brushes.HeaderDividerPen, new Point(tickX, cellRect.Y), new Point(tickX, cellRect.Bottom));
						}
					}
				}
				double x = cellRect.X + CellHorizontalPadding + branchIndent;
				double iconY = cellRect.Y + ((cellRect.Height - RowIconSize) * 0.5);
				Rect iconRect = new(x, iconY, RowIconSize, RowIconSize);

				FileIconVisual visual = FileIconService.Instance.ResolveVisual(in entry, autoQueueNativeIcon: true);
				if (entry.IsHidden) {
					dc.PushOpacity(0.58);
				}

				if (visual.NativeIcon is not null) {
					dc.DrawImage(visual.NativeIcon, iconRect);
				} else {
					Brush iconBrush = visual.CustomFallbackBrush ?? brushes.GetIconTintBrush(visual.TintKind);
					IconLibrary.Draw(dc, visual.FallbackIcon, iconBrush, iconRect);
				}

				double textLeft = x + RowIconSize + 8.0;
				double availWidth = cellRect.Right - CellHorizontalPadding - textLeft;
				if (availWidth > 6.0 && rowIndex != EditingRowIndex) {
					Brush nameBrush = rowColorStyle.ForegroundBrush
						?? (entry.IsOverlongPath ? brushes.DangerText : brushes.TextPrimary);
					Typeface nameTypeface = (rowColorStyle.IsBold || (!rowColorStyle.IsMatched && entry.IsOverlongPath))
						? cachedSemiBoldTypeface
						: cachedTypeface;

					GitRepositorySnapshot? gitSnap = GitSnapshot;
					GitEntryBadgeKind gitBadge = GitEntryBadgeKind.None;
					bool hasGitBadge = gitSnap is not null
						&& gitSnap.IsRepository
						&& gitSnap.TryGetBadge(entry.FullPath, out gitBadge);
					double reservedGitWidth = (hasGitBadge && availWidth > 36.0) ? 18.0 : 0.0;
					double maxNameWidth = Math.Max(6.0, availWidth - reservedGitWidth);

					FormattedText ft = new(
						entry.Name,
						CultureInfo.CurrentUICulture,
						FlowDirection.LeftToRight,
						nameTypeface,
						primaryFontSize,
						nameBrush,
						pixelsPerDip
					) {
						MaxTextWidth = maxNameWidth,
						MaxTextHeight = cellRect.Height,
						MaxLineCount = 1,
						Trimming = TextTrimming.CharacterEllipsis,
					};

					double textY = cellRect.Y + ((cellRect.Height - ft.Height) * 0.5);

					if (rowColorStyle.BackgroundBrush is SolidColorBrush bgBrush) {
						double actualW = Math.Min(maxNameWidth, ft.WidthIncludingTrailingWhitespace);
						Rect pillRect = new(textLeft - 5.0, textY - 1.0, Math.Max(8.0, actualW + 10.0), ft.Height + 2.0);
						dc.DrawRoundedRectangle(bgBrush, null, pillRect, 3.5, 3.5);
					}

					Point nameOrigin = new(textLeft, textY);
					if (typeAhead.IsActive && typeAhead.HasMatch && typeAhead.MatchedIndex == rowIndex) {
						TextHighlightRenderer.DrawFormattedTextWithHighlight(
							dc,
							ft,
							nameOrigin,
							entry.Name.Length,
							typeAhead.MatchedSpan,
							brushes.HighlightStrongBg,
							brushes.HighlightStrongText
						);
					} else if (!highlightMatcher.IsEmpty) {
						highlightMatcher.CollectHighlightSpans(entry.Name.AsSpan(), highlightSpanBuffer);
						if (highlightSpanBuffer.Count > 0) {
							bool isSelectedRow = SelectionModel?.IsSelected(rowIndex) ?? false;
							TextHighlightRenderer.DrawFormattedTextWithHighlights(
								dc,
								ft,
								nameOrigin,
								entry.Name.Length,
								highlightSpanBuffer,
								isSelectedRow ? brushes.HighlightStrongBg : brushes.HighlightSoftBg,
								isSelectedRow ? brushes.HighlightStrongText : brushes.HighlightSoftText
							);
						} else {
							dc.DrawText(ft, nameOrigin);
						}
					} else {
						dc.DrawText(ft, nameOrigin);
					}

					if (reservedGitWidth > 0.0) {
						(string badgeSymbol, Brush badgeBrush) = gitBadge switch {
							GitEntryBadgeKind.Modified => ("M", brushes.GitModified),
							GitEntryBadgeKind.Added => ("+", brushes.GitAdded),
							GitEntryBadgeKind.Deleted => ("D", brushes.GitDeleted),
							GitEntryBadgeKind.Conflicted => ("!", brushes.GitDeleted),
							_ => ("?", brushes.GitUntracked),
						};

						FormattedText badgeFt = new(
							badgeSymbol,
							CultureInfo.InvariantCulture,
							FlowDirection.LeftToRight,
							CachedMonoTypeface,
							metaFontSize,
							badgeBrush,
							pixelsPerDip
						);
						double badgeX = cellRect.Right - CellHorizontalPadding - badgeFt.WidthIncludingTrailingWhitespace;
						double badgeY = cellRect.Y + ((cellRect.Height - badgeFt.Height) * 0.5);
						dc.DrawText(badgeFt, new Point(badgeX, badgeY));
					}
				}

				if (entry.IsHidden) {
					dc.Pop();
				}
				break;
			}

			case DetailsColumnKind.Type: {
				string typeDesc = FileIconService.Instance.GetTypeDescription(in entry);
				DrawAlignedSingleLineText(
					dc,
					typeDesc,
					cachedTypeface,
					metaFontSize,
					secondaryColBrush,
					cellRect,
					rightAligned: false,
					pixelsPerDip
				);
				break;
			}

			case DetailsColumnKind.Size: {
				DrawSizeCell(dc, brushes, in entry, cellRect, secondaryColBrush, metaFontSize, pixelsPerDip);
				break;
			}

			case DetailsColumnKind.DriveFreeSpace: {
				if (entry.Kind == FileEntryKind.Drive) {
					string? freeText = entry.IsDriveSpaceUnchecked
						? "未检查"
						: (entry.IsDriveOnline && entry.DriveFreeBytes >= 0 ? FileFormatHelper.FormatSize(entry.DriveFreeBytes) : null);
					if (!string.IsNullOrEmpty(freeText)) {
						DrawAlignedSingleLineText(
							dc,
							freeText,
							cachedTypeface,
							metaFontSize,
							entry.IsDriveSpaceUnchecked ? brushes.TextMuted : brushes.TextSecondary,
							cellRect,
							rightAligned: true,
							pixelsPerDip
						);
					}
				}
				break;
			}

			case DetailsColumnKind.DriveUsageBar: {
				if (entry.Kind == FileEntryKind.Drive && entry.IsDriveSpaceUnchecked) {
					DrawAlignedSingleLineText(
						dc,
						"未检查",
						cachedTypeface,
						metaFontSize,
						brushes.TextMuted,
						cellRect,
						rightAligned: false,
						pixelsPerDip
					);
				} else if (entry.Kind == FileEntryKind.Drive && entry.IsDriveOnline && entry.SizeBytes > 0) {
					DrawDriveCapacityBar(dc, brushes, entry.DriveUsedRatio, cellRect, metaFontSize, pixelsPerDip);
				} else if (entry.Kind == FileEntryKind.Drive && !entry.IsDriveOnline) {
					DrawAlignedSingleLineText(
						dc,
						"未连接",
						cachedTypeface,
						metaFontSize,
						brushes.WarningIcon,
						cellRect,
						rightAligned: false,
						pixelsPerDip
					);
				}
				break;
			}

			case DetailsColumnKind.DriveUsedSpace: {
				if (entry.Kind == FileEntryKind.Drive) {
					string? usedText = entry.IsDriveSpaceUnchecked
						? "未检查"
						: (entry.DriveUsedBytes >= 0 ? FileFormatHelper.FormatSize(entry.DriveUsedBytes) : null);
					if (!string.IsNullOrEmpty(usedText)) {
						DrawAlignedSingleLineText(
							dc,
							usedText,
							cachedTypeface,
							metaFontSize,
							entry.IsDriveSpaceUnchecked ? brushes.TextMuted : brushes.TextSecondary,
							cellRect,
							rightAligned: true,
							pixelsPerDip
						);
					}
				}
				break;
			}

			case DetailsColumnKind.DriveUsedPercent: {
				if (entry.Kind == FileEntryKind.Drive && entry.IsDriveOnline && entry.SizeBytes > 0 && entry.DriveFreeBytes >= 0) {
					string pctText = $"{entry.DriveUsedRatio * 100.0:0.#}%";
					DrawAlignedSingleLineText(
						dc,
						pctText,
						cachedTypeface,
						metaFontSize,
						entry.DriveUsedRatio >= 0.90 ? brushes.WarningIcon : brushes.TextSecondary,
						cellRect,
						rightAligned: true,
						pixelsPerDip
					);
				}
				break;
			}

			case DetailsColumnKind.DriveFileSystem: {
				if (entry.Kind == FileEntryKind.Drive && !string.IsNullOrEmpty(entry.DriveFormat)) {
					DrawAlignedSingleLineText(
						dc,
						entry.DriveFormat,
						cachedTypeface,
						metaFontSize,
						brushes.TextSecondary,
						cellRect,
						rightAligned: false,
						pixelsPerDip
					);
				}
				break;
			}

			case DetailsColumnKind.DriveVolumeSerial: {
				if (entry.Kind == FileEntryKind.Drive && !string.IsNullOrEmpty(entry.DriveVolumeSerial)) {
					DrawAlignedSingleLineText(
						dc,
						entry.DriveVolumeSerial,
						CachedMonoTypeface,
						metaFontSize,
						brushes.TextSecondary,
						cellRect,
						rightAligned: false,
						pixelsPerDip
					);
				}
				break;
			}

			case DetailsColumnKind.DriveClusterSize: {
				if (entry.Kind == FileEntryKind.Drive && entry.DriveClusterSizeBytes > 0) {
					DrawAlignedSingleLineText(
						dc,
						FormatDriveClusterSize(entry.DriveClusterSizeBytes),
						cachedTypeface,
						metaFontSize,
						brushes.TextSecondary,
						cellRect,
						rightAligned: true,
						pixelsPerDip
					);
				}
				break;
			}

			case DetailsColumnKind.ModifiedTime: {
				string modText = FileFormatHelper.FormatDateTime(entry.ModifiedTime);
				if (modText.Length > 0) {
					DrawAlignedSingleLineText(
						dc,
						modText,
						cachedTypeface,
						metaFontSize,
						secondaryColBrush,
						cellRect,
						rightAligned: false,
						pixelsPerDip
					);
				}
				break;
			}

			case DetailsColumnKind.CreatedTime: {
				string createdText = FileFormatHelper.FormatDateTime(entry.CreatedTime);
				if (createdText.Length > 0) {
					DrawAlignedSingleLineText(
						dc,
						createdText,
						cachedTypeface,
						metaFontSize,
						secondaryColBrush,
						cellRect,
						rightAligned: false,
						pixelsPerDip
					);
				}
				break;
			}

			case DetailsColumnKind.ParentPath: {
				string relDir = FormatParentDirectoryForDisplay(entry.FullPath, SearchBaseDirectoryPath);
				if (relDir.Length > 0) {
					bool hasDotSlashPrefix = relDir.StartsWith("./", StringComparison.Ordinal);
					DrawAlignedSingleLineText(
						dc,
						relDir,
						cachedTypeface,
						metaFontSize,
						secondaryColBrush,
						cellRect,
						rightAligned: false,
						pixelsPerDip,
						mutedPrefixLength: hasDotSlashPrefix ? 2 : 0,
						mutedPrefixBrush: hasDotSlashPrefix ? brushes.TextMuted : null
					);
				}
				break;
			}

			case DetailsColumnKind.ImageDimensions: {
				if (entry.Kind == FileEntryKind.File) {
					FileExtendedMetadata meta = FileExtendedMetadataService.Instance.QueryMetadata(
						in entry,
						needDimensions: true,
						needMediaInfo: false,
						needFileVersion: false
					);
					if (meta.DimensionsText.Length > 0) {
						DrawAlignedSingleLineText(
							dc,
							meta.DimensionsText,
							cachedTypeface,
							metaFontSize,
							secondaryColBrush,
							cellRect,
							rightAligned: false,
							pixelsPerDip
						);
					}
				}
				break;
			}

			case DetailsColumnKind.MediaInfo: {
				if (entry.Kind == FileEntryKind.File) {
					FileExtendedMetadata meta = FileExtendedMetadataService.Instance.QueryMetadata(
						in entry,
						needDimensions: false,
						needMediaInfo: true,
						needFileVersion: false
					);
					if (meta.MediaInfoText.Length > 0) {
						DrawAlignedSingleLineText(
							dc,
							meta.MediaInfoText,
							cachedTypeface,
							metaFontSize,
							secondaryColBrush,
							cellRect,
							rightAligned: false,
							pixelsPerDip
						);
					}
				}
				break;
			}

			case DetailsColumnKind.FileVersion: {
				if (entry.Kind == FileEntryKind.File) {
					FileExtendedMetadata meta = FileExtendedMetadataService.Instance.QueryMetadata(
						in entry,
						needDimensions: false,
						needMediaInfo: false,
						needFileVersion: true
					);
					if (meta.FileVersionText.Length > 0) {
						DrawAlignedSingleLineText(
							dc,
							meta.FileVersionText,
							cachedTypeface,
							metaFontSize,
							secondaryColBrush,
							cellRect,
							rightAligned: false,
							pixelsPerDip
						);
					}
				}
				break;
			}

			case DetailsColumnKind.FileHash: {
				if (entry.Kind == FileEntryKind.File) {
					FileHashAlgorithm algo = AppSettingsService.Instance.Model.PreferredHashAlgorithm;
					string? hashHex = FileExtendedMetadataService.Instance.GetCachedHash(in entry, algo, out bool isHashing);
					if (isHashing) {
						DrawAlignedSingleLineText(
							dc,
							"计算中...",
							cachedTypeface,
							metaFontSize,
							brushes.Accent,
							cellRect,
							rightAligned: false,
							pixelsPerDip
						);
					} else if (!string.IsNullOrEmpty(hashHex)) {
						DrawAlignedSingleLineText(
							dc,
							hashHex,
							CachedMonoTypeface,
							metaFontSize,
							secondaryColBrush,
							cellRect,
							rightAligned: false,
							pixelsPerDip
						);
					} else {
						DrawAlignedSingleLineText(
							dc,
							"—",
							cachedTypeface,
							metaFontSize,
							brushes.TextMuted,
							cellRect,
							rightAligned: false,
							pixelsPerDip
						);
					}
				}
				break;
			}

			case DetailsColumnKind.PluginInfo: {
				string? pluginVal = PluginManagerService.Instance.QueryOrQueueColumnValue(in entry, out bool isPluginPending);
				if (isPluginPending) {
					DrawAlignedSingleLineText(
						dc,
						"...",
						cachedTypeface,
						metaFontSize,
						brushes.TextMuted,
						cellRect,
						rightAligned: false,
						pixelsPerDip
					);
				} else if (!string.IsNullOrEmpty(pluginVal)) {
					DrawAlignedSingleLineText(
						dc,
						pluginVal,
						cachedTypeface,
						metaFontSize,
						secondaryColBrush,
						cellRect,
						rightAligned: false,
						pixelsPerDip
					);
				} else {
					DrawAlignedSingleLineText(
						dc,
						"—",
						cachedTypeface,
						metaFontSize,
						brushes.TextMuted,
						cellRect,
						rightAligned: false,
						pixelsPerDip
					);
				}
				break;
			}
		}
	}

	private static string FormatParentDirectoryForDisplay(string fullPath, string? searchBaseDir) {
		if (RecycleBinService.Instance.TryGetMetadata(fullPath, out RecycleBinEntryMetadata rbMeta)) {
			return rbMeta.OriginalDirectory;
		}
		if (!string.IsNullOrEmpty(searchBaseDir)) {
			string relParent = BranchPathHelper.FormatRelativeParent(fullPath, searchBaseDir, "/");
			return relParent.Length == 0 ? "./" : "./" + relParent;
		}
		if (ExplorerLocation.TryParseArchiveVirtualPath(fullPath, out _, out string innerPath)) {
			int slash = innerPath.LastIndexOf('/');
			string parentInner = slash > 0 ? innerPath[..slash] : string.Empty;
			return parentInner.Length == 0 ? "./" : "./" + parentInner;
		}

		return Path.GetDirectoryName(fullPath) ?? string.Empty;
	}

	private void DrawDriveCapacityBar(
		DrawingContext dc,
		DetailsPaletteBrushes brushes,
		double ratio,
		Rect cellRect,
		double fontSize,
		double pixelsPerDip
	) {
		const double pctTextSlot = 48.0;
		const double barHeight = 8.0;

		double barLeft = cellRect.X + CellHorizontalPadding;
		double barWidth = cellRect.Width - (CellHorizontalPadding * 2.0) - pctTextSlot;
		if (barWidth > 16.0) {
			double barY = cellRect.Y + ((cellRect.Height - barHeight) * 0.5);
			Rect trackRect = new(barLeft, barY, barWidth, barHeight);
			dc.DrawRoundedRectangle(brushes.CapacityTrack, null, trackRect, 4.0, 4.0);

			double fillW = Math.Max(0.0, barWidth * ratio);
			if (fillW >= 2.0) {
				Brush fillBrush = ratio >= 0.90
					? brushes.DangerText
					: (ratio >= 0.75 ? brushes.WarningIcon : brushes.Accent);
				dc.DrawRoundedRectangle(fillBrush, null, new Rect(barLeft, barY, fillW, barHeight), 4.0, 4.0);
			}
		}

		string pctString = $"{ratio * 100.0:F1}%";
		Rect textRect = new(Math.Max(cellRect.X, cellRect.Right - pctTextSlot - CellHorizontalPadding), cellRect.Y, pctTextSlot + CellHorizontalPadding, cellRect.Height);
		DrawAlignedSingleLineText(dc, pctString, cachedTypeface, fontSize, brushes.TextSecondary, textRect, rightAligned: true, pixelsPerDip);
	}

	private void DrawEmptyOrErrorOverlay(DrawingContext dc, DetailsPaletteBrushes brushes, Rect bodyRect, double pixelsPerDip) {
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
			MaxTextWidth = Math.Max(80.0, bodyRect.Width - 48.0),
			TextAlignment = TextAlignment.Center,
		};

		double x = (bodyRect.Width - ft.WidthIncludingTrailingWhitespace) * 0.5;
		double y = bodyRect.Y + Math.Max(24.0, (bodyRect.Height - ft.Height) * 0.36);
		dc.DrawText(ft, new Point(Math.Max(16.0, x), y));
	}

	private void DrawColumnHeaderStrip(
		DrawingContext dc,
		DetailsPaletteBrushes brushes,
		IReadOnlyList<DetailsColumnDefinition> cols,
		double controlWidth,
		double pixelsPerDip
	) {
		Rect headerStripRect = new(0.0, 0.0, controlWidth, HeaderHeight);
		dc.DrawRectangle(brushes.HeaderBackground, null, headerStripRect);

		double x = -HorizontalOffset;
		FileSortOptions sort = SortOptions;

		for (int i = 0; i < cols.Count; i++) {
			DetailsColumnDefinition col = cols[i];
			double w = col.Width;
			Rect colRect = new(x, 0.0, w, HeaderHeight);

			if (x + w >= 0 && x <= controlWidth) {
				if (i == hoverHeaderIndex && col.SortColumn is not null) {
					dc.DrawRectangle(brushes.RowHover, null, colRect);
				}

				bool isSortedCol = col.SortColumn is not null && col.SortColumn.Value == sort.Column;
				double rightReserve = isSortedCol ? 18.0 : 0.0;
				Rect labelRect = new(colRect.X, colRect.Y, Math.Max(0.0, colRect.Width - rightReserve), colRect.Height);

				DrawAlignedSingleLineText(
					dc,
					col.Header,
					cachedSemiBoldTypeface,
					12.0,
					isSortedCol ? brushes.TextPrimary : brushes.TextSecondary,
					labelRect,
					rightAligned: col.IsRightAligned,
					pixelsPerDip
				);

				if (isSortedCol && colRect.Width >= 32.0) {
					IconNameEnum sortChevron = sort.Ascending
						? IconNameEnum.ChevronUp_Regular
						: IconNameEnum.ChevronDown_Regular;
					Rect arrowRect = new(colRect.Right - 18.0, (HeaderHeight - 12.0) * 0.5, 12.0, 12.0);
					IconLibrary.Draw(dc, sortChevron, brushes.Accent, arrowRect);
				}

				double dividerX = Math.Floor(colRect.Right) - 0.5;
				dc.DrawLine(brushes.HeaderDividerPen, new Point(dividerX, 6.0), new Point(dividerX, HeaderHeight - 6.0));
			}

			x += w;
		}

		double bottomY = HeaderHeight - 0.5;
		dc.DrawLine(brushes.HeaderBottomBorderPen, new Point(0.0, bottomY), new Point(controlWidth, bottomY));

		if (isReorderingColumn && (uint)headerPressColIndex < (uint)cols.Count) {
			DetailsColumnDefinition draggingCol = cols[headerPressColIndex];
			double insertX = -HorizontalOffset;
			int clampedIns = Math.Clamp(reorderInsertVisIndex, 0, cols.Count);
			for (int i = 0; i < clampedIns; i++) {
				insertX += cols[i].Width;
			}
			if (insertX >= 0.0 && insertX <= controlWidth) {
				dc.DrawRectangle(brushes.Accent, null, new Rect(insertX - 1.0, 2.0, 2.0, HeaderHeight - 4.0));
			}

			double ghostW = Math.Clamp(draggingCol.Width, 64.0, 180.0);
			double ghostLeft = Math.Clamp(reorderGhostScreenX - (ghostW * 0.5), 2.0, Math.Max(2.0, controlWidth - ghostW - 2.0));
			Rect ghostRect = new(ghostLeft, 3.0, ghostW, HeaderHeight - 6.0);
			dc.PushOpacity(0.88);
			dc.DrawRoundedRectangle(brushes.RowSelected, brushes.DropTargetPen, ghostRect, 4.0, 4.0);
			DrawAlignedSingleLineText(
				dc,
				draggingCol.Header,
				cachedSemiBoldTypeface,
				12.0,
				brushes.TextPrimary,
				ghostRect,
				rightAligned: false,
				pixelsPerDip
			);
			dc.Pop();
		}
	}

	private void DrawAlignedSingleLineText(
		DrawingContext dc,
		string text,
		Typeface typeface,
		double fontSize,
		Brush foreground,
		Rect cellRect,
		bool rightAligned,
		double pixelsPerDip,
		int mutedPrefixLength = 0,
		Brush? mutedPrefixBrush = null
	) {
		double availWidth = cellRect.Width - (CellHorizontalPadding * 2.0);
		if (availWidth <= 4.0 || string.IsNullOrEmpty(text)) {
			return;
		}

		FormattedText ft = textLayoutCache.GetOrCreate(
			text,
			typeface,
			fontSize,
			foreground,
			availWidth,
			cellRect.Height,
			rightAligned,
			pixelsPerDip,
			mutedPrefixLength,
			mutedPrefixBrush
		);

		double x = cellRect.X + CellHorizontalPadding;
		double y = cellRect.Y + ((cellRect.Height - ft.Height) * 0.5);
		dc.DrawText(ft, new Point(x, y));
	}

	/// <summary>
	/// 有界双代帧间 FormattedText 排版缓存（UI 线程专用，O(1) 命中且无链表节点分配），
	/// 显著降低详情列表悬停切行与高刷滚动期间的文本排版 CPU 与 Gen0 GC 分配。
	/// </summary>
	internal sealed class DetailsTextLayoutCache {
		private const int GenerationCapacity = 384;

		private readonly record struct CacheKey(
			string Text,
			int FontSizeTenths,
			int AvailWidthPx,
			int CellHeightPx,
			int TypefaceId,
			int ForegroundId,
			int MutedPrefixBrushId,
			int MutedPrefixLength,
			bool RightAligned,
			int DpiHundredths
		);

		private Dictionary<CacheKey, FormattedText> currentGen = new(GenerationCapacity);
		private Dictionary<CacheKey, FormattedText> previousGen = [];

		public int CachedCount => currentGen.Count + previousGen.Count;

		public FormattedText GetOrCreate(
			string text,
			Typeface typeface,
			double fontSize,
			Brush foreground,
			double availWidth,
			double cellHeight,
			bool rightAligned,
			double pixelsPerDip,
			int mutedPrefixLength,
			Brush? mutedPrefixBrush
		) {
			int effectiveMutedLen = mutedPrefixLength > 0 && mutedPrefixBrush is not null && mutedPrefixLength <= text.Length
				? mutedPrefixLength
				: 0;

			CacheKey key = new(
				Text: text,
				FontSizeTenths: (int)Math.Round(fontSize * 10.0),
				AvailWidthPx: (int)Math.Round(availWidth),
				CellHeightPx: (int)Math.Round(cellHeight),
				TypefaceId: System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(typeface),
				ForegroundId: System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(foreground),
				MutedPrefixBrushId: effectiveMutedLen > 0 ? System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(mutedPrefixBrush!) : 0,
				MutedPrefixLength: effectiveMutedLen,
				RightAligned: rightAligned,
				DpiHundredths: (int)Math.Round(pixelsPerDip * 100.0)
			);

			if (currentGen.TryGetValue(key, out FormattedText? hit)) {
				return hit;
			}

			if (previousGen.TryGetValue(key, out FormattedText? promoted)) {
				RollGenerationIfNeeded();
				currentGen[key] = promoted;
				return promoted;
			}

			FormattedText ft = new(
				text,
				CultureInfo.CurrentUICulture,
				FlowDirection.LeftToRight,
				typeface,
				fontSize,
				foreground,
				pixelsPerDip
			) {
				MaxTextWidth = availWidth,
				MaxTextHeight = cellHeight,
				MaxLineCount = 1,
				Trimming = TextTrimming.CharacterEllipsis,
				TextAlignment = rightAligned ? TextAlignment.Right : TextAlignment.Left,
			};

			if (effectiveMutedLen > 0 && mutedPrefixBrush is not null) {
				ft.SetForegroundBrush(mutedPrefixBrush, 0, effectiveMutedLen);
			}

			RollGenerationIfNeeded();
			currentGen[key] = ft;
			return ft;
		}

		public void Clear() {
			currentGen.Clear();
			previousGen.Clear();
		}

		private void RollGenerationIfNeeded() {
			if (currentGen.Count >= GenerationCapacity) {
				previousGen = currentGen;
				currentGen = new Dictionary<CacheKey, FormattedText>(GenerationCapacity);
			}
		}
	}

	#region Mouse & Marquee Interaction

	protected override void OnMouseMove(MouseEventArgs e) {
		base.OnMouseMove(e);
		Point pos = e.GetPosition(this);

		if (isResizingColumn) {
			double delta = pos.X - resizeStartScreenX;
			ColumnLayout?.SetColumnWidth(resizingColumnKind, resizeInitialWidth + delta);
			return;
		}

		if (headerPressColIndex >= 0) {
			if (e.LeftButton != MouseButtonState.Pressed) {
				headerPressColIndex = -1;
				isReorderingColumn = false;
				reorderInsertVisIndex = -1;
				if (IsMouseCaptured) {
					ReleaseMouseCapture();
				}
				InvalidateVisual();
				return;
			}

			if (!isReorderingColumn && Math.Abs(pos.X - headerPressStartPoint.X) >= 8.0) {
				isReorderingColumn = true;
			}

			if (isReorderingColumn) {
				Cursor = Cursors.SizeAll;
				reorderGhostScreenX = pos.X;
				reorderInsertVisIndex = ComputeColumnReorderInsertIndex(pos.X);
				InvalidateVisual();
			}
			return;
		}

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
					pendingGutterCtrlToggleRow = -1;
					SelectionModel?.SetMarqueeSelecting(true);
				}
			}

			if (isMarqueeDragging) {
				marqueeCurrentScreen = pos;
				UpdateMarqueeSelectionFromScreenPoint(pos);
				UpdateAutoScrollTimer(pos);
				InvalidateVisual();
			}
			return;
		}

		// 更新鼠标指针（列头分隔线热区 SizeWE）与悬停高亮
		if (pos.Y <= HeaderHeight) {
			if (hoverRowIndex != -1 || hoverGroupIndex != -1) {
				hoverRowIndex = -1;
				hoverGroupIndex = -1;
				InvalidateVisual();
			}

			if (TryHitColumnDivider(pos.X, out _)) {
				Cursor = Cursors.SizeWE;
				if (hoverHeaderIndex != -1) {
					hoverHeaderIndex = -1;
					InvalidateVisual();
				}
			} else {
				Cursor = Cursors.Arrow;
				int hdrIdx = HitTestHeaderColumnIndex(pos.X);
				if (hdrIdx != hoverHeaderIndex) {
					hoverHeaderIndex = hdrIdx;
					InvalidateVisual();
				}
			}
			toolTipController.Hide();
			return;
		}

		Cursor = Cursors.Arrow;
		if (hoverHeaderIndex != -1) {
			hoverHeaderIndex = -1;
			InvalidateVisual();
		}

		double totalColsWidth = ColumnLayout?.TotalVisibleWidth ?? 0.0;
		bool isPastRightEdge = totalColsWidth > 0.0 && (pos.X + HorizontalOffset) > totalColsWidth;
		HitTestBodyDocumentY(pos.Y - HeaderHeight + VerticalOffset, out int rowIdx, out int grpIdx);
		if (isPastRightEdge) {
			rowIdx = -1;
		}
		if (rowIdx != hoverRowIndex || grpIdx != hoverGroupIndex) {
			hoverRowIndex = rowIdx;
			hoverGroupIndex = grpIdx;
			UpdateHoverTooltip(rowIdx, grpIdx, pos);
			InvalidateVisual();
		} else if (rowIdx >= 0 || grpIdx >= 0) {
			toolTipController.OnPointerMovedInCurrentItem(pos);
		}
	}

	private string? BuildRowTooltipText(int rowIdx, out object? itemKey) {
		FileEntry[] items = Entries;
		if (rowIdx < 0 || items is null || rowIdx >= items.Length) {
			itemKey = null;
			return null;
		}

		ref readonly FileEntry entry = ref items[rowIdx];
		itemKey = (rowIdx, entry.FullPath);
		if (entry.Kind == FileEntryKind.Directory) {
			if (FolderSizeService.Instance.TryGetCachedMetrics(entry.FullPath, out FolderSizeMetrics m)) {
				string prefix = m.IsPartialInProgress ? "正在计算: ~" : "大小: ";
				return $"{entry.Name}\n{prefix}{FileFormatHelper.FormatSize(m.TotalBytes)} ({m.TotalBytes:N0} 字节)\n包含: {m.FileCount:N0} 个文件，{m.SubdirectoryCount:N0} 个子文件夹";
			}
			return entry.Name;
		}

		if (entry.Kind == FileEntryKind.File && entry.SizeBytes >= 0) {
			string tip = $"{entry.Name}\n大小: {FileFormatHelper.FormatSize(entry.SizeBytes)} ({entry.SizeBytes:N0} 字节)";
			FileHashAlgorithm algo = AppSettingsService.Instance.Model.PreferredHashAlgorithm;
			string? cachedHash = FileExtendedMetadataService.Instance.GetCachedHash(in entry, algo, out _);
			if (!string.IsNullOrEmpty(cachedHash)) {
				string algoName = algo == FileHashAlgorithm.Sha256 ? "SHA-256" : "XXH3";
				tip += $"\n{algoName}: {cachedHash}";
			}
			return tip;
		}

		return entry.Name;
	}

	private void UpdateHoverTooltip(int rowIdx, int grpIdx, Point pointerPos) {
		if (grpIdx >= 0 && GroupSections is { Length: > 0 } && (uint)grpIdx < (uint)GroupSections.Length) {
			ref readonly FileEntryGroupSection groupSec = ref GroupSections[grpIdx];
			string groupTip = ExplorerGroupHeaderRenderer.BuildGroupHeaderTooltipText(in groupSec, Entries);
			toolTipController.UpdateHover(("group", groupSec.Key), groupTip, pointerPos);
			return;
		}
		string? tipText = BuildRowTooltipText(rowIdx, out object? itemKey);
		toolTipController.UpdateHover(itemKey, tipText, pointerPos);
	}

	private void RefreshHoverTooltipContent(int rowIdx) {
		string? tipText = BuildRowTooltipText(rowIdx, out object? itemKey);
		toolTipController.RefreshContentIfMatching(itemKey, tipText);
	}

	protected override void OnMouseLeave(MouseEventArgs e) {
		base.OnMouseLeave(e);
		toolTipController.Hide();
		if (!isResizingColumn && !isReorderingColumn && headerPressColIndex < 0 && !isMarqueeDragging) {
			Cursor = Cursors.Arrow;
			if (hoverRowIndex != -1 || hoverGroupIndex != -1 || hoverHeaderIndex != -1) {
				hoverRowIndex = -1;
				hoverGroupIndex = -1;
				hoverHeaderIndex = -1;
				InvalidateVisual();
			}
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
		pendingGutterCtrlToggleRow = -1;

		// 1. 顶部列头交互：拖拽调宽 / 双击自适应列宽 / 点击排序 / 横向拖拽调整列左右顺序
		if (pos.Y <= HeaderHeight) {
			if (TryHitColumnDivider(pos.X, out DetailsColumnDefinition? dividerCol) && dividerCol is not null) {
				if (e.ClickCount == 2) {
					AutoFitColumnWidth(dividerCol);
					e.Handled = true;
					return;
				}
				isResizingColumn = true;
				resizingColumnKind = dividerCol.Kind;
				resizeStartScreenX = pos.X;
				resizeInitialWidth = dividerCol.Width;
				_ = CaptureMouse();
				e.Handled = true;
				return;
			}

			int hdrIdx = HitTestHeaderColumnIndex(pos.X);
			IReadOnlyList<DetailsColumnDefinition> cols = ColumnLayout?.VisibleColumns ?? [];
			if (hdrIdx >= 0 && hdrIdx < cols.Count) {
				headerPressColIndex = hdrIdx;
				headerPressStartPoint = pos;
				isReorderingColumn = false;
				reorderInsertVisIndex = -1;
				_ = CaptureMouse();
				e.Handled = true;
			}
			return;
		}

		// 2. 内容区交互（先检测分组标题头：左侧箭头或双击折叠，单击标题全选本组）
		FileSelectionModel? sel = SelectionModel;
		FileEntry[] items = Entries;
		if (sel is null || items is null) {
			return;
		}

		ModifierKeys mods = Keyboard.Modifiers;
		bool ctrl = (mods & ModifierKeys.Control) != 0;
		bool shift = (mods & ModifierKeys.Shift) != 0;
		bool alt = (mods & ModifierKeys.Alt) != 0;

		HitTestBodyDocumentY(pos.Y - HeaderHeight + VerticalOffset, out int hitRow, out int hitGroup);
		if (!alt && hitGroup >= 0 && (uint)hitGroup < (uint)GroupSections.Length) {
			ref readonly FileEntryGroupSection groupSec = ref GroupSections[hitGroup];
			if (ExplorerGroupHeaderRenderer.IsChevronHit(pos.X, groupSec.Depth) || e.ClickCount >= 2) {
				GroupToggleCollapseRequested?.Invoke(groupSec.Key);
			} else {
				sel.SelectContiguousGroup(groupSec.StartIndex, groupSec.Count, appendOrToggle: ctrl);
			}
			e.Handled = true;
			return;
		}
		double totalColsWidth = ColumnLayout?.TotalVisibleWidth ?? 0.0;
		bool isPastRightEdge = (pos.X + HorizontalOffset) > totalColsWidth;

		// 按住 Alt 任意位置拖拽、点击空白行下方、或点击列最右侧空白区：启动虚线框选候选（触控点击不抢占鼠标捕获，留给原生惯性滑动）
		if (alt || hitRow < 0 || isPastRightEdge) {
			// 注意：严格遵循用户 XYplorer 习惯（CEA_ListDoubleClickOnWhite=0），空白处双击不返回上级
			if (!ctrl && !shift) {
				sel.ClearSelection(keepFocus: true);
			}
			if (e.StylusDevice is null) {
				BeginMarqueeCandidate(pos, invertBaseline: ctrl);
				e.Handled = true;
			}
			return;
		}

		// 在左侧序列号列（#）按住拖动：唤出虚线框选，不触发文件拖拽操作
		if (IsInRowNumberColumn(pos.X)) {
			if (e.ClickCount == 2 && !ctrl && !shift) {
				sel.SelectSingle(hitRow);
				ItemActivated?.Invoke(items[hitRow]);
				e.Handled = true;
				return;
			}

			if (shift) {
				sel.SelectRangeTo(hitRow, keepExisting: ctrl);
			} else if (ctrl) {
				if (e.StylusDevice is null) {
					pendingGutterCtrlToggleRow = hitRow;
				} else {
					sel.ToggleAt(hitRow);
				}
			} else {
				sel.SelectSingle(hitRow);
			}

			if (e.StylusDevice is null) {
				BeginMarqueeCandidate(pos, invertBaseline: ctrl);
				e.Handled = true;
			}
			return;
		}

		// 命中具体行
		if (e.ClickCount == 2 && !ctrl && !shift) {
			sel.SelectSingle(hitRow);
			ItemActivated?.Invoke(items[hitRow]);
			e.Handled = true;
			return;
		}

		bool hitRowContent = IsPointOnRowContent(hitRow, pos.X);
		bool wasRowAlreadySelected = sel.IsSelected(hitRow);
		if (ShouldStartMarqueeOnRowMouseDown(hitRowContent, wasRowAlreadySelected, ctrl)) {
			// 在未选中行的非文字/图标空白区（或 Ctrl+空白区）：单击仍选中/切换本行，按住拖动启动框选而非拖拽项
			if (shift) {
				sel.SelectRangeTo(hitRow, keepExisting: ctrl);
			} else if (ctrl) {
				if (e.StylusDevice is null) {
					pendingGutterCtrlToggleRow = hitRow;
				} else {
					sel.ToggleAt(hitRow);
				}
			} else {
				sel.SelectSingle(hitRow);
			}

			if (e.StylusDevice is null) {
				BeginMarqueeCandidate(pos, invertBaseline: ctrl);
				e.Handled = true;
			}
			return;
		}

		if (shift) {
			sel.SelectRangeTo(hitRow, keepExisting: ctrl);
		} else if (ctrl) {
			sel.ToggleAt(hitRow);
		} else {
			if (sel.IsSelected(hitRow) && sel.SelectedCount > 1) {
				// 保留多选至 MouseUp（方便直接拖走多个已选文件）
				pendingDeferredSingleSelectIndex = hitRow;
				sel.MoveFocusOnly(hitRow);
			} else {
				sel.SelectSingle(hitRow);
			}
		}

		if (e.StylusDevice is null && !string.IsNullOrEmpty(CurrentDirectoryPath) && sel.IsSelected(hitRow)) {
			isFileDragCandidate = true;
			fileDragStartPoint = pos;
		}

		e.Handled = e.StylusDevice is null;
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

		if (pos.Y <= HeaderHeight) {
			if (!isDoubleTap && ColumnLayout is not null) {
				int hdrIdx = HitTestHeaderColumnIndex(pos.X);
				IReadOnlyList<DetailsColumnDefinition> cols = ColumnLayout.VisibleColumns;
				if (hdrIdx >= 0 && hdrIdx < cols.Count && cols[hdrIdx].SortColumn is FileSortColumn sortCol) {
					SortColumnClicked?.Invoke(sortCol);
				}
			}
			return;
		}

		FileSelectionModel? sel = SelectionModel;
		FileEntry[] items = Entries;
		if (sel is null || items is null) {
			return;
		}

		HitTestBodyDocumentY(pos.Y - HeaderHeight + VerticalOffset, out int hitRow, out int hitGroup);
		if (hitGroup >= 0 && (uint)hitGroup < (uint)GroupSections.Length) {
			ref readonly FileEntryGroupSection groupSec = ref GroupSections[hitGroup];
			if (ExplorerGroupHeaderRenderer.IsChevronHit(pos.X, groupSec.Depth) || isDoubleTap) {
				GroupToggleCollapseRequested?.Invoke(groupSec.Key);
			} else {
				sel.SelectContiguousGroup(groupSec.StartIndex, groupSec.Count, appendOrToggle: false);
			}
			return;
		}

		double totalColsWidth = ColumnLayout?.TotalVisibleWidth ?? 0.0;
		bool isPastRightEdge = (pos.X + HorizontalOffset) > totalColsWidth;
		if (hitRow < 0 || isPastRightEdge) {
			sel.ClearSelection(keepFocus: true);
			return;
		}

		sel.SelectSingle(hitRow);
		if (isDoubleTap) {
			ItemActivated?.Invoke(items[hitRow]);
		}
	}

	protected override void OnManipulationStarting(ManipulationStartingEventArgs e) {
		e.ManipulationContainer = this;
		e.Mode = ManipulationModes.Translate | ManipulationModes.Scale;
		touchScaleAccumulator = 1.0;
		pendingDeferredSingleSelectIndex = -1;
		pendingGutterCtrlToggleRow = -1;
		isFileDragCandidate = false;
		e.Handled = true;
	}

	protected override void OnManipulationDelta(ManipulationDeltaEventArgs e) {
		double scaleFactor = (e.DeltaManipulation.Scale.X + e.DeltaManipulation.Scale.Y) * 0.5;
		Vector t = e.DeltaManipulation.Translation;
		if (Math.Abs(scaleFactor - 1.0) > 0.01 || Math.Abs(t.X) > 1.0 || Math.Abs(t.Y) > 1.0) {
			touchRecognizer.NotifyManipulationMovement();
		}
		if (Math.Abs(scaleFactor - 1.0) > 0.005) {
			touchScaleAccumulator *= scaleFactor;
			if (touchScaleAccumulator >= 1.16) {
				touchScaleAccumulator = 1.0;
				FontZoomStepRequested?.Invoke(1);
			} else if (touchScaleAccumulator <= 0.86) {
				touchScaleAccumulator = 1.0;
				FontZoomStepRequested?.Invoke(-1);
			}
		}

		if (Math.Abs(t.Y) > 0.01) {
			SetVerticalOffset(VerticalOffset - t.Y);
		}
		if (Math.Abs(t.X) > 0.01) {
			SetHorizontalOffset(HorizontalOffset - t.X);
		}
		e.Handled = true;
	}

	protected override void OnManipulationInertiaStarting(ManipulationInertiaStartingEventArgs e) {
		e.TranslationBehavior.DesiredDeceleration = 10.0 * 96.0 / (1000.0 * 1000.0);
		e.Handled = true;
	}

	protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) {
		base.OnMouseLeftButtonUp(e);
		isFileDragCandidate = false;

		if (isResizingColumn) {
			isResizingColumn = false;
			ReleaseMouseCapture();
			e.Handled = true;
			return;
		}

		if (headerPressColIndex >= 0) {
			int pressedCol = headerPressColIndex;
			bool wasReordering = isReorderingColumn;
			int insertIdx = reorderInsertVisIndex;
			headerPressColIndex = -1;
			isReorderingColumn = false;
			reorderInsertVisIndex = -1;
			Cursor = Cursors.Arrow;
			if (IsMouseCaptured) {
				ReleaseMouseCapture();
			}
			InvalidateVisual();

			IReadOnlyList<DetailsColumnDefinition> cols = ColumnLayout?.VisibleColumns ?? [];
			if ((uint)pressedCol < (uint)cols.Count) {
				if (wasReordering) {
					if (insertIdx >= 0) {
						_ = ColumnLayout?.MoveVisibleColumn(cols[pressedCol].Kind, insertIdx);
					}
				} else if (cols[pressedCol].SortColumn is FileSortColumn sortCol) {
					SortColumnClicked?.Invoke(sortCol);
				}
			}
			e.Handled = true;
			return;
		}

		if (isMarqueeCandidate || isMarqueeDragging) {
			bool wasDragging = isMarqueeDragging;
			int gutterCtrlRow = !wasDragging ? pendingGutterCtrlToggleRow : -1;
			int deferredSingleRow = !wasDragging ? pendingDeferredSingleSelectIndex : -1;
			pendingGutterCtrlToggleRow = -1;
			pendingDeferredSingleSelectIndex = -1;
			FinishMarqueeDrag();
			if (gutterCtrlRow >= 0) {
				SelectionModel?.ToggleAt(gutterCtrlRow);
			} else if (deferredSingleRow >= 0) {
				SelectionModel?.SelectSingle(deferredSingleRow);
			}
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
		isResizingColumn = false;
		headerPressColIndex = -1;
		if (isReorderingColumn) {
			isReorderingColumn = false;
			reorderInsertVisIndex = -1;
			Cursor = Cursors.Arrow;
			InvalidateVisual();
		}
		isFileDragCandidate = false;
		pendingGutterCtrlToggleRow = -1;
		if (isMarqueeCandidate || isMarqueeDragging) {
			FinishMarqueeDrag();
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
		List<FileEntry>? mtpDragSelections = null;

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
			} else if (ExplorerLocation.TryParseMtpVirtualPath(entry.FullPath, out _, out string mtpObjId) && mtpObjId.Length > 0) {
				mtpDragSelections ??= [];
				mtpDragSelections.Add(entry);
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
		} else if (mtpDragSelections is { Count: > 0 }) {
			string stageDir = Path.Combine(
				Path.GetTempPath(),
				"SimpleFileExplorer",
				"MtpStage",
				$"drag_{Guid.NewGuid():N}"[..16]
			);
			MtpOperationResult stageRes = MtpFileSystemProvider.Instance
				.DownloadEntriesToDirectoryAsync(mtpDragSelections, stageDir)
				.GetAwaiter()
				.GetResult();
			filePaths.Clear();
			if (stageRes.IsSuccess && Directory.Exists(stageDir)) {
				filePaths.AddRange(Directory.EnumerateFileSystemEntries(stageDir));
			}
			allowed = DragDropEffects.Copy;
		}

		if (filePaths.Count == 0) {
			return;
		}

		DataObject dataObj;
		if (!string.IsNullOrEmpty(archiveDragSource) || mtpDragSelections is { Count: > 0 }) {
			System.Collections.Specialized.StringCollection dropList = [];
			foreach (string p in filePaths) {
				_ = dropList.Add(p);
			}
			dataObj = ExplorerClipboardService.BuildFileDropDataObject(dropList, isCut: false);
		} else {
			dataObj = new DataObject(DataFormats.FileDrop, filePaths.ToArray());
		}
		DragDropEffects finalEffect = DragDrop.DoDragDrop(
			this,
			dataObj,
			allowed
		);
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
		(string? targetDir, int candidateRowIndex) = ResolveDropTargetDirectoryAtPoint(pos);
		DragDropEffects resolved = ExplorerDropHelper.ResolveDropEffect(
			e.Data,
			e.KeyStates,
			e.AllowedEffects,
			targetDir,
			out _
		);

		bool nextActive = resolved != DragDropEffects.None;
		int nextRow = nextActive ? candidateRowIndex : -1;
		if (nextActive != isDropViewportActive || nextRow != dropTargetRowIndex) {
			isDropViewportActive = nextActive;
			dropTargetRowIndex = nextRow;
			InvalidateVisual();
		}

		e.Effects = resolved;
		e.Handled = true;
	}

	private (string? TargetDirectory, int HighlightRowIndex) ResolveDropTargetDirectoryAtPoint(Point pos) {
		FileEntry[] items = Entries;
		double totalColsWidth = ColumnLayout?.TotalVisibleWidth ?? 0.0;
		bool isPastRightEdge = totalColsWidth > 0.0 && (pos.X + HorizontalOffset) > totalColsWidth;
		if (!isPastRightEdge) {
			int hitRow = HitTestRowIndex(pos.Y);
			if (items is not null && (uint)hitRow < (uint)items.Length && items[hitRow].Kind == FileEntryKind.Directory) {
				return (items[hitRow].FullPath, hitRow);
			}
		}
		return (CurrentDirectoryPath, -1);
	}

	private void ClearIncomingDropHighlight() {
		if (isDropViewportActive || dropTargetRowIndex != -1) {
			isDropViewportActive = false;
			dropTargetRowIndex = -1;
			InvalidateVisual();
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

		if (pos.Y <= HeaderHeight && ColumnLayout is not null) {
			int hdrIdx = HitTestHeaderColumnIndex(pos.X);
			IReadOnlyList<DetailsColumnDefinition> visCols = ColumnLayout.VisibleColumns;
			if (!ColumnLayout.IsThisPcMode
				&& hdrIdx >= 0
				&& hdrIdx < visCols.Count
				&& visCols[hdrIdx].Kind == DetailsColumnKind.Size) {
				OpenSizeColumnContextMenu(ColumnLayout);
			} else if (!ColumnLayout.IsThisPcMode
				&& hdrIdx >= 0
				&& hdrIdx < visCols.Count
				&& visCols[hdrIdx].Kind == DetailsColumnKind.FileHash) {
				OpenHashColumnContextMenu(ColumnLayout);
			} else {
				OpenHeaderContextMenu(ColumnLayout);
			}
			return;
		}

		HitTestBodyDocumentY(pos.Y - HeaderHeight + VerticalOffset, out int hitRow, out int hitGroup);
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
		double totalColsWidth = ColumnLayout?.TotalVisibleWidth ?? 0.0;
		bool isPastRightEdge = (pos.X + HorizontalOffset) > totalColsWidth;
		bool isBlankArea = hitRow < 0 || isPastRightEdge;

		FileSelectionModel? sel = SelectionModel;
		if (!isBlankArea) {
			if (sel is not null) {
				if (!sel.IsSelected(hitRow)) {
					sel.SelectSingle(hitRow);
				} else {
					sel.MoveFocusOnly(hitRow);
				}
			}
		} else {
			sel?.ClearSelection(keepFocus: true);
		}

		Point screenPixels = SafePointToScreenPixels(pos);
		ContextMenuRequested?.Invoke(new DetailsContextMenuRequest(
			IsBlankArea: isBlankArea,
			LocalPoint: pos,
			ScreenPixelPoint: screenPixels,
			PreferNativeShellMenu: preferNativeShellMenu
		));
	}

	private Point SafePointToScreenPixels(Point localPoint) {
		try {
			return PointToScreen(localPoint);
		} catch {
			return localPoint;
		}
	}

	protected override void OnMouseUp(MouseButtonEventArgs e) {
		base.OnMouseUp(e);
		if (e.ChangedButton != MouseButton.Middle) {
			return;
		}

		Point pos = e.GetPosition(this);
		if (pos.Y <= HeaderHeight) {
			return;
		}

		HitTestBodyDocumentY(pos.Y - HeaderHeight + VerticalOffset, out int hitRow, out int hitGroup);
		if (hitGroup >= 0 && (uint)hitGroup < (uint)GroupSections.Length) {
			string? dirPath = ExplorerGroupHeaderRenderer.ResolveGroupDirectoryPath(in GroupSections[hitGroup], Entries);
			if (ExplorerGroupHeaderRenderer.TryResolveNavigableGroupLocation(dirPath, out ExplorerLocation groupLoc, out _, out _)) {
				OpenInNewTabRequested?.Invoke(groupLoc);
				e.Handled = true;
			}
			return;
		}

		double totalColsWidth = ColumnLayout?.TotalVisibleWidth ?? 0.0;
		if (totalColsWidth > 0.0 && (pos.X + HorizontalOffset) > totalColsWidth) {
			return;
		}

		FileEntry[] items = Entries;
		if (items is not null && (uint)hitRow < (uint)items.Length && items[hitRow].IsDirectoryLike) {
			OpenInNewTabRequested?.Invoke(items[hitRow].ToLocation());
			e.Handled = true;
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
		marqueeStartDoc = ScreenToDocumentPoint(screenPos);
		_ = CaptureMouse();
	}

	private void UpdateMarqueeSelectionFromScreenPoint(Point currentScreenPos) {
		FileSelectionModel? sel = SelectionModel;
		if (sel is null || ItemCount == 0) {
			return;
		}

		Point curDoc = ScreenToDocumentPoint(currentScreenPos);
		double docLeft = Math.Min(marqueeStartDoc.X, curDoc.X);
		double docRight = Math.Max(marqueeStartDoc.X, curDoc.X);
		double docTop = Math.Min(marqueeStartDoc.Y, curDoc.Y);
		double docBottom = Math.Max(marqueeStartDoc.Y, curDoc.Y);

		double totalColsWidth = ColumnLayout?.TotalVisibleWidth ?? 0.0;
		if (totalColsWidth > 0.0 && (docLeft >= totalColsWidth || docRight <= 0.0)) {
			sel.ApplyMarqueeRange(-1, -1, marqueeInvertBaseline, marqueeBaseline);
			return;
		}

		double rh = RowHeight;
		if (!HasActiveGroups || groupMetrics.Length == 0) {
			double totalRowsHeight = ItemCount * rh;
			if (docBottom < 0.0 || docTop >= totalRowsHeight) {
				sel.ApplyMarqueeRange(-1, -1, marqueeInvertBaseline, marqueeBaseline);
				return;
			}

			int firstHit = Math.Max(0, (int)Math.Floor(docTop / rh));
			int lastHit = Math.Min(ItemCount - 1, (int)Math.Floor(Math.Max(0.0, docBottom - 0.01) / rh));
			int focusIdx = curDoc.Y >= marqueeStartDoc.Y ? lastHit : firstHit;
			sel.ApplyMarqueeRange(firstHit, lastHit, marqueeInvertBaseline, marqueeBaseline, focusIdx);
			return;
		}

		int totalCount = ItemCount;
		if (marqueeHitMask.Length < totalCount) {
			marqueeHitMask = new bool[Math.Max(totalCount, 256)];
			marqueePrevHitMin = -1;
			marqueePrevHitMax = -1;
		} else if (marqueePrevHitMin >= 0 && marqueePrevHitMax >= marqueePrevHitMin) {
			int clrLo = Math.Clamp(marqueePrevHitMin, 0, totalCount - 1);
			int clrHi = Math.Clamp(marqueePrevHitMax, clrLo, totalCount - 1);
			Array.Clear(marqueeHitMask, clrLo, clrHi - clrLo + 1);
		}

		int firstGroupHit = -1;
		int lastGroupHit = -1;
		for (int g = FindFirstVisibleDetailsGroupIndex(docTop); g < groupMetrics.Length; g++) {
			ref readonly DetailsGroupMetric gm = ref groupMetrics[g];
			if (gm.HeaderTop > docBottom) {
				break;
			}
			if (gm.IsCollapsed || gm.Count <= 0 || docBottom < gm.RowsTop || docTop >= gm.RowsBottom) {
				continue;
			}

			int firstLocal = Math.Max(0, (int)Math.Floor((docTop - gm.RowsTop) / rh));
			int lastLocal = Math.Min(gm.Count - 1, (int)Math.Floor(Math.Max(0.0, docBottom - gm.RowsTop - 0.01) / rh));
			for (int local = firstLocal; local <= lastLocal; local++) {
				int idx = gm.StartIndex + local;
				if ((uint)idx < (uint)totalCount) {
					marqueeHitMask[idx] = true;
					if (firstGroupHit < 0) {
						firstGroupHit = idx;
					}
					lastGroupHit = idx;
				}
			}
		}

		marqueePrevHitMin = firstGroupHit;
		marqueePrevHitMax = lastGroupHit;
		int groupedFocus = curDoc.Y >= marqueeStartDoc.Y ? lastGroupHit : firstGroupHit;
		sel.ApplyMarqueeMaskRange(marqueeHitMask.AsSpan(0, totalCount), firstGroupHit, lastGroupHit, marqueeInvertBaseline, marqueeBaseline, groupedFocus);
	}

	private Rect GetCurrentMarqueeScreenRect() {
		double startScreenX = marqueeStartDoc.X - HorizontalOffset;
		double startScreenY = marqueeStartDoc.Y - VerticalOffset + HeaderHeight;

		double left = Math.Min(startScreenX, marqueeCurrentScreen.X);
		double right = Math.Max(startScreenX, marqueeCurrentScreen.X);
		double top = Math.Max(HeaderHeight, Math.Min(startScreenY, marqueeCurrentScreen.Y));
		double bottom = Math.Min(RenderSize.Height, Math.Max(startScreenY, marqueeCurrentScreen.Y));

		return new Rect(left, top, Math.Max(0.0, right - left), Math.Max(0.0, bottom - top));
	}

	private Point ScreenToDocumentPoint(Point screenPoint) => new(
			screenPoint.X + HorizontalOffset,
			screenPoint.Y - HeaderHeight + VerticalOffset
		);

	private void UpdateAutoScrollTimer(Point pos) {
		bool needVerticalScroll = pos.Y < HeaderHeight || pos.Y > RenderSize.Height;
		bool needHorizontalScroll = pos.X < 0 || pos.X > RenderSize.Width;

		if (!needVerticalScroll && !needHorizontalScroll) {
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
		if (marqueeCurrentScreen.Y < HeaderHeight) {
			double dist = Math.Min(120.0, HeaderHeight - marqueeCurrentScreen.Y);
			dy = -Math.Max(6.0, dist * 0.35);
		} else if (marqueeCurrentScreen.Y > RenderSize.Height) {
			double dist = Math.Min(120.0, marqueeCurrentScreen.Y - RenderSize.Height);
			dy = Math.Max(6.0, dist * 0.35);
		}

		double dx = 0.0;
		if (marqueeCurrentScreen.X < 0) {
			dx = -Math.Max(6.0, Math.Min(100.0, -marqueeCurrentScreen.X) * 0.3);
		} else if (marqueeCurrentScreen.X > RenderSize.Width) {
			dx = Math.Max(6.0, Math.Min(100.0, marqueeCurrentScreen.X - RenderSize.Width) * 0.3);
		}

		if (Math.Abs(dy) > 0.1) {
			SetVerticalOffset(VerticalOffset + dy);
		}
		if (Math.Abs(dx) > 0.1) {
			SetHorizontalOffset(HorizontalOffset + dx);
		}

		UpdateMarqueeSelectionFromScreenPoint(marqueeCurrentScreen);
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
		if (wasDragging) {
			InvalidateVisual();
		}
	}

	private void OpenHeaderContextMenu(DetailsColumnLayout layout) {
		ContextMenu menu = new() {
			PlacementTarget = this,
		};
		PopulateColumnVisibilityItems(menu.Items, layout);
		menu.IsOpen = true;
	}

	private static void PopulateColumnVisibilityItems(ItemCollection items, DetailsColumnLayout layout) {
		foreach (DetailsColumnDefinition col in layout.ActiveAllColumns) {
			MenuItem item = new() {
				Header = new TextBlock { Text = col.Header, FontSize = 12.0 },
				IsEnabled = col.CanHide,
				Icon = col.IsVisible
					? new IconView { Icon = IconNameEnum.Checkmark_Regular, FontSize = 16.0 }
					: null,
			};
			DetailsColumnKind targetKind = col.Kind;
			item.Click += (_, _) => layout.ToggleColumnVisibility(targetKind);
			_ = items.Add(item);
		}

		_ = items.Add(new Separator());
		AppSettingsModel curSettings = AppSettingsService.Instance.Model;
		MenuItem gridSub = new() {
			Header = new TextBlock { Text = "表格网格线", FontSize = 12.0 },
			Icon = new IconView { Icon = IconNameEnum.Grid_Regular, FontSize = 16.0 },
		};
		(DetailsGridLinesMode Mode, string Label)[] gridChoices = [
			(DetailsGridLinesMode.None, "无网格线"),
			(DetailsGridLinesMode.Vertical, "仅纵向列线"),
			(DetailsGridLinesMode.Horizontal, "仅横向行线"),
			(DetailsGridLinesMode.Both, "纵横完整网格线"),
		];
		foreach ((DetailsGridLinesMode mode, string label) in gridChoices) {
			DetailsGridLinesMode capturedMode = mode;
			MenuItem gItem = new() {
				Header = new TextBlock { Text = label, FontSize = 12.0 },
				Icon = curSettings.DetailsGridLines == capturedMode
					? new IconView { Icon = IconNameEnum.Checkmark_Regular, FontSize = 16.0 }
					: null,
			};
			gItem.Click += (_, _) => {
				AppSettingsService.Instance.Model.DetailsGridLines = capturedMode;
				AppSettingsService.Instance.SaveAndNotify();
			};
			_ = gridSub.Items.Add(gItem);
		}
		_ = items.Add(gridSub);

		MenuItem altRowItem = new() {
			Header = new TextBlock { Text = "行交替背景色", FontSize = 12.0 },
			Icon = curSettings.ShowAlternatingRowColors
				? new IconView { Icon = IconNameEnum.Checkmark_Regular, FontSize = 16.0 }
				: null,
		};
		altRowItem.Click += (_, _) => {
			AppSettingsService.Instance.Model.ShowAlternatingRowColors = !AppSettingsService.Instance.Model.ShowAlternatingRowColors;
			AppSettingsService.Instance.SaveAndNotify();
		};
		_ = items.Add(altRowItem);

		_ = items.Add(new Separator());
		MenuItem resetItem = new() {
			Header = new TextBlock { Text = "还原默认列宽与显隐", FontSize = 12.0 },
			Icon = new IconView { Icon = IconNameEnum.ArrowClockwise_Regular, FontSize = 16.0 },
		};
		resetItem.Click += (_, _) => layout.ResetCurrentColumnWidths();
		_ = items.Add(resetItem);
	}

	private void OpenSizeColumnContextMenu(DetailsColumnLayout layout) {
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		ContextMenu menu = new() {
			PlacementTarget = this,
		};

		// 1. 文件夹大小计算与缓存开关
		MenuItem calcNowItem = CreateSizeMenuActionItem(
			"计算当前视图文件夹大小",
			KeyboardShortcutService.Instance.GetPrimaryDisplayText(ShortcutActionIds.ToolsCalcFolderSizes),
			IconNameEnum.Calculator_Regular,
			() => CalculateFolderSizesRequested?.Invoke()
		);
		calcNowItem.IsEnabled = !layout.IsThisPcMode && ItemCount > 0;
		_ = menu.Items.Add(calcNowItem);

		string mftMenuTitle = NtfsIndexClientService.Instance.IsLocalVolumeReady(CurrentDirectoryPath)
			? "管理 NTFS 秒级索引..."
			: "启用 NTFS 秒级索引...";
		_ = menu.Items.Add(CreateSizeMenuActionItem(
			mftMenuTitle,
			null,
			IconNameEnum.DatabaseLightning_Regular,
			() => ManageNtfsIndexRequested?.Invoke()
		));

		_ = menu.Items.Add(CreateSizeMenuToggleItem(
			"自动计算文件夹大小",
			settings.AutoCalculateFolderSizes,
			() => {
				settings.AutoCalculateFolderSizes = !settings.AutoCalculateFolderSizes;
				AppSettingsService.Instance.SaveAndNotify();
				if (settings.AutoCalculateFolderSizes) {
					CalculateFolderSizesRequested?.Invoke();
				}
			}
		));

		_ = menu.Items.Add(CreateSizeMenuToggleItem(
			"缓存文件夹大小",
			settings.CacheFolderSizes,
			() => {
				settings.CacheFolderSizes = !settings.CacheFolderSizes;
				FolderSizeService.Instance.SyncPersistencePolicy();
				AppSettingsService.Instance.SaveAndNotify();
			}
		));

		_ = menu.Items.Add(CreateSizeMenuToggleItem(
			"显示文件夹内文件数量 [N]",
			settings.ShowFolderFileCount,
			() => {
				settings.ShowFolderFileCount = !settings.ShowFolderFileCount;
				AppSettingsService.Instance.SaveAndNotify();
			}
		));

		// 2. 缓存清理操作
		_ = menu.Items.Add(new Separator());
		MenuItem clearCurItem = CreateSizeMenuActionItem(
			"清除当前目录大小缓存",
			null,
			null,
			() => ClearCurrentFolderSizeCacheRequested?.Invoke()
		);
		clearCurItem.IsEnabled = !string.IsNullOrEmpty(CurrentDirectoryPath);
		_ = menu.Items.Add(clearCurItem);

		int totalCached = FolderSizeService.Instance.CachedCount;
		string clearAllTitle = totalCached > 0
			? $"清除所有文件夹大小缓存 ({totalCached:N0})"
			: "清除所有文件夹大小缓存";
		MenuItem clearAllItem = CreateSizeMenuActionItem(
			clearAllTitle,
			null,
			IconNameEnum.Delete_Regular,
			() => ClearAllFolderSizeCacheRequested?.Invoke()
		);
		clearAllItem.IsEnabled = totalCached > 0;
		_ = menu.Items.Add(clearAllItem);

		// 3. 大小单位选择区
		_ = menu.Items.Add(new Separator());
		void AddUnitChoice(ItemCollection targetItems, string label, FileSizeUnitMode mode) {
			bool active = settings.SizeUnitMode == mode;
			MenuItem unitItem = new() {
				Header = new TextBlock { Text = label, FontSize = 12.0 },
				Icon = active ? new IconView { Icon = IconNameEnum.CircleSmall_Filled, FontSize = 16.0 } : null,
			};
			unitItem.Click += (_, _) => {
				if (settings.SizeUnitMode != mode) {
					settings.SizeUnitMode = mode;
					AppSettingsService.Instance.SaveAndNotify();
				}
			};
			_ = targetItems.Add(unitItem);
		}

		AddUnitChoice(menu.Items, "KB 向上取整", FileSizeUnitMode.KbCeiling);
		AddUnitChoice(menu.Items, "动态自适应", FileSizeUnitMode.Dynamic);
		AddUnitChoice(menu.Items, "动态取整", FileSizeUnitMode.DynamicRounded);
		AddUnitChoice(menu.Items, "字节", FileSizeUnitMode.BytesFormatted);
		AddUnitChoice(menu.Items, "原始字节数", FileSizeUnitMode.RawBytes);

		bool isFixedSubActive = settings.SizeUnitMode is FileSizeUnitMode.FixedKb
			or FileSizeUnitMode.FixedMb
			or FileSizeUnitMode.FixedGb
			or FileSizeUnitMode.FixedTb;
		MenuItem fixedUnitSubmenu = new() {
			Header = new TextBlock { Text = "固定单位", FontSize = 12.0 },
			Icon = isFixedSubActive ? new IconView { Icon = IconNameEnum.CircleSmall_Filled, FontSize = 16.0 } : null,
		};
		AddUnitChoice(fixedUnitSubmenu.Items, "KB", FileSizeUnitMode.FixedKb);
		AddUnitChoice(fixedUnitSubmenu.Items, "MB", FileSizeUnitMode.FixedMb);
		AddUnitChoice(fixedUnitSubmenu.Items, "GB", FileSizeUnitMode.FixedGb);
		AddUnitChoice(fixedUnitSubmenu.Items, "TB", FileSizeUnitMode.FixedTb);
		_ = menu.Items.Add(fixedUnitSubmenu);

		// 4. 右侧图形可视化样式区
		_ = menu.Items.Add(new Separator());
		void AddGraphicChoice(string label, SizeGraphicStyle style) {
			bool active = settings.SizeGraphicStyle == style;
			MenuItem gItem = new() {
				Header = new TextBlock { Text = label, FontSize = 12.0 },
				Icon = active ? new IconView { Icon = IconNameEnum.CircleSmall_Filled, FontSize = 16.0 } : null,
			};
			gItem.Click += (_, _) => {
				if (settings.SizeGraphicStyle != style) {
					settings.SizeGraphicStyle = style;
					AppSettingsService.Instance.SaveAndNotify();
				}
			};
			_ = menu.Items.Add(gItem);
		}

		AddGraphicChoice("无图形", SizeGraphicStyle.None);
		AddGraphicChoice("数量级小方块", SizeGraphicStyle.MagnitudeBlocks);
		AddGraphicChoice("当前目录占比条", SizeGraphicStyle.RelativeBar);

		// 5. 表格列显隐与还原
		_ = menu.Items.Add(new Separator());
		MenuItem columnsSubmenu = new() {
			Header = new TextBlock { Text = "表格列显示与还原", FontSize = 12.0 },
			Icon = new IconView { Icon = IconNameEnum.DocumentTable_Regular, FontSize = 16.0 },
		};
		PopulateColumnVisibilityItems(columnsSubmenu.Items, layout);
		_ = menu.Items.Add(columnsSubmenu);

		menu.IsOpen = true;
	}

	private void OpenHashColumnContextMenu(DetailsColumnLayout layout) {
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		ContextMenu menu = new() {
			PlacementTarget = this,
		};

		MenuItem calcAllItem = CreateSizeMenuActionItem(
			"计算当前视图全部文件哈希",
			KeyboardShortcutService.Instance.GetPrimaryDisplayText(ShortcutActionIds.ToolsCalcHashes),
			IconNameEnum.Fingerprint_Regular,
			() => CalculateAllHashesRequested?.Invoke()
		);
		calcAllItem.IsEnabled = !layout.IsThisPcMode && ItemCount > 0;
		_ = menu.Items.Add(calcAllItem);

		MenuItem calcSelItem = CreateSizeMenuActionItem(
			"仅计算已选文件哈希",
			null,
			null,
			() => CalculateSelectedHashesRequested?.Invoke()
		);
		calcSelItem.IsEnabled = SelectedCount > 0;
		_ = menu.Items.Add(calcSelItem);

		MenuItem copyHashItem = CreateSizeMenuActionItem(
			"复制已选文件哈希值",
			null,
			IconNameEnum.Copy_Regular,
			() => CopySelectedHashesRequested?.Invoke()
		);
		copyHashItem.IsEnabled = SelectedCount > 0;
		_ = menu.Items.Add(copyHashItem);

		_ = menu.Items.Add(new Separator());
		void AddHashAlgorithmChoice(string label, FileHashAlgorithm algorithm) {
			bool active = settings.PreferredHashAlgorithm == algorithm;
			MenuItem item = new() {
				Header = new TextBlock { Text = label, FontSize = 12.0 },
				Icon = active ? new IconView { Icon = IconNameEnum.CircleSmall_Filled, FontSize = 16.0 } : null,
			};
			item.Click += (_, _) => {
				if (settings.PreferredHashAlgorithm != algorithm) {
					settings.PreferredHashAlgorithm = algorithm;
					layout.SyncHashColumnHeader(algorithm);
					AppSettingsService.Instance.SaveAndNotify();
				}
			};
			_ = menu.Items.Add(item);
		}

		AddHashAlgorithmChoice("XXH3-64", FileHashAlgorithm.XxHash3);
		AddHashAlgorithmChoice("SHA-256", FileHashAlgorithm.Sha256);

		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateSizeMenuActionItem(
			"清除所有文件哈希缓存",
			null,
			IconNameEnum.Delete_Regular,
			() => ClearHashCacheRequested?.Invoke()
		));

		_ = menu.Items.Add(new Separator());
		MenuItem columnsSubmenu = new() {
			Header = new TextBlock { Text = "表格列显示与还原", FontSize = 12.0 },
			Icon = new IconView { Icon = IconNameEnum.DocumentTable_Regular, FontSize = 16.0 },
		};
		PopulateColumnVisibilityItems(columnsSubmenu.Items, layout);
		_ = menu.Items.Add(columnsSubmenu);

		menu.IsOpen = true;
	}

	private static MenuItem CreateSizeMenuActionItem(string title, string? gesture, IconNameEnum? icon, Action onClick) {
		MenuItem item = new() {
			Header = new TextBlock { Text = title, FontSize = 12.0 },
			InputGestureText = gesture ?? string.Empty,
			Icon = icon is IconNameEnum ic ? new IconView { Icon = ic, FontSize = 16.0 } : null,
		};
		item.Click += (_, _) => onClick();
		return item;
	}

	private static MenuItem CreateSizeMenuToggleItem(string title, bool isChecked, Action onToggle) {
		MenuItem item = new() {
			Header = new TextBlock { Text = title, FontSize = 12.0 },
			Icon = isChecked ? new IconView { Icon = IconNameEnum.Checkmark_Regular, FontSize = 16.0 } : null,
		};
		item.Click += (_, _) => onToggle();
		return item;
	}

	private void AutoFitColumnWidth(DetailsColumnDefinition col) {
		FileEntry[] items = Entries;
		if (items is null || items.Length == 0 || ColumnLayout is null) {
			return;
		}

		double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
		double maxW = MeasureSingleLineWidth(col.Header, cachedSemiBoldTypeface, 12.0, pixelsPerDip) + 32.0;

		double rh = RowHeight;
		double bodyHeight = Math.Max(rh, RenderSize.Height - HeaderHeight);
		int first = Math.Max(0, (int)Math.Floor(VerticalOffset / rh));
		int last = Math.Min(items.Length - 1, Math.Max(first + 60, (int)Math.Ceiling((VerticalOffset + bodyHeight) / rh)));

		for (int i = first; i <= last; i++) {
			ref readonly FileEntry entry = ref items[i];
			double candidate = col.Kind switch {
				DetailsColumnKind.RowNumber => MeasureSingleLineWidth((i + 1).ToString(CultureInfo.InvariantCulture), cachedTypeface, 12.0, pixelsPerDip) + 20.0,
				DetailsColumnKind.Name => MeasureSingleLineWidth(entry.Name, cachedTypeface, RowFontSize, pixelsPerDip) + RowIconSize + GetBranchNameIndent(in entry) + 30.0,
				DetailsColumnKind.Type => MeasureSingleLineWidth(FileIconService.Instance.GetTypeDescription(in entry), cachedTypeface, 12.0, pixelsPerDip) + 22.0,
				DetailsColumnKind.Size => MeasureSizeCellAutoFitWidth(in entry, pixelsPerDip),
				DetailsColumnKind.DriveFreeSpace => MeasureSingleLineWidth(entry.IsDriveSpaceUnchecked ? "未检查" : FileFormatHelper.FormatSize(entry.DriveFreeBytes), cachedTypeface, 12.0, pixelsPerDip) + 22.0,
				DetailsColumnKind.DriveUsedSpace => MeasureSingleLineWidth(entry.IsDriveSpaceUnchecked ? "未检查" : (entry.DriveUsedBytes >= 0 ? FileFormatHelper.FormatSize(entry.DriveUsedBytes) : string.Empty), cachedTypeface, 12.0, pixelsPerDip) + 22.0,
				DetailsColumnKind.DriveUsedPercent => MeasureSingleLineWidth(entry.SizeBytes > 0 && entry.DriveFreeBytes >= 0 ? $"{entry.DriveUsedRatio * 100.0:0.#}%" : string.Empty, cachedTypeface, 12.0, pixelsPerDip) + 22.0,
				DetailsColumnKind.DriveFileSystem => MeasureSingleLineWidth(entry.DriveFormat, cachedTypeface, 12.0, pixelsPerDip) + 22.0,
				DetailsColumnKind.DriveVolumeSerial => MeasureSingleLineWidth(entry.DriveVolumeSerial, CachedMonoTypeface, 12.0, pixelsPerDip) + 24.0,
				DetailsColumnKind.DriveClusterSize => MeasureSingleLineWidth(entry.DriveClusterSizeBytes > 0 ? FormatDriveClusterSize(entry.DriveClusterSizeBytes) : string.Empty, cachedTypeface, 12.0, pixelsPerDip) + 22.0,
				DetailsColumnKind.ModifiedTime => MeasureSingleLineWidth(FileFormatHelper.FormatDateTime(entry.ModifiedTime), cachedTypeface, 12.0, pixelsPerDip) + 22.0,
				DetailsColumnKind.CreatedTime => MeasureSingleLineWidth(FileFormatHelper.FormatDateTime(entry.CreatedTime), cachedTypeface, 12.0, pixelsPerDip) + 22.0,
				DetailsColumnKind.ParentPath => MeasureSingleLineWidth(FormatParentDirectoryForDisplay(entry.FullPath, SearchBaseDirectoryPath), cachedTypeface, 12.0, pixelsPerDip) + 22.0,
				DetailsColumnKind.ImageDimensions => MeasureSingleLineWidth(
					FileExtendedMetadataService.Instance.QueryMetadata(in entry, true, false, false, autoQueue: false).DimensionsText,
					cachedTypeface,
					12.0,
					pixelsPerDip
				) + 22.0,
				DetailsColumnKind.MediaInfo => MeasureSingleLineWidth(
					FileExtendedMetadataService.Instance.QueryMetadata(in entry, false, true, false, autoQueue: false).MediaInfoText,
					cachedTypeface,
					12.0,
					pixelsPerDip
				) + 22.0,
				DetailsColumnKind.FileVersion => MeasureSingleLineWidth(
					FileExtendedMetadataService.Instance.QueryMetadata(in entry, false, false, true, autoQueue: false).FileVersionText,
					cachedTypeface,
					12.0,
					pixelsPerDip
				) + 22.0,
				DetailsColumnKind.FileHash => MeasureSingleLineWidth(
					FileExtendedMetadataService.Instance.GetCachedHash(in entry, AppSettingsService.Instance.Model.PreferredHashAlgorithm, out _) ?? string.Empty,
					CachedMonoTypeface,
					12.0,
					pixelsPerDip
				) + 24.0,
				DetailsColumnKind.PluginInfo => MeasureSingleLineWidth(
					PluginManagerService.Instance.QueryOrQueueColumnValue(in entry, out _) ?? string.Empty,
					cachedTypeface,
					12.0,
					pixelsPerDip
				) + 22.0,
				_ => col.DefaultWidth,
			};
			if (candidate > maxW) {
				maxW = candidate;
			}
		}

		ColumnLayout.SetColumnWidth(col.Kind, Math.Min(640.0, maxW));
	}

	private static string FormatDriveClusterSize(int clusterSizeBytes) =>
		clusterSizeBytes >= 1024 && clusterSizeBytes % 1024 == 0
			? $"{clusterSizeBytes / 1024} KB"
			: $"{clusterSizeBytes} B";

	private double MeasureSizeCellAutoFitWidth(in FileEntry entry, double pixelsPerDip) {
		if (entry.Kind == FileEntryKind.Drive || ColumnLayout?.IsThisPcMode == true) {
			string sizeLabel = entry.IsDriveSpaceUnchecked ? "未检查" : FileFormatHelper.FormatSize(entry.SizeBytes);
			return MeasureSingleLineWidth(sizeLabel, cachedTypeface, 12.0, pixelsPerDip) + 22.0;
		}

		AppSettingsModel settings = AppSettingsService.Instance.Model;
		double graphicExtra = settings.SizeGraphicStyle != SizeGraphicStyle.None
			? (SizeGraphicZoneWidth + SizeGraphicTextGap)
			: 0.0;

		if (entry.Kind == FileEntryKind.Directory) {
			if (!FolderSizeService.Instance.TryGetCachedMetrics(entry.FullPath, out FolderSizeMetrics m)) {
				if (entry.SizeBytes >= 0) {
					string directDirSize = FileFormatHelper.FormatSizeByMode(entry.SizeBytes, settings.SizeUnitMode);
					return MeasureSingleLineWidth(directDirSize, cachedTypeface, 12.0, pixelsPerDip) + graphicExtra + 22.0;
				}
				return 0.0;
			}
			string sizeText = (m.IsPartialInProgress ? "~" : string.Empty) + FileFormatHelper.FormatSizeByMode(m.TotalBytes, settings.SizeUnitMode);
			double w = MeasureSingleLineWidth(sizeText, cachedTypeface, 12.0, pixelsPerDip) + graphicExtra + 22.0;
			if (settings.ShowFolderFileCount) {
				string countText = $"[{m.FileCount:N0}]";
				w += MeasureSingleLineWidth(countText, cachedTypeface, 12.0, pixelsPerDip) + 8.0;
			}
			return w;
		}

		string fileSizeText = FileFormatHelper.FormatSizeByMode(entry.SizeBytes, settings.SizeUnitMode);
		return MeasureSingleLineWidth(fileSizeText, cachedTypeface, 12.0, pixelsPerDip) + graphicExtra + 22.0;
	}

	private void DrawSizeCell(
		DrawingContext dc,
		DetailsPaletteBrushes brushes,
		in FileEntry entry,
		Rect cellRect,
		Brush defaultTextBrush,
		double fontSize,
		double pixelsPerDip
	) {
		// “此电脑”驱动器总大小列始终使用自适应容量单位（GB / TB），不附加小方块
		if (entry.Kind == FileEntryKind.Drive || ColumnLayout?.IsThisPcMode == true) {
			if (entry.IsDriveSpaceUnchecked) {
				DrawAlignedSingleLineText(
					dc,
					"未检查",
					cachedTypeface,
					fontSize,
					brushes.TextMuted,
					cellRect,
					rightAligned: true,
					pixelsPerDip
				);
			} else if (entry.SizeBytes >= 0) {
				DrawAlignedSingleLineText(
					dc,
					FileFormatHelper.FormatSize(entry.SizeBytes),
					cachedTypeface,
					fontSize,
					brushes.TextSecondary,
					cellRect,
					rightAligned: true,
					pixelsPerDip
				);
			}
			return;
		}

		AppSettingsModel settings = AppSettingsService.Instance.Model;
		bool isDirectory = entry.Kind == FileEntryKind.Directory;
		long sizeBytes;
		FolderSizeMetrics dirMetrics = default;

		if (isDirectory) {
			if (FolderSizeService.Instance.TryGetCachedMetrics(entry.FullPath, out dirMetrics)) {
				sizeBytes = dirMetrics.TotalBytes;
			} else if (entry.SizeBytes >= 0) {
				sizeBytes = entry.SizeBytes;
			} else {
				return;
			}
		} else {
			sizeBytes = entry.SizeBytes;
			if (sizeBytes < 0) {
				return;
			}
		}

		SizeGraphicStyle graphicStyle = settings.SizeGraphicStyle;
		bool showGraphicSlot = graphicStyle != SizeGraphicStyle.None && cellRect.Width >= 100.0;

		double rightEdge = cellRect.Right - CellHorizontalPadding;
		double textRight = showGraphicSlot
			? (rightEdge - SizeGraphicZoneWidth - SizeGraphicTextGap)
			: rightEdge;
		double textLeftLimit = cellRect.X + CellHorizontalPadding;
		double availTextWidth = textRight - textLeftLimit;

		if (availTextWidth > 6.0) {
			string rawSizeStr = FileFormatHelper.FormatSizeByMode(sizeBytes, settings.SizeUnitMode);
			string sizeText = (isDirectory && dirMetrics.IsPartialInProgress) ? ("~" + rawSizeStr) : rawSizeStr;
			Brush sizeBrush = (isDirectory && dirMetrics.IsPartialInProgress) ? brushes.Accent : defaultTextBrush;

			FormattedText sizeFt = new(
				sizeText,
				CultureInfo.CurrentUICulture,
				FlowDirection.LeftToRight,
				cachedTypeface,
				fontSize,
				sizeBrush,
				pixelsPerDip
			) {
				MaxTextWidth = availTextWidth,
				MaxTextHeight = cellRect.Height,
				MaxLineCount = 1,
				Trimming = TextTrimming.CharacterEllipsis,
				TextAlignment = TextAlignment.Right,
			};

			double sizeY = cellRect.Y + ((cellRect.Height - sizeFt.Height) * 0.5);
			dc.DrawText(sizeFt, new Point(textLeftLimit, sizeY));

			// 左侧文件总数 [N]：紧贴大小数字左侧 6px 右对齐，灰暗色区分，宽度不足时自动优雅避让
			if (isDirectory && settings.ShowFolderFileCount) {
				FormattedText unclippedSizeFt = new(
					sizeText,
					CultureInfo.CurrentUICulture,
					FlowDirection.LeftToRight,
					cachedTypeface,
					fontSize,
					sizeBrush,
					pixelsPerDip
				);
				double actualSizeWidth = Math.Min(availTextWidth, unclippedSizeFt.WidthIncludingTrailingWhitespace);
				double countRight = textRight - actualSizeWidth - 6.0;
				double countAvailWidth = countRight - textLeftLimit;

				if (countAvailWidth >= 20.0) {
					string fullCountText = $"[{dirMetrics.FileCount.ToString("N0", CultureInfo.InvariantCulture)}]";
					FormattedText? chosenCountFt = CreateFittingFolderCountText(
						fullCountText,
						dirMetrics.FileCount,
						countAvailWidth,
						cachedTypeface,
						fontSize,
						brushes.TextMuted,
						pixelsPerDip
					);
					if (chosenCountFt is not null) {
						double countX = countRight - chosenCountFt.WidthIncludingTrailingWhitespace;
						double countY = cellRect.Y + ((cellRect.Height - chosenCountFt.Height) * 0.5);
						dc.DrawText(chosenCountFt, new Point(countX, countY));
					}
				}
			}
		}

		if (!showGraphicSlot || sizeBytes <= 0) {
			return;
		}

		double graphicLeft = rightEdge - SizeGraphicZoneWidth;
		if (graphicStyle == SizeGraphicStyle.MagnitudeBlocks) {
			DrawMagnitudeBlocks(dc, brushes, sizeBytes, isDirectory, graphicLeft, cellRect.Y, cellRect.Height, pixelsPerDip);
		} else if (graphicStyle == SizeGraphicStyle.RelativeBar) {
			DrawRelativeSizeBar(dc, brushes, sizeBytes, isDirectory, graphicLeft, cellRect.Y, cellRect.Height);
		}
	}

	private static FormattedText? CreateFittingFolderCountText(
		string fullCountText,
		long fileCount,
		double maxWidth,
		Typeface typeface,
		double fontSize,
		Brush brush,
		double pixelsPerDip
	) {
		FormattedText fullFt = new(
			fullCountText,
			CultureInfo.InvariantCulture,
			FlowDirection.LeftToRight,
			typeface,
			fontSize,
			brush,
			pixelsPerDip
		);
		if (fullFt.WidthIncludingTrailingWhitespace <= maxWidth) {
			return fullFt;
		}

		if (fileCount >= 1_000L) {
			string compactText = fileCount >= 1_000_000L
				? $"[{(fileCount / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture)}M]"
				: (fileCount >= 10_000L
					? $"[{(fileCount / 1_000.0).ToString("0", CultureInfo.InvariantCulture)}k]"
					: $"[{(fileCount / 1_000.0).ToString("0.#", CultureInfo.InvariantCulture)}k]");
			FormattedText compactFt = new(
				compactText,
				CultureInfo.InvariantCulture,
				FlowDirection.LeftToRight,
				typeface,
				fontSize,
				brush,
				pixelsPerDip
			);
			if (compactFt.WidthIncludingTrailingWhitespace <= maxWidth) {
				return compactFt;
			}
		}

		return null;
	}

	private static void DrawMagnitudeBlocks(
		DrawingContext dc,
		DetailsPaletteBrushes brushes,
		long sizeBytes,
		bool isDirectory,
		double slotLeft,
		double rowY,
		double rowHeight,
		double pixelsPerDip
	) {
		MagnitudeBlockSpec spec = FileFormatHelper.ComputeMagnitudeBlockSpec(sizeBytes);
		if (spec.FullBlockCount <= 0 && spec.TrailingPartialFillRatio <= 0.0) {
			return;
		}

		double invDpi = pixelsPerDip > 0.0 ? (1.0 / pixelsPerDip) : 1.0;
		double halfPx = 0.5 * invDpi;
		double snappedY = Math.Round((rowY + ((rowHeight - SizeBlockHeight) * 0.5)) * pixelsPerDip) * invDpi;
		double step = SizeBlockWidth + SizeBlockGap;

		Brush solidBrush = isDirectory ? brushes.FolderBlockSolid : brushes.FileBlockSolid;
		Brush partialFillBrush = isDirectory ? brushes.FolderBlockPartialFill : brushes.FileBlockPartialFill;
		Pen outlinePen = isDirectory ? brushes.FolderBlockOutlinePen : brushes.FileBlockOutlinePen;

		for (int i = 0; i < spec.FullBlockCount; i++) {
			double bx = Math.Round((slotLeft + (i * step)) * pixelsPerDip) * invDpi;
			dc.DrawRectangle(solidBrush, null, new Rect(bx, snappedY, SizeBlockWidth, SizeBlockHeight));
		}

		if (spec.TrailingPartialFillRatio > 0.0) {
			double tx = Math.Round((slotLeft + (spec.FullBlockCount * step)) * pixelsPerDip) * invDpi;
			double fillW = Math.Clamp(
				Math.Round((SizeBlockWidth - (2.0 * invDpi)) * spec.TrailingPartialFillRatio * pixelsPerDip) * invDpi,
				invDpi,
				Math.Max(invDpi, SizeBlockWidth - (2.0 * invDpi))
			);
			double innerH = Math.Max(invDpi, SizeBlockHeight - (2.0 * invDpi));
			dc.DrawRectangle(partialFillBrush, null, new Rect(tx + invDpi, snappedY + invDpi, fillW, innerH));

			Rect crispBorderRect = new(
				tx + halfPx,
				snappedY + halfPx,
				Math.Max(invDpi, SizeBlockWidth - invDpi),
				Math.Max(invDpi, SizeBlockHeight - invDpi)
			);
			dc.DrawRectangle(null, outlinePen, crispBorderRect);
		}
	}

	private void DrawRelativeSizeBar(
		DrawingContext dc,
		DetailsPaletteBrushes brushes,
		long sizeBytes,
		bool isDirectory,
		double slotLeft,
		double rowY,
		double rowHeight
	) {
		const double barHeight = 6.0;
		double barWidth = SizeGraphicZoneWidth - 2.0;
		double barY = rowY + ((rowHeight - barHeight) * 0.5);

		Rect trackRect = new(slotLeft, barY, barWidth, barHeight);
		dc.DrawRoundedRectangle(brushes.CapacityTrack, null, trackRect, 2.0, 2.0);

		long denom = cachedMaxEntryBytes;
		if (denom <= 0 || sizeBytes <= 0) {
			return;
		}

		double ratio = Math.Clamp((double)sizeBytes / denom, 0.0, 1.0);
		double fillW = Math.Max(2.0, barWidth * ratio);
		Brush fillBrush = isDirectory ? brushes.FolderBlockSolid : brushes.FileBlockSolid;
		dc.DrawRoundedRectangle(fillBrush, null, new Rect(slotLeft, barY, fillW, barHeight), 2.0, 2.0);
	}

	private static double MeasureSingleLineWidth(string text, Typeface typeface, double fontSize, double pixelsPerDip) {
		if (string.IsNullOrEmpty(text)) {
			return 0.0;
		}
		FormattedText ft = new(
			text,
			CultureInfo.CurrentUICulture,
			FlowDirection.LeftToRight,
			typeface,
			fontSize,
			Brushes.Black,
			pixelsPerDip
		);
		return ft.WidthIncludingTrailingWhitespace;
	}

	#endregion

	#region Keyboard Navigation & Type-Ahead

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
					idx => items[idx].Name,
					idx => !IsEntryHiddenByCollapsedGroup(idx)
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

		// 键盘菜单键（Apps）或 Shift+F10 打开当前焦点项或空白区右键菜单
		if (e.Key == Key.Apps || (shift && !ctrl && (e.Key == Key.F10 || e.SystemKey == Key.F10))) {
			bool hasSelectedFocus = sel.SelectedCount > 0 && (uint)sel.FocusedIndex < (uint)items.Length;
			Point localAnchor;
			if (hasSelectedFocus) {
				ScrollRowIntoView(sel.FocusedIndex);
				localAnchor = TryGetNameCellTextBounds(sel.FocusedIndex, out Rect cellBounds)
					? new Point(Math.Clamp(cellBounds.Left + 24.0, 8.0, Math.Max(8.0, RenderSize.Width - 16.0)), Math.Clamp(cellBounds.Bottom - 2.0, HeaderHeight + 4.0, Math.Max(HeaderHeight + 4.0, RenderSize.Height - 4.0)))
					: new Point(36.0, HeaderHeight + 24.0);
			} else {
				localAnchor = new Point(36.0, HeaderHeight + 24.0);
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

		int pageRows = Math.Max(1, (int)Math.Floor(Math.Max(RowHeight, RenderSize.Height - HeaderHeight) / RowHeight) - 1);
		int cur = sel.FocusedIndex >= 0 && sel.FocusedIndex < items.Length ? sel.FocusedIndex : 0;
		int target = -1;

		switch (e.Key) {
			case Key.Down:
				target = sel.FocusedIndex < 0 ? FindFirstVisibleEntryIndex() : StepVisibleEntryIndex(cur, 1);
				break;
			case Key.Up:
				target = sel.FocusedIndex < 0 ? FindFirstVisibleEntryIndex() : StepVisibleEntryIndex(cur, -1);
				break;
			case Key.Home:
				target = FindFirstVisibleEntryIndex();
				break;
			case Key.End:
				target = FindLastVisibleEntryIndex();
				break;
			case Key.PageDown:
				target = StepVisibleEntryIndex(cur, pageRows);
				break;
			case Key.PageUp:
				target = StepVisibleEntryIndex(cur, -pageRows);
				break;
			case Key.Space:
				if (ctrl) {
					sel.ToggleAt(cur);
				} else if (!sel.IsSelected(cur)) {
					sel.SelectSingle(cur);
				}
				e.Handled = true;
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
			idx => items[idx].Name,
			idx => !IsEntryHiddenByCollapsedGroup(idx)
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

	#region Hit Testing

	public int HitTestRowIndex(double screenY) {
		if (screenY <= HeaderHeight || screenY > RenderSize.Height) {
			return -1;
		}
		double docY = screenY - HeaderHeight + VerticalOffset;
		HitTestBodyDocumentY(docY, out int hitRow, out _);
		return hitRow;
	}

	private int ComputeColumnReorderInsertIndex(double screenX) {
		IReadOnlyList<DetailsColumnDefinition> cols = ColumnLayout?.VisibleColumns ?? [];
		if (cols.Count == 0) {
			return -1;
		}

		double x = -HorizontalOffset;
		for (int i = 0; i < cols.Count; i++) {
			double mid = x + (cols[i].Width * 0.5);
			if (screenX < mid) {
				return i;
			}
			x += cols[i].Width;
		}
		return cols.Count;
	}

	private bool IsEntryHiddenByCollapsedGroup(int entryIndex) {
		if (!HasActiveGroups || groupMetrics.Length == 0) {
			return false;
		}
		int lo = 0;
		int hi = groupMetrics.Length - 1;
		while (lo <= hi) {
			int mid = (lo + hi) >> 1;
			ref readonly DetailsGroupMetric gm = ref groupMetrics[mid];
			if (entryIndex < gm.StartIndex) {
				hi = mid - 1;
			} else if (entryIndex >= gm.StartIndex + gm.Count) {
				lo = mid + 1;
			} else {
				return gm.IsCollapsed;
			}
		}
		return false;
	}

	private int FindFirstVisibleEntryIndex() {
		int total = ItemCount;
		for (int i = 0; i < total; i++) {
			if (!IsEntryHiddenByCollapsedGroup(i)) {
				return i;
			}
		}
		return total > 0 ? 0 : -1;
	}

	private int FindLastVisibleEntryIndex() {
		int total = ItemCount;
		for (int i = total - 1; i >= 0; i--) {
			if (!IsEntryHiddenByCollapsedGroup(i)) {
				return i;
			}
		}
		return total > 0 ? total - 1 : -1;
	}

	private int StepVisibleEntryIndex(int currentIndex, int deltaSteps) {
		int total = ItemCount;
		if (total <= 0) {
			return -1;
		}
		if (!HasActiveGroups || groupMetrics.Length == 0) {
			return Math.Clamp(currentIndex + deltaSteps, 0, total - 1);
		}

		int dir = deltaSteps >= 0 ? 1 : -1;
		int remaining = Math.Abs(deltaSteps);
		int best = Math.Clamp(currentIndex, 0, total - 1);
		if (IsEntryHiddenByCollapsedGroup(best)) {
			int firstVis = FindFirstVisibleEntryIndex();
			if (firstVis >= 0) {
				best = firstVis;
			}
		}

		int probe = best;
		while (remaining > 0) {
			probe += dir;
			if ((uint)probe >= (uint)total) {
				break;
			}
			if (!IsEntryHiddenByCollapsedGroup(probe)) {
				best = probe;
				remaining--;
			}
		}
		return best;
	}

	internal static double GetRowHighlightDocumentLeft(IReadOnlyList<DetailsColumnDefinition> cols, double rowDocRight) {
		if (cols.Count > 0 && cols[0].Kind == DetailsColumnKind.RowNumber && cols[0].Width < rowDocRight) {
			return cols[0].Width;
		}
		return 0.0;
	}

	internal static bool ShouldStartMarqueeOnRowMouseDown(
		bool hitRowContent,
		bool wasRowAlreadySelected,
		bool ctrlHeld
	) => !hitRowContent && (!wasRowAlreadySelected || ctrlHeld);

	internal bool IsPointOnRowContent(int rowIndex, double screenX) {
		FileEntry[] items = Entries;
		IReadOnlyList<DetailsColumnDefinition> cols = ColumnLayout?.VisibleColumns ?? [];
		if (items is null || (uint)rowIndex >= (uint)items.Length || cols.Count == 0) {
			return false;
		}

		double docX = screenX + HorizontalOffset;
		if (docX < 0.0) {
			return false;
		}

		double colDocLeft = 0.0;
		DetailsColumnDefinition? hitCol = null;
		for (int i = 0; i < cols.Count; i++) {
			double colDocRight = colDocLeft + cols[i].Width;
			if (docX >= colDocLeft && docX < colDocRight) {
				hitCol = cols[i];
				break;
			}
			colDocLeft = colDocRight;
		}

		if (hitCol is null || hitCol.Kind == DetailsColumnKind.RowNumber) {
			return false;
		}

		double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
		if (pixelsPerDip <= 0.0) {
			pixelsPerDip = 1.0;
		}
		if (!TryGetCellContentHorizontalBounds(rowIndex, hitCol, colDocLeft, pixelsPerDip, out double contentLeft, out double contentRight)) {
			return false;
		}

		const double HitTolerance = 2.0;
		double cellMin = colDocLeft;
		double cellMax = colDocLeft + hitCol.Width;
		double hitLeft = Math.Max(cellMin, contentLeft - HitTolerance);
		double hitRight = Math.Min(cellMax, contentRight + HitTolerance);
		return docX >= hitLeft && docX <= hitRight;
	}

	internal bool TryGetCellContentHorizontalBounds(
		int rowIndex,
		DetailsColumnDefinition col,
		double colDocLeft,
		double pixelsPerDip,
		out double contentDocLeft,
		out double contentDocRight
	) {
		contentDocLeft = 0.0;
		contentDocRight = 0.0;

		FileEntry[] items = Entries;
		if (items is null || (uint)rowIndex >= (uint)items.Length) {
			return false;
		}

		ref readonly FileEntry entry = ref items[rowIndex];
		double colDocRight = colDocLeft + col.Width;
		double innerLeft = colDocLeft + CellHorizontalPadding;
		double innerRight = colDocRight - CellHorizontalPadding;
		double availWidth = innerRight - innerLeft;
		if (availWidth <= 4.0) {
			return false;
		}

		AppSettingsModel settings = AppSettingsService.Instance.Model;
		const double metaFontSize = 12.0;

		switch (col.Kind) {
			case DetailsColumnKind.RowNumber:
				return false;

			case DetailsColumnKind.Name: {
				double branchIndent = GetBranchNameIndent(in entry);
				double iconLeft = innerLeft + branchIndent;
				double iconRight = Math.Min(innerRight, iconLeft + RowIconSize);
				double textLeft = iconLeft + RowIconSize + 8.0;
				double nameAvail = innerRight - textLeft;

				contentDocLeft = iconLeft;
				contentDocRight = iconRight;

				if (nameAvail > 6.0 && !string.IsNullOrEmpty(entry.Name)) {
					bool applyListColorFilter = settings.EnableColorFilters && settings.ApplyColorFilterToFileList;
					ResolvedColorFilterStyle rowColorStyle = applyListColorFilter
						? FileNameColorFilterService.Instance.ResolveEntryStyle(in entry, settings, ThemeManager.Instance.IsDark, DateTime.Now)
						: ResolvedColorFilterStyle.None;
					Typeface nameTypeface = (rowColorStyle.IsBold || (!rowColorStyle.IsMatched && entry.IsOverlongPath))
						? cachedSemiBoldTypeface
						: cachedTypeface;

					GitRepositorySnapshot? gitSnap = GitSnapshot;
					bool hasGitBadge = gitSnap is not null && gitSnap.IsRepository && gitSnap.TryGetBadge(entry.FullPath, out _);
					double reservedGitWidth = (hasGitBadge && nameAvail > 36.0) ? 18.0 : 0.0;
					double maxNameWidth = Math.Max(6.0, nameAvail - reservedGitWidth);
					double measuredW = MeasureSingleLineWidth(entry.Name, nameTypeface, Math.Max(12, RowFontSize), pixelsPerDip);
					double drawnW = Math.Min(maxNameWidth, measuredW);
					contentDocRight = Math.Max(contentDocRight, textLeft + drawnW);
				}
				return contentDocRight > contentDocLeft;
			}

			case DetailsColumnKind.Type:
				return TryMeasureAlignedTextBounds(
					FileIconService.Instance.GetTypeDescription(in entry),
					cachedTypeface,
					metaFontSize,
					innerLeft,
					innerRight,
					rightAligned: false,
					pixelsPerDip,
					out contentDocLeft,
					out contentDocRight
				);

			case DetailsColumnKind.Size: {
				if (entry.Kind == FileEntryKind.Drive || ColumnLayout?.IsThisPcMode == true) {
					if (entry.SizeBytes < 0) {
						return false;
					}
					return TryMeasureAlignedTextBounds(
						FileFormatHelper.FormatSize(entry.SizeBytes),
						cachedTypeface,
						metaFontSize,
						innerLeft,
						innerRight,
						rightAligned: true,
						pixelsPerDip,
						out contentDocLeft,
						out contentDocRight
					);
				}

				bool isDirectory = entry.Kind == FileEntryKind.Directory;
				long sizeBytes;
				FolderSizeMetrics dirMetrics = default;
				if (isDirectory) {
					if (FolderSizeService.Instance.TryGetCachedMetrics(entry.FullPath, out dirMetrics)) {
						sizeBytes = dirMetrics.TotalBytes;
					} else if (entry.SizeBytes >= 0) {
						sizeBytes = entry.SizeBytes;
					} else {
						return false;
					}
				} else {
					sizeBytes = entry.SizeBytes;
					if (sizeBytes < 0) {
						return false;
					}
				}

				SizeGraphicStyle graphicStyle = settings.SizeGraphicStyle;
				bool showGraphicSlot = graphicStyle != SizeGraphicStyle.None && col.Width >= 100.0 && sizeBytes > 0;
				double textRight = showGraphicSlot
					? (innerRight - SizeGraphicZoneWidth - SizeGraphicTextGap)
					: innerRight;
				double availTextWidth = textRight - innerLeft;
				if (availTextWidth <= 6.0) {
					if (!showGraphicSlot) {
						return false;
					}
					contentDocLeft = innerRight - SizeGraphicZoneWidth;
					contentDocRight = innerRight;
					return true;
				}

				string rawSizeStr = FileFormatHelper.FormatSizeByMode(sizeBytes, settings.SizeUnitMode);
				string sizeText = (isDirectory && dirMetrics.IsPartialInProgress) ? ("~" + rawSizeStr) : rawSizeStr;
				double actualSizeWidth = Math.Min(availTextWidth, MeasureSingleLineWidth(sizeText, cachedTypeface, metaFontSize, pixelsPerDip));
				double leftMost = textRight - actualSizeWidth;

				if (isDirectory && settings.ShowFolderFileCount) {
					double countRight = textRight - actualSizeWidth - 6.0;
					double countAvailWidth = countRight - innerLeft;
					if (countAvailWidth >= 20.0) {
						string fullCountText = $"[{dirMetrics.FileCount.ToString("N0", CultureInfo.InvariantCulture)}]";
						FormattedText? chosenCountFt = CreateFittingFolderCountText(
							fullCountText,
							dirMetrics.FileCount,
							countAvailWidth,
							cachedTypeface,
							metaFontSize,
							Brushes.Black,
							pixelsPerDip
						);
						if (chosenCountFt is not null) {
							leftMost = Math.Min(leftMost, countRight - chosenCountFt.WidthIncludingTrailingWhitespace);
						}
					}
				}

				contentDocLeft = Math.Max(innerLeft, leftMost);
				contentDocRight = showGraphicSlot ? innerRight : textRight;
				return contentDocRight > contentDocLeft;
			}

			case DetailsColumnKind.DriveFreeSpace:
				if (entry.Kind != FileEntryKind.Drive) {
					return false;
				}
				if (entry.IsDriveSpaceUnchecked) {
					return TryMeasureAlignedTextBounds("未检查", cachedTypeface, metaFontSize, innerLeft, innerRight, rightAligned: true, pixelsPerDip, out contentDocLeft, out contentDocRight);
				}
				if (!entry.IsDriveOnline || entry.DriveFreeBytes < 0) {
					return false;
				}
				return TryMeasureAlignedTextBounds(
					FileFormatHelper.FormatSize(entry.DriveFreeBytes),
					cachedTypeface,
					metaFontSize,
					innerLeft,
					innerRight,
					rightAligned: true,
					pixelsPerDip,
					out contentDocLeft,
					out contentDocRight
				);

			case DetailsColumnKind.DriveUsageBar:
				if (entry.Kind != FileEntryKind.Drive) {
					return false;
				}
				if (entry.IsDriveSpaceUnchecked) {
					return TryMeasureAlignedTextBounds("未检查", cachedTypeface, metaFontSize, innerLeft, innerRight, rightAligned: false, pixelsPerDip, out contentDocLeft, out contentDocRight);
				}
				if (entry.IsDriveOnline && entry.SizeBytes > 0) {
					contentDocLeft = innerLeft;
					contentDocRight = innerRight;
					return true;
				}
				if (!entry.IsDriveOnline) {
					return TryMeasureAlignedTextBounds(
						"未连接",
						cachedTypeface,
						metaFontSize,
						innerLeft,
						innerRight,
						rightAligned: false,
						pixelsPerDip,
						out contentDocLeft,
						out contentDocRight
					);
				}
				return false;

			case DetailsColumnKind.DriveUsedSpace:
				if (entry.Kind != FileEntryKind.Drive) {
					return false;
				}
				if (entry.IsDriveSpaceUnchecked) {
					return TryMeasureAlignedTextBounds("未检查", cachedTypeface, metaFontSize, innerLeft, innerRight, rightAligned: true, pixelsPerDip, out contentDocLeft, out contentDocRight);
				}
				return entry.DriveUsedBytes >= 0 && TryMeasureAlignedTextBounds(
					FileFormatHelper.FormatSize(entry.DriveUsedBytes),
					cachedTypeface,
					metaFontSize,
					innerLeft,
					innerRight,
					rightAligned: true,
					pixelsPerDip,
					out contentDocLeft,
					out contentDocRight
				);

			case DetailsColumnKind.DriveUsedPercent:
				return entry.Kind == FileEntryKind.Drive
					&& entry.IsDriveOnline
					&& entry.SizeBytes > 0
					&& entry.DriveFreeBytes >= 0
					&& TryMeasureAlignedTextBounds(
						$"{entry.DriveUsedRatio * 100.0:0.#}%",
						cachedTypeface,
						metaFontSize,
						innerLeft,
						innerRight,
						rightAligned: true,
						pixelsPerDip,
						out contentDocLeft,
						out contentDocRight
					);

			case DetailsColumnKind.DriveFileSystem:
				return entry.Kind == FileEntryKind.Drive
					&& !string.IsNullOrEmpty(entry.DriveFormat)
					&& TryMeasureAlignedTextBounds(
						entry.DriveFormat,
						cachedTypeface,
						metaFontSize,
						innerLeft,
						innerRight,
						rightAligned: false,
						pixelsPerDip,
						out contentDocLeft,
						out contentDocRight
					);

			case DetailsColumnKind.DriveVolumeSerial:
				return entry.Kind == FileEntryKind.Drive
					&& !string.IsNullOrEmpty(entry.DriveVolumeSerial)
					&& TryMeasureAlignedTextBounds(
						entry.DriveVolumeSerial,
						CachedMonoTypeface,
						metaFontSize,
						innerLeft,
						innerRight,
						rightAligned: false,
						pixelsPerDip,
						out contentDocLeft,
						out contentDocRight
					);

			case DetailsColumnKind.DriveClusterSize:
				return entry.Kind == FileEntryKind.Drive
					&& entry.DriveClusterSizeBytes > 0
					&& TryMeasureAlignedTextBounds(
						FormatDriveClusterSize(entry.DriveClusterSizeBytes),
						cachedTypeface,
						metaFontSize,
						innerLeft,
						innerRight,
						rightAligned: true,
						pixelsPerDip,
						out contentDocLeft,
						out contentDocRight
					);

			case DetailsColumnKind.ModifiedTime:
				return TryMeasureAlignedTextBounds(
					FileFormatHelper.FormatDateTime(entry.ModifiedTime),
					cachedTypeface,
					metaFontSize,
					innerLeft,
					innerRight,
					rightAligned: false,
					pixelsPerDip,
					out contentDocLeft,
					out contentDocRight
				);

			case DetailsColumnKind.CreatedTime:
				return TryMeasureAlignedTextBounds(
					FileFormatHelper.FormatDateTime(entry.CreatedTime),
					cachedTypeface,
					metaFontSize,
					innerLeft,
					innerRight,
					rightAligned: false,
					pixelsPerDip,
					out contentDocLeft,
					out contentDocRight
				);

			case DetailsColumnKind.ParentPath:
				return TryMeasureAlignedTextBounds(
					FormatParentDirectoryForDisplay(entry.FullPath, SearchBaseDirectoryPath),
					cachedTypeface,
					metaFontSize,
					innerLeft,
					innerRight,
					rightAligned: false,
					pixelsPerDip,
					out contentDocLeft,
					out contentDocRight
				);

			case DetailsColumnKind.ImageDimensions:
				if (entry.Kind != FileEntryKind.File) {
					return false;
				}
				return TryMeasureAlignedTextBounds(
					FileExtendedMetadataService.Instance.QueryMetadata(in entry, true, false, false, autoQueue: false).DimensionsText,
					cachedTypeface,
					metaFontSize,
					innerLeft,
					innerRight,
					rightAligned: false,
					pixelsPerDip,
					out contentDocLeft,
					out contentDocRight
				);

			case DetailsColumnKind.MediaInfo:
				if (entry.Kind != FileEntryKind.File) {
					return false;
				}
				return TryMeasureAlignedTextBounds(
					FileExtendedMetadataService.Instance.QueryMetadata(in entry, false, true, false, autoQueue: false).MediaInfoText,
					cachedTypeface,
					metaFontSize,
					innerLeft,
					innerRight,
					rightAligned: false,
					pixelsPerDip,
					out contentDocLeft,
					out contentDocRight
				);

			case DetailsColumnKind.FileVersion:
				if (entry.Kind != FileEntryKind.File) {
					return false;
				}
				return TryMeasureAlignedTextBounds(
					FileExtendedMetadataService.Instance.QueryMetadata(in entry, false, false, true, autoQueue: false).FileVersionText,
					cachedTypeface,
					metaFontSize,
					innerLeft,
					innerRight,
					rightAligned: false,
					pixelsPerDip,
					out contentDocLeft,
					out contentDocRight
				);

			case DetailsColumnKind.FileHash: {
				if (entry.Kind != FileEntryKind.File) {
					return false;
				}
				string? hashHex = FileExtendedMetadataService.Instance.GetCachedHash(
					in entry,
					settings.PreferredHashAlgorithm,
					out bool isHashing
				);
				if (isHashing) {
					return TryMeasureAlignedTextBounds("计算中...", cachedTypeface, metaFontSize, innerLeft, innerRight, false, pixelsPerDip, out contentDocLeft, out contentDocRight);
				}
				if (string.IsNullOrEmpty(hashHex)) {
					return false;
				}
				return TryMeasureAlignedTextBounds(hashHex, CachedMonoTypeface, metaFontSize, innerLeft, innerRight, false, pixelsPerDip, out contentDocLeft, out contentDocRight);
			}

			case DetailsColumnKind.PluginInfo: {
				string? pluginVal = PluginManagerService.Instance.QueryOrQueueColumnValue(in entry, out bool isPending);
				if (isPending || string.IsNullOrEmpty(pluginVal)) {
					return false;
				}
				return TryMeasureAlignedTextBounds(pluginVal, cachedTypeface, metaFontSize, innerLeft, innerRight, false, pixelsPerDip, out contentDocLeft, out contentDocRight);
			}

			default:
				return false;
		}
	}

	private static bool TryMeasureAlignedTextBounds(
		string? text,
		Typeface typeface,
		double fontSize,
		double innerLeft,
		double innerRight,
		bool rightAligned,
		double pixelsPerDip,
		out double contentLeft,
		out double contentRight
	) {
		contentLeft = 0.0;
		contentRight = 0.0;
		double availWidth = innerRight - innerLeft;
		if (availWidth <= 4.0 || string.IsNullOrEmpty(text)) {
			return false;
		}

		double drawnWidth = Math.Min(availWidth, MeasureSingleLineWidth(text, typeface, fontSize, pixelsPerDip));
		if (drawnWidth <= 0.0) {
			return false;
		}

		if (rightAligned) {
			contentRight = innerRight;
			contentLeft = innerRight - drawnWidth;
		} else {
			contentLeft = innerLeft;
			contentRight = innerLeft + drawnWidth;
		}
		return true;
	}

	internal bool IsInRowNumberColumn(double screenX) {
		IReadOnlyList<DetailsColumnDefinition> cols = ColumnLayout?.VisibleColumns ?? [];
		int colIdx = HitTestHeaderColumnIndex(screenX);
		return (uint)colIdx < (uint)cols.Count && cols[colIdx].Kind == DetailsColumnKind.RowNumber;
	}

	private int HitTestHeaderColumnIndex(double screenX) {
		IReadOnlyList<DetailsColumnDefinition> cols = ColumnLayout?.VisibleColumns ?? [];
		double x = -HorizontalOffset;
		for (int i = 0; i < cols.Count; i++) {
			double right = x + cols[i].Width;
			if (screenX >= x && screenX < right) {
				return i;
			}
			x = right;
		}
		return -1;
	}

	private bool TryHitColumnDivider(double screenX, out DetailsColumnDefinition? column) {
		column = null;
		IReadOnlyList<DetailsColumnDefinition> cols = ColumnLayout?.VisibleColumns ?? [];
		double x = -HorizontalOffset;
		for (int i = 0; i < cols.Count; i++) {
			x += cols[i].Width;
			if (Math.Abs(screenX - x) <= ColumnDividerHitRadius) {
				column = cols[i];
				return true;
			}
		}
		return false;
	}

	#endregion

	#region IScrollInfo

	public bool CanVerticallyScroll { get; set; }

	public bool CanHorizontallyScroll { get; set; }

	public double ExtentWidth => extent.Width;

	public double ExtentHeight => extent.Height;

	public double ViewportWidth => viewport.Width;

	public double ViewportHeight => viewport.Height;

	public double HorizontalOffset { get; private set; }

	public double VerticalOffset { get; private set; }

	public ScrollViewer? ScrollOwner { get; set; }

	public void LineUp() => SetVerticalOffset(VerticalOffset - RowHeight);

	public void LineDown() => SetVerticalOffset(VerticalOffset + RowHeight);

	public void LineLeft() => SetHorizontalOffset(HorizontalOffset - 24.0);

	public void LineRight() => SetHorizontalOffset(HorizontalOffset + 24.0);

	public void PageUp() => SetVerticalOffset(VerticalOffset - Math.Max(RowHeight, viewport.Height - RowHeight));

	public void PageDown() => SetVerticalOffset(VerticalOffset + Math.Max(RowHeight, viewport.Height - RowHeight));

	public void PageLeft() => SetHorizontalOffset(HorizontalOffset - viewport.Width);

	public void PageRight() => SetHorizontalOffset(HorizontalOffset + viewport.Width);

	public void MouseWheelUp() {
		if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) {
			MouseWheelLeft();
			return;
		}
		SetVerticalOffset(VerticalOffset - (RowHeight * 3.0));
	}

	public void MouseWheelDown() {
		if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) {
			MouseWheelRight();
			return;
		}
		SetVerticalOffset(VerticalOffset + (RowHeight * 3.0));
	}

	public void MouseWheelLeft() => SetHorizontalOffset(HorizontalOffset - 64.0);

	public void MouseWheelRight() => SetHorizontalOffset(HorizontalOffset + 64.0);

	public void SetHorizontalOffset(double offset) {
		double max = Math.Max(0.0, extent.Width - viewport.Width);
		double clamped = Math.Clamp(double.IsNaN(offset) ? 0.0 : offset, 0.0, max);
		if (Math.Abs(clamped - HorizontalOffset) > 0.01) {
			HorizontalOffset = clamped;
			ScrollOwner?.InvalidateScrollInfo();
			InvalidateVisual();
			ViewportOrLayoutChanged?.Invoke();
		}
	}

	public void SetVerticalOffset(double offset) {
		double max = Math.Max(0.0, extent.Height - viewport.Height);
		double clamped = Math.Clamp(double.IsNaN(offset) ? 0.0 : offset, 0.0, max);
		if (Math.Abs(clamped - VerticalOffset) > 0.01) {
			VerticalOffset = clamped;
			ScrollOwner?.InvalidateScrollInfo();
			InvalidateVisual();
			ViewportOrLayoutChanged?.Invoke();
		}
	}

	public Rect MakeVisible(Visual visual, Rect rectangle) => rectangle;

	#endregion

	private DetailsPaletteBrushes EnsurePaletteBrushes() {
		ExplorerPalette p = ThemeManager.Instance.Palette;
		if (paletteBrushes is not null && p == cachedPalette) {
			return paletteBrushes;
		}
		cachedPalette = p;
		paletteBrushes = new DetailsPaletteBrushes(p, ThemeManager.Instance.IsDark);
		return paletteBrushes;
	}

	private sealed class DetailsPaletteBrushes {
		public SolidColorBrush Surface { get; }
		public SolidColorBrush RowAlternate { get; }
		public SolidColorBrush HeaderBackground { get; }
		public SolidColorBrush RowHover { get; }
		public SolidColorBrush RowSelected { get; }
		public SolidColorBrush RowSelectedInactive { get; }
		public SolidColorBrush MarqueeFill { get; }
		public SolidColorBrush DropTargetFill { get; }
		public SolidColorBrush TextPrimary { get; }
		public SolidColorBrush TextSecondary { get; }
		public SolidColorBrush TextMuted { get; }
		public SolidColorBrush Accent { get; }
		public SolidColorBrush CapacityTrack { get; }
		public SolidColorBrush DangerText { get; }
		public SolidColorBrush WarningIcon { get; }
		public SolidColorBrush FolderBlockSolid { get; }
		public SolidColorBrush FolderBlockPartialFill { get; }
		public SolidColorBrush FileBlockSolid { get; }
		public SolidColorBrush FileBlockPartialFill { get; }
		public SolidColorBrush GitModified { get; }
		public SolidColorBrush GitAdded { get; }
		public SolidColorBrush GitUntracked { get; }
		public SolidColorBrush GitDeleted { get; }
		public SolidColorBrush HighlightStrongBg { get; }
		public SolidColorBrush HighlightStrongText { get; }
		public SolidColorBrush HighlightSoftBg { get; }
		public SolidColorBrush HighlightSoftText { get; }

		private readonly SolidColorBrush folderTint;
		private readonly SolidColorBrush driveTint;
		private readonly SolidColorBrush codeTint;
		private readonly SolidColorBrush configTint;
		private readonly SolidColorBrush dataTint;
		private readonly SolidColorBrush documentTint;
		private readonly SolidColorBrush archiveTint;
		private readonly SolidColorBrush mediaTint;
		private readonly SolidColorBrush executableTint;

		public Pen HeaderDividerPen { get; }
		public Pen HeaderBottomBorderPen { get; }
		public Pen GridLinePen { get; }
		public Pen FocusOutlinePen { get; }
		public Pen MarqueeBorderPen { get; }
		public Pen DropTargetPen { get; }
		public Pen FolderBlockOutlinePen { get; }
		public Pen FileBlockOutlinePen { get; }

		public DetailsPaletteBrushes(ExplorerPalette p, bool isDark) {
			Surface = CreateFrozen(p.Surface);
			RowAlternate = CreateFrozen(p.RowAlternate);
			HeaderBackground = CreateFrozen(p.HeaderBackground);
			RowHover = CreateFrozen(p.RowHover);
			RowSelected = CreateFrozen(p.RowSelected);
			RowSelectedInactive = CreateFrozen(p.RowSelectedInactive);
			MarqueeFill = CreateFrozen(p.SelectionMarqueeFill);
			DropTargetFill = CreateFrozen(Color.FromArgb((byte)(isDark ? 64 : 44), p.Accent.R, p.Accent.G, p.Accent.B));
			TextPrimary = CreateFrozen(p.TextPrimary);
			TextSecondary = CreateFrozen(p.TextSecondary);
			TextMuted = CreateFrozen(p.TextMuted);
			Accent = CreateFrozen(p.Accent);
			CapacityTrack = CreateFrozen(isDark ? Color.FromRgb(45, 50, 61) : Color.FromRgb(226, 230, 237));
			DangerText = CreateFrozen(isDark ? Color.FromRgb(248, 113, 113) : Color.FromRgb(220, 38, 38));
			WarningIcon = CreateFrozen(isDark ? Color.FromRgb(251, 191, 36) : Color.FromRgb(217, 119, 6));

			FolderBlockSolid = CreateFrozen(isDark ? Color.FromRgb(186, 141, 56) : Color.FromRgb(202, 138, 26));
			FolderBlockPartialFill = CreateFrozen(isDark ? Color.FromRgb(120, 91, 38) : Color.FromRgb(238, 198, 118));
			FileBlockSolid = CreateFrozen(isDark ? Color.FromRgb(36, 128, 212) : Color.FromRgb(37, 99, 235));
			FileBlockPartialFill = CreateFrozen(isDark ? Color.FromRgb(23, 84, 142) : Color.FromRgb(147, 197, 253));

			GitModified = CreateFrozen(isDark ? Color.FromRgb(251, 191, 36) : Color.FromRgb(180, 83, 9));
			GitAdded = CreateFrozen(isDark ? Color.FromRgb(52, 211, 153) : Color.FromRgb(21, 128, 61));
			GitUntracked = CreateFrozen(isDark ? Color.FromRgb(96, 165, 250) : Color.FromRgb(37, 99, 235));
			GitDeleted = CreateFrozen(isDark ? Color.FromRgb(248, 113, 113) : Color.FromRgb(220, 38, 38));
			HighlightStrongBg = CreateFrozen(isDark ? Color.FromRgb(234, 179, 8) : Color.FromRgb(253, 224, 71));
			HighlightStrongText = CreateFrozen(Color.FromRgb(17, 24, 39));
			HighlightSoftBg = CreateFrozen(isDark ? Color.FromRgb(90, 70, 20) : Color.FromRgb(254, 240, 138));
			HighlightSoftText = CreateFrozen(isDark ? Color.FromRgb(254, 240, 138) : Color.FromRgb(113, 63, 18));

			folderTint = CreateFrozen(p.FolderIcon);
			driveTint = CreateFrozen(p.Accent);
			codeTint = CreateFrozen(isDark ? Color.FromRgb(56, 189, 248) : Color.FromRgb(2, 132, 199));
			configTint = CreateFrozen(isDark ? Color.FromRgb(148, 163, 184) : Color.FromRgb(100, 116, 139));
			dataTint = CreateFrozen(isDark ? Color.FromRgb(52, 211, 153) : Color.FromRgb(21, 128, 61));
			documentTint = CreateFrozen(isDark ? Color.FromRgb(147, 197, 253) : Color.FromRgb(37, 99, 235));
			archiveTint = CreateFrozen(isDark ? Color.FromRgb(251, 146, 60) : Color.FromRgb(194, 65, 12));
			mediaTint = CreateFrozen(isDark ? Color.FromRgb(244, 114, 182) : Color.FromRgb(190, 24, 93));
			executableTint = CreateFrozen(isDark ? Color.FromRgb(192, 132, 252) : Color.FromRgb(126, 34, 206));

			HeaderDividerPen = CreateFrozenPen(p.GridBorder, 1.0);
			HeaderBottomBorderPen = CreateFrozenPen(p.GridBorder, 1.0);
			GridLinePen = CreateFrozenPen(Color.FromArgb(isDark ? (byte)150 : (byte)165, p.GridBorder.R, p.GridBorder.G, p.GridBorder.B), 1.0);
			FocusOutlinePen = CreateFrozenPen(Color.FromArgb(140, p.Accent.R, p.Accent.G, p.Accent.B), 1.0);
			MarqueeBorderPen = CreateFrozenPen(p.SelectionMarqueeStroke, 1.0);
			DropTargetPen = CreateFrozenPen(p.Accent, 1.5);
			FolderBlockOutlinePen = CreateFrozenPen(isDark ? Color.FromRgb(218, 168, 72) : Color.FromRgb(180, 116, 16), 1.0);
			FileBlockOutlinePen = CreateFrozenPen(isDark ? Color.FromRgb(64, 162, 248) : Color.FromRgb(29, 78, 216), 1.0);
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
