using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace SimpleFileExplorer.Framework.FileSystem;

public enum ExplorerViewMode : byte {
	Details = 0,
	Thumbnails = 1,
	ThisPcContentBars = 2,
	ThisPcTiles = 3,
	Waterfall = 4,
}

public enum FileSortColumn : byte {
	Name = 0,
	ModifiedTime = 1,
	CreatedTime = 2,
	Type = 3,
	Size = 4,
	Extension = 5,
	ParentPath = 6,
	ImageDimensions = 7,
	MediaDuration = 8,
	FileVersion = 9,
	FileHash = 10,
	DriveFreeSpace = 11,
	PluginInfo = 12,
	DriveUsedSpace = 13,
	DriveUsedPercent = 14,
	DriveFileSystem = 15,
	DriveVolumeSerial = 16,
	DriveClusterSize = 17,
}

public enum FileSizeUnitMode : byte {
	KbCeiling = 0,
	Dynamic = 1,
	DynamicRounded = 2,
	BytesFormatted = 3,
	RawBytes = 4,
	FixedKb = 5,
	FixedMb = 6,
	FixedGb = 7,
	FixedTb = 8,
}

public enum SizeGraphicStyle : byte {
	None = 0,
	MagnitudeBlocks = 1,
	RelativeBar = 2,
}

public enum ColumnClickSortOrderMode : byte {
	SmartByColumn = 0,
	DescendingFirst = 1,
	AscendingFirst = 2,
}

public enum DetailsGridLinesMode : byte {
	None = 0,
	Vertical = 1,
	Horizontal = 2,
	Both = 3,
}

/// <summary>
/// 对数数量级小方块几何规格（对标并高分屏化 XYplorer 柱形阶梯方块）：
/// <see cref="FullBlockCount"/> 为完整实心格数（0..7），<see cref="TrailingPartialFillRatio"/> 为末尾空心框格内部填充比例（0 表示无尾格）。
/// </summary>
public readonly record struct MagnitudeBlockSpec(int FullBlockCount, double TrailingPartialFillRatio);

public readonly record struct FileSortOptions(
	FileSortColumn Column = FileSortColumn.Name,
	bool Ascending = true,
	bool FoldersFirst = true
) {
	public static FileSortOptions Default => new(FileSortColumn.Name, Ascending: true, FoldersFirst: true);
}

/// <summary>
/// 纯托管零分配自然数字文件名比较器（支持超大数字段且满足严格弱序，可直接用于 Span/Array.Sort）。
/// 例如："file2.txt" &lt; "file10.txt"，"v1.9" &lt; "v1.12"。
/// </summary>
public static class NaturalSortComparer {
	/// <summary>
	/// 计算首次点击未激活列头时的默认排序方向（<c>true</c> = 升序，<c>false</c> = 降序）。
	/// 智能模式下：大小、修改/创建日期、图像尺寸、媒体时长、剩余空间默认先降序；名称、类型、扩展名等文本列默认先升序。
	/// </summary>
	public static bool GetInitialSortAscending(FileSortColumn column, ColumnClickSortOrderMode mode) => mode switch {
		ColumnClickSortOrderMode.DescendingFirst => false,
		ColumnClickSortOrderMode.AscendingFirst => true,
		_ => column switch {
			FileSortColumn.Size
			or FileSortColumn.ModifiedTime
			or FileSortColumn.CreatedTime
			or FileSortColumn.ImageDimensions
			or FileSortColumn.MediaDuration
			or FileSortColumn.DriveFreeSpace
			or FileSortColumn.DriveUsedSpace
			or FileSortColumn.DriveUsedPercent
			or FileSortColumn.DriveClusterSize => false,
			_ => true,
		},
	};

