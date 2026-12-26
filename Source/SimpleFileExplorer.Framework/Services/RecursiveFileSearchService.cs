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
	int BatchFlushCountThreshold = 128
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
/// 2. 边扫描边按 100ms / 128 条阈值流式推送增量结果至虚拟化列表，支持任意时刻毫秒级取消；
/// 3. 内置结果上限熔断（默认 50,000 条），防止全盘通配符耗尽内存。
/// </summary>
public sealed class RecursiveFileSearchService : IRecursiveFileSearchService {
	public static RecursiveFileSearchService Instance { get; } = new();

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
		if (string.IsNullOrWhiteSpace(rootDirectory) || matcher.IsEmpty) {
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

		int maxResults = options.MaxResults > 0 ? options.MaxResults : 50000;
		int flushIntervalMs = Math.Max(30, options.BatchFlushIntervalMs);
		int flushCountThreshold = Math.Max(16, options.BatchFlushCountThreshold);
		int workerCount = Math.Clamp(Environment.ProcessorCount, 2, 8);

		Channel<FileEntry> hitChannel = Channel.CreateUnbounded<FileEntry>(new UnboundedChannelOptions {
			SingleReader = true,
			SingleWriter = false,
		});

		ConcurrentQueue<string> dirQueue = new();
		dirQueue.Enqueue(normalizedRoot);

		int pendingDirectories = 1;
		int scannedDirectories = 0;
		int matchedCount = 0;
		int reachedCapFlag = 0;

		using CancellationTokenSource internalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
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
				List<string> localChildDirs = new(32);
				while (!linkedToken.IsCancellationRequested) {
					if (dirQueue.TryDequeue(out string? currentDir)) {
						try {
							localChildDirs.Clear();
							ScanSingleDirectory(
								currentDir,
								matcher,
								options.IncludeHidden,
								options.IncludeProtectedSystem,
								maxResults,
								ref matchedCount,
								ref reachedCapFlag,
								hitChannel.Writer,
								localChildDirs,
								internalCts,
								linkedToken
							);

							_ = Interlocked.Increment(ref scannedDirectories);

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
		string directoryPath,
		FileQueryMatcher matcher,
		bool includeHidden,
		bool includeProtectedSystem,
		int maxResults,
		ref int matchedCount,
		ref int reachedCapFlag,
		ChannelWriter<FileEntry> hitWriter,
		List<string> discoveredSubdirectories,
		CancellationTokenSource internalCts,
		CancellationToken cancellationToken
	) {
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

		try {
			int iteration = 0;
			do {
				if ((++iteration & 511) == 0 && cancellationToken.IsCancellationRequested) {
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
				if (!LocalFileSystemProvider.ShouldIncludeAttributes(attrs, includeHidden, includeProtectedSystem)) {
					continue;
				}

				ReadOnlySpan<char> nameSpan = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(findData.FileName);
				if (nameSpan.IsEmpty) {
					continue;
				}

				bool isDir = (attrs & FileAttributes.Directory) != 0;
				bool isReparsePoint = (attrs & FileAttributes.ReparsePoint) != 0;
				bool nameMatches = matcher.IsMatch(nameSpan);

				// 仅在命中名称或需要继续深入非符号链接子目录时才分配托管 string，保持未命中文件的零字符串分配高速扫描！
				if (!nameMatches && (!isDir || isReparsePoint)) {
					continue;
				}

				string name = new(nameSpan);
				string fullPath = string.Concat(pathPrefix, name);

				if (isDir && !isReparsePoint) {
					discoveredSubdirectories.Add(fullPath);
				}

				if (nameMatches) {
					int nextCount = Interlocked.Increment(ref matchedCount);
					if (nextCount > maxResults) {
						_ = Interlocked.Exchange(ref reachedCapFlag, 1);
						try {
							internalCts.Cancel();
						} catch {
						}
						return;
					}

					DateTime modified = findData.LastWriteTime.ToLocalDateTimeSafe();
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
				}
			} while (Win32FileSystemNative.FindNextFileW(handle, out findData));
		} finally {
			_ = Win32FileSystemNative.FindClose(handle);
		}
	}
}
