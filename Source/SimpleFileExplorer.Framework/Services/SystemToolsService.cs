using Microsoft.Win32;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.Logging;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.Services;

public sealed record SystemToolActionResult(
	bool IsSuccess,
	string StatusMessage,
	string? ErrorMessage = null,
	int Win32ErrorCode = 0,
	bool WasCancelled = false
);

public sealed record NetworkDriveReconnectSummary(
	int TotalPersistent,
	int ReconnectedCount,
	int AlreadyConnectedCount,
	int FailedCount,
	IReadOnlyList<string> FailedDrives
);

public enum SpecialSystemFolderGroup : byte {
	AppDataAndConfig = 0,
	SystemAndTools = 1,
	StartMenuAndPublic = 2,
}

public sealed record SpecialSystemFolderEntry(
	string Id,
	string DisplayName,
	string FullPath,
	SpecialSystemFolderGroup Group,
	string SearchKeywords
);

public interface ISystemToolsService {
	SystemToolActionResult ShowMapNetworkDriveDialog(nint ownerHwnd);

	SystemToolActionResult ShowDisconnectNetworkDriveDialog(nint ownerHwnd);

	Task<SystemToolActionResult> DisconnectNetworkDriveAsync(string drivePath, bool force = false);

	Task<NetworkDriveReconnectSummary> ReconnectAllNetworkDrivesAsync(CancellationToken ct = default);

	IReadOnlyList<SpecialSystemFolderEntry> GetSpecialSystemFolders();

	SystemToolActionResult OpenWindowsSettings();

	SystemToolActionResult OpenControlPanel();

	SystemToolActionResult OpenWindowsToolsNative();

	SystemToolActionResult OpenAllControlPanelTasks();

	SystemToolActionResult OpenDiskManagement();

	SystemToolActionResult OpenNetworkNeighborhood();
}

/// <summary>
/// 系统工具与网络驱动器管理服务（映射/断开/重连持久网络驱动器，以及常用 Windows 系统入口）。
/// </summary>
public sealed class SystemToolsService : ISystemToolsService {
	public const int NoError = 0;
	public const int ErrorAlreadyAssigned = 85;
	public const int ErrorConnectionUnavail = 1201;
	public const int ErrorDeviceAlreadyRemembered = 1202;
	public const int ErrorNotConnected = 2250;
	public const int ErrorOpenFiles = 2401;
	public const int ErrorDeviceInUse = 2404;

	private const uint ResourceTypeDisk = 0x00000001u;
	private const uint ConnectUpdateProfile = 0x00000001u;
	private const int DialogCancelledResult = -1;
	private const int PerDriveReconnectTimeoutMs = 3000;

	public static SystemToolsService Instance { get; } = new();

	private sealed record PersistentNetworkDriveSpec(char Letter, string LocalName, string RemotePath, string? UserName);

	private enum SingleDriveReconnectOutcome : byte {
		AlreadyConnected = 0,
		Reconnected = 1,
		Failed = 2,
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct NetResource {
		public uint Scope;
		public uint Type;
		public uint DisplayType;
		public uint Usage;
		public string? LocalName;
		public string? RemoteName;
		public string? Comment;
		public string? Provider;
	}

	public static bool TryNormalizeDriveLetterName(string? rawPath, out string driveName) {
		driveName = string.Empty;
		if (string.IsNullOrWhiteSpace(rawPath)) {
			return false;
		}

		string trimmed = rawPath.Trim();
		if (trimmed.Length < 2 || !char.IsAsciiLetter(trimmed[0]) || trimmed[1] != ':') {
			return false;
		}

		if (trimmed.Length > 2 && trimmed[2] is not '\\' and not '/') {
			return false;
		}

		char upperLetter = char.ToUpperInvariant(trimmed[0]);
		driveName = $"{upperLetter}:";
		return true;
	}

