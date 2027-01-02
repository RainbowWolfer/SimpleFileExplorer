using SimpleFileExplorer.Strings;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.FileSystem;

public enum FileGroupBy : byte {
	None = 0,
	ModifiedTime = 1,
	CreatedTime = 2,
	Type = 3,
	Size = 4,
	NameInitial = 5,
	ParentDirectory = 6,
	DriveType = 7,
}

public readonly record struct FileGroupOptions(
	FileGroupBy GroupBy = FileGroupBy.None,
	bool Ascending = true
) {
	public static FileGroupOptions None => new(FileGroupBy.None, Ascending: true);

	public bool IsGrouped => GroupBy != FileGroupBy.None;

	public static FileGroupOptions CreateDefaultFor(FileGroupBy groupBy) {
		bool defaultAscending = groupBy switch {
			FileGroupBy.ModifiedTime => false,
			FileGroupBy.CreatedTime => false,
			FileGroupBy.Size => false,
			_ => true,
		};
		return new FileGroupOptions(groupBy, defaultAscending);
	}

	public static string GetDisplayLabel(FileGroupBy groupBy, bool isThisPc = false) => groupBy switch {
		FileGroupBy.None => AppStrings.Group_By_None,
		FileGroupBy.ModifiedTime => AppStrings.Group_By_ModifiedTime,
		FileGroupBy.CreatedTime => AppStrings.Group_By_CreatedTime,
		FileGroupBy.Type => isThisPc ? AppStrings.Group_By_FileSystem : AppStrings.Group_By_Type,
		FileGroupBy.Size => isThisPc ? AppStrings.Group_By_TotalCapacity : AppStrings.Group_By_Size,
		FileGroupBy.NameInitial => AppStrings.Group_By_NameInitial,
		FileGroupBy.ParentDirectory => AppStrings.Group_By_ParentDirectory,
		FileGroupBy.DriveType => AppStrings.Group_By_DriveType,
		_ => AppStrings.Group_By_NoneShort,
	};
}

public readonly record struct FileEntryGroupSection(
	string Key,
	string Title,
	int StartIndex,
	int Count,
	bool IsCollapsed,
	int Depth = 0,
	string? DirectoryPath = null
) {
	public int EndIndexExclusive => StartIndex + Count;
}

/// <summary>
/// 高性能零容器虚拟化分组排序引擎：
/// 先按分组桶优先级、再按组内 <see cref="IComparer{FileEntry}"/> 对连续 <see cref="FileEntry"/> 数组原位重排，
/// 输出各分组在 <c>Entries</c> 数组中的连续区间切片 <see cref="FileEntryGroupSection"/>，确保原有基于下标的选择模型 100% 零偏移。
/// </summary>
public static class FileGroupingEngine {
	private const int ParallelGroupSortItemThreshold = 4096;
	private const int ParallelSingleBucketThreshold = 8192;

	private readonly record struct BucketDescriptor(
		bool PinFolderGroupFirst,
		int OrderRank,
		string Key,
		string Title,
		int Depth = 0,
		string? DirectoryPath = null
	);

	private sealed class GroupBucketWorkItem(BucketDescriptor descriptor) {
		public BucketDescriptor Descriptor { get; } = descriptor;

		public List<int> ItemIndices { get; } = new(8);
	}

