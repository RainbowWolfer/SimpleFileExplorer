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

	public int ItemCount { get; private set; }

	public int SelectedCount { get; private set; }

	public int FocusedIndex { get; private set; } = -1;

	public int AnchorIndex { get; private set; } = -1;

	public bool IsMarqueeSelecting { get; private set; }

	public event Action? SelectionChanged;

	public event Action? MarqueeSelectionCompleted;

	public void SetMarqueeSelecting(bool isActive) {
		if (IsMarqueeSelecting == isActive) {
			return;
		}
		IsMarqueeSelecting = isActive;
		if (!isActive) {
			MarqueeSelectionCompleted?.Invoke();
		}
	}

	public void Reset(int newItemCount, int initialSelectedIndex = -1) {
		ItemCount = Math.Max(0, newItemCount);
		if (flags.Length < ItemCount) {
			flags = new bool[Math.Max(ItemCount, 256)];
		} else if (ItemCount > 0) {
			Array.Clear(flags, 0, ItemCount);
		}

		SelectedCount = 0;
		if (initialSelectedIndex >= 0 && initialSelectedIndex < ItemCount) {
			flags[initialSelectedIndex] = true;
			SelectedCount = 1;
			FocusedIndex = initialSelectedIndex;
			AnchorIndex = initialSelectedIndex;
		} else {
			FocusedIndex = ItemCount > 0 ? 0 : -1;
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

		Array.Clear(flags, 0, ItemCount);
		flags[index] = true;
		SelectedCount = 1;
		FocusedIndex = index;
		AnchorIndex = index;
		SelectionChanged?.Invoke();
	}

	public int SelectIndices(IReadOnlyList<int> indices) {
		if (ItemCount == 0 || indices is null || indices.Count == 0) {
			return 0;
		}

		Array.Clear(flags, 0, ItemCount);
		int selected = 0;
		int firstValid = -1;
		for (int i = 0; i < indices.Count; i++) {
			int idx = indices[i];
			if ((uint)idx < (uint)ItemCount && !flags[idx]) {
				flags[idx] = true;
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
		} else {
			flags[index] = true;
			SelectedCount++;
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
			Array.Clear(flags, 0, ItemCount);
			SelectedCount = 0;
		}

		int lo = Math.Min(anchor, clampedTarget);
		int hi = Math.Max(anchor, clampedTarget);
		for (int i = lo; i <= hi; i++) {
			if (!flags[i]) {
				flags[i] = true;
				SelectedCount++;
			}
		}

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
			Array.Clear(flags, 0, ItemCount);
			for (int i = lo; i <= hi; i++) {
				flags[i] = true;
			}
			SelectedCount = hi - lo + 1;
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
		} else {
			for (int i = lo; i <= hi; i++) {
				if (!flags[i]) {
					flags[i] = true;
					SelectedCount++;
				}
			}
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
		for (int i = 0; i < ItemCount; i++) {
			bool next = !flags[i];
			flags[i] = next;
			if (next) {
				newSelectedCount++;
			}
		}
		SelectedCount = newSelectedCount;
		SelectionChanged?.Invoke();
	}

	public void ClearSelection(bool keepFocus = true) {
		if (SelectedCount == 0 && (keepFocus || FocusedIndex == -1)) {
			return;
		}
		if (ItemCount > 0) {
			Array.Clear(flags, 0, ItemCount);
		}
		SelectedCount = 0;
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
	/// 应用虚线框选区间：无修饰键时仅选中 [firstHit..lastHit]；按住 Ctrl 时在快照基础上反转框中区间。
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

		int newSelectedCount = 0;
		bool anyChanged = false;

		for (int i = 0; i < ItemCount; i++) {
			bool inBox = hasHit && i >= lo && i <= hi;
			bool baseVal = invertBaseline && i < baseline.Length && baseline[i];
			bool nextVal = invertBaseline ? (inBox ? !baseVal : baseVal) : inBox;

			if (flags[i] != nextVal) {
				flags[i] = nextVal;
				anyChanged = true;
			}
			if (nextVal) {
				newSelectedCount++;
			}
		}

		SelectedCount = newSelectedCount;
		if (focusCandidateIndex >= 0 && focusCandidateIndex < ItemCount && FocusedIndex != focusCandidateIndex) {
			FocusedIndex = focusCandidateIndex;
			anyChanged = true;
		}

		if (anyChanged) {
			SelectionChanged?.Invoke();
		}
	}

	/// <summary>
	/// 应用二维网格虚线框选掩码（仅将几何矩形实际命中的卡片设为选中，或按住 Ctrl 在基线快照上取反）。
	/// </summary>
	public void ApplyMarqueeMask(
		ReadOnlySpan<bool> inBoxMask,
		bool invertBaseline,
		ReadOnlySpan<bool> baseline,
		int focusCandidateIndex = -1
	) {
		if (ItemCount == 0) {
			return;
		}

		int newSelectedCount = 0;
		bool anyChanged = false;

		for (int i = 0; i < ItemCount; i++) {
			bool inBox = i < inBoxMask.Length && inBoxMask[i];
			bool baseVal = invertBaseline && i < baseline.Length && baseline[i];
			bool nextVal = invertBaseline ? (inBox ? !baseVal : baseVal) : inBox;

			if (flags[i] != nextVal) {
				flags[i] = nextVal;
				anyChanged = true;
			}
			if (nextVal) {
				newSelectedCount++;
			}
		}

		SelectedCount = newSelectedCount;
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
		HashSet<string> set = new(SelectedCount, StringComparer.OrdinalIgnoreCase);
		int limit = Math.Min(ItemCount, entries.Length);
		for (int i = 0; i < limit; i++) {
			if (flags[i]) {
				_ = set.Add(entries[i].FullPath);
			}
		}
		return set;
	}

	public void RestoreByPaths(ReadOnlySpan<FileEntry> entries, HashSet<string>? selectedPaths, string? preferredFocusedPath) {
		ItemCount = entries.Length;
		if (flags.Length < ItemCount) {
			flags = new bool[Math.Max(ItemCount, 256)];
		} else if (ItemCount > 0) {
			Array.Clear(flags, 0, ItemCount);
		}

		SelectedCount = 0;
		int nextFocus = -1;

		for (int i = 0; i < ItemCount; i++) {
			string path = entries[i].FullPath;
			if (selectedPaths is not null && selectedPaths.Contains(path)) {
				flags[i] = true;
				SelectedCount++;
				if (nextFocus < 0) {
					nextFocus = i;
				}
			}
			if (preferredFocusedPath is not null && string.Equals(path, preferredFocusedPath, StringComparison.OrdinalIgnoreCase)) {
				nextFocus = i;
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
	/// 直接应用后台线程预计算的选中索引与焦点索引，避免在 UI 线程遍历数十万条目做路径哈希查找。
	/// </summary>
	public void RestoreByIndices(int newItemCount, int[] selectedIndices, int focusedIndex) {
		ItemCount = Math.Max(0, newItemCount);
		if (flags.Length < ItemCount) {
			flags = new bool[Math.Max(ItemCount, 256)];
		} else if (ItemCount > 0) {
			Array.Clear(flags, 0, ItemCount);
		}

		SelectedCount = 0;
		for (int i = 0; i < selectedIndices.Length; i++) {
			int idx = selectedIndices[i];
			if ((uint)idx < (uint)ItemCount && !flags[idx]) {
				flags[idx] = true;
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
		int limit = Math.Min(ItemCount, entries.Length);
		for (int i = 0; i < limit; i++) {
			if (flags[i]) {
				list.Add(entries[i]);
			}
		}
		return list;
	}

	public FileSelectionStats ComputeStats(ReadOnlySpan<FileEntry> entries, Func<string, long>? directorySizeLookup = null) {
		if (SelectedCount == 0) {
			return default;
		}

		int dirCount = 0;
		int calcDirCount = 0;
		int fileCount = 0;
		long fileBytes = 0;
		long totalKnownBytes = 0;
		int limit = Math.Min(ItemCount, entries.Length);

		for (int i = 0; i < limit; i++) {
			if (!flags[i]) {
				continue;
			}
			FileEntry entry = entries[i];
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
