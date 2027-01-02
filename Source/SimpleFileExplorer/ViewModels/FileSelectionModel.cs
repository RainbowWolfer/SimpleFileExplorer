using SimpleFileExplorer.Framework.FileSystem;
using System;
using System.Collections.Generic;

namespace SimpleFileExplorer.ViewModels;

public readonly record struct FileSelectionStats(
	int SelectedCount,
	int SelectedDirectoryCount,
	int SelectedFileCount,
	long TotalSelectedFileBytes,
	int CalculatedDirectoryCount = 0,
	long TotalKnownBytes = 0
);

/// <summary>
/// 面向 10 万级文件列表的连续布尔数组选择状态机：
/// O(1) 查询单行选中态，支持单选、Ctrl 切换、Shift 区间选、Ctrl+A 全选、虚线框选实时差分，以及排序/刷新后的跨帧路径还原。
/// </summary>
public sealed class FileSelectionModel {
	private bool[] flags = [];
	private int minSelectedIndex = -1;
	private int maxSelectedIndex = -1;

	public int ItemCount { get; private set; }

	public int SelectedCount { get; private set; }

	public int MinSelectedIndex => SelectedCount > 0 ? minSelectedIndex : -1;

	public int MaxSelectedIndex => SelectedCount > 0 ? maxSelectedIndex : -1;

	public bool IsAllSelected => ItemCount > 0 && SelectedCount == ItemCount;

	public int FocusedIndex { get; private set; } = -1;

	public int AnchorIndex { get; private set; } = -1;

	public bool IsMarqueeSelecting { get; private set; }

	public event Action? SelectionChanged;

	public event Action? MarqueeSelectionCompleted;

	private void ClearActiveRange() {
		if (SelectedCount > 0 && minSelectedIndex >= 0 && maxSelectedIndex >= minSelectedIndex) {
			int lo = Math.Clamp(minSelectedIndex, 0, flags.Length - 1);
			int hi = Math.Clamp(maxSelectedIndex, lo, flags.Length - 1);
			Array.Clear(flags, lo, hi - lo + 1);
		}
		SelectedCount = 0;
		minSelectedIndex = -1;
		maxSelectedIndex = -1;
	}

	private void IncludeInBounds(int index) {
		if (minSelectedIndex < 0 || index < minSelectedIndex) {
			minSelectedIndex = index;
		}
		if (index > maxSelectedIndex) {
			maxSelectedIndex = index;
		}
	}

	private void RecomputeBoundsFrom(int searchFrom, int searchTo) {
		if (SelectedCount <= 0) {
			minSelectedIndex = -1;
			maxSelectedIndex = -1;
			return;
		}
		int lo = Math.Clamp(searchFrom, 0, ItemCount - 1);
		int hi = Math.Clamp(searchTo, lo, ItemCount - 1);
		int newMin = -1;
		for (int i = lo; i <= hi; i++) {
			if (flags[i]) {
				newMin = i;
				break;
			}
		}
		if (newMin < 0) {
			SelectedCount = 0;
			minSelectedIndex = -1;
			maxSelectedIndex = -1;
			return;
		}
		int newMax = newMin;
		for (int i = hi; i >= newMin; i--) {
			if (flags[i]) {
				newMax = i;
				break;
			}
		}
		minSelectedIndex = newMin;
		maxSelectedIndex = newMax;
	}

	public void SetMarqueeSelecting(bool isActive) {
		if (IsMarqueeSelecting == isActive) {
			return;
		}
		IsMarqueeSelecting = isActive;
		if (!isActive) {
			MarqueeSelectionCompleted?.Invoke();
		}
	}

