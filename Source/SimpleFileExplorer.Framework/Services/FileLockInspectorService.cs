using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.Services;

public enum LockingAppKind : byte {
	Unknown = 0,
	GuiWindow = 1,
	Console = 2,
	Service = 3,
	ExplorerShell = 4,
	CriticalSystem = 5,
}

public sealed record LockingProcessInfo(
	int ProcessId,
	long ProcessStartTimeFileTime,
	string ProcessName,
	string DisplayTitle,
	string? ExecutablePath,
	string? ServiceShortName,
	LockingAppKind Kind,
	bool IsCurrentProcess,
	bool IsCriticalSystem,
	IReadOnlyList<string> LockedTargetSamples
) {
	public bool CanTerminate => !IsCurrentProcess && !IsCriticalSystem && ProcessId > 4;
}

public sealed record ProcessTerminationSummary(
	int RequestedCount,
	int TerminatedCount,
	IReadOnlyList<string> FailedMessages
) {
	public bool AllSucceeded => FailedMessages.Count == 0 && TerminatedCount == RequestedCount;
}

public interface IFileLockInspectorService {
	bool HasImmediateDeleteSharingViolation(IReadOnlyList<string> targetPaths);

	bool IsLikelyLockHResult(int hResult);

	Task<IReadOnlyList<LockingProcessInfo>> InspectLocksAsync(
		IReadOnlyList<string> targetPaths,
		CancellationToken cancellationToken = default
	);

	Task<ProcessTerminationSummary> TerminateProcessesAsync(
		IReadOnlyList<LockingProcessInfo> processes,
		CancellationToken cancellationToken = default
	);
}

/// <summary>
/// 基于 Windows Restart Manager (<c>rstrtmgr.dll</c>) 与内核轻量句柄探测的文件占用检查与安全解锁服务：
/// 1. 针对文件夹自动展开内部子文件分批注册至 Restart Manager，并叠加运行中进程可执行映像路径扫描；
/// 2. 通过 <c>PROCESS_QUERY_LIMITED_INFORMATION</c> + <c>QueryFullProcessImageNameW</c> 无异常跨位数获取进程路径与创建时间；
/// 3. 结束占用进程前严格校验进程启动时间戳（<c>FILETIME</c>），彻底杜绝 PID 复用误杀。
/// </summary>
public sealed class FileLockInspectorService : IFileLockInspectorService {
	private const int MaxExpandedFilesPerInspection = 512;
	private const int RmRegisterBatchSize = 64;
	private const int ErrorMoreData = 234;
	private const int ErrorSharingViolation = 32;
	private const int ErrorLockViolation = 33;

	private const uint DesiredAccessDelete = 0x00010000;
	private const uint FileShareAll = 0x00000001 | 0x00000002 | 0x00000004;
	private const uint OpenExisting = 3;
	private const uint FileFlagBackupSemantics = 0x02000000;
	private const uint FileFlagOpenReparsePoint = 0x00200000;
	private const uint ProcessQueryLimitedInformation = 0x00001000;

	public static FileLockInspectorService Instance { get; } = new();

	private FileLockInspectorService() {
	}

	public bool IsLikelyLockHResult(int hResult) => hResult is
			unchecked((int)0x80070020) or // ERROR_SHARING_VIOLATION
			unchecked((int)0x80070021) or // ERROR_LOCK_VIOLATION
			unchecked((int)0x80070005) or // E_ACCESSDENIED (常由独占映射或目录句柄占用引起)
			unchecked((int)0x80070091) or // ERROR_DIR_NOT_EMPTY
			unchecked((int)0x80270021) or // COPYENGINE_E_IN_USE
			unchecked((int)0x80270027);   // COPYENGINE_E_SHARING_VIOLATION_SRC

