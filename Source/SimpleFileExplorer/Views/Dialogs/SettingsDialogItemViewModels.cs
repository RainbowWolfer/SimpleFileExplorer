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

internal sealed class PluginCardItemViewModel : BindableBase {
	private readonly Action<string, bool> onToggleEnabled;
	private readonly Action<string> onRetry;
	private readonly string pluginDirectory;
	private bool isEnabled;

	public string PluginId { get; }
	public string Name { get; }
	public string VersionText { get; }
	public string Author { get; }
	public string Description { get; }
	public string TrackLabel { get; }
	public IReadOnlyList<string> CapabilityLabels { get; }
	public PluginRuntimeState State { get; }
	public string LastErrorMessage { get; }
	public bool CanToggleEnabled { get; }

	public bool IsEnabled {
		get => isEnabled;
		set {
			if (isEnabled != value) {
				isEnabled = value;
				RaisePropertyChanged(nameof(IsEnabled));
				onToggleEnabled(PluginId, value);
			}
		}
	}

	public Visibility DescriptionVisibility => string.IsNullOrWhiteSpace(Description) ? Visibility.Collapsed : Visibility.Visible;
	public Visibility AuthorVisibility => string.IsNullOrWhiteSpace(Author) ? Visibility.Collapsed : Visibility.Visible;
	public Visibility FaultBannerVisibility => State == PluginRuntimeState.Faulted ? Visibility.Visible : Visibility.Collapsed;

	// 徽章仅用于非默认/异常状态：正常 Active 不挂噪音绿标
	public Visibility AbnormalStatusBadgeVisibility => State is PluginRuntimeState.StandbyLazy or PluginRuntimeState.Faulted or PluginRuntimeState.SafeModeSkipped
		? Visibility.Visible
		: Visibility.Collapsed;

	public string StatusBadgeText => State switch {
		PluginRuntimeState.StandbyLazy => AppStrings.Settings_Item_PluginStandby,
		PluginRuntimeState.Faulted => AppStrings.Settings_Item_PluginFaulted,
		PluginRuntimeState.SafeModeSkipped => AppStrings.Settings_Item_PluginSafeMode,
		_ => string.Empty,
	};

	public IDelegateCommand RetryCommand => field ??= new DelegateCommand(() => onRetry(PluginId));

