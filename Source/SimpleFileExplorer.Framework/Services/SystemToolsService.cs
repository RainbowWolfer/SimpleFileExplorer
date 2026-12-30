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

public interface ISystemToolsService {
	SystemToolActionResult ShowMapNetworkDriveDialog(nint ownerHwnd);

	SystemToolActionResult ShowDisconnectNetworkDriveDialog(nint ownerHwnd);

	Task<SystemToolActionResult> DisconnectNetworkDriveAsync(string drivePath, bool force = false);

	Task<NetworkDriveReconnectSummary> ReconnectAllNetworkDrivesAsync(CancellationToken ct = default);

	SystemToolActionResult OpenWindowsSettings();

	SystemToolActionResult OpenControlPanel();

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

	public SystemToolActionResult OpenWindowsSettings() =>
		StartShellTarget("ms-settings:", null, "已打开 Windows 设置", "打开 Windows 设置失败");

	public SystemToolActionResult OpenControlPanel() =>
		StartShellTarget("control.exe", null, "已打开控制面板", "打开控制面板失败");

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
