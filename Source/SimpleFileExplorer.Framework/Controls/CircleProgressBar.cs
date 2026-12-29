using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace SimpleFileExplorer.Framework.Controls;

/// <summary>
/// 轻量零依赖圆形进度环控件（参考 HandyControl CircleProgressBar 视觉风格）：
/// 1. 支持不确定旋转加载态（<see cref="IsIndeterminate"/>）与确定百分比圆弧态（<see cref="Value"/>）；
/// 2. 严格遵循 <c>IsIndeterminate &amp;&amp; IsVisible &amp;&amp; IsLoaded</c> 三重门控，任一条件为 false 立即彻底清除 RotateTransform 动画时钟，零 TimeManager 泄漏；
/// 3. 仅动画化合成层 <see cref="RotateTransform.AngleProperty"/>，不触碰 RenderTransformOrigin，零 UpdateLayout 开销。
/// </summary>
public sealed class CircleProgressBar : FrameworkElement {
	private static readonly Duration SpinDuration = new(TimeSpan.FromMilliseconds(950));
	private const double IndeterminateSweepDegrees = 104.0;

	public static readonly DependencyProperty IsIndeterminateProperty = DependencyProperty.Register(
		nameof(IsIndeterminate),
		typeof(bool),
		typeof(CircleProgressBar),
		new FrameworkPropertyMetadata(false, OnVisualOrAnimationStateChanged)
	);

