using SimpleFileExplorer.Framework.Services;
using System;
using System.Windows;
using System.Windows.Media;

namespace SimpleFileExplorer.Controls;

/// <summary>
/// Git 提交拓扑树单行泳道图自绘控件：
/// 按 GitCommitGraphNodeLayout 绘制 8 色自适应分支直通线、三阶贝塞尔分叉/合流线与节点圆点。
/// </summary>
public sealed class GitGraphCellControl : FrameworkElement {
	public static readonly DependencyProperty LayoutProperty = DependencyProperty.Register(
		nameof(Layout),
		typeof(GitCommitGraphNodeLayout),
		typeof(GitGraphCellControl),
		new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.AffectsMeasure)
	);

	public static readonly DependencyProperty IsWorktreeNodeProperty = DependencyProperty.Register(
		nameof(IsWorktreeNode),
		typeof(bool),
		typeof(GitGraphCellControl),
		new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender)
	);

	private const double LaneSpacingDip = 12.0;
	private const double LeftMarginDip = 10.0;
	private const double RightMarginDip = 8.0;

	private static readonly Color[] DarkPalette = [
		Color.FromRgb(96, 165, 250),  // 蓝
		Color.FromRgb(52, 211, 153),  // 绿
		Color.FromRgb(251, 191, 36),  // 琥珀
		Color.FromRgb(192, 132, 252), // 紫
		Color.FromRgb(248, 113, 113), // 珊瑚红
		Color.FromRgb(45, 212, 191),  // 青
		Color.FromRgb(251, 146, 60),  // 橙
		Color.FromRgb(244, 114, 182), // 粉
	];

	private static readonly Color[] LightPalette = [
		Color.FromRgb(37, 99, 235),
		Color.FromRgb(5, 150, 105),
		Color.FromRgb(217, 119, 6),
		Color.FromRgb(124, 58, 237),
		Color.FromRgb(220, 38, 38),
		Color.FromRgb(13, 148, 136),
		Color.FromRgb(234, 88, 12),
		Color.FromRgb(219, 39, 119),
	];

	private static readonly Brush[] DarkBrushes = CreateFrozenBrushes(DarkPalette);
	private static readonly Brush[] LightBrushes = CreateFrozenBrushes(LightPalette);
	private static readonly Pen[] DarkPens = CreateFrozenPens(DarkBrushes, 1.8);
	private static readonly Pen[] LightPens = CreateFrozenPens(LightBrushes, 1.8);

	public GitCommitGraphNodeLayout? Layout {
		get => (GitCommitGraphNodeLayout?)GetValue(LayoutProperty);
		set => SetValue(LayoutProperty, value);
	}

	public bool IsWorktreeNode {
		get => (bool)GetValue(IsWorktreeNodeProperty);
		set => SetValue(IsWorktreeNodeProperty, value);
	}

	private static Brush[] CreateFrozenBrushes(Color[] colors) {
		Brush[] arr = new Brush[colors.Length];
		for (int i = 0; i < colors.Length; i++) {
			SolidColorBrush b = new(colors[i]);
			b.Freeze();
			arr[i] = b;
		}
		return arr;
	}

	private static Pen[] CreateFrozenPens(Brush[] brushes, double thickness) {
		Pen[] arr = new Pen[brushes.Length];
		for (int i = 0; i < brushes.Length; i++) {
			Pen p = new(brushes[i], thickness) {
				StartLineCap = PenLineCap.Round,
				EndLineCap = PenLineCap.Round,
				LineJoin = PenLineJoin.Round,
			};
			p.Freeze();
			arr[i] = p;
		}
		return arr;
	}

	private static double LaneX(int lane) => LeftMarginDip + (lane * LaneSpacingDip);

	protected override Size MeasureOverride(Size availableSize) {
		GitCommitGraphNodeLayout? layout = Layout;
		int lanes = Math.Max(1, Math.Min(layout?.TotalLaneCount ?? 1, 10));
		double w = LeftMarginDip + ((lanes - 1) * LaneSpacingDip) + RightMarginDip + 4.0;
		double h = double.IsFinite(availableSize.Height) && availableSize.Height > 0.0 ? availableSize.Height : 26.0;
		return new Size(Math.Max(24.0, w), h);
	}

	protected override void OnRender(DrawingContext dc) {
		double height = ActualHeight;
		if (height <= 1.0) {
			return;
		}

		bool isDark = ThemeManager.Instance.IsDark;
		Brush[] brushes = isDark ? DarkBrushes : LightBrushes;
		Pen[] pens = isDark ? DarkPens : LightPens;
		Brush surfaceBg = TryFindResource("Brush.Surface") as Brush ?? (isDark ? Brushes.Black : Brushes.White);

		double midY = height * 0.5;

		if (IsWorktreeNode) {
			double x = LaneX(0);
			Brush warnBrush = TryFindResource("Brush.Warning") as Brush ?? brushes[2];
			Pen dashPen = new(warnBrush, 1.8);
			dashPen.DashStyle = new DashStyle([2.5, 2.0], 0.0);
			dashPen.Freeze();
			dc.DrawLine(dashPen, new Point(x, midY), new Point(x, height));

			Pen ringPen = new(warnBrush, 1.8);
			ringPen.Freeze();
			dc.DrawEllipse(surfaceBg, ringPen, new Point(x, midY), 4.5, 4.5);
			return;
		}

		GitCommitGraphNodeLayout? layout = Layout;
		if (layout is null) {
			return;
		}

		// 1. 绘制连线
		foreach (GitGraphEdgeSegment edge in layout.Edges) {
			Pen pen = pens[Math.Abs(edge.ColorIndex) % pens.Length];
			double topX = LaneX(edge.TopLane);
			double centerX = LaneX(edge.CenterLane);
			double botX = LaneX(edge.BottomLane);

			if (edge.HasTop && edge.HasBottom && edge.TopLane == edge.BottomLane) {
				dc.DrawLine(pen, new Point(topX, 0.0), new Point(botX, height));
				continue;
			}

			if (edge.HasTop) {
				if (edge.TopLane == edge.CenterLane) {
					dc.DrawLine(pen, new Point(topX, 0.0), new Point(centerX, midY));
				} else {
					StreamGeometry g = new();
					using (StreamGeometryContext ctx = g.Open()) {
						ctx.BeginFigure(new Point(topX, 0.0), isFilled: false, isClosed: false);
						ctx.BezierTo(new Point(topX, midY * 0.55), new Point(centerX, midY * 0.45), new Point(centerX, midY), isStroked: true, isSmoothJoin: false);
					}
					g.Freeze();
					dc.DrawGeometry(null, pen, g);
				}
			}

			if (edge.HasBottom) {
				if (edge.CenterLane == edge.BottomLane) {
					dc.DrawLine(pen, new Point(centerX, midY), new Point(botX, height));
				} else {
					StreamGeometry g = new();
					using (StreamGeometryContext ctx = g.Open()) {
						ctx.BeginFigure(new Point(centerX, midY), isFilled: false, isClosed: false);
						ctx.BezierTo(new Point(centerX, midY + ((height - midY) * 0.55)), new Point(botX, midY + ((height - midY) * 0.45)), new Point(botX, height), isStroked: true, isSmoothJoin: false);
					}
					g.Freeze();
					dc.DrawGeometry(null, pen, g);
				}
			}
		}

		// 2. 绘制提交节点圆点
		double nodeX = LaneX(layout.NodeLane);
		Brush nodeBrush = brushes[Math.Abs(layout.NodeColorIndex) % brushes.Length];
		Pen nodePen = pens[Math.Abs(layout.NodeColorIndex) % pens.Length];
		if (layout.IsMergeCommit) {
			dc.DrawEllipse(surfaceBg, nodePen, new Point(nodeX, midY), 4.5, 4.5);
			dc.DrawEllipse(nodeBrush, null, new Point(nodeX, midY), 2.0, 2.0);
		} else {
			dc.DrawEllipse(nodeBrush, null, new Point(nodeX, midY), 3.6, 3.6);
		}
	}
}
