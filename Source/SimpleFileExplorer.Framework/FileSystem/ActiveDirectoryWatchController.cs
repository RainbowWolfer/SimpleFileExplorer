using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace SimpleFileExplorer.Framework.FileSystem;

public sealed class DirectoryChangeBatch {
	public required string WatchedDirectory { get; init; }

	public required bool HasStructuralChange { get; init; }

	public required bool Overflowed { get; init; }

	public required IReadOnlyDictionary<string, string> RenamedPathMap { get; init; }
}

/// <summary>
/// 面向单活跃目录的防抖节流实时监听器（Debounce + MaxWait 上限双门控）：
/// 1. 单次外部新建/重命名/保存文件在 <see cref="DebounceMilliseconds"/>（默认 220ms）静默后触发一次无感刷新；
/// 2. 编译构建（如 <c>bin/obj</c> 高频刷盘）连续风暴期间，最多每 <see cref="MaxCoalesceWindowMilliseconds"/>（默认 900ms）合并派发一次，彻底杜绝列表闪烁与卡顿；
/// 3. 切走目录或关闭窗口时立即释放 <see cref="FileSystemWatcher"/> 底层句柄，绝不锁死后台目录。
/// </summary>
public sealed class ActiveDirectoryWatchController : IDisposable {
	private readonly object gate = new();
	private readonly int debounceMilliseconds;
	private readonly int maxCoalesceWindowMilliseconds;
	private readonly Action<DirectoryChangeBatch> onBatchReady;

	private FileSystemWatcher? watcher;
	private Timer? flushTimer;
	private string? currentWatchedPath;
	private long batchFirstEventTick;
	private bool hasPendingEvents;
	private bool pendingStructuralChange;
	private bool pendingOverflow;
	private Dictionary<string, string> pendingRenames = new(StringComparer.OrdinalIgnoreCase);
	private bool isDisposed;

	public int DebounceMilliseconds => debounceMilliseconds;

	public int MaxCoalesceWindowMilliseconds => maxCoalesceWindowMilliseconds;

	public string? CurrentWatchedPath {
		get {
			lock (gate) {
				return currentWatchedPath;
			}
		}
	}

	public ActiveDirectoryWatchController(
		Action<DirectoryChangeBatch> onBatchReady,
		int debounceMilliseconds = 220,
		int maxCoalesceWindowMilliseconds = 900
	) {
		ArgumentNullException.ThrowIfNull(onBatchReady);
		this.onBatchReady = onBatchReady;
		this.debounceMilliseconds = Math.Max(40, debounceMilliseconds);
		this.maxCoalesceWindowMilliseconds = Math.Max(this.debounceMilliseconds, maxCoalesceWindowMilliseconds);
	}

	public void WatchLocation(ExplorerLocation location) {
		if (location.Kind != LocationKind.LocalPath || string.IsNullOrWhiteSpace(location.Path)) {
			StopWatching();
			return;
		}

		string normalized = ExplorerLocation.NormalizeLocalPath(location.Path);
		lock (gate) {
			if (isDisposed) {
				return;
			}
			if (watcher is not null && string.Equals(currentWatchedPath, normalized, StringComparison.OrdinalIgnoreCase)) {
				return;
			}
		}

		StopWatching();

		try {
			if (!Directory.Exists(Win32FileSystemNative.ToExtendedLengthPath(normalized))) {
				return;
			}

			FileSystemWatcher nextWatcher = new(normalized) {
				IncludeSubdirectories = false,
				InternalBufferSize = 32768,
				NotifyFilter = NotifyFilters.FileName
					| NotifyFilters.DirectoryName
					| NotifyFilters.Size
					| NotifyFilters.LastWrite
					| NotifyFilters.Attributes,
			};

			nextWatcher.Created += OnCreatedOrDeleted;
			nextWatcher.Deleted += OnCreatedOrDeleted;
			nextWatcher.Renamed += OnRenamed;
			nextWatcher.Changed += OnChanged;
			nextWatcher.Error += OnError;
			nextWatcher.EnableRaisingEvents = true;

			lock (gate) {
				if (isDisposed) {
					DisposeWatcherQuietly(nextWatcher);
					return;
				}
				watcher = nextWatcher;
				currentWatchedPath = normalized;
			}
			AppLogger.Trace(AppLogCategory.FileSystem, $"已挂载目录实时监听: \"{normalized}\"");
		} catch (Exception ex) {
			// 网络盘离线、权限不足或虚拟路径不支持通知时静默降级，绝不影响正常浏览
			AppLogger.Debug(AppLogCategory.FileSystem, $"目录实时监听降级跳过: \"{normalized}\" ({ex.GetType().Name}: {ex.Message})");
		}
	}

	public void StopWatching() {
		FileSystemWatcher? oldWatcher;
		Timer? oldTimer;

		lock (gate) {
			oldWatcher = watcher;
			watcher = null;
			currentWatchedPath = null;

			oldTimer = flushTimer;
			flushTimer = null;
			ResetPendingStateNoLock();
		}

		oldTimer?.Dispose();
		DisposeWatcherQuietly(oldWatcher);
	}

