using RW.Icons;
using SimpleFileExplorer.Controls;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace SimpleFileExplorer.Views;

/// <summary>
/// 统一五段骨架双轨制右键菜单构建器：
/// 将「标签页、目录树节点、文件/文件夹列表项、列表空白处」四大菜单的共享能力块（打开终端、快速访问固定、多格式复制路径、分析与诊断、新建项目）
/// 沉淀为单一权威源，确保全软件术语一致、图标一致、层次清晰、零括号冗余说明，并将高危批量动作隔离至二级子菜单。
/// </summary>
internal static class ExplorerContextMenuBuilder {
	// ==================== 1. 标签页右键菜单（五段瘦身：20 项 → 11 项，高危批量关闭收进二级） ====================

	public static ContextMenu BuildTabContextMenu(
		UIElement placementTarget,
		MainWindowViewModel vm,
		ExplorerTabViewModel tab
	) {
		ContextMenu menu = new() {
			PlacementTarget = placementTarget,
			Placement = PlacementMode.Bottom,
		};

		int idx = vm.Tabs.IndexOf(tab);
		bool isLocalTab = tab.CurrentLocation.Kind == LocationKind.LocalPath && !string.IsNullOrWhiteSpace(tab.CurrentLocation.Path);
		bool canBranchTab = isLocalTab || tab.CurrentLocation.IsArchiveLocation;
		string? resolvedLocalDir = vm.ResolveTabLocalDirectoryPath(tab);
		bool hasRealDir = !string.IsNullOrEmpty(resolvedLocalDir) && Directory.Exists(resolvedLocalDir);

		// ① 创建与恢复
		_ = menu.Items.Add(CreateActionItem(
			"新建标签页",
			GetShortcutGesture(ShortcutActionIds.TabNew),
			IconNameEnum.Add_Regular,
			() => vm.NewTabCommand.Execute(null)
		));
		MenuItem restoreClosedItem = CreateActionItem(
			"恢复关闭的标签页",
			GetShortcutGesture(ShortcutActionIds.TabRestoreClosed),
			IconNameEnum.ArrowCounterclockwise_Regular,
			() => _ = vm.RestoreLastClosedTab()
		);
		restoreClosedItem.IsEnabled = vm.CanRestoreClosedTab;
		if (vm.NextClosedTabTitle is { Length: > 0 } lastClosed) {
			restoreClosedItem.ToolTip = $"恢复：{lastClosed}";
		}
		_ = menu.Items.Add(restoreClosedItem);
		_ = menu.Items.Add(CreateActionItem(
			"复制标签页",
			GetShortcutGesture(ShortcutActionIds.TabDuplicate),
			IconNameEnum.Copy_Regular,
			() => vm.DuplicateTab(tab)
		));

		// ② 状态、视图与窗口移动
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateActionItem(
			tab.IsLocked ? "解锁标签页" : "锁定标签页",
			GetShortcutGesture(ShortcutActionIds.TabToggleLock),
			tab.IsLocked ? IconNameEnum.LockOpen_Regular : IconNameEnum.LockClosed_Regular,
			() => vm.ToggleTabLock(tab)
		));
		_ = menu.Items.Add(CreateActionItem(
			"重命名标签...",
			GetShortcutGesture(ShortcutActionIds.TabRenameAlias),
			IconNameEnum.Rename_Regular,
			() => vm.PromptRenameTabAlias(tab)
		));
		if (tab.HasCustomTitle) {
			_ = menu.Items.Add(CreateActionItem(
				"恢复默认名称",
				null,
				IconNameEnum.ArrowUndo_Regular,
				() => vm.ClearTabAlias(tab)
			));
		}
		MenuItem branchToggleItem = CreateActionItem(
			tab.IsBranchViewActive ? "退出展开视图" : "开启展开视图",
			GetShortcutGesture(ShortcutActionIds.ViewBranchToggle),
			IconNameEnum.Branch_Regular,
			() => vm.ToggleBranchViewForTab(tab)
		);
		branchToggleItem.IsEnabled = canBranchTab;
		_ = menu.Items.Add(branchToggleItem);
		_ = menu.Items.Add(BuildTabMoveAndWindowSubmenu(vm, tab, idx));

		// ③ 目录快捷（与目录树、列表菜单 100% 共享构建器）
		_ = menu.Items.Add(new Separator());
		if (hasRealDir && resolvedLocalDir is not null) {
			_ = menu.Items.Add(BuildTerminalSubmenu(vm, resolvedLocalDir, GetShortcutGesture(ShortcutActionIds.ToolsOpenTerminal)));
			if (GitStatusService.Instance.TryDiscoverRepositoryFast(resolvedLocalDir, out _, out _, out _)) {
				_ = menu.Items.Add(CreateActionItem(
					"打开 Git 工作台",
					GetShortcutGesture(ShortcutActionIds.ToolsOpenGitWorkbench),
					IconNameEnum.Branch_Regular,
					() => vm.OpenGitWorkbench(resolvedLocalDir)
				));
			}
			_ = menu.Items.Add(CreateActionItem(
				"在目录树中定位",
				GetShortcutGesture(ShortcutActionIds.NavLocateInTree),
				IconNameEnum.MyLocation_Regular,
				() => _ = vm.LocateSpecificLocationInTreeAsync(tab.CurrentLocation, tab)
			));
			_ = menu.Items.Add(CreateActionItem(
				"在资源管理器中打开",
				GetShortcutGesture(ShortcutActionIds.FileRevealInExplorer),
				IconNameEnum.FileExplorer,
				() => vm.OpenTabDirectoryInSystemExplorer(tab)
			));
		}
		if (isLocalTab) {
			_ = menu.Items.Add(BuildQuickAccessPinItem(
				vm,
				tab.CurrentLocation.Path,
				customAlias: null,
				gesture: GetShortcutGesture(ShortcutActionIds.ToolsToggleQuickAccessPin)
			));
		}
		if (!string.IsNullOrWhiteSpace(tab.AddressText)) {
			_ = menu.Items.Add(BuildSinglePathCopySubmenu(
				vm,
				isLocalTab ? tab.CurrentLocation.Path : tab.AddressText,
				isDirectoryLike: true
			));
		}

		// ④ 关闭与高危批量关闭隔离
		_ = menu.Items.Add(new Separator());
		MenuItem closeSelf = CreateActionItem(
			"关闭标签页",
			GetShortcutGesture(ShortcutActionIds.TabClose),
			IconNameEnum.Dismiss_Regular,
			() => vm.CloseTab(tab)
		);
		closeSelf.IsEnabled = !tab.IsLocked;
		_ = menu.Items.Add(closeSelf);
		_ = menu.Items.Add(BuildTabBatchCloseSubmenu(vm, tab, idx));

