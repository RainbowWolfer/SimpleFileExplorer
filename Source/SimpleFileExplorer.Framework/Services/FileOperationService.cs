using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.Services;

public interface IFileOperationService {
	bool CanUndo { get; }

	bool CanRedo { get; }

	string? NextUndoDescription { get; }

	string? NextRedoDescription { get; }

	IReadOnlyList<string> GetUndoHistoryDescriptions(int maxCount = 25);

	IReadOnlyList<string> GetRedoHistoryDescriptions(int maxCount = 25);

	event Action? UndoHistoryChanged;

	void ClearHistory();

	Task<FileOperationResult> CopyAsync(
		IReadOnlyList<string> sourcePaths,
		string destinationFolder,
		FileOperationContext context = default
	);

	Task<FileOperationResult> MoveAsync(
		IReadOnlyList<string> sourcePaths,
		string destinationFolder,
		FileOperationContext context = default
	);

	Task<FileOperationResult> DeleteAsync(
		IReadOnlyList<string> targetPaths,
		bool permanent,
		FileOperationContext context = default
	);

	Task<FileOperationResult> RenameAsync(
		string sourcePath,
		string newName,
		FileOperationContext context = default
	);

	Task<FileOperationResult> BatchRenameAsync(
		IReadOnlyList<(string SourcePath, string NewName)> operations,
		FileOperationContext context = default
	);

	Task<FileOperationResult> CreateFolderAsync(
		string parentDirectory,
		string? preferredName = null,
		FileOperationContext context = default
	);

	Task<FileOperationResult> CreateFileAsync(
		string parentDirectory,
		string? preferredName = null,
		byte[]? initialContent = null,
		FileOperationContext context = default
	);

	Task<FileOperationResult> CreateFromTemplateAsync(
		NewItemTemplateEntry template,
		string parentDirectory,
		FileOperationContext context = default
	);

	Task<FileOperationResult> UndoAsync(FileOperationContext context = default);

	Task<FileOperationResult> RedoAsync(FileOperationContext context = default);

	Task<FileOperationResult> UndoStepsAsync(int stepCount, FileOperationContext context = default);

	Task<FileOperationResult> RedoStepsAsync(int stepCount, FileOperationContext context = default);
}

/// <summary>
/// 基于 Windows 原生 <c>IFileOperation</c> COM 接口的文件操作与 50 步撤销/重做事务服务。
/// 原生支持回收站还原、受保护目录 UAC 提权、同名合并冲突对话框与大文件进度框。
/// </summary>
public sealed class FileOperationService : IFileOperationService {
	private const int MaxUndoDepth = 50;

	public static FileOperationService Instance { get; } = new();

	private readonly object historyGate = new();
	private readonly LinkedList<IUndoableOperation> undoList = new();
	private readonly LinkedList<IUndoableOperation> redoList = new();

	public bool CanUndo {
		get {
			lock (historyGate) {
				return undoList.Count > 0;
			}
		}
	}

	public bool CanRedo {
		get {
			lock (historyGate) {
				return redoList.Count > 0;
			}
		}
	}

	public string? NextUndoDescription {
		get {
			lock (historyGate) {
				return undoList.Last?.Value.Description;
			}
		}
	}

	public string? NextRedoDescription {
		get {
			lock (historyGate) {
				return redoList.Last?.Value.Description;
			}
		}
	}

	public IReadOnlyList<string> GetUndoHistoryDescriptions(int maxCount = 25) {
		if (maxCount <= 0) {
			return [];
		}
		lock (historyGate) {
			if (undoList.Count == 0) {
				return [];
			}
			List<string> list = new(Math.Min(maxCount, undoList.Count));
			LinkedListNode<IUndoableOperation>? cursor = undoList.Last;
			while (cursor is not null && list.Count < maxCount) {
				list.Add(cursor.Value.Description);
				cursor = cursor.Previous;
			}
			return list;
		}
	}

	public IReadOnlyList<string> GetRedoHistoryDescriptions(int maxCount = 25) {
		if (maxCount <= 0) {
			return [];
		}
		lock (historyGate) {
			if (redoList.Count == 0) {
				return [];
			}
			List<string> list = new(Math.Min(maxCount, redoList.Count));
			LinkedListNode<IUndoableOperation>? cursor = redoList.Last;
			while (cursor is not null && list.Count < maxCount) {
				list.Add(cursor.Value.Description);
				cursor = cursor.Previous;
			}
			return list;
		}
	}

	public event Action? UndoHistoryChanged;

	private FileOperationService() {
	}

	public void ClearHistory() {
		lock (historyGate) {
			undoList.Clear();
			redoList.Clear();
		}
		UndoHistoryChanged?.Invoke();
	}

	public Task<FileOperationResult> CopyAsync(
		IReadOnlyList<string> sourcePaths,
		string destinationFolder,
		FileOperationContext context = default
	) => CopyCoreAsync(sourcePaths, destinationFolder, customNewNames: null, context);

	private async Task<FileOperationResult> CopyCoreAsync(
		IReadOnlyList<string> sourcePaths,
		string destinationFolder,
		IReadOnlyList<string?>? customNewNames,
		FileOperationContext context
	) {
		if (sourcePaths is null || sourcePaths.Count == 0) {
			return FileOperationResult.CreateNoOp(FileOperationKind.Copy, AppStrings.FileOp_CopyNoItems);
		}
		if (string.IsNullOrWhiteSpace(destinationFolder)) {
			return FileOperationResult.CreateInvalid(FileOperationKind.Copy, AppStrings.FileOp_DestDirEmpty);
		}

		string normDest = ExplorerLocation.NormalizeLocalPath(destinationFolder);
		List<string> validSources = new(sourcePaths.Count);
		List<string?> desiredNames = new(sourcePaths.Count);
		bool allSameParentAsDest = true;

		for (int i = 0; i < sourcePaths.Count; i++) {
			string raw = sourcePaths[i];
			if (string.IsNullOrWhiteSpace(raw)) {
				continue;
			}
			string normSrc = ExplorerLocation.NormalizeLocalPath(raw);
			string extSrc = Win32FileSystemNative.ToExtendedLengthPath(normSrc);
			bool isDir = Directory.Exists(extSrc);
			bool isFile = !isDir && File.Exists(extSrc);
			if (!isDir && !isFile) {
				continue;
			}

			if (isDir && IsSameOrSubdirectory(normSrc, normDest)) {
				return FileOperationResult.CreateInvalid(
					FileOperationKind.Copy,
					LocalizationManager.FormatText(AppStrings.FileOp_CopyIntoSelfFormat, Path.GetFileName(normSrc))
				);
			}

			string? srcParent = Path.GetDirectoryName(normSrc);
			if (srcParent is null || !string.Equals(ExplorerLocation.NormalizeLocalPath(srcParent), normDest, StringComparison.OrdinalIgnoreCase)) {
				allSameParentAsDest = false;
			}

			validSources.Add(normSrc);
			desiredNames.Add(customNewNames is not null && i < customNewNames.Count ? customNewNames[i] : null);
		}

		if (validSources.Count == 0) {
			return FileOperationResult.CreateInvalid(FileOperationKind.Copy, AppStrings.FileOp_SourceMissing);
		}

		ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
		Stopwatch opSw = Stopwatch.StartNew();
		AppLogger.Info(
			AppLogCategory.FileOps,
			$"Copy started: sources={validSources.Count} (first=\"{validSources[0]}\") -> dest=\"{normDest}\""
		);
		FileOperationResult result = await ShellFileOperationNative.RunOnStaAsync(() => {
			List<object> comObjects = [];
			try {
				int hrCreate = ShellFileOperationNative.CoCreateInstance(
					in ShellFileOperationNative.ClsidFileOperation,
					0,
					ShellFileOperationNative.ClsctxInprocServer,
					in ShellFileOperationNative.IidIFileOperation,
					out ShellFileOperationNative.IFileOperation? fileOp
				);
				if (hrCreate < 0 || fileOp is null) {
					return BuildFailureResult(FileOperationKind.Copy, hrCreate, AppStrings.FileOp_InitIFileOpFailed);
				}
				comObjects.Add(fileOp);

				if (context.OwnerHwnd != 0 && !context.SilentMode) {
					_ = fileOp.SetOwnerWindow(context.OwnerHwnd);
				}

				uint flags = BuildBaseOperationFlags(context, allowRecycle: false, requireDeleteConfirm: false);
				if (allSameParentAsDest && customNewNames is null) {
					flags |= ShellFileOperationNative.FofRenameOnCollision | ShellFileOperationNative.FofxPreserveFileExtensions;
				}
				_ = fileOp.SetOperationFlags(flags);

				ShellFileOperationNative.IShellItem? destItem = ShellFileOperationNative.TryCreateShellItem(normDest, out int hrDest);
				if (destItem is null) {
					return BuildFailureResult(FileOperationKind.Copy, hrDest, LocalizationManager.FormatText(AppStrings.FileOp_OpenDestFailedFormat, normDest));
				}
				comObjects.Add(destItem);

				List<ShellFileOperationNative.SingleItemProgressSink> sinks = new(validSources.Count);
				for (int i = 0; i < validSources.Count; i++) {
					string src = validSources[i];
					ShellFileOperationNative.IShellItem? srcItem = ShellFileOperationNative.TryCreateShellItem(src, out _);
					if (srcItem is null) {
						continue;
					}
					comObjects.Add(srcItem);

					ShellFileOperationNative.SingleItemProgressSink sink = new(src);
					int hrQueue = fileOp.CopyItem(srcItem, destItem, desiredNames[i], sink);
					if (hrQueue >= 0) {
						sinks.Add(sink);
					}
				}

				if (sinks.Count == 0) {
					return BuildFailureResult(FileOperationKind.Copy, -1, AppStrings.FileOp_CopyPrepareFailed);
				}

				int hrPerform = fileOp.PerformOperations();
				_ = fileOp.GetAnyOperationsAborted(out bool aborted);

				List<string> createdPaths = new(sinks.Count);
				List<(string SourcePath, string CreatedPath)> pairs = new(sinks.Count);
				foreach (ShellFileOperationNative.SingleItemProgressSink sink in sinks) {
					if (!string.IsNullOrEmpty(sink.CreatedFileSystemPath)) {
						createdPaths.Add(sink.CreatedFileSystemPath);
						pairs.Add((sink.SourcePath, sink.CreatedFileSystemPath));
					} else if (sink.ItemHResult >= 0 && hrPerform >= 0 && !aborted) {
						string fallback = Path.Combine(normDest, Path.GetFileName(sink.SourcePath));
						if (ExistsOnDisk(fallback)) {
							createdPaths.Add(fallback);
							pairs.Add((sink.SourcePath, fallback));
						}
					}
				}

				if (aborted || ShellFileOperationNative.IsCancelledHResult(hrPerform)) {
					return new FileOperationResult {
						Kind = FileOperationKind.Copy,
						Status = FileOperationStatus.Cancelled,
						AffectedDestinationPaths = createdPaths,
						AffectedDirectories = [normDest],
						StatusMessage = AppStrings.FileOp_CopyCancelled,
						HResult = hrPerform,
					};
				}

				if (hrPerform < 0 && createdPaths.Count == 0) {
					return BuildFailureResult(FileOperationKind.Copy, hrPerform, AppStrings.FileOp_CopyFailed);
				}

				if (createdPaths.Count > 0) {
					InvalidateDirectoryCaches([normDest]);
				}
				if (context.RecordUndo && pairs.Count > 0) {
					PushUndoOperation(new CopyUndoOperation(pairs, normDest));
				}

				return new FileOperationResult {
					Kind = FileOperationKind.Copy,
					Status = FileOperationStatus.Success,
					AffectedDestinationPaths = createdPaths,
					AffectedDirectories = [normDest],
					StatusMessage = LocalizationManager.FormatText(AppStrings.FileOp_CopySuccessFormat, createdPaths.Count),
					HResult = hrPerform,
				};
			} finally {
				for (int i = comObjects.Count - 1; i >= 0; i--) {
					ShellFileOperationNative.SafeReleaseCom(comObjects[i]);
				}
			}
		}).ConfigureAwait(false);

		return LogFileOperationResult(result, $"Copy({validSources.Count} -> \"{normDest}\")", opSw);
	}

