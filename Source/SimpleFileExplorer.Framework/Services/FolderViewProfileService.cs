using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace SimpleFileExplorer.Framework.Services;

/// <summary>
/// 全局基准默认视图模型（分别维护「常规目录默认视图」与「此电脑默认视图」）。
/// </summary>
public sealed class DefaultFolderViewModel {
	public ExplorerViewMode ViewMode { get; set; } = ExplorerViewMode.Details;

	public int ListFontSize { get; set; } = 14;

	public int ThumbnailCardSize { get; set; } = ThumbnailSizePresetModel.DefaultWidth;

	public int ThumbnailCardHeight { get; set; } = 0;

	public int WaterfallBaseSize { get; set; } = WaterfallViewLimits.DefaultBaseSize;

	public WaterfallOrientation WaterfallOrientation { get; set; } = WaterfallOrientation.Horizontal;

	public WaterfallLabelMode WaterfallLabelMode { get; set; } = WaterfallLabelMode.HoverOverlay;

	public ThumbnailStretchMode ThumbnailStretchMode { get; set; } = ThumbnailStretchMode.UniformToFill;

	public FileSortColumn SortColumn { get; set; } = FileSortColumn.Name;

	public bool SortAscending { get; set; } = true;

	public FileGroupBy GroupBy { get; set; } = FileGroupBy.None;

	public bool GroupAscending { get; set; } = true;

	public List<ColumnStateSnapshot> Columns { get; set; } = [];

	public void NormalizeInPlace(bool isThisPc) {
		if (ListFontSize < 10 || ListFontSize > 28 || (ListFontSize & 1) != 0) {
			ListFontSize = 14;
		}
		ThumbnailCardSize = ThumbnailSizePresetModel.ClampDimension(ThumbnailCardSize);
		ThumbnailCardHeight = ThumbnailSizePresetModel.ResolveHeight(ThumbnailCardSize, ThumbnailCardHeight);
		WaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(WaterfallBaseSize);
		if (!Enum.IsDefined(WaterfallOrientation)) {
			WaterfallOrientation = WaterfallOrientation.Horizontal;
		}
		if (!Enum.IsDefined(WaterfallLabelMode)) {
			WaterfallLabelMode = WaterfallLabelMode.HoverOverlay;
		}
		if (!Enum.IsDefined(ThumbnailStretchMode)) {
			ThumbnailStretchMode = ThumbnailStretchMode.UniformToFill;
		}

		if (!isThisPc && ViewMode is ExplorerViewMode.ThisPcContentBars or ExplorerViewMode.ThisPcTiles) {
			ViewMode = ExplorerViewMode.Details;
		}
		if (isThisPc && ViewMode == ExplorerViewMode.Waterfall) {
			ViewMode = ExplorerViewMode.ThisPcContentBars;
		}
		if (!isThisPc && GroupBy == FileGroupBy.DriveType) {
			GroupBy = FileGroupBy.None;
		}
		Columns ??= [];
	}

	public DefaultFolderViewModel Clone() {
		List<ColumnStateSnapshot> colsCopy = new(Columns.Count);
		foreach (ColumnStateSnapshot col in Columns) {
			colsCopy.Add(new ColumnStateSnapshot(col.Kind, col.Width, col.IsVisible));
		}

		return new DefaultFolderViewModel {
			ViewMode = ViewMode,
			ListFontSize = ListFontSize,
			ThumbnailCardSize = ThumbnailCardSize,
			ThumbnailCardHeight = ThumbnailCardHeight,
			WaterfallBaseSize = WaterfallBaseSize,
			WaterfallOrientation = WaterfallOrientation,
			WaterfallLabelMode = WaterfallLabelMode,
			ThumbnailStretchMode = ThumbnailStretchMode,
			SortColumn = SortColumn,
			SortAscending = SortAscending,
			GroupBy = GroupBy,
			GroupAscending = GroupAscending,
			Columns = colsCopy,
		};
	}

	public static DefaultFolderViewModel CreateDirectoryDefault() => new() {
		ViewMode = ExplorerViewMode.Details,
		ListFontSize = 14,
		ThumbnailCardSize = ThumbnailSizePresetModel.DefaultWidth,
		ThumbnailCardHeight = ThumbnailSizePresetModel.DefaultHeight,
		SortColumn = FileSortColumn.Name,
		SortAscending = true,
		GroupBy = FileGroupBy.None,
		GroupAscending = true,
		Columns = [],
	};

	public static DefaultFolderViewModel CreateThisPcDefault() => new() {
		ViewMode = ExplorerViewMode.ThisPcContentBars,
		ListFontSize = 14,
		ThumbnailCardSize = ThumbnailSizePresetModel.DefaultWidth,
		ThumbnailCardHeight = ThumbnailSizePresetModel.DefaultHeight,
		SortColumn = FileSortColumn.Name,
		SortAscending = true,
		GroupBy = FileGroupBy.DriveType,
		GroupAscending = true,
		Columns = [],
	};
}

/// <summary>
/// 精确路径型文件夹视图规则的作用范围。
/// </summary>
public enum FolderRuleMatchScope : byte {
	ThisFolderOnly = 0,
	ThisFolderAndSubfolders = 1,
	SubfoldersOnly = 2,
}

/// <summary>
/// 针对特定路径、通配符或正则表达式的文件夹视图规则模型。
/// 支持分项勾选覆盖（未勾选项自动继承全局默认视图）与可选“自动保存更改”。
/// </summary>
public sealed class FolderViewRuleModel {
	private bool includeSubfolders;
	private FolderRuleMatchScope? matchScope;

	public string Id { get; set; } = Guid.NewGuid().ToString("N");

	public bool IsEnabled { get; set; } = true;

	public string Name { get; set; } = string.Empty;

	/// <summary>
	/// 匹配表达式：支持精确路径、分号分隔多路径通配（如 <c>F:\Collection\*; *\Screenshots*</c>）或 <c>regex:...</c>。
	/// </summary>
	public string Pattern { get; set; } = string.Empty;

	public bool MatchCase { get; set; } = false;

	/// <summary>
	/// 兼容旧配置字段：是否作用于子文件夹（与 <see cref="MatchScope"/> 双向同步）。
	/// </summary>
	public bool IncludeSubfolders {
		get => includeSubfolders;
		set {
			includeSubfolders = value;
			if (!value) {
				if (matchScope is not null) {
					matchScope = FolderRuleMatchScope.ThisFolderOnly;
				}
			} else if (matchScope == FolderRuleMatchScope.ThisFolderOnly) {
				matchScope = FolderRuleMatchScope.ThisFolderAndSubfolders;
			}
		}
	}

