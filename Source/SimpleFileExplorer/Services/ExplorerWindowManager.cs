using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.ViewModels;
using SimpleFileExplorer.Views;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace SimpleFileExplorer.Services;

/// <summary>
/// 单进程多窗口协同、标签页跨窗弹出与外部命名管道路径投递管理器。
/// </summary>
public sealed class ExplorerWindowManager {
	public static ExplorerWindowManager Instance { get; } = new();

	private readonly List<MainWindow> openWindows = [];

	public IReadOnlyList<MainWindow> OpenWindows => openWindows;

	public MainWindow? LastActiveWindow { get; private set; }

	public int WindowCount => openWindows.Count;

	public event Action? WindowsChanged;

	private ExplorerWindowManager() => ExplorerSelfHandleCoordinator.RegisterUiReleaseHandler(ReleaseHandlesAcrossAllWindowsAsync);

	public bool IsDirectoryViewedInAnyOpenTab(string localDirectoryPath, ExplorerTabViewModel? excludingTab = null) {
		if (string.IsNullOrWhiteSpace(localDirectoryPath)) {
			return false;
		}
		string norm = ExplorerLocation.NormalizeLocalPath(localDirectoryPath);
		foreach (MainWindow win in openWindows) {
			if (win.DataContext is MainWindowViewModel vm) {
				foreach (ExplorerTabViewModel tab in vm.Tabs) {
					if (ReferenceEquals(tab, excludingTab)) {
						continue;
					}
					if (tab.CurrentLocation.Kind == LocationKind.LocalPath
						&& string.Equals(tab.CurrentLocation.Path, norm, StringComparison.OrdinalIgnoreCase)) {
						return true;
					}
				}
			}
		}
		return false;
	}

	private async Task<Action?> ReleaseHandlesAcrossAllWindowsAsync(
		IReadOnlyList<string> normalizedTargets,
		bool suspendWatchers
	) {
		if (openWindows.Count == 0 || normalizedTargets is null || normalizedTargets.Count == 0) {
			return null;
		}

		Dispatcher? uiDispatcher = Application.Current?.Dispatcher;
		if (uiDispatcher is null || uiDispatcher.HasShutdownStarted) {
			return null;
		}

		if (uiDispatcher.CheckAccess()) {
			return ReleaseHandlesAcrossAllWindowsOnUi(normalizedTargets, suspendWatchers, uiDispatcher);
		}

		DispatcherOperation<Action?> op = uiDispatcher.InvokeAsync(
			() => ReleaseHandlesAcrossAllWindowsOnUi(normalizedTargets, suspendWatchers, uiDispatcher),
			DispatcherPriority.Send
		);
		Task finished = await Task.WhenAny(op.Task, Task.Delay(500)).ConfigureAwait(false);
		return ReferenceEquals(finished, op.Task) ? await op.Task.ConfigureAwait(false) : null;
	}

	private Action? ReleaseHandlesAcrossAllWindowsOnUi(
		IReadOnlyList<string> normalizedTargets,
		bool suspendWatchers,
		Dispatcher uiDispatcher
	) {
		List<Action> resumeCallbacks = [];
		for (int i = 0; i < openWindows.Count; i++) {
			if (openWindows[i].DataContext is MainWindowViewModel vm) {
				Action? resume = vm.ReleaseSelfHandlesForPathsOnUi(normalizedTargets, suspendWatchers);
				if (resume is not null) {
					resumeCallbacks.Add(resume);
				}
			}
		}

		if (resumeCallbacks.Count == 0) {
			return null;
		}

		AppLogger.Debug(
			AppLogCategory.FileOps,
			$"Released in-process file handles across windows: targets={normalizedTargets.Count}, matchedWindows={resumeCallbacks.Count}/{openWindows.Count}, suspendWatchers={suspendWatchers}"
		);

		return () => {
			void InvokeAll() {
				for (int i = 0; i < resumeCallbacks.Count; i++) {
					resumeCallbacks[i]();
				}
			}

			if (uiDispatcher.HasShutdownStarted) {
				return;
			}
			if (uiDispatcher.CheckAccess()) {
				InvokeAll();
			} else {
				_ = uiDispatcher.BeginInvoke(InvokeAll, DispatcherPriority.Normal);
			}
		};
	}

