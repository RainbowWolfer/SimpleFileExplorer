using System;
using System.IO;

namespace SimpleFileExplorer.Framework.FileSystem;

public enum FileEntryKind : byte {
	Drive = 0,
	Directory = 1,
	File = 2,
}

public enum DriveKind : byte {
	None = 0,
	Fixed = 1,
	Removable = 2,
	Network = 3,
	CdRom = 4,
	Ram = 5,
	Unknown = 6,
}

/// <summary>
/// 高密度零冗余文件/目录/驱动器条目结构体。
/// 10 万级目录枚举时存放在连续数组中，消除逐项对象头、INotifyPropertyChanged 委托与预先字符串格式化的开销。
/// </summary>
public readonly record struct FileEntry(
	string Name,
	string FullPath,
	string Extension,
	FileEntryKind Kind,
	FileAttributes Attributes,
	long SizeBytes,
	DateTime ModifiedTime,
	DateTime CreatedTime,
	long DriveFreeBytes = -1,
	DriveKind DriveKind = DriveKind.None,
	string DriveFormat = "",
	bool IsDriveOnline = true
) {
	public bool IsDirectoryLike => Kind is FileEntryKind.Directory or FileEntryKind.Drive;

	public bool IsHidden => (Attributes & FileAttributes.Hidden) != 0;

	public bool IsSystem => (Attributes & FileAttributes.System) != 0;

	public bool IsProtectedSystem =>
		(Attributes & (FileAttributes.Hidden | FileAttributes.System)) == (FileAttributes.Hidden | FileAttributes.System);

	public bool IsReparsePoint => (Attributes & FileAttributes.ReparsePoint) != 0;

	public bool IsReadOnly => (Attributes & FileAttributes.ReadOnly) != 0;

	public bool IsEncrypted => (Attributes & FileAttributes.Encrypted) != 0;

	public bool IsCompressed => (Attributes & FileAttributes.Compressed) != 0;

	public bool IsOverlongPath => FullPath.Length >= 260;

	public long DriveUsedBytes =>
		Kind == FileEntryKind.Drive && IsDriveOnline && SizeBytes > 0 && DriveFreeBytes >= 0
			? Math.Max(0L, SizeBytes - DriveFreeBytes)
			: -1L;

	public double DriveUsedRatio =>
		Kind == FileEntryKind.Drive && IsDriveOnline && SizeBytes > 0 && DriveFreeBytes >= 0
			? Math.Clamp((double)(SizeBytes - DriveFreeBytes) / SizeBytes, 0.0, 1.0)
			: 0.0;

	public ExplorerLocation ToLocation() {
		if (ExplorerLocation.TryParseArchiveVirtualPath(FullPath, out string archiveFile, out string archiveInner)) {
			return ExplorerLocation.CreateArchive(archiveFile, archiveInner);
		}
		return ExplorerLocation.FromLocalPath(FullPath);
	}

	public static string ExtractNormalizedExtension(string fileName) {
		if (string.IsNullOrEmpty(fileName)) {
			return string.Empty;
		}
		int dotIndex = fileName.LastIndexOf('.');
		// 以点开头的无后缀隐藏配置文件（如 ".gitignore"）保留 ".gitignore" 便于类型与图标识别，末尾单点忽略
		if (dotIndex < 0 || dotIndex == fileName.Length - 1) {
			return string.Empty;
		}
		return fileName[dotIndex..].ToLowerInvariant();
	}
}
