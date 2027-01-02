using RW.Icons;
using SimpleFileExplorer.Strings;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SimpleFileExplorer.Controls;

public readonly record struct TreeContextMenuRequest(
	FolderTreeNode Node,
	Point LocalPoint,
	Point ScreenPixelPoint,
	bool PreferNativeShellMenu
);

public readonly record struct QuickAccessPinDropRequest(
	IReadOnlyList<string> DirectoryPaths,
	int InsertIndex
);

/// <summary>
/// 扁平虚拟化自绘目录树控件：
/// 1. 实现像素级 <see cref="IScrollInfo"/>，支持平滑滚轮与 Surface 触控惯性滑动；
/// 2. 仅绘制视口可见节点（零嵌套 TreeViewItem 容器开销），内置层级引导细线、悬停/选中胶囊底色与偶数像素对齐图标；
/// 3. 单击箭头切换展开/折叠，单击节点主体触发目录跳转，支持上下左右/回车键盘操作。
/// </summary>
public sealed class ExplorerTreeView : FrameworkElement, IScrollInfo {
	private const double BaseLeftPadding = 6.0;
	private const double RecentGutterExtraPadding = 6.0;
	private const double ChevronSlotWidth = 18.0;
	private const double IconSize = 16.0;
	private const double BodyDoubleClickMaxHorizontalDriftDip = 16.0;

	[DllImport("user32.dll")]
	private static extern uint GetDoubleClickTime();

	private static long GetEffectiveDoubleClickIntervalMs() {
		try {
			uint sysMs = GetDoubleClickTime();
			return Math.Clamp((long)sysMs, 350L, 1000L);
		} catch {
			return 500L;
		}
	}

	private static double EffectiveBaseLeftPadding =>
		BaseLeftPadding + (AppSettingsService.Instance.Model.ShowTreeRecentLocations ? RecentGutterExtraPadding : 0.0);

	public static double CurrentRowHeight => AppSettingsService.Instance.Model.UiSpacing.EffectiveTreeRowHeight;

	private static double CurrentIndentStep => AppSettingsService.Instance.Model.UiSpacing.TreeIndentStep;

	private static double CurrentRowHorizontalInset => AppSettingsService.Instance.Model.UiSpacing.TreeRowHorizontalInset;

	public static readonly DependencyProperty ControllerProperty = DependencyProperty.Register(
		nameof(Controller),
		typeof(FolderTreeController),
		typeof(ExplorerTreeView),
		new PropertyMetadata(null, OnControllerChanged)
	);
	private Size extent;
	private Size viewport;

	private int hoverIndex = -1;
	private int dropTargetIndex = -1;
	private FolderTreeNode? pendingQuickAccessDragNode;
	private Point quickAccessMouseDownPoint;
	private bool isReorderingQuickAccess;
	private double quickAccessInsertLineY = -1.0;
	private int quickAccessInsertSlot = -1;
	private FolderTreeNode? pendingTreeNodeClickOrDrag;
	private Point treeNodeMouseDownPoint;
	private bool isTreeDragOutCandidate;
	private FolderTreeNode? lastBodyClickNode;
	private Point lastBodyClickPoint;
	private long lastBodyClickTickMs;
	private long lastChevronClickTickMs;
	private bool isExternalQuickAccessPinDrop;
	private int externalQuickAccessInsertSlot = -1;
	private double externalQuickAccessInsertLineY = -1.0;
	private bool highlightQuickAccessRootForPin;
	private DispatcherTimer? dragHoverExpandTimer;
	private FolderTreeNode? pendingDragExpandNode;
	private DispatcherTimer? dragEdgeScrollTimer;
	private double dragEdgeScrollDirection;
	private ExplorerPalette cachedPalette;
	private TreePaletteBrushes? paletteBrushes;
	private Color cachedTrackLineColor;
	private Pen? cachedTrackLinePen;
	private Typeface cachedTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
	private Typeface cachedSemiBoldTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

	public FolderTreeController? Controller {
		get => (FolderTreeController?)GetValue(ControllerProperty);
		set => SetValue(ControllerProperty, value);
	}

	public int VisibleNodeCount => Controller?.VisibleNodes.Count ?? 0;

	public string? SelectedNodePath => Controller?.SelectedNode?.Location.AddressText;

	public event Action<ExplorerLocation>? NavigateRequested;

	public event Action<ExplorerLocation, bool>? OpenInNewTabRequested;

	public event Action<FileDropRequest>? FilesDropped;

	public event Action<QuickAccessPinDropRequest>? QuickAccessPinDropped;

	public event Action<TreeContextMenuRequest>? NodeContextMenuRequested;

	private readonly TypeAheadFindController typeAhead = new();
	private readonly VirtualItemToolTipController toolTipController;
	private readonly TouchTapHoldRecognizer touchRecognizer;
	private IReadOnlyList<FolderTreeNode>? lastVisibleNodesRef;

	public event Action<string, bool>? TypeAheadStateChanged;

	public ExplorerTreeView() {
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
		toolTipController = new VirtualItemToolTipController(this, () => isReorderingQuickAccess || isTreeDragOutCandidate);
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

	private void OnLoaded(object sender, RoutedEventArgs e) {
		ThemeManager.Instance.ThemeChanged += OnThemeChanged;
		AppSettingsService.Instance.SettingsChanged += OnSettingsChanged;
		FileNameColorFilterService.Instance.StructureCacheUpdated += OnSettingsChanged;
		FileIconService.Instance.NativeIconsLoaded += OnNativeIconsLoaded;
		RecentVisitedLocationsService.Instance.Changed += OnRecentLocationsChanged;
		FontFamily family = TextBlock.GetFontFamily(this);
		cachedTypeface = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
		cachedSemiBoldTypeface = new Typeface(family, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
		InvalidateVisual();
	}

	private void OnUnloaded(object sender, RoutedEventArgs e) {
		ThemeManager.Instance.ThemeChanged -= OnThemeChanged;
		AppSettingsService.Instance.SettingsChanged -= OnSettingsChanged;
		FileNameColorFilterService.Instance.StructureCacheUpdated -= OnSettingsChanged;
		FileIconService.Instance.NativeIconsLoaded -= OnNativeIconsLoaded;
		RecentVisitedLocationsService.Instance.Changed -= OnRecentLocationsChanged;
		StopDragHoverExpandTimer();
		StopDragEdgeAutoScroll();
		ClearPendingTreeNodeInteraction();
		typeAhead.Clear();
		typeAhead.Dispose();
	}

	private void OnNativeIconsLoaded(IReadOnlyList<string> loadedPaths) {
		if (!IsVisible) {
			return;
		}
		if (!Dispatcher.CheckAccess()) {
			_ = Dispatcher.BeginInvoke(DispatcherPriority.Render, InvalidateVisual);
			return;
		}
		InvalidateVisual();
	}

	private void OnRecentLocationsChanged() {
		if (!IsVisible) {
			return;
		}
		if (!Dispatcher.CheckAccess()) {
			_ = Dispatcher.BeginInvoke(DispatcherPriority.Render, InvalidateVisual);
			return;
		}
		InvalidateVisual();
	}

	private void OnSettingsChanged() {
		if (!Dispatcher.CheckAccess()) {
			_ = Dispatcher.BeginInvoke(DispatcherPriority.Render, () => {
				UpdateScrollMetrics();
				InvalidateVisual();
			});
			return;
		}
		UpdateScrollMetrics();
		InvalidateVisual();
	}

	private void OnThemeChanged() {
		paletteBrushes = null;
		InvalidateVisual();
	}

	private static void OnControllerChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is not ExplorerTreeView view) {
			return;
		}
		if (e.OldValue is FolderTreeController oldCtrl) {
			oldCtrl.TreeInvalidated -= view.OnTreeInvalidated;
			oldCtrl.ScrollNodeIntoViewRequested -= view.OnScrollNodeIntoViewRequested;
			if (view.viewport.Height > 0.0) {
				oldCtrl.VerticalScrollOffset = view.VerticalOffset;
				oldCtrl.HorizontalScrollOffset = view.HorizontalOffset;
			}
		}

		view.CancelQuickAccessReorder();
		view.ClearTreeDropTarget();
		view.ClearPendingTreeNodeInteraction();
		view.ResetBodyDoubleClickTracking();
		view.hoverIndex = -1;
		view.toolTipController.Hide();
		view.typeAhead.Clear();

		FolderTreeController? newCtrl = e.NewValue as FolderTreeController;
		if (newCtrl is not null) {
			newCtrl.TreeInvalidated += view.OnTreeInvalidated;
			newCtrl.ScrollNodeIntoViewRequested += view.OnScrollNodeIntoViewRequested;
		}
		view.lastVisibleNodesRef = newCtrl?.VisibleNodes;
		view.ApplyControllerScrollState(newCtrl);
		view.InvalidateVisual();
	}

