using RW.Icons;
using SimpleFileExplorer.Framework.Configs;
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
/// 双轨制右键菜单构建器：
/// 第一轨：0ms 秒弹深浅色原生 WPF 现代菜单（覆盖打开、新标签/新窗口、打开方式、多形态终端、快速访问固定、五种路径复制、剪切复制粘贴、重命名、删除、排序与原生属性）；
/// 第二轨：按住 Shift+右键 或点击菜单底部“系统菜单...”无缝唤起完整 Win32 <c>IContextMenu3</c> 原生扩展菜单（兼容 7-Zip、Git、VS Code 等 Shell 扩展）。
/// </summary>
internal static class ExplorerContextMenuBuilder {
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

		// 1. 打开 / 压缩包内联浏览 / 新标签 / 新窗口 / 打开方式
		string openTitle = isPrimarySupportedArchive
			? "浏览压缩包内容"
			: (isSingle ? "打开" : $"打开“{primary.Name}”");
		IconNameEnum openIcon = isPrimarySupportedArchive
			? IconNameEnum.FolderZip_Regular
			: (isPrimaryDirLike ? IconNameEnum.FolderOpen_Regular : IconNameEnum.Open_Regular);
		MenuItem openItem = CreateActionItem(
			openTitle,
			"Enter",
			openIcon,
			() => vm.ActivateItem(primary),
			isPrimaryAction: true
		);
		_ = menu.Items.Add(openItem);

		if (isSingle && isPrimarySupportedArchive) {
			ExplorerLocation archLoc = ExplorerLocation.CreateArchive(primary.FullPath);
			string stemName = ArchiveFileSystemProvider.StripArchiveExtension(primary.Name);
			_ = menu.Items.Add(CreateActionItem(
				"在新标签页浏览压缩包",
				null,
				IconNameEnum.TabDesktopNewPage_Regular,
				() => _ = vm.OpenNewTab(archLoc, activate: true)
			));
			_ = menu.Items.Add(CreateActionItem(
				$"解压到“{stemName}\\”",
				null,
				IconNameEnum.FolderArrowRight_Regular,
				() => _ = vm.ExtractArchiveToSiblingAsync(primary.FullPath, intoNamedSubfolder: true)
			));
			_ = menu.Items.Add(CreateActionItem(
				"解压到当前文件夹",
				null,
				IconNameEnum.FolderOpen_Regular,
				() => _ = vm.ExtractArchiveToSiblingAsync(primary.FullPath, intoNamedSubfolder: false)
			));
			_ = menu.Items.Add(CreateActionItem(
				"使用外部关联程序打开",
				null,
				IconNameEnum.Open_Regular,
				() => vm.OpenLocalFileExternally(primary.FullPath, primary.Name)
			));
		}