	public IDelegateCommand OpenFolderCommand => field ??= new DelegateCommand(() => {
		try {
			if (Directory.Exists(pluginDirectory)) {
				_ = ShellIntegrationService.Instance.RevealInSystemExplorer(pluginDirectory, selectTarget: false);
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	});

	public PluginCardItemViewModel(
		PluginDescriptor desc,
		bool isSafeMode,
		Action<string, bool> onToggleEnabled,
		Action<string> onRetry
	) {
		this.onToggleEnabled = onToggleEnabled;
		this.onRetry = onRetry;
		pluginDirectory = desc.PluginDirectory;
		PluginId = desc.Id;
		Name = desc.Name;
		VersionText = $"v{desc.Version}";
		Author = desc.Author;
		Description = desc.Description;
		TrackLabel = desc.TrackKind == PluginTrackKind.CoreSdk ? AppStrings.Settings_Item_TrackCoreSdk : AppStrings.Settings_Item_TrackLite;
		CapabilityLabels = desc.CapabilityLabels;
		State = desc.State;
		LastErrorMessage = desc.LastErrorMessage ?? string.Empty;
		isEnabled = desc.State != PluginRuntimeState.Disabled;
		CanToggleEnabled = !isSafeMode;
	}
}

internal sealed record AboutEnvironmentItem(string Label, string Value);

internal sealed class AboutPathItemViewModel : BindableBase {
	private DispatcherTimer? copyFeedbackTimer;

	public string Label { get; }

	public bool IsFileTarget { get; }

	public string TargetPath { get; set => SetProperty(ref field, value ?? string.Empty, nameof(TargetPath)); } = string.Empty;

	public string OpenActionLabel => IsFileTarget ? AppStrings.Settings_Item_Locate : AppStrings.Ctx_Open;

	public string CopyButtonLabel { get; private set => SetProperty(ref field, value ?? AppStrings.Common_Copy, nameof(CopyButtonLabel)); } = AppStrings.Common_Copy;

	public IDelegateCommand CopyPathCommand => field ??= new DelegateCommand(CopyPathToClipboard);

	public IDelegateCommand OpenPathCommand => field ??= new DelegateCommand(OpenOrRevealInSystemExplorer);

	public AboutPathItemViewModel(string label, string targetPath, bool isFileTarget) {
		Label = label;
		IsFileTarget = isFileTarget;
		TargetPath = targetPath;
		CopyButtonLabel = AppStrings.Common_Copy;
	}

	private void CopyPathToClipboard() {
		if (string.IsNullOrWhiteSpace(TargetPath)) {
			return;
		}
		try {
			Clipboard.SetText(TargetPath);
			CopyButtonLabel = AppStrings.Settings_Item_Copied;
			copyFeedbackTimer?.Stop();
			copyFeedbackTimer = new DispatcherTimer {
				Interval = TimeSpan.FromMilliseconds(1200),
			};
			copyFeedbackTimer.Tick += (_, _) => {
				copyFeedbackTimer?.Stop();
				CopyButtonLabel = AppStrings.Common_Copy;
			};
			copyFeedbackTimer.Start();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private void OpenOrRevealInSystemExplorer() {
		string path = TargetPath;
		if (string.IsNullOrWhiteSpace(path)) {
			return;
		}
		try {
			if (!IsFileTarget && !Directory.Exists(path)) {
				_ = Directory.CreateDirectory(path);
			}
			bool shouldSelectFile = IsFileTarget && File.Exists(path);
			string revealTarget = IsFileTarget && !shouldSelectFile
				? (Path.GetDirectoryName(path) ?? FolderConfig.LocalAppFolder)
				: path;
			_ = ShellIntegrationService.Instance.RevealInSystemExplorer(revealTarget, selectTarget: shouldSelectFile);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}
}

internal sealed class PathAliasItemViewModel : BindableBase {
	private readonly Action<PathAliasItemViewModel> onDeleteRequested;
	private readonly Action<PathAliasItemViewModel> onBrowseRequested;

	public bool IsEnabled { get; set => SetProperty(ref field, value, nameof(IsEnabled)); }

	public string Alias {
		get;
		set {
			if (SetProperty(ref field, value, nameof(Alias))) {
				RaisePropertyChanged(nameof(HasInvalidAlias));
			}
		}
	} = string.Empty;

	public string TargetPath { get; set => SetProperty(ref field, value ?? string.Empty, nameof(TargetPath)); } = string.Empty;

	public bool HasInvalidAlias => !string.IsNullOrWhiteSpace(Alias) && !PathAliasModel.IsValidAliasName(Alias);

	public IDelegateCommand BrowseCommand => field ??= new DelegateCommand(() => onBrowseRequested(this));

	public IDelegateCommand DeleteCommand => field ??= new DelegateCommand(() => onDeleteRequested(this));

	public PathAliasItemViewModel(
		PathAliasModel model,
		Action<PathAliasItemViewModel> onBrowseRequested,
		Action<PathAliasItemViewModel> onDeleteRequested
	) {
		this.onBrowseRequested = onBrowseRequested;
		this.onDeleteRequested = onDeleteRequested;
		SettingsDialogMapper.CopyFromModel(model, this);
	}

	public PathAliasModel ToModel() {
		PathAliasModel m = SettingsDialogMapper.ToModel(this);
		m.NormalizeInPlace();
		return m;
	}
}

internal sealed class CustomHideRuleItemViewModel : BindableBase {
	private readonly Action<CustomHideRuleItemViewModel> onDeleteRequested;

	public bool IsEnabled { get; set => SetProperty(ref field, value, nameof(IsEnabled)); }

	public string Name { get; set => SetProperty(ref field, value ?? string.Empty, nameof(Name)); } = string.Empty;

	public string Expression {
		get;
		set {
			if (SetProperty(ref field, value ?? string.Empty, nameof(Expression))) {
				RefreshRegexValidation();
			}
		}
	} = string.Empty;

	public SearchTargetKind TargetKind { get; set => SetProperty(ref field, value, nameof(TargetKind)); }

	public bool UseRegex {
		get;
		set {
			if (SetProperty(ref field, value, nameof(UseRegex))) {
				RefreshRegexValidation();
			}
		}
	}

	public bool CaseSensitive { get; set => SetProperty(ref field, value, nameof(CaseSensitive)); }

	public bool HasRegexError { get; private set => SetProperty(ref field, value, nameof(HasRegexError)); }

	public string RegexErrorMessage { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(RegexErrorMessage)); } = string.Empty;

	public IDelegateCommand DeleteSelfCommand => field ??= new DelegateCommand(() => onDeleteRequested(this));

	public CustomHideRuleItemViewModel(CustomHideRuleModel model, Action<CustomHideRuleItemViewModel> onDeleteRequested) {
		this.onDeleteRequested = onDeleteRequested;
		SettingsDialogMapper.CopyFromModel(model, this);
		RefreshRegexValidation();
	}

	private void RefreshRegexValidation() {
		if (!UseRegex || string.IsNullOrWhiteSpace(Expression)) {
			HasRegexError = false;
			RegexErrorMessage = string.Empty;
			return;
		}
		FileQueryMatcher test = new(Expression, useRegex: true, caseSensitive: CaseSensitive);
		HasRegexError = test.IsInvalidRegex;
		RegexErrorMessage = test.RegexError ?? string.Empty;
	}

	public CustomHideRuleModel ToModel() {
		CustomHideRuleModel m = SettingsDialogMapper.ToModel(this);
		m.NormalizeInPlace();
		return m;
	}
}

internal sealed class CustomIconRuleItemViewModel : BindableBase {
	private readonly Action<CustomIconRuleItemViewModel> onPickIconRequested;
	private readonly Action<CustomIconRuleItemViewModel, int> onMoveRequested;
	private readonly Action<CustomIconRuleItemViewModel> onDeleteRequested;

	public bool IsEnabled { get; set => SetProperty(ref field, value, nameof(IsEnabled)); }

	public string Name { get; set => SetProperty(ref field, value ?? string.Empty, nameof(Name)); } = string.Empty;

	public string Expression {
		get;
		set {
			if (SetProperty(ref field, value ?? string.Empty, nameof(Expression))) {
				RefreshRegexValidation();
			}
		}
	} = string.Empty;

	public SearchTargetKind TargetKind { get; set => SetProperty(ref field, value, nameof(TargetKind)); }

	public bool UseRegex {
		get;
		set {
			if (SetProperty(ref field, value, nameof(UseRegex))) {
				RefreshRegexValidation();
			}
		}
	}

	public bool CaseSensitive { get; set => SetProperty(ref field, value, nameof(CaseSensitive)); }

	public CustomIconSourceKind SourceKind {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SourceKind))) {
				RefreshIconPreview();
			}
		}
	}

	public IconNameEnum BuiltInIcon {
		get;
		set {
			if (SetProperty(ref field, value, nameof(BuiltInIcon))) {
				RefreshIconPreview();
			}
		}
	}

	public string IconColorHex {
		get;
		set {
			if (SetProperty(ref field, (value ?? string.Empty).Trim(), nameof(IconColorHex))) {
				RefreshIconPreview();
			}
		}
	} = string.Empty;

	public string ExternalIconPath {
		get;
		set {
			if (SetProperty(ref field, (value ?? string.Empty).Trim(), nameof(ExternalIconPath))) {
				RefreshIconPreview();
			}
		}
	} = string.Empty;

	public int ExternalIconIndex {
		get;
		set {
			if (SetProperty(ref field, Math.Max(0, value), nameof(ExternalIconIndex))) {
				RefreshIconPreview();
			}
		}
	}

	public bool HasRegexError { get; private set => SetProperty(ref field, value, nameof(HasRegexError)); }

