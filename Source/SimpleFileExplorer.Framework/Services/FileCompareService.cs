using DiffPlex;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Framework.Utilities;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.Services;

public enum FileCompareResultKind : byte {
	TextFiles = 0,
	BinaryFiles = 1,
	Directories = 2,
	Error = 3,
}

public enum FolderDiffItemStatus : byte {
	Identical = 0,
	Modified = 1,
	LeftOnly = 2,
	RightOnly = 3,
	KindMismatch = 4,
}

public sealed record DiffSubSpan(
	ChangeType Kind,
	string Text
);

public sealed record DiffLineSide(
	int? LineNumber,
	ChangeType Kind,
	string Text,
	IReadOnlyList<DiffSubSpan> SubSpans
);

public sealed record SideBySideDiffRow(
	int RowIndex,
	DiffLineSide Left,
	DiffLineSide Right,
	bool HasDifference
);

public sealed record UnifiedDiffRow(
	int RowIndex,
	int? LeftLineNumber,
	int? RightLineNumber,
	ChangeType Kind,
	string Prefix,
	string Text,
	bool HasDifference
);

public sealed record BinaryFileCompareData(
	long LeftSize,
	long RightSize,
	DateTime LeftModified,
	DateTime RightModified,
	string LeftXxHash3,
	string RightXxHash3,
	string LeftSha256,
	string RightSha256,
	bool IsOversizedTextFallback,
	bool IsIdentical
);

public sealed record FolderDiffItem(
	string RelativePath,
	bool IsDirectory,
	FolderDiffItemStatus Status,
	string? LeftFullPath,
	string? RightFullPath,
	long? LeftSize,
	long? RightSize,
	DateTime? LeftModified,
	DateTime? RightModified
);

public sealed record DirectoryCompareData(
	IReadOnlyList<FolderDiffItem> Items,
	int LeftOnlyCount,
	int RightOnlyCount,
	int ModifiedCount,
	int IdenticalCount,
	bool IsTruncated
);

public sealed class FileCompareSnapshot {
	public required FileCompareResultKind Kind { get; init; }

	public required string LeftPath { get; init; }

	public required string RightPath { get; init; }

	public string LeftName { get; init; } = string.Empty;

	public string RightName { get; init; } = string.Empty;

	public string LeftEncodingLabel { get; init; } = string.Empty;

	public string RightEncodingLabel { get; init; } = string.Empty;

	public bool IsIdentical { get; init; }

	public string? ErrorMessage { get; init; }

	public int AddedLineCount { get; init; }

	public int DeletedLineCount { get; init; }

	public int ModifiedLineCount { get; init; }

	public IReadOnlyList<SideBySideDiffRow> SideBySideRows { get; init; } = [];

	public IReadOnlyList<UnifiedDiffRow> UnifiedRows { get; init; } = [];

	public IReadOnlyList<int> SideBySideDiffBlockStarts { get; init; } = [];

	public IReadOnlyList<int> UnifiedDiffBlockStarts { get; init; } = [];

	public BinaryFileCompareData? BinaryData { get; init; }

	public DirectoryCompareData? DirectoryData { get; init; }
}

public sealed record ResolvedExternalCompareTool(
	string DisplayName,
	string ExecutablePath,
	string ArgumentsTemplate
);

public interface IFileCompareService {
	ResolvedExternalCompareTool? ResolveExternalTool(
		ExternalCompareToolPreset preset,
		string? customExecutablePath,
		string? customArgumentsTemplate
	);

	string BuildExternalToolArguments(string argumentsTemplate, string leftPath, string rightPath);

	bool TryLaunchExternalCompare(
		string leftPath,
		string rightPath,
		ExternalCompareToolPreset preset,
		string? customExecutablePath,
		string? customArgumentsTemplate,
		out string launchedToolName,
		out string errorMessage
	);

