using SimpleFileExplorer.Framework.Mvvm;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;

namespace SimpleFileExplorer.ViewModels;

public enum GitActiveOperationKind : byte {
	None = 0,
	Refreshing = 1,
	Fetching = 2,
	Pulling = 3,
	Pushing = 4,
	Committing = 5,
	Staging = 6,
	Checkout = 7,
	Stashing = 8,
	Initializing = 9,
}

public sealed class GitCommitRowViewModel {
	public bool IsWorktreeRow { get; }
	public GitCommitInfo? Commit { get; }

	public string Subject { get; }
	public string AuthorName { get; }
	public string ShortHash { get; }
	public string TimeText { get; }
	public IReadOnlyList<GitRefTag> RefTags { get; }
	public GitCommitGraphNodeLayout? GraphLayout => Commit?.GraphLayout;
	public bool HasRefTags => RefTags.Count > 0;
	public Visibility RefTagsVisibility => RefTags.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
	public Visibility WorktreeBadgeVisibility => IsWorktreeRow ? Visibility.Visible : Visibility.Collapsed;

	public GitCommitRowViewModel(string worktreeSummary, int changedCount) {
		IsWorktreeRow = true;
		Subject = worktreeSummary;
		AuthorName = AppStrings.GitUi_WorkingTree;
		ShortHash = changedCount > 0 ? LocalizationManager.FormatText(AppStrings.GitUi_FilesCountShortFormat, changedCount) : string.Empty;
		TimeText = AppStrings.GitUi_WorkingTree;
		RefTags = [];
	}

	public GitCommitRowViewModel(GitCommitInfo commit) {
		IsWorktreeRow = false;
		Commit = commit;
		Subject = commit.Subject;
		AuthorName = commit.AuthorName;
		ShortHash = commit.ShortHash;
		TimeText = commit.AuthorTime == DateTimeOffset.MinValue
			? string.Empty
			: FormatRelativeOrShortTime(commit.AuthorTime);
		RefTags = commit.RefTags;
	}

	private static string FormatRelativeOrShortTime(DateTimeOffset dt) {
		DateTimeOffset now = DateTimeOffset.Now;
		TimeSpan diff = now - dt;
		if (diff.TotalMinutes < 1.0) {
			return AppStrings.RecentTime_JustNow;
		}
		if (diff.TotalHours < 1.0) {
			return LocalizationManager.FormatText(AppStrings.RecentTime_MinutesAgoFormat, (int)diff.TotalMinutes);
		}
		if (dt.Date == now.Date) {
			return dt.ToString("HH:mm");
		}
		if (dt.Year == now.Year) {
			return dt.ToString("MM-dd HH:mm");
		}
		return dt.ToString("yyyy-MM-dd");
	}
}

public sealed class GitWorkbenchFileItemViewModel {
	public GitWorkingFileChange? WorkingChange { get; }
	public GitCommitFileChange? CommitChange { get; }
	public bool IsWorkingChange => WorkingChange is not null;

	public string FileName { get; }
	public string RelativePath { get; }
	public string StatusCodeText { get; }
	public GitEntryBadgeKind BadgeKind { get; }
	public bool IsStaged => WorkingChange?.StageArea == GitChangeStageArea.Staged;
	public string StageGroupHeaderText { get; }
	public Visibility StageGroupHeaderVisibility => string.IsNullOrEmpty(StageGroupHeaderText) ? Visibility.Collapsed : Visibility.Visible;

	public Visibility StageButtonVisibility => IsWorkingChange && !IsStaged ? Visibility.Visible : Visibility.Collapsed;
	public Visibility DiscardButtonVisibility => IsWorkingChange && !IsStaged ? Visibility.Visible : Visibility.Collapsed;
	public Visibility UnstageButtonVisibility => IsWorkingChange && IsStaged ? Visibility.Visible : Visibility.Collapsed;

	public GitWorkbenchFileItemViewModel(GitWorkingFileChange workingChange, string stageGroupHeaderText = "") {
		WorkingChange = workingChange;
		FileName = workingChange.FileName;
		RelativePath = workingChange.RelativePath;
		StatusCodeText = workingChange.StatusCodeText;
		BadgeKind = workingChange.BadgeKind;
		StageGroupHeaderText = stageGroupHeaderText;
	}

	public GitWorkbenchFileItemViewModel(GitCommitFileChange commitChange) {
		CommitChange = commitChange;
		FileName = commitChange.FileName;
		RelativePath = commitChange.RelativePath;
		StatusCodeText = commitChange.StatusCode;
		BadgeKind = commitChange.BadgeKind;
		StageGroupHeaderText = string.Empty;
	}
}

