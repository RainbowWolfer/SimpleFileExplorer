using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Interfaces;

namespace SimpleFileExplorer.Framework.Services;

/// <summary>用户工作区与会话配置服务，读写路径为 LocalAppData 下的 AppProfiles.json（仅静态 Instance）。</summary>
public interface IAppProfilesService : ISettingsServiceBase<AppProfilesModel> {
}

public class AppProfilesService : JsonSettingsServiceBase<AppProfilesModel>, IAppProfilesService {
	public static AppProfilesService Instance { get; }

	static AppProfilesService() {
		Instance = new AppProfilesService();
		Instance.LoadSettings();
	}

	private AppProfilesService() {
	}

	public override string FilePath => FolderConfig.AppProfilesFilePath;

	public override AppProfilesModel GetDefaultModel() => new();
}

public class AppProfilesModel {
	public double SidebarWidth { get; set; } = 260;
}
