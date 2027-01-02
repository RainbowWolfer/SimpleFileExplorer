using SimpleFileExplorer.Framework.Mvvm;
using Microsoft.Win32;
using RW.Icons;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Strings;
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
	private static IReadOnlyList<SettingChoiceItem<ExplorerViewMode>> DirectoryViewModes => [
		new SettingChoiceItem<ExplorerViewMode>(ExplorerViewMode.Details, AppStrings.MainVm_View_Details),
		new SettingChoiceItem<ExplorerViewMode>(ExplorerViewMode.Thumbnails, AppStrings.Plugin_Cap_Thumbnail),
		new SettingChoiceItem<ExplorerViewMode>(ExplorerViewMode.Waterfall, AppStrings.ViewRule_ModeWaterfall),
	];

	private static IReadOnlyList<SettingChoiceItem<ExplorerViewMode>> ThisPcViewModes => [
		new SettingChoiceItem<ExplorerViewMode>(ExplorerViewMode.Details, AppStrings.MainVm_View_Details),
		new SettingChoiceItem<ExplorerViewMode>(ExplorerViewMode.Thumbnails, AppStrings.Plugin_Cap_Thumbnail),
		new SettingChoiceItem<ExplorerViewMode>(ExplorerViewMode.ThisPcContentBars, AppStrings.ViewRule_ModeThisPcBars),
		new SettingChoiceItem<ExplorerViewMode>(ExplorerViewMode.ThisPcTiles, AppStrings.ViewRule_ModeThisPcTiles),
	];

	private static IReadOnlyList<SettingChoiceItem<int>> BuiltInFontSizeChoices => [
		new SettingChoiceItem<int>(12, AppStrings.Settings_Choice_Font12),
		new SettingChoiceItem<int>(14, AppStrings.Settings_Choice_Font14),
		new SettingChoiceItem<int>(16, AppStrings.Settings_Choice_Font16),
		new SettingChoiceItem<int>(18, "18 px"),
		new SettingChoiceItem<int>(20, "20 px"),
		new SettingChoiceItem<int>(24, "24 px"),
	];

	private static IReadOnlyList<SettingChoiceItem<int>> BuiltInWaterfallSizeChoices => [
		new SettingChoiceItem<int>(120, AppStrings.Settings_Choice_Wf120),
		new SettingChoiceItem<int>(160, AppStrings.Settings_Choice_Wf160),
		new SettingChoiceItem<int>(200, AppStrings.Settings_Choice_Wf200),
		new SettingChoiceItem<int>(260, AppStrings.Settings_Choice_Wf260),
		new SettingChoiceItem<int>(320, AppStrings.Settings_Choice_Wf320),
		new SettingChoiceItem<int>(380, AppStrings.Settings_Choice_Wf380),
	];

	private static IReadOnlyList<SettingChoiceItem<FileSortColumn>> BuiltInSortColumns => [
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.Name, AppStrings.DetailsCol_Header_Name),
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.ParentPath, AppStrings.DetailsCol_Header_Path),
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.ModifiedTime, AppStrings.DetailsCol_Header_ModifiedDate),
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.CreatedTime, AppStrings.DetailsCol_Header_CreatedDate),
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.Type, AppStrings.ViewRule_ColTypeOrFs),
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.Extension, AppStrings.Column_Extension),
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.Size, AppStrings.ViewRule_ColSizeOrTotal),
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.DriveFreeSpace, AppStrings.Column_DriveFreeSpace),
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.ImageDimensions, AppStrings.DetailsCol_Header_DimensionsRatio),
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.MediaDuration, AppStrings.DetailsCol_Header_DurationBitrate),
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.FileVersion, AppStrings.DetailsCol_Header_FileVersion),
		new SettingChoiceItem<FileSortColumn>(FileSortColumn.FileHash, AppStrings.SortCol_FileHash),
	];

	private static IReadOnlyList<SettingChoiceItem<FileGroupBy>> DirectoryGroupOptions => [
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.None, AppStrings.Group_By_None),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.ParentDirectory, AppStrings.Group_By_ParentDirectory),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.ModifiedTime, AppStrings.DetailsCol_Header_ModifiedDate),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.CreatedTime, AppStrings.DetailsCol_Header_CreatedDate),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.Type, AppStrings.DetailsCol_Header_Type),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.Size, AppStrings.GroupMenu_SizeTier),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.NameInitial, AppStrings.Group_By_NameInitial),
	];

	private static IReadOnlyList<SettingChoiceItem<int>> BuiltInBranchDepthOptions => [
		new SettingChoiceItem<int>(0, AppStrings.ViewRule_DepthUnlimitedChoice),
		new SettingChoiceItem<int>(1, LocalizationManager.FormatText(AppStrings.ViewRule_DepthMaxFormat, 1)),
		new SettingChoiceItem<int>(2, LocalizationManager.FormatText(AppStrings.ViewRule_DepthMaxFormat, 2)),
		new SettingChoiceItem<int>(3, LocalizationManager.FormatText(AppStrings.ViewRule_DepthMaxFormat, 3)),
		new SettingChoiceItem<int>(5, LocalizationManager.FormatText(AppStrings.ViewRule_DepthMaxFormat, 5)),
	];

	private static IReadOnlyList<SettingChoiceItem<FileGroupBy>> ThisPcAndAllGroupOptions => [
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.None, AppStrings.Group_By_None),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.DriveType, AppStrings.Group_By_DriveType),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.ModifiedTime, AppStrings.DetailsCol_Header_ModifiedDate),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.CreatedTime, AppStrings.DetailsCol_Header_CreatedDate),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.Type, AppStrings.ViewRule_ColTypeOrFs),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.Size, AppStrings.ViewRule_ColSizeOrTotal),
		new SettingChoiceItem<FileGroupBy>(FileGroupBy.NameInitial, AppStrings.Group_By_NameInitial),
	];

	private static IReadOnlyList<SettingChoiceItem<FolderRuleMatchScope>> BuiltInMatchScopeOptions => [
		new SettingChoiceItem<FolderRuleMatchScope>(FolderRuleMatchScope.ThisFolderOnly, AppStrings.ViewRule_ScopeThisOnly),
		new SettingChoiceItem<FolderRuleMatchScope>(FolderRuleMatchScope.ThisFolderAndSubfolders, AppStrings.ViewRule_ScopeThisAndSub),
		new SettingChoiceItem<FolderRuleMatchScope>(FolderRuleMatchScope.SubfoldersOnly, AppStrings.ViewRule_ScopeSubOnly),
	];

	private static IReadOnlyList<SettingChoiceItem<bool>> BuiltInDirectionOptions => [
		new SettingChoiceItem<bool>(true, AppStrings.ViewRule_AscArrow),
		new SettingChoiceItem<bool>(false, AppStrings.ViewRule_DescArrow),
	];

	private FolderViewEditKind editKind = FolderViewEditKind.CustomRule;
	private bool isLoadingModel;
	private string editingRuleId = Guid.NewGuid().ToString("N");
	private bool editingRuleIsEnabled = true;
	private int storedThumbnailSize = 208;
	private int storedThumbnailHeight = 150;
	private int storedWaterfallBaseSize = WaterfallViewLimits.DefaultBaseSize;
	private WaterfallOrientation storedWaterfallOrientation = WaterfallOrientation.Horizontal;
	private WaterfallLabelMode storedWaterfallLabelMode = WaterfallLabelMode.HoverOverlay;
	private ThumbnailStretchMode storedThumbnailStretchMode = ThumbnailStretchMode.UniformToFill;
	private int storedListFontSize = 14;

	internal string Id => editingRuleId;
	internal bool IsEnabled => editingRuleIsEnabled;
	internal int ListFontSize => storedListFontSize;
	internal int ThumbnailCardSize => storedThumbnailSize;
	internal int ThumbnailCardHeight => storedThumbnailHeight;
	internal int WaterfallBaseSize => storedWaterfallBaseSize;
	internal WaterfallOrientation WaterfallOrientation => storedWaterfallOrientation;
	internal WaterfallLabelMode WaterfallLabelMode => storedWaterfallLabelMode;
	internal ThumbnailStretchMode ThumbnailStretchMode => storedThumbnailStretchMode;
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
		? AppStrings.ViewRule_SubtitleThisPc
		: AppStrings.ViewRule_SubtitleGlobal;

	public string OverridesSectionHeader => editKind == FolderViewEditKind.CustomRule
		? AppStrings.ViewRule_SectionOverrides
		: AppStrings.ViewRule_SectionDefaultParams;

	public string Pattern {
		get;
		set {
			if (SetProperty(ref field, value, nameof(Pattern))) {
				RaisePropertyChanged(nameof(MatchCaseOptionVisibility));
				RaisePropertyChanged(nameof(IsMatchScopeEditable));
			}
		}
	} = string.Empty;

	public string RuleName { get; set => SetProperty(ref field, value ?? string.Empty, nameof(RuleName)); } = string.Empty;

	public IReadOnlyList<SettingChoiceItem<FolderRuleMatchScope>> MatchScopeOptions => BuiltInMatchScopeOptions;

	public bool IsMatchScopeEditable => !FolderViewProfileService.IsWildcardOrRegexPattern(Pattern);

	public FolderRuleMatchScope SelectedMatchScope { get; set => SetProperty(ref field, value, nameof(SelectedMatchScope)); }

	public bool MatchCase {
		get;
		set {
			if (SetProperty(ref field, value, nameof(MatchCase))) {
				RaisePropertyChanged(nameof(MatchCaseOptionVisibility));
			}
		}
	}

	public bool AutoSaveChanges { get; set => SetProperty(ref field, value, nameof(AutoSaveChanges)); }

	public bool ApplyViewModeAndSize { get; set => SetProperty(ref field, value, nameof(ApplyViewModeAndSize)); }

	public ExplorerViewMode SelectedViewMode {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SelectedViewMode))) {
				RaisePropertyChanged(nameof(SecondarySizeLabel));
				RaisePropertyChanged(nameof(DetailsSizeVisibility));
				RaisePropertyChanged(nameof(ThumbnailsSizeVisibility));
				RaisePropertyChanged(nameof(WaterfallSizeVisibility));
			}
		}
	}

	public string SecondarySizeLabel => SelectedViewMode switch {
		ExplorerViewMode.Thumbnails => AppStrings.ViewRule_CardSizeLabel,
		ExplorerViewMode.Waterfall => AppStrings.ViewRule_BaseSizeLabel,
		_ => AppStrings.ViewRule_TableFontLabel,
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
			thumbs.Add(new SettingChoiceItem<string>(curThumbKey, LocalizationManager.FormatText(AppStrings.Settings_Choice_CustomThumbPxFormat, storedThumbnailSize, storedThumbnailHeight)));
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
			wfList.Add(new SettingChoiceItem<int>(storedWaterfallBaseSize, LocalizationManager.FormatText(AppStrings.Settings_Choice_CustomPxFormat, storedWaterfallBaseSize)));
		}
		waterfallSizeOptions = wfList;

		RaisePropertyChanged(nameof(FontSizeOptions));
		RaisePropertyChanged(nameof(SelectedListFontSize));
		RaisePropertyChanged(nameof(ThumbnailSizeOptions));
		RaisePropertyChanged(nameof(SelectedThumbnailSizeKey));
		RaisePropertyChanged(nameof(WaterfallSizeOptions));
		RaisePropertyChanged(nameof(SelectedWaterfallBaseSize));
	}

	public bool ApplySortAndGroup { get; set => SetProperty(ref field, value, nameof(ApplySortAndGroup)); }

	public FileSortColumn SelectedSortColumn { get; set => SetProperty(ref field, value, nameof(SelectedSortColumn)); }

	public bool SortAscending {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SortAscending))) {
				RaisePropertyChanged(nameof(SortDirectionLabel));
				RaisePropertyChanged(nameof(SortDirectionIcon));
			}
		}
	}

	public string SortDirectionLabel => SortAscending ? AppStrings.ViewRule_AscShort : AppStrings.ViewRule_DescShort;

	public IconNameEnum SortDirectionIcon => SortAscending ? IconNameEnum.ArrowUp_Regular : IconNameEnum.ArrowDown_Regular;

	public IDelegateCommand ToggleSortDirectionCommand => field ??= new DelegateCommand(() => SortAscending = !SortAscending);

	public FileGroupBy SelectedGroupBy {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SelectedGroupBy))) {
				RaisePropertyChanged(nameof(HasGroupingSelected));
				if (!isLoadingModel) {
					// 新切换到日期或大小分组时自动提供最自然的递减顺序（今天 -> 昨天 -> 更早）
					if (value is FileGroupBy.ModifiedTime or FileGroupBy.CreatedTime or FileGroupBy.Size) {
						GroupAscending = false;
					} else if (value != FileGroupBy.None) {
						GroupAscending = true;
					}
				}
			}
		}
	}

	public bool HasGroupingSelected => SelectedGroupBy != FileGroupBy.None;

	public bool GroupAscending {
		get;
		set {
			if (SetProperty(ref field, value, nameof(GroupAscending))) {
				RaisePropertyChanged(nameof(GroupDirectionLabel));
				RaisePropertyChanged(nameof(GroupDirectionIcon));
			}
		}
	}

	public string GroupDirectionLabel => GroupAscending ? AppStrings.ViewRule_AscShort : AppStrings.ViewRule_DescShort;

	public IconNameEnum GroupDirectionIcon => GroupAscending ? IconNameEnum.ArrowUp_Regular : IconNameEnum.ArrowDown_Regular;

	public IDelegateCommand ToggleGroupDirectionCommand => field ??= new DelegateCommand(() => GroupAscending = !GroupAscending);

	public bool ApplyColumnLayout { get; set => SetProperty(ref field, value, nameof(ApplyColumnLayout)); }

	public bool ApplyVisualFilter { get; set => SetProperty(ref field, value, nameof(ApplyVisualFilter)); }

	public string VisualFilter { get; set => SetProperty(ref field, value ?? string.Empty, nameof(VisualFilter)); } = string.Empty;

	public bool ApplyBranchView { get; set => SetProperty(ref field, value, nameof(ApplyBranchView)); }

	public bool EnableBranchView { get; set => SetProperty(ref field, value, nameof(EnableBranchView)); }

	public bool BranchIncludeFolders { get; set => SetProperty(ref field, value, nameof(BranchIncludeFolders)); }

	public bool BranchIncludeArchives { get; set => SetProperty(ref field, value, nameof(BranchIncludeArchives)); }

	public int SelectedBranchMaxDepth {
		get;
		set => SetProperty(ref field, Math.Max(0, value), nameof(SelectedBranchMaxDepth));
	}

	public Visibility CanCaptureLiveColumnsVisibility =>
		Parameter?.LiveWindowColumns is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;

	public string ColumnLayoutSummaryText {
		get {
			if (capturedColumns.Count == 0) {
				return AppStrings.ViewRule_DefaultColsSummary;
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
			return LocalizationManager.FormatText(AppStrings.ViewRule_RecordedColsFormat, vis, string.Join(" / ", firstFew), vis > 4 ? " ..." : string.Empty);
		}
	}

	public IDelegateCommand BrowseFolderCommand => field ??= new DelegateCommand(() => {
		OpenFolderDialog dlg = new() {
			Title = AppStrings.ViewRule_BrowseTitle,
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
		DialogTitle = AppStrings.ViewRule_EditTitle;
		ConfirmDialogCommand.Content = AppStrings.Common_Save;
		CancelDialogCommand.Content = AppStrings.Common_Cancel;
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

		isLoadingModel = true;
		try {
			if (editKind is FolderViewEditKind.DefaultDirectoryProfile or FolderViewEditKind.DefaultThisPcProfile) {
				bool isThisPc = editKind == FolderViewEditKind.DefaultThisPcProfile;
				DialogTitle = isThisPc ? AppStrings.ViewRule_EditThisPcDefaultTitle : AppStrings.ViewRule_EditGlobalDefaultTitle;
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
				SelectedGroupBy = src.GroupBy;
				GroupAscending = src.GroupAscending;
				capturedColumns = src.Columns.Count > 0
					? FolderViewProfileService.CloneColumnSnapshots(src.Columns)
					: (isThisPc ? DetailsColumnLayout.CreateFactoryThisPcSnapshots() : DetailsColumnLayout.CreateFactoryDirectorySnapshots());
				RebuildDedicatedSizeOptions();
				RaisePropertyChanged(nameof(ColumnLayoutSummaryText));
				return;
			}

			if (Parameter.ExistingRule is FolderViewRuleModel existing) {
				DialogTitle = AppStrings.ViewRule_EditTitle;
				editingRuleId = existing.Id;
				editingRuleIsEnabled = existing.IsEnabled;
				SettingsDialogMapper.CopyRuleScalarFieldsFromModel(existing, this);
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
				SelectedGroupBy = existing.GroupBy == FileGroupBy.DriveType ? FileGroupBy.None : existing.GroupBy;
				capturedColumns = existing.Columns.Count > 0
					? FolderViewProfileService.CloneColumnSnapshots(existing.Columns)
					: (Parameter.LiveWindowColumns is { Count: > 0 } live
						? FolderViewProfileService.CloneColumnSnapshots(live)
						: DetailsColumnLayout.CreateFactoryDirectorySnapshots());
				capturedBranchColumns = existing.BranchColumns.Count > 0
					? FolderViewProfileService.CloneColumnSnapshots(existing.BranchColumns)
					: [];
			} else {
				DialogTitle = AppStrings.ViewRule_NewTitle;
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
				SelectedGroupBy = FileGroupBy.None;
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
		} finally {
			isLoadingModel = false;
		}

		RebuildDedicatedSizeOptions();
		RaisePropertyChanged(nameof(ColumnLayoutSummaryText));
	}

	protected override bool Validate(out string message) {
		if (editKind == FolderViewEditKind.CustomRule) {
			if (string.IsNullOrWhiteSpace(Pattern)) {
				message = AppStrings.ViewRule_ErrEmptyPattern;
				return false;
			}
			string trimmed = Pattern.Trim();
			if (trimmed.StartsWith("regex:", StringComparison.OrdinalIgnoreCase)) {
				string rxBody = trimmed[6..].Trim();
				if (rxBody.Length == 0) {
					message = AppStrings.ViewRule_ErrEmptyRegex;
					return false;
				}
				try {
					_ = new System.Text.RegularExpressions.Regex(rxBody);
				} catch (Exception ex) {
					System.Diagnostics.Debug.WriteLine(ex);
					message = LocalizationManager.FormatText(AppStrings.ViewRule_ErrInvalidRegexFormat, ex.Message);
					return false;
				}
			}
			if (!ApplyViewModeAndSize && !ApplySortAndGroup && !ApplyColumnLayout && !ApplyVisualFilter && !ApplyBranchView) {
				message = AppStrings.ViewRule_ErrNoOverride;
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
				Columns = FolderViewProfileService.CloneColumnSnapshots(capturedColumns),
			};
			SettingsDialogMapper.CopyDefaultProfileFieldsToModel(this, def);
			def.NormalizeInPlace(isThisPc);
			Parameter.ResultDefaultProfile = def;
			return true;
		}

		FolderViewRuleModel rule = new() {
			Columns = ApplyColumnLayout ? FolderViewProfileService.CloneColumnSnapshots(capturedColumns) : [],
			BranchColumns = ApplyColumnLayout ? FolderViewProfileService.CloneColumnSnapshots(capturedBranchColumns) : [],
		};
		SettingsDialogMapper.CopyRuleScalarFieldsToModel(this, rule);
		rule.Name = RuleName.Trim();
		rule.Pattern = Pattern.Trim();
		rule.VisualFilter = VisualFilter.Trim();
		rule.NormalizeInPlace();
		Parameter.ResultRule = rule;
		return true;
	}
}
