using Riok.Mapperly.Abstractions;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;

namespace SimpleFileExplorer.Views.Dialogs;

/// <summary>
/// 基于 <c>Riok.Mapperly</c> 的编译期设置与规则对话框双向映射器（零运行时反射）：
/// 统一托管 <see cref="AppSettingsModel"/> ↔ <see cref="SettingsDialogViewModel"/>、
/// 规则编辑项 ViewModel ↔ Model 以及 <see cref="FolderViewRuleDialogViewModel"/> ↔ 视图配置模型映射。
/// </summary>
[Mapper(RequiredMappingStrategy = RequiredMappingStrategy.None)]
internal static partial class SettingsDialogMapper {
	[MapperIgnoreTarget(nameof(SettingsDialogViewModel.EnablePluginSystem))]
	[MapperIgnoreTarget(nameof(SettingsDialogViewModel.FolderViewRules))]
	[MapperIgnoreTarget(nameof(SettingsDialogViewModel.PathAliases))]
	[MapperIgnoreTarget(nameof(SettingsDialogViewModel.CustomHideRules))]
	[MapperIgnoreTarget(nameof(SettingsDialogViewModel.CustomIconRules))]
	[MapperIgnoreTarget(nameof(SettingsDialogViewModel.ThumbnailSizePresets))]
	[MapProperty(nameof(AppSettingsModel.Theme), nameof(SettingsDialogViewModel.SelectedTheme))]
	[MapProperty(nameof(AppSettingsModel.Language), nameof(SettingsDialogViewModel.SelectedLanguageCode))]
	[MapProperty(nameof(AppSettingsModel.ListFontSize), nameof(SettingsDialogViewModel.SelectedFontSize))]
	[MapProperty(nameof(AppSettingsModel.DetailsGridLines), nameof(SettingsDialogViewModel.SelectedDetailsGridLines))]
	[MapProperty(nameof(AppSettingsModel.LogVerbosity), nameof(SettingsDialogViewModel.SelectedLogVerbosity))]
	[MapProperty(nameof(AppSettingsModel.CompareMode), nameof(SettingsDialogViewModel.SelectedCompareMode))]
	[MapProperty(nameof(AppSettingsModel.ExternalCompareToolPreset), nameof(SettingsDialogViewModel.SelectedExternalCompareTool))]
	[MapProperty(nameof(AppSettingsModel.SizeUnitMode), nameof(SettingsDialogViewModel.SelectedSizeUnitMode))]
	[MapProperty(nameof(AppSettingsModel.StatusBarSizeUnitMode), nameof(SettingsDialogViewModel.SelectedStatusBarSizeUnitMode))]
	[MapProperty(nameof(AppSettingsModel.SizeGraphicStyle), nameof(SettingsDialogViewModel.SelectedSizeGraphicStyle))]
	[MapProperty(nameof(AppSettingsModel.ColumnClickSortOrder), nameof(SettingsDialogViewModel.SelectedColumnClickSortOrder))]
	[MapProperty(nameof(AppSettingsModel.PreviewPaneDockPosition), nameof(SettingsDialogViewModel.SelectedPreviewPaneDockPosition))]
	[MapProperty(nameof(AppSettingsModel.NonGitDockBehavior), nameof(SettingsDialogViewModel.SelectedNonGitDockBehavior))]
	[MapProperty(nameof(AppSettingsModel.ThumbnailStretchMode), nameof(SettingsDialogViewModel.SelectedThumbnailStretchMode))]
	public static partial void CopyScalarSettingsFromModel(AppSettingsModel source, SettingsDialogViewModel target);