	Task<FileCompareSnapshot> CompareAsync(
		string leftPath,
		string rightPath,
		bool ignoreWhitespace = false,
		CancellationToken cancellationToken = default
	);
}

/// <summary>
/// 文件与文件夹差异对比服务：
/// 1. 文本文件由 DiffPlex（SideBySideDiffBuilder + InlineDiffBuilder）驱动，提供行级与行内词/字符级 SubPieces 精细高亮；
/// 2. 二进制文件与超大文件（&gt; 4 MB）自动切换为体积 + XXH3 / SHA-256 哈希精确比对；
/// 3. 双文件夹支持异步递归差异清单（仅左侧 / 仅右侧 / 已修改 / 相同）并支持双击下钻对比单个文件；
/// 4. 支持自动探测本机 VS Code / WinMerge / Beyond Compare 或自定义外部对比工具。
/// </summary>
public sealed class FileCompareService : IFileCompareService {
	public const long MaxTextCompareBytes = 4L * 1024L * 1024L;
	public const int MaxDirectoryCompareItems = 100_000;
	public const string DefaultCustomToolArgs = "\"{left}\" \"{right}\"";

	private static readonly Lazy<Encoding> Gb18030FallbackEncoding = new(() => {
		Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
		return Encoding.GetEncoding(54936);
	});

	public static FileCompareService Instance { get; } = new();

	private FileCompareService() {
	}

	public ResolvedExternalCompareTool? ResolveExternalTool(
		ExternalCompareToolPreset preset,
		string? customExecutablePath,
		string? customArgumentsTemplate
	) => preset switch {
		ExternalCompareToolPreset.VsCode => DetectVsCode(),
		ExternalCompareToolPreset.WinMerge => DetectWinMerge(),
		ExternalCompareToolPreset.BeyondCompare => DetectBeyondCompare(),
		ExternalCompareToolPreset.Custom => ResolveCustomTool(customExecutablePath, customArgumentsTemplate),
		_ => DetectVsCode() ?? DetectWinMerge() ?? DetectBeyondCompare(),
	};

	public string BuildExternalToolArguments(string argumentsTemplate, string leftPath, string rightPath) {
		string template = string.IsNullOrWhiteSpace(argumentsTemplate)
			? DefaultCustomToolArgs
			: argumentsTemplate.Trim();
		bool hasLeft = template.Contains("{left}", StringComparison.OrdinalIgnoreCase);
		bool hasRight = template.Contains("{right}", StringComparison.OrdinalIgnoreCase);

		if (hasLeft || hasRight) {
			string replaced = template
				.Replace("{left}", leftPath, StringComparison.OrdinalIgnoreCase)
				.Replace("{right}", rightPath, StringComparison.OrdinalIgnoreCase);
			return replaced;
		}

		return $"{template} \"{leftPath}\" \"{rightPath}\"";
	}

	public bool TryLaunchExternalCompare(
		string leftPath,
		string rightPath,
		ExternalCompareToolPreset preset,
		string? customExecutablePath,
		string? customArgumentsTemplate,
		out string launchedToolName,
		out string errorMessage
	) {
		launchedToolName = string.Empty;
		errorMessage = string.Empty;

		if (string.IsNullOrWhiteSpace(leftPath) || string.IsNullOrWhiteSpace(rightPath)) {
			errorMessage = AppStrings.Compare_EmptyPaths;
			return false;
		}

		ResolvedExternalCompareTool? tool = ResolveExternalTool(preset, customExecutablePath, customArgumentsTemplate);
		if (tool is null) {
			errorMessage = preset == ExternalCompareToolPreset.Custom
				? AppStrings.Compare_CustomToolMissing
				: AppStrings.Compare_NoExternalToolDetected;
			return false;
		}

		string args = BuildExternalToolArguments(tool.ArgumentsTemplate, leftPath, rightPath);
		try {
			bool isBatchOrCmd = tool.ExecutablePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
				|| tool.ExecutablePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

			ProcessStartInfo psi = isBatchOrCmd
				? new ProcessStartInfo {
					FileName = "cmd.exe",
					Arguments = $"/c \"\"{tool.ExecutablePath}\" {args}\"",
					UseShellExecute = false,
					CreateNoWindow = true,
				}
				: new ProcessStartInfo {
					FileName = tool.ExecutablePath,
					Arguments = args,
					UseShellExecute = false,
				};

			_ = Process.Start(psi);
			launchedToolName = tool.DisplayName;
			AppLogger.Info(AppLogCategory.FileOps, $"Launched compare with {tool.DisplayName}: {leftPath} <-> {rightPath}");
			return true;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			AppLogger.Error(AppLogCategory.FileOps, $"Failed to launch external compare tool: {tool.ExecutablePath}", ex);
			errorMessage = LocalizationManager.Format(nameof(AppStrings.Compare_LaunchFailedFormat), "Failed to launch {0}: {1}", tool.DisplayName, ex.Message);
			return false;
		}
	}