	public Task<FileOperationResult> MoveAsync(
		IReadOnlyList<string> sourcePaths,
		string destinationFolder,
		FileOperationContext context = default
	) => MoveCoreAsync(sourcePaths, destinationFolder, customNewNames: null, context);

	private async Task<FileOperationResult> MoveCoreAsync(
		IReadOnlyList<string> sourcePaths,
		string destinationFolder,
		IReadOnlyList<string?>? customNewNames,
		FileOperationContext context
	) {
		if (sourcePaths is null || sourcePaths.Count == 0) {
			return FileOperationResult.CreateNoOp(FileOperationKind.Move, AppStrings.FileOp_MoveNoItems);
		}
		if (string.IsNullOrWhiteSpace(destinationFolder)) {
			return FileOperationResult.CreateInvalid(FileOperationKind.Move, AppStrings.FileOp_DestDirEmpty);
		}

		string normDest = ExplorerLocation.NormalizeLocalPath(destinationFolder);
		List<string> validSources = new(sourcePaths.Count);
		List<string?> desiredNames = new(sourcePaths.Count);
		HashSet<string> affectedDirs = new(StringComparer.OrdinalIgnoreCase) { normDest };

		for (int i = 0; i < sourcePaths.Count; i++) {
			string raw = sourcePaths[i];
			if (string.IsNullOrWhiteSpace(raw)) {
				continue;
			}

			string normSrc = ExplorerLocation.NormalizeLocalPath(raw);
			string extSrc = Win32FileSystemNative.ToExtendedLengthPath(normSrc);
			bool isDir = Directory.Exists(extSrc);
			bool isFile = !isDir && File.Exists(extSrc);
			if (!isDir && !isFile) {
				continue;
			}

			string? customName = customNewNames is not null && i < customNewNames.Count ? customNewNames[i] : null;
			string? srcParent = Path.GetDirectoryName(normSrc);
			if (srcParent is not null) {
				string normParent = ExplorerLocation.NormalizeLocalPath(srcParent);
				bool sameParent = string.Equals(normParent, normDest, StringComparison.OrdinalIgnoreCase);
				bool sameName = customName is null || string.Equals(customName, Path.GetFileName(normSrc), StringComparison.Ordinal);
				if (sameParent && sameName) {
					// 移动到当前原目录属无操作跳过
					continue;
				}
				_ = affectedDirs.Add(normParent);
			}

			if (isDir && IsSameOrSubdirectory(normSrc, normDest)) {
				return FileOperationResult.CreateInvalid(
					FileOperationKind.Move,
					LocalizationManager.FormatText(AppStrings.FileOp_MoveIntoSelfFormat, Path.GetFileName(normSrc))
				);
			}

			validSources.Add(normSrc);
			desiredNames.Add(customName);
		}

		if (validSources.Count == 0) {
			return FileOperationResult.CreateNoOp(FileOperationKind.Move, AppStrings.FileOp_MoveAlreadyInDest);
		}

		Stopwatch moveSw = Stopwatch.StartNew();
		AppLogger.Info(
			AppLogCategory.FileOps,
			$"Move started: sources={validSources.Count} (first=\"{validSources[0]}\") -> dest=\"{normDest}\""
		);
		using IDisposable selfUnlockScope = await ExplorerSelfHandleCoordinator.AcquireMutationScopeAsync(validSources).ConfigureAwait(false);

		FileOperationResult result = await ShellFileOperationNative.RunOnStaAsync(() => {
			List<object> comObjects = [];
			try {
				int hrCreate = ShellFileOperationNative.CoCreateInstance(
					in ShellFileOperationNative.ClsidFileOperation,
					0,
					ShellFileOperationNative.ClsctxInprocServer,
					in ShellFileOperationNative.IidIFileOperation,
					out ShellFileOperationNative.IFileOperation? fileOp
				);
				if (hrCreate < 0 || fileOp is null) {
					return BuildFailureResult(FileOperationKind.Move, hrCreate, AppStrings.FileOp_InitIFileOpFailed);
				}
				comObjects.Add(fileOp);

				if (context.OwnerHwnd != 0 && !context.SilentMode) {
					_ = fileOp.SetOwnerWindow(context.OwnerHwnd);
				}

				uint flags = BuildBaseOperationFlags(context, allowRecycle: false, requireDeleteConfirm: false);
				_ = fileOp.SetOperationFlags(flags);

				ShellFileOperationNative.IShellItem? destItem = ShellFileOperationNative.TryCreateShellItem(normDest, out int hrDest);
				if (destItem is null) {
					return BuildFailureResult(FileOperationKind.Move, hrDest, LocalizationManager.FormatText(AppStrings.FileOp_OpenDestFailedFormat, normDest));
				}
				comObjects.Add(destItem);

				List<ShellFileOperationNative.SingleItemProgressSink> sinks = new(validSources.Count);
				for (int i = 0; i < validSources.Count; i++) {
					string src = validSources[i];
					ShellFileOperationNative.IShellItem? srcItem = ShellFileOperationNative.TryCreateShellItem(src, out _);
					if (srcItem is null) {
						continue;
					}
					comObjects.Add(srcItem);

					ShellFileOperationNative.SingleItemProgressSink sink = new(src);
					int hrQueue = fileOp.MoveItem(srcItem, destItem, desiredNames[i], sink);
					if (hrQueue >= 0) {
						sinks.Add(sink);
					}
				}

				if (sinks.Count == 0) {
					return BuildFailureResult(FileOperationKind.Move, -1, AppStrings.FileOp_MovePrepareFailed);
				}

				int hrPerform = fileOp.PerformOperations();
				_ = fileOp.GetAnyOperationsAborted(out bool aborted);

				List<string> movedPaths = new(sinks.Count);
				List<(string OriginalPath, string MovedPath)> movedPairs = new(sinks.Count);
				for (int i = 0; i < sinks.Count; i++) {
					ShellFileOperationNative.SingleItemProgressSink sink = sinks[i];
					if (!string.IsNullOrEmpty(sink.CreatedFileSystemPath)) {
						movedPaths.Add(sink.CreatedFileSystemPath);
						movedPairs.Add((sink.SourcePath, sink.CreatedFileSystemPath));
					} else if (sink.ItemHResult >= 0 && hrPerform >= 0 && !aborted) {
						string targetLeaf = desiredNames[i] ?? Path.GetFileName(sink.SourcePath);
						string fallback = Path.Combine(normDest, targetLeaf);
						if (ExistsOnDisk(fallback)) {
							movedPaths.Add(fallback);
							movedPairs.Add((sink.SourcePath, fallback));
						}
					}
				}

				IReadOnlyList<string> affectedDirList = [.. affectedDirs];

				if (aborted || ShellFileOperationNative.IsCancelledHResult(hrPerform)) {
					return new FileOperationResult {
						Kind = FileOperationKind.Move,
						Status = FileOperationStatus.Cancelled,
						AffectedDestinationPaths = movedPaths,
						AffectedDirectories = affectedDirList,
						StatusMessage = AppStrings.FileOp_MoveCancelled,
						HResult = hrPerform,
					};
				}

				if (hrPerform < 0 && movedPaths.Count == 0) {
					return BuildFailureResult(FileOperationKind.Move, hrPerform, AppStrings.FileOp_MoveFailed);
				}

				if (movedPaths.Count > 0) {
					InvalidateDirectoryCaches([.. affectedDirList, .. validSources]);
				}
				if (context.RecordUndo && movedPairs.Count > 0) {
					PushUndoOperation(new MoveUndoOperation(movedPairs));
				}

				return new FileOperationResult {
					Kind = FileOperationKind.Move,
					Status = FileOperationStatus.Success,
					AffectedDestinationPaths = movedPaths,
					AffectedDirectories = affectedDirList,
					StatusMessage = LocalizationManager.FormatText(AppStrings.FileOp_MoveSuccessFormat, movedPaths.Count),
					HResult = hrPerform,
				};
			} finally {
				for (int i = comObjects.Count - 1; i >= 0; i--) {
					ShellFileOperationNative.SafeReleaseCom(comObjects[i]);
				}
			}
		}).ConfigureAwait(false);

		return LogFileOperationResult(result, $"Move({validSources.Count} -> \"{normDest}\")", moveSw);
	}

