using DevExpress.Mvvm;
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
	// ==================== 归档只读浏览 / 回收站醒目上下文横幅 ====================

	public ExplorerContextBannerKind ContextBannerKind {
		get => GetProperty(() => ContextBannerKind);
		private set {
			if (SetProperty(() => ContextBannerKind, value)) {
				RaisePropertyChanged(nameof(ContextBannerVisibility));
				RaisePropertyChanged(nameof(ArchiveBannerActionsVisibility));
				RaisePropertyChanged(nameof(RecycleBinBannerActionsVisibility));
				RaisePropertyChanged(nameof(BranchBannerActionsVisibility));
				RaisePropertyChanged(nameof(SearchBannerActionsVisibility));
				RaisePropertyChanged(nameof(IsSearchBannerBusy));
				RaisePropertyChanged(nameof(SearchBannerSpinnerVisibility));
				RaisePropertyChanged(nameof(ContextBannerStaticIconVisibility));
				RaisePropertyChanged(nameof(SearchWorkbenchVisibility));
				RaisePropertyChanged(nameof(ContextBannerIcon));
				RaisePropertyChanged(nameof(ArchiveDiskReadOnlyVisibility));
				RaisePropertyChanged(nameof(ArchiveStructuredMetaVisibility));
				RaisePropertyChanged(nameof(ContextBannerChipsVisibility));
				RaisePropertyChanged(nameof(NonStructuredBannerMetaVisibility));
				ExtractCurrentArchiveToSiblingCommand.RaiseCanExecuteChanged();
				ExtractCurrentArchiveToFolderCommand.RaiseCanExecuteChanged();
				ExitCurrentArchiveCommand.RaiseCanExecuteChanged();
				RestoreAllRecycleBinCommand.RaiseCanExecuteChanged();
				EmptyRecycleBinBannerCommand.RaiseCanExecuteChanged();
				RaiseSearchWorkbenchProperties();
			}
		}
	}

	public Visibility ContextBannerVisibility =>
		ContextBannerKind != ExplorerContextBannerKind.None ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ArchiveBannerActionsVisibility =>
		ContextBannerKind == ExplorerContextBannerKind.Archive ? Visibility.Visible : Visibility.Collapsed;

	public Visibility RecycleBinBannerActionsVisibility =>
		ContextBannerKind == ExplorerContextBannerKind.RecycleBin ? Visibility.Visible : Visibility.Collapsed;

	public Visibility BranchBannerActionsVisibility =>
		ContextBannerKind == ExplorerContextBannerKind.BranchView ? Visibility.Visible : Visibility.Collapsed;

	public Visibility SearchBannerActionsVisibility =>
		ContextBannerKind == ExplorerContextBannerKind.SearchResults ? Visibility.Visible : Visibility.Collapsed;

	public IconNameEnum ContextBannerIcon => ContextBannerKind switch {
		ExplorerContextBannerKind.RecycleBin => IconNameEnum.BinRecycleFull_Regular,
		ExplorerContextBannerKind.BranchView => IconNameEnum.Branch_Regular,
		ExplorerContextBannerKind.SearchResults => IconNameEnum.Search_Regular,
		_ => IconNameEnum.FolderZip_Regular,
	};

	// ==================== Branch View（展开视图）状态与命令 ====================

	public bool IsBranchViewActive {
		get => GetProperty(() => IsBranchViewActive);
		private set {
			if (SetProperty(() => IsBranchViewActive, value)) {
				RaiseBranchViewProperties();
			}
		}
	}

	public bool IsBranchScanning {
		get => GetProperty(() => IsBranchScanning);
		private set {
			if (SetProperty(() => IsBranchScanning, value)) {
				RaisePropertyChanged(nameof(IsBranchBusy));
				RaisePropertyChanged(nameof(BranchBannerSpinnerVisibility));
				RaisePropertyChanged(nameof(ContextBannerStaticIconVisibility));
				RaisePropertyChanged(nameof(BranchStopButtonVisibility));
				RaiseEmptyOverlayPropertiesChanged();
			}
		}
	}

	public bool IsBranchProcessing {
		get => GetProperty(() => IsBranchProcessing);
		private set {
			if (SetProperty(() => IsBranchProcessing, value)) {
				RaisePropertyChanged(nameof(IsBranchBusy));
				RaisePropertyChanged(nameof(BranchBannerSpinnerVisibility));
				RaisePropertyChanged(nameof(ContextBannerStaticIconVisibility));
				RaiseEmptyOverlayPropertiesChanged();
			}
		}
	}

	public bool IsBranchBusy => IsBranchViewActive && (IsBranchScanning || IsBranchProcessing);

	public bool IsSearchBannerBusy => ContextBannerKind == ExplorerContextBannerKind.SearchResults && IsSearchRunning;

	public Visibility BranchBannerSpinnerVisibility => IsBranchBusy ? Visibility.Visible : Visibility.Collapsed;

	public Visibility SearchBannerSpinnerVisibility => IsSearchBannerBusy ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ContextBannerStaticIconVisibility => (IsBranchBusy || IsSearchBannerBusy) ? Visibility.Collapsed : Visibility.Visible;

	public bool CanToggleBranchView =>
		CurrentLocation.Kind == LocationKind.LocalPath || CurrentLocation.IsArchiveLocation;

	public bool IsDetailsBranchTreeIndentEnabled =>
		IsBranchViewActive
		&& CurrentViewMode == ExplorerViewMode.Details
		&& SortOptions.Column == FileSortColumn.ParentPath
		&& !GroupOptions.IsGrouped;

	public bool BranchIncludeFolders {
		get => GetProperty(() => BranchIncludeFolders);
		private set {
			if (SetProperty(() => BranchIncludeFolders, value)) {
				RaisePropertyChanged(nameof(BranchIncludeFoldersLabel));
				RaisePropertyChanged(nameof(BranchIncludeFoldersIcon));
				RaisePropertyChanged(nameof(BranchOptionsButtonLabel));
			}
		}
	}

	public string BranchIncludeFoldersLabel => BranchIncludeFolders ? "含文件夹" : "仅文件";

	public IconNameEnum BranchIncludeFoldersIcon => BranchIncludeFolders ? IconNameEnum.Folder_Regular : IconNameEnum.Document_Regular;

	public int BranchMaxDepth {
		get => GetProperty(() => BranchMaxDepth);
		private set {
			if (SetProperty(() => BranchMaxDepth, value)) {
				RaisePropertyChanged(nameof(BranchMaxDepthLabel));
				RaisePropertyChanged(nameof(BranchOptionsButtonLabel));
			}
		}
	}

	public string BranchMaxDepthLabel => BranchMaxDepth switch {
		0 => "深度: 全部",
		1 => "深度: 1层",
		2 => "深度: 2层",
		_ => $"深度: {BranchMaxDepth}层",
	};

	public bool BranchIncludeArchives {
		get => GetProperty(() => BranchIncludeArchives);
		private set {
			if (SetProperty(() => BranchIncludeArchives, value)) {
				RaisePropertyChanged(nameof(BranchOptionsButtonLabel));
			}
		}
	}

	public string BranchOptionsButtonLabel {
		get {
			List<string> tags = [];
			bool defaultIncludeFolders = CurrentViewMode != ExplorerViewMode.Thumbnails;
			if (BranchIncludeFolders != defaultIncludeFolders) {
				tags.Add(BranchIncludeFolders ? "含文件夹" : "仅文件");
			}
			if (BranchMaxDepth > 0) {
				tags.Add($"{BranchMaxDepth}层");
			}
			if (BranchIncludeArchives && CurrentLocation.Kind == LocationKind.LocalPath) {
				tags.Add("含包");
			}
			return tags.Count == 0 ? "选项" : $"选项 ({string.Join("，", tags)})";
		}
	}

	public Visibility BranchIncludeArchivesVisibility =>
		IsBranchViewActive && CurrentLocation.Kind == LocationKind.LocalPath
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility BranchStopButtonVisibility =>
		IsBranchViewActive && IsBranchScanning ? Visibility.Visible : Visibility.Collapsed;

	public string BranchToggleTooltip {
		get {
			string keys = KeyboardShortcutService.Instance.GetCombinedDisplayText(ShortcutActionIds.ViewBranchToggle);
			string suffix = string.IsNullOrEmpty(keys) ? string.Empty : $" ({keys})";
			return IsBranchViewActive ? $"退出展开视图{suffix}" : $"展开视图{suffix}";
		}
	}

	public IDelegateCommand ToggleBranchViewCommand => field ??= new DelegateCommand(
		() => {
			if (ActiveTab is null) {
				return;
			}
			if (ActiveTab.IsBranchViewActive) {
				ExitBranchViewInActiveTab(reloadCurrentDirectory: true);
			} else {
				_ = EnterBranchViewInActiveTabAsync();
			}
		},
		() => CanToggleBranchView
	);

	public IDelegateCommand ToggleBranchIncludeFoldersCommand => field ??= new DelegateCommand(() => {
		if (ActiveTab is null || !ActiveTab.IsBranchViewActive) {
			return;
		}
		SetBranchIncludeFolders(!ActiveTab.BranchIncludeFolders);
	});

	public void SetBranchIncludeFolders(bool includeFolders) {
		if (ActiveTab is null || !ActiveTab.IsBranchViewActive) {
			return;
		}
		if (ActiveTab.BranchIncludeFolders == includeFolders && ActiveTab.BranchIncludeFoldersUserOverride) {
			return;
		}
		ActiveTab.BranchIncludeFoldersUserOverride = true;
		ActiveTab.BranchIncludeFolders = includeFolders;
		BranchIncludeFolders = includeFolders;
		ActiveTab.HasAdHocViewTweaks = true;
		TryAutoSaveActiveTabRule();
		RaiseFolderViewRuleStatusChanged();
		SaveTabsAndColumnsToSession();
		_ = ScheduleBranchViewRecomputeAsync(ActiveTab, resetScroll: false, preserveSelection: true, isFinalSnapshot: !ActiveTab.IsBranchScanning);
	}

	public IDelegateCommand CycleBranchMaxDepthCommand => field ??= new DelegateCommand(() => {
		if (ActiveTab is null || !ActiveTab.IsBranchViewActive) {
			return;
		}
		int nextDepth = ActiveTab.BranchMaxDepth switch {
			0 => 1,
			1 => 2,
			2 => 3,
			3 => 5,
			_ => 0,
		};
		SetBranchMaxDepth(nextDepth);
	});

	public void SetBranchMaxDepth(int maxDepth) {
		if (ActiveTab is null || !ActiveTab.IsBranchViewActive) {
			return;
		}
		int clamped = Math.Max(0, maxDepth);
		if (ActiveTab.BranchMaxDepth == clamped) {
			return;
		}
		ActiveTab.BranchMaxDepth = clamped;
		BranchMaxDepth = clamped;
		ActiveTab.HasAdHocViewTweaks = true;
		TryAutoSaveActiveTabRule();
		RaiseFolderViewRuleStatusChanged();
		SaveTabsAndColumnsToSession();
		_ = RunBranchScanAsync(ActiveTab);
	}

	public IDelegateCommand ToggleBranchIncludeArchivesCommand => field ??= new DelegateCommand(() => {
		if (ActiveTab is null || !ActiveTab.IsBranchViewActive || ActiveTab.CurrentLocation.Kind != LocationKind.LocalPath) {
			return;
		}
		SetBranchIncludeArchives(!ActiveTab.BranchIncludeArchives);
	});

	public void SetBranchIncludeArchives(bool includeArchives) {
		if (ActiveTab is null || !ActiveTab.IsBranchViewActive || ActiveTab.CurrentLocation.Kind != LocationKind.LocalPath) {
			return;
		}
		if (ActiveTab.BranchIncludeArchives == includeArchives) {
			return;
		}
		ActiveTab.BranchIncludeArchives = includeArchives;
		BranchIncludeArchives = includeArchives;
		AppSettingsService.Instance.Model.BranchViewIncludeArchives = includeArchives;
		AppSettingsService.Instance.SaveSettings();
		ActiveTab.HasAdHocViewTweaks = true;
		TryAutoSaveActiveTabRule();
		RaiseFolderViewRuleStatusChanged();
		SaveTabsAndColumnsToSession();
		_ = RunBranchScanAsync(ActiveTab);
	}

	public IDelegateCommand StopBranchScanCommand => field ??= new DelegateCommand(() => {
		StopActiveBranchScan();
	});

	public bool StopActiveBranchScan() {
		if (ActiveTab is null || !ActiveTab.IsBranchScanning) {
			return false;
		}
		ActiveTab.BranchScanWasCancelled = true;
		ActiveTab.StopActiveBranchScanOnly();
		ActiveTab.IsBranchProcessing = true;
		IsBranchScanning = false;
		IsBranchProcessing = true;
		RefreshContextBanner();
		RaiseEmptyOverlayPropertiesChanged();
		return true;
	}

	private void RaiseBranchViewProperties() {
		RaisePropertyChanged(nameof(CanToggleBranchView));
		RaisePropertyChanged(nameof(IsBranchBusy));
		RaisePropertyChanged(nameof(BranchBannerSpinnerVisibility));
		RaisePropertyChanged(nameof(ContextBannerStaticIconVisibility));
		RaisePropertyChanged(nameof(IsDetailsBranchTreeIndentEnabled));
		RaisePropertyChanged(nameof(BranchIncludeFoldersLabel));
		RaisePropertyChanged(nameof(BranchIncludeFoldersIcon));
		RaisePropertyChanged(nameof(BranchMaxDepthLabel));
		RaisePropertyChanged(nameof(BranchOptionsButtonLabel));
		RaisePropertyChanged(nameof(BranchIncludeArchivesVisibility));
		RaisePropertyChanged(nameof(BranchStopButtonVisibility));
		RaisePropertyChanged(nameof(BranchToggleTooltip));
		ToggleBranchViewCommand.RaiseCanExecuteChanged();
	}

	public async Task EnterBranchViewInActiveTabAsync() {
		ExplorerTabViewModel? tab = ActiveTab;
		if (tab is null || (tab.CurrentLocation.Kind != LocationKind.LocalPath && !tab.CurrentLocation.IsArchiveLocation)) {
			return;
		}

		CancelInlineRenameRequested?.Invoke();
		tab.CancelActiveSearch();
		tab.IsDedicatedSearchTab = false;
		tab.IsSearchWorkbenchExpanded = false;
		tab.IsShowingSearchResults = false;
		tab.IsRecursiveSearchMode = false;

		tab.PreBranchSortOptions = tab.SortOptions;
		tab.PreBranchGroupOptions = tab.GroupOptions;
		tab.PreBranchViewMode = tab.ViewMode;
		tab.IsBranchViewActive = true;
		tab.BranchRootLocation = tab.CurrentLocation;
		tab.SearchRootPath = tab.CurrentLocation.AddressText;
		tab.BranchIncludeFoldersUserOverride = false;
		tab.BranchMaxDepth = 0;
		tab.BranchIncludeArchives = tab.CurrentLocation.Kind == LocationKind.LocalPath
			&& AppSettingsService.Instance.Model.BranchViewIncludeArchives;
		tab.CollapsedGroupKeys.Clear();

		if (tab.ViewMode is ExplorerViewMode.Thumbnails or ExplorerViewMode.Waterfall) {
			tab.BranchIncludeFolders = false;
			tab.GroupOptions = FileGroupOptions.CreateDefaultFor(FileGroupBy.ParentDirectory);
			tab.SortOptions = FileSortOptions.Default;
		} else {
			tab.BranchIncludeFolders = true;
			tab.GroupOptions = FileGroupOptions.None;
			tab.SortOptions = new FileSortOptions(FileSortColumn.ParentPath, Ascending: true, FoldersFirst: true);
		}

		tab.HasAdHocViewTweaks = true;
		TryAutoSaveActiveTabRule();
		RaiseFolderViewRuleStatusChanged();
		tab.RefreshTabTitle();
		lock (tab.BranchSyncLock) {
			tab.BranchRawBuffer.Clear();
		}
		tab.BranchDiscoveredCount = 0;
		tab.BranchCurrentDirectoryText = string.Empty;
		tab.UnfilteredEntries = [];
		tab.Entries = [];
		tab.GroupSections = [];
		tab.VerticalScrollOffset = 0.0;
		tab.HorizontalScrollOffset = 0.0;
		SyncActiveTabStateToWorkspace(tab, syncTree: false);
		SaveTabsAndColumnsToSession();
		await RunBranchScanAsync(tab);
	}

	public void ExitBranchViewInActiveTab(bool reloadCurrentDirectory = true) {
		ExplorerTabViewModel? tab = ActiveTab;
		if (tab is null || !tab.IsBranchViewActive) {
			return;
		}

		tab.CancelAllBranchWork();
		tab.IsBranchViewActive = false;
		tab.IsBranchScanning = false;
		tab.IsBranchProcessing = false;
		tab.BranchScanWasCancelled = false;
		tab.BranchUsedMftFastPath = false;
		tab.BranchDiscoveredCount = 0;
		tab.BranchCurrentDirectoryText = string.Empty;
		lock (tab.BranchSyncLock) {
			tab.BranchRawBuffer.Clear();
		}
		tab.BranchRootLocation = null;
		tab.SearchRootPath = null;
		tab.CollapsedGroupKeys.Clear();
		if (tab.PreBranchSortOptions is FileSortOptions prevSort) {
			tab.SortOptions = prevSort;
		} else if (tab.SortOptions.Column == FileSortColumn.ParentPath) {
			tab.SortOptions = FileSortOptions.Default;
		}
		if (tab.PreBranchGroupOptions is FileGroupOptions prevGroup) {
			tab.GroupOptions = prevGroup;
		} else if (tab.GroupOptions.GroupBy == FileGroupBy.ParentDirectory) {
			tab.GroupOptions = FileGroupOptions.None;
		}
		if (tab.PreBranchViewMode is ExplorerViewMode prevViewMode) {
			tab.ViewMode = prevViewMode;
		}
		tab.PreBranchSortOptions = null;
		tab.PreBranchGroupOptions = null;
		tab.PreBranchViewMode = null;
		tab.HasAdHocViewTweaks = true;
		TryAutoSaveActiveTabRule();
		RaiseFolderViewRuleStatusChanged();
		tab.RefreshTabTitle();
		SaveTabsAndColumnsToSession();

		if (reloadCurrentDirectory) {
			_ = RefreshActiveTabAsync();
		} else {
			SyncActiveTabStateToWorkspace(tab, syncTree: false);
		}
	}

	private sealed class BranchComputeResult {
		public required FileEntry[] RawSnapshot { get; init; }

		public required FileEntry[] Entries { get; init; }

		public required FileEntryGroupSection[] GroupSections { get; init; }

		public required int HiddenNoiseCount { get; init; }

		public required int DirectoryCount { get; init; }

		public required int FileCount { get; init; }

		public required long FileBytes { get; init; }

		public required int[] SelectedIndices { get; init; }

		public required int FocusedIndex { get; init; }
	}

	private async Task RunBranchScanAsync(ExplorerTabViewModel tab) {
		(long branchVer, CancellationToken token) = tab.BeginNewBranchScope();
		ExplorerLocation rootLoc = tab.BranchRootLocation ?? tab.CurrentLocation;
		string rootAddress = rootLoc.AddressText;
		tab.SearchRootPath = rootAddress;
		lock (tab.BranchSyncLock) {
			tab.BranchRawBuffer.Clear();
		}
		tab.BranchDiscoveredCount = 0;
		tab.BranchScannedDirectoryCount = 0;
		tab.BranchElapsedMilliseconds = 0.0;
		tab.BranchCurrentDirectoryText = string.Empty;
		tab.BranchUsedMftFastPath = false;
		tab.UnfilteredEntries = [];
		tab.Entries = [];
		tab.GroupSections = [];
		tab.IsErrorState = false;
		tab.EmptyMessage = "正在扫描子目录...";

		if (ReferenceEquals(tab, ActiveTab)) {
			IsBranchScanning = true;
			IsBranchProcessing = false;
			CurrentEntries = [];
			CurrentGroupSections = [];
			EmptyMessage = tab.EmptyMessage;
			RaiseEmptyOverlayPropertiesChanged();
			RefreshContextBanner();
		}

		AppSettingsModel settings = AppSettingsService.Instance.Model;
		BranchViewOptions options = new(
			MaxDepth: tab.BranchMaxDepth,
			IncludeHidden: ShowHiddenItems,
			IncludeProtectedSystem: settings.ShowProtectedSystemFiles,
			IncludeArchives: tab.BranchIncludeArchives && rootLoc.Kind == LocationKind.LocalPath,
			BatchFlushIntervalMs: 100,
			BatchFlushCountThreshold: 2048
		);

		int bannerTickPending = 0;
		int computeInFlight = 0;
		long lastBannerTick = 0L;
		long lastComputeTick = 0L;
		int latestDiscovered = 0;
		int latestScannedDirs = 0;
		long latestElapsedBits = BitConverter.DoubleToInt64Bits(0.0);
		string? latestCurrentDir = null;

		BranchViewSummary summary;
		try {
			summary = await FileBranchViewService.Instance.EnumerateBranchStreamingAsync(
				rootLoc,
				options,
				batch => {
					if (isDisposed || branchVer != tab.CurrentBranchVersion || !tab.IsBranchViewActive) {
						return;
					}

					int discovered;
					lock (tab.BranchSyncLock) {
						if (branchVer != tab.CurrentBranchVersion || !tab.IsBranchViewActive) {
							return;
						}
						tab.BranchRawBuffer.AddRange(batch.NewEntries);
						discovered = tab.BranchRawBuffer.Count;
					}

					Volatile.Write(ref latestDiscovered, discovered);
					Volatile.Write(ref latestScannedDirs, batch.ScannedDirectoryCount);
					Volatile.Write(ref latestElapsedBits, BitConverter.DoubleToInt64Bits(batch.ElapsedMilliseconds));
					Volatile.Write(ref latestCurrentDir, batch.CurrentDirectoryPath);

					long now = Environment.TickCount64;
					long prevBanner = Interlocked.Read(ref lastBannerTick);
					if ((now - prevBanner >= 100 || prevBanner == 0)
						&& Interlocked.CompareExchange(ref bannerTickPending, 1, 0) == 0) {
						System.Windows.Threading.Dispatcher? uiDispatcher = Application.Current?.Dispatcher;
						if (uiDispatcher is null) {
							Volatile.Write(ref bannerTickPending, 0);
						} else {
							Interlocked.Exchange(ref lastBannerTick, now);
							_ = uiDispatcher.BeginInvoke(() => {
								try {
									if (isDisposed || branchVer != tab.CurrentBranchVersion || !tab.IsBranchViewActive) {
										return;
									}
									tab.BranchDiscoveredCount = Volatile.Read(ref latestDiscovered);
									tab.BranchScannedDirectoryCount = Volatile.Read(ref latestScannedDirs);
									tab.BranchElapsedMilliseconds = BitConverter.Int64BitsToDouble(Volatile.Read(ref latestElapsedBits));
									string? rawDir = Volatile.Read(ref latestCurrentDir);
									tab.BranchCurrentDirectoryText = FormatBranchRelativeDirHint(rawDir, rootAddress);
									if (ReferenceEquals(tab, ActiveTab)) {
										RefreshContextBanner();
									}
								} finally {
									Volatile.Write(ref bannerTickPending, 0);
								}
							});
						}
					}

					// 超过 10 万项后停止中途重复全量重排（仅保持横幅计数与当前子目录实时刷新），待扫完/停止后一次高速建树定稿
					if (discovered <= 100000 || tab.Entries.Length == 0) {
						long adaptiveIntervalMs = discovered switch {
							<= 2000 => 180L,
							<= 15000 => 450L,
							<= 60000 => 1000L,
							_ => 1800L,
						};
						long prevCompute = Interlocked.Read(ref lastComputeTick);
						if ((prevCompute == 0 || (now - prevCompute) >= adaptiveIntervalMs)
							&& !token.IsCancellationRequested
							&& Interlocked.CompareExchange(ref computeInFlight, 1, 0) == 0) {
							System.Windows.Threading.Dispatcher? uiDispatcher = Application.Current?.Dispatcher;
							if (uiDispatcher is null) {
								Volatile.Write(ref computeInFlight, 0);
							} else {
								Interlocked.Exchange(ref lastComputeTick, now);
								_ = uiDispatcher.BeginInvoke(() => {
									_ = RunCoalescedBranchComputeAsync(tab, branchVer, () => Volatile.Write(ref computeInFlight, 0));
								});
							}
						}
					}
				},
				token
			);
		} catch (OperationCanceledException) {
			int fallbackCount;
			lock (tab.BranchSyncLock) {
				fallbackCount = tab.BranchRawBuffer.Count;
			}
			summary = new BranchViewSummary {
				WasCancelled = true,
				UsedMftFastPath = false,
				TotalEntries = fallbackCount,
				ScannedDirectoryCount = Volatile.Read(ref latestScannedDirs),
				ElapsedMilliseconds = BitConverter.Int64BitsToDouble(Volatile.Read(ref latestElapsedBits)),
			};
		}

		if (isDisposed || branchVer != tab.CurrentBranchVersion || !tab.IsBranchViewActive) {
			return;
		}

		int finalCount;
		lock (tab.BranchSyncLock) {
			finalCount = tab.BranchRawBuffer.Count;
		}
		tab.IsBranchScanning = false;
		tab.BranchScanWasCancelled = summary.WasCancelled || tab.BranchScanWasCancelled;
		tab.BranchUsedMftFastPath = summary.UsedMftFastPath;
		tab.BranchDiscoveredCount = finalCount;
		tab.BranchScannedDirectoryCount = summary.ScannedDirectoryCount;
		tab.BranchElapsedMilliseconds = summary.ElapsedMilliseconds;
		tab.BranchCurrentDirectoryText = string.Empty;
		tab.HasLoadedOnce = true;

		if (ReferenceEquals(tab, ActiveTab)) {
			IsBranchScanning = false;
			RefreshContextBanner();
		}

		await ScheduleBranchViewRecomputeAsync(tab, resetScroll: false, preserveSelection: true, isFinalSnapshot: true);
	}

	private async Task RunCoalescedBranchComputeAsync(ExplorerTabViewModel tab, long branchVer, Action onFinished) {
		try {
			if (isDisposed || branchVer != tab.CurrentBranchVersion || !tab.IsBranchViewActive || !tab.IsBranchScanning) {
				return;
			}
			await ScheduleBranchViewRecomputeAsync(tab, resetScroll: false, preserveSelection: true, isFinalSnapshot: false);
		} finally {
			onFinished();
		}
	}

	private static string FormatBranchRelativeDirHint(string? fullDirPath, string? rootPath) {
		if (string.IsNullOrWhiteSpace(fullDirPath)) {
			return string.Empty;
		}
		string[] segments = BranchPathHelper.ExtractRelativeSegments(fullDirPath, rootPath);
		if (segments.Length == 0) {
			return string.Empty;
		}
		string rel = string.Join("/", segments);
		return rel.Length <= 48 ? "./" + rel : "…/" + rel[^46..];
	}

	private ExplorerTabViewModel.BranchProjectionCacheKey BuildBranchProjectionCacheKey(ExplorerTabViewModel tab, int rawCount) {
		CompiledCustomHideFilter activeHideFilter = IsCustomHideRulesEnabled ? compiledCustomHideFilter : CompiledCustomHideFilter.Empty;
		bool applyCustomHide = activeHideFilter.HasActiveRules
			&& tab.CurrentLocation.Kind != LocationKind.ThisPc
			&& tab.CurrentLocation.Kind != LocationKind.RecycleBin;
		return new ExplorerTabViewModel.BranchProjectionCacheKey(
			BranchVersion: tab.CurrentBranchVersion,
			RawCount: rawCount,
			IncludeFolders: tab.BranchIncludeFolders,
			SortOptions: tab.SortOptions,
			GroupOptions: tab.GroupOptions,
			FilterQuery: tab.FilterOrSearchQuery ?? string.Empty,
			CustomHideToken: applyCustomHide ? activeHideFilter : null
		);
	}

	private bool TryApplyCachedBranchProjectionSynchronously(ExplorerTabViewModel tab) {
		if (isDisposed || !tab.IsBranchViewActive || tab.IsBranchScanning) {
			return false;
		}

		int rawCount;
		lock (tab.BranchSyncLock) {
			rawCount = tab.BranchRawBuffer.Count;
		}
		if (rawCount <= 0) {
			return false;
		}

		ExplorerTabViewModel.BranchProjectionCacheKey key = BuildBranchProjectionCacheKey(tab, rawCount);
		if (!tab.TryGetCachedBranchProjection(in key, out ExplorerTabViewModel.CachedBranchProjection? cached) || cached is null) {
			return false;
		}

		tab.CancelActiveBranchCompute();
		bool allSelectedFastPath = TryCaptureAllSelectedFastPath(tab, out string? focusPath);
		HashSet<string>? prevSelected = (!allSelectedFastPath && tab.Entries.Length > 0)
			? tab.SelectionModel.CaptureSelectedPaths(tab.Entries, out focusPath)
			: null;

		FileEntryGroupSection[] sections = cached.GroupSections;
		if (sections.Length > 0) {
			bool anyCollapseMismatch = false;
			for (int i = 0; i < sections.Length; i++) {
				if (sections[i].IsCollapsed != tab.CollapsedGroupKeys.Contains(sections[i].Key)) {
					anyCollapseMismatch = true;
					break;
				}
			}
			if (anyCollapseMismatch) {
				FileEntryGroupSection[] adjusted = new FileEntryGroupSection[sections.Length];
				for (int i = 0; i < sections.Length; i++) {
					adjusted[i] = sections[i] with { IsCollapsed = tab.CollapsedGroupKeys.Contains(sections[i].Key) };
				}
				sections = adjusted;
			}
		}

		tab.IsBranchProcessing = false;
		tab.BranchDiscoveredCount = cached.RawSnapshot.Length;
		tab.UnfilteredEntries = cached.RawSnapshot;
		tab.Entries = cached.Entries;
		tab.GroupSections = sections;
		tab.EmptyMessage = cached.Entries.Length > 0
			? string.Empty
			: (!string.IsNullOrWhiteSpace(tab.FilterOrSearchQuery)
				? $"展开视图中没有匹配“{tab.FilterOrSearchQuery}”的项目"
				: (cached.HiddenNoiseCount > 0 ? $"已按自定义规则隐藏 {cached.HiddenNoiseCount} 项" : "当前范围内没有可显示的项目"));

		if (!string.IsNullOrWhiteSpace(tab.FilterOrSearchQuery)) {
			FileQueryMatcher badgeMatcher = new(tab.FilterOrSearchQuery);
			tab.FilterOrSearchStatusBadge = badgeMatcher.IsEmpty
				? string.Empty
				: $"过滤: {cached.Entries.Length:N0} / {Math.Max(0, cached.RawSnapshot.Length - cached.HiddenNoiseCount):N0} 项";
		} else {
			tab.FilterOrSearchStatusBadge = string.Empty;
		}

		if (allSelectedFastPath && cached.Entries.Length == tab.SelectionModel.ItemCount) {
			tab.SelectionModel.RestoreAllSelected(cached.Entries, focusPath);
		} else if (prevSelected is not null && prevSelected.Count > 0 && cached.Entries.Length > 0) {
			tab.SelectionModel.RestoreByPaths(cached.Entries, prevSelected, focusPath);
			if (tab.SelectionModel.SelectedCount == 0) {
				tab.SelectionModel.SelectSingle(0);
			}
		} else if (cached.Entries.Length > 0) {
			tab.SelectionModel.SelectSingle(0);
		} else {
			tab.SelectionModel.RestoreByIndices(0, [], -1);
		}

		tab.StatusSummaryText = tab.BranchIncludeFolders
			? $"{cached.Entries.Length:N0} 个项目（{cached.DirectoryCount:N0} 个文件夹，{cached.FileCount:N0} 个文件，{FileFormatHelper.FormatSize(cached.FileBytes)}）"
			: $"{cached.FileCount:N0} 个文件（共 {FileFormatHelper.FormatSize(cached.FileBytes)}）";
		tab.StatusMetricsText = FileFormatHelper.FormatDurationMs(tab.BranchElapsedMilliseconds);

		if (ReferenceEquals(tab, ActiveTab)) {
			IsBranchProcessing = false;
			EmptyMessage = tab.EmptyMessage;
			FilterOrSearchBadgeText = tab.FilterOrSearchStatusBadge;
			RaiseEmptyOverlayPropertiesChanged();
		}
		return true;
	}

	private async Task ScheduleBranchViewRecomputeAsync(
		ExplorerTabViewModel tab,
		bool resetScroll,
		bool preserveSelection,
		bool isFinalSnapshot
	) {
		if (isDisposed || !tab.IsBranchViewActive) {
			return;
		}

		long branchVer = tab.CurrentBranchVersion;
		(long computeVer, CancellationToken computeToken) = tab.BeginNewBranchComputeScope();

		bool includeFolders = tab.BranchIncludeFolders;
		CompiledCustomHideFilter activeHideFilter = IsCustomHideRulesEnabled ? compiledCustomHideFilter : CompiledCustomHideFilter.Empty;
		bool applyCustomHide = activeHideFilter.HasActiveRules && tab.CurrentLocation.Kind != LocationKind.ThisPc && tab.CurrentLocation.Kind != LocationKind.RecycleBin;
		string filterQuery = tab.FilterOrSearchQuery;
		FileSortOptions sortOptions = tab.SortOptions;
		FileGroupOptions groupOptions = tab.GroupOptions;
		string? searchRootPath = tab.SearchRootPath;
		HashSet<string> collapsedKeysSnapshot = tab.CollapsedGroupKeys.Count > 0
			? new HashSet<string>(tab.CollapsedGroupKeys, StringComparer.Ordinal)
			: [];

		HashSet<string>? prevSelected = null;
		string? focusToKeep = null;
		if (preserveSelection && tab.Entries.Length > 0) {
			prevSelected = tab.SelectionModel.CaptureSelectedPaths(tab.Entries, out focusToKeep);
		}

		if (ReferenceEquals(tab, ActiveTab)) {
			IsBranchProcessing = true;
			RefreshContextBanner();
		}

		BranchComputeResult? result = null;
		try {
			result = await Task.Run(() => {
				if (computeToken.IsCancellationRequested) {
					return null;
				}
				FileEntry[] rawSnapshot;
				lock (tab.BranchSyncLock) {
					int rawCount = tab.BranchRawBuffer.Count;
					rawSnapshot = rawCount > 0 ? tab.BranchRawBuffer.ToArray() : [];
				}

				if (computeToken.IsCancellationRequested) {
					return null;
				}

				int hiddenNoiseCount = 0;
				FileEntry[] working = rawSnapshot;

				if (!includeFolders && working.Length > 0) {
					List<FileEntry> filesOnly = new(working.Length);
					for (int i = 0; i < working.Length; i++) {
						if (!working[i].IsDirectoryLike) {
							filesOnly.Add(working[i]);
						}
					}
					working = filesOnly.ToArray();
				}

				if (computeToken.IsCancellationRequested) {
					return null;
				}

				if (applyCustomHide && working.Length > 0) {
					List<FileEntry> clean = new(working.Length);
					for (int i = 0; i < working.Length; i++) {
						if (activeHideFilter.ShouldHide(in working[i])) {
							hiddenNoiseCount++;
						} else {
							clean.Add(working[i]);
						}
					}
					if (hiddenNoiseCount > 0) {
						working = clean.ToArray();
					}
				}

				if (computeToken.IsCancellationRequested) {
					return null;
				}

				if (!string.IsNullOrWhiteSpace(filterQuery)) {
					FileQueryMatcher matcher = new(filterQuery);
					if (!matcher.IsEmpty) {
						working = FilterEntriesWithMatcher(working, matcher);
					}
				}

				if (computeToken.IsCancellationRequested) {
					return null;
				}

				FileEntryGroupSection[] sections;
				if (!groupOptions.IsGrouped) {
					if (working.Length > 1) {
						if (sortOptions.Column == FileSortColumn.ParentPath && !string.IsNullOrEmpty(searchRootPath)) {
							if (!BranchTreeSorter.SortBranchTreeInPlace(working, searchRootPath, sortOptions.Ascending, computeToken)) {
								return null;
							}
						} else {
							if (!BranchTreeSorter.ParallelSortInPlace(working, CreateEntryComparer(sortOptions, null), computeToken)) {
								return null;
							}
						}
					}
					sections = [];
				} else {
					string? branchTreeRoot = sortOptions.Column == FileSortColumn.ParentPath ? searchRootPath : null;
					sections = FileGroupingEngine.SortAndGroupInPlace(
						working,
						groupOptions,
						CreateEntryComparer(sortOptions, branchTreeRoot),
						collapsedKeysSnapshot,
						DateTime.Now,
						static e => FileIconService.Instance.GetTypeDescription(in e),
						searchRootPath
					);
				}

				if (computeToken.IsCancellationRequested) {
					return null;
				}

				int dirCount = 0;
				int fileCount = 0;
				long fileBytes = 0L;
				for (int i = 0; i < working.Length; i++) {
					if (working[i].IsDirectoryLike) {
						dirCount++;
					} else {
						fileCount++;
						if (working[i].SizeBytes > 0) {
							fileBytes += working[i].SizeBytes;
						}
					}
				}

				int[] selectedIndices = [];
				int focusedIndex = working.Length > 0 ? 0 : -1;
				if (prevSelected is not null && prevSelected.Count > 0 && working.Length > 0) {
					List<int> matched = new(Math.Min(prevSelected.Count, working.Length));
					int foundFocus = -1;
					for (int i = 0; i < working.Length; i++) {
						string p = working[i].FullPath;
						if (prevSelected.Contains(p)) {
							matched.Add(i);
							if (foundFocus < 0) {
								foundFocus = i;
							}
						}
						if (focusToKeep is not null && string.Equals(p, focusToKeep, StringComparison.OrdinalIgnoreCase)) {
							foundFocus = i;
						}
					}
					if (matched.Count > 0) {
						selectedIndices = matched.ToArray();
						focusedIndex = foundFocus >= 0 ? foundFocus : selectedIndices[0];
					} else {
						selectedIndices = [0];
						focusedIndex = 0;
					}
				} else if (working.Length > 0) {
					selectedIndices = [0];
					focusedIndex = 0;
				}

				return new BranchComputeResult {
					RawSnapshot = rawSnapshot,
					Entries = working,
					GroupSections = sections,
					HiddenNoiseCount = hiddenNoiseCount,
					DirectoryCount = dirCount,
					FileCount = fileCount,
					FileBytes = fileBytes,
					SelectedIndices = selectedIndices,
					FocusedIndex = focusedIndex,
				};
			});
		} catch (OperationCanceledException) {
			return;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			if (!isDisposed && branchVer == tab.CurrentBranchVersion && computeVer == tab.CurrentBranchComputeVersion) {
				tab.IsBranchProcessing = false;
				if (ReferenceEquals(tab, ActiveTab)) {
					IsBranchProcessing = false;
					RefreshContextBanner();
				}
			}
			return;
		}

		if (result is null
			|| isDisposed
			|| branchVer != tab.CurrentBranchVersion
			|| computeVer != tab.CurrentBranchComputeVersion
			|| !tab.IsBranchViewActive) {
			return;
		}

		tab.IsBranchProcessing = false;
		tab.BranchDiscoveredCount = result.RawSnapshot.Length;
		tab.UnfilteredEntries = result.RawSnapshot;
		tab.Entries = result.Entries;
		tab.GroupSections = result.GroupSections;

		if (isFinalSnapshot && !tab.IsBranchScanning && result.RawSnapshot.Length > 0) {
			ExplorerTabViewModel.BranchProjectionCacheKey cacheKey = new(
				BranchVersion: branchVer,
				RawCount: result.RawSnapshot.Length,
				IncludeFolders: includeFolders,
				SortOptions: sortOptions,
				GroupOptions: groupOptions,
				FilterQuery: filterQuery ?? string.Empty,
				CustomHideToken: applyCustomHide ? activeHideFilter : null
			);
			tab.StoreCachedBranchProjection(new ExplorerTabViewModel.CachedBranchProjection {
				Key = cacheKey,
				RawSnapshot = result.RawSnapshot,
				Entries = result.Entries,
				GroupSections = result.GroupSections,
				HiddenNoiseCount = result.HiddenNoiseCount,
				DirectoryCount = result.DirectoryCount,
				FileCount = result.FileCount,
				FileBytes = result.FileBytes,
			});
		}

		if (result.Entries.Length == 0) {
			if (tab.IsBranchScanning) {
				tab.EmptyMessage = "正在扫描子目录...";
			} else if (!string.IsNullOrWhiteSpace(filterQuery)) {
				tab.EmptyMessage = $"展开视图中没有匹配“{filterQuery}”的项目";
			} else if (result.HiddenNoiseCount > 0) {
				tab.EmptyMessage = $"已按自定义规则隐藏 {result.HiddenNoiseCount} 项";
			} else {
				tab.EmptyMessage = "当前范围内没有可显示的项目";
			}
		} else {
			tab.EmptyMessage = string.Empty;
		}

		if (!string.IsNullOrWhiteSpace(filterQuery)) {
			FileQueryMatcher badgeMatcher = new(filterQuery);
			tab.FilterOrSearchStatusBadge = badgeMatcher.IsEmpty
				? string.Empty
				: $"过滤: {result.Entries.Length:N0} / {Math.Max(0, result.RawSnapshot.Length - result.HiddenNoiseCount):N0} 项";
		} else {
			tab.FilterOrSearchStatusBadge = string.Empty;
		}

		tab.SelectionModel.RestoreByIndices(result.Entries.Length, result.SelectedIndices, result.FocusedIndex);
		tab.StatusSummaryText = includeFolders
			? $"{result.Entries.Length:N0} 个项目（{result.DirectoryCount:N0} 个文件夹，{result.FileCount:N0} 个文件，{FileFormatHelper.FormatSize(result.FileBytes)}）"
			: $"{result.FileCount:N0} 个文件（共 {FileFormatHelper.FormatSize(result.FileBytes)}）";
		tab.StatusMetricsText = FileFormatHelper.FormatDurationMs(tab.BranchElapsedMilliseconds);

		if (resetScroll) {
			tab.VerticalScrollOffset = 0.0;
			tab.HorizontalScrollOffset = 0.0;
		}

		if (ReferenceEquals(tab, ActiveTab)) {
			PushBranchSnapshotToActiveWorkspace(tab, resetScroll, isFinalSnapshot);
		}
	}

	private void PushBranchSnapshotToActiveWorkspace(ExplorerTabViewModel tab, bool resetScroll, bool isFinalSnapshot) {
		IsBranchProcessing = tab.IsBranchProcessing;
		IsBranchScanning = tab.IsBranchScanning;
		FilterOrSearchBadgeText = tab.FilterOrSearchStatusBadge;
		EmptyMessage = tab.EmptyMessage;
		CurrentEntries = tab.Entries;
		CurrentGroupSections = tab.GroupSections;
		StatusSummaryText = tab.StatusSummaryText;
		StatusMetricsText = tab.StatusMetricsText;
		UpdateSelectionSummary();
		RefreshContextBanner();
		RaiseBranchViewProperties();
		RaiseEmptyOverlayPropertiesChanged();
		if (resetScroll) {
			ApplyScrollOffsetsRequested?.Invoke(0.0, 0.0);
			if (tab.SelectionModel.FocusedIndex > 0) {
				ScrollRowIntoViewRequested?.Invoke(tab.SelectionModel.FocusedIndex);
			}
		}
		if (isFinalSnapshot && !tab.IsBranchScanning) {
			SyncFolderThumbnailPreGeneration(forceAll: false);
		}
	}

	public string ContextBannerBadgeText {
		get => GetProperty(() => ContextBannerBadgeText) ?? string.Empty;
		private set => SetProperty(() => ContextBannerBadgeText, value);
	}

	public string ContextBannerTitleText {
		get => GetProperty(() => ContextBannerTitleText) ?? string.Empty;
		private set {
			if (SetProperty(() => ContextBannerTitleText, value)) {
				RaisePropertyChanged(nameof(ContextBannerTitleVisibility));
			}
		}
	}

	public Visibility ContextBannerTitleVisibility =>
		string.IsNullOrEmpty(ContextBannerTitleText) ? Visibility.Collapsed : Visibility.Visible;

	public string ContextBannerMetaText {
		get => GetProperty(() => ContextBannerMetaText) ?? string.Empty;
		private set => SetProperty(() => ContextBannerMetaText, value);
	}

	public string ContextBannerTooltip {
		get => GetProperty(() => ContextBannerTooltip) ?? string.Empty;
		private set => SetProperty(() => ContextBannerTooltip, value);
	}

	public bool HasContextBannerEncryptedHint {
		get => GetProperty(() => HasContextBannerEncryptedHint);
		private set {
			if (SetProperty(() => HasContextBannerEncryptedHint, value)) {
				RaisePropertyChanged(nameof(ContextBannerEncryptedVisibility));
			}
		}
	}

	public Visibility ContextBannerEncryptedVisibility =>
		HasContextBannerEncryptedHint ? Visibility.Visible : Visibility.Collapsed;

	public bool HasArchiveDiskReadOnlyHint {
		get => GetProperty(() => HasArchiveDiskReadOnlyHint);
		private set {
			if (SetProperty(() => HasArchiveDiskReadOnlyHint, value)) {
				RaisePropertyChanged(nameof(ArchiveDiskReadOnlyVisibility));
			}
		}
	}

	public Visibility ArchiveDiskReadOnlyVisibility =>
		(ContextBannerKind == ExplorerContextBannerKind.Archive && HasArchiveDiskReadOnlyHint)
			? Visibility.Visible
			: Visibility.Collapsed;

	public bool HasStructuredArchiveBannerMeta {
		get => GetProperty(() => HasStructuredArchiveBannerMeta);
		private set {
			if (SetProperty(() => HasStructuredArchiveBannerMeta, value)) {
				RaisePropertyChanged(nameof(ArchiveStructuredMetaVisibility));
				RaisePropertyChanged(nameof(ContextBannerChipsVisibility));
				RaisePropertyChanged(nameof(NonStructuredBannerMetaVisibility));
			}
		}
	}

	public Visibility ArchiveStructuredMetaVisibility =>
		(ContextBannerKind == ExplorerContextBannerKind.Archive && HasStructuredArchiveBannerMeta)
			? Visibility.Visible
			: Visibility.Collapsed;

	public IReadOnlyList<BannerMetaChip> ContextBannerMetaChips {
		get => GetProperty(() => ContextBannerMetaChips) ?? [];
		private set {
			if (SetProperty(() => ContextBannerMetaChips, value)) {
				RaisePropertyChanged(nameof(ContextBannerChipsVisibility));
				RaisePropertyChanged(nameof(NonStructuredBannerMetaVisibility));
			}
		}
	}

	public Visibility ContextBannerChipsVisibility =>
		(ArchiveStructuredMetaVisibility != Visibility.Visible && ContextBannerMetaChips.Count > 0)
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility NonStructuredBannerMetaVisibility =>
		(ArchiveStructuredMetaVisibility == Visibility.Visible || ContextBannerChipsVisibility == Visibility.Visible)
			? Visibility.Collapsed
			: Visibility.Visible;

	public string ArchiveCompressedSizeText {
		get => GetProperty(() => ArchiveCompressedSizeText) ?? string.Empty;
		private set => SetProperty(() => ArchiveCompressedSizeText, value);
	}

	public string ArchiveUncompressedSizeText {
		get => GetProperty(() => ArchiveUncompressedSizeText) ?? string.Empty;
		private set => SetProperty(() => ArchiveUncompressedSizeText, value);
	}

	public string ArchiveCompressionRatioText {
		get => GetProperty(() => ArchiveCompressionRatioText) ?? string.Empty;
		private set {
			if (SetProperty(() => ArchiveCompressionRatioText, value)) {
				RaisePropertyChanged(nameof(ArchiveRatioVisibility));
			}
		}
	}

	public Visibility ArchiveRatioVisibility =>
		string.IsNullOrEmpty(ArchiveCompressionRatioText) ? Visibility.Collapsed : Visibility.Visible;

	public string ArchiveFileCountText {
		get => GetProperty(() => ArchiveFileCountText) ?? "0";
		private set => SetProperty(() => ArchiveFileCountText, value);
	}

	public string ArchiveDirectoryCountText {
		get => GetProperty(() => ArchiveDirectoryCountText) ?? "0";
		private set => SetProperty(() => ArchiveDirectoryCountText, value);
	}

	public int ActiveSelectedCount => ActiveTab?.SelectionModel.SelectedCount ?? 0;

	public bool CanExtractCurrentArchive {
		get => GetProperty(() => CanExtractCurrentArchive);
		private set {
			if (SetProperty(() => CanExtractCurrentArchive, value)) {
				ExtractCurrentArchiveToSiblingCommand.RaiseCanExecuteChanged();
				ExtractCurrentArchiveToFolderCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public bool CanActOnRecycleBinBanner {
		get => GetProperty(() => CanActOnRecycleBinBanner);
		private set {
			if (SetProperty(() => CanActOnRecycleBinBanner, value)) {
				RestoreAllRecycleBinCommand.RaiseCanExecuteChanged();
				EmptyRecycleBinBannerCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public IDelegateCommand ExtractCurrentArchiveToSiblingCommand => field ??= new DelegateCommand(
		() => {
			if (CurrentLocation.IsArchiveLocation && CanExtractCurrentArchive) {
				_ = PromptAndExtractArchiveToSiblingAsync(CurrentLocation.Path);
			}
		},
		() => CurrentLocation.IsArchiveLocation && CanExtractCurrentArchive
	);

	public IDelegateCommand ExtractCurrentArchiveToFolderCommand => field ??= new DelegateCommand(
		() => {
			if (CurrentLocation.IsArchiveLocation && CanExtractCurrentArchive) {
				_ = ExtractSelectedArchiveEntriesAsync(explicitDestinationDirectory: null);
			}
		},
		() => CurrentLocation.IsArchiveLocation && CanExtractCurrentArchive
	);

	public IDelegateCommand ExitCurrentArchiveCommand => field ??= new DelegateCommand(
		ExitCurrentArchiveToHostDirectory,
		() => CurrentLocation.IsArchiveLocation
	);

	public IDelegateCommand RestoreAllRecycleBinCommand => field ??= new DelegateCommand(
		() => _ = RestoreAllRecycleBinItemsAsync(),
		() => ContextBannerKind == ExplorerContextBannerKind.RecycleBin && CanActOnRecycleBinBanner
	);

	public IDelegateCommand EmptyRecycleBinBannerCommand => field ??= new DelegateCommand(
		() => _ = EmptyRecycleBinWithConfirmAsync(),
		() => ContextBannerKind == ExplorerContextBannerKind.RecycleBin && CanActOnRecycleBinBanner
	);

	private static IReadOnlyList<BannerMetaChip> BuildSearchBannerMetaChips(
		ExplorerTabViewModel tab,
		string rootText,
		string queryDisplay
	) {
		List<BannerMetaChip> chips = new(6);
		if (!string.IsNullOrWhiteSpace(rootText)) {
			chips.Add(new BannerMetaChip(
				IconNameEnum.Folder_Regular,
				rootText,
				$"搜索范围：{rootText}",
				IsMonospace: true
			));
		}

		if (!string.IsNullOrWhiteSpace(tab.FilterOrSearchQuery) && tab.SearchFilterProfile.HasActiveFilters) {
			string desc = tab.SearchFilterProfile.DescribeCriteriaForDisplay();
			chips.Add(new BannerMetaChip(
				IconNameEnum.Filter_Regular,
				desc,
				$"附加条件：{desc}",
				IsAccent: true
			));
		}

		string rawBadge = tab.FilterOrSearchStatusBadge ?? string.Empty;
		if (!string.IsNullOrWhiteSpace(rawBadge)) {
			bool isMft = rawBadge.StartsWith("MFT 秒搜", StringComparison.Ordinal);
			bool isStopped = rawBadge.StartsWith("搜索已停止", StringComparison.Ordinal);
			string cleanBadge = StripRedundantSearchBadgePrefix(rawBadge);

			if (isStopped) {
				chips.Add(new BannerMetaChip(IconNameEnum.Dismiss_Regular, "已停止", "搜索已手动停止"));
			}

			string[] segs = cleanBadge.Split(" · ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
			foreach (string seg in segs) {
				if (seg.EndsWith("项条件", StringComparison.Ordinal)) {
					continue;
				}
				if (seg.EndsWith(" 项", StringComparison.Ordinal)) {
					string num = seg[..^2].Trim();
					chips.Add(new BannerMetaChip(IconNameEnum.TextBulletList_Regular, num, $"命中 {seg}", IsMonospace: true));
				} else if (seg.EndsWith(" 目录", StringComparison.Ordinal)) {
					string num = seg[..^3].Trim();
					chips.Add(new BannerMetaChip(IconNameEnum.FolderOpen_Regular, num, $"已扫描 {seg}", IsMonospace: true));
				} else if (seg.EndsWith(" ms", StringComparison.Ordinal) || seg.EndsWith(" s", StringComparison.Ordinal)) {
					chips.Add(new BannerMetaChip(IconNameEnum.Clock_Regular, seg, $"搜索耗时 {seg}", IsMonospace: true));
				} else if (seg == "已达上限") {
					chips.Add(new BannerMetaChip(IconNameEnum.Warning_Regular, seg, "已达单次结果展示上限", IsAccent: true));
				} else {
					chips.Add(new BannerMetaChip(IconNameEnum.Info_Regular, seg, seg));
				}
			}

			if (isMft) {
				chips.Add(new BannerMetaChip(IconNameEnum.Flash_Regular, "MFT", "NTFS MFT 秒级索引加速", IsAccent: true, IsMonospace: true));
			}
		} else if (!tab.IsSearchRunning && tab.Entries.Length == 0 && string.IsNullOrEmpty(queryDisplay)) {
			chips.Add(new BannerMetaChip(IconNameEnum.Search_Regular, "待输入条件", "请输入关键词或配置筛选条件后搜索"));
		}

		return chips;
	}

	private static IReadOnlyList<BannerMetaChip> BuildBranchBannerMetaChips(ExplorerTabViewModel tab) {
		List<BannerMetaChip> chips = new(6);

		if (tab.IsBranchScanning) {
			chips.Add(new BannerMetaChip(IconNameEnum.Search_Regular, "扫描中", "正在扫描子目录（按 Esc 停止）", IsAccent: true));
			chips.Add(new BannerMetaChip(IconNameEnum.TextBulletList_Regular, tab.BranchDiscoveredCount.ToString("N0"), $"已发现 {tab.BranchDiscoveredCount:N0} 项", IsMonospace: true));
			chips.Add(new BannerMetaChip(IconNameEnum.FolderOpen_Regular, tab.BranchScannedDirectoryCount.ToString("N0"), $"已扫描 {tab.BranchScannedDirectoryCount:N0} 个目录", IsMonospace: true));
			if (!string.IsNullOrEmpty(tab.BranchCurrentDirectoryText)) {
				chips.Add(new BannerMetaChip(IconNameEnum.Folder_Regular, tab.BranchCurrentDirectoryText, tab.BranchCurrentDirectoryText, IsMonospace: true));
			}
			return chips;
		}

		if (tab.IsBranchProcessing) {
			chips.Add(new BannerMetaChip(IconNameEnum.Clock_Regular, "整理排序中", "正在对扫描结果排序与分组", IsAccent: true));
			chips.Add(new BannerMetaChip(IconNameEnum.TextBulletList_Regular, tab.BranchDiscoveredCount.ToString("N0"), $"共 {tab.BranchDiscoveredCount:N0} 项", IsMonospace: true));
			return chips;
		}

		if (tab.BranchScanWasCancelled) {
			chips.Add(new BannerMetaChip(IconNameEnum.Dismiss_Regular, "已停止", "展开扫描已手动停止"));
		}

		chips.Add(new BannerMetaChip(IconNameEnum.TextBulletList_Regular, tab.BranchDiscoveredCount.ToString("N0"), $"共 {tab.BranchDiscoveredCount:N0} 项", IsMonospace: true));
		chips.Add(new BannerMetaChip(IconNameEnum.FolderOpen_Regular, tab.BranchScannedDirectoryCount.ToString("N0"), $"已展开 {tab.BranchScannedDirectoryCount:N0} 个目录", IsMonospace: true));

		if (!tab.BranchScanWasCancelled) {
			string dur = FileFormatHelper.FormatDurationMs(tab.BranchElapsedMilliseconds);
			chips.Add(new BannerMetaChip(IconNameEnum.Clock_Regular, dur, $"展开耗时 {dur}", IsMonospace: true));
			if (tab.BranchUsedMftFastPath) {
				chips.Add(new BannerMetaChip(IconNameEnum.Flash_Regular, "MFT", "NTFS MFT 秒级索引加速", IsAccent: true, IsMonospace: true));
			}
		}

		return chips;
	}

	private int recycleBannerQuerySequence;

	public void RefreshContextBanner() {
		ExplorerTabViewModel? tab = ActiveTab;
		if (tab is not null && (tab.IsDedicatedSearchTab || tab.IsShowingSearchResults)) {
			ContextBannerKind = ExplorerContextBannerKind.SearchResults;
			CanExtractCurrentArchive = false;
			CanActOnRecycleBinBanner = false;
			HasContextBannerEncryptedHint = false;
			HasArchiveDiskReadOnlyHint = false;
			HasStructuredArchiveBannerMeta = false;
			ContextBannerBadgeText = tab.IsDedicatedSearchTab ? "搜索标签页" : "递归搜索";

			string queryDisplay = !string.IsNullOrWhiteSpace(tab.FilterOrSearchQuery)
				? $"「{tab.FilterOrSearchQuery}」"
				: (tab.SearchFilterProfile.HasActiveFilters ? tab.SearchFilterProfile.DescribeCriteriaForDisplay() : string.Empty);
			ContextBannerTitleText = queryDisplay;

			string rootText = !string.IsNullOrWhiteSpace(tab.SearchRootPath)
				? tab.SearchRootPath
				: tab.CurrentLocation.AddressText;
			List<string> metaSegments = [$"范围: {rootText}"];
			if (!string.IsNullOrWhiteSpace(tab.FilterOrSearchQuery) && tab.SearchFilterProfile.HasActiveFilters) {
				metaSegments.Add(tab.SearchFilterProfile.DescribeCriteriaForDisplay());
			}
			if (!string.IsNullOrWhiteSpace(tab.FilterOrSearchStatusBadge)) {
				string cleanBadge = StripRedundantSearchBadgePrefix(tab.FilterOrSearchStatusBadge);
				if (!string.IsNullOrWhiteSpace(cleanBadge)) {
					metaSegments.Add(cleanBadge);
				}
			} else if (!tab.IsSearchRunning && tab.Entries.Length == 0 && string.IsNullOrEmpty(queryDisplay)) {
				metaSegments.Add("待输入搜索条件");
			}

			ContextBannerMetaText = string.Join("，", metaSegments);
			ContextBannerMetaChips = BuildSearchBannerMetaChips(tab, rootText, queryDisplay);
			ContextBannerTooltip = string.IsNullOrEmpty(queryDisplay)
				? $"搜索范围：{rootText}"
				: $"搜索 {queryDisplay}（范围：{rootText}）";
			RaiseSearchWorkbenchProperties();
			return;
		}

		if (tab is not null && tab.IsBranchViewActive) {
			ContextBannerKind = ExplorerContextBannerKind.BranchView;
			CanExtractCurrentArchive = false;
			CanActOnRecycleBinBanner = false;
			HasContextBannerEncryptedHint = false;
			HasArchiveDiskReadOnlyHint = false;
			HasStructuredArchiveBannerMeta = false;
			ContextBannerBadgeText = "展开视图";
			ContextBannerTitleText = tab.CurrentLocation.DisplayName;
			if (tab.IsBranchScanning) {
				string dirHint = string.IsNullOrEmpty(tab.BranchCurrentDirectoryText)
					? string.Empty
					: $"，{tab.BranchCurrentDirectoryText}";
				ContextBannerMetaText = $"正在扫描，已发现 {tab.BranchDiscoveredCount:N0} 项 / {tab.BranchScannedDirectoryCount:N0} 个目录{dirHint}（Esc 停止）";
			} else if (tab.IsBranchProcessing) {
				if (tab.Entries.Length > 0 && tab.Entries.Length < tab.BranchDiscoveredCount) {
					ContextBannerMetaText = $"正在整理 {tab.BranchDiscoveredCount:N0} 项排序与分组（当前预览前 {tab.Entries.Length:N0} 项）...";
				} else {
					ContextBannerMetaText = $"正在整理 {tab.BranchDiscoveredCount:N0} 项排序与分组...";
				}
			} else if (tab.BranchScanWasCancelled) {
				ContextBannerMetaText = $"已停止，共 {tab.BranchDiscoveredCount:N0} 项 / {tab.BranchScannedDirectoryCount:N0} 个目录";
			} else {
				string mftTag = tab.BranchUsedMftFastPath ? " (MFT)" : string.Empty;
				ContextBannerMetaText = $"共 {tab.BranchDiscoveredCount:N0} 项 / {tab.BranchScannedDirectoryCount:N0} 个目录，耗时 {FileFormatHelper.FormatDurationMs(tab.BranchElapsedMilliseconds)}{mftTag}";
			}
			ContextBannerMetaChips = BuildBranchBannerMetaChips(tab);
			ContextBannerTooltip = $"展开视图：{tab.CurrentLocation.AddressText}";
			return;
		}

		ContextBannerMetaChips = [];

		ExplorerLocation loc = CurrentLocation;
		if (loc.IsArchiveLocation) {
			ContextBannerKind = ExplorerContextBannerKind.Archive;
			CanActOnRecycleBinBanner = false;

			if (ArchiveFileSystemProvider.Instance.TryGetArchiveBannerInfo(loc.Path, out ArchiveBannerInfo? info) && info is not null) {
				CanExtractCurrentArchive = true;
				ContextBannerBadgeText = info.FormatLabel;
				ContextBannerTitleText = info.ArchiveFileName;
				HasContextBannerEncryptedHint = info.HasEncryptedEntries;
				HasArchiveDiskReadOnlyHint = info.IsReadOnlyFile;
				ArchiveCompressedSizeText = FileFormatHelper.FormatSize(info.CompressedBytes);
				ArchiveUncompressedSizeText = FileFormatHelper.FormatSize(info.UncompressedBytes);
				ArchiveCompressionRatioText = ArchiveFileSystemProvider.FormatCompressionRatioText(info.CompressedBytes, info.UncompressedBytes);
				ArchiveFileCountText = info.FileCount.ToString("N0");
				ArchiveDirectoryCountText = info.DirectoryCount.ToString("N0");
				HasStructuredArchiveBannerMeta = true;

				string ratioInline = string.IsNullOrEmpty(ArchiveCompressionRatioText)
					? string.Empty
					: $" ({ArchiveCompressionRatioText})";
				string encSuffix = info.HasEncryptedEntries ? "（含加密项）" : string.Empty;
				ContextBannerMetaText = $"{ArchiveUncompressedSizeText} → {ArchiveCompressedSizeText}{ratioInline}，{info.FileCount:N0} 个文件 / {info.DirectoryCount:N0} 个文件夹{encSuffix}";
				ContextBannerTooltip = string.IsNullOrEmpty(loc.Query)
					? $"正在浏览压缩归档：{info.ArchiveLocalPath}"
					: $"正在浏览压缩归档：{info.ArchiveLocalPath}（内部目录：{loc.Query}）";
			} else {
				CanExtractCurrentArchive = false;
				string fileName = Path.GetFileName(loc.Path);
				string fmt = ArchiveFileSystemProvider.GetArchiveFormatLabel(fileName);
				ContextBannerBadgeText = fmt;
				ContextBannerTitleText = string.IsNullOrEmpty(fileName) ? loc.Path : fileName;
				HasContextBannerEncryptedHint = false;
				HasArchiveDiskReadOnlyHint = false;
				HasStructuredArchiveBannerMeta = false;
				ArchiveCompressionRatioText = string.Empty;
				bool loadFailed = ActiveTab is not null && ActiveTab.HasLoadedOnce && ActiveTab.IsErrorState;
				ContextBannerMetaText = loadFailed ? "无法读取归档信息" : "正在读取归档信息...";
				ContextBannerTooltip = $"正在浏览压缩归档：{loc.Path}";
			}
			return;
		}

		if (loc.Kind == LocationKind.RecycleBin) {
			ContextBannerKind = ExplorerContextBannerKind.RecycleBin;
			CanExtractCurrentArchive = false;
			ContextBannerBadgeText = "回收站";
			ContextBannerTitleText = string.Empty;
			HasContextBannerEncryptedHint = false;
			HasArchiveDiskReadOnlyHint = false;
			HasStructuredArchiveBannerMeta = false;
			ContextBannerTooltip = "回收站";

			if (ActiveTab is null || !ActiveTab.HasLoadedOnce) {
				CanActOnRecycleBinBanner = false;
				ContextBannerMetaText = "正在读取回收站...";
				return;
			}

			int itemCount = ActiveTab.UnfilteredEntries.Length;
			long listedBytes = 0L;
			foreach (FileEntry entry in ActiveTab.UnfilteredEntries) {
				if (entry.SizeBytes > 0L) {
					listedBytes += entry.SizeBytes;
				}
			}

			CanActOnRecycleBinBanner = itemCount > 0;
			ContextBannerMetaText = itemCount == 0
				? "回收站当前为空"
				: $"共 {itemCount:N0} 项，占用 {FileFormatHelper.FormatSize(listedBytes)}";

			if (itemCount > 0) {
				int seq = Interlocked.Increment(ref recycleBannerQuerySequence);
				_ = Task.Run(() => {
					RecycleBinSummary summary = RecycleBinService.Instance.QuerySummary();
					if (summary.TotalBytes > listedBytes) {
						long bestBytes = summary.TotalBytes;
						int bestCount = summary.ItemCount > itemCount ? (int)Math.Min(summary.ItemCount, int.MaxValue) : itemCount;
						System.Windows.Threading.Dispatcher? uiDispatcher = Application.Current?.Dispatcher;
						if (uiDispatcher is not null) {
							_ = uiDispatcher.BeginInvoke(() => {
								if (!isDisposed
									&& seq == Volatile.Read(ref recycleBannerQuerySequence)
									&& CurrentLocation.Kind == LocationKind.RecycleBin
									&& ActiveTab?.HasLoadedOnce == true) {
									ContextBannerMetaText = $"共 {bestCount:N0} 项，占用 {FileFormatHelper.FormatSize(bestBytes)}";
								}
							});
						}
					}
				});
			}
			return;
		}

		ContextBannerKind = ExplorerContextBannerKind.None;
		CanExtractCurrentArchive = false;
		CanActOnRecycleBinBanner = false;
		HasContextBannerEncryptedHint = false;
		HasArchiveDiskReadOnlyHint = false;
		HasStructuredArchiveBannerMeta = false;
		ContextBannerBadgeText = string.Empty;
		ContextBannerTitleText = string.Empty;
		ContextBannerMetaText = string.Empty;
		ContextBannerTooltip = string.Empty;
	}

	public ObservableCollection<ExplorerTabViewModel> Tabs { get; } = [];

	public ExplorerTabViewModel? ActiveTab { get; private set; }

	private static readonly string CachedFullVersionLabel = ResolveFullVersionForTitle();

	private static string ResolveFullVersionForTitle() {
		try {
			AppManagerEx? mgr = AppManagerEx.Instance;
			string? raw = mgr?.FullProductString;
			if (!string.IsNullOrWhiteSpace(raw)) {
				int plus = raw.IndexOf('+');
				return plus > 0 ? raw[..plus] : raw;
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		System.Reflection.Assembly asm = typeof(MainWindowViewModel).Assembly;
		string? infoVer = System.Reflection.CustomAttributeExtensions
			.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(asm)?.InformationalVersion;
		if (!string.IsNullOrWhiteSpace(infoVer)) {
			int plus = infoVer.IndexOf('+');
			return plus > 0 ? infoVer[..plus] : infoVer;
		}

		return asm.GetName().Version?.ToString() ?? "0.0.1";
	}

	public string TitleName {
		get {
			string prefix = string.IsNullOrWhiteSpace(CurrentTabTitle)
				? AppConfig.AppDisplayName
				: $"{CurrentTabTitle} - {AppConfig.AppDisplayName}";
			return PluginManagerService.Instance.IsSafeMode
				? $"{prefix} - {CachedFullVersionLabel} [安全模式]"
				: $"{prefix} - {CachedFullVersionLabel}";
		}
	}

	public bool IsRunningAsAdministrator { get; } = RW.Common.WPF.Helpers.SystemHelper.TryGetIsAdministrator == true;

	public bool HasThumbnailPreGenProgress {
		get => GetProperty(() => HasThumbnailPreGenProgress);
		private set => SetProperty(() => HasThumbnailPreGenProgress, value);
	}

	public string ThumbnailPreGenStatusText {
		get => GetProperty(() => ThumbnailPreGenStatusText) ?? string.Empty;
		private set => SetProperty(() => ThumbnailPreGenStatusText, value);
	}

}
