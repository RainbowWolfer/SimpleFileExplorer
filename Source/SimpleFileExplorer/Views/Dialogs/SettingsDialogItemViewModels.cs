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
		PluginRuntimeState.StandbyLazy => "按需待命",
		PluginRuntimeState.Faulted => "已熔断",
		PluginRuntimeState.SafeModeSkipped => "安全模式跳过",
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
		TrackLabel = desc.TrackKind == PluginTrackKind.CoreSdk ? "核心 SDK" : "轻量插件";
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

	public string TargetPath {
		get => GetProperty(() => TargetPath) ?? string.Empty;
		set => SetProperty(() => TargetPath, value);
	}

	public string OpenActionLabel => IsFileTarget ? "定位" : "打开";

	public string CopyButtonLabel {
		get => GetProperty(() => CopyButtonLabel) ?? "复制";
		private set => SetProperty(() => CopyButtonLabel, value);
	}

	public IDelegateCommand CopyPathCommand => field ??= new DelegateCommand(CopyPathToClipboard);

	public IDelegateCommand OpenPathCommand => field ??= new DelegateCommand(OpenOrRevealInSystemExplorer);

	public AboutPathItemViewModel(string label, string targetPath, bool isFileTarget) {
		Label = label;
		IsFileTarget = isFileTarget;
		TargetPath = targetPath;
		CopyButtonLabel = "复制";
	}

	private void CopyPathToClipboard() {
		if (string.IsNullOrWhiteSpace(TargetPath)) {
			return;
		}
		try {
			Clipboard.SetText(TargetPath);
			CopyButtonLabel = "已复制";
			copyFeedbackTimer?.Stop();
			copyFeedbackTimer = new DispatcherTimer {
				Interval = TimeSpan.FromMilliseconds(1200),
			};
			copyFeedbackTimer.Tick += (_, _) => {
				copyFeedbackTimer?.Stop();
				CopyButtonLabel = "复制";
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

	public bool IsEnabled {
		get => GetProperty(() => IsEnabled);
		set => SetProperty(() => IsEnabled, value);
	}

	public string Alias {
		get => GetProperty(() => Alias) ?? string.Empty;
		set {
			if (SetProperty(() => Alias, value)) {
				RaisePropertyChanged(nameof(HasInvalidAlias));
			}
		}
	}

	public string TargetPath {
		get => GetProperty(() => TargetPath) ?? string.Empty;
		set => SetProperty(() => TargetPath, value);
	}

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
		IsEnabled = model.Enabled;
		Alias = model.Alias;
		TargetPath = model.TargetPath;
	}

	public PathAliasModel ToModel() {
		PathAliasModel m = new() {
			Enabled = IsEnabled,
			Alias = Alias,
			TargetPath = TargetPath,
		};
		m.NormalizeInPlace();
		return m;
	}
}

internal sealed class CustomHideRuleItemViewModel : BindableBase {
	private readonly Action<CustomHideRuleItemViewModel> onDeleteRequested;

	public bool IsEnabled {
		get => GetProperty(() => IsEnabled);
		set => SetProperty(() => IsEnabled, value);
	}

	public string Name {
		get => GetProperty(() => Name) ?? string.Empty;
		set => SetProperty(() => Name, value);
	}

	public string Expression {
		get => GetProperty(() => Expression) ?? string.Empty;
		set {
			if (SetProperty(() => Expression, value)) {
				RefreshRegexValidation();
			}
		}
	}

	public SearchTargetKind TargetKind {
		get => GetProperty(() => TargetKind);
		set => SetProperty(() => TargetKind, value);
	}

	public bool UseRegex {
		get => GetProperty(() => UseRegex);
		set {
			if (SetProperty(() => UseRegex, value)) {
				RefreshRegexValidation();
			}
		}
	}

	public bool CaseSensitive {
		get => GetProperty(() => CaseSensitive);
		set => SetProperty(() => CaseSensitive, value);
	}

	public bool HasRegexError {
		get => GetProperty(() => HasRegexError);
		private set => SetProperty(() => HasRegexError, value);
	}

	public string RegexErrorMessage {
		get => GetProperty(() => RegexErrorMessage) ?? string.Empty;
		private set => SetProperty(() => RegexErrorMessage, value);
	}

	public IDelegateCommand DeleteSelfCommand => field ??= new DelegateCommand(() => onDeleteRequested(this));

	public CustomHideRuleItemViewModel(CustomHideRuleModel model, Action<CustomHideRuleItemViewModel> onDeleteRequested) {
		this.onDeleteRequested = onDeleteRequested;
		IsEnabled = model.IsEnabled;
		Name = model.Name;
		Expression = model.Expression;
		TargetKind = model.TargetKind;
		UseRegex = model.UseRegex;
		CaseSensitive = model.CaseSensitive;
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
		CustomHideRuleModel m = new() {
			IsEnabled = IsEnabled,
			Name = Name,
			Expression = Expression,
			TargetKind = TargetKind,
			UseRegex = UseRegex,
			CaseSensitive = CaseSensitive,
		};
		m.NormalizeInPlace();
		return m;
	}
}

internal sealed class CustomIconRuleItemViewModel : BindableBase {
	private readonly Action<CustomIconRuleItemViewModel> onPickIconRequested;
	private readonly Action<CustomIconRuleItemViewModel, int> onMoveRequested;
	private readonly Action<CustomIconRuleItemViewModel> onDeleteRequested;

	public bool IsEnabled {
		get => GetProperty(() => IsEnabled);
		set => SetProperty(() => IsEnabled, value);
	}

	public string Name {
		get => GetProperty(() => Name) ?? string.Empty;
		set => SetProperty(() => Name, value);
	}

	public string Expression {
		get => GetProperty(() => Expression) ?? string.Empty;
		set {
			if (SetProperty(() => Expression, value)) {
				RefreshRegexValidation();
			}
		}
	}

	public SearchTargetKind TargetKind {
		get => GetProperty(() => TargetKind);
		set => SetProperty(() => TargetKind, value);
	}

	public bool UseRegex {
		get => GetProperty(() => UseRegex);
		set {
			if (SetProperty(() => UseRegex, value)) {
				RefreshRegexValidation();
			}
		}
	}

	public bool CaseSensitive {
		get => GetProperty(() => CaseSensitive);
		set => SetProperty(() => CaseSensitive, value);
	}

	public CustomIconSourceKind SourceKind {
		get => GetProperty(() => SourceKind);
		set {
			if (SetProperty(() => SourceKind, value)) {
				RefreshIconPreview();
			}
		}
	}

	public IconNameEnum BuiltInIcon {
		get => GetProperty(() => BuiltInIcon);
		set {
			if (SetProperty(() => BuiltInIcon, value)) {
				RefreshIconPreview();
			}
		}
	}

	public string IconColorHex {
		get => GetProperty(() => IconColorHex) ?? string.Empty;
		set {
			if (SetProperty(() => IconColorHex, (value ?? string.Empty).Trim())) {
				RefreshIconPreview();
			}
		}
	}

	public string ExternalIconPath {
		get => GetProperty(() => ExternalIconPath) ?? string.Empty;
		set {
			if (SetProperty(() => ExternalIconPath, (value ?? string.Empty).Trim())) {
				RefreshIconPreview();
			}
		}
	}

	public int ExternalIconIndex {
		get => GetProperty(() => ExternalIconIndex);
		set {
			if (SetProperty(() => ExternalIconIndex, Math.Max(0, value))) {
				RefreshIconPreview();
			}
		}
	}

	public bool HasRegexError {
		get => GetProperty(() => HasRegexError);
		private set => SetProperty(() => HasRegexError, value);
	}

	public string RegexErrorMessage {
		get => GetProperty(() => RegexErrorMessage) ?? string.Empty;
		private set => SetProperty(() => RegexErrorMessage, value);
	}

	public ImageSource? PreviewExternalImage {
		get => GetProperty(() => PreviewExternalImage);
		private set => SetProperty(() => PreviewExternalImage, value);
	}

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
		IsEnabled = normalized.IsEnabled;
		Name = normalized.Name;
		Expression = normalized.Expression;
		TargetKind = normalized.TargetKind;
		UseRegex = normalized.UseRegex;
		CaseSensitive = normalized.CaseSensitive;
		SourceKind = normalized.SourceKind;
		BuiltInIcon = normalized.BuiltInIcon;
		IconColorHex = normalized.IconColorHex;
		ExternalIconPath = normalized.ExternalIconPath;
		ExternalIconIndex = normalized.ExternalIconIndex;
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
		CustomIconRuleModel m = new() {
			IsEnabled = IsEnabled,
			Name = Name,
			Expression = Expression,
			TargetKind = TargetKind,
			UseRegex = UseRegex,
			CaseSensitive = CaseSensitive,
			SourceKind = SourceKind,
			BuiltInIcon = BuiltInIcon,
			IconColorHex = IconColorHex,
			ExternalIconPath = ExternalIconPath,
			ExternalIconIndex = ExternalIconIndex,
		};
		m.NormalizeInPlace();
		return m;
	}
}