	public string RegexErrorMessage { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(RegexErrorMessage)); } = string.Empty;

	public ImageSource? PreviewExternalImage { get; private set => SetProperty(ref field, value, nameof(PreviewExternalImage)); }

	public Visibility PreviewExternalVisibility =>
		(SourceKind == CustomIconSourceKind.ExternalFile && PreviewExternalImage is not null)
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility PreviewBuiltInVisibility =>
		(SourceKind != CustomIconSourceKind.ExternalFile || PreviewExternalImage is null)
			? Visibility.Visible
			: Visibility.Collapsed;

	public Brush PreviewBuiltInBrush {
		get {
			if (ColorHexHelper.TryParseHexColor(IconColorHex, out Color parsed)) {
				return FileNameColorFilterService.Instance.GetFrozenBrush(parsed);
			}
			return Application.Current?.TryFindResource("Brush.Folder") as Brush ?? Brushes.Goldenrod;
		}
	}

	public string IconSummaryTooltip {
		get {
			if (SourceKind == CustomIconSourceKind.ExternalFile && !string.IsNullOrWhiteSpace(ExternalIconPath)) {
				return $"{Path.GetFileName(ExternalIconPath)} #{ExternalIconIndex}";
			}
			return string.IsNullOrWhiteSpace(IconColorHex)
				? BuiltInIcon.ToString()
				: $"{BuiltInIcon} ({IconColorHex})";
		}
	}

	public IDelegateCommand PickIconCommand => field ??= new DelegateCommand(() => onPickIconRequested(this));

	public IDelegateCommand MoveUpCommand => field ??= new DelegateCommand(() => onMoveRequested(this, -1));

	public IDelegateCommand MoveDownCommand => field ??= new DelegateCommand(() => onMoveRequested(this, 1));

	public IDelegateCommand DeleteSelfCommand => field ??= new DelegateCommand(() => onDeleteRequested(this));

	public CustomIconRuleItemViewModel(
		CustomIconRuleModel model,
		Action<CustomIconRuleItemViewModel> onPickIconRequested,
		Action<CustomIconRuleItemViewModel, int> onMoveRequested,
		Action<CustomIconRuleItemViewModel> onDeleteRequested
	) {
		this.onPickIconRequested = onPickIconRequested;
		this.onMoveRequested = onMoveRequested;
		this.onDeleteRequested = onDeleteRequested;

		CustomIconRuleModel normalized = model.Clone();
		normalized.NormalizeInPlace();
		SettingsDialogMapper.CopyFromModel(normalized, this);
		RefreshRegexValidation();
		RefreshIconPreview();
	}

	public void ApplyPickedIcon(IconPickerDialogParameter picked) {
		SourceKind = picked.ResultSourceKind;
		BuiltInIcon = picked.ResultBuiltInIcon;
		IconColorHex = picked.ResultColorHex;
		ExternalIconPath = picked.ResultExternalPath;
		ExternalIconIndex = picked.ResultExternalIndex;
		RefreshIconPreview();
	}

	private void RefreshRegexValidation() {
		if (!UseRegex || string.IsNullOrWhiteSpace(Expression)) {
			HasRegexError = false;
			RegexErrorMessage = string.Empty;
			return;
		}
		FileQueryMatcher test = new(Expression, useRegex: true, caseSensitive: CaseSensitive);
		HasRegexError = test.IsInvalidRegex;
		RegexErrorMessage = test.RegexError ?? string.Empty;
	}

	public void RefreshIconPreview() {
		if (SourceKind == CustomIconSourceKind.ExternalFile && !string.IsNullOrWhiteSpace(ExternalIconPath)) {
			PreviewExternalImage = FileIconService.LoadExternalIconPreview(ExternalIconPath, ExternalIconIndex);
		} else {
			PreviewExternalImage = null;
		}
		RaisePropertyChanged(nameof(PreviewExternalVisibility));
		RaisePropertyChanged(nameof(PreviewBuiltInVisibility));
		RaisePropertyChanged(nameof(PreviewBuiltInBrush));
		RaisePropertyChanged(nameof(IconSummaryTooltip));
	}

	public CustomIconRuleModel ToModel() {
		CustomIconRuleModel m = SettingsDialogMapper.ToModel(this);
		m.NormalizeInPlace();
		return m;
	}
}

internal sealed class LogCategoryToggleItemViewModel(AppLogCategory category, string label) : BindableBase {
	public AppLogCategory Category { get; } = category;

	public string Label { get; } = label;

	public bool IsEnabled { get; set => SetProperty(ref field, value, nameof(IsEnabled)); }
}

internal sealed class SystemTreeEntryItemViewModel : BindableBase {
	public SystemTreeFolderKind Kind { get; }

	public string Label { get; }

	public IconNameEnum Icon { get; }

	public string PhysicalPathText { get; }

	public bool IsEnabled { get; set => SetProperty(ref field, value, nameof(IsEnabled)); }

	public SystemTreeEntryItemViewModel(SystemTreeEntryConfigModel model) {
		Kind = model.Kind;
		Label = SystemTreeEntryConfigModel.GetSettingLabel(model.Kind);
		Icon = SystemTreeEntryConfigModel.GetIcon(model.Kind);
		PhysicalPathText = SystemTreeEntryConfigModel.TryResolvePhysicalPath(model.Kind) ?? AppStrings.Settings_Item_SysFolderMissing;
		IsEnabled = model.IsEnabled;
	}

	public SystemTreeEntryConfigModel ToModel() => new() {
		Kind = Kind,
		IsEnabled = IsEnabled,
	};
}

/// <summary>
/// 支持自由输入整数（含 0 与负数如 -1、-2、-4，输入单独 "-" 过渡态不报错）的界面边距数值编辑项。
/// </summary>
internal sealed class SpacingNumberFieldViewModel : BindableBase {
	private readonly UiSpacingSettingsModel targetModel;
	private readonly Func<UiSpacingSettingsModel, int> getter;
	private readonly Action<UiSpacingSettingsModel, int> setter;
	private readonly Action onMutated;
	private readonly int step;
	private bool suppressTextCallback;

	public string Label { get; }

	public string UnitHint { get; }

	public string ShortUnitLabel => "px";

	public string TextValue {
		get;
		set {
			if (SetProperty(ref field, value, nameof(TextValue)) && !suppressTextCallback) {
				string trimmed = (value ?? string.Empty).Trim();
				if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)) {
					setter(targetModel, parsed);
					targetModel.NormalizeInPlace();
					onMutated();
				}
			}
		}
	} = "0";

	public IDelegateCommand DecrementCommand => field ??= new DelegateCommand(() => StepBy(-step));

	public IDelegateCommand IncrementCommand => field ??= new DelegateCommand(() => StepBy(step));

	public SpacingNumberFieldViewModel(
		string label,
		string unitHint,
		UiSpacingSettingsModel targetModel,
		Func<UiSpacingSettingsModel, int> getter,
		Action<UiSpacingSettingsModel, int> setter,
		Action onMutated,
		int step = 1
	) {
		Label = label;
		UnitHint = unitHint;
		this.targetModel = targetModel;
		this.getter = getter;
		this.setter = setter;
		this.onMutated = onMutated;
		this.step = Math.Max(1, step);
		SyncFromModel();
	}

	public void SyncFromModel() {
		suppressTextCallback = true;
		TextValue = getter(targetModel).ToString(CultureInfo.InvariantCulture);
		suppressTextCallback = false;
	}

	private void StepBy(int delta) {
		int next = getter(targetModel) + delta;
		setter(targetModel, next);
		targetModel.NormalizeInPlace();
		SyncFromModel();
		onMutated();
	}
}

internal sealed record SpacingFieldGroupViewModel(
	string GroupTitle,
	IconNameEnum Icon,
	IReadOnlyList<SpacingNumberFieldViewModel> Fields
);