	public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
		nameof(Value),
		typeof(double),
		typeof(CircleProgressBar),
		new FrameworkPropertyMetadata(0.0, OnGeometryPropertyChanged)
	);

	public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
		nameof(Minimum),
		typeof(double),
		typeof(CircleProgressBar),
		new FrameworkPropertyMetadata(0.0, OnGeometryPropertyChanged)
	);

	public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
		nameof(Maximum),
		typeof(double),
		typeof(CircleProgressBar),
		new FrameworkPropertyMetadata(100.0, OnGeometryPropertyChanged)
	);

	public static readonly DependencyProperty ArcThicknessProperty = DependencyProperty.Register(
		nameof(ArcThickness),
		typeof(double),
		typeof(CircleProgressBar),
		new FrameworkPropertyMetadata(2.0, OnGeometryPropertyChanged)
	);

	public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(
		nameof(Foreground),
		typeof(Brush),
		typeof(CircleProgressBar),
		new FrameworkPropertyMetadata(Brushes.DodgerBlue, OnBrushPropertyChanged)
	);

	public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
		nameof(TrackBrush),
		typeof(Brush),
		typeof(CircleProgressBar),
		new FrameworkPropertyMetadata(null, OnBrushPropertyChanged)
	);

	private readonly Grid rootGrid;
	private readonly Path trackPath;
	private readonly Path arcPath;
	private readonly RotateTransform arcRotateTransform;
	private bool isSpinning;

	public bool IsIndeterminate {
		get => (bool)GetValue(IsIndeterminateProperty);
		set => SetValue(IsIndeterminateProperty, value);
	}

	public double Value {
		get => (double)GetValue(ValueProperty);
		set => SetValue(ValueProperty, value);
	}

	public double Minimum {
		get => (double)GetValue(MinimumProperty);
		set => SetValue(MinimumProperty, value);
	}

	public double Maximum {
		get => (double)GetValue(MaximumProperty);
		set => SetValue(MaximumProperty, value);
	}

	public double ArcThickness {
		get => (double)GetValue(ArcThicknessProperty);
		set => SetValue(ArcThicknessProperty, value);
	}

	public Brush Foreground {
		get => (Brush)GetValue(ForegroundProperty);
		set => SetValue(ForegroundProperty, value);
	}

	public Brush? TrackBrush {
		get => (Brush?)GetValue(TrackBrushProperty);
		set => SetValue(TrackBrushProperty, value);
	}

	public bool IsSpinningActive => isSpinning;

	public CircleProgressBar() {
		IsHitTestVisible = false;
		Focusable = false;
		SnapsToDevicePixels = false;

		arcRotateTransform = new RotateTransform(0.0);
		trackPath = new Path {
			Fill = null,
			StrokeThickness = ArcThickness,
			Opacity = 0.22,
			IsHitTestVisible = false,
		};
		arcPath = new Path {
			Fill = null,
			StrokeThickness = ArcThickness,
			StrokeStartLineCap = PenLineCap.Round,
			StrokeEndLineCap = PenLineCap.Round,
			RenderTransform = arcRotateTransform,
			IsHitTestVisible = false,
		};

		rootGrid = new Grid {
			IsHitTestVisible = false,
		};
		_ = rootGrid.Children.Add(trackPath);
		_ = rootGrid.Children.Add(arcPath);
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
		double fallback = double.IsNaN(Width) ? 16.0 : Width;
		double targetW = double.IsInfinity(availableSize.Width) ? fallback : availableSize.Width;
		double targetH = double.IsInfinity(availableSize.Height) ? fallback : availableSize.Height;
		double size = Math.Max(0.0, Math.Min(targetW, targetH));
		rootGrid.Measure(new Size(size, size));
		return new Size(size, size);
	}

	protected override Size ArrangeOverride(Size finalSize) {
		double size = Math.Max(0.0, Math.Min(finalSize.Width, finalSize.Height));
		double ox = (finalSize.Width - size) * 0.5;
		double oy = (finalSize.Height - size) * 0.5;
		rootGrid.Arrange(new Rect(ox, oy, size, size));
		RebuildGeometry(size);
		SyncSpinAnimation();
		return finalSize;
	}

	private static void OnVisualOrAnimationStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is CircleProgressBar bar) {
			bar.RebuildGeometry(bar.GetCurrentSize());
			bar.SyncSpinAnimation();
		}
	}

	private static void OnGeometryPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is CircleProgressBar bar) {
			bar.RebuildGeometry(bar.GetCurrentSize());
		}
	}

	private static void OnBrushPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is CircleProgressBar bar) {
			bar.ApplyBrushes();
		}
	}

	private void OnLoaded(object sender, RoutedEventArgs e) {
		RebuildGeometry(GetCurrentSize());
		SyncSpinAnimation();
	}

	private void OnUnloaded(object sender, RoutedEventArgs e) {
		StopSpinAnimation();
	}

	private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) {
		SyncSpinAnimation();
	}

	private void OnSizeChanged(object sender, SizeChangedEventArgs e) {
		RebuildGeometry(GetCurrentSize());
	}

	private double GetCurrentSize() {
		return Math.Max(0.0, Math.Min(ActualWidth, ActualHeight));
	}

	private void ApplyBrushes() {
		Brush fg = Foreground ?? Brushes.DodgerBlue;
		arcPath.Stroke = fg;

		Brush? customTrack = TrackBrush;
		if (customTrack is not null) {
			trackPath.Stroke = customTrack;
			trackPath.Opacity = 1.0;
		} else {
			trackPath.Stroke = fg;
			trackPath.Opacity = 0.22;
		}
	}

	private void RebuildGeometry(double size) {
		double thickness = Math.Max(1.0, ArcThickness);
		trackPath.StrokeThickness = thickness;
		arcPath.StrokeThickness = thickness;

		if (size <= thickness + 1.0) {
			trackPath.Data = null;
			arcPath.Data = null;
			return;
		}

		double center = size * 0.5;
		double radius = (size - thickness) * 0.5;
		arcRotateTransform.CenterX = center;
		arcRotateTransform.CenterY = center;

		EllipseGeometry trackGeo = new(new Point(center, center), radius, radius);
		trackGeo.Freeze();
		trackPath.Data = trackGeo;

		if (IsIndeterminate) {
			arcPath.Data = BuildArcGeometry(center, radius, -90.0, IndeterminateSweepDegrees);
			return;
		}

		double range = Maximum - Minimum;
		double ratio = range > 0.0 ? Math.Clamp((Value - Minimum) / range, 0.0, 1.0) : 0.0;
		if (ratio <= 0.001) {
			arcPath.Data = null;
		} else if (ratio >= 0.999) {
			EllipseGeometry fullGeo = new(new Point(center, center), radius, radius);
			fullGeo.Freeze();
			arcPath.Data = fullGeo;
		} else {
			arcPath.Data = BuildArcGeometry(center, radius, -90.0, ratio * 360.0);
		}
	}

	private static Geometry BuildArcGeometry(double center, double radius, double startAngleDeg, double sweepAngleDeg) {
		double startRad = startAngleDeg * (Math.PI / 180.0);
		double endRad = (startAngleDeg + sweepAngleDeg) * (Math.PI / 180.0);

		Point startPoint = new(center + (Math.Cos(startRad) * radius), center + (Math.Sin(startRad) * radius));
		Point endPoint = new(center + (Math.Cos(endRad) * radius), center + (Math.Sin(endRad) * radius));
		bool isLargeArc = sweepAngleDeg > 180.0;

		StreamGeometry geo = new();
		using (StreamGeometryContext ctx = geo.Open()) {
			ctx.BeginFigure(startPoint, isFilled: false, isClosed: false);
			ctx.ArcTo(
				endPoint,
				new Size(radius, radius),
				rotationAngle: 0.0,
				isLargeArc: isLargeArc,
				sweepDirection: SweepDirection.Clockwise,
				isStroked: true,
				isSmoothJoin: false
			);
		}
		geo.Freeze();
		return geo;
	}

	private void SyncSpinAnimation() {
		bool shouldSpin = IsIndeterminate && IsVisible && IsLoaded;
		if (shouldSpin) {
			if (!isSpinning) {
				DoubleAnimation anim = new(0.0, 360.0, SpinDuration) {
					RepeatBehavior = RepeatBehavior.Forever,
				};
				arcRotateTransform.BeginAnimation(RotateTransform.AngleProperty, anim, HandoffBehavior.SnapshotAndReplace);
				isSpinning = true;
			}
		} else {
			StopSpinAnimation();
		}
	}

	private void StopSpinAnimation() {
		if (!isSpinning && Math.Abs(arcRotateTransform.Angle) < 0.001) {
			return;
		}
		arcRotateTransform.BeginAnimation(RotateTransform.AngleProperty, null);
		arcRotateTransform.Angle = 0.0;
		isSpinning = false;
	}
}
