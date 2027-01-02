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
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.FolderRuleVm_SavedFormat, saved.Pattern, saved.GetAppliedSummary());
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

		if (!DialogHost.ShowOKCancel<FolderViewRuleDialog>(this, param) || param.ResultRule is null) {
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

		AppSettingsService.Instance.SaveAndNotify();
		RaiseUiSpacingPropertiesChanged();
		ReapplyFolderViewProfilesAcrossOpenTabs(preserveAdHocTweaks: true);
		SyncFolderThumbnailPreGeneration(forceAll: false);
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.FolderRuleVm_UpdatedFormat, updated.Pattern);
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

	public void SetMatchedRuleMatchScope(FolderRuleMatchScope scope) {
		FolderViewRuleModel? rule = FindMatchedFolderViewRule();
		if (rule is null || rule.MatchScope == scope) {
			return;
		}
		rule.MatchScope = scope;
		AppSettingsService.Instance.SaveAndNotify();
		ReapplyFolderViewProfilesAcrossOpenTabs(preserveAdHocTweaks: true);
		RaiseFolderViewRuleStatusChanged();
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.FolderRuleVm_ScopeChangedFormat, rule.GetDisplayTitle(), FolderViewProfileService.GetMatchScopeDisplayLabel(scope));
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
			? LocalizationManager.FormatText(AppStrings.FolderRuleVm_AutoSaveEnabledFormat, rule.GetDisplayTitle())
			: LocalizationManager.FormatText(AppStrings.FolderRuleVm_AutoSavePausedFormat, rule.GetDisplayTitle());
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
				|| x.MatchScope != y.MatchScope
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
			? AppStrings.FolderRuleVm_SavedThisPcDefault
			: AppStrings.FolderRuleVm_SavedGlobalDefault;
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
			StatusMetricsText = AppStrings.FolderRuleVm_Reverted;
			return;
		}
		if (wasBranch) {
			SyncActiveTabStateToWorkspace(ActiveTab, syncTree: false);
			SaveTabsAndColumnsToSession();
			_ = RefreshActiveTabAsync();
			StatusMetricsText = AppStrings.FolderRuleVm_Reverted;
			return;
		}

		FileEntry[] visible = ComputeLocalVisibleEntries(ActiveTab, out int hiddenNoiseCount);
		if (!string.IsNullOrWhiteSpace(ActiveTab.FilterOrSearchQuery)) {
			ActiveTab.FilterOrSearchStatusBadge = LocalizationManager.FormatText(AppStrings.Filter_StatusBadgeFormat, visible.Length.ToString("N0"), Math.Max(0, ActiveTab.UnfilteredEntries.Length - hiddenNoiseCount).ToString("N0"));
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
		StatusMetricsText = AppStrings.FolderRuleVm_Reverted;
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
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.FolderRuleVm_RemovedFormat, removedTitle);
			if (removedRule is not null) {
				FolderViewRuleModel capturedRule = removedRule;
				int capturedIndex = removedIndex;
				PublishUndoToast(
					LocalizationManager.FormatText(AppStrings.FolderRuleVm_RemovedFormat, removedTitle),
					IconNameEnum.Bookmark_Regular,
					() => {
						FolderViewProfileService.Instance.InsertRuleAt(capturedRule, capturedIndex);
						ReapplyFolderViewProfilesAcrossOpenTabs(preserveAdHocTweaks: true);
						StatusMetricsText = LocalizationManager.FormatText(AppStrings.FolderRuleVm_RestoredFormat, removedTitle);
						return Task.CompletedTask;
					}
				);
			}
		}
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
		RaisePropertyChanged(nameof(FolderViewRulesButtonIcon));
		RaisePropertyChanged(nameof(FolderViewRulesButtonTooltip));
		RaisePropertyChanged(nameof(MatchedRuleMatchScope));
		RaisePropertyChanged(nameof(IsMatchedRuleScopeEditable));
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

		_ = DialogHost.ShowDialog<ZipCompressDialog>(this, param);
		if (param.Result is not { IsSuccess: true } res) {
			if (param.Result is { IsCancelled: true }) {
				StatusSummaryText = AppStrings.ZipVm_Status_Cancelled;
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
			? LocalizationManager.FormatText(AppStrings.ZipVm_Status_RatioSuffixFormat, Math.Clamp((double)res.OutputZipBytes / res.SourceTotalBytes * 100.0, 0.0, 999.9).ToString("F0"))
			: string.Empty;
		StatusSummaryText = LocalizationManager.FormatText(AppStrings.ZipVm_Status_CreatedFormat, zipName, FileFormatHelper.FormatSize(res.OutputZipBytes), ratioPart);
	}

	/// <summary>
	/// 响应 Win32 WM_DEVICECHANGE（U 盘 / 移动硬盘 / ISO 镜像热插拔）：
	/// 刷新左侧目录树与「此电脑」标签，并将停留在已拔出盘符上的标签安全退回「此电脑」。
	/// </summary>
	public async Task HandleSystemDeviceVolumesChangedAsync(bool isRemoval) {
		if (isDisposed) {
			return;
		}

		MtpFileSystemProvider.Instance.InvalidateDeviceCache();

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

		IReadOnlyList<FileEntry> activePortableDevices = isRemoval
			? await MtpFileSystemProvider.Instance.EnumerateConnectedDevicesAsync(timeoutMilliseconds: 1200)
			: [];
		HashSet<string> activeMtpDeviceIds = new(StringComparer.OrdinalIgnoreCase);
		for (int i = 0; i < activePortableDevices.Count; i++) {
			if (ExplorerLocation.TryParseMtpVirtualPath(activePortableDevices[i].FullPath, out string devId, out _)) {
				_ = activeMtpDeviceIds.Add(devId);
			}
		}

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
				&& tab.CurrentLocation.IsMtpLocation
				&& !activeMtpDeviceIds.Contains(tab.CurrentLocation.Path)) {
				bool isActive = ReferenceEquals(tab, ActiveTab);
				string devLabel = MtpFileSystemProvider.Instance.GetDeviceDisplayName(tab.CurrentLocation.Path);
				_ = NavigateTabAsync(tab, ExplorerLocation.ThisPc, recordHistory: false, syncTree: isActive);
				if (isActive) {
					StatusSummaryText = LocalizationManager.FormatText(AppStrings.DriveVm_Status_MtpDisconnectedFormat, devLabel);
				}
				continue;
			}

			if (isRemoval
				&& activeDriveRoots.Count > 0
				&& ShouldFallbackEjectedLocation(tab.CurrentLocation, activeDriveRoots, out string? ejectedRoot)) {
				bool isActive = ReferenceEquals(tab, ActiveTab);
				_ = NavigateTabAsync(tab, ExplorerLocation.ThisPc, recordHistory: false, syncTree: isActive);
				if (isActive && !string.IsNullOrEmpty(ejectedRoot)) {
					StatusSummaryText = LocalizationManager.FormatText(AppStrings.DriveVm_Status_EjectedFormat, ejectedRoot);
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
		if (!MessageBoxService.ShowYesNoWarning(LocalizationManager.FormatText(AppStrings.DriveVm_Confirm_DisconnectFormat, driveName))) {
			return;
		}

		SystemToolActionResult res = await SystemToolsService.Instance.DisconnectNetworkDriveAsync(driveName, force: false);
		if (!res.IsSuccess && res.Win32ErrorCode is SystemToolsService.ErrorOpenFiles or SystemToolsService.ErrorDeviceInUse) {
			if (MessageBoxService.ShowYesNoWarning(LocalizationManager.FormatText(AppStrings.DriveVm_Confirm_ForceDisconnectFormat, driveName))) {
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
		StatusSummaryText = AppStrings.DriveVm_Status_Reconnecting;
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
