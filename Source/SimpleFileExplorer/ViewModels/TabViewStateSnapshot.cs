using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using System.Collections.Generic;

namespace SimpleFileExplorer.ViewModels;

public sealed record TabViewStateSnapshot(
	ExplorerViewMode ViewMode,
	FileSortOptions SortOptions,
	FileGroupOptions GroupOptions,
	int ListFontSize,
	int ThumbnailCardSize,
	int ThumbnailCardHeight,
	int WaterfallBaseSize,
	WaterfallOrientation WaterfallOrientation,
	WaterfallLabelMode WaterfallLabelMode,
	ThumbnailStretchMode ThumbnailStretchMode,
	bool HasExplicitThumbnailSizeOverride,
	bool HasExplicitThumbnailStretchOverride,
	bool HasExplicitWaterfallSizeOverride,
	bool HasExplicitWaterfallOptionsOverride,
	bool HasAdHocViewTweaks,
	string? CustomTitle,
	bool IsBranchViewActive,
	bool BranchIncludeFolders,
	bool BranchIncludeFoldersUserOverride,
	int BranchMaxDepth,
	bool BranchIncludeArchives,
	string? LiveFilterQuery,
	IReadOnlyList<ColumnStateSnapshot> DirectoryColumnSnapshots,
	IReadOnlyList<ColumnStateSnapshot> ThisPcColumnSnapshots,
	IReadOnlyList<ColumnStateSnapshot> BranchColumnSnapshots
);