	public void Reset(int newItemCount, int initialSelectedIndex = -1, bool clearFocusWhenUnselected = false) {
		int prevCount = ItemCount;
		ItemCount = Math.Max(0, newItemCount);
		if (flags.Length < ItemCount) {
			flags = new bool[Math.Max(ItemCount, 256)];
		} else if (prevCount > 0) {
			if (minSelectedIndex >= 0 && maxSelectedIndex >= minSelectedIndex) {
				int lo = Math.Clamp(minSelectedIndex, 0, flags.Length - 1);
				int hi = Math.Clamp(maxSelectedIndex, lo, flags.Length - 1);
				Array.Clear(flags, lo, hi - lo + 1);
			} else if (SelectedCount > 0) {
				Array.Clear(flags, 0, Math.Min(prevCount, flags.Length));
			}
		}

		SelectedCount = 0;
		minSelectedIndex = -1;
		maxSelectedIndex = -1;
		if (initialSelectedIndex >= 0 && initialSelectedIndex < ItemCount) {
			flags[initialSelectedIndex] = true;
			SelectedCount = 1;
			minSelectedIndex = initialSelectedIndex;
			maxSelectedIndex = initialSelectedIndex;
			FocusedIndex = initialSelectedIndex;
			AnchorIndex = initialSelectedIndex;
		} else {
			FocusedIndex = !clearFocusWhenUnselected && ItemCount > 0 ? 0 : -1;
			AnchorIndex = FocusedIndex;
		}

		SelectionChanged?.Invoke();
	}

	public bool IsSelected(int index) => (uint)index < (uint)ItemCount && flags[index];

	public void SelectSingle(int index) {
		if ((uint)index >= (uint)ItemCount) {
			ClearSelection();
			return;
		}

		bool alreadyOnlyThis = SelectedCount == 1 && flags[index] && FocusedIndex == index;
		if (alreadyOnlyThis) {
			AnchorIndex = index;
			return;
		}

		ClearActiveRange();
		flags[index] = true;
		SelectedCount = 1;
		minSelectedIndex = index;
		maxSelectedIndex = index;
		FocusedIndex = index;
		AnchorIndex = index;
		SelectionChanged?.Invoke();
	}

	public int SelectIndices(IReadOnlyList<int> indices) {
		if (ItemCount == 0 || indices is null || indices.Count == 0) {
			return 0;
		}

		ClearActiveRange();
		int selected = 0;
		int firstValid = -1;
		for (int i = 0; i < indices.Count; i++) {
			int idx = indices[i];
			if ((uint)idx < (uint)ItemCount && !flags[idx]) {
				flags[idx] = true;
				IncludeInBounds(idx);
				selected++;
				if (firstValid < 0) {
					firstValid = idx;
				}
			}
		}

		SelectedCount = selected;
		if (firstValid >= 0) {
			FocusedIndex = firstValid;
			AnchorIndex = firstValid;
		}
		SelectionChanged?.Invoke();
		return selected;
	}

	public void MoveFocusOnly(int index) {
		if ((uint)index >= (uint)ItemCount || FocusedIndex == index) {
			return;
		}
		FocusedIndex = index;
		SelectionChanged?.Invoke();
	}

	public void ToggleAt(int index) {
		if ((uint)index >= (uint)ItemCount) {
			return;
		}

		if (flags[index]) {
			flags[index] = false;
			SelectedCount = Math.Max(0, SelectedCount - 1);
			if (SelectedCount == 0) {
				minSelectedIndex = -1;
				maxSelectedIndex = -1;
			} else if (index == minSelectedIndex || index == maxSelectedIndex) {
				RecomputeBoundsFrom(minSelectedIndex, maxSelectedIndex);
			}
		} else {
			flags[index] = true;
			SelectedCount++;
			IncludeInBounds(index);
		}

		FocusedIndex = index;
		AnchorIndex = index;
		SelectionChanged?.Invoke();
	}

	public void SelectRangeTo(int targetIndex, bool keepExisting) {
		if (ItemCount == 0) {
			return;
		}

		int clampedTarget = Math.Clamp(targetIndex, 0, ItemCount - 1);
		int anchor = AnchorIndex >= 0 && AnchorIndex < ItemCount ? AnchorIndex : clampedTarget;

		if (!keepExisting) {
			ClearActiveRange();
		}

		int lo = Math.Min(anchor, clampedTarget);
		int hi = Math.Max(anchor, clampedTarget);
		for (int i = lo; i <= hi; i++) {
			if (!flags[i]) {
				flags[i] = true;
				SelectedCount++;
			}
		}
		IncludeInBounds(lo);
		IncludeInBounds(hi);

		AnchorIndex = anchor;
		FocusedIndex = clampedTarget;
		SelectionChanged?.Invoke();
	}

