using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Framework.NtfsIndex;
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

public readonly record struct BranchViewOptions(
	int MaxDepth = 0,
	bool IncludeHidden = false,
	bool IncludeProtectedSystem = false,
	bool IncludeArchives = false,
	int BatchFlushIntervalMs = 100,
	int BatchFlushCountThreshold = 2048
);

public sealed class BranchViewProgressBatch {
	public required FileEntry[] NewEntries { get; init; }

	public required int TotalEntriesSoFar { get; init; }

	public required int ScannedDirectoryCount { get; init; }

	public required double ElapsedMilliseconds { get; init; }

	public string? CurrentDirectoryPath { get; init; }
}

public sealed class BranchViewSummary {
	public required bool WasCancelled { get; init; }

	public required bool UsedMftFastPath { get; init; }

	public required int TotalEntries { get; init; }

	public required int ScannedDirectoryCount { get; init; }

	public required double ElapsedMilliseconds { get; init; }
}

public interface IFileBranchViewService {
	Task<BranchViewSummary> EnumerateBranchStreamingAsync(
		ExplorerLocation rootLocation,
		BranchViewOptions options,
		Action<BranchViewProgressBatch> onProgressBatch,
		CancellationToken cancellationToken = default
	);
}

/// <summary>
/// 展开视图（Branch View）全量无上限流式枚举服务：
/// 1. 压缩包内目录直接基于内存目录树瞬间展开；
/// 2. 本地已就绪 NTFS 卷（未开启压缩包展开时）优先走 MFT 内存索引秒出；
/// 3. 回退至多工作线程 Win32 <c>FindFirstFileExW</c> 流式扫描，自动跳过符号链接/Junction 防死循环，不设结果数量上限。
/// </summary>
public sealed class FileBranchViewService : IFileBranchViewService {
	public static FileBranchViewService Instance { get; } = new();

	private FileBranchViewService() {
	}

