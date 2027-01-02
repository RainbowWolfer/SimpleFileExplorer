using DevExpress.Mvvm;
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
			Name = "新建图标规则",
			Expression = "*.log",
			TargetKind = SearchTargetKind.FilesOnly,
			SourceKind = CustomIconSourceKind.BuiltInVector,
			BuiltInIcon = IconNameEnum.DocumentText_Regular,
			IconColorHex = "#38BDF8",
		};
		CustomIconRules.Add(CreateCustomIconRuleVm(fresh));
	});

	public IDelegateCommand RestoreDefaultCustomIconRulesCommand => field ??= new DelegateCommand(() => {
		if (!ConfirmHighCostActionIfInteractive("确定要将自定义图标规则恢复为默认内置规则列表吗？当前的自定义修改将被覆盖。")) {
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
		if (IconPickerDialog.ShowOKCancel(this, param)) {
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

	private static readonly IReadOnlyList<SettingChoiceItem<LastTabCloseBehavior>> BuiltInLastTabCloseBehaviorOptions = [
		new(LastTabCloseBehavior.ResetToThisPc, "保留并重置为“此电脑”"),
		new(LastTabCloseBehavior.CloseWindow, "关闭当前窗口"),
		new(LastTabCloseBehavior.ShowWelcomePage, "关闭全部标签页并显示欢迎页"),
	];

	public IReadOnlyList<SettingChoiceItem<LastTabCloseBehavior>> LastTabCloseBehaviorOptions =>
		BuiltInLastTabCloseBehaviorOptions;

	public LastTabCloseBehavior SelectedLastTabCloseBehavior {
		get => GetProperty(() => SelectedLastTabCloseBehavior);
		set => SetProperty(() => SelectedLastTabCloseBehavior, value);
	}

	private static readonly IReadOnlyList<SettingChoiceItem<TabStripButtonsPosition>> BuiltInTabStripButtonsPositionOptions = [
		new(TabStripButtonsPosition.FixedRight, "固定右侧"),
		new(TabStripButtonsPosition.AfterLastTab, "标签末尾"),
	];

	public IReadOnlyList<SettingChoiceItem<TabStripButtonsPosition>> TabStripButtonsPositionOptions =>
		BuiltInTabStripButtonsPositionOptions;

	public TabStripButtonsPosition SelectedTabStripButtonsPosition {
		get => GetProperty(() => SelectedTabStripButtonsPosition);
		set => SetProperty(() => SelectedTabStripButtonsPosition, value);
	}

	private static readonly IReadOnlyList<SettingChoiceItem<TabAnimationStyle>> BuiltInTabAnimationStyleOptions = [
		new(TabAnimationStyle.SmoothSlide, "平滑伸缩"),
		new(TabAnimationStyle.FluentRise, "微幅上浮"),
		new(TabAnimationStyle.SubtleSpring, "轻快微弹"),
		new(TabAnimationStyle.None, "关闭"),
	];

	public IReadOnlyList<SettingChoiceItem<TabAnimationStyle>> TabAnimationStyleOptions =>
		BuiltInTabAnimationStyleOptions;

	public TabAnimationStyle SelectedTabAnimationStyle {
		get => GetProperty(() => SelectedTabAnimationStyle);
		set => SetProperty(() => SelectedTabAnimationStyle, value);
	}

	private static readonly IReadOnlyList<SettingChoiceItem<CommandBarPlacement>> BuiltInCommandBarPlacementOptions = [
		new(CommandBarPlacement.FullWidth, "全宽"),
		new(CommandBarPlacement.WorkspaceTop, "工作区顶部"),
		new(CommandBarPlacement.BelowTabStrip, "标签栏下方"),
	];

	public IReadOnlyList<SettingChoiceItem<CommandBarPlacement>> CommandBarPlacementOptions =>
		BuiltInCommandBarPlacementOptions;

	public CommandBarPlacement SelectedCommandBarPlacement {
		get => GetProperty(() => SelectedCommandBarPlacement);
		set => SetProperty(() => SelectedCommandBarPlacement, value);
	}

	private static readonly IReadOnlyList<SettingChoiceItem<StatusBarSpanMode>> BuiltInStatusBarSpanModeOptions = [
		new(StatusBarSpanMode.FullWidth, "全宽"),
		new(StatusBarSpanMode.WorkspaceOnly, "仅右侧工作区"),
	];

	public IReadOnlyList<SettingChoiceItem<StatusBarSpanMode>> StatusBarSpanModeOptions =>
		BuiltInStatusBarSpanModeOptions;

	public StatusBarSpanMode SelectedStatusBarSpanMode {
		get => GetProperty(() => SelectedStatusBarSpanMode);
		set => SetProperty(() => SelectedStatusBarSpanMode, value);
	}

	public bool ShowTopmostButtonInTitleBar {
		get => GetProperty(() => ShowTopmostButtonInTitleBar);
		set => SetProperty(() => ShowTopmostButtonInTitleBar, value);
	}

	public bool ShowSidebarTree {
		get => GetProperty(() => ShowSidebarTree);
		set => SetProperty(() => ShowSidebarTree, value);
	}

	public bool EnableCustomHideRules {
		get => GetProperty(() => EnableCustomHideRules);
		set => SetProperty(() => EnableCustomHideRules, value);
	}

	public Visibility EmptyCustomHideRulesVisibility =>
		CustomHideRules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

	public IDelegateCommand AddCustomHideRuleCommand => field ??= new DelegateCommand(() => {
		CustomHideRuleModel fresh = new() {
			IsEnabled = true,
			Name = "新建隐藏规则",
			Expression = "*.tmp",
			TargetKind = SearchTargetKind.FilesOnly,
		};
		CustomHideRules.Add(new CustomHideRuleItemViewModel(fresh, RemoveCustomHideRuleItem));
	});

	public IDelegateCommand RestoreDefaultCustomHideRulesCommand => field ??= new DelegateCommand(() => {
		if (!ConfirmHighCostActionIfInteractive("确定要将自定义隐藏规则恢复为默认内置规则列表吗？当前的自定义修改将被覆盖。")) {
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
			Title = "选择别名指向的目标目录",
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

	private static readonly IReadOnlyList<SettingChoiceItem<int>> BuiltInThumbnailShortcutSlotOptions = [
		new SettingChoiceItem<int>(0, "无"),
		new SettingChoiceItem<int>(1, "槽位 1"),
		new SettingChoiceItem<int>(2, "槽位 2"),
		new SettingChoiceItem<int>(3, "槽位 3"),
	];

	public IReadOnlyList<SettingChoiceItem<int>> ThumbnailShortcutSlotOptions => BuiltInThumbnailShortcutSlotOptions;

	public ObservableCollection<ThumbnailSizePresetItemViewModel> ThumbnailSizePresets { get; } = [];

	public ThumbnailSizePresetItemViewModel? SelectedThumbnailSizePreset {
		get => GetProperty(() => SelectedThumbnailSizePreset);
		set {
			if (SetProperty(() => SelectedThumbnailSizePreset, value)) {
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
				list.Add(new SettingChoiceItem<string>(curKey, $"自定义 {selectedDefaultThumbnailWidth}×{selectedDefaultThumbnailHeight} px"));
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
				string name = string.IsNullOrWhiteSpace(item.Name) ? "未命名预设" : item.Name.Trim();
				string dim = item.TryParseDimensions(out int w, out int h)
					? $"{w}×{h}"
					: $"{item.WidthText}×{item.HeightText}";
				return $"缩略图槽位 {slot}：{name} {dim}";
			}
		}
		return $"缩略图槽位 {slot}：未绑定";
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
				string name = string.IsNullOrWhiteSpace(item.Name) ? "未命名预设" : item.Name.Trim();
				string dim = item.TryParseDimensions(out int w, out int h)
					? $"{w}×{h} px"
					: $"{item.WidthText}×{item.HeightText}";
				return $"切至「{name}」 {dim}";
			}
		}
		return $"未绑定预设，可在缩略图设置中指定槽位 {slot}";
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
		ShortcutSearchText = "缩略图";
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
			Name = $"自定义预设 {ThumbnailSizePresets.Count + 1}",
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
		if (!ConfirmHighCostActionIfInteractive("确定要将缩略图尺寸预设恢复为内置 4 档默认列表吗？")) {
			return;
		}
		LoadThumbnailSizePresetModels(ThumbnailSizePresetModel.CreateDefaultPresets());
	});

	public ThumbnailStretchMode SelectedThumbnailStretchMode {
		get => GetProperty(() => SelectedThumbnailStretchMode);
		set => SetProperty(() => SelectedThumbnailStretchMode, value);
	}

	public WaterfallOrientation SelectedWaterfallOrientation {
		get => GetProperty(() => SelectedWaterfallOrientation);
		set => SetProperty(() => SelectedWaterfallOrientation, value);
	}

	public WaterfallLabelMode SelectedWaterfallLabelMode {
		get => GetProperty(() => SelectedWaterfallLabelMode);
		set => SetProperty(() => SelectedWaterfallLabelMode, value);
	}

	public int SelectedWaterfallBaseSize {
		get => GetProperty(() => SelectedWaterfallBaseSize);
		set {
			int clamped = WaterfallViewLimits.ClampBaseSize(value);
			if (SetProperty(() => SelectedWaterfallBaseSize, clamped)) {
				RaisePropertyChanged(nameof(WaterfallBaseSizeOptions));
			}
		}
	}

	public WaterfallMediaPlaybackMode SelectedWaterfallGifPlaybackMode {
		get => GetProperty(() => SelectedWaterfallGifPlaybackMode);
		set => SetProperty(() => SelectedWaterfallGifPlaybackMode, value);
	}

	public WaterfallMediaPlaybackMode SelectedWaterfallVideoPlaybackMode {
		get => GetProperty(() => SelectedWaterfallVideoPlaybackMode);
		set => SetProperty(() => SelectedWaterfallVideoPlaybackMode, value);
	}

	public bool EnableThumbnailDiskCache {
		get => GetProperty(() => EnableThumbnailDiskCache);
		set => SetProperty(() => EnableThumbnailDiskCache, value);
	}

	public bool CacheThumbnailsLocalDisk {
		get => GetProperty(() => CacheThumbnailsLocalDisk);
		set => SetProperty(() => CacheThumbnailsLocalDisk, value);
	}

	public bool CacheThumbnailsRemovableAndNetwork {
		get => GetProperty(() => CacheThumbnailsRemovableAndNetwork);
		set => SetProperty(() => CacheThumbnailsRemovableAndNetwork, value);
	}

	public bool CacheThumbnailsSearchResults {
		get => GetProperty(() => CacheThumbnailsSearchResults);
		set => SetProperty(() => CacheThumbnailsSearchResults, value);
	}

	public string CustomThumbnailCacheDirectory {
		get => GetProperty(() => CustomThumbnailCacheDirectory) ?? string.Empty;
		set {
			if (SetProperty(() => CustomThumbnailCacheDirectory, value)) {
				RaisePropertyChanged(nameof(EffectiveThumbnailCacheDirHint));
				_ = RefreshThumbnailCacheStatsAsync();
			}
		}
	}

	public string EffectiveThumbnailCacheDirHint =>
		string.IsNullOrWhiteSpace(CustomThumbnailCacheDirectory)
			? $"默认集中目录：{FolderConfig.DefaultThumbnailCacheFolder}"
			: $"当前自定义目录：{CustomThumbnailCacheDirectory}";

	public string ThumbnailCacheStatsText {
		get => GetProperty(() => ThumbnailCacheStatsText) ?? "正在统计磁盘缓存...";
		private set => SetProperty(() => ThumbnailCacheStatsText, value);
	}

	public bool PreGenerateAllThumbnailsInFolder {
		get => GetProperty(() => PreGenerateAllThumbnailsInFolder);
		set => SetProperty(() => PreGenerateAllThumbnailsInFolder, value);
	}

	public bool ShowThumbnailDimensionBadge {
		get => GetProperty(() => ShowThumbnailDimensionBadge);
		set => SetProperty(() => ShowThumbnailDimensionBadge, value);
	}

	public bool ShowThumbnailTypeIconOverlay {
		get => GetProperty(() => ShowThumbnailTypeIconOverlay);
		set => SetProperty(() => ShowThumbnailTypeIconOverlay, value);
	}

	public IDelegateCommand BrowseThumbnailCacheDirCommand => field ??= new DelegateCommand(() => {
		OpenFolderDialog dlg = new() {
			Title = "选择集中式缩略图磁盘缓存目录",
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
		if (!ConfirmHighCostActionIfInteractive("确定要清除全部已缓存的缩略图磁盘文件吗？")) {
			return;
		}
		_ = ClearThumbnailDiskCacheCoreAsync();
	});

	private async Task RefreshThumbnailCacheStatsAsync() {
		AppSettingsModel temp = new() { CustomThumbnailCacheDirectory = CustomThumbnailCacheDirectory };
		ThumbnailDiskCacheStats stats = await ThumbnailCacheService.Instance.QueryDiskCacheStatsAsync(temp);
		ThumbnailCacheStatsText = $"已缓存 {stats.FileCount:N0} 项，占用 {FileFormatHelper.FormatSize(stats.TotalBytes)}";
	}

	private async Task ClearThumbnailDiskCacheCoreAsync() {
		AppSettingsModel temp = new() { CustomThumbnailCacheDirectory = CustomThumbnailCacheDirectory };
		int removed = await ThumbnailCacheService.Instance.ClearDiskCacheAsync(temp);
		ThumbnailCacheService.Instance.ClearCache();
		await RefreshThumbnailCacheStatsAsync();
		ThumbnailCacheStatsText = $"已清理 {removed:N0} 项，当前占用 0 B";
	}

	// ==================== M23 界面边距与全局紧凑度预设绑定字段 ====================

	public string CurrentUiDensityPresetLabel => editingUiSpacing.Preset switch {
		UiDensityPreset.UltraCompact => "当前预设：极简超紧凑",
		UiDensityPreset.Compact => "当前预设：紧凑",
		UiDensityPreset.Standard => "当前预设：标准舒适",
		UiDensityPreset.TouchSpacious => "当前预设：触屏宽松",
		_ => "当前状态：自定义数值",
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
			new BreadcrumbSeparatorOptionViewModel(BreadcrumbSeparatorStyle.ChevronIcon, "矢量", SelectBreadcrumbSeparatorStyle),
			new BreadcrumbSeparatorOptionViewModel(BreadcrumbSeparatorStyle.Slash, "/", SelectBreadcrumbSeparatorStyle),
			new BreadcrumbSeparatorOptionViewModel(BreadcrumbSeparatorStyle.Backslash, "\\", SelectBreadcrumbSeparatorStyle),
			new BreadcrumbSeparatorOptionViewModel(BreadcrumbSeparatorStyle.SingleAngle, "›", SelectBreadcrumbSeparatorStyle),
			new BreadcrumbSeparatorOptionViewModel(BreadcrumbSeparatorStyle.DoubleAngle, "»", SelectBreadcrumbSeparatorStyle),
			new BreadcrumbSeparatorOptionViewModel(BreadcrumbSeparatorStyle.AsciiGreater, ">", SelectBreadcrumbSeparatorStyle),
			new BreadcrumbSeparatorOptionViewModel(BreadcrumbSeparatorStyle.Triangle, "▸", SelectBreadcrumbSeparatorStyle),
			new BreadcrumbSeparatorOptionViewModel(BreadcrumbSeparatorStyle.Arrow, "→", SelectBreadcrumbSeparatorStyle),
			new BreadcrumbSeparatorOptionViewModel(BreadcrumbSeparatorStyle.Dot, "•", SelectBreadcrumbSeparatorStyle),
			new BreadcrumbSeparatorOptionViewModel(BreadcrumbSeparatorStyle.CustomText, "自定义", SelectBreadcrumbSeparatorStyle),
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
			new SpacingFieldGroupViewModel("地址栏面包屑分隔符尺寸与间距", IconNameEnum.Navigation_Regular, [
				Field("分隔符大小", "偶数字号 10–20 px", m => m.BreadcrumbSeparatorSize, (m, v) => m.BreadcrumbSeparatorSize = v, step: 2),
				Field("分隔符左右外边距", "支持负值紧凑排布", m => m.BreadcrumbSeparatorMargin, (m, v) => m.BreadcrumbSeparatorMargin = v),
				Field("分隔符热区内边距", "px", m => m.BreadcrumbSeparatorPadding, (m, v) => m.BreadcrumbSeparatorPadding = v),
				Field("分段文字左右边距", "px", m => m.BreadcrumbSegmentHorizontalPadding, (m, v) => m.BreadcrumbSegmentHorizontalPadding = v),
			]),
			new SpacingFieldGroupViewModel("顶栏标签栏、地址工具栏与状态栏", IconNameEnum.WindowHeaderHorizontal_Regular, [
				Field("标签栏总高度", "px", m => m.TabStripHeight, (m, v) => m.TabStripHeight = v),
				Field("标签水平内边距", "px", m => m.TabItemHorizontalPadding, (m, v) => m.TabItemHorizontalPadding = v),
				Field("标签页横向间距", "px", m => m.TabItemGap, (m, v) => m.TabItemGap = v),
				Field("地址工具栏高度", "px", m => m.ToolbarHeight, (m, v) => m.ToolbarHeight = v),
				Field("工具栏左右边距", "px", m => m.ToolbarHorizontalPadding, (m, v) => m.ToolbarHorizontalPadding = v),
				Field("工具按钮尺寸", "px", m => m.ToolbarButtonSize, (m, v) => m.ToolbarButtonSize = v),
				Field("地址与过滤框高", "px", m => m.AddressBarHeight, (m, v) => m.AddressBarHeight = v),
				Field("底部状态栏高度", "px", m => m.StatusBarHeight, (m, v) => m.StatusBarHeight = v),
				Field("状态栏左右边距", "px", m => m.StatusBarHorizontalPadding, (m, v) => m.StatusBarHorizontalPadding = v),
			]),
			new SpacingFieldGroupViewModel("左侧目录树", IconNameEnum.FolderList_Regular, [
				Field("目录树节点行高", "px", m => m.TreeRowHeight, (m, v) => m.TreeRowHeight = v),
				Field("子级缩进步长", "px", m => m.TreeIndentStep, (m, v) => m.TreeIndentStep = v),
				Field("树上下外边距", "px", m => m.TreeOuterVerticalPadding, (m, v) => m.TreeOuterVerticalPadding = v),
				Field("选中条左右内缩", "px", m => m.TreeRowHorizontalInset, (m, v) => m.TreeRowHorizontalInset = v),
			]),
			new SpacingFieldGroupViewModel("详细信息表格", IconNameEnum.AppsListDetail_Regular, [
				Field("表格列头高度", "px", m => m.DetailsHeaderHeight, (m, v) => m.DetailsHeaderHeight = v),
				Field("行垂直附加间距", "px", m => m.DetailsRowVerticalPadding, (m, v) => m.DetailsRowVerticalPadding = v),
				Field("单元格水平边距", "px", m => m.DetailsCellHorizontalPadding, (m, v) => m.DetailsCellHorizontalPadding = v),
			]),
			new SpacingFieldGroupViewModel("缩略图网格", IconNameEnum.Grid_Regular, [
				Field("网格四周外边距", "px", m => m.ThumbnailOuterPadding, (m, v) => m.ThumbnailOuterPadding = v),
				Field("卡片行列间距", "px", m => m.ThumbnailCardGap, (m, v) => m.ThumbnailCardGap = v),
				Field("缩略图框内边距", "px", m => m.ThumbnailCardInnerPadding, (m, v) => m.ThumbnailCardInnerPadding = v),
				Field("文件名顶部间距", "px", m => m.ThumbnailTitleTopSpacing, (m, v) => m.ThumbnailTitleTopSpacing = v),
			]),
			new SpacingFieldGroupViewModel("“此电脑”视图", IconNameEnum.HardDrive_Regular, [
				Field("宽容量条行高", "px", m => m.ThisPcRowHeight, (m, v) => m.ThisPcRowHeight = v),
				Field("视图四周外边距", "px", m => m.ThisPcOuterPadding, (m, v) => m.ThisPcOuterPadding = v),
				Field("磁贴卡片间距", "px", m => m.ThisPcTileGap, (m, v) => m.ThisPcTileGap = v),
			]),
		];
	}

	// ==================== M24 左侧目录树根节点与“此电脑”系统目录列表 ====================

	public bool ShowQuickAccessInTree {
		get => GetProperty(() => ShowQuickAccessInTree);
		set => SetProperty(() => ShowQuickAccessInTree, value);
	}

	public bool ShowRecycleBinInTree {
		get => GetProperty(() => ShowRecycleBinInTree);
		set => SetProperty(() => ShowRecycleBinInTree, value);
	}

	public bool ThisPcShowSystemFoldersInView {
		get => GetProperty(() => ThisPcShowSystemFoldersInView);
		set => SetProperty(() => ThisPcShowSystemFoldersInView, value);
	}

	public bool ThisPcSkipNetworkDriveSpaceProbe {
		get => GetProperty(() => ThisPcSkipNetworkDriveSpaceProbe);
		set => SetProperty(() => ThisPcSkipNetworkDriveSpaceProbe, value);
	}

	public bool ThisPcShowVolumeSerial {
		get => GetProperty(() => ThisPcShowVolumeSerial);
		set => SetProperty(() => ThisPcShowVolumeSerial, value);
	}

	public bool ThisPcShowUsedPercentage {
		get => GetProperty(() => ThisPcShowUsedPercentage);
		set => SetProperty(() => ThisPcShowUsedPercentage, value);
	}

	public bool ThisPcShowClusterSize {
		get => GetProperty(() => ThisPcShowClusterSize);
		set => SetProperty(() => ThisPcShowClusterSize, value);
	}

	public bool ThisPcLargeTilesMode {
		get => GetProperty(() => ThisPcLargeTilesMode);
		set => SetProperty(() => ThisPcLargeTilesMode, value);
	}

	public bool ThisPcShowTotalStorageInStatusBar {
		get => GetProperty(() => ThisPcShowTotalStorageInStatusBar);
		set => SetProperty(() => ThisPcShowTotalStorageInStatusBar, value);
	}

	public bool IndependentTreePerTab {
		get => GetProperty(() => IndependentTreePerTab);
		set => SetProperty(() => IndependentTreePerTab, value);
	}

	public bool AutoSyncTreeOnNavigation {
		get => GetProperty(() => AutoSyncTreeOnNavigation);
		set {
			if (SetProperty(() => AutoSyncTreeOnNavigation, value)) {
				RaisePropertyChanged(nameof(CanEditAutoCollapseCurrentTreeNodeChildren));
			}
		}
	}

	public bool AutoCollapseUnrelatedTreeNodes {
		get => GetProperty(() => AutoCollapseUnrelatedTreeNodes);
		set {
			if (SetProperty(() => AutoCollapseUnrelatedTreeNodes, value)) {
				RaisePropertyChanged(nameof(CanEditAutoCollapseCurrentTreeNodeChildren));
			}
		}
	}

	public bool AutoCollapseCurrentTreeNodeChildren {
		get => GetProperty(() => AutoCollapseCurrentTreeNodeChildren);
		set => SetProperty(() => AutoCollapseCurrentTreeNodeChildren, value);
	}

	public bool CanEditAutoCollapseCurrentTreeNodeChildren =>
		AutoSyncTreeOnNavigation && AutoCollapseUnrelatedTreeNodes;

	public bool IncludeSystemShellNewItems {
		get => GetProperty(() => IncludeSystemShellNewItems);
		set => SetProperty(() => IncludeSystemShellNewItems, value);
	}

	public IDelegateCommand OpenTemplatesFolderCommand => field ??= new DelegateCommand(() => {
		NewItemTemplateService.Instance.EnsureDefaultTemplatesSeeded();
		_ = ShellIntegrationService.Instance.RevealInSystemExplorer(NewItemTemplateService.Instance.TemplatesDirectoryPath, selectTarget: false);
	});

	public SystemTreeEntryItemViewModel? SelectedSystemTreeEntry {
		get => GetProperty(() => SelectedSystemTreeEntry);
		set {
			if (SetProperty(() => SelectedSystemTreeEntry, value)) {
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
		if (!ConfirmHighCostActionIfInteractive("确定要将“此电脑”系统目录列表恢复为默认勾选与顺序吗？")) {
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

	public bool EnableColorFilters {
		get => GetProperty(() => EnableColorFilters);
		set => SetProperty(() => EnableColorFilters, value);
	}

	public bool ApplyColorFilterToFileList {
		get => GetProperty(() => ApplyColorFilterToFileList);
		set => SetProperty(() => ApplyColorFilterToFileList, value);
	}

	public bool ApplyColorFilterToFolderTree {
		get => GetProperty(() => ApplyColorFilterToFolderTree);
		set => SetProperty(() => ApplyColorFilterToFolderTree, value);
	}

	public ColorFilterRuleItemViewModel? SelectedColorRule {
		get => GetProperty(() => SelectedColorRule);
		set {
			if (SetProperty(() => SelectedColorRule, value)) {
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
		if (!ConfirmHighCostActionIfInteractive($"确定要将当前 {ColorRules.Count} 条颜色过滤规则恢复为默认预设吗？自定义规则将被替换。")) {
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
		get => GetProperty(() => SelectedFolderViewRule);
		set {
			if (SetProperty(() => SelectedFolderViewRule, value)) {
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
		if (FolderViewRuleDialog.ShowOKCancel(this, param) && param.ResultDefaultProfile is not null) {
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
		if (FolderViewRuleDialog.ShowOKCancel(this, param) && param.ResultDefaultProfile is not null) {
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
		if (FolderViewRuleDialog.ShowOKCancel(this, param) && param.ResultRule is not null) {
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
		if (FolderViewRuleDialog.ShowOKCancel(this, param) && param.ResultRule is not null) {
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
			ExplorerViewMode.Thumbnails => $"缩略图网格 ({ThumbnailSizePresetModel.FormatDimensions(profile.ThumbnailCardSize, profile.ThumbnailCardHeight)})",
			ExplorerViewMode.Waterfall => $"瀑布流画廊 ({WaterfallViewLimits.ClampBaseSize(profile.WaterfallBaseSize)} px)",
			ExplorerViewMode.ThisPcContentBars => "横向宽容量条",
			ExplorerViewMode.ThisPcTiles => "多列紧凑磁贴",
			_ => $"详细信息表格 ({profile.ListFontSize} px)",
		};
		string grp = profile.GroupBy != FileGroupBy.None
			? $"按{FileGroupOptions.GetDisplayLabel(profile.GroupBy, isThisPc)}分组"
			: "不分组";
		string dirArrow = profile.SortAscending ? "↑" : "↓";
		string sortName = FolderViewRuleModel.GetSortColumnShortName(profile.SortColumn);
		return $"{mode} / {grp} / 排序:{sortName}{dirArrow}";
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
		get => GetProperty(() => HasPendingChanges);
		private set {
			if (SetProperty(() => HasPendingChanges, value)) {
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
		if (ColorFilterRuleDialog.ShowOKCancel(this, param) && param.ResultRule is not null) {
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
		if (ColorFilterRuleDialog.ShowOKCancel(this, param) && param.ResultRule is not null) {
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

	private void CopySpacingIntoEditingModel(UiSpacingSettingsModel src) {
		editingUiSpacing.Preset = src.Preset;
		editingUiSpacing.TabStripHeight = src.TabStripHeight;
		editingUiSpacing.TabItemHorizontalPadding = src.TabItemHorizontalPadding;
		editingUiSpacing.TabItemGap = src.TabItemGap;
		editingUiSpacing.ToolbarHeight = src.ToolbarHeight;
		editingUiSpacing.ToolbarHorizontalPadding = src.ToolbarHorizontalPadding;
		editingUiSpacing.ToolbarButtonSize = src.ToolbarButtonSize;
		editingUiSpacing.AddressBarHeight = src.AddressBarHeight;
		editingUiSpacing.BreadcrumbSeparatorStyle = src.BreadcrumbSeparatorStyle;
		editingUiSpacing.BreadcrumbCustomSeparator = src.BreadcrumbCustomSeparator;
		editingUiSpacing.BreadcrumbSeparatorSize = src.BreadcrumbSeparatorSize;
		editingUiSpacing.BreadcrumbSeparatorMargin = src.BreadcrumbSeparatorMargin;
		editingUiSpacing.BreadcrumbSeparatorPadding = src.BreadcrumbSeparatorPadding;
		editingUiSpacing.BreadcrumbSegmentHorizontalPadding = src.BreadcrumbSegmentHorizontalPadding;
		editingUiSpacing.StatusBarHeight = src.StatusBarHeight;
		editingUiSpacing.StatusBarHorizontalPadding = src.StatusBarHorizontalPadding;
		editingUiSpacing.TreeRowHeight = src.TreeRowHeight;
		editingUiSpacing.TreeIndentStep = src.TreeIndentStep;
		editingUiSpacing.TreeOuterVerticalPadding = src.TreeOuterVerticalPadding;
		editingUiSpacing.TreeRowHorizontalInset = src.TreeRowHorizontalInset;
		editingUiSpacing.DetailsHeaderHeight = src.DetailsHeaderHeight;
		editingUiSpacing.DetailsRowVerticalPadding = src.DetailsRowVerticalPadding;
		editingUiSpacing.DetailsCellHorizontalPadding = src.DetailsCellHorizontalPadding;
		editingUiSpacing.ThumbnailOuterPadding = src.ThumbnailOuterPadding;
		editingUiSpacing.ThumbnailCardGap = src.ThumbnailCardGap;
		editingUiSpacing.ThumbnailCardInnerPadding = src.ThumbnailCardInnerPadding;
		editingUiSpacing.ThumbnailTitleTopSpacing = src.ThumbnailTitleTopSpacing;
		editingUiSpacing.ThisPcRowHeight = src.ThisPcRowHeight;
		editingUiSpacing.ThisPcOuterPadding = src.ThisPcOuterPadding;
		editingUiSpacing.ThisPcTileGap = src.ThisPcTileGap;
	}

}
