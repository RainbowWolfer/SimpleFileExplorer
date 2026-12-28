using System;
using System.Diagnostics;
using System.Windows.Controls;
using System.Windows.Media;

namespace SimpleFileExplorer.Framework.Utilities;

/// <summary>
/// 面向面包屑地址栏、标签栏等横向 <see cref="ScrollViewer"/> 的零空闲开销丝滑缓动滚动控制器：
/// 1. 仅在滚轮触发时动态挂接 <see cref="CompositionTarget.Rendering"/>，抵达目标或松手后立即解绑，空闲 0% CPU/GPU；
/// 2. 采用帧率无关的指数衰减（<c>1 - exp(-k * dt)</c>），在 60Hz / 120Hz / 144Hz 屏幕下手感完全一致；
/// 3. 连续滚轮叠加平滑累积目标位移；检测到外部触控拖拽或程序跳转时立刻让权，不与用户抢滚动条。
/// </summary>
public sealed class SmoothHorizontalScrollController : IDisposable {
	private const double DefaultDampingRate = 14.0;
	private const double SettleEpsilon = 0.35;

	private readonly ScrollViewer scrollViewer;
	private readonly double wheelStepScale;
	private readonly double dampingRate;
	private bool isAnimating;
	private bool disposed;
	private double targetOffset;
	private double lastAppliedOffset;
	private long lastFrameTimestamp;

	public bool IsAnimating => isAnimating;

	public SmoothHorizontalScrollController(
		ScrollViewer scrollViewer,
		double wheelStepScale = 0.65,
		double dampingRate = DefaultDampingRate
	) {
		this.scrollViewer = scrollViewer ?? throw new ArgumentNullException(nameof(scrollViewer));
		this.wheelStepScale = wheelStepScale > 0.0 ? wheelStepScale : 0.65;
		this.dampingRate = dampingRate > 0.0 ? dampingRate : DefaultDampingRate;
		this.scrollViewer.Unloaded += OnScrollViewerUnloaded;
	}

	/// <summary>响应鼠标滚轮增量，返回是否已消费该滚轮事件。</summary>
	public bool HandleMouseWheel(int wheelDelta) {
		if (disposed || wheelDelta == 0) {
			return false;
		}

		double maxScroll = scrollViewer.ScrollableWidth;
		if (maxScroll <= 0.0) {
			Stop();
			return false;
		}

		double baseOffset = isAnimating ? targetOffset : scrollViewer.HorizontalOffset;
		double nextTarget = Math.Clamp(baseOffset - (wheelDelta * wheelStepScale), 0.0, maxScroll);
		if (!isAnimating && Math.Abs(nextTarget - scrollViewer.HorizontalOffset) < SettleEpsilon) {
			return true;
		}

		targetOffset = nextTarget;
		lastAppliedOffset = scrollViewer.HorizontalOffset;
		StartAnimationIfNeeded();
		return true;
	}

	/// <summary>以丝滑缓动滚动到指定横向偏移量。</summary>
	public void AnimateTo(double horizontalOffset) {
		if (disposed) {
			return;
		}
		double maxScroll = scrollViewer.ScrollableWidth;
		if (maxScroll <= 0.0) {
			Stop();
			return;
		}

		targetOffset = Math.Clamp(horizontalOffset, 0.0, maxScroll);
		lastAppliedOffset = scrollViewer.HorizontalOffset;
		if (Math.Abs(targetOffset - lastAppliedOffset) < SettleEpsilon) {
			scrollViewer.ScrollToHorizontalOffset(targetOffset);
			Stop();
			return;
		}
		StartAnimationIfNeeded();
	}

	/// <summary>立即停止缓动并解绑渲染回调。</summary>
	public void Stop() {
		if (!isAnimating) {
			return;
		}
		isAnimating = false;
		CompositionTarget.Rendering -= OnCompositionRendering;
	}

	public static double StepTowardsTarget(
		double current,
		double target,
		double elapsedSeconds,
		out bool settled,
		double dampingRate = DefaultDampingRate
	) {
		double diff = target - current;
		if (Math.Abs(diff) <= SettleEpsilon) {
			settled = true;
			return target;
		}

		double dt = Math.Clamp(elapsedSeconds, 0.001, 0.05);
		double factor = 1.0 - Math.Exp(-dampingRate * dt);
		double next = current + (diff * factor);
		if (Math.Abs(target - next) <= SettleEpsilon) {
			settled = true;
			return target;
		}

		settled = false;
		return next;
	}

	private void StartAnimationIfNeeded() {
		if (isAnimating) {
			return;
		}
		isAnimating = true;
		lastFrameTimestamp = Stopwatch.GetTimestamp();
		CompositionTarget.Rendering += OnCompositionRendering;
	}

	private void OnCompositionRendering(object? sender, EventArgs e) {
		if (disposed || !isAnimating || !scrollViewer.IsVisible) {
			Stop();
			return;
		}

		double maxScroll = scrollViewer.ScrollableWidth;
		if (maxScroll <= 0.0) {
			Stop();
			return;
		}

		double actualOffset = scrollViewer.HorizontalOffset;
		// 若用户触控滑动或程序直接修改了滚动位置，立刻停止缓动并让权
		if (Math.Abs(actualOffset - lastAppliedOffset) > 2.0) {
			Stop();
			return;
		}

		targetOffset = Math.Clamp(targetOffset, 0.0, maxScroll);
		long now = Stopwatch.GetTimestamp();
		double dt = (now - lastFrameTimestamp) / (double)Stopwatch.Frequency;
		lastFrameTimestamp = now;

		double next = StepTowardsTarget(actualOffset, targetOffset, dt, out bool settled, dampingRate);
		lastAppliedOffset = next;
		scrollViewer.ScrollToHorizontalOffset(next);

		if (settled) {
			Stop();
		}
	}

	private void OnScrollViewerUnloaded(object sender, System.Windows.RoutedEventArgs e) {
		Stop();
	}

	public void Dispose() {
		if (disposed) {
			return;
		}
		disposed = true;
		Stop();
		scrollViewer.Unloaded -= OnScrollViewerUnloaded;
	}
}
