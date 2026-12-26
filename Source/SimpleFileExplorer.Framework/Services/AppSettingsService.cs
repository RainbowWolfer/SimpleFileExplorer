using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Interfaces;
using System;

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
	}

	private AppSettingsService() {
	}

	public override string FilePath => FolderConfig.AppSettingsFilePath;

	public override AppSettingsModel GetDefaultModel() => new();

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

	public bool EnableColorFilters { get; set; } = true;

	public bool HighlightFolderStructure { get; set; } = true;

	public bool HighlightSpecialAttributes { get; set; } = true;

	public bool HighlightByExtension { get; set; } = true;

	public bool HighlightRecentModified { get; set; } = false;

	public TreePathLineStyle TreeActivePathLine { get; set; } = TreePathLineStyle.Magenta;
}
