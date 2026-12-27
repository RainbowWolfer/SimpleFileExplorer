using System;
using System.IO;

namespace SimpleFileExplorer.Framework.FileSystem;

/// <summary>
/// 展开视图（Branch View）统一相对路径、层级深度与树状深度优先排序辅助器。
/// 同时支持本地文件系统路径与 <c>archive://</c> 压缩包虚拟路径。
/// </summary>
public static class BranchPathHelper {
	public static string[] ExtractRelativeSegments(string? fullPath, string? rootPath) {
		if (string.IsNullOrWhiteSpace(fullPath)) {
			return [];
		}

		string relative = ExtractRelativePathText(fullPath, rootPath);
		if (relative.Length == 0) {
			return [];
		}

		return relative.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
	}

	public static int ComputeRelativeDepth(string? fullPath, string? rootPath) {
		if (string.IsNullOrWhiteSpace(fullPath)) {
			return 0;
		}

		ReadOnlySpan<char> relSpan;
		if (!IsArchiveLike(fullPath) && !IsArchiveLike(rootPath)) {
			relSpan = ExtractRelativeLocalSpan(fullPath.AsSpan(), rootPath.AsSpan());
		} else {
			relSpan = ExtractRelativePathText(fullPath, rootPath).AsSpan();
		}

		int segmentCount = CountSegments(relSpan);
		return Math.Max(0, segmentCount - 1);
	}

	public static string FormatRelativeParent(string? fullPath, string? rootPath, string separator = "\\") {
		string[] segments = ExtractRelativeSegments(fullPath, rootPath);
		if (segments.Length <= 1) {
			return string.Empty;
		}
		return string.Join(separator, segments, 0, segments.Length - 1);
	}

	public static string[] ExtractRelativeParentSegments(string? fullPath, string? rootPath) {
		string[] segments = ExtractRelativeSegments(fullPath, rootPath);
		if (segments.Length <= 1) {
			return [];
		}
		string[] parent = new string[segments.Length - 1];
		Array.Copy(segments, 0, parent, 0, parent.Length);
		return parent;
	}

	private static string ExtractRelativePathText(string fullPath, string? rootPath) {
		if (ExplorerLocation.TryParseArchiveVirtualPath(fullPath, out string entryArchive, out string entryInner)) {
			if (!string.IsNullOrWhiteSpace(rootPath)) {
				if (ExplorerLocation.TryParseArchiveVirtualPath(rootPath, out string rootArchive, out string rootInner)) {
					if (string.Equals(entryArchive, rootArchive, StringComparison.OrdinalIgnoreCase)) {
						if (rootInner.Length == 0) {
							return entryInner;
						}
						if (string.Equals(entryInner, rootInner, StringComparison.OrdinalIgnoreCase)) {
							return string.Empty;
						}
						string innerPrefix = rootInner + "/";
						if (entryInner.StartsWith(innerPrefix, StringComparison.OrdinalIgnoreCase)) {
							return entryInner[innerPrefix.Length..];
						}
					}
					return entryInner;
				}

				// 展开视图根为本地目录，条目位于该目录下的压缩包内（如 F:\root\sub\pack.zip!/a/b.txt）
				string archiveRel = StripLocalRootPrefix(entryArchive, rootPath);
				if (entryInner.Length == 0) {
					return archiveRel;
				}
				return archiveRel.Length == 0 ? entryInner : $"{archiveRel}/{entryInner}";
			}
			return entryInner;
		}

		return StripLocalRootPrefix(fullPath, rootPath);
	}

	private static string StripLocalRootPrefix(string fullPath, string? rootPath) {
		string cleanFull = fullPath.Trim();
		if (string.IsNullOrWhiteSpace(rootPath)) {
			return cleanFull.Trim('\\', '/');
		}

		string cleanRoot = rootPath.Trim().TrimEnd('\\', '/');
		if (cleanRoot.Length == 0) {
			return cleanFull.Trim('\\', '/');
		}

		if (string.Equals(cleanFull.TrimEnd('\\', '/'), cleanRoot, StringComparison.OrdinalIgnoreCase)) {
			return string.Empty;
		}

		if (cleanFull.Length > cleanRoot.Length
			&& cleanFull.StartsWith(cleanRoot, StringComparison.OrdinalIgnoreCase)
			&& cleanFull[cleanRoot.Length] is '\\' or '/') {
			return cleanFull[(cleanRoot.Length + 1)..].Trim('\\', '/');
		}

		return Path.GetFileName(cleanFull);
	}

