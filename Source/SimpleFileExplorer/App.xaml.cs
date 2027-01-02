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
using SimpleFileExplorer.Strings;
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

			ServicePool.Initialize();
			AppSettingsModel settings = AppSettingsService.Instance.Model;

			string? cliLangOverride = LocalizationManager.ExtractLanguageOverrideFromArgs(startupArgs);
			LocalizationManager.Initialize(
				appBaseDirectory: AppDomain.CurrentDomain.BaseDirectory,
				userDataDirectory: FolderConfig.LocalAppFolder,
				configuredLanguageCode: settings.Language,
				cliOverrideCode: cliLangOverride
			);
			CultureInfo activeCulture = LocalizationManager.ActiveCulture;
			CultureInfo.DefaultThreadCurrentUICulture = activeCulture;
			CultureInfo.DefaultThreadCurrentCulture = activeCulture;
			CultureInfo.CurrentUICulture = activeCulture;
			CultureInfo.CurrentCulture = activeCulture;
			FrameworkElement.LanguageProperty.OverrideMetadata(
				typeof(FrameworkElement),
				new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(activeCulture.IetfLanguageTag))
			);

			AppLogService.Instance.EnableDiskOutput(FolderConfig.LoggingFolder, FolderConfig.DebugFolder, prefix: "sfe");
			AppLogService.Instance.ApplyConfiguration(settings.LogVerbosity, settings.EnabledLogCategories, settings.LogRetentionDays);

			foreach (string langWarn in LocalizationManager.LoadWarnings) {
				AppLogger.Warn(AppLogCategory.Lifecycle, langWarn);
			}

			AppLogger.Info(
				AppLogCategory.Lifecycle,
				$"App startup: {AppConfig.AppDisplayName} v{AppManagerEx.Instance.AppVersion.FullVersion} ({AppConfig.BuildMode}) | PID={Environment.ProcessId}, Arch={RuntimeInformation.ProcessArchitecture}, OS=\"{RuntimeInformation.OSDescription}\", Runtime=\"{RuntimeInformation.FrameworkDescription}\", Theme={settings.Theme}, Language={LocalizationManager.ActiveLanguageCode} (Configured={LocalizationManager.ConfiguredLanguageCode}, CliOverride={LocalizationManager.CliOverrideLanguageCode ?? "none"}), Verbosity={settings.LogVerbosity}, Categories=0x{(uint)settings.EnabledLogCategories:X2}, Args=[{string.Join(", ", startupArgs)}]"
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
			AppLogger.Info(AppLogCategory.Lifecycle, $"Received external args via single-instance pipe: [{string.Join(", ", args)}]");
			ExplorerWindowManager.Instance.HandleExternalArgs(args);
		});
	}

	public void RestartPreservingSession() {
		if (AppManagerEx.Instance.IsShuttingDown) {
			return;
		}

		string? processPath = Environment.ProcessPath;
		if (string.IsNullOrWhiteSpace(processPath)) {
			AppLogger.Warn(AppLogCategory.Lifecycle, "Cannot restart application: Environment.ProcessPath is unavailable.");
			return;
		}

		AppLogger.Info(AppLogCategory.Lifecycle, "Restarting application while preserving current tab session...");
		ExplorerWindowManager.Instance.SaveActiveSessionForRestart();

		// Release single-instance mutex before spawning the replacement process so it acquires primary ownership cleanly.
		singleInstance?.Dispose();

		try {
			ProcessStartInfo psi = new() {
				FileName = processPath,
				UseShellExecute = false,
				WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory,
			};
#if DEBUG
			if (AppManagerEx.Instance.IsIsolatedVerifySession) {
				psi.ArgumentList.Add("--isolated-verify");
			}
#endif
			_ = Process.Start(psi);
		} catch (Exception ex) {
			AppLogger.Error(AppLogCategory.Lifecycle, "Restart", ex, "Failed to launch replacement process during restart");
			return;
		}

		TotalShutdown();
	}

	public void TotalShutdown() {
		if (AppManagerEx.Instance.IsShuttingDown) {
			return;
		}
		AppManagerEx.Instance.IsShuttingDown = true;

		AppLogger.Info(
			AppLogCategory.Lifecycle,
			$"App shutdown initiated (PID={Environment.ProcessId}, KeepNtfsIndexerResident={AppSettingsService.Instance.Model.KeepNtfsIndexerResident})"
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
				AppLogger.Warn(AppLogCategory.NtfsAndMeta, "Failed to stop NTFS indexer daemon during shutdown", ex);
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
		AppLogger.Info(AppLogCategory.Lifecycle, "App shutdown cleanup finished; flushing and closing log service");
		AppLogService.Instance.Dispose();
		singleInstance?.Dispose();

		foreach (Window window in Windows.OfType<Window>().ToArray()) {
			window.CloseSafe();
		}
		MainWindow?.CloseSafe();

		Shutdown(0);
	}

	private void HandleFatalException(string flag, Exception ex) {
		AppLogger.Fatal(AppLogCategory.Lifecycle, flag, ex, "Unhandled fatal error occurred");
		NativeMessageBoxService.Error(ex.ToString(), AppStrings.App_FatalErrorTitle);
		TotalShutdown();
	}

	private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e) {
		if (AppManagerEx.Instance.IsRelease) {
			e.Handled = true;
			HandleFatalException("DispatcherUnhandled", e.Exception);
		} else {
			AppLogger.Fatal(AppLogCategory.Lifecycle, "DispatcherUnhandled", e.Exception, "Unhandled exception on UI dispatcher thread");
		}
	}

	private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e) {
		if (e.ExceptionObject is Exception ex) {
			if (AppManagerEx.Instance.IsRelease) {
				HandleFatalException("AppDomainUnhandled", ex);
			} else {
				AppLogger.Fatal(AppLogCategory.Lifecycle, "AppDomainUnhandled", ex, $"Unhandled AppDomain exception (IsTerminating={e.IsTerminating})");
			}
		}
	}

	private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e) {
		AppLogger.Error(AppLogCategory.Lifecycle, "UnobservedTask", e.Exception, "Unobserved background task exception");
		if (AppManagerEx.Instance.IsRelease) {
			e.SetObserved();
		}
	}

	private static void FileActionHelperOnException(Exception exception) {
		AppLogger.Error(AppLogCategory.FileOps, "ShowInExplorer", exception, "Failed to invoke system Explorer");
		NativeMessageBoxService.Error(AppStrings.App_OpenExplorerFailed, exception);
	}
}
