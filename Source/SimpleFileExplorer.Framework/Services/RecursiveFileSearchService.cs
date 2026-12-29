using SimpleFileExplorer.Framework.FileSystem;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.Services;

public readonly record struct RecursiveSearchOptions(
	bool IncludeHidden = false,
	bool IncludeProtectedSystem = false,
	int MaxResults = 50000,
	int BatchFlushIntervalMs = 100,
	int BatchFlushCountThreshold = 128,
	RecursiveSearchFilterProfile? FilterProfile = null,
	CompiledCustomHideFilter? CustomHideFilter = null
);

public sealed class RecursiveSearchProgressBatch {
	public required FileEntry[] NewMatches { get; init; }

	public required int TotalMatchedSoFar { get; init; }

	public required int ScannedDirectoryCount { get; init; }

	public required double ElapsedMilliseconds { get; init; }
}

public sealed class RecursiveSearchSummary {
	public required bool WasCancelled { get; init; }

	public required bool ReachedResultCap { get; init; }

	public required int TotalMatchedCount { get; init; }

	public required int ScannedDirectoryCount { get; init; }

	public required double ElapsedMilliseconds { get; init; }
}

public interface IRecursiveFileSearchService {
	Task<RecursiveSearchSummary> SearchDirectoryStreamingAsync(
		string rootDirectory,
		FileQueryMatcher matcher,
		RecursiveSearchOptions options,
		Action<RecursiveSearchProgressBatch> onProgressBatch,
		CancellationToken cancellationToken = default
	);
}

/// <summary>
/// 基于 Win32 <c>FindFirstFileExW</c> 多工作线程并发的流式递归搜索引擎：
/// 1. 自动跳过重解析点（Junction / Symlink）子目录递归，彻底杜绝符号链接死循环；
/// 2. 支持多维筛选条件（目标类型、文件大小区间、修改时间窗口、递归深度、自定义隐藏规则、压缩包内穿透与流式文件内容扫描）；
/// 3. 边扫描边按 100ms / 128 条阈值流式推送增量结果至虚拟化列表，支持任意时刻毫秒级取消；
/// 4. 内置结果上限熔断（默认 50,000 条），仅在全部条件满足后才计入命中额度。
/// </summary>
public sealed class RecursiveFileSearchService : IRecursiveFileSearchService {
	public static RecursiveFileSearchService Instance { get; } = new();

	private readonly record struct DirectoryScanWork(string Path, int Depth);

	private readonly record struct DiscoveredArchiveWork(string ArchivePath, int ArchiveItemDepth);

	private sealed class ResolvedFilterContext {
		public required RecursiveSearchFilterProfile Profile { get; init; }

		public required bool IncludeHidden { get; init; }

		public required bool IncludeProtectedSystem { get; init; }

		public required long? MinSizeBytes { get; init; }

		public required long? MaxSizeBytes { get; init; }

		public required bool HasSizeBounds { get; init; }

		public required DateTime ReferenceLocalNow { get; init; }

		public required DateTime? MinModifiedLocal { get; init; }

		public required FileContentSearchMatcher? ContentMatcher { get; init; }

		public required CompiledCustomHideFilter CustomHideFilter { get; init; }
	}

	private RecursiveFileSearchService() {
	}

