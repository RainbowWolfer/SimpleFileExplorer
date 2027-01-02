using RW.Icons;
using SimpleFileExplorer.Strings;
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
			AppStrings.Shortcut_Title_TabNew,
			GetShortcutGesture(ShortcutActionIds.TabNew),
			IconNameEnum.Add_Regular,
			() => vm.NewTabCommand.Execute(null)
		));
		MenuItem restoreClosedItem = CreateActionItem(
			AppStrings.Shortcut_Title_TabRestoreClosed,
			GetShortcutGesture(ShortcutActionIds.TabRestoreClosed),
			IconNameEnum.ArrowCounterclockwise_Regular,
			() => _ = vm.RestoreLastClosedTab()
		);
		restoreClosedItem.IsEnabled = vm.CanRestoreClosedTab;
		if (vm.NextClosedTabTitle is { Length: > 0 } lastClosed) {
			restoreClosedItem.ToolTip = LocalizationManager.FormatText(AppStrings.Tab_Tooltip_RestoreNamedFormat, lastClosed);
		}
		_ = menu.Items.Add(restoreClosedItem);
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.Ctx_Tab_Duplicate,
			GetShortcutGesture(ShortcutActionIds.TabDuplicate),
			IconNameEnum.Copy_Regular,
			() => vm.DuplicateTab(tab)
		));

		// ② 状态、视图与窗口移动
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateActionItem(
			tab.IsLocked ? AppStrings.Ctx_Tab_Unlock : AppStrings.Ctx_Tab_Lock,
			GetShortcutGesture(ShortcutActionIds.TabToggleLock),
			tab.IsLocked ? IconNameEnum.LockOpen_Regular : IconNameEnum.LockClosed_Regular,
			() => vm.ToggleTabLock(tab)
		));
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.Ctx_Tab_RenameAlias,
			GetShortcutGesture(ShortcutActionIds.TabRenameAlias),
			IconNameEnum.Rename_Regular,
			() => vm.PromptRenameTabAlias(tab)
		));
		if (tab.HasCustomTitle) {
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Ctx_Tab_ResetName,
				null,
				IconNameEnum.ArrowUndo_Regular,
				() => vm.ClearTabAlias(tab)
			));
		}
		MenuItem branchToggleItem = CreateActionItem(
			tab.IsBranchViewActive ? AppStrings.Ctx_Tab_ExitBranch : AppStrings.Ctx_Tab_EnterBranch,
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
					AppStrings.Shortcut_Title_ToolsOpenGitWorkbench,
					GetShortcutGesture(ShortcutActionIds.ToolsOpenGitWorkbench),
					IconNameEnum.Branch_Regular,
					() => vm.OpenGitWorkbench(resolvedLocalDir)
				));
			}
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Shortcut_Title_NavLocateInTree,
				GetShortcutGesture(ShortcutActionIds.NavLocateInTree),
				IconNameEnum.MyLocation_Regular,
				() => _ = vm.LocateSpecificLocationInTreeAsync(tab.CurrentLocation, tab)
			));
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Toolbar_Tooltip_OpenInExplorer,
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
			AppStrings.Ctx_Tab_Close,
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
		MenuItem sub = CreateSubmenuHeader(AppStrings.Ctx_PluginExtensions, IconNameEnum.AppsAddIn_Regular);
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
		MenuItem sub = CreateSubmenuHeader(AppStrings.Ctx_Tab_MoveAndWindow, IconNameEnum.WindowMultiple_Regular);

		MenuItem moveLeftItem = CreateActionItem(
			AppStrings.Ctx_Tab_MoveLeft,
			GetShortcutGesture(ShortcutActionIds.TabMoveLeft),
			IconNameEnum.ArrowLeft_Regular,
			() => vm.MoveTabByDelta(tab, -1)
		);
		moveLeftItem.IsEnabled = idx > 0;
		_ = sub.Items.Add(moveLeftItem);

		MenuItem moveRightItem = CreateActionItem(
			AppStrings.Ctx_Tab_MoveRight,
			GetShortcutGesture(ShortcutActionIds.TabMoveRight),
			IconNameEnum.ArrowRight_Regular,
			() => vm.MoveTabByDelta(tab, 1)
		);
		moveRightItem.IsEnabled = idx >= 0 && idx < vm.Tabs.Count - 1;
		_ = sub.Items.Add(moveRightItem);

		_ = sub.Items.Add(new Separator());
		if (tab.IsShowingSearchResults && !tab.IsDedicatedSearchTab) {
			_ = sub.Items.Add(CreateActionItem(
				AppStrings.Shortcut_Title_SearchDetachToNewTab,
				GetShortcutGesture(ShortcutActionIds.SearchDetachToNewTab),
				IconNameEnum.TabDesktopNewPage_Regular,
				() => _ = vm.DetachActiveSearchToNewTab()
			));
		}
		_ = sub.Items.Add(CreateActionItem(
			AppStrings.Ctx_Tab_MoveToNewWindow,
			GetShortcutGesture(ShortcutActionIds.TabMoveToNewWindow),
			IconNameEnum.WindowNew_Regular,
			() => vm.MoveTabToNewWindow(tab)
		));
		_ = sub.Items.Add(CreateActionItem(
			AppStrings.Ctx_OpenInNewWindow,
			null,
			IconNameEnum.Open_Regular,
			() => vm.OpenTabInNewWindowCopy(tab)
		));
		_ = sub.Items.Add(new Separator());
		_ = sub.Items.Add(BuildTabAnimationStyleSubmenu(vm));
		return sub;
	}

	private static MenuItem BuildTabBatchCloseSubmenu(MainWindowViewModel vm, ExplorerTabViewModel tab, int idx) {
		MenuItem sub = CreateSubmenuHeader(AppStrings.Ctx_Tab_BatchClose, IconNameEnum.DismissSquareMultiple_Regular);

		MenuItem closeOthers = CreateActionItem(
			AppStrings.Shortcut_Title_TabCloseOthers,
			GetShortcutGesture(ShortcutActionIds.TabCloseOthers),
			null,
			() => vm.CloseOtherTabs(tab)
		);
		closeOthers.IsEnabled = vm.Tabs.Count > 1;
		_ = sub.Items.Add(closeOthers);

		MenuItem closeLeft = CreateActionItem(
			AppStrings.Shortcut_Title_TabCloseLeft,
			GetShortcutGesture(ShortcutActionIds.TabCloseLeft),
			null,
			() => vm.CloseTabsToLeft(tab)
		);
		closeLeft.IsEnabled = idx > 0;
		_ = sub.Items.Add(closeLeft);

		MenuItem closeRight = CreateActionItem(
			AppStrings.Shortcut_Title_TabCloseRight,
			GetShortcutGesture(ShortcutActionIds.TabCloseRight),
			null,
			() => vm.CloseTabsToRight(tab)
		);
		closeRight.IsEnabled = idx >= 0 && idx < vm.Tabs.Count - 1;
		_ = sub.Items.Add(closeRight);

		MenuItem closeDupes = CreateActionItem(
			AppStrings.Ctx_Tab_CloseDuplicates,
			GetShortcutGesture(ShortcutActionIds.TabCloseDuplicates),
			null,
			() => _ = vm.CloseDuplicatePathTabs()
		);
		closeDupes.IsEnabled = vm.Tabs.Count > 1;
		_ = sub.Items.Add(closeDupes);

		_ = sub.Items.Add(new Separator());
		_ = sub.Items.Add(CreateActionItem(
			AppStrings.Ctx_Tab_CloseAllUnlocked,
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
		string openTitle = isSingle ? AppStrings.Ctx_Open : LocalizationManager.FormatText(AppStrings.Ctx_OpenNamedFormat, primary.Name);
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
					AppStrings.Ctx_QuickLook,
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
				AppStrings.Ctx_OpenInNewTab,
				null,
				IconNameEnum.TabDesktopNewPage_Regular,
				() => _ = vm.OpenEntryInNewTab(primary, archLoc, activate: true)
			));
			RouteItem(
				ContextMenuItemKeys.OpenSearchTab,
				() => CreateActionItem(
					AppStrings.Toolbar_Tooltip_NewSearchTab.Replace(" (Ctrl+Alt+F)", string.Empty),
					null,
					IconNameEnum.Search_Regular,
					() => _ = vm.OpenNewDedicatedSearchTabAsync(archLoc)
				),
				topOpenItems,
				moreOpenItems
			);

			MenuItem extractSub = CreateSubmenuHeader(AppStrings.Ctx_Extract, IconNameEnum.FolderArrowRight_Regular);
			_ = extractSub.Items.Add(CreateActionItem(
				AppStrings.Banner_Archive_ExtractSiblingEllipsis,
				null,
				IconNameEnum.FolderArrowRight_Regular,
				() => _ = vm.PromptAndExtractArchiveToSiblingAsync(primary.FullPath),
				isPrimaryAction: true
			));
			_ = extractSub.Items.Add(CreateActionItem(
				AppStrings.Menu_Archive_ExtractToEllipsis,
				null,
				IconNameEnum.ArchiveArrowBack_Regular,
				() => _ = vm.ExtractArchiveToChosenFolderAsync(primary.FullPath)
			));
			topOpenItems.Add(extractSub);

			RouteItem(
				ContextMenuItemKeys.OpenArchiveExternally,
				() => CreateActionItem(
					AppStrings.Ctx_OpenExternalApp,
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
				isSingle ? AppStrings.Menu_Archive_ExtractToEllipsis : LocalizationManager.FormatText(AppStrings.Menu_Archive_ExtractSelectedFormat, selected.Count.ToString("N0")),
				null,
				IconNameEnum.FolderArrowRight_Regular,
				() => _ = vm.ExtractSelectedArchiveEntriesAsync(explicitDestinationDirectory: null)
			));
			string? hostParent = Path.GetDirectoryName(tab.CurrentLocation.Path);
			if (!string.IsNullOrEmpty(hostParent)) {
				topOpenItems.Add(CreateActionItem(
					AppStrings.Menu_Archive_ExtractToContainingDir,
					null,
					IconNameEnum.FolderOpen_Regular,
					() => _ = vm.ExtractSelectedArchiveEntriesAsync(hostParent)
				));
			}
			topEditItems.Add(CreateActionItem(
				AppStrings.Common_Copy,
				GetShortcutGesture(ShortcutActionIds.FileCopy),
				IconNameEnum.Copy_Regular,
				vm.CopySelectionToClipboard
			));
		}

		if (isInMtp && primary.Kind != FileEntryKind.Drive) {
			topOpenItems.Add(CreateActionItem(
				isSingle ? AppStrings.Ctx_Mtp_CopyToLocalEllipsis : LocalizationManager.FormatText(AppStrings.Ctx_Mtp_CopySelectedToLocalFormat, selected.Count.ToString("N0")),
				null,
				IconNameEnum.FolderArrowRight_Regular,
				() => _ = vm.CopySelectedMtpEntriesToChosenFolderAsync()
			));
			topEditItems.Add(CreateActionItem(
				AppStrings.Common_Copy,
				GetShortcutGesture(ShortcutActionIds.FileCopy),
				IconNameEnum.Copy_Regular,
				vm.CopySelectionToClipboard
			));
			if (isSingle) {
				topEditItems.Add(CreateActionItem(
					AppStrings.Shortcut_Title_FileRename,
					GetShortcutGesture(ShortcutActionIds.FileRename),
					IconNameEnum.Rename_Regular,
					vm.RequestRenameSelectedEntry
				));
			}
			topDeleteItems.Add(CreateActionItem(
				AppStrings.Ctx_DeletePermanentEllipsis,
				GetShortcutGesture(ShortcutActionIds.FileDelete),
				IconNameEnum.Delete_Regular,
				() => _ = vm.DeleteSelectionAsync(permanent: true),
				isDestructiveAction: true
			));
		}

		if (tab.IsShowingSearchResults && !string.IsNullOrWhiteSpace(primary.FullPath)) {
			topOpenItems.Add(CreateActionItem(
				AppStrings.Ctx_OpenContainingFolder,
				null,
				IconNameEnum.FolderOpen_Regular,
				() => vm.OpenContainingFolderAndSelect(primary, inNewTab: false)
			));
			topOpenItems.Add(CreateActionItem(
				AppStrings.Ctx_OpenContainingFolderNewTab,
				null,
				IconNameEnum.TabDesktopNewPage_Regular,
				() => vm.OpenContainingFolderAndSelect(primary, inNewTab: true)
			));
		}

		if (isSingle && isPrimaryDirLike) {
			ExplorerLocation targetLoc = primary.ToLocation();
			topOpenItems.Add(CreateActionItem(
				AppStrings.Ctx_OpenInNewTab,
				GetShortcutGesture(ShortcutActionIds.FileOpenInNewTab) ?? "Ctrl+Enter",
				IconNameEnum.TabDesktopNewPage_Regular,
				() => _ = vm.OpenEntryInNewTab(primary, targetLoc, activate: true)
			));
			RouteItem(
				ContextMenuItemKeys.OpenSearchTab,
				() => CreateActionItem(
					AppStrings.Toolbar_Tooltip_NewSearchTab.Replace(" (Ctrl+Alt+F)", string.Empty),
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
					AppStrings.Ctx_OpenInNewWindow,
					null,
					IconNameEnum.WindowNew_Regular,
					() => vm.OpenEntryInNewWindow(primary, targetLoc)
				),
				topOpenItems,
				moreOpenItems
			);
		} else if (isSingle && !isPrimaryDirLike && !isInArchive && !isInMtp && !string.IsNullOrEmpty(primary.FullPath)) {
			topOpenItems.Add(CreateActionItem(
				AppStrings.Shortcut_Title_FileOpenWith,
				GetShortcutGesture(ShortcutActionIds.FileOpenWith),
				IconNameEnum.AppsList_Regular,
				() => vm.ShowOpenWithForPath(primary.FullPath)
			));
		}

		// ② 剪贴板编辑与重命名
		if (canMutateSelected) {
			topEditItems.Add(CreateActionItem(AppStrings.Common_Cut, GetShortcutGesture(ShortcutActionIds.FileCut), IconNameEnum.Cut_Regular, vm.CutSelectionToClipboard));
			topEditItems.Add(CreateActionItem(AppStrings.Common_Copy, GetShortcutGesture(ShortcutActionIds.FileCopy), IconNameEnum.Copy_Regular, vm.CopySelectionToClipboard));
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
						AppStrings.Ctx_PasteIntoFolder,
						null,
						IconNameEnum.ClipboardPaste_Regular,
						() => _ = vm.PasteFilesIntoTargetDirectoryAsync(primary.FullPath)
					));
				}
			}

			if (isSingle) {
				topEditItems.Add(CreateActionItem(AppStrings.Shortcut_Title_FileRename, GetShortcutGesture(ShortcutActionIds.FileRename), IconNameEnum.Rename_Regular, vm.RequestRenameSelectedEntry));
			}

			if (!isSingle || !isPrimarySupportedArchive) {
				RouteItem(
					ContextMenuItemKeys.CompressToZip,
					() => CreateActionItem(
						AppStrings.Ctx_CompressZipEllipsis,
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
						AppStrings.Shortcut_Title_ToolsOpenGitWorkbench,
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
						AppStrings.Menu_Git_FileHistory,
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
				AppStrings.Shortcut_Title_FileDelete,
				GetShortcutGesture(ShortcutActionIds.FileDelete),
				IconNameEnum.Delete_Regular,
				() => _ = vm.DeleteSelectionAsync(permanent: false)
			));
		}

		if (isSingle && primary.Kind == FileEntryKind.Drive && primary.DriveKind == DriveKind.Network) {
			topDeleteItems.Add(CreateActionItem(
				AppStrings.Ctx_DisconnectThisDrive,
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
					AppStrings.Shortcut_Title_NavLocateInTree,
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
					AppStrings.Toolbar_Tooltip_OpenInExplorer,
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
				AppStrings.Ctx_PropertiesAccessKey,
				GetShortcutGesture(ShortcutActionIds.FileProperties),
				IconNameEnum.Info_Regular,
				() => vm.ShowPropertiesForPaths(allSelectedPaths),
				recognizeAccessKey: true
			));
			topSystemItems.Add(CreateActionItem(
				AppStrings.Ctx_SystemMenuEllipsis,
				AppStrings.Ctx_ShiftRightClick,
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
			MenuItem moreSub = CreateSubmenuHeader(AppStrings.Ctx_MoreActions, IconNameEnum.MoreHorizontal_Regular);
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
				AppStrings.Ctx_RestoreAllItems,
				null,
				IconNameEnum.DeleteArrowBack_Regular,
				() => _ = vm.RestoreAllRecycleBinItemsAsync(),
				isPrimaryAction: true
			);
			restoreAllItem.IsEnabled = hasAnyInTab;
			topRecycleItems.Add(restoreAllItem);

			MenuItem emptyItem = CreateActionItem(
				AppStrings.Banner_RecycleBin_EmptyEllipsis,
				null,
				IconNameEnum.Delete_Regular,
				() => _ = vm.EmptyRecycleBinWithConfirmAsync(),
				isDestructiveAction: true
			);
			emptyItem.IsEnabled = hasAnyInTab || RecycleBinService.Instance.QuerySummary().HasItems;
			topRecycleItems.Add(emptyItem);
		}

		// ① 刷新与剪贴板/新建
		topActionItems.Add(CreateActionItem(AppStrings.Common_Refresh, GetShortcutGesture(ShortcutActionIds.NavRefresh), IconNameEnum.ArrowClockwise_Regular, () => vm.RefreshCommand.Execute(null)));
		if (vm.CurrentLocation.IsArchiveLocation || (vm.CurrentLocation.Kind == LocationKind.LocalPath && !string.IsNullOrWhiteSpace(vm.CurrentLocation.Path))) {
			RouteItem(
				ContextMenuItemKeys.OpenSearchTab,
				() => CreateActionItem(
					AppStrings.Toolbar_Tooltip_NewSearchTab.Replace(" (Ctrl+Alt+F)", string.Empty),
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
				ClipboardPayloadKind.ArchiveEntries => AppStrings.Ctx_PasteAndExtract,
				ClipboardPayloadKind.FileDrop when clip.IsMoveEffect => AppStrings.Ctx_PasteAndMove,
				ClipboardPayloadKind.ImageBitmap => AppStrings.Ctx_PasteImageAsPng,
				ClipboardPayloadKind.PlainTextContent => AppStrings.Ctx_PasteTextAsTxt,
				_ => AppStrings.Common_Paste,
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
					? LocalizationManager.FormatText(AppStrings.Ctx_UndoNamedFormat, uDesc)
					: AppStrings.Common_Undo;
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
					? LocalizationManager.FormatText(AppStrings.Ctx_RedoNamedFormat, rDesc)
					: AppStrings.Common_Redo;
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
				AppStrings.Ctx_Mtp_PasteUpload,
				GetShortcutGesture(ShortcutActionIds.FilePaste),
				IconNameEnum.ClipboardPaste_Regular,
				() => _ = vm.PasteOrSmartJumpFromClipboardAsync()
			);
			pasteMtpItem.IsEnabled = canUploadFiles;
			topActionItems.Add(pasteMtpItem);
			topActionItems.Add(CreateActionItem(
				AppStrings.Shortcut_Title_FileNewFolder,
				GetShortcutGesture(ShortcutActionIds.FileNewFolder),
				IconNameEnum.FolderAdd_Regular,
				() => _ = vm.CreateNewFolderInCurrentTabAsync()
			));
		}

		// 压缩包内部背景动作
		if (vm.CurrentLocation.IsArchiveLocation) {
			string archFile = vm.CurrentLocation.Path;
			topArchiveItems.Add(CreateActionItem(
				AppStrings.Banner_Archive_ExtractSiblingEllipsis,
				null,
				IconNameEnum.FolderArrowRight_Regular,
				() => _ = vm.PromptAndExtractArchiveToSiblingAsync(archFile)
			));
			topArchiveItems.Add(CreateActionItem(
				AppStrings.Menu_Archive_ExtractToEllipsis,
				null,
				IconNameEnum.ArchiveArrowBack_Regular,
				() => _ = vm.ExtractAllArchiveEntriesToChosenFolderAsync()
			));
			topArchiveItems.Add(CreateActionItem(
				AppStrings.Banner_Exit,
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
				AppStrings.Ctx_GenerateAllThumbnails,
				null,
				IconNameEnum.Image_Regular,
				vm.GenerateAllThumbnailsInActiveTab
			));
		} else if (vm.IsWaterfallView) {
			topViewItems.Add(BuildWaterfallOptionsSubmenu(vm));
			topViewItems.Add(CreateActionItem(
				AppStrings.Ctx_GenerateAllThumbnails,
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
				AppStrings.Menu_ShowHiddenItems,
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
						AppStrings.Shortcut_Title_ToolsOpenGitWorkbench,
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
					AppStrings.Shortcut_Title_NavLocateInTree,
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
					AppStrings.Toolbar_Tooltip_OpenInExplorer,
					GetShortcutGesture(ShortcutActionIds.FileRevealInExplorer),
					IconNameEnum.FileExplorer,
					() => vm.RevealPathInSystemExplorer(localDir, selectTarget: false)
				),
				topSystemItems,
				moreLocateItems
			);
			topSystemItems.Add(CreateActionItem(
				AppStrings.Ctx_PropertiesAccessKey,
				GetShortcutGesture(ShortcutActionIds.FileProperties),
				IconNameEnum.Info_Regular,
				() => vm.ShowPropertiesForPath(localDir),
				recognizeAccessKey: true
			));
			topSystemItems.Add(CreateActionItem(
				AppStrings.Ctx_SystemMenuEllipsis,
				AppStrings.Ctx_ShiftRightClick,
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
					MenuItem nonLocalAnalysis = CreateSubmenuHeader(AppStrings.Toolbar_Tooltip_AnalysisDiagnostics, IconNameEnum.DataPie_Regular);
					_ = nonLocalAnalysis.Items.Add(CreateActionItem(
						AppStrings.Ctx_CalcFolderSizes,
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
			MenuItem moreSub = CreateSubmenuHeader(AppStrings.Ctx_MoreActions, IconNameEnum.MoreHorizontal_Regular);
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
				AppStrings.Ctx_Open,
				null,
				isArchiveRoot ? IconNameEnum.FolderZip_Regular : IconNameEnum.FolderOpen_Regular,
				() => _ = vm.NavigateActiveTabAsync(location, recordHistory: true, syncTree: true),
				isPrimaryAction: true
			));
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Ctx_OpenInNewTab,
				AppStrings.Ctx_MiddleClick,
				IconNameEnum.TabDesktopNewPage_Regular,
				() => _ = vm.OpenNewTab(location, activate: true)
			));
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Toolbar_Tooltip_NewSearchTab.Replace(" (Ctrl+Alt+F)", string.Empty),
				null,
				IconNameEnum.Search_Regular,
				() => _ = vm.OpenNewDedicatedSearchTabAsync(location)
			));
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Ctx_OpenInNewWindow,
				null,
				IconNameEnum.WindowNew_Regular,
				() => _ = Services.ExplorerWindowManager.Instance.CreateAndShowWindow(location.AddressText)
			));

			if (archiveFileExists) {
				MenuItem extractSub = CreateSubmenuHeader(AppStrings.Ctx_Extract, IconNameEnum.FolderArrowRight_Regular);
				if (isArchiveRoot) {
					_ = extractSub.Items.Add(CreateActionItem(
						AppStrings.Banner_Archive_ExtractSiblingEllipsis,
						null,
						IconNameEnum.FolderArrowRight_Regular,
						() => _ = vm.PromptAndExtractArchiveToSiblingAsync(archiveFilePath),
						isPrimaryAction: true
					));
					_ = extractSub.Items.Add(CreateActionItem(
						AppStrings.Menu_Archive_ExtractToEllipsis,
						null,
						IconNameEnum.ArchiveArrowBack_Regular,
						() => _ = vm.ExtractArchiveToChosenFolderAsync(archiveFilePath)
					));
				} else {
					if (hostDirExists && hostDir is not null) {
						_ = extractSub.Items.Add(CreateActionItem(
							AppStrings.Menu_Archive_ExtractDirToSibling,
							null,
							IconNameEnum.FolderArrowRight_Regular,
							() => _ = vm.ExtractArchiveInnerSubtreeAsync(archiveFilePath, innerRel, hostDir),
							isPrimaryAction: true
						));
					}
					_ = extractSub.Items.Add(CreateActionItem(
						AppStrings.Menu_Archive_ExtractDirToEllipsis,
						null,
						IconNameEnum.ArchiveArrowBack_Regular,
						() => _ = vm.ExtractArchiveInnerSubtreeAsync(archiveFilePath, innerRel, explicitDestinationDirectory: null)
					));
					_ = extractSub.Items.Add(new Separator());
					_ = extractSub.Items.Add(CreateActionItem(
						AppStrings.Menu_Archive_ExtractFullToSibling,
						null,
						IconNameEnum.FolderZip_Regular,
						() => _ = vm.PromptAndExtractArchiveToSiblingAsync(archiveFilePath)
					));
					_ = extractSub.Items.Add(CreateActionItem(
						AppStrings.Menu_Archive_ExtractFullToEllipsis,
						null,
						IconNameEnum.FolderOpen_Regular,
						() => _ = vm.ExtractArchiveToChosenFolderAsync(archiveFilePath)
					));
				}
				_ = menu.Items.Add(extractSub);

				if (isArchiveRoot) {
					_ = menu.Items.Add(CreateActionItem(
						AppStrings.Ctx_OpenExternalApp,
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
					AppStrings.Shortcut_Title_NavLocateInTree,
					GetShortcutGesture(ShortcutActionIds.NavLocateInTree),
					IconNameEnum.MyLocation_Regular,
					() => _ = vm.LocateSpecificLocationInTreeAsync(location)
				));
				_ = menu.Items.Add(CreateActionItem(
					AppStrings.Toolbar_Tooltip_OpenInExplorer,
					null,
					IconNameEnum.FileExplorer,
					() => vm.RevealPathInSystemExplorer(archiveFilePath, selectTarget: true)
				));
				_ = menu.Items.Add(CreateActionItem(
					AppStrings.Ctx_PropertiesAccessKey,
					null,
					IconNameEnum.Info_Regular,
					() => vm.ShowPropertiesForPath(archiveFilePath),
					recognizeAccessKey: true
				));
				if (isArchiveRoot && uiDispatcher is not null && screenPixelPoint is { } archivePt) {
					_ = menu.Items.Add(CreateActionItem(
						AppStrings.Ctx_SystemMenuEllipsis,
						AppStrings.Ctx_ShiftRightClick,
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
			AppStrings.Ctx_Open,
			null,
			IconNameEnum.FolderOpen_Regular,
			() => _ = vm.NavigateActiveTabAsync(location, recordHistory: true, syncTree: true),
			isPrimaryAction: true
		));
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.Ctx_OpenInNewTab,
			AppStrings.Ctx_MiddleClick,
			IconNameEnum.TabDesktopNewPage_Regular,
			() => _ = vm.OpenNewTab(location, activate: true)
		));
		if (localExists) {
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Toolbar_Tooltip_NewSearchTab.Replace(" (Ctrl+Alt+F)", string.Empty),
				null,
				IconNameEnum.Search_Regular,
				() => _ = vm.OpenNewDedicatedSearchTabAsync(location)
			));
		}
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.Ctx_OpenInNewWindow,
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
				AppStrings.Shortcut_Title_NavLocateInTree,
				GetShortcutGesture(ShortcutActionIds.NavLocateInTree),
				IconNameEnum.MyLocation_Regular,
				() => _ = vm.LocateSpecificLocationInTreeAsync(location)
			));
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Toolbar_Tooltip_OpenInExplorer,
				null,
				IconNameEnum.FileExplorer,
				() => vm.RevealPathInSystemExplorer(location.Path, selectTarget: false)
			));
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Ctx_PropertiesAccessKey,
				null,
				IconNameEnum.Info_Regular,
				() => vm.ShowPropertiesForPath(location.Path),
				recognizeAccessKey: true
			));
			if (uiDispatcher is not null && screenPixelPoint is { } localPt) {
				_ = menu.Items.Add(CreateActionItem(
					AppStrings.Ctx_SystemMenuEllipsis,
					AppStrings.Ctx_ShiftRightClick,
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
				AppStrings.Toolbar_Tooltip_OpenInExplorer,
				null,
				IconNameEnum.FileExplorer,
				() => vm.OpenLocationInSystemExplorer(location)
			));
			if (uiDispatcher is not null
				&& screenPixelPoint is { } virtualPt
				&& ShellIntegrationService.TryResolveNativeShellMenuTarget(location, isFolderBackground: false, out string virtualShellTarget)) {
				_ = menu.Items.Add(CreateActionItem(
					AppStrings.Ctx_SystemMenuEllipsis,
					AppStrings.Ctx_ShiftRightClick,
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
				AppStrings.Ctx_OpenContainingFolder,
				null,
				IconNameEnum.FolderOpen_Regular,
				() => _ = vm.NavigateActiveTabAsync(groupLocation, recordHistory: true, syncTree: true),
				isPrimaryAction: true
			));
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Ctx_OpenInNewTab,
				AppStrings.Ctx_MiddleClick,
				IconNameEnum.TabDesktopNewPage_Regular,
				() => _ = vm.OpenNewTab(groupLocation, activate: true)
			));
			if (isLocalExistingDirectory) {
				_ = menu.Items.Add(CreateActionItem(
					AppStrings.Toolbar_Tooltip_NewSearchTab.Replace(" (Ctrl+Alt+F)", string.Empty),
					null,
					IconNameEnum.Search_Regular,
					() => _ = vm.OpenNewDedicatedSearchTabAsync(groupLocation)
				));
			}
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Ctx_OpenInNewWindow,
				null,
				IconNameEnum.WindowNew_Regular,
				() => _ = Services.ExplorerWindowManager.Instance.CreateAndShowWindow(groupLocation.AddressText)
			));
			_ = menu.Items.Add(new Separator());
		}

		// ② 分组选择与折叠
		MenuItem selectAllInGroupItem = CreateActionItem(
			LocalizationManager.FormatText(AppStrings.GroupHeader_SelectAllInGroupFormat, section.Count.ToString("N0")),
			null,
			IconNameEnum.Checkmark_Regular,
			() => selectionModel?.SelectContiguousGroup(section.StartIndex, section.Count, appendOrToggle: false),
			isPrimaryAction: !canNavigate
		);
		selectAllInGroupItem.IsEnabled = selectionModel is not null && section.Count > 0;
		_ = menu.Items.Add(selectAllInGroupItem);
		_ = menu.Items.Add(CreateActionItem(
			section.IsCollapsed ? AppStrings.GroupHeader_ExpandGroup : AppStrings.GroupHeader_CollapseGroup,
			null,
			section.IsCollapsed ? IconNameEnum.ChevronDown_Regular : IconNameEnum.ChevronRight_Regular,
			() => vm.ToggleGroupCollapsed(section.Key)
		));
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.GroupHeader_ExpandAllGroups,
			null,
			null,
			() => vm.SetAllGroupsCollapsed(false)
		));
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.GroupHeader_CollapseAllGroups,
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
					LocalizationManager.FormatText(AppStrings.Ctx_CopyAllGroupPathsFormat, section.Count.ToString("N0")),
					null,
					IconNameEnum.CopySelect_Regular,
					() => vm.CopyGroupEntriesPathsToClipboard(entries, section.StartIndex, section.Count)
				));
			}
			_ = menu.Items.Add(copySubmenu);
		} else {
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Ctx_CopyGroupTitle,
				null,
				IconNameEnum.Copy_Regular,
				() => vm.CopyRawTextToClipboardWithFeedback(section.Title, AppStrings.Ctx_CopiedGroupTitle)
			));
			if (entries is not null && section.Count > 0) {
				_ = menu.Items.Add(CreateActionItem(
					LocalizationManager.FormatText(AppStrings.Ctx_CopyAllGroupPathsFormat, section.Count.ToString("N0")),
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
				AppStrings.Shortcut_Title_NavLocateInTree,
				GetShortcutGesture(ShortcutActionIds.NavLocateInTree),
				IconNameEnum.MyLocation_Regular,
				() => _ = vm.LocateSpecificLocationInTreeAsync(groupLocation)
			));
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Toolbar_Tooltip_OpenInExplorer,
				null,
				IconNameEnum.FileExplorer,
				() => vm.RevealPathInSystemExplorer(dirPath, selectTarget: false)
			));
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Ctx_PropertiesAccessKey,
				null,
				IconNameEnum.Info_Regular,
				() => vm.ShowPropertiesForPath(dirPath),
				recognizeAccessKey: true
			));
			if (uiDispatcher is not null) {
				Point screenPt = request.ScreenPixelPoint;
				_ = menu.Items.Add(CreateActionItem(
					AppStrings.Ctx_SystemMenuEllipsis,
					AppStrings.Ctx_ShiftRightClick,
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
		MenuItem root = CreateSubmenuHeader(AppStrings.Toolbar_Tooltip_CopyPath, IconNameEnum.Copy_Regular);
		string displayFull = location.AddressText;
		string leafName = Path.GetFileName(innerRel.Replace('/', '\\'));

		_ = root.Items.Add(CreateActionItem(
			AppStrings.AddressBar_Menu_CopyFullPath,
			null,
			IconNameEnum.Copy_Regular,
			() => vm.CopyRawTextToClipboardWithFeedback(displayFull, AppStrings.Ctx_CopiedFullPath),
			isPrimaryAction: true
		));
		_ = root.Items.Add(CreateActionItem(
			AppStrings.Ctx_CopyArchiveInnerPath,
			null,
			null,
			() => vm.CopyRawTextToClipboardWithFeedback(innerRel, AppStrings.Ctx_CopiedArchiveInnerPath)
		));
		if (!string.IsNullOrEmpty(leafName)) {
			_ = root.Items.Add(CreateActionItem(
				AppStrings.Ctx_CopyName,
				null,
				null,
				() => vm.CopyRawTextToClipboardWithFeedback(leafName, AppStrings.Ctx_CopiedName)
			));
		}
		_ = root.Items.Add(new Separator());
		_ = root.Items.Add(CreateActionItem(
			AppStrings.Ctx_CopyArchivePath,
			null,
			null,
			() => vm.CopyRawTextToClipboardWithFeedback(archiveFilePath, AppStrings.Ctx_CopiedArchivePath)
		));
		if (!string.IsNullOrEmpty(hostDir)) {
			_ = root.Items.Add(CreateActionItem(
				AppStrings.Ctx_CopyContainingDir,
				null,
				null,
				() => vm.CopyRawTextToClipboardWithFeedback(hostDir, AppStrings.Ctx_CopiedContainingDir)
			));
		}
		return root;
	}

	internal static MenuItem BuildThisPcDisplayOptionsSubmenu(MainWindowViewModel vm) {
		AppSettingsModel s = AppSettingsService.Instance.Model;
		MenuItem sub = CreateSubmenuHeader(AppStrings.Ctx_ThisPc_DisplayOptions, IconNameEnum.Desktop_Regular);

		_ = sub.Items.Add(CreateActionItem(
			AppStrings.Ctx_ThisPc_ShowSystemFolders,
			null,
			s.ThisPcShowSystemFoldersInView ? IconNameEnum.Checkmark_Regular : null,
			() => vm.ToggleThisPcDisplayOption(m => m.ThisPcShowSystemFoldersInView = !m.ThisPcShowSystemFoldersInView, reloadEntries: true)
		));
		_ = sub.Items.Add(CreateActionItem(
			AppStrings.Ctx_ThisPc_SkipNetworkSpace,
			null,
			s.ThisPcSkipNetworkDriveSpaceProbe ? IconNameEnum.Checkmark_Regular : null,
			() => vm.ToggleThisPcDisplayOption(m => m.ThisPcSkipNetworkDriveSpaceProbe = !m.ThisPcSkipNetworkDriveSpaceProbe, reloadEntries: true)
		));
		_ = sub.Items.Add(new Separator());
		_ = sub.Items.Add(CreateActionItem(
			AppStrings.Ctx_ThisPc_LargeTilesLayout,
			null,
			s.ThisPcLargeTilesMode ? IconNameEnum.Checkmark_Regular : null,
			() => vm.ToggleThisPcDisplayOption(m => m.ThisPcLargeTilesMode = !m.ThisPcLargeTilesMode, reloadEntries: false)
		));
		_ = sub.Items.Add(CreateActionItem(
			AppStrings.Ctx_ThisPc_ShowVolumeSerial,
			null,
			s.ThisPcShowVolumeSerial ? IconNameEnum.Checkmark_Regular : null,
			() => vm.ToggleThisPcDisplayOption(m => m.ThisPcShowVolumeSerial = !m.ThisPcShowVolumeSerial, reloadEntries: false)
		));
		_ = sub.Items.Add(CreateActionItem(
			AppStrings.Ctx_ThisPc_ShowUsedPercent,
			null,
			s.ThisPcShowUsedPercentage ? IconNameEnum.Checkmark_Regular : null,
			() => vm.ToggleThisPcDisplayOption(m => m.ThisPcShowUsedPercentage = !m.ThisPcShowUsedPercentage, reloadEntries: false)
		));
		_ = sub.Items.Add(CreateActionItem(
			AppStrings.Ctx_ThisPc_ShowClusterSize,
			null,
			s.ThisPcShowClusterSize ? IconNameEnum.Checkmark_Regular : null,
			() => vm.ToggleThisPcDisplayOption(m => m.ThisPcShowClusterSize = !m.ThisPcShowClusterSize, reloadEntries: false)
		));
		_ = sub.Items.Add(new Separator());
		_ = sub.Items.Add(CreateActionItem(
			AppStrings.Ctx_ThisPc_ShowTotalCapacityInStatusBar,
			null,
			s.ThisPcShowTotalStorageInStatusBar ? IconNameEnum.Checkmark_Regular : null,
			() => vm.ToggleThisPcDisplayOption(m => m.ThisPcShowTotalStorageInStatusBar = !m.ThisPcShowTotalStorageInStatusBar, reloadEntries: false)
		));

		return sub;
	}

	private static MenuItem BuildSelectionSubmenu(MainWindowViewModel vm) {
		MenuItem sub = CreateSubmenuHeader(AppStrings.Toolbar_Tooltip_Selection, IconNameEnum.SelectAllOn_Regular);
		bool hasItems = vm.CurrentEntries.Length > 0;

		MenuItem selectAllItem = CreateActionItem(
			AppStrings.Common_SelectAll,
			GetShortcutGesture(ShortcutActionIds.FileSelectAll),
			IconNameEnum.SelectAllOn_Regular,
			vm.ActiveSelectionModel.SelectAll
		);
		selectAllItem.IsEnabled = hasItems;
		_ = sub.Items.Add(selectAllItem);

		MenuItem invertItem = CreateActionItem(
			AppStrings.Shortcut_Title_FileInvertSelection,
			GetShortcutGesture(ShortcutActionIds.FileInvertSelection),
			IconNameEnum.SelectAllOff_Regular,
			vm.InvertSelectionInActiveTab
		);
		invertItem.IsEnabled = hasItems;
		_ = sub.Items.Add(invertItem);

		_ = sub.Items.Add(new Separator());
		MenuItem sameExtItem = CreateActionItem(
			AppStrings.Shortcut_Title_FileSelectSameExtension,
			GetShortcutGesture(ShortcutActionIds.FileSelectSameExtension),
			IconNameEnum.DocumentMultiple_Regular,
			() => _ = vm.SelectSameExtensionInActiveTab()
		);
		sameExtItem.IsEnabled = hasItems && vm.ActiveSelectionModel.FocusedIndex >= 0;
		_ = sub.Items.Add(sameExtItem);

		MenuItem patternItem = CreateActionItem(
			AppStrings.Shortcut_Title_FileSelectByPattern,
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