	public Task<FileCompareSnapshot> CompareAsync(
		string leftPath,
		string rightPath,
		bool ignoreWhitespace = false,
		CancellationToken cancellationToken = default
	) => Task.Run(async () => {
		try {
			if (string.IsNullOrWhiteSpace(leftPath) || string.IsNullOrWhiteSpace(rightPath)) {
				return CreateErrorSnapshot(leftPath, rightPath, AppStrings.Compare_SelectTwoValid);
			}

			bool leftIsDir = Directory.Exists(leftPath);
			bool rightIsDir = Directory.Exists(rightPath);
			bool leftIsFile = !leftIsDir && File.Exists(leftPath);
			bool rightIsFile = !rightIsDir && File.Exists(rightPath);

			if (!leftIsDir && !leftIsFile) {
				return CreateErrorSnapshot(leftPath, rightPath, LocalizationManager.Format(nameof(AppStrings.Compare_LeftMissingFormat), "Left path does not exist: {0}", leftPath));
			}
			if (!rightIsDir && !rightIsFile) {
				return CreateErrorSnapshot(leftPath, rightPath, LocalizationManager.Format(nameof(AppStrings.Compare_RightMissingFormat), "Right path does not exist: {0}", rightPath));
			}
			if (leftIsDir != rightIsDir) {
				return CreateErrorSnapshot(leftPath, rightPath, AppStrings.Compare_MismatchKind);
			}

			if (leftIsDir) {
				return CompareDirectoriesCore(leftPath, rightPath, cancellationToken);
			}

			return await CompareFilesCoreAsync(leftPath, rightPath, ignoreWhitespace, cancellationToken).ConfigureAwait(false);
		} catch (OperationCanceledException) {
			throw;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			AppLogger.Error(AppLogCategory.FileOps, $"Compare failed: {leftPath} <-> {rightPath}", ex);
			return CreateErrorSnapshot(leftPath, rightPath, LocalizationManager.Format(nameof(AppStrings.Compare_ReadFailedFormat), "Failed to read compare content: {0}", ex.Message));
		}
	}, cancellationToken);

