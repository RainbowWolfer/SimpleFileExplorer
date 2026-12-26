using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.Services;

public interface IFileNameColorFilterService {
	event Action? StructureCacheUpdated;

	FileNameVisualStyle ResolveStyle(in FileEntry entry, AppSettingsModel settings, DateTime nowLocal);

	bool TryGetCachedFolderState(string folderPath, out FolderStructureState state);

	Task ProbeDirectoryChildFoldersAsync(
		IReadOnlyList<FileEntry> entries,
		CancellationToken cancellationToken = default
	);

	void InvalidateAffectedPathsAndAncestors(IEnumerable<string> modifiedPaths);

	void ClearCache();
}

/// <summary>
/// 规则驱动的文件名语义着色与后台微秒级子目录空态探测服务：
/// 1. 复刻 XYplorer <c>ColorFilterNameOnly=1</c> 克制着色体系（90% 普通项目保持主文本色，关键特殊项一眼跳出）；
/// 2. 对本地目录子文件夹采用零字符串分配的 <c>FindFirstFileExW</c> 短路窥探：遇到首个子目录立即判定 <see cref="FolderStructureState.HasSubfolders"/> 并关闭句柄，单目录耗时约 15~30 微秒。
/// </summary>
public sealed class FileNameColorFilterService : IFileNameColorFilterService {
	private const int MaxCachedFolderEntries = 10000;
	private const int MaxFileScanBeforeLeafConfirm = 2048;

	private static readonly FrozenDictionary<string, FileNameColorKind> ExtensionColorMap = BuildExtensionColorMap();

	public static FileNameColorFilterService Instance { get; } = new();

	private readonly ConcurrentDictionary<string, FolderStructureState> folderStateCache = new(StringComparer.OrdinalIgnoreCase);

	public event Action? StructureCacheUpdated;

	private FileNameColorFilterService() {
	}

	public FileNameVisualStyle ResolveStyle(in FileEntry entry, AppSettingsModel settings, DateTime nowLocal) {
		if (entry.IsOverlongPath) {
			return new FileNameVisualStyle(FileNameColorKind.OverlongPath, IsBold: true);
		}

		if (settings is null || !settings.EnableColorFilters || entry.Kind == FileEntryKind.Drive) {
			return FileNameVisualStyle.Default;
		}

		FileAttributes attrs = entry.Attributes;

		// 1. 特殊文件系统属性（Junction/符号链接、加密、系统属性）
		if (settings.HighlightSpecialAttributes) {
			if ((attrs & FileAttributes.ReparsePoint) != 0) {
				return new FileNameVisualStyle(FileNameColorKind.ReparsePoint, IsBold: false);
			}
			if ((attrs & FileAttributes.Encrypted) != 0) {
				return new FileNameVisualStyle(FileNameColorKind.EncryptedItem, IsBold: false);
			}
			if ((attrs & FileAttributes.System) != 0) {
				return new FileNameVisualStyle(FileNameColorKind.SystemItem, IsBold: false);
			}
		}

		// 2. 近期修改时间阶梯（30 分钟内 / 今日修改）
		if (settings.HighlightRecentModified && entry.ModifiedTime.Year > 1980) {
			TimeSpan age = nowLocal - entry.ModifiedTime;
			if (age >= TimeSpan.FromMinutes(-5) && age <= TimeSpan.FromMinutes(30)) {
				return new FileNameVisualStyle(FileNameColorKind.ModifiedLast30Minutes, IsBold: true);
			}
			if (entry.ModifiedTime.Date == nowLocal.Date) {
				return new FileNameVisualStyle(FileNameColorKind.ModifiedToday, IsBold: false);
			}
		}

		// 3. 文件夹结构态着色（空文件夹：灰粗体；无子文件夹的叶目录：钴蓝色）
		if (entry.Kind == FileEntryKind.Directory) {
			if (!settings.HighlightFolderStructure) {
				return FileNameVisualStyle.Default;
			}

			FolderStructureState folderState = ResolveKnownFolderState(entry.FullPath);
			return folderState switch {
				FolderStructureState.Empty => new FileNameVisualStyle(FileNameColorKind.EmptyFolder, IsBold: true),
				FolderStructureState.LeafWithFiles => new FileNameVisualStyle(FileNameColorKind.LeafFolderNoSubdirs, IsBold: false),
				_ => FileNameVisualStyle.Default,
			};
		}

		// 4. 0 字节空文件
		if (settings.HighlightSpecialAttributes && entry.SizeBytes == 0) {
			return new FileNameVisualStyle(FileNameColorKind.EmptyZeroByteFile, IsBold: false);
		}

		// 5. 文件扩展名语义分组
		if (settings.HighlightByExtension
			&& !string.IsNullOrEmpty(entry.Extension)
			&& ExtensionColorMap.TryGetValue(entry.Extension, out FileNameColorKind extColor)) {
			return new FileNameVisualStyle(extColor, IsBold: false);
		}

		return FileNameVisualStyle.Default;
	}