	public static FileEntryGroupSection[] SortAndGroupInPlace(
		FileEntry[]? entries,
		FileGroupOptions groupOptions,
		IComparer<FileEntry> withinGroupComparer,
		IReadOnlySet<string>? collapsedGroupKeys,
		DateTime nowLocal,
		Func<FileEntry, string>? typeDescriptionResolver = null,
		string? searchRootPath = null
	) {
		if (entries is null || entries.Length == 0) {
			return [];
		}

		if (groupOptions.GroupBy == FileGroupBy.None) {
			if (entries.Length > 1) {
				_ = BranchTreeSorter.ParallelSortInPlace(entries, withinGroupComparer);
			}
			return [];
		}

		int count = entries.Length;
		DateTime today = nowLocal.Date;
		int diffToMonday = ((int)today.DayOfWeek + 6) % 7;
		DateTime startOfThisWeek = today.AddDays(-diffToMonday);
		DateTime startOfLastWeek = startOfThisWeek.AddDays(-7);
		DateTime startOfThisMonth = new(today.Year, today.Month, 1);
		DateTime startOfLastMonth = startOfThisMonth.AddMonths(-1);

		List<GroupBucketWorkItem> uniqueBuckets = new(Math.Clamp(count / 32, 8, 16384));
		Dictionary<string, int> keyToBucketIndex = new(StringComparer.Ordinal);

		if (groupOptions.GroupBy == FileGroupBy.ParentDirectory) {
			Dictionary<string, int> localParentToBucket = new(StringComparer.OrdinalIgnoreCase);
			Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> spanLookup = localParentToBucket.GetAlternateLookup<ReadOnlySpan<char>>();
			string? lastParentSource = null;
			int lastParentLength = -1;
			int lastBucketIndex = -1;

			for (int i = 0; i < count; i++) {
				string fullPath = entries[i].FullPath;
				if (TryExtractStandardLocalParentLength(fullPath, out int parentLen)) {
					ReadOnlySpan<char> parentSpan = fullPath.AsSpan(0, parentLen);
					int bucketIdx;
					if (lastParentSource is not null
						&& lastParentLength == parentLen
						&& lastParentSource.AsSpan(0, lastParentLength).Equals(parentSpan, StringComparison.OrdinalIgnoreCase)) {
						bucketIdx = lastBucketIndex;
					} else if (spanLookup.TryGetValue(parentSpan, out int cachedBucketIdx)) {
						bucketIdx = cachedBucketIdx;
						lastParentSource = fullPath;
						lastParentLength = parentLen;
						lastBucketIndex = bucketIdx;
					} else {
						BucketDescriptor desc = ComputeParentDirectoryBucket(fullPath, searchRootPath);
						bucketIdx = GetOrAddBucket(uniqueBuckets, keyToBucketIndex, in desc);
						localParentToBucket[parentSpan.ToString()] = bucketIdx;
						lastParentSource = fullPath;
						lastParentLength = parentLen;
						lastBucketIndex = bucketIdx;
					}
					uniqueBuckets[bucketIdx].ItemIndices.Add(i);
				} else {
					BucketDescriptor desc = ComputeParentDirectoryBucket(fullPath, searchRootPath);
					int bucketIdx = GetOrAddBucket(uniqueBuckets, keyToBucketIndex, in desc);
					uniqueBuckets[bucketIdx].ItemIndices.Add(i);
				}
			}
		} else {
			for (int i = 0; i < count; i++) {
				BucketDescriptor desc = ComputeBucket(
					in entries[i],
					groupOptions.GroupBy,
					today,
					startOfThisWeek,
					startOfLastWeek,
					startOfThisMonth,
					startOfLastMonth,
					typeDescriptionResolver,
					searchRootPath
				);
				int bucketIdx = GetOrAddBucket(uniqueBuckets, keyToBucketIndex, in desc);
				uniqueBuckets[bucketIdx].ItemIndices.Add(i);
			}
		}

		// 1. 仅对去重后的 K 个分组桶头做自然序排序（例如 36 万文件仅排 1.5 万个桶头而非 36 万项）
		bool groupAsc = groupOptions.Ascending;
		if (uniqueBuckets.Count > 1) {
			uniqueBuckets.Sort((GroupBucketWorkItem a, GroupBucketWorkItem b) => CompareBucketDescriptors(a.Descriptor, b.Descriptor, groupAsc));
		}

		// 2. 组内条目排序：同一父目录桶内可直接启用免路径拆段叶节点快路，大集合自动多核并行
		IComparer<FileEntry> effectiveWithinComparer = groupOptions.GroupBy == FileGroupBy.ParentDirectory && withinGroupComparer is FileEntryComparer fec
			? fec.CreateSameParentGroupFastComparer()
			: withinGroupComparer;

		FileEntry[] sourceSnapshot = new FileEntry[count];
		Array.Copy(entries, sourceSnapshot, count);

		int[] writeStarts = new int[uniqueBuckets.Count];
		FileEntryGroupSection[] sections = new FileEntryGroupSection[uniqueBuckets.Count];
		int cursor = 0;
		for (int b = 0; b < uniqueBuckets.Count; b++) {
			GroupBucketWorkItem work = uniqueBuckets[b];
			int bucketCount = work.ItemIndices.Count;
			writeStarts[b] = cursor;
			BucketDescriptor d = work.Descriptor;
			bool collapsed = collapsedGroupKeys is not null && collapsedGroupKeys.Contains(d.Key);
			sections[b] = new FileEntryGroupSection(
				Key: d.Key,
				Title: d.Title,
				StartIndex: cursor,
				Count: bucketCount,
				IsCollapsed: collapsed,
				Depth: d.Depth,
				DirectoryPath: d.DirectoryPath
			);
			cursor += bucketCount;
		}

		if (count >= ParallelGroupSortItemThreshold && uniqueBuckets.Count >= 2) {
			_ = Parallel.ForEach(Partitioner.Create(0, uniqueBuckets.Count), range => {
				for (int b = range.Item1; b < range.Item2; b++) {
					WriteSortedBucket(uniqueBuckets[b], sourceSnapshot, entries, writeStarts[b], effectiveWithinComparer);
				}
			});
		} else {
			for (int b = 0; b < uniqueBuckets.Count; b++) {
				WriteSortedBucket(uniqueBuckets[b], sourceSnapshot, entries, writeStarts[b], effectiveWithinComparer);
			}
		}

		return sections;
	}

