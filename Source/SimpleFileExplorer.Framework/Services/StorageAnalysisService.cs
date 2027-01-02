using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.NtfsIndex;
using SimpleFileExplorer.Framework.Utilities;
using SimpleFileExplorer.Strings;
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.Services;

public enum DuplicateRetentionStrategy : byte {
	KeepOldestModified = 0,
	KeepNewestModified = 1,
	KeepShortestPath = 2,
}

public readonly record struct DuplicateScanOptions(
	long MinFileSizeBytes = 1,
	bool ApplyCustomHideRules = true,
	bool IncludeHidden = false,
	bool IncludeProtectedSystem = false,
	CompiledCustomHideFilter? CustomHideFilter = null
);

public sealed record SpaceBreakdownItem(
	string Name,
	string FullPath,
	string RelativeParentPath,
	bool IsDirectory,
	long SizeBytes,
	long FileCount,
	long SubdirectoryCount,
	double RatioOfScope,
	DateTime ModifiedTime
) {
	public string PercentText => $"{(RatioOfScope * 100.0).ToString("0.0", CultureInfo.InvariantCulture)}%";
}

public sealed class DirectorySpaceAnalysisReport {
	public required string RootDirectory { get; init; }

	public required long TotalBytes { get; init; }

	public required long TotalFileCount { get; init; }

	public required long TotalDirectoryCount { get; init; }

	public required double ElapsedMilliseconds { get; init; }

	public required bool UsedMftFastPath { get; init; }

	public required IReadOnlyList<SpaceBreakdownItem> DirectChildren { get; init; }

	public required IReadOnlyList<SpaceBreakdownItem> TopLargestFiles { get; init; }
}

public sealed record DuplicateFileCandidate(
	string Name,
	string FullPath,
	string RelativeDirectory,
	long SizeBytes,
	DateTime ModifiedTime
);

public sealed class DuplicateFileGroup {
	public required int GroupNumber { get; init; }

	public required long FileSizeBytes { get; init; }

	public required string XxHash3Hex { get; init; }

	public required IReadOnlyList<DuplicateFileCandidate> Copies { get; init; }

	public long ReclaimableBytes => Copies.Count > 1 ? FileSizeBytes * (Copies.Count - 1) : 0L;
}

public sealed class DuplicateScanReport {
	public required string RootDirectory { get; init; }

	public required int TotalCandidateFilesScanned { get; init; }

	public required int SizeCollisionCandidateCount { get; init; }

	public required int FastFingerprintCollisionCount { get; init; }

	public required IReadOnlyList<DuplicateFileGroup> Groups { get; init; }

	public required long TotalReclaimableBytes { get; init; }

	public required int TotalRedundantFileCount { get; init; }

	public required double ElapsedMilliseconds { get; init; }
}

public interface IStorageAnalysisService {
	Task<DirectorySpaceAnalysisReport> AnalyzeDirectorySpaceAsync(
		string rootDirectory,
		bool includeHidden = false,
		bool includeProtectedSystem = false,
		Action<string>? onProgress = null,
		CancellationToken cancellationToken = default
	);

	Task<DuplicateScanReport> ScanDuplicateFilesAsync(
		string rootDirectory,
		DuplicateScanOptions options = default,
		Action<string>? onProgress = null,
		CancellationToken cancellationToken = default
	);

	HashSet<string> SelectRedundantPathsByStrategy(
		IReadOnlyList<DuplicateFileGroup> groups,
		DuplicateRetentionStrategy strategy
	);
}

/// <summary>
/// M16 空间占用下钻分析与三阶段（同大小初筛 → 首尾 8KB 快速指纹 → 全量 XXH3-64 并发流式校验）极速重复文件查杀引擎。
/// 优先联动 M12 本地 NTFS MFT 内存索引实现毫秒级初筛，未开启 MFT 或非 NTFS 卷自动无缝回退至零锁栈式遍历。
/// </summary>
public sealed class StorageAnalysisService : IStorageAnalysisService {
	private const int FastFingerprintHeadBytes = 4096;
	private const int FastFingerprintTailBytes = 4096;
	private const int FastFingerprintTotalThreshold = FastFingerprintHeadBytes + FastFingerprintTailBytes;
	private const int TopLargestFilesLimit = 100;