	/// <summary>
	/// 选中单个分组对应的连续条目切片（普通单击仅选该组；按住 Ctrl 时追加选中该组；若按住 Ctrl 且该组已全选则取消该组选中）。
	/// </summary>
	public void SelectContiguousGroup(int startIndex, int groupCount, bool appendOrToggle) {
		if (ItemCount == 0 || groupCount <= 0) {
			return;
		}

		int lo = Math.Clamp(startIndex, 0, ItemCount - 1);
		int hi = Math.Clamp(startIndex + groupCount - 1, lo, ItemCount - 1);

		if (!appendOrToggle) {
			ClearActiveRange();
			Array.Fill(flags, true, lo, hi - lo + 1);
			SelectedCount = hi - lo + 1;
			minSelectedIndex = lo;
			maxSelectedIndex = hi;
			AnchorIndex = lo;
			FocusedIndex = lo;
			SelectionChanged?.Invoke();
			return;
		}

		bool allAlreadySelected = true;
		for (int i = lo; i <= hi; i++) {
			if (!flags[i]) {
				allAlreadySelected = false;
				break;
			}
		}

		if (allAlreadySelected) {
			for (int i = lo; i <= hi; i++) {
				if (flags[i]) {
					flags[i] = false;
					SelectedCount = Math.Max(0, SelectedCount - 1);
				}
			}
			if (SelectedCount == 0) {
				minSelectedIndex = -1;
				maxSelectedIndex = -1;
			} else if (lo <= minSelectedIndex || hi >= maxSelectedIndex) {
				RecomputeBoundsFrom(minSelectedIndex, maxSelectedIndex);
			}
		} else {
			for (int i = lo; i <= hi; i++) {
				if (!flags[i]) {
					flags[i] = true;
					SelectedCount++;
				}
			}
			IncludeInBounds(lo);
			IncludeInBounds(hi);
		}

		AnchorIndex = lo;
		FocusedIndex = lo;
		SelectionChanged?.Invoke();
	}

	public void SelectAll() {
		if (ItemCount == 0 || SelectedCount == ItemCount) {
			return;
		}
		Array.Fill(flags, true, 0, ItemCount);
		SelectedCount = ItemCount;
		minSelectedIndex = 0;
		maxSelectedIndex = ItemCount - 1;
		if (FocusedIndex < 0) {
			FocusedIndex = 0;
		}
		SelectionChanged?.Invoke();
	}

	public void InvertSelection() {
		if (ItemCount == 0) {
			return;
		}
		int newSelectedCount = 0;
		int newMin = -1;
		int newMax = -1;
		for (int i = 0; i < ItemCount; i++) {
			bool next = !flags[i];
			flags[i] = next;
			if (next) {
				if (newMin < 0) {
					newMin = i;
				}
				newMax = i;
				newSelectedCount++;
			}
		}
		SelectedCount = newSelectedCount;
		minSelectedIndex = newMin;
		maxSelectedIndex = newMax;
		SelectionChanged?.Invoke();
	}

	public void ClearSelection(bool keepFocus = true) {
		if (SelectedCount == 0 && (keepFocus || FocusedIndex == -1)) {
			return;
		}
		ClearActiveRange();
		if (!keepFocus) {
			FocusedIndex = -1;
			AnchorIndex = -1;
		}
		SelectionChanged?.Invoke();
	}

	public bool[] CaptureBaselineSnapshot() {
		if (ItemCount == 0) {
			return [];
		}
		bool[] snap = new bool[ItemCount];
		Array.Copy(flags, 0, snap, 0, ItemCount);
		return snap;
	}

