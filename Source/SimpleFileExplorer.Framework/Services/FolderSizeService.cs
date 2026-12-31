using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.Services;

public readonly record struct FolderSizeMetrics(
	long TotalBytes,
	long FileCount,
	long SubdirectoryCount,
	long ComputedUtcTicks,
	bool IsPartialInProgress = false
);

public sealed class PersistedFolderSizeEntry {
	public string Path { get; set; } = string.Empty;

	public long TotalBytes { get; set; }

	public long FileCount { get; set; }

	public long SubdirectoryCount { get; set; }

	public long ComputedUtcTicks { get; set; }
}

public sealed class PersistedFolderSizeCacheDocument {
	public List<PersistedFolderSizeEntry> Entries { get; set; } = [];
}

public interface IFolderSizeService {
	event Action? CacheUpdated;

	int CachedCount { get; }

	bool TryGetCachedMetrics(string folderPath, out FolderSizeMetrics metrics);

	Task CalculateFoldersAsync(
		IReadOnlyList<string> folderPaths,
		Action<string, FolderSizeMetrics>? onFolderUpdated = null,
		CancellationToken cancellationToken = default
	);

	void ClearDirectoryChildrenCache(string parentDirectoryPath);

	void ClearAllCache();

	void SyncPersistencePolicy();

	void InvalidateAffectedPathsAndAncestors(IEnumerable<string> modifiedPaths);

	void InjectIndexedMetricsBatch(IReadOnlyDictionary<string, FolderSizeMetrics> indexedBatch);

	Task QuiescePathsAsync(IReadOnlyList<string> normalizedTargets, int timeoutMilliseconds = 600);
}

/// <summary>
/// 高速并发文件夹大小与文件计数服务（支持流式跳字反馈与 5,000 条跨会话有界持久化缓存）：
/// 1. 直调 Win32 <c>FindFirstFileExW</c>（<c>FindExInfoBasic</c> + <c>FIND_FIRST_EX_LARGE_FETCH</c>），遍历普通文件全程零托管字符串分配；
/// 2. 自动跳过重解析点（符号链接 / Junction），防止跨目录重复累计与无限环路；
/// 3. 大目录每 180ms 推送一次实时递增快照并支持 <c>Esc</c> 毫秒级取消（取消时不污染已落盘的完整缓存）。
/// </summary>
public sealed class FolderSizeService : IFolderSizeService {
	private const int MaxPersistedEntries = 5000;
	private const int SaveDebounceMilliseconds = 900;
	private const long LiveProgressReportIntervalMs = 180;

	public static FolderSizeService Instance { get; } = new();

	private sealed class ActiveCalcScope {
		public required CancellationTokenSource QuiesceCts { get; init; }
		public required IReadOnlyList<string> Targets { get; init; }
		public readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
	}

	private readonly ConcurrentDictionary<string, FolderSizeMetrics> cache = new(StringComparer.OrdinalIgnoreCase);
	private readonly ConcurrentDictionary<string, FolderSizeMetrics> transientInProgress = new(StringComparer.OrdinalIgnoreCase);
	private readonly ConcurrentDictionary<ActiveCalcScope, byte> activeCalcScopes = new();
	private readonly object saveGate = new();
	private readonly string cacheFilePath;
	private Timer? saveTimer;

	public event Action? CacheUpdated;

	public int CachedCount => cache.Count;

	private FolderSizeService() : this(FolderConfig.FolderSizeCacheFilePath, autoLoadFromDisk: true) {
	}

	internal FolderSizeService(string cacheFilePath, bool autoLoadFromDisk) {
		this.cacheFilePath = cacheFilePath;
		if (autoLoadFromDisk && AppSettingsService.Instance.Model.CacheFolderSizes) {
			LoadPersistedCacheQuietly();
		}
	}

	public bool TryGetCachedMetrics(string folderPath, out FolderSizeMetrics metrics) {
		if (string.IsNullOrWhiteSpace(folderPath)) {
			metrics = default;
			return false;
		}

		if (transientInProgress.TryGetValue(folderPath, out metrics)) {
			return true;
		}

		if (cache.TryGetValue(folderPath, out metrics)) {
			return true;
		}

		string normalized = ExplorerLocation.NormalizeLocalPath(folderPath);
		if (!ReferenceEquals(normalized, folderPath)) {
			if (transientInProgress.TryGetValue(normalized, out metrics)) {
				return true;
			}
			if (cache.TryGetValue(normalized, out metrics)) {
				return true;
			}
		}

		metrics = default;
		return false;
	}

