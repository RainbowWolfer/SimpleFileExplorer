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
	#region 目录导航、历史回溯与智能地址解析

	public Task NavigateActiveTabAsync(
		ExplorerLocation targetLocation,
		bool recordHistory = true,
		string? selectChildFullPath = null,
		bool syncTree = true
	) {
		if (ActiveTab is null) {
			_ = OpenNewTab(
				targetLocation,
				activate: true,
				selectChildFullPath: selectChildFullPath,
				syncTreeOnLoad: syncTree
			);
			return Task.CompletedTask;
		}

		// 已锁定标签页导航至其他目录时，保持原锁定目录不变，自动激活已有目标标签或在其右侧派生新标签
		if (ActiveTab.IsLocked && ActiveTab.HasLoadedOnce && ActiveTab.CurrentLocation != targetLocation) {
			int existingIdx = FindTabIndexByLocation(Tabs, targetLocation);
			if (existingIdx >= 0) {
				ExplorerTabViewModel existingTab = Tabs[existingIdx];
				ActivateTab(existingTab);
				if (!string.IsNullOrEmpty(selectChildFullPath)) {
					SelectEntryByFullPath(existingTab, selectChildFullPath, scrollIntoView: true);
				}
				return Task.CompletedTask;
			}

			int curIdx = Tabs.IndexOf(ActiveTab);
			int insertIdx = curIdx >= 0 ? curIdx + 1 : Tabs.Count;
			bool fromQuickAccess = !syncTree && FolderTreeController.IsInQuickAccessSubtree(TreeController.SelectedNode);
			FolderTreeController sourceTree = TreeController;
			ExplorerTabViewModel derived = OpenNewTab(
				targetLocation,
				activate: !fromQuickAccess,
				insertIndex: insertIdx,
				selectChildFullPath: selectChildFullPath,
				syncTreeOnLoad: !fromQuickAccess
			);
			if (fromQuickAccess) {
				if (IsIndependentTreePerTab) {
					derived.TreeController.CloneFullStateFrom(sourceTree);
					_ = derived.TreeController.TrySelectQuickAccessPinOrLoadedDescendant(targetLocation);
					derived.HasTreeSyncedOnce = true;
				}
				ActivateTab(derived);
			}
			return Task.CompletedTask;
		}

		return NavigateTabAsync(
			ActiveTab,
			targetLocation,
			recordHistory: recordHistory,
			selectChildFullPath: selectChildFullPath,
			restoreVerticalOffset: null,
			syncTree: syncTree
		);
	}

	internal readonly record struct PendingEnteredItemMemory(
		ExplorerLocation SourceLocation,
		string EnteredItemFullPath,
		double SourceVerticalOffset
	);

	private static bool CanRecordEnteredSelectionForTab(ExplorerTabViewModel? tab) =>
		AppSettingsService.Instance.Model.RememberFolderSelection
		&& tab is not null
		&& tab.HasLoadedOnce
		&& !tab.IsLoading
		&& !tab.IsErrorState
		&& !tab.IsShowingSearchResults
		&& !tab.IsDedicatedSearchTab
		&& !tab.IsBranchViewActive
		&& tab.CurrentLocation.Kind != LocationKind.ThisPc
		&& tab.CurrentLocation.Kind != LocationKind.RecycleBin
		&& !tab.CurrentLocation.IsGitLocation
		&& !tab.CurrentLocation.IsPluginLocation;

	private PendingEnteredItemMemory? TryCreatePendingEnteredMemory(ExplorerTabViewModel? sourceTab, string? enteredItemFullPath) {
		if (!CanRecordEnteredSelectionForTab(sourceTab) || string.IsNullOrWhiteSpace(enteredItemFullPath)) {
			return null;
		}
		if (ReferenceEquals(sourceTab, ActiveTab)) {
			CaptureOutgoingScrollOffsets();
		}
		return new PendingEnteredItemMemory(
			sourceTab!.CurrentLocation,
			enteredItemFullPath.Trim(),
			sourceTab.VerticalScrollOffset
		);
	}

	private void CommitEnteredItemMemory(PendingEnteredItemMemory? pending) {
		if (pending is not PendingEnteredItemMemory mem
			|| !AppSettingsService.Instance.Model.RememberFolderSelection
			|| string.IsNullOrWhiteSpace(mem.EnteredItemFullPath)) {
			return;
		}
		selectionMemory.Record(
			mem.SourceLocation,
			mem.EnteredItemFullPath,
			[mem.EnteredItemFullPath],
			mem.SourceVerticalOffset
		);
	}

	private async Task NavigateTabAsync(
		ExplorerTabViewModel tab,
		ExplorerLocation targetLocation,
		bool recordHistory,
		string? selectChildFullPath = null,
		double? restoreVerticalOffset = null,
		bool syncTree = true,
		IReadOnlyList<string>? multiSelectPaths = null,
		int fallbackSelectIndex = -1,
		string? statusMetricsOverride = null,
		string? autoInlineRenamePath = null,
		bool isInPlaceRefresh = false,
		bool clearPendingTreeSnapshot = true,
		PendingEnteredItemMemory? pendingEnteredMemory = null
	) {
		targetLocation = targetLocation.WithCanonicalCasing();
		if (clearPendingTreeSnapshot && !isInPlaceRefresh) {
			tab.PendingTreeSnapshot = null;
		}
		bool isCurrentlyActive = ReferenceEquals(tab, ActiveTab);
		if (isCurrentlyActive) {
			CancelInlineRenameRequested?.Invoke();
			CaptureOutgoingScrollOffsets();
		}

		if (recordHistory && tab.HasLoadedOnce && (tab.CurrentLocation != targetLocation || tab.IsShowingSearchResults || tab.IsDedicatedSearchTab)) {
			tab.History.RecordBeforeNavigate(tab.CaptureHistorySnapshot(), targetLocation);
		}

		(long navVersion, CancellationToken token) = tab.BeginNewNavigationScope();

		string? outgoingLocalDir = tab.CurrentLocation.Kind == LocationKind.LocalPath
			? tab.CurrentLocation.Path
			: null;
		bool isLocationChanging = tab.LastProfileLocation is null || tab.LastProfileLocation.Value != targetLocation;
		if (!string.IsNullOrEmpty(outgoingLocalDir)
			&& (targetLocation.Kind != LocationKind.LocalPath || !string.Equals(outgoingLocalDir, targetLocation.Path, StringComparison.OrdinalIgnoreCase))
			&& !IsLocalDirectoryOpenInOtherTabs(outgoingLocalDir, tab)) {
			ThumbnailCacheService.Instance.CancelPendingUnderDirectory(outgoingLocalDir);
		}

		bool wasShowingSearch = tab.IsShowingSearchResults || tab.IsDedicatedSearchTab;
		bool preserveSessionBranchOnInit = !tab.HasLoadedOnce && tab.IsBranchViewActive && !isLocationChanging;
		tab.IsDedicatedSearchTab = false;
		tab.IsSearchWorkbenchExpanded = false;
		tab.IsShowingSearchResults = false;
		tab.IsRecursiveSearchMode = false;
		if (tab.IsBranchViewActive && !preserveSessionBranchOnInit) {
			tab.IsBranchViewActive = false;
			tab.IsBranchScanning = false;
			tab.IsBranchProcessing = false;
			tab.BranchDiscoveredCount = 0;
			tab.BranchCurrentDirectoryText = string.Empty;
			lock (tab.BranchSyncLock) {
				tab.BranchRawBuffer.Clear();
			}
			tab.BranchRootLocation = null;
			if (tab.PreBranchSortOptions is FileSortOptions prevSort) {
				tab.SortOptions = prevSort;
			}
			if (tab.PreBranchGroupOptions is FileGroupOptions prevGroup) {
				tab.GroupOptions = prevGroup;
			}
			if (tab.PreBranchViewMode is ExplorerViewMode prevVm) {
				tab.ViewMode = prevVm;
			}
			tab.PreBranchSortOptions = null;
			tab.PreBranchGroupOptions = null;
			tab.PreBranchViewMode = null;
		}
		if (isLocationChanging || wasShowingSearch) {
			tab.FilterOrSearchQuery = string.Empty;
			tab.PendingSearchInputText = string.Empty;
			tab.ActiveSearchMatcher = null;
			tab.FilterOrSearchStatusBadge = string.Empty;
		}
		bool autoEnterBranchFromRule = preserveSessionBranchOnInit;
		if (isLocationChanging) {
			tab.CollapsedGroupKeys.Clear();
			autoEnterBranchFromRule = ApplyResolvedFolderViewProfileToTab(
				tab,
				targetLocation,
				allowVisualFilter: true,
				allowBranchAutoEnter: !isInPlaceRefresh
			);
		}
		if (autoEnterBranchFromRule && (targetLocation.Kind == LocationKind.LocalPath || targetLocation.IsArchiveLocation)) {
			bool targetExists = targetLocation.Kind == LocationKind.LocalPath
				? Directory.Exists(targetLocation.Path)
				: File.Exists(targetLocation.Path);
			if (targetExists) {
				CommitEnteredItemMemory(pendingEnteredMemory);
			}
			tab.SearchBuffer.Clear();
			tab.ApplyLocationMetadata(targetLocation);
			tab.BranchRootLocation = targetLocation;
			tab.SearchRootPath = targetLocation.AddressText;
			tab.HasLoadedOnce = true;
			tab.IsLoading = false;
			if (isCurrentlyActive) {
				directoryWatcher.StopWatching();
				SyncActiveTabStateToWorkspace(tab, syncTree);
				SaveTabsAndColumnsToSession();
			} else if (IsIndependentTreePerTab && syncTree) {
				SyncTabTreeCore(tab, forceLocationSync: true);
			}
			await RunBranchScanAsync(tab);
			return;
		}
		tab.SearchRootPath = null;
		tab.SearchBuffer.Clear();
		if (tab.SortOptions.Column == FileSortColumn.ParentPath) {
			tab.SortOptions = FileSortOptions.Default;
		}

		tab.ApplyLocationMetadata(targetLocation);
		if (targetLocation.IsGitLocation) {
			tab.GitWorkbench ??= CreateGitWorkbenchViewModel();
			tab.Entries = [];
			tab.GroupSections = [];
			tab.UnfilteredEntries = [];
			tab.IsErrorState = false;
			tab.EmptyMessage = string.Empty;
			tab.IsLoading = false;
			tab.HasLoadedOnce = true;
			string repoFolderName = Path.GetFileName(targetLocation.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
			tab.StatusSummaryText = string.IsNullOrEmpty(repoFolderName)
				? AppStrings.Nav_GitWorkbenchTitle
				: LocalizationManager.FormatText(AppStrings.Nav_GitWorkbenchNamedFormat, repoFolderName);
			tab.StatusMetricsText = string.IsNullOrEmpty(targetLocation.Query) ? string.Empty : targetLocation.Query;
			if (isCurrentlyActive) {
				directoryWatcher.StopWatching();
				SyncActiveTabStateToWorkspace(tab, syncTree: false);
				if (syncTree) {
					ExplorerLocation repoFolderLoc = ExplorerLocation.FromLocalPath(targetLocation.Path);
					if (IsIndependentTreePerTab) {
						_ = tab.TreeController.SyncToLocationAsync(repoFolderLoc);
					} else {
						_ = sharedTreeController.SyncToLocationAsync(repoFolderLoc);
					}
				}
				SaveTabsAndColumnsToSession();
			}
			string? filterRel = string.IsNullOrWhiteSpace(targetLocation.Query) ? null : targetLocation.Query;
			await tab.GitWorkbench.LoadRepositoryAsync(targetLocation.Path, filterRel);
			if (token.IsCancellationRequested || navVersion != tab.CurrentNavigationVersion) {
				return;
			}
			if (ReferenceEquals(tab, ActiveTab)) {
				RaiseGitWorkbenchVisibilityProperties();
			}
			return;
		}
		if (targetLocation.IsPluginLocation) {
			tab.Entries = [];
			tab.GroupSections = [];
			tab.UnfilteredEntries = [];
			tab.IsErrorState = false;
			tab.EmptyMessage = string.Empty;
			tab.IsLoading = false;
			tab.HasLoadedOnce = true;

			UIElement? view = PluginManagerService.Instance.TryCreateTabView(
				targetLocation.PluginTabTypeId,
				targetLocation.PluginTabSubPath,
				targetLocation.Query,
				out string pluginTitle,
				out string? pluginErr
			);
			tab.PluginTabContent = view ?? new System.Windows.Controls.TextBlock {
				Text = pluginErr ?? AppStrings.Nav_PluginTabOpenFailed,
				Margin = new Thickness(24),
				FontSize = 14,
				TextWrapping = TextWrapping.Wrap,
			};
			tab.StatusSummaryText = pluginTitle;
			tab.StatusMetricsText = pluginErr ?? string.Empty;
			if (isCurrentlyActive) {
				directoryWatcher.StopWatching();
				SyncActiveTabStateToWorkspace(tab, syncTree: false);
				SaveTabsAndColumnsToSession();
			}
			return;
		}
		tab.IsLoading = true;

		if (isCurrentlyActive) {
			SyncActiveTabHeaderOnly(tab);
			SaveTabsAndColumnsToSession();
		}

		AppSettingsModel settings = AppSettingsService.Instance.Model;
		DirectoryLoadOptions loadOptions = new(
			IncludeHidden: ShowHiddenItems,
			IncludeProtectedSystem: settings.ShowProtectedSystemFiles,
			Sort: tab.SortOptions,
			TimeoutMilliseconds: 5000
		);

		DirectoryLoadResult result = await FileSystemService.Instance.LoadDirectoryAsync(
			targetLocation,
			loadOptions,
			token
		);

		if (token.IsCancellationRequested || navVersion != tab.CurrentNavigationVersion) {
			return;
		}

		if (!result.IsSuccess) {
			AppLogger.Warn(
				AppLogCategory.Navigation,
				$"Navigation load failed: \"{targetLocation.CanonicalAddress}\" -> Status={result.Status}, Error=\"{result.ErrorMessage}\", elapsed={result.ElapsedMilliseconds:F1} ms"
			);
			tab.UnfilteredEntries = [];
			tab.Entries = [];
			tab.GroupSections = [];
			tab.SelectionModel.Reset(0);
			tab.IsErrorState = true;
			tab.UnfilteredEmptyMessage = result.ErrorMessage ?? LocalizationManager.FormatText(AppStrings.Nav_LoadFailedFormat, result.Status);
			tab.EmptyMessage = tab.UnfilteredEmptyMessage;
			tab.StatusSummaryText = tab.EmptyMessage;
			tab.StatusMetricsText = LocalizationManager.FormatText(AppStrings.Nav_ElapsedFormat, FileFormatHelper.FormatDurationMs(result.ElapsedMilliseconds, preserveSmallDecimals: true));
			tab.VerticalScrollOffset = 0.0;
			tab.HorizontalScrollOffset = 0.0;
			tab.HasLoadedOnce = true;
			tab.IsLoading = false;

			if (ReferenceEquals(tab, ActiveTab)) {
				SyncActiveTabStateToWorkspace(tab, syncTree);
			}
			return;
		}

		CommitEnteredItemMemory(pendingEnteredMemory);

		if (targetLocation.Kind == LocationKind.LocalPath && !string.IsNullOrWhiteSpace(targetLocation.Path)) {
			AddressAutoCompleteService.Instance.RecordVisitedDirectory(targetLocation.Path);
			RecentVisitedLocationsService.Instance.RecordVisit(targetLocation);
		}

		FileEntry[] entries = result.Entries;
		if (tab.SortOptions.Column is FileSortColumn.Type or FileSortColumn.Size && entries.Length > 1) {
			_ = BranchTreeSorter.ParallelSortInPlace(entries, CreateEntryComparer(tab.SortOptions));
		}

		tab.IsErrorState = false;
		tab.UnfilteredEmptyMessage = targetLocation.Kind == LocationKind.ThisPc ? AppStrings.ThisPc_NoDrivesDetected : AppStrings.Details_EmptyFolder;
		tab.UnfilteredEntries = entries;
		FileEntry[] visibleEntries = ComputeLocalVisibleEntries(tab, out int hiddenNoiseCount);
		ApplyGroupingToTabEntries(tab, visibleEntries);
		if (!string.IsNullOrWhiteSpace(tab.FilterOrSearchQuery)) {
			FileQueryMatcher initMatcher = new(tab.FilterOrSearchQuery);
			if (!initMatcher.IsEmpty) {
				tab.FilterOrSearchStatusBadge = LocalizationManager.FormatText(AppStrings.Filter_StatusBadgeFormat, visibleEntries.Length.ToString("N0"), Math.Max(0, entries.Length - hiddenNoiseCount).ToString("N0"));
			}
		}
		tab.EmptyMessage = (visibleEntries.Length == 0 && hiddenNoiseCount > 0)
			? LocalizationManager.FormatText(AppStrings.Status_HiddenByRulesEmptyFormat, hiddenNoiseCount)
			: (!string.IsNullOrWhiteSpace(tab.FilterOrSearchQuery) && visibleEntries.Length == 0
				? LocalizationManager.FormatText(AppStrings.Status_NoFilterMatchFormat, tab.FilterOrSearchQuery)
				: tab.UnfilteredEmptyMessage);

		FileEntry[] finalEntries = tab.Entries;
		int targetSelectIndex = FindEntryIndexByFullPath(finalEntries, selectChildFullPath);
		bool restoredFromFolderMemory = false;

		if (multiSelectPaths is not null && multiSelectPaths.Count > 0) {
			HashSet<string> targetSet = new(multiSelectPaths, StringComparer.OrdinalIgnoreCase);
			string? primaryFocus = selectChildFullPath ?? multiSelectPaths[0];
			tab.SelectionModel.RestoreByPaths(finalEntries, targetSet, primaryFocus);
			if (!isInPlaceRefresh && tab.SelectionModel.SelectedCount == 0) {
				if (targetSelectIndex >= 0) {
					tab.SelectionModel.Reset(finalEntries.Length, initialSelectedIndex: targetSelectIndex);
				} else {
					int fallbackDefault = targetLocation.Kind == LocationKind.ThisPc
						? -1
						: (finalEntries.Length > 0 ? 0 : -1);
					tab.SelectionModel.Reset(
						finalEntries.Length,
						initialSelectedIndex: fallbackDefault,
						clearFocusWhenUnselected: targetLocation.Kind == LocationKind.ThisPc
					);
					targetSelectIndex = fallbackDefault;
					restoreVerticalOffset = null;
				}
			} else {
				targetSelectIndex = tab.SelectionModel.FocusedIndex;
			}
		} else if (targetSelectIndex >= 0) {
			tab.SelectionModel.Reset(finalEntries.Length, initialSelectedIndex: targetSelectIndex);
		} else if (fallbackSelectIndex >= 0 && finalEntries.Length > 0) {
			int clampedFallback = Math.Min(fallbackSelectIndex, finalEntries.Length - 1);
			tab.SelectionModel.Reset(finalEntries.Length, initialSelectedIndex: clampedFallback);
			targetSelectIndex = clampedFallback;
		} else if (!isInPlaceRefresh
			&& settings.RememberFolderSelection
			&& targetLocation.Kind != LocationKind.ThisPc
			&& finalEntries.Length > 0
			&& selectionMemory.TryGet(targetLocation, out FolderSelectionSnapshot remembered)) {
			if (remembered.SelectedPaths.Length > 0) {
				HashSet<string> remSet = new(remembered.SelectedPaths, StringComparer.OrdinalIgnoreCase);
				tab.SelectionModel.RestoreByPaths(finalEntries, remSet, remembered.FocusedPath);
			}

			if (tab.SelectionModel.SelectedCount > 0) {
				targetSelectIndex = tab.SelectionModel.FocusedIndex;
				restoredFromFolderMemory = true;
				if (restoreVerticalOffset is null && remembered.VerticalOffset > 0.0) {
					restoreVerticalOffset = remembered.VerticalOffset;
				}
			} else {
				int remFocusIdx = FindEntryIndexByFullPath(finalEntries, remembered.FocusedPath);
				if (remFocusIdx >= 0) {
					tab.SelectionModel.Reset(finalEntries.Length, initialSelectedIndex: remFocusIdx);
					targetSelectIndex = remFocusIdx;
					restoredFromFolderMemory = true;
					if (restoreVerticalOffset is null && remembered.VerticalOffset > 0.0) {
						restoreVerticalOffset = remembered.VerticalOffset;
					}
				} else {
					tab.SelectionModel.Reset(finalEntries.Length, initialSelectedIndex: 0);
					targetSelectIndex = 0;
				}
			}
		} else {
			int defaultSelect = isInPlaceRefresh || targetLocation.Kind == LocationKind.ThisPc
				? -1
				: (finalEntries.Length > 0 ? 0 : -1);
			tab.SelectionModel.Reset(
				finalEntries.Length,
				initialSelectedIndex: defaultSelect,
				clearFocusWhenUnselected: targetLocation.Kind == LocationKind.ThisPc
			);
		}

		tab.HorizontalScrollOffset = 0.0;
		tab.VerticalScrollOffset = restoreVerticalOffset ?? 0.0;

		if (targetLocation.Kind == LocationKind.ThisPc) {
			tab.StatusSummaryText = BuildThisPcStatusSummaryText(entries);
			tab.UnfilteredStatusSummaryText = tab.StatusSummaryText;
			tab.StatusMetricsText = statusMetricsOverride ?? FileFormatHelper.FormatDurationMs(result.ElapsedMilliseconds, preserveSmallDecimals: true);
		} else {
			string freePart = result.VolumeFreeBytes is long freeBytes && freeBytes >= 0
				? LocalizationManager.FormatText(AppStrings.Status_FreeSpaceSuffixFormat, FileFormatHelper.FormatSize(freeBytes))
				: string.Empty;
			string cleanPart = hiddenNoiseCount > 0 ? LocalizationManager.FormatText(AppStrings.Status_HiddenByRulesSuffixFormat, hiddenNoiseCount.ToString("N0")) : string.Empty;
			tab.StatusSummaryText = LocalizationManager.FormatText(AppStrings.Status_ItemsSummaryFormat, visibleEntries.Length.ToString("N0"), cleanPart, freePart);
			tab.UnfilteredStatusSummaryText = tab.StatusSummaryText;
			tab.StatusMetricsText = statusMetricsOverride ?? FileFormatHelper.FormatDurationMs(result.ElapsedMilliseconds, preserveSmallDecimals: true);
		}

		tab.HasLoadedOnce = true;
		tab.IsLoading = false;

		if (IsIndependentTreePerTab && !syncTree && !isInPlaceRefresh && tab.TreeController.SelectedNode is not null) {
			tab.HasTreeSyncedOnce = true;
		}

		if (ReferenceEquals(tab, ActiveTab)) {
			SyncActiveTabStateToWorkspace(tab, syncTree);
			if (targetSelectIndex >= 0
				&& (restoreVerticalOffset is null
					|| restoredFromFolderMemory
					|| !string.IsNullOrEmpty(autoInlineRenamePath)
					|| (multiSelectPaths is not null && !isInPlaceRefresh))) {
				ScrollRowIntoViewRequested?.Invoke(targetSelectIndex);
			}
			if (!string.IsNullOrEmpty(autoInlineRenamePath)) {
				RequestInlineRenameForPath?.Invoke(autoInlineRenamePath);
			}
		} else if (IsIndependentTreePerTab && syncTree) {
			SyncTabTreeCore(tab, forceLocationSync: true);
		}

		if (!isInPlaceRefresh) {
			string selMode = multiSelectPaths is { Count: > 0 }
				? $"Multi({tab.SelectionModel.SelectedCount})"
				: !string.IsNullOrEmpty(selectChildFullPath)
					? "ExplicitChild"
					: restoredFromFolderMemory
						? $"FolderMemory(Count={tab.SelectionModel.SelectedCount})"
						: "DefaultFirst";
			AppLogger.Debug(
				AppLogCategory.Navigation,
				$"Navigation completed: \"{targetLocation.CanonicalAddress}\" -> visible={finalEntries.Length} (raw={entries.Length}, view={tab.ViewMode}, selMode={selMode}, focus=\"{tab.GetFocusedItemPath() ?? "-"}\", scrollY={tab.VerticalScrollOffset:F0}, enum={result.ElapsedMilliseconds:F1} ms)"
			);
		} else {
			AppLogger.Trace(
				AppLogCategory.Navigation,
				$"In-place refresh completed: \"{targetLocation.CanonicalAddress}\" -> {finalEntries.Length} items ({result.ElapsedMilliseconds:F1} ms)"
			);
		}

		if (settings.EnableColorFilters
			&& settings.ApplyColorFilterToFileList
			&& FileNameColorFilterService.Instance.HasActiveFolderStructureRule(settings)
			&& ShouldAutoCalculateLocation(targetLocation)) {
			_ = FileNameColorFilterService.Instance.ProbeDirectoryChildFoldersAsync(entries, token);
		}

		if (settings.EnableNtfsMftIndex && targetLocation.Kind == LocationKind.LocalPath && !string.IsNullOrEmpty(targetLocation.Path)) {
			_ = PopulateTabFolderSizesFromMftOrFallbackAsync(tab, targetLocation, entries, settings, token);
		} else if (settings.AutoCalculateFolderSizes && ShouldAutoCalculateLocation(targetLocation)) {
			List<string> uncachedDirs = CollectDirectoryPaths(entries, onlyUncached: true);
			if (uncachedDirs.Count > 0) {
				_ = CalculateFolderSizesForTabCoreAsync(tab, uncachedDirs, isSilentAutoRun: true);
			}
		}
	}

	private async Task EnsureNtfsIndexerConnectedOnStartupAsync() {
		try {
			AppSettingsModel s = AppSettingsService.Instance.Model;
			if (!s.EnableNtfsMftIndex) {
				return;
			}
			bool connected = await NtfsIndexClientService.Instance.StartOrConnectDaemonAsync(allowUacPrompt: s.AutoLaunchNtfsIndexerOnStartup);
			if (connected && !isDisposed && ActiveTab is not null && ActiveTab.CurrentLocation.Kind == LocationKind.LocalPath) {
				_ = await NtfsIndexClientService.Instance.TryPopulateDirectoryAndChildSizesAsync(ActiveTab.CurrentLocation.Path);
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private async Task PopulateTabFolderSizesFromMftOrFallbackAsync(
		ExplorerTabViewModel tab,
		ExplorerLocation location,
		FileEntry[] entries,
		AppSettingsModel settings,
		CancellationToken token
	) {
		try {
			bool fromMft = await NtfsIndexClientService.Instance.TryPopulateDirectoryAndChildSizesAsync(location.Path, token);
			if (token.IsCancellationRequested || isDisposed) {
				return;
			}

			if (fromMft) {
				if (tab.SortOptions.Column == FileSortColumn.Size) {
					System.Windows.Threading.Dispatcher? uiDisp = Application.Current?.Dispatcher;
					if (uiDisp is not null && !uiDisp.CheckAccess()) {
						_ = uiDisp.BeginInvoke(() => {
							if (!isDisposed) {
								ResortTabEntriesInPlace(tab);
							}
						});
					} else {
						ResortTabEntriesInPlace(tab);
					}
				}
				return;
			}

			// 未连接索引守护或非本地 NTFS 卷（如网络盘 / exFAT 移动盘）时，无感自动回退至既有策略
			if (settings.AutoCalculateFolderSizes && ShouldAutoCalculateLocation(location)) {
				List<string> uncachedDirs = CollectDirectoryPaths(entries, onlyUncached: true);
				if (uncachedDirs.Count > 0) {
					await CalculateFolderSizesForTabCoreAsync(tab, uncachedDirs, isSilentAutoRun: true);
				}
			}
		} catch (OperationCanceledException) {
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private void OnNtfsIndexOrStatusChanged() {
		if (isDisposed) {
			return;
		}

		void SyncOnUi() {
			if (isDisposed) {
				return;
			}
			RaisePropertyChanged(nameof(IsNtfsIndexActiveOnCurrentVolume));
			RaisePropertyChanged(nameof(NtfsIndexStatusTooltip));

			if (AppSettingsService.Instance.Model.EnableNtfsMftIndex
				&& ActiveTab is not null
				&& !ActiveTab.IsShowingSearchResults
				&& ActiveTab.CurrentLocation.Kind == LocationKind.LocalPath
				&& !string.IsNullOrEmpty(ActiveTab.CurrentLocation.Path)) {
				_ = NtfsIndexClientService.Instance.TryPopulateDirectoryAndChildSizesAsync(ActiveTab.CurrentLocation.Path);
			}
		}

		System.Windows.Threading.Dispatcher? uiDisp = Application.Current?.Dispatcher;
		if (uiDisp is not null && !uiDisp.CheckAccess()) {
			_ = uiDisp.BeginInvoke(SyncOnUi);
			return;
		}
		SyncOnUi();
	}

	public void SubmitAddressInput(string? rawInput) => _ = TrySubmitAddressInput(rawInput, out _);

	public bool TrySubmitAddressInput(string? rawInput, out string? errorMessage) {
		errorMessage = null;
		if (string.IsNullOrWhiteSpace(rawInput) || ActiveTab is null) {
			return true;
		}

		string trimmedInput = rawInput.Trim().Trim('"').Trim();
		if (PathAliasService.Instance.TryResolve(trimmedInput, out string aliasResolvedPath, out _)) {
			trimmedInput = aliasResolvedPath;
		}

		string expanded = Environment.ExpandEnvironmentVariables(trimmedInput);
		if (!ExplorerLocation.TryParse(expanded, out ExplorerLocation parsed)) {
			errorMessage = LocalizationManager.FormatText(AppStrings.Nav_Err_UnrecognizedPathFormat, trimmedInput);
			StatusMetricsText = errorMessage;
			return false;
		}

		if (parsed.IsArchiveLocation) {
			string extArchivePath = @"\\?\" + parsed.Path;
			if (!File.Exists(extArchivePath)) {
				errorMessage = LocalizationManager.FormatText(AppStrings.Nav_Err_ArchiveFileMissingFormat, parsed.Path);
				StatusMetricsText = errorMessage;
				return false;
			}
		} else if (parsed.Kind == LocationKind.LocalPath) {
			string extPath = @"\\?\" + parsed.Path;
			bool isUncPath = parsed.Path.StartsWith(@"\\", StringComparison.Ordinal);
			if (!isUncPath && !Directory.Exists(extPath) && !File.Exists(extPath)) {
				errorMessage = LocalizationManager.FormatText(AppStrings.Nav_Err_PathNotFoundFormat, parsed.Path);
				StatusMetricsText = errorMessage;
				return false;
			}

			if (File.Exists(extPath) && !Directory.Exists(extPath)) {
				// 若用户输入的是受支持压缩包文件路径，直接以内联压缩包 VFS 进入
				if (ArchiveFileSystemProvider.IsSupportedArchiveFile(parsed.Path)) {
					_ = NavigateActiveTabAsync(
						ExplorerLocation.CreateArchive(parsed.Path),
						recordHistory: true,
						selectChildFullPath: null,
						syncTree: true
					);
					return true;
				}

				string? parentDir = Path.GetDirectoryName(parsed.Path);
				if (!string.IsNullOrEmpty(parentDir)) {
					_ = NavigateActiveTabAsync(
						ExplorerLocation.FromLocalPath(parentDir),
						recordHistory: true,
						selectChildFullPath: parsed.Path,
						syncTree: true
					);
					return true;
				}
			}
		}

		_ = NavigateActiveTabAsync(parsed, recordHistory: true, selectChildFullPath: null, syncTree: true);
		return true;
	}

	public void NotifyPathCopied(string copiedPath) => StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_CopiedPathFormat, copiedPath);

	public void ActivateItem(FileEntry entry) {
		if (CurrentLocation.Kind == LocationKind.RecycleBin) {
			bool shouldRestore = MessageBoxService.ShowYesNoQuestion(
				LocalizationManager.FormatText(AppStrings.Nav_Confirm_RestoreRecycleItemFormat, entry.Name, RecycleBinService.Instance.GetOriginalParentDirectory(entry.FullPath))
			);
			if (shouldRestore) {
				_ = RestoreRecycleBinPathsAsync([entry.FullPath]);
			}
			return;
		}

		ExplorerTabViewModel? sourceTab = ActiveTab;
		PendingEnteredItemMemory? pending = TryCreatePendingEnteredMemory(sourceTab, entry.FullPath);

		if (entry.IsDirectoryLike) {
			if (sourceTab is not null
				&& sourceTab.IsDedicatedSearchTab
				&& AppSettingsService.Instance.Model.OpenFoldersInNewTabFromSearchTab) {
				int nextInsert = Tabs.IndexOf(sourceTab) + 1;
				_ = OpenNewTab(entry.ToLocation(), activate: true, insertIndex: nextInsert);
				return;
			}
			if (sourceTab is not null) {
				_ = NavigateTabAsync(
					sourceTab,
					entry.ToLocation(),
					recordHistory: true,
					selectChildFullPath: null,
					syncTree: true,
					pendingEnteredMemory: pending
				);
			}
			return;
		}

		if (ExplorerLocation.TryParseArchiveVirtualPath(entry.FullPath, out string archFile, out string innerFile)) {
			_ = OpenArchiveEntryExternallyOrNestedAsync(archFile, innerFile, entry.Name, pending);
			return;
		}

		if (ExplorerLocation.TryParseMtpVirtualPath(entry.FullPath, out _, out _)) {
			_ = OpenMtpEntryExternallyAsync(entry.FullPath, entry.Name, pending);
			return;
		}

		if (ArchiveFileSystemProvider.IsSupportedArchiveFile(entry.FullPath)) {
			if (sourceTab is not null
				&& sourceTab.IsDedicatedSearchTab
				&& AppSettingsService.Instance.Model.OpenFoldersInNewTabFromSearchTab) {
				int nextInsert = Tabs.IndexOf(sourceTab) + 1;
				_ = OpenNewTab(ExplorerLocation.CreateArchive(entry.FullPath), activate: true, insertIndex: nextInsert);
				return;
			}
			if (sourceTab is not null) {
				_ = NavigateTabAsync(
					sourceTab,
					ExplorerLocation.CreateArchive(entry.FullPath),
					recordHistory: true,
					selectChildFullPath: null,
					syncTree: true,
					pendingEnteredMemory: pending
				);
			}
			return;
		}

		if (OpenLocalFileExternally(entry.FullPath, entry.Name)) {
			CommitEnteredItemMemory(pending);
		}
	}

	public void OpenEntryExternallyFromActiveTab(FileEntry entry) {
		PendingEnteredItemMemory? pending = TryCreatePendingEnteredMemory(ActiveTab, entry.FullPath);
		if (ExplorerLocation.TryParseMtpVirtualPath(entry.FullPath, out _, out _)) {
			_ = OpenMtpEntryExternallyAsync(entry.FullPath, entry.Name, pending);
			return;
		}
		if (OpenLocalFileExternally(entry.FullPath, entry.Name)) {
			CommitEnteredItemMemory(pending);
		}
	}

	private async Task OpenMtpEntryExternallyAsync(
		string mtpVirtualPath,
		string entryName,
		PendingEnteredItemMemory? pendingEnteredMemory = null
	) {
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.Nav_Status_MtpReadingFormat, entryName);
		string? stagedPath = await MtpFileSystemProvider.Instance.StageEntryToTempFileAsync(mtpVirtualPath, entryName);
		if (string.IsNullOrEmpty(stagedPath)) {
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.Nav_Status_MtpReadFailedFormat, entryName);
			return;
		}

		if (OpenLocalFileExternally(stagedPath, entryName, recordRecent: false)) {
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.Nav_Status_OpenedNamedFormat, entryName);
			CommitEnteredItemMemory(pendingEnteredMemory);
		}
	}

	public bool OpenLocalFileExternally(string fullPath, string? displayName = null, bool recordRecent = true) {
		if (ExternalFileLauncherOverride is Func<string, bool> launcher) {
			try {
				bool ok = launcher(fullPath);
				if (ok && recordRecent) {
					RecentOpenedFilesService.Instance.RecordOpen(fullPath);
				}
				return ok;
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				return false;
			}
		}

		try {
			ProcessStartInfo psi = new(fullPath) {
				UseShellExecute = true,
			};
			_ = Process.Start(psi);
			if (recordRecent) {
				RecentOpenedFilesService.Instance.RecordOpen(fullPath);
			}
			return true;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			MessageBoxService.ShowError(LocalizationManager.FormatText(AppStrings.Nav_Err_OpenFileFailedFormat, displayName ?? Path.GetFileName(fullPath), ex.Message));
			return false;
		}
	}

	private async Task OpenArchiveEntryExternallyOrNestedAsync(
		string archivePath,
		string innerPath,
		string entryName,
		PendingEnteredItemMemory? pendingEnteredMemory = null
	) {
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.Nav_Status_ArchiveExtractingItemFormat, entryName);
		string? stagedPath = await ArchiveFileSystemProvider.Instance.ExtractSingleFileForExternalOpenAsync(archivePath, innerPath);
		if (string.IsNullOrEmpty(stagedPath)) {
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.Nav_Status_ArchiveExtractItemFailedFormat, entryName);
			return;
		}

		if (ArchiveFileSystemProvider.IsSupportedArchiveFile(stagedPath)) {
			if (ActiveTab is not null) {
				await NavigateTabAsync(
					ActiveTab,
					ExplorerLocation.CreateArchive(stagedPath),
					recordHistory: true,
					syncTree: false,
					pendingEnteredMemory: pendingEnteredMemory
				);
			}
			return;
		}

		StatusMetricsText = LocalizationManager.FormatText(AppStrings.Nav_Status_ArchiveOpenedTempFormat, entryName);
		if (OpenLocalFileExternally(stagedPath, entryName, recordRecent: false)) {
			CommitEnteredItemMemory(pendingEnteredMemory);
		}
	}

	public async Task PromptAndExtractArchiveToSiblingAsync(string archiveLocalPath) {
		string normArchive = ExplorerLocation.NormalizeLocalPath(archiveLocalPath);
		string? hostDir = Path.GetDirectoryName(normArchive);
		if (string.IsNullOrEmpty(hostDir)) {
			return;
		}

		ArchiveExtractPreviewInfo? preview = await Task.Run(() => {
			_ = ArchiveFileSystemProvider.Instance.TryGetOrBuildExtractPreview(normArchive, maxPreviewRows: 8, out ArchiveExtractPreviewInfo? built);
			return built;
		});

		if (preview is null) {
			if (QueryOwnerHwnd is not null) {
				MessageBoxService.ShowError(AppStrings.Nav_Err_ArchiveReadStructure);
			}
			return;
		}

		bool intoNamedSubfolder = !preview.HasSingleMatchingRootFolder;
		ArchiveExtractResult? dialogExtractResult = null;
		string finalDestDir = string.Empty;
		try {
			ArchiveExtractConfirmDialogParameter param = new(preview, hostDir);
			_ = DialogHost.ShowDialog<ArchiveExtractConfirmDialog>(this, param);
			if (!param.Confirmed) {
				return;
			}
			intoNamedSubfolder = param.ExtractIntoNamedSubfolder;
			finalDestDir = param.FinalDestinationDirectory;
			dialogExtractResult = param.ExtractResult;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			if (QueryOwnerHwnd is not null) {
				return;
			}
		}

		if (dialogExtractResult is not null) {
			string effectiveDest = !string.IsNullOrEmpty(finalDestDir) ? finalDestDir : dialogExtractResult.DestinationDirectory;
			await CompleteArchiveExtractFeedbackAsync(dialogExtractResult, hostDir, effectiveDest, intoNamedSubfolder);
			return;
		}

		await ExtractArchiveToSiblingAsync(normArchive, intoNamedSubfolder);
	}

	public Task ExtractAllArchiveEntriesToChosenFolderAsync() {
		if (ActiveTab is null || !ActiveTab.CurrentLocation.IsArchiveLocation) {
			return Task.CompletedTask;
		}
		return ExtractArchiveToChosenFolderAsync(ActiveTab.CurrentLocation.Path);
	}

	public async Task ExtractArchiveToChosenFolderAsync(string archiveLocalPath) {
		string normArchive = ExplorerLocation.NormalizeLocalPath(archiveLocalPath);
		if (string.IsNullOrWhiteSpace(normArchive)) {
			return;
		}

		string? defaultDir = Path.GetDirectoryName(normArchive);
		Microsoft.Win32.OpenFolderDialog dlg = new() {
			Title = AppStrings.Nav_Dialog_PickExtractAllDest,
			InitialDirectory = !string.IsNullOrEmpty(defaultDir) && Directory.Exists(defaultDir) ? defaultDir : string.Empty,
		};
		bool? accepted = dlg.ShowDialog();
		ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
		if (accepted != true || string.IsNullOrWhiteSpace(dlg.FolderName)) {
			return;
		}

		string targetDir = dlg.FolderName;
		ArchiveExtractPreviewInfo? preview = await Task.Run(() => {
			_ = ArchiveFileSystemProvider.Instance.TryGetOrBuildExtractPreview(normArchive, maxPreviewRows: 8, out ArchiveExtractPreviewInfo? built);
			return built;
		});

		if (preview is not null) {
			try {
				ArchiveExtractConfirmDialogParameter param = new(
					Preview: preview,
					HostDirectory: targetDir,
					AllowSubfolderToggle: true,
					InitialSubfolderOverride: false,
					SelectedInnerPaths: null,
					BaseInnerFolderToStrip: string.Empty
				);
				_ = DialogHost.ShowDialog<ArchiveExtractConfirmDialog>(this, param);
				if (!param.Confirmed) {
					return;
				}
				if (param.ExtractResult is not null) {
					string effectiveDest = !string.IsNullOrEmpty(param.FinalDestinationDirectory)
						? param.FinalDestinationDirectory
						: param.ExtractResult.DestinationDirectory;
					await CompleteArchiveExtractFeedbackAsync(param.ExtractResult, targetDir, effectiveDest, param.ExtractIntoNamedSubfolder);
					return;
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				if (QueryOwnerHwnd is not null) {
					return;
				}
			}
		}

		StatusMetricsText = LocalizationManager.FormatText(AppStrings.Nav_Status_ExtractingAllToFormat, targetDir);
		ArchiveExtractResult res = await ArchiveFileSystemProvider.Instance.ExtractItemsToDirectoryAsync(
			normArchive,
			selectedInnerPaths: null,
			destinationDirectory: targetDir,
			baseInnerFolderToStrip: string.Empty
		);

		await CompleteArchiveExtractFeedbackAsync(res, targetDir, targetDir, intoNamedSubfolder: false);
	}

	private async Task CompleteArchiveExtractFeedbackAsync(
		ArchiveExtractResult res,
		string baseDir,
		string targetDir,
		bool intoNamedSubfolder
	) {
		if (res.IsCancelled) {
			string cancelSummary = res.ExtractedFileCount > 0
				? LocalizationManager.FormatText(AppStrings.Nav_Status_ExtractCancelledWithCountFormat, res.ExtractedFileCount.ToString("N0"))
				: AppStrings.Nav_Status_ExtractCancelled;
			if (res.CreatedTopLevelPaths.Count > 0) {
				await RefreshAffectedDirectoriesAsync(
					[baseDir, targetDir],
					preferredSelectionPaths: intoNamedSubfolder ? [targetDir] : res.CreatedTopLevelPaths,
					statusMetricsOverride: cancelSummary
				);
			} else {
				StatusMetricsText = cancelSummary;
			}
			return;
		}

		if (!res.IsSuccess) {
			StatusMetricsText = res.ErrorMessage ?? AppStrings.Nav_Status_ExtractFailed;
			if (QueryOwnerHwnd is not null && !string.IsNullOrEmpty(res.ErrorMessage)) {
				MessageBoxService.ShowError(res.ErrorMessage);
			}
			return;
		}

		List<string> extras = [];
		if (res.SkippedFileCount > 0) {
			extras.Add(LocalizationManager.FormatText(AppStrings.Nav_Status_ExtractSkippedCountFormat, res.SkippedFileCount.ToString("N0")));
		}
		if (res.RenamedFileCount > 0) {
			extras.Add(LocalizationManager.FormatText(AppStrings.Nav_Status_ExtractRenamedCountFormat, res.RenamedFileCount.ToString("N0")));
		}
		string extraText = extras.Count > 0 ? $"（{string.Join("，", extras)}）" : string.Empty;
		string refreshDir = intoNamedSubfolder ? baseDir : targetDir;
		IReadOnlyList<string> toSelect = intoNamedSubfolder ? [targetDir] : res.CreatedTopLevelPaths;
		await RefreshAffectedDirectoriesAsync(
			[refreshDir, targetDir],
			preferredSelectionPaths: toSelect,
			statusMetricsOverride: LocalizationManager.FormatText(AppStrings.Nav_Status_ExtractedToFormat, res.ExtractedFileCount.ToString("N0"), extraText, targetDir)
		);
	}

	public void RevealCurrentArchiveInSystemExplorer() {
		if (ActiveTab is null || !ActiveTab.CurrentLocation.IsArchiveLocation) {
			return;
		}
		string normArchive = ExplorerLocation.NormalizeLocalPath(ActiveTab.CurrentLocation.Path);
		if (!string.IsNullOrEmpty(normArchive) && File.Exists(normArchive)) {
			RevealPathInSystemExplorer(normArchive, selectTarget: true);
		}
	}

	public async Task ExtractArchiveToSiblingAsync(string archiveLocalPath, bool intoNamedSubfolder) {
		string normArchive = ExplorerLocation.NormalizeLocalPath(archiveLocalPath);
		string? hostDir = Path.GetDirectoryName(normArchive);
		if (string.IsNullOrEmpty(hostDir)) {
			return;
		}

		string targetDir = intoNamedSubfolder
			? Path.Combine(hostDir, ArchiveFileSystemProvider.StripArchiveExtension(Path.GetFileName(normArchive)))
			: hostDir;

		StatusMetricsText = LocalizationManager.FormatText(AppStrings.Nav_Status_ExtractingNamedToFormat, Path.GetFileName(normArchive), targetDir);
		ArchiveExtractResult res = await ArchiveFileSystemProvider.Instance.ExtractItemsToDirectoryAsync(
			normArchive,
			selectedInnerPaths: null,
			destinationDirectory: targetDir,
			baseInnerFolderToStrip: null
		);

		if (!res.IsSuccess) {
			StatusMetricsText = res.ErrorMessage ?? AppStrings.Nav_Status_ExtractFailed;
			if (QueryOwnerHwnd is not null && !string.IsNullOrEmpty(res.ErrorMessage)) {
				MessageBoxService.ShowError(res.ErrorMessage);
			}
			return;
		}

		string refreshDir = intoNamedSubfolder ? hostDir : targetDir;
		IReadOnlyList<string> toSelect = intoNamedSubfolder ? [targetDir] : res.CreatedTopLevelPaths;
		await RefreshAffectedDirectoriesAsync(
			[refreshDir, targetDir],
			preferredSelectionPaths: toSelect,
			statusMetricsOverride: LocalizationManager.FormatText(AppStrings.Nav_Status_ExtractedToFormat, res.ExtractedFileCount.ToString("N0"), string.Empty, targetDir)
		);
	}

	public async Task ExtractSelectedArchiveEntriesAsync(string? explicitDestinationDirectory = null) {
		if (ActiveTab is null || !ActiveTab.CurrentLocation.IsArchiveLocation) {
			return;
		}

		List<FileEntry> selected = ActiveTab.SelectionModel.GetSelectedEntries(ActiveTab.Entries);
		List<string> inners = [];
		foreach (FileEntry item in selected) {
			if (ExplorerLocation.TryParseArchiveVirtualPath(item.FullPath, out _, out string inner) && inner.Length > 0) {
				inners.Add(inner);
			}
		}

		string archivePath = ActiveTab.CurrentLocation.Path;
		string? defaultDir = Path.GetDirectoryName(archivePath);
		string? targetDir = explicitDestinationDirectory;

		if (string.IsNullOrWhiteSpace(targetDir)) {
			Microsoft.Win32.OpenFolderDialog dlg = new() {
				Title = inners.Count > 0 ? LocalizationManager.FormatText(AppStrings.Nav_Dialog_PickExtractSelectedDestFormat, inners.Count) : AppStrings.Nav_Dialog_PickExtractAllDest,
				InitialDirectory = !string.IsNullOrEmpty(defaultDir) && Directory.Exists(defaultDir) ? defaultDir : string.Empty,
			};
			bool? accepted = dlg.ShowDialog();
			ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
			if (accepted != true || string.IsNullOrWhiteSpace(dlg.FolderName)) {
				return;
			}
			targetDir = dlg.FolderName;
		}

		string baseStrip = inners.Count > 0 ? ActiveTab.CurrentLocation.Query : string.Empty;
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_ExtractingToDirFormat, targetDir);
		ArchiveExtractResult res = await ArchiveFileSystemProvider.Instance.ExtractItemsToDirectoryAsync(
			archivePath,
			selectedInnerPaths: inners.Count > 0 ? inners : null,
			destinationDirectory: targetDir,
			baseInnerFolderToStrip: baseStrip
		);

		if (!res.IsSuccess) {
			StatusMetricsText = res.ErrorMessage ?? AppStrings.Nav_Status_ExtractFailed;
			if (QueryOwnerHwnd is not null && !string.IsNullOrEmpty(res.ErrorMessage)) {
				MessageBoxService.ShowError(res.ErrorMessage);
			}
			return;
		}

		await RefreshAffectedDirectoriesAsync(
			[targetDir],
			preferredSelectionPaths: res.CreatedTopLevelPaths,
			statusMetricsOverride: LocalizationManager.FormatText(AppStrings.Nav_Status_ExtractedToFormat, res.ExtractedFileCount.ToString("N0"), string.Empty, targetDir)
		);
	}

	public async Task ExtractArchiveInnerSubtreeAsync(
		string archiveLocalPath,
		string innerRelativePath,
		string? explicitDestinationDirectory = null
	) {
		string normArchive = ExplorerLocation.NormalizeLocalPath(archiveLocalPath);
		string normInner = ExplorerLocation.NormalizeArchiveInnerPath(innerRelativePath);
		if (string.IsNullOrWhiteSpace(normArchive) || string.IsNullOrWhiteSpace(normInner)) {
			return;
		}

		string? defaultDir = Path.GetDirectoryName(normArchive);
		string? targetDir = explicitDestinationDirectory;

		if (string.IsNullOrWhiteSpace(targetDir)) {
			string leafName = Path.GetFileName(normInner.Replace('/', '\\'));
			Microsoft.Win32.OpenFolderDialog dlg = new() {
				Title = LocalizationManager.FormatText(AppStrings.Nav_Dialog_PickExtractNamedDestFormat, leafName),
				InitialDirectory = !string.IsNullOrEmpty(defaultDir) && Directory.Exists(defaultDir) ? defaultDir : string.Empty,
			};
			bool? accepted = dlg.ShowDialog();
			ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
			if (accepted != true || string.IsNullOrWhiteSpace(dlg.FolderName)) {
				return;
			}
			targetDir = dlg.FolderName;
		}

		int lastSlash = normInner.LastIndexOf('/');
		string baseStrip = lastSlash > 0 ? normInner[..lastSlash] : string.Empty;
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_ExtractingToDirFormat, targetDir);
		ArchiveExtractResult res = await ArchiveFileSystemProvider.Instance.ExtractItemsToDirectoryAsync(
			normArchive,
			selectedInnerPaths: [normInner],
			destinationDirectory: targetDir,
			baseInnerFolderToStrip: baseStrip
		);

		if (!res.IsSuccess) {
			StatusMetricsText = res.ErrorMessage ?? AppStrings.Nav_Status_ExtractFailed;
			if (QueryOwnerHwnd is not null && !string.IsNullOrEmpty(res.ErrorMessage)) {
				MessageBoxService.ShowError(res.ErrorMessage);
			}
			return;
		}

		await RefreshAffectedDirectoriesAsync(
			[targetDir],
			preferredSelectionPaths: res.CreatedTopLevelPaths,
			statusMetricsOverride: LocalizationManager.FormatText(AppStrings.Nav_Status_ExtractedToFormat, res.ExtractedFileCount.ToString("N0"), string.Empty, targetDir)
		);
	}

	public void ExitCurrentArchiveToHostDirectory() {
		if (ActiveTab is null || !ActiveTab.CurrentLocation.IsArchiveLocation) {
			return;
		}
		string archivePath = ActiveTab.CurrentLocation.Path;
		string? hostDir = Path.GetDirectoryName(archivePath);
		if (!string.IsNullOrEmpty(hostDir)) {
			_ = NavigateTabAsync(
				ActiveTab,
				ExplorerLocation.FromLocalPath(hostDir),
				recordHistory: true,
				selectChildFullPath: archivePath,
				syncTree: true
			);
		}
	}

	public void ApplyColumnSort(FileSortColumn column) {
		if (ActiveTab is null) {
			return;
		}
		bool nextAscending = ActiveTab.SortOptions.Column == column
			? !ActiveTab.SortOptions.Ascending
			: NaturalSortComparer.GetInitialSortAscending(column, AppSettingsService.Instance.Model.ColumnClickSortOrder);
		SetExplicitSort(column, nextAscending);
	}

	public void SetExplicitSort(FileSortColumn column, bool ascending) {
		if (ActiveTab is null) {
			return;
		}
		CancelInlineRenameRequested?.Invoke();

		FileSortOptions nextSort = new(column, Ascending: ascending, FoldersFirst: true);
		ActiveTab.SortOptions = nextSort;
		SortOptions = nextSort;

		if (ActiveTab.IsBranchViewActive) {
			ActiveTab.HasAdHocViewTweaks = true;
			TryAutoSaveActiveTabRule();
			RaiseFolderViewRuleStatusChanged();
			SaveTabsAndColumnsToSession();
			RaiseBranchViewProperties();
			_ = ScheduleBranchViewRecomputeAsync(ActiveTab, resetScroll: false, preserveSelection: true, isFinalSnapshot: !ActiveTab.IsBranchScanning);
			return;
		}

		ActiveTab.HasAdHocViewTweaks = true;
		TryAutoSaveActiveTabRule();
		RaiseFolderViewRuleStatusChanged();
		SaveTabsAndColumnsToSession();

		FileEntryComparer comparer = CreateEntryComparer(nextSort, branchTreeRootPath: null);
		if (ActiveTab.UnfilteredEntries.Length > 1 && !ReferenceEquals(ActiveTab.UnfilteredEntries, ActiveTab.Entries)) {
			_ = BranchTreeSorter.ParallelSortInPlace(ActiveTab.UnfilteredEntries, comparer);
		}

		FileEntry[] current = ActiveTab.Entries;
		if (current is null || current.Length == 0) {
			return;
		}

		bool allSelectedFastPath = TryCaptureAllSelectedFastPath(ActiveTab, out string? focusedPath);
		HashSet<string>? selectedPaths = allSelectedFastPath
			? null
			: ActiveTab.SelectionModel.CaptureSelectedPaths(current, out focusedPath);

		FileEntry[] sorted = new FileEntry[current.Length];
		Array.Copy(current, sorted, current.Length);
		if (!ActiveTab.GroupOptions.IsGrouped && sorted.Length > 1) {
			_ = BranchTreeSorter.ParallelSortInPlace(sorted, comparer);
		}

		if (ReferenceEquals(ActiveTab.UnfilteredEntries, current)) {
			ActiveTab.UnfilteredEntries = sorted;
		}
		ApplyGroupingToTabEntries(ActiveTab, sorted);
		CurrentEntries = ActiveTab.Entries;
		CurrentGroupSections = ActiveTab.GroupSections;
		if (allSelectedFastPath && ActiveTab.Entries.Length == current.Length) {
			ActiveTab.SelectionModel.RestoreAllSelected(ActiveTab.Entries, focusedPath);
		} else {
			ActiveTab.SelectionModel.RestoreByPaths(ActiveTab.Entries, selectedPaths, focusedPath);
		}

		if (ActiveTab.SelectionModel.FocusedIndex >= 0) {
			ScrollRowIntoViewRequested?.Invoke(ActiveTab.SelectionModel.FocusedIndex);
		}
	}

	public void JumpBackToHistoryIndex(int backIndex) {
		if (ActiveTab is null) {
			return;
		}
		CaptureOutgoingScrollOffsets();
		if (ActiveTab.History.TryJumpToBackIndex(backIndex, ActiveTab.CaptureHistorySnapshot(), out NavigationHistoryEntry target)) {
			RestoreHistoryEntry(ActiveTab, target);
		}
	}

	public void JumpForwardToHistoryIndex(int forwardIndex) {
		if (ActiveTab is null) {
			return;
		}
		CaptureOutgoingScrollOffsets();
		if (ActiveTab.History.TryJumpToForwardIndex(forwardIndex, ActiveTab.CaptureHistorySnapshot(), out NavigationHistoryEntry target)) {
			RestoreHistoryEntry(ActiveTab, target);
		}
	}

	private void RestoreHistoryEntry(ExplorerTabViewModel tab, NavigationHistoryEntry target) {
		bool rememberSelection = target.Location.Kind == LocationKind.ThisPc
			|| AppSettingsService.Instance.Model.RememberFolderSelection;
		if (target.SearchState is SearchHistorySnapshot searchSnap) {
			RestoreSearchHistoryEntry(tab, target, searchSnap, rememberSelection);
			return;
		}

		_ = NavigateTabAsync(
			tab,
			target.Location,
			recordHistory: false,
			selectChildFullPath: rememberSelection ? target.FocusedItemPath : null,
			restoreVerticalOffset: rememberSelection ? target.VerticalOffset : null,
			syncTree: true,
			multiSelectPaths: rememberSelection ? target.SelectedItemPaths : null
		);
	}

	private void RestoreSearchHistoryEntry(
		ExplorerTabViewModel tab,
		NavigationHistoryEntry target,
		SearchHistorySnapshot searchSnap,
		bool rememberSelection
	) {
		CancelInlineRenameRequested?.Invoke();
		if (ReferenceEquals(tab, ActiveTab)) {
			directoryWatcher.StopWatching();
		}

		ExplorerLocation scopeLoc = ExplorerLocation.TryParse(searchSnap.RootPath, out ExplorerLocation parsedScope)
			&& IsLocationRecursivelySearchable(parsedScope)
				? parsedScope
				: target.Location;

		tab.CancelActiveSearch();
		tab.CancelAllBranchWork();
		tab.IsBranchViewActive = false;
		tab.ApplyLocationMetadata(scopeLoc);
		tab.IsDedicatedSearchTab = searchSnap.IsDedicatedSearchTab;
		tab.IsSearchWorkbenchExpanded = searchSnap.IsSearchWorkbenchExpanded;
		tab.IsRecursiveSearchMode = true;
		tab.IsShowingSearchResults = true;
		tab.HasLoadedOnce = true;
		tab.SearchRootPath = searchSnap.RootPath;
		tab.FilterOrSearchQuery = searchSnap.Query;
		tab.PendingSearchInputText = searchSnap.Query;
		tab.SearchFilterProfile = searchSnap.FilterProfile;
		tab.LastExecutedSearchFilterProfile = searchSnap.FilterProfile;

		bool canRestoreCached = !searchSnap.WasRunningWhenLeft && searchSnap.CachedEntries is not null;
		if (!canRestoreCached) {
			tab.RefreshTabVisualIdentity();
			_ = StartRecursiveSearchInTabAsync(tab, searchSnap.Query, searchSnap.FilterProfile, scopeLoc, recordHistory: false);
			return;
		}

		FileEntry[] restoredEntries = [.. searchSnap.CachedEntries!];
		tab.ActiveSearchMatcher = !string.IsNullOrWhiteSpace(searchSnap.Query)
			? new FileQueryMatcher(searchSnap.Query, useRegex: searchSnap.FilterProfile.UseRegex, caseSensitive: searchSnap.FilterProfile.CaseSensitive)
			: FileQueryMatcher.Empty;
		tab.SearchBuffer.Clear();
		tab.SearchBuffer.AddRange(restoredEntries);
		ApplyGroupingToTabEntries(tab, restoredEntries);
		tab.FilterOrSearchStatusBadge = searchSnap.StatusBadge;
		tab.EmptyMessage = searchSnap.EmptyMessage;
		tab.StatusSummaryText = !string.IsNullOrEmpty(searchSnap.StatusSummaryText)
			? searchSnap.StatusSummaryText
			: LocalizationManager.FormatText(AppStrings.Search_MatchedCountFormat, tab.Entries.Length.ToString("N0"));
		tab.HorizontalScrollOffset = 0.0;
		tab.VerticalScrollOffset = rememberSelection ? Math.Max(0.0, target.VerticalOffset) : 0.0;

		if (rememberSelection && tab.Entries.Length > 0) {
			HashSet<string> selSet = target.SelectedItemPaths is not null
				? new HashSet<string>(target.SelectedItemPaths, StringComparer.OrdinalIgnoreCase)
				: [];
			if (selSet.Count == 0 && !string.IsNullOrEmpty(target.FocusedItemPath)) {
				_ = selSet.Add(target.FocusedItemPath);
			}
			if (selSet.Count > 0) {
				tab.SelectionModel.RestoreByPaths(tab.Entries, selSet, target.FocusedItemPath);
			}
			if (tab.SelectionModel.SelectedCount == 0) {
				tab.SelectionModel.Reset(tab.Entries.Length, initialSelectedIndex: 0);
			}
		} else {
			tab.SelectionModel.Reset(tab.Entries.Length, initialSelectedIndex: tab.Entries.Length > 0 ? 0 : -1);
		}

		tab.RefreshTabVisualIdentity();
		if (ReferenceEquals(tab, ActiveTab)) {
			SyncActiveTabStateToWorkspace(tab, syncTree: false);
		}
		SaveTabsAndColumnsToSession();
	}

	#endregion

	#region 状态同步与会话持久化

	private void AttachActiveTabSubscriptions(ExplorerTabViewModel tab) {
		tab.SelectionModel.SelectionChanged += UpdateSelectionSummary;
		tab.SelectionModel.MarqueeSelectionCompleted += OnActiveTabMarqueeSelectionCompleted;
		tab.History.HistoryChanged += UpdateNavigationCommandStates;
	}

	private void DetachActiveTabSubscriptions(ExplorerTabViewModel? tab) {
		if (tab is null) {
			return;
		}
		tab.SelectionModel.SelectionChanged -= UpdateSelectionSummary;
		tab.SelectionModel.MarqueeSelectionCompleted -= OnActiveTabMarqueeSelectionCompleted;
		tab.History.HistoryChanged -= UpdateNavigationCommandStates;
	}

	private void OnActiveTabMarqueeSelectionCompleted() {
		PreviewPane.FlushPendingTargetUpdate();
		UpdateSelectionSummary();
	}

	private static bool TryCaptureAllSelectedFastPath(ExplorerTabViewModel tab, out string? focusedPath) {
		int count = tab.Entries.Length;
		if (count > 4096 && tab.SelectionModel.IsAllSelected && tab.SelectionModel.SelectedCount == count) {
			int focusedIdx = tab.SelectionModel.FocusedIndex;
			focusedPath = (uint)focusedIdx < (uint)count ? tab.Entries[focusedIdx].FullPath : null;
			return true;
		}
		focusedPath = null;
		return false;
	}

	private void CaptureOutgoingScrollOffsets() {
		if (ActiveTab is not null && QueryCurrentScrollOffsets is not null) {
			(double h, double v) = QueryCurrentScrollOffsets();
			ActiveTab.HorizontalScrollOffset = h;
			ActiveTab.VerticalScrollOffset = v;
		}
	}

	public void FlushActiveSelectionMemory() {
		CaptureOutgoingScrollOffsets();
		selectionMemory.FlushToDisk();
	}

	private void SyncActiveTabHeaderOnly(ExplorerTabViewModel tab) {
		CurrentLocation = tab.CurrentLocation;
		CurrentTabTitle = tab.Title;
		RaiseGitWorkbenchVisibilityProperties();
		UpdateNavigationCommandStates();
	}

	private void SyncActiveTabStateToWorkspace(ExplorerTabViewModel tab, bool syncTree) {
		CurrentLocation = tab.CurrentLocation;
		CurrentTabTitle = tab.Title;
		RefreshTabCloseButtonsVisibility();

		DetailsColumnMode colMode = tab.IsShowingSearchResults
			? DetailsColumnMode.SearchResults
			: tab.IsBranchViewActive
				? DetailsColumnMode.BranchView
				: (tab.CurrentLocation.Kind switch {
					LocationKind.ThisPc => DetailsColumnMode.ThisPc,
					LocationKind.RecycleBin => DetailsColumnMode.RecycleBin,
					_ => DetailsColumnMode.NormalDirectory,
				});

		suppressColumnMutationTracking = true;
		IReadOnlyList<ColumnStateSnapshot> dirSnap = tab.DirectoryColumnSnapshots.Count > 0
			? tab.DirectoryColumnSnapshots
			: (AppSettingsService.Instance.Model.DefaultDirectoryView.Columns.Count > 0
				? AppSettingsService.Instance.Model.DefaultDirectoryView.Columns
				: DetailsColumnLayout.CreateFactoryDirectorySnapshots());
		IReadOnlyList<ColumnStateSnapshot> pcSnap = tab.ThisPcColumnSnapshots.Count > 0
			? tab.ThisPcColumnSnapshots
			: (AppSettingsService.Instance.Model.DefaultThisPcView.Columns.Count > 0
				? AppSettingsService.Instance.Model.DefaultThisPcView.Columns
				: DetailsColumnLayout.CreateFactoryThisPcSnapshots());
		IReadOnlyList<ColumnStateSnapshot> branchSnap = tab.BranchColumnSnapshots.Count > 0
			? tab.BranchColumnSnapshots
			: DetailsColumnLayout.CreateFactoryBranchSnapshots();
		ColumnLayout.ApplySnapshots(dirSnap, pcSnap, null, branchSnap);
		ColumnLayout.SetColumnMode(colMode);
		suppressColumnMutationTracking = false;

		ListFontSize = NormalizeEvenFontSize(tab.ListFontSize > 0 ? tab.ListFontSize : 14);
		int tabThumbW = ThumbnailSizePresetModel.ClampDimension(tab.ThumbnailCardSize > 0 ? tab.ThumbnailCardSize : DefaultThumbnailCardSize);
		ThumbnailCardSize = tabThumbW;
		ThumbnailCardHeight = ThumbnailSizePresetModel.ResolveHeight(tabThumbW, tab.ThumbnailCardHeight);
		WaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(tab.WaterfallBaseSize);
		CurrentWaterfallOrientation = Enum.IsDefined(tab.WaterfallOrientation) ? tab.WaterfallOrientation : WaterfallOrientation.Horizontal;
		CurrentWaterfallLabelMode = Enum.IsDefined(tab.WaterfallLabelMode) ? tab.WaterfallLabelMode : WaterfallLabelMode.HoverOverlay;
		CurrentThumbnailStretchMode = Enum.IsDefined(tab.ThumbnailStretchMode) ? tab.ThumbnailStretchMode : ThumbnailStretchMode.UniformToFill;
		GroupOptions = tab.GroupOptions;
		CurrentViewMode = tab.ViewMode;

		suppressWorkspaceSync = true;
		try {
			ActiveQueryText = tab.PendingSearchInputText ?? tab.FilterOrSearchQuery;
			ActiveSearchFilterProfile = tab.SearchFilterProfile;
			IsRecursiveSearchMode = tab.IsRecursiveSearchMode;
			WorkbenchRootPathText = !string.IsNullOrWhiteSpace(tab.SearchRootPath)
				? tab.SearchRootPath
				: (tab.CurrentLocation.IsArchiveLocation ? tab.CurrentLocation.AddressText : tab.CurrentLocation.Path);
			IsSearchWorkbenchExpanded = tab.IsSearchWorkbenchExpanded;
		} finally {
			suppressWorkspaceSync = false;
		}
		IsDedicatedSearchTab = tab.IsDedicatedSearchTab;
		IsShowingSearchResults = tab.IsShowingSearchResults;
		IsSearchRunning = tab.IsSearchRunning;
		IsBranchViewActive = tab.IsBranchViewActive;
		IsBranchScanning = tab.IsBranchScanning;
		IsBranchProcessing = tab.IsBranchProcessing;
		BranchIncludeFolders = tab.BranchIncludeFolders;
		BranchMaxDepth = tab.BranchMaxDepth;
		BranchIncludeArchives = tab.BranchIncludeArchives;
		CurrentSearchRootPath = tab.SearchRootPath;
		FilterOrSearchBadgeText = tab.FilterOrSearchStatusBadge;

		SortOptions = tab.SortOptions;
		IsErrorState = tab.IsErrorState;
		EmptyMessage = tab.EmptyMessage;
		ActiveSelectionModel = tab.SelectionModel;
		CurrentEntries = tab.Entries;
		CurrentGroupSections = tab.GroupSections;
		StatusSummaryText = tab.StatusSummaryText;
		StatusMetricsText = tab.StatusMetricsText;
		RaiseFolderViewRuleStatusChanged();
		RaiseBranchViewProperties();

		UpdateNavigationCommandStates();
		UpdateSelectionSummary();
		RefreshContextBanner();
		RaiseEmptyOverlayPropertiesChanged();
		ApplyScrollOffsetsRequested?.Invoke(tab.HorizontalScrollOffset, tab.VerticalScrollOffset);
		if (tab.IsShowingSearchResults || tab.IsBranchViewActive || tab.IsGitWorkbenchTab || tab.IsPluginWorkbenchTab) {
			directoryWatcher.StopWatching();
		} else {
			directoryWatcher.WatchLocation(tab.CurrentLocation);
		}
		RaiseGitWorkbenchVisibilityProperties();

		RaisePropertyChanged(nameof(TreeController));
		if (!tab.IsGitWorkbenchTab && !tab.IsPluginWorkbenchTab) {
			if (IsIndependentTreePerTab) {
				if (syncTree || tab.HasLoadedOnce) {
					SyncTabTreeCore(tab, forceLocationSync: syncTree);
				}
			} else if (syncTree) {
				_ = sharedTreeController.SyncToLocationAsync(tab.CurrentLocation);
			}
			SyncFolderThumbnailPreGeneration(forceAll: false);
		}
		WorkspaceSurfaceSynced?.Invoke();
	}

	private void SyncTabTreeCore(ExplorerTabViewModel tab, bool forceLocationSync) {
		FolderTreeController? donor = GetDriveDonorController();
		if (donor is not null) {
			tab.TreeController.SeedTopLevelFrom(donor);
		}

		if (tab.PendingTreeSnapshot is FolderTreeStateSnapshot snap) {
			tab.PendingTreeSnapshot = null;
			tab.HasTreeSyncedOnce = true;
			_ = tab.TreeController.RestoreStateSnapshotAsync(snap, donor);
			return;
		}

		if (forceLocationSync || !tab.HasTreeSyncedOnce) {
			tab.HasTreeSyncedOnce = true;
			_ = tab.TreeController.SyncToLocationAsync(tab.CurrentLocation);
		}
	}

	private void UpdateNavigationCommandStates() {
		CanGoBack = ActiveTab?.History.CanGoBack ?? false;
		CanGoForward = ActiveTab?.History.CanGoForward ?? false;
		CanGoUp = ActiveTab?.CurrentLocation.GetParent() is not null;

		GoBackCommand.RaiseCanExecuteChanged();
		GoForwardCommand.RaiseCanExecuteChanged();
		GoUpCommand.RaiseCanExecuteChanged();
	}

	private void SelectEntryByFullPath(ExplorerTabViewModel tab, string fullPath, bool scrollIntoView) {
		int idx = FindEntryIndexByFullPath(tab.Entries, fullPath);
		if (idx >= 0) {
			tab.SelectionModel.SelectSingle(idx);
			if (scrollIntoView && ReferenceEquals(tab, ActiveTab)) {
				ScrollRowIntoViewRequested?.Invoke(idx);
			}
		}
	}

	private static int FindEntryIndexByFullPath(FileEntry[] entries, string? fullPath) {
		if (string.IsNullOrEmpty(fullPath)) {
			return -1;
		}
		for (int i = 0; i < entries.Length; i++) {
			if (string.Equals(entries[i].FullPath, fullPath, StringComparison.OrdinalIgnoreCase)) {
				return i;
			}
		}
		return -1;
	}

	private static int FindTabIndexByLocation(IReadOnlyList<ExplorerTabViewModel> list, ExplorerLocation location) {
		for (int i = 0; i < list.Count; i++) {
			if (list[i].CurrentLocation == location) {
				return i;
			}
		}
		return -1;
	}

	private static ExplorerLocation ResolveInputToDirectoryLocation(string? raw, out string? fileToSelect) {
		fileToSelect = null;
		if (!ExplorerLocation.TryParse(raw, out ExplorerLocation parsed)) {
			return ExplorerLocation.ThisPc;
		}

		parsed = parsed.WithCanonicalCasing();
		if (parsed.Kind == LocationKind.LocalPath && File.Exists(parsed.Path) && !Directory.Exists(parsed.Path)) {
			string? parent = Path.GetDirectoryName(parsed.Path);
			if (!string.IsNullOrEmpty(parent)) {
				fileToSelect = parsed.Path;
				return ExplorerLocation.FromLocalPath(parent);
			}
		}

		return parsed;
	}

	private void OnColumnLayoutChanged() {
		if (!suppressColumnMutationTracking && ActiveTab is not null && !ActiveTab.IsShowingSearchResults) {
			if (ActiveTab.IsBranchViewActive) {
				ActiveTab.BranchColumnSnapshots = ColumnLayout.ExportBranchSnapshots();
			} else {
				(List<ColumnStateSnapshot> dirCols, List<ColumnStateSnapshot> pcCols) = ColumnLayout.ExportSnapshots();
				ActiveTab.DirectoryColumnSnapshots = dirCols;
				ActiveTab.ThisPcColumnSnapshots = pcCols;
			}
			ActiveTab.HasAdHocViewTweaks = true;
			TryAutoSaveActiveTabRule();
			RaiseFolderViewRuleStatusChanged();
		}
		SaveTabsAndColumnsToSession();
	}

	public void SaveTabsAndColumnsToSession(bool force = false) {
		if (suppressSessionAutoSave || (!autoPersistSession && !force)) {
			return;
		}

		ExplorerSessionModel session = ExplorerSessionService.Instance.Model;
		session.Tabs.Clear();
		int activeIdx = 0;

		for (int i = 0; i < Tabs.Count; i++) {
			ExplorerTabViewModel t = Tabs[i];
			if (t.IsClosing) {
				continue;
			}
			if (ReferenceEquals(t, ActiveTab)) {
				activeIdx = session.Tabs.Count;
			}
			TabSessionItemModel item = TabSessionItemModel.FromTab(t);
			if (IsIndependentTreePerTab) {
				FolderTreeStateSnapshot? treeSnap = t.PendingTreeSnapshot ?? (t.HasTreeSyncedOnce ? t.TreeController.ExportStateSnapshot() : null);
				if (treeSnap is not null) {
					item.ExpandedTreePaths = [.. treeSnap.ExpandedLocalPaths];
					item.ExpandedQuickAccessTreePaths = treeSnap.ExpandedQuickAccessPaths is not null
						? [.. treeSnap.ExpandedQuickAccessPaths]
						: [];
					item.TreeSelectedPath = treeSnap.SelectedLocation?.CanonicalAddress;
					item.TreeSelectedInQuickAccess = treeSnap.IsSelectedInQuickAccess;
					item.TreeQuickAccessExpanded = treeSnap.IsQuickAccessExpanded;
					item.TreeThisPcExpanded = treeSnap.IsThisPcExpanded;
					item.TreeVerticalScrollOffset = treeSnap.VerticalScrollOffset;
				}
			}
			session.Tabs.Add(item);
		}

		session.ActiveTabIndex = activeIdx;
		session.IsWelcomePageSession = session.Tabs.Count == 0
			&& AppSettingsService.Instance.Model.LastTabCloseBehavior == LastTabCloseBehavior.ShowWelcomePage;
		session.IsPreviewPaneOpen = PreviewPane.IsOpen;
		(List<ColumnStateSnapshot> dirCols, List<ColumnStateSnapshot> pcCols) = ColumnLayout.ExportSnapshots();
		session.DirectoryColumns = dirCols;
		session.ThisPcColumns = pcCols;
		session.SearchResultColumns = ColumnLayout.ExportSearchSnapshots();
		session.BranchViewColumns = ColumnLayout.ExportBranchSnapshots();
		ExplorerSessionService.Instance.SaveSettings();
	}

	public void SaveFullWindowSession(
		double left,
		double top,
		double width,
		double height,
		bool isMaximized,
		double sidebarWidth,
		double previewPaneWidth = 0,
		double previewPaneHeight = 0,
		double filterBoxWidth = 0
	) {
		ExplorerSessionModel session = ExplorerSessionService.Instance.Model;
		if (width >= 400 && height >= 300) {
			session.WindowWidth = Math.Round(width);
			session.WindowHeight = Math.Round(height);
		}
		if (!double.IsNaN(left) && !double.IsInfinity(left) && !double.IsNaN(top) && !double.IsInfinity(top)) {
			session.WindowLeft = Math.Round(left);
			session.WindowTop = Math.Round(top);
		}
		session.IsMaximized = isMaximized;
		if (sidebarWidth is >= 140 and <= 600) {
			session.SidebarWidth = Math.Round(sidebarWidth);
		}
		if (previewPaneWidth is >= 220 and <= 760) {
			session.PreviewPaneWidth = Math.Round(previewPaneWidth);
		}
		if (previewPaneHeight is >= 140 and <= 680) {
			session.PreviewPaneHeight = Math.Round(previewPaneHeight);
		}
		if (filterBoxWidth is >= 140 and <= 680) {
			session.FilterBoxWidth = Math.Round(filterBoxWidth);
		}
		FlushActiveSelectionMemory();
		SaveTabsAndColumnsToSession(force: true);
	}

	public void AdjustListFontSize(int stepDirection) {
		int curIdx = Array.IndexOf(EvenFontSizeLadder, ListFontSize);
		if (curIdx < 0) {
			curIdx = 1;
		}
		int nextIdx = Math.Clamp(curIdx + (stepDirection > 0 ? 1 : -1), 0, EvenFontSizeLadder.Length - 1);
		int nextSize = EvenFontSizeLadder[nextIdx];
		if (nextSize == ListFontSize) {
			return;
		}

		ListFontSize = nextSize;
		if (ActiveTab is not null) {
			ActiveTab.ListFontSize = nextSize;
			ActiveTab.HasAdHocViewTweaks = true;
			TryAutoSaveActiveTabRule();
			RaiseFolderViewRuleStatusChanged();
		}
		RaisePropertyChanged(nameof(ViewSizeStatusText));
		RaisePropertyChanged(nameof(ViewSizeStatusIcon));
		RaisePropertyChanged(nameof(ViewSizeStatusShortText));
		SaveTabsAndColumnsToSession();
	}

	private void UpdateSelectionSummary() {
		SyncFocusedEntryToPreviewPane();
		RaiseCommandBarContextualStateChanged();

		if (ActiveTab is null || ActiveTab.SelectionModel.SelectedCount == 0) {
			SelectionSummaryText = string.Empty;
			return;
		}

		if (ActiveTab.SelectionModel.IsMarqueeSelecting && ActiveTab.SelectionModel.SelectedCount > 4096) {
			SelectionSummaryText = LocalizationManager.FormatText(AppStrings.SelStatus_CountFormat, ActiveTab.SelectionModel.SelectedCount.ToString("N0"));
			return;
		}

		FileSelectionStats stats = ActiveTab.SelectionModel.ComputeStats(
			ActiveTab.Entries,
			static dirPath => FolderSizeService.Instance.TryGetCachedMetrics(dirPath, out FolderSizeMetrics m) ? m.TotalBytes : -1L
		);
		if (ActiveTab.CurrentLocation.Kind == LocationKind.ThisPc) {
			SelectionSummaryText = LocalizationManager.FormatText(AppStrings.SelStatus_DrivesFormat, stats.SelectedCount.ToString("N0"));
			return;
		}

		FileSizeUnitMode unitMode = AppSettingsService.Instance.Model.StatusBarSizeUnitMode;
		if (stats.SelectedFileCount > 0 && stats.SelectedDirectoryCount > 0) {
			string sizePart = FileFormatHelper.FormatSizeByMode(stats.TotalKnownBytes, unitMode);
			SelectionSummaryText = LocalizationManager.FormatText(AppStrings.SelStatus_MixedFormat, stats.SelectedCount.ToString("N0"), stats.SelectedDirectoryCount.ToString("N0"), stats.SelectedFileCount.ToString("N0"), sizePart);
		} else if (stats.SelectedFileCount > 0) {
			string sizePart = FileFormatHelper.FormatSizeByMode(stats.TotalSelectedFileBytes, unitMode);
			SelectionSummaryText = LocalizationManager.FormatText(AppStrings.SelStatus_FilesFormat, stats.SelectedFileCount.ToString("N0"), sizePart);
		} else if (stats.CalculatedDirectoryCount > 0) {
			string sizePart = FileFormatHelper.FormatSizeByMode(stats.TotalKnownBytes, unitMode);
			SelectionSummaryText = stats.CalculatedDirectoryCount == stats.SelectedDirectoryCount
				? LocalizationManager.FormatText(AppStrings.SelStatus_DirsSizedFormat, stats.SelectedDirectoryCount.ToString("N0"), sizePart)
				: LocalizationManager.FormatText(AppStrings.SelStatus_DirsPartialSizedFormat, stats.SelectedDirectoryCount.ToString("N0"), stats.CalculatedDirectoryCount.ToString("N0"), sizePart);
		} else {
			SelectionSummaryText = LocalizationManager.FormatText(AppStrings.SelStatus_DirsFormat, stats.SelectedDirectoryCount.ToString("N0"));
		}
	}

	private void SyncFocusedEntryToPreviewPane() {
		if (ActiveTab is null || ActiveTab.SelectionModel.SelectedCount == 0 || ActiveTab.Entries.Length == 0) {
			PreviewPane.UpdateTargetEntry(null);
			QuickLookSelectionSynced?.Invoke(null, -1, ActiveTab?.Entries.Length ?? 0);
			PluginManagerService.Instance.NotifyWorkspaceContextChanged(CurrentLocalDirectoryPath, []);
			return;
		}

		int totalCount = ActiveTab.Entries.Length;
		int selMin = ActiveTab.SelectionModel.MinSelectedIndex;
		int selMax = ActiveTab.SelectionModel.MaxSelectedIndex;
		int scanLo = selMin >= 0 ? Math.Clamp(selMin, 0, totalCount - 1) : 0;
		int scanHi = selMax >= scanLo ? Math.Clamp(selMax, scanLo, totalCount - 1) : totalCount - 1;

		List<string> selectedPathsForPlugins = [];
		if (selMin >= 0) {
			for (int p = scanLo; p <= scanHi; p++) {
				if (ActiveTab.SelectionModel.IsSelected(p)) {
					selectedPathsForPlugins.Add(ActiveTab.Entries[p].FullPath);
					if (selectedPathsForPlugins.Count >= 64) {
						break;
					}
				}
			}
		}
		PluginManagerService.Instance.NotifyWorkspaceContextChanged(CurrentLocalDirectoryPath, selectedPathsForPlugins);

		bool isMarqueeActive = ActiveTab.SelectionModel.IsMarqueeSelecting;
		int focused = ActiveTab.SelectionModel.FocusedIndex;
		if ((uint)focused < (uint)totalCount && ActiveTab.SelectionModel.IsSelected(focused)) {
			FileEntry focusedEntry = ActiveTab.Entries[focused];
			PreviewPane.UpdateTargetEntry(focusedEntry, deferForInteraction: isMarqueeActive);
			QuickLookSelectionSynced?.Invoke(focusedEntry.Kind == FileEntryKind.Drive ? null : focusedEntry, focused, totalCount);
			return;
		}

		if (selMin >= 0) {
			for (int i = scanLo; i <= scanHi; i++) {
				if (ActiveTab.SelectionModel.IsSelected(i)) {
					FileEntry firstSelected = ActiveTab.Entries[i];
					PreviewPane.UpdateTargetEntry(firstSelected, deferForInteraction: isMarqueeActive);
					QuickLookSelectionSynced?.Invoke(firstSelected.Kind == FileEntryKind.Drive ? null : firstSelected, i, totalCount);
					return;
				}
			}
		}

		PreviewPane.UpdateTargetEntry(null);
		QuickLookSelectionSynced?.Invoke(null, -1, totalCount);
	}

	private void OnNativeIconsLoaded(IReadOnlyList<string> loadedPaths) {
		if (isDisposed) {
			return;
		}
		System.Windows.Threading.Dispatcher? uiDisp = Application.Current?.Dispatcher;
		if (uiDisp is not null && !uiDisp.CheckAccess()) {
			_ = uiDisp.BeginInvoke(RefreshAllTabIcons);
			return;
		}
		RefreshAllTabIcons();
	}

	private void RefreshAllTabIcons() {
		if (isDisposed) {
			return;
		}
		foreach (ExplorerTabViewModel tab in Tabs) {
			if (!tab.IsSearchTabVisual) {
				tab.RefreshTabIconOnly();
			}
		}
	}

	private void OnFolderSizeOrDisplaySettingsChanged() {
		if (isDisposed) {
			return;
		}
		System.Windows.Threading.Dispatcher? uiDisp = Application.Current?.Dispatcher;
		if (uiDisp is not null && !uiDisp.CheckAccess()) {
			_ = uiDisp.BeginInvoke(() => {
				if (isDisposed) {
					return;
				}
				RaiseUiSpacingPropertiesChanged();
				RefreshAllTabIcons();
				RefreshTabCloseButtonsVisibility();
				if (ActiveTab is null) {
					RefreshWelcomePageData();
				}
				UpdateSelectionSummary();
			});
			return;
		}
		RaiseUiSpacingPropertiesChanged();
		RefreshAllTabIcons();
		RefreshTabCloseButtonsVisibility();
		if (ActiveTab is null) {
			RefreshWelcomePageData();
		}
		UpdateSelectionSummary();
	}

	private static long ResolveEffectiveEntrySize(FileEntry entry) {
		if (entry.Kind == FileEntryKind.Directory) {
			return FolderSizeService.Instance.TryGetCachedMetrics(entry.FullPath, out FolderSizeMetrics m)
				? m.TotalBytes
				: entry.SizeBytes;
		}
		return entry.SizeBytes;
	}

	private static FileEntryComparer CreateEntryComparer(FileSortOptions sortOptions, string? branchTreeRootPath = null) {
		Func<FileEntry, long>? numericMeta = sortOptions.Column switch {
			FileSortColumn.ImageDimensions => static e => FileExtendedMetadataService.Instance.QueryMetadata(
				in e,
				needDimensions: true,
				needMediaInfo: false,
				needFileVersion: false,
				autoQueue: true
			).PixelArea,
			FileSortColumn.MediaDuration => static e => FileExtendedMetadataService.Instance.QueryMetadata(
				in e,
				needDimensions: false,
				needMediaInfo: true,
				needFileVersion: false,
				autoQueue: true
			).DurationTicks,
			_ => null,
		};

		Func<FileEntry, string?>? textMeta = sortOptions.Column switch {
			FileSortColumn.FileVersion => static e => FileExtendedMetadataService.Instance.QueryMetadata(
				in e,
				needDimensions: false,
				needMediaInfo: false,
				needFileVersion: true,
				autoQueue: true
			).FileVersionText,
			FileSortColumn.FileHash => static e => FileExtendedMetadataService.Instance.GetCachedHash(
				in e,
				AppSettingsService.Instance.Model.PreferredHashAlgorithm,
				out _
			),
			FileSortColumn.ParentPath => static e => RecycleBinService.Instance.TryGetMetadata(e.FullPath, out RecycleBinEntryMetadata rb)
				? rb.OriginalDirectory
				: Path.GetDirectoryName(e.FullPath),
			_ => null,
		};

		return new FileEntryComparer(
			sortOptions,
			static e => FileIconService.Instance.GetTypeDescription(in e),
			ResolveEffectiveEntrySize,
			numericMeta,
			textMeta,
			branchTreeRootPath
		);
	}

	private void OnExtendedMetadataUpdated() {
		if (isDisposed) {
			return;
		}

		void ApplyOnUi() {
			if (isDisposed || ActiveTab is null) {
				return;
			}
			if (ActiveTab.SortOptions.Column is FileSortColumn.ImageDimensions
				or FileSortColumn.MediaDuration
				or FileSortColumn.FileVersion
				or FileSortColumn.FileHash) {
				ResortTabEntriesInPlace(ActiveTab);
			}
		}

		System.Windows.Threading.Dispatcher? uiDisp = Application.Current?.Dispatcher;
		if (uiDisp is not null && !uiDisp.CheckAccess()) {
			_ = uiDisp.BeginInvoke(ApplyOnUi);
			return;
		}
		ApplyOnUi();
	}

	public Task CalculateAllFileHashesInActiveTabAsync() {
		if (ActiveTab is null) {
			return Task.CompletedTask;
		}
		if (ActiveTab.CurrentLocation.Kind == LocationKind.ThisPc) {
			StatusMetricsText = AppStrings.HashVm_NeedConcreteDir;
			return Task.CompletedTask;
		}

		if (!IsThumbnailsView && !IsWaterfallView) {
			_ = ColumnLayout.EnsureColumnVisible(DetailsColumnKind.FileHash);
		}

		return CalculateFileHashesForTabCoreAsync(ActiveTab, ActiveTab.Entries);
	}

	public Task CalculateSelectedFileHashesAsync() {
		if (ActiveTab is null) {
			return Task.CompletedTask;
		}

		List<FileEntry> selected = ActiveTab.SelectionModel.GetSelectedEntries(ActiveTab.Entries);
		List<FileEntry> fileOnly = new(selected.Count);
		foreach (FileEntry item in selected) {
			if (item.Kind == FileEntryKind.File && !string.IsNullOrEmpty(item.FullPath)) {
				fileOnly.Add(item);
			}
		}

		if (fileOnly.Count == 0) {
			StatusMetricsText = AppStrings.HashVm_NeedFileSelected;
			return Task.CompletedTask;
		}

		if (!IsThumbnailsView && !IsWaterfallView) {
			_ = ColumnLayout.EnsureColumnVisible(DetailsColumnKind.FileHash);
		}

		return CalculateFileHashesForTabCoreAsync(ActiveTab, fileOnly);
	}

	public bool StopActiveHashCalculation() {
		if (ActiveTab is null || !ActiveTab.IsCalculatingHashes) {
			return false;
		}
		ActiveTab.CancelHashCalculation();
		ActiveTab.StatusMetricsText = AppStrings.HashVm_Aborted;
		StatusMetricsText = ActiveTab.StatusMetricsText;
		return true;
	}

	public void CopySelectedFileHashesToClipboard() {
		if (ActiveTab is null) {
			return;
		}

		FileHashAlgorithm algo = AppSettingsService.Instance.Model.PreferredHashAlgorithm;
		List<FileEntry> selected = ActiveTab.SelectionModel.GetSelectedEntries(ActiveTab.Entries);
		List<(string Name, string Hash)> pairs = [];
		foreach (FileEntry item in selected) {
			if (item.Kind == FileEntryKind.File) {
				string? hex = FileExtendedMetadataService.Instance.GetCachedHash(in item, algo, out _);
				if (!string.IsNullOrEmpty(hex)) {
					pairs.Add((item.Name, hex));
				}
			}
		}

		if (pairs.Count == 0) {
			StatusMetricsText = AppStrings.HashVm_NotComputedYet;
			return;
		}

		string payload;
		if (pairs.Count == 1) {
			payload = pairs[0].Hash;
		} else {
			StringBuilder sb = new();
			for (int i = 0; i < pairs.Count; i++) {
				if (i > 0) {
					_ = sb.AppendLine();
				}
				_ = sb.Append(pairs[i].Hash).Append("  ").Append(pairs[i].Name);
			}
			payload = sb.ToString();
		}

		if (ExplorerClipboardService.Instance.SetPlainText(payload)) {
			string algoLabel = algo == FileHashAlgorithm.Sha256 ? "SHA-256" : "XXH3";
			StatusMetricsText = pairs.Count == 1
				? LocalizationManager.FormatText(AppStrings.HashVm_CopiedSingleFormat, algoLabel, pairs[0].Hash)
				: LocalizationManager.FormatText(AppStrings.HashVm_CopiedMultiFormat, pairs.Count, algoLabel);
		}
	}

	public void ClearAllFileHashCache() {
		FileExtendedMetadataService.Instance.ClearHashCache();
		if (ActiveTab is not null && ActiveTab.SortOptions.Column == FileSortColumn.FileHash) {
			ResortTabEntriesInPlace(ActiveTab);
		}
		StatusMetricsText = AppStrings.HashVm_ClearedCache;
	}

	private async Task CalculateFileHashesForTabCoreAsync(ExplorerTabViewModel tab, IReadOnlyList<FileEntry> targets) {
		List<FileEntry> files = [];
		for (int i = 0; i < targets.Count; i++) {
			if (targets[i].Kind == FileEntryKind.File && !string.IsNullOrEmpty(targets[i].FullPath)) {
				files.Add(targets[i]);
			}
		}

		if (files.Count == 0) {
			StatusMetricsText = AppStrings.HashVm_NoFilesInView;
			return;
		}

		FileHashAlgorithm algo = AppSettingsService.Instance.Model.PreferredHashAlgorithm;
		string algoLabel = algo == FileHashAlgorithm.Sha256 ? "SHA-256" : "XXH3";
		ColumnLayout.SyncHashColumnHeader(algo);

		(long calcVer, CancellationToken token) = tab.BeginNewHashCalcScope();
		Stopwatch sw = Stopwatch.StartNew();

		tab.StatusMetricsText = LocalizationManager.FormatText(AppStrings.HashVm_ComputingCountFormat, files.Count, algoLabel);
		if (ReferenceEquals(tab, ActiveTab)) {
			StatusMetricsText = tab.StatusMetricsText;
		}

		int completedCount = 0;
		try {
			completedCount = await FileExtendedMetadataService.Instance.CalculateHashesAsync(
				files,
				algo,
				(currentIdx, totalCount, fileName) => {
					if (totalCount > 1 && (currentIdx == 1 || (currentIdx & 3) == 0)) {
						System.Windows.Threading.Dispatcher? uiDisp = Application.Current?.Dispatcher;
						if (uiDisp is not null) {
							_ = uiDisp.BeginInvoke(() => {
								if (!isDisposed && tab.IsCalculatingHashes && calcVer == tab.CurrentHashCalcVersion) {
									tab.StatusMetricsText = LocalizationManager.FormatText(AppStrings.HashVm_ComputingProgressFormat, algoLabel, currentIdx, totalCount, fileName);
									if (ReferenceEquals(tab, ActiveTab)) {
										StatusMetricsText = tab.StatusMetricsText;
									}
								}
							});
						}
					}
				},
				token
			);
		} catch (OperationCanceledException) {
			return;
		}

		if (isDisposed || calcVer != tab.CurrentHashCalcVersion) {
			return;
		}

		tab.IsCalculatingHashes = false;
		if (tab.SortOptions.Column == FileSortColumn.FileHash) {
			ResortTabEntriesInPlace(tab);
		}

		if (files.Count == 1) {
			FileEntry single = files[0];
			string? singleHex = FileExtendedMetadataService.Instance.GetCachedHash(in single, algo, out _);
			tab.StatusMetricsText = !string.IsNullOrEmpty(singleHex)
				? $"{algoLabel}: {singleHex} ({FileFormatHelper.FormatDurationMs(sw.Elapsed.TotalMilliseconds)})"
				: LocalizationManager.FormatText(AppStrings.HashVm_ReadFailedFormat, single.Name);
		} else {
			tab.StatusMetricsText = LocalizationManager.FormatText(AppStrings.HashVm_CompletedFormat, completedCount, algoLabel, FileFormatHelper.FormatDurationMs(sw.Elapsed.TotalMilliseconds));
		}

		if (ReferenceEquals(tab, ActiveTab)) {
			StatusMetricsText = tab.StatusMetricsText;
		}
	}

	public Task CalculateAllFolderSizesInActiveTabAsync() {
		if (ActiveTab is null) {
			return Task.CompletedTask;
		}
		if (ActiveTab.CurrentLocation.Kind == LocationKind.ThisPc) {
			StatusMetricsText = AppStrings.FolderSizeVm_ThisPcDirect;
			return Task.CompletedTask;
		}

		List<string> dirs = CollectDirectoryPaths(ActiveTab.Entries, onlyUncached: false);
		if (dirs.Count == 0) {
			StatusMetricsText = AppStrings.FolderSizeVm_NoFoldersInView;
			return Task.CompletedTask;
		}

		return CalculateFolderSizesForTabCoreAsync(ActiveTab, dirs, isSilentAutoRun: false);
	}

	public async Task CalculateSelectedOrSpecificFoldersAsync(IReadOnlyList<string> folderPaths) {
		if (folderPaths is null || folderPaths.Count == 0) {
			return;
		}

		if (ActiveTab is not null) {
			await CalculateFolderSizesForTabCoreAsync(ActiveTab, folderPaths, isSilentAutoRun: false);
			return;
		}

		await FolderSizeService.Instance.CalculateFoldersAsync(folderPaths);
	}

	public bool StopActiveFolderSizeCalculation() {
		if (ActiveTab is null || !ActiveTab.IsCalculatingFolderSizes) {
			return false;
		}
		ActiveTab.CancelFolderSizeCalculation();
		ActiveTab.StatusMetricsText = AppStrings.FolderSizeVm_Aborted;
		StatusMetricsText = ActiveTab.StatusMetricsText;
		return true;
	}

	public void ClearCurrentDirectoryFolderSizeCache() {
		if (string.IsNullOrEmpty(CurrentLocalDirectoryPath)) {
			return;
		}
		FolderSizeService.Instance.ClearDirectoryChildrenCache(CurrentLocalDirectoryPath);
		if (ActiveTab is not null && ActiveTab.SortOptions.Column == FileSortColumn.Size) {
			ResortTabEntriesInPlace(ActiveTab);
		}
		StatusMetricsText = AppStrings.FolderSizeVm_ClearedCurrentCache;
	}

	public void ClearAllFolderSizeCache() {
		FolderSizeService.Instance.ClearAllCache();
		if (ActiveTab is not null && ActiveTab.SortOptions.Column == FileSortColumn.Size) {
			ResortTabEntriesInPlace(ActiveTab);
		}
		StatusMetricsText = AppStrings.FolderSizeVm_ClearedAllCache;
	}

	private async Task CalculateFolderSizesForTabCoreAsync(
		ExplorerTabViewModel tab,
		IReadOnlyList<string> folderPaths,
		bool isSilentAutoRun
	) {
		List<string> targets = new(folderPaths.Count);
		HashSet<string> dedup = new(StringComparer.OrdinalIgnoreCase);
		foreach (string raw in folderPaths) {
			if (!string.IsNullOrWhiteSpace(raw)) {
				string norm = ExplorerLocation.NormalizeLocalPath(raw);
				if (norm.Length > 0 && dedup.Add(norm)) {
					targets.Add(norm);
				}
			}
		}

		if (targets.Count == 0) {
			return;
		}

		(long calcVer, CancellationToken token) = tab.BeginNewFolderSizeScope();
		Stopwatch sw = Stopwatch.StartNew();
		int completedFolders = 0;

		if (!isSilentAutoRun) {
			tab.StatusMetricsText = LocalizationManager.FormatText(AppStrings.FolderSizeVm_ComputingCountFormat, targets.Count);
			if (ReferenceEquals(tab, ActiveTab)) {
				StatusMetricsText = tab.StatusMetricsText;
			}
		}

		await FolderSizeService.Instance.CalculateFoldersAsync(
			targets,
			(_folderPath, metrics) => {
				if (!metrics.IsPartialInProgress) {
					int done = Interlocked.Increment(ref completedFolders);
					if (!isSilentAutoRun && targets.Count > 1 && (done & 3) == 0) {
						System.Windows.Threading.Dispatcher? uiDisp = Application.Current?.Dispatcher;
						if (uiDisp is not null) {
							_ = uiDisp.BeginInvoke(() => {
								if (!isDisposed && tab.IsCalculatingFolderSizes && calcVer == tab.CurrentFolderSizeVersion) {
									tab.StatusMetricsText = LocalizationManager.FormatText(AppStrings.FolderSizeVm_ComputingProgressFormat, done, targets.Count);
									if (ReferenceEquals(tab, ActiveTab)) {
										StatusMetricsText = tab.StatusMetricsText;
									}
								}
							});
						}
					}
				}
			},
			token
		);

		if (isDisposed || calcVer != tab.CurrentFolderSizeVersion) {
			return;
		}

		tab.IsCalculatingFolderSizes = false;

		if (tab.SortOptions.Column == FileSortColumn.Size) {
			ResortTabEntriesInPlace(tab);
		}

		if (!isSilentAutoRun) {
			tab.StatusMetricsText = targets.Count == 1
				? LocalizationManager.FormatText(AppStrings.FolderSizeVm_CompletedSingleFormat, Path.GetFileName(targets[0]) switch { { Length: > 0 } n => n, _ => targets[0] }, FileFormatHelper.FormatDurationMs(sw.Elapsed.TotalMilliseconds))
				: LocalizationManager.FormatText(AppStrings.FolderSizeVm_CompletedMultiFormat, targets.Count, FileFormatHelper.FormatDurationMs(sw.Elapsed.TotalMilliseconds));
			if (ReferenceEquals(tab, ActiveTab)) {
				StatusMetricsText = tab.StatusMetricsText;
			}
		}

		if (ReferenceEquals(tab, ActiveTab)) {
			UpdateSelectionSummary();
		}
	}

	private void ResortTabEntriesInPlace(ExplorerTabViewModel tab) {
		FileEntryComparer comparer = CreateEntryComparer(tab.SortOptions);
		if (tab.UnfilteredEntries.Length > 1 && !ReferenceEquals(tab.UnfilteredEntries, tab.Entries)) {
			_ = BranchTreeSorter.ParallelSortInPlace(tab.UnfilteredEntries, comparer);
		}

		FileEntry[] current = tab.Entries;
		if (current is null || current.Length <= 1) {
			return;
		}

		if (ReferenceEquals(tab, ActiveTab)) {
			CaptureOutgoingScrollOffsets();
		}
		bool allSelectedFastPath = TryCaptureAllSelectedFastPath(tab, out string? focusedPath);
		HashSet<string>? selectedPaths = allSelectedFastPath
			? null
			: tab.SelectionModel.CaptureSelectedPaths(current, out focusedPath);

		FileEntry[] sorted = new FileEntry[current.Length];
		Array.Copy(current, sorted, current.Length);
		if (!tab.GroupOptions.IsGrouped) {
			_ = BranchTreeSorter.ParallelSortInPlace(sorted, comparer);
		}

		if (ReferenceEquals(tab.UnfilteredEntries, current)) {
			tab.UnfilteredEntries = sorted;
		}
		ApplyGroupingToTabEntries(tab, sorted);
		if (allSelectedFastPath && tab.Entries.Length == current.Length) {
			tab.SelectionModel.RestoreAllSelected(tab.Entries, focusedPath);
		} else {
			tab.SelectionModel.RestoreByPaths(tab.Entries, selectedPaths, focusedPath);
		}

		if (ReferenceEquals(tab, ActiveTab)) {
			CurrentEntries = tab.Entries;
			CurrentGroupSections = tab.GroupSections;
			ApplyScrollOffsetsRequested?.Invoke(tab.HorizontalScrollOffset, tab.VerticalScrollOffset);
		}
	}

	private static List<string> CollectDirectoryPaths(ReadOnlySpan<FileEntry> entries, bool onlyUncached) {
		List<string> dirs = [];
		for (int i = 0; i < entries.Length; i++) {
			ref readonly FileEntry entry = ref entries[i];
			if (entry.Kind == FileEntryKind.Directory && !string.IsNullOrWhiteSpace(entry.FullPath)) {
				if (!onlyUncached || !FolderSizeService.Instance.TryGetCachedMetrics(entry.FullPath, out _)) {
					dirs.Add(entry.FullPath);
				}
			}
		}
		return dirs;
	}

	private static bool ShouldAutoCalculateLocation(ExplorerLocation location) {
		if (location.Kind != LocationKind.LocalPath || string.IsNullOrWhiteSpace(location.Path)) {
			return false;
		}
		if (location.Path.StartsWith(@"\\", StringComparison.Ordinal)) {
			return false;
		}
		try {
			string? root = Path.GetPathRoot(location.Path);
			if (!string.IsNullOrEmpty(root)) {
				DriveInfo di = new(root);
				if (di.DriveType is DriveType.Network or DriveType.CDRom) {
					return false;
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		return true;
	}

	private static int NormalizeEvenFontSize(int rawSize) {
		foreach (int candidate in EvenFontSizeLadder) {
			if (rawSize <= candidate) {
				return candidate;
			}
		}
		return EvenFontSizeLadder[^1];
	}

	private void OnThemeChanged() => UpdateThemeLabel();

	private void OnWindowsChanged() => UpdateWindowCount();

	private void UpdateThemeLabel() => CurrentThemeLabel = ThemeManager.Instance.Theme switch {
		AppTheme.Dark => AppStrings.Menu_ThemeDark,
		AppTheme.Light => AppStrings.Menu_ThemeLight,
		_ => AppStrings.Menu_ThemeSystem,
	};

	private void UpdateWindowCount() {
		int count = ExplorerWindowManager.Instance.WindowCount;
		OpenWindowCount = count > 0 ? count : 1;
	}

	#endregion

}
