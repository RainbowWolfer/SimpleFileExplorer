using SimpleFileExplorer.Framework.Mvvm;
using SimpleFileExplorer.Strings;
using RW.Icons;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Views.Dialogs;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;

namespace SimpleFileExplorer.ViewModels;

internal sealed record WelcomeRecentItemViewModel(
	string NormalizedPath,
	string DisplayName,
	string ParentPathText,
	string RelativeTimeText
);

internal sealed record WelcomeQuickAccessItemViewModel(
	string Title,
	string Path,
	IconNameEnum Icon
);

internal sealed record WelcomeWorkspaceItemViewModel(
	TabWorkspaceSnapshotModel Model,
	string Name,
	int TabCount
) {
	public string DisplayLabel => $"{Name} ({TabCount})";
}

internal partial class MainWindowViewModel {
	public event Action? RequestWindowClose;

	public event Action? WelcomeQuickJumpRequested;

	public bool HasActiveTab => ActiveTab is not null;

	public Visibility ActiveTabChromeVisibility => ActiveTab is not null ? Visibility.Visible : Visibility.Collapsed;

	public Visibility WelcomePageVisibility => ActiveTab is null ? Visibility.Visible : Visibility.Collapsed;

	public string WelcomeVersionLabel => CachedFullVersionLabel;

	public ObservableCollection<WelcomeRecentItemViewModel> WelcomeRecentLocations { get; } = [];

	public ObservableCollection<WelcomeQuickAccessItemViewModel> WelcomeQuickAccessItems { get; } = [];

	public ObservableCollection<WelcomeWorkspaceItemViewModel> WelcomeWorkspaces { get; } = [];

	public Visibility WelcomeRecentSectionVisibility =>
		WelcomeRecentLocations.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

	public Visibility WelcomeQuickAccessSectionVisibility =>
		WelcomeQuickAccessItems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

	public Visibility WelcomeWorkspacesSectionVisibility =>
		WelcomeWorkspaces.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

	public Visibility WelcomeRestoreTabVisibility =>
		CanRestoreClosedTab ? Visibility.Visible : Visibility.Collapsed;

	public string WelcomeRestoreTabLabel =>
		NextClosedTabTitle is { Length: > 0 } title ? LocalizationManager.FormatText(AppStrings.Welcome_RestoreNamedTabFormat, title) : AppStrings.Welcome_RestoreClosedTab;

	public IDelegateCommand WelcomeOpenThisPcCommand =>
		field ??= new DelegateCommand(() => _ = OpenNewTab(ExplorerLocation.ThisPc, activate: true));

	public IDelegateCommand WelcomeQuickJumpCommand =>
		field ??= new DelegateCommand(() => WelcomeQuickJumpRequested?.Invoke());

	public IDelegateCommand WelcomeOpenTabSettingsCommand =>
		field ??= new DelegateCommand(() => ShowSettingsAtCategory(SettingsCategoryKeys.Tabs));

	public IDelegateCommand WelcomeOpenRecentLocationCommand =>
		field ??= new DelegateCommand<WelcomeRecentItemViewModel>(item => {
			if (item is null || string.IsNullOrWhiteSpace(item.NormalizedPath)) {
				return;
			}
			ExplorerLocation loc = ResolveInputToDirectoryLocation(item.NormalizedPath, out _);
			_ = OpenNewTab(loc, activate: true);
		});

	public IDelegateCommand WelcomeOpenQuickAccessCommand =>
		field ??= new DelegateCommand<WelcomeQuickAccessItemViewModel>(item => {
			if (item is null || string.IsNullOrWhiteSpace(item.Path)) {
				return;
			}
			ExplorerLocation loc = ResolveInputToDirectoryLocation(item.Path, out _);
			_ = OpenNewTab(loc, activate: true);
		});

	public IDelegateCommand WelcomeRestoreWorkspaceCommand =>
		field ??= new DelegateCommand<WelcomeWorkspaceItemViewModel>(item => {
			if (item?.Model is null) {
				return;
			}
			_ = RestoreTabWorkspaceAsync(item.Model);
		});

	public void OpenDroppedPathsFromWelcome(IReadOnlyList<string> rawPaths) {
		if (rawPaths is null || rawPaths.Count == 0) {
			return;
		}

		bool activatedFirst = false;
		for (int i = 0; i < rawPaths.Count; i++) {
			string raw = rawPaths[i];
			if (string.IsNullOrWhiteSpace(raw)) {
				continue;
			}
			ExplorerLocation loc = ResolveInputToDirectoryLocation(raw, out string? fileToFocus);
			_ = OpenNewTab(loc, activate: !activatedFirst, selectChildFullPath: fileToFocus);
			activatedFirst = true;
		}
	}