	[MapperIgnoreSource(nameof(SettingsDialogViewModel.FolderViewRules))]
	[MapperIgnoreSource(nameof(SettingsDialogViewModel.PathAliases))]
	[MapperIgnoreSource(nameof(SettingsDialogViewModel.CustomHideRules))]
	[MapperIgnoreSource(nameof(SettingsDialogViewModel.CustomIconRules))]
	[MapperIgnoreSource(nameof(SettingsDialogViewModel.ThumbnailSizePresets))]
	[MapperIgnoreTarget(nameof(AppSettingsModel.FolderViewRules))]
	[MapperIgnoreTarget(nameof(AppSettingsModel.PathAliases))]
	[MapperIgnoreTarget(nameof(AppSettingsModel.ColorFilterRules))]
	[MapperIgnoreTarget(nameof(AppSettingsModel.CustomHideRules))]
	[MapperIgnoreTarget(nameof(AppSettingsModel.CustomIconRules))]
	[MapperIgnoreTarget(nameof(AppSettingsModel.ThumbnailSizePresets))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedTheme), nameof(AppSettingsModel.Theme))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedLanguageCode), nameof(AppSettingsModel.Language))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedFontSize), nameof(AppSettingsModel.ListFontSize))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedDetailsGridLines), nameof(AppSettingsModel.DetailsGridLines))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedLogVerbosity), nameof(AppSettingsModel.LogVerbosity))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedCompareMode), nameof(AppSettingsModel.CompareMode))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedExternalCompareTool), nameof(AppSettingsModel.ExternalCompareToolPreset))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedTerminal), nameof(AppSettingsModel.DefaultTerminal))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedSizeUnitMode), nameof(AppSettingsModel.SizeUnitMode))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedStatusBarSizeUnitMode), nameof(AppSettingsModel.StatusBarSizeUnitMode))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedSizeGraphicStyle), nameof(AppSettingsModel.SizeGraphicStyle))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedColumnClickSortOrder), nameof(AppSettingsModel.ColumnClickSortOrder))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedPreviewPaneDockPosition), nameof(AppSettingsModel.PreviewPaneDockPosition))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedNonGitDockBehavior), nameof(AppSettingsModel.NonGitDockBehavior))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedThumbnailStretchMode), nameof(AppSettingsModel.ThumbnailStretchMode))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedWaterfallOrientation), nameof(AppSettingsModel.WaterfallOrientation))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedWaterfallLabelMode), nameof(AppSettingsModel.WaterfallLabelMode))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedWaterfallGifPlaybackMode), nameof(AppSettingsModel.WaterfallGifPlaybackMode))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedWaterfallVideoPlaybackMode), nameof(AppSettingsModel.WaterfallVideoPlaybackMode))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedTabStripButtonsPosition), nameof(AppSettingsModel.TabStripButtonsPosition))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedTabAnimationStyle), nameof(AppSettingsModel.TabAnimationStyle))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedLastTabCloseBehavior), nameof(AppSettingsModel.LastTabCloseBehavior))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedCommandBarPlacement), nameof(AppSettingsModel.CommandBarPlacement))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedStatusBarSpanMode), nameof(AppSettingsModel.StatusBarSpanMode))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedIconStyleMode), nameof(AppSettingsModel.IconStyleMode))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedTreeRecentIndicatorStyle), nameof(AppSettingsModel.TreeRecentIndicatorStyle))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedRecentVisitedMaxCount), nameof(AppSettingsModel.RecentVisitedLocationsMaxCount))]
	[MapProperty(nameof(SettingsDialogViewModel.SelectedCategoryKey), nameof(AppSettingsModel.LastSettingsCategoryKey))]
	public static partial void CopyScalarSettingsToModel(SettingsDialogViewModel source, AppSettingsModel target);

	// 列表编辑项 ViewModel ↔ Model 双向映射

	[MapProperty(nameof(PathAliasModel.Enabled), nameof(PathAliasItemViewModel.IsEnabled))]
	public static partial void CopyFromModel(PathAliasModel source, PathAliasItemViewModel target);

	[MapProperty(nameof(PathAliasItemViewModel.IsEnabled), nameof(PathAliasModel.Enabled))]
	public static partial PathAliasModel ToModel(PathAliasItemViewModel source);

	public static partial void CopyFromModel(CustomHideRuleModel source, CustomHideRuleItemViewModel target);

	public static partial CustomHideRuleModel ToModel(CustomHideRuleItemViewModel source);

	public static partial void CopyFromModel(CustomIconRuleModel source, CustomIconRuleItemViewModel target);

	public static partial CustomIconRuleModel ToModel(CustomIconRuleItemViewModel source);

	public static partial void CopyFromModel(ColorFilterRuleModel source, ColorFilterRuleItemViewModel target);

	public static partial ColorFilterRuleModel ToModel(ColorFilterRuleItemViewModel source);

	// 文件夹视图规则 / 默认配置弹窗 ViewModel ↔ Model 双向映射

	[MapProperty(nameof(FolderViewRuleModel.Name), nameof(FolderViewRuleDialogViewModel.RuleName))]
	[MapProperty(nameof(FolderViewRuleModel.MatchScope), nameof(FolderViewRuleDialogViewModel.SelectedMatchScope))]
	[MapProperty(nameof(FolderViewRuleModel.SortColumn), nameof(FolderViewRuleDialogViewModel.SelectedSortColumn))]
	[MapProperty(nameof(FolderViewRuleModel.BranchMaxDepth), nameof(FolderViewRuleDialogViewModel.SelectedBranchMaxDepth))]
	public static partial void CopyRuleScalarFieldsFromModel(FolderViewRuleModel source, FolderViewRuleDialogViewModel target);

	[MapperIgnoreTarget(nameof(FolderViewRuleModel.Columns))]
	[MapperIgnoreTarget(nameof(FolderViewRuleModel.BranchColumns))]
	[MapProperty(nameof(FolderViewRuleDialogViewModel.RuleName), nameof(FolderViewRuleModel.Name))]
	[MapProperty(nameof(FolderViewRuleDialogViewModel.SelectedMatchScope), nameof(FolderViewRuleModel.MatchScope))]
	[MapProperty(nameof(FolderViewRuleDialogViewModel.SelectedViewMode), nameof(FolderViewRuleModel.ViewMode))]
	[MapProperty(nameof(FolderViewRuleDialogViewModel.SelectedSortColumn), nameof(FolderViewRuleModel.SortColumn))]
	[MapProperty(nameof(FolderViewRuleDialogViewModel.SelectedGroupBy), nameof(FolderViewRuleModel.GroupBy))]
	[MapProperty(nameof(FolderViewRuleDialogViewModel.SelectedBranchMaxDepth), nameof(FolderViewRuleModel.BranchMaxDepth))]
	public static partial void CopyRuleScalarFieldsToModel(FolderViewRuleDialogViewModel source, FolderViewRuleModel target);

	[MapperIgnoreTarget(nameof(DefaultFolderViewModel.Columns))]
	[MapProperty(nameof(FolderViewRuleDialogViewModel.SelectedViewMode), nameof(DefaultFolderViewModel.ViewMode))]
	[MapProperty(nameof(FolderViewRuleDialogViewModel.SelectedSortColumn), nameof(DefaultFolderViewModel.SortColumn))]
	[MapProperty(nameof(FolderViewRuleDialogViewModel.SelectedGroupBy), nameof(DefaultFolderViewModel.GroupBy))]
	public static partial void CopyDefaultProfileFieldsToModel(FolderViewRuleDialogViewModel source, DefaultFolderViewModel target);
}