	public static StorageAnalysisService Instance { get; } = new();

	private StorageAnalysisService() {
	}

	public async Task<DirectorySpaceAnalysisReport> AnalyzeDirectorySpaceAsync(
		string rootDirectory,
		bool includeHidden = false,
		bool includeProtectedSystem = false,
		Action<string>? onProgress = null,
		CancellationToken cancellationToken = default
	) {
		string normRoot = ExplorerLocation.NormalizeLocalPath(rootDirectory);
		if (normRoot.Length == 0) {
			throw new ArgumentException("Root directory cannot be empty.", nameof(rootDirectory));
		}

		Stopwatch sw = Stopwatch.StartNew();
		onProgress?.Invoke(AppStrings.Storage_EnumeratingChildren);

		bool usedMft = await NtfsIndexClientService.Instance.TryPopulateDirectoryAndChildSizesAsync(normRoot, cancellationToken).ConfigureAwait(false);

		DirectoryLoadResult directLoad = await FileSystemService.Instance.LoadDirectoryAsync(
			ExplorerLocation.FromLocalPath(normRoot),
			new DirectoryLoadOptions(includeHidden, includeProtectedSystem, FileSortOptions.Default, TimeoutMilliseconds: 10000),
			cancellationToken
		).ConfigureAwait(false);

		FileEntry[] entries = directLoad.IsSuccess ? directLoad.Entries : [];
		List<string> uncachedChildDirs = [];
		List<string> staleZeroChildDirs = [];
		foreach (FileEntry entry in entries) {
			if (entry.Kind != FileEntryKind.Directory) {
				continue;
			}
			if (!FolderSizeService.Instance.TryGetCachedMetrics(entry.FullPath, out FolderSizeMetrics cached)) {
				uncachedChildDirs.Add(entry.FullPath);
			} else if (cached.TotalBytes == 0L && cached.FileCount == 0L && DirectoryHasAnyChildEntry(entry.FullPath)) {
				staleZeroChildDirs.Add(entry.FullPath);
				usedMft = false;
			}
		}

		if (uncachedChildDirs.Count > 0) {
			int doneDirs = 0;
			onProgress?.Invoke(LocalizationManager.Format(nameof(AppStrings.Storage_SubdirMeasuringFormat), "Calculating sizes for {0} subfolders...", uncachedChildDirs.Count));
			await FolderSizeService.Instance.CalculateFoldersAsync(
				uncachedChildDirs,
				(dirPath, metrics) => {
					if (!metrics.IsPartialInProgress) {
						int cur = Interlocked.Increment(ref doneDirs);
						onProgress?.Invoke(LocalizationManager.Format(nameof(AppStrings.Storage_SubdirMeasuredFormat), "Measured subfolder ({0}/{1}): {2}", cur, uncachedChildDirs.Count, Path.GetFileName(dirPath)));
					}
				},
				cancellationToken
			).ConfigureAwait(false);

			foreach (string dirPath in uncachedChildDirs) {
				if (FolderSizeService.Instance.TryGetCachedMetrics(dirPath, out FolderSizeMetrics afterMft)
					&& afterMft.TotalBytes == 0L
					&& afterMft.FileCount == 0L
					&& DirectoryHasAnyChildEntry(dirPath)) {
					staleZeroChildDirs.Add(dirPath);
					usedMft = false;
				}
			}
		}

		if (staleZeroChildDirs.Count > 0) {
			int doneDiskDirs = 0;
			onProgress?.Invoke(LocalizationManager.Format(nameof(AppStrings.Storage_SubdirVerifyingFormat), "Verifying sizes for {0} new subfolders...", staleZeroChildDirs.Count));
			await FolderSizeService.Instance.CalculateFoldersFromDiskAsync(
				staleZeroChildDirs,
				(dirPath, metrics) => {
					if (!metrics.IsPartialInProgress) {
						int cur = Interlocked.Increment(ref doneDiskDirs);
						onProgress?.Invoke(LocalizationManager.Format(nameof(AppStrings.Storage_SubdirMeasuredFormat), "Measured subfolder ({0}/{1}): {2}", cur, staleZeroChildDirs.Count, Path.GetFileName(dirPath)));
					}
				},
				cancellationToken
			).ConfigureAwait(false);
		}

		long totalBytes = 0;
		long totalFiles = 0;
		long totalDirs = 0;
		List<(FileEntry Entry, long Bytes, long Files, long Dirs)> rawChildren = new(entries.Length);

		foreach (FileEntry entry in entries) {
			cancellationToken.ThrowIfCancellationRequested();
			if (entry.Kind == FileEntryKind.Directory) {
				FolderSizeService.Instance.TryGetCachedMetrics(entry.FullPath, out FolderSizeMetrics m);
				long b = Math.Max(0L, m.TotalBytes);
				rawChildren.Add((entry, b, m.FileCount, m.SubdirectoryCount));
				totalBytes += b;
				totalFiles += m.FileCount;
				totalDirs += 1 + m.SubdirectoryCount;
			} else if (entry.Kind == FileEntryKind.File) {
				long b = Math.Max(0L, entry.SizeBytes);
				rawChildren.Add((entry, b, 1L, 0L));
				totalBytes += b;
				totalFiles += 1L;
			}
		}

		rawChildren.Sort(static (a, b) => b.Bytes.CompareTo(a.Bytes));
		double denom = totalBytes > 0 ? totalBytes : 1.0;

		List<SpaceBreakdownItem> childItems = new(rawChildren.Count);
		foreach ((FileEntry entry, long bytes, long files, long dirs) in rawChildren) {
			childItems.Add(new SpaceBreakdownItem(
				Name: entry.Name,
				FullPath: entry.FullPath,
				RelativeParentPath: @".\",
				IsDirectory: entry.Kind == FileEntryKind.Directory,
				SizeBytes: bytes,
				FileCount: files,
				SubdirectoryCount: dirs,
				RatioOfScope: totalBytes > 0 ? Math.Clamp(bytes / denom, 0.0, 1.0) : 0.0,
				ModifiedTime: entry.ModifiedTime
			));
		}

		onProgress?.Invoke(AppStrings.Storage_SummarizingTop100);
		List<SpaceBreakdownItem> topFiles = await CollectTopLargestFilesAsync(
			normRoot,
			totalBytes,
			includeHidden,
			includeProtectedSystem,
			cancellationToken
		).ConfigureAwait(false);

		return new DirectorySpaceAnalysisReport {
			RootDirectory = normRoot,
			TotalBytes = totalBytes,
			TotalFileCount = totalFiles,
			TotalDirectoryCount = totalDirs,
			ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
			UsedMftFastPath = usedMft,
			DirectChildren = childItems,
			TopLargestFiles = topFiles,
		};
	}