	private static async Task<FileCompareSnapshot> CompareFilesCoreAsync(
		string leftPath,
		string rightPath,
		bool ignoreWhitespace,
		CancellationToken cancellationToken
	) {
		FileInfo leftInfo = new(leftPath);
		FileInfo rightInfo = new(rightPath);

		bool oversized = leftInfo.Length > MaxTextCompareBytes || rightInfo.Length > MaxTextCompareBytes;
		bool leftBinary = oversized || LooksBinaryFile(leftPath);
		bool rightBinary = oversized || LooksBinaryFile(rightPath);

		if (leftBinary || rightBinary) {
			return await BuildBinaryCompareSnapshotAsync(leftInfo, rightInfo, oversized, cancellationToken).ConfigureAwait(false);
		}

		(string leftText, string leftEnc) = ReadTextWithDetectedEncoding(leftPath);
		(string rightText, string rightEnc) = ReadTextWithDetectedEncoding(rightPath);
		if (cancellationToken.IsCancellationRequested) {
			cancellationToken.ThrowIfCancellationRequested();
		}

		Differ differ = Differ.Instance;
		SideBySideDiffBuilder sideBuilder = new(differ);
		SideBySideDiffModel sideModel = sideBuilder.BuildDiffModel(leftText, rightText, ignoreWhitespace);

		InlineDiffBuilder inlineBuilder = new(differ);
		DiffPaneModel inlineModel = inlineBuilder.BuildDiffModel(leftText, rightText, ignoreWhitespace);

		int rowCount = Math.Max(sideModel.OldText.Lines.Count, sideModel.NewText.Lines.Count);
		List<SideBySideDiffRow> sideRows = new(rowCount);
		List<int> sideBlocks = [];

		int addedCount = 0;
		int deletedCount = 0;
		int modifiedCount = 0;
		bool prevSideDiff = false;

		for (int i = 0; i < rowCount; i++) {
			DiffPiece oldPiece = i < sideModel.OldText.Lines.Count
				? sideModel.OldText.Lines[i]
				: new DiffPiece(string.Empty, ChangeType.Imaginary);
			DiffPiece newPiece = i < sideModel.NewText.Lines.Count
				? sideModel.NewText.Lines[i]
				: new DiffPiece(string.Empty, ChangeType.Imaginary);

			bool hasDiff = oldPiece.Type != ChangeType.Unchanged || newPiece.Type != ChangeType.Unchanged;
			if (hasDiff) {
				if (!prevSideDiff) {
					sideBlocks.Add(i);
				}
				if (oldPiece.Type == ChangeType.Modified || newPiece.Type == ChangeType.Modified) {
					modifiedCount++;
				} else if (newPiece.Type == ChangeType.Inserted) {
					addedCount++;
				} else if (oldPiece.Type == ChangeType.Deleted) {
					deletedCount++;
				}
			}
			prevSideDiff = hasDiff;

			sideRows.Add(new SideBySideDiffRow(
				RowIndex: i,
				Left: ConvertPiece(oldPiece),
				Right: ConvertPiece(newPiece),
				HasDifference: hasDiff
			));
		}

		List<UnifiedDiffRow> unifiedRows = new(inlineModel.Lines.Count);
		List<int> unifiedBlocks = [];
		int leftNum = 0;
		int rightNum = 0;
		bool prevUnifiedDiff = false;

		for (int i = 0; i < inlineModel.Lines.Count; i++) {
			DiffPiece piece = inlineModel.Lines[i];
			int? lNum = null;
			int? rNum = null;
			string prefix = " ";
			bool hasDiff = piece.Type != ChangeType.Unchanged;

			if (piece.Type == ChangeType.Deleted) {
				leftNum++;
				lNum = leftNum;
				prefix = "-";
			} else if (piece.Type == ChangeType.Inserted) {
				rightNum++;
				rNum = rightNum;
				prefix = "+";
			} else if (piece.Type == ChangeType.Unchanged) {
				leftNum++;
				rightNum++;
				lNum = leftNum;
				rNum = rightNum;
			} else if (piece.Type == ChangeType.Modified) {
				leftNum++;
				rightNum++;
				lNum = leftNum;
				rNum = rightNum;
				prefix = "~";
			}

			if (hasDiff && !prevUnifiedDiff) {
				unifiedBlocks.Add(i);
			}
			prevUnifiedDiff = hasDiff;

			unifiedRows.Add(new UnifiedDiffRow(
				RowIndex: i,
				LeftLineNumber: lNum,
				RightLineNumber: rNum,
				Kind: piece.Type,
				Prefix: prefix,
				Text: piece.Text ?? string.Empty,
				HasDifference: hasDiff
			));
		}

		bool isIdentical = addedCount == 0 && deletedCount == 0 && modifiedCount == 0;
		return new FileCompareSnapshot {
			Kind = FileCompareResultKind.TextFiles,
			LeftPath = leftPath,
			RightPath = rightPath,
			LeftName = leftInfo.Name,
			RightName = rightInfo.Name,
			LeftEncodingLabel = leftEnc,
			RightEncodingLabel = rightEnc,
			IsIdentical = isIdentical,
			AddedLineCount = addedCount,
			DeletedLineCount = deletedCount,
			ModifiedLineCount = modifiedCount,
			SideBySideRows = sideRows,
			UnifiedRows = unifiedRows,
			SideBySideDiffBlockStarts = sideBlocks,
			UnifiedDiffBlockStarts = unifiedBlocks,
		};
	}

