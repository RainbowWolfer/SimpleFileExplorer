using Microsoft.Win32;
using SimpleFileExplorer.Framework.Enums;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace SimpleFileExplorer.Framework.Services;

/// <summary>
/// 供自绘虚拟化文件列表与目录树使用的零绑定开销配色快照。
/// </summary>
public readonly record struct ExplorerPalette(
	Color Surface,
	Color RowAlternate,
	Color HeaderBackground,
	Color GridBorder,
	Color RowHover,
	Color RowSelected,
	Color RowSelectedInactive,
	Color SelectionMarqueeFill,
	Color SelectionMarqueeStroke,
	Color TextPrimary,
	Color TextSecondary,
	Color TextMuted,
	Color FolderIcon,
	Color Accent
);

/// <summary>
/// 深色 / 浅色 / 跟随系统主题热切换管理器：
/// 1. 原子替换 Application.Resources 中的主题色板字典；
/// 2. 同步 Windows 11 原生沉浸深色标题栏（DWMWA_USE_IMMERSIVE_DARK_MODE）；
/// 3. 暴露结构体快照供自绘虚拟化列表零分配取色。
/// </summary>
public sealed class ThemeManager : INotifyPropertyChanged {
	private static readonly Uri DarkUri;
	private static readonly Uri LightUri;

	public static ThemeManager Instance { get; }

	static ThemeManager() {
		// 确保在无 Application 实例的单元测试宿主中提前完成 WPF pack:// URI 协议注册
		_ = System.IO.Packaging.PackUriHelper.UriSchemePack;
		DarkUri = new Uri("pack://application:,,,/SimpleFileExplorer.Framework;component/Resources/Themes/Dark.xaml", UriKind.Absolute);
		LightUri = new Uri("pack://application:,,,/SimpleFileExplorer.Framework;component/Resources/Themes/Light.xaml", UriKind.Absolute);
		Instance = new ThemeManager();
	}

	public static readonly ExplorerPalette DarkPalette = new(
		Surface: Color.FromRgb(24, 26, 31),
		RowAlternate: Color.FromRgb(27, 30, 36),
		HeaderBackground: Color.FromRgb(32, 36, 44),
		GridBorder: Color.FromRgb(39, 43, 52),
		RowHover: Color.FromRgb(43, 48, 59),
		RowSelected: Color.FromRgb(30, 58, 95),
		RowSelectedInactive: Color.FromRgb(37, 42, 52),
		SelectionMarqueeFill: Color.FromArgb(52, 59, 130, 246),
		SelectionMarqueeStroke: Color.FromRgb(96, 165, 250),
		TextPrimary: Color.FromRgb(243, 244, 246),
		TextSecondary: Color.FromRgb(209, 213, 219),
		TextMuted: Color.FromRgb(110, 118, 129),
		FolderIcon: Color.FromRgb(245, 176, 65),
		Accent: Color.FromRgb(59, 130, 246)
	);

	public static readonly ExplorerPalette LightPalette = new(
		Surface: Color.FromRgb(255, 255, 255),
		RowAlternate: Color.FromRgb(250, 251, 253),
		HeaderBackground: Color.FromRgb(242, 244, 247),
		GridBorder: Color.FromRgb(228, 231, 236),
		RowHover: Color.FromRgb(230, 233, 239),
		RowSelected: Color.FromRgb(219, 234, 254),
		RowSelectedInactive: Color.FromRgb(234, 236, 239),
		SelectionMarqueeFill: Color.FromArgb(40, 37, 99, 235),
		SelectionMarqueeStroke: Color.FromRgb(37, 99, 235),
		TextPrimary: Color.FromRgb(17, 24, 39),
		TextSecondary: Color.FromRgb(52, 64, 84),
		TextMuted: Color.FromRgb(102, 112, 133),
		FolderIcon: Color.FromRgb(217, 138, 0),
		Accent: Color.FromRgb(37, 99, 235)
	);

	private ResourceDictionary? activeThemeDict;
	private ResourceDictionary? activePluginOverlayDict;
	private System.Collections.Generic.IReadOnlyDictionary<string, Color>? pluginDarkOverrides;
	private System.Collections.Generic.IReadOnlyDictionary<string, Color>? pluginLightOverrides;
	private bool hookedSystemEvents;
	private static int lastAppliedNativeMenuDarkState = -1;

