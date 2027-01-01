using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Helpers;
using SimpleFileExplorer.Framework.NtfsIndex;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Services;
using System;
using System.Threading.Tasks;

namespace SimpleFileExplorer;

public static class Program {
	[STAThread]
	public static int Main(string[] args) {
		// 1. 若以 "--ntfs-indexer-daemon" 启动，在触碰 WPF 与单实例互斥锁前直接进入无窗口后台 NTFS 索引守护服务
		if (NtfsIndexerDaemonHost.TryRunIfDaemonArgs(args, out int daemonExitCode)) {
			return daemonExitCode;
		}

		// 2. 在加载 WPF / XAML 主题字典之前抢占单实例互斥锁；若已有实例运行，毫秒级唤醒并转发命令行参数后直接退出
		string instanceKey = $"{AppConfig.CompanyName}.{AppConfig.AppName}";
#if DEBUG
		for (int i = 0; i < args.Length; i++) {
			if (string.Equals(args[i], "--isolated-verify", StringComparison.OrdinalIgnoreCase)) {
				AppManagerEx.Instance.IsIsolatedVerifySession = true;
				instanceKey = $"{instanceKey}.Verify.{Environment.ProcessId}";
				break;
			}
		}
#endif
		if (!SingleInstanceCoordinator.TryAcquirePrimary(
			mutexName: instanceKey,
			pipeName: instanceKey,
			args: args,
			out SingleInstanceCoordinator? singleInstance
		)) {
			return 0;
		}

		using SingleInstanceCoordinator? coordinator = singleInstance;
		AppManagerEx.Instance.SetStartupArgs(args);

		// 3. 在构造 WPF Application 与解析主题 XAML 期间，后台并行预读 JSON 配置与解压 RW.Icons 二进制索引
		_ = Task.Run(static () => {
			_ = AppSettingsService.Instance;
			_ = QuickAccessService.Instance;
			_ = FolderSizeService.Instance;
			IconHelper.EnsureLoaded();
		});

		App app = new(args, coordinator);
		app.InitializeComponent();
		return app.Run();
	}
}