	/// <summary>
	/// 深度优先树状顺序比较（对齐 XYplorer Branch View）：
	/// 1. 祖先文件夹始终排在自身子孙之前；
	/// 2. 同一父目录下直属文件始终排在子文件夹分支之前，避免文件与下一个子目录内容混淆；
	/// 3. 同层同类型按自然序比较（支持正反序）；
	/// 4. 本地路径走 100% 零堆分配 ReadOnlySpan&lt;char&gt; 段游标快路，支撑数十万项极速排序。
	/// </summary>
	public static int CompareBranchTreeOrder(in FileEntry x, in FileEntry y, string? rootPath, bool ascending) {
		ReadOnlySpan<char> relX;
		ReadOnlySpan<char> relY;

		if (!IsArchiveLike(x.FullPath) && !IsArchiveLike(y.FullPath) && !IsArchiveLike(rootPath)) {
			ReadOnlySpan<char> rootSpan = rootPath.AsSpan();
			relX = ExtractRelativeLocalSpan(x.FullPath.AsSpan(), rootSpan);
			relY = ExtractRelativeLocalSpan(y.FullPath.AsSpan(), rootSpan);
		} else {
			relX = ExtractRelativePathText(x.FullPath, rootPath).AsSpan();
			relY = ExtractRelativePathText(y.FullPath, rootPath).AsSpan();
		}

		int cursorX = 0;
		int cursorY = 0;

		while (true) {
			bool hasX = TryReadNextSegment(relX, ref cursorX, out ReadOnlySpan<char> segX, out bool hasMoreX);
			bool hasY = TryReadNextSegment(relY, ref cursorY, out ReadOnlySpan<char> segY, out bool hasMoreY);

			if (!hasX || !hasY) {
				if (hasX != hasY) {
					return hasX ? 1 : -1;
				}
				break;
			}

			int cmp = NaturalSortComparer.CompareNatural(segX, segY);
			if (cmp != 0) {
				bool xIsBranch = hasMoreX || x.IsDirectoryLike;
				bool yIsBranch = hasMoreY || y.IsDirectoryLike;
				if (xIsBranch != yIsBranch) {
					return xIsBranch ? 1 : -1;
				}
				return ascending ? cmp : -cmp;
			}
		}

		int byFull = string.Compare(x.FullPath, y.FullPath, StringComparison.OrdinalIgnoreCase);
		return ascending ? byFull : -byFull;
	}

	private static bool IsArchiveLike(string? path) {
		return !string.IsNullOrEmpty(path) && path.Contains("!/", StringComparison.Ordinal);
	}

	private static ReadOnlySpan<char> ExtractRelativeLocalSpan(ReadOnlySpan<char> fullPath, ReadOnlySpan<char> rootPath) {
		ReadOnlySpan<char> cleanFull = fullPath.Trim();
		ReadOnlySpan<char> cleanRoot = rootPath.Trim().TrimEnd(['\\', '/']);
		if (cleanRoot.IsEmpty) {
			return cleanFull.Trim(['\\', '/']);
		}

		ReadOnlySpan<char> trimmedFull = cleanFull.TrimEnd(['\\', '/']);
		if (trimmedFull.Equals(cleanRoot, StringComparison.OrdinalIgnoreCase)) {
			return ReadOnlySpan<char>.Empty;
		}

		if (cleanFull.Length > cleanRoot.Length
			&& cleanFull.StartsWith(cleanRoot, StringComparison.OrdinalIgnoreCase)
			&& (cleanFull[cleanRoot.Length] == '\\' || cleanFull[cleanRoot.Length] == '/')) {
			return cleanFull[(cleanRoot.Length + 1)..].Trim(['\\', '/']);
		}

		return Path.GetFileName(cleanFull);
	}

	private static int CountSegments(ReadOnlySpan<char> span) {
		int cursor = 0;
		int count = 0;
		while (TryReadNextSegment(span, ref cursor, out _, out _)) {
			count++;
		}
		return count;
	}

	private static bool TryReadNextSegment(
		ReadOnlySpan<char> span,
		ref int cursor,
		out ReadOnlySpan<char> segment,
		out bool hasMore
	) {
		int len = span.Length;
		while (cursor < len && (span[cursor] == '\\' || span[cursor] == '/')) {
			cursor++;
		}

		if (cursor >= len) {
			segment = ReadOnlySpan<char>.Empty;
			hasMore = false;
			return false;
		}

		int start = cursor;
		while (cursor < len && span[cursor] != '\\' && span[cursor] != '/') {
			cursor++;
		}

		segment = span[start..cursor];

		int peek = cursor;
		while (peek < len && (span[peek] == '\\' || span[peek] == '/')) {
			peek++;
		}
		hasMore = peek < len;
		cursor = peek;
		return true;
	}
}
