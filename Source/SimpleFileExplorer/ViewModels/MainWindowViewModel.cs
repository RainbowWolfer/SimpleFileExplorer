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

internal enum PathCopyFormat : byte {
	FullPath = 0,
	ForwardSlashFullPath = 1,
	NameOnly = 2,
	StemWithoutExtension = 3,
	ParentDirectory = 4,
}

public enum ExplorerContextBannerKind : byte {
	None = 0,
	Archive = 1,
	RecycleBin = 2,
	BranchView = 3,
	SearchResults = 4,
}

public sealed record SearchWorkbenchChoiceItem<T>(T Value, string Label);

public sealed record BannerMetaChip(
	IconNameEnum Icon,
	string Text,
	string Tooltip,
	bool IsAccent = false,
	bool IsMonospace = false
);

internal class MainWindowViewModel : ViewModelBaseEx, IDisposable {
	private static readonly int[] EvenFontSizeLadder = [12, 14, 16, 18, 20, 24];

	private const int MaxClosedTabSnapshots = 32;

	private readonly FileSelectionModel fallbackSelectionModel = new();
	private readonly List<ClosedTabSnapshot> closedTabsStack = [];
	private readonly ActiveDirectoryWatchController directoryWatcher;
	private readonly IFolderSelectionMemoryService selectionMemory;
	private readonly bool autoPersistSession;
	private Guid? previousActiveTabId;
	private DirectoryChangeBatch? deferredWatchBatch;
	private bool suppressSessionAutoSave;
	private bool suppressColumnMutationTracking;
	private bool suppressWorkspaceSync;
	private volatile CompiledCustomHideFilter compiledCustomHideFilter = CompiledCustomHideFilter.Empty;
	private bool isDisposed;

	public IDialogServiceEx SettingsDialog => GetService<IDialogServiceEx>(nameof(SettingsDialog));

	public IDialogServiceEx FileLockDialog => GetService<IDialogServiceEx>(nameof(FileLockDialog));

	public IDialogServiceEx BatchRenameDialog => GetService<IDialogServiceEx>(nameof(BatchRenameDialog));

	public IDialogServiceEx TextPromptDialog => GetService<IDialogServiceEx>(nameof(TextPromptDialog));

	public IDialogServiceEx SelectByRuleDialog => GetService<IDialogServiceEx>(nameof(SelectByRuleDialog));

	public IDialogServiceEx QuickToolEditDialog => GetService<IDialogServiceEx>(nameof(QuickToolEditDialog));

	public IDialogServiceEx StorageAnalysisDialog => GetService<IDialogServiceEx>(nameof(StorageAnalysisDialog));

	public IDialogServiceEx FolderViewRuleDialog => GetService<IDialogServiceEx>(nameof(FolderViewRuleDialog));

	public IDialogServiceEx DragDropConfirmDialog => GetService<IDialogServiceEx>(nameof(DragDropConfirmDialog));

	public IDialogServiceEx ArchiveExtractConfirmDialog => GetService<IDialogServiceEx>(nameof(ArchiveExtractConfirmDialog));

	public IDialogServiceEx ZipCompressDialog => GetService<IDialogServiceEx>(nameof(ZipCompressDialog));

	public IDialogServiceEx FileCompareDialog => GetService<IDialogServiceEx>(nameof(FileCompareDialog));

	private readonly FolderTreeController sharedTreeController = new();

	public FolderTreeController TreeController =>
		IsIndependentTreePerTab && ActiveTab is not null
			? ActiveTab.TreeController
			: sharedTreeController;

	public bool IsIndependentTreePerTab => AppSettingsService.Instance.Model.IndependentTreePerTab;

	private FolderTreeController? GetDriveDonorController() {
		if (sharedTreeController.ThisPcRoot.ChildrenLoaded) {
			return sharedTreeController;
		}
		foreach (ExplorerTabViewModel tab in Tabs) {
			if (tab.TreeController.ThisPcRoot.ChildrenLoaded) {
				return tab.TreeController;
			}
		}
		return null;
	}

	private async Task RefreshDirectoryNodeAcrossLoadedTreesAsync(string localDirectoryPath) {
		await sharedTreeController.RefreshDirectoryNodeIfLoadedAsync(localDirectoryPath);
		foreach (ExplorerTabViewModel tab in Tabs) {
			if (tab.TreeController.ThisPcRoot.ChildrenLoaded) {
				await tab.TreeController.RefreshDirectoryNodeIfLoadedAsync(localDirectoryPath);
			}
		}
	}

	private void RefreshDrivesAcrossLoadedTrees() {
		if (!IsIndependentTreePerTab || sharedTreeController.ThisPcRoot.ChildrenLoaded) {
			_ = sharedTreeController.RefreshDrivesAndExpandedAsync();
		}
		foreach (ExplorerTabViewModel tab in Tabs) {
			if (tab.TreeController.ThisPcRoot.ChildrenLoaded) {
				_ = tab.TreeController.RefreshDrivesAndExpandedAsync();
			}
		}
	}

	private void RefreshRecycleBinBadgeAcrossTrees() => _ = RefreshRecycleBinBadgeAcrossTreesCoreAsync();

	private async Task RefreshRecycleBinBadgeAcrossTreesCoreAsync() {
		await sharedTreeController.RefreshRecycleBinBadgeAsync();
		RW.Icons.IconNameEnum latestIcon = sharedTreeController.RecycleBinRoot.Icon;
		foreach (ExplorerTabViewModel tab in Tabs) {
			if (tab.TreeController.RecycleBinRoot.Icon != latestIcon) {
				tab.TreeController.RecycleBinRoot.Icon = latestIcon;
				tab.TreeController.RebuildVisibleNodes();
			}
		}
	}

	public DetailsColumnLayout ColumnLayout { get; } = new();

	public FilePreviewPaneViewModel PreviewPane { get; } = new();

	public event Action<bool>? PreviewPaneOpenStateChanged;

	public event Action? PreviewPaneLayoutChanged;

	public event Action? QuickLookToggleRequested;

	public event Action<FileEntry?, int, int>? QuickLookSelectionSynced;

	public event Action<IReadOnlyList<string>>? PreviewHandlesReleaseRequested;

	public void ReportStatusMessage(string message) {
		if (!string.IsNullOrWhiteSpace(message)) {
			StatusMetricsText = message;
		}
	}

	public void RequestQuickLookToggle() => QuickLookToggleRequested?.Invoke();

	public bool TryResolveQuickLookTarget(out FileEntry entry, out int index, out int totalCount) {
		entry = default;
		index = -1;
		totalCount = 0;
		if (ActiveTab is null || ActiveTab.Entries.Length == 0 || ActiveTab.SelectionModel.SelectedCount == 0) {
			return false;
		}

		totalCount = ActiveTab.Entries.Length;
		int focused = ActiveTab.SelectionModel.FocusedIndex;
		if ((uint)focused < (uint)totalCount && ActiveTab.SelectionModel.IsSelected(focused)) {
			entry = ActiveTab.Entries[focused];
			index = focused;
			return entry.Kind != FileEntryKind.Drive;
		}

		for (int i = 0; i < totalCount; i++) {
			if (ActiveTab.SelectionModel.IsSelected(i)) {
				entry = ActiveTab.Entries[i];
				index = i;
				return entry.Kind != FileEntryKind.Drive;
			}
		}

		return false;
	}

	public bool StepActiveTabSelectionByDelta(int delta) {
		if (ActiveTab is null || ActiveTab.Entries.Length == 0 || delta == 0) {
			return false;
		}

		int count = ActiveTab.Entries.Length;
		int current = ActiveTab.SelectionModel.FocusedIndex;
		if ((uint)current >= (uint)count) {
			current = delta > 0 ? -1 : count;
		}

		int target = Math.Clamp(current + delta, 0, count - 1);
		if (target == current) {
			return false;
		}

		ActiveTab.SelectionModel.SelectSingle(target);
		ScrollRowIntoViewRequested?.Invoke(target);
		SyncFocusedEntryToPreviewPane();
		return true;
	}

	public event Action<ExplorerViewMode>? ActiveViewModeChanged;

	public event Action? WorkspaceSurfaceSynced;

	public event Action? TreeFocusRequested;

	public string LocateInTreeTooltip {
		get {
			string keys = KeyboardShortcutService.Instance.GetCombinedDisplayText(ShortcutActionIds.NavLocateInTree);
			return string.IsNullOrEmpty(keys) ? "在目录树中定位" : $"在目录树中定位 ({keys})";
		}
	}

	public string RecentLocationsTooltip {
		get {
			string keys = KeyboardShortcutService.Instance.GetCombinedDisplayText(ShortcutActionIds.NavRecentLocations);
			return string.IsNullOrEmpty(keys) ? "最近访问目录" : $"最近访问目录 ({keys})";
		}
	}

	public event Action? RecentLocationsPopupRequested;

	public event Action<Controls.UndoToastNotification>? UndoToastRequested;

	private void PublishUndoToast(
		string message,
		IconNameEnum icon,
		Func<Task>? undoAsync,
		string undoButtonText = "撤销",
		int durationMs = 7000
	) {
		if (string.IsNullOrWhiteSpace(message)) {
			return;
		}
		UndoToastRequested?.Invoke(new Controls.UndoToastNotification(
			Message: message,
			Icon: icon,
			UndoAsync: undoAsync,
			UndoButtonText: undoButtonText,
			DurationMs: durationMs
		));
	}

	private void PublishFileOperationUndoToast(string message, IconNameEnum icon) {
		if (!FileOperationService.Instance.CanUndo) {
			return;
		}
		string? expectedDesc = FileOperationService.Instance.NextUndoDescription;
		int expectedDepth = FileOperationService.Instance.GetUndoHistoryDescriptions(64).Count;
		PublishUndoToast(
			message,
			icon,
			async () => {
				if (FileOperationService.Instance.CanUndo
					&& FileOperationService.Instance.GetUndoHistoryDescriptions(64).Count == expectedDepth
					&& string.Equals(FileOperationService.Instance.NextUndoDescription, expectedDesc, StringComparison.Ordinal)) {
					await UndoLastFileOperationAsync();
				}
			}
		);
	}

	public async Task PromptAndClearRecentVisitedLocationsWithUndoAsync() {
		int count = RecentVisitedLocationsService.Instance.Count;
		if (count <= 0) {
			return;
		}

		await Task.Yield();
		if (!MessageBoxService.ShowYesNoWarning($"确定要清除全部 {count:N0} 条最近访问记录吗？\n\n将同时清空目录树中的最近访问标记。")) {
			return;
		}

		ClearRecentVisitedLocationsWithUndo();
	}

	public void ClearRecentVisitedLocationsWithUndo() {
		IReadOnlyList<RecentVisitedLocationEntry> snapshot = RecentVisitedLocationsService.Instance.GetSnapshot();
		if (snapshot.Count == 0) {
			return;
		}

		RecentVisitedLocationsService.Instance.ClearAll();
		StatusMetricsText = $"已清除 {snapshot.Count} 条最近访问标记";
		PublishUndoToast(
			$"已清除 {snapshot.Count} 条最近访问标记",
			IconNameEnum.History_Regular,
			() => {
				RecentVisitedLocationsService.Instance.RestoreSnapshot(snapshot);
				StatusMetricsText = $"已恢复 {snapshot.Count} 条最近访问标记";
				return Task.CompletedTask;
			}
		);
	}

	public void PruneMissingRecentVisitedLocationsWithUndo() {
		int removed = RecentVisitedLocationsService.Instance.PruneMissingDirectories(out List<RecentVisitedLocationEntry> removedItems);
		if (removed <= 0) {
			StatusMetricsText = "所有最近访问目录均有效，无需清理";
			return;
		}

		StatusMetricsText = $"已清理 {removed} 条失效目录记录";
		PublishUndoToast(
			$"已清理 {removed} 条失效目录记录",
			IconNameEnum.History_Regular,
			() => {
				RecentVisitedLocationsService.Instance.RestoreSnapshot(removedItems);
				StatusMetricsText = $"已恢复 {removed} 条目录记录";
				return Task.CompletedTask;
			}
		);
	}

	public void PruneMissingRecentOpenedFilesWithUndo() {
		int removed = RecentOpenedFilesService.Instance.PruneMissingFiles(out List<RecentOpenedFileEntry> removedItems);
		if (removed <= 0) {
			StatusMetricsText = "所有最近打开文件均有效，无需清理";
			return;
		}

		StatusMetricsText = $"已清理 {removed} 条失效文件记录";
		PublishUndoToast(
			$"已清理 {removed} 条失效文件记录",
			IconNameEnum.History_Regular,
			() => {
				RecentOpenedFilesService.Instance.RestoreSnapshot(removedItems);
				StatusMetricsText = $"已恢复 {removed} 条文件记录";
				return Task.CompletedTask;
			}
		);
	}

	public async Task PromptAndClearRecentOpenedFilesWithUndoAsync() {
		int count = RecentOpenedFilesService.Instance.Count;
		if (count <= 0) {
			return;
		}

		await Task.Yield();
		if (!MessageBoxService.ShowYesNoWarning($"确定要清除全部 {count:N0} 条最近打开文件记录吗？")) {
			return;
		}

		IReadOnlyList<RecentOpenedFileEntry> snapshot = RecentOpenedFilesService.Instance.GetSnapshot();
		if (snapshot.Count == 0) {
			return;
		}

		RecentOpenedFilesService.Instance.ClearAll();
		StatusMetricsText = $"已清除 {snapshot.Count} 条最近打开文件记录";
		PublishUndoToast(
			$"已清除 {snapshot.Count} 条最近打开文件记录",
			IconNameEnum.History_Regular,
			() => {
				RecentOpenedFilesService.Instance.RestoreSnapshot(snapshot);
				StatusMetricsText = $"已恢复 {snapshot.Count} 条最近打开文件记录";
				return Task.CompletedTask;
			}
		);
	}

	public void NavigateToFileLocationAndSelect(string filePath, bool inNewTab) {
		if (string.IsNullOrWhiteSpace(filePath)) {
			return;
		}
		string normalized = ExplorerLocation.NormalizeLocalPath(filePath);
		string? parentDir = Path.GetDirectoryName(normalized);
		if (string.IsNullOrEmpty(parentDir)) {
			return;
		}

		ExplorerLocation loc = ExplorerLocation.FromLocalPath(parentDir);
		if (inNewTab) {
			_ = OpenNewTab(loc, activate: true, selectChildFullPath: normalized);
			return;
		}
		_ = NavigateActiveTabAsync(loc, recordHistory: true, selectChildFullPath: normalized, syncTree: true);
	}

	public void OpenConfigDirectory(bool openInNewTab = true) {
		string dir = FolderConfig.LocalAppFolder;
		ExplorerLocation loc = ExplorerLocation.FromLocalPath(dir);
		if (openInNewTab) {
			_ = OpenNewTab(loc, activate: true);
		} else {
			_ = NavigateActiveTabAsync(loc, recordHistory: true, syncTree: true);
		}
	}

	private void RestoreClosedTabsBatch(int count) {
		int toRestore = Math.Min(count, closedTabsStack.Count);
		for (int i = 0; i < toRestore; i++) {
			_ = RestoreLastClosedTab();
		}
	}

	public void RequestOpenRecentLocationsPopup() => RecentLocationsPopupRequested?.Invoke();

	public IDelegateCommand LocateInTreeCommand => field ??= new DelegateCommand(() => {
		_ = LocateSelectedOrCurrentInTreeAsync();
	});

	public ExplorerViewMode CurrentViewMode {
		get => GetProperty(() => CurrentViewMode);
		private set {
			if (SetProperty(() => CurrentViewMode, value)) {
				RaisePropertyChanged(nameof(IsThumbnailsView));
				RaisePropertyChanged(nameof(IsWaterfallView));
				RaisePropertyChanged(nameof(IsThisPcSpecialView));
				RaisePropertyChanged(nameof(DetailsViewVisibility));
				RaisePropertyChanged(nameof(ThumbnailsViewVisibility));
				RaisePropertyChanged(nameof(WaterfallViewVisibility));
				RaisePropertyChanged(nameof(ThisPcViewVisibility));
				RaisePropertyChanged(nameof(ViewModeButtonIcon));
				RaisePropertyChanged(nameof(ViewModeToggleTooltip));
				RaisePropertyChanged(nameof(IsDetailsBranchTreeIndentEnabled));
				RaisePropertyChanged(nameof(ViewSizeStatusText));
				RaisePropertyChanged(nameof(ViewSizeStatusIcon));
				RaisePropertyChanged(nameof(ViewSizeStatusShortText));
			}
		}
	}

	public bool IsThumbnailsView => CurrentViewMode == ExplorerViewMode.Thumbnails;

	public bool IsWaterfallView => CurrentViewMode == ExplorerViewMode.Waterfall;

	public bool IsThisPcSpecialView =>
		CurrentViewMode is ExplorerViewMode.ThisPcContentBars or ExplorerViewMode.ThisPcTiles;

	public Visibility DetailsViewVisibility => ActiveTab?.IsGitWorkbenchTab != true && ActiveTab?.IsPluginWorkbenchTab != true && CurrentViewMode == ExplorerViewMode.Details ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ThumbnailsViewVisibility => ActiveTab?.IsGitWorkbenchTab != true && ActiveTab?.IsPluginWorkbenchTab != true && CurrentViewMode == ExplorerViewMode.Thumbnails ? Visibility.Visible : Visibility.Collapsed;

	public Visibility WaterfallViewVisibility => ActiveTab?.IsGitWorkbenchTab != true && ActiveTab?.IsPluginWorkbenchTab != true && CurrentViewMode == ExplorerViewMode.Waterfall ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ThisPcViewVisibility => ActiveTab?.IsGitWorkbenchTab != true && ActiveTab?.IsPluginWorkbenchTab != true && IsThisPcSpecialView ? Visibility.Visible : Visibility.Collapsed;

	public GitWorkbenchViewModel? ActiveGitWorkbench => ActiveTab?.IsGitWorkbenchTab == true ? ActiveTab.GitWorkbench : null;

	public Visibility GitWorkbenchVisibility => ActiveTab?.IsGitWorkbenchTab == true ? Visibility.Visible : Visibility.Collapsed;

	public UIElement? ActivePluginTabContent => ActiveTab?.IsPluginWorkbenchTab == true ? ActiveTab.PluginTabContent : null;

	public bool IsFullCanvasWorkbenchTab => ActiveTab?.IsGitWorkbenchTab == true || ActiveTab?.IsPluginWorkbenchTab == true;

	public Visibility PluginTabVisibility => ActiveTab?.IsPluginWorkbenchTab == true ? Visibility.Visible : Visibility.Collapsed;

	private void RaiseGitWorkbenchVisibilityProperties() {
		RaisePropertyChanged(nameof(ActiveGitWorkbench));
		RaisePropertyChanged(nameof(GitWorkbenchVisibility));
		RaisePropertyChanged(nameof(ActivePluginTabContent));
		RaisePropertyChanged(nameof(PluginTabVisibility));
		RaisePropertyChanged(nameof(IsFullCanvasWorkbenchTab));
		RaisePropertyChanged(nameof(DetailsViewVisibility));
		RaisePropertyChanged(nameof(ThumbnailsViewVisibility));
		RaisePropertyChanged(nameof(WaterfallViewVisibility));
		RaisePropertyChanged(nameof(ThisPcViewVisibility));
		RaisePropertyChanged(nameof(EmptyOverlayVisibility));
		PreviewPaneLayoutChanged?.Invoke();
	}

	public IconNameEnum ViewModeButtonIcon => CurrentViewMode switch {
		ExplorerViewMode.Thumbnails => IconNameEnum.Grid_Regular,
		ExplorerViewMode.Waterfall => IconNameEnum.Board_Regular,
		ExplorerViewMode.ThisPcContentBars => IconNameEnum.HardDrive_Regular,
		ExplorerViewMode.ThisPcTiles => IconNameEnum.Apps_Regular,
		_ => IconNameEnum.AppsListDetail_Regular,
	};

	public bool HasMatchedFolderViewRule => !string.IsNullOrEmpty(ActiveTab?.MatchedFolderViewRuleId);

	public bool MatchedRuleIncludeSubfolders => FindMatchedFolderViewRule()?.IncludeSubfolders == true;

	public bool MatchedRuleAutoSaveChanges => FindMatchedFolderViewRule()?.AutoSaveChanges == true;

	public bool CanRevertOrRemoveFolderView =>
		ActiveTab is not null && (ActiveTab.HasAdHocViewTweaks || !string.IsNullOrEmpty(ActiveTab.MatchedFolderViewRuleId));

	public WaterfallOrientation CurrentWaterfallOrientation {
		get => GetProperty(() => CurrentWaterfallOrientation);
		private set {
			if (SetProperty(() => CurrentWaterfallOrientation, value)) {
				RaisePropertyChanged(nameof(ViewSizeStatusText));
				RaisePropertyChanged(nameof(ViewModeToggleTooltip));
			}
		}
	}

	public WaterfallLabelMode CurrentWaterfallLabelMode {
		get => GetProperty(() => CurrentWaterfallLabelMode);
		private set => SetProperty(() => CurrentWaterfallLabelMode, value);
	}

	public ThumbnailStretchMode CurrentThumbnailStretchMode {
		get => GetProperty(() => CurrentThumbnailStretchMode);
		private set => SetProperty(() => CurrentThumbnailStretchMode, value);
	}

	public string ActiveFolderViewRuleStatusText {
		get {
			if (ActiveTab is null) {
				return "默认视图";
			}
			if (!string.IsNullOrEmpty(ActiveTab.MatchedFolderViewRuleTitle)) {
				return $"当前命中规则: {ActiveTab.MatchedFolderViewRuleTitle}";
			}
			return ActiveTab.CurrentLocation.Kind == LocationKind.ThisPc
				? "当前使用: 此电脑默认视图"
				: "当前使用: 全局默认文件夹视图";
		}
	}

	public string ViewModeToggleTooltip {
		get {
			string modeName = CurrentViewMode switch {
				ExplorerViewMode.Thumbnails => $"缩略图 ({ThumbnailSizePresetModel.FormatDimensions(ThumbnailCardSize, ThumbnailCardHeight)})",
				ExplorerViewMode.Waterfall => CurrentWaterfallOrientation == WaterfallOrientation.Vertical
					? $"纵向瀑布流 ({WaterfallBaseSize} px)"
					: $"横向瀑布流 ({WaterfallBaseSize} px)",
				ExplorerViewMode.ThisPcContentBars => "横向宽容量条",
				ExplorerViewMode.ThisPcTiles => "多列磁贴",
				_ => "详细信息",
			};
			string grpPart = GroupOptions.IsGrouped
				? $"，按{FileGroupOptions.GetDisplayLabel(GroupOptions.GroupBy, CurrentLocation.Kind == LocationKind.ThisPc)}分组"
				: string.Empty;
			string rulePart = HasMatchedFolderViewRule
				? $"（{ActiveTab?.MatchedFolderViewRuleTitle}）"
				: string.Empty;
			return $"{modeName}{grpPart}{rulePart}";
		}
	}

	public int ThumbnailCardSize {
		get => GetProperty(() => ThumbnailCardSize);
		private set {
			if (SetProperty(() => ThumbnailCardSize, value)) {
				RaisePropertyChanged(nameof(ViewSizeStatusText));
				RaisePropertyChanged(nameof(ViewSizeStatusIcon));
				RaisePropertyChanged(nameof(ViewSizeStatusShortText));
				RaisePropertyChanged(nameof(ViewModeToggleTooltip));
			}
		}
	}

	public int ThumbnailCardHeight {
		get => GetProperty(() => ThumbnailCardHeight);
		private set {
			if (SetProperty(() => ThumbnailCardHeight, value)) {
				RaisePropertyChanged(nameof(ViewSizeStatusText));
				RaisePropertyChanged(nameof(ViewSizeStatusIcon));
				RaisePropertyChanged(nameof(ViewSizeStatusShortText));
				RaisePropertyChanged(nameof(ViewModeToggleTooltip));
			}
		}
	}

	public int WaterfallBaseSize {
		get => GetProperty(() => WaterfallBaseSize);
		private set {
			if (SetProperty(() => WaterfallBaseSize, value)) {
				RaisePropertyChanged(nameof(ViewSizeStatusText));
				RaisePropertyChanged(nameof(ViewSizeStatusIcon));
				RaisePropertyChanged(nameof(ViewSizeStatusShortText));
				RaisePropertyChanged(nameof(ViewModeToggleTooltip));
			}
		}
	}

	public string ViewSizeStatusText => CurrentViewMode switch {
		ExplorerViewMode.Thumbnails => $"缩略图: {ThumbnailSizePresetModel.FormatDimensionsCompact(ThumbnailCardSize, ThumbnailCardHeight)}px",
		ExplorerViewMode.Waterfall => CurrentWaterfallOrientation == WaterfallOrientation.Vertical
			? $"纵向瀑布: {WaterfallBaseSize}px"
			: $"横向瀑布: {WaterfallBaseSize}px",
		ExplorerViewMode.ThisPcContentBars => "视图: 宽容量条",
		ExplorerViewMode.ThisPcTiles => "视图: 磁贴",
		_ => $"字号: {ListFontSize}px",
	};

	public IconNameEnum ViewSizeStatusIcon => CurrentViewMode switch {
		ExplorerViewMode.Thumbnails => IconNameEnum.Grid_Regular,
		ExplorerViewMode.Waterfall => IconNameEnum.Board_Regular,
		ExplorerViewMode.ThisPcContentBars => IconNameEnum.HardDrive_Regular,
		ExplorerViewMode.ThisPcTiles => IconNameEnum.Apps_Regular,
		_ => IconNameEnum.TextFontSize_Regular,
	};

	public string ViewSizeStatusShortText => CurrentViewMode switch {
		ExplorerViewMode.Thumbnails => ThumbnailSizePresetModel.FormatDimensionsCompact(ThumbnailCardSize, ThumbnailCardHeight),
		ExplorerViewMode.Waterfall => $"{WaterfallBaseSize}px",
		ExplorerViewMode.ThisPcContentBars => "宽条",
		ExplorerViewMode.ThisPcTiles => "磁贴",
		_ => $"{ListFontSize}px",
	};

	public IDelegateCommand ToggleViewModeCommand => field ??= new DelegateCommand(() => {
		if (CurrentLocation.Kind == LocationKind.ThisPc) {
			ExplorerViewMode nextPcMode = CurrentViewMode switch {
				ExplorerViewMode.ThisPcContentBars => ExplorerViewMode.ThisPcTiles,
				ExplorerViewMode.ThisPcTiles => ExplorerViewMode.Details,
				_ => ExplorerViewMode.ThisPcContentBars,
			};
			SetViewMode(nextPcMode);
		} else {
			ExplorerViewMode nextMode = CurrentViewMode switch {
				ExplorerViewMode.Details => ExplorerViewMode.Thumbnails,
				ExplorerViewMode.Thumbnails => ExplorerViewMode.Waterfall,
				_ => ExplorerViewMode.Details,
			};
			SetViewMode(nextMode);
		}
	});

	public int DefaultThumbnailCardSize =>
		ThumbnailSizePresetModel.ClampDimension(AppSettingsService.Instance.Model.DefaultDirectoryView.ThumbnailCardSize);

	public int DefaultThumbnailCardHeight =>
		ThumbnailSizePresetModel.ResolveHeight(
			AppSettingsService.Instance.Model.DefaultDirectoryView.ThumbnailCardSize,
			AppSettingsService.Instance.Model.DefaultDirectoryView.ThumbnailCardHeight
		);

	public int DefaultThisPcThumbnailCardSize =>
		ThumbnailSizePresetModel.ClampDimension(AppSettingsService.Instance.Model.DefaultThisPcView.ThumbnailCardSize);

	public int DefaultThisPcThumbnailCardHeight =>
		ThumbnailSizePresetModel.ResolveHeight(
			AppSettingsService.Instance.Model.DefaultThisPcView.ThumbnailCardSize,
			AppSettingsService.Instance.Model.DefaultThisPcView.ThumbnailCardHeight
		);

	public void SetThisPcThumbnailCardSize(int widthPx, int heightPx) {
		int clampedW = ThumbnailSizePresetModel.ClampDimension(widthPx);
		int clampedH = ThumbnailSizePresetModel.ResolveHeight(clampedW, heightPx);
		AppSettingsModel model = AppSettingsService.Instance.Model;
		model.DefaultThisPcView.ThumbnailCardSize = clampedW;
		model.DefaultThisPcView.ThumbnailCardHeight = clampedH;
		AppSettingsService.Instance.SaveAndNotify();

		foreach (ExplorerTabViewModel tab in Tabs) {
			if (tab.CurrentLocation.Kind == LocationKind.ThisPc) {
				tab.ThumbnailCardSize = clampedW;
				tab.ThumbnailCardHeight = clampedH;
				tab.HasExplicitThumbnailSizeOverride = false;
			}
		}

		if (ActiveTab is not null && ActiveTab.CurrentLocation.Kind == LocationKind.ThisPc) {
			ThumbnailCardSize = clampedW;
			ThumbnailCardHeight = clampedH;
		}
		StatusMetricsText = $"已将“此电脑”卡片尺寸设为 {clampedW}×{clampedH} px";
	}

	public void SetDefaultThumbnailCardSize(int widthPx) =>
		SetDefaultThumbnailCardSize(widthPx, ThumbnailSizePresetModel.DeriveLegacyHeight(widthPx));

	public void SetDefaultThumbnailCardSize(int widthPx, int heightPx) {
		int clampedW = ThumbnailSizePresetModel.ClampDimension(widthPx);
		int clampedH = ThumbnailSizePresetModel.ResolveHeight(clampedW, heightPx);
		AppSettingsModel model = AppSettingsService.Instance.Model;
		model.DefaultDirectoryView.ThumbnailCardSize = clampedW;
		model.DefaultDirectoryView.ThumbnailCardHeight = clampedH;
		model.ThumbnailCardSize = clampedW;
		model.ThumbnailCardHeight = clampedH;
		AppSettingsService.Instance.SaveAndNotify();

		if (ActiveTab is not null
			&& ActiveTab.CurrentLocation.Kind != LocationKind.ThisPc
			&& string.IsNullOrEmpty(ActiveTab.MatchedFolderViewRuleId)) {
			ActiveTab.HasExplicitThumbnailSizeOverride = false;
		}
		PropagateDefaultThumbnailCardSizeToOpenTabs(clampedW, clampedH);
		StatusMetricsText = $"已将默认缩略图尺寸设为 {clampedW}×{clampedH} px";
	}

	private void PropagateDefaultThumbnailCardSizeToOpenTabs(int defaultWidthPx, int defaultHeightPx) {
		int clampedW = ThumbnailSizePresetModel.ClampDimension(defaultWidthPx);
		int clampedH = ThumbnailSizePresetModel.ResolveHeight(clampedW, defaultHeightPx);
		foreach (ExplorerTabViewModel tab in Tabs) {
			if (tab.CurrentLocation.Kind != LocationKind.ThisPc
				&& string.IsNullOrEmpty(tab.MatchedFolderViewRuleId)
				&& !tab.HasExplicitThumbnailSizeOverride) {
				tab.ThumbnailCardSize = clampedW;
				tab.ThumbnailCardHeight = clampedH;
			}
		}

		if (ActiveTab is not null
			&& ActiveTab.CurrentLocation.Kind != LocationKind.ThisPc
			&& string.IsNullOrEmpty(ActiveTab.MatchedFolderViewRuleId)
			&& !ActiveTab.HasExplicitThumbnailSizeOverride) {
			ThumbnailCardSize = clampedW;
			ThumbnailCardHeight = clampedH;
			if (IsThumbnailsView) {
				SyncFolderThumbnailPreGeneration(forceAll: false);
			}
		}
	}

	public void SetViewMode(ExplorerViewMode nextMode) {
		if (CurrentLocation.Kind != LocationKind.ThisPc
			&& nextMode is ExplorerViewMode.ThisPcContentBars or ExplorerViewMode.ThisPcTiles) {
			nextMode = ExplorerViewMode.Details;
		}
		if (CurrentLocation.Kind == LocationKind.ThisPc && nextMode == ExplorerViewMode.Waterfall) {
			nextMode = ExplorerViewMode.ThisPcTiles;
		}

		bool scheduledAsyncBranchRecompute = false;
		if (ActiveTab is not null) {
			if (nextMode == ExplorerViewMode.Thumbnails
				&& string.IsNullOrEmpty(ActiveTab.MatchedFolderViewRuleId)
				&& !ActiveTab.HasExplicitThumbnailSizeOverride) {
				bool isThisPc = ActiveTab.CurrentLocation.Kind == LocationKind.ThisPc;
				int defaultW = isThisPc ? DefaultThisPcThumbnailCardSize : DefaultThumbnailCardSize;
				int defaultH = isThisPc ? DefaultThisPcThumbnailCardHeight : DefaultThumbnailCardHeight;
				ActiveTab.ThumbnailCardSize = defaultW;
				ActiveTab.ThumbnailCardHeight = defaultH;
				ThumbnailCardSize = defaultW;
				ThumbnailCardHeight = defaultH;
			} else if (nextMode == ExplorerViewMode.Waterfall
				&& string.IsNullOrEmpty(ActiveTab.MatchedFolderViewRuleId)
				&& !ActiveTab.HasExplicitWaterfallSizeOverride) {
				int defaultWf = WaterfallViewLimits.ClampBaseSize(AppSettingsService.Instance.Model.WaterfallBaseSize);
				ActiveTab.WaterfallBaseSize = defaultWf;
				WaterfallBaseSize = defaultWf;
			}
			ActiveTab.ViewMode = nextMode;
			ActiveTab.HorizontalScrollOffset = 0.0;
			ActiveTab.VerticalScrollOffset = 0.0;

			if (ActiveTab.IsBranchViewActive) {
				FileGroupOptions prevGroup = ActiveTab.GroupOptions;
				FileSortOptions prevSort = ActiveTab.SortOptions;
				bool prevIncludeFolders = ActiveTab.BranchIncludeFolders;

				if (nextMode is ExplorerViewMode.Thumbnails or ExplorerViewMode.Waterfall) {
					ActiveTab.GroupOptions = FileGroupOptions.CreateDefaultFor(FileGroupBy.ParentDirectory);
					if (!ActiveTab.BranchIncludeFoldersUserOverride) {
						ActiveTab.BranchIncludeFolders = false;
					}
				} else if (nextMode == ExplorerViewMode.Details) {
					ActiveTab.GroupOptions = FileGroupOptions.None;
					ActiveTab.SortOptions = new FileSortOptions(FileSortColumn.ParentPath, Ascending: true, FoldersFirst: true);
					if (!ActiveTab.BranchIncludeFoldersUserOverride) {
						ActiveTab.BranchIncludeFolders = true;
					}
				}
				SortOptions = ActiveTab.SortOptions;
				GroupOptions = ActiveTab.GroupOptions;
				BranchIncludeFolders = ActiveTab.BranchIncludeFolders;

				bool branchProjectionUnchanged = ActiveTab.GroupOptions == prevGroup
					&& ActiveTab.SortOptions == prevSort
					&& ActiveTab.BranchIncludeFolders == prevIncludeFolders
					&& !ActiveTab.IsBranchProcessing
					&& !ActiveTab.IsBranchScanning
					&& ActiveTab.Entries.Length > 0;

				if (!branchProjectionUnchanged && !TryApplyCachedBranchProjectionSynchronously(ActiveTab)) {
					scheduledAsyncBranchRecompute = true;
					_ = ScheduleBranchViewRecomputeAsync(ActiveTab, resetScroll: true, preserveSelection: true, isFinalSnapshot: !ActiveTab.IsBranchScanning);
				}
			}
			ActiveTab.HasAdHocViewTweaks = true;
			TryAutoSaveActiveTabRule();
			RaiseFolderViewRuleStatusChanged();
		}
		if (CurrentViewMode == nextMode) {
			if (ActiveTab?.IsBranchViewActive == true) {
				RaiseBranchViewProperties();
			}
			return;
		}

		CancelInlineRenameRequested?.Invoke();
		CurrentViewMode = nextMode;
		RaiseBranchViewProperties();
		if (ActiveTab?.IsBranchViewActive == true && !scheduledAsyncBranchRecompute) {
			CurrentEntries = ActiveTab.Entries;
			CurrentGroupSections = ActiveTab.GroupSections;
			StatusSummaryText = ActiveTab.StatusSummaryText;
			UpdateSelectionSummary();
			RefreshContextBanner();
		}
		ApplyScrollOffsetsRequested?.Invoke(0.0, 0.0);
		if (!scheduledAsyncBranchRecompute && ActiveTab is not null && ActiveTab.SelectionModel.FocusedIndex >= 0) {
			ScrollRowIntoViewRequested?.Invoke(ActiveTab.SelectionModel.FocusedIndex);
		}
		if (!scheduledAsyncBranchRecompute) {
			SyncFolderThumbnailPreGeneration(forceAll: false);
		}
		ActiveViewModeChanged?.Invoke(nextMode);
		SaveTabsAndColumnsToSession();
	}

	public void SetThumbnailStretchMode(ThumbnailStretchMode nextMode) {
		AppSettingsModel model = AppSettingsService.Instance.Model;
		bool changed = CurrentThumbnailStretchMode != nextMode;
		CurrentThumbnailStretchMode = nextMode;
		if (ActiveTab is not null) {
			if (ActiveTab.ThumbnailStretchMode != nextMode || !ActiveTab.HasExplicitThumbnailStretchOverride) {
				changed = true;
			}
			ActiveTab.ThumbnailStretchMode = nextMode;
			ActiveTab.HasExplicitThumbnailStretchOverride = true;
			ActiveTab.HasAdHocViewTweaks = true;
			if (string.IsNullOrEmpty(ActiveTab.MatchedFolderViewRuleId)) {
				model.ThumbnailStretchMode = nextMode;
				model.DefaultDirectoryView.ThumbnailStretchMode = nextMode;
				AppSettingsService.Instance.SaveAndNotify();
			} else {
				TryAutoSaveActiveTabRule();
			}
			RaiseFolderViewRuleStatusChanged();
			SaveTabsAndColumnsToSession();
		} else if (model.ThumbnailStretchMode != nextMode) {
			model.ThumbnailStretchMode = nextMode;
			model.DefaultDirectoryView.ThumbnailStretchMode = nextMode;
			AppSettingsService.Instance.SaveAndNotify();
			changed = true;
		}
		if (!changed) {
			return;
		}
		string label = nextMode switch {
			ThumbnailStretchMode.UniformToFill => "等比裁剪铺满",
			ThumbnailStretchMode.Uniform => "等比完整适应",
			ThumbnailStretchMode.Fill => "非等比拉伸铺满",
			ThumbnailStretchMode.ScaleDown => "仅缩小不放大",
			_ => nextMode.ToString(),
		};
		StatusMetricsText = $"已切换缩略图填充模式：{label}";
	}

	public void GenerateAllThumbnailsInActiveTab() {
		if (ActiveTab is null || ActiveTab.Entries.Length == 0) {
			StatusMetricsText = "当前目录没有可预生成缩略图的项目";
			return;
		}
		if (CurrentViewMode is not (ExplorerViewMode.Thumbnails or ExplorerViewMode.Waterfall)) {
			SetViewMode(ExplorerViewMode.Thumbnails);
		}
		SyncFolderThumbnailPreGeneration(forceAll: true);
	}

	private void SyncFolderThumbnailPreGeneration(bool forceAll) {
		if (isDisposed || ActiveTab is null || ActiveTab.ViewMode is not (ExplorerViewMode.Thumbnails or ExplorerViewMode.Waterfall) || ActiveTab.Entries.Length == 0) {
			ThumbnailCacheService.Instance.CancelFolderPreGeneration();
			return;
		}

		if (!forceAll && !AppSettingsService.Instance.Model.PreGenerateAllThumbnailsInFolder) {
			ThumbnailCacheService.Instance.CancelFolderPreGeneration();
			return;
		}

		double dpi = QueryPixelsPerDip?.Invoke() ?? 1.0;
		int targetDecodePx = ActiveTab.ViewMode == ExplorerViewMode.Waterfall
			? ThumbnailCacheService.QuantizeDecodeBucket((int)Math.Ceiling(Math.Max(WaterfallViewLimits.ClampBaseSize(ActiveTab.WaterfallBaseSize) * 1.4, 240.0) * Math.Max(1.0, dpi)))
			: ThumbnailCacheService.ComputeTargetDecodeEdgePx(
				ActiveTab.ThumbnailCardSize,
				ActiveTab.ThumbnailCardHeight,
				dpi
			);
		ThumbnailCacheService.Instance.StartFolderPreGeneration(
			ActiveTab.Entries,
			targetDecodePx,
			isSearchContext: ActiveTab.IsShowingSearchResults,
			forceAll: forceAll
		);
	}

	public void SetWaterfallOrientation(WaterfallOrientation orientation) {
		AppSettingsModel model = AppSettingsService.Instance.Model;
		bool changed = CurrentWaterfallOrientation != orientation;
		CurrentWaterfallOrientation = orientation;
		if (ActiveTab is not null) {
			if (ActiveTab.WaterfallOrientation != orientation || !ActiveTab.HasExplicitWaterfallOptionsOverride) {
				changed = true;
			}
			ActiveTab.WaterfallOrientation = orientation;
			ActiveTab.HasExplicitWaterfallOptionsOverride = true;
			ActiveTab.HasAdHocViewTweaks = true;
			if (string.IsNullOrEmpty(ActiveTab.MatchedFolderViewRuleId)) {
				model.WaterfallOrientation = orientation;
				model.DefaultDirectoryView.WaterfallOrientation = orientation;
				AppSettingsService.Instance.SaveAndNotify();
			} else {
				TryAutoSaveActiveTabRule();
			}
			RaiseFolderViewRuleStatusChanged();
			SaveTabsAndColumnsToSession();
		} else if (model.WaterfallOrientation != orientation) {
			model.WaterfallOrientation = orientation;
			model.DefaultDirectoryView.WaterfallOrientation = orientation;
			AppSettingsService.Instance.SaveAndNotify();
			changed = true;
		}
		RaisePropertyChanged(nameof(ViewSizeStatusText));
		RaisePropertyChanged(nameof(ViewModeToggleTooltip));
		if (!changed) {
			return;
		}
		StatusMetricsText = orientation == WaterfallOrientation.Vertical
			? "瀑布流方向已切换为纵向等宽错落"
			: "瀑布流方向已切换为横向等高齐边";
	}

	public void ToggleWaterfallOrientation() {
		WaterfallOrientation next = CurrentWaterfallOrientation == WaterfallOrientation.Horizontal
			? WaterfallOrientation.Vertical
			: WaterfallOrientation.Horizontal;
		SetWaterfallOrientation(next);
		if (CurrentViewMode != ExplorerViewMode.Waterfall && CurrentLocation.Kind != LocationKind.ThisPc) {
			SetViewMode(ExplorerViewMode.Waterfall);
		}
	}

	public void SetWaterfallLabelMode(WaterfallLabelMode labelMode) {
		AppSettingsModel model = AppSettingsService.Instance.Model;
		bool changed = CurrentWaterfallLabelMode != labelMode;
		CurrentWaterfallLabelMode = labelMode;
		if (ActiveTab is not null) {
			if (ActiveTab.WaterfallLabelMode != labelMode || !ActiveTab.HasExplicitWaterfallOptionsOverride) {
				changed = true;
			}
			ActiveTab.WaterfallLabelMode = labelMode;
			ActiveTab.HasExplicitWaterfallOptionsOverride = true;
			ActiveTab.HasAdHocViewTweaks = true;
			if (string.IsNullOrEmpty(ActiveTab.MatchedFolderViewRuleId)) {
				model.WaterfallLabelMode = labelMode;
				model.DefaultDirectoryView.WaterfallLabelMode = labelMode;
				AppSettingsService.Instance.SaveAndNotify();
			} else {
				TryAutoSaveActiveTabRule();
			}
			RaiseFolderViewRuleStatusChanged();
			SaveTabsAndColumnsToSession();
		} else if (model.WaterfallLabelMode != labelMode) {
			model.WaterfallLabelMode = labelMode;
			model.DefaultDirectoryView.WaterfallLabelMode = labelMode;
			AppSettingsService.Instance.SaveAndNotify();
			changed = true;
		}
		if (!changed) {
			return;
		}
		StatusMetricsText = labelMode == WaterfallLabelMode.AlwaysBottom
			? "瀑布流文件名已切换为底部常驻"
			: "瀑布流文件名已切换为纯图悬浮";
	}

	public void SetWaterfallGifPlaybackMode(WaterfallMediaPlaybackMode playbackMode) {
		AppSettingsModel model = AppSettingsService.Instance.Model;
		if (model.WaterfallGifPlaybackMode == playbackMode) {
			return;
		}
		model.WaterfallGifPlaybackMode = playbackMode;
		AppSettingsService.Instance.SaveAndNotify();
		string label = FormatWaterfallPlaybackModeLabel(playbackMode);
		StatusMetricsText = $"瀑布流动图播放策略：{label}";
	}

	public void SetWaterfallVideoPlaybackMode(WaterfallMediaPlaybackMode playbackMode) {
		AppSettingsModel model = AppSettingsService.Instance.Model;
		if (model.WaterfallVideoPlaybackMode == playbackMode) {
			return;
		}
		model.WaterfallVideoPlaybackMode = playbackMode;
		AppSettingsService.Instance.SaveAndNotify();
		string label = FormatWaterfallPlaybackModeLabel(playbackMode);
		StatusMetricsText = $"瀑布流视频播放策略：{label}";
	}

	private static string FormatWaterfallPlaybackModeLabel(WaterfallMediaPlaybackMode mode) => mode switch {
		WaterfallMediaPlaybackMode.AutoPlayVisible => "视口内自动播放",
		WaterfallMediaPlaybackMode.Hover => "鼠标悬停时播放",
		_ => "关闭",
	};

	public void SetWaterfallBaseSize(int baseSizePx) {
		int clamped = WaterfallViewLimits.ClampBaseSize(baseSizePx);
		WaterfallBaseSize = clamped;
		if (ActiveTab is not null) {
			ActiveTab.WaterfallBaseSize = clamped;
			ActiveTab.HasExplicitWaterfallSizeOverride = true;
			ActiveTab.HasAdHocViewTweaks = true;
		}
		if (CurrentViewMode != ExplorerViewMode.Waterfall && CurrentLocation.Kind != LocationKind.ThisPc) {
			SetViewMode(ExplorerViewMode.Waterfall);
		} else {
			TryAutoSaveActiveTabRule();
			RaiseFolderViewRuleStatusChanged();
			SaveTabsAndColumnsToSession();
		}
	}

	public void AdjustWaterfallBaseSizeDelta(int pixelDelta) {
		if (pixelDelta == 0) {
			return;
		}
		int cur = WaterfallViewLimits.ClampBaseSize(WaterfallBaseSize);
		int next = WaterfallViewLimits.ClampBaseSize(cur + pixelDelta);
		if (next == cur) {
			return;
		}
		WaterfallBaseSize = next;
		if (ActiveTab is not null) {
			ActiveTab.WaterfallBaseSize = next;
			ActiveTab.HasExplicitWaterfallSizeOverride = true;
			ActiveTab.HasAdHocViewTweaks = true;
			TryAutoSaveActiveTabRule();
			RaiseFolderViewRuleStatusChanged();
		}
		SaveTabsAndColumnsToSession();
	}

	public void SetThumbnailPresetSize(int targetCardWidth) =>
		SetThumbnailPresetSize(targetCardWidth, ThumbnailSizePresetModel.DeriveLegacyHeight(targetCardWidth));

	public void SetThumbnailPresetSize(int targetCardWidth, int targetCardHeight) {
		int clampedW = ThumbnailSizePresetModel.ClampDimension(targetCardWidth);
		int clampedH = ThumbnailSizePresetModel.ResolveHeight(clampedW, targetCardHeight);
		ThumbnailCardSize = clampedW;
		ThumbnailCardHeight = clampedH;
		if (ActiveTab is not null) {
			ActiveTab.ThumbnailCardSize = clampedW;
			ActiveTab.ThumbnailCardHeight = clampedH;
			ActiveTab.HasExplicitThumbnailSizeOverride = true;
			ActiveTab.HasAdHocViewTweaks = true;
		}
		if (CurrentViewMode != ExplorerViewMode.Thumbnails) {
			SetViewMode(ExplorerViewMode.Thumbnails);
		} else {
			TryAutoSaveActiveTabRule();
			RaiseFolderViewRuleStatusChanged();
			SaveTabsAndColumnsToSession();
		}
	}

	public void ApplyThumbnailPresetByShortcutSlot(int slot) {
		ThumbnailSizePresetModel? preset = ThumbnailSizePresetModel.FindByShortcutSlot(
			AppSettingsService.Instance.Model.ThumbnailSizePresets,
			slot
		);
		if (preset is null) {
			StatusMetricsText = $"缩略图快捷槽位 {slot} 尚未绑定预设，请在配置 → 缩略图中指定";
			return;
		}
		SetThumbnailPresetSize(preset.Width, preset.Height);
		StatusMetricsText = $"已切换至「{preset.Name}」 {preset.Width}×{preset.Height} px";
	}

	public void AdjustThumbnailCardSizeDelta(int pixelDelta) {
		if (pixelDelta == 0) {
			return;
		}
		int curW = ThumbnailSizePresetModel.ClampDimension(ThumbnailCardSize);
		int curH = ThumbnailSizePresetModel.ResolveHeight(curW, ThumbnailCardHeight);
		double ratio = (double)curH / curW;
		int nextW = ThumbnailSizePresetModel.ClampDimension(curW + pixelDelta);
		int nextH = ThumbnailSizePresetModel.ClampDimension((int)Math.Round(nextW * ratio));
		if (nextW == curW && nextH == curH) {
			return;
		}

		ThumbnailCardSize = nextW;
		ThumbnailCardHeight = nextH;
		if (ActiveTab is not null) {
			ActiveTab.ThumbnailCardSize = nextW;
			ActiveTab.ThumbnailCardHeight = nextH;
			ActiveTab.HasExplicitThumbnailSizeOverride = true;
			ActiveTab.HasAdHocViewTweaks = true;
			TryAutoSaveActiveTabRule();
			RaiseFolderViewRuleStatusChanged();
		}
		SaveTabsAndColumnsToSession();
	}

	public bool IsPreviewPaneOpen {
		get => PreviewPane.IsOpen;
		set {
			if (PreviewPane.IsOpen != value) {
				PreviewPane.IsOpen = value;
				RaisePropertyChanged(nameof(IsPreviewPaneOpen));
				RaisePropertyChanged(nameof(PreviewToggleTooltip));
				if (value) {
					PreviewPane.UpdateWorkspaceGitContext(CurrentLocalDirectoryPath, CurrentGitSnapshot);
				}
				PreviewPaneOpenStateChanged?.Invoke(value);
				SaveTabsAndColumnsToSession();
			}
		}
	}

	public PreviewPaneDockPosition PreviewPaneDockPosition {
		get => PreviewPane.DockPosition;
		set => SetPreviewPaneDockPosition(value);
	}

	public bool IsPreviewDockedBottom => PreviewPane.DockPosition == PreviewPaneDockPosition.Bottom;

	public IconNameEnum PreviewToggleIcon => IsPreviewDockedBottom
		? IconNameEnum.PanelBottom_Regular
		: IconNameEnum.PanelRight_Regular;

	public string PreviewToggleTooltip {
		get {
			string keys = KeyboardShortcutService.Instance.GetCombinedDisplayText(ShortcutActionIds.PreviewToggle);
			string suffix = string.IsNullOrEmpty(keys) ? string.Empty : $" ({keys})";
			return IsPreviewPaneOpen ? $"关闭预览{suffix}" : $"预览面板{suffix}";
		}
	}

	public void TogglePreviewPaneDockPosition() => SetPreviewPaneDockPosition(
			PreviewPane.DockPosition == PreviewPaneDockPosition.Bottom
				? PreviewPaneDockPosition.Right
				: PreviewPaneDockPosition.Bottom
		);

	public void SetPreviewPaneDockPosition(PreviewPaneDockPosition position) {
		bool changed = PreviewPane.DockPosition != position;
		PreviewPane.DockPosition = position;
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		if (settings.PreviewPaneDockPosition != position) {
			settings.PreviewPaneDockPosition = position;
			if (autoPersistSession) {
				AppSettingsService.Instance.SaveSettings();
			}
		}
		if (changed) {
			RaisePropertyChanged(nameof(PreviewPaneDockPosition));
			RaisePropertyChanged(nameof(IsPreviewDockedBottom));
			RaisePropertyChanged(nameof(PreviewToggleIcon));
			RaisePropertyChanged(nameof(PreviewToggleTooltip));
			PreviewPaneLayoutChanged?.Invoke();
		}
	}

	public IDelegateCommand TogglePreviewPaneCommand => field ??= new DelegateCommand(() => {
		IsPreviewPaneOpen = !IsPreviewPaneOpen;
	});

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

	public string TitleName => PluginManagerService.Instance.IsSafeMode
		? $"{CurrentTabTitle} - {AppConfig.AppDisplayName} - {CachedFullVersionLabel} [安全模式]"
		: $"{CurrentTabTitle} - {AppConfig.AppDisplayName} - {CachedFullVersionLabel}";

	public bool IsRunningAsAdministrator { get; } = RW.Common.WPF.Helpers.SystemHelper.TryGetIsAdministrator == true;

	public bool HasThumbnailPreGenProgress {
		get => GetProperty(() => HasThumbnailPreGenProgress);
		private set => SetProperty(() => HasThumbnailPreGenProgress, value);
	}

	public string ThumbnailPreGenStatusText {
		get => GetProperty(() => ThumbnailPreGenStatusText) ?? string.Empty;
		private set => SetProperty(() => ThumbnailPreGenStatusText, value);
	}

	// ==================== M23 顶栏、工具栏、状态栏与目录树外框动态紧凑度绑定属性 ====================

	public double UiTabStripHeight => AppSettingsService.Instance.Model.UiSpacing.EffectiveTabStripHeight;

	public event Action? ChromeLayoutChanged;

	public bool DockTabStripButtonsToRight =>
		AppSettingsService.Instance.Model.TabStripButtonsPosition == TabStripButtonsPosition.FixedRight;

	public bool IsSidebarVisible => AppSettingsService.Instance.Model.ShowSidebarTree;

	public string SidebarToggleTooltip {
		get {
			string keys = KeyboardShortcutService.Instance.GetCombinedDisplayText(ShortcutActionIds.ViewToggleSidebar);
			string suffix = string.IsNullOrEmpty(keys) ? string.Empty : $" ({keys})";
			return IsSidebarVisible ? $"隐藏左侧目录树{suffix}" : $"显示左侧目录树{suffix}";
		}
	}

	public IDelegateCommand ToggleSidebarCommand => field ??= new DelegateCommand(ToggleSidebar);

	public void ToggleSidebar() => SetSidebarVisible(!IsSidebarVisible);

	public void SetSidebarVisible(bool visible) {
		AppSettingsModel model = AppSettingsService.Instance.Model;
		if (model.ShowSidebarTree == visible) {
			return;
		}
		model.ShowSidebarTree = visible;
		AppSettingsService.Instance.SaveAndNotify();
	}

	public CommandBarPlacement CommandBarPlacement {
		get {
			CommandBarPlacement raw = AppSettingsService.Instance.Model.CommandBarPlacement;
			return Enum.IsDefined(raw) ? raw : CommandBarPlacement.FullWidth;
		}
	}

	public StatusBarSpanMode StatusBarSpanMode {
		get {
			StatusBarSpanMode raw = AppSettingsService.Instance.Model.StatusBarSpanMode;
			return Enum.IsDefined(raw) ? raw : StatusBarSpanMode.FullWidth;
		}
	}

	public void SetTabStripButtonsPosition(TabStripButtonsPosition position) {
		TabStripButtonsPosition normalized = Enum.IsDefined(position)
			? position
			: TabStripButtonsPosition.FixedRight;
		AppSettingsModel model = AppSettingsService.Instance.Model;
		if (model.TabStripButtonsPosition == normalized) {
			return;
		}
		model.TabStripButtonsPosition = normalized;
		AppSettingsService.Instance.SaveAndNotify();
	}

	public void SetTabAnimationStyle(TabAnimationStyle style) {
		TabAnimationStyle normalized = Enum.IsDefined(style)
			? style
			: TabAnimationStyle.SmoothSlide;
		AppSettingsModel model = AppSettingsService.Instance.Model;
		if (model.TabAnimationStyle == normalized) {
			return;
		}
		model.TabAnimationStyle = normalized;
		AppSettingsService.Instance.SaveAndNotify();
		string label = normalized switch {
			TabAnimationStyle.FluentRise => "微幅上浮",
			TabAnimationStyle.SubtleSpring => "轻快微弹",
			TabAnimationStyle.None => "关闭",
			_ => "平滑伸缩",
		};
		StatusMetricsText = $"标签开关动效：{label}";
	}

	public void SetCommandBarPlacement(CommandBarPlacement placement) {
		CommandBarPlacement normalized = Enum.IsDefined(placement)
			? placement
			: CommandBarPlacement.FullWidth;
		AppSettingsModel model = AppSettingsService.Instance.Model;
		if (model.CommandBarPlacement == normalized) {
			return;
		}
		model.CommandBarPlacement = normalized;
		AppSettingsService.Instance.SaveAndNotify();
	}

	public void SetStatusBarSpanMode(StatusBarSpanMode mode) {
		StatusBarSpanMode normalized = Enum.IsDefined(mode)
			? mode
			: StatusBarSpanMode.FullWidth;
		AppSettingsModel model = AppSettingsService.Instance.Model;
		if (model.StatusBarSpanMode == normalized) {
			return;
		}
		model.StatusBarSpanMode = normalized;
		AppSettingsService.Instance.SaveAndNotify();
	}

	public Thickness UiTabItemPadding {
		get {
			int pad = Math.Max(0, AppSettingsService.Instance.Model.UiSpacing.TabItemHorizontalPadding);
			return new Thickness(pad, 0, Math.Max(2, pad - 2), 0);
		}
	}

	public Thickness UiTabInactiveMargin => new(0, 3, AppSettingsService.Instance.Model.UiSpacing.TabItemGap, 0);

	public Thickness UiTabActiveMargin => new(0, 0, AppSettingsService.Instance.Model.UiSpacing.TabItemGap, -1);

	public double UiToolbarHeight => AppSettingsService.Instance.Model.UiSpacing.EffectiveToolbarHeight;

	public Thickness UiToolbarPadding {
		get {
			int pad = Math.Max(0, AppSettingsService.Instance.Model.UiSpacing.ToolbarHorizontalPadding);
			return new Thickness(pad, 0, pad, 0);
		}
	}

	public double UiToolbarButtonSize => AppSettingsService.Instance.Model.UiSpacing.EffectiveToolbarButtonSize;

	public double UiTabStripButtonSize {
		get {
			UiSpacingSettingsModel s = AppSettingsService.Instance.Model.UiSpacing;
			return Math.Clamp(s.EffectiveToolbarButtonSize, 20.0, Math.Max(20.0, s.EffectiveTabStripHeight - 6.0));
		}
	}

	public double UiAddressBarHeight => AppSettingsService.Instance.Model.UiSpacing.EffectiveAddressBarHeight;

	public double UiStatusBarHeight => AppSettingsService.Instance.Model.UiSpacing.EffectiveStatusBarHeight;

	public double UiStatusBarButtonHeight =>
		Math.Clamp(AppSettingsService.Instance.Model.UiSpacing.EffectiveStatusBarHeight - 5.0, 16.0, 26.0);

	public Thickness UiStatusBarPadding {
		get {
			int pad = Math.Max(0, AppSettingsService.Instance.Model.UiSpacing.StatusBarHorizontalPadding);
			return new Thickness(pad, 0, pad, 0);
		}
	}

	public Thickness UiTreeOuterPadding {
		get {
			int pad = Math.Max(0, AppSettingsService.Instance.Model.UiSpacing.TreeOuterVerticalPadding);
			return new Thickness(0, pad, 0, pad);
		}
	}

	private void RaiseUiSpacingPropertiesChanged() {
		RaisePropertyChanged(nameof(UiTabStripHeight));
		RaisePropertyChanged(nameof(DockTabStripButtonsToRight));
		RaisePropertyChanged(nameof(IsSidebarVisible));
		RaisePropertyChanged(nameof(SidebarToggleTooltip));
		RaisePropertyChanged(nameof(CommandBarPlacement));
		RaisePropertyChanged(nameof(StatusBarSpanMode));
		ChromeLayoutChanged?.Invoke();
		RaisePropertyChanged(nameof(UiTabItemPadding));
		RaisePropertyChanged(nameof(UiTabInactiveMargin));
		RaisePropertyChanged(nameof(UiTabActiveMargin));
		RaisePropertyChanged(nameof(UiToolbarHeight));
		RaisePropertyChanged(nameof(UiToolbarPadding));
		RaisePropertyChanged(nameof(UiToolbarButtonSize));
		RaisePropertyChanged(nameof(UiTabStripButtonSize));
		RaisePropertyChanged(nameof(UiAddressBarHeight));
		RaisePropertyChanged(nameof(UiStatusBarHeight));
		RaisePropertyChanged(nameof(UiStatusBarButtonHeight));
		RaisePropertyChanged(nameof(UiStatusBarPadding));
		RaisePropertyChanged(nameof(UiTreeOuterPadding));
	}

	private ExplorerLocation currentLocation = ExplorerLocation.ThisPc;

	public ExplorerLocation CurrentLocation {
		get => currentLocation;
		private set {
			bool logicalChanged = currentLocation != value;
			bool exactPathChanged = !string.Equals(currentLocation.Path, value.Path, StringComparison.Ordinal);
			if (!logicalChanged && !exactPathChanged) {
				return;
			}
			currentLocation = value;
			RaisePropertyChanged(nameof(CurrentLocation));
			RaisePropertyChanged(nameof(CurrentLocalDirectoryPath));
			if (logicalChanged) {
				RaisePropertyChanged(nameof(CanModifyCurrentDirectory));
				RaisePropertyChanged(nameof(IsNtfsIndexActiveOnCurrentVolume));
				RaisePropertyChanged(nameof(NtfsIndexStatusTooltip));
				NewFolderCommand.RaiseCanExecuteChanged();
				NewTextFileCommand.RaiseCanExecuteChanged();
				OpenInVsCodeCommand.RaiseCanExecuteChanged();
				RaiseCommandBarContextualStateChanged();
				RefreshDeveloperAndGitContext();
				RefreshContextBanner();
			}
		}
	}

	private CancellationTokenSource? gitStatusCts;

	public GitRepositorySnapshot CurrentGitSnapshot {
		get => GetProperty(() => CurrentGitSnapshot) ?? GitRepositorySnapshot.NotARepository;
		private set {
			if (SetProperty(() => CurrentGitSnapshot, value)) {
				RaisePropertyChanged(nameof(HasGitRepository));
				RaisePropertyChanged(nameof(GitStatusBarText));
				RaisePropertyChanged(nameof(IsGitWorkingTreeDirty));
				PreviewPane.UpdateWorkspaceGitContext(CurrentLocalDirectoryPath, value);
			}
		}
	}

	public bool HasGitRepository => CurrentGitSnapshot.IsRepository;

	public string GitStatusBarText => CurrentGitSnapshot.StatusBarText;

	public bool IsNtfsIndexActiveOnCurrentVolume =>
		AppSettingsService.Instance.Model.EnableNtfsMftIndex
		&& NtfsIndexClientService.Instance.IsLocalVolumeReady(CurrentLocalDirectoryPath);

	public string NtfsIndexStatusTooltip {
		get {
			NtfsIndexerStatusSnapshot st = NtfsIndexClientService.Instance.LatestStatus;
			return st.IsConnected
				? $"NTFS 索引运行中 (PID {st.DaemonPid}，{st.TotalIndexedFiles:N0} 文件)"
				: "NTFS 秒级索引";
		}
	}

	public IDelegateCommand OpenNtfsIndexSettingsCommand => field ??= new DelegateCommand(() => {
		ShowSettingsAtCategory(SettingsCategoryKeys.NtfsIndex);
	});

	public bool IsGitWorkingTreeDirty => CurrentGitSnapshot.TotalChangedCount > 0;

	public bool IsCustomHideRulesEnabled {
		get => GetProperty(() => IsCustomHideRulesEnabled);
		set {
			if (SetProperty(() => IsCustomHideRulesEnabled, value)) {
				AppSettingsService.Instance.Model.EnableCustomHideRules = value;
				AppSettingsService.Instance.SaveSettings();
				ReapplyCustomHideRulesToAllTabs(announceStatus: true);
			}
		}
	}

	public string? DetectedSolutionPath {
		get => GetProperty(() => DetectedSolutionPath);
		private set {
			if (SetProperty(() => DetectedSolutionPath, value)) {
				RaisePropertyChanged(nameof(CanOpenNearestSolution));
				RaisePropertyChanged(nameof(OpenSolutionTooltip));
				OpenNearestSolutionCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public bool CanOpenNearestSolution => !string.IsNullOrEmpty(DetectedSolutionPath);

	public string OpenSolutionTooltip => !string.IsNullOrEmpty(DetectedSolutionPath)
		? $"用 Visual Studio 打开 {Path.GetFileName(DetectedSolutionPath)}"
		: "当前目录及上两级目录未检测到 .slnx / .sln 解决方案";

	public IDelegateCommand ToggleCustomHideRulesCommand => field ??= new DelegateCommand(() => {
		IsCustomHideRulesEnabled = !IsCustomHideRulesEnabled;
	});

	public IDelegateCommand OpenNearestSolutionCommand => field ??= new DelegateCommand(() => {
		if (!string.IsNullOrEmpty(DetectedSolutionPath)) {
			if (DeveloperQuickToolsService.Instance.OpenSolutionInVisualStudio(DetectedSolutionPath)) {
				StatusMetricsText = $"正在打开解决方案: {Path.GetFileName(DetectedSolutionPath)}";
			} else {
				StatusMetricsText = $"无法打开解决方案: {DetectedSolutionPath}";
			}
		}
	}, () => CanOpenNearestSolution);

	public IDelegateCommand OpenInVsCodeCommand => field ??= new DelegateCommand(() => {
		if (!string.IsNullOrEmpty(CurrentLocalDirectoryPath)) {
			if (DeveloperQuickToolsService.Instance.OpenDirectoryInVsCode(CurrentLocalDirectoryPath)) {
				StatusMetricsText = $"已在 VS Code 中打开: {CurrentLocalDirectoryPath}";
			} else {
				StatusMetricsText = "无法启动 VS Code (未检测到 Code.exe 或 PATH 中的 code)";
			}
		}
	}, () => CanModifyCurrentDirectory);

	public string? CurrentLocalDirectoryPath => CurrentLocation.Kind == LocationKind.LocalPath ? CurrentLocation.Path : null;

	public bool CanModifyCurrentDirectory => CurrentLocation.Kind == LocationKind.LocalPath;

	public bool HasCurrentEntries => CurrentEntries is not null && CurrentEntries.Length > 0;

	public bool IsGroupingActive => GroupOptions.IsGrouped;

	public bool CanMutateSelectedItems {
		get {
			if (ActiveTab is null || ActiveTab.CurrentLocation.Kind != LocationKind.LocalPath) {
				return false;
			}
			List<FileEntry> selected = ActiveTab.SelectionModel.GetSelectedEntries(ActiveTab.Entries);
			if (selected.Count == 0) {
				return false;
			}
			foreach (FileEntry item in selected) {
				if (item.Kind == FileEntryKind.Drive || string.IsNullOrWhiteSpace(item.FullPath)) {
					return false;
				}
			}
			return true;
		}
	}

	public bool CanCopySelectedItems {
		get {
			if (ActiveTab is null) {
				return false;
			}
			if (ActiveTab.CurrentLocation.IsArchiveLocation) {
				return ActiveTab.SelectionModel.SelectedCount > 0;
			}
			return GetSelectedOperableEntries().Count > 0;
		}
	}

	public string RenameCommandBarTooltip =>
		ActiveSelectedCount > 1 ? "批量重命名... (Ctrl+M)" : "重命名 (F2)";

	public string? ResolveCommandBarTerminalDirectory() {
		if (ActiveTab is null || ActiveTab.CurrentLocation.IsArchiveLocation) {
			return null;
		}

		List<FileEntry> selected = ActiveTab.SelectionModel.GetSelectedEntries(ActiveTab.Entries);
		if (selected.Count > 0) {
			FileEntry primary = selected[0];
			int focusedIdx = ActiveTab.SelectionModel.FocusedIndex;
			if ((uint)focusedIdx < (uint)ActiveTab.Entries.Length && ActiveTab.SelectionModel.IsSelected(focusedIdx)) {
				primary = ActiveTab.Entries[focusedIdx];
			}

			string? candidate = primary.IsDirectoryLike
				? primary.FullPath
				: Path.GetDirectoryName(primary.FullPath);
			if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate)) {
				return candidate;
			}
		}

		if (!string.IsNullOrWhiteSpace(CurrentLocalDirectoryPath) && Directory.Exists(CurrentLocalDirectoryPath)) {
			return CurrentLocalDirectoryPath;
		}
		return null;
	}

	public bool CanOpenCommandBarTerminal => !string.IsNullOrEmpty(ResolveCommandBarTerminalDirectory());

	public bool CanCopyCommandBarPath {
		get {
			if (ActiveTab is null) {
				return false;
			}
			if (ActiveTab.SelectionModel.SelectedCount > 0) {
				return true;
			}
			return !string.IsNullOrWhiteSpace(ActiveTab.AddressText);
		}
	}

	public string? ResolveCommandBarQuickAccessPinTarget(out string? customAlias) {
		customAlias = null;
		if (ActiveTab is null || ActiveTab.CurrentLocation.IsArchiveLocation) {
			return null;
		}

		List<FileEntry> selected = ActiveTab.SelectionModel.GetSelectedEntries(ActiveTab.Entries);
		if (selected.Count == 1) {
			FileEntry single = selected[0];
			if (single.IsDirectoryLike
				&& single.Kind != FileEntryKind.Drive
				&& !string.IsNullOrWhiteSpace(single.FullPath)
				&& Directory.Exists(single.FullPath)) {
				if (ActiveTab.CurrentLocation.Kind == LocationKind.QuickAccess) {
					customAlias = single.Name;
				}
				return single.FullPath;
			}
		}

		if (CurrentLocation.Kind == LocationKind.LocalPath
			&& !CurrentLocation.IsDriveRoot
			&& !string.IsNullOrWhiteSpace(CurrentLocation.Path)
			&& Directory.Exists(CurrentLocation.Path)) {
			return CurrentLocation.Path;
		}
		return null;
	}

	public bool CanToggleCommandBarQuickAccessPin => !string.IsNullOrEmpty(ResolveCommandBarQuickAccessPinTarget(out _));

	public bool IsCommandBarQuickAccessPinned {
		get {
			string? target = ResolveCommandBarQuickAccessPinTarget(out _);
			return !string.IsNullOrEmpty(target) && QuickAccessService.Instance.IsPinned(target);
		}
	}

	public IconNameEnum CommandBarPinIcon =>
		IsCommandBarQuickAccessPinned ? IconNameEnum.Pin_Filled : IconNameEnum.Pin_Regular;

	public string CommandBarPinTooltip =>
		IsCommandBarQuickAccessPinned ? "从快速访问取消固定" : "固定到快速访问";

	public bool CanShowCommandBarProperties {
		get {
			if (ActiveTab is null || ActiveTab.CurrentLocation.IsArchiveLocation) {
				return false;
			}
			List<FileEntry> selected = ActiveTab.SelectionModel.GetSelectedEntries(ActiveTab.Entries);
			foreach (FileEntry item in selected) {
				if (!string.IsNullOrWhiteSpace(item.FullPath) && !ExplorerLocation.TryParseArchiveVirtualPath(item.FullPath, out _, out _)) {
					return true;
				}
			}
			return !string.IsNullOrWhiteSpace(CurrentLocalDirectoryPath);
		}
	}

	public IDelegateCommand CutSelectionCommand => field ??= new DelegateCommand(
		CutSelectionToClipboard,
		() => CanMutateSelectedItems || (ActiveTab?.CurrentLocation.IsArchiveLocation == true && ActiveTab.SelectionModel.SelectedCount > 0)
	);

	public IDelegateCommand CopySelectionCommand => field ??= new DelegateCommand(
		CopySelectionToClipboard,
		() => CanCopySelectedItems
	);

	public IDelegateCommand PasteCommandBarCommand => field ??= new DelegateCommand(
		() => _ = PasteOrSmartJumpFromClipboardAsync(),
		() => CanModifyCurrentDirectory
	);

	public IDelegateCommand RenameOrBatchRenameCommand => field ??= new DelegateCommand(() => {
		if (ActiveSelectedCount > 1) {
			_ = ShowBatchRenameForSelectionAsync();
		} else {
			RequestRenameSelectedEntry();
		}
	}, () => CanMutateSelectedItems);

	public IDelegateCommand DeleteSelectionCommand => field ??= new DelegateCommand(
		() => _ = DeleteSelectionAsync(permanent: false),
		() => CanMutateSelectedItems
	);

	public IDelegateCommand OpenCommandBarTerminalCommand => field ??= new DelegateCommand(() => {
		string? dir = ResolveCommandBarTerminalDirectory();
		if (!string.IsNullOrEmpty(dir)) {
			OpenTerminalAt(dir, TerminalKind.AutoPreferred);
		}
	}, () => CanOpenCommandBarTerminal);

	public IDelegateCommand CopyCommandBarPathCommand => field ??= new DelegateCommand(
		CopySelectedPathsAsText,
		() => CanCopyCommandBarPath
	);

	public IDelegateCommand ToggleCommandBarQuickAccessPinCommand => field ??= new DelegateCommand(() => {
		string? target = ResolveCommandBarQuickAccessPinTarget(out string? customAlias);
		if (!string.IsNullOrEmpty(target)) {
			ToggleQuickAccessPin(target, customAlias);
		}
	}, () => CanToggleCommandBarQuickAccessPin);

	public IDelegateCommand ShowCommandBarPropertiesCommand => field ??= new DelegateCommand(
		ShowPropertiesForSelectedOrCurrent,
		() => CanShowCommandBarProperties
	);

	private void RaiseCommandBarContextualStateChanged() {
		RaisePropertyChanged(nameof(HasCurrentEntries));
		RaisePropertyChanged(nameof(IsGroupingActive));
		RaisePropertyChanged(nameof(CanMutateSelectedItems));
		RaisePropertyChanged(nameof(CanCopySelectedItems));
		RaisePropertyChanged(nameof(RenameCommandBarTooltip));
		RaisePropertyChanged(nameof(CanOpenCommandBarTerminal));
		RaisePropertyChanged(nameof(CanCopyCommandBarPath));
		RaisePropertyChanged(nameof(CanToggleCommandBarQuickAccessPin));
		RaisePropertyChanged(nameof(IsCommandBarQuickAccessPinned));
		RaisePropertyChanged(nameof(CommandBarPinIcon));
		RaisePropertyChanged(nameof(CommandBarPinTooltip));
		RaisePropertyChanged(nameof(CanShowCommandBarProperties));
		CutSelectionCommand.RaiseCanExecuteChanged();
		CopySelectionCommand.RaiseCanExecuteChanged();
		PasteCommandBarCommand.RaiseCanExecuteChanged();
		RenameOrBatchRenameCommand.RaiseCanExecuteChanged();
		DeleteSelectionCommand.RaiseCanExecuteChanged();
		OpenCommandBarTerminalCommand.RaiseCanExecuteChanged();
		CopyCommandBarPathCommand.RaiseCanExecuteChanged();
		ToggleCommandBarQuickAccessPinCommand.RaiseCanExecuteChanged();
		ShowCommandBarPropertiesCommand.RaiseCanExecuteChanged();
	}

	public bool CanUndoFileOperation {
		get => GetProperty(() => CanUndoFileOperation);
		private set => SetProperty(() => CanUndoFileOperation, value);
	}

	public bool CanRedoFileOperation {
		get => GetProperty(() => CanRedoFileOperation);
		private set => SetProperty(() => CanRedoFileOperation, value);
	}

	public string UndoOperationTooltip {
		get => GetProperty(() => UndoOperationTooltip);
		private set => SetProperty(() => UndoOperationTooltip, value);
	}

	public string RedoOperationTooltip {
		get => GetProperty(() => RedoOperationTooltip);
		private set => SetProperty(() => RedoOperationTooltip, value);
	}

	public string CurrentTabTitle {
		get => GetProperty(() => CurrentTabTitle);
		private set {
			if (SetProperty(() => CurrentTabTitle, value)) {
				RaisePropertyChanged(nameof(TitleName));
			}
		}
	}

	public bool CanGoBack {
		get => GetProperty(() => CanGoBack);
		private set => SetProperty(() => CanGoBack, value);
	}

	public bool CanGoForward {
		get => GetProperty(() => CanGoForward);
		private set => SetProperty(() => CanGoForward, value);
	}

	public bool CanGoUp {
		get => GetProperty(() => CanGoUp);
		private set {
			if (SetProperty(() => CanGoUp, value)) {
				RaiseEmptyOverlayPropertiesChanged();
			}
		}
	}

	public FileEntry[] CurrentEntries {
		get => GetProperty(() => CurrentEntries);
		private set {
			if (SetProperty(() => CurrentEntries, value)) {
				RaiseEmptyOverlayPropertiesChanged();
				RaiseCommandBarContextualStateChanged();
			}
		}
	}

	public FileEntryGroupSection[] CurrentGroupSections {
		get => GetProperty(() => CurrentGroupSections) ?? [];
		private set => SetProperty(() => CurrentGroupSections, value);
	}

	public FileGroupOptions GroupOptions {
		get => GetProperty(() => GroupOptions);
		private set {
			if (SetProperty(() => GroupOptions, value)) {
				RaisePropertyChanged(nameof(ViewModeToggleTooltip));
				RaisePropertyChanged(nameof(IsGroupingActive));
			}
		}
	}

	public FileSelectionModel ActiveSelectionModel {
		get => GetProperty(() => ActiveSelectionModel);
		private set => SetProperty(() => ActiveSelectionModel, value);
	}

	public FileSortOptions SortOptions {
		get => GetProperty(() => SortOptions);
		private set {
			if (SetProperty(() => SortOptions, value)) {
				RaisePropertyChanged(nameof(IsDetailsBranchTreeIndentEnabled));
			}
		}
	}

	public string EmptyMessage {
		get => GetProperty(() => EmptyMessage);
		private set {
			if (SetProperty(() => EmptyMessage, value)) {
				RaiseEmptyOverlayPropertiesChanged();
			}
		}
	}

	public bool IsErrorState {
		get => GetProperty(() => IsErrorState);
		private set {
			if (SetProperty(() => IsErrorState, value)) {
				RaiseEmptyOverlayPropertiesChanged();
			}
		}
	}

	private bool IsEmptyBecauseCustomHide =>
		IsCustomHideRulesEnabled
		&& ActiveTab is not null
		&& ActiveTab.UnfilteredEntries.Length > 0
		&& (CurrentEntries is null || CurrentEntries.Length == 0)
		&& !IsErrorState
		&& !HasActiveFilterOrSearch;

	public bool IsEmptyOverlayLoading =>
		((IsBranchViewActive && (IsBranchScanning || IsBranchProcessing)) || IsSearchRunning)
		&& (CurrentEntries is null || CurrentEntries.Length == 0);

	public Visibility EmptyOverlaySpinnerVisibility =>
		IsEmptyOverlayLoading ? Visibility.Visible : Visibility.Collapsed;

	public Visibility EmptyOverlayStaticIconVisibility =>
		IsEmptyOverlayLoading ? Visibility.Collapsed : Visibility.Visible;

	public Visibility EmptyOverlayVisibility =>
		ActiveTab?.IsGitWorkbenchTab != true
		&& ActiveTab?.IsPluginWorkbenchTab != true
		&& (CurrentEntries is null || CurrentEntries.Length == 0)
		&& (IsEmptyOverlayLoading || (!string.IsNullOrEmpty(EmptyMessage) && !string.Equals(EmptyMessage, "正在加载...", StringComparison.Ordinal)))
			? Visibility.Visible
			: Visibility.Collapsed;

	public IconNameEnum EmptyOverlayIcon => IsErrorState
		? IconNameEnum.Warning_Regular
		: (IsDedicatedSearchTab
			? IconNameEnum.Search_Regular
			: (HasActiveFilterOrSearch || IsEmptyBecauseCustomHide
				? IconNameEnum.Filter_Regular
				: IconNameEnum.FolderOpen_Regular));

	public bool IsEmptyOverlayError => IsErrorState;

	private bool HasDedicatedSearchInputOrFilters =>
		!string.IsNullOrWhiteSpace(ActiveQueryText)
		|| ActiveSearchFilterProfile.HasActiveFilters
		|| !string.IsNullOrWhiteSpace(FilterOrSearchBadgeText);

	public string EmptyPrimaryActionLabel {
		get {
			if (IsEmptyOverlayLoading) {
				return IsSearchRunning ? "停止搜索" : (IsBranchScanning ? "停止扫描" : string.Empty);
			}
			if (IsErrorState) {
				return CanGoUp ? "返回上级" : "转到此电脑";
			}
			if (IsDedicatedSearchTab) {
				if (IsSearchRunning) {
					return "停止搜索";
				}
				return HasDedicatedSearchInputOrFilters ? "清空搜索条件" : string.Empty;
			}
			if (HasActiveFilterOrSearch) {
				return IsSearchRunning ? "停止搜索" : "清除过滤条件";
			}
			if (IsEmptyBecauseCustomHide) {
				return "暂停自定义隐藏规则";
			}
			return CanModifyCurrentDirectory ? "新建文件夹" : string.Empty;
		}
	}

	public Visibility EmptyPrimaryActionVisibility =>
		!string.IsNullOrEmpty(EmptyPrimaryActionLabel) ? Visibility.Visible : Visibility.Collapsed;

	public IDelegateCommand EmptyPrimaryActionCommand => field ??= new DelegateCommand(() => {
		if (IsEmptyOverlayLoading) {
			if (IsSearchRunning) {
				StopActiveSearch();
			} else {
				_ = StopActiveBranchScan();
			}
			return;
		}
		if (IsErrorState) {
			if (CanGoUp) {
				GoUp();
			} else {
				_ = NavigateActiveTabAsync(ExplorerLocation.ThisPc, recordHistory: true, syncTree: true);
			}
			return;
		}
		if (IsDedicatedSearchTab) {
			if (IsSearchRunning) {
				StopActiveSearch();
			} else {
				ActiveSearchFilterProfile = RecursiveSearchFilterProfile.Default;
				ClearFilterOrExitSearch();
			}
			return;
		}
		if (HasActiveFilterOrSearch) {
			ClearFilterOrExitSearch();
			return;
		}
		if (IsEmptyBecauseCustomHide) {
			IsCustomHideRulesEnabled = false;
			return;
		}
		if (CanModifyCurrentDirectory) {
			NewFolderCommand.Execute(null);
		}
	});

	public string EmptySecondaryActionLabel => IsErrorState && CanGoUp ? "转到此电脑" : string.Empty;

	public Visibility EmptySecondaryActionVisibility =>
		IsErrorState && CanGoUp ? Visibility.Visible : Visibility.Collapsed;

	public IDelegateCommand EmptySecondaryActionCommand => field ??= new DelegateCommand(() => {
		_ = NavigateActiveTabAsync(ExplorerLocation.ThisPc, recordHistory: true, syncTree: true);
	});

	private void RaiseEmptyOverlayPropertiesChanged() {
		RaisePropertyChanged(nameof(IsEmptyOverlayLoading));
		RaisePropertyChanged(nameof(EmptyOverlaySpinnerVisibility));
		RaisePropertyChanged(nameof(EmptyOverlayStaticIconVisibility));
		RaisePropertyChanged(nameof(EmptyOverlayVisibility));
		RaisePropertyChanged(nameof(EmptyOverlayIcon));
		RaisePropertyChanged(nameof(IsEmptyOverlayError));
		RaisePropertyChanged(nameof(EmptyPrimaryActionLabel));
		RaisePropertyChanged(nameof(EmptyPrimaryActionVisibility));
		RaisePropertyChanged(nameof(EmptySecondaryActionLabel));
		RaisePropertyChanged(nameof(EmptySecondaryActionVisibility));
	}

	public int ListFontSize {
		get => GetProperty(() => ListFontSize);
		private set {
			if (SetProperty(() => ListFontSize, value)) {
				RaisePropertyChanged(nameof(ViewSizeStatusText));
				RaisePropertyChanged(nameof(ViewSizeStatusShortText));
			}
		}
	}

	public bool ShowHiddenItems {
		get => GetProperty(() => ShowHiddenItems);
		private set {
			if (SetProperty(() => ShowHiddenItems, value)) {
				RaisePropertyChanged(nameof(HiddenToggleIcon));
				RaisePropertyChanged(nameof(HiddenToggleTooltip));
			}
		}
	}

	public IconNameEnum HiddenToggleIcon => ShowHiddenItems ? IconNameEnum.Eye_Regular : IconNameEnum.EyeOff_Regular;

	public string HiddenToggleTooltip => ShowHiddenItems
		? "已显示隐藏项目"
		: "已隐藏隐藏项目";

	public string StatusSummaryText {
		get => GetProperty(() => StatusSummaryText);
		private set => SetProperty(() => StatusSummaryText, value);
	}

	public string SelectionSummaryText {
		get => GetProperty(() => SelectionSummaryText);
		private set {
			if (SetProperty(() => SelectionSummaryText, value)) {
				RaisePropertyChanged(nameof(HasSelectionSummary));
			}
		}
	}

	public bool HasSelectionSummary => !string.IsNullOrEmpty(SelectionSummaryText);

	public string ActiveQueryText {
		get => GetProperty(() => ActiveQueryText) ?? string.Empty;
		set {
			if (SetProperty(() => ActiveQueryText, value)) {
				if (!suppressWorkspaceSync && ActiveTab is not null) {
					ActiveTab.PendingSearchInputText = value;
				}
				RaisePropertyChanged(nameof(ActiveHighlightFilterQuery));
				RaisePropertyChanged(nameof(ActiveHighlightMatcher));
				RaiseSearchWorkbenchValidationProperties();
				if (IsDedicatedSearchTab) {
					RaiseEmptyOverlayPropertiesChanged();
				}
			}
		}
	}

	public string ActiveHighlightFilterQuery => HasActiveFilterOrSearch ? ActiveQueryText : string.Empty;

	public FileQueryMatcher ActiveHighlightMatcher {
		get {
			if (!HasActiveFilterOrSearch) {
				return FileQueryMatcher.Empty;
			}
			if (IsShowingSearchResults || IsSearchRunning) {
				return ActiveTab?.ActiveSearchMatcher ?? FileQueryMatcher.Empty;
			}
			string q = ActiveQueryText;
			return string.IsNullOrWhiteSpace(q) ? FileQueryMatcher.Empty : new FileQueryMatcher(q);
		}
	}

	public RecursiveSearchFilterProfile ActiveSearchFilterProfile {
		get => GetProperty(() => ActiveSearchFilterProfile) ?? RecursiveSearchFilterProfile.Default;
		set {
			RecursiveSearchFilterProfile next = value ?? RecursiveSearchFilterProfile.Default;
			if (SetProperty(() => ActiveSearchFilterProfile, next)) {
				if (!suppressWorkspaceSync && ActiveTab is not null) {
					ActiveTab.SearchFilterProfile = next;
					ActiveTab.RefreshTabVisualIdentity();
					CurrentTabTitle = ActiveTab.Title;
				}
				RaisePropertyChanged(nameof(ActiveHighlightMatcher));
				RaiseSearchWorkbenchProperties();
				RefreshContextBanner();
			}
		}
	}

	public string TypeAheadStatusText {
		get => GetProperty(() => TypeAheadStatusText) ?? string.Empty;
		private set {
			if (SetProperty(() => TypeAheadStatusText, value)) {
				RaisePropertyChanged(nameof(HasTypeAheadStatus));
			}
		}
	}

	public bool IsTypeAheadNoMatch {
		get => GetProperty(() => IsTypeAheadNoMatch);
		private set => SetProperty(() => IsTypeAheadNoMatch, value);
	}

	public bool HasTypeAheadStatus => !string.IsNullOrEmpty(TypeAheadStatusText);

	public void UpdateTypeAheadStatus(string? query, bool hasMatch) {
		if (string.IsNullOrEmpty(query)) {
			IsTypeAheadNoMatch = false;
			TypeAheadStatusText = string.Empty;
			return;
		}
		IsTypeAheadNoMatch = !hasMatch;
		TypeAheadStatusText = hasMatch ? $"跳转: {query}" : $"跳转: {query}（无匹配）";
	}

	public bool IsRecursiveSearchMode {
		get => GetProperty(() => IsRecursiveSearchMode);
		set {
			if (SetProperty(() => IsRecursiveSearchMode, value)) {
				if (!suppressWorkspaceSync && ActiveTab is not null) {
					ActiveTab.IsRecursiveSearchMode = value;
					if (value && !ActiveTab.IsShowingSearchResults && !string.IsNullOrEmpty(ActiveTab.FilterOrSearchQuery)) {
						ClearLocalFilterWhenEnteringRecursiveMode(ActiveTab);
					}
				}
				RaisePropertyChanged(nameof(ActiveHighlightMatcher));
			}
		}
	}

	public bool IsSearchRunning {
		get => GetProperty(() => IsSearchRunning);
		private set {
			if (SetProperty(() => IsSearchRunning, value)) {
				RaisePropertyChanged(nameof(HasActiveFilterOrSearch));
				RaisePropertyChanged(nameof(ActiveHighlightFilterQuery));
				RaisePropertyChanged(nameof(ActiveHighlightMatcher));
				RaisePropertyChanged(nameof(StatusFilterActionLabel));
				RaisePropertyChanged(nameof(IsSearchBannerBusy));
				RaisePropertyChanged(nameof(SearchBannerSpinnerVisibility));
				RaisePropertyChanged(nameof(ContextBannerStaticIconVisibility));
				RaiseSearchWorkbenchProperties();
				RaiseEmptyOverlayPropertiesChanged();
			}
		}
	}

	public bool IsShowingSearchResults {
		get => GetProperty(() => IsShowingSearchResults);
		private set {
			if (SetProperty(() => IsShowingSearchResults, value)) {
				RaisePropertyChanged(nameof(HasActiveFilterOrSearch));
				RaisePropertyChanged(nameof(ActiveHighlightFilterQuery));
				RaisePropertyChanged(nameof(ActiveHighlightMatcher));
				RaisePropertyChanged(nameof(StatusFilterActionLabel));
				RaiseEmptyOverlayPropertiesChanged();
			}
		}
	}

	public string? CurrentSearchRootPath {
		get => GetProperty(() => CurrentSearchRootPath);
		private set => SetProperty(() => CurrentSearchRootPath, value);
	}

	public string FilterOrSearchBadgeText {
		get => GetProperty(() => FilterOrSearchBadgeText) ?? string.Empty;
		private set {
			if (SetProperty(() => FilterOrSearchBadgeText, value)) {
				RaisePropertyChanged(nameof(HasFilterOrSearchBadge));
				RaisePropertyChanged(nameof(HasActiveFilterOrSearch));
				RaisePropertyChanged(nameof(ActiveHighlightFilterQuery));
				RaisePropertyChanged(nameof(ActiveHighlightMatcher));
				RaisePropertyChanged(nameof(StatusFilterActionLabel));
				RaiseEmptyOverlayPropertiesChanged();
			}
		}
	}

	public bool HasFilterOrSearchBadge => !string.IsNullOrEmpty(FilterOrSearchBadgeText);

	public bool HasActiveFilterOrSearch => IsShowingSearchResults || IsSearchRunning || HasFilterOrSearchBadge;

	public string StatusFilterActionLabel => IsSearchRunning
		? "停止搜索"
		: (IsDedicatedSearchTab
			? "清空搜索"
			: (IsShowingSearchResults ? "退出搜索" : "清空过滤"));

	public string StatusMetricsText {
		get => GetProperty(() => StatusMetricsText);
		private set {
			if (SetProperty(() => StatusMetricsText, value)) {
				RaisePropertyChanged(nameof(StatusMetricsVisibility));
			}
		}
	}

	public Visibility StatusMetricsVisibility =>
		string.IsNullOrWhiteSpace(StatusMetricsText) ? Visibility.Collapsed : Visibility.Visible;

	public string CurrentThemeLabel {
		get => GetProperty(() => CurrentThemeLabel);
		private set => SetProperty(() => CurrentThemeLabel, value);
	}

	public int OpenWindowCount {
		get => GetProperty(() => OpenWindowCount);
		private set {
			if (SetProperty(() => OpenWindowCount, value)) {
				RaisePropertyChanged(nameof(MultiWindowCountVisibility));
			}
		}
	}

	public Visibility MultiWindowCountVisibility => OpenWindowCount > 1 ? Visibility.Visible : Visibility.Collapsed;

	public Func<(double Horizontal, double Vertical)>? QueryCurrentScrollOffsets { get; set; }

	public Func<nint>? QueryOwnerHwnd { get; set; }

	public Func<double>? QueryPixelsPerDip { get; set; }

	public Func<bool>? QueryIsUserInteracting { get; set; }

	public Func<FileDropRequest, DragDropConfirmChoice>? ConfirmFileDropCallback { get; set; }

	public event Action<double, double>? ApplyScrollOffsetsRequested;

	public event Action<int>? ScrollRowIntoViewRequested;

	public event Action<string>? RequestInlineRenameForPath;

	public event Action? CancelInlineRenameRequested;

	public event Action<int>? ActiveTabIndexChanged;

	public MainWindowViewModel() : this(initialTabs: [new ExplorerTabViewModel(ExplorerLocation.ThisPc)], activeIndex: 0, autoPersistSession: false, selectionMemory: null) {
	}

	public MainWindowViewModel(IFolderSelectionMemoryService? selectionMemory) : this(initialTabs: [new ExplorerTabViewModel(ExplorerLocation.ThisPc)], activeIndex: 0, autoPersistSession: false, selectionMemory: selectionMemory) {
	}

	private MainWindowViewModel(
		IReadOnlyList<ExplorerTabViewModel> initialTabs,
		int activeIndex,
		bool autoPersistSession,
		IFolderSelectionMemoryService? selectionMemory = null
	) {
		this.autoPersistSession = autoPersistSession;
		this.selectionMemory = selectionMemory ?? (autoPersistSession ? FolderSelectionMemoryService.Instance : new FolderSelectionMemoryService(backingFilePath: null));
		directoryWatcher = new ActiveDirectoryWatchController(OnDirectoryWatchBatchFromBackground);
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		ExplorerSessionModel session = ExplorerSessionService.Instance.Model;

		// 首次升级迁移：若全局默认目录列布局尚未记录快照但旧版会话保存了自定义列宽，将其平滑继承为默认目录列布局
		if (settings.DefaultDirectoryView.Columns.Count == 0 && session.DirectoryColumns.Count > 0) {
			settings.DefaultDirectoryView.Columns = FolderViewProfileService.CloneColumnSnapshots(session.DirectoryColumns);
		}
		if (settings.DefaultThisPcView.Columns.Count == 0 && session.ThisPcColumns.Count > 0) {
			settings.DefaultThisPcView.Columns = FolderViewProfileService.CloneColumnSnapshots(session.ThisPcColumns);
		}

		suppressColumnMutationTracking = true;
		ColumnLayout.ApplySnapshots(
			settings.DefaultDirectoryView.Columns.Count > 0 ? settings.DefaultDirectoryView.Columns : session.DirectoryColumns,
			settings.DefaultThisPcView.Columns.Count > 0 ? settings.DefaultThisPcView.Columns : session.ThisPcColumns,
			session.SearchResultColumns,
			session.BranchViewColumns
		);
		suppressColumnMutationTracking = false;
		ColumnLayout.LayoutChanged += OnColumnLayoutChanged;
		PreviewPane.DockPosition = settings.PreviewPaneDockPosition;
		PreviewPane.SyncDefaultWordWrapFromSettings();
		PreviewPane.AttachCloseHandler(() => IsPreviewPaneOpen = false);
		PreviewPane.AttachDockPositionToggleHandler(TogglePreviewPaneDockPosition);
		PreviewPane.AttachStatusNotificationHandler(msg => StatusMetricsText = msg);
		PreviewPane.GitSubPane.AttachHandlers(
			onOpenWorkbench: repoRoot => OpenGitWorkbench(repoRoot),
			onStatusMessage: ReportStatusMessage,
			onConfirmDiscard: msg => MessageBoxService.ShowYesNoQuestion(msg)
		);
		if (autoPersistSession && session.IsPreviewPaneOpen) {
			PreviewPane.IsOpen = true;
		}

		CurrentEntries = [];
		CurrentGroupSections = [];
		ActiveSelectionModel = fallbackSelectionModel;
		SortOptions = FileSortOptions.Default;
		GroupOptions = FileGroupOptions.None;
		EmptyMessage = "正在加载...";
		IsErrorState = false;
		ListFontSize = NormalizeEvenFontSize(settings.DefaultDirectoryView.ListFontSize);
		ThumbnailCardSize = ThumbnailSizePresetModel.ClampDimension(settings.DefaultDirectoryView.ThumbnailCardSize);
		ThumbnailCardHeight = ThumbnailSizePresetModel.ResolveHeight(
			settings.DefaultDirectoryView.ThumbnailCardSize,
			settings.DefaultDirectoryView.ThumbnailCardHeight
		);
		WaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(settings.DefaultDirectoryView.WaterfallBaseSize);
		CurrentWaterfallOrientation = Enum.IsDefined(settings.DefaultDirectoryView.WaterfallOrientation)
			? settings.DefaultDirectoryView.WaterfallOrientation
			: settings.WaterfallOrientation;
		CurrentWaterfallLabelMode = Enum.IsDefined(settings.DefaultDirectoryView.WaterfallLabelMode)
			? settings.DefaultDirectoryView.WaterfallLabelMode
			: settings.WaterfallLabelMode;
		CurrentThumbnailStretchMode = Enum.IsDefined(settings.DefaultDirectoryView.ThumbnailStretchMode)
			? settings.DefaultDirectoryView.ThumbnailStretchMode
			: settings.ThumbnailStretchMode;
		ColumnLayout.SyncHashColumnHeader(settings.PreferredHashAlgorithm);
		ShowHiddenItems = settings.ShowHiddenItems;
		compiledCustomHideFilter = CompiledCustomHideFilter.Compile(settings.CustomHideRules);
		SetProperty(() => IsCustomHideRulesEnabled, settings.EnableCustomHideRules);
		SetProperty(() => ShowTopmostButtonInTitleBar, settings.ShowTopmostButtonInTitleBar);
		CurrentGitSnapshot = GitRepositorySnapshot.NotARepository;
		StatusSummaryText = "正在加载...";
		SelectionSummaryText = string.Empty;
		StatusMetricsText = string.Empty;

		UpdateThemeLabel();
		UpdateWindowCount();
		SyncUndoRedoStateFromService();

		suppressSessionAutoSave = true;
		foreach (ExplorerTabViewModel tab in initialTabs) {
			Tabs.Add(tab);
		}
		if (Tabs.Count == 0) {
			Tabs.Add(new ExplorerTabViewModel(ExplorerLocation.ThisPc));
		}

		int clampedActive = Math.Clamp(activeIndex, 0, Tabs.Count - 1);
		ActivateTabCore(Tabs[clampedActive], triggerLoadIfNeeded: false, syncTree: false);
		suppressSessionAutoSave = false;

		ThemeManager.Instance.ThemeChanged += OnThemeChanged;
		ExplorerWindowManager.Instance.WindowsChanged += OnWindowsChanged;
		FileOperationService.Instance.UndoHistoryChanged += OnUndoHistoryChanged;
		FolderSizeService.Instance.CacheUpdated += OnFolderSizeOrDisplaySettingsChanged;
		FileExtendedMetadataService.Instance.MetadataUpdated += OnExtendedMetadataUpdated;
		NtfsIndexClientService.Instance.IndexOrStatusChanged += OnNtfsIndexOrStatusChanged;
		AppSettingsService.Instance.SettingsChanged += OnFolderSizeOrDisplaySettingsChanged;
		FileIconService.Instance.NativeIconsLoaded += OnNativeIconsLoaded;
		ThumbnailCacheService.Instance.PreGenerationProgressChanged += OnThumbnailPreGenerationProgressChanged;
		KeyboardShortcutService.Instance.ShortcutsChanged += OnShortcutsChanged;
		RecycleBinService.Instance.Changed += OnRecycleBinServiceChanged;
		GitWorkbenchService.Instance.RepositoryMutated += OnGitRepositoryMutated;
		PluginManagerService.Instance.ColumnValuesUpdated += OnPluginColumnValuesUpdated;
		PluginManagerService.Instance.PluginsChanged += OnPluginsChanged;
		PluginManagerService.Instance.AttachUiBridge(new WindowPluginHostUiBridge(this));
	}

	public static MainWindowViewModel CreateForInitialSession(string? startupCliPath) {
		ExplorerSessionModel session = ExplorerSessionService.Instance.Model;
		List<ExplorerTabViewModel> restoredTabs = [];

		foreach (TabSessionItemModel saved in session.Tabs) {
			ExplorerLocation loc = ResolveInputToDirectoryLocation(saved.Path, out _);
			FileSortOptions sort = new(saved.SortColumn, saved.SortAscending, FoldersFirst: true);
			int restoredThumbW = ThumbnailSizePresetModel.ClampDimension(saved.ThumbnailCardSize > 0 ? saved.ThumbnailCardSize : ThumbnailSizePresetModel.DefaultWidth);
			ExplorerTabViewModel restoredTab = new(loc, saved.IsLocked, sort, saved.ViewMode) {
				GroupOptions = new FileGroupOptions(saved.GroupBy, saved.GroupAscending),
				ThumbnailCardSize = restoredThumbW,
				ThumbnailCardHeight = ThumbnailSizePresetModel.ResolveHeight(restoredThumbW, saved.ThumbnailCardHeight),
				WaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(saved.WaterfallBaseSize),
				WaterfallOrientation = Enum.IsDefined(saved.WaterfallOrientation) ? saved.WaterfallOrientation : WaterfallOrientation.Horizontal,
				WaterfallLabelMode = Enum.IsDefined(saved.WaterfallLabelMode) ? saved.WaterfallLabelMode : WaterfallLabelMode.HoverOverlay,
				ThumbnailStretchMode = Enum.IsDefined(saved.ThumbnailStretchMode) ? saved.ThumbnailStretchMode : ThumbnailStretchMode.UniformToFill,
				HasExplicitWaterfallOptionsOverride = saved.HasExplicitWaterfallOptionsOverride,
				HasExplicitThumbnailStretchOverride = saved.HasExplicitThumbnailStretchOverride,
				HasAdHocViewTweaks = saved.HasAdHocViewTweaks,
				ListFontSize = NormalizeEvenFontSize(saved.ListFontSize > 0 ? saved.ListFontSize : 14),
				CustomTitle = saved.CustomTitle,
			};
			if (saved.IsBranchViewActive && (loc.Kind == LocationKind.LocalPath || loc.IsArchiveLocation)) {
				restoredTab.IsBranchViewActive = true;
				restoredTab.BranchRootLocation = loc;
				restoredTab.SearchRootPath = loc.AddressText;
				restoredTab.BranchIncludeFolders = saved.BranchIncludeFolders;
				restoredTab.BranchIncludeFoldersUserOverride = true;
				restoredTab.BranchMaxDepth = Math.Max(0, saved.BranchMaxDepth);
				restoredTab.BranchIncludeArchives = saved.BranchIncludeArchives && loc.Kind == LocationKind.LocalPath;
				restoredTab.LastProfileLocation = loc;
				if (session.BranchViewColumns.Count > 0) {
					restoredTab.BranchColumnSnapshots = FolderViewProfileService.CloneColumnSnapshots(session.BranchViewColumns);
				}
				ResolvedFolderViewProfile res = FolderViewProfileService.Instance.ResolveProfile(loc);
				restoredTab.MatchedFolderViewRuleId = res.MatchedRule?.Id;
				restoredTab.MatchedFolderViewRuleTitle = res.MatchedRule?.GetDisplayTitle();
				restoredTab.RefreshTabVisualIdentity();
			} else if (saved.HasAdHocViewTweaks && !saved.IsDedicatedSearchTab) {
				restoredTab.LastProfileLocation = loc;
				ResolvedFolderViewProfile res = FolderViewProfileService.Instance.ResolveProfile(loc);
				restoredTab.MatchedFolderViewRuleId = res.MatchedRule?.Id;
				restoredTab.MatchedFolderViewRuleTitle = res.MatchedRule?.GetDisplayTitle();
			}
			if (saved.IsDedicatedSearchTab) {
				string restoredQuery = (saved.SearchQuery ?? string.Empty).Trim();
				RecursiveSearchFilterProfile restoredProfile = saved.SearchFilterProfile ?? RecursiveSearchFilterProfile.Default;
				string restoredRoot = !string.IsNullOrWhiteSpace(saved.SearchRootPath)
					? saved.SearchRootPath
					: (loc.IsArchiveLocation ? loc.AddressText : loc.Path);
				restoredTab.IsDedicatedSearchTab = true;
				restoredTab.IsRecursiveSearchMode = true;
				restoredTab.IsShowingSearchResults = true;
				restoredTab.HasLoadedOnce = true;
				restoredTab.SearchRootPath = restoredRoot;
				restoredTab.FilterOrSearchQuery = restoredQuery;
				restoredTab.PendingSearchInputText = restoredQuery;
				restoredTab.SearchFilterProfile = restoredProfile;
				restoredTab.LastExecutedSearchFilterProfile = restoredProfile;
				restoredTab.IsSearchWorkbenchExpanded = saved.IsSearchWorkbenchExpanded
					|| (restoredQuery.Length == 0 && !restoredProfile.CanRunWithoutNameQuery);
				restoredTab.EmptyMessage = (restoredQuery.Length > 0 || restoredProfile.CanRunWithoutNameQuery)
					? "按回车或点击「重新搜索」执行上次保存的搜索"
					: "输入关键词或选择筛选条件后按回车开始搜索";
				restoredTab.StatusSummaryText = (restoredQuery.Length > 0 || restoredProfile.CanRunWithoutNameQuery)
					? "待重新搜索"
					: "待输入搜索条件";
				restoredTab.RefreshTabVisualIdentity();
			}
			if (saved.ExpandedTreePaths is not null
				|| saved.ExpandedQuickAccessTreePaths is not null
				|| !string.IsNullOrWhiteSpace(saved.TreeSelectedPath)
				|| saved.TreeSelectedInQuickAccess
				|| saved.TreeQuickAccessExpanded is not null
				|| saved.TreeThisPcExpanded is not null
				|| saved.TreeVerticalScrollOffset > 0.0) {
				ExplorerLocation snapshotSelLoc = !string.IsNullOrWhiteSpace(saved.TreeSelectedPath)
					? ResolveInputToDirectoryLocation(saved.TreeSelectedPath, out _)
					: loc;
				restoredTab.PendingTreeSnapshot = new FolderTreeStateSnapshot(
					IsQuickAccessExpanded: saved.TreeQuickAccessExpanded ?? true,
					IsThisPcExpanded: saved.TreeThisPcExpanded ?? true,
					ExpandedLocalPaths: saved.ExpandedTreePaths ?? [],
					SelectedLocation: snapshotSelLoc,
					SelectedKind: null,
					VerticalScrollOffset: Math.Max(0.0, saved.TreeVerticalScrollOffset),
					ExpandedQuickAccessPaths: saved.ExpandedQuickAccessTreePaths ?? [],
					IsSelectedInQuickAccess: saved.TreeSelectedInQuickAccess
				);
			}
			restoredTabs.Add(restoredTab);
		}

		int activeIdx = session.ActiveTabIndex;

		if (!string.IsNullOrWhiteSpace(startupCliPath)) {
			ExplorerLocation cliLoc = ResolveInputToDirectoryLocation(startupCliPath, out _);
			int existingIdx = FindTabIndexByLocation(restoredTabs, cliLoc);
			if (existingIdx >= 0) {
				activeIdx = existingIdx;
			} else {
				restoredTabs.Add(new ExplorerTabViewModel(cliLoc));
				activeIdx = restoredTabs.Count - 1;
			}
		}

		if (restoredTabs.Count == 0) {
			restoredTabs.Add(new ExplorerTabViewModel(ExplorerLocation.ThisPc));
			activeIdx = 0;
		}

		return new MainWindowViewModel(restoredTabs, activeIdx, autoPersistSession: true);
	}

	public static MainWindowViewModel CreateSingleTab(string? initialPath) {
		ExplorerLocation loc = string.IsNullOrWhiteSpace(initialPath)
			? ExplorerLocation.ThisPc
			: ResolveInputToDirectoryLocation(initialPath, out _);
		return new MainWindowViewModel([new ExplorerTabViewModel(loc)], activeIndex: 0, autoPersistSession: false, selectionMemory: FolderSelectionMemoryService.Instance);
	}

	public static MainWindowViewModel CreateWithAdoptedTab(ExplorerTabViewModel adoptedTab) => new([adoptedTab], activeIndex: 0, autoPersistSession: false, selectionMemory: FolderSelectionMemoryService.Instance);

	protected override void LoadedOnce() {
		base.LoadedOnce();
		UpdateWindowCount();
		WindowService.Object.Closed += (_, _) => Dispose();

		_ = InitializeWorkspaceAsync();
	}

	public void Dispose() {
		if (isDisposed) {
			return;
		}
		isDisposed = true;

		directoryWatcher.Dispose();
		sharedTreeController.Dispose();
		PreviewPane.Dispose();
		CancellationTokenSource? prevGit = Interlocked.Exchange(ref gitStatusCts, null);
		if (prevGit is not null) {
			try {
				prevGit.Cancel();
			} catch {
			}
		}
		ColumnLayout.LayoutChanged -= OnColumnLayoutChanged;
		DetachActiveTabSubscriptions(ActiveTab);
		foreach (ExplorerTabViewModel tab in Tabs) {
			tab.Dispose();
		}
		ThemeManager.Instance.ThemeChanged -= OnThemeChanged;
		ExplorerWindowManager.Instance.WindowsChanged -= OnWindowsChanged;
		FileOperationService.Instance.UndoHistoryChanged -= OnUndoHistoryChanged;
		FolderSizeService.Instance.CacheUpdated -= OnFolderSizeOrDisplaySettingsChanged;
		FileExtendedMetadataService.Instance.MetadataUpdated -= OnExtendedMetadataUpdated;
		NtfsIndexClientService.Instance.IndexOrStatusChanged -= OnNtfsIndexOrStatusChanged;
		AppSettingsService.Instance.SettingsChanged -= OnFolderSizeOrDisplaySettingsChanged;
		FileIconService.Instance.NativeIconsLoaded -= OnNativeIconsLoaded;
		GitWorkbenchService.Instance.RepositoryMutated -= OnGitRepositoryMutated;
		PluginManagerService.Instance.ColumnValuesUpdated -= OnPluginColumnValuesUpdated;
		PluginManagerService.Instance.PluginsChanged -= OnPluginsChanged;
		ThumbnailCacheService.Instance.PreGenerationProgressChanged -= OnThumbnailPreGenerationProgressChanged;
		KeyboardShortcutService.Instance.ShortcutsChanged -= OnShortcutsChanged;
		RecycleBinService.Instance.Changed -= OnRecycleBinServiceChanged;
	}

	private void OnShortcutsChanged() {
		if (isDisposed) {
			return;
		}
		RaisePropertyChanged(nameof(LocateInTreeTooltip));
		RaisePropertyChanged(nameof(SidebarToggleTooltip));
		RaisePropertyChanged(nameof(RecentLocationsTooltip));
		RaisePropertyChanged(nameof(BranchToggleTooltip));
		SyncUndoRedoStateFromService();
	}

	private void OnThumbnailPreGenerationProgressChanged(ThumbnailPreGenProgress progress) {
		if (isDisposed) {
			return;
		}
		if (progress.IsRunning && progress.TotalCount > 0) {
			HasThumbnailPreGenProgress = true;
			ThumbnailPreGenStatusText = $"缩略图 {progress.CompletedCount:N0}/{progress.TotalCount:N0}";
		} else {
			HasThumbnailPreGenProgress = false;
			ThumbnailPreGenStatusText = string.Empty;
		}
	}

	private void OnRecycleBinServiceChanged() {
		if (isDisposed) {
			return;
		}
		System.Windows.Threading.Dispatcher? uiDisp = Application.Current?.Dispatcher;
		if (uiDisp is not null && !uiDisp.CheckAccess()) {
			_ = uiDisp.BeginInvoke(RefreshOpenRecycleBinTabs);
			return;
		}
		RefreshOpenRecycleBinTabs();
	}

	private void RefreshOpenRecycleBinTabs() {
		foreach (ExplorerTabViewModel tab in Tabs) {
			if (tab.CurrentLocation.Kind == LocationKind.RecycleBin) {
				tab.ApplyLocationMetadata(ExplorerLocation.RecycleBin);
				if (ReferenceEquals(tab, ActiveTab)) {
					_ = NavigateTabAsync(tab, ExplorerLocation.RecycleBin, recordHistory: false, syncTree: false);
				} else {
					tab.HasLoadedOnce = false;
				}
			}
		}
	}

	private async Task InitializeWorkspaceAsync() {
		if (AppSettingsService.Instance.Model.EnableNtfsMftIndex) {
			_ = EnsureNtfsIndexerConnectedOnStartupAsync();
		}
		await sharedTreeController.InitializeDrivesAsync();
		if (ActiveTab is not null) {
			ActiveTab.TreeController.SeedTopLevelFrom(sharedTreeController);
			if (ActiveTab.HasLoadedOnce) {
				SyncActiveTabStateToWorkspace(ActiveTab, syncTree: !IsIndependentTreePerTab || !ActiveTab.HasTreeSyncedOnce);
			} else {
				await NavigateTabAsync(ActiveTab, ActiveTab.CurrentLocation, recordHistory: false, syncTree: true, clearPendingTreeSnapshot: false);
			}
		}
	}

	public void HandleExternalPathRequest(string targetPath) {
		if (string.IsNullOrWhiteSpace(targetPath)) {
			return;
		}

		ExplorerLocation loc = ResolveInputToDirectoryLocation(targetPath, out string? fileToFocus);
		foreach (ExplorerTabViewModel existing in Tabs) {
			if (existing.CurrentLocation == loc) {
				ActivateTab(existing);
				if (!string.IsNullOrEmpty(fileToFocus)) {
					SelectEntryByFullPath(existing, fileToFocus, scrollIntoView: true);
				}
				return;
			}
		}

		_ = OpenNewTab(loc, activate: true, selectChildFullPath: fileToFocus);
	}

	#region 多标签生命周期管理

	public Action<ExplorerTabViewModel, Action>? AnimateTabCloseRequested { get; set; }

	public ExplorerTabViewModel OpenNewTab(
		ExplorerLocation location,
		bool activate = true,
		int? insertIndex = null,
		FileSortOptions? sortOptions = null,
		string? selectChildFullPath = null,
		ExplorerViewMode? viewMode = null,
		bool syncTreeOnLoad = true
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
			_ = NavigateTabAsync(created, location, recordHistory: false, selectChildFullPath: selectChildFullPath, syncTree: syncTreeOnLoad);
		} else {
			_ = NavigateTabAsync(created, location, recordHistory: false, selectChildFullPath: selectChildFullPath, syncTree: syncTreeOnLoad);
		}

		SaveTabsAndColumnsToSession();
		return created;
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
			StatusMetricsText = $"已在目录树定位：{located.Title}";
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
		if (ActiveTab is not null && !ReferenceEquals(ActiveTab, tab)) {
			previousActiveTabId = ActiveTab.Id;
		}
		CancelInlineRenameRequested?.Invoke();
		CaptureOutgoingScrollOffsets();
		RecordTabSelectionMemory(ActiveTab);
		DetachActiveTabSubscriptions(ActiveTab);

		foreach (ExplorerTabViewModel item in Tabs) {
			item.IsActive = ReferenceEquals(item, tab);
		}

		ActiveTab = tab;
		AttachActiveTabSubscriptions(tab);
		RaisePropertyChanged(nameof(TreeController));

		bool effectiveSyncTree = syncTree && (!IsIndependentTreePerTab || !tab.HasTreeSyncedOnce);
		if (triggerLoadIfNeeded && !tab.HasLoadedOnce) {
			SyncActiveTabHeaderOnly(tab);
			_ = NavigateTabAsync(tab, tab.CurrentLocation, recordHistory: false, syncTree: true, clearPendingTreeSnapshot: false);
		} else {
			SyncActiveTabStateToWorkspace(tab, effectiveSyncTree);
		}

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
			StatusMetricsText = "标签页已锁定";
			return;
		}

		int liveTabCount = 0;
		for (int i = 0; i < Tabs.Count; i++) {
			if (!Tabs[i].IsClosing) {
				liveTabCount++;
			}
		}

		// 关闭最后一个标签页时绝不退出窗口，自动重置回“此电脑”（原生替代 XYplorer Close last tab 脚本）
		if (liveTabCount <= 1) {
			bool recordedClosed = false;
			string closedTitle = tab.Title;
			if (tab.CurrentLocation.Kind != LocationKind.ThisPc || tab.History.CanGoBack) {
				CaptureOutgoingScrollOffsets();
				RecordTabSelectionMemory(tab);
				PushClosedTabSnapshot(tab, 0);
				recordedClosed = true;
			}
			tab.History.Clear();
			tab.PendingTreeSnapshot = null;
			if (IsIndependentTreePerTab) {
				tab.TreeController.ResetToThisPcClean(GetDriveDonorController());
				tab.HasTreeSyncedOnce = true;
			}
			UpdateNavigationCommandStates();
			_ = NavigateTabAsync(tab, ExplorerLocation.ThisPc, recordHistory: false, syncTree: !IsIndependentTreePerTab);
			SaveTabsAndColumnsToSession();
			if (recordedClosed) {
				PublishUndoToast(
					$"已关闭标签页“{closedTitle}”",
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
		RecordTabSelectionMemory(tab);
		PushClosedTabSnapshot(tab, idx);
		tab.IsClosing = true;

		if (wasActive) {
			DetachActiveTabSubscriptions(tab);
			ActiveTab = null;
			ExplorerTabViewModel? nextTab = FindNearestLiveTab(idx);
			if (nextTab is not null) {
				ActivateTabCore(nextTab, triggerLoadIfNeeded: true, syncTree: true);
			}
		}

		Action<ExplorerTabViewModel, Action>? animator = AnimateTabCloseRequested;
		if (animator is not null && AppSettingsService.Instance.Model.TabAnimationStyle != TabAnimationStyle.None) {
			SaveTabsAndColumnsToSession();
			animator(tab, () => FinalizeClosingTabRemoval(tab));
		} else {
			FinalizeClosingTabRemoval(tab);
		}

		PublishUndoToast(
			$"已关闭标签页“{closedTabTitle}”",
			IconNameEnum.TabDesktop_Regular,
			() => {
				RestoreClosedTabsBatch(1);
				return Task.CompletedTask;
			}
		);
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
			ExplorerTabViewModel dupSearch = new(
				sourceTab.CurrentLocation,
				isLocked: false,
				sortOptions: sourceTab.SortOptions,
				viewMode: sourceTab.ViewMode
			) {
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
				GroupOptions = sourceTab.GroupOptions,
				ThumbnailCardSize = sourceTab.ThumbnailCardSize,
				ThumbnailCardHeight = sourceTab.ThumbnailCardHeight,
				WaterfallBaseSize = sourceTab.WaterfallBaseSize,
				WaterfallOrientation = sourceTab.WaterfallOrientation,
				WaterfallLabelMode = sourceTab.WaterfallLabelMode,
				ThumbnailStretchMode = sourceTab.ThumbnailStretchMode,
				HasExplicitWaterfallOptionsOverride = sourceTab.HasExplicitWaterfallOptionsOverride,
				HasExplicitThumbnailStretchOverride = sourceTab.HasExplicitThumbnailStretchOverride,
				ListFontSize = sourceTab.ListFontSize,
				DirectoryColumnSnapshots = FolderViewProfileService.CloneColumnSnapshots(sourceTab.DirectoryColumnSnapshots),
				ThisPcColumnSnapshots = FolderViewProfileService.CloneColumnSnapshots(sourceTab.ThisPcColumnSnapshots),
				BranchColumnSnapshots = FolderViewProfileService.CloneColumnSnapshots(sourceTab.BranchColumnSnapshots),
				CustomTitle = sourceTab.CustomTitle,
				EmptyMessage = sourceTab.EmptyMessage,
				FilterOrSearchStatusBadge = sourceTab.FilterOrSearchStatusBadge,
				StatusSummaryText = $"{sourceTab.Entries.Length:N0} 个匹配项目",
			};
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
		dup.GroupOptions = sourceTab.GroupOptions;
		dup.ThumbnailCardSize = sourceTab.ThumbnailCardSize;
		dup.ThumbnailCardHeight = sourceTab.ThumbnailCardHeight;
		dup.WaterfallBaseSize = sourceTab.WaterfallBaseSize;
		dup.WaterfallOrientation = sourceTab.WaterfallOrientation;
		dup.WaterfallLabelMode = sourceTab.WaterfallLabelMode;
		dup.ThumbnailStretchMode = sourceTab.ThumbnailStretchMode;
		dup.HasExplicitWaterfallSizeOverride = sourceTab.HasExplicitWaterfallSizeOverride;
		dup.HasExplicitWaterfallOptionsOverride = sourceTab.HasExplicitWaterfallOptionsOverride;
		dup.HasExplicitThumbnailSizeOverride = sourceTab.HasExplicitThumbnailSizeOverride;
		dup.HasExplicitThumbnailStretchOverride = sourceTab.HasExplicitThumbnailStretchOverride;
		dup.ListFontSize = sourceTab.ListFontSize;
		dup.DirectoryColumnSnapshots = FolderViewProfileService.CloneColumnSnapshots(sourceTab.DirectoryColumnSnapshots);
		dup.ThisPcColumnSnapshots = FolderViewProfileService.CloneColumnSnapshots(sourceTab.ThisPcColumnSnapshots);
		dup.BranchColumnSnapshots = FolderViewProfileService.CloneColumnSnapshots(sourceTab.BranchColumnSnapshots);
		dup.MatchedFolderViewRuleId = sourceTab.MatchedFolderViewRuleId;
		dup.MatchedFolderViewRuleTitle = sourceTab.MatchedFolderViewRuleTitle;
		dup.HasAdHocViewTweaks = sourceTab.HasAdHocViewTweaks;
		dup.LastProfileLocation = sourceTab.CurrentLocation;
		dup.CustomTitle = sourceTab.CustomTitle;
		dup.SearchFilterProfile = sourceTab.SearchFilterProfile;
		if (sourceTab.IsBranchViewActive) {
			dup.IsBranchViewActive = true;
			dup.BranchRootLocation = sourceTab.CurrentLocation;
			dup.SearchRootPath = sourceTab.CurrentLocation.AddressText;
			dup.BranchIncludeFolders = sourceTab.BranchIncludeFolders;
			dup.BranchIncludeFoldersUserOverride = sourceTab.BranchIncludeFoldersUserOverride;
			dup.BranchMaxDepth = sourceTab.BranchMaxDepth;
			dup.BranchIncludeArchives = sourceTab.BranchIncludeArchives;
			dup.RefreshTabVisualIdentity();
			_ = RunBranchScanAsync(dup);
		}
		ActivateTab(dup);
	}

	public void ToggleTabLock(ExplorerTabViewModel? tab) {
		if (tab is null) {
			return;
		}
		tab.IsLocked = !tab.IsLocked;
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

		foreach (ExplorerTabViewModel victim in toClose) {
			int victimIdx = Tabs.IndexOf(victim);
			PushClosedTabSnapshot(victim, victimIdx >= 0 ? victimIdx : Tabs.Count);
			_ = Tabs.Remove(victim);
			victim.Dispose();
		}

		SaveTabsAndColumnsToSession();
		int closedOtherCount = toClose.Count;
		string closedOtherMsg = closedOtherCount == 1
			? $"已关闭标签页“{toClose[0].Title}”"
			: $"已关闭其他 {closedOtherCount} 个标签页";
		PublishUndoToast(
			closedOtherMsg,
			IconNameEnum.TabDesktop_Regular,
			() => {
				RestoreClosedTabsBatch(closedOtherCount);
				return Task.CompletedTask;
			}
		);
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

		bool activeRemoved = ActiveTab is not null && toClose.Contains(ActiveTab);
		if (activeRemoved) {
			CaptureOutgoingScrollOffsets();
			ActivateTabCore(pivotTab, triggerLoadIfNeeded: true, syncTree: true);
		}

		foreach (ExplorerTabViewModel victim in toClose) {
			int victimIdx = Tabs.IndexOf(victim);
			PushClosedTabSnapshot(victim, victimIdx >= 0 ? victimIdx : Tabs.Count);
			_ = Tabs.Remove(victim);
			victim.Dispose();
		}

		SaveTabsAndColumnsToSession();
		int closedRightCount = toClose.Count;
		PublishUndoToast(
			$"已关闭右侧 {closedRightCount} 个标签页",
			IconNameEnum.TabDesktop_Regular,
			() => {
				RestoreClosedTabsBatch(closedRightCount);
				return Task.CompletedTask;
			}
		);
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

		bool activeRemoved = ActiveTab is not null && toClose.Contains(ActiveTab);
		if (activeRemoved) {
			CaptureOutgoingScrollOffsets();
			ActivateTabCore(pivotTab, triggerLoadIfNeeded: true, syncTree: true);
		}

		foreach (ExplorerTabViewModel victim in toClose) {
			int victimIdx = Tabs.IndexOf(victim);
			PushClosedTabSnapshot(victim, victimIdx >= 0 ? victimIdx : 0);
			_ = Tabs.Remove(victim);
			victim.Dispose();
		}

		SaveTabsAndColumnsToSession();
		int closedLeftCount = toClose.Count;
		StatusMetricsText = $"已关闭左侧 {closedLeftCount} 个标签页";
		PublishUndoToast(
			$"已关闭左侧 {closedLeftCount} 个标签页",
			IconNameEnum.TabDesktop_Regular,
			() => {
				RestoreClosedTabsBatch(closedLeftCount);
				return Task.CompletedTask;
			}
		);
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
			// 全部未锁定时，保留当前最后一个重置为「此电脑」，绝不关闭窗口
			ExplorerTabViewModel survivor = ActiveTab ?? Tabs[0];
			int removedExtra = 0;
			for (int i = Tabs.Count - 1; i >= 0; i--) {
				ExplorerTabViewModel t = Tabs[i];
				if (!ReferenceEquals(t, survivor)) {
					PushClosedTabSnapshot(t, i);
					_ = Tabs.Remove(t);
					t.Dispose();
					removedExtra++;
				}
			}
			bool survivorRecorded = survivor.CurrentLocation.Kind != LocationKind.ThisPc || survivor.History.CanGoBack;
			CloseTab(survivor);
			int totalBatch = removedExtra + (survivorRecorded ? 1 : 0);
			if (totalBatch > 1) {
				PublishUndoToast(
					$"已关闭 {totalBatch} 个未锁定标签页",
					IconNameEnum.TabDesktop_Regular,
					() => {
						RestoreClosedTabsBatch(totalBatch);
						return Task.CompletedTask;
					}
				);
			}
			return;
		}

		bool activeRemoved = ActiveTab is not null && toClose.Contains(ActiveTab);
		if (activeRemoved) {
			CaptureOutgoingScrollOffsets();
			ActivateTabCore(keepFallback, triggerLoadIfNeeded: true, syncTree: true);
		}

		foreach (ExplorerTabViewModel victim in toClose) {
			int victimIdx = Tabs.IndexOf(victim);
			PushClosedTabSnapshot(victim, victimIdx >= 0 ? victimIdx : Tabs.Count);
			_ = Tabs.Remove(victim);
			victim.Dispose();
		}

		SaveTabsAndColumnsToSession();
		int closedAllCount = toClose.Count;
		StatusMetricsText = $"已关闭 {closedAllCount} 个未锁定标签页";
		PublishUndoToast(
			$"已关闭 {closedAllCount} 个未锁定标签页",
			IconNameEnum.TabDesktop_Regular,
			() => {
				RestoreClosedTabsBatch(closedAllCount);
				return Task.CompletedTask;
			}
		);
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
			StatusMetricsText = "没有可关闭的重复路径标签页";
			return 0;
		}

		foreach (ExplorerTabViewModel victim in toClose) {
			int victimIdx = Tabs.IndexOf(victim);
			PushClosedTabSnapshot(victim, victimIdx >= 0 ? victimIdx : Tabs.Count);
			_ = Tabs.Remove(victim);
			victim.Dispose();
		}

		SaveTabsAndColumnsToSession();
		int closedDupCount = toClose.Count;
		StatusMetricsText = $"已关闭 {closedDupCount} 个重复路径标签页";
		PublishUndoToast(
			$"已关闭 {closedDupCount} 个重复标签页",
			IconNameEnum.TabDesktop_Regular,
			() => {
				RestoreClosedTabsBatch(closedDupCount);
				return Task.CompletedTask;
			}
		);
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
			DialogTitle: "重命名标签页别名",
			PromptLabel: $"为“{target.CurrentLocation.GetSmartTabTitle()}”设置自定义标签名称：",
			InitialText: target.HasCustomTitle ? target.CustomTitle! : target.CurrentLocation.GetSmartTabTitle(),
			ConfirmButtonText: "确定"
		);

		if (!TextPromptDialog.ShowOKCancel(this, param)) {
			return;
		}

		string? nextAlias = string.IsNullOrWhiteSpace(param.ResultText) ? null : param.ResultText.Trim();
		target.CustomTitle = nextAlias;
		if (ReferenceEquals(target, ActiveTab)) {
			CurrentTabTitle = target.Title;
		}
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
		RecordTabSelectionMemory(target);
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
			? $"搜索: {closedTabsStack[^1].SearchQuery}"
			: closedTabsStack[^1].Location.DisplayName)
		: null;

	private void PushClosedTabSnapshot(ExplorerTabViewModel victim, int originalIndex) {
		List<NavigationHistoryEntry> backCopy = [.. victim.History.BackStack];

		List<NavigationHistoryEntry> fwdCopy = [.. victim.History.ForwardStack];

		if (closedTabsStack.Count >= MaxClosedTabSnapshots) {
			closedTabsStack.RemoveAt(0);
		}

		FolderTreeStateSnapshot? treeSnap = IsIndependentTreePerTab
			? (victim.PendingTreeSnapshot ?? (victim.HasTreeSyncedOnce ? victim.TreeController.ExportStateSnapshot() : null))
			: null;

		closedTabsStack.Add(new ClosedTabSnapshot(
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
			WaterfallBaseSize: victim.WaterfallBaseSize,
			WaterfallOrientation: victim.WaterfallOrientation,
			WaterfallLabelMode: victim.WaterfallLabelMode,
			ThumbnailStretchMode: victim.ThumbnailStretchMode,
			HasExplicitThumbnailSizeOverride: victim.HasExplicitThumbnailSizeOverride,
			HasExplicitThumbnailStretchOverride: victim.HasExplicitThumbnailStretchOverride,
			HasExplicitWaterfallSizeOverride: victim.HasExplicitWaterfallSizeOverride,
			HasExplicitWaterfallOptionsOverride: victim.HasExplicitWaterfallOptionsOverride,
			HasAdHocViewTweaks: victim.HasAdHocViewTweaks,
			DirectoryColumnSnapshots: FolderViewProfileService.CloneColumnSnapshots(victim.DirectoryColumnSnapshots),
			ThisPcColumnSnapshots: FolderViewProfileService.CloneColumnSnapshots(victim.ThisPcColumnSnapshots),
			BranchColumnSnapshots: FolderViewProfileService.CloneColumnSnapshots(victim.BranchColumnSnapshots),
			IsBranchViewActive: victim.IsBranchViewActive,
			BranchIncludeFolders: victim.BranchIncludeFolders,
			BranchIncludeFoldersUserOverride: victim.BranchIncludeFoldersUserOverride,
			BranchMaxDepth: victim.BranchMaxDepth,
			BranchIncludeArchives: victim.BranchIncludeArchives,
			LiveFilterQuery: (!victim.IsDedicatedSearchTab && !victim.IsShowingSearchResults && !victim.IsRecursiveSearchMode)
				? victim.FilterOrSearchQuery
				: null
		));

		RaisePropertyChanged(nameof(CanRestoreClosedTab));
		RaisePropertyChanged(nameof(NextClosedTabTitle));
		RestoreLastClosedTabCommand.RaiseCanExecuteChanged();
	}

	public ExplorerTabViewModel? RestoreLastClosedTab() {
		if (closedTabsStack.Count == 0) {
			StatusMetricsText = "没有可恢复的已关闭标签页";
			return null;
		}

		ClosedTabSnapshot snap = closedTabsStack[^1];
		closedTabsStack.RemoveAt(closedTabsStack.Count - 1);
		RaisePropertyChanged(nameof(CanRestoreClosedTab));
		RaisePropertyChanged(nameof(NextClosedTabTitle));
		RestoreLastClosedTabCommand.RaiseCanExecuteChanged();

		int insertIdx = Math.Clamp(snap.OriginalIndex, 0, Tabs.Count);
		int snapThumbW = ThumbnailSizePresetModel.ClampDimension(snap.ThumbnailCardSize);
		ResolvedFolderViewProfile matched = FolderViewProfileService.Instance.ResolveProfile(snap.Location);
		ExplorerTabViewModel restored = new(snap.Location, snap.IsLocked, snap.SortOptions, snap.ViewMode) {
			GroupOptions = snap.GroupOptions,
			ThumbnailCardSize = snapThumbW,
			ThumbnailCardHeight = ThumbnailSizePresetModel.ResolveHeight(snapThumbW, snap.ThumbnailCardHeight),
			WaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(snap.WaterfallBaseSize),
			WaterfallOrientation = Enum.IsDefined(snap.WaterfallOrientation) ? snap.WaterfallOrientation : WaterfallOrientation.Horizontal,
			WaterfallLabelMode = Enum.IsDefined(snap.WaterfallLabelMode) ? snap.WaterfallLabelMode : WaterfallLabelMode.HoverOverlay,
			ThumbnailStretchMode = Enum.IsDefined(snap.ThumbnailStretchMode) ? snap.ThumbnailStretchMode : ThumbnailStretchMode.UniformToFill,
			HasExplicitThumbnailSizeOverride = snap.HasExplicitThumbnailSizeOverride,
			HasExplicitThumbnailStretchOverride = snap.HasExplicitThumbnailStretchOverride,
			HasExplicitWaterfallSizeOverride = snap.HasExplicitWaterfallSizeOverride,
			HasExplicitWaterfallOptionsOverride = snap.HasExplicitWaterfallOptionsOverride,
			HasAdHocViewTweaks = snap.HasAdHocViewTweaks,
			DirectoryColumnSnapshots = snap.DirectoryColumnSnapshots is { Count: > 0 }
				? FolderViewProfileService.CloneColumnSnapshots(snap.DirectoryColumnSnapshots)
				: FolderViewProfileService.CloneColumnSnapshots(matched.Columns),
			ThisPcColumnSnapshots = snap.ThisPcColumnSnapshots is { Count: > 0 }
				? FolderViewProfileService.CloneColumnSnapshots(snap.ThisPcColumnSnapshots)
				: [],
			BranchColumnSnapshots = snap.BranchColumnSnapshots is { Count: > 0 }
				? FolderViewProfileService.CloneColumnSnapshots(snap.BranchColumnSnapshots)
				: FolderViewProfileService.CloneColumnSnapshots(matched.BranchColumns),
			ListFontSize = NormalizeEvenFontSize(snap.ListFontSize),
			LastProfileLocation = snap.Location,
			CustomTitle = snap.CustomTitle,
		};
		restored.MatchedFolderViewRuleId = matched.MatchedRule?.Id;
		restored.MatchedFolderViewRuleTitle = matched.MatchedRule?.GetDisplayTitle();
		if (!snap.IsDedicatedSearchTab && !string.IsNullOrWhiteSpace(snap.LiveFilterQuery)) {
			restored.FilterOrSearchQuery = snap.LiveFilterQuery;
			restored.PendingSearchInputText = snap.LiveFilterQuery;
		}
		if (snap.IsBranchViewActive && (snap.Location.Kind == LocationKind.LocalPath || snap.Location.IsArchiveLocation)) {
			restored.IsBranchViewActive = true;
			restored.BranchRootLocation = snap.Location;
			restored.SearchRootPath = snap.Location.AddressText;
			restored.BranchIncludeFolders = snap.BranchIncludeFolders;
			restored.BranchIncludeFoldersUserOverride = snap.BranchIncludeFoldersUserOverride;
			restored.BranchMaxDepth = Math.Max(0, snap.BranchMaxDepth);
			restored.BranchIncludeArchives = snap.BranchIncludeArchives && snap.Location.Kind == LocationKind.LocalPath;
			restored.RefreshTabVisualIdentity();
		}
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
				: "按回车或点击「重新搜索」执行搜索";
			restored.FilterOrSearchStatusBadge = snap.SearchStatusBadge ?? string.Empty;
			restored.StatusSummaryText = restoredEntries.Length > 0
				? $"{restoredEntries.Length:N0} 个匹配项目"
				: ((q.Length > 0 || prof.CanRunWithoutNameQuery) ? "0 个匹配项目" : "待输入搜索条件");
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
			SaveTabsAndColumnsToSession();
			StatusMetricsText = $"已恢复搜索标签页: {restored.Title}";
			return restored;
		}

		ActivateTabCore(restored, triggerLoadIfNeeded: false, syncTree: false);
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
		StatusMetricsText = $"已恢复标签页: {snap.Location.AddressText}";
		return restored;
	}

	public void MoveTabToNewWindow(ExplorerTabViewModel? tab) {
		if (tab is null || !Tabs.Contains(tab)) {
			return;
		}

		if (Tabs.Count <= 1) {
			CaptureOutgoingScrollOffsets();
			RecordTabSelectionMemory(tab);
			_ = ExplorerWindowManager.Instance.CreateAndShowWindow(tab.CurrentLocation.AddressText);
			return;
		}

		if (ReferenceEquals(tab, ActiveTab)) {
			CaptureOutgoingScrollOffsets();
		}
		RecordTabSelectionMemory(tab);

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

	#region 目录导航、历史回溯与智能地址解析

	public Task NavigateActiveTabAsync(
		ExplorerLocation targetLocation,
		bool recordHistory = true,
		string? selectChildFullPath = null,
		bool syncTree = true
	) {
		if (ActiveTab is null) {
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
		bool clearPendingTreeSnapshot = true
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

		if (!isInPlaceRefresh && tab.HasLoadedOnce) {
			RecordTabSelectionMemory(tab);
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
				? "Git 工作台"
				: $"Git 工作台：{repoFolderName}";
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
				Text = pluginErr ?? "无法打开插件标签页",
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
				$"导航加载失败: \"{targetLocation.AddressText}\" -> Status={result.Status}, Error=\"{result.ErrorMessage}\", 耗时 {result.ElapsedMilliseconds:F1} ms"
			);
			tab.UnfilteredEntries = [];
			tab.Entries = [];
			tab.GroupSections = [];
			tab.SelectionModel.Reset(0);
			tab.IsErrorState = true;
			tab.UnfilteredEmptyMessage = result.ErrorMessage ?? $"加载失败 ({result.Status})";
			tab.EmptyMessage = tab.UnfilteredEmptyMessage;
			tab.StatusSummaryText = tab.EmptyMessage;
			tab.StatusMetricsText = $"耗时 {FileFormatHelper.FormatDurationMs(result.ElapsedMilliseconds, preserveSmallDecimals: true)}";
			tab.VerticalScrollOffset = 0.0;
			tab.HorizontalScrollOffset = 0.0;
			tab.HasLoadedOnce = true;
			tab.IsLoading = false;

			if (ReferenceEquals(tab, ActiveTab)) {
				SyncActiveTabStateToWorkspace(tab, syncTree);
			}
			return;
		}

		if (targetLocation.Kind == LocationKind.LocalPath && !string.IsNullOrWhiteSpace(targetLocation.Path)) {
			AddressAutoCompleteService.Instance.RecordVisitedDirectory(targetLocation.Path);
			RecentVisitedLocationsService.Instance.RecordVisit(targetLocation);
		}

		FileEntry[] entries = result.Entries;
		if (tab.SortOptions.Column is FileSortColumn.Type or FileSortColumn.Size && entries.Length > 1) {
			_ = BranchTreeSorter.ParallelSortInPlace(entries, CreateEntryComparer(tab.SortOptions));
		}

		tab.IsErrorState = false;
		tab.UnfilteredEmptyMessage = targetLocation.Kind == LocationKind.ThisPc ? "未检测到可用驱动器" : "此文件夹为空";
		tab.UnfilteredEntries = entries;
		FileEntry[] visibleEntries = ComputeLocalVisibleEntries(tab, out int hiddenNoiseCount);
		ApplyGroupingToTabEntries(tab, visibleEntries);
		if (!string.IsNullOrWhiteSpace(tab.FilterOrSearchQuery)) {
			FileQueryMatcher initMatcher = new(tab.FilterOrSearchQuery);
			if (!initMatcher.IsEmpty) {
				tab.FilterOrSearchStatusBadge = $"过滤: {visibleEntries.Length:N0} / {Math.Max(0, entries.Length - hiddenNoiseCount):N0} 项";
			}
		}
		tab.EmptyMessage = (visibleEntries.Length == 0 && hiddenNoiseCount > 0)
			? $"已按自定义规则隐藏 {hiddenNoiseCount} 项"
			: (!string.IsNullOrWhiteSpace(tab.FilterOrSearchQuery) && visibleEntries.Length == 0
				? $"当前目录下没有匹配“{tab.FilterOrSearchQuery}”的项目"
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
					int fallbackDefault = finalEntries.Length > 0 ? 0 : -1;
					tab.SelectionModel.Reset(finalEntries.Length, initialSelectedIndex: fallbackDefault);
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
			int defaultSelect = isInPlaceRefresh ? -1 : (finalEntries.Length > 0 ? 0 : -1);
			tab.SelectionModel.Reset(finalEntries.Length, initialSelectedIndex: defaultSelect);
		}

		tab.HorizontalScrollOffset = 0.0;
		tab.VerticalScrollOffset = restoreVerticalOffset ?? 0.0;

		if (targetLocation.Kind == LocationKind.ThisPc) {
			tab.StatusSummaryText = $"{entries.Length:N0} 个驱动器";
			tab.UnfilteredStatusSummaryText = tab.StatusSummaryText;
			tab.StatusMetricsText = statusMetricsOverride ?? FileFormatHelper.FormatDurationMs(result.ElapsedMilliseconds, preserveSmallDecimals: true);
		} else {
			string freePart = result.VolumeFreeBytes is long freeBytes && freeBytes >= 0
				? $" ({FileFormatHelper.FormatSize(freeBytes)} 可用)"
				: string.Empty;
			string cleanPart = hiddenNoiseCount > 0 ? $"，已按规则隐藏 {hiddenNoiseCount:N0} 项" : string.Empty;
			tab.StatusSummaryText = $"{visibleEntries.Length:N0} 个项目{cleanPart}{freePart}";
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
				$"导航完成: \"{targetLocation.AddressText}\" -> 显示 {finalEntries.Length} 项 (原始 {entries.Length} 项, 视图={tab.ViewMode}, 选中策略={selMode}, 聚焦=\"{tab.GetFocusedItemPath() ?? "-"}\", 偏移={tab.VerticalScrollOffset:F0}, 枚举 {result.ElapsedMilliseconds:F1} ms)"
			);
		} else {
			AppLogger.Trace(
				AppLogCategory.Navigation,
				$"原地刷新完成: \"{targetLocation.AddressText}\" -> {finalEntries.Length} 项 ({result.ElapsedMilliseconds:F1} ms)"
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
			errorMessage = $"无法识别路径：{trimmedInput}";
			StatusMetricsText = errorMessage;
			return false;
		}

		if (parsed.IsArchiveLocation) {
			string extArchivePath = @"\\?\" + parsed.Path;
			if (!File.Exists(extArchivePath)) {
				errorMessage = $"找不到压缩包文件：{parsed.Path}";
				StatusMetricsText = errorMessage;
				return false;
			}
		} else if (parsed.Kind == LocationKind.LocalPath) {
			string extPath = @"\\?\" + parsed.Path;
			bool isUncPath = parsed.Path.StartsWith(@"\\", StringComparison.Ordinal);
			if (!isUncPath && !Directory.Exists(extPath) && !File.Exists(extPath)) {
				errorMessage = $"找不到路径：{parsed.Path}";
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

	public void NotifyPathCopied(string copiedPath) => StatusMetricsText = $"已复制路径: {copiedPath}";

	public void ActivateItem(FileEntry entry) {
		if (CurrentLocation.Kind == LocationKind.RecycleBin) {
			bool shouldRestore = MessageBoxService.ShowYesNoQuestion(
				$"“{entry.Name}”位于回收站中，无法直接打开。\n\n是否将其还原到原位置？\n原路径：{RecycleBinService.Instance.GetOriginalParentDirectory(entry.FullPath)}"
			);
			if (shouldRestore) {
				_ = RestoreRecycleBinPathsAsync([entry.FullPath]);
			}
			return;
		}

		if (entry.IsDirectoryLike) {
			if (ActiveTab is not null
				&& ActiveTab.IsDedicatedSearchTab
				&& AppSettingsService.Instance.Model.OpenFoldersInNewTabFromSearchTab) {
				int nextInsert = Tabs.IndexOf(ActiveTab) + 1;
				_ = OpenNewTab(entry.ToLocation(), activate: true, insertIndex: nextInsert);
				return;
			}
			_ = NavigateActiveTabAsync(entry.ToLocation(), recordHistory: true, selectChildFullPath: null, syncTree: true);
			return;
		}

		if (ExplorerLocation.TryParseArchiveVirtualPath(entry.FullPath, out string archFile, out string innerFile)) {
			_ = OpenArchiveEntryExternallyOrNestedAsync(archFile, innerFile, entry.Name);
			return;
		}

		if (ArchiveFileSystemProvider.IsSupportedArchiveFile(entry.FullPath)) {
			if (ActiveTab is not null
				&& ActiveTab.IsDedicatedSearchTab
				&& AppSettingsService.Instance.Model.OpenFoldersInNewTabFromSearchTab) {
				int nextInsert = Tabs.IndexOf(ActiveTab) + 1;
				_ = OpenNewTab(ExplorerLocation.CreateArchive(entry.FullPath), activate: true, insertIndex: nextInsert);
				return;
			}
			_ = NavigateActiveTabAsync(
				ExplorerLocation.CreateArchive(entry.FullPath),
				recordHistory: true,
				selectChildFullPath: null,
				syncTree: true
			);
			return;
		}

		OpenLocalFileExternally(entry.FullPath, entry.Name);
	}

	public void OpenLocalFileExternally(string fullPath, string? displayName = null, bool recordRecent = true) {
		try {
			ProcessStartInfo psi = new(fullPath) {
				UseShellExecute = true,
			};
			_ = Process.Start(psi);
			if (recordRecent) {
				RecentOpenedFilesService.Instance.RecordOpen(fullPath);
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			MessageBoxService.ShowError($"无法打开文件：{displayName ?? Path.GetFileName(fullPath)}\n{ex.Message}");
		}
	}

	private async Task OpenArchiveEntryExternallyOrNestedAsync(string archivePath, string innerPath, string entryName) {
		StatusMetricsText = $"正在从压缩包提取“{entryName}”...";
		string? stagedPath = await ArchiveFileSystemProvider.Instance.ExtractSingleFileForExternalOpenAsync(archivePath, innerPath);
		if (string.IsNullOrEmpty(stagedPath)) {
			StatusMetricsText = $"无法从压缩包提取“{entryName}”";
			return;
		}

		if (ArchiveFileSystemProvider.IsSupportedArchiveFile(stagedPath)) {
			await NavigateActiveTabAsync(ExplorerLocation.CreateArchive(stagedPath), recordHistory: true, syncTree: false);
			return;
		}

		StatusMetricsText = $"已在外部关联程序中打开临时副本：{entryName}";
		OpenLocalFileExternally(stagedPath, entryName, recordRecent: false);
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
				MessageBoxService.ShowError("无法读取压缩归档目录结构，请检查文件是否存在或已损坏。");
			}
			return;
		}

		bool intoNamedSubfolder = !preview.HasSingleMatchingRootFolder;
		ArchiveExtractResult? dialogExtractResult = null;
		string finalDestDir = string.Empty;
		try {
			ArchiveExtractConfirmDialogParameter param = new(preview, hostDir);
			_ = ArchiveExtractConfirmDialog.ShowDialog(this, param);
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
			Title = "选择解压全部内容的目标文件夹",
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
				_ = ArchiveExtractConfirmDialog.ShowDialog(this, param);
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

		StatusMetricsText = $"正在从压缩包解压全部内容到 {targetDir} ...";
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
				? $"已取消解压（已完成 {res.ExtractedFileCount:N0} 个文件）"
				: "已取消解压";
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
			StatusMetricsText = res.ErrorMessage ?? "解压失败";
			if (QueryOwnerHwnd is not null && !string.IsNullOrEmpty(res.ErrorMessage)) {
				MessageBoxService.ShowError(res.ErrorMessage);
			}
			return;
		}

		List<string> extras = [];
		if (res.SkippedFileCount > 0) {
			extras.Add($"跳过 {res.SkippedFileCount:N0}");
		}
		if (res.RenamedFileCount > 0) {
			extras.Add($"重命名 {res.RenamedFileCount:N0}");
		}
		string extraText = extras.Count > 0 ? $"（{string.Join("，", extras)}）" : string.Empty;
		string refreshDir = intoNamedSubfolder ? baseDir : targetDir;
		IReadOnlyList<string> toSelect = intoNamedSubfolder ? [targetDir] : res.CreatedTopLevelPaths;
		await RefreshAffectedDirectoriesAsync(
			[refreshDir, targetDir],
			preferredSelectionPaths: toSelect,
			statusMetricsOverride: $"已解压 {res.ExtractedFileCount:N0} 个文件{extraText}至: {targetDir}"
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

		StatusMetricsText = $"正在解压“{Path.GetFileName(normArchive)}”到 {targetDir} ...";
		ArchiveExtractResult res = await ArchiveFileSystemProvider.Instance.ExtractItemsToDirectoryAsync(
			normArchive,
			selectedInnerPaths: null,
			destinationDirectory: targetDir,
			baseInnerFolderToStrip: null
		);

		if (!res.IsSuccess) {
			StatusMetricsText = res.ErrorMessage ?? "解压失败";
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
			statusMetricsOverride: $"已解压 {res.ExtractedFileCount:N0} 个文件至: {targetDir}"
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
				Title = inners.Count > 0 ? $"选择解压 {inners.Count} 个所选项目的目标文件夹" : "选择解压全部内容的目标文件夹",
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
		StatusMetricsText = $"正在从压缩包解压到 {targetDir} ...";
		ArchiveExtractResult res = await ArchiveFileSystemProvider.Instance.ExtractItemsToDirectoryAsync(
			archivePath,
			selectedInnerPaths: inners.Count > 0 ? inners : null,
			destinationDirectory: targetDir,
			baseInnerFolderToStrip: baseStrip
		);

		if (!res.IsSuccess) {
			StatusMetricsText = res.ErrorMessage ?? "解压失败";
			if (QueryOwnerHwnd is not null && !string.IsNullOrEmpty(res.ErrorMessage)) {
				MessageBoxService.ShowError(res.ErrorMessage);
			}
			return;
		}

		await RefreshAffectedDirectoriesAsync(
			[targetDir],
			preferredSelectionPaths: res.CreatedTopLevelPaths,
			statusMetricsOverride: $"已解压 {res.ExtractedFileCount:N0} 个文件至: {targetDir}"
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
				Title = $"选择解压「{leafName}」的目标文件夹",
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
		StatusMetricsText = $"正在从压缩包解压到 {targetDir} ...";
		ArchiveExtractResult res = await ArchiveFileSystemProvider.Instance.ExtractItemsToDirectoryAsync(
			normArchive,
			selectedInnerPaths: [normInner],
			destinationDirectory: targetDir,
			baseInnerFolderToStrip: baseStrip
		);

		if (!res.IsSuccess) {
			StatusMetricsText = res.ErrorMessage ?? "解压失败";
			if (QueryOwnerHwnd is not null && !string.IsNullOrEmpty(res.ErrorMessage)) {
				MessageBoxService.ShowError(res.ErrorMessage);
			}
			return;
		}

		await RefreshAffectedDirectoriesAsync(
			[targetDir],
			preferredSelectionPaths: res.CreatedTopLevelPaths,
			statusMetricsOverride: $"已解压 {res.ExtractedFileCount:N0} 个文件至: {targetDir}"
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
		bool rememberSelection = AppSettingsService.Instance.Model.RememberFolderSelection;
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
			: $"{tab.Entries.Length:N0} 个匹配项目";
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
		foreach (ExplorerTabViewModel tab in Tabs) {
			RecordTabSelectionMemory(tab);
		}
		selectionMemory.FlushToDisk();
	}

	private void RecordTabSelectionMemory(ExplorerTabViewModel? tab) {
		if (!AppSettingsService.Instance.Model.RememberFolderSelection
			|| tab is null
			|| !tab.HasLoadedOnce
			|| tab.IsLoading
			|| tab.IsErrorState
			|| tab.IsShowingSearchResults
			|| tab.IsBranchViewActive
			|| tab.Entries.Length == 0) {
			return;
		}

		if (tab.SelectionModel.SelectedCount == 0 && tab.SelectionModel.FocusedIndex < 0) {
			selectionMemory.Remove(tab.CurrentLocation);
			return;
		}

		string? focusedPath = tab.GetFocusedItemPath();
		IReadOnlyList<string>? selectedPaths = tab.CaptureSelectedItemPathsCapped(FolderSelectionMemoryService.MaxSelectedPathsPerFolder);
		selectionMemory.Record(tab.CurrentLocation, focusedPath, selectedPaths, tab.VerticalScrollOffset);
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
			TabSessionItemModel item = new() {
				Path = t.CurrentLocation.AddressText,
				IsLocked = t.IsLocked,
				SortColumn = t.SortOptions.Column,
				SortAscending = t.SortOptions.Ascending,
				ViewMode = t.ViewMode,
				GroupBy = t.GroupOptions.GroupBy,
				GroupAscending = t.GroupOptions.Ascending,
				ThumbnailCardSize = t.ThumbnailCardSize,
				ThumbnailCardHeight = t.ThumbnailCardHeight,
				WaterfallBaseSize = t.WaterfallBaseSize,
				WaterfallOrientation = t.WaterfallOrientation,
				WaterfallLabelMode = t.WaterfallLabelMode,
				ThumbnailStretchMode = t.ThumbnailStretchMode,
				HasExplicitWaterfallOptionsOverride = t.HasExplicitWaterfallOptionsOverride,
				HasExplicitThumbnailStretchOverride = t.HasExplicitThumbnailStretchOverride,
				IsBranchViewActive = t.IsBranchViewActive,
				BranchIncludeFolders = t.BranchIncludeFolders,
				BranchMaxDepth = t.BranchMaxDepth,
				BranchIncludeArchives = t.BranchIncludeArchives,
				HasAdHocViewTweaks = t.HasAdHocViewTweaks,
				ListFontSize = t.ListFontSize,
				CustomTitle = t.CustomTitle,
				IsDedicatedSearchTab = t.IsDedicatedSearchTab,
				IsSearchWorkbenchExpanded = t.IsSearchWorkbenchExpanded,
				SearchRootPath = t.IsDedicatedSearchTab ? t.SearchRootPath : null,
				SearchQuery = t.IsDedicatedSearchTab ? t.FilterOrSearchQuery : null,
				SearchFilterProfile = t.IsDedicatedSearchTab ? t.SearchFilterProfile : null,
			};
			if (IsIndependentTreePerTab) {
				FolderTreeStateSnapshot? treeSnap = t.PendingTreeSnapshot ?? (t.HasTreeSyncedOnce ? t.TreeController.ExportStateSnapshot() : null);
				if (treeSnap is not null) {
					item.ExpandedTreePaths = [.. treeSnap.ExpandedLocalPaths];
					item.ExpandedQuickAccessTreePaths = treeSnap.ExpandedQuickAccessPaths is not null
						? [.. treeSnap.ExpandedQuickAccessPaths]
						: [];
					item.TreeSelectedPath = treeSnap.SelectedLocation?.AddressText;
					item.TreeSelectedInQuickAccess = treeSnap.IsSelectedInQuickAccess;
					item.TreeQuickAccessExpanded = treeSnap.IsQuickAccessExpanded;
					item.TreeThisPcExpanded = treeSnap.IsThisPcExpanded;
					item.TreeVerticalScrollOffset = treeSnap.VerticalScrollOffset;
				}
			}
			session.Tabs.Add(item);
		}

		session.ActiveTabIndex = activeIdx;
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
			SelectionSummaryText = $"已选择 {ActiveTab.SelectionModel.SelectedCount:N0} 项";
			return;
		}

		FileSelectionStats stats = ActiveTab.SelectionModel.ComputeStats(
			ActiveTab.Entries,
			static dirPath => FolderSizeService.Instance.TryGetCachedMetrics(dirPath, out FolderSizeMetrics m) ? m.TotalBytes : -1L
		);
		if (ActiveTab.CurrentLocation.Kind == LocationKind.ThisPc) {
			SelectionSummaryText = $"已选择 {stats.SelectedCount:N0} 个驱动器";
			return;
		}

		FileSizeUnitMode unitMode = AppSettingsService.Instance.Model.StatusBarSizeUnitMode;
		if (stats.SelectedFileCount > 0 && stats.SelectedDirectoryCount > 0) {
			string sizePart = FileFormatHelper.FormatSizeByMode(stats.TotalKnownBytes, unitMode);
			SelectionSummaryText = $"已选择 {stats.SelectedCount:N0} 项（{stats.SelectedDirectoryCount:N0} 文件夹，{stats.SelectedFileCount:N0} 文件，{sizePart}）";
		} else if (stats.SelectedFileCount > 0) {
			string sizePart = FileFormatHelper.FormatSizeByMode(stats.TotalSelectedFileBytes, unitMode);
			SelectionSummaryText = $"已选择 {stats.SelectedFileCount:N0} 个文件（{sizePart}）";
		} else if (stats.CalculatedDirectoryCount > 0) {
			string sizePart = FileFormatHelper.FormatSizeByMode(stats.TotalKnownBytes, unitMode);
			SelectionSummaryText = stats.CalculatedDirectoryCount == stats.SelectedDirectoryCount
				? $"已选择 {stats.SelectedDirectoryCount:N0} 个文件夹（{sizePart}）"
				: $"已选择 {stats.SelectedDirectoryCount:N0} 个文件夹（已计 {stats.CalculatedDirectoryCount:N0} 项，{sizePart}）";
		} else {
			SelectionSummaryText = $"已选择 {stats.SelectedDirectoryCount:N0} 个文件夹";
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
				RaiseUiSpacingPropertiesChanged();
				RefreshAllTabIcons();
				UpdateSelectionSummary();
			});
			return;
		}
		RaiseUiSpacingPropertiesChanged();
		RefreshAllTabIcons();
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
			StatusMetricsText = "请先进入具体目录后再计算文件哈希";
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
			StatusMetricsText = "请先选择至少一个文件以计算哈希";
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
		ActiveTab.StatusMetricsText = "已中止文件哈希计算";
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
			StatusMetricsText = "所选文件尚未计算哈希值";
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
				? $"已复制 {algoLabel}: {pairs[0].Hash}"
				: $"已复制 {pairs.Count} 个文件的 {algoLabel} 校验清单";
		}
	}

	public void ClearAllFileHashCache() {
		FileExtendedMetadataService.Instance.ClearHashCache();
		if (ActiveTab is not null && ActiveTab.SortOptions.Column == FileSortColumn.FileHash) {
			ResortTabEntriesInPlace(ActiveTab);
		}
		StatusMetricsText = "已清除所有文件哈希缓存";
	}

	private async Task CalculateFileHashesForTabCoreAsync(ExplorerTabViewModel tab, IReadOnlyList<FileEntry> targets) {
		List<FileEntry> files = [];
		for (int i = 0; i < targets.Count; i++) {
			if (targets[i].Kind == FileEntryKind.File && !string.IsNullOrEmpty(targets[i].FullPath)) {
				files.Add(targets[i]);
			}
		}

		if (files.Count == 0) {
			StatusMetricsText = "当前视图没有需要计算哈希的文件";
			return;
		}

		FileHashAlgorithm algo = AppSettingsService.Instance.Model.PreferredHashAlgorithm;
		string algoLabel = algo == FileHashAlgorithm.Sha256 ? "SHA-256" : "XXH3";
		ColumnLayout.SyncHashColumnHeader(algo);

		(long calcVer, CancellationToken token) = tab.BeginNewHashCalcScope();
		Stopwatch sw = Stopwatch.StartNew();

		tab.StatusMetricsText = $"正在计算 {files.Count} 个文件 {algoLabel} 哈希... (Esc 中止)";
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
									tab.StatusMetricsText = $"正在计算 {algoLabel} ({currentIdx}/{totalCount}): {fileName} (Esc 中止)";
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
				: $"无法读取“{single.Name}”计算哈希";
		} else {
			tab.StatusMetricsText = $"已计算 {completedCount} 个文件 {algoLabel} 哈希 ({FileFormatHelper.FormatDurationMs(sw.Elapsed.TotalMilliseconds)})";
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
			StatusMetricsText = "“此电脑”视图已直接展示各驱动器容量";
			return Task.CompletedTask;
		}

		List<string> dirs = CollectDirectoryPaths(ActiveTab.Entries, onlyUncached: false);
		if (dirs.Count == 0) {
			StatusMetricsText = "当前视图没有需要计算大小的文件夹";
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
		ActiveTab.StatusMetricsText = "已中止文件夹大小计算";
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
		StatusMetricsText = "已清除当前目录文件夹大小缓存";
	}

	public void ClearAllFolderSizeCache() {
		FolderSizeService.Instance.ClearAllCache();
		if (ActiveTab is not null && ActiveTab.SortOptions.Column == FileSortColumn.Size) {
			ResortTabEntriesInPlace(ActiveTab);
		}
		StatusMetricsText = "已清除所有文件夹大小缓存";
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
			tab.StatusMetricsText = $"正在计算 {targets.Count} 个文件夹大小... (Esc 中止)";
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
									tab.StatusMetricsText = $"正在计算文件夹大小 ({done}/{targets.Count})... (Esc 中止)";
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
				? $"已计算“{Path.GetFileName(targets[0]) switch { { Length: > 0 } n => n, _ => targets[0] }}”大小 ({FileFormatHelper.FormatDurationMs(sw.Elapsed.TotalMilliseconds)})"
				: $"已计算 {targets.Count} 个文件夹大小 ({FileFormatHelper.FormatDurationMs(sw.Elapsed.TotalMilliseconds)})";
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
		AppTheme.Dark => "深色主题",
		AppTheme.Light => "浅色主题",
		_ => "跟随系统",
	};

	private void UpdateWindowCount() {
		int count = ExplorerWindowManager.Instance.WindowCount;
		OpenWindowCount = count > 0 ? count : 1;
	}

	#endregion

	#region M4 文件操作、内联重命名、剪贴板互通与 OLE 拖拽执行

	public FileOperationContext BuildFileOperationContext() {
		nint hwnd = QueryOwnerHwnd?.Invoke() ?? 0;
		bool silent = hwnd == 0;
		return new FileOperationContext(OwnerHwnd: hwnd, SilentMode: silent, RecordUndo: true);
	}

	public List<FileEntry> GetSelectedOperableEntries() {
		if (ActiveTab is null || ActiveTab.CurrentLocation.Kind != LocationKind.LocalPath) {
			return [];
		}

		List<FileEntry> selected = ActiveTab.SelectionModel.GetSelectedEntries(ActiveTab.Entries);
		List<FileEntry> operable = new(selected.Count);
		foreach (FileEntry entry in selected) {
			if (entry.Kind != FileEntryKind.Drive && !string.IsNullOrWhiteSpace(entry.FullPath)) {
				operable.Add(entry);
			}
		}
		return operable;
	}

	public void RequestRenameSelectedEntry() {
		if (ActiveTab is null || !CanModifyCurrentDirectory || ActiveTab.Entries.Length == 0) {
			return;
		}

		List<FileEntry> selected = GetSelectedOperableEntries();
		if (selected.Count >= 2) {
			_ = ShowBatchRenameForSelectionAsync();
			return;
		}

		int targetIdx = ActiveTab.SelectionModel.FocusedIndex;
		if ((uint)targetIdx >= (uint)ActiveTab.Entries.Length || !ActiveTab.SelectionModel.IsSelected(targetIdx)) {
			if (selected.Count == 0) {
				return;
			}
			RequestInlineRenameForPath?.Invoke(selected[0].FullPath);
			return;
		}

		FileEntry entry = ActiveTab.Entries[targetIdx];
		if (entry.Kind != FileEntryKind.Drive) {
			RequestInlineRenameForPath?.Invoke(entry.FullPath);
		}
	}

	public async Task ShowBatchRenameForSelectionAsync() {
		if (ActiveTab is null || !CanModifyCurrentDirectory) {
			return;
		}

		List<FileEntry> selected = GetSelectedOperableEntries();
		if (selected.Count == 0) {
			return;
		}

		BatchRenameDialogParameter param = new(selected);
		if (!BatchRenameDialog.ShowOKCancel(this, param) || param.ResultOperations is null || param.ResultOperations.Count == 0) {
			return;
		}

		bool anyDirectory = false;
		foreach (FileEntry item in selected) {
			if (item.IsDirectoryLike) {
				anyDirectory = true;
				break;
			}
		}

		List<string> sourcePaths = new(param.ResultOperations.Count);
		foreach ((string src, string _) in param.ResultOperations) {
			sourcePaths.Add(src);
		}

		FileOperationResult? result = await ExecuteOperationWithLockRecoveryAsync(
			sourcePaths,
			$"批量重命名 {param.ResultOperations.Count} 个项目",
			() => FileOperationService.Instance.BatchRenameAsync(param.ResultOperations, BuildFileOperationContext())
		);

		if (result is null || !result.IsSuccess || result.Status == FileOperationStatus.NoOp) {
			return;
		}

		await RefreshAfterFileOperationAsync(result, refreshTree: anyDirectory);
		PublishFileOperationUndoToast($"已批量重命名 {param.ResultOperations.Count} 项", IconNameEnum.Rename_Regular);
	}

	private bool IsLocalDirectoryOpenInOtherTabs(string localDirPath, ExplorerTabViewModel excludingTab) {
		for (int i = 0; i < Tabs.Count; i++) {
			ExplorerTabViewModel candidate = Tabs[i];
			if (ReferenceEquals(candidate, excludingTab)) {
				continue;
			}
			if (candidate.CurrentLocation.Kind == LocationKind.LocalPath
				&& string.Equals(candidate.CurrentLocation.Path, localDirPath, StringComparison.OrdinalIgnoreCase)) {
				return true;
			}
		}
		return ExplorerWindowManager.Instance.IsDirectoryViewedInAnyOpenTab(localDirPath, excludingTab);
	}

	internal Action? ReleaseSelfHandlesForPathsOnUi(IReadOnlyList<string> normalizedTargets, bool suspendWatchers) {
		if (isDisposed || normalizedTargets is null || normalizedTargets.Count == 0) {
			return null;
		}

		PreviewPane.ReleasePreviewHandlesUnderPaths(normalizedTargets);
		PreviewHandlesReleaseRequested?.Invoke(normalizedTargets);

		for (int i = 0; i < Tabs.Count; i++) {
			ExplorerTabViewModel tab = Tabs[i];
			if (tab.IsCalculatingFolderSizes
				&& tab.CurrentLocation.Kind == LocationKind.LocalPath
				&& ExplorerSelfHandleCoordinator.PathsOverlapHierarchy(tab.CurrentLocation.Path, normalizedTargets)) {
				tab.CancelFolderSizeCalculation();
			}
			if (tab.IsCalculatingHashes
				&& tab.CurrentLocation.Kind == LocationKind.LocalPath
				&& ExplorerSelfHandleCoordinator.PathsOverlapHierarchy(tab.CurrentLocation.Path, normalizedTargets)) {
				tab.CancelHashCalculation();
			}
			if (tab.IsSearchRunning
				&& !string.IsNullOrEmpty(tab.SearchRootPath)
				&& ExplorerSelfHandleCoordinator.PathsOverlapHierarchy(tab.SearchRootPath, normalizedTargets)) {
				tab.CancelActiveSearch();
			}
			if ((tab.IsBranchScanning || tab.IsBranchProcessing)
				&& tab.BranchRootLocation is { Kind: LocationKind.LocalPath } branchLoc
				&& ExplorerSelfHandleCoordinator.PathsOverlapHierarchy(branchLoc.Path, normalizedTargets)) {
				tab.CancelAllBranchWork();
			}
		}

		if (!suspendWatchers) {
			return null;
		}

		string? watched = directoryWatcher.CurrentWatchedPath;
		if (string.IsNullOrEmpty(watched)
			|| !ExplorerSelfHandleCoordinator.PathsOverlapHierarchy(watched, normalizedTargets)) {
			return null;
		}

		directoryWatcher.StopWatching();
		return ResumeDirectoryWatcherAfterMutationOnUi;
	}

	private void ResumeDirectoryWatcherAfterMutationOnUi() {
		if (isDisposed || ActiveTab is null) {
			return;
		}

		if (ActiveTab.CurrentLocation.Kind == LocationKind.LocalPath
			&& !string.IsNullOrEmpty(ActiveTab.CurrentLocation.Path)) {
			if (!ExplorerSelfHandleCoordinator.DirectoryExistsLocal(ActiveTab.CurrentLocation.Path)) {
				ExplorerLocation? fallbackAncestor = ActiveTab.CurrentLocation.GetParent();
				while (fallbackAncestor is { Kind: LocationKind.LocalPath } localAnc
					&& !ExplorerSelfHandleCoordinator.DirectoryExistsLocal(localAnc.Path)) {
					fallbackAncestor = localAnc.GetParent();
				}
				_ = NavigateTabAsync(ActiveTab, fallbackAncestor ?? ExplorerLocation.ThisPc, recordHistory: false, syncTree: true);
				return;
			}

			if (!ActiveTab.IsShowingSearchResults && !ActiveTab.IsBranchViewActive) {
				directoryWatcher.WatchLocation(ActiveTab.CurrentLocation);
			}
		}
	}

	public async Task InspectFileLocksAsync(IReadOnlyList<string> targetPaths) {
		if (targetPaths is null || targetPaths.Count == 0) {
			return;
		}

		await ExplorerSelfHandleCoordinator.ReleaseAndQuiesceAsync(targetPaths);
		IReadOnlyList<LockingProcessInfo> preloaded = await FileLockInspectorService.Instance.InspectLocksAsync(targetPaths);
		FileLockDialogParameter param = new(
			TargetPaths: targetPaths,
			PendingOperationDescription: null,
			PreloadedProcesses: preloaded
		);
		_ = FileLockDialog.ShowDialog(this, param);
	}

	private async Task<FileOperationResult?> ExecuteOperationWithLockRecoveryAsync(
		IReadOnlyList<string> targetPaths,
		string operationDescription,
		Func<Task<FileOperationResult>> operationFactory
	) {
		bool isInteractiveUi = QueryOwnerHwnd is not null;

		// 0. 优先排空并释放本进程自身的预览媒体流、后台缩略图/元数据读取器与工作目录，绝不“自己锁自己”
		await ExplorerSelfHandleCoordinator.ReleaseAndQuiesceAsync(targetPaths);

		// 1. 事前 50 微秒级非破坏性 DELETE 权限共享冲突探测：若文件被外部进程独占打开，免弹系统简陋报错框，直接弹出 SFE 解锁重试框
		if (isInteractiveUi && FileLockInspectorService.Instance.HasImmediateDeleteSharingViolation(targetPaths)) {
			IReadOnlyList<LockingProcessInfo> preLocks = await FileLockInspectorService.Instance.InspectLocksAsync(targetPaths);
			if (preLocks.Count > 0) {
				FileLockDialogParameter preParam = new(
					TargetPaths: targetPaths,
					PendingOperationDescription: operationDescription,
					PreloadedProcesses: preLocks
				);
				_ = FileLockDialog.ShowDialog(this, preParam);
				if (!preParam.ShouldRetryOperation) {
					StatusMetricsText = $"已取消：{operationDescription}";
					return null;
				}
			}
		}

		FileOperationResult result = await operationFactory();

		// 2. 事后兜底：针对目录深层子文件被占用或进程运行在目录内导致操作失败的场景，查出凶手并支持一键结束重试
		if (!result.IsSuccess && isInteractiveUi && result.Status == FileOperationStatus.Failed) {
			bool suspectedLock = FileLockInspectorService.Instance.IsLikelyLockHResult(result.HResult);
			IReadOnlyList<LockingProcessInfo> postLocks = await FileLockInspectorService.Instance.InspectLocksAsync(targetPaths);
			if (postLocks.Count > 0 || suspectedLock) {
				if (postLocks.Count > 0) {
					FileLockDialogParameter postParam = new(
						TargetPaths: targetPaths,
						PendingOperationDescription: operationDescription,
						PreloadedProcesses: postLocks
					);
					_ = FileLockDialog.ShowDialog(this, postParam);
					if (postParam.ShouldRetryOperation) {
						result = await operationFactory();
					} else {
						StatusMetricsText = $"已取消：{operationDescription}";
						return null;
					}
				}
			}
		}

		if (!result.IsSuccess) {
			if (result.Status != FileOperationStatus.Cancelled && !string.IsNullOrEmpty(result.ErrorMessage)) {
				StatusMetricsText = result.ErrorMessage;
				if (isInteractiveUi) {
					MessageBoxService.ShowError(result.ErrorMessage);
				}
			}
			return null;
		}

		return result;
	}

	public async Task CommitInlineRenameAsync(string sourcePath, string newName, string? nextRenameFullPath = null) {
		FileOperationResult? result = await ExecuteOperationWithLockRecoveryAsync(
			[sourcePath],
			$"重命名“{Path.GetFileName(sourcePath)}”",
			() => FileOperationService.Instance.RenameAsync(sourcePath, newName, BuildFileOperationContext())
		);

		if (result is null || result.Status == FileOperationStatus.NoOp) {
			return;
		}

		await RefreshAfterFileOperationAsync(result, refreshTree: true, autoBeginInlineRenamePath: nextRenameFullPath);
		PublishFileOperationUndoToast($"已重命名为“{newName}”", IconNameEnum.Rename_Regular);
	}

	internal static string? ResolveAdjacentRenameTargetPath(FileEntry[]? entries, string currentFullPath, int stepDelta) {
		if (entries is null || entries.Length <= 1 || stepDelta == 0) {
			return null;
		}

		int currentIndex = -1;
		for (int i = 0; i < entries.Length; i++) {
			if (string.Equals(entries[i].FullPath, currentFullPath, StringComparison.OrdinalIgnoreCase)) {
				currentIndex = i;
				break;
			}
		}

		if (currentIndex < 0) {
			return null;
		}

		int dir = stepDelta > 0 ? 1 : -1;
		for (int step = 1; step < entries.Length; step++) {
			int idx = (currentIndex + (step * dir) + entries.Length) % entries.Length;
			FileEntry candidate = entries[idx];
			if (candidate.Kind is FileEntryKind.File or FileEntryKind.Directory
				&& !string.IsNullOrEmpty(candidate.FullPath)) {
				return candidate.FullPath;
			}
		}

		return null;
	}

	public async Task CreateNewFolderInCurrentTabAsync() {
		if (!CanModifyCurrentDirectory || string.IsNullOrEmpty(CurrentLocalDirectoryPath)) {
			return;
		}

		FileOperationResult result = await FileOperationService.Instance.CreateFolderAsync(
			CurrentLocalDirectoryPath,
			preferredName: "新建文件夹",
			context: BuildFileOperationContext()
		);

		if (!result.IsSuccess) {
			if (!string.IsNullOrEmpty(result.ErrorMessage)) {
				StatusMetricsText = result.ErrorMessage;
				if (QueryOwnerHwnd is not null) {
					MessageBoxService.ShowError(result.ErrorMessage);
				}
			}
			return;
		}

		string? createdPath = result.AffectedDestinationPaths.Count > 0 ? result.AffectedDestinationPaths[0] : null;
		await RefreshAfterFileOperationAsync(result, refreshTree: true, autoBeginInlineRenamePath: createdPath);
	}

	public async Task CreateNewFileInCurrentTabAsync(string templateFileName = "新建文本文档.txt") {
		if (!CanModifyCurrentDirectory || string.IsNullOrEmpty(CurrentLocalDirectoryPath)) {
			return;
		}

		FileOperationResult result = await FileOperationService.Instance.CreateFileAsync(
			CurrentLocalDirectoryPath,
			preferredName: templateFileName,
			initialContent: null,
			context: BuildFileOperationContext()
		);

		if (!result.IsSuccess) {
			if (!string.IsNullOrEmpty(result.ErrorMessage)) {
				StatusMetricsText = result.ErrorMessage;
				if (QueryOwnerHwnd is not null) {
					MessageBoxService.ShowError(result.ErrorMessage);
				}
			}
			return;
		}

		string? createdPath = result.AffectedDestinationPaths.Count > 0 ? result.AffectedDestinationPaths[0] : null;
		await RefreshAfterFileOperationAsync(result, refreshTree: false, autoBeginInlineRenamePath: createdPath);
	}

	public async Task CreateNewFromTemplateInCurrentTabAsync(NewItemTemplateEntry template) {
		if (template is null || !CanModifyCurrentDirectory || string.IsNullOrEmpty(CurrentLocalDirectoryPath)) {
			return;
		}

		FileOperationResult result = await FileOperationService.Instance.CreateFromTemplateAsync(
			template,
			CurrentLocalDirectoryPath,
			context: BuildFileOperationContext()
		);

		if (!result.IsSuccess) {
			if (result.Status != FileOperationStatus.Cancelled && !string.IsNullOrEmpty(result.ErrorMessage)) {
				StatusMetricsText = result.ErrorMessage;
				if (QueryOwnerHwnd is not null) {
					MessageBoxService.ShowError(result.ErrorMessage);
				}
			}
			return;
		}

		string? createdPath = result.AffectedDestinationPaths.Count > 0 ? result.AffectedDestinationPaths[0] : null;
		bool isDirTemplate = template.Source == NewItemTemplateSource.UserTemplateDirectory;
		await RefreshAfterFileOperationAsync(result, refreshTree: isDirTemplate, autoBeginInlineRenamePath: createdPath);
	}

	public void OpenNewItemTemplatesDirectory() {
		NewItemTemplateService.Instance.EnsureDefaultTemplatesSeeded();
		string dir = NewItemTemplateService.Instance.TemplatesDirectoryPath;
		ExplorerLocation loc = ExplorerLocation.FromLocalPath(dir);
		foreach (ExplorerTabViewModel existing in Tabs) {
			if (existing.CurrentLocation == loc) {
				ActivateTab(existing);
				return;
			}
		}
		_ = OpenNewTab(loc, activate: true);
	}

	public void OpenCurrentDirectoryInSystemExplorer() {
		if (ActiveTab is not null) {
			OpenTabWithSelectionInSystemExplorer(ActiveTab);
			return;
		}
		OpenLocationInSystemExplorer(CurrentLocation);
	}

	private void OpenTabWithSelectionInSystemExplorer(ExplorerTabViewModel tab) {
		List<FileEntry> selected = tab.SelectionModel.GetSelectedEntries(tab.Entries);
		if (selected.Count > 0 && tab.CurrentLocation.Kind is LocationKind.LocalPath or LocationKind.QuickAccess or LocationKind.ThisPc or LocationKind.Search) {
			// 以当前焦点项为锚点，优先同步复刻同一父目录下的全部多选项目（兼容常规目录、搜索结果与展开视图）
			string? anchorPath = tab.GetFocusedItemPath();
			List<string> orderedLocalPaths = new(selected.Count);
			if (!string.IsNullOrWhiteSpace(anchorPath)
				&& !ExplorerLocation.TryParseArchiveVirtualPath(anchorPath, out _, out _)) {
				foreach (FileEntry e in selected) {
					if (string.Equals(e.FullPath, anchorPath, StringComparison.OrdinalIgnoreCase)) {
						orderedLocalPaths.Add(e.FullPath);
						break;
					}
				}
			}
			foreach (FileEntry e in selected) {
				if (!string.IsNullOrWhiteSpace(e.FullPath)
					&& !ExplorerLocation.TryParseArchiveVirtualPath(e.FullPath, out _, out _)
					&& !orderedLocalPaths.Contains(e.FullPath)) {
					orderedLocalPaths.Add(e.FullPath);
				}
			}

			if (orderedLocalPaths.Count > 0) {
				if (tab.CurrentLocation.Kind == LocationKind.ThisPc && orderedLocalPaths.Count == 1) {
					RevealPathInSystemExplorer(orderedLocalPaths[0], selectTarget: false);
					return;
				}
				_ = ShellIntegrationService.Instance.RevealPathsInSystemExplorer(orderedLocalPaths);
				return;
			}
		}

		OpenLocationInSystemExplorer(tab.CurrentLocation);
	}

	public void OpenLocationInSystemExplorer(ExplorerLocation loc) {
		if (loc.Kind == LocationKind.LocalPath && !string.IsNullOrWhiteSpace(loc.Path)) {
			RevealPathInSystemExplorer(loc.Path, selectTarget: false);
			return;
		}
		if (loc.IsArchiveLocation && !string.IsNullOrWhiteSpace(loc.Path)) {
			RevealPathInSystemExplorer(loc.Path, selectTarget: true);
			return;
		}
		string shellTarget = loc.Kind switch {
			LocationKind.RecycleBin => "shell:RecycleBinFolder",
			LocationKind.QuickAccess => "shell:Quick access",
			_ => "shell:MyComputerFolder",
		};
		_ = ShellIntegrationService.Instance.OpenShellLocationInSystemExplorer(shellTarget);
	}

	public void CopySelectionToClipboard() {
		if (ActiveTab is not null && ActiveTab.CurrentLocation.IsArchiveLocation) {
			_ = CopyArchiveSelectionToClipboardAsync();
			return;
		}

		List<FileEntry> selected = GetSelectedOperableEntries();
		if (selected.Count == 0) {
			return;
		}

		List<string> paths = new(selected.Count);
		foreach (FileEntry entry in selected) {
			paths.Add(entry.FullPath);
		}

		if (ExplorerClipboardService.Instance.SetFileClipboard(paths, isCut: false)) {
			StatusMetricsText = $"已复制 {paths.Count} 个项目到剪贴板";
		}
	}

	public void CutSelectionToClipboard() {
		// 压缩包视图为只读，按 Ctrl+X 剪切同样按安全复制解包到剪贴板（不破坏原压缩包，可直接粘贴到本软件或桌面/外部应用）
		if (ActiveTab is not null && ActiveTab.CurrentLocation.IsArchiveLocation) {
			_ = CopyArchiveSelectionToClipboardAsync();
			return;
		}

		List<FileEntry> selected = GetSelectedOperableEntries();
		if (selected.Count == 0) {
			return;
		}

		List<string> paths = new(selected.Count);
		foreach (FileEntry entry in selected) {
			paths.Add(entry.FullPath);
		}

		if (ExplorerClipboardService.Instance.SetFileClipboard(paths, isCut: true)) {
			StatusMetricsText = $"已剪切 {paths.Count} 个项目";
		}
	}

	internal async Task<bool> CopyArchiveSelectionToClipboardAsync() {
		if (ActiveTab is null || !ActiveTab.CurrentLocation.IsArchiveLocation) {
			return false;
		}

		string archivePath = ActiveTab.CurrentLocation.Path;
		string baseInner = ActiveTab.CurrentLocation.Query;
		List<FileEntry> archSelected = ActiveTab.SelectionModel.GetSelectedEntries(ActiveTab.Entries);
		List<string> inners = [];
		foreach (FileEntry item in archSelected) {
			if (ExplorerLocation.TryParseArchiveVirtualPath(item.FullPath, out _, out string inner) && inner.Length > 0) {
				inners.Add(inner);
			}
		}

		if (inners.Count == 0) {
			return false;
		}

		StatusMetricsText = $"正在准备压缩包内 {inners.Count} 个项目...";
		IReadOnlyList<string> stagedPaths = await Task.Run(() => {
			_ = ArchiveFileSystemProvider.Instance.StageEntriesToTempForDragDrop(
				archivePath,
				inners,
				baseInner,
				out IReadOnlyList<string> staged
			);
			return staged;
		});

		bool ok = false;
		System.Windows.Threading.Dispatcher? uiDispatcher = System.Windows.Application.Current?.Dispatcher;
		if (uiDispatcher is not null && !uiDispatcher.CheckAccess()) {
			await uiDispatcher.InvokeAsync(() => {
				ok = ExplorerClipboardService.Instance.SetArchiveEntriesClipboard(
					archivePath,
					baseInner,
					inners,
					stagedPaths
				);
			});
		} else {
			ok = ExplorerClipboardService.Instance.SetArchiveEntriesClipboard(
				archivePath,
				baseInner,
				inners,
				stagedPaths
			);
		}

		if (ok) {
			StatusMetricsText = $"已复制压缩包内 {inners.Count} 个项目";
		} else {
			StatusMetricsText = "复制压缩包内容到剪贴板失败";
		}
		return ok;
	}

	public void CopySelectedPathsAsText() {
		if (ActiveTab is null) {
			return;
		}

		List<FileEntry> selected = ActiveTab.SelectionModel.GetSelectedEntries(ActiveTab.Entries);
		if (selected.Count == 0) {
			if (ExplorerClipboardService.Instance.SetPlainText(ActiveTab.AddressText)) {
				NotifyPathCopied(ActiveTab.AddressText);
			}
			return;
		}

		StringBuilder sb = new();
		for (int i = 0; i < selected.Count; i++) {
			if (i > 0) {
				_ = sb.AppendLine();
			}
			_ = sb.Append(selected[i].FullPath);
		}

		if (ExplorerClipboardService.Instance.SetPlainText(sb.ToString())) {
			StatusMetricsText = selected.Count == 1
				? $"已复制路径: {selected[0].FullPath}"
				: $"已复制 {selected.Count} 个项目的完整路径";
		}
	}

	public async Task PasteOrSmartJumpFromClipboardAsync() {
		ClipboardInspectionResult payload = ExplorerClipboardService.Instance.InspectClipboard();

		if (payload.Kind == ClipboardPayloadKind.ArchiveEntries && payload.ArchivePayload is not null) {
			if (!CanModifyCurrentDirectory || string.IsNullOrEmpty(CurrentLocalDirectoryPath)) {
				StatusMetricsText = "当前虚拟视图不支持解压粘贴";
				return;
			}

			ArchiveClipboardPayload arch = payload.ArchivePayload;
			StatusMetricsText = $"正在从“{Path.GetFileName(arch.ArchiveLocalPath)}”解压 {arch.SelectedInnerPaths.Count} 个所选项目...";
			ArchiveExtractResult extractRes = await ArchiveFileSystemProvider.Instance.ExtractItemsToDirectoryAsync(
				arch.ArchiveLocalPath,
				arch.SelectedInnerPaths,
				CurrentLocalDirectoryPath,
				baseInnerFolderToStrip: arch.BaseInnerFolder
			);
			if (!extractRes.IsSuccess) {
				StatusMetricsText = extractRes.ErrorMessage ?? "解压粘贴失败";
				if (QueryOwnerHwnd is not null && !string.IsNullOrEmpty(extractRes.ErrorMessage)) {
					MessageBoxService.ShowError(extractRes.ErrorMessage);
				}
				return;
			}

			await RefreshAffectedDirectoriesAsync(
				[CurrentLocalDirectoryPath],
				preferredSelectionPaths: extractRes.CreatedTopLevelPaths,
				statusMetricsOverride: $"已从压缩包解压 {extractRes.ExtractedFileCount:N0} 个文件"
			);
			return;
		}

		if (payload.Kind == ClipboardPayloadKind.NavigableTextPath && !string.IsNullOrEmpty(payload.NavigableTextPath)) {
			SubmitAddressInput(payload.NavigableTextPath);
			StatusMetricsText = $"智能跳转: {payload.NavigableTextPath}";
			return;
		}

		if (payload.Kind is ClipboardPayloadKind.ImageBitmap or ClipboardPayloadKind.PlainTextContent) {
			if (!CanModifyCurrentDirectory || string.IsNullOrEmpty(CurrentLocalDirectoryPath)) {
				StatusMetricsText = "当前虚拟视图不支持保存剪贴板文件";
				return;
			}

			if (!ExplorerClipboardService.Instance.TryExtractDirectPasteFilePayload(out string suggestedName, out byte[] fileBytes)) {
				StatusMetricsText = "无法读取剪贴板图像或文本内容";
				return;
			}

			FileOperationResult createResult = await FileOperationService.Instance.CreateFileAsync(
				CurrentLocalDirectoryPath,
				suggestedName,
				fileBytes,
				BuildFileOperationContext()
			);
			if (!createResult.IsSuccess) {
				if (!string.IsNullOrEmpty(createResult.ErrorMessage)) {
					StatusMetricsText = createResult.ErrorMessage;
					if (QueryOwnerHwnd is not null) {
						MessageBoxService.ShowError(createResult.ErrorMessage);
					}
				}
				return;
			}

			string savedLeaf = createResult.AffectedDestinationPaths.Count > 0
				? Path.GetFileName(createResult.AffectedDestinationPaths[0])
				: suggestedName;
			string kindLabel = payload.Kind == ClipboardPayloadKind.ImageBitmap ? "截图图像" : "文本内容";
			FileOperationResult displayResult = new() {
				Kind = createResult.Kind,
				Status = createResult.Status,
				AffectedDestinationPaths = createResult.AffectedDestinationPaths,
				AffectedDirectories = createResult.AffectedDirectories,
				StatusMessage = $"已将剪贴板{kindLabel}保存为: {savedLeaf}",
			};
			await RefreshAfterFileOperationAsync(displayResult, refreshTree: false);
			return;
		}

		if (payload.Kind != ClipboardPayloadKind.FileDrop || payload.FilePaths.Count == 0) {
			return;
		}

		if (!CanModifyCurrentDirectory || string.IsNullOrEmpty(CurrentLocalDirectoryPath)) {
			StatusMetricsText = "当前虚拟视图不支持粘贴文件";
			return;
		}

		FileOperationContext ctx = BuildFileOperationContext();
		string destDir = CurrentLocalDirectoryPath;
		if (payload.IsMoveEffect) {
			FileOperationResult? moveResult = await ExecuteOperationWithLockRecoveryAsync(
				payload.FilePaths,
				$"移动 {payload.FilePaths.Count} 个项目",
				() => FileOperationService.Instance.MoveAsync(payload.FilePaths, destDir, ctx)
			);
			if (moveResult is null) {
				return;
			}
			ExplorerClipboardService.Instance.CompletePendingCutOperation();
			await RefreshAfterFileOperationAsync(moveResult, refreshTree: true);
			string moveMsg = payload.FilePaths.Count == 1
				? $"已移动“{Path.GetFileName(payload.FilePaths[0])}”"
				: $"已移动 {payload.FilePaths.Count} 项";
			PublishFileOperationUndoToast(moveMsg, IconNameEnum.FolderArrowRight_Regular);
			return;
		}

		FileOperationResult result = await FileOperationService.Instance.CopyAsync(payload.FilePaths, destDir, ctx);
		if (!result.IsSuccess) {
			if (result.Status != FileOperationStatus.Cancelled && !string.IsNullOrEmpty(result.ErrorMessage)) {
				StatusMetricsText = result.ErrorMessage;
				if (QueryOwnerHwnd is not null) {
					MessageBoxService.ShowError(result.ErrorMessage);
				}
			}
			return;
		}

		await RefreshAfterFileOperationAsync(result, refreshTree: true);
	}

	public async Task DeleteSelectionAsync(bool permanent) {
		if (ActiveTab is null) {
			return;
		}

		if (ActiveTab.CurrentLocation.Kind == LocationKind.RecycleBin) {
			await PermanentDeleteSelectedRecycleBinItemsAsync();
			return;
		}

		if (!CanModifyCurrentDirectory) {
			return;
		}

		List<FileEntry> selected = GetSelectedOperableEntries();
		if (selected.Count == 0) {
			return;
		}

		int anchorRowAfterDelete = Math.Max(0, ActiveTab.SelectionModel.FocusedIndex);
		List<string> paths = new(selected.Count);
		bool hasDirectory = false;
		foreach (FileEntry entry in selected) {
			paths.Add(entry.FullPath);
			if (entry.IsDirectoryLike) {
				hasDirectory = true;
			}
		}

		FileOperationResult? result = await ExecuteOperationWithLockRecoveryAsync(
			paths,
			permanent ? "永久删除所选项目" : "将所选项目移入回收站",
			() => FileOperationService.Instance.DeleteAsync(
				paths,
				permanent: permanent,
				context: BuildFileOperationContext()
			)
		);

		if (result is null) {
			return;
		}

		await RefreshAfterFileOperationAsync(result, refreshTree: hasDirectory, fallbackSelectIndex: anchorRowAfterDelete);
		if (!permanent) {
			string delMsg = paths.Count == 1
				? $"已将“{Path.GetFileName(paths[0])}”移至回收站"
				: $"已将 {paths.Count} 项移至回收站";
			PublishFileOperationUndoToast(delMsg, IconNameEnum.Delete_Regular);
		}
	}

	public Task UndoLastFileOperationAsync() => UndoFileOperationStepsAsync(1);

	public async Task UndoFileOperationStepsAsync(int stepCount) {
		if (stepCount <= 0 || !FileOperationService.Instance.CanUndo) {
			StatusMetricsText = "没有可撤销的文件操作";
			return;
		}

		FileOperationResult result = await FileOperationService.Instance.UndoStepsAsync(stepCount, BuildFileOperationContext());
		if (!result.IsSuccess) {
			if (result.Status != FileOperationStatus.Cancelled && !string.IsNullOrEmpty(result.ErrorMessage)) {
				StatusMetricsText = result.ErrorMessage;
				if (QueryOwnerHwnd is not null) {
					MessageBoxService.ShowError(result.ErrorMessage);
				}
			}
			return;
		}

		await RefreshAfterFileOperationAsync(result, refreshTree: true);
	}

	public Task RedoLastFileOperationAsync() => RedoFileOperationStepsAsync(1);

	public async Task RedoFileOperationStepsAsync(int stepCount) {
		if (stepCount <= 0 || !FileOperationService.Instance.CanRedo) {
			StatusMetricsText = "没有可重做的文件操作";
			return;
		}

		FileOperationResult result = await FileOperationService.Instance.RedoStepsAsync(stepCount, BuildFileOperationContext());
		if (!result.IsSuccess) {
			if (result.Status != FileOperationStatus.Cancelled && !string.IsNullOrEmpty(result.ErrorMessage)) {
				StatusMetricsText = result.ErrorMessage;
				if (QueryOwnerHwnd is not null) {
					MessageBoxService.ShowError(result.ErrorMessage);
				}
			}
			return;
		}

		await RefreshAfterFileOperationAsync(result, refreshTree: true);
	}

	public void PromptClearUndoRedoHistory() {
		if (!FileOperationService.Instance.CanUndo && !FileOperationService.Instance.CanRedo) {
			return;
		}
		MessageBoxResult choice = SimpleFileExplorer.Framework.Controls.ThemedMessageBox.Show(
			"确定要清空全部已记录的撤销与重做操作历史吗？",
			AppConfig.AppDisplayName,
			MessageBoxButton.YesNo,
			MessageBoxImage.Warning,
			MessageBoxResult.No
		);
		if (choice == MessageBoxResult.Yes) {
			FileOperationService.Instance.ClearHistory();
			StatusMetricsText = "已清空撤销与重做历史记录";
		}
	}

	public void PromptCustomBreadcrumbSeparator() {
		UiSpacingSettingsModel spacing = AppSettingsService.Instance.Model.UiSpacing;
		TextPromptDialogParameter param = new(
			DialogTitle: "自定义面包屑分隔符",
			PromptLabel: "分隔符文本（最多 8 个字符）：",
			InitialText: string.IsNullOrWhiteSpace(spacing.BreadcrumbCustomSeparator) ? ">" : spacing.BreadcrumbCustomSeparator,
			ConfirmButtonText: "应用"
		);
		if (!TextPromptDialog.ShowOKCancel(this, param)) {
			return;
		}
		string trimmed = (param.ResultText ?? string.Empty).Trim();
		if (trimmed.Length == 0) {
			return;
		}
		spacing.BreadcrumbCustomSeparator = trimmed.Length > 8 ? trimmed[..8] : trimmed;
		spacing.BreadcrumbSeparatorStyle = BreadcrumbSeparatorStyle.CustomText;
		spacing.Preset = UiDensityPreset.Custom;
		spacing.NormalizeInPlace();
		AppSettingsService.Instance.SaveAndNotify();
		RaiseUiSpacingPropertiesChanged();
		StatusMetricsText = $"已应用面包屑分隔符：{spacing.BreadcrumbCustomSeparator}";
	}

	public async Task ExecuteFileDropAsync(FileDropRequest request, bool bypassConfirmation = false) {
		if (request.SourcePaths is null || request.SourcePaths.Count == 0) {
			return;
		}
		if (!request.TargetIsRecycleBin && string.IsNullOrWhiteSpace(request.TargetDirectory)) {
			return;
		}

		DragDropConfirmChoice effectiveChoice = request.TargetIsRecycleBin
			? DragDropConfirmChoice.MoveToRecycleBin
			: (request.IsMove ? DragDropConfirmChoice.Move : DragDropConfirmChoice.Copy);

		if (!bypassConfirmation && AppSettingsService.Instance.Model.ConfirmDragDrop) {
			if (ConfirmFileDropCallback is not null) {
				effectiveChoice = ConfirmFileDropCallback(request);
			} else {
				effectiveChoice = ShowThemedDragDropConfirmation(request);
			}

			if (effectiveChoice == DragDropConfirmChoice.Cancel) {
				StatusMetricsText = "已取消拖拽放置";
				return;
			}
		}

		FileOperationContext ctx = BuildFileOperationContext();
		FileOperationResult? result;
		if (request.TargetIsRecycleBin || effectiveChoice == DragDropConfirmChoice.MoveToRecycleBin) {
			result = await ExecuteOperationWithLockRecoveryAsync(
				request.SourcePaths,
				$"将 {request.SourcePaths.Count} 个项目移入回收站",
				() => FileOperationService.Instance.DeleteAsync(request.SourcePaths, permanent: false, ctx)
			);
			if (result is null) {
				return;
			}
		} else if (effectiveChoice == DragDropConfirmChoice.Move) {
			result = await ExecuteOperationWithLockRecoveryAsync(
				request.SourcePaths,
				$"移动 {request.SourcePaths.Count} 个项目",
				() => FileOperationService.Instance.MoveAsync(request.SourcePaths, request.TargetDirectory, ctx)
			);
			if (result is null) {
				return;
			}
		} else {
			result = await FileOperationService.Instance.CopyAsync(request.SourcePaths, request.TargetDirectory, ctx);
			if (!result.IsSuccess) {
				if (result.Status != FileOperationStatus.Cancelled && !string.IsNullOrEmpty(result.ErrorMessage)) {
					StatusMetricsText = result.ErrorMessage;
					if (QueryOwnerHwnd is not null) {
						MessageBoxService.ShowError(result.ErrorMessage);
					}
				}
				return;
			}
		}

		await RefreshAfterFileOperationAsync(result, refreshTree: true);
		if (request.TargetIsRecycleBin || effectiveChoice == DragDropConfirmChoice.MoveToRecycleBin) {
			string trashMsg = request.SourcePaths.Count == 1
				? $"已将“{Path.GetFileName(request.SourcePaths[0])}”移至回收站"
				: $"已将 {request.SourcePaths.Count} 项移至回收站";
			PublishFileOperationUndoToast(trashMsg, IconNameEnum.Delete_Regular);
		} else if (effectiveChoice == DragDropConfirmChoice.Move) {
			string dropMoveMsg = request.SourcePaths.Count == 1
				? $"已移动“{Path.GetFileName(request.SourcePaths[0])}”"
				: $"已移动 {request.SourcePaths.Count} 项";
			PublishFileOperationUndoToast(dropMoveMsg, IconNameEnum.FolderArrowRight_Regular);
		}
	}

	private DragDropConfirmChoice ShowThemedDragDropConfirmation(FileDropRequest request) {
		try {
			DragDropConfirmDialogParameter param = new(request);
			_ = DragDropConfirmDialog.ShowDialog(this, param);
			if (param.Choice != DragDropConfirmChoice.Cancel && param.DisableConfirmDragDrop) {
				AppSettingsService.Instance.Model.ConfirmDragDrop = false;
				AppSettingsService.Instance.SaveAndNotify();
			}
			return param.Choice;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return request.TargetIsRecycleBin
				? DragDropConfirmChoice.MoveToRecycleBin
				: (request.IsMove ? DragDropConfirmChoice.Move : DragDropConfirmChoice.Copy);
		}
	}

	// ==================== M24 原生“回收站”还原 / 彻底删除 / 清空操作 ====================

	public async Task RestoreSelectedRecycleBinItemsAsync() {
		if (ActiveTab is null || ActiveTab.CurrentLocation.Kind != LocationKind.RecycleBin) {
			return;
		}
		List<FileEntry> selected = ActiveTab.SelectionModel.GetSelectedEntries(ActiveTab.Entries);
		if (selected.Count == 0) {
			return;
		}
		List<string> paths = new(selected.Count);
		foreach (FileEntry e in selected) {
			paths.Add(e.FullPath);
		}
		await RestoreRecycleBinPathsAsync(paths);
	}

	public async Task RestoreAllRecycleBinItemsAsync() {
		if (ActiveTab is null || ActiveTab.CurrentLocation.Kind != LocationKind.RecycleBin || ActiveTab.Entries.Length == 0) {
			return;
		}
		List<string> paths = new(ActiveTab.Entries.Length);
		foreach (FileEntry e in ActiveTab.Entries) {
			paths.Add(e.FullPath);
		}
		await RestoreRecycleBinPathsAsync(paths);
	}

	private async Task RestoreRecycleBinPathsAsync(IReadOnlyList<string> backingPaths) {
		RecycleBinOperationResult res = await RecycleBinService.Instance.RestoreItemsAsync(backingPaths);
		StatusMetricsText = res.StatusMessage;
		if (!res.IsSuccess && !string.IsNullOrEmpty(res.ErrorMessage)) {
			MessageBoxService.ShowError(res.ErrorMessage);
		}
		if (res.AffectedDirectories.Count > 0) {
			await RefreshAffectedDirectoriesAsync(res.AffectedDirectories);
			ExplorerWindowManager.Instance.BroadcastDirectoriesChanged(res.AffectedDirectories, initiator: this);
		}
		if (ActiveTab is not null && ActiveTab.CurrentLocation.Kind == LocationKind.RecycleBin) {
			await NavigateTabAsync(ActiveTab, ExplorerLocation.RecycleBin, recordHistory: false, syncTree: false);
		}
	}

	public async Task PermanentDeleteSelectedRecycleBinItemsAsync() {
		if (ActiveTab is null || ActiveTab.CurrentLocation.Kind != LocationKind.RecycleBin) {
			return;
		}
		List<FileEntry> selected = ActiveTab.SelectionModel.GetSelectedEntries(ActiveTab.Entries);
		if (selected.Count == 0) {
			return;
		}

		string label = selected.Count == 1 ? $"“{selected[0].Name}”" : $"选中的 {selected.Count} 个项目";
		if (!MessageBoxService.ShowYesNoWarning($"确定要从回收站彻底永久删除 {label} 吗？\n\n此操作不可撤销！")) {
			return;
		}

		List<string> paths = new(selected.Count);
		foreach (FileEntry e in selected) {
			paths.Add(e.FullPath);
		}

		RecycleBinOperationResult res = await RecycleBinService.Instance.DeletePermanentlyAsync(paths);
		StatusMetricsText = res.StatusMessage;
		if (!res.IsSuccess && !string.IsNullOrEmpty(res.ErrorMessage)) {
			MessageBoxService.ShowError(res.ErrorMessage);
		}
		if (ActiveTab.CurrentLocation.Kind == LocationKind.RecycleBin) {
			await NavigateTabAsync(ActiveTab, ExplorerLocation.RecycleBin, recordHistory: false, syncTree: false);
		}
	}

	public async Task EmptyRecycleBinWithConfirmAsync() {
		RecycleBinSummary summary = RecycleBinService.Instance.QuerySummary();
		if (!summary.HasItems) {
			StatusMetricsText = "回收站当前已为空";
			return;
		}

		string countHint = summary.ItemCount > 0 ? $"（共 {summary.ItemCount:N0} 个项目，{FileFormatHelper.FormatSize(summary.TotalBytes)}）" : string.Empty;
		if (!MessageBoxService.ShowYesNoWarning($"确定要永久清空回收站中的所有内容{countHint}吗？\n\n清空后将无法还原！")) {
			return;
		}

		nint hwnd = QueryOwnerHwnd?.Invoke() ?? 0;
		RecycleBinOperationResult res = await RecycleBinService.Instance.EmptyRecycleBinAsync(hwnd, silent: true);
		StatusMetricsText = res.StatusMessage;
		if (!res.IsSuccess && !string.IsNullOrEmpty(res.ErrorMessage)) {
			MessageBoxService.ShowError(res.ErrorMessage);
		}
	}

	private async Task RefreshAfterFileOperationAsync(
		FileOperationResult result,
		bool refreshTree,
		int fallbackSelectIndex = -1,
		string? autoBeginInlineRenamePath = null
	) {
		await RefreshAffectedDirectoriesAsync(
			result.AffectedDirectories,
			preferredSelectionPaths: result.AffectedDestinationPaths,
			fallbackRowIndex: fallbackSelectIndex,
			statusMetricsOverride: result.StatusMessage,
			autoBeginInlineRenamePath: autoBeginInlineRenamePath,
			refreshTreeNodes: refreshTree
		);

		if (refreshTree) {
			RefreshRecycleBinBadgeAcrossTrees();
		}

		ExplorerWindowManager.Instance.BroadcastDirectoriesChanged(result.AffectedDirectories, initiator: this);
	}

	public async Task RefreshAffectedDirectoriesAsync(
		IReadOnlyList<string> affectedDirectories,
		IReadOnlyList<string>? preferredSelectionPaths = null,
		int fallbackRowIndex = -1,
		string? statusMetricsOverride = null,
		string? autoBeginInlineRenamePath = null,
		bool refreshTreeNodes = true
	) {
		if (affectedDirectories is null || affectedDirectories.Count == 0) {
			if (!string.IsNullOrEmpty(statusMetricsOverride)) {
				StatusMetricsText = statusMetricsOverride;
			}
			return;
		}

		HashSet<string> affectedSet = new(StringComparer.OrdinalIgnoreCase);
		foreach (string dir in affectedDirectories) {
			if (!string.IsNullOrWhiteSpace(dir)) {
				_ = affectedSet.Add(ExplorerLocation.NormalizeLocalPath(dir));
			}
		}

		if (refreshTreeNodes) {
			foreach (string dir in affectedSet) {
				await RefreshDirectoryNodeAcrossLoadedTreesAsync(dir);
			}
		}

		Task? activeReloadTask = null;
		foreach (ExplorerTabViewModel tab in Tabs) {
			if (tab.CurrentLocation.Kind != LocationKind.LocalPath || !affectedSet.Contains(tab.CurrentLocation.Path)) {
				continue;
			}

			if (ReferenceEquals(tab, ActiveTab)) {
				CaptureOutgoingScrollOffsets();
				double prevVertical = tab.VerticalScrollOffset;
				string? prevFocus = tab.GetFocusedItemPath();
				bool hasPreferredInThisTab = false;
				if (preferredSelectionPaths is not null) {
					foreach (string p in preferredSelectionPaths) {
						string? pDir = Path.GetDirectoryName(p);
						if (pDir is not null && string.Equals(ExplorerLocation.NormalizeLocalPath(pDir), tab.CurrentLocation.Path, StringComparison.OrdinalIgnoreCase)) {
							hasPreferredInThisTab = true;
							break;
						}
					}
				}

				activeReloadTask = NavigateTabAsync(
					tab,
					tab.CurrentLocation,
					recordHistory: false,
					selectChildFullPath: hasPreferredInThisTab ? null : prevFocus,
					restoreVerticalOffset: prevVertical,
					syncTree: false,
					multiSelectPaths: hasPreferredInThisTab ? preferredSelectionPaths : null,
					fallbackSelectIndex: fallbackRowIndex,
					statusMetricsOverride: statusMetricsOverride,
					autoInlineRenamePath: hasPreferredInThisTab ? autoBeginInlineRenamePath : null
				);
			} else {
				tab.HasLoadedOnce = false;
			}
		}

		if (activeReloadTask is not null) {
			await activeReloadTask;
		} else if (!string.IsNullOrEmpty(statusMetricsOverride)) {
			StatusMetricsText = statusMetricsOverride;
		}
	}

	private void OnUndoHistoryChanged() {
		System.Windows.Threading.Dispatcher? uiDispatcher = Application.Current?.Dispatcher;
		if (uiDispatcher is not null && !uiDispatcher.CheckAccess()) {
			_ = uiDispatcher.BeginInvoke(SyncUndoRedoStateFromService);
			return;
		}
		SyncUndoRedoStateFromService();
	}

	private void SyncUndoRedoStateFromService() {
		bool canUndo = FileOperationService.Instance.CanUndo;
		bool canRedo = FileOperationService.Instance.CanRedo;
		CanUndoFileOperation = canUndo;
		CanRedoFileOperation = canRedo;

		string undoKeys = KeyboardShortcutService.Instance.GetCombinedDisplayText(ShortcutActionIds.FileUndo);
		string undoSuffix = string.IsNullOrEmpty(undoKeys) ? string.Empty : $" ({undoKeys})";
		string? undoDesc = FileOperationService.Instance.NextUndoDescription;
		UndoOperationTooltip = canUndo && !string.IsNullOrEmpty(undoDesc)
			? $"撤销：{undoDesc}{undoSuffix}"
			: $"撤销{undoSuffix}";

		string redoKeys = KeyboardShortcutService.Instance.GetCombinedDisplayText(ShortcutActionIds.FileRedo);
		string redoSuffix = string.IsNullOrEmpty(redoKeys) ? string.Empty : $" ({redoKeys})";
		string? redoDesc = FileOperationService.Instance.NextRedoDescription;
		RedoOperationTooltip = canRedo && !string.IsNullOrEmpty(redoDesc)
			? $"重做：{redoDesc}{redoSuffix}"
			: $"重做{redoSuffix}";

		UndoFileOperationCommand.RaiseCanExecuteChanged();
		RedoFileOperationCommand.RaiseCanExecuteChanged();
	}

	#endregion

	#region M5 系统集成、双轨制菜单动作与防抖实时目录同步

	public void OpenTerminalAt(string directoryPath, TerminalKind kind = TerminalKind.AutoPreferred) {
		if (ShellIntegrationService.Instance.OpenTerminal(directoryPath, kind)) {
			StatusMetricsText = $"已启动终端: {directoryPath}";
		} else {
			StatusMetricsText = $"无法启动终端: {directoryPath}";
		}
	}

	public void ShowPropertiesForSelectedOrCurrent() {
		if (ActiveTab is null) {
			return;
		}

		List<FileEntry> selected = ActiveTab.SelectionModel.GetSelectedEntries(ActiveTab.Entries);
		if (selected.Count > 0) {
			List<string> paths = new(selected.Count);
			foreach (FileEntry item in selected) {
				if (!string.IsNullOrWhiteSpace(item.FullPath) && !ExplorerLocation.TryParseArchiveVirtualPath(item.FullPath, out _, out _)) {
					paths.Add(item.FullPath);
				}
			}
			if (paths.Count > 0) {
				ShowPropertiesForPaths(paths);
				return;
			}
		}

		if (!string.IsNullOrEmpty(CurrentLocalDirectoryPath)) {
			ShowPropertiesForPath(CurrentLocalDirectoryPath);
		}
	}

	public void ShowPropertiesForPath(string targetPath) {
		nint hwnd = QueryOwnerHwnd?.Invoke() ?? 0;
		if (!ShellIntegrationService.Instance.ShowPropertiesDialog(hwnd, targetPath)) {
			StatusMetricsText = $"无法打开属性窗口: {targetPath}";
		}
	}

	public void ShowPropertiesForPaths(IReadOnlyList<string> targetPaths) {
		if (targetPaths is null || targetPaths.Count == 0) {
			return;
		}
		if (targetPaths.Count == 1) {
			ShowPropertiesForPath(targetPaths[0]);
			return;
		}
		nint hwnd = QueryOwnerHwnd?.Invoke() ?? 0;
		if (!ShellIntegrationService.Instance.ShowPropertiesDialog(hwnd, targetPaths)) {
			StatusMetricsText = $"无法打开所选 {targetPaths.Count:N0} 项的属性窗口";
		}
	}

	public void ShowOpenWithForPath(string filePath) {
		nint hwnd = QueryOwnerHwnd?.Invoke() ?? 0;
		if (!ShellIntegrationService.Instance.ShowOpenWithDialog(hwnd, filePath)) {
			StatusMetricsText = $"无法打开“打开方式”: {Path.GetFileName(filePath)}";
		}
	}

	public void RevealPathInSystemExplorer(string targetPath, bool selectTarget = true) => _ = ShellIntegrationService.Instance.RevealInSystemExplorer(targetPath, selectTarget);

	public void RevealPathsInSystemExplorer(IReadOnlyList<string> targetPaths) => _ = ShellIntegrationService.Instance.RevealPathsInSystemExplorer(targetPaths);

	public bool ShowNativeShellMenu(
		IReadOnlyList<string> targetPaths,
		Point screenPixelPoint,
		bool isFolderBackground,
		bool includeExtendedVerbs
	) {
		nint hwnd = QueryOwnerHwnd?.Invoke() ?? 0;
		if (hwnd == 0 || targetPaths is null || targetPaths.Count == 0) {
			return false;
		}
		return ShellIntegrationService.Instance.ShowNativeContextMenu(
			hwnd,
			targetPaths,
			screenPixelPoint,
			isFolderBackground: isFolderBackground,
			includeExtendedVerbs: includeExtendedVerbs
		);
	}

	public void ToggleQuickAccessPin(string directoryPath, string? customTitle = null) {
		if (string.IsNullOrWhiteSpace(directoryPath)) {
			return;
		}

		if (QuickAccessService.Instance.TryGetItem(directoryPath, out QuickAccessItemModel? existingPin, out int existingIndex)
			&& existingPin is not null) {
			string capturedPath = existingPin.Path;
			string capturedTitle = string.IsNullOrWhiteSpace(existingPin.Title) ? Path.GetFileName(capturedPath) : existingPin.Title;
			IconNameEnum capturedIcon = existingPin.Icon;
			int capturedIndex = existingIndex;

			if (QuickAccessService.Instance.Unpin(directoryPath)) {
				StatusMetricsText = $"已取消固定“{capturedTitle}”";
				PublishUndoToast(
					$"已取消固定“{capturedTitle}”",
					IconNameEnum.PinOff_Regular,
					() => {
						if (QuickAccessService.Instance.PinAt(capturedPath, capturedIndex, capturedTitle, capturedIcon)) {
							StatusMetricsText = $"已恢复快速访问“{capturedTitle}”";
							if (ActiveTab is not null && ActiveTab.CurrentLocation.Kind == LocationKind.QuickAccess) {
								_ = NavigateTabAsync(ActiveTab, ExplorerLocation.QuickAccess, recordHistory: false, syncTree: false);
							}
							RaiseCommandBarContextualStateChanged();
						}
						return Task.CompletedTask;
					}
				);
			}
		} else {
			if (QuickAccessService.Instance.Pin(directoryPath, customTitle)) {
				StatusMetricsText = $"已固定到快速访问: {customTitle ?? Path.GetFileName(directoryPath)}";
			}
		}

		// 若当前正打开“快速访问”虚拟视图，同步刷新列表
		if (ActiveTab is not null && ActiveTab.CurrentLocation.Kind == LocationKind.QuickAccess) {
			_ = NavigateTabAsync(ActiveTab, ExplorerLocation.QuickAccess, recordHistory: false, syncTree: false);
		}
		RaiseCommandBarContextualStateChanged();
	}

	public void PinDirectoriesToQuickAccessAt(IReadOnlyList<string> directoryPaths, int insertIndex) {
		if (directoryPaths is null || directoryPaths.Count == 0) {
			return;
		}

		bool changed = QuickAccessService.Instance.PinManyAt(directoryPaths, insertIndex, out int addedCount, out int movedCount);
		if (!TreeController.QuickAccessRoot.IsExpanded) {
			_ = TreeController.ExpandNodeAsync(TreeController.QuickAccessRoot);
		}

		if (changed) {
			if (addedCount == 1 && movedCount == 0) {
				ExplorerLocation loc = ExplorerLocation.FromLocalPath(directoryPaths[0]);
				StatusMetricsText = $"已固定到快速访问: {loc.DisplayName}";
			} else if (addedCount > 1) {
				StatusMetricsText = $"已固定 {addedCount} 个文件夹到快速访问";
			} else if (movedCount > 0) {
				StatusMetricsText = "已调整快速访问排序";
			}

			if (ActiveTab is not null && ActiveTab.CurrentLocation.Kind == LocationKind.QuickAccess) {
				_ = NavigateTabAsync(ActiveTab, ExplorerLocation.QuickAccess, recordHistory: false, syncTree: false);
			}
			RaiseCommandBarContextualStateChanged();
		} else {
			StatusMetricsText = "该文件夹已在快速访问中";
		}
	}

	public void PromptRenameQuickAccessPin(string directoryPath, string currentTitle) {
		if (string.IsNullOrWhiteSpace(directoryPath)) {
			return;
		}

		TextPromptDialogParameter param = new(
			DialogTitle: "重命名快速访问项",
			PromptLabel: $"设置“{directoryPath}”在左侧快速访问栏中的显示别名：",
			InitialText: string.IsNullOrWhiteSpace(currentTitle) ? Path.GetFileName(directoryPath) : currentTitle,
			ConfirmButtonText: "确定"
		);

		if (!TextPromptDialog.ShowOKCancel(this, param) || string.IsNullOrWhiteSpace(param.ResultText)) {
			return;
		}

		if (QuickAccessService.Instance.Rename(directoryPath, param.ResultText)) {
			StatusMetricsText = $"已更新快速访问别名: {param.ResultText.Trim()}";
			if (ActiveTab is not null && ActiveTab.CurrentLocation.Kind == LocationKind.QuickAccess) {
				_ = NavigateTabAsync(ActiveTab, ExplorerLocation.QuickAccess, recordHistory: false, syncTree: false);
			}
		}
	}

	public void MoveQuickAccessPinRelative(string directoryPath, int delta) {
		if (string.IsNullOrWhiteSpace(directoryPath)) {
			return;
		}
		if (QuickAccessService.Instance.MoveRelative(directoryPath, delta)
			&& ActiveTab is not null
			&& ActiveTab.CurrentLocation.Kind == LocationKind.QuickAccess) {
			_ = NavigateTabAsync(ActiveTab, ExplorerLocation.QuickAccess, recordHistory: false, syncTree: false);
		}
	}

	public void CopySpecificPathToClipboard(string targetPath) {
		if (string.IsNullOrWhiteSpace(targetPath)) {
			return;
		}
		string norm = ExplorerLocation.NormalizeLocalPath(targetPath);
		if (ExplorerClipboardService.Instance.SetFileClipboard([norm], isCut: false)) {
			StatusMetricsText = $"已复制“{Path.GetFileName(norm)}”到剪贴板";
		}
	}

	public void CutSpecificPathToClipboard(string targetPath) {
		if (string.IsNullOrWhiteSpace(targetPath)) {
			return;
		}
		string norm = ExplorerLocation.NormalizeLocalPath(targetPath);
		if (ExplorerClipboardService.Instance.SetFileClipboard([norm], isCut: true)) {
			StatusMetricsText = $"已剪切“{Path.GetFileName(norm)}”";
		}
	}

	public async Task PromptRenameSpecificDirectoryAsync(FolderTreeNode node) {
		if (node is null || node.Location.Kind != LocationKind.LocalPath || string.IsNullOrWhiteSpace(node.Location.Path)) {
			return;
		}
		string normPath = ExplorerLocation.NormalizeLocalPath(node.Location.Path);
		string currentName = Path.GetFileName(normPath);
		if (string.IsNullOrEmpty(currentName)) {
			return;
		}

		TextPromptDialogParameter param = new(
			DialogTitle: "重命名文件夹",
			PromptLabel: "新文件夹名称：",
			InitialText: currentName,
			ConfirmButtonText: "重命名"
		);
		if (!TextPromptDialog.ShowOKCancel(this, param)) {
			return;
		}

		string trimmed = (param.ResultText ?? string.Empty).Trim();
		if (trimmed.Length == 0 || string.Equals(trimmed, currentName, StringComparison.Ordinal)) {
			return;
		}

		string? parentDir = Path.GetDirectoryName(normPath);
		string newFullPath = !string.IsNullOrEmpty(parentDir) ? Path.Combine(parentDir, trimmed) : normPath;
		bool activeWasRenamedDir = ActiveTab is not null
			&& ActiveTab.CurrentLocation.Kind == LocationKind.LocalPath
			&& string.Equals(ActiveTab.CurrentLocation.Path, normPath, StringComparison.OrdinalIgnoreCase);

		await CommitInlineRenameAsync(normPath, trimmed);

		if (activeWasRenamedDir && ActiveTab is not null && Directory.Exists(newFullPath)) {
			await NavigateTabAsync(ActiveTab, ExplorerLocation.FromLocalPath(newFullPath), recordHistory: false, syncTree: true);
		}
	}

	public async Task PasteFilesIntoTargetDirectoryAsync(string targetDirectory) {
		if (string.IsNullOrWhiteSpace(targetDirectory)) {
			return;
		}

		ClipboardInspectionResult payload = ExplorerClipboardService.Instance.InspectClipboard();
		if (payload.Kind == ClipboardPayloadKind.ArchiveEntries && payload.ArchivePayload is not null) {
			ArchiveClipboardPayload arch = payload.ArchivePayload;
			StatusMetricsText = $"正在从压缩包解压到 {targetDirectory} ...";
			ArchiveExtractResult extractRes = await ArchiveFileSystemProvider.Instance.ExtractItemsToDirectoryAsync(
				arch.ArchiveLocalPath,
				arch.SelectedInnerPaths,
				targetDirectory,
				baseInnerFolderToStrip: arch.BaseInnerFolder
			);
			if (!extractRes.IsSuccess) {
				StatusMetricsText = extractRes.ErrorMessage ?? "解压粘贴失败";
				if (QueryOwnerHwnd is not null && !string.IsNullOrEmpty(extractRes.ErrorMessage)) {
					MessageBoxService.ShowError(extractRes.ErrorMessage);
				}
				return;
			}
			await RefreshAffectedDirectoriesAsync(
				[targetDirectory],
				preferredSelectionPaths: extractRes.CreatedTopLevelPaths,
				statusMetricsOverride: $"已从压缩包解压 {extractRes.ExtractedFileCount:N0} 个文件"
			);
			return;
		}

		if (payload.Kind != ClipboardPayloadKind.FileDrop || payload.FilePaths.Count == 0) {
			return;
		}

		FileOperationContext ctx = BuildFileOperationContext();
		if (payload.IsMoveEffect) {
			FileOperationResult? moveResult = await ExecuteOperationWithLockRecoveryAsync(
				payload.FilePaths,
				$"移动 {payload.FilePaths.Count} 个项目",
				() => FileOperationService.Instance.MoveAsync(payload.FilePaths, targetDirectory, ctx)
			);
			if (moveResult is null) {
				return;
			}
			ExplorerClipboardService.Instance.CompletePendingCutOperation();
			await RefreshAfterFileOperationAsync(moveResult, refreshTree: true);
			string folderMoveMsg = payload.FilePaths.Count == 1
				? $"已移动“{Path.GetFileName(payload.FilePaths[0])}”"
				: $"已移动 {payload.FilePaths.Count} 项";
			PublishFileOperationUndoToast(folderMoveMsg, IconNameEnum.FolderArrowRight_Regular);
			return;
		}

		FileOperationResult result = await FileOperationService.Instance.CopyAsync(payload.FilePaths, targetDirectory, ctx);
		if (!result.IsSuccess) {
			if (result.Status != FileOperationStatus.Cancelled && !string.IsNullOrEmpty(result.ErrorMessage)) {
				StatusMetricsText = result.ErrorMessage;
				if (QueryOwnerHwnd is not null) {
					MessageBoxService.ShowError(result.ErrorMessage);
				}
			}
			return;
		}

		await RefreshAfterFileOperationAsync(result, refreshTree: true);
	}

	public List<string> GetSelectedMutableLocalPaths() {
		List<string> paths = [];
		if (ActiveTab is null || ActiveTab.SelectionModel.SelectedCount == 0 || ActiveTab.Entries.Length == 0) {
			return paths;
		}

		List<FileEntry> selected = ActiveTab.SelectionModel.GetSelectedEntries(ActiveTab.Entries);
		HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
		foreach (FileEntry entry in selected) {
			if (entry.Kind is FileEntryKind.File or FileEntryKind.Directory
				&& !string.IsNullOrWhiteSpace(entry.FullPath)
				&& !ExplorerLocation.TryParseArchiveVirtualPath(entry.FullPath, out _, out _)) {
				string norm = ExplorerLocation.NormalizeLocalPath(entry.FullPath);
				if (seen.Add(norm)) {
					paths.Add(norm);
				}
			}
		}
		return paths;
	}

	public async Task PromptAndTransferSelectedToFolderAsync(bool isMove) {
		List<string> sources = GetSelectedMutableLocalPaths();
		if (sources.Count == 0) {
			return;
		}

		string initialDir = CurrentLocalDirectoryPath ?? Path.GetDirectoryName(sources[0]) ?? string.Empty;
		Microsoft.Win32.OpenFolderDialog dlg = new() {
			Title = isMove
				? $"选择移动 {sources.Count} 个项目的目标文件夹"
				: $"选择复制 {sources.Count} 个项目的目标文件夹",
			InitialDirectory = !string.IsNullOrEmpty(initialDir) && Directory.Exists(initialDir) ? initialDir : string.Empty,
			Multiselect = false,
		};
		bool? accepted = dlg.ShowDialog();
		ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
		if (accepted != true || string.IsNullOrWhiteSpace(dlg.FolderName)) {
			return;
		}

		await TransferSelectedEntriesToDirectoryAsync(dlg.FolderName, isMove);
	}

	public async Task TransferSelectedEntriesToDirectoryAsync(string destinationDirectory, bool isMove) {
		if (string.IsNullOrWhiteSpace(destinationDirectory)) {
			return;
		}

		List<string> sources = GetSelectedMutableLocalPaths();
		if (sources.Count == 0) {
			return;
		}

		string targetDir = ExplorerLocation.NormalizeLocalPath(destinationDirectory);
		if (!Directory.Exists(targetDir)) {
			MessageBoxService.ShowWarning($"目标文件夹不存在：\n{targetDir}");
			FileTransferTargetsService.Instance.RemoveTarget(targetDir);
			return;
		}

		if (FileTransferTargetsService.IsTargetInsideAnySourceDirectory(sources, targetDir, out string? conflict)) {
			MessageBoxService.ShowWarning($"无法将文件夹{(isMove ? "移动" : "复制")}到其自身或子目录中：\n{conflict}");
			return;
		}

		if (isMove) {
			bool allSameParent = true;
			foreach (string src in sources) {
				string? parent = Path.GetDirectoryName(src);
				if (string.IsNullOrEmpty(parent) || !string.Equals(ExplorerLocation.NormalizeLocalPath(parent), targetDir, StringComparison.OrdinalIgnoreCase)) {
					allSameParent = false;
					break;
				}
			}
			if (allSameParent) {
				StatusMetricsText = "所选项目已在目标文件夹中";
				return;
			}
		}

		FileOperationContext ctx = BuildFileOperationContext();
		if (isMove) {
			FileOperationResult? moveResult = await ExecuteOperationWithLockRecoveryAsync(
				sources,
				$"移动 {sources.Count} 个项目",
				() => FileOperationService.Instance.MoveAsync(sources, targetDir, ctx)
			);
			if (moveResult is null) {
				return;
			}
			FileTransferTargetsService.Instance.RecordTarget(targetDir);
			await RefreshAfterFileOperationAsync(moveResult, refreshTree: true);
			string targetName = RecentVisitedLocationsService.ResolveDisplayName(targetDir);
			string msg = sources.Count == 1
				? $"已移动“{Path.GetFileName(sources[0])}”到 {targetName}"
				: $"已移动 {sources.Count} 项到 {targetName}";
			PublishFileOperationUndoToast(msg, IconNameEnum.FolderArrowRight_Regular);
			return;
		}

		FileOperationResult copyResult = await FileOperationService.Instance.CopyAsync(sources, targetDir, ctx);
		if (!copyResult.IsSuccess) {
			if (copyResult.Status != FileOperationStatus.Cancelled && !string.IsNullOrEmpty(copyResult.ErrorMessage)) {
				StatusMetricsText = copyResult.ErrorMessage;
				if (QueryOwnerHwnd is not null) {
					MessageBoxService.ShowError(copyResult.ErrorMessage);
				}
			}
			return;
		}

		FileTransferTargetsService.Instance.RecordTarget(targetDir);
		await RefreshAfterFileOperationAsync(copyResult, refreshTree: true);
		string copyTargetName = RecentVisitedLocationsService.ResolveDisplayName(targetDir);
		string copyMsg = sources.Count == 1
			? $"已复制“{Path.GetFileName(sources[0])}”到 {copyTargetName}"
			: $"已复制 {sources.Count} 项到 {copyTargetName}";
		PublishFileOperationUndoToast(copyMsg, IconNameEnum.Copy_Regular);
	}

	public async Task CreateSubfolderUnderTreeNodeAsync(FolderTreeNode node) {
		if (node is null || node.Location.Kind != LocationKind.LocalPath || string.IsNullOrEmpty(node.Location.Path)) {
			return;
		}

		FileOperationResult result = await FileOperationService.Instance.CreateFolderAsync(
			node.Location.Path,
			preferredName: "新建文件夹",
			context: BuildFileOperationContext()
		);

		if (!result.IsSuccess) {
			if (!string.IsNullOrEmpty(result.ErrorMessage)) {
				StatusMetricsText = result.ErrorMessage;
				if (QueryOwnerHwnd is not null) {
					MessageBoxService.ShowError(result.ErrorMessage);
				}
			}
			return;
		}

		await RefreshDirectoryNodeAcrossLoadedTreesAsync(node.Location.Path);
		await TreeController.ExpandNodeAsync(node);

		string? createdPath = result.AffectedDestinationPaths.Count > 0 ? result.AffectedDestinationPaths[0] : null;
		await RefreshAffectedDirectoriesAsync(
			result.AffectedDirectories,
			preferredSelectionPaths: result.AffectedDestinationPaths,
			statusMetricsOverride: result.StatusMessage,
			autoBeginInlineRenamePath: createdPath
		);
		ExplorerWindowManager.Instance.BroadcastDirectoriesChanged(result.AffectedDirectories, initiator: this);
	}

	public async Task DeleteSpecificPathAsync(string targetPath, bool permanent) {
		if (string.IsNullOrWhiteSpace(targetPath)) {
			return;
		}

		FileOperationResult? result = await ExecuteOperationWithLockRecoveryAsync(
			[targetPath],
			$"删除“{Path.GetFileName(targetPath)}”",
			() => FileOperationService.Instance.DeleteAsync(
				[targetPath],
				permanent: permanent,
				context: BuildFileOperationContext()
			)
		);

		if (result is null) {
			return;
		}

		// 若被删除的目录正是当前打开的目录，自动回退到其父目录
		if (ActiveTab is not null
			&& ActiveTab.CurrentLocation.Kind == LocationKind.LocalPath
			&& string.Equals(ActiveTab.CurrentLocation.Path, ExplorerLocation.NormalizeLocalPath(targetPath), StringComparison.OrdinalIgnoreCase)) {
			ExplorerLocation? parentLoc = ActiveTab.CurrentLocation.GetParent();
			if (parentLoc is not null) {
				await NavigateTabAsync(ActiveTab, parentLoc.Value, recordHistory: false, syncTree: true);
			}
		}

		await RefreshAfterFileOperationAsync(result, refreshTree: true);
		if (!permanent) {
			string leaf = Path.GetFileName(targetPath);
			PublishFileOperationUndoToast(
				$"已将“{(string.IsNullOrEmpty(leaf) ? targetPath : leaf)}”移至回收站",
				IconNameEnum.Delete_Regular
			);
		}
	}

	public void CopyFormattedSinglePathToClipboard(string fullPath, bool isDirectoryLike, PathCopyFormat format) {
		if (string.IsNullOrWhiteSpace(fullPath)) {
			return;
		}
		string name = Path.GetFileName(fullPath);
		if (string.IsNullOrEmpty(name)) {
			name = fullPath;
		}
		string piece = format switch {
			PathCopyFormat.ForwardSlashFullPath => fullPath.Replace('\\', '/'),
			PathCopyFormat.NameOnly => name,
			PathCopyFormat.StemWithoutExtension => isDirectoryLike
				? name
				: Path.GetFileNameWithoutExtension(name),
			PathCopyFormat.ParentDirectory => Path.GetDirectoryName(fullPath) ?? fullPath,
			_ => fullPath,
		};

		if (ExplorerClipboardService.Instance.SetPlainText(piece)) {
			StatusMetricsText = $"已复制: {piece}";
		}
	}

	public void CopyRawTextToClipboardWithFeedback(string text, string feedbackLabel) {
		if (string.IsNullOrWhiteSpace(text)) {
			return;
		}
		if (ExplorerClipboardService.Instance.SetPlainText(text)) {
			StatusMetricsText = $"{feedbackLabel}: {text}";
		}
	}

	public void CopyGroupEntriesPathsToClipboard(FileEntry[]? entries, int startIndex, int count) {
		if (entries is null || count <= 0 || startIndex < 0 || startIndex >= entries.Length) {
			return;
		}

		int end = Math.Min(entries.Length, startIndex + count);
		StringBuilder sb = new();
		int copied = 0;
		for (int i = startIndex; i < end; i++) {
			string path = entries[i].FullPath;
			if (string.IsNullOrWhiteSpace(path)) {
				continue;
			}
			if (copied > 0) {
				_ = sb.AppendLine();
			}
			_ = sb.Append(path);
			copied++;
		}

		if (copied > 0 && ExplorerClipboardService.Instance.SetPlainText(sb.ToString())) {
			StatusMetricsText = copied == 1
				? $"已复制: {sb}"
				: $"已复制此组全部 {copied:N0} 项路径";
		}
	}

	public void CopyFormattedPathsToClipboard(PathCopyFormat format) {
		if (ActiveTab is null) {
			return;
		}

		List<FileEntry> selected = ActiveTab.SelectionModel.GetSelectedEntries(ActiveTab.Entries);
		if (selected.Count == 0) {
			CopySelectedPathsAsText();
			return;
		}

		StringBuilder sb = new();
		for (int i = 0; i < selected.Count; i++) {
			FileEntry item = selected[i];
			string piece = format switch {
				PathCopyFormat.ForwardSlashFullPath => item.FullPath.Replace('\\', '/'),
				PathCopyFormat.NameOnly => item.Name,
				PathCopyFormat.StemWithoutExtension => item.IsDirectoryLike
					? item.Name
					: Path.GetFileNameWithoutExtension(item.Name),
				PathCopyFormat.ParentDirectory => Path.GetDirectoryName(item.FullPath) ?? item.FullPath,
				_ => item.FullPath,
			};

			if (i > 0) {
				_ = sb.AppendLine();
			}
			_ = sb.Append(piece);
		}

		string finalText = sb.ToString();
		if (ExplorerClipboardService.Instance.SetPlainText(finalText)) {
			StatusMetricsText = selected.Count == 1
				? $"已复制: {finalText}"
				: $"已复制 {selected.Count} 项 ({format})";
		}
	}

	public void FlushDeferredDirectoryWatch() {
		DirectoryChangeBatch? pending = Interlocked.Exchange(ref deferredWatchBatch, null);
		if (pending is not null) {
			_ = ApplyLiveDirectoryWatchBatchAsync(pending);
		}
	}

	private void OnDirectoryWatchBatchFromBackground(DirectoryChangeBatch batch) {
		if (isDisposed) {
			return;
		}

		System.Windows.Threading.Dispatcher? uiDispatcher = Application.Current?.Dispatcher;
		if (uiDispatcher is not null && !uiDispatcher.CheckAccess()) {
			_ = uiDispatcher.BeginInvoke(() => HandleDirectoryWatchBatchOnUi(batch));
			return;
		}
		HandleDirectoryWatchBatchOnUi(batch);
	}

	private void HandleDirectoryWatchBatchOnUi(DirectoryChangeBatch batch) {
		if (isDisposed) {
			return;
		}

		if (QueryIsUserInteracting?.Invoke() == true) {
			deferredWatchBatch = MergeWatchBatches(deferredWatchBatch, batch);
			return;
		}

		_ = ApplyLiveDirectoryWatchBatchAsync(batch);
	}

	internal async Task ApplyLiveDirectoryWatchBatchAsync(DirectoryChangeBatch batch) {
		ExplorerTabViewModel? tab = ActiveTab;
		if (tab is null
			|| !tab.HasLoadedOnce
			|| tab.IsLoading
			|| tab.CurrentLocation.Kind != LocationKind.LocalPath
			|| !string.Equals(tab.CurrentLocation.Path, batch.WatchedDirectory, StringComparison.OrdinalIgnoreCase)) {
			return;
		}

		long observedVersion = tab.CurrentNavigationVersion;
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		DirectoryLoadOptions loadOptions = new(
			IncludeHidden: ShowHiddenItems,
			IncludeProtectedSystem: settings.ShowProtectedSystemFiles,
			Sort: tab.SortOptions,
			TimeoutMilliseconds: 4000
		);

		DirectoryLoadResult result = await FileSystemService.Instance.LoadDirectoryAsync(
			tab.CurrentLocation,
			loadOptions
		);

		if (isDisposed
			|| !ReferenceEquals(tab, ActiveTab)
			|| tab.IsLoading
			|| observedVersion != tab.CurrentNavigationVersion) {
			return;
		}

		if (!result.IsSuccess) {
			// 若当前监听目录在外部被整体删除，平滑上退到仍然存在的最近祖先目录
			if (result.Status == DirectoryLoadStatus.NotFound) {
				ExplorerLocation? fallbackAncestor = tab.CurrentLocation.GetParent();
				while (fallbackAncestor is { Kind: LocationKind.LocalPath } localAnc
					&& !ExplorerSelfHandleCoordinator.DirectoryExistsLocal(localAnc.Path)) {
					fallbackAncestor = localAnc.GetParent();
				}
				await NavigateTabAsync(tab, fallbackAncestor ?? ExplorerLocation.ThisPc, recordHistory: false, syncTree: true);
			}
			return;
		}

		if (tab.IsShowingSearchResults) {
			return;
		}

		FileEntry[] latestEntries = result.Entries;
		if (tab.SortOptions.Column is FileSortColumn.Type or FileSortColumn.Size && latestEntries.Length > 1) {
			_ = BranchTreeSorter.ParallelSortInPlace(latestEntries, CreateEntryComparer(tab.SortOptions));
		}

		if (!HasVisibleEntryChanges(tab.UnfilteredEntries, latestEntries)) {
			return;
		}

		CaptureOutgoingScrollOffsets();
		double keepH = tab.HorizontalScrollOffset;
		double keepV = tab.VerticalScrollOffset;

		HashSet<string> selectedPaths = tab.SelectionModel.CaptureSelectedPaths(tab.Entries, out string? focusedPath);
		if (batch.RenamedPathMap.Count > 0) {
			HashSet<string> remappedSet = new(selectedPaths.Count, StringComparer.OrdinalIgnoreCase);
			foreach (string oldSel in selectedPaths) {
				_ = remappedSet.Add(batch.RenamedPathMap.TryGetValue(oldSel, out string? renamedTo) ? renamedTo : oldSel);
			}
			selectedPaths = remappedSet;

			if (focusedPath is not null && batch.RenamedPathMap.TryGetValue(focusedPath, out string? focusedRenamed)) {
				focusedPath = focusedRenamed;
			}
		}

		tab.UnfilteredEntries = latestEntries;
		FileEntry[] visibleEntries = ComputeLocalVisibleEntries(tab, out int hiddenNoiseCount);
		if (!string.IsNullOrWhiteSpace(tab.FilterOrSearchQuery)) {
			FileQueryMatcher matcher = new(tab.FilterOrSearchQuery);
			if (!matcher.IsEmpty) {
				tab.FilterOrSearchStatusBadge = $"过滤: {visibleEntries.Length} / {latestEntries.Length - hiddenNoiseCount} 项";
			}
		}

		ApplyGroupingToTabEntries(tab, visibleEntries);
		string freePart = result.VolumeFreeBytes is long freeBytes && freeBytes >= 0
			? $" ({FileFormatHelper.FormatSize(freeBytes)} 可用)"
			: string.Empty;
		string cleanPart = hiddenNoiseCount > 0 ? $"，已按规则隐藏 {hiddenNoiseCount} 项" : string.Empty;
		tab.StatusSummaryText = $"{visibleEntries.Length} 个项目{cleanPart}{freePart}";
		tab.UnfilteredStatusSummaryText = tab.StatusSummaryText;
		tab.SelectionModel.RestoreByPaths(tab.Entries, selectedPaths, focusedPath);

		CurrentEntries = tab.Entries;
		CurrentGroupSections = tab.GroupSections;
		FilterOrSearchBadgeText = tab.FilterOrSearchStatusBadge;
		StatusSummaryText = tab.StatusSummaryText;
		UpdateSelectionSummary();
		RefreshGitStatusAsync();
		ApplyScrollOffsetsRequested?.Invoke(keepH, keepV);

		if (settings.EnableColorFilters
			&& settings.ApplyColorFilterToFileList
			&& FileNameColorFilterService.Instance.HasActiveFolderStructureRule(settings)
			&& ShouldAutoCalculateLocation(tab.CurrentLocation)) {
			_ = FileNameColorFilterService.Instance.ProbeDirectoryChildFoldersAsync(latestEntries);
		}

		if (batch.HasStructuralChange) {
			_ = RefreshDirectoryNodeAcrossLoadedTreesAsync(batch.WatchedDirectory);
		}

		if (settings.EnableNtfsMftIndex && tab.CurrentLocation.Kind == LocationKind.LocalPath) {
			_ = NtfsIndexClientService.Instance.TryPopulateDirectoryAndChildSizesAsync(tab.CurrentLocation.Path);
		}
	}

	private static bool HasVisibleEntryChanges(FileEntry[] previous, FileEntry[] latest) {
		if (previous.Length != latest.Length) {
			return true;
		}

		for (int i = 0; i < previous.Length; i++) {
			ref readonly FileEntry a = ref previous[i];
			ref readonly FileEntry b = ref latest[i];
			if (!string.Equals(a.Name, b.Name, StringComparison.Ordinal)
				|| a.Kind != b.Kind
				|| a.SizeBytes != b.SizeBytes
				|| a.ModifiedTime != b.ModifiedTime
				|| a.Attributes != b.Attributes) {
				return true;
			}
		}

		return false;
	}

	private static DirectoryChangeBatch MergeWatchBatches(DirectoryChangeBatch? first, DirectoryChangeBatch second) {
		if (first is null || !string.Equals(first.WatchedDirectory, second.WatchedDirectory, StringComparison.OrdinalIgnoreCase)) {
			return second;
		}

		Dictionary<string, string> mergedRenames = new(first.RenamedPathMap, StringComparer.OrdinalIgnoreCase);
		foreach (KeyValuePair<string, string> kv in second.RenamedPathMap) {
			mergedRenames[kv.Key] = kv.Value;
		}

		return new DirectoryChangeBatch {
			WatchedDirectory = second.WatchedDirectory,
			HasStructuralChange = first.HasStructuralChange || second.HasStructuralChange,
			Overflowed = first.Overflowed || second.Overflowed,
			RenamedPathMap = mergedRenames,
		};
	}

	#endregion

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
				? $"已按自定义规则隐藏 {hiddenNoiseCount} 项"
				: tab.UnfilteredEmptyMessage;
			tab.FilterOrSearchStatusBadge = string.Empty;
		} else {
			tab.EmptyMessage = $"当前目录下没有匹配“{matcher.RawQuery}”的项目";
			tab.FilterOrSearchStatusBadge = $"过滤: {filtered.Length:N0} / {Math.Max(0, tab.UnfilteredEntries.Length - hiddenNoiseCount):N0} 项";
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

	private static readonly IReadOnlyList<SearchWorkbenchChoiceItem<SearchTargetKind>> BuiltInWorkbenchTargetChoices = [
		new(SearchTargetKind.All, "全部"),
		new(SearchTargetKind.FilesOnly, "仅文件"),
		new(SearchTargetKind.DirectoriesOnly, "仅文件夹"),
	];

	private static readonly IReadOnlyList<SearchWorkbenchChoiceItem<SearchSizePreset>> BuiltInWorkbenchSizeChoices = [
		new(SearchSizePreset.Any, "大小: 不限"),
		new(SearchSizePreset.EmptyZero, "空文件 (0 B)"),
		new(SearchSizePreset.TinyUnder16KB, "微小 (< 16 KB)"),
		new(SearchSizePreset.Small16KBTo1MB, "小 (16 KB ~ 1 MB)"),
		new(SearchSizePreset.Medium1MBTo100MB, "中 (1 ~ 100 MB)"),
		new(SearchSizePreset.LargeOver100MB, "大 (> 100 MB)"),
		new(SearchSizePreset.HugeOver1GB, "超大 (> 1 GB)"),
		new(SearchSizePreset.CustomRange, "自定义区间..."),
	];

	private static readonly IReadOnlyList<SearchWorkbenchChoiceItem<SearchDatePreset>> BuiltInWorkbenchDateChoices = [
		new(SearchDatePreset.Any, "时间: 不限"),
		new(SearchDatePreset.Today, "今天"),
		new(SearchDatePreset.Last24Hours, "近 24 小时"),
		new(SearchDatePreset.Last7Days, "近 7 天"),
		new(SearchDatePreset.Last30Days, "近 30 天"),
		new(SearchDatePreset.Last1Year, "近 1 年"),
	];

	private static readonly IReadOnlyList<SearchWorkbenchChoiceItem<int>> BuiltInWorkbenchDepthChoices = [
		new(0, "深度: 全部"),
		new(1, "仅第 1 层"),
		new(2, "最多 2 层"),
		new(3, "最多 3 层"),
		new(5, "最多 5 层"),
	];

	public IReadOnlyList<SearchWorkbenchChoiceItem<SearchTargetKind>> WorkbenchTargetKindChoices => BuiltInWorkbenchTargetChoices;

	public IReadOnlyList<SearchWorkbenchChoiceItem<SearchSizePreset>> WorkbenchSizePresetChoices => BuiltInWorkbenchSizeChoices;

	public IReadOnlyList<SearchWorkbenchChoiceItem<SearchDatePreset>> WorkbenchDatePresetChoices => BuiltInWorkbenchDateChoices;

	public IReadOnlyList<SearchWorkbenchChoiceItem<int>> WorkbenchMaxDepthChoices => BuiltInWorkbenchDepthChoices;

	public bool IsDedicatedSearchTab {
		get => GetProperty(() => IsDedicatedSearchTab);
		private set {
			if (SetProperty(() => IsDedicatedSearchTab, value)) {
				RaisePropertyChanged(nameof(StatusFilterActionLabel));
				RaiseSearchWorkbenchProperties();
				RaiseEmptyOverlayPropertiesChanged();
			}
		}
	}

	public bool IsSearchWorkbenchExpanded {
		get => GetProperty(() => IsSearchWorkbenchExpanded);
		set {
			if (SetProperty(() => IsSearchWorkbenchExpanded, value)) {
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
			return count > 0 ? $"条件 ({count})" : "条件";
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
		get => GetProperty(() => WorkbenchRootPathText) ?? string.Empty;
		set {
			if (SetProperty(() => WorkbenchRootPathText, value)) {
				if (!suppressWorkspaceSync && ActiveTab is not null && (ActiveTab.IsDedicatedSearchTab || ActiveTab.IsShowingSearchResults)) {
					ActiveTab.SearchRootPath = (value ?? string.Empty).Trim();
					ActiveTab.RefreshTabVisualIdentity();
					CurrentTabTitle = ActiveTab.Title;
				}
				RaiseSearchWorkbenchValidationProperties();
			}
		}
	}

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
					return $"正则表达式无效：{m.RegexError}";
				}
			}
			if (p.TargetKind != SearchTargetKind.DirectoriesOnly
				&& !p.TryResolveSizeBounds(out _, out _, out string? sizeErr)) {
				return sizeErr ?? "文件大小范围无效";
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
		string[] prefixes = ["搜索结果: ", "MFT 秒搜: ", "包内搜索: ", "正在搜索: "];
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
				? "正在准备搜索..."
				: "输入关键词或选择筛选条件后按回车开始搜索",
			StatusSummaryText = canRunNow
				? "正在搜索..."
				: "待输入搜索条件",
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
		string capturedBadge = sourceTab.FilterOrSearchStatusBadge;
		string capturedStatusSummary = wasRunning
			? $"正在搜索 ({entriesSnapshot.Length:N0} 项)"
			: $"{entriesSnapshot.Length:N0} 个匹配项目";
		FileQueryMatcher? capturedMatcher = sourceTab.ActiveSearchMatcher;
		FileSortOptions capturedSort = sourceTab.SortOptions;
		FileGroupOptions capturedGroup = sourceTab.GroupOptions;
		ExplorerViewMode capturedView = sourceTab.ViewMode;
		bool capturedExpanded = sourceTab.IsSearchWorkbenchExpanded;
		bool cloneTree = IsIndependentTreePerTab && sourceTab.HasTreeSyncedOnce;

		// 1) 原标签零磁盘重扫立即恢复到进入搜索前的本地目录条目
		ExitInPlaceSearchOnTab(sourceTab);

		// 2) 在原标签右侧创建独立搜索标签页并原样迁入全部结果与筛选条件
		int insertIdx = Tabs.IndexOf(sourceTab) + 1;
		ExplorerTabViewModel detached = new(
			scopeLoc,
			isLocked: false,
			sortOptions: capturedSort,
			viewMode: capturedView
		) {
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
			GroupOptions = capturedGroup,
			ThumbnailCardSize = sourceTab.ThumbnailCardSize,
			ThumbnailCardHeight = sourceTab.ThumbnailCardHeight,
			WaterfallBaseSize = sourceTab.WaterfallBaseSize,
			ListFontSize = sourceTab.ListFontSize,
			DirectoryColumnSnapshots = FolderViewProfileService.CloneColumnSnapshots(sourceTab.DirectoryColumnSnapshots),
			ThisPcColumnSnapshots = FolderViewProfileService.CloneColumnSnapshots(sourceTab.ThisPcColumnSnapshots),
			HorizontalScrollOffset = capturedH,
			VerticalScrollOffset = capturedV,
			EmptyMessage = capturedEmpty,
			FilterOrSearchStatusBadge = capturedBadge,
			StatusSummaryText = capturedStatusSummary,
		};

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
			StatusMetricsText = $"已将 {detached.Entries.Length:N0} 项搜索结果剥离至独立标签页";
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
			? $"已按自定义规则隐藏 {hiddenNoiseCount} 项"
			: tab.UnfilteredEmptyMessage;
		tab.StatusSummaryText = !string.IsNullOrEmpty(tab.UnfilteredStatusSummaryText)
			? tab.UnfilteredStatusSummaryText
			: $"{visibleAfterClear.Length:N0} 个项目{(hiddenNoiseCount > 0 ? $"，已按规则隐藏 {hiddenNoiseCount} 项" : string.Empty)}";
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
			StatusMetricsText = rootError ?? "搜索范围路径无效";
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
			error = "请输入或选择要递归搜索的目录或压缩包路径";
			return false;
		}

		string expanded = Environment.ExpandEnvironmentVariables(rawRoot.Trim());
		if (ExplorerLocation.TryParse(expanded, out ExplorerLocation parsed)) {
			if (parsed.IsArchiveLocation) {
				if (!File.Exists(parsed.Path)) {
					error = $"找不到压缩包：{parsed.Path}";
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
				error = $"找不到目录：{parsed.Path}";
				return false;
			}
		}

		error = $"无效的搜索范围路径：{rawRoot}";
		return false;
	}

	public void BrowseWorkbenchRootFolder() {
		string initialDir = CurrentLocalDirectoryPath ?? string.Empty;
		if (!string.IsNullOrWhiteSpace(WorkbenchRootPathText) && Directory.Exists(WorkbenchRootPathText)) {
			initialDir = WorkbenchRootPathText;
		}

		Microsoft.Win32.OpenFolderDialog dlg = new() {
			Title = "选择递归搜索根目录",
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
			StatusMetricsText = sizeValidationError ?? "文件大小范围无效";
			return;
		}

		FileQueryMatcher matcher = new(
			trimmed,
			useRegex: effectiveProfile.UseRegex,
			caseSensitive: effectiveProfile.CaseSensitive,
			matchAllWhenEmpty: trimmed.Length == 0 && effectiveProfile.CanRunWithoutNameQuery
		);
		if (matcher.IsInvalidRegex) {
			StatusMetricsText = $"正则表达式无效：{matcher.RegexError}";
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
			StatusMetricsText = "请先进入或指定具体磁盘、文件夹或压缩包后再执行递归搜索";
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
		string condSuffix = activeCondCount > 0 ? $" · {activeCondCount} 项条件" : string.Empty;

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
		tab.EmptyMessage = $"正在递归搜索 {subjectLabel}...";
		tab.FilterOrSearchStatusBadge = $"正在搜索 {subjectLabel}{condSuffix}...";
		tab.StatusSummaryText = "正在搜索...";
		tab.RefreshTabVisualIdentity();

		AppLogger.Debug(
			AppLogCategory.FileSystem,
			$"启动递归搜索 (Ver={searchVer}): Root=\"{rootDir}\", Query=\"{trimmed}\", ActiveConds={activeCondCount}, DedicatedTab={tab.IsDedicatedSearchTab}"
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
			tab.EmptyMessage = $"在压缩包「{archScope.DisplayName}」中未找到匹配 {subjectLabel} 的项目";
			string archDur = FileFormatHelper.FormatDurationMs(archSw.Elapsed.TotalMilliseconds, preserveSmallDecimals: true);
			tab.FilterOrSearchStatusBadge = archCap
				? $"包内搜索: 前 {archHits.Length:N0} 项 · 已达上限{condSuffix} · {archDur}"
				: $"包内搜索: {archHits.Length:N0} 项{condSuffix} · {archDur}";
			tab.StatusSummaryText = $"{archHits.Length:N0} 个匹配项目";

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
				tab.EmptyMessage = $"在「{rootLabel}」及其子目录中未找到匹配 {subjectLabel} 的项目";
				double elapsedMftMs = mftSearch.ElapsedMilliseconds + (needRefine ? postFilterSw.Elapsed.TotalMilliseconds : 0.0);
				string totalDur = FileFormatHelper.FormatDurationMs(
					elapsedMftMs,
					preserveSmallDecimals: true
				);
				tab.FilterOrSearchStatusBadge = mftSearch.ReachedResultCap
					? $"MFT 秒搜: 前 {mftEntries.Length:N0} 项 · 已达上限{condSuffix} · {totalDur}"
					: $"MFT 秒搜: {mftEntries.Length:N0} 项{condSuffix} · {totalDur}";
				tab.StatusSummaryText = $"{mftEntries.Length:N0} 个匹配项目";

				AppLogger.Info(
					AppLogCategory.FileSystem,
					$"递归搜索完成 (MFT 通道, Ver={searchVer}): Root=\"{rootDir}\", Query=\"{trimmed}\" -> {mftEntries.Length:N0} 项, 耗时 {elapsedMftMs:F1} ms"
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

			tab.FilterOrSearchStatusBadge = $"正在搜索: {progress.TotalMatchedSoFar:N0} 项 · {progress.ScannedDirectoryCount:N0} 目录{condSuffix}";
			tab.StatusSummaryText = $"正在搜索 ({progress.TotalMatchedSoFar:N0} 项)";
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
			? $"搜索已停止，未找到匹配 {subjectLabel} 的项目"
			: $"在「{finalRootLabel}」及其子目录中未找到匹配 {subjectLabel} 的项目";

		string durText = FileFormatHelper.FormatDurationMs(summary.ElapsedMilliseconds);
		tab.FilterOrSearchStatusBadge = effectiveCancelled
			? $"搜索已停止: {finalEntries.Length:N0} 项 · {summary.ScannedDirectoryCount:N0} 目录{condSuffix} · {durText}"
			: summary.ReachedResultCap
				? $"搜索结果: 前 {finalEntries.Length:N0} 项 · 已达上限{condSuffix} · {durText}"
				: $"搜索结果: {finalEntries.Length:N0} 项 · {summary.ScannedDirectoryCount:N0} 目录{condSuffix} · {durText}";
		tab.StatusSummaryText = effectiveCancelled
			? $"已停止 ({finalEntries.Length:N0} 个匹配项目)"
			: $"{finalEntries.Length:N0} 个匹配项目";

		AppLogger.Info(
			AppLogCategory.FileSystem,
			$"递归搜索结束 (Win32 流式, Ver={searchVer}): Root=\"{rootDir}\", Query=\"{trimmed}\" -> {finalEntries.Length:N0} 项, 目录={summary.ScannedDirectoryCount:N0}, 已取消={effectiveCancelled}, 耗时 {summary.ElapsedMilliseconds:F1} ms"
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
		ActiveTab.FilterOrSearchStatusBadge = $"搜索已停止: {ActiveTab.Entries.Length:N0} 项";
		ActiveTab.StatusSummaryText = $"已停止 ({ActiveTab.Entries.Length:N0} 个匹配项目)";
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
			tab.StatusSummaryText = "待输入搜索条件";
			tab.EmptyMessage = "输入关键词或选择筛选条件后按回车开始搜索";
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
			? $"已按自定义规则隐藏 {hiddenNoiseCount} 项"
			: tab.UnfilteredEmptyMessage;
		if (wasInSearch) {
			tab.StatusSummaryText = !string.IsNullOrEmpty(tab.UnfilteredStatusSummaryText)
				? tab.UnfilteredStatusSummaryText
				: $"{visibleAfterClear.Length:N0} 个项目{(hiddenNoiseCount > 0 ? $"，已按规则隐藏 {hiddenNoiseCount} 项" : string.Empty)}";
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
			? $"已按自定义规则隐藏 {hiddenNoiseCount} 项"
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
				? $"已按自定义规则隐藏 {hiddenCount} 项"
				: tab.UnfilteredEmptyMessage;

			string cleanPart = hiddenCount > 0 ? $"，已按规则隐藏 {hiddenCount} 项" : string.Empty;
			tab.StatusSummaryText = $"{visible.Length} 个项目{cleanPart}";
			tab.SelectionModel.RestoreByPaths(tab.Entries, keepSel, keepFocus);
			if (tab.SelectionModel.SelectedCount == 0 && tab.Entries.Length > 0) {
				tab.SelectionModel.SelectSingle(0);
			}
		}

		if (ActiveTab is not null) {
			SyncActiveTabStateToWorkspace(ActiveTab, syncTree: false);
		}
		if (announceStatus) {
			StatusMetricsText = IsCustomHideRulesEnabled ? "已启用自定义隐藏规则" : "已暂停自定义隐藏规则";
		}
	}

	private void RefreshDeveloperAndGitContext() {
		DetectedSolutionPath = DeveloperQuickToolsService.Instance.FindNearestSolutionFile(CurrentLocalDirectoryPath);
		RefreshGitStatusAsync();
	}

	public void RefreshGitStatusAsync() {
		string? localDir = CurrentLocalDirectoryPath;
		CancellationTokenSource nextCts = new();
		CancellationTokenSource? prev = Interlocked.Exchange(ref gitStatusCts, nextCts);
		if (prev is not null) {
			try {
				prev.Cancel();
			} catch {
			}
		}

		if (!GitStatusService.Instance.TryDiscoverRepositoryFast(localDir, out string repoRoot, out string branchName, out bool isDetached)) {
			CurrentGitSnapshot = GitRepositorySnapshot.NotARepository;
			PreviewPane.UpdateWorkspaceGitContext(localDir, GitRepositorySnapshot.NotARepository);
			return;
		}

		if (!CurrentGitSnapshot.IsRepository || !string.Equals(CurrentGitSnapshot.RepositoryRoot, repoRoot, StringComparison.OrdinalIgnoreCase)) {
			CurrentGitSnapshot = new GitRepositorySnapshot(
				isRepository: true,
				repositoryRoot: repoRoot,
				branchName: branchName,
				isDetachedHead: isDetached,
				modifiedCount: 0,
				addedCount: 0,
				deletedCount: 0,
				untrackedCount: 0,
				conflictedCount: 0,
				badgesByPath: []
			);
		}

		CancellationToken token = nextCts.Token;
		_ = Task.Run(async () => {
			if (token.IsCancellationRequested || isDisposed) {
				return;
			}
			try {
				GitRepositorySnapshot snap = await GitStatusService.Instance.QueryRepositoryStatusAsync(localDir, token);
				if (token.IsCancellationRequested || isDisposed) {
					return;
				}
				System.Windows.Threading.Dispatcher? uiDisp = Application.Current?.Dispatcher;
				if (uiDisp is not null && !uiDisp.CheckAccess()) {
					_ = uiDisp.BeginInvoke(() => {
						if (!token.IsCancellationRequested && !isDisposed) {
							CurrentGitSnapshot = snap;
						}
					});
				} else {
					CurrentGitSnapshot = snap;
				}
			} catch (OperationCanceledException) {
			}
		});
	}

	// ==================== M11 标签组工作区快照与自定义快捷外部工具管理 ====================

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
			savedTabs.Add(new WorkspaceTabEntryModel {
				Path = t.CurrentLocation.AddressText,
				IsLocked = t.IsLocked,
				SortColumn = t.SortOptions.Column,
				SortAscending = t.SortOptions.Ascending,
				ViewMode = t.ViewMode,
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
			? $"{Path.GetFileName(ActiveTab.CurrentLocation.Path) switch { { Length: > 0 } n => n, _ => ActiveTab.Title }} 工作区"
			: $"工作区 ({Tabs.Count} 个标签)";

		TextPromptDialogParameter param = new(
			DialogTitle: "保存标签组工作区快照",
			PromptLabel: $"将当前打开的 {Tabs.Count} 个标签页保存为工作区：",
			InitialText: suggestedName,
			ConfirmButtonText: "保存快照"
		);

		if (!TextPromptDialog.ShowOKCancel(this, param) || string.IsNullOrWhiteSpace(param.ResultText)) {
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
		StatusMetricsText = $"已保存工作区快照: {snap.Name} ({snap.Tabs.Count} 个标签)";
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
		StatusMetricsText = $"已删除工作区快照: {workspace.Name}";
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
			FileSortOptions sort = new(entry.SortColumn, entry.SortAscending, FoldersFirst: true);
			Tabs.Add(new ExplorerTabViewModel(loc, entry.IsLocked, sort, entry.ViewMode));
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
		StatusMetricsText = $"已切换至工作区: {workspace.Name} ({Tabs.Count} 个标签)";
	}

	public void LaunchCustomQuickTool(CustomQuickToolModel tool) {
		string? selectedPath = ActiveTab?.GetFocusedItemPath();
		if (DeveloperQuickToolsService.Instance.LaunchCustomTool(
			tool,
			CurrentLocalDirectoryPath,
			selectedPath,
			DetectedSolutionPath,
			out string? err)) {
			StatusMetricsText = $"已启动外部工具: {tool.Name}";
		} else if (!string.IsNullOrEmpty(err)) {
			StatusMetricsText = err;
			if (QueryOwnerHwnd is not null) {
				MessageBoxService.ShowError(err);
			}
		}
	}

	public void PromptAddOrEditCustomQuickTool(CustomQuickToolModel? existing = null) {
		QuickToolEditDialogParameter param = new(existing?.Clone());
		if (!QuickToolEditDialog.ShowOKCancel(this, param) || param.ResultTool is null) {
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
		StatusMetricsText = $"已保存外部快捷工具: {param.ResultTool.Name}";
	}

	public void DeleteCustomQuickTool(CustomQuickToolModel tool) {
		if (tool is null) {
			return;
		}
		_ = AppSettingsService.Instance.Model.CustomQuickTools.Remove(tool);
		AppSettingsService.Instance.SaveAndNotify();
		StatusMetricsText = $"已移除快捷工具: {tool.Name}";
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

	public void ApplyUpdatedSettings(SettingsDialogResult updated) {
		AppSettingsModel model = AppSettingsService.Instance.Model;
		bool visibilityFlagsChanged = model.ShowHiddenItems != updated.ShowHiddenItems
			|| model.ShowProtectedSystemFiles != updated.ShowProtectedSystemFiles;

		model.Theme = updated.Theme;
		model.ListFontSize = NormalizeEvenFontSize(updated.ListFontSize);
		model.ShowHiddenItems = updated.ShowHiddenItems;
		model.ShowProtectedSystemFiles = updated.ShowProtectedSystemFiles;
		model.RememberFolderSelection = updated.RememberFolderSelection;
		model.OpenFoldersInNewTabFromSearchTab = updated.OpenFoldersInNewTabFromSearchTab;
		model.RenameTabCyclesAdjacentItem = updated.RenameTabCyclesAdjacentItem;
		model.EnableStatusBarQuickActions = updated.EnableStatusBarQuickActions;
		model.ShowTopmostButtonInTitleBar = updated.ShowTopmostButtonInTitleBar;
		ShowTopmostButtonInTitleBar = updated.ShowTopmostButtonInTitleBar;
		model.ShowSidebarTree = updated.ShowSidebarTree;
		model.TabStripButtonsPosition = Enum.IsDefined(updated.TabStripButtonsPosition)
			? updated.TabStripButtonsPosition
			: TabStripButtonsPosition.FixedRight;
		model.TabAnimationStyle = Enum.IsDefined(updated.TabAnimationStyle)
			? updated.TabAnimationStyle
			: TabAnimationStyle.SmoothSlide;
		model.CommandBarPlacement = Enum.IsDefined(updated.CommandBarPlacement)
			? updated.CommandBarPlacement
			: CommandBarPlacement.FullWidth;
		model.StatusBarSpanMode = Enum.IsDefined(updated.StatusBarSpanMode)
			? updated.StatusBarSpanMode
			: StatusBarSpanMode.FullWidth;
		RaisePropertyChanged(nameof(DockTabStripButtonsToRight));
		RaisePropertyChanged(nameof(IsSidebarVisible));
		RaisePropertyChanged(nameof(SidebarToggleTooltip));
		RaisePropertyChanged(nameof(CommandBarPlacement));
		RaisePropertyChanged(nameof(StatusBarSpanMode));
		ChromeLayoutChanged?.Invoke();
		model.DetailsGridLines = updated.DetailsGridLines;
		model.ShowAlternatingRowColors = updated.ShowAlternatingRowColors;
		model.PreviewTextWordWrap = updated.PreviewTextWordWrap;
		model.ConfirmDragDrop = updated.ConfirmDragDrop;
		model.IncludeSystemShellNewItems = updated.IncludeSystemShellNewItems;
		model.CompareMode = updated.CompareMode;
		model.ExternalCompareToolPreset = updated.ExternalCompareToolPreset;
		model.CustomExternalCompareToolPath = updated.CustomExternalCompareToolPath ?? string.Empty;
		model.CustomExternalCompareToolArgs = string.IsNullOrWhiteSpace(updated.CustomExternalCompareToolArgs)
			? FileCompareService.DefaultCustomToolArgs
			: updated.CustomExternalCompareToolArgs;
		model.DefaultTerminal = updated.DefaultTerminal;

		model.SizeUnitMode = updated.SizeUnitMode;
		model.StatusBarSizeUnitMode = updated.StatusBarSizeUnitMode;
		model.SizeGraphicStyle = updated.SizeGraphicStyle;
		model.ColumnClickSortOrder = updated.ColumnClickSortOrder;
		bool cachePolicyChanged = model.CacheFolderSizes != updated.CacheFolderSizes;
		model.CacheFolderSizes = updated.CacheFolderSizes;
		model.ShowFolderFileCount = updated.ShowFolderFileCount;
		model.AutoCalculateFolderSizes = updated.AutoCalculateFolderSizes;

		model.EnableColorFilters = updated.EnableColorFilters;
		model.ApplyColorFilterToFileList = updated.ApplyColorFilterToFileList;
		model.ApplyColorFilterToFolderTree = updated.ApplyColorFilterToFolderTree;
		if (updated.ColorFilterRules is not null) {
			model.ColorFilterRules = new List<ColorFilterRuleModel>(updated.ColorFilterRules.Count);
			foreach (ColorFilterRuleModel r in updated.ColorFilterRules) {
				model.ColorFilterRules.Add(r.Clone());
			}
			model.ColorFilterRulesInitialized = true;
		}
		bool customHideChanged = model.EnableCustomHideRules != updated.EnableCustomHideRules;
		model.EnableCustomHideRules = updated.EnableCustomHideRules;
		if (updated.CustomHideRules is not null) {
			model.CustomHideRules = new List<CustomHideRuleModel>(updated.CustomHideRules.Count);
			foreach (CustomHideRuleModel hr in updated.CustomHideRules) {
				model.CustomHideRules.Add(hr.Clone());
			}
			model.CustomHideRulesInitialized = true;
			customHideChanged = true;
		}
		model.IconStyleMode = Enum.IsDefined(updated.IconStyleMode)
			? updated.IconStyleMode
			: FileIconStyleMode.SystemNative;
		model.EnableCustomIconRules = updated.EnableCustomIconRules;
		if (updated.CustomIconRules is not null) {
			model.CustomIconRules = new List<CustomIconRuleModel>(updated.CustomIconRules.Count);
			foreach (CustomIconRuleModel ir in updated.CustomIconRules) {
				model.CustomIconRules.Add(ir.Clone());
			}
			model.CustomIconRulesInitialized = true;
		}
		compiledCustomHideFilter = CompiledCustomHideFilter.Compile(model.CustomHideRules);
		SetProperty(() => IsCustomHideRulesEnabled, model.EnableCustomHideRules);
		if (customHideChanged) {
			ReapplyCustomHideRulesToAllTabs(announceStatus: false);
		}
		model.ShowTreeActivePathLine = updated.ShowTreeActivePathLine;
		model.TreeActivePathLineColorHex = updated.TreeActivePathLineColorHex;
		model.ShowTreeRecentLocations = updated.ShowTreeRecentLocations;
		model.TreeRecentIndicatorStyle = Enum.IsDefined(updated.TreeRecentIndicatorStyle)
			? updated.TreeRecentIndicatorStyle
			: TreeRecentIndicatorStyle.EdgeDots;
		model.TreeRecentIndicatorColorHex = string.IsNullOrWhiteSpace(updated.TreeRecentIndicatorColorHex)
			? "#C084FC"
			: updated.TreeRecentIndicatorColorHex.Trim();
		model.RecentVisitedLocationsMaxCount = Math.Clamp(
			updated.RecentVisitedLocationsMaxCount,
			RecentVisitedLocationsService.MinMaxCount,
			RecentVisitedLocationsService.MaxAllowedCount
		);
		if (updated.PathAliases is not null) {
			List<PathAliasModel> cleanedAliases = new(updated.PathAliases.Count);
			foreach (PathAliasModel alias in updated.PathAliases) {
				if (alias is null) {
					continue;
				}
				PathAliasModel copy = alias.Clone();
				copy.NormalizeInPlace();
				if (PathAliasModel.IsValidAliasName(copy.Alias) && !string.IsNullOrWhiteSpace(copy.TargetPath)) {
					cleanedAliases.Add(copy);
				}
			}
			model.PathAliases = cleanedAliases;
		}
		bool independentTreeChanged = model.IndependentTreePerTab != updated.IndependentTreePerTab;
		model.IndependentTreePerTab = updated.IndependentTreePerTab;
		model.AutoSyncTreeOnNavigation = updated.AutoSyncTreeOnNavigation;
		bool ntfsEnabledJustTurnedOn = !model.EnableNtfsMftIndex && updated.EnableNtfsMftIndex;
		model.EnableNtfsMftIndex = updated.EnableNtfsMftIndex;
		model.AutoLaunchNtfsIndexerOnStartup = updated.AutoLaunchNtfsIndexerOnStartup;
		model.KeepNtfsIndexerResident = updated.KeepNtfsIndexerResident;
		bool enableRulesChanged = model.EnableFolderViewRules != updated.EnableFolderViewRules;
		bool dirDefaultChanged = updated.DefaultDirectoryView is not null
			&& !AreDefaultViewsEqual(model.DefaultDirectoryView, updated.DefaultDirectoryView);
		bool pcDefaultChanged = updated.DefaultThisPcView is not null
			&& !AreDefaultViewsEqual(model.DefaultThisPcView, updated.DefaultThisPcView);
		bool rulesListChanged = updated.FolderViewRules is not null
			&& !AreFolderViewRuleListsEqual(model.FolderViewRules, updated.FolderViewRules);
		bool viewRulesConfigChanged = enableRulesChanged || dirDefaultChanged || pcDefaultChanged || rulesListChanged;

		model.EnableFolderViewRules = updated.EnableFolderViewRules;
		if (updated.ThumbnailSizePresets is not null) {
			model.ThumbnailSizePresets = ThumbnailSizePresetModel.NormalizePresets(updated.ThumbnailSizePresets);
		}
		if (updated.DefaultDirectoryView is not null) {
			model.DefaultDirectoryView = updated.DefaultDirectoryView.Clone();
			model.DefaultDirectoryView.NormalizeInPlace(isThisPc: false);
			model.ThumbnailCardSize = model.DefaultDirectoryView.ThumbnailCardSize;
			model.ThumbnailCardHeight = model.DefaultDirectoryView.ThumbnailCardHeight;
			PropagateDefaultThumbnailCardSizeToOpenTabs(
				model.DefaultDirectoryView.ThumbnailCardSize,
				model.DefaultDirectoryView.ThumbnailCardHeight
			);
		}
		if (updated.DefaultThisPcView is not null) {
			model.DefaultThisPcView = updated.DefaultThisPcView.Clone();
			model.DefaultThisPcView.NormalizeInPlace(isThisPc: true);
		}
		if (updated.FolderViewRules is not null) {
			model.FolderViewRules = new List<FolderViewRuleModel>(updated.FolderViewRules.Count);
			foreach (FolderViewRuleModel r in updated.FolderViewRules) {
				model.FolderViewRules.Add(r.Clone());
			}
		}

		bool wfOptionsOrStretchChanged = model.ThumbnailStretchMode != updated.ThumbnailStretchMode
			|| model.WaterfallOrientation != updated.WaterfallOrientation
			|| model.WaterfallLabelMode != updated.WaterfallLabelMode
			|| model.WaterfallBaseSize != WaterfallViewLimits.ClampBaseSize(updated.WaterfallBaseSize);

		model.ThumbnailStretchMode = Enum.IsDefined(updated.ThumbnailStretchMode) ? updated.ThumbnailStretchMode : ThumbnailStretchMode.UniformToFill;
		model.EnableThumbnailDiskCache = updated.EnableThumbnailDiskCache;
		model.CacheThumbnailsLocalDisk = updated.CacheThumbnailsLocalDisk;
		model.CacheThumbnailsRemovableAndNetwork = updated.CacheThumbnailsRemovableAndNetwork;
		model.CacheThumbnailsSearchResults = updated.CacheThumbnailsSearchResults;
		model.CustomThumbnailCacheDirectory = updated.CustomThumbnailCacheDirectory ?? string.Empty;
		model.PreGenerateAllThumbnailsInFolder = updated.PreGenerateAllThumbnailsInFolder;
		model.ShowThumbnailDimensionBadge = updated.ShowThumbnailDimensionBadge;
		model.ShowThumbnailTypeIconOverlay = updated.ShowThumbnailTypeIconOverlay;
		model.WaterfallOrientation = Enum.IsDefined(updated.WaterfallOrientation) ? updated.WaterfallOrientation : WaterfallOrientation.Horizontal;
		model.WaterfallLabelMode = Enum.IsDefined(updated.WaterfallLabelMode) ? updated.WaterfallLabelMode : WaterfallLabelMode.HoverOverlay;
		model.WaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(updated.WaterfallBaseSize);
		model.DefaultDirectoryView.WaterfallBaseSize = model.WaterfallBaseSize;
		model.DefaultDirectoryView.WaterfallOrientation = model.WaterfallOrientation;
		model.DefaultDirectoryView.WaterfallLabelMode = model.WaterfallLabelMode;
		model.DefaultDirectoryView.ThumbnailStretchMode = model.ThumbnailStretchMode;
		model.WaterfallGifPlaybackMode = Enum.IsDefined(updated.WaterfallGifPlaybackMode) ? updated.WaterfallGifPlaybackMode : WaterfallMediaPlaybackMode.AutoPlayVisible;
		model.WaterfallVideoPlaybackMode = Enum.IsDefined(updated.WaterfallVideoPlaybackMode) ? updated.WaterfallVideoPlaybackMode : WaterfallMediaPlaybackMode.Hover;
		foreach (ExplorerTabViewModel tab in Tabs) {
			if (tab.CurrentLocation.Kind == LocationKind.ThisPc
				|| !string.IsNullOrEmpty(tab.MatchedFolderViewRuleId)
				|| tab.HasAdHocViewTweaks) {
				continue;
			}
			if (!tab.HasExplicitWaterfallSizeOverride) {
				tab.WaterfallBaseSize = model.WaterfallBaseSize;
			}
			if (!tab.HasExplicitWaterfallOptionsOverride) {
				tab.WaterfallOrientation = model.WaterfallOrientation;
				tab.WaterfallLabelMode = model.WaterfallLabelMode;
			}
			if (!tab.HasExplicitThumbnailStretchOverride) {
				tab.ThumbnailStretchMode = model.ThumbnailStretchMode;
			}
		}
		if (ActiveTab is not null
			&& ActiveTab.CurrentLocation.Kind != LocationKind.ThisPc
			&& string.IsNullOrEmpty(ActiveTab.MatchedFolderViewRuleId)
			&& !ActiveTab.HasAdHocViewTweaks) {
			if (!ActiveTab.HasExplicitWaterfallSizeOverride) {
				WaterfallBaseSize = model.WaterfallBaseSize;
			}
			if (!ActiveTab.HasExplicitWaterfallOptionsOverride) {
				CurrentWaterfallOrientation = model.WaterfallOrientation;
				CurrentWaterfallLabelMode = model.WaterfallLabelMode;
			}
			if (!ActiveTab.HasExplicitThumbnailStretchOverride) {
				CurrentThumbnailStretchMode = model.ThumbnailStretchMode;
			}
		}
		RaisePropertyChanged(nameof(ViewSizeStatusText));
		RaisePropertyChanged(nameof(ViewModeToggleTooltip));

		if (updated.UiSpacing is not null) {
			model.UiSpacing = updated.UiSpacing.Clone();
			model.UiSpacing.NormalizeInPlace();
		}

		model.ShowQuickAccessInTree = updated.ShowQuickAccessInTree;
		model.ShowRecycleBinInTree = updated.ShowRecycleBinInTree;
		if (updated.ThisPcSystemFolders is not null) {
			model.ThisPcSystemFolders = SystemTreeEntryConfigModel.NormalizeEntries(
				[.. updated.ThisPcSystemFolders]
			);
		}

		model.LastSettingsCategoryKey = updated.LastCategoryKey;
		model.LogVerbosity = updated.LogVerbosity;
		model.EnabledLogCategories = updated.EnabledLogCategories;
		model.LogRetentionDays = Math.Clamp(updated.LogRetentionDays <= 0 ? 30 : updated.LogRetentionDays, 1, 365);
		model.LogSettingsInitialized = true;
		AppLogService.Instance.ApplyConfiguration(model.LogVerbosity, model.EnabledLogCategories, model.LogRetentionDays);
		bool hexPreviewBytesChanged = model.BinaryHexPreviewBytes != updated.BinaryHexPreviewBytes;
		model.BinaryHexPreviewBytes = Math.Clamp(
			updated.BinaryHexPreviewBytes <= 0 ? FilePreviewService.DefaultBinaryHexPreviewBytes : updated.BinaryHexPreviewBytes,
			FilePreviewService.MinBinaryHexPreviewBytes,
			FilePreviewService.MaxBinaryHexPreviewStepBytes
		);
		SetPreviewPaneDockPosition(updated.PreviewPaneDockPosition);
		model.NonGitDockBehavior = updated.NonGitDockBehavior;
		model.EnablePluginSystem = updated.EnablePluginSystem;
		PreviewPane.UpdateWorkspaceGitContext(CurrentLocalDirectoryPath, CurrentGitSnapshot);
		PreviewPane.SyncDefaultWordWrapFromSettings();
		if (hexPreviewBytesChanged) {
			PreviewPane.ReloadCurrentEntryIfOpen();
		}

		if (updated.CustomShortcuts is not null) {
			model.CustomShortcuts = new Dictionary<string, ShortcutBindingModel>(StringComparer.Ordinal);
			foreach (KeyValuePair<string, ShortcutBindingModel> kv in updated.CustomShortcuts) {
				if (kv.Value is not null) {
					model.CustomShortcuts[kv.Key] = kv.Value.Clone();
				}
			}
		}

		if (cachePolicyChanged) {
			FolderSizeService.Instance.SyncPersistencePolicy();
		}

		AppLogger.Info(
			AppLogCategory.UiAndInput,
			$"已更新应用设置: Theme={model.Theme}, FontSize={model.ListFontSize}, RememberSel={model.RememberFolderSelection}, LogVerbosity={model.LogVerbosity}, LogCategories=0x{(uint)model.EnabledLogCategories:X2}, Retention={model.LogRetentionDays}d"
		);

		FileNameColorFilterService.Instance.InvalidateCompiledRules();
		ThemeManager.Instance.SetTheme(model.Theme);
		ShowHiddenItems = model.ShowHiddenItems;
		RaisePropertyChanged(nameof(IsNtfsIndexActiveOnCurrentVolume));
		RaisePropertyChanged(nameof(NtfsIndexStatusTooltip));
		RaisePropertyChanged(nameof(IsStatusBarQuickActionsEnabled));
		AppSettingsService.Instance.SaveAndNotify();
		KeyboardShortcutService.Instance.ReloadFromSettings();
		RaiseBranchViewProperties();
		RaiseUiSpacingPropertiesChanged();
		if (viewRulesConfigChanged || wfOptionsOrStretchChanged) {
			ReapplyFolderViewProfilesAcrossOpenTabs(preserveAdHocTweaks: true);
		}
		SyncFolderThumbnailPreGeneration(forceAll: false);

		if (ntfsEnabledJustTurnedOn) {
			_ = EnsureNtfsIndexerConnectedOnStartupAsync();
		} else if (model.EnableNtfsMftIndex && ActiveTab is not null && ActiveTab.CurrentLocation.Kind == LocationKind.LocalPath) {
			_ = NtfsIndexClientService.Instance.TryPopulateDirectoryAndChildSizesAsync(ActiveTab.CurrentLocation.Path);
		}

		if (model.EnableColorFilters
			&& FileNameColorFilterService.Instance.HasActiveFolderStructureRule(model)
			&& ActiveTab is not null
			&& ShouldAutoCalculateLocation(ActiveTab.CurrentLocation)) {
			_ = FileNameColorFilterService.Instance.ProbeDirectoryChildFoldersAsync(ActiveTab.UnfilteredEntries);
		}

		if (independentTreeChanged) {
			if (model.IndependentTreePerTab) {
				if (ActiveTab is not null) {
					ActiveTab.TreeController.CloneFullStateFrom(sharedTreeController);
					ActiveTab.HasTreeSyncedOnce = true;
				}
			} else if (ActiveTab is not null) {
				if (ActiveTab.HasTreeSyncedOnce) {
					sharedTreeController.CloneFullStateFrom(ActiveTab.TreeController);
				} else {
					_ = sharedTreeController.SyncToLocationAsync(ActiveTab.CurrentLocation);
				}
			}
			RaisePropertyChanged(nameof(TreeController));
		}

		if (visibilityFlagsChanged) {
			RefreshDrivesAcrossLoadedTrees();
			foreach (ExplorerTabViewModel tab in Tabs) {
				if (ReferenceEquals(tab, ActiveTab)) {
					if (tab.IsBranchViewActive) {
						_ = RunBranchScanAsync(tab);
					} else {
						CaptureOutgoingScrollOffsets();
						_ = NavigateTabAsync(
							tab,
							tab.CurrentLocation,
							recordHistory: false,
							selectChildFullPath: tab.GetFocusedItemPath(),
							restoreVerticalOffset: tab.VerticalScrollOffset,
							syncTree: false
						);
					}
				} else {
					tab.HasLoadedOnce = false;
				}
			}
		}

		StatusMetricsText = "已保存并应用最新设置";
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

	#region Commands

	public IDelegateCommand NewTabCommand =>
		field ??= new DelegateCommand(() => _ = OpenNewTab(ExplorerLocation.ThisPc, activate: true));

	public IDelegateCommand CloseTabCommand =>
		field ??= new DelegateCommand<ExplorerTabViewModel>(CloseTab);

	public IDelegateCommand CloseActiveTabCommand =>
		field ??= new DelegateCommand(() => CloseTab(ActiveTab));

	public IDelegateCommand RestoreLastClosedTabCommand =>
		field ??= new DelegateCommand(() => _ = RestoreLastClosedTab(), () => CanRestoreClosedTab);

	public IDelegateCommand GoBackCommand =>
		field ??= new DelegateCommand(GoBack, () => CanGoBack);

	public void GoBack() {
		if (ActiveTab is null || !ActiveTab.History.CanGoBack) {
			return;
		}
		CaptureOutgoingScrollOffsets();
		if (ActiveTab.History.TryGoBack(ActiveTab.CaptureHistorySnapshot(), out NavigationHistoryEntry target)) {
			RestoreHistoryEntry(ActiveTab, target);
		}
	}

	public IDelegateCommand GoForwardCommand =>
		field ??= new DelegateCommand(GoForward, () => CanGoForward);

	public void GoForward() {
		if (ActiveTab is null || !ActiveTab.History.CanGoForward) {
			return;
		}
		CaptureOutgoingScrollOffsets();
		if (ActiveTab.History.TryGoForward(ActiveTab.CaptureHistorySnapshot(), out NavigationHistoryEntry target)) {
			RestoreHistoryEntry(ActiveTab, target);
		}
	}

	public IDelegateCommand GoUpCommand =>
		field ??= new DelegateCommand(GoUp, () => CanGoUp);

	public void GoUp() {
		if (ActiveTab is null) {
			return;
		}
		ExplorerLocation previous = ActiveTab.CurrentLocation;
		ExplorerLocation? parent = previous.GetParent();
		if (parent is not null) {
			string? childPathToFocus = previous.Kind == LocationKind.LocalPath
				? previous.Path
				: (previous.IsArchiveLocation
					? (string.IsNullOrEmpty(previous.Query) ? previous.Path : previous.AddressText)
					: null);
			_ = NavigateTabAsync(ActiveTab, parent.Value, recordHistory: true, selectChildFullPath: childPathToFocus, syncTree: true);
		}
	}

	internal SimpleFileExplorer.PluginSdk.PluginCommandContext BuildPluginCommandContext(IReadOnlyList<FileEntry> entries) {
		List<SimpleFileExplorer.PluginSdk.PluginFileItem> items = new(entries.Count);
		foreach (FileEntry e in entries) {
			items.Add(PluginManagerService.ToPluginFileItem(in e));
		}
		return new SimpleFileExplorer.PluginSdk.PluginCommandContext(CurrentLocalDirectoryPath, items);
	}

	internal SimpleFileExplorer.PluginSdk.PluginCommandContext BuildPluginCommandContextForSelection() {
		if (ActiveTab is null || ActiveTab.SelectionModel.SelectedCount == 0 || ActiveTab.Entries.Length == 0) {
			return new SimpleFileExplorer.PluginSdk.PluginCommandContext(CurrentLocalDirectoryPath, []);
		}
		return BuildPluginCommandContext(ActiveTab.SelectionModel.GetSelectedEntries(ActiveTab.Entries));
	}

	private void OnPluginColumnValuesUpdated() => OnExtendedMetadataUpdated();

	private void OnPluginsChanged() {
		System.Windows.Threading.Dispatcher? uiDisp = Application.Current?.Dispatcher;
		void Handle() {
			if (isDisposed) {
				return;
			}
			ColumnLayout.SyncPluginColumnHeader(PluginManagerService.Instance.ActiveColumnHeaderTitle);
			RaisePropertyChanged(nameof(TitleName));
		}
		if (uiDisp is not null && !uiDisp.CheckAccess()) {
			_ = uiDisp.BeginInvoke(Handle);
		} else {
			Handle();
		}
	}

	private sealed class WindowPluginHostUiBridge : IPluginHostUiBridge {
		private readonly MainWindowViewModel owner;

		public WindowPluginHostUiBridge(MainWindowViewModel owner) => this.owner = owner;

		public string? GetActiveDirectoryPath() => owner.CurrentLocalDirectoryPath;

		public IReadOnlyList<string> GetSelectedPaths() {
			if (owner.ActiveTab is null || owner.ActiveTab.SelectionModel.SelectedCount == 0) {
				return [];
			}
			List<FileEntry> selected = owner.ActiveTab.SelectionModel.GetSelectedEntries(owner.ActiveTab.Entries);
			List<string> paths = new(selected.Count);
			foreach (FileEntry entry in selected) {
				paths.Add(entry.FullPath);
			}
			return paths;
		}

		public void NavigateTo(string pathOrUri, bool openInNewTab) {
			if (string.IsNullOrWhiteSpace(pathOrUri) || !ExplorerLocation.TryParse(pathOrUri, out ExplorerLocation loc)) {
				return;
			}
			System.Windows.Threading.Dispatcher? disp = Application.Current?.Dispatcher;
			void Run() {
				if (owner.isDisposed) {
					return;
				}
				if (openInNewTab) {
					_ = owner.OpenNewTab(loc, activate: true);
				} else {
					_ = owner.NavigateActiveTabAsync(loc, recordHistory: true, syncTree: true);
				}
			}
			if (disp is not null && !disp.CheckAccess()) {
				_ = disp.BeginInvoke(Run);
			} else {
				Run();
			}
		}

		public void RefreshActiveTab() {
			System.Windows.Threading.Dispatcher? disp = Application.Current?.Dispatcher;
			if (disp is not null && !disp.CheckAccess()) {
				_ = disp.BeginInvoke(() => {
					if (!owner.isDisposed) {
						_ = owner.RefreshActiveTabAsync();
					}
				});
			} else if (!owner.isDisposed) {
				_ = owner.RefreshActiveTabAsync();
			}
		}

		public void ShowStatusMessage(string message) {
			System.Windows.Threading.Dispatcher? disp = Application.Current?.Dispatcher;
			if (disp is not null && !disp.CheckAccess()) {
				_ = disp.BeginInvoke(() => {
					if (!owner.isDisposed) {
						owner.ReportStatusMessage(message);
					}
				});
			} else if (!owner.isDisposed) {
				owner.ReportStatusMessage(message);
			}
		}
	}

	private GitWorkbenchViewModel CreateGitWorkbenchViewModel() {
		GitWorkbenchViewModel vm = new();
		vm.AttachHandlers(
			onConfirmAction: msg => MessageBoxService.ShowYesNoQuestion(msg),
			onStatusMessage: ReportStatusMessage,
			onOpenFolder: folderPath => _ = OpenNewTab(ExplorerLocation.FromLocalPath(folderPath), activate: true)
		);
		return vm;
	}

	private void OnGitRepositoryMutated(string mutatedRepoRoot) {
		if (isDisposed || string.IsNullOrWhiteSpace(mutatedRepoRoot)) {
			return;
		}
		System.Windows.Threading.Dispatcher? uiDisp = Application.Current?.Dispatcher;
		void HandleOnUi() {
			if (isDisposed) {
				return;
			}
			string? activeLocal = CurrentLocalDirectoryPath;
			bool currentMatchesRepo =
				(CurrentGitSnapshot.IsRepository && string.Equals(CurrentGitSnapshot.RepositoryRoot, mutatedRepoRoot, StringComparison.OrdinalIgnoreCase))
				|| (!string.IsNullOrEmpty(activeLocal) && activeLocal.StartsWith(mutatedRepoRoot, StringComparison.OrdinalIgnoreCase));
			if (currentMatchesRepo) {
				RefreshGitStatusAsync();
			}
		}
		if (uiDisp is not null && !uiDisp.CheckAccess()) {
			_ = uiDisp.BeginInvoke(HandleOnUi);
		} else {
			HandleOnUi();
		}
	}

	public void ShowGitInspectorSubPane() {
		IsPreviewPaneOpen = true;
		PreviewPane.UpdateWorkspaceGitContext(CurrentLocalDirectoryPath, CurrentGitSnapshot);
		if (PreviewPane.IsGitDockTabAvailable) {
			PreviewPane.ActiveDockPage = InspectorDockPage.Git;
			PreviewPane.UpdateWorkspaceGitContext(CurrentLocalDirectoryPath, CurrentGitSnapshot);
		}
	}

	public void OpenGitWorkbench(string? targetDirectoryOrFilePath = null, bool filterSingleFile = false, bool forceNewTab = false) {
		string? candidatePath = !string.IsNullOrWhiteSpace(targetDirectoryOrFilePath)
			? targetDirectoryOrFilePath
			: (CurrentLocalDirectoryPath ?? (ActiveTab?.CurrentLocation.IsGitLocation == true ? ActiveTab.CurrentLocation.Path : null));
		if (string.IsNullOrWhiteSpace(candidatePath)) {
			ReportStatusMessage("当前位置不支持打开 Git 工作台");
			return;
		}

		bool isFile = File.Exists(candidatePath);
		string? dirPath = isFile ? Path.GetDirectoryName(candidatePath) : candidatePath;
		if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath)) {
			ReportStatusMessage("目标目录不存在，无法打开 Git 工作台");
			return;
		}

		if (!GitStatusService.Instance.TryDiscoverRepositoryFast(dirPath, out string repoRoot, out _, out _)) {
			bool confirmInit = MessageBoxService.ShowYesNoQuestion(
				$"目录“{dirPath}”尚未初始化 Git 仓库。\n\n是否立即执行 git init 并打开 Git 工作台？"
			);
			if (confirmInit) {
				_ = InitAndOpenGitWorkbenchAsync(dirPath);
			}
			return;
		}

		string? filterRel = filterSingleFile && isFile
			? Path.GetRelativePath(repoRoot, candidatePath).Replace('\\', '/')
			: null;
		ExplorerLocation targetLoc = ExplorerLocation.CreateGitWorkbench(repoRoot, filterRel);
		if (!forceNewTab) {
			foreach (ExplorerTabViewModel existing in Tabs) {
				if (existing.CurrentLocation == targetLoc) {
					ActivateTab(existing);
					_ = existing.GitWorkbench?.RefreshAsync();
					return;
				}
			}
		}

		_ = OpenNewTab(targetLoc, activate: true);
	}

	private async Task InitAndOpenGitWorkbenchAsync(string directoryPath) {
		GitOperationResult result = await GitWorkbenchService.Instance.InitRepositoryAsync(directoryPath);
		if (!result.Success) {
			ReportStatusMessage(string.IsNullOrWhiteSpace(result.Message) ? "初始化 Git 仓库失败" : result.Message);
			return;
		}
		ReportStatusMessage("已初始化 Git 仓库");
		RefreshGitStatusAsync();
		_ = OpenNewTab(ExplorerLocation.CreateGitWorkbench(directoryPath), activate: true);
	}

	public IDelegateCommand RefreshCommand =>
		field ??= new DelegateCommand(() => _ = RefreshActiveTabAsync());

	public Task RefreshActiveTabAsync() {
		if (ActiveTab is null) {
			return Task.CompletedTask;
		}
		if (ActiveTab.IsGitWorkbenchTab) {
			return ActiveTab.GitWorkbench?.RefreshAsync() ?? Task.CompletedTask;
		}
		if (ActiveTab.IsDedicatedSearchTab || ActiveTab.IsShowingSearchResults) {
			string refreshQuery = !string.IsNullOrWhiteSpace(ActiveTab.FilterOrSearchQuery)
				? ActiveTab.FilterOrSearchQuery
				: (ActiveTab.PendingSearchInputText ?? string.Empty);
			RecursiveSearchFilterProfile refreshProfile = ActiveTab.SearchFilterProfile;
			if (string.IsNullOrWhiteSpace(refreshQuery) && !refreshProfile.CanRunWithoutNameQuery) {
				return Task.CompletedTask;
			}
			string rootText = !string.IsNullOrWhiteSpace(ActiveTab.SearchRootPath)
				? ActiveTab.SearchRootPath
				: ActiveTab.CurrentLocation.AddressText;
			ExplorerLocation? scopeOverride = TryResolveSearchWorkbenchScope(rootText, out ExplorerLocation parsedScope, out _)
				? parsedScope
				: null;
			return StartRecursiveSearchInTabAsync(ActiveTab, refreshQuery, refreshProfile, scopeOverride, recordHistory: false);
		}
		if (ActiveTab.IsBranchViewActive) {
			return RunBranchScanAsync(ActiveTab);
		}
		CaptureOutgoingScrollOffsets();
		CaptureTabSelectionForInPlaceRefresh(ActiveTab, out string? focusedPath, out List<string>? selectedPaths);
		double prevVertical = ActiveTab.VerticalScrollOffset;
		_ = TreeController.RefreshDrivesAndExpandedAsync();
		if (IsIndependentTreePerTab && !ReferenceEquals(TreeController, sharedTreeController)) {
			_ = sharedTreeController.InitializeDrivesAsync();
		}
		return NavigateTabAsync(
			ActiveTab,
			ActiveTab.CurrentLocation,
			recordHistory: false,
			selectChildFullPath: focusedPath,
			restoreVerticalOffset: prevVertical,
			syncTree: false,
			multiSelectPaths: selectedPaths,
			isInPlaceRefresh: true
		);
	}

	private static void CaptureTabSelectionForInPlaceRefresh(
		ExplorerTabViewModel tab,
		out string? focusedPath,
		out List<string>? selectedPaths
	) {
		if (tab.SelectionModel.SelectedCount <= 0 || tab.Entries.Length == 0) {
			focusedPath = null;
			selectedPaths = null;
			return;
		}

		List<FileEntry> selectedEntries = tab.SelectionModel.GetSelectedEntries(tab.Entries);
		if (selectedEntries.Count == 0) {
			focusedPath = null;
			selectedPaths = null;
			return;
		}

		List<string> paths = new(selectedEntries.Count);
		for (int i = 0; i < selectedEntries.Count; i++) {
			paths.Add(selectedEntries[i].FullPath);
		}

		string? currentFocus = tab.GetFocusedItemPath();
		focusedPath = !string.IsNullOrEmpty(currentFocus) && tab.SelectionModel.IsSelected(tab.SelectionModel.FocusedIndex)
			? currentFocus
			: paths[0];
		selectedPaths = paths;
	}

	public IDelegateCommand ToggleHiddenItemsCommand =>
		field ??= new DelegateCommand(ToggleHiddenItems);

	private void ToggleHiddenItems() {
		ShowHiddenItems = !ShowHiddenItems;
		AppSettingsService.Instance.Model.ShowHiddenItems = ShowHiddenItems;
		AppSettingsService.Instance.SaveSettings();

		RefreshDrivesAcrossLoadedTrees();
		foreach (ExplorerTabViewModel tab in Tabs) {
			if (ReferenceEquals(tab, ActiveTab)) {
				if (tab.IsBranchViewActive) {
					_ = RunBranchScanAsync(tab);
				} else {
					CaptureOutgoingScrollOffsets();
					CaptureTabSelectionForInPlaceRefresh(tab, out string? focusedPath, out List<string>? selectedPaths);
					_ = NavigateTabAsync(
						tab,
						tab.CurrentLocation,
						recordHistory: false,
						selectChildFullPath: focusedPath,
						restoreVerticalOffset: tab.VerticalScrollOffset,
						syncTree: false,
						multiSelectPaths: selectedPaths,
						isInPlaceRefresh: true
					);
				}
			} else {
				// 后台标签页标记为待重新加载，切过去时自动按新隐藏选项重刷
				tab.HasLoadedOnce = false;
			}
		}
	}

	public IDelegateCommand NewWindowCommand => field ??= new DelegateCommand(OpenNewWindow);

	private void OpenNewWindow() {
		CaptureOutgoingScrollOffsets();
		RecordTabSelectionMemory(ActiveTab);
		_ = ExplorerWindowManager.Instance.CreateAndShowWindow(CurrentLocation.AddressText);
	}

	public IDelegateCommand CycleThemeCommand => field ??= new DelegateCommand(CycleTheme);

	private void CycleTheme() => _ = ThemeManager.Instance.CycleNextTheme();

	public void SetAppTheme(AppTheme theme) {
		ThemeManager.Instance.SetTheme(theme);
		AppSettingsService.Instance.Model.Theme = theme;
		AppSettingsService.Instance.SaveSettings();
		UpdateThemeLabel();
	}

	public IDelegateCommand ShowAboutCommand => field ??= new DelegateCommand(ShowAbout);

	public IDelegateCommand OpenStorageAnalysisCommand => field ??= new DelegateCommand(
		() => ShowStorageAnalysis(null, StorageAnalysisInitialTab.SpaceBreakdown)
	);

	public void ShowStorageAnalysis(
		string? explicitDirectoryPath,
		StorageAnalysisInitialTab initialTab = StorageAnalysisInitialTab.SpaceBreakdown
	) {
		string? targetDir = explicitDirectoryPath;
		if (string.IsNullOrWhiteSpace(targetDir)) {
			targetDir = CurrentLocalDirectoryPath;
		}
		if (string.IsNullOrWhiteSpace(targetDir) && ActiveTab is not null) {
			List<FileEntry> selected = ActiveTab.SelectionModel.GetSelectedEntries(ActiveTab.Entries);
			if (selected.Count > 0 && selected[0].IsDirectoryLike && !string.IsNullOrWhiteSpace(selected[0].FullPath)) {
				targetDir = selected[0].FullPath;
			}
		}

		if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir)) {
			StatusMetricsText = "请先进入或选择一个本地磁盘/文件夹后再打开空间分析器";
			return;
		}

		StorageAnalysisDialogParameter param = new(
			InitialDirectory: targetDir,
			InitialTab: initialTab,
			RevealPathInMainWindowCallback: RevealLocalFileOrFolderInNewOrActiveTab
		);

		_ = StorageAnalysisDialog.ShowDialog(this, param);
		if (param.AnyFilesDeleted && ActiveTab is not null && ActiveTab.CurrentLocation.Kind == LocationKind.LocalPath) {
			RefreshCommand.Execute(null);
		}
	}

	private void RevealLocalFileOrFolderInNewOrActiveTab(string targetFullPath) {
		if (string.IsNullOrWhiteSpace(targetFullPath)) {
			return;
		}

		string norm = ExplorerLocation.NormalizeLocalPath(targetFullPath);
		if (Directory.Exists(norm)) {
			_ = OpenNewTab(ExplorerLocation.FromLocalPath(norm), activate: true);
			return;
		}

		string? parent = Path.GetDirectoryName(norm);
		if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent)) {
			_ = OpenNewTab(ExplorerLocation.FromLocalPath(parent), activate: true, selectChildFullPath: norm);
		}
	}

	private void ShowAbout() => ShowSettingsAtCategory(SettingsCategoryKeys.About);

	public IDelegateCommand ShowSettingsCommand => field ??= new DelegateCommand(() => ShowSettingsAtCategory(null));

	public void ShowSettingsAtCategory(string? categoryOverride = null) {
		if (autoPersistSession) {
			FlushActiveSelectionMemory();
		} else {
			CaptureOutgoingScrollOffsets();
			RecordTabSelectionMemory(ActiveTab);
		}
		AppSettingsModel cur = AppSettingsService.Instance.Model;
		List<ColorFilterRuleModel> clonedRules = new(cur.ColorFilterRules.Count);
		foreach (ColorFilterRuleModel r in cur.ColorFilterRules) {
			clonedRules.Add(r.Clone());
		}

		List<FolderViewRuleModel> clonedFolderViews = new(cur.FolderViewRules.Count);
		foreach (FolderViewRuleModel fv in cur.FolderViewRules) {
			clonedFolderViews.Add(fv.Clone());
		}

		List<SystemTreeEntryConfigModel> clonedSysTree = new(cur.ThisPcSystemFolders.Count);
		foreach (SystemTreeEntryConfigModel st in cur.ThisPcSystemFolders) {
			clonedSysTree.Add(st.Clone());
		}

		List<CustomHideRuleModel> clonedHideRules = new(cur.CustomHideRules.Count);
		foreach (CustomHideRuleModel hr in cur.CustomHideRules) {
			clonedHideRules.Add(hr.Clone());
		}

		List<CustomIconRuleModel> clonedIconRules = new(cur.CustomIconRules.Count);
		foreach (CustomIconRuleModel ir in cur.CustomIconRules) {
			clonedIconRules.Add(ir.Clone());
		}

		(List<ColumnStateSnapshot> liveDirCols, List<ColumnStateSnapshot> _) = ColumnLayout.ExportSnapshots();

		SettingsDialogParameter param = new(
			Theme: cur.Theme,
			ListFontSize: cur.ListFontSize,
			ShowHiddenItems: cur.ShowHiddenItems,
			ShowProtectedSystemFiles: cur.ShowProtectedSystemFiles,
			ConfirmDragDrop: cur.ConfirmDragDrop,
			DefaultTerminal: cur.DefaultTerminal,
			SizeUnitMode: cur.SizeUnitMode,
			StatusBarSizeUnitMode: cur.StatusBarSizeUnitMode,
			SizeGraphicStyle: cur.SizeGraphicStyle,
			ShowFolderFileCount: cur.ShowFolderFileCount,
			CacheFolderSizes: cur.CacheFolderSizes,
			AutoCalculateFolderSizes: cur.AutoCalculateFolderSizes,
			EnableColorFilters: cur.EnableColorFilters,
			ApplyColorFilterToFileList: cur.ApplyColorFilterToFileList,
			ApplyColorFilterToFolderTree: cur.ApplyColorFilterToFolderTree,
			ColorFilterRules: clonedRules,
			ShowTreeActivePathLine: cur.ShowTreeActivePathLine,
			TreeActivePathLineColorHex: cur.TreeActivePathLineColorHex,
			EnableNtfsMftIndex: cur.EnableNtfsMftIndex,
			AutoLaunchNtfsIndexerOnStartup: cur.AutoLaunchNtfsIndexerOnStartup,
			KeepNtfsIndexerResident: cur.KeepNtfsIndexerResident,
			InitialCategoryKey: !string.IsNullOrWhiteSpace(categoryOverride) ? categoryOverride : cur.LastSettingsCategoryKey,
			ApplyCallback: ApplyUpdatedSettings,
			EnableFolderViewRules: cur.EnableFolderViewRules,
			DefaultDirectoryView: cur.DefaultDirectoryView.Clone(),
			DefaultThisPcView: cur.DefaultThisPcView.Clone(),
			FolderViewRules: clonedFolderViews,
			LiveWindowDirectoryColumns: liveDirCols,
			ThumbnailSizePresets: ThumbnailSizePresetModel.NormalizePresets(cur.ThumbnailSizePresets),
			ThumbnailStretchMode: cur.ThumbnailStretchMode,
			EnableThumbnailDiskCache: cur.EnableThumbnailDiskCache,
			CacheThumbnailsLocalDisk: cur.CacheThumbnailsLocalDisk,
			CacheThumbnailsRemovableAndNetwork: cur.CacheThumbnailsRemovableAndNetwork,
			CacheThumbnailsSearchResults: cur.CacheThumbnailsSearchResults,
			CustomThumbnailCacheDirectory: cur.CustomThumbnailCacheDirectory,
			PreGenerateAllThumbnailsInFolder: cur.PreGenerateAllThumbnailsInFolder,
			ShowThumbnailDimensionBadge: cur.ShowThumbnailDimensionBadge,
			ShowThumbnailTypeIconOverlay: cur.ShowThumbnailTypeIconOverlay,
			WaterfallOrientation: cur.WaterfallOrientation,
			WaterfallLabelMode: cur.WaterfallLabelMode,
			WaterfallBaseSize: cur.WaterfallBaseSize,
			WaterfallGifPlaybackMode: cur.WaterfallGifPlaybackMode,
			WaterfallVideoPlaybackMode: cur.WaterfallVideoPlaybackMode,
			UiSpacing: cur.UiSpacing.Clone(),
			ShowQuickAccessInTree: cur.ShowQuickAccessInTree,
			ShowRecycleBinInTree: cur.ShowRecycleBinInTree,
			ThisPcSystemFolders: clonedSysTree,
			PreviewPaneDockPosition: cur.PreviewPaneDockPosition,
			NonGitDockBehavior: cur.NonGitDockBehavior,
			EnablePluginSystem: cur.EnablePluginSystem,
			CustomShortcuts: KeyboardShortcutService.BuildOverridesDictionary(KeyboardShortcutService.BuildMergedBindings(cur.CustomShortcuts)),
			RememberFolderSelection: cur.RememberFolderSelection,
			OpenFoldersInNewTabFromSearchTab: cur.OpenFoldersInNewTabFromSearchTab,
			LogVerbosity: cur.LogVerbosity,
			EnabledLogCategories: cur.EnabledLogCategories,
			LogRetentionDays: cur.LogRetentionDays,
			BinaryHexPreviewBytes: cur.BinaryHexPreviewBytes,
			RenameTabCyclesAdjacentItem: cur.RenameTabCyclesAdjacentItem,
			EnableStatusBarQuickActions: cur.EnableStatusBarQuickActions,
			PreviewTextWordWrap: cur.PreviewTextWordWrap,
			CompareMode: cur.CompareMode,
			ExternalCompareToolPreset: cur.ExternalCompareToolPreset,
			CustomExternalCompareToolPath: cur.CustomExternalCompareToolPath,
			CustomExternalCompareToolArgs: cur.CustomExternalCompareToolArgs,
			ColumnClickSortOrder: cur.ColumnClickSortOrder,
			DetailsGridLines: cur.DetailsGridLines,
			ShowAlternatingRowColors: cur.ShowAlternatingRowColors,
			IndependentTreePerTab: cur.IndependentTreePerTab,
			AutoSyncTreeOnNavigation: cur.AutoSyncTreeOnNavigation,
			IncludeSystemShellNewItems: cur.IncludeSystemShellNewItems,
			ShowTopmostButtonInTitleBar: cur.ShowTopmostButtonInTitleBar,
			ShowSidebarTree: cur.ShowSidebarTree,
			TabStripButtonsPosition: cur.TabStripButtonsPosition,
			TabAnimationStyle: cur.TabAnimationStyle,
			CommandBarPlacement: cur.CommandBarPlacement,
			StatusBarSpanMode: cur.StatusBarSpanMode,
			EnableCustomHideRules: cur.EnableCustomHideRules,
			CustomHideRules: clonedHideRules,
			IconStyleMode: cur.IconStyleMode,
			EnableCustomIconRules: cur.EnableCustomIconRules,
			CustomIconRules: clonedIconRules,
			ShowTreeRecentLocations: cur.ShowTreeRecentLocations,
			TreeRecentIndicatorStyle: cur.TreeRecentIndicatorStyle,
			TreeRecentIndicatorColorHex: cur.TreeRecentIndicatorColorHex,
			RecentVisitedLocationsMaxCount: cur.RecentVisitedLocationsMaxCount,
			PathAliases: cur.PathAliases
		);
		if (SettingsDialog.ShowOKCancel(this, param) && param.Result is not null) {
			ApplyUpdatedSettings(param.Result);
		}
	}

	public IDelegateCommand StatusFilterActionCommand =>
		field ??= new DelegateCommand(HandleStatusFilterBadgeAction);

	public IDelegateCommand NewFolderCommand =>
		field ??= new DelegateCommand(() => _ = CreateNewFolderInCurrentTabAsync(), () => CanModifyCurrentDirectory);

	public IDelegateCommand OpenCurrentDirectoryInSystemExplorerCommand =>
		field ??= new DelegateCommand(OpenCurrentDirectoryInSystemExplorer);

	public IDelegateCommand NewTextFileCommand =>
		field ??= new DelegateCommand(() => _ = CreateNewFileInCurrentTabAsync("新建文本文档.txt"), () => CanModifyCurrentDirectory);

	public IDelegateCommand UndoFileOperationCommand =>
		field ??= new DelegateCommand(() => _ = UndoLastFileOperationAsync(), () => CanUndoFileOperation);

	public IDelegateCommand RedoFileOperationCommand =>
		field ??= new DelegateCommand(() => _ = RedoLastFileOperationAsync(), () => CanRedoFileOperation);

	// ==================== 快捷键目录辅助方法 ====================

	public bool IsWindowTopmost {
		get => GetProperty(() => IsWindowTopmost);
		set {
			if (SetProperty(() => IsWindowTopmost, value)) {
				RaisePropertyChanged(nameof(TopmostStatusVisibility));
				RaisePropertyChanged(nameof(TitleBarTopmostIcon));
				RaisePropertyChanged(nameof(TitleBarTopmostTooltip));
			}
		}
	}

	public bool ShowTopmostButtonInTitleBar {
		get => GetProperty(() => ShowTopmostButtonInTitleBar);
		set {
			if (SetProperty(() => ShowTopmostButtonInTitleBar, value)) {
				RaisePropertyChanged(nameof(TitleBarTopmostButtonVisibility));
			}
		}
	}

	public Visibility TitleBarTopmostButtonVisibility =>
		ShowTopmostButtonInTitleBar ? Visibility.Visible : Visibility.Collapsed;

	public IconNameEnum TitleBarTopmostIcon =>
		IsWindowTopmost ? IconNameEnum.Pin_Filled : IconNameEnum.Pin_Regular;

	public string TitleBarTopmostTooltip {
		get {
			string gesture = KeyboardShortcutService.Instance.GetPrimaryDisplayText(ShortcutActionIds.WindowToggleTopmost);
			string baseText = IsWindowTopmost ? "取消窗口置顶" : "窗口置顶";
			return string.IsNullOrEmpty(gesture) ? baseText : $"{baseText} ({gesture})";
		}
	}

	public IDelegateCommand ToggleWindowTopmostCommand =>
		field ??= new DelegateCommand(ToggleWindowTopmost);

	public Visibility TopmostStatusVisibility =>
		IsWindowTopmost ? Visibility.Visible : Visibility.Collapsed;

	public bool IsStatusBarQuickActionsEnabled =>
		AppSettingsService.Instance.Model.EnableStatusBarQuickActions;

	public void ToggleWindowTopmost() {
		IsWindowTopmost = !IsWindowTopmost;
		StatusMetricsText = IsWindowTopmost ? "窗口已置顶" : "已取消窗口置顶";
	}

	public void HandleStatusBarSelectionClick() {
		if (!IsStatusBarQuickActionsEnabled || ActiveTab is null) {
			return;
		}
		List<FileEntry> selected = ActiveTab.SelectionModel.GetSelectedEntries(ActiveTab.Entries);
		if (selected.Count == 0) {
			return;
		}

		List<string> uncalculatedFolders = [];
		foreach (FileEntry item in selected) {
			if (item.Kind == FileEntryKind.Directory
				&& !string.IsNullOrEmpty(item.FullPath)
				&& !FolderSizeService.Instance.TryGetCachedMetrics(item.FullPath, out _)) {
				uncalculatedFolders.Add(item.FullPath);
			}
		}

		if (uncalculatedFolders.Count > 0) {
			_ = CalculateSelectedOrSpecificFoldersAsync(uncalculatedFolders);
			return;
		}

		if (!string.IsNullOrWhiteSpace(SelectionSummaryText)) {
			try {
				Clipboard.SetDataObject(SelectionSummaryText, copy: true);
				StatusMetricsText = "已复制选中统计";
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
	}

	public void CopyCurrentGitBranchName() {
		if (!HasGitRepository || string.IsNullOrWhiteSpace(CurrentGitSnapshot.BranchName)) {
			return;
		}
		try {
			Clipboard.SetDataObject(CurrentGitSnapshot.BranchName, copy: true);
			StatusMetricsText = $"已复制分支名：{CurrentGitSnapshot.BranchName}";
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	public void ResetCurrentViewSizeToDefault() {
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		if (IsThumbnailsView) {
			int defaultW = DefaultThumbnailCardSize;
			int defaultH = DefaultThumbnailCardHeight;
			ThumbnailCardSize = defaultW;
			ThumbnailCardHeight = defaultH;
			if (ActiveTab is not null) {
				ActiveTab.ThumbnailCardSize = defaultW;
				ActiveTab.ThumbnailCardHeight = defaultH;
				ActiveTab.HasExplicitThumbnailSizeOverride = false;
			}
			StatusMetricsText = $"缩略图尺寸已复位为 {defaultW}×{defaultH} px";
		} else if (IsWaterfallView) {
			int defaultWf = WaterfallViewLimits.ClampBaseSize(settings.WaterfallBaseSize);
			WaterfallBaseSize = defaultWf;
			if (ActiveTab is not null) {
				ActiveTab.WaterfallBaseSize = defaultWf;
				ActiveTab.HasExplicitWaterfallSizeOverride = false;
			}
			StatusMetricsText = $"瀑布流基准尺寸已复位为 {defaultWf} px";
		} else {
			int defaultFont = NormalizeEvenFontSize(settings.DefaultDirectoryView.ListFontSize);
			if (ListFontSize != defaultFont) {
				ListFontSize = defaultFont;
				ActiveTab?.ListFontSize = defaultFont;
			}
			StatusMetricsText = $"字号已复位为 {defaultFont} px";
		}
	}

	public void AdjustActiveViewZoom(int stepDirection) {
		if (IsThumbnailsView) {
			AdjustThumbnailCardSizeDelta(stepDirection > 0 ? 24 : -24);
		} else if (IsWaterfallView) {
			AdjustWaterfallBaseSizeDelta(stepDirection > 0 ? 24 : -24);
		} else {
			AdjustListFontSize(stepDirection > 0 ? 1 : -1);
		}
	}

	public bool CanCompareSelectedTwoItems(out string leftPath, out string rightPath) {
		leftPath = string.Empty;
		rightPath = string.Empty;
		if (ActiveTab is null || ActiveTab.Entries.Length < 2) {
			return false;
		}
		List<FileEntry> selected = ActiveTab.SelectionModel.GetSelectedEntries(ActiveTab.Entries);
		if (selected.Count != 2) {
			return false;
		}
		FileEntry first = selected[0];
		FileEntry second = selected[1];
		bool bothFiles = first.Kind == FileEntryKind.File && second.Kind == FileEntryKind.File;
		bool bothDirs = first.Kind == FileEntryKind.Directory && second.Kind == FileEntryKind.Directory;
		if ((!bothFiles && !bothDirs) || string.IsNullOrEmpty(first.FullPath) || string.IsNullOrEmpty(second.FullPath)) {
			return false;
		}
		leftPath = first.FullPath;
		rightPath = second.FullPath;
		return true;
	}

	public void CompareSelectedTwoItems(bool forceExternalTool = false) {
		if (!CanCompareSelectedTwoItems(out string leftPath, out string rightPath)) {
			StatusMetricsText = "请先选中 2 个文件或 2 个文件夹再执行对比";
			return;
		}
		CompareTwoPaths(leftPath, rightPath, forceExternalTool);
	}

	public void CompareTwoPaths(string leftPath, string rightPath, bool forceExternalTool = false) {
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		if (forceExternalTool || settings.CompareMode == FileCompareMode.ExternalTool) {
			if (FileCompareService.Instance.TryLaunchExternalCompare(
				leftPath,
				rightPath,
				settings.ExternalCompareToolPreset,
				settings.CustomExternalCompareToolPath,
				settings.CustomExternalCompareToolArgs,
				out string toolName,
				out string err)) {
				StatusMetricsText = $"已使用 {toolName} 打开对比";
				return;
			}
			if (forceExternalTool) {
				StatusMetricsText = err;
				MessageBoxService.ShowError(err);
				return;
			}
			// 外部工具不可用时平滑回退到内置 DiffPlex 窗口
			StatusMetricsText = "未检测到外部对比工具，已切换为内置对比";
		}

		FileCompareDialogParameter param = new(leftPath, rightPath);
		_ = FileCompareDialog.ShowDialog(this, param);
	}

	public void InvertSelectionInActiveTab() => ActiveTab?.SelectionModel.InvertSelection();

	internal static List<int> FindSameExtensionIndices(FileEntry[]? entries, int anchorIndex, out string matchedLabel) {
		matchedLabel = string.Empty;
		List<int> result = [];
		if (entries is null || (uint)anchorIndex >= (uint)entries.Length) {
			return result;
		}

		FileEntry anchor = entries[anchorIndex];
		if (anchor.IsDirectoryLike) {
			matchedLabel = anchor.Kind == FileEntryKind.Drive ? "驱动器" : "文件夹";
			for (int i = 0; i < entries.Length; i++) {
				if (entries[i].Kind == anchor.Kind) {
					result.Add(i);
				}
			}
			return result;
		}

		string targetExt = Path.GetExtension(anchor.Name);
		matchedLabel = string.IsNullOrEmpty(targetExt) ? "无扩展名文件" : targetExt.ToLowerInvariant();
		for (int i = 0; i < entries.Length; i++) {
			if (entries[i].IsDirectoryLike) {
				continue;
			}
			string ext = Path.GetExtension(entries[i].Name);
			if (string.Equals(ext, targetExt, StringComparison.OrdinalIgnoreCase)) {
				result.Add(i);
			}
		}
		return result;
	}

	internal static List<int> FindPatternMatchingIndices(FileEntry[]? entries, string pattern) {
		List<int> result = [];
		if (entries is null || entries.Length == 0 || string.IsNullOrWhiteSpace(pattern)) {
			return result;
		}

		FileQueryMatcher matcher = new(pattern);
		if (matcher.IsEmpty) {
			return result;
		}

		for (int i = 0; i < entries.Length; i++) {
			if (matcher.IsMatch(entries[i].Name.AsSpan())) {
				result.Add(i);
			}
		}
		return result;
	}

	public int SelectSameExtensionInActiveTab() {
		if (ActiveTab is null || ActiveTab.Entries.Length == 0) {
			return 0;
		}

		int anchorIdx = ActiveTab.SelectionModel.FocusedIndex;
		if ((uint)anchorIdx >= (uint)ActiveTab.Entries.Length) {
			anchorIdx = -1;
			for (int i = 0; i < ActiveTab.Entries.Length; i++) {
				if (ActiveTab.SelectionModel.IsSelected(i)) {
					anchorIdx = i;
					break;
				}
			}
		}
		if (anchorIdx < 0) {
			StatusMetricsText = "请先选中一个参考文件或文件夹";
			return 0;
		}

		List<int> matched = FindSameExtensionIndices(ActiveTab.Entries, anchorIdx, out string label);
		int count = ActiveTab.SelectionModel.SelectIndices(matched);
		StatusMetricsText = $"已选中 {count:N0} 个 {label}";
		return count;
	}

	public int SelectByWildcardPatternInActiveTab(string pattern) {
		if (ActiveTab is null || ActiveTab.Entries.Length == 0 || string.IsNullOrWhiteSpace(pattern)) {
			return 0;
		}

		List<int> matched = FindPatternMatchingIndices(ActiveTab.Entries, pattern);
		if (matched.Count == 0) {
			StatusMetricsText = $"未找到匹配“{pattern.Trim()}”的项目";
			return 0;
		}

		int count = ActiveTab.SelectionModel.SelectIndices(matched);
		StatusMetricsText = $"已按“{pattern.Trim()}”选中 {count:N0} 项";
		return count;
	}

	public int SelectByRuleInActiveTab(SelectionRuleOptions options) {
		if (ActiveTab is null || ActiveTab.Entries.Length == 0 || string.IsNullOrWhiteSpace(options.Pattern)) {
			return 0;
		}

		SelectionRuleMatchResult eval = SelectionRuleMatcher.Evaluate(ActiveTab.Entries.AsSpan(), options);
		if (!eval.IsValid) {
			StatusMetricsText = eval.ErrorMessage ?? "匹配规则无效";
			return 0;
		}

		if (eval.MatchedIndices.Count == 0 && options.ApplyMode != SelectionRuleApplyMode.Replace) {
			StatusMetricsText = $"未找到匹配“{options.Pattern.Trim()}”的项目";
			return 0;
		}

		List<int> currentSelected = [];
		for (int i = 0; i < ActiveTab.Entries.Length; i++) {
			if (ActiveTab.SelectionModel.IsSelected(i)) {
				currentSelected.Add(i);
			}
		}

		List<int> finalIndices = SelectionRuleMatcher.ComputeResultSelection(currentSelected, eval.MatchedIndices, options.ApplyMode);
		int count = ActiveTab.SelectionModel.SelectIndices(finalIndices);

		RecordSelectionPatternHistory(options.Pattern.Trim());
		StatusMetricsText = options.ApplyMode switch {
			SelectionRuleApplyMode.Add => $"已追加匹配项，当前共选中 {count:N0} 项",
			SelectionRuleApplyMode.Subtract => $"已从选中排除 {eval.MatchedIndices.Count:N0} 项，剩余 {count:N0} 项",
			_ => count > 0
				? $"已按“{options.Pattern.Trim()}”选中 {count:N0} 项"
				: $"未找到匹配“{options.Pattern.Trim()}”的项目",
		};
		return count;
	}

	private static void RecordSelectionPatternHistory(string pattern) {
		if (string.IsNullOrWhiteSpace(pattern)) {
			return;
		}
		List<string> history = AppSettingsService.Instance.Model.RecentSelectionPatterns;
		for (int i = history.Count - 1; i >= 0; i--) {
			if (string.Equals(history[i], pattern, StringComparison.OrdinalIgnoreCase)) {
				history.RemoveAt(i);
			}
		}
		history.Insert(0, pattern);
		const int maxPatterns = 12;
		while (history.Count > maxPatterns) {
			history.RemoveAt(history.Count - 1);
		}
		AppSettingsService.Instance.SaveSettings();
	}

	public void PromptSelectByPatternInActiveTab() {
		if (ActiveTab is null || ActiveTab.Entries.Length == 0) {
			return;
		}

		List<string> recentPatterns = AppSettingsService.Instance.Model.RecentSelectionPatterns;
		string initialPattern = recentPatterns.Count > 0 ? recentPatterns[0] : "*.png;*.jpg";
		int focused = ActiveTab.SelectionModel.FocusedIndex;
		if ((uint)focused < (uint)ActiveTab.Entries.Length && !ActiveTab.Entries[focused].IsDirectoryLike) {
			string ext = Path.GetExtension(ActiveTab.Entries[focused].Name);
			if (!string.IsNullOrEmpty(ext)) {
				initialPattern = $"*{ext}";
			}
		}

		SelectByRuleDialogParameter param = new(
			Entries: ActiveTab.Entries,
			InitialPattern: initialPattern,
			RecentPatterns: [.. recentPatterns]
		);
		if (SelectByRuleDialog.ShowOKCancel(this, param) && param.ResultOptions is not null) {
			_ = SelectByRuleInActiveTab(param.ResultOptions);
		}
	}

	public void OpenSelectedFolderInNewTab() {
		if (ActiveTab is null || ActiveTab.SelectionModel.SelectedCount == 0 || ActiveTab.Entries.Length == 0) {
			return;
		}
		List<FileEntry> selected = ActiveTab.SelectionModel.GetSelectedEntries(ActiveTab.Entries);
		foreach (FileEntry item in selected) {
			if (item.Kind == FileEntryKind.Directory && !string.IsNullOrEmpty(item.FullPath)) {
				_ = OpenNewTab(ExplorerLocation.FromLocalPath(item.FullPath), activate: false);
			} else if (item.Kind == FileEntryKind.Drive && !string.IsNullOrEmpty(item.FullPath)) {
				_ = OpenNewTab(ExplorerLocation.FromLocalPath(item.FullPath), activate: false);
			}
		}
	}

	public void NavigateToSystemFolderKind(SystemTreeFolderKind kind) {
		string? path = SystemTreeEntryConfigModel.TryResolvePhysicalPath(kind);
		if (!string.IsNullOrEmpty(path)) {
			_ = NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(path), recordHistory: true, syncTree: true);
		}
	}

	public void GoToCurrentDriveRoot() {
		string? dir = CurrentLocalDirectoryPath;
		if (string.IsNullOrWhiteSpace(dir)) {
			return;
		}
		string? root = Path.GetPathRoot(dir);
		if (!string.IsNullOrEmpty(root)) {
			_ = NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(root), recordHistory: true, syncTree: true);
		}
	}

	public void CopyCurrentDirectoryPathToClipboard() {
		string text = CurrentLocation.AddressText;
		if (string.IsNullOrWhiteSpace(text)) {
			return;
		}
		if (ExplorerClipboardService.Instance.SetPlainText(text)) {
			NotifyPathCopied(text);
		}
	}

	public void SetThumbnailSizePreset(int widthPx) =>
		SetThumbnailSizePreset(widthPx, ThumbnailSizePresetModel.DeriveLegacyHeight(widthPx));

	public void SetThumbnailSizePreset(int widthPx, int heightPx) {
		int clampedW = ThumbnailSizePresetModel.ClampDimension(widthPx);
		int clampedH = ThumbnailSizePresetModel.ResolveHeight(clampedW, heightPx);
		if (ActiveTab is not null) {
			ActiveTab.ThumbnailCardSize = clampedW;
			ActiveTab.ThumbnailCardHeight = clampedH;
			ActiveTab.HasExplicitThumbnailSizeOverride = true;
			ActiveTab.HasAdHocViewTweaks = true;
		}
		ThumbnailCardSize = clampedW;
		ThumbnailCardHeight = clampedH;
		SetViewMode(ExplorerViewMode.Thumbnails);
		if (ActiveTab is not null) {
			TryAutoSaveActiveTabRule();
			RaiseFolderViewRuleStatusChanged();
		}
		SaveTabsAndColumnsToSession();
	}

	public void CycleThumbnailStretchMode() {
		ThumbnailStretchMode next = CurrentThumbnailStretchMode switch {
			ThumbnailStretchMode.UniformToFill => ThumbnailStretchMode.Uniform,
			ThumbnailStretchMode.Uniform => ThumbnailStretchMode.Fill,
			ThumbnailStretchMode.Fill => ThumbnailStretchMode.ScaleDown,
			_ => ThumbnailStretchMode.UniformToFill,
		};
		SetThumbnailStretchMode(next);
	}

	public void ZoomActiveView(int direction) {
		if (IsThumbnailsView) {
			AdjustThumbnailCardSizeDelta(direction > 0 ? 24 : -24);
		} else if (IsWaterfallView) {
			AdjustWaterfallBaseSizeDelta(direction > 0 ? 24 : -24);
		} else {
			AdjustListFontSize(direction > 0 ? 1 : -1);
		}
	}

	public void ToggleCurrentDirectoryQuickAccessPin() {
		string? dir = CurrentLocalDirectoryPath;
		if (!string.IsNullOrEmpty(dir)) {
			ToggleQuickAccessPin(dir);
		}
	}

	public void RevealSelectedOrCurrentInSystemExplorer() {
		if (ActiveTab is not null && ActiveTab.SelectionModel.SelectedCount > 0) {
			string? focused = ActiveTab.GetFocusedItemPath();
			if (!string.IsNullOrEmpty(focused) && !ExplorerLocation.TryParseArchiveVirtualPath(focused, out _, out _)) {
				RevealPathInSystemExplorer(focused, selectTarget: true);
				return;
			}
		}
		if (!string.IsNullOrEmpty(CurrentLocalDirectoryPath)) {
			RevealPathInSystemExplorer(CurrentLocalDirectoryPath, selectTarget: false);
		}
	}

	public void ShowOpenWithForSelected() {
		string? focused = ActiveTab?.GetFocusedItemPath();
		if (!string.IsNullOrEmpty(focused) && !ExplorerLocation.TryParseArchiveVirtualPath(focused, out _, out _) && File.Exists(focused)) {
			ShowOpenWithForPath(focused);
		}
	}

	public void ToggleSortByColumnFromShortcut(FileSortColumn column) {
		if (ActiveTab is null) {
			return;
		}
		bool nextAsc = ActiveTab.SortOptions.Column != column || !ActiveTab.SortOptions.Ascending;
		SetExplicitSort(column, nextAsc);
	}

	#endregion

	#region M18 ~ M20 文件夹视图规则、全视图分组与此电脑视图控制

	private void ApplyGroupingToTabEntries(ExplorerTabViewModel tab, FileEntry[] entries) {
		if (entries is null || entries.Length == 0) {
			tab.Entries = [];
			tab.GroupSections = [];
			return;
		}

		if (!tab.GroupOptions.IsGrouped) {
			tab.Entries = entries;
			tab.GroupSections = [];
			return;
		}

		FileEntry[] copy = new FileEntry[entries.Length];
		Array.Copy(entries, copy, entries.Length);
		string? branchTreeRoot = tab.IsBranchViewActive
			&& tab.SortOptions.Column == FileSortColumn.ParentPath
			? tab.SearchRootPath
			: null;
		FileEntryGroupSection[] sections = FileGroupingEngine.SortAndGroupInPlace(
			copy,
			tab.GroupOptions,
			CreateEntryComparer(tab.SortOptions, branchTreeRoot),
			tab.CollapsedGroupKeys,
			DateTime.Now,
			static e => FileIconService.Instance.GetTypeDescription(in e),
			tab.SearchRootPath
		);
		tab.Entries = copy;
		tab.GroupSections = sections;
	}

	private bool ApplyResolvedFolderViewProfileToTab(
		ExplorerTabViewModel tab,
		ExplorerLocation targetLocation,
		bool allowVisualFilter,
		bool allowBranchAutoEnter = false
	) {
		ResolvedFolderViewProfile resolved = FolderViewProfileService.Instance.ResolveProfile(targetLocation);
		tab.LastProfileLocation = targetLocation;
		tab.MatchedFolderViewRuleId = resolved.MatchedRule?.Id;
		tab.MatchedFolderViewRuleTitle = resolved.MatchedRule?.GetDisplayTitle();
		tab.HasAdHocViewTweaks = false;

		tab.ViewMode = resolved.ViewMode;
		tab.ListFontSize = NormalizeEvenFontSize(resolved.ListFontSize);
		tab.ThumbnailCardSize = ThumbnailSizePresetModel.ClampDimension(resolved.ThumbnailCardSize);
		tab.ThumbnailCardHeight = ThumbnailSizePresetModel.ResolveHeight(tab.ThumbnailCardSize, resolved.ThumbnailCardHeight);
		tab.HasExplicitThumbnailSizeOverride = false;
		tab.WaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(resolved.WaterfallBaseSize);
		tab.HasExplicitWaterfallSizeOverride = false;
		tab.WaterfallOrientation = Enum.IsDefined(resolved.WaterfallOrientation) ? resolved.WaterfallOrientation : WaterfallOrientation.Horizontal;
		tab.WaterfallLabelMode = Enum.IsDefined(resolved.WaterfallLabelMode) ? resolved.WaterfallLabelMode : WaterfallLabelMode.HoverOverlay;
		tab.HasExplicitWaterfallOptionsOverride = false;
		tab.ThumbnailStretchMode = Enum.IsDefined(resolved.ThumbnailStretchMode) ? resolved.ThumbnailStretchMode : ThumbnailStretchMode.UniformToFill;
		tab.HasExplicitThumbnailStretchOverride = false;
		tab.SortOptions = resolved.SortOptions;
		tab.GroupOptions = resolved.GroupOptions;

		if (resolved.IsThisPcLocation) {
			tab.ThisPcColumnSnapshots = resolved.Columns.Count > 0
				? FolderViewProfileService.CloneColumnSnapshots(resolved.Columns)
				: DetailsColumnLayout.CreateFactoryThisPcSnapshots();
		} else {
			tab.DirectoryColumnSnapshots = resolved.Columns.Count > 0
				? FolderViewProfileService.CloneColumnSnapshots(resolved.Columns)
				: DetailsColumnLayout.CreateFactoryDirectorySnapshots();
		}
		if (resolved.BranchColumns.Count > 0) {
			tab.BranchColumnSnapshots = FolderViewProfileService.CloneColumnSnapshots(resolved.BranchColumns);
		} else if (tab.BranchColumnSnapshots.Count == 0) {
			tab.BranchColumnSnapshots = DetailsColumnLayout.CreateFactoryBranchSnapshots();
		}

		if (allowVisualFilter) {
			if (!string.IsNullOrWhiteSpace(resolved.VisualFilter)) {
				tab.FilterOrSearchQuery = resolved.VisualFilter;
				tab.PendingSearchInputText = resolved.VisualFilter;
			} else {
				tab.FilterOrSearchQuery = string.Empty;
				tab.PendingSearchInputText = string.Empty;
				tab.FilterOrSearchStatusBadge = string.Empty;
			}
		}

		bool shouldEnterBranch = allowBranchAutoEnter
			&& resolved.EnableBranchView
			&& (targetLocation.Kind == LocationKind.LocalPath || targetLocation.IsArchiveLocation);
		if (shouldEnterBranch) {
			tab.IsBranchViewActive = true;
			tab.BranchRootLocation = targetLocation;
			tab.SearchRootPath = targetLocation.AddressText;
			tab.BranchIncludeFolders = resolved.BranchIncludeFolders;
			tab.BranchIncludeFoldersUserOverride = true;
			tab.BranchMaxDepth = Math.Max(0, resolved.BranchMaxDepth);
			tab.BranchIncludeArchives = resolved.BranchIncludeArchives && targetLocation.Kind == LocationKind.LocalPath;
			tab.RefreshTabVisualIdentity();
		}
		return shouldEnterBranch;
	}

	public void SetGrouping(FileGroupBy groupBy, bool? ascendingOverride = null) {
		if (ActiveTab is null) {
			return;
		}
		CancelInlineRenameRequested?.Invoke();

		FileGroupOptions nextGroup;
		if (groupBy == FileGroupBy.None) {
			nextGroup = FileGroupOptions.None;
		} else if (ascendingOverride is bool explicitAsc) {
			nextGroup = new FileGroupOptions(groupBy, explicitAsc);
		} else if (ActiveTab.GroupOptions.GroupBy == groupBy) {
			nextGroup = new FileGroupOptions(groupBy, !ActiveTab.GroupOptions.Ascending);
		} else {
			nextGroup = FileGroupOptions.CreateDefaultFor(groupBy);
		}

		ActiveTab.GroupOptions = nextGroup;
		ActiveTab.CollapsedGroupKeys.Clear();
		GroupOptions = nextGroup;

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
		ResortAndRegroupActiveTab();
	}

	public void ToggleGroupCollapsed(string? groupKey) {
		if (ActiveTab is null || string.IsNullOrEmpty(groupKey) || ActiveTab.GroupSections.Length == 0) {
			return;
		}

		bool nextCollapsed = ActiveTab.CollapsedGroupKeys.Add(groupKey);
		if (!nextCollapsed) {
			_ = ActiveTab.CollapsedGroupKeys.Remove(groupKey);
		}

		FileEntryGroupSection[] updated = new FileEntryGroupSection[ActiveTab.GroupSections.Length];
		Array.Copy(ActiveTab.GroupSections, updated, updated.Length);
		for (int i = 0; i < updated.Length; i++) {
			if (string.Equals(updated[i].Key, groupKey, StringComparison.Ordinal)) {
				updated[i] = updated[i] with { IsCollapsed = nextCollapsed };
				break;
			}
		}
		ActiveTab.GroupSections = updated;
		CurrentGroupSections = updated;
	}

	public void SetAllGroupsCollapsed(bool collapseAll) {
		if (ActiveTab is null || ActiveTab.GroupSections.Length == 0) {
			return;
		}

		ActiveTab.CollapsedGroupKeys.Clear();
		if (collapseAll) {
			for (int i = 0; i < ActiveTab.GroupSections.Length; i++) {
				_ = ActiveTab.CollapsedGroupKeys.Add(ActiveTab.GroupSections[i].Key);
			}
		}

		FileEntryGroupSection[] updated = new FileEntryGroupSection[ActiveTab.GroupSections.Length];
		for (int i = 0; i < ActiveTab.GroupSections.Length; i++) {
			FileEntryGroupSection sec = ActiveTab.GroupSections[i];
			updated[i] = sec with { IsCollapsed = collapseAll };
		}
		ActiveTab.GroupSections = updated;
		CurrentGroupSections = updated;
	}

	private void ResortAndRegroupActiveTab() {
		if (ActiveTab is null) {
			return;
		}

		FileEntry[] current = ActiveTab.Entries;
		if (current is null || current.Length == 0) {
			ActiveTab.GroupSections = [];
			CurrentGroupSections = [];
			return;
		}

		bool allSelectedFastPath = TryCaptureAllSelectedFastPath(ActiveTab, out string? focusedPath);
		HashSet<string>? selectedPaths = allSelectedFastPath
			? null
			: ActiveTab.SelectionModel.CaptureSelectedPaths(current, out focusedPath);
		FileEntry[] copy = new FileEntry[current.Length];
		Array.Copy(current, copy, current.Length);
		if (!ActiveTab.GroupOptions.IsGrouped && copy.Length > 1) {
			string? treeRoot = ActiveTab.IsBranchViewActive && ActiveTab.SortOptions.Column == FileSortColumn.ParentPath
				? ActiveTab.SearchRootPath
				: null;
			_ = BranchTreeSorter.ParallelSortInPlace(copy, CreateEntryComparer(ActiveTab.SortOptions, treeRoot));
		}

		ApplyGroupingToTabEntries(ActiveTab, copy);
		CurrentEntries = ActiveTab.Entries;
		CurrentGroupSections = ActiveTab.GroupSections;
		if (allSelectedFastPath && ActiveTab.Entries.Length == current.Length) {
			ActiveTab.SelectionModel.RestoreAllSelected(ActiveTab.Entries, focusedPath);
		} else {
			ActiveTab.SelectionModel.RestoreByPaths(ActiveTab.Entries, selectedPaths, focusedPath);
		}
	}

	private CurrentFolderViewSnapshot CaptureCurrentTabViewSnapshot(ExplorerTabViewModel tab) {
		bool isThisPc = tab.CurrentLocation.Kind == LocationKind.ThisPc;
		List<ColumnStateSnapshot> cols;
		List<ColumnStateSnapshot> branchCols;
		if (ReferenceEquals(tab, ActiveTab) && !tab.IsShowingSearchResults) {
			(List<ColumnStateSnapshot> dirCols, List<ColumnStateSnapshot> pcCols) = ColumnLayout.ExportSnapshots();
			cols = isThisPc ? pcCols : dirCols;
			branchCols = ColumnLayout.ExportBranchSnapshots();
		} else {
			cols = isThisPc ? tab.ThisPcColumnSnapshots : tab.DirectoryColumnSnapshots;
			branchCols = tab.BranchColumnSnapshots;
		}

		string visFilter = (!tab.IsShowingSearchResults && !tab.IsRecursiveSearchMode)
			? tab.FilterOrSearchQuery
			: string.Empty;

		return new CurrentFolderViewSnapshot(
			ViewMode: tab.ViewMode,
			ListFontSize: tab.ListFontSize,
			ThumbnailCardSize: tab.ThumbnailCardSize,
			SortOptions: tab.SortOptions,
			GroupOptions: tab.GroupOptions,
			Columns: cols,
			VisualFilter: visFilter,
			ThumbnailCardHeight: tab.ThumbnailCardHeight,
			WaterfallBaseSize: tab.WaterfallBaseSize,
			WaterfallOrientation: tab.WaterfallOrientation,
			WaterfallLabelMode: tab.WaterfallLabelMode,
			ThumbnailStretchMode: tab.ThumbnailStretchMode,
			IsBranchViewActive: tab.IsBranchViewActive,
			BranchIncludeFolders: tab.BranchIncludeFolders,
			BranchMaxDepth: tab.BranchMaxDepth,
			BranchIncludeArchives: tab.BranchIncludeArchives,
			BranchColumns: branchCols
		);
	}

	private void TryAutoSaveActiveTabRule() {
		if (ActiveTab is null || string.IsNullOrEmpty(ActiveTab.MatchedFolderViewRuleId)) {
			return;
		}
		CurrentFolderViewSnapshot snap = CaptureCurrentTabViewSnapshot(ActiveTab);
		_ = FolderViewProfileService.Instance.TryAutoSaveMatchedRule(ActiveTab.MatchedFolderViewRuleId, in snap);
	}

	public void SaveCurrentViewAsFolderRule() {
		if (ActiveTab is null) {
			return;
		}
		if (ActiveTab.CurrentLocation.Kind == LocationKind.ThisPc) {
			SaveCurrentViewAsGlobalDefault();
			return;
		}

		CurrentFolderViewSnapshot snap = CaptureCurrentTabViewSnapshot(ActiveTab);
		FolderViewRuleModel saved = FolderViewProfileService.Instance.SaveOrUpdateRuleForLocation(
			ActiveTab.CurrentLocation,
			in snap
		);
		ActiveTab.MatchedFolderViewRuleId = saved.Id;
		ActiveTab.MatchedFolderViewRuleTitle = saved.GetDisplayTitle();
		ActiveTab.HasAdHocViewTweaks = false;
		RaiseFolderViewRuleStatusChanged();
		StatusMetricsText = $"已保存当前文件夹视图规则：{saved.Pattern} ({saved.GetAppliedSummary()})";
	}

	public void PromptEditCurrentFolderViewRule() {
		if (ActiveTab is null) {
			return;
		}
		if (ActiveTab.CurrentLocation.Kind == LocationKind.ThisPc) {
			ShowSettingsAtCategory(SettingsCategoryKeys.FolderViews);
			return;
		}

		AppSettingsModel settings = AppSettingsService.Instance.Model;
		FolderViewRuleModel? existing = null;
		if (!string.IsNullOrEmpty(ActiveTab.MatchedFolderViewRuleId)) {
			foreach (FolderViewRuleModel r in settings.FolderViewRules) {
				if (string.Equals(r.Id, ActiveTab.MatchedFolderViewRuleId, StringComparison.Ordinal)) {
					existing = r.Clone();
					break;
				}
			}
		}

		CurrentFolderViewSnapshot snap = CaptureCurrentTabViewSnapshot(ActiveTab);
		existing ??= new FolderViewRuleModel {
			Id = Guid.NewGuid().ToString("N"),
			IsEnabled = true,
			Name = ActiveTab.CurrentLocation.DisplayName,
			Pattern = FolderViewProfileService.GetCanonicalPatternForLocation(ActiveTab.CurrentLocation),
			IncludeSubfolders = false,
			AutoSaveChanges = true,
			ApplyViewModeAndSize = true,
			ViewMode = snap.ViewMode,
			ListFontSize = snap.ListFontSize,
			ThumbnailCardSize = snap.ThumbnailCardSize,
			ThumbnailCardHeight = ThumbnailSizePresetModel.ResolveHeight(snap.ThumbnailCardSize, snap.ThumbnailCardHeight),
			WaterfallBaseSize = WaterfallViewLimits.ClampBaseSize(snap.WaterfallBaseSize),
			WaterfallOrientation = snap.WaterfallOrientation,
			WaterfallLabelMode = snap.WaterfallLabelMode,
			ThumbnailStretchMode = snap.ThumbnailStretchMode,
			ApplySortAndGroup = true,
			SortColumn = snap.SortOptions.Column,
			SortAscending = snap.SortOptions.Ascending,
			GroupBy = snap.GroupOptions.GroupBy,
			GroupAscending = snap.GroupOptions.Ascending,
			ApplyColumnLayout = snap.ViewMode == ExplorerViewMode.Details,
			Columns = FolderViewProfileService.CloneColumnSnapshots(snap.Columns),
			BranchColumns = FolderViewProfileService.CloneColumnSnapshots(snap.BranchColumns),
			ApplyVisualFilter = !string.IsNullOrWhiteSpace(snap.VisualFilter),
			VisualFilter = snap.VisualFilter,
			ApplyBranchView = snap.IsBranchViewActive,
			EnableBranchView = snap.IsBranchViewActive,
			BranchIncludeFolders = snap.BranchIncludeFolders,
			BranchMaxDepth = snap.BranchMaxDepth,
			BranchIncludeArchives = snap.BranchIncludeArchives,
		};

		FolderViewRuleDialogParameter param = new(
			EditKind: FolderViewEditKind.CustomRule,
			ExistingRule: existing,
			LiveWindowColumns: snap.Columns
		);

		if (!FolderViewRuleDialog.ShowOKCancel(this, param) || param.ResultRule is null) {
			return;
		}

		FolderViewRuleModel updated = param.ResultRule;
		int replaceIdx = -1;
		for (int i = 0; i < settings.FolderViewRules.Count; i++) {
			if (string.Equals(settings.FolderViewRules[i].Id, updated.Id, StringComparison.Ordinal)) {
				replaceIdx = i;
				break;
			}
		}

		if (replaceIdx >= 0) {
			settings.FolderViewRules[replaceIdx] = updated;
		} else {
			settings.FolderViewRules.Insert(0, updated);
		}
		settings.EnableFolderViewRules = true;

		AppSettingsService.Instance.SaveAndNotify();
		RaiseUiSpacingPropertiesChanged();
		ReapplyFolderViewProfilesAcrossOpenTabs(preserveAdHocTweaks: true);
		SyncFolderThumbnailPreGeneration(forceAll: false);
		StatusMetricsText = $"已更新文件夹视图规则：{updated.Pattern}";
	}

	private FolderViewRuleModel? FindMatchedFolderViewRule() {
		string? ruleId = ActiveTab?.MatchedFolderViewRuleId;
		if (string.IsNullOrEmpty(ruleId)) {
			return null;
		}
		List<FolderViewRuleModel> rules = AppSettingsService.Instance.Model.FolderViewRules;
		for (int i = 0; i < rules.Count; i++) {
			FolderViewRuleModel r = rules[i];
			if (r is not null && string.Equals(r.Id, ruleId, StringComparison.Ordinal)) {
				return r;
			}
		}
		return null;
	}

	public void ToggleMatchedRuleIncludeSubfolders() {
		FolderViewRuleModel? rule = FindMatchedFolderViewRule();
		if (rule is null) {
			return;
		}
		rule.IncludeSubfolders = !rule.IncludeSubfolders;
		AppSettingsService.Instance.SaveAndNotify();
		RaiseFolderViewRuleStatusChanged();
		StatusMetricsText = rule.IncludeSubfolders
			? $"规则“{rule.GetDisplayTitle()}”已启用包含子文件夹"
			: $"规则“{rule.GetDisplayTitle()}”已关闭包含子文件夹";
	}

	public void ToggleMatchedRuleAutoSaveChanges() {
		FolderViewRuleModel? rule = FindMatchedFolderViewRule();
		if (rule is null) {
			return;
		}
		rule.AutoSaveChanges = !rule.AutoSaveChanges;
		AppSettingsService.Instance.SaveAndNotify();
		RaiseFolderViewRuleStatusChanged();
		StatusMetricsText = rule.AutoSaveChanges
			? $"规则“{rule.GetDisplayTitle()}”已启用自动记住本目录调整"
			: $"规则“{rule.GetDisplayTitle()}”已暂停自动记住本目录调整";
	}

	private static bool AreDefaultViewsEqual(DefaultFolderViewModel a, DefaultFolderViewModel b) =>
		a.ViewMode == b.ViewMode
		&& a.ListFontSize == b.ListFontSize
		&& a.ThumbnailCardSize == b.ThumbnailCardSize
		&& a.ThumbnailCardHeight == b.ThumbnailCardHeight
		&& a.WaterfallBaseSize == b.WaterfallBaseSize
		&& a.WaterfallOrientation == b.WaterfallOrientation
		&& a.WaterfallLabelMode == b.WaterfallLabelMode
		&& a.ThumbnailStretchMode == b.ThumbnailStretchMode
		&& a.SortColumn == b.SortColumn
		&& a.SortAscending == b.SortAscending
		&& a.GroupBy == b.GroupBy
		&& a.GroupAscending == b.GroupAscending
		&& AreColumnSnapshotListsEqual(a.Columns, b.Columns);

	private static bool AreFolderViewRuleListsEqual(
		IReadOnlyList<FolderViewRuleModel> a,
		IReadOnlyList<FolderViewRuleModel> b
	) {
		if (a.Count != b.Count) {
			return false;
		}
		for (int i = 0; i < a.Count; i++) {
			FolderViewRuleModel x = a[i];
			FolderViewRuleModel y = b[i];
			if (x is null || y is null) {
				if (!ReferenceEquals(x, y)) {
					return false;
				}
				continue;
			}
			if (!string.Equals(x.Id, y.Id, StringComparison.Ordinal)
				|| x.IsEnabled != y.IsEnabled
				|| !string.Equals(x.Name, y.Name, StringComparison.Ordinal)
				|| !string.Equals(x.Pattern, y.Pattern, StringComparison.Ordinal)
				|| x.MatchCase != y.MatchCase
				|| x.IncludeSubfolders != y.IncludeSubfolders
				|| x.AutoSaveChanges != y.AutoSaveChanges
				|| x.ApplyViewModeAndSize != y.ApplyViewModeAndSize
				|| x.ViewMode != y.ViewMode
				|| x.ThumbnailCardSize != y.ThumbnailCardSize
				|| x.ThumbnailCardHeight != y.ThumbnailCardHeight
				|| x.WaterfallBaseSize != y.WaterfallBaseSize
				|| x.WaterfallOrientation != y.WaterfallOrientation
				|| x.WaterfallLabelMode != y.WaterfallLabelMode
				|| x.ThumbnailStretchMode != y.ThumbnailStretchMode
				|| x.ListFontSize != y.ListFontSize
				|| x.ApplySortAndGroup != y.ApplySortAndGroup
				|| x.SortColumn != y.SortColumn
				|| x.SortAscending != y.SortAscending
				|| x.GroupBy != y.GroupBy
				|| x.GroupAscending != y.GroupAscending
				|| x.ApplyColumnLayout != y.ApplyColumnLayout
				|| x.ApplyVisualFilter != y.ApplyVisualFilter
				|| !string.Equals(x.VisualFilter, y.VisualFilter, StringComparison.Ordinal)
				|| x.ApplyBranchView != y.ApplyBranchView
				|| x.EnableBranchView != y.EnableBranchView
				|| x.BranchIncludeFolders != y.BranchIncludeFolders
				|| x.BranchMaxDepth != y.BranchMaxDepth
				|| x.BranchIncludeArchives != y.BranchIncludeArchives
				|| !AreColumnSnapshotListsEqual(x.Columns, y.Columns)
				|| !AreColumnSnapshotListsEqual(x.BranchColumns, y.BranchColumns)) {
				return false;
			}
		}
		return true;
	}

	private static bool AreColumnSnapshotListsEqual(
		IReadOnlyList<ColumnStateSnapshot> a,
		IReadOnlyList<ColumnStateSnapshot> b
	) {
		if (a.Count != b.Count) {
			return false;
		}
		for (int i = 0; i < a.Count; i++) {
			ColumnStateSnapshot x = a[i];
			ColumnStateSnapshot y = b[i];
			if (x.Kind != y.Kind
				|| Math.Abs(x.Width - y.Width) > 0.5
				|| x.IsVisible != y.IsVisible) {
				return false;
			}
		}
		return true;
	}

	public void SaveCurrentViewAsGlobalDefault() {
		if (ActiveTab is null) {
			return;
		}

		bool isThisPc = ActiveTab.CurrentLocation.Kind == LocationKind.ThisPc;
		CurrentFolderViewSnapshot snap = CaptureCurrentTabViewSnapshot(ActiveTab);
		FolderViewProfileService.Instance.SaveAsGlobalDefault(isThisPc, in snap);

		// 将当前视图同步应用至未命中专属规则的其他同类型标签页
		ReapplyFolderViewProfilesAcrossOpenTabs(preserveActiveIfMatchedRule: true);
		StatusMetricsText = isThisPc
			? "已将当前布局与分组保存为“此电脑”默认视图"
			: "已将当前布局、列宽与分组保存为全局默认文件夹视图";
	}

	public void RevertCurrentFolderViewToProfile() {
		if (ActiveTab is null) {
			return;
		}

		bool wasBranch = ActiveTab.IsBranchViewActive;
		if (wasBranch) {
			ActiveTab.CancelAllBranchWork();
			ActiveTab.IsBranchViewActive = false;
			ActiveTab.IsBranchScanning = false;
			ActiveTab.IsBranchProcessing = false;
			lock (ActiveTab.BranchSyncLock) {
				ActiveTab.BranchRawBuffer.Clear();
			}
			ActiveTab.BranchRootLocation = null;
			ActiveTab.SearchRootPath = null;
			ActiveTab.PreBranchSortOptions = null;
			ActiveTab.PreBranchGroupOptions = null;
			ActiveTab.PreBranchViewMode = null;
		}

		HashSet<string> keepSel = ActiveTab.SelectionModel.CaptureSelectedPaths(ActiveTab.Entries, out string? keepFocus);
		bool shouldEnterBranch = ApplyResolvedFolderViewProfileToTab(ActiveTab, ActiveTab.CurrentLocation, allowVisualFilter: true, allowBranchAutoEnter: true);
		ActiveTab.RefreshTabVisualIdentity();
		if (shouldEnterBranch) {
			SyncActiveTabStateToWorkspace(ActiveTab, syncTree: false);
			SaveTabsAndColumnsToSession();
			_ = RunBranchScanAsync(ActiveTab);
			StatusMetricsText = "已还原为当前目录关联的视图配置";
			return;
		}
		if (wasBranch) {
			SyncActiveTabStateToWorkspace(ActiveTab, syncTree: false);
			SaveTabsAndColumnsToSession();
			_ = RefreshActiveTabAsync();
			StatusMetricsText = "已还原为当前目录关联的视图配置";
			return;
		}

		FileEntry[] visible = ComputeLocalVisibleEntries(ActiveTab, out int hiddenNoiseCount);
		if (!string.IsNullOrWhiteSpace(ActiveTab.FilterOrSearchQuery)) {
			ActiveTab.FilterOrSearchStatusBadge = $"过滤: {visible.Length:N0} / {Math.Max(0, ActiveTab.UnfilteredEntries.Length - hiddenNoiseCount):N0} 项";
		} else {
			ActiveTab.FilterOrSearchStatusBadge = string.Empty;
		}
		if (!ActiveTab.GroupOptions.IsGrouped && visible.Length > 1) {
			_ = BranchTreeSorter.ParallelSortInPlace(visible, CreateEntryComparer(ActiveTab.SortOptions));
		}
		ApplyGroupingToTabEntries(ActiveTab, visible);
		ActiveTab.SelectionModel.RestoreByPaths(ActiveTab.Entries, keepSel, keepFocus);
		SyncActiveTabStateToWorkspace(ActiveTab, syncTree: false);
		SaveTabsAndColumnsToSession();
		StatusMetricsText = "已还原为当前目录关联的视图配置";
	}

	public void RemoveCurrentMatchedFolderRule() {
		if (ActiveTab is null || string.IsNullOrEmpty(ActiveTab.MatchedFolderViewRuleId)) {
			return;
		}

		string removedTitle = ActiveTab.MatchedFolderViewRuleTitle ?? ActiveTab.MatchedFolderViewRuleId;
		if (FolderViewProfileService.Instance.TryRemoveRuleById(
			ActiveTab.MatchedFolderViewRuleId,
			out FolderViewRuleModel? removedRule,
			out int removedIndex
		)) {
			ReapplyFolderViewProfilesAcrossOpenTabs(preserveAdHocTweaks: true);
			StatusMetricsText = $"已移除视图规则“{removedTitle}”";
			if (removedRule is not null) {
				FolderViewRuleModel capturedRule = removedRule;
				int capturedIndex = removedIndex;
				PublishUndoToast(
					$"已移除视图规则“{removedTitle}”",
					IconNameEnum.Bookmark_Regular,
					() => {
						FolderViewProfileService.Instance.InsertRuleAt(capturedRule, capturedIndex);
						ReapplyFolderViewProfilesAcrossOpenTabs(preserveAdHocTweaks: true);
						StatusMetricsText = $"已恢复视图规则“{removedTitle}”";
						return Task.CompletedTask;
					}
				);
			}
		}
	}

	public void ToggleFolderViewRulesMasterSwitch() {
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		settings.EnableFolderViewRules = !settings.EnableFolderViewRules;
		AppSettingsService.Instance.SaveAndNotify();
		RaiseUiSpacingPropertiesChanged();
		ReapplyFolderViewProfilesAcrossOpenTabs(preserveAdHocTweaks: true);
		SyncFolderThumbnailPreGeneration(forceAll: false);
		StatusMetricsText = settings.EnableFolderViewRules
			? "已启用文件夹视图规则自动匹配"
			: "已暂停文件夹专属视图规则";
	}

	private void ReapplyFolderViewProfilesAcrossOpenTabs(
		bool preserveActiveIfMatchedRule = false,
		bool preserveAdHocTweaks = false
	) {
		foreach (ExplorerTabViewModel tab in Tabs) {
			if (tab.IsShowingSearchResults) {
				continue;
			}
			if (preserveActiveIfMatchedRule && ReferenceEquals(tab, ActiveTab) && !string.IsNullOrEmpty(tab.MatchedFolderViewRuleId)) {
				continue;
			}
			if (preserveAdHocTweaks && tab.HasAdHocViewTweaks && string.IsNullOrEmpty(tab.MatchedFolderViewRuleId)) {
				continue;
			}
			if (tab.IsBranchViewActive) {
				ResolvedFolderViewProfile resolvedBranch = FolderViewProfileService.Instance.ResolveProfile(tab.CurrentLocation);
				if (!resolvedBranch.EnableBranchView) {
					tab.CancelAllBranchWork();
					tab.IsBranchViewActive = false;
					tab.IsBranchScanning = false;
					tab.IsBranchProcessing = false;
					lock (tab.BranchSyncLock) {
						tab.BranchRawBuffer.Clear();
					}
					tab.BranchRootLocation = null;
					tab.SearchRootPath = null;
					tab.PreBranchSortOptions = null;
					tab.PreBranchGroupOptions = null;
					tab.PreBranchViewMode = null;
					_ = ApplyResolvedFolderViewProfileToTab(tab, tab.CurrentLocation, allowVisualFilter: false, allowBranchAutoEnter: false);
					tab.RefreshTabVisualIdentity();
					if (ReferenceEquals(tab, ActiveTab)) {
						_ = NavigateTabAsync(tab, tab.CurrentLocation, recordHistory: false, syncTree: false, isInPlaceRefresh: true);
					} else {
						tab.HasLoadedOnce = false;
					}
					continue;
				}
				int prevDepth = tab.BranchMaxDepth;
				bool prevArch = tab.BranchIncludeArchives;
				_ = ApplyResolvedFolderViewProfileToTab(tab, tab.CurrentLocation, allowVisualFilter: false, allowBranchAutoEnter: true);
				if (ReferenceEquals(tab, ActiveTab)) {
					if (tab.BranchMaxDepth != prevDepth || tab.BranchIncludeArchives != prevArch || (!tab.IsBranchScanning && tab.BranchRawBuffer.Count == 0)) {
						_ = RunBranchScanAsync(tab);
					} else {
						_ = ScheduleBranchViewRecomputeAsync(tab, resetScroll: false, preserveSelection: true, isFinalSnapshot: !tab.IsBranchScanning);
					}
				}
				continue;
			}
			bool shouldEnterBranch = ApplyResolvedFolderViewProfileToTab(tab, tab.CurrentLocation, allowVisualFilter: false, allowBranchAutoEnter: ReferenceEquals(tab, ActiveTab));
			if (shouldEnterBranch) {
				_ = RunBranchScanAsync(tab);
				continue;
			}
			if (tab.HasLoadedOnce && tab.UnfilteredEntries.Length > 0) {
				HashSet<string> keepSel = tab.SelectionModel.CaptureSelectedPaths(tab.Entries, out string? keepFocus);
				FileEntry[] visible = ComputeLocalVisibleEntries(tab, out _);
				if (!tab.GroupOptions.IsGrouped && visible.Length > 1) {
					_ = BranchTreeSorter.ParallelSortInPlace(visible, CreateEntryComparer(tab.SortOptions));
				}
				ApplyGroupingToTabEntries(tab, visible);
				tab.SelectionModel.RestoreByPaths(tab.Entries, keepSel, keepFocus);
			}
		}

		if (ActiveTab is not null) {
			SyncActiveTabStateToWorkspace(ActiveTab, syncTree: false);
		}
		SaveTabsAndColumnsToSession();
	}

	private void RaiseFolderViewRuleStatusChanged() {
		RaisePropertyChanged(nameof(HasMatchedFolderViewRule));
		RaisePropertyChanged(nameof(MatchedRuleIncludeSubfolders));
		RaisePropertyChanged(nameof(MatchedRuleAutoSaveChanges));
		RaisePropertyChanged(nameof(CanRevertOrRemoveFolderView));
		RaisePropertyChanged(nameof(ActiveFolderViewRuleStatusText));
		RaisePropertyChanged(nameof(ViewModeToggleTooltip));
	}

	/// <summary>
	/// 压缩当前选中文件/文件夹为 .zip（带重名校验、压缩级别选择、分块进度与随时取消）。
	/// </summary>
	public async Task PromptAndCompressSelectionToZipAsync() {
		ExplorerTabViewModel? tab = ActiveTab;
		if (tab is null || tab.CurrentLocation.Kind != LocationKind.LocalPath) {
			return;
		}

		List<FileEntry> selected = tab.SelectionModel.GetSelectedEntries(tab.Entries);
		if (selected.Count == 0) {
			return;
		}

		List<string> paths = new(selected.Count);
		foreach (FileEntry item in selected) {
			if (!string.IsNullOrWhiteSpace(item.FullPath)) {
				paths.Add(item.FullPath);
			}
		}
		if (paths.Count == 0) {
			return;
		}

		string destDir = tab.CurrentLocation.Path;
		string suggestedName = ZipCompressionService.SuggestDefaultZipFileName(paths, destDir);
		ZipCompressDialogParameter param = new(paths, destDir, suggestedName);

		// 等待右键 ContextMenu 完整关闭并归还主窗焦点后再弹模态窗，避免弹窗被菜单收尾抢走激活态
		await Task.Yield();

		_ = ZipCompressDialog.ShowDialog(this, param);
		if (param.Result is not { IsSuccess: true } res) {
			if (param.Result is { IsCancelled: true }) {
				StatusSummaryText = "已取消压缩";
			}
			return;
		}

		if (ActiveTab is not null && !string.IsNullOrEmpty(res.OutputZipPath)) {
			await NavigateTabAsync(
				ActiveTab,
				ActiveTab.CurrentLocation,
				recordHistory: false,
				selectChildFullPath: res.OutputZipPath,
				syncTree: false,
				isInPlaceRefresh: true
			);
		} else {
			await RefreshActiveTabAsync();
		}

		string zipName = Path.GetFileName(res.OutputZipPath);
		string ratioPart = res.SourceTotalBytes > 0
			? $"，压缩率 {Math.Clamp((double)res.OutputZipBytes / res.SourceTotalBytes * 100.0, 0.0, 999.9):F0}%"
			: string.Empty;
		StatusSummaryText = $"已创建 {zipName} ({FileFormatHelper.FormatSize(res.OutputZipBytes)}{ratioPart})";
	}

	/// <summary>
	/// 响应 Win32 WM_DEVICECHANGE（U 盘 / 移动硬盘 / ISO 镜像热插拔）：
	/// 刷新左侧目录树与「此电脑」标签，并将停留在已拔出盘符上的标签安全退回「此电脑」。
	/// </summary>
	public async Task HandleSystemDeviceVolumesChangedAsync(bool isRemoval) {
		if (isDisposed) {
			return;
		}

		HashSet<string> activeDriveRoots = await Task.Run(static () => {
			HashSet<string> roots = new(StringComparer.OrdinalIgnoreCase);
			try {
				foreach (DriveInfo d in DriveInfo.GetDrives()) {
					if (!string.IsNullOrWhiteSpace(d.Name)) {
						_ = roots.Add(d.Name);
					}
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
			return roots;
		});

		if (isDisposed) {
			return;
		}

		try {
			await sharedTreeController.RefreshDrivesAndExpandedAsync();
			if (AppSettingsService.Instance.Model.IndependentTreePerTab
				&& ActiveTab is not null
				&& !ReferenceEquals(ActiveTab.TreeController, sharedTreeController)) {
				await ActiveTab.TreeController.RefreshDrivesAndExpandedAsync();
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		List<ExplorerTabViewModel> tabSnapshot = [.. Tabs];
		foreach (ExplorerTabViewModel tab in tabSnapshot) {
			if (isDisposed) {
				return;
			}
			if (tab.CurrentLocation.Kind == LocationKind.ThisPc && !tab.IsShowingSearchResults) {
				_ = NavigateTabAsync(tab, ExplorerLocation.ThisPc, recordHistory: false, syncTree: false, isInPlaceRefresh: true);
				continue;
			}

			if (isRemoval
				&& activeDriveRoots.Count > 0
				&& ShouldFallbackEjectedLocation(tab.CurrentLocation, activeDriveRoots, out string? ejectedRoot)) {
				bool isActive = ReferenceEquals(tab, ActiveTab);
				_ = NavigateTabAsync(tab, ExplorerLocation.ThisPc, recordHistory: false, syncTree: isActive);
				if (isActive && !string.IsNullOrEmpty(ejectedRoot)) {
					StatusSummaryText = $"驱动器 {ejectedRoot} 已移除，已返回此电脑";
				}
			}
		}
	}

	internal static bool ShouldFallbackEjectedLocation(
		ExplorerLocation location,
		IReadOnlySet<string> activeDriveRoots,
		out string? ejectedRoot
	) {
		ejectedRoot = null;
		string? localPath = location.Kind switch {
			LocationKind.LocalPath => location.Path,
			LocationKind.Custom when string.Equals(location.Scheme, ExplorerLocation.SchemeArchive, StringComparison.OrdinalIgnoreCase) => location.Path,
			_ => null,
		};

		if (string.IsNullOrWhiteSpace(localPath) || localPath.StartsWith(@"\\", StringComparison.Ordinal)) {
			return false;
		}

		string? root = Path.GetPathRoot(localPath);
		if (string.IsNullOrWhiteSpace(root) || root.Length < 2 || root[1] != ':') {
			return false;
		}

		string normalizedRoot = root.EndsWith('\\') ? root : root + "\\";
		if (!activeDriveRoots.Contains(normalizedRoot)) {
			ejectedRoot = normalizedRoot;
			return true;
		}
		return false;
	}

	private bool isReconnectingNetworkDrives;

	public async Task ShowMapNetworkDriveDialogAsync() {
		await Task.Yield();
		nint hwnd = QueryOwnerHwnd?.Invoke() ?? 0;
		SystemToolActionResult res = SystemToolsService.Instance.ShowMapNetworkDriveDialog(hwnd);
		if (res.WasCancelled) {
			return;
		}

		StatusSummaryText = res.StatusMessage;
		if (res.IsSuccess) {
			await HandleSystemDeviceVolumesChangedAsync(isRemoval: false);
		} else if (!string.IsNullOrEmpty(res.ErrorMessage)) {
			MessageBoxService.ShowError(res.ErrorMessage);
		}
	}

	public async Task ShowDisconnectNetworkDriveDialogAsync() {
		await Task.Yield();
		nint hwnd = QueryOwnerHwnd?.Invoke() ?? 0;
		SystemToolActionResult res = SystemToolsService.Instance.ShowDisconnectNetworkDriveDialog(hwnd);
		if (res.WasCancelled) {
			return;
		}

		StatusSummaryText = res.StatusMessage;
		if (res.IsSuccess) {
			await HandleSystemDeviceVolumesChangedAsync(isRemoval: true);
		} else if (!string.IsNullOrEmpty(res.ErrorMessage)) {
			MessageBoxService.ShowError(res.ErrorMessage);
		}
	}

	public async Task DisconnectSpecificNetworkDriveAsync(string drivePath) {
		if (!SystemToolsService.TryNormalizeDriveLetterName(drivePath, out string driveName)) {
			return;
		}

		await Task.Yield();
		if (!MessageBoxService.ShowYesNoWarning($"确定要断开网络驱动器 {driveName} 吗？")) {
			return;
		}

		SystemToolActionResult res = await SystemToolsService.Instance.DisconnectNetworkDriveAsync(driveName, force: false);
		if (!res.IsSuccess && res.Win32ErrorCode is SystemToolsService.ErrorOpenFiles or SystemToolsService.ErrorDeviceInUse) {
			if (MessageBoxService.ShowYesNoWarning($"网络驱动器 {driveName} 中仍有打开的文件或占用句柄。\n\n是否强制断开连接？")) {
				res = await SystemToolsService.Instance.DisconnectNetworkDriveAsync(driveName, force: true);
			} else {
				return;
			}
		}

		StatusSummaryText = res.StatusMessage;
		if (res.IsSuccess) {
			await HandleSystemDeviceVolumesChangedAsync(isRemoval: true);
		} else if (!string.IsNullOrEmpty(res.ErrorMessage)) {
			MessageBoxService.ShowError(res.ErrorMessage);
		}
	}

	public async Task ReconnectAllNetworkDrivesAsync() {
		if (isReconnectingNetworkDrives) {
			return;
		}

		isReconnectingNetworkDrives = true;
		StatusSummaryText = "正在重新连接网络驱动器...";
		try {
			NetworkDriveReconnectSummary summary = await SystemToolsService.Instance.ReconnectAllNetworkDrivesAsync();
			if (summary.TotalPersistent > 0) {
				await HandleSystemDeviceVolumesChangedAsync(isRemoval: false);
			}
			StatusSummaryText = SystemToolsService.FormatReconnectSummaryMessage(summary);
		} finally {
			isReconnectingNetworkDrives = false;
		}
	}

	public void OpenWindowsSettings() => ExecuteSystemToolLauncher(SystemToolsService.Instance.OpenWindowsSettings);

	public void OpenControlPanel() => ExecuteSystemToolLauncher(SystemToolsService.Instance.OpenControlPanel);

	public void OpenWindowsToolsNative() => ExecuteSystemToolLauncher(SystemToolsService.Instance.OpenWindowsToolsNative);

	public void OpenAllControlPanelTasks() => ExecuteSystemToolLauncher(SystemToolsService.Instance.OpenAllControlPanelTasks);

	public void OpenDiskManagement() => ExecuteSystemToolLauncher(SystemToolsService.Instance.OpenDiskManagement);

	public void OpenNetworkNeighborhood() => ExecuteSystemToolLauncher(SystemToolsService.Instance.OpenNetworkNeighborhood);

	private void ExecuteSystemToolLauncher(Func<SystemToolActionResult> launcher) {
		SystemToolActionResult res = launcher();
		StatusSummaryText = res.StatusMessage;
		if (!res.IsSuccess && !string.IsNullOrEmpty(res.ErrorMessage)) {
			MessageBoxService.ShowError(res.ErrorMessage);
		}
	}

	#endregion
}
