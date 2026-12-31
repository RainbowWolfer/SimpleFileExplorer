using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace SimpleFileExplorer.Controls;

public enum TouchTapHoldOutcome : byte {
	None = 0,
	Tap = 1,
	DoubleTap = 2,
	LongPress = 3,
}

/// <summary>
/// 触屏单指轻点 / 双击 / 长按识别状态机：
/// 解决 WPF 控件开启 <c>IsManipulationEnabled="True"</c> 后原生鼠标提升被抑制，导致触屏无法点选、双击打开或长按唤出右键菜单的问题。
/// 同时对双指捏合与滑动惯性保持完全透明（移动超阈值或出现第二触点时立刻取消轻点与长按判定）。
/// </summary>
public sealed class TouchTapHoldStateMachine {
	public const double MoveToleranceDip = 12.0;
	public const double DoubleTapMaxDistanceDip = 28.0;
	public const long LongPressHoldMs = 550;
	public const long DoubleTapMaxIntervalMs = 450;

	private readonly HashSet<int> activeTouchIds = [];
	private int? trackedTouchId;
	private Point downPoint;
	private long downTimestampMs;
	private bool gestureCancelled;
	private bool longPressFired;

	private long lastCleanTapTimestampMs;
	private Point lastCleanTapPoint;

	public bool HasActiveTouch => activeTouchIds.Count > 0;
	public bool IsHoldingSingleTouch => trackedTouchId.HasValue && !gestureCancelled && !longPressFired;
	public Point TrackedDownPoint => downPoint;

	public static bool IsTouchPromotedMouseEvent(MouseEventArgs e) =>
		e.StylusDevice?.TabletDevice?.Type == TabletDeviceType.Touch;

	public void OnTouchDown(int touchId, Point localPoint, long timestampMs) {
		_ = activeTouchIds.Add(touchId);
		if (activeTouchIds.Count == 1) {
			trackedTouchId = touchId;
			downPoint = localPoint;
			downTimestampMs = timestampMs;
			gestureCancelled = false;
			longPressFired = false;
		} else {
			// 多指触控（如双指捏合缩放）：立即取消轻点与长按
			gestureCancelled = true;
			lastCleanTapTimestampMs = 0;
		}
	}

	public bool OnTouchMove(int touchId, Point localPoint) {
		if (trackedTouchId != touchId || gestureCancelled || longPressFired) {
			return false;
		}
		double dx = localPoint.X - downPoint.X;
		double dy = localPoint.Y - downPoint.Y;
		if ((dx * dx) + (dy * dy) > MoveToleranceDip * MoveToleranceDip) {
			gestureCancelled = true;
			lastCleanTapTimestampMs = 0;
			return true;
		}
		return false;
	}

	public TouchTapHoldOutcome OnHoldTimerTick(long timestampMs) {
		if (!IsHoldingSingleTouch) {
			return TouchTapHoldOutcome.None;
		}
		if (timestampMs - downTimestampMs < LongPressHoldMs) {
			return TouchTapHoldOutcome.None;
		}
		longPressFired = true;
		lastCleanTapTimestampMs = 0;
		return TouchTapHoldOutcome.LongPress;
	}

	public TouchTapHoldOutcome OnTouchUp(int touchId, Point localPoint, long timestampMs) {
		bool isTracked = trackedTouchId == touchId;
		_ = activeTouchIds.Remove(touchId);

		TouchTapHoldOutcome outcome = TouchTapHoldOutcome.None;
		if (isTracked && !gestureCancelled && !longPressFired) {
			double dx = localPoint.X - downPoint.X;
			double dy = localPoint.Y - downPoint.Y;
			bool withinMove = (dx * dx) + (dy * dy) <= MoveToleranceDip * MoveToleranceDip;
			long holdMs = timestampMs - downTimestampMs;

			if (withinMove && holdMs < LongPressHoldMs) {
				if (lastCleanTapTimestampMs > 0
					&& (timestampMs - lastCleanTapTimestampMs) <= DoubleTapMaxIntervalMs
					&& ((localPoint.X - lastCleanTapPoint.X) * (localPoint.X - lastCleanTapPoint.X))
						+ ((localPoint.Y - lastCleanTapPoint.Y) * (localPoint.Y - lastCleanTapPoint.Y))
						<= DoubleTapMaxDistanceDip * DoubleTapMaxDistanceDip) {
					lastCleanTapTimestampMs = 0;
					outcome = TouchTapHoldOutcome.DoubleTap;
				} else {
					lastCleanTapTimestampMs = timestampMs;
					lastCleanTapPoint = localPoint;
					outcome = TouchTapHoldOutcome.Tap;
				}
			} else if (withinMove && holdMs >= LongPressHoldMs) {
				// 兜底：若计时器因 UI 线程短暂繁忙未先触发，抬手时仍触发长按菜单
				longPressFired = true;
				lastCleanTapTimestampMs = 0;
				outcome = TouchTapHoldOutcome.LongPress;
			}
		}

		if (activeTouchIds.Count == 0) {
			trackedTouchId = null;
			gestureCancelled = false;
			longPressFired = false;
		}
		return outcome;
	}