	/// <summary>
	/// 精确路径规则的匹配范围：仅当前目录、当前及子文件夹、或仅子文件夹（不含本目录）。
	/// </summary>
	public FolderRuleMatchScope MatchScope {
		get => matchScope ?? (includeSubfolders ? FolderRuleMatchScope.ThisFolderAndSubfolders : FolderRuleMatchScope.ThisFolderOnly);
		set {
			FolderRuleMatchScope normalized = Enum.IsDefined(value) ? value : FolderRuleMatchScope.ThisFolderOnly;
			matchScope = normalized;
			includeSubfolders = normalized != FolderRuleMatchScope.ThisFolderOnly;
		}
	}

	public bool AutoSaveChanges { get; set; } = false;

	// 1. 视图模式与尺寸
	public bool ApplyViewModeAndSize { get; set; } = true;

	public ExplorerViewMode ViewMode { get; set; } = ExplorerViewMode.Details;

	public int ThumbnailCardSize { get; set; } = 208;

	public int ThumbnailCardHeight { get; set; } = 0;

	public int WaterfallBaseSize { get; set; } = WaterfallViewLimits.DefaultBaseSize;

	public WaterfallOrientation WaterfallOrientation { get; set; } = WaterfallOrientation.Horizontal;

	public WaterfallLabelMode WaterfallLabelMode { get; set; } = WaterfallLabelMode.HoverOverlay;

	public ThumbnailStretchMode ThumbnailStretchMode { get; set; } = ThumbnailStretchMode.UniformToFill;

	public int ListFontSize { get; set; } = 14;

	// 2. 排序与分组
	public bool ApplySortAndGroup { get; set; } = true;

	public FileSortColumn SortColumn { get; set; } = FileSortColumn.Name;

	public bool SortAscending { get; set; } = true;

	public FileGroupBy GroupBy { get; set; } = FileGroupBy.None;

	public bool GroupAscending { get; set; } = true;

	// 3. 表格列布局（顺序、宽度、显隐）
	public bool ApplyColumnLayout { get; set; } = false;

	public List<ColumnStateSnapshot> Columns { get; set; } = [];

	public List<ColumnStateSnapshot> BranchColumns { get; set; } = [];

	// 4. 默认可视过滤词（进入目录自动填入实时过滤框）
	public bool ApplyVisualFilter { get; set; } = false;

	public string VisualFilter { get; set; } = string.Empty;

	// 5. 展开视图（Alt+4）
	public bool ApplyBranchView { get; set; } = false;

	public bool EnableBranchView { get; set; } = false;

	public bool BranchIncludeFolders { get; set; } = true;

	public int BranchMaxDepth { get; set; } = 0;

	public bool BranchIncludeArchives { get; set; } = false;

	public void NormalizeInPlace() {
		if (string.IsNullOrWhiteSpace(Id)) {
			Id = Guid.NewGuid().ToString("N");
		}
		Name = (Name ?? string.Empty).Trim();
		Pattern = (Pattern ?? string.Empty).Trim();
		VisualFilter = (VisualFilter ?? string.Empty).Trim();
		MatchScope = MatchScope;
		if (ListFontSize < 10 || ListFontSize > 28 || (ListFontSize & 1) != 0) {
			ListFontSize = 14;
		}
		ThumbnailCardSize = ThumbnailSizePresetModel.ClampDimension(ThumbnailCardSize);
		ThumbnailCardHeight = ThumbnailSizePresetModel.ResolveHeight(ThumbnailCardSize, ThumbnailCardHeight);
		WaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(WaterfallBaseSize);
		if (!Enum.IsDefined(WaterfallOrientation)) {
			WaterfallOrientation = WaterfallOrientation.Horizontal;
		}
		if (!Enum.IsDefined(WaterfallLabelMode)) {
			WaterfallLabelMode = WaterfallLabelMode.HoverOverlay;
		}
		if (!Enum.IsDefined(ThumbnailStretchMode)) {
			ThumbnailStretchMode = ThumbnailStretchMode.UniformToFill;
		}
		BranchMaxDepth = Math.Max(0, BranchMaxDepth);
		Columns ??= [];
		BranchColumns ??= [];
	}

	public FolderViewRuleModel Clone() {
		List<ColumnStateSnapshot> colsCopy = new(Columns.Count);
		foreach (ColumnStateSnapshot col in Columns) {
			colsCopy.Add(new ColumnStateSnapshot(col.Kind, col.Width, col.IsVisible));
		}

		List<ColumnStateSnapshot> branchColsCopy = new(BranchColumns.Count);
		foreach (ColumnStateSnapshot col in BranchColumns) {
			branchColsCopy.Add(new ColumnStateSnapshot(col.Kind, col.Width, col.IsVisible));
		}

		return new FolderViewRuleModel {
			Id = Id,
			IsEnabled = IsEnabled,
			Name = Name,
			Pattern = Pattern,
			MatchCase = MatchCase,
			MatchScope = MatchScope,
			AutoSaveChanges = AutoSaveChanges,
			ApplyViewModeAndSize = ApplyViewModeAndSize,
			ViewMode = ViewMode,
			ThumbnailCardSize = ThumbnailCardSize,
			ThumbnailCardHeight = ThumbnailCardHeight,
			WaterfallBaseSize = WaterfallBaseSize,
			WaterfallOrientation = WaterfallOrientation,
			WaterfallLabelMode = WaterfallLabelMode,
			ThumbnailStretchMode = ThumbnailStretchMode,
			ListFontSize = ListFontSize,
			ApplySortAndGroup = ApplySortAndGroup,
			SortColumn = SortColumn,
			SortAscending = SortAscending,
			GroupBy = GroupBy,
			GroupAscending = GroupAscending,
			ApplyColumnLayout = ApplyColumnLayout,
			Columns = colsCopy,
			BranchColumns = branchColsCopy,
			ApplyVisualFilter = ApplyVisualFilter,
			VisualFilter = VisualFilter,
			ApplyBranchView = ApplyBranchView,
			EnableBranchView = EnableBranchView,
			BranchIncludeFolders = BranchIncludeFolders,
			BranchMaxDepth = BranchMaxDepth,
			BranchIncludeArchives = BranchIncludeArchives,
		};
	}

	public string GetDisplayTitle() {
		if (!string.IsNullOrWhiteSpace(Name)) {
			return Name;
		}
		return string.IsNullOrWhiteSpace(Pattern) ? "未命名规则" : Pattern;
	}

