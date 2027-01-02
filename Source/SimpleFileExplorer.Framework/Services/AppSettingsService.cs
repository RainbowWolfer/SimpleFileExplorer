using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Interfaces;
using SimpleFileExplorer.Framework.Logging;
using System;
using System.Collections.Generic;

namespace SimpleFileExplorer.Framework.Services;

/// <summary>软件设置服务，读写路径为 LocalAppData 下的 AppSettings.json（仅静态 Instance）。</summary>
public interface IAppSettingsService : ISettingsServiceBase<AppSettingsModel> {
	event Action? SettingsChanged;

	void SaveAndNotify();
}

public class AppSettingsService : JsonSettingsServiceBase<AppSettingsModel>, IAppSettingsService {
	public static AppSettingsService Instance { get; }

	public event Action? SettingsChanged;

	static AppSettingsService() {
		Instance = new AppSettingsService();
		Instance.LoadSettings();
		Instance.EnsureInitializedDefaults();
	}

	private AppSettingsService() {
	}

	public override string FilePath => FolderConfig.AppSettingsFilePath;

	public override AppSettingsModel GetDefaultModel() => AppSettingsModel.CreateWithDefaults();

	public override void LoadSettings() {
		base.LoadSettings();
		EnsureInitializedDefaults();
	}

	public void ReplaceModelAndSave(AppSettingsModel replacement) {
		Model = replacement ?? GetDefaultModel();
		EnsureInitializedDefaults();
		SaveSettings();
		SettingsChanged?.Invoke();
	}

