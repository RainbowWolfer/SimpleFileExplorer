using SimpleFileExplorer.Framework.Configs;

namespace SimpleFileExplorer.Framework.Services;

/// <summary>无容器模式静态服务初始化入口。</summary>
public static class ServicePool {
	public static void Initialize() {
		FolderConfig.Initialize();
		EnumDisplayService.Initialize();
	}
}