	public bool TryGetCachedFolderState(string folderPath, out FolderStructureState state) {
		if (string.IsNullOrWhiteSpace(folderPath)) {
			state = FolderStructureState.Unknown;
			return false;
		}
		if (folderStateCache.TryGetValue(folderPath, out state)) {
			return true;
		}
		string normalized = ExplorerLocation.NormalizeLocalPath(folderPath);
		return folderStateCache.TryGetValue(normalized, out state);
	}

	private FolderStructureState ResolveKnownFolderState(string folderPath) {
		if (string.IsNullOrWhiteSpace(folderPath)) {
			return FolderStructureState.Unknown;
		}

		// 若该文件夹已完成 Shift+F5 完整大小统计，直接 O(1) 精确推导其子结构态
		if (FolderSizeService.Instance.TryGetCachedMetrics(folderPath, out FolderSizeMetrics metrics)
			&& !metrics.IsPartialInProgress) {
			if (metrics.SubdirectoryCount > 0) {
				return FolderStructureState.HasSubfolders;
			}
			return metrics.FileCount > 0 ? FolderStructureState.LeafWithFiles : FolderStructureState.Empty;
		}

		if (folderStateCache.TryGetValue(folderPath, out FolderStructureState cached)) {
			return cached;
		}

		return FolderStructureState.Unknown;
	}

	public async Task ProbeDirectoryChildFoldersAsync(
		IReadOnlyList<FileEntry> entries,
		CancellationToken cancellationToken = default
	) {
		if (entries is null || entries.Count == 0) {
			return;
		}

		List<string> pendingFolders = [];
		for (int i = 0; i < entries.Count; i++) {
			FileEntry entry = entries[i];
			if (entry.Kind != FileEntryKind.Directory || string.IsNullOrWhiteSpace(entry.FullPath)) {
				continue;
			}
			if (entry.FullPath.StartsWith(@"\\", StringComparison.Ordinal)) {
				continue;
			}
			if (folderStateCache.ContainsKey(entry.FullPath)) {
				continue;
			}
			if (FolderSizeService.Instance.TryGetCachedMetrics(entry.FullPath, out FolderSizeMetrics m) && !m.IsPartialInProgress) {
				continue;
			}
			pendingFolders.Add(entry.FullPath);
		}

		if (pendingFolders.Count == 0) {
			return;
		}

		if (folderStateCache.Count > MaxCachedFolderEntries) {
			folderStateCache.Clear();
		}

		int updatedCount = 0;
		long lastNotifyTick = Environment.TickCount64;

		ParallelOptions parallelOptions = new() {
			MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 4),
			CancellationToken = cancellationToken,
		};

		try {
			await Parallel.ForEachAsync(pendingFolders, parallelOptions, (folderPath, token) => {
				token.ThrowIfCancellationRequested();
				FolderStructureState probed = ProbeSingleFolderStructure(folderPath);
				if (probed != FolderStructureState.Unknown) {
					folderStateCache[ExplorerLocation.NormalizeLocalPath(folderPath)] = probed;
					int cur = Interlocked.Increment(ref updatedCount);
					if ((cur & 31) == 0) {
						long now = Environment.TickCount64;
						long prev = Interlocked.Read(ref lastNotifyTick);
						if (now - prev >= 120 && Interlocked.CompareExchange(ref lastNotifyTick, now, prev) == prev) {
							StructureCacheUpdated?.Invoke();
						}
					}
				}
				return ValueTask.CompletedTask;
			}).ConfigureAwait(false);
		} catch (OperationCanceledException) {
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		if (updatedCount > 0) {
			StructureCacheUpdated?.Invoke();
		}
	}