internal sealed class LogCategoryToggleItemViewModel(AppLogCategory category, string label) : BindableBase {
	public AppLogCategory Category { get; } = category;

	public string Label { get; } = label;

	public bool IsEnabled {
		get => GetProperty(() => IsEnabled);
		set => SetProperty(() => IsEnabled, value);
	}
}

internal sealed class SystemTreeEntryItemViewModel : BindableBase {
	public SystemTreeFolderKind Kind { get; }

	public string Label { get; }

	public IconNameEnum Icon { get; }

	public string PhysicalPathText { get; }

	public bool IsEnabled {
		get => GetProperty(() => IsEnabled);
		set => SetProperty(() => IsEnabled, value);
	}

	public SystemTreeEntryItemViewModel(SystemTreeEntryConfigModel model) {
		Kind = model.Kind;
		Label = SystemTreeEntryConfigModel.GetSettingLabel(model.Kind);
		Icon = SystemTreeEntryConfigModel.GetIcon(model.Kind);
		PhysicalPathText = SystemTreeEntryConfigModel.TryResolvePhysicalPath(model.Kind) ?? "当前系统未检测到该目录";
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
		get => GetProperty(() => TextValue) ?? "0";
		set {
			if (SetProperty(() => TextValue, value) && !suppressTextCallback) {
				string trimmed = (value ?? string.Empty).Trim();
				if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)) {
					setter(targetModel, parsed);
					targetModel.NormalizeInPlace();
					onMutated();
				}
			}
		}
	}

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

	public string ScopeBadgeText => Definition.Scope == ShortcutScope.Global ? "全局" : "列表";

	public string DefaultPrimary => KeyboardShortcutService.NormalizeStoredChordText(Definition.DefaultPrimary);

	public string DefaultSecondary => KeyboardShortcutService.NormalizeStoredChordText(Definition.DefaultSecondary);

	public string PrimaryKey {
		get => GetProperty(() => PrimaryKey) ?? string.Empty;
		set {
			if (SetProperty(() => PrimaryKey, value)) {
				RaisePropertyChanged(nameof(PrimaryDisplayText));
				RaisePropertyChanged(nameof(HasPrimaryValue));
				RaisePropertyChanged(nameof(PrimaryClearVisibility));
				RaisePropertyChanged(nameof(IsModified));
				RaisePropertyChanged(nameof(ModifiedDotVisibility));
				RaisePropertyChanged(nameof(ResetVisibility));
				RaisePropertyChanged(nameof(IsUnbound));
			}
		}
	}

	public string SecondaryKey {
		get => GetProperty(() => SecondaryKey) ?? string.Empty;
		set {
			if (SetProperty(() => SecondaryKey, value)) {
				RaisePropertyChanged(nameof(SecondaryDisplayText));
				RaisePropertyChanged(nameof(HasSecondaryValue));
				RaisePropertyChanged(nameof(SecondaryClearVisibility));
				RaisePropertyChanged(nameof(IsModified));
				RaisePropertyChanged(nameof(ModifiedDotVisibility));
				RaisePropertyChanged(nameof(ResetVisibility));
				RaisePropertyChanged(nameof(IsUnbound));
			}
		}
	}

	public bool IsRecordingPrimary {
		get => GetProperty(() => IsRecordingPrimary);
		set {
			if (SetProperty(() => IsRecordingPrimary, value)) {
				RaisePropertyChanged(nameof(PrimaryDisplayText));
				RaisePropertyChanged(nameof(PrimaryClearVisibility));
			}
		}
	}

	public bool IsRecordingSecondary {
		get => GetProperty(() => IsRecordingSecondary);
		set {
			if (SetProperty(() => IsRecordingSecondary, value)) {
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

	public string PrimaryDisplayText => IsRecordingPrimary ? "按下按键..." : (HasPrimaryValue ? PrimaryKey : "未设置");

	public string SecondaryDisplayText => IsRecordingSecondary ? "按下按键..." : (HasSecondaryValue ? SecondaryKey : "未设置");

	public Visibility PrimaryClearVisibility => HasPrimaryValue && !IsRecordingPrimary ? Visibility.Visible : Visibility.Collapsed;

	public Visibility SecondaryClearVisibility => HasSecondaryValue && !IsRecordingSecondary ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ModifiedDotVisibility => IsModified ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ResetVisibility => IsModified ? Visibility.Visible : Visibility.Hidden;

	public bool HasPrimaryConflict {
		get => GetProperty(() => HasPrimaryConflict);
		set => SetProperty(() => HasPrimaryConflict, value);
	}

	public bool HasSecondaryConflict {
		get => GetProperty(() => HasSecondaryConflict);
		set => SetProperty(() => HasSecondaryConflict, value);
	}

	public bool HasConflict {
		get => GetProperty(() => HasConflict);
		set {
			if (SetProperty(() => HasConflict, value)) {
				RaisePropertyChanged(nameof(ConflictVisibility));
			}
		}
	}

	public string ConflictMessage {
		get => GetProperty(() => ConflictMessage) ?? string.Empty;
		set => SetProperty(() => ConflictMessage, value);
	}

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

	public bool IsSelected {
		get => GetProperty(() => IsSelected);
		set => SetProperty(() => IsSelected, value);
	}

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
		get => GetProperty(() => IsExpanded);
		set {
			if (SetProperty(() => IsExpanded, value)) {
				RaisePropertyChanged(nameof(ExpanderIcon));
			}
		}
	}

	public IconNameEnum ExpanderIcon => IsExpanded
		? IconNameEnum.ChevronDown_Regular
		: IconNameEnum.ChevronRight_Regular;

	public bool ContainsSelectedChild {
		get => GetProperty(() => ContainsSelectedChild);
		set => SetProperty(() => ContainsSelectedChild, value);
	}

	public bool IsSelected {
		get => GetProperty(() => IsSelected);
		set {
			if (SetProperty(() => IsSelected, value)) {
				RaisePropertyChanged(nameof(IsTreeBranchTickActive));
			}
		}
	}

	public bool IsLastInGroup {
		get => GetProperty(() => IsLastInGroup);
		set {
			if (SetProperty(() => IsLastInGroup, value)) {
				RaisePropertyChanged(nameof(TreeBottomLineVisibility));
			}
		}
	}

	public bool IsTreeTopLineActive {
		get => GetProperty(() => IsTreeTopLineActive);
		set => SetProperty(() => IsTreeTopLineActive, value);
	}

	public bool IsTreeBottomLineActive {
		get => GetProperty(() => IsTreeBottomLineActive);
		set => SetProperty(() => IsTreeBottomLineActive, value);
	}

	public bool IsTreeBranchTickActive => IsSelected;

	public Visibility TreeBottomLineVisibility => IsLastInGroup ? Visibility.Collapsed : Visibility.Visible;

	public Visibility GroupHeaderVisibility => IsGroupHeader ? Visibility.Visible : Visibility.Collapsed;

	public Visibility LeafItemVisibility => IsGroupHeader ? Visibility.Collapsed : Visibility.Visible;
}

internal sealed class ColorFilterRuleItemViewModel : BindableBase {
	public bool IsEnabled {
		get => GetProperty(() => IsEnabled);
		set {
			if (SetProperty(() => IsEnabled, value)) {
				RaisePropertyChanged(nameof(RowContentOpacity));
			}
		}
	}

	public string Name {
		get => GetProperty(() => Name) ?? string.Empty;
		set {
			if (SetProperty(() => Name, value)) {
				RaisePropertyChanged(nameof(DisplayTitle));
			}
		}
	}

	public string Expression {
		get => GetProperty(() => Expression) ?? string.Empty;
		set {
			if (SetProperty(() => Expression, value)) {
				RaisePropertyChanged(nameof(DisplayTitle));
			}
		}
	}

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
		get => GetProperty(() => TextColorHex);
		set {
			if (SetProperty(() => TextColorHex, value)) {
				RefreshPreviewProperties();
			}
		}
	}

	public string? BackColorHex {
		get => GetProperty(() => BackColorHex);
		set {
			if (SetProperty(() => BackColorHex, value)) {
				RefreshPreviewProperties();
			}
		}
	}

	public bool IsBold {
		get => GetProperty(() => IsBold);
		set {
			if (SetProperty(() => IsBold, value)) {
				RefreshPreviewProperties();
			}
		}
	}

	public SolidColorBrush PreviewForeBrush {
		get => GetProperty(() => PreviewForeBrush);
		private set => SetProperty(() => PreviewForeBrush, value);
	}

	public SolidColorBrush PreviewBackBrush {
		get => GetProperty(() => PreviewBackBrush);
		private set => SetProperty(() => PreviewBackBrush, value);
	}

	public FontWeight PreviewFontWeight {
		get => GetProperty(() => PreviewFontWeight);
		private set => SetProperty(() => PreviewFontWeight, value);
	}

	public CornerRadius PreviewCornerRadius {
		get => GetProperty(() => PreviewCornerRadius);
		private set => SetProperty(() => PreviewCornerRadius, value);
	}

	public Thickness PreviewPillPadding {
		get => GetProperty(() => PreviewPillPadding);
		private set => SetProperty(() => PreviewPillPadding, value);
	}

	public ColorFilterRuleItemViewModel(ColorFilterRuleModel source) {
		ColorFilterRuleModel normalized = source.Clone();
		IsEnabled = normalized.IsEnabled;
		SetProperty(() => Name, normalized.Name);
		SetProperty(() => Expression, normalized.Expression);
		SetProperty(() => TextColorHex, normalized.TextColorHex);
		SetProperty(() => BackColorHex, normalized.BackColorHex);
		SetProperty(() => IsBold, normalized.IsBold);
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
		ColorFilterRuleModel model = new() {
			IsEnabled = IsEnabled,
			Name = Name.Trim(),
			Expression = Expression.Trim(),
			TextColorHex = ColorHexHelper.TryParseHexColor(TextColorHex, out _) ? TextColorHex : null,
			BackColorHex = ColorHexHelper.TryParseHexColor(BackColorHex, out _) ? BackColorHex : null,
			IsBold = IsBold,
		};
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
		get => GetProperty(() => IsEnabled);
		set {
			if (SetProperty(() => IsEnabled, value)) {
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
					FolderRuleMatchScope.ThisFolderAndSubfolders => "  [含子文件夹]",
					FolderRuleMatchScope.SubfoldersOnly => "  [仅子文件夹]",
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
		SetProperty(() => IsEnabled, model.IsEnabled);
		SummaryChips = BuildRuleSummaryChips(model);
	}

	public void UpdateFromModel(FolderViewRuleModel updated) {
		model = updated.Clone();
		model.NormalizeInPlace();
		SetProperty(() => IsEnabled, model.IsEnabled);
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
					$"缩略图视图 {ThumbnailSizePresetModel.FormatDimensions(rule.ThumbnailCardSize, rule.ThumbnailCardHeight)}",
					FolderViewSummaryChipTone.Accent,
					IsMonospace: true
				),
				ExplorerViewMode.Waterfall => new(
					IconNameEnum.Board_Regular,
					$"{WaterfallViewLimits.ClampBaseSize(rule.WaterfallBaseSize)}px",
					$"瀑布流画廊 {WaterfallViewLimits.ClampBaseSize(rule.WaterfallBaseSize)} px",
					FolderViewSummaryChipTone.Accent,
					IsMonospace: true
				),
				ExplorerViewMode.ThisPcContentBars => new(
					IconNameEnum.HardDrive_Regular,
					"宽条",
					"此电脑横向宽容量条视图",
					FolderViewSummaryChipTone.Accent
				),
				ExplorerViewMode.ThisPcTiles => new(
					IconNameEnum.Apps_Regular,
					"磁贴",
					"此电脑多列紧凑磁贴视图",
					FolderViewSummaryChipTone.Accent
				),
				_ => new(
					IconNameEnum.Table_Regular,
					rule.ListFontSize.ToString(CultureInfo.InvariantCulture),
					$"详细信息表格 {rule.ListFontSize} px",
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
					$"按{grpName}分组",
					FolderViewSummaryChipTone.Folder
				));
			}

			string sortCol = FolderViewRuleModel.GetSortColumnShortName(rule.SortColumn);
			chips.Add(new FolderViewSummaryChip(
				rule.SortAscending ? IconNameEnum.ArrowSortUp_Regular : IconNameEnum.ArrowSortDown_Regular,
				sortCol,
				rule.SortAscending ? $"按{sortCol}升序" : $"按{sortCol}降序",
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
				visCount > 0 ? $"{visCount}列" : "列",
				visCount > 0 ? $"自定义列布局 ({visCount} 列)" : "自定义列布局",
				FolderViewSummaryChipTone.Muted,
				IsMonospace: visCount > 0
			));
		}

		if (rule.ApplyVisualFilter && !string.IsNullOrWhiteSpace(rule.VisualFilter)) {
			chips.Add(new FolderViewSummaryChip(
				IconNameEnum.Filter_Regular,
				rule.VisualFilter.Trim(),
				$"自动过滤: {rule.VisualFilter.Trim()}",
				FolderViewSummaryChipTone.Folder,
				IsMonospace: true
			));
		}

		if (rule.ApplyBranchView && rule.EnableBranchView) {
			string depthText = rule.BranchMaxDepth > 0 ? $"{rule.BranchMaxDepth}层" : "不限";
			chips.Add(new FolderViewSummaryChip(
				IconNameEnum.BranchFork_Regular,
				"展开视图",
				$"自动开启展开视图 ({(rule.BranchIncludeFolders ? "含目录" : "仅文件")} · {depthText})",
				FolderViewSummaryChipTone.Accent
			));
		}

		if (chips.Count == 0) {
			chips.Add(new FolderViewSummaryChip(
				IconNameEnum.Info_Regular,
				"无覆盖",
				"未启用任何视图覆盖项",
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
				$"缩略图网格 {ThumbnailSizePresetModel.FormatDimensions(profile.ThumbnailCardSize, profile.ThumbnailCardHeight)}",
				FolderViewSummaryChipTone.Accent,
				IsMonospace: true
			),
			ExplorerViewMode.Waterfall => new(
				IconNameEnum.Board_Regular,
				$"{WaterfallViewLimits.ClampBaseSize(profile.WaterfallBaseSize)}px",
				$"瀑布流画廊 {WaterfallViewLimits.ClampBaseSize(profile.WaterfallBaseSize)} px",
				FolderViewSummaryChipTone.Accent,
				IsMonospace: true
			),
			ExplorerViewMode.ThisPcContentBars => new(
				IconNameEnum.HardDrive_Regular,
				"宽条",
				"横向宽容量条",
				FolderViewSummaryChipTone.Accent
			),
			ExplorerViewMode.ThisPcTiles => new(
				IconNameEnum.Apps_Regular,
				"磁贴",
				"多列紧凑磁贴",
				FolderViewSummaryChipTone.Accent
			),
			_ => new(
				IconNameEnum.Table_Regular,
				profile.ListFontSize.ToString(CultureInfo.InvariantCulture),
				$"详细信息表格 {profile.ListFontSize} px",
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
				$"按{grpName}分组",
				FolderViewSummaryChipTone.Folder
			));
		}

		string sortCol = FolderViewRuleModel.GetSortColumnShortName(profile.SortColumn);
		chips.Add(new FolderViewSummaryChip(
			profile.SortAscending ? IconNameEnum.ArrowSortUp_Regular : IconNameEnum.ArrowSortDown_Regular,
			sortCol,
			profile.SortAscending ? $"按{sortCol}升序" : $"按{sortCol}降序",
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

	public string Name {
		get => GetProperty(() => Name) ?? string.Empty;
		set => SetProperty(() => Name, value ?? string.Empty);
	}

	public string WidthText {
		get => GetProperty(() => WidthText) ?? string.Empty;
		set => SetProperty(() => WidthText, value ?? string.Empty);
	}

	public string HeightText {
		get => GetProperty(() => HeightText) ?? string.Empty;
		set => SetProperty(() => HeightText, value ?? string.Empty);
	}

	public int ShortcutSlot {
		get => GetProperty(() => ShortcutSlot);
		set => SetProperty(() => ShortcutSlot, Math.Clamp(value, 0, ThumbnailSizePresetModel.MaxShortcutSlot));
	}

	public bool IsDefault {
		get => GetProperty(() => IsDefault);
		set {
			if (SetProperty(() => IsDefault, value)) {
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
	public static IReadOnlyList<SettingChoiceItem<ContextMenuItemPlacement>> PlacementChoices { get; } = [
		new SettingChoiceItem<ContextMenuItemPlacement>(ContextMenuItemPlacement.TopLevel, "一级显示"),
		new SettingChoiceItem<ContextMenuItemPlacement>(ContextMenuItemPlacement.MoreSubmenu, "收进更多操作"),
		new SettingChoiceItem<ContextMenuItemPlacement>(ContextMenuItemPlacement.Hidden, "隐藏"),
	];

	public string Key { get; }

	public string GroupTitle { get; }

	public string DisplayTitle { get; }

	public ContextMenuItemPlacement DefaultPlacement { get; }

	public Visibility GroupHeaderVisibility { get; }

	public Thickness RowBorderThickness { get; internal set; } = new Thickness(0, 0, 0, 1);

	public ContextMenuItemPlacement Placement {
		get => GetProperty(() => Placement);
		set => SetProperty(() => Placement, value);
	}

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
