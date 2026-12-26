using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class TabAndNavigationTests {
	[Fact]
	public void TabNavigationHistory_SupportsBackForwardMultiStepJumpsAndBranchReset() {
		TabNavigationHistory history = new();
		ExplorerLocation loc0 = ExplorerLocation.ThisPc;
		ExplorerLocation loc1 = ExplorerLocation.FromLocalPath(@"D:\");
		ExplorerLocation loc2 = ExplorerLocation.FromLocalPath(@"D:\Source");
		ExplorerLocation loc3 = ExplorerLocation.FromLocalPath(@"D:\Source\repos");

		history.RecordBeforeNavigate(new NavigationHistoryEntry(loc0, @"D:\", 0.0), loc1);
		history.RecordBeforeNavigate(new NavigationHistoryEntry(loc1, @"D:\Source", 28.0), loc2);
		history.RecordBeforeNavigate(new NavigationHistoryEntry(loc2, @"D:\Source\repos", 84.0), loc3);

		Assert.True(history.CanGoBack);
		Assert.False(history.CanGoForward);
		Assert.Equal(3, history.BackStack.Count);

		// 单步后退：从 loc3 回到 loc2，精确还原焦点与滚动偏移
		Assert.True(history.TryGoBack(new NavigationHistoryEntry(loc3, @"D:\Source\repos\App", 140.0), out NavigationHistoryEntry back1));
		Assert.Equal(loc2, back1.Location);
		Assert.Equal(@"D:\Source\repos", back1.FocusedItemPath);
		Assert.Equal(84.0, back1.VerticalOffset);
		Assert.True(history.CanGoForward);

		// 跨两步直接跳回最早的 loc0（索引 0），中间 loc1 应进入前进栈
		Assert.True(history.TryJumpToBackIndex(0, new NavigationHistoryEntry(loc2, @"D:\Source\repos", 84.0), out NavigationHistoryEntry jumpedBack));
		Assert.Equal(loc0, jumpedBack.Location);
		Assert.False(history.CanGoBack);
		Assert.Equal(3, history.ForwardStack.Count);

		// 前进一步应回到 loc1
		Assert.True(history.TryGoForward(new NavigationHistoryEntry(loc0, @"D:\", 0.0), out NavigationHistoryEntry fwd1));
		Assert.Equal(loc1, fwd1.Location);
		Assert.Equal(28.0, fwd1.VerticalOffset);

		// 从 loc1 导航到全新分支 D:\Games，前进栈应被清空
		ExplorerLocation branchLoc = ExplorerLocation.FromLocalPath(@"D:\Games");
		history.RecordBeforeNavigate(new NavigationHistoryEntry(loc1, null, 0.0), branchLoc);
		Assert.False(history.CanGoForward);
		Assert.Equal(2, history.BackStack.Count);
	}

	[Fact]
	public void MainWindowViewModel_MultiTabLifecycleLockingAndCloseLastTabReset() {
		MainWindowViewModel vm = MainWindowViewModel.CreateSingleTab(@"C:\");
		Assert.Single(vm.Tabs);

		// 关闭唯一的标签页：不关闭窗口，而是自动重置回“此电脑”
		vm.CloseTab(vm.Tabs[0]);
		Assert.Single(vm.Tabs);
		Assert.Equal(ExplorerLocation.ThisPc, vm.ActiveTab!.CurrentLocation);

		// 新建另外 3 个标签页（共 4 个）
		ExplorerTabViewModel tab1 = vm.Tabs[0];
		ExplorerTabViewModel tab2 = vm.OpenNewTab(ExplorerLocation.FromLocalPath(@"C:\Windows"), activate: true);
		ExplorerTabViewModel tab3 = vm.OpenNewTab(ExplorerLocation.FromLocalPath(@"C:\Users"), activate: true);
		ExplorerTabViewModel tab4 = vm.OpenNewTab(ExplorerLocation.QuickAccess, activate: true);

		Assert.Equal(4, vm.Tabs.Count);
		Assert.Same(tab4, vm.ActiveTab);

		// Ctrl+1 切首项，Ctrl+9 切末项，Ctrl+Tab 循环切换
		vm.ActivateTabByNumberShortcut(1);
		Assert.Same(tab1, vm.ActiveTab);
		vm.ActivateTabByNumberShortcut(9);
		Assert.Same(tab4, vm.ActiveTab);
		vm.SwitchRelativeTab(1);
		Assert.Same(tab1, vm.ActiveTab);

		// 锁定 tab2 后尝试关闭：应被锁定保护拒绝关闭
		vm.ToggleTabLock(tab2);
		Assert.True(tab2.IsLocked);
		vm.CloseTab(tab2);
		Assert.Equal(4, vm.Tabs.Count);

		// 以 tab1 为基准“关闭右侧标签页”：未锁定的 tab3、tab4 被关闭，已锁定的 tab2 保留
		vm.CloseTabsToRight(tab1);
		Assert.Equal(2, vm.Tabs.Count);
		Assert.Contains(tab1, vm.Tabs);
		Assert.Contains(tab2, vm.Tabs);
	}

	[Fact]
	public async Task SubmitAddressInput_FilePathNavigatesToParentAndSelectsTargetFile() {
		string tempDir = Path.Combine(Path.GetTempPath(), "SFE_Addr_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(tempDir);
		string fileA = Path.Combine(tempDir, "alpha.txt");
		string fileB = Path.Combine(tempDir, "target_note.md");
		await File.WriteAllTextAsync(fileA, "a");
		await File.WriteAllTextAsync(fileB, "b");

		try {
			MainWindowViewModel vm = MainWindowViewModel.CreateSingleTab("此电脑");
			vm.SubmitAddressInput(fileB);

			// 等待异步目录枚举完成
			for (int i = 0; i < 40 && (!vm.ActiveTab!.HasLoadedOnce || vm.ActiveTab.IsLoading || vm.ActiveTab.CurrentLocation.Kind == LocationKind.ThisPc); i++) {
				await Task.Delay(25);
			}

			Assert.Equal(ExplorerLocation.FromLocalPath(tempDir), vm.CurrentLocation);
			Assert.Equal(fileB, vm.ActiveTab!.GetFocusedItemPath(), ignoreCase: true);
		} finally {
			try {
				Directory.Delete(tempDir, recursive: true);
			} catch {
			}
		}
	}

	[Fact]
	public void DetailsColumnLayout_ExportAndApplySnapshots_RoundtripsCleanly() {
		DetailsColumnLayout source = new();
		source.SetColumnWidth(DetailsColumnKind.Name, 388.0);
		_ = source.ToggleColumnVisibility(DetailsColumnKind.CreatedTime);

		source.SetMode(isThisPcMode: true);
		source.SetColumnWidth(DetailsColumnKind.DriveUsageBar, 240.0);

		(List<ColumnStateSnapshot> dirCols, List<ColumnStateSnapshot> pcCols) = source.ExportSnapshots();

		DetailsColumnLayout restored = new();
		restored.ApplySnapshots(dirCols, pcCols);

		Assert.DoesNotContain(restored.VisibleColumns, c => c.Kind == DetailsColumnKind.CreatedTime);
		Assert.Contains(restored.VisibleColumns, c => c.Kind == DetailsColumnKind.Name && Math.Abs(c.Width - 388.0) < 0.1);

		restored.SetMode(isThisPcMode: true);
		Assert.Contains(restored.VisibleColumns, c => c.Kind == DetailsColumnKind.DriveUsageBar && Math.Abs(c.Width - 240.0) < 0.1);
	}
}
