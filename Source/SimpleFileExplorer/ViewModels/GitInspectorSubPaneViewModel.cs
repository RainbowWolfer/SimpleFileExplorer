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

public sealed class GitInspectorChangeItemViewModel {
	public GitWorkingFileChange Change { get; }

	public string FileName => Change.FileName;
	public string RelativePath => Change.RelativePath;
	public string StatusCodeText => Change.StatusCodeText;
	public GitEntryBadgeKind BadgeKind => Change.BadgeKind;
	public bool IsStaged => Change.StageArea == GitChangeStageArea.Staged;
	public string StageGroupHeaderText { get; }
	public Visibility StageGroupHeaderVisibility => string.IsNullOrEmpty(StageGroupHeaderText) ? Visibility.Collapsed : Visibility.Visible;
	public Visibility StageButtonVisibility => IsStaged ? Visibility.Collapsed : Visibility.Visible;
	public Visibility UnstageButtonVisibility => IsStaged ? Visibility.Visible : Visibility.Collapsed;
	public Visibility DiscardButtonVisibility => IsStaged ? Visibility.Collapsed : Visibility.Visible;

	public GitInspectorChangeItemViewModel(GitWorkingFileChange change, string stageGroupHeaderText = "") {
		Change = change;
		StageGroupHeaderText = stageGroupHeaderText;
	}
}

/// <summary>
/// 副面板内置轻量 Git 子页 ViewModel：
/// 支持与主文件列表焦点联动展示实时语法高亮 Diff、行内 Stage/Unstage/Discard、快捷 Commit/Pull/Push 以及非 Git 目录一键初始化。
/// </summary>
internal sealed class GitInspectorSubPaneViewModel : BindableBase, IDisposable {
	private CancellationTokenSource? loadCts;
	private CancellationTokenSource? diffCts;
	private string? currentLocalDir;
	private string? currentFocusedFilePath;
	private bool hasStatusLoadError;
	private Action<string>? openWorkbenchCallback;
	private Action<string>? statusCallback;
	private Func<string, bool>? confirmDiscardCallback;

	public ObservableCollection<GitInspectorChangeItemViewModel> ChangeItems { get; } = [];

	public bool IsRepository {
		get => GetProperty(() => IsRepository);
		private set {
			if (SetProperty(() => IsRepository, value)) {
				RaisePropertyChanged(nameof(RepoContentVisibility));
				RaisePropertyChanged(nameof(NonRepoEmptyVisibility));
				RaisePropertyChanged(nameof(InitButtonVisibility));
				RaisePropertyChanged(nameof(OpenWorkbenchButtonVisibility));
				RaiseRepositoryOperationStates();
			}
		}
	}

	public string RepositoryRoot {
		get => GetProperty(() => RepositoryRoot) ?? string.Empty;
		private set => SetProperty(() => RepositoryRoot, value);
	}

	public string BranchName {
		get => GetProperty(() => BranchName) ?? string.Empty;
		private set => SetProperty(() => BranchName, value);
	}

	public int TotalChangedCount {
		get => GetProperty(() => TotalChangedCount);
		private set {
			if (SetProperty(() => TotalChangedCount, value)) {
				RaisePropertyChanged(nameof(ChangedBadgeText));
				RaisePropertyChanged(nameof(HasChangesBadge));
				RaisePropertyChanged(nameof(CommitButtonEnabled));
				RaisePropertyChanged(nameof(EmptyChangesHintVisibility));
				RaisePropertyChanged(nameof(ChangesListVisibility));
			}
		}
	}

	public int StagedCount {
		get => GetProperty(() => StagedCount);
		private set {
			if (SetProperty(() => StagedCount, value)) {
				RaisePropertyChanged(nameof(CommitButtonEnabled));
				RaisePropertyChanged(nameof(UnstageAllButtonVisibility));
			}
		}
	}