	public async Task<DuplicateScanReport> ScanDuplicateFilesAsync(
		string rootDirectory,
		DuplicateScanOptions options = default,
		Action<string>? onProgress = null,
		CancellationToken cancellationToken = default
	) {
		string normRoot = ExplorerLocation.NormalizeLocalPath(rootDirectory);
		if (normRoot.Length == 0) {
			throw new ArgumentException("Root directory cannot be empty.", nameof(rootDirectory));
		}

		Stopwatch sw = Stopwatch.StartNew();
		long minSize = Math.Max(1L, options.MinFileSizeBytes);

		// ==================== 阶段 1：收集候选文件并按精确字节大小分组（零文件打开） ====================
		onProgress?.Invoke(AppStrings.Storage_DupStage1);
		List<FileEntry> candidates = await Task.Run(
			() => EnumerateCandidateFilesStackWalk(normRoot, minSize, options, cancellationToken),
			cancellationToken
		).ConfigureAwait(false);

		Dictionary<long, List<FileEntry>> sizeBuckets = new(Math.Min(candidates.Count, 8192));
		foreach (FileEntry file in candidates) {
			if (!sizeBuckets.TryGetValue(file.SizeBytes, out List<FileEntry>? bucket)) {
				bucket = [];
				sizeBuckets[file.SizeBytes] = bucket;
			}
			bucket.Add(file);
		}

		List<FileEntry> sizeCollisionFiles = [];
		foreach (KeyValuePair<long, List<FileEntry>> kv in sizeBuckets) {
			if (kv.Value.Count >= 2) {
				sizeCollisionFiles.AddRange(kv.Value);
			}
		}

		if (sizeCollisionFiles.Count == 0) {
			return new DuplicateScanReport {
				RootDirectory = normRoot,
				TotalCandidateFilesScanned = candidates.Count,
				SizeCollisionCandidateCount = 0,
				FastFingerprintCollisionCount = 0,
				Groups = [],
				TotalReclaimableBytes = 0,
				TotalRedundantFileCount = 0,
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
			};
		}

		// ==================== 阶段 2：首尾 8 KB (4KB + 4KB) XXH3-64 快速边缘指纹过滤 ====================
		onProgress?.Invoke(LocalizationManager.Format(nameof(AppStrings.Storage_DupStage2Format), "Stage 2/3: Computing 8 KB edge fingerprints for {0} same-size files...", sizeCollisionFiles.Count.ToString("N0", LocalizationManager.ActiveCulture)));
		ConcurrentBag<(FileEntry Entry, ulong EdgeHash, bool IsAlreadyFullHash)> edgeResults = [];
		int maxConcurrency = Math.Clamp(Environment.ProcessorCount, 2, 8);

		await Parallel.ForEachAsync(
			sizeCollisionFiles,
			new ParallelOptions {
				MaxDegreeOfParallelism = maxConcurrency,
				CancellationToken = cancellationToken,
			},
			(entry, ct) => {
				ct.ThrowIfCancellationRequested();
				if (TryComputeEdgeFingerprintZeroLock(entry.FullPath, entry.SizeBytes, out ulong edgeHash, out bool isFull)) {
					edgeResults.Add((entry, edgeHash, isFull));
				}
				return ValueTask.CompletedTask;
			}
		).ConfigureAwait(false);

		Dictionary<(long Size, ulong EdgeHash), List<(FileEntry Entry, bool IsAlreadyFullHash)>> edgeBuckets = [];
		foreach ((FileEntry entry, ulong edgeHash, bool isFull) in edgeResults) {
			(long, ulong) key = (entry.SizeBytes, edgeHash);
			if (!edgeBuckets.TryGetValue(key, out List<(FileEntry, bool)>? list)) {
				list = [];
				edgeBuckets[key] = list;
			}
			list.Add((entry, isFull));
		}

		List<(FileEntry Entry, ulong KnownHash, bool NeedsFullStream)> stage3Targets = [];
		foreach (KeyValuePair<(long Size, ulong EdgeHash), List<(FileEntry Entry, bool IsAlreadyFullHash)>> kv in edgeBuckets) {
			if (kv.Value.Count < 2) {
				continue;
			}
			foreach ((FileEntry entry, bool isAlreadyFull) in kv.Value) {
				stage3Targets.Add((entry, kv.Key.EdgeHash, !isAlreadyFull));
			}
		}

		if (stage3Targets.Count == 0) {
			return new DuplicateScanReport {
				RootDirectory = normRoot,
				TotalCandidateFilesScanned = candidates.Count,
				SizeCollisionCandidateCount = sizeCollisionFiles.Count,
				FastFingerprintCollisionCount = 0,
				Groups = [],
				TotalReclaimableBytes = 0,
				TotalRedundantFileCount = 0,
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
			};
		}

		// ==================== 阶段 3：全量流式 XXH3-64 哈希精确确认 ====================
		onProgress?.Invoke(LocalizationManager.Format(nameof(AppStrings.Storage_DupStage3Format), "Stage 3/3: Computing full XXH3 checksums for {0} candidate files...", stage3Targets.Count.ToString("N0", LocalizationManager.ActiveCulture)));
		ConcurrentBag<(FileEntry Entry, ulong FullHash)> verified = [];
		int hashedCount = 0;

		await Parallel.ForEachAsync(
			stage3Targets,
			new ParallelOptions {
				MaxDegreeOfParallelism = maxConcurrency,
				CancellationToken = cancellationToken,
			},
			async (item, ct) => {
				if (!item.NeedsFullStream) {
					verified.Add((item.Entry, item.KnownHash));
					return;
				}

				ulong? full = await TryComputeFullXxHash3ZeroLockAsync(item.Entry.FullPath, ct).ConfigureAwait(false);
				if (full is ulong h) {
					verified.Add((item.Entry, h));
				}

				int done = Interlocked.Increment(ref hashedCount);
				if ((done & 7) == 0) {
					onProgress?.Invoke(LocalizationManager.Format(nameof(AppStrings.Storage_DupStage3ProgressFormat), "Stage 3/3: Full XXH3 verification ({0}/{1})...", done, stage3Targets.Count));
				}
			}
		).ConfigureAwait(false);

		Dictionary<(long Size, ulong FullHash), List<FileEntry>> finalBuckets = [];
		foreach ((FileEntry entry, ulong fullHash) in verified) {
			(long, ulong) key = (entry.SizeBytes, fullHash);
			if (!finalBuckets.TryGetValue(key, out List<FileEntry>? list)) {
				list = [];
				finalBuckets[key] = list;
			}
			list.Add(entry);
		}

		List<(long FileSize, ulong FullHash, List<FileEntry> Copies)> confirmedGroups = [];
		foreach (KeyValuePair<(long Size, ulong FullHash), List<FileEntry>> kv in finalBuckets) {
			if (kv.Value.Count >= 2) {
				kv.Value.Sort(static (a, b) => string.Compare(a.FullPath, b.FullPath, StringComparison.OrdinalIgnoreCase));
				confirmedGroups.Add((kv.Key.Size, kv.Key.FullHash, kv.Value));
			}
		}

		// 按可释放浪费空间从大到小排序
		confirmedGroups.Sort(static (a, b) => {
			long wasteA = a.FileSize * (a.Copies.Count - 1);
			long wasteB = b.FileSize * (b.Copies.Count - 1);
			int cmp = wasteB.CompareTo(wasteA);
			return cmp != 0 ? cmp : b.FileSize.CompareTo(a.FileSize);
		});

		List<DuplicateFileGroup> outputGroups = new(confirmedGroups.Count);
		long totalReclaimable = 0;
		int totalRedundantCount = 0;

		for (int g = 0; g < confirmedGroups.Count; g++) {
			(long fSize, ulong fHash, List<FileEntry> rawCopies) = confirmedGroups[g];
			List<DuplicateFileCandidate> copyItems = new(rawCopies.Count);
			foreach (FileEntry copy in rawCopies) {
				copyItems.Add(new DuplicateFileCandidate(
					Name: copy.Name,
					FullPath: copy.FullPath,
					RelativeDirectory: FormatRelativeParent(copy.FullPath, normRoot),
					SizeBytes: copy.SizeBytes,
					ModifiedTime: copy.ModifiedTime
				));
			}

			DuplicateFileGroup group = new() {
				GroupNumber = g + 1,
				FileSizeBytes = fSize,
				XxHash3Hex = fHash.ToString("X16", CultureInfo.InvariantCulture),
				Copies = copyItems,
			};
			outputGroups.Add(group);
			totalReclaimable += group.ReclaimableBytes;
			totalRedundantCount += rawCopies.Count - 1;
		}

		return new DuplicateScanReport {
			RootDirectory = normRoot,
			TotalCandidateFilesScanned = candidates.Count,
			SizeCollisionCandidateCount = sizeCollisionFiles.Count,
			FastFingerprintCollisionCount = stage3Targets.Count,
			Groups = outputGroups,
			TotalReclaimableBytes = totalReclaimable,
			TotalRedundantFileCount = totalRedundantCount,
			ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
		};
	}

