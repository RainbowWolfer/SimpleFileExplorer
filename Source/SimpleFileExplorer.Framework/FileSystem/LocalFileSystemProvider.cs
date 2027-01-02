using Microsoft.Win32;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.FileSystem;

/// <summary>
/// 本地与局域网 SMB 文件系统高速提供者：
/// 1. 直调 Win32 FindFirstFileExW (FindExInfoBasic + FIND_FIRST_EX_LARGE_FETCH) + \\?\ 超长路径支持；
/// 2. 零字符串分配过滤 "." / ".." / 隐藏与受保护系统文件；
/// 3. “此电脑”通过 GetLogicalDrives + 并行单盘超时熔断探测，彻底杜绝离线网络盘（如 Z:\）拖死界面。
/// </summary>
public sealed class LocalFileSystemProvider : IFileSystemProvider {
	private const int NetworkDriveProbeTimeoutMs = 1200;
	private const int LocalDriveProbeTimeoutMs = 2500;

	public static LocalFileSystemProvider Instance { get; } = new();

	public string Scheme => ExplorerLocation.SchemeLocal;

	private LocalFileSystemProvider() {
	}

	public bool CanHandle(ExplorerLocation location) => location.Kind is LocationKind.ThisPc or LocationKind.LocalPath;

	public async Task<DirectoryLoadResult> LoadDirectoryAsync(
		ExplorerLocation location,
		DirectoryLoadOptions options,
		CancellationToken cancellationToken = default
	) {
		Stopwatch sw = Stopwatch.StartNew();

		if (location.Kind == LocationKind.ThisPc) {
			return await LoadDrivesResultAsync(location, options, sw, includeOptionalSystemFolders: true, cancellationToken).ConfigureAwait(false);
		}

		if (location.Kind != LocationKind.LocalPath || string.IsNullOrWhiteSpace(location.Path)) {
			return new DirectoryLoadResult {
				Location = location,
				Status = DirectoryLoadStatus.NotFound,
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
				ErrorMessage = AppStrings.LocalFs_InvalidPath,
			};
		}

		int timeoutMs = options.TimeoutMilliseconds > 0 ? options.TimeoutMilliseconds : 5000;

		try {
			Task<DirectoryLoadResult> worker = Task.Run(
				() => EnumerateLocalDirectoryCore(location, options, sw, cancellationToken)
			);
			return await worker.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), cancellationToken).ConfigureAwait(false);
		} catch (OperationCanceledException) {
			return new DirectoryLoadResult {
				Location = location,
				Status = DirectoryLoadStatus.Cancelled,
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
			};
		} catch (TimeoutException) {
			return new DirectoryLoadResult {
				Location = location,
				Status = DirectoryLoadStatus.TimedOut,
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
				ErrorMessage = LocalizationManager.Format(nameof(AppStrings.LocalFs_TimeoutFormat), "Path timed out (>{0} ms). The drive or network share may be offline.", timeoutMs),
			};
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return new DirectoryLoadResult {
				Location = location,
				Status = DirectoryLoadStatus.Error,
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
				ErrorMessage = ex.Message,
			};
		}
	}

	public async Task<IReadOnlyList<FileEntry>> LoadChildDirectoriesAsync(
		ExplorerLocation location,
		bool includeHidden = false,
		bool includeProtectedSystem = false,
		int timeoutMilliseconds = 4000,
		CancellationToken cancellationToken = default
	) {
		if (location.Kind == LocationKind.ThisPc) {
			Stopwatch sw = Stopwatch.StartNew();
			DirectoryLoadResult drives = await LoadDrivesResultAsync(
				location,
				DirectoryLoadOptions.Default,
				sw,
				includeOptionalSystemFolders: false,
				cancellationToken
			).ConfigureAwait(false);
			return drives.Entries;
		}

		if (location.Kind != LocationKind.LocalPath || string.IsNullOrWhiteSpace(location.Path)) {
			return [];
		}

		int timeoutMs = timeoutMilliseconds > 0 ? timeoutMilliseconds : 4000;
		try {
			Task<IReadOnlyList<FileEntry>> worker = Task.Run(
				() => EnumerateChildDirectoriesCore(location.Path, includeHidden, includeProtectedSystem, cancellationToken)
			);
			return await worker.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), cancellationToken).ConfigureAwait(false);
		} catch (OperationCanceledException) {
			return [];
		} catch (TimeoutException) {
			return [];
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return [];
		}
	}

	private static async Task<DirectoryLoadResult> LoadDrivesResultAsync(
		ExplorerLocation location,
		DirectoryLoadOptions options,
		Stopwatch sw,
		bool includeOptionalSystemFolders,
		CancellationToken cancellationToken
	) {
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		bool skipNetworkProbe = settings.ThisPcSkipNetworkDriveSpaceProbe;
		bool showSystemFolders = includeOptionalSystemFolders && settings.ThisPcShowSystemFoldersInView;

		Task<IReadOnlyList<FileEntry>> portableDevicesTask = MtpFileSystemProvider.Instance.EnumerateConnectedDevicesAsync(
			timeoutMilliseconds: 1500,
			cancellationToken: cancellationToken
		);

		uint mask = Win32FileSystemNative.GetLogicalDrives();
		List<Task<FileEntry>> probeTasks = new(16);
		if (mask != 0) {
			for (int i = 0; i < 26; i++) {
				if ((mask & (1u << i)) == 0) {
					continue;
				}
				char letter = (char)('A' + i);
				string rootPath = $"{letter}:\\";
				uint rawType = Win32FileSystemNative.GetDriveTypeW(rootPath);
				if (rawType == Win32FileSystemNative.DriveNoRootDir) {
					continue;
				}

				DriveKind kind = MapDriveKind(rawType);
				probeTasks.Add(ProbeDriveWithTimeoutAsync(letter, rootPath, kind, skipNetworkProbe, cancellationToken));
			}
		}

		FileEntry[] driveEntries = probeTasks.Count > 0
			? await Task.WhenAll(probeTasks).ConfigureAwait(false)
			: [];
		IReadOnlyList<FileEntry> portableEntries = await portableDevicesTask.ConfigureAwait(false);

		List<FileEntry> combined = new(driveEntries.Length + portableEntries.Count + (showSystemFolders ? 8 : 0));
		if (showSystemFolders) {
			AppendConfiguredSystemFolders(combined, settings);
		}
		combined.AddRange(driveEntries);
		if (portableEntries.Count > 0) {
			combined.AddRange(portableEntries);
		}

		FileEntry[] entries = combined.ToArray();

		FileSortOptions sort = options.Sort;
		if (sort.Column != FileSortColumn.Name || !sort.Ascending) {
			Array.Sort(entries, new FileEntryComparer(sort));
		}

		AppLogger.Debug(
			AppLogCategory.FileSystem,
			$"Enumerated This PC: total={entries.Length} (drives={driveEntries.Length}, portable={portableEntries.Count}), elapsed={sw.Elapsed.TotalMilliseconds:F1} ms"
		);

		return new DirectoryLoadResult {
			Location = location,
			Status = DirectoryLoadStatus.Success,
			Entries = entries,
			DirectoryCount = entries.Length,
			FileCount = 0,
			ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
		};
	}

	private static void AppendConfiguredSystemFolders(List<FileEntry> target, AppSettingsModel settings) {
		List<SystemTreeEntryConfigModel> configured = SystemTreeEntryConfigModel.NormalizeEntries(settings.ThisPcSystemFolders);
		HashSet<string> seenPaths = new(StringComparer.OrdinalIgnoreCase);
		foreach (SystemTreeEntryConfigModel item in configured) {
			if (!item.IsEnabled) {
				continue;
			}
			string? physicalPath = SystemTreeEntryConfigModel.TryResolvePhysicalPath(item.Kind);
			if (string.IsNullOrWhiteSpace(physicalPath) || !seenPaths.Add(physicalPath)) {
				continue;
			}
			DateTime modTime = default;
			DateTime createTime = default;
			FileAttributes attrs = FileAttributes.Directory | FileAttributes.ReadOnly;
			try {
				DirectoryInfo di = new(physicalPath);
				if (di.Exists) {
					modTime = di.LastWriteTime;
					createTime = di.CreationTime;
					attrs = di.Attributes | FileAttributes.Directory | FileAttributes.ReadOnly;
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
			target.Add(new FileEntry(
				Name: SystemTreeEntryConfigModel.GetTreeDisplayTitle(item.Kind),
				FullPath: physicalPath,
				Extension: string.Empty,
				Kind: FileEntryKind.Directory,
				Attributes: attrs,
				SizeBytes: -1,
				ModifiedTime: modTime,
				CreatedTime: createTime
			));
		}
	}

	private static async Task<FileEntry> ProbeDriveWithTimeoutAsync(
		char letter,
		string rootPath,
		DriveKind driveKind,
		bool skipNetworkProbe,
		CancellationToken cancellationToken
	) {
		if (driveKind == DriveKind.Network && skipNetworkProbe) {
			string? remotePath = TryGetNetworkDriveRemotePath(rootPath);
			string? customLabel = !string.IsNullOrEmpty(remotePath) ? TryReadMountPoints2CustomLabel(remotePath) : null;
			string displayName = FormatNetworkDriveDisplayName(letter, remotePath, customLabel, volumeLabelFallback: null);
			return new FileEntry(
				Name: displayName,
				FullPath: rootPath,
				Extension: string.Empty,
				Kind: FileEntryKind.Drive,
				Attributes: FileAttributes.Directory,
				SizeBytes: -1,
				ModifiedTime: default,
				CreatedTime: default,
				DriveFreeBytes: -1,
				DriveKind: driveKind,
				DriveFormat: string.Empty,
				IsDriveOnline: true,
				IsDriveSpaceUnchecked: true
			);
		}

		int timeoutMs = driveKind == DriveKind.Network ? NetworkDriveProbeTimeoutMs : LocalDriveProbeTimeoutMs;
		string? preResolvedRemotePath = null;
		string? preResolvedCustomLabel = null;
		try {
			Task<FileEntry> probeTask = Task.Run(() => {
				if (driveKind == DriveKind.Network) {
					preResolvedRemotePath = TryGetNetworkDriveRemotePath(rootPath);
					preResolvedCustomLabel = !string.IsNullOrEmpty(preResolvedRemotePath)
						? TryReadMountPoints2CustomLabel(preResolvedRemotePath)
						: null;
				}
				return ProbeDriveCore(letter, rootPath, driveKind, preResolvedRemotePath, preResolvedCustomLabel);
			}, cancellationToken);
			return await probeTask.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), cancellationToken).ConfigureAwait(false);
		} catch (TimeoutException) {
			string fallbackTitle = BuildOfflineDriveFallbackTitle(letter, driveKind, preResolvedRemotePath, preResolvedCustomLabel);
			AppLogger.Warn(
				AppLogCategory.FileSystem,
				$"Drive probe timed out for {rootPath} ({driveKind}) after {timeoutMs} ms; marked offline: label=\"{fallbackTitle}\", remote=\"{preResolvedRemotePath ?? "-"}\""
			);
			return new FileEntry(
				Name: fallbackTitle,
				FullPath: rootPath,
				Extension: string.Empty,
				Kind: FileEntryKind.Drive,
				Attributes: FileAttributes.Directory | FileAttributes.Offline,
				SizeBytes: -1,
				ModifiedTime: default,
				CreatedTime: default,
				DriveFreeBytes: -1,
				DriveKind: driveKind,
				DriveFormat: AppStrings.Drive_Offline,
				IsDriveOnline: false
			);
		} catch (Exception ex) {
			string fallbackTitle = BuildOfflineDriveFallbackTitle(letter, driveKind, preResolvedRemotePath, preResolvedCustomLabel);
			AppLogger.Error(AppLogCategory.FileSystem, "ProbeDrive", ex, $"Failed to probe drive {rootPath}");
			return new FileEntry(
				Name: fallbackTitle,
				FullPath: rootPath,
				Extension: string.Empty,
				Kind: FileEntryKind.Drive,
				Attributes: FileAttributes.Directory,
				SizeBytes: -1,
				ModifiedTime: default,
				CreatedTime: default,
				DriveFreeBytes: -1,
				DriveKind: driveKind,
				DriveFormat: string.Empty,
				IsDriveOnline: false
			);
		}
	}

	private static unsafe FileEntry ProbeDriveCore(
		char letter,
		string rootPath,
		DriveKind driveKind,
		string? networkRemotePath,
		string? networkCustomLabel
	) {
		char* volNameBuf = stackalloc char[261];
		char* fsNameBuf = stackalloc char[65];
		volNameBuf[0] = '\0';
		fsNameBuf[0] = '\0';

		bool volOk = Win32FileSystemNative.GetVolumeInformationW(
			rootPath,
			volNameBuf,
			260,
			out uint volumeSerialNumber,
			out _,
			out _,
			fsNameBuf,
			64
		);

		string volumeLabel = volOk ? MemoryMarshal.CreateReadOnlySpanFromNullTerminated(volNameBuf).ToString().Trim() : string.Empty;
		string fsFormat = volOk ? InternCommonFileSystem(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(fsNameBuf)) : string.Empty;
		string volumeSerial = volOk && volumeSerialNumber != 0
			? $"{(volumeSerialNumber >> 16):X4}-{(volumeSerialNumber & 0xFFFF):X4}"
			: string.Empty;

		long totalBytes = -1;
		long freeBytes = -1;
		if (volOk && Win32FileSystemNative.GetDiskFreeSpaceExW(rootPath, out ulong availFree, out ulong total, out _)) {
			totalBytes = total <= long.MaxValue ? (long)total : long.MaxValue;
			freeBytes = availFree <= long.MaxValue ? (long)availFree : long.MaxValue;
		}

		int clusterSizeBytes = 0;
		if (volOk && Win32FileSystemNative.GetDiskFreeSpaceW(rootPath, out uint sectorsPerCluster, out uint bytesPerSector, out _, out _)) {
			ulong cluster = (ulong)sectorsPerCluster * bytesPerSector;
			if (cluster > 0 && cluster <= int.MaxValue) {
				clusterSizeBytes = (int)cluster;
			}
		}

		// 网络映射驱动器的 GetVolumeInformationW 返回的是远端宿主物理磁盘卷标（如 Wolfer），
		// 而 Windows 资源管理器显示的是共享名 + 网络地址（如 McpTestBench (\\192.168.31.44) (Z:)）或 MountPoints2 自定义名称。
		string displayLabel = driveKind == DriveKind.Network
			? FormatNetworkDriveDisplayName(letter, networkRemotePath, networkCustomLabel, volumeLabel)
			: (string.IsNullOrEmpty(volumeLabel)
				? $"{GetDefaultDriveLabel(driveKind)} ({letter}:)"
				: $"{volumeLabel} ({letter}:)");

		if (driveKind == DriveKind.Network) {
			AppLogger.Debug(
				AppLogCategory.FileSystem,
				$"Probed network drive {rootPath} -> label=\"{displayLabel}\", UNC=\"{networkRemotePath ?? "(none)"}\", FS={fsFormat}, Online={volOk}"
			);
		}

		return new FileEntry(
			Name: displayLabel,
			FullPath: rootPath,
			Extension: string.Empty,
			Kind: FileEntryKind.Drive,
			Attributes: FileAttributes.Directory,
			SizeBytes: totalBytes,
			ModifiedTime: default,
			CreatedTime: default,
			DriveFreeBytes: freeBytes,
			DriveKind: driveKind,
			DriveFormat: fsFormat,
			IsDriveOnline: volOk,
			DriveVolumeSerial: volumeSerial,
			DriveClusterSizeBytes: clusterSizeBytes,
			IsDriveSpaceUnchecked: false
		);
	}

	private static string BuildOfflineDriveFallbackTitle(
		char letter,
		DriveKind driveKind,
		string? preResolvedRemotePath,
		string? preResolvedCustomLabel
	) {
		if (driveKind == DriveKind.Network) {
			string? remotePath = preResolvedRemotePath ?? TryReadPersistentNetworkRemotePathFromRegistry(letter);
			string? customLabel = preResolvedCustomLabel ?? (!string.IsNullOrEmpty(remotePath) ? TryReadMountPoints2CustomLabel(remotePath) : null);
			return FormatNetworkDriveDisplayName(letter, remotePath, customLabel, volumeLabelFallback: null);
		}
		return $"{GetDefaultDriveLabel(driveKind)} ({letter}:)";
	}

	/// <summary>
	/// 查询映射网络驱动器对应的远端 UNC / WebDAV 路径（如 Z:\ -&gt; \\192.168.31.44\McpTestBench）。
	/// 优先走 MPR 本地映射表 WNetGetConnectionW（支持在线与离线持久映射），未命中时回退读取 HKCU\Network\{盘符}。
	/// </summary>
	public static unsafe string? TryGetNetworkDriveRemotePath(string? driveOrPath) {
		if (string.IsNullOrWhiteSpace(driveOrPath)) {
			return null;
		}

		string trimmed = driveOrPath.Trim();
		if (trimmed.Length < 2 || !char.IsAsciiLetter(trimmed[0]) || trimmed[1] != ':') {
			return null;
		}

		char upperLetter = char.ToUpperInvariant(trimmed[0]);
		string localName = $"{upperLetter}:";

		const int stackCapacity = 512;
		char* stackBuf = stackalloc char[stackCapacity];
		stackBuf[0] = '\0';
		int length = stackCapacity;

		int rc = Win32FileSystemNative.WNetGetConnectionW(localName, stackBuf, ref length);
		if (rc is Win32FileSystemNative.NoError or Win32FileSystemNative.ErrorConnectionUnavail) {
			string result = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(stackBuf).ToString().Trim();
			if (!string.IsNullOrEmpty(result)) {
				return result;
			}
		} else if (rc == Win32FileSystemNative.ErrorMoreData && length > stackCapacity && length <= 32768) {
			char[] heapBuf = new char[length];
			fixed (char* heapPtr = heapBuf) {
				heapPtr[0] = '\0';
				int retryLen = heapBuf.Length;
				int retryRc = Win32FileSystemNative.WNetGetConnectionW(localName, heapPtr, ref retryLen);
				if (retryRc is Win32FileSystemNative.NoError or Win32FileSystemNative.ErrorConnectionUnavail) {
					string result = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(heapPtr).ToString().Trim();
					if (!string.IsNullOrEmpty(result)) {
						return result;
					}
				}
			}
		}

		return TryReadPersistentNetworkRemotePathFromRegistry(upperLetter);
	}

	/// <summary>
	/// 将映射网络驱动器的远端地址格式化为与 Windows 资源管理器一致的显示名称：
	/// 例如 \\192.168.31.44\McpTestBench + Z -&gt; "McpTestBench (\\192.168.31.44) (Z:)"；
	/// 深层共享 \\server\share\sub + Y -&gt; "sub (\\server\share) (Y:)"。
	/// </summary>
	public static string FormatNetworkDriveDisplayName(
		char letter,
		string? remoteUncPath,
		string? customRegistryLabel = null,
		string? volumeLabelFallback = null
	) {
		char upperLetter = char.ToUpperInvariant(letter);

		if (!string.IsNullOrWhiteSpace(customRegistryLabel)) {
			return $"{customRegistryLabel.Trim()} ({upperLetter}:)";
		}

		if (!string.IsNullOrWhiteSpace(remoteUncPath)) {
			string trimmed = remoteUncPath.Trim().TrimEnd('\\', '/');
			if (trimmed.StartsWith(@"\\", StringComparison.Ordinal)) {
				int lastSlash = trimmed.LastIndexOf('\\');
				if (lastSlash > 2 && lastSlash < trimmed.Length - 1) {
					string parent = trimmed[..lastSlash];
					string leaf = trimmed[(lastSlash + 1)..];
					return $"{leaf} ({parent}) ({upperLetter}:)";
				}
				return $"{trimmed} ({upperLetter}:)";
			}

			int schemeSep = trimmed.IndexOf("://", StringComparison.Ordinal);
			if (schemeSep > 0) {
				int lastSlash = trimmed.LastIndexOf('/');
				if (lastSlash > schemeSep + 2 && lastSlash < trimmed.Length - 1) {
					string parent = trimmed[..lastSlash];
					string leaf = trimmed[(lastSlash + 1)..];
					return $"{leaf} ({parent}) ({upperLetter}:)";
				}
			}

			return $"{trimmed} ({upperLetter}:)";
		}

		if (!string.IsNullOrWhiteSpace(volumeLabelFallback)) {
			return $"{volumeLabelFallback.Trim()} ({upperLetter}:)";
		}

		return $"{GetDefaultDriveLabel(DriveKind.Network)} ({upperLetter}:)";
	}

	private static string? TryReadPersistentNetworkRemotePathFromRegistry(char letter) {
		try {
			char upperLetter = char.ToUpperInvariant(letter);
			using RegistryKey? key = Registry.CurrentUser.OpenSubKey($@"Network\{upperLetter}");
			string? remote = key?.GetValue("RemotePath") as string;
			return string.IsNullOrWhiteSpace(remote) ? null : remote.Trim();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return null;
		}
	}

	private static string? TryReadMountPoints2CustomLabel(string remoteUncPath) {
		try {
			string escaped = remoteUncPath.Trim().TrimEnd('\\').Replace('\\', '#');
			if (string.IsNullOrEmpty(escaped)) {
				return null;
			}
			using RegistryKey? key = Registry.CurrentUser.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\Explorer\MountPoints2\{escaped}");
			string? label = key?.GetValue("_LabelFromReg") as string;
			return string.IsNullOrWhiteSpace(label) ? null : label.Trim();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return null;
		}
	}

	private static unsafe DirectoryLoadResult EnumerateLocalDirectoryCore(
		ExplorerLocation location,
		DirectoryLoadOptions options,
		Stopwatch sw,
		CancellationToken cancellationToken
	) {
		if (cancellationToken.IsCancellationRequested) {
			return new DirectoryLoadResult {
				Location = location,
				Status = DirectoryLoadStatus.Cancelled,
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
			};
		}

		string basePath = location.Path;
		string searchPattern = Win32FileSystemNative.ToExtendedSearchPattern(basePath);

		nint handle = Win32FileSystemNative.FindFirstFileExW(
			searchPattern,
			Win32FileSystemNative.FindexInfoLevels.FindExInfoBasic,
			out Win32FileSystemNative.Win32FindDataW findData,
			Win32FileSystemNative.FindexSearchOps.FindExSearchNameMatch,
			nint.Zero,
			Win32FileSystemNative.FindFirstExLargeFetch
		);

		if (handle == Win32FileSystemNative.InvalidHandleValue) {
			int err = Marshal.GetLastWin32Error();
			// 空磁盘根目录或部分无 "."/".." 条目的虚拟卷在无文件时会返回 ERROR_FILE_NOT_FOUND
			if (err == Win32FileSystemNative.ErrorFileNotFound) {
				string extendedTarget = Win32FileSystemNative.ToExtendedLengthPath(basePath);
				uint dirAttrs = Win32FileSystemNative.GetFileAttributesW(extendedTarget);
				if (dirAttrs != Win32FileSystemNative.InvalidFileAttributes
					&& ((FileAttributes)dirAttrs & FileAttributes.Directory) != 0) {
					long? emptyVolTotal = null;
					long? emptyVolFree = null;
					if (Win32FileSystemNative.GetDiskFreeSpaceExW(extendedTarget, out ulong emptyFree, out ulong emptyTotal, out _)) {
						emptyVolTotal = emptyTotal <= long.MaxValue ? (long)emptyTotal : long.MaxValue;
						emptyVolFree = emptyFree <= long.MaxValue ? (long)emptyFree : long.MaxValue;
					}
					return new DirectoryLoadResult {
						Location = location,
						Status = DirectoryLoadStatus.Success,
						Entries = [],
						VolumeTotalBytes = emptyVolTotal,
						VolumeFreeBytes = emptyVolFree,
						ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
					};
				}
			}

			(DirectoryLoadStatus status, string message) = ClassifyWin32Error(err, basePath);
			AppLogger.Warn(
				AppLogCategory.FileSystem,
				$"Directory enumeration failed: \"{basePath}\" -> Status={status}, Win32Err={err}, Msg=\"{message}\""
			);
			return new DirectoryLoadResult {
				Location = location,
				Status = status,
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
				ErrorMessage = message,
			};
		}

		List<FileEntry> entries = new(128);
		int dirCount = 0;
		int fileCount = 0;
		long totalFileBytes = 0;
		string pathPrefix = basePath.EndsWith('\\') ? basePath : basePath + "\\";

		try {
			int iteration = 0;
			do {
				if ((++iteration & 1023) == 0) {
					if (cancellationToken.IsCancellationRequested) {
						return new DirectoryLoadResult {
							Location = location,
							Status = DirectoryLoadStatus.Cancelled,
							ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
						};
					}
				}

				if (IsDotOrDotDot(&findData)) {
					continue;
				}

				FileAttributes attrs = (FileAttributes)findData.FileAttributes;
				if (!ShouldIncludeAttributes(attrs, options.IncludeHidden, options.IncludeProtectedSystem)) {
					continue;
				}

				ReadOnlySpan<char> nameSpan = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(findData.FileName);
				if (nameSpan.IsEmpty) {
					continue;
				}

				string name = new(nameSpan);
				string fullPath = string.Concat(pathPrefix, name);
				bool isDir = (attrs & FileAttributes.Directory) != 0;

				DateTime modified = findData.LastWriteTime.ToLocalDateTimeSafe();
				DateTime created = findData.CreationTime.ToLocalDateTimeSafe();

				if (isDir) {
					dirCount++;
					entries.Add(new FileEntry(
						Name: name,
						FullPath: fullPath,
						Extension: string.Empty,
						Kind: FileEntryKind.Directory,
						Attributes: attrs,
						SizeBytes: -1,
						ModifiedTime: modified,
						CreatedTime: created
					));
				} else {
					long fileSize = findData.FileSize;
					fileCount++;
					totalFileBytes += fileSize;
					entries.Add(new FileEntry(
						Name: name,
						FullPath: fullPath,
						Extension: FileEntry.ExtractNormalizedExtension(name),
						Kind: FileEntryKind.File,
						Attributes: attrs,
						SizeBytes: fileSize,
						ModifiedTime: modified,
						CreatedTime: created
					));
				}
			} while (Win32FileSystemNative.FindNextFileW(handle, out findData));
		} finally {
			_ = Win32FileSystemNative.FindClose(handle);
		}

		if (cancellationToken.IsCancellationRequested) {
			return new DirectoryLoadResult {
				Location = location,
				Status = DirectoryLoadStatus.Cancelled,
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
			};
		}

		FileEntry[] resultArray = entries.ToArray();
		Array.Sort(resultArray, new FileEntryComparer(options.Sort));

		long? volTotal = null;
		long? volFree = null;
		string extendedDir = Win32FileSystemNative.ToExtendedLengthPath(basePath);
		if (Win32FileSystemNative.GetDiskFreeSpaceExW(extendedDir, out ulong availFree, out ulong total, out _)) {
			volTotal = total <= long.MaxValue ? (long)total : long.MaxValue;
			volFree = availFree <= long.MaxValue ? (long)availFree : long.MaxValue;
		}

		double elapsedMs = sw.Elapsed.TotalMilliseconds;
		if (elapsedMs >= 200.0) {
			AppLogger.Debug(
				AppLogCategory.FileSystem,
				$"Slow directory enumeration completed: \"{basePath}\" -> {resultArray.Length} items ({dirCount} dirs, {fileCount} files), elapsed={elapsedMs:F1} ms"
			);
		} else {
			AppLogger.Trace(
				AppLogCategory.FileSystem,
				$"Directory enumeration completed: \"{basePath}\" -> {resultArray.Length} items ({dirCount} dirs, {fileCount} files), elapsed={elapsedMs:F2} ms"
			);
		}

		return new DirectoryLoadResult {
			Location = location,
			Status = DirectoryLoadStatus.Success,
			Entries = resultArray,
			DirectoryCount = dirCount,
			FileCount = fileCount,
			TotalFileBytes = totalFileBytes,
			VolumeTotalBytes = volTotal,
			VolumeFreeBytes = volFree,
			ElapsedMilliseconds = elapsedMs,
		};
	}

	private static unsafe IReadOnlyList<FileEntry> EnumerateChildDirectoriesCore(
		string basePath,
		bool includeHidden,
		bool includeProtectedSystem,
		CancellationToken cancellationToken
	) {
		if (cancellationToken.IsCancellationRequested) {
			return [];
		}

		string searchPattern = Win32FileSystemNative.ToExtendedSearchPattern(basePath);

		nint handle = Win32FileSystemNative.FindFirstFileExW(
			searchPattern,
			Win32FileSystemNative.FindexInfoLevels.FindExInfoBasic,
			out Win32FileSystemNative.Win32FindDataW findData,
			Win32FileSystemNative.FindexSearchOps.FindExSearchLimitToDirectories,
			nint.Zero,
			Win32FileSystemNative.FindFirstExLargeFetch
		);

		if (handle == Win32FileSystemNative.InvalidHandleValue) {
			return [];
		}

		List<FileEntry> folders = new(32);
		string pathPrefix = basePath.EndsWith('\\') ? basePath : basePath + "\\";

		try {
			int iteration = 0;
			do {
				if ((++iteration & 1023) == 0) {
					if (cancellationToken.IsCancellationRequested) {
						return [];
					}
				}

				FileAttributes attrs = (FileAttributes)findData.FileAttributes;
				if ((attrs & FileAttributes.Directory) == 0) {
					continue;
				}

				if (IsDotOrDotDot(&findData)) {
					continue;
				}

				if (!ShouldIncludeAttributes(attrs, includeHidden, includeProtectedSystem)) {
					continue;
				}

				ReadOnlySpan<char> nameSpan = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(findData.FileName);
				if (nameSpan.IsEmpty) {
					continue;
				}

				string name = new(nameSpan);
				folders.Add(new FileEntry(
					Name: name,
					FullPath: string.Concat(pathPrefix, name),
					Extension: string.Empty,
					Kind: FileEntryKind.Directory,
					Attributes: attrs,
					SizeBytes: -1,
					ModifiedTime: findData.LastWriteTime.ToLocalDateTimeSafe(),
					CreatedTime: findData.CreationTime.ToLocalDateTimeSafe()
				));
			} while (Win32FileSystemNative.FindNextFileW(handle, out findData));
		} finally {
			_ = Win32FileSystemNative.FindClose(handle);
		}

		FileEntry[] sorted = folders.ToArray();
		Array.Sort(sorted, new FileEntryComparer(FileSortOptions.Default));
		return sorted;
	}

	private static unsafe bool IsDotOrDotDot(Win32FileSystemNative.Win32FindDataW* data) {
		char c0 = data->FileName[0];
		if (c0 != '.') {
			return false;
		}
		char c1 = data->FileName[1];
		if (c1 == '\0') {
			return true;
		}
		return c1 == '.' && data->FileName[2] == '\0';
	}

	public static bool ShouldIncludeAttributes(FileAttributes attrs, bool includeHidden, bool includeProtectedSystem) {
		bool isHidden = (attrs & FileAttributes.Hidden) != 0;
		bool isSystem = (attrs & FileAttributes.System) != 0;

		if (isHidden && isSystem) {
			return includeProtectedSystem;
		}

		if (isHidden) {
			return includeHidden;
		}

		return true;
	}

	private static DriveKind MapDriveKind(uint rawType) => rawType switch {
		Win32FileSystemNative.DriveFixed => DriveKind.Fixed,
		Win32FileSystemNative.DriveRemovable => DriveKind.Removable,
		Win32FileSystemNative.DriveRemote => DriveKind.Network,
		Win32FileSystemNative.DriveCdRom => DriveKind.CdRom,
		Win32FileSystemNative.DriveRamDisk => DriveKind.Ram,
		_ => DriveKind.Unknown,
	};

	private static string GetDefaultDriveLabel(DriveKind kind) => kind switch {
		DriveKind.Fixed => AppStrings.Drive_LocalDisk,
		DriveKind.Removable => AppStrings.Drive_RemovableDisk,
		DriveKind.Network => AppStrings.Drive_NetworkDrive,
		DriveKind.CdRom => AppStrings.Drive_CdRom,
		DriveKind.Ram => AppStrings.Drive_RamDisk,
		_ => AppStrings.Drive_DiskFallback,
	};

	private static string InternCommonFileSystem(ReadOnlySpan<char> fsSpan) {
		if (fsSpan.IsEmpty) {
			return string.Empty;
		}
		if (fsSpan.Equals("NTFS", StringComparison.OrdinalIgnoreCase)) {
			return "NTFS";
		}
		if (fsSpan.Equals("exFAT", StringComparison.OrdinalIgnoreCase)) {
			return "exFAT";
		}
		if (fsSpan.Equals("FAT32", StringComparison.OrdinalIgnoreCase)) {
			return "FAT32";
		}
		if (fsSpan.Equals("ReFS", StringComparison.OrdinalIgnoreCase)) {
			return "ReFS";
		}
		return fsSpan.ToString();
	}

	private static (DirectoryLoadStatus Status, string Message) ClassifyWin32Error(int win32Error, string path) => win32Error switch {
		Win32FileSystemNative.ErrorAccessDenied or Win32FileSystemNative.ErrorLogonFailure =>
			(DirectoryLoadStatus.AccessDenied, LocalizationManager.Format(nameof(AppStrings.LocalFs_AccessDeniedFormat), "Access denied: {0}", path)),
		Win32FileSystemNative.ErrorFileNotFound
			or Win32FileSystemNative.ErrorPathNotFound
			or Win32FileSystemNative.ErrorInvalidName
			or Win32FileSystemNative.ErrorDirectory
			or Win32FileSystemNative.ErrorBadNetPath
			or Win32FileSystemNative.ErrorBadNetName =>
			(DirectoryLoadStatus.NotFound, LocalizationManager.Format(nameof(AppStrings.LocalFs_NotFoundFormat), "Path not found: {0}", path)),
		Win32FileSystemNative.ErrorNotReady =>
			(DirectoryLoadStatus.Error, LocalizationManager.Format(nameof(AppStrings.LocalFs_DeviceNotReadyFormat), "Device not ready: {0}", path)),
		_ => (DirectoryLoadStatus.Error, LocalizationManager.Format(nameof(AppStrings.LocalFs_OpenErrorFormat), "Unable to open directory (Win32 error {0}): {1}", win32Error, path)),
	};
}
