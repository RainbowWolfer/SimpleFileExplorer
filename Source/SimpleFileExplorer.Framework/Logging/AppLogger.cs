using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.Logging;

public readonly record struct AppLogEntry(
	DateTime Timestamp,
	int ThreadId,
	bool IsUiThread,
	AppLogSeverity Severity,
	AppLogCategory Category,
	string Message
) {
	public string FormatLine() {
		string timePart = Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
		string sevPart = Severity switch {
			AppLogSeverity.Fatal => "FATAL",
			AppLogSeverity.Error => "ERROR",
			AppLogSeverity.Warn => "WARN ",
			AppLogSeverity.Info => "INFO ",
			AppLogSeverity.Debug => "DEBUG",
			AppLogSeverity.Trace => "TRACE",
			_ => "INFO ",
		};
		string threadPart = IsUiThread
			? $"UI-{ThreadId:D2}"
			: $"BG-{ThreadId:D2}";
		string catPart = FormatCategoryTag(Category);
		return $"{timePart} [{sevPart}] [{threadPart}] [{catPart}] {Message}";
	}

	public static string FormatCategoryTag(AppLogCategory category) {
		return category switch {
			AppLogCategory.Lifecycle => "Lifecycle ",
			AppLogCategory.Navigation => "Navigation",
			AppLogCategory.FileSystem => "FileSystem",
			AppLogCategory.FileOps => "FileOps   ",
			AppLogCategory.Archive => "Archive   ",
			AppLogCategory.Preview => "Preview   ",
			AppLogCategory.NtfsAndMeta => "NtfsMeta  ",
			AppLogCategory.UiAndInput => "UiInput   ",
			_ => "General   ",
		};
	}
}

public readonly record struct AppLogDiskStats(
	int LogFileCount,
	int DebugDumpCount,
	long TotalBytes
);

public interface IAppLogService : IDisposable {
	AppLogVerbosity Verbosity { get; }

	AppLogCategory EnabledCategories { get; }

	int RetentionDays { get; }

	bool IsEnabled(AppLogSeverity severity, AppLogCategory category);

	void ApplyConfiguration(AppLogVerbosity verbosity, AppLogCategory categories, int retentionDays);

	void Enqueue(AppLogSeverity severity, AppLogCategory category, string message);

	bool Flush(int timeoutMilliseconds = 1500);

	IReadOnlyList<AppLogEntry> GetRecentEntriesSnapshot(int maxCount = 300);

	string FormatRecentEntriesText(int maxCount = 300);

	AppLogDiskStats QueryDiskStats();

	void ClearAllLogs();
}

/// <summary>
/// 高吞吐、零 UI 阻塞的原生异步分级分类日志服务：
/// 1. 基于无锁 volatile 级别/分类掩码门控 + Channel 单写后台协程批量落盘；
/// 2. 支持按天（sfe-YYYY-MM-DD.log）及单文件体积（默认 20 MB -> .1.log）双维度自动滚动，自动清理超期日志与异常快照；
/// 3. FileShare.ReadWrite | FileShare.Delete 打开流，外部编辑器、预览面板与一键导出诊断包随时并发读取零冲突；
/// 4. 内置最近 300 条内存环形缓冲区，供配置中心免读盘实时检视与一键复制。
/// </summary>
public sealed class AppLogService : IAppLogService {
	public const int RingBufferCapacity = 300;
	public const long DefaultMaxSingleFileBytes = 20L * 1024 * 1024;
	private const int BatchFlushIntervalMs = 240;

	private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

	public static AppLogService Instance { get; } = new(
		logDirectoryPath: null,
		debugDirectoryPath: null,
		filePrefix: "sfe",
		maxSingleFileBytes: DefaultMaxSingleFileBytes
	);

	private abstract class WriterCommand {
	}

	private sealed class WriteEntryCommand(AppLogEntry entry) : WriterCommand {
		public AppLogEntry Entry { get; } = entry;
	}

	private sealed class FlushBarrierCommand : WriterCommand {
		public ManualResetEventSlim Completed { get; } = new(initialState: false);
	}

	private sealed class ClearFilesCommand : WriterCommand {
		public ManualResetEventSlim Completed { get; } = new(initialState: false);
	}