	private static int GetOrAddBucket(
		List<GroupBucketWorkItem> uniqueBuckets,
		Dictionary<string, int> keyToBucketIndex,
		in BucketDescriptor desc
	) {
		if (keyToBucketIndex.TryGetValue(desc.Key, out int idx)) {
			return idx;
		}
		int newIdx = uniqueBuckets.Count;
		uniqueBuckets.Add(new GroupBucketWorkItem(desc));
		keyToBucketIndex[desc.Key] = newIdx;
		return newIdx;
	}

	private static int CompareBucketDescriptors(in BucketDescriptor ba, in BucketDescriptor bb, bool groupAsc) {
		if (ba.PinFolderGroupFirst != bb.PinFolderGroupFirst) {
			return ba.PinFolderGroupFirst ? -1 : 1;
		}

		int cmpOrder = ba.OrderRank.CompareTo(bb.OrderRank);
		if (cmpOrder != 0) {
			return groupAsc ? cmpOrder : -cmpOrder;
		}

		if (!string.Equals(ba.Key, bb.Key, StringComparison.Ordinal)) {
			int cmpTitle = NaturalSortComparer.CompareNatural(ba.Title.AsSpan(), bb.Title.AsSpan());
			if (cmpTitle == 0) {
				cmpTitle = string.Compare(ba.Key, bb.Key, StringComparison.Ordinal);
			}
			return groupAsc ? cmpTitle : -cmpTitle;
		}

		return 0;
	}

	private static void WriteSortedBucket(
		GroupBucketWorkItem work,
		FileEntry[] sourceSnapshot,
		FileEntry[] destination,
		int destOffset,
		IComparer<FileEntry> withinGroupComparer
	) {
		List<int> itemIndices = work.ItemIndices;
		int bucketCount = itemIndices.Count;
		if (bucketCount <= 0) {
			return;
		}

		if (bucketCount == 1) {
			destination[destOffset] = sourceSnapshot[itemIndices[0]];
			return;
		}

		if (bucketCount >= ParallelSingleBucketThreshold) {
			FileEntry[] slice = new FileEntry[bucketCount];
			for (int i = 0; i < bucketCount; i++) {
				slice[i] = sourceSnapshot[itemIndices[i]];
			}
			_ = BranchTreeSorter.ParallelSortInPlace(slice, withinGroupComparer);
			Array.Copy(slice, 0, destination, destOffset, bucketCount);
			return;
		}

		itemIndices.Sort((int ia, int ib) => withinGroupComparer.Compare(sourceSnapshot[ia], sourceSnapshot[ib]));
		for (int i = 0; i < bucketCount; i++) {
			destination[destOffset + i] = sourceSnapshot[itemIndices[i]];
		}
	}