/// <summary>
/// 独立 git:// 提交树工作台视图模型：
/// 左侧显示彩色分支拓扑泳道图与置顶工作区变更节点，右侧显示改动文件、提交说明与复用 M25 语法高亮的 Inline / Side-by-Side Diff。
/// </summary>
public sealed class GitWorkbenchViewModel : BindableBase, IDisposable {
	private CancellationTokenSource? loadCts;
	private CancellationTokenSource? detailCts;
	private CancellationTokenSource? diffCts;
	private CancellationTokenSource? mutationCts;
	private Func<string, bool>? confirmActionCallback;
	private Action<string>? statusCallback;
	private Action<string>? openFolderCallback;
	private int currentDiffBlockCursor = -1;
	private bool isLoadingSnapshot;
	private bool hasStatusLoadError;

	public string RepositoryRoot { get; private set; } = string.Empty;

	public string RepositoryName => string.IsNullOrEmpty(RepositoryRoot)
		? "Git"
		: Path.GetFileName(RepositoryRoot.TrimEnd('\\'));

	public string? FilterRelativePath {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(FilterRelativePath))) {
				RaisePropertyChanged(nameof(FilterBannerVisibility));
				RaisePropertyChanged(nameof(FilterBannerText));
			}
		}
	}

	public Visibility FilterBannerVisibility => string.IsNullOrWhiteSpace(FilterRelativePath) ? Visibility.Collapsed : Visibility.Visible;
	public string FilterBannerText => string.IsNullOrWhiteSpace(FilterRelativePath) ? string.Empty : LocalizationManager.FormatText(AppStrings.GitUi_FileHistoryFilterFormat, FilterRelativePath);

	public string BranchName { get; private set => SetProperty(ref field, value ?? "HEAD", nameof(BranchName)); } = "HEAD";

	public int AheadCount {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(AheadCount))) {
				RaisePropertyChanged(nameof(PushButtonLabel));
				RaisePropertyChanged(nameof(PushBadgeText));
				RaisePropertyChanged(nameof(HasAheadCount));
				RaisePropertyChanged(nameof(PushBadgeVisibility));
			}
		}
	}

	public int BehindCount {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(BehindCount))) {
				RaisePropertyChanged(nameof(PullButtonLabel));
				RaisePropertyChanged(nameof(PullBadgeText));
				RaisePropertyChanged(nameof(HasBehindCount));
				RaisePropertyChanged(nameof(PullBadgeVisibility));
			}
		}
	}

	public int StagedCount {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(StagedCount))) {
				RaisePropertyChanged(nameof(CommitButtonEnabled));
				RaisePropertyChanged(nameof(UnstageAllVisibility));
			}
		}
	}

	public int UnstagedCount {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(UnstagedCount))) {
				RaisePropertyChanged(nameof(StageAllVisibility));
			}
		}
	}

	public int TotalChangedCount => StagedCount + UnstagedCount;
	public string FetchButtonLabel => IsFetching ? AppStrings.GitUi_Fetching : AppStrings.GitUi_Fetch;
	public string PullButtonLabel => IsPulling ? AppStrings.GitUi_Pulling : AppStrings.GitUi_Pull;
	public string PushButtonLabel => IsPushing ? AppStrings.GitUi_Pushing : AppStrings.GitUi_Push;
	public string CommitButtonLabel => IsCommitting ? AppStrings.GitUi_Committing : AppStrings.GitUi_Commit;
	public string PullBadgeText => BehindCount > 0 ? BehindCount.ToString() : string.Empty;
	public string PushBadgeText => AheadCount > 0 ? AheadCount.ToString() : string.Empty;
	public bool HasBehindCount => BehindCount > 0;
	public bool HasAheadCount => AheadCount > 0;
	public Visibility PullBadgeVisibility => BehindCount > 0 && !IsPulling ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PushBadgeVisibility => AheadCount > 0 && !IsPushing ? Visibility.Visible : Visibility.Collapsed;
	public string StashBadgeText => Stashes.Count > 0 ? Stashes.Count.ToString() : string.Empty;
	public Visibility StashBadgeVisibility => Stashes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
	public Visibility StageAllVisibility => UnstagedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
	public Visibility UnstageAllVisibility => StagedCount > 0 ? Visibility.Visible : Visibility.Collapsed;

	public string SearchKeyword { get; set => SetProperty(ref field, value ?? string.Empty, nameof(SearchKeyword)); } = string.Empty;

	public string CommitMessage {
		get;
		set {
			if (SetProperty(ref field, value, nameof(CommitMessage))) {
				RaisePropertyChanged(nameof(CommitButtonEnabled));
				CommitCommand.RaiseCanExecuteChanged();
			}
		}
	} = string.Empty;

	public string NewBranchName { get; set => SetProperty(ref field, value ?? string.Empty, nameof(NewBranchName)); } = string.Empty;

	public string StashMessage { get; set => SetProperty(ref field, value ?? string.Empty, nameof(StashMessage)); } = string.Empty;

	public bool IsBusy {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(IsBusy))) {
				RaiseRepositoryOperationStates();
			}
		}
	}

	public bool IsRefreshing {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(IsRefreshing))) {
				RaiseRepositoryOperationStates();
				RaisePropertyChanged(nameof(EmptyCommitListVisibility));
			}
		}
	}

	public GitActiveOperationKind ActiveOperation {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(ActiveOperation))) {
				RaisePropertyChanged(nameof(IsFetching));
				RaisePropertyChanged(nameof(IsPulling));
				RaisePropertyChanged(nameof(IsPushing));
				RaisePropertyChanged(nameof(IsCommitting));
				RaisePropertyChanged(nameof(IsRefreshingActive));
				RaisePropertyChanged(nameof(FetchButtonLabel));
				RaisePropertyChanged(nameof(PullButtonLabel));
				RaisePropertyChanged(nameof(PushButtonLabel));
				RaisePropertyChanged(nameof(CommitButtonLabel));
				RaisePropertyChanged(nameof(PullBadgeVisibility));
				RaisePropertyChanged(nameof(PushBadgeVisibility));
				RaisePropertyChanged(nameof(CanCancelActiveOperation));
				RaisePropertyChanged(nameof(CancelOperationVisibility));
				CancelActiveOperationCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public bool IsOperationInProgress => IsBusy || IsRefreshing;
	public Visibility ProgressBarVisibility => IsOperationInProgress ? Visibility.Visible : Visibility.Collapsed;
	public bool IsFetching => ActiveOperation == GitActiveOperationKind.Fetching;
	public bool IsPulling => ActiveOperation == GitActiveOperationKind.Pulling;
	public bool IsPushing => ActiveOperation == GitActiveOperationKind.Pushing;
	public bool IsCommitting => ActiveOperation == GitActiveOperationKind.Committing;
	public bool IsRefreshingActive => ActiveOperation == GitActiveOperationKind.Refreshing;
	public bool CanCancelActiveOperation => ActiveOperation is GitActiveOperationKind.Fetching or GitActiveOperationKind.Pulling or GitActiveOperationKind.Pushing;
	public Visibility CancelOperationVisibility => CanCancelActiveOperation ? Visibility.Visible : Visibility.Collapsed;

	public bool CanOperateRepository => !IsBusy && !IsRefreshing && !hasStatusLoadError;
	public bool CanRefreshRepository => !IsBusy && !IsRefreshing && !string.IsNullOrWhiteSpace(RepositoryRoot);

	public bool CommitButtonEnabled => CanOperateRepository && StagedCount > 0 && !string.IsNullOrWhiteSpace(CommitMessage);
	public Visibility EmptyCommitListVisibility => !IsRefreshing && !hasStatusLoadError && CommitRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
	public string EmptyCommitListText => !string.IsNullOrWhiteSpace(SearchKeyword)
		? AppStrings.GitUi_NoMatchingCommits
		: (!string.IsNullOrWhiteSpace(FilterRelativePath) ? AppStrings.GitUi_FileNoCommitHistory : AppStrings.GitUi_NoCommitsYet);

	public bool IsSideBySideDiffMode {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsSideBySideDiffMode))) {
				RaisePropertyChanged(nameof(InlineDiffActive));
				currentDiffBlockCursor = -1;
			}
		}
	}

	public bool InlineDiffActive => !IsSideBySideDiffMode;

	public bool IgnoreWhitespaceDiff {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IgnoreWhitespaceDiff))) {
				_ = LoadSelectedFileDiffAsync(SelectedFile);
			}
		}
	}

	public string StatusMessage { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(StatusMessage)); } = string.Empty;

	public string ErrorMessage {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(ErrorMessage))) {
				RaisePropertyChanged(nameof(ErrorMessageVisibility));
			}
		}
	} = string.Empty;

	public Visibility ErrorMessageVisibility => string.IsNullOrEmpty(ErrorMessage) ? Visibility.Collapsed : Visibility.Visible;

	public ObservableCollection<GitCommitRowViewModel> CommitRows { get; } = [];
	public ObservableCollection<GitWorkbenchFileItemViewModel> SelectedRowFiles { get; } = [];
	public ObservableCollection<GitBranchInfo> Branches { get; } = [];
	public ObservableCollection<GitStashEntry> Stashes { get; } = [];

	public Visibility EmptyStashesVisibility => Stashes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

	public GitCommitRowViewModel? SelectedCommitRow {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SelectedCommitRow))) {
				RaisePropertyChanged(nameof(IsWorktreeSelected));
				RaisePropertyChanged(nameof(WorktreeActionBarVisibility));
				RaisePropertyChanged(nameof(CommitDetailHeaderVisibility));
				if (!isLoadingSnapshot) {
					_ = LoadSelectedRowDetailAsync(value);
				}
			}
		}
	}

	public bool IsWorktreeSelected => SelectedCommitRow?.IsWorktreeRow == true;
	public Visibility WorktreeActionBarVisibility => IsWorktreeSelected ? Visibility.Visible : Visibility.Collapsed;
	public Visibility CommitDetailHeaderVisibility => SelectedCommitRow is { IsWorktreeRow: false } ? Visibility.Visible : Visibility.Collapsed;

	public string SelectedCommitDetailTitle { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(SelectedCommitDetailTitle)); } = string.Empty;

	public string SelectedCommitDetailMeta { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(SelectedCommitDetailMeta)); } = string.Empty;

	public string SelectedCommitFullMessage { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(SelectedCommitFullMessage)); } = string.Empty;

	public GitWorkbenchFileItemViewModel? SelectedFile {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SelectedFile))) {
				currentDiffBlockCursor = -1;
				_ = LoadSelectedFileDiffAsync(value);
			}
		}
	}

	public GitDiffDocument ActiveDiff {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(ActiveDiff))) {
				RaisePropertyChanged(nameof(DiffStatsText));
				RaisePropertyChanged(nameof(DiffAddedText));
				RaisePropertyChanged(nameof(DiffDeletedText));
				RaisePropertyChanged(nameof(HasDiffBlocks));
			}
		}
	} = GitDiffDocument.Empty;

	public string DiffStatsText => ActiveDiff.AddedLineCount > 0 || ActiveDiff.DeletedLineCount > 0
		? $"+{ActiveDiff.AddedLineCount} -{ActiveDiff.DeletedLineCount}"
		: string.Empty;

	public string DiffAddedText => ActiveDiff.AddedLineCount > 0 ? $"+{ActiveDiff.AddedLineCount}" : string.Empty;

	public string DiffDeletedText => ActiveDiff.DeletedLineCount > 0 ? $"-{ActiveDiff.DeletedLineCount}" : string.Empty;

	public bool HasDiffBlocks => GetActiveDiffBlocks().Count > 0;

	public event Action<int>? ScrollDiffToRowRequested;

	public IDelegateCommand RefreshCommand => field ??= new DelegateCommand(() => _ = RefreshAsync(), () => CanRefreshRepository);
	public IDelegateCommand FetchCommand => field ??= new DelegateCommand(() => _ = RunMutationAsync(GitActiveOperationKind.Fetching, ct => GitWorkbenchService.Instance.FetchAsync(RepositoryRoot, ct)), () => CanOperateRepository);
	public IDelegateCommand PullCommand => field ??= new DelegateCommand(() => _ = RunMutationAsync(GitActiveOperationKind.Pulling, ct => GitWorkbenchService.Instance.PullAsync(RepositoryRoot, ct)), () => CanOperateRepository);
	public IDelegateCommand PushCommand => field ??= new DelegateCommand(() => _ = RunMutationAsync(GitActiveOperationKind.Pushing, ct => GitWorkbenchService.Instance.PushAsync(RepositoryRoot, ct)), () => CanOperateRepository);
	public IDelegateCommand CancelActiveOperationCommand => field ??= new DelegateCommand(CancelActiveOperation, () => CanCancelActiveOperation);
	public IDelegateCommand StageAllCommand => field ??= new DelegateCommand(() => _ = RunMutationAsync(GitActiveOperationKind.Staging, ct => GitWorkbenchService.Instance.StageAllAsync(RepositoryRoot, ct)), () => CanOperateRepository);
	public IDelegateCommand UnstageAllCommand => field ??= new DelegateCommand(() => _ = RunMutationAsync(GitActiveOperationKind.Staging, ct => GitWorkbenchService.Instance.UnstageAllAsync(RepositoryRoot, ct)), () => CanOperateRepository);
	public IDelegateCommand CommitCommand => field ??= new DelegateCommand(() => _ = CommitAsync(), () => CommitButtonEnabled);
	public IDelegateCommand SetInlineDiffCommand => field ??= new DelegateCommand(() => IsSideBySideDiffMode = false);
	public IDelegateCommand SetSideBySideDiffCommand => field ??= new DelegateCommand(() => IsSideBySideDiffMode = true);
	public IDelegateCommand NextDiffBlockCommand => field ??= new DelegateCommand(() => NavigateDiffBlock(1));
	public IDelegateCommand PrevDiffBlockCommand => field ??= new DelegateCommand(() => NavigateDiffBlock(-1));
	public IDelegateCommand ClearFileFilterCommand => field ??= new DelegateCommand(() => {
		FilterRelativePath = null;
		_ = RefreshAsync();
	});
	public IDelegateCommand OpenRepoFolderCommand => field ??= new DelegateCommand(() => {
		if (!string.IsNullOrEmpty(RepositoryRoot)) {
			openFolderCallback?.Invoke(RepositoryRoot);
		}
	});
	public IDelegateCommand SearchCommitsCommand => field ??= new DelegateCommand(() => _ = RefreshAsync(), () => CanOperateRepository);
	public IDelegateCommand CreateBranchCommand => field ??= new DelegateCommand(() => _ = CreateAndCheckoutBranchAsync(), () => CanOperateRepository);
	public IDelegateCommand StashPushCommand => field ??= new DelegateCommand(() => _ = StashPushAsync(), () => CanOperateRepository);

	public void CancelActiveOperation() {
		CancellationTokenSource? cts = Volatile.Read(ref mutationCts);
		if (cts is not null) {
			try {
				cts.Cancel();
			} catch (ObjectDisposedException) {
			}
		}
	}

	private void RaiseRepositoryOperationStates() {
		RaisePropertyChanged(nameof(IsOperationInProgress));
		RaisePropertyChanged(nameof(ProgressBarVisibility));
		RaisePropertyChanged(nameof(CanOperateRepository));
		RaisePropertyChanged(nameof(CanRefreshRepository));
		RaisePropertyChanged(nameof(CommitButtonEnabled));
		RefreshCommand.RaiseCanExecuteChanged();
		FetchCommand.RaiseCanExecuteChanged();
		PullCommand.RaiseCanExecuteChanged();
		PushCommand.RaiseCanExecuteChanged();
		CancelActiveOperationCommand.RaiseCanExecuteChanged();
		StageAllCommand.RaiseCanExecuteChanged();
		UnstageAllCommand.RaiseCanExecuteChanged();
		CommitCommand.RaiseCanExecuteChanged();
		SearchCommitsCommand.RaiseCanExecuteChanged();
		CreateBranchCommand.RaiseCanExecuteChanged();
		StashPushCommand.RaiseCanExecuteChanged();
	}

	public GitWorkbenchViewModel() {
	}

	public void AttachHandlers(
		Func<string, bool> onConfirmAction,
		Action<string> onStatusMessage,
		Action<string> onOpenFolder
	) {
		confirmActionCallback = onConfirmAction;
		statusCallback = onStatusMessage;
		openFolderCallback = onOpenFolder;
	}

	public async Task LoadRepositoryAsync(string repoRoot, string? filterRelativePath = null) {
		RepositoryRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		FilterRelativePath = string.IsNullOrWhiteSpace(filterRelativePath) ? null : filterRelativePath.Replace('\\', '/');
		RaisePropertyChanged(nameof(RepositoryName));
		await RefreshAsync();
	}

	public async Task RefreshAsync() {
		if (string.IsNullOrWhiteSpace(RepositoryRoot)) {
			return;
		}
		CancellationTokenSource cts = new();
		CancellationToken token = cts.Token;
		Interlocked.Exchange(ref loadCts, cts)?.Cancel();

		string root = RepositoryRoot;
		string? fileFilter = FilterRelativePath;
		string? keyword = string.IsNullOrWhiteSpace(SearchKeyword) ? null : SearchKeyword.Trim();

		isLoadingSnapshot = true;
		IsRefreshing = true;
		if (!IsBusy) {
			ActiveOperation = GitActiveOperationKind.Refreshing;
		}
		try {
			Task<GitWorkingTreeStatus> statusTask = GitWorkbenchService.Instance.QueryWorkingTreeStatusAsync(root, token);
			Task<IReadOnlyList<GitCommitInfo>> logTask = GitWorkbenchService.Instance.QueryCommitLogAsync(root, 300, fileFilter, keyword, token);
			Task<IReadOnlyList<GitBranchInfo>> branchTask = GitWorkbenchService.Instance.QueryBranchesAsync(root, token);
			Task<IReadOnlyList<GitStashEntry>> stashTask = GitWorkbenchService.Instance.QueryStashesAsync(root, token);

			await Task.WhenAll(statusTask, logTask, branchTask, stashTask);
			if (token.IsCancellationRequested) {
				return;
			}

			GitWorkingTreeStatus status = statusTask.Result;
			IReadOnlyList<GitCommitInfo> commits = logTask.Result;
			IReadOnlyList<GitBranchInfo> branches = branchTask.Result;
			IReadOnlyList<GitStashEntry> stashes = stashTask.Result;

			BranchName = status.BranchName;
			AheadCount = status.AheadCount;
			BehindCount = status.BehindCount;
			StagedCount = status.StagedChanges.Count;
			UnstagedCount = status.UnstagedChanges.Count;
			hasStatusLoadError = !string.IsNullOrEmpty(status.ErrorMessage);
			ErrorMessage = status.ErrorMessage ?? string.Empty;
			RaiseRepositoryOperationStates();

			Branches.Clear();
			foreach (GitBranchInfo b in branches) {
				Branches.Add(b);
			}

			Stashes.Clear();
			foreach (GitStashEntry s in stashes) {
				Stashes.Add(s);
			}
			RaisePropertyChanged(nameof(EmptyStashesVisibility));
			RaisePropertyChanged(nameof(StashBadgeText));
			RaisePropertyChanged(nameof(StashBadgeVisibility));

			string? prevHash = SelectedCommitRow?.Commit?.Hash;
			bool prevWasWorktree = SelectedCommitRow?.IsWorktreeRow == true;
			bool hadWorktreeBefore = CommitRows.Count > 0 && CommitRows[0].IsWorktreeRow;
			bool prevWasDefaultHead = !hadWorktreeBefore && CommitRows.Count > 0 && ReferenceEquals(SelectedCommitRow, CommitRows[0]);

			CommitRows.Clear();
			if (!hasStatusLoadError && string.IsNullOrEmpty(fileFilter) && string.IsNullOrEmpty(keyword) && status.TotalChangedCount > 0) {
				CommitRows.Add(new GitCommitRowViewModel(AppStrings.GitUi_UncommittedChanges, status.TotalChangedCount));
			}

			foreach (GitCommitInfo c in commits) {
				CommitRows.Add(new GitCommitRowViewModel(c));
			}
			RaisePropertyChanged(nameof(EmptyCommitListVisibility));
			RaisePropertyChanged(nameof(EmptyCommitListText));

			GitCommitRowViewModel? target = null;
			if ((prevWasWorktree || prevWasDefaultHead) && CommitRows.Count > 0 && CommitRows[0].IsWorktreeRow) {
				target = CommitRows[0];
			} else if (!string.IsNullOrEmpty(prevHash)) {
				foreach (GitCommitRowViewModel row in CommitRows) {
					if (string.Equals(row.Commit?.Hash, prevHash, StringComparison.OrdinalIgnoreCase)) {
						target = row;
						break;
					}
				}
			}
			if (target is null && CommitRows.Count > 0) {
				target = CommitRows[0];
			}

			SelectedCommitRow = target;
			StatusMessage = hasStatusLoadError ? string.Empty : LocalizationManager.FormatText(AppStrings.GitUi_BranchCommitsStatusFormat, BranchName, commits.Count);
			RaisePropertyChanged(nameof(TotalChangedCount));
			await LoadSelectedRowDetailAsync(target, cachedWorkingStatus: status);
		} catch (OperationCanceledException) {
		} finally {
			if (ReferenceEquals(Volatile.Read(ref loadCts), cts)) {
				isLoadingSnapshot = false;
				IsRefreshing = false;
				if (!IsBusy && ActiveOperation == GitActiveOperationKind.Refreshing) {
					ActiveOperation = GitActiveOperationKind.None;
				}
				RaisePropertyChanged(nameof(EmptyCommitListVisibility));
			}
		}
	}

	private async Task LoadSelectedRowDetailAsync(GitCommitRowViewModel? row, GitWorkingTreeStatus? cachedWorkingStatus = null) {
		CancellationTokenSource cts = new();
		CancellationToken token = cts.Token;
		Interlocked.Exchange(ref detailCts, cts)?.Cancel();

		string? prevFileRel = SelectedFile?.RelativePath;
		SelectedRowFiles.Clear();
		if (row is null || string.IsNullOrWhiteSpace(RepositoryRoot)) {
			SelectedFile = null;
			SelectedCommitDetailTitle = hasStatusLoadError ? string.Empty : EmptyCommitListText;
			SelectedCommitDetailMeta = string.Empty;
			SelectedCommitFullMessage = string.Empty;
			ActiveDiff = hasStatusLoadError
				? GitDiffDocument.Empty
				: new GitDiffDocument(string.Empty, string.Empty, "plaintext", true, EmptyCommitListText, 0, 0, [], [], [], []);
			return;
		}

		try {
			if (row.IsWorktreeRow) {
				GitWorkingTreeStatus st = cachedWorkingStatus ?? await GitWorkbenchService.Instance.QueryWorkingTreeStatusAsync(RepositoryRoot, token);
				if (token.IsCancellationRequested) {
					return;
				}
				StagedCount = st.StagedChanges.Count;
				UnstagedCount = st.UnstagedChanges.Count;
				for (int i = 0; i < st.StagedChanges.Count; i++) {
					string header = i == 0 ? LocalizationManager.FormatText(AppStrings.GitUi_StagedHeaderFormat, st.StagedChanges.Count) : string.Empty;
					SelectedRowFiles.Add(new GitWorkbenchFileItemViewModel(st.StagedChanges[i], header));
				}
				for (int i = 0; i < st.UnstagedChanges.Count; i++) {
					string header = i == 0 ? LocalizationManager.FormatText(AppStrings.GitUi_UnstagedHeaderFormat, st.UnstagedChanges.Count) : string.Empty;
					SelectedRowFiles.Add(new GitWorkbenchFileItemViewModel(st.UnstagedChanges[i], header));
				}
				SelectedCommitDetailTitle = AppStrings.GitUi_UncommittedChanges;
				SelectedCommitDetailMeta = LocalizationManager.FormatText(AppStrings.GitUi_StagedUnstagedMetaFormat, StagedCount, UnstagedCount);
				SelectedCommitFullMessage = string.Empty;
			} else if (row.Commit is GitCommitInfo commit) {
				SelectedCommitDetailTitle = commit.Subject;
				SelectedCommitDetailMeta = $"{commit.ShortHash}  {commit.AuthorName} <{commit.AuthorEmail}>  {commit.AuthorTime:yyyy-MM-dd HH:mm}";
				GitCommitDetail detail = await GitWorkbenchService.Instance.QueryCommitDetailAsync(RepositoryRoot, commit.Hash, token);
				if (token.IsCancellationRequested) {
					return;
				}
				SelectedCommitFullMessage = detail.FullMessage;
				foreach (GitCommitFileChange fc in detail.ChangedFiles) {
					SelectedRowFiles.Add(new GitWorkbenchFileItemViewModel(fc));
				}
			}

			GitWorkbenchFileItemViewModel? toSelect = null;
			if (!string.IsNullOrEmpty(FilterRelativePath)) {
				foreach (GitWorkbenchFileItemViewModel f in SelectedRowFiles) {
					if (string.Equals(f.RelativePath.Replace('\\', '/'), FilterRelativePath, StringComparison.OrdinalIgnoreCase)) {
						toSelect = f;
						break;
					}
				}
			}
			if (toSelect is null && !string.IsNullOrEmpty(prevFileRel)) {
				foreach (GitWorkbenchFileItemViewModel f in SelectedRowFiles) {
					if (string.Equals(f.RelativePath, prevFileRel, StringComparison.OrdinalIgnoreCase)) {
						toSelect = f;
						break;
					}
				}
			}
			if (toSelect is null && SelectedRowFiles.Count > 0) {
				toSelect = SelectedRowFiles[0];
			}

			SelectedFile = toSelect;
			if (toSelect is null) {
				ActiveDiff = new GitDiffDocument(
					string.Empty,
					string.Empty,
					"plaintext",
					true,
					row.IsWorktreeRow ? AppStrings.GitUi_NoUncommittedChanges : AppStrings.GitUi_CommitNoFileChanges,
					0, 0, [], [], [], []
				);
			}
		} catch (OperationCanceledException) {
		}
	}

	private async Task LoadSelectedFileDiffAsync(GitWorkbenchFileItemViewModel? fileItem) {
		CancellationTokenSource cts = new();
		CancellationToken token = cts.Token;
		Interlocked.Exchange(ref diffCts, cts)?.Cancel();

		if (fileItem is null || string.IsNullOrWhiteSpace(RepositoryRoot)) {
			ActiveDiff = GitDiffDocument.Empty;
			return;
		}
		try {
			GitDiffDocument doc;
			if (fileItem.WorkingChange is GitWorkingFileChange wc) {
				doc = await GitWorkbenchService.Instance.BuildWorkingFileDiffAsync(RepositoryRoot, wc, IgnoreWhitespaceDiff, token);
			} else if (fileItem.CommitChange is GitCommitFileChange cc && SelectedCommitRow?.Commit is GitCommitInfo commit) {
				string? parentHash = commit.ParentHashes.Count > 0 ? commit.ParentHashes[0] : null;
				doc = await GitWorkbenchService.Instance.BuildCommitFileDiffAsync(RepositoryRoot, commit.Hash, parentHash, cc, IgnoreWhitespaceDiff, token);
			} else {
				doc = GitDiffDocument.Empty;
			}
			if (!token.IsCancellationRequested) {
				ActiveDiff = doc;
			}
		} catch (OperationCanceledException) {
		}
	}

	private IReadOnlyList<int> GetActiveDiffBlocks() =>
		IsSideBySideDiffMode ? ActiveDiff.SideBySideDiffBlockStarts : ActiveDiff.UnifiedDiffBlockStarts;

	private void NavigateDiffBlock(int delta) {
		IReadOnlyList<int> blocks = GetActiveDiffBlocks();
		if (blocks.Count == 0) {
			return;
		}
		currentDiffBlockCursor = (currentDiffBlockCursor + delta + blocks.Count) % blocks.Count;
		ScrollDiffToRowRequested?.Invoke(blocks[currentDiffBlockCursor]);
	}

	public Task StageFileAsync(GitWorkbenchFileItemViewModel item) =>
		item.WorkingChange is not null
			? RunMutationAsync(GitActiveOperationKind.Staging, ct => GitWorkbenchService.Instance.StageFilesAsync(RepositoryRoot, [item.RelativePath], ct))
			: Task.CompletedTask;

	public Task UnstageFileAsync(GitWorkbenchFileItemViewModel item) =>
		item.WorkingChange is not null
			? RunMutationAsync(GitActiveOperationKind.Staging, ct => GitWorkbenchService.Instance.UnstageFilesAsync(RepositoryRoot, [item.RelativePath], ct))
			: Task.CompletedTask;

	public async Task DiscardFileAsync(GitWorkbenchFileItemViewModel item) {
		if (item.WorkingChange is not GitWorkingFileChange wc) {
			return;
		}
		string msg = wc.BadgeKind == GitEntryBadgeKind.Untracked
			? LocalizationManager.FormatText(AppStrings.GitUi_ConfirmDeleteUntrackedFormat, wc.RelativePath)
			: LocalizationManager.FormatText(AppStrings.GitUi_ConfirmDiscardChangesFormat, wc.RelativePath);
		if (confirmActionCallback?.Invoke(msg) != true) {
			return;
		}
		_ = await RunMutationAsync(GitActiveOperationKind.Staging, ct => GitWorkbenchService.Instance.DiscardUnstagedAsync(RepositoryRoot, [wc], ct));
	}

	public Task CheckoutBranchAsync(GitBranchInfo branch) =>
		branch.IsCurrent
			? Task.CompletedTask
			: RunMutationAsync(GitActiveOperationKind.Checkout, ct => GitWorkbenchService.Instance.CheckoutBranchAsync(RepositoryRoot, branch.Name, createNew: false, ct));

	public async Task CreateAndCheckoutBranchAsync() {
		string name = NewBranchName.Trim();
		if (name.Length == 0) {
			return;
		}
		bool ok = await RunMutationAsync(GitActiveOperationKind.Checkout, ct => GitWorkbenchService.Instance.CheckoutBranchAsync(RepositoryRoot, name, createNew: true, ct));
		if (ok) {
			NewBranchName = string.Empty;
		}
	}

	public async Task StashPushAsync() {
		string? msg = string.IsNullOrWhiteSpace(StashMessage) ? null : StashMessage.Trim();
		bool ok = await RunMutationAsync(GitActiveOperationKind.Stashing, ct => GitWorkbenchService.Instance.StashPushAsync(RepositoryRoot, msg, ct));
		if (ok) {
			StashMessage = string.Empty;
		}
	}

	public Task StashApplyAsync(GitStashEntry entry, bool pop) =>
		RunMutationAsync(GitActiveOperationKind.Stashing, ct => GitWorkbenchService.Instance.StashApplyOrPopAsync(RepositoryRoot, entry.Index, pop, ct));

	public async Task StashDropAsync(GitStashEntry entry) {
		if (confirmActionCallback?.Invoke(LocalizationManager.FormatText(AppStrings.GitUi_ConfirmDropStashFormat, entry.Reference, entry.Message)) != true) {
			return;
		}
		_ = await RunMutationAsync(GitActiveOperationKind.Stashing, ct => GitWorkbenchService.Instance.StashDropAsync(RepositoryRoot, entry.Index, ct));
	}

	private async Task CommitAsync() {
		if (!CommitButtonEnabled) {
			return;
		}
		string msg = CommitMessage;
		bool ok = await RunMutationAsync(GitActiveOperationKind.Committing, ct => GitWorkbenchService.Instance.CommitAsync(RepositoryRoot, msg, ct));
		if (ok) {
			CommitMessage = string.Empty;
		}
	}

	internal async Task<bool> RunMutationAsync(GitActiveOperationKind opKind, Func<CancellationToken, Task<GitOperationResult>> action) {
		if (IsBusy) {
			return false;
		}
		CancellationTokenSource cts = new();
		CancellationToken token = cts.Token;
		Interlocked.Exchange(ref mutationCts, cts)?.Cancel();

		IsBusy = true;
		ActiveOperation = opKind;
		ErrorMessage = string.Empty;
		bool succeeded = false;
		try {
			GitOperationResult res = await action(token);
			if (token.IsCancellationRequested) {
				StatusMessage = AppStrings.GitUi_OperationCancelled;
				statusCallback?.Invoke(AppStrings.GitUi_OperationCancelled);
				return false;
			}
			if (res.Success) {
				if (!string.IsNullOrEmpty(res.Message)) {
					statusCallback?.Invoke(res.Message);
					StatusMessage = res.Message;
				}
				succeeded = true;
			} else {
				ErrorMessage = res.Message;
			}
		} catch (OperationCanceledException) {
			StatusMessage = AppStrings.GitUi_OperationCancelled;
			statusCallback?.Invoke(AppStrings.GitUi_OperationCancelled);
			return false;
		} finally {
			_ = Interlocked.CompareExchange(ref mutationCts, null, cts);
			cts.Dispose();
			IsBusy = false;
			ActiveOperation = GitActiveOperationKind.None;
		}

		if (succeeded) {
			await RefreshAsync();
		}
		return succeeded;
	}

	public void Dispose() {
		Interlocked.Exchange(ref loadCts, null)?.Cancel();
		Interlocked.Exchange(ref detailCts, null)?.Cancel();
		Interlocked.Exchange(ref diffCts, null)?.Cancel();
		Interlocked.Exchange(ref mutationCts, null)?.Cancel();
	}
}
