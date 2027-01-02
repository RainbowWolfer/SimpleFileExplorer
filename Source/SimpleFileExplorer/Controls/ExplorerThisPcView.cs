using RW.Icons;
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

/// <summary>
/// “此电脑”专用虚拟化驱动器视图（对标 Windows 11 图 5 横向宽容量条样式 + 多列紧凑磁贴样式）：
/// 1. 支持按驱动器类型（设备和驱动器 / 可移动存储 / 网络位置）、文件系统或容量大小可折叠分组；
/// 2. 横向宽容量条模式（默认）：左侧 32×32 原生/语义驱动器图标，中部盘名 + 宽进度条（&gt;= 90% 自动变警示红），右侧双行显示文件系统与“可用 / 共计”；
/// 3. 多列紧凑磁贴模式：自适应多列 276×72 卡片网格；
/// 4. 完整支持框选、分组全选、键盘导航、首字母跳盘与拖入文件到目标盘符。
/// </summary>
public sealed class ExplorerThisPcView : FrameworkElement, IScrollInfo {
	private static double OuterHorizontalPadding => AppSettingsService.Instance.Model.UiSpacing.ThisPcOuterPadding;
	private static double OuterTopPadding => Math.Max(0.0, AppSettingsService.Instance.Model.UiSpacing.ThisPcOuterPadding * 0.6);
	private static double ContentBarRowHeight => AppSettingsService.Instance.Model.UiSpacing.EffectiveThisPcRowHeight;
	private const double TileCardWidth = 276.0;
	private const double TileCardHeight = 68.0;
	private const double LargeTileCardWidth = 296.0;
	private const double LargeTileCardHeight = 96.0;
	private static double TileGap => AppSettingsService.Instance.Model.UiSpacing.ThisPcTileGap;
	private const double MarqueeStartThreshold = 4.0;

	private static readonly string SystemOsDriveRoot = ResolveSystemOsDriveRoot();

	public static readonly DependencyProperty EntriesProperty = DependencyProperty.Register(
		nameof(Entries),
		typeof(FileEntry[]),
		typeof(ExplorerThisPcView),
		new PropertyMetadata(Array.Empty<FileEntry>(), OnLayoutSourceChanged)
	);

	public static readonly DependencyProperty HighlightQueryProperty = DependencyProperty.Register(
		nameof(HighlightQuery),
		typeof(string),
		typeof(ExplorerThisPcView),
		new PropertyMetadata(string.Empty, OnHighlightQueryChanged)
	);

	public static readonly DependencyProperty HighlightMatcherProperty = DependencyProperty.Register(
		nameof(HighlightMatcher),
		typeof(FileQueryMatcher),
		typeof(ExplorerThisPcView),
		new PropertyMetadata(null, OnHighlightQueryChanged)
	);

	public static readonly DependencyProperty GroupSectionsProperty = DependencyProperty.Register(
		nameof(GroupSections),
		typeof(FileEntryGroupSection[]),
		typeof(ExplorerThisPcView),
		new PropertyMetadata(Array.Empty<FileEntryGroupSection>(), OnLayoutSourceChanged)
	);

	public static readonly DependencyProperty DisplayModeProperty = DependencyProperty.Register(
		nameof(DisplayMode),
		typeof(ExplorerViewMode),
		typeof(ExplorerThisPcView),
		new FrameworkPropertyMetadata(ExplorerViewMode.ThisPcContentBars, FrameworkPropertyMetadataOptions.AffectsRender, OnLayoutSourceChanged)
	);

	public static readonly DependencyProperty SelectionModelProperty = DependencyProperty.Register(
		nameof(SelectionModel),
		typeof(FileSelectionModel),
		typeof(ExplorerThisPcView),
		new PropertyMetadata(null, OnSelectionModelChanged)
	);

	public static readonly DependencyProperty EmptyMessageProperty = DependencyProperty.Register(
		nameof(EmptyMessage),
		typeof(string),
		typeof(ExplorerThisPcView),
		new FrameworkPropertyMetadata("未检测到可用驱动器", FrameworkPropertyMetadataOptions.AffectsRender)
	);