	private enum PreferredAppMode {
		Default = 0,
		AllowDark = 1,
		ForceDark = 2,
		ForceLight = 3,
		Max = 4,
	}

	public AppTheme Theme { get; private set; } = AppTheme.Dark;
	public bool IsDark { get; private set; } = true;
	public ExplorerPalette Palette => IsDark ? DarkPalette : LightPalette;

	public event PropertyChangedEventHandler? PropertyChanged;
	public event Action? ThemeChanged;

	private ThemeManager() {
	}

	public static bool DetectSystemDark() {
		try {
			using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
			if (key?.GetValue("AppsUseLightTheme") is int useLight) {
				return useLight == 0;
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		return true;
	}

	public void SetTheme(AppTheme theme, bool force = false) {
		bool dark = theme switch {
			AppTheme.Dark => true,
			AppTheme.Light => false,
			_ => DetectSystemDark(),
		};

		bool changed = force || theme != Theme || dark != IsDark || activeThemeDict is null;
		Theme = theme;
		IsDark = dark;
		SyncNativeAppAndMenuTheme(forceFlush: changed);
		if (!changed) {
			return;
		}

		Application? app = Application.Current;
		if (app is not null) {
			Collection<ResourceDictionary> dicts = app.Resources.MergedDictionaries;
			string expectedToken = dark ? "/Themes/Dark.xaml" : "/Themes/Light.xaml";

			if (activeThemeDict is not null) {
				ResourceDictionary next = new() { Source = dark ? DarkUri : LightUri };
				int idx = dicts.IndexOf(activeThemeDict);
				if (idx >= 0) {
					dicts[idx] = next;
				} else {
					dicts.Insert(0, next);
				}
				activeThemeDict = next;
			} else {
				int existingIdx = -1;
				for (int i = 0; i < dicts.Count; i++) {
					string? src = dicts[i].Source?.OriginalString;
					if (src is not null && src.Contains("/Themes/", StringComparison.OrdinalIgnoreCase)) {
						existingIdx = i;
						break;
					}
				}
				if (existingIdx >= 0) {
					string? existingSrc = dicts[existingIdx].Source?.OriginalString;
					if (!force && existingSrc is not null && existingSrc.Contains(expectedToken, StringComparison.OrdinalIgnoreCase)) {
						activeThemeDict = dicts[existingIdx];
					} else {
						ResourceDictionary next = new() { Source = dark ? DarkUri : LightUri };
						dicts[existingIdx] = next;
						activeThemeDict = next;
					}
				} else {
					ResourceDictionary next = new() { Source = dark ? DarkUri : LightUri };
					dicts.Insert(0, next);
					activeThemeDict = next;
				}
			}

			ApplyPluginOverlayDictionaryLocked(app, dark);

			foreach (Window window in app.Windows) {
				ApplyWindowImmersiveDarkMode(window);
			}
		}

		PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Theme)));
		PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsDark)));
		ThemeChanged?.Invoke();
	}

	public bool HasActivePluginThemeOverrides =>
		(pluginDarkOverrides is not null && pluginDarkOverrides.Count > 0)
		|| (pluginLightOverrides is not null && pluginLightOverrides.Count > 0);

	public void ApplyPluginThemeOverrides(
		System.Collections.Generic.IReadOnlyDictionary<string, Color>? darkOverrides,
		System.Collections.Generic.IReadOnlyDictionary<string, Color>? lightOverrides
	) {
		pluginDarkOverrides = darkOverrides is not null && darkOverrides.Count > 0 ? darkOverrides : null;
		pluginLightOverrides = lightOverrides is not null && lightOverrides.Count > 0 ? lightOverrides : null;

		Application? app = Application.Current;
		if (app is not null) {
			ApplyPluginOverlayDictionaryLocked(app, IsDark);
		}
		ThemeChanged?.Invoke();
	}

	public void ClearPluginThemeOverrides() {
		if (pluginDarkOverrides is null && pluginLightOverrides is null && activePluginOverlayDict is null) {
			return;
		}
		pluginDarkOverrides = null;
		pluginLightOverrides = null;

		Application? app = Application.Current;
		if (app is not null && activePluginOverlayDict is not null) {
			_ = app.Resources.MergedDictionaries.Remove(activePluginOverlayDict);
		}
		activePluginOverlayDict = null;
		ThemeChanged?.Invoke();
	}

	private void ApplyPluginOverlayDictionaryLocked(Application app, bool dark) {
		Collection<ResourceDictionary> dicts = app.Resources.MergedDictionaries;
		if (activePluginOverlayDict is not null) {
			_ = dicts.Remove(activePluginOverlayDict);
			activePluginOverlayDict = null;
		}

		System.Collections.Generic.IReadOnlyDictionary<string, Color>? map = dark ? pluginDarkOverrides : pluginLightOverrides;
		if (map is null || map.Count == 0) {
			return;
		}

		ResourceDictionary overlay = [];
		foreach (System.Collections.Generic.KeyValuePair<string, Color> kv in map) {
			if (string.IsNullOrWhiteSpace(kv.Key)) {
				continue;
			}
			if (kv.Key.StartsWith("Brush.", StringComparison.Ordinal)) {
				SolidColorBrush brush = new(kv.Value);
				brush.Freeze();
				overlay[kv.Key] = brush;
			} else if (kv.Key.StartsWith("Color.", StringComparison.Ordinal)) {
				overlay[kv.Key] = kv.Value;
			}
		}

		if (overlay.Count == 0) {
			return;
		}

		int insertIdx = activeThemeDict is not null ? dicts.IndexOf(activeThemeDict) + 1 : 0;
		insertIdx = Math.Clamp(insertIdx, 0, dicts.Count);
		dicts.Insert(insertIdx, overlay);
		activePluginOverlayDict = overlay;
	}

	public AppTheme CycleNextTheme() {
		AppTheme next = Theme switch {
			AppTheme.Dark => AppTheme.Light,
			AppTheme.Light => AppTheme.System,
			_ => AppTheme.Dark,
		};
		SetTheme(next);
		AppSettingsService.Instance.Model.Theme = next;
		AppSettingsService.Instance.SaveSettings();
		return next;
	}

	public static void ApplyWindowImmersiveDarkMode(Window window) {
		nint hwnd = new WindowInteropHelper(window).Handle;
		if (hwnd == nint.Zero) {
			return;
		}
		bool isDark = Instance.IsDark;
		int useDark = isDark ? 1 : 0;
		_ = DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int));
		SyncNativeAppAndMenuTheme(hwnd, forceFlush: false);
	}

	/// <summary>
	/// 同步 Win32 进程级深浅色菜单主题（uxtheme.dll #133 / #135 / #136），
	/// 使原生系统右键菜单（IContextMenu / TrackPopupMenuEx）与窗口系统菜单始终遵循应用当前深浅主题。
	/// </summary>
	public static void SyncNativeAppAndMenuTheme(nint ownerHwnd = 0, bool forceFlush = false) {
		if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362)) {
			return;
		}

		bool isDark = Instance.IsDark;
		int desiredState = isDark ? 1 : 0;
		bool stateChanged = lastAppliedNativeMenuDarkState != desiredState;

		try {
			if (stateChanged || forceFlush) {
				PreferredAppMode targetMode = isDark ? PreferredAppMode.ForceDark : PreferredAppMode.ForceLight;
				_ = SetPreferredAppMode(targetMode);
				lastAppliedNativeMenuDarkState = desiredState;
			}

			if (ownerHwnd != 0) {
				_ = AllowDarkModeForWindow(ownerHwnd, isDark);
			}

			if (stateChanged || forceFlush || ownerHwnd != 0) {
				FlushMenuThemes();
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	public void EnsureSystemHook() {
		if (hookedSystemEvents) {
			return;
		}
		hookedSystemEvents = true;
		SystemEvents.UserPreferenceChanged += (_, e) => {
			if (e.Category == UserPreferenceCategory.General && Theme == AppTheme.System) {
				Dispatcher? dispatcher = Application.Current?.Dispatcher;
				if (dispatcher is not null) {
					_ = dispatcher.BeginInvoke(() => SetTheme(AppTheme.System));
				}
			}
		};
	}

	[DllImport("dwmapi.dll")]
	private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);

	[DllImport("uxtheme.dll", EntryPoint = "#133", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool AllowDarkModeForWindow(nint hWnd, [MarshalAs(UnmanagedType.Bool)] bool allow);

	[DllImport("uxtheme.dll", EntryPoint = "#135", SetLastError = true)]
	private static extern PreferredAppMode SetPreferredAppMode(PreferredAppMode appMode);

	[DllImport("uxtheme.dll", EntryPoint = "#136", SetLastError = true)]
	private static extern void FlushMenuThemes();
}
