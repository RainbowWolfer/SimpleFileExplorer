using SimpleFileExplorer.Framework.Services;
using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace SimpleFileExplorer.Framework.Controls;

public class WindowBase : Window {
	private const int WmSetIcon = 0x0080;
	private const int IconSmall = 0;
	private const int IconBig = 1;
	private const uint ImageIcon = 1;
	private const uint LrShared = 0x00008000;
	private const int SmCxIcon = 11;
	private const int SmCyIcon = 12;
	private const int SmCxSmIcon = 49;
	private const int SmCySmIcon = 50;
	private static readonly nint IdiApplication = new(32512);
	private static readonly nint FirstIconResourceId = new(1);

	public nint WindowHandle { get; private set; }
	public HwndSource? HwndSource { get; private set; }

	static WindowBase() {
		DefaultStyleKeyProperty.OverrideMetadata(typeof(WindowBase), new FrameworkPropertyMetadata(typeof(Window)));
	}

	public Window? CenterToOwner {
		get => (Window?)GetValue(CenterToOwnerProperty);
		set => SetValue(CenterToOwnerProperty, value);
	}

	public static readonly DependencyProperty CenterToOwnerProperty = DependencyProperty.Register(
		nameof(CenterToOwner),
		typeof(Window),
		typeof(WindowBase),
		new PropertyMetadata(null)
	);

	public ResizeMode? MyResizeMode { get; set; }

	public WindowBase() {
	}

	protected override void OnMouseDown(MouseButtonEventArgs e) {
		base.OnMouseDown(e);

		if (Content is FrameworkElement frameworkElement) {
			_ = frameworkElement.Focus();
		}
	}

	protected override void OnSourceInitialized(EventArgs e) {
		base.OnSourceInitialized(e);

		WindowHandle = new WindowInteropHelper(this).Handle;
		HwndSource = HwndSource.FromHwnd(WindowHandle);

		ThemeManager.ApplyWindowImmersiveDarkMode(this);
		ApplyDpiMatchedNativeIcon();

		if (CenterToOwner is not null) {
			double ownerLeft = CenterToOwner.Left;
			double ownerTop = CenterToOwner.Top;
			double ownerWidth = CenterToOwner.ActualWidth;
			double ownerHeight = CenterToOwner.ActualHeight;

			Left = ownerLeft + ((ownerWidth - ActualWidth) / 2);
			Top = ownerTop + ((ownerHeight - ActualHeight) / 2);
		}

		if (MyResizeMode is not null) {
			ResizeMode = MyResizeMode.Value;
		}
	}

	protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi) {
		base.OnDpiChanged(oldDpi, newDpi);
		ApplyDpiMatchedNativeIcon();
	}

	private void ApplyDpiMatchedNativeIcon() {
		if (Icon is not null) {
			return;
		}

		nint hwnd = new WindowInteropHelper(this).Handle;
		if (hwnd == 0) {
			return;
		}

		nint hModule = GetModuleHandleW(null);
		if (hModule == 0) {
			return;
		}

		DpiScale dpiScale = VisualTreeHelper.GetDpi(this);
		uint dpi = (uint)Math.Max(96, Math.Round(96.0 * dpiScale.DpiScaleX));

		int smallW = GetSystemMetricsForDpi(SmCxSmIcon, dpi);
		int smallH = GetSystemMetricsForDpi(SmCySmIcon, dpi);
		int bigW = GetSystemMetricsForDpi(SmCxIcon, dpi);
		int bigH = GetSystemMetricsForDpi(SmCyIcon, dpi);

		nint hSmallIcon = LoadNativeIconFrame(hModule, smallW, smallH);
		if (hSmallIcon != 0) {
			_ = SendMessageW(hwnd, WmSetIcon, new nint(IconSmall), hSmallIcon);
		}

		nint hBigIcon = LoadNativeIconFrame(hModule, bigW, bigH);
		if (hBigIcon != 0) {
			_ = SendMessageW(hwnd, WmSetIcon, new nint(IconBig), hBigIcon);
		}
	}

	private static nint LoadNativeIconFrame(nint hModule, int width, int height) {
		nint hIcon = LoadImageW(hModule, IdiApplication, ImageIcon, width, height, LrShared);
		if (hIcon == 0) {
			hIcon = LoadImageW(hModule, FirstIconResourceId, ImageIcon, width, height, LrShared);
		}
		return hIcon;
	}

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern nint GetModuleHandleW(string? lpModuleName);

	[DllImport("user32.dll", SetLastError = true)]
	private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern nint LoadImageW(nint hInst, nint name, uint type, int cx, int cy, uint fuLoad);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern nint SendMessageW(nint hWnd, int msg, nint wParam, nint lParam);
}