	public async Task<RecursiveSearchSummary> SearchDirectoryStreamingAsync(
		string rootDirectory,
		FileQueryMatcher matcher,
		RecursiveSearchOptions options,
		Action<RecursiveSearchProgressBatch> onProgressBatch,
		CancellationToken cancellationToken = default
	) {
		ArgumentNullException.ThrowIfNull(matcher);
		ArgumentNullException.ThrowIfNull(onProgressBatch);

		Stopwatch sw = Stopwatch.StartNew();
		RecursiveSearchFilterProfile profile = options.FilterProfile ?? RecursiveSearchFilterProfile.Default;

		if (string.IsNullOrWhiteSpace(rootDirectory)
			|| !matcher.HasEffectiveCriteria
			|| !profile.TryResolveSizeBounds(out long? minSizeBytes, out long? maxSizeBytes, out _)) {
			return new RecursiveSearchSummary {
				WasCancelled = false,
				ReachedResultCap = false,
				TotalMatchedCount = 0,
				ScannedDirectoryCount = 0,
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
			};
		}

		string normalizedRoot = ExplorerLocation.NormalizeLocalPath(rootDirectory);
		if (!Directory.Exists(Win32FileSystemNative.ToExtendedLengthPath(normalizedRoot))) {
			return new RecursiveSearchSummary {
				WasCancelled = false,
				ReachedResultCap = false,
				TotalMatchedCount = 0,
				ScannedDirectoryCount = 0,
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
			};
		}

		DateTime referenceNow = DateTime.Now;
		ResolvedFilterContext filterCtx = new() {
			Profile = profile,
			IncludeHidden = profile.ResolveIncludeHidden(options.IncludeHidden),
			IncludeProtectedSystem = options.IncludeProtectedSystem,
			MinSizeBytes = minSizeBytes,
			MaxSizeBytes = maxSizeBytes,
			HasSizeBounds = minSizeBytes.HasValue || maxSizeBytes.HasValue,
			ReferenceLocalNow = referenceNow,
			MinModifiedLocal = profile.ResolveMinModifiedLocalTime(referenceNow),
			ContentMatcher = profile.HasContentConstraint
				? new FileContentSearchMatcher(profile.ContentQuery, profile.CaseSensitive)
				: null,
			CustomHideFilter = profile.ApplyCustomHideRules
				? (options.CustomHideFilter ?? CompiledCustomHideFilter.Compile(AppSettingsService.Instance.Model.CustomHideRules))
				: CompiledCustomHideFilter.Empty,
		};

		int maxResults = options.MaxResults > 0 ? options.MaxResults : 50000;
		int flushIntervalMs = Math.Max(30, options.BatchFlushIntervalMs);
		int flushCountThreshold = Math.Max(16, options.BatchFlushCountThreshold);
		int workerCount = Math.Clamp(Environment.ProcessorCount, 2, 8);

		Channel<FileEntry> hitChannel = Channel.CreateUnbounded<FileEntry>(new UnboundedChannelOptions {
			SingleReader = true,
			SingleWriter = false,
		});

		ConcurrentQueue<DirectoryScanWork> dirQueue = new();
		dirQueue.Enqueue(new DirectoryScanWork(normalizedRoot, 0));

		int pendingDirectories = 1;
		int scannedDirectories = 0;
		int matchedCount = 0;
		int reachedCapFlag = 0;

		if (cancellationToken.IsCancellationRequested) {
			return new RecursiveSearchSummary {
				WasCancelled = true,
				ReachedResultCap = false,
				TotalMatchedCount = 0,
				ScannedDirectoryCount = 0,
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
			};
		}

		CancellationTokenSource? rawInternalCts = null;
		try {
			rawInternalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		} catch (ObjectDisposedException) {
			return new RecursiveSearchSummary {
				WasCancelled = true,
				ReachedResultCap = false,
				TotalMatchedCount = 0,
				ScannedDirectoryCount = 0,
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
			};
		}
		using CancellationTokenSource internalCts = rawInternalCts;
		CancellationToken linkedToken = internalCts.Token;
		using ManualResetEventSlim workWakeEvent = new(initialState: true);

		// 启动消费者聚合协程：按条数或时间窗口向调用方分批流式吐出命中项
		int emittedTotal = 0;
		Task aggregatorTask = Task.Run(async () => {
			List<FileEntry> buffer = new(flushCountThreshold * 2);
			long lastFlushTick = Environment.TickCount64;
			ChannelReader<FileEntry> reader = hitChannel.Reader;

			try {
				while (true) {
					bool hasMore = await reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false);
					if (!hasMore) {
						break;
					}

					while (reader.TryRead(out FileEntry item)) {
						buffer.Add(item);
						long now = Environment.TickCount64;
						if (buffer.Count >= flushCountThreshold || (now - lastFlushTick) >= flushIntervalMs) {
							FlushBuffer(buffer, ref emittedTotal, Volatile.Read(ref scannedDirectories), sw, onProgressBatch);
							lastFlushTick = now;
						}
					}

					if (buffer.Count > 0 && (Environment.TickCount64 - lastFlushTick) >= flushIntervalMs) {
						FlushBuffer(buffer, ref emittedTotal, Volatile.Read(ref scannedDirectories), sw, onProgressBatch);
						lastFlushTick = Environment.TickCount64;
					}
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}

			if (buffer.Count > 0) {
				FlushBuffer(buffer, ref emittedTotal, Volatile.Read(ref scannedDirectories), sw, onProgressBatch);
			}
		}, CancellationToken.None);

		Task[] workers = new Task[workerCount];
		for (int w = 0; w < workerCount; w++) {
			workers[w] = Task.Run(() => {
				List<DirectoryScanWork> localChildDirs = new(32);
				List<DiscoveredArchiveWork> localArchives = new(8);

				while (!linkedToken.IsCancellationRequested) {
					if (dirQueue.TryDequeue(out DirectoryScanWork currentWork)) {
						try {
							localChildDirs.Clear();
							localArchives.Clear();

							ScanSingleDirectory(
								currentWork,
								matcher,
								filterCtx,
								maxResults,
								ref matchedCount,
								ref reachedCapFlag,
								hitChannel.Writer,
								localChildDirs,
								localArchives,
								internalCts,
								linkedToken
							);

							_ = Interlocked.Increment(ref scannedDirectories);

							// 在关闭目录句柄后再穿透已发现的压缩包内部
							if (!linkedToken.IsCancellationRequested && localArchives.Count > 0) {
								ScanDiscoveredArchives(
									localArchives,
									matcher,
									filterCtx,
									maxResults,
									ref matchedCount,
									ref reachedCapFlag,
									 ref scannedDirectories,
									hitChannel.Writer,
									internalCts,
									linkedToken
								);
							}

							if (!linkedToken.IsCancellationRequested && localChildDirs.Count > 0) {
								_ = Interlocked.Add(ref pendingDirectories, localChildDirs.Count);
								for (int i = 0; i < localChildDirs.Count; i++) {
									dirQueue.Enqueue(localChildDirs[i]);
								}
								workWakeEvent.Set();
							}
						} catch (OperationCanceledException) {
						} catch (Exception ex) {
							Debug.WriteLine(ex);
						} finally {
							if (Interlocked.Decrement(ref pendingDirectories) == 0) {
								workWakeEvent.Set();
							}
						}
					} else {
						if (Volatile.Read(ref pendingDirectories) <= 0) {
							break;
						}
						workWakeEvent.Reset();
						if (dirQueue.IsEmpty && Volatile.Read(ref pendingDirectories) > 0 && !linkedToken.IsCancellationRequested) {
							try {
								_ = workWakeEvent.Wait(15, linkedToken);
							} catch (OperationCanceledException) {
								break;
							}
						}
					}
				}
			}, CancellationToken.None);
		}

		await Task.WhenAll(workers).ConfigureAwait(false);
		_ = hitChannel.Writer.TryComplete();
		await aggregatorTask.ConfigureAwait(false);

		return new RecursiveSearchSummary {
			WasCancelled = cancellationToken.IsCancellationRequested,
			ReachedResultCap = Volatile.Read(ref reachedCapFlag) != 0,
			TotalMatchedCount = emittedTotal,
			ScannedDirectoryCount = Volatile.Read(ref scannedDirectories),
			ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
		};
	}