	public static int CompareNatural(ReadOnlySpan<char> a, ReadOnlySpan<char> b) {
		int ia = 0;
		int ib = 0;
		int leadingZeroTieBreaker = 0;

		while (ia < a.Length && ib < b.Length) {
			char ca = a[ia];
			char cb = b[ib];

			if (char.IsAsciiDigit(ca) && char.IsAsciiDigit(cb)) {
				int za = ia;
				while (ia < a.Length && a[ia] == '0') {
					ia++;
				}
				int leadingZerosA = ia - za;
				int startDigitsA = ia;
				while (ia < a.Length && char.IsAsciiDigit(a[ia])) {
					ia++;
				}
				int sigLenA = ia - startDigitsA;

				int zb = ib;
				while (ib < b.Length && b[ib] == '0') {
					ib++;
				}
				int leadingZerosB = ib - zb;
				int startDigitsB = ib;
				while (ib < b.Length && char.IsAsciiDigit(b[ib])) {
					ib++;
				}
				int sigLenB = ib - startDigitsB;

				if (sigLenA != sigLenB) {
					return sigLenA.CompareTo(sigLenB);
				}

				for (int k = 0; k < sigLenA; k++) {
					char da = a[startDigitsA + k];
					char db = b[startDigitsB + k];
					if (da != db) {
						return da.CompareTo(db);
					}
				}

				if (leadingZeroTieBreaker == 0 && leadingZerosA != leadingZerosB) {
					// 与 Windows StrCmpLogicalW 一致：数值相同时前导零更多者排前面（如 "01" < "1"）
					leadingZeroTieBreaker = leadingZerosB.CompareTo(leadingZerosA);
				}
				continue;
			}

			uint keyA = GetNonDigitSortKey(ca);
			uint keyB = GetNonDigitSortKey(cb);
			if (keyA != keyB) {
				return keyA.CompareTo(keyB);
			}

			ia++;
			ib++;
		}

		if (ia < a.Length) {
			return 1;
		}
		if (ib < b.Length) {
			return -1;
		}

		if (leadingZeroTieBreaker != 0) {
			return leadingZeroTieBreaker;
		}

		return a.SequenceCompareTo(b);
	}

	/// <summary>
	/// 对齐 Windows 资源管理器（StrCmpLogicalW）的字符分类顺序：
	/// 0 = 空白与标点/符号（如 _ . - ! # [ ] ~ 等，统一排在最前） &lt; 1 = 数字（0..9） &lt; 2 = ASCII 字母（A..Z） &lt; 3 = 其他语言字母/汉字。
	/// 单调无符号键值保证严格弱序与零分配 O(1) 比较。
	/// </summary>
	private static uint GetNonDigitSortKey(char c) {
		if (char.IsAsciiDigit(c)) {
			return (1U << 16) | c;
		}
		if (char.IsAsciiLetter(c)) {
			return (2U << 16) | char.ToUpperInvariant(c);
		}
		if (char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsSymbol(c)) {
			return c;
		}
		return (3U << 16) | char.ToUpperInvariant(c);
	}
}

public sealed class FileEntryComparer : IComparer<FileEntry> {
	private readonly FileSortOptions options;
	private readonly Func<FileEntry, string>? typeDescriptionResolver;
	private readonly Func<FileEntry, long>? effectiveSizeResolver;
	private readonly Func<FileEntry, long>? numericMetadataResolver;
	private readonly Func<FileEntry, string?>? textMetadataResolver;
	private readonly string? branchTreeRootPath;
	private readonly bool assumeSameParentBranchGroup;

	public FileSortOptions Options => options;

	public FileEntryComparer(
		FileSortOptions options,
		Func<FileEntry, string>? typeDescriptionResolver = null,
		Func<FileEntry, long>? effectiveSizeResolver = null,
		Func<FileEntry, long>? numericMetadataResolver = null,
		Func<FileEntry, string?>? textMetadataResolver = null,
		string? branchTreeRootPath = null
	) : this(
		options,
		typeDescriptionResolver,
		effectiveSizeResolver,
		numericMetadataResolver,
		textMetadataResolver,
		branchTreeRootPath,
		assumeSameParentBranchGroup: false
	) {
	}