		if (isInArchive) {
			_ = menu.Items.Add(CreateActionItem(
				isSingle ? "解压所选项目到..." : $"解压所选 {selected.Count} 个项目到...",
				null,
				IconNameEnum.FolderArrowRight_Regular,
				() => _ = vm.ExtractSelectedArchiveEntriesAsync(explicitDestinationDirectory: null)
			));
			string? hostParent = Path.GetDirectoryName(tab.CurrentLocation.Path);
			if (!string.IsNullOrEmpty(hostParent)) {
				_ = menu.Items.Add(CreateActionItem(
					"解压所选项目到压缩包所在目录",
					null,
					IconNameEnum.FolderOpen_Regular,
					() => _ = vm.ExtractSelectedArchiveEntriesAsync(hostParent)
				));
			}
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"复制（可在任意本地目录 Ctrl+V 解压）",
				"Ctrl+C",
				IconNameEnum.Copy_Regular,
				vm.CopySelectionToClipboard
			));
		}

		if (tab.IsShowingSearchResults && !string.IsNullOrWhiteSpace(primary.FullPath)) {
			_ = menu.Items.Add(CreateActionItem(
				"打开所在文件夹并选中",
				null,
				IconNameEnum.FolderOpen_Regular,
				() => vm.OpenContainingFolderAndSelect(primary, inNewTab: false)
			));
			_ = menu.Items.Add(CreateActionItem(
				"在新标签页打开所在文件夹并选中",
				null,
				IconNameEnum.TabDesktopNewPage_Regular,
				() => vm.OpenContainingFolderAndSelect(primary, inNewTab: true)
			));
		}

		if (isSingle && isPrimaryDirLike) {
			ExplorerLocation targetLoc = primary.ToLocation();
			_ = menu.Items.Add(CreateActionItem(
				"在新标签页中打开",
				"Ctrl+Enter / 中键",
				IconNameEnum.TabDesktopNewPage_Regular,
				() => _ = vm.OpenNewTab(targetLoc, activate: true)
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

		// 2. 终端与快速访问固定（仅对真实本地文件系统路径开启）
		string? terminalDir = isInArchive
			? null
			: (isPrimaryDirLike ? primary.FullPath : Path.GetDirectoryName(primary.FullPath));

		if (!string.IsNullOrEmpty(terminalDir) && Directory.Exists(terminalDir)) {
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"在此处打开终端",
				null,
				IconNameEnum.WindowConsole_Regular,
				() => vm.OpenTerminalAt(terminalDir, TerminalKind.AutoPreferred)
			));
			_ = menu.Items.Add(BuildMoreTerminalsSubmenu(vm, terminalDir));

			if (isSingle && isPrimaryDirLike) {
				bool pinned = QuickAccessService.Instance.IsPinned(primary.FullPath);
				_ = menu.Items.Add(CreateActionItem(
					pinned ? "从快速访问取消固定" : "固定到快速访问",
					null,
					pinned ? IconNameEnum.StarOff_Regular : IconNameEnum.Star_Regular,
					() => vm.ToggleQuickAccessPin(primary.FullPath, isVirtualQuickAccess ? primary.Name : null)
				));
			}
		}

		// 3. 剪切 / 复制 / 粘贴到子文件夹
		if (canMutateSelected) {
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem("剪切", "Ctrl+X", IconNameEnum.Cut_Regular, vm.CutSelectionToClipboard));
			_ = menu.Items.Add(CreateActionItem("复制", "Ctrl+C", IconNameEnum.Copy_Regular, vm.CopySelectionToClipboard));

			if (isSingle && primary.Kind == FileEntryKind.Directory) {
				ClipboardInspectionResult clip = ExplorerClipboardService.Instance.InspectClipboard();
				if (clip.Kind == ClipboardPayloadKind.FileDrop && clip.FilePaths.Count > 0) {
					_ = menu.Items.Add(CreateActionItem(
						"粘贴到此文件夹",
						null,
						IconNameEnum.ClipboardPaste_Regular,
						() => _ = vm.PasteFilesIntoTargetDirectoryAsync(primary.FullPath)
					));
				}
			}
		}

		// 4. 开发者路径/名称多格式复制子菜单 + 收敛的“分析与诊断”子菜单
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(BuildCopyPathSubmenu(vm, selected));

		MenuItem analysisSub = CreateSubmenuHeader("分析与诊断", IconNameEnum.DataPie_Regular);
		if (!string.IsNullOrEmpty(terminalDir) && Directory.Exists(terminalDir) && isSingle && isPrimaryDirLike) {
			_ = analysisSub.Items.Add(CreateActionItem(
				"空间占用下钻分析...",
				"Ctrl+Shift+D",
				IconNameEnum.DataPie_Regular,
				() => vm.ShowStorageAnalysis(primary.FullPath, Views.Dialogs.StorageAnalysisInitialTab.SpaceBreakdown)
			));
			_ = analysisSub.Items.Add(CreateActionItem(
				"查找重复文件...",
				null,
				IconNameEnum.CopySelect_Regular,
				() => vm.ShowStorageAnalysis(primary.FullPath, Views.Dialogs.StorageAnalysisInitialTab.DuplicateFinder)
			));
		}

		List<string> selectedFolderPaths = [];
		foreach (FileEntry item in selected) {
			if (item.Kind == FileEntryKind.Directory && !string.IsNullOrWhiteSpace(item.FullPath)) {
				selectedFolderPaths.Add(item.FullPath);
			}
		}
		if (selectedFolderPaths.Count > 0) {
			string calcLabel = selectedFolderPaths.Count == 1
				? "计算此文件夹大小"
				: $"计算所选 {selectedFolderPaths.Count} 个文件夹大小";
			_ = analysisSub.Items.Add(CreateActionItem(
				calcLabel,
				null,
				IconNameEnum.Calculator_Regular,
				() => _ = vm.CalculateSelectedOrSpecificFoldersAsync(selectedFolderPaths)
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
				? $"计算文件哈希 ({algoShort})"
				: $"计算所选 {selectedFileCount} 个文件哈希 ({algoShort})";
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

		if (analysisSub.Items.Count > 0) {
			_ = menu.Items.Add(analysisSub);
		}

		// 5. 重命名 / 批量重命名 | 安全隔离 | 删除 / 永久删除...
		if (canMutateSelected) {
			_ = menu.Items.Add(new Separator());
			if (isSingle) {
				_ = menu.Items.Add(CreateActionItem("重命名", "F2", IconNameEnum.Rename_Regular, vm.RequestRenameSelectedEntry));
				_ = menu.Items.Add(CreateActionItem("批量重命名...", "Ctrl+M", null, () => _ = vm.ShowBatchRenameForSelectionAsync()));
			} else {
				_ = menu.Items.Add(CreateActionItem(
					$"批量重命名 ({selected.Count} 项)...",
					"F2",
					IconNameEnum.Rename_Regular,
					() => _ = vm.ShowBatchRenameForSelectionAsync()
				));
			}

			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"删除（移入回收站）",
				"Delete",
				IconNameEnum.Delete_Regular,
				() => _ = vm.DeleteSelectionAsync(permanent: false)
			));
			_ = menu.Items.Add(CreateActionItem(
				"永久删除...",
				"Shift+Delete",
				IconNameEnum.Delete_Regular,
				() => _ = vm.DeleteSelectionAsync(permanent: true),
				isDestructiveAction: true
			));
		}

		// 6. 系统 Explorer 定位、原生属性与第二轨 Win32 系统菜单
		List<string> allSelectedPaths = new(selected.Count);
		foreach (FileEntry item in selected) {
			if (!string.IsNullOrWhiteSpace(item.FullPath)) {
				allSelectedPaths.Add(item.FullPath);
			}
		}

		if (!isInArchive && allSelectedPaths.Count > 0) {
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"在系统资源管理器中定位",
				null,
				IconNameEnum.FolderOpen_Regular,
				() => vm.RevealPathInSystemExplorer(primary.FullPath, selectTarget: primary.Kind != FileEntryKind.Drive)
			));
			_ = menu.Items.Add(CreateActionItem(
				"属性",
				"Alt+Enter",
				IconNameEnum.Info_Regular,
				() => vm.ShowPropertiesForPath(primary.FullPath)
			));

			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"系统菜单 (7-Zip / Git)...",
				"Shift+右键",
				IconNameEnum.MoreHorizontal_Regular,
				() => {
					_ = uiDispatcher.BeginInvoke(DispatcherPriority.Input, () => {
						vm.ShowNativeShellMenu(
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

	public static ContextMenu BuildDetailsBlankAreaMenu(
		UIElement placementTarget,
		Dispatcher uiDispatcher,
		MainWindowViewModel vm,
		Point screenPixelPoint
	) {
		ContextMenu menu = CreateBasePopupMenu(placementTarget);
		string? localDir = vm.CurrentLocalDirectoryPath;
		bool isLocalDir = vm.CanModifyCurrentDirectory && !string.IsNullOrEmpty(localDir);

		if (vm.CurrentLocation.Kind == LocationKind.RecycleBin) {
			bool hasAnyInTab = vm.CurrentEntries.Length > 0;
			MenuItem restoreAllItem = CreateActionItem(
				"还原所有项目",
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
				() => _ = vm.EmptyRecycleBinWithConfirmAsync()
			);
			emptyItem.IsEnabled = hasAnyInTab || RecycleBinService.Instance.QuerySummary().HasItems;
			_ = menu.Items.Add(emptyItem);
			_ = menu.Items.Add(new Separator());
		}

		_ = menu.Items.Add(CreateActionItem("刷新", "F5", IconNameEnum.ArrowClockwise_Regular, () => vm.RefreshCommand.Execute(null)));
		if (vm.CurrentLocation.Kind != LocationKind.ThisPc) {
			_ = menu.Items.Add(CreateActionItem(
				"计算文件夹大小",
				"Shift+F5",
				IconNameEnum.Calculator_Regular,
				() => _ = vm.CalculateAllFolderSizesInActiveTabAsync()
			));
		}
		if (isLocalDir && localDir is not null) {
			_ = menu.Items.Add(CreateActionItem(
				"空间占用下钻分析...",
				"Ctrl+Shift+D",
				IconNameEnum.DataPie_Regular,
				() => vm.ShowStorageAnalysis(localDir, Views.Dialogs.StorageAnalysisInitialTab.SpaceBreakdown)
			));
			_ = menu.Items.Add(CreateActionItem(
				"查找此目录重复文件...",
				null,
				IconNameEnum.CopySelect_Regular,
				() => vm.ShowStorageAnalysis(localDir, Views.Dialogs.StorageAnalysisInitialTab.DuplicateFinder)
			));
		}

		if (isLocalDir && localDir is not null) {
			ClipboardInspectionResult clip = ExplorerClipboardService.Instance.InspectClipboard();
			bool canPasteFiles = clip.Kind == ClipboardPayloadKind.FileDrop && clip.FilePaths.Count > 0;
			bool canPasteArchive = clip.Kind == ClipboardPayloadKind.ArchiveEntries && clip.ArchivePayload is not null;
			bool canPasteDirect = clip.Kind is ClipboardPayloadKind.ImageBitmap or ClipboardPayloadKind.PlainTextContent;

			string pasteTitle = clip.Kind switch {
				ClipboardPayloadKind.ArchiveEntries => "粘贴并解压自压缩包",
				ClipboardPayloadKind.FileDrop when clip.IsMoveEffect => "粘贴（移动）",
				ClipboardPayloadKind.ImageBitmap => "粘贴剪贴板图像为 PNG",
				ClipboardPayloadKind.PlainTextContent => "粘贴剪贴板文本为 TXT",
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

			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(BuildNewItemSubmenu(vm));

			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"在此处打开终端",
				null,
				IconNameEnum.WindowConsole_Regular,
				() => vm.OpenTerminalAt(localDir, TerminalKind.AutoPreferred)
			));
			_ = menu.Items.Add(BuildMoreTerminalsSubmenu(vm, localDir));

			if (!vm.CurrentLocation.IsDriveRoot) {
				bool pinned = QuickAccessService.Instance.IsPinned(localDir);
				_ = menu.Items.Add(CreateActionItem(
					pinned ? "从快速访问取消固定" : "固定当前目录到快速访问",
					null,
					pinned ? IconNameEnum.StarOff_Regular : IconNameEnum.Star_Regular,
					() => vm.ToggleQuickAccessPin(localDir)
				));
			}
		}

		if (vm.CurrentLocation.IsArchiveLocation) {
			string archFile = vm.CurrentLocation.Path;
			string stem = ArchiveFileSystemProvider.StripArchiveExtension(Path.GetFileName(archFile));
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"解压全部内容到...",
				null,
				IconNameEnum.FolderArrowRight_Regular,
				() => _ = vm.ExtractSelectedArchiveEntriesAsync(explicitDestinationDirectory: null)
			));
			_ = menu.Items.Add(CreateActionItem(
				$"解压全部到“{stem}\\”（压缩包同级）",
				null,
				IconNameEnum.FolderZip_Regular,
				() => _ = vm.ExtractArchiveToSiblingAsync(archFile, intoNamedSubfolder: true)
			));
			_ = menu.Items.Add(CreateActionItem(
				"退出压缩包并返回所在目录",
				null,
				IconNameEnum.ArrowUp_Regular,
				vm.ExitCurrentArchiveToHostDirectory
			));
		}

		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(BuildViewModeSubmenu(vm));
		if (vm.IsThumbnailsView) {
			_ = menu.Items.Add(BuildThumbnailStretchSubmenu(vm));
			_ = menu.Items.Add(CreateActionItem(
				"立即生成本目录全部缩略图",
				null,
				IconNameEnum.Image_Regular,
				vm.GenerateAllThumbnailsInActiveTab
			));
		}
		_ = menu.Items.Add(BuildSortBySubmenu(vm));
		_ = menu.Items.Add(BuildGroupBySubmenu(vm));
		_ = menu.Items.Add(BuildFolderViewRulesSubmenu(vm));
		_ = menu.Items.Add(CreateActionItem(
			"显示隐藏项目",
			null,
			vm.ShowHiddenItems ? IconNameEnum.Checkmark_Regular : IconNameEnum.Eye_Regular,
			() => vm.ToggleHiddenItemsCommand.Execute(null)
		));

		if (isLocalDir && localDir is not null) {
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"复制当前目录路径",
				null,
				IconNameEnum.Copy_Regular,
				() => {
					if (ExplorerClipboardService.Instance.SetPlainText(localDir)) {
						vm.NotifyPathCopied(localDir);
					}
				}
			));
			_ = menu.Items.Add(CreateActionItem(
				"在系统资源管理器中打开",
				null,
				IconNameEnum.FolderOpen_Regular,
				() => vm.RevealPathInSystemExplorer(localDir, selectTarget: false)
			));
			_ = menu.Items.Add(CreateActionItem(
				"属性",
				"Alt+Enter",
				IconNameEnum.Info_Regular,
				() => vm.ShowPropertiesForPath(localDir)
			));

			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"系统菜单...",
				"Shift+右键",
				IconNameEnum.MoreHorizontal_Regular,
				() => {
					_ = uiDispatcher.BeginInvoke(DispatcherPriority.Input, () => {
						vm.ShowNativeShellMenu(
							[localDir],
							screenPixelPoint,
							isFolderBackground: true,
							includeExtendedVerbs: true
						);
					});
				}
			));
		}

		return menu;
	}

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
				node.IsExpanded ? "折叠快速访问" : "展开快速访问",
				null,
				IconNameEnum.Star_Regular,
				() => _ = vm.TreeController.ToggleExpandAsync(node),
				isPrimaryAction: true
			));
			_ = menu.Items.Add(CreateActionItem(
				"在主视图打开快速访问",
				null,
				IconNameEnum.Open_Regular,
				() => _ = vm.NavigateActiveTabAsync(ExplorerLocation.QuickAccess, recordHistory: true, syncTree: false)
			));
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"配置目录树入口...",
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
				() => _ = vm.EmptyRecycleBinWithConfirmAsync()
			);
			emptyBinItem.IsEnabled = RecycleBinService.Instance.QuerySummary().HasItems;
			_ = menu.Items.Add(emptyBinItem);
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"配置目录树入口...",
				null,
				IconNameEnum.Settings_Regular,
				() => vm.ShowSettingsAtCategory(Dialogs.SettingsCategoryKeys.TreeAndList)
			));
			return menu;
		}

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
			() => _ = vm.OpenNewTab(node.Location, activate: true)
		));
		_ = menu.Items.Add(CreateActionItem(
			"在新窗口中打开",
			null,
			IconNameEnum.WindowNew_Regular,
			() => _ = Services.ExplorerWindowManager.Instance.CreateAndShowWindow(node.Location.AddressText)
		));

		if (node.CanExpand) {
			_ = menu.Items.Add(CreateActionItem(
				node.IsExpanded ? "折叠分支" : "展开分支",
				null,
				null,
				() => _ = vm.TreeController.ToggleExpandAsync(node)
			));
		}

		if (node.Location.Kind == LocationKind.LocalPath && !string.IsNullOrEmpty(node.Location.Path)) {
			string nodePath = node.Location.Path;

			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"在此处打开终端",
				null,
				IconNameEnum.WindowConsole_Regular,
				() => vm.OpenTerminalAt(nodePath, TerminalKind.AutoPreferred)
			));
			_ = menu.Items.Add(BuildMoreTerminalsSubmenu(vm, nodePath));

			_ = menu.Items.Add(CreateActionItem(
				"新建子文件夹",
				null,
				IconNameEnum.FolderAdd_Regular,
				() => _ = vm.CreateSubfolderUnderTreeNodeAsync(node)
			));

			bool isPinned = QuickAccessService.Instance.IsPinned(nodePath);
			if (node.Kind == FolderTreeNodeKind.QuickAccessPin) {
				int pinIdx = QuickAccessService.Instance.IndexOf(nodePath);
				int pinTotal = QuickAccessService.Instance.GetItems().Count;
				_ = menu.Items.Add(CreateActionItem(
					"重命名快速访问别名...",
					null,
					IconNameEnum.Rename_Regular,
					() => vm.PromptRenameQuickAccessPin(nodePath, node.Title)
				));

				MenuItem moveUpItem = CreateActionItem(
					"在快速访问中上移",
					null,
					IconNameEnum.ArrowUp_Regular,
					() => vm.MoveQuickAccessPinRelative(nodePath, -1)
				);
				moveUpItem.IsEnabled = pinIdx > 0;
				_ = menu.Items.Add(moveUpItem);

				MenuItem moveDownItem = CreateActionItem(
					"在快速访问中下移",
					null,
					IconNameEnum.ArrowDown_Regular,
					() => vm.MoveQuickAccessPinRelative(nodePath, 1)
				);
				moveDownItem.IsEnabled = pinIdx >= 0 && pinIdx < pinTotal - 1;
				_ = menu.Items.Add(moveDownItem);
			}

			_ = menu.Items.Add(CreateActionItem(
				isPinned ? "从快速访问取消固定" : "固定到快速访问",
				null,
				isPinned ? IconNameEnum.StarOff_Regular : IconNameEnum.Star_Regular,
				() => vm.ToggleQuickAccessPin(nodePath, node.Kind == FolderTreeNodeKind.QuickAccessPin ? node.Title : null)
			));

			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"计算此文件夹大小",
				null,
				IconNameEnum.Calculator_Regular,
				() => _ = vm.CalculateSelectedOrSpecificFoldersAsync([nodePath])
			));
			_ = menu.Items.Add(CreateActionItem(
				"空间占用下钻分析...",
				null,
				IconNameEnum.DataPie_Regular,
				() => vm.ShowStorageAnalysis(nodePath, Views.Dialogs.StorageAnalysisInitialTab.SpaceBreakdown)
			));
			_ = menu.Items.Add(CreateActionItem(
				"查找重复文件...",
				null,
				IconNameEnum.CopySelect_Regular,
				() => vm.ShowStorageAnalysis(nodePath, Views.Dialogs.StorageAnalysisInitialTab.DuplicateFinder)
			));
			_ = menu.Items.Add(CreateActionItem(
				"查看文件占用...",
				null,
				IconNameEnum.LockClosed_Regular,
				() => _ = vm.InspectFileLocksAsync([nodePath])
			));
			_ = menu.Items.Add(CreateActionItem(
				"复制完整路径",
				null,
				IconNameEnum.Copy_Regular,
				() => {
					if (ExplorerClipboardService.Instance.SetPlainText(nodePath)) {
						vm.NotifyPathCopied(nodePath);
					}
				}
			));

			if (node.Kind == FolderTreeNodeKind.Directory) {
				_ = menu.Items.Add(CreateActionItem(
					"删除（移入回收站）",
					null,
					IconNameEnum.Delete_Regular,
					() => _ = vm.DeleteSpecificPathAsync(nodePath, permanent: false)
				));
			}

			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"属性",
				null,
				IconNameEnum.Info_Regular,
				() => vm.ShowPropertiesForPath(nodePath)
			));
			_ = menu.Items.Add(CreateActionItem(
				"系统菜单...",
				"Shift+右键",
				IconNameEnum.MoreHorizontal_Regular,
				() => {
					_ = uiDispatcher.BeginInvoke(DispatcherPriority.Input, () => {
						vm.ShowNativeShellMenu(
							[nodePath],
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

	private static MenuItem BuildNewItemSubmenu(MainWindowViewModel vm) {
		MenuItem root = CreateSubmenuHeader("新建", IconNameEnum.Add_Regular);
		_ = root.Items.Add(CreateActionItem("文件夹", "Ctrl+Shift+N", IconNameEnum.FolderAdd_Regular, () => _ = vm.CreateNewFolderInCurrentTabAsync()));
		_ = root.Items.Add(new Separator());
		_ = root.Items.Add(CreateActionItem("文本文档 (.txt)", null, IconNameEnum.DocumentText_Regular, () => _ = vm.CreateNewFileInCurrentTabAsync("新建文本文档.txt")));
		_ = root.Items.Add(CreateActionItem("Markdown 文档 (.md)", null, IconNameEnum.Notebook_Regular, () => _ = vm.CreateNewFileInCurrentTabAsync("新建笔记.md")));
		_ = root.Items.Add(CreateActionItem("JSON 配置文件 (.json)", null, IconNameEnum.Braces_Regular, () => _ = vm.CreateNewFileInCurrentTabAsync("新建配置.json")));
		_ = root.Items.Add(CreateActionItem("PowerShell 脚本 (.ps1)", null, IconNameEnum.WindowConsole_Regular, () => _ = vm.CreateNewFileInCurrentTabAsync("新建脚本.ps1")));
		_ = root.Items.Add(CreateActionItem("批处理脚本 (.bat)", null, IconNameEnum.WindowConsole_Regular, () => _ = vm.CreateNewFileInCurrentTabAsync("新建批处理.bat")));
		return root;
	}

	private static MenuItem BuildMoreTerminalsSubmenu(MainWindowViewModel vm, string directoryPath) {
		MenuItem root = CreateSubmenuHeader("更多终端选项", null);
		_ = root.Items.Add(CreateActionItem("Windows Terminal", null, IconNameEnum.WindowConsole_Regular, () => vm.OpenTerminalAt(directoryPath, TerminalKind.WindowsTerminal)));
		_ = root.Items.Add(CreateActionItem("PowerShell", null, IconNameEnum.WindowConsole_Regular, () => vm.OpenTerminalAt(directoryPath, TerminalKind.PowerShell)));
		_ = root.Items.Add(CreateActionItem("命令提示符 (CMD)", null, IconNameEnum.WindowConsole_Regular, () => vm.OpenTerminalAt(directoryPath, TerminalKind.CommandPrompt)));
		_ = root.Items.Add(new Separator());
		_ = root.Items.Add(CreateActionItem("以管理员身份打开终端", null, IconNameEnum.Shield_Regular, () => vm.OpenTerminalAt(directoryPath, TerminalKind.ElevatedTerminal)));
		return root;
	}

	private static MenuItem BuildCopyPathSubmenu(MainWindowViewModel vm, IReadOnlyList<FileEntry> selected) {
		MenuItem root = CreateSubmenuHeader("复制路径与名称", IconNameEnum.Copy_Regular);
		_ = root.Items.Add(CreateActionItem("复制完整路径", "Ctrl+Shift+C", IconNameEnum.Copy_Regular, () => vm.CopyFormattedPathsToClipboard(PathCopyFormat.FullPath)));
		_ = root.Items.Add(CreateActionItem("复制正斜杠路径 (/)", null, null, () => vm.CopyFormattedPathsToClipboard(PathCopyFormat.ForwardSlashFullPath)));
		_ = root.Items.Add(CreateActionItem("复制名称", null, null, () => vm.CopyFormattedPathsToClipboard(PathCopyFormat.NameOnly)));

		bool hasAnyFile = false;
		foreach (FileEntry item in selected) {
			if (!item.IsDirectoryLike) {
				hasAnyFile = true;
				break;
			}
		}
		if (hasAnyFile) {
			_ = root.Items.Add(CreateActionItem("复制主文件名（不含扩展名）", null, null, () => vm.CopyFormattedPathsToClipboard(PathCopyFormat.StemWithoutExtension)));
		}

		_ = root.Items.Add(CreateActionItem("复制所在目录路径", null, null, () => vm.CopyFormattedPathsToClipboard(PathCopyFormat.ParentDirectory)));
		return root;
	}

	public static ContextMenu BuildTopToolbarViewMenu(UIElement placementTarget, MainWindowViewModel vm) {
		ContextMenu menu = new() {
			PlacementTarget = placementTarget,
			Placement = PlacementMode.Bottom,
		};

		PopulateViewModeChoiceItems(menu.Items, vm);
		if (vm.CurrentLocation.Kind != LocationKind.ThisPc) {
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(BuildThumbnailStretchSubmenu(vm));
			_ = menu.Items.Add(CreateActionItem(
				"立即生成本目录全部缩略图",
				null,
				IconNameEnum.Image_Regular,
				vm.GenerateAllThumbnailsInActiveTab
			));
			_ = menu.Items.Add(CreateActionItem(
				"缩略图与缓存设置...",
				null,
				IconNameEnum.Settings_Regular,
				() => vm.ShowSettingsAtCategory(Dialogs.SettingsCategoryKeys.Thumbnails)
			));
		}
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(BuildGroupBySubmenu(vm));
		_ = menu.Items.Add(BuildSortBySubmenu(vm));
		_ = menu.Items.Add(new Separator());
		PopulateFolderViewRuleItems(menu.Items, vm);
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
			"Ctrl+Shift+1",
			curMode == ExplorerViewMode.Details ? IconNameEnum.Checkmark_Regular : IconNameEnum.AppsListDetail_Regular,
			() => vm.SetViewMode(ExplorerViewMode.Details)
		));

		int curThumbSize = vm.ThumbnailCardSize;
		bool isThumbs = curMode == ExplorerViewMode.Thumbnails;

		void AddThumbPreset(string label, string? gesture, int sizePx, int matchLo, int matchHi) {
			bool active = isThumbs && curThumbSize >= matchLo && curThumbSize <= matchHi;
			_ = items.Add(CreateActionItem(
				label,
				gesture,
				active ? IconNameEnum.Checkmark_Regular : IconNameEnum.Grid_Regular,
				() => vm.SetThumbnailPresetSize(sizePx)
			));
		}

		AddThumbPreset("小缩略图 (96 px)", null, 96, 96, 119);
		AddThumbPreset("标准缩略图 (144 px)", "Ctrl+Shift+2", 144, 120, 176);
		AddThumbPreset("大缩略图 (208 px)", null, 208, 177, 244);
		AddThumbPreset("最大缩略图 (280 px)", null, 280, 245, 280);
	}

	private static MenuItem BuildThumbnailStretchSubmenu(MainWindowViewModel vm) {
		MenuItem root = CreateSubmenuHeader("缩略图填充模式", IconNameEnum.Crop_Regular);
		ThumbnailStretchMode cur = AppSettingsService.Instance.Model.ThumbnailStretchMode;

		void AddStretchOption(string label, ThumbnailStretchMode mode) {
			_ = root.Items.Add(CreateActionItem(
				label,
				null,
				cur == mode ? IconNameEnum.Checkmark_Regular : null,
				() => vm.SetThumbnailStretchMode(mode)
			));
		}

		AddStretchOption("等比裁剪铺满 (StretchToFill · 默认)", ThumbnailStretchMode.UniformToFill);
		AddStretchOption("等比完整适应 (Uniform)", ThumbnailStretchMode.Uniform);
		AddStretchOption("非等比拉伸铺满 (Fill)", ThumbnailStretchMode.Fill);
		AddStretchOption("仅缩小不放大 (ScaleDown)", ThumbnailStretchMode.ScaleDown);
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
			isSingle ? "还原此项目" : $"还原所选 {selected.Count} 个项目",
			"Enter",
			IconNameEnum.DeleteArrowBack_Regular,
			() => _ = vm.RestoreSelectedRecycleBinItemsAsync(),
			isPrimaryAction: true
		));

		if (isSingle && RecycleBinService.Instance.TryGetMetadata(primary.FullPath, out RecycleBinEntryMetadata meta)) {
			if (!string.IsNullOrEmpty(meta.OriginalDirectory) && Directory.Exists(meta.OriginalDirectory)) {
				_ = menu.Items.Add(CreateActionItem(
					"打开原所在文件夹",
					null,
					IconNameEnum.FolderOpen_Regular,
					() => _ = vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(meta.OriginalDirectory), recordHistory: true, syncTree: true)
				));
			}
			_ = menu.Items.Add(CreateActionItem(
				"复制原完整路径",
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
			isSingle ? "彻底永久删除" : $"彻底永久删除 {selected.Count} 个项目",
			"Delete",
			IconNameEnum.Delete_Regular,
			() => _ = vm.PermanentDeleteSelectedRecycleBinItemsAsync()
		));
		_ = menu.Items.Add(CreateActionItem(
			"清空回收站...",
			null,
			IconNameEnum.BinRecycle_Regular,
			() => _ = vm.EmptyRecycleBinWithConfirmAsync()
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

		AddGroupItem("无（不分组）", FileGroupBy.None);
		_ = root.Items.Add(new Separator());

		if (isThisPc) {
			AddGroupItem("驱动器类型（设备和驱动器 / 网络位置）", FileGroupBy.DriveType);
			AddGroupItem("文件系统（NTFS / exFAT）", FileGroupBy.Type);
			AddGroupItem("总容量", FileGroupBy.Size);
			AddGroupItem("名称首字母", FileGroupBy.NameInitial);
		} else if (vm.CurrentLocation.Kind == LocationKind.RecycleBin) {
			AddGroupItem("删除日期（今天 / 昨天 / 上周...）", FileGroupBy.ModifiedTime);
			AddGroupItem("原所在文件夹", FileGroupBy.ParentDirectory);
			AddGroupItem("类型", FileGroupBy.Type);
			AddGroupItem("大小分级", FileGroupBy.Size);
			AddGroupItem("名称首字母", FileGroupBy.NameInitial);
		} else {
			AddGroupItem("修改日期（今天 / 昨天 / 上周...）", FileGroupBy.ModifiedTime);
			AddGroupItem("创建日期", FileGroupBy.CreatedTime);
			AddGroupItem("类型", FileGroupBy.Type);
			AddGroupItem("大小分级", FileGroupBy.Size);
			AddGroupItem("名称首字母", FileGroupBy.NameInitial);
			if (vm.IsShowingSearchResults) {
				AddGroupItem("所在文件夹", FileGroupBy.ParentDirectory);
			}
		}

		if (curGroup.IsGrouped) {
			_ = root.Items.Add(new Separator());
			_ = root.Items.Add(CreateActionItem(
				"分组递增 (升序)",
				null,
				curGroup.Ascending ? IconNameEnum.Checkmark_Regular : IconNameEnum.ArrowSortUp_Regular,
				() => vm.SetGrouping(curGroup.GroupBy, ascendingOverride: true)
			));
			_ = root.Items.Add(CreateActionItem(
				"分组递减 (降序)",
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

		_ = items.Add(CreateActionItem(
			"启用文件夹视图规则自动匹配",
			null,
			rulesEnabled ? IconNameEnum.Checkmark_Regular : null,
			vm.ToggleFolderViewRulesMasterSwitch
		));

		_ = items.Add(new Separator());
		_ = items.Add(CreateActionItem(
			vm.HasMatchedFolderViewRule ? "覆盖保存当前目录视图规则" : "保存为当前目录专属视图",
			"Ctrl+Shift+V",
			IconNameEnum.Save_Regular,
			vm.SaveCurrentViewAsFolderRule,
			isPrimaryAction: true
		));
		_ = items.Add(CreateActionItem(
			"编辑当前目录视图规则（路径/通配/子目录）...",
			null,
			IconNameEnum.Edit_Regular,
			vm.PromptEditCurrentFolderViewRule
		));

		MenuItem revertItem = CreateActionItem(
			"还原当前文件夹视图",
			null,
			IconNameEnum.ArrowCounterclockwise_Regular,
			vm.RevertCurrentFolderViewToProfile
		);
		revertItem.IsEnabled = vm.ActiveTab?.HasAdHocViewTweaks == true;
		_ = items.Add(revertItem);

		if (vm.HasMatchedFolderViewRule) {
			_ = items.Add(CreateActionItem(
				$"移除专属规则“{vm.ActiveTab?.MatchedFolderViewRuleTitle}”",
				null,
				IconNameEnum.Delete_Regular,
				vm.RemoveCurrentMatchedFolderRule
			));
		}

		_ = items.Add(new Separator());
		_ = items.Add(CreateActionItem(
			isThisPc ? "将当前视图设为“此电脑”默认" : "将当前视图与列宽设为全局默认",
			null,
			IconNameEnum.CheckmarkCircle_Regular,
			vm.SaveCurrentViewAsGlobalDefault
		));
		_ = items.Add(CreateActionItem(
			"管理所有文件夹视图...",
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
			AddSortColItem("盘符 (C: → Z:)", FileSortColumn.Name);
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
				=> ("递增 (小 → 大)", "递减 (大 → 小)"),
			FileSortColumn.ModifiedTime or FileSortColumn.CreatedTime
				=> ("递增 (旧 → 新)", "递减 (新 → 旧)"),
			_ => isThisPc ? ("递增 (C → Z)", "递减 (Z → C)") : ("递增 (A → Z)", "递减 (Z → A)"),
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

	private static ContextMenu CreateBasePopupMenu(UIElement placementTarget) {
		return new ContextMenu {
			PlacementTarget = placementTarget,
			Placement = PlacementMode.MousePoint,
		};
	}

	private static MenuItem CreateSubmenuHeader(string title, IconNameEnum? icon) {
		return new MenuItem {
			Header = new TextBlock {
				Text = title,
				FontSize = 12.0,
			},
			Icon = icon is IconNameEnum ic ? new IconView { Icon = ic, FontSize = 16.0 } : null,
		};
	}

	private static MenuItem CreateActionItem(
		string title,
		string? gesture,
		IconNameEnum? icon,
		Action onClick,
		bool isPrimaryAction = false,
		bool isDestructiveAction = false
	) {
		System.Windows.Media.Brush? dangerBrush = isDestructiveAction
			? Application.Current?.TryFindResource("Brush.Danger") as System.Windows.Media.Brush
			: null;
		TextBlock headerText = new() {
			Text = title,
			FontSize = 12.0,
			FontWeight = isPrimaryAction ? FontWeights.SemiBold : FontWeights.Normal,
		};
		if (dangerBrush is not null) {
			headerText.Foreground = dangerBrush;
		}
		IconView? iconView = icon is IconNameEnum ic
			? new IconView { Icon = ic, FontSize = 16.0 }
			: null;
		if (iconView is not null && dangerBrush is not null) {
			iconView.Foreground = dangerBrush;
		}
		MenuItem item = new() {
			Header = headerText,
			InputGestureText = gesture ?? string.Empty,
			Icon = iconView,
		};
		item.Click += (_, _) => onClick();
		return item;
	}
}
