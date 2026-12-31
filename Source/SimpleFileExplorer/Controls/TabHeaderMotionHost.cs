using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace SimpleFileExplorer.Controls;

/// <summary>
/// 标签页标题头动效宿主（零文字挤压宽度动画 + 拖拽排序邻近让位平移 + 源标签半透明虚化）：
/// 1. 测量阶段按 <see cref="WidthFactor"/> 缩放占位宽度、排列阶段保持子卡片自然完整尺寸并裁切，支持新建与关闭的三种动效风格；
/// 2. 独立维护拖拽排序时的邻近让位（<c>±3 DIP</c>）与源卡片虚化态，动画结束主动清零时钟杜绝常驻时间轴开销。
/// </summary>
public sealed class TabHeaderMotionHost : Decorator {
	public static readonly DependencyProperty WidthFactorProperty = DependencyProperty.Register(
		nameof(WidthFactor),
		typeof(double),
		typeof(TabHeaderMotionHost),
		new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsMeasure, OnWidthFactorChanged)
	);

	private readonly ScaleTransform scaleTransform = new(1.0, 1.0);
	private readonly TranslateTransform motionTranslate = new(0.0, 0.0);
	private readonly TranslateTransform partTranslate = new(0.0, 0.0);

	private bool isEnterAnimating;
	private bool isExitAnimating;
	private double currentPartOffsetX;
	private Action? pendingExitCallback;

	public double WidthFactor {
		get => (double)GetValue(WidthFactorProperty);
		set => SetValue(WidthFactorProperty, value);
	}

	public TabHeaderMotionHost() {
		TransformGroup group = new();
		group.Children.Add(scaleTransform);
		group.Children.Add(motionTranslate);
		group.Children.Add(partTranslate);
		RenderTransform = group;
		RenderTransformOrigin = new Point(0.0, 1.0);

		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
		SizeChanged += OnSizeChanged;
	}

	private static void OnWidthFactorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is TabHeaderMotionHost host) {
			double wf = (double)e.NewValue;
			host.ClipToBounds = wf < 0.999;
		}
	}

	private void OnLoaded(object sender, RoutedEventArgs e) {
		if (DataContext is ExplorerTabViewModel tab && tab.ConsumeEnterAnimation()) {
			PlayEnterAnimation(AppSettingsService.Instance.Model.TabAnimationStyle);
		}
	}

	private void OnUnloaded(object sender, RoutedEventArgs e) => CompletePendingExitImmediately();

	private void OnSizeChanged(object sender, SizeChangedEventArgs e) {
		if (isEnterAnimating && e.WidthChanged && DataContext is ExplorerTabViewModel { IsActive: true }) {
			BringIntoView();
		}
	}

	protected override Size MeasureOverride(Size availableSize) {
		UIElement? child = Child;
		if (child is null) {
			return Size.Empty;
		}
		child.Measure(availableSize);
		double factor = Math.Clamp(WidthFactor, 0.0, 1.0);
		return new Size(Math.Max(0.0, child.DesiredSize.Width * factor), child.DesiredSize.Height);
	}

	protected override Size ArrangeOverride(Size finalSize) {
		UIElement? child = Child;
		if (child is null) {
			return finalSize;
		}
		double arrangeW = Math.Max(finalSize.Width, child.DesiredSize.Width);
		child.Arrange(new Rect(0.0, 0.0, arrangeW, finalSize.Height));
		return finalSize;
	}

	public void PlayEnterAnimation(TabAnimationStyle style) {
		if (isExitAnimating) {
			return;
		}

		ClearMotionClocks();
		if (style == TabAnimationStyle.None) {
			ResetToRestState();
			return;
		}

		isEnterAnimating = true;
		switch (style) {
			case TabAnimationStyle.FluentRise: {
				Duration dur = new(TimeSpan.FromMilliseconds(195));
				QuarticEase ease = new() { EasingMode = EasingMode.EaseOut };
				StartWidthAnimation(0.0, 1.0, dur, ease);
				StartOpacityAnimation(0.0, 1.0, new Duration(TimeSpan.FromMilliseconds(150)));
				StartTranslateYAnimation(8.0, 0.0, dur, ease);
				break;
			}
			case TabAnimationStyle.SubtleSpring: {
				Duration dur = new(TimeSpan.FromMilliseconds(210));
				CubicEase widthEase = new() { EasingMode = EasingMode.EaseOut };
				BackEase springEase = new() { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 };
				StartWidthAnimation(0.0, 1.0, dur, widthEase);
				StartOpacityAnimation(0.0, 1.0, new Duration(TimeSpan.FromMilliseconds(140)));
				StartScaleAnimation(0.90, 1.0, dur, springEase);
				break;
			}
			default: {
				Duration dur = new(TimeSpan.FromMilliseconds(175));
				CubicEase ease = new() { EasingMode = EasingMode.EaseOut };
				StartWidthAnimation(0.0, 1.0, dur, ease);
				StartOpacityAnimation(0.0, 1.0, new Duration(TimeSpan.FromMilliseconds(140)));
				break;
			}
		}
	}

	public void PlayExitAnimation(TabAnimationStyle style, Action onCompleted) {
		if (isExitAnimating) {
			return;
		}

		isExitAnimating = true;
		IsHitTestVisible = false;
		pendingExitCallback = onCompleted;
		SetDragPartOffset(0.0, animate: false);

		if (style == TabAnimationStyle.None || !IsLoaded || ActualWidth <= 1.0) {
			CompletePendingExitImmediately();
			return;
		}

		ClearMotionClocks();
		double startWidthFactor = Math.Clamp(WidthFactor, 0.05, 1.0);
		double startOpacity = Math.Clamp(Opacity, 0.05, 1.0);

		Duration dur;
		IEasingFunction ease;
		switch (style) {
			case TabAnimationStyle.FluentRise:
				dur = new Duration(TimeSpan.FromMilliseconds(160));
				ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
				StartTranslateYAnimation(0.0, 6.0, dur, ease, keepEndValue: true);
				break;
			case TabAnimationStyle.SubtleSpring:
				dur = new Duration(TimeSpan.FromMilliseconds(145));
				ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
				StartScaleAnimation(1.0, 0.88, dur, ease, keepEndValue: true);
				break;
			default:
				dur = new Duration(TimeSpan.FromMilliseconds(150));
				ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
				break;
		}

		DoubleAnimation widthAnim = new(startWidthFactor, 0.0, dur) {
			EasingFunction = ease,
			FillBehavior = FillBehavior.HoldEnd,
		};
		widthAnim.Completed += (_, _) => CompletePendingExitImmediately();

		DoubleAnimation opacityAnim = new(startOpacity, 0.0, new Duration(TimeSpan.FromMilliseconds(Math.Max(90.0, dur.TimeSpan.TotalMilliseconds * 0.82)))) {
			EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
			FillBehavior = FillBehavior.HoldEnd,
		};

		BeginAnimation(WidthFactorProperty, widthAnim);
		BeginAnimation(OpacityProperty, opacityAnim);
	}

	public void SetDragPartOffset(double offsetX, bool animate) {
		if (Math.Abs(currentPartOffsetX - offsetX) < 0.05) {
			return;
		}
		currentPartOffsetX = offsetX;

		if (!animate || !IsLoaded) {
			partTranslate.BeginAnimation(TranslateTransform.XProperty, null);
			partTranslate.X = offsetX;
			return;
		}

		DoubleAnimation anim = new(offsetX, new Duration(TimeSpan.FromMilliseconds(110))) {
			EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
			FillBehavior = FillBehavior.Stop,
		};
		partTranslate.X = offsetX;
		partTranslate.BeginAnimation(TranslateTransform.XProperty, anim);
	}

	public void SetDragGhostState(bool isGhost) {
		if (isExitAnimating) {
			return;
		}
		double target = isGhost ? 0.45 : 1.0;
		BeginAnimation(OpacityProperty, null);
		Opacity = target;
	}

	private void CompletePendingExitImmediately() {
		Action? cb = pendingExitCallback;
		pendingExitCallback = null;
		cb?.Invoke();
	}

	private void ClearMotionClocks() {
		isEnterAnimating = false;
		BeginAnimation(WidthFactorProperty, null);
		BeginAnimation(OpacityProperty, null);
		motionTranslate.BeginAnimation(TranslateTransform.YProperty, null);
		scaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
		scaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
	}

	private void ResetToRestState() {
		WidthFactor = 1.0;
		Opacity = 1.0;
		motionTranslate.Y = 0.0;
		scaleTransform.ScaleX = 1.0;
		scaleTransform.ScaleY = 1.0;
		ClipToBounds = false;
	}

	private void StartWidthAnimation(double from, double to, Duration duration, IEasingFunction ease) {
		WidthFactor = to;
		DoubleAnimation anim = new(from, to, duration) {
			EasingFunction = ease,
			FillBehavior = FillBehavior.Stop,
		};
		anim.Completed += (_, _) => {
			bool wasEnter = isEnterAnimating;
			isEnterAnimating = false;
			ClipToBounds = WidthFactor < 0.999;
			if (wasEnter && IsLoaded && DataContext is ExplorerTabViewModel { IsActive: true }) {
				BringIntoView();
			}
		};
		BeginAnimation(WidthFactorProperty, anim);
	}

	private void StartOpacityAnimation(double from, double to, Duration duration) {
		Opacity = to;
		DoubleAnimation anim = new(from, to, duration) {
			EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
			FillBehavior = FillBehavior.Stop,
		};
		BeginAnimation(OpacityProperty, anim);
	}

	private void StartTranslateYAnimation(double from, double to, Duration duration, IEasingFunction ease, bool keepEndValue = false) {
		motionTranslate.Y = to;
		DoubleAnimation anim = new(from, to, duration) {
			EasingFunction = ease,
			FillBehavior = keepEndValue ? FillBehavior.HoldEnd : FillBehavior.Stop,
		};
		motionTranslate.BeginAnimation(TranslateTransform.YProperty, anim);
	}

	private void StartScaleAnimation(double from, double to, Duration duration, IEasingFunction ease, bool keepEndValue = false) {
		scaleTransform.ScaleX = to;
		scaleTransform.ScaleY = to;
		DoubleAnimation anim = new(from, to, duration) {
			EasingFunction = ease,
			FillBehavior = keepEndValue ? FillBehavior.HoldEnd : FillBehavior.Stop,
		};
		scaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
		scaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
	}
}
