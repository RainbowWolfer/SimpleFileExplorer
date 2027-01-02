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
				"缩略图与瀑布流设置...",
				null,
				IconNameEnum.Settings_Regular,
				() => vm.ShowSettingsAtCategory(Dialogs.SettingsCategoryKeys.Thumbnails)
			));
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				"生成全部缩略图",
				null,
				IconNameEnum.Image_Regular,
				vm.GenerateAllThumbnailsInActiveTab
			));
		} else {
			if (vm.CurrentViewMode == ExplorerViewMode.Thumbnails) {
				_ = menu.Items.Add(new Separator());
				_ = menu.Items.Add(BuildThisPcThumbnailSizeSubmenu(vm));
			}
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(BuildThisPcDisplayOptionsSubmenu(vm));
		}
		return menu;
	}

	public static ContextMenu BuildTopToolbarFolderViewRulesMenu(UIElement placementTarget, MainWindowViewModel vm) {
		ContextMenu menu = new() {
			PlacementTarget = placementTarget,
			Placement = PlacementMode.Bottom,
		};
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
				GetShortcutGesture(ShortcutActionIds.ToolsCalcFolderSizes),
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
				GetShortcutGesture(ShortcutActionIds.ViewDetails),
				curMode == ExplorerViewMode.Details ? IconNameEnum.Checkmark_Regular : IconNameEnum.AppsListDetail_Regular,
				() => vm.SetViewMode(ExplorerViewMode.Details)
			));
			_ = items.Add(CreateActionItem(
				"缩略图卡片",
				GetShortcutGesture(ShortcutActionIds.ViewThumbnails),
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
			GetShortcutGesture(ShortcutActionIds.FileDelete),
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

		void AddGroupItem(string label, FileGroupBy groupBy, string? actionId = null) {
			IconNameEnum? check = curGroup.GroupBy == groupBy ? IconNameEnum.Checkmark_Regular : null;
			string? gesture = actionId is not null ? GetShortcutGesture(actionId) : null;
			_ = root.Items.Add(CreateActionItem(label, gesture, check, () => vm.SetGrouping(groupBy)));
		}

		AddGroupItem("不分组", FileGroupBy.None, ShortcutActionIds.ViewGroupNone);
		_ = root.Items.Add(new Separator());

		if (isThisPc) {
			AddGroupItem("驱动器类型", FileGroupBy.DriveType);
			AddGroupItem("文件系统", FileGroupBy.Type, ShortcutActionIds.ViewGroupType);
			AddGroupItem("总容量", FileGroupBy.Size, ShortcutActionIds.ViewGroupSize);
			AddGroupItem("名称首字母", FileGroupBy.NameInitial);
		} else if (vm.CurrentLocation.Kind == LocationKind.RecycleBin) {
			AddGroupItem("删除日期", FileGroupBy.ModifiedTime, ShortcutActionIds.ViewGroupModified);
			AddGroupItem("原所在文件夹", FileGroupBy.ParentDirectory, ShortcutActionIds.ViewGroupParentDir);
			AddGroupItem("类型", FileGroupBy.Type, ShortcutActionIds.ViewGroupType);
			AddGroupItem("大小分级", FileGroupBy.Size, ShortcutActionIds.ViewGroupSize);
			AddGroupItem("名称首字母", FileGroupBy.NameInitial);
		} else {
			AddGroupItem("修改日期", FileGroupBy.ModifiedTime, ShortcutActionIds.ViewGroupModified);
			AddGroupItem("创建日期", FileGroupBy.CreatedTime);
			AddGroupItem("类型", FileGroupBy.Type, ShortcutActionIds.ViewGroupType);
			AddGroupItem("大小分级", FileGroupBy.Size, ShortcutActionIds.ViewGroupSize);
			AddGroupItem("名称首字母", FileGroupBy.NameInitial);
			if (vm.IsShowingSearchResults || vm.IsBranchViewActive) {
				AddGroupItem("所在文件夹", FileGroupBy.ParentDirectory, ShortcutActionIds.ViewGroupParentDir);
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
			_ = root.Items.Add(CreateActionItem("展开所有分组", GetShortcutGesture(ShortcutActionIds.ViewGroupsExpandAll), null, () => vm.SetAllGroupsCollapsed(false)));
			_ = root.Items.Add(CreateActionItem("折叠所有分组", GetShortcutGesture(ShortcutActionIds.ViewGroupsCollapseAll), null, () => vm.SetAllGroupsCollapsed(true)));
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
		bool isThisPc = vm.CurrentLocation.Kind == LocationKind.ThisPc;

		if (isThisPc) {
			_ = items.Add(CreateActionItem(
				"设为“此电脑”默认",
				GetShortcutGesture(ShortcutActionIds.ViewSaveFolderRule),
				IconNameEnum.CheckmarkCircle_Regular,
				vm.SaveCurrentViewAsGlobalDefault,
				isPrimaryAction: true
			));
			MenuItem thisPcRevertItem = CreateActionItem(
				"还原默认视图",
				GetShortcutGesture(ShortcutActionIds.ViewRevertFolderRule),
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
			vm.HasMatchedFolderViewRule ? "更新视图规则" : "保存视图规则",
			GetShortcutGesture(ShortcutActionIds.ViewSaveFolderRule),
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
			GetShortcutGesture(ShortcutActionIds.ViewRevertFolderRule),
			IconNameEnum.ArrowCounterclockwise_Regular,
			vm.RevertCurrentFolderViewToProfile
		);
		revertItem.IsEnabled = vm.ActiveTab?.HasAdHocViewTweaks == true;
		_ = items.Add(revertItem);

		if (vm.HasMatchedFolderViewRule) {
			if (vm.IsMatchedRuleScopeEditable) {
				MenuItem scopeSub = CreateSubmenuHeader("匹配范围", IconNameEnum.Folder_Regular);
				FolderRuleMatchScope curScope = vm.MatchedRuleMatchScope;
				void AddScopeItem(string label, FolderRuleMatchScope scope) => _ = scopeSub.Items.Add(CreateActionItem(
					label,
					null,
					curScope == scope ? IconNameEnum.Checkmark_Regular : null,
					() => vm.SetMatchedRuleMatchScope(scope)
				));
				AddScopeItem("仅当前目录", FolderRuleMatchScope.ThisFolderOnly);
				AddScopeItem("当前及子文件夹", FolderRuleMatchScope.ThisFolderAndSubfolders);
				AddScopeItem("仅子文件夹", FolderRuleMatchScope.SubfoldersOnly);
				_ = items.Add(scopeSub);
			}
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

		void AddSortColItem(string label, FileSortColumn col, string? actionId = null) {
			IconNameEnum? check = currentSort.Column == col ? IconNameEnum.Checkmark_Regular : null;
			string? gesture = actionId is not null ? GetShortcutGesture(actionId) : null;
			_ = root.Items.Add(CreateActionItem(label, gesture, check, () => vm.SetExplicitSort(col, currentSort.Ascending)));
		}

		if (isThisPc) {
			AddSortColItem("盘符", FileSortColumn.Name, ShortcutActionIds.ViewSortName);
			AddSortColItem("文件系统", FileSortColumn.Type, ShortcutActionIds.ViewSortType);
			AddSortColItem("总大小", FileSortColumn.Size, ShortcutActionIds.ViewSortSize);
			AddSortColItem("可用空间", FileSortColumn.DriveFreeSpace);
		} else if (vm.CurrentLocation.Kind == LocationKind.RecycleBin) {
			AddSortColItem("名称", FileSortColumn.Name, ShortcutActionIds.ViewSortName);
			AddSortColItem("原位置", FileSortColumn.ParentPath);
			AddSortColItem("删除日期", FileSortColumn.ModifiedTime, ShortcutActionIds.ViewSortModified);
			AddSortColItem("大小", FileSortColumn.Size, ShortcutActionIds.ViewSortSize);
			AddSortColItem("类型", FileSortColumn.Type, ShortcutActionIds.ViewSortType);
		} else {
			AddSortColItem("名称", FileSortColumn.Name, ShortcutActionIds.ViewSortName);
			if (vm.IsShowingSearchResults || vm.IsBranchViewActive) {
				AddSortColItem("路径", FileSortColumn.ParentPath);
			}
			AddSortColItem("类型", FileSortColumn.Type, ShortcutActionIds.ViewSortType);
			AddSortColItem("大小", FileSortColumn.Size, ShortcutActionIds.ViewSortSize);
			AddSortColItem("修改日期", FileSortColumn.ModifiedTime, ShortcutActionIds.ViewSortModified);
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

}
