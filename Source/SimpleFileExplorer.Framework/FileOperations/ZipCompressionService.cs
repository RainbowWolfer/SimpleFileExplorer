using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.FileOperations;

public readonly record struct ZipCompressionProgress(
	int ProcessedEntries,
	int TotalEntries,
	long ProcessedBytes,
	long TotalBytes,
	string CurrentEntryName
) {
	public double Fraction => TotalBytes > 0
		? Math.Clamp((double)ProcessedBytes / TotalBytes, 0.0, 1.0)
		: TotalEntries > 0
			? Math.Clamp((double)ProcessedEntries / TotalEntries, 0.0, 1.0)
			: 0.0;
}

public sealed record ZipCompressionResult(
	bool IsSuccess,
	bool IsCancelled,
	string OutputZipPath,
	int EntryCount,
	long SourceTotalBytes,
	long OutputZipBytes,
	string? ErrorMessage = null
);

/// <summary>
/// 纯 .NET 10 原生 ZIP 打包引擎（零外部依赖、支持分块流式进度、随时取消清理临时文件与空目录保留）。
/// </summary>
public static class ZipCompressionService {
	private const int StreamCopyBufferSize = 64 * 1024;

	public static string SuggestDefaultZipFileName(IReadOnlyList<string> sourcePaths, string destinationDirectory) {
		string baseStem = "Archive";
		if (sourcePaths.Count == 1) {
			string single = sourcePaths[0].TrimEnd('\\', '/');
			bool isDir = Directory.Exists(single);
			string rawName = isDir
				? Path.GetFileName(single)
				: Path.GetFileNameWithoutExtension(single);
			if (!string.IsNullOrWhiteSpace(rawName)) {
				baseStem = rawName;
			}
		} else if (!string.IsNullOrWhiteSpace(destinationDirectory)) {
			string trimmedDir = destinationDirectory.TrimEnd('\\', '/');
			string dirName = Path.GetFileName(trimmedDir);
			if (!string.IsNullOrWhiteSpace(dirName)) {
				baseStem = dirName;
			}
		}

		string candidate = baseStem + ".zip";
		if (string.IsNullOrWhiteSpace(destinationDirectory) || !File.Exists(Path.Combine(destinationDirectory, candidate))) {
			return candidate;
		}

		for (int idx = 2; idx < 10_000; idx++) {
			string numbered = $"{baseStem} ({idx}).zip";
			if (!File.Exists(Path.Combine(destinationDirectory, numbered))) {
				return numbered;
			}
		}

		return $"{baseStem}_{DateTime.Now:yyyyMMdd_HHmmss}.zip";
	}

	public static Task<ZipCompressionResult> CompressToZipAsync(
		IReadOnlyList<string> sourcePaths,
		string destinationZipPath,
		CompressionLevel compressionLevel = CompressionLevel.Optimal,
		IProgress<ZipCompressionProgress>? progress = null,
		CancellationToken cancellationToken = default
	) => Task.Run(
		() => CompressToZipCore(sourcePaths, destinationZipPath, compressionLevel, progress, cancellationToken),
		CancellationToken.None
	);