	public Task CalculateFoldersAsync(
		IReadOnlyList<string> folderPaths,
		Action<string, FolderSizeMetrics>? onFolderUpdated = null,
		CancellationToken cancellationToken = default
	) => CalculateFoldersCoreAsync(folderPaths, onFolderUpdated, allowMftFastPath: true, cancellationToken);

	internal Task CalculateFoldersFromDiskAsync(
		IReadOnlyList<string> folderPaths,
		Action<string, FolderSizeMetrics>? onFolderUpdated = null,
		CancellationToken cancellationToken = default
	) => CalculateFoldersCoreAsync(folderPaths, onFolderUpdated, allowMftFastPath: false, cancellationToken);

	private async Task CalculateFoldersCoreAsync(
		IReadOnlyList<string> folderPaths,
		Action<string, FolderSizeMetrics>? onFolderUpdated,
		bool allowMftFastPath,
		CancellationToken cancellationToken
	) {
		if (folderPaths is null || folderPaths.Count == 0 || cancellationToken.IsCancellationRequested) {
			return;
		}

		List<string> normalizedTargets = new(folderPaths.Count);
		HashSet<string> dedup = new(StringComparer.OrdinalIgnoreCase);
		foreach (string raw in folderPaths) {
			if (string.IsNullOrWhiteSpace(raw)) {
				continue;
			}
			string norm = ExplorerLocation.NormalizeLocalPath(raw);
			if (norm.Length > 0 && dedup.Add(norm)) {
				normalizedTargets.Add(norm);
			}
		}

		if (normalizedTargets.Count == 0 || cancellationToken.IsCancellationRequested) {
			return;
		}

		// M12 极速通道：仅在全局单例且后台 NTFS MFT 索引守护在线时直接 < 0.5ms 批量回填，独立测试实例走真实磁盘扫描
		if (allowMftFastPath && ReferenceEquals(this, Instance) && AppSettingsService.Instance.Model.EnableNtfsMftIndex) {
			try {
				bool allFromMft = await NtfsIndexClientService.Instance
					.TryPopulateSpecificFolderSizesAsync(normalizedTargets, cancellationToken)
					.ConfigureAwait(false);
				if (allFromMft) {
					if (onFolderUpdated is not null) {
						foreach (string dir in normalizedTargets) {
							if (cache.TryGetValue(dir, out FolderSizeMetrics m)) {
								onFolderUpdated(dir, m);
							}
						}
					}
					return;
				}
			} catch (OperationCanceledException) {
				return;
			}
		}

		if (cancellationToken.IsCancellationRequested) {
			return;
		}

		using CancellationTokenSource quiesceCts = new();
		CancellationTokenSource? linkedCts = null;
		try {
			linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quiesceCts.Token);
		} catch (ObjectDisposedException) {
			return;
		}
		using CancellationTokenSource ownedLinkedCts = linkedCts;
		ActiveCalcScope scope = new() {
			QuiesceCts = quiesceCts,
			Targets = normalizedTargets,
		};
		_ = activeCalcScopes.TryAdd(scope, 0);

