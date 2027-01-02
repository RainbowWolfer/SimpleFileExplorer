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

	public void ApplyUpdatedSettings(AppSettingsModel updated) {
		AppSettingsModel model = AppSettingsService.Instance.Model;
		bool visibilityFlagsChanged = model.ShowHiddenItems != updated.ShowHiddenItems
			|| model.ShowProtectedSystemFiles != updated.ShowProtectedSystemFiles;
		bool thisPcReloadNeeded = model.ThisPcShowSystemFoldersInView != updated.ThisPcShowSystemFoldersInView
			|| model.ThisPcSkipNetworkDriveSpaceProbe != updated.ThisPcSkipNetworkDriveSpaceProbe;
		bool thisPcStatusSummaryChanged = model.ThisPcShowTotalStorageInStatusBar != updated.ThisPcShowTotalStorageInStatusBar;
		bool cachePolicyChanged = model.CacheFolderSizes != updated.CacheFolderSizes;
		bool customHideChanged = model.EnableCustomHideRules != updated.EnableCustomHideRules
			|| updated.CustomHideRules is not null;
		bool independentTreeChanged = model.IndependentTreePerTab != updated.IndependentTreePerTab;
		bool ntfsEnabledJustTurnedOn = !model.EnableNtfsMftIndex && updated.EnableNtfsMftIndex;
		bool dirDefaultChanged = updated.DefaultDirectoryView is not null
			&& !AreDefaultViewsEqual(model.DefaultDirectoryView, updated.DefaultDirectoryView);
		bool pcDefaultChanged = updated.DefaultThisPcView is not null
			&& !AreDefaultViewsEqual(model.DefaultThisPcView, updated.DefaultThisPcView);
		bool rulesListChanged = updated.FolderViewRules is not null
			&& !AreFolderViewRuleListsEqual(model.FolderViewRules, updated.FolderViewRules);
		bool viewRulesConfigChanged = dirDefaultChanged || pcDefaultChanged || rulesListChanged;
		bool wfOptionsOrStretchChanged = model.ThumbnailStretchMode != updated.ThumbnailStretchMode
			|| model.WaterfallOrientation != updated.WaterfallOrientation
			|| model.WaterfallLabelMode != updated.WaterfallLabelMode
			|| model.WaterfallBaseSize != WaterfallViewLimits.ClampBaseSize(updated.WaterfallBaseSize);
		bool hexPreviewBytesChanged = model.BinaryHexPreviewBytes != updated.BinaryHexPreviewBytes;

		// Preserve runtime/non-dialog fields before copying the edited snapshot into the live model.
		List<TabWorkspaceSnapshotModel> savedWorkspaces = model.SavedTabWorkspaces;
		List<CustomQuickToolModel> savedQuickTools = model.CustomQuickTools;
		List<string> savedVisitedDirs = model.RecentVisitedDirectories;
		List<string> savedTransferTargets = model.RecentTransferTargets;
		List<string> savedSelectionPatterns = model.RecentSelectionPatterns;
		List<string> savedDisabledPlugins = model.DisabledPluginIds;
		string savedActivePluginThemeId = model.ActivePluginThemeId;
		double savedSettingsWidth = model.SettingsWindowWidth;
		double savedSettingsHeight = model.SettingsWindowHeight;
		bool savedTemplatesSeeded = model.TemplatesDirectorySeeded;
		bool savedBranchIncludeArchives = model.BranchViewIncludeArchives;
		FileHashAlgorithm savedPreferredHash = model.PreferredHashAlgorithm;
		int savedRecentOpenedMax = model.RecentOpenedFilesMaxCount;
		bool savedTreeLineMigrated = model.TreeActivePathLineThemeMigrated;

		model.CopyFrom(updated);
		model.SavedTabWorkspaces = savedWorkspaces;
		model.CustomQuickTools = savedQuickTools;
		model.RecentVisitedDirectories = savedVisitedDirs;
		model.RecentTransferTargets = savedTransferTargets;
		model.RecentSelectionPatterns = savedSelectionPatterns;
		model.DisabledPluginIds = savedDisabledPlugins;
		model.ActivePluginThemeId = savedActivePluginThemeId;
		model.SettingsWindowWidth = savedSettingsWidth;
		model.SettingsWindowHeight = savedSettingsHeight;
		model.TemplatesDirectorySeeded = savedTemplatesSeeded;
		model.BranchViewIncludeArchives = savedBranchIncludeArchives;
		model.PreferredHashAlgorithm = savedPreferredHash;
		model.RecentOpenedFilesMaxCount = savedRecentOpenedMax;
		model.TreeActivePathLineThemeMigrated = savedTreeLineMigrated;

		model.ListFontSize = NormalizeEvenFontSize(model.ListFontSize);
		ShowTopmostButtonInTitleBar = model.ShowTopmostButtonInTitleBar;
		model.TabStripButtonsPosition = Enum.IsDefined(model.TabStripButtonsPosition)
			? model.TabStripButtonsPosition
			: TabStripButtonsPosition.FixedRight;
		model.TabAnimationStyle = Enum.IsDefined(model.TabAnimationStyle)
			? model.TabAnimationStyle
			: TabAnimationStyle.SmoothSlide;
		model.LastTabCloseBehavior = Enum.IsDefined(model.LastTabCloseBehavior)
			? model.LastTabCloseBehavior
			: LastTabCloseBehavior.ResetToThisPc;
		model.CommandBarPlacement = Enum.IsDefined(model.CommandBarPlacement)
			? model.CommandBarPlacement
			: CommandBarPlacement.FullWidth;
		model.StatusBarSpanMode = Enum.IsDefined(model.StatusBarSpanMode)
			? model.StatusBarSpanMode
			: StatusBarSpanMode.FullWidth;
		RefreshTabCloseButtonsVisibility();
		if (ActiveTab is null) {
			RefreshWelcomePageData();
		}
		RaisePropertyChanged(nameof(DockTabStripButtonsToRight));
		RaisePropertyChanged(nameof(IsSidebarVisible));
		RaisePropertyChanged(nameof(SidebarToggleTooltip));
		RaisePropertyChanged(nameof(CommandBarPlacement));
		RaisePropertyChanged(nameof(StatusBarSpanMode));
		ChromeLayoutChanged?.Invoke();

		if (string.IsNullOrWhiteSpace(model.CustomExternalCompareToolArgs)) {
			model.CustomExternalCompareToolArgs = FileCompareService.DefaultCustomToolArgs;
		}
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
		model.LogSettingsInitialized = true;
		AppSettingsService.Instance.NormalizeInPlace();

		compiledCustomHideFilter = CompiledCustomHideFilter.Compile(model.CustomHideRules);
		SetProperty(() => IsCustomHideRulesEnabled, model.EnableCustomHideRules);
		if (customHideChanged) {
			ReapplyCustomHideRulesToAllTabs(announceStatus: false);
		}

		model.ThumbnailCardSize = model.DefaultDirectoryView.ThumbnailCardSize;
		model.ThumbnailCardHeight = model.DefaultDirectoryView.ThumbnailCardHeight;
		PropagateDefaultThumbnailCardSizeToOpenTabs(
			model.DefaultDirectoryView.ThumbnailCardSize,
			model.DefaultDirectoryView.ThumbnailCardHeight
		);
		model.DefaultDirectoryView.WaterfallBaseSize = model.WaterfallBaseSize;
		model.DefaultDirectoryView.WaterfallOrientation = model.WaterfallOrientation;
		model.DefaultDirectoryView.WaterfallLabelMode = model.WaterfallLabelMode;
		model.DefaultDirectoryView.ThumbnailStretchMode = model.ThumbnailStretchMode;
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

		SetPreviewPaneDockPosition(model.PreviewPaneDockPosition);
		PreviewPane.UpdateWorkspaceGitContext(CurrentLocalDirectoryPath, CurrentGitSnapshot);
		PreviewPane.SyncDefaultWordWrapFromSettings();
		if (hexPreviewBytesChanged) {
			PreviewPane.ReloadCurrentEntryIfOpen();
		}

		if (cachePolicyChanged) {
			FolderSizeService.Instance.SyncPersistencePolicy();
		}

		AppLogger.Info(
			AppLogCategory.UiAndInput,
			$"Updated app settings: Theme={model.Theme}, Language={model.Language}, FontSize={model.ListFontSize}, RememberSel={model.RememberFolderSelection}, LogVerbosity={model.LogVerbosity}, LogCategories=0x{(uint)model.EnabledLogCategories:X2}, Retention={model.LogRetentionDays}d"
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
							selectChildFullPath: tab.SelectionModel.SelectedCount > 0 ? tab.GetFocusedItemPath() : null,
							restoreVerticalOffset: tab.VerticalScrollOffset,
							syncTree: false
						);
					}
				} else {
					tab.HasLoadedOnce = false;
				}
			}
		} else if (thisPcReloadNeeded || thisPcStatusSummaryChanged) {
			RefreshThisPcTabsAfterOptionChange(reloadEntries: thisPcReloadNeeded);
		}

		StatusMetricsText = AppStrings.SettingsVm_SavedApplied;
	}

	public static string BuildThisPcStatusSummaryText(FileEntry[] entries) {
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		bool hasSystemFolders = false;
		long localTotalBytes = 0L;
		long localFreeBytes = 0L;

		for (int i = 0; i < entries.Length; i++) {
			ref readonly FileEntry entry = ref entries[i];
			if (entry.Kind == FileEntryKind.Directory) {
				hasSystemFolders = true;
			} else if (entry.Kind == FileEntryKind.Drive
				&& entry.DriveKind == DriveKind.Fixed
				&& entry.IsDriveOnline
				&& !entry.IsDriveSpaceUnchecked
				&& entry.SizeBytes > 0
				&& entry.DriveFreeBytes >= 0) {
				localTotalBytes += entry.SizeBytes;
				localFreeBytes += entry.DriveFreeBytes;
			}
		}

		string countText = hasSystemFolders
			? LocalizationManager.FormatText(AppStrings.ThisPcStatus_ItemsCountFormat, entries.Length.ToString("N0"))
			: LocalizationManager.FormatText(AppStrings.ThisPcStatus_DrivesCountFormat, entries.Length.ToString("N0"));

		if (!settings.ThisPcShowTotalStorageInStatusBar || localTotalBytes <= 0L) {
			return countText;
		}

		long localUsedBytes = Math.Max(0L, localTotalBytes - localFreeBytes);
		double freePct = Math.Clamp((double)localFreeBytes / localTotalBytes * 100.0, 0.0, 100.0);
		return LocalizationManager.FormatText(AppStrings.ThisPcStatus_AllLocalDisksFormat, countText, FileFormatHelper.FormatSize(localUsedBytes), FileFormatHelper.FormatSize(localFreeBytes), freePct.ToString("0.#"));
	}

	public void ToggleThisPcDisplayOption(Action<AppSettingsModel> mutate, bool reloadEntries) {
		AppSettingsModel model = AppSettingsService.Instance.Model;
		mutate(model);
		AppSettingsService.Instance.SaveAndNotify();
		RefreshThisPcTabsAfterOptionChange(reloadEntries);
	}

	public void RefreshThisPcTabsAfterOptionChange(bool reloadEntries) {
		foreach (ExplorerTabViewModel tab in Tabs) {
			if (tab.CurrentLocation.Kind != LocationKind.ThisPc) {
				continue;
			}
			if (reloadEntries) {
				if (ReferenceEquals(tab, ActiveTab)) {
					CaptureOutgoingScrollOffsets();
					_ = NavigateTabAsync(
						tab,
						tab.CurrentLocation,
						recordHistory: false,
						selectChildFullPath: tab.GetFocusedItemPath(),
						restoreVerticalOffset: tab.VerticalScrollOffset,
						syncTree: false
					);
				} else {
					tab.HasLoadedOnce = false;
				}
			} else {
				tab.StatusSummaryText = BuildThisPcStatusSummaryText(tab.UnfilteredEntries);
				tab.UnfilteredStatusSummaryText = tab.StatusSummaryText;
				if (ReferenceEquals(tab, ActiveTab)) {
					StatusSummaryText = tab.StatusSummaryText;
				}
			}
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
			ReportStatusMessage(AppStrings.GitVm_UnsupportedLocation);
			return;
		}

		bool isFile = File.Exists(candidatePath);
		string? dirPath = isFile ? Path.GetDirectoryName(candidatePath) : candidatePath;
		if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath)) {
			ReportStatusMessage(AppStrings.GitVm_TargetDirMissing);
			return;
		}

		if (!GitStatusService.Instance.TryDiscoverRepositoryFast(dirPath, out string repoRoot, out _, out _)) {
			bool confirmInit = MessageBoxService.ShowYesNoQuestion(
				LocalizationManager.FormatText(AppStrings.GitVm_ConfirmInitFormat, dirPath)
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
			ReportStatusMessage(string.IsNullOrWhiteSpace(result.Message) ? AppStrings.Git_Err_InitRepo : result.Message);
			return;
		}
		ReportStatusMessage(AppStrings.Git_InitRepoSuccess);
		RefreshGitStatusAsync();
		_ = OpenNewTab(ExplorerLocation.CreateGitWorkbench(directoryPath), activate: true);
	}

	public void ShowSettingsAtCategory(string? categoryOverride = null) {
		CaptureOutgoingScrollOffsets();
		selectionMemory.FlushToDisk();
		AppSettingsModel cur = AppSettingsService.Instance.Model;
		AppSettingsModel snapshot = cur.Clone();
		snapshot.CustomShortcuts = KeyboardShortcutService.BuildOverridesDictionary(KeyboardShortcutService.BuildMergedBindings(cur.CustomShortcuts));
		snapshot.ThumbnailSizePresets = ThumbnailSizePresetModel.NormalizePresets(cur.ThumbnailSizePresets);
		(List<ColumnStateSnapshot> liveDirCols, List<ColumnStateSnapshot> _) = ColumnLayout.ExportSnapshots();

		SettingsDialogParameter param = new(
			SourceSettings: snapshot,
			InitialCategoryKey: !string.IsNullOrWhiteSpace(categoryOverride) ? categoryOverride : cur.LastSettingsCategoryKey,
			ApplyCallback: ApplyUpdatedSettings,
			LiveWindowDirectoryColumns: liveDirCols
		);
		if (DialogHost.ShowOKCancel<SettingsDialog>(this, param) && param.Result is not null) {
			ApplyUpdatedSettings(param.Result);
		}
	}
}
