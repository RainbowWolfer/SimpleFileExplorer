using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.FileSystem;

/// <summary>
/// 面向百万级展开视图（Branch View）的高性能多核排序引擎：
/// 1. <see cref="SortBranchTreeInPlace"/>：按父目录建树（O(N) + 上一条目目录缓存 + Span 无分配查找）→ 多核并行排序各目录局部子项 → 迭代 DFS 展平，严格等价于 <see cref="BranchPathHelper.CompareBranchTreeOrder"/>；
/// 2. <see cref="ParallelSortInPlace{T}"/>：深度受限多核并行归并排序，加速百万级平铺排序（大小 / 名称 / 日期 / 类型）并支持即时取消。
/// </summary>
public static class BranchTreeSorter {
	private const int ParallelFlatSortThreshold = 8192;
	private const int SequentialMergeLeafSize = 4096;

	private sealed class TreeNode(string name) {
		public string Name { get; } = name;

		public int FolderEntryIndex { get; set; } = -1;

		public List<int>? ExtraFolderIndices { get; set; }

		public List<int>? DirectFileIndices { get; set; }

		public Dictionary<string, TreeNode>? Children { get; set; }

		public TreeNode[]? SortedChildren { get; set; }

		public TreeNode GetOrCreateChild(ReadOnlySpan<char> segment, out bool created) {
			Children ??= new Dictionary<string, TreeNode>(StringComparer.OrdinalIgnoreCase);
			Dictionary<string, TreeNode>.AlternateLookup<ReadOnlySpan<char>> lookup = Children.GetAlternateLookup<ReadOnlySpan<char>>();
			if (lookup.TryGetValue(segment, out TreeNode? existing)) {
				created = false;
				return existing;
			}
			string segString = new(segment);
			TreeNode next = new(segString);
			Children[segString] = next;
			created = true;
			return next;
		}
	}

