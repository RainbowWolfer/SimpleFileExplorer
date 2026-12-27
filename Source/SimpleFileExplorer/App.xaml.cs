using RW.Base.WPF;
using RW.Base.WPF.Configs;
using RW.Base.WPF.Extensions;
using RW.Base.WPF.ViewModels;
using RW.Common.WPF.Helpers;
using RW.Common.WPF.Utilities;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Helpers;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Windows;

namespace SimpleFileExplorer;

public partial class App : ApplicationBase {
	static App() {
		DebugConfig.Print = o => Debug.WriteLine(o);
		FileActionHelper.OnException = FileActionHelperOnException;
	}

	public App() {
		Environment.CurrentDirectory = AppDomain.CurrentDomain.BaseDirectory;
		ShutdownMode = ShutdownMode.OnExplicitShutdown;
		Debug.WriteLine(AppManager.GetDebugInfo());
	}

	protected override bool EnableContainer => false;

	protected override int PreMainWindowDelayMilliseconds => 0;

	protected override bool EnablePipeServerStream => true;

	protected override void BeforeLoadingModules() {
		base.BeforeLoadingModules();

		ServicePool.Initialize();
		ThemeManager.Instance.SetTheme(AppSettingsService.Instance.Model.Theme);
		ThemeManager.Instance.EnsureSystemHook();
		IconHelper.EnsureLoaded();
		AppArgsService.OnPipeArgsHandled += OnPipeArgsHandled;

#if DEBUG
		StartMcpProbes();
#endif
	}

	protected override void BeforeTotalShutdown() {
		AppArgsService.OnPipeArgsHandled -= OnPipeArgsHandled;
		try {
			if (!AppSettingsService.Instance.Model.KeepNtfsIndexerResident
				&& NtfsIndexClientService.Instance.LatestStatus.IsConnected) {
				_ = NtfsIndexClientService.Instance.StopDaemonAsync().GetAwaiter().GetResult();
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		NtfsIndexClientService.Instance.Dispose();
		SimpleFileExplorer.Framework.FileSystem.ArchiveFileSystemProvider.Instance.CleanupStagedTempDirectories();
#if DEBUG
		StopMcpProbes();
#endif
		base.BeforeTotalShutdown();
	}

	private static void OnPipeArgsHandled(IReadOnlyList<string> args) {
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
		Debug.WriteLine($"{flag} - {exception}");
		base.LogException(exception, flag);
	}

	protected override void ShowFatalDialog(Exception exception) {
		Debug.WriteLine(exception);
		DebugLog.LogFatalException(exception, "Fatal");
		NativeMessageBoxService.Error(exception.ToString(), "发生致命性错误！");
	}

	private static void FileActionHelperOnException(Exception exception) {
		Debug.WriteLine(exception);
		DebugLog.LogHandledException(exception, "ShowInExplorer");
		NativeMessageBoxService.Error("发生错误，无法打开资源管理器", exception);
	}

	private sealed class EmptyDllLoader : DllLoader {
	}
}