	public HashSet<string> SelectRedundantPathsByStrategy(
		IReadOnlyList<DuplicateFileGroup> groups,
		DuplicateRetentionStrategy strategy
	) {
		HashSet<string> toCheck = new(StringComparer.OrdinalIgnoreCase);
		if (groups is null || groups.Count == 0) {
			return toCheck;
		}

		foreach (DuplicateFileGroup group in groups) {
			if (group.Copies.Count < 2) {
				continue;
			}

			int keepIdx = 0;
			for (int i = 1; i < group.Copies.Count; i++) {
				DuplicateFileCandidate cur = group.Copies[i];
				DuplicateFileCandidate best = group.Copies[keepIdx];

				bool curIsBetter = strategy switch {
					DuplicateRetentionStrategy.KeepOldestModified =>
						cur.ModifiedTime < best.ModifiedTime
						|| (cur.ModifiedTime == best.ModifiedTime && cur.FullPath.Length < best.FullPath.Length),
					DuplicateRetentionStrategy.KeepNewestModified =>
						cur.ModifiedTime > best.ModifiedTime
						|| (cur.ModifiedTime == best.ModifiedTime && cur.FullPath.Length < best.FullPath.Length),
					DuplicateRetentionStrategy.KeepShortestPath =>
						cur.FullPath.Length < best.FullPath.Length
						|| (cur.FullPath.Length == best.FullPath.Length && string.Compare(cur.FullPath, best.FullPath, StringComparison.OrdinalIgnoreCase) < 0),
					_ => false,
				};

				if (curIsBetter) {
					keepIdx = i;
				}
			}

			// 严格保证每组至少保留 1 份（keepIdx 不勾选），仅勾选其余冗余副本
			for (int i = 0; i < group.Copies.Count; i++) {
				if (i != keepIdx) {
					_ = toCheck.Add(group.Copies[i].FullPath);
				}
			}
		}

		return toCheck;
	}