	private void EnsureInitializedDefaults() {
		AppSettingsModel m = Model;
		if (!m.ColorFilterRulesInitialized && m.ColorFilterRules.Count == 0) {
			m.ColorFilterRules = ColorFilterRuleModel.CreateDefaultRules();
			m.ColorFilterRulesInitialized = true;
		} else if (m.ColorFilterRules.Count > 0) {
			m.ColorFilterRulesInitialized = true;
			foreach (ColorFilterRuleModel rule in m.ColorFilterRules) {
				rule?.NormalizeInPlace();
			}
		}

		m.CustomHideRules ??= [];
		if (!m.CustomHideRulesInitialized && m.CustomHideRules.Count == 0) {
			m.CustomHideRules = CustomHideRuleModel.CreateDefaultRules();
			m.CustomHideRulesInitialized = true;
		} else if (m.CustomHideRules.Count > 0) {
			m.CustomHideRulesInitialized = true;
			foreach (CustomHideRuleModel hideRule in m.CustomHideRules) {
				hideRule?.NormalizeInPlace();
			}
		}

		if (!Enum.IsDefined(m.IconStyleMode)) {
			m.IconStyleMode = FileIconStyleMode.SystemNative;
		}
		m.CustomIconRules ??= [];
		if (!m.CustomIconRulesInitialized && m.CustomIconRules.Count == 0) {
			m.CustomIconRules = CustomIconRuleModel.CreateDefaultRules();
			m.CustomIconRulesInitialized = true;
		} else if (m.CustomIconRules.Count > 0) {
			m.CustomIconRulesInitialized = true;
			foreach (CustomIconRuleModel iconRule in m.CustomIconRules) {
				iconRule?.NormalizeInPlace();
			}
		}

		if (!m.TreeActivePathLineThemeMigrated) {
			if (string.Equals(m.TreeActivePathLineColorHex, "#D946EF", StringComparison.OrdinalIgnoreCase)) {
				m.TreeActivePathLineColorHex = string.Empty;
			}
			m.TreeActivePathLineThemeMigrated = true;
		}
		m.TreeActivePathLineColorHex ??= string.Empty;

		if (!Enum.IsDefined(m.TreeRecentIndicatorStyle)) {
			m.TreeRecentIndicatorStyle = TreeRecentIndicatorStyle.EdgeDots;
		}
		if (string.IsNullOrWhiteSpace(m.TreeRecentIndicatorColorHex)) {
			m.TreeRecentIndicatorColorHex = "#C084FC";
		}
		m.RecentVisitedLocationsMaxCount = Math.Clamp(
			m.RecentVisitedLocationsMaxCount <= 0 ? RecentVisitedLocationsService.DefaultMaxCount : m.RecentVisitedLocationsMaxCount,
			RecentVisitedLocationsService.MinMaxCount,
			RecentVisitedLocationsService.MaxAllowedCount
		);
		RecentVisitedLocationsService.Instance.ApplyMaxCount(m.RecentVisitedLocationsMaxCount);
		m.RecentOpenedFilesMaxCount = Math.Clamp(
			m.RecentOpenedFilesMaxCount <= 0 ? RecentOpenedFilesService.DefaultMaxCount : m.RecentOpenedFilesMaxCount,
			RecentOpenedFilesService.MinMaxCount,
			RecentOpenedFilesService.MaxAllowedCount
		);
		RecentOpenedFilesService.Instance.ApplyMaxCount(m.RecentOpenedFilesMaxCount);

		m.PathAliases ??= [];
		foreach (PathAliasModel alias in m.PathAliases) {
			alias?.NormalizeInPlace();
		}
		m.RecentTransferTargets ??= [];
		m.RecentSelectionPatterns ??= [];

		if (m.ThumbnailCardSize is < ThumbnailSizePresetModel.MinDimension or > ThumbnailSizePresetModel.MaxDimension) {
			m.ThumbnailCardSize = ThumbnailSizePresetModel.DefaultWidth;
		}
		m.ThumbnailCardHeight = ThumbnailSizePresetModel.ResolveHeight(m.ThumbnailCardSize, m.ThumbnailCardHeight);
		m.ThumbnailSizePresets = ThumbnailSizePresetModel.NormalizePresets(m.ThumbnailSizePresets);
		m.WaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(m.WaterfallBaseSize);
		if (!Enum.IsDefined(m.WaterfallOrientation)) {
			m.WaterfallOrientation = WaterfallOrientation.Horizontal;
		}
		if (!Enum.IsDefined(m.WaterfallLabelMode)) {
			m.WaterfallLabelMode = WaterfallLabelMode.HoverOverlay;
		}
		if (!Enum.IsDefined(m.WaterfallGifPlaybackMode)) {
			m.WaterfallGifPlaybackMode = WaterfallMediaPlaybackMode.AutoPlayVisible;
		}
		if (!Enum.IsDefined(m.WaterfallVideoPlaybackMode)) {
			m.WaterfallVideoPlaybackMode = WaterfallMediaPlaybackMode.Hover;
		}

		m.DefaultDirectoryView ??= DefaultFolderViewModel.CreateDirectoryDefault();
		m.DefaultThisPcView ??= DefaultFolderViewModel.CreateThisPcDefault();
		if (!m.FolderViewDefaultsInitialized) {
			m.DefaultDirectoryView.ListFontSize = m.ListFontSize;
			m.DefaultDirectoryView.ThumbnailCardSize = m.ThumbnailCardSize;
			m.DefaultDirectoryView.ThumbnailCardHeight = m.ThumbnailCardHeight;
			m.DefaultDirectoryView.WaterfallBaseSize = m.WaterfallBaseSize;
			m.DefaultDirectoryView.WaterfallOrientation = m.WaterfallOrientation;
			m.DefaultDirectoryView.WaterfallLabelMode = m.WaterfallLabelMode;
			m.DefaultDirectoryView.ThumbnailStretchMode = m.ThumbnailStretchMode;
			m.FolderViewDefaultsInitialized = true;
		}
		if (!Enum.IsDefined(m.ThumbnailStretchMode)) {
			m.ThumbnailStretchMode = ThumbnailStretchMode.UniformToFill;
		}
		m.DefaultDirectoryView.NormalizeInPlace(isThisPc: false);
		m.DefaultThisPcView.NormalizeInPlace(isThisPc: true);
		m.FolderViewRules ??= [];
		foreach (FolderViewRuleModel rule in m.FolderViewRules) {
			rule?.NormalizeInPlace();
		}

		m.UiSpacing ??= UiSpacingSettingsModel.CreateForPreset(UiDensityPreset.Compact);
		m.UiSpacing.NormalizeInPlace();
		if (!Enum.IsDefined(m.TabStripButtonsPosition)) {
			m.TabStripButtonsPosition = TabStripButtonsPosition.FixedRight;
		}
		if (!Enum.IsDefined(m.TabAnimationStyle)) {
			m.TabAnimationStyle = TabAnimationStyle.SmoothSlide;
		}
		if (!Enum.IsDefined(m.LastTabCloseBehavior)) {
			m.LastTabCloseBehavior = LastTabCloseBehavior.ResetToThisPc;
		}
		if (!Enum.IsDefined(m.CommandBarPlacement)) {
			m.CommandBarPlacement = CommandBarPlacement.FullWidth;
		}
		if (!Enum.IsDefined(m.StatusBarSpanMode)) {
			m.StatusBarSpanMode = StatusBarSpanMode.FullWidth;
		}
		if (!Enum.IsDefined(m.NonGitDockBehavior)) {
			m.NonGitDockBehavior = NonGitDockBehavior.AutoHideAndRestore;
		}
		m.DisabledPluginIds ??= [];
		m.ActivePluginThemeId ??= string.Empty;

		m.ThisPcSystemFolders = SystemTreeEntryConfigModel.NormalizeEntries(m.ThisPcSystemFolders);
		m.CustomThumbnailCacheDirectory ??= string.Empty;
		m.CustomShortcuts ??= [];
		m.CustomExternalCompareToolPath ??= string.Empty;
		if (string.IsNullOrWhiteSpace(m.CustomExternalCompareToolArgs)) {
			m.CustomExternalCompareToolArgs = "\"{left}\" \"{right}\"";
		}

		if (m.BinaryHexPreviewBytes <= 0) {
			m.BinaryHexPreviewBytes = FilePreviewService.DefaultBinaryHexPreviewBytes;
		}
		m.BinaryHexPreviewBytes = Math.Clamp(
			m.BinaryHexPreviewBytes,
			FilePreviewService.MinBinaryHexPreviewBytes,
			FilePreviewService.MaxBinaryHexPreviewStepBytes
		);

		if (!m.LogSettingsInitialized) {
			m.LogVerbosity = AppLogVerbosity.Debug;
			m.EnabledLogCategories = AppLogCategory.All;
			if (m.LogRetentionDays <= 0) {
				m.LogRetentionDays = 30;
			}
			m.LogSettingsInitialized = true;
		}
		m.LogRetentionDays = Math.Clamp(m.LogRetentionDays <= 0 ? 30 : m.LogRetentionDays, 1, 365);
		AppLogService.Instance.ApplyConfiguration(m.LogVerbosity, m.EnabledLogCategories, m.LogRetentionDays);
	}