	private static bool TryExtractStandardLocalParentLength(string? fullPath, out int parentLength) {
		parentLength = 0;
		if (string.IsNullOrEmpty(fullPath) || fullPath.Length < 4) {
			return false;
		}
		if (fullPath.Contains("!/", StringComparison.Ordinal)
			|| Services.RecycleBinService.Instance.TryGetMetadata(fullPath, out _)) {
			return false;
		}
		int trimmedEnd = fullPath.Length;
		while (trimmedEnd > 0 && (fullPath[trimmedEnd - 1] == '\\' || fullPath[trimmedEnd - 1] == '/')) {
			trimmedEnd--;
		}
		int lastSep = fullPath.AsSpan(0, trimmedEnd).LastIndexOfAny('\\', '/');
		if (lastSep <= 0) {
			return false;
		}
		// 盘符根目录如 "F:\foo.txt" 保留 "F:\" (长度 3)，普通子目录如 "F:\a\b.txt" 取 "F:\a"
		if (lastSep == 2 && fullPath[1] == ':') {
			parentLength = Math.Min(trimmedEnd, 3);
			return parentLength == 3;
		}
		parentLength = lastSep;
		return true;
	}

	private static BucketDescriptor ComputeBucket(
		in FileEntry entry,
		FileGroupBy groupBy,
		DateTime today,
		DateTime startOfThisWeek,
		DateTime startOfLastWeek,
		DateTime startOfThisMonth,
		DateTime startOfLastMonth,
		Func<FileEntry, string>? typeDescriptionResolver,
		string? searchRootPath
	) {
		switch (groupBy) {
			case FileGroupBy.ModifiedTime:
				return ComputeDateBucket(entry.ModifiedTime, today, startOfThisWeek, startOfLastWeek, startOfThisMonth, startOfLastMonth);

			case FileGroupBy.CreatedTime:
				return ComputeDateBucket(entry.CreatedTime, today, startOfThisWeek, startOfLastWeek, startOfThisMonth, startOfLastMonth);

			case FileGroupBy.Type: {
				if (entry.Kind == FileEntryKind.Drive) {
					string fs = !entry.IsDriveOnline
						? AppStrings.Group_OfflineOrInaccessible
						: string.IsNullOrWhiteSpace(entry.DriveFormat)
							? AppStrings.Group_UnknownFileSystem
							: entry.DriveFormat.ToUpperInvariant();
					int rank = entry.IsDriveOnline ? 10 : 90;
					return new BucketDescriptor(false, rank, "fs:" + fs, fs);
				}

				if (entry.Kind == FileEntryKind.Directory) {
					return new BucketDescriptor(PinFolderGroupFirst: true, OrderRank: 0, Key: "type:__folder__", Title: AppStrings.Group_Folder);
				}

				string typeLabel = typeDescriptionResolver is not null
					? typeDescriptionResolver(entry)
					: string.IsNullOrEmpty(entry.Extension)
						? AppStrings.Group_File
						: LocalizationManager.Format(nameof(AppStrings.Group_FileExtFormat), "{0} File", entry.Extension.TrimStart('.').ToUpperInvariant());
				if (string.IsNullOrWhiteSpace(typeLabel)) {
					typeLabel = AppStrings.Group_File;
				}
				return new BucketDescriptor(false, 10, "type:" + typeLabel.ToUpperInvariant(), typeLabel);
			}

			case FileGroupBy.Size: {
				if (entry.Kind == FileEntryKind.Drive) {
					return ComputeDriveCapacityBucket(in entry);
				}
				if (entry.Kind == FileEntryKind.Directory) {
					return new BucketDescriptor(PinFolderGroupFirst: true, OrderRank: 0, Key: "size:__folder__", Title: AppStrings.Group_Folder);
				}
				return ComputeFileSizeBucket(entry.SizeBytes);
			}

			case FileGroupBy.NameInitial:
				return ComputeNameInitialBucket(entry.Name);

			case FileGroupBy.ParentDirectory:
				return ComputeParentDirectoryBucket(entry.FullPath, searchRootPath);

			case FileGroupBy.DriveType:
				return ComputeDriveTypeBucket(in entry);

			default:
				return new BucketDescriptor(false, 0, "all", AppStrings.Group_All);
		}
	}

