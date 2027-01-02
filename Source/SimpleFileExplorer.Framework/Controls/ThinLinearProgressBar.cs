using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace SimpleFileExplorer.Framework.Controls;

/// <summary>
/// 轻量零泄漏 2px 水平不确定进度条控件（用于工具栏底边等不顶动布局的异步等待反馈）：
/// 1. 严格遵循 <c>IsIndeterminate &amp;&amp; IsVisible &amp;&amp; IsLoaded</c> 三重门控，任一条件为 false 立即彻底清除 TranslateTransform 动画时钟，零 TimeManager 泄漏；
/// 2. 仅动画化合成层 <see cref="TranslateTransform.XProperty"/>，零 UpdateLayout 开销。
/// </summary>
public sealed class ThinLinearProgressBar : FrameworkElement {
	private static readonly Duration SlideDuration = new(TimeSpan.FromMilliseconds(1250));
	private const double IndicatorWidthRatio = 0.34;
	private const double MinIndicatorWidth = 36.0;

	public static readonly DependencyProperty IsIndeterminateProperty = DependencyProperty.Register(
		nameof(IsIndeterminate),
		typeof(bool),
		typeof(ThinLinearProgressBar),
		new FrameworkPropertyMetadata(false, OnVisualOrAnimationStateChanged)
	);

	public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(
		nameof(Foreground),
		typeof(Brush),
		typeof(ThinLinearProgressBar),
		new FrameworkPropertyMetadata(Brushes.DodgerBlue, OnBrushPropertyChanged)
	);

	public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
		nameof(TrackBrush),
		typeof(Brush),
		typeof(ThinLinearProgressBar),
		new FrameworkPropertyMetadata(null, OnBrushPropertyChanged)
	);

	private readonly Grid rootGrid;
	private readonly Border trackBorder;
	private readonly Border indicatorBorder;
	private readonly TranslateTransform slideTransform;

	public bool IsIndeterminate {
		get => (bool)GetValue(IsIndeterminateProperty);
		set => SetValue(IsIndeterminateProperty, value);
	}

	public Brush Foreground {
		get => (Brush)GetValue(ForegroundProperty);
		set => SetValue(ForegroundProperty, value);
	}

	public Brush? TrackBrush {
		get => (Brush?)GetValue(TrackBrushProperty);
		set => SetValue(TrackBrushProperty, value);
	}

	public bool IsSlidingActive { get; private set; }

	public ThinLinearProgressBar() {
		IsHitTestVisible = false;
		Focusable = false;
		ClipToBounds = true;
		SnapsToDevicePixels = true;

		slideTransform = new TranslateTransform(0.0, 0.0);
		trackBorder = new Border {
			Opacity = 0.18,
			IsHitTestVisible = false,
		};
		indicatorBorder = new Border {
			HorizontalAlignment = HorizontalAlignment.Left,
			CornerRadius = new CornerRadius(1.0),
			RenderTransform = slideTransform,
			IsHitTestVisible = false,
			Visibility = Visibility.Collapsed,
		};

		rootGrid = new Grid {
			ClipToBounds = true,
			IsHitTestVisible = false,
		};
		_ = rootGrid.Children.Add(trackBorder);
		_ = rootGrid.Children.Add(indicatorBorder);
		AddVisualChild(rootGrid);
		AddLogicalChild(rootGrid);

		ApplyBrushes();
		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
		IsVisibleChanged += OnIsVisibleChanged;
		SizeChanged += OnSizeChanged;
	}

	protected override int VisualChildrenCount => 1;

	protected override Visual GetVisualChild(int index) {
		if (index != 0) {
			throw new ArgumentOutOfRangeException(nameof(index));
		}
		return rootGrid;
	}

	protected override Size MeasureOverride(Size availableSize) {
		double w = double.IsInfinity(availableSize.Width) ? 120.0 : Math.Max(0.0, availableSize.Width);
		double h = double.IsInfinity(availableSize.Height) ? 2.0 : Math.Max(0.0, availableSize.Height);
		rootGrid.Measure(new Size(w, h));
		return new Size(w, h);
	}

	protected override Size ArrangeOverride(Size finalSize) {
		rootGrid.Arrange(new Rect(0.0, 0.0, finalSize.Width, finalSize.Height));
		UpdateIndicatorMetrics(finalSize.Width, finalSize.Height);
		SyncSlideAnimation();
		return finalSize;
	}

	private static void OnVisualOrAnimationStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is ThinLinearProgressBar bar) {
			bar.SyncSlideAnimation();
		}
	}

	private static void OnBrushPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is ThinLinearProgressBar bar) {
			bar.ApplyBrushes();
		}
	}

	private void OnLoaded(object sender, RoutedEventArgs e) {
		UpdateIndicatorMetrics(ActualWidth, ActualHeight);
		SyncSlideAnimation();
	}

	private void OnUnloaded(object sender, RoutedEventArgs e) => StopSlideAnimation();

	private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => SyncSlideAnimation();

	private void OnSizeChanged(object sender, SizeChangedEventArgs e) {
		UpdateIndicatorMetrics(ActualWidth, ActualHeight);
		if (IsSlidingActive) {
			RestartSlideAnimation();
		}
	}

	private void ApplyBrushes() {
		Brush fg = Foreground ?? Brushes.DodgerBlue;
		indicatorBorder.Background = fg;
		if (TrackBrush is Brush customTrack) {
			trackBorder.Background = customTrack;
			trackBorder.Opacity = 1.0;
		} else {
			trackBorder.Background = fg;
			trackBorder.Opacity = 0.18;
		}
	}

	private void UpdateIndicatorMetrics(double width, double height) {
		if (width <= 1.0 || height <= 0.0) {
			indicatorBorder.Width = 0.0;
			return;
		}
		double segWidth = Math.Min(width, Math.Max(MinIndicatorWidth, width * IndicatorWidthRatio));
		indicatorBorder.Width = segWidth;
		indicatorBorder.Height = height;
	}

	private void SyncSlideAnimation() {
		bool shouldSlide = IsIndeterminate && IsVisible && IsLoaded && ActualWidth > 1.0;
		if (shouldSlide) {
			trackBorder.Visibility = Visibility.Visible;
			indicatorBorder.Visibility = Visibility.Visible;
			if (!IsSlidingActive) {
				RestartSlideAnimation();
			}
		} else {
			trackBorder.Visibility = Visibility.Collapsed;
			indicatorBorder.Visibility = Visibility.Collapsed;
			if (IsSlidingActive) {
				StopSlideAnimation();
			}
		}
	}

	private void RestartSlideAnimation() {
		double width = ActualWidth;
		if (width <= 1.0) {
			return;
		}
		double segWidth = Math.Min(width, Math.Max(MinIndicatorWidth, width * IndicatorWidthRatio));
		indicatorBorder.Width = segWidth;
		DoubleAnimation anim = new(-segWidth, width, SlideDuration) {
			RepeatBehavior = RepeatBehavior.Forever,
			EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
		};
		slideTransform.BeginAnimation(TranslateTransform.XProperty, anim, HandoffBehavior.SnapshotAndReplace);
		IsSlidingActive = true;
	}

	private void StopSlideAnimation() {
		slideTransform.BeginAnimation(TranslateTransform.XProperty, null);
		slideTransform.X = 0.0;
		IsSlidingActive = false;
	}
}