	private static DiffLineSide ConvertPiece(DiffPiece piece) {
		List<DiffSubSpan> spans = [];
		if (piece.SubPieces is { Count: > 0 }) {
			spans.Capacity = piece.SubPieces.Count;
			foreach (DiffPiece sub in piece.SubPieces) {
				if (sub.Type == ChangeType.Imaginary) {
					continue;
				}
				string subText = sub.Text ?? string.Empty;
				if (subText.Length == 0) {
					continue;
				}
				spans.Add(new DiffSubSpan(sub.Type, subText));
			}
		}

		return new DiffLineSide(
			LineNumber: piece.Position,
			Kind: piece.Type,
			Text: piece.Text ?? string.Empty,
			SubSpans: spans
		);
	}

	private static async Task<FileCompareSnapshot> BuildBinaryCompareSnapshotAsync(
		FileInfo leftInfo,
		FileInfo rightInfo,
		bool isOversizedTextFallback,
		CancellationToken cancellationToken
	) {
		(string leftXxh3, string leftSha) = await ComputeDualHashesAsync(leftInfo.FullName, cancellationToken).ConfigureAwait(false);
		(string rightXxh3, string rightSha) = await ComputeDualHashesAsync(rightInfo.FullName, cancellationToken).ConfigureAwait(false);

		bool identical = leftInfo.Length == rightInfo.Length
			&& string.Equals(leftSha, rightSha, StringComparison.OrdinalIgnoreCase);

		BinaryFileCompareData binaryData = new(
			LeftSize: leftInfo.Length,
			RightSize: rightInfo.Length,
			LeftModified: leftInfo.LastWriteTime,
			RightModified: rightInfo.LastWriteTime,
			LeftXxHash3: leftXxh3,
			RightXxHash3: rightXxh3,
			LeftSha256: leftSha,
			RightSha256: rightSha,
			IsOversizedTextFallback: isOversizedTextFallback,
			IsIdentical: identical
		);

		return new FileCompareSnapshot {
			Kind = FileCompareResultKind.BinaryFiles,
			LeftPath = leftInfo.FullName,
			RightPath = rightInfo.FullName,
			LeftName = leftInfo.Name,
			RightName = rightInfo.Name,
			IsIdentical = identical,
			BinaryData = binaryData,
		};
	}

	private static async Task<(string XxHash3, string Sha256)> ComputeDualHashesAsync(
		string filePath,
		CancellationToken cancellationToken
	) {
		await using FileStream xxhStream = new(
			filePath,
			FileMode.Open,
			FileAccess.Read,
			FileShare.ReadWrite | FileShare.Delete,
			65536,
			FileOptions.Asynchronous | FileOptions.SequentialScan
		);
		string xxh3 = await XxHash3Algorithm.HashStreamToHexAsync(xxhStream, cancellationToken).ConfigureAwait(false);

		await using FileStream shaStream = new(
			filePath,
			FileMode.Open,
			FileAccess.Read,
			FileShare.ReadWrite | FileShare.Delete,
			65536,
			FileOptions.Asynchronous | FileOptions.SequentialScan
		);
		byte[] shaBytes = await SHA256.HashDataAsync(shaStream, cancellationToken).ConfigureAwait(false);
		string shaHex = Convert.ToHexString(shaBytes);
		return (xxh3, shaHex);
	}