	public MainWindow CreateInitialWindow(IReadOnlyList<string> startupArgs) {
		string? initialPath = ExtractFirstValidArgument(startupArgs);
#if DEBUG
		if (AppManagerEx.Instance.IsIsolatedVerifySession) {
			MainWindowViewModel isolatedVm = MainWindowViewModel.CreateSingleTab(initialPath);
			MainWindow isolatedWindow = RegisterWindow(new MainWindow(isolatedVm, restoreWindowPlacement: false) {
				ShowActivated = false,
				WindowStartupLocation = WindowStartupLocation.Manual,
				Left = 48.0,
				Top = 48.0,
				Width = 1160.0,
				Height = 780.0,
			});
			ConfigureCloakedVerifyWindow(isolatedWindow);
			AppLogger.Info(AppLogCategory.Lifecycle, $"Created isolated verification main window: path=\"{initialPath ?? ExplorerLocation.ThisPc.CanonicalAddress}\"");
			return isolatedWindow;
		}
#endif
		MainWindowViewModel vm = MainWindowViewModel.CreateForInitialSession(initialPath);
		MainWindow window = RegisterWindow(new MainWindow(vm, restoreWindowPlacement: true));
		AppLogger.Info(AppLogCategory.Lifecycle, $"Created main window #1: initialArg=\"{initialPath ?? "(session-restore)"}\", tabs={vm.Tabs.Count}");
		return window;
	}

#if DEBUG
	private static void ConfigureCloakedVerifyWindow(MainWindow window) {
		window.SourceInitialized += (_, _) => {
			nint hwnd = new WindowInteropHelper(window).Handle;
			if (hwnd == 0) {
				return;
			}
			const int GwlExStyle = -20;
			const int WsExToolWindow = 0x00000080;
			const int WsExNoActivate = 0x08000000;
			const int DwmwaCloak = 13;

			nint exStyle = GetWindowLongPtrW(hwnd, GwlExStyle);
			_ = SetWindowLongPtrW(hwnd, GwlExStyle, exStyle | WsExToolWindow | WsExNoActivate);
			int cloakVal = 1;
			_ = DwmSetWindowAttribute(hwnd, DwmwaCloak, ref cloakVal, sizeof(int));

			HwndSource? src = HwndSource.FromHwnd(hwnd);
			src?.AddHook(static (nint _, int msg, nint _, nint lParam, ref bool _) => {
				const int WmWindowPosChanging = 0x0046;
				const uint SwpNoActivate = 0x0010;
				if (msg == WmWindowPosChanging && lParam != 0) {
					unsafe {
						NativeWindowPos* wp = (NativeWindowPos*)lParam;
						wp->flags |= SwpNoActivate;
					}
				}
				return 0;
			});
		};
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct NativeWindowPos {
		public nint hwnd;
		public nint hwndInsertAfter;
		public int x;
		public int y;
		public int cx;
		public int cy;
		public uint flags;
	}

	[DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
	private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

	[DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
	private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

	[DllImport("dwmapi.dll")]
	private static extern int DwmSetWindowAttribute(nint hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);
#endif

	public MainWindow CreateAndShowWindow(string? initialPath = null) {
		MainWindowViewModel vm = MainWindowViewModel.CreateSingleTab(initialPath);
		MainWindow window = RegisterWindow(new MainWindow(vm, restoreWindowPlacement: false));
		OffsetSecondaryWindow(window);
		window.Show();
		_ = window.Activate();
		AppLogger.Info(AppLogCategory.Lifecycle, $"Created standalone main window #{openWindows.Count}: path=\"{initialPath ?? ExplorerLocation.ThisPc.CanonicalAddress}\"");
		return window;
	}

	public MainWindow CreateWindowFromTransferredTab(ExplorerTabViewModel transferredTab) {
		ArgumentNullException.ThrowIfNull(transferredTab);
		MainWindowViewModel vm = MainWindowViewModel.CreateWithAdoptedTab(transferredTab);
		MainWindow window = RegisterWindow(new MainWindow(vm, restoreWindowPlacement: false));
		OffsetSecondaryWindow(window);
		window.Show();
		_ = window.Activate();
		AppLogger.Info(AppLogCategory.Lifecycle, $"Created window #{openWindows.Count} from detached tab: location=\"{transferredTab.CurrentLocation.CanonicalAddress}\"");
		return window;
	}

	public void HandleExternalArgs(IReadOnlyList<string> args) {
		string? targetPath = ExtractFirstValidArgument(args);
		MainWindow? targetWindow = LastActiveWindow ?? (openWindows.Count > 0 ? openWindows[^1] : null);

		if (targetWindow is null) {
			_ = CreateAndShowWindow(targetPath);
			return;
		}

		if (targetWindow.WindowState == WindowState.Minimized) {
			targetWindow.WindowState = WindowState.Normal;
		}
		_ = targetWindow.Activate();

		if (targetPath is not null && targetWindow.DataContext is MainWindowViewModel vm) {
			vm.HandleExternalPathRequest(targetPath);
		}
	}

	/// <summary>
	/// 当单窗口内完成了新建、重命名、复制、移动、删除或撤销重做后，广播至同进程其他已打开的窗口刷新受影响目录。
	/// </summary>
	internal void BroadcastDirectoriesChanged(IReadOnlyList<string> affectedDirectories, MainWindowViewModel? initiator = null) {
		if (affectedDirectories is null || affectedDirectories.Count == 0) {
			return;
		}

		foreach (MainWindow win in openWindows) {
			if (win.DataContext is MainWindowViewModel vm && !ReferenceEquals(vm, initiator)) {
				_ = vm.RefreshAffectedDirectoriesAsync(affectedDirectories);
			}
		}
	}

	private MainWindow RegisterWindow(MainWindow window) {
		MainWindow? previousActive = LastActiveWindow;
		openWindows.Add(window);
		LastActiveWindow = window;

		Application.Current?.MainWindow = window;

		// 若刚注册的是新建子窗口，暂时保留 previousActive 的坐标供 OffsetSecondaryWindow 参考
		window.Tag = previousActive;
		window.Activated += Window_Activated;
		window.Closed += Window_Closed;

		WindowsChanged?.Invoke();
		return window;
	}

	private static void OffsetSecondaryWindow(MainWindow window) {
		if (window.Tag is MainWindow anchor && anchor != window) {
			Rect workArea = SystemParameters.WorkArea;
			double baseLeft = anchor.WindowState == WindowState.Maximized ? workArea.Left + 40.0 : anchor.Left;
			double baseTop = anchor.WindowState == WindowState.Maximized ? workArea.Top + 40.0 : anchor.Top;
			double nextLeft = Math.Min(baseLeft + 28.0, Math.Max(workArea.Left, workArea.Right - window.Width));
			double nextTop = Math.Min(baseTop + 28.0, Math.Max(workArea.Top, workArea.Bottom - window.Height));
			window.WindowStartupLocation = WindowStartupLocation.Manual;
			window.Left = nextLeft;
			window.Top = nextTop;
		}
		window.Tag = null;
	}

	private void Window_Activated(object? sender, EventArgs e) {
		if (sender is MainWindow window) {
			LastActiveWindow = window;
			Application.Current?.MainWindow = window;
		}
	}

	internal void TransferClosingWindowTabsToRemainingWindow(MainWindow closingWindow) {
		if (openWindows.Count <= 1
			|| AppManagerEx.Instance.IsShuttingDown
			|| closingWindow.DataContext is not MainWindowViewModel closingVm) {
			return;
		}

		MainWindow? targetWindow = LastActiveWindow is not null
			&& !ReferenceEquals(LastActiveWindow, closingWindow)
			&& openWindows.Contains(LastActiveWindow)
				? LastActiveWindow
				: null;

		if (targetWindow is null) {
			for (int i = openWindows.Count - 1; i >= 0; i--) {
				if (!ReferenceEquals(openWindows[i], closingWindow)) {
					targetWindow = openWindows[i];
					break;
				}
			}
		}

		if (targetWindow?.DataContext is MainWindowViewModel targetVm) {
			List<ClosedTabSnapshot> exported = closingVm.ExportClosableSnapshotsForWindowClose();
			if (exported.Count > 0) {
				targetVm.AdoptClosedTabSnapshots(exported);
			}
		}
	}

	internal void SaveActiveSessionForRestart() {
		MainWindow? primary = LastActiveWindow ?? (openWindows.Count > 0 ? openWindows[^1] : null);
		primary?.PersistFullWindowSessionNow();
	}

	private void Window_Closed(object? sender, EventArgs e) {
		if (sender is not MainWindow window) {
			return;
		}

		window.Activated -= Window_Activated;
		window.Closed -= Window_Closed;
		_ = openWindows.Remove(window);

		if (LastActiveWindow == window) {
			LastActiveWindow = openWindows.Count > 0 ? openWindows[^1] : null;
		}

		if (Application.Current is not null && LastActiveWindow is not null) {
			Application.Current.MainWindow = LastActiveWindow;
		}

		WindowsChanged?.Invoke();
		AppLogger.Info(AppLogCategory.Lifecycle, $"Main window closed, remainingWindows={openWindows.Count}");

		if (openWindows.Count == 0 && Application.Current is App app && !AppManagerEx.Instance.IsShuttingDown) {
			app.TotalShutdown();
		}
	}

	private static string? ExtractFirstValidArgument(IReadOnlyList<string>? args) {
		if (args is null || args.Count == 0) {
			return null;
		}
		for (int i = 0; i < args.Count; i++) {
			string raw = args[i];
			if (string.IsNullOrWhiteSpace(raw)) {
				continue;
			}
			string trimmed = raw.Trim().Trim('"');
			if (string.Equals(trimmed, "--lang", StringComparison.OrdinalIgnoreCase)) {
				i++;
				continue;
			}
			if (trimmed.StartsWith("--", StringComparison.Ordinal)) {
				continue;
			}
			return trimmed;
		}
		return null;
	}
}