	private static async Task<List<SpaceBreakdownItem>> CollectTopLargestFilesAsync(
		string normRoot,
		long scopeTotalBytes,
		bool includeHidden,
		bool includeProtectedSystem,
		CancellationToken cancellationToken
	) {
		double denom = scopeTotalBytes > 0 ? scopeTotalBytes : 1.0;

		// 若 MFT 索引已就绪，直接向后台守护查询子树文件并取前 100 大文件
		if (NtfsIndexClientService.Instance.IsLocalVolumeReady(normRoot)) {
			NtfsInstantSearchResult mftAll = await NtfsIndexClientService.Instance.TryInstantSearchAsync(
				normRoot,
				"type:file",
				new RecursiveSearchOptions(includeHidden, includeProtectedSystem, MaxResults: 50000),
				cancellationToken
			).ConfigureAwait(false);

			if (mftAll.Handled) {
				FileEntry[] arr = mftAll.Matches;
				Array.Sort(arr, static (a, b) => b.SizeBytes.CompareTo(a.SizeBytes));
				int take = Math.Min(arr.Length, TopLargestFilesLimit);
				List<SpaceBreakdownItem> mftTop = new(take);
				for (int i = 0; i < take; i++) {
					FileEntry f = arr[i];
					if (f.Kind != FileEntryKind.File) {
						continue;
					}
					mftTop.Add(new SpaceBreakdownItem(
						Name: f.Name,
						FullPath: f.FullPath,
						RelativeParentPath: FormatRelativeParent(f.FullPath, normRoot),
						IsDirectory: false,
						SizeBytes: f.SizeBytes,
						FileCount: 1,
						SubdirectoryCount: 0,
						RatioOfScope: scopeTotalBytes > 0 ? Math.Clamp(f.SizeBytes / denom, 0.0, 1.0) : 0.0,
						ModifiedTime: f.ModifiedTime
					));
				}
				if (mftTop.Count > 0 || scopeTotalBytes <= 0L) {
					return mftTop;
				}
			}
		}

		return await Task.Run(() => {
			DuplicateScanOptions opts = new(
				MinFileSizeBytes: 1,
				ApplyCustomHideRules: false,
				IncludeHidden: includeHidden,
				IncludeProtectedSystem: includeProtectedSystem
			);
			List<FileEntry> allFiles = EnumerateCandidateFilesStackWalk(normRoot, minSizeBytes: 1, opts, cancellationToken);
			allFiles.Sort(static (a, b) => b.SizeBytes.CompareTo(a.SizeBytes));
			int take = Math.Min(allFiles.Count, TopLargestFilesLimit);
			List<SpaceBreakdownItem> top = new(take);
			for (int i = 0; i < take; i++) {
				FileEntry f = allFiles[i];
				top.Add(new SpaceBreakdownItem(
					Name: f.Name,
					FullPath: f.FullPath,
					RelativeParentPath: FormatRelativeParent(f.FullPath, normRoot),
					IsDirectory: false,
					SizeBytes: f.SizeBytes,
					FileCount: 1,
					SubdirectoryCount: 0,
					RatioOfScope: scopeTotalBytes > 0 ? Math.Clamp(f.SizeBytes / denom, 0.0, 1.0) : 0.0,
					ModifiedTime: f.ModifiedTime
				));
			}
			return top;
		}, cancellationToken).ConfigureAwait(false);
	}

