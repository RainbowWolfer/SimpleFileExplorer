using SimpleFileExplorer.Framework.Mvvm;
using Microsoft.Win32;
using RW.Common.WPF.Helpers;
using RW.Icons;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Controls;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Framework.NtfsIndex;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.Utilities;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Framework.ViewModelServices;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SimpleFileExplorer.Views.Dialogs;

internal sealed partial class SettingsDialogViewModel {
	private readonly UiSpacingSettingsModel editingUiSpacing = UiSpacingSettingsModel.CreateForPreset(UiDensityPreset.Compact);
	private readonly List<SpacingNumberFieldViewModel> allSpacingFields = [];

	public Visibility EmptyCustomIconRulesVisibility =>
		CustomIconRules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

	public IDelegateCommand AddCustomIconRuleCommand => field ??= new DelegateCommand(() => {
		CustomIconRuleModel fresh = new() {
			IsEnabled = true,
			Name = AppStrings.Settings_Rules_NewIconRuleName,
			Expression = "*.log",
			TargetKind = SearchTargetKind.FilesOnly,
			SourceKind = CustomIconSourceKind.BuiltInVector,
			BuiltInIcon = IconNameEnum.DocumentText_Regular,
			IconColorHex = "#38BDF8",
		};
		CustomIconRules.Add(CreateCustomIconRuleVm(fresh));
	});

	public IDelegateCommand RestoreDefaultCustomIconRulesCommand => field ??= new DelegateCommand(() => {
		if (!ConfirmHighCostActionIfInteractive(AppStrings.Settings_Rules_ConfirmResetIcons)) {
			return;
		}
		LoadCustomIconRuleModels(CustomIconRuleModel.CreateDefaultRules());
	});

	private CustomIconRuleItemViewModel CreateCustomIconRuleVm(CustomIconRuleModel model) => new(
			model,
			PickIconForCustomRule,
			MoveCustomIconRule,
			RemoveCustomIconRuleItem
		);

	private void PickIconForCustomRule(CustomIconRuleItemViewModel item) {
		IconPickerDialogParameter param = new(
			InitialSourceKind: item.SourceKind,
			InitialBuiltInIcon: item.BuiltInIcon,
			InitialColorHex: item.IconColorHex,
			InitialExternalPath: item.ExternalIconPath,
			InitialExternalIndex: item.ExternalIconIndex
		);
		if (DialogHost.ShowOKCancel<IconPickerDialog>(this, param)) {
			item.ApplyPickedIcon(param);
		}
	}

	private void MoveCustomIconRule(CustomIconRuleItemViewModel item, int delta) {
		int idx = CustomIconRules.IndexOf(item);
		if (idx < 0) {
			return;
		}
		int target = idx + delta;
		if (target < 0 || target >= CustomIconRules.Count) {
			return;
		}
		CustomIconRules.Move(idx, target);
	}

	private void RemoveCustomIconRuleItem(CustomIconRuleItemViewModel item) => _ = CustomIconRules.Remove(item);

	private void LoadCustomIconRuleModels(IReadOnlyList<CustomIconRuleModel>? source) {
		CustomIconRules.Clear();
		if (source is null) {
			return;
		}
		foreach (CustomIconRuleModel m in source) {
			if (m is not null) {
				CustomIconRules.Add(CreateCustomIconRuleVm(m));
			}
		}
	}

	public IReadOnlyList<SettingChoiceItem<SearchTargetKind>> HideTargetKindOptions => BuiltInHideTargetKindOptions;

	private static IReadOnlyList<SettingChoiceItem<LastTabCloseBehavior>> BuiltInLastTabCloseBehaviorOptions => [
		new(LastTabCloseBehavior.ResetToThisPc, AppStrings.Settings_Choice_LastTabResetThisPc),
		new(LastTabCloseBehavior.CloseWindow, AppStrings.Settings_Choice_LastTabCloseWindow),
		new(LastTabCloseBehavior.ShowWelcomePage, AppStrings.Settings_Choice_LastTabShowWelcome),
	];

	public IReadOnlyList<SettingChoiceItem<LastTabCloseBehavior>> LastTabCloseBehaviorOptions =>
		BuiltInLastTabCloseBehaviorOptions;

	public LastTabCloseBehavior SelectedLastTabCloseBehavior { get; set => SetProperty(ref field, value, nameof(SelectedLastTabCloseBehavior)); }

	private static IReadOnlyList<SettingChoiceItem<TabStripButtonsPosition>> BuiltInTabStripButtonsPositionOptions => [
		new(TabStripButtonsPosition.FixedRight, AppStrings.Settings_Choice_TabBtnsRight),
		new(TabStripButtonsPosition.AfterLastTab, AppStrings.Settings_Choice_TabBtnsAfterLast),
	];

	public IReadOnlyList<SettingChoiceItem<TabStripButtonsPosition>> TabStripButtonsPositionOptions =>
		BuiltInTabStripButtonsPositionOptions;

	public TabStripButtonsPosition SelectedTabStripButtonsPosition { get; set => SetProperty(ref field, value, nameof(SelectedTabStripButtonsPosition)); }

	private static IReadOnlyList<SettingChoiceItem<TabAnimationStyle>> BuiltInTabAnimationStyleOptions => [
		new(TabAnimationStyle.SmoothSlide, AppStrings.Settings_Choice_TabAnimSlide),
		new(TabAnimationStyle.FluentRise, AppStrings.Settings_Choice_TabAnimRise),
		new(TabAnimationStyle.SubtleSpring, AppStrings.Settings_Choice_TabAnimSpring),
		new(TabAnimationStyle.None, AppStrings.Settings_Choice_Off),
	];

	public IReadOnlyList<SettingChoiceItem<TabAnimationStyle>> TabAnimationStyleOptions =>
		BuiltInTabAnimationStyleOptions;

	public TabAnimationStyle SelectedTabAnimationStyle { get; set => SetProperty(ref field, value, nameof(SelectedTabAnimationStyle)); }

	private static IReadOnlyList<SettingChoiceItem<CommandBarPlacement>> BuiltInCommandBarPlacementOptions => [
		new(CommandBarPlacement.FullWidth, AppStrings.Settings_Choice_CmdBarFullWidth),
		new(CommandBarPlacement.WorkspaceTop, AppStrings.Settings_Choice_CmdBarWorkspaceTop),
		new(CommandBarPlacement.BelowTabStrip, AppStrings.Settings_Choice_CmdBarBelowTabs),
	];

	public IReadOnlyList<SettingChoiceItem<CommandBarPlacement>> CommandBarPlacementOptions =>
		BuiltInCommandBarPlacementOptions;

	public CommandBarPlacement SelectedCommandBarPlacement { get; set => SetProperty(ref field, value, nameof(SelectedCommandBarPlacement)); }

	private static IReadOnlyList<SettingChoiceItem<StatusBarSpanMode>> BuiltInStatusBarSpanModeOptions => [
		new(StatusBarSpanMode.FullWidth, AppStrings.Settings_Choice_CmdBarFullWidth),
		new(StatusBarSpanMode.WorkspaceOnly, AppStrings.Settings_Choice_StatusBarWorkspaceOnly),
	];

	public IReadOnlyList<SettingChoiceItem<StatusBarSpanMode>> StatusBarSpanModeOptions =>
		BuiltInStatusBarSpanModeOptions;

	public StatusBarSpanMode SelectedStatusBarSpanMode { get; set => SetProperty(ref field, value, nameof(SelectedStatusBarSpanMode)); }

	public bool ShowTopmostButtonInTitleBar { get; set => SetProperty(ref field, value, nameof(ShowTopmostButtonInTitleBar)); }

	public bool ShowSidebarTree { get; set => SetProperty(ref field, value, nameof(ShowSidebarTree)); }

	public bool EnableCustomHideRules { get; set => SetProperty(ref field, value, nameof(EnableCustomHideRules)); }

	public Visibility EmptyCustomHideRulesVisibility =>
		CustomHideRules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

	public IDelegateCommand AddCustomHideRuleCommand => field ??= new DelegateCommand(() => {
		CustomHideRuleModel fresh = new() {
			IsEnabled = true,
			Name = AppStrings.Settings_Rules_NewHideRuleName,
			Expression = "*.tmp",
			TargetKind = SearchTargetKind.FilesOnly,
		};
		CustomHideRules.Add(new CustomHideRuleItemViewModel(fresh, RemoveCustomHideRuleItem));
	});