	public string GetAppliedSummary() {
		List<string> parts = new(6);

		if (ApplyViewModeAndSize) {
			string modeText = ViewMode switch {
				ExplorerViewMode.Thumbnails => $"缩略图 ({ThumbnailSizePresetModel.FormatDimensionsCompact(ThumbnailCardSize, ThumbnailCardHeight)}px)",
				ExplorerViewMode.Waterfall => $"{(WaterfallOrientation == WaterfallOrientation.Vertical ? "纵向瀑布流" : "横向瀑布流")} ({WaterfallViewLimits.ClampBaseSize(WaterfallBaseSize)}px)",
				ExplorerViewMode.ThisPcContentBars => "此电脑宽容量条",
				ExplorerViewMode.ThisPcTiles => "此电脑磁贴",
				_ => $"表格 ({ListFontSize}px)",
			};
			parts.Add(modeText);
		}

		if (ApplyBranchView && EnableBranchView) {
			string depthText = BranchMaxDepth > 0 ? $"{BranchMaxDepth}层" : "不限";
			string folderText = BranchIncludeFolders ? "含目录" : "仅文件";
			parts.Add($"展开视图 ({folderText}·{depthText})");
		}

		if (ApplySortAndGroup) {
			string sortDir = SortAscending ? "↑" : "↓";
			string sortCol = GetSortColumnShortName(SortColumn);
			if (GroupBy != FileGroupBy.None) {
				string grpName = FileGroupOptions.GetDisplayLabel(GroupBy, ViewMode is ExplorerViewMode.ThisPcContentBars or ExplorerViewMode.ThisPcTiles);
				parts.Add($"按{grpName}分组，{sortCol}{sortDir}");
			} else {
				parts.Add($"排序:{sortCol}{sortDir}");
			}
		}

		if (ApplyColumnLayout) {
			int visCount = 0;
			foreach (ColumnStateSnapshot c in Columns) {
				if (c.IsVisible) {
					visCount++;
				}
			}
			parts.Add(visCount > 0 ? $"列布局 ({visCount}列)" : "自定义列布局");
		}

		if (ApplyVisualFilter && !string.IsNullOrWhiteSpace(VisualFilter)) {
			parts.Add($"过滤:{VisualFilter}");
		}

		if (AutoSaveChanges) {
			parts.Add("自动保存");
		}

		return parts.Count > 0 ? string.Join("，", parts) : "继承默认视图";
	}

	public static string GetSortColumnShortName(FileSortColumn col) => col switch {
		FileSortColumn.Name => "名称",
		FileSortColumn.ModifiedTime => "修改时间",
		FileSortColumn.CreatedTime => "创建时间",
		FileSortColumn.Type => "类型",
		FileSortColumn.Size => "大小",
		FileSortColumn.Extension => "扩展名",
		FileSortColumn.ParentPath => "路径",
		FileSortColumn.ImageDimensions => "尺寸",
		FileSortColumn.MediaDuration => "时长",
		FileSortColumn.FileVersion => "版本",
		FileSortColumn.FileHash => "哈希",
		FileSortColumn.DriveFreeSpace => "可用空间",
		_ => "名称",
	};

	public static string GetColumnDisplayTitle(DetailsColumnKind kind) => kind switch {
		DetailsColumnKind.RowNumber => "#",
		DetailsColumnKind.Name => "名称",
		DetailsColumnKind.Type => "类型",
		DetailsColumnKind.Size => "大小",
		DetailsColumnKind.ModifiedTime => "修改时间",
		DetailsColumnKind.CreatedTime => "创建时间",
		DetailsColumnKind.DriveFreeSpace => "可用空间",
		DetailsColumnKind.DriveUsageBar => "空间占用",
		DetailsColumnKind.ParentPath => "所在路径",
		DetailsColumnKind.ImageDimensions => "分辨率",
		DetailsColumnKind.MediaInfo => "音视频时长",
		DetailsColumnKind.FileVersion => "产品版本",
		DetailsColumnKind.FileHash => "文件校验",
		_ => kind.ToString(),
	};
}

public enum FolderRuleMatchTier : byte {
	None = 0,
	Regex = 1,
	PathOrWildcard = 2,
	ExactPath = 3,
}

public readonly record struct FolderRuleMatchRank(
	FolderRuleMatchTier Tier,
	int AnchoredLiteralPrefixLength,
	int TotalLiteralLength,
	bool IsConcreteAncestorRule
) : IComparable<FolderRuleMatchRank> {
	public bool IsMatch => Tier != FolderRuleMatchTier.None;

	public int CompareTo(FolderRuleMatchRank other) {
		int tierCmp = ((int)Tier).CompareTo((int)other.Tier);
		if (tierCmp != 0) {
			return tierCmp;
		}
		int anchorCmp = AnchoredLiteralPrefixLength.CompareTo(other.AnchoredLiteralPrefixLength);
		if (anchorCmp != 0) {
			return anchorCmp;
		}
		int litCmp = TotalLiteralLength.CompareTo(other.TotalLiteralLength);
		if (litCmp != 0) {
			return litCmp;
		}
		return IsConcreteAncestorRule.CompareTo(other.IsConcreteAncestorRule);
	}
}

public sealed class ResolvedFolderViewProfile {
	public required bool IsThisPcLocation { get; init; }

	public required ExplorerViewMode ViewMode { get; init; }

	public required int ListFontSize { get; init; }

	public required int ThumbnailCardSize { get; init; }

	public int ThumbnailCardHeight { get; init; }

	public int WaterfallBaseSize { get; init; } = WaterfallViewLimits.DefaultBaseSize;

	public WaterfallOrientation WaterfallOrientation { get; init; } = WaterfallOrientation.Horizontal;

	public WaterfallLabelMode WaterfallLabelMode { get; init; } = WaterfallLabelMode.HoverOverlay;

	public ThumbnailStretchMode ThumbnailStretchMode { get; init; } = ThumbnailStretchMode.UniformToFill;

	public required FileSortOptions SortOptions { get; init; }

	public required FileGroupOptions GroupOptions { get; init; }

	public required IReadOnlyList<ColumnStateSnapshot> Columns { get; init; }

	public IReadOnlyList<ColumnStateSnapshot> BranchColumns { get; init; } = [];

	public required string VisualFilter { get; init; }

	public bool EnableBranchView { get; init; }

	public bool BranchIncludeFolders { get; init; } = true;

	public int BranchMaxDepth { get; init; }

	public bool BranchIncludeArchives { get; init; }

	public FolderViewRuleModel? MatchedRule { get; init; }

	public bool HasMatchedRule => MatchedRule is not null;
}

