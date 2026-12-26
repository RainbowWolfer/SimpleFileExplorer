using RW.Base.WPF.ViewModels;

namespace SimpleFileExplorer.Framework.Configs;

/// <summary>
/// 应用程序管理器，向框架提供应用名称、构建模式等元数据。
/// 由 App 通过 GetAppManager() 创建，全局唯一。
/// </summary>
public class AppManagerEx : AppManager {
	private static AppManagerEx? instance;

	/// <summary>全局唯一实例，在构造函数中赋值。</summary>
	public static AppManagerEx Instance => instance!;

	public AppManagerEx() {
		instance = this;
	}

	/// <summary>LocalAppData 下的一级目录名。</summary>
	public override string Author => AppConfig.CompanyName;

	/// <summary>代码用软件名，同时作为 LocalAppData 二级目录。</summary>
	public override string AppName => AppConfig.AppName;

	public override string BuildMode => AppConfig.BuildMode;

	public override bool IsRelease => AppConfig.IsRelease;
}