internal enum ShortcutFilterMode : byte {
	All = 0,
	Modified = 1,
	Conflicts = 2,
	Unbound = 3,
}

internal sealed class ShortcutEntryViewModel : BindableBase {
	private readonly SettingsDialogViewModel owner;

	public ShortcutActionDefinition Definition { get; }

	public string ActionId => Definition.Id;

	public string Category => Definition.Category;

	public string Title => owner.ResolveDynamicShortcutTitle(Definition);

	public string Description => owner.ResolveDynamicShortcutDescription(Definition);

	public void RaiseTitleAndDescriptionChanged() {
		RaisePropertyChanged(nameof(Title));
		RaisePropertyChanged(nameof(Description));
	}

	public string ScopeBadgeText => Definition.Scope == ShortcutScope.Global ? AppStrings.Settings_Item_ScopeGlobal : AppStrings.Settings_Item_ScopeList;

	public string DefaultPrimary => KeyboardShortcutService.NormalizeStoredChordText(Definition.DefaultPrimary);

	public string DefaultSecondary => KeyboardShortcutService.NormalizeStoredChordText(Definition.DefaultSecondary);

	public string PrimaryKey {
		get;
		set {
			if (SetProperty(ref field, value, nameof(PrimaryKey))) {
				RaisePropertyChanged(nameof(PrimaryDisplayText));
				RaisePropertyChanged(nameof(HasPrimaryValue));
				RaisePropertyChanged(nameof(PrimaryClearVisibility));
				RaisePropertyChanged(nameof(IsModified));
				RaisePropertyChanged(nameof(ModifiedDotVisibility));
				RaisePropertyChanged(nameof(ResetVisibility));
				RaisePropertyChanged(nameof(IsUnbound));
			}
		}
	} = string.Empty;

	public string SecondaryKey {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SecondaryKey))) {
				RaisePropertyChanged(nameof(SecondaryDisplayText));
				RaisePropertyChanged(nameof(HasSecondaryValue));
				RaisePropertyChanged(nameof(SecondaryClearVisibility));
				RaisePropertyChanged(nameof(IsModified));
				RaisePropertyChanged(nameof(ModifiedDotVisibility));
				RaisePropertyChanged(nameof(ResetVisibility));
				RaisePropertyChanged(nameof(IsUnbound));
			}
		}
	} = string.Empty;

	public bool IsRecordingPrimary {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsRecordingPrimary))) {
				RaisePropertyChanged(nameof(PrimaryDisplayText));
				RaisePropertyChanged(nameof(PrimaryClearVisibility));
			}
		}
	}

	public bool IsRecordingSecondary {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsRecordingSecondary))) {
				RaisePropertyChanged(nameof(SecondaryDisplayText));
				RaisePropertyChanged(nameof(SecondaryClearVisibility));
			}
		}
	}

	public bool HasPrimaryValue => !string.IsNullOrEmpty(PrimaryKey);

	public bool HasSecondaryValue => !string.IsNullOrEmpty(SecondaryKey);

	public bool IsUnbound => !HasPrimaryValue && !HasSecondaryValue;

	public bool IsModified =>
		!string.Equals(PrimaryKey, DefaultPrimary, StringComparison.OrdinalIgnoreCase)
		|| !string.Equals(SecondaryKey, DefaultSecondary, StringComparison.OrdinalIgnoreCase);

	public string PrimaryDisplayText => IsRecordingPrimary ? AppStrings.Settings_Item_PressKey : (HasPrimaryValue ? PrimaryKey : AppStrings.Settings_Item_Unset);

	public string SecondaryDisplayText => IsRecordingSecondary ? AppStrings.Settings_Item_PressKey : (HasSecondaryValue ? SecondaryKey : AppStrings.Settings_Item_Unset);

	public Visibility PrimaryClearVisibility => HasPrimaryValue && !IsRecordingPrimary ? Visibility.Visible : Visibility.Collapsed;

	public Visibility SecondaryClearVisibility => HasSecondaryValue && !IsRecordingSecondary ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ModifiedDotVisibility => IsModified ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ResetVisibility => IsModified ? Visibility.Visible : Visibility.Hidden;

	public bool HasPrimaryConflict { get; set => SetProperty(ref field, value, nameof(HasPrimaryConflict)); }

	public bool HasSecondaryConflict { get; set => SetProperty(ref field, value, nameof(HasSecondaryConflict)); }

	public bool HasConflict {
		get;
		set {
			if (SetProperty(ref field, value, nameof(HasConflict))) {
				RaisePropertyChanged(nameof(ConflictVisibility));
			}
		}
	}

	public string ConflictMessage { get; set => SetProperty(ref field, value ?? string.Empty, nameof(ConflictMessage)); } = string.Empty;

	public Visibility ConflictVisibility => HasConflict ? Visibility.Visible : Visibility.Collapsed;

	public IDelegateCommand StartRecordPrimaryCommand => field ??= new DelegateCommand(() => owner.ToggleRecordSlot(this, ShortcutSlot.Primary));

	public IDelegateCommand StartRecordSecondaryCommand => field ??= new DelegateCommand(() => owner.ToggleRecordSlot(this, ShortcutSlot.Secondary));

	public IDelegateCommand ClearPrimaryCommand => field ??= new DelegateCommand(() => owner.ClearShortcutSlot(this, ShortcutSlot.Primary));

	public IDelegateCommand ClearSecondaryCommand => field ??= new DelegateCommand(() => owner.ClearShortcutSlot(this, ShortcutSlot.Secondary));

	public IDelegateCommand ResetDefaultCommand => field ??= new DelegateCommand(() => owner.ResetShortcutToDefault(this));

	public IDelegateCommand ResolveConflictCommand => field ??= new DelegateCommand(() => owner.ResolveConflictsForEntry(this));

	public ShortcutEntryViewModel(SettingsDialogViewModel owner, ShortcutActionDefinition definition, ShortcutBindingModel initial) {
		this.owner = owner;
		Definition = definition;
		PrimaryKey = KeyboardShortcutService.NormalizeStoredChordText(initial.Primary);
		SecondaryKey = KeyboardShortcutService.NormalizeStoredChordText(initial.Secondary);
	}

	public ShortcutBindingModel ToBindingModel() => new() {
		Primary = PrimaryKey,
		Secondary = SecondaryKey,
	};

	public bool MatchesSearch(string query) {
		if (string.IsNullOrWhiteSpace(query)) {
			return true;
		}
		return Title.Contains(query, StringComparison.OrdinalIgnoreCase)
			|| Description.Contains(query, StringComparison.OrdinalIgnoreCase)
			|| Category.Contains(query, StringComparison.OrdinalIgnoreCase)
			|| PrimaryKey.Contains(query, StringComparison.OrdinalIgnoreCase)
			|| SecondaryKey.Contains(query, StringComparison.OrdinalIgnoreCase)
			|| ActionId.Contains(query, StringComparison.OrdinalIgnoreCase);
	}
}