	private FileEntryComparer(
		FileSortOptions options,
		Func<FileEntry, string>? typeDescriptionResolver,
		Func<FileEntry, long>? effectiveSizeResolver,
		Func<FileEntry, long>? numericMetadataResolver,
		Func<FileEntry, string?>? textMetadataResolver,
		string? branchTreeRootPath,
		bool assumeSameParentBranchGroup
	) {
		this.options = options;
		this.typeDescriptionResolver = typeDescriptionResolver;
		this.effectiveSizeResolver = effectiveSizeResolver;
		this.numericMetadataResolver = numericMetadataResolver;
		this.textMetadataResolver = textMetadataResolver;
		this.branchTreeRootPath = branchTreeRootPath;
		this.assumeSameParentBranchGroup = assumeSameParentBranchGroup;
	}

	/// <summary>
	/// 当条目已按 <see cref="FileGroupBy.ParentDirectory"/> 分入同一父目录桶内时，
	/// 省去每次比较的父路径拆段与 <see cref="Path.GetDirectoryName(string?)"/> 分配，直接走等价叶节点比较快路。
	/// </summary>
	public FileEntryComparer CreateSameParentGroupFastComparer() {
		if (options.Column != FileSortColumn.ParentPath) {
			return this;
		}
		if (!string.IsNullOrEmpty(branchTreeRootPath)) {
			return new FileEntryComparer(
				options,
				typeDescriptionResolver,
				effectiveSizeResolver,
				numericMetadataResolver,
				textMetadataResolver,
				branchTreeRootPath,
				assumeSameParentBranchGroup: true
			);
		}
		return new FileEntryComparer(
			options with { Column = FileSortColumn.Name },
			typeDescriptionResolver,
			effectiveSizeResolver,
			numericMetadataResolver,
			textMetadataResolver: null,
			branchTreeRootPath: null,
			assumeSameParentBranchGroup: false
		);
	}

