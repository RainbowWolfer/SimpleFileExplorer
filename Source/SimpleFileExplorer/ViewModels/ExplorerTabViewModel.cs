using SimpleFileExplorer.Framework.Mvvm;
using SimpleFileExplorer.Strings;
using RW.Icons;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Media;

namespace SimpleFileExplorer.ViewModels;

/// <summary>
/// 单个资源管理器标签页的完整独立会话模型：
/// 各自维护当前位置、智能页签标题、锁定态、前进/后退历史栈、目录条目快照、选择状态、排序方式与双向像素滚动偏移。
/// 切换标签页时零磁盘 IO 秒切并 1:1 还原现场。
/// </summary>
public sealed class ExplorerTabViewModel : BindableBase, IDisposable {
	internal readonly record struct BranchProjectionCacheKey(
		long BranchVersion,
		int RawCount,
		bool IncludeFolders,
		FileSortOptions SortOptions,
		FileGroupOptions GroupOptions,
		string FilterQuery,
		object? CustomHideToken
	);

	internal sealed class CachedBranchProjection {
		public required BranchProjectionCacheKey Key { get; init; }

		public required FileEntry[] RawSnapshot { get; init; }

		public required FileEntry[] Entries { get; init; }

		public required FileEntryGroupSection[] GroupSections { get; init; }

		public required int HiddenNoiseCount { get; init; }

		public required int DirectoryCount { get; init; }

		public required int FileCount { get; init; }

		public required long FileBytes { get; init; }
	}

	private readonly List<CachedBranchProjection> branchProjectionCache = new(2);
	private CancellationTokenSource? loadCts;
	private CancellationTokenSource? searchCts;
	private CancellationTokenSource? branchCts;
	private CancellationTokenSource? branchComputeCts;
	private CancellationTokenSource? folderSizeCts;
	private CancellationTokenSource? hashCalcCts;
	private long navigationVersion;
	private long searchVersion;
	private long branchVersion;
	private long branchComputeVersion;
	private long folderSizeVersion;
	private long hashCalcVersion;
	private bool isLocked;
	private bool isCloseButtonVisible = true;
	private bool shouldAnimateEnter;

	public Guid Id { get; } = Guid.NewGuid();

	public bool IsClosing { get; internal set; }

	public void MarkAnimateEnter() => shouldAnimateEnter = true;

	public bool ConsumeEnterAnimation() {
		if (!shouldAnimateEnter) {
			return false;
		}
		shouldAnimateEnter = false;
		return true;
	}

	public TabNavigationHistory History { get; } = new();

	public FileSelectionModel SelectionModel { get; } = new();

	public FolderTreeController TreeController { get; } = new();

	public bool HasTreeSyncedOnce { get; internal set; }

	public FolderTreeStateSnapshot? PendingTreeSnapshot { get; internal set; }

	public ExplorerLocation CurrentLocation {
		get;
		private set {
			// ExplorerLocation.Equals 忽略路径大小写，此处额外校验精确大小写，确保磁盘真实大小写校准能刷新地址栏与面包屑
			if (field == value && string.Equals(field.Path, value.Path, StringComparison.Ordinal)) {
				return;
			}
			field = value;
			RaisePropertyChanged(nameof(CurrentLocation));
		}
	}

	public string Title {
		get;
		private set => SetProperty(ref field, value, nameof(Title));
	} = string.Empty;

	public string? CustomTitle {
		get;
		set {
			string? normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
			if (SetProperty(ref field, normalized, nameof(CustomTitle))) {
				RaisePropertyChanged(nameof(HasCustomTitle));
				RefreshTabTitle();
			}
		}
	}

	public bool HasCustomTitle => !string.IsNullOrEmpty(CustomTitle);

	public string AddressText {
		get;
		private set => SetProperty(ref field, value, nameof(AddressText));
	} = string.Empty;

	public IconNameEnum TabIcon {
		get;
		private set => SetProperty(ref field, value, nameof(TabIcon));
	} = IconNameEnum.Desktop_Regular;

