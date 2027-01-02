using RW.Icons;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using XamlAnimatedGif;

namespace SimpleFileExplorer.Controls;

public enum PreviewImageFitMode : byte {
	Custom = 0,
	FitWindow = 1,
	FitWidth = 2,
	ActualSize = 3,
}

/// <summary>
/// 预览面板专用高帧率图像与动图画布（融合 YiffBrowser PostDetail <c>ImageViewer</c> 统一坐标边界钳制 + 指数衰减鼠标中心平滑缩放 + <c>RW.XamlAnimatedGif</c> 零句柄动图播放）：
/// 解决传统 <c>Stretch="None"</c> 超出视口时的垂直裁剪偏移、72-DPI 虚胖及无边界拖丢问题，并在面板隐藏/卸载时零残留暂停动图与渲染帧钩子。
/// </summary>
internal sealed class PreviewImageViewer : Border {
	private const double ZoomPerNotch = 1.18;
	private const double MaxScaleOfOriginal = 16.0;
	private const double FitPadding = 16.0;
	private const double FitEpsilon = 0.015;
	private const double SmoothZoomDecayRate = 22.0;
	private const double DoubleTapMaxDelayMs = 350.0;
	private const double DoubleTapMaxHoldMs = 250.0;
	private const double DoubleTapMaxDistance = 28.0;
	private const double TapMoveThreshold = 10.0;

	private readonly Grid viewportGrid;
	private readonly Border imageHostBorder;
	private readonly Image imageElement;
	private readonly RotateTransform rotateTransform;
	private readonly ScaleTransform flipTransform;

	private BitmapSource? staticBitmap;
	private byte[]? animatedGifBytes;
	private MemoryStream? activeGifStream;
	private Animator? activeAnimator;
	private bool desiredGifPlaying = true;
	private bool wasUnloadedWithGif;

	private double naturalPixelWidth;
	private double naturalPixelHeight;
	private Thickness currentMargin;
	private int quarterTurns;
	private bool needsInitialFit = true;
	private Size lastViewportSize;

	private bool isDraggingPan;
	private Point dragStartMousePoint;
	private Thickness dragStartMargin;

	private bool isZoomAnimating;
	private double targetZoomScale = 1.0;
	private Point zoomAnchorPoint;
	private long lastZoomTickTimestamp;

	private readonly HashSet<int> activeTouchIds = [];
	private int? tapTouchId;
	private Point tapDownPoint;
	private long tapDownTimestamp;
	private bool tapExceededMove;
	private bool touchHadMultiContact;
	private long lastTapUpTimestamp;
	private Point lastTapUpPoint;

	public event Action? ViewportStateChanged;

	public event Action? GifPlaybackStateChanged;

	public event Action? CopyImageRequested;

	public PreviewImageViewer() {
		ClipToBounds = true;
		Focusable = false;
		IsManipulationEnabled = true;
		SnapsToDevicePixels = true;
		UseLayoutRounding = true;

		rotateTransform = new RotateTransform(0.0);
		flipTransform = new ScaleTransform(1.0, 1.0);

		imageElement = new Image {
			Focusable = false,
			Stretch = Stretch.Fill,
			RenderTransformOrigin = new Point(0.5, 0.5),
			LayoutTransform = rotateTransform,
			RenderTransform = flipTransform,
		};
		RenderOptions.SetBitmapScalingMode(imageElement, BitmapScalingMode.HighQuality);

		imageHostBorder = new Border {
			HorizontalAlignment = HorizontalAlignment.Left,
			VerticalAlignment = VerticalAlignment.Top,
			Child = imageElement,
		};

		viewportGrid = new Grid {
			Background = Brushes.Transparent,
			ClipToBounds = true,
		};
		_ = viewportGrid.Children.Add(imageHostBorder);
		Child = viewportGrid;

		AnimationBehavior.AddLoadedHandler(imageElement, OnGifAnimatorLoaded);
		AnimationBehavior.AddErrorHandler(imageElement, OnGifAnimatorError);

		Loaded += OnViewerLoaded;
		Unloaded += OnViewerUnloaded;
		IsVisibleChanged += OnViewerIsVisibleChanged;
	}

	public bool HasImage => naturalPixelWidth >= 1.0 && naturalPixelHeight >= 1.0;

	public double ImageScale { get; private set; } = 1.0;

	public Thickness ImageMargin => currentMargin;

	public double DisplayedWidth => GetOrientedDimensions().Width * ImageScale;

	public double DisplayedHeight => GetOrientedDimensions().Height * ImageScale;

	public PreviewImageFitMode ActiveFitMode { get; private set; } = PreviewImageFitMode.FitWindow;

	public bool IsAnimatedGif { get; private set; }

	public bool IsGifPlaying { get; private set; }

	public int GifCurrentFrame { get; private set; } = 1;

	public int GifFrameCount { get; private set; } = 1;

	public bool IsFlippedHorizontal { get; private set; }

	public bool IsFlippedVertical { get; private set; }

	public int RotationDegrees => ((quarterTurns % 4) + 4) % 4 * 90;

	public bool CanPanInViewport =>
		HasImage
		&& ActualWidth >= 1.0
		&& ActualHeight >= 1.0
		&& (DisplayedWidth > ActualWidth + 1.0 || DisplayedHeight > ActualHeight + 1.0);