	private volatile string? logDirectoryPath;
	private volatile string? debugDirectoryPath;
	private readonly long maxSingleFileBytes;
	private readonly Channel<WriterCommand> channel;
	private readonly Task writerTask;
	private readonly CancellationTokenSource shutdownCts = new();

	private readonly object ringLock = new();
	private readonly AppLogEntry[] ringBuffer = new AppLogEntry[RingBufferCapacity];
	private int ringHead;
	private int ringCount;

	private volatile string filePrefix;

	private volatile int maxAllowedSeverity = (int)AppLogSeverity.Debug;
	private volatile uint enabledCategoriesMask = (uint)AppLogCategory.All;
	private volatile int retentionDays = 30;
	private volatile int uiThreadId = -1;
	private int isDisposed;

	private StreamWriter? activeWriter;
	private string activeWriterDatePart = string.Empty;
	private int activeRollIndex;
	private long activeFileBytes;
	private DateTime lastRetentionSweepUtc = DateTime.MinValue;

	public AppLogService(
		string? logDirectoryPath,
		string? debugDirectoryPath = null,
		string filePrefix = "sfe",
		long maxSingleFileBytes = DefaultMaxSingleFileBytes
	) {
		this.logDirectoryPath = string.IsNullOrWhiteSpace(logDirectoryPath) ? null : logDirectoryPath;
		this.debugDirectoryPath = string.IsNullOrWhiteSpace(debugDirectoryPath) ? null : debugDirectoryPath;
		this.filePrefix = string.IsNullOrWhiteSpace(filePrefix) ? "sfe" : filePrefix.Trim();
		this.maxSingleFileBytes = maxSingleFileBytes > 4096 ? maxSingleFileBytes : DefaultMaxSingleFileBytes;

		channel = Channel.CreateUnbounded<WriterCommand>(new UnboundedChannelOptions {
			SingleReader = true,
			SingleWriter = false,
			AllowSynchronousContinuations = false,
		});

		writerTask = Task.Factory.StartNew(
			WriterLoopAsync,
			CancellationToken.None,
			TaskCreationOptions.LongRunning,
			TaskScheduler.Default
		).Unwrap();
	}

	public AppLogVerbosity Verbosity => maxAllowedSeverity switch {
		0 => AppLogVerbosity.Off,
		(int)AppLogSeverity.Warn => AppLogVerbosity.WarnAndError,
		(int)AppLogSeverity.Info => AppLogVerbosity.Info,
		(int)AppLogSeverity.Debug => AppLogVerbosity.Debug,
		(int)AppLogSeverity.Trace => AppLogVerbosity.Trace,
		_ => AppLogVerbosity.Debug,
	};

	public AppLogCategory EnabledCategories => (AppLogCategory)enabledCategoriesMask;

	public int RetentionDays => retentionDays;

	public void BindUiThread(int managedThreadId) {
		uiThreadId = managedThreadId;
	}

	public void SetFilePrefix(string prefix) {
		if (!string.IsNullOrWhiteSpace(prefix)) {
			filePrefix = prefix.Trim();
		}
	}

	public void EnableDiskOutput(string logDir, string? debugDir = null, string? prefix = null) {
		if (!string.IsNullOrWhiteSpace(prefix)) {
			filePrefix = prefix.Trim();
		}
		if (!string.IsNullOrWhiteSpace(logDir)) {
			logDirectoryPath = logDir;
		}
		if (!string.IsNullOrWhiteSpace(debugDir)) {
			debugDirectoryPath = debugDir;
		}
	}

