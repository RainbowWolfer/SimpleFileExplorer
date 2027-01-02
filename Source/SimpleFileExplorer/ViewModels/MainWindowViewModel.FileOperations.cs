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
		if (ActiveTab is null || (!CanModifyCurrentDirectory && !IsCurrentLocationWritableMtp) || ActiveTab.Entries.Length == 0) {
			return;
		}

		List<FileEntry> selected = GetSelectedOperableEntries();
		if (selected.Count >= 2 && CanModifyCurrentDirectory) {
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
		if (!DialogHost.ShowOKCancel<BatchRenameDialog>(this, param) || param.ResultOperations is null || param.ResultOperations.Count == 0) {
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
			LocalizationManager.FormatText(AppStrings.FileOp_Desc_BatchRenameFormat, param.ResultOperations.Count),
			() => FileOperationService.Instance.BatchRenameAsync(param.ResultOperations, BuildFileOperationContext())
		);

		if (result is null || !result.IsSuccess || result.Status == FileOperationStatus.NoOp) {
			return;
		}

		await RefreshAfterFileOperationAsync(result, refreshTree: anyDirectory);
		PublishFileOperationUndoToast(LocalizationManager.FormatText(AppStrings.FileOpVm_Toast_BatchRenamedFormat, param.ResultOperations.Count), IconNameEnum.Rename_Regular);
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
		_ = DialogHost.ShowDialog<FileLockDialog>(this, param);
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
				_ = DialogHost.ShowDialog<FileLockDialog>(this, preParam);
				if (!preParam.ShouldRetryOperation) {
					StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_CancelledOpFormat, operationDescription);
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
					_ = DialogHost.ShowDialog<FileLockDialog>(this, postParam);
					if (postParam.ShouldRetryOperation) {
						result = await operationFactory();
					} else {
						StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_CancelledOpFormat, operationDescription);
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
		if (ExplorerLocation.TryParseMtpVirtualPath(sourcePath, out _, out _)) {
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_RenamingToFormat, newName);
			MtpOperationResult mtpRes = await MtpFileSystemProvider.Instance.RenameObjectAsync(sourcePath, newName);
			if (!mtpRes.IsSuccess) {
				StatusMetricsText = mtpRes.ErrorMessage ?? AppStrings.FileOpVm_Status_MtpRenameFailed;
				if (QueryOwnerHwnd is not null && !string.IsNullOrEmpty(mtpRes.ErrorMessage)) {
					MessageBoxService.ShowError(mtpRes.ErrorMessage);
				}
				return;
			}

			if (ActiveTab is not null) {
				CaptureOutgoingScrollOffsets();
				await NavigateTabAsync(
					ActiveTab,
					ActiveTab.CurrentLocation,
					recordHistory: false,
					selectChildFullPath: sourcePath,
					restoreVerticalOffset: ActiveTab.VerticalScrollOffset,
					syncTree: false,
					isInPlaceRefresh: true,
					statusMetricsOverride: LocalizationManager.FormatText(AppStrings.FileOpVm_Status_RenamedToFormat, newName)
				);
			}
			return;
		}

		FileOperationResult? result = await ExecuteOperationWithLockRecoveryAsync(
			[sourcePath],
			LocalizationManager.FormatText(AppStrings.FileOpVm_Op_RenameNamedFormat, Path.GetFileName(sourcePath)),
			() => FileOperationService.Instance.RenameAsync(sourcePath, newName, BuildFileOperationContext())
		);

		if (result is null || result.Status == FileOperationStatus.NoOp) {
			return;
		}

		if (result.IsSuccess && result.AffectedDestinationPaths.Count > 0 && ActiveTab is not null) {
			selectionMemory.ReplaceRememberedPath(ActiveTab.CurrentLocation, sourcePath, result.AffectedDestinationPaths[0]);
		}

		await RefreshAfterFileOperationAsync(result, refreshTree: true, autoBeginInlineRenamePath: nextRenameFullPath);
		PublishFileOperationUndoToast(LocalizationManager.FormatText(AppStrings.FileOpVm_Status_RenamedToFormat, newName), IconNameEnum.Rename_Regular);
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
		if (IsCurrentLocationWritableMtp && ActiveTab is not null) {
			ExplorerLocation mtpParent = ActiveTab.CurrentLocation;
			StatusMetricsText = AppStrings.FileOpVm_Status_MtpCreatingFolder;
			MtpOperationResult mtpRes = await MtpFileSystemProvider.Instance.CreateFolderAsync(mtpParent, AppStrings.FileOp_CreateFolderDefaultName);
			if (!mtpRes.IsSuccess) {
				StatusMetricsText = mtpRes.ErrorMessage ?? AppStrings.FileOpVm_Status_CreateFolderFailed;
				if (QueryOwnerHwnd is not null && !string.IsNullOrEmpty(mtpRes.ErrorMessage)) {
					MessageBoxService.ShowError(mtpRes.ErrorMessage);
				}
				return;
			}

			string? createdVirtualPath = !string.IsNullOrWhiteSpace(mtpRes.CreatedObjectId)
				? ExplorerLocation.FormatMtpVirtualPath(mtpParent.Path, mtpRes.CreatedObjectId)
				: null;
			CaptureOutgoingScrollOffsets();
			await NavigateTabAsync(
				ActiveTab,
				mtpParent,
				recordHistory: false,
				selectChildFullPath: createdVirtualPath,
				restoreVerticalOffset: ActiveTab.VerticalScrollOffset,
				syncTree: false,
				isInPlaceRefresh: true,
				autoInlineRenamePath: createdVirtualPath,
				statusMetricsOverride: AppStrings.FileOpVm_Status_CreatedFolder
			);
			return;
		}

		if (!CanModifyCurrentDirectory || string.IsNullOrEmpty(CurrentLocalDirectoryPath)) {
			return;
		}

		FileOperationResult result = await FileOperationService.Instance.CreateFolderAsync(
			CurrentLocalDirectoryPath,
			preferredName: AppStrings.FileOp_CreateFolderDefaultName,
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

	public async Task CreateNewFileInCurrentTabAsync(string? templateFileName = null) {
		if (!CanModifyCurrentDirectory || string.IsNullOrEmpty(CurrentLocalDirectoryPath)) {
			return;
		}

		FileOperationResult result = await FileOperationService.Instance.CreateFileAsync(
			CurrentLocalDirectoryPath,
			preferredName: templateFileName ?? AppStrings.FileOp_CreateFileDefaultName,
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
		if (IsCurrentLocationWritableMtp) {
			_ = CopyMtpSelectionToClipboardAsync();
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
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_CopiedItemsFormat, paths.Count);
		}
	}

	public void CutSelectionToClipboard() {
		// 压缩包视图为只读，按 Ctrl+X 剪切同样按安全复制解包到剪贴板（不破坏原压缩包，可直接粘贴到本软件或桌面/外部应用）
		if (ActiveTab is not null && ActiveTab.CurrentLocation.IsArchiveLocation) {
			_ = CopyArchiveSelectionToClipboardAsync();
			return;
		}
		if (IsCurrentLocationWritableMtp) {
			_ = CopyMtpSelectionToClipboardAsync();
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
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_CutItemsFormat, paths.Count);
		}
	}

	public async Task CopyMtpSelectionToClipboardAsync() {
		if (!IsCurrentLocationWritableMtp) {
			return;
		}

		List<FileEntry> selected = GetSelectedOperableEntries();
		if (selected.Count == 0) {
			return;
		}

		string stageDir = Path.Combine(
			Path.GetTempPath(),
			"SimpleFileExplorer",
			"MtpStage",
			$"clip_{Guid.NewGuid():N}"[..16]
		);
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_MtpPreparingCopyFormat, selected.Count);
		MtpOperationResult res = await MtpFileSystemProvider.Instance.DownloadEntriesToDirectoryAsync(selected, stageDir);
		if (!res.IsSuccess || !Directory.Exists(stageDir)) {
			StatusMetricsText = res.ErrorMessage ?? AppStrings.FileOpVm_Status_MtpCopyFailed;
			return;
		}

		List<string> stagedTopPaths = [.. Directory.EnumerateFileSystemEntries(stageDir)];
		if (stagedTopPaths.Count == 0) {
			StatusMetricsText = AppStrings.FileOpVm_Status_MtpNoCopyableFiles;
			return;
		}

		bool ok = false;
		System.Windows.Threading.Dispatcher? uiDispatcher = Application.Current?.Dispatcher;
		if (uiDispatcher is not null && !uiDispatcher.CheckAccess()) {
			await uiDispatcher.InvokeAsync(() => {
				ok = ExplorerClipboardService.Instance.SetFileClipboard(stagedTopPaths, isCut: false);
			});
		} else {
			ok = ExplorerClipboardService.Instance.SetFileClipboard(stagedTopPaths, isCut: false);
		}

		if (ok) {
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_MtpCopiedToClipboardFormat, stagedTopPaths.Count);
		}
	}

	public async Task CopySelectedMtpEntriesToChosenFolderAsync() {
		if (!IsCurrentLocationWritableMtp) {
			return;
		}

		List<FileEntry> selected = GetSelectedOperableEntries();
		if (selected.Count == 0) {
			return;
		}

		Microsoft.Win32.OpenFolderDialog dlg = new() {
			Title = LocalizationManager.FormatText(AppStrings.FileOpVm_Dialog_PickMtpCopyDestFormat, selected.Count),
		};
		bool? accepted = dlg.ShowDialog();
		ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
		if (accepted != true || string.IsNullOrWhiteSpace(dlg.FolderName)) {
			return;
		}

		string targetDir = dlg.FolderName;
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_MtpCopyingFormat, selected.Count);
		MtpOperationResult res = await MtpFileSystemProvider.Instance.DownloadEntriesToDirectoryAsync(selected, targetDir);
		if (!res.IsSuccess) {
			StatusMetricsText = res.ErrorMessage ?? AppStrings.FileOpVm_Status_MtpCopyFailed;
			if (QueryOwnerHwnd is not null && !string.IsNullOrEmpty(res.ErrorMessage)) {
				MessageBoxService.ShowError(res.ErrorMessage);
			}
			return;
		}

		await RefreshAffectedDirectoriesAsync([targetDir], statusMetricsOverride: LocalizationManager.FormatText(AppStrings.FileOpVm_Status_MtpCopiedToDirFormat, res.ProcessedCount.ToString("N0"), Path.GetFileName(targetDir.TrimEnd('\\'))));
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

		StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_ArchivePreparingFormat, inners.Count);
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
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_ArchiveCopiedFormat, inners.Count);
		} else {
			StatusMetricsText = AppStrings.FileOpVm_Status_ArchiveCopyFailed;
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
				? LocalizationManager.FormatText(AppStrings.FileOpVm_Status_CopiedPathFormat, selected[0].FullPath)
				: LocalizationManager.FormatText(AppStrings.FileOpVm_Status_CopiedMultiPathsFormat, selected.Count);
		}
	}

	public async Task PasteOrSmartJumpFromClipboardAsync() {
		ClipboardInspectionResult payload = ExplorerClipboardService.Instance.InspectClipboard();

		if (payload.Kind == ClipboardPayloadKind.ArchiveEntries && payload.ArchivePayload is not null) {
			if (!CanModifyCurrentDirectory || string.IsNullOrEmpty(CurrentLocalDirectoryPath)) {
				StatusMetricsText = AppStrings.FileOpVm_Status_VirtualNoExtractPaste;
				return;
			}

			ArchiveClipboardPayload arch = payload.ArchivePayload;
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_ArchiveExtractingSelectedFormat, Path.GetFileName(arch.ArchiveLocalPath), arch.SelectedInnerPaths.Count);
			ArchiveExtractResult extractRes = await ArchiveFileSystemProvider.Instance.ExtractItemsToDirectoryAsync(
				arch.ArchiveLocalPath,
				arch.SelectedInnerPaths,
				CurrentLocalDirectoryPath,
				baseInnerFolderToStrip: arch.BaseInnerFolder
			);
			if (!extractRes.IsSuccess) {
				StatusMetricsText = extractRes.ErrorMessage ?? AppStrings.FileOpVm_Status_ExtractPasteFailed;
				if (QueryOwnerHwnd is not null && !string.IsNullOrEmpty(extractRes.ErrorMessage)) {
					MessageBoxService.ShowError(extractRes.ErrorMessage);
				}
				return;
			}

			await RefreshAffectedDirectoriesAsync(
				[CurrentLocalDirectoryPath],
				preferredSelectionPaths: extractRes.CreatedTopLevelPaths,
				statusMetricsOverride: LocalizationManager.FormatText(AppStrings.FileOpVm_Status_ExtractedFromArchiveFormat, extractRes.ExtractedFileCount.ToString("N0"))
			);
			return;
		}

		if (payload.Kind == ClipboardPayloadKind.NavigableTextPath && !string.IsNullOrEmpty(payload.NavigableTextPath)) {
			SubmitAddressInput(payload.NavigableTextPath);
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_SmartNavFormat, payload.NavigableTextPath);
			return;
		}

		if (payload.Kind is ClipboardPayloadKind.ImageBitmap or ClipboardPayloadKind.PlainTextContent) {
			if (!CanModifyCurrentDirectory || string.IsNullOrEmpty(CurrentLocalDirectoryPath)) {
				StatusMetricsText = AppStrings.FileOpVm_Status_VirtualNoSaveClipboard;
				return;
			}

			if (!ExplorerClipboardService.Instance.TryExtractDirectPasteFilePayload(out string suggestedName, out byte[] fileBytes)) {
				StatusMetricsText = AppStrings.FileOpVm_Status_CannotReadClipboardMedia;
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
			FileOperationResult displayResult = new() {
				Kind = createResult.Kind,
				Status = createResult.Status,
				AffectedDestinationPaths = createResult.AffectedDestinationPaths,
				AffectedDirectories = createResult.AffectedDirectories,
				StatusMessage = LocalizationManager.FormatText(payload.Kind == ClipboardPayloadKind.ImageBitmap ? AppStrings.FileOpVm_Status_SavedClipboardImageFormat : AppStrings.FileOpVm_Status_SavedClipboardTextFormat, savedLeaf),
			};
			await RefreshAfterFileOperationAsync(displayResult, refreshTree: false);
			return;
		}

		if (payload.Kind != ClipboardPayloadKind.FileDrop || payload.FilePaths.Count == 0) {
			return;
		}

		if (IsCurrentLocationWritableMtp && ActiveTab is not null) {
			ExplorerLocation mtpDest = ActiveTab.CurrentLocation;
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_MtpUploadingFormat, payload.FilePaths.Count);
			MtpOperationResult uploadRes = await MtpFileSystemProvider.Instance.UploadLocalPathsToMtpAsync(payload.FilePaths, mtpDest);
			if (!uploadRes.IsSuccess) {
				StatusMetricsText = uploadRes.ErrorMessage ?? AppStrings.FileOpVm_Status_MtpUploadFailed;
				if (QueryOwnerHwnd is not null && !string.IsNullOrEmpty(uploadRes.ErrorMessage)) {
					MessageBoxService.ShowError(uploadRes.ErrorMessage);
				}
				return;
			}
			CaptureOutgoingScrollOffsets();
			await NavigateTabAsync(
				ActiveTab,
				mtpDest,
				recordHistory: false,
				restoreVerticalOffset: ActiveTab.VerticalScrollOffset,
				syncTree: false,
				isInPlaceRefresh: true,
				statusMetricsOverride: LocalizationManager.FormatText(AppStrings.FileOpVm_Status_MtpUploadedFormat, uploadRes.ProcessedCount.ToString("N0"))
			);
			return;
		}

		if (!CanModifyCurrentDirectory || string.IsNullOrEmpty(CurrentLocalDirectoryPath)) {
			StatusMetricsText = AppStrings.FileOpVm_Status_VirtualNoPaste;
			return;
		}

		FileOperationContext ctx = BuildFileOperationContext();
		string destDir = CurrentLocalDirectoryPath;
		if (payload.IsMoveEffect) {
			FileOperationResult? moveResult = await ExecuteOperationWithLockRecoveryAsync(
				payload.FilePaths,
				LocalizationManager.FormatText(AppStrings.FileOp_Desc_MoveItemsFormat, payload.FilePaths.Count),
				() => FileOperationService.Instance.MoveAsync(payload.FilePaths, destDir, ctx)
			);
			if (moveResult is null) {
				return;
			}
			ExplorerClipboardService.Instance.CompletePendingCutOperation();
			await RefreshAfterFileOperationAsync(moveResult, refreshTree: true);
			string moveMsg = payload.FilePaths.Count == 1
				? LocalizationManager.FormatText(AppStrings.FileOpVm_Toast_MovedSingleFormat, Path.GetFileName(payload.FilePaths[0]))
				: LocalizationManager.FormatText(AppStrings.FileOpVm_Toast_MovedMultiFormat, payload.FilePaths.Count);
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

		if (IsCurrentLocationWritableMtp) {
			List<FileEntry> mtpSelected = GetSelectedOperableEntries();
			if (mtpSelected.Count == 0) {
				return;
			}
			string targetLabel = mtpSelected.Count == 1
				? $"“{mtpSelected[0].Name}”"
				: LocalizationManager.FormatText(AppStrings.FileOpVm_Confirm_SelectedItemsLabelFormat, mtpSelected.Count.ToString("N0"));
			if (!MessageBoxService.ShowYesNoWarning(LocalizationManager.FormatText(AppStrings.FileOpVm_Confirm_MtpPermanentDeleteFormat, targetLabel))) {
				return;
			}

			List<string> mtpPaths = new(mtpSelected.Count);
			foreach (FileEntry item in mtpSelected) {
				mtpPaths.Add(item.FullPath);
			}
			ExplorerLocation mtpDir = ActiveTab.CurrentLocation;
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_MtpDeletingFormat, mtpPaths.Count);
			MtpOperationResult delRes = await MtpFileSystemProvider.Instance.DeleteObjectsAsync(mtpPaths);
			if (!delRes.IsSuccess) {
				StatusMetricsText = delRes.ErrorMessage ?? AppStrings.FileOpVm_Status_MtpDeleteFailed;
				if (QueryOwnerHwnd is not null && !string.IsNullOrEmpty(delRes.ErrorMessage)) {
					MessageBoxService.ShowError(delRes.ErrorMessage);
				}
				return;
			}
			CaptureOutgoingScrollOffsets();
			await NavigateTabAsync(
				ActiveTab,
				mtpDir,
				recordHistory: false,
				restoreVerticalOffset: ActiveTab.VerticalScrollOffset,
				syncTree: false,
				isInPlaceRefresh: true,
				statusMetricsOverride: LocalizationManager.FormatText(AppStrings.FileOpVm_Status_MtpDeletedFormat, delRes.ProcessedCount.ToString("N0"))
			);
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
			permanent ? AppStrings.FileOpVm_Op_DeletePermanentSelected : AppStrings.FileOpVm_Op_DeleteRecycleSelected,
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
				? LocalizationManager.FormatText(AppStrings.FileOpVm_Toast_RecycledSingleFormat, Path.GetFileName(paths[0]))
				: LocalizationManager.FormatText(AppStrings.FileOpVm_Toast_RecycledMultiFormat, paths.Count);
			PublishFileOperationUndoToast(delMsg, IconNameEnum.Delete_Regular);
		}
	}

	public Task UndoLastFileOperationAsync() => UndoFileOperationStepsAsync(1);

	public async Task UndoFileOperationStepsAsync(int stepCount) {
		if (stepCount <= 0 || !FileOperationService.Instance.CanUndo) {
			StatusMetricsText = AppStrings.FileOp_UndoNoOp;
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
			StatusMetricsText = AppStrings.FileOp_RedoNoOp;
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
			AppStrings.FileOpVm_Confirm_ClearUndoHistory,
			AppConfig.AppDisplayName,
			MessageBoxButton.YesNo,
			MessageBoxImage.Warning,
			MessageBoxResult.No
		);
		if (choice == MessageBoxResult.Yes) {
			FileOperationService.Instance.ClearHistory();
			StatusMetricsText = AppStrings.FileOpVm_Status_ClearedUndoHistory;
		}
	}

	public void PromptCustomBreadcrumbSeparator() {
		UiSpacingSettingsModel spacing = AppSettingsService.Instance.Model.UiSpacing;
		TextPromptDialogParameter param = new(
			DialogTitle: AppStrings.FileOpVm_Dialog_CustomSepTitle,
			PromptLabel: AppStrings.FileOpVm_Dialog_CustomSepPrompt,
			InitialText: string.IsNullOrWhiteSpace(spacing.BreadcrumbCustomSeparator) ? ">" : spacing.BreadcrumbCustomSeparator,
			ConfirmButtonText: AppStrings.Common_Apply
		);
		if (!DialogHost.ShowOKCancel<TextPromptDialog>(this, param)) {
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
		StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_AppliedBreadcrumbSepFormat, spacing.BreadcrumbCustomSeparator);
	}

	public async Task ExecuteFileDropAsync(FileDropRequest request, bool bypassConfirmation = false) {
		if (request.SourcePaths is null || request.SourcePaths.Count == 0) {
			return;
		}
		if (!request.TargetIsRecycleBin && string.IsNullOrWhiteSpace(request.TargetDirectory)) {
			return;
		}

		if (!request.TargetIsRecycleBin
			&& ExplorerLocation.TryParseMtpVirtualPath(request.TargetDirectory, out string mtpDevId, out string mtpObjId)
			&& !string.IsNullOrWhiteSpace(mtpObjId)) {
			ExplorerLocation mtpTarget = ExplorerLocation.CreateMtp(mtpDevId, mtpObjId);
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_MtpUploadingFormat, request.SourcePaths.Count);
			MtpOperationResult uploadRes = await MtpFileSystemProvider.Instance.UploadLocalPathsToMtpAsync(request.SourcePaths, mtpTarget);
			if (!uploadRes.IsSuccess) {
				StatusMetricsText = uploadRes.ErrorMessage ?? AppStrings.FileOpVm_Status_MtpUploadFailed;
				if (QueryOwnerHwnd is not null && !string.IsNullOrEmpty(uploadRes.ErrorMessage)) {
					MessageBoxService.ShowError(uploadRes.ErrorMessage);
				}
				return;
			}
			if (ActiveTab is not null && ActiveTab.CurrentLocation == mtpTarget) {
				CaptureOutgoingScrollOffsets();
				await NavigateTabAsync(
					ActiveTab,
					mtpTarget,
					recordHistory: false,
					restoreVerticalOffset: ActiveTab.VerticalScrollOffset,
					syncTree: false,
					isInPlaceRefresh: true,
					statusMetricsOverride: LocalizationManager.FormatText(AppStrings.FileOpVm_Status_MtpUploadedFormat, uploadRes.ProcessedCount.ToString("N0"))
				);
			} else {
				StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_MtpUploadedFormat, uploadRes.ProcessedCount.ToString("N0"));
			}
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
				StatusMetricsText = AppStrings.FileOpVm_Status_DragDropCancelled;
				return;
			}
		}

		FileOperationContext ctx = BuildFileOperationContext();
		FileOperationResult? result;
		if (request.TargetIsRecycleBin || effectiveChoice == DragDropConfirmChoice.MoveToRecycleBin) {
			result = await ExecuteOperationWithLockRecoveryAsync(
				request.SourcePaths,
				LocalizationManager.FormatText(AppStrings.FileOpVm_Op_DeleteRecycleCountFormat, request.SourcePaths.Count),
				() => FileOperationService.Instance.DeleteAsync(request.SourcePaths, permanent: false, ctx)
			);
			if (result is null) {
				return;
			}
		} else if (effectiveChoice == DragDropConfirmChoice.Move) {
			result = await ExecuteOperationWithLockRecoveryAsync(
				request.SourcePaths,
				LocalizationManager.FormatText(AppStrings.FileOp_Desc_MoveItemsFormat, request.SourcePaths.Count),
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
				? LocalizationManager.FormatText(AppStrings.FileOpVm_Toast_RecycledSingleFormat, Path.GetFileName(request.SourcePaths[0]))
				: LocalizationManager.FormatText(AppStrings.FileOpVm_Toast_RecycledMultiFormat, request.SourcePaths.Count);
			PublishFileOperationUndoToast(trashMsg, IconNameEnum.Delete_Regular);
		} else if (effectiveChoice == DragDropConfirmChoice.Move) {
			string dropMoveMsg = request.SourcePaths.Count == 1
				? LocalizationManager.FormatText(AppStrings.FileOpVm_Toast_MovedSingleFormat, Path.GetFileName(request.SourcePaths[0]))
				: LocalizationManager.FormatText(AppStrings.FileOpVm_Toast_MovedMultiFormat, request.SourcePaths.Count);
			PublishFileOperationUndoToast(dropMoveMsg, IconNameEnum.FolderArrowRight_Regular);
		}
	}

	private DragDropConfirmChoice ShowThemedDragDropConfirmation(FileDropRequest request) {
		try {
			DragDropConfirmDialogParameter param = new(request);
			_ = DialogHost.ShowDialog<DragDropConfirmDialog>(this, param);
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

		string label = selected.Count == 1 ? $"\"{selected[0].Name}\"" : LocalizationManager.FormatText(AppStrings.FileOpVm_Confirm_SelectedItemsLabelFormat, selected.Count);
		if (!MessageBoxService.ShowYesNoWarning(LocalizationManager.FormatText(AppStrings.FileOpVm_Confirm_RecycleBinDeleteFormat, label))) {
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
			StatusMetricsText = AppStrings.FileOpVm_Status_RecycleBinAlreadyEmpty;
			return;
		}

		string countHint = summary.ItemCount > 0 ? LocalizationManager.FormatText(AppStrings.FileOpVm_Confirm_RecycleBinCountHintFormat, summary.ItemCount.ToString("N0"), FileFormatHelper.FormatSize(summary.TotalBytes)) : string.Empty;
		if (!MessageBoxService.ShowYesNoWarning(LocalizationManager.FormatText(AppStrings.FileOpVm_Confirm_EmptyRecycleBinFormat, countHint))) {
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
			? LocalizationManager.FormatText(AppStrings.FileOpVm_Tooltip_UndoWithDescFormat, undoDesc, undoSuffix)
			: LocalizationManager.FormatText(AppStrings.FileOpVm_Tooltip_UndoPlainFormat, undoSuffix);

		string redoKeys = KeyboardShortcutService.Instance.GetCombinedDisplayText(ShortcutActionIds.FileRedo);
		string redoSuffix = string.IsNullOrEmpty(redoKeys) ? string.Empty : $" ({redoKeys})";
		string? redoDesc = FileOperationService.Instance.NextRedoDescription;
		RedoOperationTooltip = canRedo && !string.IsNullOrEmpty(redoDesc)
			? LocalizationManager.FormatText(AppStrings.FileOpVm_Tooltip_RedoWithDescFormat, redoDesc, redoSuffix)
			: LocalizationManager.FormatText(AppStrings.FileOpVm_Tooltip_RedoPlainFormat, redoSuffix);

		UndoFileOperationCommand.RaiseCanExecuteChanged();
		RedoFileOperationCommand.RaiseCanExecuteChanged();
	}

	#endregion

	#region M5 系统集成、双轨制菜单动作与防抖实时目录同步

	public void OpenTerminalAt(string directoryPath, TerminalKind kind = TerminalKind.AutoPreferred) {
		if (ShellIntegrationService.Instance.OpenTerminal(directoryPath, kind)) {
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_TerminalLaunchedFormat, directoryPath);
		} else {
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_TerminalFailedFormat, directoryPath);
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
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_PropsFailedFormat, targetPath);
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
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_PropsMultiFailedFormat, targetPaths.Count.ToString("N0"));
		}
	}

	public void ShowOpenWithForPath(string filePath) {
		nint hwnd = QueryOwnerHwnd?.Invoke() ?? 0;
		PendingEnteredItemMemory? pending = ActiveTab is not null && FindEntryIndexByFullPath(ActiveTab.Entries, filePath) >= 0
			? TryCreatePendingEnteredMemory(ActiveTab, filePath)
			: null;
		if (!ShellIntegrationService.Instance.ShowOpenWithDialog(hwnd, filePath)) {
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_OpenWithFailedFormat, Path.GetFileName(filePath));
			return;
		}
		CommitEnteredItemMemory(pending);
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
				StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_UnpinnedFormat, capturedTitle);
				PublishUndoToast(
					LocalizationManager.FormatText(AppStrings.FileOpVm_Status_UnpinnedFormat, capturedTitle),
					IconNameEnum.PinOff_Regular,
					() => {
						if (QuickAccessService.Instance.PinAt(capturedPath, capturedIndex, capturedTitle, capturedIcon)) {
							StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_RestoredPinFormat, capturedTitle);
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
				string pinDisplay = !string.IsNullOrWhiteSpace(customTitle)
					? customTitle
					: ExplorerLocation.FromLocalPath(directoryPath).DisplayName;
				StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_PinnedFormat, pinDisplay);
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
				StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_PinnedFormat, loc.DisplayName);
			} else if (addedCount > 1) {
				StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_PinnedMultiFormat, addedCount);
			} else if (movedCount > 0) {
				StatusMetricsText = AppStrings.FileOpVm_Status_ReorderedQuickAccess;
			}

			if (ActiveTab is not null && ActiveTab.CurrentLocation.Kind == LocationKind.QuickAccess) {
				_ = NavigateTabAsync(ActiveTab, ExplorerLocation.QuickAccess, recordHistory: false, syncTree: false);
			}
			RaiseCommandBarContextualStateChanged();
		} else {
			StatusMetricsText = AppStrings.FileOpVm_Status_AlreadyInQuickAccess;
		}
	}

	public void PromptRenameQuickAccessPin(string directoryPath, string currentTitle) {
		if (string.IsNullOrWhiteSpace(directoryPath)) {
			return;
		}

		TextPromptDialogParameter param = new(
			DialogTitle: AppStrings.FileOpVm_Dialog_RenamePinTitle,
			PromptLabel: LocalizationManager.FormatText(AppStrings.FileOpVm_Dialog_RenamePinPromptFormat, directoryPath),
			InitialText: string.IsNullOrWhiteSpace(currentTitle) ? Path.GetFileName(directoryPath) : currentTitle,
			ConfirmButtonText: AppStrings.Common_Ok
		);

		if (!DialogHost.ShowOKCancel<TextPromptDialog>(this, param) || string.IsNullOrWhiteSpace(param.ResultText)) {
			return;
		}

		if (QuickAccessService.Instance.Rename(directoryPath, param.ResultText)) {
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_UpdatedPinAliasFormat, param.ResultText.Trim());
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
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_CopiedSingleFormat, Path.GetFileName(norm));
		}
	}

	public void CutSpecificPathToClipboard(string targetPath) {
		if (string.IsNullOrWhiteSpace(targetPath)) {
			return;
		}
		string norm = ExplorerLocation.NormalizeLocalPath(targetPath);
		if (ExplorerClipboardService.Instance.SetFileClipboard([norm], isCut: true)) {
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_CutSingleFormat, Path.GetFileName(norm));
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
			DialogTitle: AppStrings.FileOpVm_Dialog_RenameFolderTitle,
			PromptLabel: AppStrings.FileOpVm_Dialog_RenameFolderPrompt,
			InitialText: currentName,
			ConfirmButtonText: AppStrings.Shortcut_Title_FileRename
		);
		if (!DialogHost.ShowOKCancel<TextPromptDialog>(this, param)) {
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
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_ExtractingToDirFormat, targetDirectory);
			ArchiveExtractResult extractRes = await ArchiveFileSystemProvider.Instance.ExtractItemsToDirectoryAsync(
				arch.ArchiveLocalPath,
				arch.SelectedInnerPaths,
				targetDirectory,
				baseInnerFolderToStrip: arch.BaseInnerFolder
			);
			if (!extractRes.IsSuccess) {
				StatusMetricsText = extractRes.ErrorMessage ?? AppStrings.FileOpVm_Status_ExtractPasteFailed;
				if (QueryOwnerHwnd is not null && !string.IsNullOrEmpty(extractRes.ErrorMessage)) {
					MessageBoxService.ShowError(extractRes.ErrorMessage);
				}
				return;
			}
			await RefreshAffectedDirectoriesAsync(
				[targetDirectory],
				preferredSelectionPaths: extractRes.CreatedTopLevelPaths,
				statusMetricsOverride: LocalizationManager.FormatText(AppStrings.FileOpVm_Status_ExtractedFromArchiveFormat, extractRes.ExtractedFileCount.ToString("N0"))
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
				LocalizationManager.FormatText(AppStrings.FileOp_Desc_MoveItemsFormat, payload.FilePaths.Count),
				() => FileOperationService.Instance.MoveAsync(payload.FilePaths, targetDirectory, ctx)
			);
			if (moveResult is null) {
				return;
			}
			ExplorerClipboardService.Instance.CompletePendingCutOperation();
			await RefreshAfterFileOperationAsync(moveResult, refreshTree: true);
			string folderMoveMsg = payload.FilePaths.Count == 1
				? LocalizationManager.FormatText(AppStrings.FileOpVm_Toast_MovedSingleFormat, Path.GetFileName(payload.FilePaths[0]))
				: LocalizationManager.FormatText(AppStrings.FileOpVm_Toast_MovedMultiFormat, payload.FilePaths.Count);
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
				? LocalizationManager.FormatText(AppStrings.FileOpVm_Dialog_PickMoveDestFormat, sources.Count)
				: LocalizationManager.FormatText(AppStrings.FileOpVm_Dialog_PickCopyDestFormat, sources.Count),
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
			MessageBoxService.ShowWarning(LocalizationManager.FormatText(AppStrings.FileOpVm_Warn_DestFolderMissingFormat, targetDir));
			FileTransferTargetsService.Instance.RemoveTarget(targetDir);
			return;
		}

		if (FileTransferTargetsService.IsTargetInsideAnySourceDirectory(sources, targetDir, out string? conflict)) {
			MessageBoxService.ShowWarning(LocalizationManager.FormatText(isMove ? AppStrings.FileOpVm_Warn_MoveIntoSelfFormat : AppStrings.FileOpVm_Warn_CopyIntoSelfFormat, conflict));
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
				StatusMetricsText = AppStrings.FileOpVm_Status_ItemsAlreadyInDest;
				return;
			}
		}

		FileOperationContext ctx = BuildFileOperationContext();
		if (isMove) {
			FileOperationResult? moveResult = await ExecuteOperationWithLockRecoveryAsync(
				sources,
				LocalizationManager.FormatText(AppStrings.FileOp_Desc_MoveItemsFormat, sources.Count),
				() => FileOperationService.Instance.MoveAsync(sources, targetDir, ctx)
			);
			if (moveResult is null) {
				return;
			}
			FileTransferTargetsService.Instance.RecordTarget(targetDir);
			await RefreshAfterFileOperationAsync(moveResult, refreshTree: true);
			string targetName = RecentVisitedLocationsService.ResolveDisplayName(targetDir);
			string msg = sources.Count == 1
				? LocalizationManager.FormatText(AppStrings.FileOpVm_Toast_MovedSingleToFormat, Path.GetFileName(sources[0]), targetName)
				: LocalizationManager.FormatText(AppStrings.FileOpVm_Toast_MovedMultiToFormat, sources.Count, targetName);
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
			? LocalizationManager.FormatText(AppStrings.FileOpVm_Toast_CopiedSingleToFormat, Path.GetFileName(sources[0]), copyTargetName)
			: LocalizationManager.FormatText(AppStrings.FileOpVm_Toast_CopiedMultiToFormat, sources.Count, copyTargetName);
		PublishFileOperationUndoToast(copyMsg, IconNameEnum.Copy_Regular);
	}

	public async Task CreateSubfolderUnderTreeNodeAsync(FolderTreeNode node) {
		if (node is null || node.Location.Kind != LocationKind.LocalPath || string.IsNullOrEmpty(node.Location.Path)) {
			return;
		}

		FileOperationResult result = await FileOperationService.Instance.CreateFolderAsync(
			node.Location.Path,
			preferredName: AppStrings.FileOp_CreateFolderDefaultName,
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
			LocalizationManager.FormatText(AppStrings.FileOpVm_Op_DeleteNamedFormat, Path.GetFileName(targetPath)),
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
				LocalizationManager.FormatText(AppStrings.FileOpVm_Toast_RecycledSingleFormat, string.IsNullOrEmpty(leaf) ? targetPath : leaf),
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
			StatusMetricsText = LocalizationManager.FormatText(AppStrings.FileOpVm_Status_CopiedValueFormat, piece);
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
				? LocalizationManager.FormatText(AppStrings.FileOpVm_Status_CopiedValueFormat, sb)
				: LocalizationManager.FormatText(AppStrings.FileOpVm_Status_CopiedGroupPathsFormat, copied.ToString("N0"));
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
				? LocalizationManager.FormatText(AppStrings.FileOpVm_Status_CopiedValueFormat, finalText)
				: LocalizationManager.FormatText(AppStrings.FileOpVm_Status_CopiedFormattedMultiFormat, selected.Count, format);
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
				tab.FilterOrSearchStatusBadge = LocalizationManager.FormatText(AppStrings.Filter_StatusBadgeFormat, visibleEntries.Length, latestEntries.Length - hiddenNoiseCount);
			}
		}

		ApplyGroupingToTabEntries(tab, visibleEntries);
		string freePart = result.VolumeFreeBytes is long freeBytes && freeBytes >= 0
			? LocalizationManager.FormatText(AppStrings.Status_FreeSpaceSuffixFormat, FileFormatHelper.FormatSize(freeBytes))
			: string.Empty;
		string cleanPart = hiddenNoiseCount > 0 ? LocalizationManager.FormatText(AppStrings.Status_HiddenByRulesSuffixFormat, hiddenNoiseCount) : string.Empty;
		tab.StatusSummaryText = LocalizationManager.FormatText(AppStrings.Status_ItemsSummaryFormat, visibleEntries.Length, cleanPart, freePart);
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

}
