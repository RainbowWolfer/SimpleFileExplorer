using RW.Common.WPF.Helpers;
using RW.Common.WPF.Utilities;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Controls;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Helpers;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Framework.NtfsIndex;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;

namespace SimpleFileExplorer;

public partial class App : Application {
	private readonly string[] startupArgs;
	private readonly SingleInstanceCoordinator? singleInstance;

	private static int globalToolTipGuardRegistered;

	static App() => FileActionHelper.OnException = FileActionHelperOnException;

	public App() : this([], null) {
	}

	internal App(string[] startupArgs, SingleInstanceCoordinator? singleInstance) {
		this.startupArgs = startupArgs ?? [];
		this.singleInstance = singleInstance;

		Environment.CurrentDirectory = AppDomain.CurrentDomain.BaseDirectory;
		ShutdownMode = ShutdownMode.OnExplicitShutdown;
		AppLogService.Instance.BindUiThread(Environment.CurrentManagedThreadId);

		DispatcherUnhandledException += OnDispatcherUnhandledException;
		AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
		TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

		Debug.WriteLine(AppManagerEx.Instance.GetDebugInfo());
	}

	protected override void OnStartup(StartupEventArgs e) {
		try {
			base.OnStartup(e);

			CultureInfo zhCn = new("zh-CN");
			CultureInfo.CurrentUICulture = zhCn;
			CultureInfo.CurrentCulture = zhCn;
			FrameworkElement.LanguageProperty.OverrideMetadata(
				typeof(FrameworkElement),
				new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(zhCn.IetfLanguageTag))
			);

			ServicePool.Initialize();
			AppSettingsModel settings = AppSettingsService.Instance.Model;
			AppLogService.Instance.EnableDiskOutput(FolderConfig.LoggingFolder, FolderConfig.DebugFolder, prefix: "sfe");
			AppLogService.Instance.ApplyConfiguration(settings.LogVerbosity, settings.EnabledLogCategories, settings.LogRetentionDays);

			AppLogger.Info(
				AppLogCategory.Lifecycle,
				$"应用启动: {AppConfig.AppDisplayName} v{AppManagerEx.Instance.AppVersion.FullVersion} ({AppConfig.BuildMode}) | PID={Environment.ProcessId}, Arch={RuntimeInformation.ProcessArchitecture}, OS=\"{RuntimeInformation.OSDescription}\", Runtime=\"{RuntimeInformation.FrameworkDescription}\", Theme={settings.Theme}, Verbosity={settings.LogVerbosity}, Categories=0x{(uint)settings.EnabledLogCategories:X2}, Args=[{string.Join(", ", startupArgs)}]"
			);

			ThemeManager.Instance.SetTheme(settings.Theme);
			ThemeManager.Instance.EnsureSystemHook();
			PluginManagerService.Instance.InitializeOnStartup(startupArgs);
			TextBoxContextMenuManager.EnsureInitialized();
			EnsureGlobalToolTipGuardRegistered();
			IconHelper.EnsureLoaded();

#if DEBUG
			StartMcpProbes();
#endif

			MainWindow = ExplorerWindowManager.Instance.CreateInitialWindow(startupArgs);
			MainWindow?.Show();
			AppManagerEx.Instance.IsAppInitialized = true;
			_ = Dispatcher.BeginInvoke(DispatcherPriority.Background, static () => PluginManagerService.Instance.ActivateEagerUiPlugins());

			singleInstance?.StartPipeServer(OnPipeArgsReceivedFromBackground);
		} catch (Exception ex) {
			HandleFatalException("Startup", ex);
		}
	}

	internal static void EnsureGlobalToolTipGuardRegistered() {
		if (System.Threading.Interlocked.Exchange(ref globalToolTipGuardRegistered, 1) != 0) {
			return;
		}
		EventManager.RegisterClassHandler(
			typeof(FrameworkElement),
			ToolTipService.ToolTipOpeningEvent,
			new ToolTipEventHandler(OnGlobalToolTipOpening)
		);
		EventManager.RegisterClassHandler(
			typeof(FrameworkContentElement),
			ToolTipService.ToolTipOpeningEvent,
			new ToolTipEventHandler(OnGlobalToolTipOpening)
		);
	}

	internal static bool ShouldSuppressEmptyToolTipObject(object? rawToolTip) => rawToolTip switch {
		null => true,
		string text => string.IsNullOrWhiteSpace(text),
		TextBlock tb => string.IsNullOrWhiteSpace(tb.Text) && tb.Inlines.Count <= 1,
		ToolTip tip => ShouldSuppressEmptyToolTipObject(tip.Content),
		_ => false,
	};

	private static void OnGlobalToolTipOpening(object sender, ToolTipEventArgs e) {
		if (sender is DependencyObject dep && ShouldSuppressEmptyToolTipObject(ToolTipService.GetToolTip(dep))) {
			e.Handled = true;
		}
	}

	private void OnPipeArgsReceivedFromBackground(IReadOnlyList<string> args) {
		if (AppManagerEx.Instance.IsShuttingDown) {
			return;
		}
		_ = Dispatcher.BeginInvoke(() => {
			if (AppManagerEx.Instance.IsShuttingDown) {
				return;
			}
			AppLogger.Info(AppLogCategory.Lifecycle, $"收到单实例命名管道外部命令行投递: [{string.Join(", ", args)}]");
			ExplorerWindowManager.Instance.HandleExternalArgs(args);
		});
	}

	public void TotalShutdown() {
		if (AppManagerEx.Instance.IsShuttingDown) {
			return;
		}
		AppManagerEx.Instance.IsShuttingDown = true;

		AppLogger.Info(
			AppLogCategory.Lifecycle,
			$"应用开始退出清理 (PID={Environment.ProcessId}, KeepNtfsIndexerResident={AppSettingsService.Instance.Model.KeepNtfsIndexerResident})"
		);

		bool isolatedVerify = AppManagerEx.Instance.IsIsolatedVerifySession;

		if (!isolatedVerify) {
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
		}

		NtfsIndexClientService.Instance.Dispose();
		if (!isolatedVerify) {
			FolderSelectionMemoryService.Instance.FlushToDisk();
			RecentVisitedLocationsService.Instance.FlushToDisk();
			RecentOpenedFilesService.Instance.FlushToDisk();
			ThumbnailCacheService.Instance.FlushDiskCacheToDisk();
		}
		ArchiveFileSystemProvider.Instance.CleanupStagedTempDirectories();
		MtpFileSystemProvider.Instance.CleanupStagedTempDirectories();
		PluginManagerService.Instance.Dispose();
#if DEBUG
		StopMcpProbes();
#endif
		AppLogger.Info(AppLogCategory.Lifecycle, "应用退出清理完成，准备刷盘关闭日志服务");
		AppLogService.Instance.Dispose();
		singleInstance?.Dispose();

		foreach (Window window in Windows.OfType<Window>().ToArray()) {
			window.CloseSafe();
		}
		MainWindow?.CloseSafe();

		Shutdown(0);
	}

	private void HandleFatalException(string flag, Exception ex) {
		AppLogger.Fatal(AppLogCategory.Lifecycle, flag, ex, "发生致命性未处理错误");
		NativeMessageBoxService.Error(ex.ToString(), "发生致命性错误！");
		TotalShutdown();
	}

	private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e) {
		if (AppManagerEx.Instance.IsRelease) {
			e.Handled = true;
			HandleFatalException("DispatcherUnhandled", e.Exception);
		} else {
			AppLogger.Fatal(AppLogCategory.Lifecycle, "DispatcherUnhandled", e.Exception, "UI 线程未处理异常");
		}
	}

	private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e) {
		if (e.ExceptionObject is Exception ex) {
			if (AppManagerEx.Instance.IsRelease) {
				HandleFatalException("AppDomainUnhandled", ex);
			} else {
				AppLogger.Fatal(AppLogCategory.Lifecycle, "AppDomainUnhandled", ex, $"AppDomain 未处理异常 (IsTerminating={e.IsTerminating})");
			}
		}
	}

	private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e) {
		AppLogger.Error(AppLogCategory.Lifecycle, "UnobservedTask", e.Exception, "后台 Task 未观察异常");
		if (AppManagerEx.Instance.IsRelease) {
			e.SetObserved();
		}
	}

	private static void FileActionHelperOnException(Exception exception) {
		AppLogger.Error(AppLogCategory.FileOps, "ShowInExplorer", exception, "调用系统资源管理器失败");
		NativeMessageBoxService.Error("发生错误，无法打开资源管理器", exception);
	}
}