		return menu;
	}

	private static void AppendPluginCommandsForPlacement(
		ItemCollection targetItems,
		SimpleFileExplorer.PluginSdk.PluginCommandPlacement placement,
		SimpleFileExplorer.PluginSdk.PluginCommandContext context
	) {
		IReadOnlyList<PluginMenuCommandDescriptor> cmds = PluginManagerService.Instance.GetCommandsForPlacement(placement, context);
		if (cmds.Count == 0) {
			return;
		}
		if (cmds.Count <= 2) {
			foreach (PluginMenuCommandDescriptor cmd in cmds) {
				PluginMenuCommandDescriptor captured = cmd;
				_ = targetItems.Add(CreateActionItem(
					captured.Title,
					null,
					IconNameEnum.AppsAddIn_Regular,
					() => _ = captured.ExecuteAsync(context)
				));
			}
			return;
		}
		MenuItem sub = CreateSubmenuHeader("插件扩展", IconNameEnum.AppsAddIn_Regular);
		foreach (PluginMenuCommandDescriptor cmd in cmds) {
			PluginMenuCommandDescriptor captured = cmd;
			_ = sub.Items.Add(CreateActionItem(
				captured.Title,
				null,
				IconNameEnum.AppsAddIn_Regular,
				() => _ = captured.ExecuteAsync(context)
			));
		}
		_ = targetItems.Add(sub);
	}

	private static MenuItem BuildTabMoveAndWindowSubmenu(MainWindowViewModel vm, ExplorerTabViewModel tab, int idx) {
		MenuItem sub = CreateSubmenuHeader("移动与窗口", IconNameEnum.WindowMultiple_Regular);

		MenuItem moveLeftItem = CreateActionItem(
			"向左移动",
			GetShortcutGesture(ShortcutActionIds.TabMoveLeft),
			IconNameEnum.ArrowLeft_Regular,
			() => vm.MoveTabByDelta(tab, -1)
		);
		moveLeftItem.IsEnabled = idx > 0;
		_ = sub.Items.Add(moveLeftItem);

		MenuItem moveRightItem = CreateActionItem(
			"向右移动",
			GetShortcutGesture(ShortcutActionIds.TabMoveRight),
			IconNameEnum.ArrowRight_Regular,
			() => vm.MoveTabByDelta(tab, 1)
		);
		moveRightItem.IsEnabled = idx >= 0 && idx < vm.Tabs.Count - 1;
		_ = sub.Items.Add(moveRightItem);

		_ = sub.Items.Add(new Separator());
		if (tab.IsShowingSearchResults && !tab.IsDedicatedSearchTab) {
			_ = sub.Items.Add(CreateActionItem(
				"将搜索独立为新标签",
				GetShortcutGesture(ShortcutActionIds.SearchDetachToNewTab),
				IconNameEnum.TabDesktopNewPage_Regular,
				() => _ = vm.DetachActiveSearchToNewTab()
			));
		}
		_ = sub.Items.Add(CreateActionItem(
			"移至新窗口",
			GetShortcutGesture(ShortcutActionIds.TabMoveToNewWindow),
			IconNameEnum.WindowNew_Regular,
			() => vm.MoveTabToNewWindow(tab)
		));
		_ = sub.Items.Add(CreateActionItem(
			"在新窗口中打开",
			null,
			IconNameEnum.Open_Regular,
			() => vm.OpenTabInNewWindowCopy(tab)
		));
		_ = sub.Items.Add(new Separator());
		_ = sub.Items.Add(BuildTabAnimationStyleSubmenu(vm));
		return sub;
	}

	private static MenuItem BuildTabBatchCloseSubmenu(MainWindowViewModel vm, ExplorerTabViewModel tab, int idx) {
		MenuItem sub = CreateSubmenuHeader("批量关闭", IconNameEnum.DismissSquareMultiple_Regular);

		MenuItem closeOthers = CreateActionItem(
			"关闭其他标签页",
			GetShortcutGesture(ShortcutActionIds.TabCloseOthers),
			null,
			() => vm.CloseOtherTabs(tab)
		);
		closeOthers.IsEnabled = vm.Tabs.Count > 1;
		_ = sub.Items.Add(closeOthers);

		MenuItem closeLeft = CreateActionItem(
			"关闭左侧标签页",
			GetShortcutGesture(ShortcutActionIds.TabCloseLeft),
			null,
			() => vm.CloseTabsToLeft(tab)
		);
		closeLeft.IsEnabled = idx > 0;
		_ = sub.Items.Add(closeLeft);

		MenuItem closeRight = CreateActionItem(
			"关闭右侧标签页",
			GetShortcutGesture(ShortcutActionIds.TabCloseRight),
			null,
			() => vm.CloseTabsToRight(tab)
		);
		closeRight.IsEnabled = idx >= 0 && idx < vm.Tabs.Count - 1;
		_ = sub.Items.Add(closeRight);

		MenuItem closeDupes = CreateActionItem(
			"关闭重复标签页",
			GetShortcutGesture(ShortcutActionIds.TabCloseDuplicates),
			null,
			() => _ = vm.CloseDuplicatePathTabs()
		);
		closeDupes.IsEnabled = vm.Tabs.Count > 1;
		_ = sub.Items.Add(closeDupes);

		_ = sub.Items.Add(new Separator());
		_ = sub.Items.Add(CreateActionItem(
			"关闭全部未锁定",
			GetShortcutGesture(ShortcutActionIds.TabCloseAllUnlocked),
			IconNameEnum.DismissSquareMultiple_Regular,
			vm.CloseAllUnlockedTabs,
			isDestructiveAction: true
		));
		return sub;
	}

	// ==================== 2. 文件 / 文件夹列表项右键菜单（五段标准骨架） ====================

	public static ContextMenu BuildDetailsItemMenu(
		UIElement placementTarget,
		Dispatcher uiDispatcher,
		MainWindowViewModel vm,
		Point screenPixelPoint
	) {
		ContextMenu menu = CreateBasePopupMenu(placementTarget);
		ExplorerTabViewModel? tab = vm.ActiveTab;
		if (tab is null) {
			return menu;
		}

		List<FileEntry> selected = tab.SelectionModel.GetSelectedEntries(tab.Entries);
		if (selected.Count == 0) {
			return BuildDetailsBlankAreaMenu(placementTarget, uiDispatcher, vm, screenPixelPoint);
		}

		if (tab.CurrentLocation.Kind == LocationKind.RecycleBin) {
			return BuildRecycleBinItemMenu(placementTarget, vm, selected);
		}

		FileEntry primary = selected[0];
		int focusedIdx = tab.SelectionModel.FocusedIndex;
		if ((uint)focusedIdx < (uint)tab.Entries.Length && tab.SelectionModel.IsSelected(focusedIdx)) {
			primary = tab.Entries[focusedIdx];
		}

		bool isSingle = selected.Count == 1;
		bool isPrimaryDirLike = primary.IsDirectoryLike;
		bool isInArchive = tab.CurrentLocation.IsArchiveLocation;
		bool isPrimarySupportedArchive = !isInArchive && !isPrimaryDirLike && ArchiveFileSystemProvider.IsSupportedArchiveFile(primary.FullPath);
		bool isVirtualQuickAccess = tab.CurrentLocation.Kind == LocationKind.QuickAccess;
		bool canMutateSelected = tab.CurrentLocation.Kind == LocationKind.LocalPath && primary.Kind != FileEntryKind.Drive;

		// ① 打开与导航
		string openTitle = isSingle ? "打开" : $"打开“{primary.Name}”";
		IconNameEnum openIcon = isPrimarySupportedArchive
			? IconNameEnum.FolderZip_Regular
			: (isPrimaryDirLike ? IconNameEnum.FolderOpen_Regular : IconNameEnum.Open_Regular);
		_ = menu.Items.Add(CreateActionItem(
			openTitle,
			"Enter",
			openIcon,
			() => vm.ActivateItem(primary),
			isPrimaryAction: true
		));

		if (isSingle && primary.Kind != FileEntryKind.Drive) {
			_ = menu.Items.Add(CreateActionItem(
				"快速预览",
				GetShortcutGesture(ShortcutActionIds.PreviewQuickLook),
				IconNameEnum.Eye_Regular,
				vm.RequestQuickLookToggle
			));
		}

		if (isSingle && isPrimarySupportedArchive) {
			ExplorerLocation archLoc = ExplorerLocation.CreateArchive(primary.FullPath);
			_ = menu.Items.Add(CreateActionItem(
				"在新标签页中打开",
				null,
				IconNameEnum.TabDesktopNewPage_Regular,
				() => _ = vm.OpenNewTab(archLoc, activate: true)
			));
			_ = menu.Items.Add(CreateActionItem(
				"在此新建搜索标签页",
				null,
				IconNameEnum.Search_Regular,
				() => _ = vm.OpenNewDedicatedSearchTabAsync(archLoc)
			));

			MenuItem extractSub = CreateSubmenuHeader("解压", IconNameEnum.FolderArrowRight_Regular);
			_ = extractSub.Items.Add(CreateActionItem(
				"解压到同级...",
				null,
				IconNameEnum.FolderArrowRight_Regular,
				() => _ = vm.PromptAndExtractArchiveToSiblingAsync(primary.FullPath),
				isPrimaryAction: true
			));
			_ = extractSub.Items.Add(CreateActionItem(
				"解压到...",
				null,
				IconNameEnum.ArchiveArrowBack_Regular,
				() => _ = vm.ExtractArchiveToChosenFolderAsync(primary.FullPath)
			));
			_ = menu.Items.Add(extractSub);

			_ = menu.Items.Add(CreateActionItem(
				"外部程序打开",
				null,
				IconNameEnum.Open_Regular,
				() => vm.OpenLocalFileExternally(primary.FullPath, primary.Name)
			));
		}

		if (isInArchive) {
			_ = menu.Items.Add(CreateActionItem(
				isSingle ? "解压到..." : $"解压所选 {selected.Count:N0} 项...",
				null,
				IconNameEnum.FolderArrowRight_Regular,
				() => _ = vm.ExtractSelectedArchiveEntriesAsync(explicitDestinationDirectory: null)
			));
			string? hostParent = Path.GetDirectoryName(tab.CurrentLocation.Path);
			if (!string.IsNullOrEmpty(hostParent)) {
				_ = menu.Items.Add(CreateActionItem(
					"解压到所在目录",
					null,
					IconNameEnum.FolderOpen_Regular,
					() => _ = vm.ExtractSelectedArchiveEntriesAsync(hostParent)
				));
			}
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"复制",
				"Ctrl+C",
				IconNameEnum.Copy_Regular,
				vm.CopySelectionToClipboard
			));
		}

		if (tab.IsShowingSearchResults && !string.IsNullOrWhiteSpace(primary.FullPath)) {
			_ = menu.Items.Add(CreateActionItem(
				"打开所在文件夹",
				null,
				IconNameEnum.FolderOpen_Regular,
				() => vm.OpenContainingFolderAndSelect(primary, inNewTab: false)
			));
			_ = menu.Items.Add(CreateActionItem(
				"在新标签页打开所在文件夹",
				null,
				IconNameEnum.TabDesktopNewPage_Regular,
				() => vm.OpenContainingFolderAndSelect(primary, inNewTab: true)
			));
		}

		if (isSingle && isPrimaryDirLike) {
			ExplorerLocation targetLoc = primary.ToLocation();
			_ = menu.Items.Add(CreateActionItem(
				"在新标签页中打开",
				"Ctrl+Enter",
				IconNameEnum.TabDesktopNewPage_Regular,
				() => _ = vm.OpenNewTab(targetLoc, activate: true)
			));
			_ = menu.Items.Add(CreateActionItem(
				"在此新建搜索标签页",
				null,
				IconNameEnum.Search_Regular,
				() => _ = vm.OpenNewDedicatedSearchTabAsync(targetLoc)
			));
			_ = menu.Items.Add(CreateActionItem(
				"在新窗口中打开",
				null,
				IconNameEnum.WindowNew_Regular,
				() => _ = Services.ExplorerWindowManager.Instance.CreateAndShowWindow(targetLoc.AddressText)
			));
		} else if (isSingle && !isPrimaryDirLike && !isInArchive && !string.IsNullOrEmpty(primary.FullPath)) {
			_ = menu.Items.Add(CreateActionItem(
				"打开方式...",
				null,
				IconNameEnum.AppsList_Regular,
				() => vm.ShowOpenWithForPath(primary.FullPath)
			));
		}

		// ② 剪贴板编辑与重命名
		if (canMutateSelected) {
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem("剪切", "Ctrl+X", IconNameEnum.Cut_Regular, vm.CutSelectionToClipboard));
			_ = menu.Items.Add(CreateActionItem("复制", "Ctrl+C", IconNameEnum.Copy_Regular, vm.CopySelectionToClipboard));
			string? excludeDir = tab.CurrentLocation.Kind == LocationKind.LocalPath && !tab.CurrentLocation.IsArchiveLocation
				? tab.CurrentLocation.Path
				: null;
			_ = menu.Items.Add(BuildTransferTargetSubmenu(vm, isMove: false, excludeDirectory: excludeDir));
			_ = menu.Items.Add(BuildTransferTargetSubmenu(vm, isMove: true, excludeDirectory: excludeDir));

			if (isSingle && primary.Kind == FileEntryKind.Directory) {
				ClipboardInspectionResult clip = ExplorerClipboardService.Instance.InspectClipboard();
				bool canPasteIntoFolder = (clip.Kind == ClipboardPayloadKind.FileDrop && clip.FilePaths.Count > 0)
					|| (clip.Kind == ClipboardPayloadKind.ArchiveEntries && clip.ArchivePayload is not null);
				if (canPasteIntoFolder) {
					_ = menu.Items.Add(CreateActionItem(
						"粘贴到此文件夹",
						null,
						IconNameEnum.ClipboardPaste_Regular,
						() => _ = vm.PasteFilesIntoTargetDirectoryAsync(primary.FullPath)
					));
				}
			}

			if (isSingle) {
				_ = menu.Items.Add(CreateActionItem("重命名", "F2", IconNameEnum.Rename_Regular, vm.RequestRenameSelectedEntry));
			}

			_ = menu.Items.Add(CreateActionItem(
				"压缩为 .zip...",
				null,
				IconNameEnum.FolderZip_Regular,
				() => _ = vm.PromptAndCompressSelectionToZipAsync()
			));
		}

		// ③ 终端、固定、复制路径与分析诊断（共享统一块）
		string? terminalDir = isInArchive
			? null
			: (isPrimaryDirLike ? primary.FullPath : Path.GetDirectoryName(primary.FullPath));
		bool hasRealTerminalDir = !string.IsNullOrEmpty(terminalDir) && Directory.Exists(terminalDir);

		_ = menu.Items.Add(new Separator());
		if (hasRealTerminalDir && terminalDir is not null) {
			_ = menu.Items.Add(BuildTerminalSubmenu(vm, terminalDir));
			if (isSingle && isPrimaryDirLike && !isInArchive
				&& GitStatusService.Instance.TryDiscoverRepositoryFast(primary.FullPath, out _, out _, out _)) {
				_ = menu.Items.Add(CreateActionItem(
					"打开 Git 工作台",
					GetShortcutGesture(ShortcutActionIds.ToolsOpenGitWorkbench),
					IconNameEnum.Branch_Regular,
					() => vm.OpenGitWorkbench(primary.FullPath)
				));
			} else if (isSingle && !isPrimaryDirLike && !isInArchive && primary.Kind == FileEntryKind.File && vm.HasGitRepository) {
				_ = menu.Items.Add(CreateActionItem(
					"查看 Git 文件历史",
					null,
					IconNameEnum.History_Regular,
					() => vm.OpenGitWorkbench(primary.FullPath, filterSingleFile: true)
				));
			}
			if (isSingle && isPrimaryDirLike) {
				_ = menu.Items.Add(BuildQuickAccessPinItem(
					vm,
					primary.FullPath,
					isVirtualQuickAccess ? primary.Name : null
				));
			}
		}
		_ = menu.Items.Add(BuildCopyPathSubmenu(vm, selected));

		MenuItem analysisSub = BuildSelectionAnalysisSubmenu(vm, selected, primary, isSingle, isPrimaryDirLike, canMutateSelected, hasRealTerminalDir ? terminalDir : null);
		if (analysisSub.Items.Count > 0) {
			_ = menu.Items.Add(analysisSub);
		}
		AppendPluginCommandsForPlacement(
			menu.Items,
			SimpleFileExplorer.PluginSdk.PluginCommandPlacement.ContextMenuItems,
			vm.BuildPluginCommandContext(selected)
		);

		// ④ 移至回收站（独立隔离垫底，不放永久删除防误触）
		if (canMutateSelected) {
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"移至回收站",
				"Delete",
				IconNameEnum.Delete_Regular,
				() => _ = vm.DeleteSelectionAsync(permanent: false)
			));
		}

		if (isSingle && primary.Kind == FileEntryKind.Drive && primary.DriveKind == DriveKind.Network) {
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"断开此网络驱动器",
				null,
				IconNameEnum.PlugDisconnected_Regular,
				() => _ = vm.DisconnectSpecificNetworkDriveAsync(primary.FullPath),
				isDestructiveAction: true
			));
		}

		// ⑤ 系统定位、属性(R) 与 Win32 系统菜单
		List<string> allSelectedPaths = new(selected.Count);
		foreach (FileEntry item in selected) {
			if (!string.IsNullOrWhiteSpace(item.FullPath)) {
				allSelectedPaths.Add(item.FullPath);
			}
		}

		if (!isInArchive && allSelectedPaths.Count > 0) {
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"在目录树中定位",
				GetShortcutGesture(ShortcutActionIds.NavLocateInTree),
				IconNameEnum.MyLocation_Regular,
				() => _ = vm.LocateSelectedOrCurrentInTreeAsync()
			));
			_ = menu.Items.Add(CreateActionItem(
				"在资源管理器中打开",
				null,
				IconNameEnum.FileExplorer,
				() => {
					if (allSelectedPaths.Count > 1) {
						vm.RevealPathsInSystemExplorer(allSelectedPaths);
					} else {
						vm.RevealPathInSystemExplorer(primary.FullPath, selectTarget: primary.Kind != FileEntryKind.Drive);
					}
				}
			));
			_ = menu.Items.Add(CreateActionItem(
				"属性(_R)",
				"Alt+Enter",
				IconNameEnum.Info_Regular,
				() => vm.ShowPropertiesForPaths(allSelectedPaths),
				recognizeAccessKey: true
			));
			_ = menu.Items.Add(CreateActionItem(
				"系统菜单...",
				"Shift+右键",
				IconNameEnum.MoreHorizontal_Regular,
				() => {
					_ = uiDispatcher.BeginInvoke(DispatcherPriority.Input, () => {
						_ = vm.ShowNativeShellMenu(
							allSelectedPaths,
							screenPixelPoint,
							isFolderBackground: false,
							includeExtendedVerbs: true
						);
					});
				}
			));
		}

		return menu;
	}

	// ==================== 3. 文件列表空白处右键菜单 ====================

	public static ContextMenu BuildDetailsBlankAreaMenu(
		UIElement placementTarget,
		Dispatcher uiDispatcher,
		MainWindowViewModel vm,
		Point screenPixelPoint
	) {
		ContextMenu menu = CreateBasePopupMenu(placementTarget);
		string? localDir = vm.CurrentLocalDirectoryPath;
		bool isLocalDir = vm.CanModifyCurrentDirectory && !string.IsNullOrEmpty(localDir);

		// 回收站专属顶部动作
		if (vm.CurrentLocation.Kind == LocationKind.RecycleBin) {
			bool hasAnyInTab = vm.CurrentEntries.Length > 0;
			MenuItem restoreAllItem = CreateActionItem(
				"还原全部项目",
				null,
				IconNameEnum.DeleteArrowBack_Regular,
				() => _ = vm.RestoreAllRecycleBinItemsAsync(),
				isPrimaryAction: true
			);
			restoreAllItem.IsEnabled = hasAnyInTab;
			_ = menu.Items.Add(restoreAllItem);

			MenuItem emptyItem = CreateActionItem(
				"清空回收站...",
				null,
				IconNameEnum.Delete_Regular,
				() => _ = vm.EmptyRecycleBinWithConfirmAsync(),
				isDestructiveAction: true
			);
			emptyItem.IsEnabled = hasAnyInTab || RecycleBinService.Instance.QuerySummary().HasItems;
			_ = menu.Items.Add(emptyItem);
			_ = menu.Items.Add(new Separator());
		}

		// ① 刷新与剪贴板/新建
		_ = menu.Items.Add(CreateActionItem("刷新", "F5", IconNameEnum.ArrowClockwise_Regular, () => vm.RefreshCommand.Execute(null)));
		if (vm.CurrentLocation.IsArchiveLocation || (vm.CurrentLocation.Kind == LocationKind.LocalPath && !string.IsNullOrWhiteSpace(vm.CurrentLocation.Path))) {
			_ = menu.Items.Add(CreateActionItem(
				"在此新建搜索标签页",
				GetShortcutGesture(ShortcutActionIds.SearchNewTab),
				IconNameEnum.Search_Regular,
				() => _ = vm.OpenNewDedicatedSearchTabAsync(vm.CurrentLocation)
			));
		}

		if (isLocalDir && localDir is not null) {
			ClipboardInspectionResult clip = ExplorerClipboardService.Instance.InspectClipboard();
			bool canPasteFiles = clip.Kind == ClipboardPayloadKind.FileDrop && clip.FilePaths.Count > 0;
			bool canPasteArchive = clip.Kind == ClipboardPayloadKind.ArchiveEntries && clip.ArchivePayload is not null;
			bool canPasteDirect = clip.Kind is ClipboardPayloadKind.ImageBitmap or ClipboardPayloadKind.PlainTextContent;

			string pasteTitle = clip.Kind switch {
				ClipboardPayloadKind.ArchiveEntries => "粘贴并解压",
				ClipboardPayloadKind.FileDrop when clip.IsMoveEffect => "粘贴并移动",
				ClipboardPayloadKind.ImageBitmap => "粘贴图像为 PNG",
				ClipboardPayloadKind.PlainTextContent => "粘贴文本为 TXT",
				_ => "粘贴",
			};
			IconNameEnum pasteIcon = clip.Kind switch {
				ClipboardPayloadKind.ArchiveEntries => IconNameEnum.FolderZip_Regular,
				ClipboardPayloadKind.ImageBitmap => IconNameEnum.Image_Regular,
				ClipboardPayloadKind.PlainTextContent => IconNameEnum.DocumentText_Regular,
				_ => IconNameEnum.ClipboardPaste_Regular,
			};

			MenuItem pasteItem = CreateActionItem(
				pasteTitle,
				"Ctrl+V",
				pasteIcon,
				() => _ = vm.PasteOrSmartJumpFromClipboardAsync()
			);
			pasteItem.IsEnabled = canPasteFiles || canPasteArchive || canPasteDirect;
			_ = menu.Items.Add(pasteItem);

			if (vm.CanUndoFileOperation) {
				string undoTitle = FileOperationService.Instance.NextUndoDescription is string uDesc && uDesc.Length > 0
					? $"撤销 {uDesc}"
					: "撤销";
				_ = menu.Items.Add(CreateActionItem(undoTitle, "Ctrl+Z", IconNameEnum.ArrowUndo_Regular, () => _ = vm.UndoLastFileOperationAsync()));
			}
			if (vm.CanRedoFileOperation) {
				string redoTitle = FileOperationService.Instance.NextRedoDescription is string rDesc && rDesc.Length > 0
					? $"重做 {rDesc}"
					: "重做";
				_ = menu.Items.Add(CreateActionItem(redoTitle, "Ctrl+Y", IconNameEnum.ArrowRedo_Regular, () => _ = vm.RedoLastFileOperationAsync()));
			}

			_ = menu.Items.Add(BuildNewItemSubmenu(vm));
		}

		// 压缩包内部背景动作
		if (vm.CurrentLocation.IsArchiveLocation) {
			string archFile = vm.CurrentLocation.Path;
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"解压到同级...",
				null,
				IconNameEnum.FolderArrowRight_Regular,
				() => _ = vm.PromptAndExtractArchiveToSiblingAsync(archFile)
			));
			_ = menu.Items.Add(CreateActionItem(
				"解压到...",
				null,
				IconNameEnum.ArchiveArrowBack_Regular,
				() => _ = vm.ExtractAllArchiveEntriesToChosenFolderAsync()
			));
			_ = menu.Items.Add(CreateActionItem(
				"退出",
				null,
				IconNameEnum.ArrowExit_Regular,
				vm.ExitCurrentArchiveToHostDirectory
			));
		}

		// ② 视图、排序、分组与选择
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(BuildViewModeSubmenu(vm));
		if (vm.IsThumbnailsView) {
			_ = menu.Items.Add(BuildThumbnailStretchSubmenu(vm));
			_ = menu.Items.Add(CreateActionItem(
				"生成全部缩略图",
				null,
				IconNameEnum.Image_Regular,
				vm.GenerateAllThumbnailsInActiveTab
			));
		} else if (vm.IsWaterfallView) {
			_ = menu.Items.Add(BuildWaterfallOptionsSubmenu(vm));
			_ = menu.Items.Add(CreateActionItem(
				"生成全部缩略图",
				null,
				IconNameEnum.Image_Regular,
				vm.GenerateAllThumbnailsInActiveTab
			));
		}
		_ = menu.Items.Add(BuildSortBySubmenu(vm));
		_ = menu.Items.Add(BuildGroupBySubmenu(vm));
		_ = menu.Items.Add(BuildSelectionSubmenu(vm));
		_ = menu.Items.Add(BuildFolderViewRulesSubmenu(vm));
		_ = menu.Items.Add(CreateActionItem(
			"显示隐藏项目",
			null,
			vm.ShowHiddenItems ? IconNameEnum.Checkmark_Regular : IconNameEnum.Eye_Regular,
			() => vm.ToggleHiddenItemsCommand.Execute(null)
		));

		// ③ 终端、固定、复制路径与分析诊断（共享统一块）
		if (isLocalDir && localDir is not null) {
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(BuildTerminalSubmenu(vm, localDir));
			if (vm.HasGitRepository) {
				_ = menu.Items.Add(CreateActionItem(
					"打开 Git 工作台",
					GetShortcutGesture(ShortcutActionIds.ToolsOpenGitWorkbench),
					IconNameEnum.Branch_Regular,
					() => vm.OpenGitWorkbench(localDir)
				));
			}
			if (!vm.CurrentLocation.IsDriveRoot) {
				_ = menu.Items.Add(BuildQuickAccessPinItem(vm, localDir));
			}
			_ = menu.Items.Add(BuildSinglePathCopySubmenu(vm, localDir, isDirectoryLike: true));
			_ = menu.Items.Add(BuildDirectoryAnalysisSubmenu(vm, localDir, includeAllTabFolderSizes: true, includeLockCheck: false));
			AppendPluginCommandsForPlacement(
				menu.Items,
				SimpleFileExplorer.PluginSdk.PluginCommandPlacement.ContextMenuDirectoryBackground,
				vm.BuildPluginCommandContext([])
			);

			// ④ 系统定位、属性与 Win32 系统菜单
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"在目录树中定位",
				GetShortcutGesture(ShortcutActionIds.NavLocateInTree),
				IconNameEnum.MyLocation_Regular,
				() => _ = vm.LocateSelectedOrCurrentInTreeAsync()
			));
			_ = menu.Items.Add(CreateActionItem(
				"在资源管理器中打开",
				null,
				IconNameEnum.FileExplorer,
				() => vm.RevealPathInSystemExplorer(localDir, selectTarget: false)
			));
			_ = menu.Items.Add(CreateActionItem(
				"属性(_R)",
				"Alt+Enter",
				IconNameEnum.Info_Regular,
				() => vm.ShowPropertiesForPath(localDir),
				recognizeAccessKey: true
			));
			_ = menu.Items.Add(CreateActionItem(
				"系统菜单...",
				"Shift+右键",
				IconNameEnum.MoreHorizontal_Regular,
				() => {
					_ = uiDispatcher.BeginInvoke(DispatcherPriority.Input, () => {
						_ = vm.ShowNativeShellMenu(
							[localDir],
							screenPixelPoint,
							isFolderBackground: true,
							includeExtendedVerbs: true
						);
					});
				}
			));
		} else if (vm.CurrentLocation.Kind == LocationKind.ThisPc) {
			_ = menu.Items.Add(new Separator());
			AppendNetworkDriveManagementItems(menu.Items, vm);
		} else {
			_ = menu.Items.Add(new Separator());
			MenuItem nonLocalAnalysis = CreateSubmenuHeader("分析与诊断", IconNameEnum.DataPie_Regular);
			_ = nonLocalAnalysis.Items.Add(CreateActionItem(
				"计算文件夹大小",
				"Shift+F5",
				IconNameEnum.Calculator_Regular,
				() => _ = vm.CalculateAllFolderSizesInActiveTabAsync()
			));
			_ = menu.Items.Add(nonLocalAnalysis);
		}

		return menu;
	}

	// ==================== 4B. 面包屑分段右键菜单（目录 / 压缩包文件 / 包内子目录 / 系统根三段统一骨架） ====================

	public static ContextMenu BuildBreadcrumbSegmentMenu(
		UIElement placementTarget,
		MainWindowViewModel vm,
		ExplorerLocation location,
		Dispatcher? uiDispatcher = null,
		Point? screenPixelPoint = null
	) {
		ContextMenu menu = CreateBasePopupMenu(placementTarget);
		menu.Placement = PlacementMode.Bottom;

		bool isLocal = location.Kind == LocationKind.LocalPath && !string.IsNullOrWhiteSpace(location.Path);
		bool localExists = isLocal && Directory.Exists(location.Path);
		bool isArchive = location.IsArchiveLocation && !string.IsNullOrWhiteSpace(location.Path);

		if (isArchive) {
			string archiveFilePath = ExplorerLocation.NormalizeLocalPath(location.Path);
			bool archiveFileExists = archiveFilePath.Length > 0 && File.Exists(archiveFilePath);
			string? hostDir = archiveFilePath.Length > 0 ? Path.GetDirectoryName(archiveFilePath) : null;
			bool hostDirExists = !string.IsNullOrWhiteSpace(hostDir) && Directory.Exists(hostDir);
			string innerRel = ExplorerLocation.NormalizeArchiveInnerPath(location.Query);
			bool isArchiveRoot = innerRel.Length == 0;

			// ① 打开、导航与归档操作
			_ = menu.Items.Add(CreateActionItem(
				"打开",
				null,
				isArchiveRoot ? IconNameEnum.FolderZip_Regular : IconNameEnum.FolderOpen_Regular,
				() => _ = vm.NavigateActiveTabAsync(location, recordHistory: true, syncTree: true),
				isPrimaryAction: true
			));
			_ = menu.Items.Add(CreateActionItem(
				"在新标签页中打开",
				"中键",
				IconNameEnum.TabDesktopNewPage_Regular,
				() => _ = vm.OpenNewTab(location, activate: true)
			));
			_ = menu.Items.Add(CreateActionItem(
				"在此新建搜索标签页",
				null,
				IconNameEnum.Search_Regular,
				() => _ = vm.OpenNewDedicatedSearchTabAsync(location)
			));
			_ = menu.Items.Add(CreateActionItem(
				"在新窗口中打开",
				null,
				IconNameEnum.WindowNew_Regular,
				() => _ = Services.ExplorerWindowManager.Instance.CreateAndShowWindow(location.AddressText)
			));

			if (archiveFileExists) {
				MenuItem extractSub = CreateSubmenuHeader("解压", IconNameEnum.FolderArrowRight_Regular);
				if (isArchiveRoot) {
					_ = extractSub.Items.Add(CreateActionItem(
						"解压到同级...",
						null,
						IconNameEnum.FolderArrowRight_Regular,
						() => _ = vm.PromptAndExtractArchiveToSiblingAsync(archiveFilePath),
						isPrimaryAction: true
					));
					_ = extractSub.Items.Add(CreateActionItem(
						"解压到...",
						null,
						IconNameEnum.ArchiveArrowBack_Regular,
						() => _ = vm.ExtractArchiveToChosenFolderAsync(archiveFilePath)
					));
				} else {
					if (hostDirExists && hostDir is not null) {
						_ = extractSub.Items.Add(CreateActionItem(
							"解压此目录到同级",
							null,
							IconNameEnum.FolderArrowRight_Regular,
							() => _ = vm.ExtractArchiveInnerSubtreeAsync(archiveFilePath, innerRel, hostDir),
							isPrimaryAction: true
						));
					}
					_ = extractSub.Items.Add(CreateActionItem(
						"解压此目录到...",
						null,
						IconNameEnum.ArchiveArrowBack_Regular,
						() => _ = vm.ExtractArchiveInnerSubtreeAsync(archiveFilePath, innerRel, explicitDestinationDirectory: null)
					));
					_ = extractSub.Items.Add(new Separator());
					_ = extractSub.Items.Add(CreateActionItem(
						"解压整包到同级...",
						null,
						IconNameEnum.FolderZip_Regular,
						() => _ = vm.PromptAndExtractArchiveToSiblingAsync(archiveFilePath)
					));
					_ = extractSub.Items.Add(CreateActionItem(
						"解压整包到...",
						null,
						IconNameEnum.FolderOpen_Regular,
						() => _ = vm.ExtractArchiveToChosenFolderAsync(archiveFilePath)
					));
				}
				_ = menu.Items.Add(extractSub);

				if (isArchiveRoot) {
					_ = menu.Items.Add(CreateActionItem(
						"外部程序打开",
						null,
						IconNameEnum.Open_Regular,
						() => vm.OpenLocalFileExternally(archiveFilePath, Path.GetFileName(archiveFilePath))
					));
				}
			}

			// ② 终端与路径（与目录分段结构一致）
			_ = menu.Items.Add(new Separator());
			if (hostDirExists && hostDir is not null) {
				_ = menu.Items.Add(BuildTerminalSubmenu(vm, hostDir));
			}
			_ = menu.Items.Add(isArchiveRoot
				? BuildSinglePathCopySubmenu(vm, archiveFilePath, isDirectoryLike: false)
				: BuildArchiveInnerPathCopySubmenu(vm, location, archiveFilePath, innerRel, hostDir));

			// ③ 系统资源管理器与属性(R)
			if (archiveFileExists) {
				_ = menu.Items.Add(new Separator());
				_ = menu.Items.Add(CreateActionItem(
					"在目录树中定位",
					GetShortcutGesture(ShortcutActionIds.NavLocateInTree),
					IconNameEnum.MyLocation_Regular,
					() => _ = vm.LocateSpecificLocationInTreeAsync(location)
				));
				_ = menu.Items.Add(CreateActionItem(
					"在资源管理器中打开",
					null,
					IconNameEnum.FileExplorer,
					() => vm.RevealPathInSystemExplorer(archiveFilePath, selectTarget: true)
				));
				_ = menu.Items.Add(CreateActionItem(
					"属性(_R)",
					null,
					IconNameEnum.Info_Regular,
					() => vm.ShowPropertiesForPath(archiveFilePath),
					recognizeAccessKey: true
				));
				if (isArchiveRoot && uiDispatcher is not null && screenPixelPoint is { } archivePt) {
					_ = menu.Items.Add(CreateActionItem(
						"系统菜单...",
						"Shift+右键",
						IconNameEnum.MoreHorizontal_Regular,
						() => {
							_ = uiDispatcher.BeginInvoke(DispatcherPriority.Input, () => {
								_ = vm.ShowNativeShellMenu(
									[archiveFilePath],
									archivePt,
									isFolderBackground: false,
									includeExtendedVerbs: true
								);
							});
						}
					));
				}
			}

			return menu;
		}

		// ① 导航
		_ = menu.Items.Add(CreateActionItem(
			"打开",
			null,
			IconNameEnum.FolderOpen_Regular,
			() => _ = vm.NavigateActiveTabAsync(location, recordHistory: true, syncTree: true),
			isPrimaryAction: true
		));
		_ = menu.Items.Add(CreateActionItem(
			"在新标签页中打开",
			"中键",
			IconNameEnum.TabDesktopNewPage_Regular,
			() => _ = vm.OpenNewTab(location, activate: true)
		));
		if (localExists) {
			_ = menu.Items.Add(CreateActionItem(
				"在此新建搜索标签页",
				null,
				IconNameEnum.Search_Regular,
				() => _ = vm.OpenNewDedicatedSearchTabAsync(location)
			));
		}
		_ = menu.Items.Add(CreateActionItem(
			"在新窗口中打开",
			null,
			IconNameEnum.WindowNew_Regular,
			() => _ = Services.ExplorerWindowManager.Instance.CreateAndShowWindow(location.AddressText)
		));

		// ② 终端、固定与路径 + ③ 系统资源管理器与属性(R)
		if (localExists) {
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(BuildTerminalSubmenu(vm, location.Path));
			if (!location.IsDriveRoot) {
				_ = menu.Items.Add(BuildQuickAccessPinItem(vm, location.Path));
			}
			_ = menu.Items.Add(BuildSinglePathCopySubmenu(vm, location.Path, isDirectoryLike: true));

			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"在目录树中定位",
				GetShortcutGesture(ShortcutActionIds.NavLocateInTree),
				IconNameEnum.MyLocation_Regular,
				() => _ = vm.LocateSpecificLocationInTreeAsync(location)
			));
			_ = menu.Items.Add(CreateActionItem(
				"在资源管理器中打开",
				null,
				IconNameEnum.FileExplorer,
				() => vm.RevealPathInSystemExplorer(location.Path, selectTarget: false)
			));
			_ = menu.Items.Add(CreateActionItem(
				"属性(_R)",
				null,
				IconNameEnum.Info_Regular,
				() => vm.ShowPropertiesForPath(location.Path),
				recognizeAccessKey: true
			));
			if (uiDispatcher is not null && screenPixelPoint is { } localPt) {
				_ = menu.Items.Add(CreateActionItem(
					"系统菜单...",
					"Shift+右键",
					IconNameEnum.MoreHorizontal_Regular,
					() => {
						_ = uiDispatcher.BeginInvoke(DispatcherPriority.Input, () => {
							_ = vm.ShowNativeShellMenu(
								[location.Path],
								localPt,
								isFolderBackground: false,
								includeExtendedVerbs: true
							);
						});
					}
				));
			}
		} else {
			if (!string.IsNullOrWhiteSpace(location.AddressText)) {
				_ = menu.Items.Add(new Separator());
				_ = menu.Items.Add(BuildSinglePathCopySubmenu(vm, location.AddressText, isDirectoryLike: true));
			}
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"在资源管理器中打开",
				null,
				IconNameEnum.FileExplorer,
				() => vm.OpenLocationInSystemExplorer(location)
			));
			if (uiDispatcher is not null
				&& screenPixelPoint is { } virtualPt
				&& ShellIntegrationService.TryResolveNativeShellMenuTarget(location, isFolderBackground: false, out string virtualShellTarget)) {
				_ = menu.Items.Add(CreateActionItem(
					"系统菜单...",
					"Shift+右键",
					IconNameEnum.MoreHorizontal_Regular,
					() => {
						_ = uiDispatcher.BeginInvoke(DispatcherPriority.Input, () => {
							_ = vm.ShowNativeShellMenu(
								[virtualShellTarget],
								virtualPt,
								isFolderBackground: false,
								includeExtendedVerbs: true
							);
						});
					}
				));
			}
		}

		return menu;
	}

	public static ContextMenu BuildGroupHeaderMenu(
		UIElement placementTarget,
		MainWindowViewModel vm,
		GroupHeaderContextMenuRequest request,
		Dispatcher? uiDispatcher = null
	) {
		ContextMenu menu = new() {
			PlacementTarget = placementTarget,
		};

		FileEntryGroupSection section = request.Section;
		FileSelectionModel? selectionModel = request.SelectionModel;
		FileEntry[]? entries = request.Entries;
		string? dirPath = ExplorerGroupHeaderRenderer.ResolveGroupDirectoryPath(in section, entries);
		bool hasDirPath = !string.IsNullOrWhiteSpace(dirPath);
		bool canNavigate = ExplorerGroupHeaderRenderer.TryResolveNavigableGroupLocation(
			dirPath,
			out ExplorerLocation groupLocation,
			out bool isLocalExistingDirectory,
			out bool isArchiveLocation
		);

		// ① 打开与导航（仅当分组对应真实可访问目录或压缩包内目录时显示）
		if (canNavigate) {
			_ = menu.Items.Add(CreateActionItem(
				"打开所在文件夹",
				null,
				IconNameEnum.FolderOpen_Regular,
				() => _ = vm.NavigateActiveTabAsync(groupLocation, recordHistory: true, syncTree: true),
				isPrimaryAction: true
			));
			_ = menu.Items.Add(CreateActionItem(
				"在新标签页中打开",
				"中键",
				IconNameEnum.TabDesktopNewPage_Regular,
				() => _ = vm.OpenNewTab(groupLocation, activate: true)
			));
			if (isLocalExistingDirectory) {
				_ = menu.Items.Add(CreateActionItem(
					"在此新建搜索标签页",
					null,
					IconNameEnum.Search_Regular,
					() => _ = vm.OpenNewDedicatedSearchTabAsync(groupLocation)
				));
			}
			_ = menu.Items.Add(CreateActionItem(
				"在新窗口中打开",
				null,
				IconNameEnum.WindowNew_Regular,
				() => _ = Services.ExplorerWindowManager.Instance.CreateAndShowWindow(groupLocation.AddressText)
			));
			_ = menu.Items.Add(new Separator());
		}

		// ② 分组选择与折叠
		MenuItem selectAllInGroupItem = CreateActionItem(
			$"选中此组全部项目 ({section.Count:N0})",
			null,
			IconNameEnum.Checkmark_Regular,
			() => selectionModel?.SelectContiguousGroup(section.StartIndex, section.Count, appendOrToggle: false),
			isPrimaryAction: !canNavigate
		);
		selectAllInGroupItem.IsEnabled = selectionModel is not null && section.Count > 0;
		_ = menu.Items.Add(selectAllInGroupItem);
		_ = menu.Items.Add(CreateActionItem(
			section.IsCollapsed ? "展开此分组" : "折叠此分组",
			null,
			section.IsCollapsed ? IconNameEnum.ChevronDown_Regular : IconNameEnum.ChevronRight_Regular,
			() => vm.ToggleGroupCollapsed(section.Key)
		));
		_ = menu.Items.Add(CreateActionItem(
			"展开所有分组",
			null,
			null,
			() => vm.SetAllGroupsCollapsed(false)
		));
		_ = menu.Items.Add(CreateActionItem(
			"折叠所有分组",
			null,
			null,
			() => vm.SetAllGroupsCollapsed(true)
		));

		// ③ 路径复制、终端与固定
		_ = menu.Items.Add(new Separator());
		if (hasDirPath && dirPath is not null) {
			if (isLocalExistingDirectory) {
				_ = menu.Items.Add(BuildTerminalSubmenu(vm, dirPath));
				if (!groupLocation.IsDriveRoot) {
					_ = menu.Items.Add(BuildQuickAccessPinItem(vm, dirPath));
				}
			}

			MenuItem copySubmenu;
			if (isArchiveLocation && ExplorerLocation.TryParseArchiveVirtualPath(dirPath, out string archFile, out string archInner)) {
				string? hostDir = Path.GetDirectoryName(archFile);
				copySubmenu = BuildArchiveInnerPathCopySubmenu(vm, groupLocation, archFile, archInner, hostDir);
			} else {
				copySubmenu = BuildSinglePathCopySubmenu(vm, dirPath, isDirectoryLike: true);
			}

			if (entries is not null && section.Count > 0) {
				_ = copySubmenu.Items.Add(new Separator());
				_ = copySubmenu.Items.Add(CreateActionItem(
					$"复制组内全部路径 ({section.Count:N0})",
					null,
					IconNameEnum.CopySelect_Regular,
					() => vm.CopyGroupEntriesPathsToClipboard(entries, section.StartIndex, section.Count)
				));
			}
			_ = menu.Items.Add(copySubmenu);
		} else {
			_ = menu.Items.Add(CreateActionItem(
				"复制分组标题",
				null,
				IconNameEnum.Copy_Regular,
				() => vm.CopyRawTextToClipboardWithFeedback(section.Title, "已复制分组标题")
			));
			if (entries is not null && section.Count > 0) {
				_ = menu.Items.Add(CreateActionItem(
					$"复制组内全部路径 ({section.Count:N0})",
					null,
					IconNameEnum.CopySelect_Regular,
					() => vm.CopyGroupEntriesPathsToClipboard(entries, section.StartIndex, section.Count)
				));
			}
		}

		// ④ 目录树定位、系统资源管理器、属性与原生系统菜单（仅真实存在的本地目录）
		if (isLocalExistingDirectory && dirPath is not null) {
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"在目录树中定位",
				GetShortcutGesture(ShortcutActionIds.NavLocateInTree),
				IconNameEnum.MyLocation_Regular,
				() => _ = vm.LocateSpecificLocationInTreeAsync(groupLocation)
			));
			_ = menu.Items.Add(CreateActionItem(
				"在资源管理器中打开",
				null,
				IconNameEnum.FileExplorer,
				() => vm.RevealPathInSystemExplorer(dirPath, selectTarget: false)
			));
			_ = menu.Items.Add(CreateActionItem(
				"属性(_R)",
				null,
				IconNameEnum.Info_Regular,
				() => vm.ShowPropertiesForPath(dirPath),
				recognizeAccessKey: true
			));
			if (uiDispatcher is not null) {
				Point screenPt = request.ScreenPixelPoint;
				_ = menu.Items.Add(CreateActionItem(
					"系统菜单...",
					"Shift+右键",
					IconNameEnum.MoreHorizontal_Regular,
					() => {
						_ = uiDispatcher.BeginInvoke(DispatcherPriority.Input, () => {
							_ = vm.ShowNativeShellMenu(
								[dirPath],
								screenPt,
								isFolderBackground: false,
								includeExtendedVerbs: true
							);
						});
					}
				));
			}
		}

		return menu;
	}

	private static MenuItem BuildArchiveInnerPathCopySubmenu(
		MainWindowViewModel vm,
		ExplorerLocation location,
		string archiveFilePath,
		string innerRel,
		string? hostDir
	) {
		MenuItem root = CreateSubmenuHeader("复制路径", IconNameEnum.Copy_Regular);
		string displayFull = location.AddressText;
		string leafName = Path.GetFileName(innerRel.Replace('/', '\\'));

		_ = root.Items.Add(CreateActionItem(
			"复制完整路径",
			null,
			IconNameEnum.Copy_Regular,
			() => vm.CopyRawTextToClipboardWithFeedback(displayFull, "已复制完整路径"),
			isPrimaryAction: true
		));
		_ = root.Items.Add(CreateActionItem(
			"复制包内相对路径",
			null,
			null,
			() => vm.CopyRawTextToClipboardWithFeedback(innerRel, "已复制包内相对路径")
		));
		if (!string.IsNullOrEmpty(leafName)) {
			_ = root.Items.Add(CreateActionItem(
				"复制名称",
				null,
				null,
				() => vm.CopyRawTextToClipboardWithFeedback(leafName, "已复制名称")
			));
		}
		_ = root.Items.Add(new Separator());
		_ = root.Items.Add(CreateActionItem(
			"复制压缩包路径",
			null,
			null,
			() => vm.CopyRawTextToClipboardWithFeedback(archiveFilePath, "已复制压缩包路径")
		));
		if (!string.IsNullOrEmpty(hostDir)) {
			_ = root.Items.Add(CreateActionItem(
				"复制所在目录",
				null,
				null,
				() => vm.CopyRawTextToClipboardWithFeedback(hostDir, "已复制所在目录")
			));
		}
		return root;
	}

	private static MenuItem BuildSelectionSubmenu(MainWindowViewModel vm) {
		MenuItem sub = CreateSubmenuHeader("选择", IconNameEnum.SelectAllOn_Regular);
		bool hasItems = vm.CurrentEntries.Length > 0;

		MenuItem selectAllItem = CreateActionItem(
			"全选",
			GetShortcutGesture(ShortcutActionIds.FileSelectAll),
			IconNameEnum.SelectAllOn_Regular,
			vm.ActiveSelectionModel.SelectAll
		);
		selectAllItem.IsEnabled = hasItems;
		_ = sub.Items.Add(selectAllItem);

		MenuItem invertItem = CreateActionItem(
			"反选",
			GetShortcutGesture(ShortcutActionIds.FileInvertSelection),
			IconNameEnum.SelectAllOff_Regular,
			vm.InvertSelectionInActiveTab
		);
		invertItem.IsEnabled = hasItems;
		_ = sub.Items.Add(invertItem);

		_ = sub.Items.Add(new Separator());
		MenuItem sameExtItem = CreateActionItem(
			"选中相同扩展名",
			GetShortcutGesture(ShortcutActionIds.FileSelectSameExtension),
			IconNameEnum.DocumentMultiple_Regular,
			() => _ = vm.SelectSameExtensionInActiveTab()
		);
		sameExtItem.IsEnabled = hasItems && vm.ActiveSelectionModel.FocusedIndex >= 0;
		_ = sub.Items.Add(sameExtItem);

		MenuItem patternItem = CreateActionItem(
			"按规则选中...",
			GetShortcutGesture(ShortcutActionIds.FileSelectByPattern),
			IconNameEnum.Filter_Regular,
			vm.PromptSelectByPatternInActiveTab
		);
		patternItem.IsEnabled = hasItems;
		_ = sub.Items.Add(patternItem);

		return sub;
	}

	// ==================== 4. 左侧目录树节点右键菜单（五段瘦身 + 补齐剪贴板编辑与定位） ====================

	public static ContextMenu BuildTreeNodeMenu(
		UIElement placementTarget,
		Dispatcher uiDispatcher,
		MainWindowViewModel vm,
		FolderTreeNode node,
		Point screenPixelPoint
	) {
		ContextMenu menu = CreateBasePopupMenu(placementTarget);

		if (node.Kind == FolderTreeNodeKind.QuickAccessRoot) {
			_ = menu.Items.Add(CreateActionItem(
				"打开快速访问",
				null,
				IconNameEnum.Star_Regular,
				() => {
					vm.TreeController.SelectNode(node, scrollIntoView: false);
					_ = vm.NavigateActiveTabAsync(ExplorerLocation.QuickAccess, recordHistory: true, syncTree: false);
				},
				isPrimaryAction: true
			));
			_ = menu.Items.Add(CreateActionItem(
				"在新标签页中打开",
				"中键",
				IconNameEnum.TabDesktopNewPage_Regular,
				() => _ = vm.OpenNewTabFromTreeNode(ExplorerLocation.QuickAccess, fromQuickAccessBranch: true)
			));
			_ = menu.Items.Add(CreateActionItem(
				"在新窗口中打开",
				null,
				IconNameEnum.WindowNew_Regular,
				() => _ = Services.ExplorerWindowManager.Instance.CreateAndShowWindow(ExplorerLocation.QuickAccess.AddressText)
			));
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				node.IsExpanded ? "折叠快速访问" : "展开快速访问",
				null,
				node.IsExpanded ? IconNameEnum.ChevronUp_Regular : IconNameEnum.ChevronDown_Regular,
				() => _ = vm.TreeController.ToggleExpandAsync(node)
			));
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"目录树设置...",
				null,
				IconNameEnum.Settings_Regular,
				() => vm.ShowSettingsAtCategory(Dialogs.SettingsCategoryKeys.TreeAndList)
			));
			return menu;
		}

		if (node.Kind == FolderTreeNodeKind.RecycleBinRoot) {
			_ = menu.Items.Add(CreateActionItem(
				"打开回收站",
				null,
				IconNameEnum.BinRecycle_Regular,
				() => {
					vm.TreeController.SelectNode(node, scrollIntoView: false);
					_ = vm.NavigateActiveTabAsync(ExplorerLocation.RecycleBin, recordHistory: true, syncTree: false);
				},
				isPrimaryAction: true
			));
			_ = menu.Items.Add(CreateActionItem(
				"在新标签页中打开",
				"中键",
				IconNameEnum.TabDesktopNewPage_Regular,
				() => _ = vm.OpenNewTab(ExplorerLocation.RecycleBin, activate: true)
			));
			_ = menu.Items.Add(CreateActionItem(
				"在新窗口中打开",
				null,
				IconNameEnum.WindowNew_Regular,
				() => _ = Services.ExplorerWindowManager.Instance.CreateAndShowWindow(ExplorerLocation.RecycleBin.AddressText)
			));
			_ = menu.Items.Add(new Separator());
			MenuItem emptyBinItem = CreateActionItem(
				"清空回收站...",
				null,
				IconNameEnum.Delete_Regular,
				() => _ = vm.EmptyRecycleBinWithConfirmAsync(),
				isDestructiveAction: true
			);
			emptyBinItem.IsEnabled = RecycleBinService.Instance.QuerySummary().HasItems;
			_ = menu.Items.Add(emptyBinItem);
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"目录树设置...",
				null,
				IconNameEnum.Settings_Regular,
				() => vm.ShowSettingsAtCategory(Dialogs.SettingsCategoryKeys.TreeAndList)
			));
			return menu;
		}

		// ① 导航与展开
		bool isQuickAccessSubtreeNode = FolderTreeController.IsInQuickAccessSubtree(node);
		_ = menu.Items.Add(CreateActionItem(
			"打开",
			null,
			IconNameEnum.FolderOpen_Regular,
			() => {
				vm.TreeController.SelectNode(node, scrollIntoView: false);
				_ = vm.NavigateActiveTabAsync(node.Location, recordHistory: true, syncTree: false);
			},
			isPrimaryAction: true
		));
		_ = menu.Items.Add(CreateActionItem(
			"在新标签页中打开",
			"中键",
			IconNameEnum.TabDesktopNewPage_Regular,
			() => _ = vm.OpenNewTabFromTreeNode(node.Location, isQuickAccessSubtreeNode)
		));
		if (node.Location.Kind == LocationKind.LocalPath && !string.IsNullOrEmpty(node.Location.Path)) {
			_ = menu.Items.Add(CreateActionItem(
				"在此新建搜索标签页",
				null,
				IconNameEnum.Search_Regular,
				() => _ = vm.OpenNewDedicatedSearchTabAsync(node.Location)
			));
		}
		_ = menu.Items.Add(CreateActionItem(
			"在新窗口中打开",
			null,
			IconNameEnum.WindowNew_Regular,
			() => _ = Services.ExplorerWindowManager.Instance.CreateAndShowWindow(node.Location.AddressText)
		));
		if (isQuickAccessSubtreeNode && node.Location.Kind == LocationKind.LocalPath && !string.IsNullOrEmpty(node.Location.Path)) {
			_ = menu.Items.Add(CreateActionItem(
				"在目录树中定位",
				GetShortcutGesture(ShortcutActionIds.NavLocateInTree),
				IconNameEnum.MyLocation_Regular,
				() => _ = vm.LocateSpecificLocationInTreeAsync(node.Location)
			));
		}
		if (node.CanExpand) {
			_ = menu.Items.Add(CreateActionItem(
				node.IsExpanded ? "折叠" : "展开",
				null,
				node.IsExpanded ? IconNameEnum.ChevronUp_Regular : IconNameEnum.ChevronDown_Regular,
				() => _ = vm.TreeController.ToggleExpandAsync(node)
			));
		}

		if (node.Location.Kind == LocationKind.LocalPath && !string.IsNullOrEmpty(node.Location.Path)) {
			string nodePath = node.Location.Path;
			bool isMutableDirectory = node.Kind == FolderTreeNodeKind.Directory;

			// ② 文件编辑（与列表项肌肉记忆对齐）
			_ = menu.Items.Add(new Separator());
			if (isMutableDirectory) {
				_ = menu.Items.Add(CreateActionItem(
					"剪切",
					null,
					IconNameEnum.Cut_Regular,
					() => vm.CutSpecificPathToClipboard(nodePath)
				));
				_ = menu.Items.Add(CreateActionItem(
					"复制",
					null,
					IconNameEnum.Copy_Regular,
					() => vm.CopySpecificPathToClipboard(nodePath)
				));
			}

			ClipboardInspectionResult clip = ExplorerClipboardService.Instance.InspectClipboard();
			bool canPasteIntoNode = (clip.Kind == ClipboardPayloadKind.FileDrop && clip.FilePaths.Count > 0)
				|| (clip.Kind == ClipboardPayloadKind.ArchiveEntries && clip.ArchivePayload is not null);
			MenuItem pasteIntoItem = CreateActionItem(
				"粘贴到此文件夹",
				null,
				IconNameEnum.ClipboardPaste_Regular,
				() => _ = vm.PasteFilesIntoTargetDirectoryAsync(nodePath)
			);
			pasteIntoItem.IsEnabled = canPasteIntoNode;
			_ = menu.Items.Add(pasteIntoItem);

			_ = menu.Items.Add(CreateActionItem(
				"新建子文件夹",
				null,
				IconNameEnum.FolderAdd_Regular,
				() => _ = vm.CreateSubfolderUnderTreeNodeAsync(node)
			));

			if (isMutableDirectory) {
				_ = menu.Items.Add(CreateActionItem(
					"重命名...",
					null,
					IconNameEnum.Rename_Regular,
					() => _ = vm.PromptRenameSpecificDirectoryAsync(node)
				));
			}

			if (node.Kind == FolderTreeNodeKind.QuickAccessPin) {
				_ = menu.Items.Add(BuildQuickAccessPinManageSubmenu(vm, nodePath, node.Title));
			}

			// ③ 终端、固定、复制路径与分析诊断（共享统一块）
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(BuildTerminalSubmenu(vm, nodePath));
			_ = menu.Items.Add(BuildQuickAccessPinItem(
				vm,
				nodePath,
				node.Kind == FolderTreeNodeKind.QuickAccessPin ? node.Title : null
			));
			_ = menu.Items.Add(BuildSinglePathCopySubmenu(vm, nodePath, isDirectoryLike: true));
			_ = menu.Items.Add(BuildDirectoryAnalysisSubmenu(vm, nodePath, includeAllTabFolderSizes: false, includeLockCheck: isMutableDirectory));

			// ④ 移至回收站（垫底隔离，不放永久删除）
			if (isMutableDirectory) {
				_ = menu.Items.Add(new Separator());
				_ = menu.Items.Add(CreateActionItem(
					"移至回收站",
					null,
					IconNameEnum.Delete_Regular,
					() => _ = vm.DeleteSpecificPathAsync(nodePath, permanent: false)
				));
			}

			if (node.Kind == FolderTreeNodeKind.Drive
				&& !string.IsNullOrWhiteSpace(LocalFileSystemProvider.TryGetNetworkDriveRemotePath(nodePath))) {
				_ = menu.Items.Add(new Separator());
				_ = menu.Items.Add(CreateActionItem(
					"断开此网络驱动器",
					null,
					IconNameEnum.PlugDisconnected_Regular,
					() => _ = vm.DisconnectSpecificNetworkDriveAsync(nodePath),
					isDestructiveAction: true
				));
			}

			// ⑤ 系统定位、属性(R) 与 Win32 系统菜单
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"在资源管理器中打开",
				null,
				IconNameEnum.FileExplorer,
				() => vm.RevealPathInSystemExplorer(nodePath, selectTarget: false)
			));
			_ = menu.Items.Add(CreateActionItem(
				"属性(_R)",
				null,
				IconNameEnum.Info_Regular,
				() => vm.ShowPropertiesForPath(nodePath),
				recognizeAccessKey: true
			));
			_ = menu.Items.Add(CreateActionItem(
				"系统菜单...",
				"Shift+右键",
				IconNameEnum.MoreHorizontal_Regular,
				() => {
					_ = uiDispatcher.BeginInvoke(DispatcherPriority.Input, () => {
						_ = vm.ShowNativeShellMenu(
							[nodePath],
							screenPixelPoint,
							isFolderBackground: false,
							includeExtendedVerbs: true
						);
					});
				}
			));
		}

		if (node.Kind == FolderTreeNodeKind.ThisPcRoot) {
			_ = menu.Items.Add(new Separator());
			AppendNetworkDriveManagementItems(menu.Items, vm);
		}

		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(BuildTreeRecentLocationsSubmenu(vm));

		return menu;
	}

	public static MenuItem BuildTransferTargetSubmenu(
		MainWindowViewModel vm,
		bool isMove,
		string? excludeDirectory
	) {
		MenuItem root = CreateSubmenuHeader(
			isMove ? "移动到" : "复制到",
			isMove ? IconNameEnum.FolderArrowRight_Regular : IconNameEnum.FolderAdd_Regular
		);

		string normalizedExclude = string.IsNullOrWhiteSpace(excludeDirectory)
			? string.Empty
			: ExplorerLocation.NormalizeLocalPath(excludeDirectory);
		HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
		if (normalizedExclude.Length > 0) {
			_ = seen.Add(normalizedExclude);
		}

		bool hasAnySection = false;

		// 1. 最近目标目录
		IReadOnlyList<string> recentTargets = FileTransferTargetsService.Instance.GetRecentTargets(normalizedExclude, maxCount: 6);
		if (recentTargets.Count > 0) {
			foreach (string targetDir in recentTargets) {
				if (!seen.Add(targetDir)) {
					continue;
				}
				string captured = targetDir;
				MenuItem item = CreateActionItem(
					RecentVisitedLocationsService.ResolveDisplayName(captured),
					null,
					IconNameEnum.History_Regular,
					() => _ = vm.TransferSelectedEntriesToDirectoryAsync(captured, isMove)
				);
				item.ToolTip = captured;
				_ = root.Items.Add(item);
				hasAnySection = true;
			}
		}

		// 2. 其他已打开标签页的本地目录
		List<string> otherTabDirs = [];
		foreach (ExplorerTabViewModel tab in vm.Tabs) {
			if (tab == vm.ActiveTab
				|| tab.CurrentLocation.Kind != LocationKind.LocalPath
				|| tab.CurrentLocation.IsArchiveLocation
				|| string.IsNullOrWhiteSpace(tab.CurrentLocation.Path)) {
				continue;
			}
			string norm = ExplorerLocation.NormalizeLocalPath(tab.CurrentLocation.Path);
			if (seen.Add(norm) && Directory.Exists(norm)) {
				otherTabDirs.Add(norm);
			}
		}
		if (otherTabDirs.Count > 0) {
			if (hasAnySection) {
				_ = root.Items.Add(new Separator());
			}
			foreach (string tabDir in otherTabDirs) {
				string captured = tabDir;
				MenuItem item = CreateActionItem(
					RecentVisitedLocationsService.ResolveDisplayName(captured),
					"标签页",
					IconNameEnum.TabDesktop_Regular,
					() => _ = vm.TransferSelectedEntriesToDirectoryAsync(captured, isMove)
				);
				item.ToolTip = captured;
				_ = root.Items.Add(item);
				hasAnySection = true;
			}
		}

		// 3. 快速访问中的本地目录
		List<string> quickDirs = [];
		foreach (QuickAccessItemModel qa in QuickAccessService.Instance.Model.Items) {
			if (qa is null || string.IsNullOrWhiteSpace(qa.Path)) {
				continue;
			}
			string norm = ExplorerLocation.NormalizeLocalPath(qa.Path);
			if (seen.Add(norm) && Directory.Exists(norm)) {
				quickDirs.Add(norm);
				if (quickDirs.Count >= 8) {
					break;
				}
			}
		}
		if (quickDirs.Count > 0) {
			if (hasAnySection) {
				_ = root.Items.Add(new Separator());
			}
			foreach (string qaDir in quickDirs) {
				string captured = qaDir;
				MenuItem item = CreateActionItem(
					RecentVisitedLocationsService.ResolveDisplayName(captured),
					null,
					IconNameEnum.Folder_Regular,
					() => _ = vm.TransferSelectedEntriesToDirectoryAsync(captured, isMove)
				);
				item.ToolTip = captured;
				_ = root.Items.Add(item);
				hasAnySection = true;
			}
		}

		if (hasAnySection) {
			_ = root.Items.Add(new Separator());
		}

		_ = root.Items.Add(CreateActionItem(
			"选择其他文件夹...",
			null,
			IconNameEnum.FolderOpen_Regular,
			() => _ = vm.PromptAndTransferSelectedToFolderAsync(isMove)
		));

		return root;
	}

	public static ContextMenu BuildTopToolbarSystemToolsMenu(UIElement placementTarget, MainWindowViewModel vm) {
		ContextMenu menu = new() {
			PlacementTarget = placementTarget,
			Placement = PlacementMode.Bottom,
		};
		PopulateSystemToolsItems(menu.Items, vm);
		return menu;
	}

	public static ContextMenu BuildTopToolbarSystemFoldersMenu(UIElement placementTarget, MainWindowViewModel vm) {
		ContextMenu menu = new() {
			PlacementTarget = placementTarget,
			Placement = PlacementMode.Bottom,
		};
		PopulateSpecialSystemFoldersItems(menu.Items, vm, openInNewTab: false);
		return menu;
	}

	public static MenuItem BuildSystemToolsSubmenu(MainWindowViewModel vm) {
		MenuItem root = CreateSubmenuHeader("系统工具", IconNameEnum.Wrench_Regular);
		PopulateSystemToolsItems(root.Items, vm);
		return root;
	}

	private static void PopulateSystemToolsItems(ItemCollection items, MainWindowViewModel vm) {
		AppendNetworkDriveManagementItems(items, vm);
		_ = items.Add(CreateActionItem(
			"打开系统网络邻居",
			null,
			IconNameEnum.Globe_Regular,
			vm.OpenNetworkNeighborhood
		));

		_ = items.Add(new Separator());
		_ = items.Add(CreateActionItem(
			"打开回收站",
			null,
			IconNameEnum.BinRecycle_Regular,
			() => _ = vm.NavigateActiveTabAsync(ExplorerLocation.RecycleBin, recordHistory: true, syncTree: true)
		));
		MenuItem emptyBinItem = CreateActionItem(
			"清空回收站...",
			null,
			IconNameEnum.Delete_Regular,
			() => _ = vm.EmptyRecycleBinWithConfirmAsync(),
			isDestructiveAction: true
		);
		emptyBinItem.IsEnabled = RecycleBinService.Instance.QuerySummary().HasItems;
		_ = items.Add(emptyBinItem);

		_ = items.Add(new Separator());
		_ = items.Add(CreateActionItem(
			"Windows 设置",
			null,
			IconNameEnum.Settings_Regular,
			vm.OpenWindowsSettings
		));
		_ = items.Add(CreateActionItem(
			"控制面板",
			null,
			IconNameEnum.Options_Regular,
			vm.OpenControlPanel
		));
		_ = items.Add(CreateActionItem(
			"Windows 工具",
			null,
			IconNameEnum.Wrench_Regular,
			vm.OpenWindowsToolsNative
		));
		_ = items.Add(CreateActionItem(
			"所有控制面板任务",
			null,
			IconNameEnum.Grid_Regular,
			vm.OpenAllControlPanelTasks
		));
		_ = items.Add(CreateActionItem(
			"磁盘管理",
			null,
			IconNameEnum.HardDrive_Regular,
			vm.OpenDiskManagement
		));
	}

	public static MenuItem BuildSpecialSystemFoldersSubmenu(MainWindowViewModel vm, bool openInNewTab = false) {
		MenuItem root = CreateSubmenuHeader("系统文件夹", IconNameEnum.Folder_Regular);
		PopulateSpecialSystemFoldersItems(root.Items, vm, openInNewTab);
		return root;
	}

	private static void PopulateSpecialSystemFoldersItems(ItemCollection items, MainWindowViewModel vm, bool openInNewTab) {
		IReadOnlyList<SpecialSystemFolderEntry> folders = SystemToolsService.Instance.GetSpecialSystemFolders();

		SpecialSystemFolderGroup? lastGroup = null;
		for (int i = 0; i < folders.Count; i++) {
			SpecialSystemFolderEntry entry = folders[i];
			if (lastGroup is not null && lastGroup.Value != entry.Group) {
				_ = items.Add(new Separator());
			}
			lastGroup = entry.Group;

			IconNameEnum icon = entry.Id switch {
				"windows_tools" => IconNameEnum.Wrench_Regular,
				"temp" => IconNameEnum.Clock_Regular,
				"hosts_etc" => IconNameEnum.Globe_Regular,
				"fonts" => IconNameEnum.TextFont_Regular,
				"startup" or "common_startup" => IconNameEnum.Play_Regular,
				_ => IconNameEnum.Folder_Regular,
			};

			ExplorerLocation loc = ExplorerLocation.FromLocalPath(entry.FullPath);
			MenuItem item = CreateActionItem(
				entry.DisplayName,
				null,
				icon,
				() => {
					if (openInNewTab) {
						_ = vm.OpenNewTab(loc, activate: true);
					} else {
						_ = vm.NavigateActiveTabAsync(loc, recordHistory: true, syncTree: true);
					}
				}
			);
			item.ToolTip = entry.FullPath;
			_ = items.Add(item);
		}

		if (folders.Count > 0) {
			_ = items.Add(new Separator());
		}

		_ = items.Add(CreateActionItem(
			"Windows 工具（系统窗口）",
			null,
			IconNameEnum.Wrench_Regular,
			vm.OpenWindowsToolsNative
		));
		_ = items.Add(CreateActionItem(
			"控制面板",
			null,
			IconNameEnum.Options_Regular,
			vm.OpenControlPanel
		));
	}

	private static void AppendNetworkDriveManagementItems(ItemCollection items, MainWindowViewModel vm) {
		_ = items.Add(CreateActionItem(
			"映射网络驱动器...",
			null,
			IconNameEnum.Link_Regular,
			() => _ = vm.ShowMapNetworkDriveDialogAsync()
		));
		_ = items.Add(CreateActionItem(
			"断开网络驱动器...",
			null,
			IconNameEnum.PlugDisconnected_Regular,
			() => _ = vm.ShowDisconnectNetworkDriveDialogAsync()
		));
		_ = items.Add(CreateActionItem(
			"重新连接全部网络驱动器",
			null,
			IconNameEnum.ArrowSync_Regular,
			() => _ = vm.ReconnectAllNetworkDrivesAsync()
		));
	}

	private static MenuItem BuildTreeRecentLocationsSubmenu(MainWindowViewModel vm) {
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		MenuItem root = CreateSubmenuHeader("最近访问位置", IconNameEnum.History_Regular);

		MenuItem toggleItem = CreateActionItem(
			"指示最近访问位置",
			null,
			settings.ShowTreeRecentLocations ? IconNameEnum.Checkmark_Regular : IconNameEnum.Empty,
			() => {
				settings.ShowTreeRecentLocations = !settings.ShowTreeRecentLocations;
				AppSettingsService.Instance.SaveAndNotify();
			}
		);
		_ = root.Items.Add(toggleItem);

		MenuItem dotsStyleItem = CreateActionItem(
			"样式：左侧热度圆点",
			null,
			settings.TreeRecentIndicatorStyle == TreeRecentIndicatorStyle.EdgeDots ? IconNameEnum.Checkmark_Regular : IconNameEnum.Empty,
			() => {
				settings.ShowTreeRecentLocations = true;
				settings.TreeRecentIndicatorStyle = TreeRecentIndicatorStyle.EdgeDots;
				AppSettingsService.Instance.SaveAndNotify();
			}
		);
		_ = root.Items.Add(dotsStyleItem);

		MenuItem leaderStyleItem = CreateActionItem(
			"样式：经典圆点引线",
			null,
			settings.TreeRecentIndicatorStyle == TreeRecentIndicatorStyle.DotsWithLeaderLine ? IconNameEnum.Checkmark_Regular : IconNameEnum.Empty,
			() => {
				settings.ShowTreeRecentLocations = true;
				settings.TreeRecentIndicatorStyle = TreeRecentIndicatorStyle.DotsWithLeaderLine;
				AppSettingsService.Instance.SaveAndNotify();
			}
		);
		_ = root.Items.Add(leaderStyleItem);

		_ = root.Items.Add(new Separator());
		string openKeys = KeyboardShortcutService.Instance.GetPrimaryDisplayText(ShortcutActionIds.NavRecentLocations);
		_ = root.Items.Add(CreateActionItem(
			"打开最近访问目录...",
			string.IsNullOrEmpty(openKeys) ? null : openKeys,
			IconNameEnum.History_Regular,
			vm.RequestOpenRecentLocationsPopup
		));

		int recentCount = RecentVisitedLocationsService.Instance.Count;
		MenuItem clearItem = CreateActionItem(
			"清除最近访问标记...",
			recentCount > 0 ? $"{recentCount} 条" : null,
			IconNameEnum.Delete_Regular,
			() => _ = vm.PromptAndClearRecentVisitedLocationsWithUndoAsync(),
			isDestructiveAction: true
		);
		clearItem.IsEnabled = recentCount > 0;
		_ = root.Items.Add(clearItem);

		return root;
	}

	// ==================== 跨场景共享菜单块（全软件唯一权威定义） ====================

	public static void PopulateNewItemMenuItems(ItemCollection items, MainWindowViewModel vm) {
		_ = items.Add(CreateActionItem("文件夹", "Ctrl+Shift+N", IconNameEnum.FolderAdd_Regular, () => _ = vm.CreateNewFolderInCurrentTabAsync()));

		IReadOnlyList<NewItemTemplateEntry> customTemplates = NewItemTemplateService.Instance.GetCustomTemplates();
		HashSet<string> customExtensions = new(StringComparer.OrdinalIgnoreCase);

		if (customTemplates.Count > 0) {
			_ = items.Add(new Separator());
			foreach (NewItemTemplateEntry tmpl in customTemplates) {
				if (tmpl.Source == NewItemTemplateSource.UserTemplateFile && !string.IsNullOrEmpty(tmpl.RightBadgeText)) {
					_ = customExtensions.Add(tmpl.RightBadgeText);
				}
				NewItemTemplateEntry captured = tmpl;
				_ = items.Add(CreateActionItem(
					captured.DisplayTitle,
					string.IsNullOrEmpty(captured.RightBadgeText) ? null : captured.RightBadgeText,
					captured.Icon,
					() => _ = vm.CreateNewFromTemplateInCurrentTabAsync(captured)
				));
			}
		}

		if (AppSettingsService.Instance.Model.IncludeSystemShellNewItems) {
			IReadOnlyList<NewItemTemplateEntry> systemTemplates = NewItemTemplateService.Instance.GetSystemShellNewTemplates(customExtensions);
			if (systemTemplates.Count > 0) {
				_ = items.Add(new Separator());
				foreach (NewItemTemplateEntry sysTmpl in systemTemplates) {
					NewItemTemplateEntry capturedSys = sysTmpl;
					_ = items.Add(CreateActionItem(
						capturedSys.DisplayTitle,
						string.IsNullOrEmpty(capturedSys.RightBadgeText) ? null : capturedSys.RightBadgeText,
						capturedSys.Icon,
						() => _ = vm.CreateNewFromTemplateInCurrentTabAsync(capturedSys)
					));
				}
			}
		}

		_ = items.Add(new Separator());
		_ = items.Add(CreateActionItem("打开模板目录", null, IconNameEnum.FolderOpen_Regular, vm.OpenNewItemTemplatesDirectory));
	}

	private static MenuItem BuildNewItemSubmenu(MainWindowViewModel vm) {
		MenuItem root = CreateSubmenuHeader("新建", IconNameEnum.Add_Regular);
		PopulateNewItemMenuItems(root.Items, vm);
		return root;
	}

	private static MenuItem BuildTerminalSubmenu(MainWindowViewModel vm, string directoryPath, string? defaultGesture = null) {
		MenuItem root = CreateSubmenuHeader("打开终端", IconNameEnum.WindowConsole_Regular);
		_ = root.Items.Add(CreateActionItem(
			"默认终端",
			defaultGesture,
			IconNameEnum.WindowConsole_Regular,
			() => vm.OpenTerminalAt(directoryPath, TerminalKind.AutoPreferred),
			isPrimaryAction: true
		));
		_ = root.Items.Add(new Separator());
		_ = root.Items.Add(CreateActionItem("Windows Terminal", null, IconNameEnum.WindowConsole_Regular, () => vm.OpenTerminalAt(directoryPath, TerminalKind.WindowsTerminal)));
		_ = root.Items.Add(CreateActionItem("PowerShell", null, IconNameEnum.WindowConsole_Regular, () => vm.OpenTerminalAt(directoryPath, TerminalKind.PowerShell)));
		_ = root.Items.Add(CreateActionItem("命令提示符", null, IconNameEnum.WindowConsole_Regular, () => vm.OpenTerminalAt(directoryPath, TerminalKind.CommandPrompt)));
		_ = root.Items.Add(new Separator());
		_ = root.Items.Add(CreateActionItem("以管理员身份打开", null, IconNameEnum.Shield_Regular, () => vm.OpenTerminalAt(directoryPath, TerminalKind.ElevatedTerminal)));
		return root;
	}

	private static MenuItem BuildQuickAccessPinItem(
		MainWindowViewModel vm,
		string directoryPath,
		string? customAlias = null,
		string? gesture = null
	) {
		bool pinned = QuickAccessService.Instance.IsPinned(directoryPath);
		return CreateActionItem(
			pinned ? "取消固定" : "固定到快速访问",
			gesture,
			pinned ? IconNameEnum.PinOff_Regular : IconNameEnum.Pin_Regular,
			() => vm.ToggleQuickAccessPin(directoryPath, customAlias)
		);
	}

	private static MenuItem BuildQuickAccessPinManageSubmenu(MainWindowViewModel vm, string nodePath, string currentTitle) {
		MenuItem sub = CreateSubmenuHeader("调整固定项", IconNameEnum.Pin_Regular);
		int pinIdx = QuickAccessService.Instance.IndexOf(nodePath);
		int pinTotal = QuickAccessService.Instance.GetItems().Count;

		_ = sub.Items.Add(CreateActionItem(
			"重命名别名...",
			null,
			IconNameEnum.Rename_Regular,
			() => vm.PromptRenameQuickAccessPin(nodePath, currentTitle)
		));
		_ = sub.Items.Add(new Separator());

		MenuItem moveUpItem = CreateActionItem(
			"上移",
			null,
			IconNameEnum.ArrowUp_Regular,
			() => vm.MoveQuickAccessPinRelative(nodePath, -1)
		);
		moveUpItem.IsEnabled = pinIdx > 0;
		_ = sub.Items.Add(moveUpItem);

		MenuItem moveDownItem = CreateActionItem(
			"下移",
			null,
			IconNameEnum.ArrowDown_Regular,
			() => vm.MoveQuickAccessPinRelative(nodePath, 1)
		);
		moveDownItem.IsEnabled = pinIdx >= 0 && pinIdx < pinTotal - 1;
		_ = sub.Items.Add(moveDownItem);

		return sub;
	}

	private static MenuItem BuildCopyPathSubmenu(MainWindowViewModel vm, IReadOnlyList<FileEntry> selected) {
		MenuItem root = CreateSubmenuHeader("复制路径", IconNameEnum.Copy_Regular);
		_ = root.Items.Add(CreateActionItem(
			"复制完整路径",
			"Ctrl+Shift+C",
			IconNameEnum.Copy_Regular,
			() => vm.CopyFormattedPathsToClipboard(PathCopyFormat.FullPath),
			isPrimaryAction: true
		));
		_ = root.Items.Add(CreateActionItem("复制正斜杠路径", null, null, () => vm.CopyFormattedPathsToClipboard(PathCopyFormat.ForwardSlashFullPath)));
		_ = root.Items.Add(CreateActionItem("复制名称", null, null, () => vm.CopyFormattedPathsToClipboard(PathCopyFormat.NameOnly)));

		bool hasAnyFile = false;
		foreach (FileEntry item in selected) {
			if (!item.IsDirectoryLike) {
				hasAnyFile = true;
				break;
			}
		}
		if (hasAnyFile) {
			_ = root.Items.Add(CreateActionItem("复制主文件名", null, null, () => vm.CopyFormattedPathsToClipboard(PathCopyFormat.StemWithoutExtension)));
		}

		_ = root.Items.Add(CreateActionItem("复制所在目录", null, null, () => vm.CopyFormattedPathsToClipboard(PathCopyFormat.ParentDirectory)));
		return root;
	}

	private static MenuItem BuildSinglePathCopySubmenu(MainWindowViewModel vm, string fullPath, bool isDirectoryLike) {
		MenuItem root = CreateSubmenuHeader("复制路径", IconNameEnum.Copy_Regular);
		_ = root.Items.Add(CreateActionItem(
			"复制完整路径",
			null,
			IconNameEnum.Copy_Regular,
			() => vm.CopyFormattedSinglePathToClipboard(fullPath, isDirectoryLike, PathCopyFormat.FullPath),
			isPrimaryAction: true
		));
		_ = root.Items.Add(CreateActionItem("复制正斜杠路径", null, null, () => vm.CopyFormattedSinglePathToClipboard(fullPath, isDirectoryLike, PathCopyFormat.ForwardSlashFullPath)));
		_ = root.Items.Add(CreateActionItem("复制名称", null, null, () => vm.CopyFormattedSinglePathToClipboard(fullPath, isDirectoryLike, PathCopyFormat.NameOnly)));
		if (!isDirectoryLike) {
			_ = root.Items.Add(CreateActionItem("复制主文件名", null, null, () => vm.CopyFormattedSinglePathToClipboard(fullPath, isDirectoryLike, PathCopyFormat.StemWithoutExtension)));
		}
		string? parentDir = Path.GetDirectoryName(fullPath);
		if (!string.IsNullOrEmpty(parentDir)) {
			_ = root.Items.Add(CreateActionItem("复制所在目录", null, null, () => vm.CopyFormattedSinglePathToClipboard(fullPath, isDirectoryLike, PathCopyFormat.ParentDirectory)));
		}
		return root;
	}

	private static MenuItem BuildDirectoryAnalysisSubmenu(
		MainWindowViewModel vm,
		string directoryPath,
		bool includeAllTabFolderSizes,
		bool includeLockCheck
	) {
		MenuItem root = CreateSubmenuHeader("分析与诊断", IconNameEnum.DataPie_Regular);
		if (includeAllTabFolderSizes) {
			_ = root.Items.Add(CreateActionItem(
				"计算文件夹大小",
				"Shift+F5",
				IconNameEnum.Calculator_Regular,
				() => _ = vm.CalculateAllFolderSizesInActiveTabAsync()
			));
		} else {
			_ = root.Items.Add(CreateActionItem(
				"计算文件夹大小",
				null,
				IconNameEnum.Calculator_Regular,
				() => _ = vm.CalculateSelectedOrSpecificFoldersAsync([directoryPath])
			));
		}

		_ = root.Items.Add(CreateActionItem(
			"空间占用分析...",
			"Ctrl+Shift+D",
			IconNameEnum.DataPie_Regular,
			() => vm.ShowStorageAnalysis(directoryPath, Dialogs.StorageAnalysisInitialTab.SpaceBreakdown)
		));
		_ = root.Items.Add(CreateActionItem(
			"查找重复文件...",
			null,
			IconNameEnum.CopySelect_Regular,
			() => vm.ShowStorageAnalysis(directoryPath, Dialogs.StorageAnalysisInitialTab.DuplicateFinder)
		));

		if (includeLockCheck) {
			_ = root.Items.Add(new Separator());
			_ = root.Items.Add(CreateActionItem(
				"查看文件占用...",
				null,
				IconNameEnum.LockClosed_Regular,
				() => _ = vm.InspectFileLocksAsync([directoryPath])
			));
		}

		return root;
	}

	private static MenuItem BuildSelectionAnalysisSubmenu(
		MainWindowViewModel vm,
		IReadOnlyList<FileEntry> selected,
		FileEntry primary,
		bool isSingle,
		bool isPrimaryDirLike,
		bool canMutateSelected,
		string? realDirPath
	) {
		MenuItem analysisSub = CreateSubmenuHeader("分析与诊断", IconNameEnum.DataPie_Regular);

		List<string> selectedFolderPaths = [];
		foreach (FileEntry item in selected) {
			if (item.Kind == FileEntryKind.Directory && !string.IsNullOrWhiteSpace(item.FullPath)) {
				selectedFolderPaths.Add(item.FullPath);
			}
		}
		if (selected.Count == 2) {
			FileEntry first = selected[0];
			FileEntry second = selected[1];
			bool bothFiles = first.Kind == FileEntryKind.File && second.Kind == FileEntryKind.File;
			bool bothDirs = first.Kind == FileEntryKind.Directory && second.Kind == FileEntryKind.Directory;
			if ((bothFiles || bothDirs) && !string.IsNullOrEmpty(first.FullPath) && !string.IsNullOrEmpty(second.FullPath)) {
				string left = first.FullPath;
				string right = second.FullPath;
				_ = analysisSub.Items.Add(CreateActionItem(
					"对比选中项...",
					GetShortcutGesture(ShortcutActionIds.ToolsCompareSelected),
					IconNameEnum.BranchCompare_Regular,
					() => vm.CompareTwoPaths(left, right)
				));
				_ = analysisSub.Items.Add(new Separator());
			}
		}

		if (selectedFolderPaths.Count > 0) {
			string calcLabel = selectedFolderPaths.Count == 1
				? "计算文件夹大小"
				: $"计算 {selectedFolderPaths.Count:N0} 个文件夹大小";
			_ = analysisSub.Items.Add(CreateActionItem(
				calcLabel,
				null,
				IconNameEnum.Calculator_Regular,
				() => _ = vm.CalculateSelectedOrSpecificFoldersAsync(selectedFolderPaths)
			));
		}

		if (!string.IsNullOrEmpty(realDirPath) && isSingle && isPrimaryDirLike) {
			_ = analysisSub.Items.Add(CreateActionItem(
				"空间占用分析...",
				"Ctrl+Shift+D",
				IconNameEnum.DataPie_Regular,
				() => vm.ShowStorageAnalysis(primary.FullPath, Dialogs.StorageAnalysisInitialTab.SpaceBreakdown)
			));
			_ = analysisSub.Items.Add(CreateActionItem(
				"查找重复文件...",
				null,
				IconNameEnum.CopySelect_Regular,
				() => vm.ShowStorageAnalysis(primary.FullPath, Dialogs.StorageAnalysisInitialTab.DuplicateFinder)
			));
		}

		int selectedFileCount = 0;
		bool anyCachedHash = false;
		FileHashAlgorithm activeAlgo = AppSettingsService.Instance.Model.PreferredHashAlgorithm;
		foreach (FileEntry item in selected) {
			if (item.Kind == FileEntryKind.File && !string.IsNullOrWhiteSpace(item.FullPath)) {
				selectedFileCount++;
				if (!anyCachedHash && !string.IsNullOrEmpty(FileExtendedMetadataService.Instance.GetCachedHash(in item, activeAlgo, out _))) {
					anyCachedHash = true;
				}
			}
		}
		if (selectedFileCount > 0) {
			string algoShort = activeAlgo == FileHashAlgorithm.Sha256 ? "SHA-256" : "XXH3";
			string hashLabel = selectedFileCount == 1
				? $"计算 {algoShort} 哈希"
				: $"计算所选 {selectedFileCount:N0} 项 {algoShort} 哈希";
			_ = analysisSub.Items.Add(CreateActionItem(
				hashLabel,
				null,
				IconNameEnum.Fingerprint_Regular,
				() => _ = vm.CalculateSelectedFileHashesAsync()
			));
			if (anyCachedHash) {
				_ = analysisSub.Items.Add(CreateActionItem(
					$"复制 {algoShort} 哈希值",
					null,
					IconNameEnum.Copy_Regular,
					vm.CopySelectedFileHashesToClipboard
				));
			}
		}

		if (canMutateSelected) {
			List<string> lockCheckTargets = new(selected.Count);
			foreach (FileEntry item in selected) {
				if (!string.IsNullOrWhiteSpace(item.FullPath)) {
					lockCheckTargets.Add(item.FullPath);
				}
			}
			if (lockCheckTargets.Count > 0) {
				if (analysisSub.Items.Count > 0) {
					_ = analysisSub.Items.Add(new Separator());
				}
				_ = analysisSub.Items.Add(CreateActionItem(
					"查看文件占用...",
					null,
					IconNameEnum.LockClosed_Regular,
					() => _ = vm.InspectFileLocksAsync(lockCheckTargets)
				));
			}
		}

		return analysisSub;
	}

	// ==================== 5. 顶栏视图菜单、回收站项菜单与子菜单（全部零括号清洗） ====================

	public static ContextMenu BuildNewTabButtonMenu(UIElement placementTarget, MainWindowViewModel vm) {
		ContextMenu menu = CreateBasePopupMenu(placementTarget);
		menu.Placement = PlacementMode.Bottom;

		_ = menu.Items.Add(CreateActionItem(
			"新建标签页",
			GetShortcutGesture(ShortcutActionIds.TabNew),
			IconNameEnum.Add_Regular,
			() => vm.NewTabCommand.Execute(null),
			isPrimaryAction: true
		));
		_ = menu.Items.Add(CreateActionItem(
			"新建搜索标签页",
			GetShortcutGesture(ShortcutActionIds.SearchNewTab),
			IconNameEnum.Search_Regular,
			() => _ = vm.OpenNewDedicatedSearchTabAsync()
		));
		_ = menu.Items.Add(ExplorerContextMenuBuilder.BuildSpecialSystemFoldersSubmenu(vm, openInNewTab: true));
		_ = menu.Items.Add(new Separator());
		MenuItem positionSubmenu = CreateSubmenuHeader("按钮位置", IconNameEnum.LayoutCellFour_Regular);
		TabStripButtonsPosition currentPos = AppSettingsService.Instance.Model.TabStripButtonsPosition;
		_ = positionSubmenu.Items.Add(CreateActionItem(
			"固定右侧",
			null,
			currentPos == TabStripButtonsPosition.FixedRight ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetTabStripButtonsPosition(TabStripButtonsPosition.FixedRight)
		));
		_ = positionSubmenu.Items.Add(CreateActionItem(
			"标签末尾",
			null,
			currentPos == TabStripButtonsPosition.AfterLastTab ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetTabStripButtonsPosition(TabStripButtonsPosition.AfterLastTab)
		));
		_ = menu.Items.Add(positionSubmenu);
		_ = menu.Items.Add(BuildTabAnimationStyleSubmenu(vm));
		return menu;
	}

	private static MenuItem BuildTabAnimationStyleSubmenu(MainWindowViewModel vm) {
		MenuItem root = CreateSubmenuHeader("标签开关动效", IconNameEnum.Sparkle_Regular);
		TabAnimationStyle current = AppSettingsService.Instance.Model.TabAnimationStyle;

		void AddOpt(string label, TabAnimationStyle style) => _ = root.Items.Add(CreateActionItem(
			label,
			null,
			current == style ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetTabAnimationStyle(style)
		));

		AddOpt("平滑伸缩", TabAnimationStyle.SmoothSlide);
		AddOpt("微幅上浮", TabAnimationStyle.FluentRise);
		AddOpt("轻快微弹", TabAnimationStyle.SubtleSpring);
		AddOpt("关闭", TabAnimationStyle.None);
		return root;
	}

	public static ContextMenu BuildTopCommandBarContextMenu(UIElement placementTarget, MainWindowViewModel vm) {
		ContextMenu menu = new() {
			PlacementTarget = placementTarget,
			Placement = PlacementMode.MousePoint,
		};

		CommandBarPlacement current = vm.CommandBarPlacement;
		_ = menu.Items.Add(CreateActionItem(
			"全宽",
			null,
			current == CommandBarPlacement.FullWidth ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetCommandBarPlacement(CommandBarPlacement.FullWidth)
		));
		_ = menu.Items.Add(CreateActionItem(
			"工作区顶部",
			null,
			current == CommandBarPlacement.WorkspaceTop ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetCommandBarPlacement(CommandBarPlacement.WorkspaceTop)
		));
		_ = menu.Items.Add(CreateActionItem(
			"标签栏下方",
			null,
			current == CommandBarPlacement.BelowTabStrip ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetCommandBarPlacement(CommandBarPlacement.BelowTabStrip)
		));
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateActionItem(
			"显示左侧目录树",
			GetShortcutGesture(ShortcutActionIds.ViewToggleSidebar),
			vm.IsSidebarVisible ? IconNameEnum.Checkmark_Regular : IconNameEnum.PanelLeft_Regular,
			vm.ToggleSidebar
		));
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateActionItem(
			"外观与布局设置...",
			null,
			IconNameEnum.Settings_Regular,
			() => vm.ShowSettingsAtCategory(Dialogs.SettingsCategoryKeys.ThemeAndFont)
		));
		return menu;
	}

	public static ContextMenu BuildStatusBarContextMenu(UIElement placementTarget, MainWindowViewModel vm) {
		ContextMenu menu = new() {
			PlacementTarget = placementTarget,
			Placement = PlacementMode.MousePoint,
		};

		StatusBarSpanMode current = vm.StatusBarSpanMode;
		_ = menu.Items.Add(CreateActionItem(
			"状态栏全宽",
			null,
			current == StatusBarSpanMode.FullWidth ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetStatusBarSpanMode(StatusBarSpanMode.FullWidth)
		));
		_ = menu.Items.Add(CreateActionItem(
			"状态栏仅右侧工作区",
			null,
			current == StatusBarSpanMode.WorkspaceOnly ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetStatusBarSpanMode(StatusBarSpanMode.WorkspaceOnly)
		));
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateActionItem(
			"显示左侧目录树",
			GetShortcutGesture(ShortcutActionIds.ViewToggleSidebar),
			vm.IsSidebarVisible ? IconNameEnum.Checkmark_Regular : IconNameEnum.PanelLeft_Regular,
			vm.ToggleSidebar
		));
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateActionItem(
			"外观与布局设置...",
			null,
			IconNameEnum.Settings_Regular,
			() => vm.ShowSettingsAtCategory(Dialogs.SettingsCategoryKeys.ThemeAndFont)
		));
		return menu;
	}

	public static ContextMenu BuildTopToolbarViewMenu(UIElement placementTarget, MainWindowViewModel vm) {
		ContextMenu menu = new() {
			PlacementTarget = placementTarget,
			Placement = PlacementMode.Bottom,
		};

		PopulateViewModeChoiceItems(menu.Items, vm);
		if (vm.CurrentLocation.Kind != LocationKind.ThisPc) {
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(BuildWaterfallOptionsSubmenu(vm));
			_ = menu.Items.Add(BuildDefaultThumbnailSizeSubmenu(vm));
			_ = menu.Items.Add(BuildThumbnailStretchSubmenu(vm));
			_ = menu.Items.Add(CreateActionItem(
				"生成全部缩略图",
				null,
				IconNameEnum.Image_Regular,
				vm.GenerateAllThumbnailsInActiveTab
			));
			_ = menu.Items.Add(CreateActionItem(
				"缩略图与瀑布流设置...",
				null,
				IconNameEnum.Settings_Regular,
				() => vm.ShowSettingsAtCategory(Dialogs.SettingsCategoryKeys.Thumbnails)
			));
		} else if (vm.CurrentViewMode == ExplorerViewMode.Thumbnails) {
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(BuildThisPcThumbnailSizeSubmenu(vm));
		}
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(BuildGroupBySubmenu(vm));
		_ = menu.Items.Add(BuildSortBySubmenu(vm));
		_ = menu.Items.Add(new Separator());
		PopulateFolderViewRuleItems(menu.Items, vm);
		return menu;
	}

	private static void MoveSubmenuItemsToContextMenu(MenuItem sourceSubmenu, ContextMenu targetMenu) {
		List<object> detached = [.. sourceSubmenu.Items];
		sourceSubmenu.Items.Clear();
		foreach (object item in detached) {
			_ = targetMenu.Items.Add(item);
		}
	}

	public static ContextMenu BuildTopToolbarTerminalMenu(UIElement placementTarget, MainWindowViewModel vm) {
		ContextMenu menu = new() {
			PlacementTarget = placementTarget,
			Placement = PlacementMode.Bottom,
		};
		string? dir = vm.ResolveCommandBarTerminalDirectory();
		if (string.IsNullOrEmpty(dir)) {
			return menu;
		}
		MenuItem sub = BuildTerminalSubmenu(vm, dir, GetShortcutGesture(ShortcutActionIds.ToolsOpenTerminal));
		MoveSubmenuItemsToContextMenu(sub, menu);
		return menu;
	}

	public static ContextMenu BuildTopToolbarCopyPathMenu(UIElement placementTarget, MainWindowViewModel vm) {
		ContextMenu menu = new() {
			PlacementTarget = placementTarget,
			Placement = PlacementMode.Bottom,
		};
		ExplorerTabViewModel? tab = vm.ActiveTab;
		if (tab is null) {
			return menu;
		}

		List<FileEntry> selected = tab.SelectionModel.GetSelectedEntries(tab.Entries);
		if (selected.Count > 0) {
			MenuItem sub = BuildCopyPathSubmenu(vm, selected);
			MoveSubmenuItemsToContextMenu(sub, menu);
			return menu;
		}

		string targetText = tab.CurrentLocation.Kind == LocationKind.LocalPath && !string.IsNullOrWhiteSpace(tab.CurrentLocation.Path)
			? tab.CurrentLocation.Path
			: tab.AddressText;
		if (!string.IsNullOrWhiteSpace(targetText)) {
			MenuItem sub = BuildSinglePathCopySubmenu(vm, targetText, isDirectoryLike: true);
			MoveSubmenuItemsToContextMenu(sub, menu);
		}
		return menu;
	}

	public static ContextMenu BuildTopToolbarSelectionMenu(UIElement placementTarget, MainWindowViewModel vm) {
		ContextMenu menu = new() {
			PlacementTarget = placementTarget,
			Placement = PlacementMode.Bottom,
		};
		MenuItem sub = BuildSelectionSubmenu(vm);
		MoveSubmenuItemsToContextMenu(sub, menu);
		return menu;
	}

	public static ContextMenu BuildTopToolbarAnalysisMenu(UIElement placementTarget, MainWindowViewModel vm) {
		ContextMenu menu = new() {
			PlacementTarget = placementTarget,
			Placement = PlacementMode.Bottom,
		};
		ExplorerTabViewModel? tab = vm.ActiveTab;
		if (tab is null) {
			return menu;
		}

		List<FileEntry> selected = tab.SelectionModel.GetSelectedEntries(tab.Entries);
		if (selected.Count > 0 && tab.CurrentLocation.Kind != LocationKind.RecycleBin) {
			FileEntry primary = selected[0];
			int focusedIdx = tab.SelectionModel.FocusedIndex;
			if ((uint)focusedIdx < (uint)tab.Entries.Length && tab.SelectionModel.IsSelected(focusedIdx)) {
				primary = tab.Entries[focusedIdx];
			}
			bool isSingle = selected.Count == 1;
			bool isPrimaryDirLike = primary.IsDirectoryLike;
			bool isInArchive = tab.CurrentLocation.IsArchiveLocation;
			bool canMutateSelected = tab.CurrentLocation.Kind == LocationKind.LocalPath && primary.Kind != FileEntryKind.Drive;
			string? terminalDir = isInArchive
				? null
				: (isPrimaryDirLike ? primary.FullPath : Path.GetDirectoryName(primary.FullPath));
			string? realDirPath = !string.IsNullOrEmpty(terminalDir) && Directory.Exists(terminalDir) ? terminalDir : null;

			MenuItem selSub = BuildSelectionAnalysisSubmenu(vm, selected, primary, isSingle, isPrimaryDirLike, canMutateSelected, realDirPath);
			if (selSub.Items.Count > 0) {
				MoveSubmenuItemsToContextMenu(selSub, menu);
				return menu;
			}
		}

		string? localDir = vm.CurrentLocalDirectoryPath;
		if (!string.IsNullOrEmpty(localDir) && Directory.Exists(localDir)) {
			MenuItem dirSub = BuildDirectoryAnalysisSubmenu(vm, localDir, includeAllTabFolderSizes: true, includeLockCheck: false);
			MoveSubmenuItemsToContextMenu(dirSub, menu);
			return menu;
		}

		if (tab.CurrentLocation.Kind != LocationKind.ThisPc) {
			_ = menu.Items.Add(CreateActionItem(
				"计算文件夹大小",
				"Shift+F5",
				IconNameEnum.Calculator_Regular,
				() => _ = vm.CalculateAllFolderSizesInActiveTabAsync()
			));
		}
		return menu;
	}

	public static ContextMenu BuildTopToolbarSortMenu(UIElement placementTarget, MainWindowViewModel vm) {
		ContextMenu menu = new() {
			PlacementTarget = placementTarget,
			Placement = PlacementMode.Bottom,
		};
		MenuItem sub = BuildSortBySubmenu(vm);
		MoveSubmenuItemsToContextMenu(sub, menu);
		return menu;
	}

	public static ContextMenu BuildTopToolbarGroupMenu(UIElement placementTarget, MainWindowViewModel vm) {
		ContextMenu menu = new() {
			PlacementTarget = placementTarget,
			Placement = PlacementMode.Bottom,
		};
		MenuItem sub = BuildGroupBySubmenu(vm);
		MoveSubmenuItemsToContextMenu(sub, menu);
		return menu;
	}

	private static MenuItem BuildViewModeSubmenu(MainWindowViewModel vm) {
		MenuItem root = CreateSubmenuHeader("视图布局", vm.ViewModeButtonIcon);
		PopulateViewModeChoiceItems(root.Items, vm);
		return root;
	}

	private static void PopulateViewModeChoiceItems(ItemCollection items, MainWindowViewModel vm) {
		bool isThisPc = vm.CurrentLocation.Kind == LocationKind.ThisPc;
		ExplorerViewMode curMode = vm.CurrentViewMode;

		if (isThisPc) {
			_ = items.Add(CreateActionItem(
				"横向宽容量条",
				null,
				curMode == ExplorerViewMode.ThisPcContentBars ? IconNameEnum.Checkmark_Regular : IconNameEnum.HardDrive_Regular,
				() => vm.SetViewMode(ExplorerViewMode.ThisPcContentBars)
			));
			_ = items.Add(CreateActionItem(
				"多列紧凑磁贴",
				null,
				curMode == ExplorerViewMode.ThisPcTiles ? IconNameEnum.Checkmark_Regular : IconNameEnum.Apps_Regular,
				() => vm.SetViewMode(ExplorerViewMode.ThisPcTiles)
			));
			_ = items.Add(CreateActionItem(
				"详细信息表格",
				"Ctrl+Shift+1",
				curMode == ExplorerViewMode.Details ? IconNameEnum.Checkmark_Regular : IconNameEnum.AppsListDetail_Regular,
				() => vm.SetViewMode(ExplorerViewMode.Details)
			));
			_ = items.Add(CreateActionItem(
				"缩略图卡片",
				"Ctrl+Shift+2",
				curMode == ExplorerViewMode.Thumbnails ? IconNameEnum.Checkmark_Regular : IconNameEnum.Grid_Regular,
				() => vm.SetViewMode(ExplorerViewMode.Thumbnails)
			));
			return;
		}

		_ = items.Add(CreateActionItem(
			"详细信息表格",
			GetShortcutGesture(ShortcutActionIds.ViewDetails),
			curMode == ExplorerViewMode.Details ? IconNameEnum.Checkmark_Regular : IconNameEnum.AppsListDetail_Regular,
			() => vm.SetViewMode(ExplorerViewMode.Details)
		));

		int curThumbW = vm.ThumbnailCardSize;
		int curThumbH = vm.ThumbnailCardHeight;
		int defaultThumbW = vm.DefaultThumbnailCardSize;
		int defaultThumbH = vm.DefaultThumbnailCardHeight;
		bool isThumbs = curMode == ExplorerViewMode.Thumbnails;
		List<ThumbnailSizePresetModel> presets = AppSettingsService.Instance.Model.ThumbnailSizePresets;
		string? defaultThumbGesture = GetShortcutGesture(ShortcutActionIds.ViewThumbnails);
		bool assignedDefaultGesture = false;

		for (int i = 0; i < presets.Count; i++) {
			ThumbnailSizePresetModel preset = presets[i];
			int pw = preset.Width;
			int ph = preset.Height;
			bool active = isThumbs && curThumbW == pw && curThumbH == ph;
			string? slotActionId = ShortcutActionIds.GetThumbnailSlotActionId(preset.ShortcutSlot);
			string? slotGesture = slotActionId is not null ? GetShortcutGesture(slotActionId) : null;
			string? gesture = slotGesture;
			if (string.IsNullOrEmpty(gesture) && !assignedDefaultGesture && defaultThumbW == pw && defaultThumbH == ph) {
				gesture = defaultThumbGesture;
				assignedDefaultGesture = true;
			}
			_ = items.Add(CreateActionItem(
				preset.DisplayLabel,
				gesture,
				active ? IconNameEnum.Checkmark_Regular : IconNameEnum.Grid_Regular,
				() => vm.SetThumbnailPresetSize(pw, ph)
			));
		}

		_ = items.Add(new Separator());
		_ = items.Add(CreateActionItem(
			"瀑布流画廊",
			GetShortcutGesture(ShortcutActionIds.ViewWaterfall),
			curMode == ExplorerViewMode.Waterfall ? IconNameEnum.Checkmark_Regular : IconNameEnum.Board_Regular,
			() => vm.SetViewMode(ExplorerViewMode.Waterfall)
		));
	}

	private static MenuItem BuildWaterfallOptionsSubmenu(MainWindowViewModel vm) {
		MenuItem root = CreateSubmenuHeader("瀑布流选项", IconNameEnum.Board_Regular);
		AppSettingsModel settings = AppSettingsService.Instance.Model;

		_ = root.Items.Add(CreateActionItem(
			"横向瀑布",
			vm.CurrentWaterfallOrientation == WaterfallOrientation.Vertical ? GetShortcutGesture(ShortcutActionIds.ViewWaterfallToggleOrientation) : null,
			vm.CurrentWaterfallOrientation == WaterfallOrientation.Horizontal ? IconNameEnum.Checkmark_Regular : IconNameEnum.LayoutRowThree_Regular,
			() => {
				vm.SetWaterfallOrientation(WaterfallOrientation.Horizontal);
				if (vm.CurrentViewMode != ExplorerViewMode.Waterfall && vm.CurrentLocation.Kind != LocationKind.ThisPc) {
					vm.SetViewMode(ExplorerViewMode.Waterfall);
				}
			}
		));
		_ = root.Items.Add(CreateActionItem(
			"纵向瀑布",
			vm.CurrentWaterfallOrientation == WaterfallOrientation.Horizontal ? GetShortcutGesture(ShortcutActionIds.ViewWaterfallToggleOrientation) : null,
			vm.CurrentWaterfallOrientation == WaterfallOrientation.Vertical ? IconNameEnum.Checkmark_Regular : IconNameEnum.LayoutColumnThree_Regular,
			() => {
				vm.SetWaterfallOrientation(WaterfallOrientation.Vertical);
				if (vm.CurrentViewMode != ExplorerViewMode.Waterfall && vm.CurrentLocation.Kind != LocationKind.ThisPc) {
					vm.SetViewMode(ExplorerViewMode.Waterfall);
				}
			}
		));

		_ = root.Items.Add(new Separator());
		_ = root.Items.Add(CreateActionItem(
			"纯图悬浮文件名",
			null,
			vm.CurrentWaterfallLabelMode == WaterfallLabelMode.HoverOverlay ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetWaterfallLabelMode(WaterfallLabelMode.HoverOverlay)
		));
		_ = root.Items.Add(CreateActionItem(
			"底部常驻文件名",
			null,
			vm.CurrentWaterfallLabelMode == WaterfallLabelMode.AlwaysBottom ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetWaterfallLabelMode(WaterfallLabelMode.AlwaysBottom)
		));

		_ = root.Items.Add(new Separator());
		MenuItem gifSub = CreateSubmenuHeader("动图播放", IconNameEnum.Gif_Regular);
		void AddGifOpt(string label, WaterfallMediaPlaybackMode mode) => _ = gifSub.Items.Add(CreateActionItem(
			label,
			null,
			settings.WaterfallGifPlaybackMode == mode ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetWaterfallGifPlaybackMode(mode)
		));
		AddGifOpt("视口内自动播放", WaterfallMediaPlaybackMode.AutoPlayVisible);
		AddGifOpt("鼠标悬停时播放", WaterfallMediaPlaybackMode.Hover);
		AddGifOpt("关闭", WaterfallMediaPlaybackMode.Off);
		_ = root.Items.Add(gifSub);

		MenuItem vidSub = CreateSubmenuHeader("视频预览", IconNameEnum.Play_Regular);
		void AddVidOpt(string label, WaterfallMediaPlaybackMode mode) => _ = vidSub.Items.Add(CreateActionItem(
			label,
			null,
			settings.WaterfallVideoPlaybackMode == mode ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetWaterfallVideoPlaybackMode(mode)
		));
		AddVidOpt("鼠标悬停时播放", WaterfallMediaPlaybackMode.Hover);
		AddVidOpt("视口内自动播放", WaterfallMediaPlaybackMode.AutoPlayVisible);
		AddVidOpt("关闭", WaterfallMediaPlaybackMode.Off);
		_ = root.Items.Add(vidSub);

		_ = root.Items.Add(new Separator());
		(int Size, string Label)[] sizePresets = [
			(140, "紧凑 140 px"),
			(200, "标准 200 px"),
			(260, "舒适 260 px"),
			(340, "宽大 340 px"),
		];
		int curSize = vm.WaterfallBaseSize;
		foreach ((int sz, string lbl) in sizePresets) {
			int capturedSize = sz;
			_ = root.Items.Add(CreateActionItem(
				lbl,
				null,
				vm.IsWaterfallView && curSize == capturedSize ? IconNameEnum.Checkmark_Regular : null,
				() => vm.SetWaterfallBaseSize(capturedSize)
			));
		}

		return root;
	}

	private static MenuItem BuildThisPcThumbnailSizeSubmenu(MainWindowViewModel vm) {
		MenuItem root = CreateSubmenuHeader("卡片尺寸", IconNameEnum.Grid_Regular);
		int curW = vm.DefaultThisPcThumbnailCardSize;
		int curH = vm.DefaultThisPcThumbnailCardHeight;
		List<ThumbnailSizePresetModel> presets = AppSettingsService.Instance.Model.ThumbnailSizePresets;
		bool matchedPreset = false;

		for (int i = 0; i < presets.Count; i++) {
			ThumbnailSizePresetModel preset = presets[i];
			int pw = preset.Width;
			int ph = preset.Height;
			bool isCur = curW == pw && curH == ph;
			if (isCur) {
				matchedPreset = true;
			}
			_ = root.Items.Add(CreateActionItem(
				preset.DisplayLabel,
				null,
				isCur ? IconNameEnum.Checkmark_Regular : null,
				() => vm.SetThisPcThumbnailCardSize(pw, ph)
			));
		}

		if (!matchedPreset) {
			_ = root.Items.Add(CreateActionItem(
				$"自定义 {curW}×{curH} px",
				null,
				IconNameEnum.Checkmark_Regular,
				() => vm.SetThisPcThumbnailCardSize(curW, curH)
			));
		}
		return root;
	}

	private static MenuItem BuildDefaultThumbnailSizeSubmenu(MainWindowViewModel vm) {
		MenuItem root = CreateSubmenuHeader("默认缩略图尺寸", IconNameEnum.Grid_Regular);
		int curDefW = vm.DefaultThumbnailCardSize;
		int curDefH = vm.DefaultThumbnailCardHeight;
		List<ThumbnailSizePresetModel> presets = AppSettingsService.Instance.Model.ThumbnailSizePresets;
		bool matchedPreset = false;

		for (int i = 0; i < presets.Count; i++) {
			ThumbnailSizePresetModel preset = presets[i];
			int pw = preset.Width;
			int ph = preset.Height;
			bool isCur = curDefW == pw && curDefH == ph;
			if (isCur) {
				matchedPreset = true;
			}
			_ = root.Items.Add(CreateActionItem(
				preset.DisplayLabel,
				null,
				isCur ? IconNameEnum.Checkmark_Regular : null,
				() => vm.SetDefaultThumbnailCardSize(pw, ph)
			));
		}

		if (!matchedPreset) {
			_ = root.Items.Add(CreateActionItem(
				$"自定义 {curDefW}×{curDefH} px",
				null,
				IconNameEnum.Checkmark_Regular,
				() => vm.SetDefaultThumbnailCardSize(curDefW, curDefH)
			));
		}

		if (vm.IsThumbnailsView && (vm.ThumbnailCardSize != curDefW || vm.ThumbnailCardHeight != curDefH)) {
			int curW = vm.ThumbnailCardSize;
			int curH = vm.ThumbnailCardHeight;
			_ = root.Items.Add(new Separator());
			_ = root.Items.Add(CreateActionItem(
				$"将当前尺寸 {curW}×{curH} px 设为默认",
				null,
				IconNameEnum.Pin_Regular,
				() => vm.SetDefaultThumbnailCardSize(curW, curH)
			));
		}

		return root;
	}

	private static MenuItem BuildThumbnailStretchSubmenu(MainWindowViewModel vm) {
		MenuItem root = CreateSubmenuHeader("缩略图填充模式", IconNameEnum.Crop_Regular);
		ThumbnailStretchMode cur = vm.CurrentThumbnailStretchMode;

		void AddStretchOption(string label, ThumbnailStretchMode mode) => _ = root.Items.Add(CreateActionItem(
				label,
				null,
				cur == mode ? IconNameEnum.Checkmark_Regular : null,
				() => vm.SetThumbnailStretchMode(mode)
			));

		AddStretchOption("等比裁剪铺满", ThumbnailStretchMode.UniformToFill);
		AddStretchOption("等比完整适应", ThumbnailStretchMode.Uniform);
		AddStretchOption("拉伸铺满", ThumbnailStretchMode.Fill);
		AddStretchOption("仅缩小不放大", ThumbnailStretchMode.ScaleDown);
		return root;
	}

	private static ContextMenu BuildRecycleBinItemMenu(
		UIElement placementTarget,
		MainWindowViewModel vm,
		IReadOnlyList<FileEntry> selected
	) {
		ContextMenu menu = CreateBasePopupMenu(placementTarget);
		bool isSingle = selected.Count == 1;
		FileEntry primary = selected[0];

		_ = menu.Items.Add(CreateActionItem(
			isSingle ? "还原此项目" : $"还原所选 {selected.Count:N0} 项",
			"Enter",
			IconNameEnum.DeleteArrowBack_Regular,
			() => _ = vm.RestoreSelectedRecycleBinItemsAsync(),
			isPrimaryAction: true
		));

		if (isSingle && RecycleBinService.Instance.TryGetMetadata(primary.FullPath, out RecycleBinEntryMetadata meta)) {
			if (!string.IsNullOrEmpty(meta.OriginalDirectory) && Directory.Exists(meta.OriginalDirectory)) {
				_ = menu.Items.Add(CreateActionItem(
					"打开原位置",
					null,
					IconNameEnum.FolderOpen_Regular,
					() => _ = vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(meta.OriginalDirectory), recordHistory: true, syncTree: true)
				));
			}
			_ = menu.Items.Add(CreateActionItem(
				"复制原路径",
				null,
				IconNameEnum.Copy_Regular,
				() => {
					if (ExplorerClipboardService.Instance.SetPlainText(meta.OriginalFullPath)) {
						vm.NotifyPathCopied(meta.OriginalFullPath);
					}
				}
			));
		}

		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateActionItem(
			isSingle ? "永久删除" : $"永久删除所选 {selected.Count:N0} 项",
			"Delete",
			IconNameEnum.Delete_Regular,
			() => _ = vm.PermanentDeleteSelectedRecycleBinItemsAsync(),
			isDestructiveAction: true
		));
		_ = menu.Items.Add(CreateActionItem(
			"清空回收站...",
			null,
			IconNameEnum.BinRecycle_Regular,
			() => _ = vm.EmptyRecycleBinWithConfirmAsync(),
			isDestructiveAction: true
		));

		return menu;
	}

	private static MenuItem BuildGroupBySubmenu(MainWindowViewModel vm) {
		MenuItem root = CreateSubmenuHeader("分组依据", IconNameEnum.GroupList_Regular);
		FileGroupOptions curGroup = vm.GroupOptions;
		bool isThisPc = vm.CurrentLocation.Kind == LocationKind.ThisPc;

		void AddGroupItem(string label, FileGroupBy groupBy) {
			IconNameEnum? check = curGroup.GroupBy == groupBy ? IconNameEnum.Checkmark_Regular : null;
			_ = root.Items.Add(CreateActionItem(label, null, check, () => vm.SetGrouping(groupBy)));
		}

		AddGroupItem("不分组", FileGroupBy.None);
		_ = root.Items.Add(new Separator());

		if (isThisPc) {
			AddGroupItem("驱动器类型", FileGroupBy.DriveType);
			AddGroupItem("文件系统", FileGroupBy.Type);
			AddGroupItem("总容量", FileGroupBy.Size);
			AddGroupItem("名称首字母", FileGroupBy.NameInitial);
		} else if (vm.CurrentLocation.Kind == LocationKind.RecycleBin) {
			AddGroupItem("删除日期", FileGroupBy.ModifiedTime);
			AddGroupItem("原所在文件夹", FileGroupBy.ParentDirectory);
			AddGroupItem("类型", FileGroupBy.Type);
			AddGroupItem("大小分级", FileGroupBy.Size);
			AddGroupItem("名称首字母", FileGroupBy.NameInitial);
		} else {
			AddGroupItem("修改日期", FileGroupBy.ModifiedTime);
			AddGroupItem("创建日期", FileGroupBy.CreatedTime);
			AddGroupItem("类型", FileGroupBy.Type);
			AddGroupItem("大小分级", FileGroupBy.Size);
			AddGroupItem("名称首字母", FileGroupBy.NameInitial);
			if (vm.IsShowingSearchResults || vm.IsBranchViewActive) {
				AddGroupItem("所在文件夹", FileGroupBy.ParentDirectory);
			}
		}

		if (curGroup.IsGrouped) {
			_ = root.Items.Add(new Separator());
			_ = root.Items.Add(CreateActionItem(
				"分组升序",
				null,
				curGroup.Ascending ? IconNameEnum.Checkmark_Regular : IconNameEnum.ArrowSortUp_Regular,
				() => vm.SetGrouping(curGroup.GroupBy, ascendingOverride: true)
			));
			_ = root.Items.Add(CreateActionItem(
				"分组降序",
				null,
				!curGroup.Ascending ? IconNameEnum.Checkmark_Regular : IconNameEnum.ArrowSortDown_Regular,
				() => vm.SetGrouping(curGroup.GroupBy, ascendingOverride: false)
			));

			_ = root.Items.Add(new Separator());
			_ = root.Items.Add(CreateActionItem("展开所有分组", null, null, () => vm.SetAllGroupsCollapsed(false)));
			_ = root.Items.Add(CreateActionItem("折叠所有分组", null, null, () => vm.SetAllGroupsCollapsed(true)));
		}

		return root;
	}

	private static MenuItem BuildFolderViewRulesSubmenu(MainWindowViewModel vm) {
		IconNameEnum icon = vm.HasMatchedFolderViewRule ? IconNameEnum.Bookmark_Filled : IconNameEnum.Bookmark_Regular;
		MenuItem root = CreateSubmenuHeader("文件夹视图规则", icon);
		PopulateFolderViewRuleItems(root.Items, vm);
		return root;
	}

	private static void PopulateFolderViewRuleItems(ItemCollection items, MainWindowViewModel vm) {
		bool rulesEnabled = AppSettingsService.Instance.Model.EnableFolderViewRules;
		bool isThisPc = vm.CurrentLocation.Kind == LocationKind.ThisPc;

		if (isThisPc) {
			_ = items.Add(CreateActionItem(
				"设为“此电脑”默认",
				"Ctrl+Shift+V",
				IconNameEnum.CheckmarkCircle_Regular,
				vm.SaveCurrentViewAsGlobalDefault,
				isPrimaryAction: true
			));
			MenuItem thisPcRevertItem = CreateActionItem(
				"还原默认视图",
				null,
				IconNameEnum.ArrowCounterclockwise_Regular,
				vm.RevertCurrentFolderViewToProfile
			);
			thisPcRevertItem.IsEnabled = vm.ActiveTab?.HasAdHocViewTweaks == true;
			_ = items.Add(thisPcRevertItem);
			_ = items.Add(new Separator());
			_ = items.Add(CreateActionItem(
				"管理视图规则...",
				null,
				IconNameEnum.Options_Regular,
				() => vm.ShowSettingsAtCategory(Dialogs.SettingsCategoryKeys.FolderViews)
			));
			return;
		}

		_ = items.Add(CreateActionItem(
			"自动匹配视图规则",
			null,
			rulesEnabled ? IconNameEnum.Checkmark_Regular : null,
			vm.ToggleFolderViewRulesMasterSwitch
		));

		_ = items.Add(new Separator());
		_ = items.Add(CreateActionItem(
			vm.HasMatchedFolderViewRule ? "更新视图规则" : "保存视图规则",
			"Ctrl+Shift+V",
			IconNameEnum.Save_Regular,
			vm.SaveCurrentViewAsFolderRule,
			isPrimaryAction: true
		));
		_ = items.Add(CreateActionItem(
			"编辑视图规则...",
			null,
			IconNameEnum.Edit_Regular,
			vm.PromptEditCurrentFolderViewRule
		));

		MenuItem revertItem = CreateActionItem(
			"还原默认视图",
			null,
			IconNameEnum.ArrowCounterclockwise_Regular,
			vm.RevertCurrentFolderViewToProfile
		);
		revertItem.IsEnabled = vm.ActiveTab?.HasAdHocViewTweaks == true;
		_ = items.Add(revertItem);

		if (vm.HasMatchedFolderViewRule) {
			_ = items.Add(CreateActionItem(
				"包含子文件夹",
				null,
				vm.MatchedRuleIncludeSubfolders ? IconNameEnum.Checkmark_Regular : null,
				vm.ToggleMatchedRuleIncludeSubfolders
			));
			_ = items.Add(CreateActionItem(
				"自动记住本目录调整",
				null,
				vm.MatchedRuleAutoSaveChanges ? IconNameEnum.Checkmark_Regular : null,
				vm.ToggleMatchedRuleAutoSaveChanges
			));
			_ = items.Add(CreateActionItem(
				$"移除规则“{vm.ActiveTab?.MatchedFolderViewRuleTitle}”",
				null,
				IconNameEnum.Delete_Regular,
				vm.RemoveCurrentMatchedFolderRule
			));
		}

		_ = items.Add(new Separator());
		_ = items.Add(CreateActionItem(
			isThisPc ? "设为“此电脑”默认" : "设为全局默认",
			null,
			IconNameEnum.CheckmarkCircle_Regular,
			vm.SaveCurrentViewAsGlobalDefault
		));
		_ = items.Add(CreateActionItem(
			"管理视图规则...",
			null,
			IconNameEnum.Options_Regular,
			() => vm.ShowSettingsAtCategory(Dialogs.SettingsCategoryKeys.FolderViews)
		));
	}

	private static MenuItem BuildSortBySubmenu(MainWindowViewModel vm) {
		MenuItem root = CreateSubmenuHeader("排序方式", IconNameEnum.ArrowSort_Regular);
		FileSortOptions currentSort = vm.SortOptions;
		bool isThisPc = vm.CurrentLocation.Kind == LocationKind.ThisPc;

		void AddSortColItem(string label, FileSortColumn col) {
			IconNameEnum? check = currentSort.Column == col ? IconNameEnum.Checkmark_Regular : null;
			_ = root.Items.Add(CreateActionItem(label, null, check, () => vm.SetExplicitSort(col, currentSort.Ascending)));
		}

		if (isThisPc) {
			AddSortColItem("盘符", FileSortColumn.Name);
			AddSortColItem("文件系统", FileSortColumn.Type);
			AddSortColItem("总大小", FileSortColumn.Size);
			AddSortColItem("可用空间", FileSortColumn.DriveFreeSpace);
		} else if (vm.CurrentLocation.Kind == LocationKind.RecycleBin) {
			AddSortColItem("名称", FileSortColumn.Name);
			AddSortColItem("原位置", FileSortColumn.ParentPath);
			AddSortColItem("删除日期", FileSortColumn.ModifiedTime);
			AddSortColItem("大小", FileSortColumn.Size);
			AddSortColItem("类型", FileSortColumn.Type);
		} else {
			AddSortColItem("名称", FileSortColumn.Name);
			if (vm.IsShowingSearchResults || vm.IsBranchViewActive) {
				AddSortColItem("路径", FileSortColumn.ParentPath);
			}
			AddSortColItem("类型", FileSortColumn.Type);
			AddSortColItem("大小", FileSortColumn.Size);
			AddSortColItem("修改日期", FileSortColumn.ModifiedTime);
			AddSortColItem("创建日期", FileSortColumn.CreatedTime);
			if (vm.ColumnLayout.IsColumnVisible(DetailsColumnKind.ImageDimensions)) {
				AddSortColItem("尺寸 / 比例", FileSortColumn.ImageDimensions);
			}
			if (vm.ColumnLayout.IsColumnVisible(DetailsColumnKind.MediaInfo)) {
				AddSortColItem("时长 / 码率", FileSortColumn.MediaDuration);
			}
			if (vm.ColumnLayout.IsColumnVisible(DetailsColumnKind.FileVersion)) {
				AddSortColItem("文件版本", FileSortColumn.FileVersion);
			}
			if (vm.ColumnLayout.IsColumnVisible(DetailsColumnKind.FileHash)) {
				AddSortColItem(DetailsColumnLayout.FormatHashColumnHeader(AppSettingsService.Instance.Model.PreferredHashAlgorithm), FileSortColumn.FileHash);
			}
		}

		(string ascLabel, string descLabel) = currentSort.Column switch {
			FileSortColumn.Size or FileSortColumn.DriveFreeSpace or FileSortColumn.ImageDimensions or FileSortColumn.MediaDuration
				=> ("升序 从小到大", "降序 从大到小"),
			FileSortColumn.ModifiedTime or FileSortColumn.CreatedTime
				=> ("升序 从旧到新", "降序 从新到旧"),
			_ => isThisPc ? ("升序 C 到 Z", "降序 Z 到 C") : ("升序 A 到 Z", "降序 Z 到 A"),
		};

		_ = root.Items.Add(new Separator());
		_ = root.Items.Add(CreateActionItem(
			ascLabel,
			null,
			currentSort.Ascending ? IconNameEnum.Checkmark_Regular : IconNameEnum.ArrowSortUp_Regular,
			() => vm.SetExplicitSort(currentSort.Column, ascending: true)
		));
		_ = root.Items.Add(CreateActionItem(
			descLabel,
			null,
			!currentSort.Ascending ? IconNameEnum.Checkmark_Regular : IconNameEnum.ArrowSortDown_Regular,
			() => vm.SetExplicitSort(currentSort.Column, ascending: false)
		));

		return root;
	}

	private static string? GetShortcutGesture(string actionId) {
		string text = KeyboardShortcutService.Instance.GetPrimaryDisplayText(actionId);
		return string.IsNullOrEmpty(text) ? null : text;
	}

	private static ContextMenu CreateBasePopupMenu(UIElement placementTarget) => new() {
		PlacementTarget = placementTarget,
		Placement = PlacementMode.MousePoint,
	};

	private static MenuItem CreateSubmenuHeader(string title, IconNameEnum? icon) => new() {
		Header = new TextBlock {
			Text = title,
			FontSize = 12.0,
		},
		Icon = icon is IconNameEnum ic ? new IconView { Icon = ic, FontSize = 16.0 } : null,
	};

	private static MenuItem CreateActionItem(
		string title,
		string? gesture,
		IconNameEnum? icon,
		Action onClick,
		bool isPrimaryAction = false,
		bool isDestructiveAction = false,
		bool recognizeAccessKey = false
	) {
		System.Windows.Media.Brush? dangerBrush = isDestructiveAction
			? Application.Current?.TryFindResource("Brush.Danger") as System.Windows.Media.Brush
			: null;
		object headerContent;
		if (recognizeAccessKey) {
			AccessText accessText = new() {
				Text = title,
				FontSize = 12.0,
				FontWeight = isPrimaryAction ? FontWeights.SemiBold : FontWeights.Normal,
			};
			if (dangerBrush is not null) {
				accessText.Foreground = dangerBrush;
			}
			headerContent = accessText;
		} else {
			TextBlock headerText = new() {
				Text = title,
				FontSize = 12.0,
				FontWeight = isPrimaryAction ? FontWeights.SemiBold : FontWeights.Normal,
			};
			if (dangerBrush is not null) {
				headerText.Foreground = dangerBrush;
			}
			headerContent = headerText;
		}
		IconView? iconView = icon is IconNameEnum ic
			? new IconView { Icon = ic, FontSize = 16.0 }
			: null;
		if (iconView is not null && dangerBrush is not null) {
			iconView.Foreground = dangerBrush;
		}
		MenuItem item = new() {
			Header = headerContent,
			InputGestureText = gesture ?? string.Empty,
			Icon = iconView,
		};
		item.Click += (_, _) => onClick();
		return item;
	}
}