	public async Task<FileOperationResult> DeleteAsync(
		IReadOnlyList<string> targetPaths,
		bool permanent,
		FileOperationContext context = default
	) {
		FileOperationKind opKind = permanent ? FileOperationKind.PermanentDelete : FileOperationKind.DeleteToRecycleBin;
		if (targetPaths is null || targetPaths.Count == 0) {
			return FileOperationResult.CreateNoOp(opKind, AppStrings.FileOp_DeleteNoItems);
		}

		List<string> validTargets = new(targetPaths.Count);
		HashSet<string> affectedDirs = new(StringComparer.OrdinalIgnoreCase);

		foreach (string raw in targetPaths) {
			if (string.IsNullOrWhiteSpace(raw)) {
				continue;
			}
			string norm = ExplorerLocation.NormalizeLocalPath(raw);
			if (!ExistsOnDisk(norm)) {
				continue;
			}
			validTargets.Add(norm);
			string? parent = Path.GetDirectoryName(norm);
			if (!string.IsNullOrEmpty(parent)) {
				_ = affectedDirs.Add(ExplorerLocation.NormalizeLocalPath(parent));
			}
		}

		if (validTargets.Count == 0) {
			return FileOperationResult.CreateNoOp(opKind, AppStrings.FileOp_DeleteNotFound);
		}

		using IDisposable selfUnlockScope = await ExplorerSelfHandleCoordinator.AcquireMutationScopeAsync(validTargets).ConfigureAwait(false);

		FileOperationResult result = await ShellFileOperationNative.RunOnStaAsync(() => {
			List<object> comObjects = [];
			try {
				int hrCreate = ShellFileOperationNative.CoCreateInstance(
					in ShellFileOperationNative.ClsidFileOperation,
					0,
					ShellFileOperationNative.ClsctxInprocServer,
					in ShellFileOperationNative.IidIFileOperation,
					out ShellFileOperationNative.IFileOperation? fileOp
				);
				if (hrCreate < 0 || fileOp is null) {
					return BuildFailureResult(opKind, hrCreate, AppStrings.FileOp_InitIFileOpFailed);
				}
				comObjects.Add(fileOp);

				if (context.OwnerHwnd != 0 && !context.SilentMode) {
					_ = fileOp.SetOwnerWindow(context.OwnerHwnd);
				}

				uint flags = BuildBaseOperationFlags(
					context,
					allowRecycle: !permanent,
					requireDeleteConfirm: permanent && !context.SilentMode
				);
				_ = fileOp.SetOperationFlags(flags);

				List<ShellFileOperationNative.SingleItemProgressSink> sinks = new(validTargets.Count);
				foreach (string target in validTargets) {
					ShellFileOperationNative.IShellItem? item = ShellFileOperationNative.TryCreateShellItem(target, out _);
					if (item is null) {
						continue;
					}
					comObjects.Add(item);

					ShellFileOperationNative.SingleItemProgressSink sink = new(target);
					int hrQueue = fileOp.DeleteItem(item, sink);
					if (hrQueue >= 0) {
						sinks.Add(sink);
					}
				}

				if (sinks.Count == 0) {
					return BuildFailureResult(opKind, -1, AppStrings.FileOp_DeletePrepareFailed);
				}

				int hrPerform = fileOp.PerformOperations();
				_ = fileOp.GetAnyOperationsAborted(out bool aborted);

				List<RecycledItemEntry> recycledItems = [];
				int deletedCount = 0;
				foreach (ShellFileOperationNative.SingleItemProgressSink sink in sinks) {
					if (sink.ItemHResult >= 0 && !ExistsOnDisk(sink.SourcePath)) {
						deletedCount++;
						if (!permanent && (!string.IsNullOrEmpty(sink.CreatedParsingName) || !string.IsNullOrEmpty(sink.CreatedFileSystemPath))) {
							recycledItems.Add(new RecycledItemEntry(
								OriginalPath: sink.SourcePath,
								RecycledParsingName: sink.CreatedParsingName,
								RecycledFileSystemPath: sink.CreatedFileSystemPath
							));
						}
					}
				}

				IReadOnlyList<string> affectedDirList = [.. affectedDirs];

				if (aborted || ShellFileOperationNative.IsCancelledHResult(hrPerform)) {
					return new FileOperationResult {
						Kind = opKind,
						Status = FileOperationStatus.Cancelled,
						AffectedDirectories = affectedDirList,
						StatusMessage = AppStrings.FileOp_DeleteCancelled,
						HResult = hrPerform,
					};
				}

				if (hrPerform < 0 && deletedCount == 0) {
					return BuildFailureResult(opKind, hrPerform, AppStrings.FileOp_DeleteFailed);
				}

				if (deletedCount > 0) {
					InvalidateDirectoryCaches([.. affectedDirList, .. validTargets]);
					if (!permanent) {
						RecycleBinService.Instance.NotifyChanged();
					}
				}
				if (!permanent && context.RecordUndo && recycledItems.Count > 0) {
					PushUndoOperation(new RecycleDeleteUndoOperation(recycledItems));
				}

				return new FileOperationResult {
					Kind = opKind,
					Status = FileOperationStatus.Success,
					AffectedDirectories = affectedDirList,
					StatusMessage = LocalizationManager.FormatText(
						permanent ? AppStrings.FileOp_DeletePermanentSuccessFormat : AppStrings.FileOp_DeleteToRecycleBinSuccessFormat,
						deletedCount
					),
					HResult = hrPerform,
				};
			} finally {
				for (int i = comObjects.Count - 1; i >= 0; i--) {
					ShellFileOperationNative.SafeReleaseCom(comObjects[i]);
				}
			}
		}).ConfigureAwait(false);

		return LogFileOperationResult(result, $"Delete(Permanent={permanent}, Targets={targetPaths.Count}, First=\"{targetPaths[0]}\")");
	}

	public async Task<FileOperationResult> RenameAsync(
		string sourcePath,
		string newName,
		FileOperationContext context = default
	) {
		if (string.IsNullOrWhiteSpace(sourcePath)) {
			return FileOperationResult.CreateInvalid(FileOperationKind.Rename, AppStrings.FileOp_RenameSourceEmpty);
		}

		string normSrc = ExplorerLocation.NormalizeLocalPath(sourcePath);
		if (!ExistsOnDisk(normSrc)) {
			return FileOperationResult.CreateInvalid(FileOperationKind.Rename, AppStrings.FileOp_RenameMissingSource);
		}

		string? parentDir = Path.GetDirectoryName(normSrc);
		if (string.IsNullOrEmpty(parentDir)) {
			return FileOperationResult.CreateInvalid(FileOperationKind.Rename, AppStrings.FileOp_RenameRootUnsupported);
		}

		string normParent = ExplorerLocation.NormalizeLocalPath(parentDir);
		string currentName = Path.GetFileName(normSrc);
		string trimmedName = (newName ?? string.Empty).Trim();

		FileNameValidationResult validation = FileNameValidator.ValidateRename(trimmedName, normParent, currentName);
		if (!validation.IsValid) {
			return FileOperationResult.CreateInvalid(FileOperationKind.Rename, validation.ErrorMessage ?? AppStrings.FileOp_InvalidFileName);
		}
		if (validation.IsUnchanged) {
			return FileOperationResult.CreateNoOp(FileOperationKind.Rename, paths: [normSrc]);
		}

		string expectedTarget = Path.Combine(normParent, trimmedName);

		using IDisposable selfUnlockScope = await ExplorerSelfHandleCoordinator.AcquireMutationScopeAsync([normSrc]).ConfigureAwait(false);

		FileOperationResult result = await ShellFileOperationNative.RunOnStaAsync(() => {
			List<object> comObjects = [];
			try {
				int hrCreate = ShellFileOperationNative.CoCreateInstance(
					in ShellFileOperationNative.ClsidFileOperation,
					0,
					ShellFileOperationNative.ClsctxInprocServer,
					in ShellFileOperationNative.IidIFileOperation,
					out ShellFileOperationNative.IFileOperation? fileOp
				);
				if (hrCreate < 0 || fileOp is null) {
					return BuildFailureResult(FileOperationKind.Rename, hrCreate, AppStrings.FileOp_InitIFileOpFailed);
				}
				comObjects.Add(fileOp);

				if (context.OwnerHwnd != 0 && !context.SilentMode) {
					_ = fileOp.SetOwnerWindow(context.OwnerHwnd);
				}

				uint flags = BuildBaseOperationFlags(context, allowRecycle: false, requireDeleteConfirm: false);
				_ = fileOp.SetOperationFlags(flags);

				ShellFileOperationNative.IShellItem? srcItem = ShellFileOperationNative.TryCreateShellItem(normSrc, out int hrSrc);
				if (srcItem is null) {
					return BuildFailureResult(FileOperationKind.Rename, hrSrc, LocalizationManager.FormatText(AppStrings.FileOp_LocateItemFailedFormat, normSrc));
				}
				comObjects.Add(srcItem);

				ShellFileOperationNative.SingleItemProgressSink sink = new(normSrc);
				int hrQueue = fileOp.RenameItem(srcItem, trimmedName, sink);
				if (hrQueue < 0) {
					return BuildFailureResult(FileOperationKind.Rename, hrQueue, AppStrings.FileOp_RenamePrepareFailed);
				}

				int hrPerform = fileOp.PerformOperations();
				_ = fileOp.GetAnyOperationsAborted(out bool aborted);

				if (aborted || ShellFileOperationNative.IsCancelledHResult(hrPerform)) {
					return new FileOperationResult {
						Kind = FileOperationKind.Rename,
						Status = FileOperationStatus.Cancelled,
						AffectedDirectories = [normParent],
						StatusMessage = AppStrings.FileOp_RenameCancelled,
						HResult = hrPerform,
					};
				}

				string actualTarget = !string.IsNullOrEmpty(sink.CreatedFileSystemPath)
					? sink.CreatedFileSystemPath
					: expectedTarget;

				if (hrPerform < 0 || sink.ItemHResult < 0 || !ExistsOnDisk(actualTarget)) {
					int errHr = sink.ItemHResult < 0 ? sink.ItemHResult : hrPerform;
					return BuildFailureResult(FileOperationKind.Rename, errHr, LocalizationManager.FormatText(AppStrings.FileOp_RenameFailedFormat, currentName));
				}

				InvalidateDirectoryCaches([normSrc, actualTarget, normParent]);
				if (context.RecordUndo) {
					PushUndoOperation(new RenameUndoOperation(normSrc, actualTarget));
				}

				return new FileOperationResult {
					Kind = FileOperationKind.Rename,
					Status = FileOperationStatus.Success,
					AffectedDestinationPaths = [actualTarget],
					AffectedDirectories = [normParent],
					StatusMessage = LocalizationManager.FormatText(AppStrings.FileOp_RenameSuccessFormat, Path.GetFileName(actualTarget)),
					HResult = hrPerform,
				};
			} finally {
				for (int i = comObjects.Count - 1; i >= 0; i--) {
					ShellFileOperationNative.SafeReleaseCom(comObjects[i]);
				}
			}
		}).ConfigureAwait(false);

		return LogFileOperationResult(result, $"Rename(\"{sourcePath}\" -> \"{newName}\")");
	}

