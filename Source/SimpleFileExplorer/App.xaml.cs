using RW.Base.WPF;
using RW.Base.WPF.Configs;
using RW.Base.WPF.Extensions;
using RW.Base.WPF.ViewModels;
using RW.Common.WPF.Helpers;
using RW.Common.WPF.Utilities;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Controls;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.Helpers;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Framework.NtfsIndex;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace SimpleFileExplorer;

public partial class App : ApplicationBase {
	static App() {
		DebugConfig.Print = o => Debug.WriteLine(o);
		FileActionHelper.OnException = FileActionHelperOnException;
	}

	public App() {
		Environment.CurrentDirectory = AppDomain.CurrentDomain.BaseDirectory;
		ShutdownMode = ShutdownMode.OnExplicitShutdown;
		AppLogService.Instance.BindUiThread(Environment.CurrentManagedThreadId);

		// ApplicationBase 默认仅在 Release 挂载全局未处理异常；此处补齐 Debug 构建监听，确保任何构建下异常均落盘至 Logs 与 Debug\Fatal
		if (!AppManager.IsRelease) {
			DispatcherUnhandledException += OnDebugDispatcherUnhandledException;
			AppDomain.CurrentDomain.UnhandledException += OnDebugDomainUnhandledException;
			TaskScheduler.UnobservedTaskException += OnDebugUnobservedTaskException;
		}

		Debug.WriteLine(AppManager.GetDebugInfo());
	}

	protected override bool EnableContainer => false;

	protected override int PreMainWindowDelayMilliseconds => 0;

	protected override bool EnablePipeServerStream => true;

	protected override void BeforeLoadingModules() {
		base.BeforeLoadingModules();

		ServicePool.Initialize();
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		AppLogService.Instance.EnableDiskOutput(FolderConfig.LoggingFolder, FolderConfig.DebugFolder, prefix: "sfe");
		AppLogService.Instance.ApplyConfiguration(settings.LogVerbosity, settings.EnabledLogCategories, settings.LogRetentionDays);

		IReadOnlyList<string> cliArgs = AppArgsService.GetArgs();
		AppLogger.Info(
			AppLogCategory.Lifecycle,
			$"应用启动: {AppConfig.AppDisplayName} v{AppManager.AppVersion.FullVersion} ({AppConfig.BuildMode}) | PID={Environment.ProcessId}, Arch={RuntimeInformation.ProcessArchitecture}, OS=\"{RuntimeInformation.OSDescription}\", Runtime=\"{RuntimeInformation.FrameworkDescription}\", Theme={settings.Theme}, Verbosity={settings.LogVerbosity}, Categories=0x{(uint)settings.EnabledLogCategories:X2}, Args=[{string.Join(", ", cliArgs)}]"
		);

		ThemeManager.Instance.SetTheme(settings.Theme);
		ThemeManager.Instance.EnsureSystemHook();
		TextBoxContextMenuManager.EnsureInitialized();
		IconHelper.EnsureLoaded();
		AppArgsService.OnPipeArgsHandled += OnPipeArgsHandled;

#if DEBUG
		StartMcpProbes();
#endif
	}

	protected override void BeforeTotalShutdown() {
		AppLogger.Info(AppLogCategory.Lifecycle, $"应用开始退出清理 (PID={Environment.ProcessId}, KeepNtfsIndexerResident={AppSettingsService.Instance.Model.KeepNtfsIndexerResident})");
		AppArgsService.OnPipeArgsHandled -= OnPipeArgsHandled;
		try {
			NtfsIndexerStatusSnapshot ntfsSnap = NtfsIndexClientService.Instance.LatestStatus;
			bool shouldStopPortableDaemon = ntfsSnap.IsConnected && !ntfsSnap.IsWindowsService
#if DEBUG
				&& true;
#else
				&& !AppSettingsService.Instance.Model.KeepNtfsIndexerResident;
#endif
			if (shouldStopPortableDaemon) {
				_ = NtfsIndexClientService.Instance.StopDaemonAsync().GetAwaiter().GetResult();
			}
		} catch (Exception ex) {
			AppLogger.Warn(AppLogCategory.NtfsAndMeta, "退出时通知 NTFS 索引守护停止失败", ex);
		}
		NtfsIndexClientService.Instance.Dispose();
		FolderSelectionMemoryService.Instance.FlushToDisk();
		RecentVisitedLocationsService.Instance.FlushToDisk();
		SimpleFileExplorer.Framework.FileSystem.ArchiveFileSystemProvider.Instance.CleanupStagedTempDirectories();
#if DEBUG
		StopMcpProbes();
#endif
		AppLogger.Info(AppLogCategory.Lifecycle, "应用退出清理完成，准备刷盘关闭日志服务");
		AppLogService.Instance.Dispose();
		base.BeforeTotalShutdown();
	}

	private static void OnPipeArgsHandled(IReadOnlyList<string> args) {
		AppLogger.Info(AppLogCategory.Lifecycle, $"收到单实例命名管道外部命令行投递: [{string.Join(", ", args)}]");
		ExplorerWindowManager.Instance.HandleExternalArgs(args);
	}

	protected override CultureInfo? GetCultureInfo() {
		return new CultureInfo("zh-CN");
	}

	protected override Window? GetMainWindow() {
		return ExplorerWindowManager.Instance.CreateInitialWindow(AppArgsService.GetArgs());
	}

	protected override AppManager GetAppManager() => new AppManagerEx();

	protected override DllLoader GetDllLoader() => new EmptyDllLoader();

	protected override string GetPipeName() => $"{AppConfig.CompanyName}.{AppConfig.AppName}";

	protected override string GetMutexName() => $"{AppConfig.CompanyName}.{AppConfig.AppName}";

	protected override void LogException(Exception exception, string flag) {
		AppLogger.Error(AppLogCategory.Lifecycle, flag, exception, "ApplicationBase 捕获异常", recordHandledDebugDump: false);
		base.LogException(exception, flag);
	}

	protected override void ShowFatalDialog(Exception exception) {
		AppLogger.Fatal(AppLogCategory.Lifecycle, "Fatal", exception, "发生致命性未处理错误");
		NativeMessageBoxService.Error(exception.ToString(), "发生致命性错误！");
	}

	private static void FileActionHelperOnException(Exception exception) {
		AppLogger.Error(AppLogCategory.FileOps, "ShowInExplorer", exception, "调用系统资源管理器失败");
		NativeMessageBoxService.Error("发生错误，无法打开资源管理器", exception);
	}

	private static void OnDebugDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e) {
		AppLogger.Fatal(AppLogCategory.Lifecycle, "DispatcherUnhandled", e.Exception, "UI 线程未处理异常");
	}

	private static void OnDebugDomainUnhandledException(object sender, UnhandledExceptionEventArgs e) {
		if (e.ExceptionObject is Exception ex) {
			AppLogger.Fatal(AppLogCategory.Lifecycle, "AppDomainUnhandled", ex, $"AppDomain 未处理异常 (IsTerminating={e.IsTerminating})");
		}
	}

	private static void OnDebugUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e) {
		AppLogger.Error(AppLogCategory.Lifecycle, "UnobservedTask", e.Exception, "后台 Task 未观察异常");
	}

	private sealed class EmptyDllLoader : DllLoader {
	}
}
