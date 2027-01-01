using DevExpress.Mvvm;
using Microsoft.Win32;
using RW.Icons;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace SimpleFileExplorer.Views.Dialogs;

public partial class FolderViewRuleDialog : UserControl {
	public FolderViewRuleDialog() {
		InitializeComponent();
		DataContext = new FolderViewRuleDialogViewModel();
	}
}

internal enum FolderViewEditKind : byte {
	CustomRule = 0,
	DefaultDirectoryProfile = 1,
	DefaultThisPcProfile = 2,
}

internal sealed record FolderViewRuleDialogParameter(
	FolderViewEditKind EditKind = FolderViewEditKind.CustomRule,
	FolderViewRuleModel? ExistingRule = null,
	DefaultFolderViewModel? ExistingDefaultProfile = null,
	string? SuggestedPattern = null,
	IReadOnlyList<ColumnStateSnapshot>? LiveWindowColumns = null
) {
	public FolderViewRuleModel? ResultRule { get; set; }

	public DefaultFolderViewModel? ResultDefaultProfile { get; set; }
}

internal sealed class FolderViewRuleDialogViewModel : DialogViewModelOkCancel<FolderViewRuleDialogParameter> {
	private static readonly IReadOnlyList<SettingChoiceItem<ExplorerViewMode>> DirectoryViewModes = [
		new SettingChoiceItem<ExplorerViewMode>(ExplorerViewMode.Details, "详细信息"),
		new SettingChoiceItem<ExplorerViewMode>(ExplorerViewMode.Thumbnails, "缩略图"),
		new SettingChoiceItem<ExplorerViewMode>(ExplorerViewMode.Waterfall, "瀑布流"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<ExplorerViewMode>> ThisPcViewModes = [
		new SettingChoiceItem<ExplorerViewMode>(ExplorerViewMode.Details, "详细信息"),
		new SettingChoiceItem<ExplorerViewMode>(ExplorerViewMode.Thumbnails, "缩略图"),
		new SettingChoiceItem<ExplorerViewMode>(ExplorerViewMode.ThisPcContentBars, "此电脑宽容量条"),
		new SettingChoiceItem<ExplorerViewMode>(ExplorerViewMode.ThisPcTiles, "此电脑多列磁贴"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<int>> BuiltInFontSizeChoices = [
		new SettingChoiceItem<int>(12, "12 px 紧凑"),
		new SettingChoiceItem<int>(14, "14 px 标准"),
		new SettingChoiceItem<int>(16, "16 px 舒适"),
		new SettingChoiceItem<int>(18, "18 px"),
		new SettingChoiceItem<int>(20, "20 px"),
		new SettingChoiceItem<int>(24, "24 px"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<int>> BuiltInWaterfallSizeChoices = [
		new SettingChoiceItem<int>(120, "120 px 极紧凑"),
		new SettingChoiceItem<int>(160, "160 px 紧凑"),
		new SettingChoiceItem<int>(200, "200 px 标准"),
		new SettingChoiceItem<int>(260, "260 px 舒适"),
		new SettingChoiceItem<int>(320, "320 px 宽大"),
		new SettingChoiceItem<int>(380, "380 px 特大"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<FileSortColumn>> BuiltInSortColumns = [
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.Name, "名称"),
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.ParentPath, "所在路径"),
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.ModifiedTime, "修改日期"),
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.CreatedTime, "创建日期"),
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.Type, "类型 / 文件系统"),
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.Extension, "扩展名"),
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.Size, "大小 / 总容量"),
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.DriveFreeSpace, "可用空间"),
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.ImageDimensions, "尺寸 / 比例"),
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.MediaDuration, "时长 / 码率"),
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.FileVersion, "文件版本"),
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.FileHash, "文件校验"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<FileGroupBy>> DirectoryGroupOptions = [
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.None, "不分组"),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.ParentDirectory, "所在文件夹"),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.ModifiedTime, "修改日期"),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.CreatedTime, "创建日期"),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.Type, "类型"),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.Size, "大小分级"),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.NameInitial, "名称首字母"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<int>> BuiltInBranchDepthOptions = [
		new SettingChoiceItem<int>(0, "深度: 不限"),
		new SettingChoiceItem<int>(1, "最多 1 层"),
		new SettingChoiceItem<int>(2, "最多 2 层"),
		new SettingChoiceItem<int>(3, "最多 3 层"),
		new SettingChoiceItem<int>(5, "最多 5 层"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<FileGroupBy>> ThisPcAndAllGroupOptions = [
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.None, "不分组"),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.DriveType, "驱动器类型"),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.ModifiedTime, "修改日期"),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.CreatedTime, "创建日期"),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.Type, "类型 / 文件系统"),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.Size, "大小 / 总容量"),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.NameInitial, "名称首字母"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<FolderRuleMatchScope>> BuiltInMatchScopeOptions = [
		new SettingChoiceItem<FolderRuleMatchScope>(FolderRuleMatchScope.ThisFolderOnly, "仅当前目录"),
		new SettingChoiceItem<FolderRuleMatchScope>(FolderRuleMatchScope.ThisFolderAndSubfolders, "当前及子文件夹"),
		new SettingChoiceItem<FolderRuleMatchScope>(FolderRuleMatchScope.SubfoldersOnly, "仅子文件夹（不含本目录）"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<bool>> BuiltInDirectionOptions = [
		new SettingChoiceItem<bool>(true, "升序 ↑"),
		new SettingChoiceItem<bool>(false, "降序 ↓"),
	];

	private FolderViewEditKind editKind = FolderViewEditKind.CustomRule;
	private string editingRuleId = Guid.NewGuid().ToString("N");
	private bool editingRuleIsEnabled = true;
	private int storedThumbnailSize = 208;
	private int storedThumbnailHeight = 150;
	private int storedWaterfallBaseSize = WaterfallViewLimits.DefaultBaseSize;
	private WaterfallOrientation storedWaterfallOrientation = WaterfallOrientation.Horizontal;
	private WaterfallLabelMode storedWaterfallLabelMode = WaterfallLabelMode.HoverOverlay;
	private ThumbnailStretchMode storedThumbnailStretchMode = ThumbnailStretchMode.UniformToFill;
	private int storedListFontSize = 14;
	private IReadOnlyList<SettingChoiceItem<int>> fontSizeOptions = BuiltInFontSizeChoices;
	private IReadOnlyList<SettingChoiceItem<string>> thumbnailSizeOptions = [];
	private IReadOnlyList<SettingChoiceItem<int>> waterfallSizeOptions = BuiltInWaterfallSizeChoices;
	private List<ColumnStateSnapshot> capturedColumns = [];
	private List<ColumnStateSnapshot> capturedBranchColumns = [];

	public IReadOnlyList<SettingChoiceItem<ExplorerViewMode>> ViewModeOptions =>
		editKind == FolderViewEditKind.DefaultThisPcProfile ? ThisPcViewModes : DirectoryViewModes;

	public IReadOnlyList<SettingChoiceItem<FileSortColumn>> SortColumnOptions => BuiltInSortColumns;

	public IReadOnlyList<SettingChoiceItem<FileGroupBy>> GroupByOptions =>
		editKind == FolderViewEditKind.DefaultThisPcProfile ? ThisPcAndAllGroupOptions : DirectoryGroupOptions;

	public IReadOnlyList<SettingChoiceItem<bool>> DirectionOptions => BuiltInDirectionOptions;

	public IReadOnlyList<SettingChoiceItem<int>> BranchDepthOptions => BuiltInBranchDepthOptions;

	public Visibility RulePatternSectionVisibility =>
		editKind == FolderViewEditKind.CustomRule ? Visibility.Visible : Visibility.Collapsed;

	public Visibility DefaultProfileHintVisibility =>
		editKind == FolderViewEditKind.CustomRule ? Visibility.Collapsed : Visibility.Visible;

	public bool CanToggleOverrideSwitches => editKind == FolderViewEditKind.CustomRule;

	public Visibility OverrideSwitchCheckBoxVisibility =>
		editKind == FolderViewEditKind.CustomRule ? Visibility.Visible : Visibility.Collapsed;

	public Visibility OverrideStaticLabelVisibility =>
		editKind == FolderViewEditKind.CustomRule ? Visibility.Collapsed : Visibility.Visible;

	public Visibility MatchCaseOptionVisibility =>
		MatchCase
		|| Pattern.Contains('*', StringComparison.Ordinal)
		|| Pattern.Contains(';', StringComparison.Ordinal)
		|| Pattern.TrimStart().StartsWith("regex:", StringComparison.OrdinalIgnoreCase)
			? Visibility.Visible
			: Visibility.Collapsed;

	public string DefaultProfileDescription => editKind == FolderViewEditKind.DefaultThisPcProfile
		? "设置进入“此电脑”时的默认视图样式、驱动器分组与排序基准。"
		: "设置未命中特定规则的普通文件夹的默认视图、列宽顺序与排序分组基准。";

	public string OverridesSectionHeader => editKind == FolderViewEditKind.CustomRule
		? "视图覆盖项"
		: "默认视图参数";

	public string Pattern {
		get => GetProperty(() => Pattern) ?? string.Empty;
		set {
			if (SetProperty(() => Pattern, value)) {
				RaisePropertyChanged(nameof(MatchCaseOptionVisibility));
				RaisePropertyChanged(nameof(IsMatchScopeEditable));
			}
		}
	}

	public string RuleName {
		get => GetProperty(() => RuleName) ?? string.Empty;
		set => SetProperty(() => RuleName, value);
	}

	public IReadOnlyList<SettingChoiceItem<FolderRuleMatchScope>> MatchScopeOptions => BuiltInMatchScopeOptions;

	public bool IsMatchScopeEditable => !FolderViewProfileService.IsWildcardOrRegexPattern(Pattern);

	public FolderRuleMatchScope SelectedMatchScope {
		get => GetProperty(() => SelectedMatchScope);
		set => SetProperty(() => SelectedMatchScope, value);
	}

	public bool MatchCase {
		get => GetProperty(() => MatchCase);
		set {
			if (SetProperty(() => MatchCase, value)) {
				RaisePropertyChanged(nameof(MatchCaseOptionVisibility));
			}
		}
	}

	public bool AutoSaveChanges {
		get => GetProperty(() => AutoSaveChanges);
		set => SetProperty(() => AutoSaveChanges, value);
	}

	public bool ApplyViewModeAndSize {
		get => GetProperty(() => ApplyViewModeAndSize);
		set => SetProperty(() => ApplyViewModeAndSize, value);
	}

	public ExplorerViewMode SelectedViewMode {
		get => GetProperty(() => SelectedViewMode);
		set {
			if (SetProperty(() => SelectedViewMode, value)) {
				RaisePropertyChanged(nameof(SecondarySizeLabel));
				RaisePropertyChanged(nameof(DetailsSizeVisibility));
				RaisePropertyChanged(nameof(ThumbnailsSizeVisibility));
				RaisePropertyChanged(nameof(WaterfallSizeVisibility));
			}
		}
	}

	public string SecondarySizeLabel => SelectedViewMode switch {
		ExplorerViewMode.Thumbnails => "卡片尺寸:",
		ExplorerViewMode.Waterfall => "基准尺寸:",
		_ => "表格字号:",
	};

	public Visibility DetailsSizeVisibility =>
		SelectedViewMode == ExplorerViewMode.Details ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ThumbnailsSizeVisibility =>
		SelectedViewMode == ExplorerViewMode.Thumbnails ? Visibility.Visible : Visibility.Collapsed;

	public Visibility WaterfallSizeVisibility =>
		SelectedViewMode == ExplorerViewMode.Waterfall ? Visibility.Visible : Visibility.Collapsed;

	public IReadOnlyList<SettingChoiceItem<int>> FontSizeOptions => fontSizeOptions;

	public IReadOnlyList<SettingChoiceItem<string>> ThumbnailSizeOptions => thumbnailSizeOptions;

	public IReadOnlyList<SettingChoiceItem<int>> WaterfallSizeOptions => waterfallSizeOptions;

	public int SelectedListFontSize {
		get => storedListFontSize;
		set {
			int clamped = Math.Clamp(value, 10, 28) & ~1;
			if (clamped < 10) {
				clamped = 14;
			}
			if (storedListFontSize != clamped) {
				storedListFontSize = clamped;
				RaisePropertyChanged(nameof(SelectedListFontSize));
			}
		}
	}

	public string SelectedThumbnailSizeKey {
		get => $"{storedThumbnailSize}|{storedThumbnailHeight}";
		set {
			if (string.IsNullOrWhiteSpace(value)) {
				return;
			}
			int sep = value.IndexOf('|');
			if (sep > 0
				&& int.TryParse(value[..sep], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int w)
				&& int.TryParse(value[(sep + 1)..], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int h)) {
				storedThumbnailSize = ThumbnailSizePresetModel.ClampDimension(w);
				storedThumbnailHeight = ThumbnailSizePresetModel.ResolveHeight(storedThumbnailSize, h);
				RaisePropertyChanged(nameof(SelectedThumbnailSizeKey));
			}
		}
	}

	public int SelectedWaterfallBaseSize {
		get => storedWaterfallBaseSize;
		set {
			int clamped = WaterfallViewLimits.ClampBaseSize(value);
			if (storedWaterfallBaseSize != clamped) {
				storedWaterfallBaseSize = clamped;
				RaisePropertyChanged(nameof(SelectedWaterfallBaseSize));
			}
		}
	}

	private void RebuildDedicatedSizeOptions() {
		List<SettingChoiceItem<int>> fonts = [.. BuiltInFontSizeChoices];
		bool hasFont = false;
		for (int i = 0; i < fonts.Count; i++) {
			if (fonts[i].Value == storedListFontSize) {
				hasFont = true;
				break;
			}
		}
		if (!hasFont) {
			fonts.Add(new SettingChoiceItem<int>(storedListFontSize, $"{storedListFontSize} px"));
		}
		fontSizeOptions = fonts;

		List<ThumbnailSizePresetModel> presets = AppSettingsService.Instance.Model.ThumbnailSizePresets;
		List<SettingChoiceItem<string>> thumbs = new(presets.Count + 1);
		string curThumbKey = $"{storedThumbnailSize}|{storedThumbnailHeight}";
		bool hasThumb = false;
		for (int i = 0; i < presets.Count; i++) {
			ThumbnailSizePresetModel preset = presets[i];
			string key = $"{preset.Width}|{preset.Height}";
			if (string.Equals(key, curThumbKey, StringComparison.Ordinal)) {
				hasThumb = true;
			}
			thumbs.Add(new SettingChoiceItem<string>(key, preset.DisplayLabel));
		}
		if (!hasThumb) {
			thumbs.Add(new SettingChoiceItem<string>(curThumbKey, $"自定义 {storedThumbnailSize}×{storedThumbnailHeight} px"));
		}
		thumbnailSizeOptions = thumbs;

		List<SettingChoiceItem<int>> wfList = [.. BuiltInWaterfallSizeChoices];
		bool hasWf = false;
		for (int i = 0; i < wfList.Count; i++) {
			if (wfList[i].Value == storedWaterfallBaseSize) {
				hasWf = true;
				break;
			}
		}
		if (!hasWf) {
			wfList.Add(new SettingChoiceItem<int>(storedWaterfallBaseSize, $"自定义 {storedWaterfallBaseSize} px"));
		}
		waterfallSizeOptions = wfList;

		RaisePropertyChanged(nameof(FontSizeOptions));
		RaisePropertyChanged(nameof(SelectedListFontSize));
		RaisePropertyChanged(nameof(ThumbnailSizeOptions));
		RaisePropertyChanged(nameof(SelectedThumbnailSizeKey));
		RaisePropertyChanged(nameof(WaterfallSizeOptions));
		RaisePropertyChanged(nameof(SelectedWaterfallBaseSize));
	}

	public bool ApplySortAndGroup {
		get => GetProperty(() => ApplySortAndGroup);
		set => SetProperty(() => ApplySortAndGroup, value);
	}

	public FileSortColumn SelectedSortColumn {
		get => GetProperty(() => SelectedSortColumn);
		set => SetProperty(() => SelectedSortColumn, value);
	}

	public bool SortAscending {
		get => GetProperty(() => SortAscending);
		set {
			if (SetProperty(() => SortAscending, value)) {
				RaisePropertyChanged(nameof(SortDirectionLabel));
				RaisePropertyChanged(nameof(SortDirectionIcon));
			}
		}
	}

	public string SortDirectionLabel => SortAscending ? "升序" : "降序";

	public IconNameEnum SortDirectionIcon => SortAscending ? IconNameEnum.ArrowUp_Regular : IconNameEnum.ArrowDown_Regular;

	public IDelegateCommand ToggleSortDirectionCommand => field ??= new DelegateCommand(() => SortAscending = !SortAscending);

	public FileGroupBy SelectedGroupBy {
		get => GetProperty(() => SelectedGroupBy);
		set {
			if (SetProperty(() => SelectedGroupBy, value)) {
				RaisePropertyChanged(nameof(HasGroupingSelected));
				// 新切换到日期或大小分组时自动提供最自然的递减顺序（今天 -> 昨天 -> 更早）
				if (value is FileGroupBy.ModifiedTime or FileGroupBy.CreatedTime or FileGroupBy.Size) {
					GroupAscending = false;
				} else if (value != FileGroupBy.None) {
					GroupAscending = true;
				}
			}
		}
	}

	public bool HasGroupingSelected => SelectedGroupBy != FileGroupBy.None;

	public bool GroupAscending {
		get => GetProperty(() => GroupAscending);
		set {
			if (SetProperty(() => GroupAscending, value)) {
				RaisePropertyChanged(nameof(GroupDirectionLabel));
				RaisePropertyChanged(nameof(GroupDirectionIcon));
			}
		}
	}

	public string GroupDirectionLabel => GroupAscending ? "升序" : "降序";

	public IconNameEnum GroupDirectionIcon => GroupAscending ? IconNameEnum.ArrowUp_Regular : IconNameEnum.ArrowDown_Regular;

	public IDelegateCommand ToggleGroupDirectionCommand => field ??= new DelegateCommand(() => GroupAscending = !GroupAscending);

	public bool ApplyColumnLayout {
		get => GetProperty(() => ApplyColumnLayout);
		set => SetProperty(() => ApplyColumnLayout, value);
	}

	public bool ApplyVisualFilter {
		get => GetProperty(() => ApplyVisualFilter);
		set => SetProperty(() => ApplyVisualFilter, value);
	}

	public string VisualFilter {
		get => GetProperty(() => VisualFilter) ?? string.Empty;
		set => SetProperty(() => VisualFilter, value);
	}

	public bool ApplyBranchView {
		get => GetProperty(() => ApplyBranchView);
		set => SetProperty(() => ApplyBranchView, value);
	}

	public bool EnableBranchView {
		get => GetProperty(() => EnableBranchView);
		set => SetProperty(() => EnableBranchView, value);
	}

	public bool BranchIncludeFolders {
		get => GetProperty(() => BranchIncludeFolders);
		set => SetProperty(() => BranchIncludeFolders, value);
	}

	public bool BranchIncludeArchives {
		get => GetProperty(() => BranchIncludeArchives);
		set => SetProperty(() => BranchIncludeArchives, value);
	}

	public int SelectedBranchMaxDepth {
		get => GetProperty(() => SelectedBranchMaxDepth);
		set => SetProperty(() => SelectedBranchMaxDepth, Math.Max(0, value));
	}

	public Visibility CanCaptureLiveColumnsVisibility =>
		Parameter?.LiveWindowColumns is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;

	public string ColumnLayoutSummaryText {
		get {
			if (capturedColumns.Count == 0) {
				return "当前使用默认列宽与顺序";
			}
			int vis = 0;
			List<string> firstFew = new(4);
			foreach (ColumnStateSnapshot c in capturedColumns) {
				if (c.IsVisible) {
					vis++;
					if (firstFew.Count < 4) {
						firstFew.Add(FolderViewRuleModel.GetColumnDisplayTitle(c.Kind));
					}
				}
			}
			return $"已记录 {vis} 列 ({string.Join(" / ", firstFew)}{(vis > 4 ? " ..." : string.Empty)})";
		}
	}

	public IDelegateCommand BrowseFolderCommand => field ??= new DelegateCommand(() => {
		OpenFolderDialog dlg = new() {
			Title = "选择应用此视图规则的目标文件夹",
		};
		string trimmed = Pattern.Trim();
		if (!string.IsNullOrEmpty(trimmed) && !trimmed.Contains('*') && Directory.Exists(trimmed)) {
			dlg.InitialDirectory = trimmed;
		}
		bool? accepted = dlg.ShowDialog();
		SimpleFileExplorer.Framework.FileOperations.ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
		if (accepted == true && !string.IsNullOrWhiteSpace(dlg.FolderName)) {
			Pattern = dlg.FolderName;
			if (string.IsNullOrWhiteSpace(RuleName)) {
				string leaf = Path.GetFileName(dlg.FolderName.TrimEnd('\\'));
				RuleName = string.IsNullOrEmpty(leaf) ? dlg.FolderName : leaf;
			}
		}
	});

	public IDelegateCommand CaptureLiveColumnsCommand => field ??= new DelegateCommand(() => {
		if (Parameter?.LiveWindowColumns is { Count: > 0 } live) {
			capturedColumns = FolderViewProfileService.CloneColumnSnapshots(live);
			ApplyColumnLayout = true;
			RaisePropertyChanged(nameof(ColumnLayoutSummaryText));
		}
	});

	public FolderViewRuleDialogViewModel() {
		DialogTitle = "编辑文件夹视图规则";
		ConfirmDialogCommand.Content = "保存";
		CancelDialogCommand.Content = "取消";
		ApplyViewModeAndSize = true;
		ApplySortAndGroup = true;
		SortAscending = true;
		GroupAscending = true;
		RebuildDedicatedSizeOptions();
	}

	protected override void OnInitialized() {
		if (Parameter is null) {
			return;
		}

		editKind = Parameter.EditKind;
		RaisePropertyChanged(nameof(ViewModeOptions));
		RaisePropertyChanged(nameof(GroupByOptions));
		RaisePropertyChanged(nameof(RulePatternSectionVisibility));
		RaisePropertyChanged(nameof(DefaultProfileHintVisibility));
		RaisePropertyChanged(nameof(CanToggleOverrideSwitches));
		RaisePropertyChanged(nameof(OverrideSwitchCheckBoxVisibility));
		RaisePropertyChanged(nameof(OverrideStaticLabelVisibility));
		RaisePropertyChanged(nameof(DefaultProfileDescription));
		RaisePropertyChanged(nameof(OverridesSectionHeader));
		RaisePropertyChanged(nameof(CanCaptureLiveColumnsVisibility));

		if (editKind is FolderViewEditKind.DefaultDirectoryProfile or FolderViewEditKind.DefaultThisPcProfile) {
			bool isThisPc = editKind == FolderViewEditKind.DefaultThisPcProfile;
			DialogTitle = isThisPc ? "编辑“此电脑”默认视图" : "编辑全局默认文件夹视图";
			DefaultFolderViewModel src = Parameter.ExistingDefaultProfile?.Clone()
				?? (isThisPc ? DefaultFolderViewModel.CreateThisPcDefault() : DefaultFolderViewModel.CreateDirectoryDefault());

			ApplyViewModeAndSize = true;
			ApplySortAndGroup = true;
			ApplyColumnLayout = true;
			storedListFontSize = src.ListFontSize;
			storedThumbnailSize = ThumbnailSizePresetModel.ClampDimension(src.ThumbnailCardSize);
			storedThumbnailHeight = ThumbnailSizePresetModel.ResolveHeight(storedThumbnailSize, src.ThumbnailCardHeight);
			storedWaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(src.WaterfallBaseSize);
			storedWaterfallOrientation = Enum.IsDefined(src.WaterfallOrientation) ? src.WaterfallOrientation : WaterfallOrientation.Horizontal;
			storedWaterfallLabelMode = Enum.IsDefined(src.WaterfallLabelMode) ? src.WaterfallLabelMode : WaterfallLabelMode.HoverOverlay;
			storedThumbnailStretchMode = Enum.IsDefined(src.ThumbnailStretchMode) ? src.ThumbnailStretchMode : ThumbnailStretchMode.UniformToFill;
			SelectedViewMode = src.ViewMode;
			SelectedSortColumn = src.SortColumn;
			SortAscending = src.SortAscending;
			SetProperty(() => SelectedGroupBy, src.GroupBy);
			RaisePropertyChanged(nameof(HasGroupingSelected));
			GroupAscending = src.GroupAscending;
			capturedColumns = src.Columns.Count > 0
				? FolderViewProfileService.CloneColumnSnapshots(src.Columns)
				: (isThisPc ? DetailsColumnLayout.CreateFactoryThisPcSnapshots() : DetailsColumnLayout.CreateFactoryDirectorySnapshots());
			RebuildDedicatedSizeOptions();
			RaisePropertyChanged(nameof(ColumnLayoutSummaryText));
			return;
		}

		if (Parameter.ExistingRule is FolderViewRuleModel existing) {
			DialogTitle = "编辑文件夹视图规则";
			editingRuleId = existing.Id;
			editingRuleIsEnabled = existing.IsEnabled;
			RuleName = existing.Name;
			Pattern = existing.Pattern;
			SelectedMatchScope = existing.MatchScope;
			MatchCase = existing.MatchCase;
			AutoSaveChanges = existing.AutoSaveChanges;
			ApplyViewModeAndSize = existing.ApplyViewModeAndSize;
			storedListFontSize = existing.ListFontSize;
			storedThumbnailSize = ThumbnailSizePresetModel.ClampDimension(existing.ThumbnailCardSize);
			storedThumbnailHeight = ThumbnailSizePresetModel.ResolveHeight(storedThumbnailSize, existing.ThumbnailCardHeight);
			storedWaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(existing.WaterfallBaseSize);
			storedWaterfallOrientation = Enum.IsDefined(existing.WaterfallOrientation) ? existing.WaterfallOrientation : WaterfallOrientation.Horizontal;
			storedWaterfallLabelMode = Enum.IsDefined(existing.WaterfallLabelMode) ? existing.WaterfallLabelMode : WaterfallLabelMode.HoverOverlay;
			storedThumbnailStretchMode = Enum.IsDefined(existing.ThumbnailStretchMode) ? existing.ThumbnailStretchMode : ThumbnailStretchMode.UniformToFill;
			SelectedViewMode = existing.ViewMode is ExplorerViewMode.ThisPcContentBars or ExplorerViewMode.ThisPcTiles
				? ExplorerViewMode.Details
				: existing.ViewMode;
			ApplySortAndGroup = existing.ApplySortAndGroup;
			SelectedSortColumn = existing.SortColumn;
			SortAscending = existing.SortAscending;
			SetProperty(() => SelectedGroupBy, existing.GroupBy == FileGroupBy.DriveType ? FileGroupBy.None : existing.GroupBy);
			RaisePropertyChanged(nameof(HasGroupingSelected));
			GroupAscending = existing.GroupAscending;
			ApplyColumnLayout = existing.ApplyColumnLayout;
			capturedColumns = existing.Columns.Count > 0
				? FolderViewProfileService.CloneColumnSnapshots(existing.Columns)
				: (Parameter.LiveWindowColumns is { Count: > 0 } live
					? FolderViewProfileService.CloneColumnSnapshots(live)
					: DetailsColumnLayout.CreateFactoryDirectorySnapshots());
			capturedBranchColumns = existing.BranchColumns.Count > 0
				? FolderViewProfileService.CloneColumnSnapshots(existing.BranchColumns)
				: [];
			ApplyVisualFilter = existing.ApplyVisualFilter;
			VisualFilter = existing.VisualFilter;
			ApplyBranchView = existing.ApplyBranchView;
			EnableBranchView = existing.EnableBranchView;
			BranchIncludeFolders = existing.BranchIncludeFolders;
			BranchIncludeArchives = existing.BranchIncludeArchives;
			SelectedBranchMaxDepth = Math.Max(0, existing.BranchMaxDepth);
		} else {
			DialogTitle = "新建文件夹视图规则";
			editingRuleId = Guid.NewGuid().ToString("N");
			editingRuleIsEnabled = true;
			Pattern = Parameter.SuggestedPattern ?? string.Empty;
			SelectedMatchScope = FolderRuleMatchScope.ThisFolderAndSubfolders;
			MatchCase = false;
			AutoSaveChanges = true;
			ApplyViewModeAndSize = true;
			storedListFontSize = 14;
			storedThumbnailSize = ThumbnailSizePresetModel.ClampDimension(AppSettingsService.Instance.Model.DefaultDirectoryView.ThumbnailCardSize);
			storedThumbnailHeight = ThumbnailSizePresetModel.ResolveHeight(storedThumbnailSize, AppSettingsService.Instance.Model.DefaultDirectoryView.ThumbnailCardHeight);
			storedWaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(AppSettingsService.Instance.Model.WaterfallBaseSize);
			storedWaterfallOrientation = Enum.IsDefined(AppSettingsService.Instance.Model.DefaultDirectoryView.WaterfallOrientation)
				? AppSettingsService.Instance.Model.DefaultDirectoryView.WaterfallOrientation
				: AppSettingsService.Instance.Model.WaterfallOrientation;
			storedWaterfallLabelMode = Enum.IsDefined(AppSettingsService.Instance.Model.DefaultDirectoryView.WaterfallLabelMode)
				? AppSettingsService.Instance.Model.DefaultDirectoryView.WaterfallLabelMode
				: AppSettingsService.Instance.Model.WaterfallLabelMode;
			storedThumbnailStretchMode = Enum.IsDefined(AppSettingsService.Instance.Model.DefaultDirectoryView.ThumbnailStretchMode)
				? AppSettingsService.Instance.Model.DefaultDirectoryView.ThumbnailStretchMode
				: AppSettingsService.Instance.Model.ThumbnailStretchMode;
			SelectedViewMode = ExplorerViewMode.Thumbnails;
			ApplySortAndGroup = true;
			SelectedSortColumn = FileSortColumn.ModifiedTime;
			SortAscending = false;
			SetProperty(() => SelectedGroupBy, FileGroupBy.None);
			RaisePropertyChanged(nameof(HasGroupingSelected));
			GroupAscending = false;
			ApplyColumnLayout = false;
			capturedColumns = Parameter.LiveWindowColumns is { Count: > 0 } liveCols
				? FolderViewProfileService.CloneColumnSnapshots(liveCols)
				: DetailsColumnLayout.CreateFactoryDirectorySnapshots();
			capturedBranchColumns = [];
			ApplyVisualFilter = false;
			VisualFilter = string.Empty;
			ApplyBranchView = false;
			EnableBranchView = false;
			BranchIncludeFolders = true;
			BranchIncludeArchives = false;
			SelectedBranchMaxDepth = 0;
		}

		RebuildDedicatedSizeOptions();
		RaisePropertyChanged(nameof(ColumnLayoutSummaryText));
	}

	protected override bool Validate(out string message) {
		if (editKind == FolderViewEditKind.CustomRule) {
			if (string.IsNullOrWhiteSpace(Pattern)) {
				message = "请填写要匹配的文件夹路径、通配符或正则表达式。";
				return false;
			}
			string trimmed = Pattern.Trim();
			if (trimmed.StartsWith("regex:", StringComparison.OrdinalIgnoreCase)) {
				string rxBody = trimmed[6..].Trim();
				if (rxBody.Length == 0) {
					message = "regex: 后方的正则表达式不能为空。";
					return false;
				}
				try {
					_ = new System.Text.RegularExpressions.Regex(rxBody);
				} catch (Exception ex) {
					System.Diagnostics.Debug.WriteLine(ex);
					message = $"正则表达式语法无效：{ex.Message}";
					return false;
				}
			}
			if (!ApplyViewModeAndSize && !ApplySortAndGroup && !ApplyColumnLayout && !ApplyVisualFilter && !ApplyBranchView) {
				message = "请至少勾选一项要覆盖的视图设置。";
				return false;
			}
		}

		message = string.Empty;
		return true;
	}

	protected override bool OnConfirmed() {
		if (Parameter is null) {
			return true;
		}

		if (editKind is FolderViewEditKind.DefaultDirectoryProfile or FolderViewEditKind.DefaultThisPcProfile) {
			bool isThisPc = editKind == FolderViewEditKind.DefaultThisPcProfile;
			DefaultFolderViewModel def = new() {
				ViewMode = SelectedViewMode,
				ListFontSize = storedListFontSize,
				ThumbnailCardSize = storedThumbnailSize,
				ThumbnailCardHeight = storedThumbnailHeight,
				WaterfallBaseSize = storedWaterfallBaseSize,
				WaterfallOrientation = storedWaterfallOrientation,
				WaterfallLabelMode = storedWaterfallLabelMode,
				ThumbnailStretchMode = storedThumbnailStretchMode,
				SortColumn = SelectedSortColumn,
				SortAscending = SortAscending,
				GroupBy = SelectedGroupBy,
				GroupAscending = GroupAscending,
				Columns = FolderViewProfileService.CloneColumnSnapshots(capturedColumns),
			};
			def.NormalizeInPlace(isThisPc);
			Parameter.ResultDefaultProfile = def;
			return true;
		}

		FolderViewRuleModel rule = new() {
			Id = editingRuleId,
			IsEnabled = editingRuleIsEnabled,
			Name = RuleName.Trim(),
			Pattern = Pattern.Trim(),
			MatchScope = SelectedMatchScope,
			MatchCase = MatchCase,
			AutoSaveChanges = AutoSaveChanges,
			ApplyViewModeAndSize = ApplyViewModeAndSize,
			ViewMode = SelectedViewMode,
			ListFontSize = storedListFontSize,
			ThumbnailCardSize = storedThumbnailSize,
			ThumbnailCardHeight = storedThumbnailHeight,
			WaterfallBaseSize = storedWaterfallBaseSize,
			WaterfallOrientation = storedWaterfallOrientation,
			WaterfallLabelMode = storedWaterfallLabelMode,
			ThumbnailStretchMode = storedThumbnailStretchMode,
			ApplySortAndGroup = ApplySortAndGroup,
			SortColumn = SelectedSortColumn,
			SortAscending = SortAscending,
			GroupBy = SelectedGroupBy,
			GroupAscending = GroupAscending,
			ApplyColumnLayout = ApplyColumnLayout,
			Columns = ApplyColumnLayout ? FolderViewProfileService.CloneColumnSnapshots(capturedColumns) : [],
			BranchColumns = ApplyColumnLayout ? FolderViewProfileService.CloneColumnSnapshots(capturedBranchColumns) : [],
			ApplyVisualFilter = ApplyVisualFilter,
			VisualFilter = VisualFilter.Trim(),
			ApplyBranchView = ApplyBranchView,
			EnableBranchView = EnableBranchView,
			BranchIncludeFolders = BranchIncludeFolders,
			BranchMaxDepth = SelectedBranchMaxDepth,
			BranchIncludeArchives = BranchIncludeArchives,
		};
		rule.NormalizeInPlace();
		Parameter.ResultRule = rule;
		return true;
	}
}
