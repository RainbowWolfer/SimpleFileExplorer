using System;
using System.Collections.Generic;

namespace SimpleFileExplorer.Framework.FileOperations;

public enum FileOperationKind : byte {
	Copy = 0,
	Move = 1,
	DeleteToRecycleBin = 2,
	PermanentDelete = 3,
	Rename = 4,
	CreateFolder = 5,
	CreateFile = 6,
	Undo = 7,
	Redo = 8,
	BatchRename = 9,
}

public enum FileOperationStatus : byte {
	Success = 0,
	NoOp = 1,
	Cancelled = 2,
	InvalidTarget = 3,
	Failed = 4,
}

/// <summary>
/// 文件操作调用上下文：
/// UI 交互调用传入所属窗口 <see cref="OwnerHwnd"/>（支持原生进度框、同名合并冲突框与 UAC 提权）；
/// 单元测试可开启 <see cref="SilentMode"/> 全静默无弹窗验证完整 COM 与撤销重做链路。
/// </summary>
public readonly record struct FileOperationContext(
	nint OwnerHwnd = 0,
	bool SilentMode = false,
	bool RecordUndo = true
) {
	public static FileOperationContext HeadlessSilent => new(OwnerHwnd: 0, SilentMode: true, RecordUndo: true);
}

public sealed class FileOperationResult {
	public required FileOperationKind Kind { get; init; }

	public required FileOperationStatus Status { get; init; }

	public IReadOnlyList<string> AffectedDestinationPaths { get; init; } = [];

	public IReadOnlyList<string> AffectedDirectories { get; init; } = [];

	public string? StatusMessage { get; init; }

	public string? ErrorMessage { get; init; }

	public int HResult { get; init; }

	public bool IsSuccess => Status is FileOperationStatus.Success or FileOperationStatus.NoOp;

	public static FileOperationResult CreateInvalid(FileOperationKind kind, string errorMessage) {
		return new FileOperationResult {
			Kind = kind,
			Status = FileOperationStatus.InvalidTarget,
			ErrorMessage = errorMessage,
		};
	}

	public static FileOperationResult CreateNoOp(FileOperationKind kind, string? message = null, IReadOnlyList<string>? paths = null) {
		return new FileOperationResult {
			Kind = kind,
			Status = FileOperationStatus.NoOp,
			AffectedDestinationPaths = paths ?? [],
			StatusMessage = message,
		};
	}
}
