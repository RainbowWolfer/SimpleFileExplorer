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

namespace SimpleFileExplorer.ViewModels;

/// <summary>
/// 副面板内置轻量 Git 紧凑提交树子页 ViewModel：
/// 有未提交更改时置顶显示“未提交更改”节点并支持行内 Stage/Unstage/Discard 与快捷 Commit；
/// 无更改时直接展示最近提交树与默认 HEAD 提交的改动文件及实时语法高亮 Diff，并支持获取/拉取/推送与取消。
/// </summary>
internal sealed class GitInspectorSubPaneViewModel : BindableBase, IDisposable {
	private CancellationTokenSource? loadCts;
	private CancellationTokenSource? detailCts;
	private CancellationTokenSource? diffCts;
	private CancellationTokenSource? mutationCts;
	private string? currentLocalDir;
	private string? currentFocusedFilePath;
	private string? lastLoadedSignature;
	private bool hasStatusLoadError;
	private bool isLoadingSnapshot;
	private Action<string>? openWorkbenchCallback;
	private Action<string>? statusCallback;
	private Func<string, bool>? confirmDiscardCallback;

	public ObservableCollection<GitCommitRowViewModel> CommitRows { get; } = [];
	public ObservableCollection<GitWorkbenchFileItemViewModel> SelectedRowFiles { get; } = [];