	public static string FormatReconnectSummaryMessage(NetworkDriveReconnectSummary summary) {
		if (summary.TotalPersistent <= 0) {
			return "未发现已映射的持久网络驱动器";
		}

		if (summary.FailedCount == 0 && summary.ReconnectedCount == 0) {
			return $"全部 {summary.TotalPersistent} 个网络驱动器均已连接";
		}

		if (summary.FailedCount == 0) {
			return $"已重新连接 {summary.ReconnectedCount} 个网络驱动器（共 {summary.TotalPersistent} 个可用）";
		}

		string failedPart = summary.FailedDrives.Count > 0
			? $"（{string.Join("、", summary.FailedDrives)}）"
			: string.Empty;

		if (summary.ReconnectedCount == 0 && summary.AlreadyConnectedCount == 0) {
			return $"未能重新连接 {summary.FailedCount} 个网络驱动器{failedPart}";
		}

		return $"已重新连接 {summary.ReconnectedCount} 个，{summary.AlreadyConnectedCount} 个已连接，{summary.FailedCount} 个失败{failedPart}";
	}

	public SystemToolActionResult ShowMapNetworkDriveDialog(nint ownerHwnd) {
		try {
			int rc = WNetConnectionDialog(ownerHwnd, ResourceTypeDisk);
			if (rc == NoError) {
				return new SystemToolActionResult(true, "已映射网络驱动器");
			}
			if (rc == DialogCancelledResult) {
				return new SystemToolActionResult(true, string.Empty, WasCancelled: true);
			}
			string err = new Win32Exception(rc).Message;
			return new SystemToolActionResult(false, "映射网络驱动器失败", err, rc);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			AppLogService.Instance.Enqueue(AppLogSeverity.Error, AppLogCategory.FileSystem, $"WNetConnectionDialog 失败: {ex.Message}");
			return new SystemToolActionResult(false, "映射网络驱动器失败", ex.Message);
		}
	}

	public SystemToolActionResult ShowDisconnectNetworkDriveDialog(nint ownerHwnd) {
		try {
			int rc = WNetDisconnectDialog(ownerHwnd, ResourceTypeDisk);
			if (rc == NoError) {
				return new SystemToolActionResult(true, "已断开网络驱动器");
			}
			if (rc == DialogCancelledResult) {
				return new SystemToolActionResult(true, string.Empty, WasCancelled: true);
			}
			string err = new Win32Exception(rc).Message;
			return new SystemToolActionResult(false, "断开网络驱动器失败", err, rc);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			AppLogService.Instance.Enqueue(AppLogSeverity.Error, AppLogCategory.FileSystem, $"WNetDisconnectDialog 失败: {ex.Message}");
			return new SystemToolActionResult(false, "断开网络驱动器失败", ex.Message);
		}
	}

	public Task<SystemToolActionResult> DisconnectNetworkDriveAsync(string drivePath, bool force = false) {
		if (!TryNormalizeDriveLetterName(drivePath, out string driveName)) {
			return Task.FromResult(new SystemToolActionResult(false, "无效的驱动器盘符", $"无法识别网络驱动器盘符：{drivePath}"));
		}

		return Task.Run(() => {
			try {
				int rc = WNetCancelConnection2W(driveName, ConnectUpdateProfile, force);
				if (rc == NoError) {
					return new SystemToolActionResult(true, $"已断开网络驱动器 {driveName}");
				}
				if (rc == ErrorNotConnected) {
					return new SystemToolActionResult(false, $"网络驱动器 {driveName} 当前未连接", $"网络驱动器 {driveName} 当前未连接。", rc);
				}
				if (rc is ErrorOpenFiles or ErrorDeviceInUse) {
					return new SystemToolActionResult(false, $"网络驱动器 {driveName} 正被占用", $"网络驱动器 {driveName} 中仍有打开的文件或占用句柄。", rc);
				}
				string err = new Win32Exception(rc).Message;
				return new SystemToolActionResult(false, $"断开网络驱动器 {driveName} 失败", err, rc);
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				AppLogService.Instance.Enqueue(AppLogSeverity.Error, AppLogCategory.FileSystem, $"断开网络驱动器 {driveName} 失败: {ex.Message}");
				return new SystemToolActionResult(false, $"断开网络驱动器 {driveName} 失败", ex.Message);
			}
		});
	}