	/// <summary>
	/// 应用虚线框选区间：无修饰键时仅选中 [firstHit..lastHit]（局部差分清零，零全表扫描）；按住 Ctrl 时在快照基础上反转框中区间。
	/// </summary>
	public void ApplyMarqueeRange(
		int firstHitIndex,
		int lastHitIndex,
		bool invertBaseline,
		ReadOnlySpan<bool> baseline,
		int focusCandidateIndex = -1
	) {
		if (ItemCount == 0) {
			return;
		}

		bool hasHit = firstHitIndex >= 0 && lastHitIndex >= firstHitIndex && firstHitIndex < ItemCount;
		int lo = hasHit ? Math.Max(0, firstHitIndex) : 0;
		int hi = hasHit ? Math.Min(ItemCount - 1, lastHitIndex) : -1;

		bool anyChanged = false;
		if (!invertBaseline) {
			if (!hasHit) {
				if (SelectedCount > 0) {
					ClearActiveRange();
					anyChanged = true;
				}
			} else if (SelectedCount != (hi - lo + 1) || minSelectedIndex != lo || maxSelectedIndex != hi) {
				ClearActiveRange();
				Array.Fill(flags, true, lo, hi - lo + 1);
				SelectedCount = hi - lo + 1;
				minSelectedIndex = lo;
				maxSelectedIndex = hi;
				anyChanged = true;
			}
		} else {
			int newSelectedCount = 0;
			int newMin = -1;
			int newMax = -1;
			for (int i = 0; i < ItemCount; i++) {
				bool inBox = hasHit && i >= lo && i <= hi;
				bool baseVal = i < baseline.Length && baseline[i];
				bool nextVal = inBox ? !baseVal : baseVal;

				if (flags[i] != nextVal) {
					flags[i] = nextVal;
					anyChanged = true;
				}
				if (nextVal) {
					if (newMin < 0) {
						newMin = i;
					}
					newMax = i;
					newSelectedCount++;
				}
			}
			SelectedCount = newSelectedCount;
			minSelectedIndex = newMin;
			maxSelectedIndex = newMax;
		}

		if (focusCandidateIndex >= 0 && focusCandidateIndex < ItemCount && FocusedIndex != focusCandidateIndex) {
			FocusedIndex = focusCandidateIndex;
			anyChanged = true;
		}

		if (anyChanged) {
			SelectionChanged?.Invoke();
		}
	}

	/// <summary>
	/// 应用二维网格虚线框选掩码（仅扫描历史选中区间与当前命中区间的并集，百万级目录保持 120 FPS 跟手）。
	/// </summary>
	public void ApplyMarqueeMask(
		ReadOnlySpan<bool> inBoxMask,
		bool invertBaseline,
		ReadOnlySpan<bool> baseline,
		int focusCandidateIndex = -1
	) => ApplyMarqueeMaskCore(inBoxMask, 0, Math.Min(ItemCount, inBoxMask.Length) - 1, invertBaseline, baseline, focusCandidateIndex);

	public void ApplyMarqueeMaskRange(
		ReadOnlySpan<bool> inBoxMask,
		int hitMinIndex,
		int hitMaxIndex,
		bool invertBaseline,
		ReadOnlySpan<bool> baseline,
		int focusCandidateIndex = -1
	) => ApplyMarqueeMaskCore(inBoxMask, hitMinIndex, hitMaxIndex, invertBaseline, baseline, focusCandidateIndex);

	private void ApplyMarqueeMaskCore(
		ReadOnlySpan<bool> inBoxMask,
		int hitMinIndex,
		int hitMaxIndex,
		bool invertBaseline,
		ReadOnlySpan<bool> baseline,
		int focusCandidateIndex
	) {
		if (ItemCount == 0) {
			return;
		}

		bool anyChanged = false;
		if (!invertBaseline) {
			int scanLo = ItemCount;
			int scanHi = -1;
			if (SelectedCount > 0 && minSelectedIndex >= 0) {
				scanLo = Math.Min(scanLo, minSelectedIndex);
				scanHi = Math.Max(scanHi, maxSelectedIndex);
			}
			if (hitMinIndex >= 0 && hitMaxIndex >= hitMinIndex) {
				scanLo = Math.Min(scanLo, hitMinIndex);
				scanHi = Math.Max(scanHi, Math.Min(ItemCount - 1, hitMaxIndex));
			}

			int newSelectedCount = 0;
			int newMin = -1;
			int newMax = -1;
			if (scanLo <= scanHi) {
				for (int i = scanLo; i <= scanHi; i++) {
					bool nextVal = i < inBoxMask.Length && inBoxMask[i];
					if (flags[i] != nextVal) {
						flags[i] = nextVal;
						anyChanged = true;
					}
					if (nextVal) {
						if (newMin < 0) {
							newMin = i;
						}
						newMax = i;
						newSelectedCount++;
					}
				}
			}
			SelectedCount = newSelectedCount;
			minSelectedIndex = newMin;
			maxSelectedIndex = newMax;
		} else {
			int newSelectedCount = 0;
			int newMin = -1;
			int newMax = -1;
			for (int i = 0; i < ItemCount; i++) {
				bool inBox = i >= hitMinIndex && i <= hitMaxIndex && i < inBoxMask.Length && inBoxMask[i];
				bool baseVal = i < baseline.Length && baseline[i];
				bool nextVal = inBox ? !baseVal : baseVal;

				if (flags[i] != nextVal) {
					flags[i] = nextVal;
					anyChanged = true;
				}
				if (nextVal) {
					if (newMin < 0) {
						newMin = i;
					}
					newMax = i;
					newSelectedCount++;
				}
			}
			SelectedCount = newSelectedCount;
			minSelectedIndex = newMin;
			maxSelectedIndex = newMax;
		}

		if (focusCandidateIndex >= 0 && focusCandidateIndex < ItemCount && FocusedIndex != focusCandidateIndex) {
			FocusedIndex = focusCandidateIndex;
			anyChanged = true;
		}

		if (anyChanged) {
			SelectionChanged?.Invoke();
		}
	}

