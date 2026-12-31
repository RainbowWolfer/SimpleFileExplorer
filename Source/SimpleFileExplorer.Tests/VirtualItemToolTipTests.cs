using SimpleFileExplorer.Controls;
using System;
using System.Windows;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class VirtualItemToolTipTests {
	[Fact]
	public void UpdateHover_SwitchingItemsWhileOpen_ClosesOldAndSchedulesFastReshow() {
		VirtualItemToolTipState state = new();

		VirtualToolTipDecision first = state.UpdateHover("row:0", "Alpha.txt", new Point(20, 40), nowTickMs: 1000);
		Assert.Equal(VirtualToolTipActionKind.ScheduleShow, first.Kind);
		Assert.Equal(VirtualItemToolTipState.InitialShowDelayMs, first.DelayMs);

		VirtualToolTipDecision opened = state.OnShowTimerElapsed();
		Assert.Equal(VirtualToolTipActionKind.OpenNow, opened.Kind);
		Assert.Equal("Alpha.txt", opened.Content);
		Assert.True(state.IsOpen);

		VirtualToolTipDecision switched = state.UpdateHover("row:1", "Beta.txt", new Point(20, 68), nowTickMs: 1800);
		Assert.Equal(VirtualToolTipActionKind.CloseAndScheduleShow, switched.Kind);
		Assert.Equal(VirtualItemToolTipState.FastReshowDelayMs, switched.DelayMs);
		Assert.False(state.IsOpen);

		VirtualToolTipDecision reopened = state.OnShowTimerElapsed();
		Assert.Equal(VirtualToolTipActionKind.OpenNow, reopened.Kind);
		Assert.Equal("Beta.txt", reopened.Content);
		Assert.True(state.IsOpen);
	}

	[Fact]
	public void AutoHideTimeout_AllowsToolTipToReappearWhenMovingToAnotherItem() {
		VirtualItemToolTipState state = new();

		_ = state.UpdateHover("row:0", "Alpha.txt", new Point(20, 40), nowTickMs: 1000);
		_ = state.OnShowTimerElapsed();
		Assert.True(state.IsOpen);

		// 停留超时后关闭当前项，继续在同项微移不反复重弹
		VirtualToolTipDecision timedOut = state.OnAutoHideTimerElapsed();
		Assert.Equal(VirtualToolTipActionKind.CloseAndCancel, timedOut.Kind);
		Assert.False(state.IsOpen);

		VirtualToolTipDecision sameRowMove = state.OnPointerMovedInCurrentItem(new Point(28, 40), nowTickMs: 12000);
		Assert.Equal(VirtualToolTipActionKind.None, sameRowMove.Kind);

		// 移动到新行后必须重新进入展示调度，绝不永久失效
		VirtualToolTipDecision nextRow = state.UpdateHover("row:2", "Gamma.txt", new Point(20, 96), nowTickMs: 12500);
		Assert.Equal(VirtualToolTipActionKind.ScheduleShow, nextRow.Kind);
		Assert.Equal(VirtualItemToolTipState.InitialShowDelayMs, nextRow.DelayMs);

		VirtualToolTipDecision reopened = state.OnShowTimerElapsed();
		Assert.Equal(VirtualToolTipActionKind.OpenNow, reopened.Kind);
		Assert.Equal("Gamma.txt", reopened.Content);
	}

	[Fact]
	public void RefreshContentIfMatching_UpdatesOpenContentInPlaceWithoutResurrectingHiddenTip() {
		VirtualItemToolTipState state = new();

		_ = state.UpdateHover("dir:A", "FolderA", new Point(30, 50), nowTickMs: 1000);
		_ = state.OnShowTimerElapsed();

		VirtualToolTipDecision liveUpdate = state.RefreshContentIfMatching("dir:A", "FolderA\n大小: 12 MB");
		Assert.Equal(VirtualToolTipActionKind.UpdateOpenContent, liveUpdate.Kind);
		Assert.Equal("FolderA\n大小: 12 MB", liveUpdate.Content);

		VirtualToolTipDecision mismatchUpdate = state.RefreshContentIfMatching("dir:B", "FolderB");
		Assert.Equal(VirtualToolTipActionKind.None, mismatchUpdate.Kind);

		_ = state.OnAutoHideTimerElapsed();
		VirtualToolTipDecision afterTimeoutUpdate = state.RefreshContentIfMatching("dir:A", "FolderA\n大小: 15 MB");
		Assert.Equal(VirtualToolTipActionKind.None, afterTimeoutUpdate.Kind);
		Assert.False(state.IsOpen);
	}

	[Fact]
	public void LargeHorizontalMoveWithinSameWideRow_RepositionsToolTipNearCursor() {
		VirtualItemToolTipState state = new();

		_ = state.UpdateHover("row:0", "WideRow.bin", new Point(20, 40), nowTickMs: 1000);
		_ = state.OnShowTimerElapsed();
		Assert.True(state.IsOpen);

		// 小幅抖动保持原地不动
		VirtualToolTipDecision slightMove = state.OnPointerMovedInCurrentItem(new Point(40, 42), nowTickMs: 1200);
		Assert.Equal(VirtualToolTipActionKind.None, slightMove.Kind);

		// 跨列大幅水平移动超过阈值时关闭并在新光标位置重开
		VirtualToolTipDecision farMove = state.OnPointerMovedInCurrentItem(new Point(220, 42), nowTickMs: 1400);
		Assert.Equal(VirtualToolTipActionKind.CloseAndScheduleShow, farMove.Kind);
		Assert.Equal(VirtualItemToolTipState.FastReshowDelayMs, farMove.DelayMs);
	}

	[Fact]
	public void HideAndNullHover_ClearActiveStateCleanly() {
		VirtualItemToolTipState state = new();

		_ = state.UpdateHover("row:0", "Alpha.txt", new Point(10, 10), nowTickMs: 100);
		_ = state.OnShowTimerElapsed();

		VirtualToolTipDecision emptyHover = state.UpdateHover(null, null, new Point(10, 400), nowTickMs: 300);
		Assert.Equal(VirtualToolTipActionKind.CloseAndCancel, emptyHover.Kind);
		Assert.Null(state.ActiveItemKey);
		Assert.False(state.IsOpen);

		// 离开到空白区后的短窗口内再次移回行上可正常调度显示
		VirtualToolTipDecision backToRow = state.UpdateHover("row:0", "Alpha.txt", new Point(10, 10), nowTickMs: 500);
		Assert.Equal(VirtualToolTipActionKind.ScheduleShow, backToRow.Kind);
		Assert.Equal(VirtualItemToolTipState.FastReshowDelayMs, backToRow.DelayMs);
	}

	[Fact]
	public void EmptyOrWhitespaceToolTips_AreSuppressedGloballyAndInVirtualState_AndAddressPopupsDisableFadeOverlap() {
		VirtualItemToolTipState state = new();
		VirtualToolTipDecision blankHover = state.UpdateHover("row:0", "   \t  ", new Point(12, 18), nowTickMs: 100);
		Assert.Equal(VirtualToolTipActionKind.None, blankHover.Kind);
		Assert.False(state.IsShowScheduled);
		Assert.False(state.IsOpen);

		Assert.True(App.ShouldSuppressEmptyToolTipObject(null));
		Assert.True(App.ShouldSuppressEmptyToolTipObject(string.Empty));
		Assert.True(App.ShouldSuppressEmptyToolTipObject("   \r\n "));
		Assert.False(App.ShouldSuppressEmptyToolTipObject("01_Landscape_Hero.png"));

		Exception? staFailure = null;
		System.Threading.Thread staThread = new(() => {
			try {
				System.Windows.Controls.ToolTip emptyTip = new() { Content = string.Empty };
				System.Windows.Controls.ToolTip blankBlockTip = new() {
					Content = new System.Windows.Controls.TextBlock { Text = "  " },
				};
				System.Windows.Controls.ToolTip validTip = new() {
					Content = new System.Windows.Controls.TextBlock { Text = "完整路径" },
				};

				Assert.True(App.ShouldSuppressEmptyToolTipObject(emptyTip));
				Assert.True(App.ShouldSuppressEmptyToolTipObject(blankBlockTip));
				Assert.False(App.ShouldSuppressEmptyToolTipObject(validTip));

				SmartAddressBar bar = new();
				System.Windows.Controls.Primitives.Popup? autoPopup = bar.FindName("AutoCompletePopup") as System.Windows.Controls.Primitives.Popup;
				System.Windows.Controls.Primitives.Popup? errPopup = bar.FindName("ErrorHintPopup") as System.Windows.Controls.Primitives.Popup;
				Assert.NotNull(autoPopup);
				Assert.NotNull(errPopup);
				Assert.Equal(System.Windows.Controls.Primitives.PopupAnimation.None, autoPopup!.PopupAnimation);
				Assert.Equal(System.Windows.Controls.Primitives.PopupAnimation.None, errPopup!.PopupAnimation);
			} catch (Exception ex) {
				staFailure = ex;
			}
		});
		staThread.SetApartmentState(System.Threading.ApartmentState.STA);
		staThread.Start();
		staThread.Join();

		if (staFailure is not null) {
			throw new Xunit.Sdk.XunitException($"STA assertion failed: {staFailure}");
		}
	}
}
