using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Strings;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.NtfsIndex;

public enum NtfsWindowsServiceState : byte {
	NotInstalled = 0,
	Stopped = 1,
	StartPending = 2,
	StopPending = 3,
	Running = 4,
	Other = 5,
}

public readonly record struct NtfsWindowsServiceInfo(
	bool IsInstalled,
	NtfsWindowsServiceState State,
	int ProcessId,
	string BinaryPathName,
	bool IsStagedCopy
) {
	public static NtfsWindowsServiceInfo NotInstalledInfo { get; } = new(
		IsInstalled: false,
		State: NtfsWindowsServiceState.NotInstalled,
		ProcessId: 0,
		BinaryPathName: string.Empty,
		IsStagedCopy: false
	);
}

/// <summary>
/// 零第三方依赖原生 Win32 SCM Windows 服务管理器与宿主（对标 Everything Service）：
/// 1. 非管理员权限 UI 可直接零 UAC 查询服务安装状态、运行态与 PID；
/// 2. 正式安装目录（如 Program Files）就地注册服务；开发态（bin\Debug / bin\Release）自动暂存隔离副本到 %ProgramData% 再注册，彻底避免锁定 VS 编译输出；
/// 3. 服务本体以 LocalSystem 静默运行于 Session 0，开机延迟自启，彻底告别每次重启弹 UAC。
/// </summary>
public static class NtfsWindowsServiceManager {
	public const string ServiceName = "SimpleFileExplorerNtfsIndex";
	public const string ServiceDisplayName = "Simple File Explorer NTFS Index Service";
	public static string ServiceDescription => AppStrings.Ntfs_ServiceDescription;

