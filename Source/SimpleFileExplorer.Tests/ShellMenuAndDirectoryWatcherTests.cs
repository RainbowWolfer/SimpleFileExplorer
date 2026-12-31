using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class ShellMenuAndDirectoryWatcherTests {
	[Fact]
	public async Task ActiveDirectoryWatchController_CoalescesHighFrequencyBuildBurstAndTracksChainedRenames() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M5_Watch_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);

		string originFile = Path.Combine(sandbox, "draft.txt");
		await File.WriteAllTextAsync(originFile, "v0");

		ConcurrentQueue<DirectoryChangeBatch> batches = new();
		ActiveDirectoryWatchController watcher = new(
			batches.Enqueue,
			debounceMilliseconds: 90,
			maxCoalesceWindowMilliseconds: 400
		);

		try {
			watcher.WatchLocation(ExplorerLocation.FromLocalPath(sandbox));

			// 模拟构建期高频文件创建风暴 + 同一防抖窗口内的链式重命名 draft.txt -> stage1.txt -> final_release.txt
			for (int i = 0; i < 25; i++) {
				string burstFile = Path.Combine(sandbox, $"obj_artifact_{i:D2}.tmp");
				await File.WriteAllTextAsync(burstFile, "bin");
			}

			string stage1File = Path.Combine(sandbox, "stage1.txt");
			string finalFile = Path.Combine(sandbox, "final_release.txt");
			File.Move(originFile, stage1File);
			File.Move(stage1File, finalFile);

			for (int wait = 0; wait < 30 && batches.IsEmpty; wait++) {
				await Task.Delay(30);
			}
			// 再等一个静默周期，收集可能的尾随批次
			await Task.Delay(140);

			Assert.False(batches.IsEmpty);
			// 27 次底层磁盘操作必须被防抖节流合并为极少数批次（远小于逐条触发）
			Assert.InRange(batches.Count, 1, 4);

			bool sawStructural = false;
			string? mappedTarget = null;
			foreach (DirectoryChangeBatch b in batches) {
				if (b.HasStructuralChange) {
					sawStructural = true;
				}
				if (b.RenamedPathMap.TryGetValue(originFile, out string? target)) {
					mappedTarget = target;
				} else if (mappedTarget is not null && b.RenamedPathMap.TryGetValue(mappedTarget, out string? nextHop)) {
					mappedTarget = nextHop;
				}
			}

			Assert.True(sawStructural);
			Assert.Equal(finalFile, mappedTarget, ignoreCase: true);

			// 验证停止监听后底层目录句柄立即释放，目录可直接物理删除无锁死
			watcher.Dispose();
			Directory.Delete(sandbox, recursive: true);
			Assert.False(Directory.Exists(sandbox));
		} finally {
			watcher.Dispose();
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public async Task MainWindowViewModel_LiveWatcherDefersDuringUserEditAndRemapsRenamedSelection() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M5_LiveVm_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);
		string alphaFile = Path.Combine(sandbox, "alpha.txt");
		string targetDoc = Path.Combine(sandbox, "selected_doc.md");
		string renamedDoc = Path.Combine(sandbox, "selected_doc_v2.md");
		string externalLog = Path.Combine(sandbox, "external_build.log");

		await File.WriteAllTextAsync(alphaFile, "a");
		await File.WriteAllTextAsync(targetDoc, "doc");

		bool isInteracting = false;
		using MainWindowViewModel vm = MainWindowViewModel.CreateSingleTab(sandbox);
		vm.QueryIsUserInteracting = () => isInteracting;

		try {
			await vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(sandbox), recordHistory: false, selectChildFullPath: targetDoc, syncTree: false);
			Assert.Equal(2, vm.CurrentEntries.Length);
			Assert.Equal(targetDoc, vm.ActiveTab!.GetFocusedItemPath(), ignoreCase: true);

			// 模拟用户正在进行 F2 原位重命名，此时外部程序新建文件并重命名了当前选中文件
			isInteracting = true;
			await File.WriteAllTextAsync(externalLog, "log");
			File.Move(targetDoc, renamedDoc);

			// 等待超过默认 220ms 防抖窗口，确认编辑交互期间列表不被强行打断替换
			await Task.Delay(360);
			Assert.Equal(2, vm.CurrentEntries.Length);

			// 用户结束交互后立即冲刷延迟批次：列表更新为 3 项，且原选中态自动跟随到重命名后的 selected_doc_v2.md
			isInteracting = false;
			vm.FlushDeferredDirectoryWatch();

			for (int i = 0; i < 30 && vm.CurrentEntries.Length != 3; i++) {
				await Task.Delay(25);
			}

			Assert.Equal(3, vm.CurrentEntries.Length);
			Assert.Equal(renamedDoc, vm.ActiveTab.GetFocusedItemPath(), ignoreCase: true);
		} finally {
			vm.Dispose();
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public async Task ShellIntegrationService_ProbesNativeIContextMenuForSingleMultiAndBackgroundOnSta() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M5_ShellMenu_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);
		string file1 = Path.Combine(sandbox, "one.txt");
		string file2 = Path.Combine(sandbox, "two.json");
		await File.WriteAllTextAsync(file1, "1");
		await File.WriteAllTextAsync(file2, "{}");

		try {
			TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
			Thread sta = new(() => {
				try {
					ShellIntegrationService svc = ShellIntegrationService.Instance;

					bool singleOk = svc.TryProbeNativeContextMenuCount([file1], isFolderBackground: false, out int singleCount);
					Assert.True(singleOk);
					Assert.True(singleCount > 0);

					bool multiOk = svc.TryProbeNativeContextMenuCount([file1, file2], isFolderBackground: false, out int multiCount);
					Assert.True(multiOk);
					Assert.True(multiCount > 0);

					bool bgOk = svc.TryProbeNativeContextMenuCount([sandbox], isFolderBackground: true, out int bgCount);
					Assert.True(bgOk);
					Assert.True(bgCount > 0);

					bool thisPcItemOk = svc.TryProbeNativeContextMenuCount([ShellIntegrationService.ThisPcShellParsingName], isFolderBackground: false, out int thisPcItemCount);
					Assert.True(thisPcItemOk);
					Assert.True(thisPcItemCount > 0);

					bool thisPcBgOk = svc.TryProbeNativeContextMenuCount([ShellIntegrationService.ThisPcShellParsingName], isFolderBackground: true, out int thisPcBgCount);
					Assert.True(thisPcBgOk);
					Assert.True(thisPcBgCount > 0);

					bool rbBgOk = svc.TryProbeNativeContextMenuCount([ShellIntegrationService.RecycleBinShellParsingName], isFolderBackground: true, out int rbBgCount);
					Assert.True(rbBgOk);
					Assert.True(rbBgCount > 0);

					tcs.SetResult(true);
				} catch (Exception ex) {
					tcs.SetException(ex);
				}
			}) {
				IsBackground = true,
			};
			sta.SetApartmentState(ApartmentState.STA);
			sta.Start();
			_ = await tcs.Task;
		} finally {
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public void QuickAccessPin_LiveSyncsWithFolderTreeControllerCleanly() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M5_Pin_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);
		const string pinTitle = "SFE_M5_UnitPin";
		using FolderTreeController tree = new();

		try {
			Assert.True(QuickAccessService.Instance.Pin(sandbox, pinTitle));
			Assert.True(QuickAccessService.Instance.IsPinned(sandbox));
			Assert.Contains(tree.QuickAccessRoot.Children, n => string.Equals(n.Title, pinTitle, StringComparison.Ordinal));

			Assert.True(QuickAccessService.Instance.Unpin(sandbox));
			Assert.False(QuickAccessService.Instance.IsPinned(sandbox));
			Assert.DoesNotContain(tree.QuickAccessRoot.Children, n => string.Equals(n.Title, pinTitle, StringComparison.Ordinal));
		} finally {
			_ = QuickAccessService.Instance.Unpin(sandbox);
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public void ShellIntegrationService_ResolvesNativeMenuTargetsAndSyncsNativeMenuThemeSafely() {
		Assert.True(ShellIntegrationService.TryResolveNativeShellMenuTarget(
			ExplorerLocation.FromLocalPath(@"C:\Windows"),
			isFolderBackground: true,
			out string localBg
		));
		Assert.Equal(@"C:\Windows", localBg);

		Assert.True(ShellIntegrationService.TryResolveNativeShellMenuTarget(
			ExplorerLocation.ThisPc,
			isFolderBackground: true,
			out string thisPcBg
		));
		Assert.Equal(ShellIntegrationService.ThisPcShellParsingName, thisPcBg);

		Assert.True(ShellIntegrationService.TryResolveNativeShellMenuTarget(
			ExplorerLocation.RecycleBin,
			isFolderBackground: true,
			out string rbBg
		));
		Assert.Equal(ShellIntegrationService.RecycleBinShellParsingName, rbBg);

		Assert.False(ShellIntegrationService.TryResolveNativeShellMenuTarget(
			ExplorerLocation.QuickAccess,
			isFolderBackground: true,
			out _
		));
		Assert.True(ShellIntegrationService.TryResolveNativeShellMenuTarget(
			ExplorerLocation.QuickAccess,
			isFolderBackground: false,
			out string qaItem
		));
		Assert.Equal(ShellIntegrationService.QuickAccessShellParsingName, qaItem);

		Assert.True(ShellIntegrationService.TryResolveNativeShellMenuTarget(
			ExplorerLocation.CreateArchive(@"D:\demo.zip", null),
			isFolderBackground: false,
			out string archiveRoot
		));
		Assert.Equal(@"D:\demo.zip", archiveRoot);

		Assert.False(ShellIntegrationService.TryResolveNativeShellMenuTarget(
			ExplorerLocation.CreateArchive(@"D:\demo.zip", "sub"),
			isFolderBackground: false,
			out _
		));
		Assert.False(ShellIntegrationService.TryResolveNativeShellMenuTarget(
			ExplorerLocation.CreateSearch(ExplorerLocation.FromLocalPath(@"C:\Windows"), "*.exe"),
			isFolderBackground: true,
			out _
		));

		Framework.Enums.AppTheme originalTheme = ThemeManager.Instance.Theme;
		try {
			ThemeManager.Instance.SetTheme(Framework.Enums.AppTheme.Dark, force: true);
			ThemeManager.SyncNativeAppAndMenuTheme(forceFlush: true);
			ThemeManager.Instance.SetTheme(Framework.Enums.AppTheme.Light, force: true);
			ThemeManager.SyncNativeAppAndMenuTheme(forceFlush: true);
		} finally {
			ThemeManager.Instance.SetTheme(originalTheme, force: true);
		}
	}

	[Fact]
	public void QuickAccessDragPin_ResolvesDirectoriesSafelyAndInsertsAtSlot() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_QA_DragPin_" + Guid.NewGuid().ToString("N"));
		string dirA = Path.Combine(sandbox, "FolderA");
		string dirB = Path.Combine(sandbox, "FolderB");
		string file1 = Path.Combine(sandbox, "note.txt");
		_ = Directory.CreateDirectory(dirA);
		_ = Directory.CreateDirectory(dirB);
		File.WriteAllText(file1, "hello");

		try {
			// 1. 混合文件与文件夹拖入快速访问：仅提取有效目录
			System.Windows.DataObject mixedData = new(System.Windows.DataFormats.FileDrop, new[] { dirA, file1, dirB });
			System.Windows.DragDropEffects pinEff = Framework.FileOperations.ExplorerDropHelper.ResolveQuickAccessPinDropEffect(
				mixedData,
				System.Windows.DragDropEffects.Copy | System.Windows.DragDropEffects.Move | System.Windows.DragDropEffects.Link,
				out System.Collections.Generic.List<string> extractedDirs
			);
			Assert.Equal(System.Windows.DragDropEffects.Link, pinEff);
			Assert.Equal(2, extractedDirs.Count);
			Assert.Equal(ExplorerLocation.NormalizeLocalPath(dirA), extractedDirs[0], ignoreCase: true);
			Assert.Equal(ExplorerLocation.NormalizeLocalPath(dirB), extractedDirs[1], ignoreCase: true);

			// 2. 纯文件拖入快速访问拒绝固定
			System.Windows.DataObject fileOnly = new(System.Windows.DataFormats.FileDrop, new[] { file1 });
			Assert.Equal(
				System.Windows.DragDropEffects.None,
				Framework.FileOperations.ExplorerDropHelper.ResolveQuickAccessPinDropEffect(fileOnly, System.Windows.DragDropEffects.Link, out _)
			);

			// 3. 标签页/面包屑引用拖拽安全护栏：禁止回收站删除与无 Ctrl 移入普通文件夹
			System.Windows.DataObject refData = Framework.FileOperations.ExplorerDropHelper.CreateDirectoryReferenceDataObject(dirA);
			Assert.True(Framework.FileOperations.ExplorerDropHelper.IsQuickAccessPinSource(refData));
			Assert.Equal(
				System.Windows.DragDropEffects.None,
				Framework.FileOperations.ExplorerDropHelper.ResolveRecycleBinDropEffect(refData, System.Windows.DragDropEffects.Move | System.Windows.DragDropEffects.Copy, out _)
			);
			Assert.Equal(
				System.Windows.DragDropEffects.None,
				Framework.FileOperations.ExplorerDropHelper.ResolveDropEffect(refData, System.Windows.DragDropKeyStates.None, System.Windows.DragDropEffects.Copy | System.Windows.DragDropEffects.Link, dirB, out _)
			);
			Assert.Equal(
				System.Windows.DragDropEffects.Copy,
				Framework.FileOperations.ExplorerDropHelper.ResolveDropEffect(refData, System.Windows.DragDropKeyStates.ControlKey, System.Windows.DragDropEffects.Copy | System.Windows.DragDropEffects.Link, dirB, out _)
			);

			// 4. PinManyAt 按槽位插入并支持已有项重排不重复
			Assert.True(QuickAccessService.Instance.PinManyAt([dirA, dirB], insertIndex: 0, out int added, out int moved));
			Assert.Equal(2, added);
			Assert.Equal(0, moved);
			Assert.Equal(0, QuickAccessService.Instance.IndexOf(dirA));
			Assert.Equal(1, QuickAccessService.Instance.IndexOf(dirB));

			Assert.True(QuickAccessService.Instance.PinAt(dirB, insertIndex: 0));
			Assert.Equal(0, QuickAccessService.Instance.IndexOf(dirB));
			Assert.Equal(1, QuickAccessService.Instance.IndexOf(dirA));
		} finally {
			_ = QuickAccessService.Instance.Unpin(dirA);
			_ = QuickAccessService.Instance.Unpin(dirB);
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public async Task UndoToast_UnpinQuickAccessAndClearRecentRestoreExactState() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_UndoToast_" + Guid.NewGuid().ToString("N"));
		string dir = Path.Combine(sandbox, "PinnedSample");
		_ = Directory.CreateDirectory(dir);
		const string alias = "测试别名";

		using MainWindowViewModel vm = new();
		Controls.UndoToastNotification? lastToast = null;
		vm.UndoToastRequested += n => lastToast = n;

		try {
			Assert.True(QuickAccessService.Instance.PinAt(dir, 0, alias, RW.Icons.IconNameEnum.Star_Regular));
			Assert.Equal(0, QuickAccessService.Instance.IndexOf(dir));

			// 1. 取消固定触发 Undo Toast，点击撤销后按原位置、原别名、原图标精准还原
			vm.ToggleQuickAccessPin(dir);
			Assert.False(QuickAccessService.Instance.IsPinned(dir));
			Assert.NotNull(lastToast);
			Assert.Contains(alias, lastToast!.Message);
			Assert.NotNull(lastToast.UndoAsync);

			await lastToast.UndoAsync!();
			Assert.True(QuickAccessService.Instance.TryGetItem(dir, out QuickAccessItemModel? restored, out int restoredIdx));
			Assert.Equal(0, restoredIdx);
			Assert.Equal(alias, restored!.Title);
			Assert.Equal(RW.Icons.IconNameEnum.Star_Regular, restored.Icon);

			// 2. 清除最近访问标记触发 Undo Toast 并可一键恢复
			RecentVisitedLocationsService.Instance.RecordVisit(ExplorerLocation.FromLocalPath(dir));
			int countBeforeClear = RecentVisitedLocationsService.Instance.Count;
			Assert.True(countBeforeClear > 0);

			lastToast = null;
			vm.ClearRecentVisitedLocationsWithUndo();
			Assert.Equal(0, RecentVisitedLocationsService.Instance.Count);
			Assert.NotNull(lastToast);
			Assert.NotNull(lastToast!.UndoAsync);

			await lastToast.UndoAsync!();
			Assert.Equal(countBeforeClear, RecentVisitedLocationsService.Instance.Count);
		} finally {
			_ = QuickAccessService.Instance.Unpin(dir);
			RecentVisitedLocationsService.Instance.Remove(dir);
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public async Task ShellIntegrationService_HandlesCustomShellNamespaceExtensionFolderLikeFonts() {
		// 1. 回退参数逻辑校验：父目录为自定义外壳命名空间扩展时，直接打开父目录，避免 /select 误跳回桌面
		Assert.Equal(
			"\"C:\\Windows\\Fonts\"",
			ShellIntegrationService.BuildExplorerRevealFallbackArguments(
				@"C:\Windows\Fonts\8514oem.fon",
				@"C:\Windows\Fonts",
				selectTarget: true,
				ShellIntegrationService.OpenAndSelectPidlResult.ChildNotInShellNamespace
			)
		);
		Assert.Equal(
			"/select,\"C:\\Windows\\explorer.exe\"",
			ShellIntegrationService.BuildExplorerRevealFallbackArguments(
				@"C:\Windows\explorer.exe",
				@"C:\Windows",
				selectTarget: true,
				ShellIntegrationService.OpenAndSelectPidlResult.Failed
			)
		);
		Assert.Equal(
			"\"C:\\Windows\\Fonts\"",
			ShellIntegrationService.BuildExplorerRevealFallbackArguments(
				@"C:\Windows\Fonts",
				@"C:\Windows",
				selectTarget: false,
				ShellIntegrationService.OpenAndSelectPidlResult.Failed
			)
		);

		// 2. 真实环境 C:\Windows\Fonts 下的 fontext.dll 命名空间探测与文件系统 PIDL 回退
		string fontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
		if (string.IsNullOrWhiteSpace(fontsDir) || !Directory.Exists(fontsDir)) {
			return;
		}

		string[] fontFiles = Directory.GetFiles(fontsDir, "*.fon");
		if (fontFiles.Length < 2) {
			fontFiles = Directory.GetFiles(fontsDir, "*.ttf");
		}
		if (fontFiles.Length < 2) {
			return;
		}

		string fontA = fontFiles[0];
		string fontB = fontFiles[1];

		TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
		Thread sta = new(() => {
			try {
				ShellIntegrationService svc = ShellIntegrationService.Instance;

				// C:\Windows\Fonts 的子文件无法被普通 SHParseDisplayName 解析，应被识别为 ChildNotInShellNamespace
				Assert.True(ShellIntegrationService.IsChildOutsideParentShellNamespace(fontsDir, [fontA]));

				// 普通目录（C:\Windows\explorer.exe）可正常解析，不应误判
				string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
				string explorerExe = Path.Combine(winDir, "explorer.exe");
				if (File.Exists(explorerExe)) {
					Assert.False(ShellIntegrationService.IsChildOutsideParentShellNamespace(winDir, [explorerExe]));
				}

				// 单个与多选字体文件通过 IFileSystemBindData 回退后，均可获取完整原生外壳菜单（含 properties）与多选 DataObject
				Assert.True(svc.TryProbeNativeContextMenuCount([fontA], isFolderBackground: false, out int singleCount));
				Assert.True(singleCount > 0);

				Assert.True(svc.TryProbeNativeContextMenuCount([fontA, fontB], isFolderBackground: false, out int multiCount));
				Assert.True(multiCount > 0);

				Assert.True(ShellIntegrationService.TryProbeMultiItemPropertiesDataObject([fontA]));
				Assert.True(ShellIntegrationService.TryProbeMultiItemPropertiesDataObject([fontA, fontB]));

				// 对抗边界：不存在的文件不应触发伪 PIDL
				Assert.False(ShellIntegrationService.TryProbeMultiItemPropertiesDataObject([Path.Combine(fontsDir, "__nonexistent_font_file__.fon")]));

				tcs.SetResult(true);
			} catch (Exception ex) {
				tcs.SetException(ex);
			}
		}) {
			IsBackground = true,
		};
		sta.SetApartmentState(ApartmentState.STA);
		sta.Start();
		_ = await tcs.Task;
	}
}