	public int Compare(FileEntry x, FileEntry y) {
		if (assumeSameParentBranchGroup) {
			if (x.IsDirectoryLike != y.IsDirectoryLike) {
				return x.IsDirectoryLike ? 1 : -1;
			}
			int leafCmp = NaturalSortComparer.CompareNatural(x.Name.AsSpan(), y.Name.AsSpan());
			if (leafCmp != 0) {
				return options.Ascending ? leafCmp : -leafCmp;
			}
			int fullCmp = string.Compare(x.FullPath, y.FullPath, StringComparison.OrdinalIgnoreCase);
			return options.Ascending ? fullCmp : -fullCmp;
		}

		if (!string.IsNullOrEmpty(branchTreeRootPath) && options.Column == FileSortColumn.ParentPath) {
			return BranchPathHelper.CompareBranchTreeOrder(in x, in y, branchTreeRootPath, options.Ascending);
		}

		if (options.FoldersFirst && x.Kind != y.Kind) {
			// 无论升序降序，驱动器与文件夹始终排在普通文件之前
			return ((int)x.Kind).CompareTo((int)y.Kind);
		}

		// 按“大小”排序且对比两个文件夹时：已算出大小的文件夹始终排在未计算（< 0）文件夹之前
		if (options.Column == FileSortColumn.Size && x.Kind == FileEntryKind.Directory && y.Kind == FileEntryKind.Directory) {
			long sx = ResolveSize(in x);
			long sy = ResolveSize(in y);
			bool xKnown = sx >= 0;
			bool yKnown = sy >= 0;
			if (xKnown != yKnown) {
				return xKnown ? -1 : 1;
			}
			if (!xKnown) {
				int nameOrder = NaturalSortComparer.CompareNatural(x.Name.AsSpan(), y.Name.AsSpan());
				return options.Ascending ? nameOrder : -nameOrder;
			}
		}

		// 按扩展动态列排序时：已有元数据值的项目始终排在空值项目之前
		if (options.Column is FileSortColumn.ImageDimensions or FileSortColumn.MediaDuration && numericMetadataResolver is not null) {
			long mx = numericMetadataResolver(x);
			long my = numericMetadataResolver(y);
			bool xHas = mx > 0;
			bool yHas = my > 0;
			if (xHas != yHas) {
				return xHas ? -1 : 1;
			}
			if (!xHas) {
				int fallbackName = NaturalSortComparer.CompareNatural(x.Name.AsSpan(), y.Name.AsSpan());
				return options.Ascending ? fallbackName : -fallbackName;
			}
			int cmpNum = mx.CompareTo(my);
			if (cmpNum != 0) {
				return options.Ascending ? cmpNum : -cmpNum;
			}
		} else if (options.Column is FileSortColumn.FileVersion or FileSortColumn.FileHash && textMetadataResolver is not null) {
			string sx = textMetadataResolver(x) ?? string.Empty;
			string sy = textMetadataResolver(y) ?? string.Empty;
			bool xHas = sx.Length > 0;
			bool yHas = sy.Length > 0;
			if (xHas != yHas) {
				return xHas ? -1 : 1;
			}
			if (!xHas) {
				int fallbackName = ComparePrimaryIdentity(in x, in y);
				return options.Ascending ? fallbackName : -fallbackName;
			}
			int cmpTxt = NaturalSortComparer.CompareNatural(sx.AsSpan(), sy.AsSpan());
			if (cmpTxt != 0) {
				return options.Ascending ? cmpTxt : -cmpTxt;
			}
		}

		int raw = options.Column switch {
			FileSortColumn.Name => ComparePrimaryIdentity(in x, in y),
			FileSortColumn.ModifiedTime => x.ModifiedTime.CompareTo(y.ModifiedTime),
			FileSortColumn.CreatedTime => x.CreatedTime.CompareTo(y.CreatedTime),
			FileSortColumn.Size => ResolveSize(in x).CompareTo(ResolveSize(in y)),
			FileSortColumn.DriveFreeSpace => x.DriveFreeBytes.CompareTo(y.DriveFreeBytes),
			FileSortColumn.DriveUsedSpace => x.DriveUsedBytes.CompareTo(y.DriveUsedBytes),
			FileSortColumn.DriveUsedPercent => x.DriveUsedRatio.CompareTo(y.DriveUsedRatio),
			FileSortColumn.DriveFileSystem => NaturalSortComparer.CompareNatural(x.DriveFormat.AsSpan(), y.DriveFormat.AsSpan()),
			FileSortColumn.DriveVolumeSerial => string.Compare(x.DriveVolumeSerial, y.DriveVolumeSerial, StringComparison.OrdinalIgnoreCase),
			FileSortColumn.DriveClusterSize => x.DriveClusterSizeBytes.CompareTo(y.DriveClusterSizeBytes),
			FileSortColumn.Extension => NaturalSortComparer.CompareNatural(x.Extension.AsSpan(), y.Extension.AsSpan()),
			FileSortColumn.Type => CompareType(x, y),
			FileSortColumn.ParentPath => CompareParentPath(in x, in y),
			_ => ComparePrimaryIdentity(in x, in y),
		};

		if (raw == 0 && options.Column != FileSortColumn.Name) {
			raw = ComparePrimaryIdentity(in x, in y);
		}

		if (raw == 0) {
			raw = string.Compare(x.FullPath, y.FullPath, StringComparison.OrdinalIgnoreCase);
		}

		return options.Ascending ? raw : -raw;
	}

	/// <summary>
	/// 主标识比较：对于“此电脑”中的驱动器条目，统一按盘符根路径（C:\ -&gt; D:\ -&gt; E:\ -&gt; F:\ -&gt; Z:\）自然排序，
	/// 避免被卷标首字母（如 HDD1 排在 Windows 11 C: 前面）打乱盘符顺序；普通文件与文件夹按显示名称自然排序。
	/// </summary>
	private static int ComparePrimaryIdentity(in FileEntry x, in FileEntry y) {
		if (x.Kind == FileEntryKind.Drive && y.Kind == FileEntryKind.Drive
			&& x.DriveKind != DriveKind.PortableDevice && y.DriveKind != DriveKind.PortableDevice) {
			int byRoot = NaturalSortComparer.CompareNatural(x.FullPath.AsSpan(), y.FullPath.AsSpan());
			if (byRoot != 0) {
				return byRoot;
			}
		}
		return NaturalSortComparer.CompareNatural(x.Name.AsSpan(), y.Name.AsSpan());
	}

