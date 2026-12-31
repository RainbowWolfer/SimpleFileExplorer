using DevExpress.Mvvm;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;

namespace SimpleFileExplorer.ViewModels;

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
		AuthorName = "工作区";
		ShortHash = changedCount > 0 ? $"{changedCount} 项" : "干净";
		TimeText = "未提交";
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
			return "刚刚";
		}
		if (diff.TotalHours < 1.0) {
			return $"{(int)diff.TotalMinutes} 分钟前";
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
		get => GetProperty(() => FilterRelativePath);
		private set {
			if (SetProperty(() => FilterRelativePath, value)) {
				RaisePropertyChanged(nameof(FilterBannerVisibility));
				RaisePropertyChanged(nameof(FilterBannerText));
			}
		}
	}

	public Visibility FilterBannerVisibility => string.IsNullOrWhiteSpace(FilterRelativePath) ? Visibility.Collapsed : Visibility.Visible;
	public string FilterBannerText => string.IsNullOrWhiteSpace(FilterRelativePath) ? string.Empty : $"仅显示文件历史：{FilterRelativePath}";

	public string BranchName {
		get => GetProperty(() => BranchName) ?? "HEAD";
		private set => SetProperty(() => BranchName, value);
	}

	public int AheadCount {
		get => GetProperty(() => AheadCount);
		private set {
			if (SetProperty(() => AheadCount, value)) {
				RaisePropertyChanged(nameof(PushButtonLabel));
			}
		}
	}

	public int BehindCount {
		get => GetProperty(() => BehindCount);
		private set {
			if (SetProperty(() => BehindCount, value)) {
				RaisePropertyChanged(nameof(PullButtonLabel));
			}
		}
	}

	public int StagedCount {
		get => GetProperty(() => StagedCount);
		private set {
			if (SetProperty(() => StagedCount, value)) {
				RaisePropertyChanged(nameof(CommitButtonEnabled));
				RaisePropertyChanged(nameof(UnstageAllVisibility));
			}
		}
	}

	public int UnstagedCount {
		get => GetProperty(() => UnstagedCount);
		private set {
			if (SetProperty(() => UnstagedCount, value)) {
				RaisePropertyChanged(nameof(StageAllVisibility));
			}
		}
	}

	public int TotalChangedCount => StagedCount + UnstagedCount;
	public string PushButtonLabel => AheadCount > 0 ? $"推送 {AheadCount}" : "推送";
	public string PullButtonLabel => BehindCount > 0 ? $"拉取 {BehindCount}" : "拉取";
	public Visibility StageAllVisibility => UnstagedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
	public Visibility UnstageAllVisibility => StagedCount > 0 ? Visibility.Visible : Visibility.Collapsed;

	public string SearchKeyword {
		get => GetProperty(() => SearchKeyword) ?? string.Empty;
		set => SetProperty(() => SearchKeyword, value);
	}

	public string CommitMessage {
		get => GetProperty(() => CommitMessage) ?? string.Empty;
		set {
			if (SetProperty(() => CommitMessage, value)) {
				RaisePropertyChanged(nameof(CommitButtonEnabled));
				CommitCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public string NewBranchName {
		get => GetProperty(() => NewBranchName) ?? string.Empty;
		set => SetProperty(() => NewBranchName, value);
	}

	public string StashMessage {
		get => GetProperty(() => StashMessage) ?? string.Empty;
		set => SetProperty(() => StashMessage, value);
	}

	public bool IsBusy {
		get => GetProperty(() => IsBusy);
		private set {
			if (SetProperty(() => IsBusy, value)) {
				RaiseRepositoryOperationStates();
			}
		}
	}

	public bool CanOperateRepository => !IsBusy && !hasStatusLoadError;

	public bool CommitButtonEnabled => CanOperateRepository && StagedCount > 0 && !string.IsNullOrWhiteSpace(CommitMessage);

	public bool IsSideBySideDiffMode {
		get => GetProperty(() => IsSideBySideDiffMode);
		set {
			if (SetProperty(() => IsSideBySideDiffMode, value)) {
				RaisePropertyChanged(nameof(InlineDiffActive));
				currentDiffBlockCursor = -1;
			}
		}
	}

	public bool InlineDiffActive => !IsSideBySideDiffMode;

	public bool IgnoreWhitespaceDiff {
		get => GetProperty(() => IgnoreWhitespaceDiff);
		set {
			if (SetProperty(() => IgnoreWhitespaceDiff, value)) {
				_ = LoadSelectedFileDiffAsync(SelectedFile);
			}
		}
	}

	public string StatusMessage {
		get => GetProperty(() => StatusMessage) ?? string.Empty;
		private set => SetProperty(() => StatusMessage, value);
	}

	public string ErrorMessage {
		get => GetProperty(() => ErrorMessage) ?? string.Empty;
		private set {
			if (SetProperty(() => ErrorMessage, value)) {
				RaisePropertyChanged(nameof(ErrorMessageVisibility));
			}
		}
	}

	public Visibility ErrorMessageVisibility => string.IsNullOrEmpty(ErrorMessage) ? Visibility.Collapsed : Visibility.Visible;

	public ObservableCollection<GitCommitRowViewModel> CommitRows { get; } = [];
	public ObservableCollection<GitWorkbenchFileItemViewModel> SelectedRowFiles { get; } = [];
	public ObservableCollection<GitBranchInfo> Branches { get; } = [];
	public ObservableCollection<GitStashEntry> Stashes { get; } = [];

	public Visibility EmptyStashesVisibility => Stashes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

	public GitCommitRowViewModel? SelectedCommitRow {
		get => GetProperty(() => SelectedCommitRow);
		set {
			if (SetProperty(() => SelectedCommitRow, value)) {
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

	public string SelectedCommitDetailTitle {
		get => GetProperty(() => SelectedCommitDetailTitle) ?? string.Empty;
		private set => SetProperty(() => SelectedCommitDetailTitle, value);
	}

	public string SelectedCommitDetailMeta {
		get => GetProperty(() => SelectedCommitDetailMeta) ?? string.Empty;
		private set => SetProperty(() => SelectedCommitDetailMeta, value);
	}

	public string SelectedCommitFullMessage {
		get => GetProperty(() => SelectedCommitFullMessage) ?? string.Empty;
		private set => SetProperty(() => SelectedCommitFullMessage, value);
	}

	public GitWorkbenchFileItemViewModel? SelectedFile {
		get => GetProperty(() => SelectedFile);
		set {
			if (SetProperty(() => SelectedFile, value)) {
				currentDiffBlockCursor = -1;
				_ = LoadSelectedFileDiffAsync(value);
			}
		}
	}

	public GitDiffDocument ActiveDiff {
		get => GetProperty(() => ActiveDiff) ?? GitDiffDocument.Empty;
		private set {
			if (SetProperty(() => ActiveDiff, value)) {
				RaisePropertyChanged(nameof(DiffStatsText));
				RaisePropertyChanged(nameof(DiffAddedText));
				RaisePropertyChanged(nameof(DiffDeletedText));
				RaisePropertyChanged(nameof(HasDiffBlocks));
			}
		}
	}

	public string DiffStatsText => ActiveDiff.AddedLineCount > 0 || ActiveDiff.DeletedLineCount > 0
		? $"+{ActiveDiff.AddedLineCount} -{ActiveDiff.DeletedLineCount}"
		: string.Empty;

	public string DiffAddedText => ActiveDiff.AddedLineCount > 0 ? $"+{ActiveDiff.AddedLineCount}" : string.Empty;

	public string DiffDeletedText => ActiveDiff.DeletedLineCount > 0 ? $"-{ActiveDiff.DeletedLineCount}" : string.Empty;

	public bool HasDiffBlocks => GetActiveDiffBlocks().Count > 0;

	public event Action<int>? ScrollDiffToRowRequested;

	public IDelegateCommand RefreshCommand => field ??= new DelegateCommand(() => _ = RefreshAsync());
	public IDelegateCommand FetchCommand => field ??= new DelegateCommand(() => _ = RunMutationAsync(() => GitWorkbenchService.Instance.FetchAsync(RepositoryRoot)), () => CanOperateRepository);
	public IDelegateCommand PullCommand => field ??= new DelegateCommand(() => _ = RunMutationAsync(() => GitWorkbenchService.Instance.PullAsync(RepositoryRoot)), () => CanOperateRepository);
	public IDelegateCommand PushCommand => field ??= new DelegateCommand(() => _ = RunMutationAsync(() => GitWorkbenchService.Instance.PushAsync(RepositoryRoot)), () => CanOperateRepository);
	public IDelegateCommand StageAllCommand => field ??= new DelegateCommand(() => _ = RunMutationAsync(() => GitWorkbenchService.Instance.StageAllAsync(RepositoryRoot)), () => CanOperateRepository);
	public IDelegateCommand UnstageAllCommand => field ??= new DelegateCommand(() => _ = RunMutationAsync(() => GitWorkbenchService.Instance.UnstageAllAsync(RepositoryRoot)), () => CanOperateRepository);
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

	private void RaiseRepositoryOperationStates() {
		RaisePropertyChanged(nameof(CanOperateRepository));
		RaisePropertyChanged(nameof(CommitButtonEnabled));
		FetchCommand.RaiseCanExecuteChanged();
		PullCommand.RaiseCanExecuteChanged();
		PushCommand.RaiseCanExecuteChanged();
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

			string? prevHash = SelectedCommitRow?.Commit?.Hash;
			bool prevWasWorktree = SelectedCommitRow?.IsWorktreeRow == true;

			CommitRows.Clear();
			if (!hasStatusLoadError && string.IsNullOrEmpty(fileFilter) && string.IsNullOrEmpty(keyword)) {
				string wtTitle = status.TotalChangedCount > 0
					? $"工作区变更 ({status.TotalChangedCount} 个未提交文件)"
					: "工作区干净";
				CommitRows.Add(new GitCommitRowViewModel(wtTitle, status.TotalChangedCount));
			}

			foreach (GitCommitInfo c in commits) {
				CommitRows.Add(new GitCommitRowViewModel(c));
			}

			GitCommitRowViewModel? target = null;
			if (prevWasWorktree && CommitRows.Count > 0 && CommitRows[0].IsWorktreeRow) {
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
				target = (string.IsNullOrEmpty(fileFilter) && status.TotalChangedCount == 0 && CommitRows.Count > 1)
					? CommitRows[1]
					: CommitRows[0];
			}

			SelectedCommitRow = target;
			StatusMessage = hasStatusLoadError ? string.Empty : $"{BranchName}  {commits.Count} 次提交";
			RaisePropertyChanged(nameof(TotalChangedCount));
			await LoadSelectedRowDetailAsync(target, cachedWorkingStatus: status);
		} catch (OperationCanceledException) {
		} finally {
			isLoadingSnapshot = false;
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
			SelectedCommitDetailTitle = string.Empty;
			SelectedCommitDetailMeta = string.Empty;
			SelectedCommitFullMessage = string.Empty;
			ActiveDiff = GitDiffDocument.Empty;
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
					string header = i == 0 ? $"已暂存 ({st.StagedChanges.Count})" : string.Empty;
					SelectedRowFiles.Add(new GitWorkbenchFileItemViewModel(st.StagedChanges[i], header));
				}
				for (int i = 0; i < st.UnstagedChanges.Count; i++) {
					string header = i == 0 ? $"未暂存 ({st.UnstagedChanges.Count})" : string.Empty;
					SelectedRowFiles.Add(new GitWorkbenchFileItemViewModel(st.UnstagedChanges[i], header));
				}
				SelectedCommitDetailTitle = "工作区变更";
				SelectedCommitDetailMeta = $"已暂存 {StagedCount} / 未暂存 {UnstagedCount}";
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
					row.IsWorktreeRow ? "工作区干净，无未提交变更" : "此提交无文件改动",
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
			? RunMutationAsync(() => GitWorkbenchService.Instance.StageFilesAsync(RepositoryRoot, [item.RelativePath]))
			: Task.CompletedTask;

	public Task UnstageFileAsync(GitWorkbenchFileItemViewModel item) =>
		item.WorkingChange is not null
			? RunMutationAsync(() => GitWorkbenchService.Instance.UnstageFilesAsync(RepositoryRoot, [item.RelativePath]))
			: Task.CompletedTask;

	public async Task DiscardFileAsync(GitWorkbenchFileItemViewModel item) {
		if (item.WorkingChange is not GitWorkingFileChange wc) {
			return;
		}
		string msg = wc.BadgeKind == GitEntryBadgeKind.Untracked
			? $"确定永久删除未跟踪文件“{wc.RelativePath}”吗？此操作无法撤销。"
			: $"确定放弃“{wc.RelativePath}”的未暂存修改吗？文件将恢复到暂存区/HEAD 状态。";
		if (confirmActionCallback?.Invoke(msg) != true) {
			return;
		}
		_ = await RunMutationAsync(() => GitWorkbenchService.Instance.DiscardUnstagedAsync(RepositoryRoot, [wc]));
	}

	public Task CheckoutBranchAsync(GitBranchInfo branch) =>
		branch.IsCurrent
			? Task.CompletedTask
			: RunMutationAsync(() => GitWorkbenchService.Instance.CheckoutBranchAsync(RepositoryRoot, branch.Name, createNew: false));

	public async Task CreateAndCheckoutBranchAsync() {
		string name = NewBranchName.Trim();
		if (name.Length == 0) {
			return;
		}
		bool ok = await RunMutationAsync(() => GitWorkbenchService.Instance.CheckoutBranchAsync(RepositoryRoot, name, createNew: true));
		if (ok) {
			NewBranchName = string.Empty;
		}
	}

	public async Task StashPushAsync() {
		string? msg = string.IsNullOrWhiteSpace(StashMessage) ? null : StashMessage.Trim();
		bool ok = await RunMutationAsync(() => GitWorkbenchService.Instance.StashPushAsync(RepositoryRoot, msg));
		if (ok) {
			StashMessage = string.Empty;
		}
	}

	public Task StashApplyAsync(GitStashEntry entry, bool pop) =>
		RunMutationAsync(() => GitWorkbenchService.Instance.StashApplyOrPopAsync(RepositoryRoot, entry.Index, pop));

	public async Task StashDropAsync(GitStashEntry entry) {
		if (confirmActionCallback?.Invoke($"确定删除暂存架条目“{entry.Reference}: {entry.Message}”吗？此操作无法撤销。") != true) {
			return;
		}
		_ = await RunMutationAsync(() => GitWorkbenchService.Instance.StashDropAsync(RepositoryRoot, entry.Index));
	}

	private async Task CommitAsync() {
		if (!CommitButtonEnabled) {
			return;
		}
		string msg = CommitMessage;
		bool ok = await RunMutationAsync(() => GitWorkbenchService.Instance.CommitAsync(RepositoryRoot, msg));
		if (ok) {
			CommitMessage = string.Empty;
		}
	}

	private async Task<bool> RunMutationAsync(Func<Task<GitOperationResult>> action) {
		IsBusy = true;
		ErrorMessage = string.Empty;
		try {
			GitOperationResult res = await action();
			if (res.Success) {
				if (!string.IsNullOrEmpty(res.Message)) {
					statusCallback?.Invoke(res.Message);
					StatusMessage = res.Message;
				}
				return true;
			}
			ErrorMessage = res.Message;
			return false;
		} finally {
			IsBusy = false;
		}
	}

	public void Dispose() {
		Interlocked.Exchange(ref loadCts, null)?.Cancel();
		Interlocked.Exchange(ref detailCts, null)?.Cancel();
		Interlocked.Exchange(ref diffCts, null)?.Cancel();
	}
}
