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
internal static partial class ExplorerContextMenuBuilder {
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

	private static List<MenuItem> BuildPluginCommandMenuItems(
		SimpleFileExplorer.PluginSdk.PluginCommandPlacement placement,
		SimpleFileExplorer.PluginSdk.PluginCommandContext context
	) {
		IReadOnlyList<PluginMenuCommandDescriptor> cmds = PluginManagerService.Instance.GetCommandsForPlacement(placement, context);
		if (cmds.Count == 0) {
			return [];
		}
		if (cmds.Count <= 2) {
			List<MenuItem> items = new(cmds.Count);
			foreach (PluginMenuCommandDescriptor cmd in cmds) {
				PluginMenuCommandDescriptor captured = cmd;
				items.Add(CreateActionItem(
					captured.Title,
					null,
					IconNameEnum.AppsAddIn_Regular,
					() => _ = captured.ExecuteAsync(context)
				));
			}
			return items;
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
		return [sub];
	}

	private static void AppendPluginCommandsForPlacement(
		ItemCollection targetItems,
		SimpleFileExplorer.PluginSdk.PluginCommandPlacement placement,
		SimpleFileExplorer.PluginSdk.PluginCommandContext context
	) {
		foreach (MenuItem item in BuildPluginCommandMenuItems(placement, context)) {
			_ = targetItems.Add(item);
		}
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
		bool isInMtp = tab.CurrentLocation.IsMtpLocation && !tab.CurrentLocation.IsMtpDeviceRoot;
		bool isPrimarySupportedArchive = !isInArchive && !isInMtp && !isPrimaryDirLike && ArchiveFileSystemProvider.IsSupportedArchiveFile(primary.FullPath);
		bool isVirtualQuickAccess = tab.CurrentLocation.Kind == LocationKind.QuickAccess;
		bool canMutateSelected = tab.CurrentLocation.Kind == LocationKind.LocalPath && primary.Kind != FileEntryKind.Drive;
		AppSettingsModel settings = AppSettingsService.Instance.Model;

		List<object> topOpenItems = [];
		List<object> topEditItems = [];
		List<object> topToolItems = [];
		List<object> topDeleteItems = [];
		List<object> topSystemItems = [];

		List<object> moreOpenItems = [];
		List<object> moreEditItems = [];
		List<object> moreToolItems = [];
		List<object> moreLocateItems = [];

		void RouteItem(string key, Func<MenuItem?> factory, List<object> topList, List<object> moreList) {
			ContextMenuItemPlacement placement = settings.GetItemContextMenuPlacement(key);
			if (placement == ContextMenuItemPlacement.Hidden) {
				return;
			}
			MenuItem? built = factory();
			if (built is null) {
				return;
			}
			if (placement == ContextMenuItemPlacement.TopLevel) {
				topList.Add(built);
			} else {
				moreList.Add(built);
			}
		}

		// ① 打开与导航
		string openTitle = isSingle ? "打开" : $"打开“{primary.Name}”";
		IconNameEnum openIcon = isPrimarySupportedArchive
			? IconNameEnum.FolderZip_Regular
			: (isPrimaryDirLike ? IconNameEnum.FolderOpen_Regular : IconNameEnum.Open_Regular);
		topOpenItems.Add(CreateActionItem(
			openTitle,
			"Enter",
			openIcon,
			() => vm.ActivateItem(primary),
			isPrimaryAction: true
		));

		if (isSingle && primary.Kind != FileEntryKind.Drive) {
			RouteItem(
				ContextMenuItemKeys.QuickLook,
				() => CreateActionItem(
					"快速预览",
					GetShortcutGesture(ShortcutActionIds.PreviewQuickLook),
					IconNameEnum.Eye_Regular,
					vm.RequestQuickLookToggle
				),
				topOpenItems,
				moreOpenItems
			);
		}

		if (isSingle && isPrimarySupportedArchive) {
			ExplorerLocation archLoc = ExplorerLocation.CreateArchive(primary.FullPath);
			topOpenItems.Add(CreateActionItem(
				"在新标签页中打开",
				null,
				IconNameEnum.TabDesktopNewPage_Regular,
				() => _ = vm.OpenEntryInNewTab(primary, archLoc, activate: true)
			));
			RouteItem(
				ContextMenuItemKeys.OpenSearchTab,
				() => CreateActionItem(
					"在此新建搜索标签页",
					null,
					IconNameEnum.Search_Regular,
					() => _ = vm.OpenNewDedicatedSearchTabAsync(archLoc)
				),
				topOpenItems,
				moreOpenItems
			);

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
			topOpenItems.Add(extractSub);

			RouteItem(
				ContextMenuItemKeys.OpenArchiveExternally,
				() => CreateActionItem(
					"外部程序打开",
					null,
					IconNameEnum.Open_Regular,
					() => vm.OpenEntryExternallyFromActiveTab(primary)
				),
				topOpenItems,
				moreOpenItems
			);
		}

		if (isInArchive) {
			topOpenItems.Add(CreateActionItem(
				isSingle ? "解压到..." : $"解压所选 {selected.Count:N0} 项...",
				null,
				IconNameEnum.FolderArrowRight_Regular,
				() => _ = vm.ExtractSelectedArchiveEntriesAsync(explicitDestinationDirectory: null)
			));
			string? hostParent = Path.GetDirectoryName(tab.CurrentLocation.Path);
			if (!string.IsNullOrEmpty(hostParent)) {
				topOpenItems.Add(CreateActionItem(
					"解压到所在目录",
					null,
					IconNameEnum.FolderOpen_Regular,
					() => _ = vm.ExtractSelectedArchiveEntriesAsync(hostParent)
				));
			}
			topEditItems.Add(CreateActionItem(
				"复制",
				GetShortcutGesture(ShortcutActionIds.FileCopy),
				IconNameEnum.Copy_Regular,
				vm.CopySelectionToClipboard
			));
		}

		if (isInMtp && primary.Kind != FileEntryKind.Drive) {
			topOpenItems.Add(CreateActionItem(
				isSingle ? "复制到本地文件夹..." : $"复制所选 {selected.Count:N0} 项到本地...",
				null,
				IconNameEnum.FolderArrowRight_Regular,
				() => _ = vm.CopySelectedMtpEntriesToChosenFolderAsync()
			));
			topEditItems.Add(CreateActionItem(
				"复制",
				GetShortcutGesture(ShortcutActionIds.FileCopy),
				IconNameEnum.Copy_Regular,
				vm.CopySelectionToClipboard
			));
			if (isSingle) {
				topEditItems.Add(CreateActionItem(
					"重命名",
					GetShortcutGesture(ShortcutActionIds.FileRename),
					IconNameEnum.Rename_Regular,
					vm.RequestRenameSelectedEntry
				));
			}
			topDeleteItems.Add(CreateActionItem(
				"永久删除...",
				GetShortcutGesture(ShortcutActionIds.FileDelete),
				IconNameEnum.Delete_Regular,
				() => _ = vm.DeleteSelectionAsync(permanent: true),
				isDestructiveAction: true
			));
		}

		if (tab.IsShowingSearchResults && !string.IsNullOrWhiteSpace(primary.FullPath)) {
			topOpenItems.Add(CreateActionItem(
				"打开所在文件夹",
				null,
				IconNameEnum.FolderOpen_Regular,
				() => vm.OpenContainingFolderAndSelect(primary, inNewTab: false)
			));
			topOpenItems.Add(CreateActionItem(
				"在新标签页打开所在文件夹",
				null,
				IconNameEnum.TabDesktopNewPage_Regular,
				() => vm.OpenContainingFolderAndSelect(primary, inNewTab: true)
			));
		}

		if (isSingle && isPrimaryDirLike) {
			ExplorerLocation targetLoc = primary.ToLocation();
			topOpenItems.Add(CreateActionItem(
				"在新标签页中打开",
				GetShortcutGesture(ShortcutActionIds.FileOpenInNewTab) ?? "Ctrl+Enter",
				IconNameEnum.TabDesktopNewPage_Regular,
				() => _ = vm.OpenEntryInNewTab(primary, targetLoc, activate: true)
			));
			RouteItem(
				ContextMenuItemKeys.OpenSearchTab,
				() => CreateActionItem(
					"在此新建搜索标签页",
					null,
					IconNameEnum.Search_Regular,
					() => _ = vm.OpenNewDedicatedSearchTabAsync(targetLoc)
				),
				topOpenItems,
				moreOpenItems
			);
			RouteItem(
				ContextMenuItemKeys.OpenInNewWindow,
				() => CreateActionItem(
					"在新窗口中打开",
					null,
					IconNameEnum.WindowNew_Regular,
					() => vm.OpenEntryInNewWindow(primary, targetLoc)
				),
				topOpenItems,
				moreOpenItems
			);
		} else if (isSingle && !isPrimaryDirLike && !isInArchive && !isInMtp && !string.IsNullOrEmpty(primary.FullPath)) {
			topOpenItems.Add(CreateActionItem(
				"打开方式...",
				GetShortcutGesture(ShortcutActionIds.FileOpenWith),
				IconNameEnum.AppsList_Regular,
				() => vm.ShowOpenWithForPath(primary.FullPath)
			));
		}

		// ② 剪贴板编辑与重命名
		if (canMutateSelected) {
			topEditItems.Add(CreateActionItem("剪切", GetShortcutGesture(ShortcutActionIds.FileCut), IconNameEnum.Cut_Regular, vm.CutSelectionToClipboard));
			topEditItems.Add(CreateActionItem("复制", GetShortcutGesture(ShortcutActionIds.FileCopy), IconNameEnum.Copy_Regular, vm.CopySelectionToClipboard));
			string? excludeDir = tab.CurrentLocation.Kind == LocationKind.LocalPath && !tab.CurrentLocation.IsArchiveLocation
				? tab.CurrentLocation.Path
				: null;
			RouteItem(
				ContextMenuItemKeys.CopyTo,
				() => BuildTransferTargetSubmenu(vm, isMove: false, excludeDirectory: excludeDir),
				topEditItems,
				moreEditItems
			);
			RouteItem(
				ContextMenuItemKeys.MoveTo,
				() => BuildTransferTargetSubmenu(vm, isMove: true, excludeDirectory: excludeDir),
				topEditItems,
				moreEditItems
			);

			if (isSingle && primary.Kind == FileEntryKind.Directory) {
				ClipboardInspectionResult clip = ExplorerClipboardService.Instance.InspectClipboard();
				bool canPasteIntoFolder = (clip.Kind == ClipboardPayloadKind.FileDrop && clip.FilePaths.Count > 0)
					|| (clip.Kind == ClipboardPayloadKind.ArchiveEntries && clip.ArchivePayload is not null);
				if (canPasteIntoFolder) {
					topEditItems.Add(CreateActionItem(
						"粘贴到此文件夹",
						null,
						IconNameEnum.ClipboardPaste_Regular,
						() => _ = vm.PasteFilesIntoTargetDirectoryAsync(primary.FullPath)
					));
				}
			}

			if (isSingle) {
				topEditItems.Add(CreateActionItem("重命名", GetShortcutGesture(ShortcutActionIds.FileRename), IconNameEnum.Rename_Regular, vm.RequestRenameSelectedEntry));
			}

			if (!isSingle || !isPrimarySupportedArchive) {
				RouteItem(
					ContextMenuItemKeys.CompressToZip,
					() => CreateActionItem(
						"压缩为 .zip...",
						null,
						IconNameEnum.FolderZip_Regular,
						() => _ = vm.PromptAndCompressSelectionToZipAsync()
					),
					topEditItems,
					moreEditItems
				);
			}
		}

		// ③ 终端、固定、复制路径、分析诊断、插件与「更多操作」
		string? terminalDir = isInArchive
			? null
			: (isPrimaryDirLike ? primary.FullPath : Path.GetDirectoryName(primary.FullPath));
		bool hasRealTerminalDir = !string.IsNullOrEmpty(terminalDir) && Directory.Exists(terminalDir);

		if (hasRealTerminalDir && terminalDir is not null) {
			RouteItem(
				ContextMenuItemKeys.OpenTerminal,
				() => BuildTerminalSubmenu(vm, terminalDir),
				topToolItems,
				moreToolItems
			);
			if (isSingle && isPrimaryDirLike && !isInArchive
				&& GitStatusService.Instance.TryDiscoverRepositoryFast(primary.FullPath, out _, out _, out _)) {
				RouteItem(
					ContextMenuItemKeys.GitActions,
					() => CreateActionItem(
						"打开 Git 工作台",
						GetShortcutGesture(ShortcutActionIds.ToolsOpenGitWorkbench),
						IconNameEnum.Branch_Regular,
						() => vm.OpenGitWorkbench(primary.FullPath)
					),
					topToolItems,
					moreToolItems
				);
			} else if (isSingle && !isPrimaryDirLike && !isInArchive && primary.Kind == FileEntryKind.File && vm.HasGitRepository) {
				RouteItem(
					ContextMenuItemKeys.GitActions,
					() => CreateActionItem(
						"查看 Git 文件历史",
						null,
						IconNameEnum.History_Regular,
						() => vm.OpenGitWorkbench(primary.FullPath, filterSingleFile: true)
					),
					topToolItems,
					moreToolItems
				);
			}
			if (isSingle && isPrimaryDirLike && !QuickAccessService.IsProtectedRecycleBinPath(primary.FullPath)) {
				RouteItem(
					ContextMenuItemKeys.PinToQuickAccess,
					() => BuildQuickAccessPinItem(
						vm,
						primary.FullPath,
						(isVirtualQuickAccess || primary.Kind == FileEntryKind.Drive) ? primary.Name : null
					),
					topToolItems,
					moreToolItems
				);
			}
		}
		RouteItem(
			ContextMenuItemKeys.CopyPath,
			() => BuildCopyPathSubmenu(vm, selected),
			topToolItems,
			moreToolItems
		);
		RouteItem(
			ContextMenuItemKeys.AnalysisAndDiagnostics,
			() => {
				MenuItem sub = BuildSelectionAnalysisSubmenu(vm, selected, primary, isSingle, isPrimaryDirLike, canMutateSelected, hasRealTerminalDir ? terminalDir : null);
				return sub.Items.Count > 0 ? sub : null;
			},
			topToolItems,
			moreToolItems
		);

		ContextMenuItemPlacement pluginPlacement = settings.GetItemContextMenuPlacement(ContextMenuItemKeys.PluginCommands);
		if (pluginPlacement != ContextMenuItemPlacement.Hidden) {
			List<MenuItem> pluginItems = BuildPluginCommandMenuItems(
				SimpleFileExplorer.PluginSdk.PluginCommandPlacement.ContextMenuItems,
				vm.BuildPluginCommandContext(selected)
			);
			List<object> pluginDest = pluginPlacement == ContextMenuItemPlacement.TopLevel ? topToolItems : moreToolItems;
			foreach (MenuItem pluginItem in pluginItems) {
				pluginDest.Add(pluginItem);
			}
		}

		// ④ 移至回收站（独立隔离垫底，不放永久删除防误触）
		if (canMutateSelected) {
			topDeleteItems.Add(CreateActionItem(
				"移至回收站",
				GetShortcutGesture(ShortcutActionIds.FileDelete),
				IconNameEnum.Delete_Regular,
				() => _ = vm.DeleteSelectionAsync(permanent: false)
			));
		}

		if (isSingle && primary.Kind == FileEntryKind.Drive && primary.DriveKind == DriveKind.Network) {
			topDeleteItems.Add(CreateActionItem(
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
			RouteItem(
				ContextMenuItemKeys.LocateInTree,
				() => CreateActionItem(
					"在目录树中定位",
					GetShortcutGesture(ShortcutActionIds.NavLocateInTree),
					IconNameEnum.MyLocation_Regular,
					() => _ = vm.LocateSelectedOrCurrentInTreeAsync()
				),
				topSystemItems,
				moreLocateItems
			);
			RouteItem(
				ContextMenuItemKeys.RevealInExplorer,
				() => CreateActionItem(
					"在资源管理器中打开",
					GetShortcutGesture(ShortcutActionIds.FileRevealInExplorer),
					IconNameEnum.FileExplorer,
					() => {
						if (allSelectedPaths.Count > 1) {
							vm.RevealPathsInSystemExplorer(allSelectedPaths);
						} else {
							vm.RevealPathInSystemExplorer(primary.FullPath, selectTarget: primary.Kind != FileEntryKind.Drive);
						}
					}
				),
				topSystemItems,
				moreLocateItems
			);
			topSystemItems.Add(CreateActionItem(
				"属性(_R)",
				GetShortcutGesture(ShortcutActionIds.FileProperties),
				IconNameEnum.Info_Regular,
				() => vm.ShowPropertiesForPaths(allSelectedPaths),
				recognizeAccessKey: true
			));
			topSystemItems.Add(CreateActionItem(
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

		// 若有折叠项，收拢为单一「更多操作」子菜单并按语义分段
		if (moreOpenItems.Count > 0 || moreEditItems.Count > 0 || moreToolItems.Count > 0 || moreLocateItems.Count > 0) {
			MenuItem moreSub = CreateSubmenuHeader("更多操作", IconNameEnum.MoreHorizontal_Regular);
			AppendGroupedMenuSections(moreSub.Items, moreOpenItems, moreEditItems, moreToolItems, moreLocateItems);
			topToolItems.Add(moreSub);
		}

		AppendGroupedMenuSections(menu.Items, topOpenItems, topEditItems, topToolItems, topDeleteItems, topSystemItems);
		return menu;
	}

	private static void AppendGroupedMenuSections(ItemCollection target, params List<object>[] sections) {
		bool addedAny = false;
		for (int i = 0; i < sections.Length; i++) {
			List<object> sec = sections[i];
			if (sec.Count == 0) {
				continue;
			}
			if (addedAny) {
				_ = target.Add(new Separator());
			}
			for (int j = 0; j < sec.Count; j++) {
				_ = target.Add(sec[j]);
			}
			addedAny = true;
		}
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
		AppSettingsModel settings = AppSettingsService.Instance.Model;

		List<object> topRecycleItems = [];
		List<object> topActionItems = [];
		List<object> topArchiveItems = [];
		List<object> topViewItems = [];
		List<object> topToolItems = [];
		List<object> topSystemItems = [];

		List<object> moreOpenItems = [];
		List<object> moreViewItems = [];
		List<object> moreToolItems = [];
		List<object> moreLocateItems = [];

		void RouteItem(string key, Func<MenuItem?> factory, List<object> topList, List<object> moreList) {
			ContextMenuItemPlacement placement = settings.GetItemContextMenuPlacement(key);
			if (placement == ContextMenuItemPlacement.Hidden) {
				return;
			}
			MenuItem? built = factory();
			if (built is null) {
				return;
			}
			if (placement == ContextMenuItemPlacement.TopLevel) {
				topList.Add(built);
			} else {
				moreList.Add(built);
			}
		}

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
			topRecycleItems.Add(restoreAllItem);

			MenuItem emptyItem = CreateActionItem(
				"清空回收站...",
				null,
				IconNameEnum.Delete_Regular,
				() => _ = vm.EmptyRecycleBinWithConfirmAsync(),
				isDestructiveAction: true
			);
			emptyItem.IsEnabled = hasAnyInTab || RecycleBinService.Instance.QuerySummary().HasItems;
			topRecycleItems.Add(emptyItem);
		}

		// ① 刷新与剪贴板/新建
		topActionItems.Add(CreateActionItem("刷新", GetShortcutGesture(ShortcutActionIds.NavRefresh), IconNameEnum.ArrowClockwise_Regular, () => vm.RefreshCommand.Execute(null)));
		if (vm.CurrentLocation.IsArchiveLocation || (vm.CurrentLocation.Kind == LocationKind.LocalPath && !string.IsNullOrWhiteSpace(vm.CurrentLocation.Path))) {
			RouteItem(
				ContextMenuItemKeys.OpenSearchTab,
				() => CreateActionItem(
					"在此新建搜索标签页",
					GetShortcutGesture(ShortcutActionIds.SearchNewTab),
					IconNameEnum.Search_Regular,
					() => _ = vm.OpenNewDedicatedSearchTabAsync(vm.CurrentLocation)
				),
				topActionItems,
				moreOpenItems
			);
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
				GetShortcutGesture(ShortcutActionIds.FilePaste),
				pasteIcon,
				() => _ = vm.PasteOrSmartJumpFromClipboardAsync()
			);
			pasteItem.IsEnabled = canPasteFiles || canPasteArchive || canPasteDirect;
			topActionItems.Add(pasteItem);

			if (vm.CanUndoFileOperation) {
				string undoTitle = FileOperationService.Instance.NextUndoDescription is string uDesc && uDesc.Length > 0
					? $"撤销 {uDesc}"
					: "撤销";
				topActionItems.Add(CreateActionItem(
					undoTitle,
					GetShortcutGesture(ShortcutActionIds.FileUndo),
					IconNameEnum.ArrowUndo_Regular,
					() => _ = vm.UndoLastFileOperationAsync(),
					maxHeaderWidth: 240.0
				));
			}
			if (vm.CanRedoFileOperation) {
				string redoTitle = FileOperationService.Instance.NextRedoDescription is string rDesc && rDesc.Length > 0
					? $"重做 {rDesc}"
					: "重做";
				topActionItems.Add(CreateActionItem(
					redoTitle,
					GetShortcutGesture(ShortcutActionIds.FileRedo),
					IconNameEnum.ArrowRedo_Regular,
					() => _ = vm.RedoLastFileOperationAsync(),
					maxHeaderWidth: 240.0
				));
			}

			topActionItems.Add(BuildNewItemSubmenu(vm));
		} else if (vm.IsCurrentLocationWritableMtp) {
			ClipboardInspectionResult clip = ExplorerClipboardService.Instance.InspectClipboard();
			bool canUploadFiles = clip.Kind == ClipboardPayloadKind.FileDrop && clip.FilePaths.Count > 0;
			MenuItem pasteMtpItem = CreateActionItem(
				"粘贴上传到此设备",
				GetShortcutGesture(ShortcutActionIds.FilePaste),
				IconNameEnum.ClipboardPaste_Regular,
				() => _ = vm.PasteOrSmartJumpFromClipboardAsync()
			);
			pasteMtpItem.IsEnabled = canUploadFiles;
			topActionItems.Add(pasteMtpItem);
			topActionItems.Add(CreateActionItem(
				"新建文件夹",
				GetShortcutGesture(ShortcutActionIds.FileNewFolder),
				IconNameEnum.FolderAdd_Regular,
				() => _ = vm.CreateNewFolderInCurrentTabAsync()
			));
		}

		// 压缩包内部背景动作
		if (vm.CurrentLocation.IsArchiveLocation) {
			string archFile = vm.CurrentLocation.Path;
			topArchiveItems.Add(CreateActionItem(
				"解压到同级...",
				null,
				IconNameEnum.FolderArrowRight_Regular,
				() => _ = vm.PromptAndExtractArchiveToSiblingAsync(archFile)
			));
			topArchiveItems.Add(CreateActionItem(
				"解压到...",
				null,
				IconNameEnum.ArchiveArrowBack_Regular,
				() => _ = vm.ExtractAllArchiveEntriesToChosenFolderAsync()
			));
			topArchiveItems.Add(CreateActionItem(
				"退出",
				null,
				IconNameEnum.ArrowExit_Regular,
				vm.ExitCurrentArchiveToHostDirectory
			));
		}

		// ② 视图、排序、分组与可配置扩展项
		topViewItems.Add(BuildViewModeSubmenu(vm));
		if (vm.IsThumbnailsView) {
			topViewItems.Add(BuildThumbnailStretchSubmenu(vm));
			topViewItems.Add(CreateActionItem(
				"生成全部缩略图",
				null,
				IconNameEnum.Image_Regular,
				vm.GenerateAllThumbnailsInActiveTab
			));
		} else if (vm.IsWaterfallView) {
			topViewItems.Add(BuildWaterfallOptionsSubmenu(vm));
			topViewItems.Add(CreateActionItem(
				"生成全部缩略图",
				null,
				IconNameEnum.Image_Regular,
				vm.GenerateAllThumbnailsInActiveTab
			));
		}
		topViewItems.Add(BuildSortBySubmenu(vm));
		topViewItems.Add(BuildGroupBySubmenu(vm));
		RouteItem(
			ContextMenuItemKeys.BlankSelection,
			() => BuildSelectionSubmenu(vm),
			topViewItems,
			moreViewItems
		);
		RouteItem(
			ContextMenuItemKeys.BlankFolderViewRules,
			() => BuildFolderViewRulesSubmenu(vm),
			topViewItems,
			moreViewItems
		);
		RouteItem(
			ContextMenuItemKeys.BlankToggleHidden,
			() => CreateActionItem(
				"显示隐藏项目",
				GetShortcutGesture(ShortcutActionIds.ToolsToggleHidden),
				vm.ShowHiddenItems ? IconNameEnum.Checkmark_Regular : IconNameEnum.Eye_Regular,
				() => vm.ToggleHiddenItemsCommand.Execute(null)
			),
			topViewItems,
			moreViewItems
		);

		// ③ 终端、固定、复制路径、分析诊断、插件与「更多操作」
		if (isLocalDir && localDir is not null) {
			RouteItem(
				ContextMenuItemKeys.OpenTerminal,
				() => BuildTerminalSubmenu(vm, localDir),
				topToolItems,
				moreToolItems
			);
			if (vm.HasGitRepository) {
				RouteItem(
					ContextMenuItemKeys.GitActions,
					() => CreateActionItem(
						"打开 Git 工作台",
						GetShortcutGesture(ShortcutActionIds.ToolsOpenGitWorkbench),
						IconNameEnum.Branch_Regular,
						() => vm.OpenGitWorkbench(localDir)
					),
					topToolItems,
					moreToolItems
				);
			}
			if (!QuickAccessService.IsProtectedRecycleBinPath(localDir)) {
				RouteItem(
					ContextMenuItemKeys.PinToQuickAccess,
					() => BuildQuickAccessPinItem(vm, localDir),
					topToolItems,
					moreToolItems
				);
			}
			RouteItem(
				ContextMenuItemKeys.CopyPath,
				() => BuildSinglePathCopySubmenu(vm, localDir, isDirectoryLike: true),
				topToolItems,
				moreToolItems
			);
			RouteItem(
				ContextMenuItemKeys.AnalysisAndDiagnostics,
				() => BuildDirectoryAnalysisSubmenu(vm, localDir, includeAllTabFolderSizes: true, includeLockCheck: false),
				topToolItems,
				moreToolItems
			);

			ContextMenuItemPlacement pluginPlacement = settings.GetItemContextMenuPlacement(ContextMenuItemKeys.PluginCommands);
			if (pluginPlacement != ContextMenuItemPlacement.Hidden) {
				List<MenuItem> pluginItems = BuildPluginCommandMenuItems(
					SimpleFileExplorer.PluginSdk.PluginCommandPlacement.ContextMenuDirectoryBackground,
					vm.BuildPluginCommandContext([])
				);
				List<object> pluginDest = pluginPlacement == ContextMenuItemPlacement.TopLevel ? topToolItems : moreToolItems;
				foreach (MenuItem pluginItem in pluginItems) {
					pluginDest.Add(pluginItem);
				}
			}

			// ④ 系统定位、属性与 Win32 系统菜单
			RouteItem(
				ContextMenuItemKeys.LocateInTree,
				() => CreateActionItem(
					"在目录树中定位",
					GetShortcutGesture(ShortcutActionIds.NavLocateInTree),
					IconNameEnum.MyLocation_Regular,
					() => _ = vm.LocateSelectedOrCurrentInTreeAsync()
				),
				topSystemItems,
				moreLocateItems
			);
			RouteItem(
				ContextMenuItemKeys.RevealInExplorer,
				() => CreateActionItem(
					"在资源管理器中打开",
					GetShortcutGesture(ShortcutActionIds.FileRevealInExplorer),
					IconNameEnum.FileExplorer,
					() => vm.RevealPathInSystemExplorer(localDir, selectTarget: false)
				),
				topSystemItems,
				moreLocateItems
			);
			topSystemItems.Add(CreateActionItem(
				"属性(_R)",
				GetShortcutGesture(ShortcutActionIds.FileProperties),
				IconNameEnum.Info_Regular,
				() => vm.ShowPropertiesForPath(localDir),
				recognizeAccessKey: true
			));
			topSystemItems.Add(CreateActionItem(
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
			topViewItems.Add(BuildThisPcDisplayOptionsSubmenu(vm));
			ContextMenu tempNetMenu = new();
			AppendNetworkDriveManagementItems(tempNetMenu.Items, vm);
			List<object> detachedNet = [.. tempNetMenu.Items];
			tempNetMenu.Items.Clear();
			foreach (object netItem in detachedNet) {
				topToolItems.Add(netItem);
			}
		} else {
			RouteItem(
				ContextMenuItemKeys.AnalysisAndDiagnostics,
				() => {
					MenuItem nonLocalAnalysis = CreateSubmenuHeader("分析与诊断", IconNameEnum.DataPie_Regular);
					_ = nonLocalAnalysis.Items.Add(CreateActionItem(
						"计算文件夹大小",
						GetShortcutGesture(ShortcutActionIds.ToolsCalcFolderSizes),
						IconNameEnum.Calculator_Regular,
						() => _ = vm.CalculateAllFolderSizesInActiveTabAsync()
					));
					return nonLocalAnalysis;
				},
				topToolItems,
				moreToolItems
			);
		}

		if (moreOpenItems.Count > 0 || moreViewItems.Count > 0 || moreToolItems.Count > 0 || moreLocateItems.Count > 0) {
			MenuItem moreSub = CreateSubmenuHeader("更多操作", IconNameEnum.MoreHorizontal_Regular);
			AppendGroupedMenuSections(moreSub.Items, moreOpenItems, moreViewItems, moreToolItems, moreLocateItems);
			topToolItems.Add(moreSub);
		}

		AppendGroupedMenuSections(menu.Items, topRecycleItems, topActionItems, topArchiveItems, topViewItems, topToolItems, topSystemItems);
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
			_ = menu.Items.Add(BuildQuickAccessPinItem(vm, location.Path));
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

	internal static MenuItem BuildThisPcDisplayOptionsSubmenu(MainWindowViewModel vm) {
		AppSettingsModel s = AppSettingsService.Instance.Model;
		MenuItem sub = CreateSubmenuHeader("此电脑显示选项", IconNameEnum.Desktop_Regular);

		_ = sub.Items.Add(CreateActionItem(
			"显示系统目录",
			null,
			s.ThisPcShowSystemFoldersInView ? IconNameEnum.Checkmark_Regular : null,
			() => vm.ToggleThisPcDisplayOption(m => m.ThisPcShowSystemFoldersInView = !m.ThisPcShowSystemFoldersInView, reloadEntries: true)
		));
		_ = sub.Items.Add(CreateActionItem(
			"跳过网络盘容量探测",
			null,
			s.ThisPcSkipNetworkDriveSpaceProbe ? IconNameEnum.Checkmark_Regular : null,
			() => vm.ToggleThisPcDisplayOption(m => m.ThisPcSkipNetworkDriveSpaceProbe = !m.ThisPcSkipNetworkDriveSpaceProbe, reloadEntries: true)
		));
		_ = sub.Items.Add(new Separator());
		_ = sub.Items.Add(CreateActionItem(
			"大磁贴卡片布局",
			null,
			s.ThisPcLargeTilesMode ? IconNameEnum.Checkmark_Regular : null,
			() => vm.ToggleThisPcDisplayOption(m => m.ThisPcLargeTilesMode = !m.ThisPcLargeTilesMode, reloadEntries: false)
		));
		_ = sub.Items.Add(CreateActionItem(
			"卡片显示卷序列号",
			null,
			s.ThisPcShowVolumeSerial ? IconNameEnum.Checkmark_Regular : null,
			() => vm.ToggleThisPcDisplayOption(m => m.ThisPcShowVolumeSerial = !m.ThisPcShowVolumeSerial, reloadEntries: false)
		));
		_ = sub.Items.Add(CreateActionItem(
			"卡片显示已用百分比",
			null,
			s.ThisPcShowUsedPercentage ? IconNameEnum.Checkmark_Regular : null,
			() => vm.ToggleThisPcDisplayOption(m => m.ThisPcShowUsedPercentage = !m.ThisPcShowUsedPercentage, reloadEntries: false)
		));
		_ = sub.Items.Add(CreateActionItem(
			"卡片显示簇大小",
			null,
			s.ThisPcShowClusterSize ? IconNameEnum.Checkmark_Regular : null,
			() => vm.ToggleThisPcDisplayOption(m => m.ThisPcShowClusterSize = !m.ThisPcShowClusterSize, reloadEntries: false)
		));
		_ = sub.Items.Add(new Separator());
		_ = sub.Items.Add(CreateActionItem(
			"状态栏汇总本地磁盘容量",
			null,
			s.ThisPcShowTotalStorageInStatusBar ? IconNameEnum.Checkmark_Regular : null,
			() => vm.ToggleThisPcDisplayOption(m => m.ThisPcShowTotalStorageInStatusBar = !m.ThisPcShowTotalStorageInStatusBar, reloadEntries: false)
		));

		return sub;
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
		bool recognizeAccessKey = false,
		double? maxHeaderWidth = null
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
			if (maxHeaderWidth is double maxW && maxW > 0.0) {
				headerText.MaxWidth = maxW;
				headerText.TextTrimming = TextTrimming.CharacterEllipsis;
				headerText.TextWrapping = TextWrapping.NoWrap;
			}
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
		if (maxHeaderWidth is > 0.0) {
			item.ToolTip = title;
		}
		item.Click += (_, _) => onClick();
		return item;
	}
}
