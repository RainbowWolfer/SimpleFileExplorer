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

}
