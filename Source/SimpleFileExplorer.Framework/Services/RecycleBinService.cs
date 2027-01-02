using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Strings;
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.Services;

public readonly record struct RecycleBinSummary(
	bool HasItems,
	long ItemCount,
	long TotalBytes
);

public sealed record RecycleBinEntryMetadata(
	string BackingDataPath,
	string MetadataHeaderPath,
	string OriginalFullPath,
	string OriginalDirectory,
	string OriginalName,
	long OriginalSizeBytes,
	DateTime DeletedLocalTime,
	bool IsDirectory
);

public sealed class RecycleBinOperationResult {
	public bool IsSuccess { get; init; }

	public int ProcessedCount { get; init; }

	public IReadOnlyList<string> RestoredPaths { get; init; } = [];

	public IReadOnlyList<string> AffectedDirectories { get; init; } = [];

	public string StatusMessage { get; init; } = string.Empty;

	public string? ErrorMessage { get; init; }
}

public interface IRecycleBinService {
	event Action? Changed;

	RecycleBinSummary QuerySummary();

	void NotifyChanged();

	bool TryGetMetadata(string backingDataPath, out RecycleBinEntryMetadata metadata);

	string GetOriginalParentDirectory(string backingDataPath);

	Task<RecycleBinOperationResult> RestoreItemsAsync(
		IReadOnlyList<string> backingDataPaths,
		CancellationToken cancellationToken = default
	);

	Task<RecycleBinOperationResult> DeletePermanentlyAsync(
		IReadOnlyList<string> backingDataPaths,
		CancellationToken cancellationToken = default
	);

	Task<RecycleBinOperationResult> EmptyRecycleBinAsync(
		nint ownerHwnd = 0,
		bool silent = true,
		CancellationToken cancellationToken = default
	);
}

/// <summary>
/// 原生 Windows 回收站（<c>$Recycle.Bin\&lt;SID&gt;\</c>）高速枚举、元数据映射、原位置还原与清空服务：
/// 1. 直接解析 Windows Vista ~ Windows 11 的 <c>$Ixxxxxx</c> v1/v2 二进制元数据头，毫秒级读取原路径、删除时间与精确字节数；
/// 2. 将条目 <see cref="FileEntry.FullPath"/> 指向真实 <c>$Rxxxxxx</c> 物理实体，天然兼容缩略图解码、右侧文件预览与类型图标；
/// 3. 支持安全无覆盖还原（自动重建已删父目录、同名冲突自动附加 <c>(还原)</c> 后缀）、单选/多选彻底删除与 <c>SHEmptyRecycleBinW</c> 一键清空。
/// </summary>
public sealed class RecycleBinService : IRecycleBinService, IFileSystemProvider {
	private const uint SHERB_NOCONFIRMATION = 0x00000001;
	private const uint SHERB_NOPROGRESSUI = 0x00000002;
	private const uint SHERB_NOSOUND = 0x00000004;

	public static RecycleBinService Instance { get; } = new();

	private readonly ConcurrentDictionary<string, RecycleBinEntryMetadata> metadataByBackingPath =
		new(StringComparer.OrdinalIgnoreCase);

	private readonly string? currentUserSid;

	public string Scheme => ExplorerLocation.SchemeRecycleBin;

	public event Action? Changed;

