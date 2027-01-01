using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using System;
using System.Collections.Generic;

namespace SimpleFileExplorer.ViewModels;

public sealed record SearchHistorySnapshot(
	string RootPath,
	string Query,
	RecursiveSearchFilterProfile FilterProfile,
	bool IsDedicatedSearchTab,
	bool IsSearchWorkbenchExpanded,
	FileEntry[]? CachedEntries,
	string StatusBadge,
	string EmptyMessage,
	string StatusSummaryText,
	bool WasRunningWhenLeft
) {
	public bool HasSameCriteriaAs(SearchHistorySnapshot? other) => other is not null
			&& string.Equals(RootPath, other.RootPath, StringComparison.OrdinalIgnoreCase)
			&& string.Equals(Query, other.Query, StringComparison.Ordinal)
			&& Equals(FilterProfile, other.FilterProfile);
}

public readonly record struct NavigationHistoryEntry(
	ExplorerLocation Location,
	string? FocusedItemPath = null,
	double VerticalOffset = 0.0,
	IReadOnlyList<string>? SelectedItemPaths = null,
	SearchHistorySnapshot? SearchState = null
) {
	public bool IsSearchEntry => SearchState is not null;

	public bool RepresentsSameNavigationTarget(NavigationHistoryEntry other) {
		if (SearchState is not null || other.SearchState is not null) {
			return SearchState is not null && SearchState.HasSameCriteriaAs(other.SearchState);
		}
		return Location == other.Location;
	}

	public string GetHistoryDisplayTitle() {
		if (SearchState is null) {
			return Location.AddressText;
		}
		string q = !string.IsNullOrWhiteSpace(SearchState.Query)
			? SearchState.Query
			: SearchState.FilterProfile.DescribeCriteriaForDisplay();
		return string.IsNullOrEmpty(q)
			? $"搜索: {SearchState.RootPath}"
			: $"搜索: {q} ({SearchState.RootPath})";
	}
}

public sealed record ClosedTabSnapshot(
	ExplorerLocation Location,
	bool IsLocked,
	FileSortOptions SortOptions,
	ExplorerViewMode ViewMode,
	int OriginalIndex,
	string? FocusedItemPath,
	double VerticalScrollOffset,
	IReadOnlyList<NavigationHistoryEntry> BackHistory,
	IReadOnlyList<NavigationHistoryEntry> ForwardHistory,
	FileGroupOptions GroupOptions = default,
	int ThumbnailCardSize = 144,
	int ThumbnailCardHeight = 0,
	int ListFontSize = 14,
	string? CustomTitle = null,
	IReadOnlyList<string>? SelectedItemPaths = null,
	FolderTreeStateSnapshot? TreeSnapshot = null,
	bool IsDedicatedSearchTab = false,
	bool IsSearchWorkbenchExpanded = false,
	string? SearchRootPath = null,
	string? SearchQuery = null,
	RecursiveSearchFilterProfile? SearchFilterProfile = null,
	FileEntry[]? CachedSearchEntries = null,
	string? SearchStatusBadge = null,
	string? SearchEmptyMessage = null,
	int WaterfallBaseSize = WaterfallViewLimits.DefaultBaseSize,
	WaterfallOrientation WaterfallOrientation = WaterfallOrientation.Horizontal,
	WaterfallLabelMode WaterfallLabelMode = WaterfallLabelMode.HoverOverlay,
	ThumbnailStretchMode ThumbnailStretchMode = ThumbnailStretchMode.UniformToFill,
	bool HasExplicitThumbnailSizeOverride = false,
	bool HasExplicitThumbnailStretchOverride = false,
	bool HasExplicitWaterfallSizeOverride = false,
	bool HasExplicitWaterfallOptionsOverride = false,
	bool HasAdHocViewTweaks = false,
	IReadOnlyList<ColumnStateSnapshot>? DirectoryColumnSnapshots = null,
	IReadOnlyList<ColumnStateSnapshot>? ThisPcColumnSnapshots = null,
	IReadOnlyList<ColumnStateSnapshot>? BranchColumnSnapshots = null,
	bool IsBranchViewActive = false,
	bool BranchIncludeFolders = true,
	bool BranchIncludeFoldersUserOverride = false,
	int BranchMaxDepth = 0,
	bool BranchIncludeArchives = false,
	string? LiveFilterQuery = null
);

/// <summary>
/// 每标签页独立的前进/后退历史导航栈：
/// 记录每次离开目录时的焦点文件路径与纵向像素滚动位置，后退/前进时精确还原浏览现场，并支持跨多步跳转。
/// </summary>
public sealed class TabNavigationHistory {
	private const int MaxStackCapacity = 128;

	private readonly List<NavigationHistoryEntry> backStack = [];
	private readonly List<NavigationHistoryEntry> forwardStack = [];

	public bool CanGoBack => backStack.Count > 0;

