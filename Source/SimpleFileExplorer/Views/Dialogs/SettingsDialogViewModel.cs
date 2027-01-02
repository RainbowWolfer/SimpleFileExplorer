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

internal sealed partial class SettingsDialogViewModel : DialogViewModel<SettingsDialogParameter> {
	private static IReadOnlyList<SettingChoiceItem<AppTheme>> BuiltInThemeOptions => [
		new SettingChoiceItem<AppTheme>(AppTheme.Dark, AppStrings.Settings_Choice_ThemeDark),
		new SettingChoiceItem<AppTheme>(AppTheme.Light, AppStrings.Settings_Choice_ThemeLight),
		new SettingChoiceItem<AppTheme>(AppTheme.System, AppStrings.Settings_Choice_ThemeSystem),
	];

	private static IReadOnlyList<SettingChoiceItem<FileIconStyleMode>> BuiltInIconStyleModeOptions => [
		new SettingChoiceItem<FileIconStyleMode>(FileIconStyleMode.SystemNative, AppStrings.Settings_Choice_IconNative),
		new SettingChoiceItem<FileIconStyleMode>(FileIconStyleMode.Hybrid, AppStrings.Settings_Choice_IconHybrid),
		new SettingChoiceItem<FileIconStyleMode>(FileIconStyleMode.MinimalVector, AppStrings.Settings_Choice_IconMinimal),
	];

	private static IReadOnlyList<SettingChoiceItem<TreeRecentIndicatorStyle>> BuiltInTreeRecentIndicatorStyleOptions => [
		new SettingChoiceItem<TreeRecentIndicatorStyle>(TreeRecentIndicatorStyle.EdgeDots, AppStrings.Settings_Choice_RecentDots),
		new SettingChoiceItem<TreeRecentIndicatorStyle>(TreeRecentIndicatorStyle.DotsWithLeaderLine, AppStrings.Settings_Choice_RecentDotsLine),
	];

	private static IReadOnlyList<SettingChoiceItem<int>> BuiltInRecentVisitedMaxCountOptions => [
		new SettingChoiceItem<int>(10, LocalizationManager.FormatText(AppStrings.Settings_Choice_ItemsCountFormat, 10)),
		new SettingChoiceItem<int>(20, LocalizationManager.FormatText(AppStrings.Settings_Choice_ItemsCountFormat, 20)),
		new SettingChoiceItem<int>(30, LocalizationManager.FormatText(AppStrings.Settings_Choice_ItemsCountFormat, 30)),
		new SettingChoiceItem<int>(50, LocalizationManager.FormatText(AppStrings.Settings_Choice_ItemsCountFormat, 50)),
	];

	private static IReadOnlyList<SettingChoiceItem<int>> BuiltInFontSizeOptions => [
		new SettingChoiceItem<int>(12, AppStrings.Settings_Choice_Font12),
		new SettingChoiceItem<int>(14, AppStrings.Settings_Choice_Font14),
		new SettingChoiceItem<int>(16, AppStrings.Settings_Choice_Font16),
		new SettingChoiceItem<int>(18, "18 px"),
		new SettingChoiceItem<int>(20, "20 px"),
		new SettingChoiceItem<int>(24, "24 px"),
	];

	private static IReadOnlyList<SettingChoiceItem<AppLogVerbosity>> BuiltInLogVerbosityOptions => [
		new SettingChoiceItem<AppLogVerbosity>(AppLogVerbosity.Off, AppStrings.Settings_Choice_LogOff),
		new SettingChoiceItem<AppLogVerbosity>(AppLogVerbosity.WarnAndError, AppStrings.Settings_Choice_LogWarnError),
		new SettingChoiceItem<AppLogVerbosity>(AppLogVerbosity.Info, AppStrings.Settings_Choice_LogInfo),
		new SettingChoiceItem<AppLogVerbosity>(AppLogVerbosity.Debug, AppStrings.Settings_Choice_LogDebug),
		new SettingChoiceItem<AppLogVerbosity>(AppLogVerbosity.Trace, AppStrings.Settings_Choice_LogTrace),
	];

	private static IReadOnlyList<SettingChoiceItem<int>> BuiltInLogRetentionOptions => [
		new SettingChoiceItem<int>(7, LocalizationManager.FormatText(AppStrings.Settings_Choice_DaysFormat, 7)),
		new SettingChoiceItem<int>(14, LocalizationManager.FormatText(AppStrings.Settings_Choice_DaysFormat, 14)),
		new SettingChoiceItem<int>(30, LocalizationManager.FormatText(AppStrings.Settings_Choice_DaysFormat, 30)),
		new SettingChoiceItem<int>(90, LocalizationManager.FormatText(AppStrings.Settings_Choice_DaysFormat, 90)),
	];

	private static IReadOnlyList<SettingChoiceItem<TerminalKind>> BuiltInTerminalOptions => [
		new SettingChoiceItem<TerminalKind>(TerminalKind.WindowsTerminal, "Windows Terminal"),
		new SettingChoiceItem<TerminalKind>(TerminalKind.PowerShell, "Windows PowerShell"),
		new SettingChoiceItem<TerminalKind>(TerminalKind.CommandPrompt, AppStrings.Settings_Choice_CmdPrompt),
	];

	private static IReadOnlyList<SettingChoiceItem<PreviewPaneDockPosition>> BuiltInPreviewPaneDockOptions => [
		new SettingChoiceItem<PreviewPaneDockPosition>(PreviewPaneDockPosition.Right, AppStrings.Settings_Choice_DockRight),
		new SettingChoiceItem<PreviewPaneDockPosition>(PreviewPaneDockPosition.Bottom, AppStrings.Settings_Choice_DockBottom),
	];

	private static IReadOnlyList<SettingChoiceItem<NonGitDockBehavior>> BuiltInNonGitDockBehaviorOptions => [
		new SettingChoiceItem<NonGitDockBehavior>(NonGitDockBehavior.AutoHideAndRestore, AppStrings.Settings_Choice_NonGitAutoHide),
		new SettingChoiceItem<NonGitDockBehavior>(NonGitDockBehavior.AlwaysShowWithInit, AppStrings.Settings_Choice_NonGitAlwaysShow),
	];

	private static IReadOnlyList<SettingChoiceItem<FileCompareMode>> BuiltInCompareModeOptions => [
		new SettingChoiceItem<FileCompareMode>(FileCompareMode.BuiltIn, AppStrings.Settings_Choice_CompareBuiltIn),
		new SettingChoiceItem<FileCompareMode>(FileCompareMode.ExternalTool, AppStrings.Settings_Choice_CompareExternal),
	];

	private static IReadOnlyList<SettingChoiceItem<ColumnClickSortOrderMode>> BuiltInColumnClickSortOrderOptions => [
		new SettingChoiceItem<ColumnClickSortOrderMode>(ColumnClickSortOrderMode.SmartByColumn, AppStrings.Settings_Choice_SortSmart),
		new SettingChoiceItem<ColumnClickSortOrderMode>(ColumnClickSortOrderMode.DescendingFirst, AppStrings.Settings_Choice_SortDescFirst),
		new SettingChoiceItem<ColumnClickSortOrderMode>(ColumnClickSortOrderMode.AscendingFirst, AppStrings.Settings_Choice_SortAscFirst),
	];

	private static IReadOnlyList<SettingChoiceItem<DetailsGridLinesMode>> BuiltInDetailsGridLinesOptions => [
		new SettingChoiceItem<DetailsGridLinesMode>(DetailsGridLinesMode.None, AppStrings.Settings_Choice_GridNone),
		new SettingChoiceItem<DetailsGridLinesMode>(DetailsGridLinesMode.Vertical, AppStrings.Settings_Choice_GridVertical),
		new SettingChoiceItem<DetailsGridLinesMode>(DetailsGridLinesMode.Horizontal, AppStrings.Settings_Choice_GridHorizontal),
		new SettingChoiceItem<DetailsGridLinesMode>(DetailsGridLinesMode.Both, AppStrings.Settings_Choice_GridBoth),
	];