	private RecycleBinService() {
		try {
			currentUserSid = WindowsIdentity.GetCurrent().User?.Value;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	public bool CanHandle(ExplorerLocation location) => location.Kind == LocationKind.RecycleBin
			|| string.Equals(location.Scheme, ExplorerLocation.SchemeRecycleBin, StringComparison.OrdinalIgnoreCase);

	public void NotifyChanged() => Changed?.Invoke();

	public RecycleBinSummary QuerySummary() {
		try {
			SHQUERYRBINFO info = new() { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
			int hr = SHQueryRecycleBinW(null, ref info);
			if (hr == 0) {
				long count = Math.Max(0L, info.i64NumItems);
				long bytes = Math.Max(0L, info.i64Size);
				return new RecycleBinSummary(count > 0 || bytes > 0, count, bytes);
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		bool anyFound = !metadataByBackingPath.IsEmpty;
		return new RecycleBinSummary(anyFound, metadataByBackingPath.Count, 0L);
	}

	public bool TryGetMetadata(string backingDataPath, out RecycleBinEntryMetadata metadata) {
		if (!string.IsNullOrWhiteSpace(backingDataPath)
			&& metadataByBackingPath.TryGetValue(backingDataPath, out RecycleBinEntryMetadata? found)
			&& found is not null) {
			metadata = found;
			return true;
		}
		metadata = null!;
		return false;
	}

	public string GetOriginalParentDirectory(string backingDataPath) {
		if (TryGetMetadata(backingDataPath, out RecycleBinEntryMetadata meta)) {
			return meta.OriginalDirectory;
		}
		return string.Empty;
	}

	public Task<DirectoryLoadResult> LoadDirectoryAsync(
		ExplorerLocation location,
		DirectoryLoadOptions options,
		CancellationToken cancellationToken = default
	) => Task.Run(() => LoadRecycleBinCore(location, options.Sort, cancellationToken), cancellationToken);

	public Task<IReadOnlyList<FileEntry>> LoadChildDirectoriesAsync(
		ExplorerLocation location,
		bool includeHidden = false,
		bool includeProtectedSystem = false,
		int timeoutMilliseconds = 4000,
		CancellationToken cancellationToken = default
	) => Task.FromResult<IReadOnlyList<FileEntry>>([]);

	private DirectoryLoadResult LoadRecycleBinCore(
		ExplorerLocation location,
		FileSortOptions sort,
		CancellationToken cancellationToken
	) {
		Stopwatch sw = Stopwatch.StartNew();
		List<FileEntry> entries = [];
		Dictionary<string, RecycleBinEntryMetadata> freshMap = new(StringComparer.OrdinalIgnoreCase);
		int dirCount = 0;
		int fileCount = 0;
		long totalBytes = 0;

		List<string> recycleFolders = DiscoverUserRecycleBinFolders();
		foreach (string sidFolder in recycleFolders) {
			cancellationToken.ThrowIfCancellationRequested();
			ScanSingleSidRecycleFolder(sidFolder, entries, freshMap, ref dirCount, ref fileCount, ref totalBytes, cancellationToken);
		}

		metadataByBackingPath.Clear();
		foreach (KeyValuePair<string, RecycleBinEntryMetadata> kv in freshMap) {
			metadataByBackingPath[kv.Key] = kv.Value;
		}

		if (entries.Count > 1) {
			entries.Sort(new FileEntryComparer(
				sort,
				textMetadataResolver: sort.Column == FileSortColumn.ParentPath
					? e => freshMap.TryGetValue(e.FullPath, out RecycleBinEntryMetadata? m) ? m.OriginalDirectory : string.Empty
					: null
			));
		}

		return new DirectoryLoadResult {
			Location = location,
			Status = DirectoryLoadStatus.Success,
			Entries = entries.ToArray(),
			DirectoryCount = dirCount,
			FileCount = fileCount,
			TotalFileBytes = totalBytes,
			ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
		};
	}

	internal static void ScanSingleSidRecycleFolder(
		string sidFolder,
		List<FileEntry> entries,
		Dictionary<string, RecycleBinEntryMetadata> map,
		ref int dirCount,
		ref int fileCount,
		ref long totalBytes,
		CancellationToken cancellationToken = default
	) {
		if (!Directory.Exists(sidFolder)) {
			return;
		}

		string[] headerFiles;
		try {
			headerFiles = Directory.GetFiles(sidFolder, "$I*", SearchOption.TopDirectoryOnly);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return;
		}

		foreach (string headerPath in headerFiles) {
			cancellationToken.ThrowIfCancellationRequested();
			string headerFileName = Path.GetFileName(headerPath);
			if (headerFileName.Length < 3 || !headerFileName.StartsWith("$I", StringComparison.OrdinalIgnoreCase)) {
				continue;
			}

			string backingFileName = "$R" + headerFileName[2..];
			string backingPath = Path.Combine(sidFolder, backingFileName);
			bool isDir = Directory.Exists(backingPath);
			bool isFile = !isDir && File.Exists(backingPath);
			if (!isDir && !isFile) {
				continue;
			}

			if (!TryReadDollarIHeaderFile(headerPath, out long origSize, out DateTime deletedLocal, out string origFullPath)) {
				continue;
			}

			string origName = Path.GetFileName(origFullPath.TrimEnd('\\', '/'));
			if (string.IsNullOrWhiteSpace(origName)) {
				origName = origFullPath;
			}
			string origDir = Path.GetDirectoryName(origFullPath) ?? Path.GetPathRoot(origFullPath) ?? string.Empty;

			DateTime createdLocal = deletedLocal;
			FileAttributes attrs = isDir ? FileAttributes.Directory : FileAttributes.Normal;
			try {
				FileSystemInfo fsi = isDir ? new DirectoryInfo(backingPath) : new FileInfo(backingPath);
				createdLocal = fsi.CreationTime;
				attrs = fsi.Attributes;
				if (!isDir && origSize < 0 && fsi is FileInfo fi) {
					origSize = fi.Length;
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}

			if (isDir) {
				attrs |= FileAttributes.Directory;
				dirCount++;
			} else {
				attrs &= ~FileAttributes.Directory;
				fileCount++;
			}

			long normalizedSize = Math.Max(0L, origSize);
			totalBytes += normalizedSize;

			RecycleBinEntryMetadata meta = new(
				BackingDataPath: backingPath,
				MetadataHeaderPath: headerPath,
				OriginalFullPath: origFullPath,
				OriginalDirectory: origDir,
				OriginalName: origName,
				OriginalSizeBytes: normalizedSize,
				DeletedLocalTime: deletedLocal,
				IsDirectory: isDir
			);
			map[backingPath] = meta;

			entries.Add(new FileEntry(
				Name: origName,
				FullPath: backingPath,
				Extension: isDir ? string.Empty : FileEntry.ExtractNormalizedExtension(origName),
				Kind: isDir ? FileEntryKind.Directory : FileEntryKind.File,
				Attributes: attrs,
				SizeBytes: normalizedSize,
				ModifiedTime: deletedLocal,
				CreatedTime: createdLocal
			));
		}
	}

	public static bool TryReadDollarIHeaderFile(
		string headerFilePath,
		out long originalSizeBytes,
		out DateTime deletedLocalTime,
		out string originalFullPath
	) {
		originalSizeBytes = 0;
		deletedLocalTime = DateTime.MinValue;
		originalFullPath = string.Empty;

		try {
			byte[] bytes;
			using (FileStream fs = new(
				headerFilePath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete
			)) {
				if (fs.Length is < 28 or > 131072) {
					return false;
				}
				bytes = new byte[(int)fs.Length];
				int offset = 0;
				while (offset < bytes.Length) {
					int r = fs.Read(bytes, offset, bytes.Length - offset);
					if (r <= 0) {
						break;
					}
					offset += r;
				}
			}

			return TryParseDollarIHeader(bytes, out originalSizeBytes, out deletedLocalTime, out originalFullPath);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		}
	}

	/// <summary>
	/// 解析 Windows <c>$Ixxxxxx</c> 回收站元数据头（同时兼容 v1 固定 520B 路径与 Win10/11 v2 变长路径格式）。
	/// </summary>
	public static bool TryParseDollarIHeader(
		ReadOnlySpan<byte> data,
		out long originalSizeBytes,
		out DateTime deletedLocalTime,
		out string originalFullPath
	) {
		originalSizeBytes = 0;
		deletedLocalTime = DateTime.MinValue;
		originalFullPath = string.Empty;

		if (data.Length < 28) {
			return false;
		}

		long version = BinaryPrimitives.ReadInt64LittleEndian(data[..8]);
		long fileSize = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(8, 8));
		long deletedFileTime = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(16, 8));

		ReadOnlySpan<byte> pathBytes;
		if (version == 2) {
			uint charCount = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(24, 4));
			if (charCount is 0 or > 32768) {
				return false;
			}
			int byteLen = (int)charCount * 2;
			int avail = data.Length - 28;
			if (avail < 2) {
				return false;
			}
			pathBytes = data.Slice(28, Math.Min(byteLen, avail & ~1));
		} else if (version == 1) {
			int avail = data.Length - 24;
			if (avail < 2) {
				return false;
			}
			pathBytes = data.Slice(24, avail & ~1);
		} else {
			return false;
		}

		string rawPath = Encoding.Unicode.GetString(pathBytes);
		int nulIdx = rawPath.IndexOf('\0');
		if (nulIdx >= 0) {
			rawPath = rawPath[..nulIdx];
		}
		rawPath = ExplorerLocation.NormalizeLocalPath(rawPath);
		if (string.IsNullOrWhiteSpace(rawPath)) {
			return false;
		}

		DateTime localTime;
		try {
			localTime = deletedFileTime > 0
				? DateTime.FromFileTimeUtc(deletedFileTime).ToLocalTime()
				: DateTime.Now;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			localTime = DateTime.Now;
		}

		originalSizeBytes = Math.Max(0L, fileSize);
		deletedLocalTime = localTime;
		originalFullPath = rawPath;
		return true;
	}

	public Task<RecycleBinOperationResult> RestoreItemsAsync(
		IReadOnlyList<string> backingDataPaths,
		CancellationToken cancellationToken = default
	) => Task.Run(() => RestoreItemsCore(backingDataPaths, cancellationToken), cancellationToken);

	private RecycleBinOperationResult RestoreItemsCore(
		IReadOnlyList<string> backingDataPaths,
		CancellationToken cancellationToken
	) {
		if (backingDataPaths is null || backingDataPaths.Count == 0) {
			return new RecycleBinOperationResult { IsSuccess = true, StatusMessage = AppStrings.RecycleBin_RestoreNoSelection };
		}

		List<string> restored = new(backingDataPaths.Count);
		HashSet<string> affectedDirs = new(StringComparer.OrdinalIgnoreCase);
		string? firstError = null;

		foreach (string backing in backingDataPaths) {
			cancellationToken.ThrowIfCancellationRequested();
			if (string.IsNullOrWhiteSpace(backing)) {
				continue;
			}

			RecycleBinEntryMetadata? meta = ResolveOrLoadMetadata(backing);
			if (meta is null) {
				firstError ??= LocalizationManager.Format(nameof(AppStrings.RecycleBin_MetadataMissingFormat), "Recycle Bin metadata not found: {0}", Path.GetFileName(backing));
				continue;
			}

			try {
				string targetDir = string.IsNullOrWhiteSpace(meta.OriginalDirectory)
					? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
					: meta.OriginalDirectory;
				_ = Directory.CreateDirectory(targetDir);

				string destinationPath = BuildNonConflictingRestorePath(
					Path.Combine(targetDir, meta.OriginalName),
					meta.IsDirectory
				);

				if (meta.IsDirectory) {
					MoveDirectoryCrossOrSameVolume(meta.BackingDataPath, destinationPath);
				} else {
					File.Move(meta.BackingDataPath, destinationPath);
				}

				TryDeleteMetadataFile(meta.MetadataHeaderPath);
				_ = metadataByBackingPath.TryRemove(meta.BackingDataPath, out _);

				restored.Add(destinationPath);
				affectedDirs.Add(targetDir);
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				firstError ??= LocalizationManager.Format(nameof(AppStrings.RecycleBin_RestoreFailedFormat), "Failed to restore \"{0}\": {1}", meta.OriginalName, ex.Message);
			}
		}

		if (restored.Count > 0) {
			Changed?.Invoke();
		}

		return new RecycleBinOperationResult {
			IsSuccess = restored.Count > 0 || firstError is null,
			ProcessedCount = restored.Count,
			RestoredPaths = restored,
			AffectedDirectories = [.. affectedDirs],
			StatusMessage = restored.Count > 0 ? LocalizationManager.Format(nameof(AppStrings.RecycleBin_RestoreSuccessFormat), "Restored {0} item(s) to original location", restored.Count) : (firstError ?? AppStrings.RecycleBin_RestoreNothingDone),
			ErrorMessage = firstError,
		};
	}

	public Task<RecycleBinOperationResult> DeletePermanentlyAsync(
		IReadOnlyList<string> backingDataPaths,
		CancellationToken cancellationToken = default
	) => Task.Run(() => DeletePermanentlyCore(backingDataPaths, cancellationToken), cancellationToken);

	private RecycleBinOperationResult DeletePermanentlyCore(
		IReadOnlyList<string> backingDataPaths,
		CancellationToken cancellationToken
	) {
		if (backingDataPaths is null || backingDataPaths.Count == 0) {
			return new RecycleBinOperationResult { IsSuccess = true, StatusMessage = AppStrings.RecycleBin_DeleteNoSelection };
		}

		int deleted = 0;
		string? firstError = null;

		foreach (string backing in backingDataPaths) {
			cancellationToken.ThrowIfCancellationRequested();
			if (string.IsNullOrWhiteSpace(backing)) {
				continue;
			}

			RecycleBinEntryMetadata? meta = ResolveOrLoadMetadata(backing);
			string headerPath = meta?.MetadataHeaderPath ?? DeriveHeaderPathFromBacking(backing);

			try {
				if (Directory.Exists(backing)) {
					ForceDeleteDirectoryRecursive(new DirectoryInfo(backing));
				} else if (File.Exists(backing)) {
					File.SetAttributes(backing, FileAttributes.Normal);
					File.Delete(backing);
				}

				TryDeleteMetadataFile(headerPath);
				_ = metadataByBackingPath.TryRemove(backing, out _);
				deleted++;
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				string label = meta?.OriginalName ?? Path.GetFileName(backing);
				firstError ??= LocalizationManager.Format(nameof(AppStrings.RecycleBin_DeleteFailedFormat), "Failed to permanently delete \"{0}\": {1}", label, ex.Message);
			}
		}

		if (deleted > 0) {
			Changed?.Invoke();
		}

		return new RecycleBinOperationResult {
			IsSuccess = deleted > 0 || firstError is null,
			ProcessedCount = deleted,
			StatusMessage = deleted > 0 ? LocalizationManager.Format(nameof(AppStrings.RecycleBin_DeleteSuccessFormat), "Permanently deleted {0} item(s) from Recycle Bin", deleted) : (firstError ?? AppStrings.RecycleBin_DeleteNothingDone),
			ErrorMessage = firstError,
		};
	}

	public Task<RecycleBinOperationResult> EmptyRecycleBinAsync(
		nint ownerHwnd = 0,
		bool silent = true,
		CancellationToken cancellationToken = default
	) => Task.Run(() => {
		try {
			uint flags = silent
				? (SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND)
				: 0u;
			int hr = SHEmptyRecycleBinW(ownerHwnd, null, flags);
			// S_OK (0) 或 E_UNEXPECTED (0x8000FFFF，回收站本就为空时 Windows 返回该值) 均视为成功
			bool ok = (uint)hr is 0u or 0x8000FFFFu;
			metadataByBackingPath.Clear();
			Changed?.Invoke();

			return new RecycleBinOperationResult {
				IsSuccess = ok,
				StatusMessage = ok ? AppStrings.RecycleBin_EmptySuccess : LocalizationManager.Format(nameof(AppStrings.RecycleBin_EmptyFailedHrFormat), "Failed to empty Recycle Bin (0x{0})", hr.ToString("X8")),
				ErrorMessage = ok ? null : LocalizationManager.Format(nameof(AppStrings.RecycleBin_EmptyFailedDetailFormat), "System returned error 0x{0} while emptying Recycle Bin", hr.ToString("X8")),
			};
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return new RecycleBinOperationResult {
				IsSuccess = false,
				StatusMessage = AppStrings.RecycleBin_EmptyFailed,
				ErrorMessage = ex.Message,
			};
		}
	}, cancellationToken);

	private RecycleBinEntryMetadata? ResolveOrLoadMetadata(string backingDataPath) {
		if (metadataByBackingPath.TryGetValue(backingDataPath, out RecycleBinEntryMetadata? cached)) {
			return cached;
		}

		string headerPath = DeriveHeaderPathFromBacking(backingDataPath);
		if (string.IsNullOrEmpty(headerPath) || !File.Exists(headerPath)) {
			return null;
		}

		if (!TryReadDollarIHeaderFile(headerPath, out long origSize, out DateTime deletedLocal, out string origFullPath)) {
			return null;
		}

		string origName = Path.GetFileName(origFullPath.TrimEnd('\\', '/'));
		if (string.IsNullOrWhiteSpace(origName)) {
			origName = origFullPath;
		}
		string origDir = Path.GetDirectoryName(origFullPath) ?? Path.GetPathRoot(origFullPath) ?? string.Empty;
		bool isDir = Directory.Exists(backingDataPath);

		return new RecycleBinEntryMetadata(
			BackingDataPath: backingDataPath,
			MetadataHeaderPath: headerPath,
			OriginalFullPath: origFullPath,
			OriginalDirectory: origDir,
			OriginalName: origName,
			OriginalSizeBytes: origSize,
			DeletedLocalTime: deletedLocal,
			IsDirectory: isDir
		);
	}

	private static string DeriveHeaderPathFromBacking(string backingDataPath) {
		string? dir = Path.GetDirectoryName(backingDataPath);
		string name = Path.GetFileName(backingDataPath);
		if (string.IsNullOrEmpty(dir) || name.Length < 3 || !name.StartsWith("$R", StringComparison.OrdinalIgnoreCase)) {
			return string.Empty;
		}
		return Path.Combine(dir, "$I" + name[2..]);
	}

	private static string BuildNonConflictingRestorePath(string desiredPath, bool isDirectory) {
		if (!File.Exists(desiredPath) && !Directory.Exists(desiredPath)) {
			return desiredPath;
		}

		string dir = Path.GetDirectoryName(desiredPath) ?? string.Empty;
		string stem = isDirectory ? Path.GetFileName(desiredPath) : Path.GetFileNameWithoutExtension(desiredPath);
		string ext = isDirectory ? string.Empty : Path.GetExtension(desiredPath);

		for (int i = 1; i <= 9999; i++) {
			string suffix = i == 1 ? AppStrings.RecycleBin_RestoredSuffix : LocalizationManager.Format(nameof(AppStrings.RecycleBin_RestoredSuffixNumberedFormat), " (Restored {0})", i);
			string candidate = Path.Combine(dir, $"{stem}{suffix}{ext}");
			if (!File.Exists(candidate) && !Directory.Exists(candidate)) {
				return candidate;
			}
		}

		return Path.Combine(dir, $"{stem}_{Guid.NewGuid():N}{ext}");
	}

	private static void MoveDirectoryCrossOrSameVolume(string sourceDir, string destinationDir) {
		string? srcRoot = Path.GetPathRoot(sourceDir);
		string? dstRoot = Path.GetPathRoot(destinationDir);
		if (string.Equals(srcRoot, dstRoot, StringComparison.OrdinalIgnoreCase)) {
			Directory.Move(sourceDir, destinationDir);
			return;
		}

		CopyDirectoryRecursive(sourceDir, destinationDir);
		ForceDeleteDirectoryRecursive(new DirectoryInfo(sourceDir));
	}

	private static void CopyDirectoryRecursive(string sourceDir, string destinationDir) {
		_ = Directory.CreateDirectory(destinationDir);
		foreach (string file in Directory.GetFiles(sourceDir)) {
			string destFile = Path.Combine(destinationDir, Path.GetFileName(file));
			File.Copy(file, destFile, overwrite: false);
		}
		foreach (string subDir in Directory.GetDirectories(sourceDir)) {
			string destSub = Path.Combine(destinationDir, Path.GetFileName(subDir));
			CopyDirectoryRecursive(subDir, destSub);
		}
	}

	private static void ForceDeleteDirectoryRecursive(DirectoryInfo dirInfo) {
		if (!dirInfo.Exists) {
			return;
		}

		if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0) {
			dirInfo.Attributes = FileAttributes.Directory;
			dirInfo.Delete(recursive: false);
			return;
		}

		foreach (FileInfo fi in dirInfo.GetFiles()) {
			fi.Attributes = FileAttributes.Normal;
			fi.Delete();
		}
		foreach (DirectoryInfo sub in dirInfo.GetDirectories()) {
			ForceDeleteDirectoryRecursive(sub);
		}
		dirInfo.Attributes = FileAttributes.Directory;
		dirInfo.Delete(recursive: false);
	}

	private static void TryDeleteMetadataFile(string headerPath) {
		if (string.IsNullOrEmpty(headerPath)) {
			return;
		}
		try {
			if (File.Exists(headerPath)) {
				File.SetAttributes(headerPath, FileAttributes.Normal);
				File.Delete(headerPath);
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private List<string> DiscoverUserRecycleBinFolders() {
		List<string> folders = [];
		DriveInfo[] drives;
		try {
			drives = DriveInfo.GetDrives();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return folders;
		}

		foreach (DriveInfo drive in drives) {
			try {
				if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady) {
					continue;
				}
				string rootRecycle = Path.Combine(drive.RootDirectory.FullName, "$Recycle.Bin");
				if (!Directory.Exists(rootRecycle)) {
					continue;
				}

				if (!string.IsNullOrWhiteSpace(currentUserSid)) {
					string exactSidDir = Path.Combine(rootRecycle, currentUserSid);
					if (Directory.Exists(exactSidDir)) {
						folders.Add(exactSidDir);
						continue;
					}
				}

				foreach (string sub in Directory.GetDirectories(rootRecycle)) {
					folders.Add(sub);
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}

		return folders;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct SHQUERYRBINFO {
		public int cbSize;
		public long i64Size;
		public long i64NumItems;
	}

	[DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	private static extern int SHQueryRecycleBinW(
		[MarshalAs(UnmanagedType.LPWStr)] string? pszRootPath,
		ref SHQUERYRBINFO pSHQueryRBInfo
	);

	[DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	private static extern int SHEmptyRecycleBinW(
		nint hwnd,
		[MarshalAs(UnmanagedType.LPWStr)] string? pszRootPath,
		uint dwFlags
	);
}
