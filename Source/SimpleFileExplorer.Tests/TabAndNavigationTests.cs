using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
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

	[Fact]
	public async Task FolderSelectionMemory_PersistsAcrossRestartRestoresMultiSelectAndPrioritizesGoUpChild() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_SelMem_" + Guid.NewGuid().ToString("N"));
		string dirA = Path.Combine(sandbox, "DirA");
		string sub1 = Path.Combine(dirA, "Sub1");
		string dirB = Path.Combine(sandbox, "DirB");
		_ = Directory.CreateDirectory(sub1);
		_ = Directory.CreateDirectory(dirB);

		string fileAlpha = Path.Combine(dirA, "alpha.txt");
		string fileBeta = Path.Combine(dirA, "beta.txt");
		string fileGamma = Path.Combine(dirA, "gamma.txt");
		string sub1ChildA = Path.Combine(sub1, "child_a.txt");
		string sub1ChildB = Path.Combine(sub1, "child_b.txt");
		string dirBOne = Path.Combine(dirB, "one.bin");
		string dirBTwo = Path.Combine(dirB, "two.bin");

		await File.WriteAllTextAsync(fileAlpha, "1");
		await File.WriteAllTextAsync(fileBeta, "2");
		await File.WriteAllTextAsync(fileGamma, "3");
		await File.WriteAllTextAsync(sub1ChildA, "4");
		await File.WriteAllTextAsync(sub1ChildB, "5");
		await File.WriteAllTextAsync(dirBOne, "6");
		await File.WriteAllTextAsync(dirBTwo, "7");

		string memoryJsonPath = Path.Combine(sandbox, "FolderSelectionMemory.json");
		bool prevRemember = AppSettingsService.Instance.Model.RememberFolderSelection;
		AppSettingsService.Instance.Model.RememberFolderSelection = true;

		try {
			// 第 1 次运行会话：记录多选、子目录进出与窗口关闭落盘
			using (FolderSelectionMemoryService mem1 = new(memoryJsonPath)) {
				double simulatedVertical = 0.0;
				using MainWindowViewModel vm1 = new(mem1);
				vm1.QueryCurrentScrollOffsets = () => (0.0, simulatedVertical);

				await vm1.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(sub1), recordHistory: false, syncTree: false);
				int idxChildB = FindIndex(vm1.CurrentEntries, sub1ChildB);
				Assert.True(idxChildB >= 0);
				vm1.ActiveSelectionModel.SelectSingle(idxChildB);

				// 按返回上级（GoUp）：返回 DirA 时必须优先聚焦刚退出的子文件夹 Sub1
				vm1.GoUp();
				await WaitNavigationIdleAsync(vm1, ExplorerLocation.FromLocalPath(dirA));
				Assert.Equal(sub1, vm1.ActiveTab!.GetFocusedItemPath(), ignoreCase: true);

				// 通过普通导航重新进入 Sub1（非前进/后退栈）：必须恢复上次在 Sub1 选中的 child_b.txt
				await vm1.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(sub1), recordHistory: true, syncTree: false);
				Assert.Equal(sub1ChildB, vm1.ActiveTab.GetFocusedItemPath(), ignoreCase: true);

				// 跳到 DirA 多选 beta.txt + gamma.txt 并设置滚动偏移 168.0
				await vm1.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(dirA), recordHistory: true, syncTree: false);
				int idxBeta = FindIndex(vm1.CurrentEntries, fileBeta);
				int idxGamma = FindIndex(vm1.CurrentEntries, fileGamma);
				vm1.ActiveSelectionModel.SelectSingle(idxBeta);
				vm1.ActiveSelectionModel.ToggleAt(idxGamma);
				simulatedVertical = 168.0;

				// 跳到 DirB 选中 two.bin，然后模拟关闭软件同步落盘
				await vm1.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(dirB), recordHistory: true, syncTree: false);
				simulatedVertical = 0.0;
				int idxTwo = FindIndex(vm1.CurrentEntries, dirBTwo);
				vm1.ActiveSelectionModel.SelectSingle(idxTwo);
				vm1.FlushActiveSelectionMemory();
			}

			Assert.True(File.Exists(memoryJsonPath));

			// 第 2 次运行会话（模拟重启软件从 JSON 重新加载记忆）
			using (FolderSelectionMemoryService mem2 = new(memoryJsonPath)) {
				Assert.True(mem2.RememberedFolderCount >= 3);
				using MainWindowViewModel vm2 = new(mem2);

				// 重启后首次进入 DirA：精确还原多选（beta.txt + gamma.txt）、焦点项（gamma.txt）与滚动偏移（168.0）
				await vm2.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(dirA), recordHistory: false, syncTree: false);
				Assert.Equal(2, vm2.ActiveSelectionModel.SelectedCount);
				Assert.Equal(fileGamma, vm2.ActiveTab!.GetFocusedItemPath(), ignoreCase: true);
				Assert.Equal(168.0, vm2.ActiveTab.VerticalScrollOffset);
				List<FileEntry> restoredMulti = vm2.ActiveSelectionModel.GetSelectedEntries(vm2.CurrentEntries);
				Assert.Contains(restoredMulti, e => string.Equals(e.FullPath, fileBeta, StringComparison.OrdinalIgnoreCase));
				Assert.Contains(restoredMulti, e => string.Equals(e.FullPath, fileGamma, StringComparison.OrdinalIgnoreCase));

				// 逆流程 1：外部删除了 DirB 上次记忆的 two.bin，再次进入 DirB 应安全回退选中首项 one.bin 而非空选
				File.Delete(dirBTwo);
				await vm2.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(dirB), recordHistory: true, syncTree: false);
				Assert.Equal(1, vm2.ActiveSelectionModel.SelectedCount);
				Assert.Equal(dirBOne, vm2.ActiveTab.GetFocusedItemPath(), ignoreCase: true);

				// 逆流程 2：关闭“记住目录选中项”开关后，无论是普通跳转还是后退（GoBack），均不再恢复历史记忆项，统一回首项
				AppSettingsService.Instance.Model.RememberFolderSelection = false;
				await vm2.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(sub1), recordHistory: true, syncTree: false);
				Assert.Equal(1, vm2.ActiveSelectionModel.SelectedCount);
				Assert.Equal(0, vm2.ActiveSelectionModel.FocusedIndex);

				vm2.GoBack();
				await WaitNavigationIdleAsync(vm2, ExplorerLocation.FromLocalPath(dirB));
				Assert.Equal(0, vm2.ActiveSelectionModel.FocusedIndex);
			}
		} finally {
			AppSettingsService.Instance.Model.RememberFolderSelection = prevRemember;
			try {
				Directory.Delete(sandbox, recursive: true);
			} catch {
			}
		}
	}

	private static int FindIndex(FileEntry[] entries, string fullPath) {
		for (int i = 0; i < entries.Length; i++) {
			if (string.Equals(entries[i].FullPath, fullPath, StringComparison.OrdinalIgnoreCase)) {
				return i;
			}
		}
		return -1;
	}

	private static async Task WaitNavigationIdleAsync(MainWindowViewModel vm, ExplorerLocation expectedLocation) {
		for (int i = 0; i < 60; i++) {
			ExplorerTabViewModel? tab = vm.ActiveTab;
			if (tab is not null && tab.HasLoadedOnce && !tab.IsLoading && tab.CurrentLocation == expectedLocation) {
				return;
			}
			await Task.Delay(15);
		}
	}
}
