using SimpleFileExplorer.Framework.Mvvm;
using SimpleFileExplorer.Strings;
using RW.Icons;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Framework.NtfsIndex;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.Utilities;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Framework.ViewModelServices;
using SimpleFileExplorer.Services;
using SimpleFileExplorer.Views.Dialogs;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace SimpleFileExplorer.ViewModels;


internal partial class MainWindowViewModel {
	#region 多标签生命周期管理

	public Action<ExplorerTabViewModel, Action>? AnimateTabCloseRequested { get; set; }

	public ExplorerTabViewModel OpenNewTab(
		ExplorerLocation location,
		bool activate = true,
		int? insertIndex = null,
		FileSortOptions? sortOptions = null,
		string? selectChildFullPath = null,
		ExplorerViewMode? viewMode = null,
		bool syncTreeOnLoad = true,
		PendingEnteredItemMemory? pendingEnteredMemory = null
	) {
		location = location.WithCanonicalCasing();
		ExplorerTabViewModel created = new(location, isLocked: false);
		if (!suppressSessionAutoSave) {
			created.MarkAnimateEnter();
		}
		if (GetDriveDonorController() is FolderTreeController donor) {
			created.TreeController.SeedTopLevelFrom(donor);
		}
		created.MarkAnimateEnter();
		if (sortOptions is not null || viewMode is not null) {
			ApplyResolvedFolderViewProfileToTab(created, location, allowVisualFilter: true);
			if (sortOptions is not null) {
				created.SortOptions = sortOptions.Value;
			}
			if (viewMode is not null) {
				created.ViewMode = viewMode.Value;
			}
		}
		if (insertIndex is int idx && idx >= 0 && idx <= Tabs.Count) {
			Tabs.Insert(idx, created);
		} else {
			Tabs.Add(created);
		}

		if (activate) {
			ActivateTabCore(created, triggerLoadIfNeeded: false, syncTree: false);
			_ = NavigateTabAsync(
				created,
				location,
				recordHistory: false,
				selectChildFullPath: selectChildFullPath,
				syncTree: syncTreeOnLoad,
				pendingEnteredMemory: pendingEnteredMemory
			);
		} else {
			_ = NavigateTabAsync(
				created,
				location,
				recordHistory: false,
				selectChildFullPath: selectChildFullPath,
				syncTree: syncTreeOnLoad,
				pendingEnteredMemory: pendingEnteredMemory
			);
		}

		RefreshTabCloseButtonsVisibility();
		SaveTabsAndColumnsToSession();
		return created;
	}

	public ExplorerTabViewModel OpenLocationFromActiveListInNewTab(ExplorerLocation location, bool activate = true) {
		ExplorerLocation canonical = location.WithCanonicalCasing();
		PendingEnteredItemMemory? pending = null;
		ExplorerTabViewModel? sourceTab = ActiveTab;
		if (sourceTab is not null && sourceTab.Entries.Length > 0) {
			for (int i = 0; i < sourceTab.Entries.Length; i++) {
				FileEntry candidate = sourceTab.Entries[i];
				if (candidate.ToLocation() == canonical
					|| (!string.IsNullOrEmpty(canonical.Path)
						&& string.Equals(candidate.FullPath, canonical.Path, StringComparison.OrdinalIgnoreCase))) {
					pending = TryCreatePendingEnteredMemory(sourceTab, candidate.FullPath);
					break;
				}
			}
		}
		return OpenNewTab(canonical, activate: activate, pendingEnteredMemory: pending);
	}

	public ExplorerTabViewModel OpenEntryInNewTab(FileEntry entry, ExplorerLocation targetLocation, bool activate = true) {
		PendingEnteredItemMemory? pending = TryCreatePendingEnteredMemory(ActiveTab, entry.FullPath);
		return OpenNewTab(targetLocation, activate: activate, pendingEnteredMemory: pending);
	}

	public void OpenEntryInNewWindow(FileEntry entry, ExplorerLocation targetLocation) {
		PendingEnteredItemMemory? pending = TryCreatePendingEnteredMemory(ActiveTab, entry.FullPath);
		bool accessible = targetLocation.Kind == LocationKind.LocalPath
			? Directory.Exists(targetLocation.Path)
			: (!targetLocation.IsArchiveLocation || File.Exists(targetLocation.Path));
		if (accessible) {
			CommitEnteredItemMemory(pending);
		}
		_ = ExplorerWindowManager.Instance.CreateAndShowWindow(targetLocation.AddressText);
	}

	public ExplorerTabViewModel OpenNewTabFromTreeNode(ExplorerLocation location, bool fromQuickAccessBranch) {
		if (!fromQuickAccessBranch) {
			return OpenNewTab(location, activate: true);
		}

		FolderTreeController sourceTree = TreeController;
		ExplorerTabViewModel created = OpenNewTab(
			location,
			activate: false,
			syncTreeOnLoad: false
		);
		if (IsIndependentTreePerTab) {
			created.TreeController.CloneFullStateFrom(sourceTree);
			_ = created.TreeController.TrySelectQuickAccessPinOrLoadedDescendant(location);
			created.HasTreeSyncedOnce = true;
		}
		ActivateTab(created);
		return created;
	}

	public ExplorerLocation ResolveLocateInTreeTargetLocation() {
		ExplorerTabViewModel? tab = ActiveTab;
		if (tab is null) {
			return ExplorerLocation.ThisPc;
		}

		List<FileEntry> selected = tab.SelectionModel.GetSelectedEntries(tab.Entries);
		if (selected.Count > 0) {
			FileEntry primary = selected[0];
			int focusedIdx = tab.SelectionModel.FocusedIndex;
			if ((uint)focusedIdx < (uint)tab.Entries.Length && tab.SelectionModel.IsSelected(focusedIdx)) {
				primary = tab.Entries[focusedIdx];
			}

			if (!string.IsNullOrWhiteSpace(primary.FullPath)) {
				if (ExplorerLocation.TryParseArchiveVirtualPath(primary.FullPath, out string archFile, out _)) {
					string? archHostDir = Path.GetDirectoryName(archFile);
					if (!string.IsNullOrWhiteSpace(archHostDir)) {
						return ExplorerLocation.FromLocalPath(archHostDir);
					}
				} else if (primary.IsDirectoryLike) {
					return primary.ToLocation();
				} else {
					string? parentDir = Path.GetDirectoryName(primary.FullPath);
					if (!string.IsNullOrWhiteSpace(parentDir)) {
						return ExplorerLocation.FromLocalPath(parentDir);
					}
				}
			}
		}

		if (tab.IsShowingSearchResults && !string.IsNullOrWhiteSpace(tab.SearchRootPath)) {
			return ResolveInputToDirectoryLocation(tab.SearchRootPath, out _);
		}

		return tab.CurrentLocation;
	}

	public Task LocateSelectedOrCurrentInTreeAsync() {
		if (ActiveTab is null) {
			return Task.CompletedTask;
		}
		ExplorerLocation targetLoc = ResolveLocateInTreeTargetLocation();
		return LocateSpecificLocationInTreeAsync(targetLoc, ActiveTab);
	}