	private static FileCompareSnapshot CompareDirectoriesCore(
		string leftDir,
		string rightDir,
		CancellationToken cancellationToken
	) {
		Dictionary<string, DirEntrySnapshot> leftMap = CollectDirectoryEntries(leftDir, cancellationToken, out bool leftTrunc);
		Dictionary<string, DirEntrySnapshot> rightMap = CollectDirectoryEntries(rightDir, cancellationToken, out bool rightTrunc);

		HashSet<string> allKeys = new(leftMap.Count + rightMap.Count, StringComparer.OrdinalIgnoreCase);
		foreach (string k in leftMap.Keys) {
			_ = allKeys.Add(k);
		}
		foreach (string k in rightMap.Keys) {
			_ = allKeys.Add(k);
		}

		List<string> sortedKeys = [.. allKeys];
		sortedKeys.Sort(StringComparer.OrdinalIgnoreCase);

		List<FolderDiffItem> items = new(sortedKeys.Count);
		int leftOnly = 0;
		int rightOnly = 0;
		int modified = 0;
		int identical = 0;

		foreach (string rel in sortedKeys) {
			if (cancellationToken.IsCancellationRequested) {
				break;
			}

			bool hasLeft = leftMap.TryGetValue(rel, out DirEntrySnapshot leftEntry);
			bool hasRight = rightMap.TryGetValue(rel, out DirEntrySnapshot rightEntry);

			FolderDiffItemStatus status;
			bool isDir;
			if (hasLeft && !hasRight) {
				status = FolderDiffItemStatus.LeftOnly;
				isDir = leftEntry.IsDirectory;
				leftOnly++;
			} else if (!hasLeft && hasRight) {
				status = FolderDiffItemStatus.RightOnly;
				isDir = rightEntry.IsDirectory;
				rightOnly++;
			} else if (leftEntry.IsDirectory != rightEntry.IsDirectory) {
				status = FolderDiffItemStatus.KindMismatch;
				isDir = false;
				modified++;
			} else if (leftEntry.IsDirectory) {
				status = FolderDiffItemStatus.Identical;
				isDir = true;
				identical++;
			} else {
				bool sameSize = leftEntry.Size == rightEntry.Size;
				bool sameTime = Math.Abs((leftEntry.Modified - rightEntry.Modified).TotalSeconds) <= 2.0;
				if (sameSize && sameTime) {
					status = FolderDiffItemStatus.Identical;
					identical++;
				} else {
					status = FolderDiffItemStatus.Modified;
					modified++;
				}
				isDir = false;
			}

			items.Add(new FolderDiffItem(
				RelativePath: rel,
				IsDirectory: isDir,
				Status: status,
				LeftFullPath: hasLeft ? leftEntry.FullPath : null,
				RightFullPath: hasRight ? rightEntry.FullPath : null,
				LeftSize: hasLeft && !leftEntry.IsDirectory ? leftEntry.Size : null,
				RightSize: hasRight && !rightEntry.IsDirectory ? rightEntry.Size : null,
				LeftModified: hasLeft ? leftEntry.Modified : null,
				RightModified: hasRight ? rightEntry.Modified : null
			));
		}

		string leftName = Path.GetFileName(leftDir.TrimEnd('\\', '/'));
		string rightName = Path.GetFileName(rightDir.TrimEnd('\\', '/'));
		if (string.IsNullOrEmpty(leftName)) {
			leftName = leftDir;
		}
		if (string.IsNullOrEmpty(rightName)) {
			rightName = rightDir;
		}

		DirectoryCompareData dirData = new(
			Items: items,
			LeftOnlyCount: leftOnly,
			RightOnlyCount: rightOnly,
			ModifiedCount: modified,
			IdenticalCount: identical,
			IsTruncated: leftTrunc || rightTrunc
		);

		return new FileCompareSnapshot {
			Kind = FileCompareResultKind.Directories,
			LeftPath = leftDir,
			RightPath = rightDir,
			LeftName = leftName,
			RightName = rightName,
			IsIdentical = leftOnly == 0 && rightOnly == 0 && modified == 0,
			DirectoryData = dirData,
		};
	}