	public bool CanGoForward => forwardStack.Count > 0;

	public IReadOnlyList<NavigationHistoryEntry> BackStack => backStack;

	public IReadOnlyList<NavigationHistoryEntry> ForwardStack => forwardStack;

	public event Action? HistoryChanged;

	public void RecordBeforeNavigate(NavigationHistoryEntry currentSnapshot, ExplorerLocation destination) => RecordBeforeNavigate(currentSnapshot, new NavigationHistoryEntry(destination));

	public void RecordBeforeNavigate(NavigationHistoryEntry currentSnapshot, NavigationHistoryEntry destinationMarker) {
		if (currentSnapshot.RepresentsSameNavigationTarget(destinationMarker)) {
			return;
		}

		if (backStack.Count > 0 && backStack[^1].RepresentsSameNavigationTarget(currentSnapshot)) {
			backStack[^1] = currentSnapshot;
		} else {
			if (backStack.Count >= MaxStackCapacity) {
				backStack.RemoveAt(0);
			}
			backStack.Add(currentSnapshot);
		}

		forwardStack.Clear();
		HistoryChanged?.Invoke();
	}

	public bool TryGoBack(NavigationHistoryEntry currentSnapshot, out NavigationHistoryEntry target) {
		if (backStack.Count == 0) {
			target = default;
			return false;
		}

		target = backStack[^1];
		backStack.RemoveAt(backStack.Count - 1);
		PushForward(currentSnapshot);
		HistoryChanged?.Invoke();
		return true;
	}

	public bool TryGoForward(NavigationHistoryEntry currentSnapshot, out NavigationHistoryEntry target) {
		if (forwardStack.Count == 0) {
			target = default;
			return false;
		}

		target = forwardStack[^1];
		forwardStack.RemoveAt(forwardStack.Count - 1);
		PushBack(currentSnapshot);
		HistoryChanged?.Invoke();
		return true;
	}

	/// <summary>
	/// 跳转到后退栈中的指定索引（0 为最早，backStack.Count - 1 为最近一步），中间跨越项顺序压入前进栈。
	/// </summary>
	public bool TryJumpToBackIndex(int backIndex, NavigationHistoryEntry currentSnapshot, out NavigationHistoryEntry target) {
		if ((uint)backIndex >= (uint)backStack.Count) {
			target = default;
			return false;
		}

		PushForward(currentSnapshot);
		for (int i = backStack.Count - 1; i > backIndex; i--) {
			PushForward(backStack[i]);
			backStack.RemoveAt(i);
		}

		target = backStack[backIndex];
		backStack.RemoveAt(backIndex);
		HistoryChanged?.Invoke();
		return true;
	}

	/// <summary>
	/// 跳转到前进栈中的指定索引（forwardStack.Count - 1 为最近下一步，0 为最远一步），中间跨越项顺序压入后退栈。
	/// </summary>
	public bool TryJumpToForwardIndex(int forwardIndex, NavigationHistoryEntry currentSnapshot, out NavigationHistoryEntry target) {
		if ((uint)forwardIndex >= (uint)forwardStack.Count) {
			target = default;
			return false;
		}

		PushBack(currentSnapshot);
		for (int i = forwardStack.Count - 1; i > forwardIndex; i--) {
			PushBack(forwardStack[i]);
			forwardStack.RemoveAt(i);
		}

		target = forwardStack[forwardIndex];
		forwardStack.RemoveAt(forwardIndex);
		HistoryChanged?.Invoke();
		return true;
	}

	public void Clear() {
		if (backStack.Count == 0 && forwardStack.Count == 0) {
			return;
		}
		backStack.Clear();
		forwardStack.Clear();
		HistoryChanged?.Invoke();
	}

	public void RestoreStacks(
		IReadOnlyList<NavigationHistoryEntry>? savedBack,
		IReadOnlyList<NavigationHistoryEntry>? savedForward = null
	) {
		backStack.Clear();
		forwardStack.Clear();
		if (savedBack is not null) {
			int start = Math.Max(0, savedBack.Count - MaxStackCapacity);
			for (int i = start; i < savedBack.Count; i++) {
				backStack.Add(savedBack[i]);
			}
		}
		if (savedForward is not null) {
			int start = Math.Max(0, savedForward.Count - MaxStackCapacity);
			for (int i = start; i < savedForward.Count; i++) {
				forwardStack.Add(savedForward[i]);
			}
		}
		HistoryChanged?.Invoke();
	}

	private void PushBack(NavigationHistoryEntry entry) {
		if (backStack.Count >= MaxStackCapacity) {
			backStack.RemoveAt(0);
		}
		backStack.Add(entry);
	}

	private void PushForward(NavigationHistoryEntry entry) {
		if (forwardStack.Count >= MaxStackCapacity) {
			forwardStack.RemoveAt(0);
		}
		forwardStack.Add(entry);
	}
}
