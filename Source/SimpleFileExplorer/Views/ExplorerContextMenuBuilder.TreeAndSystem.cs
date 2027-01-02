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

internal static partial class ExplorerContextMenuBuilder {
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
				AppStrings.TreeMenu_OpenQuickAccess,
				null,
				IconNameEnum.Star_Regular,
				() => {
					vm.TreeController.SelectNode(node, scrollIntoView: false);
					vm.TreeController.TryAutoCollapseAfterNavigation(node);
					_ = vm.NavigateActiveTabAsync(ExplorerLocation.QuickAccess, recordHistory: true, syncTree: false);
				},
				isPrimaryAction: true
			));
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Ctx_OpenInNewTab,
				AppStrings.Ctx_MiddleClick,
				IconNameEnum.TabDesktopNewPage_Regular,
				() => _ = vm.OpenNewTabFromTreeNode(ExplorerLocation.QuickAccess, fromQuickAccessBranch: true)
			));
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Ctx_OpenInNewWindow,
				null,
				IconNameEnum.WindowNew_Regular,
				() => _ = Services.ExplorerWindowManager.Instance.CreateAndShowWindow(ExplorerLocation.QuickAccess.AddressText)
			));
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				node.IsExpanded ? AppStrings.TreeMenu_CollapseQuickAccess : AppStrings.TreeMenu_ExpandQuickAccess,
				null,
				node.IsExpanded ? IconNameEnum.ChevronUp_Regular : IconNameEnum.ChevronDown_Regular,
				() => _ = vm.TreeController.ToggleExpandAsync(node)
			));
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.TreeMenu_CollapseOtherBranches,
				null,
				IconNameEnum.ArrowCollapseAll_Regular,
				() => vm.TreeController.CollapseUnrelatedBranches(node, collapseTargetSelf: false)
			));
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.TreeMenu_TreeSettings,
				null,
				IconNameEnum.Settings_Regular,
				() => vm.ShowSettingsAtCategory(Dialogs.SettingsCategoryKeys.TreeAndList)
			));
			return menu;
		}

		if (node.Kind == FolderTreeNodeKind.RecycleBinRoot) {
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.TreeMenu_OpenRecycleBin,
				null,
				IconNameEnum.BinRecycle_Regular,
				() => {
					vm.TreeController.SelectNode(node, scrollIntoView: false);
					vm.TreeController.TryAutoCollapseAfterNavigation(node);
					_ = vm.NavigateActiveTabAsync(ExplorerLocation.RecycleBin, recordHistory: true, syncTree: false);
				},
				isPrimaryAction: true
			));
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Ctx_OpenInNewTab,
				AppStrings.Ctx_MiddleClick,
				IconNameEnum.TabDesktopNewPage_Regular,
				() => _ = vm.OpenNewTab(ExplorerLocation.RecycleBin, activate: true)
			));
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Ctx_OpenInNewWindow,
				null,
				IconNameEnum.WindowNew_Regular,
				() => _ = Services.ExplorerWindowManager.Instance.CreateAndShowWindow(ExplorerLocation.RecycleBin.AddressText)
			));
			_ = menu.Items.Add(new Separator());
			MenuItem emptyBinItem = CreateActionItem(
				AppStrings.Banner_RecycleBin_EmptyEllipsis,
				null,
				IconNameEnum.Delete_Regular,
				() => _ = vm.EmptyRecycleBinWithConfirmAsync(),
				isDestructiveAction: true
			);
			emptyBinItem.IsEnabled = RecycleBinService.Instance.QuerySummary().HasItems;
			_ = menu.Items.Add(emptyBinItem);
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.TreeMenu_TreeSettings,
				null,
				IconNameEnum.Settings_Regular,
				() => vm.ShowSettingsAtCategory(Dialogs.SettingsCategoryKeys.TreeAndList)
			));
			return menu;
		}

		// ① 导航与展开
		bool isQuickAccessSubtreeNode = FolderTreeController.IsInQuickAccessSubtree(node);
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.Ctx_Open,
			null,
			IconNameEnum.FolderOpen_Regular,
			() => {
				vm.TreeController.SelectNode(node, scrollIntoView: false);
				vm.TreeController.TryAutoCollapseAfterNavigation(node);
				_ = vm.NavigateActiveTabAsync(node.Location, recordHistory: true, syncTree: false);
			},
			isPrimaryAction: true
		));
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.Ctx_OpenInNewTab,
			AppStrings.Ctx_MiddleClick,
			IconNameEnum.TabDesktopNewPage_Regular,
			() => _ = vm.OpenNewTabFromTreeNode(node.Location, isQuickAccessSubtreeNode)
		));
		if (node.Location.Kind == LocationKind.LocalPath && !string.IsNullOrEmpty(node.Location.Path)) {
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Toolbar_Tooltip_NewSearchTab.Replace(" (Ctrl+Alt+F)", string.Empty),
				null,
				IconNameEnum.Search_Regular,
				() => _ = vm.OpenNewDedicatedSearchTabAsync(node.Location)
			));
		}
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.Ctx_OpenInNewWindow,
			null,
			IconNameEnum.WindowNew_Regular,
			() => _ = Services.ExplorerWindowManager.Instance.CreateAndShowWindow(node.Location.AddressText)
		));
		if (isQuickAccessSubtreeNode && node.Location.Kind == LocationKind.LocalPath && !string.IsNullOrEmpty(node.Location.Path)) {
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Shortcut_Title_NavLocateInTree,
				GetShortcutGesture(ShortcutActionIds.NavLocateInTree),
				IconNameEnum.MyLocation_Regular,
				() => _ = vm.LocateSpecificLocationInTreeAsync(node.Location)
			));
		}
		if (node.CanExpand) {
			_ = menu.Items.Add(CreateActionItem(
				node.IsExpanded ? AppStrings.TreeMenu_Collapse : AppStrings.TreeMenu_Expand,
				null,
				node.IsExpanded ? IconNameEnum.ChevronUp_Regular : IconNameEnum.ChevronDown_Regular,
				() => _ = vm.TreeController.ToggleExpandAsync(node)
			));
		}
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.TreeMenu_CollapseOtherBranches,
			null,
			IconNameEnum.ArrowCollapseAll_Regular,
			() => vm.TreeController.CollapseUnrelatedBranches(node, collapseTargetSelf: false)
		));

		if (node.Location.Kind == LocationKind.LocalPath && !string.IsNullOrEmpty(node.Location.Path)) {
			string nodePath = node.Location.Path;
			bool isMutableDirectory = node.Kind == FolderTreeNodeKind.Directory;

			// ② 文件编辑（与列表项肌肉记忆对齐）
			_ = menu.Items.Add(new Separator());
			if (isMutableDirectory) {
				_ = menu.Items.Add(CreateActionItem(
					AppStrings.Common_Cut,
					null,
					IconNameEnum.Cut_Regular,
					() => vm.CutSpecificPathToClipboard(nodePath)
				));
				_ = menu.Items.Add(CreateActionItem(
					AppStrings.Common_Copy,
					null,
					IconNameEnum.Copy_Regular,
					() => vm.CopySpecificPathToClipboard(nodePath)
				));
			}

			ClipboardInspectionResult clip = ExplorerClipboardService.Instance.InspectClipboard();
			bool canPasteIntoNode = (clip.Kind == ClipboardPayloadKind.FileDrop && clip.FilePaths.Count > 0)
				|| (clip.Kind == ClipboardPayloadKind.ArchiveEntries && clip.ArchivePayload is not null);
			MenuItem pasteIntoItem = CreateActionItem(
				AppStrings.Ctx_PasteIntoFolder,
				null,
				IconNameEnum.ClipboardPaste_Regular,
				() => _ = vm.PasteFilesIntoTargetDirectoryAsync(nodePath)
			);
			pasteIntoItem.IsEnabled = canPasteIntoNode;
			_ = menu.Items.Add(pasteIntoItem);

			_ = menu.Items.Add(CreateActionItem(
				AppStrings.TreeMenu_NewSubfolder,
				null,
				IconNameEnum.FolderAdd_Regular,
				() => _ = vm.CreateSubfolderUnderTreeNodeAsync(node)
			));

			if (isMutableDirectory) {
				_ = menu.Items.Add(CreateActionItem(
					AppStrings.TreeMenu_RenameEllipsis,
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
				node.Kind is FolderTreeNodeKind.QuickAccessPin or FolderTreeNodeKind.Drive or FolderTreeNodeKind.SystemSpecialFolder
					? node.Title
					: null
			));
			_ = menu.Items.Add(BuildSinglePathCopySubmenu(vm, nodePath, isDirectoryLike: true));
			_ = menu.Items.Add(BuildDirectoryAnalysisSubmenu(vm, nodePath, includeAllTabFolderSizes: false, includeLockCheck: isMutableDirectory));

			// ④ 移至回收站（垫底隔离，不放永久删除）
			if (isMutableDirectory) {
				_ = menu.Items.Add(new Separator());
				_ = menu.Items.Add(CreateActionItem(
					AppStrings.Shortcut_Title_FileDelete,
					null,
					IconNameEnum.Delete_Regular,
					() => _ = vm.DeleteSpecificPathAsync(nodePath, permanent: false)
				));
			}

			if (node.Kind == FolderTreeNodeKind.Drive
				&& !string.IsNullOrWhiteSpace(LocalFileSystemProvider.TryGetNetworkDriveRemotePath(nodePath))) {
				_ = menu.Items.Add(new Separator());
				_ = menu.Items.Add(CreateActionItem(
					AppStrings.Ctx_DisconnectThisDrive,
					null,
					IconNameEnum.PlugDisconnected_Regular,
					() => _ = vm.DisconnectSpecificNetworkDriveAsync(nodePath),
					isDestructiveAction: true
				));
			}

			// ⑤ 系统定位、属性(R) 与 Win32 系统菜单
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Toolbar_Tooltip_OpenInExplorer,
				null,
				IconNameEnum.FileExplorer,
				() => vm.RevealPathInSystemExplorer(nodePath, selectTarget: false)
			));
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Ctx_PropertiesAccessKey,
				null,
				IconNameEnum.Info_Regular,
				() => vm.ShowPropertiesForPath(nodePath),
				recognizeAccessKey: true
			));
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Ctx_SystemMenuEllipsis,
				AppStrings.Ctx_ShiftRightClick,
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
			isMove ? AppStrings.TreeMenu_MoveTo : AppStrings.TreeMenu_CopyTo,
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
					AppStrings.TreeMenu_TabsGroup,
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
			AppStrings.TreeMenu_ChooseOtherFolder,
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
		MenuItem root = CreateSubmenuHeader(AppStrings.Toolbar_Tooltip_SystemTools, IconNameEnum.Wrench_Regular);
		PopulateSystemToolsItems(root.Items, vm);
		return root;
	}

	private static void PopulateSystemToolsItems(ItemCollection items, MainWindowViewModel vm) {
		AppendNetworkDriveManagementItems(items, vm);
		_ = items.Add(CreateActionItem(
			AppStrings.QuickJump_Cmd_NetworkNeighborhood,
			null,
			IconNameEnum.Globe_Regular,
			vm.OpenNetworkNeighborhood
		));

		_ = items.Add(new Separator());
		_ = items.Add(CreateActionItem(
			AppStrings.TreeMenu_OpenRecycleBin,
			null,
			IconNameEnum.BinRecycle_Regular,
			() => _ = vm.NavigateActiveTabAsync(ExplorerLocation.RecycleBin, recordHistory: true, syncTree: true)
		));
		MenuItem emptyBinItem = CreateActionItem(
			AppStrings.Banner_RecycleBin_EmptyEllipsis,
			null,
			IconNameEnum.Delete_Regular,
			() => _ = vm.EmptyRecycleBinWithConfirmAsync(),
			isDestructiveAction: true
		);
		emptyBinItem.IsEnabled = RecycleBinService.Instance.QuerySummary().HasItems;
		_ = items.Add(emptyBinItem);

		_ = items.Add(new Separator());
		_ = items.Add(CreateActionItem(
			AppStrings.QuickJump_Cmd_WindowsSettings,
			null,
			IconNameEnum.Settings_Regular,
			vm.OpenWindowsSettings
		));
		_ = items.Add(CreateActionItem(
			AppStrings.QuickJump_Cmd_ControlPanel,
			null,
			IconNameEnum.Options_Regular,
			vm.OpenControlPanel
		));
		_ = items.Add(CreateActionItem(
			AppStrings.SysTools_Folder_WindowsTools,
			null,
			IconNameEnum.Wrench_Regular,
			vm.OpenWindowsToolsNative
		));
		_ = items.Add(CreateActionItem(
			AppStrings.QuickJump_Cmd_AllControlPanelTasks,
			null,
			IconNameEnum.Grid_Regular,
			vm.OpenAllControlPanelTasks
		));
		_ = items.Add(CreateActionItem(
			AppStrings.QuickJump_Cmd_DiskManagement,
			null,
			IconNameEnum.HardDrive_Regular,
			vm.OpenDiskManagement
		));
	}

	public static MenuItem BuildSpecialSystemFoldersSubmenu(MainWindowViewModel vm, bool openInNewTab = false) {
		MenuItem root = CreateSubmenuHeader(AppStrings.Toolbar_Tooltip_SystemFolders, IconNameEnum.Folder_Regular);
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
			AppStrings.QuickJump_Cmd_WindowsToolsWindow,
			null,
			IconNameEnum.Wrench_Regular,
			vm.OpenWindowsToolsNative
		));
		_ = items.Add(CreateActionItem(
			AppStrings.QuickJump_Cmd_ControlPanel,
			null,
			IconNameEnum.Options_Regular,
			vm.OpenControlPanel
		));
	}

	private static void AppendNetworkDriveManagementItems(ItemCollection items, MainWindowViewModel vm) {
		_ = items.Add(CreateActionItem(
			AppStrings.TreeMenu_MapNetworkDriveEllipsis,
			null,
			IconNameEnum.Link_Regular,
			() => _ = vm.ShowMapNetworkDriveDialogAsync()
		));
		_ = items.Add(CreateActionItem(
			AppStrings.TreeMenu_DisconnectNetworkDriveEllipsis,
			null,
			IconNameEnum.PlugDisconnected_Regular,
			() => _ = vm.ShowDisconnectNetworkDriveDialogAsync()
		));
		_ = items.Add(CreateActionItem(
			AppStrings.QuickJump_Cmd_ReconnectDrives,
			null,
			IconNameEnum.ArrowSync_Regular,
			() => _ = vm.ReconnectAllNetworkDrivesAsync()
		));
	}

	private static MenuItem BuildTreeRecentLocationsSubmenu(MainWindowViewModel vm) {
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		MenuItem root = CreateSubmenuHeader(AppStrings.TreeMenu_RecentLocations, IconNameEnum.History_Regular);

		MenuItem toggleItem = CreateActionItem(
			AppStrings.TreeMenu_IndicateRecentLocations,
			null,
			settings.ShowTreeRecentLocations ? IconNameEnum.Checkmark_Regular : IconNameEnum.Empty,
			() => {
				settings.ShowTreeRecentLocations = !settings.ShowTreeRecentLocations;
				AppSettingsService.Instance.SaveAndNotify();
			}
		);
		_ = root.Items.Add(toggleItem);

		MenuItem dotsStyleItem = CreateActionItem(
			AppStrings.TreeMenu_StyleHeatDot,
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
			AppStrings.TreeMenu_StyleClassicLeader,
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
			AppStrings.TreeMenu_OpenRecentLocationsEllipsis,
			string.IsNullOrEmpty(openKeys) ? null : openKeys,
			IconNameEnum.History_Regular,
			vm.RequestOpenRecentLocationsPopup
		));

		int recentCount = RecentVisitedLocationsService.Instance.Count;
		MenuItem clearItem = CreateActionItem(
			AppStrings.TreeMenu_ClearRecentMarkersEllipsis,
			recentCount > 0 ? LocalizationManager.FormatText(AppStrings.TreeMenu_CountItemsFormat, recentCount) : null,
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
		_ = items.Add(CreateActionItem(AppStrings.Group_Folder, GetShortcutGesture(ShortcutActionIds.FileNewFolder), IconNameEnum.FolderAdd_Regular, () => _ = vm.CreateNewFolderInCurrentTabAsync()));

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
		_ = items.Add(CreateActionItem(AppStrings.TreeMenu_OpenTemplatesDir, null, IconNameEnum.FolderOpen_Regular, vm.OpenNewItemTemplatesDirectory));
	}

	private static MenuItem BuildNewItemSubmenu(MainWindowViewModel vm) {
		MenuItem root = CreateSubmenuHeader(AppStrings.TreeMenu_New, IconNameEnum.Add_Regular);
		PopulateNewItemMenuItems(root.Items, vm);
		return root;
	}

	private static MenuItem BuildTerminalSubmenu(MainWindowViewModel vm, string directoryPath, string? defaultGesture = null) {
		MenuItem root = CreateSubmenuHeader(AppStrings.TreeMenu_OpenTerminal, IconNameEnum.WindowConsole_Regular);
		_ = root.Items.Add(CreateActionItem(
			AppStrings.TreeMenu_DefaultTerminal,
			defaultGesture,
			IconNameEnum.WindowConsole_Regular,
			() => vm.OpenTerminalAt(directoryPath, TerminalKind.AutoPreferred),
			isPrimaryAction: true
		));
		_ = root.Items.Add(new Separator());
		_ = root.Items.Add(CreateActionItem("Windows Terminal", null, IconNameEnum.WindowConsole_Regular, () => vm.OpenTerminalAt(directoryPath, TerminalKind.WindowsTerminal)));
		_ = root.Items.Add(CreateActionItem("PowerShell", null, IconNameEnum.WindowConsole_Regular, () => vm.OpenTerminalAt(directoryPath, TerminalKind.PowerShell)));
		_ = root.Items.Add(CreateActionItem(AppStrings.TreeMenu_CommandPrompt, null, IconNameEnum.WindowConsole_Regular, () => vm.OpenTerminalAt(directoryPath, TerminalKind.CommandPrompt)));
		_ = root.Items.Add(new Separator());
		_ = root.Items.Add(CreateActionItem(AppStrings.TreeMenu_OpenAsAdmin, null, IconNameEnum.Shield_Regular, () => vm.OpenTerminalAt(directoryPath, TerminalKind.ElevatedTerminal)));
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
			pinned ? AppStrings.TreeMenu_Unpin : AppStrings.Tree_PinToQuickAccess,
			gesture,
			pinned ? IconNameEnum.PinOff_Regular : IconNameEnum.Pin_Regular,
			() => vm.ToggleQuickAccessPin(directoryPath, customAlias)
		);
	}

	private static MenuItem BuildQuickAccessPinManageSubmenu(MainWindowViewModel vm, string nodePath, string currentTitle) {
		MenuItem sub = CreateSubmenuHeader(AppStrings.TreeMenu_ManagePinned, IconNameEnum.Pin_Regular);
		int pinIdx = QuickAccessService.Instance.IndexOf(nodePath);
		int pinTotal = QuickAccessService.Instance.GetItems().Count;

		_ = sub.Items.Add(CreateActionItem(
			AppStrings.TreeMenu_RenameAliasEllipsis,
			null,
			IconNameEnum.Rename_Regular,
			() => vm.PromptRenameQuickAccessPin(nodePath, currentTitle)
		));
		_ = sub.Items.Add(new Separator());

		MenuItem moveUpItem = CreateActionItem(
			AppStrings.TreeMenu_MoveUp,
			null,
			IconNameEnum.ArrowUp_Regular,
			() => vm.MoveQuickAccessPinRelative(nodePath, -1)
		);
		moveUpItem.IsEnabled = pinIdx > 0;
		_ = sub.Items.Add(moveUpItem);

		MenuItem moveDownItem = CreateActionItem(
			AppStrings.TreeMenu_MoveDown,
			null,
			IconNameEnum.ArrowDown_Regular,
			() => vm.MoveQuickAccessPinRelative(nodePath, 1)
		);
		moveDownItem.IsEnabled = pinIdx >= 0 && pinIdx < pinTotal - 1;
		_ = sub.Items.Add(moveDownItem);

		return sub;
	}

	private static MenuItem BuildCopyPathSubmenu(MainWindowViewModel vm, IReadOnlyList<FileEntry> selected) {
		MenuItem root = CreateSubmenuHeader(AppStrings.Toolbar_Tooltip_CopyPath, IconNameEnum.Copy_Regular);
		_ = root.Items.Add(CreateActionItem(
			AppStrings.AddressBar_Menu_CopyFullPath,
			GetShortcutGesture(ShortcutActionIds.PathCopySelected),
			IconNameEnum.Copy_Regular,
			() => vm.CopyFormattedPathsToClipboard(PathCopyFormat.FullPath),
			isPrimaryAction: true
		));
		_ = root.Items.Add(CreateActionItem(AppStrings.Shortcut_Title_PathCopyForwardSlash, GetShortcutGesture(ShortcutActionIds.PathCopyForwardSlash), null, () => vm.CopyFormattedPathsToClipboard(PathCopyFormat.ForwardSlashFullPath)));
		_ = root.Items.Add(CreateActionItem(AppStrings.Ctx_CopyName, GetShortcutGesture(ShortcutActionIds.PathCopyNameOnly), null, () => vm.CopyFormattedPathsToClipboard(PathCopyFormat.NameOnly)));

		bool hasAnyFile = false;
		foreach (FileEntry item in selected) {
			if (!item.IsDirectoryLike) {
				hasAnyFile = true;
				break;
			}
		}
		if (hasAnyFile) {
			_ = root.Items.Add(CreateActionItem(AppStrings.Ctx_CopyStem, GetShortcutGesture(ShortcutActionIds.PathCopyStemOnly), null, () => vm.CopyFormattedPathsToClipboard(PathCopyFormat.StemWithoutExtension)));
		}

		_ = root.Items.Add(CreateActionItem(AppStrings.Ctx_CopyContainingDir, GetShortcutGesture(ShortcutActionIds.PathCopyParentDir), null, () => vm.CopyFormattedPathsToClipboard(PathCopyFormat.ParentDirectory)));
		return root;
	}

	private static MenuItem BuildSinglePathCopySubmenu(MainWindowViewModel vm, string fullPath, bool isDirectoryLike) {
		MenuItem root = CreateSubmenuHeader(AppStrings.Toolbar_Tooltip_CopyPath, IconNameEnum.Copy_Regular);
		_ = root.Items.Add(CreateActionItem(
			AppStrings.AddressBar_Menu_CopyFullPath,
			null,
			IconNameEnum.Copy_Regular,
			() => vm.CopyFormattedSinglePathToClipboard(fullPath, isDirectoryLike, PathCopyFormat.FullPath),
			isPrimaryAction: true
		));
		_ = root.Items.Add(CreateActionItem(AppStrings.Shortcut_Title_PathCopyForwardSlash, null, null, () => vm.CopyFormattedSinglePathToClipboard(fullPath, isDirectoryLike, PathCopyFormat.ForwardSlashFullPath)));
		_ = root.Items.Add(CreateActionItem(AppStrings.Ctx_CopyName, null, null, () => vm.CopyFormattedSinglePathToClipboard(fullPath, isDirectoryLike, PathCopyFormat.NameOnly)));
		if (!isDirectoryLike) {
			_ = root.Items.Add(CreateActionItem(AppStrings.Ctx_CopyStem, null, null, () => vm.CopyFormattedSinglePathToClipboard(fullPath, isDirectoryLike, PathCopyFormat.StemWithoutExtension)));
		}
		string? parentDir = Path.GetDirectoryName(fullPath);
		if (!string.IsNullOrEmpty(parentDir)) {
			_ = root.Items.Add(CreateActionItem(AppStrings.Ctx_CopyContainingDir, null, null, () => vm.CopyFormattedSinglePathToClipboard(fullPath, isDirectoryLike, PathCopyFormat.ParentDirectory)));
		}
		return root;
	}

	private static MenuItem BuildDirectoryAnalysisSubmenu(
		MainWindowViewModel vm,
		string directoryPath,
		bool includeAllTabFolderSizes,
		bool includeLockCheck
	) {
		MenuItem root = CreateSubmenuHeader(AppStrings.Toolbar_Tooltip_AnalysisDiagnostics, IconNameEnum.DataPie_Regular);
		if (includeAllTabFolderSizes) {
			_ = root.Items.Add(CreateActionItem(
				AppStrings.Ctx_CalcFolderSizes,
				GetShortcutGesture(ShortcutActionIds.ToolsCalcFolderSizes),
				IconNameEnum.Calculator_Regular,
				() => _ = vm.CalculateAllFolderSizesInActiveTabAsync()
			));
		} else {
			_ = root.Items.Add(CreateActionItem(
				AppStrings.Ctx_CalcFolderSizes,
				null,
				IconNameEnum.Calculator_Regular,
				() => _ = vm.CalculateSelectedOrSpecificFoldersAsync([directoryPath])
			));
		}

		_ = root.Items.Add(CreateActionItem(
			AppStrings.TreeMenu_SpaceUsageEllipsis,
			GetShortcutGesture(ShortcutActionIds.ToolsStorageAnalysis),
			IconNameEnum.DataPie_Regular,
			() => vm.ShowStorageAnalysis(directoryPath, Dialogs.StorageAnalysisInitialTab.SpaceBreakdown)
		));
		_ = root.Items.Add(CreateActionItem(
			AppStrings.TreeMenu_FindDuplicatesEllipsis,
			null,
			IconNameEnum.CopySelect_Regular,
			() => vm.ShowStorageAnalysis(directoryPath, Dialogs.StorageAnalysisInitialTab.DuplicateFinder)
		));

		if (includeLockCheck) {
			_ = root.Items.Add(new Separator());
			_ = root.Items.Add(CreateActionItem(
				AppStrings.TreeMenu_InspectFileLocksEllipsis,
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
		MenuItem analysisSub = CreateSubmenuHeader(AppStrings.Toolbar_Tooltip_AnalysisDiagnostics, IconNameEnum.DataPie_Regular);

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
					AppStrings.Menu_CompareSelectedEllipsis,
					GetShortcutGesture(ShortcutActionIds.ToolsCompareSelected),
					IconNameEnum.BranchCompare_Regular,
					() => vm.CompareTwoPaths(left, right)
				));
				_ = analysisSub.Items.Add(new Separator());
			}
		}

		if (selectedFolderPaths.Count > 0) {
			string calcLabel = selectedFolderPaths.Count == 1
				? AppStrings.Ctx_CalcFolderSizes
				: LocalizationManager.FormatText(AppStrings.Ctx_CalcFoldersCountSizesFormat, selectedFolderPaths.Count.ToString("N0"));
			_ = analysisSub.Items.Add(CreateActionItem(
				calcLabel,
				null,
				IconNameEnum.Calculator_Regular,
				() => _ = vm.CalculateSelectedOrSpecificFoldersAsync(selectedFolderPaths)
			));
		}

		if (!string.IsNullOrEmpty(realDirPath) && isSingle && isPrimaryDirLike) {
			_ = analysisSub.Items.Add(CreateActionItem(
				AppStrings.TreeMenu_SpaceUsageEllipsis,
				GetShortcutGesture(ShortcutActionIds.ToolsStorageAnalysis),
				IconNameEnum.DataPie_Regular,
				() => vm.ShowStorageAnalysis(primary.FullPath, Dialogs.StorageAnalysisInitialTab.SpaceBreakdown)
			));
			_ = analysisSub.Items.Add(CreateActionItem(
				AppStrings.TreeMenu_FindDuplicatesEllipsis,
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
				? LocalizationManager.FormatText(AppStrings.TreeMenu_CalcHashSingleFormat, algoShort)
				: LocalizationManager.FormatText(AppStrings.TreeMenu_CalcHashMultiFormat, algoShort, selectedFileCount.ToString("N0"));
			_ = analysisSub.Items.Add(CreateActionItem(
				hashLabel,
				null,
				IconNameEnum.Fingerprint_Regular,
				() => _ = vm.CalculateSelectedFileHashesAsync()
			));
			if (anyCachedHash) {
				_ = analysisSub.Items.Add(CreateActionItem(
					LocalizationManager.FormatText(AppStrings.TreeMenu_CopyHashFormat, algoShort),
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
					AppStrings.TreeMenu_InspectFileLocksEllipsis,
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
			AppStrings.Shortcut_Title_TabNew,
			GetShortcutGesture(ShortcutActionIds.TabNew),
			IconNameEnum.Add_Regular,
			() => vm.NewTabCommand.Execute(null),
			isPrimaryAction: true
		));
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.Shortcut_Title_SearchNewTab,
			GetShortcutGesture(ShortcutActionIds.SearchNewTab),
			IconNameEnum.Search_Regular,
			() => _ = vm.OpenNewDedicatedSearchTabAsync()
		));
		_ = menu.Items.Add(ExplorerContextMenuBuilder.BuildSpecialSystemFoldersSubmenu(vm, openInNewTab: true));
		_ = menu.Items.Add(new Separator());
		MenuItem positionSubmenu = CreateSubmenuHeader(AppStrings.TabBarMenu_ButtonPosition, IconNameEnum.LayoutCellFour_Regular);
		TabStripButtonsPosition currentPos = AppSettingsService.Instance.Model.TabStripButtonsPosition;
		_ = positionSubmenu.Items.Add(CreateActionItem(
			AppStrings.TabBarMenu_PinnedRight,
			null,
			currentPos == TabStripButtonsPosition.FixedRight ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetTabStripButtonsPosition(TabStripButtonsPosition.FixedRight)
		));
		_ = positionSubmenu.Items.Add(CreateActionItem(
			AppStrings.TabBarMenu_AfterTabs,
			null,
			currentPos == TabStripButtonsPosition.AfterLastTab ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetTabStripButtonsPosition(TabStripButtonsPosition.AfterLastTab)
		));
		_ = menu.Items.Add(positionSubmenu);
		_ = menu.Items.Add(BuildTabAnimationStyleSubmenu(vm));
		return menu;
	}

	private static MenuItem BuildTabAnimationStyleSubmenu(MainWindowViewModel vm) {
		MenuItem root = CreateSubmenuHeader(AppStrings.TabBarMenu_AnimationStyle, IconNameEnum.Sparkle_Regular);
		TabAnimationStyle current = AppSettingsService.Instance.Model.TabAnimationStyle;

		void AddOpt(string label, TabAnimationStyle style) => _ = root.Items.Add(CreateActionItem(
			label,
			null,
			current == style ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetTabAnimationStyle(style)
		));

		AddOpt(AppStrings.TabBarMenu_AnimSmoothSlide, TabAnimationStyle.SmoothSlide);
		AddOpt(AppStrings.TabBarMenu_AnimFluentRise, TabAnimationStyle.FluentRise);
		AddOpt(AppStrings.TabBarMenu_AnimSubtleSpring, TabAnimationStyle.SubtleSpring);
		AddOpt(AppStrings.ViewMenu_PlaybackOff, TabAnimationStyle.None);
		return root;
	}

	private static MenuItem BuildLastTabCloseBehaviorSubmenu(MainWindowViewModel vm) {
		MenuItem root = CreateSubmenuHeader(AppStrings.TabBarMenu_LastTabCloseBehavior, IconNameEnum.TabDesktop_Regular);
		LastTabCloseBehavior current = AppSettingsService.Instance.Model.LastTabCloseBehavior;

		void AddOpt(string label, LastTabCloseBehavior mode) => _ = root.Items.Add(CreateActionItem(
			label,
			null,
			current == mode ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetLastTabCloseBehavior(mode)
		));

		AddOpt(AppStrings.TabBarMenu_LastTabResetThisPc, LastTabCloseBehavior.ResetToThisPc);
		AddOpt(AppStrings.TabBarMenu_LastTabCloseWindow, LastTabCloseBehavior.CloseWindow);
		AddOpt(AppStrings.TabBarMenu_LastTabShowWelcome, LastTabCloseBehavior.ShowWelcomePage);
		return root;
	}

	public static ContextMenu BuildTabStripBlankContextMenu(UIElement placementTarget, MainWindowViewModel vm) {
		ContextMenu menu = new() {
			PlacementTarget = placementTarget,
			Placement = PlacementMode.MousePoint,
		};

		// ① 新建与恢复
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.Shortcut_Title_TabNew,
			GetShortcutGesture(ShortcutActionIds.TabNew),
			IconNameEnum.Add_Regular,
			() => vm.NewTabCommand.Execute(null),
			isPrimaryAction: true
		));
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.Shortcut_Title_SearchNewTab,
			GetShortcutGesture(ShortcutActionIds.SearchNewTab),
			IconNameEnum.Search_Regular,
			() => _ = vm.OpenNewDedicatedSearchTabAsync()
		));
		string restoreHeader = vm.CanRestoreClosedTab && !string.IsNullOrWhiteSpace(vm.NextClosedTabTitle)
			? LocalizationManager.FormatText(AppStrings.Welcome_RestoreNamedTabFormat, vm.NextClosedTabTitle)
			: AppStrings.Shortcut_Title_TabRestoreClosed;
		MenuItem restoreItem = CreateActionItem(
			restoreHeader,
			GetShortcutGesture(ShortcutActionIds.TabRestoreClosed),
			IconNameEnum.ArrowCounterclockwise_Regular,
			() => _ = vm.RestoreLastClosedTab()
		);
		restoreItem.IsEnabled = vm.CanRestoreClosedTab;
		_ = menu.Items.Add(restoreItem);
		_ = menu.Items.Add(ExplorerContextMenuBuilder.BuildSpecialSystemFoldersSubmenu(vm, openInNewTab: true));

		// ② 标签管理（高危批量关闭收进二级子菜单）
		_ = menu.Items.Add(new Separator());
		MenuItem saveWsItem = CreateActionItem(
			AppStrings.TabBarMenu_SaveWorkspaceEllipsis,
			null,
			IconNameEnum.BookmarkAdd_Regular,
			vm.PromptSaveCurrentWorkspace
		);
		saveWsItem.IsEnabled = vm.Tabs.Count > 0;
		_ = menu.Items.Add(saveWsItem);

		MenuItem batchCloseSub = CreateSubmenuHeader(AppStrings.Ctx_Tab_BatchClose, IconNameEnum.DismissCircle_Regular);
		batchCloseSub.IsEnabled = vm.Tabs.Count > 0;
		MenuItem closeDupItem = CreateActionItem(
			AppStrings.Shortcut_Title_TabCloseDuplicates,
			null,
			IconNameEnum.TabDesktop_Regular,
			() => _ = vm.CloseDuplicatePathTabs()
		);
		closeDupItem.IsEnabled = vm.Tabs.Count > 1;
		_ = batchCloseSub.Items.Add(closeDupItem);
		_ = batchCloseSub.Items.Add(CreateActionItem(
			AppStrings.Ctx_Tab_CloseAllUnlocked,
			null,
			IconNameEnum.DismissCircle_Regular,
			vm.CloseAllUnlockedTabs
		));
		_ = menu.Items.Add(batchCloseSub);

		// ③ 标签栏外观与行为
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(BuildLastTabCloseBehaviorSubmenu(vm));
		MenuItem positionSubmenu = CreateSubmenuHeader(AppStrings.TabBarMenu_ButtonPosition, IconNameEnum.LayoutCellFour_Regular);
		TabStripButtonsPosition currentPos = AppSettingsService.Instance.Model.TabStripButtonsPosition;
		_ = positionSubmenu.Items.Add(CreateActionItem(
			AppStrings.TabBarMenu_PinnedRight,
			null,
			currentPos == TabStripButtonsPosition.FixedRight ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetTabStripButtonsPosition(TabStripButtonsPosition.FixedRight)
		));
		_ = positionSubmenu.Items.Add(CreateActionItem(
			AppStrings.TabBarMenu_AfterTabs,
			null,
			currentPos == TabStripButtonsPosition.AfterLastTab ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetTabStripButtonsPosition(TabStripButtonsPosition.AfterLastTab)
		));
		_ = menu.Items.Add(positionSubmenu);
		_ = menu.Items.Add(BuildTabAnimationStyleSubmenu(vm));

		// ④ 标签页设置直达
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.TabBarMenu_TabSettingsEllipsis,
			null,
			IconNameEnum.Settings_Regular,
			() => vm.ShowSettingsAtCategory(Dialogs.SettingsCategoryKeys.Tabs)
		));
		return menu;
	}

	public static ContextMenu BuildTopCommandBarContextMenu(UIElement placementTarget, MainWindowViewModel vm) {
		ContextMenu menu = new() {
			PlacementTarget = placementTarget,
			Placement = PlacementMode.MousePoint,
		};

		CommandBarPlacement current = vm.CommandBarPlacement;
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.ChromeMenu_FullWidth,
			null,
			current == CommandBarPlacement.FullWidth ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetCommandBarPlacement(CommandBarPlacement.FullWidth)
		));
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.ChromeMenu_WorkspaceTop,
			null,
			current == CommandBarPlacement.WorkspaceTop ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetCommandBarPlacement(CommandBarPlacement.WorkspaceTop)
		));
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.ChromeMenu_BelowTabBar,
			null,
			current == CommandBarPlacement.BelowTabStrip ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetCommandBarPlacement(CommandBarPlacement.BelowTabStrip)
		));
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.ChromeMenu_ShowSidebarTree,
			GetShortcutGesture(ShortcutActionIds.ViewToggleSidebar),
			vm.IsSidebarVisible ? IconNameEnum.Checkmark_Regular : IconNameEnum.PanelLeft_Regular,
			vm.ToggleSidebar
		));
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.ChromeMenu_AppearanceLayoutSettings,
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
			AppStrings.ChromeMenu_StatusBarFullWidth,
			null,
			current == StatusBarSpanMode.FullWidth ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetStatusBarSpanMode(StatusBarSpanMode.FullWidth)
		));
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.ChromeMenu_StatusBarWorkspaceOnly,
			null,
			current == StatusBarSpanMode.WorkspaceOnly ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetStatusBarSpanMode(StatusBarSpanMode.WorkspaceOnly)
		));
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.ChromeMenu_ShowSidebarTree,
			GetShortcutGesture(ShortcutActionIds.ViewToggleSidebar),
			vm.IsSidebarVisible ? IconNameEnum.Checkmark_Regular : IconNameEnum.PanelLeft_Regular,
			vm.ToggleSidebar
		));
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.ChromeMenu_AppearanceLayoutSettings,
			null,
			IconNameEnum.Settings_Regular,
			() => vm.ShowSettingsAtCategory(Dialogs.SettingsCategoryKeys.ThemeAndFont)
		));
		return menu;
	}

}
