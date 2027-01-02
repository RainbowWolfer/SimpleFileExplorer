using Microsoft.Win32.SafeHandles;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Framework.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.NtfsIndex;

/// <summary>
/// 多卷 NTFS 内存索引协调器（既可在独立提权守护子进程中挂载真实本地 NTFS 卷，也可在单元测试中承载合成卷以测试完整 RPC 管线）。
/// </summary>
internal sealed class NtfsIndexEngineCoordinator : IDisposable {
	private readonly ConcurrentDictionary<char, NtfsVolumeIndex> volumes = new();
	private readonly object scanGate = new();
	private readonly bool isWindowsServiceHost;
	private long mutationVersion = 1;
	private bool isDisposed;

	public NtfsIndexEngineCoordinator(bool isWindowsServiceHost = false) => this.isWindowsServiceHost = isWindowsServiceHost;

	public long MutationVersion => Interlocked.Read(ref mutationVersion);

	public event Action? ShutdownRequested;

	internal void RegisterVolumeForTesting(NtfsVolumeIndex syntheticVolume) {
		volumes[syntheticVolume.DriveLetter] = syntheticVolume;
		_ = Interlocked.Increment(ref mutationVersion);
	}

	public void ScanAllLocalNtfsVolumes(CancellationToken cancellationToken = default) {
		List<char> ntfsLetters = DiscoverLocalFixedNtfsDriveLetters();
		lock (scanGate) {
			foreach (KeyValuePair<char, NtfsVolumeIndex> old in volumes) {
				if (!ntfsLetters.Contains(old.Key) && volumes.TryRemove(old.Key, out NtfsVolumeIndex? removed)) {
					removed.Dispose();
				}
			}
		}

		Parallel.ForEach(
			ntfsLetters,
			new ParallelOptions {
				MaxDegreeOfParallelism = Math.Clamp(ntfsLetters.Count, 1, 4),
				CancellationToken = cancellationToken,
			},
			letter => {
				NtfsVolumeIndex vol = volumes.GetOrAdd(letter, static l => new NtfsVolumeIndex(l));
				_ = vol.TryBuildFromLiveVolume(cancellationToken);
				_ = Interlocked.Increment(ref mutationVersion);
			}
		);

		// 释放初次解析 $MFT 期间产生的临时大对象缓冲并压缩 LOH，使常驻后台守护保持低内存工作集
		GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
		GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
	}

	public void PollUsnChangesAcrossAllVolumes() {
		if (isDisposed) {
			return;
		}

		bool anyChanged = false;
		foreach (KeyValuePair<char, NtfsVolumeIndex> kv in volumes) {
			NtfsVolumeIndex vol = kv.Value;
			if (!vol.IsReady) {
				continue;
			}
			if (vol.PollAndApplyUsnChanges(out bool needRebuild)) {
				anyChanged = true;
			}
			if (needRebuild) {
				_ = vol.TryBuildFromLiveVolume();
				anyChanged = true;
			}
		}

		if (anyChanged) {
			_ = Interlocked.Increment(ref mutationVersion);
		}
	}

	public NtfsIndexerStatusSnapshot BuildStatusSnapshot() {
		List<NtfsVolumeStatusItem> list = new(volumes.Count);
		List<char> keys = [.. volumes.Keys];
		keys.Sort();

		foreach (char k in keys) {
			if (volumes.TryGetValue(k, out NtfsVolumeIndex? v)) {
				list.Add(v.GetStatusSnapshot());
			}
		}

		long workingSet = 0;
		try {
			using Process cur = Process.GetCurrentProcess();
			workingSet = cur.WorkingSet64;
		} catch {
		}

		return new NtfsIndexerStatusSnapshot {
			IsConnected = true,
			IsWindowsService = isWindowsServiceHost,
			DaemonPid = Environment.ProcessId,
			MemoryWorkingSetBytes = workingSet,
			MutationVersion = MutationVersion,
			Volumes = list,
		};
	}