		ParallelOptions parallelOptions = new() {
			MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 6),
			CancellationToken = ownedLinkedCts.Token,
		};

		bool anyCompleted = false;
		long lastLiveBroadcastTick = 0;

		void ThrottledBroadcastLiveRender() {
			long now = Environment.TickCount64;
			long prev = Interlocked.Read(ref lastLiveBroadcastTick);
			if (now - prev >= 120 && Interlocked.CompareExchange(ref lastLiveBroadcastTick, now, prev) == prev) {
				CacheUpdated?.Invoke();
			}
		}

		try {
			await Parallel.ForEachAsync(normalizedTargets, parallelOptions, (targetDir, token) => {
				if (token.IsCancellationRequested || ExplorerSelfHandleCoordinator.IsPathBlocked(targetDir)) {
					return ValueTask.CompletedTask;
				}

				try {
					FolderSizeMetrics finalMetrics = ComputeSingleFolderCore(
						targetDir,
						partial => {
							transientInProgress[targetDir] = partial;
							onFolderUpdated?.Invoke(targetDir, partial);
							ThrottledBroadcastLiveRender();
						},
						token,
						out bool wasCancelled
					);

					_ = transientInProgress.TryRemove(targetDir, out _);
					if (!wasCancelled && !token.IsCancellationRequested) {
						cache[targetDir] = finalMetrics;
						anyCompleted = true;
						onFolderUpdated?.Invoke(targetDir, finalMetrics);
						ThrottledBroadcastLiveRender();
					}
				} catch (Exception ex) {
					Debug.WriteLine(ex);
					_ = transientInProgress.TryRemove(targetDir, out _);
				}
				return ValueTask.CompletedTask;
			}).ConfigureAwait(false);
		} catch (OperationCanceledException) {
		} finally {
			foreach (string dir in normalizedTargets) {
				_ = transientInProgress.TryRemove(dir, out _);
			}
			_ = activeCalcScopes.TryRemove(scope, out _);
			_ = scope.Completion.TrySetResult();
		}

		if (anyCompleted) {
			SchedulePersistToDisk();
			CacheUpdated?.Invoke();
		} else {
			CacheUpdated?.Invoke();
		}
	}

	public void ClearDirectoryChildrenCache(string parentDirectoryPath) {
		if (string.IsNullOrWhiteSpace(parentDirectoryPath)) {
			return;
		}

		string normParent = ExplorerLocation.NormalizeLocalPath(parentDirectoryPath);
		string childPrefix = normParent.EndsWith('\\') ? normParent : normParent + '\\';
		bool removedAny = cache.TryRemove(normParent, out _);

		foreach (string key in cache.Keys) {
			if (key.StartsWith(childPrefix, StringComparison.OrdinalIgnoreCase)) {
				string remainder = key[childPrefix.Length..];
				if (!remainder.Contains('\\')) {
					if (cache.TryRemove(key, out _)) {
						removedAny = true;
					}
				}
			}
		}

		if (removedAny) {
			SchedulePersistToDisk();
			CacheUpdated?.Invoke();
		}
	}

	public void ClearAllCache() {
		transientInProgress.Clear();
		cache.Clear();
		try {
			if (File.Exists(cacheFilePath)) {
				File.Delete(cacheFilePath);
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		CacheUpdated?.Invoke();
	}

	public void SyncPersistencePolicy() {
		if (AppSettingsService.Instance.Model.CacheFolderSizes) {
			if (!cache.IsEmpty) {
				SchedulePersistToDisk();
			}
			return;
		}

		lock (saveGate) {
			_ = saveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
		}
		try {
			if (File.Exists(cacheFilePath)) {
				File.Delete(cacheFilePath);
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	public void InvalidateAffectedPathsAndAncestors(IEnumerable<string> modifiedPaths) {
		if (modifiedPaths is null || cache.IsEmpty) {
			return;
		}

		bool removedAny = false;
		foreach (string raw in modifiedPaths) {
			if (string.IsNullOrWhiteSpace(raw)) {
				continue;
			}
			string? walk = ExplorerLocation.NormalizeLocalPath(raw);
			while (!string.IsNullOrEmpty(walk)) {
				if (cache.TryRemove(walk, out _)) {
					removedAny = true;
				}
				string? nextParent = Path.GetDirectoryName(walk);
				if (string.IsNullOrEmpty(nextParent) || string.Equals(nextParent, walk, StringComparison.OrdinalIgnoreCase)) {
					break;
				}
				walk = nextParent;
			}
		}

		if (removedAny) {
			SchedulePersistToDisk();
			CacheUpdated?.Invoke();
		}
	}

	public void InjectIndexedMetricsBatch(IReadOnlyDictionary<string, FolderSizeMetrics> indexedBatch) {
		if (indexedBatch is null || indexedBatch.Count == 0) {
			return;
		}

		bool anyChanged = false;
		foreach (KeyValuePair<string, FolderSizeMetrics> kv in indexedBatch) {
			if (string.IsNullOrWhiteSpace(kv.Key)) {
				continue;
			}
			string norm = ExplorerLocation.NormalizeLocalPath(kv.Key);
			if (!cache.TryGetValue(norm, out FolderSizeMetrics prev)
				|| prev.TotalBytes != kv.Value.TotalBytes
				|| prev.FileCount != kv.Value.FileCount
				|| prev.SubdirectoryCount != kv.Value.SubdirectoryCount) {
				cache[norm] = kv.Value;
				anyChanged = true;
			}
		}

		if (anyChanged) {
			CacheUpdated?.Invoke();
		}
	}

	public async Task QuiescePathsAsync(IReadOnlyList<string> normalizedTargets, int timeoutMilliseconds = 600) {
		if (normalizedTargets is null || normalizedTargets.Count == 0 || activeCalcScopes.IsEmpty) {
			return;
		}

		List<Task> waitTasks = [];
		foreach (ActiveCalcScope scope in activeCalcScopes.Keys) {
			bool overlaps = false;
			for (int i = 0; i < scope.Targets.Count; i++) {
				if (ExplorerSelfHandleCoordinator.PathsOverlapHierarchy(scope.Targets[i], normalizedTargets)) {
					overlaps = true;
					break;
				}
			}
			if (overlaps) {
				try {
					scope.QuiesceCts.Cancel();
				} catch (Exception ex) {
					Debug.WriteLine(ex);
				}
				waitTasks.Add(scope.Completion.Task);
			}
		}

		if (waitTasks.Count > 0) {
			_ = await Task.WhenAny(Task.WhenAll(waitTasks), Task.Delay(Math.Max(50, timeoutMilliseconds))).ConfigureAwait(false);
		}
	}

	private static unsafe FolderSizeMetrics ComputeSingleFolderCore(
		string rootFolderPath,
		Action<FolderSizeMetrics> onPartialProgress,
		CancellationToken cancellationToken,
		out bool wasCancelled
	) {
		wasCancelled = false;
		if (cancellationToken.IsCancellationRequested || ExplorerSelfHandleCoordinator.IsPathBlocked(rootFolderPath)) {
			wasCancelled = true;
			return default;
		}

		long totalBytes = 0;
		long fileCount = 0;
		long subdirCount = 0;
		long lastProgressTick = Environment.TickCount64;

		Stack<string> pendingDirs = new(64);
		pendingDirs.Push(rootFolderPath);

		while (pendingDirs.Count > 0) {
			if (cancellationToken.IsCancellationRequested) {
				wasCancelled = true;
				return default;
			}
			string currentDir = pendingDirs.Pop();
			if (ExplorerSelfHandleCoordinator.IsPathBlocked(currentDir)) {
				wasCancelled = true;
				return default;
			}

			string searchPattern = Win32FileSystemNative.ToExtendedSearchPattern(currentDir);
			nint handle = Win32FileSystemNative.FindFirstFileExW(
				searchPattern,
				Win32FileSystemNative.FindexInfoLevels.FindExInfoBasic,
				out Win32FileSystemNative.Win32FindDataW findData,
				Win32FileSystemNative.FindexSearchOps.FindExSearchNameMatch,
				0,
				Win32FileSystemNative.FindFirstExLargeFetch
			);

			if (handle == Win32FileSystemNative.InvalidHandleValue) {
				continue;
			}

			string? lazyDirPrefix = null;

			try {
				int iteration = 0;
				do {
					if ((++iteration & 511) == 0) {
						if (cancellationToken.IsCancellationRequested || ExplorerSelfHandleCoordinator.IsPathBlocked(currentDir)) {
							wasCancelled = true;
							return default;
						}
						long nowTick = Environment.TickCount64;
						if (nowTick - lastProgressTick >= LiveProgressReportIntervalMs) {
							lastProgressTick = nowTick;
							onPartialProgress(new FolderSizeMetrics(
								TotalBytes: totalBytes,
								FileCount: fileCount,
								SubdirectoryCount: subdirCount,
								ComputedUtcTicks: 0,
								IsPartialInProgress: true
							));
						}
					}

					char c0 = findData.FileName[0];
					if (c0 == '.') {
						char c1 = findData.FileName[1];
						if (c1 == '\0' || (c1 == '.' && findData.FileName[2] == '\0')) {
							continue;
						}
					}

					FileAttributes attrs = (FileAttributes)findData.FileAttributes;
					bool isDir = (attrs & FileAttributes.Directory) != 0;

					if (isDir) {
						subdirCount++;
						// 跳过符号链接与目录联接（ReparsePoint），杜绝重复统计与环路死循环
						if ((attrs & FileAttributes.ReparsePoint) != 0) {
							continue;
						}

						ReadOnlySpan<char> dirNameSpan = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(findData.FileName);
						if (dirNameSpan.IsEmpty) {
							continue;
						}

						lazyDirPrefix ??= currentDir.EndsWith('\\') ? currentDir : currentDir + "\\";
						pendingDirs.Push(string.Concat(lazyDirPrefix, dirNameSpan));
					} else {
						fileCount++;
						totalBytes += findData.FileSize;
					}
				} while (Win32FileSystemNative.FindNextFileW(handle, out findData));
			} finally {
				_ = Win32FileSystemNative.FindClose(handle);
			}

			long postDirTick = Environment.TickCount64;
			if (postDirTick - lastProgressTick >= LiveProgressReportIntervalMs) {
				lastProgressTick = postDirTick;
				onPartialProgress(new FolderSizeMetrics(
					TotalBytes: totalBytes,
					FileCount: fileCount,
					SubdirectoryCount: subdirCount,
					ComputedUtcTicks: 0,
					IsPartialInProgress: true
				));
			}
		}

		return new FolderSizeMetrics(
			TotalBytes: totalBytes,
			FileCount: fileCount,
			SubdirectoryCount: subdirCount,
			ComputedUtcTicks: DateTime.UtcNow.Ticks,
			IsPartialInProgress: false
		);
	}

	private void SchedulePersistToDisk() {
		if (!AppSettingsService.Instance.Model.CacheFolderSizes) {
			return;
		}

		lock (saveGate) {
			if (saveTimer is null) {
				saveTimer = new Timer(_ => FlushPersistedCacheNow(), null, SaveDebounceMilliseconds, Timeout.Infinite);
			} else {
				_ = saveTimer.Change(SaveDebounceMilliseconds, Timeout.Infinite);
			}
		}
	}

	internal void FlushPersistedCacheNow() {
		if (!AppSettingsService.Instance.Model.CacheFolderSizes) {
			return;
		}

		try {
			List<PersistedFolderSizeEntry> items = new(Math.Min(cache.Count, MaxPersistedEntries + 256));
			foreach (KeyValuePair<string, FolderSizeMetrics> kv in cache) {
				if (!kv.Value.IsPartialInProgress) {
					items.Add(new PersistedFolderSizeEntry {
						Path = kv.Key,
						TotalBytes = kv.Value.TotalBytes,
						FileCount = kv.Value.FileCount,
						SubdirectoryCount = kv.Value.SubdirectoryCount,
						ComputedUtcTicks = kv.Value.ComputedUtcTicks,
					});
				}
			}

			if (items.Count > MaxPersistedEntries) {
				items.Sort((a, b) => b.ComputedUtcTicks.CompareTo(a.ComputedUtcTicks));
				for (int i = MaxPersistedEntries; i < items.Count; i++) {
					_ = cache.TryRemove(items[i].Path, out _);
				}
				items.RemoveRange(MaxPersistedEntries, items.Count - MaxPersistedEntries);
			}

			PersistedFolderSizeCacheDocument doc = new() {
				Entries = items,
			};

			string? dir = Path.GetDirectoryName(cacheFilePath);
			if (!string.IsNullOrEmpty(dir)) {
				_ = Directory.CreateDirectory(dir);
			}

			string tempPath = cacheFilePath + ".tmp";
			string json = JsonSerializer.Serialize(doc);
			File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
			File.Move(tempPath, cacheFilePath, overwrite: true);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private void LoadPersistedCacheQuietly() {
		try {
			if (!File.Exists(cacheFilePath)) {
				return;
			}
			string json = File.ReadAllText(cacheFilePath, Encoding.UTF8);
			PersistedFolderSizeCacheDocument? doc = JsonSerializer.Deserialize<PersistedFolderSizeCacheDocument>(json);
			if (doc?.Entries is null) {
				return;
			}

			foreach (PersistedFolderSizeEntry item in doc.Entries) {
				if (!string.IsNullOrWhiteSpace(item.Path) && item.TotalBytes >= 0) {
					cache[ExplorerLocation.NormalizeLocalPath(item.Path)] = new FolderSizeMetrics(
						TotalBytes: item.TotalBytes,
						FileCount: item.FileCount,
						SubdirectoryCount: item.SubdirectoryCount,
						ComputedUtcTicks: item.ComputedUtcTicks,
						IsPartialInProgress: false
					);
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}
}