	private readonly record struct DirEntrySnapshot(
		string FullPath,
		bool IsDirectory,
		long Size,
		DateTime Modified
	);

	private static Dictionary<string, DirEntrySnapshot> CollectDirectoryEntries(
		string rootDir,
		CancellationToken cancellationToken,
		out bool truncated
	) {
		truncated = false;
		Dictionary<string, DirEntrySnapshot> result = new(StringComparer.OrdinalIgnoreCase);
		Stack<string> pending = new();
		pending.Push(rootDir);

		while (pending.Count > 0) {
			if (cancellationToken.IsCancellationRequested) {
				break;
			}

			string current = pending.Pop();
			IEnumerable<FileSystemInfo> children;
			try {
				DirectoryInfo di = new(current);
				children = di.EnumerateFileSystemInfos();
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				continue;
			}

			foreach (FileSystemInfo info in children) {
				if (cancellationToken.IsCancellationRequested) {
					break;
				}
				if (result.Count >= MaxDirectoryCompareItems) {
					truncated = true;
					return result;
				}

				string rel = Path.GetRelativePath(rootDir, info.FullName);
				if (info is DirectoryInfo subDir) {
					result[rel] = new DirEntrySnapshot(subDir.FullName, true, 0L, subDir.LastWriteTime);
					if ((subDir.Attributes & FileAttributes.ReparsePoint) == 0) {
						pending.Push(subDir.FullName);
					}
				} else if (info is FileInfo file) {
					result[rel] = new DirEntrySnapshot(file.FullName, false, file.Length, file.LastWriteTime);
				}
			}
		}

		return result;
	}

	private static bool LooksBinaryFile(string path) {
		try {
			using FileStream fs = new(
				path,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete
			);
			byte[] probe = new byte[Math.Min(8192, (int)Math.Min(fs.Length, 8192L))];
			int read = fs.Read(probe, 0, probe.Length);
			if (read == 0) {
				return false;
			}
			// UTF-16 BOM 直接视为文本
			if (read >= 2 && ((probe[0] == 0xFF && probe[1] == 0xFE) || (probe[0] == 0xFE && probe[1] == 0xFF))) {
				return false;
			}

			int controlBytes = 0;
			for (int i = 0; i < read; i++) {
				byte b = probe[i];
				if (b == 0) {
					return true;
				}
				if (b is < 0x09 or (> 0x0D and < 0x20)) {
					controlBytes++;
				}
			}
			return controlBytes * 100 / read >= 15;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return true;
		}
	}

