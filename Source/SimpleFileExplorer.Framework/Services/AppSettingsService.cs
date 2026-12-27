using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Interfaces;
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

		if (string.IsNullOrWhiteSpace(m.TreeActivePathLineColorHex)) {
			m.TreeActivePathLineColorHex = "#D946EF";
		}

		if (m.ThumbnailCardSize < 96 || m.ThumbnailCardSize > 280) {
			m.ThumbnailCardSize = 144;
		}

		m.DefaultDirectoryView ??= DefaultFolderViewModel.CreateDirectoryDefault();
		m.DefaultThisPcView ??= DefaultFolderViewModel.CreateThisPcDefault();
		if (!m.FolderViewDefaultsInitialized) {
			m.DefaultDirectoryView.ListFontSize = m.ListFontSize;
			m.DefaultDirectoryView.ThumbnailCardSize = m.ThumbnailCardSize;
			m.FolderViewDefaultsInitialized = true;
		}
		m.DefaultDirectoryView.NormalizeInPlace(isThisPc: false);
		m.DefaultThisPcView.NormalizeInPlace(isThisPc: true);
		m.FolderViewRules ??= [];
		foreach (FolderViewRuleModel rule in m.FolderViewRules) {
			rule?.NormalizeInPlace();
		}
	}

	public void SaveAndNotify() {
		SaveSettings();
		SettingsChanged?.Invoke();
	}
}

public class AppSettingsModel {
	public AppTheme Theme { get; set; } = AppTheme.Dark;

	public int ListFontSize { get; set; } = 14;

	public bool ShowHiddenItems { get; set; } = false;

	public bool ShowProtectedSystemFiles { get; set; } = false;

	public bool ConfirmDragDrop { get; set; } = true;

	public TerminalKind DefaultTerminal { get; set; } = TerminalKind.WindowsTerminal;

	public FileSizeUnitMode SizeUnitMode { get; set; } = FileSizeUnitMode.KbCeiling;

	public SizeGraphicStyle SizeGraphicStyle { get; set; } = SizeGraphicStyle.MagnitudeBlocks;

	public bool AutoCalculateFolderSizes { get; set; } = false;

	public bool CacheFolderSizes { get; set; } = true;

	public bool ShowFolderFileCount { get; set; } = true;

	// ==================== 颜色过滤器与目录树路径追踪线配置 ====================

	public bool EnableColorFilters { get; set; } = true;

	public bool ApplyColorFilterToFileList { get; set; } = true;

	public bool ApplyColorFilterToFolderTree { get; set; } = true;

	public bool ColorFilterRulesInitialized { get; set; } = false;

	/// <summary>注意保持空集合属性初始化器，防止 System.Text.Json 反序列化向非空默认列表重复追加元素。</summary>
	public List<ColorFilterRuleModel> ColorFilterRules { get; set; } = [];

	public bool ShowTreeActivePathLine { get; set; } = true;

	public string TreeActivePathLineColorHex { get; set; } = "#D946EF";

	// ==================== M10 缩略图卡片尺寸与按需哈希校验算法 ====================

	public int ThumbnailCardSize { get; set; } = 144;

	public FileHashAlgorithm PreferredHashAlgorithm { get; set; } = FileHashAlgorithm.XxHash3;

	// ==================== M11 开发者清爽过滤、自定义快捷工具与标签组快照 ====================

	public bool DevCleanHideBuildNoise { get; set; } = false;

	public List<CustomQuickToolModel> CustomQuickTools { get; set; } = [];

	public List<TabWorkspaceSnapshotModel> SavedTabWorkspaces { get; set; } = [];

	// ==================== M12 本地 NTFS MFT / USN 双进程秒级索引 ====================

	public bool EnableNtfsMftIndex { get; set; } = false;

	public bool AutoLaunchNtfsIndexerOnStartup { get; set; } = true;

	public bool KeepNtfsIndexerResident { get; set; } = true;

	// ==================== M13 地址栏最近访问目录历史 ====================

	public List<string> RecentVisitedDirectories { get; set; } = [];

	// ==================== M18 文件夹视图默认基准与路径/通配规则引擎 ====================

	public bool EnableFolderViewRules { get; set; } = true;

	public bool FolderViewDefaultsInitialized { get; set; } = false;

	public DefaultFolderViewModel DefaultDirectoryView { get; set; } = DefaultFolderViewModel.CreateDirectoryDefault();

	public DefaultFolderViewModel DefaultThisPcView { get; set; } = DefaultFolderViewModel.CreateThisPcDefault();

	public List<FolderViewRuleModel> FolderViewRules { get; set; } = [];

	// ==================== 配置中心窗口记忆状态 ====================

	public string LastSettingsCategoryKey { get; set; } = "ColorFilters";

	public double SettingsWindowWidth { get; set; } = 924.0;

	public double SettingsWindowHeight { get; set; } = 640.0;

	public static AppSettingsModel CreateWithDefaults() {
		return new AppSettingsModel {
			ColorFilterRulesInitialized = true,
			ColorFilterRules = ColorFilterRuleModel.CreateDefaultRules(),
		};
	}
}