	public bool HasImmediateDeleteSharingViolation(IReadOnlyList<string> targetPaths) {
		if (targetPaths is null || targetPaths.Count == 0) {
			return false;
		}

		int checkedCount = 0;
		for (int i = 0; i < targetPaths.Count && checkedCount < 32; i++) {
			string raw = targetPaths[i];
			if (string.IsNullOrWhiteSpace(raw)) {
				continue;
			}

			string norm = ExplorerLocation.NormalizeLocalPath(raw);
			string extPath = Win32FileSystemNative.ToExtendedLengthPath(norm);
			if (File.Exists(extPath)) {
				checkedCount++;
				if (ProbeSinglePathSharingViolation(extPath)) {
					return true;
				}
			} else if (Directory.Exists(extPath)) {
				checkedCount++;
				if (ProbeSinglePathSharingViolation(extPath)) {
					return true;
				}
			}
		}

		return false;
	}

	private static bool ProbeSinglePathSharingViolation(string extendedPath) {
		nint handle = CreateFileW(
			extendedPath,
			DesiredAccessDelete,
			FileShareAll,
			0,
			OpenExisting,
			FileFlagBackupSemantics | FileFlagOpenReparsePoint,
			0
		);

		if (handle != Win32FileSystemNative.InvalidHandleValue) {
			_ = CloseHandle(handle);
			return false;
		}

		int err = Marshal.GetLastWin32Error();
		return err is ErrorSharingViolation or ErrorLockViolation;
	}

	public Task<IReadOnlyList<LockingProcessInfo>> InspectLocksAsync(
		IReadOnlyList<string> targetPaths,
		CancellationToken cancellationToken = default
	) => Task.Run(() => InspectLocksCore(targetPaths, cancellationToken), cancellationToken);

	private static IReadOnlyList<LockingProcessInfo> InspectLocksCore(
		IReadOnlyList<string> targetPaths,
		CancellationToken cancellationToken
	) {
		if (targetPaths is null || targetPaths.Count == 0) {
			return [];
		}

		List<string> candidateFiles = [];
		List<string> targetDirectories = [];
		HashSet<string> seenFiles = new(StringComparer.OrdinalIgnoreCase);

		foreach (string raw in targetPaths) {
			cancellationToken.ThrowIfCancellationRequested();
			if (string.IsNullOrWhiteSpace(raw)) {
				continue;
			}

			string norm = ExplorerLocation.NormalizeLocalPath(raw);
			string ext = Win32FileSystemNative.ToExtendedLengthPath(norm);
			if (File.Exists(ext)) {
				if (seenFiles.Add(norm)) {
					candidateFiles.Add(norm);
				}
			} else if (Directory.Exists(ext)) {
				targetDirectories.Add(norm);
				CollectDirectoryFilesBounded(norm, candidateFiles, seenFiles, cancellationToken);
			}
		}

		Dictionary<int, MutableLockAccumulator> byPid = [];
		int currentPid = Environment.ProcessId;

		// 1. Restart Manager 会话精确查询打开的文件/DLL/映射句柄
		if (candidateFiles.Count > 0) {
			QueryRestartManagerLocks(candidateFiles, currentPid, byPid, cancellationToken);
		}

		// 2. 针对目录目标，补充扫描可执行文件路径位于目标目录树内的活跃进程
		if (targetDirectories.Count > 0 || candidateFiles.Count > 0) {
			ScanRunningProcessImagesInsideTargets(targetDirectories, seenFiles, currentPid, byPid, cancellationToken);
		}

		if (byPid.Count == 0) {
			AppLogger.Debug(
				AppLogCategory.FileOps,
				$"File lock inspection finished: no holding processes found (targets={targetPaths.Count}, first=\"{targetPaths[0]}\", expandedFiles={candidateFiles.Count})"
			);
			return [];
		}

		List<LockingProcessInfo> results = new(byPid.Count);
		foreach (MutableLockAccumulator acc in byPid.Values) {
			results.Add(acc.ToImmutable());
		}

		results.Sort(static (a, b) => {
			int selfCmp = a.IsCurrentProcess.CompareTo(b.IsCurrentProcess);
			if (selfCmp != 0) {
				return selfCmp;
			}
			int nameCmp = string.Compare(a.ProcessName, b.ProcessName, StringComparison.OrdinalIgnoreCase);
			return nameCmp != 0 ? nameCmp : a.ProcessId.CompareTo(b.ProcessId);
		});

		List<string> holderSummaries = new(results.Count);
		foreach (LockingProcessInfo holder in results) {
			holderSummaries.Add($"{holder.ProcessName}(PID={holder.ProcessId}, Self={holder.IsCurrentProcess}, Exe=\"{holder.ExecutablePath ?? "-"}\")");
		}
		AppLogger.Warn(
			AppLogCategory.FileOps,
			$"File lock inspection matched {results.Count} process(es) (firstTarget=\"{targetPaths[0]}\"): [{string.Join("; ", holderSummaries)}]"
		);

		return results;
	}

