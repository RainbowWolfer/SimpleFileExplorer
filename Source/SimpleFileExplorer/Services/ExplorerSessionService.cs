using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using System.Collections.Generic;
using System.IO;

namespace SimpleFileExplorer.Services;

public sealed class TabSessionItemModel {
	public string Path { get; set; } = "此电脑";

	public bool IsLocked { get; set; } = false;

	public FileSortColumn SortColumn { get; set; } = FileSortColumn.Name;

	public bool SortAscending { get; set; } = true;

	public ExplorerViewMode ViewMode { get; set; } = ExplorerViewMode.Details;

	public FileGroupBy GroupBy { get; set; } = FileGroupBy.None;

	public bool GroupAscending { get; set; } = true;

	public int ThumbnailCardSize { get; set; } = ThumbnailSizePresetModel.DefaultWidth;

	public int ThumbnailCardHeight { get; set; } = 0;

	public int WaterfallBaseSize { get; set; } = 200;

	public WaterfallOrientation WaterfallOrientation { get; set; } = WaterfallOrientation.Horizontal;

	public WaterfallLabelMode WaterfallLabelMode { get; set; } = WaterfallLabelMode.HoverOverlay;

	public ThumbnailStretchMode ThumbnailStretchMode { get; set; } = ThumbnailStretchMode.UniformToFill;

	public bool HasExplicitWaterfallOptionsOverride { get; set; }

	public bool HasExplicitThumbnailStretchOverride { get; set; }

	public bool IsBranchViewActive { get; set; }

	public bool BranchIncludeFolders { get; set; } = true;

	public int BranchMaxDepth { get; set; }

	public bool BranchIncludeArchives { get; set; }

	public bool HasAdHocViewTweaks { get; set; }

	public int ListFontSize { get; set; } = 14;

	public string? CustomTitle { get; set; }

	public bool IsDedicatedSearchTab { get; set; } = false;

	public bool IsSearchWorkbenchExpanded { get; set; } = false;

	public string? SearchRootPath { get; set; }

	public string? SearchQuery { get; set; }

	public RecursiveSearchFilterProfile? SearchFilterProfile { get; set; }

	public List<string>? ExpandedTreePaths { get; set; }

	public List<string>? ExpandedQuickAccessTreePaths { get; set; }

	public string? TreeSelectedPath { get; set; }

	public bool TreeSelectedInQuickAccess { get; set; }

	public bool? TreeQuickAccessExpanded { get; set; }

	public bool? TreeThisPcExpanded { get; set; }

	public double TreeVerticalScrollOffset { get; set; }

	public static TabSessionItemModel FromTab(ViewModels.ExplorerTabViewModel tab) {
		ViewModels.TabViewStateSnapshot state = tab.ExportViewStateSnapshot();
		return new TabSessionItemModel {
			Path = tab.CurrentLocation.AddressText,
			IsLocked = tab.IsLocked,
			SortColumn = state.SortOptions.Column,
			SortAscending = state.SortOptions.Ascending,
			ViewMode = state.ViewMode,
			GroupBy = state.GroupOptions.GroupBy,
			GroupAscending = state.GroupOptions.Ascending,
			ThumbnailCardSize = state.ThumbnailCardSize,
			ThumbnailCardHeight = state.ThumbnailCardHeight,
			WaterfallBaseSize = state.WaterfallBaseSize,
			WaterfallOrientation = state.WaterfallOrientation,
			WaterfallLabelMode = state.WaterfallLabelMode,
			ThumbnailStretchMode = state.ThumbnailStretchMode,
			HasExplicitWaterfallOptionsOverride = state.HasExplicitWaterfallOptionsOverride,
			HasExplicitThumbnailStretchOverride = state.HasExplicitThumbnailStretchOverride,
			IsBranchViewActive = state.IsBranchViewActive,
			BranchIncludeFolders = state.BranchIncludeFolders,
			BranchMaxDepth = state.BranchMaxDepth,
			BranchIncludeArchives = state.BranchIncludeArchives,
			HasAdHocViewTweaks = state.HasAdHocViewTweaks,
			ListFontSize = state.ListFontSize,
			CustomTitle = state.CustomTitle,
			IsDedicatedSearchTab = tab.IsDedicatedSearchTab,
			IsSearchWorkbenchExpanded = tab.IsSearchWorkbenchExpanded,
			SearchRootPath = tab.IsDedicatedSearchTab ? tab.SearchRootPath : null,
			SearchQuery = tab.IsDedicatedSearchTab ? tab.FilterOrSearchQuery : null,
			SearchFilterProfile = tab.IsDedicatedSearchTab ? tab.SearchFilterProfile : null,
		};
	}

