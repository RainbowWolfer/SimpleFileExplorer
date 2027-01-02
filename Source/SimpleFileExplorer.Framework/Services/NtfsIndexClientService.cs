using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Framework.NtfsIndex;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.Services;

public interface INtfsIndexClientService {
	NtfsIndexerStatusSnapshot LatestStatus { get; }

	bool IsConnectedAndActive { get; }

	event Action? IndexOrStatusChanged;

	void BeginStatusObservation();

	void EndStatusObservation();

	bool IsLocalVolumeReady(string? localPath);

	Task<NtfsIndexerStatusSnapshot> RefreshStatusAsync(CancellationToken cancellationToken = default);

	Task<bool> StartOrConnectDaemonAsync(bool allowUacPrompt, CancellationToken cancellationToken = default);

	Task<bool> StopDaemonAsync(CancellationToken cancellationToken = default);

	Task<bool> InstallAndStartWindowsServiceAsync(CancellationToken cancellationToken = default);

	Task<bool> UninstallWindowsServiceAsync(CancellationToken cancellationToken = default);

	NtfsWindowsServiceInfo QueryWindowsServiceInfo();

	Task<bool> RebuildAllVolumesAsync(CancellationToken cancellationToken = default);

	Task<bool> TryPopulateDirectoryAndChildSizesAsync(string directoryPath, CancellationToken cancellationToken = default);

	Task<bool> TryPopulateSpecificFolderSizesAsync(IReadOnlyList<string> folderPaths, CancellationToken cancellationToken = default);

	Task<NtfsInstantSearchResult> TryInstantSearchAsync(
		string rootDirectory,
		string rawQuery,
		RecursiveSearchOptions options,
		CancellationToken cancellationToken = default
	);
}

/// <summary>
/// 运行在普通用户权限（Medium Integrity）主窗口进程内的 NTFS 索引命名管道客户端服务（M12）：
/// 1. 保持主窗口 100% 普通用户权限，彻底避开 Windows UIPI 提权拖拽拦截；
/// 2. 守护在线时 &lt; 0.3 ms 批量取回目录全部子文件夹大小并注入 <see cref="FolderSizeService"/>，全盘百万文件毫秒秒搜；
/// 3. 守护未开启、UAC 取消或访问非 NTFS / 网络盘时，0 阻塞静默返回 <c>false</c> 自动回退至常规 Win32 扫描。
/// </summary>
public sealed class NtfsIndexClientService : INtfsIndexClientService, IDisposable {
	public static NtfsIndexClientService Instance { get; } = new();

	private readonly SemaphoreSlim rpcGate = new(1, 1);
	private readonly string currentUserSid;
	private readonly string userPipeName;
	private string? testPipeOverride;
	private NamedPipeClientStream? activePipe;
	private NtfsIndexerStatusSnapshot latestStatus = NtfsIndexerStatusSnapshot.Disconnected;
	private Timer? heartbeatTimer;
	private int heartbeatBusy;
	private int statusObserverCount;
	private bool isDisposed;

	public NtfsIndexerStatusSnapshot LatestStatus => Volatile.Read(ref latestStatus);

	public bool IsConnectedAndActive =>
		AppSettingsService.Instance.Model.EnableNtfsMftIndex && LatestStatus.IsConnected;

	public event Action? IndexOrStatusChanged;

	private NtfsIndexClientService() {
		currentUserSid = NtfsIndexIpcProtocol.GetCurrentUserSidString();
		userPipeName = NtfsIndexIpcProtocol.BuildDefaultPipeName(currentUserSid);
		heartbeatTimer = new Timer(OnHeartbeatTimerTick, null, dueTime: 900, period: 750);
	}

	internal void OverridePipeNameForTesting(string? testPipeName) {
		rpcGate.Wait();
		try {
			testPipeOverride = string.IsNullOrWhiteSpace(testPipeName) ? null : testPipeName;
			DisposePipeNoLock();
			_ = Interlocked.Exchange(ref latestStatus, NtfsIndexerStatusSnapshot.Disconnected);
		} finally {
			rpcGate.Release();
		}
	}

	public NtfsWindowsServiceInfo QueryWindowsServiceInfo() => NtfsWindowsServiceManager.QueryServiceInfo();

	public void BeginStatusObservation() => _ = Interlocked.Increment(ref statusObserverCount);

	public void EndStatusObservation() {
		int next = Interlocked.Decrement(ref statusObserverCount);
		if (next < 0) {
			_ = Interlocked.Exchange(ref statusObserverCount, 0);
		}
	}