	public void CancelActiveGesture() {
		gestureCancelled = true;
		lastCleanTapTimestampMs = 0;
	}

	public void Reset() {
		activeTouchIds.Clear();
		trackedTouchId = null;
		gestureCancelled = false;
		longPressFired = false;
		lastCleanTapTimestampMs = 0;
	}
}

/// <summary>
/// 绑定到具体 WPF 控件的触屏手势识别适配器，负责计时器生命周期与坐标提取。
/// </summary>
internal sealed class TouchTapHoldRecognizer {
	private readonly UIElement owner;
	private readonly TouchTapHoldStateMachine state = new();
	private readonly DispatcherTimer holdTimer;
	private readonly Action<Point>? onTap;
	private readonly Action<Point>? onDoubleTap;
	private readonly Action<Point>? onLongPress;

	public TouchTapHoldRecognizer(
		UIElement owner,
		Action<Point>? onTap,
		Action<Point>? onDoubleTap,
		Action<Point>? onLongPress
	) {
		this.owner = owner;
		this.onTap = onTap;
		this.onDoubleTap = onDoubleTap;
		this.onLongPress = onLongPress;

		holdTimer = new DispatcherTimer {
			Interval = TimeSpan.FromMilliseconds(TouchTapHoldStateMachine.LongPressHoldMs),
		};
		holdTimer.Tick += OnHoldTimerTick;

		if (owner is FrameworkElement fe) {
			fe.IsVisibleChanged += (_, _) => {
				if (!fe.IsVisible) {
					Reset();
				}
			};
			fe.Unloaded += (_, _) => Reset();
		}
	}

	public void HandlePreviewTouchDown(TouchEventArgs e) {
		Point pos = e.GetTouchPoint(owner).Position;
		long nowMs = Environment.TickCount64;
		state.OnTouchDown(e.TouchDevice.Id, pos, nowMs);
		if (state.IsHoldingSingleTouch && onLongPress is not null) {
			holdTimer.Stop();
			holdTimer.Start();
		} else {
			holdTimer.Stop();
		}
	}

	public void HandlePreviewTouchMove(TouchEventArgs e) {
		Point pos = e.GetTouchPoint(owner).Position;
		if (state.OnTouchMove(e.TouchDevice.Id, pos)) {
			holdTimer.Stop();
		}
	}

	public void HandlePreviewTouchUp(TouchEventArgs e) {
		holdTimer.Stop();
		Point pos = e.GetTouchPoint(owner).Position;
		TouchTapHoldOutcome outcome = state.OnTouchUp(e.TouchDevice.Id, pos, Environment.TickCount64);
		switch (outcome) {
			case TouchTapHoldOutcome.Tap:
				onTap?.Invoke(pos);
				break;
			case TouchTapHoldOutcome.DoubleTap:
				onDoubleTap?.Invoke(pos);
				break;
			case TouchTapHoldOutcome.LongPress:
				onLongPress?.Invoke(pos);
				break;
		}
	}

	public void NotifyManipulationMovement() {
		holdTimer.Stop();
		state.CancelActiveGesture();
	}

	public void Reset() {
		holdTimer.Stop();
		state.Reset();
	}

	private void OnHoldTimerTick(object? sender, EventArgs e) {
		holdTimer.Stop();
		if (!owner.IsVisible) {
			state.Reset();
			return;
		}
		if (state.OnHoldTimerTick(Environment.TickCount64) == TouchTapHoldOutcome.LongPress) {
			onLongPress?.Invoke(state.TrackedDownPoint);
		}
	}
}
