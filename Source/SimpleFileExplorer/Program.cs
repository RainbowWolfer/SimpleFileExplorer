using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.NtfsIndex;
using SimpleFileExplorer.Services;
using System;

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

		App app = new(args, coordinator);
		app.InitializeComponent();
		return app.Run();
	}
}