	public void SetContent(ImagePreviewData? data, bool preserveViewportMode = false) {
		PreviewImageFitMode previousMode = ActiveFitMode;
		StopZoomAnimation();
		EndPan();
		ReleaseGifResources();

		if (data is null || (data.Bitmap is null && data.AnimatedGifBytes is null)) {
			staticBitmap = null;
			animatedGifBytes = null;
			naturalPixelWidth = 0.0;
			naturalPixelHeight = 0.0;
			imageElement.Source = null;
			imageHostBorder.Width = 0.0;
			imageHostBorder.Height = 0.0;
			imageHostBorder.Margin = default;
			IsAnimatedGif = false;
			IsGifPlaying = false;
			GifCurrentFrame = 1;
			GifFrameCount = 1;
			quarterTurns = 0;
			IsFlippedHorizontal = false;
			IsFlippedVertical = false;
			SyncTransforms();
			needsInitialFit = true;
			UpdateHoverCursor();
			ViewportStateChanged?.Invoke();
			GifPlaybackStateChanged?.Invoke();
			return;
		}

		staticBitmap = data.Bitmap;
		animatedGifBytes = data.AnimatedGifBytes;
		naturalPixelWidth = data.NaturalWidth > 0 ? data.NaturalWidth : (data.Bitmap?.PixelWidth ?? 0);
		naturalPixelHeight = data.NaturalHeight > 0 ? data.NaturalHeight : (data.Bitmap?.PixelHeight ?? 0);

		if (!preserveViewportMode) {
			quarterTurns = 0;
			IsFlippedHorizontal = false;
			IsFlippedVertical = false;
			SyncTransforms();
		}

		if (animatedGifBytes is { Length: > 0 } gifPayload) {
			IsAnimatedGif = true;
			GifFrameCount = Math.Max(2, data.FrameCount);
			GifCurrentFrame = 1;
			desiredGifPlaying = true;
			IsGifPlaying = IsVisible && IsLoaded;
			if (IsLoaded) {
				StartGifStream(gifPayload);
			} else {
				wasUnloadedWithGif = true;
				imageElement.Source = staticBitmap;
			}
		} else {
			IsAnimatedGif = false;
			IsGifPlaying = false;
			GifCurrentFrame = 1;
			GifFrameCount = 1;
			imageElement.Source = null;
			imageElement.Source = staticBitmap;
		}

		PreviewImageFitMode targetMode = preserveViewportMode && previousMode is PreviewImageFitMode.FitWidth or PreviewImageFitMode.ActualSize
			? previousMode
			: PreviewImageFitMode.FitWindow;

		if (ActualWidth >= 1.0 && ActualHeight >= 1.0) {
			ApplyFitModeImmediate(targetMode);
		} else {
			ActiveFitMode = targetMode;
			needsInitialFit = true;
		}

		UpdateHoverCursor();
		GifPlaybackStateChanged?.Invoke();
	}

	public void Clear() => SetContent(null);