	private static void FlushBuffer(
		List<FileEntry> buffer,
		ref int emittedTotal,
		int scannedDirs,
		Stopwatch sw,
		Action<RecursiveSearchProgressBatch> onProgressBatch
	) {
		if (buffer.Count == 0) {
			return;
		}

		FileEntry[] chunk = buffer.ToArray();
		buffer.Clear();
		emittedTotal += chunk.Length;

		onProgressBatch(new RecursiveSearchProgressBatch {
			NewMatches = chunk,
			TotalMatchedSoFar = emittedTotal,
			ScannedDirectoryCount = scannedDirs,
			ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
		});
	}

	private static unsafe void ScanSingleDirectory(
		DirectoryScanWork work,
		FileQueryMatcher matcher,
		ResolvedFilterContext filterCtx,
		int maxResults,
		ref int matchedCount,
		ref int reachedCapFlag,
		ChannelWriter<FileEntry> hitWriter,
		List<DirectoryScanWork> discoveredSubdirectories,
		List<DiscoveredArchiveWork> discoveredArchives,
		CancellationTokenSource internalCts,
		CancellationToken cancellationToken
	) {
		string directoryPath = work.Path;
		int currentDepth = work.Depth;
		int itemDepth = currentDepth + 1;
		RecursiveSearchFilterProfile profile = filterCtx.Profile;
		int maxDepth = profile.MaxDepth;
		bool canDescend = maxDepth <= 0 || itemDepth < maxDepth;

		string searchPattern = Win32FileSystemNative.ToExtendedSearchPattern(directoryPath);
		nint handle = Win32FileSystemNative.FindFirstFileExW(
			searchPattern,
			Win32FileSystemNative.FindexInfoLevels.FindExInfoBasic,
			out Win32FileSystemNative.Win32FindDataW findData,
			Win32FileSystemNative.FindexSearchOps.FindExSearchNameMatch,
			0,
			Win32FileSystemNative.FindFirstExLargeFetch
		);

		if (handle == Win32FileSystemNative.InvalidHandleValue) {
			return;
		}

		string pathPrefix = directoryPath.EndsWith('\\') ? directoryPath : directoryPath + "\\";
		SearchTargetKind targetKind = profile.TargetKind;
		CompiledCustomHideFilter hideFilter = filterCtx.CustomHideFilter;
		bool searchArchives = profile.SearchInsideArchives;
		bool hasSizeBounds = filterCtx.HasSizeBounds;
		DateTime? minModified = filterCtx.MinModifiedLocal;
		FileContentSearchMatcher? contentMatcher = filterCtx.ContentMatcher;

		try {
			int iteration = 0;
			do {
				if ((++iteration & 127) == 0 && cancellationToken.IsCancellationRequested) {
					return;
				}

				char c0 = findData.FileName[0];
				if (c0 == '.') {
					char c1 = findData.FileName[1];
					if (c1 == '\0' || (c1 == '.' && findData.FileName[2] == '\0')) {
						continue;
					}
				}

				FileAttributes attrs = (FileAttributes)findData.FileAttributes;
				if (!LocalFileSystemProvider.ShouldIncludeAttributes(attrs, filterCtx.IncludeHidden, filterCtx.IncludeProtectedSystem)) {
					continue;
				}

				ReadOnlySpan<char> nameSpan = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(findData.FileName);
				if (nameSpan.IsEmpty) {
					continue;
				}

				bool isDir = (attrs & FileAttributes.Directory) != 0;
				bool isReparsePoint = (attrs & FileAttributes.ReparsePoint) != 0;

				if (hideFilter.HasActiveRules && hideFilter.ShouldHide(nameSpan, isDir)) {
					continue;
				}

				bool shouldDescendDir = isDir && !isReparsePoint && canDescend;
				bool shouldInspectArchive = !isDir && searchArchives && canDescend && ArchiveFileSystemProvider.IsSupportedArchiveFile(nameSpan);

				// 在零托管堆分配阶段先完成全部结构体级条件过滤
				bool candidateMatches = true;
				if (isDir) {
					if (targetKind == SearchTargetKind.FilesOnly || hasSizeBounds || contentMatcher is not null) {
						candidateMatches = false;
					}
				} else {
					if (targetKind == SearchTargetKind.DirectoriesOnly) {
						candidateMatches = false;
					} else if (hasSizeBounds && !RecursiveSearchFilterProfile.MatchesSizeBounds(findData.FileSize, filterCtx.MinSizeBytes, filterCtx.MaxSizeBytes)) {
						candidateMatches = false;
					}
				}

				DateTime modified = default;
				bool hasDecodedModified = false;
				if (candidateMatches && minModified.HasValue) {
					modified = findData.LastWriteTime.ToLocalDateTimeSafe();
					hasDecodedModified = true;
					if (modified < minModified.Value) {
						candidateMatches = false;
					}
				}

				if (candidateMatches && !matcher.IsMatch(nameSpan)) {
					candidateMatches = false;
				}

				if (!candidateMatches && !shouldDescendDir && !shouldInspectArchive) {
					continue;
				}

				string name = new(nameSpan);
				string fullPath = string.Concat(pathPrefix, name);

				if (shouldDescendDir) {
					discoveredSubdirectories.Add(new DirectoryScanWork(fullPath, itemDepth));
				}
				if (shouldInspectArchive) {
					discoveredArchives.Add(new DiscoveredArchiveWork(fullPath, itemDepth));
				}

				if (!candidateMatches) {
					continue;
				}

				if (contentMatcher is not null) {
					if (cancellationToken.IsCancellationRequested) {
						return;
					}
					if (!contentMatcher.FileContainsText(fullPath, findData.FileSize, cancellationToken)) {
						continue;
					}
				}

				int nextCount = Interlocked.Increment(ref matchedCount);
				if (nextCount > maxResults) {
					_ = Interlocked.Exchange(ref reachedCapFlag, 1);
					try {
						internalCts.Cancel();
					} catch {
					}
					return;
				}

				if (!hasDecodedModified) {
					modified = findData.LastWriteTime.ToLocalDateTimeSafe();
				}
				DateTime created = findData.CreationTime.ToLocalDateTimeSafe();

				FileEntry matchedEntry = isDir
					? new FileEntry(
						Name: name,
						FullPath: fullPath,
						Extension: string.Empty,
						Kind: FileEntryKind.Directory,
						Attributes: attrs,
						SizeBytes: -1,
						ModifiedTime: modified,
						CreatedTime: created
					)
					: new FileEntry(
						Name: name,
						FullPath: fullPath,
						Extension: FileEntry.ExtractNormalizedExtension(name),
						Kind: FileEntryKind.File,
						Attributes: attrs,
						SizeBytes: findData.FileSize,
						ModifiedTime: modified,
						CreatedTime: created
					);

				_ = hitWriter.TryWrite(matchedEntry);
			} while (Win32FileSystemNative.FindNextFileW(handle, out findData));
		} finally {
			_ = Win32FileSystemNative.FindClose(handle);
		}
	}

