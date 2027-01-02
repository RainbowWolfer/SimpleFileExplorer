using DevExpress.Mvvm;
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

internal partial class MainWindowViewModel : WindowViewModelBase, IDisposable {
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

	internal Func<string, bool>? ExternalFileLauncherOverride { get; set; }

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
			return string.IsNullOrEmpty(keys) ? AppStrings.Shortcut_Title_NavLocateInTree : LocalizationManager.FormatText(AppStrings.MainVm_Tooltip_WithShortcutFormat, AppStrings.Shortcut_Title_NavLocateInTree, keys);
		}
	}

	public string RecentLocationsTooltip {
		get {
			string keys = KeyboardShortcutService.Instance.GetCombinedDisplayText(ShortcutActionIds.NavRecentLocations);
			return string.IsNullOrEmpty(keys) ? AppStrings.Shortcut_Title_NavRecentLocations : LocalizationManager.FormatText(AppStrings.MainVm_Tooltip_WithShortcutFormat, AppStrings.Shortcut_Title_NavRecentLocations, keys);
		}
	}

	public event Action? RecentLocationsPopupRequested;

	public event Action<Controls.UndoToastNotification>? UndoToastRequested;

	private void PublishUndoToast(
		string message,
		IconNameEnum icon,
		Func<Task>? undoAsync,
		string? undoButtonText = null,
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
		if (!MessageBoxService.ShowYesNoWarning(LocalizationManager.FormatText(AppStrings.MainVm_Confirm_ClearRecentDirsFormat, count.ToString("N0")))) {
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
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Status_ClearedRecentDirsFormat, snapshot.Count);
		PublishUndoToast(
			LocalizationManager.FormatText(AppStrings.MainVm_Status_ClearedRecentDirsFormat, snapshot.Count),
			IconNameEnum.History_Regular,
			() => {
				RecentVisitedLocationsService.Instance.RestoreSnapshot(snapshot);
				StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Status_RestoredRecentDirsFormat, snapshot.Count);
				return Task.CompletedTask;
			}
		);
	}

	public void PruneMissingRecentVisitedLocationsWithUndo() {
		int removed = RecentVisitedLocationsService.Instance.PruneMissingDirectories(out List<RecentVisitedLocationEntry> removedItems);
		if (removed <= 0) {
			StatusMetricsText = AppStrings.MainVm_Status_AllRecentDirsValid;
			return;
		}

		StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Status_CleanedInvalidDirsFormat, removed);
		PublishUndoToast(
			LocalizationManager.FormatText(AppStrings.MainVm_Status_CleanedInvalidDirsFormat, removed),
			IconNameEnum.History_Regular,
			() => {
				RecentVisitedLocationsService.Instance.RestoreSnapshot(removedItems);
				StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Status_RestoredInvalidDirsFormat, removed);
				return Task.CompletedTask;
			}
		);
	}

	public void PruneMissingRecentOpenedFilesWithUndo() {
		int removed = RecentOpenedFilesService.Instance.PruneMissingFiles(out List<RecentOpenedFileEntry> removedItems);
		if (removed <= 0) {
			StatusMetricsText = AppStrings.MainVm_Status_AllRecentFilesValid;
			return;
		}

		StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Status_CleanedInvalidFilesFormat, removed);
		PublishUndoToast(
			LocalizationManager.FormatText(AppStrings.MainVm_Status_CleanedInvalidFilesFormat, removed),
			IconNameEnum.History_Regular,
			() => {
				RecentOpenedFilesService.Instance.RestoreSnapshot(removedItems);
				StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Status_RestoredInvalidFilesFormat, removed);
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
		if (!MessageBoxService.ShowYesNoWarning(LocalizationManager.FormatText(AppStrings.MainVm_Confirm_ClearRecentFilesFormat, count.ToString("N0")))) {
			return;
		}

		IReadOnlyList<RecentOpenedFileEntry> snapshot = RecentOpenedFilesService.Instance.GetSnapshot();
		if (snapshot.Count == 0) {
			return;
		}

		RecentOpenedFilesService.Instance.ClearAll();
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Status_ClearedRecentFilesFormat, snapshot.Count);
		PublishUndoToast(
			LocalizationManager.FormatText(AppStrings.MainVm_Status_ClearedRecentFilesFormat, snapshot.Count),
			IconNameEnum.History_Regular,
			() => {
				RecentOpenedFilesService.Instance.RestoreSnapshot(snapshot);
				StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Status_RestoredRecentFilesFormat, snapshot.Count);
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
		get;
		private set {
			if (SetProperty(ref field, value, nameof(CurrentViewMode))) {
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

	public Visibility DetailsViewVisibility => ActiveTab is not null && ActiveTab.IsGitWorkbenchTab != true && ActiveTab.IsPluginWorkbenchTab != true && CurrentViewMode == ExplorerViewMode.Details ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ThumbnailsViewVisibility => ActiveTab is not null && ActiveTab.IsGitWorkbenchTab != true && ActiveTab.IsPluginWorkbenchTab != true && CurrentViewMode == ExplorerViewMode.Thumbnails ? Visibility.Visible : Visibility.Collapsed;

	public Visibility WaterfallViewVisibility => ActiveTab is not null && ActiveTab.IsGitWorkbenchTab != true && ActiveTab.IsPluginWorkbenchTab != true && CurrentViewMode == ExplorerViewMode.Waterfall ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ThisPcViewVisibility => ActiveTab is not null && ActiveTab.IsGitWorkbenchTab != true && ActiveTab.IsPluginWorkbenchTab != true && IsThisPcSpecialView ? Visibility.Visible : Visibility.Collapsed;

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

	public IconNameEnum FolderViewRulesButtonIcon =>
		HasMatchedFolderViewRule ? IconNameEnum.Bookmark_Filled : IconNameEnum.Bookmark_Regular;

	public string FolderViewRulesButtonTooltip {
		get {
			if (CurrentLocation.Kind == LocationKind.ThisPc) {
				return AppStrings.MainVm_Rule_ThisPc;
			}
			string? title = ActiveTab?.MatchedFolderViewRuleTitle;
			return HasMatchedFolderViewRule && !string.IsNullOrWhiteSpace(title)
				? LocalizationManager.FormatText(AppStrings.MainVm_Rule_NamedFormat, title)
				: AppStrings.FolderRuleMenu_Title;
		}
	}

	public FolderRuleMatchScope MatchedRuleMatchScope =>
		FindMatchedFolderViewRule()?.MatchScope ?? FolderRuleMatchScope.ThisFolderOnly;

	public bool IsMatchedRuleScopeEditable =>
		FindMatchedFolderViewRule() is { } matched && !FolderViewProfileService.IsWildcardOrRegexPattern(matched.Pattern);

	public bool MatchedRuleAutoSaveChanges => FindMatchedFolderViewRule()?.AutoSaveChanges == true;

	public bool CanRevertOrRemoveFolderView =>
		ActiveTab is not null && (ActiveTab.HasAdHocViewTweaks || !string.IsNullOrEmpty(ActiveTab.MatchedFolderViewRuleId));

	public WaterfallOrientation CurrentWaterfallOrientation {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(CurrentWaterfallOrientation))) {
				RaisePropertyChanged(nameof(ViewSizeStatusText));
				RaisePropertyChanged(nameof(ViewModeToggleTooltip));
			}
		}
	}

	public WaterfallLabelMode CurrentWaterfallLabelMode { get; private set => SetProperty(ref field, value, nameof(CurrentWaterfallLabelMode)); }

	public ThumbnailStretchMode CurrentThumbnailStretchMode { get; private set => SetProperty(ref field, value, nameof(CurrentThumbnailStretchMode)); }

	public string ActiveFolderViewRuleStatusText {
		get {
			if (ActiveTab is null) {
				return AppStrings.MainVm_Rule_DefaultView;
			}
			if (!string.IsNullOrEmpty(ActiveTab.MatchedFolderViewRuleTitle)) {
				return LocalizationManager.FormatText(AppStrings.MainVm_Rule_ActiveMatchedFormat, ActiveTab.MatchedFolderViewRuleTitle);
			}
			return ActiveTab.CurrentLocation.Kind == LocationKind.ThisPc
				? AppStrings.MainVm_Rule_UsingThisPcDefault
				: AppStrings.MainVm_Rule_UsingGlobalDefault;
		}
	}

	public string ViewModeToggleTooltip {
		get {
			string modeName = CurrentViewMode switch {
				ExplorerViewMode.Thumbnails => LocalizationManager.FormatText(AppStrings.MainVm_View_ThumbnailsFormat, ThumbnailSizePresetModel.FormatDimensions(ThumbnailCardSize, ThumbnailCardHeight)),
				ExplorerViewMode.Waterfall => CurrentWaterfallOrientation == WaterfallOrientation.Vertical
					? LocalizationManager.FormatText(AppStrings.MainVm_View_WaterfallVerticalFormat, WaterfallBaseSize)
					: LocalizationManager.FormatText(AppStrings.MainVm_View_WaterfallHorizontalFormat, WaterfallBaseSize),
				ExplorerViewMode.ThisPcContentBars => AppStrings.ViewMenu_ThisPcWideBars,
				ExplorerViewMode.ThisPcTiles => AppStrings.MainVm_View_ThisPcTiles,
				_ => AppStrings.MainVm_View_Details,
			};
			string grpPart = GroupOptions.IsGrouped
				? LocalizationManager.FormatText(AppStrings.MainVm_View_GroupedSuffixFormat, FileGroupOptions.GetDisplayLabel(GroupOptions.GroupBy, CurrentLocation.Kind == LocationKind.ThisPc))
				: string.Empty;
			string rulePart = HasMatchedFolderViewRule
				? $"（{ActiveTab?.MatchedFolderViewRuleTitle}）"
				: string.Empty;
			return $"{modeName}{grpPart}{rulePart}";
		}
	}

	public int ThumbnailCardSize {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(ThumbnailCardSize))) {
				RaisePropertyChanged(nameof(ViewSizeStatusText));
				RaisePropertyChanged(nameof(ViewSizeStatusIcon));
				RaisePropertyChanged(nameof(ViewSizeStatusShortText));
				RaisePropertyChanged(nameof(ViewModeToggleTooltip));
			}
		}
	}

	public int ThumbnailCardHeight {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(ThumbnailCardHeight))) {
				RaisePropertyChanged(nameof(ViewSizeStatusText));
				RaisePropertyChanged(nameof(ViewSizeStatusIcon));
				RaisePropertyChanged(nameof(ViewSizeStatusShortText));
				RaisePropertyChanged(nameof(ViewModeToggleTooltip));
			}
		}
	}

	public int WaterfallBaseSize {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(WaterfallBaseSize))) {
				RaisePropertyChanged(nameof(ViewSizeStatusText));
				RaisePropertyChanged(nameof(ViewSizeStatusIcon));
				RaisePropertyChanged(nameof(ViewSizeStatusShortText));
				RaisePropertyChanged(nameof(ViewModeToggleTooltip));
			}
		}
	}

	public string ViewSizeStatusText => CurrentViewMode switch {
		ExplorerViewMode.Thumbnails => LocalizationManager.FormatText(AppStrings.MainVm_StatusChip_ThumbFormat, ThumbnailSizePresetModel.FormatDimensionsCompact(ThumbnailCardSize, ThumbnailCardHeight)),
		ExplorerViewMode.Waterfall => CurrentWaterfallOrientation == WaterfallOrientation.Vertical
			? LocalizationManager.FormatText(AppStrings.MainVm_StatusChip_WaterfallVerticalFormat, WaterfallBaseSize)
			: LocalizationManager.FormatText(AppStrings.MainVm_StatusChip_WaterfallHorizontalFormat, WaterfallBaseSize),
		ExplorerViewMode.ThisPcContentBars => AppStrings.MainVm_StatusChip_WideBars,
		ExplorerViewMode.ThisPcTiles => AppStrings.MainVm_StatusChip_Tiles,
		_ => LocalizationManager.FormatText(AppStrings.MainVm_StatusChip_FontSizeFormat, ListFontSize),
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
		ExplorerViewMode.ThisPcContentBars => AppStrings.MainVm_StatusShort_WideBars,
		ExplorerViewMode.ThisPcTiles => AppStrings.MainVm_StatusShort_Tiles,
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
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Status_ThisPcCardSizeSetFormat, clampedW, clampedH);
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
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Status_DefaultThumbSizeSetFormat, clampedW, clampedH);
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
			ThumbnailStretchMode.UniformToFill => AppStrings.ViewMenu_StretchUniformToFill,
			ThumbnailStretchMode.Uniform => AppStrings.ViewMenu_StretchUniform,
			ThumbnailStretchMode.Fill => AppStrings.ViewMenu_StretchFill,
			ThumbnailStretchMode.ScaleDown => AppStrings.ViewMenu_StretchScaleDown,
			_ => nextMode.ToString(),
		};
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Status_StretchModeSwitchedFormat, label);
	}

	public void GenerateAllThumbnailsInActiveTab() {
		if (ActiveTab is null || ActiveTab.Entries.Length == 0) {
			StatusMetricsText = AppStrings.MainVm_Status_NoItemsForThumbPreGen;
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
			? AppStrings.MainVm_Status_WaterfallVerticalSet
			: AppStrings.MainVm_Status_WaterfallHorizontalSet;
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
			? AppStrings.MainVm_Status_WaterfallCaptionBottom
			: AppStrings.MainVm_Status_WaterfallCaptionHover;
	}

	public void SetWaterfallGifPlaybackMode(WaterfallMediaPlaybackMode playbackMode) {
		AppSettingsModel model = AppSettingsService.Instance.Model;
		if (model.WaterfallGifPlaybackMode == playbackMode) {
			return;
		}
		model.WaterfallGifPlaybackMode = playbackMode;
		AppSettingsService.Instance.SaveAndNotify();
		string label = FormatWaterfallPlaybackModeLabel(playbackMode);
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Status_WaterfallGifModeFormat, label);
	}

	public void SetWaterfallVideoPlaybackMode(WaterfallMediaPlaybackMode playbackMode) {
		AppSettingsModel model = AppSettingsService.Instance.Model;
		if (model.WaterfallVideoPlaybackMode == playbackMode) {
			return;
		}
		model.WaterfallVideoPlaybackMode = playbackMode;
		AppSettingsService.Instance.SaveAndNotify();
		string label = FormatWaterfallPlaybackModeLabel(playbackMode);
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Status_WaterfallVideoModeFormat, label);
	}

	private static string FormatWaterfallPlaybackModeLabel(WaterfallMediaPlaybackMode mode) => mode switch {
		WaterfallMediaPlaybackMode.AutoPlayVisible => AppStrings.ViewMenu_PlaybackAutoVisible,
		WaterfallMediaPlaybackMode.Hover => AppStrings.ViewMenu_PlaybackHover,
		_ => AppStrings.ViewMenu_PlaybackOff,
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
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Status_ThumbSlotUnboundFormat, slot);
			return;
		}
		SetThumbnailPresetSize(preset.Width, preset.Height);
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Status_ThumbSlotAppliedFormat, preset.Name, preset.Width, preset.Height);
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
			return IsPreviewPaneOpen ? LocalizationManager.FormatText(AppStrings.MainVm_Tooltip_ClosePreviewFormat, suffix) : LocalizationManager.FormatText(AppStrings.MainVm_Tooltip_OpenPreviewFormat, suffix);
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
			return IsSidebarVisible ? LocalizationManager.FormatText(AppStrings.MainVm_Tooltip_HideSidebarFormat, suffix) : LocalizationManager.FormatText(AppStrings.MainVm_Tooltip_ShowSidebarFormat, suffix);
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
			TabAnimationStyle.FluentRise => AppStrings.TabBarMenu_AnimFluentRise,
			TabAnimationStyle.SubtleSpring => AppStrings.TabBarMenu_AnimSubtleSpring,
			TabAnimationStyle.None => AppStrings.ViewMenu_PlaybackOff,
			_ => AppStrings.TabBarMenu_AnimSmoothSlide,
		};
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Status_TabAnimFormat, label);
	}

	public void SetLastTabCloseBehavior(LastTabCloseBehavior behavior) {
		LastTabCloseBehavior normalized = Enum.IsDefined(behavior)
			? behavior
			: LastTabCloseBehavior.ResetToThisPc;
		AppSettingsModel model = AppSettingsService.Instance.Model;
		if (model.LastTabCloseBehavior == normalized) {
			return;
		}
		model.LastTabCloseBehavior = normalized;
		AppSettingsService.Instance.SaveAndNotify();
		RefreshTabCloseButtonsVisibility();
		string label = normalized switch {
			LastTabCloseBehavior.CloseWindow => AppStrings.TabBarMenu_LastTabCloseWindow,
			LastTabCloseBehavior.ShowWelcomePage => AppStrings.MainVm_LastTab_ShowWelcomeShort,
			_ => AppStrings.TabBarMenu_LastTabResetThisPc,
		};
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Status_LastTabCloseFormat, label);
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
			RaisePropertyChanged(nameof(CurrentDropTargetDirectoryPath));
			RaisePropertyChanged(nameof(IsCurrentLocationWritableMtp));
			if (logicalChanged) {
				RaisePropertyChanged(nameof(CanModifyCurrentDirectory));
				RaisePropertyChanged(nameof(CanCreateFolderInCurrentDirectory));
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
		get;
		private set {
			if (SetProperty(ref field, value, nameof(CurrentGitSnapshot))) {
				RaisePropertyChanged(nameof(HasGitRepository));
				RaisePropertyChanged(nameof(GitStatusBarText));
				RaisePropertyChanged(nameof(IsGitWorkingTreeDirty));
				PreviewPane.UpdateWorkspaceGitContext(CurrentLocalDirectoryPath, value);
			}
		}
	} = GitRepositorySnapshot.NotARepository;

	public bool HasGitRepository => CurrentGitSnapshot.IsRepository;

	public string GitStatusBarText => CurrentGitSnapshot.StatusBarText;

	public bool IsNtfsIndexActiveOnCurrentVolume =>
		AppSettingsService.Instance.Model.EnableNtfsMftIndex
		&& NtfsIndexClientService.Instance.IsLocalVolumeReady(CurrentLocalDirectoryPath);

	public string NtfsIndexStatusTooltip {
		get {
			NtfsIndexerStatusSnapshot st = NtfsIndexClientService.Instance.LatestStatus;
			return st.IsConnected
				? LocalizationManager.FormatText(AppStrings.MainVm_Ntfs_RunningTooltipFormat, st.DaemonPid, st.TotalIndexedFiles.ToString("N0"))
				: AppStrings.MainVm_Ntfs_Tooltip;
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
		get;
		private set {
			if (SetProperty(ref field, value, nameof(DetectedSolutionPath))) {
				RaisePropertyChanged(nameof(CanOpenNearestSolution));
				RaisePropertyChanged(nameof(OpenSolutionTooltip));
				OpenNearestSolutionCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public bool CanOpenNearestSolution => !string.IsNullOrEmpty(DetectedSolutionPath);

	public string OpenSolutionTooltip => !string.IsNullOrEmpty(DetectedSolutionPath)
		? LocalizationManager.FormatText(AppStrings.MainVm_Vs_OpenSlnTooltipFormat, Path.GetFileName(DetectedSolutionPath))
		: AppStrings.MainVm_Vs_NoSlnTooltip;

	public IDelegateCommand ToggleCustomHideRulesCommand => field ??= new DelegateCommand(() => {
		IsCustomHideRulesEnabled = !IsCustomHideRulesEnabled;
	});

	public IDelegateCommand OpenNearestSolutionCommand => field ??= new DelegateCommand(() => {
		if (!string.IsNullOrEmpty(DetectedSolutionPath)) {
			if (DeveloperQuickToolsService.Instance.OpenSolutionInVisualStudio(DetectedSolutionPath)) {
				StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Vs_OpeningSlnFormat, Path.GetFileName(DetectedSolutionPath));
			} else {
				StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Vs_OpenSlnFailedFormat, DetectedSolutionPath);
			}
		}
	}, () => CanOpenNearestSolution);

	public IDelegateCommand OpenInVsCodeCommand => field ??= new DelegateCommand(() => {
		if (!string.IsNullOrEmpty(CurrentLocalDirectoryPath)) {
			if (DeveloperQuickToolsService.Instance.OpenDirectoryInVsCode(CurrentLocalDirectoryPath)) {
				StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_VsCode_OpenedFormat, CurrentLocalDirectoryPath);
			} else {
				StatusMetricsText = AppStrings.MainVm_VsCode_LaunchFailed;
			}
		}
	}, () => CanModifyCurrentDirectory);

	public string? CurrentLocalDirectoryPath => CurrentLocation.Kind == LocationKind.LocalPath ? CurrentLocation.Path : null;

	public bool IsCurrentLocationWritableMtp =>
		ActiveTab is not null && CurrentLocation.IsMtpLocation && !CurrentLocation.IsMtpDeviceRoot;

	public string? CurrentDropTargetDirectoryPath =>
		CurrentLocation.Kind == LocationKind.LocalPath
			? CurrentLocation.Path
			: (IsCurrentLocationWritableMtp ? CurrentLocation.AddressText : null);

	public bool CanModifyCurrentDirectory => ActiveTab is not null && CurrentLocation.Kind == LocationKind.LocalPath;

	public bool CanCreateFolderInCurrentDirectory => CanModifyCurrentDirectory || IsCurrentLocationWritableMtp;

	public bool HasCurrentEntries => CurrentEntries is not null && CurrentEntries.Length > 0;

	public bool IsGroupingActive => GroupOptions.IsGrouped;

	public bool CanMutateSelectedItems {
		get {
			if (ActiveTab is null || (!CanModifyCurrentDirectory && !IsCurrentLocationWritableMtp)) {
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
			if (IsCurrentLocationWritableMtp) {
				return GetSelectedOperableEntries().Count > 0;
			}
			return GetSelectedOperableEntries().Count > 0;
		}
	}

	public string RenameCommandBarTooltip =>
		ActiveSelectedCount > 1 ? AppStrings.MainVm_Tooltip_BatchRename : AppStrings.MainVm_Tooltip_RenameF2;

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

	public Func<bool>? QueryIsTreeFocused { get; set; }

	public void NotifyCommandBarFocusContextChanged() => RaiseCommandBarContextualStateChanged();

	public string? ResolveCommandBarQuickAccessPinTarget(out string? customAlias) {
		customAlias = null;
		if (QueryIsTreeFocused?.Invoke() == true) {
			FolderTreeNode? treeNode = TreeController.SelectedNode;
			if (treeNode is not null
				&& treeNode.Kind is FolderTreeNodeKind.Directory
					or FolderTreeNodeKind.Drive
					or FolderTreeNodeKind.SystemSpecialFolder
					or FolderTreeNodeKind.QuickAccessPin
				&& treeNode.Location.Kind == LocationKind.LocalPath
				&& !string.IsNullOrWhiteSpace(treeNode.Location.Path)
				&& !QuickAccessService.IsProtectedRecycleBinPath(treeNode.Location.Path)
				&& Directory.Exists(treeNode.Location.Path)) {
				if (treeNode.Kind is FolderTreeNodeKind.Drive
					or FolderTreeNodeKind.QuickAccessPin
					or FolderTreeNodeKind.SystemSpecialFolder) {
					customAlias = treeNode.Title;
				}
				return treeNode.Location.Path;
			}
			return null;
		}

		if (ActiveTab is null
			|| ActiveTab.CurrentLocation.IsArchiveLocation
			|| ActiveTab.CurrentLocation.IsGitLocation
			|| ActiveTab.CurrentLocation.Kind == LocationKind.RecycleBin) {
			return null;
		}

		List<FileEntry> selected = ActiveTab.SelectionModel.GetSelectedEntries(ActiveTab.Entries);
		if (selected.Count == 1) {
			FileEntry single = selected[0];
			if (single.IsDirectoryLike
				&& !string.IsNullOrWhiteSpace(single.FullPath)
				&& !QuickAccessService.IsProtectedRecycleBinPath(single.FullPath)
				&& Directory.Exists(single.FullPath)) {
				if (single.Kind == FileEntryKind.Drive
					|| ActiveTab.CurrentLocation.Kind == LocationKind.QuickAccess) {
					customAlias = single.Name;
				}
				return single.FullPath;
			}
		}

		if (CurrentLocation.Kind == LocationKind.LocalPath
			&& !string.IsNullOrWhiteSpace(CurrentLocation.Path)
			&& !QuickAccessService.IsProtectedRecycleBinPath(CurrentLocation.Path)
			&& Directory.Exists(CurrentLocation.Path)) {
			if (CurrentLocation.IsDriveRoot
				&& TreeController.SelectedNode is FolderTreeNode curNode
				&& curNode.Kind == FolderTreeNodeKind.Drive
				&& curNode.Location == CurrentLocation) {
				customAlias = curNode.Title;
			}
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

	public string CommandBarPinTooltip {
		get {
			string? target = ResolveCommandBarQuickAccessPinTarget(out string? customAlias);
			if (string.IsNullOrEmpty(target)) {
				return AppStrings.Tree_PinToQuickAccess;
			}
			string label = !string.IsNullOrWhiteSpace(customAlias)
				? customAlias
				: ExplorerLocation.FromLocalPath(target).DisplayName;
			return QuickAccessService.Instance.IsPinned(target)
				? LocalizationManager.FormatText(AppStrings.MainVm_Tooltip_UnpinNamedFormat, label)
				: LocalizationManager.FormatText(AppStrings.MainVm_Tooltip_PinNamedFormat, label);
		}
	}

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
		() => CanModifyCurrentDirectory || IsCurrentLocationWritableMtp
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
		ToggleCommandBarQuickAccessPinCommand.RaiseCanExecuteChanged();
		ShowCommandBarPropertiesCommand.RaiseCanExecuteChanged();
	}

	public bool CanUndoFileOperation { get; private set => SetProperty(ref field, value, nameof(CanUndoFileOperation)); }

	public bool CanRedoFileOperation { get; private set => SetProperty(ref field, value, nameof(CanRedoFileOperation)); }

	public string UndoOperationTooltip { get; private set => SetProperty(ref field, value, nameof(UndoOperationTooltip)); }

	public string RedoOperationTooltip { get; private set => SetProperty(ref field, value, nameof(RedoOperationTooltip)); }

	public string CurrentTabTitle {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(CurrentTabTitle))) {
				RaisePropertyChanged(nameof(TitleName));
			}
		}
	}

	public bool CanGoBack { get; private set => SetProperty(ref field, value, nameof(CanGoBack)); }

	public bool CanGoForward { get; private set => SetProperty(ref field, value, nameof(CanGoForward)); }

	public bool CanGoUp {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(CanGoUp))) {
				RaiseEmptyOverlayPropertiesChanged();
			}
		}
	}

	public FileEntry[] CurrentEntries {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(CurrentEntries))) {
				RaiseEmptyOverlayPropertiesChanged();
				RaiseCommandBarContextualStateChanged();
			}
		}
	}

	public FileEntryGroupSection[] CurrentGroupSections { get; private set => SetProperty(ref field, value, nameof(CurrentGroupSections)); } = [];

	public FileGroupOptions GroupOptions {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(GroupOptions))) {
				RaisePropertyChanged(nameof(ViewModeToggleTooltip));
				RaisePropertyChanged(nameof(IsGroupingActive));
			}
		}
	}

	public FileSelectionModel ActiveSelectionModel { get; private set => SetProperty(ref field, value, nameof(ActiveSelectionModel)); }

	public FileSortOptions SortOptions {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(SortOptions))) {
				RaisePropertyChanged(nameof(IsDetailsBranchTreeIndentEnabled));
			}
		}
	}

	public string EmptyMessage {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(EmptyMessage))) {
				RaiseEmptyOverlayPropertiesChanged();
			}
		}
	}

	public bool IsErrorState {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(IsErrorState))) {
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
		ActiveTab is not null
		&& ActiveTab.IsGitWorkbenchTab != true
		&& ActiveTab.IsPluginWorkbenchTab != true
		&& (CurrentEntries is null || CurrentEntries.Length == 0)
		&& (IsEmptyOverlayLoading || (!string.IsNullOrEmpty(EmptyMessage) && !string.Equals(EmptyMessage, AppStrings.Tab_Loading, StringComparison.Ordinal)))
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
				return IsSearchRunning ? AppStrings.MainVm_EmptyBtn_StopSearch : (IsBranchScanning ? AppStrings.Banner_StopScanTooltip : string.Empty);
			}
			if (IsErrorState) {
				return CanGoUp ? AppStrings.MainVm_EmptyBtn_GoUp : AppStrings.MainVm_EmptyBtn_GoThisPc;
			}
			if (IsDedicatedSearchTab) {
				if (IsSearchRunning) {
					return AppStrings.MainVm_EmptyBtn_StopSearch;
				}
				return HasDedicatedSearchInputOrFilters ? AppStrings.MainVm_EmptyBtn_ClearSearchCriteria : string.Empty;
			}
			if (HasActiveFilterOrSearch) {
				return IsSearchRunning ? AppStrings.MainVm_EmptyBtn_StopSearch : AppStrings.MainVm_EmptyBtn_ClearFilter;
			}
			if (IsEmptyBecauseCustomHide) {
				return AppStrings.MainVm_EmptyBtn_PauseCustomHide;
			}
			return CanModifyCurrentDirectory ? AppStrings.Shortcut_Title_FileNewFolder : string.Empty;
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

	public string EmptySecondaryActionLabel => IsErrorState && CanGoUp ? AppStrings.MainVm_EmptyBtn_GoThisPc : string.Empty;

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
		get;
		private set {
			if (SetProperty(ref field, value, nameof(ListFontSize))) {
				RaisePropertyChanged(nameof(ViewSizeStatusText));
				RaisePropertyChanged(nameof(ViewSizeStatusShortText));
			}
		}
	}

	public bool ShowHiddenItems {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(ShowHiddenItems))) {
				RaisePropertyChanged(nameof(HiddenToggleIcon));
				RaisePropertyChanged(nameof(HiddenToggleTooltip));
			}
		}
	}

	public IconNameEnum HiddenToggleIcon => ShowHiddenItems ? IconNameEnum.Eye_Regular : IconNameEnum.EyeOff_Regular;

	public string HiddenToggleTooltip => ShowHiddenItems
		? AppStrings.MainVm_Status_HiddenShown
		: AppStrings.MainVm_Status_HiddenHidden;

	public string StatusSummaryText { get; private set => SetProperty(ref field, value, nameof(StatusSummaryText)); }

	public string SelectionSummaryText {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(SelectionSummaryText))) {
				RaisePropertyChanged(nameof(HasSelectionSummary));
			}
		}
	}

	public bool HasSelectionSummary => !string.IsNullOrEmpty(SelectionSummaryText);

	public string ActiveQueryText {
		get;
		set {
			if (SetProperty(ref field, value, nameof(ActiveQueryText))) {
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
	} = string.Empty;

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
		get;
		set {
			RecursiveSearchFilterProfile next = value ?? RecursiveSearchFilterProfile.Default;
			if (SetProperty(ref field, next, nameof(ActiveSearchFilterProfile))) {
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
	} = RecursiveSearchFilterProfile.Default;

	public string TypeAheadStatusText {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(TypeAheadStatusText))) {
				RaisePropertyChanged(nameof(HasTypeAheadStatus));
			}
		}
	} = string.Empty;

	public bool IsTypeAheadNoMatch { get; private set => SetProperty(ref field, value, nameof(IsTypeAheadNoMatch)); }

	public bool HasTypeAheadStatus => !string.IsNullOrEmpty(TypeAheadStatusText);

	public void UpdateTypeAheadStatus(string? query, bool hasMatch) {
		if (string.IsNullOrEmpty(query)) {
			IsTypeAheadNoMatch = false;
			TypeAheadStatusText = string.Empty;
			return;
		}
		IsTypeAheadNoMatch = !hasMatch;
		TypeAheadStatusText = hasMatch ? LocalizationManager.FormatText(AppStrings.MainVm_TypeAhead_MatchFormat, query) : LocalizationManager.FormatText(AppStrings.MainVm_TypeAhead_NoMatchFormat, query);
	}

	public bool IsRecursiveSearchMode {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsRecursiveSearchMode))) {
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
		get;
		private set {
			if (SetProperty(ref field, value, nameof(IsSearchRunning))) {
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
		get;
		private set {
			if (SetProperty(ref field, value, nameof(IsShowingSearchResults))) {
				RaisePropertyChanged(nameof(HasActiveFilterOrSearch));
				RaisePropertyChanged(nameof(ActiveHighlightFilterQuery));
				RaisePropertyChanged(nameof(ActiveHighlightMatcher));
				RaisePropertyChanged(nameof(StatusFilterActionLabel));
				RaiseEmptyOverlayPropertiesChanged();
			}
		}
	}

	public string? CurrentSearchRootPath { get; private set => SetProperty(ref field, value, nameof(CurrentSearchRootPath)); }

	public string FilterOrSearchBadgeText {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(FilterOrSearchBadgeText))) {
				RaisePropertyChanged(nameof(HasFilterOrSearchBadge));
				RaisePropertyChanged(nameof(HasActiveFilterOrSearch));
				RaisePropertyChanged(nameof(ActiveHighlightFilterQuery));
				RaisePropertyChanged(nameof(ActiveHighlightMatcher));
				RaisePropertyChanged(nameof(StatusFilterActionLabel));
				RaiseEmptyOverlayPropertiesChanged();
			}
		}
	} = string.Empty;

	public bool HasFilterOrSearchBadge => !string.IsNullOrEmpty(FilterOrSearchBadgeText);

	public bool HasActiveFilterOrSearch => IsShowingSearchResults || IsSearchRunning || HasFilterOrSearchBadge;

	public string StatusFilterActionLabel => IsSearchRunning
		? AppStrings.MainVm_EmptyBtn_StopSearch
		: (IsDedicatedSearchTab
			? AppStrings.MainVm_Tooltip_ClearSearch
			: (IsShowingSearchResults ? AppStrings.MainVm_Tooltip_ExitSearch : AppStrings.MainVm_Tooltip_ClearFilterShort));

	public string StatusMetricsText {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(StatusMetricsText))) {
				RaisePropertyChanged(nameof(StatusMetricsVisibility));
			}
		}
	}

	public Visibility StatusMetricsVisibility =>
		string.IsNullOrWhiteSpace(StatusMetricsText) ? Visibility.Collapsed : Visibility.Visible;

	public string CurrentThemeLabel { get; private set => SetProperty(ref field, value, nameof(CurrentThemeLabel)); }

	public int OpenWindowCount {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(OpenWindowCount))) {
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
		IFolderSelectionMemoryService? selectionMemory = null,
		bool allowEmptyTabs = false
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
		EmptyMessage = AppStrings.Tab_Loading;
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
		StatusSummaryText = AppStrings.Tab_Loading;
		SelectionSummaryText = string.Empty;
		StatusMetricsText = string.Empty;

		UpdateThemeLabel();
		UpdateWindowCount();
		SyncUndoRedoStateFromService();

		suppressSessionAutoSave = true;
		foreach (ExplorerTabViewModel tab in initialTabs) {
			Tabs.Add(tab);
		}
		if (Tabs.Count == 0 && !allowEmptyTabs) {
			Tabs.Add(new ExplorerTabViewModel(ExplorerLocation.ThisPc));
		}

		if (Tabs.Count > 0) {
			int clampedActive = Math.Clamp(activeIndex, 0, Tabs.Count - 1);
			ActivateTabCore(Tabs[clampedActive], triggerLoadIfNeeded: false, syncTree: false);
		} else {
			EnterNoOpenTabsState();
		}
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
			ExplorerTabViewModel restoredTab = new(loc, saved.IsLocked);
			restoredTab.ApplyViewStateSnapshot(saved.ToViewStateSnapshot(session.BranchViewColumns), activateBranchMetadata: true);
			if ((restoredTab.IsBranchViewActive || saved.HasAdHocViewTweaks) && !saved.IsDedicatedSearchTab) {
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
					? AppStrings.MainVm_Search_PromptRerun
					: AppStrings.MainVm_Search_PromptInput;
				restoredTab.StatusSummaryText = (restoredQuery.Length > 0 || restoredProfile.CanRunWithoutNameQuery)
					? AppStrings.MainVm_Search_StatusAwaitingRerun
					: AppStrings.MainVm_Search_StatusAwaitingInput;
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

		bool restoreWelcomeSession = restoredTabs.Count == 0
			&& session.IsWelcomePageSession
			&& AppSettingsService.Instance.Model.LastTabCloseBehavior == LastTabCloseBehavior.ShowWelcomePage;

		if (restoredTabs.Count == 0 && !restoreWelcomeSession) {
			restoredTabs.Add(new ExplorerTabViewModel(ExplorerLocation.ThisPc));
			activeIdx = 0;
		}

		return new MainWindowViewModel(restoredTabs, activeIdx, autoPersistSession: true, allowEmptyTabs: restoreWelcomeSession);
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
		if (GetWindowService()?.Object is Window hostWindow) {
			hostWindow.Closed += (_, _) => Dispose();
		}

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
			ThumbnailPreGenStatusText = LocalizationManager.FormatText(AppStrings.MainVm_ThumbPreGen_StatusFormat, progress.CompletedCount.ToString("N0"), progress.TotalCount.ToString("N0"));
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
					: (previous.IsMtpLocation ? previous.AddressText : null));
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
			StatusMetricsText = AppStrings.MainVm_Status_NeedLocalDirForStorage;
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


	public IDelegateCommand StatusFilterActionCommand =>
		field ??= new DelegateCommand(HandleStatusFilterBadgeAction);

	public IDelegateCommand NewFolderCommand =>
		field ??= new DelegateCommand(() => _ = CreateNewFolderInCurrentTabAsync(), () => CanCreateFolderInCurrentDirectory);

	public IDelegateCommand OpenCurrentDirectoryInSystemExplorerCommand =>
		field ??= new DelegateCommand(OpenCurrentDirectoryInSystemExplorer);

	public IDelegateCommand NewTextFileCommand =>
		field ??= new DelegateCommand(() => _ = CreateNewFileInCurrentTabAsync(AppStrings.FileOp_CreateFileDefaultName), () => CanModifyCurrentDirectory);

	public IDelegateCommand UndoFileOperationCommand =>
		field ??= new DelegateCommand(() => _ = UndoLastFileOperationAsync(), () => CanUndoFileOperation);

	public IDelegateCommand RedoFileOperationCommand =>
		field ??= new DelegateCommand(() => _ = RedoLastFileOperationAsync(), () => CanRedoFileOperation);

	// ==================== 快捷键目录辅助方法 ====================

	public bool IsWindowTopmost {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsWindowTopmost))) {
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
			string baseText = IsWindowTopmost ? AppStrings.Window_UnpinTopmostTooltip : AppStrings.Shortcut_Title_WindowToggleTopmost;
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
		StatusMetricsText = IsWindowTopmost ? AppStrings.MainVm_Status_TopmostOn : AppStrings.MainVm_Status_TopmostOff;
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
				StatusMetricsText = AppStrings.MainVm_Status_CopiedSelectionStats;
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
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Status_CopiedBranchFormat, CurrentGitSnapshot.BranchName);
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
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Status_ThumbSizeResetFormat, defaultW, defaultH);
		} else if (IsWaterfallView) {
			int defaultWf = WaterfallViewLimits.ClampBaseSize(settings.WaterfallBaseSize);
			WaterfallBaseSize = defaultWf;
			if (ActiveTab is not null) {
				ActiveTab.WaterfallBaseSize = defaultWf;
				ActiveTab.HasExplicitWaterfallSizeOverride = false;
			}
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Status_WaterfallSizeResetFormat, defaultWf);
		} else {
			int defaultFont = NormalizeEvenFontSize(settings.DefaultDirectoryView.ListFontSize);
			if (ListFontSize != defaultFont) {
				ListFontSize = defaultFont;
				ActiveTab?.ListFontSize = defaultFont;
			}
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Status_FontSizeResetFormat, defaultFont);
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
			StatusMetricsText = AppStrings.MainVm_Status_SelectTwoToCompare;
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
				StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Status_OpenedCompareToolFormat, toolName);
				return;
			}
			if (forceExternalTool) {
				StatusMetricsText = err;
				MessageBoxService.ShowError(err);
				return;
			}
			// 外部工具不可用时平滑回退到内置 DiffPlex 窗口
			StatusMetricsText = AppStrings.MainVm_Status_ExternalCompareMissingFallback;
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
			matchedLabel = anchor.Kind == FileEntryKind.Drive ? AppStrings.MainVm_Select_DriveLabel : AppStrings.Group_Folder;
			for (int i = 0; i < entries.Length; i++) {
				if (entries[i].Kind == anchor.Kind) {
					result.Add(i);
				}
			}
			return result;
		}

		string targetExt = Path.GetExtension(anchor.Name);
		matchedLabel = string.IsNullOrEmpty(targetExt) ? AppStrings.MainVm_Select_NoExtFiles : targetExt.ToLowerInvariant();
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
			StatusMetricsText = AppStrings.MainVm_Select_NeedReferenceItem;
			return 0;
		}

		List<int> matched = FindSameExtensionIndices(ActiveTab.Entries, anchorIdx, out string label);
		int count = ActiveTab.SelectionModel.SelectIndices(matched);
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Select_SameExtResultFormat, count.ToString("N0"), label);
		return count;
	}

	public int SelectByWildcardPatternInActiveTab(string pattern) {
		if (ActiveTab is null || ActiveTab.Entries.Length == 0 || string.IsNullOrWhiteSpace(pattern)) {
			return 0;
		}

		List<int> matched = FindPatternMatchingIndices(ActiveTab.Entries, pattern);
		if (matched.Count == 0) {
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Select_NoPatternMatchFormat, pattern.Trim());
			return 0;
		}

		int count = ActiveTab.SelectionModel.SelectIndices(matched);
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Select_PatternMatchedFormat, count.ToString("N0"), pattern.Trim());
		return count;
	}

	public int SelectByRuleInActiveTab(SelectionRuleOptions options) {
		if (ActiveTab is null || ActiveTab.Entries.Length == 0 || string.IsNullOrWhiteSpace(options.Pattern)) {
			return 0;
		}

		SelectionRuleMatchResult eval = SelectionRuleMatcher.Evaluate(ActiveTab.Entries.AsSpan(), options);
		if (!eval.IsValid) {
			StatusMetricsText = eval.ErrorMessage ?? AppStrings.MainVm_Select_InvalidRule;
			return 0;
		}

		if (eval.MatchedIndices.Count == 0 && options.ApplyMode != SelectionRuleApplyMode.Replace) {
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.MainVm_Select_NoPatternMatchFormat, options.Pattern.Trim());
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
			SelectionRuleApplyMode.Add => LocalizationManager.FormatText(AppStrings.MainVm_Select_AddedResultFormat, count.ToString("N0")),
			SelectionRuleApplyMode.Subtract => LocalizationManager.FormatText(AppStrings.MainVm_Select_SubtractedResultFormat, eval.MatchedIndices.Count.ToString("N0"), count.ToString("N0")),
			_ => count > 0
				? LocalizationManager.FormatText(AppStrings.MainVm_Select_PatternMatchedFormat, count.ToString("N0"), options.Pattern.Trim())
				: LocalizationManager.FormatText(AppStrings.MainVm_Select_NoPatternMatchFormat, options.Pattern.Trim()),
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
		List<FileEntry> openTargets = [];
		foreach (FileEntry item in selected) {
			if ((item.Kind == FileEntryKind.Directory || item.Kind == FileEntryKind.Drive) && !string.IsNullOrEmpty(item.FullPath)) {
				openTargets.Add(item);
			}
		}
		if (openTargets.Count == 0) {
			return;
		}

		CaptureOutgoingScrollOffsets();
		string? focusedPath = ActiveTab.GetFocusedItemPath();
		string primaryPath = openTargets[^1].FullPath;
		if (!string.IsNullOrEmpty(focusedPath)) {
			foreach (FileEntry target in openTargets) {
				if (string.Equals(target.FullPath, focusedPath, StringComparison.OrdinalIgnoreCase)) {
					primaryPath = target.FullPath;
					break;
				}
			}
		}

		foreach (FileEntry item in openTargets) {
			PendingEnteredItemMemory? pending = string.Equals(item.FullPath, primaryPath, StringComparison.OrdinalIgnoreCase)
				? TryCreatePendingEnteredMemory(ActiveTab, item.FullPath)
				: null;
			_ = OpenNewTab(ExplorerLocation.FromLocalPath(item.FullPath), activate: false, pendingEnteredMemory: pending);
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

}