internal sealed record ShortcutGroupViewModel(string GroupTitle, IReadOnlyList<ShortcutEntryViewModel> Items);

internal sealed class NtfsVolumeRowViewModel {
	public required string DriveRoot { get; init; }
	public required string StatusText { get; init; }
	public required string FileCountText { get; init; }
	public required string DirectoryCountText { get; init; }
	public required string ScanDurationText { get; init; }
	public required string UsnStateText { get; init; }
	public required bool IsReady { get; init; }
}

public sealed record SettingChoiceItem<TValue>(TValue Value, string Label);

internal sealed class BreadcrumbSeparatorOptionViewModel(
	BreadcrumbSeparatorStyle style,
	string label,
	Action<BreadcrumbSeparatorStyle> onSelect
) : BindableBase {
	public BreadcrumbSeparatorStyle Style { get; } = style;

	public string Label { get; } = label;

	public bool IsVectorChevron => Style == BreadcrumbSeparatorStyle.ChevronIcon;

	public Visibility VectorVisibility => IsVectorChevron ? Visibility.Visible : Visibility.Collapsed;

	public Visibility TextVisibility => IsVectorChevron ? Visibility.Collapsed : Visibility.Visible;

	public bool IsSelected { get; set => SetProperty(ref field, value, nameof(IsSelected)); }

	public IDelegateCommand SelectCommand => field ??= new DelegateCommand(() => onSelect(Style));
}

internal sealed class SettingsNavNode : BindableBase {
	public required string Key { get; init; }

	public required string Title { get; init; }

	public required bool IsGroupHeader { get; init; }

	public required IconNameEnum Icon { get; init; }

	public string GroupKey { get; init; } = string.Empty;

	public string SearchKeywords { get; init; } = string.Empty;

	public bool IsExpanded {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsExpanded))) {
				RaisePropertyChanged(nameof(ExpanderIcon));
			}
		}
	}

	public IconNameEnum ExpanderIcon => IsExpanded
		? IconNameEnum.ChevronDown_Regular
		: IconNameEnum.ChevronRight_Regular;

	public bool ContainsSelectedChild { get; set => SetProperty(ref field, value, nameof(ContainsSelectedChild)); }

	public bool IsSelected {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsSelected))) {
				RaisePropertyChanged(nameof(IsTreeBranchTickActive));
			}
		}
	}

	public bool IsLastInGroup {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsLastInGroup))) {
				RaisePropertyChanged(nameof(TreeBottomLineVisibility));
			}
		}
	}

	public bool IsTreeTopLineActive { get; set => SetProperty(ref field, value, nameof(IsTreeTopLineActive)); }

	public bool IsTreeBottomLineActive { get; set => SetProperty(ref field, value, nameof(IsTreeBottomLineActive)); }

	public bool IsTreeBranchTickActive => IsSelected;

	public Visibility TreeBottomLineVisibility => IsLastInGroup ? Visibility.Collapsed : Visibility.Visible;

	public Visibility GroupHeaderVisibility => IsGroupHeader ? Visibility.Visible : Visibility.Collapsed;

	public Visibility LeafItemVisibility => IsGroupHeader ? Visibility.Collapsed : Visibility.Visible;
}

internal sealed class ColorFilterRuleItemViewModel : BindableBase {
	public bool IsEnabled {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsEnabled))) {
				RaisePropertyChanged(nameof(RowContentOpacity));
			}
		}
	}

	public string Name {
		get;
		set {
			if (SetProperty(ref field, value ?? string.Empty, nameof(Name))) {
				RaisePropertyChanged(nameof(DisplayTitle));
			}
		}
	} = string.Empty;

	public string Expression {
		get;
		set {
			if (SetProperty(ref field, value ?? string.Empty, nameof(Expression))) {
				RaisePropertyChanged(nameof(DisplayTitle));
			}
		}
	} = string.Empty;

	public string DisplayTitle {
		get {
			if (!string.IsNullOrWhiteSpace(Name)) {
				return Name.Trim();
			}
			CompiledColorFilterExpression compiled = ColorFilterExpressionCompiler.Compile(Expression);
			return compiled.IsValid ? compiled.HumanSummary : Expression;
		}
	}

	public double RowContentOpacity => IsEnabled ? 1.0 : 0.62;

	public string? TextColorHex {
		get;
		set {
			if (SetProperty(ref field, value, nameof(TextColorHex))) {
				RefreshPreviewProperties();
			}
		}
	}

	public string? BackColorHex {
		get;
		set {
			if (SetProperty(ref field, value, nameof(BackColorHex))) {
				RefreshPreviewProperties();
			}
		}
	}

	public bool IsBold {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsBold))) {
				RefreshPreviewProperties();
			}
		}
	}

	public SolidColorBrush PreviewForeBrush { get; private set => SetProperty(ref field, value, nameof(PreviewForeBrush)); }

	public SolidColorBrush PreviewBackBrush { get; private set => SetProperty(ref field, value, nameof(PreviewBackBrush)); }

	public FontWeight PreviewFontWeight { get; private set => SetProperty(ref field, value, nameof(PreviewFontWeight)); }

	public CornerRadius PreviewCornerRadius { get; private set => SetProperty(ref field, value, nameof(PreviewCornerRadius)); }

	public Thickness PreviewPillPadding { get; private set => SetProperty(ref field, value, nameof(PreviewPillPadding)); }

	public ColorFilterRuleItemViewModel(ColorFilterRuleModel source) {
		ColorFilterRuleModel normalized = source.Clone();
		SettingsDialogMapper.CopyFromModel(normalized, this);
		RefreshPreviewProperties();
	}

	public void RefreshPreviewProperties() {
		bool isDark = ThemeManager.Instance.IsDark;
		bool hasFg = ColorHexHelper.TryParseHexColor(TextColorHex, out Color fg);
		bool hasBg = ColorHexHelper.TryParseHexColor(BackColorHex, out Color bg);

		Color finalFg;
		if (hasFg) {
			if (hasBg && !isDark && fg.R >= 240 && fg.G >= 240 && fg.B >= 240
				&& ((0.299 * bg.R) + (0.587 * bg.G) + (0.114 * bg.B)) >= 150.0) {
				finalFg = Color.FromRgb(20, 48, 28);
			} else {
				finalFg = !hasBg
					? ColorHexHelper.EnsureReadableOnThemeSurface(fg, isDark)
					: fg;
			}
		} else {
			finalFg = isDark ? Color.FromRgb(243, 244, 246) : Color.FromRgb(17, 24, 39);
		}

		PreviewForeBrush = FileNameColorFilterService.Instance.GetFrozenBrush(finalFg);
		PreviewBackBrush = hasBg
			? FileNameColorFilterService.Instance.GetFrozenBrush(bg)
			: FileNameColorFilterService.Instance.GetFrozenBrush(Color.FromArgb(0, 0, 0, 0));
		PreviewFontWeight = IsBold ? FontWeights.SemiBold : FontWeights.Normal;
		PreviewCornerRadius = new CornerRadius(hasBg ? 3.5 : 0.0);
		PreviewPillPadding = hasBg ? new Thickness(6, 1, 6, 1) : new Thickness(0, 1, 0, 1);
	}

	public ColorFilterRuleModel ToModel() {
		ColorFilterRuleModel model = SettingsDialogMapper.ToModel(this);
		model.Name = Name.Trim();
		model.Expression = Expression.Trim();
		model.TextColorHex = ColorHexHelper.TryParseHexColor(TextColorHex, out _) ? TextColorHex : null;
		model.BackColorHex = ColorHexHelper.TryParseHexColor(BackColorHex, out _) ? BackColorHex : null;
		model.NormalizeInPlace();
		return model;
	}
}