	public int UnstagedCount {
		get => GetProperty(() => UnstagedCount);
		private set {
			if (SetProperty(() => UnstagedCount, value)) {
				RaisePropertyChanged(nameof(StageAllButtonVisibility));
			}
		}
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

	public string ChangedBadgeText => TotalChangedCount > 0 ? TotalChangedCount.ToString() : string.Empty;
	public bool HasChangesBadge => TotalChangedCount > 0;
	public string PushButtonLabel => AheadCount > 0 ? $"推送 {AheadCount}" : "推送";
	public string PullButtonLabel => BehindCount > 0 ? $"拉取 {BehindCount}" : "拉取";

	public bool CanInitInCurrentLocation => !IsRepository && !string.IsNullOrWhiteSpace(currentLocalDir) && Directory.Exists(currentLocalDir);

	public string NonRepoHintText => CanInitInCurrentLocation
		? "当前目录尚未纳入 Git 版本控制"
		: "当前位置不支持 Git 初始化";

	public Visibility RepoContentVisibility => IsRepository ? Visibility.Visible : Visibility.Collapsed;
	public Visibility NonRepoEmptyVisibility => IsRepository ? Visibility.Collapsed : Visibility.Visible;
	public Visibility InitButtonVisibility => CanInitInCurrentLocation ? Visibility.Visible : Visibility.Collapsed;
	public Visibility OpenWorkbenchButtonVisibility => IsRepository ? Visibility.Visible : Visibility.Collapsed;
	public Visibility EmptyChangesHintVisibility => IsRepository && TotalChangedCount == 0 && string.IsNullOrEmpty(ErrorMessage) ? Visibility.Visible : Visibility.Collapsed;
	public Visibility ChangesListVisibility => IsRepository && TotalChangedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
	public Visibility StageAllButtonVisibility => UnstagedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
	public Visibility UnstageAllButtonVisibility => StagedCount > 0 ? Visibility.Visible : Visibility.Collapsed;

	public bool IsBusy {
		get => GetProperty(() => IsBusy);
		private set {
			if (SetProperty(() => IsBusy, value)) {
				RaiseRepositoryOperationStates();
			}
		}
	}

	public bool CanOperateRepository => !IsBusy && IsRepository && !hasStatusLoadError;

	public string CommitMessage {
		get => GetProperty(() => CommitMessage) ?? string.Empty;
		set {
			if (SetProperty(() => CommitMessage, value)) {
				RaisePropertyChanged(nameof(CommitButtonEnabled));
				CommitCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public bool CommitButtonEnabled => CanOperateRepository && StagedCount > 0 && !string.IsNullOrWhiteSpace(CommitMessage);

	public GitInspectorChangeItemViewModel? SelectedChange {
		get => GetProperty(() => SelectedChange);
		set {
			if (SetProperty(() => SelectedChange, value)) {
				_ = LoadSelectedChangeDiffAsync(value);
			}
		}
	}

	public GitDiffDocument ActiveDiff {
		get => GetProperty(() => ActiveDiff) ?? GitDiffDocument.Empty;
		private set {
			if (SetProperty(() => ActiveDiff, value)) {
				RaisePropertyChanged(nameof(DiffStatsText));
			}
		}
	}

	public string DiffStatsText => ActiveDiff.AddedLineCount > 0 || ActiveDiff.DeletedLineCount > 0
		? $"+{ActiveDiff.AddedLineCount} -{ActiveDiff.DeletedLineCount}"
		: string.Empty;

	public string ErrorMessage {
		get => GetProperty(() => ErrorMessage) ?? string.Empty;
		private set {
			if (SetProperty(() => ErrorMessage, value)) {
				RaisePropertyChanged(nameof(ErrorMessageVisibility));
				RaisePropertyChanged(nameof(EmptyChangesHintVisibility));
			}
		}
	}

	public Visibility ErrorMessageVisibility => string.IsNullOrEmpty(ErrorMessage) ? Visibility.Collapsed : Visibility.Visible;

	public IDelegateCommand RefreshCommand => field ??= new DelegateCommand(() => _ = RefreshAsync());
	public IDelegateCommand InitRepositoryCommand => field ??= new DelegateCommand(() => _ = InitRepositoryInCurrentDirAsync(), () => CanInitInCurrentLocation && !IsBusy);
	public IDelegateCommand OpenWorkbenchCommand => field ??= new DelegateCommand(() => {
		if (!string.IsNullOrEmpty(RepositoryRoot)) {
			openWorkbenchCallback?.Invoke(RepositoryRoot);
		}
	});
	public IDelegateCommand StageAllCommand => field ??= new DelegateCommand(() => _ = ExecuteMutationAsync(() => GitWorkbenchService.Instance.StageAllAsync(RepositoryRoot)), () => CanOperateRepository);
	public IDelegateCommand UnstageAllCommand => field ??= new DelegateCommand(() => _ = ExecuteMutationAsync(() => GitWorkbenchService.Instance.UnstageAllAsync(RepositoryRoot)), () => CanOperateRepository);
	public IDelegateCommand CommitCommand => field ??= new DelegateCommand(() => _ = CommitAsync(), () => CommitButtonEnabled);
	public IDelegateCommand PullCommand => field ??= new DelegateCommand(() => _ = ExecuteMutationAsync(() => GitWorkbenchService.Instance.PullAsync(RepositoryRoot)), () => CanOperateRepository);
	public IDelegateCommand PushCommand => field ??= new DelegateCommand(() => _ = ExecuteMutationAsync(() => GitWorkbenchService.Instance.PushAsync(RepositoryRoot)), () => CanOperateRepository);

	private void RaiseRepositoryOperationStates() {
		RaisePropertyChanged(nameof(CanOperateRepository));
		RaisePropertyChanged(nameof(CommitButtonEnabled));
		InitRepositoryCommand.RaiseCanExecuteChanged();
		StageAllCommand.RaiseCanExecuteChanged();
		UnstageAllCommand.RaiseCanExecuteChanged();
		CommitCommand.RaiseCanExecuteChanged();
		PullCommand.RaiseCanExecuteChanged();
		PushCommand.RaiseCanExecuteChanged();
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
			ChangeItems.Clear();
			StagedCount = 0;
			UnstagedCount = 0;
			AheadCount = 0;
			BehindCount = 0;
			SelectedChange = null;
			ActiveDiff = GitDiffDocument.Empty;
			ErrorMessage = string.Empty;
			RaiseRepositoryOperationStates();
			return;
		}

		if (shouldLoadDetails) {
			_ = RefreshAsync();
		}
	}

	public void OnWorkspaceFocusedEntryChanged(FileEntry? entry) {
		currentFocusedFilePath = entry?.Kind == FileEntryKind.File ? entry.Value.FullPath : null;
		if (!IsRepository || string.IsNullOrEmpty(currentFocusedFilePath) || ChangeItems.Count == 0) {
			return;
		}
		foreach (GitInspectorChangeItemViewModel item in ChangeItems) {
			if (string.Equals(item.Change.FullPath, currentFocusedFilePath, StringComparison.OrdinalIgnoreCase)) {
				if (!ReferenceEquals(SelectedChange, item)) {
					SelectedChange = item;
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
		CancellationTokenSource? prev = Interlocked.Exchange(ref loadCts, cts);
		prev?.Cancel();

		string targetRoot = RepositoryRoot;
		try {
			GitWorkingTreeStatus status = await GitWorkbenchService.Instance.QueryWorkingTreeStatusAsync(targetRoot, token);
			if (token.IsCancellationRequested || !string.Equals(targetRoot, RepositoryRoot, StringComparison.OrdinalIgnoreCase)) {
				return;
			}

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

			string? previousSelectedRel = SelectedChange?.RelativePath;
			GitChangeStageArea? previousArea = SelectedChange?.Change.StageArea;

			ChangeItems.Clear();
			for (int i = 0; i < status.StagedChanges.Count; i++) {
				string header = i == 0 ? $"已暂存 ({status.StagedChanges.Count})" : string.Empty;
				ChangeItems.Add(new GitInspectorChangeItemViewModel(status.StagedChanges[i], header));
			}
			for (int i = 0; i < status.UnstagedChanges.Count; i++) {
				string header = i == 0 ? $"未暂存 ({status.UnstagedChanges.Count})" : string.Empty;
				ChangeItems.Add(new GitInspectorChangeItemViewModel(status.UnstagedChanges[i], header));
			}

			GitInspectorChangeItemViewModel? toSelect = null;
			if (!string.IsNullOrEmpty(currentFocusedFilePath)) {
				foreach (GitInspectorChangeItemViewModel vm in ChangeItems) {
					if (string.Equals(vm.Change.FullPath, currentFocusedFilePath, StringComparison.OrdinalIgnoreCase)) {
						toSelect = vm;
						break;
					}
				}
			}
			if (toSelect is null && !string.IsNullOrEmpty(previousSelectedRel)) {
				foreach (GitInspectorChangeItemViewModel vm in ChangeItems) {
					if (string.Equals(vm.RelativePath, previousSelectedRel, StringComparison.OrdinalIgnoreCase) && vm.Change.StageArea == previousArea) {
						toSelect = vm;
						break;
					}
				}
			}
			if (toSelect is null && ChangeItems.Count > 0) {
				toSelect = ChangeItems[0];
			}

			SelectedChange = toSelect;
			if (toSelect is null) {
				ActiveDiff = string.IsNullOrEmpty(ErrorMessage)
					? new GitDiffDocument("工作区干净", string.Empty, "plaintext", true, "当前工作区无未提交变更", 0, 0, [], [], [], [])
					: GitDiffDocument.Empty;
			}
		} catch (OperationCanceledException) {
		}
	}

	private async Task LoadSelectedChangeDiffAsync(GitInspectorChangeItemViewModel? item) {
		CancellationTokenSource cts = new();
		CancellationToken token = cts.Token;
		CancellationTokenSource? prev = Interlocked.Exchange(ref diffCts, cts);
		prev?.Cancel();

		if (item is null || string.IsNullOrWhiteSpace(RepositoryRoot)) {
			ActiveDiff = GitDiffDocument.Empty;
			return;
		}
		try {
			GitDiffDocument doc = await GitWorkbenchService.Instance.BuildWorkingFileDiffAsync(RepositoryRoot, item.Change, ignoreWhitespace: false, token);
			if (!token.IsCancellationRequested) {
				ActiveDiff = doc;
			}
		} catch (OperationCanceledException) {
		}
	}

	public async Task StageItemAsync(GitInspectorChangeItemViewModel item) {
		if (!IsRepository || string.IsNullOrWhiteSpace(RepositoryRoot)) {
			return;
		}
		await ExecuteMutationAsync(() => GitWorkbenchService.Instance.StageFilesAsync(RepositoryRoot, [item.RelativePath]));
	}

	public async Task UnstageItemAsync(GitInspectorChangeItemViewModel item) {
		if (!IsRepository || string.IsNullOrWhiteSpace(RepositoryRoot)) {
			return;
		}
		await ExecuteMutationAsync(() => GitWorkbenchService.Instance.UnstageFilesAsync(RepositoryRoot, [item.RelativePath]));
	}

	public async Task DiscardItemAsync(GitInspectorChangeItemViewModel item) {
		if (!IsRepository || string.IsNullOrWhiteSpace(RepositoryRoot)) {
			return;
		}
		string msg = item.Change.BadgeKind == GitEntryBadgeKind.Untracked
			? $"确定永久删除未跟踪文件“{item.RelativePath}”吗？此操作无法撤销。"
			: $"确定放弃“{item.RelativePath}”的未暂存修改吗？文件将恢复到暂存区/HEAD 状态。";
		bool confirmed = confirmDiscardCallback?.Invoke(msg) ?? false;
		if (!confirmed) {
			return;
		}
		await ExecuteMutationAsync(() => GitWorkbenchService.Instance.DiscardUnstagedAsync(RepositoryRoot, [item.Change]));
	}

	private async Task CommitAsync() {
		if (!CommitButtonEnabled) {
			return;
		}
		string msg = CommitMessage;
		bool ok = await ExecuteMutationAsync(() => GitWorkbenchService.Instance.CommitAsync(RepositoryRoot, msg));
		if (ok) {
			CommitMessage = string.Empty;
		}
	}

	private async Task InitRepositoryInCurrentDirAsync() {
		if (!CanInitInCurrentLocation || string.IsNullOrWhiteSpace(currentLocalDir)) {
			return;
		}
		string dir = currentLocalDir;
		await ExecuteMutationAsync(() => GitWorkbenchService.Instance.InitRepositoryAsync(dir));
	}

	private async Task<bool> ExecuteMutationAsync(Func<Task<GitOperationResult>> action) {
		IsBusy = true;
		ErrorMessage = string.Empty;
		try {
			GitOperationResult res = await action();
			if (res.Success) {
				if (!string.IsNullOrEmpty(res.Message)) {
					statusCallback?.Invoke(res.Message);
				}
				return true;
			}
			ErrorMessage = res.Message;
			return false;
		} finally {
			IsBusy = false;
		}
	}

	private void CancelLoads() {
		Interlocked.Exchange(ref loadCts, null)?.Cancel();
		Interlocked.Exchange(ref diffCts, null)?.Cancel();
	}

	public void Dispose() => CancelLoads();
}