public readonly record struct CurrentFolderViewSnapshot(
	ExplorerViewMode ViewMode,
	int ListFontSize,
	int ThumbnailCardSize,
	FileSortOptions SortOptions,
	FileGroupOptions GroupOptions,
	IReadOnlyList<ColumnStateSnapshot> Columns,
	string VisualFilter = "",
	int ThumbnailCardHeight = 0,
	int WaterfallBaseSize = WaterfallViewLimits.DefaultBaseSize,
	WaterfallOrientation WaterfallOrientation = WaterfallOrientation.Horizontal,
	WaterfallLabelMode WaterfallLabelMode = WaterfallLabelMode.HoverOverlay,
	ThumbnailStretchMode ThumbnailStretchMode = ThumbnailStretchMode.UniformToFill,
	bool IsBranchViewActive = false,
	bool BranchIncludeFolders = true,
	int BranchMaxDepth = 0,
	bool BranchIncludeArchives = false,
	IReadOnlyList<ColumnStateSnapshot>? BranchColumns = null
);

public interface IFolderViewProfileService {
	ResolvedFolderViewProfile ResolveProfile(ExplorerLocation location, AppSettingsModel? settingsOverride = null);

	FolderRuleMatchRank EvaluateRuleMatch(FolderViewRuleModel rule, ExplorerLocation location);

	void SaveAsGlobalDefault(bool isThisPc, in CurrentFolderViewSnapshot snapshot, AppSettingsModel? settingsOverride = null);

	FolderViewRuleModel SaveOrUpdateRuleForLocation(
		ExplorerLocation location,
		in CurrentFolderViewSnapshot snapshot,
		bool includeSubfolders = false,
		bool autoSaveChanges = true,
		AppSettingsModel? settingsOverride = null
	);

	bool TryAutoSaveMatchedRule(
		string? matchedRuleId,
		in CurrentFolderViewSnapshot snapshot,
		AppSettingsModel? settingsOverride = null
	);

	bool RemoveRuleById(string ruleId, AppSettingsModel? settingsOverride = null);
}

/// <summary>
/// 文件夹视图规则解析、智能精确度匹配与分项继承服务：
/// 优先级：精确路径 &gt; 更深层子路径 / 更长固定前缀通配 &gt; 非锚定通配 &gt; 正则表达式 &gt; 全局默认视图（同级按列表先后顺序）。
/// </summary>
public sealed class FolderViewProfileService : IFolderViewProfileService {
	public static FolderViewProfileService Instance { get; } = new();

	private FolderViewProfileService() {
	}

	public ResolvedFolderViewProfile ResolveProfile(ExplorerLocation location, AppSettingsModel? settingsOverride = null) {
		AppSettingsModel settings = settingsOverride ?? AppSettingsService.Instance.Model;
		bool isThisPc = location.Kind == LocationKind.ThisPc;
		DefaultFolderViewModel baseDefault = isThisPc
			? settings.DefaultThisPcView
			: settings.DefaultDirectoryView;

		ExplorerViewMode viewMode = baseDefault.ViewMode;
		int listFontSize = baseDefault.ListFontSize;
		int thumbSize = baseDefault.ThumbnailCardSize;
		int thumbHeight = ThumbnailSizePresetModel.ResolveHeight(baseDefault.ThumbnailCardSize, baseDefault.ThumbnailCardHeight);
		int waterfallBaseSize = WaterfallViewLimits.ClampBaseSize(baseDefault.WaterfallBaseSize);
		WaterfallOrientation waterfallOrientation = Enum.IsDefined(baseDefault.WaterfallOrientation)
			? baseDefault.WaterfallOrientation
			: settings.WaterfallOrientation;
		WaterfallLabelMode waterfallLabelMode = Enum.IsDefined(baseDefault.WaterfallLabelMode)
			? baseDefault.WaterfallLabelMode
			: settings.WaterfallLabelMode;
		ThumbnailStretchMode thumbnailStretchMode = Enum.IsDefined(baseDefault.ThumbnailStretchMode)
			? baseDefault.ThumbnailStretchMode
			: settings.ThumbnailStretchMode;
		FileSortOptions sort = new(baseDefault.SortColumn, baseDefault.SortAscending, FoldersFirst: true);
		FileGroupOptions group = new(baseDefault.GroupBy, baseDefault.GroupAscending);
		IReadOnlyList<ColumnStateSnapshot> cols = baseDefault.Columns;
		IReadOnlyList<ColumnStateSnapshot> branchCols = [];
		string visualFilter = string.Empty;
		bool enableBranchView = false;
		bool branchIncludeFolders = true;
		int branchMaxDepth = 0;
		bool branchIncludeArchives = false;
		FolderViewRuleModel? bestRule = null;

		// 「此电脑」全软件唯一，仅由独立的 DefaultThisPcView 管理，不参与文件夹路径规则匹配以避免双重配置冲突
		if (!isThisPc && settings.EnableFolderViewRules && settings.FolderViewRules.Count > 0) {
			FolderRuleMatchRank bestRank = default;
			for (int i = 0; i < settings.FolderViewRules.Count; i++) {
				FolderViewRuleModel candidate = settings.FolderViewRules[i];
				if (candidate is null || !candidate.IsEnabled || string.IsNullOrWhiteSpace(candidate.Pattern)) {
					continue;
				}

				FolderRuleMatchRank rank = EvaluateRuleMatch(candidate, location);
				if (!rank.IsMatch) {
					continue;
				}

				if (bestRule is null || rank.CompareTo(bestRank) > 0) {
					bestRule = candidate;
					bestRank = rank;
				}
			}
		}

		if (bestRule is not null) {
			if (bestRule.ApplyViewModeAndSize) {
				ExplorerViewMode ruleMode = bestRule.ViewMode;
				if (!isThisPc && ruleMode is ExplorerViewMode.ThisPcContentBars or ExplorerViewMode.ThisPcTiles) {
					ruleMode = ExplorerViewMode.Details;
				}
				viewMode = ruleMode;
				listFontSize = bestRule.ListFontSize;
				thumbSize = bestRule.ThumbnailCardSize;
				thumbHeight = ThumbnailSizePresetModel.ResolveHeight(bestRule.ThumbnailCardSize, bestRule.ThumbnailCardHeight);
				waterfallBaseSize = WaterfallViewLimits.ClampBaseSize(bestRule.WaterfallBaseSize);
				waterfallOrientation = Enum.IsDefined(bestRule.WaterfallOrientation)
					? bestRule.WaterfallOrientation
					: waterfallOrientation;
				waterfallLabelMode = Enum.IsDefined(bestRule.WaterfallLabelMode)
					? bestRule.WaterfallLabelMode
					: waterfallLabelMode;
				thumbnailStretchMode = Enum.IsDefined(bestRule.ThumbnailStretchMode)
					? bestRule.ThumbnailStretchMode
					: thumbnailStretchMode;
			}

			if (bestRule.ApplySortAndGroup) {
				sort = new FileSortOptions(bestRule.SortColumn, bestRule.SortAscending, FoldersFirst: true);
				FileGroupBy grpBy = (!isThisPc && bestRule.GroupBy == FileGroupBy.DriveType)
					? FileGroupBy.None
					: bestRule.GroupBy;
				group = new FileGroupOptions(grpBy, bestRule.GroupAscending);
			}

			if (bestRule.ApplyColumnLayout) {
				if (bestRule.Columns is { Count: > 0 }) {
					cols = bestRule.Columns;
				}
				if (bestRule.BranchColumns is { Count: > 0 }) {
					branchCols = bestRule.BranchColumns;
				}
			}

			if (bestRule.ApplyVisualFilter && !string.IsNullOrWhiteSpace(bestRule.VisualFilter)) {
				visualFilter = bestRule.VisualFilter.Trim();
			}

			if (bestRule.ApplyBranchView) {
				enableBranchView = bestRule.EnableBranchView;
				branchIncludeFolders = bestRule.BranchIncludeFolders;
				branchMaxDepth = Math.Max(0, bestRule.BranchMaxDepth);
				branchIncludeArchives = bestRule.BranchIncludeArchives;
			}
		}

		if (!isThisPc && viewMode is ExplorerViewMode.ThisPcContentBars or ExplorerViewMode.ThisPcTiles) {
			viewMode = ExplorerViewMode.Details;
		}
		if (isThisPc && viewMode == ExplorerViewMode.Waterfall) {
			viewMode = ExplorerViewMode.ThisPcContentBars;
		}

		int clampedThumbW = ThumbnailSizePresetModel.ClampDimension(thumbSize);
		return new ResolvedFolderViewProfile {
			IsThisPcLocation = isThisPc,
			ViewMode = viewMode,
			ListFontSize = Math.Clamp(listFontSize, 10, 28),
			ThumbnailCardSize = clampedThumbW,
			ThumbnailCardHeight = ThumbnailSizePresetModel.ResolveHeight(clampedThumbW, thumbHeight),
			WaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(waterfallBaseSize),
			WaterfallOrientation = Enum.IsDefined(waterfallOrientation) ? waterfallOrientation : WaterfallOrientation.Horizontal,
			WaterfallLabelMode = Enum.IsDefined(waterfallLabelMode) ? waterfallLabelMode : WaterfallLabelMode.HoverOverlay,
			ThumbnailStretchMode = Enum.IsDefined(thumbnailStretchMode) ? thumbnailStretchMode : ThumbnailStretchMode.UniformToFill,
			SortOptions = sort,
			GroupOptions = group,
			Columns = CloneColumnSnapshots(cols),
			BranchColumns = CloneColumnSnapshots(branchCols),
			VisualFilter = visualFilter,
			EnableBranchView = enableBranchView,
			BranchIncludeFolders = branchIncludeFolders,
			BranchMaxDepth = branchMaxDepth,
			BranchIncludeArchives = branchIncludeArchives,
			MatchedRule = bestRule,
		};
	}