	public BitmapSource? GetCurrentClipboardBitmap() {
		if (IsAnimatedGif && imageElement.Source is BitmapSource liveSource) {
			try {
				WriteableBitmap copy = new(liveSource);
				copy.Freeze();
				return copy;
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
		return staticBitmap;
	}

	public void ApplyFitModeImmediate(PreviewImageFitMode mode) {
		StopZoomAnimation();
		ActiveFitMode = mode == PreviewImageFitMode.Custom ? PreviewImageFitMode.FitWindow : mode;
		if (!HasImage || ActualWidth < 1.0 || ActualHeight < 1.0) {
			needsInitialFit = true;
			ViewportStateChanged?.Invoke();
			return;
		}

		needsInitialFit = false;
		Size viewport = new(ActualWidth, ActualHeight);
		(double orientedW, double orientedH) = GetOrientedDimensions();

		switch (ActiveFitMode) {
			case PreviewImageFitMode.FitWidth: {
				(double scale, Thickness margin) = ComputeFitWidthLayout(orientedW, orientedH, viewport, alignTop: true);
				ApplyLayoutImmediate(scale, margin);
				break;
			}
			case PreviewImageFitMode.ActualSize: {
				(double scale, Thickness margin) = ComputeActualSizeLayout(orientedW, orientedH, viewport, alignTopIfTall: true);
				ApplyLayoutImmediate(scale, margin);
				break;
			}
			default: {
				ActiveFitMode = PreviewImageFitMode.FitWindow;
				double scale = GetFitWindowScale(viewport, downOnly: true);
				double dispW = orientedW * scale;
				double dispH = orientedH * scale;
				Thickness margin = CenteredMargin(dispW, dispH, viewport);
				ApplyLayoutImmediate(scale, margin);
				break;
			}
		}
	}

	public void ToggleFitOrActual(Point? anchor = null) {
		if (!HasImage || ActualWidth < 1.0 || ActualHeight < 1.0) {
			return;
		}

		StopZoomAnimation();
		Size viewport = new(ActualWidth, ActualHeight);
		double fitWin = GetFitWindowScale(viewport, downOnly: true);
		bool currentlyAtFit = Math.Abs(ImageScale - fitWin) <= Math.Max(fitWin * FitEpsilon, 0.002);

		if (currentlyAtFit && Math.Abs(fitWin - 1.0) > 0.01) {
			ActiveFitMode = PreviewImageFitMode.ActualSize;
			if (anchor is Point pt) {
				ZoomAtImmediate(pt, 1.0 / Math.Max(1e-6, ImageScale), exactTargetScaleOverride: 1.0);
			} else {
				(double orientedW, double orientedH) = GetOrientedDimensions();
				(double scale, Thickness margin) = ComputeActualSizeLayout(orientedW, orientedH, viewport, alignTopIfTall: true);
				ApplyLayoutImmediate(scale, margin);
			}
		} else {
			ApplyFitModeImmediate(PreviewImageFitMode.FitWindow);
		}
	}

	public void ZoomIn() {
		if (!HasImage || ActualWidth < 1.0 || ActualHeight < 1.0) {
			return;
		}
		StartSmoothZoomAt(new Point(ActualWidth * 0.5, ActualHeight * 0.5), ZoomPerNotch);
	}

	public void ZoomOut() {
		if (!HasImage || ActualWidth < 1.0 || ActualHeight < 1.0) {
			return;
		}
		StartSmoothZoomAt(new Point(ActualWidth * 0.5, ActualHeight * 0.5), 1.0 / ZoomPerNotch);
	}

	public void RotateLeft() => SetQuarterTurns(quarterTurns - 1);

	public void RotateRight() => SetQuarterTurns(quarterTurns + 1);

	public void ToggleFlipHorizontal() {
		IsFlippedHorizontal = !IsFlippedHorizontal;
		SyncTransforms();
		ViewportStateChanged?.Invoke();
	}

	public void ToggleFlipVertical() {
		IsFlippedVertical = !IsFlippedVertical;
		SyncTransforms();
		ViewportStateChanged?.Invoke();
	}

	public void ResetOrientationAndFit() {
		quarterTurns = 0;
		IsFlippedHorizontal = false;
		IsFlippedVertical = false;
		SyncTransforms();
		ApplyFitModeImmediate(PreviewImageFitMode.FitWindow);
	}

	public void ToggleGifPlayPause() {
		if (!IsAnimatedGif) {
			return;
		}
		desiredGifPlaying = !desiredGifPlaying;
		SyncGifPlaybackState();
	}

	public void RewindGif() {
		if (!IsAnimatedGif) {
			return;
		}
		try {
			activeAnimator?.Rewind();
			GifCurrentFrame = 1;
			if (desiredGifPlaying && IsVisible && activeAnimator is { IsPaused: true }) {
				activeAnimator.Play();
			}
			GifPlaybackStateChanged?.Invoke();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	internal void ZoomAtForTesting(Point anchor, double factor) {
		StopZoomAnimation();
		ZoomAtImmediate(anchor, factor);
	}

	internal void PanByForTesting(double dx, double dy) {
		StopZoomAnimation();
		PanByImmediate(dx, dy);
	}

	internal void StepZoomAnimationForTesting(double dtSeconds) => AdvanceSmoothZoom(dtSeconds, useFixedDt: true);

	private void SetQuarterTurns(int nextTurns) {
		quarterTurns = ((nextTurns % 4) + 4) % 4;
		SyncTransforms();
		if (HasImage && ActualWidth >= 1.0 && ActualHeight >= 1.0) {
			PreviewImageFitMode reapply = ActiveFitMode == PreviewImageFitMode.Custom
				? PreviewImageFitMode.FitWindow
				: ActiveFitMode;
			ApplyFitModeImmediate(reapply);
		}
	}

	private void SyncTransforms() {
		rotateTransform.Angle = RotationDegrees;
		flipTransform.ScaleX = IsFlippedHorizontal ? -1.0 : 1.0;
		flipTransform.ScaleY = IsFlippedVertical ? -1.0 : 1.0;
	}

	private void OnViewerLoaded(object sender, RoutedEventArgs e) {
		if (IsAnimatedGif && animatedGifBytes is { Length: > 0 } gifPayload && (wasUnloadedWithGif || activeGifStream is null)) {
			wasUnloadedWithGif = false;
			StartGifStream(gifPayload);
		} else {
			SyncGifPlaybackState();
		}

		if (HasImage && ActualWidth >= 1.0 && ActualHeight >= 1.0 && needsInitialFit) {
			ApplyFitModeImmediate(ActiveFitMode);
		}
	}

	private void OnViewerUnloaded(object sender, RoutedEventArgs e) {
		EndPan();
		StopZoomAnimation();
		if (IsAnimatedGif) {
			wasUnloadedWithGif = true;
			try {
				activeAnimator?.Pause();
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
			IsGifPlaying = false;
			GifPlaybackStateChanged?.Invoke();
		}
	}

	private void OnViewerIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) {
		if (!IsVisible) {
			EndPan();
			StopZoomAnimation();
		} else if (HasImage && ActualWidth >= 1.0 && ActualHeight >= 1.0 && needsInitialFit) {
			ApplyFitModeImmediate(ActiveFitMode);
		}
		SyncGifPlaybackState();
	}

	private void StartGifStream(byte[] gifPayload) {
		DetachActiveAnimator();
		DisposeGifStreamOnly();

		try {
			MemoryStream ms = new(gifPayload, writable: false);
			activeGifStream = ms;
			AnimationBehavior.SetRepeatBehavior(imageElement, RepeatBehavior.Forever);
			AnimationBehavior.SetAutoStart(imageElement, desiredGifPlaying && IsVisible);
			AnimationBehavior.SetSourceStream(imageElement, ms);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			IsAnimatedGif = false;
			IsGifPlaying = false;
			imageElement.Source = staticBitmap;
			GifPlaybackStateChanged?.Invoke();
		}
	}

	private void OnGifAnimatorLoaded(object sender, RoutedEventArgs e) {
		DetachActiveAnimator();
		Animator? animator = AnimationBehavior.GetAnimator(imageElement);
		if (animator is null) {
			return;
		}
		activeAnimator = animator;
		activeAnimator.CurrentFrameChanged += OnAnimatorCurrentFrameChanged;
		GifFrameCount = Math.Max(1, animator.FrameCount);
		GifCurrentFrame = Math.Clamp(animator.CurrentFrameIndex + 1, 1, GifFrameCount);
		SyncGifPlaybackState();
	}

	private void OnGifAnimatorError(object sender, AnimationErrorEventArgs e) {
		Debug.WriteLine(e.Exception);
		DetachActiveAnimator();
		AnimationBehavior.SetSourceStream(imageElement, null);
		DisposeGifStreamOnly();
		IsAnimatedGif = false;
		IsGifPlaying = false;
		if (staticBitmap is not null) {
			imageElement.Source = staticBitmap;
		}
		GifPlaybackStateChanged?.Invoke();
	}

	private void OnAnimatorCurrentFrameChanged(object? sender, EventArgs e) {
		if (activeAnimator is null) {
			return;
		}
		GifCurrentFrame = Math.Clamp(activeAnimator.CurrentFrameIndex + 1, 1, Math.Max(1, GifFrameCount));
		GifPlaybackStateChanged?.Invoke();
	}

	private void SyncGifPlaybackState() {
		if (!IsAnimatedGif) {
			IsGifPlaying = false;
			return;
		}

		bool shouldPlay = desiredGifPlaying && IsVisible && IsLoaded;
		AnimationBehavior.SetAutoStart(imageElement, shouldPlay);
		if (activeAnimator is not null) {
			try {
				if (shouldPlay) {
					activeAnimator.Play();
				} else {
					activeAnimator.Pause();
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
		IsGifPlaying = shouldPlay;
		GifPlaybackStateChanged?.Invoke();
	}

	private void DetachActiveAnimator() {
		if (activeAnimator is not null) {
			activeAnimator.CurrentFrameChanged -= OnAnimatorCurrentFrameChanged;
			try {
				activeAnimator.Pause();
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
			activeAnimator = null;
		}
	}

	private void DisposeGifStreamOnly() {
		MemoryStream? oldStream = activeGifStream;
		activeGifStream = null;
		if (oldStream is not null) {
			try {
				oldStream.Dispose();
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
	}

	private void ReleaseGifResources() {
		wasUnloadedWithGif = false;
		DetachActiveAnimator();
		try {
			imageElement.ClearValue(AnimationBehavior.SourceStreamProperty);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		DisposeGifStreamOnly();
	}

	protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo) {
		base.OnRenderSizeChanged(sizeInfo);

		if (ActualWidth < 1.0 || ActualHeight < 1.0) {
			needsInitialFit = true;
			return;
		}

		if (!HasImage) {
			lastViewportSize = new Size(ActualWidth, ActualHeight);
			return;
		}

		if (needsInitialFit || lastViewportSize.Width < 1.0 || lastViewportSize.Height < 1.0) {
			ApplyFitModeImmediate(ActiveFitMode);
			return;
		}

		StopZoomAnimation();
		Size prev = lastViewportSize;
		Size next = new(ActualWidth, ActualHeight);
		if (Math.Abs(prev.Width - next.Width) < 0.5 && Math.Abs(prev.Height - next.Height) < 0.5) {
			ApplyLayoutImmediate(ImageScale, ClampMargin(currentMargin, DisplayedWidth, DisplayedHeight, next));
			return;
		}

		if (ActiveFitMode == PreviewImageFitMode.FitWindow) {
			ApplyFitModeImmediate(PreviewImageFitMode.FitWindow);
			return;
		}

		(double orientedW, double orientedH) = GetOrientedDimensions();
		if (ActiveFitMode == PreviewImageFitMode.FitWidth) {
			double oldDisplayedH = orientedH * ImageScale;
			bool wasPinnedTop = Math.Abs(currentMargin.Top) <= 1.0;
			double normY = oldDisplayedH > 0.001
				? Math.Clamp(((prev.Height * 0.5) - currentMargin.Top) / oldDisplayedH, 0.0, 1.0)
				: 0.0;
			(double nextScale, Thickness topAligned) = ComputeFitWidthLayout(orientedW, orientedH, next, alignTop: true);
			double nextH = orientedH * nextScale;
			double nextW = orientedW * nextScale;
			double nextTop = nextH <= next.Height
				? topAligned.Top
				: (wasPinnedTop ? 0.0 : Math.Clamp((next.Height * 0.5) - (normY * nextH), next.Height - nextH, 0.0));
			ApplyLayoutImmediate(nextScale, ClampMargin(new Thickness(topAligned.Left, nextTop, 0.0, 0.0), nextW, nextH, next));
			return;
		}

		double prevDispW = orientedW * ImageScale;
		double prevDispH = orientedH * ImageScale;
		double centerNormX = prevDispW > 0.001
			? Math.Clamp(((prev.Width * 0.5) - currentMargin.Left) / prevDispW, 0.0, 1.0)
			: 0.5;
		double centerNormY = prevDispH > 0.001
			? Math.Clamp(((prev.Height * 0.5) - currentMargin.Top) / prevDispH, 0.0, 1.0)
			: 0.5;

		double preservedScale;
		if (ActiveFitMode == PreviewImageFitMode.ActualSize) {
			preservedScale = 1.0;
		} else {
			double oldFit = GetFitWindowScale(prev, downOnly: true);
			double newFit = GetFitWindowScale(next, downOnly: true);
			double rel = oldFit > 1e-6 ? (ImageScale / oldFit) : 1.0;
			preservedScale = ClampScale(rel >= 1.0 ? Math.Max(newFit, ImageScale) : (newFit * rel), next);
		}

		double newDispW = orientedW * preservedScale;
		double newDispH = orientedH * preservedScale;
		Thickness restoredMargin = ClampMargin(
			new Thickness((next.Width * 0.5) - (centerNormX * newDispW), (next.Height * 0.5) - (centerNormY * newDispH), 0.0, 0.0),
			newDispW,
			newDispH,
			next
		);
		ApplyLayoutImmediate(preservedScale, restoredMargin);
	}

	protected override void OnMouseWheel(MouseWheelEventArgs e) {
		if (!HasImage || ActualWidth < 1.0 || ActualHeight < 1.0 || e.Delta == 0) {
			return;
		}

		if (isDraggingPan) {
			e.Handled = true;
			return;
		}

		if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && (Keyboard.Modifiers & ModifierKeys.Control) == 0) {
			StopZoomAnimation();
			PanByImmediate(e.Delta * 0.45, 0.0);
			e.Handled = true;
			return;
		}

		double steps = e.Delta / 120.0;
		Point anchor = e.GetPosition(viewportGrid);
		StartSmoothZoomAt(anchor, Math.Pow(ZoomPerNotch, steps));
		e.Handled = true;
	}

	protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) {
		if (!HasImage || activeTouchIds.Count > 0 || e.StylusDevice is not null) {
			base.OnMouseLeftButtonDown(e);
			return;
		}

		Point pos = e.GetPosition(viewportGrid);
		if (e.ClickCount == 2) {
			EndPan();
			ToggleFitOrActual(pos);
			e.Handled = true;
			return;
		}

		if (CanPanInViewport) {
			StopZoomAnimation();
			isDraggingPan = true;
			dragStartMousePoint = pos;
			dragStartMargin = currentMargin;
			_ = CaptureMouse();
			Cursor = Cursors.SizeAll;
			e.Handled = true;
			return;
		}

		base.OnMouseLeftButtonDown(e);
	}

	protected override void OnMouseMove(MouseEventArgs e) {
		if (isDraggingPan) {
			if (e.LeftButton != MouseButtonState.Pressed) {
				EndPan();
				return;
			}
			Point cur = e.GetPosition(viewportGrid);
			Vector delta = cur - dragStartMousePoint;
			Size viewport = new(ActualWidth, ActualHeight);
			Thickness next = ClampMargin(
				new Thickness(dragStartMargin.Left + delta.X, dragStartMargin.Top + delta.Y, 0.0, 0.0),
				DisplayedWidth,
				DisplayedHeight,
				viewport
			);
			ApplyLayoutImmediate(ImageScale, next);
			e.Handled = true;
			return;
		}

		UpdateHoverCursor();
		base.OnMouseMove(e);
	}

	protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) {
		if (isDraggingPan) {
			EndPan();
			e.Handled = true;
			return;
		}
		base.OnMouseLeftButtonUp(e);
	}

	protected override void OnMouseUp(MouseButtonEventArgs e) {
		if (e.ChangedButton == MouseButton.Middle && HasImage) {
			EndPan();
			ResetOrientationAndFit();
			e.Handled = true;
			return;
		}
		base.OnMouseUp(e);
	}

	protected override void OnMouseRightButtonUp(MouseButtonEventArgs e) {
		if (!HasImage) {
			base.OnMouseRightButtonUp(e);
			return;
		}
		OpenViewerContextMenu();
		e.Handled = true;
	}

	protected override void OnLostMouseCapture(MouseEventArgs e) {
		EndPan();
		base.OnLostMouseCapture(e);
	}

	protected override void OnManipulationStarting(ManipulationStartingEventArgs e) {
		if (!HasImage) {
			base.OnManipulationStarting(e);
			return;
		}
		EndPan();
		StopZoomAnimation();
		e.ManipulationContainer = viewportGrid;
		e.Mode = ManipulationModes.Scale | ManipulationModes.Translate;
		e.Handled = true;
		base.OnManipulationStarting(e);
	}

	protected override void OnManipulationDelta(ManipulationDeltaEventArgs e) {
		if (!HasImage || ActualWidth < 1.0 || ActualHeight < 1.0) {
			base.OnManipulationDelta(e);
			return;
		}

		double scaleFactor = (e.DeltaManipulation.Scale.X + e.DeltaManipulation.Scale.Y) * 0.5;
		if (double.IsFinite(scaleFactor) && scaleFactor > 0.01 && Math.Abs(scaleFactor - 1.0) > 1e-4) {
			ZoomAtImmediate(e.ManipulationOrigin, scaleFactor);
		}
		Vector tr = e.DeltaManipulation.Translation;
		if (Math.Abs(tr.X) > 0.01 || Math.Abs(tr.Y) > 0.01) {
			PanByImmediate(tr.X, tr.Y);
		}
		e.Handled = true;
		base.OnManipulationDelta(e);
	}

	protected override void OnPreviewTouchDown(TouchEventArgs e) {
		base.OnPreviewTouchDown(e);
		_ = activeTouchIds.Add(e.TouchDevice.Id);
		if (activeTouchIds.Count == 1) {
			tapTouchId = e.TouchDevice.Id;
			tapDownPoint = e.GetTouchPoint(viewportGrid).Position;
			tapDownTimestamp = Stopwatch.GetTimestamp();
			tapExceededMove = false;
			touchHadMultiContact = false;
		} else {
			touchHadMultiContact = true;
			lastTapUpTimestamp = 0;
		}
	}

	protected override void OnPreviewTouchMove(TouchEventArgs e) {
		base.OnPreviewTouchMove(e);
		if (tapTouchId == e.TouchDevice.Id && !tapExceededMove) {
			Point current = e.GetTouchPoint(viewportGrid).Position;
			if ((current - tapDownPoint).Length > TapMoveThreshold) {
				tapExceededMove = true;
			}
		}
	}

	protected override void OnPreviewTouchUp(TouchEventArgs e) {
		base.OnPreviewTouchUp(e);
		bool isTrackedTap = tapTouchId == e.TouchDevice.Id;
		Point upPoint = e.GetTouchPoint(viewportGrid).Position;
		double holdMs = Stopwatch.GetElapsedTime(tapDownTimestamp).TotalMilliseconds;
		bool cleanTap = isTrackedTap && !tapExceededMove && !touchHadMultiContact && holdMs < DoubleTapMaxHoldMs;

		_ = activeTouchIds.Remove(e.TouchDevice.Id);
		if (activeTouchIds.Count == 0) {
			tapTouchId = null;
			touchHadMultiContact = false;
		}

		if (!cleanTap || !HasImage) {
			if (isTrackedTap && (tapExceededMove || touchHadMultiContact)) {
				lastTapUpTimestamp = 0;
			}
			return;
		}

		long now = Stopwatch.GetTimestamp();
		if (lastTapUpTimestamp != 0
			&& Stopwatch.GetElapsedTime(lastTapUpTimestamp, now).TotalMilliseconds <= DoubleTapMaxDelayMs
			&& (upPoint - lastTapUpPoint).Length <= DoubleTapMaxDistance) {
			lastTapUpTimestamp = 0;
			ToggleFitOrActual(upPoint);
			e.Handled = true;
		} else {
			lastTapUpTimestamp = now;
			lastTapUpPoint = upPoint;
		}
	}

	private void EndPan() {
		if (!isDraggingPan) {
			return;
		}
		isDraggingPan = false;
		if (IsMouseCaptured) {
			ReleaseMouseCapture();
		}
		UpdateHoverCursor();
	}

	private void UpdateHoverCursor() {
		if (isDraggingPan) {
			Cursor = Cursors.SizeAll;
		} else if (CanPanInViewport) {
			Cursor = Cursors.Hand;
		} else {
			Cursor = Cursors.Arrow;
		}
	}

	private void StartSmoothZoomAt(Point anchor, double factor) {
		if (!HasImage || ActualWidth < 1.0 || ActualHeight < 1.0) {
			return;
		}

		Size viewport = new(ActualWidth, ActualHeight);
		double baseScale = isZoomAnimating ? targetZoomScale : ImageScale;
		double nextTarget = ClampScale(baseScale * factor, viewport);

		UpdateFitModeClassificationForScale(nextTarget, viewport);

		if (Math.Abs(nextTarget - ImageScale) < 1e-5) {
			StopZoomAnimation();
			ViewportStateChanged?.Invoke();
			return;
		}

		zoomAnchorPoint = anchor;
		targetZoomScale = nextTarget;
		if (!isZoomAnimating) {
			isZoomAnimating = true;
			lastZoomTickTimestamp = Stopwatch.GetTimestamp();
			CompositionTarget.Rendering += OnSmoothZoomRendering;
		}
	}

	private void OnSmoothZoomRendering(object? sender, EventArgs e) =>
		AdvanceSmoothZoom(0.0, useFixedDt: false);

	private void AdvanceSmoothZoom(double fixedDtSeconds, bool useFixedDt) {
		if (!isZoomAnimating) {
			return;
		}
		if (!HasImage || !IsVisible || ActualWidth < 1.0 || ActualHeight < 1.0) {
			StopZoomAnimation();
			return;
		}

		long now = Stopwatch.GetTimestamp();
		double dt = useFixedDt
			? Math.Clamp(fixedDtSeconds, 0.001, 0.05)
			: Math.Clamp((now - lastZoomTickTimestamp) / (double)Stopwatch.Frequency, 0.001, 0.05);
		lastZoomTickTimestamp = now;

		double diff = targetZoomScale - ImageScale;
		double snapEps = Math.Max(0.0005, targetZoomScale * 0.0025);
		if (Math.Abs(diff) <= snapEps) {
			double finalScale = targetZoomScale;
			StopZoomAnimation();
			ZoomAtImmediate(zoomAnchorPoint, finalScale / Math.Max(1e-6, ImageScale), exactTargetScaleOverride: finalScale);
			return;
		}

		double alpha = 1.0 - Math.Exp(-SmoothZoomDecayRate * dt);
		double nextScale = ImageScale + (diff * alpha);
		ZoomAtImmediate(zoomAnchorPoint, nextScale / Math.Max(1e-6, ImageScale), exactTargetScaleOverride: nextScale);
	}

	private void StopZoomAnimation() {
		if (isZoomAnimating) {
			isZoomAnimating = false;
			CompositionTarget.Rendering -= OnSmoothZoomRendering;
		}
	}

	private void ZoomAtImmediate(Point anchor, double factor, double? exactTargetScaleOverride = null) {
		if (!HasImage || ActualWidth < 1.0 || ActualHeight < 1.0) {
			return;
		}

		Size viewport = new(ActualWidth, ActualHeight);
		double oldScale = ImageScale;
		double newScale = exactTargetScaleOverride is double exact
			? ClampScale(exact, viewport)
			: ClampScale(oldScale * factor, viewport);

		(double orientedW, double orientedH) = GetOrientedDimensions();
		double oldW = orientedW * oldScale;
		double oldH = orientedH * oldScale;
		double u = oldW > 0.001 ? (anchor.X - currentMargin.Left) / oldW : 0.5;
		double v = oldH > 0.001 ? (anchor.Y - currentMargin.Top) / oldH : 0.5;

		double newW = orientedW * newScale;
		double newH = orientedH * newScale;
		Thickness nextMargin = ClampMargin(
			new Thickness(anchor.X - (u * newW), anchor.Y - (v * newH), 0.0, 0.0),
			newW,
			newH,
			viewport
		);

		if (!isZoomAnimating) {
			UpdateFitModeClassificationForScale(newScale, viewport);
		}
		ApplyLayoutImmediate(newScale, nextMargin);
	}

	private void PanByImmediate(double dx, double dy) {
		if (!HasImage || ActualWidth < 1.0 || ActualHeight < 1.0) {
			return;
		}
		Size viewport = new(ActualWidth, ActualHeight);
		Thickness next = ClampMargin(
			new Thickness(currentMargin.Left + dx, currentMargin.Top + dy, 0.0, 0.0),
			DisplayedWidth,
			DisplayedHeight,
			viewport
		);
		ApplyLayoutImmediate(ImageScale, next);
	}

	private void UpdateFitModeClassificationForScale(double scale, Size viewport) {
		double fitWin = GetFitWindowScale(viewport, downOnly: true);
		if (Math.Abs(scale - fitWin) <= Math.Max(fitWin * FitEpsilon, 0.002)) {
			ActiveFitMode = PreviewImageFitMode.FitWindow;
		} else if (Math.Abs(scale - 1.0) <= 0.01) {
			ActiveFitMode = PreviewImageFitMode.ActualSize;
		} else {
			ActiveFitMode = PreviewImageFitMode.Custom;
		}
	}

	private void ApplyLayoutImmediate(double scale, Thickness margin) {
		ImageScale = scale;
		currentMargin = margin;
		(double orientedW, double orientedH) = GetOrientedDimensions();
		imageHostBorder.Width = Math.Max(1.0, orientedW * scale);
		imageHostBorder.Height = Math.Max(1.0, orientedH * scale);
		imageHostBorder.Margin = margin;

		BitmapScalingMode targetScaling = scale >= 3.0 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality;
		if (RenderOptions.GetBitmapScalingMode(imageElement) != targetScaling) {
			RenderOptions.SetBitmapScalingMode(imageElement, targetScaling);
		}

		if (ActualWidth >= 1.0 && ActualHeight >= 1.0) {
			lastViewportSize = new Size(ActualWidth, ActualHeight);
		}
		UpdateHoverCursor();
		ViewportStateChanged?.Invoke();
	}

	private (double Width, double Height) GetOrientedDimensions() {
		bool quarterRotated = (quarterTurns & 1) == 1;
		return quarterRotated
			? (naturalPixelHeight, naturalPixelWidth)
			: (naturalPixelWidth, naturalPixelHeight);
	}

	private double GetFitWindowScale(Size viewport, bool downOnly) {
		if (!HasImage || viewport.Width < 1.0 || viewport.Height < 1.0) {
			return 1.0;
		}
		(double orientedW, double orientedH) = GetOrientedDimensions();
		double padX = viewport.Width > 48.0 ? FitPadding : 0.0;
		double padY = viewport.Height > 48.0 ? FitPadding : 0.0;
		double availW = Math.Max(8.0, viewport.Width - padX);
		double availH = Math.Max(8.0, viewport.Height - padY);
		double rawFit = Math.Min(availW / orientedW, availH / orientedH);
		return downOnly ? Math.Min(1.0, rawFit) : rawFit;
	}

	private double ClampScale(double scale, Size viewport) {
		double rawFit = GetFitWindowScale(viewport, downOnly: false);
		double minScale = rawFit < 1.0 ? rawFit : Math.Min(1.0, 0.25);
		double maxScale = Math.Max(MaxScaleOfOriginal, rawFit * 8.0);
		if (maxScale < minScale) {
			maxScale = minScale;
		}
		return Math.Clamp(scale, minScale, maxScale);
	}

	private (double Scale, Thickness Margin) ComputeFitWidthLayout(
		double orientedW,
		double orientedH,
		Size viewport,
		bool alignTop
	) {
		double padX = viewport.Width > 48.0 ? FitPadding : 0.0;
		double availW = Math.Max(8.0, viewport.Width - padX);
		double scale = ClampScale(availW / orientedW, viewport);
		double dispW = orientedW * scale;
		double dispH = orientedH * scale;
		double left = (viewport.Width - dispW) * 0.5;
		double top = dispH <= viewport.Height
			? (viewport.Height - dispH) * 0.5
			: (alignTop ? 0.0 : Math.Clamp((viewport.Height - dispH) * 0.5, viewport.Height - dispH, 0.0));
		return (scale, ClampMargin(new Thickness(left, top, 0.0, 0.0), dispW, dispH, viewport));
	}

	private static (double Scale, Thickness Margin) ComputeActualSizeLayout(
		double orientedW,
		double orientedH,
		Size viewport,
		bool alignTopIfTall
	) {
		double left = (viewport.Width - orientedW) * 0.5;
		double top = (alignTopIfTall && orientedH > viewport.Height)
			? 0.0
			: ((viewport.Height - orientedH) * 0.5);
		return (1.0, ClampMargin(new Thickness(left, top, 0.0, 0.0), orientedW, orientedH, viewport));
	}

	private static Thickness CenteredMargin(double dispW, double dispH, Size viewport) =>
		new((viewport.Width - dispW) * 0.5, (viewport.Height - dispH) * 0.5, 0.0, 0.0);

	private static Thickness ClampMargin(Thickness margin, double dispW, double dispH, Size viewport) {
		double left = dispW <= viewport.Width
			? (viewport.Width - dispW) * 0.5
			: Math.Clamp(margin.Left, viewport.Width - dispW, 0.0);
		double top = dispH <= viewport.Height
			? (viewport.Height - dispH) * 0.5
			: Math.Clamp(margin.Top, viewport.Height - dispH, 0.0);
		return new Thickness(left, top, 0.0, 0.0);
	}

	private void OpenViewerContextMenu() {
		ContextMenu menu = new() {
			PlacementTarget = this,
		};

		if (IsAnimatedGif) {
			_ = menu.Items.Add(CreateMenuItem(
				IsGifPlaying ? AppStrings.PreviewPane_GifPause : AppStrings.PreviewPane_GifPlay,
				null,
				IsGifPlaying ? IconNameEnum.Pause_Regular : IconNameEnum.Play_Regular,
				ToggleGifPlayPause
			));
			_ = menu.Items.Add(CreateMenuItem(
				AppStrings.PreviewPane_GifResetFirstFrame,
				null,
				IconNameEnum.ArrowCounterclockwise_Regular,
				RewindGif
			));
			_ = menu.Items.Add(new Separator());
		}

		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.PreviewPane_FitWindow,
			AppStrings.Ctx_MiddleClick,
			ActiveFitMode == PreviewImageFitMode.FitWindow ? IconNameEnum.Checkmark_Regular : IconNameEnum.ZoomFit_Regular,
			() => ApplyFitModeImmediate(PreviewImageFitMode.FitWindow)
		));
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.PreviewPane_FitWidth,
			null,
			ActiveFitMode == PreviewImageFitMode.FitWidth ? IconNameEnum.Checkmark_Regular : IconNameEnum.AutoFitWidth_Regular,
			() => ApplyFitModeImmediate(PreviewImageFitMode.FitWidth)
		));
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.PreviewPane_ActualSize1to1,
			AppStrings.PreviewPane_DoubleClick,
			ActiveFitMode == PreviewImageFitMode.ActualSize ? IconNameEnum.Checkmark_Regular : null,
			() => ApplyFitModeImmediate(PreviewImageFitMode.ActualSize)
		));

		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.PreviewPane_RotateLeft90,
			null,
			IconNameEnum.ArrowRotateCounterclockwise_Regular,
			RotateLeft
		));
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.PreviewPane_RotateRight90,
			null,
			IconNameEnum.ArrowRotateClockwise_Regular,
			RotateRight
		));
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.PreviewPane_FlipHorizontal,
			null,
			IsFlippedHorizontal ? IconNameEnum.Checkmark_Regular : IconNameEnum.FlipHorizontal_Regular,
			ToggleFlipHorizontal
		));
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.PreviewPane_FlipVertical,
			null,
			IsFlippedVertical ? IconNameEnum.Checkmark_Regular : IconNameEnum.FlipVertical_Regular,
			ToggleFlipVertical
		));

		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.PreviewPane_CopyImage,
			null,
			IconNameEnum.ImageCopy_Regular,
			() => CopyImageRequested?.Invoke()
		));

		menu.IsOpen = true;
	}

	private static MenuItem CreateMenuItem(string title, string? gesture, IconNameEnum? icon, Action onClick) {
		MenuItem item = new() {
			Header = new TextBlock {
				Text = title,
				FontSize = 12.0,
			},
			InputGestureText = gesture ?? string.Empty,
			Icon = icon is IconNameEnum ic ? new IconView { Icon = ic, FontSize = 16.0 } : null,
		};
		item.Click += (_, _) => onClick();
		return item;
	}
}