	public void NormalizeInPlace() => EnsureInitializedDefaults();

	public void SaveAndNotify() {
		AppSettingsModel m = Model;
		AppLogService.Instance.ApplyConfiguration(m.LogVerbosity, m.EnabledLogCategories, m.LogRetentionDays);
		FileIconService.Instance.ReloadFromSettings();
		RecentVisitedLocationsService.Instance.ApplyMaxCount(m.RecentVisitedLocationsMaxCount);
		RecentOpenedFilesService.Instance.ApplyMaxCount(m.RecentOpenedFilesMaxCount);
		SaveSettings();
		SettingsChanged?.Invoke();
	}
}

public class AppSettingsModel {
	public AppTheme Theme { get; set; } = AppTheme.Dark;

	public int ListFontSize { get; set; } = 14;

	public bool ShowHiddenItems { get; set; } = false;

	public bool ShowProtectedSystemFiles { get; set; } = false;

	public bool RememberFolderSelection { get; set; } = true;

	public bool OpenFoldersInNewTabFromSearchTab { get; set; } = true;

	public bool RenameTabCyclesAdjacentItem { get; set; } = true;

	public bool EnableStatusBarQuickActions { get; set; } = true;

	public bool ShowTopmostButtonInTitleBar { get; set; } = true;

	public bool ShowSidebarTree { get; set; } = true;

	public TabStripButtonsPosition TabStripButtonsPosition { get; set; } = TabStripButtonsPosition.FixedRight;

	public TabAnimationStyle TabAnimationStyle { get; set; } = TabAnimationStyle.SmoothSlide;

	public LastTabCloseBehavior LastTabCloseBehavior { get; set; } = LastTabCloseBehavior.ResetToThisPc;

	public CommandBarPlacement CommandBarPlacement { get; set; } = CommandBarPlacement.FullWidth;

	public StatusBarSpanMode StatusBarSpanMode { get; set; } = StatusBarSpanMode.FullWidth;

	public DetailsGridLinesMode DetailsGridLines { get; set; } = DetailsGridLinesMode.Vertical;

	public bool ShowAlternatingRowColors { get; set; } = true;

	public PreviewPaneDockPosition PreviewPaneDockPosition { get; set; } = PreviewPaneDockPosition.Right;

	public NonGitDockBehavior NonGitDockBehavior { get; set; } = NonGitDockBehavior.AutoHideAndRestore;