	private static List<FileEntry> EnumerateCandidateFilesStackWalk(
		string normRoot,
		long minSizeBytes,
		DuplicateScanOptions options,
		CancellationToken cancellationToken
	) {
		List<FileEntry> files = new(1024);
		Stack<string> pendingDirs = new();
		pendingDirs.Push(normRoot);
		CompiledCustomHideFilter hideFilter = options.ApplyCustomHideRules
			? (options.CustomHideFilter ?? CompiledCustomHideFilter.Compile(AppSettingsService.Instance.Model.CustomHideRules))
			: CompiledCustomHideFilter.Empty;

		EnumerationOptions enumOpts = new() {
			IgnoreInaccessible = true,
			RecurseSubdirectories = false,
			ReturnSpecialDirectories = false,
			AttributesToSkip = 0,
		};

		while (pendingDirs.Count > 0) {
			cancellationToken.ThrowIfCancellationRequested();
			string currentDir = pendingDirs.Pop();
			string extDir = Win32FileSystemNative.ToExtendedLengthPath(currentDir);

			IEnumerable<FileSystemInfo> infos;
			try {
				DirectoryInfo di = new(extDir);
				if (!di.Exists) {
					continue;
				}
				infos = di.EnumerateFileSystemInfos("*", enumOpts);
			} catch {
				continue;
			}

			foreach (FileSystemInfo fsi in infos) {
				cancellationToken.ThrowIfCancellationRequested();
				FileAttributes attrs = fsi.Attributes;

				// 跳过符号链接/目录联接防死循环与重复计入同一物理目标
				if ((attrs & FileAttributes.ReparsePoint) != 0) {
					continue;
				}

				bool isHidden = (attrs & FileAttributes.Hidden) != 0;
				bool isSystem = (attrs & FileAttributes.System) != 0;
				if (!options.IncludeProtectedSystem && isHidden && isSystem) {
					continue;
				}
				if (!options.IncludeHidden && isHidden) {
					continue;
				}

				if (fsi is DirectoryInfo subDir) {
					if (hideFilter.HasActiveRules && hideFilter.ShouldHide(subDir.Name.AsSpan(), isDirectory: true)) {
						continue;
					}
					string cleanChildDir = ExplorerLocation.NormalizeLocalPath(subDir.FullName);
					if (cleanChildDir.Length > 0) {
						pendingDirs.Push(cleanChildDir);
					}
				} else if (fsi is FileInfo fi) {
					if (hideFilter.HasActiveRules && hideFilter.ShouldHide(fi.Name.AsSpan(), isDirectory: false)) {
						continue;
					}
					long len;
					try {
						len = fi.Length;
					} catch {
						continue;
					}
					if (len < minSizeBytes) {
						continue;
					}

					string cleanFilePath = ExplorerLocation.NormalizeLocalPath(fi.FullName);
					files.Add(new FileEntry(
						Name: fi.Name,
						FullPath: cleanFilePath,
						Extension: FileEntry.ExtractNormalizedExtension(fi.Name),
						Kind: FileEntryKind.File,
						Attributes: attrs,
						SizeBytes: len,
						ModifiedTime: fi.LastWriteTime,
						CreatedTime: fi.CreationTime
					));
				}
			}
		}

		return files;
	}