	private int CompareParentPath(in FileEntry x, in FileEntry y) {
		if (textMetadataResolver is not null) {
			string px = textMetadataResolver(x) ?? string.Empty;
			string py = textMetadataResolver(y) ?? string.Empty;
			return NaturalSortComparer.CompareNatural(px.AsSpan(), py.AsSpan());
		}
		return NaturalSortComparer.CompareNatural(
			Path.GetDirectoryName(x.FullPath.AsSpan()),
			Path.GetDirectoryName(y.FullPath.AsSpan())
		);
	}

	private long ResolveSize(in FileEntry entry) {
		if (effectiveSizeResolver is not null) {
			return effectiveSizeResolver(entry);
		}
		return entry.SizeBytes;
	}

	private int CompareType(FileEntry x, FileEntry y) {
		if (x.Kind == FileEntryKind.Drive && y.Kind == FileEntryKind.Drive) {
			int byFs = NaturalSortComparer.CompareNatural(x.DriveFormat.AsSpan(), y.DriveFormat.AsSpan());
			if (byFs != 0) {
				return byFs;
			}
			int byDriveKind = x.DriveKind.CompareTo(y.DriveKind);
			if (byDriveKind != 0) {
				return byDriveKind;
			}
		}
		if (typeDescriptionResolver is not null) {
			string tx = typeDescriptionResolver(x);
			string ty = typeDescriptionResolver(y);
			return NaturalSortComparer.CompareNatural(tx.AsSpan(), ty.AsSpan());
		}
		return NaturalSortComparer.CompareNatural(x.Extension.AsSpan(), y.Extension.AsSpan());
	}
}

public static class FileFormatHelper {
	private static readonly string[] SizeUnits = ["B", "KB", "MB", "GB", "TB", "PB"];

	public static string FormatSize(long bytes) {
		if (bytes < 0) {
			return string.Empty;
		}
		if (bytes == 0) {
			return "0 B";
		}
		if (bytes < 1024) {
			return $"{bytes} B";
		}

		double val = bytes;
		int unitIndex = 0;
		while (val >= 1024.0 && unitIndex < SizeUnits.Length - 1) {
			val /= 1024.0;
			unitIndex++;
		}

		return val >= 100.0
			? $"{val:F0} {SizeUnits[unitIndex]}"
			: val >= 10.0
				? $"{val:F1} {SizeUnits[unitIndex]}"
				: $"{val:F2} {SizeUnits[unitIndex]}";
	}

	public static string FormatDateTime(DateTime dateTime) {
		if (dateTime == default || dateTime.Year <= 1601) {
			return string.Empty;
		}
		return dateTime.ToString("yyyy/MM/dd HH:mm:ss");
	}

	/// <summary>
	/// 统一格式化毫秒耗时：≥ 1,000 ms 或整数模式下自动使用千分位逗号（如 <c>18,715 ms</c>）。
	/// </summary>
	public static string FormatDurationMs(double milliseconds, bool preserveSmallDecimals = false) {
		double safe = double.IsNaN(milliseconds) || double.IsInfinity(milliseconds) || milliseconds < 0.0
			? 0.0
			: milliseconds;
		if (safe >= 1000.0 || !preserveSmallDecimals) {
			return $"{safe.ToString("N0", CultureInfo.InvariantCulture)} ms";
		}
		if (safe < 10.0) {
			return $"{safe.ToString("F2", CultureInfo.InvariantCulture)} ms";
		}
		return $"{safe.ToString("F1", CultureInfo.InvariantCulture)} ms";
	}