	public ImageSource? TabNativeIcon {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(TabNativeIcon))) {
				RaisePropertyChanged(nameof(HasTabNativeIcon));
			}
		}
	}

	public bool HasTabNativeIcon => TabNativeIcon is not null;

	public Brush? TabCustomIconBrush {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(TabCustomIconBrush))) {
				RaisePropertyChanged(nameof(HasTabCustomIconBrush));
			}
		}
	}

	public bool HasTabCustomIconBrush => TabCustomIconBrush is not null;

	public bool IsActive {
		get;
		internal set => SetProperty(ref field, value, nameof(IsActive));
	}

	public bool IsLocked {
		get => isLocked;
		set {
			if (SetProperty(ref isLocked, value, nameof(IsLocked))) {
				RaisePropertyChanged(nameof(CloseButtonVisibility));
			}
		}
	}

	public bool IsCloseButtonVisible {
		get => isCloseButtonVisible;
		internal set {
			if (SetProperty(ref isCloseButtonVisible, value, nameof(IsCloseButtonVisible))) {
				RaisePropertyChanged(nameof(CloseButtonVisibility));
			}
		}
	}

	public System.Windows.Visibility CloseButtonVisibility =>
		!isLocked && isCloseButtonVisible
			? System.Windows.Visibility.Visible
			: System.Windows.Visibility.Collapsed;

	public bool IsLoading {
		get;
		internal set => SetProperty(ref field, value, nameof(IsLoading));
	}

	public FileEntry[] Entries { get; internal set; } = [];

	public FileEntryGroupSection[] GroupSections { get; internal set; } = [];

	public FileEntry[] UnfilteredEntries { get; internal set; } = [];

	public List<FileEntry> SearchBuffer { get; } = [];

	public List<FileEntry> BranchRawBuffer { get; } = [];

	public object BranchSyncLock { get; } = new();

	public bool IsBranchViewActive { get; internal set; }

	public bool IsBranchScanning { get; internal set; }

	public bool IsBranchProcessing { get; internal set; }

	public int BranchDiscoveredCount { get; internal set; }

	public string BranchCurrentDirectoryText { get; internal set; } = string.Empty;

	public bool BranchScanWasCancelled { get; internal set; }

	public bool BranchUsedMftFastPath { get; internal set; }

	public bool BranchIncludeFolders { get; internal set; } = true;

	public bool BranchIncludeFoldersUserOverride { get; internal set; }

	public int BranchMaxDepth { get; internal set; }

	public bool BranchIncludeArchives { get; internal set; }

	public int BranchScannedDirectoryCount { get; internal set; }

	public double BranchElapsedMilliseconds { get; internal set; }

	public ExplorerLocation? BranchRootLocation { get; internal set; }

	public FileSortOptions? PreBranchSortOptions { get; internal set; }

	public FileGroupOptions? PreBranchGroupOptions { get; internal set; }

	public ExplorerViewMode? PreBranchViewMode { get; internal set; }

	public string FilterOrSearchQuery { get; internal set; } = string.Empty;

	public string? PendingSearchInputText { get; internal set; }

	public RecursiveSearchFilterProfile SearchFilterProfile { get; internal set; } = RecursiveSearchFilterProfile.Default;

	public RecursiveSearchFilterProfile LastExecutedSearchFilterProfile { get; internal set; } = RecursiveSearchFilterProfile.Default;

	public FileQueryMatcher? ActiveSearchMatcher { get; internal set; }

	public bool IsRecursiveSearchMode { get; internal set; }

	public bool IsShowingSearchResults { get; internal set; }

	public bool IsDedicatedSearchTab { get; internal set; }

	public bool IsSearchWorkbenchExpanded { get; internal set; }

	public bool IsSearchTabVisual => IsDedicatedSearchTab || IsShowingSearchResults;

	public bool IsSearchRunning { get; internal set; }

	public bool IsCalculatingFolderSizes { get; internal set; }

	public bool IsCalculatingHashes { get; internal set; }

	public ExplorerViewMode ViewMode { get; internal set; } = ExplorerViewMode.Details;

	public int ThumbnailCardSize { get; internal set; } = ThumbnailSizePresetModel.ClampDimension(AppSettingsService.Instance.Model.DefaultDirectoryView.ThumbnailCardSize);

	public int ThumbnailCardHeight { get; internal set; } = ThumbnailSizePresetModel.ResolveHeight(
		AppSettingsService.Instance.Model.DefaultDirectoryView.ThumbnailCardSize,
		AppSettingsService.Instance.Model.DefaultDirectoryView.ThumbnailCardHeight
	);

	public bool HasExplicitThumbnailSizeOverride { get; internal set; }

	public int WaterfallBaseSize { get; internal set; } = Framework.Enums.WaterfallViewLimits.ClampBaseSize(AppSettingsService.Instance.Model.DefaultDirectoryView.WaterfallBaseSize);

	public bool HasExplicitWaterfallSizeOverride { get; internal set; }

	public WaterfallOrientation WaterfallOrientation { get; internal set; } = Enum.IsDefined(AppSettingsService.Instance.Model.DefaultDirectoryView.WaterfallOrientation)
		? AppSettingsService.Instance.Model.DefaultDirectoryView.WaterfallOrientation
		: WaterfallOrientation.Horizontal;

	public WaterfallLabelMode WaterfallLabelMode { get; internal set; } = Enum.IsDefined(AppSettingsService.Instance.Model.DefaultDirectoryView.WaterfallLabelMode)
		? AppSettingsService.Instance.Model.DefaultDirectoryView.WaterfallLabelMode
		: WaterfallLabelMode.HoverOverlay;

	public bool HasExplicitWaterfallOptionsOverride { get; internal set; }

	public ThumbnailStretchMode ThumbnailStretchMode { get; internal set; } = Enum.IsDefined(AppSettingsService.Instance.Model.DefaultDirectoryView.ThumbnailStretchMode)
		? AppSettingsService.Instance.Model.DefaultDirectoryView.ThumbnailStretchMode
		: ThumbnailStretchMode.UniformToFill;

	public bool HasExplicitThumbnailStretchOverride { get; internal set; }

	public int ListFontSize { get; internal set; } = 14;

	public List<ColumnStateSnapshot> DirectoryColumnSnapshots { get; internal set; } = [];

	public List<ColumnStateSnapshot> ThisPcColumnSnapshots { get; internal set; } = [];

	public List<ColumnStateSnapshot> BranchColumnSnapshots { get; internal set; } = [];

	public string? SearchRootPath { get; internal set; }

	public string FilterOrSearchStatusBadge { get; internal set; } = string.Empty;

	public string UnfilteredEmptyMessage { get; internal set; } = AppStrings.Details_EmptyFolder;

	public FileSortOptions SortOptions { get; internal set; } = FileSortOptions.Default;

	public FileGroupOptions GroupOptions { get; internal set; } = FileGroupOptions.None;

	public HashSet<string> CollapsedGroupKeys { get; } = new(StringComparer.Ordinal);

	public ExplorerLocation? LastProfileLocation { get; internal set; }

	public string? MatchedFolderViewRuleId { get; internal set; }

	public string? MatchedFolderViewRuleTitle { get; internal set; }

	public bool HasAdHocViewTweaks { get; internal set; }

	public double VerticalScrollOffset { get; internal set; }

	public double HorizontalScrollOffset { get; internal set; }

	public string EmptyMessage { get; internal set; } = AppStrings.Tab_Loading;

	public bool IsErrorState { get; internal set; }

	public string StatusSummaryText { get; internal set; } = AppStrings.Tab_Loading;

	public string UnfilteredStatusSummaryText { get; internal set; } = string.Empty;

	public string StatusMetricsText { get; internal set; } = string.Empty;

	public bool IsGitWorkbenchTab => CurrentLocation.IsGitLocation;

	public bool IsPluginWorkbenchTab => CurrentLocation.IsPluginLocation;

	internal GitWorkbenchViewModel? GitWorkbench { get; set; }

	internal System.Windows.UIElement? PluginTabContent { get; set; }

	public bool HasLoadedOnce { get; internal set; }

	public ExplorerTabViewModel(
		ExplorerLocation initialLocation,
		bool isLocked = false,
		FileSortOptions? sortOptions = null,
		ExplorerViewMode viewMode = ExplorerViewMode.Details
	) {
		this.isLocked = isLocked;
		if (sortOptions is not null) {
			SortOptions = sortOptions.Value;
		}
		ViewMode = viewMode;
		ApplyLocationMetadata(initialLocation);
	}

	public void ApplyLocationMetadata(ExplorerLocation location) {
		CurrentLocation = location;
		AddressText = location.AddressText;
		RefreshTabVisualIdentity();
	}

	public void RefreshTabTitle() => RefreshTabVisualIdentity();

	public void RefreshTabIconOnly() {
		if (IsSearchTabVisual) {
			TabIcon = IconNameEnum.Search_Regular;
			TabNativeIcon = null;
			TabCustomIconBrush = null;
			return;
		}

		FileIconVisual visual = FileIconService.Instance.ResolveLocationVisual(CurrentLocation, autoQueueNativeIcon: true);
		TabIcon = visual.FallbackIcon;
		TabNativeIcon = visual.NativeIcon;
		TabCustomIconBrush = visual.CustomFallbackBrush;
	}

	public void RefreshTabVisualIdentity() {
		bool searchVisual = IsSearchTabVisual;
		RefreshTabIconOnly();
		RaisePropertyChanged(nameof(IsSearchTabVisual));
		RaisePropertyChanged(nameof(IsGitWorkbenchTab));
		RaisePropertyChanged(nameof(IsPluginWorkbenchTab));

		if (HasCustomTitle) {
			Title = CustomTitle!;
			return;
		}

		if (searchVisual) {
			string rootShort = ResolveSearchRootShortTitle();
			string queryPart = !string.IsNullOrWhiteSpace(FilterOrSearchQuery)
				? FilterOrSearchQuery.Trim()
				: (SearchFilterProfile.HasActiveFilters ? SearchFilterProfile.DescribeCriteriaForDisplay() : string.Empty);
			Title = string.IsNullOrEmpty(queryPart)
				? LocalizationManager.FormatText(AppStrings.Tab_SearchRootTitleFormat, rootShort)
				: LocalizationManager.FormatText(AppStrings.Tab_SearchQueryTitleFormat, queryPart, rootShort);
			return;
		}

		string baseTitle = CurrentLocation.GetSmartTabTitle();
		Title = IsBranchViewActive ? LocalizationManager.FormatText(AppStrings.Tab_BranchTitleFormat, baseTitle) : baseTitle;
	}

	private string ResolveSearchRootShortTitle() {
		if (!string.IsNullOrWhiteSpace(SearchRootPath)
			&& ExplorerLocation.TryParse(SearchRootPath, out ExplorerLocation parsedRoot)) {
			return parsedRoot.GetSmartTabTitle();
		}
		return CurrentLocation.GetSmartTabTitle();
	}

	public string? GetFocusedItemPath() {
		int idx = SelectionModel.FocusedIndex;
		return (uint)idx < (uint)Entries.Length ? Entries[idx].FullPath : null;
	}

	public IReadOnlyList<string>? CaptureSelectedItemPathsCapped(int maxItems = 256) {
		int selectedCount = SelectionModel.SelectedCount;
		if (selectedCount <= 0 || Entries.Length == 0 || maxItems <= 0) {
			return null;
		}

		HashSet<string> rawSet = SelectionModel.CaptureSelectedPaths(Entries, out string? focusedPath);
		if (rawSet.Count == 0) {
			return null;
		}
		if (rawSet.Count <= maxItems) {
			return [.. rawSet];
		}

		List<string> capped = new(maxItems);
		bool hasFocus = false;
		foreach (string path in rawSet) {
			if (focusedPath is not null && string.Equals(path, focusedPath, StringComparison.OrdinalIgnoreCase)) {
				hasFocus = true;
			}
			if (capped.Count < maxItems) {
				capped.Add(path);
			} else if (hasFocus || focusedPath is null) {
				break;
			}
		}
		if (focusedPath is not null && !hasFocus && capped.Count > 0) {
			capped[^1] = focusedPath;
		}
		return capped;
	}

	public NavigationHistoryEntry CaptureHistorySnapshot() {
		string? focusedPath = CurrentLocation.Kind == LocationKind.ThisPc && SelectionModel.SelectedCount == 0
			? null
			: GetFocusedItemPath();
		IReadOnlyList<string>? selectedPaths = SelectionModel.SelectedCount > 1
			? CaptureSelectedItemPathsCapped()
			: null;
		SearchHistorySnapshot? searchSnap = null;
		if (IsDedicatedSearchTab || IsShowingSearchResults) {
			string rootPath = !string.IsNullOrWhiteSpace(SearchRootPath)
				? SearchRootPath
				: (CurrentLocation.IsArchiveLocation ? CurrentLocation.AddressText : CurrentLocation.Path);
			FileEntry[]? cached = !IsSearchRunning && Entries.Length <= 8000
				? [.. Entries]
				: null;
			searchSnap = new SearchHistorySnapshot(
				RootPath: rootPath,
				Query: FilterOrSearchQuery,
				FilterProfile: LastExecutedSearchFilterProfile,
				IsDedicatedSearchTab: IsDedicatedSearchTab,
				IsSearchWorkbenchExpanded: IsSearchWorkbenchExpanded,
				CachedEntries: cached,
				StatusBadge: FilterOrSearchStatusBadge,
				EmptyMessage: EmptyMessage,
				StatusSummaryText: StatusSummaryText,
				WasRunningWhenLeft: IsSearchRunning
			);
		}
		return new NavigationHistoryEntry(
			Location: CurrentLocation,
			FocusedItemPath: focusedPath,
			VerticalOffset: VerticalScrollOffset,
			SelectedItemPaths: selectedPaths,
			SearchState: searchSnap
		);
	}

	public long CurrentNavigationVersion => Interlocked.Read(ref navigationVersion);

	public long CurrentSearchVersion => Interlocked.Read(ref searchVersion);

	public long CurrentBranchVersion => Interlocked.Read(ref branchVersion);

	public long CurrentBranchComputeVersion => Interlocked.Read(ref branchComputeVersion);

	public long CurrentFolderSizeVersion => Interlocked.Read(ref folderSizeVersion);

	private static void CancelSafe(CancellationTokenSource? cts) {
		if (cts is null) {
			return;
		}
		try {
			cts.Cancel();
		} catch {
		}
	}

	public (long Version, CancellationToken Token) BeginNewNavigationScope() {
		CancelActiveSearch();
		CancelAllBranchWork();
		CancelFolderSizeCalculation();
		CancelHashCalculation();
		long version = Interlocked.Increment(ref navigationVersion);
		CancellationTokenSource next = new();
		CancellationTokenSource? prev = Interlocked.Exchange(ref loadCts, next);
		CancelSafe(prev);
		return (version, next.Token);
	}

	public (long Version, CancellationToken Token) BeginNewSearchScope() {
		long version = Interlocked.Increment(ref searchVersion);
		CancellationTokenSource next = new();
		CancellationTokenSource? prev = Interlocked.Exchange(ref searchCts, next);
		CancelSafe(prev);
		return (version, next.Token);
	}

	/// <summary>
	/// 仅停止当前正在运行的递归搜索扫描，保留 <see cref="CurrentSearchVersion"/> 以便当前搜索协程收尾落盘部分命中项。
	/// </summary>
	public void StopActiveSearchOnly() {
		CancellationTokenSource? prev = Interlocked.Exchange(ref searchCts, null);
		CancelSafe(prev);
		IsSearchRunning = false;
	}

	public void CancelActiveSearch() {
		_ = Interlocked.Increment(ref searchVersion);
		CancellationTokenSource? prev = Interlocked.Exchange(ref searchCts, null);
		CancelSafe(prev);
		IsSearchRunning = false;
	}

	internal bool TryGetCachedBranchProjection(in BranchProjectionCacheKey key, out CachedBranchProjection? projection) {
		for (int i = 0; i < branchProjectionCache.Count; i++) {
			CachedBranchProjection candidate = branchProjectionCache[i];
			if (candidate.Key == key) {
				projection = candidate;
				return true;
			}
		}
		projection = null;
		return false;
	}

	internal void StoreCachedBranchProjection(CachedBranchProjection projection) {
		for (int i = branchProjectionCache.Count - 1; i >= 0; i--) {
			if (branchProjectionCache[i].Key.BranchVersion != projection.Key.BranchVersion
				|| branchProjectionCache[i].Key == projection.Key) {
				branchProjectionCache.RemoveAt(i);
			}
		}
		if (branchProjectionCache.Count >= 2) {
			branchProjectionCache.RemoveAt(0);
		}
		branchProjectionCache.Add(projection);
	}

	internal void ClearBranchProjectionCache() => branchProjectionCache.Clear();

	public (long Version, CancellationToken Token) BeginNewBranchScope() {
		CancelActiveBranchCompute();
		ClearBranchProjectionCache();
		long version = Interlocked.Increment(ref branchVersion);
		CancellationTokenSource next = new();
		CancellationTokenSource? prev = Interlocked.Exchange(ref branchCts, next);
		CancelSafe(prev);
		IsBranchScanning = true;
		IsBranchProcessing = false;
		BranchScanWasCancelled = false;
		BranchDiscoveredCount = 0;
		BranchCurrentDirectoryText = string.Empty;
		return (version, next.Token);
	}

	/// <summary>
	/// 仅停止后台目录扫描，保留当前 <see cref="CurrentBranchVersion"/> 与已收集条目，供紧随其后的最终树序/分组定稿使用。
	/// </summary>
	public void StopActiveBranchScanOnly() {
		CancellationTokenSource? prev = Interlocked.Exchange(ref branchCts, null);
		CancelSafe(prev);
		IsBranchScanning = false;
	}

	public void CancelActiveBranchScan() => CancelAllBranchWork();

	public void CancelAllBranchWork() {
		_ = Interlocked.Increment(ref branchVersion);
		CancelActiveBranchCompute();
		ClearBranchProjectionCache();
		CancellationTokenSource? prev = Interlocked.Exchange(ref branchCts, null);
		CancelSafe(prev);
		IsBranchScanning = false;
		IsBranchProcessing = false;
	}

	public (long Version, CancellationToken Token) BeginNewBranchComputeScope() {
		long version = Interlocked.Increment(ref branchComputeVersion);
		CancellationTokenSource next = new();
		CancellationTokenSource? prev = Interlocked.Exchange(ref branchComputeCts, next);
		CancelSafe(prev);
		IsBranchProcessing = true;
		return (version, next.Token);
	}

	public void CancelActiveBranchCompute() {
		_ = Interlocked.Increment(ref branchComputeVersion);
		CancellationTokenSource? prev = Interlocked.Exchange(ref branchComputeCts, null);
		CancelSafe(prev);
		IsBranchProcessing = false;
	}

	public (long Version, CancellationToken Token) BeginNewFolderSizeScope() {
		long version = Interlocked.Increment(ref folderSizeVersion);
		CancellationTokenSource next = new();
		CancellationTokenSource? prev = Interlocked.Exchange(ref folderSizeCts, next);
		CancelSafe(prev);
		IsCalculatingFolderSizes = true;
		return (version, next.Token);
	}

	public void CancelFolderSizeCalculation() {
		_ = Interlocked.Increment(ref folderSizeVersion);
		CancellationTokenSource? prev = Interlocked.Exchange(ref folderSizeCts, null);
		CancelSafe(prev);
		IsCalculatingFolderSizes = false;
	}

	public long CurrentHashCalcVersion => Interlocked.Read(ref hashCalcVersion);

	public (long Version, CancellationToken Token) BeginNewHashCalcScope() {
		long version = Interlocked.Increment(ref hashCalcVersion);
		CancellationTokenSource next = new();
		CancellationTokenSource? prev = Interlocked.Exchange(ref hashCalcCts, next);
		CancelSafe(prev);
		IsCalculatingHashes = true;
		return (version, next.Token);
	}

	public void CancelHashCalculation() {
		_ = Interlocked.Increment(ref hashCalcVersion);
		CancellationTokenSource? prev = Interlocked.Exchange(ref hashCalcCts, null);
		CancelSafe(prev);
		IsCalculatingHashes = false;
	}

	public TabViewStateSnapshot ExportViewStateSnapshot() => new(
		ViewMode: ViewMode,
		SortOptions: SortOptions,
		GroupOptions: GroupOptions,
		ListFontSize: ListFontSize,
		ThumbnailCardSize: ThumbnailCardSize,
		ThumbnailCardHeight: ThumbnailCardHeight,
		WaterfallBaseSize: WaterfallBaseSize,
		WaterfallOrientation: WaterfallOrientation,
		WaterfallLabelMode: WaterfallLabelMode,
		ThumbnailStretchMode: ThumbnailStretchMode,
		HasExplicitThumbnailSizeOverride: HasExplicitThumbnailSizeOverride,
		HasExplicitThumbnailStretchOverride: HasExplicitThumbnailStretchOverride,
		HasExplicitWaterfallSizeOverride: HasExplicitWaterfallSizeOverride,
		HasExplicitWaterfallOptionsOverride: HasExplicitWaterfallOptionsOverride,
		HasAdHocViewTweaks: HasAdHocViewTweaks,
		CustomTitle: CustomTitle,
		IsBranchViewActive: IsBranchViewActive,
		BranchIncludeFolders: BranchIncludeFolders,
		BranchIncludeFoldersUserOverride: BranchIncludeFoldersUserOverride,
		BranchMaxDepth: BranchMaxDepth,
		BranchIncludeArchives: BranchIncludeArchives,
		LiveFilterQuery: (!IsDedicatedSearchTab && !IsShowingSearchResults && !IsRecursiveSearchMode)
			? FilterOrSearchQuery
			: null,
		DirectoryColumnSnapshots: FolderViewProfileService.CloneColumnSnapshots(DirectoryColumnSnapshots),
		ThisPcColumnSnapshots: FolderViewProfileService.CloneColumnSnapshots(ThisPcColumnSnapshots),
		BranchColumnSnapshots: FolderViewProfileService.CloneColumnSnapshots(BranchColumnSnapshots)
	);

	public void ApplyViewStateSnapshot(TabViewStateSnapshot state, bool activateBranchMetadata = true) {
		ViewMode = state.ViewMode;
		SortOptions = state.SortOptions;
		GroupOptions = state.GroupOptions;
		ListFontSize = state.ListFontSize is >= 10 and <= 28 ? (state.ListFontSize & ~1) : 14;
		int thumbW = ThumbnailSizePresetModel.ClampDimension(state.ThumbnailCardSize > 0 ? state.ThumbnailCardSize : ThumbnailSizePresetModel.DefaultWidth);
		ThumbnailCardSize = thumbW;
		ThumbnailCardHeight = ThumbnailSizePresetModel.ResolveHeight(thumbW, state.ThumbnailCardHeight);
		WaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(state.WaterfallBaseSize);
		WaterfallOrientation = Enum.IsDefined(state.WaterfallOrientation) ? state.WaterfallOrientation : WaterfallOrientation.Horizontal;
		WaterfallLabelMode = Enum.IsDefined(state.WaterfallLabelMode) ? state.WaterfallLabelMode : WaterfallLabelMode.HoverOverlay;
		ThumbnailStretchMode = Enum.IsDefined(state.ThumbnailStretchMode) ? state.ThumbnailStretchMode : ThumbnailStretchMode.UniformToFill;
		HasExplicitThumbnailSizeOverride = state.HasExplicitThumbnailSizeOverride;
		HasExplicitThumbnailStretchOverride = state.HasExplicitThumbnailStretchOverride;
		HasExplicitWaterfallSizeOverride = state.HasExplicitWaterfallSizeOverride;
		HasExplicitWaterfallOptionsOverride = state.HasExplicitWaterfallOptionsOverride;
		HasAdHocViewTweaks = state.HasAdHocViewTweaks;
		CustomTitle = state.CustomTitle;
		DirectoryColumnSnapshots = FolderViewProfileService.CloneColumnSnapshots(state.DirectoryColumnSnapshots);
		ThisPcColumnSnapshots = FolderViewProfileService.CloneColumnSnapshots(state.ThisPcColumnSnapshots);
		BranchColumnSnapshots = FolderViewProfileService.CloneColumnSnapshots(state.BranchColumnSnapshots);

		if (!IsDedicatedSearchTab && !IsShowingSearchResults && !string.IsNullOrWhiteSpace(state.LiveFilterQuery)) {
			FilterOrSearchQuery = state.LiveFilterQuery;
			PendingSearchInputText = state.LiveFilterQuery;
		}

		if (activateBranchMetadata
			&& state.IsBranchViewActive
			&& (CurrentLocation.Kind == LocationKind.LocalPath || CurrentLocation.IsArchiveLocation)) {
			IsBranchViewActive = true;
			BranchRootLocation = CurrentLocation;
			SearchRootPath = CurrentLocation.AddressText;
			BranchIncludeFolders = state.BranchIncludeFolders;
			BranchIncludeFoldersUserOverride = state.BranchIncludeFoldersUserOverride;
			BranchMaxDepth = System.Math.Max(0, state.BranchMaxDepth);
			BranchIncludeArchives = state.BranchIncludeArchives && CurrentLocation.Kind == LocationKind.LocalPath;
			RefreshTabVisualIdentity();
		}
	}

	public static IconNameEnum ResolveLocationIcon(ExplorerLocation location) {
		if (location.IsGitLocation) {
			return IconNameEnum.Branch_Regular;
		}
		if (location.IsPluginLocation) {
			return IconNameEnum.AppsAddIn_Regular;
		}
		if (location.IsArchiveLocation) {
			return IconNameEnum.FolderZip_Regular;
		}
		return location.Kind switch {
			LocationKind.ThisPc => IconNameEnum.Desktop_Regular,
			LocationKind.QuickAccess => IconNameEnum.Star_Regular,
			LocationKind.RecycleBin => Framework.Services.RecycleBinService.Instance.QuerySummary().HasItems
				? IconNameEnum.BinRecycleFull_Regular
				: IconNameEnum.BinRecycle_Regular,
			LocationKind.LocalPath when location.Path.StartsWith(@"\\", StringComparison.Ordinal) => IconNameEnum.FolderGlobe_Regular,
			LocationKind.LocalPath when location.IsDriveRoot => IconNameEnum.HardDrive_Regular,
			_ => IconNameEnum.Folder_Regular,
		};
	}

	public void Dispose() {
		CancelActiveSearch();
		CancelAllBranchWork();
		ClearBranchProjectionCache();
		CancelFolderSizeCalculation();
		CancelHashCalculation();
		CancellationTokenSource? prevLoad = Interlocked.Exchange(ref loadCts, null);
		CancelSafe(prevLoad);
		GitWorkbench?.Dispose();
		GitWorkbench = null;
		PluginTabContent = null;
		TreeController.Dispose();
	}
}