	public async Task<FileOperationResult> BatchRenameAsync(
		IReadOnlyList<(string SourcePath, string NewName)> operations,
		FileOperationContext context = default
	) {
		if (operations is null || operations.Count == 0) {
			return FileOperationResult.CreateNoOp(FileOperationKind.BatchRename, AppStrings.FileOp_BatchRenameNoItems);
		}

		List<(string SourcePath, string ParentDir, string TargetPath, string NewName)> planned = new(operations.Count);
		HashSet<string> vacatingSources = new(StringComparer.OrdinalIgnoreCase);
		HashSet<string> targetCheckSet = new(StringComparer.OrdinalIgnoreCase);
		HashSet<string> affectedDirs = new(StringComparer.OrdinalIgnoreCase);

		for (int i = 0; i < operations.Count; i++) {
			(string rawSrc, string rawNewName) = operations[i];
			if (string.IsNullOrWhiteSpace(rawSrc)) {
				continue;
			}

			string normSrc = ExplorerLocation.NormalizeLocalPath(rawSrc);
			if (!ExistsOnDisk(normSrc)) {
				return FileOperationResult.CreateInvalid(FileOperationKind.BatchRename, LocalizationManager.FormatText(AppStrings.FileOp_BatchRenameMissingSourceFormat, Path.GetFileName(normSrc)));
			}

			string? parentDir = Path.GetDirectoryName(normSrc);
			if (string.IsNullOrEmpty(parentDir)) {
				return FileOperationResult.CreateInvalid(FileOperationKind.BatchRename, AppStrings.FileOp_BatchRenameRootUnsupported);
			}

			string normParent = ExplorerLocation.NormalizeLocalPath(parentDir);
			string currentLeaf = Path.GetFileName(normSrc);
			string trimmedNew = (rawNewName ?? string.Empty).Trim();
			if (string.Equals(currentLeaf, trimmedNew, StringComparison.Ordinal)) {
				continue;
			}

			FileNameValidationResult syntaxCheck = FileNameValidator.ValidateRename(trimmedNew, parentDirectory: string.Empty, currentName: null);
			if (!syntaxCheck.IsValid) {
				return FileOperationResult.CreateInvalid(
					FileOperationKind.BatchRename,
					LocalizationManager.FormatText(AppStrings.FileOp_BatchRenameInvalidFormat, trimmedNew, syntaxCheck.ErrorMessage)
				);
			}

			string normTarget = ExplorerLocation.NormalizeLocalPath(Path.Combine(normParent, trimmedNew));
			if (!targetCheckSet.Add(normTarget)) {
				return FileOperationResult.CreateInvalid(FileOperationKind.BatchRename, LocalizationManager.FormatText(AppStrings.FileOp_BatchRenameDuplicateTargetFormat, trimmedNew));
			}

			if (!string.Equals(normSrc, normTarget, StringComparison.OrdinalIgnoreCase)) {
				_ = vacatingSources.Add(normSrc);
			}
			_ = affectedDirs.Add(normParent);
			planned.Add((normSrc, normParent, normTarget, trimmedNew));
		}

		if (planned.Count == 0) {
			return FileOperationResult.CreateNoOp(FileOperationKind.BatchRename, AppStrings.FileOp_BatchRenameNoChanges);
		}

		for (int i = 0; i < planned.Count; i++) {
			(string src, string _, string target, string newLeaf) = planned[i];
			bool isCaseOnly = string.Equals(src, target, StringComparison.OrdinalIgnoreCase);
			if (!isCaseOnly && !vacatingSources.Contains(target) && ExistsOnDisk(target)) {
				return FileOperationResult.CreateInvalid(FileOperationKind.BatchRename, LocalizationManager.FormatText(AppStrings.FileOp_BatchRenameTargetExistsFormat, newLeaf));
			}
		}

		HashSet<string> allPlannedTargetSet = new(planned.Count, StringComparer.OrdinalIgnoreCase);
		List<string> plannedSources = new(planned.Count);
		for (int i = 0; i < planned.Count; i++) {
			_ = allPlannedTargetSet.Add(planned[i].TargetPath);
			plannedSources.Add(planned[i].SourcePath);
		}

		using IDisposable selfUnlockScope = await ExplorerSelfHandleCoordinator.AcquireMutationScopeAsync(plannedSources).ConfigureAwait(false);

		return await Task.Run(() => {
			string batchTag = Guid.NewGuid().ToString("N")[..8];
			string[] currentPaths = new string[planned.Count];
			List<(int Index, string FromPath, string ToPath)> rollbackSteps = new(planned.Count * 2);

			for (int i = 0; i < planned.Count; i++) {
				currentPaths[i] = planned[i].SourcePath;
			}

			try {
				// 阶段 1：凡源路径本身落在本次批次任意目标路径集合中（含仅大小写变更、移位编号被后项占用、名称互换），先腾空至临时中转名
				for (int i = 0; i < planned.Count; i++) {
					(string src, string parentDir, string _, string _) = planned[i];
					if (!allPlannedTargetSet.Contains(src)) {
						continue;
					}

					string tempPath = Path.Combine(parentDir, $".__sfe_ren_{batchTag}_{i}.tmp");
					if (!TryMoveFileSystemEntry(src, tempPath, out int win32Err)) {
						RollbackExecutedMoves(rollbackSteps);
						int hr = HResultFromWin32(win32Err);
						return BuildFailureResult(FileOperationKind.BatchRename, hr, LocalizationManager.FormatText(AppStrings.FileOp_RenameFailedFormat, Path.GetFileName(src)));
					}

					rollbackSteps.Add((i, src, tempPath));
					currentPaths[i] = tempPath;
				}

				// 阶段 2：全部落位至最终目标名称
				for (int i = 0; i < planned.Count; i++) {
					string fromPath = currentPaths[i];
					(string origSrc, string _, string target, string _) = planned[i];
					if (string.Equals(fromPath, target, StringComparison.Ordinal)) {
						continue;
					}

					if (!TryMoveFileSystemEntry(fromPath, target, out int win32Err)) {
						RollbackExecutedMoves(rollbackSteps);
						int hr = HResultFromWin32(win32Err);
						return BuildFailureResult(FileOperationKind.BatchRename, hr, LocalizationManager.FormatText(AppStrings.FileOp_RenameFailedFormat, Path.GetFileName(origSrc)));
					}

					rollbackSteps.Add((i, fromPath, target));
					currentPaths[i] = target;
				}

				List<string> finalPaths = new(planned.Count);
				List<(string OldFullPath, string NewFullPath)> completedPairs = new(planned.Count);
				List<string> cacheInvalidationPaths = new((planned.Count * 2) + affectedDirs.Count);

				for (int i = 0; i < planned.Count; i++) {
					finalPaths.Add(planned[i].TargetPath);
					completedPairs.Add((planned[i].SourcePath, planned[i].TargetPath));
					cacheInvalidationPaths.Add(planned[i].SourcePath);
					cacheInvalidationPaths.Add(planned[i].TargetPath);
				}

				foreach (string dir in affectedDirs) {
					cacheInvalidationPaths.Add(dir);
					ShellFileOperationNative.SHChangeNotify(
						ShellFileOperationNative.ShcneUpdatedir,
						ShellFileOperationNative.ShcnfPathW,
						dir,
						null
					);
				}

				InvalidateDirectoryCaches(cacheInvalidationPaths);
				if (context.RecordUndo && completedPairs.Count > 0) {
					PushUndoOperation(new BatchRenameUndoOperation(completedPairs));
				}

				return LogFileOperationResult(new FileOperationResult {
					Kind = FileOperationKind.BatchRename,
					Status = FileOperationStatus.Success,
					AffectedDestinationPaths = finalPaths,
					AffectedDirectories = [.. affectedDirs],
					StatusMessage = LocalizationManager.FormatText(AppStrings.FileOp_BatchRenameSuccessFormat, completedPairs.Count),
				}, $"BatchRename({completedPairs.Count})");
			} catch (Exception ex) {
				AppLogger.Error(AppLogCategory.FileOps, "BatchRename", ex, $"Batch rename failed; rolling back {rollbackSteps.Count} step(s)");
				RollbackExecutedMoves(rollbackSteps);
				return new FileOperationResult {
					Kind = FileOperationKind.BatchRename,
					Status = FileOperationStatus.Failed,
					ErrorMessage = LocalizationManager.FormatText(AppStrings.FileOp_BatchRenameFailedFormat, ex.Message),
					HResult = Marshal.GetHRForException(ex),
				};
			}
		}).ConfigureAwait(false);
	}

	private static bool TryMoveFileSystemEntry(string sourcePath, string destinationPath, out int win32Error) {
		string extSrc = Win32FileSystemNative.ToExtendedLengthPath(sourcePath);
		string extDst = Win32FileSystemNative.ToExtendedLengthPath(destinationPath);
		if (MoveFileExW(extSrc, extDst, dwFlags: 0)) {
			win32Error = 0;
			return true;
		}
		win32Error = Marshal.GetLastWin32Error();
		return false;
	}