internal enum FolderViewSummaryChipTone : byte {
	Accent = 0,
	Folder = 1,
	Success = 2,
	Muted = 3,
}

internal sealed record FolderViewSummaryChip(
	IconNameEnum Icon,
	string ValueText,
	string TooltipText,
	FolderViewSummaryChipTone Tone,
	bool IsMonospace = false
);

internal sealed class FolderViewRuleItemViewModel : BindableBase {
	private FolderViewRuleModel model;

	public bool IsEnabled {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsEnabled))) {
				model.IsEnabled = value;
				RaisePropertyChanged(nameof(RowContentOpacity));
			}
		}
	}

	public double RowContentOpacity => IsEnabled ? 1.0 : 0.62;

	public string Pattern => model.Pattern;

	public IconNameEnum ModeIcon => model.ApplyViewModeAndSize
		? (model.ViewMode switch {
			ExplorerViewMode.Thumbnails => IconNameEnum.Grid_Regular,
			ExplorerViewMode.Waterfall => IconNameEnum.Board_Regular,
			ExplorerViewMode.ThisPcContentBars => IconNameEnum.HardDrive_Regular,
			ExplorerViewMode.ThisPcTiles => IconNameEnum.Apps_Regular,
			_ => IconNameEnum.AppsListDetail_Regular,
		})
		: IconNameEnum.Folder_Regular;

	public string HeaderTitle {
		get {
			string suffix = FolderViewProfileService.IsWildcardOrRegexPattern(model.Pattern)
				? string.Empty
				: model.MatchScope switch {
					FolderRuleMatchScope.ThisFolderAndSubfolders => AppStrings.Settings_Item_ScopeSubfoldersTag,
					FolderRuleMatchScope.SubfoldersOnly => AppStrings.Settings_Item_ScopeSubfoldersOnlyTag,
					_ => string.Empty,
				};
			return (!string.IsNullOrWhiteSpace(model.Name) ? model.Name : model.Pattern) + suffix;
		}
	}

	public string SubPatternText => model.Pattern;

	public Visibility SubPatternVisibility =>
		!string.IsNullOrWhiteSpace(model.Name) && !string.Equals(model.Name, model.Pattern, StringComparison.OrdinalIgnoreCase)
			? Visibility.Visible
			: Visibility.Collapsed;

	public string AppliedSummary => model.GetAppliedSummary();

	public IReadOnlyList<FolderViewSummaryChip> SummaryChips { get; private set; } = [];

	public FolderViewRuleItemViewModel(FolderViewRuleModel source) {
		model = source.Clone();
		model.NormalizeInPlace();
		IsEnabled = model.IsEnabled;
		SummaryChips = BuildRuleSummaryChips(model);
	}

	public void UpdateFromModel(FolderViewRuleModel updated) {
		model = updated.Clone();
		model.NormalizeInPlace();
		IsEnabled = model.IsEnabled;
		SummaryChips = BuildRuleSummaryChips(model);
		RaisePropertyChanged(nameof(RowContentOpacity));
		RaisePropertyChanged(nameof(Pattern));
		RaisePropertyChanged(nameof(ModeIcon));
		RaisePropertyChanged(nameof(HeaderTitle));
		RaisePropertyChanged(nameof(SubPatternText));
		RaisePropertyChanged(nameof(SubPatternVisibility));
		RaisePropertyChanged(nameof(AppliedSummary));
		RaisePropertyChanged(nameof(SummaryChips));
	}

	public static IReadOnlyList<FolderViewSummaryChip> BuildRuleSummaryChips(FolderViewRuleModel rule) {
		List<FolderViewSummaryChip> chips = new(5);

		if (rule.ApplyViewModeAndSize) {
			FolderViewSummaryChip modeChip = rule.ViewMode switch {
				ExplorerViewMode.Thumbnails => new(
					IconNameEnum.Grid_Regular,
					ThumbnailSizePresetModel.FormatDimensionsCompact(rule.ThumbnailCardSize, rule.ThumbnailCardHeight),
					LocalizationManager.FormatText(AppStrings.Settings_Item_ThumbViewFormat, ThumbnailSizePresetModel.FormatDimensions(rule.ThumbnailCardSize, rule.ThumbnailCardHeight)),
					FolderViewSummaryChipTone.Accent,
					IsMonospace: true
				),
				ExplorerViewMode.Waterfall => new(
					IconNameEnum.Board_Regular,
					$"{WaterfallViewLimits.ClampBaseSize(rule.WaterfallBaseSize)}px",
					LocalizationManager.FormatText(AppStrings.Settings_Item_WaterfallFormat, WaterfallViewLimits.ClampBaseSize(rule.WaterfallBaseSize)),
					FolderViewSummaryChipTone.Accent,
					IsMonospace: true
				),
				ExplorerViewMode.ThisPcContentBars => new(
					IconNameEnum.HardDrive_Regular,
					AppStrings.MainVm_StatusShort_WideBars,
					AppStrings.Settings_Item_ThisPcBarsTip,
					FolderViewSummaryChipTone.Accent
				),
				ExplorerViewMode.ThisPcTiles => new(
					IconNameEnum.Apps_Regular,
					AppStrings.MainVm_StatusShort_Tiles,
					AppStrings.Settings_Item_ThisPcTilesTip,
					FolderViewSummaryChipTone.Accent
				),
				_ => new(
					IconNameEnum.Table_Regular,
					rule.ListFontSize.ToString(CultureInfo.InvariantCulture),
					LocalizationManager.FormatText(AppStrings.Settings_Item_DetailsTableFormat, rule.ListFontSize),
					FolderViewSummaryChipTone.Accent,
					IsMonospace: true
				),
			};
			chips.Add(modeChip);
		}

		if (rule.ApplySortAndGroup) {
			if (rule.GroupBy != FileGroupBy.None) {
				bool isThisPc = rule.ViewMode is ExplorerViewMode.ThisPcContentBars or ExplorerViewMode.ThisPcTiles;
				string grpName = FileGroupOptions.GetDisplayLabel(rule.GroupBy, isThisPc);
				chips.Add(new FolderViewSummaryChip(
					IconNameEnum.GroupList_Regular,
					grpName,
					LocalizationManager.FormatText(AppStrings.Settings_Item_GroupByFormat, grpName),
					FolderViewSummaryChipTone.Folder
				));
			}

			string sortCol = FolderViewRuleModel.GetSortColumnShortName(rule.SortColumn);
			chips.Add(new FolderViewSummaryChip(
				rule.SortAscending ? IconNameEnum.ArrowSortUp_Regular : IconNameEnum.ArrowSortDown_Regular,
				sortCol,
				LocalizationManager.FormatText(rule.SortAscending ? AppStrings.Settings_Item_SortAscFormat : AppStrings.Settings_Item_SortDescFormat, sortCol),
				FolderViewSummaryChipTone.Success
			));
		}

		if (rule.ApplyColumnLayout) {
			int visCount = 0;
			foreach (ColumnStateSnapshot c in rule.Columns) {
				if (c.IsVisible) {
					visCount++;
				}
			}
			chips.Add(new FolderViewSummaryChip(
				IconNameEnum.ColumnTriple_Regular,
				visCount > 0 ? LocalizationManager.FormatText(AppStrings.Settings_Item_ColumnsShortFormat, visCount) : AppStrings.Settings_Item_ColumnShort,
				visCount > 0 ? LocalizationManager.FormatText(AppStrings.Settings_Item_CustomColumnsFormat, visCount) : AppStrings.Settings_Item_CustomColumns,
				FolderViewSummaryChipTone.Muted,
				IsMonospace: visCount > 0
			));
		}

		if (rule.ApplyVisualFilter && !string.IsNullOrWhiteSpace(rule.VisualFilter)) {
			chips.Add(new FolderViewSummaryChip(
				IconNameEnum.Filter_Regular,
				rule.VisualFilter.Trim(),
				LocalizationManager.FormatText(AppStrings.Settings_Item_AutoFilterFormat, rule.VisualFilter.Trim()),
				FolderViewSummaryChipTone.Folder,
				IsMonospace: true
			));
		}

		if (rule.ApplyBranchView && rule.EnableBranchView) {
			string depthText = rule.BranchMaxDepth > 0 ? LocalizationManager.FormatText(AppStrings.Settings_Item_DepthLevelsFormat, rule.BranchMaxDepth) : AppStrings.Settings_Item_DepthUnlimited;
			chips.Add(new FolderViewSummaryChip(
				IconNameEnum.BranchFork_Regular,
				AppStrings.Settings_Item_BranchView,
				LocalizationManager.FormatText(AppStrings.Settings_Item_BranchViewTipFormat, rule.BranchIncludeFolders ? AppStrings.Settings_Item_IncludeFolders : AppStrings.Settings_Item_FilesOnly, depthText),
				FolderViewSummaryChipTone.Accent
			));
		}

		if (chips.Count == 0) {
			chips.Add(new FolderViewSummaryChip(
				IconNameEnum.Info_Regular,
				AppStrings.Settings_Item_NoOverrides,
				AppStrings.Settings_Item_NoOverridesTip,
				FolderViewSummaryChipTone.Muted
			));
		}

		return chips;
	}

	public static IReadOnlyList<FolderViewSummaryChip> BuildDefaultProfileSummaryChips(DefaultFolderViewModel profile, bool isThisPc) {
		List<FolderViewSummaryChip> chips = new(3);

		FolderViewSummaryChip modeChip = profile.ViewMode switch {
			ExplorerViewMode.Thumbnails => new(
				IconNameEnum.Grid_Regular,
				ThumbnailSizePresetModel.FormatDimensionsCompact(profile.ThumbnailCardSize, profile.ThumbnailCardHeight),
				LocalizationManager.FormatText(AppStrings.Settings_Item_ThumbGridFormat, ThumbnailSizePresetModel.FormatDimensions(profile.ThumbnailCardSize, profile.ThumbnailCardHeight)),
				FolderViewSummaryChipTone.Accent,
				IsMonospace: true
			),
			ExplorerViewMode.Waterfall => new(
				IconNameEnum.Board_Regular,
				$"{WaterfallViewLimits.ClampBaseSize(profile.WaterfallBaseSize)}px",
				LocalizationManager.FormatText(AppStrings.Settings_Item_WaterfallFormat, WaterfallViewLimits.ClampBaseSize(profile.WaterfallBaseSize)),
				FolderViewSummaryChipTone.Accent,
				IsMonospace: true
			),
			ExplorerViewMode.ThisPcContentBars => new(
				IconNameEnum.HardDrive_Regular,
				AppStrings.MainVm_StatusShort_WideBars,
				AppStrings.ViewMenu_ThisPcWideBars,
				FolderViewSummaryChipTone.Accent
			),
			ExplorerViewMode.ThisPcTiles => new(
				IconNameEnum.Apps_Regular,
				AppStrings.MainVm_StatusShort_Tiles,
				AppStrings.ViewMenu_ThisPcCompactTiles,
				FolderViewSummaryChipTone.Accent
			),
			_ => new(
				IconNameEnum.Table_Regular,
				profile.ListFontSize.ToString(CultureInfo.InvariantCulture),
				LocalizationManager.FormatText(AppStrings.Settings_Item_DetailsTableFormat, profile.ListFontSize),
				FolderViewSummaryChipTone.Accent,
				IsMonospace: true
			),
		};
		chips.Add(modeChip);

		if (profile.GroupBy != FileGroupBy.None) {
			string grpName = FileGroupOptions.GetDisplayLabel(profile.GroupBy, isThisPc);
			chips.Add(new FolderViewSummaryChip(
				IconNameEnum.GroupList_Regular,
				grpName,
				LocalizationManager.FormatText(AppStrings.Settings_Item_GroupByFormat, grpName),
				FolderViewSummaryChipTone.Folder
			));
		}

		string sortCol = FolderViewRuleModel.GetSortColumnShortName(profile.SortColumn);
		chips.Add(new FolderViewSummaryChip(
			profile.SortAscending ? IconNameEnum.ArrowSortUp_Regular : IconNameEnum.ArrowSortDown_Regular,
			sortCol,
			LocalizationManager.FormatText(profile.SortAscending ? AppStrings.Settings_Item_SortAscFormat : AppStrings.Settings_Item_SortDescFormat, sortCol),
			FolderViewSummaryChipTone.Success
		));

		return chips;
	}

	public FolderViewRuleModel ToModel() {
		FolderViewRuleModel copy = model.Clone();
		copy.IsEnabled = IsEnabled;
		copy.NormalizeInPlace();
		return copy;
	}
}