	public IDelegateCommand RestoreDefaultCustomHideRulesCommand => field ??= new DelegateCommand(() => {
		if (!ConfirmHighCostActionIfInteractive(AppStrings.Settings_Rules_ConfirmResetHide)) {
			return;
		}
		LoadCustomHideRuleModels(CustomHideRuleModel.CreateDefaultRules());
	});

	private void RemoveCustomHideRuleItem(CustomHideRuleItemViewModel item) => _ = CustomHideRules.Remove(item);

	private void LoadCustomHideRuleModels(IReadOnlyList<CustomHideRuleModel>? source) {
		CustomHideRules.Clear();
		if (source is null) {
			return;
		}
		foreach (CustomHideRuleModel m in source) {
			if (m is not null) {
				CustomHideRules.Add(new CustomHideRuleItemViewModel(m, RemoveCustomHideRuleItem));
			}
		}
	}

	public IDelegateCommand AddPathAliasCommand => field ??= new DelegateCommand(() => {
		PathAliases.Add(new PathAliasItemViewModel(
			new PathAliasModel {
				Alias = string.Empty,
				TargetPath = string.Empty,
				Enabled = true,
			},
			BrowsePathAliasTarget,
			RemovePathAliasItem
		));
	});

	private void BrowsePathAliasTarget(PathAliasItemViewModel item) {
		OpenFolderDialog dlg = new() {
			Title = AppStrings.Settings_Rules_BrowseAliasTarget,
		};
		string expanded = PathAliasService.ExpandTargetPath(item.TargetPath);
		if (!string.IsNullOrEmpty(expanded) && Directory.Exists(expanded)) {
			dlg.InitialDirectory = expanded;
		}
		bool? accepted = hostWindow is not null ? dlg.ShowDialog(hostWindow) : dlg.ShowDialog();
		Environment.CurrentDirectory = AppDomain.CurrentDomain.BaseDirectory;
		if (accepted == true && !string.IsNullOrWhiteSpace(dlg.FolderName)) {
			item.TargetPath = ExplorerLocation.NormalizeLocalPath(dlg.FolderName);
			if (string.IsNullOrWhiteSpace(item.Alias)) {
				string suggested = RecentVisitedLocationsService.ResolveDisplayName(item.TargetPath)
					.Replace(" ", string.Empty)
					.Replace(":", string.Empty)
					.Replace("\\", string.Empty);
				if (PathAliasModel.IsValidAliasName(suggested)) {
					item.Alias = suggested.ToLowerInvariant();
				}
			}
		}
	}

	private void RemovePathAliasItem(PathAliasItemViewModel item) => _ = PathAliases.Remove(item);

	private void LoadPathAliasModels(IReadOnlyList<PathAliasModel>? source) {
		PathAliases.Clear();
		if (source is null) {
			return;
		}
		foreach (PathAliasModel m in source) {
			if (m is not null) {
				PathAliases.Add(new PathAliasItemViewModel(m, BrowsePathAliasTarget, RemovePathAliasItem));
			}
		}
	}

	public IReadOnlyList<SpacingFieldGroupViewModel> SpacingFieldGroups { get; private set; } = [];

	public IReadOnlyList<BreadcrumbSeparatorOptionViewModel> BreadcrumbSeparatorOptions { get; private set; } = [];

	public Visibility CustomBreadcrumbSeparatorVisibility =>
		editingUiSpacing.BreadcrumbSeparatorStyle == BreadcrumbSeparatorStyle.CustomText
			? Visibility.Visible
			: Visibility.Collapsed;

	public string CustomBreadcrumbSeparatorText {
		get => editingUiSpacing.BreadcrumbCustomSeparator;
		set {
			string next = value ?? string.Empty;
			if (!string.Equals(editingUiSpacing.BreadcrumbCustomSeparator, next, StringComparison.Ordinal)) {
				editingUiSpacing.BreadcrumbCustomSeparator = next;
				RaiseBreadcrumbPreviewPropertiesChanged();
			}
		}
	}

	public Thickness PreviewBreadcrumbSegmentPadding {
		get {
			int pad = Math.Max(0, editingUiSpacing.BreadcrumbSegmentHorizontalPadding);
			return new Thickness(pad, 0, pad, 0);
		}
	}

	public Thickness PreviewBreadcrumbSeparatorMargin =>
		new(editingUiSpacing.BreadcrumbSeparatorMargin, 0, editingUiSpacing.BreadcrumbSeparatorMargin, 0);

	public Thickness PreviewBreadcrumbSeparatorPadding {
		get {
			int pad = Math.Max(0, editingUiSpacing.BreadcrumbSeparatorPadding);
			return new Thickness(pad, 0, pad, 0);
		}
	}

	public int PreviewBreadcrumbSeparatorFontSize => editingUiSpacing.EffectiveBreadcrumbSeparatorSize;

	public string PreviewBreadcrumbSeparatorText => editingUiSpacing.ResolveBreadcrumbSeparatorText();

	public Visibility PreviewBreadcrumbVectorVisibility =>
		editingUiSpacing.UseVectorBreadcrumbSeparator ? Visibility.Visible : Visibility.Collapsed;

	public Visibility PreviewBreadcrumbTextVisibility =>
		editingUiSpacing.UseVectorBreadcrumbSeparator ? Visibility.Collapsed : Visibility.Visible;

	private void SelectBreadcrumbSeparatorStyle(BreadcrumbSeparatorStyle nextStyle) {
		editingUiSpacing.BreadcrumbSeparatorStyle = nextStyle;
		SyncBreadcrumbSeparatorOptionFlags();
		RaiseBreadcrumbPreviewPropertiesChanged();
	}

	private void SyncBreadcrumbSeparatorOptionFlags() {
		foreach (BreadcrumbSeparatorOptionViewModel opt in BreadcrumbSeparatorOptions) {
			opt.IsSelected = opt.Style == editingUiSpacing.BreadcrumbSeparatorStyle;
		}
	}

	private void RaiseBreadcrumbPreviewPropertiesChanged() {
		RaisePropertyChanged(nameof(CustomBreadcrumbSeparatorVisibility));
		RaisePropertyChanged(nameof(CustomBreadcrumbSeparatorText));
		RaisePropertyChanged(nameof(PreviewBreadcrumbSegmentPadding));
		RaisePropertyChanged(nameof(PreviewBreadcrumbSeparatorMargin));
		RaisePropertyChanged(nameof(PreviewBreadcrumbSeparatorPadding));
		RaisePropertyChanged(nameof(PreviewBreadcrumbSeparatorFontSize));
		RaisePropertyChanged(nameof(PreviewBreadcrumbSeparatorText));
		RaisePropertyChanged(nameof(PreviewBreadcrumbVectorVisibility));
		RaisePropertyChanged(nameof(PreviewBreadcrumbTextVisibility));
	}

	// ==================== M22 缩略图缓存、缩放模式与预生成绑定字段 ====================

	private int selectedDefaultThumbnailWidth = ThumbnailSizePresetModel.DefaultWidth;
	private int selectedDefaultThumbnailHeight = ThumbnailSizePresetModel.DefaultHeight;

	private static IReadOnlyList<SettingChoiceItem<int>> BuiltInThumbnailShortcutSlotOptions => [
		new SettingChoiceItem<int>(0, AppStrings.Settings_Rules_SlotNone),
		new SettingChoiceItem<int>(1, LocalizationManager.FormatText(AppStrings.Settings_Rules_SlotNumberFormat, 1)),
		new SettingChoiceItem<int>(2, LocalizationManager.FormatText(AppStrings.Settings_Rules_SlotNumberFormat, 2)),
		new SettingChoiceItem<int>(3, LocalizationManager.FormatText(AppStrings.Settings_Rules_SlotNumberFormat, 3)),
	];

	public IReadOnlyList<SettingChoiceItem<int>> ThumbnailShortcutSlotOptions => BuiltInThumbnailShortcutSlotOptions;

	public ObservableCollection<ThumbnailSizePresetItemViewModel> ThumbnailSizePresets { get; } = [];

