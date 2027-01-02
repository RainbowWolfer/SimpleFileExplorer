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
	#region M6 实时过滤（Live Filter）、流式递归搜索与设置持久化

	public void ApplyLiveFilterToActiveTab(string? rawQuery) {
		ExplorerTabViewModel? tab = ActiveTab;
		if (tab is null) {
			return;
		}

		CancelInlineRenameRequested?.Invoke();

		if (tab.IsDedicatedSearchTab) {
			return;
		}

		if (tab.IsShowingSearchResults) {
			tab.CancelActiveSearch();
			tab.IsShowingSearchResults = false;
			tab.SearchRootPath = null;
			tab.SearchBuffer.Clear();
			if (tab.SortOptions.Column == FileSortColumn.ParentPath) {
				tab.SortOptions = FileSortOptions.Default;
			}
			tab.RefreshTabVisualIdentity();
			directoryWatcher.WatchLocation(tab.CurrentLocation);
		}

		string query = rawQuery ?? string.Empty;
		tab.IsRecursiveSearchMode = false;
		tab.FilterOrSearchQuery = query;
		tab.PendingSearchInputText = query;

		if (tab.IsBranchViewActive) {
			TryAutoSaveActiveTabRule();
			_ = ScheduleBranchViewRecomputeAsync(tab, resetScroll: true, preserveSelection: true, isFinalSnapshot: !tab.IsBranchScanning);
			return;
		}

		HashSet<string> prevSelected = tab.SelectionModel.CaptureSelectedPaths(tab.Entries, out string? prevFocus);

		FileQueryMatcher matcher = new(query);
		FileEntry[] filtered = ComputeLocalVisibleEntries(tab, out int hiddenNoiseCount);
		ApplyGroupingToTabEntries(tab, filtered);
		if (matcher.IsEmpty) {
			tab.EmptyMessage = (filtered.Length == 0 && hiddenNoiseCount > 0)
				? LocalizationManager.FormatText(AppStrings.Status_HiddenByRulesEmptyFormat, hiddenNoiseCount)
				: tab.UnfilteredEmptyMessage;
			tab.FilterOrSearchStatusBadge = string.Empty;
		} else {
			tab.EmptyMessage = LocalizationManager.FormatText(AppStrings.Status_NoFilterMatchFormat, matcher.RawQuery);
			tab.FilterOrSearchStatusBadge = LocalizationManager.FormatText(AppStrings.Filter_StatusBadgeFormat, filtered.Length.ToString("N0"), Math.Max(0, tab.UnfilteredEntries.Length - hiddenNoiseCount).ToString("N0"));
		}

		if (prevSelected.Count > 0) {
			tab.SelectionModel.RestoreByPaths(tab.Entries, prevSelected, prevFocus);
			if (tab.SelectionModel.SelectedCount == 0 && tab.Entries.Length > 0) {
				tab.SelectionModel.SelectSingle(0);
			}
		} else {
			tab.SelectionModel.Reset(tab.Entries.Length, initialSelectedIndex: tab.Entries.Length > 0 ? 0 : -1);
		}

		tab.VerticalScrollOffset = 0.0;
		TryAutoSaveActiveTabRule();
		SyncActiveTabStateToWorkspace(tab, syncTree: false);
	}

	public event Action? FocusSearchWorkbenchInputRequested;

	private static IReadOnlyList<SearchWorkbenchChoiceItem<SearchTargetKind>> CreateWorkbenchTargetChoices() => [
		new(SearchTargetKind.All, AppStrings.FilterBox_Type_All),
		new(SearchTargetKind.FilesOnly, AppStrings.FilterBox_Type_FilesOnly),
		new(SearchTargetKind.DirectoriesOnly, AppStrings.FilterBox_Type_FoldersOnly),
	];

	private static IReadOnlyList<SearchWorkbenchChoiceItem<SearchSizePreset>> CreateWorkbenchSizeChoices() => [
		new(SearchSizePreset.Any, AppStrings.SearchChoice_SizeAny),
		new(SearchSizePreset.EmptyZero, AppStrings.SearchChoice_SizeEmpty),
		new(SearchSizePreset.TinyUnder16KB, AppStrings.SearchChoice_SizeTiny),
		new(SearchSizePreset.Small16KBTo1MB, AppStrings.SearchChoice_SizeSmall),
		new(SearchSizePreset.Medium1MBTo100MB, AppStrings.SearchChoice_SizeMedium),
		new(SearchSizePreset.LargeOver100MB, AppStrings.SearchChoice_SizeLarge),
		new(SearchSizePreset.HugeOver1GB, AppStrings.SearchChoice_SizeHuge),
		new(SearchSizePreset.CustomRange, AppStrings.SearchChoice_SizeCustom),
	];

	private static IReadOnlyList<SearchWorkbenchChoiceItem<SearchDatePreset>> CreateWorkbenchDateChoices() => [
		new(SearchDatePreset.Any, AppStrings.SearchChoice_DateAny),
		new(SearchDatePreset.Today, AppStrings.Group_Date_Today),
		new(SearchDatePreset.Last24Hours, AppStrings.SearchChoice_Date24h),
		new(SearchDatePreset.Last7Days, AppStrings.SearchChoice_Date7d),
		new(SearchDatePreset.Last30Days, AppStrings.SearchChoice_Date30d),
		new(SearchDatePreset.Last1Year, AppStrings.SearchChoice_Date1y),
	];

	private static IReadOnlyList<SearchWorkbenchChoiceItem<int>> CreateWorkbenchDepthChoices() => [
		new(0, AppStrings.SearchChoice_DepthAll),
		new(1, AppStrings.SearchChoice_Depth1),
		new(2, AppStrings.SearchChoice_Depth2),
		new(3, AppStrings.SearchChoice_Depth3),
		new(5, AppStrings.SearchChoice_Depth5),
	];

	public IReadOnlyList<SearchWorkbenchChoiceItem<SearchTargetKind>> WorkbenchTargetKindChoices => field ??= CreateWorkbenchTargetChoices();

	public IReadOnlyList<SearchWorkbenchChoiceItem<SearchSizePreset>> WorkbenchSizePresetChoices => field ??= CreateWorkbenchSizeChoices();

	public IReadOnlyList<SearchWorkbenchChoiceItem<SearchDatePreset>> WorkbenchDatePresetChoices => field ??= CreateWorkbenchDateChoices();

	public IReadOnlyList<SearchWorkbenchChoiceItem<int>> WorkbenchMaxDepthChoices => field ??= CreateWorkbenchDepthChoices();

	public bool IsDedicatedSearchTab {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(IsDedicatedSearchTab))) {
				RaisePropertyChanged(nameof(StatusFilterActionLabel));
				RaiseSearchWorkbenchProperties();
				RaiseEmptyOverlayPropertiesChanged();
			}
		}
	}

	public bool IsSearchWorkbenchExpanded {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsSearchWorkbenchExpanded))) {
				if (!suppressWorkspaceSync && ActiveTab is not null) {
					ActiveTab.IsSearchWorkbenchExpanded = value;
					SaveTabsAndColumnsToSession();
				}
				RaiseSearchWorkbenchProperties();
			}
		}
	}

	public Visibility SearchWorkbenchVisibility =>
		(ContextBannerKind == ExplorerContextBannerKind.SearchResults && IsSearchWorkbenchExpanded)
			? Visibility.Visible
			: Visibility.Collapsed;

	public string SearchWorkbenchToggleLabel {
		get {
			int count = ActiveSearchFilterProfile.ActiveFilterCount;
			return count > 0 ? LocalizationManager.FormatText(AppStrings.Search_FiltersButtonCountFormat, count) : AppStrings.Search_FiltersButtonPlain;
		}
	}

	public IconNameEnum SearchWorkbenchToggleIcon =>
		IsSearchWorkbenchExpanded ? IconNameEnum.ChevronUp_Regular : IconNameEnum.ChevronDown_Regular;

	public Visibility SearchBannerDetachVisibility =>
		(ContextBannerKind == ExplorerContextBannerKind.SearchResults && !IsDedicatedSearchTab)
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility SearchBannerExitInPlaceVisibility =>
		(ContextBannerKind == ExplorerContextBannerKind.SearchResults && !IsDedicatedSearchTab)
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility SearchBannerOpenRootVisibility =>
		(ContextBannerKind == ExplorerContextBannerKind.SearchResults && IsDedicatedSearchTab)
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility SearchBannerStopVisibility =>
		(ContextBannerKind == ExplorerContextBannerKind.SearchResults && IsSearchRunning)
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility SearchBannerRerunVisibility =>
		(ContextBannerKind == ExplorerContextBannerKind.SearchResults && !IsSearchRunning)
			? Visibility.Visible
			: Visibility.Collapsed;

	public string WorkbenchRootPathText {
		get;
		set {
			if (SetProperty(ref field, value, nameof(WorkbenchRootPathText))) {
				if (!suppressWorkspaceSync && ActiveTab is not null && (ActiveTab.IsDedicatedSearchTab || ActiveTab.IsShowingSearchResults)) {
					ActiveTab.SearchRootPath = (value ?? string.Empty).Trim();
					ActiveTab.RefreshTabVisualIdentity();
					CurrentTabTitle = ActiveTab.Title;
				}
				RaiseSearchWorkbenchValidationProperties();
			}
		}
	} = string.Empty;

	public SearchTargetKind WorkbenchTargetKind {
		get => ActiveSearchFilterProfile.TargetKind;
		set => ActiveSearchFilterProfile = ActiveSearchFilterProfile with { TargetKind = value };
	}

	public bool WorkbenchUseRegex {
		get => ActiveSearchFilterProfile.UseRegex;
		set => ActiveSearchFilterProfile = ActiveSearchFilterProfile with { UseRegex = value };
	}

	public bool WorkbenchCaseSensitive {
		get => ActiveSearchFilterProfile.CaseSensitive;
		set => ActiveSearchFilterProfile = ActiveSearchFilterProfile with { CaseSensitive = value };
	}

	public SearchSizePreset WorkbenchSizePreset {
		get => ActiveSearchFilterProfile.SizePreset;
		set => ActiveSearchFilterProfile = ActiveSearchFilterProfile with { SizePreset = value };
	}

	public Visibility WorkbenchCustomSizeVisibility =>
		ActiveSearchFilterProfile.SizePreset == SearchSizePreset.CustomRange ? Visibility.Visible : Visibility.Collapsed;

	public string WorkbenchCustomMinSizeText {
		get => ActiveSearchFilterProfile.CustomMinSizeText;
		set => ActiveSearchFilterProfile = ActiveSearchFilterProfile with {
			SizePreset = SearchSizePreset.CustomRange,
			CustomMinSizeText = value ?? string.Empty,
		};
	}

	public string WorkbenchCustomMaxSizeText {
		get => ActiveSearchFilterProfile.CustomMaxSizeText;
		set => ActiveSearchFilterProfile = ActiveSearchFilterProfile with {
			SizePreset = SearchSizePreset.CustomRange,
			CustomMaxSizeText = value ?? string.Empty,
		};
	}

	public SearchDatePreset WorkbenchDatePreset {
		get => ActiveSearchFilterProfile.DatePreset;
		set => ActiveSearchFilterProfile = ActiveSearchFilterProfile with { DatePreset = value };
	}

	public int WorkbenchMaxDepth {
		get => ActiveSearchFilterProfile.MaxDepth;
		set => ActiveSearchFilterProfile = ActiveSearchFilterProfile with { MaxDepth = Math.Max(0, value) };
	}

	public string WorkbenchContentQuery {
		get => ActiveSearchFilterProfile.ContentQuery;
		set => ActiveSearchFilterProfile = ActiveSearchFilterProfile with { ContentQuery = value ?? string.Empty };
	}

	public bool WorkbenchApplyCustomHideRules {
		get => ActiveSearchFilterProfile.ApplyCustomHideRules;
		set => ActiveSearchFilterProfile = ActiveSearchFilterProfile with { ApplyCustomHideRules = value };
	}

	public bool WorkbenchIncludeHidden {
		get => ActiveSearchFilterProfile.ResolveIncludeHidden(ShowHiddenItems);
		set {
			bool? hiddenOverride = value == ShowHiddenItems ? null : value;
			ActiveSearchFilterProfile = ActiveSearchFilterProfile with { IncludeHiddenOverride = hiddenOverride };
		}
	}

	public bool WorkbenchSearchArchives {
		get => ActiveSearchFilterProfile.SearchInsideArchives;
		set => ActiveSearchFilterProfile = ActiveSearchFilterProfile with { SearchInsideArchives = value };
	}

	public bool WorkbenchFileFiltersEnabled =>
		ActiveSearchFilterProfile.TargetKind != SearchTargetKind.DirectoriesOnly;

	public string WorkbenchValidationErrorText {
		get {
			if (ContextBannerKind != ExplorerContextBannerKind.SearchResults) {
				return string.Empty;
			}
			RecursiveSearchFilterProfile p = ActiveSearchFilterProfile;
			string q = (ActiveQueryText ?? string.Empty).Trim();
			if (p.UseRegex && q.Length > 0) {
				FileQueryMatcher m = new(q, useRegex: true, caseSensitive: p.CaseSensitive);
				if (m.IsInvalidRegex) {
					return LocalizationManager.FormatText(AppStrings.FilterBox_Error_InvalidRegexFormat, m.RegexError);
				}
			}
			if (p.TargetKind != SearchTargetKind.DirectoriesOnly
				&& !p.TryResolveSizeBounds(out _, out _, out string? sizeErr)) {
				return sizeErr ?? AppStrings.Search_Err_InvalidSizeRange;
			}
			return string.Empty;
		}
	}

	public Visibility WorkbenchValidationVisibility =>
		string.IsNullOrEmpty(WorkbenchValidationErrorText) ? Visibility.Collapsed : Visibility.Visible;

	public bool CanExecuteWorkbenchSearch {
		get {
			if (!string.IsNullOrEmpty(WorkbenchValidationErrorText)) {
				return false;
			}
			string rootRaw = (WorkbenchRootPathText ?? string.Empty).Trim();
			if (string.IsNullOrEmpty(rootRaw)) {
				return false;
			}
			string q = (ActiveQueryText ?? string.Empty).Trim();
			return q.Length > 0 || ActiveSearchFilterProfile.CanRunWithoutNameQuery;
		}
	}

	public bool CanResetWorkbenchFilters => ActiveSearchFilterProfile.ActiveFilterCount > 0;

	public IDelegateCommand ToggleSearchWorkbenchCommand => field ??= new DelegateCommand(() => {
		IsSearchWorkbenchExpanded = !IsSearchWorkbenchExpanded;
		if (IsSearchWorkbenchExpanded) {
			FocusSearchWorkbenchInputRequested?.Invoke();
		}
	});

	public IDelegateCommand DetachSearchToNewTabCommand => field ??= new DelegateCommand(
		() => _ = DetachActiveSearchToNewTab(),
		() => ActiveTab is not null && ActiveTab.IsShowingSearchResults && !ActiveTab.IsDedicatedSearchTab
	);

	public IDelegateCommand StopActiveSearchCommand => field ??= new DelegateCommand(
		StopActiveSearch,
		() => IsSearchRunning
	);

	public IDelegateCommand ExitInPlaceSearchCommand => field ??= new DelegateCommand(
		ClearFilterOrExitSearch,
		() => ActiveTab is not null && !ActiveTab.IsDedicatedSearchTab && ActiveTab.IsShowingSearchResults
	);

	public IDelegateCommand OpenSearchRootFolderInNewTabCommand => field ??= new DelegateCommand(
		OpenSearchRootFolderInNewTab,
		() => ActiveTab is not null && (ActiveTab.IsDedicatedSearchTab || ActiveTab.IsShowingSearchResults)
	);

	public IDelegateCommand ExecuteWorkbenchSearchCommand => field ??= new DelegateCommand(
		() => _ = ExecuteWorkbenchSearchAsync(openInNewTab: false),
		() => CanExecuteWorkbenchSearch
	);

	public IDelegateCommand ExecuteWorkbenchSearchInNewTabCommand => field ??= new DelegateCommand(
		() => _ = ExecuteWorkbenchSearchAsync(openInNewTab: true),
		() => CanExecuteWorkbenchSearch
	);

	public IDelegateCommand ResetWorkbenchFiltersCommand => field ??= new DelegateCommand(
		() => ActiveSearchFilterProfile = RecursiveSearchFilterProfile.Default,
		() => CanResetWorkbenchFilters
	);

	public IDelegateCommand BrowseWorkbenchRootFolderCommand => field ??= new DelegateCommand(BrowseWorkbenchRootFolder);

	private void RaiseSearchWorkbenchProperties() {
		RaisePropertyChanged(nameof(SearchWorkbenchVisibility));
		RaisePropertyChanged(nameof(SearchWorkbenchToggleLabel));
		RaisePropertyChanged(nameof(SearchWorkbenchToggleIcon));
		RaisePropertyChanged(nameof(SearchBannerDetachVisibility));
		RaisePropertyChanged(nameof(SearchBannerExitInPlaceVisibility));
		RaisePropertyChanged(nameof(SearchBannerOpenRootVisibility));
		RaisePropertyChanged(nameof(SearchBannerStopVisibility));
		RaisePropertyChanged(nameof(SearchBannerRerunVisibility));
		RaisePropertyChanged(nameof(WorkbenchTargetKind));
		RaisePropertyChanged(nameof(WorkbenchUseRegex));
		RaisePropertyChanged(nameof(WorkbenchCaseSensitive));
		RaisePropertyChanged(nameof(WorkbenchSizePreset));
		RaisePropertyChanged(nameof(WorkbenchCustomSizeVisibility));
		RaisePropertyChanged(nameof(WorkbenchCustomMinSizeText));
		RaisePropertyChanged(nameof(WorkbenchCustomMaxSizeText));
		RaisePropertyChanged(nameof(WorkbenchDatePreset));
		RaisePropertyChanged(nameof(WorkbenchMaxDepth));
		RaisePropertyChanged(nameof(WorkbenchContentQuery));
		RaisePropertyChanged(nameof(WorkbenchApplyCustomHideRules));
		RaisePropertyChanged(nameof(WorkbenchIncludeHidden));
		RaisePropertyChanged(nameof(WorkbenchSearchArchives));
		RaisePropertyChanged(nameof(WorkbenchFileFiltersEnabled));
		RaisePropertyChanged(nameof(CanResetWorkbenchFilters));
		DetachSearchToNewTabCommand.RaiseCanExecuteChanged();
		StopActiveSearchCommand.RaiseCanExecuteChanged();
		ExitInPlaceSearchCommand.RaiseCanExecuteChanged();
		OpenSearchRootFolderInNewTabCommand.RaiseCanExecuteChanged();
		ResetWorkbenchFiltersCommand.RaiseCanExecuteChanged();
		RaiseSearchWorkbenchValidationProperties();
		if (IsDedicatedSearchTab) {
			RaiseEmptyOverlayPropertiesChanged();
		}
	}

	private void RaiseSearchWorkbenchValidationProperties() {
		RaisePropertyChanged(nameof(WorkbenchValidationErrorText));
		RaisePropertyChanged(nameof(WorkbenchValidationVisibility));
		RaisePropertyChanged(nameof(CanExecuteWorkbenchSearch));
		ExecuteWorkbenchSearchCommand.RaiseCanExecuteChanged();
		ExecuteWorkbenchSearchInNewTabCommand.RaiseCanExecuteChanged();
	}

	private static string StripRedundantSearchBadgePrefix(string badge) {
		string[] prefixes = [
			AppStrings.Search_Badge_PrefixResult,
			AppStrings.Search_Badge_PrefixMft,
			AppStrings.Search_Badge_PrefixArchive,
			AppStrings.Search_Badge_PrefixRunning,
			AppStrings.Search_Badge_PrefixStopped,
		];
		for (int i = 0; i < prefixes.Length; i++) {
			if (badge.StartsWith(prefixes[i], StringComparison.Ordinal)) {
				return badge[prefixes[i].Length..];
			}
		}
		return badge;
	}

	private ExplorerLocation ResolveEffectiveSearchScopeForNewTab(ExplorerLocation? explicitScope) {
		if (explicitScope is ExplorerLocation given && IsLocationRecursivelySearchable(given)) {
			return given;
		}
		if (ActiveTab is not null) {
			if (!string.IsNullOrWhiteSpace(ActiveTab.SearchRootPath)
				&& ExplorerLocation.TryParse(ActiveTab.SearchRootPath, out ExplorerLocation parsedRoot)
				&& IsLocationRecursivelySearchable(parsedRoot)) {
				return parsedRoot;
			}
			if (IsLocationRecursivelySearchable(ActiveTab.CurrentLocation)) {
				return ActiveTab.CurrentLocation;
			}
		}
		string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		if (!string.IsNullOrWhiteSpace(userProfile) && Directory.Exists(userProfile)) {
			return ExplorerLocation.FromLocalPath(userProfile);
		}
		return ExplorerLocation.FromLocalPath(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\");
	}

	private static bool IsLocationRecursivelySearchable(ExplorerLocation loc) => loc.IsArchiveLocation || (loc.Kind == LocationKind.LocalPath && !string.IsNullOrWhiteSpace(loc.Path));

	public async Task<ExplorerTabViewModel> OpenNewDedicatedSearchTabAsync(
		ExplorerLocation? scopeLocation = null,
		string? initialQuery = null,
		RecursiveSearchFilterProfile? initialProfile = null,
		bool autoExecute = false,
		bool? expandWorkbenchOverride = null
	) {
		ExplorerLocation scope = ResolveEffectiveSearchScopeForNewTab(scopeLocation);
		string trimmedQuery = (initialQuery ?? string.Empty).Trim();
		RecursiveSearchFilterProfile resolvedProfile = initialProfile ?? RecursiveSearchFilterProfile.Default;
		string rootPathText = scope.IsArchiveLocation ? scope.AddressText : scope.Path;
		bool canRunNow = autoExecute
			&& IsLocationRecursivelySearchable(scope)
			&& (trimmedQuery.Length > 0 || resolvedProfile.CanRunWithoutNameQuery);

		int insertIdx = ActiveTab is not null && Tabs.Contains(ActiveTab)
			? Tabs.IndexOf(ActiveTab) + 1
			: Tabs.Count;
		bool cloneTree = IsIndependentTreePerTab && ActiveTab is not null && ActiveTab.HasTreeSyncedOnce;

		ExplorerTabViewModel created = new(
			scope,
			isLocked: false,
			sortOptions: new FileSortOptions(FileSortColumn.Name, Ascending: true, FoldersFirst: true),
			viewMode: ExplorerViewMode.Details
		) {
			IsDedicatedSearchTab = true,
			IsRecursiveSearchMode = true,
			IsShowingSearchResults = true,
			IsSearchWorkbenchExpanded = expandWorkbenchOverride ?? !canRunNow,
			HasLoadedOnce = true,
			SearchRootPath = rootPathText,
			FilterOrSearchQuery = trimmedQuery,
			PendingSearchInputText = trimmedQuery,
			SearchFilterProfile = resolvedProfile,
			LastExecutedSearchFilterProfile = resolvedProfile,
			EmptyMessage = canRunNow
				? AppStrings.Search_Preparing
				: AppStrings.MainVm_Search_PromptInput,
			StatusSummaryText = canRunNow
				? AppStrings.Search_SearchingEllipsis
				: AppStrings.MainVm_Search_StatusAwaitingInput,
		};

		if (GetDriveDonorController() is FolderTreeController donor) {
			created.TreeController.SeedTopLevelFrom(donor);
		}
		created.MarkAnimateEnter();
		if (cloneTree && ActiveTab is not null) {
			created.TreeController.CloneFullStateFrom(ActiveTab.TreeController);
			created.HasTreeSyncedOnce = true;
		}
		created.RefreshTabVisualIdentity();

		Tabs.Insert(insertIdx, created);
		ActivateTabCore(created, triggerLoadIfNeeded: false, syncTree: !cloneTree);
		SaveTabsAndColumnsToSession();

		if (canRunNow) {
			await StartRecursiveSearchInTabAsync(created, trimmedQuery, resolvedProfile, scope, recordHistory: false);
		} else {
			FocusSearchWorkbenchInputRequested?.Invoke();
		}
		return created;
	}

	public async Task<ExplorerTabViewModel?> StartRecursiveSearchInNewTabAsync(
		string? rawQuery,
		RecursiveSearchFilterProfile? explicitProfile = null
	) {
		ExplorerTabViewModel? sourceTab = ActiveTab;
		RecursiveSearchFilterProfile profileToUse = explicitProfile
			?? sourceTab?.SearchFilterProfile
			?? ActiveSearchFilterProfile;
		string trimmed = (rawQuery ?? string.Empty).Trim();
		if (trimmed.Length == 0 && !profileToUse.CanRunWithoutNameQuery) {
			return null;
		}

		ExplorerLocation scope = ResolveEffectiveSearchScopeForNewTab(null);

		// 若原标签只是普通目录标签（尚未展示旧搜索结果），新开搜索 Tab 后清空原目录标签搜索框内的临时草稿，保持原目录标签干净
		if (sourceTab is not null && !sourceTab.IsDedicatedSearchTab && !sourceTab.IsShowingSearchResults) {
			sourceTab.PendingSearchInputText = sourceTab.FilterOrSearchQuery;
		}

		return await OpenNewDedicatedSearchTabAsync(
			scopeLocation: scope,
			initialQuery: trimmed,
			initialProfile: profileToUse,
			autoExecute: true,
			expandWorkbenchOverride: false
		);
	}

	public ExplorerTabViewModel? DetachActiveSearchToNewTab() {
		ExplorerTabViewModel? sourceTab = ActiveTab;
		if (sourceTab is null || sourceTab.IsDedicatedSearchTab || !sourceTab.IsShowingSearchResults) {
			return null;
		}

		CaptureOutgoingScrollOffsets();
		bool wasRunning = sourceTab.IsSearchRunning;
		string query = sourceTab.FilterOrSearchQuery;
		RecursiveSearchFilterProfile profile = sourceTab.SearchFilterProfile;
		string rootPath = sourceTab.SearchRootPath
			?? (sourceTab.CurrentLocation.IsArchiveLocation ? sourceTab.CurrentLocation.AddressText : sourceTab.CurrentLocation.Path);
		ExplorerLocation scopeLoc = ExplorerLocation.TryParse(rootPath, out ExplorerLocation parsed)
			? parsed
			: sourceTab.CurrentLocation;
		FileEntry[] entriesSnapshot = [.. sourceTab.Entries];
		List<FileEntry> bufferSnapshot = sourceTab.SearchBuffer.Count > 0 ? [.. sourceTab.SearchBuffer] : [.. entriesSnapshot];
		HashSet<string> selectedPaths = sourceTab.SelectionModel.CaptureSelectedPaths(sourceTab.Entries, out string? focusedPath);
		double capturedH = sourceTab.HorizontalScrollOffset;
		double capturedV = sourceTab.VerticalScrollOffset;
		string capturedEmpty = sourceTab.EmptyMessage;
		bool capturedExpanded = sourceTab.IsSearchWorkbenchExpanded;
		string capturedBadge = sourceTab.FilterOrSearchStatusBadge;
		string capturedStatusSummary = wasRunning
			? LocalizationManager.FormatText(AppStrings.Search_SearchingCountFormat, entriesSnapshot.Length.ToString("N0"))
			: LocalizationManager.FormatText(AppStrings.Search_MatchedCountFormat, entriesSnapshot.Length.ToString("N0"));
		FileQueryMatcher? capturedMatcher = sourceTab.ActiveSearchMatcher;
		TabViewStateSnapshot capturedViewState = sourceTab.ExportViewStateSnapshot();
		bool cloneTree = IsIndependentTreePerTab && sourceTab.HasTreeSyncedOnce;

		// 1) 原标签零磁盘重扫立即恢复到进入搜索前的本地目录条目
		ExitInPlaceSearchOnTab(sourceTab);

		// 2) 在原标签右侧创建独立搜索标签页并原样迁入全部结果与筛选条件
		int insertIdx = Tabs.IndexOf(sourceTab) + 1;
		ExplorerTabViewModel detached = new(scopeLoc, isLocked: false) {
			IsDedicatedSearchTab = true,
			IsRecursiveSearchMode = true,
			IsShowingSearchResults = true,
			IsSearchWorkbenchExpanded = capturedExpanded,
			HasLoadedOnce = true,
			SearchRootPath = rootPath,
			FilterOrSearchQuery = query,
			PendingSearchInputText = query,
			SearchFilterProfile = profile,
			LastExecutedSearchFilterProfile = profile,
			ActiveSearchMatcher = capturedMatcher,
			HorizontalScrollOffset = capturedH,
			VerticalScrollOffset = capturedV,
			EmptyMessage = capturedEmpty,
			FilterOrSearchStatusBadge = capturedBadge,
			StatusSummaryText = capturedStatusSummary,
		};
		detached.ApplyViewStateSnapshot(capturedViewState, activateBranchMetadata: false);

		if (GetDriveDonorController() is FolderTreeController donor) {
			detached.TreeController.SeedTopLevelFrom(donor);
		}
		if (cloneTree) {
			detached.TreeController.CloneFullStateFrom(sourceTab.TreeController);
			detached.HasTreeSyncedOnce = true;
		}

		detached.SearchBuffer.AddRange(bufferSnapshot);
		detached.MarkAnimateEnter();
		ApplyGroupingToTabEntries(detached, entriesSnapshot);
		detached.SelectionModel.RestoreByPaths(detached.Entries, selectedPaths, focusedPath);
		if (detached.SelectionModel.SelectedCount == 0 && detached.Entries.Length > 0) {
			detached.SelectionModel.SelectSingle(0);
		}
		detached.RefreshTabVisualIdentity();

		Tabs.Insert(insertIdx, detached);
		ActivateTabCore(detached, triggerLoadIfNeeded: false, syncTree: !cloneTree);
		SaveTabsAndColumnsToSession();

		if (wasRunning) {
			_ = StartRecursiveSearchInTabAsync(detached, query, profile, scopeLoc, recordHistory: false);
		} else {
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.Search_Status_DetachedFormat, detached.Entries.Length.ToString("N0"));
		}

		return detached;
	}

	private void ExitInPlaceSearchOnTab(ExplorerTabViewModel tab) {
		tab.CancelActiveSearch();
		tab.FilterOrSearchQuery = string.Empty;
		tab.PendingSearchInputText = string.Empty;
		tab.ActiveSearchMatcher = null;
		tab.IsShowingSearchResults = false;
		if (!tab.IsBranchViewActive) {
			tab.SearchRootPath = null;
		}
		tab.SearchBuffer.Clear();
		tab.FilterOrSearchStatusBadge = string.Empty;

		if (tab.SortOptions.Column == FileSortColumn.ParentPath) {
			tab.SortOptions = FileSortOptions.Default;
			if (tab.UnfilteredEntries.Length > 1) {
				_ = BranchTreeSorter.ParallelSortInPlace(tab.UnfilteredEntries, CreateEntryComparer(tab.SortOptions));
			}
		}

		FileEntry[] visibleAfterClear = ComputeLocalVisibleEntries(tab, out int hiddenNoiseCount);
		ApplyGroupingToTabEntries(tab, visibleAfterClear);
		tab.EmptyMessage = (visibleAfterClear.Length == 0 && hiddenNoiseCount > 0)
			? LocalizationManager.FormatText(AppStrings.Status_HiddenByRulesEmptyFormat, hiddenNoiseCount)
			: tab.UnfilteredEmptyMessage;
		tab.StatusSummaryText = !string.IsNullOrEmpty(tab.UnfilteredStatusSummaryText)
			? tab.UnfilteredStatusSummaryText
			: LocalizationManager.FormatText(AppStrings.Status_ItemsSummaryFormat, visibleAfterClear.Length.ToString("N0"), hiddenNoiseCount > 0 ? LocalizationManager.FormatText(AppStrings.Status_HiddenByRulesSuffixFormat, hiddenNoiseCount) : string.Empty, string.Empty);
		if (tab.Entries.Length > 0) {
			tab.SelectionModel.SelectSingle(0);
		} else {
			tab.SelectionModel.Reset(0);
		}
		tab.RefreshTabVisualIdentity();
	}

	public async Task ExecuteWorkbenchSearchAsync(bool openInNewTab) {
		ExplorerTabViewModel? tab = ActiveTab;
		if (tab is null) {
			return;
		}

		string rawRoot = (WorkbenchRootPathText ?? string.Empty).Trim().Trim('"');
		if (!TryResolveSearchWorkbenchScope(rawRoot, out ExplorerLocation resolvedScope, out string? rootError)) {
			StatusMetricsText = rootError ?? AppStrings.Search_Err_InvalidScope;
			return;
		}

		string q = (ActiveQueryText ?? string.Empty).Trim();
		RecursiveSearchFilterProfile profile = ActiveSearchFilterProfile;
		if (openInNewTab) {
			_ = await OpenNewDedicatedSearchTabAsync(
				scopeLocation: resolvedScope,
				initialQuery: q,
				initialProfile: profile,
				autoExecute: true,
				expandWorkbenchOverride: tab.IsSearchWorkbenchExpanded
			);
			return;
		}

		await StartRecursiveSearchInTabAsync(tab, q, profile, resolvedScope);
	}

	private static bool TryResolveSearchWorkbenchScope(string? rawRoot, out ExplorerLocation scope, out string? error) {
		scope = ExplorerLocation.ThisPc;
		error = null;
		if (string.IsNullOrWhiteSpace(rawRoot)) {
			error = AppStrings.Search_Err_EmptyScope;
			return false;
		}

		string expanded = Environment.ExpandEnvironmentVariables(rawRoot.Trim());
		if (ExplorerLocation.TryParse(expanded, out ExplorerLocation parsed)) {
			if (parsed.IsArchiveLocation) {
				if (!File.Exists(parsed.Path)) {
					error = LocalizationManager.FormatText(AppStrings.Search_Err_ArchiveNotFoundFormat, parsed.Path);
					return false;
				}
				scope = parsed;
				return true;
			}
			if (parsed.Kind == LocationKind.LocalPath && !string.IsNullOrWhiteSpace(parsed.Path)) {
				if (Directory.Exists(parsed.Path)) {
					scope = parsed;
					return true;
				}
				if (File.Exists(parsed.Path) && ArchiveFileSystemProvider.IsSupportedArchiveFile(parsed.Path)) {
					scope = ExplorerLocation.CreateArchive(parsed.Path);
					return true;
				}
				error = LocalizationManager.FormatText(AppStrings.Search_Err_FolderNotFoundFormat, parsed.Path);
				return false;
			}
		}

		error = LocalizationManager.FormatText(AppStrings.Search_Err_InvalidScopePathFormat, rawRoot);
		return false;
	}

	public void BrowseWorkbenchRootFolder() {
		string initialDir = CurrentLocalDirectoryPath ?? string.Empty;
		if (!string.IsNullOrWhiteSpace(WorkbenchRootPathText) && Directory.Exists(WorkbenchRootPathText)) {
			initialDir = WorkbenchRootPathText;
		}

		Microsoft.Win32.OpenFolderDialog dlg = new() {
			Title = AppStrings.Search_Dialog_PickRootTitle,
			Multiselect = false,
		};
		if (!string.IsNullOrWhiteSpace(initialDir) && Directory.Exists(initialDir)) {
			dlg.InitialDirectory = initialDir;
		}

		if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName)) {
			WorkbenchRootPathText = ExplorerLocation.NormalizeLocalPath(dlg.FolderName);
		}
	}

	public void OpenSearchRootFolderInNewTab() {
		if (ActiveTab is null) {
			return;
		}
		string rootRaw = !string.IsNullOrWhiteSpace(ActiveTab.SearchRootPath)
			? ActiveTab.SearchRootPath
			: ActiveTab.CurrentLocation.AddressText;
		ExplorerLocation targetLoc = ExplorerLocation.TryParse(rootRaw, out ExplorerLocation parsed)
			? parsed
			: ActiveTab.CurrentLocation;
		int insertIdx = Tabs.IndexOf(ActiveTab) + 1;
		_ = OpenNewTab(targetLoc, activate: true, insertIndex: insertIdx);
	}

	internal Func<CancellationToken, Task>? TestSearchGateAsync { get; set; }

	public Task StartRecursiveSearchInActiveTabAsync(
		string? rawQuery,
		RecursiveSearchFilterProfile? explicitProfile = null
	) {
		if (ActiveTab is null) {
			return Task.CompletedTask;
		}
		return StartRecursiveSearchInTabAsync(ActiveTab, rawQuery, explicitProfile, explicitSearchScope: null);
	}

	public async Task StartRecursiveSearchInTabAsync(
		ExplorerTabViewModel tab,
		string? rawQuery,
		RecursiveSearchFilterProfile? explicitProfile = null,
		ExplorerLocation? explicitSearchScope = null,
		bool recordHistory = true
	) {
		if (tab is null) {
			return;
		}

		RecursiveSearchFilterProfile rawProfile = explicitProfile ?? tab.SearchFilterProfile ?? RecursiveSearchFilterProfile.Default;
		RecursiveSearchFilterProfile effectiveProfile = rawProfile.TargetKind == SearchTargetKind.DirectoriesOnly
			? rawProfile with {
				SizePreset = SearchSizePreset.Any,
				CustomMinSizeText = string.Empty,
				CustomMaxSizeText = string.Empty,
				ContentQuery = string.Empty,
			}
			: rawProfile;

		string trimmed = (rawQuery ?? string.Empty).Trim();
		if (trimmed.Length == 0 && !effectiveProfile.CanRunWithoutNameQuery) {
			return;
		}

		if (!effectiveProfile.TryResolveSizeBounds(out long? minSizeBytes, out long? maxSizeBytes, out string? sizeValidationError)) {
			StatusMetricsText = sizeValidationError ?? AppStrings.Search_Err_InvalidSizeRange;
			return;
		}

		FileQueryMatcher matcher = new(
			trimmed,
			useRegex: effectiveProfile.UseRegex,
			caseSensitive: effectiveProfile.CaseSensitive,
			matchAllWhenEmpty: trimmed.Length == 0 && effectiveProfile.CanRunWithoutNameQuery
		);
		if (matcher.IsInvalidRegex) {
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.FilterBox_Error_InvalidRegexFormat, matcher.RegexError);
			return;
		}

		ExplorerLocation searchScope = explicitSearchScope
			?? (tab.IsDedicatedSearchTab
				&& !string.IsNullOrWhiteSpace(tab.SearchRootPath)
				&& ExplorerLocation.TryParse(tab.SearchRootPath, out ExplorerLocation savedScope)
				&& IsLocationRecursivelySearchable(savedScope)
					? savedScope
					: tab.CurrentLocation);

		if (!IsLocationRecursivelySearchable(searchScope)) {
			StatusMetricsText = AppStrings.Search_Err_NeedConcreteScope;
			return;
		}

		string rootDir = searchScope.IsArchiveLocation ? searchScope.AddressText : searchScope.Path;
		if (recordHistory && tab.HasLoadedOnce) {
			bool isBlankFreshSearchTab = tab.IsDedicatedSearchTab
				&& string.IsNullOrWhiteSpace(tab.FilterOrSearchQuery)
				&& !tab.LastExecutedSearchFilterProfile.HasActiveFilters
				&& tab.Entries.Length == 0
				&& string.IsNullOrEmpty(tab.FilterOrSearchStatusBadge);
			if (!isBlankFreshSearchTab) {
				if (ReferenceEquals(tab, ActiveTab)) {
					CaptureOutgoingScrollOffsets();
				}
				NavigationHistoryEntry outgoingSnap = tab.CaptureHistorySnapshot();
				NavigationHistoryEntry destMarker = new(
					Location: searchScope,
					SearchState: new SearchHistorySnapshot(
						RootPath: rootDir,
						Query: trimmed,
						FilterProfile: effectiveProfile,
						IsDedicatedSearchTab: tab.IsDedicatedSearchTab,
						IsSearchWorkbenchExpanded: tab.IsSearchWorkbenchExpanded,
						CachedEntries: null,
						StatusBadge: string.Empty,
						EmptyMessage: string.Empty,
						StatusSummaryText: string.Empty,
						WasRunningWhenLeft: false
					)
				);
				tab.History.RecordBeforeNavigate(outgoingSnap, destMarker);
			}
		}

		tab.SearchFilterProfile = rawProfile;
		tab.LastExecutedSearchFilterProfile = effectiveProfile;
		if (ReferenceEquals(tab, ActiveTab)) {
			ActiveSearchFilterProfile = rawProfile;
		}

		CancelInlineRenameRequested?.Invoke();
		if (ReferenceEquals(tab, ActiveTab)) {
			directoryWatcher.StopWatching();
		}

		if (tab.IsDedicatedSearchTab && tab.CurrentLocation != searchScope) {
			tab.ApplyLocationMetadata(searchScope);
		}

		(long searchVer, CancellationToken searchToken) = tab.BeginNewSearchScope();
		string subjectLabel = trimmed.Length > 0 ? $"「{trimmed}」" : effectiveProfile.DescribeCriteriaForDisplay();
		int activeCondCount = effectiveProfile.ActiveFilterCount;
		string condSuffix = activeCondCount > 0 ? $" · {activeCondCount}{AppStrings.Search_Badge_UnitConds}" : string.Empty;

		tab.IsRecursiveSearchMode = true;
		tab.IsShowingSearchResults = true;
		tab.IsSearchRunning = true;
		tab.FilterOrSearchQuery = trimmed;
		tab.PendingSearchInputText = trimmed;
		tab.ActiveSearchMatcher = trimmed.Length > 0 ? matcher : FileQueryMatcher.Empty;
		tab.SearchRootPath = rootDir;
		tab.SearchBuffer.Clear();
		tab.Entries = [];
		tab.GroupSections = [];
		tab.SelectionModel.Reset(0);
		tab.HorizontalScrollOffset = 0.0;
		tab.VerticalScrollOffset = 0.0;
		tab.EmptyMessage = LocalizationManager.FormatText(AppStrings.Search_Empty_SearchingFormat, subjectLabel);
		tab.FilterOrSearchStatusBadge = LocalizationManager.FormatText(AppStrings.Search_Badge_StartingFormat, subjectLabel, condSuffix);
		tab.StatusSummaryText = AppStrings.Search_SearchingEllipsis;
		tab.RefreshTabVisualIdentity();

		AppLogger.Debug(
			AppLogCategory.FileSystem,
			$"Started recursive search (Ver={searchVer}): Root=\"{rootDir}\", Query=\"{trimmed}\", ActiveConds={activeCondCount}, DedicatedTab={tab.IsDedicatedSearchTab}"
		);

		if (ReferenceEquals(tab, ActiveTab)) {
			SyncActiveTabStateToWorkspace(tab, syncTree: false);
		}
		SaveTabsAndColumnsToSession();

		if (TestSearchGateAsync is Func<CancellationToken, Task> gate) {
			try {
				await gate(searchToken);
			} catch (OperationCanceledException) {
			}
		}

		CompiledCustomHideFilter activeSearchHideFilter = effectiveProfile.ApplyCustomHideRules
			? compiledCustomHideFilter
			: CompiledCustomHideFilter.Empty;

		// M14 压缩包内内存目录树毫秒秒搜（兼容多维筛选与包内文件内容扫描）
		if (searchScope.IsArchiveLocation) {
			Stopwatch archSw = Stopwatch.StartNew();
			ExplorerLocation archScope = searchScope;
			FileSortOptions capturedArchSort = tab.SortOptions;
			(bool ok, FileEntry[] archHits, bool archCap) = await Task.Run(() => {
				bool handled = ArchiveFileSystemProvider.Instance.TrySearchSubtree(
					archScope,
					matcher,
					maxResults: 50000,
					searchToken,
					out FileEntry[] found,
					out bool cap,
					out _,
					filterProfile: effectiveProfile,
					customHideFilter: activeSearchHideFilter
				);
				if (handled && found.Length > 1 && !searchToken.IsCancellationRequested) {
					_ = BranchTreeSorter.ParallelSortInPlace(found, CreateEntryComparer(capturedArchSort), searchToken);
				}
				return (handled, found, cap);
			});

			if (isDisposed || searchVer != tab.CurrentSearchVersion || !tab.IsShowingSearchResults) {
				return;
			}

			tab.IsSearchRunning = false;

			tab.SearchBuffer.Clear();
			tab.SearchBuffer.AddRange(archHits);
			ApplyGroupingToTabEntries(tab, archHits);
			tab.SelectionModel.Reset(tab.Entries.Length, initialSelectedIndex: tab.Entries.Length > 0 ? 0 : -1);
			tab.EmptyMessage = LocalizationManager.FormatText(AppStrings.Search_Empty_ArchiveNoMatchFormat, archScope.DisplayName, subjectLabel);
			string archDur = FileFormatHelper.FormatDurationMs(archSw.Elapsed.TotalMilliseconds, preserveSmallDecimals: true);
			tab.FilterOrSearchStatusBadge = archCap
				? $"{AppStrings.Search_Badge_PrefixArchive}{LocalizationManager.FormatText(AppStrings.Search_Badge_TopPrefixFormat, archHits.Length.ToString("N0"))}{AppStrings.Search_Badge_UnitItems} · {AppStrings.Search_Badge_LimitReached}{condSuffix} · {archDur}"
				: $"{AppStrings.Search_Badge_PrefixArchive}{archHits.Length:N0}{AppStrings.Search_Badge_UnitItems}{condSuffix} · {archDur}";
			tab.StatusSummaryText = LocalizationManager.FormatText(AppStrings.Search_MatchedCountFormat, archHits.Length.ToString("N0"));

			if (ReferenceEquals(tab, ActiveTab)) {
				IsSearchRunning = false;
				EmptyMessage = tab.EmptyMessage;
				CurrentEntries = tab.Entries;
				CurrentGroupSections = tab.GroupSections;
				FilterOrSearchBadgeText = tab.FilterOrSearchStatusBadge;
				StatusSummaryText = tab.StatusSummaryText;
				RefreshContextBanner();
				UpdateSelectionSummary();
			}
			return;
		}

		AppSettingsModel settings = AppSettingsService.Instance.Model;
		bool effectiveIncludeHidden = effectiveProfile.ResolveIncludeHidden(ShowHiddenItems);
		RecursiveSearchOptions searchOptions = new(
			IncludeHidden: effectiveIncludeHidden,
			IncludeProtectedSystem: settings.ShowProtectedSystemFiles,
			MaxResults: 50000,
			BatchFlushIntervalMs: 100,
			BatchFlushCountThreshold: 128,
			FilterProfile: effectiveProfile,
			CustomHideFilter: activeSearchHideFilter
		);

		// M12 极速通道：当非正则、非穿透压缩包且有名称关键词时，优先走 MFT 索引并在未触顶时执行内存/内容二次精筛；若 MFT 候选触达 50k 上限且存在附加筛选则无缝回退流式扫描以保证零漏项
		if (settings.EnableNtfsMftIndex
			&& trimmed.Length > 0
			&& !effectiveProfile.UseRegex
			&& !effectiveProfile.SearchInsideArchives) {
			NtfsInstantSearchResult mftSearch = await NtfsIndexClientService.Instance.TryInstantSearchAsync(
				rootDir,
				trimmed,
				searchOptions,
				searchToken
			);

			if (isDisposed || searchVer != tab.CurrentSearchVersion || !tab.IsShowingSearchResults) {
				return;
			}

			if (mftSearch.Handled && (!effectiveProfile.HasActiveFilters || !mftSearch.ReachedResultCap)) {
				FileEntry[] mftEntries = mftSearch.Matches;
				Stopwatch postFilterSw = Stopwatch.StartNew();
				FileSortOptions capturedMftSort = tab.SortOptions;
				bool needRefine = effectiveProfile.HasActiveFilters && mftEntries.Length > 0;
				string normalizedRoot = needRefine ? ExplorerLocation.NormalizeLocalPath(rootDir) : string.Empty;
				DateTime? minMod = needRefine ? effectiveProfile.ResolveMinModifiedLocalTime(DateTime.Now) : null;
				FileContentSearchMatcher? contentMatcher = (needRefine && effectiveProfile.HasContentConstraint)
					? new FileContentSearchMatcher(effectiveProfile.ContentQuery, effectiveProfile.CaseSensitive)
					: null;

				if (needRefine || mftEntries.Length > 1) {
					mftEntries = await Task.Run(() => {
						FileEntry[] working = mftEntries;
						if (needRefine) {
							List<FileEntry> refined = new(working.Length);
							for (int i = 0; i < working.Length; i++) {
								if (searchToken.IsCancellationRequested) {
									break;
								}
								if (effectiveProfile.MatchesFetchedLocalEntry(
									in working[i],
									normalizedRoot,
									matcher,
									minSizeBytes,
									maxSizeBytes,
									minMod,
									contentMatcher,
									searchToken,
									activeSearchHideFilter
								)) {
									refined.Add(working[i]);
								}
							}
							working = refined.ToArray();
						}
						if (working.Length > 1 && !searchToken.IsCancellationRequested) {
							_ = BranchTreeSorter.ParallelSortInPlace(working, CreateEntryComparer(capturedMftSort), searchToken);
						}
						return working;
					});
				}

				if (isDisposed || searchVer != tab.CurrentSearchVersion || !tab.IsShowingSearchResults) {
					return;
				}

				tab.IsSearchRunning = false;

				tab.SearchBuffer.Clear();
				tab.SearchBuffer.AddRange(mftEntries);
				ApplyGroupingToTabEntries(tab, mftEntries);
				tab.SelectionModel.Reset(tab.Entries.Length, initialSelectedIndex: tab.Entries.Length > 0 ? 0 : -1);
				string rootLabel = Path.GetFileName(rootDir) switch { { Length: > 0 } n => n, _ => rootDir };
				tab.EmptyMessage = LocalizationManager.FormatText(AppStrings.Search_Empty_DirNoMatchFormat, rootLabel, subjectLabel);
				double elapsedMftMs = mftSearch.ElapsedMilliseconds + (needRefine ? postFilterSw.Elapsed.TotalMilliseconds : 0.0);
				string totalDur = FileFormatHelper.FormatDurationMs(
					elapsedMftMs,
					preserveSmallDecimals: true
				);
				tab.FilterOrSearchStatusBadge = mftSearch.ReachedResultCap
					? $"{AppStrings.Search_Badge_PrefixMft}{LocalizationManager.FormatText(AppStrings.Search_Badge_TopPrefixFormat, mftEntries.Length.ToString("N0"))}{AppStrings.Search_Badge_UnitItems} · {AppStrings.Search_Badge_LimitReached}{condSuffix} · {totalDur}"
					: $"{AppStrings.Search_Badge_PrefixMft}{mftEntries.Length:N0}{AppStrings.Search_Badge_UnitItems}{condSuffix} · {totalDur}";
				tab.StatusSummaryText = LocalizationManager.FormatText(AppStrings.Search_MatchedCountFormat, mftEntries.Length.ToString("N0"));

				AppLogger.Info(
					AppLogCategory.FileSystem,
					$"Recursive search completed (MFT, Ver={searchVer}): Root=\"{rootDir}\", Query=\"{trimmed}\" -> {mftEntries.Length:N0} items, elapsed={elapsedMftMs:F1} ms"
				);

				if (ReferenceEquals(tab, ActiveTab)) {
					IsSearchRunning = false;
					EmptyMessage = tab.EmptyMessage;
					CurrentEntries = tab.Entries;
					CurrentGroupSections = tab.GroupSections;
					FilterOrSearchBadgeText = tab.FilterOrSearchStatusBadge;
					StatusSummaryText = tab.StatusSummaryText;
					RefreshContextBanner();
					UpdateSelectionSummary();
				}
				return;
			}
		}

		List<FileEntry> collectedMatches = [];
		object collectGate = new();
		int progressUiPending = 0;
		long lastSnapshotUiTick = 0;
		RecursiveSearchProgressBatch? latestProgressBatch = null;

		void FlushProgressOnUi() {
			_ = Interlocked.Exchange(ref progressUiPending, 0);
			RecursiveSearchProgressBatch? progress = Interlocked.Exchange(ref latestProgressBatch, null);
			if (progress is null || isDisposed || !tab.IsSearchRunning || searchVer != tab.CurrentSearchVersion) {
				return;
			}

			long nowTick = Environment.TickCount64;
			bool wasEmptyBefore = tab.Entries.Length == 0;
			bool shouldRebuildListSnapshot = wasEmptyBefore || (nowTick - lastSnapshotUiTick) >= 120;

			if (shouldRebuildListSnapshot) {
				lastSnapshotUiTick = nowTick;
				FileEntry[] snapshot;
				lock (collectGate) {
					snapshot = collectedMatches.ToArray();
				}

				if (ReferenceEquals(tab, ActiveTab)) {
					CaptureOutgoingScrollOffsets();
				}
				HashSet<string> keepSel = tab.SelectionModel.CaptureSelectedPaths(tab.Entries, out string? keepFocus);

				ApplyGroupingToTabEntries(tab, snapshot);
				if (wasEmptyBefore && tab.Entries.Length > 0) {
					tab.SelectionModel.Reset(tab.Entries.Length, initialSelectedIndex: 0);
				} else {
					tab.SelectionModel.RestoreByPaths(tab.Entries, keepSel, keepFocus);
				}

				if (ReferenceEquals(tab, ActiveTab)) {
					CurrentEntries = tab.Entries;
					CurrentGroupSections = tab.GroupSections;
					if (wasEmptyBefore && tab.Entries.Length > 0) {
						UpdateSelectionSummary();
					}
				}
			}

			tab.FilterOrSearchStatusBadge = $"{AppStrings.Search_Badge_PrefixRunning}{progress.TotalMatchedSoFar:N0}{AppStrings.Search_Badge_UnitItems} · {progress.ScannedDirectoryCount:N0}{AppStrings.Search_Badge_UnitDirs}{condSuffix}";
			tab.StatusSummaryText = LocalizationManager.FormatText(AppStrings.Search_SearchingCountFormat, progress.TotalMatchedSoFar.ToString("N0"));
			if (ReferenceEquals(tab, ActiveTab)) {
				FilterOrSearchBadgeText = tab.FilterOrSearchStatusBadge;
				StatusSummaryText = tab.StatusSummaryText;
				RefreshContextBanner();
			}
		}

		RecursiveSearchSummary summary = await RecursiveFileSearchService.Instance.SearchDirectoryStreamingAsync(
			rootDir,
			matcher,
			searchOptions,
			batch => {
				lock (collectGate) {
					collectedMatches.AddRange(batch.NewMatches);
				}
				_ = Interlocked.Exchange(ref latestProgressBatch, batch);
				System.Windows.Threading.Dispatcher? uiDisp = Application.Current?.Dispatcher;
				if (uiDisp is not null && !uiDisp.CheckAccess()) {
					if (Interlocked.CompareExchange(ref progressUiPending, 1, 0) == 0) {
						_ = uiDisp.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, FlushProgressOnUi);
					}
				} else {
					FlushProgressOnUi();
				}
			},
			searchToken
		);

		if (isDisposed || searchVer != tab.CurrentSearchVersion || !tab.IsShowingSearchResults) {
			return;
		}

		FileEntry[] finalEntries;
		lock (collectGate) {
			finalEntries = collectedMatches.ToArray();
		}
		if (finalEntries.Length > 1) {
			FileSortOptions capturedFinalSort = tab.SortOptions;
			finalEntries = await Task.Run(() => {
				_ = BranchTreeSorter.ParallelSortInPlace(finalEntries, CreateEntryComparer(capturedFinalSort));
				return finalEntries;
			});
		}

		if (isDisposed || searchVer != tab.CurrentSearchVersion || !tab.IsShowingSearchResults) {
			return;
		}

		tab.IsSearchRunning = false;
		tab.SearchBuffer.Clear();
		tab.SearchBuffer.AddRange(finalEntries);

		HashSet<string> finalKeepSel = tab.SelectionModel.CaptureSelectedPaths(tab.Entries, out string? finalKeepFocus);
		ApplyGroupingToTabEntries(tab, finalEntries);
		if (finalKeepSel.Count > 0) {
			tab.SelectionModel.RestoreByPaths(tab.Entries, finalKeepSel, finalKeepFocus);
		} else {
			tab.SelectionModel.Reset(tab.Entries.Length, initialSelectedIndex: tab.Entries.Length > 0 ? 0 : -1);
		}

		bool effectiveCancelled = summary.WasCancelled || searchToken.IsCancellationRequested;
		string finalRootLabel = Path.GetFileName(rootDir) switch { { Length: > 0 } n => n, _ => rootDir };
		tab.EmptyMessage = effectiveCancelled
			? LocalizationManager.FormatText(AppStrings.Search_Empty_StoppedNoMatchFormat, subjectLabel)
			: LocalizationManager.FormatText(AppStrings.Search_Empty_DirNoMatchFormat, finalRootLabel, subjectLabel);

		string durText = FileFormatHelper.FormatDurationMs(summary.ElapsedMilliseconds);
		tab.FilterOrSearchStatusBadge = effectiveCancelled
			? $"{AppStrings.Search_Badge_PrefixStopped}{finalEntries.Length:N0}{AppStrings.Search_Badge_UnitItems} · {summary.ScannedDirectoryCount:N0}{AppStrings.Search_Badge_UnitDirs}{condSuffix} · {durText}"
			: summary.ReachedResultCap
				? $"{AppStrings.Search_Badge_PrefixResult}{LocalizationManager.FormatText(AppStrings.Search_Badge_TopPrefixFormat, finalEntries.Length.ToString("N0"))}{AppStrings.Search_Badge_UnitItems} · {AppStrings.Search_Badge_LimitReached}{condSuffix} · {durText}"
				: $"{AppStrings.Search_Badge_PrefixResult}{finalEntries.Length:N0}{AppStrings.Search_Badge_UnitItems} · {summary.ScannedDirectoryCount:N0}{AppStrings.Search_Badge_UnitDirs}{condSuffix} · {durText}";
		tab.StatusSummaryText = effectiveCancelled
			? LocalizationManager.FormatText(AppStrings.Search_StoppedCountFormat, finalEntries.Length.ToString("N0"))
			: LocalizationManager.FormatText(AppStrings.Search_MatchedCountFormat, finalEntries.Length.ToString("N0"));

		AppLogger.Info(
			AppLogCategory.FileSystem,
			$"Recursive search finished (Win32 stream, Ver={searchVer}): Root=\"{rootDir}\", Query=\"{trimmed}\" -> {finalEntries.Length:N0} items, dirs={summary.ScannedDirectoryCount:N0}, cancelled={effectiveCancelled}, elapsed={summary.ElapsedMilliseconds:F1} ms"
		);

		if (ReferenceEquals(tab, ActiveTab)) {
			IsSearchRunning = false;
			EmptyMessage = tab.EmptyMessage;
			CurrentEntries = tab.Entries;
			CurrentGroupSections = tab.GroupSections;
			FilterOrSearchBadgeText = tab.FilterOrSearchStatusBadge;
			StatusSummaryText = tab.StatusSummaryText;
			RefreshContextBanner();
			UpdateSelectionSummary();
		}
	}

	public void StopActiveSearch() {
		if (ActiveTab is null || !ActiveTab.IsSearchRunning) {
			return;
		}
		ActiveTab.StopActiveSearchOnly();
		IsSearchRunning = false;
		ActiveTab.FilterOrSearchStatusBadge = $"{AppStrings.Search_Badge_PrefixStopped}{ActiveTab.Entries.Length:N0}{AppStrings.Search_Badge_UnitItems}";
		ActiveTab.StatusSummaryText = LocalizationManager.FormatText(AppStrings.Search_StoppedCountFormat, ActiveTab.Entries.Length.ToString("N0"));
		FilterOrSearchBadgeText = ActiveTab.FilterOrSearchStatusBadge;
		StatusSummaryText = ActiveTab.StatusSummaryText;
		RefreshContextBanner();
	}

	public void ClearFilterOrExitSearch() {
		ExplorerTabViewModel? tab = ActiveTab;
		if (tab is null) {
			return;
		}

		bool wasInSearch = !tab.IsDedicatedSearchTab && tab.IsShowingSearchResults;
		if (wasInSearch) {
			CaptureOutgoingScrollOffsets();
			tab.History.RecordBeforeNavigate(tab.CaptureHistorySnapshot(), tab.CurrentLocation);
		}

		CancelInlineRenameRequested?.Invoke();
		tab.CancelActiveSearch();

		// 独立搜索标签页按清空/Esc 时重置当前搜索词与结果列表并展开条件栏，保留独立搜索标签页现场而不退回普通文件夹页
		if (tab.IsDedicatedSearchTab) {
			tab.FilterOrSearchQuery = string.Empty;
			tab.PendingSearchInputText = string.Empty;
			tab.ActiveSearchMatcher = null;
			tab.SearchBuffer.Clear();
			tab.Entries = [];
			tab.GroupSections = [];
			tab.SelectionModel.Reset(0);
			tab.FilterOrSearchStatusBadge = string.Empty;
			tab.StatusSummaryText = AppStrings.MainVm_Search_StatusAwaitingInput;
			tab.EmptyMessage = AppStrings.MainVm_Search_PromptInput;
			tab.IsSearchWorkbenchExpanded = true;
			tab.RefreshTabVisualIdentity();
			SyncActiveTabStateToWorkspace(tab, syncTree: false);
			SaveTabsAndColumnsToSession();
			FocusSearchWorkbenchInputRequested?.Invoke();
			return;
		}

		tab.FilterOrSearchQuery = string.Empty;
		tab.PendingSearchInputText = string.Empty;
		tab.ActiveSearchMatcher = null;
		tab.IsShowingSearchResults = false;
		tab.IsSearchWorkbenchExpanded = false;
		if (!tab.IsBranchViewActive) {
			tab.SearchRootPath = null;
		}
		tab.SearchBuffer.Clear();
		tab.FilterOrSearchStatusBadge = string.Empty;

		if (tab.IsBranchViewActive) {
			_ = ScheduleBranchViewRecomputeAsync(tab, resetScroll: false, preserveSelection: true, isFinalSnapshot: !tab.IsBranchScanning);
			return;
		}

		if (wasInSearch && tab.SortOptions.Column == FileSortColumn.ParentPath) {
			tab.SortOptions = FileSortOptions.Default;
			if (tab.UnfilteredEntries.Length > 1) {
				_ = BranchTreeSorter.ParallelSortInPlace(tab.UnfilteredEntries, CreateEntryComparer(tab.SortOptions));
			}
		}

		HashSet<string> prevSelected = tab.SelectionModel.CaptureSelectedPaths(tab.Entries, out string? prevFocus);
		FileEntry[] visibleAfterClear = ComputeLocalVisibleEntries(tab, out int hiddenNoiseCount);
		ApplyGroupingToTabEntries(tab, visibleAfterClear);
		tab.EmptyMessage = (visibleAfterClear.Length == 0 && hiddenNoiseCount > 0)
			? LocalizationManager.FormatText(AppStrings.Status_HiddenByRulesEmptyFormat, hiddenNoiseCount)
			: tab.UnfilteredEmptyMessage;
		if (wasInSearch) {
			tab.StatusSummaryText = !string.IsNullOrEmpty(tab.UnfilteredStatusSummaryText)
				? tab.UnfilteredStatusSummaryText
				: LocalizationManager.FormatText(AppStrings.Status_ItemsSummaryFormat, visibleAfterClear.Length.ToString("N0"), hiddenNoiseCount > 0 ? LocalizationManager.FormatText(AppStrings.Status_HiddenByRulesSuffixFormat, hiddenNoiseCount) : string.Empty, string.Empty);
		}
		tab.SelectionModel.RestoreByPaths(tab.Entries, prevSelected, prevFocus);
		if (tab.SelectionModel.SelectedCount == 0 && tab.Entries.Length > 0) {
			tab.SelectionModel.SelectSingle(Math.Clamp(tab.SelectionModel.FocusedIndex, 0, tab.Entries.Length - 1));
		}
		tab.RefreshTabVisualIdentity();

		SyncActiveTabStateToWorkspace(tab, syncTree: false);
	}

	private void ClearLocalFilterWhenEnteringRecursiveMode(ExplorerTabViewModel tab) {
		string draft = ActiveQueryText;
		tab.FilterOrSearchQuery = string.Empty;
		tab.PendingSearchInputText = draft;
		tab.FilterOrSearchStatusBadge = string.Empty;

		if (tab.IsBranchViewActive) {
			_ = ScheduleBranchViewRecomputeAsync(tab, resetScroll: false, preserveSelection: true, isFinalSnapshot: !tab.IsBranchScanning);
			return;
		}

		HashSet<string> prevSelected = tab.SelectionModel.CaptureSelectedPaths(tab.Entries, out string? prevFocus);
		FileEntry[] restored = ComputeLocalVisibleEntries(tab, out int hiddenNoiseCount);
		ApplyGroupingToTabEntries(tab, restored);
		tab.EmptyMessage = (restored.Length == 0 && hiddenNoiseCount > 0)
			? LocalizationManager.FormatText(AppStrings.Status_HiddenByRulesEmptyFormat, hiddenNoiseCount)
			: tab.UnfilteredEmptyMessage;
		tab.SelectionModel.RestoreByPaths(tab.Entries, prevSelected, prevFocus);
		if (tab.SelectionModel.SelectedCount == 0 && tab.Entries.Length > 0) {
			tab.SelectionModel.SelectSingle(0);
		}

		SyncActiveTabStateToWorkspace(tab, syncTree: false);
	}

	private FileEntry[] ComputeLocalVisibleEntries(ExplorerTabViewModel tab, out int hiddenBuildNoiseCount) {
		hiddenBuildNoiseCount = 0;
		FileEntry[] baseEntries;
		if (tab.IsBranchViewActive) {
			lock (tab.BranchSyncLock) {
				baseEntries = tab.BranchRawBuffer.ToArray();
			}
		} else {
			baseEntries = tab.UnfilteredEntries;
		}
		if (tab.IsBranchViewActive && !tab.BranchIncludeFolders && baseEntries.Length > 0) {
			List<FileEntry> filesOnly = new(baseEntries.Length);
			for (int i = 0; i < baseEntries.Length; i++) {
				if (!baseEntries[i].IsDirectoryLike) {
					filesOnly.Add(baseEntries[i]);
				}
			}
			baseEntries = filesOnly.ToArray();
		}
		CompiledCustomHideFilter hideFilter = IsCustomHideRulesEnabled ? compiledCustomHideFilter : CompiledCustomHideFilter.Empty;
		if (hideFilter.HasActiveRules
			&& tab.CurrentLocation.Kind != LocationKind.ThisPc
			&& tab.CurrentLocation.Kind != LocationKind.RecycleBin
			&& baseEntries.Length > 0) {
			List<FileEntry> clean = new(baseEntries.Length);
			for (int i = 0; i < baseEntries.Length; i++) {
				if (hideFilter.ShouldHide(in baseEntries[i])) {
					hiddenBuildNoiseCount++;
				} else {
					clean.Add(baseEntries[i]);
				}
			}
			if (hiddenBuildNoiseCount > 0) {
				baseEntries = clean.ToArray();
			}
		}

		if (!string.IsNullOrWhiteSpace(tab.FilterOrSearchQuery)) {
			FileQueryMatcher matcher = new(tab.FilterOrSearchQuery);
			if (!matcher.IsEmpty) {
				return FilterEntriesWithMatcher(baseEntries, matcher);
			}
		}

		return baseEntries;
	}

	public void ReapplyCustomHideRulesToAllTabs(bool announceStatus = true) {
		foreach (ExplorerTabViewModel tab in Tabs) {
			if (!tab.HasLoadedOnce || tab.IsShowingSearchResults) {
				continue;
			}
			if (tab.IsBranchViewActive) {
				_ = ScheduleBranchViewRecomputeAsync(tab, resetScroll: false, preserveSelection: true, isFinalSnapshot: !tab.IsBranchScanning);
				continue;
			}
			if (tab.CurrentLocation.Kind is LocationKind.ThisPc or LocationKind.RecycleBin) {
				continue;
			}

			HashSet<string> keepSel = tab.SelectionModel.CaptureSelectedPaths(tab.Entries, out string? keepFocus);
			FileEntry[] visible = ComputeLocalVisibleEntries(tab, out int hiddenCount);
			ApplyGroupingToTabEntries(tab, visible);
			tab.EmptyMessage = (visible.Length == 0 && hiddenCount > 0)
				? LocalizationManager.FormatText(AppStrings.Status_HiddenByRulesEmptyFormat, hiddenCount)
				: tab.UnfilteredEmptyMessage;

			string cleanPart = hiddenCount > 0 ? LocalizationManager.FormatText(AppStrings.Status_HiddenByRulesSuffixFormat, hiddenCount) : string.Empty;
			tab.StatusSummaryText = LocalizationManager.FormatText(AppStrings.Status_ItemsSummaryFormat, visible.Length, cleanPart, string.Empty);
			tab.SelectionModel.RestoreByPaths(tab.Entries, keepSel, keepFocus);
			if (tab.SelectionModel.SelectedCount == 0 && tab.Entries.Length > 0) {
				tab.SelectionModel.SelectSingle(0);
			}
		}

		if (ActiveTab is not null) {
			SyncActiveTabStateToWorkspace(ActiveTab, syncTree: false);
		}
		if (announceStatus) {
			StatusMetricsText = IsCustomHideRulesEnabled ? AppStrings.Search_Status_CustomHideEnabled : AppStrings.Search_Status_CustomHidePaused;
		}
	}

	public void HandleStatusFilterBadgeAction() {
		if (IsSearchRunning) {
			StopActiveSearch();
		} else {
			ClearFilterOrExitSearch();
		}
	}

	public void OpenContainingFolderAndSelect(FileEntry entry, bool inNewTab) {
		if (string.IsNullOrWhiteSpace(entry.FullPath)) {
			return;
		}

		if (ExplorerLocation.TryParseArchiveVirtualPath(entry.FullPath, out string archFile, out string innerPath)) {
			int slash = innerPath.LastIndexOf('/');
			string parentInner = slash > 0 ? innerPath[..slash] : string.Empty;
			ExplorerLocation archFolderLoc = ExplorerLocation.CreateArchive(archFile, parentInner);
			if (inNewTab) {
				_ = OpenNewTab(archFolderLoc, activate: true, selectChildFullPath: entry.FullPath);
			} else if (ActiveTab is not null) {
				_ = NavigateTabAsync(ActiveTab, archFolderLoc, recordHistory: true, selectChildFullPath: entry.FullPath, syncTree: false);
			}
			return;
		}

		string? parentDir = Path.GetDirectoryName(entry.FullPath);
		if (string.IsNullOrEmpty(parentDir)) {
			return;
		}

		ExplorerLocation folderLoc = ExplorerLocation.FromLocalPath(parentDir);
		if (inNewTab) {
			_ = OpenNewTab(folderLoc, activate: true, selectChildFullPath: entry.FullPath);
		} else if (ActiveTab is not null) {
			_ = NavigateTabAsync(ActiveTab, folderLoc, recordHistory: true, selectChildFullPath: entry.FullPath, syncTree: true);
		}
	}

	internal static FileEntry[] FilterEntriesWithMatcher(FileEntry[] source, FileQueryMatcher matcher) {
		if (source.Length == 0 || matcher.IsEmpty) {
			return source;
		}

		if (source.Length < 16384 || Environment.ProcessorCount <= 1) {
			List<FileEntry> hits = new(Math.Min(source.Length, 128));
			for (int i = 0; i < source.Length; i++) {
				if (matcher.IsMatch(source[i].Name.AsSpan())) {
					hits.Add(source[i]);
				}
			}
			return hits.ToArray();
		}

		int chunkCount = Math.Clamp(Environment.ProcessorCount, 2, 16);
		int chunkSize = (source.Length + chunkCount - 1) / chunkCount;
		List<FileEntry>?[] chunkHits = new List<FileEntry>?[chunkCount];

		_ = Parallel.For(0, chunkCount, chunkIdx => {
			int start = chunkIdx * chunkSize;
			if (start >= source.Length) {
				return;
			}
			int end = Math.Min(start + chunkSize, source.Length);
			List<FileEntry>? local = null;
			for (int i = start; i < end; i++) {
				if (matcher.IsMatch(source[i].Name.AsSpan())) {
					local ??= [];
					local.Add(source[i]);
				}
			}
			chunkHits[chunkIdx] = local;
		});

		int totalHits = 0;
		for (int c = 0; c < chunkCount; c++) {
			if (chunkHits[c] is List<FileEntry> list) {
				totalHits += list.Count;
			}
		}
		if (totalHits == 0) {
			return [];
		}

		FileEntry[] result = new FileEntry[totalHits];
		int writeOffset = 0;
		for (int c = 0; c < chunkCount; c++) {
			if (chunkHits[c] is List<FileEntry> list) {
				list.CopyTo(result, writeOffset);
				writeOffset += list.Count;
			}
		}
		return result;
	}

	#endregion

}