	public void WriteExceptionDump(string subFolder, string flag, Exception ex, string? contextMessage = null) {
		string? baseDir = debugDirectoryPath;
		if (string.IsNullOrWhiteSpace(baseDir)) {
			return;
		}

		try {
			string targetDir = Path.Combine(baseDir, subFolder);
			_ = Directory.CreateDirectory(targetDir);

			DateTime now = DateTime.Now;
			string safeFlag = SanitizeDumpFileSegment(flag);
			string fileName = $"{now:yyyy-MM-dd_HH-mm-ss-fff}_{safeFlag}.log";
			string filePath = Path.Combine(targetDir, fileName);

			StringBuilder sb = new(1024);
			_ = sb.AppendLine($"Time: {now:yyyy-MM-dd HH:mm:ss.fff}");
			_ = sb.AppendLine($"App: {AppConfig.AppDisplayName} {AppManagerEx.Instance.FullProductString} ({AppConfig.BuildMode})");
			_ = sb.AppendLine($"Session: {AppManagerEx.Instance.SessionID}");
			_ = sb.AppendLine($"Flag: {flag}");
			if (!string.IsNullOrWhiteSpace(contextMessage)) {
				_ = sb.AppendLine($"Context: {contextMessage}");
			}
			_ = sb.AppendLine($"ThreadId: {Environment.CurrentManagedThreadId}");
			_ = sb.AppendLine("------------------------------------------------------------");
			_ = sb.AppendLine(ex.ToString());

			File.WriteAllText(filePath, sb.ToString(), Utf8NoBom);
		} catch (Exception dumpEx) {
			Debug.WriteLine(dumpEx);
		}
	}

