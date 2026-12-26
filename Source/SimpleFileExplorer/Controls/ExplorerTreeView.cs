using RW.Icons;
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

public readonly record struct TreeContextMenuRequest(
	FolderTreeNode Node,
	Point LocalPoint,
	Point ScreenPixelPoint,
	bool PreferNativeShellMenu
);

/// <summary>
/// 扁平虚拟化自绘目录树控件：
/// 1. 实现像素级 <see cref="IScrollInfo"/>，支持平滑滚轮与 Surface 触控惯性滑动；
/// 2. 仅绘制视口可见节点（零嵌套 TreeViewItem 容器开销），内置层级引导细线、悬停/选中胶囊底色与偶数像素对齐图标；
/// 3. 单击箭头切换展开/折叠，单击节点主体触发目录跳转，支持上下左右/回车键盘操作。
/// </summary>
public sealed class ExplorerTreeView : FrameworkElement, IScrollInfo {
	public const double RowHeight = 28.0;
	private const double BaseLeftPadding = 6.0;
	private const double IndentStep = 16.0;
	private const double ChevronSlotWidth = 18.0;
	private const double IconSize = 16.0;

	public static readonly DependencyProperty ControllerProperty = DependencyProperty.Register(
		nameof(Controller),
		typeof(FolderTreeController),
		typeof(ExplorerTreeView),
		new PropertyMetadata(null, OnControllerChanged)
	);

	private ScrollViewer? scrollOwner;
	private bool canVerticallyScroll;
	private bool canHorizontallyScroll;
	private double verticalOffset;
	private double horizontalOffset;
	private Size extent;
	private Size viewport;

	private int hoverIndex = -1;
	private int dropTargetIndex = -1;
	private DispatcherTimer? dragHoverExpandTimer;
	private FolderTreeNode? pendingDragExpandNode;
	private ExplorerPalette cachedPalette;
	private TreePaletteBrushes? paletteBrushes;
	private Typeface cachedTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
	private Typeface cachedSemiBoldTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

	public FolderTreeController? Controller {
		get => (FolderTreeController?)GetValue(ControllerProperty);
		set => SetValue(ControllerProperty, value);
	}

	public int VisibleNodeCount => Controller?.VisibleNodes.Count ?? 0;

	public string? SelectedNodePath => Controller?.SelectedNode?.Location.AddressText;

	public event Action<ExplorerLocation>? NavigateRequested;

	public event Action<ExplorerLocation>? OpenInNewTabRequested;

	public event Action<FileDropRequest>? FilesDropped;

