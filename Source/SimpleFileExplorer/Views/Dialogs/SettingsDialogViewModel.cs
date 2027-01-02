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

internal sealed partial class SettingsDialogViewModel : DialogViewModel<SettingsDialogParameter> {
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

	public FileIconStyleMode SelectedIconStyleMode {
		get => GetProperty(() => SelectedIconStyleMode);
		set => SetProperty(() => SelectedIconStyleMode, value);
	}

	public bool EnableCustomIconRules {
		get => GetProperty(() => EnableCustomIconRules);
		set => SetProperty(() => EnableCustomIconRules, value);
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
		if (!ConfirmHighCostActionIfInteractive($"确定清空已记录的 {count:N0} 个列表默认选中记录吗？此操作不可撤销。")) {
			return;
		}
		FolderSelectionMemoryService.Instance.ClearAll();
		RememberedFolderSelectionCount = FolderSelectionMemoryService.Instance.RememberedFolderCount;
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
			// 1. 浏览与视图 (5 项)
			("Browsing", "浏览与视图", IconNameEnum.FolderOpen_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.TreeAndList,
				GroupKey = "Browsing",
				Title = "目录树和列表",
				IsGroupHeader = false,
				Icon = IconNameEnum.FolderList_Regular,
				SearchKeywords = "隐藏文件 系统文件 目录树 展开 收起 折叠 整理 非当前路径 分支 滚动 引导线 追踪线 洋红 回收站 用户目录 OneDrive 快速访问 预览 预览面板 副面板 上下文 停靠 右侧 底部 非 Git 非Git Git 页 git 初始化 十六进制 字节 加载更多 二进制 自动换行 状态栏 点击 网格线 表格 列线 行线 交替颜色 斑马纹 记住 选中项 目录记忆 导航 XYplorer hidden system tree collapse auto collapse scroll line recycle bin preview dock hex binary bytes word wrap status bar grid lines alternating zebra remember selection init",
			}),
			("Browsing", "浏览与视图", IconNameEnum.FolderOpen_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.Tabs,
				GroupKey = "Browsing",
				Title = "标签页",
				IsGroupHeader = false,
				Icon = IconNameEnum.TabDesktop_Regular,
				SearchKeywords = "标签页 多标签 标签栏 关闭 最后一个 末标签 关闭窗口 退出 保留 此电脑 欢迎页 空页面 空白 加号 新建 切换 按钮位置 右侧 末尾 动效 动画 独立目录树 搜索标签 独立搜索 新标签 tab tabs last tab close window welcome empty strip button position animation independent tree search tab",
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
				SearchKeywords = "深色主题 浅色主题 跟随系统 字号 字体 缩放 标题栏 窗口置顶 置顶按钮 窗口布局 命令栏 状态栏 侧栏 目录树 theme dark light font topmost pin titlebar layout command bar status bar",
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

			// 4. 操控与系统
			("ControlAndSystem", "操控与系统", IconNameEnum.Wrench_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.KeyboardShortcuts,
				GroupKey = "ControlAndSystem",
				Title = "快捷键配置",
				IsGroupHeader = false,
				Icon = IconNameEnum.Keyboard_Regular,
				SearchKeywords = "快捷键 热键 键位 键盘 双键位 第一 第二 冲突 录制 重置 恢复关闭标签 keyboard shortcut hotkey Ctrl+Shift+T F2 F3 F4",
			}),
			("ControlAndSystem", "操控与系统", IconNameEnum.Wrench_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.ContextMenu,
				GroupKey = "ControlAndSystem",
				Title = "右键菜单",
				IsGroupHeader = false,
				Icon = IconNameEnum.Navigation_Regular,
				SearchKeywords = "右键 菜单 上下文 更多操作 折叠 隐藏 精简 展开 快速预览 复制到 移动到 压缩 终端 路径 诊断 固定 插件 定位 context menu right click more",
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

		SelectedTheme = src.Theme;
		SelectedFontSize = src.ListFontSize;
		ShowHiddenItems = src.ShowHiddenItems;
		ShowProtectedSystemFiles = src.ShowProtectedSystemFiles;
		RememberFolderSelection = src.RememberFolderSelection;
		OpenFoldersInNewTabFromSearchTab = src.OpenFoldersInNewTabFromSearchTab;
		EnableStatusBarQuickActions = src.EnableStatusBarQuickActions;
		SelectedDetailsGridLines = src.DetailsGridLines;
		ShowAlternatingRowColors = src.ShowAlternatingRowColors;
		PreviewTextWordWrap = src.PreviewTextWordWrap;
		RememberedFolderSelectionCount = FolderSelectionMemoryService.Instance.RememberedFolderCount;
		SelectedLogVerbosity = src.LogVerbosity;
		SelectedLogRetentionDays = src.LogRetentionDays is 7 or 14 or 30 or 90 ? src.LogRetentionDays : 30;
		ApplyLogCategoriesMask(src.EnabledLogCategories);
		RefreshLogPreviewAndStats();
		ConfirmDragDrop = src.ConfirmDragDrop;
		IncludeSystemShellNewItems = src.IncludeSystemShellNewItems;
		ShowTopmostButtonInTitleBar = src.ShowTopmostButtonInTitleBar;
		ShowSidebarTree = src.ShowSidebarTree;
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
		EnableCustomHideRules = src.EnableCustomHideRules;
		LoadCustomHideRuleModels(src.CustomHideRules ?? AppSettingsService.Instance.Model.CustomHideRules);
		LoadPathAliasModels(src.PathAliases ?? AppSettingsService.Instance.Model.PathAliases);
		SelectedIconStyleMode = Enum.IsDefined(src.IconStyleMode)
			? src.IconStyleMode
			: FileIconStyleMode.SystemNative;
		EnableCustomIconRules = src.EnableCustomIconRules;
		LoadCustomIconRuleModels(src.CustomIconRules ?? AppSettingsService.Instance.Model.CustomIconRules);
		RenameTabCyclesAdjacentItem = src.RenameTabCyclesAdjacentItem;
		SelectedCompareMode = src.CompareMode;
		SelectedExternalCompareTool = src.ExternalCompareToolPreset;
		CustomExternalCompareToolPath = src.CustomExternalCompareToolPath ?? string.Empty;
		CustomExternalCompareToolArgs = string.IsNullOrWhiteSpace(src.CustomExternalCompareToolArgs)
			? FileCompareService.DefaultCustomToolArgs
			: src.CustomExternalCompareToolArgs;
		SelectedTerminal = src.DefaultTerminal == TerminalKind.AutoPreferred
			? TerminalKind.WindowsTerminal
			: src.DefaultTerminal;

		SelectedSizeUnitMode = src.SizeUnitMode;
		SelectedStatusBarSizeUnitMode = src.StatusBarSizeUnitMode;
		SelectedSizeGraphicStyle = src.SizeGraphicStyle;
		SelectedColumnClickSortOrder = src.ColumnClickSortOrder;
		ShowFolderFileCount = src.ShowFolderFileCount;
		CacheFolderSizes = src.CacheFolderSizes;
		AutoCalculateFolderSizes = src.AutoCalculateFolderSizes;

		EnableColorFilters = src.EnableColorFilters;
		ApplyColorFilterToFileList = src.ApplyColorFilterToFileList;
		ApplyColorFilterToFolderTree = src.ApplyColorFilterToFolderTree;
		ShowTreeActivePathLine = src.ShowTreeActivePathLine;
		IndependentTreePerTab = src.IndependentTreePerTab;
		AutoSyncTreeOnNavigation = src.AutoSyncTreeOnNavigation;
		AutoCollapseUnrelatedTreeNodes = src.AutoCollapseUnrelatedTreeNodes;
		AutoCollapseCurrentTreeNodeChildren = src.AutoCollapseCurrentTreeNodeChildren;
		SelectedPreviewPaneDockPosition = src.PreviewPaneDockPosition;
		SelectedNonGitDockBehavior = src.NonGitDockBehavior;
		enablePluginSystem = src.EnablePluginSystem;
		RaisePropertyChanged(nameof(EnablePluginSystem));
		RefreshPluginsView();
		int initialHexBytes = src.BinaryHexPreviewBytes > 0
			? Math.Clamp(src.BinaryHexPreviewBytes, FilePreviewService.MinBinaryHexPreviewBytes, FilePreviewService.MaxBinaryHexPreviewStepBytes)
			: FilePreviewService.DefaultBinaryHexPreviewBytes;
		BinaryHexPreviewBytesText = initialHexBytes.ToString(CultureInfo.InvariantCulture);
		InitializeShortcutEntries(src.CustomShortcuts ?? AppSettingsService.Instance.Model.CustomShortcuts);
		TreeActivePathLineColorHex = (src.TreeActivePathLineColorHex ?? string.Empty).Trim();
		ShowTreeRecentLocations = src.ShowTreeRecentLocations;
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

		EnableNtfsMftIndex = src.EnableNtfsMftIndex;
		AutoLaunchNtfsIndexerOnStartup = src.AutoLaunchNtfsIndexerOnStartup;
		KeepNtfsIndexerResident = src.KeepNtfsIndexerResident;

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
		SelectedThumbnailStretchMode = src.ThumbnailStretchMode;
		EnableThumbnailDiskCache = src.EnableThumbnailDiskCache;
		CacheThumbnailsLocalDisk = src.CacheThumbnailsLocalDisk;
		CacheThumbnailsRemovableAndNetwork = src.CacheThumbnailsRemovableAndNetwork;
		CacheThumbnailsSearchResults = src.CacheThumbnailsSearchResults;
		CustomThumbnailCacheDirectory = src.CustomThumbnailCacheDirectory ?? string.Empty;
		PreGenerateAllThumbnailsInFolder = src.PreGenerateAllThumbnailsInFolder;
		ShowThumbnailDimensionBadge = src.ShowThumbnailDimensionBadge;
		ShowThumbnailTypeIconOverlay = src.ShowThumbnailTypeIconOverlay;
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

		ShowQuickAccessInTree = src.ShowQuickAccessInTree;
		ShowRecycleBinInTree = src.ShowRecycleBinInTree;
		ThisPcShowSystemFoldersInView = src.ThisPcShowSystemFoldersInView;
		ThisPcSkipNetworkDriveSpaceProbe = src.ThisPcSkipNetworkDriveSpaceProbe;
		ThisPcShowVolumeSerial = src.ThisPcShowVolumeSerial;
		ThisPcShowUsedPercentage = src.ThisPcShowUsedPercentage;
		ThisPcShowClusterSize = src.ThisPcShowClusterSize;
		ThisPcLargeTilesMode = src.ThisPcLargeTilesMode;
		ThisPcShowTotalStorageInStatusBar = src.ThisPcShowTotalStorageInStatusBar;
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
			string scopeBadge = string.Equals(currentGroupTitle, "目录空白处", StringComparison.Ordinal)
				? "背景菜单"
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
		snap.Theme = SelectedTheme;
		snap.ListFontSize = SelectedFontSize;
		snap.ShowHiddenItems = ShowHiddenItems;
		snap.ShowProtectedSystemFiles = ShowProtectedSystemFiles;
		snap.ConfirmDragDrop = ConfirmDragDrop;
		snap.DefaultTerminal = SelectedTerminal;
		snap.SizeUnitMode = SelectedSizeUnitMode;
		snap.StatusBarSizeUnitMode = SelectedStatusBarSizeUnitMode;
		snap.SizeGraphicStyle = SelectedSizeGraphicStyle;
		snap.ShowFolderFileCount = ShowFolderFileCount;
		snap.CacheFolderSizes = CacheFolderSizes;
		snap.AutoCalculateFolderSizes = AutoCalculateFolderSizes;
		snap.EnableColorFilters = EnableColorFilters;
		snap.ApplyColorFilterToFileList = ApplyColorFilterToFileList;
		snap.ApplyColorFilterToFolderTree = ApplyColorFilterToFolderTree;
		snap.ColorFilterRules = exportedRules;
		snap.ColorFilterRulesInitialized = true;
		snap.ShowTreeActivePathLine = ShowTreeActivePathLine;
		snap.TreeActivePathLineColorHex = TreeActivePathLineColorHex;
		snap.EnableNtfsMftIndex = EnableNtfsMftIndex;
		snap.AutoLaunchNtfsIndexerOnStartup = AutoLaunchNtfsIndexerOnStartup;
		snap.KeepNtfsIndexerResident = KeepNtfsIndexerResident;
		snap.LastSettingsCategoryKey = SelectedCategoryKey;
		snap.DefaultDirectoryView = exportedDirView;
		snap.DefaultThisPcView = editingDefaultThisPcView.Clone();
		snap.FolderViewRules = exportedFolderViews;
		snap.ThumbnailSizePresets = exportedThumbPresets;
		snap.ThumbnailCardSize = exportedDirView.ThumbnailCardSize;
		snap.ThumbnailCardHeight = exportedDirView.ThumbnailCardHeight;
		snap.ThumbnailStretchMode = SelectedThumbnailStretchMode;
		snap.EnableThumbnailDiskCache = EnableThumbnailDiskCache;
		snap.CacheThumbnailsLocalDisk = CacheThumbnailsLocalDisk;
		snap.CacheThumbnailsRemovableAndNetwork = CacheThumbnailsRemovableAndNetwork;
		snap.CacheThumbnailsSearchResults = CacheThumbnailsSearchResults;
		snap.CustomThumbnailCacheDirectory = (CustomThumbnailCacheDirectory ?? string.Empty).Trim();
		snap.PreGenerateAllThumbnailsInFolder = PreGenerateAllThumbnailsInFolder;
		snap.ShowThumbnailDimensionBadge = ShowThumbnailDimensionBadge;
		snap.ShowThumbnailTypeIconOverlay = ShowThumbnailTypeIconOverlay;
		snap.WaterfallOrientation = SelectedWaterfallOrientation;
		snap.WaterfallLabelMode = SelectedWaterfallLabelMode;
		snap.WaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(SelectedWaterfallBaseSize);
		snap.WaterfallGifPlaybackMode = SelectedWaterfallGifPlaybackMode;
		snap.WaterfallVideoPlaybackMode = SelectedWaterfallVideoPlaybackMode;
		snap.UiSpacing = exportedSpacing;
		snap.ShowQuickAccessInTree = ShowQuickAccessInTree;
		snap.ShowRecycleBinInTree = ShowRecycleBinInTree;
		snap.ThisPcShowSystemFoldersInView = ThisPcShowSystemFoldersInView;
		snap.ThisPcSkipNetworkDriveSpaceProbe = ThisPcSkipNetworkDriveSpaceProbe;
		snap.ThisPcShowVolumeSerial = ThisPcShowVolumeSerial;
		snap.ThisPcShowUsedPercentage = ThisPcShowUsedPercentage;
		snap.ThisPcShowClusterSize = ThisPcShowClusterSize;
		snap.ThisPcLargeTilesMode = ThisPcLargeTilesMode;
		snap.ThisPcShowTotalStorageInStatusBar = ThisPcShowTotalStorageInStatusBar;
		snap.ThisPcSystemFolders = exportedSysTree;
		snap.PreviewPaneDockPosition = SelectedPreviewPaneDockPosition;
		snap.NonGitDockBehavior = SelectedNonGitDockBehavior;
		snap.EnablePluginSystem = EnablePluginSystem;
		snap.CustomShortcuts = KeyboardShortcutService.BuildOverridesDictionary(CollectEffectiveShortcuts());
		snap.RememberFolderSelection = RememberFolderSelection;
		snap.LogVerbosity = SelectedLogVerbosity;
		snap.EnabledLogCategories = CollectSelectedLogCategoriesMask();
		snap.LogRetentionDays = SelectedLogRetentionDays <= 0 ? 30 : SelectedLogRetentionDays;
		snap.LogSettingsInitialized = true;
		snap.BinaryHexPreviewBytes = TryParseBinaryHexPreviewBytes(BinaryHexPreviewBytesText, out int resolvedHexBytes)
			? resolvedHexBytes
			: Math.Clamp(AppSettingsService.Instance.Model.BinaryHexPreviewBytes, FilePreviewService.MinBinaryHexPreviewBytes, FilePreviewService.MaxBinaryHexPreviewStepBytes);
		snap.RenameTabCyclesAdjacentItem = RenameTabCyclesAdjacentItem;
		snap.EnableStatusBarQuickActions = EnableStatusBarQuickActions;
		snap.PreviewTextWordWrap = PreviewTextWordWrap;
		snap.CompareMode = SelectedCompareMode;
		snap.ExternalCompareToolPreset = SelectedExternalCompareTool;
		snap.CustomExternalCompareToolPath = (CustomExternalCompareToolPath ?? string.Empty).Trim();
		snap.CustomExternalCompareToolArgs = string.IsNullOrWhiteSpace(CustomExternalCompareToolArgs)
			? FileCompareService.DefaultCustomToolArgs
			: CustomExternalCompareToolArgs.Trim();
		snap.ColumnClickSortOrder = SelectedColumnClickSortOrder;
		snap.DetailsGridLines = SelectedDetailsGridLines;
		snap.ShowAlternatingRowColors = ShowAlternatingRowColors;
		snap.IndependentTreePerTab = IndependentTreePerTab;
		snap.IncludeSystemShellNewItems = IncludeSystemShellNewItems;
		snap.ShowTopmostButtonInTitleBar = ShowTopmostButtonInTitleBar;
		snap.ShowSidebarTree = ShowSidebarTree;
		snap.TabStripButtonsPosition = SelectedTabStripButtonsPosition;
		snap.TabAnimationStyle = SelectedTabAnimationStyle;
		snap.LastTabCloseBehavior = SelectedLastTabCloseBehavior;
		snap.CommandBarPlacement = SelectedCommandBarPlacement;
		snap.StatusBarSpanMode = SelectedStatusBarSpanMode;
		snap.EnableCustomHideRules = EnableCustomHideRules;
		snap.CustomHideRules = exportedHideRules;
		snap.CustomHideRulesInitialized = true;
		snap.AutoSyncTreeOnNavigation = AutoSyncTreeOnNavigation;
		snap.AutoCollapseUnrelatedTreeNodes = AutoCollapseUnrelatedTreeNodes;
		snap.AutoCollapseCurrentTreeNodeChildren = AutoCollapseCurrentTreeNodeChildren;
		snap.OpenFoldersInNewTabFromSearchTab = OpenFoldersInNewTabFromSearchTab;
		snap.IconStyleMode = SelectedIconStyleMode;
		snap.EnableCustomIconRules = EnableCustomIconRules;
		snap.CustomIconRules = exportedIconRules;
		snap.CustomIconRulesInitialized = true;
		snap.ShowTreeRecentLocations = ShowTreeRecentLocations;
		snap.TreeRecentIndicatorStyle = SelectedTreeRecentIndicatorStyle;
		snap.TreeRecentIndicatorColorHex = TreeRecentIndicatorColorHex;
		snap.RecentVisitedLocationsMaxCount = SelectedRecentVisitedMaxCount;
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
