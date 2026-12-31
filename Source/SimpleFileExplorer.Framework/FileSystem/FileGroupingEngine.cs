using System;
using System.Collections.Generic;
using System.IO;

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
		FileGroupBy.None => "不分组",
		FileGroupBy.ModifiedTime => "修改日期",
		FileGroupBy.CreatedTime => "创建日期",
		FileGroupBy.Type => isThisPc ? "文件系统" : "类型",
		FileGroupBy.Size => isThisPc ? "总容量" : "大小分级",
		FileGroupBy.NameInitial => "名称首字母",
		FileGroupBy.ParentDirectory => "所在文件夹",
		FileGroupBy.DriveType => "驱动器类型",
		_ => "无",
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
	private readonly record struct BucketDescriptor(
		bool PinFolderGroupFirst,
		int OrderRank,
		string Key,
		string Title,
		int Depth = 0,
		string? DirectoryPath = null
	);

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
				Array.Sort(entries, withinGroupComparer);
			}
			return [];
		}

		int count = entries.Length;
		BucketDescriptor[] descriptors = new BucketDescriptor[count];
		int[] indices = new int[count];
		DateTime today = nowLocal.Date;
		int diffToMonday = ((int)today.DayOfWeek + 6) % 7;
		DateTime startOfThisWeek = today.AddDays(-diffToMonday);
		DateTime startOfLastWeek = startOfThisWeek.AddDays(-7);
		DateTime startOfThisMonth = new(today.Year, today.Month, 1);
		DateTime startOfLastMonth = startOfThisMonth.AddMonths(-1);

		for (int i = 0; i < count; i++) {
			indices[i] = i;
			descriptors[i] = ComputeBucket(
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
		}

		bool groupAsc = groupOptions.Ascending;
		Array.Sort(indices, (int ia, int ib) => {
			ref readonly BucketDescriptor ba = ref descriptors[ia];
			ref readonly BucketDescriptor bb = ref descriptors[ib];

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

			return withinGroupComparer.Compare(entries[ia], entries[ib]);
		});

		FileEntry[] sortedEntries = new FileEntry[count];
		BucketDescriptor[] sortedBuckets = new BucketDescriptor[count];
		for (int i = 0; i < count; i++) {
			int src = indices[i];
			sortedEntries[i] = entries[src];
			sortedBuckets[i] = descriptors[src];
		}
		Array.Copy(sortedEntries, entries, count);

		List<FileEntryGroupSection> sections = new(16);
		int segStart = 0;
		while (segStart < count) {
			string segKey = sortedBuckets[segStart].Key;
			string segTitle = sortedBuckets[segStart].Title;
			int segEnd = segStart + 1;
			while (segEnd < count && string.Equals(sortedBuckets[segEnd].Key, segKey, StringComparison.Ordinal)) {
				segEnd++;
			}

			bool collapsed = collapsedGroupKeys is not null && collapsedGroupKeys.Contains(segKey);
			sections.Add(new FileEntryGroupSection(
				Key: segKey,
				Title: segTitle,
				StartIndex: segStart,
				Count: segEnd - segStart,
				IsCollapsed: collapsed,
				Depth: sortedBuckets[segStart].Depth,
				DirectoryPath: sortedBuckets[segStart].DirectoryPath
			));
			segStart = segEnd;
		}

		return sections.ToArray();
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
						? "离线或不可访问"
						: string.IsNullOrWhiteSpace(entry.DriveFormat)
							? "未知文件系统"
							: entry.DriveFormat.ToUpperInvariant();
					int rank = entry.IsDriveOnline ? 10 : 90;
					return new BucketDescriptor(false, rank, "fs:" + fs, fs);
				}

				if (entry.Kind == FileEntryKind.Directory) {
					return new BucketDescriptor(PinFolderGroupFirst: true, OrderRank: 0, Key: "type:__folder__", Title: "文件夹");
				}

				string typeLabel = typeDescriptionResolver is not null
					? typeDescriptionResolver(entry)
					: string.IsNullOrEmpty(entry.Extension)
						? "文件"
						: $"{entry.Extension.TrimStart('.').ToUpperInvariant()} 文件";
				if (string.IsNullOrWhiteSpace(typeLabel)) {
					typeLabel = "文件";
				}
				return new BucketDescriptor(false, 10, "type:" + typeLabel.ToUpperInvariant(), typeLabel);
			}

			case FileGroupBy.Size: {
				if (entry.Kind == FileEntryKind.Drive) {
					return ComputeDriveCapacityBucket(in entry);
				}
				if (entry.Kind == FileEntryKind.Directory) {
					return new BucketDescriptor(PinFolderGroupFirst: true, OrderRank: 0, Key: "size:__folder__", Title: "文件夹");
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
				return new BucketDescriptor(false, 0, "all", "全部");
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
			return new BucketDescriptor(false, 0, "date:unknown", "未知日期");
		}

		DateTime d = timestamp.Date;
		DateTime yesterday = today.AddDays(-1);

		if (d >= today) {
			return new BucketDescriptor(false, 800, "date:today", "今天");
		}
		if (d == yesterday) {
			return new BucketDescriptor(false, 700, "date:yesterday", "昨天");
		}
		if (d >= startOfThisWeek) {
			return new BucketDescriptor(false, 600, "date:this_week", "本周早些时候");
		}
		if (d >= startOfLastWeek) {
			return new BucketDescriptor(false, 500, "date:last_week", "上周");
		}
		if (d >= startOfThisMonth) {
			return new BucketDescriptor(false, 400, "date:this_month", "本月早些时候");
		}
		if (d >= startOfLastMonth) {
			return new BucketDescriptor(false, 300, "date:last_month", "上月");
		}
		if (d.Year == today.Year) {
			return new BucketDescriptor(false, 200, "date:this_year", "今年早些时候");
		}
		return new BucketDescriptor(false, 100, "date:older", "更早");
	}

	private static BucketDescriptor ComputeFileSizeBucket(long sizeBytes) {
		const long Kb = 1024L;
		const long Mb = 1024L * 1024L;
		const long Gb = 1024L * 1024L * 1024L;

		if (sizeBytes < 0) {
			return new BucketDescriptor(false, 0, "size:unknown", "未指定大小");
		}
		if (sizeBytes == 0) {
			return new BucketDescriptor(false, 100, "size:empty", "空 (0 B)");
		}
		if (sizeBytes < 16 * Kb) {
			return new BucketDescriptor(false, 200, "size:tiny", "微小 (< 16 KB)");
		}
		if (sizeBytes < 1 * Mb) {
			return new BucketDescriptor(false, 300, "size:small", "小 (16 KB - 1 MB)");
		}
		if (sizeBytes < 128 * Mb) {
			return new BucketDescriptor(false, 400, "size:medium", "中等 (1 MB - 128 MB)");
		}
		if (sizeBytes < 1 * Gb) {
			return new BucketDescriptor(false, 500, "size:large", "大 (128 MB - 1 GB)");
		}
		return new BucketDescriptor(false, 600, "size:huge", "巨大 (> 1 GB)");
	}

	private static BucketDescriptor ComputeDriveCapacityBucket(in FileEntry entry) {
		const long Gb = 1024L * 1024L * 1024L;
		const long Tb = 1024L * Gb;

		if (!entry.IsDriveOnline || entry.SizeBytes <= 0) {
			return new BucketDescriptor(false, 0, "dsize:offline", "离线或未知容量");
		}
		if (entry.SizeBytes < 256L * Gb) {
			return new BucketDescriptor(false, 100, "dsize:sub256g", "小于 256 GB");
		}
		if (entry.SizeBytes < 1L * Tb) {
			return new BucketDescriptor(false, 200, "dsize:256g_1t", "256 GB - 1 TB");
		}
		if (entry.SizeBytes < 4L * Tb) {
			return new BucketDescriptor(false, 300, "dsize:1t_4t", "1 TB - 4 TB");
		}
		return new BucketDescriptor(false, 400, "dsize:over4t", "大于 4 TB");
	}

	private static BucketDescriptor ComputeNameInitialBucket(string name) {
		if (string.IsNullOrWhiteSpace(name)) {
			return new BucketDescriptor(false, 900, "init:other", "其他");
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
			return new BucketDescriptor(false, 500, "init:cjk", "中文名称");
		}
		return new BucketDescriptor(false, 5, "init:sym", "符号与特殊前缀");
	}

	private static BucketDescriptor ComputeParentDirectoryBucket(string fullPath, string? searchRootPath) {
		if (Services.RecycleBinService.Instance.TryGetMetadata(fullPath, out Services.RecycleBinEntryMetadata rbMeta)) {
			string origDir = rbMeta.OriginalDirectory;
			if (string.IsNullOrEmpty(origDir)) {
				return new BucketDescriptor(false, 0, "dir:root", "根目录", Depth: 0, DirectoryPath: null);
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
				return new BucketDescriptor(false, 0, "dir:.", "当前目录", Depth: 0, DirectoryPath: rootDir);
			}
			string relKey = string.Join('/', relParentSegs).ToUpperInvariant();
			string relTitle = string.Join(" › ", relParentSegs);
			return new BucketDescriptor(false, 10, "dir:" + relKey, relTitle, Depth: Math.Min(relParentSegs.Length, 6), DirectoryPath: exactParentDir);
		}

		if (string.IsNullOrEmpty(exactParentDir)) {
			return new BucketDescriptor(false, 0, "dir:root", "根目录", Depth: 0, DirectoryPath: null);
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

	private static BucketDescriptor ComputeDriveTypeBucket(in FileEntry entry) => entry.DriveKind switch {
		DriveKind.Fixed or DriveKind.Ram => new BucketDescriptor(false, 100, "drv:fixed", "设备和驱动器"),
		DriveKind.Removable or DriveKind.CdRom => new BucketDescriptor(false, 200, "drv:removable", "可移动存储"),
		DriveKind.Network => new BucketDescriptor(false, 300, "drv:network", "网络位置"),
		_ => new BucketDescriptor(false, 400, "drv:other", "其他位置"),
	};
}