	public static readonly DependencyProperty IsErrorStateProperty = DependencyProperty.Register(
		nameof(IsErrorState),
		typeof(bool),
		typeof(ExplorerThisPcView),
		new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender)
	);

	private readonly record struct LayoutMetrics(
		bool IsTilesMode,
		int Columns,
		double ItemWidth,
		double ItemHeight,
		double RowStride,
		double ColStride
	);

	private readonly record struct SectionMetric(
		int GroupIndex,
		double HeaderTop,
		double HeaderBottom,
		double ItemsTop,
		double ItemsBottom,
		int StartIndex,
		int Count,
		int RowCount,
		bool IsCollapsed
	);

	private Size extent;
	private Size viewport;

	private int hoverIndex = -1;
	private int hoverGroupIndex = -1;
	private int dropTargetIndex = -1;
	private int pendingDeferredSingleSelectIndex = -1;

	private bool isMarqueeCandidate;
	private bool isMarqueeDragging;
	private bool marqueeInvertBaseline;
	private bool[] marqueeBaseline = [];
	private bool[] marqueeHitMask = [];
	private Point marqueeMouseDownScreen;
	private Point marqueeStartDoc;
	private Point marqueeCurrentScreen;
	private DispatcherTimer? autoScrollTimer;

	private SectionMetric[] sectionMetrics = [];
	private double cachedTotalHeight;
	private double cachedMetricsWidth = -1.0;

	private readonly TypeAheadFindController typeAhead = new();
	private readonly VirtualItemToolTipController toolTipController;
	private readonly List<TextHighlightSpan> highlightSpanBuffer = [];
	private FileQueryMatcher highlightMatcher = FileQueryMatcher.Empty;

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
	private ThisPcPaletteBrushes? paletteBrushes;
	private Typeface cachedTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
	private Typeface cachedSemiBoldTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

	public FileEntry[] Entries {
		get => (FileEntry[])GetValue(EntriesProperty);
		set => SetValue(EntriesProperty, value);
	}

	public FileEntryGroupSection[] GroupSections {
		get => (FileEntryGroupSection[])GetValue(GroupSectionsProperty);
		set => SetValue(GroupSectionsProperty, value);
	}

	public ExplorerViewMode DisplayMode {
		get => (ExplorerViewMode)GetValue(DisplayModeProperty);
		set => SetValue(DisplayModeProperty, value);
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

	public int ItemCount => Entries?.Length ?? 0;

	public bool IsPointerInteracting => isMarqueeCandidate || isMarqueeDragging;

	public event Action<FileEntry>? ItemActivated;

	public event Action<ExplorerLocation>? OpenInNewTabRequested;

	public event Action<FileDropRequest>? FilesDropped;

	public event Action<DetailsContextMenuRequest>? ContextMenuRequested;

	public event Action<string>? GroupToggleCollapseRequested;

	public event Action<bool>? AllGroupsCollapseStateRequested;

	private readonly TouchTapHoldRecognizer touchRecognizer;

	public event Action<GroupHeaderContextMenuRequest>? GroupHeaderContextMenuRequested;

	public ExplorerThisPcView() {
		Focusable = true;
		AllowDrop = true;
		FocusVisualStyle = null;
		IsManipulationEnabled = true;
		SnapsToDevicePixels = true;
		UseLayoutRounding = true;
		ClipToBounds = true;

		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
		InputMethod.SetIsInputMethodEnabled(this, false);
		typeAhead.StateChanged += OnTypeAheadStateChanged;
		toolTipController = new VirtualItemToolTipController(this, () => isMarqueeCandidate || isMarqueeDragging);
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
		if (d is ExplorerThisPcView view) {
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

	private static string ResolveSystemOsDriveRoot() {
		try {
			string sysDir = Environment.SystemDirectory;
			if (!string.IsNullOrEmpty(sysDir)) {
				string? root = Path.GetPathRoot(sysDir);
				if (!string.IsNullOrEmpty(root)) {
					return root;
				}
			}
		} catch (Exception ex) {
			System.Diagnostics.Debug.WriteLine(ex);
		}
		return @"C:\";
	}

	private void OnLoaded(object sender, RoutedEventArgs e) {
		ThemeManager.Instance.ThemeChanged += OnThemeChanged;
		FileIconService.Instance.NativeIconsLoaded += OnNativeIconsLoaded;
		AppSettingsService.Instance.SettingsChanged += OnSettingsChanged;

		FontFamily family = TextBlock.GetFontFamily(this);
		cachedTypeface = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
		cachedSemiBoldTypeface = new Typeface(family, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
		InvalidateMetricsCache();
		UpdateScrollMetrics();
		InvalidateVisual();
	}

	private void OnUnloaded(object sender, RoutedEventArgs e) {
		ThemeManager.Instance.ThemeChanged -= OnThemeChanged;
		FileIconService.Instance.NativeIconsLoaded -= OnNativeIconsLoaded;
		AppSettingsService.Instance.SettingsChanged -= OnSettingsChanged;
		StopAutoScrollTimer();
		typeAhead.Clear();
		typeAhead.Dispose();
	}

	private void OnThemeChanged() {
		paletteBrushes = null;
		InvalidateVisual();
	}

	private void OnSettingsChanged() {
		if (!Dispatcher.CheckAccess()) {
			_ = Dispatcher.BeginInvoke(DispatcherPriority.Render, () => {
				InvalidateMetricsCache();
				UpdateScrollMetrics();
				InvalidateVisual();
			});
			return;
		}
		InvalidateMetricsCache();
		UpdateScrollMetrics();
		InvalidateVisual();
	}

	private void OnNativeIconsLoaded(IReadOnlyList<string> _) {
		if (ItemCount > 0 && IsVisible) {
			InvalidateVisual();
		}
	}

	private static void OnLayoutSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is ExplorerThisPcView view) {
			view.typeAhead.Clear();
			view.hoverIndex = -1;
			view.hoverGroupIndex = -1;
			view.toolTipController.Hide();
			view.InvalidateMetricsCache();
			view.UpdateScrollMetrics();
			view.InvalidateVisual();
		}
	}

	private static void OnSelectionModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is not ExplorerThisPcView view) {
			return;
		}
		if (e.OldValue is FileSelectionModel oldSel) {
			oldSel.SelectionChanged -= view.InvalidateVisual;
		}
		if (e.NewValue is FileSelectionModel newSel) {
			newSel.SelectionChanged += view.InvalidateVisual;
		}
		view.InvalidateVisual();
	}

	private bool HasActiveGroups => GroupSections is { Length: > 0 };

	private void InvalidateMetricsCache() => cachedMetricsWidth = -1.0;

	private LayoutMetrics ComputeLayoutMetrics(double controlWidth) {
		double innerW = Math.Max(220.0, controlWidth - (OuterHorizontalPadding * 2.0));
		bool tiles = DisplayMode == ExplorerViewMode.ThisPcTiles;
		if (!tiles) {
			return new LayoutMetrics(
				IsTilesMode: false,
				Columns: 1,
				ItemWidth: innerW,
				ItemHeight: ContentBarRowHeight,
				RowStride: ContentBarRowHeight,
				ColStride: innerW
			);
		}

		AppSettingsModel settings = AppSettingsService.Instance.Model;
		bool largeTiles = settings.ThisPcLargeTilesMode;
		bool hasExtraMeta = settings.ThisPcShowVolumeSerial || settings.ThisPcShowClusterSize;
		double cardW = largeTiles ? LargeTileCardWidth : TileCardWidth;
		double cardH = largeTiles ? LargeTileCardHeight : (hasExtraMeta ? 84.0 : TileCardHeight);
		double colStride = Math.Max(48.0, cardW + TileGap);
		double rowStride = Math.Max(32.0, cardH + TileGap);
		int cols = Math.Max(1, (int)Math.Floor((innerW + TileGap) / colStride));
		return new LayoutMetrics(
			IsTilesMode: true,
			Columns: cols,
			ItemWidth: cardW,
			ItemHeight: cardH,
			RowStride: rowStride,
			ColStride: colStride
		);
	}

	private void EnsureSectionMetrics(double controlWidth, out LayoutMetrics lm) {
		lm = ComputeLayoutMetrics(controlWidth);
		if (Math.Abs(cachedMetricsWidth - controlWidth) < 0.1) {
			return;
		}

		int totalCount = ItemCount;
		FileEntryGroupSection[] groups = GroupSections;
		if (totalCount <= 0) {
			sectionMetrics = [];
			cachedTotalHeight = 0.0;
			cachedMetricsWidth = controlWidth;
			return;
		}

		if (groups is null || groups.Length == 0) {
			int rows = (totalCount + lm.Columns - 1) / lm.Columns;
			double itemsH = lm.IsTilesMode
				? ((rows * lm.ItemHeight) + ((rows - 1) * TileGap))
				: (rows * lm.ItemHeight);
			sectionMetrics = [
				new SectionMetric(
					GroupIndex: -1,
					HeaderTop: OuterTopPadding,
					HeaderBottom: OuterTopPadding,
					ItemsTop: OuterTopPadding,
					ItemsBottom: OuterTopPadding + itemsH,
					StartIndex: 0,
					Count: totalCount,
					RowCount: rows,
					IsCollapsed: false
				),
			];
			cachedTotalHeight = OuterTopPadding + itemsH + 14.0;
			cachedMetricsWidth = controlWidth;
			return;
		}

		SectionMetric[] built = new SectionMetric[groups.Length];
		double curY = OuterTopPadding;
		for (int g = 0; g < groups.Length; g++) {
			ref readonly FileEntryGroupSection sec = ref groups[g];
			double hdrTop = curY;
			double hdrBottom = hdrTop + ExplorerGroupHeaderRenderer.GroupHeaderHeight;
			int rows = (!sec.IsCollapsed && sec.Count > 0)
				? ((sec.Count + lm.Columns - 1) / lm.Columns)
				: 0;
			double itemsTop = rows > 0 ? (hdrBottom + 4.0) : hdrBottom;
			double itemsH = rows > 0
				? (lm.IsTilesMode ? ((rows * lm.ItemHeight) + ((rows - 1) * TileGap)) : (rows * lm.ItemHeight))
				: 0.0;
			double itemsBottom = itemsTop + itemsH;

			built[g] = new SectionMetric(
				GroupIndex: g,
				HeaderTop: hdrTop,
				HeaderBottom: hdrBottom,
				ItemsTop: itemsTop,
				ItemsBottom: itemsBottom,
				StartIndex: sec.StartIndex,
				Count: sec.Count,
				RowCount: rows,
				IsCollapsed: sec.IsCollapsed
			);
			curY = itemsBottom + (sec.IsCollapsed ? 4.0 : 12.0);
		}

		sectionMetrics = built;
		cachedTotalHeight = curY + 12.0;
		cachedMetricsWidth = controlWidth;
	}

	private bool TryGetItemDocumentRect(double controlWidth, int itemIndex, out Rect docRect) {
		docRect = default;
		if ((uint)itemIndex >= (uint)ItemCount) {
			return false;
		}

		EnsureSectionMetrics(controlWidth, out LayoutMetrics lm);
		for (int s = 0; s < sectionMetrics.Length; s++) {
			ref readonly SectionMetric sm = ref sectionMetrics[s];
			if (itemIndex >= sm.StartIndex && itemIndex < sm.StartIndex + sm.Count) {
				if (sm.IsCollapsed) {
					return false;
				}
				int local = itemIndex - sm.StartIndex;
				int row = local / lm.Columns;
				int col = local % lm.Columns;
				docRect = new Rect(
					OuterHorizontalPadding + (col * lm.ColStride),
					sm.ItemsTop + (row * lm.RowStride),
					lm.ItemWidth,
					lm.ItemHeight
				);
				return true;
			}
		}
		return false;
	}

	private void HitTestPoint(Point screenPos, out int hitItemIndex, out int hitGroupIndex) {
		hitItemIndex = -1;
		hitGroupIndex = -1;
		FileEntry[] items = Entries;
		if (items is null || items.Length == 0 || screenPos.X < 0 || screenPos.Y < 0 || screenPos.X > RenderSize.Width || screenPos.Y > RenderSize.Height) {
			return;
		}

		EnsureSectionMetrics(RenderSize.Width, out LayoutMetrics lm);
		double docY = screenPos.Y + VerticalOffset;

		for (int s = 0; s < sectionMetrics.Length; s++) {
			ref readonly SectionMetric sm = ref sectionMetrics[s];
			if (docY < sm.HeaderTop) {
				return;
			}
			if (sm.GroupIndex >= 0 && docY < sm.HeaderBottom) {
				hitGroupIndex = sm.GroupIndex;
				return;
			}
			if (!sm.IsCollapsed && sm.Count > 0 && docY >= sm.ItemsTop && docY <= sm.ItemsBottom) {
				double relX = screenPos.X - OuterHorizontalPadding;
				if (relX < 0.0) {
					return;
				}
				int col = (int)Math.Floor(relX / lm.ColStride);
				if (col < 0 || col >= lm.Columns || (relX - (col * lm.ColStride)) > lm.ItemWidth) {
					return;
				}
				double relY = docY - sm.ItemsTop;
				int row = (int)Math.Floor(relY / lm.RowStride);
				if (row < 0 || row >= sm.RowCount || (relY - (row * lm.RowStride)) > lm.ItemHeight) {
					return;
				}
				int local = (row * lm.Columns) + col;
				if ((uint)local < (uint)sm.Count) {
					int fullIdx = sm.StartIndex + local;
					if ((uint)fullIdx < (uint)items.Length) {
						hitItemIndex = fullIdx;
					}
				}
				return;
			}
		}
	}

	public (double Horizontal, double Vertical) GetScrollOffsets() => (0.0, VerticalOffset);

	public void SetScrollOffsets(double horizontal, double vertical) => SetVerticalOffset(vertical);

	public void ScrollRowIntoView(int itemIndex) {
		if ((uint)itemIndex >= (uint)ItemCount || viewport.Height <= 0.0) {
			return;
		}

		if (HasActiveGroups && !TryGetItemDocumentRect(Math.Max(320.0, viewport.Width), itemIndex, out _)) {
			FileEntryGroupSection[] secs = GroupSections;
			for (int i = 0; i < secs.Length; i++) {
				if (itemIndex >= secs[i].StartIndex && itemIndex < secs[i].EndIndexExclusive && secs[i].IsCollapsed) {
					GroupToggleCollapseRequested?.Invoke(secs[i].Key);
					break;
				}
			}
		}

		if (!TryGetItemDocumentRect(Math.Max(320.0, viewport.Width), itemIndex, out Rect docRect)) {
			return;
		}

		double top = Math.Max(0.0, docRect.Top - 8.0);
		double bottom = docRect.Bottom + 8.0;
		if (top < VerticalOffset) {
			SetVerticalOffset(top);
		} else if (bottom > VerticalOffset + viewport.Height) {
			SetVerticalOffset(bottom - viewport.Height);
		}
	}

	protected override Size MeasureOverride(Size availableSize) {
		double w = double.IsInfinity(availableSize.Width) ? 720.0 : availableSize.Width;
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

	private void UpdateScrollMetricsCore(Size viewSize) {
		EnsureSectionMetrics(viewSize.Width, out _);
		Size nextViewport = new(Math.Max(0.0, viewSize.Width), Math.Max(0.0, viewSize.Height));
		Size nextExtent = new(nextViewport.Width, Math.Max(nextViewport.Height, cachedTotalHeight));

		bool changed = nextViewport != viewport || nextExtent != extent;
		viewport = nextViewport;
		extent = nextExtent;

		double maxV = Math.Max(0.0, extent.Height - viewport.Height);
		if (VerticalOffset > maxV) {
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

		ThisPcPaletteBrushes brushes = EnsurePaletteBrushes();
		double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

		dc.DrawRectangle(brushes.Surface, null, new Rect(0.0, 0.0, size.Width, size.Height));

		FileEntry[] items = Entries;
		if (items is null || items.Length == 0) {
			DrawEmptyOrErrorOverlay(dc, brushes, size, pixelsPerDip);
			return;
		}

		EnsureSectionMetrics(size.Width, out LayoutMetrics lm);
		FileSelectionModel? sel = SelectionModel;
		bool controlFocused = IsKeyboardFocusWithin;
		double vTop = VerticalOffset;
		double vBottom = VerticalOffset + size.Height;
		FileEntryGroupSection[] groups = GroupSections;

		for (int s = 0; s < sectionMetrics.Length; s++) {
			ref readonly SectionMetric sm = ref sectionMetrics[s];
			if (sm.ItemsBottom < vTop && sm.HeaderBottom < vTop) {
				continue;
			}
			if (sm.HeaderTop > vBottom) {
				break;
			}

			if (sm.GroupIndex >= 0 && (uint)sm.GroupIndex < (uint)groups.Length
				&& sm.HeaderBottom >= vTop && sm.HeaderTop <= vBottom) {
				Rect hdrRect = new(
					6.0,
					sm.HeaderTop - VerticalOffset,
					Math.Max(32.0, size.Width - 12.0),
					ExplorerGroupHeaderRenderer.GroupHeaderHeight
				);
				bool grpHovered = sm.GroupIndex == hoverGroupIndex;
				ExplorerGroupHeaderRenderer.DrawGroupHeader(
					dc,
					hdrRect,
					in groups[sm.GroupIndex],
					grpHovered,
					cachedSemiBoldTypeface,
					cachedTypeface,
					brushes.RowHover,
					grpHovered ? brushes.Accent : brushes.TextPrimary,
					brushes.TextMuted,
					grpHovered ? brushes.TextPrimary : brushes.TextSecondary,
					brushes.RowSeparatorPen,
					pixelsPerDip
				);
			}

			if (!sm.IsCollapsed && sm.Count > 0 && sm.ItemsBottom >= vTop && sm.ItemsTop <= vBottom) {
				int firstRow = Math.Max(0, (int)Math.Floor((vTop - sm.ItemsTop) / lm.RowStride));
				int lastRow = Math.Min(sm.RowCount - 1, (int)Math.Floor((vBottom - sm.ItemsTop) / lm.RowStride));
				int startLocal = firstRow * lm.Columns;
				int endLocal = Math.Min(sm.Count - 1, ((lastRow + 1) * lm.Columns) - 1);

				for (int local = startLocal; local <= endLocal; local++) {
					int idx = sm.StartIndex + local;
					if ((uint)idx >= (uint)items.Length) {
						break;
					}
					int r = local / lm.Columns;
					int c = local % lm.Columns;
					Rect itemRect = new(
						OuterHorizontalPadding + (c * lm.ColStride),
						sm.ItemsTop + (r * lm.RowStride) - VerticalOffset,
						lm.ItemWidth,
						lm.ItemHeight
					);
					if (itemRect.Bottom < 0.0 || itemRect.Top > size.Height) {
						continue;
					}

					if (lm.IsTilesMode) {
						DrawDriveTileCard(dc, brushes, idx, in items[idx], itemRect, sel, controlFocused, pixelsPerDip);
					} else {
						DrawDriveContentBarRow(dc, brushes, idx, in items[idx], itemRect, sel, controlFocused, pixelsPerDip);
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

	private void DrawDriveContentBarRow(
		DrawingContext dc,
		ThisPcPaletteBrushes brushes,
		int index,
		in FileEntry entry,
		Rect rowRect,
		FileSelectionModel? sel,
		bool controlFocused,
		double pixelsPerDip
	) {
		bool isSelected = sel is not null && sel.IsSelected(index);
		bool isFocused = sel is not null && sel.FocusedIndex == index;
		bool isHovered = index == hoverIndex;
		bool isDropTarget = index == dropTargetIndex;

		if (isDropTarget) {
			dc.DrawRoundedRectangle(brushes.DropTargetFill, brushes.DropTargetPen, rowRect, 4.0, 4.0);
		} else if (isSelected) {
			Brush fill = controlFocused ? brushes.RowSelected : brushes.RowSelectedInactive;
			Pen border = controlFocused ? brushes.SelectedOutlinePen : brushes.FocusOutlinePen;
			dc.DrawRoundedRectangle(fill, border, rowRect, 4.0, 4.0);
		} else if (isHovered) {
			dc.DrawRoundedRectangle(brushes.RowHover, null, rowRect, 4.0, 4.0);
		} else if (isFocused && controlFocused) {
			dc.DrawRoundedRectangle(null, brushes.FocusOutlinePen, rowRect, 4.0, 4.0);
		}

		double sepY = Math.Floor(rowRect.Bottom) - 0.5;
		dc.DrawLine(brushes.RowSeparatorPen, new Point(rowRect.X + 8.0, sepY), new Point(rowRect.Right - 8.0, sepY));

		bool isPortableOrFolder = entry.Kind == FileEntryKind.Directory
			|| (entry.Kind == FileEntryKind.Drive && entry.DriveKind == DriveKind.PortableDevice);
		bool isDimmed = entry.Kind == FileEntryKind.Drive && !entry.IsDriveOnline;

		if (isDimmed) {
			dc.PushOpacity(0.62);
		}

		// 1. 左侧 32x32 驱动器/设备/系统文件夹图标
		const double iconSize = 32.0;
		Rect iconRect = new(rowRect.X + 18.0, rowRect.Y + ((rowRect.Height - iconSize) * 0.5), iconSize, iconSize);
		DrawDriveIcon(dc, brushes, in entry, iconRect);

		// 2. 中部名称 + 宽容量进度条（便携设备与系统文件夹不画空容量条）
		double barLeft = iconRect.Right + 14.0;
		double availAfterIcon = Math.Max(160.0, rowRect.Right - barLeft - 14.0);
		const double metaGap = 18.0;
		double rightMetaSlot = availAfterIcon >= 250.0 ? Math.Clamp(availAfterIcon * 0.42, 148.0, 280.0) : 0.0;
		double barWidth = Math.Clamp(availAfterIcon - rightMetaSlot - (rightMetaSlot > 0.0 ? metaGap : 0.0), 92.0, 500.0);

		FormattedText nameFt = new(
			entry.Name,
			CultureInfo.CurrentUICulture,
			FlowDirection.LeftToRight,
			isSelected ? cachedSemiBoldTypeface : cachedTypeface,
			14.0,
			brushes.TextPrimary,
			pixelsPerDip
		) {
			MaxTextWidth = barWidth,
			MaxLineCount = 1,
			Trimming = TextTrimming.CharacterEllipsis,
		};
		double rowCenterY = rowRect.Y + (rowRect.Height * 0.5);
		double topLineY = isPortableOrFolder
			? Math.Max(rowRect.Y + 2.0, rowCenterY - (nameFt.Height * 0.5))
			: Math.Max(rowRect.Y + 2.0, rowCenterY - 21.0);
		double barTopY = Math.Min(rowRect.Bottom - 16.0, topLineY + 22.0);

		DrawEntryNameWithHighlight(dc, brushes, index, entry.Name, nameFt, new Point(barLeft, topLineY), isSelected);

		const double barHeight = 14.0;
		Rect trackRect = new(barLeft, barTopY, barWidth, barHeight);
		if (!isPortableOrFolder) {
			dc.DrawRoundedRectangle(brushes.CapacityTrackFill, brushes.CapacityTrackBorderPen, trackRect, 2.0, 2.0);

			if (entry.IsDriveOnline && !entry.IsDriveSpaceUnchecked && entry.SizeBytes > 0) {
				double ratio = entry.DriveUsedRatio;
				double fillW = Math.Max(0.0, (barWidth - 2.0) * ratio);
				if (fillW >= 2.0) {
					// 空间占用 >= 90% 时自动切换警示红
					Brush barFill = ratio >= 0.90 ? brushes.CapacityCriticalFill : brushes.CapacityNormalFill;
					dc.DrawRoundedRectangle(barFill, null, new Rect(trackRect.X + 1.0, trackRect.Y + 1.0, fillW, barHeight - 2.0), 1.5, 1.5);
				}
			}
		}

		// 3. 右侧元数据
		if (rightMetaSlot >= 110.0) {
			AppSettingsModel settings = AppSettingsService.Instance.Model;
			double metaLeft = trackRect.Right + metaGap;
			double metaMaxW = Math.Max(60.0, rowRect.Right - metaLeft - 10.0);

			if (isPortableOrFolder) {
				string kindLabel = entry.Kind == FileEntryKind.Directory
					? "系统文件夹"
					: (string.IsNullOrWhiteSpace(entry.DriveFormat) ? "便携设备" : entry.DriveFormat);
				FormattedText kindFt = new(
					kindLabel,
					CultureInfo.CurrentUICulture,
					FlowDirection.LeftToRight,
					cachedTypeface,
					12.0,
					brushes.TextSecondary,
					pixelsPerDip
				) {
					MaxTextWidth = metaMaxW,
					MaxLineCount = 1,
					Trimming = TextTrimming.CharacterEllipsis,
				};
				dc.DrawText(kindFt, new Point(metaLeft, rowCenterY - (kindFt.Height * 0.5)));
			} else {
				string fsText = !entry.IsDriveOnline
					? "离线 / 未连接"
					: string.IsNullOrWhiteSpace(entry.DriveFormat)
						? GetFallbackDriveKindText(entry.DriveKind)
						: entry.DriveFormat;

				if (entry.IsDriveOnline && !entry.IsDriveSpaceUnchecked) {
					if (settings.ThisPcShowClusterSize && entry.DriveClusterSizeBytes > 0) {
						fsText = $"{fsText} ({FormatClusterSizeLabel(entry.DriveClusterSizeBytes)})";
					}
					if (settings.ThisPcShowVolumeSerial && !string.IsNullOrEmpty(entry.DriveVolumeSerial)) {
						fsText = $"{fsText}  {entry.DriveVolumeSerial}";
					}
				}

				FormattedText fsFt = new(
					fsText,
					CultureInfo.CurrentUICulture,
					FlowDirection.LeftToRight,
					cachedTypeface,
					12.0,
					entry.IsDriveOnline ? brushes.TextSecondary : brushes.WarningIcon,
					pixelsPerDip
				) {
					MaxTextWidth = metaMaxW,
					MaxLineCount = 1,
					Trimming = TextTrimming.CharacterEllipsis,
				};
				dc.DrawText(fsFt, new Point(metaLeft, topLineY + 2.0));

				string capLine;
				if (entry.IsDriveSpaceUnchecked) {
					capLine = "未检查";
				} else if (entry.IsDriveOnline && entry.SizeBytes > 0 && entry.DriveFreeBytes >= 0) {
					capLine = $"{FileFormatHelper.FormatSize(entry.DriveFreeBytes)} 可用，共 {FileFormatHelper.FormatSize(entry.SizeBytes)}";
					if (settings.ThisPcShowUsedPercentage) {
						capLine = $"{capLine} ({entry.DriveUsedRatio * 100.0:0.#}% 已用)";
					}
				} else {
					capLine = entry.IsDriveOnline ? "容量未知" : "网络或设备当前不可达";
				}

				FormattedText capFt = new(
					capLine,
					CultureInfo.CurrentUICulture,
					FlowDirection.LeftToRight,
					cachedTypeface,
					12.0,
					entry.IsDriveSpaceUnchecked ? brushes.TextMuted : brushes.TextSecondary,
					pixelsPerDip
				) {
					MaxTextWidth = metaMaxW,
					MaxLineCount = 1,
					Trimming = TextTrimming.CharacterEllipsis,
				};
				dc.DrawText(capFt, new Point(metaLeft, barTopY - 2.0));
			}
		}

		if (isDimmed) {
			dc.Pop();
		}
	}

	private void DrawDriveTileCard(
		DrawingContext dc,
		ThisPcPaletteBrushes brushes,
		int index,
		in FileEntry entry,
		Rect cardRect,
		FileSelectionModel? sel,
		bool controlFocused,
		double pixelsPerDip
	) {
		bool isSelected = sel is not null && sel.IsSelected(index);
		bool isFocused = sel is not null && sel.FocusedIndex == index;
		bool isHovered = index == hoverIndex;
		bool isDropTarget = index == dropTargetIndex;

		if (isDropTarget) {
			dc.DrawRoundedRectangle(brushes.DropTargetFill, brushes.DropTargetPen, cardRect, 4.0, 4.0);
		} else if (isSelected) {
			Brush fill = controlFocused ? brushes.RowSelected : brushes.RowSelectedInactive;
			Pen border = controlFocused ? brushes.SelectedOutlinePen : brushes.FocusOutlinePen;
			dc.DrawRoundedRectangle(fill, border, cardRect, 4.0, 4.0);
		} else if (isHovered) {
			dc.DrawRoundedRectangle(brushes.RowHover, brushes.CardBorderPen, cardRect, 4.0, 4.0);
		} else {
			dc.DrawRoundedRectangle(brushes.TileSurface, brushes.CardBorderPen, cardRect, 4.0, 4.0);
			if (isFocused && controlFocused) {
				dc.DrawRoundedRectangle(null, brushes.FocusOutlinePen, cardRect, 4.0, 4.0);
			}
		}

		AppSettingsModel settings = AppSettingsService.Instance.Model;
		bool largeTiles = settings.ThisPcLargeTilesMode;
		bool isPortableOrFolder = entry.Kind == FileEntryKind.Directory
			|| (entry.Kind == FileEntryKind.Drive && entry.DriveKind == DriveKind.PortableDevice);
		bool isDimmed = entry.Kind == FileEntryKind.Drive && !entry.IsDriveOnline;

		if (isDimmed) {
			dc.PushOpacity(0.62);
		}

		double iconSize = largeTiles ? 36.0 : 32.0;
		double iconY = largeTiles ? (cardRect.Y + 12.0) : (cardRect.Y + ((cardRect.Height - iconSize) * 0.5));
		Rect iconRect = new(cardRect.X + 12.0, iconY, iconSize, iconSize);
		DrawDriveIcon(dc, brushes, in entry, iconRect);

		double contentLeft = iconRect.Right + 10.0;
		double contentW = Math.Max(80.0, cardRect.Right - contentLeft - 12.0);

		FormattedText nameFt = new(
			entry.Name,
			CultureInfo.CurrentUICulture,
			FlowDirection.LeftToRight,
			cachedSemiBoldTypeface,
			14.0,
			brushes.TextPrimary,
			pixelsPerDip
		) {
			MaxTextWidth = contentW,
			MaxLineCount = 1,
			Trimming = TextTrimming.CharacterEllipsis,
		};
		DrawEntryNameWithHighlight(dc, brushes, index, entry.Name, nameFt, new Point(contentLeft, cardRect.Y + 8.0), isSelected);

		if (isPortableOrFolder) {
			string kindLabel = entry.Kind == FileEntryKind.Directory
				? "系统文件夹"
				: (string.IsNullOrWhiteSpace(entry.DriveFormat) ? "便携设备" : entry.DriveFormat);
			FormattedText kindFt = new(
				kindLabel,
				CultureInfo.CurrentUICulture,
				FlowDirection.LeftToRight,
				cachedTypeface,
				12.0,
				brushes.TextMuted,
				pixelsPerDip
			) {
				MaxTextWidth = contentW,
				MaxLineCount = 1,
				Trimming = TextTrimming.CharacterEllipsis,
			};
			dc.DrawText(kindFt, new Point(contentLeft, cardRect.Y + 30.0));
		} else {
			Rect trackRect = new(contentLeft, cardRect.Y + 30.0, contentW, 10.0);
			dc.DrawRoundedRectangle(brushes.CapacityTrackFill, brushes.CapacityTrackBorderPen, trackRect, 2.0, 2.0);
			if (entry.IsDriveOnline && !entry.IsDriveSpaceUnchecked && entry.SizeBytes > 0) {
				double ratio = entry.DriveUsedRatio;
				double fillW = Math.Max(0.0, (contentW - 2.0) * ratio);
				if (fillW >= 2.0) {
					Brush barFill = ratio >= 0.90 ? brushes.CapacityCriticalFill : brushes.CapacityNormalFill;
					dc.DrawRoundedRectangle(barFill, null, new Rect(trackRect.X + 1.0, trackRect.Y + 1.0, fillW, 8.0), 1.5, 1.5);
				}
			}

			if (largeTiles) {
				string line1;
				string line2;
				if (entry.IsDriveSpaceUnchecked) {
					line1 = "可用空间: 未检查";
					line2 = "总大小: 未检查";
				} else if (entry.IsDriveOnline && entry.SizeBytes > 0 && entry.DriveFreeBytes >= 0) {
					line1 = $"可用空间: {FileFormatHelper.FormatSize(entry.DriveFreeBytes)}";
					if (settings.ThisPcShowUsedPercentage) {
						line1 = $"{line1} ({entry.DriveUsedRatio * 100.0:0.#}% 已用)";
					}
					line2 = $"总大小: {FileFormatHelper.FormatSize(entry.SizeBytes)}";
					if (!string.IsNullOrWhiteSpace(entry.DriveFormat)) {
						line2 = $"{line2} ({entry.DriveFormat})";
					}
				} else {
					line1 = entry.IsDriveOnline ? "容量未知" : "离线或不可用";
					line2 = string.Empty;
				}

				string line3 = BuildOptionalTileExtraLine(in entry, settings);

				DrawTileSubLine(dc, line1, brushes.TextSecondary, contentLeft, cardRect.Y + 44.0, contentW, pixelsPerDip);
				if (!string.IsNullOrEmpty(line2)) {
					DrawTileSubLine(dc, line2, brushes.TextMuted, contentLeft, cardRect.Y + 60.0, contentW, pixelsPerDip);
				}
				if (!string.IsNullOrEmpty(line3)) {
					DrawTileSubLine(dc, line3, brushes.TextMuted, contentLeft, cardRect.Y + 76.0, contentW, pixelsPerDip);
				}
			} else {
				string subText;
				if (entry.IsDriveSpaceUnchecked) {
					subText = "未检查";
				} else if (entry.IsDriveOnline && entry.SizeBytes > 0 && entry.DriveFreeBytes >= 0) {
					subText = $"{FileFormatHelper.FormatSize(entry.DriveFreeBytes)} 可用 / {FileFormatHelper.FormatSize(entry.SizeBytes)}";
					if (settings.ThisPcShowUsedPercentage) {
						subText = $"{subText} ({entry.DriveUsedRatio * 100.0:0.#}%)";
					} else if (!string.IsNullOrWhiteSpace(entry.DriveFormat)) {
						subText = $"{subText} ({entry.DriveFormat})";
					}
				} else {
					subText = "离线或不可用";
				}

				DrawTileSubLine(dc, subText, brushes.TextMuted, contentLeft, cardRect.Y + 46.0, contentW, pixelsPerDip);

				string extraLine = BuildOptionalTileExtraLine(in entry, settings);
				if (!string.IsNullOrEmpty(extraLine)) {
					DrawTileSubLine(dc, extraLine, brushes.TextMuted, contentLeft, cardRect.Y + 62.0, contentW, pixelsPerDip);
				}
			}
		}

		if (isDimmed) {
			dc.Pop();
		}
	}

	private static void DrawDriveIcon(
		DrawingContext dc,
		ThisPcPaletteBrushes brushes,
		in FileEntry entry,
		Rect iconRect
	) {
		FileIconVisual vis = FileIconService.Instance.ResolveVisual(in entry, autoQueueNativeIcon: true);
		if (vis.NativeIcon is not null) {
			dc.DrawImage(vis.NativeIcon, iconRect);
			return;
		}
		if (vis.CustomFallbackBrush is not null) {
			IconLibrary.Draw(dc, vis.FallbackIcon, vis.CustomFallbackBrush, iconRect);
			return;
		}

		bool isSystemDrive = entry.Kind == FileEntryKind.Drive
			&& string.Equals(entry.FullPath, SystemOsDriveRoot, StringComparison.OrdinalIgnoreCase);
		IconNameEnum fallback = entry.Kind == FileEntryKind.Directory
			? IconNameEnum.Folder_Regular
			: entry.DriveKind switch {
				DriveKind.Network => IconNameEnum.Server_Regular,
				DriveKind.Removable => IconNameEnum.Storage_Regular,
				DriveKind.PortableDevice => IconNameEnum.Phone_Regular,
				_ => IconNameEnum.HardDrive_Regular,
			};
		Brush tint = entry.Kind == FileEntryKind.Directory
			? brushes.Accent
			: !entry.IsDriveOnline
				? brushes.TextMuted
				: entry.DriveKind == DriveKind.PortableDevice
					? brushes.Accent
					: entry.DriveKind == DriveKind.Network
						? brushes.NetworkOnlineBadge
						: (isSystemDrive ? brushes.Accent : brushes.TextSecondary);
		IconLibrary.Draw(dc, fallback, tint, iconRect);

		if (isSystemDrive) {
			Rect badgeBg = new(iconRect.X - 1.0, iconRect.Y - 1.0, 14.0, 14.0);
			dc.DrawRoundedRectangle(brushes.Surface, null, badgeBg, 2.0, 2.0);
			IconLibrary.Draw(dc, IconNameEnum.Grid_Filled, brushes.Accent, new Rect(iconRect.X, iconRect.Y, 12.0, 12.0));
		} else if (entry.Kind == FileEntryKind.Drive && entry.DriveKind == DriveKind.Network) {
			Brush pipeBrush = entry.IsDriveOnline ? brushes.NetworkOnlineBadge : brushes.WarningIcon;
			dc.DrawRoundedRectangle(pipeBrush, null, new Rect(iconRect.X + 4.0, iconRect.Bottom - 3.0, iconRect.Width - 8.0, 3.0), 1.5, 1.5);
		}
	}

	private void DrawTileSubLine(
		DrawingContext dc,
		string text,
		Brush brush,
		double left,
		double top,
		double maxWidth,
		double pixelsPerDip
	) {
		FormattedText ft = new(
			text,
			CultureInfo.CurrentUICulture,
			FlowDirection.LeftToRight,
			cachedTypeface,
			12.0,
			brush,
			pixelsPerDip
		) {
			MaxTextWidth = maxWidth,
			MaxLineCount = 1,
			Trimming = TextTrimming.CharacterEllipsis,
		};
		dc.DrawText(ft, new Point(left, top));
	}

	private static string BuildOptionalTileExtraLine(in FileEntry entry, AppSettingsModel settings) {
		if (!entry.IsDriveOnline || entry.IsDriveSpaceUnchecked) {
			return string.Empty;
		}
		string serialPart = settings.ThisPcShowVolumeSerial && !string.IsNullOrEmpty(entry.DriveVolumeSerial)
			? $"卷序列号: {entry.DriveVolumeSerial}"
			: string.Empty;
		string clusterPart = settings.ThisPcShowClusterSize && entry.DriveClusterSizeBytes > 0
			? $"簇: {FormatClusterSizeLabel(entry.DriveClusterSizeBytes)}"
			: string.Empty;
		if (serialPart.Length > 0 && clusterPart.Length > 0) {
			return $"{serialPart}  {clusterPart}";
		}
		return serialPart.Length > 0 ? serialPart : clusterPart;
	}

	private static string FormatClusterSizeLabel(int clusterSizeBytes) =>
		clusterSizeBytes >= 1024 && clusterSizeBytes % 1024 == 0
			? $"{clusterSizeBytes / 1024} KB"
			: $"{clusterSizeBytes} B";

	private static string GetFallbackDriveKindText(DriveKind kind) => kind switch {
		DriveKind.Network => "网络驱动器",
		DriveKind.Removable => "可移动磁盘",
		DriveKind.CdRom => "光盘驱动器",
		DriveKind.PortableDevice => "便携设备",
		_ => "本地磁盘",
	};

	private void DrawEmptyOrErrorOverlay(DrawingContext dc, ThisPcPaletteBrushes brushes, Size size, double pixelsPerDip) {
		if (string.IsNullOrEmpty(EmptyMessage)) {
			return;
		}
		FormattedText ft = new(
			EmptyMessage,
			CultureInfo.CurrentUICulture,
			FlowDirection.LeftToRight,
			cachedTypeface,
			14.0,
			IsErrorState ? brushes.CapacityCriticalFill : brushes.TextMuted,
			pixelsPerDip
		) {
			MaxTextWidth = Math.Max(80.0, size.Width - 48.0),
			TextAlignment = TextAlignment.Center,
		};
		dc.DrawText(ft, new Point(Math.Max(16.0, (size.Width - ft.WidthIncludingTrailingWhitespace) * 0.5), Math.Max(24.0, (size.Height - ft.Height) * 0.38)));
	}

	#region Mouse, Marquee, Drag-Drop & Keyboard

	protected override void OnMouseMove(MouseEventArgs e) {
		base.OnMouseMove(e);
		Point pos = e.GetPosition(this);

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
				}
			}
			if (isMarqueeDragging) {
				marqueeCurrentScreen = pos;
				UpdateMarqueeSelection(pos);
				UpdateAutoScrollTimer(pos);
				InvalidateVisual();
			}
			return;
		}

		HitTestPoint(pos, out int hitIdx, out int hitGrp);
		if (hitIdx != hoverIndex || hitGrp != hoverGroupIndex) {
			hoverIndex = hitIdx;
			hoverGroupIndex = hitGrp;
			UpdateHoverToolTip(hitIdx, hitGrp, pos);
			InvalidateVisual();
		} else if (hitIdx >= 0 || hitGrp >= 0) {
			toolTipController.OnPointerMovedInCurrentItem(pos);
		}
	}

	private void UpdateHoverToolTip(int itemIndex, int grpIdx, Point pointerPos) {
		if (grpIdx >= 0 && GroupSections is { Length: > 0 } && (uint)grpIdx < (uint)GroupSections.Length) {
			ref readonly FileEntryGroupSection groupSec = ref GroupSections[grpIdx];
			string groupTip = ExplorerGroupHeaderRenderer.BuildGroupHeaderTooltipText(in groupSec, Entries);
			toolTipController.UpdateHover(("group", groupSec.Key), groupTip, pointerPos);
			return;
		}

		FileEntry[] items = Entries;
		if (items is null || (uint)itemIndex >= (uint)items.Length) {
			toolTipController.Hide();
			return;
		}
		ref readonly FileEntry entry = ref items[itemIndex];
		string tipText;
		if (entry.Kind == FileEntryKind.Drive && entry.DriveKind == DriveKind.Network) {
			string? remoteUnc = LocalFileSystemProvider.TryGetNetworkDriveRemotePath(entry.FullPath);
			tipText = !string.IsNullOrEmpty(remoteUnc)
				? $"{entry.Name}\n{remoteUnc}"
				: entry.Name;
		} else {
			tipText = entry.Name;
		}
		toolTipController.UpdateHover((itemIndex, entry.FullPath), tipText, pointerPos);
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

		HitTestPoint(pos, out int hitIdx, out int hitGrp);
		if (!alt && hitGrp >= 0 && (uint)hitGrp < (uint)GroupSections.Length) {
			ref readonly FileEntryGroupSection groupSec = ref GroupSections[hitGrp];
			if (ExplorerGroupHeaderRenderer.IsChevronHit(pos.X - 6.0) || e.ClickCount >= 2) {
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
		} else if (sel.IsSelected(hitIdx) && sel.SelectedCount > 1) {
			pendingDeferredSingleSelectIndex = hitIdx;
			sel.MoveFocusOnly(hitIdx);
		} else {
			sel.SelectSingle(hitIdx);
		}

		e.Handled = e.StylusDevice is null;
	}

	protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) {
		base.OnMouseLeftButtonUp(e);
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
		HitTestPoint(pos, out int hitIdx, out int hitGrp);
		if (hitGrp >= 0 && (uint)hitGrp < (uint)GroupSections.Length) {
			if (GroupHeaderContextMenuRequested is not null) {
				GroupHeaderContextMenuRequested.Invoke(new GroupHeaderContextMenuRequest(
					PlacementTarget: this,
					Section: GroupSections[hitGrp],
					SelectionModel: SelectionModel,
					Entries: Entries,
					ScreenPixelPoint: SafePointToScreenPixels(pos),
					PreferNativeShellMenu: preferNativeShellMenu
				));
			} else {
				ExplorerGroupHeaderRenderer.OpenGroupHeaderContextMenu(
					this,
					in GroupSections[hitGrp],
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
			HitTestPoint(e.GetPosition(this), out int hitIdx, out _);
			FileEntry[] items = Entries;
			if (items is not null && (uint)hitIdx < (uint)items.Length) {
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
		if (dropTargetIndex != -1) {
			dropTargetIndex = -1;
			InvalidateVisual();
		}
	}

	protected override void OnDrop(DragEventArgs e) {
		base.OnDrop(e);
		HitTestPoint(e.GetPosition(this), out int hitIdx, out _);
		FileEntry[] items = Entries;
		string? targetDrive = (items is not null && (uint)hitIdx < (uint)items.Length && items[hitIdx].IsDriveOnline)
			? items[hitIdx].FullPath
			: null;

		DragDropEffects resolved = ExplorerDropHelper.ResolveDropEffect(
			e.Data,
			e.KeyStates,
			e.AllowedEffects,
			targetDrive,
			out List<string> sourcePaths
		);

		dropTargetIndex = -1;
		InvalidateVisual();
		e.Effects = resolved;
		e.Handled = true;

		if (resolved is DragDropEffects.Copy or DragDropEffects.Move
			&& !string.IsNullOrEmpty(targetDrive)
			&& sourcePaths.Count > 0) {
			FilesDropped?.Invoke(new FileDropRequest(
				SourcePaths: sourcePaths,
				TargetDirectory: targetDrive,
				IsMove: resolved == DragDropEffects.Move
			));
		}
	}

	private void EvaluateIncomingDrag(DragEventArgs e) {
		HitTestPoint(e.GetPosition(this), out int hitIdx, out _);
		FileEntry[] items = Entries;
		string? targetDrive = (items is not null && (uint)hitIdx < (uint)items.Length && items[hitIdx].IsDriveOnline)
			? items[hitIdx].FullPath
			: null;

		DragDropEffects resolved = ExplorerDropHelper.ResolveDropEffect(
			e.Data,
			e.KeyStates,
			e.AllowedEffects,
			targetDrive,
			out _
		);

		int nextDrop = resolved != DragDropEffects.None ? hitIdx : -1;
		if (nextDrop != dropTargetIndex) {
			dropTargetIndex = nextDrop;
			InvalidateVisual();
		}
		e.Effects = resolved;
		e.Handled = true;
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

	private void UpdateMarqueeSelection(Point currentScreenPos) {
		FileSelectionModel? sel = SelectionModel;
		int count = ItemCount;
		if (sel is null || count == 0) {
			return;
		}

		if (marqueeHitMask.Length < count) {
			marqueeHitMask = new bool[Math.Max(count, 64)];
		} else {
			Array.Clear(marqueeHitMask, 0, count);
		}

		Point curDoc = new(currentScreenPos.X, currentScreenPos.Y + VerticalOffset);
		Rect boxDoc = new(
			Math.Min(marqueeStartDoc.X, curDoc.X),
			Math.Min(marqueeStartDoc.Y, curDoc.Y),
			Math.Abs(curDoc.X - marqueeStartDoc.X),
			Math.Abs(curDoc.Y - marqueeStartDoc.Y)
		);

		int firstHit = -1;
		int lastHit = -1;
		for (int i = 0; i < count; i++) {
			if (TryGetItemDocumentRect(RenderSize.Width, i, out Rect itemDoc) && boxDoc.IntersectsWith(itemDoc)) {
				marqueeHitMask[i] = true;
				if (firstHit < 0) {
					firstHit = i;
				}
				lastHit = i;
			}
		}

		int focusIdx = curDoc.Y >= marqueeStartDoc.Y ? lastHit : firstHit;
		sel.ApplyMarqueeMask(marqueeHitMask.AsSpan(0, count), marqueeInvertBaseline, marqueeBaseline, focusIdx);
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
		UpdateMarqueeSelection(marqueeCurrentScreen);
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
		if (IsMouseCaptured) {
			ReleaseMouseCapture();
		}
		if (wasDragging) {
			InvalidateVisual();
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
		HitTestPoint(pos, out int hitIdx, out int hitGrp);
		if (hitGrp >= 0 && (uint)hitGrp < (uint)GroupSections.Length) {
			ref readonly FileEntryGroupSection groupSec = ref GroupSections[hitGrp];
			if (ExplorerGroupHeaderRenderer.IsChevronHit(pos.X - 6.0) || isDoubleTap) {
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
		e.Mode = ManipulationModes.TranslateY;
		pendingDeferredSingleSelectIndex = -1;
		e.Handled = true;
	}

	protected override void OnManipulationDelta(ManipulationDeltaEventArgs e) {
		double dy = e.DeltaManipulation.Translation.Y;
		if (Math.Abs(dy) > 1.0) {
			touchRecognizer.NotifyManipulationMovement();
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

		if (e.Key == Key.Back && mods == ModifierKeys.None && typeAhead.IsActive) {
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

		if (e.Key == Key.Apps || (shift && !ctrl && (e.Key == Key.F10 || e.SystemKey == Key.F10))) {
			bool hasSel = sel.SelectedCount > 0 && (uint)sel.FocusedIndex < (uint)items.Length;
			Point anchor = new(36.0, 36.0);
			if (hasSel && TryGetItemDocumentRect(RenderSize.Width, sel.FocusedIndex, out Rect doc)) {
				anchor = new Point(doc.X + 24.0, Math.Clamp(doc.Bottom - VerticalOffset - 4.0, 8.0, Math.Max(8.0, RenderSize.Height - 8.0)));
			}
			ContextMenuRequested?.Invoke(new DetailsContextMenuRequest(
				IsBlankArea: !hasSel,
				LocalPoint: anchor,
				ScreenPixelPoint: SafePointToScreenPixels(anchor),
				PreferNativeShellMenu: e.Key == Key.Apps && shift && !ctrl
			));
			e.Handled = true;
			return;
		}

		if (items.Length == 0) {
			return;
		}

		EnsureSectionMetrics(RenderSize.Width, out LayoutMetrics lm);
		int cur = sel.FocusedIndex >= 0 && sel.FocusedIndex < items.Length ? sel.FocusedIndex : 0;
		int target = -1;

		switch (e.Key) {
			case Key.Down:
				target = sel.FocusedIndex < 0 ? FindFirstVisibleIndex() : StepVertical(in lm, cur, 1);
				break;
			case Key.Up:
				target = sel.FocusedIndex < 0 ? FindFirstVisibleIndex() : StepVertical(in lm, cur, -1);
				break;
			case Key.Right:
				target = sel.FocusedIndex < 0
					? FindFirstVisibleIndex()
					: (lm.IsTilesMode ? StepHorizontal(cur, 1) : StepVertical(in lm, cur, 1));
				break;
			case Key.Left:
				target = sel.FocusedIndex < 0
					? FindFirstVisibleIndex()
					: (lm.IsTilesMode ? StepHorizontal(cur, -1) : StepVertical(in lm, cur, -1));
				break;
			case Key.Home:
				target = FindFirstVisibleIndex();
				break;
			case Key.End:
				target = FindLastVisibleIndex();
				break;
			case Key.PageDown:
				target = sel.FocusedIndex < 0 ? FindFirstVisibleIndex() : StepVertical(in lm, cur, 5);
				break;
			case Key.PageUp:
				target = sel.FocusedIndex < 0 ? FindFirstVisibleIndex() : StepVertical(in lm, cur, -5);
				break;
			case Key.Space: {
				int spaceIdx = sel.FocusedIndex >= 0 && sel.FocusedIndex < items.Length
					? sel.FocusedIndex
					: FindFirstVisibleIndex();
				if (spaceIdx >= 0) {
					if (ctrl) {
						sel.ToggleAt(spaceIdx);
					} else if (!sel.IsSelected(spaceIdx)) {
						sel.SelectSingle(spaceIdx);
					}
				}
				e.Handled = true;
				return;
			}
			case Key.Enter:
				if (sel.FocusedIndex >= 0 && (uint)sel.FocusedIndex < (uint)items.Length) {
					if (ctrl) {
						OpenInNewTabRequested?.Invoke(items[sel.FocusedIndex].ToLocation());
					} else {
						ItemActivated?.Invoke(items[sel.FocusedIndex]);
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

	private void DrawEntryNameWithHighlight(
		DrawingContext dc,
		ThisPcPaletteBrushes brushes,
		int index,
		string name,
		FormattedText nameFt,
		Point origin,
		bool isSelected
	) {
		if (typeAhead.IsActive && typeAhead.HasMatch && typeAhead.MatchedIndex == index) {
			TextHighlightRenderer.DrawFormattedTextWithHighlight(
				dc,
				nameFt,
				origin,
				name.Length,
				typeAhead.MatchedSpan,
				brushes.HighlightStrongBg,
				brushes.HighlightStrongText
			);
			return;
		}

		if (!highlightMatcher.IsEmpty) {
			highlightMatcher.CollectHighlightSpans(name.AsSpan(), highlightSpanBuffer);
			if (highlightSpanBuffer.Count > 0) {
				TextHighlightRenderer.DrawFormattedTextWithHighlights(
					dc,
					nameFt,
					origin,
					name.Length,
					highlightSpanBuffer,
					isSelected ? brushes.HighlightStrongBg : brushes.HighlightSoftBg,
					isSelected ? brushes.HighlightStrongText : brushes.HighlightSoftText
				);
				return;
			}
		}

		dc.DrawText(nameFt, origin);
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

	private int FindFirstVisibleIndex() {
		for (int s = 0; s < sectionMetrics.Length; s++) {
			if (!sectionMetrics[s].IsCollapsed && sectionMetrics[s].Count > 0) {
				return sectionMetrics[s].StartIndex;
			}
		}
		return ItemCount > 0 ? 0 : -1;
	}

	private int FindLastVisibleIndex() {
		for (int s = sectionMetrics.Length - 1; s >= 0; s--) {
			if (!sectionMetrics[s].IsCollapsed && sectionMetrics[s].Count > 0) {
				return sectionMetrics[s].StartIndex + sectionMetrics[s].Count - 1;
			}
		}
		return ItemCount > 0 ? (ItemCount - 1) : -1;
	}

	private int StepHorizontal(int cur, int dir) {
		int probe = cur + dir;
		while ((uint)probe < (uint)ItemCount) {
			if (TryGetItemDocumentRect(RenderSize.Width, probe, out _)) {
				return probe;
			}
			probe += dir;
		}
		return cur;
	}

	private int StepVertical(in LayoutMetrics lm, int cur, int rowDelta) {
		int dir = rowDelta >= 0 ? 1 : -1;
		int steps = Math.Abs(rowDelta);
		int idx = cur;

		for (int step = 0; step < steps; step++) {
			int next = StepSingleRow(in lm, idx, dir);
			if (next == idx) {
				break;
			}
			idx = next;
		}
		return idx;
	}

	private int StepSingleRow(in LayoutMetrics lm, int cur, int dir) {
		int curSec = -1;
		for (int s = 0; s < sectionMetrics.Length; s++) {
			if (cur >= sectionMetrics[s].StartIndex && cur < sectionMetrics[s].StartIndex + sectionMetrics[s].Count) {
				curSec = s;
				break;
			}
		}
		if (curSec < 0) {
			return FindFirstVisibleIndex();
		}

		ref readonly SectionMetric sm = ref sectionMetrics[curSec];
		int local = Math.Max(0, cur - sm.StartIndex);
		int col = local % lm.Columns;
		int row = local / lm.Columns;

		if (!sm.IsCollapsed) {
			int nextRow = row + dir;
			if (nextRow >= 0 && nextRow < sm.RowCount) {
				return sm.StartIndex + Math.Min(sm.Count - 1, (nextRow * lm.Columns) + col);
			}
		}

		for (int s = curSec + dir; s >= 0 && s < sectionMetrics.Length; s += dir) {
			ref readonly SectionMetric nextSm = ref sectionMetrics[s];
			if (nextSm.IsCollapsed || nextSm.Count <= 0) {
				continue;
			}
			int targetRow = dir > 0 ? 0 : (nextSm.RowCount - 1);
			return nextSm.StartIndex + Math.Min(nextSm.Count - 1, (targetRow * lm.Columns) + col);
		}
		return cur;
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

	public void MouseWheelUp() => SetVerticalOffset(VerticalOffset - (ContentBarRowHeight * 1.5));

	public void MouseWheelDown() => SetVerticalOffset(VerticalOffset + (ContentBarRowHeight * 1.5));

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
			ScrollOwner?.InvalidateScrollInfo();
			InvalidateVisual();
		}
	}

	public Rect MakeVisible(Visual visual, Rect rectangle) => rectangle;

	#endregion

	private ThisPcPaletteBrushes EnsurePaletteBrushes() {
		ExplorerPalette p = ThemeManager.Instance.Palette;
		if (paletteBrushes is not null && p == cachedPalette) {
			return paletteBrushes;
		}
		cachedPalette = p;
		paletteBrushes = new ThisPcPaletteBrushes(p, ThemeManager.Instance.IsDark);
		return paletteBrushes;
	}

	private sealed class ThisPcPaletteBrushes {
		public SolidColorBrush Surface { get; }
		public SolidColorBrush TileSurface { get; }
		public SolidColorBrush RowHover { get; }
		public SolidColorBrush RowSelected { get; }
		public SolidColorBrush RowSelectedInactive { get; }
		public SolidColorBrush MarqueeFill { get; }
		public SolidColorBrush DropTargetFill { get; }
		public SolidColorBrush TextPrimary { get; }
		public SolidColorBrush TextSecondary { get; }
		public SolidColorBrush TextMuted { get; }
		public SolidColorBrush Accent { get; }
		public SolidColorBrush CapacityTrackFill { get; }
		public SolidColorBrush CapacityNormalFill { get; }
		public SolidColorBrush CapacityCriticalFill { get; }
		public SolidColorBrush NetworkOnlineBadge { get; }
		public SolidColorBrush WarningIcon { get; }
		public SolidColorBrush HighlightStrongBg { get; }
		public SolidColorBrush HighlightStrongText { get; }
		public SolidColorBrush HighlightSoftBg { get; }
		public SolidColorBrush HighlightSoftText { get; }

		public Pen RowSeparatorPen { get; }
		public Pen CardBorderPen { get; }
		public Pen CapacityTrackBorderPen { get; }
		public Pen SelectedOutlinePen { get; }
		public Pen FocusOutlinePen { get; }
		public Pen MarqueeBorderPen { get; }
		public Pen DropTargetPen { get; }

		public ThisPcPaletteBrushes(ExplorerPalette p, bool isDark) {
			Surface = CreateFrozen(p.Surface);
			TileSurface = CreateFrozen(p.HeaderBackground);
			RowHover = CreateFrozen(p.RowHover);
			RowSelected = CreateFrozen(p.RowSelected);
			RowSelectedInactive = CreateFrozen(p.RowSelectedInactive);
			MarqueeFill = CreateFrozen(p.SelectionMarqueeFill);
			DropTargetFill = CreateFrozen(Color.FromArgb((byte)(isDark ? 64 : 44), p.Accent.R, p.Accent.G, p.Accent.B));
			TextPrimary = CreateFrozen(p.TextPrimary);
			TextSecondary = CreateFrozen(p.TextSecondary);
			TextMuted = CreateFrozen(p.TextMuted);
			Accent = CreateFrozen(p.Accent);

			// 对齐图 5 高对比剩余容量底轨（深色模式下保持清晰灰白轨道，浅色模式保持浅锌灰轨道）
			CapacityTrackFill = CreateFrozen(isDark ? Color.FromRgb(38, 43, 52) : Color.FromRgb(228, 232, 238));
			CapacityNormalFill = CreateFrozen(isDark ? Color.FromRgb(59, 130, 246) : Color.FromRgb(37, 99, 235));
			CapacityCriticalFill = CreateFrozen(isDark ? Color.FromRgb(204, 48, 38) : Color.FromRgb(196, 43, 28));
			NetworkOnlineBadge = CreateFrozen(isDark ? Color.FromRgb(52, 211, 153) : Color.FromRgb(22, 163, 74));
			WarningIcon = CreateFrozen(isDark ? Color.FromRgb(251, 191, 36) : Color.FromRgb(217, 119, 6));
			HighlightStrongBg = CreateFrozen(isDark ? Color.FromRgb(234, 179, 8) : Color.FromRgb(253, 224, 71));
			HighlightStrongText = CreateFrozen(Color.FromRgb(17, 24, 39));
			HighlightSoftBg = CreateFrozen(isDark ? Color.FromRgb(90, 70, 20) : Color.FromRgb(254, 240, 138));
			HighlightSoftText = CreateFrozen(isDark ? Color.FromRgb(254, 240, 138) : Color.FromRgb(113, 63, 18));

			RowSeparatorPen = CreateFrozenPen(Color.FromArgb((byte)(isDark ? 36 : 28), 148, 163, 184), 1.0);
			CardBorderPen = CreateFrozenPen(p.GridBorder, 1.0);
			CapacityTrackBorderPen = CreateFrozenPen(isDark ? Color.FromRgb(64, 71, 84) : Color.FromRgb(192, 198, 208), 1.0);
			SelectedOutlinePen = CreateFrozenPen(Color.FromArgb((byte)(isDark ? 190 : 170), p.Accent.R, p.Accent.G, p.Accent.B), 1.0);
			FocusOutlinePen = CreateFrozenPen(Color.FromArgb(140, p.Accent.R, p.Accent.G, p.Accent.B), 1.0);
			MarqueeBorderPen = CreateFrozenPen(p.SelectionMarqueeStroke, 1.0);
			DropTargetPen = CreateFrozenPen(p.Accent, 1.5);
		}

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