	public HashSet<string> CaptureSelectedPaths(ReadOnlySpan<FileEntry> entries, out string? focusedPath) {
		focusedPath = (uint)FocusedIndex < (uint)entries.Length ? entries[FocusedIndex].FullPath : null;
		if (SelectedCount == 0 || minSelectedIndex < 0) {
			return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		}
		HashSet<string> set = new(SelectedCount, StringComparer.OrdinalIgnoreCase);
		int limit = Math.Min(ItemCount, entries.Length);
		int lo = Math.Clamp(minSelectedIndex, 0, Math.Max(0, limit - 1));
		int hi = Math.Clamp(maxSelectedIndex, lo, Math.Max(0, limit - 1));
		for (int i = lo; i <= hi && i < limit; i++) {
			if (flags[i]) {
				_ = set.Add(entries[i].FullPath);
			}
		}
		return set;
	}

	public void RestoreByPaths(ReadOnlySpan<FileEntry> entries, HashSet<string>? selectedPaths, string? preferredFocusedPath) {
		int prevCount = ItemCount;
		ItemCount = entries.Length;
		if (flags.Length < ItemCount) {
			flags = new bool[Math.Max(ItemCount, 256)];
		} else if (prevCount > 0) {
			ClearActiveRange();
		}

		SelectedCount = 0;
		minSelectedIndex = -1;
		maxSelectedIndex = -1;
		int nextFocus = -1;
		bool hasSelPaths = selectedPaths is { Count: > 0 };

		if (hasSelPaths || preferredFocusedPath is not null) {
			for (int i = 0; i < ItemCount; i++) {
				string path = entries[i].FullPath;
				if (hasSelPaths && selectedPaths!.Contains(path)) {
					flags[i] = true;
					IncludeInBounds(i);
					SelectedCount++;
					if (nextFocus < 0) {
						nextFocus = i;
					}
				}
				if (preferredFocusedPath is not null && string.Equals(path, preferredFocusedPath, StringComparison.OrdinalIgnoreCase)) {
					nextFocus = i;
				}
			}
		}

		if (nextFocus < 0 && ItemCount > 0) {
			nextFocus = 0;
		}

		FocusedIndex = nextFocus;
		AnchorIndex = nextFocus;
		SelectionChanged?.Invoke();
	}