	private void ApplyControllerScrollState(FolderTreeController? ctrl) {
		double totalHeight = Math.Max(0.0, VisibleNodeCount * CurrentRowHeight);
		extent = new Size(Math.Max(0.0, viewport.Width), totalHeight);

		if (ctrl is null) {
			VerticalOffset = 0.0;
			HorizontalOffset = 0.0;
			ScrollOwner?.InvalidateScrollInfo();
			return;
		}

		double targetV = double.IsNaN(ctrl.VerticalScrollOffset) ? 0.0 : Math.Max(0.0, ctrl.VerticalScrollOffset);
		double targetH = double.IsNaN(ctrl.HorizontalScrollOffset) ? 0.0 : Math.Max(0.0, ctrl.HorizontalScrollOffset);

		if (viewport.Height > 0.0) {
			double maxV = Math.Max(0.0, extent.Height - viewport.Height);
			double maxH = Math.Max(0.0, extent.Width - viewport.Width);
			VerticalOffset = Math.Clamp(targetV, 0.0, maxV);
			HorizontalOffset = Math.Clamp(targetH, 0.0, maxH);
			ctrl.VerticalScrollOffset = VerticalOffset;
			ctrl.HorizontalScrollOffset = HorizontalOffset;
		} else {
			VerticalOffset = targetV;
			HorizontalOffset = targetH;
		}

		ScrollOwner?.InvalidateScrollInfo();

		if (viewport.Height > 0.0 && ctrl.PendingScrollIntoViewNode is FolderTreeNode pending) {
			ctrl.PendingScrollIntoViewNode = null;
			OnScrollNodeIntoViewRequested(pending);
		}
	}

	private void OnTreeInvalidated() {
		IReadOnlyList<FolderTreeNode>? currentNodes = Controller?.VisibleNodes;
		if (!ReferenceEquals(currentNodes, lastVisibleNodesRef)) {
			lastVisibleNodesRef = currentNodes;
			typeAhead.Clear();
		}
		UpdateScrollMetrics();
		InvalidateVisual();
	}

	private void OnScrollNodeIntoViewRequested(FolderTreeNode node) {
		FolderTreeController? ctrl = Controller;
		if (ctrl is null) {
			return;
		}

		if (viewport.Height <= 0.0) {
			ctrl.PendingScrollIntoViewNode = node;
			return;
		}

		ctrl.PendingScrollIntoViewNode = null;

		IReadOnlyList<FolderTreeNode> nodes = ctrl.VisibleNodes;
		int idx = -1;
		for (int i = 0; i < nodes.Count; i++) {
			if (ReferenceEquals(nodes[i], node)) {
				idx = i;
				break;
			}
		}

		if (idx < 0) {
			return;
		}

		double rowH = CurrentRowHeight;
		double rowTop = idx * rowH;
		double rowBottom = rowTop + rowH;
		if (rowTop < VerticalOffset || rowBottom > VerticalOffset + viewport.Height) {
			if (viewport.Height > rowH * 2.0) {
				double centeredTarget = rowTop - Math.Max(0.0, (viewport.Height - rowH) * 0.38);
				SetVerticalOffset(centeredTarget);
			} else if (rowTop < VerticalOffset) {
				SetVerticalOffset(rowTop);
			} else if (viewport.Height > 0) {
				SetVerticalOffset(rowBottom - viewport.Height);
			}
		}
	}

	protected override Size MeasureOverride(Size availableSize) {
		double rowH = CurrentRowHeight;
		double w = double.IsInfinity(availableSize.Width) ? 240.0 : availableSize.Width;
		double h = double.IsInfinity(availableSize.Height) ? (VisibleNodeCount * rowH) : availableSize.Height;
		UpdateViewportAndExtent(new Size(w, h));
		return new Size(w, h);
	}

	protected override Size ArrangeOverride(Size finalSize) {
		UpdateViewportAndExtent(finalSize);
		return finalSize;
	}

	private void UpdateScrollMetrics() => UpdateViewportAndExtent(RenderSize);

	private void UpdateViewportAndExtent(Size newViewport) {
		double totalHeight = Math.Max(0.0, VisibleNodeCount * CurrentRowHeight);
		Size newExtent = new(Math.Max(0.0, newViewport.Width), totalHeight);

		bool changed = newViewport != viewport || newExtent != extent;
		viewport = newViewport;
		extent = newExtent;

		FolderTreeController? ctrl = Controller;
		if (viewport.Height > 0.0) {
			double maxOffset = Math.Max(0.0, extent.Height - viewport.Height);
			if (VerticalOffset > maxOffset) {
				VerticalOffset = maxOffset;
				changed = true;
			}
			ctrl?.VerticalScrollOffset = VerticalOffset;
		}

		if (changed) {
			ScrollOwner?.InvalidateScrollInfo();
		}

		if (viewport.Height > 0.0 && ctrl?.PendingScrollIntoViewNode is FolderTreeNode pending) {
			ctrl.PendingScrollIntoViewNode = null;
			OnScrollNodeIntoViewRequested(pending);
		}
	}