	public bool EnablePluginSystem { get; set; } = true;

	public List<string> DisabledPluginIds { get; set; } = [];

	public string ActivePluginThemeId { get; set; } = string.Empty;

	public bool PreviewTextWordWrap { get; set; } = false;

	public int BinaryHexPreviewBytes { get; set; } = FilePreviewService.DefaultBinaryHexPreviewBytes;

	public bool ConfirmDragDrop { get; set; } = true;

	public bool IncludeSystemShellNewItems { get; set; } = true;

	public bool TemplatesDirectorySeeded { get; set; } = false;

	public FileCompareMode CompareMode { get; set; } = FileCompareMode.BuiltIn;

	public ExternalCompareToolPreset ExternalCompareToolPreset { get; set; } = ExternalCompareToolPreset.AutoDetect;

	public string CustomExternalCompareToolPath { get; set; } = string.Empty;

	public string CustomExternalCompareToolArgs { get; set; } = "\"{left}\" \"{right}\"";

	public TerminalKind DefaultTerminal { get; set; } = TerminalKind.WindowsTerminal;

	public FileSizeUnitMode SizeUnitMode { get; set; } = FileSizeUnitMode.KbCeiling;

	public FileSizeUnitMode StatusBarSizeUnitMode { get; set; } = FileSizeUnitMode.Dynamic;

	public SizeGraphicStyle SizeGraphicStyle { get; set; } = SizeGraphicStyle.MagnitudeBlocks;

	public ColumnClickSortOrderMode ColumnClickSortOrder { get; set; } = ColumnClickSortOrderMode.SmartByColumn;

	public bool AutoCalculateFolderSizes { get; set; } = false;

	public bool CacheFolderSizes { get; set; } = true;

	public bool ShowFolderFileCount { get; set; } = true;

	// ==================== 系统图标策略与自定义图标规则 ====================

	public FileIconStyleMode IconStyleMode { get; set; } = FileIconStyleMode.SystemNative;

	public bool EnableCustomIconRules { get; set; } = false;

	public bool CustomIconRulesInitialized { get; set; } = false;

	/// <summary>注意保持空集合属性初始化器，防止 System.Text.Json 反序列化向非空默认列表重复追加元素。</summary>
	public List<CustomIconRuleModel> CustomIconRules { get; set; } = [];

	// ==================== 颜色过滤器与目录树路径追踪线配置 ====================

	public bool EnableColorFilters { get; set; } = true;

	public bool ApplyColorFilterToFileList { get; set; } = true;

	public bool ApplyColorFilterToFolderTree { get; set; } = true;

	public bool ColorFilterRulesInitialized { get; set; } = false;

	/// <summary>注意保持空集合属性初始化器，防止 System.Text.Json 反序列化向非空默认列表重复追加元素。</summary>
	public List<ColorFilterRuleModel> ColorFilterRules { get; set; } = [];

	public bool ShowTreeActivePathLine { get; set; } = true;

	public string TreeActivePathLineColorHex { get; set; } = string.Empty;

	public bool TreeActivePathLineThemeMigrated { get; set; } = false;

	public bool ShowTreeRecentLocations { get; set; } = true;

	public TreeRecentIndicatorStyle TreeRecentIndicatorStyle { get; set; } = TreeRecentIndicatorStyle.EdgeDots;

	public string TreeRecentIndicatorColorHex { get; set; } = "#C084FC";

	public int RecentVisitedLocationsMaxCount { get; set; } = RecentVisitedLocationsService.DefaultMaxCount;

	public int RecentOpenedFilesMaxCount { get; set; } = RecentOpenedFilesService.DefaultMaxCount;

	public List<PathAliasModel> PathAliases { get; set; } = [];

	public List<string> RecentTransferTargets { get; set; } = [];

	public List<string> RecentSelectionPatterns { get; set; } = [];

	public bool IndependentTreePerTab { get; set; } = true;

	public bool AutoSyncTreeOnNavigation { get; set; } = true;

	public bool AutoCollapseUnrelatedTreeNodes { get; set; } = false;

	public bool AutoCollapseCurrentTreeNodeChildren { get; set; } = false;

	// ==================== M10 / M22 缩略图卡片尺寸、缩放裁剪模式、集中式磁盘缓存与预生成 ====================

	public int ThumbnailCardSize { get; set; } = ThumbnailSizePresetModel.DefaultWidth;

	public int ThumbnailCardHeight { get; set; } = ThumbnailSizePresetModel.DefaultHeight;