public sealed class ThumbnailSizePresetItemViewModel : BindableBase {
	public string Id { get; }

	public string Name { get; set => SetProperty(ref field, value ?? string.Empty, nameof(Name)); } = string.Empty;

	public string WidthText {
		get;
		set => SetProperty(ref field, value ?? string.Empty, nameof(WidthText));
	} = string.Empty;

	public string HeightText {
		get;
		set => SetProperty(ref field, value ?? string.Empty, nameof(HeightText));
	} = string.Empty;

	public int ShortcutSlot {
		get;
		set => SetProperty(ref field, Math.Clamp(value, 0, ThumbnailSizePresetModel.MaxShortcutSlot), nameof(ShortcutSlot));
	}

	public bool IsDefault {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsDefault))) {
				RaisePropertyChanged(nameof(DefaultBadgeVisibility));
			}
		}
	}

	public Visibility DefaultBadgeVisibility => IsDefault ? Visibility.Visible : Visibility.Collapsed;

	public ThumbnailSizePresetItemViewModel(ThumbnailSizePresetModel model) {
		Id = string.IsNullOrWhiteSpace(model.Id) ? Guid.NewGuid().ToString("N") : model.Id;
		Name = model.Name;
		WidthText = ThumbnailSizePresetModel.ClampDimension(model.Width).ToString(CultureInfo.InvariantCulture);
		HeightText = ThumbnailSizePresetModel.ResolveHeight(model.Width, model.Height).ToString(CultureInfo.InvariantCulture);
		ShortcutSlot = Math.Clamp(model.ShortcutSlot, 0, ThumbnailSizePresetModel.MaxShortcutSlot);
	}

	public bool TryParseDimensions(out int width, out int height) {
		width = 0;
		height = 0;
		string wRaw = (WidthText ?? string.Empty).Trim();
		string hRaw = (HeightText ?? string.Empty).Trim();
		if (!int.TryParse(wRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int w)
			|| !int.TryParse(hRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int h)) {
			return false;
		}
		if (w is < ThumbnailSizePresetModel.MinDimension or > ThumbnailSizePresetModel.MaxDimension
			|| h is < ThumbnailSizePresetModel.MinDimension or > ThumbnailSizePresetModel.MaxDimension) {
			return false;
		}
		width = w;
		height = h;
		return true;
	}

	public ThumbnailSizePresetModel ToModel() {
		int w = TryParseDimensions(out int parsedW, out int parsedH) ? parsedW : ThumbnailSizePresetModel.DefaultWidth;
		int h = parsedH > 0 ? parsedH : ThumbnailSizePresetModel.DefaultHeight;
		string trimmedName = (Name ?? string.Empty).Trim();
		return new ThumbnailSizePresetModel {
			Id = Id,
			Name = trimmedName.Length > 0 ? trimmedName : $"{w}×{h}",
			Width = w,
			Height = h,
			ShortcutSlot = ShortcutSlot,
		};
	}
}