	protected override void OnRender(DrawingContext dc) {
		TreePaletteBrushes brushes = EnsurePaletteBrushes();
		Rect fullRect = new(RenderSize);
		if (fullRect.Width <= 0 || fullRect.Height <= 0) {
			return;
		}

		dc.DrawRectangle(brushes.SidebarBackground, null, fullRect);

		FolderTreeController? ctrl = Controller;
		if (ctrl is null) {
			return;
		}

		IReadOnlyList<FolderTreeNode> nodes = ctrl.VisibleNodes;
		if (nodes.Count == 0) {
			return;
		}

		double rowH = CurrentRowHeight;
		double indentStep = CurrentIndentStep;
		double pillInset = CurrentRowHorizontalInset;
		double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
		int firstIndex = Math.Max(0, (int)Math.Floor(VerticalOffset / rowH));
		int lastIndex = Math.Min(nodes.Count - 1, (int)Math.Ceiling((VerticalOffset + fullRect.Height) / rowH));

		// 1. 先绘制可见行的悬停 / 选中 / 拖拽胶囊底色，避免遮断上层连续路径追踪线
		for (int i = firstIndex; i <= lastIndex; i++) {
			FolderTreeNode node = nodes[i];
			double y = (i * rowH) - VerticalOffset;
			double pillLeft = Math.Max(0.0, pillInset);
			double pillWidth = Math.Max(1.0, fullRect.Width - (pillLeft * 2.0));
			Rect rowPillRect = new(pillLeft, y + 0.5, pillWidth, Math.Max(1.0, rowH - 1.0));

			bool isSelected = ReferenceEquals(node, ctrl.SelectedNode);
			bool isHovered = i == hoverIndex;
			bool isDropTarget = i == dropTargetIndex;

			if (isDropTarget) {
				dc.DrawRoundedRectangle(brushes.DropTargetFill, brushes.DropTargetPen, rowPillRect, 4.0, 4.0);
			} else if (isSelected) {
				dc.DrawRoundedRectangle(IsKeyboardFocusWithin ? brushes.RowSelected : brushes.RowSelectedInactive, null, rowPillRect, 4.0, 4.0);
			} else if (isHovered) {
				dc.DrawRoundedRectangle(brushes.RowHover, null, rowPillRect, 4.0, 4.0);
			}

			// 绘制常规非激活层级细线（严格在父节点的最后一个子节点中心收尾，不向下悬空溢出）
			if (node.Depth >= 1) {
				FolderTreeNode childInBranch = node;
				FolderTreeNode? walk = node.Parent;
				while (walk is not null && walk.Depth >= 0) {
					bool isDirectParent = ReferenceEquals(walk, node.Parent);
					bool hasMoreSiblingsBelow = walk.Children.Count > 0 && !ReferenceEquals(walk.Children[^1], childInBranch);
					double guideX = GetChevronCenterX(walk.Depth, indentStep);

					if (isDirectParent) {
						double endY = hasMoreSiblingsBelow ? (y + rowH) : (y + (rowH * 0.5));
						dc.DrawLine(brushes.GuideLinePen, new Point(guideX, y), new Point(guideX, endY));
						if (!node.CanExpand) {
							double armEnd = Math.Max(guideX + 2.0, EffectiveBaseLeftPadding + (node.Depth * indentStep) + ChevronSlotWidth - 4.0);
							double midY = Math.Floor(y + (rowH * 0.5)) + 0.5;
							dc.DrawLine(brushes.GuideLinePen, new Point(guideX, midY), new Point(armEnd, midY));
						}
					} else if (hasMoreSiblingsBelow) {
						dc.DrawLine(brushes.GuideLinePen, new Point(guideX, y), new Point(guideX, y + rowH));
					}

					childInBranch = walk;
					walk = walk.Parent;
				}
			}
		}

		// 2. 绘制当前激活路径 L 型阶梯追踪线（默认跟随主题强调色，支持自定义颜色）
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		if (settings.ShowTreeActivePathLine && ctrl.SelectedNode is not null) {
			Color lineColor = ColorHexHelper.TryParseHexColor(settings.TreeActivePathLineColorHex, out Color parsedLine)
				? parsedLine
				: ThemeManager.Instance.Palette.Accent;
			SolidColorBrush trackDotBrush = FileNameColorFilterService.Instance.GetFrozenBrush(lineColor);
			if (cachedTrackLinePen is null || cachedTrackLineColor != lineColor) {
				cachedTrackLineColor = lineColor;
				cachedTrackLinePen = new Pen(trackDotBrush, 1.5);
				cachedTrackLinePen.Freeze();
			}
			DrawActiveBranchTrackingLine(dc, nodes, ctrl.SelectedNode, cachedTrackLinePen, trackDotBrush, fullRect.Height);
		}

		// 2B. 绘制最近访问位置指示器（方案 A：左侧边沿热度圆点 / 方案 B：经典圆点 + 柔和横引线）
		if (settings.ShowTreeRecentLocations && RecentVisitedLocationsService.Instance.Count > 0) {
			DrawRecentVisitedIndicators(dc, nodes, firstIndex, lastIndex, rowH, indentStep, settings);
		}

		// 3. 绘制可见行的箭头、语义图标与节点标题文本（可选应用颜色过滤器）
		bool isDark = ThemeManager.Instance.IsDark;
		bool applyTreeColorFilter = settings.EnableColorFilters && settings.ApplyColorFilterToFolderTree;
		DateTime nowLocal = DateTime.Now;
		double baseLeft = EffectiveBaseLeftPadding;

		for (int i = firstIndex; i <= lastIndex; i++) {
			FolderTreeNode node = nodes[i];
			double y = (i * rowH) - VerticalOffset;
			bool isSelected = ReferenceEquals(node, ctrl.SelectedNode);

			double x = Math.Max(1.0, baseLeft + (node.Depth * indentStep));

			// 展开/折叠箭头（12px 偶数网格）
			if (node.CanExpand) {
				IconNameEnum chevron = node.IsExpanded ? IconNameEnum.ChevronDown_Regular : IconNameEnum.ChevronRight_Regular;
				Rect chevronRect = new(x + 3.0, y + ((rowH - 12.0) * 0.5), 12.0, 12.0);
				IconLibrary.Draw(dc, chevron, brushes.TextMuted, chevronRect);
			}
			x += ChevronSlotWidth;

			// 节点语义图标（16px 偶数网格：系统原生/自定义规则优先，RW.Icons 兜底）
			IconNameEnum nodeIcon = node.Icon;
			if (node.Kind == FolderTreeNodeKind.Directory && node.IsExpanded && nodeIcon == IconNameEnum.Folder_Regular) {
				nodeIcon = IconNameEnum.FolderOpen_Regular;
			}
			Brush iconBrush = node.TintKind switch {
				FileIconTintKind.Folder => brushes.FolderIcon,
				FileIconTintKind.Drive => brushes.DriveIcon,
				FileIconTintKind.Warning => brushes.WarningIcon,
				_ => brushes.TextSecondary,
			};
			Rect iconRect = new(x, y + ((rowH - IconSize) * 0.5), IconSize, IconSize);
			if (node.Location.Kind == LocationKind.LocalPath
				&& !string.IsNullOrEmpty(node.Location.Path)
				&& node.Kind is FolderTreeNodeKind.Directory or FolderTreeNodeKind.QuickAccessPin or FolderTreeNodeKind.SystemSpecialFolder) {
				FileIconVisual dirVis = FileIconService.Instance.ResolveDirectoryVisual(
					fullPath: node.Location.Path,
					displayName: node.Title,
					attributes: node.Attributes,
					fallbackIcon: nodeIcon,
					fallbackTint: node.TintKind,
					autoQueueNativeIcon: true,
					forceNativeShellProbe: node.Kind is FolderTreeNodeKind.QuickAccessPin or FolderTreeNodeKind.SystemSpecialFolder
				);
				if (dirVis.NativeIcon is not null) {
					dc.DrawImage(dirVis.NativeIcon, iconRect);
				} else {
					IconLibrary.Draw(dc, dirVis.FallbackIcon, dirVis.CustomFallbackBrush ?? iconBrush, iconRect);
				}
			} else if (node.Kind == FolderTreeNodeKind.Drive
				&& node.Location.Kind == LocationKind.LocalPath
				&& !string.IsNullOrEmpty(node.Location.Path)) {
				FileIconVisual driveVis = FileIconService.Instance.ResolveLocationVisual(node.Location, autoQueueNativeIcon: true);
				if (driveVis.NativeIcon is not null) {
					dc.DrawImage(driveVis.NativeIcon, iconRect);
				} else {
					IconLibrary.Draw(dc, driveVis.FallbackIcon, driveVis.CustomFallbackBrush ?? iconBrush, iconRect);
				}
			} else {
				IconLibrary.Draw(dc, nodeIcon, iconBrush, iconRect);
			}
			x += IconSize + 6.0;

			// 节点标题文本（14px 偶数字号）
			double availTextWidth = fullRect.Width - x - 6.0;
			if (availTextWidth > 8.0) {
				bool isSectionRoot = node.Kind is FolderTreeNodeKind.QuickAccessRoot or FolderTreeNodeKind.ThisPcRoot or FolderTreeNodeKind.RecycleBinRoot;
				ResolvedColorFilterStyle filterStyle = ResolvedColorFilterStyle.None;

				if (applyTreeColorFilter
					&& !node.IsLoading
					&& node.Kind is FolderTreeNodeKind.Directory or FolderTreeNodeKind.QuickAccessPin or FolderTreeNodeKind.SystemSpecialFolder
					&& node.Location.Kind == LocationKind.LocalPath
					&& !string.IsNullOrEmpty(node.Location.Path)) {
					FileEntry syntheticDirEntry = new(
						Name: node.Title,
						FullPath: node.Location.Path,
						Extension: string.Empty,
						Kind: FileEntryKind.Directory,
						Attributes: node.Attributes,
						SizeBytes: -1,
						ModifiedTime: node.ModifiedTime,
						CreatedTime: node.CreatedTime
					);
					FolderStructureState? treeKnown = (node.ChildrenLoaded && node.Children.Count > 0)
						? FolderStructureState.HasSubfolders
						: null;
					filterStyle = FileNameColorFilterService.Instance.ResolveEntryStyle(
						in syntheticDirEntry,
						settings,
						isDark,
						nowLocal,
						treeKnown
					);
				}

				Typeface tf = (isSectionRoot || isSelected || filterStyle.IsBold) ? cachedSemiBoldTypeface : cachedTypeface;
				Brush textBrush = filterStyle.ForegroundBrush
					?? (isSelected
						? brushes.TextPrimary
						: (node.IsLoading ? brushes.TextMuted : (isSectionRoot ? brushes.TextSecondary : brushes.TextPrimary)));

				string displayTitle = node.IsLoading ? $"{node.Title} ..." : node.Title;
				FormattedText ft = new(
					displayTitle,
					CultureInfo.CurrentUICulture,
					FlowDirection.LeftToRight,
					tf,
					14.0,
					textBrush,
					pixelsPerDip
				) {
					MaxTextWidth = availTextWidth,
					MaxTextHeight = Math.Max(14.0, rowH),
					MaxLineCount = 1,
					Trimming = TextTrimming.CharacterEllipsis,
				};

				double textY = y + ((rowH - ft.Height) * 0.5);
				if (filterStyle.BackgroundBrush is SolidColorBrush bgBrush) {
					double pillW = Math.Min(availTextWidth, ft.WidthIncludingTrailingWhitespace + 10.0);
					Rect pillRect = new(x - 5.0, textY - 1.0, Math.Max(8.0, pillW), ft.Height + 2.0);
					dc.DrawRoundedRectangle(bgBrush, null, pillRect, 3.5, 3.5);
				}

				Point labelOrigin = new(x, textY);
				if (typeAhead.IsActive
					&& typeAhead.HasMatch
					&& ReferenceEquals(node, ctrl.SelectedNode)
					&& typeAhead.MatchedSpan.Start >= 0
					&& typeAhead.MatchedSpan.Start < node.Title.Length) {
					TextHighlightRenderer.DrawFormattedTextWithHighlight(
						dc,
						ft,
						labelOrigin,
						node.Title.Length,
						typeAhead.MatchedSpan,
						brushes.HighlightStrongBg,
						brushes.HighlightStrongText
					);
				} else {
					dc.DrawText(ft, labelOrigin);
				}
			}
		}

		bool showExternalPinCue = isExternalQuickAccessPinDrop && (highlightQuickAccessRootForPin || externalQuickAccessInsertLineY >= 0.0);
		if (showExternalPinCue) {
			for (int i = firstIndex; i <= lastIndex; i++) {
				if (nodes[i].Kind != FolderTreeNodeKind.QuickAccessRoot) {
					continue;
				}
				double qaY = (i * rowH) - VerticalOffset;
				if (highlightQuickAccessRootForPin) {
					Rect qaRect = new(CurrentRowHorizontalInset, qaY + 1.0, Math.Max(0.0, fullRect.Width - (CurrentRowHorizontalInset * 2.0)), Math.Max(0.0, rowH - 2.0));
					dc.DrawRoundedRectangle(brushes.DropTargetFill, brushes.DropTargetPen, qaRect, 4.0, 4.0);
				}

				string cueLabel = highlightQuickAccessRootForPin ? AppStrings.Tree_PinToQuickAccess : AppStrings.Tree_PinHere;
				FormattedText cueFt = new(
					cueLabel,
					CultureInfo.CurrentUICulture,
					FlowDirection.LeftToRight,
					cachedSemiBoldTypeface,
					12.0,
					brushes.DriveIcon,
					pixelsPerDip
				) {
					MaxLineCount = 1,
				};
				double cueX = Math.Max(EffectiveBaseLeftPadding + 96.0, fullRect.Width - cueFt.Width - 12.0);
				double cueY = qaY + ((rowH - cueFt.Height) * 0.5);
				dc.DrawText(cueFt, new Point(cueX, cueY));
				break;
			}
		}

		double activeInsertLineY = isReorderingQuickAccess
			? quickAccessInsertLineY
			: (isExternalQuickAccessPinDrop ? externalQuickAccessInsertLineY : -1.0);
		if (activeInsertLineY >= 0.0 && activeInsertLineY <= fullRect.Height) {
			double lineLeft = Math.Max(2.0, EffectiveBaseLeftPadding + indentStep);
			double lineRight = Math.Max(lineLeft + 24.0, fullRect.Width - 8.0);
			dc.DrawLine(brushes.DropTargetPen, new Point(lineLeft, activeInsertLineY), new Point(lineRight, activeInsertLineY));
			dc.DrawEllipse(brushes.DriveIcon, null, new Point(lineLeft, activeInsertLineY), 2.5, 2.5);
		}
	}

