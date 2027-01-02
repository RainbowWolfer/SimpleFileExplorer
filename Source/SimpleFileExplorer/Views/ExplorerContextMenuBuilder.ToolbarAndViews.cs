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
				AppStrings.ViewMenu_ThumbWaterfallSettings,
				null,
				IconNameEnum.Settings_Regular,
				() => vm.ShowSettingsAtCategory(Dialogs.SettingsCategoryKeys.Thumbnails)
			));
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Ctx_GenerateAllThumbnails,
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
				AppStrings.Ctx_CalcFolderSizes,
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
		MenuItem root = CreateSubmenuHeader(AppStrings.ViewMenu_Layout, vm.ViewModeButtonIcon);
		PopulateViewModeChoiceItems(root.Items, vm);
		return root;
	}

	private static void PopulateViewModeChoiceItems(ItemCollection items, MainWindowViewModel vm) {
		bool isThisPc = vm.CurrentLocation.Kind == LocationKind.ThisPc;
		ExplorerViewMode curMode = vm.CurrentViewMode;

		if (isThisPc) {
			_ = items.Add(CreateActionItem(
				AppStrings.ViewMenu_ThisPcWideBars,
				null,
				curMode == ExplorerViewMode.ThisPcContentBars ? IconNameEnum.Checkmark_Regular : IconNameEnum.HardDrive_Regular,
				() => vm.SetViewMode(ExplorerViewMode.ThisPcContentBars)
			));
			_ = items.Add(CreateActionItem(
				AppStrings.ViewMenu_ThisPcCompactTiles,
				null,
				curMode == ExplorerViewMode.ThisPcTiles ? IconNameEnum.Checkmark_Regular : IconNameEnum.Apps_Regular,
				() => vm.SetViewMode(ExplorerViewMode.ThisPcTiles)
			));
			_ = items.Add(CreateActionItem(
				AppStrings.ViewMenu_DetailsTable,
				GetShortcutGesture(ShortcutActionIds.ViewDetails),
				curMode == ExplorerViewMode.Details ? IconNameEnum.Checkmark_Regular : IconNameEnum.AppsListDetail_Regular,
				() => vm.SetViewMode(ExplorerViewMode.Details)
			));
			_ = items.Add(CreateActionItem(
				AppStrings.ViewMenu_ThumbnailCards,
				GetShortcutGesture(ShortcutActionIds.ViewThumbnails),
				curMode == ExplorerViewMode.Thumbnails ? IconNameEnum.Checkmark_Regular : IconNameEnum.Grid_Regular,
				() => vm.SetViewMode(ExplorerViewMode.Thumbnails)
			));
			return;
		}

		_ = items.Add(CreateActionItem(
			AppStrings.ViewMenu_DetailsTable,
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
			AppStrings.ViewMenu_WaterfallGallery,
			GetShortcutGesture(ShortcutActionIds.ViewWaterfall),
			curMode == ExplorerViewMode.Waterfall ? IconNameEnum.Checkmark_Regular : IconNameEnum.Board_Regular,
			() => vm.SetViewMode(ExplorerViewMode.Waterfall)
		));
	}

	private static MenuItem BuildWaterfallOptionsSubmenu(MainWindowViewModel vm) {
		MenuItem root = CreateSubmenuHeader(AppStrings.ViewMenu_WaterfallOptions, IconNameEnum.Board_Regular);
		AppSettingsModel settings = AppSettingsService.Instance.Model;

		_ = root.Items.Add(CreateActionItem(
			AppStrings.ViewMenu_WaterfallHorizontal,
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
			AppStrings.ViewMenu_WaterfallVertical,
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
			AppStrings.ViewMenu_WaterfallHoverCaption,
			null,
			vm.CurrentWaterfallLabelMode == WaterfallLabelMode.HoverOverlay ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetWaterfallLabelMode(WaterfallLabelMode.HoverOverlay)
		));
		_ = root.Items.Add(CreateActionItem(
			AppStrings.ViewMenu_WaterfallBottomCaption,
			null,
			vm.CurrentWaterfallLabelMode == WaterfallLabelMode.AlwaysBottom ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetWaterfallLabelMode(WaterfallLabelMode.AlwaysBottom)
		));

		_ = root.Items.Add(new Separator());
		MenuItem gifSub = CreateSubmenuHeader(AppStrings.ViewMenu_GifPlayback, IconNameEnum.Gif_Regular);
		void AddGifOpt(string label, WaterfallMediaPlaybackMode mode) => _ = gifSub.Items.Add(CreateActionItem(
			label,
			null,
			settings.WaterfallGifPlaybackMode == mode ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetWaterfallGifPlaybackMode(mode)
		));
		AddGifOpt(AppStrings.ViewMenu_PlaybackAutoVisible, WaterfallMediaPlaybackMode.AutoPlayVisible);
		AddGifOpt(AppStrings.ViewMenu_PlaybackHover, WaterfallMediaPlaybackMode.Hover);
		AddGifOpt(AppStrings.ViewMenu_PlaybackOff, WaterfallMediaPlaybackMode.Off);
		_ = root.Items.Add(gifSub);

		MenuItem vidSub = CreateSubmenuHeader(AppStrings.ViewMenu_VideoPreview, IconNameEnum.Play_Regular);
		void AddVidOpt(string label, WaterfallMediaPlaybackMode mode) => _ = vidSub.Items.Add(CreateActionItem(
			label,
			null,
			settings.WaterfallVideoPlaybackMode == mode ? IconNameEnum.Checkmark_Regular : null,
			() => vm.SetWaterfallVideoPlaybackMode(mode)
		));
		AddVidOpt(AppStrings.ViewMenu_PlaybackHover, WaterfallMediaPlaybackMode.Hover);
		AddVidOpt(AppStrings.ViewMenu_PlaybackAutoVisible, WaterfallMediaPlaybackMode.AutoPlayVisible);
		AddVidOpt(AppStrings.ViewMenu_PlaybackOff, WaterfallMediaPlaybackMode.Off);
		_ = root.Items.Add(vidSub);

		_ = root.Items.Add(new Separator());
		(int Size, string Label)[] sizePresets = [
			(140, AppStrings.ViewMenu_SizeCompact140),
			(200, AppStrings.ViewMenu_SizeStandard200),
			(260, AppStrings.ViewMenu_SizeComfort260),
			(340, AppStrings.ViewMenu_SizeLarge340),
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
		MenuItem root = CreateSubmenuHeader(AppStrings.ViewMenu_CardSize, IconNameEnum.Grid_Regular);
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
				LocalizationManager.FormatText(AppStrings.ViewMenu_CustomSizeFormat, curW, curH),
				null,
				IconNameEnum.Checkmark_Regular,
				() => vm.SetThisPcThumbnailCardSize(curW, curH)
			));
		}
		return root;
	}

	private static MenuItem BuildDefaultThumbnailSizeSubmenu(MainWindowViewModel vm) {
		MenuItem root = CreateSubmenuHeader(AppStrings.ViewMenu_DefaultThumbSize, IconNameEnum.Grid_Regular);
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
				LocalizationManager.FormatText(AppStrings.ViewMenu_CustomSizeFormat, curDefW, curDefH),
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
				LocalizationManager.FormatText(AppStrings.ViewMenu_SetCurrentSizeAsDefaultFormat, curW, curH),
				null,
				IconNameEnum.Pin_Regular,
				() => vm.SetDefaultThumbnailCardSize(curW, curH)
			));
		}

		return root;
	}

	private static MenuItem BuildThumbnailStretchSubmenu(MainWindowViewModel vm) {
		MenuItem root = CreateSubmenuHeader(AppStrings.ViewMenu_ThumbStretchMode, IconNameEnum.Crop_Regular);
		ThumbnailStretchMode cur = vm.CurrentThumbnailStretchMode;

		void AddStretchOption(string label, ThumbnailStretchMode mode) => _ = root.Items.Add(CreateActionItem(
				label,
				null,
				cur == mode ? IconNameEnum.Checkmark_Regular : null,
				() => vm.SetThumbnailStretchMode(mode)
			));

		AddStretchOption(AppStrings.ViewMenu_StretchUniformToFill, ThumbnailStretchMode.UniformToFill);
		AddStretchOption(AppStrings.ViewMenu_StretchUniform, ThumbnailStretchMode.Uniform);
		AddStretchOption(AppStrings.ViewMenu_StretchFill, ThumbnailStretchMode.Fill);
		AddStretchOption(AppStrings.ViewMenu_StretchScaleDown, ThumbnailStretchMode.ScaleDown);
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
			isSingle ? AppStrings.Ctx_Recycle_RestoreItem : LocalizationManager.FormatText(AppStrings.Ctx_Recycle_RestoreSelectedFormat, selected.Count.ToString("N0")),
			"Enter",
			IconNameEnum.DeleteArrowBack_Regular,
			() => _ = vm.RestoreSelectedRecycleBinItemsAsync(),
			isPrimaryAction: true
		));

		if (isSingle && RecycleBinService.Instance.TryGetMetadata(primary.FullPath, out RecycleBinEntryMetadata meta)) {
			if (!string.IsNullOrEmpty(meta.OriginalDirectory) && Directory.Exists(meta.OriginalDirectory)) {
				_ = menu.Items.Add(CreateActionItem(
					AppStrings.Ctx_Recycle_OpenOriginalLocation,
					null,
					IconNameEnum.FolderOpen_Regular,
					() => _ = vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(meta.OriginalDirectory), recordHistory: true, syncTree: true)
				));
			}
			_ = menu.Items.Add(CreateActionItem(
				AppStrings.Ctx_Recycle_CopyOriginalPath,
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
			isSingle ? AppStrings.Shortcut_Title_FileDeletePermanent : LocalizationManager.FormatText(AppStrings.Ctx_Recycle_DeleteSelectedPermFormat, selected.Count.ToString("N0")),
			GetShortcutGesture(ShortcutActionIds.FileDelete),
			IconNameEnum.Delete_Regular,
			() => _ = vm.PermanentDeleteSelectedRecycleBinItemsAsync(),
			isDestructiveAction: true
		));
		_ = menu.Items.Add(CreateActionItem(
			AppStrings.Banner_RecycleBin_EmptyEllipsis,
			null,
			IconNameEnum.BinRecycle_Regular,
			() => _ = vm.EmptyRecycleBinWithConfirmAsync(),
			isDestructiveAction: true
		));

		return menu;
	}

	private static MenuItem BuildGroupBySubmenu(MainWindowViewModel vm) {
		MenuItem root = CreateSubmenuHeader(AppStrings.Toolbar_Tooltip_GroupBy, IconNameEnum.GroupList_Regular);
		FileGroupOptions curGroup = vm.GroupOptions;
		bool isThisPc = vm.CurrentLocation.Kind == LocationKind.ThisPc;

		void AddGroupItem(string label, FileGroupBy groupBy, string? actionId = null) {
			IconNameEnum? check = curGroup.GroupBy == groupBy ? IconNameEnum.Checkmark_Regular : null;
			string? gesture = actionId is not null ? GetShortcutGesture(actionId) : null;
			_ = root.Items.Add(CreateActionItem(label, gesture, check, () => vm.SetGrouping(groupBy)));
		}

		AddGroupItem(AppStrings.GroupMenu_None, FileGroupBy.None, ShortcutActionIds.ViewGroupNone);
		_ = root.Items.Add(new Separator());

		if (isThisPc) {
			AddGroupItem(AppStrings.Group_By_DriveType, FileGroupBy.DriveType);
			AddGroupItem(AppStrings.DetailsCol_Header_FileSystem, FileGroupBy.Type, ShortcutActionIds.ViewGroupType);
			AddGroupItem(AppStrings.Group_By_TotalCapacity, FileGroupBy.Size, ShortcutActionIds.ViewGroupSize);
			AddGroupItem(AppStrings.Group_By_NameInitial, FileGroupBy.NameInitial);
		} else if (vm.CurrentLocation.Kind == LocationKind.RecycleBin) {
			AddGroupItem(AppStrings.DetailsCol_Header_DeletedDate, FileGroupBy.ModifiedTime, ShortcutActionIds.ViewGroupModified);
			AddGroupItem(AppStrings.GroupMenu_OriginalFolder, FileGroupBy.ParentDirectory, ShortcutActionIds.ViewGroupParentDir);
			AddGroupItem(AppStrings.DetailsCol_Header_Type, FileGroupBy.Type, ShortcutActionIds.ViewGroupType);
			AddGroupItem(AppStrings.GroupMenu_SizeTier, FileGroupBy.Size, ShortcutActionIds.ViewGroupSize);
			AddGroupItem(AppStrings.Group_By_NameInitial, FileGroupBy.NameInitial);
		} else {
			AddGroupItem(AppStrings.DetailsCol_Header_ModifiedDate, FileGroupBy.ModifiedTime, ShortcutActionIds.ViewGroupModified);
			AddGroupItem(AppStrings.DetailsCol_Header_CreatedDate, FileGroupBy.CreatedTime);
			AddGroupItem(AppStrings.DetailsCol_Header_Type, FileGroupBy.Type, ShortcutActionIds.ViewGroupType);
			AddGroupItem(AppStrings.GroupMenu_SizeTier, FileGroupBy.Size, ShortcutActionIds.ViewGroupSize);
			AddGroupItem(AppStrings.Group_By_NameInitial, FileGroupBy.NameInitial);
			if (vm.IsShowingSearchResults || vm.IsBranchViewActive) {
				AddGroupItem(AppStrings.GroupMenu_ContainingFolder, FileGroupBy.ParentDirectory, ShortcutActionIds.ViewGroupParentDir);
			}
		}

		if (curGroup.IsGrouped) {
			_ = root.Items.Add(new Separator());
			_ = root.Items.Add(CreateActionItem(
				AppStrings.GroupMenu_Ascending,
				null,
				curGroup.Ascending ? IconNameEnum.Checkmark_Regular : IconNameEnum.ArrowSortUp_Regular,
				() => vm.SetGrouping(curGroup.GroupBy, ascendingOverride: true)
			));
			_ = root.Items.Add(CreateActionItem(
				AppStrings.GroupMenu_Descending,
				null,
				!curGroup.Ascending ? IconNameEnum.Checkmark_Regular : IconNameEnum.ArrowSortDown_Regular,
				() => vm.SetGrouping(curGroup.GroupBy, ascendingOverride: false)
			));

			_ = root.Items.Add(new Separator());
			_ = root.Items.Add(CreateActionItem(AppStrings.GroupHeader_ExpandAllGroups, GetShortcutGesture(ShortcutActionIds.ViewGroupsExpandAll), null, () => vm.SetAllGroupsCollapsed(false)));
			_ = root.Items.Add(CreateActionItem(AppStrings.GroupHeader_CollapseAllGroups, GetShortcutGesture(ShortcutActionIds.ViewGroupsCollapseAll), null, () => vm.SetAllGroupsCollapsed(true)));
		}

		return root;
	}

	private static MenuItem BuildFolderViewRulesSubmenu(MainWindowViewModel vm) {
		IconNameEnum icon = vm.HasMatchedFolderViewRule ? IconNameEnum.Bookmark_Filled : IconNameEnum.Bookmark_Regular;
		MenuItem root = CreateSubmenuHeader(AppStrings.FolderRuleMenu_Title, icon);
		PopulateFolderViewRuleItems(root.Items, vm);
		return root;
	}

	private static void PopulateFolderViewRuleItems(ItemCollection items, MainWindowViewModel vm) {
		bool isThisPc = vm.CurrentLocation.Kind == LocationKind.ThisPc;

		if (isThisPc) {
			_ = items.Add(CreateActionItem(
				AppStrings.FolderRuleMenu_SetThisPcDefault,
				GetShortcutGesture(ShortcutActionIds.ViewSaveFolderRule),
				IconNameEnum.CheckmarkCircle_Regular,
				vm.SaveCurrentViewAsGlobalDefault,
				isPrimaryAction: true
			));
			MenuItem thisPcRevertItem = CreateActionItem(
				AppStrings.FolderRuleMenu_RevertDefault,
				GetShortcutGesture(ShortcutActionIds.ViewRevertFolderRule),
				IconNameEnum.ArrowCounterclockwise_Regular,
				vm.RevertCurrentFolderViewToProfile
			);
			thisPcRevertItem.IsEnabled = vm.ActiveTab?.HasAdHocViewTweaks == true;
			_ = items.Add(thisPcRevertItem);
			_ = items.Add(new Separator());
			_ = items.Add(CreateActionItem(
				AppStrings.FolderRuleMenu_ManageRules,
				null,
				IconNameEnum.Options_Regular,
				() => vm.ShowSettingsAtCategory(Dialogs.SettingsCategoryKeys.FolderViews)
			));
			return;
		}

		_ = items.Add(CreateActionItem(
			vm.HasMatchedFolderViewRule ? AppStrings.FolderRuleMenu_UpdateRule : AppStrings.FolderRuleMenu_SaveRule,
			GetShortcutGesture(ShortcutActionIds.ViewSaveFolderRule),
			IconNameEnum.Save_Regular,
			vm.SaveCurrentViewAsFolderRule,
			isPrimaryAction: true
		));
		_ = items.Add(CreateActionItem(
			AppStrings.FolderRuleMenu_EditRule,
			null,
			IconNameEnum.Edit_Regular,
			vm.PromptEditCurrentFolderViewRule
		));

		MenuItem revertItem = CreateActionItem(
			AppStrings.FolderRuleMenu_RevertDefault,
			GetShortcutGesture(ShortcutActionIds.ViewRevertFolderRule),
			IconNameEnum.ArrowCounterclockwise_Regular,
			vm.RevertCurrentFolderViewToProfile
		);
		revertItem.IsEnabled = vm.ActiveTab?.HasAdHocViewTweaks == true;
		_ = items.Add(revertItem);

		if (vm.HasMatchedFolderViewRule) {
			if (vm.IsMatchedRuleScopeEditable) {
				MenuItem scopeSub = CreateSubmenuHeader(AppStrings.FolderRuleMenu_MatchScope, IconNameEnum.Folder_Regular);
				FolderRuleMatchScope curScope = vm.MatchedRuleMatchScope;
				void AddScopeItem(string label, FolderRuleMatchScope scope) => _ = scopeSub.Items.Add(CreateActionItem(
					label,
					null,
					curScope == scope ? IconNameEnum.Checkmark_Regular : null,
					() => vm.SetMatchedRuleMatchScope(scope)
				));
				AddScopeItem(AppStrings.ViewProfile_ScopeThisOnly, FolderRuleMatchScope.ThisFolderOnly);
				AddScopeItem(AppStrings.ViewProfile_ScopeThisAndSubfolders, FolderRuleMatchScope.ThisFolderAndSubfolders);
				AddScopeItem(AppStrings.FolderRuleMenu_ScopeSubfoldersOnly, FolderRuleMatchScope.SubfoldersOnly);
				_ = items.Add(scopeSub);
			}
			_ = items.Add(CreateActionItem(
				AppStrings.FolderRuleMenu_AutoRemember,
				null,
				vm.MatchedRuleAutoSaveChanges ? IconNameEnum.Checkmark_Regular : null,
				vm.ToggleMatchedRuleAutoSaveChanges
			));
			_ = items.Add(CreateActionItem(
				LocalizationManager.FormatText(AppStrings.FolderRuleMenu_RemoveRuleFormat, vm.ActiveTab?.MatchedFolderViewRuleTitle),
				null,
				IconNameEnum.Delete_Regular,
				vm.RemoveCurrentMatchedFolderRule
			));
		}

		_ = items.Add(new Separator());
		_ = items.Add(CreateActionItem(
			isThisPc ? AppStrings.FolderRuleMenu_SetThisPcDefault : AppStrings.FolderRuleMenu_SetGlobalDefault,
			null,
			IconNameEnum.CheckmarkCircle_Regular,
			vm.SaveCurrentViewAsGlobalDefault
		));
		_ = items.Add(CreateActionItem(
			AppStrings.FolderRuleMenu_ManageRules,
			null,
			IconNameEnum.Options_Regular,
			() => vm.ShowSettingsAtCategory(Dialogs.SettingsCategoryKeys.FolderViews)
		));
	}

	private static MenuItem BuildSortBySubmenu(MainWindowViewModel vm) {
		MenuItem root = CreateSubmenuHeader(AppStrings.Toolbar_Tooltip_SortBy, IconNameEnum.ArrowSort_Regular);
		FileSortOptions currentSort = vm.SortOptions;
		bool isThisPc = vm.CurrentLocation.Kind == LocationKind.ThisPc;

		void AddSortColItem(string label, FileSortColumn col, string? actionId = null) {
			IconNameEnum? check = currentSort.Column == col ? IconNameEnum.Checkmark_Regular : null;
			string? gesture = actionId is not null ? GetShortcutGesture(actionId) : null;
			_ = root.Items.Add(CreateActionItem(label, gesture, check, () => vm.SetExplicitSort(col, currentSort.Ascending)));
		}

		if (isThisPc) {
			AddSortColItem(AppStrings.SortMenu_DriveLetter, FileSortColumn.Name, ShortcutActionIds.ViewSortName);
			AddSortColItem(AppStrings.DetailsCol_Header_FileSystem, FileSortColumn.Type, ShortcutActionIds.ViewSortType);
			AddSortColItem(AppStrings.DetailsCol_Header_TotalSize, FileSortColumn.Size, ShortcutActionIds.ViewSortSize);
			AddSortColItem(AppStrings.Column_DriveFreeSpace, FileSortColumn.DriveFreeSpace);
		} else if (vm.CurrentLocation.Kind == LocationKind.RecycleBin) {
			AddSortColItem(AppStrings.DetailsCol_Header_Name, FileSortColumn.Name, ShortcutActionIds.ViewSortName);
			AddSortColItem(AppStrings.DetailsCol_Header_OriginalLocation, FileSortColumn.ParentPath);
			AddSortColItem(AppStrings.DetailsCol_Header_DeletedDate, FileSortColumn.ModifiedTime, ShortcutActionIds.ViewSortModified);
			AddSortColItem(AppStrings.DetailsCol_Header_Size, FileSortColumn.Size, ShortcutActionIds.ViewSortSize);
			AddSortColItem(AppStrings.DetailsCol_Header_Type, FileSortColumn.Type, ShortcutActionIds.ViewSortType);
		} else {
			AddSortColItem(AppStrings.DetailsCol_Header_Name, FileSortColumn.Name, ShortcutActionIds.ViewSortName);
			if (vm.IsShowingSearchResults || vm.IsBranchViewActive) {
				AddSortColItem(AppStrings.DetailsCol_Header_Path, FileSortColumn.ParentPath);
			}
			AddSortColItem(AppStrings.DetailsCol_Header_Type, FileSortColumn.Type, ShortcutActionIds.ViewSortType);
			AddSortColItem(AppStrings.DetailsCol_Header_Size, FileSortColumn.Size, ShortcutActionIds.ViewSortSize);
			AddSortColItem(AppStrings.DetailsCol_Header_ModifiedDate, FileSortColumn.ModifiedTime, ShortcutActionIds.ViewSortModified);
			AddSortColItem(AppStrings.DetailsCol_Header_CreatedDate, FileSortColumn.CreatedTime);
			if (vm.ColumnLayout.IsColumnVisible(DetailsColumnKind.ImageDimensions)) {
				AddSortColItem(AppStrings.DetailsCol_Header_DimensionsRatio, FileSortColumn.ImageDimensions);
			}
			if (vm.ColumnLayout.IsColumnVisible(DetailsColumnKind.MediaInfo)) {
				AddSortColItem(AppStrings.DetailsCol_Header_DurationBitrate, FileSortColumn.MediaDuration);
			}
			if (vm.ColumnLayout.IsColumnVisible(DetailsColumnKind.FileVersion)) {
				AddSortColItem(AppStrings.DetailsCol_Header_FileVersion, FileSortColumn.FileVersion);
			}
			if (vm.ColumnLayout.IsColumnVisible(DetailsColumnKind.FileHash)) {
				AddSortColItem(DetailsColumnLayout.FormatHashColumnHeader(AppSettingsService.Instance.Model.PreferredHashAlgorithm), FileSortColumn.FileHash);
			}
		}

		(string ascLabel, string descLabel) = currentSort.Column switch {
			FileSortColumn.Size or FileSortColumn.DriveFreeSpace or FileSortColumn.ImageDimensions or FileSortColumn.MediaDuration
				=> (AppStrings.SortMenu_AscSmallToLarge, AppStrings.SortMenu_DescLargeToSmall),
			FileSortColumn.ModifiedTime or FileSortColumn.CreatedTime
				=> (AppStrings.SortMenu_AscOldToNew, AppStrings.SortMenu_DescNewToOld),
			_ => isThisPc ? (AppStrings.SortMenu_AscCtoZ, AppStrings.SortMenu_DescZtoC) : (AppStrings.SortMenu_AscAtoZ, AppStrings.SortMenu_DescZtoA),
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