	private static void ScanDiscoveredArchives(
		List<DiscoveredArchiveWork> archives,
		FileQueryMatcher matcher,
		ResolvedFilterContext filterCtx,
		int maxResults,
		ref int matchedCount,
		ref int reachedCapFlag,
		ref int scannedDirectories,
		ChannelWriter<FileEntry> hitWriter,
		CancellationTokenSource internalCts,
		CancellationToken cancellationToken
	) {
		int outerMaxDepth = filterCtx.Profile.MaxDepth;

		for (int i = 0; i < archives.Count; i++) {
			if (cancellationToken.IsCancellationRequested || Volatile.Read(ref reachedCapFlag) != 0) {
				return;
			}

			DiscoveredArchiveWork archWork = archives[i];
			int remainingBudget = Math.Max(1, maxResults - Volatile.Read(ref matchedCount) + 1);
			int innerMaxDepth = outerMaxDepth > 0 ? Math.Max(1, outerMaxDepth - archWork.ArchiveItemDepth) : 0;
			ExplorerLocation archRoot = ExplorerLocation.CreateArchive(archWork.ArchivePath);

			if (!ArchiveFileSystemProvider.Instance.TrySearchSubtree(
				archRoot,
				matcher,
				remainingBudget,
				cancellationToken,
				out FileEntry[] archMatches,
				out _,
				out int archDirs,
				filterProfile: filterCtx.Profile,
				maxDepthOverride: innerMaxDepth,
				referenceLocalNow: filterCtx.ReferenceLocalNow,
				customHideFilter: filterCtx.CustomHideFilter
			)) {
				continue;
			}

			if (archDirs > 0) {
				_ = Interlocked.Add(ref scannedDirectories, archDirs);
			}

			for (int m = 0; m < archMatches.Length; m++) {
				int nextCount = Interlocked.Increment(ref matchedCount);
				if (nextCount > maxResults) {
					_ = Interlocked.Exchange(ref reachedCapFlag, 1);
					try {
						internalCts.Cancel();
					} catch {
					}
					return;
				}
				_ = hitWriter.TryWrite(archMatches[m]);
			}
		}
	}
}
