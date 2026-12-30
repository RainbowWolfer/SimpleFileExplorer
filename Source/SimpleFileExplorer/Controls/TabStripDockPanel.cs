using System;
using System.Windows;
using System.Windows.Controls;

namespace SimpleFileExplorer.Controls;

/// <summary>
/// 标签栏专用布局面板（约定 2 个子元素：[0] 标签横向滚动容器、[1] 右侧「+ / v」操作按钮组）：
/// - <see cref="DockTrailingToRight"/> 为 <c>true</c> 时，操作按钮固定停靠在最右侧；
/// - <see cref="DockTrailingToRight"/> 为 <c>false</c> 时，操作按钮紧跟最后一个标签页右侧，
///   且当标签页总宽超过可用空间时自动吸附右边缘不滚出视野。
/// </summary>
public sealed class TabStripDockPanel : Panel {
	public static readonly DependencyProperty DockTrailingToRightProperty = DependencyProperty.Register(
		nameof(DockTrailingToRight),
		typeof(bool),
		typeof(TabStripDockPanel),
		new FrameworkPropertyMetadata(
			true,
			FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange
		)
	);

	public static readonly DependencyProperty TrailingSpacingProperty = DependencyProperty.Register(
		nameof(TrailingSpacing),
		typeof(double),
		typeof(TabStripDockPanel),
		new FrameworkPropertyMetadata(
			4.0,
			FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange
		)
	);

	public bool DockTrailingToRight {
		get => (bool)GetValue(DockTrailingToRightProperty);
		set => SetValue(DockTrailingToRightProperty, value);
	}

	public double TrailingSpacing {
		get => (double)GetValue(TrailingSpacingProperty);
		set => SetValue(TrailingSpacingProperty, value);
	}

	private (UIElement Scroller, UIElement Trailing) ResolveChildPair() {
		UIElement first = InternalChildren[0];
		UIElement second = InternalChildren[1];
		if (first is ScrollViewer) {
			return (first, second);
		}
		if (second is ScrollViewer) {
			return (second, first);
		}
		return (first, second);
	}

	protected override Size MeasureOverride(Size availableSize) {
		if (InternalChildren.Count == 0) {
			return Size.Empty;
		}

		if (InternalChildren.Count == 1) {
			UIElement only = InternalChildren[0];
			only.Measure(availableSize);
			return only.DesiredSize;
		}

		(UIElement scroller, UIElement trailing) = ResolveChildPair();
		double spacing = Math.Max(0.0, TrailingSpacing);

		trailing.Measure(availableSize);
		double trailingW = trailing.DesiredSize.Width;

		double availTabsW = double.IsInfinity(availableSize.Width)
			? double.PositiveInfinity
			: Math.Max(0.0, availableSize.Width - trailingW - spacing);
		scroller.Measure(new Size(availTabsW, availableSize.Height));

		double desiredH = Math.Max(scroller.DesiredSize.Height, trailing.DesiredSize.Height);
		double desiredW = double.IsInfinity(availableSize.Width)
			? scroller.DesiredSize.Width + spacing + trailingW
			: availableSize.Width;

		return new Size(
			desiredW,
			double.IsInfinity(availableSize.Height) ? desiredH : availableSize.Height
		);
	}

	protected override Size ArrangeOverride(Size finalSize) {
		if (InternalChildren.Count == 0) {
			return finalSize;
		}

		if (InternalChildren.Count == 1) {
			InternalChildren[0].Arrange(new Rect(0.0, 0.0, finalSize.Width, finalSize.Height));
			return finalSize;
		}

		(UIElement scroller, UIElement trailing) = ResolveChildPair();
		double spacing = Math.Max(0.0, TrailingSpacing);
		double trailingW = Math.Min(trailing.DesiredSize.Width, finalSize.Width);
		double maxTabsW = Math.Max(0.0, finalSize.Width - trailingW - spacing);

		if (DockTrailingToRight) {
			scroller.Arrange(new Rect(0.0, 0.0, maxTabsW, finalSize.Height));
			double trailingX = Math.Max(0.0, finalSize.Width - trailingW);
			trailing.Arrange(new Rect(trailingX, 0.0, trailingW, finalSize.Height));
		} else {
			double actualTabsW = Math.Min(scroller.DesiredSize.Width, maxTabsW);
			scroller.Arrange(new Rect(0.0, 0.0, actualTabsW, finalSize.Height));
			double trailingX = Math.Min(actualTabsW + spacing, Math.Max(0.0, finalSize.Width - trailingW));
			trailing.Arrange(new Rect(trailingX, 0.0, trailingW, finalSize.Height));
		}

		return finalSize;
	}
}