	public async Task<NetworkDriveReconnectSummary> ReconnectAllNetworkDrivesAsync(CancellationToken ct = default) {
		List<PersistentNetworkDriveSpec> specs = await Task.Run(ReadPersistentNetworkDrivesFromRegistry, ct);
		if (specs.Count == 0) {
			return new NetworkDriveReconnectSummary(0, 0, 0, 0, []);
		}

		Task<(string LocalName, SingleDriveReconnectOutcome Outcome)>[] tasks = new Task<(string, SingleDriveReconnectOutcome)>[specs.Count];
		for (int i = 0; i < specs.Count; i++) {
			PersistentNetworkDriveSpec spec = specs[i];
			tasks[i] = ReconnectSingleDriveWithTimeoutAsync(spec, ct);
		}

		(string LocalName, SingleDriveReconnectOutcome Outcome)[] results = await Task.WhenAll(tasks);

		int reconnected = 0;
		int alreadyConnected = 0;
		List<string> failed = [];

		foreach ((string localName, SingleDriveReconnectOutcome outcome) in results) {
			switch (outcome) {
				case SingleDriveReconnectOutcome.AlreadyConnected:
					alreadyConnected++;
					break;
				case SingleDriveReconnectOutcome.Reconnected:
					reconnected++;
					break;
				default:
					failed.Add(localName);
					break;
			}
		}

		failed.Sort(StringComparer.OrdinalIgnoreCase);
		return new NetworkDriveReconnectSummary(
			TotalPersistent: specs.Count,
			ReconnectedCount: reconnected,
			AlreadyConnectedCount: alreadyConnected,
			FailedCount: failed.Count,
			FailedDrives: failed
		);
	}

