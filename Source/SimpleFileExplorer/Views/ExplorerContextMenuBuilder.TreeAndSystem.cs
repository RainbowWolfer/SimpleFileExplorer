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
				"打开快速访问",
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
			_ = menu.Items.Add(CreateActionItem(
				"收起其他分支",
				null,
				IconNameEnum.ArrowCollapseAll_Regular,
				() => vm.TreeController.CollapseUnrelatedBranches(node, collapseTargetSelf: false)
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
					vm.TreeController.TryAutoCollapseAfterNavigation(node);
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
				vm.TreeController.TryAutoCollapseAfterNavigation(node);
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
		_ = menu.Items.Add(CreateActionItem(
			"收起其他分支",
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
		_ = items.Add(CreateActionItem("文件夹", GetShortcutGesture(ShortcutActionIds.FileNewFolder), IconNameEnum.FolderAdd_Regular, () => _ = vm.CreateNewFolderInCurrentTabAsync()));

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
			GetShortcutGesture(ShortcutActionIds.PathCopySelected),
			IconNameEnum.Copy_Regular,
			() => vm.CopyFormattedPathsToClipboard(PathCopyFormat.FullPath),
			isPrimaryAction: true
		));
		_ = root.Items.Add(CreateActionItem("复制正斜杠路径", GetShortcutGesture(ShortcutActionIds.PathCopyForwardSlash), null, () => vm.CopyFormattedPathsToClipboard(PathCopyFormat.ForwardSlashFullPath)));
		_ = root.Items.Add(CreateActionItem("复制名称", GetShortcutGesture(ShortcutActionIds.PathCopyNameOnly), null, () => vm.CopyFormattedPathsToClipboard(PathCopyFormat.NameOnly)));

		bool hasAnyFile = false;
		foreach (FileEntry item in selected) {
			if (!item.IsDirectoryLike) {
				hasAnyFile = true;
				break;
			}
		}
		if (hasAnyFile) {
			_ = root.Items.Add(CreateActionItem("复制主文件名", GetShortcutGesture(ShortcutActionIds.PathCopyStemOnly), null, () => vm.CopyFormattedPathsToClipboard(PathCopyFormat.StemWithoutExtension)));
		}

		_ = root.Items.Add(CreateActionItem("复制所在目录", GetShortcutGesture(ShortcutActionIds.PathCopyParentDir), null, () => vm.CopyFormattedPathsToClipboard(PathCopyFormat.ParentDirectory)));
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
				GetShortcutGesture(ShortcutActionIds.ToolsCalcFolderSizes),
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
			GetShortcutGesture(ShortcutActionIds.ToolsStorageAnalysis),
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
				GetShortcutGesture(ShortcutActionIds.ToolsStorageAnalysis),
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

	private static MenuItem BuildLastTabCloseBehaviorSubmenu(MainWindowViewModel vm) {
		MenuItem root = CreateSubmenuHeader("关闭最后一个标签页时", IconNameEnum.TabDesktop_Regular);
		LastTabCloseBehavior current = AppSettingsService.Instance.Model.LastTabCloseBehavior;

		void AddOpt(string label, LastTabCloseBehavior mode) => _ = root.Items.Add(CreateActionItem(
			label,
			null,
			current == mode ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetLastTabCloseBehavior(mode)
		));

		AddOpt("保留并重置为“此电脑”", LastTabCloseBehavior.ResetToThisPc);
		AddOpt("关闭当前窗口", LastTabCloseBehavior.CloseWindow);
		AddOpt("关闭全部标签页并显示欢迎页", LastTabCloseBehavior.ShowWelcomePage);
		return root;
	}

	public static ContextMenu BuildTabStripBlankContextMenu(UIElement placementTarget, MainWindowViewModel vm) {
		ContextMenu menu = new() {
			PlacementTarget = placementTarget,
			Placement = PlacementMode.MousePoint,
		};

		// ① 新建与恢复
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
		string restoreHeader = vm.CanRestoreClosedTab && !string.IsNullOrWhiteSpace(vm.NextClosedTabTitle)
			? $"恢复“{vm.NextClosedTabTitle}”"
			: "恢复关闭的标签页";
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
			"保存为工作区快照...",
			null,
			IconNameEnum.BookmarkAdd_Regular,
			vm.PromptSaveCurrentWorkspace
		);
		saveWsItem.IsEnabled = vm.Tabs.Count > 0;
		_ = menu.Items.Add(saveWsItem);

		MenuItem batchCloseSub = CreateSubmenuHeader("批量关闭", IconNameEnum.DismissCircle_Regular);
		batchCloseSub.IsEnabled = vm.Tabs.Count > 0;
		MenuItem closeDupItem = CreateActionItem(
			"关闭重复路径标签页",
			null,
			IconNameEnum.TabDesktop_Regular,
			() => _ = vm.CloseDuplicatePathTabs()
		);
		closeDupItem.IsEnabled = vm.Tabs.Count > 1;
		_ = batchCloseSub.Items.Add(closeDupItem);
		_ = batchCloseSub.Items.Add(CreateActionItem(
			"关闭全部未锁定",
			null,
			IconNameEnum.DismissCircle_Regular,
			vm.CloseAllUnlockedTabs
		));
		_ = menu.Items.Add(batchCloseSub);

		// ③ 标签栏外观与行为
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(BuildLastTabCloseBehaviorSubmenu(vm));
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

		// ④ 标签页设置直达
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateActionItem(
			"标签页设置...",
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

}