	public ViewModels.TabViewStateSnapshot ToViewStateSnapshot(IReadOnlyList<ColumnStateSnapshot>? sessionBranchCols = null) => new(
		ViewMode: ViewMode,
		SortOptions: new FileSortOptions(SortColumn, SortAscending, FoldersFirst: true),
		GroupOptions: new FileGroupOptions(GroupBy, GroupAscending),
		ListFontSize: ListFontSize > 0 ? ListFontSize : 14,
		ThumbnailCardSize: ThumbnailCardSize > 0 ? ThumbnailCardSize : ThumbnailSizePresetModel.DefaultWidth,
		ThumbnailCardHeight: ThumbnailCardHeight,
		WaterfallBaseSize: WaterfallBaseSize,
		WaterfallOrientation: WaterfallOrientation,
		WaterfallLabelMode: WaterfallLabelMode,
		ThumbnailStretchMode: ThumbnailStretchMode,
		HasExplicitThumbnailSizeOverride: false,
		HasExplicitThumbnailStretchOverride: HasExplicitThumbnailStretchOverride,
		HasExplicitWaterfallSizeOverride: false,
		HasExplicitWaterfallOptionsOverride: HasExplicitWaterfallOptionsOverride,
		HasAdHocViewTweaks: HasAdHocViewTweaks,
		CustomTitle: CustomTitle,
		IsBranchViewActive: IsBranchViewActive,
		BranchIncludeFolders: BranchIncludeFolders,
		BranchIncludeFoldersUserOverride: IsBranchViewActive,
		BranchMaxDepth: BranchMaxDepth,
		BranchIncludeArchives: BranchIncludeArchives,
		LiveFilterQuery: null,
		DirectoryColumnSnapshots: [],
		ThisPcColumnSnapshots: [],
		BranchColumnSnapshots: sessionBranchCols is { Count: > 0 }
			? FolderViewProfileService.CloneColumnSnapshots(sessionBranchCols)
			: []
	);
}

public sealed class ExplorerSessionModel {
	public double WindowWidth { get; set; } = 1080.0;

	public double WindowHeight { get; set; } = 680.0;

	public double? WindowLeft { get; set; }

	public double? WindowTop { get; set; }

	public bool IsMaximized { get; set; } = false;

	public double SidebarWidth { get; set; } = 248.0;

	public double FilterBoxWidth { get; set; } = 240.0;

	public bool IsPreviewPaneOpen { get; set; } = false;

	public double PreviewPaneWidth { get; set; } = 360.0;

	public double PreviewPaneHeight { get; set; } = 240.0;

	public int ActiveTabIndex { get; set; } = 0;

	public bool IsWelcomePageSession { get; set; } = false;

	public List<TabSessionItemModel> Tabs { get; set; } = [];

	public List<ColumnStateSnapshot> DirectoryColumns { get; set; } = [];

	public List<ColumnStateSnapshot> ThisPcColumns { get; set; } = [];

	public List<ColumnStateSnapshot> SearchResultColumns { get; set; } = [];

	public List<ColumnStateSnapshot> BranchViewColumns { get; set; } = [];
}

/// <summary>
/// 窗口几何位置、左树宽度、多标签集合与表格列宽的 System.Text.Json 本地会话持久化服务。
/// </summary>
public sealed class ExplorerSessionService : JsonSettingsServiceBase<ExplorerSessionModel> {
	public static ExplorerSessionService Instance { get; }

	static ExplorerSessionService() {
		Instance = new ExplorerSessionService();
		Instance.LoadSettings();
	}

	private ExplorerSessionService() {
	}

	public override string FilePath => Path.Combine(FolderConfig.DataFolder, "Session.json");

	public override ExplorerSessionModel GetDefaultModel() => new();
}