	internal void RefreshWelcomePageData() {
		WelcomeRecentLocations.Clear();
		IReadOnlyList<RecentVisitedLocationEntry> recentEntries = RecentVisitedLocationsService.Instance.GetSnapshot();
		int recentLimit = Math.Min(recentEntries.Count, 8);
		DateTime nowUtc = DateTime.UtcNow;
		for (int i = 0; i < recentLimit; i++) {
			RecentVisitedLocationEntry entry = recentEntries[i];
			if (string.IsNullOrWhiteSpace(entry.NormalizedPath)) {
				continue;
			}
			string? parent = Path.GetDirectoryName(entry.NormalizedPath.TrimEnd('\\'));
			string parentText = string.IsNullOrWhiteSpace(parent)
				|| string.Equals(parent, entry.DisplayName, StringComparison.OrdinalIgnoreCase)
				? string.Empty
				: parent;
			string relativeTime = RecentVisitedLocationsService.FormatRelativeVisitedTime(entry.LastVisitedUtcTicks, nowUtc);
			WelcomeRecentLocations.Add(new WelcomeRecentItemViewModel(
				NormalizedPath: entry.NormalizedPath,
				DisplayName: entry.DisplayName,
				ParentPathText: parentText,
				RelativeTimeText: relativeTime
			));
		}

		WelcomeQuickAccessItems.Clear();
		IReadOnlyList<QuickAccessItemModel> qaItems = QuickAccessService.Instance.GetItems();
		int qaLimit = Math.Min(qaItems.Count, 10);
		for (int i = 0; i < qaLimit; i++) {
			QuickAccessItemModel qa = qaItems[i];
			if (qa is null || string.IsNullOrWhiteSpace(qa.Path)) {
				continue;
			}
			string title = string.IsNullOrWhiteSpace(qa.Title)
				? RecentVisitedLocationsService.ResolveDisplayName(qa.Path)
				: qa.Title;
			WelcomeQuickAccessItems.Add(new WelcomeQuickAccessItemViewModel(title, qa.Path, qa.Icon));
		}

		WelcomeWorkspaces.Clear();
		List<TabWorkspaceSnapshotModel> workspaces = AppSettingsService.Instance.Model.SavedTabWorkspaces;
		for (int i = 0; i < workspaces.Count; i++) {
			TabWorkspaceSnapshotModel ws = workspaces[i];
			if (ws is null || ws.Tabs.Count == 0 || string.IsNullOrWhiteSpace(ws.Name)) {
				continue;
			}
			WelcomeWorkspaces.Add(new WelcomeWorkspaceItemViewModel(ws, ws.Name, ws.Tabs.Count));
		}

		RaisePropertyChanged(nameof(WelcomeRecentSectionVisibility));
		RaisePropertyChanged(nameof(WelcomeQuickAccessSectionVisibility));
		RaisePropertyChanged(nameof(WelcomeWorkspacesSectionVisibility));
		RaisePropertyChanged(nameof(WelcomeRestoreTabVisibility));
		RaisePropertyChanged(nameof(WelcomeRestoreTabLabel));
	}

	private void EnterNoOpenTabsState(ExplorerTabViewModel? outgoingTab = null) {
		CancelInlineRenameRequested?.Invoke();
		if (outgoingTab is not null) {
			if (IsIndependentTreePerTab && !sharedTreeController.ThisPcRoot.ChildrenLoaded) {
				sharedTreeController.SeedTopLevelFrom(outgoingTab.TreeController);
			}
			DetachActiveTabSubscriptions(outgoingTab);
		}

		ActiveTab = null;
		CurrentTabTitle = string.Empty;
		CurrentLocation = ExplorerLocation.ThisPc;
		CurrentEntries = [];
		CurrentGroupSections = [];
		ActiveSelectionModel = fallbackSelectionModel;
		IsErrorState = false;
		EmptyMessage = string.Empty;
		CurrentGitSnapshot = GitRepositorySnapshot.NotARepository;
		StatusSummaryText = AppStrings.Welcome_NoOpenTabs;
		SelectionSummaryText = string.Empty;
		StatusMetricsText = string.Empty;
		IsSearchWorkbenchExpanded = false;
		RefreshContextBanner();
		RefreshWelcomePageData();

		RaisePropertyChanged(nameof(TreeController));
		RaiseActiveTabPresenceChanged();
		RaiseFolderViewRuleStatusChanged();
		UpdateNavigationCommandStates();
		RaiseCommandBarContextualStateChanged();
		PreviewPaneLayoutChanged?.Invoke();
	}

	private void RaiseActiveTabPresenceChanged() {
		RaisePropertyChanged(nameof(HasActiveTab));
		RaisePropertyChanged(nameof(ActiveTabChromeVisibility));
		RaisePropertyChanged(nameof(WelcomePageVisibility));
		RaisePropertyChanged(nameof(DetailsViewVisibility));
		RaisePropertyChanged(nameof(ThumbnailsViewVisibility));
		RaisePropertyChanged(nameof(WaterfallViewVisibility));
		RaisePropertyChanged(nameof(ThisPcViewVisibility));
		RaisePropertyChanged(nameof(GitWorkbenchVisibility));
		RaisePropertyChanged(nameof(PluginTabVisibility));
		RaisePropertyChanged(nameof(IsFullCanvasWorkbenchTab));
		RaisePropertyChanged(nameof(EmptyOverlayVisibility));
		RaisePropertyChanged(nameof(CanModifyCurrentDirectory));
		RaisePropertyChanged(nameof(TitleName));
	}

	internal void RefreshTabCloseButtonsVisibility() {
		int liveCount = 0;
		ExplorerTabViewModel? soleLive = null;
		for (int i = 0; i < Tabs.Count; i++) {
			ExplorerTabViewModel t = Tabs[i];
			if (!t.IsClosing) {
				liveCount++;
				soleLive = t;
			}
		}

		bool hideSoleBlankThisPcClose = liveCount == 1
			&& AppSettingsService.Instance.Model.LastTabCloseBehavior == LastTabCloseBehavior.ResetToThisPc
			&& soleLive is not null
			&& !soleLive.IsLocked
			&& IsBlankThisPcTab(soleLive);

		for (int i = 0; i < Tabs.Count; i++) {
			ExplorerTabViewModel t = Tabs[i];
			t.IsCloseButtonVisible = !(hideSoleBlankThisPcClose && ReferenceEquals(t, soleLive));
		}
	}
}