	public FolderRuleMatchRank EvaluateRuleMatch(FolderViewRuleModel rule, ExplorerLocation location) {
		if (rule is null || string.IsNullOrWhiteSpace(rule.Pattern)) {
			return default;
		}

		string rawPattern = rule.Pattern.Trim();
		List<string> candidateTargets = BuildCandidateTargetStrings(location);
		if (candidateTargets.Count == 0) {
			return default;
		}

		// 1. 正则表达式（regex: 前缀，整段作为单个正则不按分号切分）
		if (rawPattern.StartsWith("regex:", StringComparison.OrdinalIgnoreCase)) {
			string regexBody = rawPattern[6..].Trim();
			if (regexBody.Length == 0) {
				return default;
			}

			try {
				RegexOptions opts = RegexOptions.CultureInvariant;
				if (!rule.MatchCase) {
					opts |= RegexOptions.IgnoreCase;
				}
				for (int i = 0; i < candidateTargets.Count; i++) {
					if (Regex.IsMatch(candidateTargets[i], regexBody, opts, TimeSpan.FromMilliseconds(50))) {
						return new FolderRuleMatchRank(
							Tier: FolderRuleMatchTier.Regex,
							AnchoredLiteralPrefixLength: 0,
							TotalLiteralLength: regexBody.Length,
							IsConcreteAncestorRule: false
						);
					}
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
			return default;
		}

		// 2. 分号分隔的多路径或通配符子句，取命中精确度最高的子句
		StringComparison strCmp = rule.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
		string[] clauses = rawPattern.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		FolderRuleMatchRank bestClauseRank = default;

		for (int c = 0; c < clauses.Length; c++) {
			string clause = clauses[c].Trim().Trim('"').Trim();
			if (clause.Length == 0) {
				continue;
			}

			string expanded = Environment.ExpandEnvironmentVariables(clause);
			bool hasWildcard = expanded.IndexOfAny(['*', '?']) >= 0;

			if (hasWildcard) {
				string normGlob = NormalizeSlashes(expanded);
				FolderRuleMatchRank globRank = TryMatchGlobClause(normGlob, candidateTargets, rule.MatchCase);
				if (globRank.IsMatch && globRank.CompareTo(bestClauseRank) > 0) {
					bestClauseRank = globRank;
				}
			} else {
				string canonicalRulePath = CanonicalizePathForComparison(expanded);
				FolderRuleMatchScope scope = rule.MatchScope;
				for (int t = 0; t < candidateTargets.Count; t++) {
					string canonicalTarget = CanonicalizePathForComparison(candidateTargets[t]);
					if (scope != FolderRuleMatchScope.SubfoldersOnly
						&& string.Equals(canonicalTarget, canonicalRulePath, strCmp)) {
						FolderRuleMatchRank exactRank = new(
							Tier: FolderRuleMatchTier.ExactPath,
							AnchoredLiteralPrefixLength: canonicalRulePath.Length,
							TotalLiteralLength: canonicalRulePath.Length,
							IsConcreteAncestorRule: true
						);
						if (exactRank.CompareTo(bestClauseRank) > 0) {
							bestClauseRank = exactRank;
						}
					} else if (scope is FolderRuleMatchScope.ThisFolderAndSubfolders or FolderRuleMatchScope.SubfoldersOnly
						&& IsStrictDescendantPath(canonicalTarget, canonicalRulePath, strCmp)) {
						FolderRuleMatchRank subRank = new(
							Tier: FolderRuleMatchTier.PathOrWildcard,
							AnchoredLiteralPrefixLength: canonicalRulePath.Length,
							TotalLiteralLength: canonicalRulePath.Length,
							IsConcreteAncestorRule: true
						);
						if (subRank.CompareTo(bestClauseRank) > 0) {
							bestClauseRank = subRank;
						}
					}
				}
			}
		}

		return bestClauseRank;
	}

	public void SaveAsGlobalDefault(
		bool isThisPc,
		in CurrentFolderViewSnapshot snapshot,
		AppSettingsModel? settingsOverride = null
	) {
		AppSettingsModel settings = settingsOverride ?? AppSettingsService.Instance.Model;
		DefaultFolderViewModel target = isThisPc ? settings.DefaultThisPcView : settings.DefaultDirectoryView;

		target.ViewMode = snapshot.ViewMode;
		target.ListFontSize = snapshot.ListFontSize;
		target.ThumbnailCardSize = snapshot.ThumbnailCardSize;
		target.ThumbnailCardHeight = ThumbnailSizePresetModel.ResolveHeight(snapshot.ThumbnailCardSize, snapshot.ThumbnailCardHeight);
		target.WaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(snapshot.WaterfallBaseSize);
		target.WaterfallOrientation = Enum.IsDefined(snapshot.WaterfallOrientation) ? snapshot.WaterfallOrientation : WaterfallOrientation.Horizontal;
		target.WaterfallLabelMode = Enum.IsDefined(snapshot.WaterfallLabelMode) ? snapshot.WaterfallLabelMode : WaterfallLabelMode.HoverOverlay;
		target.ThumbnailStretchMode = Enum.IsDefined(snapshot.ThumbnailStretchMode) ? snapshot.ThumbnailStretchMode : ThumbnailStretchMode.UniformToFill;
		target.SortColumn = snapshot.SortOptions.Column;
		target.SortAscending = snapshot.SortOptions.Ascending;
		target.GroupBy = snapshot.GroupOptions.GroupBy;
		target.GroupAscending = snapshot.GroupOptions.Ascending;
		if (snapshot.Columns is { Count: > 0 }) {
			target.Columns = CloneColumnSnapshots(snapshot.Columns);
		}
		target.NormalizeInPlace(isThisPc);

		if (!isThisPc) {
			settings.ListFontSize = target.ListFontSize;
			settings.ThumbnailCardSize = target.ThumbnailCardSize;
			settings.ThumbnailCardHeight = target.ThumbnailCardHeight;
			settings.WaterfallBaseSize = target.WaterfallBaseSize;
			settings.WaterfallOrientation = target.WaterfallOrientation;
			settings.WaterfallLabelMode = target.WaterfallLabelMode;
			settings.ThumbnailStretchMode = target.ThumbnailStretchMode;
		}

		if (settingsOverride is null) {
			AppSettingsService.Instance.SaveAndNotify();
		}
	}

	public FolderViewRuleModel SaveOrUpdateRuleForLocation(
		ExplorerLocation location,
		in CurrentFolderViewSnapshot snapshot,
		bool includeSubfolders = false,
		bool autoSaveChanges = true,
		AppSettingsModel? settingsOverride = null
	) {
		AppSettingsModel settings = settingsOverride ?? AppSettingsService.Instance.Model;
		settings.EnableFolderViewRules = true;
		string canonicalPattern = GetCanonicalPatternForLocation(location);

		FolderViewRuleModel? existingExact = null;
		for (int i = 0; i < settings.FolderViewRules.Count; i++) {
			FolderViewRuleModel r = settings.FolderViewRules[i];
			if (r is not null
				&& r.MatchScope != FolderRuleMatchScope.SubfoldersOnly
				&& string.Equals(
					CanonicalizePathForComparison(Environment.ExpandEnvironmentVariables(r.Pattern)),
					CanonicalizePathForComparison(canonicalPattern),
					StringComparison.OrdinalIgnoreCase)) {
				existingExact = r;
				break;
			}
		}

		bool isDetailsMode = snapshot.ViewMode == ExplorerViewMode.Details;
		if (existingExact is null) {
			existingExact = new FolderViewRuleModel {
				Id = Guid.NewGuid().ToString("N"),
				IsEnabled = true,
				Name = location.DisplayName,
				Pattern = canonicalPattern,
				IncludeSubfolders = includeSubfolders,
				AutoSaveChanges = autoSaveChanges,
				ApplyViewModeAndSize = true,
				ApplySortAndGroup = true,
				// 缩略图/宽条规则默认不锁死表格列宽，使其切回表格时动态继承全局默认列宽
				ApplyColumnLayout = isDetailsMode,
				ApplyVisualFilter = !string.IsNullOrWhiteSpace(snapshot.VisualFilter),
				ApplyBranchView = snapshot.IsBranchViewActive,
			};
			settings.FolderViewRules.Insert(0, existingExact);
		}

		existingExact.IsEnabled = true;
		existingExact.ApplyViewModeAndSize = true;
		existingExact.ViewMode = snapshot.ViewMode;
		existingExact.ListFontSize = snapshot.ListFontSize;
		existingExact.ThumbnailCardSize = snapshot.ThumbnailCardSize;
		existingExact.ThumbnailCardHeight = ThumbnailSizePresetModel.ResolveHeight(snapshot.ThumbnailCardSize, snapshot.ThumbnailCardHeight);
		existingExact.WaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(snapshot.WaterfallBaseSize);
		existingExact.WaterfallOrientation = Enum.IsDefined(snapshot.WaterfallOrientation) ? snapshot.WaterfallOrientation : WaterfallOrientation.Horizontal;
		existingExact.WaterfallLabelMode = Enum.IsDefined(snapshot.WaterfallLabelMode) ? snapshot.WaterfallLabelMode : WaterfallLabelMode.HoverOverlay;
		existingExact.ThumbnailStretchMode = Enum.IsDefined(snapshot.ThumbnailStretchMode) ? snapshot.ThumbnailStretchMode : ThumbnailStretchMode.UniformToFill;
		existingExact.ApplySortAndGroup = true;
		existingExact.SortColumn = snapshot.SortOptions.Column;
		existingExact.SortAscending = snapshot.SortOptions.Ascending;
		existingExact.GroupBy = snapshot.GroupOptions.GroupBy;
		existingExact.GroupAscending = snapshot.GroupOptions.Ascending;

		if (snapshot.IsBranchViewActive) {
			existingExact.ApplyBranchView = true;
			existingExact.EnableBranchView = true;
			existingExact.BranchIncludeFolders = snapshot.BranchIncludeFolders;
			existingExact.BranchMaxDepth = Math.Max(0, snapshot.BranchMaxDepth);
			existingExact.BranchIncludeArchives = snapshot.BranchIncludeArchives;
			if (isDetailsMode || existingExact.ApplyColumnLayout) {
				existingExact.ApplyColumnLayout = true;
				if (snapshot.BranchColumns is { Count: > 0 }) {
					existingExact.BranchColumns = CloneColumnSnapshots(snapshot.BranchColumns);
				}
			}
		} else {
			if (existingExact.EnableBranchView) {
				existingExact.EnableBranchView = false;
				if (existingExact.SortColumn == FileSortColumn.ParentPath) {
					existingExact.SortColumn = FileSortColumn.Name;
				}
				if (existingExact.GroupBy == FileGroupBy.ParentDirectory) {
					existingExact.GroupBy = FileGroupBy.None;
				}
			}
			if (isDetailsMode || existingExact.ApplyColumnLayout) {
				existingExact.ApplyColumnLayout = true;
				existingExact.Columns = CloneColumnSnapshots(snapshot.Columns);
			}
		}

		if (!string.IsNullOrWhiteSpace(snapshot.VisualFilter)) {
			existingExact.ApplyVisualFilter = true;
			existingExact.VisualFilter = snapshot.VisualFilter.Trim();
		} else {
			existingExact.ApplyVisualFilter = false;
			existingExact.VisualFilter = string.Empty;
		}
		existingExact.NormalizeInPlace();

		if (settingsOverride is null) {
			AppSettingsService.Instance.SaveAndNotify();
		}
		return existingExact;
	}

	public bool TryAutoSaveMatchedRule(
		string? matchedRuleId,
		in CurrentFolderViewSnapshot snapshot,
		AppSettingsModel? settingsOverride = null
	) {
		if (string.IsNullOrWhiteSpace(matchedRuleId)) {
			return false;
		}

		AppSettingsModel settings = settingsOverride ?? AppSettingsService.Instance.Model;
		if (!settings.EnableFolderViewRules) {
			return false;
		}

		FolderViewRuleModel? target = null;
		for (int i = 0; i < settings.FolderViewRules.Count; i++) {
			FolderViewRuleModel r = settings.FolderViewRules[i];
			if (r is not null && r.IsEnabled && string.Equals(r.Id, matchedRuleId, StringComparison.Ordinal)) {
				target = r;
				break;
			}
		}

		if (target is null || !target.AutoSaveChanges) {
			return false;
		}

		if (target.ApplyViewModeAndSize) {
			target.ViewMode = snapshot.ViewMode;
			target.ListFontSize = snapshot.ListFontSize;
			target.ThumbnailCardSize = snapshot.ThumbnailCardSize;
			target.ThumbnailCardHeight = ThumbnailSizePresetModel.ResolveHeight(snapshot.ThumbnailCardSize, snapshot.ThumbnailCardHeight);
			target.WaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(snapshot.WaterfallBaseSize);
			target.WaterfallOrientation = Enum.IsDefined(snapshot.WaterfallOrientation) ? snapshot.WaterfallOrientation : WaterfallOrientation.Horizontal;
			target.WaterfallLabelMode = Enum.IsDefined(snapshot.WaterfallLabelMode) ? snapshot.WaterfallLabelMode : WaterfallLabelMode.HoverOverlay;
			target.ThumbnailStretchMode = Enum.IsDefined(snapshot.ThumbnailStretchMode) ? snapshot.ThumbnailStretchMode : ThumbnailStretchMode.UniformToFill;
		}
		if (target.ApplySortAndGroup) {
			target.SortColumn = snapshot.SortOptions.Column;
			target.SortAscending = snapshot.SortOptions.Ascending;
			target.GroupBy = snapshot.GroupOptions.GroupBy;
			target.GroupAscending = snapshot.GroupOptions.Ascending;
		}
		if (target.ApplyBranchView || snapshot.IsBranchViewActive) {
			target.ApplyBranchView = true;
			target.EnableBranchView = snapshot.IsBranchViewActive;
			if (snapshot.IsBranchViewActive) {
				target.BranchIncludeFolders = snapshot.BranchIncludeFolders;
				target.BranchMaxDepth = Math.Max(0, snapshot.BranchMaxDepth);
				target.BranchIncludeArchives = snapshot.BranchIncludeArchives;
			} else {
				if (target.SortColumn == FileSortColumn.ParentPath) {
					target.SortColumn = FileSortColumn.Name;
				}
				if (target.GroupBy == FileGroupBy.ParentDirectory) {
					target.GroupBy = FileGroupBy.None;
				}
			}
		}
		if (target.ApplyColumnLayout && snapshot.ViewMode == ExplorerViewMode.Details) {
			if (snapshot.IsBranchViewActive && snapshot.BranchColumns is { Count: > 0 }) {
				target.BranchColumns = CloneColumnSnapshots(snapshot.BranchColumns);
			} else if (!snapshot.IsBranchViewActive && snapshot.Columns.Count > 0) {
				target.Columns = CloneColumnSnapshots(snapshot.Columns);
			}
		}
		if (string.IsNullOrWhiteSpace(snapshot.VisualFilter)) {
			if (target.ApplyVisualFilter) {
				target.ApplyVisualFilter = false;
				target.VisualFilter = string.Empty;
			}
		} else if (target.ApplyVisualFilter) {
			target.VisualFilter = snapshot.VisualFilter.Trim();
		}
		target.NormalizeInPlace();

		if (settingsOverride is null) {
			AppSettingsService.Instance.SaveSettings();
		}
		return true;
	}

	public bool RemoveRuleById(string ruleId, AppSettingsModel? settingsOverride = null) => TryRemoveRuleById(ruleId, out _, out _, settingsOverride);

	public bool TryRemoveRuleById(
		string ruleId,
		out FolderViewRuleModel? removedRule,
		out int removedIndex,
		AppSettingsModel? settingsOverride = null
	) {
		removedRule = null;
		removedIndex = -1;
		if (string.IsNullOrWhiteSpace(ruleId)) {
			return false;
		}

		AppSettingsModel settings = settingsOverride ?? AppSettingsService.Instance.Model;
		for (int i = settings.FolderViewRules.Count - 1; i >= 0; i--) {
			if (string.Equals(settings.FolderViewRules[i]?.Id, ruleId, StringComparison.Ordinal)) {
				removedRule = settings.FolderViewRules[i];
				removedIndex = i;
				settings.FolderViewRules.RemoveAt(i);
				if (settingsOverride is null) {
					AppSettingsService.Instance.SaveAndNotify();
				}
				return true;
			}
		}
		return false;
	}

	public void InsertRuleAt(FolderViewRuleModel rule, int index, AppSettingsModel? settingsOverride = null) {
		if (rule is null) {
			return;
		}

		AppSettingsModel settings = settingsOverride ?? AppSettingsService.Instance.Model;
		for (int i = 0; i < settings.FolderViewRules.Count; i++) {
			if (string.Equals(settings.FolderViewRules[i]?.Id, rule.Id, StringComparison.Ordinal)) {
				return;
			}
		}

		rule.NormalizeInPlace();
		int clamped = Math.Clamp(index, 0, settings.FolderViewRules.Count);
		settings.FolderViewRules.Insert(clamped, rule);
		if (settingsOverride is null) {
			AppSettingsService.Instance.SaveAndNotify();
		}
	}

	public static bool IsWildcardOrRegexPattern(string? pattern) {
		if (string.IsNullOrWhiteSpace(pattern)) {
			return false;
		}
		string trimmed = pattern.Trim();
		if (trimmed.StartsWith("regex:", StringComparison.OrdinalIgnoreCase)) {
			return true;
		}
		return trimmed.IndexOfAny(['*', '?']) >= 0;
	}

	public static string GetMatchScopeDisplayLabel(FolderRuleMatchScope scope) => scope switch {
		FolderRuleMatchScope.ThisFolderAndSubfolders => "当前及子文件夹",
		FolderRuleMatchScope.SubfoldersOnly => "仅子文件夹（不含本目录）",
		_ => "仅当前目录",
	};

	public static string GetCanonicalPatternForLocation(ExplorerLocation location) {
		if (location.IsArchiveLocation) {
			return location.AddressText;
		}
		return location.Kind switch {
			LocationKind.ThisPc => "此电脑",
			LocationKind.QuickAccess => "快速访问",
			LocationKind.RecycleBin => "回收站",
			_ => CanonicalizePathForComparison(location.Path),
		};
	}

	public static List<ColumnStateSnapshot> CloneColumnSnapshots(IReadOnlyList<ColumnStateSnapshot>? source) {
		if (source is null || source.Count == 0) {
			return [];
		}
		List<ColumnStateSnapshot> copy = new(source.Count);
		for (int i = 0; i < source.Count; i++) {
			ColumnStateSnapshot item = source[i];
			copy.Add(new ColumnStateSnapshot(item.Kind, item.Width, item.IsVisible));
		}
		return copy;
	}

	private static List<string> BuildCandidateTargetStrings(ExplorerLocation location) {
		List<string> list = new(3);
		if (location.IsArchiveLocation) {
			if (!string.IsNullOrWhiteSpace(location.AddressText)) {
				list.Add(location.AddressText);
				list.Add(NormalizeSlashes(location.AddressText));
			}
			if (!string.IsNullOrWhiteSpace(location.Path)) {
				string combined = string.IsNullOrEmpty(location.Query)
					? location.Path
					: location.Path + "\\" + NormalizeSlashes(location.Query);
				list.Add(combined);
			}
			return list;
		}

		switch (location.Kind) {
			case LocationKind.ThisPc:
				list.Add("此电脑");
				list.Add("ThisPC");
				break;

			case LocationKind.QuickAccess:
				list.Add("快速访问");
				list.Add("QuickAccess");
				break;

			case LocationKind.RecycleBin:
				list.Add("回收站");
				list.Add("RecycleBin");
				list.Add("Recycle Bin");
				break;

			default:
				if (!string.IsNullOrWhiteSpace(location.Path)) {
					list.Add(CanonicalizePathForComparison(location.Path));
				}
				break;
		}
		return list;
	}

	private static string NormalizeSlashes(string text) => text.Replace('/', '\\');

	private static string CanonicalizePathForComparison(string raw) {
		if (string.IsNullOrWhiteSpace(raw)) {
			return string.Empty;
		}

		string norm = NormalizeSlashes(raw.Trim());
		if (norm.Length == 3 && char.IsLetter(norm[0]) && norm[1] == ':' && norm[2] == '\\') {
			return norm;
		}
		return norm.TrimEnd('\\');
	}

	private static bool IsStrictDescendantPath(string targetCanonical, string ancestorCanonical, StringComparison cmp) {
		if (string.IsNullOrEmpty(targetCanonical) || string.IsNullOrEmpty(ancestorCanonical)) {
			return false;
		}

		if (ancestorCanonical.EndsWith('\\')) {
			return targetCanonical.Length > ancestorCanonical.Length
				&& targetCanonical.StartsWith(ancestorCanonical, cmp);
		}

		return targetCanonical.Length > ancestorCanonical.Length + 1
			&& targetCanonical[ancestorCanonical.Length] == '\\'
			&& targetCanonical.StartsWith(ancestorCanonical, cmp);
	}

	private static FolderRuleMatchRank TryMatchGlobClause(
		string normalizedGlob,
		List<string> candidateTargets,
		bool matchCase
	) {
		if (string.IsNullOrEmpty(normalizedGlob)) {
			return default;
		}

		// 计算固定锚定前缀长度与非通配字面量总长度（用于如 Patreon\Odd Eyres\* 优先于 Patreon\* 及 *\Screenshots*）
		int firstWildcard = normalizedGlob.IndexOfAny(['*', '?']);
		int anchoredPrefixLen = firstWildcard < 0 ? normalizedGlob.Length : firstWildcard;
		int totalLiterals = 0;
		for (int i = 0; i < normalizedGlob.Length; i++) {
			char ch = normalizedGlob[i];
			if (ch is not '*' and not '?') {
				totalLiterals++;
			}
		}

		bool strictTrailingSubfolderWildcard = normalizedGlob.EndsWith(@"\*", StringComparison.Ordinal);
		StringBuilder rx = new((normalizedGlob.Length * 2) + 4);
		_ = rx.Append('^');
		for (int i = 0; i < normalizedGlob.Length; i++) {
			char ch = normalizedGlob[i];
			if (ch == '*') {
				if (strictTrailingSubfolderWildcard && i == normalizedGlob.Length - 1) {
					// 尾部的 \* 要求至少存在一层子路径字符，确保 F:\Collection\* 与 F:\* 不误匹配父目录/盘符本身
					_ = rx.Append(".+");
				} else {
					_ = rx.Append(".*");
				}
			} else if (ch == '?') {
				_ = rx.Append(@"[^\\]");
			} else {
				_ = rx.Append(Regex.Escape(ch.ToString()));
			}
		}
		_ = rx.Append('$');

		RegexOptions opts = RegexOptions.CultureInvariant;
		if (!matchCase) {
			opts |= RegexOptions.IgnoreCase;
		}

		string patternText = rx.ToString();
		for (int t = 0; t < candidateTargets.Count; t++) {
			string target = candidateTargets[t];
			if (Regex.IsMatch(target, patternText, opts)) {
				return new FolderRuleMatchRank(
					Tier: FolderRuleMatchTier.PathOrWildcard,
					AnchoredLiteralPrefixLength: anchoredPrefixLen,
					TotalLiteralLength: totalLiterals,
					IsConcreteAncestorRule: false
				);
			}
		}

		return default;
	}
}