	public IReadOnlyList<SpecialSystemFolderEntry> GetSpecialSystemFolders() {
		List<SpecialSystemFolderEntry> result = new(18);
		HashSet<string> seenPaths = new(StringComparer.OrdinalIgnoreCase);

		void TryAdd(string id, string displayName, string? rawPath, SpecialSystemFolderGroup group, string keywords) {
			if (string.IsNullOrWhiteSpace(rawPath)) {
				return;
			}
			string normalized = FileSystem.ExplorerLocation.ResolveCanonicalLocalPathCasing(rawPath);
			if (normalized.Length == 0 || !Directory.Exists(normalized) || !seenPaths.Add(normalized)) {
				return;
			}
			result.Add(new SpecialSystemFolderEntry(id, displayName, normalized, group, keywords));
		}

		// 1. 应用数据与配置（现代 Windows 高频目录）
		TryAdd("appdata_roaming", "AppData (Roaming)", Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), SpecialSystemFolderGroup.AppDataAndConfig, "appdata roaming config 配置 存档");
		TryAdd("appdata_local", "AppData (Local)", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), SpecialSystemFolderGroup.AppDataAndConfig, "appdata local cache 缓存 日志");
		TryAdd("temp", "临时文件夹", Path.GetTempPath(), SpecialSystemFolderGroup.AppDataAndConfig, "temp tmp 临时");
		TryAdd("program_data", "ProgramData", Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), SpecialSystemFolderGroup.AppDataAndConfig, "programdata 全局配置");
		TryAdd("startup", "启动文件夹", Environment.GetFolderPath(Environment.SpecialFolder.Startup), SpecialSystemFolderGroup.AppDataAndConfig, "startup autostart 启动 自启 开机");
		TryAdd("common_startup", "公共启动文件夹", Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), SpecialSystemFolderGroup.AppDataAndConfig, "common startup 公共启动 全局自启");

		// 2. 系统与工具目录
		TryAdd("windows_tools", "Windows 工具", Environment.GetFolderPath(Environment.SpecialFolder.CommonAdminTools), SpecialSystemFolderGroup.SystemAndTools, "windows tools admin administrative 管理工具 事件 服务 注册表");
		TryAdd("program_files", "Program Files", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), SpecialSystemFolderGroup.SystemAndTools, "program files 程序文件 安装目录");
		TryAdd("program_files_x86", "Program Files (x86)", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), SpecialSystemFolderGroup.SystemAndTools, "program files x86 32位 程序文件");
		TryAdd("windows", "Windows 目录", Environment.GetFolderPath(Environment.SpecialFolder.Windows), SpecialSystemFolderGroup.SystemAndTools, "windows win 系统目录");
		string system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
		TryAdd("system32", "System32", system32, SpecialSystemFolderGroup.SystemAndTools, "system32 sys 系统文件夹 dll");
		if (!string.IsNullOrEmpty(system32)) {
			TryAdd("hosts_etc", "Hosts 目录", Path.Combine(system32, "drivers", "etc"), SpecialSystemFolderGroup.SystemAndTools, "hosts etc drivers 域名 网络");
		}
		TryAdd("fonts", "字体目录", Environment.GetFolderPath(Environment.SpecialFolder.Fonts), SpecialSystemFolderGroup.SystemAndTools, "fonts 字体");

		// 3. 开始菜单与公共目录
		TryAdd("start_menu_programs", "开始菜单程序", Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), SpecialSystemFolderGroup.StartMenuAndPublic, "start menu programs 开始菜单 程序快捷方式");
		TryAdd("sendto", "发送到", Environment.GetFolderPath(Environment.SpecialFolder.SendTo), SpecialSystemFolderGroup.StartMenuAndPublic, "sendto 发送到 右键");
		TryAdd("public_desktop", "公共桌面", Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), SpecialSystemFolderGroup.StartMenuAndPublic, "public desktop 公共桌面 所有用户");
		TryAdd("public_documents", "公共文档", Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments), SpecialSystemFolderGroup.StartMenuAndPublic, "public documents 公共文档 所有用户");

		return result;
	}

	public SystemToolActionResult OpenWindowsSettings() =>
		StartShellTarget("ms-settings:", null, "已打开 Windows 设置", "打开 Windows 设置失败");

	public SystemToolActionResult OpenControlPanel() =>
		StartShellTarget("control.exe", null, "已打开控制面板", "打开控制面板失败");

	public SystemToolActionResult OpenWindowsToolsNative() =>
		StartShellTarget("explorer.exe", "shell:::{D20EA4E1-3957-11d2-A40B-0C5020524153}", "已打开 Windows 工具", "打开 Windows 工具失败");

	public SystemToolActionResult OpenAllControlPanelTasks() =>
		StartShellTarget("explorer.exe", "shell:::{ED7BA470-8E54-465E-825C-99712043E01C}", "已打开所有控制面板任务", "打开所有控制面板任务失败");

	public SystemToolActionResult OpenDiskManagement() =>
		StartShellTarget("diskmgmt.msc", null, "已打开磁盘管理", "打开磁盘管理失败");

	public SystemToolActionResult OpenNetworkNeighborhood() =>
		StartShellTarget("explorer.exe", "shell:NetworkPlacesFolder", "已打开系统网络邻居", "打开系统网络邻居失败");

	private static SystemToolActionResult StartShellTarget(string fileName, string? arguments, string successMessage, string failureMessage) {
		try {
			ProcessStartInfo psi = new() {
				FileName = fileName,
				Arguments = arguments ?? string.Empty,
				UseShellExecute = true,
			};
			_ = Process.Start(psi);
			return new SystemToolActionResult(true, successMessage);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			AppLogService.Instance.Enqueue(AppLogSeverity.Error, AppLogCategory.FileSystem, $"{failureMessage} ({fileName}): {ex.Message}");
			return new SystemToolActionResult(false, failureMessage, ex.Message);
		}
	}

	private static List<PersistentNetworkDriveSpec> ReadPersistentNetworkDrivesFromRegistry() {
		List<PersistentNetworkDriveSpec> list = [];
		try {
			using RegistryKey? networkKey = Registry.CurrentUser.OpenSubKey("Network");
			if (networkKey is null) {
				return list;
			}

			foreach (string subKeyName in networkKey.GetSubKeyNames()) {
				if (subKeyName.Length != 1 || !char.IsAsciiLetter(subKeyName[0])) {
					continue;
				}
				try {
					using RegistryKey? driveKey = networkKey.OpenSubKey(subKeyName);
					if (driveKey is null) {
						continue;
					}
					if (driveKey.GetValue("RemotePath") is not string remotePath || string.IsNullOrWhiteSpace(remotePath)) {
						continue;
					}
					string? userName = driveKey.GetValue("UserName") as string;
					if (string.IsNullOrWhiteSpace(userName)) {
						userName = null;
					}
					char letter = char.ToUpperInvariant(subKeyName[0]);
					list.Add(new PersistentNetworkDriveSpec(letter, $"{letter}:", remotePath.Trim(), userName));
				} catch (Exception ex) {
					Debug.WriteLine(ex);
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		list.Sort((a, b) => a.Letter.CompareTo(b.Letter));
		return list;
	}

	private static async Task<(string LocalName, SingleDriveReconnectOutcome Outcome)> ReconnectSingleDriveWithTimeoutAsync(
		PersistentNetworkDriveSpec spec,
		CancellationToken ct
	) {
		Task<SingleDriveReconnectOutcome> worker = Task.Run(() => TryReconnectSingleDrive(spec), ct);
		Task delay = Task.Delay(PerDriveReconnectTimeoutMs, ct);
		Task completed = await Task.WhenAny(worker, delay);
		if (ReferenceEquals(completed, worker)) {
			try {
				return (spec.LocalName, await worker);
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				return (spec.LocalName, SingleDriveReconnectOutcome.Failed);
			}
		}

		return (spec.LocalName, SingleDriveReconnectOutcome.Failed);
	}

	private static SingleDriveReconnectOutcome TryReconnectSingleDrive(PersistentNetworkDriveSpec spec) {
		try {
			string rootPath = $"{spec.Letter}:\\";
			int connState = QueryConnectionState(spec.LocalName);
			if (connState == NoError && Directory.Exists(rootPath)) {
				return SingleDriveReconnectOutcome.AlreadyConnected;
			}

			if (connState == ErrorConnectionUnavail && Directory.Exists(rootPath)) {
				return SingleDriveReconnectOutcome.Reconnected;
			}

			NetResource netResource = new() {
				Type = ResourceTypeDisk,
				LocalName = spec.LocalName,
				RemoteName = spec.RemotePath,
			};
			int addRc = WNetAddConnection2W(ref netResource, null, spec.UserName, 0u);
			if (addRc == NoError) {
				return SingleDriveReconnectOutcome.Reconnected;
			}
			if (addRc is ErrorAlreadyAssigned or ErrorDeviceAlreadyRemembered && Directory.Exists(rootPath)) {
				return connState == NoError
					? SingleDriveReconnectOutcome.AlreadyConnected
					: SingleDriveReconnectOutcome.Reconnected;
			}
			return SingleDriveReconnectOutcome.Failed;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return SingleDriveReconnectOutcome.Failed;
		}
	}

	private static int QueryConnectionState(string localName) {
		int capacity = 512;
		StringBuilder sb = new(capacity);
		return WNetGetConnectionW(localName, sb, ref capacity);
	}

	[DllImport("mpr.dll", CharSet = CharSet.Unicode)]
	private static extern int WNetConnectionDialog(nint hwnd, uint dwType);

	[DllImport("mpr.dll", CharSet = CharSet.Unicode)]
	private static extern int WNetDisconnectDialog(nint hwnd, uint dwType);

	[DllImport("mpr.dll", CharSet = CharSet.Unicode)]
	private static extern int WNetCancelConnection2W(
		string lpName,
		uint dwFlags,
		[MarshalAs(UnmanagedType.Bool)] bool fForce
	);

	[DllImport("mpr.dll", CharSet = CharSet.Unicode)]
	private static extern int WNetAddConnection2W(
		ref NetResource lpNetResource,
		string? lpPassword,
		string? lpUserName,
		uint dwFlags
	);

	[DllImport("mpr.dll", CharSet = CharSet.Unicode)]
	private static extern int WNetGetConnectionW(
		string lpLocalName,
		StringBuilder lpRemoteName,
		ref int lpnLength
	);
}
