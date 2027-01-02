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
	private readonly List<ShortcutEntryViewModel> allShortcutEntries = [];
	private ShortcutEntryViewModel? recordingShortcutEntry;
	private ShortcutSlot recordingShortcutSlot;

	public ObservableCollection<ShortcutGroupViewModel> ShortcutGroups { get; } = [];

	public string ShortcutSearchText {
		get;
		set {
			if (SetProperty(ref field, value, nameof(ShortcutSearchText))) {
				RaisePropertyChanged(nameof(ShortcutSearchPlaceholderVisibility));
				RebuildVisibleShortcutGroups();
			}
		}
	} = string.Empty;

	public Visibility ShortcutSearchPlaceholderVisibility =>
		string.IsNullOrEmpty(ShortcutSearchText) ? Visibility.Visible : Visibility.Collapsed;

	public ShortcutFilterMode SelectedShortcutFilterMode {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SelectedShortcutFilterMode))) {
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
		get;
		private set {
			if (SetProperty(ref field, value, nameof(ShortcutValidationMessage))) {
				RaisePropertyChanged(nameof(ShortcutValidationVisibility));
			}
		}
	} = string.Empty;

	public Visibility ShortcutValidationVisibility =>
		string.IsNullOrEmpty(ShortcutValidationMessage) ? Visibility.Collapsed : Visibility.Visible;

	public bool IsRecordingShortcut => recordingShortcutEntry is not null;

	public int ShortcutConflictCount {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(ShortcutConflictCount))) {
				RaisePropertyChanged(nameof(ShortcutConflictBadgeVisibility));
			}
		}
	}

	public Visibility ShortcutConflictBadgeVisibility =>
		ShortcutConflictCount > 0 ? Visibility.Visible : Visibility.Collapsed;

	public int ModifiedShortcutCount { get; private set => SetProperty(ref field, value, nameof(ModifiedShortcutCount)); }

	public string ShortcutSummaryStatusText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(ShortcutSummaryStatusText)); } = string.Empty;

	public IDelegateCommand SetShortcutFilterAllCommand => field ??= new DelegateCommand(() => SelectedShortcutFilterMode = ShortcutFilterMode.All);
	public IDelegateCommand SetShortcutFilterModifiedCommand => field ??= new DelegateCommand(() => SelectedShortcutFilterMode = ShortcutFilterMode.Modified);
	public IDelegateCommand SetShortcutFilterConflictsCommand => field ??= new DelegateCommand(() => SelectedShortcutFilterMode = ShortcutFilterMode.Conflicts);
	public IDelegateCommand SetShortcutFilterUnboundCommand => field ??= new DelegateCommand(() => SelectedShortcutFilterMode = ShortcutFilterMode.Unbound);
	public IDelegateCommand ClearShortcutSearchCommand => field ??= new DelegateCommand(() => ShortcutSearchText = string.Empty);
	public IDelegateCommand ResetAllShortcutsCommand => field ??= new DelegateCommand(() => {
		if (ModifiedShortcutCount > 0
			&& !ConfirmHighCostActionIfInteractive(LocalizationManager.FormatText(AppStrings.Settings_SysVm_ConfirmResetShortcutsFormat, ModifiedShortcutCount))) {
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
					? AppStrings.Settings_SysVm_ConflictPrefix + string.Join("; ", peerLabels)
					: AppStrings.Settings_SysVm_ConflictFallback;
			} else {
				item.ConflictMessage = string.Empty;
			}
		}

		ModifiedShortcutCount = modifiedActions;
		ShortcutConflictCount = conflicts.Count;
		string conflictSuffix = conflictActions > 0
			? LocalizationManager.FormatText(AppStrings.Settings_SysVm_ShortcutsConflictSuffixFormat, conflictActions)
			: string.Empty;
		ShortcutSummaryStatusText = modifiedActions > 0
			? LocalizationManager.FormatText(AppStrings.Settings_SysVm_ShortcutsSummaryModFormat, allShortcutEntries.Count, modifiedActions, conflictSuffix)
			: LocalizationManager.FormatText(AppStrings.Settings_SysVm_ShortcutsSummaryFormat, allShortcutEntries.Count, conflictSuffix);
	}

	private static void AppendPeerTitles(List<string> target, ShortcutConflictInfo info, string selfId, string chordText) {
		List<string> names = [];
		for (int i = 0; i < info.ConflictingActionIds.Count; i++) {
			if (!string.Equals(info.ConflictingActionIds[i], selfId, StringComparison.Ordinal)) {
				names.Add($"\"{info.ConflictingActionTitles[i]}\"");
			}
		}
		if (names.Count > 0) {
			target.Add(LocalizationManager.FormatText(AppStrings.Settings_SysVm_ConflictWithFormat, chordText, string.Join(", ", names)));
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
			SettingChoiceItem<string> defaultChoice = new(string.Empty, AppStrings.Settings_SysVm_DefaultThemePalette);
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

	public string CopyAboutSummaryButtonText { get; private set => SetProperty(ref field, value ?? AppStrings.Settings_SysVm_CopyEnvInfo, nameof(CopyAboutSummaryButtonText)); } = AppStrings.Settings_SysVm_CopyEnvInfo;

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
			AppTheme.Dark => AppStrings.Settings_Choice_ThemeDark,
			AppTheme.Light => AppStrings.Settings_Choice_ThemeLight,
			_ => AppStrings.Settings_Choice_ThemeSystem,
		};
		string densityText = editingUiSpacing.Preset switch {
			UiDensityPreset.UltraCompact => AppStrings.Settings_SysVm_DensityUltraShort,
			UiDensityPreset.Standard => AppStrings.Settings_Density_Standard,
			UiDensityPreset.TouchSpacious => AppStrings.Settings_Density_TouchSpacious,
			UiDensityPreset.Custom => AppStrings.Settings_SysVm_DensityCustomShort,
			_ => AppStrings.Settings_Density_Compact,
		};
		string ntfsState = IsNtfsDaemonConnected
			? (IsConnectedToNtfsWindowsService ? AppStrings.Settings_SysVm_NtfsWinSvcConnected : AppStrings.Settings_SysVm_NtfsPortableConnected)
			: (EnableNtfsMftIndex ? AppStrings.Settings_SysVm_NtfsEnabled : AppStrings.Settings_SysVm_NtfsDisabled);
		string privilegeText = IsCurrentProcessElevated() ? AppStrings.Settings_SysVm_PrivilegeAdmin : AppStrings.Settings_SysVm_PrivilegeStandard;
		int dpiPercent = ResolveCurrentDpiPercent();

		AboutEnvironmentItems.Clear();
		AboutEnvironmentItems.Add(new AboutEnvironmentItem(AppStrings.Settings_About_KeyFullVersion, AboutInformationalVersion));
		AboutEnvironmentItems.Add(new AboutEnvironmentItem(AppStrings.Settings_About_KeyAssemblyBuild, $"{AboutFileVersion} ({AppConfig.BuildMode})"));
		AboutEnvironmentItems.Add(new AboutEnvironmentItem(AppStrings.Settings_About_KeyDotNet, RuntimeInformation.FrameworkDescription.Trim()));
		AboutEnvironmentItems.Add(new AboutEnvironmentItem(AppStrings.Settings_About_KeyArch, LocalizationManager.FormatText(AppStrings.Settings_About_ValArchFormat, RuntimeInformation.ProcessArchitecture, RuntimeInformation.OSArchitecture)));
		AboutEnvironmentItems.Add(new AboutEnvironmentItem(AppStrings.Settings_About_KeyOs, FormatWindowsOsSummary()));
		AboutEnvironmentItems.Add(new AboutEnvironmentItem(AppStrings.Settings_About_KeyPrivilegeDpi, $"{privilegeText}, {dpiPercent}% DPI"));
		AboutEnvironmentItems.Add(new AboutEnvironmentItem(AppStrings.Settings_About_KeyThemeDensity, $"{themeText}, {SelectedFontSize} px, {densityText}"));
		AboutEnvironmentItems.Add(new AboutEnvironmentItem(AppStrings.Settings_About_KeyIndexLog, LocalizationManager.FormatText(AppStrings.Settings_About_ValIndexLogFormat, ntfsState, SelectedLogVerbosity)));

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
			AboutPathItems.Add(new AboutPathItemViewModel(AppStrings.Settings_About_PathExe, exePath, isFileTarget: true));
			AboutPathItems.Add(new AboutPathItemViewModel(AppStrings.Settings_About_PathConfigFile, FolderConfig.AppSettingsFilePath, isFileTarget: true));
			AboutPathItems.Add(new AboutPathItemViewModel(AppStrings.Settings_About_PathDataDir, FolderConfig.DataFolder, isFileTarget: false));
			AboutPathItems.Add(new AboutPathItemViewModel(AppStrings.Settings_About_PathLogDir, FolderConfig.LoggingFolder, isFileTarget: false));
			AboutPathItems.Add(new AboutPathItemViewModel(AppStrings.Settings_About_PathThumbCache, thumbDir, isFileTarget: false));
			AboutPathItems.Add(new AboutPathItemViewModel(AppStrings.Settings_About_PathTemplates, FolderConfig.TemplatesFolder, isFileTarget: false));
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
			CopyAboutSummaryButtonText = AppStrings.Settings_Item_Copied;
			aboutCopyFeedbackTimer?.Stop();
			aboutCopyFeedbackTimer = new DispatcherTimer {
				Interval = TimeSpan.FromMilliseconds(1400),
			};
			aboutCopyFeedbackTimer.Tick += (_, _) => {
				aboutCopyFeedbackTimer?.Stop();
				CopyAboutSummaryButtonText = AppStrings.Settings_SysVm_CopyEnvInfo;
			};
			aboutCopyFeedbackTimer.Start();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	// ==================== 日志与诊断绑定属性及命令 ====================

	public IReadOnlyList<SettingChoiceItem<AppLogVerbosity>> LogVerbosityChoices => BuiltInLogVerbosityOptions;

	public IReadOnlyList<SettingChoiceItem<int>> LogRetentionChoices => BuiltInLogRetentionOptions;

	public ObservableCollection<LogCategoryToggleItemViewModel> LogCategoryItems { get; } = [
		new LogCategoryToggleItemViewModel(AppLogCategory.Lifecycle, AppStrings.Settings_LogCat_Lifecycle),
		new LogCategoryToggleItemViewModel(AppLogCategory.Navigation, AppStrings.Settings_LogCat_Navigation),
		new LogCategoryToggleItemViewModel(AppLogCategory.FileSystem, AppStrings.Settings_LogCat_FileSystem),
		new LogCategoryToggleItemViewModel(AppLogCategory.FileOps, AppStrings.Settings_LogCat_FileOps),
		new LogCategoryToggleItemViewModel(AppLogCategory.Archive, AppStrings.Settings_LogCat_Archive),
		new LogCategoryToggleItemViewModel(AppLogCategory.Preview, AppStrings.Settings_LogCat_Preview),
		new LogCategoryToggleItemViewModel(AppLogCategory.NtfsAndMeta, AppStrings.Settings_LogCat_NtfsAndMeta),
		new LogCategoryToggleItemViewModel(AppLogCategory.UiAndInput, AppStrings.Settings_LogCat_UiAndInput),
	];

	public AppLogVerbosity SelectedLogVerbosity {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SelectedLogVerbosity))) {
				RaisePropertyChanged(nameof(IsLogOutputEnabled));
			}
		}
	}

	public bool IsLogOutputEnabled => SelectedLogVerbosity != AppLogVerbosity.Off;

	public int SelectedLogRetentionDays { get; set => SetProperty(ref field, value, nameof(SelectedLogRetentionDays)); }

	public string LogDiskStatsText { get; private set => SetProperty(ref field, value ?? AppStrings.Settings_Log_StatsZero, nameof(LogDiskStatsText)); } = AppStrings.Settings_Log_StatsZero;

	public bool HasAnyLogsToClear {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(HasAnyLogsToClear))) {
				ClearAllLogsCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public bool HasRecentLogEntries {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(HasRecentLogEntries))) {
				CopyLogPreviewCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public string RecentLogHeaderText { get; private set => SetProperty(ref field, value ?? AppStrings.Settings_Log_RecentHeader, nameof(RecentLogHeaderText)); } = AppStrings.Settings_Log_RecentHeader;

	public string RecentLogPreviewText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(RecentLogPreviewText)); } = string.Empty;

	public string CopyLogButtonText { get; private set => SetProperty(ref field, value ?? AppStrings.Settings_Log_CopyLog, nameof(CopyLogButtonText)); } = AppStrings.Settings_Log_CopyLog;

	public bool IsExportingDiagnostics {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(IsExportingDiagnostics))) {
				RaisePropertyChanged(nameof(CanExportDiagnosticsZip));
				RaisePropertyChanged(nameof(ExportDiagnosticsButtonText));
				ExportDiagnosticsZipCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public bool CanExportDiagnosticsZip => !IsExportingDiagnostics;

	public string ExportDiagnosticsButtonText => IsExportingDiagnostics ? AppStrings.Settings_Log_Exporting : AppStrings.Settings_Log_ExportDiagnostics;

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
		RecentLogHeaderText = recent.Count > 0 ? LocalizationManager.FormatText(AppStrings.Settings_Log_RecentHeaderCountFormat, recent.Count) : AppStrings.Settings_Log_RecentHeader;
		RecentLogPreviewText = recent.Count > 0
			? AppLogService.Instance.FormatRecentEntriesText(AppLogService.RingBufferCapacity)
			: AppStrings.Settings_Log_NoEntries;
		CopyLogButtonText = AppStrings.Settings_Log_CopyLog;

		AppLogDiskStats stats = AppLogService.Instance.QueryDiskStats();
		int totalFiles = stats.LogFileCount + stats.DebugDumpCount;
		LogDiskStatsText = totalFiles > 0
			? LocalizationManager.FormatText(AppStrings.Settings_Log_DiskStatsFormat, stats.LogFileCount, stats.DebugDumpCount, FileFormatHelper.FormatSize(stats.TotalBytes))
			: AppStrings.Settings_Log_NoDiskFiles;
		HasAnyLogsToClear = totalFiles > 0 || recent.Count > 0;
	}

	private void CopyRecentLogToClipboard() {
		string raw = AppLogService.Instance.FormatRecentEntriesText(AppLogService.RingBufferCapacity);
		if (string.IsNullOrEmpty(raw)) {
			return;
		}
		try {
			Clipboard.SetDataObject(raw, true);
			CopyLogButtonText = AppStrings.Settings_Item_Copied;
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
			AppLogger.Error(AppLogCategory.FileOps, "OpenLogDirectory", ex, "Failed to open log directory");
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
			AppLogger.Error(AppLogCategory.FileOps, "OpenConfigDirectory", ex, "Failed to open config directory");
		}
	}

	private async Task ExportDiagnosticsZipAsync() {
		if (IsExportingDiagnostics) {
			return;
		}

		SaveFileDialog dialog = new() {
			Title = AppStrings.Settings_Log_ExportDialogTitle,
			Filter = AppStrings.Settings_Log_ZipFilter,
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
			? LocalizationManager.FormatText(AppStrings.Settings_Log_ClearDetailDiskFormat, stats.LogFileCount, stats.DebugDumpCount, FileFormatHelper.FormatSize(stats.TotalBytes))
			: AppStrings.Settings_Log_ClearDetailMem;

		if (!ConfirmHighCostActionIfInteractive(LocalizationManager.FormatText(AppStrings.Settings_Log_ConfirmClearFormat, detail))) {
			return;
		}

		AppLogService.Instance.ClearAllLogs();
		AppLogger.Info(AppLogCategory.Lifecycle, "Historical logs and exception snapshots cleared by user");
		RefreshLogPreviewAndStats();
	}

	// ==================== M12 NTFS 秒级索引配置与实时守护状态 ====================

	public bool EnableNtfsMftIndex { get; set => SetProperty(ref field, value, nameof(EnableNtfsMftIndex)); }

	public bool AutoLaunchNtfsIndexerOnStartup { get; set => SetProperty(ref field, value, nameof(AutoLaunchNtfsIndexerOnStartup)); }

	public bool KeepNtfsIndexerResident { get; set => SetProperty(ref field, value, nameof(KeepNtfsIndexerResident)); }

	public bool IsNtfsDaemonConnected {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(IsNtfsDaemonConnected))) {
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
		get;
		private set {
			if (SetProperty(ref field, value, nameof(IsConnectedToNtfsWindowsService))) {
				RaisePropertyChanged(nameof(StopNtfsDaemonButtonLabel));
			}
		}
	}

	public bool IsNtfsWindowsServiceInstalled {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(IsNtfsWindowsServiceInstalled))) {
				RaisePropertyChanged(nameof(InstallNtfsServiceButtonLabel));
				RaisePropertyChanged(nameof(CanUninstallNtfsWindowsService));
				UninstallNtfsWindowsServiceCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public bool IsNtfsWindowsServiceRunning { get; private set => SetProperty(ref field, value, nameof(IsNtfsWindowsServiceRunning)); }

	public string NtfsWindowsServiceStatusText { get; private set => SetProperty(ref field, value ?? AppStrings.Settings_Ntfs_NotInstalled, nameof(NtfsWindowsServiceStatusText)); } = AppStrings.Settings_Ntfs_NotInstalled;

	public string NtfsWindowsServicePidText {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(NtfsWindowsServicePidText))) {
				RaisePropertyChanged(nameof(NtfsWindowsServicePidVisibility));
			}
		}
	} = string.Empty;

	public Visibility NtfsWindowsServicePidVisibility =>
		string.IsNullOrEmpty(NtfsWindowsServicePidText) ? Visibility.Collapsed : Visibility.Visible;

	public string? NtfsWindowsServiceTooltip { get; private set => SetProperty(ref field, value, nameof(NtfsWindowsServiceTooltip)); }

	public string NtfsDaemonPidText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(NtfsDaemonPidText)); } = string.Empty;

	public string NtfsDaemonVolumesText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(NtfsDaemonVolumesText)); } = string.Empty;

	public string NtfsDaemonMemoryText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(NtfsDaemonMemoryText)); } = string.Empty;

	public Visibility NtfsDaemonMetricsVisibility =>
		IsNtfsDaemonConnected ? Visibility.Visible : Visibility.Collapsed;

	public string InstallNtfsServiceButtonLabel =>
		IsNtfsWindowsServiceInstalled ? AppStrings.Settings_Ntfs_UpdateStartService : AppStrings.Settings_Ntfs_InstallWinService;

	public string StopNtfsDaemonButtonLabel =>
		IsConnectedToNtfsWindowsService ? AppStrings.Settings_Ntfs_StopWinService : AppStrings.Settings_Ntfs_StopDaemon;

	public bool IsNtfsOperationBusy {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(IsNtfsOperationBusy))) {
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

	public string NtfsDaemonStatusText { get; private set => SetProperty(ref field, value ?? AppStrings.Settings_Ntfs_NotRunning, nameof(NtfsDaemonStatusText)); } = AppStrings.Settings_Ntfs_NotRunning;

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
		NtfsWindowsServiceStatusText = AppStrings.Settings_Ntfs_InstallingService;
		try {
			EnableNtfsMftIndex = true;
			AppSettingsService.Instance.Model.EnableNtfsMftIndex = true;
			bool ok = await NtfsIndexClientService.Instance.InstallAndStartWindowsServiceAsync();
			await QueryAndPopulateNtfsStatusAsync();
			if (!ok && !IsNtfsWindowsServiceInstalled) {
				NtfsWindowsServiceStatusText = AppStrings.Settings_Ntfs_InstallIncomplete;
			}
		} finally {
			IsNtfsOperationBusy = false;
		}
	}

	private async Task UninstallNtfsWindowsServiceCoreAsync() {
		if (IsNtfsOperationBusy || !IsNtfsWindowsServiceInstalled) {
			return;
		}
		if (!ConfirmHighCostActionIfInteractive(AppStrings.Settings_Ntfs_ConfirmUninstall)) {
			return;
		}
		IsNtfsOperationBusy = true;
		NtfsWindowsServiceStatusText = AppStrings.Settings_Ntfs_UninstallingService;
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
			? AppStrings.Settings_Ntfs_StartingWinService
			: AppStrings.Settings_Ntfs_StartingPortable;
		try {
			EnableNtfsMftIndex = true;
			AppSettingsService.Instance.Model.EnableNtfsMftIndex = true;
			AppSettingsService.Instance.Model.KeepNtfsIndexerResident = KeepNtfsIndexerResident;
			bool ok = await NtfsIndexClientService.Instance.StartOrConnectDaemonAsync(allowUacPrompt: true);
			await QueryAndPopulateNtfsStatusAsync();
			if (!ok && !IsNtfsDaemonConnected) {
				NtfsDaemonStatusText = AppStrings.Settings_Ntfs_DaemonNotStarted;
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
			&& !ConfirmHighCostActionIfInteractive(AppStrings.Settings_Ntfs_ConfirmStopService)) {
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
		NtfsDaemonStatusText = AppStrings.Settings_Ntfs_RescanningMft;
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
			NtfsWindowsServiceStatusText = AppStrings.Settings_Ntfs_NotInstalled;
			NtfsWindowsServicePidText = string.Empty;
			NtfsWindowsServiceTooltip = null;
			return;
		}

		NtfsWindowsServiceStatusText = info.State switch {
			NtfsWindowsServiceState.Running => AppStrings.Settings_Ntfs_StateRunning,
			NtfsWindowsServiceState.StartPending => AppStrings.Settings_Ntfs_StateStarting,
			NtfsWindowsServiceState.StopPending => AppStrings.Settings_Ntfs_StateStopping,
			NtfsWindowsServiceState.Stopped => AppStrings.Settings_Ntfs_StateStopped,
			_ => AppStrings.Settings_Ntfs_StateUnknown,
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
			NtfsDaemonStatusText = AppStrings.Settings_Ntfs_Disconnected;
			NtfsDaemonPidText = string.Empty;
			NtfsDaemonVolumesText = string.Empty;
			NtfsDaemonMemoryText = string.Empty;
			RaisePropertyChanged(nameof(NtfsDaemonMetricsVisibility));
			RaisePropertyChanged(nameof(NtfsEmptyVolumesVisibility));
			return;
		}

		IsNtfsDaemonConnected = true;
		IsConnectedToNtfsWindowsService = snap.IsWindowsService;
		NtfsDaemonStatusText = snap.IsWindowsService ? AppStrings.Settings_Ntfs_ModeWinService : AppStrings.Settings_Ntfs_ModePortable;
		NtfsDaemonPidText = $"PID {snap.DaemonPid}";
		NtfsDaemonVolumesText = LocalizationManager.FormatText(AppStrings.Settings_Ntfs_VolumesReadyFormat, snap.ReadyVolumeCount, snap.Volumes.Count);
		NtfsDaemonMemoryText = LocalizationManager.FormatText(AppStrings.Settings_Ntfs_MemoryFormat, FileFormatHelper.FormatSize(snap.MemoryWorkingSetBytes));
		RaisePropertyChanged(nameof(NtfsDaemonMetricsVisibility));

		foreach (NtfsVolumeStatusItem v in snap.Volumes) {
			NtfsVolumes.Add(new NtfsVolumeRowViewModel {
				DriveRoot = v.DriveRoot,
				StatusText = v.IsReady ? AppStrings.Settings_Ntfs_VolumeReady : v.StatusDetail,
				FileCountText = $"{v.FileCount:N0}",
				DirectoryCountText = $"{v.DirectoryCount:N0}",
				ScanDurationText = $"{v.InitialScanMilliseconds:F0} ms",
				UsnStateText = v.IsUsnJournalActive ? AppStrings.Settings_Ntfs_UsnLive : AppStrings.Settings_Ntfs_StaticSnapshot,
				IsReady = v.IsReady,
			});
		}
		RaisePropertyChanged(nameof(NtfsEmptyVolumesVisibility));
	}

}