	public bool IsLocalVolumeReady(string? localPath) {
		if (!AppSettingsService.Instance.Model.EnableNtfsMftIndex) {
			return false;
		}
		return LatestStatus.IsDriveReady(localPath);
	}

	private void OnHeartbeatTimerTick(object? state) {
		if (isDisposed) {
			return;
		}

		bool shouldPoll = AppSettingsService.Instance.Model.EnableNtfsMftIndex
			|| LatestStatus.IsConnected
			|| Volatile.Read(ref statusObserverCount) > 0;
		if (!shouldPoll) {
			return;
		}

		if (Interlocked.CompareExchange(ref heartbeatBusy, 1, 0) != 0) {
			return;
		}

		_ = Task.Run(async () => {
			try {
				_ = await RefreshStatusAsync().ConfigureAwait(false);
			} catch {
			} finally {
				_ = Interlocked.Exchange(ref heartbeatBusy, 0);
			}
		});
	}

	public async Task<NtfsIndexerStatusSnapshot> RefreshStatusAsync(CancellationToken cancellationToken = default) {
		NtfsIndexerStatusSnapshot? snap = await ExecuteRpcAsync(
			connectTimeoutMs: 150,
			bw => bw.Write((byte)NtfsIndexOpCode.GetStatus),
			NtfsIndexIpcProtocol.ReadStatusSnapshot,
			cancellationToken
		).ConfigureAwait(false);

		NtfsIndexerStatusSnapshot resolved = snap ?? NtfsIndexerStatusSnapshot.Disconnected;
		UpdateLatestStatus(resolved, forceNotify: false);
		return resolved;
	}

	public async Task<bool> StartOrConnectDaemonAsync(bool allowUacPrompt, CancellationToken cancellationToken = default) {
		NtfsIndexerStatusSnapshot existing = await RefreshStatusAsync(cancellationToken).ConfigureAwait(false);
		if (existing.IsConnected) {
			return true;
		}

		if (!allowUacPrompt) {
			return false;
		}

		// 若已安装 Windows 系统服务但处于已停止态，优先直接拉起系统服务（而非重复启动便携守护）
		NtfsWindowsServiceInfo svcInfo = NtfsWindowsServiceManager.QueryServiceInfo();
		if (svcInfo.IsInstalled) {
			AppLogger.Info(AppLogCategory.NtfsAndMeta, $"Installed NTFS Windows service detected (State={svcInfo.State}); attempting to start service");
			(bool started, _) = await NtfsWindowsServiceManager.RunElevatedServiceControlCommandAsync(
				NtfsIndexIpcProtocol.ServiceStartArgFlag,
				cancellationToken
			).ConfigureAwait(false);
			if (!started) {
				return false;
			}
			return await WaitForDaemonHandshakeAsync(cancellationToken).ConfigureAwait(false);
		}

		string? exePath = Environment.ProcessPath;
		if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) {
			return false;
		}

		bool isDevBuild = NtfsWindowsServiceManager.ShouldStageServiceBinary(exePath);
		bool keepResident = !isDevBuild && AppSettingsService.Instance.Model.KeepNtfsIndexerResident;
		string args = $"{NtfsIndexIpcProtocol.DaemonArgFlag} {NtfsIndexIpcProtocol.ClientSidArgFlag} \"{currentUserSid}\" {NtfsIndexIpcProtocol.KeepResidentArgFlag} {(keepResident ? "true" : "false")}";

		try {
			AppLogger.Info(AppLogCategory.NtfsAndMeta, $"Requesting UAC launch for portable NTFS MFT indexer daemon: Exe=\"{exePath}\", KeepResident={keepResident}");
			ProcessStartInfo psi = new(exePath) {
				Arguments = args,
				UseShellExecute = true,
				Verb = "runas",
				WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
			};
			using Process? proc = Process.Start(psi);
		} catch (System.ComponentModel.Win32Exception ex) {
			// 用户在 UAC 弹窗点击了“否”取消提权 (ERROR_CANCELLED = 1223)
			AppLogger.Warn(AppLogCategory.NtfsAndMeta, $"Starting elevated NTFS daemon was cancelled or failed (NativeErrorCode={ex.NativeErrorCode})", ex);
			return false;
		} catch (Exception ex) {
			AppLogger.Error(AppLogCategory.NtfsAndMeta, "StartNtfsDaemon", ex, "Failed to launch NTFS indexer daemon");
			return false;
		}

