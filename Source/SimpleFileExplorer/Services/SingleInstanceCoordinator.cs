using RW.Common.WPF.Utilities;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Services;

/// <summary>
/// 极速单实例互斥锁与命名管道跨进程参数转发器。
/// 在 WPF <see cref="System.Windows.Application"/> 与 XAML 资源加载之前执行抢锁与转发，
/// 确保二次唤起毫秒级唤醒已有窗口并退出，不触发任何 WPF 渲染或主题初始化。
/// </summary>
internal sealed class SingleInstanceCoordinator : IDisposable {
	private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
	private const int PipeConnectTimeoutMs = 2000;

	private readonly Mutex mutex;
	private readonly string pipeName;
	private CancellationTokenSource? serverCts;
	private int disposed;

	private SingleInstanceCoordinator(Mutex mutex, string pipeName) {
		this.mutex = mutex;
		this.pipeName = pipeName;
	}

	/// <summary>
	/// 尝试抢占主实例互斥锁；若已有实例运行，则激活其窗口并通过命名管道投递命令行参数，返回 <c>false</c>。
	/// </summary>
	public static bool TryAcquirePrimary(
		string mutexName,
		string pipeName,
		string[]? args,
		out SingleInstanceCoordinator? coordinator,
		bool activateExistingWindow = true
	) {
		Mutex? mutex = null;
		bool createdNew = false;
		try {
			mutex = new Mutex(initiallyOwned: true, name: mutexName, out createdNew);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			mutex?.Dispose();
			coordinator = null;
			return true;
		}

		if (createdNew) {
			coordinator = new SingleInstanceCoordinator(mutex, pipeName);
			return true;
		}

		mutex.Dispose();
		coordinator = null;

		if (activateExistingWindow) {
			try {
				using Process current = Process.GetCurrentProcess();
				WindowActivator.ActivateOtherInstanceWindow(current.ProcessName);
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}

		_ = TryForwardArgsToPrimary(pipeName, args);
		return false;
	}

	public static bool TryForwardArgsToPrimary(string pipeName, string[]? args) {
		if (args is null || args.Length == 0) {
			return true;
		}

		string payload = SerializeArgsPayload(args);
		if (string.IsNullOrWhiteSpace(payload)) {
			return true;
		}

		try {
			using NamedPipeClientStream client = new(
				serverName: ".",
				pipeName: pipeName,
				direction: PipeDirection.Out
			);
			client.Connect(PipeConnectTimeoutMs);
			using StreamWriter writer = new(client, Utf8NoBom, bufferSize: 1024, leaveOpen: false) {
				AutoFlush = true,
			};
			writer.WriteLine(payload);
			return true;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		}
	}

	public void StartPipeServer(Action<IReadOnlyList<string>> onArgsReceived) {
		if (Volatile.Read(ref disposed) != 0 || serverCts is not null) {
			return;
		}

		CancellationTokenSource cts = new();
		serverCts = cts;
		_ = Task.Run(() => RunPipeServerLoopAsync(onArgsReceived, cts.Token));
	}

	private async Task RunPipeServerLoopAsync(Action<IReadOnlyList<string>> onArgsReceived, CancellationToken token) {
		int consecutiveCreateErrors = 0;

		while (!token.IsCancellationRequested) {
			NamedPipeServerStream? server = null;
			try {
				server = new NamedPipeServerStream(
					pipeName: pipeName,
					direction: PipeDirection.In,
					maxNumberOfServerInstances: NamedPipeServerStream.MaxAllowedServerInstances,
					transmissionMode: PipeTransmissionMode.Byte,
					options: PipeOptions.Asynchronous
				);
				consecutiveCreateErrors = 0;

				await server.WaitForConnectionAsync(token).ConfigureAwait(false);
				using StreamReader reader = new(server, Utf8NoBom, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
				string? line = await reader.ReadLineAsync(token).ConfigureAwait(false);
				if (!string.IsNullOrWhiteSpace(line)) {
					IReadOnlyList<string> parsedArgs = ParseArgsPayload(line);
					if (parsedArgs.Count > 0) {
						try {
							onArgsReceived(parsedArgs);
						} catch (Exception cbEx) {
							Debug.WriteLine(cbEx);
						}
					}
				}
			} catch (OperationCanceledException) {
				break;
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				consecutiveCreateErrors++;
				if (consecutiveCreateErrors > 5) {
					break;
				}
				try {
					await Task.Delay(150, token).ConfigureAwait(false);
				} catch (OperationCanceledException) {
					break;
				}
			} finally {
				server?.Dispose();
			}
		}
	}

	internal static string SerializeArgsPayload(string[] args) {
		List<string> cleaned = new(args.Length);
		for (int i = 0; i < args.Length; i++) {
			if (!string.IsNullOrWhiteSpace(args[i])) {
				cleaned.Add(args[i]);
			}
		}
		if (cleaned.Count == 0) {
			return string.Empty;
		}
		return JsonSerializer.Serialize(cleaned);
	}

	internal static IReadOnlyList<string> ParseArgsPayload(string line) {
		string trimmed = line.Trim();
		if (trimmed.Length == 0) {
			return [];
		}

		if (trimmed[0] == '[') {
			try {
				string[]? parsed = JsonSerializer.Deserialize<string[]>(trimmed);
				if (parsed is { Length: > 0 }) {
					return parsed;
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}

		return trimmed.Split('|', StringSplitOptions.RemoveEmptyEntries);
	}

	public void Dispose() {
		if (Interlocked.Exchange(ref disposed, 1) != 0) {
			return;
		}

		try {
			serverCts?.Cancel();
			serverCts?.Dispose();
			serverCts = null;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		try {
			mutex.ReleaseMutex();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		try {
			mutex.Dispose();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}
}