	private static bool TryComputeEdgeFingerprintZeroLock(
		string fullPath,
		long expectedSize,
		out ulong edgeHash,
		out bool isFullContentHash
	) {
		edgeHash = 0;
		isFullContentHash = false;
		try {
			string extPath = Win32FileSystemNative.ToExtendedLengthPath(fullPath);
			using FileStream fs = new(
				extPath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete,
				bufferSize: 8192,
				FileOptions.RandomAccess
			);

			long actualLen = fs.Length;
			if (actualLen != expectedSize || actualLen <= 0) {
				return false;
			}

			if (actualLen <= FastFingerprintTotalThreshold) {
				Span<byte> smallBuf = stackalloc byte[(int)actualLen];
				int readTotal = 0;
				while (readTotal < smallBuf.Length) {
					int r = fs.Read(smallBuf[readTotal..]);
					if (r <= 0) {
						break;
					}
					readTotal += r;
				}
				if (readTotal != smallBuf.Length) {
					return false;
				}
				edgeHash = XxHash3Algorithm.HashToUInt64(smallBuf);
				isFullContentHash = true;
				return true;
			}

			// 首 4 KB + 尾 4 KB + 文件长度 8 字节拼成 8200 字节指纹缓冲
			Span<byte> sample = stackalloc byte[FastFingerprintTotalThreshold + 8];
			BinaryPrimitives.WriteInt64LittleEndian(sample[..8], actualLen);

			int headRead = 0;
			Span<byte> headSlice = sample.Slice(8, FastFingerprintHeadBytes);
			while (headRead < FastFingerprintHeadBytes) {
				int r = fs.Read(headSlice[headRead..]);
				if (r <= 0) {
					return false;
				}
				headRead += r;
			}

			_ = fs.Seek(actualLen - FastFingerprintTailBytes, SeekOrigin.Begin);
			int tailRead = 0;
			Span<byte> tailSlice = sample.Slice(8 + FastFingerprintHeadBytes, FastFingerprintTailBytes);
			while (tailRead < FastFingerprintTailBytes) {
				int r = fs.Read(tailSlice[tailRead..]);
				if (r <= 0) {
					return false;
				}
				tailRead += r;
			}

			edgeHash = XxHash3Algorithm.HashToUInt64(sample);
			isFullContentHash = false;
			return true;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		}
	}