	public bool IsRepository {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(IsRepository))) {
				RaisePropertyChanged(nameof(RepoContentVisibility));
				RaisePropertyChanged(nameof(NonRepoEmptyVisibility));
				RaisePropertyChanged(nameof(InitButtonVisibility));
				RaisePropertyChanged(nameof(OpenWorkbenchButtonVisibility));
				RaisePropertyChanged(nameof(EmptyCommitListVisibility));
				RaiseRepositoryOperationStates();
			}
		}
	}

	public string RepositoryRoot { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(RepositoryRoot)); } = string.Empty;

	public string BranchName { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(BranchName)); } = string.Empty;

	public int TotalChangedCount {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(TotalChangedCount))) {
				RaisePropertyChanged(nameof(ChangedBadgeText));
				RaisePropertyChanged(nameof(HasChangesBadge));
				RaisePropertyChanged(nameof(CommitButtonEnabled));
			}
		}
	}

	public int StagedCount {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(StagedCount))) {
				RaisePropertyChanged(nameof(CommitButtonEnabled));
				RaisePropertyChanged(nameof(UnstageAllButtonVisibility));
			}
		}
	}

	public int UnstagedCount {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(UnstagedCount))) {
				RaisePropertyChanged(nameof(StageAllButtonVisibility));
			}
		}
	}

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

	public string ChangedBadgeText => TotalChangedCount > 0 ? TotalChangedCount.ToString() : string.Empty;
	public bool HasChangesBadge => TotalChangedCount > 0;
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

	public bool CanInitInCurrentLocation => !IsRepository && !string.IsNullOrWhiteSpace(currentLocalDir) && Directory.Exists(currentLocalDir);

	public string NonRepoHintText => CanInitInCurrentLocation
		? AppStrings.GitUi_NotAGitRepo
		: AppStrings.GitUi_InitUnsupportedHere;

	public Visibility RepoContentVisibility => IsRepository ? Visibility.Visible : Visibility.Collapsed;
	public Visibility NonRepoEmptyVisibility => IsRepository ? Visibility.Collapsed : Visibility.Visible;
	public Visibility InitButtonVisibility => CanInitInCurrentLocation ? Visibility.Visible : Visibility.Collapsed;
	public Visibility OpenWorkbenchButtonVisibility => IsRepository ? Visibility.Visible : Visibility.Collapsed;
	public Visibility EmptyCommitListVisibility => IsRepository && !IsRefreshing && string.IsNullOrEmpty(ErrorMessage) && CommitRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
	public Visibility EmptyRowFilesVisibility => IsRepository && !IsRefreshing && string.IsNullOrEmpty(ErrorMessage) && SelectedCommitRow is not null && SelectedRowFiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
	public Visibility StageAllButtonVisibility => IsWorktreeSelected && UnstagedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
	public Visibility UnstageAllButtonVisibility => IsWorktreeSelected && StagedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
	public Visibility WorktreeCommitBarVisibility => IsWorktreeSelected ? Visibility.Visible : Visibility.Collapsed;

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
				RaisePropertyChanged(nameof(EmptyRowFilesVisibility));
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

	public bool CanOperateRepository => !IsBusy && !IsRefreshing && IsRepository && !hasStatusLoadError;
	public bool CanRefreshRepository => !IsBusy && !IsRefreshing && IsRepository && !string.IsNullOrWhiteSpace(RepositoryRoot);

	public string CommitMessage {
		get;
		set {
			if (SetProperty(ref field, value, nameof(CommitMessage))) {
				RaisePropertyChanged(nameof(CommitButtonEnabled));
				CommitCommand.RaiseCanExecuteChanged();
			}
		}
	} = string.Empty;

	public bool CommitButtonEnabled => CanOperateRepository && IsWorktreeSelected && StagedCount > 0 && !string.IsNullOrWhiteSpace(CommitMessage);

	public GitCommitRowViewModel? SelectedCommitRow {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SelectedCommitRow))) {
				RaisePropertyChanged(nameof(IsWorktreeSelected));
				RaisePropertyChanged(nameof(WorktreeCommitBarVisibility));
				RaisePropertyChanged(nameof(StageAllButtonVisibility));
				RaisePropertyChanged(nameof(UnstageAllButtonVisibility));
				RaisePropertyChanged(nameof(CommitButtonEnabled));
				RaisePropertyChanged(nameof(EmptyRowFilesVisibility));
				CommitCommand.RaiseCanExecuteChanged();
				if (!isLoadingSnapshot) {
					_ = LoadSelectedRowDetailAsync(value);
				}
			}
		}
	}

	public bool IsWorktreeSelected => SelectedCommitRow?.IsWorktreeRow == true;

	public string SelectedRowHeaderText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(SelectedRowHeaderText)); } = string.Empty;

	public GitWorkbenchFileItemViewModel? SelectedFile {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SelectedFile))) {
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
			}
		}
	} = GitDiffDocument.Empty;

	public string DiffStatsText => ActiveDiff.AddedLineCount > 0 || ActiveDiff.DeletedLineCount > 0
		? $"+{ActiveDiff.AddedLineCount} -{ActiveDiff.DeletedLineCount}"
		: string.Empty;

	public string DiffAddedText => ActiveDiff.AddedLineCount > 0 ? $"+{ActiveDiff.AddedLineCount}" : string.Empty;
	public string DiffDeletedText => ActiveDiff.DeletedLineCount > 0 ? $"-{ActiveDiff.DeletedLineCount}" : string.Empty;

	public string ErrorMessage {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(ErrorMessage))) {
				RaisePropertyChanged(nameof(ErrorMessageVisibility));
				RaisePropertyChanged(nameof(EmptyCommitListVisibility));
				RaisePropertyChanged(nameof(EmptyRowFilesVisibility));
			}
		}
	} = string.Empty;

	public Visibility ErrorMessageVisibility => string.IsNullOrEmpty(ErrorMessage) ? Visibility.Collapsed : Visibility.Visible;

	public IDelegateCommand RefreshCommand => field ??= new DelegateCommand(() => _ = RefreshAsync(), () => CanRefreshRepository);
	public IDelegateCommand InitRepositoryCommand => field ??= new DelegateCommand(() => _ = InitRepositoryInCurrentDirAsync(), () => CanInitInCurrentLocation && !IsBusy && !IsRefreshing);
	public IDelegateCommand OpenWorkbenchCommand => field ??= new DelegateCommand(() => {
		if (!string.IsNullOrEmpty(RepositoryRoot)) {
			openWorkbenchCallback?.Invoke(RepositoryRoot);
		}
	});
	public IDelegateCommand FetchCommand => field ??= new DelegateCommand(() => _ = ExecuteMutationAsync(GitActiveOperationKind.Fetching, ct => GitWorkbenchService.Instance.FetchAsync(RepositoryRoot, ct)), () => CanOperateRepository);
	public IDelegateCommand PullCommand => field ??= new DelegateCommand(() => _ = ExecuteMutationAsync(GitActiveOperationKind.Pulling, ct => GitWorkbenchService.Instance.PullAsync(RepositoryRoot, ct)), () => CanOperateRepository);
	public IDelegateCommand PushCommand => field ??= new DelegateCommand(() => _ = ExecuteMutationAsync(GitActiveOperationKind.Pushing, ct => GitWorkbenchService.Instance.PushAsync(RepositoryRoot, ct)), () => CanOperateRepository);
	public IDelegateCommand CancelActiveOperationCommand => field ??= new DelegateCommand(CancelActiveOperation, () => CanCancelActiveOperation);
	public IDelegateCommand StageAllCommand => field ??= new DelegateCommand(() => _ = ExecuteMutationAsync(GitActiveOperationKind.Staging, ct => GitWorkbenchService.Instance.StageAllAsync(RepositoryRoot, ct)), () => CanOperateRepository);
	public IDelegateCommand UnstageAllCommand => field ??= new DelegateCommand(() => _ = ExecuteMutationAsync(GitActiveOperationKind.Staging, ct => GitWorkbenchService.Instance.UnstageAllAsync(RepositoryRoot, ct)), () => CanOperateRepository);
	public IDelegateCommand CommitCommand => field ??= new DelegateCommand(() => _ = CommitAsync(), () => CommitButtonEnabled);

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
		InitRepositoryCommand.RaiseCanExecuteChanged();
		FetchCommand.RaiseCanExecuteChanged();
		PullCommand.RaiseCanExecuteChanged();
		PushCommand.RaiseCanExecuteChanged();
		CancelActiveOperationCommand.RaiseCanExecuteChanged();
		StageAllCommand.RaiseCanExecuteChanged();
		UnstageAllCommand.RaiseCanExecuteChanged();
		CommitCommand.RaiseCanExecuteChanged();
	}

	public void AttachHandlers(
		Action<string> onOpenWorkbench,
		Action<string> onStatusMessage,
		Func<string, bool> onConfirmDiscard
	) {
		openWorkbenchCallback = onOpenWorkbench;
		statusCallback = onStatusMessage;
		confirmDiscardCallback = onConfirmDiscard;
	}

	public void UpdateContext(string? localDirectoryPath, GitRepositorySnapshot snapshot, bool shouldLoadDetails) {
		currentLocalDir = localDirectoryPath;
		bool rootChanged = !string.Equals(RepositoryRoot, snapshot.RepositoryRoot, StringComparison.OrdinalIgnoreCase);
		IsRepository = snapshot.IsRepository;
		RepositoryRoot = snapshot.RepositoryRoot;
		BranchName = snapshot.BranchName;
		TotalChangedCount = snapshot.TotalChangedCount;
		RaisePropertyChanged(nameof(CanInitInCurrentLocation));
		RaisePropertyChanged(nameof(NonRepoHintText));
		RaisePropertyChanged(nameof(InitButtonVisibility));
		InitRepositoryCommand.RaiseCanExecuteChanged();

		if (!snapshot.IsRepository) {
			CancelLoads();
			hasStatusLoadError = false;
			lastLoadedSignature = null;
			CommitRows.Clear();
			SelectedRowFiles.Clear();
			SelectedCommitRow = null;
			SelectedFile = null;
			SelectedRowHeaderText = string.Empty;
			StagedCount = 0;
			UnstagedCount = 0;
			AheadCount = 0;
			BehindCount = 0;
			ActiveDiff = GitDiffDocument.Empty;
			ErrorMessage = string.Empty;
			RaisePropertyChanged(nameof(EmptyCommitListVisibility));
			RaisePropertyChanged(nameof(EmptyRowFilesVisibility));
			RaiseRepositoryOperationStates();
			return;
		}

		if (rootChanged) {
			lastLoadedSignature = null;
			CommitRows.Clear();
			SelectedRowFiles.Clear();
			SelectedCommitRow = null;
			SelectedFile = null;
			SelectedRowHeaderText = string.Empty;
			ActiveDiff = GitDiffDocument.Empty;
		}

		if (shouldLoadDetails) {
			string sig = $"{snapshot.RepositoryRoot}|{snapshot.BranchName}|{snapshot.ModifiedCount}|{snapshot.AddedCount}|{snapshot.DeletedCount}|{snapshot.UntrackedCount}|{snapshot.ConflictedCount}";
			if (rootChanged || !string.Equals(lastLoadedSignature, sig, StringComparison.OrdinalIgnoreCase)) {
				lastLoadedSignature = sig;
				_ = RefreshAsync();
			}
		}
	}

	public void OnWorkspaceFocusedEntryChanged(FileEntry? entry) {
		currentFocusedFilePath = entry?.Kind == FileEntryKind.File ? entry.Value.FullPath : null;
		if (!IsRepository || string.IsNullOrEmpty(currentFocusedFilePath) || !IsWorktreeSelected || SelectedRowFiles.Count == 0) {
			return;
		}
		foreach (GitWorkbenchFileItemViewModel item in SelectedRowFiles) {
			if (item.WorkingChange is GitWorkingFileChange wc
				&& string.Equals(wc.FullPath, currentFocusedFilePath, StringComparison.OrdinalIgnoreCase)) {
				if (!ReferenceEquals(SelectedFile, item)) {
					SelectedFile = item;
				}
				return;
			}
		}
	}

	public async Task RefreshAsync() {
		if (!IsRepository || string.IsNullOrWhiteSpace(RepositoryRoot)) {
			return;
		}
		CancellationTokenSource cts = new();
		CancellationToken token = cts.Token;
		Interlocked.Exchange(ref loadCts, cts)?.Cancel();

		string targetRoot = RepositoryRoot;
		isLoadingSnapshot = true;
		IsRefreshing = true;
		if (!IsBusy) {
			ActiveOperation = GitActiveOperationKind.Refreshing;
		}
		try {
			Task<GitWorkingTreeStatus> statusTask = GitWorkbenchService.Instance.QueryWorkingTreeStatusAsync(targetRoot, token);
			Task<IReadOnlyList<GitCommitInfo>> logTask = GitWorkbenchService.Instance.QueryCommitLogAsync(targetRoot, maxCount: 100, filterRelativePath: null, searchKeyword: null, cancellationToken: token);

			await Task.WhenAll(statusTask, logTask);
			if (token.IsCancellationRequested || !string.Equals(targetRoot, RepositoryRoot, StringComparison.OrdinalIgnoreCase)) {
				return;
			}

			GitWorkingTreeStatus status = statusTask.Result;
			IReadOnlyList<GitCommitInfo> commits = logTask.Result;

			if (string.IsNullOrEmpty(status.ErrorMessage) || string.IsNullOrEmpty(BranchName)) {
				BranchName = status.BranchName;
			}
			AheadCount = status.AheadCount;
			BehindCount = status.BehindCount;
			StagedCount = status.StagedChanges.Count;
			UnstagedCount = status.UnstagedChanges.Count;
			TotalChangedCount = status.TotalChangedCount;
			hasStatusLoadError = !string.IsNullOrEmpty(status.ErrorMessage);
			ErrorMessage = status.ErrorMessage ?? string.Empty;
			RaiseRepositoryOperationStates();

			string? prevHash = SelectedCommitRow?.Commit?.Hash;
			bool prevWasWorktree = SelectedCommitRow?.IsWorktreeRow == true;
			bool hadWorktreeBefore = CommitRows.Count > 0 && CommitRows[0].IsWorktreeRow;
			bool prevWasDefaultHead = !hadWorktreeBefore && CommitRows.Count > 0 && ReferenceEquals(SelectedCommitRow, CommitRows[0]);

			CommitRows.Clear();
			if (!hasStatusLoadError && status.TotalChangedCount > 0) {
				CommitRows.Add(new GitCommitRowViewModel(AppStrings.GitUi_UncommittedChanges, status.TotalChangedCount));
			}
			if (!hasStatusLoadError) {
				foreach (GitCommitInfo c in commits) {
					CommitRows.Add(new GitCommitRowViewModel(c));
				}
			}
			RaisePropertyChanged(nameof(EmptyCommitListVisibility));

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
				RaisePropertyChanged(nameof(EmptyRowFilesVisibility));
			}
		}
	}

	private async Task LoadSelectedRowDetailAsync(GitCommitRowViewModel? row, GitWorkingTreeStatus? cachedWorkingStatus = null) {
		CancellationTokenSource cts = new();
		CancellationToken token = cts.Token;
		Interlocked.Exchange(ref detailCts, cts)?.Cancel();

		string? prevRel = SelectedFile?.RelativePath;
		GitChangeStageArea? prevArea = SelectedFile?.WorkingChange?.StageArea;
		SelectedRowFiles.Clear();

		if (row is null || string.IsNullOrWhiteSpace(RepositoryRoot)) {
			SelectedFile = null;
			SelectedRowHeaderText = string.Empty;
			ActiveDiff = GitDiffDocument.Empty;
			RaisePropertyChanged(nameof(EmptyRowFilesVisibility));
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
				TotalChangedCount = st.TotalChangedCount;
				for (int i = 0; i < st.StagedChanges.Count; i++) {
					string header = i == 0 ? LocalizationManager.FormatText(AppStrings.GitUi_StagedHeaderFormat, st.StagedChanges.Count) : string.Empty;
					SelectedRowFiles.Add(new GitWorkbenchFileItemViewModel(st.StagedChanges[i], header));
				}
				for (int i = 0; i < st.UnstagedChanges.Count; i++) {
					string header = i == 0 ? LocalizationManager.FormatText(AppStrings.GitUi_UnstagedHeaderFormat, st.UnstagedChanges.Count) : string.Empty;
					SelectedRowFiles.Add(new GitWorkbenchFileItemViewModel(st.UnstagedChanges[i], header));
				}
				SelectedRowHeaderText = LocalizationManager.FormatText(AppStrings.GitUi_WorktreeSummaryFormat, StagedCount, UnstagedCount);
			} else if (row.Commit is GitCommitInfo commit) {
				SelectedRowHeaderText = LocalizationManager.FormatText(AppStrings.GitUi_CommitLoadingFormat, commit.ShortHash);
				GitCommitDetail detail = await GitWorkbenchService.Instance.QueryCommitDetailAsync(RepositoryRoot, commit.Hash, token);
				if (token.IsCancellationRequested) {
					return;
				}
				foreach (GitCommitFileChange fc in detail.ChangedFiles) {
					SelectedRowFiles.Add(new GitWorkbenchFileItemViewModel(fc));
				}
				SelectedRowHeaderText = LocalizationManager.FormatText(AppStrings.GitUi_CommitFileCountFormat, commit.ShortHash, SelectedRowFiles.Count);
			}

			RaisePropertyChanged(nameof(EmptyRowFilesVisibility));

			GitWorkbenchFileItemViewModel? toSelect = null;
			if (row.IsWorktreeRow && !string.IsNullOrEmpty(currentFocusedFilePath)) {
				foreach (GitWorkbenchFileItemViewModel vm in SelectedRowFiles) {
					if (vm.WorkingChange is GitWorkingFileChange wc
						&& string.Equals(wc.FullPath, currentFocusedFilePath, StringComparison.OrdinalIgnoreCase)) {
						toSelect = vm;
						break;
					}
				}
			}
			if (toSelect is null && !string.IsNullOrEmpty(prevRel)) {
				foreach (GitWorkbenchFileItemViewModel vm in SelectedRowFiles) {
					if (string.Equals(vm.RelativePath, prevRel, StringComparison.OrdinalIgnoreCase)
						&& (!row.IsWorktreeRow || vm.WorkingChange?.StageArea == prevArea)) {
						toSelect = vm;
						break;
					}
				}
			}
			if (toSelect is null && SelectedRowFiles.Count > 0) {
				toSelect = SelectedRowFiles[0];
			}

			SelectedFile = toSelect;
			if (toSelect is null) {
				ActiveDiff = string.IsNullOrEmpty(ErrorMessage)
					? new GitDiffDocument(
						string.Empty,
						string.Empty,
						"plaintext",
						true,
						row.IsWorktreeRow ? AppStrings.GitUi_NoUncommittedChanges : AppStrings.GitUi_CommitNoFileChanges,
						0, 0, [], [], [], []
					)
					: GitDiffDocument.Empty;
			}
		} catch (OperationCanceledException) {
		}
	}

	private async Task LoadSelectedFileDiffAsync(GitWorkbenchFileItemViewModel? item) {
		CancellationTokenSource cts = new();
		CancellationToken token = cts.Token;
		Interlocked.Exchange(ref diffCts, cts)?.Cancel();

		if (item is null || string.IsNullOrWhiteSpace(RepositoryRoot)) {
			ActiveDiff = GitDiffDocument.Empty;
			return;
		}
		try {
			GitDiffDocument doc;
			if (item.WorkingChange is GitWorkingFileChange wc) {
				doc = await GitWorkbenchService.Instance.BuildWorkingFileDiffAsync(RepositoryRoot, wc, ignoreWhitespace: false, token);
			} else if (item.CommitChange is GitCommitFileChange cc && SelectedCommitRow?.Commit is GitCommitInfo commit) {
				string? parentHash = commit.ParentHashes.Count > 0 ? commit.ParentHashes[0] : null;
				doc = await GitWorkbenchService.Instance.BuildCommitFileDiffAsync(RepositoryRoot, commit.Hash, parentHash, cc, ignoreWhitespace: false, token);
			} else {
				doc = GitDiffDocument.Empty;
			}
			if (!token.IsCancellationRequested) {
				ActiveDiff = doc;
			}
		} catch (OperationCanceledException) {
		}
	}

	public async Task StageItemAsync(GitWorkbenchFileItemViewModel item) {
		if (!IsRepository || string.IsNullOrWhiteSpace(RepositoryRoot) || item.WorkingChange is null) {
			return;
		}
		_ = await ExecuteMutationAsync(GitActiveOperationKind.Staging, ct => GitWorkbenchService.Instance.StageFilesAsync(RepositoryRoot, [item.RelativePath], ct));
	}

	public async Task UnstageItemAsync(GitWorkbenchFileItemViewModel item) {
		if (!IsRepository || string.IsNullOrWhiteSpace(RepositoryRoot) || item.WorkingChange is null) {
			return;
		}
		_ = await ExecuteMutationAsync(GitActiveOperationKind.Staging, ct => GitWorkbenchService.Instance.UnstageFilesAsync(RepositoryRoot, [item.RelativePath], ct));
	}

	public async Task DiscardItemAsync(GitWorkbenchFileItemViewModel item) {
		if (!IsRepository || string.IsNullOrWhiteSpace(RepositoryRoot) || item.WorkingChange is not GitWorkingFileChange wc) {
			return;
		}
		string msg = wc.BadgeKind == GitEntryBadgeKind.Untracked
			? LocalizationManager.FormatText(AppStrings.GitUi_ConfirmDeleteUntrackedFormat, wc.RelativePath)
			: LocalizationManager.FormatText(AppStrings.GitUi_ConfirmDiscardChangesFormat, wc.RelativePath);
		bool confirmed = confirmDiscardCallback?.Invoke(msg) ?? false;
		if (!confirmed) {
			return;
		}
		_ = await ExecuteMutationAsync(GitActiveOperationKind.Staging, ct => GitWorkbenchService.Instance.DiscardUnstagedAsync(RepositoryRoot, [wc], ct));
	}

	private async Task CommitAsync() {
		if (!CommitButtonEnabled) {
			return;
		}
		string msg = CommitMessage;
		bool ok = await ExecuteMutationAsync(GitActiveOperationKind.Committing, ct => GitWorkbenchService.Instance.CommitAsync(RepositoryRoot, msg, ct));
		if (ok) {
			CommitMessage = string.Empty;
		}
	}

	private async Task InitRepositoryInCurrentDirAsync() {
		if (!CanInitInCurrentLocation || string.IsNullOrWhiteSpace(currentLocalDir)) {
			return;
		}
		string dir = currentLocalDir;
		_ = await ExecuteMutationAsync(GitActiveOperationKind.Initializing, ct => GitWorkbenchService.Instance.InitRepositoryAsync(dir, ct));
	}

	internal async Task<bool> ExecuteMutationAsync(GitActiveOperationKind opKind, Func<CancellationToken, Task<GitOperationResult>> action) {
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
				statusCallback?.Invoke(AppStrings.GitUi_OperationCancelled);
				return false;
			}
			if (res.Success) {
				if (!string.IsNullOrEmpty(res.Message)) {
					statusCallback?.Invoke(res.Message);
				}
				succeeded = true;
			} else {
				ErrorMessage = res.Message;
			}
		} catch (OperationCanceledException) {
			statusCallback?.Invoke(AppStrings.GitUi_OperationCancelled);
			return false;
		} finally {
			_ = Interlocked.CompareExchange(ref mutationCts, null, cts);
			cts.Dispose();
			IsBusy = false;
			ActiveOperation = GitActiveOperationKind.None;
		}

		if (succeeded && IsRepository) {
			await RefreshAsync();
		}
		return succeeded;
	}

	private void CancelLoads() {
		Interlocked.Exchange(ref loadCts, null)?.Cancel();
		Interlocked.Exchange(ref detailCts, null)?.Cancel();
		Interlocked.Exchange(ref diffCts, null)?.Cancel();
		Interlocked.Exchange(ref mutationCts, null)?.Cancel();
	}

	public void Dispose() => CancelLoads();
}