	private static BucketDescriptor ComputeDateBucket(
		DateTime timestamp,
		DateTime today,
		DateTime startOfThisWeek,
		DateTime startOfLastWeek,
		DateTime startOfThisMonth,
		DateTime startOfLastMonth
	) {
		if (timestamp == default || timestamp.Year <= 1601) {
			return new BucketDescriptor(false, 0, "date:unknown", AppStrings.Group_Date_Unknown);
		}

		DateTime d = timestamp.Date;
		DateTime yesterday = today.AddDays(-1);

		if (d >= today) {
			return new BucketDescriptor(false, 800, "date:today", AppStrings.Group_Date_Today);
		}
		if (d == yesterday) {
			return new BucketDescriptor(false, 700, "date:yesterday", AppStrings.Group_Date_Yesterday);
		}
		if (d >= startOfThisWeek) {
			return new BucketDescriptor(false, 600, "date:this_week", AppStrings.Group_Date_EarlierThisWeek);
		}
		if (d >= startOfLastWeek) {
			return new BucketDescriptor(false, 500, "date:last_week", AppStrings.Group_Date_LastWeek);
		}
		if (d >= startOfThisMonth) {
			return new BucketDescriptor(false, 400, "date:this_month", AppStrings.Group_Date_EarlierThisMonth);
		}
		if (d >= startOfLastMonth) {
			return new BucketDescriptor(false, 300, "date:last_month", AppStrings.Group_Date_LastMonth);
		}
		if (d.Year == today.Year) {
			return new BucketDescriptor(false, 200, "date:this_year", AppStrings.Group_Date_EarlierThisYear);
		}
		return new BucketDescriptor(false, 100, "date:older", AppStrings.Group_Date_Older);
	}

	private static BucketDescriptor ComputeFileSizeBucket(long sizeBytes) {
		const long Kb = 1024L;
		const long Mb = 1024L * 1024L;
		const long Gb = 1024L * 1024L * 1024L;

		if (sizeBytes < 0) {
			return new BucketDescriptor(false, 0, "size:unknown", AppStrings.Group_Size_Unknown);
		}
		if (sizeBytes == 0) {
			return new BucketDescriptor(false, 100, "size:empty", AppStrings.Group_Size_Empty);
		}
		if (sizeBytes < 16 * Kb) {
			return new BucketDescriptor(false, 200, "size:tiny", AppStrings.Group_Size_Tiny);
		}
		if (sizeBytes < 1 * Mb) {
			return new BucketDescriptor(false, 300, "size:small", AppStrings.Group_Size_Small);
		}
		if (sizeBytes < 128 * Mb) {
			return new BucketDescriptor(false, 400, "size:medium", AppStrings.Group_Size_Medium);
		}
		if (sizeBytes < 1 * Gb) {
			return new BucketDescriptor(false, 500, "size:large", AppStrings.Group_Size_Large);
		}
		return new BucketDescriptor(false, 600, "size:huge", AppStrings.Group_Size_Huge);
	}

	private static BucketDescriptor ComputeDriveCapacityBucket(in FileEntry entry) {
		const long Gb = 1024L * 1024L * 1024L;
		const long Tb = 1024L * Gb;

		if (!entry.IsDriveOnline || entry.SizeBytes <= 0) {
			return new BucketDescriptor(false, 0, "dsize:offline", AppStrings.Group_DriveCapacity_Offline);
		}
		if (entry.SizeBytes < 256L * Gb) {
			return new BucketDescriptor(false, 100, "dsize:sub256g", AppStrings.Group_DriveCapacity_Under256G);
		}
		if (entry.SizeBytes < 1L * Tb) {
			return new BucketDescriptor(false, 200, "dsize:256g_1t", "256 GB - 1 TB");
		}
		if (entry.SizeBytes < 4L * Tb) {
			return new BucketDescriptor(false, 300, "dsize:1t_4t", "1 TB - 4 TB");
		}
		return new BucketDescriptor(false, 400, "dsize:over4t", AppStrings.Group_DriveCapacity_Over4T);
	}

	private static BucketDescriptor ComputeNameInitialBucket(string name) {
		if (string.IsNullOrWhiteSpace(name)) {
			return new BucketDescriptor(false, 900, "init:other", AppStrings.Group_Initial_Other);
		}

		char ch = char.ToUpperInvariant(name.TrimStart()[0]);
		if (ch is >= '0' and <= '9') {
			return new BucketDescriptor(false, 10, "init:0-9", "0 - 9");
		}
		if (ch is >= 'A' and <= 'Z') {
			string letter = ch.ToString();
			return new BucketDescriptor(false, 100 + (ch - 'A'), "init:" + letter, letter);
		}
		if (ch is >= (char)0x4E00 and <= (char)0x9FFF) {
			return new BucketDescriptor(false, 500, "init:cjk", AppStrings.Group_Initial_Cjk);
		}
		return new BucketDescriptor(false, 5, "init:sym", AppStrings.Group_Initial_Symbols);
	}

