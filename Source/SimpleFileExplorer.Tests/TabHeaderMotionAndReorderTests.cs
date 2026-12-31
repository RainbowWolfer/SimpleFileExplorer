using SimpleFileExplorer.Controls;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class TabHeaderMotionAndReorderTests {
	[Fact]
	public void TabReorderDropMath_ComputesInsertionSlotsAndEffectiveMovesAccurately() {
		(double Left, double Width)[] tabs = [
			(0.0, 120.0),
			(124.0, 120.0),
			(248.0, 120.0),
			(372.0, 120.0),
		];

		Assert.Equal(0, TabReorderDropMath.ComputeInsertionSlot(10.0, tabs));
		Assert.Equal(0, TabReorderDropMath.ComputeInsertionSlot(59.9, tabs));
		Assert.Equal(1, TabReorderDropMath.ComputeInsertionSlot(60.1, tabs));
		Assert.Equal(2, TabReorderDropMath.ComputeInsertionSlot(200.0, tabs));
		Assert.Equal(3, TabReorderDropMath.ComputeInsertionSlot(320.0, tabs));
		Assert.Equal(4, TabReorderDropMath.ComputeInsertionSlot(440.0, tabs));

		// 源索引 1 放回缝隙 1 或 2 均属原位无变化
		Assert.False(TabReorderDropMath.IsEffectiveMove(fromIndex: 1, insertSlot: 1, tabCount: 4));
		Assert.False(TabReorderDropMath.IsEffectiveMove(fromIndex: 1, insertSlot: 2, tabCount: 4));
		Assert.True(TabReorderDropMath.IsEffectiveMove(fromIndex: 1, insertSlot: 0, tabCount: 4));
		Assert.True(TabReorderDropMath.IsEffectiveMove(fromIndex: 1, insertSlot: 3, tabCount: 4));
		Assert.True(TabReorderDropMath.IsEffectiveMove(fromIndex: 1, insertSlot: 4, tabCount: 4));

		// 验证最终 Move 目标索引
		Assert.Equal(0, TabReorderDropMath.ComputeFinalTargetIndex(fromIndex: 3, insertSlot: 0, tabCount: 4));
		Assert.Equal(1, TabReorderDropMath.ComputeFinalTargetIndex(fromIndex: 3, insertSlot: 1, tabCount: 4));
		Assert.Equal(2, TabReorderDropMath.ComputeFinalTargetIndex(fromIndex: 0, insertSlot: 3, tabCount: 4));
		Assert.Equal(3, TabReorderDropMath.ComputeFinalTargetIndex(fromIndex: 0, insertSlot: 4, tabCount: 4));
	}

	[Fact]
	public void AnimatedCloseTab_SwitchesActiveTabImmediatelyAndSupportsRapidDoubleClose() {
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		TabAnimationStyle originalStyle = settings.TabAnimationStyle;
		try {
			settings.TabAnimationStyle = TabAnimationStyle.FluentRise;
			using MainWindowViewModel vm = MainWindowViewModel.CreateSingleTab("此电脑");

			ExplorerTabViewModel t2 = vm.OpenNewTab(ExplorerLocation.ThisPc, activate: true);
			ExplorerTabViewModel t3 = vm.OpenNewTab(ExplorerLocation.ThisPc, activate: true);
			Assert.True(t2.ConsumeEnterAnimation());
			Assert.False(t2.ConsumeEnterAnimation());
			Assert.True(t3.ConsumeEnterAnimation());

			Action? pendingT3Complete = null;
			Action? pendingT2Complete = null;
			vm.AnimateTabCloseRequested = (closingTab, done) => {
				if (ReferenceEquals(closingTab, t3)) {
					pendingT3Complete = done;
				} else if (ReferenceEquals(closingTab, t2)) {
					pendingT2Complete = done;
				} else {
					done();
				}
			};

			// 关闭 t3 时立刻切换激活项至 t2，且重复关闭 t3 被忽略
			vm.CloseTab(t3);
			Assert.True(t3.IsClosing);
			Assert.Same(t2, vm.ActiveTab);
			Assert.NotNull(pendingT3Complete);
			vm.CloseTab(t3);

			// 在 t3 动画尚未完成前连续关闭 t2，应立刻切换激活项至 t1
			vm.CloseTab(t2);
			Assert.True(t2.IsClosing);
			Assert.NotSame(t2, vm.ActiveTab);
			Assert.NotSame(t3, vm.ActiveTab);
			Assert.NotNull(pendingT2Complete);

			// 动画结束后完成移除与销毁
			pendingT3Complete!();
			pendingT2Complete!();
			Assert.Single(vm.Tabs);
			Assert.DoesNotContain(t2, vm.Tabs);
			Assert.DoesNotContain(t3, vm.Tabs);
		} finally {
			settings.TabAnimationStyle = originalStyle;
		}
	}
}