	public event Action<TreeContextMenuRequest>? NodeContextMenuRequested;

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
	}

	private void OnLoaded(object sender, RoutedEventArgs e) {
		ThemeManager.Instance.ThemeChanged += OnThemeChanged;
		FontFamily family = TextBlock.GetFontFamily(this);
		cachedTypeface = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
		cachedSemiBoldTypeface = new Typeface(family, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
		InvalidateVisual();
	}

	private void OnUnloaded(object sender, RoutedEventArgs e) {
		ThemeManager.Instance.ThemeChanged -= OnThemeChanged;
		StopDragHoverExpandTimer();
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
		}
		if (e.NewValue is FolderTreeController newCtrl) {
			newCtrl.TreeInvalidated += view.OnTreeInvalidated;
			newCtrl.ScrollNodeIntoViewRequested += view.OnScrollNodeIntoViewRequested;
		}
		view.UpdateScrollMetrics();
		view.InvalidateVisual();
	}

	private void OnTreeInvalidated() {
		UpdateScrollMetrics();
		InvalidateVisual();
	}

	private void OnScrollNodeIntoViewRequested(FolderTreeNode node) {
		FolderTreeController? ctrl = Controller;
		if (ctrl is null) {
			return;
		}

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

		double rowTop = idx * RowHeight;
		double rowBottom = rowTop + RowHeight;
		if (rowTop < verticalOffset) {
			SetVerticalOffset(rowTop);
		} else if (rowBottom > verticalOffset + viewport.Height && viewport.Height > 0) {
			SetVerticalOffset(rowBottom - viewport.Height);
		}
	}

	protected override Size MeasureOverride(Size availableSize) {
		double w = double.IsInfinity(availableSize.Width) ? 240.0 : availableSize.Width;
		double h = double.IsInfinity(availableSize.Height) ? (VisibleNodeCount * RowHeight) : availableSize.Height;
		UpdateViewportAndExtent(new Size(w, h));
		return new Size(w, h);
	}

	protected override Size ArrangeOverride(Size finalSize) {
		UpdateViewportAndExtent(finalSize);
		return finalSize;
	}

	private void UpdateScrollMetrics() {
		UpdateViewportAndExtent(RenderSize);
	}

	private void UpdateViewportAndExtent(Size newViewport) {
		double totalHeight = Math.Max(0.0, VisibleNodeCount * RowHeight);
		Size newExtent = new(Math.Max(0.0, newViewport.Width), totalHeight);

		bool changed = newViewport != viewport || newExtent != extent;
		viewport = newViewport;
		extent = newExtent;

		double maxOffset = Math.Max(0.0, extent.Height - viewport.Height);
		if (verticalOffset > maxOffset) {
			verticalOffset = maxOffset;
			changed = true;
		}

		if (changed) {
			scrollOwner?.InvalidateScrollInfo();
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

		double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
		int firstIndex = Math.Max(0, (int)Math.Floor(verticalOffset / RowHeight));
		int lastIndex = Math.Min(nodes.Count - 1, (int)Math.Ceiling((verticalOffset + fullRect.Height) / RowHeight));

		// 收集当前选中节点的祖先链，用于绘制高亮分支竖线（致敬 XYplorer 路径树参考线）
		HashSet<FolderTreeNode>? activeAncestors = null;
		FolderTreeNode? curAncestor = ctrl.SelectedNode?.Parent;
		while (curAncestor is not null) {
			activeAncestors ??= [];
			_ = activeAncestors.Add(curAncestor);
			curAncestor = curAncestor.Parent;
		}

		for (int i = firstIndex; i <= lastIndex; i++) {
			FolderTreeNode node = nodes[i];
			double y = (i * RowHeight) - verticalOffset;
			Rect rowPillRect = new(4.0, y + 1.0, Math.Max(0.0, fullRect.Width - 8.0), RowHeight - 2.0);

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

			// 绘制缩进层级细线（Depth >= 2 时显示父级树枝引导线）
			if (node.Depth >= 2) {
				FolderTreeNode? walk = node.Parent;
				while (walk is not null && walk.Depth >= 1) {
					double guideX = Math.Floor(BaseLeftPadding + (walk.Depth * IndentStep) + (ChevronSlotWidth * 0.5)) + 0.5;
					Pen guidePen = activeAncestors is not null && activeAncestors.Contains(walk)
						? brushes.ActiveBranchPen
						: brushes.GuideLinePen;
					dc.DrawLine(guidePen, new Point(guideX, y), new Point(guideX, y + RowHeight));
					walk = walk.Parent;
				}
			}

			double x = BaseLeftPadding + (node.Depth * IndentStep);

			// 1. 展开/折叠箭头（12px 偶数网格）
			if (node.CanExpand) {
				IconNameEnum chevron = node.IsExpanded ? IconNameEnum.ChevronDown_Regular : IconNameEnum.ChevronRight_Regular;
				Rect chevronRect = new(x + 3.0, y + ((RowHeight - 12.0) * 0.5), 12.0, 12.0);
				IconLibrary.Draw(dc, chevron, brushes.TextMuted, chevronRect);
			}
			x += ChevronSlotWidth;

			// 2. 节点语义图标（16px 偶数网格）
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
			Rect iconRect = new(x, y + ((RowHeight - IconSize) * 0.5), IconSize, IconSize);
			IconLibrary.Draw(dc, nodeIcon, iconBrush, iconRect);
			x += IconSize + 6.0;

			// 3. 节点标题文本（14px 偶数字号，根节点 SemiBold，普通目录 Normal）
			double availTextWidth = fullRect.Width - x - 8.0;
			if (availTextWidth > 8.0) {
				bool isSectionRoot = node.Kind is FolderTreeNodeKind.QuickAccessRoot or FolderTreeNodeKind.ThisPcRoot;
				Typeface tf = isSectionRoot ? cachedSemiBoldTypeface : cachedTypeface;
				Brush textBrush = isSelected
					? brushes.TextPrimary
					: (node.IsLoading ? brushes.TextMuted : (isSectionRoot ? brushes.TextSecondary : brushes.TextPrimary));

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
					MaxTextHeight = RowHeight,
					MaxLineCount = 1,
					Trimming = TextTrimming.CharacterEllipsis,
				};

				double textY = y + ((RowHeight - ft.Height) * 0.5);
				dc.DrawText(ft, new Point(x, textY));
			}
		}
	}

	protected override void OnMouseMove(MouseEventArgs e) {
		base.OnMouseMove(e);
		Point pos = e.GetPosition(this);
		int idx = HitTestRowIndex(pos.Y);
		if (idx != hoverIndex) {
			hoverIndex = idx;
			ToolTip = idx >= 0 && Controller is not null && idx < Controller.VisibleNodes.Count
				? Controller.VisibleNodes[idx].Location.AddressText
				: null;
			InvalidateVisual();
		}
	}

	protected override void OnMouseLeave(MouseEventArgs e) {
		base.OnMouseLeave(e);
		if (hoverIndex != -1) {
			hoverIndex = -1;
			InvalidateVisual();
		}
	}

	protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) {
		base.OnMouseLeftButtonDown(e);
		_ = Focus();

		FolderTreeController? ctrl = Controller;
		if (ctrl is null) {
			return;
		}

		Point pos = e.GetPosition(this);
		int idx = HitTestRowIndex(pos.Y);
		if (idx < 0 || idx >= ctrl.VisibleNodes.Count) {
			return;
		}

		FolderTreeNode node = ctrl.VisibleNodes[idx];
		double chevronLeft = BaseLeftPadding + (node.Depth * IndentStep);
		double chevronRight = chevronLeft + ChevronSlotWidth;

		// 点击展开箭头槽位：仅展开/折叠，不强制切走主列表
		if (node.CanExpand && pos.X >= chevronLeft - 2.0 && pos.X <= chevronRight + 2.0) {
			_ = ctrl.ToggleExpandAsync(node);
			e.Handled = true;
			return;
		}

		// 双击节点：切换展开/折叠
		if (e.ClickCount == 2 && node.CanExpand) {
			_ = ctrl.ToggleExpandAsync(node);
			e.Handled = true;
			return;
		}

		// 单击“快速访问”分区标题头：切换折叠展开
		if (node.Kind == FolderTreeNodeKind.QuickAccessRoot) {
			_ = ctrl.ToggleExpandAsync(node);
			e.Handled = true;
			return;
		}

		ctrl.SelectNode(node, scrollIntoView: false);
		NavigateRequested?.Invoke(node.Location);
		e.Handled = true;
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
			if (node.Kind != FolderTreeNodeKind.QuickAccessRoot) {
				OpenInNewTabRequested?.Invoke(node.Location);
				e.Handled = true;
			}
		}
	}

	protected override void OnMouseRightButtonUp(MouseButtonEventArgs e) {
		base.OnMouseRightButtonUp(e);
		_ = Focus();

		FolderTreeController? ctrl = Controller;
		if (ctrl is null) {
			return;
		}

		Point pos = e.GetPosition(this);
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

		bool shiftHeld = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
		NodeContextMenuRequested?.Invoke(new TreeContextMenuRequest(
			Node: hitNode,
			LocalPoint: pos,
			ScreenPixelPoint: screenPixels,
			PreferNativeShellMenu: shiftHeld
		));
		e.Handled = true;
	}

	protected override void OnManipulationStarting(ManipulationStartingEventArgs e) {
		e.ManipulationContainer = this;
		e.Mode = ManipulationModes.TranslateY;
		e.Handled = true;
	}

	protected override void OnManipulationDelta(ManipulationDeltaEventArgs e) {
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

		switch (e.Key) {
			case Key.Down: {
				int next = curIdx < 0 ? 0 : Math.Min(nodes.Count - 1, curIdx + 1);
				ctrl.SelectNode(nodes[next], scrollIntoView: true);
				e.Handled = true;
				break;
			}
			case Key.Up: {
				int prev = curIdx <= 0 ? 0 : curIdx - 1;
				ctrl.SelectNode(nodes[prev], scrollIntoView: true);
				e.Handled = true;
				break;
			}
			case Key.Right: {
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
				if (curIdx >= 0) {
					FolderTreeNode cur = nodes[curIdx];
					if (cur.Kind == FolderTreeNodeKind.QuickAccessRoot) {
						_ = ctrl.ToggleExpandAsync(cur);
					} else {
						NavigateRequested?.Invoke(cur.Location);
					}
					e.Handled = true;
				}
				break;
			}
		}
	}

	public int HitTestRowIndex(double localY) {
		FolderTreeController? ctrl = Controller;
		if (ctrl is null || localY < 0 || localY > RenderSize.Height) {
			return -1;
		}
		int idx = (int)Math.Floor((localY + verticalOffset) / RowHeight);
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
		FolderTreeController? ctrl = Controller;
		int idx = HitTestRowIndex(e.GetPosition(this).Y);
		string? targetDir = (ctrl is not null && idx >= 0 && idx < ctrl.VisibleNodes.Count && ctrl.VisibleNodes[idx].Location.Kind == LocationKind.LocalPath)
			? ctrl.VisibleNodes[idx].Location.Path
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
		FolderTreeController? ctrl = Controller;
		int idx = HitTestRowIndex(e.GetPosition(this).Y);
		FolderTreeNode? hitNode = (ctrl is not null && idx >= 0 && idx < ctrl.VisibleNodes.Count)
			? ctrl.VisibleNodes[idx]
			: null;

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
		if (nextDropIdx != dropTargetIndex) {
			dropTargetIndex = nextDropIdx;
			InvalidateVisual();
		}

		e.Effects = resolved;
		e.Handled = true;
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
		if (dragHoverExpandTimer is not null) {
			dragHoverExpandTimer.Stop();
		}
	}

	private void ClearTreeDropTarget() {
		StopDragHoverExpandTimer();
		if (dropTargetIndex != -1) {
			dropTargetIndex = -1;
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
		paletteBrushes = new TreePaletteBrushes(p, sidebarBg);
		return paletteBrushes;
	}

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

	public double HorizontalOffset => horizontalOffset;

	public double VerticalOffset => verticalOffset;

	public ScrollViewer? ScrollOwner {
		get => scrollOwner;
		set => scrollOwner = value;
	}

	public void LineUp() => SetVerticalOffset(verticalOffset - RowHeight);

	public void LineDown() => SetVerticalOffset(verticalOffset + RowHeight);

	public void LineLeft() => SetHorizontalOffset(horizontalOffset - 16.0);

	public void LineRight() => SetHorizontalOffset(horizontalOffset + 16.0);

	public void PageUp() => SetVerticalOffset(verticalOffset - Math.Max(RowHeight, viewport.Height - RowHeight));

	public void PageDown() => SetVerticalOffset(verticalOffset + Math.Max(RowHeight, viewport.Height - RowHeight));

	public void PageLeft() => SetHorizontalOffset(horizontalOffset - viewport.Width);

	public void PageRight() => SetHorizontalOffset(horizontalOffset + viewport.Width);

	public void MouseWheelUp() => SetVerticalOffset(verticalOffset - (RowHeight * 3.0));

	public void MouseWheelDown() => SetVerticalOffset(verticalOffset + (RowHeight * 3.0));

	public void MouseWheelLeft() => SetHorizontalOffset(horizontalOffset - 48.0);

	public void MouseWheelRight() => SetHorizontalOffset(horizontalOffset + 48.0);

	public void SetHorizontalOffset(double offset) {
		double max = Math.Max(0.0, extent.Width - viewport.Width);
		double clamped = Math.Clamp(double.IsNaN(offset) ? 0.0 : offset, 0.0, max);
		if (Math.Abs(clamped - horizontalOffset) > 0.01) {
			horizontalOffset = clamped;
			scrollOwner?.InvalidateScrollInfo();
			InvalidateVisual();
		}
	}

	public void SetVerticalOffset(double offset) {
		double max = Math.Max(0.0, extent.Height - viewport.Height);
		double clamped = Math.Clamp(double.IsNaN(offset) ? 0.0 : offset, 0.0, max);
		if (Math.Abs(clamped - verticalOffset) > 0.01) {
			verticalOffset = clamped;
			scrollOwner?.InvalidateScrollInfo();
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
		public Pen GuideLinePen { get; }
		public Pen ActiveBranchPen { get; }
		public Pen DropTargetPen { get; }

		public TreePaletteBrushes(ExplorerPalette p, Color sidebarColor) {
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

			GuideLinePen = new Pen(CreateFrozen(p.GridBorder), 1.0);
			GuideLinePen.Freeze();

			Color activeGuideColor = Color.FromArgb(150, p.Accent.R, p.Accent.G, p.Accent.B);
			ActiveBranchPen = new Pen(CreateFrozen(activeGuideColor), 1.0);
			ActiveBranchPen.Freeze();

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