	private static IReadOnlyList<SettingChoiceItem<ExternalCompareToolPreset>> BuiltInExternalCompareToolOptions => [
		new SettingChoiceItem<ExternalCompareToolPreset>(ExternalCompareToolPreset.AutoDetect, AppStrings.Settings_Choice_AutoDetect),
		new SettingChoiceItem<ExternalCompareToolPreset>(ExternalCompareToolPreset.VsCode, "Visual Studio Code"),
		new SettingChoiceItem<ExternalCompareToolPreset>(ExternalCompareToolPreset.WinMerge, "WinMerge"),
		new SettingChoiceItem<ExternalCompareToolPreset>(ExternalCompareToolPreset.BeyondCompare, "Beyond Compare"),
		new SettingChoiceItem<ExternalCompareToolPreset>(ExternalCompareToolPreset.Custom, AppStrings.Settings_Choice_CustomProgram),
	];

	private static IReadOnlyList<SettingChoiceItem<FileSizeUnitMode>> BuiltInSizeUnitOptions => [
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.KbCeiling, AppStrings.Settings_Choice_SizeKbCeiling),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.Dynamic, AppStrings.Settings_Choice_SizeDynamic),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.DynamicRounded, AppStrings.Settings_Choice_SizeDynamicRounded),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.BytesFormatted, AppStrings.Settings_Choice_SizeBytes),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.RawBytes, AppStrings.Settings_Choice_SizeRawBytes),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.FixedKb, AppStrings.Settings_Choice_SizeFixedKb),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.FixedMb, AppStrings.Settings_Choice_SizeFixedMb),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.FixedGb, AppStrings.Settings_Choice_SizeFixedGb),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.FixedTb, AppStrings.Settings_Choice_SizeFixedTb),
	];

	private static IReadOnlyList<SettingChoiceItem<SizeGraphicStyle>> BuiltInSizeGraphicOptions => [
		new SettingChoiceItem<SizeGraphicStyle>(SizeGraphicStyle.MagnitudeBlocks, AppStrings.Settings_Choice_GraphicBlocks),
		new SettingChoiceItem<SizeGraphicStyle>(SizeGraphicStyle.RelativeBar, AppStrings.Settings_Choice_GraphicBar),
		new SettingChoiceItem<SizeGraphicStyle>(SizeGraphicStyle.None, AppStrings.Settings_Choice_GraphicNone),
	];

	private static IReadOnlyList<SettingChoiceItem<ThumbnailStretchMode>> BuiltInThumbnailStretchOptions => [
		new SettingChoiceItem<ThumbnailStretchMode>(ThumbnailStretchMode.UniformToFill, AppStrings.Settings_Choice_StretchFillCrop),
		new SettingChoiceItem<ThumbnailStretchMode>(ThumbnailStretchMode.Uniform, AppStrings.Settings_Choice_StretchUniform),
		new SettingChoiceItem<ThumbnailStretchMode>(ThumbnailStretchMode.Fill, AppStrings.Settings_Choice_StretchFill),
		new SettingChoiceItem<ThumbnailStretchMode>(ThumbnailStretchMode.ScaleDown, AppStrings.Settings_Choice_StretchScaleDown),
	];

	private static IReadOnlyList<SettingChoiceItem<WaterfallOrientation>> BuiltInWaterfallOrientationOptions => [
		new SettingChoiceItem<WaterfallOrientation>(WaterfallOrientation.Horizontal, AppStrings.Settings_Choice_WaterfallHorizontal),
		new SettingChoiceItem<WaterfallOrientation>(WaterfallOrientation.Vertical, AppStrings.Settings_Choice_WaterfallVertical),
	];

	private static IReadOnlyList<SettingChoiceItem<WaterfallLabelMode>> BuiltInWaterfallLabelModeOptions => [
		new SettingChoiceItem<WaterfallLabelMode>(WaterfallLabelMode.HoverOverlay, AppStrings.Settings_Choice_WaterfallHover),
		new SettingChoiceItem<WaterfallLabelMode>(WaterfallLabelMode.AlwaysBottom, AppStrings.Settings_Choice_WaterfallAlwaysBottom),
	];

	private static IReadOnlyList<SettingChoiceItem<int>> BuiltInWaterfallBaseSizeOptions => [
		new SettingChoiceItem<int>(120, AppStrings.Settings_Choice_Wf120),
		new SettingChoiceItem<int>(160, AppStrings.Settings_Choice_Wf160),
		new SettingChoiceItem<int>(200, AppStrings.Settings_Choice_Wf200),
		new SettingChoiceItem<int>(260, AppStrings.Settings_Choice_Wf260),
		new SettingChoiceItem<int>(320, AppStrings.Settings_Choice_Wf320),
		new SettingChoiceItem<int>(380, AppStrings.Settings_Choice_Wf380),
	];

	private static IReadOnlyList<SettingChoiceItem<WaterfallMediaPlaybackMode>> BuiltInWaterfallPlaybackModeOptions => [
		new SettingChoiceItem<WaterfallMediaPlaybackMode>(WaterfallMediaPlaybackMode.AutoPlayVisible, AppStrings.Settings_Choice_MediaAutoPlay),
		new SettingChoiceItem<WaterfallMediaPlaybackMode>(WaterfallMediaPlaybackMode.Hover, AppStrings.Settings_Choice_MediaHover),
		new SettingChoiceItem<WaterfallMediaPlaybackMode>(WaterfallMediaPlaybackMode.Off, AppStrings.Settings_Choice_Off),
	];

	private static IReadOnlyList<SettingChoiceItem<SearchTargetKind>> BuiltInHideTargetKindOptions => [
		new SettingChoiceItem<SearchTargetKind>(SearchTargetKind.All, AppStrings.Settings_Keys_FilterAll),
		new SettingChoiceItem<SearchTargetKind>(SearchTargetKind.FilesOnly, AppStrings.Settings_Item_FilesOnly),
		new SettingChoiceItem<SearchTargetKind>(SearchTargetKind.DirectoriesOnly, AppStrings.Settings_Choice_DirsOnly),
	];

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

	public IReadOnlyList<SettingChoiceItem<string>> LanguageOptions { get; private set; } = BuildLanguageOptions();

	public string SelectedLanguageCode {
		get;
		set {
			string normalized = LocalizationManager.NormalizeCodeOrDefault(value);
			if (SetProperty(ref field, normalized, nameof(SelectedLanguageCode))) {
				RaisePropertyChanged(nameof(LanguageRestartPromptVisibility));
			}
		}
	} = LocalizationManager.DefaultLanguageCode;

	public Visibility LanguageRestartPromptVisibility =>
		LocalizationManager.RequiresRestartForCode(SelectedLanguageCode)
			? Visibility.Visible
			: Visibility.Collapsed;

	public IDelegateCommand OpenLanguagesFolderCommand => field ??= new DelegateCommand(OpenCustomLanguagesFolder);

	public IDelegateCommand RestartForLanguageCommand => field ??= new DelegateCommand(SaveAndRestartForLanguage);

	private static IReadOnlyList<SettingChoiceItem<string>> BuildLanguageOptions() {
		IReadOnlyList<LanguagePackInfo> packs = LocalizationManager.DiscoverAvailableLanguages(
			appBaseDirectory: AppDomain.CurrentDomain.BaseDirectory,
			userDataDirectory: FolderConfig.LocalAppFolder
		);
		List<SettingChoiceItem<string>> list = new(packs.Count + 1) {
			new SettingChoiceItem<string>(LocalizationManager.SystemLanguageCode, AppStrings.Settings_Language_FollowSystem),
		};
		foreach (LanguagePackInfo pack in packs) {
			list.Add(new SettingChoiceItem<string>(pack.Code, pack.DisplayLabel));
		}
		return list;
	}

	private void OpenCustomLanguagesFolder() {
		try {
			string userLangDir = Path.Combine(FolderConfig.LocalAppFolder, LocalizationManager.LanguagesFolderName);
			_ = Directory.CreateDirectory(userLangDir);
			_ = ShellIntegrationService.Instance.RevealInSystemExplorer(userLangDir, selectTarget: false);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private void SaveAndRestartForLanguage() {
		if (!EnsureValidInputsBeforeCommit()) {
			return;
		}
		PersistDialogGeometryQuietly();
		editingDefaultDirectoryView.ListFontSize = SelectedFontSize;
		editingDefaultDirectoryView.ThumbnailCardSize = selectedDefaultThumbnailWidth;
		editingDefaultDirectoryView.ThumbnailCardHeight = selectedDefaultThumbnailHeight;
		editingDefaultDirectoryView.WaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(SelectedWaterfallBaseSize);
		AppSettingsModel snapshot = BuildCurrentSnapshot();
		Parameter?.ApplyCallback?.Invoke(snapshot);
		AppSettingsService.Instance.SaveSettings();
		if (hostWindow is not null) {
			hostWindow.Close();
		}
		(Application.Current as App)?.RestartPreservingSession();
	}

	public IReadOnlyList<SettingChoiceItem<int>> FontSizeOptions => BuiltInFontSizeOptions;

	public IReadOnlyList<SettingChoiceItem<TerminalKind>> TerminalOptions => BuiltInTerminalOptions;

	public IReadOnlyList<SettingChoiceItem<PreviewPaneDockPosition>> PreviewPaneDockPositionChoices => BuiltInPreviewPaneDockOptions;

	public PreviewPaneDockPosition SelectedPreviewPaneDockPosition { get; set => SetProperty(ref field, value, nameof(SelectedPreviewPaneDockPosition)); }

	public IReadOnlyList<SettingChoiceItem<NonGitDockBehavior>> NonGitDockBehaviorChoices => BuiltInNonGitDockBehaviorOptions;

	public NonGitDockBehavior SelectedNonGitDockBehavior { get; set => SetProperty(ref field, value, nameof(SelectedNonGitDockBehavior)); }

	public string BinaryHexPreviewBytesText {
		get;
		set {
			if (SetProperty(ref field, value, nameof(BinaryHexPreviewBytesText))) {
				RaisePropertyChanged(nameof(BinaryHexBytesValidationError));
				RaisePropertyChanged(nameof(BinaryHexBytesValidationVisibility));
			}
		}
	} = FilePreviewService.DefaultBinaryHexPreviewBytes.ToString(CultureInfo.InvariantCulture);

	public string BinaryHexBytesValidationError =>
		TryParseBinaryHexPreviewBytes(BinaryHexPreviewBytesText, out _)
			? string.Empty
			: LocalizationManager.FormatText(AppStrings.Settings_Vm_HexRangeErrorFormat, FilePreviewService.MinBinaryHexPreviewBytes, FilePreviewService.MaxBinaryHexPreviewStepBytes.ToString("N0"));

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

	public ObservableCollection<ContextMenuItemPlacementViewModel> ContextMenuItems { get; } = [];

	public ObservableCollection<ContextMenuGroupViewModel> ContextMenuGroups { get; } = [];

	public IDelegateCommand ApplyContextMenuCompactPresetCommand => field ??= new DelegateCommand(() => {
		foreach (ContextMenuItemPlacementViewModel item in ContextMenuItems) {
			item.Placement = item.DefaultPlacement;
		}
	});

	public IDelegateCommand ApplyContextMenuExpandedPresetCommand => field ??= new DelegateCommand(() => {
		foreach (ContextMenuItemPlacementViewModel item in ContextMenuItems) {
			item.Placement = ContextMenuItemPlacement.TopLevel;
		}
	});

	public ObservableCollection<CustomHideRuleItemViewModel> CustomHideRules { get; } = [];

	public ObservableCollection<PathAliasItemViewModel> PathAliases { get; } = [];

	public ObservableCollection<CustomIconRuleItemViewModel> CustomIconRules { get; } = [];

	public IReadOnlyList<SettingChoiceItem<FileIconStyleMode>> IconStyleModeOptions => BuiltInIconStyleModeOptions;

	public FileIconStyleMode SelectedIconStyleMode { get; set => SetProperty(ref field, value, nameof(SelectedIconStyleMode)); }

	public bool EnableCustomIconRules { get; set => SetProperty(ref field, value, nameof(EnableCustomIconRules)); }

	public IReadOnlyList<SettingChoiceItem<ThumbnailStretchMode>> ThumbnailStretchOptions => BuiltInThumbnailStretchOptions;

	public IReadOnlyList<SettingChoiceItem<WaterfallOrientation>> WaterfallOrientationOptions => BuiltInWaterfallOrientationOptions;

	public IReadOnlyList<SettingChoiceItem<WaterfallLabelMode>> WaterfallLabelModeOptions => BuiltInWaterfallLabelModeOptions;

	public IReadOnlyList<SettingChoiceItem<int>> WaterfallBaseSizeOptions {
		get {
			IReadOnlyList<SettingChoiceItem<int>> builtIn = BuiltInWaterfallBaseSizeOptions;
			int cur = WaterfallViewLimits.ClampBaseSize(SelectedWaterfallBaseSize);
			for (int i = 0; i < builtIn.Count; i++) {
				if (builtIn[i].Value == cur) {
					return builtIn;
				}
			}
			List<SettingChoiceItem<int>> list = [.. builtIn, new SettingChoiceItem<int>(cur, LocalizationManager.FormatText(AppStrings.Settings_Choice_CustomPxFormat, cur))];
			return list;
		}
	}

	public IReadOnlyList<SettingChoiceItem<WaterfallMediaPlaybackMode>> WaterfallPlaybackModeOptions => BuiltInWaterfallPlaybackModeOptions;

	public string SearchFilterText {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SearchFilterText))) {
				RaisePropertyChanged(nameof(SearchPlaceholderVisibility));
				RebuildVisibleNavigationTree(autoSelectFirstMatch: true);
			}
		}
	} = string.Empty;

	public Visibility SearchPlaceholderVisibility =>
		string.IsNullOrEmpty(SearchFilterText) ? Visibility.Visible : Visibility.Collapsed;

	public string SelectedCategoryKey {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SelectedCategoryKey))) {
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
	} = SettingsCategoryKeys.ColorFilters;

	public Visibility PageTreeAndListVisibility => SelectedCategoryKey == SettingsCategoryKeys.TreeAndList ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageTabsVisibility => SelectedCategoryKey == SettingsCategoryKeys.Tabs ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageFolderViewsVisibility => SelectedCategoryKey == SettingsCategoryKeys.FolderViews ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageThumbnailsVisibility => SelectedCategoryKey == SettingsCategoryKeys.Thumbnails ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageSizeAndSortVisibility => SelectedCategoryKey == SettingsCategoryKeys.SizeAndSort ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageNtfsIndexVisibility => SelectedCategoryKey == SettingsCategoryKeys.NtfsIndex ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageFileOperationsVisibility => SelectedCategoryKey == SettingsCategoryKeys.FileOperations ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageTerminalVisibility => SelectedCategoryKey == SettingsCategoryKeys.Terminal ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageKeyboardShortcutsVisibility => SelectedCategoryKey == SettingsCategoryKeys.KeyboardShortcuts ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageContextMenuVisibility => SelectedCategoryKey == SettingsCategoryKeys.ContextMenu ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageLoggingVisibility => SelectedCategoryKey == SettingsCategoryKeys.LoggingAndDiagnostics ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageThemeAndFontVisibility => SelectedCategoryKey == SettingsCategoryKeys.ThemeAndFont ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageUiSpacingVisibility => SelectedCategoryKey == SettingsCategoryKeys.UiSpacing ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageColorFiltersVisibility => SelectedCategoryKey == SettingsCategoryKeys.ColorFilters ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageIconRulesVisibility => SelectedCategoryKey == SettingsCategoryKeys.IconRules ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageCustomHideRulesVisibility => SelectedCategoryKey == SettingsCategoryKeys.CustomHideRules ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PagePathAliasesVisibility => SelectedCategoryKey == SettingsCategoryKeys.PathAliases ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PagePluginsVisibility => SelectedCategoryKey == SettingsCategoryKeys.Plugins ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageAboutVisibility => SelectedCategoryKey == SettingsCategoryKeys.About ? Visibility.Visible : Visibility.Collapsed;

	// ==================== 各页面绑定字段 ====================

	public AppTheme SelectedTheme { get; set => SetProperty(ref field, value, nameof(SelectedTheme)); }

	public int SelectedFontSize { get; set => SetProperty(ref field, value, nameof(SelectedFontSize)); }

	public bool ShowHiddenItems { get; set => SetProperty(ref field, value, nameof(ShowHiddenItems)); }

	public bool ShowProtectedSystemFiles { get; set => SetProperty(ref field, value, nameof(ShowProtectedSystemFiles)); }

	public bool RememberFolderSelection { get; set => SetProperty(ref field, value, nameof(RememberFolderSelection)); }

	public bool OpenFoldersInNewTabFromSearchTab { get; set => SetProperty(ref field, value, nameof(OpenFoldersInNewTabFromSearchTab)); }

	public bool EnableStatusBarQuickActions { get; set => SetProperty(ref field, value, nameof(EnableStatusBarQuickActions)); }

	public IReadOnlyList<SettingChoiceItem<DetailsGridLinesMode>> DetailsGridLinesChoices => BuiltInDetailsGridLinesOptions;

	public DetailsGridLinesMode SelectedDetailsGridLines { get; set => SetProperty(ref field, value, nameof(SelectedDetailsGridLines)); }

	public bool ShowAlternatingRowColors { get; set => SetProperty(ref field, value, nameof(ShowAlternatingRowColors)); }

	public bool PreviewTextWordWrap { get; set => SetProperty(ref field, value, nameof(PreviewTextWordWrap)); }

	public int RememberedFolderSelectionCount {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(RememberedFolderSelectionCount))) {
				RaisePropertyChanged(nameof(HasFolderSelectionMemoryEntries));
				RaisePropertyChanged(nameof(ClearFolderSelectionMemoryButtonText));
				ClearFolderSelectionMemoryCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public bool HasFolderSelectionMemoryEntries => RememberedFolderSelectionCount > 0;

	public string ClearFolderSelectionMemoryButtonText => RememberedFolderSelectionCount > 0
		? LocalizationManager.FormatText(AppStrings.Settings_Vm_ClearRememberedCountFormat, RememberedFolderSelectionCount.ToString("N0"))
		: AppStrings.Settings_Vm_ClearRemembered;

	public IDelegateCommand ClearFolderSelectionMemoryCommand =>
		field ??= new DelegateCommand(ClearFolderSelectionMemory, () => HasFolderSelectionMemoryEntries);

	private void ClearFolderSelectionMemory() {
		int count = FolderSelectionMemoryService.Instance.RememberedFolderCount;
		if (count <= 0) {
			RememberedFolderSelectionCount = 0;
			return;
		}
		if (!ConfirmHighCostActionIfInteractive(LocalizationManager.FormatText(AppStrings.Settings_Vm_ConfirmClearRememberedFormat, count.ToString("N0")))) {
			return;
		}
		FolderSelectionMemoryService.Instance.ClearAll();
		RememberedFolderSelectionCount = FolderSelectionMemoryService.Instance.RememberedFolderCount;
	}

	public IDelegateCommand ExportSettingsBundleCommand => field ??= new DelegateCommand(ExportSettingsBundleInteractive);

	public IDelegateCommand ImportSettingsBundleCommand => field ??= new DelegateCommand(ImportSettingsBundleInteractive);

	private void ExportSettingsBundleInteractive() {
		SaveFileDialog dialog = new() {
			Title = AppStrings.Settings_Vm_ExportDialogTitle,
			Filter = AppStrings.Settings_Vm_JsonFilter,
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
					LocalizationManager.FormatText(AppStrings.Settings_Vm_ExportSuccessMsgFormat, selectedPath),
					AppStrings.Settings_Vm_ExportSuccessTitle,
					MessageBoxButton.OK,
					MessageBoxImage.Information
				);
			}
		} else if (hostWindow is not null) {
			_ = ThemedMessageBox.Show(
				hostWindow,
				LocalizationManager.FormatText(AppStrings.Settings_Vm_ExportFailedMsgFormat, err ?? AppStrings.Extract_Unknown),
				AppStrings.Settings_Vm_ExportFailedTitle,
				MessageBoxButton.OK,
				MessageBoxImage.Error
			);
		}
	}

	private void ImportSettingsBundleInteractive() {
		OpenFileDialog dialog = new() {
			Title = AppStrings.Settings_Vm_ImportDialogTitle,
			Filter = AppStrings.Settings_Vm_JsonAllFilter,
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

		if (!ConfirmHighCostActionIfInteractive(AppStrings.Settings_Vm_ConfirmImport)) {
			return;
		}

		if (SettingsBundleService.ImportFromFile(selectedPath, out SettingsImportSummary? summary, out string? err) && summary is not null) {
			if (hostWindow is not null) {
				string msg = LocalizationManager.FormatText(
					AppStrings.Settings_Vm_ImportSuccessMsgFormat,
					summary.ColorFilterRuleCount,
					summary.CustomIconRuleCount,
					summary.CustomHideRuleCount,
					summary.FolderViewRuleCount,
					summary.QuickAccessItemCount,
					summary.SavedWorkspaceCount
				);
				_ = ThemedMessageBox.Show(
					hostWindow,
					msg,
					AppStrings.Settings_Vm_ImportSuccessTitle,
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
				LocalizationManager.FormatText(AppStrings.Settings_Vm_ImportFailedMsgFormat, err ?? AppStrings.Extract_Unknown),
				AppStrings.Settings_Vm_ImportFailedTitle,
				MessageBoxButton.OK,
				MessageBoxImage.Error
			);
		}
	}

	public bool ConfirmDragDrop { get; set => SetProperty(ref field, value, nameof(ConfirmDragDrop)); }

	public bool RenameTabCyclesAdjacentItem { get; set => SetProperty(ref field, value, nameof(RenameTabCyclesAdjacentItem)); }

	public IReadOnlyList<SettingChoiceItem<ColumnClickSortOrderMode>> ColumnClickSortOrderChoices => BuiltInColumnClickSortOrderOptions;

	public ColumnClickSortOrderMode SelectedColumnClickSortOrder { get; set => SetProperty(ref field, value, nameof(SelectedColumnClickSortOrder)); }

	public IReadOnlyList<SettingChoiceItem<FileCompareMode>> CompareModeChoices => BuiltInCompareModeOptions;

	public IReadOnlyList<SettingChoiceItem<ExternalCompareToolPreset>> ExternalCompareToolChoices => BuiltInExternalCompareToolOptions;

	public FileCompareMode SelectedCompareMode { get; set => SetProperty(ref field, value, nameof(SelectedCompareMode)); }

	public ExternalCompareToolPreset SelectedExternalCompareTool {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SelectedExternalCompareTool))) {
				RaisePropertyChanged(nameof(CustomCompareToolVisibility));
				RaisePropertyChanged(nameof(DetectedExternalCompareToolText));
			}
		}
	}

	public string CustomExternalCompareToolPath {
		get;
		set {
			if (SetProperty(ref field, value, nameof(CustomExternalCompareToolPath))) {
				RaisePropertyChanged(nameof(DetectedExternalCompareToolText));
			}
		}
	} = string.Empty;

	public string CustomExternalCompareToolArgs { get; set => SetProperty(ref field, value ?? FileCompareService.DefaultCustomToolArgs, nameof(CustomExternalCompareToolArgs)); } = FileCompareService.DefaultCustomToolArgs;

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
				? LocalizationManager.FormatText(AppStrings.Settings_Vm_CompareDetectedFormat, tool.DisplayName)
				: (SelectedExternalCompareTool == ExternalCompareToolPreset.Custom ? AppStrings.Settings_Vm_CompareSpecifyExe : AppStrings.Settings_Vm_CompareNotDetected);
		}
	}

	public IDelegateCommand BrowseCustomCompareToolCommand => field ??= new DelegateCommand(() => {
		OpenFileDialog dlg = new() {
			Title = AppStrings.Settings_Vm_BrowseCompareTitle,
			Filter = AppStrings.Settings_Vm_ExeFilter,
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

	public TerminalKind SelectedTerminal { get; set => SetProperty(ref field, value, nameof(SelectedTerminal)); }

	public bool IsFolderContextMenuRegistered {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(IsFolderContextMenuRegistered))) {
				RegisterFolderContextMenuCommand.RaiseCanExecuteChanged();
				UnregisterFolderContextMenuCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public string FolderContextMenuStatusText { get; private set => SetProperty(ref field, value ?? AppStrings.Settings_Vm_ContextMenuNotRegistered, nameof(FolderContextMenuStatusText)); } = AppStrings.Settings_Vm_ContextMenuNotRegistered;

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
			? AppStrings.Settings_Vm_ContextMenuRegistered
			: AppStrings.Settings_Vm_ContextMenuNotRegistered;
	}

	public FileSizeUnitMode SelectedSizeUnitMode { get; set => SetProperty(ref field, value, nameof(SelectedSizeUnitMode)); }

	public FileSizeUnitMode SelectedStatusBarSizeUnitMode { get; set => SetProperty(ref field, value, nameof(SelectedStatusBarSizeUnitMode)); }

	public SizeGraphicStyle SelectedSizeGraphicStyle { get; set => SetProperty(ref field, value, nameof(SelectedSizeGraphicStyle)); }

	public bool ShowFolderFileCount { get; set => SetProperty(ref field, value, nameof(ShowFolderFileCount)); }

	public bool CacheFolderSizes { get; set => SetProperty(ref field, value, nameof(CacheFolderSizes)); }

	public bool AutoCalculateFolderSizes { get; set => SetProperty(ref field, value, nameof(AutoCalculateFolderSizes)); }

	public bool HasCachedFolderSizes => FolderSizeService.Instance.CachedCount > 0;

	public string ClearFolderSizeCacheButtonLabel {
		get {
			int count = FolderSizeService.Instance.CachedCount;
			return count > 0 ? LocalizationManager.FormatText(AppStrings.Settings_Vm_ClearSizeCacheCountFormat, count.ToString("N0")) : AppStrings.Settings_Vm_SizeCacheEmpty;
		}
	}

	public bool ShowTreeActivePathLine { get; set => SetProperty(ref field, value, nameof(ShowTreeActivePathLine)); }

	public string TreeActivePathLineColorHex {
		get;
		set {
			string normalized = (value ?? string.Empty).Trim();
			if (SetProperty(ref field, normalized, nameof(TreeActivePathLineColorHex))) {
				RaisePropertyChanged(nameof(TreePathLinePreviewBrush));
				RaisePropertyChanged(nameof(TreeActivePathLineColorDisplayText));
			}
		}
	} = string.Empty;

	public string TreeActivePathLineColorDisplayText =>
		string.IsNullOrWhiteSpace(TreeActivePathLineColorHex) ? AppStrings.Settings_Vm_FollowThemeShort : TreeActivePathLineColorHex;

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

	public bool ShowTreeRecentLocations { get; set => SetProperty(ref field, value, nameof(ShowTreeRecentLocations)); }

	public TreeRecentIndicatorStyle SelectedTreeRecentIndicatorStyle { get; set => SetProperty(ref field, value, nameof(SelectedTreeRecentIndicatorStyle)); }

	public string TreeRecentIndicatorColorHex {
		get;
		set {
			string normalized = string.IsNullOrWhiteSpace(value) ? "#C084FC" : value.Trim();
			if (SetProperty(ref field, normalized, nameof(TreeRecentIndicatorColorHex))) {
				RaisePropertyChanged(nameof(TreeRecentIndicatorPreviewBrush));
			}
		}
	} = "#C084FC";

	public SolidColorBrush TreeRecentIndicatorPreviewBrush {
		get {
			Color c = ColorHexHelper.TryParseHexColor(TreeRecentIndicatorColorHex, out Color parsed)
				? parsed
				: Color.FromRgb(192, 132, 252);
			return FileNameColorFilterService.Instance.GetFrozenBrush(c);
		}
	}

	public int SelectedRecentVisitedMaxCount { get; set => SetProperty(ref field, value, nameof(SelectedRecentVisitedMaxCount)); }

	public int RecentVisitedLocationCount {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(RecentVisitedLocationCount))) {
				RaisePropertyChanged(nameof(HasRecentVisitedLocations));
				RaisePropertyChanged(nameof(ClearRecentVisitedButtonLabel));
				ClearRecentVisitedLocationsCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public bool HasRecentVisitedLocations => RecentVisitedLocationCount > 0;

	public string ClearRecentVisitedButtonLabel =>
		RecentVisitedLocationCount > 0 ? LocalizationManager.FormatText(AppStrings.Settings_Vm_ClearRecentCountFormat, RecentVisitedLocationCount) : AppStrings.Settings_Vm_ClearRecent;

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
		ColorPickerDialogParameter param = new(AppStrings.Settings_Vm_PickTreeLineColor, seedHex);
		if (ColorPickerDialog.ShowOKCancel(this, param) && !string.IsNullOrEmpty(param.ResultHexColor)) {
			TreeActivePathLineColorHex = param.ResultHexColor;
		}
	});

	public IDelegateCommand ResetTreePathLineColorCommand => field ??= new DelegateCommand(() => {
		TreeActivePathLineColorHex = string.Empty;
	});

	public IDelegateCommand PickTreeRecentIndicatorColorCommand => field ??= new DelegateCommand(() => {
		ColorPickerDialogParameter param = new(AppStrings.Settings_Vm_PickRecentColor, TreeRecentIndicatorColorHex);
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
		if (!ConfirmHighCostActionIfInteractive(LocalizationManager.FormatText(AppStrings.Settings_Vm_ConfirmClearRecentFormat, count.ToString("N0")))) {
			return;
		}
		RecentVisitedLocationsService.Instance.ClearAll();
		RecentVisitedLocationCount = RecentVisitedLocationsService.Instance.Count;
	}, () => HasRecentVisitedLocations);

	public IDelegateCommand ClearAllFolderSizeCacheCommand => field ??= new DelegateCommand(() => {
		int count = FolderSizeService.Instance.CachedCount;
		if (count > 0 && !ConfirmHighCostActionIfInteractive(LocalizationManager.FormatText(AppStrings.Settings_Vm_ConfirmClearSizeCacheFormat, count.ToString("N0")))) {
			return;
		}
		FolderSizeService.Instance.ClearAllCache();
		RaisePropertyChanged(nameof(HasCachedFolderSizes));
		RaisePropertyChanged(nameof(ClearFolderSizeCacheButtonLabel));
	});

	public SettingsDialogViewModel() {
		suppressDirtyTracking = true;
		DialogTitle = AppStrings.Settings_DialogTitle;

		ApplyCommand = new DelegateCommand<DialogCommandResult>(OnApplyClicked, _ => HasPendingChanges);
		ConfirmCommand = new DelegateCommand<DialogCommandResult>(OnConfirmClicked);
		CancelCommand = new DelegateCommand<DialogCommandResult>(OnCancelClicked);

		applyDialogCommand = new DialogCommand("Apply", AppStrings.Common_Apply, icon: null, ApplyCommand, isEnabled: false);
		confirmDialogCommand = new DialogCommand(MessageBoxResult.OK, AppStrings.Common_Ok, ConfirmCommand) {
			IsPrimary = true,
		};
		cancelDialogCommand = new DialogCommand(MessageBoxResult.Cancel, AppStrings.Common_Cancel, CancelCommand);

		allNavLeaves = [
			// 1. 浏览与视图 (5 项)
			("Browsing", AppStrings.Settings_Group_Browsing, IconNameEnum.FolderOpen_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.TreeAndList,
				GroupKey = "Browsing",
				Title = AppStrings.Settings_Nav_TreeAndList,
				IsGroupHeader = false,
				Icon = IconNameEnum.FolderList_Regular,
				SearchKeywords = "隐藏文件 系统文件 目录树 展开 收起 折叠 整理 非当前路径 分支 滚动 引导线 追踪线 洋红 回收站 用户目录 OneDrive 快速访问 预览 预览面板 副面板 上下文 停靠 右侧 底部 非 Git 非Git Git 页 git 初始化 十六进制 字节 加载更多 二进制 自动换行 状态栏 点击 网格线 表格 列线 行线 交替颜色 斑马纹 记住 选中项 目录记忆 导航 XYplorer hidden system tree collapse auto collapse scroll line recycle bin preview dock hex binary bytes word wrap status bar grid lines alternating zebra remember selection init",
			}),
			("Browsing", AppStrings.Settings_Group_Browsing, IconNameEnum.FolderOpen_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.Tabs,
				GroupKey = "Browsing",
				Title = AppStrings.Settings_Nav_Tabs,
				IsGroupHeader = false,
				Icon = IconNameEnum.TabDesktop_Regular,
				SearchKeywords = "标签页 多标签 标签栏 关闭 最后一个 末标签 关闭窗口 退出 保留 此电脑 欢迎页 空页面 空白 加号 新建 切换 按钮位置 右侧 末尾 动效 动画 独立目录树 搜索标签 独立搜索 新标签 tab tabs last tab close window welcome empty strip button position animation independent tree search tab",
			}),
			("Browsing", AppStrings.Settings_Group_Browsing, IconNameEnum.FolderOpen_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.FolderViews,
				GroupKey = "Browsing",
				Title = AppStrings.Settings_Nav_FolderViews,
				IsGroupHeader = false,
				Icon = IconNameEnum.AppsListDetail_Regular,
				SearchKeywords = "文件夹视图 默认视图 列宽 列顺序 缩略图 分组 此电脑 路径规则 通配符 XYplorer folder view default group",
			}),
			("Browsing", AppStrings.Settings_Group_Browsing, IconNameEnum.FolderOpen_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.SizeAndSort,
				GroupKey = "Browsing",
				Title = AppStrings.Settings_Nav_SizeAndSort,
				IsGroupHeader = false,
				Icon = IconNameEnum.DataBarVertical_Regular,
				SearchKeywords = "文件夹大小 Shift+F5 数量级小方块 占比条 单位 状态栏 动态单位 KB MB GB 缓存 文件数 size unit status bar dynamic cache",
			}),
			("Browsing", AppStrings.Settings_Group_Browsing, IconNameEnum.FolderOpen_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.Thumbnails,
				GroupKey = "Browsing",
				Title = AppStrings.Settings_Nav_ThumbnailsAndWaterfall,
				IsGroupHeader = false,
				Icon = IconNameEnum.Image_Regular,
				SearchKeywords = "缩略图 瀑布流 横向瀑布 纵向瀑布 动图 GIF WebP 视频 悬停 自动播放 默认尺寸 卡片尺寸 大小 磁盘缓存 预生成 裁剪 thumbnail waterfall masonry justified gif video",
			}),

			// 2. 外观与布局 (3 项)
			("Appearance", AppStrings.Settings_Group_Appearance, IconNameEnum.Color_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.ThemeAndFont,
				GroupKey = "Appearance",
				Title = AppStrings.Settings_Nav_ThemeAndFont,
				IsGroupHeader = false,
				Icon = IconNameEnum.DarkTheme_Regular,
				SearchKeywords = "深色主题 浅色主题 跟随系统 字号 字体 缩放 标题栏 窗口置顶 置顶按钮 窗口布局 命令栏 状态栏 侧栏 目录树 语言 多语言 language locale theme dark light font topmost pin titlebar layout command bar status bar",
			}),
			("Appearance", AppStrings.Settings_Group_Appearance, IconNameEnum.Color_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.UiSpacing,
				GroupKey = "Appearance",
				Title = AppStrings.Settings_Nav_DensityAndSpacing,
				IsGroupHeader = false,
				Icon = IconNameEnum.LayoutCellFour_Regular,
				SearchKeywords = "紧凑度 内边距 外边距 行高 间距 极简 宽松 负数 面包屑 分隔符 箭头 符号 斜杠 大小 padding margin spacing density compact row height breadcrumb separator",
			}),
			("Appearance", AppStrings.Settings_Group_Appearance, IconNameEnum.Color_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.ColorFilters,
				GroupKey = "Appearance",
				Title = AppStrings.Settings_Nav_ColorFilters,
				IsGroupHeader = false,
				Icon = IconNameEnum.PaintBrush_Regular,
				SearchKeywords = "颜色过滤器 文件名着色 空文件夹 叶目录 扩展名 圆角矩形 背景色 color filter rule",
			}),
			("Appearance", AppStrings.Settings_Group_Appearance, IconNameEnum.Color_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.IconRules,
				GroupKey = "Appearance",
				Title = AppStrings.Settings_Nav_IconsAndRules,
				IsGroupHeader = false,
				Icon = IconNameEnum.Shapes_Regular,
				SearchKeywords = "图标 系统图标 desktop.ini 文件夹图标 外部图标 ico png exe dll shell32 imageres 自定义图标 图标规则 极简 矢量 icon system native custom rule picker",
			}),

			// 3. 文件与检索 (3 项)
			("FilesAndSearch", AppStrings.Settings_Group_FilesAndSearch, IconNameEnum.Search_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.FileOperations,
				GroupKey = "FilesAndSearch",
				Title = AppStrings.Settings_Nav_FileOpsAndSafety,
				IsGroupHeader = false,
				Icon = IconNameEnum.ShieldCheckmark_Regular,
				SearchKeywords = "拖拽 复制 移动 二次确认 撤销 IFileOperation 重命名 Tab 连续 对比 Diff DiffPlex WinMerge Beyond Compare VS Code 新建 模板 目录模板 ShellNew 注册表 Word Excel drag drop confirm rename compare new template",
			}),
			("FilesAndSearch", AppStrings.Settings_Group_FilesAndSearch, IconNameEnum.Search_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.PathAliases,
				GroupKey = "FilesAndSearch",
				Title = AppStrings.Settings_Nav_PathAliases,
				IsGroupHeader = false,
				Icon = IconNameEnum.Bookmark_Regular,
				SearchKeywords = "路径别名 别名 快捷跳转 地址栏 Ctrl+P alias shortcut path jump",
			}),
			("FilesAndSearch", AppStrings.Settings_Group_FilesAndSearch, IconNameEnum.Search_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.CustomHideRules,
				GroupKey = "FilesAndSearch",
				Title = AppStrings.Settings_Nav_CustomHideRules,
				IsGroupHeader = false,
				Icon = IconNameEnum.EyeOff_Regular,
				SearchKeywords = "自定义隐藏 隐藏规则 忽略 过滤 表达式 通配符 正则 临时文件 构建目录 Ctrl+Shift+B bin obj node_modules tmp desktop.ini custom hide ignore filter pattern",
			}),
			("FilesAndSearch", AppStrings.Settings_Group_FilesAndSearch, IconNameEnum.Search_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.NtfsIndex,
				GroupKey = "FilesAndSearch",
				Title = AppStrings.Settings_Nav_NtfsIndex,
				IsGroupHeader = false,
				Icon = IconNameEnum.DatabaseLightning_Regular,
				SearchKeywords = "NTFS MFT USN Journal 秒级索引 全盘搜索 0ms 文件夹大小 提权 UIPI Windows 服务 Service LocalSystem 免 UAC Everything WizTree index",
			}),

			// 4. 操控与系统
			("ControlAndSystem", AppStrings.Settings_Group_ControlAndSystem, IconNameEnum.Wrench_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.KeyboardShortcuts,
				GroupKey = "ControlAndSystem",
				Title = AppStrings.Settings_Nav_Shortcuts,
				IsGroupHeader = false,
				Icon = IconNameEnum.Keyboard_Regular,
				SearchKeywords = "快捷键 热键 键位 键盘 双键位 第一 第二 冲突 录制 重置 恢复关闭标签 keyboard shortcut hotkey Ctrl+Shift+T F2 F3 F4",
			}),
			("ControlAndSystem", AppStrings.Settings_Group_ControlAndSystem, IconNameEnum.Wrench_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.ContextMenu,
				GroupKey = "ControlAndSystem",
				Title = AppStrings.Settings_Nav_ContextMenu,
				IsGroupHeader = false,
				Icon = IconNameEnum.Navigation_Regular,
				SearchKeywords = "右键 菜单 上下文 更多操作 折叠 隐藏 精简 展开 快速预览 复制到 移动到 压缩 终端 路径 诊断 固定 插件 定位 context menu right click more",
			}),
			("ControlAndSystem", AppStrings.Settings_Group_ControlAndSystem, IconNameEnum.Wrench_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.Terminal,
				GroupKey = "ControlAndSystem",
				Title = AppStrings.Settings_Nav_TerminalAndSystem,
				IsGroupHeader = false,
				Icon = IconNameEnum.WindowConsole_Regular,
				SearchKeywords = "终端 命令行 Windows Terminal PowerShell CMD wt 系统右键菜单 注册 HKCU",
			}),
			("ControlAndSystem", AppStrings.Settings_Group_ControlAndSystem, IconNameEnum.Wrench_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.LoggingAndDiagnostics,
				GroupKey = "ControlAndSystem",
				Title = AppStrings.Settings_Nav_LogsAndDiagnostics,
				IsGroupHeader = false,
				Icon = IconNameEnum.DocumentText_Regular,
				SearchKeywords = "日志 诊断 调试 追踪 错误 崩溃 压缩包 导出 清空 级别 分类 Debug Trace Info Warn Error Fatal Logs Diagnostics zip",
			}),
			("ControlAndSystem", AppStrings.Settings_Group_ControlAndSystem, IconNameEnum.Wrench_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.Plugins,
				GroupKey = "ControlAndSystem",
				Title = AppStrings.Settings_Nav_Plugins,
				IsGroupHeader = false,
				Icon = IconNameEnum.AppsAddIn_Regular,
				SearchKeywords = "插件 扩展 脚本 语法 主题 SDK DLL 安全模式 熔断 隔离 plugin extension addon script grammar theme safe mode",
			}),
			("ControlAndSystem", AppStrings.Settings_Group_ControlAndSystem, IconNameEnum.Wrench_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.About,
				GroupKey = "ControlAndSystem",
				Title = AppStrings.Settings_Nav_About,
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
		AutoCollapseUnrelatedTreeNodes = false;
		AutoCollapseCurrentTreeNodeChildren = false;
		IncludeSystemShellNewItems = true;
		ShowTopmostButtonInTitleBar = true;
		ShowSidebarTree = true;
		SelectedTabStripButtonsPosition = TabStripButtonsPosition.FixedRight;
		SelectedTabAnimationStyle = TabAnimationStyle.SmoothSlide;
		SelectedLastTabCloseBehavior = LastTabCloseBehavior.ResetToThisPc;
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
		ThisPcShowSystemFoldersInView = false;
		ThisPcSkipNetworkDriveSpaceProbe = false;
		ThisPcShowVolumeSerial = false;
		ThisPcShowUsedPercentage = false;
		ThisPcShowClusterSize = false;
		ThisPcLargeTilesMode = false;
		ThisPcShowTotalStorageInStatusBar = false;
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
		AppSettingsModel src = Parameter.SourceSettings;

		SettingsDialogMapper.CopyScalarSettingsFromModel(src, this);

		RememberedFolderSelectionCount = FolderSelectionMemoryService.Instance.RememberedFolderCount;
		SelectedLogRetentionDays = src.LogRetentionDays is 7 or 14 or 30 or 90 ? src.LogRetentionDays : 30;
		ApplyLogCategoriesMask(src.EnabledLogCategories);
		RefreshLogPreviewAndStats();
		SelectedTabStripButtonsPosition = Enum.IsDefined(src.TabStripButtonsPosition)
			? src.TabStripButtonsPosition
			: TabStripButtonsPosition.FixedRight;
		SelectedTabAnimationStyle = Enum.IsDefined(src.TabAnimationStyle)
			? src.TabAnimationStyle
			: TabAnimationStyle.SmoothSlide;
		SelectedLastTabCloseBehavior = Enum.IsDefined(src.LastTabCloseBehavior)
			? src.LastTabCloseBehavior
			: LastTabCloseBehavior.ResetToThisPc;
		SelectedCommandBarPlacement = Enum.IsDefined(src.CommandBarPlacement)
			? src.CommandBarPlacement
			: CommandBarPlacement.FullWidth;
		SelectedStatusBarSpanMode = Enum.IsDefined(src.StatusBarSpanMode)
			? src.StatusBarSpanMode
			: StatusBarSpanMode.FullWidth;
		LoadCustomHideRuleModels(src.CustomHideRules ?? AppSettingsService.Instance.Model.CustomHideRules);
		LoadPathAliasModels(src.PathAliases ?? AppSettingsService.Instance.Model.PathAliases);
		SelectedIconStyleMode = Enum.IsDefined(src.IconStyleMode)
			? src.IconStyleMode
			: FileIconStyleMode.SystemNative;
		LoadCustomIconRuleModels(src.CustomIconRules ?? AppSettingsService.Instance.Model.CustomIconRules);
		CustomExternalCompareToolPath = src.CustomExternalCompareToolPath ?? string.Empty;
		CustomExternalCompareToolArgs = string.IsNullOrWhiteSpace(src.CustomExternalCompareToolArgs)
			? FileCompareService.DefaultCustomToolArgs
			: src.CustomExternalCompareToolArgs;
		SelectedTerminal = src.DefaultTerminal == TerminalKind.AutoPreferred
			? TerminalKind.WindowsTerminal
			: src.DefaultTerminal;

		enablePluginSystem = src.EnablePluginSystem;
		RaisePropertyChanged(nameof(EnablePluginSystem));
		RefreshPluginsView();
		int initialHexBytes = src.BinaryHexPreviewBytes > 0
			? Math.Clamp(src.BinaryHexPreviewBytes, FilePreviewService.MinBinaryHexPreviewBytes, FilePreviewService.MaxBinaryHexPreviewStepBytes)
			: FilePreviewService.DefaultBinaryHexPreviewBytes;
		BinaryHexPreviewBytesText = initialHexBytes.ToString(CultureInfo.InvariantCulture);
		InitializeShortcutEntries(src.CustomShortcuts ?? AppSettingsService.Instance.Model.CustomShortcuts);
		TreeActivePathLineColorHex = (src.TreeActivePathLineColorHex ?? string.Empty).Trim();
		SelectedTreeRecentIndicatorStyle = Enum.IsDefined(src.TreeRecentIndicatorStyle)
			? src.TreeRecentIndicatorStyle
			: TreeRecentIndicatorStyle.EdgeDots;
		TreeRecentIndicatorColorHex = string.IsNullOrWhiteSpace(src.TreeRecentIndicatorColorHex)
			? "#C084FC"
			: src.TreeRecentIndicatorColorHex;
		SelectedRecentVisitedMaxCount = src.RecentVisitedLocationsMaxCount is 10 or 20 or 30 or 50
			? src.RecentVisitedLocationsMaxCount
			: RecentVisitedLocationsService.DefaultMaxCount;
		RecentVisitedLocationCount = RecentVisitedLocationsService.Instance.Count;

		editingDefaultDirectoryView = src.DefaultDirectoryView?.Clone()
			?? AppSettingsService.Instance.Model.DefaultDirectoryView.Clone();
		editingDefaultThisPcView = src.DefaultThisPcView?.Clone()
			?? AppSettingsService.Instance.Model.DefaultThisPcView.Clone();
		RaisePropertyChanged(nameof(DefaultDirectoryViewSummary));
		RaisePropertyChanged(nameof(DefaultDirectoryViewChips));
		RaisePropertyChanged(nameof(DefaultThisPcViewSummary));
		RaisePropertyChanged(nameof(DefaultThisPcViewChips));

		FolderViewRules.Clear();
		IReadOnlyList<FolderViewRuleModel> srcFvRules = src.FolderViewRules
			?? AppSettingsService.Instance.Model.FolderViewRules;
		foreach (FolderViewRuleModel fv in srcFvRules) {
			FolderViewRules.Add(new FolderViewRuleItemViewModel(fv));
		}
		SelectedFolderViewRule = FolderViewRules.Count > 0 ? FolderViewRules[0] : null;

		LoadThumbnailSizePresetModels(src.ThumbnailSizePresets ?? AppSettingsService.Instance.Model.ThumbnailSizePresets);
		SetDefaultThumbnailDimensions(editingDefaultDirectoryView.ThumbnailCardSize, editingDefaultDirectoryView.ThumbnailCardHeight);
		CustomThumbnailCacheDirectory = src.CustomThumbnailCacheDirectory ?? string.Empty;
		SelectedWaterfallOrientation = Enum.IsDefined(src.WaterfallOrientation) ? src.WaterfallOrientation : WaterfallOrientation.Horizontal;
		SelectedWaterfallLabelMode = Enum.IsDefined(src.WaterfallLabelMode) ? src.WaterfallLabelMode : WaterfallLabelMode.HoverOverlay;
		SelectedWaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(src.WaterfallBaseSize);
		SelectedWaterfallGifPlaybackMode = Enum.IsDefined(src.WaterfallGifPlaybackMode) ? src.WaterfallGifPlaybackMode : WaterfallMediaPlaybackMode.AutoPlayVisible;
		SelectedWaterfallVideoPlaybackMode = Enum.IsDefined(src.WaterfallVideoPlaybackMode) ? src.WaterfallVideoPlaybackMode : WaterfallMediaPlaybackMode.Hover;
		_ = RefreshThumbnailCacheStatsAsync();

		UiSpacingSettingsModel incomingSpacing = src.UiSpacing?.Clone()
			?? AppSettingsService.Instance.Model.UiSpacing.Clone();
		incomingSpacing.NormalizeInPlace();
		CopySpacingIntoEditingModel(incomingSpacing);
		foreach (SpacingNumberFieldViewModel f in allSpacingFields) {
			f.SyncFromModel();
		}
		RaiseUiDensityPresetPropertiesChanged();

		SystemTreeEntries.Clear();
		List<SystemTreeEntryConfigModel> srcSysEntries = SystemTreeEntryConfigModel.NormalizeEntries(
			src.ThisPcSystemFolders is not null
				? [.. src.ThisPcSystemFolders]
				: AppSettingsService.Instance.Model.ThisPcSystemFolders
		);
		foreach (SystemTreeEntryConfigModel sysEntry in srcSysEntries) {
			SystemTreeEntries.Add(new SystemTreeEntryItemViewModel(sysEntry));
		}
		SelectedSystemTreeEntry = SystemTreeEntries.Count > 0 ? SystemTreeEntries[0] : null;

		IReadOnlyList<ColorFilterRuleModel> sourceRules = src.ColorFilterRules is { Count: > 0 }
			? src.ColorFilterRules
			: (src.ColorFilterRulesInitialized
				? src.ColorFilterRules ?? []
				: ColorFilterRuleModel.CreateDefaultRules());
		LoadRuleModels(sourceRules);
		LoadContextMenuItemPlacements(src.ItemContextMenuPlacements);

		string targetCat = string.IsNullOrWhiteSpace(Parameter.InitialCategoryKey)
			? SettingsCategoryKeys.ColorFilters
			: Parameter.InitialCategoryKey;
		SelectedCategoryKey = IsValidCategoryKey(targetCat) ? targetCat : SettingsCategoryKeys.ColorFilters;
	}

	private void LoadContextMenuItemPlacements(IReadOnlyDictionary<string, ContextMenuItemPlacement>? overrides) {
		ContextMenuItems.Clear();
		ContextMenuGroups.Clear();

		string? currentGroupTitle = null;
		List<ContextMenuItemPlacementViewModel>? currentGroupItems = null;

		void FlushCurrentGroup() {
			if (currentGroupTitle is null || currentGroupItems is null || currentGroupItems.Count == 0) {
				return;
			}
			for (int i = 0; i < currentGroupItems.Count; i++) {
				currentGroupItems[i].RowBorderThickness = i < currentGroupItems.Count - 1
					? new Thickness(0, 0, 0, 1)
					: new Thickness(0);
			}
			string scopeBadge = string.Equals(currentGroupTitle, AppStrings.ContextMenu_Group_BlankArea, StringComparison.Ordinal)
				? AppStrings.Settings_Vm_CtxBackgroundBadge
				: string.Empty;
			ContextMenuGroups.Add(new ContextMenuGroupViewModel(
				currentGroupTitle,
				scopeBadge,
				isFirstGroup: ContextMenuGroups.Count == 0,
				currentGroupItems
			));
		}

		foreach (ContextMenuItemDescriptor descriptor in ContextMenuItemKeys.AllDescriptors) {
			bool isNewGroup = !string.Equals(currentGroupTitle, descriptor.GroupTitle, StringComparison.Ordinal);
			if (isNewGroup) {
				FlushCurrentGroup();
				currentGroupTitle = descriptor.GroupTitle;
				currentGroupItems = [];
			}
			ContextMenuItemPlacement current = ContextMenuItemKeys.ResolvePlacement(overrides, descriptor.Key);
			ContextMenuItemPlacementViewModel rowVm = new(descriptor, current, isNewGroup);
			ContextMenuItems.Add(rowVm);
			currentGroupItems!.Add(rowVm);
		}
		FlushCurrentGroup();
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

	private void RaisePageVisibilityNotifications() {
		RaisePropertyChanged(nameof(PageTreeAndListVisibility));
		RaisePropertyChanged(nameof(PageTabsVisibility));
		RaisePropertyChanged(nameof(PageFolderViewsVisibility));
		RaisePropertyChanged(nameof(PageThumbnailsVisibility));
		RaisePropertyChanged(nameof(PageSizeAndSortVisibility));
		RaisePropertyChanged(nameof(PageNtfsIndexVisibility));
		RaisePropertyChanged(nameof(PageFileOperationsVisibility));
		RaisePropertyChanged(nameof(PageTerminalVisibility));
		RaisePropertyChanged(nameof(PageKeyboardShortcutsVisibility));
		RaisePropertyChanged(nameof(PageContextMenuVisibility));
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

	public AppSettingsModel BuildCurrentSnapshot() {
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

		AppSettingsModel snap = (Parameter?.SourceSettings ?? AppSettingsService.Instance.Model).Clone();
		SettingsDialogMapper.CopyScalarSettingsToModel(this, snap);

		snap.ColorFilterRules = exportedRules;
		snap.ColorFilterRulesInitialized = true;
		snap.DefaultDirectoryView = exportedDirView;
		snap.DefaultThisPcView = editingDefaultThisPcView.Clone();
		snap.FolderViewRules = exportedFolderViews;
		snap.ThumbnailSizePresets = exportedThumbPresets;
		snap.ThumbnailCardSize = exportedDirView.ThumbnailCardSize;
		snap.ThumbnailCardHeight = exportedDirView.ThumbnailCardHeight;
		snap.CustomThumbnailCacheDirectory = (CustomThumbnailCacheDirectory ?? string.Empty).Trim();
		snap.WaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(SelectedWaterfallBaseSize);
		snap.UiSpacing = exportedSpacing;
		snap.ThisPcSystemFolders = exportedSysTree;
		snap.CustomShortcuts = KeyboardShortcutService.BuildOverridesDictionary(CollectEffectiveShortcuts());
		snap.EnabledLogCategories = CollectSelectedLogCategoriesMask();
		snap.LogRetentionDays = SelectedLogRetentionDays <= 0 ? 30 : SelectedLogRetentionDays;
		snap.LogSettingsInitialized = true;
		snap.BinaryHexPreviewBytes = TryParseBinaryHexPreviewBytes(BinaryHexPreviewBytesText, out int resolvedHexBytes)
			? resolvedHexBytes
			: Math.Clamp(AppSettingsService.Instance.Model.BinaryHexPreviewBytes, FilePreviewService.MinBinaryHexPreviewBytes, FilePreviewService.MaxBinaryHexPreviewStepBytes);
		snap.CustomExternalCompareToolPath = (CustomExternalCompareToolPath ?? string.Empty).Trim();
		snap.CustomExternalCompareToolArgs = string.IsNullOrWhiteSpace(CustomExternalCompareToolArgs)
			? FileCompareService.DefaultCustomToolArgs
			: CustomExternalCompareToolArgs.Trim();
		snap.CustomHideRules = exportedHideRules;
		snap.CustomHideRulesInitialized = true;
		snap.CustomIconRules = exportedIconRules;
		snap.CustomIconRulesInitialized = true;
		snap.PathAliases = exportedPathAliases;
		Dictionary<string, ContextMenuItemPlacement> rawPlacements = new(ContextMenuItems.Count, StringComparer.Ordinal);
		foreach (ContextMenuItemPlacementViewModel cmItem in ContextMenuItems) {
			rawPlacements[cmItem.Key] = cmItem.Placement;
		}
		snap.ItemContextMenuPlacements = ContextMenuItemKeys.NormalizeOverrides(rawPlacements);
		return snap;
	}

	private bool EnsureValidInputsBeforeCommit() {
		if (!TryParseBinaryHexPreviewBytes(BinaryHexPreviewBytesText, out _)) {
			SelectedCategoryKey = SettingsCategoryKeys.TreeAndList;
			if (hostWindow is not null) {
				_ = ThemedMessageBox.Show(
					hostWindow,
					LocalizationManager.FormatText(AppStrings.Settings_Vm_InvalidHexChunkMsgFormat, FilePreviewService.MinBinaryHexPreviewBytes, FilePreviewService.MaxBinaryHexPreviewStepBytes.ToString("N0")),
					AppStrings.Settings_Vm_InvalidInputTitle,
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
					string label = string.IsNullOrWhiteSpace(presetVm.Name)
						? LocalizationManager.FormatText(AppStrings.Settings_Vm_PresetIndexFormat, i + 1)
						: $"\"{presetVm.Name.Trim()}\"";
					_ = ThemedMessageBox.Show(
						hostWindow,
						LocalizationManager.FormatText(AppStrings.Settings_Vm_InvalidThumbPresetMsgFormat, label, ThumbnailSizePresetModel.MinDimension, ThumbnailSizePresetModel.MaxDimension),
						AppStrings.Settings_Vm_InvalidInputTitle,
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
		AppSettingsModel snapshot = BuildCurrentSnapshot();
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
		AppSettingsModel snapshot = BuildCurrentSnapshot();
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
		ContextMenuItems.CollectionChanged += OnTrackedCollectionChanged;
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
		foreach (ContextMenuItemPlacementViewModel item in ContextMenuItems) {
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
			or nameof(LanguageOptions)
			or nameof(LanguageRestartPromptVisibility)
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
		AppSettingsModel normalized = BuildCurrentSnapshot();
		normalized.LastSettingsCategoryKey = string.Empty;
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