	/// <summary>注意保持空集合属性初始化器，由 EnsureInitializedDefaults 规范化填充内置预设列表。</summary>
	public List<ThumbnailSizePresetModel> ThumbnailSizePresets { get; set; } = [];

	public ThumbnailStretchMode ThumbnailStretchMode { get; set; } = ThumbnailStretchMode.UniformToFill;

	public bool EnableThumbnailDiskCache { get; set; } = true;

	public bool CacheThumbnailsLocalDisk { get; set; } = true;

	public bool CacheThumbnailsRemovableAndNetwork { get; set; } = true;

	public bool CacheThumbnailsSearchResults { get; set; } = true;

	public string CustomThumbnailCacheDirectory { get; set; } = string.Empty;

	public bool PreGenerateAllThumbnailsInFolder { get; set; } = true;

	public bool ShowThumbnailDimensionBadge { get; set; } = true;

	public bool ShowThumbnailTypeIconOverlay { get; set; } = false;

	// ==================== 瀑布流视图方向、标签、基准尺寸与动图/视频播放策略 ====================

	public WaterfallOrientation WaterfallOrientation { get; set; } = WaterfallOrientation.Horizontal;

	public WaterfallLabelMode WaterfallLabelMode { get; set; } = WaterfallLabelMode.HoverOverlay;

	public int WaterfallBaseSize { get; set; } = WaterfallViewLimits.DefaultBaseSize;

	public WaterfallMediaPlaybackMode WaterfallGifPlaybackMode { get; set; } = WaterfallMediaPlaybackMode.AutoPlayVisible;

	public WaterfallMediaPlaybackMode WaterfallVideoPlaybackMode { get; set; } = WaterfallMediaPlaybackMode.Hover;

	public FileHashAlgorithm PreferredHashAlgorithm { get; set; } = FileHashAlgorithm.XxHash3;

	// ==================== M23 软件整体与五大区域内外边距 / 紧凑度配置 ====================

	public UiSpacingSettingsModel UiSpacing { get; set; } = UiSpacingSettingsModel.CreateForPreset(UiDensityPreset.Compact);

	// ==================== M24 左侧目录树可配置根节点与“此电脑”系统目录列表 ====================

	public bool ShowQuickAccessInTree { get; set; } = true;

	public bool ShowRecycleBinInTree { get; set; } = true;

	// ==================== 「此电脑」主视图可选扩展（全部默认关闭，保持现状不变） ====================

	public bool ThisPcShowSystemFoldersInView { get; set; } = false;

	public bool ThisPcSkipNetworkDriveSpaceProbe { get; set; } = false;

	public bool ThisPcShowVolumeSerial { get; set; } = false;

	public bool ThisPcShowUsedPercentage { get; set; } = false;

	public bool ThisPcShowClusterSize { get; set; } = false;

	public bool ThisPcLargeTilesMode { get; set; } = false;

	public bool ThisPcShowTotalStorageInStatusBar { get; set; } = false;

	/// <summary>注意保持空集合属性初始化器，由 EnsureInitializedDefaults / CreateWithDefaults 规范化填充默认列表。</summary>
	public List<SystemTreeEntryConfigModel> ThisPcSystemFolders { get; set; } = [];

	// ==================== M11 自定义隐藏规则、自定义快捷工具与标签组快照 ====================

	public bool EnableCustomHideRules { get; set; } = false;

	public bool CustomHideRulesInitialized { get; set; } = false;

	public List<CustomHideRuleModel> CustomHideRules { get; set; } = [];

	public bool BranchViewIncludeArchives { get; set; } = false;

	public List<CustomQuickToolModel> CustomQuickTools { get; set; } = [];

	public List<TabWorkspaceSnapshotModel> SavedTabWorkspaces { get; set; } = [];

	// ==================== M12 本地 NTFS MFT / USN 双进程秒级索引 ====================

	public bool EnableNtfsMftIndex { get; set; } = false;

	public bool AutoLaunchNtfsIndexerOnStartup { get; set; } = true;

	public bool KeepNtfsIndexerResident { get; set; } = true;

	// ==================== M13 地址栏最近访问目录历史 ====================

	public List<string> RecentVisitedDirectories { get; set; } = [];

	// ==================== M18 文件夹视图默认基准与路径/通配规则引擎 ====================

	public bool FolderViewDefaultsInitialized { get; set; } = false;

