using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.Interfaces;

namespace SimpleFileExplorer.Framework.Services;

/// <summary>软件设置服务，读写路径为 LocalAppData 下的 AppSettings.json（仅静态 Instance）。</summary>
public interface IAppSettingsService : ISettingsServiceBase<AppSettingsModel> {
}

public class AppSettingsService : JsonSettingsServiceBase<AppSettingsModel>, IAppSettingsService {
	public static AppSettingsService Instance { get; }

	static AppSettingsService() {
		Instance = new AppSettingsService();
		Instance.LoadSettings();
	}

	private AppSettingsService() {
	}

	public override string FilePath => FolderConfig.AppSettingsFilePath;

	public override AppSettingsModel GetDefaultModel() => new();
}

public class AppSettingsModel {
	public AppTheme Theme { get; set; } = AppTheme.Dark;

	public int ListFontSize { get; set; } = 14;

	public bool ShowHiddenItems { get; set; } = false;

	public bool ShowProtectedSystemFiles { get; set; } = false;

	public bool ConfirmDragDrop { get; set; } = true;

	public TerminalKind DefaultTerminal { get; set; } = TerminalKind.WindowsTerminal;
}