	public async Task HandleClientStreamLoopAsync(Stream pipeStream, CancellationToken cancellationToken) {
		using MemoryStream responseBuffer = new(65536);
		using BinaryWriter bw = new(responseBuffer, Encoding.UTF8, leaveOpen: true);

		while (!cancellationToken.IsCancellationRequested && !isDisposed) {
			byte[]? reqBytes = await NtfsIndexIpcProtocol.ReadFrameAsync(pipeStream, cancellationToken).ConfigureAwait(false);
			if (reqBytes is null || reqBytes.Length == 0) {
				break;
			}

			responseBuffer.Position = 0;
			responseBuffer.SetLength(0);

			bool triggerShutdownAfterReply = false;
			using (MemoryStream reqMs = new(reqBytes, writable: false))
			using (BinaryReader br = new(reqMs, Encoding.UTF8, leaveOpen: true)) {
				NtfsIndexOpCode op = (NtfsIndexOpCode)br.ReadByte();
				switch (op) {
					case NtfsIndexOpCode.GetStatus: {
						NtfsIndexIpcProtocol.WriteStatusSnapshot(bw, BuildStatusSnapshot());
						break;
					}

					case NtfsIndexOpCode.QueryDirectoryChildSizes: {
						string dirPath = br.ReadString();
						Dictionary<string, FolderSizeMetrics> map = new(StringComparer.OrdinalIgnoreCase);
						bool ok = false;
						if (TryGetReadyVolumeForPath(dirPath, out NtfsVolumeIndex? vol) && vol is not null) {
							FlushVolumeUsn(vol);
							ok = vol.TryQueryDirectoryAndChildFolderSizes(dirPath, map);
						}
						NtfsIndexIpcProtocol.WriteFolderSizesMap(bw, ok, map);
						break;
					}

					case NtfsIndexOpCode.QuerySpecificFolderSizes: {
						int count = br.ReadInt32();
						Dictionary<string, FolderSizeMetrics> map = new(Math.Max(0, Math.Min(count, 4096)), StringComparer.OrdinalIgnoreCase);
						HashSet<char> flushedDrives = [];
						bool allResolved = count > 0;
						for (int i = 0; i < count; i++) {
							string path = br.ReadString();
							if (TryGetReadyVolumeForPath(path, out NtfsVolumeIndex? vol) && vol is not null) {
								if (flushedDrives.Add(vol.DriveLetter)) {
									FlushVolumeUsn(vol);
								}
								if (vol.TryQuerySingleFolderSize(path, out FolderSizeMetrics m)) {
									map[ExplorerLocation.NormalizeLocalPath(path)] = m;
								} else {
									allResolved = false;
								}
							} else {
								allResolved = false;
							}
						}
						NtfsIndexIpcProtocol.WriteFolderSizesMap(bw, allResolved && map.Count > 0, map);
						break;
					}

					case NtfsIndexOpCode.SearchSubtree: {
						string rootDir = br.ReadString();
						string rawQuery = br.ReadString();
						bool includeHidden = br.ReadBoolean();
						bool includeSystem = br.ReadBoolean();
						int maxResults = br.ReadInt32();

						Stopwatch sw = Stopwatch.StartNew();
						FileQueryMatcher matcher = new(rawQuery);
						if (!matcher.IsEmpty
							&& TryGetReadyVolumeForPath(rootDir, out NtfsVolumeIndex? vol)
							&& vol is not null) {
							FlushVolumeUsn(vol);
							if (vol.TrySearchSubtree(rootDir, matcher, includeHidden, includeSystem, maxResults, out FileEntry[] hits, out bool capHit, out int dirCount)) {
								NtfsIndexIpcProtocol.WriteSearchResult(bw, new NtfsInstantSearchResult {
									Handled = true,
									ReachedResultCap = capHit,
									ScannedDirectoryCount = dirCount,
									ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
									Matches = hits,
								});
							} else {
								NtfsIndexIpcProtocol.WriteSearchResult(bw, NtfsInstantSearchResult.NotHandled);
							}
						} else {
							NtfsIndexIpcProtocol.WriteSearchResult(bw, NtfsInstantSearchResult.NotHandled);
						}
						break;
					}

					case NtfsIndexOpCode.RebuildAllVolumes: {
						_ = Task.Run(() => {
							try {
								ScanAllLocalNtfsVolumes();
							} catch (Exception ex) {
								Debug.WriteLine(ex);
							}
						});
						bw.Write(true);
						break;
					}

					case NtfsIndexOpCode.ShutdownDaemon: {
						if (isWindowsServiceHost) {
							// Windows 系统服务必须通过 SCM 停止，禁止普通权限客户端发 RPC 强杀系统服务
							bw.Write(false);
						} else {
							bw.Write(true);
							triggerShutdownAfterReply = true;
						}
						break;
					}

					default: {
						bw.Write(false);
						break;
					}
				}
			}

			bw.Flush();
			byte[] rawBuf = responseBuffer.GetBuffer();
			int len = (int)responseBuffer.Length;
			await NtfsIndexIpcProtocol.WriteFrameAsync(pipeStream, rawBuf, len, cancellationToken).ConfigureAwait(false);

			if (triggerShutdownAfterReply) {
				ShutdownRequested?.Invoke();
				break;
			}
		}
	}