	public DefaultFolderViewModel DefaultDirectoryView { get; set; } = DefaultFolderViewModel.CreateDirectoryDefault();

	public DefaultFolderViewModel DefaultThisPcView { get; set; } = DefaultFolderViewModel.CreateThisPcDefault();

	public List<FolderViewRuleModel> FolderViewRules { get; set; } = [];

	// ==================== 自定义双槽位全局快捷键覆盖表 ====================

	/// <summary>仅存储与默认不同的覆盖项；<c>""</c> 表示显式清空默认键位。</summary>
	public Dictionary<string, ShortcutBindingModel> CustomShortcuts { get; set; } = [];

	// ==================== 右键菜单项显示位置覆盖表 ====================

	/// <summary>仅存储与精简默认（BC 方案）不同的覆盖项。</summary>
	public Dictionary<string, ContextMenuItemPlacement> ItemContextMenuPlacements { get; set; } = new(StringComparer.Ordinal);

	public ContextMenuItemPlacement GetItemContextMenuPlacement(string key) =>
		ContextMenuItemKeys.ResolvePlacement(ItemContextMenuPlacements, key);

	// ==================== 分级分类结构化运行日志与诊断配置 ====================

	public bool LogSettingsInitialized { get; set; } = false;

	public AppLogVerbosity LogVerbosity { get; set; } = AppLogVerbosity.Debug;

	public AppLogCategory EnabledLogCategories { get; set; } = AppLogCategory.All;

	public int LogRetentionDays { get; set; } = 30;

	// ==================== 配置中心窗口记忆状态 ====================

	public string LastSettingsCategoryKey { get; set; } = "ColorFilters";

	public double SettingsWindowWidth { get; set; } = 924.0;

	public double SettingsWindowHeight { get; set; } = 640.0;

	public AppSettingsModel Clone() {
		AppSettingsModel copy = new();
		copy.CopyFrom(this);
		return copy;
	}