	public static bool SortBranchTreeInPlace(
		FileEntry[] entries,
		string? rootPath,
		bool ascending,
		CancellationToken cancellationToken = default
	) {
		if (entries is null || entries.Length <= 1) {
			return !cancellationToken.IsCancellationRequested;
		}

		int total = entries.Length;
		TreeNode root = new(string.Empty);
		List<TreeNode> allNodes = new(Math.Clamp(total / 8, 16, 131072)) { root };

		bool rootIsArchive = !string.IsNullOrEmpty(rootPath) && rootPath.Contains("!/", StringComparison.Ordinal);
		ReadOnlySpan<char> cleanRoot = rootIsArchive || string.IsNullOrWhiteSpace(rootPath)
			? ReadOnlySpan<char>.Empty
			: rootPath.AsSpan().Trim().TrimEnd(['\\', '/']);

		// 连续同父目录缓存：目录扫描通常按文件夹局部聚集，可令绝大多数文件 O(1) 零分配命中父节点
		string? lastParentSource = null;
		int lastParentStart = 0;
		int lastParentLength = -1;
		TreeNode lastParentNode = root;

		for (int i = 0; i < total; i++) {
			if ((i & 4095) == 0) {
				if (cancellationToken.IsCancellationRequested) {
					return false;
				}
			}

			ref readonly FileEntry entry = ref entries[i];
			string fullPath = entry.FullPath;
			bool isDir = entry.IsDirectoryLike;
			bool isArchiveEntry = !string.IsNullOrEmpty(fullPath) && fullPath.Contains("!/", StringComparison.Ordinal);

			if (!rootIsArchive && !isArchiveEntry) {
				ReadOnlySpan<char> relSpan = ExtractRelativeLocalSlice(fullPath.AsSpan(), cleanRoot, out int relStartInFull);
				int lastSepInRel = relSpan.LastIndexOfAny('\\', '/');

				TreeNode parentNode;
				ReadOnlySpan<char> leafSpan;
				if (lastSepInRel < 0) {
					parentNode = root;
					leafSpan = relSpan;
				} else {
					ReadOnlySpan<char> parentSpan = relSpan[..lastSepInRel].TrimEnd(['\\', '/']);
					leafSpan = relSpan[(lastSepInRel + 1)..].TrimStart(['\\', '/']);

					if (lastParentSource is not null
						&& lastParentLength == parentSpan.Length
						&& lastParentSource.AsSpan(lastParentStart, lastParentLength).Equals(parentSpan, StringComparison.OrdinalIgnoreCase)) {
						parentNode = lastParentNode;
					} else {
						parentNode = WalkOrCreatePath(root, parentSpan, allNodes);
						lastParentSource = fullPath;
						lastParentStart = relStartInFull;
						lastParentLength = parentSpan.Length;
						lastParentNode = parentNode;
					}
				}

				if (isDir) {
					if (leafSpan.IsEmpty) {
						AttachFolderIndex(parentNode, i);
					} else {
						TreeNode dirNode = parentNode.GetOrCreateChild(leafSpan, out bool created);
						if (created) {
							allNodes.Add(dirNode);
						}
						AttachFolderIndex(dirNode, i);
					}
				} else {
					parentNode.DirectFileIndices ??= [];
					parentNode.DirectFileIndices.Add(i);
				}
			} else {
				string[] segments = BranchPathHelper.ExtractRelativeSegments(fullPath, rootPath);
				if (segments.Length == 0) {
					if (isDir) {
						AttachFolderIndex(root, i);
					} else {
						root.DirectFileIndices ??= [];
						root.DirectFileIndices.Add(i);
					}
					continue;
				}

				TreeNode parentNode = root;
				for (int s = 0; s < segments.Length - 1; s++) {
					TreeNode child = parentNode.GetOrCreateChild(segments[s].AsSpan(), out bool created);
					if (created) {
						allNodes.Add(child);
					}
					parentNode = child;
				}

				if (isDir) {
					TreeNode dirNode = parentNode.GetOrCreateChild(segments[^1].AsSpan(), out bool created);
					if (created) {
						allNodes.Add(dirNode);
					}
					AttachFolderIndex(dirNode, i);
				} else {
					parentNode.DirectFileIndices ??= [];
					parentNode.DirectFileIndices.Add(i);
				}
			}
		}

		if (cancellationToken.IsCancellationRequested) {
			return false;
		}

		// 多核并行排序各目录内部的直属文件与子文件夹分支
		int nodeCount = allNodes.Count;
		if (nodeCount >= 64) {
			_ = Parallel.ForEach(Partitioner.Create(0, nodeCount), (range, loopState) => {
				for (int n = range.Item1; n < range.Item2; n++) {
					if (cancellationToken.IsCancellationRequested) {
						loopState.Stop();
						return;
					}
					SortSingleNode(allNodes[n], entries, ascending);
				}
			});
			if (cancellationToken.IsCancellationRequested) {
				return false;
			}
		} else {
			for (int n = 0; n < nodeCount; n++) {
				if (cancellationToken.IsCancellationRequested) {
					return false;
				}
				SortSingleNode(allNodes[n], entries, ascending);
			}
		}

		if (cancellationToken.IsCancellationRequested) {
			return false;
		}

		// 非递归迭代 DFS 展平（杜绝超深目录栈溢出）
		FileEntry[] output = new FileEntry[total];
		int writePos = 0;
		Stack<TreeNode> stack = new(Math.Min(nodeCount, 256));
		stack.Push(root);

		while (stack.Count > 0) {
			if ((writePos & 4095) == 0) {
				if (cancellationToken.IsCancellationRequested) {
					return false;
				}
			}

			TreeNode current = stack.Pop();
			if (current.FolderEntryIndex >= 0) {
				output[writePos++] = entries[current.FolderEntryIndex];
			}
			if (current.ExtraFolderIndices is List<int> extras) {
				for (int i = 0; i < extras.Count; i++) {
					output[writePos++] = entries[extras[i]];
				}
			}
			if (current.DirectFileIndices is List<int> files) {
				for (int i = 0; i < files.Count; i++) {
					output[writePos++] = entries[files[i]];
				}
			}
			if (current.SortedChildren is TreeNode[] children) {
				for (int i = children.Length - 1; i >= 0; i--) {
					stack.Push(children[i]);
				}
			}
		}

		if (cancellationToken.IsCancellationRequested) {
			return false;
		}

		if (writePos == total) {
			Array.Copy(output, entries, total);
		}

		return true;
	}

