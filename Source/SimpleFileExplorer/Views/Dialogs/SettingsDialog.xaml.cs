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

public partial class SettingsDialog : UserControl {
	private SettingsDialogViewModel? subscribedVm;

	public SettingsDialog() {
		InitializeComponent();
		DataContextChanged += SettingsDialog_DataContextChanged;
		DataContext = new SettingsDialogViewModel();
		Loaded += SettingsDialog_Loaded;
		Unloaded += SettingsDialog_Unloaded;
	}

	private void SettingsDialog_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e) {
		subscribedVm?.PropertyChanged -= ViewModel_PropertyChanged;
		subscribedVm = e.NewValue as SettingsDialogViewModel;
		subscribedVm?.PropertyChanged += ViewModel_PropertyChanged;
	}

	private void SettingsDialog_Loaded(object sender, RoutedEventArgs e) {
		if (subscribedVm is null && DataContext is SettingsDialogViewModel vm) {
			subscribedVm = vm;
			subscribedVm.PropertyChanged += ViewModel_PropertyChanged;
		}
		_ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ScrollSelectedNavNodeIntoView);
	}

	private void SettingsDialog_Unloaded(object sender, RoutedEventArgs e) {
		subscribedVm?.PropertyChanged -= ViewModel_PropertyChanged;
		subscribedVm = null;
	}

	private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e) {
		if (e.PropertyName == nameof(SettingsDialogViewModel.SelectedCategoryKey)) {
			_ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ScrollSelectedNavNodeIntoView);
		}
	}

	private void ScrollSelectedNavNodeIntoView() {
		if (DataContext is not SettingsDialogViewModel vm) {
			return;
		}
		foreach (SettingsNavNode node in vm.VisibleNavigationNodes) {
			if (!node.IsSelected) {
				continue;
			}
			if (NavItemsControl.ItemContainerGenerator.ContainerFromItem(node) is FrameworkElement container) {
				container.BringIntoView();
			}
			break;
		}
	}

	private void RulesListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e) {
		DependencyObject? source = e.OriginalSource as DependencyObject;
		if (ViewHelper.FindVisualParent<CheckBox>(source) is not null) {
			return;
		}
		if (ViewHelper.FindVisualParent<ListBoxItem>(source) is null) {
			return;
		}
		if (DataContext is SettingsDialogViewModel vm && vm.HasSelectedRule) {
			vm.EditRuleCommand.Execute(null);
			e.Handled = true;
		}
	}

	private void RulesListBox_PreviewKeyDown(object sender, KeyEventArgs e) {
		if (DataContext is not SettingsDialogViewModel vm || !vm.HasSelectedRule) {
			return;
		}

		ModifierKeys mods = Keyboard.Modifiers;
		if (e.Key == Key.Delete && mods == ModifierKeys.None) {
			vm.DeleteRuleCommand.Execute(null);
			e.Handled = true;
		} else if (e.Key == Key.Up && (mods & ModifierKeys.Control) != 0) {
			if (vm.CanMoveRuleUp) {
				vm.MoveRuleUpCommand.Execute(null);
			}
			e.Handled = true;
		} else if (e.Key == Key.Down && (mods & ModifierKeys.Control) != 0) {
			if (vm.CanMoveRuleDown) {
				vm.MoveRuleDownCommand.Execute(null);
			}
			e.Handled = true;
		}
	}

	private void FolderViewRulesListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e) {
		DependencyObject? source = e.OriginalSource as DependencyObject;
		if (ViewHelper.FindVisualParent<CheckBox>(source) is not null) {
			return;
		}
		if (ViewHelper.FindVisualParent<ListBoxItem>(source) is null) {
			return;
		}
		if (DataContext is SettingsDialogViewModel vm && vm.HasSelectedFolderViewRule) {
			vm.EditFolderViewRuleCommand.Execute(null);
			e.Handled = true;
		}
	}

	private void FolderViewRulesListBox_PreviewKeyDown(object sender, KeyEventArgs e) {
		if (DataContext is not SettingsDialogViewModel vm || !vm.HasSelectedFolderViewRule) {
			return;
		}

		ModifierKeys mods = Keyboard.Modifiers;
		if (e.Key == Key.Delete && mods == ModifierKeys.None) {
			vm.DeleteFolderViewRuleCommand.Execute(null);
			e.Handled = true;
		} else if (e.Key == Key.Up && (mods & ModifierKeys.Control) != 0) {
			if (vm.CanMoveFolderViewRuleUp) {
				vm.MoveFolderViewRuleUpCommand.Execute(null);
			}
			e.Handled = true;
		} else if (e.Key == Key.Down && (mods & ModifierKeys.Control) != 0) {
			if (vm.CanMoveFolderViewRuleDown) {
				vm.MoveFolderViewRuleDownCommand.Execute(null);
			}
			e.Handled = true;
		}
	}

	private void SettingsDialog_PreviewKeyDown(object sender, KeyEventArgs e) {
		if (DataContext is not SettingsDialogViewModel vm || !vm.IsRecordingShortcut) {
			return;
		}

		ModifierKeys mods = Keyboard.Modifiers;
		Key actualKey = e.Key == Key.System ? e.SystemKey : e.Key;

		if (actualKey == Key.Escape && mods == ModifierKeys.None) {
			vm.CancelActiveShortcutRecording();
			e.Handled = true;
			return;
		}

		if (ShortcutChord.IsModifierKey(actualKey)) {
			e.Handled = true;
			return;
		}

		if (ShortcutChord.ValidateForBinding(mods, actualKey, out ShortcutChord chord, out string rejectReason)) {
			vm.CommitRecordedShortcut(chord);
		} else {
			vm.SetShortcutValidationError(rejectReason);
		}
		e.Handled = true;
	}

	private void SettingsDialog_PreviewMouseDown(object sender, MouseButtonEventArgs e) {
		if (DataContext is not SettingsDialogViewModel vm || !vm.IsRecordingShortcut) {
			return;
		}
		DependencyObject? source = e.OriginalSource as DependencyObject;
		Button? btn = ViewHelper.FindVisualParent<Button>(source);
		if (btn is not null && string.Equals(btn.Tag as string, "ShortcutSlotButton", StringComparison.Ordinal)) {
			return;
		}
		vm.CancelActiveShortcutRecording();
	}

	private void ShortcutManageButton_Click(object sender, RoutedEventArgs e) {
		if (DataContext is not SettingsDialogViewModel vm) {
			return;
		}
		vm.CancelActiveShortcutRecording();

		ContextMenu menu = new() {
			PlacementTarget = ShortcutManageButton,
			Placement = System.Windows.Controls.Primitives.PlacementMode.Relative,
		};
		menu.Opened += (_, _) => {
			menu.HorizontalOffset = Math.Min(0.0, ShortcutManageButton.ActualWidth - menu.ActualWidth);
			menu.VerticalOffset = ShortcutManageButton.ActualHeight + 2.0;
		};

		MenuItem copyModifiedItem = new() {
			Header = new TextBlock { Text = "复制已修改快捷键清单", FontSize = 12.0 },
			Icon = new IconView { Icon = IconNameEnum.Copy_Regular, FontSize = 16.0 },
			IsEnabled = vm.ModifiedShortcutCount > 0,
		};
		copyModifiedItem.Click += (_, _) => vm.CopyModifiedShortcutsToClipboard();
		_ = menu.Items.Add(copyModifiedItem);

		_ = menu.Items.Add(new Separator());

		string resetLabel = vm.ModifiedShortcutCount > 0
			? $"恢复全部默认快捷键 ({vm.ModifiedShortcutCount} 项)..."
			: "恢复全部默认快捷键...";
		MenuItem resetAllItem = new() {
			Header = new TextBlock { Text = resetLabel, FontSize = 12.0 },
			Icon = new IconView { Icon = IconNameEnum.ArrowReset_Regular, FontSize = 16.0 },
			IsEnabled = vm.ModifiedShortcutCount > 0,
		};
		resetAllItem.Click += (_, _) => vm.ResetAllShortcutsCommand.Execute(null);
		_ = menu.Items.Add(resetAllItem);

		menu.IsOpen = true;
	}
}

internal static class SettingsCategoryKeys {
	public const string TreeAndList = "TreeAndList";
	public const string FolderViews = "FolderViews";
	public const string Thumbnails = "Thumbnails";
	public const string SizeAndSort = "SizeAndSort";
	public const string NtfsIndex = "NtfsIndex";
	public const string FileOperations = "FileOperations";
	public const string Terminal = "Terminal";
	public const string KeyboardShortcuts = "KeyboardShortcuts";
	public const string LoggingAndDiagnostics = "LoggingAndDiagnostics";
	public const string Plugins = "Plugins";
	public const string ThemeAndFont = "ThemeAndFont";
	public const string UiSpacing = "UiSpacing";
	public const string ColorFilters = "ColorFilters";
	public const string IconRules = "IconRules";
	public const string CustomHideRules = "CustomHideRules";
	public const string PathAliases = "PathAliases";
	public const string About = "About";
}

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
			string suffix = model.IncludeSubfolders && !model.Pattern.Contains('*') ? "  [含子文件夹]" : string.Empty;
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

internal sealed record SettingsDialogResult(
	AppTheme Theme,
	int ListFontSize,
	bool ShowHiddenItems,
	bool ShowProtectedSystemFiles,
	bool ConfirmDragDrop,
	TerminalKind DefaultTerminal,
	FileSizeUnitMode SizeUnitMode = FileSizeUnitMode.KbCeiling,
	FileSizeUnitMode StatusBarSizeUnitMode = FileSizeUnitMode.Dynamic,
	SizeGraphicStyle SizeGraphicStyle = SizeGraphicStyle.MagnitudeBlocks,
	bool ShowFolderFileCount = true,
	bool CacheFolderSizes = true,
	bool AutoCalculateFolderSizes = false,
	bool EnableColorFilters = true,
	bool ApplyColorFilterToFileList = true,
	bool ApplyColorFilterToFolderTree = true,
	IReadOnlyList<ColorFilterRuleModel>? ColorFilterRules = null,
	bool ShowTreeActivePathLine = true,
	string TreeActivePathLineColorHex = "",
	bool EnableNtfsMftIndex = false,
	bool AutoLaunchNtfsIndexerOnStartup = true,
	bool KeepNtfsIndexerResident = true,
	string LastCategoryKey = SettingsCategoryKeys.ColorFilters,
	bool EnableFolderViewRules = true,
	DefaultFolderViewModel? DefaultDirectoryView = null,
	DefaultFolderViewModel? DefaultThisPcView = null,
	IReadOnlyList<FolderViewRuleModel>? FolderViewRules = null,
	IReadOnlyList<ThumbnailSizePresetModel>? ThumbnailSizePresets = null,
	ThumbnailStretchMode ThumbnailStretchMode = ThumbnailStretchMode.UniformToFill,
	bool EnableThumbnailDiskCache = true,
	bool CacheThumbnailsLocalDisk = true,
	bool CacheThumbnailsRemovableAndNetwork = true,
	bool CacheThumbnailsSearchResults = true,
	string CustomThumbnailCacheDirectory = "",
	bool PreGenerateAllThumbnailsInFolder = true,
	bool ShowThumbnailDimensionBadge = true,
	bool ShowThumbnailTypeIconOverlay = false,
	WaterfallOrientation WaterfallOrientation = WaterfallOrientation.Horizontal,
	WaterfallLabelMode WaterfallLabelMode = WaterfallLabelMode.HoverOverlay,
	int WaterfallBaseSize = WaterfallViewLimits.DefaultBaseSize,
	WaterfallMediaPlaybackMode WaterfallGifPlaybackMode = WaterfallMediaPlaybackMode.AutoPlayVisible,
	WaterfallMediaPlaybackMode WaterfallVideoPlaybackMode = WaterfallMediaPlaybackMode.Hover,
	UiSpacingSettingsModel? UiSpacing = null,
	bool ShowQuickAccessInTree = true,
	bool ShowRecycleBinInTree = true,
	IReadOnlyList<SystemTreeEntryConfigModel>? ThisPcSystemFolders = null,
	PreviewPaneDockPosition PreviewPaneDockPosition = PreviewPaneDockPosition.Right,
	NonGitDockBehavior NonGitDockBehavior = NonGitDockBehavior.AutoHideAndRestore,
	bool EnablePluginSystem = true,
	IReadOnlyDictionary<string, ShortcutBindingModel>? CustomShortcuts = null,
	bool RememberFolderSelection = true,
	AppLogVerbosity LogVerbosity = AppLogVerbosity.Debug,
	AppLogCategory EnabledLogCategories = AppLogCategory.All,
	int LogRetentionDays = 30,
	int BinaryHexPreviewBytes = FilePreviewService.DefaultBinaryHexPreviewBytes,
	bool RenameTabCyclesAdjacentItem = true,
	bool EnableStatusBarQuickActions = true,
	bool PreviewTextWordWrap = false,
	FileCompareMode CompareMode = FileCompareMode.BuiltIn,
	ExternalCompareToolPreset ExternalCompareToolPreset = ExternalCompareToolPreset.AutoDetect,
	string CustomExternalCompareToolPath = "",
	string CustomExternalCompareToolArgs = FileCompareService.DefaultCustomToolArgs,
	ColumnClickSortOrderMode ColumnClickSortOrder = ColumnClickSortOrderMode.SmartByColumn,
	DetailsGridLinesMode DetailsGridLines = DetailsGridLinesMode.Vertical,
	bool ShowAlternatingRowColors = true,
	bool IndependentTreePerTab = true,
	bool IncludeSystemShellNewItems = true,
	bool ShowTopmostButtonInTitleBar = true,
	bool ShowSidebarTree = true,
	TabStripButtonsPosition TabStripButtonsPosition = TabStripButtonsPosition.FixedRight,
	TabAnimationStyle TabAnimationStyle = TabAnimationStyle.SmoothSlide,
	CommandBarPlacement CommandBarPlacement = CommandBarPlacement.FullWidth,
	StatusBarSpanMode StatusBarSpanMode = StatusBarSpanMode.FullWidth,
	bool EnableCustomHideRules = false,
	IReadOnlyList<CustomHideRuleModel>? CustomHideRules = null,
	bool AutoSyncTreeOnNavigation = true,
	bool OpenFoldersInNewTabFromSearchTab = true,
	FileIconStyleMode IconStyleMode = FileIconStyleMode.SystemNative,
	bool EnableCustomIconRules = false,
	IReadOnlyList<CustomIconRuleModel>? CustomIconRules = null,
	bool ShowTreeRecentLocations = true,
	TreeRecentIndicatorStyle TreeRecentIndicatorStyle = TreeRecentIndicatorStyle.EdgeDots,
	string TreeRecentIndicatorColorHex = "#C084FC",
	int RecentVisitedLocationsMaxCount = RecentVisitedLocationsService.DefaultMaxCount,
	IReadOnlyList<PathAliasModel>? PathAliases = null
);

internal sealed record SettingsDialogParameter(
	AppTheme Theme,
	int ListFontSize,
	bool ShowHiddenItems,
	bool ShowProtectedSystemFiles,
	bool ConfirmDragDrop,
	TerminalKind DefaultTerminal,
	FileSizeUnitMode SizeUnitMode = FileSizeUnitMode.KbCeiling,
	FileSizeUnitMode StatusBarSizeUnitMode = FileSizeUnitMode.Dynamic,
	SizeGraphicStyle SizeGraphicStyle = SizeGraphicStyle.MagnitudeBlocks,
	bool ShowFolderFileCount = true,
	bool CacheFolderSizes = true,
	bool AutoCalculateFolderSizes = false,
	bool EnableColorFilters = true,
	bool ApplyColorFilterToFileList = true,
	bool ApplyColorFilterToFolderTree = true,
	IReadOnlyList<ColorFilterRuleModel>? ColorFilterRules = null,
	bool ShowTreeActivePathLine = true,
	string TreeActivePathLineColorHex = "",
	bool EnableNtfsMftIndex = false,
	bool AutoLaunchNtfsIndexerOnStartup = true,
	bool KeepNtfsIndexerResident = true,
	string InitialCategoryKey = SettingsCategoryKeys.ColorFilters,
	Action<SettingsDialogResult>? ApplyCallback = null,
	bool EnableFolderViewRules = true,
	DefaultFolderViewModel? DefaultDirectoryView = null,
	DefaultFolderViewModel? DefaultThisPcView = null,
	IReadOnlyList<FolderViewRuleModel>? FolderViewRules = null,
	IReadOnlyList<ColumnStateSnapshot>? LiveWindowDirectoryColumns = null,
	IReadOnlyList<ThumbnailSizePresetModel>? ThumbnailSizePresets = null,
	ThumbnailStretchMode ThumbnailStretchMode = ThumbnailStretchMode.UniformToFill,
	bool EnableThumbnailDiskCache = true,
	bool CacheThumbnailsLocalDisk = true,
	bool CacheThumbnailsRemovableAndNetwork = true,
	bool CacheThumbnailsSearchResults = true,
	string CustomThumbnailCacheDirectory = "",
	bool PreGenerateAllThumbnailsInFolder = true,
	bool ShowThumbnailDimensionBadge = true,
	bool ShowThumbnailTypeIconOverlay = false,
	WaterfallOrientation WaterfallOrientation = WaterfallOrientation.Horizontal,
	WaterfallLabelMode WaterfallLabelMode = WaterfallLabelMode.HoverOverlay,
	int WaterfallBaseSize = WaterfallViewLimits.DefaultBaseSize,
	WaterfallMediaPlaybackMode WaterfallGifPlaybackMode = WaterfallMediaPlaybackMode.AutoPlayVisible,
	WaterfallMediaPlaybackMode WaterfallVideoPlaybackMode = WaterfallMediaPlaybackMode.Hover,
	UiSpacingSettingsModel? UiSpacing = null,
	bool ShowQuickAccessInTree = true,
	bool ShowRecycleBinInTree = true,
	IReadOnlyList<SystemTreeEntryConfigModel>? ThisPcSystemFolders = null,
	PreviewPaneDockPosition PreviewPaneDockPosition = PreviewPaneDockPosition.Right,
	NonGitDockBehavior NonGitDockBehavior = NonGitDockBehavior.AutoHideAndRestore,
	bool EnablePluginSystem = true,
	IReadOnlyDictionary<string, ShortcutBindingModel>? CustomShortcuts = null,
	bool RememberFolderSelection = true,
	AppLogVerbosity LogVerbosity = AppLogVerbosity.Debug,
	AppLogCategory EnabledLogCategories = AppLogCategory.All,
	int LogRetentionDays = 30,
	int BinaryHexPreviewBytes = FilePreviewService.DefaultBinaryHexPreviewBytes,
	bool RenameTabCyclesAdjacentItem = true,
	bool EnableStatusBarQuickActions = true,
	bool PreviewTextWordWrap = false,
	FileCompareMode CompareMode = FileCompareMode.BuiltIn,
	ExternalCompareToolPreset ExternalCompareToolPreset = ExternalCompareToolPreset.AutoDetect,
	string CustomExternalCompareToolPath = "",
	string CustomExternalCompareToolArgs = FileCompareService.DefaultCustomToolArgs,
	ColumnClickSortOrderMode ColumnClickSortOrder = ColumnClickSortOrderMode.SmartByColumn,
	DetailsGridLinesMode DetailsGridLines = DetailsGridLinesMode.Vertical,
	bool ShowAlternatingRowColors = true,
	bool IndependentTreePerTab = true,
	bool IncludeSystemShellNewItems = true,
	bool ShowTopmostButtonInTitleBar = true,
	bool ShowSidebarTree = true,
	TabStripButtonsPosition TabStripButtonsPosition = TabStripButtonsPosition.FixedRight,
	TabAnimationStyle TabAnimationStyle = TabAnimationStyle.SmoothSlide,
	CommandBarPlacement CommandBarPlacement = CommandBarPlacement.FullWidth,
	StatusBarSpanMode StatusBarSpanMode = StatusBarSpanMode.FullWidth,
	bool EnableCustomHideRules = false,
	IReadOnlyList<CustomHideRuleModel>? CustomHideRules = null,
	bool AutoSyncTreeOnNavigation = true,
	bool OpenFoldersInNewTabFromSearchTab = true,
	FileIconStyleMode IconStyleMode = FileIconStyleMode.SystemNative,
	bool EnableCustomIconRules = false,
	IReadOnlyList<CustomIconRuleModel>? CustomIconRules = null,
	bool ShowTreeRecentLocations = true,
	TreeRecentIndicatorStyle TreeRecentIndicatorStyle = TreeRecentIndicatorStyle.EdgeDots,
	string TreeRecentIndicatorColorHex = "#C084FC",
	int RecentVisitedLocationsMaxCount = RecentVisitedLocationsService.DefaultMaxCount,
	IReadOnlyList<PathAliasModel>? PathAliases = null
) {
	public SettingsDialogResult? Result { get; set; }
}