	private static void CollectDirectoryFilesBounded(
		string rootDir,
		List<string> outputFiles,
		HashSet<string> seenFiles,
		CancellationToken cancellationToken
	) {
		if (outputFiles.Count >= MaxExpandedFilesPerInspection) {
			return;
		}

		try {
			EnumerationOptions opts = new() {
				IgnoreInaccessible = true,
				RecurseSubdirectories = true,
				AttributesToSkip = FileAttributes.ReparsePoint,
			};

			foreach (string file in Directory.EnumerateFiles(rootDir, "*", opts)) {
				cancellationToken.ThrowIfCancellationRequested();
				string norm = ExplorerLocation.NormalizeLocalPath(file);
				if (seenFiles.Add(norm)) {
					outputFiles.Add(norm);
					if (outputFiles.Count >= MaxExpandedFilesPerInspection) {
						break;
					}
				}
			}
		} catch (OperationCanceledException) {
			throw;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private static void QueryRestartManagerLocks(
		List<string> files,
		int currentPid,
		Dictionary<int, MutableLockAccumulator> byPid,
		CancellationToken cancellationToken
	) {
		StringBuilder sessionKey = new(64);
		_ = sessionKey.Append(Guid.NewGuid().ToString("N"));
		int startErr = RmStartSession(out uint sessionHandle, 0, sessionKey);
		if (startErr != 0) {
			return;
		}

		try {
			for (int offset = 0; offset < files.Count; offset += RmRegisterBatchSize) {
				cancellationToken.ThrowIfCancellationRequested();
				int count = Math.Min(RmRegisterBatchSize, files.Count - offset);
				string[] batch = new string[count];
				files.CopyTo(offset, batch, 0, count);

				int regErr = RmRegisterResources(sessionHandle, (uint)count, batch, 0, 0, 0, null);
				if (regErr != 0) {
					continue;
				}
			}

			uint countReturned = 0;
			uint rebootReasons = 0;
			int listErr = RmGetList(sessionHandle, out uint needed, ref countReturned, null, ref rebootReasons);
			if (listErr == 0 && needed == 0) {
				return;
			}

			RmProcessInfo[]? buffer = null;
			for (int attempt = 0; attempt < 3 && (listErr == ErrorMoreData || (listErr == 0 && countReturned > 0)); attempt++) {
				if (listErr == ErrorMoreData) {
					uint allocCount = needed + 4;
					buffer = new RmProcessInfo[allocCount];
					countReturned = allocCount;
					rebootReasons = 0;
					listErr = RmGetList(sessionHandle, out needed, ref countReturned, buffer, ref rebootReasons);
				} else {
					break;
				}
			}

			if (listErr != 0 || buffer is null || countReturned == 0) {
				return;
			}

			string sampleLabel = files.Count == 1
				? Path.GetFileName(files[0])
				: LocalizationManager.Format(nameof(AppStrings.FileLock_FileListEtcFormat), "{0}, etc.", Path.GetFileName(files[0]));

			for (int i = 0; i < countReturned && i < buffer.Length; i++) {
				RmProcessInfo info = buffer[i];
				int pid = info.Process.dwProcessId;
				if (pid <= 0) {
					continue;
				}

				long startTicks = FileTimeToTicks(info.Process.ProcessStartTime);
				TryQueryProcessImageAndCreationTime(pid, out string? exePath, out long queriedStartTicks);
				if (startTicks == 0 && queriedStartTicks != 0) {
					startTicks = queriedStartTicks;
				}

				string procName = !string.IsNullOrEmpty(exePath)
					? Path.GetFileName(exePath)
					: (!string.IsNullOrWhiteSpace(info.strAppName) ? info.strAppName.Trim() : $"PID {pid}");

				string displayTitle = !string.IsNullOrWhiteSpace(info.strAppName)
					? info.strAppName.Trim()
					: procName;

				LockingAppKind kind = info.ApplicationType switch {
					RmAppType.RmMainWindow or RmAppType.RmOtherWindow => LockingAppKind.GuiWindow,
					RmAppType.RmConsole => LockingAppKind.Console,
					RmAppType.RmService => LockingAppKind.Service,
					RmAppType.RmExplorer => LockingAppKind.ExplorerShell,
					RmAppType.RmCritical => LockingAppKind.CriticalSystem,
					_ => LockingAppKind.Unknown,
				};

				if (!byPid.TryGetValue(pid, out MutableLockAccumulator? acc)) {
					acc = new MutableLockAccumulator(
						pid: pid,
						startTicks: startTicks,
						processName: procName,
						displayTitle: displayTitle,
						exePath: exePath,
						serviceShortName: string.IsNullOrWhiteSpace(info.strServiceShortName) ? null : info.strServiceShortName.Trim(),
						kind: kind,
						isCurrentProcess: pid == currentPid,
						isCriticalSystem: info.ApplicationType == RmAppType.RmCritical || pid <= 4
					);
					byPid[pid] = acc;
				}

				acc.AddSample(sampleLabel);
			}
		} finally {
			_ = RmEndSession(sessionHandle);
		}
	}

	private static void ScanRunningProcessImagesInsideTargets(
		List<string> targetDirs,
		HashSet<string> targetFileSet,
		int currentPid,
		Dictionary<int, MutableLockAccumulator> byPid,
		CancellationToken cancellationToken
	) {
		Process[] allProcs;
		try {
			allProcs = Process.GetProcesses();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return;
		}

		for (int i = 0; i < allProcs.Length; i++) {
			using Process proc = allProcs[i];
			cancellationToken.ThrowIfCancellationRequested();

			int pid = proc.Id;
			if (pid <= 4 || byPid.ContainsKey(pid)) {
				continue;
			}

			if (!TryQueryProcessImageAndCreationTime(pid, out string? exePath, out long startTicks)
				|| string.IsNullOrEmpty(exePath)) {
				continue;
			}

			string normExe = ExplorerLocation.NormalizeLocalPath(exePath);
			bool matched = targetFileSet.Contains(normExe);
			if (!matched) {
				for (int d = 0; d < targetDirs.Count; d++) {
					if (IsPathInsideDirectory(normExe, targetDirs[d])) {
						matched = true;
						break;
					}
				}
			}

			if (!matched) {
				continue;
			}

			string leafExe = Path.GetFileName(normExe);
			MutableLockAccumulator acc = new(
				pid: pid,
				startTicks: startTicks,
				processName: leafExe,
				displayTitle: leafExe,
				exePath: normExe,
				serviceShortName: null,
				kind: LockingAppKind.GuiWindow,
				isCurrentProcess: pid == currentPid,
				isCriticalSystem: false
			);
			acc.AddSample(leafExe);
			byPid[pid] = acc;
		}
	}

	private static bool IsPathInsideDirectory(string candidatePath, string directoryPath) {
		if (string.Equals(candidatePath, directoryPath, StringComparison.OrdinalIgnoreCase)) {
			return true;
		}
		string prefix = directoryPath.EndsWith('\\') ? directoryPath : directoryPath + '\\';
		return candidatePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
	}

	public Task<ProcessTerminationSummary> TerminateProcessesAsync(
		IReadOnlyList<LockingProcessInfo> processes,
		CancellationToken cancellationToken = default
	) => Task.Run(() => TerminateProcessesCore(processes, cancellationToken), cancellationToken);

	private static ProcessTerminationSummary TerminateProcessesCore(
		IReadOnlyList<LockingProcessInfo> processes,
		CancellationToken cancellationToken
	) {
		if (processes is null || processes.Count == 0) {
			return new ProcessTerminationSummary(0, 0, []);
		}

		int requested = 0;
		int terminated = 0;
		List<string> failures = [];

		foreach (LockingProcessInfo item in processes) {
			cancellationToken.ThrowIfCancellationRequested();
			if (!item.CanTerminate) {
				continue;
			}

			requested++;
			try {
				if (TryQueryProcessImageAndCreationTime(item.ProcessId, out _, out long liveStartTicks)) {
					if (item.ProcessStartTimeFileTime != 0
						&& liveStartTicks != 0
						&& Math.Abs(item.ProcessStartTimeFileTime - liveStartTicks) > 10_000_000L) {
						// 启动时间相差超过 1 秒说明原进程已退出且 PID 被复用，视为原占用已释放
						terminated++;
						continue;
					}
				}

				using Process proc = Process.GetProcessById(item.ProcessId);
				if (proc.HasExited) {
					terminated++;
					continue;
				}

				proc.Kill(entireProcessTree: false);
				if (proc.WaitForExit(2500)) {
					terminated++;
				} else {
					failures.Add(LocalizationManager.Format(nameof(AppStrings.FileLock_WaitExitTimeoutFormat), "{0} (PID {1}): timed out waiting for process exit", item.ProcessName, item.ProcessId));
				}
			} catch (ArgumentException) {
				// 进程在点击瞬间已自行退出
				terminated++;
			} catch (InvalidOperationException) {
				terminated++;
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				failures.Add($"{item.ProcessName} (PID {item.ProcessId})：{ex.Message}");
			}
		}

		if (terminated > 0) {
			// 给 Windows 内核对象管理器短暂时间完成句柄表回收
			Thread.Sleep(120);
		}

		return new ProcessTerminationSummary(requested, terminated, failures);
	}

	private static bool TryQueryProcessImageAndCreationTime(int pid, out string? executablePath, out long creationFileTime) {
		executablePath = null;
		creationFileTime = 0;

		nint hProc = OpenProcess(ProcessQueryLimitedInformation, bInheritHandle: false, (uint)pid);
		if (hProc == 0) {
			return false;
		}

		try {
			if (GetProcessTimes(hProc, out FILETIME creation, out _, out _, out _)) {
				creationFileTime = FileTimeToTicks(creation);
			}

			StringBuilder sb = new(512);
			uint size = (uint)sb.Capacity;
			if (QueryFullProcessImageNameW(hProc, 0, sb, ref size) && size > 0) {
				executablePath = sb.ToString(0, (int)size);
			}

			return executablePath is not null || creationFileTime != 0;
		} finally {
			_ = CloseHandle(hProc);
		}
	}

	private static long FileTimeToTicks(FILETIME ft) => ((long)ft.dwHighDateTime << 32) | (uint)ft.dwLowDateTime;

	private sealed class MutableLockAccumulator {
		private readonly int pid;
		private readonly long startTicks;
		private readonly string processName;
		private readonly string displayTitle;
		private readonly string? exePath;
		private readonly string? serviceShortName;
		private readonly LockingAppKind kind;
		private readonly bool isCurrentProcess;
		private readonly bool isCriticalSystem;
		private readonly List<string> samples = [];

		public MutableLockAccumulator(
			int pid,
			long startTicks,
			string processName,
			string displayTitle,
			string? exePath,
			string? serviceShortName,
			LockingAppKind kind,
			bool isCurrentProcess,
			bool isCriticalSystem
		) {
			this.pid = pid;
			this.startTicks = startTicks;
			this.processName = processName;
			this.displayTitle = displayTitle;
			this.exePath = exePath;
			this.serviceShortName = serviceShortName;
			this.kind = kind;
			this.isCurrentProcess = isCurrentProcess;
			this.isCriticalSystem = isCriticalSystem;
		}

		public void AddSample(string sample) {
			if (!string.IsNullOrWhiteSpace(sample) && samples.Count < 4 && !samples.Contains(sample)) {
				samples.Add(sample);
			}
		}

		public LockingProcessInfo ToImmutable() => new(
				ProcessId: pid,
				ProcessStartTimeFileTime: startTicks,
				ProcessName: processName,
				DisplayTitle: displayTitle,
				ExecutablePath: exePath,
				ServiceShortName: serviceShortName,
				Kind: kind,
				IsCurrentProcess: isCurrentProcess,
				IsCriticalSystem: isCriticalSystem,
				LockedTargetSamples: [.. samples]
			);
	}

	#region Win32 P/Invoke (rstrtmgr.dll + kernel32.dll)

	private enum RmAppType {
		RmUnknownApp = 0,
		RmMainWindow = 1,
		RmOtherWindow = 2,
		RmService = 3,
		RmExplorer = 4,
		RmConsole = 5,
		RmCritical = 1000,
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct RmUniqueProcess {
		public int dwProcessId;
		public FILETIME ProcessStartTime;
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct RmProcessInfo {
		public RmUniqueProcess Process;

		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
		public string strAppName;

		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
		public string strServiceShortName;

		public RmAppType ApplicationType;
		public uint AppStatus;
		public uint TSSessionId;

		[MarshalAs(UnmanagedType.Bool)]
		public bool bRestartable;
	}

	[DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	private static extern int RmStartSession(
		out uint pSessionHandle,
		int dwSessionFlags,
		StringBuilder strSessionKey
	);

	[DllImport("rstrtmgr.dll", ExactSpelling = true)]
	private static extern int RmEndSession(uint pSessionHandle);

	[DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	private static extern int RmRegisterResources(
		uint pSessionHandle,
		uint nFiles,
		string[]? rgsFilenames,
		uint nApplications,
		nint rgApplications,
		uint nServices,
		string[]? rgsServiceNames
	);

	[DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	private static extern int RmGetList(
		uint dwSessionHandle,
		out uint pnProcInfoNeeded,
		ref uint pnProcInfo,
		[In, Out] RmProcessInfo[]? rgAffectedApps,
		ref uint lpdwRebootReasons
	);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
	private static extern nint CreateFileW(
		string lpFileName,
		uint dwDesiredAccess,
		uint dwShareMode,
		nint lpSecurityAttributes,
		uint dwCreationDisposition,
		uint dwFlagsAndAttributes,
		nint hTemplateFile
	);

	[DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
	private static extern nint OpenProcess(
		uint dwDesiredAccess,
		[MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
		uint dwProcessId
	);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool QueryFullProcessImageNameW(
		nint hProcess,
		uint dwFlags,
		StringBuilder lpExeName,
		ref uint lpdwSize
	);

	[DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool GetProcessTimes(
		nint hProcess,
		out FILETIME lpCreationTime,
		out FILETIME lpExitTime,
		out FILETIME lpKernelTime,
		out FILETIME lpUserTime
	);

	[DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool CloseHandle(nint hObject);

	#endregion
}