	private static ZipCompressionResult CompressToZipCore(
		IReadOnlyList<string> sourcePaths,
		string destinationZipPath,
		CompressionLevel compressionLevel,
		IProgress<ZipCompressionProgress>? progress,
		CancellationToken cancellationToken
	) {
		if (sourcePaths is null || sourcePaths.Count == 0) {
			return new ZipCompressionResult(false, false, destinationZipPath, 0, 0, 0, AppStrings.Zip_NoItemsSelected);
		}
		if (string.IsNullOrWhiteSpace(destinationZipPath)) {
			return new ZipCompressionResult(false, false, string.Empty, 0, 0, 0, AppStrings.Zip_InvalidDestPath);
		}

		string fullDestZip = Path.GetFullPath(destinationZipPath);
		string? destParent = Path.GetDirectoryName(fullDestZip);
		if (!string.IsNullOrEmpty(destParent)) {
			_ = Directory.CreateDirectory(destParent);
		}

		string tempZipPath = $"{fullDestZip}.{Guid.NewGuid():N}.sfe_tmp";

		try {
			List<PendingZipEntry> plan = BuildCompressionPlan(sourcePaths, fullDestZip, tempZipPath, out long totalBytes, cancellationToken);
			cancellationToken.ThrowIfCancellationRequested();

			int totalEntries = plan.Count;
			int processedEntries = 0;
			long processedBytes = 0;
			byte[] buffer = new byte[StreamCopyBufferSize];

			progress?.Report(new ZipCompressionProgress(0, totalEntries, 0, totalBytes, string.Empty));

			using (FileStream outStream = new(tempZipPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
			using (ZipArchive archive = new(outStream, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: Encoding.UTF8)) {
				for (int i = 0; i < plan.Count; i++) {
					cancellationToken.ThrowIfCancellationRequested();
					PendingZipEntry item = plan[i];
					progress?.Report(new ZipCompressionProgress(processedEntries, totalEntries, processedBytes, totalBytes, item.EntryName));

					if (item.IsDirectory) {
						_ = archive.CreateEntry(item.EntryName, CompressionLevel.NoCompression);
						processedEntries++;
						progress?.Report(new ZipCompressionProgress(processedEntries, totalEntries, processedBytes, totalBytes, item.EntryName));
						continue;
					}

					ZipArchiveEntry zipEntry = archive.CreateEntry(item.EntryName, compressionLevel);
					try {
						zipEntry.LastWriteTime = File.GetLastWriteTime(item.SourceFullPath);
					} catch {
					}

					using (FileStream src = new(
						item.SourceFullPath,
						FileMode.Open,
						FileAccess.Read,
						FileShare.ReadWrite | FileShare.Delete,
						StreamCopyBufferSize,
						FileOptions.SequentialScan
					))
					using (Stream dst = zipEntry.Open()) {
						int bytesRead;
						while ((bytesRead = src.Read(buffer, 0, buffer.Length)) > 0) {
							cancellationToken.ThrowIfCancellationRequested();
							dst.Write(buffer, 0, bytesRead);
							processedBytes += bytesRead;
							progress?.Report(new ZipCompressionProgress(processedEntries, totalEntries, processedBytes, totalBytes, item.EntryName));
						}
					}

					processedEntries++;
					progress?.Report(new ZipCompressionProgress(processedEntries, totalEntries, processedBytes, totalBytes, item.EntryName));
				}
			}

			cancellationToken.ThrowIfCancellationRequested();
			File.Move(tempZipPath, fullDestZip, overwrite: true);

			long outputSize = File.Exists(fullDestZip) ? new FileInfo(fullDestZip).Length : 0L;
			return new ZipCompressionResult(
				IsSuccess: true,
				IsCancelled: false,
				OutputZipPath: fullDestZip,
				EntryCount: processedEntries,
				SourceTotalBytes: totalBytes,
				OutputZipBytes: outputSize
			);
		} catch (OperationCanceledException) {
			TryDeleteQuietly(tempZipPath);
			return new ZipCompressionResult(false, IsCancelled: true, fullDestZip, 0, 0, 0, AppStrings.Zip_Cancelled);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			TryDeleteQuietly(tempZipPath);
			return new ZipCompressionResult(false, IsCancelled: false, fullDestZip, 0, 0, 0, ex.Message);
		}
	}

	private static List<PendingZipEntry> BuildCompressionPlan(
		IReadOnlyList<string> sourcePaths,
		string fullDestZip,
		string tempZipPath,
		out long totalBytes,
		CancellationToken cancellationToken
	) {
		List<PendingZipEntry> result = [];
		HashSet<string> usedEntryNames = new(StringComparer.OrdinalIgnoreCase);
		long accumulatedBytes = 0;

		foreach (string rawPath in sourcePaths) {
			cancellationToken.ThrowIfCancellationRequested();
			if (string.IsNullOrWhiteSpace(rawPath)) {
				continue;
			}

			string fullSrc = Path.GetFullPath(rawPath).TrimEnd('\\', '/');
			if (string.Equals(fullSrc, fullDestZip, StringComparison.OrdinalIgnoreCase)
				|| string.Equals(fullSrc, tempZipPath, StringComparison.OrdinalIgnoreCase)) {
				continue;
			}

			if (File.Exists(fullSrc)) {
				string entryName = EnsureUniqueEntryName(Path.GetFileName(fullSrc), usedEntryNames);
				long len = TryGetFileLength(fullSrc);
				accumulatedBytes += len;
				result.Add(new PendingZipEntry(fullSrc, entryName, IsDirectory: false));
			} else if (Directory.Exists(fullSrc)) {
				string rootFolderName = Path.GetFileName(fullSrc);
				if (string.IsNullOrWhiteSpace(rootFolderName)) {
					rootFolderName = "Folder";
				}
				CollectDirectoryRecursive(
					fullSrc,
					rootFolderName,
					fullDestZip,
					tempZipPath,
					result,
					usedEntryNames,
					ref accumulatedBytes,
					cancellationToken
				);
			}
		}

		totalBytes = accumulatedBytes;
		return result;
	}

	private static void CollectDirectoryRecursive(
		string directoryPath,
		string relativePrefix,
		string fullDestZip,
		string tempZipPath,
		List<PendingZipEntry> result,
		HashSet<string> usedEntryNames,
		ref long accumulatedBytes,
		CancellationToken cancellationToken
	) {
		cancellationToken.ThrowIfCancellationRequested();
		bool hadAnyChild = false;

		EnumerationOptions enumOpts = new() {
			IgnoreInaccessible = true,
			RecurseSubdirectories = false,
			AttributesToSkip = FileAttributes.ReparsePoint,
		};

		try {
			foreach (string file in Directory.EnumerateFiles(directoryPath, "*", enumOpts)) {
				cancellationToken.ThrowIfCancellationRequested();
				if (string.Equals(file, fullDestZip, StringComparison.OrdinalIgnoreCase)
					|| string.Equals(file, tempZipPath, StringComparison.OrdinalIgnoreCase)) {
					continue;
				}
				hadAnyChild = true;
				string rel = $"{relativePrefix}/{Path.GetFileName(file)}";
				string entryName = EnsureUniqueEntryName(rel, usedEntryNames);
				accumulatedBytes += TryGetFileLength(file);
				result.Add(new PendingZipEntry(file, entryName, IsDirectory: false));
			}

			foreach (string subDir in Directory.EnumerateDirectories(directoryPath, "*", enumOpts)) {
				cancellationToken.ThrowIfCancellationRequested();
				hadAnyChild = true;
				string subRel = $"{relativePrefix}/{Path.GetFileName(subDir)}";
				CollectDirectoryRecursive(
					subDir,
					subRel,
					fullDestZip,
					tempZipPath,
					result,
					usedEntryNames,
					ref accumulatedBytes,
					cancellationToken
				);
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		if (!hadAnyChild) {
			string dirEntryName = EnsureUniqueEntryName(relativePrefix.TrimEnd('/') + "/", usedEntryNames);
			result.Add(new PendingZipEntry(directoryPath, dirEntryName, IsDirectory: true));
		}
	}

	private static string EnsureUniqueEntryName(string candidate, HashSet<string> used) {
		string normalized = candidate.Replace('\\', '/');
		if (used.Add(normalized)) {
			return normalized;
		}
		bool isDir = normalized.EndsWith('/');
		string trimmed = isDir ? normalized[..^1] : normalized;
		int idx = 2;
		while (true) {
			string next = isDir
				? $"{trimmed} ({idx})/"
				: $"{Path.ChangeExtension(trimmed, null)} ({idx}){Path.GetExtension(trimmed)}";
			if (used.Add(next)) {
				return next;
			}
			idx++;
		}
	}

	private static long TryGetFileLength(string filePath) {
		try {
			return new FileInfo(filePath).Length;
		} catch {
			return 0L;
		}
	}

	private static void TryDeleteQuietly(string filePath) {
		try {
			if (File.Exists(filePath)) {
				File.Delete(filePath);
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private readonly record struct PendingZipEntry(string SourceFullPath, string EntryName, bool IsDirectory);
}