internal sealed class ContextMenuGroupViewModel {
	public string GroupTitle { get; }

	public string ScopeBadgeText { get; }

	public Visibility ScopeBadgeVisibility => string.IsNullOrEmpty(ScopeBadgeText) ? Visibility.Collapsed : Visibility.Visible;

	public Thickness HeaderMargin { get; }

	public IReadOnlyList<ContextMenuItemPlacementViewModel> Items { get; }

	public int ItemCount => Items.Count;

	public ContextMenuGroupViewModel(
		string groupTitle,
		string scopeBadgeText,
		bool isFirstGroup,
		IReadOnlyList<ContextMenuItemPlacementViewModel> items
	) {
		GroupTitle = groupTitle;
		ScopeBadgeText = scopeBadgeText;
		HeaderMargin = isFirstGroup ? new Thickness(0, 0, 0, 6) : new Thickness(0, 14, 0, 6);
		Items = items;
	}
}

internal sealed class ContextMenuItemPlacementViewModel : BindableBase {
	public static IReadOnlyList<SettingChoiceItem<ContextMenuItemPlacement>> PlacementChoices => [
		new SettingChoiceItem<ContextMenuItemPlacement>(ContextMenuItemPlacement.TopLevel, AppStrings.Settings_Item_CtxTopLevel),
		new SettingChoiceItem<ContextMenuItemPlacement>(ContextMenuItemPlacement.MoreSubmenu, AppStrings.Settings_Item_CtxMoreSubmenu),
		new SettingChoiceItem<ContextMenuItemPlacement>(ContextMenuItemPlacement.Hidden, AppStrings.Settings_Item_CtxHidden),
	];

	public string Key { get; }

	public string GroupTitle { get; }

	public string DisplayTitle { get; }

	public ContextMenuItemPlacement DefaultPlacement { get; }

	public Visibility GroupHeaderVisibility { get; }

	public Thickness RowBorderThickness { get; internal set; } = new Thickness(0, 0, 0, 1);

	public ContextMenuItemPlacement Placement { get; set => SetProperty(ref field, value, nameof(Placement)); }

	public ContextMenuItemPlacementViewModel(
		ContextMenuItemDescriptor descriptor,
		ContextMenuItemPlacement currentPlacement,
		bool showGroupHeader
	) {
		Key = descriptor.Key;
		GroupTitle = descriptor.GroupTitle;
		DisplayTitle = descriptor.DisplayTitle;
		DefaultPlacement = descriptor.DefaultPlacement;
		GroupHeaderVisibility = showGroupHeader ? Visibility.Visible : Visibility.Collapsed;
		Placement = currentPlacement;
	}
}