	private static void AttachFolderIndex(TreeNode node, int entryIndex) {
		if (node.FolderEntryIndex < 0) {
			node.FolderEntryIndex = entryIndex;
		} else {
			node.ExtraFolderIndices ??= [];
			node.ExtraFolderIndices.Add(entryIndex);
		}
	}

	private static TreeNode WalkOrCreatePath(TreeNode root, ReadOnlySpan<char> pathSpan, List<TreeNode> allNodes) {
		TreeNode current = root;
		int len = pathSpan.Length;
		int cursor = 0;
		while (cursor < len) {
			while (cursor < len && (pathSpan[cursor] == '\\' || pathSpan[cursor] == '/')) {
				cursor++;
			}
			if (cursor >= len) {
				break;
			}
			int start = cursor;
			while (cursor < len && pathSpan[cursor] != '\\' && pathSpan[cursor] != '/') {
				cursor++;
			}
			ReadOnlySpan<char> segment = pathSpan[start..cursor];
			TreeNode next = current.GetOrCreateChild(segment, out bool created);
			if (created) {
				allNodes.Add(next);
			}
			current = next;
		}
		return current;
	}

	private static ReadOnlySpan<char> ExtractRelativeLocalSlice(
		ReadOnlySpan<char> fullPath,
		ReadOnlySpan<char> cleanRoot,
		out int startOffsetInFull
	) {
		int start = 0;
		int end = fullPath.Length;
		while (start < end && char.IsWhiteSpace(fullPath[start])) {
			start++;
		}
		while (end > start && char.IsWhiteSpace(fullPath[end - 1])) {
			end--;
		}

		ReadOnlySpan<char> trimmed = fullPath[start..end];
		if (cleanRoot.IsEmpty) {
			while (start < end && (fullPath[start] == '\\' || fullPath[start] == '/')) {
				start++;
			}
			while (end > start && (fullPath[end - 1] == '\\' || fullPath[end - 1] == '/')) {
				end--;
			}
			startOffsetInFull = start;
			return fullPath[start..end];
		}

		int noTrailEnd = end;
		while (noTrailEnd > start && (fullPath[noTrailEnd - 1] == '\\' || fullPath[noTrailEnd - 1] == '/')) {
			noTrailEnd--;
		}
		if (fullPath[start..noTrailEnd].Equals(cleanRoot, StringComparison.OrdinalIgnoreCase)) {
			startOffsetInFull = end;
			return ReadOnlySpan<char>.Empty;
		}

		if (trimmed.Length > cleanRoot.Length
			&& trimmed.StartsWith(cleanRoot, StringComparison.OrdinalIgnoreCase)
			&& (trimmed[cleanRoot.Length] == '\\' || trimmed[cleanRoot.Length] == '/')) {
			int relStart = start + cleanRoot.Length + 1;
			while (relStart < end && (fullPath[relStart] == '\\' || fullPath[relStart] == '/')) {
				relStart++;
			}
			int relEnd = end;
			while (relEnd > relStart && (fullPath[relEnd - 1] == '\\' || fullPath[relEnd - 1] == '/')) {
				relEnd--;
			}
			startOffsetInFull = relStart;
			return fullPath[relStart..relEnd];
		}

		ReadOnlySpan<char> fileName = Path.GetFileName(trimmed);
		startOffsetInFull = end - fileName.Length;
		return fileName;
	}