	public void CopyFrom(AppSettingsModel source) {
		if (source is null || ReferenceEquals(this, source)) {
			return;
		}
		Theme = source.Theme;
		ListFontSize = source.ListFontSize;
		ShowHiddenItems = source.ShowHiddenItems;
		ShowProtectedSystemFiles = source.ShowProtectedSystemFiles;
		RememberFolderSelection = source.RememberFolderSelection;
		OpenFoldersInNewTabFromSearchTab = source.OpenFoldersInNewTabFromSearchTab;
		RenameTabCyclesAdjacentItem = source.RenameTabCyclesAdjacentItem;
		EnableStatusBarQuickActions = source.EnableStatusBarQuickActions;
		ShowTopmostButtonInTitleBar = source.ShowTopmostButtonInTitleBar;
		ShowSidebarTree = source.ShowSidebarTree;
		TabStripButtonsPosition = source.TabStripButtonsPosition;
		TabAnimationStyle = source.TabAnimationStyle;
		LastTabCloseBehavior = source.LastTabCloseBehavior;
		CommandBarPlacement = source.CommandBarPlacement;
		StatusBarSpanMode = source.StatusBarSpanMode;
		DetailsGridLines = source.DetailsGridLines;
		ShowAlternatingRowColors = source.ShowAlternatingRowColors;
		PreviewPaneDockPosition = source.PreviewPaneDockPosition;
		NonGitDockBehavior = source.NonGitDockBehavior;
		EnablePluginSystem = source.EnablePluginSystem;
		DisabledPluginIds = source.DisabledPluginIds is not null ? [.. source.DisabledPluginIds] : [];
		ActivePluginThemeId = source.ActivePluginThemeId ?? string.Empty;
		PreviewTextWordWrap = source.PreviewTextWordWrap;
		BinaryHexPreviewBytes = source.BinaryHexPreviewBytes;
		ConfirmDragDrop = source.ConfirmDragDrop;
		IncludeSystemShellNewItems = source.IncludeSystemShellNewItems;
		TemplatesDirectorySeeded = source.TemplatesDirectorySeeded;
		CompareMode = source.CompareMode;
		ExternalCompareToolPreset = source.ExternalCompareToolPreset;
		CustomExternalCompareToolPath = source.CustomExternalCompareToolPath ?? string.Empty;
		CustomExternalCompareToolArgs = source.CustomExternalCompareToolArgs ?? FileCompareService.DefaultCustomToolArgs;
		DefaultTerminal = source.DefaultTerminal;
		SizeUnitMode = source.SizeUnitMode;
		StatusBarSizeUnitMode = source.StatusBarSizeUnitMode;
		SizeGraphicStyle = source.SizeGraphicStyle;
		ColumnClickSortOrder = source.ColumnClickSortOrder;
		AutoCalculateFolderSizes = source.AutoCalculateFolderSizes;
		CacheFolderSizes = source.CacheFolderSizes;
		ShowFolderFileCount = source.ShowFolderFileCount;
		IconStyleMode = source.IconStyleMode;
		EnableCustomIconRules = source.EnableCustomIconRules;
		CustomIconRulesInitialized = source.CustomIconRulesInitialized;
		CustomIconRules = CloneList(source.CustomIconRules, static item => item.Clone());
		EnableColorFilters = source.EnableColorFilters;
		ApplyColorFilterToFileList = source.ApplyColorFilterToFileList;
		ApplyColorFilterToFolderTree = source.ApplyColorFilterToFolderTree;
		ColorFilterRulesInitialized = source.ColorFilterRulesInitialized;
		ColorFilterRules = CloneList(source.ColorFilterRules, static item => item.Clone());
		ShowTreeActivePathLine = source.ShowTreeActivePathLine;
		TreeActivePathLineColorHex = source.TreeActivePathLineColorHex ?? string.Empty;
		TreeActivePathLineThemeMigrated = source.TreeActivePathLineThemeMigrated;
		ShowTreeRecentLocations = source.ShowTreeRecentLocations;
		TreeRecentIndicatorStyle = source.TreeRecentIndicatorStyle;
		TreeRecentIndicatorColorHex = source.TreeRecentIndicatorColorHex ?? "#C084FC";
		RecentVisitedLocationsMaxCount = source.RecentVisitedLocationsMaxCount;
		RecentOpenedFilesMaxCount = source.RecentOpenedFilesMaxCount;
		PathAliases = CloneList(source.PathAliases, static item => item.Clone());
		RecentTransferTargets = source.RecentTransferTargets is not null ? [.. source.RecentTransferTargets] : [];
		RecentSelectionPatterns = source.RecentSelectionPatterns is not null ? [.. source.RecentSelectionPatterns] : [];
		IndependentTreePerTab = source.IndependentTreePerTab;
		AutoSyncTreeOnNavigation = source.AutoSyncTreeOnNavigation;
		AutoCollapseUnrelatedTreeNodes = source.AutoCollapseUnrelatedTreeNodes;
		AutoCollapseCurrentTreeNodeChildren = source.AutoCollapseCurrentTreeNodeChildren;
		ThumbnailCardSize = source.ThumbnailCardSize;
		ThumbnailCardHeight = source.ThumbnailCardHeight;
		ThumbnailSizePresets = CloneList(source.ThumbnailSizePresets, static item => item.Clone());
		ThumbnailStretchMode = source.ThumbnailStretchMode;
		EnableThumbnailDiskCache = source.EnableThumbnailDiskCache;
		CacheThumbnailsLocalDisk = source.CacheThumbnailsLocalDisk;
		CacheThumbnailsRemovableAndNetwork = source.CacheThumbnailsRemovableAndNetwork;
		CacheThumbnailsSearchResults = source.CacheThumbnailsSearchResults;
		CustomThumbnailCacheDirectory = source.CustomThumbnailCacheDirectory ?? string.Empty;
		PreGenerateAllThumbnailsInFolder = source.PreGenerateAllThumbnailsInFolder;
		ShowThumbnailDimensionBadge = source.ShowThumbnailDimensionBadge;
		ShowThumbnailTypeIconOverlay = source.ShowThumbnailTypeIconOverlay;
		WaterfallOrientation = source.WaterfallOrientation;
		WaterfallLabelMode = source.WaterfallLabelMode;
		WaterfallBaseSize = source.WaterfallBaseSize;
		WaterfallGifPlaybackMode = source.WaterfallGifPlaybackMode;
		WaterfallVideoPlaybackMode = source.WaterfallVideoPlaybackMode;
		PreferredHashAlgorithm = source.PreferredHashAlgorithm;
		UiSpacing = source.UiSpacing is not null ? source.UiSpacing.Clone() : UiSpacingSettingsModel.CreateForPreset(UiDensityPreset.Compact);
		ShowQuickAccessInTree = source.ShowQuickAccessInTree;
		ShowRecycleBinInTree = source.ShowRecycleBinInTree;
		ThisPcShowSystemFoldersInView = source.ThisPcShowSystemFoldersInView;
		ThisPcSkipNetworkDriveSpaceProbe = source.ThisPcSkipNetworkDriveSpaceProbe;
		ThisPcShowVolumeSerial = source.ThisPcShowVolumeSerial;
		ThisPcShowUsedPercentage = source.ThisPcShowUsedPercentage;
		ThisPcShowClusterSize = source.ThisPcShowClusterSize;
		ThisPcLargeTilesMode = source.ThisPcLargeTilesMode;
		ThisPcShowTotalStorageInStatusBar = source.ThisPcShowTotalStorageInStatusBar;
		ThisPcSystemFolders = CloneList(source.ThisPcSystemFolders, static item => item.Clone());
		EnableCustomHideRules = source.EnableCustomHideRules;
		CustomHideRulesInitialized = source.CustomHideRulesInitialized;
		CustomHideRules = CloneList(source.CustomHideRules, static item => item.Clone());
		BranchViewIncludeArchives = source.BranchViewIncludeArchives;
		CustomQuickTools = CloneList(source.CustomQuickTools, static item => item.Clone());
		SavedTabWorkspaces = CloneList(source.SavedTabWorkspaces, static item => item.Clone());
		EnableNtfsMftIndex = source.EnableNtfsMftIndex;
		AutoLaunchNtfsIndexerOnStartup = source.AutoLaunchNtfsIndexerOnStartup;
		KeepNtfsIndexerResident = source.KeepNtfsIndexerResident;
		RecentVisitedDirectories = source.RecentVisitedDirectories is not null ? [.. source.RecentVisitedDirectories] : [];
		FolderViewDefaultsInitialized = source.FolderViewDefaultsInitialized;
		DefaultDirectoryView = source.DefaultDirectoryView is not null ? source.DefaultDirectoryView.Clone() : DefaultFolderViewModel.CreateDirectoryDefault();
		DefaultThisPcView = source.DefaultThisPcView is not null ? source.DefaultThisPcView.Clone() : DefaultFolderViewModel.CreateThisPcDefault();
		FolderViewRules = CloneList(source.FolderViewRules, static item => item.Clone());
		Dictionary<string, ShortcutBindingModel> shortcutsCopy = new(StringComparer.Ordinal);
		if (source.CustomShortcuts is not null) {
			foreach (KeyValuePair<string, ShortcutBindingModel> kv in source.CustomShortcuts) {
				if (kv.Value is not null) {
					shortcutsCopy[kv.Key] = kv.Value.Clone();
				}
			}
		}
		CustomShortcuts = shortcutsCopy;
		ItemContextMenuPlacements = ContextMenuItemKeys.NormalizeOverrides(source.ItemContextMenuPlacements);
		LogSettingsInitialized = source.LogSettingsInitialized;
		LogVerbosity = source.LogVerbosity;
		EnabledLogCategories = source.EnabledLogCategories;
		LogRetentionDays = source.LogRetentionDays;
		LastSettingsCategoryKey = source.LastSettingsCategoryKey ?? "ColorFilters";
		SettingsWindowWidth = source.SettingsWindowWidth;
		SettingsWindowHeight = source.SettingsWindowHeight;
	}

	private static List<T> CloneList<T>(List<T>? source, Func<T, T> cloner) where T : class {
		if (source is null || source.Count == 0) {
			return [];
		}
		List<T> copy = new(source.Count);
		for (int i = 0; i < source.Count; i++) {
			T item = source[i];
			if (item is not null) {
				copy.Add(cloner(item));
			}
		}
		return copy;
	}

	public static AppSettingsModel CreateWithDefaults() => new() {
		IconStyleMode = FileIconStyleMode.SystemNative,
		EnableCustomIconRules = false,
		CustomIconRulesInitialized = true,
		CustomIconRules = CustomIconRuleModel.CreateDefaultRules(),
		ColorFilterRulesInitialized = true,
		ColorFilterRules = ColorFilterRuleModel.CreateDefaultRules(),
		CustomHideRulesInitialized = true,
		CustomHideRules = CustomHideRuleModel.CreateDefaultRules(),
		ThisPcSystemFolders = SystemTreeEntryConfigModel.CreateDefaultEntries(),
		LogSettingsInitialized = true,
		LogVerbosity = AppLogVerbosity.Debug,
		EnabledLogCategories = AppLogCategory.All,
		LogRetentionDays = 30,
	};
}