	private void OnCreatedOrDeleted(object sender, FileSystemEventArgs e) {
		RecordIncomingEvent(isStructural: true, isOverflow: false, oldFullPath: null, newFullPath: null);
	}

	private void OnRenamed(object sender, RenamedEventArgs e) {
		RecordIncomingEvent(isStructural: true, isOverflow: false, oldFullPath: e.OldFullPath, newFullPath: e.FullPath);
	}

	private void OnChanged(object sender, FileSystemEventArgs e) {
		RecordIncomingEvent(isStructural: false, isOverflow: false, oldFullPath: null, newFullPath: null);
	}

	private void OnError(object sender, ErrorEventArgs e) {
		Exception? errEx = e.GetException();
		AppLogger.Warn(AppLogCategory.FileSystem, $"FileSystemWatcher 触发缓冲区溢出或异常: \"{CurrentWatchedPath ?? "-"}\"", errEx);
		RecordIncomingEvent(isStructural: true, isOverflow: true, oldFullPath: null, newFullPath: null);
	}

	private void RecordIncomingEvent(bool isStructural, bool isOverflow, string? oldFullPath, string? newFullPath) {
		lock (gate) {
			if (isDisposed || string.IsNullOrEmpty(currentWatchedPath)) {
				return;
			}

			long nowTick = Environment.TickCount64;
			if (!hasPendingEvents) {
				hasPendingEvents = true;
				batchFirstEventTick = nowTick;
			}

			if (isStructural) {
				pendingStructuralChange = true;
			}
			if (isOverflow) {
				pendingOverflow = true;
			}

			if (!string.IsNullOrWhiteSpace(oldFullPath) && !string.IsNullOrWhiteSpace(newFullPath)) {
				string normOld = ExplorerLocation.NormalizeLocalPath(oldFullPath);
				string normNew = ExplorerLocation.NormalizeLocalPath(newFullPath);

				// 支持同一周期内链式重命名 A -> B -> C 合并为 A -> C
				string? chainedOrigin = null;
				foreach (KeyValuePair<string, string> kv in pendingRenames) {
					if (string.Equals(kv.Value, normOld, StringComparison.OrdinalIgnoreCase)) {
						chainedOrigin = kv.Key;
						break;
					}
				}
				if (chainedOrigin is not null) {
					pendingRenames[chainedOrigin] = normNew;
				} else {
					pendingRenames[normOld] = normNew;
				}
			}

			long elapsedSinceFirst = Math.Max(0, nowTick - batchFirstEventTick);
			long remainingToCeiling = Math.Max(15, maxCoalesceWindowMilliseconds - elapsedSinceFirst);
			int dueMs = (int)Math.Min(debounceMilliseconds, remainingToCeiling);

			if (flushTimer is null) {
				flushTimer = new Timer(OnFlushTimerCallback, null, dueMs, Timeout.Infinite);
			} else {
				_ = flushTimer.Change(dueMs, Timeout.Infinite);
			}
		}
	}

	private void OnFlushTimerCallback(object? state) {
		DirectoryChangeBatch? batch = null;

		lock (gate) {
			if (isDisposed || !hasPendingEvents || string.IsNullOrEmpty(currentWatchedPath)) {
				return;
			}

			Dictionary<string, string> capturedRenames = pendingRenames;
			batch = new DirectoryChangeBatch {
				WatchedDirectory = currentWatchedPath,
				HasStructuralChange = pendingStructuralChange,
				Overflowed = pendingOverflow,
				RenamedPathMap = capturedRenames,
			};

			pendingRenames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			hasPendingEvents = false;
			pendingStructuralChange = false;
			pendingOverflow = false;
		}

		try {
			AppLogger.Trace(
				AppLogCategory.FileSystem,
				$"派发目录变更批次: \"{batch.WatchedDirectory}\" (Structural={batch.HasStructuralChange}, Overflow={batch.Overflowed}, Renames={batch.RenamedPathMap.Count})"
			);
			onBatchReady(batch);
		} catch (Exception ex) {
			AppLogger.Error(AppLogCategory.FileSystem, "DirectoryWatchBatch", ex, $"处理目录变更批次异常: {batch.WatchedDirectory}");
		}
	}

	private void ResetPendingStateNoLock() {
		hasPendingEvents = false;
		pendingStructuralChange = false;
		pendingOverflow = false;
		pendingRenames.Clear();
	}

	private static void DisposeWatcherQuietly(FileSystemWatcher? target) {
		if (target is null) {
			return;
		}
		try {
			target.EnableRaisingEvents = false;
			target.Dispose();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	public void Dispose() {
		lock (gate) {
			if (isDisposed) {
				return;
			}
			isDisposed = true;
		}
		StopWatching();
	}
}