		return await WaitForDaemonHandshakeAsync(cancellationToken).ConfigureAwait(false);
	}

	private async Task<bool> WaitForDaemonHandshakeAsync(CancellationToken cancellationToken) {
		Stopwatch sw = Stopwatch.StartNew();
		while (sw.ElapsedMilliseconds < 8000 && !cancellationToken.IsCancellationRequested) {
			await Task.Delay(120, cancellationToken).ConfigureAwait(false);
			NtfsIndexerStatusSnapshot polled = await RefreshStatusAsync(cancellationToken).ConfigureAwait(false);
			if (polled.IsConnected && (polled.Volumes.Count == 0 || polled.ReadyVolumeCount > 0 || sw.ElapsedMilliseconds > 3500)) {
				UpdateLatestStatus(polled, forceNotify: true);
				AppLogger.Info(
					AppLogCategory.NtfsAndMeta,
					$"Connected to NTFS indexer engine: PID={polled.DaemonPid}, Service={polled.IsWindowsService}, ReadyVolumes={polled.ReadyVolumeCount}/{polled.Volumes.Count}, handshake={sw.Elapsed.TotalMilliseconds:F0} ms"
				);
				return true;
			}
		}

		AppLogger.Warn(AppLogCategory.NtfsAndMeta, $"Timed out waiting for NTFS indexer handshake ({sw.Elapsed.TotalMilliseconds:F0} ms)");
		return LatestStatus.IsConnected;
	}

	public async Task<bool> StopDaemonAsync(CancellationToken cancellationToken = default) {
		NtfsIndexerStatusSnapshot current = LatestStatus;
		if (current.IsWindowsService) {
			await rpcGate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try {
				DisposePipeNoLock();
			} finally {
				_ = rpcGate.Release();
			}

			(bool stopped, _) = await NtfsWindowsServiceManager.RunElevatedServiceControlCommandAsync(
				NtfsIndexIpcProtocol.ServiceStopArgFlag,
				cancellationToken
			).ConfigureAwait(false);
			UpdateLatestStatus(NtfsIndexerStatusSnapshot.Disconnected, forceNotify: true);
			return stopped;
		}

		bool? ack = await ExecuteRpcAsync(
			connectTimeoutMs: 120,
			bw => bw.Write((byte)NtfsIndexOpCode.ShutdownDaemon),
			static br => (bool?)br.ReadBoolean(),
			cancellationToken
		).ConfigureAwait(false);

		await rpcGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try {
			DisposePipeNoLock();
		} finally {
			_ = rpcGate.Release();
		}

		UpdateLatestStatus(NtfsIndexerStatusSnapshot.Disconnected, forceNotify: true);
		return ack == true;
	}

	public async Task<bool> InstallAndStartWindowsServiceAsync(CancellationToken cancellationToken = default) {
		// 若当前连着便携 UAC 守护，先优雅停掉它，避免同时驻留两份 MFT 内存索引
		if (LatestStatus.IsConnected && !LatestStatus.IsWindowsService) {
			_ = await StopDaemonAsync(cancellationToken).ConfigureAwait(false);
		}

		await rpcGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try {
			DisposePipeNoLock();
		} finally {
			_ = rpcGate.Release();
		}

		AppLogger.Info(AppLogCategory.NtfsAndMeta, "Requesting NTFS Windows service install and start");
		(bool ok, int code) = await NtfsWindowsServiceManager.RunElevatedServiceControlCommandAsync(
			NtfsIndexIpcProtocol.ServiceInstallArgFlag,
			cancellationToken
		).ConfigureAwait(false);
		if (!ok) {
			AppLogger.Warn(AppLogCategory.NtfsAndMeta, $"NTFS Windows service install/start did not complete (ExitCode={code})");
			IndexOrStatusChanged?.Invoke();
			return false;
		}

		bool connected = await WaitForDaemonHandshakeAsync(cancellationToken).ConfigureAwait(false);
		IndexOrStatusChanged?.Invoke();
		return connected;
	}

	public async Task<bool> UninstallWindowsServiceAsync(CancellationToken cancellationToken = default) {
		await rpcGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try {
			DisposePipeNoLock();
		} finally {
			_ = rpcGate.Release();
		}

		AppLogger.Info(AppLogCategory.NtfsAndMeta, "Requesting NTFS Windows service uninstall");
		(bool ok, int code) = await NtfsWindowsServiceManager.RunElevatedServiceControlCommandAsync(
			NtfsIndexIpcProtocol.ServiceUninstallArgFlag,
			cancellationToken
		).ConfigureAwait(false);
		if (!ok) {
			AppLogger.Warn(AppLogCategory.NtfsAndMeta, $"NTFS Windows service uninstall did not complete (ExitCode={code})");
		}
		_ = await RefreshStatusAsync(cancellationToken).ConfigureAwait(false);
		IndexOrStatusChanged?.Invoke();
		return ok;
	}

	public async Task<bool> RebuildAllVolumesAsync(CancellationToken cancellationToken = default) {
		bool? ack = await ExecuteRpcAsync(
			connectTimeoutMs: 150,
			bw => bw.Write((byte)NtfsIndexOpCode.RebuildAllVolumes),
			static br => (bool?)br.ReadBoolean(),
			cancellationToken
		).ConfigureAwait(false);

		if (ack == true) {
			await Task.Delay(250, cancellationToken).ConfigureAwait(false);
			_ = await RefreshStatusAsync(cancellationToken).ConfigureAwait(false);
			return true;
		}
		return false;
	}

	public async Task<bool> TryPopulateDirectoryAndChildSizesAsync(string directoryPath, CancellationToken cancellationToken = default) {
		if (!AppSettingsService.Instance.Model.EnableNtfsMftIndex
			|| string.IsNullOrWhiteSpace(directoryPath)
			|| directoryPath.Length < 2
			|| directoryPath[1] != ':') {
			return false;
		}

		Dictionary<string, FolderSizeMetrics>? batch = await ExecuteRpcAsync(
			connectTimeoutMs: 80,
			bw => {
				bw.Write((byte)NtfsIndexOpCode.QueryDirectoryChildSizes);
				bw.Write(directoryPath);
			},
			static br => {
				Dictionary<string, FolderSizeMetrics> map = new(StringComparer.OrdinalIgnoreCase);
				return NtfsIndexIpcProtocol.ReadFolderSizesMap(br, map) ? map : null;
			},
			cancellationToken
		).ConfigureAwait(false);

		if (batch is null || batch.Count == 0) {
			return false;
		}

		FolderSizeService.Instance.InjectIndexedMetricsBatch(batch);
		return true;
	}

	public async Task<bool> TryPopulateSpecificFolderSizesAsync(IReadOnlyList<string> folderPaths, CancellationToken cancellationToken = default) {
		if (!AppSettingsService.Instance.Model.EnableNtfsMftIndex || folderPaths is null || folderPaths.Count == 0) {
			return false;
		}

		Dictionary<string, FolderSizeMetrics>? batch = await ExecuteRpcAsync(
			connectTimeoutMs: 80,
			bw => {
				bw.Write((byte)NtfsIndexOpCode.QuerySpecificFolderSizes);
				bw.Write(folderPaths.Count);
				for (int i = 0; i < folderPaths.Count; i++) {
					bw.Write(folderPaths[i]);
				}
			},
			static br => {
				Dictionary<string, FolderSizeMetrics> map = new(StringComparer.OrdinalIgnoreCase);
				return NtfsIndexIpcProtocol.ReadFolderSizesMap(br, map) ? map : null;
			},
			cancellationToken
		).ConfigureAwait(false);

		if (batch is null || batch.Count == 0) {
			return false;
		}

		FolderSizeService.Instance.InjectIndexedMetricsBatch(batch);
		return batch.Count == folderPaths.Count;
	}

	public async Task<NtfsInstantSearchResult> TryInstantSearchAsync(
		string rootDirectory,
		string rawQuery,
		RecursiveSearchOptions options,
		CancellationToken cancellationToken = default
	) {
		if (!AppSettingsService.Instance.Model.EnableNtfsMftIndex
			|| string.IsNullOrWhiteSpace(rootDirectory)
			|| rootDirectory.Length < 2
			|| rootDirectory[1] != ':') {
			return NtfsInstantSearchResult.NotHandled;
		}

		NtfsInstantSearchResult? result = await ExecuteRpcAsync(
			connectTimeoutMs: 80,
			bw => {
				bw.Write((byte)NtfsIndexOpCode.SearchSubtree);
				bw.Write(rootDirectory);
				bw.Write(rawQuery);
				bw.Write(options.IncludeHidden);
				bw.Write(options.IncludeProtectedSystem);
				bw.Write(options.MaxResults);
			},
			NtfsIndexIpcProtocol.ReadSearchResult,
			cancellationToken
		).ConfigureAwait(false);

		return result ?? NtfsInstantSearchResult.NotHandled;
	}

	private async Task<TResult?> ExecuteRpcAsync<TResult>(
		int connectTimeoutMs,
		Action<BinaryWriter> writeRequest,
		Func<BinaryReader, TResult?> readResponse,
		CancellationToken cancellationToken
	) {
		await rpcGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try {
			for (int attempt = 0; attempt < 2; attempt++) {
				NamedPipeClientStream? pipe = await EnsureConnectedPipeLockedAsync(connectTimeoutMs, cancellationToken).ConfigureAwait(false);
				if (pipe is null) {
					return default;
				}

				try {
					using MemoryStream reqMs = new(256);
					using (BinaryWriter bw = new(reqMs, Encoding.UTF8, leaveOpen: true)) {
						writeRequest(bw);
					}

					await NtfsIndexIpcProtocol.WriteFrameAsync(pipe, reqMs.GetBuffer(), (int)reqMs.Length, cancellationToken).ConfigureAwait(false);
					byte[]? respBytes = await NtfsIndexIpcProtocol.ReadFrameAsync(pipe, cancellationToken).ConfigureAwait(false);
					if (respBytes is null) {
						DisposePipeNoLock();
						continue;
					}

					using MemoryStream respMs = new(respBytes, writable: false);
					using BinaryReader br = new(respMs, Encoding.UTF8, leaveOpen: true);
					return readResponse(br);
				} catch (OperationCanceledException) {
					DisposePipeNoLock();
					throw;
				} catch (IOException) {
					DisposePipeNoLock();
				} catch (Exception ex) {
					Debug.WriteLine(ex);
					DisposePipeNoLock();
					return default;
				}
			}
			return default;
		} finally {
			_ = rpcGate.Release();
		}
	}

	private async Task<NamedPipeClientStream?> EnsureConnectedPipeLockedAsync(int timeoutMs, CancellationToken cancellationToken) {
		if (activePipe is not null && activePipe.IsConnected) {
			return activePipe;
		}

		DisposePipeNoLock();

		if (testPipeOverride is not null) {
			return await TryConnectNamedPipeLockedAsync(testPipeOverride, timeoutMs, cancellationToken).ConfigureAwait(false);
		}

		// 1. 最高优先级：优先零 UAC 直连 Everything 同款机器级 Windows 系统服务
		int svcTimeout = Math.Clamp(timeoutMs, 30, 80);
		NamedPipeClientStream? servicePipe = await TryConnectNamedPipeLockedAsync(
			NtfsIndexIpcProtocol.WindowsServicePipeName,
			svcTimeout,
			cancellationToken
		).ConfigureAwait(false);
		if (servicePipe is not null) {
			return servicePipe;
		}

		// 2. 自动回退：连接便携模式按需 UAC 守护进程
		return await TryConnectNamedPipeLockedAsync(userPipeName, timeoutMs, cancellationToken).ConfigureAwait(false);
	}

	private async Task<NamedPipeClientStream?> TryConnectNamedPipeLockedAsync(
		string targetPipeName,
		int timeoutMs,
		CancellationToken cancellationToken
	) {
		NamedPipeClientStream client = new(".", targetPipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
		try {
			await client.ConnectAsync(timeoutMs, cancellationToken).ConfigureAwait(false);
			activePipe = client;
			return client;
		} catch {
			client.Dispose();
			return null;
		}
	}

	private void DisposePipeNoLock() {
		if (activePipe is not null) {
			try {
				activePipe.Dispose();
			} catch {
			}
			activePipe = null;
		}
	}

	private void UpdateLatestStatus(NtfsIndexerStatusSnapshot next, bool forceNotify) {
		NtfsIndexerStatusSnapshot prev = Interlocked.Exchange(ref latestStatus, next);
		bool changed = forceNotify
			|| prev.IsConnected != next.IsConnected
			|| prev.IsWindowsService != next.IsWindowsService
			|| prev.MutationVersion != next.MutationVersion
			|| prev.ReadyVolumeCount != next.ReadyVolumeCount;

		if (changed) {
			IndexOrStatusChanged?.Invoke();
		}
	}

	public void Dispose() {
		if (isDisposed) {
			return;
		}
		isDisposed = true;
		heartbeatTimer?.Dispose();
		heartbeatTimer = null;
		DisposePipeNoLock();
		rpcGate.Dispose();
	}
}
