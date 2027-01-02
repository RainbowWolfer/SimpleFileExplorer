using SimpleFileExplorer.Controls;
using SimpleFileExplorer.Framework.Controls;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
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
	public async Task FolderSelectionMemory_RemembersOnlySuccessfullyEnteredOrOpenedItemsAcrossRestart() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_SelMem_" + Guid.NewGuid().ToString("N"));
		string dirA = Path.Combine(sandbox, "DirA");
		string sub1 = Path.Combine(dirA, "Sub1");
		string sub1Renamed = Path.Combine(dirA, "Sub1_Renamed");
		string sub2 = Path.Combine(dirA, "Sub2");
		string subMissing = Path.Combine(dirA, "SubMissing");
		string dirB = Path.Combine(sandbox, "DirB");
		_ = Directory.CreateDirectory(sub1);
		_ = Directory.CreateDirectory(sub2);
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
			// 第 1 次运行会话：验证仅在成功进入/打开（Enter/双击/新标签）时记录默认选中项
			using (FolderSelectionMemoryService mem1 = new(memoryJsonPath)) {
				double simulatedVertical = 0.0;
				bool launchResult = true;
				using MainWindowViewModel vm1 = new(mem1) {
					QueryCurrentScrollOffsets = () => (0.0, simulatedVertical),
					ExternalFileLauncherOverride = _ => launchResult,
				};

				// 进入 DirA 并把滚动位置设为 168，单纯多选 beta + gamma 但不 Enter，离开时不应记录
				await vm1.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(dirA), recordHistory: false, syncTree: false);
				int idxBeta = FindIndex(vm1.CurrentEntries, fileBeta);
				int idxGamma = FindIndex(vm1.CurrentEntries, fileGamma);
				vm1.ActiveSelectionModel.SelectSingle(idxBeta);
				vm1.ActiveSelectionModel.ToggleAt(idxGamma);
				simulatedVertical = 168.0;
				await vm1.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(dirB), recordHistory: true, syncTree: false);
				Assert.False(mem1.TryGet(ExplorerLocation.FromLocalPath(dirA), out _));

				// 返回 DirA 后对 Sub1 执行 Enter（ActivateItem）成功进入，应记录 Sub1 与当时滚动偏移 168.0
				simulatedVertical = 168.0;
				await vm1.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(dirA), recordHistory: true, syncTree: false);
				int idxSub1 = FindIndex(vm1.CurrentEntries, sub1);
				Assert.True(idxSub1 >= 0);
				vm1.ActivateItem(vm1.CurrentEntries[idxSub1]);
				await WaitNavigationIdleAsync(vm1, ExplorerLocation.FromLocalPath(sub1));
				Assert.True(mem1.TryGet(ExplorerLocation.FromLocalPath(dirA), out FolderSelectionSnapshot dirASnap));
				Assert.Equal(sub1, dirASnap.FocusedPath, ignoreCase: true);
				Assert.Equal(168.0, dirASnap.VerticalOffset);

				// 在 Sub1 中打开 child_b.txt（成功）-> 应记录 child_b.txt；之后仅单击 child_a.txt 不得覆盖
				int idxChildA = FindIndex(vm1.CurrentEntries, sub1ChildA);
				int idxChildB = FindIndex(vm1.CurrentEntries, sub1ChildB);
				Assert.True(idxChildA >= 0 && idxChildB >= 0);
				vm1.ActivateItem(vm1.CurrentEntries[idxChildB]);
				vm1.ActiveSelectionModel.SelectSingle(idxChildA);
				Assert.True(mem1.TryGet(ExplorerLocation.FromLocalPath(sub1), out FolderSelectionSnapshot sub1Snap));
				Assert.Equal(sub1ChildB, sub1Snap.FocusedPath, ignoreCase: true);

				// 逆流程 1：对 child_a.txt 执行 Enter 但外部启动器返回失败，不得覆盖 Sub1 已记住的 child_b.txt
				launchResult = false;
				vm1.ActivateItem(vm1.CurrentEntries[idxChildA]);
				Assert.True(mem1.TryGet(ExplorerLocation.FromLocalPath(sub1), out sub1Snap));
				Assert.Equal(sub1ChildB, sub1Snap.FocusedPath, ignoreCase: true);

				// 返回上级（GoUp）：返回 DirA 时优先聚焦刚退出的 Sub1
				simulatedVertical = 0.0;
				vm1.GoUp();
				await WaitNavigationIdleAsync(vm1, ExplorerLocation.FromLocalPath(dirA));
				Assert.Equal(sub1, vm1.ActiveTab!.GetFocusedItemPath(), ignoreCase: true);

				// 仅在 DirA 多选 beta + gamma 并切到 DirB、刷新落盘，绝不能覆盖 DirA 已记住的 Sub1
				vm1.ActiveSelectionModel.SelectSingle(FindIndex(vm1.CurrentEntries, fileBeta));
				vm1.ActiveSelectionModel.ToggleAt(FindIndex(vm1.CurrentEntries, fileGamma));
				await vm1.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(dirB), recordHistory: true, syncTree: false);
				vm1.ActiveSelectionModel.SelectSingle(FindIndex(vm1.CurrentEntries, dirBTwo));
				vm1.FlushActiveSelectionMemory();
				Assert.True(mem1.TryGet(ExplorerLocation.FromLocalPath(dirA), out dirASnap));
				Assert.Equal(sub1, dirASnap.FocusedPath, ignoreCase: true);
				Assert.False(mem1.TryGet(ExplorerLocation.FromLocalPath(dirB), out _));

				// 逆流程 2：Enter 一个已不存在的子文件夹（加载失败），不得覆盖 DirA 已记住的 Sub1
				await vm1.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(dirA), recordHistory: true, syncTree: false);
				FileEntry missingEntry = new("SubMissing", subMissing, string.Empty, FileEntryKind.Directory, FileAttributes.Directory, 0, DateTime.UtcNow, DateTime.UtcNow);
				vm1.ActivateItem(missingEntry);
				await WaitNavigationIdleAsync(vm1, ExplorerLocation.FromLocalPath(subMissing));
				Assert.True(vm1.ActiveTab.IsErrorState);
				Assert.True(mem1.TryGet(ExplorerLocation.FromLocalPath(dirA), out dirASnap));
				Assert.Equal(sub1, dirASnap.FocusedPath, ignoreCase: true);

				// 逆流程 3：原位重命名无关文件 alpha.txt 不影响 Sub1；重命名已记忆的 Sub1 -> Sub1_Renamed 自动迁移记忆路径
				await vm1.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(dirA), recordHistory: true, syncTree: false);
				await vm1.CommitInlineRenameAsync(fileAlpha, "alpha_2.txt");
				Assert.True(mem1.TryGet(ExplorerLocation.FromLocalPath(dirA), out dirASnap));
				Assert.Equal(sub1, dirASnap.FocusedPath, ignoreCase: true);
				await vm1.CommitInlineRenameAsync(sub1, "Sub1_Renamed");
				Assert.True(mem1.TryGet(ExplorerLocation.FromLocalPath(dirA), out dirASnap));
				Assert.Equal(sub1Renamed, dirASnap.FocusedPath, ignoreCase: true);

				// 逆流程 4：Ctrl+Enter / 新标签页打开：不存在的目标不覆盖，存在的 Sub2 加载成功后更新为 Sub2
				ExplorerTabViewModel missingTab = vm1.OpenLocationFromActiveListInNewTab(ExplorerLocation.FromLocalPath(subMissing), activate: false);
				await WaitTabNavigationIdleAsync(missingTab, ExplorerLocation.FromLocalPath(subMissing));
				Assert.True(missingTab.IsErrorState);
				Assert.True(mem1.TryGet(ExplorerLocation.FromLocalPath(dirA), out dirASnap));
				Assert.Equal(sub1Renamed, dirASnap.FocusedPath, ignoreCase: true);

				ExplorerTabViewModel sub2Tab = vm1.OpenLocationFromActiveListInNewTab(ExplorerLocation.FromLocalPath(sub2), activate: false);
				await WaitTabNavigationIdleAsync(sub2Tab, ExplorerLocation.FromLocalPath(sub2));
				Assert.False(sub2Tab.IsErrorState);
				Assert.True(mem1.TryGet(ExplorerLocation.FromLocalPath(dirA), out dirASnap));
				Assert.Equal(sub2, dirASnap.FocusedPath, ignoreCase: true);

				// 最后显式 Enter 回 Sub1_Renamed 以便验证重启恢复
				vm1.ActivateItem(vm1.CurrentEntries[FindIndex(vm1.CurrentEntries, sub1Renamed)]);
				await WaitNavigationIdleAsync(vm1, ExplorerLocation.FromLocalPath(sub1Renamed));
				// 在 DirB 中打开 two.bin 以验证删除后安全回退首项
				await vm1.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(dirB), recordHistory: true, syncTree: false);
				launchResult = true;
				vm1.ActivateItem(vm1.CurrentEntries[FindIndex(vm1.CurrentEntries, dirBTwo)]);
				vm1.FlushActiveSelectionMemory();
			}

			Assert.True(File.Exists(memoryJsonPath));

			// 第 2 次运行会话（模拟重启软件从 JSON 重新加载记忆）
			using FolderSelectionMemoryService mem2 = new(memoryJsonPath);
			Assert.True(mem2.RememberedFolderCount >= 3);
			using MainWindowViewModel vm2 = new(mem2);

			// 重启后首次进入 DirA：默认选中上次成功进入（且已重命名迁移）的 Sub1_Renamed
			await vm2.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(dirA), recordHistory: false, syncTree: false);
			Assert.Equal(1, vm2.ActiveSelectionModel.SelectedCount);
			Assert.Equal(sub1Renamed, vm2.ActiveTab!.GetFocusedItemPath(), ignoreCase: true);

			// 外部删除了 DirB 上次打开的 two.bin，再次进入 DirB 应安全回退选中首项 one.bin
			File.Delete(dirBTwo);
			await vm2.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(dirB), recordHistory: true, syncTree: false);
			Assert.Equal(1, vm2.ActiveSelectionModel.SelectedCount);
			Assert.Equal(dirBOne, vm2.ActiveTab.GetFocusedItemPath(), ignoreCase: true);

			// 关闭“记住每个列表上次进入或打开的项目”后，统一回首项
			AppSettingsService.Instance.Model.RememberFolderSelection = false;
			await vm2.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(dirA), recordHistory: true, syncTree: false);
			Assert.Equal(1, vm2.ActiveSelectionModel.SelectedCount);
			Assert.Equal(0, vm2.ActiveSelectionModel.FocusedIndex);

			vm2.GoBack();
			await WaitNavigationIdleAsync(vm2, ExplorerLocation.FromLocalPath(dirB));
			Assert.Equal(0, vm2.ActiveSelectionModel.FocusedIndex);
		} finally {
			AppSettingsService.Instance.Model.RememberFolderSelection = prevRemember;
			try {
				Directory.Delete(sandbox, recursive: true);
			} catch {
			}
		}
	}

	[Fact]
	public async Task FolderSelectionMemory_IgnoresThisPcAndPurgesLegacyDiskEntry() {
		string sandbox = Path.Combine(Path.GetTempPath(), $"SfeThisPcNoMem_{Guid.NewGuid():N}");
		_ = Directory.CreateDirectory(sandbox);
		string memoryJsonPath = Path.Combine(sandbox, "FolderSelectionMemory.json");
		bool prevRemember = AppSettingsService.Instance.Model.RememberFolderSelection;
		AppSettingsService.Instance.Model.RememberFolderSelection = true;

		try {
			// 写入历史残留的 thispc://root 记忆项以及一个普通目录记忆项
			await File.WriteAllTextAsync(
				memoryJsonPath,
				"""{"Entries":[{"LocationKey":"thispc://root","FocusedPath":"D:\\","SelectedPaths":["D:\\"],"VerticalOffset":42,"LastUpdatedUtcTicks":638000000000000000},{"LocationKey":"C:\\Temp","FocusedPath":"C:\\Temp\\demo.txt","SelectedPaths":["C:\\Temp\\demo.txt"],"VerticalOffset":0,"LastUpdatedUtcTicks":638000000000000000}]}"""
			);

			using (FolderSelectionMemoryService mem = new(memoryJsonPath)) {
				// 加载时自动忽略并标记清理历史 thispc://root，同时保留普通目录记忆
				Assert.False(mem.TryGet(ExplorerLocation.ThisPc, out _));
				Assert.True(mem.TryGet(ExplorerLocation.FromLocalPath(@"C:\Temp"), out _));

				// 尝试显式记录 ThisPc 必须被直接忽略
				mem.Record(ExplorerLocation.ThisPc, @"D:\", [@"D:\"], 64.0);
				Assert.False(mem.TryGet(ExplorerLocation.ThisPc, out _));

				using MainWindowViewModel vm = new(mem);
				await vm.NavigateActiveTabAsync(ExplorerLocation.ThisPc, recordHistory: false, syncTree: false);
				// 1. 新建页面的“此电脑”没有任何默认选择
				Assert.Equal(0, vm.ActiveSelectionModel.SelectedCount);
				Assert.Equal(-1, vm.ActiveSelectionModel.FocusedIndex);

				if (vm.CurrentEntries.Length >= 2) {
					FileEntry secondDrive = vm.CurrentEntries[1];
					// 选中第 2 个驱动器并双击进入
					vm.ActiveSelectionModel.SelectSingle(1);
					vm.ActivateItem(secondDrive);
					await WaitNavigationIdleAsync(vm, secondDrive.ToLocation());
					Assert.False(mem.TryGet(ExplorerLocation.ThisPc, out _));

					// 2. 新建标签页打开“此电脑”同样没有任何默认选择（跨标签不持久化）
					ExplorerTabViewModel newTab = vm.OpenNewTab(ExplorerLocation.ThisPc, activate: true);
					await WaitTabNavigationIdleAsync(newTab, ExplorerLocation.ThisPc);
					Assert.Equal(0, newTab.SelectionModel.SelectedCount);
					Assert.Equal(-1, newTab.SelectionModel.FocusedIndex);
					vm.CloseTab(newTab);

					// 3. 回到原标签页执行“后退”到“此电脑”，必须记住离开前选中的第 2 个驱动器
					vm.GoBack();
					await WaitNavigationIdleAsync(vm, ExplorerLocation.ThisPc);
					Assert.Equal(1, vm.ActiveSelectionModel.SelectedCount);
					Assert.Equal(1, vm.ActiveSelectionModel.FocusedIndex);
					Assert.True(vm.ActiveSelectionModel.IsSelected(1));

					// 4. 在“此电脑”改选第 1 个驱动器后前进再后退，前后导航均应记住各自的选择
					vm.ActiveSelectionModel.SelectSingle(0);
					vm.GoForward();
					await WaitNavigationIdleAsync(vm, secondDrive.ToLocation());
					vm.GoBack();
					await WaitNavigationIdleAsync(vm, ExplorerLocation.ThisPc);
					Assert.Equal(1, vm.ActiveSelectionModel.SelectedCount);
					Assert.Equal(0, vm.ActiveSelectionModel.FocusedIndex);

					// 5. 若用户先在“此电脑”清空选择（保留旧焦点）再导航离开，后退回来应保持无选中
					vm.ActiveSelectionModel.ClearSelection(keepFocus: true);
					await vm.NavigateActiveTabAsync(secondDrive.ToLocation(), recordHistory: true, syncTree: false);
					vm.GoBack();
					await WaitNavigationIdleAsync(vm, ExplorerLocation.ThisPc);
					Assert.Equal(0, vm.ActiveSelectionModel.SelectedCount);
					Assert.Equal(-1, vm.ActiveSelectionModel.FocusedIndex);

					// 6. 全新直接导航进入“此电脑”（非前后导航）依然无默认选择
					await vm.NavigateActiveTabAsync(secondDrive.ToLocation(), recordHistory: true, syncTree: false);
					await vm.NavigateActiveTabAsync(ExplorerLocation.ThisPc, recordHistory: true, syncTree: false);
					Assert.Equal(0, vm.ActiveSelectionModel.SelectedCount);
					Assert.Equal(-1, vm.ActiveSelectionModel.FocusedIndex);
				}

				mem.FlushToDisk();
			}

			string cleanedJson = await File.ReadAllTextAsync(memoryJsonPath);
			Assert.DoesNotContain("thispc://root", cleanedJson, StringComparison.OrdinalIgnoreCase);
			Assert.Contains(@"C:\\Temp", cleanedJson, StringComparison.OrdinalIgnoreCase);
		} finally {
			AppSettingsService.Instance.Model.RememberFolderSelection = prevRemember;
			try {
				Directory.Delete(sandbox, recursive: true);
			} catch {
			}
		}
	}

	private static async Task WaitTabNavigationIdleAsync(ExplorerTabViewModel tab, ExplorerLocation expectedLocation) {
		for (int i = 0; i < 100; i++) {
			if (!tab.IsLoading && tab.HasLoadedOnce && tab.CurrentLocation == expectedLocation) {
				return;
			}
			await Task.Delay(20);
		}
		throw new TimeoutException($"Timed out waiting for tab navigation to {expectedLocation.AddressText}");
	}

	private static int FindIndex(FileEntry[] entries, string fullPath) {
		for (int i = 0; i < entries.Length; i++) {
			if (string.Equals(entries[i].FullPath, fullPath, StringComparison.OrdinalIgnoreCase)) {
				return i;
			}
		}
		return -1;
	}

	[Fact]
	public async Task PerTabDirectoryTree_MaintainsIndependentExpansionSelectionScrollCloneAndRestore() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_TabTree_" + Guid.NewGuid().ToString("N"));
		string gamesRoot = Path.Combine(sandbox, "EA Games");
		string ra2Dir = Path.Combine(gamesRoot, "RedAlert2");
		string finalAlertDir = Path.Combine(ra2Dir, "FinalAlert2");
		string ra2CoreDir = Path.Combine(ra2Dir, "Core");
		string bf1Dir = Path.Combine(gamesRoot, "Battlefield1");
		string bf1PatchDir = Path.Combine(bf1Dir, "Patch");
		string sideExtraDir = Path.Combine(sandbox, "Godot");
		string sideExtraChild = Path.Combine(sideExtraDir, "Projects");

		_ = Directory.CreateDirectory(finalAlertDir);
		_ = Directory.CreateDirectory(ra2CoreDir);
		_ = Directory.CreateDirectory(bf1PatchDir);
		_ = Directory.CreateDirectory(sideExtraChild);

		bool prevIndependent = AppSettingsService.Instance.Model.IndependentTreePerTab;
		AppSettingsService.Instance.Model.IndependentTreePerTab = true;

		try {
			using MainWindowViewModel vm = MainWindowViewModel.CreateSingleTab("此电脑");
			await vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(finalAlertDir), recordHistory: false, syncTree: true);
			await WaitNavigationIdleAsync(vm, ExplorerLocation.FromLocalPath(finalAlertDir));
			await WaitTreeSyncedToPathAsync(vm.TreeController, finalAlertDir);

			ExplorerTabViewModel tab1 = vm.ActiveTab!;
			Assert.Same(tab1.TreeController, vm.TreeController);

			// 在 Tab 1 中额外手动展开旁支目录 Godot，并设置目录树滚动偏移为 136.0
			FolderTreeNode? tab1SideNode = FindVisibleNodeByPath(tab1.TreeController, sideExtraDir);
			Assert.NotNull(tab1SideNode);
			await tab1.TreeController.ExpandNodeAsync(tab1SideNode!);
			Assert.Contains(tab1.TreeController.VisibleNodes, n => PathEquals(n.Location.Path, sideExtraChild));
			tab1.TreeController.VerticalScrollOffset = 136.0;

			// 打开 Tab 2 浏览 Battlefield1（不展开 RedAlert2 或 Godot，滚动偏移设为 18.0）
			ExplorerTabViewModel tab2 = vm.OpenNewTab(ExplorerLocation.FromLocalPath(bf1Dir), activate: true);
			await WaitNavigationIdleAsync(vm, ExplorerLocation.FromLocalPath(bf1Dir));
			await WaitTreeSyncedToPathAsync(vm.TreeController, bf1Dir);

			Assert.Same(tab2.TreeController, vm.TreeController);
			Assert.NotSame(tab1.TreeController, tab2.TreeController);
			Assert.DoesNotContain(tab2.TreeController.VisibleNodes, n => PathEquals(n.Location.Path, finalAlertDir));
			Assert.DoesNotContain(tab2.TreeController.VisibleNodes, n => PathEquals(n.Location.Path, sideExtraChild));
			tab2.TreeController.VerticalScrollOffset = 18.0;

			// 切回 Tab 1：必须 1:1 保留 RedAlert2\FinalAlert2 选中、Godot 旁支展开状态以及 136.0 滚动偏移
			vm.ActivateTab(tab1);
			Assert.Same(tab1.TreeController, vm.TreeController);
			Assert.True(PathEquals(vm.TreeController.SelectedNode?.Location.Path, finalAlertDir));
			Assert.Contains(vm.TreeController.VisibleNodes, n => PathEquals(n.Location.Path, finalAlertDir));
			Assert.Contains(vm.TreeController.VisibleNodes, n => PathEquals(n.Location.Path, sideExtraChild));
			Assert.Equal(136.0, vm.TreeController.VerticalScrollOffset);

			// 再切到 Tab 2：RedAlert2 与 Godot 依然折叠，滚动偏移仍为 18.0
			vm.ActivateTab(tab2);
			Assert.Same(tab2.TreeController, vm.TreeController);
			Assert.True(PathEquals(vm.TreeController.SelectedNode?.Location.Path, bf1Dir));
			Assert.DoesNotContain(vm.TreeController.VisibleNodes, n => PathEquals(n.Location.Path, finalAlertDir));
			Assert.Equal(18.0, vm.TreeController.VerticalScrollOffset);

			// 复制 Tab 1（DuplicateTab）：Tab 3 应完整继承 Tab 1 的树展开态与 136.0 偏移，且后续折叠互不干扰
			vm.DuplicateTab(tab1);
			ExplorerTabViewModel tab3 = vm.ActiveTab!;
			Assert.NotSame(tab1, tab3);
			await WaitNavigationIdleAsync(vm, ExplorerLocation.FromLocalPath(finalAlertDir));
			Assert.Contains(tab3.TreeController.VisibleNodes, n => PathEquals(n.Location.Path, sideExtraChild));
			Assert.Equal(136.0, tab3.TreeController.VerticalScrollOffset);

			FolderTreeNode? tab3SideNode = FindVisibleNodeByPath(tab3.TreeController, sideExtraDir);
			Assert.NotNull(tab3SideNode);
			tab3.TreeController.CollapseNode(tab3SideNode!);
			Assert.DoesNotContain(tab3.TreeController.VisibleNodes, n => PathEquals(n.Location.Path, sideExtraChild));
			Assert.Contains(tab1.TreeController.VisibleNodes, n => PathEquals(n.Location.Path, sideExtraChild));

			// 关闭 Tab 1 再按 Ctrl+Shift+T 恢复：应恢复其展开的旁支目录与 136.0 树滚动位置
			vm.CloseTab(tab1);
			ExplorerTabViewModel? restoredTab1 = vm.RestoreLastClosedTab();
			Assert.NotNull(restoredTab1);
			await WaitNavigationIdleAsync(vm, ExplorerLocation.FromLocalPath(finalAlertDir));
			for (int i = 0; i < 60; i++) {
				if (FindVisibleNodeByPath(restoredTab1!.TreeController, sideExtraChild) is not null) {
					break;
				}
				await Task.Delay(15);
			}
			Assert.Contains(restoredTab1!.TreeController.VisibleNodes, n => PathEquals(n.Location.Path, sideExtraChild));
			Assert.Equal(136.0, restoredTab1.TreeController.VerticalScrollOffset);
		} finally {
			AppSettingsService.Instance.Model.IndependentTreePerTab = prevIndependent;
			try {
				Directory.Delete(sandbox, recursive: true);
			} catch {
			}
		}
	}

	[Fact]
	public void ExplorerTreeView_SwappingControllersPreservesTallScrollOffsetAgainstShortExtentClamp() {
		Exception? staFailure = null;
		Thread sta = new(() => {
			try {
				using FolderTreeController tallTree = new();
				using FolderTreeController shortTree = new();

				tallTree.ThisPcRoot.Children.Clear();
				for (int i = 0; i < 40; i++) {
					tallTree.ThisPcRoot.Children.Add(new FolderTreeNode {
						Kind = FolderTreeNodeKind.Directory,
						Title = $"Folder_{i:D2}",
						Location = ExplorerLocation.FromLocalPath($@"C:\Fake_{i:D2}"),
						Icon = RW.Icons.IconNameEnum.Folder_Regular,
						TintKind = FileIconTintKind.Folder,
						Parent = tallTree.ThisPcRoot,
						Depth = 1,
						CanExpand = false,
						ChildrenLoaded = true,
					});
				}
				tallTree.ThisPcRoot.ChildrenLoaded = true;
				tallTree.ThisPcRoot.CanExpand = true;
				tallTree.ThisPcRoot.IsExpanded = true;
				tallTree.RebuildVisibleNodes();

				shortTree.ThisPcRoot.ChildrenLoaded = true;
				shortTree.ThisPcRoot.IsExpanded = false;
				shortTree.QuickAccessRoot.IsExpanded = false;
				shortTree.RebuildVisibleNodes();

				ExplorerTreeView view = new() {
					Width = 240.0,
					Height = 160.0,
					Controller = tallTree,
				};
				view.Measure(new Size(240.0, 160.0));
				view.Arrange(new Rect(0.0, 0.0, 240.0, 160.0));

				view.SetVerticalOffset(240.0);
				Assert.Equal(240.0, view.VerticalOffset, 1);
				Assert.Equal(240.0, tallTree.VerticalScrollOffset, 1);

				// 切换到节点极少的 shortTree：视口应回到 0，但绝不能反向把 tallTree 的 240.0 冲掉
				view.Controller = shortTree;
				Assert.Equal(0.0, view.VerticalOffset, 1);
				Assert.Equal(240.0, tallTree.VerticalScrollOffset, 1);

				// 再次切回 tallTree：视口必须精确还原到 240.0
				view.Controller = tallTree;
				Assert.Equal(240.0, view.VerticalOffset, 1);
			} catch (Exception ex) {
				staFailure = ex;
			}
		});
		sta.SetApartmentState(ApartmentState.STA);
		sta.Start();
		Assert.True(sta.Join(TimeSpan.FromSeconds(8)), "STA 树滚动切换测试超时");
		if (staFailure is not null) {
			throw new InvalidOperationException("ExplorerTreeView 控制器切换滚动测试失败", staFailure);
		}
	}

	[Fact]
	public void TextBoxContextMenuManager_BuildsUnifiedEditableReadOnlyAndAddressPasteMenusAndKeepsEditModeAlive() {
		Exception? staFailure = null;
		Thread sta = new(() => {
			try {
				TextBoxContextMenuManager.EnsureInitialized();

				// 1. 普通可编辑 TextBox：包含 撤销/重做/剪切/复制/粘贴/删除/全选 且无括号冗余文案
				TextBox editable = new() {
					Text = @"C:\Users\Test\Pictures",
				};
				editable.Select(0, 10);
				ContextMenu editableMenu = new();
				TextBoxContextMenuManager.PopulateTextBoxMenuItems(editableMenu, editable);

				List<string> editableTitles = ExtractMenuTitles(editableMenu);
				Assert.Equal([
					SimpleFileExplorer.Strings.AppStrings.Common_Undo,
					SimpleFileExplorer.Strings.AppStrings.Common_Redo,
					SimpleFileExplorer.Strings.AppStrings.Common_Cut,
					SimpleFileExplorer.Strings.AppStrings.Common_Copy,
					SimpleFileExplorer.Strings.AppStrings.Common_Paste,
					SimpleFileExplorer.Strings.AppStrings.Common_Delete,
					SimpleFileExplorer.Strings.AppStrings.Common_SelectAll,
				], editableTitles);
				foreach (string title in editableTitles) {
					Assert.DoesNotContain("(", title, StringComparison.Ordinal);
					Assert.DoesNotContain("（", title, StringComparison.Ordinal);
				}

				// 2. 只读 TextBox（如 JSON/代码预览）：仅精简显示 复制 / 全选
				TextBox readOnlyBox = new() {
					Text = "{ \"hello\": 1 }",
					IsReadOnly = true,
				};
				ContextMenu readOnlyMenu = new();
				TextBoxContextMenuManager.PopulateTextBoxMenuItems(readOnlyMenu, readOnlyBox);
				Assert.Equal([SimpleFileExplorer.Strings.AppStrings.Common_Copy, SimpleFileExplorer.Strings.AppStrings.Common_SelectAll], ExtractMenuTitles(readOnlyMenu));

				// 3. SmartAddressBar：进入编辑态后模拟打开右键菜单期间触发失焦，绝不能提前退出回面包屑态
				SmartAddressBar addressBar = new() {
					Location = ExplorerLocation.FromLocalPath(@"C:\Windows"),
				};
				addressBar.EnterEditMode();
				Assert.True(addressBar.IsEditing);

				TextBox innerBox = (TextBox)addressBar.FindName("AddressTextBox")!;
				Assert.Equal(Visibility.Visible, innerBox.Visibility);

				ContextMenu addrMenu = new();
				string? submittedViaPasteAndGo = null;
				addressBar.AddressSubmitted += p => submittedViaPasteAndGo = p;
				TextBoxContextMenuManager.PopulateTextBoxMenuItems(addrMenu, innerBox);
				List<string> addrTitles = ExtractMenuTitles(addrMenu);
				Assert.Equal(SimpleFileExplorer.Strings.AppStrings.TextBoxMenu_PasteAndGo, addrTitles[0]);

				innerBox.SetValue(TextBoxContextMenuManager.IsContextMenuOpenProperty, true);
				innerBox.RaiseEvent(new System.Windows.Input.KeyboardFocusChangedEventArgs(
					System.Windows.Input.Keyboard.PrimaryDevice,
					0,
					innerBox,
					null
				) {
					RoutedEvent = UIElement.LostKeyboardFocusEvent,
				});
				Assert.True(addressBar.IsEditing);
				Assert.Equal(Visibility.Visible, innerBox.Visibility);

				innerBox.SetValue(TextBoxContextMenuManager.IsContextMenuOpenProperty, false);
				_ = submittedViaPasteAndGo;
			} catch (Exception ex) {
				staFailure = ex;
			}
		});
		sta.SetApartmentState(ApartmentState.STA);
		sta.Start();
		Assert.True(sta.Join(TimeSpan.FromSeconds(8)), "STA TextBox 主题菜单测试超时");
		if (staFailure is not null) {
			throw new InvalidOperationException("TextBoxContextMenuManager 测试失败", staFailure);
		}
	}

	private static List<string> ExtractMenuTitles(ContextMenu menu) {
		List<string> list = [];
		foreach (object item in menu.Items) {
			if (item is MenuItem mi) {
				if (mi.Header is TextBlock tb) {
					list.Add(tb.Text);
				} else if (mi.Header is string s) {
					list.Add(s);
				}
			}
		}
		return list;
	}

	private static FolderTreeNode? FindVisibleNodeByPath(FolderTreeController tree, string localPath) {
		foreach (FolderTreeNode node in tree.VisibleNodes) {
			if (node.Location.Kind == LocationKind.LocalPath && PathEquals(node.Location.Path, localPath)) {
				return node;
			}
		}
		return null;
	}

	private static bool PathEquals(string? left, string? right) {
		if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) {
			return false;
		}
		return string.Equals(
			ExplorerLocation.NormalizeLocalPath(left),
			ExplorerLocation.NormalizeLocalPath(right),
			StringComparison.OrdinalIgnoreCase
		);
	}

	private static async Task WaitTreeSyncedToPathAsync(FolderTreeController tree, string expectedLocalPath) {
		for (int i = 0; i < 80; i++) {
			if (PathEquals(tree.SelectedNode?.Location.Path, expectedLocalPath)) {
				return;
			}
			await Task.Delay(20);
		}
	}

	[Fact]
	public void TabStripDockPanel_PositionsTrailingButtonsFixedRightAfterLastTabAndClampsOnOverflow() {
		Exception? staFailure = null;
		Thread sta = new(() => {
			try {
				System.Windows.Controls.Border trailing = new() { Width = 60.0, Height = 28.0 };
				System.Windows.Controls.Border shortTabsContent = new() { Width = 180.0, Height = 32.0 };
				System.Windows.Controls.ScrollViewer scroller = new() {
					HorizontalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Hidden,
					VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Disabled,
					Content = shortTabsContent,
				};

				TabStripDockPanel panel = new() {
					Width = 600.0,
					Height = 36.0,
					TrailingSpacing = 4.0,
					DockTrailingToRight = true,
				};
				_ = panel.Children.Add(trailing);
				_ = panel.Children.Add(scroller);

				// 1. 固定在右侧：按钮停靠于最右侧 x = 600 - 60 = 540
				panel.Measure(new Size(600.0, 36.0));
				panel.Arrange(new Rect(0.0, 0.0, 600.0, 36.0));
				Point fixedPos = trailing.TransformToAncestor(panel).Transform(new Point(0.0, 0.0));
				Assert.Equal(540.0, fixedPos.X, 1);

				// 2. 紧跟最后一个标签页（未溢出）：按钮紧跟于 180 + 4 = 184
				panel.DockTrailingToRight = false;
				panel.Measure(new Size(600.0, 36.0));
				panel.Arrange(new Rect(0.0, 0.0, 600.0, 36.0));
				Point afterPos = trailing.TransformToAncestor(panel).Transform(new Point(0.0, 0.0));
				Assert.Equal(184.0, afterPos.X, 1);

				// 3. 紧跟最后一个标签页（标签页溢出 1200px > 600px）：自动吸附右边缘 x = 540，不滚出视野
				shortTabsContent.Width = 1200.0;
				panel.UpdateLayout();
				panel.Measure(new Size(600.0, 36.0));
				panel.Arrange(new Rect(0.0, 0.0, 600.0, 36.0));
				Point clampedPos = trailing.TransformToAncestor(panel).Transform(new Point(0.0, 0.0));
				Assert.Equal(540.0, clampedPos.X, 1);
				Assert.Equal(536.0, scroller.ActualWidth, 1);
			} catch (Exception ex) {
				staFailure = ex;
			}
		});
		sta.SetApartmentState(ApartmentState.STA);
		sta.Start();
		sta.Join();
		Assert.Null(staFailure);
	}

	[Fact]
	public async Task ClosedTabStack_SkipsBlankThisPcReplacesSinglePlaceholderTransfersAcrossWindowsAndHandlesNullServices() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_ClosedTabFix_" + Guid.NewGuid().ToString("N"));
		string downloadsDir = Path.Combine(sandbox, "Downloads");
		_ = Directory.CreateDirectory(downloadsDir);
		ExplorerLocation downloadsLoc = ExplorerLocation.FromLocalPath(downloadsDir);

		try {
			// 1. 单标签窗口关闭 Downloads 后变为占位“此电脑”，恢复时直接替换该占位标签（不产生额外“此电脑”标签）
			using (MainWindowViewModel singleVm = MainWindowViewModel.CreateSingleTab(downloadsDir)) {
				await WaitNavigationIdleAsync(singleVm, downloadsLoc);
				singleVm.CloseTab(singleVm.Tabs[0]);
				Assert.Single(singleVm.Tabs);
				Assert.Equal(ExplorerLocation.ThisPc, singleVm.ActiveTab!.CurrentLocation);
				Assert.True(singleVm.CanRestoreClosedTab);

				ExplorerTabViewModel? restoredSingle = singleVm.RestoreLastClosedTab();
				Assert.NotNull(restoredSingle);
				Assert.Single(singleVm.Tabs);
				Assert.Equal(downloadsLoc, singleVm.ActiveTab!.CurrentLocation);
				Assert.False(singleVm.CanRestoreClosedTab);
			}

			// 2. 仅关闭空白“此电脑”标签不得进入恢复栈；关闭 Downloads 后再关闭多个空白“此电脑”，Ctrl+Shift+T 仍直接恢复 Downloads
			using (MainWindowViewModel vm = MainWindowViewModel.CreateSingleTab("此电脑")) {
				ExplorerTabViewModel blank1 = vm.OpenNewTab(ExplorerLocation.ThisPc, activate: true);
				ExplorerTabViewModel blank2 = vm.OpenNewTab(ExplorerLocation.ThisPc, activate: true);
				vm.CloseTab(blank2);
				vm.CloseTab(blank1);
				Assert.False(vm.CanRestoreClosedTab);
				Assert.Null(vm.RestoreLastClosedTab());

				ExplorerTabViewModel dlTab = vm.OpenNewTab(downloadsLoc, activate: true);
				await WaitNavigationIdleAsync(vm, downloadsLoc);
				vm.CloseTab(dlTab);

				ExplorerTabViewModel blank3 = vm.OpenNewTab(ExplorerLocation.ThisPc, activate: true);
				ExplorerTabViewModel blank4 = vm.OpenNewTab(ExplorerLocation.ThisPc, activate: true);
				vm.CloseTab(blank4);
				vm.CloseTab(blank3);

				Assert.True(vm.CanRestoreClosedTab);
				Assert.Equal(downloadsLoc.DisplayName, vm.NextClosedTabTitle);
				ExplorerTabViewModel? restoredDl = vm.RestoreLastClosedTab();
				Assert.NotNull(restoredDl);
				Assert.Equal(downloadsLoc, restoredDl!.CurrentLocation);
				Assert.False(vm.CanRestoreClosedTab);

				// 3. 带导航历史或自定义别名的“此电脑”标签仍正常进入恢复栈
				ExplorerTabViewModel historyThisPc = vm.OpenNewTab(downloadsLoc, activate: true);
				await WaitNavigationIdleAsync(vm, downloadsLoc);
				await vm.NavigateActiveTabAsync(ExplorerLocation.ThisPc, recordHistory: true, syncTree: false);
				Assert.True(historyThisPc.History.CanGoBack);
				vm.CloseTab(historyThisPc);
				Assert.True(vm.CanRestoreClosedTab);
				ExplorerTabViewModel? restoredHistoryPc = vm.RestoreLastClosedTab();
				Assert.NotNull(restoredHistoryPc);
				Assert.Equal(ExplorerLocation.ThisPc, restoredHistoryPc!.CurrentLocation);
				Assert.True(restoredHistoryPc.History.CanGoBack);

				ExplorerTabViewModel aliasedPc = vm.OpenNewTab(ExplorerLocation.ThisPc, activate: true);
				aliasedPc.CustomTitle = "主看板";
				vm.CloseTab(aliasedPc);
				Assert.True(vm.CanRestoreClosedTab);
				ExplorerTabViewModel? restoredAliasedPc = vm.RestoreLastClosedTab();
				Assert.NotNull(restoredAliasedPc);
				Assert.Equal("主看板", restoredAliasedPc!.CustomTitle);

				// 4. 副窗口关闭时将其非空白标签转移到主窗口恢复栈
				using MainWindowViewModel secondary = MainWindowViewModel.CreateSingleTab(downloadsDir);
				await WaitNavigationIdleAsync(secondary, downloadsLoc);
				List<ClosedTabSnapshot> exported = secondary.ExportClosableSnapshotsForWindowClose();
				Assert.Single(exported);
				vm.AdoptClosedTabSnapshots(exported);
				Assert.True(vm.CanRestoreClosedTab);
				ExplorerTabViewModel? transferred = vm.RestoreLastClosedTab();
				Assert.NotNull(transferred);
				Assert.Equal(downloadsLoc, transferred!.CurrentLocation);

				// 5. WindowViewModelBase 仅提供按需查询 GetWindowService()，未注册时安全返回 null，且不再暴露互斥的 UserControlService 属性
				Assert.Null(vm.GetWindowService());
				Assert.Null(typeof(MainWindowViewModel).GetProperty("UserControlService"));
				Assert.Null(typeof(MainWindowViewModel).GetProperty("WindowService"));
			}
		} finally {
			try {
				Directory.Delete(sandbox, recursive: true);
			} catch {
			}
		}
	}

	[Fact]
	public void ExplorerTreeView_DoubleClick_HandlesHighDpiJitterRapidRepeatedDoubleClicksAndLoadingToggle() {
		Exception? staFailure = null;
		Thread sta = new(() => {
			try {
				using FolderTreeController ctrl = new();
				FolderTreeNode parentNode = new() {
					Kind = FolderTreeNodeKind.Directory,
					Title = "Projects",
					Location = ExplorerLocation.FromLocalPath(@"C:\Projects"),
					Icon = RW.Icons.IconNameEnum.Folder_Regular,
					TintKind = FileIconTintKind.Folder,
					Parent = ctrl.ThisPcRoot,
					Depth = 1,
					CanExpand = true,
					IsExpanded = false,
					ChildrenLoaded = true,
				};
				parentNode.Children.Add(new FolderTreeNode {
					Kind = FolderTreeNodeKind.Directory,
					Title = "Alpha",
					Location = ExplorerLocation.FromLocalPath(@"C:\Projects\Alpha"),
					Icon = RW.Icons.IconNameEnum.Folder_Regular,
					TintKind = FileIconTintKind.Folder,
					Parent = parentNode,
					Depth = 2,
					CanExpand = false,
					ChildrenLoaded = true,
				});
				FolderTreeNode siblingNode = new() {
					Kind = FolderTreeNodeKind.Directory,
					Title = "Downloads",
					Location = ExplorerLocation.FromLocalPath(@"C:\Downloads"),
					Icon = RW.Icons.IconNameEnum.Folder_Regular,
					TintKind = FileIconTintKind.Folder,
					Parent = ctrl.ThisPcRoot,
					Depth = 1,
					CanExpand = true,
					IsExpanded = false,
					ChildrenLoaded = true,
				};
				siblingNode.Children.Add(new FolderTreeNode {
					Kind = FolderTreeNodeKind.Directory,
					Title = "Sub",
					Location = ExplorerLocation.FromLocalPath(@"C:\Downloads\Sub"),
					Icon = RW.Icons.IconNameEnum.Folder_Regular,
					TintKind = FileIconTintKind.Folder,
					Parent = siblingNode,
					Depth = 2,
					CanExpand = false,
					ChildrenLoaded = true,
				});

				ctrl.ThisPcRoot.Children.Clear();
				ctrl.ThisPcRoot.Children.Add(parentNode);
				ctrl.ThisPcRoot.Children.Add(siblingNode);
				ctrl.ThisPcRoot.ChildrenLoaded = true;
				ctrl.ThisPcRoot.CanExpand = true;
				ctrl.ThisPcRoot.IsExpanded = true;
				ctrl.RebuildVisibleNodes();

				ExplorerTreeView view = new() {
					Controller = ctrl,
					Width = 260.0,
					Height = 400.0,
				};
				view.Measure(new Size(260.0, 400.0));
				view.Arrange(new Rect(0.0, 0.0, 260.0, 400.0));

				double rowH = ExplorerTreeView.CurrentRowHeight;
				int parentRow = -1;
				for (int i = 0; i < ctrl.VisibleNodes.Count; i++) {
					if (ReferenceEquals(ctrl.VisibleNodes[i], parentNode)) {
						parentRow = i;
						break;
					}
				}
				Assert.True(parentRow >= 0);
				double parentY = (parentRow * rowH) + (rowH * 0.5);

				// 1. 高 DPI 微抖动场景：第 2 下横向漂移 6 DIP 导致 WPF wpfClickCount 回落为 1，仍应稳定展开
				Assert.True(view.HandleMouseLeftButtonDownCore(new Point(80.0, parentY), wpfClickCount: 1, nowMs: 1000L, isStylus: false));
				Assert.False(parentNode.IsExpanded);
				Assert.True(view.HandleMouseLeftButtonDownCore(new Point(86.0, parentY + 1.0), wpfClickCount: 1, nowMs: 1180L, isStylus: false));
				Assert.True(parentNode.IsExpanded);

				// 2. 紧接着快速第二次双击收起（模拟 WPF 连续 ClickCount = 3 -> 4）：不得丢失收起动作
				Assert.True(view.HandleMouseLeftButtonDownCore(new Point(86.0, parentY), wpfClickCount: 3, nowMs: 1320L, isStylus: false));
				Assert.True(parentNode.IsExpanded);
				Assert.True(view.HandleMouseLeftButtonDownCore(new Point(86.0, parentY), wpfClickCount: 4, nowMs: 1460L, isStylus: false));
				Assert.False(parentNode.IsExpanded);

				// 3. 紧接着快速第三次双击展开（ClickCount = 5 -> 6）：同样稳定展开
				Assert.True(view.HandleMouseLeftButtonDownCore(new Point(86.0, parentY), wpfClickCount: 5, nowMs: 1580L, isStylus: false));
				Assert.False(parentNode.IsExpanded);
				Assert.True(view.HandleMouseLeftButtonDownCore(new Point(86.0, parentY), wpfClickCount: 6, nowMs: 1700L, isStylus: false));
				Assert.True(parentNode.IsExpanded);

				// 4. 快速点击不同节点（parent -> sibling）不得误触发 sibling 展开
				int siblingRow = -1;
				for (int i = 0; i < ctrl.VisibleNodes.Count; i++) {
					if (ReferenceEquals(ctrl.VisibleNodes[i], siblingNode)) {
						siblingRow = i;
						break;
					}
				}
				Assert.True(siblingRow >= 0);
				double siblingY = (siblingRow * rowH) + (rowH * 0.5);
				Assert.True(view.HandleMouseLeftButtonDownCore(new Point(80.0, parentY), wpfClickCount: 1, nowMs: 3000L, isStylus: false));
				Assert.True(view.HandleMouseLeftButtonDownCore(new Point(80.0, siblingY), wpfClickCount: 1, nowMs: 3120L, isStylus: false));
				Assert.False(siblingNode.IsExpanded);

				// 5. 间隔超过系统双击时长后，两次单击同一节点不得误触发折叠
				Assert.True(view.HandleMouseLeftButtonDownCore(new Point(80.0, parentY), wpfClickCount: 1, nowMs: 5000L, isStylus: false));
				Assert.True(view.HandleMouseLeftButtonDownCore(new Point(80.0, parentY), wpfClickCount: 1, nowMs: 6500L, isStylus: false));
				Assert.True(parentNode.IsExpanded);

				// 6. 节点处于 IsLoading 期间调用 ToggleExpandAsync 仍应立即响应折叠/展开意图
				parentNode.IsLoading = true;
				ctrl.ToggleExpandAsync(parentNode).GetAwaiter().GetResult();
				Assert.False(parentNode.IsExpanded);
				parentNode.IsLoading = false;
			} catch (Exception ex) {
				staFailure = ex;
			}
		});
		sta.SetApartmentState(ApartmentState.STA);
		sta.Start();
		Assert.True(sta.Join(TimeSpan.FromSeconds(8)), "STA 目录树双击测试超时");
		if (staFailure is not null) {
			throw new InvalidOperationException("ExplorerTreeView 双击展开收起测试失败", staFailure);
		}
	}

	[Fact]
	public void FolderTreeController_AutoCollapseUnrelatedBranches_PreservesRootsAndRespectsSelfCollapseOption() {
		Exception? staFailure = null;
		Thread sta = new(() => {
			AppSettingsModel settings = AppSettingsService.Instance.Model;
			bool savedAutoSync = settings.AutoSyncTreeOnNavigation;
			bool savedAutoCollapse = settings.AutoCollapseUnrelatedTreeNodes;
			bool savedCollapseSelf = settings.AutoCollapseCurrentTreeNodeChildren;
			try {
				using FolderTreeController ctrl = new();

				// 快速访问下展开一个固定项及其子目录
				FolderTreeNode qaPin = new() {
					Kind = FolderTreeNodeKind.QuickAccessPin,
					Title = "PinWork",
					Location = ExplorerLocation.FromLocalPath(@"E:\Work"),
					Icon = RW.Icons.IconNameEnum.Folder_Regular,
					TintKind = FileIconTintKind.Folder,
					Parent = ctrl.QuickAccessRoot,
					Depth = 1,
					CanExpand = true,
					IsExpanded = true,
					ChildrenLoaded = true,
				};
				FolderTreeNode qaPinChild = new() {
					Kind = FolderTreeNodeKind.Directory,
					Title = "SubPin",
					Location = ExplorerLocation.FromLocalPath(@"E:\Work\SubPin"),
					Icon = RW.Icons.IconNameEnum.Folder_Regular,
					TintKind = FileIconTintKind.Folder,
					Parent = qaPin,
					Depth = 2,
					CanExpand = true,
					IsExpanded = true,
					ChildrenLoaded = true,
				};
				qaPin.Children.Add(qaPinChild);
				ctrl.QuickAccessRoot.Children.Clear();
				ctrl.QuickAccessRoot.Children.Add(qaPin);
				ctrl.QuickAccessRoot.IsExpanded = true;

				// 此电脑下构造两个盘符分支：C:\Projects\Photos\2026 与 D:\Games\Mods
				FolderTreeNode driveC = new() {
					Kind = FolderTreeNodeKind.Drive,
					Title = "C:",
					Location = ExplorerLocation.FromLocalPath(@"C:\"),
					Icon = RW.Icons.IconNameEnum.HardDrive_Regular,
					TintKind = FileIconTintKind.Drive,
					Parent = ctrl.ThisPcRoot,
					Depth = 1,
					CanExpand = true,
					IsExpanded = true,
					ChildrenLoaded = true,
				};
				FolderTreeNode proj = new() {
					Kind = FolderTreeNodeKind.Directory,
					Title = "Projects",
					Location = ExplorerLocation.FromLocalPath(@"C:\Projects"),
					Icon = RW.Icons.IconNameEnum.Folder_Regular,
					TintKind = FileIconTintKind.Folder,
					Parent = driveC,
					Depth = 2,
					CanExpand = true,
					IsExpanded = true,
					ChildrenLoaded = true,
				};
				FolderTreeNode photos = new() {
					Kind = FolderTreeNodeKind.Directory,
					Title = "Photos",
					Location = ExplorerLocation.FromLocalPath(@"C:\Projects\Photos"),
					Icon = RW.Icons.IconNameEnum.Folder_Regular,
					TintKind = FileIconTintKind.Folder,
					Parent = proj,
					Depth = 3,
					CanExpand = true,
					IsExpanded = true,
					ChildrenLoaded = true,
				};
				FolderTreeNode year2026 = new() {
					Kind = FolderTreeNodeKind.Directory,
					Title = "2026",
					Location = ExplorerLocation.FromLocalPath(@"C:\Projects\Photos\2026"),
					Icon = RW.Icons.IconNameEnum.Folder_Regular,
					TintKind = FileIconTintKind.Folder,
					Parent = photos,
					Depth = 4,
					CanExpand = true,
					IsExpanded = true,
					ChildrenLoaded = true,
				};
				photos.Children.Add(year2026);
				proj.Children.Add(photos);
				driveC.Children.Add(proj);

				FolderTreeNode driveD = new() {
					Kind = FolderTreeNodeKind.Drive,
					Title = "D:",
					Location = ExplorerLocation.FromLocalPath(@"D:\"),
					Icon = RW.Icons.IconNameEnum.HardDrive_Regular,
					TintKind = FileIconTintKind.Drive,
					Parent = ctrl.ThisPcRoot,
					Depth = 1,
					CanExpand = true,
					IsExpanded = true,
					ChildrenLoaded = true,
				};
				FolderTreeNode games = new() {
					Kind = FolderTreeNodeKind.Directory,
					Title = "Games",
					Location = ExplorerLocation.FromLocalPath(@"D:\Games"),
					Icon = RW.Icons.IconNameEnum.Folder_Regular,
					TintKind = FileIconTintKind.Folder,
					Parent = driveD,
					Depth = 2,
					CanExpand = true,
					IsExpanded = true,
					ChildrenLoaded = true,
				};
				driveD.Children.Add(games);

				ctrl.ThisPcRoot.Children.Clear();
				ctrl.ThisPcRoot.Children.Add(driveC);
				ctrl.ThisPcRoot.Children.Add(driveD);
				ctrl.ThisPcRoot.ChildrenLoaded = true;
				ctrl.ThisPcRoot.IsExpanded = true;
				ctrl.RebuildVisibleNodes();

				// 1. 关闭自动跟随时，即使开了自动收起也不生效
				settings.AutoSyncTreeOnNavigation = false;
				settings.AutoCollapseUnrelatedTreeNodes = true;
				settings.AutoCollapseCurrentTreeNodeChildren = false;
				ctrl.TryAutoCollapseAfterNavigation(photos);
				Assert.True(driveD.IsExpanded);
				Assert.True(qaPin.IsExpanded);

				// 2. 开启自动跟随 + 自动收起（默认保留当前节点自身展开态）：
				// 回到 Photos 时，顶层根头不折、C:\Projects\Photos 保持展开、2026/D:/快速访问分支全收起
				settings.AutoSyncTreeOnNavigation = true;
				settings.AutoCollapseUnrelatedTreeNodes = true;
				settings.AutoCollapseCurrentTreeNodeChildren = false;
				ctrl.TryAutoCollapseAfterNavigation(photos);

				Assert.True(ctrl.QuickAccessRoot.IsExpanded);
				Assert.True(ctrl.ThisPcRoot.IsExpanded);
				Assert.True(driveC.IsExpanded);
				Assert.True(proj.IsExpanded);
				Assert.True(photos.IsExpanded);
				Assert.False(year2026.IsExpanded);
				Assert.False(driveD.IsExpanded);
				Assert.False(games.IsExpanded);
				Assert.False(qaPin.IsExpanded);
				Assert.False(qaPinChild.IsExpanded);

				// 3. 开启「同时收起当前选中节点自身的子目录」：Photos 本身也折叠，仅保留祖先链 C:\Projects
				settings.AutoCollapseCurrentTreeNodeChildren = true;
				ctrl.TryAutoCollapseAfterNavigation(photos);
				Assert.True(driveC.IsExpanded);
				Assert.True(proj.IsExpanded);
				Assert.False(photos.IsExpanded);

				// 4. 导航至「此电脑」根时：ThisPcRoot 保持展开，其下盘符全收起
				ctrl.TryAutoCollapseAfterNavigation(ctrl.ThisPcRoot);
				Assert.True(ctrl.ThisPcRoot.IsExpanded);
				Assert.False(driveC.IsExpanded);
				Assert.False(proj.IsExpanded);

				// 5. 设置页 ViewModel 级联启用状态与快照持久化
				SimpleFileExplorer.Views.Dialogs.SettingsDialogViewModel settingsVm = new();
				settingsVm.InitializeDialogCommands();
				SimpleFileExplorer.Views.Dialogs.SettingsDialogParameter param = new(
					AppSettingsModel.CreateWithDefaults(),
					InitialCategoryKey: SimpleFileExplorer.Views.Dialogs.SettingsCategoryKeys.TreeAndList
				);
				((SimpleFileExplorer.Framework.Mvvm.ISupportParentViewModel)settingsVm).ParentViewModel = new object();
				((SimpleFileExplorer.Framework.Mvvm.ISupportParameter)settingsVm).Parameter = param;

				Assert.True(settingsVm.AutoSyncTreeOnNavigation);
				Assert.False(settingsVm.AutoCollapseUnrelatedTreeNodes);
				Assert.False(settingsVm.AutoCollapseCurrentTreeNodeChildren);
				Assert.False(settingsVm.CanEditAutoCollapseCurrentTreeNodeChildren);

				settingsVm.AutoCollapseUnrelatedTreeNodes = true;
				Assert.True(settingsVm.CanEditAutoCollapseCurrentTreeNodeChildren);
				settingsVm.AutoCollapseCurrentTreeNodeChildren = true;
				settingsVm.AutoSyncTreeOnNavigation = false;
				Assert.False(settingsVm.CanEditAutoCollapseCurrentTreeNodeChildren);

				settingsVm.AutoSyncTreeOnNavigation = true;
				AppSettingsModel snap = settingsVm.BuildCurrentSnapshot();
				Assert.True(snap.AutoCollapseUnrelatedTreeNodes);
				Assert.True(snap.AutoCollapseCurrentTreeNodeChildren);

				// 6. 目录树节点右键菜单包含「收起其他分支」
				using MainWindowViewModel mainVm = new();
				ContextMenu treeMenu = SimpleFileExplorer.Views.ExplorerContextMenuBuilder.BuildTreeNodeMenu(
					new Border(),
					System.Windows.Threading.Dispatcher.CurrentDispatcher,
					mainVm,
					photos,
					new Point(0.0, 0.0)
				);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.TreeMenu_CollapseOtherBranches, ExtractMenuTitles(treeMenu));
			} catch (Exception ex) {
				staFailure = ex;
			} finally {
				settings.AutoSyncTreeOnNavigation = savedAutoSync;
				settings.AutoCollapseUnrelatedTreeNodes = savedAutoCollapse;
				settings.AutoCollapseCurrentTreeNodeChildren = savedCollapseSelf;
			}
		});
		sta.SetApartmentState(ApartmentState.STA);
		sta.Start();
		Assert.True(sta.Join(TimeSpan.FromSeconds(8)), "STA 目录树自动整理测试超时");
		if (staFailure is not null) {
			throw new InvalidOperationException("FolderTreeController 自动收起其他分支测试失败", staFailure);
		}
	}

	[Fact]
	public async Task LastTabCloseBehavior_SupportsResetThisPc_CloseWindow_AndWelcomePage() {
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		LastTabCloseBehavior savedBehavior = settings.LastTabCloseBehavior;
		string tempDir = Path.Combine(Path.GetTempPath(), $"SfeLastTab_{Guid.NewGuid():N}");
		Directory.CreateDirectory(tempDir);

		try {
			// 1. ResetToThisPc：仅剩唯一空白“此电脑”标签时隐藏关闭按钮；导航到目录后重新显示，关闭时重置回此电脑并可撤销
			settings.LastTabCloseBehavior = LastTabCloseBehavior.ResetToThisPc;
			using (MainWindowViewModel vm = new()) {
				Assert.Single(vm.Tabs);
				Assert.Equal(System.Windows.Visibility.Collapsed, vm.Tabs[0].CloseButtonVisibility);

				ExplorerLocation dirLoc = ExplorerLocation.FromLocalPath(tempDir);
				await vm.NavigateActiveTabAsync(dirLoc);
				await WaitNavigationIdleAsync(vm, dirLoc);
				Assert.Equal(System.Windows.Visibility.Visible, vm.Tabs[0].CloseButtonVisibility);

				bool windowCloseRequested = false;
				vm.RequestWindowClose += () => windowCloseRequested = true;
				vm.CloseTab(vm.Tabs[0]);

				Assert.False(windowCloseRequested);
				Assert.Single(vm.Tabs);
				Assert.NotNull(vm.ActiveTab);
				Assert.Equal(LocationKind.ThisPc, vm.Tabs[0].CurrentLocation.Kind);
				Assert.Equal(System.Windows.Visibility.Collapsed, vm.Tabs[0].CloseButtonVisibility);
				Assert.True(vm.CanRestoreClosedTab);
			}

			// 2. CloseWindow：关闭最后一个未锁定标签时请求关闭窗口并保留快照；锁定标签仍不可关闭
			settings.LastTabCloseBehavior = LastTabCloseBehavior.CloseWindow;
			using (MainWindowViewModel vm = new()) {
				Assert.Single(vm.Tabs);
				Assert.Equal(System.Windows.Visibility.Visible, vm.Tabs[0].CloseButtonVisibility);

				ExplorerLocation dirLoc = ExplorerLocation.FromLocalPath(tempDir);
				await vm.NavigateActiveTabAsync(dirLoc);
				await WaitNavigationIdleAsync(vm, dirLoc);

				vm.ToggleTabLock(vm.Tabs[0]);
				bool closeRequested = false;
				vm.RequestWindowClose += () => closeRequested = true;
				vm.CloseTab(vm.Tabs[0]);
				Assert.False(closeRequested);
				Assert.Single(vm.Tabs);

				vm.ToggleTabLock(vm.Tabs[0]);
				vm.CloseTab(vm.Tabs[0]);
				Assert.True(closeRequested);
				Assert.Empty(vm.Tabs);
				Assert.Null(vm.ActiveTab);
				Assert.True(vm.CanRestoreClosedTab);
			}

			// 3. ShowWelcomePage：关闭最后一个标签后进入 0 标签欢迎页，支持恢复、侧栏导航与拖放退出欢迎页
			settings.LastTabCloseBehavior = LastTabCloseBehavior.ShowWelcomePage;
			using (MainWindowViewModel vm = new()) {
				Assert.Equal(System.Windows.Visibility.Visible, vm.Tabs[0].CloseButtonVisibility);
				ExplorerLocation dirLoc = ExplorerLocation.FromLocalPath(tempDir);
				await vm.NavigateActiveTabAsync(dirLoc);
				await WaitNavigationIdleAsync(vm, dirLoc);

				bool closeRequested = false;
				vm.RequestWindowClose += () => closeRequested = true;
				vm.CloseTab(vm.Tabs[0]);

				Assert.False(closeRequested);
				Assert.Empty(vm.Tabs);
				Assert.Null(vm.ActiveTab);
				Assert.False(vm.HasActiveTab);
				Assert.Equal(System.Windows.Visibility.Visible, vm.WelcomePageVisibility);
				Assert.Equal(System.Windows.Visibility.Collapsed, vm.ActiveTabChromeVisibility);
				Assert.Equal(System.Windows.Visibility.Collapsed, vm.DetailsViewVisibility);
				Assert.Equal(System.Windows.Visibility.Collapsed, vm.ThisPcViewVisibility);
				Assert.Equal(System.Windows.Visibility.Collapsed, vm.EmptyOverlayVisibility);
				Assert.False(vm.TitleName.StartsWith(" - ", StringComparison.Ordinal));
				Assert.True(vm.CanRestoreClosedTab);
				Assert.Equal(System.Windows.Visibility.Visible, vm.WelcomeRestoreTabVisibility);

				// 在 0 标签欢迎页通过侧栏导航（NavigateActiveTabAsync）自动新建标签退出欢迎页
				await vm.NavigateActiveTabAsync(dirLoc);
				await WaitNavigationIdleAsync(vm, dirLoc);
				Assert.Single(vm.Tabs);
				Assert.NotNull(vm.ActiveTab);
				Assert.Equal(System.Windows.Visibility.Collapsed, vm.WelcomePageVisibility);
				Assert.Equal(System.Windows.Visibility.Visible, vm.ActiveTabChromeVisibility);

				// 再用 CloseAllUnlockedTabs 回到欢迎页，然后拖入路径打开新标签
				vm.CloseAllUnlockedTabs();
				Assert.Empty(vm.Tabs);
				Assert.Equal(System.Windows.Visibility.Visible, vm.WelcomePageVisibility);

				vm.OpenDroppedPathsFromWelcome([tempDir]);
				await WaitNavigationIdleAsync(vm, dirLoc);
				Assert.Single(vm.Tabs);
				Assert.Equal(System.Windows.Visibility.Collapsed, vm.WelcomePageVisibility);

				// 回到欢迎页后通过恢复已关闭标签退出欢迎页
				vm.CloseTab(vm.Tabs[0]);
				Assert.Empty(vm.Tabs);
				ExplorerTabViewModel? restored = vm.RestoreLastClosedTab();
				Assert.NotNull(restored);
				Assert.Single(vm.Tabs);
				Assert.Equal(System.Windows.Visibility.Collapsed, vm.WelcomePageVisibility);
			}

			// 4. 配置中心独立「标签页」页面加载、快照与实时切换 CloseButtonVisibility
			SimpleFileExplorer.Views.Dialogs.SettingsDialogViewModel settingsVm = new();
			settingsVm.InitializeDialogCommands();
			AppSettingsModel seed = AppSettingsModel.CreateWithDefaults();
			seed.LastTabCloseBehavior = LastTabCloseBehavior.ShowWelcomePage;
			SimpleFileExplorer.Views.Dialogs.SettingsDialogParameter param = new(
				seed,
				InitialCategoryKey: SimpleFileExplorer.Views.Dialogs.SettingsCategoryKeys.Tabs
			);
			((SimpleFileExplorer.Framework.Mvvm.ISupportParentViewModel)settingsVm).ParentViewModel = new object();
			((SimpleFileExplorer.Framework.Mvvm.ISupportParameter)settingsVm).Parameter = param;

			Assert.Equal(System.Windows.Visibility.Visible, settingsVm.PageTabsVisibility);
			Assert.Equal(LastTabCloseBehavior.ShowWelcomePage, settingsVm.SelectedLastTabCloseBehavior);
			Assert.False(settingsVm.HasPendingChanges);

			settingsVm.SelectedLastTabCloseBehavior = LastTabCloseBehavior.CloseWindow;
			Assert.True(settingsVm.HasPendingChanges);
			AppSettingsModel exported = settingsVm.BuildCurrentSnapshot();
			Assert.Equal(LastTabCloseBehavior.CloseWindow, exported.LastTabCloseBehavior);

			// 实时应用到 MainWindowViewModel 时立即刷新单一空白此电脑标签页的关闭按钮可见性
			settings.LastTabCloseBehavior = LastTabCloseBehavior.ResetToThisPc;
			using (MainWindowViewModel liveVm = new()) {
				Assert.Equal(System.Windows.Visibility.Collapsed, liveVm.Tabs[0].CloseButtonVisibility);
				liveVm.ApplyUpdatedSettings(exported);
				Assert.Equal(System.Windows.Visibility.Visible, liveVm.Tabs[0].CloseButtonVisibility);

				liveVm.SetLastTabCloseBehavior(LastTabCloseBehavior.ResetToThisPc);
				Assert.Equal(System.Windows.Visibility.Collapsed, liveVm.Tabs[0].CloseButtonVisibility);

				// 5. 标签栏空白区右键菜单包含核心动作与三级设置子菜单
				Exception? staEx = null;
				Thread sta = new(() => {
					try {
						ContextMenu blankTabMenu = SimpleFileExplorer.Views.ExplorerContextMenuBuilder.BuildTabStripBlankContextMenu(
							new Border(),
							liveVm
						);
						List<string> titles = ExtractMenuTitles(blankTabMenu);
						Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Shortcut_Title_TabNew, titles);
						Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Shortcut_Title_SearchNewTab, titles);
						Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_Tab_BatchClose, titles);
						Assert.Contains(SimpleFileExplorer.Strings.AppStrings.TabBarMenu_LastTabCloseBehavior, titles);
						Assert.Contains(SimpleFileExplorer.Strings.AppStrings.TabBarMenu_ButtonPosition, titles);
						Assert.Contains(SimpleFileExplorer.Strings.AppStrings.TabBarMenu_AnimationStyle, titles);
						Assert.Contains(SimpleFileExplorer.Strings.AppStrings.TabBarMenu_TabSettingsEllipsis, titles);
					} catch (Exception ex) {
						staEx = ex;
					}
				});
				sta.SetApartmentState(ApartmentState.STA);
				sta.Start();
				Assert.True(sta.Join(TimeSpan.FromSeconds(8)), "标签栏空白区右键菜单测试超时");
				if (staEx is not null) {
					throw new InvalidOperationException("标签栏空白区右键菜单测试失败", staEx);
				}
			}
		} finally {
			settings.LastTabCloseBehavior = savedBehavior;
			if (Directory.Exists(tempDir)) {
				try {
					Directory.Delete(tempDir, recursive: true);
				} catch {
				}
			}
		}
	}

	private static async Task WaitNavigationIdleAsync(MainWindowViewModel vm, ExplorerLocation expectedLocation) {
		for (int i = 0; i < 80; i++) {
			ExplorerTabViewModel? tab = vm.ActiveTab;
			if (tab is not null
				&& tab.HasLoadedOnce
				&& !tab.IsLoading
				&& tab.CurrentLocation == expectedLocation
				&& vm.CurrentLocation == expectedLocation
				&& ReferenceEquals(vm.CurrentEntries, tab.Entries)) {
				return;
			}
			await Task.Delay(15);
		}
	}
}