	private static (string Text, string EncodingLabel) ReadTextWithDetectedEncoding(string path) {
		byte[] bytes = File.ReadAllBytes(path);
		if (bytes.Length == 0) {
			return (string.Empty, "UTF-8");
		}

		if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) {
			return (Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3), "UTF-8 BOM");
		}
		if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) {
			return (Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2), "UTF-16 LE");
		}
		if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) {
			return (Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2), "UTF-16 BE");
		}

		UTF8Encoding strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
		try {
			return (strictUtf8.GetString(bytes), "UTF-8");
		} catch (DecoderFallbackException) {
			return (Gb18030FallbackEncoding.Value.GetString(bytes), "GB18030");
		}
	}

	private static FileCompareSnapshot CreateErrorSnapshot(string leftPath, string rightPath, string errorMessage) => new() {
		Kind = FileCompareResultKind.Error,
		LeftPath = leftPath ?? string.Empty,
		RightPath = rightPath ?? string.Empty,
		ErrorMessage = errorMessage,
	};

	private static ResolvedExternalCompareTool? ResolveCustomTool(string? path, string? argsTemplate) {
		string trimmed = (path ?? string.Empty).Trim().Trim('"');
		if (string.IsNullOrEmpty(trimmed) || !File.Exists(trimmed)) {
			return null;
		}
		string label = Path.GetFileNameWithoutExtension(trimmed);
		return new ResolvedExternalCompareTool(
			DisplayName: string.IsNullOrEmpty(label) ? AppStrings.Compare_CustomToolDefaultName : label,
			ExecutablePath: trimmed,
			ArgumentsTemplate: string.IsNullOrWhiteSpace(argsTemplate) ? DefaultCustomToolArgs : argsTemplate.Trim()
		);
	}

	private static ResolvedExternalCompareTool? DetectVsCode() {
		string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
		string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
		string[] candidates = [
			Path.Combine(localAppData, "Programs", "Microsoft VS Code", "Code.exe"),
			Path.Combine(programFiles, "Microsoft VS Code", "Code.exe"),
		];
		foreach (string candidate in candidates) {
			if (File.Exists(candidate)) {
				return new ResolvedExternalCompareTool("VS Code", candidate, "--diff \"{left}\" \"{right}\"");
			}
		}
		string? fromPath = FindExecutableOnPath("code.cmd") ?? FindExecutableOnPath("Code.exe");
		if (fromPath is not null) {
			return new ResolvedExternalCompareTool("VS Code", fromPath, "--diff \"{left}\" \"{right}\"");
		}
		return null;
	}

	private static ResolvedExternalCompareTool? DetectWinMerge() {
		string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
		string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
		string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
		string[] candidates = [
			Path.Combine(programFiles, "WinMerge", "WinMergeU.exe"),
			Path.Combine(programFilesX86, "WinMerge", "WinMergeU.exe"),
			Path.Combine(localAppData, "Programs", "WinMerge", "WinMergeU.exe"),
		];
		foreach (string candidate in candidates) {
			if (File.Exists(candidate)) {
				return new ResolvedExternalCompareTool("WinMerge", candidate, "/u /e \"{left}\" \"{right}\"");
			}
		}
		string? fromPath = FindExecutableOnPath("WinMergeU.exe");
		if (fromPath is not null) {
			return new ResolvedExternalCompareTool("WinMerge", fromPath, "/u /e \"{left}\" \"{right}\"");
		}
		return null;
	}

	private static ResolvedExternalCompareTool? DetectBeyondCompare() {
		string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
		string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
		string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
		string[] candidates = [
			Path.Combine(programFiles, "Beyond Compare 5", "BCompare.exe"),
			Path.Combine(programFiles, "Beyond Compare 4", "BCompare.exe"),
			Path.Combine(programFilesX86, "Beyond Compare 4", "BCompare.exe"),
			Path.Combine(localAppData, "Programs", "Beyond Compare 5", "BCompare.exe"),
			Path.Combine(localAppData, "Programs", "Beyond Compare 4", "BCompare.exe"),
		];
		foreach (string candidate in candidates) {
			if (File.Exists(candidate)) {
				return new ResolvedExternalCompareTool("Beyond Compare", candidate, "\"{left}\" \"{right}\"");
			}
		}
		string? fromPath = FindExecutableOnPath("BCompare.exe");
		if (fromPath is not null) {
			return new ResolvedExternalCompareTool("Beyond Compare", fromPath, "\"{left}\" \"{right}\"");
		}
		return null;
	}

	private static string? FindExecutableOnPath(string fileName) {
		string? pathEnv = Environment.GetEnvironmentVariable("PATH");
		if (string.IsNullOrWhiteSpace(pathEnv)) {
			return null;
		}
		string[] dirs = pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		foreach (string dir in dirs) {
			try {
				string candidate = Path.Combine(dir.Trim('"'), fileName);
				if (File.Exists(candidate)) {
					return candidate;
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
		return null;
	}
}
