using DevExpress.Mvvm;
using RW.Common.WPF.Helpers;
using RW.Icons;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.NtfsIndex;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Framework.ViewModelServices;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SimpleFileExplorer.Views.Dialogs;

public partial class SettingsDialog : UserControl {
	public SettingsDialog() {
		InitializeComponent();
		DataContext = new SettingsDialogViewModel();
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
}

internal static class SettingsCategoryKeys {
	public const string TreeAndList = "TreeAndList";
	public const string SizeAndSort = "SizeAndSort";
	public const string NtfsIndex = "NtfsIndex";
	public const string FileOperations = "FileOperations";
	public const string Terminal = "Terminal";
	public const string ThemeAndFont = "ThemeAndFont";
	public const string ColorFilters = "ColorFilters";
}

internal sealed class NtfsVolumeRowViewModel {
	public required string DriveRoot { get; init; }
	public required string StatusText { get; init; }
	public required string FileCountText { get; init; }
	public required string DirectoryCountText { get; init; }
	public required string ScanDurationText { get; init; }
	public required string UsnStateText { get; init; }
	public required bool IsReady { get; init; }
}

internal sealed record SettingChoiceItem<TValue>(TValue Value, string Label);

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

	public double RowContentOpacity => IsEnabled ? 1.0 : 0.48;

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
			finalFg = !hasBg
				? ColorHexHelper.EnsureReadableOnThemeSurface(fg, isDark)
				: fg;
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

internal sealed record SettingsDialogResult(
	AppTheme Theme,
	int ListFontSize,
	bool ShowHiddenItems,
	bool ShowProtectedSystemFiles,
	bool ConfirmDragDrop,
	TerminalKind DefaultTerminal,
	FileSizeUnitMode SizeUnitMode = FileSizeUnitMode.KbCeiling,
	SizeGraphicStyle SizeGraphicStyle = SizeGraphicStyle.MagnitudeBlocks,
	bool ShowFolderFileCount = true,
	bool CacheFolderSizes = true,
	bool AutoCalculateFolderSizes = false,
	bool EnableColorFilters = true,
	bool ApplyColorFilterToFileList = true,
	bool ApplyColorFilterToFolderTree = true,
	IReadOnlyList<ColorFilterRuleModel>? ColorFilterRules = null,
	bool ShowTreeActivePathLine = true,
	string TreeActivePathLineColorHex = "#D946EF",
	bool EnableNtfsMftIndex = false,
	bool AutoLaunchNtfsIndexerOnStartup = true,
	bool KeepNtfsIndexerResident = true,
	string LastCategoryKey = SettingsCategoryKeys.ColorFilters
);

internal sealed record SettingsDialogParameter(
	AppTheme Theme,
	int ListFontSize,
	bool ShowHiddenItems,
	bool ShowProtectedSystemFiles,
	bool ConfirmDragDrop,
	TerminalKind DefaultTerminal,
	FileSizeUnitMode SizeUnitMode = FileSizeUnitMode.KbCeiling,
	SizeGraphicStyle SizeGraphicStyle = SizeGraphicStyle.MagnitudeBlocks,
	bool ShowFolderFileCount = true,
	bool CacheFolderSizes = true,
	bool AutoCalculateFolderSizes = false,
	bool EnableColorFilters = true,
	bool ApplyColorFilterToFileList = true,
	bool ApplyColorFilterToFolderTree = true,
	IReadOnlyList<ColorFilterRuleModel>? ColorFilterRules = null,
	bool ShowTreeActivePathLine = true,
	string TreeActivePathLineColorHex = "#D946EF",
	bool EnableNtfsMftIndex = false,
	bool AutoLaunchNtfsIndexerOnStartup = true,
	bool KeepNtfsIndexerResident = true,
	string InitialCategoryKey = SettingsCategoryKeys.ColorFilters,
	Action<SettingsDialogResult>? ApplyCallback = null
) {
	public SettingsDialogResult? Result { get; set; }
}

internal sealed class SettingsDialogViewModel : DialogViewModel<SettingsDialogParameter> {
	private static readonly IReadOnlyList<SettingChoiceItem<AppTheme>> BuiltInThemeOptions = [
		new SettingChoiceItem<AppTheme>(AppTheme.Dark, "深色主题"),
		new SettingChoiceItem<AppTheme>(AppTheme.Light, "浅色主题"),
		new SettingChoiceItem<AppTheme>(AppTheme.System, "跟随 Windows 系统"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<int>> BuiltInFontSizeOptions = [
		new SettingChoiceItem<int>(12, "12 px（紧凑高密度）"),
		new SettingChoiceItem<int>(14, "14 px（标准推荐）"),
		new SettingChoiceItem<int>(16, "16 px（舒适大字）"),
		new SettingChoiceItem<int>(18, "18 px"),
		new SettingChoiceItem<int>(20, "20 px"),
		new SettingChoiceItem<int>(24, "24 px"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<TerminalKind>> BuiltInTerminalOptions = [
		new SettingChoiceItem<TerminalKind>(TerminalKind.WindowsTerminal, "Windows Terminal (wt.exe)"),
		new SettingChoiceItem<TerminalKind>(TerminalKind.PowerShell, "Windows PowerShell"),
		new SettingChoiceItem<TerminalKind>(TerminalKind.CommandPrompt, "命令提示符 (cmd.exe)"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<FileSizeUnitMode>> BuiltInSizeUnitOptions = [
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.KbCeiling, "KB (向上取整，千分位)"),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.Dynamic, "动态自适应 (B / KB / MB / GB)"),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.DynamicRounded, "动态取整 (无小数)"),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.BytesFormatted, "字节 (千分位 B)"),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.RawBytes, "原始字节数"),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.FixedKb, "固定单位：KB"),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.FixedMb, "固定单位：MB"),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.FixedGb, "固定单位：GB"),
		new SettingChoiceItem<FileSizeUnitMode>(FileSizeUnitMode.FixedTb, "固定单位：TB"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<SizeGraphicStyle>> BuiltInSizeGraphicOptions = [
		new SettingChoiceItem<SizeGraphicStyle>(SizeGraphicStyle.MagnitudeBlocks, "数量级小方块 (■■▣)"),
		new SettingChoiceItem<SizeGraphicStyle>(SizeGraphicStyle.RelativeBar, "当前目录占比条"),
		new SettingChoiceItem<SizeGraphicStyle>(SizeGraphicStyle.None, "无图形"),
	];

	private readonly List<(string GroupKey, string GroupTitle, IconNameEnum GroupIcon, SettingsNavNode Leaf)> allNavLeaves;
	private readonly HashSet<string> collapsedGroupKeys = new(StringComparer.Ordinal);
	private readonly DialogCommand applyDialogCommand;
	private readonly DialogCommand confirmDialogCommand;
	private readonly DialogCommand cancelDialogCommand;
	private Window? hostWindow;

	public IDialogServiceEx ColorPickerDialog => GetService<IDialogServiceEx>(nameof(ColorPickerDialog));

	public IDialogServiceEx ColorFilterRuleDialog => GetService<IDialogServiceEx>(nameof(ColorFilterRuleDialog));

	public override DialogWindowParameter DialogWindowParameter { get; } = new(
		WindowStartupLocation: WindowStartupLocation.CenterOwner,
		ResizeMode: ResizeMode.CanResize,
		SizeToContent: SizeToContent.Manual
	);

	public IReadOnlyList<SettingChoiceItem<AppTheme>> ThemeOptions => BuiltInThemeOptions;

	public IReadOnlyList<SettingChoiceItem<int>> FontSizeOptions => BuiltInFontSizeOptions;

	public IReadOnlyList<SettingChoiceItem<TerminalKind>> TerminalOptions => BuiltInTerminalOptions;

	public IReadOnlyList<SettingChoiceItem<FileSizeUnitMode>> SizeUnitOptions => BuiltInSizeUnitOptions;

	public IReadOnlyList<SettingChoiceItem<SizeGraphicStyle>> SizeGraphicOptions => BuiltInSizeGraphicOptions;

	public ObservableCollection<SettingsNavNode> VisibleNavigationNodes { get; } = [];

	public ObservableCollection<ColorFilterRuleItemViewModel> ColorRules { get; } = [];

	public ObservableCollection<NtfsVolumeRowViewModel> NtfsVolumes { get; } = [];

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
			}
		}
	}

	public Visibility PageTreeAndListVisibility => SelectedCategoryKey == SettingsCategoryKeys.TreeAndList ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageSizeAndSortVisibility => SelectedCategoryKey == SettingsCategoryKeys.SizeAndSort ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageNtfsIndexVisibility => SelectedCategoryKey == SettingsCategoryKeys.NtfsIndex ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageFileOperationsVisibility => SelectedCategoryKey == SettingsCategoryKeys.FileOperations ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageTerminalVisibility => SelectedCategoryKey == SettingsCategoryKeys.Terminal ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageThemeAndFontVisibility => SelectedCategoryKey == SettingsCategoryKeys.ThemeAndFont ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PageColorFiltersVisibility => SelectedCategoryKey == SettingsCategoryKeys.ColorFilters ? Visibility.Visible : Visibility.Collapsed;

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

	public bool ConfirmDragDrop {
		get => GetProperty(() => ConfirmDragDrop);
		set => SetProperty(() => ConfirmDragDrop, value);
	}

	public TerminalKind SelectedTerminal {
		get => GetProperty(() => SelectedTerminal);
		set => SetProperty(() => SelectedTerminal, value);
	}

	public FileSizeUnitMode SelectedSizeUnitMode {
		get => GetProperty(() => SelectedSizeUnitMode);
		set => SetProperty(() => SelectedSizeUnitMode, value);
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
			return count > 0 ? $"清除全部文件夹大小缓存 ({count:N0} 条)" : "文件夹大小缓存已为空";
		}
	}

	public bool ShowTreeActivePathLine {
		get => GetProperty(() => ShowTreeActivePathLine);
		set => SetProperty(() => ShowTreeActivePathLine, value);
	}

	public string TreeActivePathLineColorHex {
		get => GetProperty(() => TreeActivePathLineColorHex) ?? "#D946EF";
		set {
			if (SetProperty(() => TreeActivePathLineColorHex, value)) {
				RaisePropertyChanged(nameof(TreePathLinePreviewBrush));
			}
		}
	}

	public SolidColorBrush TreePathLinePreviewBrush {
		get {
			Color c = ColorHexHelper.TryParseHexColor(TreeActivePathLineColorHex, out Color parsed)
				? parsed
				: Color.FromRgb(217, 70, 239);
			return FileNameColorFilterService.Instance.GetFrozenBrush(c);
		}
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

	public bool IsNtfsOperationBusy {
		get => GetProperty(() => IsNtfsOperationBusy);
		private set {
			if (SetProperty(() => IsNtfsOperationBusy, value)) {
				RaisePropertyChanged(nameof(CanStartNtfsDaemon));
				RaisePropertyChanged(nameof(CanControlRunningNtfsDaemon));
				StartOrConnectNtfsDaemonCommand.RaiseCanExecuteChanged();
				StopNtfsDaemonCommand.RaiseCanExecuteChanged();
				RebuildNtfsIndexCommand.RaiseCanExecuteChanged();
				RefreshNtfsStatusCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public bool CanStartNtfsDaemon => !IsNtfsDaemonConnected && !IsNtfsOperationBusy;

	public bool CanControlRunningNtfsDaemon => IsNtfsDaemonConnected && !IsNtfsOperationBusy;

	public string NtfsDaemonStatusText {
		get => GetProperty(() => NtfsDaemonStatusText) ?? "未运行（当前使用常规 Win32 扫描回退）";
		private set => SetProperty(() => NtfsDaemonStatusText, value);
	}

	public Visibility NtfsEmptyVolumesVisibility => NtfsVolumes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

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

	private async Task StartOrConnectNtfsDaemonCoreAsync() {
		if (IsNtfsOperationBusy) {
			return;
		}
		IsNtfsOperationBusy = true;
		NtfsDaemonStatusText = "正在连接或请求启动提权索引守护进程 (UAC)...";
		try {
			EnableNtfsMftIndex = true;
			AppSettingsService.Instance.Model.EnableNtfsMftIndex = true;
			AppSettingsService.Instance.Model.KeepNtfsIndexerResident = KeepNtfsIndexerResident;
			bool ok = await NtfsIndexClientService.Instance.StartOrConnectDaemonAsync(allowUacPrompt: true);
			await QueryAndPopulateNtfsStatusAsync();
			if (!ok && !IsNtfsDaemonConnected) {
				NtfsDaemonStatusText = "未能启动提权索引守护进程（可能已取消 UAC，当前自动回退至常规 Win32 扫描）";
			}
		} finally {
			IsNtfsOperationBusy = false;
		}
	}

	private async Task StopNtfsDaemonCoreAsync() {
		if (IsNtfsOperationBusy) {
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

	private void ApplyNtfsStatusSnapshotOnUi(NtfsIndexerStatusSnapshot snap) {
		NtfsVolumes.Clear();
		if (!snap.IsConnected) {
			IsNtfsDaemonConnected = false;
			NtfsDaemonStatusText = "后台索引进程未运行（当前使用常规 Win32 扫描回退）";
			RaisePropertyChanged(nameof(NtfsEmptyVolumesVisibility));
			return;
		}

		IsNtfsDaemonConnected = true;
		string memText = FileFormatHelper.FormatSize(snap.MemoryWorkingSetBytes);
		NtfsDaemonStatusText = $"已连接后台提权索引器 (PID {snap.DaemonPid} · {snap.ReadyVolumeCount}/{snap.Volumes.Count} 卷就绪 · {snap.TotalIndexedFiles:N0} 文件 / {snap.TotalIndexedDirectories:N0} 目录 · 内存 {memText})";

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
		ColorPickerDialogParameter param = new("选择目录树追踪线颜色", TreeActivePathLineColorHex);
		if (ColorPickerDialog.ShowOKCancel(this, param) && !string.IsNullOrEmpty(param.ResultHexColor)) {
			TreeActivePathLineColorHex = param.ResultHexColor;
		}
	});

	public IDelegateCommand ResetTreePathLineColorCommand => field ??= new DelegateCommand(() => {
		TreeActivePathLineColorHex = "#D946EF";
	});

	public IDelegateCommand ClearAllFolderSizeCacheCommand => field ??= new DelegateCommand(() => {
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
		LoadRuleModels(ColorFilterRuleModel.CreateDefaultRules());
	});

	public IDelegateCommand ApplyCommand { get; }

	public IDelegateCommand ConfirmCommand { get; }

	public IDelegateCommand CancelCommand { get; }

	public SettingsDialogViewModel() {
		DialogTitle = "配置 - Simple File Explorer";

		ApplyCommand = new DelegateCommand<DialogCommandResult>(OnApplyClicked);
		ConfirmCommand = new DelegateCommand<DialogCommandResult>(OnConfirmClicked);
		CancelCommand = new DelegateCommand<DialogCommandResult>(OnCancelClicked);

		applyDialogCommand = new DialogCommand("Apply", "应用", ApplyCommand);
		confirmDialogCommand = new DialogCommand(MessageBoxResult.OK, "确定", ConfirmCommand) {
			IsPrimary = true,
		};
		cancelDialogCommand = new DialogCommand(MessageBoxResult.Cancel, "取消", CancelCommand);

		allNavLeaves = [
			("General", "常规", IconNameEnum.Options_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.TreeAndList,
				GroupKey = "General",
				Title = "目录树和列表",
				IsGroupHeader = false,
				Icon = IconNameEnum.FolderList_Regular,
				SearchKeywords = "隐藏文件 系统文件 目录树 引导线 追踪线 洋红 hidden system tree line",
			}),
			("General", "常规", IconNameEnum.Options_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.SizeAndSort,
				GroupKey = "General",
				Title = "大小与排序",
				IsGroupHeader = false,
				Icon = IconNameEnum.DataBarVertical_Regular,
				SearchKeywords = "文件夹大小 Shift+F5 数量级小方块 占比条 单位 KB MB GB 缓存 文件数 size unit cache",
			}),
			("General", "常规", IconNameEnum.Options_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.NtfsIndex,
				GroupKey = "General",
				Title = "NTFS 秒级索引",
				IsGroupHeader = false,
				Icon = IconNameEnum.DatabaseLightning_Regular,
				SearchKeywords = "NTFS MFT USN Journal 秒级索引 全盘搜索 0ms 文件夹大小 提权 UIPI Everything WizTree index",
			}),
			("General", "常规", IconNameEnum.Options_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.FileOperations,
				GroupKey = "General",
				Title = "文件操作与安全",
				IsGroupHeader = false,
				Icon = IconNameEnum.ShieldCheckmark_Regular,
				SearchKeywords = "拖拽 复制 移动 二次确认 撤销 IFileOperation drag drop confirm",
			}),
			("General", "常规", IconNameEnum.Options_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.Terminal,
				GroupKey = "General",
				Title = "终端与系统集成",
				IsGroupHeader = false,
				Icon = IconNameEnum.WindowConsole_Regular,
				SearchKeywords = "终端 命令行 Windows Terminal PowerShell CMD wt",
			}),
			("Appearance", "颜色和风格", IconNameEnum.Color_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.ThemeAndFont,
				GroupKey = "Appearance",
				Title = "主题与字体",
				IsGroupHeader = false,
				Icon = IconNameEnum.DarkTheme_Regular,
				SearchKeywords = "深色主题 浅色主题 跟随系统 字号 字体 缩放 theme dark light font",
			}),
			("Appearance", "颜色和风格", IconNameEnum.Color_Regular, new SettingsNavNode {
				Key = SettingsCategoryKeys.ColorFilters,
				GroupKey = "Appearance",
				Title = "颜色过滤器",
				IsGroupHeader = false,
				Icon = IconNameEnum.PaintBrush_Regular,
				SearchKeywords = "颜色过滤器 文件名着色 空文件夹 叶目录 扩展名 圆角矩形 背景色 color filter rule",
			}),
		];

		SelectedTheme = AppTheme.Dark;
		SelectedFontSize = 14;
		SelectedTerminal = TerminalKind.WindowsTerminal;
		SelectedSizeUnitMode = FileSizeUnitMode.KbCeiling;
		SelectedSizeGraphicStyle = SizeGraphicStyle.MagnitudeBlocks;
		ShowFolderFileCount = true;
		CacheFolderSizes = true;
		EnableColorFilters = true;
		ApplyColorFilterToFileList = true;
		ApplyColorFilterToFolderTree = true;
		ShowTreeActivePathLine = true;
		TreeActivePathLineColorHex = "#D946EF";

		ColorRules.CollectionChanged += (_, _) => RaisePropertyChanged(nameof(EmptyRulesVisibility));
		RebuildVisibleNavigationTree(autoSelectFirstMatch: false);
		SelectedCategoryKey = SettingsCategoryKeys.ColorFilters;
		LoadRuleModels(ColorFilterRuleModel.CreateDefaultRules());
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
		base.OnWindowClosed();
		PersistDialogGeometryQuietly();
	}

	protected override void OnInitialized() {
		if (Parameter is null) {
			return;
		}

		SelectedTheme = Parameter.Theme;
		SelectedFontSize = Parameter.ListFontSize;
		ShowHiddenItems = Parameter.ShowHiddenItems;
		ShowProtectedSystemFiles = Parameter.ShowProtectedSystemFiles;
		ConfirmDragDrop = Parameter.ConfirmDragDrop;
		SelectedTerminal = Parameter.DefaultTerminal == TerminalKind.AutoPreferred
			? TerminalKind.WindowsTerminal
			: Parameter.DefaultTerminal;

		SelectedSizeUnitMode = Parameter.SizeUnitMode;
		SelectedSizeGraphicStyle = Parameter.SizeGraphicStyle;
		ShowFolderFileCount = Parameter.ShowFolderFileCount;
		CacheFolderSizes = Parameter.CacheFolderSizes;
		AutoCalculateFolderSizes = Parameter.AutoCalculateFolderSizes;

		EnableColorFilters = Parameter.EnableColorFilters;
		ApplyColorFilterToFileList = Parameter.ApplyColorFilterToFileList;
		ApplyColorFilterToFolderTree = Parameter.ApplyColorFilterToFolderTree;
		ShowTreeActivePathLine = Parameter.ShowTreeActivePathLine;
		TreeActivePathLineColorHex = string.IsNullOrWhiteSpace(Parameter.TreeActivePathLineColorHex)
			? "#D946EF"
			: Parameter.TreeActivePathLineColorHex;

		EnableNtfsMftIndex = Parameter.EnableNtfsMftIndex;
		AutoLaunchNtfsIndexerOnStartup = Parameter.AutoLaunchNtfsIndexerOnStartup;
		KeepNtfsIndexerResident = Parameter.KeepNtfsIndexerResident;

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

	private ColorFilterRuleItemViewModel CreateRuleItemVm(ColorFilterRuleModel model) {
		return new ColorFilterRuleItemViewModel(model);
	}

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
				if (lastLeafInGroup is not null) {
					lastLeafInGroup.IsLastInGroup = true;
					lastLeafInGroup = null;
				}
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

		if (lastLeafInGroup is not null) {
			lastLeafInGroup.IsLastInGroup = true;
		}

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
		RaisePropertyChanged(nameof(PageSizeAndSortVisibility));
		RaisePropertyChanged(nameof(PageNtfsIndexVisibility));
		RaisePropertyChanged(nameof(PageFileOperationsVisibility));
		RaisePropertyChanged(nameof(PageTerminalVisibility));
		RaisePropertyChanged(nameof(PageThemeAndFontVisibility));
		RaisePropertyChanged(nameof(PageColorFiltersVisibility));
	}

	public SettingsDialogResult BuildCurrentSnapshot() {
		List<ColorFilterRuleModel> exportedRules = new(ColorRules.Count);
		foreach (ColorFilterRuleItemViewModel item in ColorRules) {
			exportedRules.Add(item.ToModel());
		}

		return new SettingsDialogResult(
			Theme: SelectedTheme,
			ListFontSize: SelectedFontSize,
			ShowHiddenItems: ShowHiddenItems,
			ShowProtectedSystemFiles: ShowProtectedSystemFiles,
			ConfirmDragDrop: ConfirmDragDrop,
			DefaultTerminal: SelectedTerminal,
			SizeUnitMode: SelectedSizeUnitMode,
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
			LastCategoryKey: SelectedCategoryKey
		);
	}

	private void OnApplyClicked(DialogCommandResult result) {
		result.CloseWindow = false;
		result.DialogResultFlag = null;
		PersistDialogGeometryQuietly();

		SettingsDialogResult snapshot = BuildCurrentSnapshot();
		Parameter?.ApplyCallback?.Invoke(snapshot);
		RefreshAllRulePreviews();
	}

	private void OnConfirmClicked(DialogCommandResult result) {
		PersistDialogGeometryQuietly();
		SettingsDialogResult snapshot = BuildCurrentSnapshot();
		if (Parameter is not null) {
			Parameter.Result = snapshot;
		}
		result.CloseWindow = true;
		result.DialogResultFlag = true;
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