	public ThumbnailSizePresetItemViewModel? SelectedThumbnailSizePreset {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SelectedThumbnailSizePreset))) {
				RaiseThumbnailPresetSelectionChanged();
			}
		}
	}

	public bool CanDeleteThumbnailSizePreset =>
		SelectedThumbnailSizePreset is not null && ThumbnailSizePresets.Count > 1;

	public bool CanMoveThumbnailPresetUp =>
		SelectedThumbnailSizePreset is not null && ThumbnailSizePresets.IndexOf(SelectedThumbnailSizePreset) > 0;

	public bool CanMoveThumbnailPresetDown {
		get {
			if (SelectedThumbnailSizePreset is null) {
				return false;
			}
			int idx = ThumbnailSizePresets.IndexOf(SelectedThumbnailSizePreset);
			return idx >= 0 && idx < ThumbnailSizePresets.Count - 1;
		}
	}

	public bool CanSetSelectedThumbnailPresetAsDefault =>
		SelectedThumbnailSizePreset is not null
		&& SelectedThumbnailSizePreset.TryParseDimensions(out int pw, out int ph)
		&& (pw != selectedDefaultThumbnailWidth || ph != selectedDefaultThumbnailHeight);

	public string SelectedDefaultThumbnailKey {
		get => $"{selectedDefaultThumbnailWidth}|{selectedDefaultThumbnailHeight}";
		set {
			if (string.IsNullOrWhiteSpace(value)) {
				return;
			}
			int sep = value.IndexOf('|');
			if (sep > 0
				&& int.TryParse(value[..sep], NumberStyles.Integer, CultureInfo.InvariantCulture, out int w)
				&& int.TryParse(value[(sep + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h)) {
				SetDefaultThumbnailDimensions(w, h);
			}
		}
	}

	public IReadOnlyList<SettingChoiceItem<string>> DefaultThumbnailSizeOptions {
		get {
			List<SettingChoiceItem<string>> list = new(ThumbnailSizePresets.Count + 1);
			string curKey = SelectedDefaultThumbnailKey;
			bool hasExact = false;
			HashSet<string> seenKeys = new(StringComparer.Ordinal);
			foreach (ThumbnailSizePresetItemViewModel item in ThumbnailSizePresets) {
				if (!item.TryParseDimensions(out int w, out int h)) {
					continue;
				}
				string key = $"{w}|{h}";
				if (!seenKeys.Add(key)) {
					continue;
				}
				if (string.Equals(key, curKey, StringComparison.Ordinal)) {
					hasExact = true;
				}
				string trimmedName = (item.Name ?? string.Empty).Trim();
				string label = trimmedName.Length > 0 ? $"{trimmedName} {w}×{h} px" : $"{w}×{h} px";
				list.Add(new SettingChoiceItem<string>(key, label));
			}
			if (!hasExact) {
				list.Add(new SettingChoiceItem<string>(curKey, LocalizationManager.FormatText(AppStrings.Settings_Choice_CustomThumbPxFormat, selectedDefaultThumbnailWidth, selectedDefaultThumbnailHeight)));
			}
			return list;
		}
	}

	private void SetDefaultThumbnailDimensions(int width, int height) {
		int clampedW = ThumbnailSizePresetModel.ClampDimension(width);
		int clampedH = ThumbnailSizePresetModel.ResolveHeight(clampedW, height);
		bool changed = selectedDefaultThumbnailWidth != clampedW || selectedDefaultThumbnailHeight != clampedH;
		selectedDefaultThumbnailWidth = clampedW;
		selectedDefaultThumbnailHeight = clampedH;
		editingDefaultDirectoryView.ThumbnailCardSize = clampedW;
		editingDefaultDirectoryView.ThumbnailCardHeight = clampedH;
		SyncThumbnailPresetDefaultBadges();
		if (changed) {
			RaisePropertyChanged(nameof(SelectedDefaultThumbnailKey));
			RaisePropertyChanged(nameof(DefaultThumbnailSizeOptions));
			RaisePropertyChanged(nameof(DefaultDirectoryViewSummary));
			RaisePropertyChanged(nameof(DefaultDirectoryViewChips));
			RaiseThumbnailPresetSelectionChanged();
		}
	}

	private void SyncThumbnailPresetDefaultBadges() {
		bool matched = false;
		foreach (ThumbnailSizePresetItemViewModel item in ThumbnailSizePresets) {
			bool isDef = !matched
				&& item.TryParseDimensions(out int w, out int h)
				&& w == selectedDefaultThumbnailWidth
				&& h == selectedDefaultThumbnailHeight;
			if (isDef) {
				matched = true;
			}
			item.IsDefault = isDef;
		}
	}

	private void LoadThumbnailSizePresetModels(IReadOnlyList<ThumbnailSizePresetModel> models) {
		ThumbnailSizePresets.Clear();
		foreach (ThumbnailSizePresetModel m in ThumbnailSizePresetModel.NormalizePresets(models)) {
			ThumbnailSizePresets.Add(new ThumbnailSizePresetItemViewModel(m));
		}
		SelectedThumbnailSizePreset = ThumbnailSizePresets.Count > 0 ? ThumbnailSizePresets[0] : null;
		SyncThumbnailPresetDefaultBadges();
		RaisePropertyChanged(nameof(DefaultThumbnailSizeOptions));
		RaisePropertyChanged(nameof(SelectedDefaultThumbnailKey));
		RaiseThumbnailPresetSelectionChanged();
		RefreshThumbnailSlotShortcutDescriptions();
	}

	internal string ResolveDynamicShortcutTitle(ShortcutActionDefinition def) {
		int slot = def.Id switch {
			ShortcutActionIds.ViewThumbSlot1 => 1,
			ShortcutActionIds.ViewThumbSlot2 => 2,
			ShortcutActionIds.ViewThumbSlot3 => 3,
			_ => 0,
		};
		if (slot == 0) {
			return def.Title;
		}
		foreach (ThumbnailSizePresetItemViewModel item in ThumbnailSizePresets) {
			if (item.ShortcutSlot == slot) {
				string name = string.IsNullOrWhiteSpace(item.Name) ? AppStrings.Settings_Rules_UnnamedPreset : item.Name.Trim();
				string dim = item.TryParseDimensions(out int w, out int h)
					? $"{w}×{h}"
					: $"{item.WidthText}×{item.HeightText}";
				return LocalizationManager.FormatText(AppStrings.Settings_Rules_ThumbSlotTitleFormat, slot, name, dim);
			}
		}
		return LocalizationManager.FormatText(AppStrings.Settings_Rules_ThumbSlotUnboundFormat, slot);
	}

	internal string ResolveDynamicShortcutDescription(ShortcutActionDefinition def) {
		int slot = def.Id switch {
			ShortcutActionIds.ViewThumbSlot1 => 1,
			ShortcutActionIds.ViewThumbSlot2 => 2,
			ShortcutActionIds.ViewThumbSlot3 => 3,
			_ => 0,
		};
		if (slot == 0) {
			return def.Description;
		}
		foreach (ThumbnailSizePresetItemViewModel item in ThumbnailSizePresets) {
			if (item.ShortcutSlot == slot) {
				string name = string.IsNullOrWhiteSpace(item.Name) ? AppStrings.Settings_Rules_UnnamedPreset : item.Name.Trim();
				string dim = item.TryParseDimensions(out int w, out int h)
					? $"{w}×{h} px"
					: $"{item.WidthText}×{item.HeightText}";
				return LocalizationManager.FormatText(AppStrings.Settings_Rules_ThumbSlotDescFormat, name, dim);
			}
		}
		return LocalizationManager.FormatText(AppStrings.Settings_Rules_ThumbSlotUnboundDescFormat, slot);
	}

	private void RefreshThumbnailSlotShortcutDescriptions() {
		foreach (ShortcutEntryViewModel entry in allShortcutEntries) {
			if (entry.ActionId is ShortcutActionIds.ViewThumbSlot1
				or ShortcutActionIds.ViewThumbSlot2
				or ShortcutActionIds.ViewThumbSlot3) {
				entry.RaiseTitleAndDescriptionChanged();
			}
		}
	}

	public IDelegateCommand OpenThumbnailShortcutsCommand => field ??= new DelegateCommand(() => {
		RefreshThumbnailSlotShortcutDescriptions();
		SelectedCategoryKey = SettingsCategoryKeys.KeyboardShortcuts;
		ShortcutSearchText = AppStrings.Settings_Rules_ThumbSearchToken;
	});

	private void RaiseThumbnailPresetSelectionChanged() {
		RaisePropertyChanged(nameof(CanDeleteThumbnailSizePreset));
		RaisePropertyChanged(nameof(CanMoveThumbnailPresetUp));
		RaisePropertyChanged(nameof(CanMoveThumbnailPresetDown));
		RaisePropertyChanged(nameof(CanSetSelectedThumbnailPresetAsDefault));
		DeleteThumbnailSizePresetCommand.RaiseCanExecuteChanged();
		MoveThumbnailPresetUpCommand.RaiseCanExecuteChanged();
		MoveThumbnailPresetDownCommand.RaiseCanExecuteChanged();
		SetSelectedThumbnailPresetAsDefaultCommand.RaiseCanExecuteChanged();
	}

	public IDelegateCommand AddThumbnailSizePresetCommand => field ??= new DelegateCommand(() => {
		ThumbnailSizePresetItemViewModel added = new(new ThumbnailSizePresetModel {
			Id = Guid.NewGuid().ToString("N"),
			Name = LocalizationManager.FormatText(AppStrings.Settings_Rules_CustomPresetNameFormat, ThumbnailSizePresets.Count + 1),
			Width = 160,
			Height = 160,
		});
		ThumbnailSizePresets.Add(added);
		SelectedThumbnailSizePreset = added;
		SyncThumbnailPresetDefaultBadges();
		RaisePropertyChanged(nameof(DefaultThumbnailSizeOptions));
		RaiseThumbnailPresetSelectionChanged();
	});

	public IDelegateCommand DeleteThumbnailSizePresetCommand => field ??= new DelegateCommand(() => {
		if (SelectedThumbnailSizePreset is null || ThumbnailSizePresets.Count <= 1) {
			return;
		}
		int idx = ThumbnailSizePresets.IndexOf(SelectedThumbnailSizePreset);
		if (idx >= 0) {
			ThumbnailSizePresets.RemoveAt(idx);
			SelectedThumbnailSizePreset = ThumbnailSizePresets.Count > 0
				? ThumbnailSizePresets[Math.Min(idx, ThumbnailSizePresets.Count - 1)]
				: null;
			SyncThumbnailPresetDefaultBadges();
			RaisePropertyChanged(nameof(DefaultThumbnailSizeOptions));
			RaisePropertyChanged(nameof(SelectedDefaultThumbnailKey));
			RaiseThumbnailPresetSelectionChanged();
			RefreshThumbnailSlotShortcutDescriptions();
		}
	}, () => CanDeleteThumbnailSizePreset);

	public IDelegateCommand MoveThumbnailPresetUpCommand => field ??= new DelegateCommand(() => {
		if (SelectedThumbnailSizePreset is null) {
			return;
		}
		int idx = ThumbnailSizePresets.IndexOf(SelectedThumbnailSizePreset);
		if (idx > 0) {
			ThumbnailSizePresets.Move(idx, idx - 1);
			RaisePropertyChanged(nameof(DefaultThumbnailSizeOptions));
			RaiseThumbnailPresetSelectionChanged();
		}
	}, () => CanMoveThumbnailPresetUp);

	public IDelegateCommand MoveThumbnailPresetDownCommand => field ??= new DelegateCommand(() => {
		if (SelectedThumbnailSizePreset is null) {
			return;
		}
		int idx = ThumbnailSizePresets.IndexOf(SelectedThumbnailSizePreset);
		if (idx >= 0 && idx < ThumbnailSizePresets.Count - 1) {
			ThumbnailSizePresets.Move(idx, idx + 1);
			RaisePropertyChanged(nameof(DefaultThumbnailSizeOptions));
			RaiseThumbnailPresetSelectionChanged();
		}
	}, () => CanMoveThumbnailPresetDown);

	public IDelegateCommand SetSelectedThumbnailPresetAsDefaultCommand => field ??= new DelegateCommand(() => {
		if (SelectedThumbnailSizePreset is not null
			&& SelectedThumbnailSizePreset.TryParseDimensions(out int w, out int h)) {
			SetDefaultThumbnailDimensions(w, h);
		}
	}, () => CanSetSelectedThumbnailPresetAsDefault);

	public IDelegateCommand RestoreDefaultThumbnailPresetsCommand => field ??= new DelegateCommand(() => {
		if (!ConfirmHighCostActionIfInteractive(AppStrings.Settings_Rules_ConfirmResetThumbPresets)) {
			return;
		}
		LoadThumbnailSizePresetModels(ThumbnailSizePresetModel.CreateDefaultPresets());
	});

	public ThumbnailStretchMode SelectedThumbnailStretchMode { get; set => SetProperty(ref field, value, nameof(SelectedThumbnailStretchMode)); }

	public WaterfallOrientation SelectedWaterfallOrientation { get; set => SetProperty(ref field, value, nameof(SelectedWaterfallOrientation)); }

	public WaterfallLabelMode SelectedWaterfallLabelMode { get; set => SetProperty(ref field, value, nameof(SelectedWaterfallLabelMode)); }

	public int SelectedWaterfallBaseSize {
		get;
		set {
			int clamped = WaterfallViewLimits.ClampBaseSize(value);
			if (SetProperty(ref field, clamped, nameof(SelectedWaterfallBaseSize))) {
				RaisePropertyChanged(nameof(WaterfallBaseSizeOptions));
			}
		}
	}

	public WaterfallMediaPlaybackMode SelectedWaterfallGifPlaybackMode { get; set => SetProperty(ref field, value, nameof(SelectedWaterfallGifPlaybackMode)); }

	public WaterfallMediaPlaybackMode SelectedWaterfallVideoPlaybackMode { get; set => SetProperty(ref field, value, nameof(SelectedWaterfallVideoPlaybackMode)); }

	public bool EnableThumbnailDiskCache { get; set => SetProperty(ref field, value, nameof(EnableThumbnailDiskCache)); }

	public bool CacheThumbnailsLocalDisk { get; set => SetProperty(ref field, value, nameof(CacheThumbnailsLocalDisk)); }

	public bool CacheThumbnailsRemovableAndNetwork { get; set => SetProperty(ref field, value, nameof(CacheThumbnailsRemovableAndNetwork)); }

	public bool CacheThumbnailsSearchResults { get; set => SetProperty(ref field, value, nameof(CacheThumbnailsSearchResults)); }

	public string CustomThumbnailCacheDirectory {
		get;
		set {
			if (SetProperty(ref field, value, nameof(CustomThumbnailCacheDirectory))) {
				RaisePropertyChanged(nameof(EffectiveThumbnailCacheDirHint));
				_ = RefreshThumbnailCacheStatsAsync();
			}
		}
	} = string.Empty;

	public string EffectiveThumbnailCacheDirHint =>
		string.IsNullOrWhiteSpace(CustomThumbnailCacheDirectory)
			? LocalizationManager.FormatText(AppStrings.Settings_Rules_DefaultCacheDirFormat, FolderConfig.DefaultThumbnailCacheFolder)
			: LocalizationManager.FormatText(AppStrings.Settings_Rules_CustomCacheDirFormat, CustomThumbnailCacheDirectory);

	public string ThumbnailCacheStatsText { get; private set => SetProperty(ref field, value ?? AppStrings.Settings_Rules_CalculatingCache, nameof(ThumbnailCacheStatsText)); } = AppStrings.Settings_Rules_CalculatingCache;

	public bool PreGenerateAllThumbnailsInFolder { get; set => SetProperty(ref field, value, nameof(PreGenerateAllThumbnailsInFolder)); }

	public bool ShowThumbnailDimensionBadge { get; set => SetProperty(ref field, value, nameof(ShowThumbnailDimensionBadge)); }

	public bool ShowThumbnailTypeIconOverlay { get; set => SetProperty(ref field, value, nameof(ShowThumbnailTypeIconOverlay)); }

	public IDelegateCommand BrowseThumbnailCacheDirCommand => field ??= new DelegateCommand(() => {
		OpenFolderDialog dlg = new() {
			Title = AppStrings.Settings_Rules_BrowseCacheDir,
		};
		string curDir = string.IsNullOrWhiteSpace(CustomThumbnailCacheDirectory)
			? FolderConfig.DefaultThumbnailCacheFolder
			: CustomThumbnailCacheDirectory;
		if (Directory.Exists(curDir)) {
			dlg.InitialDirectory = curDir;
		}
		bool? accepted = dlg.ShowDialog();
		SimpleFileExplorer.Framework.FileOperations.ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
		if (accepted == true && !string.IsNullOrWhiteSpace(dlg.FolderName)) {
			CustomThumbnailCacheDirectory = dlg.FolderName;
		}
	});

	public IDelegateCommand ResetThumbnailCacheDirCommand => field ??= new DelegateCommand(() => {
		CustomThumbnailCacheDirectory = string.Empty;
	});

	public IDelegateCommand OpenThumbnailCacheDirCommand => field ??= new DelegateCommand(() => {
		string dir = string.IsNullOrWhiteSpace(CustomThumbnailCacheDirectory)
			? FolderConfig.DefaultThumbnailCacheFolder
			: CustomThumbnailCacheDirectory;
		try {
			_ = Directory.CreateDirectory(dir);
			_ = Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	});

	public IDelegateCommand ClearThumbnailDiskCacheCommand => field ??= new DelegateCommand(() => {
		if (!ConfirmHighCostActionIfInteractive(AppStrings.Settings_Rules_ConfirmClearThumbCache)) {
			return;
		}
		_ = ClearThumbnailDiskCacheCoreAsync();
	});

	private async Task RefreshThumbnailCacheStatsAsync() {
		AppSettingsModel temp = new() { CustomThumbnailCacheDirectory = CustomThumbnailCacheDirectory };
		ThumbnailDiskCacheStats stats = await ThumbnailCacheService.Instance.QueryDiskCacheStatsAsync(temp);
		ThumbnailCacheStatsText = LocalizationManager.FormatText(AppStrings.Settings_Rules_CacheStatsFormat, stats.FileCount.ToString("N0"), FileFormatHelper.FormatSize(stats.TotalBytes));
	}

	private async Task ClearThumbnailDiskCacheCoreAsync() {
		AppSettingsModel temp = new() { CustomThumbnailCacheDirectory = CustomThumbnailCacheDirectory };
		int removed = await ThumbnailCacheService.Instance.ClearDiskCacheAsync(temp);
		ThumbnailCacheService.Instance.ClearCache();
		await RefreshThumbnailCacheStatsAsync();
		ThumbnailCacheStatsText = LocalizationManager.FormatText(AppStrings.Settings_Rules_CacheClearedFormat, removed.ToString("N0"));
	}

	// ==================== M23 界面边距与全局紧凑度预设绑定字段 ====================

	public string CurrentUiDensityPresetLabel => editingUiSpacing.Preset switch {
		UiDensityPreset.UltraCompact => AppStrings.Settings_Rules_DensityCurrentUltra,
		UiDensityPreset.Compact => AppStrings.Settings_Rules_DensityCurrentCompact,
		UiDensityPreset.Standard => AppStrings.Settings_Rules_DensityCurrentStandard,
		UiDensityPreset.TouchSpacious => AppStrings.Settings_Rules_DensityCurrentTouch,
		_ => AppStrings.Settings_Rules_DensityCurrentCustom,
	};

	public Visibility CustomDensityBadgeVisibility =>
		editingUiSpacing.Preset == UiDensityPreset.Custom ? Visibility.Visible : Visibility.Collapsed;

	public bool IsUltraCompactPreset => editingUiSpacing.Preset == UiDensityPreset.UltraCompact;

	public bool IsCompactPreset => editingUiSpacing.Preset == UiDensityPreset.Compact;

	public bool IsStandardPreset => editingUiSpacing.Preset == UiDensityPreset.Standard;

	public bool IsTouchSpaciousPreset => editingUiSpacing.Preset == UiDensityPreset.TouchSpacious;

	private void RaiseUiDensityPresetPropertiesChanged() {
		RaisePropertyChanged(nameof(CurrentUiDensityPresetLabel));
		RaisePropertyChanged(nameof(CustomDensityBadgeVisibility));
		RaisePropertyChanged(nameof(IsUltraCompactPreset));
		RaisePropertyChanged(nameof(IsCompactPreset));
		RaisePropertyChanged(nameof(IsStandardPreset));
		RaisePropertyChanged(nameof(IsTouchSpaciousPreset));
		SyncBreadcrumbSeparatorOptionFlags();
		RaiseBreadcrumbPreviewPropertiesChanged();
	}

	public IDelegateCommand ApplyUltraCompactPresetCommand => field ??= new DelegateCommand(() => ApplySpacingPreset(UiDensityPreset.UltraCompact));

	public IDelegateCommand ApplyCompactPresetCommand => field ??= new DelegateCommand(() => ApplySpacingPreset(UiDensityPreset.Compact));

	public IDelegateCommand ApplyStandardPresetCommand => field ??= new DelegateCommand(() => ApplySpacingPreset(UiDensityPreset.Standard));

	public IDelegateCommand ApplyTouchSpaciousPresetCommand => field ??= new DelegateCommand(() => ApplySpacingPreset(UiDensityPreset.TouchSpacious));

	private void ApplySpacingPreset(UiDensityPreset preset) {
		editingUiSpacing.ApplyPresetInPlace(preset);
		foreach (SpacingNumberFieldViewModel f in allSpacingFields) {
			f.SyncFromModel();
		}
		RaiseUiDensityPresetPropertiesChanged();
	}

	private void InitializeSpacingFieldGroups() {
		allSpacingFields.Clear();

		BreadcrumbSeparatorOptions = [
			new BreadcrumbSeparatorOptionViewModel(BreadcrumbSeparatorStyle.ChevronIcon, AppStrings.Settings_Rules_SepVector, SelectBreadcrumbSeparatorStyle),
			new BreadcrumbSeparatorOptionViewModel(BreadcrumbSeparatorStyle.Slash, "/", SelectBreadcrumbSeparatorStyle),
			new BreadcrumbSeparatorOptionViewModel(BreadcrumbSeparatorStyle.Backslash, "\\", SelectBreadcrumbSeparatorStyle),
			new BreadcrumbSeparatorOptionViewModel(BreadcrumbSeparatorStyle.SingleAngle, "›", SelectBreadcrumbSeparatorStyle),
			new BreadcrumbSeparatorOptionViewModel(BreadcrumbSeparatorStyle.DoubleAngle, "»", SelectBreadcrumbSeparatorStyle),
			new BreadcrumbSeparatorOptionViewModel(BreadcrumbSeparatorStyle.AsciiGreater, ">", SelectBreadcrumbSeparatorStyle),
			new BreadcrumbSeparatorOptionViewModel(BreadcrumbSeparatorStyle.Triangle, "▸", SelectBreadcrumbSeparatorStyle),
			new BreadcrumbSeparatorOptionViewModel(BreadcrumbSeparatorStyle.Arrow, "→", SelectBreadcrumbSeparatorStyle),
			new BreadcrumbSeparatorOptionViewModel(BreadcrumbSeparatorStyle.Dot, "•", SelectBreadcrumbSeparatorStyle),
			new BreadcrumbSeparatorOptionViewModel(BreadcrumbSeparatorStyle.CustomText, AppStrings.Settings_Rules_SepCustom, SelectBreadcrumbSeparatorStyle),
		];
		SyncBreadcrumbSeparatorOptionFlags();

		SpacingNumberFieldViewModel Field(
			string label,
			string hint,
			Func<UiSpacingSettingsModel, int> g,
			Action<UiSpacingSettingsModel, int> s,
			int step = 1
		) {
			SpacingNumberFieldViewModel vm = new(label, hint, editingUiSpacing, g, s, () => {
				editingUiSpacing.Preset = UiDensityPreset.Custom;
				RaiseUiDensityPresetPropertiesChanged();
			}, step);
			allSpacingFields.Add(vm);
			return vm;
		}

		SpacingFieldGroups = [
			new SpacingFieldGroupViewModel(AppStrings.Settings_Spacing_GroupBreadcrumb, IconNameEnum.Navigation_Regular, [
				Field(AppStrings.Settings_Spacing_SepSize, AppStrings.Settings_Spacing_SepSizeUnit, m => m.BreadcrumbSeparatorSize, (m, v) => m.BreadcrumbSeparatorSize = v, step: 2),
				Field(AppStrings.Settings_Spacing_SepMargin, AppStrings.Settings_Spacing_SepMarginUnit, m => m.BreadcrumbSeparatorMargin, (m, v) => m.BreadcrumbSeparatorMargin = v),
				Field(AppStrings.Settings_Spacing_SepPadding, "px", m => m.BreadcrumbSeparatorPadding, (m, v) => m.BreadcrumbSeparatorPadding = v),
				Field(AppStrings.Settings_Spacing_SegPadding, "px", m => m.BreadcrumbSegmentHorizontalPadding, (m, v) => m.BreadcrumbSegmentHorizontalPadding = v),
			]),
			new SpacingFieldGroupViewModel(AppStrings.Settings_Spacing_GroupBars, IconNameEnum.WindowHeaderHorizontal_Regular, [
				Field(AppStrings.Settings_Spacing_TabStripHeight, "px", m => m.TabStripHeight, (m, v) => m.TabStripHeight = v),
				Field(AppStrings.Settings_Spacing_TabItemPad, "px", m => m.TabItemHorizontalPadding, (m, v) => m.TabItemHorizontalPadding = v),
				Field(AppStrings.Settings_Spacing_TabItemGap, "px", m => m.TabItemGap, (m, v) => m.TabItemGap = v),
				Field(AppStrings.Settings_Spacing_ToolbarHeight, "px", m => m.ToolbarHeight, (m, v) => m.ToolbarHeight = v),
				Field(AppStrings.Settings_Spacing_ToolbarPad, "px", m => m.ToolbarHorizontalPadding, (m, v) => m.ToolbarHorizontalPadding = v),
				Field(AppStrings.Settings_Spacing_ToolbarBtnSize, "px", m => m.ToolbarButtonSize, (m, v) => m.ToolbarButtonSize = v),
				Field(AppStrings.Settings_Spacing_AddressBarHeight, "px", m => m.AddressBarHeight, (m, v) => m.AddressBarHeight = v),
				Field(AppStrings.Settings_Spacing_StatusBarHeight, "px", m => m.StatusBarHeight, (m, v) => m.StatusBarHeight = v),
				Field(AppStrings.Settings_Spacing_StatusBarPad, "px", m => m.StatusBarHorizontalPadding, (m, v) => m.StatusBarHorizontalPadding = v),
			]),
			new SpacingFieldGroupViewModel(AppStrings.Settings_Spacing_GroupTree, IconNameEnum.FolderList_Regular, [
				Field(AppStrings.Settings_Spacing_TreeRowHeight, "px", m => m.TreeRowHeight, (m, v) => m.TreeRowHeight = v),
				Field(AppStrings.Settings_Spacing_TreeIndent, "px", m => m.TreeIndentStep, (m, v) => m.TreeIndentStep = v),
				Field(AppStrings.Settings_Spacing_TreeOuterPad, "px", m => m.TreeOuterVerticalPadding, (m, v) => m.TreeOuterVerticalPadding = v),
				Field(AppStrings.Settings_Spacing_TreeRowInset, "px", m => m.TreeRowHorizontalInset, (m, v) => m.TreeRowHorizontalInset = v),
			]),
			new SpacingFieldGroupViewModel(AppStrings.Settings_Spacing_GroupDetails, IconNameEnum.AppsListDetail_Regular, [
				Field(AppStrings.Settings_Spacing_DetailsHeaderHeight, "px", m => m.DetailsHeaderHeight, (m, v) => m.DetailsHeaderHeight = v),
				Field(AppStrings.Settings_Spacing_DetailsRowPad, "px", m => m.DetailsRowVerticalPadding, (m, v) => m.DetailsRowVerticalPadding = v),
				Field(AppStrings.Settings_Spacing_DetailsCellPad, "px", m => m.DetailsCellHorizontalPadding, (m, v) => m.DetailsCellHorizontalPadding = v),
			]),
			new SpacingFieldGroupViewModel(AppStrings.Settings_Spacing_GroupThumb, IconNameEnum.Grid_Regular, [
				Field(AppStrings.Settings_Spacing_ThumbOuterPad, "px", m => m.ThumbnailOuterPadding, (m, v) => m.ThumbnailOuterPadding = v),
				Field(AppStrings.Settings_Spacing_ThumbCardGap, "px", m => m.ThumbnailCardGap, (m, v) => m.ThumbnailCardGap = v),
				Field(AppStrings.Settings_Spacing_ThumbInnerPad, "px", m => m.ThumbnailCardInnerPadding, (m, v) => m.ThumbnailCardInnerPadding = v),
				Field(AppStrings.Settings_Spacing_ThumbTitleGap, "px", m => m.ThumbnailTitleTopSpacing, (m, v) => m.ThumbnailTitleTopSpacing = v),
			]),
			new SpacingFieldGroupViewModel(AppStrings.Settings_Spacing_GroupThisPc, IconNameEnum.HardDrive_Regular, [
				Field(AppStrings.Settings_Spacing_ThisPcRowHeight, "px", m => m.ThisPcRowHeight, (m, v) => m.ThisPcRowHeight = v),
				Field(AppStrings.Settings_Spacing_ThisPcOuterPad, "px", m => m.ThisPcOuterPadding, (m, v) => m.ThisPcOuterPadding = v),
				Field(AppStrings.Settings_Spacing_ThisPcTileGap, "px", m => m.ThisPcTileGap, (m, v) => m.ThisPcTileGap = v),
			]),
		];
	}

	// ==================== M24 左侧目录树根节点与“此电脑”系统目录列表 ====================

	public bool ShowQuickAccessInTree { get; set => SetProperty(ref field, value, nameof(ShowQuickAccessInTree)); }

	public bool ShowRecycleBinInTree { get; set => SetProperty(ref field, value, nameof(ShowRecycleBinInTree)); }

	public bool ThisPcShowSystemFoldersInView { get; set => SetProperty(ref field, value, nameof(ThisPcShowSystemFoldersInView)); }

	public bool ThisPcSkipNetworkDriveSpaceProbe { get; set => SetProperty(ref field, value, nameof(ThisPcSkipNetworkDriveSpaceProbe)); }

	public bool ThisPcShowVolumeSerial { get; set => SetProperty(ref field, value, nameof(ThisPcShowVolumeSerial)); }

	public bool ThisPcShowUsedPercentage { get; set => SetProperty(ref field, value, nameof(ThisPcShowUsedPercentage)); }

	public bool ThisPcShowClusterSize { get; set => SetProperty(ref field, value, nameof(ThisPcShowClusterSize)); }

	public bool ThisPcLargeTilesMode { get; set => SetProperty(ref field, value, nameof(ThisPcLargeTilesMode)); }

	public bool ThisPcShowTotalStorageInStatusBar { get; set => SetProperty(ref field, value, nameof(ThisPcShowTotalStorageInStatusBar)); }

	public bool IndependentTreePerTab { get; set => SetProperty(ref field, value, nameof(IndependentTreePerTab)); }

	public bool AutoSyncTreeOnNavigation {
		get;
		set {
			if (SetProperty(ref field, value, nameof(AutoSyncTreeOnNavigation))) {
				RaisePropertyChanged(nameof(CanEditAutoCollapseCurrentTreeNodeChildren));
			}
		}
	}

	public bool AutoCollapseUnrelatedTreeNodes {
		get;
		set {
			if (SetProperty(ref field, value, nameof(AutoCollapseUnrelatedTreeNodes))) {
				RaisePropertyChanged(nameof(CanEditAutoCollapseCurrentTreeNodeChildren));
			}
		}
	}

	public bool AutoCollapseCurrentTreeNodeChildren { get; set => SetProperty(ref field, value, nameof(AutoCollapseCurrentTreeNodeChildren)); }

	public bool CanEditAutoCollapseCurrentTreeNodeChildren =>
		AutoSyncTreeOnNavigation && AutoCollapseUnrelatedTreeNodes;

	public bool IncludeSystemShellNewItems { get; set => SetProperty(ref field, value, nameof(IncludeSystemShellNewItems)); }

	public IDelegateCommand OpenTemplatesFolderCommand => field ??= new DelegateCommand(() => {
		NewItemTemplateService.Instance.EnsureDefaultTemplatesSeeded();
		_ = ShellIntegrationService.Instance.RevealInSystemExplorer(NewItemTemplateService.Instance.TemplatesDirectoryPath, selectTarget: false);
	});

	public SystemTreeEntryItemViewModel? SelectedSystemTreeEntry {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SelectedSystemTreeEntry))) {
				MoveSystemTreeEntryUpCommand.RaiseCanExecuteChanged();
				MoveSystemTreeEntryDownCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public IDelegateCommand MoveSystemTreeEntryUpCommand => field ??= new DelegateCommand(() => {
		if (SelectedSystemTreeEntry is null) {
			return;
		}
		int idx = SystemTreeEntries.IndexOf(SelectedSystemTreeEntry);
		if (idx > 0) {
			SystemTreeEntries.Move(idx, idx - 1);
			MoveSystemTreeEntryUpCommand.RaiseCanExecuteChanged();
			MoveSystemTreeEntryDownCommand.RaiseCanExecuteChanged();
		}
	}, () => SelectedSystemTreeEntry is not null && SystemTreeEntries.IndexOf(SelectedSystemTreeEntry) > 0);

	public IDelegateCommand MoveSystemTreeEntryDownCommand => field ??= new DelegateCommand(() => {
		if (SelectedSystemTreeEntry is null) {
			return;
		}
		int idx = SystemTreeEntries.IndexOf(SelectedSystemTreeEntry);
		if (idx >= 0 && idx < SystemTreeEntries.Count - 1) {
			SystemTreeEntries.Move(idx, idx + 1);
			MoveSystemTreeEntryUpCommand.RaiseCanExecuteChanged();
			MoveSystemTreeEntryDownCommand.RaiseCanExecuteChanged();
		}
	}, () => {
		if (SelectedSystemTreeEntry is null) {
			return false;
		}
		int idx = SystemTreeEntries.IndexOf(SelectedSystemTreeEntry);
		return idx >= 0 && idx < SystemTreeEntries.Count - 1;
	});

	public IDelegateCommand ResetSystemTreeEntriesCommand => field ??= new DelegateCommand(() => {
		if (!ConfirmHighCostActionIfInteractive(AppStrings.Settings_Rules_ConfirmResetSysFolders)) {
			return;
		}
		SystemTreeEntries.Clear();
		foreach (SystemTreeEntryConfigModel def in SystemTreeEntryConfigModel.CreateDefaultEntries()) {
			SystemTreeEntries.Add(new SystemTreeEntryItemViewModel(def));
		}
		SelectedSystemTreeEntry = SystemTreeEntries.Count > 0 ? SystemTreeEntries[0] : null;
		ShowQuickAccessInTree = true;
		ShowRecycleBinInTree = true;
	});

	// ==================== 颜色过滤器核心选项与有序规则列表 ====================

	public bool EnableColorFilters { get; set => SetProperty(ref field, value, nameof(EnableColorFilters)); }

	public bool ApplyColorFilterToFileList { get; set => SetProperty(ref field, value, nameof(ApplyColorFilterToFileList)); }

	public bool ApplyColorFilterToFolderTree { get; set => SetProperty(ref field, value, nameof(ApplyColorFilterToFolderTree)); }

	public ColorFilterRuleItemViewModel? SelectedColorRule {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SelectedColorRule))) {
				RaiseSelectedRuleStateChanged();
			}
		}
	}

	public bool HasSelectedRule => SelectedColorRule is not null;

	public Visibility EmptyRulesVisibility => ColorRules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

	public bool CanMoveRuleUp => SelectedColorRule is not null && ColorRules.IndexOf(SelectedColorRule) > 0;

	public bool CanMoveRuleDown {
		get {
			if (SelectedColorRule is null) {
				return false;
			}
			int idx = ColorRules.IndexOf(SelectedColorRule);
			return idx >= 0 && idx < ColorRules.Count - 1;
		}
	}

	public IDelegateCommand AddRuleCommand => field ??= new DelegateCommand(AddColorRule);

	public IDelegateCommand EditRuleCommand => field ??= new DelegateCommand(EditSelectedColorRule, () => HasSelectedRule);

	public IDelegateCommand DeleteRuleCommand => field ??= new DelegateCommand(DeleteSelectedColorRule, () => HasSelectedRule);

	public IDelegateCommand MoveRuleUpCommand => field ??= new DelegateCommand(MoveSelectedRuleUp, () => CanMoveRuleUp);

	public IDelegateCommand MoveRuleDownCommand => field ??= new DelegateCommand(MoveSelectedRuleDown, () => CanMoveRuleDown);

	public IDelegateCommand ResetDefaultRulesCommand => field ??= new DelegateCommand(() => {
		if (!ConfirmHighCostActionIfInteractive(LocalizationManager.FormatText(AppStrings.Settings_Rules_ConfirmResetColorRulesFormat, ColorRules.Count))) {
			return;
		}
		LoadRuleModels(ColorFilterRuleModel.CreateDefaultRules());
	});

	// ==================== M18 文件夹视图默认基准与规则管理 ====================

	private DefaultFolderViewModel editingDefaultDirectoryView = DefaultFolderViewModel.CreateDirectoryDefault();
	private DefaultFolderViewModel editingDefaultThisPcView = DefaultFolderViewModel.CreateThisPcDefault();

	public string DefaultDirectoryViewSummary => FormatDefaultProfileSummary(editingDefaultDirectoryView, isThisPc: false);

	public IReadOnlyList<FolderViewSummaryChip> DefaultDirectoryViewChips =>
		FolderViewRuleItemViewModel.BuildDefaultProfileSummaryChips(editingDefaultDirectoryView, isThisPc: false);

	public string DefaultThisPcViewSummary => FormatDefaultProfileSummary(editingDefaultThisPcView, isThisPc: true);

	public IReadOnlyList<FolderViewSummaryChip> DefaultThisPcViewChips =>
		FolderViewRuleItemViewModel.BuildDefaultProfileSummaryChips(editingDefaultThisPcView, isThisPc: true);

	public FolderViewRuleItemViewModel? SelectedFolderViewRule {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SelectedFolderViewRule))) {
				RaiseFolderViewRuleSelectionStateChanged();
			}
		}
	}

	public bool HasSelectedFolderViewRule => SelectedFolderViewRule is not null;

	public Visibility EmptyFolderViewRulesVisibility => FolderViewRules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

	public bool CanMoveFolderViewRuleUp =>
		SelectedFolderViewRule is not null && FolderViewRules.IndexOf(SelectedFolderViewRule) > 0;

	public bool CanMoveFolderViewRuleDown {
		get {
			if (SelectedFolderViewRule is null) {
				return false;
			}
			int idx = FolderViewRules.IndexOf(SelectedFolderViewRule);
			return idx >= 0 && idx < FolderViewRules.Count - 1;
		}
	}

	public IDelegateCommand EditDefaultDirectoryViewCommand => field ??= new DelegateCommand(() => {
		FolderViewRuleDialogParameter param = new(
			EditKind: FolderViewEditKind.DefaultDirectoryProfile,
			ExistingDefaultProfile: editingDefaultDirectoryView.Clone(),
			LiveWindowColumns: Parameter?.LiveWindowDirectoryColumns
		);
		if (DialogHost.ShowOKCancel<FolderViewRuleDialog>(this, param) && param.ResultDefaultProfile is not null) {
			editingDefaultDirectoryView = param.ResultDefaultProfile;
			SelectedFontSize = editingDefaultDirectoryView.ListFontSize;
			SetDefaultThumbnailDimensions(editingDefaultDirectoryView.ThumbnailCardSize, editingDefaultDirectoryView.ThumbnailCardHeight);
			SelectedWaterfallBaseSize = editingDefaultDirectoryView.WaterfallBaseSize;
			SelectedWaterfallOrientation = editingDefaultDirectoryView.WaterfallOrientation;
			SelectedWaterfallLabelMode = editingDefaultDirectoryView.WaterfallLabelMode;
			SelectedThumbnailStretchMode = editingDefaultDirectoryView.ThumbnailStretchMode;
			RaisePropertyChanged(nameof(DefaultDirectoryViewSummary));
			RaisePropertyChanged(nameof(DefaultDirectoryViewChips));
		}
	});

	public IDelegateCommand EditDefaultThisPcViewCommand => field ??= new DelegateCommand(() => {
		FolderViewRuleDialogParameter param = new(
			EditKind: FolderViewEditKind.DefaultThisPcProfile,
			ExistingDefaultProfile: editingDefaultThisPcView.Clone()
		);
		if (DialogHost.ShowOKCancel<FolderViewRuleDialog>(this, param) && param.ResultDefaultProfile is not null) {
			editingDefaultThisPcView = param.ResultDefaultProfile;
			RaisePropertyChanged(nameof(DefaultThisPcViewSummary));
			RaisePropertyChanged(nameof(DefaultThisPcViewChips));
		}
	});

	public IDelegateCommand AddFolderViewRuleCommand => field ??= new DelegateCommand(() => {
		FolderViewRuleDialogParameter param = new(
			EditKind: FolderViewEditKind.CustomRule,
			ExistingRule: null,
			LiveWindowColumns: Parameter?.LiveWindowDirectoryColumns
		);
		if (DialogHost.ShowOKCancel<FolderViewRuleDialog>(this, param) && param.ResultRule is not null) {
			FolderViewRuleItemViewModel vmItem = new(param.ResultRule);
			int insertIdx = SelectedFolderViewRule is not null
				? (FolderViewRules.IndexOf(SelectedFolderViewRule) + 1)
				: FolderViewRules.Count;
			FolderViewRules.Insert(Math.Clamp(insertIdx, 0, FolderViewRules.Count), vmItem);
			SelectedFolderViewRule = vmItem;
		}
	});

	public IDelegateCommand EditFolderViewRuleCommand => field ??= new DelegateCommand(() => {
		if (SelectedFolderViewRule is null) {
			return;
		}
		FolderViewRuleDialogParameter param = new(
			EditKind: FolderViewEditKind.CustomRule,
			ExistingRule: SelectedFolderViewRule.ToModel(),
			LiveWindowColumns: Parameter?.LiveWindowDirectoryColumns
		);
		if (DialogHost.ShowOKCancel<FolderViewRuleDialog>(this, param) && param.ResultRule is not null) {
			SelectedFolderViewRule.UpdateFromModel(param.ResultRule);
			RaiseFolderViewRuleSelectionStateChanged();
		}
	}, () => HasSelectedFolderViewRule);

	public IDelegateCommand DeleteFolderViewRuleCommand => field ??= new DelegateCommand(() => {
		if (SelectedFolderViewRule is null) {
			return;
		}
		int idx = FolderViewRules.IndexOf(SelectedFolderViewRule);
		if (idx >= 0) {
			FolderViewRules.RemoveAt(idx);
			SelectedFolderViewRule = FolderViewRules.Count > 0
				? FolderViewRules[Math.Min(idx, FolderViewRules.Count - 1)]
				: null;
		}
	}, () => HasSelectedFolderViewRule);

	public IDelegateCommand MoveFolderViewRuleUpCommand => field ??= new DelegateCommand(() => {
		if (SelectedFolderViewRule is null) {
			return;
		}
		int idx = FolderViewRules.IndexOf(SelectedFolderViewRule);
		if (idx > 0) {
			FolderViewRules.Move(idx, idx - 1);
			RaiseFolderViewRuleSelectionStateChanged();
		}
	}, () => CanMoveFolderViewRuleUp);

	public IDelegateCommand MoveFolderViewRuleDownCommand => field ??= new DelegateCommand(() => {
		if (SelectedFolderViewRule is null) {
			return;
		}
		int idx = FolderViewRules.IndexOf(SelectedFolderViewRule);
		if (idx >= 0 && idx < FolderViewRules.Count - 1) {
			FolderViewRules.Move(idx, idx + 1);
			RaiseFolderViewRuleSelectionStateChanged();
		}
	}, () => CanMoveFolderViewRuleDown);

	private static string FormatDefaultProfileSummary(DefaultFolderViewModel profile, bool isThisPc) {
		string mode = profile.ViewMode switch {
			ExplorerViewMode.Thumbnails => LocalizationManager.FormatText(AppStrings.Settings_Item_ThumbGridFormat, $"({ThumbnailSizePresetModel.FormatDimensions(profile.ThumbnailCardSize, profile.ThumbnailCardHeight)})"),
			ExplorerViewMode.Waterfall => LocalizationManager.FormatText(AppStrings.Settings_Item_WaterfallFormat, WaterfallViewLimits.ClampBaseSize(profile.WaterfallBaseSize)),
			ExplorerViewMode.ThisPcContentBars => AppStrings.ViewMenu_ThisPcWideBars,
			ExplorerViewMode.ThisPcTiles => AppStrings.ViewMenu_ThisPcCompactTiles,
			_ => LocalizationManager.FormatText(AppStrings.Settings_Item_DetailsTableFormat, profile.ListFontSize),
		};
		string grp = profile.GroupBy != FileGroupBy.None
			? LocalizationManager.FormatText(AppStrings.Settings_Item_GroupByFormat, FileGroupOptions.GetDisplayLabel(profile.GroupBy, isThisPc))
			: AppStrings.Group_By_None;
		string dirArrow = profile.SortAscending ? "↑" : "↓";
		string sortName = FolderViewRuleModel.GetSortColumnShortName(profile.SortColumn);
		return LocalizationManager.FormatText(AppStrings.Settings_Rules_ViewSummaryFormat, mode, grp, sortName, dirArrow);
	}

	private void RaiseFolderViewRuleSelectionStateChanged() {
		RaisePropertyChanged(nameof(HasSelectedFolderViewRule));
		RaisePropertyChanged(nameof(CanMoveFolderViewRuleUp));
		RaisePropertyChanged(nameof(CanMoveFolderViewRuleDown));
		EditFolderViewRuleCommand.RaiseCanExecuteChanged();
		DeleteFolderViewRuleCommand.RaiseCanExecuteChanged();
		MoveFolderViewRuleUpCommand.RaiseCanExecuteChanged();
		MoveFolderViewRuleDownCommand.RaiseCanExecuteChanged();
	}

	public IDelegateCommand ApplyCommand { get; }

	public IDelegateCommand ConfirmCommand { get; }

	public IDelegateCommand CancelCommand { get; }

	private readonly HashSet<INotifyPropertyChanged> trackedDirtyChildItems = [];
	private string baselineSettingsFingerprint = string.Empty;
	private bool suppressDirtyTracking;

	public bool HasPendingChanges {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(HasPendingChanges))) {
				applyDialogCommand.IsEnabled = value;
				ApplyCommand.RaiseCanExecuteChanged();
			}
		}
	}

	private void LoadRuleModels(IReadOnlyList<ColorFilterRuleModel> models) {
		ColorRules.Clear();
		foreach (ColorFilterRuleModel m in models) {
			ColorRules.Add(CreateRuleItemVm(m));
		}
		SelectedColorRule = ColorRules.Count > 0 ? ColorRules[0] : null;
	}

	private ColorFilterRuleItemViewModel CreateRuleItemVm(ColorFilterRuleModel model) => new(model);

	private void AddColorRule() {
		ColorFilterRuleDialogParameter param = new(ExistingRule: null);
		if (DialogHost.ShowOKCancel<ColorFilterRuleDialog>(this, param) && param.ResultRule is not null) {
			ColorFilterRuleItemViewModel created = CreateRuleItemVm(param.ResultRule);
			int insertIdx = SelectedColorRule is not null
				? (ColorRules.IndexOf(SelectedColorRule) + 1)
				: ColorRules.Count;
			ColorRules.Insert(Math.Clamp(insertIdx, 0, ColorRules.Count), created);
			SelectedColorRule = created;
		}
	}

	private void EditSelectedColorRule() {
		if (SelectedColorRule is null) {
			return;
		}

		ColorFilterRuleDialogParameter param = new(SelectedColorRule.ToModel());
		if (DialogHost.ShowOKCancel<ColorFilterRuleDialog>(this, param) && param.ResultRule is not null) {
			SelectedColorRule.IsEnabled = param.ResultRule.IsEnabled;
			SelectedColorRule.Name = param.ResultRule.Name;
			SelectedColorRule.Expression = param.ResultRule.Expression;
			SelectedColorRule.TextColorHex = param.ResultRule.TextColorHex;
			SelectedColorRule.BackColorHex = param.ResultRule.BackColorHex;
			SelectedColorRule.IsBold = param.ResultRule.IsBold;
			SelectedColorRule.RefreshPreviewProperties();
			RaiseSelectedRuleStateChanged();
		}
	}

	private void DeleteSelectedColorRule() {
		if (SelectedColorRule is null) {
			return;
		}

		int idx = ColorRules.IndexOf(SelectedColorRule);
		if (idx < 0) {
			return;
		}

		ColorRules.RemoveAt(idx);
		if (ColorRules.Count > 0) {
			SelectedColorRule = ColorRules[Math.Min(idx, ColorRules.Count - 1)];
		} else {
			SelectedColorRule = null;
		}
	}

	private void MoveSelectedRuleUp() {
		if (SelectedColorRule is null) {
			return;
		}
		int idx = ColorRules.IndexOf(SelectedColorRule);
		if (idx > 0) {
			ColorRules.Move(idx, idx - 1);
			RaiseSelectedRuleStateChanged();
		}
	}

	private void MoveSelectedRuleDown() {
		if (SelectedColorRule is null) {
			return;
		}
		int idx = ColorRules.IndexOf(SelectedColorRule);
		if (idx >= 0 && idx < ColorRules.Count - 1) {
			ColorRules.Move(idx, idx + 1);
			RaiseSelectedRuleStateChanged();
		}
	}

	private void RefreshAllRulePreviews() {
		foreach (ColorFilterRuleItemViewModel item in ColorRules) {
			item.RefreshPreviewProperties();
		}
	}

	private void RaiseSelectedRuleStateChanged() {
		RaisePropertyChanged(nameof(HasSelectedRule));
		RaisePropertyChanged(nameof(CanMoveRuleUp));
		RaisePropertyChanged(nameof(CanMoveRuleDown));
		EditRuleCommand.RaiseCanExecuteChanged();
		DeleteRuleCommand.RaiseCanExecuteChanged();
		MoveRuleUpCommand.RaiseCanExecuteChanged();
		MoveRuleDownCommand.RaiseCanExecuteChanged();
	}

	private void CopySpacingIntoEditingModel(UiSpacingSettingsModel src) =>
		SettingsModelMapper.CopyTo(src, editingUiSpacing);

}