	internal static unsafe FolderStructureState ProbeSingleFolderStructure(string folderPath) {
		if (string.IsNullOrWhiteSpace(folderPath)) {
			return FolderStructureState.Unknown;
		}

		string searchPattern = Win32FileSystemNative.ToExtendedSearchPattern(folderPath);
		nint handle = Win32FileSystemNative.FindFirstFileExW(
			searchPattern,
			Win32FileSystemNative.FindexInfoLevels.FindExInfoBasic,
			out Win32FileSystemNative.Win32FindDataW findData,
			Win32FileSystemNative.FindexSearchOps.FindExSearchNameMatch,
			0,
			Win32FileSystemNative.FindFirstExLargeFetch
		);

		if (handle == Win32FileSystemNative.InvalidHandleValue) {
			return FolderStructureState.Unknown;
		}

		bool sawAnyFile = false;
		int inspectedFiles = 0;

		try {
			do {
				char c0 = findData.FileName[0];
				if (c0 == '.') {
					char c1 = findData.FileName[1];
					if (c1 == '\0' || (c1 == '.' && findData.FileName[2] == '\0')) {
						continue;
					}
				}

				FileAttributes attrs = (FileAttributes)findData.FileAttributes;
				if ((attrs & FileAttributes.Directory) != 0) {
					// 发现任意一个子目录即可立即短路结束
					return FolderStructureState.HasSubfolders;
				}

				sawAnyFile = true;
				if (++inspectedFiles >= MaxFileScanBeforeLeafConfirm) {
					return FolderStructureState.LeafWithFiles;
				}
			} while (Win32FileSystemNative.FindNextFileW(handle, out findData));
		} finally {
			_ = Win32FileSystemNative.FindClose(handle);
		}

		return sawAnyFile ? FolderStructureState.LeafWithFiles : FolderStructureState.Empty;
	}

	public void InvalidateAffectedPathsAndAncestors(IEnumerable<string> modifiedPaths) {
		if (modifiedPaths is null || folderStateCache.IsEmpty) {
			return;
		}

		bool removedAny = false;
		foreach (string raw in modifiedPaths) {
			if (string.IsNullOrWhiteSpace(raw)) {
				continue;
			}
			string? walk = ExplorerLocation.NormalizeLocalPath(raw);
			while (!string.IsNullOrEmpty(walk)) {
				if (folderStateCache.TryRemove(walk, out _)) {
					removedAny = true;
				}
				string? nextParent = Path.GetDirectoryName(walk);
				if (string.IsNullOrEmpty(nextParent) || string.Equals(nextParent, walk, StringComparison.OrdinalIgnoreCase)) {
					break;
				}
				walk = nextParent;
			}
		}

		if (removedAny) {
			StructureCacheUpdated?.Invoke();
		}
	}

	public void ClearCache() {
		folderStateCache.Clear();
		StructureCacheUpdated?.Invoke();
	}

	private static FrozenDictionary<string, FileNameColorKind> BuildExtensionColorMap() {
		Dictionary<string, FileNameColorKind> map = new(StringComparer.OrdinalIgnoreCase);

		static void Register(Dictionary<string, FileNameColorKind> target, FileNameColorKind kind, ReadOnlySpan<string> extensions) {
			foreach (string ext in extensions) {
				target[ext] = kind;
			}
		}

		// 对齐用户 XYplorer.ini 扩展名着色习惯，克制高辨识度
		Register(map, FileNameColorKind.ExecutableOrScript, [".exe", ".bat", ".cmd", ".ps1", ".msi", ".com", ".vbs"]);
		Register(map, FileNameColorKind.LibraryBinary, [".dll", ".ocx", ".sys"]);
		Register(map, FileNameColorKind.ArchivePackage, [".zip", ".rar", ".7z", ".tar", ".gz", ".bz2", ".xz", ".nupkg", ".iso"]);
		Register(map, FileNameColorKind.ImageAsset, [".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".ico", ".pdn", ".psd", ".tif", ".tiff"]);
		Register(map, FileNameColorKind.AudioVideo, [".mp3", ".wav", ".flac", ".ogg", ".m4a", ".aac", ".mp4", ".mkv", ".webm", ".avi", ".mov"]);
		Register(map, FileNameColorKind.TextOrConfig, [".txt", ".ini", ".log", ".cfg", ".conf"]);
		Register(map, FileNameColorKind.WebMarkup, [".htm", ".html", ".php"]);

		return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
	}
}