	public static string StagedServiceDirectory => Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
		"RainbowWolfer",
		"SimpleFileExplorer",
		"IndexService"
	);

	public static bool IsCurrentProcessElevated() {
		try {
			using WindowsIdentity identity = WindowsIdentity.GetCurrent();
			WindowsPrincipal principal = new(identity);
			return principal.IsInRole(WindowsBuiltInRole.Administrator);
		} catch {
			return false;
		}
	}

	public static bool ShouldStageServiceBinary(string exePath) {
		if (string.IsNullOrWhiteSpace(exePath)) {
			return false;
		}
		string norm = exePath.Replace('/', '\\');
		if (norm.Contains(@"\bin\Debug\", StringComparison.OrdinalIgnoreCase)
			|| norm.Contains(@"\bin\Release\", StringComparison.OrdinalIgnoreCase)
			|| norm.Contains(@"\obj\", StringComparison.OrdinalIgnoreCase)) {
			return true;
		}

		// UNC 路径、可移动磁盘、映射网络盘或 subst 虚拟盘在 Session 0 LocalSystem 下不可见或易掉线，均需暂存到本地 ProgramData
		if (norm.StartsWith(@"\\", StringComparison.Ordinal)) {
			return true;
		}

		if (norm.Length >= 2 && norm[1] == ':' && char.IsAsciiLetter(norm[0])) {
			string driveName = norm[..2];
			if (IsSubstDrive(driveName)) {
				return true;
			}
			try {
				DriveInfo drive = new(driveName);
				if (drive.DriveType is not DriveType.Fixed) {
					return true;
				}
			} catch {
				// 单元测试可能传入本机不存在的盘符（如虚拟固定盘路径），忽略查询异常
			}
		}

		return false;
	}

	private static bool IsSubstDrive(string driveName) {
		try {
			char[] buffer = new char[512];
			uint len = QueryDosDeviceW(driveName, buffer, (uint)buffer.Length);
			if (len > 0) {
				string target = new(buffer, 0, (int)Math.Min(len, (uint)buffer.Length));
				return target.StartsWith(@"\??\", StringComparison.Ordinal);
			}
		} catch {
		}
		return false;
	}

	public static NtfsWindowsServiceInfo QueryServiceInfo() {
		nint scm = OpenSCManagerW(null, null, ScManagerConnect);
		if (scm == 0) {
			return NtfsWindowsServiceInfo.NotInstalledInfo;
		}

		try {
			nint svc = OpenServiceW(scm, ServiceName, ServiceQueryStatus | ServiceQueryConfig);
			if (svc == 0) {
				return NtfsWindowsServiceInfo.NotInstalledInfo;
			}

			try {
				NtfsWindowsServiceState state = NtfsWindowsServiceState.Other;
				int pid = 0;
				SERVICE_STATUS_PROCESS ssp = default;
				int structSize = Marshal.SizeOf<SERVICE_STATUS_PROCESS>();
				nint buf = Marshal.AllocHGlobal(structSize);
				try {
					if (QueryServiceStatusEx(svc, ScStatusProcessInfo, buf, (uint)structSize, out uint _)) {
						ssp = Marshal.PtrToStructure<SERVICE_STATUS_PROCESS>(buf);
						pid = (int)ssp.dwProcessId;
						state = ssp.dwCurrentState switch {
							ServiceStopped => NtfsWindowsServiceState.Stopped,
							ServiceStartPending => NtfsWindowsServiceState.StartPending,
							ServiceStopPending => NtfsWindowsServiceState.StopPending,
							ServiceRunning => NtfsWindowsServiceState.Running,
							_ => NtfsWindowsServiceState.Other,
						};
					}
				} finally {
					Marshal.FreeHGlobal(buf);
				}

				string binPath = QueryServiceBinaryPath(svc);
				bool isStaged = !string.IsNullOrEmpty(binPath)
					&& binPath.Contains(StagedServiceDirectory, StringComparison.OrdinalIgnoreCase);

				return new NtfsWindowsServiceInfo(
					IsInstalled: true,
					State: state,
					ProcessId: pid,
					BinaryPathName: binPath,
					IsStagedCopy: isStaged
				);
			} finally {
				_ = CloseServiceHandle(svc);
			}
		} finally {
			_ = CloseServiceHandle(scm);
		}
	}

	public static bool InstallOrUpdateAndStart(string sourceExePath, out string errorMessage) {
		errorMessage = string.Empty;
		if (string.IsNullOrWhiteSpace(sourceExePath) || !File.Exists(sourceExePath)) {
			errorMessage = AppStrings.Ntfs_SvcErr_ExeNotFound;
			return false;
		}

		// 若已安装旧服务，先优雅停止以便安全更新二进制（特别是暂存目录覆盖）
		_ = StopInstalledService(out _);

		string targetExePath = sourceExePath;
		if (ShouldStageServiceBinary(sourceExePath)) {
			if (!TryStageRuntimeBinaries(sourceExePath, out string stagedExe, out string stageErr)) {
				errorMessage = stageErr;
				return false;
			}
			targetExePath = stagedExe;
		}

		string binCommandLine = $"\"{targetExePath}\" {NtfsIndexIpcProtocol.WindowsServiceArgFlag}";

		nint scm = OpenSCManagerW(null, null, ScManagerAllAccess);
		if (scm == 0) {
			int err = Marshal.GetLastWin32Error();
			errorMessage = LocalizationManager.Format(nameof(AppStrings.Ntfs_SvcErr_OpenScmAdminFormat), "Unable to open Windows Service Manager (Win32 Error {0}). Run as administrator.", err);
			return false;
		}

		try {
			nint svc = OpenServiceW(scm, ServiceName, ServiceAllAccess);
			if (svc == 0) {
				svc = CreateServiceW(
					scm,
					ServiceName,
					ServiceDisplayName,
					ServiceAllAccess,
					ServiceWin32OwnProcess,
					ServiceAutoStart,
					ServiceErrorNormal,
					binCommandLine,
					null,
					0,
					null,
					null, // LocalSystem
					null
				);
				if (svc == 0) {
					int err = Marshal.GetLastWin32Error();
					errorMessage = LocalizationManager.Format(nameof(AppStrings.Ntfs_SvcErr_CreateFormat), "Failed to create Windows service (Win32 Error {0}).", err);
					return false;
				}
			} else {
				if (!ChangeServiceConfigW(
					svc,
					ServiceWin32OwnProcess,
					ServiceAutoStart,
					ServiceErrorNormal,
					binCommandLine,
					null,
					0,
					null,
					null,
					null,
					ServiceDisplayName
				)) {
					int err = Marshal.GetLastWin32Error();
					_ = CloseServiceHandle(svc);
					errorMessage = LocalizationManager.Format(nameof(AppStrings.Ntfs_SvcErr_UpdateConfigFormat), "Failed to update Windows service configuration (Win32 Error {0}).", err);
					return false;
				}
			}

			try {
				ConfigureServiceDescriptionAndDelayedStart(svc);
				if (!StartServiceHandleAndWait(svc, out errorMessage)) {
					return false;
				}
				return true;
			} finally {
				_ = CloseServiceHandle(svc);
			}
		} finally {
			_ = CloseServiceHandle(scm);
		}
	}

	public static bool UninstallService(out string errorMessage) {
		errorMessage = string.Empty;
		NtfsWindowsServiceInfo before = QueryServiceInfo();
		bool wasStaged = before.IsStagedCopy;

		nint scm = OpenSCManagerW(null, null, ScManagerAllAccess);
		if (scm == 0) {
			int err = Marshal.GetLastWin32Error();
			errorMessage = LocalizationManager.Format(nameof(AppStrings.Ntfs_SvcErr_OpenScmFormat), "Unable to open Windows Service Manager (Win32 Error {0}).", err);
			return false;
		}

		try {
			nint svc = OpenServiceW(scm, ServiceName, ServiceAllAccess);
			if (svc == 0) {
				if (wasStaged) {
					TryCleanupStagedDirectory();
				}
				return true;
			}

			try {
				_ = StopServiceHandleAndWait(svc, timeoutMs: 8000);
				if (!DeleteService(svc)) {
					int err = Marshal.GetLastWin32Error();
					if (err != ErrorServiceMarkedForDelete) {
						errorMessage = LocalizationManager.Format(nameof(AppStrings.Ntfs_SvcErr_DeleteFormat), "Failed to uninstall Windows service (Win32 Error {0}).", err);
						return false;
					}
				}
			} finally {
				_ = CloseServiceHandle(svc);
			}
		} finally {
			_ = CloseServiceHandle(scm);
		}

		if (wasStaged || Directory.Exists(StagedServiceDirectory)) {
			Thread.Sleep(250);
			TryCleanupStagedDirectory();
		}
		return true;
	}

	public static bool StartInstalledService(out string errorMessage) {
		errorMessage = string.Empty;
		nint scm = OpenSCManagerW(null, null, ScManagerConnect);
		if (scm == 0) {
			int err = Marshal.GetLastWin32Error();
			errorMessage = LocalizationManager.Format(nameof(AppStrings.Ntfs_SvcErr_ConnectScmFormat), "Unable to connect to Windows Service Manager (Win32 Error {0}).", err);
			return false;
		}

		try {
			nint svc = OpenServiceW(scm, ServiceName, ServiceStart | ServiceQueryStatus);
			if (svc == 0) {
				errorMessage = AppStrings.Ntfs_SvcErr_NotInstalled;
				return false;
			}

			try {
				return StartServiceHandleAndWait(svc, out errorMessage);
			} finally {
				_ = CloseServiceHandle(svc);
			}
		} finally {
			_ = CloseServiceHandle(scm);
		}
	}

	public static bool StopInstalledService(out string errorMessage) {
		errorMessage = string.Empty;
		nint scm = OpenSCManagerW(null, null, ScManagerConnect);
		if (scm == 0) {
			int err = Marshal.GetLastWin32Error();
			errorMessage = LocalizationManager.Format(nameof(AppStrings.Ntfs_SvcErr_ConnectScmFormat), "Unable to connect to Windows Service Manager (Win32 Error {0}).", err);
			return false;
		}

		try {
			nint svc = OpenServiceW(scm, ServiceName, ServiceStop | ServiceQueryStatus);
			if (svc == 0) {
				return true;
			}

			try {
				if (!StopServiceHandleAndWait(svc, timeoutMs: 8000)) {
					errorMessage = AppStrings.Ntfs_SvcErr_StopTimeout;
					return false;
				}
				return true;
			} finally {
				_ = CloseServiceHandle(svc);
			}
		} finally {
			_ = CloseServiceHandle(scm);
		}
	}

	/// <summary>
	/// 供 UI 进程以 UAC 提权执行一次性服务管理命令（--ntfs-service-install / uninstall / start / stop）。
	/// </summary>
	public static async Task<(bool Success, int ExitCode)> RunElevatedServiceControlCommandAsync(
		string cliFlag,
		CancellationToken cancellationToken = default
	) {
		string? exePath = Environment.ProcessPath;
		if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) {
			return (false, -1);
		}

		if (IsCurrentProcessElevated()) {
			int directExit = ExecuteServiceControlCommandInProcess(cliFlag, exePath);
			return (directExit == 0, directExit);
		}

		try {
			ProcessStartInfo psi = new(exePath) {
				Arguments = cliFlag,
				UseShellExecute = true,
				Verb = "runas",
				WindowStyle = ProcessWindowStyle.Hidden,
				WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
			};
			using Process? proc = Process.Start(psi);
			if (proc is null) {
				return (false, -1);
			}
			await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
			return (proc.ExitCode == 0, proc.ExitCode);
		} catch (Win32Exception ex) {
			AppLogger.Warn(AppLogCategory.NtfsAndMeta, $"Elevated service control command {cliFlag} cancelled or failed (NativeErrorCode={ex.NativeErrorCode})", ex);
			return (false, ex.NativeErrorCode);
		} catch (Exception ex) {
			AppLogger.Error(AppLogCategory.NtfsAndMeta, "ElevatedServiceControl", ex, $"Elevated service control command {cliFlag} threw an exception");
			return (false, -1);
		}
	}

	internal static int ExecuteServiceControlCommandInProcess(string cliFlag, string sourceExePath) {
		bool ok;
		string err;
		if (string.Equals(cliFlag, NtfsIndexIpcProtocol.ServiceInstallArgFlag, StringComparison.OrdinalIgnoreCase)) {
			ok = InstallOrUpdateAndStart(sourceExePath, out err);
		} else if (string.Equals(cliFlag, NtfsIndexIpcProtocol.ServiceUninstallArgFlag, StringComparison.OrdinalIgnoreCase)) {
			ok = UninstallService(out err);
		} else if (string.Equals(cliFlag, NtfsIndexIpcProtocol.ServiceStartArgFlag, StringComparison.OrdinalIgnoreCase)) {
			ok = StartInstalledService(out err);
		} else if (string.Equals(cliFlag, NtfsIndexIpcProtocol.ServiceStopArgFlag, StringComparison.OrdinalIgnoreCase)) {
			ok = StopInstalledService(out err);
		} else {
			return 2;
		}

		if (!ok) {
			Debug.WriteLine($"NTFS Service CLI ({cliFlag}) failed: {err}");
			return 1;
		}
		return 0;
	}

	// ==================== 原生 Windows Service (SCM) 运行宿主 ====================

	private static ServiceMainDelegate? rootedServiceMain;
	private static ServiceHandlerExDelegate? rootedServiceHandler;
	private static nint activeServiceStatusHandle;
	private static CancellationTokenSource? activeServiceStopCts;
	private static ManualResetEventSlim? activeServiceStoppedEvent;
	private static uint activeServiceCheckPoint;

	internal static int RunAsWindowsServiceBlocking() {
		rootedServiceMain = OnScmServiceMain;
		nint namePtr = Marshal.StringToHGlobalUni(ServiceName);
		try {
			SERVICE_TABLE_ENTRYW[] table = [
				new() {
					lpServiceName = namePtr,
					lpServiceProc = Marshal.GetFunctionPointerForDelegate(rootedServiceMain),
				},
				new() {
					lpServiceName = 0,
					lpServiceProc = 0,
				},
			];

			if (!StartServiceCtrlDispatcherW(table)) {
				int err = Marshal.GetLastWin32Error();
				Debug.WriteLine($"StartServiceCtrlDispatcherW failed with Win32 error {err}");
				return err == 0 ? 1 : err;
			}
			return 0;
		} finally {
			Marshal.FreeHGlobal(namePtr);
			rootedServiceMain = null;
			rootedServiceHandler = null;
		}
	}

	private static void OnScmServiceMain(uint argc, nint argv) {
		rootedServiceHandler = OnScmServiceControl;
		activeServiceStatusHandle = RegisterServiceCtrlHandlerExW(ServiceName, rootedServiceHandler, 0);
		if (activeServiceStatusHandle == 0) {
			return;
		}

		activeServiceCheckPoint = 0;
		ReportScmState(ServiceStartPending, controlsAccepted: 0, waitHintMs: 5000);

		using CancellationTokenSource stopCts = new();
		using ManualResetEventSlim finishedEvent = new(initialState: false);
		activeServiceStopCts = stopCts;
		activeServiceStoppedEvent = finishedEvent;

		Task hostTask = Task.Run(() => {
			try {
				NtfsIndexerDaemonHost.RunServicePipelineBlocking(stopCts.Token);
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			} finally {
				finishedEvent.Set();
			}
		});

		ReportScmState(ServiceRunning, ServiceAcceptStop | ServiceAcceptShutdown, waitHintMs: 0);

		finishedEvent.Wait();
		try {
			_ = hostTask.Wait(2000);
		} catch {
		}

		activeServiceStopCts = null;
		activeServiceStoppedEvent = null;
		ReportScmState(ServiceStopped, controlsAccepted: 0, waitHintMs: 0);
	}

	private static uint OnScmServiceControl(uint dwControl, uint dwEventType, nint lpEventData, nint lpContext) {
		switch (dwControl) {
			case ServiceControlStop:
			case ServiceControlShutdown:
				ReportScmState(ServiceStopPending, controlsAccepted: 0, waitHintMs: 5000);
				try {
					activeServiceStopCts?.Cancel();
				} catch {
				}
				return 0;
			case ServiceControlInterrogate:
				return 0;
			default:
				return ErrorCallNotImplemented;
		}
	}

	private static void ReportScmState(uint currentState, uint controlsAccepted, uint waitHintMs) {
		if (activeServiceStatusHandle == 0) {
			return;
		}
		uint checkPoint = currentState is ServiceRunning or ServiceStopped
			? 0u
			: Interlocked.Increment(ref activeServiceCheckPoint);
		SERVICE_STATUS status = new() {
			dwServiceType = ServiceWin32OwnProcess,
			dwCurrentState = currentState,
			dwControlsAccepted = controlsAccepted,
			dwWin32ExitCode = 0,
			dwServiceSpecificExitCode = 0,
			dwCheckPoint = checkPoint,
			dwWaitHint = waitHintMs,
		};
		_ = SetServiceStatus(activeServiceStatusHandle, ref status);
	}

	// ==================== 内部辅助：暂存隔离与 SCM 工具 ====================

	private static bool TryStageRuntimeBinaries(string sourceExePath, out string stagedExePath, out string errorMessage) {
		stagedExePath = string.Empty;
		errorMessage = string.Empty;
		string? sourceDir = Path.GetDirectoryName(sourceExePath);
		if (string.IsNullOrEmpty(sourceDir) || !Directory.Exists(sourceDir)) {
			errorMessage = AppStrings.Ntfs_SvcErr_InvalidSourceDir;
			return false;
		}

		try {
			string stageDir = StagedServiceDirectory;
			_ = Directory.CreateDirectory(stageDir);

			foreach (string file in Directory.EnumerateFiles(sourceDir)) {
				string name = Path.GetFileName(file);
				string ext = Path.GetExtension(name);
				if (string.Equals(ext, ".pdb", StringComparison.OrdinalIgnoreCase)
					|| name.StartsWith("MAX.MCP.", StringComparison.OrdinalIgnoreCase)
					|| name.StartsWith("WpfVisualTreeMcp.", StringComparison.OrdinalIgnoreCase)) {
					continue;
				}
				if (string.Equals(ext, ".exe", StringComparison.OrdinalIgnoreCase)
					|| string.Equals(ext, ".dll", StringComparison.OrdinalIgnoreCase)
					|| string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase)) {
					File.Copy(file, Path.Combine(stageDir, name), overwrite: true);
				}
			}

			string runtimesSrc = Path.Combine(sourceDir, "runtimes");
			if (Directory.Exists(runtimesSrc)) {
				CopyDirectoryFiltered(runtimesSrc, Path.Combine(stageDir, "runtimes"));
			}

			stagedExePath = Path.Combine(stageDir, Path.GetFileName(sourceExePath));
			return File.Exists(stagedExePath);
		} catch (Exception ex) {
			errorMessage = LocalizationManager.Format(nameof(AppStrings.Ntfs_SvcErr_CopyFilesFormat), "Failed to copy isolated service runtime files: {0}", ex.Message);
			return false;
		}
	}

	private static void CopyDirectoryFiltered(string srcDir, string dstDir) {
		_ = Directory.CreateDirectory(dstDir);
		foreach (string file in Directory.EnumerateFiles(srcDir)) {
			if (string.Equals(Path.GetExtension(file), ".pdb", StringComparison.OrdinalIgnoreCase)) {
				continue;
			}
			File.Copy(file, Path.Combine(dstDir, Path.GetFileName(file)), overwrite: true);
		}
		foreach (string sub in Directory.EnumerateDirectories(srcDir)) {
			CopyDirectoryFiltered(sub, Path.Combine(dstDir, Path.GetFileName(sub)));
		}
	}

	private static void TryCleanupStagedDirectory() {
		try {
			if (Directory.Exists(StagedServiceDirectory)) {
				Directory.Delete(StagedServiceDirectory, recursive: true);
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private static void ConfigureServiceDescriptionAndDelayedStart(nint svc) {
		nint descPtr = Marshal.StringToHGlobalUni(ServiceDescription);
		try {
			SERVICE_DESCRIPTIONW desc = new() { lpDescription = descPtr };
			nint descStruct = Marshal.AllocHGlobal(Marshal.SizeOf<SERVICE_DESCRIPTIONW>());
			try {
				Marshal.StructureToPtr(desc, descStruct, fDeleteOld: false);
				_ = ChangeServiceConfig2W(svc, ServiceConfigDescription, descStruct);
			} finally {
				Marshal.FreeHGlobal(descStruct);
			}
		} finally {
			Marshal.FreeHGlobal(descPtr);
		}

		SERVICE_DELAYED_AUTO_START_INFO delayed = new() { fDelayedAutostart = 1 };
		nint delayedPtr = Marshal.AllocHGlobal(Marshal.SizeOf<SERVICE_DELAYED_AUTO_START_INFO>());
		try {
			Marshal.StructureToPtr(delayed, delayedPtr, fDeleteOld: false);
			_ = ChangeServiceConfig2W(svc, ServiceConfigDelayedAutoStartInfo, delayedPtr);
		} finally {
			Marshal.FreeHGlobal(delayedPtr);
		}
	}

	private static bool StartServiceHandleAndWait(nint svc, out string errorMessage) {
		errorMessage = string.Empty;
		if (!StartServiceW(svc, 0, 0)) {
			int err = Marshal.GetLastWin32Error();
			if (err != ErrorServiceAlreadyRunning) {
				errorMessage = LocalizationManager.Format(nameof(AppStrings.Ntfs_SvcErr_StartFormat), "Failed to start Windows service (Win32 Error {0}).", err);
				return false;
			}
		}

		Stopwatch sw = Stopwatch.StartNew();
		while (sw.ElapsedMilliseconds < 8000) {
			if (QueryServiceState(svc) == ServiceRunning) {
				return true;
			}
			Thread.Sleep(120);
		}
		return QueryServiceState(svc) == ServiceRunning;
	}

	private static bool StopServiceHandleAndWait(nint svc, int timeoutMs) {
		if (QueryServiceState(svc) == ServiceStopped) {
			return true;
		}
		SERVICE_STATUS status = default;
		_ = ControlService(svc, ServiceControlStop, ref status);

		Stopwatch sw = Stopwatch.StartNew();
		while (sw.ElapsedMilliseconds < timeoutMs) {
			if (QueryServiceState(svc) == ServiceStopped) {
				return true;
			}
			Thread.Sleep(120);
		}
		return QueryServiceState(svc) == ServiceStopped;
	}

	private static uint QueryServiceState(nint svc) {
		int structSize = Marshal.SizeOf<SERVICE_STATUS_PROCESS>();
		nint buf = Marshal.AllocHGlobal(structSize);
		try {
			if (QueryServiceStatusEx(svc, ScStatusProcessInfo, buf, (uint)structSize, out uint _)) {
				SERVICE_STATUS_PROCESS ssp = Marshal.PtrToStructure<SERVICE_STATUS_PROCESS>(buf);
				return ssp.dwCurrentState;
			}
		} finally {
			Marshal.FreeHGlobal(buf);
		}
		return 0;
	}

	private static string QueryServiceBinaryPath(nint svc) {
		_ = QueryServiceConfigW(svc, 0, 0, out uint needed);
		if (needed is 0 or > 65536) {
			return string.Empty;
		}
		nint buf = Marshal.AllocHGlobal((int)needed);
		try {
			if (QueryServiceConfigW(svc, buf, needed, out uint _)) {
				QUERY_SERVICE_CONFIGW cfg = Marshal.PtrToStructure<QUERY_SERVICE_CONFIGW>(buf);
				return cfg.lpBinaryPathName != 0 ? (Marshal.PtrToStringUni(cfg.lpBinaryPathName) ?? string.Empty) : string.Empty;
			}
		} finally {
			Marshal.FreeHGlobal(buf);
		}
		return string.Empty;
	}

	// ==================== Win32 SCM P/Invoke ====================

	private const uint ScManagerConnect = 0x0001u;
	private const uint ScManagerAllAccess = 0xF003Fu;
	private const uint ServiceQueryConfig = 0x0001u;
	private const uint ServiceQueryStatus = 0x0004u;
	private const uint ServiceStart = 0x0010u;
	private const uint ServiceStop = 0x0020u;
	private const uint ServiceAllAccess = 0xF01FFu;

	private const uint ServiceWin32OwnProcess = 0x00000010u;
	private const uint ServiceAutoStart = 0x00000002u;
	private const uint ServiceErrorNormal = 0x00000001u;
	private const uint ServiceConfigDescription = 1u;
	private const uint ServiceConfigDelayedAutoStartInfo = 3u;

	private const int ScStatusProcessInfo = 0;
	private const uint ServiceStopped = 1u;
	private const uint ServiceStartPending = 2u;
	private const uint ServiceStopPending = 3u;
	private const uint ServiceRunning = 4u;

	private const uint ServiceControlStop = 1u;
	private const uint ServiceControlInterrogate = 4u;
	private const uint ServiceControlShutdown = 5u;

	private const uint ServiceAcceptStop = 0x00000001u;
	private const uint ServiceAcceptShutdown = 0x00000004u;

	private const int ErrorServiceAlreadyRunning = 1056;
	private const int ErrorServiceMarkedForDelete = 1072;
	private const uint ErrorCallNotImplemented = 120u;

	[UnmanagedFunctionPointer(CallingConvention.StdCall)]
	private delegate void ServiceMainDelegate(uint dwArgc, nint lpszArgv);

	[UnmanagedFunctionPointer(CallingConvention.StdCall)]
	private delegate uint ServiceHandlerExDelegate(uint dwControl, uint dwEventType, nint lpEventData, nint lpContext);

	[StructLayout(LayoutKind.Sequential)]
	private struct SERVICE_TABLE_ENTRYW {
		public nint lpServiceName;
		public nint lpServiceProc;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct SERVICE_STATUS {
		public uint dwServiceType;
		public uint dwCurrentState;
		public uint dwControlsAccepted;
		public uint dwWin32ExitCode;
		public uint dwServiceSpecificExitCode;
		public uint dwCheckPoint;
		public uint dwWaitHint;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct SERVICE_STATUS_PROCESS {
		public uint dwServiceType;
		public uint dwCurrentState;
		public uint dwControlsAccepted;
		public uint dwWin32ExitCode;
		public uint dwServiceSpecificExitCode;
		public uint dwCheckPoint;
		public uint dwWaitHint;
		public uint dwProcessId;
		public uint dwServiceFlags;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct QUERY_SERVICE_CONFIGW {
		public uint dwServiceType;
		public uint dwStartType;
		public uint dwErrorControl;
		public nint lpBinaryPathName;
		public nint lpLoadOrderGroup;
		public uint dwTagId;
		public nint lpDependencies;
		public nint lpServiceStartName;
		public nint lpDisplayName;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct SERVICE_DESCRIPTIONW {
		public nint lpDescription;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct SERVICE_DELAYED_AUTO_START_INFO {
		public int fDelayedAutostart;
	}

	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern nint OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern nint OpenServiceW(nint hSCManager, string lpServiceName, uint dwDesiredAccess);

	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern nint CreateServiceW(
		nint hSCManager,
		string lpServiceName,
		string lpDisplayName,
		uint dwDesiredAccess,
		uint dwServiceType,
		uint dwStartType,
		uint dwErrorControl,
		string lpBinaryPathName,
		string? lpLoadOrderGroup,
		nint lpdwTagId,
		string? lpDependencies,
		string? lpServiceStartName,
		string? lpPassword
	);

	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool ChangeServiceConfigW(
		nint hService,
		uint dwServiceType,
		uint dwStartType,
		uint dwErrorControl,
		string? lpBinaryPathName,
		string? lpLoadOrderGroup,
		nint lpdwTagId,
		string? lpDependencies,
		string? lpServiceStartName,
		string? lpPassword,
		string? lpDisplayName
	);

	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool ChangeServiceConfig2W(nint hService, uint dwInfoLevel, nint lpInfo);

	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool StartServiceW(nint hService, uint dwNumServiceArgs, nint lpServiceArgVectors);

	[DllImport("advapi32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool ControlService(nint hService, uint dwControl, ref SERVICE_STATUS lpServiceStatus);

	[DllImport("advapi32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool DeleteService(nint hService);

	[DllImport("advapi32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool QueryServiceStatusEx(
		nint hService,
		int infoLevel,
		nint lpBuffer,
		uint cbBufSize,
		out uint pcbBytesNeeded
	);

	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool QueryServiceConfigW(
		nint hService,
		nint lpServiceConfig,
		uint cbBufSize,
		out uint pcbBytesNeeded
	);

	[DllImport("advapi32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool CloseServiceHandle(nint hSCObject);

	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool StartServiceCtrlDispatcherW(SERVICE_TABLE_ENTRYW[] lpServiceStartTable);

	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern nint RegisterServiceCtrlHandlerExW(
		string lpServiceName,
		ServiceHandlerExDelegate lpHandlerProc,
		nint lpContext
	);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern uint QueryDosDeviceW(string lpDeviceName, [Out] char[] lpTargetPath, uint ucchMax);

	[DllImport("advapi32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool SetServiceStatus(nint hServiceStatus, ref SERVICE_STATUS lpServiceStatus);
}