	private static async Task<ulong?> TryComputeFullXxHash3ZeroLockAsync(
		string fullPath,
		CancellationToken cancellationToken
	) {
		try {
			string extPath = Win32FileSystemNative.ToExtendedLengthPath(fullPath);
			using FileStream fs = new(
				extPath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete,
				bufferSize: 65536,
				FileOptions.SequentialScan | FileOptions.Asynchronous
			);
			return await XxHash3Algorithm.HashStreamToUInt64Async(fs, cancellationToken).ConfigureAwait(false);
		} catch (OperationCanceledException) {
			throw;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return null;
		}
	}

	private static bool DirectoryHasAnyChildEntry(string directoryPath) {
		try {
			string extPath = Win32FileSystemNative.ToExtendedLengthPath(directoryPath);
			using IEnumerator<string> enumerator = Directory.EnumerateFileSystemEntries(extPath).GetEnumerator();
			return enumerator.MoveNext();
		} catch {
			return false;
		}
	}

	private static string FormatRelativeParent(string fullFilePath, string normRoot) {
		string? parent = Path.GetDirectoryName(fullFilePath);
		if (string.IsNullOrEmpty(parent)) {
			return string.Empty;
		}
		if (string.Equals(parent, normRoot, StringComparison.OrdinalIgnoreCase)) {
			return @".\";
		}
		string prefix = normRoot.EndsWith('\\') ? normRoot : (normRoot + "\\");
		return parent.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
			? parent[prefix.Length..]
			: parent;
	}
}