	private static double GetChevronCenterX(int depth, double indentStep) => Math.Floor(Math.Max(1.0, EffectiveBaseLeftPadding + (depth * indentStep)) + (ChevronSlotWidth * 0.5)) + 0.5;

	private void DrawRecentVisitedIndicators(
		DrawingContext dc,
		IReadOnlyList<FolderTreeNode> visibleNodes,
		int firstIndex,
		int lastIndex,
		double rowH,
		double indentStep,
		AppSettingsModel settings
	) {
		Color baseColor = ColorHexHelper.TryParseHexColor(settings.TreeRecentIndicatorColorHex, out Color parsed)
			? parsed
			: Color.FromRgb(192, 132, 252);
		bool drawLeader = settings.TreeRecentIndicatorStyle == TreeRecentIndicatorStyle.DotsWithLeaderLine;
		double baseLeft = EffectiveBaseLeftPadding;
		double dotX = 6.0;

		for (int i = firstIndex; i <= lastIndex; i++) {
			FolderTreeNode node = visibleNodes[i];
			if (node.Location.Kind != LocationKind.LocalPath
				|| string.IsNullOrEmpty(node.Location.Path)
				|| node.Kind is not (FolderTreeNodeKind.Directory or FolderTreeNodeKind.Drive or FolderTreeNodeKind.SystemSpecialFolder)
				|| FolderTreeController.IsInQuickAccessSubtree(node)) {
				continue;
			}

			if (!RecentVisitedLocationsService.Instance.TryGetRecency(node.Location.Path, out int rank, out int _, out _)) {
				continue;
			}

			double radius;
			byte dotAlpha;
			if (rank == 0) {
				radius = 3.0;
				dotAlpha = 255;
			} else if (rank <= 2) {
				radius = 2.4;
				dotAlpha = 215;
			} else if (rank <= 6) {
				radius = 2.0;
				dotAlpha = 165;
			} else {
				radius = 1.6;
				dotAlpha = 115;
			}

			double centerY = Math.Floor((i * rowH) - VerticalOffset + (rowH * 0.5)) + 0.5;

			if (drawLeader) {
				double nodeLeft = Math.Max(1.0, baseLeft + (node.Depth * indentStep));
				double leaderStart = dotX + radius + 2.0;
				double leaderEnd = node.CanExpand ? (nodeLeft + 1.0) : (nodeLeft + ChevronSlotWidth - 2.0);
				if (leaderEnd - leaderStart >= 3.0) {
					byte lineAlpha = (byte)Math.Min(175, (int)dotAlpha);
					Color lineColor = Color.FromArgb(lineAlpha, baseColor.R, baseColor.G, baseColor.B);
					SolidColorBrush lineBrush = FileNameColorFilterService.Instance.GetFrozenBrush(lineColor);
					Pen leaderPen = new(lineBrush, 1.0);
					leaderPen.Freeze();
					dc.DrawLine(leaderPen, new Point(leaderStart, centerY), new Point(leaderEnd, centerY));
				}
			}

			if (rank == 0) {
				Color haloColor = Color.FromArgb(56, baseColor.R, baseColor.G, baseColor.B);
				SolidColorBrush haloBrush = FileNameColorFilterService.Instance.GetFrozenBrush(haloColor);
				dc.DrawEllipse(haloBrush, null, new Point(dotX, centerY), 5.0, 5.0);
			}

			Color dotColor = Color.FromArgb(dotAlpha, baseColor.R, baseColor.G, baseColor.B);
			SolidColorBrush dotBrush = FileNameColorFilterService.Instance.GetFrozenBrush(dotColor);
			dc.DrawEllipse(dotBrush, null, new Point(dotX, centerY), radius, radius);
		}
	}

	private void DrawActiveBranchTrackingLine(
		DrawingContext dc,
		IReadOnlyList<FolderTreeNode> visibleNodes,
		FolderTreeNode selectedNode,
		Pen trackPen,
		Brush trackDotBrush,
		double viewportHeight
	) {
		List<FolderTreeNode> chain = new(8);
		FolderTreeNode? walk = selectedNode;
		while (walk is not null) {
			chain.Add(walk);
			walk = walk.Parent;
		}
		if (chain.Count < 2) {
			return;
		}
		chain.Reverse();

		// 单次线性扫描找出激活祖先链在当前展开列表中的行号（chain 天然按树先序递增）
		Span<int> rowIndices = chain.Count <= 32 ? stackalloc int[chain.Count] : new int[chain.Count];
		rowIndices.Fill(-1);

		int matchCursor = 0;
		for (int i = 0; i < visibleNodes.Count && matchCursor < chain.Count; i++) {
			if (ReferenceEquals(visibleNodes[i], chain[matchCursor])) {
				rowIndices[matchCursor] = i;
				matchCursor++;
			}
		}

		int deepestVisible = matchCursor - 1;
		if (deepestVisible < 1) {
			return;
		}

		double rowH = CurrentRowHeight;
		double indentStep = CurrentIndentStep;

		for (int step = 0; step < deepestVisible; step++) {
			FolderTreeNode parentNode = chain[step];
			FolderTreeNode childNode = chain[step + 1];
			int parentRow = rowIndices[step];
			int childRow = rowIndices[step + 1];
			if (parentRow < 0 || childRow < 0) {
				break;
			}

			double trunkX = GetChevronCenterX(parentNode.Depth, indentStep);
			double yStart = (parentRow * rowH) - VerticalOffset + rowH - 4.0;
			double yEnd = Math.Floor((childRow * rowH) - VerticalOffset + (rowH * 0.5)) + 0.5;

			double childChevronLeft = Math.Max(1.0, EffectiveBaseLeftPadding + (childNode.Depth * indentStep));
			double xEnd = childNode.CanExpand
				? (childChevronLeft + 1.5)
				: (childChevronLeft + ChevronSlotWidth - 3.5);

			if (yEnd >= -rowH && yStart <= viewportHeight + rowH) {
				double clampedY0 = Math.Clamp(yStart, -2.0, viewportHeight + 2.0);
				double clampedY1 = Math.Clamp(yEnd, -2.0, viewportHeight + 2.0);
				if (clampedY1 > clampedY0) {
					dc.DrawLine(trackPen, new Point(trunkX, clampedY0), new Point(trunkX, clampedY1));
				}

				if (yEnd >= -2.0 && yEnd <= viewportHeight + 2.0 && xEnd > trunkX) {
					dc.DrawLine(trackPen, new Point(trunkX, yEnd), new Point(xEnd, yEnd));
					if (step + 1 == deepestVisible && !childNode.CanExpand) {
						dc.DrawEllipse(trackDotBrush, null, new Point(xEnd, yEnd), 2.0, 2.0);
					}
				}
			}
		}
	}

	protected override void OnMouseMove(MouseEventArgs e) {
		base.OnMouseMove(e);
		Point pos = e.GetPosition(this);

		if (pendingQuickAccessDragNode is not null && e.LeftButton == MouseButtonState.Pressed) {
			if (!isReorderingQuickAccess && Math.Abs(pos.Y - quickAccessMouseDownPoint.Y) >= 10.0) {
				isReorderingQuickAccess = true;
				ResetBodyDoubleClickTracking();
				_ = CaptureMouse();
			}

			if (isReorderingQuickAccess) {
				UpdateQuickAccessReorderIndicator(pos.Y);
				e.Handled = true;
				return;
			}
		} else if (pendingQuickAccessDragNode is not null && e.LeftButton != MouseButtonState.Pressed) {
			CancelQuickAccessReorder();
		}

		if (isTreeDragOutCandidate && pendingTreeNodeClickOrDrag is not null) {
			if (e.LeftButton != MouseButtonState.Pressed) {
				ClearPendingTreeNodeInteraction();
			} else if (Math.Abs(pos.X - treeNodeMouseDownPoint.X) >= ExplorerDropHelper.TouchSafeDragThresholdDip
				|| Math.Abs(pos.Y - treeNodeMouseDownPoint.Y) >= ExplorerDropHelper.TouchSafeDragThresholdDip) {
				FolderTreeNode dragNode = pendingTreeNodeClickOrDrag;
				ClearPendingTreeNodeInteraction();
				StartTreeNodeDragOut(dragNode);
				e.Handled = true;
				return;
			}
		}

		int idx = HitTestRowIndex(pos.Y);
		if (idx != hoverIndex) {
			hoverIndex = idx;
			if (idx >= 0 && Controller is not null && idx < Controller.VisibleNodes.Count) {
				FolderTreeNode hovered = Controller.VisibleNodes[idx];
				string tipText;
				if (hovered.Kind == FolderTreeNodeKind.Drive) {
					string? remoteUnc = LocalFileSystemProvider.TryGetNetworkDriveRemotePath(hovered.Location.Path);
					tipText = !string.IsNullOrEmpty(remoteUnc)
						? $"{hovered.Title}\n{remoteUnc}"
						: hovered.Title;
				} else {
					tipText = hovered.Location.AddressText;
				}
				if (AppSettingsService.Instance.Model.ShowTreeRecentLocations
					&& hovered.Location.Kind == LocationKind.LocalPath
					&& RecentVisitedLocationsService.Instance.TryGetRecency(hovered.Location.Path, out _, out _, out long visitedTicks)) {
					string rel = RecentVisitedLocationsService.FormatRelativeVisitedTime(visitedTicks);
					if (!string.IsNullOrEmpty(rel)) {
						tipText = LocalizationManager.FormatText(AppStrings.Tree_Tooltip_RecentVisitFormat, tipText, rel);
					}
				}
				toolTipController.UpdateHover((idx, hovered.Location.AddressText), tipText, pos);
			} else {
				toolTipController.Hide();
			}
			InvalidateVisual();
		} else if (idx >= 0) {
			toolTipController.OnPointerMovedInCurrentItem(pos);
		}
	}