	private static void RollbackExecutedMoves(List<(int Index, string FromPath, string ToPath)> executedSteps) {
		for (int i = executedSteps.Count - 1; i >= 0; i--) {
			(int _, string fromPath, string toPath) = executedSteps[i];
			try {
				_ = TryMoveFileSystemEntry(toPath, fromPath, out _);
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
	}

	private static int HResultFromWin32(int win32Error) {
		if (win32Error <= 0) {
			return win32Error;
		}
		return unchecked((int)(0x80070000 | ((uint)win32Error & 0xFFFF)));
	}

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool MoveFileExW(
		string lpExistingFileName,
		string lpNewFileName,
		uint dwFlags
	);

	public async Task<FileOperationResult> CreateFolderAsync(
		string parentDirectory,
		string? preferredName = null,
		FileOperationContext context = default
	) {
		if (string.IsNullOrWhiteSpace(parentDirectory)) {
			return FileOperationResult.CreateInvalid(FileOperationKind.CreateFolder, AppStrings.FileOp_ParentDirEmpty);
		}

		string normParent = ExplorerLocation.NormalizeLocalPath(parentDirectory);
		if (!Directory.Exists(Win32FileSystemNative.ToExtendedLengthPath(normParent))) {
			return FileOperationResult.CreateInvalid(FileOperationKind.CreateFolder, LocalizationManager.FormatText(AppStrings.FileOp_DirNotFoundFormat, normParent));
		}

		string template = string.IsNullOrWhiteSpace(preferredName) ? AppStrings.FileOp_CreateFolderDefaultName : preferredName.Trim();
		string folderName = FileNameValidator.GenerateUniqueName(normParent, template, isDirectory: true);
		string targetFullPath = Path.Combine(normParent, folderName);

		return await Task.Run(() => {
			try {
				string extTarget = Win32FileSystemNative.ToExtendedLengthPath(targetFullPath);
				_ = Directory.CreateDirectory(extTarget);
				ShellFileOperationNative.SHChangeNotify(
					ShellFileOperationNative.ShcneMkdir,
					ShellFileOperationNative.ShcnfPathW,
					targetFullPath,
					null
				);

				InvalidateDirectoryCaches([normParent]);
				if (context.RecordUndo) {
					PushUndoOperation(new CreateItemUndoOperation(targetFullPath, isDirectory: true, initialContent: null));
				}

				return LogFileOperationResult(new FileOperationResult {
					Kind = FileOperationKind.CreateFolder,
					Status = FileOperationStatus.Success,
					AffectedDestinationPaths = [targetFullPath],
					AffectedDirectories = [normParent],
					StatusMessage = LocalizationManager.FormatText(AppStrings.FileOp_CreateFolderSuccessFormat, folderName),
				}, $"CreateFolder(\"{targetFullPath}\")");
			} catch (Exception ex) {
				AppLogger.Error(AppLogCategory.FileOps, "CreateFolder", ex, $"Failed to create folder: {targetFullPath}");
				return new FileOperationResult {
					Kind = FileOperationKind.CreateFolder,
					Status = FileOperationStatus.Failed,
					ErrorMessage = LocalizationManager.FormatText(AppStrings.FileOp_CreateFolderFailedFormat, ex.Message),
				};
			}
		}).ConfigureAwait(false);
	}

	public async Task<FileOperationResult> CreateFileAsync(
		string parentDirectory,
		string? preferredName = null,
		byte[]? initialContent = null,
		FileOperationContext context = default
	) {
		if (string.IsNullOrWhiteSpace(parentDirectory)) {
			return FileOperationResult.CreateInvalid(FileOperationKind.CreateFile, AppStrings.FileOp_ParentDirEmpty);
		}

		string normParent = ExplorerLocation.NormalizeLocalPath(parentDirectory);
		if (!Directory.Exists(Win32FileSystemNative.ToExtendedLengthPath(normParent))) {
			return FileOperationResult.CreateInvalid(FileOperationKind.CreateFile, LocalizationManager.FormatText(AppStrings.FileOp_DirNotFoundFormat, normParent));
		}

		string template = string.IsNullOrWhiteSpace(preferredName) ? AppStrings.FileOp_CreateFileDefaultName : preferredName.Trim();
		string fileName = FileNameValidator.GenerateUniqueName(normParent, template, isDirectory: false);
		string targetFullPath = Path.Combine(normParent, fileName);

		return await Task.Run(() => {
			try {
				string extTarget = Win32FileSystemNative.ToExtendedLengthPath(targetFullPath);
				byte[] payload = initialContent ?? [];
				using (FileStream fs = new(extTarget, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
					if (payload.Length > 0) {
						fs.Write(payload, 0, payload.Length);
					}
				}

				ShellFileOperationNative.SHChangeNotify(
					ShellFileOperationNative.ShcneCreate,
					ShellFileOperationNative.ShcnfPathW,
					targetFullPath,
					null
				);

				InvalidateDirectoryCaches([normParent]);
				if (context.RecordUndo) {
					PushUndoOperation(new CreateItemUndoOperation(targetFullPath, isDirectory: false, initialContent: payload));
				}

				return LogFileOperationResult(new FileOperationResult {
					Kind = FileOperationKind.CreateFile,
					Status = FileOperationStatus.Success,
					AffectedDestinationPaths = [targetFullPath],
					AffectedDirectories = [normParent],
					StatusMessage = LocalizationManager.FormatText(AppStrings.FileOp_CreateFileSuccessFormat, fileName),
				}, $"CreateFile(\"{targetFullPath}\")");
			} catch (Exception ex) {
				AppLogger.Error(AppLogCategory.FileOps, "CreateFile", ex, $"Failed to create file: {targetFullPath}");
				return new FileOperationResult {
					Kind = FileOperationKind.CreateFile,
					Status = FileOperationStatus.Failed,
					ErrorMessage = LocalizationManager.FormatText(AppStrings.FileOp_CreateFileFailedFormat, ex.Message),
				};
			}
		}).ConfigureAwait(false);
	}

	public async Task<FileOperationResult> CreateFromTemplateAsync(
		NewItemTemplateEntry template,
		string parentDirectory,
		FileOperationContext context = default
	) {
		if (template is null) {
			return FileOperationResult.CreateInvalid(FileOperationKind.CreateFile, AppStrings.FileOp_TemplateDefEmpty);
		}
		if (string.IsNullOrWhiteSpace(parentDirectory)) {
			return FileOperationResult.CreateInvalid(FileOperationKind.CreateFile, AppStrings.FileOp_ParentDirEmpty);
		}

		string normParent = ExplorerLocation.NormalizeLocalPath(parentDirectory);
		if (!Directory.Exists(Win32FileSystemNative.ToExtendedLengthPath(normParent))) {
			return FileOperationResult.CreateInvalid(FileOperationKind.CreateFile, LocalizationManager.FormatText(AppStrings.FileOp_DirNotFoundFormat, normParent));
		}

		if (template.Source == NewItemTemplateSource.UserTemplateDirectory) {
			if (string.IsNullOrWhiteSpace(template.TemplateSourcePath)) {
				return FileOperationResult.CreateInvalid(FileOperationKind.CreateFolder, AppStrings.FileOp_FolderTemplateInvalid);
			}
			string normSrcDir = ExplorerLocation.NormalizeLocalPath(template.TemplateSourcePath);
			if (!Directory.Exists(Win32FileSystemNative.ToExtendedLengthPath(normSrcDir))) {
				return FileOperationResult.CreateInvalid(FileOperationKind.CreateFolder, LocalizationManager.FormatText(AppStrings.FileOp_FolderTemplateMissingFormat, normSrcDir));
			}
			if (IsSameOrSubdirectory(normSrcDir, normParent)) {
				return FileOperationResult.CreateInvalid(FileOperationKind.CreateFolder, AppStrings.FileOp_FolderTemplateIntoSelf);
			}

			string baseFolderName = string.IsNullOrWhiteSpace(template.PreferredCreateName)
				? Path.GetFileName(normSrcDir)
				: template.PreferredCreateName.Trim();
			string uniqueFolderName = FileNameValidator.GenerateUniqueName(normParent, baseFolderName, isDirectory: true);
			FileOperationResult copyRes = await CopyCoreAsync([normSrcDir], normParent, [uniqueFolderName], context).ConfigureAwait(false);
			if (!copyRes.IsSuccess) {
				return copyRes;
			}
			return new FileOperationResult {
				Kind = FileOperationKind.CreateFolder,
				Status = FileOperationStatus.Success,
				AffectedDestinationPaths = copyRes.AffectedDestinationPaths,
				AffectedDirectories = copyRes.AffectedDirectories,
				StatusMessage = LocalizationManager.FormatText(AppStrings.FileOp_CreateFolderFromTemplateSuccessFormat, uniqueFolderName),
			};
		}

		if (!string.IsNullOrWhiteSpace(template.TemplateSourcePath)) {
			string normSrcFile = ExplorerLocation.NormalizeLocalPath(template.TemplateSourcePath);
			string extSrcFile = Win32FileSystemNative.ToExtendedLengthPath(normSrcFile);
			if (!File.Exists(extSrcFile)) {
				return FileOperationResult.CreateInvalid(FileOperationKind.CreateFile, LocalizationManager.FormatText(AppStrings.FileOp_FileTemplateMissingFormat, normSrcFile));
			}

			try {
				FileInfo fi = new(extSrcFile);
				if (fi.Length <= 16L * 1024L * 1024L) {
					byte[] templateBytes = await File.ReadAllBytesAsync(extSrcFile).ConfigureAwait(false);
					return await CreateFileAsync(normParent, template.PreferredCreateName, templateBytes, context).ConfigureAwait(false);
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}

			string uniqueFileName = FileNameValidator.GenerateUniqueName(normParent, template.PreferredCreateName, isDirectory: false);
			FileOperationResult largeCopyRes = await CopyCoreAsync([normSrcFile], normParent, [uniqueFileName], context).ConfigureAwait(false);
			if (largeCopyRes.IsSuccess && largeCopyRes.AffectedDestinationPaths.Count > 0) {
				ClearReadOnlyFlagQuietly(largeCopyRes.AffectedDestinationPaths[0]);
			}
			return largeCopyRes;
		}

		return await CreateFileAsync(normParent, template.PreferredCreateName, template.InitialBytes, context).ConfigureAwait(false);
	}

	private static void ClearReadOnlyFlagQuietly(string filePath) {
		try {
			string extPath = Win32FileSystemNative.ToExtendedLengthPath(filePath);
			FileAttributes attrs = File.GetAttributes(extPath);
			if ((attrs & FileAttributes.ReadOnly) != 0) {
				File.SetAttributes(extPath, attrs & ~FileAttributes.ReadOnly);
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	public async Task<FileOperationResult> UndoAsync(FileOperationContext context = default) {
		IUndoableOperation? op;
		lock (historyGate) {
			if (undoList.Last is null) {
				return FileOperationResult.CreateNoOp(FileOperationKind.Undo, AppStrings.FileOp_UndoNoOp);
			}
			op = undoList.Last.Value;
			undoList.RemoveLast();
		}
		UndoHistoryChanged?.Invoke();

		FileOperationContext nonRecording = context with { RecordUndo = false };
		FileOperationResult result = await op.UndoAsync(this, nonRecording).ConfigureAwait(false);
		if (result.IsSuccess) {
			InvalidateDirectoryCaches(result.AffectedDirectories);
			lock (historyGate) {
				redoList.AddLast(op);
				while (redoList.Count > MaxUndoDepth) {
					redoList.RemoveFirst();
				}
			}
			UndoHistoryChanged?.Invoke();
			return new FileOperationResult {
				Kind = FileOperationKind.Undo,
				Status = FileOperationStatus.Success,
				AffectedDestinationPaths = result.AffectedDestinationPaths,
				AffectedDirectories = result.AffectedDirectories,
				StatusMessage = LocalizationManager.FormatText(AppStrings.FileOp_UndoSuccessFormat, op.Description),
			};
		}

		// 若操作被用户取消，放回撤销栈顶
		if (result.Status == FileOperationStatus.Cancelled) {
			lock (historyGate) {
				undoList.AddLast(op);
			}
			UndoHistoryChanged?.Invoke();
		}

		return new FileOperationResult {
			Kind = FileOperationKind.Undo,
			Status = result.Status,
			AffectedDirectories = result.AffectedDirectories,
			StatusMessage = result.StatusMessage,
			ErrorMessage = result.ErrorMessage ?? LocalizationManager.FormatText(AppStrings.FileOp_UndoFailedFormat, op.Description),
			HResult = result.HResult,
		};
	}

	public async Task<FileOperationResult> RedoAsync(FileOperationContext context = default) {
		IUndoableOperation? op;
		lock (historyGate) {
			if (redoList.Last is null) {
				return FileOperationResult.CreateNoOp(FileOperationKind.Redo, AppStrings.FileOp_RedoNoOp);
			}
			op = redoList.Last.Value;
			redoList.RemoveLast();
		}
		UndoHistoryChanged?.Invoke();

		FileOperationContext nonRecording = context with { RecordUndo = false };
		FileOperationResult result = await op.RedoAsync(this, nonRecording).ConfigureAwait(false);
		if (result.IsSuccess) {
			InvalidateDirectoryCaches(result.AffectedDirectories);
			lock (historyGate) {
				undoList.AddLast(op);
				while (undoList.Count > MaxUndoDepth) {
					undoList.RemoveFirst();
				}
			}
			UndoHistoryChanged?.Invoke();
			return new FileOperationResult {
				Kind = FileOperationKind.Redo,
				Status = FileOperationStatus.Success,
				AffectedDestinationPaths = result.AffectedDestinationPaths,
				AffectedDirectories = result.AffectedDirectories,
				StatusMessage = LocalizationManager.FormatText(AppStrings.FileOp_RedoSuccessFormat, op.Description),
			};
		}

		if (result.Status == FileOperationStatus.Cancelled) {
			lock (historyGate) {
				redoList.AddLast(op);
			}
			UndoHistoryChanged?.Invoke();
		}

		return new FileOperationResult {
			Kind = FileOperationKind.Redo,
			Status = result.Status,
			AffectedDirectories = result.AffectedDirectories,
			StatusMessage = result.StatusMessage,
			ErrorMessage = result.ErrorMessage ?? LocalizationManager.FormatText(AppStrings.FileOp_RedoFailedFormat, op.Description),
			HResult = result.HResult,
		};
	}

	public async Task<FileOperationResult> UndoStepsAsync(int stepCount, FileOperationContext context = default) {
		if (stepCount <= 0) {
			return FileOperationResult.CreateNoOp(FileOperationKind.Undo, AppStrings.FileOp_UndoNoOp);
		}
		if (stepCount == 1) {
			return await UndoAsync(context).ConfigureAwait(false);
		}

		int completed = 0;
		HashSet<string> affectedDirs = new(StringComparer.OrdinalIgnoreCase);
		IReadOnlyList<string> lastDestPaths = [];
		FileOperationResult? abortedStep = null;

		for (int i = 0; i < stepCount; i++) {
			FileOperationResult stepRes = await UndoAsync(context).ConfigureAwait(false);
			foreach (string dir in stepRes.AffectedDirectories) {
				if (!string.IsNullOrWhiteSpace(dir)) {
					_ = affectedDirs.Add(dir);
				}
			}
			if (!stepRes.IsSuccess) {
				if (completed == 0) {
					return stepRes;
				}
				abortedStep = stepRes;
				break;
			}
			completed++;
			lastDestPaths = stepRes.AffectedDestinationPaths;
		}

		string summary = abortedStep is null
			? LocalizationManager.FormatText(AppStrings.FileOp_UndoMultiSuccessFormat, completed)
			: LocalizationManager.FormatText(AppStrings.FileOp_UndoMultiPartialFormat, completed);
		return new FileOperationResult {
			Kind = FileOperationKind.Undo,
			Status = FileOperationStatus.Success,
			AffectedDirectories = [.. affectedDirs],
			AffectedDestinationPaths = lastDestPaths,
			StatusMessage = summary,
		};
	}

	public async Task<FileOperationResult> RedoStepsAsync(int stepCount, FileOperationContext context = default) {
		if (stepCount <= 0) {
			return FileOperationResult.CreateNoOp(FileOperationKind.Redo, AppStrings.FileOp_RedoNoOp);
		}
		if (stepCount == 1) {
			return await RedoAsync(context).ConfigureAwait(false);
		}

		int completed = 0;
		HashSet<string> affectedDirs = new(StringComparer.OrdinalIgnoreCase);
		IReadOnlyList<string> lastDestPaths = [];
		FileOperationResult? abortedStep = null;

		for (int i = 0; i < stepCount; i++) {
			FileOperationResult stepRes = await RedoAsync(context).ConfigureAwait(false);
			foreach (string dir in stepRes.AffectedDirectories) {
				if (!string.IsNullOrWhiteSpace(dir)) {
					_ = affectedDirs.Add(dir);
				}
			}
			if (!stepRes.IsSuccess) {
				if (completed == 0) {
					return stepRes;
				}
				abortedStep = stepRes;
				break;
			}
			completed++;
			lastDestPaths = stepRes.AffectedDestinationPaths;
		}

		string summary = abortedStep is null
			? LocalizationManager.FormatText(AppStrings.FileOp_RedoMultiSuccessFormat, completed)
			: LocalizationManager.FormatText(AppStrings.FileOp_RedoMultiPartialFormat, completed);
		return new FileOperationResult {
			Kind = FileOperationKind.Redo,
			Status = FileOperationStatus.Success,
			AffectedDirectories = [.. affectedDirs],
			AffectedDestinationPaths = lastDestPaths,
			StatusMessage = summary,
		};
	}

	private static void InvalidateDirectoryCaches(IEnumerable<string> modifiedPaths) {
		FolderSizeService.Instance.InvalidateAffectedPathsAndAncestors(modifiedPaths);
		FileNameColorFilterService.Instance.InvalidateAffectedPathsAndAncestors(modifiedPaths);
	}

	private void PushUndoOperation(IUndoableOperation operation) {
		lock (historyGate) {
			undoList.AddLast(operation);
			while (undoList.Count > MaxUndoDepth) {
				undoList.RemoveFirst();
			}
			redoList.Clear();
		}
		UndoHistoryChanged?.Invoke();
	}

	private static uint BuildBaseOperationFlags(FileOperationContext context, bool allowRecycle, bool requireDeleteConfirm) {
		uint flags = ShellFileOperationNative.FofNoConfirmMkdir;

		if (context.SilentMode) {
			flags |= ShellFileOperationNative.FofSilent
				| ShellFileOperationNative.FofNoConfirmation
				| ShellFileOperationNative.FofNoErrorUi;
		} else {
			flags |= ShellFileOperationNative.FofxShowElevationPrompt;
			if (!requireDeleteConfirm) {
				flags |= ShellFileOperationNative.FofNoConfirmation;
			}
			if (allowRecycle) {
				flags |= ShellFileOperationNative.FofWantNukeWarning;
			}
		}

		if (allowRecycle) {
			flags |= ShellFileOperationNative.FofAllowUndo | ShellFileOperationNative.FofxRecycleOnDelete;
		}

		return flags;
	}

	private static bool IsSameOrSubdirectory(string sourceDir, string targetDir) {
		if (string.Equals(sourceDir, targetDir, StringComparison.OrdinalIgnoreCase)) {
			return true;
		}
		string prefix = sourceDir.EndsWith('\\') ? sourceDir : sourceDir + '\\';
		return targetDir.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
	}

	private static bool ExistsOnDisk(string normalizedPath) {
		string ext = Win32FileSystemNative.ToExtendedLengthPath(normalizedPath);
		return File.Exists(ext) || Directory.Exists(ext);
	}

	private static FileOperationResult BuildFailureResult(FileOperationKind kind, int hr, string fallbackMessage) {
		string detail = hr != 0 ? Marshal.GetExceptionForHR(hr)?.Message ?? $"HRESULT 0x{hr:X8}" : fallbackMessage;
		AppLogger.Warn(
			AppLogCategory.FileOps,
			$"File operation failed: Kind={kind}, HRESULT=0x{hr:X8}, Msg=\"{fallbackMessage} ({detail})\""
		);
		return new FileOperationResult {
			Kind = kind,
			Status = FileOperationStatus.Failed,
			ErrorMessage = $"{fallbackMessage} ({detail})",
			HResult = hr,
		};
	}

	private static FileOperationResult LogFileOperationResult(FileOperationResult result, string actionTag, Stopwatch? sw = null) {
		string timeSuffix = sw is not null ? $", elapsed={sw.Elapsed.TotalMilliseconds:F1} ms" : string.Empty;
		if (result.IsSuccess) {
			AppLogger.Info(
				AppLogCategory.FileOps,
				$"File operation completed [{actionTag}]: {result.StatusMessage} (affected={result.AffectedDestinationPaths.Count}, HRESULT=0x{result.HResult:X8}{timeSuffix})"
			);
		} else if (result.Status == FileOperationStatus.Cancelled) {
			AppLogger.Info(
				AppLogCategory.FileOps,
				$"File operation cancelled [{actionTag}]: HRESULT=0x{result.HResult:X8}{timeSuffix}"
			);
		} else {
			AppLogger.Warn(
				AppLogCategory.FileOps,
				$"File operation unsuccessful [{actionTag}]: Status={result.Status}, HRESULT=0x{result.HResult:X8}, Error=\"{result.ErrorMessage}\"{timeSuffix}"
			);
		}
		return result;
	}

	#region 可逆事务记录

	private interface IUndoableOperation {
		string Description { get; }

		Task<FileOperationResult> UndoAsync(FileOperationService service, FileOperationContext context);

		Task<FileOperationResult> RedoAsync(FileOperationService service, FileOperationContext context);
	}

	private sealed class CopyUndoOperation : IUndoableOperation {
		private readonly List<(string SourcePath, string CreatedPath)> pairs;
		private readonly string destinationFolder;

		public string Description => pairs.Count == 1
			? LocalizationManager.FormatText(AppStrings.FileOp_Desc_CopyItemFormat, Path.GetFileName(pairs[0].CreatedPath))
			: LocalizationManager.FormatText(AppStrings.FileOp_Desc_CopyItemsFormat, pairs.Count);

		public CopyUndoOperation(List<(string SourcePath, string CreatedPath)> pairs, string destinationFolder) {
			this.pairs = pairs;
			this.destinationFolder = destinationFolder;
		}

		public Task<FileOperationResult> UndoAsync(FileOperationService service, FileOperationContext context) {
			List<string> toRemove = new(pairs.Count);
			foreach ((string _, string created) in pairs) {
				if (ExistsOnDisk(created)) {
					toRemove.Add(created);
				}
			}
			return service.DeleteAsync(toRemove, permanent: false, context);
		}

		public async Task<FileOperationResult> RedoAsync(FileOperationService service, FileOperationContext context) {
			List<string> sources = new(pairs.Count);
			List<string?> targetNames = new(pairs.Count);
			foreach ((string src, string created) in pairs) {
				if (ExistsOnDisk(src)) {
					sources.Add(src);
					targetNames.Add(Path.GetFileName(created));
				}
			}

			FileOperationResult res = await service.CopyCoreAsync(sources, destinationFolder, targetNames, context).ConfigureAwait(false);
			if (res.IsSuccess && res.AffectedDestinationPaths.Count == sources.Count) {
				for (int i = 0; i < sources.Count; i++) {
					pairs[i] = (sources[i], res.AffectedDestinationPaths[i]);
				}
			}
			return res;
		}
	}

	private sealed class MoveUndoOperation : IUndoableOperation {
		private readonly List<(string OriginalPath, string MovedPath)> pairs;

		public string Description => pairs.Count == 1
			? LocalizationManager.FormatText(AppStrings.FileOp_Desc_MoveItemFormat, Path.GetFileName(pairs[0].OriginalPath))
			: LocalizationManager.FormatText(AppStrings.FileOp_Desc_MoveItemsFormat, pairs.Count);

		public MoveUndoOperation(List<(string OriginalPath, string MovedPath)> pairs) => this.pairs = pairs;

		public async Task<FileOperationResult> UndoAsync(FileOperationService service, FileOperationContext context) {
			List<string> restored = new(pairs.Count);
			HashSet<string> affectedDirs = new(StringComparer.OrdinalIgnoreCase);

			foreach ((string origPath, string movedPath) in pairs) {
				string? origParent = Path.GetDirectoryName(origPath);
				string? movedParent = Path.GetDirectoryName(movedPath);
				if (string.IsNullOrEmpty(origParent) || !ExistsOnDisk(movedPath)) {
					continue;
				}
				_ = affectedDirs.Add(ExplorerLocation.NormalizeLocalPath(origParent));
				if (!string.IsNullOrEmpty(movedParent)) {
					_ = affectedDirs.Add(ExplorerLocation.NormalizeLocalPath(movedParent));
				}

				string origName = Path.GetFileName(origPath);
				FileOperationResult step = await service.MoveCoreAsync([movedPath], origParent, [origName], context).ConfigureAwait(false);
				if (!step.IsSuccess) {
					return step;
				}
				foreach (string p in step.AffectedDestinationPaths) {
					restored.Add(p);
				}
			}

			return new FileOperationResult {
				Kind = FileOperationKind.Move,
				Status = FileOperationStatus.Success,
				AffectedDestinationPaths = restored,
				AffectedDirectories = [.. affectedDirs],
			};
		}

		public async Task<FileOperationResult> RedoAsync(FileOperationService service, FileOperationContext context) {
			List<string> movedAgain = new(pairs.Count);
			HashSet<string> affectedDirs = new(StringComparer.OrdinalIgnoreCase);

			for (int i = 0; i < pairs.Count; i++) {
				(string origPath, string movedPath) = pairs[i];
				string? targetParent = Path.GetDirectoryName(movedPath);
				string? origParent = Path.GetDirectoryName(origPath);
				if (string.IsNullOrEmpty(targetParent) || !ExistsOnDisk(origPath)) {
					continue;
				}
				_ = affectedDirs.Add(ExplorerLocation.NormalizeLocalPath(targetParent));
				if (!string.IsNullOrEmpty(origParent)) {
					_ = affectedDirs.Add(ExplorerLocation.NormalizeLocalPath(origParent));
				}

				string desiredName = Path.GetFileName(movedPath);
				FileOperationResult step = await service.MoveCoreAsync([origPath], targetParent, [desiredName], context).ConfigureAwait(false);
				if (!step.IsSuccess) {
					return step;
				}
				if (step.AffectedDestinationPaths.Count > 0) {
					string actualMoved = step.AffectedDestinationPaths[0];
					pairs[i] = (origPath, actualMoved);
					movedAgain.Add(actualMoved);
				}
			}

			return new FileOperationResult {
				Kind = FileOperationKind.Move,
				Status = FileOperationStatus.Success,
				AffectedDestinationPaths = movedAgain,
				AffectedDirectories = [.. affectedDirs],
			};
		}
	}

	private sealed class RenameUndoOperation : IUndoableOperation {
		private readonly string oldFullPath;
		private string newFullPath;

		public string Description => LocalizationManager.FormatText(AppStrings.FileOp_Desc_RenameFormat, Path.GetFileName(oldFullPath), Path.GetFileName(newFullPath));

		public RenameUndoOperation(string oldFullPath, string newFullPath) {
			this.oldFullPath = oldFullPath;
			this.newFullPath = newFullPath;
		}

		public Task<FileOperationResult> UndoAsync(FileOperationService service, FileOperationContext context) {
			string oldLeaf = Path.GetFileName(oldFullPath);
			return service.RenameAsync(newFullPath, oldLeaf, context);
		}

		public async Task<FileOperationResult> RedoAsync(FileOperationService service, FileOperationContext context) {
			string newLeaf = Path.GetFileName(newFullPath);
			FileOperationResult res = await service.RenameAsync(oldFullPath, newLeaf, context).ConfigureAwait(false);
			if (res.IsSuccess && res.AffectedDestinationPaths.Count > 0) {
				newFullPath = res.AffectedDestinationPaths[0];
			}
			return res;
		}
	}

	private sealed class BatchRenameUndoOperation : IUndoableOperation {
		private readonly List<(string OldFullPath, string NewFullPath)> pairs;

		public string Description => LocalizationManager.FormatText(AppStrings.FileOp_Desc_BatchRenameFormat, pairs.Count);

		public BatchRenameUndoOperation(List<(string OldFullPath, string NewFullPath)> pairs) => this.pairs = pairs;

		public Task<FileOperationResult> UndoAsync(FileOperationService service, FileOperationContext context) {
			List<(string SourcePath, string NewName)> reverseOps = new(pairs.Count);
			for (int i = pairs.Count - 1; i >= 0; i--) {
				(string oldFull, string newFull) = pairs[i];
				if (ExistsOnDisk(newFull)) {
					reverseOps.Add((newFull, Path.GetFileName(oldFull)));
				}
			}
			return service.BatchRenameAsync(reverseOps, context with { RecordUndo = false });
		}

		public Task<FileOperationResult> RedoAsync(FileOperationService service, FileOperationContext context) {
			List<(string SourcePath, string NewName)> forwardOps = new(pairs.Count);
			for (int i = 0; i < pairs.Count; i++) {
				(string oldFull, string newFull) = pairs[i];
				if (ExistsOnDisk(oldFull)) {
					forwardOps.Add((oldFull, Path.GetFileName(newFull)));
				}
			}
			return service.BatchRenameAsync(forwardOps, context with { RecordUndo = false });
		}
	}

	private sealed class CreateItemUndoOperation : IUndoableOperation {
		private readonly string targetFullPath;
		private readonly bool isDirectory;
		private readonly byte[]? initialContent;

		public string Description => isDirectory
			? LocalizationManager.FormatText(AppStrings.FileOp_Desc_CreateFolderFormat, Path.GetFileName(targetFullPath))
			: LocalizationManager.FormatText(AppStrings.FileOp_Desc_CreateFileFormat, Path.GetFileName(targetFullPath));

		public CreateItemUndoOperation(string targetFullPath, bool isDirectory, byte[]? initialContent) {
			this.targetFullPath = targetFullPath;
			this.isDirectory = isDirectory;
			this.initialContent = initialContent;
		}

		public Task<FileOperationResult> UndoAsync(FileOperationService service, FileOperationContext context) {
			if (!ExistsOnDisk(targetFullPath)) {
				string? parent = Path.GetDirectoryName(targetFullPath);
				return Task.FromResult(new FileOperationResult {
					Kind = FileOperationKind.DeleteToRecycleBin,
					Status = FileOperationStatus.NoOp,
					AffectedDirectories = parent is not null ? [ExplorerLocation.NormalizeLocalPath(parent)] : [],
				});
			}
			// 移入回收站，确保即便用户已在刚新建的文件夹中放入数据也绝不会永久丢失
			return service.DeleteAsync([targetFullPath], permanent: false, context);
		}

		public Task<FileOperationResult> RedoAsync(FileOperationService service, FileOperationContext context) {
			string? parent = Path.GetDirectoryName(targetFullPath);
			if (string.IsNullOrEmpty(parent)) {
				return Task.FromResult(FileOperationResult.CreateInvalid(FileOperationKind.Redo, AppStrings.FileOp_InvalidTargetParentDir));
			}
			string leaf = Path.GetFileName(targetFullPath);
			return isDirectory
				? service.CreateFolderAsync(parent, leaf, context)
				: service.CreateFileAsync(parent, leaf, initialContent, context);
		}
	}

	private readonly record struct RecycledItemEntry(
		string OriginalPath,
		string? RecycledParsingName,
		string? RecycledFileSystemPath
	);

	private sealed class RecycleDeleteUndoOperation : IUndoableOperation {
		private List<RecycledItemEntry> entries;

		public string Description => entries.Count == 1
			? LocalizationManager.FormatText(AppStrings.FileOp_Desc_DeleteItemFormat, Path.GetFileName(entries[0].OriginalPath))
			: LocalizationManager.FormatText(AppStrings.FileOp_Desc_DeleteItemsFormat, entries.Count);

		public RecycleDeleteUndoOperation(List<RecycledItemEntry> entries) => this.entries = entries;

		public Task<FileOperationResult> UndoAsync(FileOperationService service, FileOperationContext context) => ShellFileOperationNative.RunOnStaAsync(() => {
			List<object> comObjects = [];
			List<string> restoredPaths = new(entries.Count);
			HashSet<string> affectedDirs = new(StringComparer.OrdinalIgnoreCase);

			try {
				int hrCreate = ShellFileOperationNative.CoCreateInstance(
					in ShellFileOperationNative.ClsidFileOperation,
					0,
					ShellFileOperationNative.ClsctxInprocServer,
					in ShellFileOperationNative.IidIFileOperation,
					out ShellFileOperationNative.IFileOperation? fileOp
				);
				if (hrCreate < 0 || fileOp is null) {
					return BuildFailureResult(FileOperationKind.Undo, hrCreate, AppStrings.FileOp_InitIFileOpFailed);
				}
				comObjects.Add(fileOp);

				if (context.OwnerHwnd != 0 && !context.SilentMode) {
					_ = fileOp.SetOwnerWindow(context.OwnerHwnd);
				}
				_ = fileOp.SetOperationFlags(BuildBaseOperationFlags(context, allowRecycle: false, requireDeleteConfirm: false));

				List<(RecycledItemEntry Entry, ShellFileOperationNative.SingleItemProgressSink Sink)> queued = new(entries.Count);
				foreach (RecycledItemEntry item in entries) {
					string? origParent = Path.GetDirectoryName(item.OriginalPath);
					if (string.IsNullOrEmpty(origParent)) {
						continue;
					}
					string normParent = ExplorerLocation.NormalizeLocalPath(origParent);
					if (!Directory.Exists(Win32FileSystemNative.ToExtendedLengthPath(normParent))) {
						_ = Directory.CreateDirectory(Win32FileSystemNative.ToExtendedLengthPath(normParent));
					}
					_ = affectedDirs.Add(normParent);

					ShellFileOperationNative.IShellItem? recycledItem = null;
					if (!string.IsNullOrEmpty(item.RecycledParsingName)) {
						recycledItem = ShellFileOperationNative.TryCreateShellItem(item.RecycledParsingName, out _);
					}
					if (recycledItem is null && !string.IsNullOrEmpty(item.RecycledFileSystemPath)) {
						recycledItem = ShellFileOperationNative.TryCreateShellItem(item.RecycledFileSystemPath, out _);
					}
					if (recycledItem is null) {
						continue;
					}
					comObjects.Add(recycledItem);

					ShellFileOperationNative.IShellItem? parentItem = ShellFileOperationNative.TryCreateShellItem(normParent, out _);
					if (parentItem is null) {
						continue;
					}
					comObjects.Add(parentItem);

					ShellFileOperationNative.SingleItemProgressSink sink = new(item.OriginalPath);
					string origLeaf = Path.GetFileName(item.OriginalPath);
					int hrQueue = fileOp.MoveItem(recycledItem, parentItem, origLeaf, sink);
					if (hrQueue >= 0) {
						queued.Add((item, sink));
					}
				}

				if (queued.Count == 0) {
					return FileOperationResult.CreateInvalid(FileOperationKind.Undo, AppStrings.FileOp_UndoRecycleBinMissing);
				}

				int hrPerform = fileOp.PerformOperations();
				_ = fileOp.GetAnyOperationsAborted(out bool aborted);

				foreach ((RecycledItemEntry rec, ShellFileOperationNative.SingleItemProgressSink sink) in queued) {
					string restored = !string.IsNullOrEmpty(sink.CreatedFileSystemPath)
						? sink.CreatedFileSystemPath
						: rec.OriginalPath;
					if (ExistsOnDisk(restored)) {
						restoredPaths.Add(restored);
						CleanupCompanionRecycleMetadataFile(rec.RecycledFileSystemPath);
					}
				}

				if (aborted || ShellFileOperationNative.IsCancelledHResult(hrPerform)) {
					return new FileOperationResult {
						Kind = FileOperationKind.Undo,
						Status = FileOperationStatus.Cancelled,
						AffectedDestinationPaths = restoredPaths,
						AffectedDirectories = [.. affectedDirs],
						HResult = hrPerform,
					};
				}

				if (restoredPaths.Count == 0) {
					return BuildFailureResult(FileOperationKind.Undo, hrPerform, AppStrings.FileOp_UndoRecycleBinFailed);
				}

				return new FileOperationResult {
					Kind = FileOperationKind.Undo,
					Status = FileOperationStatus.Success,
					AffectedDestinationPaths = restoredPaths,
					AffectedDirectories = [.. affectedDirs],
				};
			} finally {
				for (int i = comObjects.Count - 1; i >= 0; i--) {
					ShellFileOperationNative.SafeReleaseCom(comObjects[i]);
				}
			}
		});

		public async Task<FileOperationResult> RedoAsync(FileOperationService service, FileOperationContext context) {
			List<string> toDeleteAgain = new(entries.Count);
			foreach (RecycledItemEntry entry in entries) {
				if (ExistsOnDisk(entry.OriginalPath)) {
					toDeleteAgain.Add(entry.OriginalPath);
				}
			}

			// 重新删除到回收站并同步捕获新的回收站句柄，以便再次 Undo 仍能工作
			using IDisposable selfUnlockScope = await ExplorerSelfHandleCoordinator.AcquireMutationScopeAsync(toDeleteAgain).ConfigureAwait(false);
			FileOperationContext captureCtx = context with { RecordUndo = false };
			FileOperationResult res = await ShellFileOperationNative.RunOnStaAsync(() => {
				List<object> comObjects = [];
				try {
					int hrCreate = ShellFileOperationNative.CoCreateInstance(
						in ShellFileOperationNative.ClsidFileOperation,
						0,
						ShellFileOperationNative.ClsctxInprocServer,
						in ShellFileOperationNative.IidIFileOperation,
						out ShellFileOperationNative.IFileOperation? fileOp
					);
					if (hrCreate < 0 || fileOp is null) {
						return BuildFailureResult(FileOperationKind.DeleteToRecycleBin, hrCreate, AppStrings.FileOp_InitIFileOpFailed);
					}
					comObjects.Add(fileOp);

					if (captureCtx.OwnerHwnd != 0 && !captureCtx.SilentMode) {
						_ = fileOp.SetOwnerWindow(captureCtx.OwnerHwnd);
					}
					_ = fileOp.SetOperationFlags(BuildBaseOperationFlags(captureCtx, allowRecycle: true, requireDeleteConfirm: false));

					List<ShellFileOperationNative.SingleItemProgressSink> sinks = new(toDeleteAgain.Count);
					HashSet<string> affectedDirs = new(StringComparer.OrdinalIgnoreCase);

					foreach (string target in toDeleteAgain) {
						string? parent = Path.GetDirectoryName(target);
						if (!string.IsNullOrEmpty(parent)) {
							_ = affectedDirs.Add(ExplorerLocation.NormalizeLocalPath(parent));
						}
						ShellFileOperationNative.IShellItem? item = ShellFileOperationNative.TryCreateShellItem(target, out _);
						if (item is null) {
							continue;
						}
						comObjects.Add(item);

						ShellFileOperationNative.SingleItemProgressSink sink = new(target);
						if (fileOp.DeleteItem(item, sink) >= 0) {
							sinks.Add(sink);
						}
					}

					int hrPerform = fileOp.PerformOperations();
					_ = fileOp.GetAnyOperationsAborted(out bool aborted);

					List<RecycledItemEntry> updatedRecycled = [];
					foreach (ShellFileOperationNative.SingleItemProgressSink sink in sinks) {
						if (sink.ItemHResult >= 0 && !ExistsOnDisk(sink.SourcePath)) {
							updatedRecycled.Add(new RecycledItemEntry(
								OriginalPath: sink.SourcePath,
								RecycledParsingName: sink.CreatedParsingName,
								RecycledFileSystemPath: sink.CreatedFileSystemPath
							));
						}
					}

					if (updatedRecycled.Count > 0) {
						entries = updatedRecycled;
					}

					if (aborted || ShellFileOperationNative.IsCancelledHResult(hrPerform)) {
						return new FileOperationResult {
							Kind = FileOperationKind.DeleteToRecycleBin,
							Status = FileOperationStatus.Cancelled,
							AffectedDirectories = [.. affectedDirs],
							HResult = hrPerform,
						};
					}

					return new FileOperationResult {
						Kind = FileOperationKind.DeleteToRecycleBin,
						Status = updatedRecycled.Count > 0 ? FileOperationStatus.Success : FileOperationStatus.Failed,
						AffectedDirectories = [.. affectedDirs],
						HResult = hrPerform,
					};
				} finally {
					for (int i = comObjects.Count - 1; i >= 0; i--) {
						ShellFileOperationNative.SafeReleaseCom(comObjects[i]);
					}
				}
			}).ConfigureAwait(false);

			return res;
		}

		private static void CleanupCompanionRecycleMetadataFile(string? recycledDataPath) {
			if (string.IsNullOrEmpty(recycledDataPath)) {
				return;
			}
			try {
				string? dir = Path.GetDirectoryName(recycledDataPath);
				string leaf = Path.GetFileName(recycledDataPath);
				if (!string.IsNullOrEmpty(dir) && leaf.StartsWith("$R", StringComparison.OrdinalIgnoreCase)) {
					string metaFile = Path.Combine(dir, "$I" + leaf[2..]);
					string extMeta = Win32FileSystemNative.ToExtendedLengthPath(metaFile);
					if (File.Exists(extMeta)) {
						File.Delete(extMeta);
					}
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
	}

	#endregion
}