	private static string SanitizeDumpFileSegment(string raw) {
		if (string.IsNullOrWhiteSpace(raw)) {
			return "Exception";
		}
		char[] invalid = Path.GetInvalidFileNameChars();
		StringBuilder sb = new(Math.Min(raw.Length, 48));
		for (int i = 0; i < raw.Length && sb.Length < 48; i++) {
			char ch = raw[i];
			if (Array.IndexOf(invalid, ch) >= 0 || char.IsWhiteSpace(ch)) {
				_ = sb.Append('_');
			} else {
				_ = sb.Append(ch);
			}
		}
		return sb.Length == 0 ? "Exception" : sb.ToString();
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool IsEnabled(AppLogSeverity severity, AppLogCategory category) {
		int threshold = maxAllowedSeverity;
		if ((int)severity > threshold || threshold == 0) {
			return false;
		}
		// Fatal 与 Error 始终穿透分类过滤，确保严重故障绝不因取消勾选某模块而漏记
		if (severity is AppLogSeverity.Fatal or AppLogSeverity.Error) {
			return true;
		}
		return (enabledCategoriesMask & (uint)category) != 0u;
	}

	public void ApplyConfiguration(AppLogVerbosity verbosity, AppLogCategory categories, int retentionDaysValue) {
		maxAllowedSeverity = verbosity switch {
			AppLogVerbosity.Off => 0,
			AppLogVerbosity.WarnAndError => (int)AppLogSeverity.Warn,
			AppLogVerbosity.Info => (int)AppLogSeverity.Info,
			AppLogVerbosity.Debug => (int)AppLogSeverity.Debug,
			AppLogVerbosity.Trace => (int)AppLogSeverity.Trace,
			_ => (int)AppLogSeverity.Debug,
		};
		enabledCategoriesMask = (uint)categories;
		retentionDays = Math.Clamp(retentionDaysValue <= 0 ? 30 : retentionDaysValue, 1, 365);
	}

	public void Enqueue(AppLogSeverity severity, AppLogCategory category, string message) {
		if (Volatile.Read(ref isDisposed) != 0 || string.IsNullOrEmpty(message)) {
			return;
		}
		if (!IsEnabled(severity, category)) {
			return;
		}

		int tid = Environment.CurrentManagedThreadId;
		AppLogEntry entry = new(
			Timestamp: DateTime.Now,
			ThreadId: tid,
			IsUiThread: tid == uiThreadId,
			Severity: severity,
			Category: category,
			Message: message
		);

		lock (ringLock) {
			ringBuffer[ringHead] = entry;
			ringHead = (ringHead + 1) % RingBufferCapacity;
			if (ringCount < RingBufferCapacity) {
				ringCount++;
			}
		}

		_ = channel.Writer.TryWrite(new WriteEntryCommand(entry));

		if (severity == AppLogSeverity.Fatal) {
			_ = Flush(1200);
		}
	}

	public bool Flush(int timeoutMilliseconds = 1500) {
		if (Volatile.Read(ref isDisposed) != 0) {
			return false;
		}

		FlushBarrierCommand barrier = new();
		if (!channel.Writer.TryWrite(barrier)) {
			barrier.Completed.Dispose();
			return false;
		}

		try {
			return barrier.Completed.Wait(Math.Max(50, timeoutMilliseconds));
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		} finally {
			barrier.Completed.Dispose();
		}
	}

	public IReadOnlyList<AppLogEntry> GetRecentEntriesSnapshot(int maxCount = RingBufferCapacity) {
		int cap = Math.Clamp(maxCount, 1, RingBufferCapacity);
		lock (ringLock) {
			if (ringCount == 0) {
				return [];
			}
			int take = Math.Min(cap, ringCount);
			List<AppLogEntry> result = new(take);
			int start = (ringHead - take + RingBufferCapacity) % RingBufferCapacity;
			for (int i = 0; i < take; i++) {
				int idx = (start + i) % RingBufferCapacity;
				result.Add(ringBuffer[idx]);
			}
			return result;
		}
	}

	public string FormatRecentEntriesText(int maxCount = RingBufferCapacity) {
		IReadOnlyList<AppLogEntry> snapshot = GetRecentEntriesSnapshot(maxCount);
		if (snapshot.Count == 0) {
			return string.Empty;
		}
		StringBuilder sb = new(snapshot.Count * 112);
		for (int i = 0; i < snapshot.Count; i++) {
			if (i > 0) {
				_ = sb.AppendLine();
			}
			_ = sb.Append(snapshot[i].FormatLine());
		}
		return sb.ToString();
	}

	public AppLogDiskStats QueryDiskStats() {
		int logCount = 0;
		int debugCount = 0;
		long bytes = 0;

		try {
			if (!string.IsNullOrEmpty(logDirectoryPath) && Directory.Exists(logDirectoryPath)) {
				foreach (string file in Directory.EnumerateFiles(logDirectoryPath, "*.log", SearchOption.TopDirectoryOnly)) {
					try {
						FileInfo fi = new(file);
						if (fi.Exists) {
							logCount++;
							bytes += fi.Length;
						}
					} catch {
					}
				}
			}

			if (!string.IsNullOrEmpty(debugDirectoryPath) && Directory.Exists(debugDirectoryPath)) {
				foreach (string file in Directory.EnumerateFiles(debugDirectoryPath, "*", SearchOption.AllDirectories)) {
					try {
						FileInfo fi = new(file);
						if (fi.Exists) {
							debugCount++;
							bytes += fi.Length;
						}
					} catch {
					}
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		return new AppLogDiskStats(logCount, debugCount, bytes);
	}

	public void ClearAllLogs() {
		lock (ringLock) {
			Array.Clear(ringBuffer, 0, ringBuffer.Length);
			ringHead = 0;
			ringCount = 0;
		}

		if (Volatile.Read(ref isDisposed) != 0) {
			DeleteLogAndDebugFilesCore();
			return;
		}

		ClearFilesCommand cmd = new();
		if (channel.Writer.TryWrite(cmd)) {
			try {
				_ = cmd.Completed.Wait(2500);
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			} finally {
				cmd.Completed.Dispose();
			}
		} else {
			cmd.Completed.Dispose();
		}
	}

	public void Dispose() {
		if (Interlocked.Exchange(ref isDisposed, 1) != 0) {
			return;
		}

		_ = channel.Writer.TryComplete();
		try {
			_ = writerTask.Wait(1500);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		shutdownCts.Cancel();
		shutdownCts.Dispose();
	}

	private async Task WriterLoopAsync() {
		ChannelReader<WriterCommand> reader = channel.Reader;
		try {
			while (await reader.WaitToReadAsync().ConfigureAwait(false)) {
				bool wroteAny = false;
				bool forceImmediateFlush = false;

				while (reader.TryRead(out WriterCommand? command)) {
					switch (command) {
						case WriteEntryCommand writeCmd: {
							WriteEntryToDisk(writeCmd.Entry);
							wroteAny = true;
							if (writeCmd.Entry.Severity is AppLogSeverity.Error or AppLogSeverity.Fatal or AppLogSeverity.Warn) {
								forceImmediateFlush = true;
							}
							break;
						}
						case FlushBarrierCommand flushCmd: {
							FlushActiveWriterSafe();
							flushCmd.Completed.Set();
							wroteAny = false;
							break;
						}
						case ClearFilesCommand clearCmd: {
							CloseActiveWriterSafe();
							DeleteLogAndDebugFilesCore();
							clearCmd.Completed.Set();
							wroteAny = false;
							break;
						}
					}
				}

				if (wroteAny) {
					if (!forceImmediateFlush && !reader.Completion.IsCompleted) {
						await Task.Delay(BatchFlushIntervalMs).ConfigureAwait(false);
						while (reader.TryRead(out WriterCommand? extraCmd)) {
							if (extraCmd is WriteEntryCommand extraWrite) {
								WriteEntryToDisk(extraWrite.Entry);
							} else if (extraCmd is FlushBarrierCommand extraFlush) {
								FlushActiveWriterSafe();
								extraFlush.Completed.Set();
							} else if (extraCmd is ClearFilesCommand extraClear) {
								CloseActiveWriterSafe();
								DeleteLogAndDebugFilesCore();
								extraClear.Completed.Set();
							}
						}
					}
					FlushActiveWriterSafe();
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		} finally {
			CloseActiveWriterSafe();
		}
	}

	private void WriteEntryToDisk(in AppLogEntry entry) {
		if (logDirectoryPath is null) {
			return;
		}

		try {
			DateTime nowUtc = DateTime.UtcNow;
			if ((nowUtc - lastRetentionSweepUtc).TotalHours >= 6.0) {
				lastRetentionSweepUtc = nowUtc;
				SweepExpiredFilesSafe();
			}

			string datePart = entry.Timestamp.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
			EnsureWriterReady(datePart);
			if (activeWriter is null) {
				return;
			}

			string line = entry.FormatLine();
			activeWriter.WriteLine(line);
			activeFileBytes += Utf8NoBom.GetByteCount(line) + 2;

			if (activeFileBytes >= maxSingleFileBytes) {
				CloseActiveWriterSafe();
				activeRollIndex++;
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			CloseActiveWriterSafe();
		}
	}

	private void EnsureWriterReady(string datePart) {
		if (logDirectoryPath is null) {
			return;
		}

		if (!string.Equals(activeWriterDatePart, datePart, StringComparison.Ordinal)) {
			CloseActiveWriterSafe();
			activeWriterDatePart = datePart;
			activeRollIndex = 0;
		}

		if (activeWriter is not null) {
			return;
		}

		_ = Directory.CreateDirectory(logDirectoryPath);

		while (activeRollIndex < 999) {
			string fileName = activeRollIndex == 0
				? $"{filePrefix}-{datePart}.log"
				: $"{filePrefix}-{datePart}.{activeRollIndex}.log";
			string fullPath = Path.Combine(logDirectoryPath, fileName);

			FileInfo existing = new(fullPath);
			if (existing.Exists && existing.Length >= maxSingleFileBytes) {
				activeRollIndex++;
				continue;
			}

			FileStream fs = new(
				fullPath,
				FileMode.Append,
				FileAccess.Write,
				FileShare.ReadWrite | FileShare.Delete,
				bufferSize: 16384
			);
			activeFileBytes = fs.Length;
			activeWriter = new StreamWriter(fs, Utf8NoBom, bufferSize: 16384, leaveOpen: false) {
				NewLine = "\r\n",
				AutoFlush = false,
			};
			break;
		}
	}

	private void FlushActiveWriterSafe() {
		try {
			activeWriter?.Flush();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private void CloseActiveWriterSafe() {
		if (activeWriter is null) {
			return;
		}
		try {
			activeWriter.Flush();
			activeWriter.Dispose();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		} finally {
			activeWriter = null;
			activeFileBytes = 0;
		}
	}

	private void SweepExpiredFilesSafe() {
		DateTime cutoff = DateTime.Now.AddDays(-Math.Max(1, retentionDays));
		SweepFolderOlderThan(logDirectoryPath, "*.log", SearchOption.TopDirectoryOnly, cutoff);
		SweepFolderOlderThan(debugDirectoryPath, "*", SearchOption.AllDirectories, cutoff);
	}

	private static void SweepFolderOlderThan(string? folder, string pattern, SearchOption option, DateTime cutoffLocal) {
		if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) {
			return;
		}
		try {
			foreach (string file in Directory.EnumerateFiles(folder, pattern, option)) {
				try {
					if (File.GetLastWriteTime(file) < cutoffLocal) {
						File.Delete(file);
					}
				} catch {
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private void DeleteLogAndDebugFilesCore() {
		DeleteFilesInFolder(logDirectoryPath, "*.log", SearchOption.TopDirectoryOnly);
		DeleteFilesInFolder(debugDirectoryPath, "*", SearchOption.AllDirectories);
	}

	private static void DeleteFilesInFolder(string? folder, string pattern, SearchOption option) {
		if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) {
			return;
		}
		try {
			foreach (string file in Directory.EnumerateFiles(folder, pattern, option)) {
				try {
					File.Delete(file);
				} catch {
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}
}

/// <summary>
/// 全局零分配插值日志静态门面（同时按需在 Debug\Handled 与 Debug\Fatal 写入结构化异常快照）。
/// </summary>
public static class AppLogger {
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static bool IsEnabled(AppLogSeverity severity, AppLogCategory category) {
		return AppLogService.Instance.IsEnabled(severity, category);
	}

	public static void Trace(AppLogCategory category, string message) {
		if (AppLogService.Instance.IsEnabled(AppLogSeverity.Trace, category)) {
			AppLogService.Instance.Enqueue(AppLogSeverity.Trace, category, message);
		}
	}

	public static void Trace(
		AppLogCategory category,
		[InterpolatedStringHandlerArgument("category")] ref AppLogTraceHandler handler
	) {
		if (handler.IsEnabled) {
			AppLogService.Instance.Enqueue(AppLogSeverity.Trace, category, handler.ToStringAndClear());
		}
	}

	public static void Debug(AppLogCategory category, string message) {
		if (AppLogService.Instance.IsEnabled(AppLogSeverity.Debug, category)) {
			AppLogService.Instance.Enqueue(AppLogSeverity.Debug, category, message);
		}
	}

	public static void Debug(
		AppLogCategory category,
		[InterpolatedStringHandlerArgument("category")] ref AppLogDebugHandler handler
	) {
		if (handler.IsEnabled) {
			AppLogService.Instance.Enqueue(AppLogSeverity.Debug, category, handler.ToStringAndClear());
		}
	}

	public static void Info(AppLogCategory category, string message) {
		if (AppLogService.Instance.IsEnabled(AppLogSeverity.Info, category)) {
			AppLogService.Instance.Enqueue(AppLogSeverity.Info, category, message);
		}
	}

	public static void Info(
		AppLogCategory category,
		[InterpolatedStringHandlerArgument("category")] ref AppLogInfoHandler handler
	) {
		if (handler.IsEnabled) {
			AppLogService.Instance.Enqueue(AppLogSeverity.Info, category, handler.ToStringAndClear());
		}
	}

	public static void Warn(AppLogCategory category, string message, Exception? ex = null) {
		if (!AppLogService.Instance.IsEnabled(AppLogSeverity.Warn, category)) {
			return;
		}
		string full = ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}";
		AppLogService.Instance.Enqueue(AppLogSeverity.Warn, category, full);
	}

	public static void Warn(
		AppLogCategory category,
		[InterpolatedStringHandlerArgument("category")] ref AppLogWarnHandler handler,
		Exception? ex = null
	) {
		if (!handler.IsEnabled) {
			return;
		}
		string msg = handler.ToStringAndClear();
		string full = ex is null ? msg : $"{msg} | {ex.GetType().Name}: {ex.Message}";
		AppLogService.Instance.Enqueue(AppLogSeverity.Warn, category, full);
	}

	public static void Error(
		AppLogCategory category,
		string flag,
		Exception ex,
		string? contextMessage = null,
		bool recordHandledDebugDump = true
	) {
		System.Diagnostics.Debug.WriteLine(ex);
		string prefix = string.IsNullOrWhiteSpace(contextMessage)
			? $"[{flag}] {ex.GetType().FullName}: {ex.Message}"
			: $"[{flag}] {contextMessage} | {ex.GetType().FullName}: {ex.Message}";
		string full = string.IsNullOrWhiteSpace(ex.StackTrace)
			? prefix
			: $"{prefix}\r\n{ex.StackTrace}";

		AppLogService.Instance.Enqueue(AppLogSeverity.Error, category, full);

		if (recordHandledDebugDump && ex is not OperationCanceledException) {
			AppLogService.Instance.WriteExceptionDump("Handled", flag, ex, contextMessage);
		}
	}

	public static void Fatal(
		AppLogCategory category,
		string flag,
		Exception ex,
		string? contextMessage = null
	) {
		System.Diagnostics.Debug.WriteLine(ex);
		string prefix = string.IsNullOrWhiteSpace(contextMessage)
			? $"[{flag}] {ex}"
			: $"[{flag}] {contextMessage}\r\n{ex}";

		AppLogService.Instance.Enqueue(AppLogSeverity.Fatal, category, prefix);
		_ = AppLogService.Instance.Flush(1500);
		AppLogService.Instance.WriteExceptionDump("Fatal", flag, ex, contextMessage);
	}
}

[InterpolatedStringHandler]
public ref struct AppLogTraceHandler {
	private DefaultInterpolatedStringHandler inner;

	public bool IsEnabled { get; }

	public AppLogTraceHandler(int literalLength, int formattedCount, AppLogCategory category, out bool shouldAppend) {
		IsEnabled = AppLogService.Instance.IsEnabled(AppLogSeverity.Trace, category);
		shouldAppend = IsEnabled;
		inner = IsEnabled ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
	}

	public void AppendLiteral(string value) => inner.AppendLiteral(value);

	public void AppendFormatted<T>(T value) => inner.AppendFormatted(value);

	public void AppendFormatted<T>(T value, string? format) => inner.AppendFormatted(value, format);

	public void AppendFormatted(ReadOnlySpan<char> value) => inner.AppendFormatted(value);

	internal string ToStringAndClear() => inner.ToStringAndClear();
}

[InterpolatedStringHandler]
public ref struct AppLogDebugHandler {
	private DefaultInterpolatedStringHandler inner;

	public bool IsEnabled { get; }

	public AppLogDebugHandler(int literalLength, int formattedCount, AppLogCategory category, out bool shouldAppend) {
		IsEnabled = AppLogService.Instance.IsEnabled(AppLogSeverity.Debug, category);
		shouldAppend = IsEnabled;
		inner = IsEnabled ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
	}

	public void AppendLiteral(string value) => inner.AppendLiteral(value);

	public void AppendFormatted<T>(T value) => inner.AppendFormatted(value);

	public void AppendFormatted<T>(T value, string? format) => inner.AppendFormatted(value, format);

	public void AppendFormatted(ReadOnlySpan<char> value) => inner.AppendFormatted(value);

	internal string ToStringAndClear() => inner.ToStringAndClear();
}

[InterpolatedStringHandler]
public ref struct AppLogInfoHandler {
	private DefaultInterpolatedStringHandler inner;

	public bool IsEnabled { get; }

	public AppLogInfoHandler(int literalLength, int formattedCount, AppLogCategory category, out bool shouldAppend) {
		IsEnabled = AppLogService.Instance.IsEnabled(AppLogSeverity.Info, category);
		shouldAppend = IsEnabled;
		inner = IsEnabled ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
	}

	public void AppendLiteral(string value) => inner.AppendLiteral(value);

	public void AppendFormatted<T>(T value) => inner.AppendFormatted(value);

	public void AppendFormatted<T>(T value, string? format) => inner.AppendFormatted(value, format);

	public void AppendFormatted(ReadOnlySpan<char> value) => inner.AppendFormatted(value);

	internal string ToStringAndClear() => inner.ToStringAndClear();
}

[InterpolatedStringHandler]
public ref struct AppLogWarnHandler {
	private DefaultInterpolatedStringHandler inner;

	public bool IsEnabled { get; }

	public AppLogWarnHandler(int literalLength, int formattedCount, AppLogCategory category, out bool shouldAppend) {
		IsEnabled = AppLogService.Instance.IsEnabled(AppLogSeverity.Warn, category);
		shouldAppend = IsEnabled;
		inner = IsEnabled ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
	}

	public void AppendLiteral(string value) => inner.AppendLiteral(value);

	public void AppendFormatted<T>(T value) => inner.AppendFormatted(value);

	public void AppendFormatted<T>(T value, string? format) => inner.AppendFormatted(value, format);

	public void AppendFormatted(ReadOnlySpan<char> value) => inner.AppendFormatted(value);

	internal string ToStringAndClear() => inner.ToStringAndClear();
}
