using RW.Base.WPF;
using SimpleFileExplorer.Services;
using SimpleFileExplorer.ViewModels;
using SimpleFileExplorer.Views;
using System;
using System.Collections.Generic;
using System.Windows;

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

	private ExplorerWindowManager() {
	}

	public MainWindow CreateInitialWindow(IReadOnlyList<string> startupArgs) {
		string? initialPath = ExtractFirstValidArgument(startupArgs);
		MainWindowViewModel vm = MainWindowViewModel.CreateForInitialSession(initialPath);
		MainWindow window = RegisterWindow(new MainWindow(vm, restoreWindowPlacement: true));
		return window;
	}

	public MainWindow CreateAndShowWindow(string? initialPath = null) {
		MainWindowViewModel vm = MainWindowViewModel.CreateSingleTab(initialPath);
		MainWindow window = RegisterWindow(new MainWindow(vm, restoreWindowPlacement: false));
		OffsetSecondaryWindow(window);
		window.Show();
		_ = window.Activate();
		return window;
	}

	public MainWindow CreateWindowFromTransferredTab(ExplorerTabViewModel transferredTab) {
		ArgumentNullException.ThrowIfNull(transferredTab);
		MainWindowViewModel vm = MainWindowViewModel.CreateWithAdoptedTab(transferredTab);
		MainWindow window = RegisterWindow(new MainWindow(vm, restoreWindowPlacement: false));
		OffsetSecondaryWindow(window);
		window.Show();
		_ = window.Activate();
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

		if (Application.Current is not null) {
			Application.Current.MainWindow = window;
		}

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
			if (Application.Current is not null) {
				Application.Current.MainWindow = window;
			}
		}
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

		if (openWindows.Count == 0 && Application.Current is ApplicationBase appBase && !appBase.AppManager.IsShuttingDown) {
			appBase.TotalShutdown();
		}
	}

	private static string? ExtractFirstValidArgument(IReadOnlyList<string>? args) {
		if (args is null || args.Count == 0) {
			return null;
		}
		foreach (string raw in args) {
			if (!string.IsNullOrWhiteSpace(raw)) {
				return raw.Trim().Trim('"');
			}
		}
		return null;
	}
}