	private static BucketDescriptor ComputeParentDirectoryBucket(string fullPath, string? searchRootPath) {
		if (Services.RecycleBinService.Instance.TryGetMetadata(fullPath, out Services.RecycleBinEntryMetadata rbMeta)) {
			string origDir = rbMeta.OriginalDirectory;
			if (string.IsNullOrEmpty(origDir)) {
				return new BucketDescriptor(false, 0, "dir:root", AppStrings.Group_Dir_Root, Depth: 0, DirectoryPath: null);
			}
			return new BucketDescriptor(false, 10, "dir:" + origDir.ToUpperInvariant(), origDir, Depth: 0, DirectoryPath: origDir);
		}

		string? exactParentDir = ResolveExactParentDirectoryPath(fullPath);

		if (!string.IsNullOrWhiteSpace(searchRootPath)) {
			string[] relParentSegs = BranchPathHelper.ExtractRelativeParentSegments(fullPath, searchRootPath);
			if (relParentSegs.Length == 0) {
				string? rootDir = exactParentDir;
				if (string.IsNullOrEmpty(rootDir)) {
					rootDir = ExplorerLocation.TryParseArchiveVirtualPath(searchRootPath, out string rArch, out string rInner)
						? ExplorerLocation.CreateArchive(rArch, rInner).AddressText
						: ExplorerLocation.NormalizeLocalPath(searchRootPath);
				}
				return new BucketDescriptor(false, 0, "dir:.", AppStrings.Group_Dir_Current, Depth: 0, DirectoryPath: rootDir);
			}
			string relKey = string.Join('/', relParentSegs).ToUpperInvariant();
			string relTitle = string.Join(" › ", relParentSegs);
			return new BucketDescriptor(false, 10, "dir:" + relKey, relTitle, Depth: Math.Min(relParentSegs.Length, 6), DirectoryPath: exactParentDir);
		}

		if (string.IsNullOrEmpty(exactParentDir)) {
			return new BucketDescriptor(false, 0, "dir:root", AppStrings.Group_Dir_Root, Depth: 0, DirectoryPath: null);
		}
		return new BucketDescriptor(false, 10, "dir:" + exactParentDir.ToUpperInvariant(), exactParentDir, Depth: 0, DirectoryPath: exactParentDir);
	}

	public static string? ResolveExactParentDirectoryPath(string fullPath) {
		if (string.IsNullOrWhiteSpace(fullPath)) {
			return null;
		}
		if (ExplorerLocation.TryParseArchiveVirtualPath(fullPath, out string archFile, out string archInner)) {
			int slash = archInner.LastIndexOf('/');
			string parentInner = slash > 0 ? archInner[..slash] : string.Empty;
			return ExplorerLocation.CreateArchive(archFile, parentInner).AddressText;
		}
		string? parent = Path.GetDirectoryName(fullPath);
		return string.IsNullOrWhiteSpace(parent) ? null : ExplorerLocation.NormalizeLocalPath(parent);
	}

	private static BucketDescriptor ComputeDriveTypeBucket(in FileEntry entry) {
		if (entry.Kind == FileEntryKind.Directory) {
			return new BucketDescriptor(false, 50, "drv:folders", AppStrings.Group_Drive_Folders);
		}
		return entry.DriveKind switch {
			DriveKind.Fixed or DriveKind.Ram => new BucketDescriptor(false, 100, "drv:fixed", AppStrings.Group_Drive_DevicesAndDrives),
			DriveKind.Removable or DriveKind.CdRom => new BucketDescriptor(false, 200, "drv:removable", AppStrings.Group_Drive_RemovableStorage),
			DriveKind.PortableDevice => new BucketDescriptor(false, 250, "drv:portable", AppStrings.Group_Drive_PortableDevices),
			DriveKind.Network => new BucketDescriptor(false, 300, "drv:network", AppStrings.Group_Drive_NetworkLocations),
			_ => new BucketDescriptor(false, 400, "drv:other", AppStrings.Group_Drive_OtherLocations),
		};
	}
}