	/// <summary>
	/// 全选跨排序/投影切换的零哈希快路径：直接置全选并仅线性查找单个焦点路径。
	/// </summary>
	public void RestoreAllSelected(ReadOnlySpan<FileEntry> entries, string? preferredFocusedPath) {
		int prevCount = ItemCount;
		ItemCount = entries.Length;
		if (ItemCount == 0) {
			if (prevCount > 0) {
				ClearActiveRange();
			}
			SelectedCount = 0;
			minSelectedIndex = -1;
			maxSelectedIndex = -1;
			FocusedIndex = -1;
			AnchorIndex = -1;
			SelectionChanged?.Invoke();
			return;
		}

		if (flags.Length < ItemCount) {
			flags = new bool[Math.Max(ItemCount, 256)];
		} else if (prevCount > ItemCount) {
			Array.Clear(flags, ItemCount, prevCount - ItemCount);
		}

		Array.Fill(flags, true, 0, ItemCount);
		SelectedCount = ItemCount;
		minSelectedIndex = 0;
		maxSelectedIndex = ItemCount - 1;

		int nextFocus = 0;
		if (!string.IsNullOrEmpty(preferredFocusedPath)) {
			for (int i = 0; i < ItemCount; i++) {
				if (string.Equals(entries[i].FullPath, preferredFocusedPath, StringComparison.OrdinalIgnoreCase)) {
					nextFocus = i;
					break;
				}
			}
		}

		FocusedIndex = nextFocus;
		AnchorIndex = nextFocus;
		SelectionChanged?.Invoke();
	}

	/// <summary>
	/// 直接应用后台线程预计算的选中索引与焦点索引，避免在 UI 线程遍历数十万条目做路径哈希查找。
	/// </summary>
	public void RestoreByIndices(int newItemCount, int[] selectedIndices, int focusedIndex) {
		int prevCount = ItemCount;
		ItemCount = Math.Max(0, newItemCount);
		if (flags.Length < ItemCount) {
			flags = new bool[Math.Max(ItemCount, 256)];
		} else if (prevCount > 0) {
			ClearActiveRange();
		}

		SelectedCount = 0;
		minSelectedIndex = -1;
		maxSelectedIndex = -1;
		for (int i = 0; i < selectedIndices.Length; i++) {
			int idx = selectedIndices[i];
			if ((uint)idx < (uint)ItemCount && !flags[idx]) {
				flags[idx] = true;
				IncludeInBounds(idx);
				SelectedCount++;
			}
		}

		int nextFocus = (uint)focusedIndex < (uint)ItemCount
			? focusedIndex
			: (ItemCount > 0 ? 0 : -1);
		FocusedIndex = nextFocus;
		AnchorIndex = nextFocus;
		SelectionChanged?.Invoke();
	}

	public List<FileEntry> GetSelectedEntries(ReadOnlySpan<FileEntry> entries) {
		List<FileEntry> list = new(SelectedCount);
		if (SelectedCount == 0 || minSelectedIndex < 0) {
			return list;
		}
		int limit = Math.Min(ItemCount, entries.Length);
		int lo = Math.Clamp(minSelectedIndex, 0, Math.Max(0, limit - 1));
		int hi = Math.Clamp(maxSelectedIndex, lo, Math.Max(0, limit - 1));
		for (int i = lo; i <= hi && i < limit; i++) {
			if (flags[i]) {
				list.Add(entries[i]);
			}
		}
		return list;
	}

	public FileSelectionStats ComputeStats(ReadOnlySpan<FileEntry> entries, Func<string, long>? directorySizeLookup = null) {
		if (SelectedCount == 0 || minSelectedIndex < 0) {
			return default;
		}

		int dirCount = 0;
		int calcDirCount = 0;
		int fileCount = 0;
		long fileBytes = 0;
		long totalKnownBytes = 0;
		int limit = Math.Min(ItemCount, entries.Length);
		int lo = Math.Clamp(minSelectedIndex, 0, Math.Max(0, limit - 1));
		int hi = Math.Clamp(maxSelectedIndex, lo, Math.Max(0, limit - 1));

		for (int i = lo; i <= hi && i < limit; i++) {
			if (!flags[i]) {
				continue;
			}
			ref readonly FileEntry entry = ref entries[i];
			if (entry.IsDirectoryLike) {
				dirCount++;
				if (entry.Kind == FileEntryKind.Directory && directorySizeLookup is not null) {
					long dirBytes = directorySizeLookup(entry.FullPath);
					if (dirBytes >= 0) {
						calcDirCount++;
						totalKnownBytes += dirBytes;
					}
				}
			} else {
				fileCount++;
				if (entry.SizeBytes > 0) {
					fileBytes += entry.SizeBytes;
					totalKnownBytes += entry.SizeBytes;
				}
			}
		}

		return new FileSelectionStats(
			SelectedCount,
			dirCount,
			fileCount,
			fileBytes,
			calcDirCount,
			totalKnownBytes
		);
	}
}
