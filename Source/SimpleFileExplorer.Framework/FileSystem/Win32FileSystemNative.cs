using System;
using System.Runtime.InteropServices;

namespace SimpleFileExplorer.Framework.FileSystem;

internal static unsafe class Win32FileSystemNative {
	public static readonly nint InvalidHandleValue = new(-1);

	public const int NoError = 0;
	public const int ErrorFileNotFound = 2;
	public const int ErrorPathNotFound = 3;
	public const int ErrorAccessDenied = 5;
	public const int ErrorNoMoreFiles = 18;
	public const int ErrorNotReady = 21;
	public const int ErrorBadNetPath = 53;
	public const int ErrorBadNetName = 67;
	public const int ErrorInvalidName = 123;
	public const int ErrorMoreData = 234;
	public const int ErrorDirectory = 267;
	public const int ErrorConnectionUnavail = 1201;
	public const int ErrorLogonFailure = 1326;

	public const int FindFirstExLargeFetch = 0x00000002;

	public const uint InvalidFileAttributes = 0xFFFFFFFF;

	public const uint DriveUnknown = 0;
	public const uint DriveNoRootDir = 1;
	public const uint DriveRemovable = 2;
	public const uint DriveFixed = 3;
	public const uint DriveRemote = 4;
	public const uint DriveCdRom = 5;
	public const uint DriveRamDisk = 6;

	public enum FindexInfoLevels {
		FindExInfoStandard = 0,
		FindExInfoBasic = 1,
	}

	public enum FindexSearchOps {
		FindExSearchNameMatch = 0,
		FindExSearchLimitToDirectories = 1,
	}

	[StructLayout(LayoutKind.Sequential)]
	public struct FileTimeRaw {
		public uint LowDateTime;
		public uint HighDateTime;

		public readonly DateTime ToLocalDateTimeSafe() {
			long ticks = ((long)HighDateTime << 32) | LowDateTime;
			if (ticks <= 0) {
				return default;
			}
			// DateTime.FromFileTime 合法区间上限保护，防止损坏的 FAT/网络时间戳抛异常
			const long maxFileTime = 2650467743999999999L;
			if (ticks > maxFileTime) {
				return default;
			}
			return DateTime.FromFileTime(ticks);
		}
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	public struct Win32FindDataW {
		public uint FileAttributes;
		public FileTimeRaw CreationTime;
		public FileTimeRaw LastAccessTime;
		public FileTimeRaw LastWriteTime;
		public uint FileSizeHigh;
		public uint FileSizeLow;
		public uint Reserved0;
		public uint Reserved1;
		public fixed char FileName[260];
		public fixed char AlternateFileName[14];

		public readonly long FileSize => ((long)FileSizeHigh << 32) | FileSizeLow;
	}

	[DllImport("kernel32.dll", EntryPoint = "FindFirstFileExW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
	public static extern nint FindFirstFileExW(
		string lpFileName,
		FindexInfoLevels fInfoLevelId,
		out Win32FindDataW lpFindFileData,
		FindexSearchOps fSearchOp,
		nint lpSearchFilter,
		int dwAdditionalFlags
	);

	[DllImport("kernel32.dll", EntryPoint = "FindNextFileW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	public static extern bool FindNextFileW(nint hFindFile, out Win32FindDataW lpFindFileData);

	[DllImport("kernel32.dll", EntryPoint = "FindClose", SetLastError = true, ExactSpelling = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	public static extern bool FindClose(nint hFindFile);

	[DllImport("kernel32.dll", EntryPoint = "GetLogicalDrives", SetLastError = true, ExactSpelling = true)]
	public static extern uint GetLogicalDrives();

	[DllImport("kernel32.dll", EntryPoint = "GetDriveTypeW", CharSet = CharSet.Unicode, ExactSpelling = true)]
	public static extern uint GetDriveTypeW(string lpRootPathName);

	[DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	public static extern bool GetDiskFreeSpaceExW(
		string lpDirectoryName,
		out ulong lpFreeBytesAvailableToCaller,
		out ulong lpTotalNumberOfBytes,
		out ulong lpTotalNumberOfFreeBytes
	);

	[DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	public static extern bool GetDiskFreeSpaceW(
		string lpRootPathName,
		out uint lpSectorsPerCluster,
		out uint lpBytesPerSector,
		out uint lpNumberOfFreeClusters,
		out uint lpTotalNumberOfClusters
	);

	[DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	public static extern bool GetVolumeInformationW(
		string lpRootPathName,
		char* lpVolumeNameBuffer,
		int nVolumeNameSize,
		out uint lpVolumeSerialNumber,
		out uint lpMaximumComponentLength,
		out uint lpFileSystemFlags,
		char* lpFileSystemNameBuffer,
		int nFileSystemNameSize
	);

	[DllImport("kernel32.dll", EntryPoint = "GetFileAttributesW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
	public static extern uint GetFileAttributesW(string lpFileName);

	[DllImport("mpr.dll", EntryPoint = "WNetGetConnectionW", CharSet = CharSet.Unicode, ExactSpelling = true)]
	public static extern int WNetGetConnectionW(
		string lpLocalName,
		char* lpRemoteName,
		ref int lpnLength
	);

	public static string ToExtendedLengthPath(string normalizedLocalPath) {
		if (normalizedLocalPath.StartsWith(@"\\?\", StringComparison.Ordinal)) {
			return normalizedLocalPath;
		}
		if (normalizedLocalPath.StartsWith(@"\\", StringComparison.Ordinal)) {
			return @"\\?\UNC\" + normalizedLocalPath[2..];
		}
		return @"\\?\" + normalizedLocalPath;
	}

	public static string ToExtendedSearchPattern(string normalizedLocalPath) {
		string extended = ToExtendedLengthPath(normalizedLocalPath);
		return extended.EndsWith('\\') ? extended + "*" : extended + @"\*";
	}
}