	private void FlushVolumeUsn(NtfsVolumeIndex volume) {
		try {
			bool anyChanged = volume.PollAndApplyUsnChanges(out bool requiresRebuild);
			if (requiresRebuild) {
				_ = Task.Run(() => {
					try {
						if (volume.TryBuildFromLiveVolume()) {
							_ = Interlocked.Increment(ref mutationVersion);
						}
					} catch (Exception ex) {
						Debug.WriteLine(ex);
					}
				});
			} else if (anyChanged) {
				_ = Interlocked.Increment(ref mutationVersion);
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private bool TryGetReadyVolumeForPath(string? path, out NtfsVolumeIndex? volume) {
		volume = null;
		if (string.IsNullOrWhiteSpace(path) || path.Length < 2 || path[1] != ':') {
			return false;
		}
		char drive = char.ToUpperInvariant(path[0]);
		if (volumes.TryGetValue(drive, out NtfsVolumeIndex? found) && found.IsReady) {
			volume = found;
			return true;
		}
		return false;
	}

	private static List<char> DiscoverLocalFixedNtfsDriveLetters() {
		List<char> list = [];
		try {
			DriveInfo[] drives = DriveInfo.GetDrives();
			foreach (DriveInfo d in drives) {
				try {
					if (d.DriveType == DriveType.Fixed
						&& d.IsReady
						&& string.Equals(d.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase)
						&& d.Name.Length >= 1) {
						char letter = char.ToUpperInvariant(d.Name[0]);
						if (!list.Contains(letter)) {
							list.Add(letter);
						}
					}
				} catch (Exception ex) {
					Debug.WriteLine(ex);
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		return list;
	}

	public void Dispose() {
		if (isDisposed) {
			return;
		}
		isDisposed = true;
		foreach (KeyValuePair<char, NtfsVolumeIndex> kv in volumes) {
			kv.Value.Dispose();
		}
		volumes.Clear();
	}
}

/// <summary>
/// 独立无窗口后台提权索引守护进程入口（由 <c>Program.Main</c> 在加载 WPF 前拦截 <c>--ntfs-indexer-daemon</c> 启动）。
/// 显式设置命名管道 SDDL（授权目标本地交互用户 SID + <c>Medium</c> 强制完整性标签），确保普通权限主界面 100% 畅通直连。
/// </summary>
public static class NtfsIndexerDaemonHost {
	public static bool TryRunIfDaemonArgs(string[]? args, out int exitCode) {
		exitCode = 0;
		if (args is null || args.Length == 0) {
			return false;
		}

		bool isDaemon = false;
		bool isWindowsService = false;
		string? serviceControlFlag = null;
		string? clientSid = null;
		string? customPipeName = null;
		bool keepResident = true;

		for (int i = 0; i < args.Length; i++) {
			string a = args[i];
			if (string.Equals(a, NtfsIndexIpcProtocol.DaemonArgFlag, StringComparison.OrdinalIgnoreCase)) {
				isDaemon = true;
			} else if (string.Equals(a, NtfsIndexIpcProtocol.WindowsServiceArgFlag, StringComparison.OrdinalIgnoreCase)) {
				isWindowsService = true;
			} else if (string.Equals(a, NtfsIndexIpcProtocol.ServiceInstallArgFlag, StringComparison.OrdinalIgnoreCase)
				|| string.Equals(a, NtfsIndexIpcProtocol.ServiceUninstallArgFlag, StringComparison.OrdinalIgnoreCase)
				|| string.Equals(a, NtfsIndexIpcProtocol.ServiceStartArgFlag, StringComparison.OrdinalIgnoreCase)
				|| string.Equals(a, NtfsIndexIpcProtocol.ServiceStopArgFlag, StringComparison.OrdinalIgnoreCase)) {
				serviceControlFlag = a;
			} else if (string.Equals(a, NtfsIndexIpcProtocol.ClientSidArgFlag, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) {
				clientSid = args[++i];
			} else if (string.Equals(a, NtfsIndexIpcProtocol.PipeNameOverrideArgFlag, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) {
				customPipeName = args[++i];
			} else if (string.Equals(a, NtfsIndexIpcProtocol.KeepResidentArgFlag, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) {
				if (bool.TryParse(args[++i], out bool parsedKeep)) {
					keepResident = parsedKeep;
				}
			}
		}

		if (serviceControlFlag is not null) {
			string exePath = Environment.ProcessPath ?? string.Empty;
			exitCode = NtfsWindowsServiceManager.ExecuteServiceControlCommandInProcess(serviceControlFlag, exePath);
			return true;
		}

		if (isWindowsService) {
			exitCode = NtfsWindowsServiceManager.RunAsWindowsServiceBlocking();
			return true;
		}

		if (!isDaemon) {
			return false;
		}

		exitCode = RunDaemonBlocking(clientSid, customPipeName, keepResident);
		return true;
	}

	internal static void RunServicePipelineBlocking(CancellationToken externalStopToken) {
		string pipeName = NtfsIndexIpcProtocol.WindowsServicePipeName;
		string mutexName = $@"Global\{pipeName}.Mutex";
		using Mutex singleInstanceMutex = new(initiallyOwned: true, mutexName, out bool createdNew);
		if (!createdNew) {
			return;
		}

		string serviceLogDir = Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
			"RainbowWolfer",
			"SimpleFileExplorer",
			"Logs"
		);
		string serviceDebugDir = Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
			"RainbowWolfer",
			"SimpleFileExplorer",
			"Debug"
		);
		AppLogService.Instance.EnableDiskOutput(serviceLogDir, serviceDebugDir, prefix: "sfe-service");
		AppLogService.Instance.ApplyConfiguration(AppLogVerbosity.Info, AppLogCategory.All, 14);
		AppLogger.Info(
			AppLogCategory.NtfsAndMeta,
			$"NTFS Windows service started: PID={Environment.ProcessId}, Pipe=\"{pipeName}\", SessionId={Process.GetCurrentProcess().SessionId}"
		);

		try {
			RunServerLoopCore(
				pipeName: pipeName,
				pipeSddl: BuildMachineWideServicePipeSddl(),
				isWindowsServiceHost: true,
				keepResident: true,
				externalStopToken: externalStopToken
			);
		} finally {
			AppLogger.Info(AppLogCategory.NtfsAndMeta, "NTFS Windows service stopping and flushing logs");
			AppLogService.Instance.Dispose();
		}
	}

	private static int RunDaemonBlocking(string? requestedClientSid, string? customPipeName, bool keepResident) {
		string effectiveSid = ValidateOrFallbackSid(requestedClientSid);
		string pipeName = !string.IsNullOrWhiteSpace(customPipeName)
			? customPipeName.Trim()
			: NtfsIndexIpcProtocol.BuildDefaultPipeName(effectiveSid);

		string mutexName = $@"Local\{pipeName}.Mutex";
		using Mutex singleInstanceMutex = new(initiallyOwned: true, mutexName, out bool createdNew);
		if (!createdNew) {
			// 已有同一用户的提权索引器在线，直接安静退出
			return 0;
		}

		AppLogService.Instance.EnableDiskOutput(
			SimpleFileExplorer.Framework.Configs.FolderConfig.LoggingFolder,
			SimpleFileExplorer.Framework.Configs.FolderConfig.DebugFolder,
			prefix: "sfe-indexer"
		);
		AppSettingsModel daemonSettings = AppSettingsService.Instance.Model;
		AppLogService.Instance.ApplyConfiguration(daemonSettings.LogVerbosity, daemonSettings.EnabledLogCategories, daemonSettings.LogRetentionDays);
		AppLogger.Info(
			AppLogCategory.NtfsAndMeta,
			$"NTFS MFT elevated indexer daemon started: PID={Environment.ProcessId}, Pipe=\"{pipeName}\", KeepResident={keepResident}"
		);

		RunServerLoopCore(
			pipeName: pipeName,
			pipeSddl: BuildCrossIntegrityPipeSddl(effectiveSid),
			isWindowsServiceHost: false,
			keepResident: keepResident,
			externalStopToken: CancellationToken.None
		);
		return 0;
	}

	private static void RunServerLoopCore(
		string pipeName,
		string pipeSddl,
		bool isWindowsServiceHost,
		bool keepResident,
		CancellationToken externalStopToken
	) {
		using CancellationTokenSource shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(externalStopToken);
		using NtfsIndexEngineCoordinator coordinator = new(isWindowsServiceHost);
		coordinator.ShutdownRequested += () => {
			try {
				shutdownCts.Cancel();
			} catch {
			}
		};

		// 后台并行启动本地 NTFS 卷 $MFT 初次扫描（不阻塞命名管道立即响应 GetStatus 握手！）
		_ = Task.Run(() => {
			try {
				Stopwatch scanSw = Stopwatch.StartNew();
				coordinator.ScanAllLocalNtfsVolumes(shutdownCts.Token);
				NtfsIndexerStatusSnapshot snap = coordinator.BuildStatusSnapshot();
				AppLogger.Info(
					AppLogCategory.NtfsAndMeta,
					$"NTFS indexer completed initial $MFT build (Service={isWindowsServiceHost}): readyVolumes={snap.ReadyVolumeCount}/{snap.Volumes.Count}, workingSet={snap.MemoryWorkingSetBytes / (1024 * 1024)} MB, elapsed={scanSw.Elapsed.TotalMilliseconds:F0} ms"
				);
			} catch (OperationCanceledException) {
			} catch (Exception ex) {
				AppLogger.Error(AppLogCategory.NtfsAndMeta, "NtfsDaemonScan", ex, "Initial local NTFS $MFT scan failed");
			}
		});

		// 后台 450ms 零锁消费各卷 USN Change Journal 实时增量
		_ = Task.Run(async () => {
			while (!shutdownCts.IsCancellationRequested) {
				try {
					await Task.Delay(450, shutdownCts.Token).ConfigureAwait(false);
					coordinator.PollUsnChangesAcrossAllVolumes();
				} catch (OperationCanceledException) {
					break;
				} catch (Exception ex) {
					Debug.WriteLine(ex);
				}
			}
		});

		int activeConnections = 0;
		bool hadAnyClient = false;
		long lastClientDisconnectTick = Environment.TickCount64;

		if (!keepResident && !isWindowsServiceHost) {
			_ = Task.Run(async () => {
				while (!shutdownCts.IsCancellationRequested) {
					try {
						await Task.Delay(2000, shutdownCts.Token).ConfigureAwait(false);
						if (Volatile.Read(ref activeConnections) == 0) {
							long elapsedIdle = Environment.TickCount64 - Interlocked.Read(ref lastClientDisconnectTick);
							long graceMs = hadAnyClient ? 8000L : 30000L;
							if (elapsedIdle >= graceMs) {
								shutdownCts.Cancel();
								break;
							}
						}
					} catch (OperationCanceledException) {
						break;
					}
				}
			});
		}

		// 并发多实例命名管道侦听循环（支持多用户/多窗口与重连无缝接入）
		const int listenerCount = 4;
		Task[] listeners = new Task[listenerCount];
		for (int w = 0; w < listenerCount; w++) {
			listeners[w] = Task.Run(async () => {
				while (!shutdownCts.IsCancellationRequested) {
					NamedPipeServerStream? serverPipe = null;
					try {
						serverPipe = CreateCrossIntegrityServerPipe(
							pipeName,
							pipeSddl,
							inBufferSize: 65536,
							outBufferSize: 262144
						);

						await serverPipe.WaitForConnectionAsync(shutdownCts.Token).ConfigureAwait(false);
						hadAnyClient = true;
						_ = Interlocked.Increment(ref activeConnections);
						try {
							await coordinator.HandleClientStreamLoopAsync(serverPipe, shutdownCts.Token).ConfigureAwait(false);
						} finally {
							_ = Interlocked.Decrement(ref activeConnections);
							_ = Interlocked.Exchange(ref lastClientDisconnectTick, Environment.TickCount64);
						}
					} catch (OperationCanceledException) {
						break;
					} catch (Exception ex) {
						Debug.WriteLine(ex);
						try {
							await Task.Delay(200, shutdownCts.Token).ConfigureAwait(false);
						} catch (OperationCanceledException) {
							break;
						}
					} finally {
						if (serverPipe is not null) {
							try {
								if (serverPipe.IsConnected) {
									serverPipe.Disconnect();
								}
							} catch {
							}
							serverPipe.Dispose();
						}
					}
				}
			});
		}

		try {
			Task.WaitAll(listeners);
		} catch {
		}
	}

	internal static string BuildMachineWideServicePipeSddl() =>
		// Windows 系统服务模式：授权 SYSTEM、Administrators 与本机已验证用户 (AU) 连接管道，
		// 同时搭配 PipeRejectRemoteClients 与 S:(ML;;NW;;;ME) 允许普通权限桌面 UI 零 UAC 直连并阻断远程/沙盒客户端。
		"D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;AU)S:(ML;;NW;;;ME)";

	private static string ValidateOrFallbackSid(string? candidateSid) {
		if (!string.IsNullOrWhiteSpace(candidateSid)) {
			try {
				SecurityIdentifier parsed = new(candidateSid.Trim());
				return parsed.Value;
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
		return NtfsIndexIpcProtocol.GetCurrentUserSidString();
	}

	internal static string BuildCrossIntegrityPipeSddl(string clientSidString) {
		try {
			// SDDL 显式授权 SYSTEM、Administrators 与当前交互用户 SID 完整管道访问权限 (GA)，
			// 同时通过原生 Win32 SACL 写入强制完整性标签 S:(ML;;NW;;;ME) (Medium Integrity)，
			// 避免 .NET PipeSecurity 剥离 SACL 导致管道滞留在 High Integrity 而拦截普通权限 UI 进程，同时阻断 Low/AppContainer 沙盒进程。
			SecurityIdentifier validatedSid = new(clientSidString);
			return $"D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;{validatedSid.Value})S:(ML;;NW;;;ME)";
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			string fallbackSid = NtfsIndexIpcProtocol.GetCurrentUserSidString();
			return $"D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;{fallbackSid})S:(ML;;NW;;;ME)";
		}
	}

	internal static NamedPipeServerStream CreateCrossIntegrityServerPipe(
		string pipeName,
		string sddl,
		int inBufferSize = 65536,
		int outBufferSize = 262144
	) {
		nint pSecurityDescriptor = 0;
		try {
			if (ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SddlRevision1, out pSecurityDescriptor, out uint _)
				&& pSecurityDescriptor != 0) {
				SECURITY_ATTRIBUTES sa = new() {
					nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
					lpSecurityDescriptor = pSecurityDescriptor,
					bInheritHandle = 0,
				};

				string fullPipePath = $@"\\.\pipe\{pipeName}";
				SafePipeHandle pipeHandle = CreateNamedPipeW(
					fullPipePath,
					PipeAccessDuplex | FileFlagOverlapped,
					PipeTypeByte | PipeReadmodeByte | PipeWait | PipeRejectRemoteClients,
					PipeUnlimitedInstances,
					(uint)outBufferSize,
					(uint)inBufferSize,
					0,
					ref sa
				);

				if (!pipeHandle.IsInvalid) {
					return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, pipeHandle);
				}

				pipeHandle.Dispose();
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		} finally {
			if (pSecurityDescriptor != 0) {
				_ = LocalFree(pSecurityDescriptor);
			}
		}

		return new NamedPipeServerStream(
			pipeName,
			PipeDirection.InOut,
			NamedPipeServerStream.MaxAllowedServerInstances,
			PipeTransmissionMode.Byte,
			PipeOptions.Asynchronous,
			inBufferSize,
			outBufferSize
		);
	}

	private const uint SddlRevision1 = 1u;
	private const uint PipeAccessDuplex = 0x00000003u;
	private const uint FileFlagOverlapped = 0x40000000u;
	private const uint PipeTypeByte = 0x00000000u;
	private const uint PipeReadmodeByte = 0x00000000u;
	private const uint PipeWait = 0x00000000u;
	private const uint PipeRejectRemoteClients = 0x00000008u;
	private const uint PipeUnlimitedInstances = 255u;

	[StructLayout(LayoutKind.Sequential)]
	private struct SECURITY_ATTRIBUTES {
		public int nLength;
		public nint lpSecurityDescriptor;
		public int bInheritHandle;
	}

	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
		string StringSecurityDescriptor,
		uint StringSDRevision,
		out nint SecurityDescriptor,
		out uint SecurityDescriptorSize
	);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern SafePipeHandle CreateNamedPipeW(
		string lpName,
		uint dwOpenMode,
		uint dwPipeMode,
		uint nMaxInstances,
		uint nOutBufferSize,
		uint nInBufferSize,
		uint nDefaultTimeOut,
		ref SECURITY_ATTRIBUTES lpSecurityAttributes
	);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nint LocalFree(nint hMem);
}
