using System;
using System.Collections.Generic;
using System.IO;

namespace SimpleFileExplorer.Framework.FileSystem;

public enum FileSortColumn : byte {
	Name = 0,
	ModifiedTime = 1,
	CreatedTime = 2,
	Type = 3,
	Size = 4,
	Extension = 5,
	ParentPath = 6,
}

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

			char ua = char.ToUpperInvariant(ca);
			char ub = char.ToUpperInvariant(cb);
			if (ua != ub) {
				return ua.CompareTo(ub);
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
}

public sealed class FileEntryComparer : IComparer<FileEntry> {
	private readonly FileSortOptions options;
	private readonly Func<FileEntry, string>? typeDescriptionResolver;

	public FileEntryComparer(FileSortOptions options, Func<FileEntry, string>? typeDescriptionResolver = null) {
		this.options = options;
		this.typeDescriptionResolver = typeDescriptionResolver;
	}

	public int Compare(FileEntry x, FileEntry y) {
		if (options.FoldersFirst && x.Kind != y.Kind) {
			// 无论升序降序，驱动器与文件夹始终排在普通文件之前
			return ((int)x.Kind).CompareTo((int)y.Kind);
		}

		int raw = options.Column switch {
			FileSortColumn.Name => NaturalSortComparer.CompareNatural(x.Name.AsSpan(), y.Name.AsSpan()),
			FileSortColumn.ModifiedTime => x.ModifiedTime.CompareTo(y.ModifiedTime),
			FileSortColumn.CreatedTime => x.CreatedTime.CompareTo(y.CreatedTime),
			FileSortColumn.Size => x.SizeBytes.CompareTo(y.SizeBytes),
			FileSortColumn.Extension => NaturalSortComparer.CompareNatural(x.Extension.AsSpan(), y.Extension.AsSpan()),
			FileSortColumn.Type => CompareType(x, y),
			FileSortColumn.ParentPath => NaturalSortComparer.CompareNatural(
				Path.GetDirectoryName(x.FullPath.AsSpan()),
				Path.GetDirectoryName(y.FullPath.AsSpan())
			),
			_ => NaturalSortComparer.CompareNatural(x.Name.AsSpan(), y.Name.AsSpan()),
		};

		if (raw == 0 && options.Column != FileSortColumn.Name) {
			raw = NaturalSortComparer.CompareNatural(x.Name.AsSpan(), y.Name.AsSpan());
		}

		if (raw == 0) {
			raw = string.Compare(x.FullPath, y.FullPath, StringComparison.OrdinalIgnoreCase);
		}

		return options.Ascending ? raw : -raw;
	}

	private int CompareType(FileEntry x, FileEntry y) {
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
}