	private static void SortSingleNode(TreeNode node, FileEntry[] entries, bool ascending) {
		if (node.ExtraFolderIndices is List<int> extras && extras.Count > 0) {
			// 与 CompareBranchTreeOrder 末尾 fullPath 兜底一致，把主文件夹与重复项合并排序
			int totalDirs = extras.Count + 1;
			int[] dirIndices = new int[totalDirs];
			dirIndices[0] = node.FolderEntryIndex;
			for (int i = 0; i < extras.Count; i++) {
				dirIndices[i + 1] = extras[i];
			}
			Array.Sort(dirIndices, (int a, int b) => {
				int cmp = string.Compare(entries[a].FullPath, entries[b].FullPath, StringComparison.OrdinalIgnoreCase);
				return ascending ? cmp : -cmp;
			});
			node.FolderEntryIndex = dirIndices[0];
			for (int i = 0; i < extras.Count; i++) {
				extras[i] = dirIndices[i + 1];
			}
		}

		if (node.DirectFileIndices is List<int> files && files.Count > 1) {
			files.Sort((int a, int b) => {
				int cmp = NaturalSortComparer.CompareNatural(entries[a].Name.AsSpan(), entries[b].Name.AsSpan());
				if (cmp == 0) {
					cmp = string.Compare(entries[a].FullPath, entries[b].FullPath, StringComparison.OrdinalIgnoreCase);
				}
				return ascending ? cmp : -cmp;
			});
		}

		if (node.Children is Dictionary<string, TreeNode> dict && dict.Count > 0) {
			TreeNode[] arr = new TreeNode[dict.Count];
			dict.Values.CopyTo(arr, 0);
			if (arr.Length > 1) {
				Array.Sort(arr, (TreeNode a, TreeNode b) => {
					int cmp = NaturalSortComparer.CompareNatural(a.Name.AsSpan(), b.Name.AsSpan());
					if (cmp == 0) {
						cmp = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
					}
					return ascending ? cmp : -cmp;
				});
			}
			node.SortedChildren = arr;
			node.Children = null;
		}
	}

	/// <summary>
	/// 深度受限多核并行归并排序：大数组（≥8,192 项）自动利用多核加速，同时响应取消令牌。
	/// </summary>
	public static bool ParallelSortInPlace<T>(
		T[] entries,
		IComparer<T> comparer,
		CancellationToken cancellationToken = default
	) {
		if (entries is null || entries.Length <= 1) {
			return !cancellationToken.IsCancellationRequested;
		}

		if (cancellationToken.IsCancellationRequested) {
			return false;
		}

		if (entries.Length < ParallelFlatSortThreshold || Environment.ProcessorCount <= 1) {
			Array.Sort(entries, comparer);
			return !cancellationToken.IsCancellationRequested;
		}

		T[] scratch = new T[entries.Length];
		int maxDepth = Math.Clamp((int)Math.Ceiling(Math.Log2(Environment.ProcessorCount)) + 1, 1, 4);
		ParallelMergeSort(entries, scratch, 0, entries.Length, maxDepth, comparer, cancellationToken);
		return !cancellationToken.IsCancellationRequested;
	}

	private static void ParallelMergeSort<T>(
		T[] array,
		T[] scratch,
		int left,
		int right,
		int remainingParallelDepth,
		IComparer<T> comparer,
		CancellationToken cancellationToken
	) {
		if (cancellationToken.IsCancellationRequested) {
			return;
		}
		int len = right - left;
		if (len <= SequentialMergeLeafSize) {
			Array.Sort(array, left, len, comparer);
			return;
		}

		int mid = left + (len >> 1);
		if (remainingParallelDepth > 0) {
			Parallel.Invoke(
				() => ParallelMergeSort(array, scratch, left, mid, remainingParallelDepth - 1, comparer, cancellationToken),
				() => ParallelMergeSort(array, scratch, mid, right, remainingParallelDepth - 1, comparer, cancellationToken)
			);
		} else {
			ParallelMergeSort(array, scratch, left, mid, 0, comparer, cancellationToken);
			ParallelMergeSort(array, scratch, mid, right, 0, comparer, cancellationToken);
		}

		if (cancellationToken.IsCancellationRequested) {
			return;
		}

		// 有序衔接快速跳过（零拷贝）
		if (comparer.Compare(array[mid - 1], array[mid]) <= 0) {
			return;
		}

		Array.Copy(array, left, scratch, left, len);
		int i = left;
		int j = mid;
		int dst = left;
		while (i < mid && j < right) {
			if (comparer.Compare(scratch[i], scratch[j]) <= 0) {
				array[dst++] = scratch[i++];
			} else {
				array[dst++] = scratch[j++];
			}
		}
		if (i < mid) {
			Array.Copy(scratch, i, array, dst, mid - i);
		} else if (j < right) {
			Array.Copy(scratch, j, array, dst, right - j);
		}
	}
}
