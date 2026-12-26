using SimpleFileExplorer.Framework.NtfsIndex;
using System;

namespace SimpleFileExplorer;

public static class Program {
	[STAThread]
	public static int Main(string[] args) {
		// 若以 "--ntfs-indexer-daemon" 启动，在触碰 WPF 与单实例 UI 互斥锁之前直接进入无窗口后台 NTFS MFT / USN 索引守护服务
		if (NtfsIndexerDaemonHost.TryRunIfDaemonArgs(args, out int daemonExitCode)) {
			return daemonExitCode;
		}

		App app = new();
		app.InitializeComponent();
		return app.Run();
	}
}