	public static string FormatSizeByMode(long bytes, FileSizeUnitMode mode) {
		if (bytes < 0) {
			return string.Empty;
		}

		switch (mode) {
			case FileSizeUnitMode.KbCeiling: {
				if (bytes == 0) {
					return "0 KB";
				}
				long kb = (bytes + 1023L) / 1024L;
				return $"{kb.ToString("N0", CultureInfo.InvariantCulture)} KB";
			}

			case FileSizeUnitMode.Dynamic:
				return FormatSize(bytes);

			case FileSizeUnitMode.DynamicRounded: {
				if (bytes == 0) {
					return "0 B";
				}
				if (bytes < 1024) {
					return $"{bytes} B";
				}
				double val = bytes;
				int unitIndex = 0;
				while (val >= 1024.0 && unitIndex < SizeUnits.Length - 1) {
					val /= 1024.0;
					unitIndex++;
				}
				long rounded = (long)Math.Round(val, MidpointRounding.AwayFromZero);
				return $"{rounded.ToString("N0", CultureInfo.InvariantCulture)} {SizeUnits[unitIndex]}";
			}

			case FileSizeUnitMode.BytesFormatted:
				return $"{bytes.ToString("N0", CultureInfo.InvariantCulture)} B";

			case FileSizeUnitMode.RawBytes:
				return bytes.ToString(CultureInfo.InvariantCulture);

			case FileSizeUnitMode.FixedKb:
				return FormatFixedUnit(bytes / 1024.0, "KB");

			case FileSizeUnitMode.FixedMb:
				return FormatFixedUnit(bytes / (1024.0 * 1024.0), "MB");

			case FileSizeUnitMode.FixedGb:
				return FormatFixedUnit(bytes / (1024.0 * 1024.0 * 1024.0), "GB");

			case FileSizeUnitMode.FixedTb:
				return FormatFixedUnit(bytes / (1024.0 * 1024.0 * 1024.0 * 1024.0), "TB");

			default:
				return FormatSize(bytes);
		}
	}

	private static string FormatFixedUnit(double valueInUnit, string suffix) {
		if (valueInUnit <= 0.0) {
			return $"0 {suffix}";
		}
		if (valueInUnit >= 100.0) {
			return $"{Math.Round(valueInUnit).ToString("N0", CultureInfo.InvariantCulture)} {suffix}";
		}
		if (valueInUnit >= 10.0) {
			return $"{valueInUnit.ToString("F1", CultureInfo.InvariantCulture)} {suffix}";
		}
		return $"{valueInUnit.ToString("F2", CultureInfo.InvariantCulture)} {suffix}";
	}

	/// <summary>
	/// 计算二进制数量级阶梯小方块规格（对标并高分屏化 XYplorer 大小柱形块，按 2^10 = 1024 倍进位，最多 5 格）：
	/// - 0 B：0 格（空文件/空目录一眼辨识）；
	/// - 1..1023 B（&lt; 1 KB）：0 实心格 + 1 空心框部分填充格（即便单位设为 KB 向上取整显示 1 KB，也能一眼看出不足 1 KB）；
	/// - 1 KB .. &lt; 1 MB（KB 级）：1 实心格 + 1 对数比例填充框格；
	/// - 1 MB .. &lt; 1 GB（MB 级）：2 实心格 + 1 对数比例填充框格；
	/// - 1 GB .. &lt; 1 TB（GB 级）：3 实心格 + 1 对数比例填充框格；
	/// - 1 TB .. &lt; 1 PB（TB 级）：4 实心格 + 1 对数比例填充框格；
	/// - &gt;= 1 PB：5 实心格满格。
	/// </summary>
	public static MagnitudeBlockSpec ComputeMagnitudeBlockSpec(long bytes) {
		if (bytes <= 0) {
			return new MagnitudeBlockSpec(0, 0.0);
		}

		const int maxBlocks = 5;
		if (bytes < 1024L) {
			double subKbRatio = Math.Log2(Math.Max(2L, bytes)) / 10.0;
			return new MagnitudeBlockSpec(0, Math.Clamp(subKbRatio, 0.16, 0.94));
		}

		double tierValue = Math.Log2(bytes) / 10.0;
		int fullBlocks = (int)Math.Floor(tierValue);
		if (fullBlocks >= maxBlocks) {
			return new MagnitudeBlockSpec(maxBlocks, 0.0);
		}

		double frac = tierValue - fullBlocks;
		return new MagnitudeBlockSpec(fullBlocks, Math.Clamp(frac, 0.14, 0.96));
	}
}
