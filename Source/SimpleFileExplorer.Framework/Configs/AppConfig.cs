namespace SimpleFileExplorer.Framework.Configs;

/// <summary>
/// 应用级常量配置：代码标识与显示名称分离。
/// </summary>
public static class AppConfig {
	/// <summary>英文公司名称（字符串常量；用于路径片段、Mutex、版本信息等，非代码标识符）。</summary>
	public const string CompanyName = "RainbowWolfer";

	/// <summary>显示名称（界面、版权、安装器发布者等）。</summary>
	public const string CompanyDisplayName = "RainbowWolfer";

	/// <summary>英文版权文案。</summary>
	public const string Copyright = "Copyright © 2026 RainbowWolfer · 版权所有";

	/// <summary>显示名称版权文案。</summary>
	public const string Copyright2 = "Copyright © 2026 RainbowWolfer · 版权所有";

	/// <summary>代码用软件名称（程序集/目录/Mutex 等标识）。</summary>
	public const string AppName = "SimpleFileExplorer";

	/// <summary>显示与输出用软件名称（启动页、对话框标题、安装器显示名等）。</summary>
	public const string AppDisplayName = "Simple File Explorer";

	/// <summary> 是否是发布版本 </summary>
	public static bool IsRelease {
		get {
#if RELEASE
			return true;
#else
			return false;
#endif
		}
	}

	public static string BuildMode {
		get {
			return IsRelease ? "Release" : "Debug";
		}
	}

}