	public async Task<BranchViewSummary> EnumerateBranchStreamingAsync(
		ExplorerLocation rootLocation,
		BranchViewOptions options,
		Action<BranchViewProgressBatch> onProgressBatch,
		CancellationToken cancellationToken = default
	) {
		ArgumentNullException.ThrowIfNull(onProgressBatch);
		Stopwatch sw = Stopwatch.StartNew();

		// 1. 压缩包内部目录展开
		if (rootLocation.IsArchiveLocation) {
			return await Task.Run(() => {
				if (ArchiveFileSystemProvider.Instance.TryEnumerateBranchEntries(
					rootLocation,
					Math.Max(0, options.MaxDepth),
					cancellationToken,
					out FileEntry[] archiveEntries,
					out int archiveDirs
				)) {
					if (archiveEntries.Length > 0) {
						onProgressBatch(new BranchViewProgressBatch {
							NewEntries = archiveEntries,
							TotalEntriesSoFar = archiveEntries.Length,
							ScannedDirectoryCount = archiveDirs,
							ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
						});
					}
					return new BranchViewSummary {
						WasCancelled = cancellationToken.IsCancellationRequested,
						UsedMftFastPath = false,
						TotalEntries = archiveEntries.Length,
						ScannedDirectoryCount = archiveDirs,
						ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
					};
				}

				return new BranchViewSummary {
					WasCancelled = cancellationToken.IsCancellationRequested,
					UsedMftFastPath = false,
					TotalEntries = 0,
					ScannedDirectoryCount = 0,
					ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
				};
			}, cancellationToken).ConfigureAwait(false);
		}

		if (rootLocation.Kind != LocationKind.LocalPath || string.IsNullOrWhiteSpace(rootLocation.Path)) {
			return new BranchViewSummary {
				WasCancelled = false,
				UsedMftFastPath = false,
				TotalEntries = 0,
				ScannedDirectoryCount = 0,
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
			};
		}

		string normalizedRoot = ExplorerLocation.NormalizeLocalPath(rootLocation.Path);
		if (!Directory.Exists(Win32FileSystemNative.ToExtendedLengthPath(normalizedRoot))) {
			return new BranchViewSummary {
				WasCancelled = false,
				UsedMftFastPath = false,
				TotalEntries = 0,
				ScannedDirectoryCount = 0,
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
			};
		}

		// 2. 本地 NTFS MFT 秒出通道（未开启压缩包内展开时直接走内存索引）
		if (!options.IncludeArchives && NtfsIndexClientService.Instance.IsLocalVolumeReady(normalizedRoot)) {
			try {
				NtfsInstantSearchResult mftRes = await NtfsIndexClientService.Instance.TryInstantSearchAsync(
					normalizedRoot,
					"*",
					new RecursiveSearchOptions(
						IncludeHidden: options.IncludeHidden,
						IncludeProtectedSystem: options.IncludeProtectedSystem,
						MaxResults: int.MaxValue
					),
					cancellationToken
				).ConfigureAwait(false);

				if (mftRes.Handled && !mftRes.ReachedResultCap) {
					FileEntry[] mftEntries = FilterByMaxDepth(mftRes.Matches, normalizedRoot, Math.Max(0, options.MaxDepth));
					if (mftEntries.Length > 0) {
						onProgressBatch(new BranchViewProgressBatch {
							NewEntries = mftEntries,
							TotalEntriesSoFar = mftEntries.Length,
							ScannedDirectoryCount = mftRes.ScannedDirectoryCount,
							ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
						});
					}
					AppLogger.Info(
						AppLogCategory.FileSystem,
						$"Branch view (MFT fast path) completed: \"{normalizedRoot}\" -> {mftEntries.Length:N0} items, dirs={mftRes.ScannedDirectoryCount:N0}, elapsed={sw.Elapsed.TotalMilliseconds:F1} ms"
					);
					return new BranchViewSummary {
						WasCancelled = cancellationToken.IsCancellationRequested,
						UsedMftFastPath = true,
						TotalEntries = mftEntries.Length,
						ScannedDirectoryCount = mftRes.ScannedDirectoryCount,
						ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
					};
				}
			} catch (OperationCanceledException) {
				return new BranchViewSummary {
					WasCancelled = true,
					UsedMftFastPath = false,
					TotalEntries = 0,
					ScannedDirectoryCount = 0,
					ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
				};
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}

		// 3. 多工作线程 Win32 流式扫描（不设上限，按时间窗口/条数流式输出）
		int maxDepth = Math.Max(0, options.MaxDepth);
		int flushIntervalMs = Math.Max(30, options.BatchFlushIntervalMs);
		int flushCountThreshold = Math.Max(32, options.BatchFlushCountThreshold);
		int workerCount = Math.Clamp(Environment.ProcessorCount, 2, 8);

		Channel<FileEntry> entryChannel = Channel.CreateUnbounded<FileEntry>(new UnboundedChannelOptions {
			SingleReader = true,
			SingleWriter = false,
		});

		ConcurrentQueue<(string DirPath, int Depth)> dirQueue = new();
		dirQueue.Enqueue((normalizedRoot, 0));

		int pendingDirectories = 1;
		int scannedDirectories = 0;
		int emittedTotal = 0;
		string latestDirectoryPath = normalizedRoot;

		using ManualResetEventSlim workWakeEvent = new(initialState: true);

		Task aggregatorTask = Task.Run(async () => {
			List<FileEntry> buffer = new(flushCountThreshold * 2);
			long lastFlushTick = Environment.TickCount64;
			ChannelReader<FileEntry> reader = entryChannel.Reader;

			try {
				while (await reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false)) {
					while (reader.TryRead(out FileEntry item)) {
						buffer.Add(item);
						long now = Environment.TickCount64;
						int effectiveThreshold = emittedTotal == 0 ? Math.Min(256, flushCountThreshold) : flushCountThreshold;
						if (buffer.Count >= effectiveThreshold || (now - lastFlushTick) >= flushIntervalMs) {
							FlushBuffer(buffer, ref emittedTotal, Volatile.Read(ref scannedDirectories), Volatile.Read(ref latestDirectoryPath), sw, onProgressBatch);
							lastFlushTick = now;
							if (cancellationToken.IsCancellationRequested) {
								break;
							}
						}
					}

					if (cancellationToken.IsCancellationRequested) {
						// 取消后立即排空剩余缓冲（避免丢掉已扫描条目，同时防止继续拖慢响应）
						while (reader.TryRead(out FileEntry rem)) {
							buffer.Add(rem);
						}
						break;
					}

					if (buffer.Count > 0 && (Environment.TickCount64 - lastFlushTick) >= flushIntervalMs) {
						FlushBuffer(buffer, ref emittedTotal, Volatile.Read(ref scannedDirectories), Volatile.Read(ref latestDirectoryPath), sw, onProgressBatch);
						lastFlushTick = Environment.TickCount64;
					}
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}

			if (buffer.Count > 0) {
				FlushBuffer(buffer, ref emittedTotal, Volatile.Read(ref scannedDirectories), Volatile.Read(ref latestDirectoryPath), sw, onProgressBatch);
			}
		}, CancellationToken.None);

		Task[] workers = new Task[workerCount];
		for (int w = 0; w < workerCount; w++) {
			workers[w] = Task.Run(() => {
				List<(string DirPath, int Depth)> localChildDirs = new(32);
				List<string> localArchives = options.IncludeArchives ? new(8) : [];

				while (!cancellationToken.IsCancellationRequested) {
					if (dirQueue.TryDequeue(out (string DirPath, int Depth) current)) {
						try {
							Volatile.Write(ref latestDirectoryPath, current.DirPath);
							localChildDirs.Clear();
							if (options.IncludeArchives) {
								localArchives.Clear();
							}

							ScanSingleDirectory(
								current.DirPath,
								current.Depth,
								maxDepth,
								options.IncludeHidden,
								options.IncludeProtectedSystem,
								options.IncludeArchives,
								entryChannel.Writer,
								localChildDirs,
								localArchives,
								cancellationToken
							);

							_ = Interlocked.Increment(ref scannedDirectories);

							if (options.IncludeArchives && !cancellationToken.IsCancellationRequested && localArchives.Count > 0) {
								int archiveSubMaxDepth = maxDepth == 0 ? 0 : Math.Max(0, maxDepth - current.Depth - 1);
								if (maxDepth == 0 || archiveSubMaxDepth > 0) {
									for (int a = 0; a < localArchives.Count; a++) {
										if (cancellationToken.IsCancellationRequested) {
											break;
										}
										try {
											if (ArchiveFileSystemProvider.Instance.TryEnumerateBranchEntries(
												ExplorerLocation.CreateArchive(localArchives[a]),
												archiveSubMaxDepth,
												cancellationToken,
												out FileEntry[] archEntries,
												out int archDirs
											)) {
												if (archDirs > 0) {
													_ = Interlocked.Add(ref scannedDirectories, archDirs);
												}
												for (int e = 0; e < archEntries.Length; e++) {
													_ = entryChannel.Writer.TryWrite(archEntries[e]);
												}
											}
										} catch (OperationCanceledException) {
											break;
										} catch (Exception ex) {
											Debug.WriteLine(ex);
										}
									}
								}
							}

							if (!cancellationToken.IsCancellationRequested && localChildDirs.Count > 0) {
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
						if (dirQueue.IsEmpty && Volatile.Read(ref pendingDirectories) > 0 && !cancellationToken.IsCancellationRequested) {
							try {
								_ = workWakeEvent.Wait(15, cancellationToken);
							} catch (OperationCanceledException) {
								break;
							}
						}
					}
				}
			}, CancellationToken.None);
		}

		await Task.WhenAll(workers).ConfigureAwait(false);
		_ = entryChannel.Writer.TryComplete();
		await aggregatorTask.ConfigureAwait(false);

		int finalDirs = Volatile.Read(ref scannedDirectories);
		AppLogger.Info(
			AppLogCategory.FileSystem,
			$"Branch view (Win32 stream) finished: \"{normalizedRoot}\" -> total={emittedTotal:N0} items, dirs={finalDirs:N0}, cancelled={cancellationToken.IsCancellationRequested}, elapsed={sw.Elapsed.TotalMilliseconds:F1} ms"
		);

		return new BranchViewSummary {
			WasCancelled = cancellationToken.IsCancellationRequested,
			UsedMftFastPath = false,
			TotalEntries = emittedTotal,
			ScannedDirectoryCount = finalDirs,
			ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
		};
	}

	private static FileEntry[] FilterByMaxDepth(FileEntry[] source, string rootPath, int maxDepth) {
		if (maxDepth <= 0 || source.Length == 0) {
			return source;
		}
		List<FileEntry> filtered = new(source.Length);
		for (int i = 0; i < source.Length; i++) {
			int relDepth = BranchPathHelper.ComputeRelativeDepth(source[i].FullPath, rootPath);
			if (relDepth < maxDepth) {
				filtered.Add(source[i]);
			}
		}
		return filtered.ToArray();
	}

	private static void FlushBuffer(
		List<FileEntry> buffer,
		ref int emittedTotal,
		int scannedDirs,
		string? currentDirectoryPath,
		Stopwatch sw,
		Action<BranchViewProgressBatch> onProgressBatch
	) {
		if (buffer.Count == 0) {
			return;
		}

		FileEntry[] chunk = buffer.ToArray();
		buffer.Clear();
		emittedTotal += chunk.Length;

		onProgressBatch(new BranchViewProgressBatch {
			NewEntries = chunk,
			TotalEntriesSoFar = emittedTotal,
			ScannedDirectoryCount = scannedDirs,
			ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
			CurrentDirectoryPath = currentDirectoryPath,
		});
	}

	private static unsafe void ScanSingleDirectory(
		string directoryPath,
		int currentDepth,
		int maxDepth,
		bool includeHidden,
		bool includeProtectedSystem,
		bool includeArchives,
		ChannelWriter<FileEntry> entryWriter,
		List<(string DirPath, int Depth)> discoveredSubdirectories,
		List<string> discoveredArchives,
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
		bool canDescend = maxDepth == 0 || (currentDepth + 1) < maxDepth;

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

				string name = new(nameSpan);
				string fullPath = string.Concat(pathPrefix, name);
				bool isDir = (attrs & FileAttributes.Directory) != 0;
				bool isReparsePoint = (attrs & FileAttributes.ReparsePoint) != 0;
				DateTime modified = findData.LastWriteTime.ToLocalDateTimeSafe();
				DateTime created = findData.CreationTime.ToLocalDateTimeSafe();

				if (isDir) {
					if (!isReparsePoint && canDescend) {
						discoveredSubdirectories.Add((fullPath, currentDepth + 1));
					}
					_ = entryWriter.TryWrite(new FileEntry(
						Name: name,
						FullPath: fullPath,
						Extension: string.Empty,
						Kind: FileEntryKind.Directory,
						Attributes: attrs,
						SizeBytes: -1,
						ModifiedTime: modified,
						CreatedTime: created
					));
				} else {
					_ = entryWriter.TryWrite(new FileEntry(
						Name: name,
						FullPath: fullPath,
						Extension: FileEntry.ExtractNormalizedExtension(name),
						Kind: FileEntryKind.File,
						Attributes: attrs,
						SizeBytes: findData.FileSize,
						ModifiedTime: modified,
						CreatedTime: created
					));

					if (includeArchives && canDescend && ArchiveFileSystemProvider.IsSupportedArchiveFile(name)) {
						discoveredArchives.Add(fullPath);
					}
				}
			} while (Win32FileSystemNative.FindNextFileW(handle, out findData));
		} finally {
			_ = Win32FileSystemNative.FindClose(handle);
		}
	}
}
