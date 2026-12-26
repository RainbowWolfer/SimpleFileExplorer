using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.FileSystem;

public readonly record struct DirectoryLoadOptions(
	bool IncludeHidden = false,
	bool IncludeProtectedSystem = false,
	FileSortOptions Sort = default,
	int TimeoutMilliseconds = 5000
) {
	public static DirectoryLoadOptions Default => new(
		IncludeHidden: false,
		IncludeProtectedSystem: false,
		Sort: FileSortOptions.Default,
		TimeoutMilliseconds: 5000
	);
}

public enum DirectoryLoadStatus : byte {
	Success = 0,
	NotFound = 1,
	AccessDenied = 2,
	TimedOut = 3,
	Cancelled = 4,
	Error = 5,
}

public sealed class DirectoryLoadResult {
	public required ExplorerLocation Location { get; init; }

	public required DirectoryLoadStatus Status { get; init; }

	public FileEntry[] Entries { get; init; } = [];

	public int DirectoryCount { get; init; }

	public int FileCount { get; init; }

	public long TotalFileBytes { get; init; }

	public long? VolumeTotalBytes { get; init; }

	public long? VolumeFreeBytes { get; init; }

	public double ElapsedMilliseconds { get; init; }

	public string? ErrorMessage { get; init; }

	public bool IsSuccess => Status == DirectoryLoadStatus.Success;
}

/// <summary>
/// 轻量虚拟文件系统（VFS）提供者契约。
/// 第一期仅实现 <see cref="LocalFileSystemProvider"/>；后续阶段可按协议平滑挂载 SFTP、压缩包内直读与搜索结果提供者。
/// </summary>
public interface IFileSystemProvider {
	string Scheme { get; }

	bool CanHandle(ExplorerLocation location);

	Task<DirectoryLoadResult> LoadDirectoryAsync(
		ExplorerLocation location,
		DirectoryLoadOptions options,
		CancellationToken cancellationToken = default
	);

	Task<IReadOnlyList<FileEntry>> LoadChildDirectoriesAsync(
		ExplorerLocation location,
		bool includeHidden = false,
		bool includeProtectedSystem = false,
		int timeoutMilliseconds = 4000,
		CancellationToken cancellationToken = default
	);
}
