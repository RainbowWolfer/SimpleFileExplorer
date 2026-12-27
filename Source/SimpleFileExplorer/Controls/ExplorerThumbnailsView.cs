using RW.Icons;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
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
	public const int MinCardSize = 96;
	public const int MaxCardSize = 280;
	public const int DefaultCardSize = 144;

	private const double OuterPadding = 10.0;
	private const double CardGap = 8.0;
	private const double MarqueeStartThreshold = 4.0;

	public static readonly DependencyProperty EntriesProperty = DependencyProperty.Register(
		nameof(Entries),
		typeof(FileEntry[]),
		typeof(ExplorerThumbnailsView),
		new PropertyMetadata(Array.Empty<FileEntry>(), OnEntriesChanged)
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

	private static readonly Typeface CachedMonoTypeface = new(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

	private ScrollViewer? scrollOwner;
	private bool canVerticallyScroll;
	private bool canHorizontallyScroll;
	private double verticalOffset;
	private Size extent;
	private Size viewport;

	private int hoverIndex = -1;
	private int editingRowIndex = -1;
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
	private Point marqueeMouseDownScreen;
	private Point marqueeStartDoc;
	private Point marqueeCurrentScreen;
	private DispatcherTimer? autoScrollTimer;

	private readonly StringBuilder typeAheadBuffer = new();
	private long lastTypeAheadTick;
	private double pinchCardSizeAccumulator;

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

	public string? CurrentDirectoryPath {
		get => (string?)GetValue(CurrentDirectoryPathProperty);
		set => SetValue(CurrentDirectoryPathProperty, value);
	}

	public GitRepositorySnapshot GitSnapshot {
		get => (GitRepositorySnapshot)GetValue(GitSnapshotProperty);
		set => SetValue(GitSnapshotProperty, value);
	}

	public int EditingRowIndex {
		get => editingRowIndex;
		set {
			if (editingRowIndex != value) {
				editingRowIndex = value;
				InvalidateVisual();
			}
		}
	}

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
	}

	private void OnLoaded(object sender, RoutedEventArgs e) {
		ThemeManager.Instance.ThemeChanged += OnThemeChanged;
		ThumbnailCacheService.Instance.ThumbnailsUpdated += OnAsyncVisualsUpdated;
		FileIconService.Instance.NativeIconsLoaded += OnAsyncVisualsUpdated;
		ExplorerClipboardService.Instance.CutPathsChanged += OnSimpleRepaintNeeded;
		FileNameColorFilterService.Instance.StructureCacheUpdated += OnSimpleRepaintNeeded;
		AppSettingsService.Instance.SettingsChanged += OnSimpleRepaintNeeded;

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
		AppSettingsService.Instance.SettingsChanged -= OnSimpleRepaintNeeded;
		StopAutoScrollTimer();
	}

	private void OnThemeChanged() {
		paletteBrushes = null;
		InvalidateVisual();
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
			view.hoverIndex = -1;
			view.UpdateScrollMetrics();
			view.InvalidateVisual();
		}
	}

	private static void OnCardSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is ExplorerThumbnailsView view) {
			view.UpdateScrollMetrics();
			view.InvalidateVisual();
			view.ViewportOrLayoutChanged?.Invoke();
		}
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
		double cw = Math.Clamp(CardSize, MinCardSize, MaxCardSize);
		// 严格遵守正偶数字号阶梯（12 / 14）
		int labelFont = cw >= 192.0 ? 14 : 12;
		double previewH = Math.Round(cw * 0.72);
		double labelZoneH = labelFont == 14 ? 44.0 : 38.0;
		double ch = previewH + labelZoneH + 12.0;

		double innerAvail = Math.Max(cw, availableWidth - (OuterPadding * 2.0));
		int cols = Math.Max(1, (int)Math.Floor((innerAvail + CardGap) / (cw + CardGap)));

		return new GridMetrics(
			Columns: cols,
			CardWidth: cw,
			CardHeight: ch,
			PreviewHeight: previewH,
			LabelZoneHeight: labelZoneH,
			LabelFontSize: labelFont,
			RowStride: ch + CardGap,
			ColStride: cw + CardGap
		);
	}

	private (int FirstIndex, int LastIndex) GetVisibleItemRange(in GridMetrics gm, int totalCount, double viewHeight) {
		if (totalCount <= 0 || viewHeight <= 0.0) {
			return (0, -1);
		}
		int totalRows = (totalCount + gm.Columns - 1) / gm.Columns;
		int firstRow = Math.Max(0, (int)Math.Floor((verticalOffset - OuterPadding) / gm.RowStride));
		int lastRow = Math.Min(totalRows - 1, (int)Math.Floor(((verticalOffset + viewHeight) - OuterPadding) / gm.RowStride));
		int firstIdx = Math.Min(totalCount - 1, firstRow * gm.Columns);
		int lastIdx = Math.Min(totalCount - 1, ((lastRow + 1) * gm.Columns) - 1);
		return (firstIdx, lastIdx);
	}

	private Rect GetCardDocumentRect(in GridMetrics gm, int index) {
		int row = index / gm.Columns;
		int col = index % gm.Columns;
		double x = OuterPadding + (col * gm.ColStride);
		double y = OuterPadding + (row * gm.RowStride);
		return new Rect(x, y, gm.CardWidth, gm.CardHeight);
	}

	private Rect GetCardScreenRect(in GridMetrics gm, int index) {
		Rect doc = GetCardDocumentRect(in gm, index);
		return new Rect(doc.X, doc.Y - verticalOffset, doc.Width, doc.Height);
	}

	public bool TryGetNameCellTextBounds(int itemIndex, out Rect textBounds) {
		textBounds = default;
		FileEntry[] items = Entries;
		if (items is null || (uint)itemIndex >= (uint)items.Length || RenderSize.Width <= 0.0) {
			return false;
		}

		GridMetrics gm = ComputeGridMetrics(RenderSize.Width);
		Rect cardRect = GetCardScreenRect(in gm, itemIndex);
		double labelTop = cardRect.Y + 6.0 + gm.PreviewHeight + 4.0;
		textBounds = new Rect(cardRect.X + 4.0, labelTop, Math.Max(72.0, cardRect.Width - 8.0), Math.Max(26.0, gm.LabelZoneHeight));
		return true;
	}

	public (double Horizontal, double Vertical) GetScrollOffsets() => (0.0, verticalOffset);

	public void SetScrollOffsets(double horizontal, double vertical) {
		SetVerticalOffset(vertical);
	}

	public void ScrollRowIntoView(int itemIndex) {
		FileEntry[] items = Entries;
		if (items is null || (uint)itemIndex >= (uint)items.Length || viewport.Height <= 0.0) {
			return;
		}

		GridMetrics gm = ComputeGridMetrics(Math.Max(MinCardSize, viewport.Width));
		Rect docRect = GetCardDocumentRect(in gm, itemIndex);
		double topMargin = docRect.Top - OuterPadding;
		double bottomMargin = docRect.Bottom + OuterPadding;

		if (topMargin < verticalOffset) {
			SetVerticalOffset(Math.Max(0.0, topMargin));
		} else if (bottomMargin > verticalOffset + viewport.Height) {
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

	private void UpdateScrollMetricsCore(Size viewSize) {
		GridMetrics gm = ComputeGridMetrics(viewSize.Width);
		int count = ItemCount;
		int totalRows = count > 0 ? ((count + gm.Columns - 1) / gm.Columns) : 0;
		double totalH = totalRows > 0
			? ((OuterPadding * 2.0) + (totalRows * gm.CardHeight) + ((totalRows - 1) * CardGap))
			: viewSize.Height;

		Size nextViewport = new(Math.Max(0.0, viewSize.Width), Math.Max(0.0, viewSize.Height));
		Size nextExtent = new(nextViewport.Width, Math.Max(nextViewport.Height, totalH));

		bool changed = nextViewport != viewport || nextExtent != extent;
		viewport = nextViewport;
		extent = nextExtent;

		double maxV = Math.Max(0.0, extent.Height - viewport.Height);
		if (verticalOffset > maxV) {
			verticalOffset = maxV;
			changed = true;
		}

		if (changed) {
			scrollOwner?.InvalidateScrollInfo();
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
		(int firstIdx, int lastIdx) = GetVisibleItemRange(in gm, items.Length, size.Height);
		FileSelectionModel? sel = SelectionModel;
		bool controlFocused = IsKeyboardFocusWithin;
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		bool useColorFilter = settings.EnableColorFilters && settings.ApplyColorFilterToFileList;
		bool isDarkTheme = ThemeManager.Instance.IsDark;
		DateTime nowLocal = DateTime.Now;
		int targetDecodeEdgePx = (int)Math.Ceiling(Math.Max(gm.CardWidth, gm.PreviewHeight) * Math.Max(1.0, pixelsPerDip));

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

		// 1. 顶部缩略图凹槽区（同心圆角 r = 3px）
		Rect previewBoxRect = new(
			cardRect.X + 5.0,
			cardRect.Y + 5.0,
			Math.Max(24.0, cardRect.Width - 10.0),
			Math.Max(24.0, gm.PreviewHeight)
		);
		dc.DrawRoundedRectangle(brushes.PreviewWell, brushes.PreviewWellBorderPen, previewBoxRect, 3.0, 3.0);

		ThumbnailVisualSnapshot thumbSnap = ThumbnailCacheService.Instance.ResolveThumbnail(
			in entry,
			targetDecodeEdgePx,
			autoQueue: true
		);

		if (thumbSnap.Thumbnail is not null && thumbSnap.Thumbnail.PixelWidth > 0 && thumbSnap.Thumbnail.PixelHeight > 0) {
			double maxImgW = Math.Max(16.0, previewBoxRect.Width - 8.0);
			double maxImgH = Math.Max(16.0, previewBoxRect.Height - 8.0);
			double scale = Math.Min(maxImgW / thumbSnap.Thumbnail.PixelWidth, maxImgH / thumbSnap.Thumbnail.PixelHeight);
			// 小图标/小像素图避免过度放大发糊（最多放大至 2x）
			scale = Math.Min(scale, 2.0);
			double drawW = Math.Max(8.0, Math.Round(thumbSnap.Thumbnail.PixelWidth * scale));
			double drawH = Math.Max(8.0, Math.Round(thumbSnap.Thumbnail.PixelHeight * scale));
			Rect imgDest = new(
				previewBoxRect.X + ((previewBoxRect.Width - drawW) * 0.5),
				previewBoxRect.Y + ((previewBoxRect.Height - drawH) * 0.5),
				drawW,
				drawH
			);
			dc.DrawImage(thumbSnap.Thumbnail, imgDest);
			dc.DrawRectangle(null, brushes.ImageFramePen, imgDest);
		} else {
			FileIconVisual iconVis = FileIconService.Instance.ResolveVisual(in entry);
			int evenGlyphSize = ((int)Math.Round(Math.Clamp(gm.CardWidth * 0.30, 28.0, 56.0))) & ~1;
			Rect iconRect = new(
				previewBoxRect.X + ((previewBoxRect.Width - evenGlyphSize) * 0.5),
				previewBoxRect.Y + ((previewBoxRect.Height - evenGlyphSize) * 0.5),
				evenGlyphSize,
				evenGlyphSize
			);
			if (iconVis.NativeIcon is not null) {
				dc.DrawImage(iconVis.NativeIcon, iconRect);
			} else {
				IconLibrary.Draw(dc, iconVis.FallbackIcon, brushes.GetIconTintBrush(iconVis.TintKind), iconRect);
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
		if (thumbSnap.HasDimensions && previewBoxRect.Width >= 68.0) {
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
		if (index != editingRowIndex) {
			ResolvedColorFilterStyle colorStyle = useColorFilter
				? FileNameColorFilterService.Instance.ResolveEntryStyle(in entry, settings, isDarkTheme, nowLocal)
				: ResolvedColorFilterStyle.None;

			Brush nameBrush = colorStyle.ForegroundBrush
				?? (entry.IsOverlongPath ? brushes.DangerText : brushes.TextPrimary);
			Typeface nameTypeface = (colorStyle.IsBold || (!colorStyle.IsMatched && entry.IsOverlongPath))
				? cachedSemiBoldTypeface
				: cachedTypeface;

			double labelMaxW = Math.Max(32.0, cardRect.Width - 10.0);
			double labelTop = previewBoxRect.Bottom + 5.0;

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

			dc.DrawText(nameFt, new Point(cardRect.X + 5.0, labelTop));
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
		FileEntry[] items = Entries;
		if (items is null || items.Length == 0 || screenPos.X < 0 || screenPos.Y < 0 || screenPos.X > RenderSize.Width || screenPos.Y > RenderSize.Height) {
			return -1;
		}

		GridMetrics gm = ComputeGridMetrics(RenderSize.Width);
		double docX = screenPos.X - OuterPadding;
		double docY = (screenPos.Y + verticalOffset) - OuterPadding;
		if (docX < 0.0 || docY < 0.0) {
			return -1;
		}

		int col = (int)Math.Floor(docX / gm.ColStride);
		if (col < 0 || col >= gm.Columns) {
			return -1;
		}
		double inColX = docX - (col * gm.ColStride);
		if (inColX > gm.CardWidth) {
			return -1;
		}

		int row = (int)Math.Floor(docY / gm.RowStride);
		if (row < 0) {
			return -1;
		}
		double inRowY = docY - (row * gm.RowStride);
		if (inRowY > gm.CardHeight) {
			return -1;
		}

		int idx = (row * gm.Columns) + col;
		return (uint)idx < (uint)items.Length ? idx : -1;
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
		if (Math.Abs(scaleFactor - 1.0) > 0.004) {
			pinchCardSizeAccumulator = Math.Clamp(pinchCardSizeAccumulator * scaleFactor, MinCardSize, MaxCardSize);
			int targetSize = (int)Math.Round(pinchCardSizeAccumulator);
			int delta = targetSize - CardSize;
			if (Math.Abs(delta) >= 2) {
				CardZoomDeltaRequested?.Invoke(delta);
			}
		}

		double dy = e.DeltaManipulation.Translation.Y;
		if (Math.Abs(dy) > 0.01) {
			SetVerticalOffset(verticalOffset - dy);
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

		int hit = HitTestCardIndex(pos);
		if (hit != hoverIndex) {
			hoverIndex = hit;
			UpdateHoverTooltip(hit);
			InvalidateVisual();
		}
	}

	private void UpdateHoverTooltip(int idx) {
		FileEntry[] items = Entries;
		if (items is null || (uint)idx >= (uint)items.Length) {
			ToolTip = null;
			return;
		}

		ref readonly FileEntry entry = ref items[idx];
		if (entry.Kind == FileEntryKind.File && entry.SizeBytes >= 0) {
			ThumbnailVisualSnapshot snap = ThumbnailCacheService.Instance.ResolveThumbnail(in entry, 256, autoQueue: false);
			string dimLine = snap.HasDimensions ? $"\n分辨率: {snap.NaturalWidth} × {snap.NaturalHeight}" : string.Empty;
			ToolTip = $"{entry.Name}{dimLine}\n大小: {FileFormatHelper.FormatSize(entry.SizeBytes)}";
			return;
		}
		ToolTip = entry.Name;
	}

	protected override void OnMouseLeave(MouseEventArgs e) {
		base.OnMouseLeave(e);
		if (!isMarqueeDragging && hoverIndex != -1) {
			hoverIndex = -1;
			InvalidateVisual();
		}
	}

	protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) {
		base.OnMouseLeftButtonDown(e);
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

		int hitIdx = HitTestCardIndex(pos);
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

	protected override void OnMouseRightButtonUp(MouseButtonEventArgs e) {
		base.OnMouseRightButtonUp(e);
		_ = Focus();
		Point pos = e.GetPosition(this);
		int hitIdx = HitTestCardIndex(pos);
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

		bool shiftHeld = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
		ContextMenuRequested?.Invoke(new DetailsContextMenuRequest(
			IsBlankArea: isBlank,
			LocalPoint: pos,
			ScreenPixelPoint: SafePointToScreenPixels(pos),
			PreferNativeShellMenu: shiftHeld
		));
		e.Handled = true;
	}

	protected override void OnMouseUp(MouseButtonEventArgs e) {
		base.OnMouseUp(e);
		if (e.ChangedButton == MouseButton.Middle) {
			int hitIdx = HitTestCardIndex(e.GetPosition(this));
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
		marqueeStartDoc = new Point(screenPos.X, screenPos.Y + verticalOffset);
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
		} else {
			Array.Clear(marqueeHitMask, 0, count);
		}

		Point curDoc = new(currentScreenPos.X, currentScreenPos.Y + verticalOffset);
		Rect boxDoc = new(
			Math.Min(marqueeStartDoc.X, curDoc.X),
			Math.Min(marqueeStartDoc.Y, curDoc.Y),
			Math.Abs(curDoc.X - marqueeStartDoc.X),
			Math.Abs(curDoc.Y - marqueeStartDoc.Y)
		);

		GridMetrics gm = ComputeGridMetrics(RenderSize.Width);
		int firstRow = Math.Max(0, (int)Math.Floor((boxDoc.Top - OuterPadding) / gm.RowStride));
		int totalRows = (count + gm.Columns - 1) / gm.Columns;
		int lastRow = Math.Min(totalRows - 1, (int)Math.Floor((boxDoc.Bottom - OuterPadding) / gm.RowStride));

		int firstHit = -1;
		int lastHit = -1;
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

		int focusIdx = curDoc.Y >= marqueeStartDoc.Y ? lastHit : firstHit;
		sel.ApplyMarqueeMask(marqueeHitMask.AsSpan(0, count), marqueeInvertBaseline, marqueeBaseline, focusIdx);
	}

	private Rect GetCurrentMarqueeScreenRect() {
		double startScreenY = marqueeStartDoc.Y - verticalOffset;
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
			SetVerticalOffset(verticalOffset + dy);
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
		if (IsMouseCaptured) {
			ReleaseMouseCapture();
		}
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

		DataObject dataObj = new(DataFormats.FileDrop, filePaths.ToArray());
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
			sel.ClearSelection(keepFocus: true);
			e.Handled = true;
			return;
		}

		if (e.Key == Key.Back && mods == ModifierKeys.None) {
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
				PreferNativeShellMenu: false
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
				target = sel.FocusedIndex < 0 ? 0 : Math.Min(items.Length - 1, cur + 1);
				break;
			case Key.Left:
				target = sel.FocusedIndex < 0 ? 0 : Math.Max(0, cur - 1);
				break;
			case Key.Down:
				target = sel.FocusedIndex < 0 ? 0 : Math.Min(items.Length - 1, cur + gm.Columns);
				break;
			case Key.Up:
				target = sel.FocusedIndex < 0 ? 0 : Math.Max(0, cur - gm.Columns);
				break;
			case Key.Home:
				target = 0;
				break;
			case Key.End:
				target = items.Length - 1;
				break;
			case Key.PageDown:
				target = Math.Min(items.Length - 1, cur + pageStep);
				break;
			case Key.PageUp:
				target = Math.Max(0, cur - pageStep);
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

	protected override void OnTextInput(TextCompositionEventArgs e) {
		base.OnTextInput(e);
		if (string.IsNullOrEmpty(e.Text) || (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0) {
			return;
		}
		if (char.IsControl(e.Text[0])) {
			return;
		}

		FileEntry[] items = Entries;
		FileSelectionModel? sel = SelectionModel;
		if (items is null || items.Length == 0 || sel is null) {
			return;
		}

		long nowTick = Environment.TickCount64;
		if (nowTick - lastTypeAheadTick > 650) {
			_ = typeAheadBuffer.Clear();
		}
		lastTypeAheadTick = nowTick;
		_ = typeAheadBuffer.Append(e.Text);
		string prefix = typeAheadBuffer.ToString();

		int startSearch = prefix.Length == 1 && sel.FocusedIndex >= 0
			? (sel.FocusedIndex + 1) % items.Length
			: Math.Max(0, sel.FocusedIndex);

		for (int offset = 0; offset < items.Length; offset++) {
			int idx = (startSearch + offset) % items.Length;
			if (items[idx].Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
				sel.SelectSingle(idx);
				ScrollRowIntoView(idx);
				e.Handled = true;
				return;
			}
		}
	}

	#endregion

	#region IScrollInfo

	public bool CanVerticallyScroll {
		get => canVerticallyScroll;
		set => canVerticallyScroll = value;
	}

	public bool CanHorizontallyScroll {
		get => canHorizontallyScroll;
		set => canHorizontallyScroll = value;
	}

	public double ExtentWidth => extent.Width;

	public double ExtentHeight => extent.Height;

	public double ViewportWidth => viewport.Width;

	public double ViewportHeight => viewport.Height;

	public double HorizontalOffset => 0.0;

	public double VerticalOffset => verticalOffset;

	public ScrollViewer? ScrollOwner {
		get => scrollOwner;
		set => scrollOwner = value;
	}

	private double RowScrollStep => ComputeGridMetrics(Math.Max(MinCardSize, viewport.Width)).RowStride * 0.5;

	public void LineUp() => SetVerticalOffset(verticalOffset - 36.0);

	public void LineDown() => SetVerticalOffset(verticalOffset + 36.0);

	public void LineLeft() {
	}

	public void LineRight() {
	}

	public void PageUp() => SetVerticalOffset(verticalOffset - Math.Max(96.0, viewport.Height - 48.0));

	public void PageDown() => SetVerticalOffset(verticalOffset + Math.Max(96.0, viewport.Height - 48.0));

	public void PageLeft() {
	}

	public void PageRight() {
	}

	public void MouseWheelUp() => SetVerticalOffset(verticalOffset - Math.Max(72.0, RowScrollStep));

	public void MouseWheelDown() => SetVerticalOffset(verticalOffset + Math.Max(72.0, RowScrollStep));

	public void MouseWheelLeft() {
	}

	public void MouseWheelRight() {
	}

	public void SetHorizontalOffset(double offset) {
	}

	public void SetVerticalOffset(double offset) {
		double max = Math.Max(0.0, extent.Height - viewport.Height);
		double clamped = Math.Clamp(double.IsNaN(offset) ? 0.0 : offset, 0.0, max);
		if (Math.Abs(clamped - verticalOffset) > 0.01) {
			verticalOffset = clamped;
			scrollOwner?.InvalidateScrollInfo();
			InvalidateVisual();
			ViewportOrLayoutChanged?.Invoke();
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

		public Brush GetIconTintBrush(FileIconTintKind kind) {
			return kind switch {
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
