using SimpleFileExplorer.Framework.Services;
using System;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace SimpleFileExplorer.Controls;

/// <summary>
/// 标签页拖拽排序插入槽位纯算法辅助器（与 UI 解耦，支持精确单元测试）。
/// </summary>
public static class TabReorderDropMath {
	/// <summary>
	/// 根据指针在标签条中的水平坐标与各标签的 <c>(Left, Width)</c> 几何区间，计算插入缝隙索引（<c>0..tabBounds.Length</c>）。
	/// </summary>
	public static int ComputeInsertionSlot(double pointerX, ReadOnlySpan<(double Left, double Width)> tabBounds) {
		for (int i = 0; i < tabBounds.Length; i++) {
			double midX = tabBounds[i].Left + (tabBounds[i].Width * 0.5);
			if (pointerX < midX) {
				return i;
			}
		}
		return tabBounds.Length;
	}

	/// <summary>
	/// 判断把 <paramref name="fromIndex"/> 落入 <paramref name="insertSlot"/> 是否会产生实际顺序变化。
	/// </summary>
	public static bool IsEffectiveMove(int fromIndex, int insertSlot, int tabCount) {
		if (tabCount <= 1 || (uint)fromIndex >= (uint)tabCount || insertSlot < 0 || insertSlot > tabCount) {
			return false;
		}
		return insertSlot != fromIndex && insertSlot != fromIndex + 1;
	}

	/// <summary>
	/// 将插入缝隙索引（<c>0..tabCount</c>）转换为 <c>ObservableCollection.Move(fromIndex, targetIndex)</c> 所需的最终目标索引。
	/// </summary>
	public static int ComputeFinalTargetIndex(int fromIndex, int insertSlot, int tabCount) {
		if (tabCount <= 0) {
			return 0;
		}
		int clampedSlot = Math.Clamp(insertSlot, 0, tabCount);
		int rawTarget = clampedSlot > fromIndex ? clampedSlot - 1 : clampedSlot;
		return Math.Clamp(rawTarget, 0, tabCount - 1);
	}
}

/// <summary>
/// 标签页拖拽排序「方案 B 胶囊圆点竖线」插入指示器装饰层：
/// 在 AdornerLayer 上绘制 2px 圆角主题强调色竖线 + 上下带背景描边的 6.8px 实心圆点 + 柔和光晕，
/// 随目标槽位平滑滑行，零布局抖动且严格裁切在标签滚动可视区内。
/// </summary>
internal sealed class TabDropInsertAdorner : Adorner {
	public static readonly DependencyProperty IndicatorXProperty = DependencyProperty.Register(
		nameof(IndicatorX),
		typeof(double),
		typeof(TabDropInsertAdorner),
		new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender)
	);

	private bool hasActivePosition;
	private double verticalTop = 4.0;
	private double verticalBottom = 34.0;
	private double clipLeft;
	private double clipRight = 4096.0;

	public double IndicatorX {
		get => (double)GetValue(IndicatorXProperty);
		set => SetValue(IndicatorXProperty, value);
	}

	public TabDropInsertAdorner(UIElement adornedElement) : base(adornedElement) {
		IsHitTestVisible = false;
		SnapsToDevicePixels = true;
	}

	public void UpdatePosition(double targetX, double topY, double bottomY, double visibleLeft, double visibleRight) {
		verticalTop = topY;
		verticalBottom = Math.Max(topY + 14.0, bottomY);
		clipLeft = visibleLeft;
		clipRight = Math.Max(visibleLeft + 16.0, visibleRight);

		if (!hasActivePosition) {
			hasActivePosition = true;
			BeginAnimation(IndicatorXProperty, null);
			IndicatorX = targetX;
			InvalidateVisual();
			return;
		}

		if (Math.Abs(IndicatorX - targetX) > 0.5) {
			DoubleAnimation slide = new(targetX, new Duration(TimeSpan.FromMilliseconds(85))) {
				EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
				FillBehavior = FillBehavior.Stop,
			};
			IndicatorX = targetX;
			BeginAnimation(IndicatorXProperty, slide);
		} else {
			InvalidateVisual();
		}
	}

	public void Reset() {
		hasActivePosition = false;
		BeginAnimation(IndicatorXProperty, null);
		InvalidateVisual();
	}

	protected override void OnRender(DrawingContext dc) {
		if (!hasActivePosition) {
			return;
		}

		ExplorerPalette palette = ThemeManager.Instance.Palette;
		bool isDark = ThemeManager.Instance.IsDark;
		Color accentColor = isDark ? Color.FromRgb(96, 165, 250) : palette.Accent;
		Color haloColor = AdornedElement is FrameworkElement fe && fe.TryFindResource("Brush.Surface.TabStrip") is SolidColorBrush tsBrush
			? tsBrush.Color
			: palette.HeaderBackground;

		SolidColorBrush accentBrush = new(accentColor);
		accentBrush.Freeze();

		SolidColorBrush glowBrush = new(Color.FromArgb((byte)(isDark ? 68 : 48), accentColor.R, accentColor.G, accentColor.B));
		glowBrush.Freeze();

		SolidColorBrush haloBrush = new(haloColor);
		haloBrush.Freeze();
		Pen haloPen = new(haloBrush, 1.3);
		haloPen.Freeze();

		double x = Math.Round(IndicatorX);
		double top = verticalTop;
		double bottom = verticalBottom;
		double barHeight = Math.Max(10.0, bottom - top - 8.0);

		Rect clipRect = new(clipLeft - 6.0, 0.0, Math.Max(16.0, (clipRight - clipLeft) + 12.0), Math.Max(bottom + 8.0, AdornedElement.RenderSize.Height + 8.0));
		dc.PushClip(new RectangleGeometry(clipRect));

		// 1. 柔和主题色纵向微光晕
		dc.DrawRoundedRectangle(glowBrush, null, new Rect(x - 3.0, top + 3.0, 6.0, Math.Max(10.0, bottom - top - 6.0)), 3.0, 3.0);

		// 2. 2px 清晰圆角竖线
		dc.DrawRoundedRectangle(accentBrush, null, new Rect(x - 1.0, top + 4.0, 2.0, barHeight), 1.0, 1.0);

		// 3. 上下两端带背景防糊描边的实心胶囊圆点（半径 3.4px）
		const double dotRadius = 3.4;
		dc.DrawEllipse(accentBrush, haloPen, new Point(x, top + 2.5), dotRadius, dotRadius);
		dc.DrawEllipse(accentBrush, haloPen, new Point(x, bottom - 2.5), dotRadius, dotRadius);

		dc.Pop();
	}
}
