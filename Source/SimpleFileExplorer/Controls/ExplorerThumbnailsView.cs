using RW.Icons;
using SimpleFileExplorer.Framework.Configs;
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
using System.Windows.Threading;

namespace SimpleFileExplorer.Controls;

/// <summary>
/// 自研像素级滚动虚拟化缩略图网格视图（M10）：
/// 1. 10 万级目录仅绘制视口内可见的 20~40 张卡片，零容器开销；
/// 2. 支持 <c>Ctrl + 滚轮</c> 与 Surface 双指捏合无级连续调节卡片尺寸（<c>96..280 DIP</c>，文本严格锁定 <c>10 / 12 / 14</c> 正偶数字号阶梯）；
/// 3. 后台零锁异步解码缩略图，图片卡片右下角直接叠加像素分辨率角标（如 <c>1920×1080</c>），完整支持二维几何虚线框选、二维方向键流、原位 <c>F2</c> 重命名与原生 OLE 拖拽。
/// </summary>
public sealed class ExplorerThumbnailsView : FrameworkElement, IScrollInfo {
	public const int MinCardSize = ThumbnailSizePresetModel.MinDimension;
	public const int MaxCardSize = ThumbnailSizePresetModel.MaxDimension;
	public const int DefaultCardSize = ThumbnailSizePresetModel.DefaultWidth;
	public const int DefaultCardHeight = ThumbnailSizePresetModel.DefaultHeight;

	private static double OuterPadding => AppSettingsService.Instance.Model.UiSpacing.ThumbnailOuterPadding;
	private static double CardGap => AppSettingsService.Instance.Model.UiSpacing.ThumbnailCardGap;
	private static double CardInnerPadding => AppSettingsService.Instance.Model.UiSpacing.ThumbnailCardInnerPadding;
	private static double TitleTopSpacing => AppSettingsService.Instance.Model.UiSpacing.ThumbnailTitleTopSpacing;
	private const double MarqueeStartThreshold = 4.0;

	public static readonly DependencyProperty EntriesProperty = DependencyProperty.Register(
		nameof(Entries),
		typeof(FileEntry[]),
		typeof(ExplorerThumbnailsView),
		new PropertyMetadata(Array.Empty<FileEntry>(), OnEntriesChanged)
	);

	public static readonly DependencyProperty HighlightQueryProperty = DependencyProperty.Register(
		nameof(HighlightQuery),
		typeof(string),
		typeof(ExplorerThumbnailsView),
		new PropertyMetadata(string.Empty, OnHighlightQueryChanged)
	);

	public static readonly DependencyProperty HighlightMatcherProperty = DependencyProperty.Register(
		nameof(HighlightMatcher),
		typeof(FileQueryMatcher),
		typeof(ExplorerThumbnailsView),
		new PropertyMetadata(null, OnHighlightQueryChanged)
	);

	public static readonly DependencyProperty SelectionModelProperty = DependencyProperty.Register(
		nameof(SelectionModel),
		typeof(FileSelectionModel),
		typeof(ExplorerThumbnailsView),
		new PropertyMetadata(null, OnSelectionModelChanged)
	);

	public static readonly DependencyProperty EmptyMessageProperty = DependencyProperty.Register(
		nameof(EmptyMessage),
		typeof(string),
		typeof(ExplorerThumbnailsView),
		new FrameworkPropertyMetadata("此文件夹为空", FrameworkPropertyMetadataOptions.AffectsRender)
	);