internal sealed class SettingsDialogViewModel : DialogViewModel<SettingsDialogParameter> {
	private static readonly IReadOnlyList<SettingChoiceItem<AppTheme>> BuiltInThemeOptions = [
		new SettingChoiceItem<AppTheme>(AppTheme.Dark, "深色主题"),
		new SettingChoiceItem<AppTheme>(AppTheme.Light, "浅色主题"),
		new SettingChoiceItem<AppTheme>(AppTheme.System, "跟随 Windows 系统"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<FileIconStyleMode>> BuiltInIconStyleModeOptions = [
		new SettingChoiceItem<FileIconStyleMode>(FileIconStyleMode.SystemNative, "系统原生优先（默认）"),
		new SettingChoiceItem<FileIconStyleMode>(FileIconStyleMode.Hybrid, "智能混合"),
		new SettingChoiceItem<FileIconStyleMode>(FileIconStyleMode.MinimalVector, "RW 极简线性"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<TreeRecentIndicatorStyle>> BuiltInTreeRecentIndicatorStyleOptions = [
		new SettingChoiceItem<TreeRecentIndicatorStyle>(TreeRecentIndicatorStyle.EdgeDots, "左侧热度圆点"),
		new SettingChoiceItem<TreeRecentIndicatorStyle>(TreeRecentIndicatorStyle.DotsWithLeaderLine, "经典圆点引线"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<int>> BuiltInRecentVisitedMaxCountOptions = [
		new SettingChoiceItem<int>(10, "10 条"),
		new SettingChoiceItem<int>(20, "20 条"),
		new SettingChoiceItem<int>(30, "30 条"),
		new SettingChoiceItem<int>(50, "50 条"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<int>> BuiltInFontSizeOptions = [
		new SettingChoiceItem<int>(12, "12 px 紧凑"),
		new SettingChoiceItem<int>(14, "14 px 标准"),
		new SettingChoiceItem<int>(16, "16 px 舒适"),
		new SettingChoiceItem<int>(18, "18 px"),
		new SettingChoiceItem<int>(20, "20 px"),
		new SettingChoiceItem<int>(24, "24 px"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<AppLogVerbosity>> BuiltInLogVerbosityOptions = [
		new SettingChoiceItem<AppLogVerbosity>(AppLogVerbosity.Off, "关闭日志"),
		new SettingChoiceItem<AppLogVerbosity>(AppLogVerbosity.WarnAndError, "仅警告与错误"),
		new SettingChoiceItem<AppLogVerbosity>(AppLogVerbosity.Info, "标准信息"),
		new SettingChoiceItem<AppLogVerbosity>(AppLogVerbosity.Debug, "详细调试"),
		new SettingChoiceItem<AppLogVerbosity>(AppLogVerbosity.Trace, "全量追踪"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<int>> BuiltInLogRetentionOptions = [
		new SettingChoiceItem<int>(7, "7 天"),
		new SettingChoiceItem<int>(14, "14 天"),
		new SettingChoiceItem<int>(30, "30 天"),
		new SettingChoiceItem<int>(90, "90 天"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<TerminalKind>> BuiltInTerminalOptions = [
		new SettingChoiceItem<TerminalKind>(TerminalKind.WindowsTerminal, "Windows Terminal"),
		new SettingChoiceItem<TerminalKind>(TerminalKind.PowerShell, "Windows PowerShell"),
		new SettingChoiceItem<TerminalKind>(TerminalKind.CommandPrompt, "命令提示符"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<PreviewPaneDockPosition>> BuiltInPreviewPaneDockOptions = [
		new SettingChoiceItem<PreviewPaneDockPosition>(PreviewPaneDockPosition.Right, "停靠在右侧"),
		new SettingChoiceItem<PreviewPaneDockPosition>(PreviewPaneDockPosition.Bottom, "停靠在底部"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<NonGitDockBehavior>> BuiltInNonGitDockBehaviorOptions = [
		new SettingChoiceItem<NonGitDockBehavior>(NonGitDockBehavior.AutoHideAndRestore, "自动隐藏"),
		new SettingChoiceItem<NonGitDockBehavior>(NonGitDockBehavior.AlwaysShowWithInit, "常驻并提供初始化入口"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<FileCompareMode>> BuiltInCompareModeOptions = [
		new SettingChoiceItem<FileCompareMode>(FileCompareMode.BuiltIn, "内置对比窗口"),
		new SettingChoiceItem<FileCompareMode>(FileCompareMode.ExternalTool, "外部对比工具"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<ColumnClickSortOrderMode>> BuiltInColumnClickSortOrderOptions = [
		new SettingChoiceItem<ColumnClickSortOrderMode>(ColumnClickSortOrderMode.SmartByColumn, "按列智能决定"),
		new SettingChoiceItem<ColumnClickSortOrderMode>(ColumnClickSortOrderMode.DescendingFirst, "全部列先降序"),
		new SettingChoiceItem<ColumnClickSortOrderMode>(ColumnClickSortOrderMode.AscendingFirst, "全部列先升序"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<DetailsGridLinesMode>> BuiltInDetailsGridLinesOptions = [
		new SettingChoiceItem<DetailsGridLinesMode>(DetailsGridLinesMode.None, "无网格线"),
		new SettingChoiceItem<DetailsGridLinesMode>(DetailsGridLinesMode.Vertical, "仅纵向列线"),
		new SettingChoiceItem<DetailsGridLinesMode>(DetailsGridLinesMode.Horizontal, "仅横向行线"),
		new SettingChoiceItem<DetailsGridLinesMode>(DetailsGridLinesMode.Both, "纵横完整网格线"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<ExternalCompareToolPreset>> BuiltInExternalCompareToolOptions = [
		new SettingChoiceItem<ExternalCompareToolPreset>(ExternalCompareToolPreset.AutoDetect, "自动探测"),
		new SettingChoiceItem<ExternalCompareToolPreset>(ExternalCompareToolPreset.VsCode, "Visual Studio Code"),
		new SettingChoiceItem<ExternalCompareToolPreset>(ExternalCompareToolPreset.WinMerge, "WinMerge"),
		new SettingChoiceItem<ExternalCompareToolPreset>(ExternalCompareToolPreset.BeyondCompare, "Beyond Compare"),
		new SettingChoiceItem<ExternalCompareToolPreset>(ExternalCompareToolPreset.Custom, "自定义程序..."),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<FileSizeUnitMode>> BuiltInSizeUnitOptions = [
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.KbCeiling, "KB 向上取整"),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.Dynamic, "动态自适应"),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.DynamicRounded, "动态取整"),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.BytesFormatted, "字节"),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.RawBytes, "原始字节数"),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.FixedKb, "固定单位：KB"),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.FixedMb, "固定单位：MB"),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.FixedGb, "固定单位：GB"),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.FixedTb, "固定单位：TB"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<SizeGraphicStyle>> BuiltInSizeGraphicOptions = [
		new SettingChoiceItem<SizeGraphicStyle>(SizeGraphicStyle.MagnitudeBlocks, "数量级小方块"),
		new SettingChoiceItem<SizeGraphicStyle>(SizeGraphicStyle.RelativeBar, "当前目录占比条"),
		new SettingChoiceItem<SizeGraphicStyle>(SizeGraphicStyle.None, "无图形"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<ThumbnailStretchMode>> BuiltInThumbnailStretchOptions = [
		new SettingChoiceItem<ThumbnailStretchMode>(ThumbnailStretchMode.UniformToFill, "等比裁剪铺满"),
		new SettingChoiceItem<ThumbnailStretchMode>(ThumbnailStretchMode.Uniform, "等比完整适应"),
		new SettingChoiceItem<ThumbnailStretchMode>(ThumbnailStretchMode.Fill, "非等比拉伸铺满"),
		new SettingChoiceItem<ThumbnailStretchMode>(ThumbnailStretchMode.ScaleDown, "仅缩小不放大"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<WaterfallOrientation>> BuiltInWaterfallOrientationOptions = [
		new SettingChoiceItem<WaterfallOrientation>(WaterfallOrientation.Horizontal, "横向等高齐边"),
		new SettingChoiceItem<WaterfallOrientation>(WaterfallOrientation.Vertical, "纵向等宽错落"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<WaterfallLabelMode>> BuiltInWaterfallLabelModeOptions = [
		new SettingChoiceItem<WaterfallLabelMode>(WaterfallLabelMode.HoverOverlay, "纯图悬浮名"),
		new SettingChoiceItem<WaterfallLabelMode>(WaterfallLabelMode.AlwaysBottom, "底部常驻单行名"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<int>> BuiltInWaterfallBaseSizeOptions = [
		new SettingChoiceItem<int>(120, "120 px 极紧凑"),
		new SettingChoiceItem<int>(160, "160 px 紧凑"),
		new SettingChoiceItem<int>(200, "200 px 标准"),
		new SettingChoiceItem<int>(260, "260 px 舒适"),
		new SettingChoiceItem<int>(320, "320 px 宽大"),
		new SettingChoiceItem<int>(380, "380 px 特大"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<WaterfallMediaPlaybackMode>> BuiltInWaterfallPlaybackModeOptions = [
		new SettingChoiceItem<WaterfallMediaPlaybackMode>(WaterfallMediaPlaybackMode.AutoPlayVisible, "视口内自动播放"),
		new SettingChoiceItem<WaterfallMediaPlaybackMode>(WaterfallMediaPlaybackMode.Hover, "鼠标悬停时播放"),
		new SettingChoiceItem<WaterfallMediaPlaybackMode>(WaterfallMediaPlaybackMode.Off, "关闭"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<SearchTargetKind>> BuiltInHideTargetKindOptions = [
		new SettingChoiceItem<SearchTargetKind>(SearchTargetKind.All, "全部"),
		new SettingChoiceItem<SearchTargetKind>(SearchTargetKind.FilesOnly, "仅文件"),
		new SettingChoiceItem<SearchTargetKind>(SearchTargetKind.DirectoriesOnly, "仅文件夹"),
	];

	private readonly UiSpacingSettingsModel editingUiSpacing = UiSpacingSettingsModel.CreateForPreset(UiDensityPreset.Compact);
	private readonly List<SpacingNumberFieldViewModel> allSpacingFields = [];

	private readonly List<ShortcutEntryViewModel> allShortcutEntries = [];
	private ShortcutEntryViewModel? recordingShortcutEntry;
	private ShortcutSlot recordingShortcutSlot;

	public ObservableCollection<ShortcutGroupViewModel> ShortcutGroups { get; } = [];

	public string ShortcutSearchText {
		get => GetProperty(() => ShortcutSearchText) ?? string.Empty;
		set {
			if (SetProperty(() => ShortcutSearchText, value)) {
				RaisePropertyChanged(nameof(ShortcutSearchPlaceholderVisibility));
				RebuildVisibleShortcutGroups();
			}
		}
	}

	public Visibility ShortcutSearchPlaceholderVisibility =>
		string.IsNullOrEmpty(ShortcutSearchText) ? Visibility.Visible : Visibility.Collapsed;

	public ShortcutFilterMode SelectedShortcutFilterMode {
		get => GetProperty(() => SelectedShortcutFilterMode);
		set {
			if (SetProperty(() => SelectedShortcutFilterMode, value)) {
				RaisePropertyChanged(nameof(IsShortcutFilterAll));
				RaisePropertyChanged(nameof(IsShortcutFilterModified));
				RaisePropertyChanged(nameof(IsShortcutFilterConflicts));
				RaisePropertyChanged(nameof(IsShortcutFilterUnbound));
				RebuildVisibleShortcutGroups();
			}
		}
	}

	public bool IsShortcutFilterAll => SelectedShortcutFilterMode == ShortcutFilterMode.All;
	public bool IsShortcutFilterModified => SelectedShortcutFilterMode == ShortcutFilterMode.Modified;
	public bool IsShortcutFilterConflicts => SelectedShortcutFilterMode == ShortcutFilterMode.Conflicts;
	public bool IsShortcutFilterUnbound => SelectedShortcutFilterMode == ShortcutFilterMode.Unbound;

	public string ShortcutValidationMessage {
		get => GetProperty(() => ShortcutValidationMessage) ?? string.Empty;
		private set {
			if (SetProperty(() => ShortcutValidationMessage, value)) {
				RaisePropertyChanged(nameof(ShortcutValidationVisibility));
			}
		}
	}

	public Visibility ShortcutValidationVisibility =>
		string.IsNullOrEmpty(ShortcutValidationMessage) ? Visibility.Collapsed : Visibility.Visible;

	public bool IsRecordingShortcut => recordingShortcutEntry is not null;

	public int ShortcutConflictCount {
		get => GetProperty(() => ShortcutConflictCount);
		private set {
			if (SetProperty(() => ShortcutConflictCount, value)) {
				RaisePropertyChanged(nameof(ShortcutConflictBadgeVisibility));
			}
		}
	}

	public Visibility ShortcutConflictBadgeVisibility =>
		ShortcutConflictCount > 0 ? Visibility.Visible : Visibility.Collapsed;

	public int ModifiedShortcutCount {
		get => GetProperty(() => ModifiedShortcutCount);
		private set => SetProperty(() => ModifiedShortcutCount, value);
	}

	public string ShortcutSummaryStatusText {
		get => GetProperty(() => ShortcutSummaryStatusText) ?? string.Empty;
		private set => SetProperty(() => ShortcutSummaryStatusText, value);
	}

	public IDelegateCommand SetShortcutFilterAllCommand => field ??= new DelegateCommand(() => SelectedShortcutFilterMode = ShortcutFilterMode.All);
	public IDelegateCommand SetShortcutFilterModifiedCommand => field ??= new DelegateCommand(() => SelectedShortcutFilterMode = ShortcutFilterMode.Modified);
	public IDelegateCommand SetShortcutFilterConflictsCommand => field ??= new DelegateCommand(() => SelectedShortcutFilterMode = ShortcutFilterMode.Conflicts);
	public IDelegateCommand SetShortcutFilterUnboundCommand => field ??= new DelegateCommand(() => SelectedShortcutFilterMode = ShortcutFilterMode.Unbound);
	public IDelegateCommand ClearShortcutSearchCommand => field ??= new DelegateCommand(() => ShortcutSearchText = string.Empty);
	public IDelegateCommand ResetAllShortcutsCommand => field ??= new DelegateCommand(() => {
		if (ModifiedShortcutCount > 0
			&& !ConfirmHighCostActionIfInteractive($"确定要将已自定义的 {ModifiedShortcutCount} 项快捷键全部恢复为默认键位吗？")) {
			return;
		}
		ResetAllShortcutsToDefault();
	});

	private void InitializeShortcutEntries(IReadOnlyDictionary<string, ShortcutBindingModel>? overrides) {
		CancelActiveShortcutRecording();
		allShortcutEntries.Clear();
		Dictionary<string, ShortcutBindingModel> merged = KeyboardShortcutService.BuildMergedBindings(overrides);
		foreach (ShortcutActionDefinition def in KeyboardShortcutService.AllDefinitions) {
			ShortcutBindingModel initial = merged.TryGetValue(def.Id, out ShortcutBindingModel? b) ? b : new ShortcutBindingModel();
			allShortcutEntries.Add(new ShortcutEntryViewModel(this, def, initial));
		}
		RecomputeShortcutConflictsAndStats();
		RebuildVisibleShortcutGroups();
	}

	public void ToggleRecordSlot(ShortcutEntryViewModel entry, ShortcutSlot slot) {
		if (ReferenceEquals(recordingShortcutEntry, entry) && recordingShortcutSlot == slot) {
			CancelActiveShortcutRecording();
			return;
		}
		CancelActiveShortcutRecording();
		recordingShortcutEntry = entry;
		recordingShortcutSlot = slot;
		ShortcutValidationMessage = string.Empty;
		if (slot == ShortcutSlot.Primary) {
			entry.IsRecordingPrimary = true;
		} else {
			entry.IsRecordingSecondary = true;
		}
		RaisePropertyChanged(nameof(IsRecordingShortcut));
	}

	public void CancelActiveShortcutRecording() {
		if (recordingShortcutEntry is not null) {
			recordingShortcutEntry.IsRecordingPrimary = false;
			recordingShortcutEntry.IsRecordingSecondary = false;
			recordingShortcutEntry = null;
			RaisePropertyChanged(nameof(IsRecordingShortcut));
		}
		ShortcutValidationMessage = string.Empty;
	}

	public void SetShortcutValidationError(string message) => ShortcutValidationMessage = message;

	public void CommitRecordedShortcut(ShortcutChord chord) {
		ShortcutEntryViewModel? target = recordingShortcutEntry;
		if (target is null) {
			return;
		}
		string formatted = chord.ToDisplayString();
		if (recordingShortcutSlot == ShortcutSlot.Primary) {
			target.PrimaryKey = formatted;
		} else {
			target.SecondaryKey = formatted;
		}
		CancelActiveShortcutRecording();
		RecomputeShortcutConflictsAndStats();
		RebuildVisibleShortcutGroups();
	}

	public void ClearShortcutSlot(ShortcutEntryViewModel entry, ShortcutSlot slot) {
		CancelActiveShortcutRecording();
		if (slot == ShortcutSlot.Primary) {
			entry.PrimaryKey = string.Empty;
		} else {
			entry.SecondaryKey = string.Empty;
		}
		RecomputeShortcutConflictsAndStats();
		RebuildVisibleShortcutGroups();
	}

	public void ResetShortcutToDefault(ShortcutEntryViewModel entry) {
		CancelActiveShortcutRecording();
		entry.PrimaryKey = entry.DefaultPrimary;
		entry.SecondaryKey = entry.DefaultSecondary;
		RecomputeShortcutConflictsAndStats();
		RebuildVisibleShortcutGroups();
	}

	public void ResetAllShortcutsToDefault() {
		CancelActiveShortcutRecording();
		foreach (ShortcutEntryViewModel entry in allShortcutEntries) {
			entry.PrimaryKey = entry.DefaultPrimary;
			entry.SecondaryKey = entry.DefaultSecondary;
		}
		RecomputeShortcutConflictsAndStats();
		RebuildVisibleShortcutGroups();
	}

	public void CopyModifiedShortcutsToClipboard() {
		System.Text.StringBuilder sb = new();
		foreach (ShortcutEntryViewModel entry in allShortcutEntries) {
			if (!entry.IsModified) {
				continue;
			}
			string p = string.IsNullOrEmpty(entry.PrimaryKey) ? "—" : entry.PrimaryKey;
			string s = string.IsNullOrEmpty(entry.SecondaryKey) ? "—" : entry.SecondaryKey;
			_ = sb.AppendLine($"{entry.Category} / {entry.Title}: {p} | {s}");
		}
		if (sb.Length > 0) {
			try {
				Clipboard.SetText(sb.ToString());
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
	}

	public void ResolveConflictsForEntry(ShortcutEntryViewModel winner) {
		CancelActiveShortcutRecording();
		string winP = winner.PrimaryKey;
		string winS = winner.SecondaryKey;

		foreach (ShortcutEntryViewModel other in allShortcutEntries) {
			if (ReferenceEquals(other, winner)) {
				continue;
			}
			if (!string.IsNullOrEmpty(winP)) {
				if (string.Equals(other.PrimaryKey, winP, StringComparison.OrdinalIgnoreCase)) {
					other.PrimaryKey = string.Empty;
				}
				if (string.Equals(other.SecondaryKey, winP, StringComparison.OrdinalIgnoreCase)) {
					other.SecondaryKey = string.Empty;
				}
			}
			if (!string.IsNullOrEmpty(winS)) {
				if (string.Equals(other.PrimaryKey, winS, StringComparison.OrdinalIgnoreCase)) {
					other.PrimaryKey = string.Empty;
				}
				if (string.Equals(other.SecondaryKey, winS, StringComparison.OrdinalIgnoreCase)) {
					other.SecondaryKey = string.Empty;
				}
			}
		}

		RecomputeShortcutConflictsAndStats();
		RebuildVisibleShortcutGroups();
	}

	private Dictionary<string, ShortcutBindingModel> CollectEffectiveShortcuts() {
		Dictionary<string, ShortcutBindingModel> map = new(allShortcutEntries.Count, StringComparer.Ordinal);
		foreach (ShortcutEntryViewModel item in allShortcutEntries) {
			map[item.ActionId] = item.ToBindingModel();
		}
		return map;
	}

	private void RecomputeShortcutConflictsAndStats() {
		Dictionary<string, ShortcutBindingModel> effective = CollectEffectiveShortcuts();
		Dictionary<string, ShortcutConflictInfo> conflicts = KeyboardShortcutService.FindConflicts(effective);

		int conflictActions = 0;
		int modifiedActions = 0;
		int unboundActions = 0;

		foreach (ShortcutEntryViewModel item in allShortcutEntries) {
			if (item.IsModified) {
				modifiedActions++;
			}
			if (item.IsUnbound) {
				unboundActions++;
			}

			bool pConflict = !string.IsNullOrEmpty(item.PrimaryKey) && conflicts.ContainsKey(item.PrimaryKey);
			bool sConflict = !string.IsNullOrEmpty(item.SecondaryKey) && conflicts.ContainsKey(item.SecondaryKey);
			item.HasPrimaryConflict = pConflict;
			item.HasSecondaryConflict = sConflict;
			item.HasConflict = pConflict || sConflict;

			if (item.HasConflict) {
				conflictActions++;
				List<string> peerLabels = [];
				if (pConflict && conflicts.TryGetValue(item.PrimaryKey, out ShortcutConflictInfo? infoP)) {
					AppendPeerTitles(peerLabels, infoP, item.ActionId, item.PrimaryKey);
				}
				if (sConflict
					&& !string.Equals(item.SecondaryKey, item.PrimaryKey, StringComparison.OrdinalIgnoreCase)
					&& conflicts.TryGetValue(item.SecondaryKey, out ShortcutConflictInfo? infoS)) {
					AppendPeerTitles(peerLabels, infoS, item.ActionId, item.SecondaryKey);
				}
				item.ConflictMessage = peerLabels.Count > 0
					? "冲突：" + string.Join("；", peerLabels)
					: "存在键位冲突";
			} else {
				item.ConflictMessage = string.Empty;
			}
		}

		ModifiedShortcutCount = modifiedActions;
		ShortcutConflictCount = conflicts.Count;
		ShortcutSummaryStatusText = modifiedActions > 0
			? $"共 {allShortcutEntries.Count} 项，已修改 {modifiedActions}" + (conflictActions > 0 ? $"，冲突 {conflictActions}" : string.Empty)
			: $"共 {allShortcutEntries.Count} 项" + (conflictActions > 0 ? $"，冲突 {conflictActions}" : string.Empty);
	}

	private static void AppendPeerTitles(List<string> target, ShortcutConflictInfo info, string selfId, string chordText) {
		List<string> names = [];
		for (int i = 0; i < info.ConflictingActionIds.Count; i++) {
			if (!string.Equals(info.ConflictingActionIds[i], selfId, StringComparison.Ordinal)) {
				names.Add($"「{info.ConflictingActionTitles[i]}」");
			}
		}
		if (names.Count > 0) {
			target.Add($"{chordText} 与 {string.Join("、", names)}");
		}
	}

	private void RebuildVisibleShortcutGroups() {
		string query = ShortcutSearchText.Trim();
		ShortcutFilterMode mode = SelectedShortcutFilterMode;

		Dictionary<string, List<ShortcutEntryViewModel>> grouped = [];
		List<string> order = [];

		foreach (ShortcutEntryViewModel item in allShortcutEntries) {
			bool modeOk = mode switch {
				ShortcutFilterMode.Modified => item.IsModified,
				ShortcutFilterMode.Conflicts => item.HasConflict,
				ShortcutFilterMode.Unbound => item.IsUnbound,
				_ => true,
			};
			if (!modeOk || !item.MatchesSearch(query)) {
				continue;
			}
			if (!grouped.TryGetValue(item.Category, out List<ShortcutEntryViewModel>? list)) {
				list = [];
				grouped[item.Category] = list;
				order.Add(item.Category);
			}
			list.Add(item);
		}

		ShortcutGroups.Clear();
		foreach (string cat in order) {
			ShortcutGroups.Add(new ShortcutGroupViewModel(cat, grouped[cat]));
		}
	}

	private readonly List<(string GroupKey, string GroupTitle, IconNameEnum GroupIcon, SettingsNavNode Leaf)> allNavLeaves;
	private readonly HashSet<string> collapsedGroupKeys = new(StringComparer.Ordinal);
	private readonly DialogCommand applyDialogCommand;
	private readonly DialogCommand confirmDialogCommand;
	private readonly DialogCommand cancelDialogCommand;
	private Window? hostWindow;

	public IDialogServiceEx ColorPickerDialog => GetService<IDialogServiceEx>(nameof(ColorPickerDialog));

	public IDialogServiceEx ColorFilterRuleDialog => GetService<IDialogServiceEx>(nameof(ColorFilterRuleDialog));

	public IDialogServiceEx FolderViewRuleDialog => GetService<IDialogServiceEx>(nameof(FolderViewRuleDialog));

	public IDialogServiceEx IconPickerDialog => GetService<IDialogServiceEx>(nameof(IconPickerDialog));

	private bool ConfirmHighCostActionIfInteractive(string warningText) {
		if (hostWindow is null || !hostWindow.IsVisible) {
			return true;
		}
		IMessageBoxServiceEx? msgSvc = GetService<IMessageBoxServiceEx>();
		if (msgSvc is not null) {
			return msgSvc.ShowYesNoWarning(warningText);
		}
		return ThemedMessageBox.Show(
			hostWindow,
			warningText,
			AppConfig.AppDisplayName,
			MessageBoxButton.YesNo,
			MessageBoxImage.Warning,
			MessageBoxResult.No
		) == MessageBoxResult.Yes;
	}

	public override DialogWindowParameter DialogWindowParameter { get; } = new(
		WindowStartupLocation: WindowStartupLocation.CenterOwner,
		ResizeMode: ResizeMode.CanResize,
		SizeToContent: SizeToContent.Manual
	);

	public IReadOnlyList<SettingChoiceItem<AppTheme>> ThemeOptions => BuiltInThemeOptions;

	public IReadOnlyList<SettingChoiceItem<int>> FontSizeOptions => BuiltInFontSizeOptions;

	public IReadOnlyList<SettingChoiceItem<TerminalKind>> TerminalOptions => BuiltInTerminalOptions;

	public IReadOnlyList<SettingChoiceItem<PreviewPaneDockPosition>> PreviewPaneDockPositionChoices => BuiltInPreviewPaneDockOptions;

	public PreviewPaneDockPosition SelectedPreviewPaneDockPosition {
		get => GetProperty(() => SelectedPreviewPaneDockPosition);
		set => SetProperty(() => SelectedPreviewPaneDockPosition, value);
	}

	public IReadOnlyList<SettingChoiceItem<NonGitDockBehavior>> NonGitDockBehaviorChoices => BuiltInNonGitDockBehaviorOptions;

	public NonGitDockBehavior SelectedNonGitDockBehavior {
		get => GetProperty(() => SelectedNonGitDockBehavior);
		set => SetProperty(() => SelectedNonGitDockBehavior, value);
	}

	public string BinaryHexPreviewBytesText {
		get => GetProperty(() => BinaryHexPreviewBytesText) ?? FilePreviewService.DefaultBinaryHexPreviewBytes.ToString(CultureInfo.InvariantCulture);
		set {
			if (SetProperty(() => BinaryHexPreviewBytesText, value)) {
				RaisePropertyChanged(nameof(BinaryHexBytesValidationError));
				RaisePropertyChanged(nameof(BinaryHexBytesValidationVisibility));
			}
		}
	}

	public string BinaryHexBytesValidationError =>
		TryParseBinaryHexPreviewBytes(BinaryHexPreviewBytesText, out _)
			? string.Empty
			: $"请输入 {FilePreviewService.MinBinaryHexPreviewBytes} ~ {FilePreviewService.MaxBinaryHexPreviewStepBytes:N0} 的整数";

	public Visibility BinaryHexBytesValidationVisibility =>
		string.IsNullOrEmpty(BinaryHexBytesValidationError) ? Visibility.Collapsed : Visibility.Visible;

	private static bool TryParseBinaryHexPreviewBytes(string? text, out int parsedBytes) {
		parsedBytes = FilePreviewService.DefaultBinaryHexPreviewBytes;
		if (string.IsNullOrWhiteSpace(text)) {
			return false;
		}
		string cleaned = text.Trim().Replace(",", string.Empty, StringComparison.Ordinal).Replace("_", string.Empty, StringComparison.Ordinal);
		if (!int.TryParse(cleaned, NumberStyles.Integer, CultureInfo.InvariantCulture, out int candidate)) {
			return false;
		}
		if (candidate is < FilePreviewService.MinBinaryHexPreviewBytes or > FilePreviewService.MaxBinaryHexPreviewStepBytes) {
			return false;
		}
		parsedBytes = candidate;
		return true;
	}

	public IReadOnlyList<SettingChoiceItem<FileSizeUnitMode>> SizeUnitOptions => BuiltInSizeUnitOptions;

	public IReadOnlyList<SettingChoiceItem<SizeGraphicStyle>> SizeGraphicOptions => BuiltInSizeGraphicOptions;

	public ObservableCollection<SettingsNavNode> VisibleNavigationNodes { get; } = [];

	public ObservableCollection<ColorFilterRuleItemViewModel> ColorRules { get; } = [];

	public ObservableCollection<FolderViewRuleItemViewModel> FolderViewRules { get; } = [];

	public ObservableCollection<NtfsVolumeRowViewModel> NtfsVolumes { get; } = [];

	public ObservableCollection<SystemTreeEntryItemViewModel> SystemTreeEntries { get; } = [];

	public ObservableCollection<CustomHideRuleItemViewModel> CustomHideRules { get; } = [];

	public ObservableCollection<PathAliasItemViewModel> PathAliases { get; } = [];

	public ObservableCollection<CustomIconRuleItemViewModel> CustomIconRules { get; } = [];

	public IReadOnlyList<SettingChoiceItem<FileIconStyleMode>> IconStyleModeOptions => BuiltInIconStyleModeOptions;

	public FileIconStyleMode SelectedIconStyleMode {
		get => GetProperty(() => SelectedIconStyleMode);
		set => SetProperty(() => SelectedIconStyleMode, value);
	}

	public bool EnableCustomIconRules {
		get => GetProperty(() => EnableCustomIconRules);
		set => SetProperty(() => EnableCustomIconRules, value);
	}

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

	public IReadOnlyList<SettingChoiceItem<ThumbnailStretchMode>> ThumbnailStretchOptions => BuiltInThumbnailStretchOptions;

	public IReadOnlyList<SettingChoiceItem<WaterfallOrientation>> WaterfallOrientationOptions => BuiltInWaterfallOrientationOptions;

	public IReadOnlyList<SettingChoiceItem<WaterfallLabelMode>> WaterfallLabelModeOptions => BuiltInWaterfallLabelModeOptions;

	public IReadOnlyList<SettingChoiceItem<int>> WaterfallBaseSizeOptions {
		get {
			int cur = WaterfallViewLimits.ClampBaseSize(SelectedWaterfallBaseSize);
			for (int i = 0; i < BuiltInWaterfallBaseSizeOptions.Count; i++) {
				if (BuiltInWaterfallBaseSizeOptions[i].Value == cur) {
					return BuiltInWaterfallBaseSizeOptions;
				}
			}
			List<SettingChoiceItem<int>> list = [.. BuiltInWaterfallBaseSizeOptions, new SettingChoiceItem<int>(cur, $"自定义 {cur} px")];
			return list;
		}
	}

	public IReadOnlyList<SettingChoiceItem<WaterfallMediaPlaybackMode>> WaterfallPlaybackModeOptions => BuiltInWaterfallPlaybackModeOptions;

	public string SearchFilterText {
		get => GetProperty(() => SearchFilterText) ?? string.Empty;
		set {
			if (SetProperty(() => SearchFilterText, value)) {
				RaisePropertyChanged(nameof(SearchPlaceholderVisibility));
				RebuildVisibleNavigationTree(autoSelectFirstMatch: true);
			}
		}
	}

	public Visibility SearchPlaceholderVisibility =>
		string.IsNullOrEmpty(SearchFilterText) ? Visibility.Visible : Visibility.Collapsed;

	public string SelectedCategoryKey {
		get => GetProperty(() => SelectedCategoryKey) ?? SettingsCategoryKeys.ColorFilters;
		set {
			if (SetProperty(() => SelectedCategoryKey, value)) {
				EnsureCategoryGroupExpanded(value);
				SyncNavSelectionFlags();
				RaisePageVisibilityNotifications();
				if (value == SettingsCategoryKeys.LoggingAndDiagnostics) {
					RefreshLogPreviewAndStats();
				} else if (value == SettingsCategoryKeys.Plugins) {
					RefreshPluginsView();
				} else if (value == SettingsCategoryKeys.About) {
					RefreshAboutEnvironmentSnapshot();
				}
			}
		}
	}

	public Visibility PageTreeAndListVisibility => SelectedCategoryKey == SettingsCategoryKeys.TreeAndList ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageFolderViewsVisibility => SelectedCategoryKey == SettingsCategoryKeys.FolderViews ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageThumbnailsVisibility => SelectedCategoryKey == SettingsCategoryKeys.Thumbnails ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageSizeAndSortVisibility => SelectedCategoryKey == SettingsCategoryKeys.SizeAndSort ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageNtfsIndexVisibility => SelectedCategoryKey == SettingsCategoryKeys.NtfsIndex ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageFileOperationsVisibility => SelectedCategoryKey == SettingsCategoryKeys.FileOperations ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageTerminalVisibility => SelectedCategoryKey == SettingsCategoryKeys.Terminal ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageKeyboardShortcutsVisibility => SelectedCategoryKey == SettingsCategoryKeys.KeyboardShortcuts ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageLoggingVisibility => SelectedCategoryKey == SettingsCategoryKeys.LoggingAndDiagnostics ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageThemeAndFontVisibility => SelectedCategoryKey == SettingsCategoryKeys.ThemeAndFont ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageUiSpacingVisibility => SelectedCategoryKey == SettingsCategoryKeys.UiSpacing ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageColorFiltersVisibility => SelectedCategoryKey == SettingsCategoryKeys.ColorFilters ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageIconRulesVisibility => SelectedCategoryKey == SettingsCategoryKeys.IconRules ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageCustomHideRulesVisibility => SelectedCategoryKey == SettingsCategoryKeys.CustomHideRules ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PagePathAliasesVisibility => SelectedCategoryKey == SettingsCategoryKeys.PathAliases ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PagePluginsVisibility => SelectedCategoryKey == SettingsCategoryKeys.Plugins ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageAboutVisibility => SelectedCategoryKey == SettingsCategoryKeys.About ? Visibility.Visible : Visibility.Collapsed;

	// ==================== 插件扩展页面 ====================

	public ObservableCollection<PluginCardItemViewModel> DiscoveredPlugins { get; } = [];

	public ObservableCollection<SettingChoiceItem<string>> PluginThemeChoices { get; } = [];

	private bool enablePluginSystem;
	private bool isRefreshingPluginsView;
	private SettingChoiceItem<string>? selectedPluginThemeChoice;

	public bool EnablePluginSystem {
		get => enablePluginSystem;
		set {
			if (enablePluginSystem != value) {
				enablePluginSystem = value;
				RaisePropertyChanged(nameof(EnablePluginSystem));
				if (!isRefreshingPluginsView) {
					PluginManagerService.Instance.SetPluginSystemEnabled(value);
					RefreshPluginsView();
				}
			}
		}
	}

	public SettingChoiceItem<string>? SelectedPluginThemeChoice {
		get => selectedPluginThemeChoice;
		set {
			if (isRefreshingPluginsView || value is null) {
				return;
			}
			if (!Equals(selectedPluginThemeChoice, value)) {
				selectedPluginThemeChoice = value;
				RaisePropertyChanged(nameof(SelectedPluginThemeChoice));
				PluginManagerService.Instance.ApplySelectedPluginTheme(value.Value);
			}
		}
	}

	public Visibility SafeModeBannerVisibility =>
		PluginManagerService.Instance.IsSafeMode ? Visibility.Visible : Visibility.Collapsed;

	public Visibility EmptyPluginsVisibility =>
		DiscoveredPlugins.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

	public Visibility PluginsListVisibility =>
		DiscoveredPlugins.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

	public Visibility PluginThemeSelectorVisibility =>
		PluginThemeChoices.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

	public IDelegateCommand RefreshPluginsCommand => field ??= new DelegateCommand(() => {
		PluginManagerService.Instance.ReloadAllPlugins();
		RefreshPluginsView();
	});

	public IDelegateCommand OpenPluginsFolderCommand => field ??= new DelegateCommand(() => {
		try {
			string dir = FolderConfig.PluginsFolder;
			_ = Directory.CreateDirectory(dir);
			_ = ShellIntegrationService.Instance.RevealInSystemExplorer(dir, selectTarget: false);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	});

	public IDelegateCommand CreateSamplePluginCommand => field ??= new DelegateCommand(() => {
		try {
			_ = PluginManagerService.Instance.ScaffoldSamplePlugin();
			RefreshPluginsView();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	});

	public void RefreshPluginsView() {
		IReadOnlyList<PluginDescriptor> list = PluginManagerService.Instance.GetPlugins();
		DiscoveredPlugins.Clear();
		bool isSafeMode = PluginManagerService.Instance.IsSafeMode;
		foreach (PluginDescriptor d in list) {
			DiscoveredPlugins.Add(new PluginCardItemViewModel(
				d,
				isSafeMode,
				onToggleEnabled: (id, enabled) => {
					PluginManagerService.Instance.SetPluginEnabled(id, enabled);
					RefreshPluginsView();
				},
				onRetry: id => {
					PluginManagerService.Instance.RetryOrReloadPlugin(id);
					RefreshPluginsView();
				}
			));
		}

		string configuredTheme = AppSettingsService.Instance.Model.ActivePluginThemeId ?? string.Empty;
		isRefreshingPluginsView = true;
		try {
			PluginThemeChoices.Clear();
			SettingChoiceItem<string> defaultChoice = new(string.Empty, "默认内置色板");
			SettingChoiceItem<string> matchedChoice = defaultChoice;
			PluginThemeChoices.Add(defaultChoice);
			foreach (PluginThemeContribution theme in PluginManagerService.Instance.GetContributedThemes()) {
				SettingChoiceItem<string> item = new(theme.ThemeId, theme.DisplayName);
				PluginThemeChoices.Add(item);
				if (string.Equals(theme.ThemeId, configuredTheme, StringComparison.OrdinalIgnoreCase)) {
					matchedChoice = item;
				}
			}
			selectedPluginThemeChoice = matchedChoice;
			RaisePropertyChanged(nameof(SelectedPluginThemeChoice));
		} finally {
			isRefreshingPluginsView = false;
		}

		RaisePropertyChanged(nameof(SafeModeBannerVisibility));
		RaisePropertyChanged(nameof(EmptyPluginsVisibility));
		RaisePropertyChanged(nameof(PluginsListVisibility));
		RaisePropertyChanged(nameof(PluginThemeSelectorVisibility));
	}

	// ==================== 关于页面：版本、环境、路径与项目链接 ====================

	private DispatcherTimer? aboutCopyFeedbackTimer;

	public string AboutAppDisplayName => AppConfig.AppDisplayName;

	public string AboutInformationalVersion { get; } = ResolveInformationalVersionString();

	public string AboutFileVersion { get; } = ResolveAssemblyFileVersionString();

	public Visibility AboutDebugBadgeVisibility => AppConfig.IsRelease ? Visibility.Collapsed : Visibility.Visible;

	public string AboutBuildModeBadgeText => AppConfig.BuildMode.ToUpperInvariant();

	public string AboutAuthorAndLicenseText =>
		$"{AppConfig.CompanyDisplayName}  |  {AppConfig.LicenseName}  |  {AppConfig.Copyright}";

	public string AboutGitHubRepoUrl => AppConfig.GitHubRepoUrl;

	public string AboutWebsiteUrl => AppConfig.WebsiteUrl;

	public string AboutReleasesUrl => AppConfig.ReleasesUrl;

	public string AboutIssuesUrl => AppConfig.IssuesUrl;

	public string AboutDiscussionsUrl => AppConfig.DiscussionsUrl;

	public string CopyAboutSummaryButtonText {
		get => GetProperty(() => CopyAboutSummaryButtonText) ?? "复制环境信息";
		private set => SetProperty(() => CopyAboutSummaryButtonText, value);
	}

	public ObservableCollection<AboutEnvironmentItem> AboutEnvironmentItems { get; } = [];

	public ObservableCollection<AboutPathItemViewModel> AboutPathItems { get; } = [];

	public IDelegateCommand CopyAboutSummaryCommand => field ??= new DelegateCommand(CopyAboutSummaryToClipboard);

	public IDelegateCommand OpenGitHubRepoCommand => field ??= new DelegateCommand(() => OpenExternalLinkQuietly(AppConfig.GitHubRepoUrl));

	public IDelegateCommand OpenWebsiteCommand => field ??= new DelegateCommand(() => OpenExternalLinkQuietly(AppConfig.WebsiteUrl));

	public IDelegateCommand OpenReleasesCommand => field ??= new DelegateCommand(() => OpenExternalLinkQuietly(AppConfig.ReleasesUrl));

	public IDelegateCommand OpenIssuesCommand => field ??= new DelegateCommand(() => OpenExternalLinkQuietly(AppConfig.IssuesUrl));

	public IDelegateCommand OpenDiscussionsCommand => field ??= new DelegateCommand(() => OpenExternalLinkQuietly(AppConfig.DiscussionsUrl));

	private static string ResolveInformationalVersionString() {
		Assembly asm = typeof(SettingsDialogViewModel).Assembly;
		string? infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
		if (!string.IsNullOrWhiteSpace(infoVer)) {
			return infoVer.Trim();
		}
		string? fileVer = asm.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
		string fallbackVer = !string.IsNullOrWhiteSpace(fileVer)
			? fileVer.Trim()
			: (asm.GetName().Version?.ToString() ?? "0.0.3");
		return $"{fallbackVer}-{AppConfig.BuildMode}";
	}

	private static string ResolveAssemblyFileVersionString() {
		Assembly asm = typeof(SettingsDialogViewModel).Assembly;
		string? fileVer = asm.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
		if (!string.IsNullOrWhiteSpace(fileVer)) {
			return fileVer.Trim();
		}
		return asm.GetName().Version?.ToString() ?? "0.0.3.0";
	}

	private static string FormatWindowsOsSummary() {
		Version v = Environment.OSVersion.Version;
		if (OperatingSystem.IsWindows()) {
			string generation = v.Build >= 22000 ? "Windows 11" : "Windows 10";
			return $"{generation} (Build {v.Build})";
		}
		return RuntimeInformation.OSDescription.Trim();
	}

	private static bool IsCurrentProcessElevated() {
		try {
			if (OperatingSystem.IsWindows()) {
				using WindowsIdentity identity = WindowsIdentity.GetCurrent();
				WindowsPrincipal principal = new(identity);
				return principal.IsInRole(WindowsBuiltInRole.Administrator);
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		return false;
	}

	private int ResolveCurrentDpiPercent() {
		try {
			Visual? targetVisual = hostWindow ?? Application.Current?.MainWindow;
			if (targetVisual is not null) {
				DpiScale scale = VisualTreeHelper.GetDpi(targetVisual);
				if (scale.DpiScaleX > 0) {
					return (int)Math.Round(scale.DpiScaleX * 100.0);
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		return 100;
	}

	private static void OpenExternalLinkQuietly(string url) {
		if (string.IsNullOrWhiteSpace(url)) {
			return;
		}
		try {
			ProcessStartInfo psi = new() {
				FileName = url,
				UseShellExecute = true,
			};
			_ = Process.Start(psi);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	public void RefreshAboutEnvironmentSnapshot() {
		string themeText = SelectedTheme switch {
			AppTheme.Dark => "深色主题",
			AppTheme.Light => "浅色主题",
			_ => "跟随 Windows 系统",
		};
		string densityText = editingUiSpacing.Preset switch {
			UiDensityPreset.UltraCompact => "极简高密",
			UiDensityPreset.Standard => "标准舒适",
			UiDensityPreset.TouchSpacious => "触屏宽松",
			UiDensityPreset.Custom => "自定义间距",
			_ => "紧凑",
		};
		string ntfsState = IsNtfsDaemonConnected
			? (IsConnectedToNtfsWindowsService ? "NTFS Windows 服务已连接" : "NTFS 便携守护已连接")
			: (EnableNtfsMftIndex ? "NTFS MFT 已开启" : "NTFS MFT 未开启");
		string privilegeText = IsCurrentProcessElevated() ? "管理员权限" : "标准用户权限";
		int dpiPercent = ResolveCurrentDpiPercent();

		AboutEnvironmentItems.Clear();
		AboutEnvironmentItems.Add(new AboutEnvironmentItem("完整版本号", AboutInformationalVersion));
		AboutEnvironmentItems.Add(new AboutEnvironmentItem("程序集与构建", $"{AboutFileVersion} ({AppConfig.BuildMode})"));
		AboutEnvironmentItems.Add(new AboutEnvironmentItem(".NET 运行时", RuntimeInformation.FrameworkDescription.Trim()));
		AboutEnvironmentItems.Add(new AboutEnvironmentItem("架构平台", $"进程 {RuntimeInformation.ProcessArchitecture} / 系统 {RuntimeInformation.OSArchitecture}"));
		AboutEnvironmentItems.Add(new AboutEnvironmentItem("操作系统", FormatWindowsOsSummary()));
		AboutEnvironmentItems.Add(new AboutEnvironmentItem("权限与显示缩放", $"{privilegeText}，{dpiPercent}% DPI"));
		AboutEnvironmentItems.Add(new AboutEnvironmentItem("主题与界面密度", $"{themeText}，{SelectedFontSize} px，{densityText}"));
		AboutEnvironmentItems.Add(new AboutEnvironmentItem("索引与日志级别", $"{ntfsState}，日志 {SelectedLogVerbosity}"));

		string exePath = !string.IsNullOrWhiteSpace(Environment.ProcessPath)
			? Environment.ProcessPath
			: Path.Combine(FolderConfig.ExeFolder, "SimpleFileExplorer.exe");
		string thumbDir = !string.IsNullOrWhiteSpace(CustomThumbnailCacheDirectory)
			? CustomThumbnailCacheDirectory.Trim()
			: FolderConfig.DefaultThumbnailCacheFolder;

		if (AboutPathItems.Count == 6) {
			AboutPathItems[0].TargetPath = exePath;
			AboutPathItems[1].TargetPath = FolderConfig.AppSettingsFilePath;
			AboutPathItems[2].TargetPath = FolderConfig.DataFolder;
			AboutPathItems[3].TargetPath = FolderConfig.LoggingFolder;
			AboutPathItems[4].TargetPath = thumbDir;
			AboutPathItems[5].TargetPath = FolderConfig.TemplatesFolder;
		} else {
			AboutPathItems.Clear();
			AboutPathItems.Add(new AboutPathItemViewModel("主程序文件", exePath, isFileTarget: true));
			AboutPathItems.Add(new AboutPathItemViewModel("全局配置文件", FolderConfig.AppSettingsFilePath, isFileTarget: true));
			AboutPathItems.Add(new AboutPathItemViewModel("配置与会话目录", FolderConfig.DataFolder, isFileTarget: false));
			AboutPathItems.Add(new AboutPathItemViewModel("运行日志目录", FolderConfig.LoggingFolder, isFileTarget: false));
			AboutPathItems.Add(new AboutPathItemViewModel("缩略图缓存目录", thumbDir, isFileTarget: false));
			AboutPathItems.Add(new AboutPathItemViewModel("新建模板目录", FolderConfig.TemplatesFolder, isFileTarget: false));
		}
	}

	public string BuildAboutDiagnosticSummaryText() {
		RefreshAboutEnvironmentSnapshot();
		StringBuilder sb = new();
		_ = sb.AppendLine($"{AboutAppDisplayName} ({AboutInformationalVersion})");
		_ = sb.AppendLine($"Author: {AppConfig.CompanyDisplayName} | Repository: {AppConfig.GitHubRepoUrl}");
		_ = sb.AppendLine();
		_ = sb.AppendLine("[Environment]");
		foreach (AboutEnvironmentItem item in AboutEnvironmentItems) {
			_ = sb.AppendLine($"- {item.Label}: {item.Value}");
		}
		_ = sb.AppendLine();
		_ = sb.AppendLine("[Paths]");
		foreach (AboutPathItemViewModel pathItem in AboutPathItems) {
			_ = sb.AppendLine($"- {pathItem.Label}: {pathItem.TargetPath}");
		}
		return sb.ToString().TrimEnd();
	}

	private void CopyAboutSummaryToClipboard() {
		try {
			string payload = BuildAboutDiagnosticSummaryText();
			Clipboard.SetText(payload);
			CopyAboutSummaryButtonText = "已复制";
			aboutCopyFeedbackTimer?.Stop();
			aboutCopyFeedbackTimer = new DispatcherTimer {
				Interval = TimeSpan.FromMilliseconds(1400),
			};
			aboutCopyFeedbackTimer.Tick += (_, _) => {
				aboutCopyFeedbackTimer?.Stop();
				CopyAboutSummaryButtonText = "复制环境信息";
			};
			aboutCopyFeedbackTimer.Start();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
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

	public bool IndependentTreePerTab {
		get => GetProperty(() => IndependentTreePerTab);
		set => SetProperty(() => IndependentTreePerTab, value);
	}

	public bool AutoSyncTreeOnNavigation {
		get => GetProperty(() => AutoSyncTreeOnNavigation);
		set => SetProperty(() => AutoSyncTreeOnNavigation, value);
	}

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

	// ==================== 各页面绑定字段 ====================

	public AppTheme SelectedTheme {
		get => GetProperty(() => SelectedTheme);
		set => SetProperty(() => SelectedTheme, value);
	}

	public int SelectedFontSize {
		get => GetProperty(() => SelectedFontSize);
		set => SetProperty(() => SelectedFontSize, value);
	}

	public bool ShowHiddenItems {
		get => GetProperty(() => ShowHiddenItems);
		set => SetProperty(() => ShowHiddenItems, value);
	}

	public bool ShowProtectedSystemFiles {
		get => GetProperty(() => ShowProtectedSystemFiles);
		set => SetProperty(() => ShowProtectedSystemFiles, value);
	}

	public bool RememberFolderSelection {
		get => GetProperty(() => RememberFolderSelection);
		set => SetProperty(() => RememberFolderSelection, value);
	}

	public bool OpenFoldersInNewTabFromSearchTab {
		get => GetProperty(() => OpenFoldersInNewTabFromSearchTab);
		set => SetProperty(() => OpenFoldersInNewTabFromSearchTab, value);
	}

	public bool EnableStatusBarQuickActions {
		get => GetProperty(() => EnableStatusBarQuickActions);
		set => SetProperty(() => EnableStatusBarQuickActions, value);
	}

	public IReadOnlyList<SettingChoiceItem<DetailsGridLinesMode>> DetailsGridLinesChoices => BuiltInDetailsGridLinesOptions;

	public DetailsGridLinesMode SelectedDetailsGridLines {
		get => GetProperty(() => SelectedDetailsGridLines);
		set => SetProperty(() => SelectedDetailsGridLines, value);
	}

	public bool ShowAlternatingRowColors {
		get => GetProperty(() => ShowAlternatingRowColors);
		set => SetProperty(() => ShowAlternatingRowColors, value);
	}

	public bool PreviewTextWordWrap {
		get => GetProperty(() => PreviewTextWordWrap);
		set => SetProperty(() => PreviewTextWordWrap, value);
	}

	public int RememberedFolderSelectionCount {
		get => GetProperty(() => RememberedFolderSelectionCount);
		private set {
			if (SetProperty(() => RememberedFolderSelectionCount, value)) {
				RaisePropertyChanged(nameof(HasFolderSelectionMemoryEntries));
				RaisePropertyChanged(nameof(ClearFolderSelectionMemoryButtonText));
				ClearFolderSelectionMemoryCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public bool HasFolderSelectionMemoryEntries => RememberedFolderSelectionCount > 0;

	public string ClearFolderSelectionMemoryButtonText => RememberedFolderSelectionCount > 0
		? $"清空已记目录 ({RememberedFolderSelectionCount:N0})"
		: "清空已记目录";

	public IDelegateCommand ClearFolderSelectionMemoryCommand =>
		field ??= new DelegateCommand(ClearFolderSelectionMemory, () => HasFolderSelectionMemoryEntries);

	private void ClearFolderSelectionMemory() {
		int count = FolderSelectionMemoryService.Instance.RememberedFolderCount;
		if (count <= 0) {
			RememberedFolderSelectionCount = 0;
			return;
		}
		if (!ConfirmHighCostActionIfInteractive($"确定清空已记录的 {count:N0} 个目录选中位置吗？此操作不可撤销。")) {
			return;
		}
		FolderSelectionMemoryService.Instance.ClearAll();
		RememberedFolderSelectionCount = FolderSelectionMemoryService.Instance.RememberedFolderCount;
	}

	// ==================== 日志与诊断绑定属性及命令 ====================

	public IReadOnlyList<SettingChoiceItem<AppLogVerbosity>> LogVerbosityChoices => BuiltInLogVerbosityOptions;

	public IReadOnlyList<SettingChoiceItem<int>> LogRetentionChoices => BuiltInLogRetentionOptions;

	public ObservableCollection<LogCategoryToggleItemViewModel> LogCategoryItems { get; } = [
		new LogCategoryToggleItemViewModel(AppLogCategory.Lifecycle, "启动与会话"),
		new LogCategoryToggleItemViewModel(AppLogCategory.Navigation, "导航与选中记忆"),
		new LogCategoryToggleItemViewModel(AppLogCategory.FileSystem, "文件系统与监控"),
		new LogCategoryToggleItemViewModel(AppLogCategory.FileOps, "文件操作与句柄占用"),
		new LogCategoryToggleItemViewModel(AppLogCategory.Archive, "压缩包虚拟目录"),
		new LogCategoryToggleItemViewModel(AppLogCategory.Preview, "预览与缩略图缓存"),
		new LogCategoryToggleItemViewModel(AppLogCategory.NtfsAndMeta, "NTFS 索引与扩展列"),
		new LogCategoryToggleItemViewModel(AppLogCategory.UiAndInput, "界面规则与快捷键"),
	];

	public AppLogVerbosity SelectedLogVerbosity {
		get => GetProperty(() => SelectedLogVerbosity);
		set {
			if (SetProperty(() => SelectedLogVerbosity, value)) {
				RaisePropertyChanged(nameof(IsLogOutputEnabled));
			}
		}
	}

	public bool IsLogOutputEnabled => SelectedLogVerbosity != AppLogVerbosity.Off;

	public int SelectedLogRetentionDays {
		get => GetProperty(() => SelectedLogRetentionDays);
		set => SetProperty(() => SelectedLogRetentionDays, value);
	}

	public string LogDiskStatsText {
		get => GetProperty(() => LogDiskStatsText) ?? "0 个文件，0 KB";
		private set => SetProperty(() => LogDiskStatsText, value);
	}

	public bool HasAnyLogsToClear {
		get => GetProperty(() => HasAnyLogsToClear);
		private set {
			if (SetProperty(() => HasAnyLogsToClear, value)) {
				ClearAllLogsCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public bool HasRecentLogEntries {
		get => GetProperty(() => HasRecentLogEntries);
		private set {
			if (SetProperty(() => HasRecentLogEntries, value)) {
				CopyLogPreviewCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public string RecentLogHeaderText {
		get => GetProperty(() => RecentLogHeaderText) ?? "最近运行日志";
		private set => SetProperty(() => RecentLogHeaderText, value);
	}

	public string RecentLogPreviewText {
		get => GetProperty(() => RecentLogPreviewText) ?? string.Empty;
		private set => SetProperty(() => RecentLogPreviewText, value);
	}

	public string CopyLogButtonText {
		get => GetProperty(() => CopyLogButtonText) ?? "复制日志";
		private set => SetProperty(() => CopyLogButtonText, value);
	}

	public bool IsExportingDiagnostics {
		get => GetProperty(() => IsExportingDiagnostics);
		private set {
			if (SetProperty(() => IsExportingDiagnostics, value)) {
				RaisePropertyChanged(nameof(CanExportDiagnosticsZip));
				RaisePropertyChanged(nameof(ExportDiagnosticsButtonText));
				ExportDiagnosticsZipCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public bool CanExportDiagnosticsZip => !IsExportingDiagnostics;

	public string ExportDiagnosticsButtonText => IsExportingDiagnostics ? "正在打包..." : "导出诊断包";

	public IDelegateCommand SelectAllLogCategoriesCommand =>
		field ??= new DelegateCommand(() => ApplyLogCategoriesMask(AppLogCategory.All));

	public IDelegateCommand SelectCoreLogCategoriesCommand =>
		field ??= new DelegateCommand(() => ApplyLogCategoriesMask(AppLogCategory.CoreDefault));

	public IDelegateCommand RefreshLogPreviewCommand =>
		field ??= new DelegateCommand(RefreshLogPreviewAndStats);

	public IDelegateCommand CopyLogPreviewCommand =>
		field ??= new DelegateCommand(CopyRecentLogToClipboard, () => HasRecentLogEntries);

	public IDelegateCommand OpenLogDirectoryCommand =>
		field ??= new DelegateCommand(OpenLogDirectoryInExplorer);

	public IDelegateCommand OpenConfigDirectoryCommand =>
		field ??= new DelegateCommand(OpenConfigDirectoryInExplorer);

	public IDelegateCommand ExportDiagnosticsZipCommand =>
		field ??= new DelegateCommand(() => _ = ExportDiagnosticsZipAsync(), () => CanExportDiagnosticsZip);

	public IDelegateCommand ClearAllLogsCommand =>
		field ??= new DelegateCommand(ClearAllLogsInteractive, () => HasAnyLogsToClear);

	private void ApplyLogCategoriesMask(AppLogCategory mask) {
		foreach (LogCategoryToggleItemViewModel item in LogCategoryItems) {
			item.IsEnabled = (mask & item.Category) != 0;
		}
	}

	private AppLogCategory CollectSelectedLogCategoriesMask() {
		AppLogCategory mask = AppLogCategory.None;
		foreach (LogCategoryToggleItemViewModel item in LogCategoryItems) {
			if (item.IsEnabled) {
				mask |= item.Category;
			}
		}
		return mask;
	}

	private void RefreshLogPreviewAndStats() {
		_ = AppLogService.Instance.Flush(600);
		IReadOnlyList<AppLogEntry> recent = AppLogService.Instance.GetRecentEntriesSnapshot(AppLogService.RingBufferCapacity);
		HasRecentLogEntries = recent.Count > 0;
		RecentLogHeaderText = recent.Count > 0 ? $"最近运行日志 ({recent.Count} 条)" : "最近运行日志";
		RecentLogPreviewText = recent.Count > 0
			? AppLogService.Instance.FormatRecentEntriesText(AppLogService.RingBufferCapacity)
			: "暂无运行日志记录";
		CopyLogButtonText = "复制日志";

		AppLogDiskStats stats = AppLogService.Instance.QueryDiskStats();
		int totalFiles = stats.LogFileCount + stats.DebugDumpCount;
		LogDiskStatsText = totalFiles > 0
			? $"{stats.LogFileCount} 个日志，{stats.DebugDumpCount} 个异常快照，{FileFormatHelper.FormatSize(stats.TotalBytes)}"
			: "磁盘暂无日志文件";
		HasAnyLogsToClear = totalFiles > 0 || recent.Count > 0;
	}

	private void CopyRecentLogToClipboard() {
		string raw = AppLogService.Instance.FormatRecentEntriesText(AppLogService.RingBufferCapacity);
		if (string.IsNullOrEmpty(raw)) {
			return;
		}
		try {
			Clipboard.SetDataObject(raw, true);
			CopyLogButtonText = "已复制";
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private static void OpenLogDirectoryInExplorer() {
		try {
			string dir = FolderConfig.LoggingFolder;
			_ = Directory.CreateDirectory(dir);
			using Process? proc = Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") {
				UseShellExecute = true,
			});
		} catch (Exception ex) {
			AppLogger.Error(AppLogCategory.FileOps, "OpenLogDirectory", ex, "打开日志目录失败");
		}
	}

	private static void OpenConfigDirectoryInExplorer() {
		try {
			string dir = FolderConfig.LocalAppFolder;
			_ = Directory.CreateDirectory(dir);
			using Process? proc = Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") {
				UseShellExecute = true,
			});
		} catch (Exception ex) {
			AppLogger.Error(AppLogCategory.FileOps, "OpenConfigDirectory", ex, "打开配置目录失败");
		}
	}

	private async Task ExportDiagnosticsZipAsync() {
		if (IsExportingDiagnostics) {
			return;
		}

		SaveFileDialog dialog = new() {
			Title = "导出诊断信息压缩包",
			Filter = "ZIP 压缩包 (*.zip)|*.zip",
			DefaultExt = ".zip",
			AddExtension = true,
			FileName = $"SimpleFileExplorer-Diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
			InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
		};

		string? selectedZipPath = null;
		try {
			bool? ok = hostWindow is not null ? dialog.ShowDialog(hostWindow) : dialog.ShowDialog();
			if (ok == true && !string.IsNullOrWhiteSpace(dialog.FileName)) {
				selectedZipPath = dialog.FileName;
			}
		} finally {
			ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
		}

		if (string.IsNullOrWhiteSpace(selectedZipPath)) {
			return;
		}

		IsExportingDiagnostics = true;
		try {
			DiagnosticsGenerator generator = new();
			await generator.GenerateDiagnostics(selectedZipPath, revealInExplorer: true);
			RefreshLogPreviewAndStats();
		} finally {
			IsExportingDiagnostics = false;
		}
	}

	private void ClearAllLogsInteractive() {
		AppLogDiskStats stats = AppLogService.Instance.QueryDiskStats();
		string detail = (stats.LogFileCount + stats.DebugDumpCount) > 0
			? $"（共 {stats.LogFileCount} 个日志文件、{stats.DebugDumpCount} 个异常快照，合计 {FileFormatHelper.FormatSize(stats.TotalBytes)}）"
			: "（当前内存日志缓冲）";

		if (!ConfirmHighCostActionIfInteractive($"确定清空全部运行日志与异常快照{detail}吗？此操作不可撤销。")) {
			return;
		}

		AppLogService.Instance.ClearAllLogs();
		AppLogger.Info(AppLogCategory.Lifecycle, "历史运行日志与异常快照已由用户手动清空");
		RefreshLogPreviewAndStats();
	}

	public IDelegateCommand ExportSettingsBundleCommand => field ??= new DelegateCommand(ExportSettingsBundleInteractive);

	public IDelegateCommand ImportSettingsBundleCommand => field ??= new DelegateCommand(ImportSettingsBundleInteractive);

	private void ExportSettingsBundleInteractive() {
		SaveFileDialog dialog = new() {
			Title = "导出配置与规则备份",
			Filter = "JSON 配置文件 (*.json)|*.json",
			DefaultExt = ".json",
			AddExtension = true,
			FileName = $"SimpleFileExplorer-Config-{DateTime.Now:yyyyMMdd}.json",
			InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
		};

		string? selectedPath = null;
		try {
			bool? ok = hostWindow is not null ? dialog.ShowDialog(hostWindow) : dialog.ShowDialog();
			if (ok == true && !string.IsNullOrWhiteSpace(dialog.FileName)) {
				selectedPath = dialog.FileName;
			}
		} finally {
			ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
		}

		if (string.IsNullOrWhiteSpace(selectedPath)) {
			return;
		}

		if (SettingsBundleService.ExportToFile(selectedPath, out string? err)) {
			if (hostWindow is not null) {
				_ = ThemedMessageBox.Show(
					hostWindow,
					$"配置与规则已导出至：\n{selectedPath}",
					"导出配置成功",
					MessageBoxButton.OK,
					MessageBoxImage.Information
				);
			}
		} else if (hostWindow is not null) {
			_ = ThemedMessageBox.Show(
				hostWindow,
				$"导出配置失败：\n{err ?? "未知错误"}",
				"导出配置失败",
				MessageBoxButton.OK,
				MessageBoxImage.Error
			);
		}
	}

	private void ImportSettingsBundleInteractive() {
		OpenFileDialog dialog = new() {
			Title = "导入配置与规则备份",
			Filter = "JSON 配置文件 (*.json)|*.json|所有文件 (*.*)|*.*",
			DefaultExt = ".json",
			CheckFileExists = true,
			InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
		};

		string? selectedPath = null;
		try {
			bool? ok = hostWindow is not null ? dialog.ShowDialog(hostWindow) : dialog.ShowDialog();
			if (ok == true && !string.IsNullOrWhiteSpace(dialog.FileName)) {
				selectedPath = dialog.FileName;
			}
		} finally {
			ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
		}

		if (string.IsNullOrWhiteSpace(selectedPath)) {
			return;
		}

		if (!ConfirmHighCostActionIfInteractive("导入配置备份将覆盖当前全部软件设置、自定义规则与快速访问列表，并立即生效。确定继续吗？")) {
			return;
		}

		if (SettingsBundleService.ImportFromFile(selectedPath, out SettingsImportSummary? summary, out string? err) && summary is not null) {
			if (hostWindow is not null) {
				string msg = $"配置导入成功并已立即生效。\n\n颜色规则: {summary.ColorFilterRuleCount} 条\n图标规则: {summary.CustomIconRuleCount} 条\n隐藏规则: {summary.CustomHideRuleCount} 条\n视图规则: {summary.FolderViewRuleCount} 条\n快速访问: {summary.QuickAccessItemCount} 项\n工作区快照: {summary.SavedWorkspaceCount} 组";
				_ = ThemedMessageBox.Show(
					hostWindow,
					msg,
					"导入配置成功",
					MessageBoxButton.OK,
					MessageBoxImage.Information
				);
				// 关闭配置窗避免旧表单内存快照覆盖刚导入的配置
				hostWindow.DialogResult = false;
				hostWindow.Close();
			}
		} else if (hostWindow is not null) {
			_ = ThemedMessageBox.Show(
				hostWindow,
				$"导入配置失败：\n{err ?? "未知错误"}",
				"导入配置失败",
				MessageBoxButton.OK,
				MessageBoxImage.Error
			);
		}
	}

	public bool ConfirmDragDrop {
		get => GetProperty(() => ConfirmDragDrop);
		set => SetProperty(() => ConfirmDragDrop, value);
	}

	public bool RenameTabCyclesAdjacentItem {
		get => GetProperty(() => RenameTabCyclesAdjacentItem);
		set => SetProperty(() => RenameTabCyclesAdjacentItem, value);
	}

	public IReadOnlyList<SettingChoiceItem<ColumnClickSortOrderMode>> ColumnClickSortOrderChoices => BuiltInColumnClickSortOrderOptions;

	public ColumnClickSortOrderMode SelectedColumnClickSortOrder {
		get => GetProperty(() => SelectedColumnClickSortOrder);
		set => SetProperty(() => SelectedColumnClickSortOrder, value);
	}

	public IReadOnlyList<SettingChoiceItem<FileCompareMode>> CompareModeChoices => BuiltInCompareModeOptions;

	public IReadOnlyList<SettingChoiceItem<ExternalCompareToolPreset>> ExternalCompareToolChoices => BuiltInExternalCompareToolOptions;

	public FileCompareMode SelectedCompareMode {
		get => GetProperty(() => SelectedCompareMode);
		set => SetProperty(() => SelectedCompareMode, value);
	}

	public ExternalCompareToolPreset SelectedExternalCompareTool {
		get => GetProperty(() => SelectedExternalCompareTool);
		set {
			if (SetProperty(() => SelectedExternalCompareTool, value)) {
				RaisePropertyChanged(nameof(CustomCompareToolVisibility));
				RaisePropertyChanged(nameof(DetectedExternalCompareToolText));
			}
		}
	}

	public string CustomExternalCompareToolPath {
		get => GetProperty(() => CustomExternalCompareToolPath) ?? string.Empty;
		set {
			if (SetProperty(() => CustomExternalCompareToolPath, value)) {
				RaisePropertyChanged(nameof(DetectedExternalCompareToolText));
			}
		}
	}

	public string CustomExternalCompareToolArgs {
		get => GetProperty(() => CustomExternalCompareToolArgs) ?? FileCompareService.DefaultCustomToolArgs;
		set => SetProperty(() => CustomExternalCompareToolArgs, value);
	}

	public Visibility CustomCompareToolVisibility =>
		SelectedExternalCompareTool == ExternalCompareToolPreset.Custom ? Visibility.Visible : Visibility.Collapsed;

	public string DetectedExternalCompareToolText {
		get {
			ResolvedExternalCompareTool? tool = FileCompareService.Instance.ResolveExternalTool(
				SelectedExternalCompareTool,
				CustomExternalCompareToolPath,
				CustomExternalCompareToolArgs
			);
			return tool is not null
				? $"已检测到：{tool.DisplayName}"
				: (SelectedExternalCompareTool == ExternalCompareToolPreset.Custom ? "请指定有效的可执行文件路径" : "未检测到该工具");
		}
	}

	public IDelegateCommand BrowseCustomCompareToolCommand => field ??= new DelegateCommand(() => {
		OpenFileDialog dlg = new() {
			Title = "选择外部对比工具可执行文件",
			Filter = "可执行文件 (*.exe;*.cmd;*.bat)|*.exe;*.cmd;*.bat|所有文件 (*.*)|*.*",
			CheckFileExists = true,
		};
		if (!string.IsNullOrWhiteSpace(CustomExternalCompareToolPath)) {
			string? dir = Path.GetDirectoryName(CustomExternalCompareToolPath);
			if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) {
				dlg.InitialDirectory = dir;
			}
		}
		if (dlg.ShowDialog(hostWindow) == true && !string.IsNullOrWhiteSpace(dlg.FileName)) {
			CustomExternalCompareToolPath = dlg.FileName;
		}
	});

	public TerminalKind SelectedTerminal {
		get => GetProperty(() => SelectedTerminal);
		set => SetProperty(() => SelectedTerminal, value);
	}

	public bool IsFolderContextMenuRegistered {
		get => GetProperty(() => IsFolderContextMenuRegistered);
		private set {
			if (SetProperty(() => IsFolderContextMenuRegistered, value)) {
				RegisterFolderContextMenuCommand.RaiseCanExecuteChanged();
				UnregisterFolderContextMenuCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public string FolderContextMenuStatusText {
		get => GetProperty(() => FolderContextMenuStatusText) ?? "未注册系统文件夹右键菜单";
		private set => SetProperty(() => FolderContextMenuStatusText, value);
	}

	public IDelegateCommand RegisterFolderContextMenuCommand => field ??= new DelegateCommand(
		() => {
			if (ShellIntegrationService.Instance.RegisterFolderContextMenu(out string? err)) {
				RefreshFolderContextMenuRegistrationState();
			} else if (!string.IsNullOrEmpty(err)) {
				FolderContextMenuStatusText = err;
			}
		},
		() => !IsFolderContextMenuRegistered
	);

	public IDelegateCommand UnregisterFolderContextMenuCommand => field ??= new DelegateCommand(
		() => {
			if (ShellIntegrationService.Instance.UnregisterFolderContextMenu(out string? err)) {
				RefreshFolderContextMenuRegistrationState();
			} else if (!string.IsNullOrEmpty(err)) {
				FolderContextMenuStatusText = err;
			}
		},
		() => IsFolderContextMenuRegistered
	);

	private void RefreshFolderContextMenuRegistrationState() {
		bool registered = ShellIntegrationService.Instance.IsFolderContextMenuRegistered();
		IsFolderContextMenuRegistered = registered;
		FolderContextMenuStatusText = registered
			? "已注册到当前用户文件夹右键菜单"
			: "未注册系统文件夹右键菜单";
	}

	public FileSizeUnitMode SelectedSizeUnitMode {
		get => GetProperty(() => SelectedSizeUnitMode);
		set => SetProperty(() => SelectedSizeUnitMode, value);
	}

	public FileSizeUnitMode SelectedStatusBarSizeUnitMode {
		get => GetProperty(() => SelectedStatusBarSizeUnitMode);
		set => SetProperty(() => SelectedStatusBarSizeUnitMode, value);
	}

	public SizeGraphicStyle SelectedSizeGraphicStyle {
		get => GetProperty(() => SelectedSizeGraphicStyle);
		set => SetProperty(() => SelectedSizeGraphicStyle, value);
	}

	public bool ShowFolderFileCount {
		get => GetProperty(() => ShowFolderFileCount);
		set => SetProperty(() => ShowFolderFileCount, value);
	}

	public bool CacheFolderSizes {
		get => GetProperty(() => CacheFolderSizes);
		set => SetProperty(() => CacheFolderSizes, value);
	}

	public bool AutoCalculateFolderSizes {
		get => GetProperty(() => AutoCalculateFolderSizes);
		set => SetProperty(() => AutoCalculateFolderSizes, value);
	}

	public bool HasCachedFolderSizes => FolderSizeService.Instance.CachedCount > 0;

	public string ClearFolderSizeCacheButtonLabel {
		get {
			int count = FolderSizeService.Instance.CachedCount;
			return count > 0 ? $"清除大小缓存 ({count:N0} 条)..." : "文件夹大小缓存已为空";
		}
	}

	public bool ShowTreeActivePathLine {
		get => GetProperty(() => ShowTreeActivePathLine);
		set => SetProperty(() => ShowTreeActivePathLine, value);
	}

	public string TreeActivePathLineColorHex {
		get => GetProperty(() => TreeActivePathLineColorHex) ?? string.Empty;
		set {
			string normalized = (value ?? string.Empty).Trim();
			if (SetProperty(() => TreeActivePathLineColorHex, normalized)) {
				RaisePropertyChanged(nameof(TreePathLinePreviewBrush));
				RaisePropertyChanged(nameof(TreeActivePathLineColorDisplayText));
			}
		}
	}

	public string TreeActivePathLineColorDisplayText =>
		string.IsNullOrWhiteSpace(TreeActivePathLineColorHex) ? "跟随主题" : TreeActivePathLineColorHex;

	public SolidColorBrush TreePathLinePreviewBrush {
		get {
			Color c = ColorHexHelper.TryParseHexColor(TreeActivePathLineColorHex, out Color parsed)
				? parsed
				: ThemeManager.Instance.Palette.Accent;
			return FileNameColorFilterService.Instance.GetFrozenBrush(c);
		}
	}

	public IReadOnlyList<SettingChoiceItem<TreeRecentIndicatorStyle>> TreeRecentIndicatorStyleOptions => BuiltInTreeRecentIndicatorStyleOptions;

	public IReadOnlyList<SettingChoiceItem<int>> RecentVisitedMaxCountOptions => BuiltInRecentVisitedMaxCountOptions;

	public bool ShowTreeRecentLocations {
		get => GetProperty(() => ShowTreeRecentLocations);
		set => SetProperty(() => ShowTreeRecentLocations, value);
	}

	public TreeRecentIndicatorStyle SelectedTreeRecentIndicatorStyle {
		get => GetProperty(() => SelectedTreeRecentIndicatorStyle);
		set => SetProperty(() => SelectedTreeRecentIndicatorStyle, value);
	}

	public string TreeRecentIndicatorColorHex {
		get => GetProperty(() => TreeRecentIndicatorColorHex) ?? "#C084FC";
		set {
			string normalized = string.IsNullOrWhiteSpace(value) ? "#C084FC" : value.Trim();
			if (SetProperty(() => TreeRecentIndicatorColorHex, normalized)) {
				RaisePropertyChanged(nameof(TreeRecentIndicatorPreviewBrush));
			}
		}
	}

	public SolidColorBrush TreeRecentIndicatorPreviewBrush {
		get {
			Color c = ColorHexHelper.TryParseHexColor(TreeRecentIndicatorColorHex, out Color parsed)
				? parsed
				: Color.FromRgb(192, 132, 252);
			return FileNameColorFilterService.Instance.GetFrozenBrush(c);
		}
	}

	public int SelectedRecentVisitedMaxCount {
		get => GetProperty(() => SelectedRecentVisitedMaxCount);
		set => SetProperty(() => SelectedRecentVisitedMaxCount, value);
	}

	public int RecentVisitedLocationCount {
		get => GetProperty(() => RecentVisitedLocationCount);
		private set {
			if (SetProperty(() => RecentVisitedLocationCount, value)) {
				RaisePropertyChanged(nameof(HasRecentVisitedLocations));
				RaisePropertyChanged(nameof(ClearRecentVisitedButtonLabel));
				ClearRecentVisitedLocationsCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public bool HasRecentVisitedLocations => RecentVisitedLocationCount > 0;

	public string ClearRecentVisitedButtonLabel =>
		RecentVisitedLocationCount > 0 ? $"清除记录 ({RecentVisitedLocationCount})" : "清除记录";

	// ==================== M12 NTFS 秒级索引配置与实时守护状态 ====================

	public bool EnableNtfsMftIndex {
		get => GetProperty(() => EnableNtfsMftIndex);
		set => SetProperty(() => EnableNtfsMftIndex, value);
	}

	public bool AutoLaunchNtfsIndexerOnStartup {
		get => GetProperty(() => AutoLaunchNtfsIndexerOnStartup);
		set => SetProperty(() => AutoLaunchNtfsIndexerOnStartup, value);
	}

	public bool KeepNtfsIndexerResident {
		get => GetProperty(() => KeepNtfsIndexerResident);
		set => SetProperty(() => KeepNtfsIndexerResident, value);
	}

	public bool IsNtfsDaemonConnected {
		get => GetProperty(() => IsNtfsDaemonConnected);
		private set {
			if (SetProperty(() => IsNtfsDaemonConnected, value)) {
				RaisePropertyChanged(nameof(CanStartNtfsDaemon));
				RaisePropertyChanged(nameof(CanControlRunningNtfsDaemon));
				RaisePropertyChanged(nameof(NtfsEmptyVolumesVisibility));
				StartOrConnectNtfsDaemonCommand.RaiseCanExecuteChanged();
				StopNtfsDaemonCommand.RaiseCanExecuteChanged();
				RebuildNtfsIndexCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public bool IsConnectedToNtfsWindowsService {
		get => GetProperty(() => IsConnectedToNtfsWindowsService);
		private set {
			if (SetProperty(() => IsConnectedToNtfsWindowsService, value)) {
				RaisePropertyChanged(nameof(StopNtfsDaemonButtonLabel));
			}
		}
	}

	public bool IsNtfsWindowsServiceInstalled {
		get => GetProperty(() => IsNtfsWindowsServiceInstalled);
		private set {
			if (SetProperty(() => IsNtfsWindowsServiceInstalled, value)) {
				RaisePropertyChanged(nameof(InstallNtfsServiceButtonLabel));
				RaisePropertyChanged(nameof(CanUninstallNtfsWindowsService));
				UninstallNtfsWindowsServiceCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public bool IsNtfsWindowsServiceRunning {
		get => GetProperty(() => IsNtfsWindowsServiceRunning);
		private set => SetProperty(() => IsNtfsWindowsServiceRunning, value);
	}

	public string NtfsWindowsServiceStatusText {
		get => GetProperty(() => NtfsWindowsServiceStatusText) ?? "未安装";
		private set => SetProperty(() => NtfsWindowsServiceStatusText, value);
	}

	public string NtfsWindowsServicePidText {
		get => GetProperty(() => NtfsWindowsServicePidText) ?? string.Empty;
		private set {
			if (SetProperty(() => NtfsWindowsServicePidText, value)) {
				RaisePropertyChanged(nameof(NtfsWindowsServicePidVisibility));
			}
		}
	}

	public Visibility NtfsWindowsServicePidVisibility =>
		string.IsNullOrEmpty(NtfsWindowsServicePidText) ? Visibility.Collapsed : Visibility.Visible;

	public string? NtfsWindowsServiceTooltip {
		get => GetProperty(() => NtfsWindowsServiceTooltip);
		private set => SetProperty(() => NtfsWindowsServiceTooltip, value);
	}

	public string NtfsDaemonPidText {
		get => GetProperty(() => NtfsDaemonPidText) ?? string.Empty;
		private set => SetProperty(() => NtfsDaemonPidText, value);
	}

	public string NtfsDaemonVolumesText {
		get => GetProperty(() => NtfsDaemonVolumesText) ?? string.Empty;
		private set => SetProperty(() => NtfsDaemonVolumesText, value);
	}

	public string NtfsDaemonMemoryText {
		get => GetProperty(() => NtfsDaemonMemoryText) ?? string.Empty;
		private set => SetProperty(() => NtfsDaemonMemoryText, value);
	}

	public Visibility NtfsDaemonMetricsVisibility =>
		IsNtfsDaemonConnected ? Visibility.Visible : Visibility.Collapsed;

	public string InstallNtfsServiceButtonLabel =>
		IsNtfsWindowsServiceInstalled ? "更新并启动系统服务" : "安装为 Windows 服务";

	public string StopNtfsDaemonButtonLabel =>
		IsConnectedToNtfsWindowsService ? "停止系统服务" : "停止后台索引进程";

	public bool IsNtfsOperationBusy {
		get => GetProperty(() => IsNtfsOperationBusy);
		private set {
			if (SetProperty(() => IsNtfsOperationBusy, value)) {
				RaisePropertyChanged(nameof(CanStartNtfsDaemon));
				RaisePropertyChanged(nameof(CanControlRunningNtfsDaemon));
				RaisePropertyChanged(nameof(CanInstallNtfsWindowsService));
				RaisePropertyChanged(nameof(CanUninstallNtfsWindowsService));
				StartOrConnectNtfsDaemonCommand.RaiseCanExecuteChanged();
				StopNtfsDaemonCommand.RaiseCanExecuteChanged();
				RebuildNtfsIndexCommand.RaiseCanExecuteChanged();
				RefreshNtfsStatusCommand.RaiseCanExecuteChanged();
				InstallNtfsWindowsServiceCommand.RaiseCanExecuteChanged();
				UninstallNtfsWindowsServiceCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public bool CanStartNtfsDaemon => !IsNtfsDaemonConnected && !IsNtfsOperationBusy;

	public bool CanControlRunningNtfsDaemon => IsNtfsDaemonConnected && !IsNtfsOperationBusy;

	public bool CanInstallNtfsWindowsService => !IsNtfsOperationBusy;

	public bool CanUninstallNtfsWindowsService => IsNtfsWindowsServiceInstalled && !IsNtfsOperationBusy;

	public string NtfsDaemonStatusText {
		get => GetProperty(() => NtfsDaemonStatusText) ?? "未运行";
		private set => SetProperty(() => NtfsDaemonStatusText, value);
	}

	public Visibility NtfsEmptyVolumesVisibility => NtfsVolumes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

	public IDelegateCommand InstallNtfsWindowsServiceCommand => field ??= new DelegateCommand(
		() => _ = InstallNtfsWindowsServiceCoreAsync(),
		() => CanInstallNtfsWindowsService
	);

	public IDelegateCommand UninstallNtfsWindowsServiceCommand => field ??= new DelegateCommand(
		() => _ = UninstallNtfsWindowsServiceCoreAsync(),
		() => CanUninstallNtfsWindowsService
	);

	public IDelegateCommand StartOrConnectNtfsDaemonCommand => field ??= new DelegateCommand(
		() => _ = StartOrConnectNtfsDaemonCoreAsync(),
		() => CanStartNtfsDaemon
	);

	public IDelegateCommand StopNtfsDaemonCommand => field ??= new DelegateCommand(
		() => _ = StopNtfsDaemonCoreAsync(),
		() => CanControlRunningNtfsDaemon
	);

	public IDelegateCommand RebuildNtfsIndexCommand => field ??= new DelegateCommand(
		() => _ = RebuildNtfsIndexCoreAsync(),
		() => CanControlRunningNtfsDaemon
	);

	public IDelegateCommand RefreshNtfsStatusCommand => field ??= new DelegateCommand(
		() => _ = QueryAndPopulateNtfsStatusAsync(),
		() => !IsNtfsOperationBusy
	);

	private async Task InstallNtfsWindowsServiceCoreAsync() {
		if (IsNtfsOperationBusy) {
			return;
		}
		IsNtfsOperationBusy = true;
		NtfsWindowsServiceStatusText = "正在安装并启动 Windows 系统服务...";
		try {
			EnableNtfsMftIndex = true;
			AppSettingsService.Instance.Model.EnableNtfsMftIndex = true;
			bool ok = await NtfsIndexClientService.Instance.InstallAndStartWindowsServiceAsync();
			await QueryAndPopulateNtfsStatusAsync();
			if (!ok && !IsNtfsWindowsServiceInstalled) {
				NtfsWindowsServiceStatusText = "安装未完成";
			}
		} finally {
			IsNtfsOperationBusy = false;
		}
	}

	private async Task UninstallNtfsWindowsServiceCoreAsync() {
		if (IsNtfsOperationBusy || !IsNtfsWindowsServiceInstalled) {
			return;
		}
		if (!ConfirmHighCostActionIfInteractive("确定卸载 Simple File Explorer 的 Windows NTFS 索引服务吗？卸载后日常使用将回退至便携提权守护模式。")) {
			return;
		}
		IsNtfsOperationBusy = true;
		NtfsWindowsServiceStatusText = "正在停止并卸载 Windows 系统服务...";
		try {
			_ = await NtfsIndexClientService.Instance.UninstallWindowsServiceAsync();
			await QueryAndPopulateNtfsStatusAsync();
		} finally {
			IsNtfsOperationBusy = false;
		}
	}

	private async Task StartOrConnectNtfsDaemonCoreAsync() {
		if (IsNtfsOperationBusy) {
			return;
		}
		IsNtfsOperationBusy = true;
		NtfsDaemonStatusText = IsNtfsWindowsServiceInstalled
			? "正在启动并连接 Windows 系统服务..."
			: "正在启动便携索引守护进程...";
		try {
			EnableNtfsMftIndex = true;
			AppSettingsService.Instance.Model.EnableNtfsMftIndex = true;
			AppSettingsService.Instance.Model.KeepNtfsIndexerResident = KeepNtfsIndexerResident;
			bool ok = await NtfsIndexClientService.Instance.StartOrConnectDaemonAsync(allowUacPrompt: true);
			await QueryAndPopulateNtfsStatusAsync();
			if (!ok && !IsNtfsDaemonConnected) {
				NtfsDaemonStatusText = "索引守护进程未启动";
			}
		} finally {
			IsNtfsOperationBusy = false;
		}
	}

	private async Task StopNtfsDaemonCoreAsync() {
		if (IsNtfsOperationBusy) {
			return;
		}
		if (IsConnectedToNtfsWindowsService
			&& !ConfirmHighCostActionIfInteractive("确定停止正在运行的 NTFS 索引 Windows 系统服务吗？停止后重新搜索将回退至常规磁盘扫描，直到再次启动服务。")) {
			return;
		}
		IsNtfsOperationBusy = true;
		try {
			_ = await NtfsIndexClientService.Instance.StopDaemonAsync();
			await QueryAndPopulateNtfsStatusAsync();
		} finally {
			IsNtfsOperationBusy = false;
		}
	}

	private async Task RebuildNtfsIndexCoreAsync() {
		if (IsNtfsOperationBusy) {
			return;
		}
		IsNtfsOperationBusy = true;
		NtfsDaemonStatusText = "正在后台重新扫描本地 NTFS 卷 $MFT...";
		try {
			_ = await NtfsIndexClientService.Instance.RebuildAllVolumesAsync();
			await Task.Delay(350);
			await QueryAndPopulateNtfsStatusAsync();
		} finally {
			IsNtfsOperationBusy = false;
		}
	}

	private async Task QueryAndPopulateNtfsStatusAsync() {
		NtfsIndexerStatusSnapshot snap = await NtfsIndexClientService.Instance.RefreshStatusAsync();
		ApplyNtfsStatusSnapshotOnUi(snap);
	}

	private void OnNtfsServiceStatusChanged() {
		System.Windows.Threading.Dispatcher? uiDisp = Application.Current?.Dispatcher;
		if (uiDisp is not null && !uiDisp.CheckAccess()) {
			_ = uiDisp.BeginInvoke(() => ApplyNtfsStatusSnapshotOnUi(NtfsIndexClientService.Instance.LatestStatus));
			return;
		}
		ApplyNtfsStatusSnapshotOnUi(NtfsIndexClientService.Instance.LatestStatus);
	}

	private void RefreshNtfsWindowsServiceInfoOnUi() {
		NtfsWindowsServiceInfo info = NtfsIndexClientService.Instance.QueryWindowsServiceInfo();
		IsNtfsWindowsServiceInstalled = info.IsInstalled;
		IsNtfsWindowsServiceRunning = info.IsInstalled && info.State == NtfsWindowsServiceState.Running;
		if (!info.IsInstalled) {
			NtfsWindowsServiceStatusText = "未安装";
			NtfsWindowsServicePidText = string.Empty;
			NtfsWindowsServiceTooltip = null;
			return;
		}

		NtfsWindowsServiceStatusText = info.State switch {
			NtfsWindowsServiceState.Running => "运行中",
			NtfsWindowsServiceState.StartPending => "正在启动",
			NtfsWindowsServiceState.StopPending => "正在停止",
			NtfsWindowsServiceState.Stopped => "已停止",
			_ => "状态未知",
		};
		NtfsWindowsServicePidText = info.State == NtfsWindowsServiceState.Running && info.ProcessId > 0
			? $"PID {info.ProcessId}"
			: string.Empty;
		NtfsWindowsServiceTooltip = string.IsNullOrWhiteSpace(info.BinaryPathName)
			? null
			: info.BinaryPathName;
	}

	private void ApplyNtfsStatusSnapshotOnUi(NtfsIndexerStatusSnapshot snap) {
		RefreshNtfsWindowsServiceInfoOnUi();
		NtfsVolumes.Clear();
		if (!snap.IsConnected) {
			IsNtfsDaemonConnected = false;
			IsConnectedToNtfsWindowsService = false;
			NtfsDaemonStatusText = "未连接";
			NtfsDaemonPidText = string.Empty;
			NtfsDaemonVolumesText = string.Empty;
			NtfsDaemonMemoryText = string.Empty;
			RaisePropertyChanged(nameof(NtfsDaemonMetricsVisibility));
			RaisePropertyChanged(nameof(NtfsEmptyVolumesVisibility));
			return;
		}

		IsNtfsDaemonConnected = true;
		IsConnectedToNtfsWindowsService = snap.IsWindowsService;
		NtfsDaemonStatusText = snap.IsWindowsService ? "Windows 系统服务" : "便携提权守护";
		NtfsDaemonPidText = $"PID {snap.DaemonPid}";
		NtfsDaemonVolumesText = $"{snap.ReadyVolumeCount}/{snap.Volumes.Count} 卷就绪";
		NtfsDaemonMemoryText = $"内存 {FileFormatHelper.FormatSize(snap.MemoryWorkingSetBytes)}";
		RaisePropertyChanged(nameof(NtfsDaemonMetricsVisibility));

		foreach (NtfsVolumeStatusItem v in snap.Volumes) {
			NtfsVolumes.Add(new NtfsVolumeRowViewModel {
				DriveRoot = v.DriveRoot,
				StatusText = v.IsReady ? "已就绪" : v.StatusDetail,
				FileCountText = $"{v.FileCount:N0}",
				DirectoryCountText = $"{v.DirectoryCount:N0}",
				ScanDurationText = $"{v.InitialScanMilliseconds:F0} ms",
				UsnStateText = v.IsUsnJournalActive ? "USN 实时增量" : "仅静态快照",
				IsReady = v.IsReady,
			});
		}
		RaisePropertyChanged(nameof(NtfsEmptyVolumesVisibility));
	}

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

	// ==================== 命令 ====================

	public IDelegateCommand SelectCategoryCommand => field ??= new DelegateCommand<string>(key => {
		if (!string.IsNullOrEmpty(key)) {
			SelectedCategoryKey = key;
		}
	});

	public IDelegateCommand ToggleGroupExpandCommand => field ??= new DelegateCommand<string>(groupKey => {
		if (string.IsNullOrEmpty(groupKey)) {
			return;
		}
		if (!string.IsNullOrWhiteSpace(SearchFilterText)) {
			return;
		}
		if (!collapsedGroupKeys.Remove(groupKey)) {
			collapsedGroupKeys.Add(groupKey);
		}
		RebuildVisibleNavigationTree(autoSelectFirstMatch: false);
	});

	public IDelegateCommand PickTreePathLineColorCommand => field ??= new DelegateCommand(() => {
		Color accent = ThemeManager.Instance.Palette.Accent;
		string seedHex = ColorHexHelper.TryParseHexColor(TreeActivePathLineColorHex, out _)
			? TreeActivePathLineColorHex
			: $"#{accent.R:X2}{accent.G:X2}{accent.B:X2}";
		ColorPickerDialogParameter param = new("选择目录树追踪线颜色", seedHex);
		if (ColorPickerDialog.ShowOKCancel(this, param) && !string.IsNullOrEmpty(param.ResultHexColor)) {
			TreeActivePathLineColorHex = param.ResultHexColor;
		}
	});

	public IDelegateCommand ResetTreePathLineColorCommand => field ??= new DelegateCommand(() => {
		TreeActivePathLineColorHex = string.Empty;
	});

	public IDelegateCommand PickTreeRecentIndicatorColorCommand => field ??= new DelegateCommand(() => {
		ColorPickerDialogParameter param = new("选择最近访问指示颜色", TreeRecentIndicatorColorHex);
		if (ColorPickerDialog.ShowOKCancel(this, param) && !string.IsNullOrEmpty(param.ResultHexColor)) {
			TreeRecentIndicatorColorHex = param.ResultHexColor;
		}
	});

	public IDelegateCommand ResetTreeRecentIndicatorColorCommand => field ??= new DelegateCommand(() => {
		TreeRecentIndicatorColorHex = "#C084FC";
	});

	public IDelegateCommand ClearRecentVisitedLocationsCommand => field ??= new DelegateCommand(() => {
		int count = RecentVisitedLocationsService.Instance.Count;
		if (count <= 0) {
			return;
		}
		if (!ConfirmHighCostActionIfInteractive($"确定要清除全部 {count:N0} 条最近访问记录吗？\n\n将同时清空目录树中的最近访问标记。")) {
			return;
		}
		RecentVisitedLocationsService.Instance.ClearAll();
		RecentVisitedLocationCount = RecentVisitedLocationsService.Instance.Count;
	}, () => HasRecentVisitedLocations);

	public IDelegateCommand ClearAllFolderSizeCacheCommand => field ??= new DelegateCommand(() => {
		int count = FolderSizeService.Instance.CachedCount;
		if (count > 0 && !ConfirmHighCostActionIfInteractive($"确定要清除已缓存的 {count:N0} 条文件夹大小记录吗？")) {
			return;
		}
		FolderSizeService.Instance.ClearAllCache();
		RaisePropertyChanged(nameof(HasCachedFolderSizes));
		RaisePropertyChanged(nameof(ClearFolderSizeCacheButtonLabel));
	});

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

	public bool EnableFolderViewRules {
		get => GetProperty(() => EnableFolderViewRules);
		set => SetProperty(() => EnableFolderViewRules, value);
	}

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
			EnableFolderViewRules = true;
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

	public SettingsDialogViewModel() {
		suppressDirtyTracking = true;
		DialogTitle = "配置 - Simple File Explorer";

		ApplyCommand = new DelegateCommand<DialogCommandResult>(OnApplyClicked, _ => HasPendingChanges);
		ConfirmCommand = new DelegateCommand<DialogCommandResult>(OnConfirmClicked);
		CancelCommand = new DelegateCommand<DialogCommandResult>(OnCancelClicked);

		applyDialogCommand = new DialogCommand("Apply", "应用", icon: null, ApplyCommand, isEnabled: false);
		confirmDialogCommand = new DialogCommand(MessageBoxResult.OK, "确定", ConfirmCommand) {
			IsPrimary = true,
		};
		cancelDialogCommand = new DialogCommand(MessageBoxResult.Cancel, "取消", CancelCommand);

		allNavLeaves = [
			// 1. 浏览与视图 (4 项)
			("Browsing", "浏览与视图", IconNameEnum.FolderOpen_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.TreeAndList,
				GroupKey = "Browsing",
				Title = "目录树和列表",
				IsGroupHeader = false,
				Icon = IconNameEnum.FolderList_Regular,
				SearchKeywords = "隐藏文件 系统文件 目录树 独立 标签页 展开 滚动 引导线 追踪线 洋红 回收站 用户目录 OneDrive 快速访问 预览 预览面板 副面板 上下文 停靠 右侧 底部 非 Git 非Git Git 页 git 初始化 十六进制 字节 加载更多 二进制 自动换行 状态栏 点击 网格线 表格 列线 行线 交替颜色 斑马纹 记住 选中项 目录记忆 导航 搜索标签 独立搜索 新标签 XYplorer hidden system tree independent per tab scroll line recycle bin preview dock hex binary bytes word wrap status bar grid lines alternating zebra remember selection search tab init",
			}),
			("Browsing", "浏览与视图", IconNameEnum.FolderOpen_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.FolderViews,
				GroupKey = "Browsing",
				Title = "文件夹视图",
				IsGroupHeader = false,
				Icon = IconNameEnum.AppsListDetail_Regular,
				SearchKeywords = "文件夹视图 默认视图 列宽 列顺序 缩略图 分组 此电脑 路径规则 通配符 XYplorer folder view default group",
			}),
			("Browsing", "浏览与视图", IconNameEnum.FolderOpen_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.SizeAndSort,
				GroupKey = "Browsing",
				Title = "大小与排序",
				IsGroupHeader = false,
				Icon = IconNameEnum.DataBarVertical_Regular,
				SearchKeywords = "文件夹大小 Shift+F5 数量级小方块 占比条 单位 状态栏 动态单位 KB MB GB 缓存 文件数 size unit status bar dynamic cache",
			}),
			("Browsing", "浏览与视图", IconNameEnum.FolderOpen_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.Thumbnails,
				GroupKey = "Browsing",
				Title = "缩略图与瀑布流",
				IsGroupHeader = false,
				Icon = IconNameEnum.Image_Regular,
				SearchKeywords = "缩略图 瀑布流 横向瀑布 纵向瀑布 动图 GIF WebP 视频 悬停 自动播放 默认尺寸 卡片尺寸 大小 磁盘缓存 预生成 裁剪 thumbnail waterfall masonry justified gif video",
			}),

			// 2. 外观与布局 (3 项)
			("Appearance", "外观与布局", IconNameEnum.Color_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.ThemeAndFont,
				GroupKey = "Appearance",
				Title = "主题与字体",
				IsGroupHeader = false,
				Icon = IconNameEnum.DarkTheme_Regular,
				SearchKeywords = "深色主题 浅色主题 跟随系统 字号 字体 缩放 标题栏 窗口置顶 置顶按钮 标签栏 加号 新建 切换 按钮位置 右侧 最后一个标签 theme dark light font topmost pin titlebar tab strip button position",
			}),
			("Appearance", "外观与布局", IconNameEnum.Color_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.UiSpacing,
				GroupKey = "Appearance",
				Title = "界面边距与紧凑度",
				IsGroupHeader = false,
				Icon = IconNameEnum.LayoutCellFour_Regular,
				SearchKeywords = "紧凑度 内边距 外边距 行高 间距 极简 宽松 负数 面包屑 分隔符 箭头 符号 斜杠 大小 padding margin spacing density compact row height breadcrumb separator",
			}),
			("Appearance", "外观与布局", IconNameEnum.Color_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.ColorFilters,
				GroupKey = "Appearance",
				Title = "颜色过滤器",
				IsGroupHeader = false,
				Icon = IconNameEnum.PaintBrush_Regular,
				SearchKeywords = "颜色过滤器 文件名着色 空文件夹 叶目录 扩展名 圆角矩形 背景色 color filter rule",
			}),
			("Appearance", "外观与布局", IconNameEnum.Color_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.IconRules,
				GroupKey = "Appearance",
				Title = "图标与规则",
				IsGroupHeader = false,
				Icon = IconNameEnum.Shapes_Regular,
				SearchKeywords = "图标 系统图标 desktop.ini 文件夹图标 外部图标 ico png exe dll shell32 imageres 自定义图标 图标规则 极简 矢量 icon system native custom rule picker",
			}),

			// 3. 文件与检索 (3 项)
			("FilesAndSearch", "文件与检索", IconNameEnum.Search_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.FileOperations,
				GroupKey = "FilesAndSearch",
				Title = "文件操作与安全",
				IsGroupHeader = false,
				Icon = IconNameEnum.ShieldCheckmark_Regular,
				SearchKeywords = "拖拽 复制 移动 二次确认 撤销 IFileOperation 重命名 Tab 连续 对比 Diff DiffPlex WinMerge Beyond Compare VS Code 新建 模板 目录模板 ShellNew 注册表 Word Excel drag drop confirm rename compare new template",
			}),
			("FilesAndSearch", "文件与检索", IconNameEnum.Search_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.PathAliases,
				GroupKey = "FilesAndSearch",
				Title = "路径别名",
				IsGroupHeader = false,
				Icon = IconNameEnum.Bookmark_Regular,
				SearchKeywords = "路径别名 别名 快捷跳转 地址栏 Ctrl+P alias shortcut path jump",
			}),
			("FilesAndSearch", "文件与检索", IconNameEnum.Search_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.CustomHideRules,
				GroupKey = "FilesAndSearch",
				Title = "自定义隐藏规则",
				IsGroupHeader = false,
				Icon = IconNameEnum.EyeOff_Regular,
				SearchKeywords = "自定义隐藏 隐藏规则 忽略 过滤 表达式 通配符 正则 临时文件 构建目录 Ctrl+Shift+B bin obj node_modules tmp desktop.ini custom hide ignore filter pattern",
			}),
			("FilesAndSearch", "文件与检索", IconNameEnum.Search_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.NtfsIndex,
				GroupKey = "FilesAndSearch",
				Title = "NTFS 秒级索引",
				IsGroupHeader = false,
				Icon = IconNameEnum.DatabaseLightning_Regular,
				SearchKeywords = "NTFS MFT USN Journal 秒级索引 全盘搜索 0ms 文件夹大小 提权 UIPI Windows 服务 Service LocalSystem 免 UAC Everything WizTree index",
			}),

			// 4. 操控与系统 (3 项)
			("ControlAndSystem", "操控与系统", IconNameEnum.Wrench_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.KeyboardShortcuts,
				GroupKey = "ControlAndSystem",
				Title = "快捷键配置",
				IsGroupHeader = false,
				Icon = IconNameEnum.Keyboard_Regular,
				SearchKeywords = "快捷键 热键 键位 键盘 双键位 第一 第二 冲突 录制 重置 恢复关闭标签 keyboard shortcut hotkey Ctrl+Shift+T F2 F3 F4",
			}),
			("ControlAndSystem", "操控与系统", IconNameEnum.Wrench_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.Terminal,
				GroupKey = "ControlAndSystem",
				Title = "终端与系统集成",
				IsGroupHeader = false,
				Icon = IconNameEnum.WindowConsole_Regular,
				SearchKeywords = "终端 命令行 Windows Terminal PowerShell CMD wt 系统右键菜单 注册 HKCU",
			}),
			("ControlAndSystem", "操控与系统", IconNameEnum.Wrench_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.LoggingAndDiagnostics,
				GroupKey = "ControlAndSystem",
				Title = "日志与诊断",
				IsGroupHeader = false,
				Icon = IconNameEnum.DocumentText_Regular,
				SearchKeywords = "日志 诊断 调试 追踪 错误 崩溃 压缩包 导出 清空 级别 分类 Debug Trace Info Warn Error Fatal Logs Diagnostics zip",
			}),
			("ControlAndSystem", "操控与系统", IconNameEnum.Wrench_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.Plugins,
				GroupKey = "ControlAndSystem",
				Title = "插件扩展",
				IsGroupHeader = false,
				Icon = IconNameEnum.AppsAddIn_Regular,
				SearchKeywords = "插件 扩展 脚本 语法 主题 SDK DLL 安全模式 熔断 隔离 plugin extension addon script grammar theme safe mode",
			}),
			("ControlAndSystem", "操控与系统", IconNameEnum.Wrench_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.About,
				GroupKey = "ControlAndSystem",
				Title = "关于",
				IsGroupHeader = false,
				Icon = IconNameEnum.Info_Regular,
				SearchKeywords = "关于 版本 版本号 构建 环境 系统 架构 .NET 运行时 路径 配置目录 日志目录 缓存 源码 仓库 GitHub 官网 更新 反馈 许可证 RainbowWolfer about version build runtime os path github repo release license",
			}),
		];

		SelectedTheme = AppTheme.Dark;
		SelectedFontSize = 14;
		SelectedTerminal = TerminalKind.WindowsTerminal;
		SelectedSizeUnitMode = FileSizeUnitMode.KbCeiling;
		SelectedStatusBarSizeUnitMode = FileSizeUnitMode.Dynamic;
		SelectedSizeGraphicStyle = SizeGraphicStyle.MagnitudeBlocks;
		ShowFolderFileCount = true;
		CacheFolderSizes = true;
		EnableColorFilters = true;
		ApplyColorFilterToFileList = true;
		ApplyColorFilterToFolderTree = true;
		ShowTreeActivePathLine = true;
		IndependentTreePerTab = true;
		AutoSyncTreeOnNavigation = true;
		IncludeSystemShellNewItems = true;
		ShowTopmostButtonInTitleBar = true;
		ShowSidebarTree = true;
		SelectedTabStripButtonsPosition = TabStripButtonsPosition.FixedRight;
		SelectedTabAnimationStyle = TabAnimationStyle.SmoothSlide;
		SelectedCommandBarPlacement = CommandBarPlacement.FullWidth;
		SelectedStatusBarSpanMode = StatusBarSpanMode.FullWidth;
		EnableCustomHideRules = false;
		SelectedIconStyleMode = FileIconStyleMode.SystemNative;
		EnableCustomIconRules = false;
		TreeActivePathLineColorHex = string.Empty;
		ShowTreeRecentLocations = true;
		SelectedTreeRecentIndicatorStyle = TreeRecentIndicatorStyle.EdgeDots;
		TreeRecentIndicatorColorHex = "#C084FC";
		SelectedRecentVisitedMaxCount = RecentVisitedLocationsService.DefaultMaxCount;
		RecentVisitedLocationCount = RecentVisitedLocationsService.Instance.Count;
		EnableFolderViewRules = true;
		LoadThumbnailSizePresetModels(ThumbnailSizePresetModel.CreateDefaultPresets());
		SetDefaultThumbnailDimensions(ThumbnailSizePresetModel.DefaultWidth, ThumbnailSizePresetModel.DefaultHeight);
		SelectedThumbnailStretchMode = ThumbnailStretchMode.UniformToFill;
		SelectedWaterfallOrientation = WaterfallOrientation.Horizontal;
		SelectedWaterfallLabelMode = WaterfallLabelMode.HoverOverlay;
		SelectedWaterfallBaseSize = WaterfallViewLimits.DefaultBaseSize;
		SelectedWaterfallGifPlaybackMode = WaterfallMediaPlaybackMode.AutoPlayVisible;
		SelectedWaterfallVideoPlaybackMode = WaterfallMediaPlaybackMode.Hover;
		EnableThumbnailDiskCache = true;
		CacheThumbnailsLocalDisk = true;
		CacheThumbnailsRemovableAndNetwork = true;
		CacheThumbnailsSearchResults = true;
		PreGenerateAllThumbnailsInFolder = true;
		ShowThumbnailDimensionBadge = true;
		ShowQuickAccessInTree = true;
		ShowRecycleBinInTree = true;
		SelectedPreviewPaneDockPosition = PreviewPaneDockPosition.Right;
		SelectedNonGitDockBehavior = NonGitDockBehavior.AutoHideAndRestore;
		enablePluginSystem = true;
		RaisePropertyChanged(nameof(EnablePluginSystem));
		BinaryHexPreviewBytesText = FilePreviewService.DefaultBinaryHexPreviewBytes.ToString(CultureInfo.InvariantCulture);
		RenameTabCyclesAdjacentItem = true;
		EnableStatusBarQuickActions = true;
		SelectedDetailsGridLines = DetailsGridLinesMode.Vertical;
		ShowAlternatingRowColors = true;
		PreviewTextWordWrap = false;
		SelectedCompareMode = FileCompareMode.BuiltIn;
		SelectedColumnClickSortOrder = ColumnClickSortOrderMode.SmartByColumn;
		SelectedExternalCompareTool = ExternalCompareToolPreset.AutoDetect;
		CustomExternalCompareToolPath = string.Empty;
		CustomExternalCompareToolArgs = FileCompareService.DefaultCustomToolArgs;
		InitializeSpacingFieldGroups();
		InitializeShortcutEntries(AppSettingsService.Instance.Model.CustomShortcuts);
		foreach (SystemTreeEntryConfigModel defEntry in SystemTreeEntryConfigModel.CreateDefaultEntries()) {
			SystemTreeEntries.Add(new SystemTreeEntryItemViewModel(defEntry));
		}

		ColorRules.CollectionChanged += (_, _) => RaisePropertyChanged(nameof(EmptyRulesVisibility));
		FolderViewRules.CollectionChanged += (_, _) => RaisePropertyChanged(nameof(EmptyFolderViewRulesVisibility));
		CustomHideRules.CollectionChanged += (_, _) => RaisePropertyChanged(nameof(EmptyCustomHideRulesVisibility));
		CustomIconRules.CollectionChanged += (_, _) => RaisePropertyChanged(nameof(EmptyCustomIconRulesVisibility));
		RebuildVisibleNavigationTree(autoSelectFirstMatch: false);
		SelectedCategoryKey = SettingsCategoryKeys.ColorFilters;
		LoadRuleModels(ColorFilterRuleModel.CreateDefaultRules());
		LoadCustomHideRuleModels(CustomHideRuleModel.CreateDefaultRules());
		LoadCustomIconRuleModels(CustomIconRuleModel.CreateDefaultRules());
		RefreshFolderContextMenuRegistrationState();
		RefreshAboutEnvironmentSnapshot();

		InitializeDirtyTrackingWiring();
		suppressDirtyTracking = false;
		CaptureSettingsBaseline();
	}

	protected override IEnumerable<DialogCommand> GetDialogCommands() {
		yield return applyDialogCommand;
		yield return confirmDialogCommand;
		yield return cancelDialogCommand;
	}

	public override void OnWindowInitialized(Window window) {
		base.OnWindowInitialized(window);
		hostWindow = window;
		NtfsIndexClientService.Instance.BeginStatusObservation();
		NtfsIndexClientService.Instance.IndexOrStatusChanged += OnNtfsServiceStatusChanged;
		_ = QueryAndPopulateNtfsStatusAsync();
		AppSettingsModel saved = AppSettingsService.Instance.Model;
		window.MinWidth = 760.0;
		window.MinHeight = 520.0;
		window.Width = Math.Clamp(saved.SettingsWindowWidth, 760.0, 1440.0);
		window.Height = Math.Clamp(saved.SettingsWindowHeight, 520.0, 1000.0);
	}

	public override void OnWindowClosed() {
		NtfsIndexClientService.Instance.IndexOrStatusChanged -= OnNtfsServiceStatusChanged;
		NtfsIndexClientService.Instance.EndStatusObservation();
		aboutCopyFeedbackTimer?.Stop();
		aboutCopyFeedbackTimer = null;
		PropertyChanged -= OnSelfPropertyChangedForDirtyTracking;
		UntrackAllDirtyChildItems();
		base.OnWindowClosed();
		PersistDialogGeometryQuietly();
	}

	protected override void OnInitialized() {
		if (Parameter is null) {
			return;
		}

		suppressDirtyTracking = true;
		try {
			InitializeFromParameterCore();
		} finally {
			SyncTrackedDirtyChildItems();
			suppressDirtyTracking = false;
		}
		CaptureSettingsBaseline();
	}

	private void InitializeFromParameterCore() {
		if (Parameter is null) {
			return;
		}

		SelectedTheme = Parameter.Theme;
		SelectedFontSize = Parameter.ListFontSize;
		ShowHiddenItems = Parameter.ShowHiddenItems;
		ShowProtectedSystemFiles = Parameter.ShowProtectedSystemFiles;
		RememberFolderSelection = Parameter.RememberFolderSelection;
		OpenFoldersInNewTabFromSearchTab = Parameter.OpenFoldersInNewTabFromSearchTab;
		EnableStatusBarQuickActions = Parameter.EnableStatusBarQuickActions;
		SelectedDetailsGridLines = Parameter.DetailsGridLines;
		ShowAlternatingRowColors = Parameter.ShowAlternatingRowColors;
		PreviewTextWordWrap = Parameter.PreviewTextWordWrap;
		RememberedFolderSelectionCount = FolderSelectionMemoryService.Instance.RememberedFolderCount;
		SelectedLogVerbosity = Parameter.LogVerbosity;
		SelectedLogRetentionDays = Parameter.LogRetentionDays is 7 or 14 or 30 or 90 ? Parameter.LogRetentionDays : 30;
		ApplyLogCategoriesMask(Parameter.EnabledLogCategories);
		RefreshLogPreviewAndStats();
		ConfirmDragDrop = Parameter.ConfirmDragDrop;
		IncludeSystemShellNewItems = Parameter.IncludeSystemShellNewItems;
		ShowTopmostButtonInTitleBar = Parameter.ShowTopmostButtonInTitleBar;
		ShowSidebarTree = Parameter.ShowSidebarTree;
		SelectedTabStripButtonsPosition = Enum.IsDefined(Parameter.TabStripButtonsPosition)
			? Parameter.TabStripButtonsPosition
			: TabStripButtonsPosition.FixedRight;
		SelectedTabAnimationStyle = Enum.IsDefined(Parameter.TabAnimationStyle)
			? Parameter.TabAnimationStyle
			: TabAnimationStyle.SmoothSlide;
		SelectedCommandBarPlacement = Enum.IsDefined(Parameter.CommandBarPlacement)
			? Parameter.CommandBarPlacement
			: CommandBarPlacement.FullWidth;
		SelectedStatusBarSpanMode = Enum.IsDefined(Parameter.StatusBarSpanMode)
			? Parameter.StatusBarSpanMode
			: StatusBarSpanMode.FullWidth;
		EnableCustomHideRules = Parameter.EnableCustomHideRules;
		LoadCustomHideRuleModels(Parameter.CustomHideRules ?? AppSettingsService.Instance.Model.CustomHideRules);
		LoadPathAliasModels(Parameter.PathAliases ?? AppSettingsService.Instance.Model.PathAliases);
		SelectedIconStyleMode = Enum.IsDefined(Parameter.IconStyleMode)
			? Parameter.IconStyleMode
			: FileIconStyleMode.SystemNative;
		EnableCustomIconRules = Parameter.EnableCustomIconRules;
		LoadCustomIconRuleModels(Parameter.CustomIconRules ?? AppSettingsService.Instance.Model.CustomIconRules);
		RenameTabCyclesAdjacentItem = Parameter.RenameTabCyclesAdjacentItem;
		SelectedCompareMode = Parameter.CompareMode;
		SelectedExternalCompareTool = Parameter.ExternalCompareToolPreset;
		CustomExternalCompareToolPath = Parameter.CustomExternalCompareToolPath ?? string.Empty;
		CustomExternalCompareToolArgs = string.IsNullOrWhiteSpace(Parameter.CustomExternalCompareToolArgs)
			? FileCompareService.DefaultCustomToolArgs
			: Parameter.CustomExternalCompareToolArgs;
		SelectedTerminal = Parameter.DefaultTerminal == TerminalKind.AutoPreferred
			? TerminalKind.WindowsTerminal
			: Parameter.DefaultTerminal;

		SelectedSizeUnitMode = Parameter.SizeUnitMode;
		SelectedStatusBarSizeUnitMode = Parameter.StatusBarSizeUnitMode;
		SelectedSizeGraphicStyle = Parameter.SizeGraphicStyle;
		SelectedColumnClickSortOrder = Parameter.ColumnClickSortOrder;
		ShowFolderFileCount = Parameter.ShowFolderFileCount;
		CacheFolderSizes = Parameter.CacheFolderSizes;
		AutoCalculateFolderSizes = Parameter.AutoCalculateFolderSizes;

		EnableColorFilters = Parameter.EnableColorFilters;
		ApplyColorFilterToFileList = Parameter.ApplyColorFilterToFileList;
		ApplyColorFilterToFolderTree = Parameter.ApplyColorFilterToFolderTree;
		ShowTreeActivePathLine = Parameter.ShowTreeActivePathLine;
		IndependentTreePerTab = Parameter.IndependentTreePerTab;
		AutoSyncTreeOnNavigation = Parameter.AutoSyncTreeOnNavigation;
		SelectedPreviewPaneDockPosition = Parameter.PreviewPaneDockPosition;
		SelectedNonGitDockBehavior = Parameter.NonGitDockBehavior;
		enablePluginSystem = Parameter.EnablePluginSystem;
		RaisePropertyChanged(nameof(EnablePluginSystem));
		RefreshPluginsView();
		int initialHexBytes = Parameter.BinaryHexPreviewBytes > 0
			? Math.Clamp(Parameter.BinaryHexPreviewBytes, FilePreviewService.MinBinaryHexPreviewBytes, FilePreviewService.MaxBinaryHexPreviewStepBytes)
			: FilePreviewService.DefaultBinaryHexPreviewBytes;
		BinaryHexPreviewBytesText = initialHexBytes.ToString(CultureInfo.InvariantCulture);
		InitializeShortcutEntries(Parameter.CustomShortcuts ?? AppSettingsService.Instance.Model.CustomShortcuts);
		TreeActivePathLineColorHex = (Parameter.TreeActivePathLineColorHex ?? string.Empty).Trim();
		ShowTreeRecentLocations = Parameter.ShowTreeRecentLocations;
		SelectedTreeRecentIndicatorStyle = Enum.IsDefined(Parameter.TreeRecentIndicatorStyle)
			? Parameter.TreeRecentIndicatorStyle
			: TreeRecentIndicatorStyle.EdgeDots;
		TreeRecentIndicatorColorHex = string.IsNullOrWhiteSpace(Parameter.TreeRecentIndicatorColorHex)
			? "#C084FC"
			: Parameter.TreeRecentIndicatorColorHex;
		SelectedRecentVisitedMaxCount = Parameter.RecentVisitedLocationsMaxCount is 10 or 20 or 30 or 50
			? Parameter.RecentVisitedLocationsMaxCount
			: RecentVisitedLocationsService.DefaultMaxCount;
		RecentVisitedLocationCount = RecentVisitedLocationsService.Instance.Count;

		EnableNtfsMftIndex = Parameter.EnableNtfsMftIndex;
		AutoLaunchNtfsIndexerOnStartup = Parameter.AutoLaunchNtfsIndexerOnStartup;
		KeepNtfsIndexerResident = Parameter.KeepNtfsIndexerResident;

		EnableFolderViewRules = Parameter.EnableFolderViewRules;
		editingDefaultDirectoryView = Parameter.DefaultDirectoryView?.Clone()
			?? AppSettingsService.Instance.Model.DefaultDirectoryView.Clone();
		editingDefaultThisPcView = Parameter.DefaultThisPcView?.Clone()
			?? AppSettingsService.Instance.Model.DefaultThisPcView.Clone();
		RaisePropertyChanged(nameof(DefaultDirectoryViewSummary));
		RaisePropertyChanged(nameof(DefaultDirectoryViewChips));
		RaisePropertyChanged(nameof(DefaultThisPcViewSummary));
		RaisePropertyChanged(nameof(DefaultThisPcViewChips));

		FolderViewRules.Clear();
		IReadOnlyList<FolderViewRuleModel> srcFvRules = Parameter.FolderViewRules
			?? AppSettingsService.Instance.Model.FolderViewRules;
		foreach (FolderViewRuleModel fv in srcFvRules) {
			FolderViewRules.Add(new FolderViewRuleItemViewModel(fv));
		}
		SelectedFolderViewRule = FolderViewRules.Count > 0 ? FolderViewRules[0] : null;

		LoadThumbnailSizePresetModels(Parameter.ThumbnailSizePresets ?? AppSettingsService.Instance.Model.ThumbnailSizePresets);
		SetDefaultThumbnailDimensions(editingDefaultDirectoryView.ThumbnailCardSize, editingDefaultDirectoryView.ThumbnailCardHeight);
		SelectedThumbnailStretchMode = Parameter.ThumbnailStretchMode;
		EnableThumbnailDiskCache = Parameter.EnableThumbnailDiskCache;
		CacheThumbnailsLocalDisk = Parameter.CacheThumbnailsLocalDisk;
		CacheThumbnailsRemovableAndNetwork = Parameter.CacheThumbnailsRemovableAndNetwork;
		CacheThumbnailsSearchResults = Parameter.CacheThumbnailsSearchResults;
		CustomThumbnailCacheDirectory = Parameter.CustomThumbnailCacheDirectory ?? string.Empty;
		PreGenerateAllThumbnailsInFolder = Parameter.PreGenerateAllThumbnailsInFolder;
		ShowThumbnailDimensionBadge = Parameter.ShowThumbnailDimensionBadge;
		ShowThumbnailTypeIconOverlay = Parameter.ShowThumbnailTypeIconOverlay;
		SelectedWaterfallOrientation = Enum.IsDefined(Parameter.WaterfallOrientation) ? Parameter.WaterfallOrientation : WaterfallOrientation.Horizontal;
		SelectedWaterfallLabelMode = Enum.IsDefined(Parameter.WaterfallLabelMode) ? Parameter.WaterfallLabelMode : WaterfallLabelMode.HoverOverlay;
		SelectedWaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(Parameter.WaterfallBaseSize);
		SelectedWaterfallGifPlaybackMode = Enum.IsDefined(Parameter.WaterfallGifPlaybackMode) ? Parameter.WaterfallGifPlaybackMode : WaterfallMediaPlaybackMode.AutoPlayVisible;
		SelectedWaterfallVideoPlaybackMode = Enum.IsDefined(Parameter.WaterfallVideoPlaybackMode) ? Parameter.WaterfallVideoPlaybackMode : WaterfallMediaPlaybackMode.Hover;
		_ = RefreshThumbnailCacheStatsAsync();

		UiSpacingSettingsModel incomingSpacing = Parameter.UiSpacing?.Clone()
			?? AppSettingsService.Instance.Model.UiSpacing.Clone();
		incomingSpacing.NormalizeInPlace();
		CopySpacingIntoEditingModel(incomingSpacing);
		foreach (SpacingNumberFieldViewModel f in allSpacingFields) {
			f.SyncFromModel();
		}
		RaiseUiDensityPresetPropertiesChanged();

		ShowQuickAccessInTree = Parameter.ShowQuickAccessInTree;
		ShowRecycleBinInTree = Parameter.ShowRecycleBinInTree;
		SystemTreeEntries.Clear();
		List<SystemTreeEntryConfigModel> srcSysEntries = SystemTreeEntryConfigModel.NormalizeEntries(
			Parameter.ThisPcSystemFolders is not null
				? [.. Parameter.ThisPcSystemFolders]
				: AppSettingsService.Instance.Model.ThisPcSystemFolders
		);
		foreach (SystemTreeEntryConfigModel sysEntry in srcSysEntries) {
			SystemTreeEntries.Add(new SystemTreeEntryItemViewModel(sysEntry));
		}
		SelectedSystemTreeEntry = SystemTreeEntries.Count > 0 ? SystemTreeEntries[0] : null;

		IReadOnlyList<ColorFilterRuleModel> sourceRules = Parameter.ColorFilterRules is { Count: > 0 }
			? Parameter.ColorFilterRules
			: (AppSettingsService.Instance.Model.ColorFilterRulesInitialized
				? Parameter.ColorFilterRules ?? []
				: ColorFilterRuleModel.CreateDefaultRules());
		LoadRuleModels(sourceRules);

		string targetCat = string.IsNullOrWhiteSpace(Parameter.InitialCategoryKey)
			? SettingsCategoryKeys.ColorFilters
			: Parameter.InitialCategoryKey;
		SelectedCategoryKey = IsValidCategoryKey(targetCat) ? targetCat : SettingsCategoryKeys.ColorFilters;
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

	private void EnsureCategoryGroupExpanded(string categoryKey) {
		foreach ((string groupKey, string _, IconNameEnum _, SettingsNavNode leaf) in allNavLeaves) {
			if (leaf.Key == categoryKey && collapsedGroupKeys.Remove(groupKey)) {
				RebuildVisibleNavigationTree(autoSelectFirstMatch: false);
				return;
			}
		}
	}

	private void RebuildVisibleNavigationTree(bool autoSelectFirstMatch) {
		string filter = SearchFilterText.Trim();
		bool isFiltering = filter.Length > 0;
		VisibleNavigationNodes.Clear();

		string? currentGroupKey = null;
		SettingsNavNode? lastLeafInGroup = null;
		SettingsNavNode? firstMatchedLeaf = null;
		bool activeStillVisible = false;

		foreach ((string groupKey, string groupTitle, IconNameEnum groupIcon, SettingsNavNode leaf) in allNavLeaves) {
			if (isFiltering
				&& !leaf.Title.Contains(filter, StringComparison.OrdinalIgnoreCase)
				&& !groupTitle.Contains(filter, StringComparison.OrdinalIgnoreCase)
				&& !leaf.SearchKeywords.Contains(filter, StringComparison.OrdinalIgnoreCase)) {
				continue;
			}

			bool isGroupExpanded = isFiltering || !collapsedGroupKeys.Contains(groupKey);
			if (!string.Equals(currentGroupKey, groupKey, StringComparison.Ordinal)) {
				lastLeafInGroup?.IsLastInGroup = true;
				lastLeafInGroup = null;
				currentGroupKey = groupKey;
				VisibleNavigationNodes.Add(new SettingsNavNode {
					Key = "group:" + groupKey,
					GroupKey = groupKey,
					Title = groupTitle,
					IsGroupHeader = true,
					Icon = groupIcon,
					IsExpanded = isGroupExpanded,
				});
			}

			firstMatchedLeaf ??= leaf;
			if (leaf.Key == SelectedCategoryKey) {
				activeStillVisible = true;
			}

			if (isGroupExpanded) {
				leaf.IsLastInGroup = false;
				lastLeafInGroup = leaf;
				VisibleNavigationNodes.Add(leaf);
			}
		}

		lastLeafInGroup?.IsLastInGroup = true;

		if (autoSelectFirstMatch && !activeStillVisible && firstMatchedLeaf is not null) {
			SelectedCategoryKey = firstMatchedLeaf.Key;
		} else {
			SyncNavSelectionFlags();
		}
	}

	private void SyncNavSelectionFlags() {
		string? selectedGroupKey = null;
		foreach ((string groupKey, string _, IconNameEnum _, SettingsNavNode leaf) in allNavLeaves) {
			bool selected = leaf.Key == SelectedCategoryKey;
			leaf.IsSelected = selected;
			leaf.IsTreeTopLineActive = false;
			leaf.IsTreeBottomLineActive = false;
			if (selected) {
				selectedGroupKey = groupKey;
			}
		}

		List<SettingsNavNode> groupVisibleLeaves = new(8);
		string? activeWalkGroup = null;
		foreach (SettingsNavNode node in VisibleNavigationNodes) {
			if (node.IsGroupHeader) {
				ApplyGroupTreeLineHighlights(groupVisibleLeaves);
				groupVisibleLeaves.Clear();
				activeWalkGroup = node.GroupKey;
				node.ContainsSelectedChild = string.Equals(node.GroupKey, selectedGroupKey, StringComparison.Ordinal);
			} else if (string.Equals(node.GroupKey, activeWalkGroup, StringComparison.Ordinal)) {
				groupVisibleLeaves.Add(node);
			}
		}
		ApplyGroupTreeLineHighlights(groupVisibleLeaves);
	}

	private static void ApplyGroupTreeLineHighlights(List<SettingsNavNode> leaves) {
		if (leaves.Count == 0) {
			return;
		}
		int selectedIdx = -1;
		for (int i = 0; i < leaves.Count; i++) {
			if (leaves[i].IsSelected) {
				selectedIdx = i;
				break;
			}
		}
		for (int i = 0; i < leaves.Count; i++) {
			leaves[i].IsTreeTopLineActive = selectedIdx >= 0 && i <= selectedIdx;
			leaves[i].IsTreeBottomLineActive = selectedIdx >= 0 && i < selectedIdx;
		}
	}

	private bool IsValidCategoryKey(string key) {
		foreach ((string _, string _, IconNameEnum _, SettingsNavNode leaf) in allNavLeaves) {
			if (leaf.Key == key) {
				return true;
			}
		}
		return false;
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

	private void RaisePageVisibilityNotifications() {
		RaisePropertyChanged(nameof(PageTreeAndListVisibility));
		RaisePropertyChanged(nameof(PageFolderViewsVisibility));
		RaisePropertyChanged(nameof(PageThumbnailsVisibility));
		RaisePropertyChanged(nameof(PageSizeAndSortVisibility));
		RaisePropertyChanged(nameof(PageNtfsIndexVisibility));
		RaisePropertyChanged(nameof(PageFileOperationsVisibility));
		RaisePropertyChanged(nameof(PageTerminalVisibility));
		RaisePropertyChanged(nameof(PageKeyboardShortcutsVisibility));
		RaisePropertyChanged(nameof(PageLoggingVisibility));
		RaisePropertyChanged(nameof(PageThemeAndFontVisibility));
		RaisePropertyChanged(nameof(PageUiSpacingVisibility));
		RaisePropertyChanged(nameof(PageColorFiltersVisibility));
		RaisePropertyChanged(nameof(PageIconRulesVisibility));
		RaisePropertyChanged(nameof(PageCustomHideRulesVisibility));
		RaisePropertyChanged(nameof(PagePathAliasesVisibility));
		RaisePropertyChanged(nameof(PagePluginsVisibility));
		RaisePropertyChanged(nameof(PageAboutVisibility));
	}

	public SettingsDialogResult BuildCurrentSnapshot() {
		List<ColorFilterRuleModel> exportedRules = new(ColorRules.Count);
		foreach (ColorFilterRuleItemViewModel item in ColorRules) {
			exportedRules.Add(item.ToModel());
		}

		List<FolderViewRuleModel> exportedFolderViews = new(FolderViewRules.Count);
		foreach (FolderViewRuleItemViewModel fvItem in FolderViewRules) {
			exportedFolderViews.Add(fvItem.ToModel());
		}

		List<CustomHideRuleModel> exportedHideRules = new(CustomHideRules.Count);
		foreach (CustomHideRuleItemViewModel hrItem in CustomHideRules) {
			CustomHideRuleModel built = hrItem.ToModel();
			if (built.Expression.Length > 0) {
				exportedHideRules.Add(built);
			}
		}

		List<CustomIconRuleModel> exportedIconRules = new(CustomIconRules.Count);
		foreach (CustomIconRuleItemViewModel irItem in CustomIconRules) {
			CustomIconRuleModel built = irItem.ToModel();
			if (built.Expression.Length > 0) {
				exportedIconRules.Add(built);
			}
		}

		List<SystemTreeEntryConfigModel> exportedSysTree = new(SystemTreeEntries.Count);
		foreach (SystemTreeEntryItemViewModel sysVm in SystemTreeEntries) {
			exportedSysTree.Add(sysVm.ToModel());
		}

		List<PathAliasModel> exportedPathAliases = new(PathAliases.Count);
		foreach (PathAliasItemViewModel aliasVm in PathAliases) {
			PathAliasModel built = aliasVm.ToModel();
			if (PathAliasModel.IsValidAliasName(built.Alias) && !string.IsNullOrWhiteSpace(built.TargetPath)) {
				exportedPathAliases.Add(built);
			}
		}

		// 若用户在“主题与字体”或“缩略图”页改了默认字号/默认缩略图尺寸，同步写回导出目录默认视图（保持只读快照构建无副作用）
		DefaultFolderViewModel exportedDirView = editingDefaultDirectoryView.Clone();
		exportedDirView.ListFontSize = SelectedFontSize;
		exportedDirView.ThumbnailCardSize = selectedDefaultThumbnailWidth;
		exportedDirView.ThumbnailCardHeight = selectedDefaultThumbnailHeight;
		exportedDirView.WaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(SelectedWaterfallBaseSize);
		exportedDirView.WaterfallOrientation = Enum.IsDefined(SelectedWaterfallOrientation) ? SelectedWaterfallOrientation : WaterfallOrientation.Horizontal;
		exportedDirView.WaterfallLabelMode = Enum.IsDefined(SelectedWaterfallLabelMode) ? SelectedWaterfallLabelMode : WaterfallLabelMode.HoverOverlay;
		exportedDirView.ThumbnailStretchMode = Enum.IsDefined(SelectedThumbnailStretchMode) ? SelectedThumbnailStretchMode : ThumbnailStretchMode.UniformToFill;

		List<ThumbnailSizePresetModel> exportedThumbPresets = new(ThumbnailSizePresets.Count);
		foreach (ThumbnailSizePresetItemViewModel presetVm in ThumbnailSizePresets) {
			exportedThumbPresets.Add(presetVm.ToModel());
		}

		UiSpacingSettingsModel exportedSpacing = editingUiSpacing.Clone();
		exportedSpacing.NormalizeInPlace();

		return new SettingsDialogResult(
			Theme: SelectedTheme,
			ListFontSize: SelectedFontSize,
			ShowHiddenItems: ShowHiddenItems,
			ShowProtectedSystemFiles: ShowProtectedSystemFiles,
			ConfirmDragDrop: ConfirmDragDrop,
			DefaultTerminal: SelectedTerminal,
			SizeUnitMode: SelectedSizeUnitMode,
			StatusBarSizeUnitMode: SelectedStatusBarSizeUnitMode,
			SizeGraphicStyle: SelectedSizeGraphicStyle,
			ShowFolderFileCount: ShowFolderFileCount,
			CacheFolderSizes: CacheFolderSizes,
			AutoCalculateFolderSizes: AutoCalculateFolderSizes,
			EnableColorFilters: EnableColorFilters,
			ApplyColorFilterToFileList: ApplyColorFilterToFileList,
			ApplyColorFilterToFolderTree: ApplyColorFilterToFolderTree,
			ColorFilterRules: exportedRules,
			ShowTreeActivePathLine: ShowTreeActivePathLine,
			TreeActivePathLineColorHex: TreeActivePathLineColorHex,
			EnableNtfsMftIndex: EnableNtfsMftIndex,
			AutoLaunchNtfsIndexerOnStartup: AutoLaunchNtfsIndexerOnStartup,
			KeepNtfsIndexerResident: KeepNtfsIndexerResident,
			LastCategoryKey: SelectedCategoryKey,
			EnableFolderViewRules: EnableFolderViewRules,
			DefaultDirectoryView: exportedDirView,
			DefaultThisPcView: editingDefaultThisPcView.Clone(),
			FolderViewRules: exportedFolderViews,
			ThumbnailSizePresets: exportedThumbPresets,
			ThumbnailStretchMode: SelectedThumbnailStretchMode,
			EnableThumbnailDiskCache: EnableThumbnailDiskCache,
			CacheThumbnailsLocalDisk: CacheThumbnailsLocalDisk,
			CacheThumbnailsRemovableAndNetwork: CacheThumbnailsRemovableAndNetwork,
			CacheThumbnailsSearchResults: CacheThumbnailsSearchResults,
			CustomThumbnailCacheDirectory: (CustomThumbnailCacheDirectory ?? string.Empty).Trim(),
			PreGenerateAllThumbnailsInFolder: PreGenerateAllThumbnailsInFolder,
			ShowThumbnailDimensionBadge: ShowThumbnailDimensionBadge,
			ShowThumbnailTypeIconOverlay: ShowThumbnailTypeIconOverlay,
			WaterfallOrientation: SelectedWaterfallOrientation,
			WaterfallLabelMode: SelectedWaterfallLabelMode,
			WaterfallBaseSize: WaterfallViewLimits.ClampBaseSize(SelectedWaterfallBaseSize),
			WaterfallGifPlaybackMode: SelectedWaterfallGifPlaybackMode,
			WaterfallVideoPlaybackMode: SelectedWaterfallVideoPlaybackMode,
			UiSpacing: exportedSpacing,
			ShowQuickAccessInTree: ShowQuickAccessInTree,
			ShowRecycleBinInTree: ShowRecycleBinInTree,
			ThisPcSystemFolders: exportedSysTree,
			PreviewPaneDockPosition: SelectedPreviewPaneDockPosition,
			NonGitDockBehavior: SelectedNonGitDockBehavior,
			EnablePluginSystem: EnablePluginSystem,
			CustomShortcuts: KeyboardShortcutService.BuildOverridesDictionary(CollectEffectiveShortcuts()),
			RememberFolderSelection: RememberFolderSelection,
			LogVerbosity: SelectedLogVerbosity,
			EnabledLogCategories: CollectSelectedLogCategoriesMask(),
			LogRetentionDays: SelectedLogRetentionDays <= 0 ? 30 : SelectedLogRetentionDays,
			BinaryHexPreviewBytes: TryParseBinaryHexPreviewBytes(BinaryHexPreviewBytesText, out int resolvedHexBytes)
				? resolvedHexBytes
				: Math.Clamp(AppSettingsService.Instance.Model.BinaryHexPreviewBytes, FilePreviewService.MinBinaryHexPreviewBytes, FilePreviewService.MaxBinaryHexPreviewStepBytes),
			RenameTabCyclesAdjacentItem: RenameTabCyclesAdjacentItem,
			EnableStatusBarQuickActions: EnableStatusBarQuickActions,
			PreviewTextWordWrap: PreviewTextWordWrap,
			CompareMode: SelectedCompareMode,
			ExternalCompareToolPreset: SelectedExternalCompareTool,
			CustomExternalCompareToolPath: (CustomExternalCompareToolPath ?? string.Empty).Trim(),
			CustomExternalCompareToolArgs: string.IsNullOrWhiteSpace(CustomExternalCompareToolArgs)
				? FileCompareService.DefaultCustomToolArgs
				: CustomExternalCompareToolArgs.Trim(),
			ColumnClickSortOrder: SelectedColumnClickSortOrder,
			DetailsGridLines: SelectedDetailsGridLines,
			ShowAlternatingRowColors: ShowAlternatingRowColors,
			IndependentTreePerTab: IndependentTreePerTab,
			IncludeSystemShellNewItems: IncludeSystemShellNewItems,
			ShowTopmostButtonInTitleBar: ShowTopmostButtonInTitleBar,
			ShowSidebarTree: ShowSidebarTree,
			TabStripButtonsPosition: SelectedTabStripButtonsPosition,
			TabAnimationStyle: SelectedTabAnimationStyle,
			CommandBarPlacement: SelectedCommandBarPlacement,
			StatusBarSpanMode: SelectedStatusBarSpanMode,
			EnableCustomHideRules: EnableCustomHideRules,
			CustomHideRules: exportedHideRules,
			AutoSyncTreeOnNavigation: AutoSyncTreeOnNavigation,
			OpenFoldersInNewTabFromSearchTab: OpenFoldersInNewTabFromSearchTab,
			IconStyleMode: SelectedIconStyleMode,
			EnableCustomIconRules: EnableCustomIconRules,
			CustomIconRules: exportedIconRules,
			ShowTreeRecentLocations: ShowTreeRecentLocations,
			TreeRecentIndicatorStyle: SelectedTreeRecentIndicatorStyle,
			TreeRecentIndicatorColorHex: TreeRecentIndicatorColorHex,
			RecentVisitedLocationsMaxCount: SelectedRecentVisitedMaxCount,
			PathAliases: exportedPathAliases
		);
	}

	private bool EnsureValidInputsBeforeCommit() {
		if (!TryParseBinaryHexPreviewBytes(BinaryHexPreviewBytesText, out _)) {
			SelectedCategoryKey = SettingsCategoryKeys.TreeAndList;
			if (hostWindow is not null) {
				_ = ThemedMessageBox.Show(
					hostWindow,
					$"十六进制单次加载字节数需为 {FilePreviewService.MinBinaryHexPreviewBytes} ~ {FilePreviewService.MaxBinaryHexPreviewStepBytes:N0} 之间的整数。",
					"配置输入无效",
					MessageBoxButton.OK,
					MessageBoxImage.Warning
				);
			}
			return false;
		}
		for (int i = 0; i < ThumbnailSizePresets.Count; i++) {
			ThumbnailSizePresetItemViewModel presetVm = ThumbnailSizePresets[i];
			if (!presetVm.TryParseDimensions(out _, out _)) {
				SelectedCategoryKey = SettingsCategoryKeys.Thumbnails;
				SelectedThumbnailSizePreset = presetVm;
				if (hostWindow is not null) {
					string label = string.IsNullOrWhiteSpace(presetVm.Name) ? $"第 {i + 1} 项" : $"“{presetVm.Name.Trim()}”";
					_ = ThemedMessageBox.Show(
						hostWindow,
						$"缩略图尺寸预设 {label} 的宽和高需为 {ThumbnailSizePresetModel.MinDimension} ~ {ThumbnailSizePresetModel.MaxDimension} 之间的整数。",
						"配置输入无效",
						MessageBoxButton.OK,
						MessageBoxImage.Warning
					);
				}
				return false;
			}
		}
		return true;
	}

	private void OnApplyClicked(DialogCommandResult result) {
		result.CloseWindow = false;
		result.DialogResultFlag = null;
		if (!EnsureValidInputsBeforeCommit()) {
			return;
		}
		PersistDialogGeometryQuietly();

		editingDefaultDirectoryView.ListFontSize = SelectedFontSize;
		editingDefaultDirectoryView.ThumbnailCardSize = selectedDefaultThumbnailWidth;
		editingDefaultDirectoryView.ThumbnailCardHeight = selectedDefaultThumbnailHeight;
		editingDefaultDirectoryView.WaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(SelectedWaterfallBaseSize);
		SettingsDialogResult snapshot = BuildCurrentSnapshot();
		Parameter?.ApplyCallback?.Invoke(snapshot);
		RefreshAllRulePreviews();
		CaptureSettingsBaseline();
	}

	private void OnConfirmClicked(DialogCommandResult result) {
		if (!EnsureValidInputsBeforeCommit()) {
			result.CloseWindow = false;
			result.DialogResultFlag = null;
			return;
		}
		PersistDialogGeometryQuietly();
		editingDefaultDirectoryView.ListFontSize = SelectedFontSize;
		editingDefaultDirectoryView.ThumbnailCardSize = selectedDefaultThumbnailWidth;
		editingDefaultDirectoryView.ThumbnailCardHeight = selectedDefaultThumbnailHeight;
		editingDefaultDirectoryView.WaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(SelectedWaterfallBaseSize);
		SettingsDialogResult snapshot = BuildCurrentSnapshot();
		Parameter?.Result = snapshot;
		result.CloseWindow = true;
		result.DialogResultFlag = true;
	}

	private void InitializeDirtyTrackingWiring() {
		PropertyChanged += OnSelfPropertyChangedForDirtyTracking;
		ColorRules.CollectionChanged += OnTrackedCollectionChanged;
		FolderViewRules.CollectionChanged += OnTrackedCollectionChanged;
		CustomHideRules.CollectionChanged += OnTrackedCollectionChanged;
		PathAliases.CollectionChanged += OnTrackedCollectionChanged;
		CustomIconRules.CollectionChanged += OnTrackedCollectionChanged;
		SystemTreeEntries.CollectionChanged += OnTrackedCollectionChanged;
		ThumbnailSizePresets.CollectionChanged += OnTrackedCollectionChanged;
		SyncTrackedDirtyChildItems();
	}

	private void OnTrackedCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) {
		SyncTrackedDirtyChildItems();
		RefreshPendingChangesState();
	}

	private void SyncTrackedDirtyChildItems() {
		HashSet<INotifyPropertyChanged> desired = [];
		foreach (ColorFilterRuleItemViewModel item in ColorRules) {
			_ = desired.Add(item);
		}
		foreach (FolderViewRuleItemViewModel item in FolderViewRules) {
			_ = desired.Add(item);
		}
		foreach (CustomHideRuleItemViewModel item in CustomHideRules) {
			_ = desired.Add(item);
		}
		foreach (PathAliasItemViewModel item in PathAliases) {
			_ = desired.Add(item);
		}
		foreach (CustomIconRuleItemViewModel item in CustomIconRules) {
			_ = desired.Add(item);
		}
		foreach (SystemTreeEntryItemViewModel item in SystemTreeEntries) {
			_ = desired.Add(item);
		}
		foreach (ThumbnailSizePresetItemViewModel item in ThumbnailSizePresets) {
			_ = desired.Add(item);
		}
		foreach (LogCategoryToggleItemViewModel item in LogCategoryItems) {
			_ = desired.Add(item);
		}
		foreach (ShortcutEntryViewModel item in allShortcutEntries) {
			_ = desired.Add(item);
		}

		List<INotifyPropertyChanged> stale = [];
		foreach (INotifyPropertyChanged existing in trackedDirtyChildItems) {
			if (!desired.Contains(existing)) {
				stale.Add(existing);
			}
		}
		foreach (INotifyPropertyChanged oldItem in stale) {
			oldItem.PropertyChanged -= OnChildItemPropertyChangedForDirtyTracking;
			_ = trackedDirtyChildItems.Remove(oldItem);
		}
		foreach (INotifyPropertyChanged fresh in desired) {
			if (trackedDirtyChildItems.Add(fresh)) {
				fresh.PropertyChanged += OnChildItemPropertyChangedForDirtyTracking;
			}
		}
	}

	private void UntrackAllDirtyChildItems() {
		foreach (INotifyPropertyChanged item in trackedDirtyChildItems) {
			item.PropertyChanged -= OnChildItemPropertyChangedForDirtyTracking;
		}
		trackedDirtyChildItems.Clear();
	}

	private void OnChildItemPropertyChangedForDirtyTracking(object? sender, PropertyChangedEventArgs e) {
		if (suppressDirtyTracking) {
			return;
		}
		string? prop = e.PropertyName;
		if (prop is nameof(ShortcutEntryViewModel.IsRecordingPrimary)
			or nameof(ShortcutEntryViewModel.IsRecordingSecondary)
			or nameof(ShortcutEntryViewModel.HasPrimaryConflict)
			or nameof(ShortcutEntryViewModel.HasSecondaryConflict)
			or nameof(ShortcutEntryViewModel.HasConflict)
			or nameof(ShortcutEntryViewModel.ConflictMessage)
			or nameof(ColorFilterRuleItemViewModel.PreviewForeBrush)
			or nameof(ColorFilterRuleItemViewModel.PreviewBackBrush)
			or nameof(ColorFilterRuleItemViewModel.PreviewFontWeight)
			or nameof(ColorFilterRuleItemViewModel.PreviewCornerRadius)
			or nameof(ColorFilterRuleItemViewModel.PreviewPillPadding)
			or nameof(CustomIconRuleItemViewModel.PreviewExternalImage)
			or nameof(CustomIconRuleItemViewModel.PreviewExternalVisibility)
			or nameof(CustomIconRuleItemViewModel.PreviewBuiltInVisibility)
			or nameof(CustomIconRuleItemViewModel.PreviewBuiltInBrush)
			or nameof(CustomIconRuleItemViewModel.IconSummaryTooltip)
			or nameof(CustomIconRuleItemViewModel.HasRegexError)
			or nameof(CustomIconRuleItemViewModel.RegexErrorMessage)
			or nameof(FolderViewRuleItemViewModel.SummaryChips)
			or nameof(ThumbnailSizePresetItemViewModel.IsDefault)
			or nameof(ThumbnailSizePresetItemViewModel.DefaultBadgeVisibility)) {
			return;
		}
		if (sender is ThumbnailSizePresetItemViewModel editedPreset) {
			if (prop == nameof(ThumbnailSizePresetItemViewModel.ShortcutSlot) && editedPreset.ShortcutSlot > 0) {
				int claimedSlot = editedPreset.ShortcutSlot;
				foreach (ThumbnailSizePresetItemViewModel other in ThumbnailSizePresets) {
					if (!ReferenceEquals(other, editedPreset) && other.ShortcutSlot == claimedSlot) {
						other.ShortcutSlot = 0;
					}
				}
			}
			if (editedPreset.IsDefault
				&& prop is nameof(ThumbnailSizePresetItemViewModel.WidthText) or nameof(ThumbnailSizePresetItemViewModel.HeightText)
				&& editedPreset.TryParseDimensions(out int newW, out int newH)) {
				SetDefaultThumbnailDimensions(newW, newH);
			} else {
				SyncThumbnailPresetDefaultBadges();
				RaisePropertyChanged(nameof(DefaultThumbnailSizeOptions));
				RaisePropertyChanged(nameof(SelectedDefaultThumbnailKey));
				RaiseThumbnailPresetSelectionChanged();
			}
			RefreshThumbnailSlotShortcutDescriptions();
		}
		RefreshPendingChangesState();
	}

	private void OnSelfPropertyChangedForDirtyTracking(object? sender, PropertyChangedEventArgs e) {
		if (suppressDirtyTracking || IsTransientUiOnlyProperty(e.PropertyName)) {
			return;
		}
		RefreshPendingChangesState();
	}

	private static bool IsTransientUiOnlyProperty(string? propName) {
		if (string.IsNullOrEmpty(propName)) {
			return false;
		}
		if (propName.StartsWith("Page", StringComparison.Ordinal)) {
			return true;
		}
		return propName is nameof(HasPendingChanges)
			or nameof(SelectedCategoryKey)
			or nameof(SearchFilterText)
			or nameof(SearchPlaceholderVisibility)
			or nameof(ShortcutSearchText)
			or nameof(ShortcutSearchPlaceholderVisibility)
			or nameof(SelectedShortcutFilterMode)
			or nameof(IsShortcutFilterAll)
			or nameof(IsShortcutFilterModified)
			or nameof(IsShortcutFilterConflicts)
			or nameof(IsShortcutFilterUnbound)
			or nameof(ShortcutValidationMessage)
			or nameof(ShortcutValidationVisibility)
			or nameof(IsRecordingShortcut)
			or nameof(ShortcutConflictCount)
			or nameof(ShortcutConflictBadgeVisibility)
			or nameof(ModifiedShortcutCount)
			or nameof(ShortcutSummaryStatusText)
			or nameof(SelectedColorRule)
			or nameof(HasSelectedRule)
			or nameof(CanMoveRuleUp)
			or nameof(CanMoveRuleDown)
			or nameof(SelectedFolderViewRule)
			or nameof(HasSelectedFolderViewRule)
			or nameof(CanMoveFolderViewRuleUp)
			or nameof(CanMoveFolderViewRuleDown)
			or nameof(SelectedSystemTreeEntry)
			or nameof(CopyAboutSummaryButtonText)
			or nameof(CopyLogButtonText)
			or nameof(RecentLogHeaderText)
			or nameof(RecentLogPreviewText)
			or nameof(HasRecentLogEntries)
			or nameof(LogDiskStatsText)
			or nameof(HasAnyLogsToClear)
			or nameof(IsExportingDiagnostics)
			or nameof(CanExportDiagnosticsZip)
			or nameof(ExportDiagnosticsButtonText)
			or nameof(IsNtfsDaemonConnected)
			or nameof(IsConnectedToNtfsWindowsService)
			or nameof(IsNtfsWindowsServiceInstalled)
			or nameof(IsNtfsWindowsServiceRunning)
			or nameof(NtfsWindowsServiceStatusText)
			or nameof(NtfsWindowsServicePidText)
			or nameof(NtfsWindowsServicePidVisibility)
			or nameof(NtfsWindowsServiceTooltip)
			or nameof(NtfsDaemonPidText)
			or nameof(NtfsDaemonVolumesText)
			or nameof(NtfsDaemonMemoryText)
			or nameof(NtfsDaemonMetricsVisibility)
			or nameof(InstallNtfsServiceButtonLabel)
			or nameof(StopNtfsDaemonButtonLabel)
			or nameof(IsNtfsOperationBusy)
			or nameof(CanStartNtfsDaemon)
			or nameof(CanControlRunningNtfsDaemon)
			or nameof(CanInstallNtfsWindowsService)
			or nameof(CanUninstallNtfsWindowsService)
			or nameof(NtfsDaemonStatusText)
			or nameof(NtfsEmptyVolumesVisibility)
			or nameof(RememberedFolderSelectionCount)
			or nameof(ThumbnailCacheStatsText)
			or nameof(FolderContextMenuStatusText)
			or nameof(IsFolderContextMenuRegistered)
			or nameof(EmptyCustomIconRulesVisibility)
			or nameof(DefaultThumbnailSizeOptions)
			or nameof(SelectedThumbnailSizePreset)
			or nameof(CanDeleteThumbnailSizePreset)
			or nameof(CanMoveThumbnailPresetUp)
			or nameof(CanMoveThumbnailPresetDown)
			or nameof(CanSetSelectedThumbnailPresetAsDefault)
			or nameof(DefaultDirectoryViewChips)
			or nameof(DefaultThisPcViewChips)
			or nameof(TreePathLinePreviewBrush)
			or nameof(TreeActivePathLineColorDisplayText)
			or nameof(TreeRecentIndicatorPreviewBrush)
			or nameof(RecentVisitedLocationCount)
			or nameof(HasRecentVisitedLocations)
			or nameof(ClearRecentVisitedButtonLabel);
	}

	private string ComputeSettingsFingerprint() {
		SettingsDialogResult normalized = BuildCurrentSnapshot() with {
			LastCategoryKey = string.Empty,
		};
		string hexState = TryParseBinaryHexPreviewBytes(BinaryHexPreviewBytesText, out int parsedHex)
			? parsedHex.ToString(CultureInfo.InvariantCulture)
			: "INVALID:" + (BinaryHexPreviewBytesText ?? string.Empty).Trim();
		StringBuilder rawThumbPresetState = new();
		foreach (ThumbnailSizePresetItemViewModel item in ThumbnailSizePresets) {
			_ = rawThumbPresetState
				.Append(item.Id).Append('=')
				.Append(item.Name).Append(':')
				.Append(item.WidthText).Append('x')
				.Append(item.HeightText).Append('#')
				.Append(item.ShortcutSlot).Append(';');
		}
		return JsonSerializer.Serialize(normalized)
			+ "|hex:" + hexState
			+ "|thumbPresets:" + rawThumbPresetState
			+ "|hideRows:" + CustomHideRules.Count.ToString(CultureInfo.InvariantCulture)
			+ "|aliasRows:" + PathAliases.Count.ToString(CultureInfo.InvariantCulture)
			+ "|iconRows:" + CustomIconRules.Count.ToString(CultureInfo.InvariantCulture);
	}

	public void CaptureSettingsBaseline() {
		baselineSettingsFingerprint = ComputeSettingsFingerprint();
		HasPendingChanges = false;
		applyDialogCommand.IsEnabled = false;
		ApplyCommand.RaiseCanExecuteChanged();
	}

	private void RefreshPendingChangesState() {
		if (suppressDirtyTracking || baselineSettingsFingerprint.Length == 0) {
			return;
		}
		string current = ComputeSettingsFingerprint();
		HasPendingChanges = !string.Equals(current, baselineSettingsFingerprint, StringComparison.Ordinal);
	}

	private void OnCancelClicked(DialogCommandResult result) {
		PersistDialogGeometryQuietly();
		result.CloseWindow = true;
		result.DialogResultFlag = false;
	}

	private void PersistDialogGeometryQuietly() {
		AppSettingsModel saved = AppSettingsService.Instance.Model;
		saved.LastSettingsCategoryKey = SelectedCategoryKey;
		if (hostWindow is not null && hostWindow.ActualWidth >= 700.0 && hostWindow.ActualHeight >= 450.0) {
			saved.SettingsWindowWidth = Math.Round(hostWindow.ActualWidth);
			saved.SettingsWindowHeight = Math.Round(hostWindow.ActualHeight);
		}
	}
}
