using SimpleFileExplorer.Controls;
using System.Windows;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class TouchGestureTests {
	[Fact]
	public void TouchTapHoldStateMachine_SingleTapAndDoubleTap_RecognizedCleanly() {
		TouchTapHoldStateMachine sm = new();
		Point p1 = new(120.0, 80.0);

		sm.OnTouchDown(1, p1, timestampMs: 1000);
		Assert.True(sm.HasActiveTouch);
		Assert.True(sm.IsHoldingSingleTouch);

		// 轻微抖动（< 12 DIP）不打断轻点识别
		Assert.False(sm.OnTouchMove(1, new Point(124.0, 83.0)));
		TouchTapHoldOutcome first = sm.OnTouchUp(1, new Point(124.0, 83.0), timestampMs: 1120);
		Assert.Equal(TouchTapHoldOutcome.Tap, first);
		Assert.False(sm.HasActiveTouch);

		// 450ms 内且在 28 DIP 半径内第二次轻点 -> 识别为双击
		sm.OnTouchDown(2, new Point(126.0, 84.0), timestampMs: 1320);
		TouchTapHoldOutcome second = sm.OnTouchUp(2, new Point(126.0, 84.0), timestampMs: 1410);
		Assert.Equal(TouchTapHoldOutcome.DoubleTap, second);

		// 双击完成后状态清空，紧接着再点应重新作为单击而非连续双击
		sm.OnTouchDown(3, new Point(126.0, 84.0), timestampMs: 1550);
		TouchTapHoldOutcome third = sm.OnTouchUp(3, new Point(126.0, 84.0), timestampMs: 1620);
		Assert.Equal(TouchTapHoldOutcome.Tap, third);
	}

	[Fact]
	public void TouchTapHoldStateMachine_LongPress_TriggersContextMenuAndSuppressesTapOnLift() {
		TouchTapHoldStateMachine sm = new();
		Point p = new(200.0, 150.0);

		sm.OnTouchDown(1, p, timestampMs: 5000);
		// 未达 550ms 不触发
		Assert.Equal(TouchTapHoldOutcome.None, sm.OnHoldTimerTick(timestampMs: 5400));
		// 达到 550ms 触发长按
		Assert.Equal(TouchTapHoldOutcome.LongPress, sm.OnHoldTimerTick(timestampMs: 5560));
		Assert.False(sm.IsHoldingSingleTouch);

		// 重复 Tick 或抬手均不再重复触发
		Assert.Equal(TouchTapHoldOutcome.None, sm.OnHoldTimerTick(timestampMs: 5700));
		Assert.Equal(TouchTapHoldOutcome.None, sm.OnTouchUp(1, p, timestampMs: 5800));
	}

	[Fact]
	public void TouchTapHoldStateMachine_SwipeAndMultiTouchPinch_CancelTapAndLongPress() {
		TouchTapHoldStateMachine sm = new();

		// 1. 滑动超过 12 DIP：立即取消轻点与长按
		sm.OnTouchDown(1, new Point(100.0, 200.0), timestampMs: 1000);
		Assert.True(sm.OnTouchMove(1, new Point(100.0, 175.0)));
		Assert.False(sm.IsHoldingSingleTouch);
		Assert.Equal(TouchTapHoldOutcome.None, sm.OnHoldTimerTick(timestampMs: 2000));
		Assert.Equal(TouchTapHoldOutcome.None, sm.OnTouchUp(1, new Point(100.0, 175.0), timestampMs: 2100));

		// 2. 双指捏合：第二指落下即取消轻点与长按，两指先后抬起均不误触发
		sm.OnTouchDown(10, new Point(100.0, 100.0), timestampMs: 3000);
		sm.OnTouchDown(11, new Point(220.0, 100.0), timestampMs: 3050);
		Assert.False(sm.IsHoldingSingleTouch);
		Assert.Equal(TouchTapHoldOutcome.None, sm.OnHoldTimerTick(timestampMs: 3800));
		Assert.Equal(TouchTapHoldOutcome.None, sm.OnTouchUp(11, new Point(260.0, 100.0), timestampMs: 3850));
		Assert.Equal(TouchTapHoldOutcome.None, sm.OnTouchUp(10, new Point(60.0, 100.0), timestampMs: 3900));
		Assert.False(sm.HasActiveTouch);
	}

	[Fact]
	public void TouchTapHoldStateMachine_FarApartQuickTaps_DoNotMergeIntoDoubleTap() {
		TouchTapHoldStateMachine sm = new();

		sm.OnTouchDown(1, new Point(50.0, 50.0), timestampMs: 1000);
		Assert.Equal(TouchTapHoldOutcome.Tap, sm.OnTouchUp(1, new Point(50.0, 50.0), timestampMs: 1080));

		// 快速连续点到另一行（距离 > 28 DIP）-> 仍是独立单击而非误双击打开
		sm.OnTouchDown(2, new Point(50.0, 110.0), timestampMs: 1200);
		Assert.Equal(TouchTapHoldOutcome.Tap, sm.OnTouchUp(2, new Point(50.0, 110.0), timestampMs: 1280));
	}
}