	protected override void OnMouseLeave(MouseEventArgs e) {
		base.OnMouseLeave(e);
		toolTipController.Hide();
		if (hoverIndex != -1) {
			hoverIndex = -1;
			InvalidateVisual();
		}
	}

	protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) {
		base.OnMouseLeftButtonDown(e);
		if (TouchTapHoldStateMachine.IsTouchPromotedMouseEvent(e)) {
			return;
		}
		if (HandleMouseLeftButtonDownCore(e.GetPosition(this), e.ClickCount, Environment.TickCount64, e.StylusDevice is not null)) {
			e.Handled = true;
		}
	}

	internal bool HandleMouseLeftButtonDownCore(Point pos, int wpfClickCount, long nowMs, bool isStylus) {
		typeAhead.Clear();
		_ = Focus();

		FolderTreeController? ctrl = Controller;
		if (ctrl is null) {
			return false;
		}

		int idx = HitTestRowIndex(pos.Y);
		if (idx < 0 || idx >= ctrl.VisibleNodes.Count) {
			ResetBodyDoubleClickTracking();
			return false;
		}

		FolderTreeNode node = ctrl.VisibleNodes[idx];
		double chevronLeft = Math.Max(1.0, EffectiveBaseLeftPadding + (node.Depth * CurrentIndentStep));
		double chevronRight = chevronLeft + ChevronSlotWidth;

		// 点击展开箭头槽位：仅展开/折叠，不强制切走主列表，且不与后续节点正文点击误配对为双击
		if (node.CanExpand && pos.X >= chevronLeft - 2.0 && pos.X <= chevronRight + 2.0) {
			ResetBodyDoubleClickTracking();
			lastChevronClickTickMs = nowMs;
			ClearPendingTreeNodeInteraction();
			CancelQuickAccessReorder();
			_ = ctrl.ToggleExpandAsync(node);
			return true;
		}

		// 基于同一节点 + 系统双击间隔 + 抗高 DPI 微抖动容差判定双击（兼容连续两次双击展开→收起产生的 ClickCount=3/4）
		long doubleClickIntervalMs = GetEffectiveDoubleClickIntervalMs();
		bool isSameNodeWithinWindow = ReferenceEquals(node, lastBodyClickNode)
			&& lastBodyClickTickMs > 0
			&& (nowMs - lastBodyClickTickMs) >= 0
			&& (nowMs - lastBodyClickTickMs) <= doubleClickIntervalMs
			&& Math.Abs(pos.X - lastBodyClickPoint.X) <= BodyDoubleClickMaxHorizontalDriftDip
			&& Math.Abs(pos.Y - lastBodyClickPoint.Y) <= CurrentRowHeight;

		bool recentChevronClick = lastChevronClickTickMs > 0 && (nowMs - lastChevronClickTickMs) <= doubleClickIntervalMs;
		bool isDoubleClick = isSameNodeWithinWindow
			|| (wpfClickCount >= 2 && (wpfClickCount % 2 == 0) && !recentChevronClick && (lastBodyClickNode is null || ReferenceEquals(node, lastBodyClickNode)));

		if (isDoubleClick) {
			ResetBodyDoubleClickTracking();
			ClearPendingTreeNodeInteraction();
			CancelQuickAccessReorder();
			ctrl.SelectNode(node, scrollIntoView: false);
			if (node.CanExpand) {
				_ = ctrl.ToggleExpandAsync(node);
			}
			return true;
		}

		lastBodyClickNode = node;
		lastBodyClickPoint = pos;
		lastBodyClickTickMs = nowMs;

		if (node.Kind == FolderTreeNodeKind.QuickAccessPin) {
			pendingQuickAccessDragNode = node;
			quickAccessMouseDownPoint = pos;
			isReorderingQuickAccess = false;
			quickAccessInsertSlot = -1;
			quickAccessInsertLineY = -1.0;
			ctrl.SelectNode(node, scrollIntoView: false);
			NavigateRequested?.Invoke(node.Location);
			return true;
		}

		// 可拖拽的本地目录 / 系统文件夹 / 驱动器节点（鼠标操作）：延迟到 MouseUp 执行导航，避免拖动目录固定到快速访问或移入其他目录时误跳转并锁住目录
		if (!isStylus && CanStartDragOutForNode(node)) {
			pendingTreeNodeClickOrDrag = node;
			treeNodeMouseDownPoint = pos;
			isTreeDragOutCandidate = true;
			return true;
		}

		ClearPendingTreeNodeInteraction();
		ctrl.SelectNode(node, scrollIntoView: false);
		NavigateRequested?.Invoke(node.Location);
		return true;
	}

	private void ResetBodyDoubleClickTracking() {
		lastBodyClickNode = null;
		lastBodyClickTickMs = 0;
	}

	protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) {
		base.OnMouseLeftButtonUp(e);

		if (pendingTreeNodeClickOrDrag is not null) {
			FolderTreeNode clickedNode = pendingTreeNodeClickOrDrag;
			ClearPendingTreeNodeInteraction();
			Controller?.SelectNode(clickedNode, scrollIntoView: false);
			NavigateRequested?.Invoke(clickedNode.Location);
			e.Handled = true;
			return;
		}

		if (pendingQuickAccessDragNode is null) {
			return;
		}

		FolderTreeNode draggedNode = pendingQuickAccessDragNode;
		bool wasReordering = isReorderingQuickAccess;
		int insertSlot = quickAccessInsertSlot;
		CancelQuickAccessReorder();

		if (wasReordering && insertSlot >= 0 && draggedNode.Location.Kind == LocationKind.LocalPath) {
			int fromIdx = QuickAccessService.Instance.IndexOf(draggedNode.Location.Path);
			if (fromIdx >= 0) {
				int targetIdx = insertSlot > fromIdx ? (insertSlot - 1) : insertSlot;
				_ = QuickAccessService.Instance.MoveItem(fromIdx, targetIdx);
			}
			e.Handled = true;
		}
	}

	protected override void OnLostMouseCapture(MouseEventArgs e) {
		base.OnLostMouseCapture(e);
		if (isReorderingQuickAccess) {
			CancelQuickAccessReorder();
		}
		ClearPendingTreeNodeInteraction();
	}

	private static bool CanStartDragOutForNode(FolderTreeNode node) {
		if (node.Location.Kind != LocationKind.LocalPath || string.IsNullOrWhiteSpace(node.Location.Path)) {
			return false;
		}
		return node.Kind is FolderTreeNodeKind.Directory
			or FolderTreeNodeKind.SystemSpecialFolder
			or FolderTreeNodeKind.Drive;
	}

	private void ClearPendingTreeNodeInteraction() {
		pendingTreeNodeClickOrDrag = null;
		isTreeDragOutCandidate = false;
	}

	private void StartTreeNodeDragOut(FolderTreeNode node) {
		ResetBodyDoubleClickTracking();
		if (!CanStartDragOutForNode(node)) {
			return;
		}

		string path = ExplorerLocation.NormalizeLocalPath(node.Location.Path);
		if (string.IsNullOrEmpty(path) || !System.IO.Directory.Exists(path)) {
			return;
		}

		// 系统特殊文件夹与驱动器采用安全引用拖拽（仅固定/显式 Ctrl 复制，禁误移动或误进回收站）；普通目录支持完整 Move/Copy/Link
		DataObject dataObj;
		DragDropEffects allowed;
		if (node.Kind == FolderTreeNodeKind.Directory) {
			dataObj = new DataObject(DataFormats.FileDrop, new[] { path });
			allowed = DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link;
		} else {
			dataObj = ExplorerDropHelper.CreateDirectoryReferenceDataObject(path);
			allowed = DragDropEffects.Link | DragDropEffects.Copy;
		}

		_ = DragDrop.DoDragDrop(this, dataObj, allowed);
	}

	private void UpdateQuickAccessReorderIndicator(double localY) {
		FolderTreeController? ctrl = Controller;
		if (ctrl is null) {
			return;
		}

		IReadOnlyList<FolderTreeNode> visible = ctrl.VisibleNodes;
		List<int> pinRowIndices = [];
		int endAfterQuickAccessRow = -1;

		for (int i = 0; i < visible.Count; i++) {
			FolderTreeNode candidate = visible[i];
			if (candidate.Kind == FolderTreeNodeKind.QuickAccessPin) {
				pinRowIndices.Add(i);
				endAfterQuickAccessRow = i + 1;
			} else if (pinRowIndices.Count > 0 && FolderTreeController.IsInQuickAccessSubtree(candidate)) {
				endAfterQuickAccessRow = i + 1;
			}
		}

		if (pinRowIndices.Count == 0) {
			quickAccessInsertSlot = -1;
			quickAccessInsertLineY = -1.0;
			InvalidateVisual();
			return;
		}

		double rowH = CurrentRowHeight;
		double contentY = localY + VerticalOffset;
		int bestSlot = 0;
		double bestBoundaryRow = pinRowIndices[0];
		double bestDist = Math.Abs(contentY - (bestBoundaryRow * rowH));

		for (int slot = 1; slot <= pinRowIndices.Count; slot++) {
			int boundaryRow = slot < pinRowIndices.Count ? pinRowIndices[slot] : endAfterQuickAccessRow;
			double dist = Math.Abs(contentY - (boundaryRow * rowH));
			if (dist < bestDist) {
				bestDist = dist;
				bestSlot = slot;
				bestBoundaryRow = boundaryRow;
			}
		}

		quickAccessInsertSlot = bestSlot;
		quickAccessInsertLineY = Math.Floor((bestBoundaryRow * rowH) - VerticalOffset) + 0.5;
		InvalidateVisual();
	}

	private void CancelQuickAccessReorder() {
		bool wasActive = isReorderingQuickAccess;
		pendingQuickAccessDragNode = null;
		isReorderingQuickAccess = false;
		quickAccessInsertSlot = -1;
		quickAccessInsertLineY = -1.0;
		if (IsMouseCaptured) {
			ReleaseMouseCapture();
		}
		if (wasActive) {
			InvalidateVisual();
		}
	}

	protected override void OnMouseUp(MouseButtonEventArgs e) {
		base.OnMouseUp(e);
		if (e.ChangedButton != MouseButton.Middle) {
			return;
		}

		FolderTreeController? ctrl = Controller;
		if (ctrl is null) {
			return;
		}

		int idx = HitTestRowIndex(e.GetPosition(this).Y);
		if (idx >= 0 && idx < ctrl.VisibleNodes.Count) {
			FolderTreeNode node = ctrl.VisibleNodes[idx];
			OpenInNewTabRequested?.Invoke(node.Location, FolderTreeController.IsInQuickAccessSubtree(node));
			e.Handled = true;
		}
	}

	private bool shiftHeldOnRightButtonDown;

	protected override void OnMouseRightButtonDown(MouseButtonEventArgs e) {
		base.OnMouseRightButtonDown(e);
		ResetBodyDoubleClickTracking();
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

		FolderTreeController? ctrl = Controller;
		if (ctrl is null) {
			return;
		}

		int idx = HitTestRowIndex(pos.Y);
		if (idx < 0 || idx >= ctrl.VisibleNodes.Count) {
			return;
		}

		FolderTreeNode hitNode = ctrl.VisibleNodes[idx];
		Point screenPixels;
		try {
			screenPixels = PointToScreen(pos);
		} catch {
			screenPixels = pos;
		}

		NodeContextMenuRequested?.Invoke(new TreeContextMenuRequest(
			Node: hitNode,
			LocalPoint: pos,
			ScreenPixelPoint: screenPixels,
			PreferNativeShellMenu: preferNativeShellMenu
		));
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
		FolderTreeController? ctrl = Controller;
		if (ctrl is null) {
			return;
		}
		int idx = HitTestRowIndex(pos.Y);
		if (idx < 0 || idx >= ctrl.VisibleNodes.Count) {
			return;
		}
		FolderTreeNode node = ctrl.VisibleNodes[idx];
		double chevronLeft = Math.Max(1.0, EffectiveBaseLeftPadding + (node.Depth * CurrentIndentStep));
		double chevronRight = chevronLeft + ChevronSlotWidth;

		// 触控展开箭头放大热区 (+6 DIP)
		if (node.CanExpand && pos.X >= chevronLeft - 6.0 && pos.X <= chevronRight + 6.0) {
			_ = ctrl.ToggleExpandAsync(node);
			return;
		}
		if (isDoubleTap && node.CanExpand) {
			_ = ctrl.ToggleExpandAsync(node);
			return;
		}

		ClearPendingTreeNodeInteraction();
		ctrl.SelectNode(node, scrollIntoView: false);
		NavigateRequested?.Invoke(node.Location);
	}

	protected override void OnManipulationStarting(ManipulationStartingEventArgs e) {
		ClearPendingTreeNodeInteraction();
		e.ManipulationContainer = this;
		e.Mode = ManipulationModes.TranslateY;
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
		FolderTreeController? ctrl = Controller;
		if (ctrl is null || ctrl.VisibleNodes.Count == 0) {
			return;
		}

		IReadOnlyList<FolderTreeNode> nodes = ctrl.VisibleNodes;
		int curIdx = -1;
		for (int i = 0; i < nodes.Count; i++) {
			if (ReferenceEquals(nodes[i], ctrl.SelectedNode)) {
				curIdx = i;
				break;
			}
		}

		if (e.Key == Key.Escape && typeAhead.IsActive) {
			typeAhead.Clear();
			e.Handled = true;
			return;
		}

		if (e.Key == Key.Back && Keyboard.Modifiers == ModifierKeys.None && typeAhead.IsActive) {
			TypeAheadMatchResult backRes = typeAhead.HandleBackspace(
				nodes.Count,
				curIdx,
				idx => nodes[idx].Title
			);
			if (backRes.HasMatch && backRes.MatchedIndex >= 0) {
				ctrl.SelectNode(nodes[backRes.MatchedIndex], scrollIntoView: true);
			}
			e.Handled = true;
			return;
		}

		switch (e.Key) {
			case Key.Down: {
				typeAhead.Clear();
				int next = curIdx < 0 ? 0 : Math.Min(nodes.Count - 1, curIdx + 1);
				ctrl.SelectNode(nodes[next], scrollIntoView: true);
				e.Handled = true;
				break;
			}
			case Key.Up: {
				typeAhead.Clear();
				int prev = curIdx <= 0 ? 0 : curIdx - 1;
				ctrl.SelectNode(nodes[prev], scrollIntoView: true);
				e.Handled = true;
				break;
			}
			case Key.Right: {
				typeAhead.Clear();
				if (curIdx >= 0) {
					FolderTreeNode cur = nodes[curIdx];
					if (cur.CanExpand && !cur.IsExpanded) {
						_ = ctrl.ExpandNodeAsync(cur);
					} else if (cur.IsExpanded && cur.Children.Count > 0) {
						ctrl.SelectNode(cur.Children[0], scrollIntoView: true);
					}
					e.Handled = true;
				}
				break;
			}
			case Key.Left: {
				typeAhead.Clear();
				if (curIdx >= 0) {
					FolderTreeNode cur = nodes[curIdx];
					if (cur.IsExpanded) {
						ctrl.CollapseNode(cur);
					} else if (cur.Parent is not null) {
						ctrl.SelectNode(cur.Parent, scrollIntoView: true);
					}
					e.Handled = true;
				}
				break;
			}
			case Key.Enter: {
				typeAhead.Clear();
				if (curIdx >= 0) {
					FolderTreeNode cur = nodes[curIdx];
					NavigateRequested?.Invoke(cur.Location);
					e.Handled = true;
				}
				break;
			}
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

		FolderTreeController? ctrl = Controller;
		if (ctrl is null || ctrl.VisibleNodes.Count == 0) {
			return;
		}

		IReadOnlyList<FolderTreeNode> nodes = ctrl.VisibleNodes;
		int curIdx = -1;
		for (int i = 0; i < nodes.Count; i++) {
			if (ReferenceEquals(nodes[i], ctrl.SelectedNode)) {
				curIdx = i;
				break;
			}
		}

		TypeAheadMatchResult res = typeAhead.HandleTextInput(
			e.Text,
			nodes.Count,
			curIdx,
			idx => nodes[idx].Title
		);
		if (!res.WasHandled) {
			return;
		}

		if (res.HasMatch && res.MatchedIndex >= 0) {
			ctrl.SelectNode(nodes[res.MatchedIndex], scrollIntoView: true);
		}
		e.Handled = true;
	}

	public int HitTestRowIndex(double localY) {
		FolderTreeController? ctrl = Controller;
		if (ctrl is null || localY < 0 || localY > RenderSize.Height) {
			return -1;
		}
		int idx = (int)Math.Floor((localY + VerticalOffset) / CurrentRowHeight);
		return idx >= 0 && idx < ctrl.VisibleNodes.Count ? idx : -1;
	}

	protected override void OnDragEnter(DragEventArgs e) {
		base.OnDragEnter(e);
		EvaluateTreeIncomingDrag(e);
	}

	protected override void OnDragOver(DragEventArgs e) {
		base.OnDragOver(e);
		EvaluateTreeIncomingDrag(e);
	}

	protected override void OnDragLeave(DragEventArgs e) {
		base.OnDragLeave(e);
		ClearTreeDropTarget();
	}

	protected override void OnDrop(DragEventArgs e) {
		base.OnDrop(e);
		Point pos = e.GetPosition(this);
		FolderTreeController? ctrl = Controller;
		int idx = HitTestRowIndex(pos.Y);
		FolderTreeNode? hitNode = (ctrl is not null && idx >= 0 && idx < ctrl.VisibleNodes.Count)
			? ctrl.VisibleNodes[idx]
			: null;

		if (TryEvaluateQuickAccessPinDrop(
			ctrl,
			hitNode,
			idx,
			pos.Y,
			e.Data,
			e.KeyStates,
			e.AllowedEffects,
			out DragDropEffects pinEffect,
			out List<string> pinDirs,
			out int pinInsertSlot,
			out _,
			out _
		)) {
			ClearTreeDropTarget();
			e.Effects = pinEffect;
			e.Handled = true;
			if (pinDirs.Count > 0 && pinInsertSlot >= 0) {
				QuickAccessPinDropped?.Invoke(new QuickAccessPinDropRequest(pinDirs, pinInsertSlot));
			}
			return;
		}

		if (hitNode is not null && hitNode.Kind == FolderTreeNodeKind.RecycleBinRoot) {
			DragDropEffects recycleResolved = ExplorerDropHelper.ResolveRecycleBinDropEffect(
				e.Data,
				e.AllowedEffects,
				out List<string> recycleSources
			);
			ClearTreeDropTarget();
			e.Effects = recycleResolved;
			e.Handled = true;

			if (recycleResolved != DragDropEffects.None && recycleSources.Count > 0) {
				FilesDropped?.Invoke(new FileDropRequest(
					SourcePaths: recycleSources,
					TargetDirectory: ExplorerLocation.CanonicalRecycleBin,
					IsMove: true,
					TargetIsRecycleBin: true
				));
			}
			return;
		}

		string? targetDir = (hitNode is not null && hitNode.Location.Kind == LocationKind.LocalPath)
			? hitNode.Location.Path
			: null;

		DragDropEffects resolved = ExplorerDropHelper.ResolveDropEffect(
			e.Data,
			e.KeyStates,
			e.AllowedEffects,
			targetDir,
			out List<string> sourcePaths
		);

		ClearTreeDropTarget();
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

	private void EvaluateTreeIncomingDrag(DragEventArgs e) {
		Point pos = e.GetPosition(this);
		UpdateDragEdgeAutoScroll(pos.Y);
		FolderTreeController? ctrl = Controller;
		int idx = HitTestRowIndex(pos.Y);
		FolderTreeNode? hitNode = (ctrl is not null && idx >= 0 && idx < ctrl.VisibleNodes.Count)
			? ctrl.VisibleNodes[idx]
			: null;

		if (TryEvaluateQuickAccessPinDrop(
			ctrl,
			hitNode,
			idx,
			pos.Y,
			e.Data,
			e.KeyStates,
			e.AllowedEffects,
			out DragDropEffects pinEffect,
			out _,
			out int pinInsertSlot,
			out double pinInsertLineY,
			out bool pinHighlightRoot
		)) {
			StopDragHoverExpandTimer();
			bool visualChanged = dropTargetIndex != -1
				|| !isExternalQuickAccessPinDrop
				|| externalQuickAccessInsertSlot != pinInsertSlot
				|| Math.Abs(externalQuickAccessInsertLineY - pinInsertLineY) > 0.25
				|| highlightQuickAccessRootForPin != pinHighlightRoot;
			dropTargetIndex = -1;
			isExternalQuickAccessPinDrop = true;
			externalQuickAccessInsertSlot = pinInsertSlot;
			externalQuickAccessInsertLineY = pinInsertLineY;
			highlightQuickAccessRootForPin = pinHighlightRoot;
			if (visualChanged) {
				InvalidateVisual();
			}
			e.Effects = pinEffect;
			e.Handled = true;
			return;
		}

		bool clearedExternalPin = false;
		if (isExternalQuickAccessPinDrop || highlightQuickAccessRootForPin || externalQuickAccessInsertLineY >= 0.0) {
			isExternalQuickAccessPinDrop = false;
			externalQuickAccessInsertSlot = -1;
			externalQuickAccessInsertLineY = -1.0;
			highlightQuickAccessRootForPin = false;
			clearedExternalPin = true;
		}

		if (hitNode is not null && hitNode.Kind == FolderTreeNodeKind.RecycleBinRoot) {
			StopDragHoverExpandTimer();
			DragDropEffects recycleResolved = ExplorerDropHelper.ResolveRecycleBinDropEffect(
				e.Data,
				e.AllowedEffects,
				out _
			);
			int nextRecycleIdx = recycleResolved != DragDropEffects.None ? idx : -1;
			if (nextRecycleIdx != dropTargetIndex || clearedExternalPin) {
				dropTargetIndex = nextRecycleIdx;
				InvalidateVisual();
			}
			e.Effects = recycleResolved;
			e.Handled = true;
			return;
		}

		string? targetDir = hitNode is not null && hitNode.Location.Kind == LocationKind.LocalPath
			? hitNode.Location.Path
			: null;

		if (hitNode is not null && hitNode.CanExpand && !hitNode.IsExpanded && hitNode.Kind != FolderTreeNodeKind.QuickAccessRoot) {
			ArmDragHoverExpandTimer(hitNode);
		} else {
			StopDragHoverExpandTimer();
		}

		DragDropEffects resolved = ExplorerDropHelper.ResolveDropEffect(
			e.Data,
			e.KeyStates,
			e.AllowedEffects,
			targetDir,
			out _
		);

		int nextDropIdx = resolved != DragDropEffects.None ? idx : -1;
		if (nextDropIdx != dropTargetIndex || clearedExternalPin) {
			dropTargetIndex = nextDropIdx;
			InvalidateVisual();
		}

		e.Effects = resolved;
		e.Handled = true;
	}

	private bool TryEvaluateQuickAccessPinDrop(
		FolderTreeController? ctrl,
		FolderTreeNode? hitNode,
		int hitRowIndex,
		double localY,
		IDataObject data,
		DragDropKeyStates keyStates,
		DragDropEffects allowedEffects,
		out DragDropEffects effect,
		out List<string> directoryPaths,
		out int insertSlot,
		out double insertLineY,
		out bool highlightRoot
	) {
		effect = DragDropEffects.None;
		directoryPaths = [];
		insertSlot = -1;
		insertLineY = -1.0;
		highlightRoot = false;

		if (ctrl is null || hitNode is null) {
			return false;
		}

		bool isInQuickAccessArea = hitNode.Kind == FolderTreeNodeKind.QuickAccessRoot
			|| hitNode.Kind == FolderTreeNodeKind.QuickAccessPin
			|| FolderTreeController.IsInQuickAccessSubtree(hitNode);
		if (!isInQuickAccessArea) {
			return false;
		}

		DragDropEffects pinResolved = ExplorerDropHelper.ResolveQuickAccessPinDropEffect(data, allowedEffects, out List<string> dirs);
		if (pinResolved == DragDropEffects.None || dirs.Count == 0) {
			return false;
		}

		bool isPinSourceOnly = ExplorerDropHelper.IsQuickAccessPinSource(data);
		double rowH = CurrentRowHeight;

		// 1. 拖到「快速访问」根节点标题行：固定到末尾并高亮该行（Ubuntu 书签拖放体验）
		if (hitNode.Kind == FolderTreeNodeKind.QuickAccessRoot) {
			effect = pinResolved;
			directoryPaths = dirs;
			insertSlot = QuickAccessService.Instance.GetItems().Count;
			insertLineY = -1.0;
			highlightRoot = true;
			return true;
		}

		// 2. 拖到快速访问展开后的二级子目录：仅标签/面包屑引用源转固定，普通列表拖入仍按常规移动/复制到该子目录
		if (hitNode.Kind != FolderTreeNodeKind.QuickAccessPin) {
			if (!isPinSourceOnly) {
				return false;
			}
		} else if (!isPinSourceOnly) {
			// 普通列表/外部资源管理器拖入某个固定项行：上下 30% 边缘区触发“插入线固定”，中间 40% 保留常规移入/复制到该目录
			double contentY = localY + VerticalOffset;
			double rowTop = hitRowIndex * rowH;
			double frac = rowH > 0.0 ? (contentY - rowTop) / rowH : 0.5;
			if (frac is > 0.30 and < 0.70) {
				string? pinTargetDir = hitNode.Location.Kind == LocationKind.LocalPath ? hitNode.Location.Path : null;
				DragDropEffects normalEffect = ExplorerDropHelper.ResolveDropEffect(data, keyStates, allowedEffects, pinTargetDir, out _);
				if (normalEffect != DragDropEffects.None) {
					return false;
				}
			}
		}

		if (TryComputeQuickAccessInsertIndicator(ctrl, localY, out int slot, out double lineY)) {
			effect = pinResolved;
			directoryPaths = dirs;
			insertSlot = slot;
			insertLineY = lineY;
			highlightRoot = false;
			return true;
		}

		effect = pinResolved;
		directoryPaths = dirs;
		insertSlot = QuickAccessService.Instance.GetItems().Count;
		insertLineY = -1.0;
		highlightRoot = true;
		return true;
	}

	private bool TryComputeQuickAccessInsertIndicator(
		FolderTreeController ctrl,
		double localY,
		out int bestSlot,
		out double lineY
	) {
		bestSlot = -1;
		lineY = -1.0;

		IReadOnlyList<FolderTreeNode> visible = ctrl.VisibleNodes;
		List<int> pinRowIndices = [];
		int endAfterQuickAccessRow = -1;

		for (int i = 0; i < visible.Count; i++) {
			FolderTreeNode candidate = visible[i];
			if (candidate.Kind == FolderTreeNodeKind.QuickAccessPin) {
				pinRowIndices.Add(i);
				endAfterQuickAccessRow = i + 1;
			} else if (pinRowIndices.Count > 0 && FolderTreeController.IsInQuickAccessSubtree(candidate)) {
				endAfterQuickAccessRow = i + 1;
			}
		}

		if (pinRowIndices.Count == 0) {
			return false;
		}

		double rowH = CurrentRowHeight;
		double contentY = localY + VerticalOffset;
		bestSlot = 0;
		double bestBoundaryRow = pinRowIndices[0];
		double bestDist = Math.Abs(contentY - (bestBoundaryRow * rowH));

		for (int slot = 1; slot <= pinRowIndices.Count; slot++) {
			int boundaryRow = slot < pinRowIndices.Count ? pinRowIndices[slot] : endAfterQuickAccessRow;
			double dist = Math.Abs(contentY - (boundaryRow * rowH));
			if (dist < bestDist) {
				bestDist = dist;
				bestSlot = slot;
				bestBoundaryRow = boundaryRow;
			}
		}

		lineY = Math.Floor((bestBoundaryRow * rowH) - VerticalOffset) + 0.5;
		return true;
	}

	private void ArmDragHoverExpandTimer(FolderTreeNode node) {
		if (ReferenceEquals(pendingDragExpandNode, node) && dragHoverExpandTimer is not null && dragHoverExpandTimer.IsEnabled) {
			return;
		}

		pendingDragExpandNode = node;
		if (dragHoverExpandTimer is null) {
			dragHoverExpandTimer = new DispatcherTimer {
				Interval = TimeSpan.FromMilliseconds(650),
			};
			dragHoverExpandTimer.Tick += OnDragHoverExpandTick;
		}
		dragHoverExpandTimer.Stop();
		dragHoverExpandTimer.Start();
	}

	private void OnDragHoverExpandTick(object? sender, EventArgs e) {
		dragHoverExpandTimer?.Stop();
		FolderTreeNode? target = pendingDragExpandNode;
		pendingDragExpandNode = null;
		if (target is not null && !target.IsExpanded && Controller is not null) {
			_ = Controller.ExpandNodeAsync(target);
		}
	}

	private void StopDragHoverExpandTimer() {
		pendingDragExpandNode = null;
		dragHoverExpandTimer?.Stop();
	}

	private void UpdateDragEdgeAutoScroll(double localY) {
		const double edgeZone = 28.0;
		double maxV = Math.Max(0.0, extent.Height - viewport.Height);
		if (maxV <= 0.5 || RenderSize.Height <= edgeZone * 2.0) {
			StopDragEdgeAutoScroll();
			return;
		}

		double dir = 0.0;
		if (localY < edgeZone && VerticalOffset > 0.0) {
			dir = -Math.Max(4.0, (edgeZone - Math.Max(0.0, localY)) * 0.45);
		} else if (localY > RenderSize.Height - edgeZone && VerticalOffset < maxV) {
			dir = Math.Max(4.0, (Math.Min(RenderSize.Height, localY) - (RenderSize.Height - edgeZone)) * 0.45);
		}

		if (Math.Abs(dir) < 0.1) {
			StopDragEdgeAutoScroll();
			return;
		}

		dragEdgeScrollDirection = dir;
		if (dragEdgeScrollTimer is null) {
			dragEdgeScrollTimer = new DispatcherTimer(DispatcherPriority.Render) {
				Interval = TimeSpan.FromMilliseconds(20),
			};
			dragEdgeScrollTimer.Tick += OnDragEdgeScrollTick;
		}
		if (!dragEdgeScrollTimer.IsEnabled) {
			dragEdgeScrollTimer.Start();
		}
	}

	private void OnDragEdgeScrollTick(object? sender, EventArgs e) {
		if (Math.Abs(dragEdgeScrollDirection) < 0.1) {
			StopDragEdgeAutoScroll();
			return;
		}
		double before = VerticalOffset;
		SetVerticalOffset(VerticalOffset + dragEdgeScrollDirection);
		if (Math.Abs(VerticalOffset - before) < 0.1) {
			StopDragEdgeAutoScroll();
		}
	}

	private void StopDragEdgeAutoScroll() {
		dragEdgeScrollDirection = 0.0;
		dragEdgeScrollTimer?.Stop();
	}

	private void ClearTreeDropTarget() {
		StopDragHoverExpandTimer();
		StopDragEdgeAutoScroll();
		bool changed = dropTargetIndex != -1
			|| isExternalQuickAccessPinDrop
			|| externalQuickAccessInsertSlot != -1
			|| externalQuickAccessInsertLineY >= 0.0
			|| highlightQuickAccessRootForPin;
		dropTargetIndex = -1;
		isExternalQuickAccessPinDrop = false;
		externalQuickAccessInsertSlot = -1;
		externalQuickAccessInsertLineY = -1.0;
		highlightQuickAccessRootForPin = false;
		if (changed) {
			InvalidateVisual();
		}
	}

	private TreePaletteBrushes EnsurePaletteBrushes() {
		ExplorerPalette p = ThemeManager.Instance.Palette;
		if (paletteBrushes is not null && p == cachedPalette) {
			return paletteBrushes;
		}
		cachedPalette = p;
		Color sidebarBg = ThemeManager.Instance.IsDark
			? Color.FromRgb(20, 22, 27)
			: Color.FromRgb(246, 247, 249);
		paletteBrushes = new TreePaletteBrushes(p, sidebarBg, ThemeManager.Instance.IsDark);
		return paletteBrushes;
	}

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

	public void LineUp() => SetVerticalOffset(VerticalOffset - CurrentRowHeight);

	public void LineDown() => SetVerticalOffset(VerticalOffset + CurrentRowHeight);

	public void LineLeft() => SetHorizontalOffset(HorizontalOffset - 16.0);

	public void LineRight() => SetHorizontalOffset(HorizontalOffset + 16.0);

	public void PageUp() => SetVerticalOffset(VerticalOffset - Math.Max(CurrentRowHeight, viewport.Height - CurrentRowHeight));

	public void PageDown() => SetVerticalOffset(VerticalOffset + Math.Max(CurrentRowHeight, viewport.Height - CurrentRowHeight));

	public void PageLeft() => SetHorizontalOffset(HorizontalOffset - viewport.Width);

	public void PageRight() => SetHorizontalOffset(HorizontalOffset + viewport.Width);

	public void MouseWheelUp() => SetVerticalOffset(VerticalOffset - (CurrentRowHeight * 3.0));

	public void MouseWheelDown() => SetVerticalOffset(VerticalOffset + (CurrentRowHeight * 3.0));

	public void MouseWheelLeft() => SetHorizontalOffset(HorizontalOffset - 48.0);

	public void MouseWheelRight() => SetHorizontalOffset(HorizontalOffset + 48.0);

	public void SetHorizontalOffset(double offset) {
		double max = Math.Max(0.0, extent.Width - viewport.Width);
		double clamped = Math.Clamp(double.IsNaN(offset) ? 0.0 : offset, 0.0, max);
		if (Math.Abs(clamped - HorizontalOffset) > 0.01) {
			HorizontalOffset = clamped;
			Controller?.HorizontalScrollOffset = HorizontalOffset;
			ScrollOwner?.InvalidateScrollInfo();
			InvalidateVisual();
		}
	}

	public void SetVerticalOffset(double offset) {
		double max = Math.Max(0.0, extent.Height - viewport.Height);
		double clamped = Math.Clamp(double.IsNaN(offset) ? 0.0 : offset, 0.0, max);
		if (Math.Abs(clamped - VerticalOffset) > 0.01) {
			VerticalOffset = clamped;
			Controller?.VerticalScrollOffset = VerticalOffset;
			ScrollOwner?.InvalidateScrollInfo();
			InvalidateVisual();
		}
	}

	public Rect MakeVisible(Visual visual, Rect rectangle) => rectangle;

	#endregion

	private sealed class TreePaletteBrushes {
		public SolidColorBrush SidebarBackground { get; }
		public SolidColorBrush RowHover { get; }
		public SolidColorBrush RowSelected { get; }
		public SolidColorBrush RowSelectedInactive { get; }
		public SolidColorBrush DropTargetFill { get; }
		public SolidColorBrush TextPrimary { get; }
		public SolidColorBrush TextSecondary { get; }
		public SolidColorBrush TextMuted { get; }
		public SolidColorBrush FolderIcon { get; }
		public SolidColorBrush DriveIcon { get; }
		public SolidColorBrush WarningIcon { get; }
		public SolidColorBrush HighlightStrongBg { get; }
		public SolidColorBrush HighlightStrongText { get; }
		public Pen GuideLinePen { get; }
		public Pen DropTargetPen { get; }

		public TreePaletteBrushes(ExplorerPalette p, Color sidebarColor, bool isDark) {
			_ = isDark;
			SidebarBackground = CreateFrozen(sidebarColor);
			RowHover = CreateFrozen(p.RowHover);
			RowSelected = CreateFrozen(p.RowSelected);
			RowSelectedInactive = CreateFrozen(p.RowSelectedInactive);
			DropTargetFill = CreateFrozen(Color.FromArgb(56, p.Accent.R, p.Accent.G, p.Accent.B));
			TextPrimary = CreateFrozen(p.TextPrimary);
			TextSecondary = CreateFrozen(p.TextSecondary);
			TextMuted = CreateFrozen(p.TextMuted);
			FolderIcon = CreateFrozen(p.FolderIcon);
			DriveIcon = CreateFrozen(p.Accent);
			WarningIcon = CreateFrozen(Color.FromRgb(245, 158, 11));
			HighlightStrongBg = CreateFrozen(isDark ? Color.FromRgb(234, 179, 8) : Color.FromRgb(253, 224, 71));
			HighlightStrongText = CreateFrozen(Color.FromRgb(17, 24, 39));

			GuideLinePen = new Pen(CreateFrozen(p.GridBorder), 1.0);
			GuideLinePen.Freeze();

			DropTargetPen = new Pen(CreateFrozen(p.Accent), 1.5);
			DropTargetPen.Freeze();
		}

		private static SolidColorBrush CreateFrozen(Color color) {
			SolidColorBrush brush = new(color);
			brush.Freeze();
			return brush;
		}
	}
}