	public static readonly DependencyProperty IsErrorStateProperty = DependencyProperty.Register(
		nameof(IsErrorState),
		typeof(bool),
		typeof(ExplorerThumbnailsView),
		new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender)
	);

	public static readonly DependencyProperty CardSizeProperty = DependencyProperty.Register(
		nameof(CardSize),
		typeof(int),
		typeof(ExplorerThumbnailsView),
		new FrameworkPropertyMetadata(DefaultCardSize, FrameworkPropertyMetadataOptions.AffectsRender, OnCardSizeChanged)
	);

	public static readonly DependencyProperty CardHeightProperty = DependencyProperty.Register(
		nameof(CardHeight),
		typeof(int),
		typeof(ExplorerThumbnailsView),
		new FrameworkPropertyMetadata(DefaultCardHeight, FrameworkPropertyMetadataOptions.AffectsRender, OnCardSizeChanged)
	);

	public static readonly DependencyProperty StretchModeProperty = DependencyProperty.Register(
		nameof(StretchMode),
		typeof(ThumbnailStretchMode),
		typeof(ExplorerThumbnailsView),
		new FrameworkPropertyMetadata(ThumbnailStretchMode.UniformToFill, FrameworkPropertyMetadataOptions.AffectsRender)
	);

	public ThumbnailStretchMode StretchMode {
		get => (ThumbnailStretchMode)GetValue(StretchModeProperty);
		set => SetValue(StretchModeProperty, value);
	}

	public static readonly DependencyProperty CurrentDirectoryPathProperty = DependencyProperty.Register(
		nameof(CurrentDirectoryPath),
		typeof(string),
		typeof(ExplorerThumbnailsView),
		new PropertyMetadata(null)
	);

	public static readonly DependencyProperty GitSnapshotProperty = DependencyProperty.Register(
		nameof(GitSnapshot),
		typeof(GitRepositorySnapshot),
		typeof(ExplorerThumbnailsView),
		new FrameworkPropertyMetadata(GitRepositorySnapshot.NotARepository, FrameworkPropertyMetadataOptions.AffectsRender)
	);

	public static readonly DependencyProperty GroupSectionsProperty = DependencyProperty.Register(
		nameof(GroupSections),
		typeof(FileEntryGroupSection[]),
		typeof(ExplorerThumbnailsView),
		new PropertyMetadata(Array.Empty<FileEntryGroupSection>(), OnGroupSectionsChanged)
	);

	private readonly record struct ThumbGroupMetric(
		int GroupIndex,
		double HeaderTop,
		double HeaderBottom,
		double CardsTop,
		double CardsBottom,
		int StartIndex,
		int Count,
		int RowCount,
		bool IsCollapsed
	);

	private readonly record struct ThumbScrollAnchor(
		bool IsValid,
		bool IsAtTop,
		bool IsGroupHeader,
		int TargetIndex,
		double OffsetOrRatio,
		int ReferenceColumns,
		double ReferenceVerticalOffset
	) {
		public static ThumbScrollAnchor AtTop { get; } = new(true, true, false, 0, 0.0, -1, 0.0);

		public ThumbScrollAnchor InvalidateExactColumnMatch() =>
			ReferenceColumns > 0 ? (this with { ReferenceColumns = -1 }) : this;
	}

	private static readonly Typeface CachedMonoTypeface = new(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
	private Size extent;
	private Size viewport;

	private int hoverIndex = -1;
	private int hoverGroupIndex = -1;
	private ThumbGroupMetric[] groupMetrics = [];
	private ThumbScrollAnchor savedScrollAnchor = ThumbScrollAnchor.AtTop;
	private int lastLayoutColumns = -1;
	private bool hasStructuralChangeSinceAnchor;
	private bool preserveAnchorOnNextBuild;
	private int groupMetricsCachedCols = -1;
	private double groupMetricsCachedCardWidth = -1.0;
	private double groupMetricsCachedCardHeight = -1.0;
	private double groupedTotalExtentHeight;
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

	private readonly TypeAheadFindController typeAhead = new();
	private readonly VirtualItemToolTipController toolTipController;
	private readonly List<TextHighlightSpan> highlightSpanBuffer = [];
	private FileQueryMatcher highlightMatcher = FileQueryMatcher.Empty;
	private double pinchCardSizeAccumulator;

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
	private ThumbPaletteBrushes? paletteBrushes;
	private Typeface cachedTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
	private Typeface cachedSemiBoldTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

	public FileEntry[] Entries {
		get => (FileEntry[])GetValue(EntriesProperty);
		set => SetValue(EntriesProperty, value);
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

	public int CardSize {
		get => (int)GetValue(CardSizeProperty);
		set => SetValue(CardSizeProperty, value);
	}

	public int CardHeight {
		get => (int)GetValue(CardHeightProperty);
		set => SetValue(CardHeightProperty, value);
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

	public event Action<FileEntry>? ItemActivated;

	public event Action<ExplorerLocation>? OpenInNewTabRequested;

	public event Action? NavigateUpRequested;

	public event Action<int>? CardZoomDeltaRequested;

	public event Action? ViewportOrLayoutChanged;

	public event Action<FileDropRequest>? FilesDropped;

	public event Action<DragDropEffects>? DragOutCompleted;

	public event Action<DetailsContextMenuRequest>? ContextMenuRequested;

	public event Action<string>? GroupToggleCollapseRequested;

	public event Action<bool>? AllGroupsCollapseStateRequested;

	private readonly TouchTapHoldRecognizer touchRecognizer;

	public event Action<GroupHeaderContextMenuRequest>? GroupHeaderContextMenuRequested;

	public ExplorerThumbnailsView() {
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
	}

	private void OnTypeAheadStateChanged() {
		TypeAheadStateChanged?.Invoke(typeAhead.Query, typeAhead.HasMatch);
		InvalidateVisual();
	}

	private static void OnHighlightQueryChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is ExplorerThumbnailsView view) {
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
		ThumbnailCacheService.Instance.ThumbnailsUpdated += OnAsyncVisualsUpdated;
		FileIconService.Instance.NativeIconsLoaded += OnAsyncVisualsUpdated;
		ExplorerClipboardService.Instance.CutPathsChanged += OnSimpleRepaintNeeded;
		FileNameColorFilterService.Instance.StructureCacheUpdated += OnSimpleRepaintNeeded;
		AppSettingsService.Instance.SettingsChanged += OnSettingsChanged;

		FontFamily family = TextBlock.GetFontFamily(this);
		cachedTypeface = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
		cachedSemiBoldTypeface = new Typeface(family, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
		UpdateScrollMetrics();
		InvalidateVisual();
	}

	private void OnUnloaded(object sender, RoutedEventArgs e) {
		ThemeManager.Instance.ThemeChanged -= OnThemeChanged;
		ThumbnailCacheService.Instance.ThumbnailsUpdated -= OnAsyncVisualsUpdated;
		FileIconService.Instance.NativeIconsLoaded -= OnAsyncVisualsUpdated;
		ExplorerClipboardService.Instance.CutPathsChanged -= OnSimpleRepaintNeeded;
		FileNameColorFilterService.Instance.StructureCacheUpdated -= OnSimpleRepaintNeeded;
		AppSettingsService.Instance.SettingsChanged -= OnSettingsChanged;
		StopAutoScrollTimer();
		typeAhead.Clear();
		typeAhead.Dispose();
	}

	private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) {
		if (!IsVisible) {
			toolTipController.Hide();
		} else {
			InvalidateMeasure();
			UpdateScrollMetrics();
			InvalidateVisual();
		}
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
		hasStructuralChangeSinceAnchor = true;
		savedScrollAnchor = savedScrollAnchor.InvalidateExactColumnMatch();
		preserveAnchorOnNextBuild = VerticalOffset > 1.0;
		InvalidateGroupMetricsCache();
		if (!IsVisible) {
			return;
		}
		UpdateScrollMetrics();
		InvalidateVisual();
		ViewportOrLayoutChanged?.Invoke();
	}

	private void OnSimpleRepaintNeeded() {
		if (!Dispatcher.CheckAccess()) {
			_ = Dispatcher.BeginInvoke(DispatcherPriority.Render, InvalidateVisual);
			return;
		}
		InvalidateVisual();
	}

	private void OnAsyncVisualsUpdated(IReadOnlyList<string> updatedPaths) {
		FileEntry[] items = Entries;
		if (items is null || items.Length == 0 || RenderSize.Height <= 0.0 || !IsVisible) {
			return;
		}

		GridMetrics gm = ComputeGridMetrics(RenderSize.Width);
		(int firstIdx, int lastIdx) = GetVisibleItemRange(in gm, items.Length, RenderSize.Height);
		for (int i = firstIdx; i <= lastIdx; i++) {
			string itemPath = items[i].FullPath;
			for (int k = 0; k < updatedPaths.Count; k++) {
				if (string.Equals(itemPath, updatedPaths[k], StringComparison.OrdinalIgnoreCase)) {
					InvalidateVisual();
					return;
				}
			}
		}
	}

	private static void OnEntriesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is ExplorerThumbnailsView view) {
			view.typeAhead.Clear();
			view.hoverIndex = -1;
			view.hoverGroupIndex = -1;
			view.toolTipController.Hide();
			view.VerticalOffset = 0.0;
			view.savedScrollAnchor = ThumbScrollAnchor.AtTop;
			view.lastLayoutColumns = -1;
			view.hasStructuralChangeSinceAnchor = false;
			view.preserveAnchorOnNextBuild = false;
			view.InvalidateGroupMetricsCache();
			if (!view.IsVisible) {
				return;
			}
			view.InvalidateMeasure();
			view.UpdateScrollMetrics();
			view.InvalidateVisual();
		}
	}

	private static void OnGroupSectionsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is ExplorerThumbnailsView view) {
			view.hoverIndex = -1;
			view.hoverGroupIndex = -1;
			view.toolTipController.Hide();
			view.hasStructuralChangeSinceAnchor = true;
			view.savedScrollAnchor = view.savedScrollAnchor.InvalidateExactColumnMatch();
			view.preserveAnchorOnNextBuild = view.VerticalOffset > 1.0;
			view.InvalidateGroupMetricsCache();
			if (!view.IsVisible) {
				return;
			}
			view.InvalidateMeasure();
			view.UpdateScrollMetrics();
			view.InvalidateVisual();
		}
	}

	private static void OnCardSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is ExplorerThumbnailsView view) {
			view.hasStructuralChangeSinceAnchor = true;
			view.savedScrollAnchor = view.savedScrollAnchor.InvalidateExactColumnMatch();
			view.preserveAnchorOnNextBuild = view.VerticalOffset > 1.0;
			view.InvalidateGroupMetricsCache();
			if (!view.IsVisible) {
				return;
			}
			view.UpdateScrollMetrics();
			view.InvalidateVisual();
			view.ViewportOrLayoutChanged?.Invoke();
		}
	}

	private bool HasActiveGroups => GroupSections is { Length: > 0 };

	private void InvalidateGroupMetricsCache() {
		groupMetricsCachedCols = -1;
		groupMetricsCachedCardWidth = -1.0;
		groupMetricsCachedCardHeight = -1.0;
	}

	private void EnsureGroupMetrics(in GridMetrics gm) {
		FileEntryGroupSection[] sections = GroupSections;
		if (sections is null || sections.Length == 0) {
			groupMetrics = [];
			groupMetricsCachedCols = gm.Columns;
			groupMetricsCachedCardWidth = gm.CardWidth;
			groupMetricsCachedCardHeight = gm.CardHeight;
			groupedTotalExtentHeight = 0.0;
			return;
		}

		if (groupMetrics.Length == sections.Length
			&& groupMetricsCachedCols == gm.Columns
			&& Math.Abs(groupMetricsCachedCardWidth - gm.CardWidth) < 0.01
			&& Math.Abs(groupMetricsCachedCardHeight - gm.CardHeight) < 0.01) {
			return;
		}

		ThumbGroupMetric[] metrics = new ThumbGroupMetric[sections.Length];
		double curY = 6.0;
		for (int i = 0; i < sections.Length; i++) {
			ref readonly FileEntryGroupSection sec = ref sections[i];
			double hdrTop = curY;
			double hdrBottom = hdrTop + ExplorerGroupHeaderRenderer.GroupHeaderHeight;
			int rows = (!sec.IsCollapsed && sec.Count > 0)
				? ((sec.Count + gm.Columns - 1) / gm.Columns)
				: 0;
			double cardsTop = rows > 0 ? (hdrBottom + 4.0) : hdrBottom;
			double cardsHeight = rows > 0
				? ((rows * gm.CardHeight) + ((rows - 1) * CardGap))
				: 0.0;
			double cardsBottom = cardsTop + cardsHeight;

			metrics[i] = new ThumbGroupMetric(
				GroupIndex: i,
				HeaderTop: hdrTop,
				HeaderBottom: hdrBottom,
				CardsTop: cardsTop,
				CardsBottom: cardsBottom,
				StartIndex: sec.StartIndex,
				Count: sec.Count,
				RowCount: rows,
				IsCollapsed: sec.IsCollapsed
			);
			curY = cardsBottom + (sec.IsCollapsed ? 4.0 : 12.0);
		}

		groupMetrics = metrics;
		groupMetricsCachedCols = gm.Columns;
		groupMetricsCachedCardWidth = gm.CardWidth;
		groupMetricsCachedCardHeight = gm.CardHeight;
		groupedTotalExtentHeight = curY + OuterPadding;
	}

	private static void OnSelectionModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is not ExplorerThumbnailsView view) {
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

	private readonly record struct GridMetrics(
		int Columns,
		double CardWidth,
		double CardHeight,
		double PreviewHeight,
		double LabelZoneHeight,
		int LabelFontSize,
		double RowStride,
		double ColStride
	);

	private GridMetrics ComputeGridMetrics(double availableWidth) {
		double previewW = Math.Clamp(CardSize, MinCardSize, MaxCardSize);
		double previewH = Math.Clamp(
			CardHeight > 0 ? CardHeight : ThumbnailSizePresetModel.DeriveLegacyHeight(CardSize),
			MinCardSize,
			MaxCardSize
		);
		double innerPad = CardInnerPadding;
		double cw = Math.Max(MinCardSize, previewW + Math.Max(0.0, innerPad * 2.0));
		int labelFont = previewW >= 192.0 ? 14 : 12;
		double labelZoneH = labelFont == 14 ? 42.0 : 36.0;
		double titleTop = TitleTopSpacing;
		double ch = Math.Max(48.0, previewH + labelZoneH + Math.Max(0.0, innerPad) + Math.Max(0.0, titleTop) + 4.0);

		double gap = CardGap;
		double outer = OuterPadding;
		double colStride = Math.Max(24.0, cw + gap);
		double rowStride = Math.Max(24.0, ch + gap);
		double innerAvail = Math.Max(cw, availableWidth - (outer * 2.0));
		int cols = Math.Max(1, (int)Math.Floor((innerAvail + gap) / colStride));

		return new GridMetrics(
			Columns: cols,
			CardWidth: cw,
			CardHeight: ch,
			PreviewHeight: previewH,
			LabelZoneHeight: labelZoneH,
			LabelFontSize: labelFont,
			RowStride: rowStride,
			ColStride: colStride
		);
	}

	private int FindFirstVisibleGroupIndex(double documentY) {
		int lo = 0;
		int hi = groupMetrics.Length - 1;
		int firstCandidate = groupMetrics.Length;
		while (lo <= hi) {
			int mid = (lo + hi) >> 1;
			ref readonly ThumbGroupMetric m = ref groupMetrics[mid];
			if (Math.Max(m.CardsBottom, m.HeaderBottom) >= documentY) {
				firstCandidate = mid;
				hi = mid - 1;
			} else {
				lo = mid + 1;
			}
		}
		return firstCandidate;
	}

	private (int FirstIndex, int LastIndex) GetVisibleItemRange(in GridMetrics gm, int totalCount, double viewHeight) {
		if (totalCount <= 0 || viewHeight <= 0.0) {
			return (0, -1);
		}
		if (HasActiveGroups) {
			EnsureGroupMetrics(in gm);
			if (groupMetrics.Length > 0) {
				double vTop = VerticalOffset;
				double vBottom = VerticalOffset + viewHeight;
				int first = totalCount;
				int last = -1;
				int startGroup = FindFirstVisibleGroupIndex(vTop);
				for (int g = startGroup; g < groupMetrics.Length; g++) {
					ref readonly ThumbGroupMetric m = ref groupMetrics[g];
					if (m.HeaderTop > vBottom) {
						break;
					}
					if (m.IsCollapsed || m.Count <= 0 || m.RowCount <= 0 || m.CardsBottom < vTop || m.CardsTop > vBottom) {
						continue;
					}
					int firstLocalRow = Math.Max(0, (int)Math.Floor((vTop - m.CardsTop) / gm.RowStride));
					int lastLocalRow = Math.Min(m.RowCount - 1, (int)Math.Floor((vBottom - m.CardsTop) / gm.RowStride));
					int startLocal = Math.Clamp(firstLocalRow * gm.Columns, 0, m.Count - 1);
					int endLocal = Math.Clamp(((lastLocalRow + 1) * gm.Columns) - 1, 0, m.Count - 1);
					int gFirst = m.StartIndex + startLocal;
					int gLast = m.StartIndex + endLocal;
					if (gFirst < first) {
						first = gFirst;
					}
					if (gLast > last) {
						last = gLast;
					}
				}
				return first <= last ? (Math.Max(0, first), Math.Min(totalCount - 1, last)) : (0, -1);
			}
		}

		int totalRows = (totalCount + gm.Columns - 1) / gm.Columns;
		int firstRow = Math.Max(0, (int)Math.Floor((VerticalOffset - OuterPadding) / gm.RowStride));
		int lastRow = Math.Min(totalRows - 1, (int)Math.Floor((VerticalOffset + viewHeight - OuterPadding) / gm.RowStride));
		int firstIdx = Math.Min(totalCount - 1, firstRow * gm.Columns);
		int lastIdx = Math.Min(totalCount - 1, ((lastRow + 1) * gm.Columns) - 1);
		return (firstIdx, lastIdx);
	}

	private bool TryGetCardDocumentRect(in GridMetrics gm, int index, out Rect docRect) {
		if (!HasActiveGroups) {
			int row = index / gm.Columns;
			int col = index % gm.Columns;
			double x = OuterPadding + (col * gm.ColStride);
			double y = OuterPadding + (row * gm.RowStride);
			docRect = new Rect(x, y, gm.CardWidth, gm.CardHeight);
			return true;
		}

		EnsureGroupMetrics(in gm);
		int lo = 0;
		int hi = groupMetrics.Length - 1;
		while (lo <= hi) {
			int mid = (lo + hi) >> 1;
			ref readonly ThumbGroupMetric m = ref groupMetrics[mid];
			if (index < m.StartIndex) {
				hi = mid - 1;
			} else if (index >= m.StartIndex + m.Count) {
				lo = mid + 1;
			} else {
				if (m.IsCollapsed) {
					docRect = new Rect(OuterPadding, m.HeaderTop, gm.CardWidth, gm.CardHeight);
					return false;
				}
				int local = index - m.StartIndex;
				int localRow = local / gm.Columns;
				int localCol = local % gm.Columns;
				docRect = new Rect(
					OuterPadding + (localCol * gm.ColStride),
					m.CardsTop + (localRow * gm.RowStride),
					gm.CardWidth,
					gm.CardHeight
				);
				return true;
			}
		}

		docRect = default;
		return false;
	}

	private Rect GetCardDocumentRect(in GridMetrics gm, int index) {
		_ = TryGetCardDocumentRect(in gm, index, out Rect doc);
		return doc;
	}

	private Rect GetCardScreenRect(in GridMetrics gm, int index) {
		Rect doc = GetCardDocumentRect(in gm, index);
		return new Rect(doc.X, doc.Y - VerticalOffset, doc.Width, doc.Height);
	}

	public bool TryGetNameCellTextBounds(int itemIndex, out Rect textBounds) {
		textBounds = default;
		FileEntry[] items = Entries;
		if (items is null || (uint)itemIndex >= (uint)items.Length || RenderSize.Width <= 0.0) {
			return false;
		}

		GridMetrics gm = ComputeGridMetrics(RenderSize.Width);
		if (!TryGetCardDocumentRect(in gm, itemIndex, out Rect doc)) {
			return false;
		}
		Rect cardRect = new(doc.X, doc.Y - VerticalOffset, doc.Width, doc.Height);
		double labelTop = cardRect.Y + 6.0 + gm.PreviewHeight + 4.0;
		textBounds = new Rect(cardRect.X + 4.0, labelTop, Math.Max(72.0, cardRect.Width - 8.0), Math.Max(26.0, gm.LabelZoneHeight));
		return true;
	}

	public (double Horizontal, double Vertical) GetScrollOffsets() => (0.0, VerticalOffset);

	public void SetScrollOffsets(double horizontal, double vertical) => SetVerticalOffset(vertical);

	public void ScrollRowIntoView(int itemIndex) {
		FileEntry[] items = Entries;
		if (items is null || (uint)itemIndex >= (uint)items.Length || viewport.Height <= 0.0) {
			return;
		}

		GridMetrics gm = ComputeGridMetrics(Math.Max(MinCardSize, viewport.Width));
		if (HasActiveGroups && !TryGetCardDocumentRect(in gm, itemIndex, out _)) {
			FileEntryGroupSection[] secs = GroupSections;
			for (int i = 0; i < secs.Length; i++) {
				if (itemIndex >= secs[i].StartIndex && itemIndex < secs[i].EndIndexExclusive && secs[i].IsCollapsed) {
					GroupToggleCollapseRequested?.Invoke(secs[i].Key);
					break;
				}
			}
		}

		if (!TryGetCardDocumentRect(in gm, itemIndex, out Rect docRect)) {
			return;
		}
		double topMargin = docRect.Top - OuterPadding;
		double bottomMargin = docRect.Bottom + OuterPadding;

		if (topMargin < VerticalOffset) {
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
		if (RenderSize.Width > 0 && RenderSize.Height > 0) {
			UpdateScrollMetricsCore(RenderSize);
		}
	}

	private void CaptureCurrentThumbScrollAnchor() {
		int count = ItemCount;
		if (VerticalOffset <= 1.0 || count <= 0 || RenderSize.Width <= 1.0) {
			savedScrollAnchor = ThumbScrollAnchor.AtTop;
			hasStructuralChangeSinceAnchor = false;
			return;
		}

		GridMetrics gm = ComputeGridMetrics(RenderSize.Width);
		if (HasActiveGroups) {
			EnsureGroupMetrics(in gm);
			int g = FindFirstVisibleGroupIndex(VerticalOffset);
			if ((uint)g < (uint)groupMetrics.Length) {
				ref readonly ThumbGroupMetric m = ref groupMetrics[g];
				if (VerticalOffset <= m.CardsTop + 1.0 || m.IsCollapsed || m.Count <= 0 || m.RowCount <= 0) {
					savedScrollAnchor = new ThumbScrollAnchor(
						IsValid: true,
						IsAtTop: false,
						IsGroupHeader: true,
						TargetIndex: g,
						OffsetOrRatio: VerticalOffset - m.HeaderTop,
						ReferenceColumns: gm.Columns,
						ReferenceVerticalOffset: VerticalOffset
					);
					hasStructuralChangeSinceAnchor = false;
					return;
				}

				int localRow = Math.Clamp((int)Math.Floor((VerticalOffset - m.CardsTop) / gm.RowStride), 0, m.RowCount - 1);
				int anchorIdx = m.StartIndex + Math.Min(m.Count - 1, localRow * gm.Columns);
				double rowTop = m.CardsTop + (localRow * gm.RowStride);
				double ratio = Math.Clamp((VerticalOffset - rowTop) / Math.Max(1.0, gm.RowStride), 0.0, 1.0);
				savedScrollAnchor = new ThumbScrollAnchor(
					IsValid: true,
					IsAtTop: false,
					IsGroupHeader: false,
					TargetIndex: anchorIdx,
					OffsetOrRatio: ratio,
					ReferenceColumns: gm.Columns,
					ReferenceVerticalOffset: VerticalOffset
				);
				hasStructuralChangeSinceAnchor = false;
				return;
			}
		} else {
			int totalRows = (count + gm.Columns - 1) / gm.Columns;
			int row = Math.Clamp((int)Math.Floor(Math.Max(0.0, VerticalOffset - OuterPadding) / gm.RowStride), 0, Math.Max(0, totalRows - 1));
			int anchorIdx = Math.Min(count - 1, row * gm.Columns);
			double rowTop = OuterPadding + (row * gm.RowStride);
			double ratio = Math.Clamp((VerticalOffset - rowTop) / Math.Max(1.0, gm.RowStride), 0.0, 1.0);
			savedScrollAnchor = new ThumbScrollAnchor(
				IsValid: true,
				IsAtTop: false,
				IsGroupHeader: false,
				TargetIndex: anchorIdx,
				OffsetOrRatio: ratio,
				ReferenceColumns: gm.Columns,
				ReferenceVerticalOffset: VerticalOffset
			);
			hasStructuralChangeSinceAnchor = false;
		}
	}

	private double ResolveThumbAnchoredOffset(in GridMetrics gm, double maxV) {
		if (!savedScrollAnchor.IsValid || savedScrollAnchor.IsAtTop) {
			return 0.0;
		}
		if (!hasStructuralChangeSinceAnchor && savedScrollAnchor.ReferenceColumns == gm.Columns) {
			return Math.Clamp(savedScrollAnchor.ReferenceVerticalOffset, 0.0, maxV);
		}
		if (HasActiveGroups && groupMetrics.Length > 0) {
			if (savedScrollAnchor.IsGroupHeader && (uint)savedScrollAnchor.TargetIndex < (uint)groupMetrics.Length) {
				return Math.Clamp(groupMetrics[savedScrollAnchor.TargetIndex].HeaderTop + savedScrollAnchor.OffsetOrRatio, 0.0, maxV);
			}
			if (!savedScrollAnchor.IsGroupHeader && TryGetCardDocumentRect(in gm, savedScrollAnchor.TargetIndex, out Rect cardDoc)) {
				return Math.Clamp(cardDoc.Top + (savedScrollAnchor.OffsetOrRatio * gm.RowStride), 0.0, maxV);
			}
		} else if (!savedScrollAnchor.IsGroupHeader && (uint)savedScrollAnchor.TargetIndex < (uint)ItemCount) {
			int row = savedScrollAnchor.TargetIndex / gm.Columns;
			double rowTop = OuterPadding + (row * gm.RowStride);
			return Math.Clamp(rowTop + (savedScrollAnchor.OffsetOrRatio * gm.RowStride), 0.0, maxV);
		}
		return Math.Clamp(savedScrollAnchor.ReferenceVerticalOffset, 0.0, maxV);
	}

	private void UpdateScrollMetricsCore(Size viewSize) {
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

		GridMetrics gm = ComputeGridMetrics(viewSize.Width);
		int count = ItemCount;
		bool colsChanged = lastLayoutColumns > 0 && lastLayoutColumns != gm.Columns;
		bool shouldRestoreAnchor = (colsChanged || preserveAnchorOnNextBuild) && count > 0;
		preserveAnchorOnNextBuild = false;
		lastLayoutColumns = gm.Columns;

		double totalH;
		if (HasActiveGroups && count > 0) {
			EnsureGroupMetrics(in gm);
			totalH = groupedTotalExtentHeight;
		} else {
			int totalRows = count > 0 ? ((count + gm.Columns - 1) / gm.Columns) : 0;
			totalH = totalRows > 0
				? ((OuterPadding * 2.0) + (totalRows * gm.CardHeight) + ((totalRows - 1) * CardGap))
				: viewSize.Height;
		}

		Size nextViewport = new(Math.Max(0.0, viewSize.Width), Math.Max(0.0, viewSize.Height));
		Size nextExtent = new(nextViewport.Width, Math.Max(nextViewport.Height, totalH));

		bool changed = nextViewport != viewport || nextExtent != extent;
		viewport = nextViewport;
		extent = nextExtent;

		double maxV = Math.Max(0.0, extent.Height - viewport.Height);
		if (shouldRestoreAnchor && savedScrollAnchor.IsValid) {
			double anchored = ResolveThumbAnchoredOffset(in gm, maxV);
			if (Math.Abs(anchored - VerticalOffset) > 0.25) {
				VerticalOffset = anchored;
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

		ThumbPaletteBrushes brushes = EnsurePaletteBrushes();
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

		GridMetrics gm = ComputeGridMetrics(size.Width);
		FileSelectionModel? sel = SelectionModel;
		bool controlFocused = IsKeyboardFocusWithin;
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		bool useColorFilter = settings.EnableColorFilters && settings.ApplyColorFilterToFileList;
		bool isDarkTheme = ThemeManager.Instance.IsDark;
		DateTime nowLocal = DateTime.Now;
		int targetDecodeEdgePx = ThumbnailCacheService.ComputeTargetDecodeEdgePx(CardSize, CardHeight, pixelsPerDip);

		if (!HasActiveGroups) {
			(int firstIdx, int lastIdx) = GetVisibleItemRange(in gm, items.Length, size.Height);
			for (int i = firstIdx; i <= lastIdx; i++) {
				Rect cardRect = GetCardScreenRect(in gm, i);
				if (cardRect.Bottom < 0.0 || cardRect.Top > size.Height) {
					continue;
				}
				DrawSingleCard(
					dc,
					brushes,
					in gm,
					i,
					in items[i],
					cardRect,
					sel,
					controlFocused,
					useColorFilter,
					isDarkTheme,
					nowLocal,
					settings,
					targetDecodeEdgePx,
					pixelsPerDip
				);
			}
		} else {
			EnsureGroupMetrics(in gm);
			FileEntryGroupSection[] sections = GroupSections;
			double vTop = VerticalOffset;
			double vBottom = VerticalOffset + size.Height;
			int startGroup = FindFirstVisibleGroupIndex(vTop);

			for (int g = startGroup; g < groupMetrics.Length && g < sections.Length; g++) {
				ref readonly ThumbGroupMetric m = ref groupMetrics[g];
				if (m.HeaderTop > vBottom) {
					break;
				}
				if (m.CardsBottom < vTop && m.HeaderBottom < vTop) {
					continue;
				}

				if (m.HeaderBottom >= vTop && m.HeaderTop <= vBottom) {
					Rect hdrRect = new(4.0, m.HeaderTop - VerticalOffset, Math.Max(32.0, size.Width - 8.0), ExplorerGroupHeaderRenderer.GroupHeaderHeight);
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

				if (!m.IsCollapsed && m.Count > 0 && m.CardsBottom >= vTop && m.CardsTop <= vBottom) {
					int firstLocalRow = Math.Max(0, (int)Math.Floor((vTop - m.CardsTop) / gm.RowStride));
					int lastLocalRow = Math.Min(m.RowCount - 1, (int)Math.Floor((vBottom - m.CardsTop) / gm.RowStride));
					int startLocal = firstLocalRow * gm.Columns;
					int endLocal = Math.Min(m.Count - 1, ((lastLocalRow + 1) * gm.Columns) - 1);

					for (int local = startLocal; local <= endLocal; local++) {
						int idx = m.StartIndex + local;
						if ((uint)idx >= (uint)items.Length) {
							break;
						}
						int lr = local / gm.Columns;
						int lc = local % gm.Columns;
						Rect cardRect = new(
							OuterPadding + (lc * gm.ColStride),
							m.CardsTop + (lr * gm.RowStride) - VerticalOffset,
							gm.CardWidth,
							gm.CardHeight
						);
						if (cardRect.Bottom >= 0.0 && cardRect.Top <= size.Height) {
							DrawSingleCard(
								dc,
								brushes,
								in gm,
								idx,
								in items[idx],
								cardRect,
								sel,
								controlFocused,
								useColorFilter,
								isDarkTheme,
								nowLocal,
								settings,
								targetDecodeEdgePx,
								pixelsPerDip
							);
						}
					}
				}
			}
		}

		if (isMarqueeDragging) {
			Rect marqueeRect = GetCurrentMarqueeScreenRect();
			if (marqueeRect.Width > 0.5 && marqueeRect.Height > 0.5) {
				dc.DrawRectangle(brushes.MarqueeFill, brushes.MarqueeBorderPen, marqueeRect);
			}
		}
	}

	private void DrawSingleCard(
		DrawingContext dc,
		ThumbPaletteBrushes brushes,
		in GridMetrics gm,
		int index,
		in FileEntry entry,
		Rect cardRect,
		FileSelectionModel? sel,
		bool controlFocused,
		bool useColorFilter,
		bool isDarkTheme,
		DateTime nowLocal,
		AppSettingsModel settings,
		int targetDecodeEdgePx,
		double pixelsPerDip
	) {
		bool isSelected = sel is not null && sel.IsSelected(index);
		bool isFocused = sel is not null && sel.FocusedIndex == index;
		bool isHovered = index == hoverIndex;
		bool isDropTarget = index == dropTargetIndex;

		if (isDropTarget) {
			dc.DrawRoundedRectangle(brushes.DropTargetFill, brushes.DropTargetPen, cardRect, 4.0, 4.0);
		} else if (isSelected) {
			Brush selFill = controlFocused ? brushes.RowSelected : brushes.RowSelectedInactive;
			Pen selPen = controlFocused ? brushes.SelectedBorderPen : brushes.FocusOutlinePen;
			dc.DrawRoundedRectangle(selFill, selPen, cardRect, 4.0, 4.0);
		} else if (isHovered) {
			dc.DrawRoundedRectangle(brushes.RowHover, brushes.SubtleBorderPen, cardRect, 4.0, 4.0);
		} else if (isFocused && controlFocused) {
			dc.DrawRoundedRectangle(null, brushes.FocusOutlinePen, cardRect, 4.0, 4.0);
		}

		bool isPendingCut = ExplorerClipboardService.Instance.IsPendingCut(entry.FullPath);
		bool dimmed = entry.IsHidden || isPendingCut;
		if (dimmed) {
			dc.PushOpacity(isPendingCut ? 0.48 : 0.62);
		}

		// 1. 顶部缩略图凹槽区（支持 0px 贴边照片墙及正负内衬配置）
		double innerPad = CardInnerPadding;
		double cornerR = innerPad <= 0.0 ? 4.0 : 3.0;
		Rect previewBoxRect = new(
			cardRect.X + innerPad,
			cardRect.Y + innerPad,
			Math.Max(16.0, cardRect.Width - (innerPad * 2.0)),
			Math.Max(16.0, gm.PreviewHeight)
		);
		dc.DrawRoundedRectangle(brushes.PreviewWell, brushes.PreviewWellBorderPen, previewBoxRect, cornerR, cornerR);

		bool isSearchCtx = string.IsNullOrEmpty(CurrentDirectoryPath);
		ThumbnailVisualSnapshot thumbSnap = ThumbnailCacheService.Instance.ResolveThumbnail(
			in entry,
			targetDecodeEdgePx,
			autoQueue: true,
			isSearchContext: isSearchCtx
		);

		if (thumbSnap.Thumbnail is not null && thumbSnap.Thumbnail.PixelWidth > 0 && thumbSnap.Thumbnail.PixelHeight > 0) {
			double bmpW = thumbSnap.Thumbnail.PixelWidth;
			double bmpH = thumbSnap.Thumbnail.PixelHeight;
			ThumbnailStretchMode stretchMode = StretchMode;

			if (stretchMode == ThumbnailStretchMode.UniformToFill) {
				double scale = Math.Max(previewBoxRect.Width / bmpW, previewBoxRect.Height / bmpH);
				double drawW = Math.Max(1.0, bmpW * scale);
				double drawH = Math.Max(1.0, bmpH * scale);
				Rect imgDest = new(
					previewBoxRect.X + ((previewBoxRect.Width - drawW) * 0.5),
					previewBoxRect.Y + ((previewBoxRect.Height - drawH) * 0.5),
					drawW,
					drawH
				);
				dc.PushClip(new RectangleGeometry(previewBoxRect, cornerR, cornerR));
				dc.DrawImage(thumbSnap.Thumbnail, imgDest);
				dc.Pop();
			} else if (stretchMode == ThumbnailStretchMode.Fill) {
				dc.PushClip(new RectangleGeometry(previewBoxRect, cornerR, cornerR));
				dc.DrawImage(thumbSnap.Thumbnail, previewBoxRect);
				dc.Pop();
			} else {
				double fitInset = innerPad <= 0.0 ? 0.0 : 4.0;
				double maxImgW = Math.Max(12.0, previewBoxRect.Width - (fitInset * 2.0));
				double maxImgH = Math.Max(12.0, previewBoxRect.Height - (fitInset * 2.0));
				double scale = Math.Min(maxImgW / bmpW, maxImgH / bmpH);
				scale = stretchMode == ThumbnailStretchMode.ScaleDown ? Math.Min(scale, 1.0) : Math.Min(scale, 2.5);
				double drawW = Math.Max(4.0, Math.Round(bmpW * scale));
				double drawH = Math.Max(4.0, Math.Round(bmpH * scale));
				Rect imgDest = new(
					previewBoxRect.X + ((previewBoxRect.Width - drawW) * 0.5),
					previewBoxRect.Y + ((previewBoxRect.Height - drawH) * 0.5),
					drawW,
					drawH
				);
				dc.DrawImage(thumbSnap.Thumbnail, imgDest);
				dc.DrawRectangle(null, brushes.ImageFramePen, imgDest);
			}

			// 可选：左下角叠加 16px 小文件类型图标
			if (settings.ShowThumbnailTypeIconOverlay && previewBoxRect.Width >= 56.0) {
				FileIconVisual overlayVis = FileIconService.Instance.ResolveVisual(in entry);
				Rect overlayBg = new(previewBoxRect.X + 4.0, previewBoxRect.Bottom - 20.0, 18.0, 18.0);
				dc.DrawRoundedRectangle(brushes.BadgeBackdrop, null, overlayBg, 3.0, 3.0);
				Rect overlayGlyph = new(overlayBg.X + 1.0, overlayBg.Y + 1.0, 16.0, 16.0);
				if (overlayVis.NativeIcon is not null) {
					dc.DrawImage(overlayVis.NativeIcon, overlayGlyph);
				} else {
					IconLibrary.Draw(dc, overlayVis.FallbackIcon, overlayVis.CustomFallbackBrush ?? brushes.GetIconTintBrush(overlayVis.TintKind), overlayGlyph);
				}
			}
		} else {
			FileIconVisual iconVis = FileIconService.Instance.ResolveVisual(in entry);
			double minPreviewEdge = Math.Min(previewBoxRect.Width, previewBoxRect.Height);
			int evenGlyphSize = ((int)Math.Round(Math.Clamp(minPreviewEdge * 0.42, 20.0, 64.0))) & ~1;
			evenGlyphSize = Math.Max(16, evenGlyphSize);
			Rect iconRect = new(
				previewBoxRect.X + ((previewBoxRect.Width - evenGlyphSize) * 0.5),
				previewBoxRect.Y + ((previewBoxRect.Height - evenGlyphSize) * 0.5),
				evenGlyphSize,
				evenGlyphSize
			);
			if (iconVis.NativeIcon is not null) {
				dc.DrawImage(iconVis.NativeIcon, iconRect);
			} else {
				IconLibrary.Draw(dc, iconVis.FallbackIcon, iconVis.CustomFallbackBrush ?? brushes.GetIconTintBrush(iconVis.TintKind), iconRect);
			}

			// “此电脑”磁盘卡片底部附加极简容量进度条
			if (entry.Kind == FileEntryKind.Drive && entry.IsDriveOnline && entry.SizeBytes > 0) {
				Rect trackRect = new(previewBoxRect.X + 8.0, previewBoxRect.Bottom - 10.0, Math.Max(16.0, previewBoxRect.Width - 16.0), 4.0);
				dc.DrawRoundedRectangle(brushes.CapacityTrack, null, trackRect, 2.0, 2.0);
				double ratio = entry.DriveUsedRatio;
				double fillW = Math.Max(2.0, trackRect.Width * ratio);
				Brush fillBrush = ratio >= 0.90 ? brushes.DangerText : (ratio >= 0.75 ? brushes.WarningIcon : brushes.Accent);
				dc.DrawRoundedRectangle(fillBrush, null, new Rect(trackRect.X, trackRect.Y, fillW, 4.0), 2.0, 2.0);
			}
		}

		// 2. 图像像素分辨率右下角微角标（10px 正偶数字号，如 "1920×1080"）
		if (settings.ShowThumbnailDimensionBadge && thumbSnap.HasDimensions && previewBoxRect.Width >= 68.0) {
			FormattedText dimFt = new(
				thumbSnap.DimensionsBadgeText,
				CultureInfo.InvariantCulture,
				FlowDirection.LeftToRight,
				cachedSemiBoldTypeface,
				10.0,
				brushes.BadgeForeground,
				pixelsPerDip
			) {
				MaxTextWidth = Math.Max(32.0, previewBoxRect.Width - 12.0),
				MaxLineCount = 1,
				Trimming = TextTrimming.CharacterEllipsis,
			};

			double pillW = dimFt.WidthIncludingTrailingWhitespace + 8.0;
			double pillH = dimFt.Height + 2.0;
			Rect pillRect = new(
				previewBoxRect.Right - pillW - 4.0,
				previewBoxRect.Bottom - pillH - 4.0,
				pillW,
				pillH
			);
			dc.DrawRoundedRectangle(brushes.BadgeBackdrop, null, pillRect, 2.5, 2.5);
			dc.DrawText(dimFt, new Point(pillRect.X + 4.0, pillRect.Y + 1.0));
		}

		// 3. Git 状态右上角微角标（M / + / ? / D / !，12px Consolas）
		GitRepositorySnapshot? gitSnap = GitSnapshot;
		if (gitSnap is not null && gitSnap.IsRepository && gitSnap.TryGetBadge(entry.FullPath, out GitEntryBadgeKind gitBadge)) {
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
			double gx = previewBoxRect.Right - gitFt.WidthIncludingTrailingWhitespace - 8.0;
			double gy = previewBoxRect.Top + 3.0;
			Rect gitBg = new(gx - 4.0, gy, gitFt.WidthIncludingTrailingWhitespace + 8.0, gitFt.Height);
			dc.DrawRoundedRectangle(brushes.GitBadgeBackdrop, null, gitBg, 2.5, 2.5);
			dc.DrawText(gitFt, new Point(gx, gy));
		}

		// 4. 底部双行居中文件名标签（支持颜色过滤器与 F2 原位编辑让位）
		if (index != EditingRowIndex) {
			ResolvedColorFilterStyle colorStyle = useColorFilter
				? FileNameColorFilterService.Instance.ResolveEntryStyle(in entry, settings, isDarkTheme, nowLocal)
				: ResolvedColorFilterStyle.None;

			Brush nameBrush = colorStyle.ForegroundBrush
				?? (entry.IsOverlongPath ? brushes.DangerText : brushes.TextPrimary);
			Typeface nameTypeface = (colorStyle.IsBold || (!colorStyle.IsMatched && entry.IsOverlongPath))
				? cachedSemiBoldTypeface
				: cachedTypeface;

			double labelMaxW = Math.Max(24.0, cardRect.Width - 8.0);
			double labelTop = previewBoxRect.Bottom + TitleTopSpacing;

			FormattedText nameFt = new(
				entry.Name,
				CultureInfo.CurrentUICulture,
				FlowDirection.LeftToRight,
				nameTypeface,
				gm.LabelFontSize,
				nameBrush,
				pixelsPerDip
			) {
				MaxTextWidth = labelMaxW,
				MaxTextHeight = gm.LabelZoneHeight,
				MaxLineCount = 2,
				TextAlignment = TextAlignment.Center,
				Trimming = TextTrimming.CharacterEllipsis,
			};

			if (colorStyle.BackgroundBrush is SolidColorBrush bgPill) {
				double actualLineW = Math.Min(labelMaxW, Math.Max(16.0, MeasureUnwrappedMaxWidth(entry.Name, nameTypeface, gm.LabelFontSize, labelMaxW, pixelsPerDip)));
				Rect pill = new(
					cardRect.X + ((cardRect.Width - actualLineW) * 0.5) - 4.0,
					labelTop - 1.0,
					Math.Min(cardRect.Width - 4.0, actualLineW + 8.0),
					nameFt.Height + 2.0
				);
				dc.DrawRoundedRectangle(bgPill, null, pill, 3.0, 3.0);
			}

			Point nameOrigin = new(cardRect.X + 4.0, labelTop);
			if (typeAhead.IsActive && typeAhead.HasMatch && typeAhead.MatchedIndex == index) {
				TextHighlightRenderer.DrawFormattedTextWithHighlight(
					dc,
					nameFt,
					nameOrigin,
					entry.Name.Length,
					typeAhead.MatchedSpan,
					brushes.HighlightStrongBg,
					brushes.HighlightStrongText
				);
			} else if (!highlightMatcher.IsEmpty) {
				highlightMatcher.CollectHighlightSpans(entry.Name.AsSpan(), highlightSpanBuffer);
				if (highlightSpanBuffer.Count > 0) {
					bool isSelectedCard = SelectionModel?.IsSelected(index) ?? false;
					TextHighlightRenderer.DrawFormattedTextWithHighlights(
						dc,
						nameFt,
						nameOrigin,
						entry.Name.Length,
						highlightSpanBuffer,
						isSelectedCard ? brushes.HighlightStrongBg : brushes.HighlightSoftBg,
						isSelectedCard ? brushes.HighlightStrongText : brushes.HighlightSoftText
					);
				} else {
					dc.DrawText(nameFt, nameOrigin);
				}
			} else {
				dc.DrawText(nameFt, nameOrigin);
			}
		}

		if (dimmed) {
			dc.Pop();
		}
	}

	private static double MeasureUnwrappedMaxWidth(string text, Typeface typeface, double fontSize, double capWidth, double pixelsPerDip) {
		FormattedText ft = new(
			text,
			CultureInfo.CurrentUICulture,
			FlowDirection.LeftToRight,
			typeface,
			fontSize,
			Brushes.Black,
			pixelsPerDip
		);
		return Math.Min(capWidth, ft.WidthIncludingTrailingWhitespace);
	}

	private void DrawEmptyOrErrorOverlay(DrawingContext dc, ThumbPaletteBrushes brushes, Size size, double pixelsPerDip) {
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

	public int HitTestCardIndex(Point screenPos) {
		HitTestBodyPoint(screenPos, out int cardIdx, out _);
		return cardIdx;
	}

	private void HitTestBodyPoint(Point screenPos, out int hitCardIndex, out int hitGroupIndex) {
		hitCardIndex = -1;
		hitGroupIndex = -1;
		FileEntry[] items = Entries;
		if (items is null || items.Length == 0 || screenPos.X < 0 || screenPos.Y < 0 || screenPos.X > RenderSize.Width || screenPos.Y > RenderSize.Height) {
			return;
		}

		GridMetrics gm = ComputeGridMetrics(RenderSize.Width);
		if (!HasActiveGroups) {
			double docX = screenPos.X - OuterPadding;
			double docY = screenPos.Y + VerticalOffset - OuterPadding;
			if (docX < 0.0 || docY < 0.0) {
				return;
			}

			int col = (int)Math.Floor(docX / gm.ColStride);
			if (col < 0 || col >= gm.Columns || (docX - (col * gm.ColStride)) > gm.CardWidth) {
				return;
			}

			int row = (int)Math.Floor(docY / gm.RowStride);
			if (row < 0 || (docY - (row * gm.RowStride)) > gm.CardHeight) {
				return;
			}

			int idx = (row * gm.Columns) + col;
			if ((uint)idx < (uint)items.Length) {
				hitCardIndex = idx;
			}
			return;
		}

		EnsureGroupMetrics(in gm);
		double rawDocY = screenPos.Y + VerticalOffset;
		for (int g = FindFirstVisibleGroupIndex(rawDocY); g < groupMetrics.Length; g++) {
			ref readonly ThumbGroupMetric m = ref groupMetrics[g];
			if (rawDocY < m.HeaderTop) {
				return;
			}
			if (rawDocY <= m.HeaderBottom) {
				hitGroupIndex = g;
				return;
			}
			if (!m.IsCollapsed && m.Count > 0 && rawDocY >= m.CardsTop && rawDocY <= m.CardsBottom) {
				double docX = screenPos.X - OuterPadding;
				if (docX < 0.0) {
					return;
				}
				int col = (int)Math.Floor(docX / gm.ColStride);
				if (col < 0 || col >= gm.Columns || (docX - (col * gm.ColStride)) > gm.CardWidth) {
					return;
				}
				double localY = rawDocY - m.CardsTop;
				int row = (int)Math.Floor(localY / gm.RowStride);
				if (row < 0 || row >= m.RowCount || (localY - (row * gm.RowStride)) > gm.CardHeight) {
					return;
				}
				int localIdx = (row * gm.Columns) + col;
				if ((uint)localIdx < (uint)m.Count) {
					int fullIdx = m.StartIndex + localIdx;
					if ((uint)fullIdx < (uint)items.Length) {
						hitCardIndex = fullIdx;
					}
				}
				return;
			}
		}
	}

	#region Mouse, Pinch Scaling, 2D Marquee & OLE Drag-Drop

	protected override void OnPreviewMouseWheel(MouseWheelEventArgs e) {
		base.OnPreviewMouseWheel(e);
		if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && e.Delta != 0) {
			// 无级连续调节缩略图卡片尺寸（高精度触控板小步进与普通滚轮 120 刻度均丝滑响应）
			int step = e.Delta > 0
				? Math.Max(4, (int)Math.Round(e.Delta / 10.0))
				: Math.Min(-4, (int)Math.Round(e.Delta / 10.0));
			CardZoomDeltaRequested?.Invoke(step);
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
		pinchCardSizeAccumulator = CardSize;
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
			pinchCardSizeAccumulator = Math.Clamp(pinchCardSizeAccumulator * scaleFactor, MinCardSize, MaxCardSize);
			int targetSize = (int)Math.Round(pinchCardSizeAccumulator);
			int delta = targetSize - CardSize;
			if (Math.Abs(delta) >= 2) {
				CardZoomDeltaRequested?.Invoke(delta);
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

		GridMetrics gm = ComputeGridMetrics(RenderSize.Width);
		int firstHit = -1;
		int lastHit = -1;

		if (!HasActiveGroups) {
			int firstRow = Math.Max(0, (int)Math.Floor((boxDoc.Top - OuterPadding) / gm.RowStride));
			int totalRows = (count + gm.Columns - 1) / gm.Columns;
			int lastRow = Math.Min(totalRows - 1, (int)Math.Floor((boxDoc.Bottom - OuterPadding) / gm.RowStride));

			for (int r = firstRow; r <= lastRow; r++) {
				for (int c = 0; c < gm.Columns; c++) {
					int idx = (r * gm.Columns) + c;
					if (idx >= count) {
						break;
					}
					Rect cardDoc = GetCardDocumentRect(in gm, idx);
					if (boxDoc.IntersectsWith(cardDoc)) {
						marqueeHitMask[idx] = true;
						if (firstHit < 0) {
							firstHit = idx;
						}
						lastHit = idx;
					}
				}
			}
		} else {
			EnsureGroupMetrics(in gm);
			for (int g = FindFirstVisibleGroupIndex(boxDoc.Top); g < groupMetrics.Length; g++) {
				ref readonly ThumbGroupMetric m = ref groupMetrics[g];
				if (m.HeaderTop > boxDoc.Bottom) {
					break;
				}
				if (m.IsCollapsed || m.Count <= 0 || boxDoc.Bottom < m.CardsTop || boxDoc.Top > m.CardsBottom) {
					continue;
				}

				int firstLocalRow = Math.Max(0, (int)Math.Floor((boxDoc.Top - m.CardsTop) / gm.RowStride));
				int lastLocalRow = Math.Min(m.RowCount - 1, (int)Math.Floor((boxDoc.Bottom - m.CardsTop) / gm.RowStride));
				for (int lr = firstLocalRow; lr <= lastLocalRow; lr++) {
					for (int lc = 0; lc < gm.Columns; lc++) {
						int local = (lr * gm.Columns) + lc;
						if (local >= m.Count) {
							break;
						}
						int idx = m.StartIndex + local;
						if ((uint)idx >= (uint)count) {
							break;
						}
						Rect cardDoc = new(
							OuterPadding + (lc * gm.ColStride),
							m.CardsTop + (lr * gm.RowStride),
							gm.CardWidth,
							gm.CardHeight
						);
						if (boxDoc.IntersectsWith(cardDoc)) {
							marqueeHitMask[idx] = true;
							if (firstHit < 0) {
								firstHit = idx;
							}
							lastHit = idx;
						}
					}
				}
			}
		}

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

	#region 2D Keyboard Navigation & Type-Ahead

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

		GridMetrics gm = ComputeGridMetrics(RenderSize.Width);
		int pageRows = Math.Max(1, (int)Math.Floor(Math.Max(gm.RowStride, RenderSize.Height) / gm.RowStride));
		int pageStep = pageRows * gm.Columns;
		int cur = sel.FocusedIndex >= 0 && sel.FocusedIndex < items.Length ? sel.FocusedIndex : 0;
		int target = -1;

		switch (e.Key) {
			case Key.Right:
				target = sel.FocusedIndex < 0 ? FindFirstVisibleCardIndex(in gm) : StepHorizontalVisibleCard(in gm, cur, 1);
				break;
			case Key.Left:
				target = sel.FocusedIndex < 0 ? FindFirstVisibleCardIndex(in gm) : StepHorizontalVisibleCard(in gm, cur, -1);
				break;
			case Key.Down:
				target = sel.FocusedIndex < 0 ? FindFirstVisibleCardIndex(in gm) : StepVerticalVisibleCard(in gm, cur, 1);
				break;
			case Key.Up:
				target = sel.FocusedIndex < 0 ? FindFirstVisibleCardIndex(in gm) : StepVerticalVisibleCard(in gm, cur, -1);
				break;
			case Key.Home:
				target = FindFirstVisibleCardIndex(in gm);
				break;
			case Key.End:
				target = FindLastVisibleCardIndex(in gm);
				break;
			case Key.PageDown:
				target = StepVerticalRowsVisibleCard(in gm, cur, pageRows);
				break;
			case Key.PageUp:
				target = StepVerticalRowsVisibleCard(in gm, cur, -pageRows);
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

	private int FindFirstVisibleCardIndex(in GridMetrics gm) {
		int total = ItemCount;
		if (total <= 0) {
			return -1;
		}
		if (!HasActiveGroups) {
			return 0;
		}
		EnsureGroupMetrics(in gm);
		for (int g = 0; g < groupMetrics.Length; g++) {
			if (!groupMetrics[g].IsCollapsed && groupMetrics[g].Count > 0) {
				return groupMetrics[g].StartIndex;
			}
		}
		return 0;
	}

	private int FindLastVisibleCardIndex(in GridMetrics gm) {
		int total = ItemCount;
		if (total <= 0) {
			return -1;
		}
		if (!HasActiveGroups) {
			return total - 1;
		}
		EnsureGroupMetrics(in gm);
		for (int g = groupMetrics.Length - 1; g >= 0; g--) {
			if (!groupMetrics[g].IsCollapsed && groupMetrics[g].Count > 0) {
				return groupMetrics[g].StartIndex + groupMetrics[g].Count - 1;
			}
		}
		return total - 1;
	}

	private int StepHorizontalVisibleCard(in GridMetrics gm, int cur, int dir) {
		int total = ItemCount;
		if (total <= 0) {
			return -1;
		}
		if (!HasActiveGroups) {
			return Math.Clamp(cur + dir, 0, total - 1);
		}
		EnsureGroupMetrics(in gm);
		int probe = cur + dir;
		while ((uint)probe < (uint)total) {
			if (TryGetCardDocumentRect(in gm, probe, out _)) {
				return probe;
			}
			probe += dir;
		}
		return cur;
	}

	private int StepVerticalVisibleCard(in GridMetrics gm, int cur, int rowDir) {
		int total = ItemCount;
		if (total <= 0) {
			return -1;
		}
		if (!HasActiveGroups) {
			return Math.Clamp(cur + (rowDir * gm.Columns), 0, total - 1);
		}

		EnsureGroupMetrics(in gm);
		int curGroup = -1;
		for (int g = 0; g < groupMetrics.Length; g++) {
			ref readonly ThumbGroupMetric m = ref groupMetrics[g];
			if (cur >= m.StartIndex && cur < m.StartIndex + m.Count) {
				curGroup = g;
				break;
			}
		}

		if (curGroup < 0) {
			return FindFirstVisibleCardIndex(in gm);
		}

		ref readonly ThumbGroupMetric curM = ref groupMetrics[curGroup];
		int local = Math.Max(0, cur - curM.StartIndex);
		int curCol = local % gm.Columns;
		int curLocalRow = local / gm.Columns;

		if (!curM.IsCollapsed) {
			int nextLocalRow = curLocalRow + rowDir;
			if (nextLocalRow >= 0 && nextLocalRow < curM.RowCount) {
				int nextLocal = Math.Min(curM.Count - 1, (nextLocalRow * gm.Columns) + curCol);
				return curM.StartIndex + nextLocal;
			}
		}

		for (int g = curGroup + rowDir; g >= 0 && g < groupMetrics.Length; g += rowDir) {
			ref readonly ThumbGroupMetric targetM = ref groupMetrics[g];
			if (targetM.IsCollapsed || targetM.Count <= 0) {
				continue;
			}

			int targetLocalRow = rowDir > 0 ? 0 : (targetM.RowCount - 1);
			int targetLocal = Math.Min(targetM.Count - 1, (targetLocalRow * gm.Columns) + curCol);
			return targetM.StartIndex + targetLocal;
		}

		return cur;
	}

	private int StepVerticalRowsVisibleCard(in GridMetrics gm, int cur, int rowDelta) {
		int dir = rowDelta >= 0 ? 1 : -1;
		int count = Math.Abs(rowDelta);
		int idx = cur;
		for (int i = 0; i < count; i++) {
			int next = StepVerticalVisibleCard(in gm, idx, dir);
			if (next == idx) {
				break;
			}
			idx = next;
		}
		return idx;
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

	private double RowScrollStep => ComputeGridMetrics(Math.Max(MinCardSize, viewport.Width)).RowStride * 0.5;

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

	public void MouseWheelUp() => SetVerticalOffset(VerticalOffset - Math.Max(72.0, RowScrollStep));

	public void MouseWheelDown() => SetVerticalOffset(VerticalOffset + Math.Max(72.0, RowScrollStep));

	public void MouseWheelLeft() {
	}

	public void MouseWheelRight() {
	}

	public void SetHorizontalOffset(double offset) {
	}

	public void SetVerticalOffset(double offset) {
		double max = Math.Max(0.0, extent.Height - viewport.Height);
		double clamped = Math.Clamp(double.IsNaN(offset) ? 0.0 : offset, 0.0, max);
		if (Math.Abs(clamped - VerticalOffset) > 0.01) {
			VerticalOffset = clamped;
			CaptureCurrentThumbScrollAnchor();
			ScrollOwner?.InvalidateScrollInfo();
			InvalidateVisual();
			ViewportOrLayoutChanged?.Invoke();
		} else if (clamped <= 1.0) {
			savedScrollAnchor = ThumbScrollAnchor.AtTop;
			hasStructuralChangeSinceAnchor = false;
		}
	}

	public Rect MakeVisible(Visual visual, Rect rectangle) => rectangle;

	#endregion

	private ThumbPaletteBrushes EnsurePaletteBrushes() {
		ExplorerPalette p = ThemeManager.Instance.Palette;
		if (paletteBrushes is not null && p == cachedPalette) {
			return paletteBrushes;
		}
		cachedPalette = p;
		paletteBrushes = new ThumbPaletteBrushes(p, ThemeManager.Instance.IsDark);
		return paletteBrushes;
	}

	private sealed class ThumbPaletteBrushes {
		public SolidColorBrush Surface { get; }
		public SolidColorBrush PreviewWell { get; }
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
		public SolidColorBrush BadgeBackdrop { get; }
		public SolidColorBrush BadgeForeground { get; }
		public SolidColorBrush GitBadgeBackdrop { get; }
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

		public Pen SubtleBorderPen { get; }
		public Pen PreviewWellBorderPen { get; }
		public Pen ImageFramePen { get; }
		public Pen SelectedBorderPen { get; }
		public Pen FocusOutlinePen { get; }
		public Pen MarqueeBorderPen { get; }
		public Pen DropTargetPen { get; }

		public ThumbPaletteBrushes(ExplorerPalette p, bool isDark) {
			Surface = CreateFrozen(p.Surface);
			PreviewWell = CreateFrozen(isDark ? Color.FromRgb(22, 25, 31) : Color.FromRgb(243, 245, 248));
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

			BadgeBackdrop = CreateFrozen(Color.FromArgb(204, 15, 17, 23));
			BadgeForeground = CreateFrozen(Color.FromRgb(243, 244, 246));
			GitBadgeBackdrop = CreateFrozen(isDark ? Color.FromArgb(196, 16, 18, 24) : Color.FromArgb(224, 255, 255, 255));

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

			SubtleBorderPen = CreateFrozenPen(p.GridBorder, 1.0);
			PreviewWellBorderPen = CreateFrozenPen(isDark ? Color.FromArgb(90, 62, 68, 82) : Color.FromArgb(140, 214, 220, 230), 1.0);
			ImageFramePen = CreateFrozenPen(isDark ? Color.FromArgb(90, 255, 255, 255) : Color.FromArgb(44, 0, 0, 0), 1.0);
			SelectedBorderPen = CreateFrozenPen(p.Accent, 1.0);
			FocusOutlinePen = CreateFrozenPen(Color.FromArgb(140, p.Accent.R, p.Accent.G, p.Accent.B), 1.0);
			MarqueeBorderPen = CreateFrozenPen(p.SelectionMarqueeStroke, 1.0);
			DropTargetPen = CreateFrozenPen(p.Accent, 1.5);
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