	public async Task LocateSpecificLocationInTreeAsync(ExplorerLocation targetLocation, ExplorerTabViewModel? ownerTab = null) {
		if (ownerTab is not null && !ReferenceEquals(ownerTab, ActiveTab) && Tabs.Contains(ownerTab)) {
			ActivateTab(ownerTab);
		}

		TreeFocusRequested?.Invoke();
		FolderTreeNode? located = await TreeController.LocateInRealTreeAsync(targetLocation);
		ActiveTab?.HasTreeSyncedOnce = true;
		if (located is not null) {
			TreeFocusRequested?.Invoke();
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.TabVm_LocatedInTreeFormat, located.Title);
		}
	}

	public void ActivateTab(ExplorerTabViewModel? tab) {
		if (tab is null || ReferenceEquals(tab, ActiveTab) || !Tabs.Contains(tab)) {
			return;
		}
		ActivateTabCore(tab, triggerLoadIfNeeded: true, syncTree: true);
		SaveTabsAndColumnsToSession();
	}

	private void ActivateTabCore(ExplorerTabViewModel tab, bool triggerLoadIfNeeded, bool syncTree) {
		bool wasNoActiveTab = ActiveTab is null;
		if (ActiveTab is not null && !ReferenceEquals(ActiveTab, tab)) {
			previousActiveTabId = ActiveTab.Id;
		}
		CancelInlineRenameRequested?.Invoke();
		CaptureOutgoingScrollOffsets();
		DetachActiveTabSubscriptions(ActiveTab);

		foreach (ExplorerTabViewModel item in Tabs) {
			item.IsActive = ReferenceEquals(item, tab);
		}

		ActiveTab = tab;
		AttachActiveTabSubscriptions(tab);
		RaisePropertyChanged(nameof(TreeController));
		if (wasNoActiveTab) {
			RaiseActiveTabPresenceChanged();
			PreviewPaneLayoutChanged?.Invoke();
		}

		bool effectiveSyncTree = syncTree && (!IsIndependentTreePerTab || !tab.HasTreeSyncedOnce);
		if (triggerLoadIfNeeded && !tab.HasLoadedOnce) {
			SyncActiveTabHeaderOnly(tab);
			_ = NavigateTabAsync(tab, tab.CurrentLocation, recordHistory: false, syncTree: true, clearPendingTreeSnapshot: false);
		} else {
			SyncActiveTabStateToWorkspace(tab, effectiveSyncTree);
		}

		RefreshTabCloseButtonsVisibility();
		int activeIdx = Tabs.IndexOf(tab);
		if (activeIdx >= 0) {
			ActiveTabIndexChanged?.Invoke(activeIdx);
		}
	}

	public void CloseTab(ExplorerTabViewModel? tab) {
		if (tab is null || tab.IsClosing || !Tabs.Contains(tab)) {
			return;
		}

		if (tab.IsLocked) {
			StatusMetricsText = AppStrings.Tab_Tooltip_TabIsLocked;
			return;
		}

		int liveTabCount = 0;
		for (int i = 0; i < Tabs.Count; i++) {
			if (!Tabs[i].IsClosing) {
				liveTabCount++;
			}
		}

		if (liveTabCount <= 1) {
			LastTabCloseBehavior behavior = AppSettingsService.Instance.Model.LastTabCloseBehavior;
			if (!Enum.IsDefined(behavior)) {
				behavior = LastTabCloseBehavior.ResetToThisPc;
			}

			string closedTitle = tab.Title;
			if (!IsBlankThisPcTab(tab)) {
				CaptureOutgoingScrollOffsets();
			}

			if (behavior == LastTabCloseBehavior.CloseWindow) {
				_ = PushClosedTabSnapshot(tab, 0);
				tab.IsClosing = true;
				EnterNoOpenTabsState(tab);
				if (Tabs.Remove(tab)) {
					tab.Dispose();
				}
				SaveTabsAndColumnsToSession();
				RequestWindowClose?.Invoke();
				return;
			}

			if (behavior == LastTabCloseBehavior.ShowWelcomePage) {
				bool recordedWelcomeClose = PushClosedTabSnapshot(tab, 0);
				tab.IsClosing = true;
				EnterNoOpenTabsState(tab);

				Action<ExplorerTabViewModel, Action>? welcomeAnimator = AnimateTabCloseRequested;
				if (welcomeAnimator is not null && AppSettingsService.Instance.Model.TabAnimationStyle != TabAnimationStyle.None) {
					SaveTabsAndColumnsToSession();
					welcomeAnimator(tab, () => FinalizeClosingTabRemoval(tab));
				} else {
					FinalizeClosingTabRemoval(tab);
				}

				if (recordedWelcomeClose) {
					PublishUndoToast(
						LocalizationManager.FormatText(AppStrings.TabVm_ClosedSingleFormat, closedTitle),
						IconNameEnum.TabDesktop_Regular,
						() => {
							RestoreClosedTabsBatch(1);
							return Task.CompletedTask;
						}
					);
				}
				return;
			}

			// 默认策略：关闭最后一个标签页时不退出窗口，自动重置回“此电脑”
			bool recordedClosed = PushClosedTabSnapshot(tab, 0);
			tab.History.Clear();
			tab.PendingTreeSnapshot = null;
			tab.CustomTitle = null;
			if (IsIndependentTreePerTab) {
				tab.TreeController.ResetToThisPcClean(GetDriveDonorController());
				tab.HasTreeSyncedOnce = true;
			}
			UpdateNavigationCommandStates();
			_ = NavigateTabAsync(tab, ExplorerLocation.ThisPc, recordHistory: false, syncTree: !IsIndependentTreePerTab);
			RefreshTabCloseButtonsVisibility();
			SaveTabsAndColumnsToSession();
			if (recordedClosed) {
				PublishUndoToast(
					LocalizationManager.FormatText(AppStrings.TabVm_ClosedSingleFormat, closedTitle),
					IconNameEnum.TabDesktop_Regular,
					() => {
						RestoreClosedTabsBatch(1);
						return Task.CompletedTask;
					}
				);
			}
			return;
		}

		int idx = Tabs.IndexOf(tab);
		string closedTabTitle = tab.Title;
		bool wasActive = ReferenceEquals(tab, ActiveTab);
		if (wasActive) {
			CaptureOutgoingScrollOffsets();
		}
		bool recordedTab = PushClosedTabSnapshot(tab, idx);
		tab.IsClosing = true;

		if (wasActive) {
			DetachActiveTabSubscriptions(tab);
			ActiveTab = null;
			ExplorerTabViewModel? nextTab = FindNearestLiveTab(idx);
			if (nextTab is not null) {
				ActivateTabCore(nextTab, triggerLoadIfNeeded: true, syncTree: true);
			}
		}

		RefreshTabCloseButtonsVisibility();
		Action<ExplorerTabViewModel, Action>? animator = AnimateTabCloseRequested;
		if (animator is not null && AppSettingsService.Instance.Model.TabAnimationStyle != TabAnimationStyle.None) {
			SaveTabsAndColumnsToSession();
			animator(tab, () => FinalizeClosingTabRemoval(tab));
		} else {
			FinalizeClosingTabRemoval(tab);
		}

		if (recordedTab) {
			PublishUndoToast(
				LocalizationManager.FormatText(AppStrings.TabVm_ClosedSingleFormat, closedTabTitle),
				IconNameEnum.TabDesktop_Regular,
				() => {
					RestoreClosedTabsBatch(1);
					return Task.CompletedTask;
				}
			);
		}
	}

	private ExplorerTabViewModel? FindNearestLiveTab(int removedIndex) {
		for (int i = removedIndex + 1; i < Tabs.Count; i++) {
			if (!Tabs[i].IsClosing) {
				return Tabs[i];
			}
		}
		for (int i = removedIndex - 1; i >= 0; i--) {
			if (!Tabs[i].IsClosing) {
				return Tabs[i];
			}
		}
		return null;
	}

	private void FinalizeClosingTabRemoval(ExplorerTabViewModel tab) {
		if (Tabs.Remove(tab)) {
			tab.Dispose();
			RefreshTabCloseButtonsVisibility();
			SaveTabsAndColumnsToSession();
		}
	}

	public void FinalizeAllClosingTabsImmediately() {
		List<ExplorerTabViewModel>? closing = null;
		for (int i = 0; i < Tabs.Count; i++) {
			if (Tabs[i].IsClosing) {
				closing ??= [];
				closing.Add(Tabs[i]);
			}
		}
		if (closing is not null) {
			for (int i = 0; i < closing.Count; i++) {
				if (Tabs.Remove(closing[i])) {
					closing[i].Dispose();
				}
			}
		}
	}

	public void DuplicateTab(ExplorerTabViewModel? sourceTab) {
		if (sourceTab is null) {
			return;
		}
		int idx = Tabs.IndexOf(sourceTab);
		int insertPos = idx >= 0 ? idx + 1 : Tabs.Count;
		bool cloneIndependentTree = IsIndependentTreePerTab && sourceTab.HasTreeSyncedOnce;

		if (sourceTab.IsDedicatedSearchTab || sourceTab.IsShowingSearchResults) {
			ExplorerTabViewModel dupSearch = new(sourceTab.CurrentLocation, isLocked: false) {
				IsDedicatedSearchTab = true,
				IsRecursiveSearchMode = true,
				IsShowingSearchResults = true,
				IsSearchWorkbenchExpanded = sourceTab.IsSearchWorkbenchExpanded,
				HasLoadedOnce = true,
				SearchRootPath = sourceTab.SearchRootPath ?? (sourceTab.CurrentLocation.IsArchiveLocation ? sourceTab.CurrentLocation.AddressText : sourceTab.CurrentLocation.Path),
				FilterOrSearchQuery = sourceTab.FilterOrSearchQuery,
				PendingSearchInputText = sourceTab.PendingSearchInputText ?? sourceTab.FilterOrSearchQuery,
				SearchFilterProfile = sourceTab.SearchFilterProfile,
				LastExecutedSearchFilterProfile = sourceTab.LastExecutedSearchFilterProfile,
				ActiveSearchMatcher = sourceTab.ActiveSearchMatcher,
				EmptyMessage = sourceTab.EmptyMessage,
				FilterOrSearchStatusBadge = sourceTab.FilterOrSearchStatusBadge,
				StatusSummaryText = LocalizationManager.FormatText(AppStrings.Search_MatchedCountFormat, sourceTab.Entries.Length.ToString("N0")),
			};
			dupSearch.ApplyViewStateSnapshot(sourceTab.ExportViewStateSnapshot(), activateBranchMetadata: false);
			if (GetDriveDonorController() is FolderTreeController donor) {
				dupSearch.TreeController.SeedTopLevelFrom(donor);
			}
			if (cloneIndependentTree) {
				dupSearch.TreeController.CloneFullStateFrom(sourceTab.TreeController);
				dupSearch.HasTreeSyncedOnce = true;
			}
			FileEntry[] copiedEntries = [.. sourceTab.Entries];
			dupSearch.SearchBuffer.AddRange(sourceTab.SearchBuffer.Count > 0 ? sourceTab.SearchBuffer : copiedEntries);
			ApplyGroupingToTabEntries(dupSearch, copiedEntries);
			HashSet<string> selPaths = sourceTab.SelectionModel.CaptureSelectedPaths(sourceTab.Entries, out string? focusPath);
			dupSearch.SelectionModel.RestoreByPaths(dupSearch.Entries, selPaths, focusPath);
			dupSearch.RefreshTabVisualIdentity();
			dupSearch.MarkAnimateEnter();
			Tabs.Insert(insertPos, dupSearch);
			ActivateTab(dupSearch);
			return;
		}

		ExplorerTabViewModel dup = OpenNewTab(
			sourceTab.CurrentLocation,
			activate: false,
			insertIndex: insertPos,
			sortOptions: sourceTab.SortOptions,
			selectChildFullPath: sourceTab.GetFocusedItemPath(),
			viewMode: sourceTab.ViewMode,
			syncTreeOnLoad: !cloneIndependentTree
		);
		if (cloneIndependentTree) {
			dup.TreeController.CloneFullStateFrom(sourceTab.TreeController);
			dup.HasTreeSyncedOnce = true;
		}
		dup.ApplyViewStateSnapshot(sourceTab.ExportViewStateSnapshot(), activateBranchMetadata: true);
		dup.MatchedFolderViewRuleId = sourceTab.MatchedFolderViewRuleId;
		dup.MatchedFolderViewRuleTitle = sourceTab.MatchedFolderViewRuleTitle;
		dup.LastProfileLocation = sourceTab.CurrentLocation;
		dup.SearchFilterProfile = sourceTab.SearchFilterProfile;
		if (dup.IsBranchViewActive) {
			_ = RunBranchScanAsync(dup);
		}
		ActivateTab(dup);
	}

	public void ToggleTabLock(ExplorerTabViewModel? tab) {
		if (tab is null) {
			return;
		}
		tab.IsLocked = !tab.IsLocked;
		RefreshTabCloseButtonsVisibility();
		SaveTabsAndColumnsToSession();
	}

	public void CloseOtherTabs(ExplorerTabViewModel? keepTab) {
		if (keepTab is null || !Tabs.Contains(keepTab)) {
			return;
		}

		List<ExplorerTabViewModel> toClose = [];
		foreach (ExplorerTabViewModel t in Tabs) {
			if (!ReferenceEquals(t, keepTab) && !t.IsLocked) {
				toClose.Add(t);
			}
		}

		if (toClose.Count == 0) {
			return;
		}

		if (!ReferenceEquals(ActiveTab, keepTab)) {
			ActivateTabCore(keepTab, triggerLoadIfNeeded: true, syncTree: true);
		}

		int recordedOtherCount = 0;
		foreach (ExplorerTabViewModel victim in toClose) {
			int victimIdx = Tabs.IndexOf(victim);
			if (PushClosedTabSnapshot(victim, victimIdx >= 0 ? victimIdx : Tabs.Count)) {
				recordedOtherCount++;
			}
			_ = Tabs.Remove(victim);
			victim.Dispose();
		}

		RefreshTabCloseButtonsVisibility();
		SaveTabsAndColumnsToSession();
		if (recordedOtherCount > 0) {
			int closedOtherCount = toClose.Count;
			string closedOtherMsg = closedOtherCount == 1
				? LocalizationManager.FormatText(AppStrings.TabVm_ClosedSingleFormat, toClose[0].Title)
				: LocalizationManager.FormatText(AppStrings.TabVm_ClosedOthersFormat, closedOtherCount);
			PublishUndoToast(
				closedOtherMsg,
				IconNameEnum.TabDesktop_Regular,
				() => {
					RestoreClosedTabsBatch(recordedOtherCount);
					return Task.CompletedTask;
				}
			);
		}
	}

	public void CloseTabsToRight(ExplorerTabViewModel? pivotTab) {
		if (pivotTab is null) {
			return;
		}
		int pivotIdx = Tabs.IndexOf(pivotTab);
		if (pivotIdx < 0 || pivotIdx >= Tabs.Count - 1) {
			return;
		}

		List<ExplorerTabViewModel> toClose = [];
		for (int i = Tabs.Count - 1; i > pivotIdx; i--) {
			if (!Tabs[i].IsLocked) {
				toClose.Add(Tabs[i]);
			}
		}

		if (toClose.Count == 0) {
			return;
		}

		ExplorerTabViewModel? previouslyActiveRight = ActiveTab is not null && toClose.Contains(ActiveTab) ? ActiveTab : null;
		if (previouslyActiveRight is not null) {
			CaptureOutgoingScrollOffsets();
			ActivateTabCore(pivotTab, triggerLoadIfNeeded: true, syncTree: true);
		}

		int recordedRightCount = 0;
		foreach (ExplorerTabViewModel victim in toClose) {
			if (ReferenceEquals(victim, previouslyActiveRight)) {
				continue;
			}
			int victimIdx = Tabs.IndexOf(victim);
			if (PushClosedTabSnapshot(victim, victimIdx >= 0 ? victimIdx : Tabs.Count)) {
				recordedRightCount++;
			}
			_ = Tabs.Remove(victim);
			victim.Dispose();
		}
		if (previouslyActiveRight is not null) {
			int activeVictimIdx = Tabs.IndexOf(previouslyActiveRight);
			if (PushClosedTabSnapshot(previouslyActiveRight, activeVictimIdx >= 0 ? activeVictimIdx : Tabs.Count)) {
				recordedRightCount++;
			}
			_ = Tabs.Remove(previouslyActiveRight);
			previouslyActiveRight.Dispose();
		}

		RefreshTabCloseButtonsVisibility();
		SaveTabsAndColumnsToSession();
		int closedRightCount = toClose.Count;
		if (recordedRightCount > 0) {
			PublishUndoToast(
				LocalizationManager.FormatText(AppStrings.TabVm_ClosedRightFormat, closedRightCount),
				IconNameEnum.TabDesktop_Regular,
				() => {
					RestoreClosedTabsBatch(recordedRightCount);
					return Task.CompletedTask;
				}
			);
		}
	}

	public void CloseTabsToLeft(ExplorerTabViewModel? pivotTab) {
		if (pivotTab is null) {
			return;
		}
		int pivotIdx = Tabs.IndexOf(pivotTab);
		if (pivotIdx <= 0) {
			return;
		}

		List<ExplorerTabViewModel> toClose = [];
		for (int i = 0; i < pivotIdx; i++) {
			if (!Tabs[i].IsLocked) {
				toClose.Add(Tabs[i]);
			}
		}

		if (toClose.Count == 0) {
			return;
		}

		ExplorerTabViewModel? previouslyActiveLeft = ActiveTab is not null && toClose.Contains(ActiveTab) ? ActiveTab : null;
		if (previouslyActiveLeft is not null) {
			CaptureOutgoingScrollOffsets();
			ActivateTabCore(pivotTab, triggerLoadIfNeeded: true, syncTree: true);
		}

		int recordedLeftCount = 0;
		foreach (ExplorerTabViewModel victim in toClose) {
			if (ReferenceEquals(victim, previouslyActiveLeft)) {
				continue;
			}
			int victimIdx = Tabs.IndexOf(victim);
			if (PushClosedTabSnapshot(victim, victimIdx >= 0 ? victimIdx : 0)) {
				recordedLeftCount++;
			}
			_ = Tabs.Remove(victim);
			victim.Dispose();
		}
		if (previouslyActiveLeft is not null) {
			int activeVictimIdx = Tabs.IndexOf(previouslyActiveLeft);
			if (PushClosedTabSnapshot(previouslyActiveLeft, activeVictimIdx >= 0 ? activeVictimIdx : 0)) {
				recordedLeftCount++;
			}
			_ = Tabs.Remove(previouslyActiveLeft);
			previouslyActiveLeft.Dispose();
		}

		RefreshTabCloseButtonsVisibility();
		SaveTabsAndColumnsToSession();
		int closedLeftCount = toClose.Count;
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.TabVm_ClosedLeftFormat, closedLeftCount);
		if (recordedLeftCount > 0) {
			PublishUndoToast(
				LocalizationManager.FormatText(AppStrings.TabVm_ClosedLeftFormat, closedLeftCount),
				IconNameEnum.TabDesktop_Regular,
				() => {
					RestoreClosedTabsBatch(recordedLeftCount);
					return Task.CompletedTask;
				}
			);
		}
	}

	public void CloseAllUnlockedTabs() {
		List<ExplorerTabViewModel> toClose = [];
		ExplorerTabViewModel? keepFallback = null;
		foreach (ExplorerTabViewModel t in Tabs) {
			if (!t.IsLocked) {
				toClose.Add(t);
			} else {
				keepFallback ??= t;
			}
		}

		if (toClose.Count == 0) {
			return;
		}

		if (keepFallback is null) {
			// 全部未锁定时，按「关闭最后一个标签页」策略统一处理
			ExplorerTabViewModel survivor = ActiveTab ?? Tabs[0];
			int recordedExtra = 0;
			for (int i = Tabs.Count - 1; i >= 0; i--) {
				ExplorerTabViewModel t = Tabs[i];
				if (!ReferenceEquals(t, survivor)) {
					if (PushClosedTabSnapshot(t, i)) {
						recordedExtra++;
					}
					_ = Tabs.Remove(t);
					t.Dispose();
				}
			}
			bool survivorRecorded = !IsBlankThisPcTab(survivor);
			LastTabCloseBehavior lastBehavior = AppSettingsService.Instance.Model.LastTabCloseBehavior;
			CloseTab(survivor);
			int totalRecorded = recordedExtra + (survivorRecorded ? 1 : 0);
			if (totalRecorded > 1 && lastBehavior != LastTabCloseBehavior.CloseWindow) {
				PublishUndoToast(
					LocalizationManager.FormatText(AppStrings.TabVm_ClosedUnlockedFormat, totalRecorded),
					IconNameEnum.TabDesktop_Regular,
					() => {
						RestoreClosedTabsBatch(totalRecorded);
						return Task.CompletedTask;
					}
				);
			}
			return;
		}

		ExplorerTabViewModel? previouslyActiveAll = ActiveTab is not null && toClose.Contains(ActiveTab) ? ActiveTab : null;
		if (previouslyActiveAll is not null) {
			CaptureOutgoingScrollOffsets();
			ActivateTabCore(keepFallback, triggerLoadIfNeeded: true, syncTree: true);
		}

		int recordedAllCount = 0;
		foreach (ExplorerTabViewModel victim in toClose) {
			if (ReferenceEquals(victim, previouslyActiveAll)) {
				continue;
			}
			int victimIdx = Tabs.IndexOf(victim);
			if (PushClosedTabSnapshot(victim, victimIdx >= 0 ? victimIdx : Tabs.Count)) {
				recordedAllCount++;
			}
			_ = Tabs.Remove(victim);
			victim.Dispose();
		}
		if (previouslyActiveAll is not null) {
			int activeVictimIdx = Tabs.IndexOf(previouslyActiveAll);
			if (PushClosedTabSnapshot(previouslyActiveAll, activeVictimIdx >= 0 ? activeVictimIdx : Tabs.Count)) {
				recordedAllCount++;
			}
			_ = Tabs.Remove(previouslyActiveAll);
			previouslyActiveAll.Dispose();
		}

		RefreshTabCloseButtonsVisibility();
		SaveTabsAndColumnsToSession();
		int closedAllCount = toClose.Count;
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.TabVm_ClosedUnlockedFormat, closedAllCount);
		if (recordedAllCount > 0) {
			PublishUndoToast(
				LocalizationManager.FormatText(AppStrings.TabVm_ClosedUnlockedFormat, closedAllCount),
				IconNameEnum.TabDesktop_Regular,
				() => {
					RestoreClosedTabsBatch(recordedAllCount);
					return Task.CompletedTask;
				}
			);
		}
	}

	public int CloseDuplicatePathTabs() {
		if (Tabs.Count <= 1) {
			return 0;
		}

		Dictionary<string, ExplorerTabViewModel> keeperByAddress = new(StringComparer.OrdinalIgnoreCase);
		// 先保护已锁定与当前活跃标签页
		foreach (ExplorerTabViewModel t in Tabs) {
			if (t.IsLocked) {
				keeperByAddress.TryAdd(t.CurrentLocation.AddressText, t);
			}
		}
		if (ActiveTab is not null) {
			keeperByAddress.TryAdd(ActiveTab.CurrentLocation.AddressText, ActiveTab);
		}

		List<ExplorerTabViewModel> toClose = [];
		foreach (ExplorerTabViewModel t in Tabs) {
			string key = t.CurrentLocation.AddressText;
			if (!keeperByAddress.TryGetValue(key, out ExplorerTabViewModel? keeper)) {
				keeperByAddress[key] = t;
			} else if (!ReferenceEquals(t, keeper) && !t.IsLocked) {
				toClose.Add(t);
			}
		}

		if (toClose.Count == 0) {
			StatusMetricsText = AppStrings.TabVm_NoDuplicatesToClose;
			return 0;
		}

		int recordedDupCount = 0;
		foreach (ExplorerTabViewModel victim in toClose) {
			int victimIdx = Tabs.IndexOf(victim);
			if (PushClosedTabSnapshot(victim, victimIdx >= 0 ? victimIdx : Tabs.Count)) {
				recordedDupCount++;
			}
			_ = Tabs.Remove(victim);
			victim.Dispose();
		}

		RefreshTabCloseButtonsVisibility();
		SaveTabsAndColumnsToSession();
		int closedDupCount = toClose.Count;
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.TabVm_ClosedDuplicatesFormat, closedDupCount);
		if (recordedDupCount > 0) {
			PublishUndoToast(
				LocalizationManager.FormatText(AppStrings.TabVm_ClosedDuplicatesFormat, closedDupCount),
				IconNameEnum.TabDesktop_Regular,
				() => {
					RestoreClosedTabsBatch(recordedDupCount);
					return Task.CompletedTask;
				}
			);
		}
		return closedDupCount;
	}

	public void MoveTabByDelta(ExplorerTabViewModel? tab, int delta) {
		ExplorerTabViewModel? target = tab ?? ActiveTab;
		if (target is null || delta == 0 || Tabs.Count <= 1) {
			return;
		}
		int idx = Tabs.IndexOf(target);
		if (idx < 0) {
			return;
		}
		int nextIdx = Math.Clamp(idx + (delta > 0 ? 1 : -1), 0, Tabs.Count - 1);
		if (nextIdx != idx) {
			ReorderTab(idx, nextIdx);
		}
	}

	public void ActivateFirstTab() {
		if (Tabs.Count > 0) {
			ActivateTab(Tabs[0]);
		}
	}

	public void ActivateLastTab() {
		if (Tabs.Count > 0) {
			ActivateTab(Tabs[^1]);
		}
	}

	public void ActivateLastActiveTab() {
		if (previousActiveTabId is not Guid prevId) {
			return;
		}
		foreach (ExplorerTabViewModel t in Tabs) {
			if (t.Id == prevId) {
				ActivateTab(t);
				return;
			}
		}
	}

	public void PromptRenameTabAlias(ExplorerTabViewModel? tab) {
		ExplorerTabViewModel? target = tab ?? ActiveTab;
		if (target is null) {
			return;
		}

		TextPromptDialogParameter param = new(
			DialogTitle: AppStrings.Shortcut_Title_TabRenameAlias,
			PromptLabel: LocalizationManager.FormatText(AppStrings.TabVm_Dialog_RenameAliasPromptFormat, target.CurrentLocation.GetSmartTabTitle()),
			InitialText: target.HasCustomTitle ? target.CustomTitle! : target.CurrentLocation.GetSmartTabTitle(),
			ConfirmButtonText: AppStrings.Common_Ok
		);

		if (!DialogHost.ShowOKCancel<TextPromptDialog>(this, param)) {
			return;
		}

		string? nextAlias = string.IsNullOrWhiteSpace(param.ResultText) ? null : param.ResultText.Trim();
		target.CustomTitle = nextAlias;
		if (ReferenceEquals(target, ActiveTab)) {
			CurrentTabTitle = target.Title;
		}
		RefreshTabCloseButtonsVisibility();
		SaveTabsAndColumnsToSession();
	}

	public void ClearTabAlias(ExplorerTabViewModel? tab) {
		ExplorerTabViewModel? target = tab ?? ActiveTab;
		if (target is null || !target.HasCustomTitle) {
			return;
		}
		target.CustomTitle = null;
		if (ReferenceEquals(target, ActiveTab)) {
			CurrentTabTitle = target.Title;
		}
		RefreshTabCloseButtonsVisibility();
		SaveTabsAndColumnsToSession();
	}

	public void ToggleBranchViewForTab(ExplorerTabViewModel? tab) {
		ExplorerTabViewModel? target = tab ?? ActiveTab;
		if (target is null) {
			return;
		}
		if (!ReferenceEquals(target, ActiveTab)) {
			ActivateTab(target);
		}
		if (ToggleBranchViewCommand.CanExecute(null)) {
			ToggleBranchViewCommand.Execute(null);
		}
	}

	public void OpenTabDirectoryInTerminal(ExplorerTabViewModel? tab, TerminalKind? kindOverride = null) {
		ExplorerTabViewModel? target = tab ?? ActiveTab;
		string? dir = ResolveLocalDirectoryForTab(target);
		if (!string.IsNullOrEmpty(dir)) {
			OpenTerminalAt(dir, kindOverride ?? AppSettingsService.Instance.Model.DefaultTerminal);
		}
	}

	public string? ResolveTabLocalDirectoryPath(ExplorerTabViewModel? tab) => ResolveLocalDirectoryForTab(tab ?? ActiveTab);

	public void OpenTabDirectoryInSystemExplorer(ExplorerTabViewModel? tab) {
		ExplorerTabViewModel? target = tab ?? ActiveTab;
		if (target is null) {
			return;
		}
		OpenTabWithSelectionInSystemExplorer(target);
	}

	public void OpenTabInNewWindowCopy(ExplorerTabViewModel? tab) {
		ExplorerTabViewModel? target = tab ?? ActiveTab;
		if (target is null) {
			return;
		}
		if (ReferenceEquals(target, ActiveTab)) {
			CaptureOutgoingScrollOffsets();
		}
		_ = ExplorerWindowManager.Instance.CreateAndShowWindow(target.CurrentLocation.AddressText);
	}

	private static string? ResolveLocalDirectoryForTab(ExplorerTabViewModel? tab) {
		if (tab is null) {
			return null;
		}
		if (tab.CurrentLocation.Kind == LocationKind.LocalPath && !string.IsNullOrWhiteSpace(tab.CurrentLocation.Path)) {
			return tab.CurrentLocation.Path;
		}
		if (tab.CurrentLocation.IsArchiveLocation && !string.IsNullOrWhiteSpace(tab.CurrentLocation.Path)) {
			return Path.GetDirectoryName(tab.CurrentLocation.Path);
		}
		return null;
	}

	public bool CanRestoreClosedTab => closedTabsStack.Count > 0;

	public string? NextClosedTabTitle => closedTabsStack.Count > 0
		? (closedTabsStack[^1].IsDedicatedSearchTab && !string.IsNullOrWhiteSpace(closedTabsStack[^1].SearchQuery)
			? LocalizationManager.FormatText(AppStrings.Tab_SearchRootTitleFormat, closedTabsStack[^1].SearchQuery)
			: closedTabsStack[^1].Location.DisplayName)
		: null;

	private static bool IsBlankThisPcTab(ExplorerTabViewModel tab) =>
		tab.CurrentLocation.Kind == LocationKind.ThisPc
		&& !tab.IsDedicatedSearchTab
		&& !tab.IsShowingSearchResults
		&& !tab.History.CanGoBack
		&& !tab.History.CanGoForward
		&& !tab.HasCustomTitle;

	private static bool IsBlankThisPcSnapshot(ClosedTabSnapshot snap) =>
		snap.Location.Kind == LocationKind.ThisPc
		&& !snap.IsDedicatedSearchTab
		&& snap.BackHistory.Count == 0
		&& snap.ForwardHistory.Count == 0
		&& string.IsNullOrWhiteSpace(snap.CustomTitle);

	private ClosedTabSnapshot CreateClosedTabSnapshot(ExplorerTabViewModel victim, int originalIndex) {
		List<NavigationHistoryEntry> backCopy = [.. victim.History.BackStack];
		List<NavigationHistoryEntry> fwdCopy = [.. victim.History.ForwardStack];
		FolderTreeStateSnapshot? treeSnap = IsIndependentTreePerTab
			? (victim.PendingTreeSnapshot ?? (victim.HasTreeSyncedOnce ? victim.TreeController.ExportStateSnapshot() : null))
			: null;

		return new ClosedTabSnapshot(
			Location: victim.CurrentLocation,
			IsLocked: victim.IsLocked,
			SortOptions: victim.SortOptions,
			ViewMode: victim.ViewMode,
			OriginalIndex: Math.Max(0, originalIndex),
			FocusedItemPath: victim.GetFocusedItemPath(),
			VerticalScrollOffset: victim.VerticalScrollOffset,
			BackHistory: backCopy,
			ForwardHistory: fwdCopy,
			GroupOptions: victim.GroupOptions,
			ThumbnailCardSize: victim.ThumbnailCardSize,
			ThumbnailCardHeight: victim.ThumbnailCardHeight,
			ListFontSize: victim.ListFontSize,
			CustomTitle: victim.CustomTitle,
			SelectedItemPaths: victim.SelectionModel.SelectedCount > 1 ? victim.CaptureSelectedItemPathsCapped() : null,
			TreeSnapshot: treeSnap,
			IsDedicatedSearchTab: victim.IsDedicatedSearchTab,
			IsSearchWorkbenchExpanded: victim.IsSearchWorkbenchExpanded,
			SearchRootPath: victim.SearchRootPath,
			SearchQuery: victim.FilterOrSearchQuery,
			SearchFilterProfile: victim.SearchFilterProfile,
			CachedSearchEntries: victim.IsDedicatedSearchTab && victim.Entries.Length > 0 ? [.. victim.Entries] : null,
			SearchStatusBadge: victim.FilterOrSearchStatusBadge,
			SearchEmptyMessage: victim.EmptyMessage,
			ViewState: victim.ExportViewStateSnapshot()
		);
	}

	private void RaiseClosedTabStateChanged() {
		RaisePropertyChanged(nameof(CanRestoreClosedTab));
		RaisePropertyChanged(nameof(NextClosedTabTitle));
		RaisePropertyChanged(nameof(WelcomeRestoreTabVisibility));
		RaisePropertyChanged(nameof(WelcomeRestoreTabLabel));
		RestoreLastClosedTabCommand.RaiseCanExecuteChanged();
	}

	private bool PushClosedTabSnapshot(ExplorerTabViewModel victim, int originalIndex) {
		if (IsBlankThisPcTab(victim)) {
			return false;
		}

		if (closedTabsStack.Count >= MaxClosedTabSnapshots) {
			closedTabsStack.RemoveAt(0);
		}

		closedTabsStack.Add(CreateClosedTabSnapshot(victim, originalIndex));
		RaiseClosedTabStateChanged();
		return true;
	}

	internal List<ClosedTabSnapshot> ExportClosableSnapshotsForWindowClose() {
		CaptureOutgoingScrollOffsets();
		List<ClosedTabSnapshot> exported = [];
		foreach (ClosedTabSnapshot existing in closedTabsStack) {
			if (!IsBlankThisPcSnapshot(existing)) {
				exported.Add(existing);
			}
		}

		ExplorerTabViewModel? active = ActiveTab;
		for (int i = 0; i < Tabs.Count; i++) {
			ExplorerTabViewModel tab = Tabs[i];
			if (tab.IsClosing || ReferenceEquals(tab, active) || IsBlankThisPcTab(tab)) {
				continue;
			}
			exported.Add(CreateClosedTabSnapshot(tab, int.MaxValue));
		}

		if (active is not null && !active.IsClosing && !IsBlankThisPcTab(active)) {
			exported.Add(CreateClosedTabSnapshot(active, int.MaxValue));
		}

		return exported;
	}

	internal void AdoptClosedTabSnapshots(IReadOnlyList<ClosedTabSnapshot> incoming) {
		if (incoming is null || incoming.Count == 0) {
			return;
		}

		bool added = false;
		foreach (ClosedTabSnapshot snap in incoming) {
			if (IsBlankThisPcSnapshot(snap)) {
				continue;
			}
			if (closedTabsStack.Count >= MaxClosedTabSnapshots) {
				closedTabsStack.RemoveAt(0);
			}
			closedTabsStack.Add(snap);
			added = true;
		}

		if (added) {
			RaiseClosedTabStateChanged();
		}
	}

	public ExplorerTabViewModel? RestoreLastClosedTab() {
		while (closedTabsStack.Count > 0 && IsBlankThisPcSnapshot(closedTabsStack[^1])) {
			closedTabsStack.RemoveAt(closedTabsStack.Count - 1);
		}

		if (closedTabsStack.Count == 0) {
			RaiseClosedTabStateChanged();
			StatusMetricsText = AppStrings.TabVm_NoClosedTabToRestore;
			return null;
		}

		ClosedTabSnapshot snap = closedTabsStack[^1];
		closedTabsStack.RemoveAt(closedTabsStack.Count - 1);
		RaiseClosedTabStateChanged();

		ExplorerTabViewModel? singleBlankPlaceholder = (Tabs.Count == 1 && !Tabs[0].IsLocked && !Tabs[0].IsClosing && IsBlankThisPcTab(Tabs[0]))
			? Tabs[0]
			: null;
		int insertIdx = singleBlankPlaceholder is not null ? 0 : Math.Clamp(snap.OriginalIndex, 0, Tabs.Count);
		int snapThumbW = ThumbnailSizePresetModel.ClampDimension(snap.ThumbnailCardSize);
		ResolvedFolderViewProfile matched = FolderViewProfileService.Instance.ResolveProfile(snap.Location);
		ExplorerTabViewModel restored = new(snap.Location, snap.IsLocked, snap.SortOptions, snap.ViewMode) {
			GroupOptions = snap.GroupOptions,
			ThumbnailCardSize = snapThumbW,
			ThumbnailCardHeight = ThumbnailSizePresetModel.ResolveHeight(snapThumbW, snap.ThumbnailCardHeight),
			ListFontSize = NormalizeEvenFontSize(snap.ListFontSize),
			LastProfileLocation = snap.Location,
			CustomTitle = snap.CustomTitle,
		};
		if (snap.ViewState is TabViewStateSnapshot viewState) {
			restored.ApplyViewStateSnapshot(viewState, activateBranchMetadata: true);
			if (restored.DirectoryColumnSnapshots.Count == 0) {
				restored.DirectoryColumnSnapshots = FolderViewProfileService.CloneColumnSnapshots(matched.Columns);
			}
			if (restored.BranchColumnSnapshots.Count == 0) {
				restored.BranchColumnSnapshots = FolderViewProfileService.CloneColumnSnapshots(matched.BranchColumns);
			}
		} else {
			restored.DirectoryColumnSnapshots = FolderViewProfileService.CloneColumnSnapshots(matched.Columns);
			restored.BranchColumnSnapshots = FolderViewProfileService.CloneColumnSnapshots(matched.BranchColumns);
		}
		restored.MatchedFolderViewRuleId = matched.MatchedRule?.Id;
		restored.MatchedFolderViewRuleTitle = matched.MatchedRule?.GetDisplayTitle();
		restored.MarkAnimateEnter();
		restored.History.RestoreStacks(snap.BackHistory, snap.ForwardHistory);
		restored.PendingTreeSnapshot = snap.TreeSnapshot;
		if (GetDriveDonorController() is FolderTreeController donor) {
			restored.TreeController.SeedTopLevelFrom(donor);
		}

		Tabs.Insert(insertIdx, restored);
		if (snap.IsDedicatedSearchTab) {
			string q = snap.SearchQuery ?? string.Empty;
			RecursiveSearchFilterProfile prof = snap.SearchFilterProfile ?? RecursiveSearchFilterProfile.Default;
			restored.IsDedicatedSearchTab = true;
			restored.IsRecursiveSearchMode = true;
			restored.IsShowingSearchResults = true;
			restored.IsSearchWorkbenchExpanded = snap.IsSearchWorkbenchExpanded;
			restored.HasLoadedOnce = true;
			restored.SearchRootPath = snap.SearchRootPath ?? (snap.Location.IsArchiveLocation ? snap.Location.AddressText : snap.Location.Path);
			restored.FilterOrSearchQuery = q;
			restored.PendingSearchInputText = q;
			restored.SearchFilterProfile = prof;
			restored.LastExecutedSearchFilterProfile = prof;
			restored.ActiveSearchMatcher = q.Length > 0
				? new FileQueryMatcher(q, useRegex: prof.UseRegex, caseSensitive: prof.CaseSensitive)
				: FileQueryMatcher.Empty;
			FileEntry[] restoredEntries = snap.CachedSearchEntries ?? [];
			restored.SearchBuffer.AddRange(restoredEntries);
			ApplyGroupingToTabEntries(restored, restoredEntries);
			restored.EmptyMessage = !string.IsNullOrEmpty(snap.SearchEmptyMessage)
				? snap.SearchEmptyMessage
				: AppStrings.TabVm_Search_PromptRunAgain;
			restored.FilterOrSearchStatusBadge = snap.SearchStatusBadge ?? string.Empty;
			restored.StatusSummaryText = restoredEntries.Length > 0
				? LocalizationManager.FormatText(AppStrings.Search_MatchedCountFormat, restoredEntries.Length.ToString("N0"))
				: ((q.Length > 0 || prof.CanRunWithoutNameQuery) ? LocalizationManager.FormatText(AppStrings.Search_MatchedCountFormat, 0) : AppStrings.MainVm_Search_StatusAwaitingInput);
			if (restored.Entries.Length > 0) {
				HashSet<string> selSet = snap.SelectedItemPaths is not null
					? new HashSet<string>(snap.SelectedItemPaths, StringComparer.OrdinalIgnoreCase)
					: [];
				if (selSet.Count == 0 && !string.IsNullOrEmpty(snap.FocusedItemPath)) {
					_ = selSet.Add(snap.FocusedItemPath);
				}
				restored.SelectionModel.RestoreByPaths(restored.Entries, selSet, snap.FocusedItemPath);
			}
			restored.RefreshTabVisualIdentity();
			ActivateTabCore(restored, triggerLoadIfNeeded: false, syncTree: true);
			if (singleBlankPlaceholder is not null && Tabs.Remove(singleBlankPlaceholder)) {
				singleBlankPlaceholder.Dispose();
			}
			SaveTabsAndColumnsToSession();
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.TabVm_RestoredSearchTabFormat, restored.Title);
			return restored;
		}

		ActivateTabCore(restored, triggerLoadIfNeeded: false, syncTree: false);
		if (singleBlankPlaceholder is not null && Tabs.Remove(singleBlankPlaceholder)) {
			singleBlankPlaceholder.Dispose();
		}
		UpdateNavigationCommandStates();
		bool rememberSelection = AppSettingsService.Instance.Model.RememberFolderSelection;
		_ = NavigateTabAsync(
			restored,
			snap.Location,
			recordHistory: false,
			selectChildFullPath: rememberSelection ? snap.FocusedItemPath : null,
			restoreVerticalOffset: rememberSelection ? snap.VerticalScrollOffset : null,
			syncTree: true,
			multiSelectPaths: rememberSelection ? snap.SelectedItemPaths : null,
			clearPendingTreeSnapshot: false
		);

		SaveTabsAndColumnsToSession();
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.TabVm_RestoredTabFormat, snap.Location.AddressText);
		return restored;
	}

	public void MoveTabToNewWindow(ExplorerTabViewModel? tab) {
		if (tab is null || !Tabs.Contains(tab)) {
			return;
		}

		if (Tabs.Count <= 1) {
			CaptureOutgoingScrollOffsets();
			_ = ExplorerWindowManager.Instance.CreateAndShowWindow(tab.CurrentLocation.AddressText);
			return;
		}

		if (ReferenceEquals(tab, ActiveTab)) {
			CaptureOutgoingScrollOffsets();
		}

		int idx = Tabs.IndexOf(tab);
		bool wasActive = ReferenceEquals(tab, ActiveTab);
		if (wasActive) {
			DetachActiveTabSubscriptions(tab);
			ActiveTab = null;
		}

		_ = Tabs.Remove(tab);
		tab.IsActive = false;

		if (wasActive && Tabs.Count > 0) {
			int nextIdx = Math.Min(idx, Tabs.Count - 1);
			ActivateTabCore(Tabs[nextIdx], triggerLoadIfNeeded: true, syncTree: true);
		}

		RefreshTabCloseButtonsVisibility();
		SaveTabsAndColumnsToSession();
		_ = ExplorerWindowManager.Instance.CreateWindowFromTransferredTab(tab);
	}

	public void ReorderTab(int fromIndex, int toIndex) {
		if ((uint)fromIndex >= (uint)Tabs.Count || (uint)toIndex >= (uint)Tabs.Count || fromIndex == toIndex) {
			return;
		}
		Tabs.Move(fromIndex, toIndex);
		SaveTabsAndColumnsToSession();
	}

	public void SwitchRelativeTab(int delta) {
		if (Tabs.Count <= 1 || ActiveTab is null) {
			return;
		}
		int cur = Tabs.IndexOf(ActiveTab);
		if (cur < 0) {
			return;
		}
		int next = (cur + delta) % Tabs.Count;
		if (next < 0) {
			next += Tabs.Count;
		}
		ActivateTab(Tabs[next]);
	}

	public void ActivateTabByNumberShortcut(int digitOneToNine) {
		if (Tabs.Count == 0 || digitOneToNine < 1 || digitOneToNine > 9) {
			return;
		}
		int targetIdx = digitOneToNine == 9
			? Tabs.Count - 1
			: Math.Min(digitOneToNine - 1, Tabs.Count - 1);
		if (targetIdx < Tabs.Count) {
			ActivateTab(Tabs[targetIdx]);
		}
	}

	#endregion

	public TabWorkspaceSnapshotModel CaptureCurrentTabWorkspaceSnapshot(string workspaceName) {
		List<WorkspaceTabEntryModel> savedTabs = new(Tabs.Count);
		int activeIdx = 0;

		for (int i = 0; i < Tabs.Count; i++) {
			ExplorerTabViewModel t = Tabs[i];
			if (t.IsClosing) {
				continue;
			}
			if (ReferenceEquals(t, ActiveTab)) {
				activeIdx = savedTabs.Count;
			}
			TabViewStateSnapshot st = t.ExportViewStateSnapshot();
			savedTabs.Add(new WorkspaceTabEntryModel {
				Path = t.CurrentLocation.AddressText,
				IsLocked = t.IsLocked,
				SortColumn = st.SortOptions.Column,
				SortAscending = st.SortOptions.Ascending,
				ViewMode = st.ViewMode,
				GroupBy = st.GroupOptions.GroupBy,
				GroupAscending = st.GroupOptions.Ascending,
				ThumbnailCardSize = st.ThumbnailCardSize,
				ThumbnailCardHeight = st.ThumbnailCardHeight,
				WaterfallBaseSize = st.WaterfallBaseSize,
				WaterfallOrientation = st.WaterfallOrientation,
				WaterfallLabelMode = st.WaterfallLabelMode,
				ThumbnailStretchMode = st.ThumbnailStretchMode,
				ListFontSize = st.ListFontSize,
				CustomTitle = st.CustomTitle,
				IsBranchViewActive = st.IsBranchViewActive,
				BranchIncludeFolders = st.BranchIncludeFolders,
				BranchMaxDepth = st.BranchMaxDepth,
				BranchIncludeArchives = st.BranchIncludeArchives,
			});
		}

		return new TabWorkspaceSnapshotModel {
			Name = workspaceName.Trim(),
			ActiveTabIndex = activeIdx,
			Tabs = savedTabs,
		};
	}

	public void PromptSaveCurrentWorkspace() {
		string suggestedName = ActiveTab is not null && ActiveTab.CurrentLocation.Kind == LocationKind.LocalPath
			? LocalizationManager.FormatText(AppStrings.Workspace_DefaultNamedFormat, Path.GetFileName(ActiveTab.CurrentLocation.Path) switch { { Length: > 0 } n => n, _ => ActiveTab.Title })
			: LocalizationManager.FormatText(AppStrings.Workspace_DefaultCountFormat, Tabs.Count);

		TextPromptDialogParameter param = new(
			DialogTitle: AppStrings.Workspace_Dialog_SaveTitle,
			PromptLabel: LocalizationManager.FormatText(AppStrings.Workspace_Dialog_SavePromptFormat, Tabs.Count),
			InitialText: suggestedName,
			ConfirmButtonText: AppStrings.Workspace_Dialog_SaveConfirm
		);

		if (!DialogHost.ShowOKCancel<TextPromptDialog>(this, param) || string.IsNullOrWhiteSpace(param.ResultText)) {
			return;
		}

		SaveOrUpdateWorkspaceSnapshot(param.ResultText);
	}

	public void SaveOrUpdateWorkspaceSnapshot(string workspaceName) {
		TabWorkspaceSnapshotModel snap = CaptureCurrentTabWorkspaceSnapshot(workspaceName);
		List<TabWorkspaceSnapshotModel> list = AppSettingsService.Instance.Model.SavedTabWorkspaces;

		int existingIdx = -1;
		for (int i = 0; i < list.Count; i++) {
			if (string.Equals(list[i].Name, snap.Name, StringComparison.OrdinalIgnoreCase)) {
				existingIdx = i;
				break;
			}
		}

		if (existingIdx >= 0) {
			list[existingIdx] = snap;
		} else {
			list.Add(snap);
		}

		AppSettingsService.Instance.SaveAndNotify();
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.Workspace_Status_SavedFormat, snap.Name, snap.Tabs.Count);
	}

	public void DeleteWorkspaceSnapshot(TabWorkspaceSnapshotModel workspace) {
		if (workspace is null) {
			return;
		}
		List<TabWorkspaceSnapshotModel> list = AppSettingsService.Instance.Model.SavedTabWorkspaces;
		for (int i = list.Count - 1; i >= 0; i--) {
			if (string.Equals(list[i].Name, workspace.Name, StringComparison.OrdinalIgnoreCase)) {
				list.RemoveAt(i);
			}
		}
		AppSettingsService.Instance.SaveAndNotify();
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.Workspace_Status_DeletedFormat, workspace.Name);
	}

	public async Task RestoreTabWorkspaceAsync(TabWorkspaceSnapshotModel workspace) {
		if (workspace is null || workspace.Tabs.Count == 0) {
			return;
		}

		CancelInlineRenameRequested?.Invoke();
		suppressSessionAutoSave = true;

		List<ExplorerTabViewModel> oldTabs = [.. Tabs];
		DetachActiveTabSubscriptions(ActiveTab);
		ActiveTab = null;
		Tabs.Clear();
		foreach (ExplorerTabViewModel old in oldTabs) {
			old.Dispose();
		}

		foreach (WorkspaceTabEntryModel entry in workspace.Tabs) {
			ExplorerLocation loc = ResolveInputToDirectoryLocation(entry.Path, out _);
			ExplorerTabViewModel restored = new(loc, entry.IsLocked);
			TabViewStateSnapshot wsState = new(
				ViewMode: entry.ViewMode,
				SortOptions: new FileSortOptions(entry.SortColumn, entry.SortAscending, FoldersFirst: true),
				GroupOptions: new FileGroupOptions(entry.GroupBy, entry.GroupAscending),
				ListFontSize: entry.ListFontSize > 0 ? entry.ListFontSize : 14,
				ThumbnailCardSize: entry.ThumbnailCardSize > 0 ? entry.ThumbnailCardSize : ThumbnailSizePresetModel.DefaultWidth,
				ThumbnailCardHeight: entry.ThumbnailCardHeight,
				WaterfallBaseSize: entry.WaterfallBaseSize,
				WaterfallOrientation: entry.WaterfallOrientation,
				WaterfallLabelMode: entry.WaterfallLabelMode,
				ThumbnailStretchMode: entry.ThumbnailStretchMode,
				HasExplicitThumbnailSizeOverride: false,
				HasExplicitThumbnailStretchOverride: false,
				HasExplicitWaterfallSizeOverride: false,
				HasExplicitWaterfallOptionsOverride: false,
				HasAdHocViewTweaks: entry.IsBranchViewActive,
				CustomTitle: entry.CustomTitle,
				IsBranchViewActive: entry.IsBranchViewActive,
				BranchIncludeFolders: entry.BranchIncludeFolders,
				BranchIncludeFoldersUserOverride: entry.IsBranchViewActive,
				BranchMaxDepth: entry.BranchMaxDepth,
				BranchIncludeArchives: entry.BranchIncludeArchives,
				LiveFilterQuery: null,
				DirectoryColumnSnapshots: [],
				ThisPcColumnSnapshots: [],
				BranchColumnSnapshots: []
			);
			restored.ApplyViewStateSnapshot(wsState, activateBranchMetadata: true);
			Tabs.Add(restored);
		}

		if (Tabs.Count == 0) {
			Tabs.Add(new ExplorerTabViewModel(ExplorerLocation.ThisPc));
		}

		int targetIdx = Math.Clamp(workspace.ActiveTabIndex, 0, Tabs.Count - 1);
		suppressSessionAutoSave = false;

		ExplorerTabViewModel targetTab = Tabs[targetIdx];
		ActivateTabCore(targetTab, triggerLoadIfNeeded: false, syncTree: false);
		SaveTabsAndColumnsToSession();
		await NavigateTabAsync(targetTab, targetTab.CurrentLocation, recordHistory: false, syncTree: true);
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.Workspace_Status_SwitchedFormat, workspace.Name, Tabs.Count);
	}

	public void LaunchCustomQuickTool(CustomQuickToolModel tool) {
		string? selectedPath = ActiveTab?.GetFocusedItemPath();
		if (DeveloperQuickToolsService.Instance.LaunchCustomTool(
			tool,
			CurrentLocalDirectoryPath,
			selectedPath,
			DetectedSolutionPath,
			out string? err)) {
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.QuickTool_Status_LaunchedFormat, tool.Name);
		} else if (!string.IsNullOrEmpty(err)) {
			StatusMetricsText = err;
			if (QueryOwnerHwnd is not null) {
				MessageBoxService.ShowError(err);
			}
		}
	}

	public void PromptAddOrEditCustomQuickTool(CustomQuickToolModel? existing = null) {
		QuickToolEditDialogParameter param = new(existing?.Clone());
		if (!DialogHost.ShowOKCancel<QuickToolEditDialog>(this, param) || param.ResultTool is null) {
			return;
		}

		List<CustomQuickToolModel> list = AppSettingsService.Instance.Model.CustomQuickTools;
		if (existing is not null) {
			int idx = list.IndexOf(existing);
			if (idx >= 0) {
				list[idx] = param.ResultTool;
			} else {
				list.Add(param.ResultTool);
			}
		} else {
			list.Add(param.ResultTool);
		}

		AppSettingsService.Instance.SaveAndNotify();
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.QuickTool_Status_SavedFormat, param.ResultTool.Name);
	}

	public void DeleteCustomQuickTool(CustomQuickToolModel tool) {
		if (tool is null) {
			return;
		}
		_ = AppSettingsService.Instance.Model.CustomQuickTools.Remove(tool);
		AppSettingsService.Instance.SaveAndNotify();
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.QuickTool_Status_RemovedFormat, tool.Name);
	}

}
