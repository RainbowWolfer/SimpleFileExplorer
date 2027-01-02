using RW.Icons;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SimpleFileExplorer.Framework.Services;

public enum FileIconTintKind : byte {
	Default = 0,
	Folder = 1,
	Drive = 2,
	Code = 3,
	Config = 4,
	Data = 5,
	Document = 6,
	Archive = 7,
	Media = 8,
	Executable = 9,
	Warning = 10,
}

public readonly record struct FileIconVisual(
	IconNameEnum FallbackIcon,
	FileIconTintKind TintKind,
	ImageSource? NativeIcon,
	bool NeedsAsyncNativeIcon,
	Brush? CustomFallbackBrush = null
);

public readonly record struct ExternalIconFramePreview(int Index, ImageSource Icon);

public interface IIconCacheService {
	FileIconVisual ResolveVisual(in FileEntry entry, bool autoQueueNativeIcon = true);

	FileIconVisual ResolveDirectoryVisual(
		string fullPath,
		string displayName,
		FileAttributes attributes,
		IconNameEnum fallbackIcon = IconNameEnum.Folder_Regular,
		FileIconTintKind fallbackTint = FileIconTintKind.Folder,
		bool autoQueueNativeIcon = true,
		bool forceNativeShellProbe = false
	);

	FileIconVisual ResolveLocationVisual(ExplorerLocation location, bool autoQueueNativeIcon = true);

	string GetTypeDescription(in FileEntry entry);

	void QueueNativeIconLoad(string fullPath);

	bool TryGetCachedNativeIcon(string fullPath, out ImageSource? icon);

	void ClearNativeIconCache();

	void ReloadFromSettings();

	Task QuiescePathsAsync(IReadOnlyList<string> normalizedTargets, int timeoutMilliseconds = 600);

	event Action<IReadOnlyList<string>>? NativeIconsLoaded;
}

/// <summary>
/// 系统图标优先 + 自定义图标规则 + RW.Icons 分层异步图标缓存服务：
/// 1. 优先级：启用的自定义图标规则（内置 RW.Icons 或外部 .ico/.png/.exe/.dll）> 全局图标模式（默认系统原生优先）> RW.Icons 语义兜底；
/// 2. 零卡顿按需提取：普通黄夹与常见文件扩展名通过 SHGFI_USEFILEATTRIBUTES 按类型缓存一次、零磁盘锁；
///    带 ReadOnly/System 属性的自定义/系统特殊目录（desktop.ini）、驱动器与 .exe/.lnk/.ico/.msi/.url 走后台 STA 异步通道提取真实高清 Shell 图标 + 有界 LRU 缓存；
/// 3. 类型描述优先命中内存静态字典，未知后缀通过 SHGFI_USEFILEATTRIBUTES 查询注册表关联名并缓存。
/// </summary>
public sealed class FileIconService : IIconCacheService {
	private const int MaxNativeIconCacheSize = 2048;
	private const uint FileAttributeNormal = 0x00000080;
	private const uint FileAttributeDirectory = 0x00000010;
	private const uint ShgfiIcon = 0x000000100;
	private const uint ShgfiSmallIcon = 0x000000001;
	private const uint ShgfiLargeIcon = 0x000000000;
	private const uint ShgfiTypeName = 0x000000400;
	private const uint ShgfiUseFileAttributes = 0x000000010;

	private const string GenericFolderCacheKey = "__sfe_shell_generic_folder__";
	private const string GenericFileCacheKey = "__sfe_shell_generic_file__";
	private const string ExtensionCacheKeyPrefix = "__sfe_shell_ext__:";
	private const string ExternalFileCacheKeyPrefix = "__sfe_ext_icon__:";

	private enum IconExtractionKind : byte {
		PathShellIcon = 0,
		GenericFolderShellIcon = 1,
		GenericFileShellIcon = 2,
		ExtensionShellIcon = 3,
		ExternalCustomFileIcon = 4,
	}

	private readonly record struct IconWorkRequest(
		IconExtractionKind Kind,
		string CacheKey,
		string PayloadPath,
		int IconIndex = 0
	);

	public static FileIconService Instance { get; } = new();

	private readonly record struct ExtensionProfile(
		IconNameEnum Icon,
		FileIconTintKind Tint,
		string TypeDescription,
		bool ExtractPerFileNativeIcon = false
	);

	private static readonly FrozenDictionary<string, ExtensionProfile> KnownExtensions = BuildExtensionTable();

	private static readonly FrozenSet<string> ImageFileExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".tif", ".tiff",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private static readonly FrozenSet<string> BinaryIconContainerExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".exe", ".dll", ".icl", ".ocx", ".cpl", ".scr",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private readonly ConcurrentDictionary<string, string> shellTypeNameCache = new(StringComparer.OrdinalIgnoreCase);
	private readonly ConcurrentDictionary<string, byte> pendingCacheKeys = new(StringComparer.OrdinalIgnoreCase);
	private readonly Channel<IconWorkRequest> extractionChannel;
	private string? activeWorkerPath;

	private volatile FileIconStyleMode activeIconStyleMode = FileIconStyleMode.SystemNative;
	private volatile bool customIconRulesEnabled;
	private volatile CompiledCustomIconRuleEngine compiledCustomIconEngine = CompiledCustomIconRuleEngine.Empty;

	private readonly object lruSync = new();
	private readonly Dictionary<string, LinkedListNode<(string Key, ImageSource? Icon)>> lruMap =
		new(MaxNativeIconCacheSize, StringComparer.OrdinalIgnoreCase);
	private readonly LinkedList<(string Key, ImageSource? Icon)> lruOrder = new();

	public event Action<IReadOnlyList<string>>? NativeIconsLoaded;

	private FileIconService() {
		ReloadFromSettings();

		extractionChannel = Channel.CreateBounded<IconWorkRequest>(new BoundedChannelOptions(4096) {
			SingleReader = false,
			SingleWriter = false,
			FullMode = BoundedChannelFullMode.DropOldest,
		});

		Thread worker = new(RunStaIconWorkerLoop) {
			Name = "SFE-ShellIcon-STA",
			IsBackground = true,
		};
		worker.SetApartmentState(ApartmentState.STA);
		worker.Start();
	}

	public void ReloadFromSettings() {
		AppSettingsModel model = AppSettingsService.Instance.Model;
		activeIconStyleMode = Enum.IsDefined(model.IconStyleMode)
			? model.IconStyleMode
			: FileIconStyleMode.SystemNative;
		customIconRulesEnabled = model.EnableCustomIconRules;
		compiledCustomIconEngine = model.EnableCustomIconRules
			? CompiledCustomIconRuleEngine.Compile(model.CustomIconRules)
			: CompiledCustomIconRuleEngine.Empty;
	}

	public FileIconVisual ResolveVisual(in FileEntry entry, bool autoQueueNativeIcon = true) {
		FileIconStyleMode mode = activeIconStyleMode;

		if (entry.Kind == FileEntryKind.Drive) {
			IconNameEnum driveIcon = entry.DriveKind switch {
				DriveKind.Network => IconNameEnum.FolderGlobe_Regular,
				DriveKind.Removable => IconNameEnum.UsbStick_Regular,
				DriveKind.PortableDevice => IconNameEnum.Phone_Regular,
				_ => IconNameEnum.HardDrive_Regular,
			};
			FileIconTintKind driveTint = entry.IsDriveOnline ? FileIconTintKind.Drive : FileIconTintKind.Warning;
			if (entry.DriveKind != DriveKind.PortableDevice
				&& mode == FileIconStyleMode.SystemNative
				&& entry.IsDriveOnline
				&& !string.IsNullOrWhiteSpace(entry.FullPath)
				&& !ExplorerLocation.TryParseMtpVirtualPath(entry.FullPath, out _, out _)) {
				return ResolveShellPathOrQueue(entry.FullPath, driveIcon, driveTint, autoQueueNativeIcon);
			}
			return new FileIconVisual(driveIcon, driveTint, null, NeedsAsyncNativeIcon: false);
		}

		bool isDir = entry.Kind == FileEntryKind.Directory;
		IconNameEnum fallbackIcon;
		FileIconTintKind fallbackTint;
		ExtensionProfile? knownExtProfile = null;

		if (isDir) {
			fallbackIcon = entry.IsReparsePoint ? IconNameEnum.FolderLink_Regular : IconNameEnum.Folder_Regular;
			fallbackTint = FileIconTintKind.Folder;
		} else if (!string.IsNullOrEmpty(entry.Extension) && KnownExtensions.TryGetValue(entry.Extension, out ExtensionProfile prof)) {
			knownExtProfile = prof;
			fallbackIcon = prof.Icon;
			fallbackTint = prof.Tint;
		} else {
			fallbackIcon = IconNameEnum.Document_Regular;
			fallbackTint = FileIconTintKind.Default;
		}

		// 1. 最高优先级：用户启用的自定义图标规则
		if (TryResolveCustomRuleVisual(entry.Name.AsSpan(), entry.FullPath.AsSpan(), isDir, fallbackIcon, fallbackTint, autoQueueNativeIcon, out FileIconVisual customVisual)) {
			return customVisual;
		}

		// 2. 纯极简矢量模式：直接返回 RW.Icons 语义图标
		if (mode == FileIconStyleMode.MinimalVector) {
			return new FileIconVisual(fallbackIcon, fallbackTint, null, NeedsAsyncNativeIcon: false);
		}

		bool isArchiveVirtual = ExplorerLocation.TryParseArchiveVirtualPath(entry.FullPath, out _, out _)
			|| ExplorerLocation.TryParseMtpVirtualPath(entry.FullPath, out _, out _);

		// 3. 文件夹图标策略
		if (isDir) {
			bool mayHaveCustomDesktopIni = !isArchiveVirtual
				&& !string.IsNullOrWhiteSpace(entry.FullPath)
				&& ((entry.Attributes & (FileAttributes.ReadOnly | FileAttributes.System)) != 0 || entry.IsReparsePoint);

			if (mayHaveCustomDesktopIni) {
				return ResolveShellPathOrQueue(entry.FullPath, fallbackIcon, fallbackTint, autoQueueNativeIcon);
			}

			if (mode == FileIconStyleMode.SystemNative) {
				return ResolveGenericFolderOrQueue(fallbackIcon, fallbackTint, autoQueueNativeIcon);
			}

			return new FileIconVisual(fallbackIcon, fallbackTint, null, NeedsAsyncNativeIcon: false);
		}

		// 4. 文件图标策略
		bool needsPerFileNative = !isArchiveVirtual
			&& !string.IsNullOrWhiteSpace(entry.FullPath)
			&& knownExtProfile is { ExtractPerFileNativeIcon: true };

		if (needsPerFileNative) {
			return ResolveShellPathOrQueue(entry.FullPath, fallbackIcon, fallbackTint, autoQueueNativeIcon);
		}

		if (mode == FileIconStyleMode.SystemNative) {
			if (!string.IsNullOrEmpty(entry.Extension)) {
				return ResolveExtensionShellIconOrQueue(entry.Extension, fallbackIcon, fallbackTint, autoQueueNativeIcon);
			}
			return ResolveGenericFileOrQueue(fallbackIcon, fallbackTint, autoQueueNativeIcon);
		}

		return new FileIconVisual(fallbackIcon, fallbackTint, null, NeedsAsyncNativeIcon: false);
	}

	public FileIconVisual ResolveDirectoryVisual(
		string fullPath,
		string displayName,
		FileAttributes attributes,
		IconNameEnum fallbackIcon = IconNameEnum.Folder_Regular,
		FileIconTintKind fallbackTint = FileIconTintKind.Folder,
		bool autoQueueNativeIcon = true,
		bool forceNativeShellProbe = false
	) {
		string cleanName = string.IsNullOrEmpty(displayName) ? Path.GetFileName(fullPath.TrimEnd('\\')) : displayName;
		if (TryResolveCustomRuleVisual(cleanName.AsSpan(), fullPath.AsSpan(), isDirectory: true, fallbackIcon, fallbackTint, autoQueueNativeIcon, out FileIconVisual customVisual)) {
			return customVisual;
		}

		FileIconStyleMode mode = activeIconStyleMode;
		if (mode == FileIconStyleMode.MinimalVector) {
			return new FileIconVisual(fallbackIcon, fallbackTint, null, NeedsAsyncNativeIcon: false);
		}

		bool isArchiveVirtual = ExplorerLocation.TryParseArchiveVirtualPath(fullPath, out _, out _);
		bool mayHaveCustomIcon = !isArchiveVirtual
			&& !string.IsNullOrWhiteSpace(fullPath)
			&& (forceNativeShellProbe || (attributes & (FileAttributes.ReadOnly | FileAttributes.System | FileAttributes.ReparsePoint)) != 0);

		if (mayHaveCustomIcon) {
			return ResolveShellPathOrQueue(fullPath, fallbackIcon, fallbackTint, autoQueueNativeIcon);
		}

		if (mode == FileIconStyleMode.SystemNative) {
			return ResolveGenericFolderOrQueue(fallbackIcon, fallbackTint, autoQueueNativeIcon);
		}

		return new FileIconVisual(fallbackIcon, fallbackTint, null, NeedsAsyncNativeIcon: false);
	}

	public FileIconVisual ResolveLocationVisual(ExplorerLocation location, bool autoQueueNativeIcon = true) {
		if (location.IsGitLocation) {
			return new FileIconVisual(IconNameEnum.Branch_Regular, FileIconTintKind.Code, null, NeedsAsyncNativeIcon: false);
		}
		if (location.IsPluginLocation) {
			return new FileIconVisual(IconNameEnum.AppsAddIn_Regular, FileIconTintKind.Code, null, NeedsAsyncNativeIcon: false);
		}
		if (location.IsArchiveLocation) {
			string archFile = location.Path;
			string archName = Path.GetFileName(archFile);
			if (TryResolveCustomRuleVisual(archName.AsSpan(), archFile.AsSpan(), isDirectory: false, IconNameEnum.FolderZip_Regular, FileIconTintKind.Archive, autoQueueNativeIcon, out FileIconVisual customArch)) {
				return customArch;
			}
			if (activeIconStyleMode == FileIconStyleMode.SystemNative) {
				string ext = Path.GetExtension(archName);
				if (!string.IsNullOrEmpty(ext)) {
					return ResolveExtensionShellIconOrQueue(ext, IconNameEnum.FolderZip_Regular, FileIconTintKind.Archive, autoQueueNativeIcon);
				}
			}
			return new FileIconVisual(IconNameEnum.FolderZip_Regular, FileIconTintKind.Archive, null, NeedsAsyncNativeIcon: false);
		}

		if (location.Kind == LocationKind.LocalPath && !string.IsNullOrWhiteSpace(location.Path)) {
			if (location.IsDriveRoot) {
				IconNameEnum fallbackDrive = location.Path.StartsWith(@"\\", StringComparison.Ordinal)
					? IconNameEnum.FolderGlobe_Regular
					: IconNameEnum.HardDrive_Regular;
				if (activeIconStyleMode == FileIconStyleMode.SystemNative) {
					return ResolveShellPathOrQueue(location.Path, fallbackDrive, FileIconTintKind.Drive, autoQueueNativeIcon);
				}
				return new FileIconVisual(fallbackDrive, FileIconTintKind.Drive, null, NeedsAsyncNativeIcon: false);
			}

			string leafName = Path.GetFileName(location.Path.TrimEnd('\\'));
			return ResolveDirectoryVisual(
				location.Path,
				leafName,
				FileAttributes.Directory,
				IconNameEnum.Folder_Regular,
				FileIconTintKind.Folder,
				autoQueueNativeIcon,
				forceNativeShellProbe: true
			);
		}

		IconNameEnum virtualFallback = location.Kind switch {
			LocationKind.QuickAccess => IconNameEnum.Star_Regular,
			LocationKind.RecycleBin => RecycleBinService.Instance.QuerySummary().HasItems
				? IconNameEnum.BinRecycleFull_Regular
				: IconNameEnum.BinRecycle_Regular,
			_ => IconNameEnum.Desktop_Regular,
		};
		return new FileIconVisual(virtualFallback, FileIconTintKind.Default, null, NeedsAsyncNativeIcon: false);
	}

	private bool TryResolveCustomRuleVisual(
		ReadOnlySpan<char> nameSpan,
		ReadOnlySpan<char> fullPathSpan,
		bool isDirectory,
		IconNameEnum fallbackIcon,
		FileIconTintKind fallbackTint,
		bool autoQueueNativeIcon,
		out FileIconVisual visual
	) {
		CompiledCustomIconRuleEngine engine = compiledCustomIconEngine;
		if (!customIconRulesEnabled || !engine.HasActiveRules) {
			visual = default;
			return false;
		}

		if (!engine.TryMatch(nameSpan, fullPathSpan, isDirectory, out CompiledCustomIconMatch match)) {
			visual = default;
			return false;
		}

		if (match.SourceKind == CustomIconSourceKind.BuiltInVector) {
			visual = new FileIconVisual(match.BuiltInIcon, fallbackTint, null, NeedsAsyncNativeIcon: false, CustomFallbackBrush: match.CustomBrush);
			return true;
		}

		string cacheKey = BuildExternalIconCacheKey(match.ExternalIconPath, match.ExternalIconIndex);
		if (TryGetCachedNativeIcon(cacheKey, out ImageSource? cached)) {
			visual = new FileIconVisual(fallbackIcon, fallbackTint, cached, NeedsAsyncNativeIcon: false);
			return true;
		}

		if (autoQueueNativeIcon) {
			EnqueueRequest(new IconWorkRequest(
				IconExtractionKind.ExternalCustomFileIcon,
				cacheKey,
				match.ExternalIconPath,
				match.ExternalIconIndex
			));
		}

		visual = new FileIconVisual(fallbackIcon, fallbackTint, null, NeedsAsyncNativeIcon: true);
		return true;
	}

	private FileIconVisual ResolveShellPathOrQueue(
		string fullPath,
		IconNameEnum fallbackIcon,
		FileIconTintKind fallbackTint,
		bool autoQueueNativeIcon
	) {
		if (TryGetCachedNativeIcon(fullPath, out ImageSource? cached)) {
			return new FileIconVisual(fallbackIcon, fallbackTint, cached, NeedsAsyncNativeIcon: false);
		}
		if (autoQueueNativeIcon) {
			QueueNativeIconLoad(fullPath);
		}
		return new FileIconVisual(fallbackIcon, fallbackTint, null, NeedsAsyncNativeIcon: true);
	}

	private FileIconVisual ResolveGenericFolderOrQueue(IconNameEnum fallbackIcon, FileIconTintKind fallbackTint, bool autoQueueNativeIcon) {
		if (TryGetCachedNativeIcon(GenericFolderCacheKey, out ImageSource? cached)) {
			return new FileIconVisual(fallbackIcon, fallbackTint, cached, NeedsAsyncNativeIcon: false);
		}
		if (autoQueueNativeIcon) {
			EnqueueRequest(new IconWorkRequest(IconExtractionKind.GenericFolderShellIcon, GenericFolderCacheKey, "folder"));
		}
		return new FileIconVisual(fallbackIcon, fallbackTint, null, NeedsAsyncNativeIcon: true);
	}

	private FileIconVisual ResolveGenericFileOrQueue(IconNameEnum fallbackIcon, FileIconTintKind fallbackTint, bool autoQueueNativeIcon) {
		if (TryGetCachedNativeIcon(GenericFileCacheKey, out ImageSource? cached)) {
			return new FileIconVisual(fallbackIcon, fallbackTint, cached, NeedsAsyncNativeIcon: false);
		}
		if (autoQueueNativeIcon) {
			EnqueueRequest(new IconWorkRequest(IconExtractionKind.GenericFileShellIcon, GenericFileCacheKey, "file"));
		}
		return new FileIconVisual(fallbackIcon, fallbackTint, null, NeedsAsyncNativeIcon: true);
	}

	private FileIconVisual ResolveExtensionShellIconOrQueue(
		string extension,
		IconNameEnum fallbackIcon,
		FileIconTintKind fallbackTint,
		bool autoQueueNativeIcon
	) {
		string normExt = extension.StartsWith('.') ? extension.ToLowerInvariant() : "." + extension.ToLowerInvariant();
		string cacheKey = ExtensionCacheKeyPrefix + normExt;
		if (TryGetCachedNativeIcon(cacheKey, out ImageSource? cached)) {
			return new FileIconVisual(fallbackIcon, fallbackTint, cached, NeedsAsyncNativeIcon: false);
		}
		if (autoQueueNativeIcon) {
			EnqueueRequest(new IconWorkRequest(IconExtractionKind.ExtensionShellIcon, cacheKey, normExt));
		}
		return new FileIconVisual(fallbackIcon, fallbackTint, null, NeedsAsyncNativeIcon: true);
	}

	private static string BuildExternalIconCacheKey(string filePath, int iconIndex) => $"{ExternalFileCacheKeyPrefix}{filePath.Trim()}|{Math.Max(0, iconIndex)}";

	public string GetTypeDescription(in FileEntry entry) {
		if (entry.Kind == FileEntryKind.Drive) {
			if (entry.DriveKind == DriveKind.PortableDevice) {
				return string.IsNullOrWhiteSpace(entry.DriveFormat) ? "便携设备" : entry.DriveFormat;
			}
			string baseLabel = entry.DriveKind switch {
				DriveKind.Fixed => "本地磁盘",
				DriveKind.Removable => "可移动磁盘",
				DriveKind.Network => "网络驱动器",
				DriveKind.CdRom => "CD 驱动器",
				DriveKind.Ram => "RAM 磁盘",
				_ => "磁盘驱动器",
			};
			if (!entry.IsDriveOnline) {
				return $"{baseLabel} (离线)";
			}
			return string.IsNullOrEmpty(entry.DriveFormat) ? baseLabel : $"{baseLabel} ({entry.DriveFormat})";
		}

		if (entry.Kind == FileEntryKind.Directory) {
			return entry.IsReparsePoint ? "文件夹 (符号链接)" : "文件夹";
		}

		string ext = entry.Extension;
		if (string.IsNullOrEmpty(ext)) {
			return "文件";
		}

		if (KnownExtensions.TryGetValue(ext, out ExtensionProfile profile)) {
			return profile.TypeDescription;
		}

		return shellTypeNameCache.GetOrAdd(ext, QueryRegistryFileTypeName);
	}

	public bool TryGetCachedNativeIcon(string cacheKey, out ImageSource? icon) {
		if (string.IsNullOrWhiteSpace(cacheKey)) {
			icon = null;
			return false;
		}

		lock (lruSync) {
			if (lruMap.TryGetValue(cacheKey, out LinkedListNode<(string Key, ImageSource? Icon)>? node)) {
				lruOrder.Remove(node);
				lruOrder.AddFirst(node);
				icon = node.Value.Icon;
				return true;
			}
		}

		icon = null;
		return false;
	}

	public void QueueNativeIconLoad(string fullPath) {
		if (string.IsNullOrWhiteSpace(fullPath) || ExplorerSelfHandleCoordinator.IsPathBlocked(fullPath)) {
			return;
		}
		EnqueueRequest(new IconWorkRequest(IconExtractionKind.PathShellIcon, fullPath, fullPath));
	}

	private void EnqueueRequest(IconWorkRequest request) {
		if (string.IsNullOrWhiteSpace(request.CacheKey)) {
			return;
		}
		if (TryGetCachedNativeIcon(request.CacheKey, out _)) {
			return;
		}
		if (pendingCacheKeys.TryAdd(request.CacheKey, 0)) {
			_ = extractionChannel.Writer.TryWrite(request);
		}
	}

	public async Task QuiescePathsAsync(IReadOnlyList<string> normalizedTargets, int timeoutMilliseconds = 600) {
		if (normalizedTargets is null || normalizedTargets.Count == 0) {
			return;
		}

		List<IconWorkRequest> retained = [];
		while (extractionChannel.Reader.TryRead(out IconWorkRequest queued)) {
			if (queued.Kind == IconExtractionKind.PathShellIcon
				&& ExplorerSelfHandleCoordinator.IsSameOrDescendantOfAny(queued.PayloadPath, normalizedTargets)) {
				_ = pendingCacheKeys.TryRemove(queued.CacheKey, out _);
			} else {
				retained.Add(queued);
			}
		}
		for (int i = 0; i < retained.Count; i++) {
			_ = extractionChannel.Writer.TryWrite(retained[i]);
		}

		long deadline = Environment.TickCount64 + Math.Max(50, timeoutMilliseconds);
		while (Environment.TickCount64 < deadline) {
			string? active = Volatile.Read(ref activeWorkerPath);
			if (string.IsNullOrEmpty(active)
				|| !ExplorerSelfHandleCoordinator.IsSameOrDescendantOfAny(active, normalizedTargets)) {
				break;
			}
			await Task.Delay(12).ConfigureAwait(false);
		}
	}

	public void ClearNativeIconCache() {
		lock (lruSync) {
			lruMap.Clear();
			lruOrder.Clear();
		}
	}

	/// <summary>
	/// 加载外部自定义图标文件预览（支持 .ico / .png / .jpg / .webp / .bmp 及 .exe / .dll 指定索引，零文件句柄锁定）。
	/// </summary>
	public static ImageSource? LoadExternalIconPreview(string? filePath, int iconIndex = 0) {
		if (string.IsNullOrWhiteSpace(filePath)) {
			return null;
		}
		string expanded = Environment.ExpandEnvironmentVariables(filePath.Trim().Trim('"'));
		if (!File.Exists(expanded)) {
			return null;
		}

		string ext = Path.GetExtension(expanded);
		if (ImageFileExtensions.Contains(ext) || string.Equals(ext, ".ico", StringComparison.OrdinalIgnoreCase)) {
			ImageSource? decoded = TryLoadFrozenImageFromFileNoLock(expanded);
			if (decoded is not null) {
				return decoded;
			}
		}

		if (BinaryIconContainerExtensions.Contains(ext)) {
			ImageSource? fromContainer = TryExtractFrozenIconByIndex(expanded, Math.Max(0, iconIndex));
			if (fromContainer is not null) {
				return fromContainer;
			}
		}

		return ExtractFrozenShellIconSafe(expanded);
	}

	/// <summary>
	/// 枚举外部图标容器（.exe / .dll / .ico / .png 等）中的所有可选图标帧，供图标选择器弹窗浏览。
	/// </summary>
	public static List<ExternalIconFramePreview> EnumerateExternalFileIcons(string? filePath, int maxCount = 64) {
		List<ExternalIconFramePreview> result = [];
		if (string.IsNullOrWhiteSpace(filePath)) {
			return result;
		}
		string expanded = Environment.ExpandEnvironmentVariables(filePath.Trim().Trim('"'));
		if (!File.Exists(expanded)) {
			return result;
		}

		string ext = Path.GetExtension(expanded);
		if (BinaryIconContainerExtensions.Contains(ext)) {
			uint total = ExtractIconExW(expanded, -1, null, null, 0);
			int count = (int)Math.Min(total, (uint)Math.Clamp(maxCount, 1, 256));
			if (count > 0) {
				nint[] largeIcons = new nint[count];
				try {
					uint extracted = ExtractIconExW(expanded, 0, largeIcons, null, (uint)count);
					int limit = (int)Math.Min(extracted, (uint)count);
					for (int i = 0; i < limit; i++) {
						if (largeIcons[i] == nint.Zero) {
							continue;
						}
						try {
							BitmapSource bmp = Imaging.CreateBitmapSourceFromHIcon(
								largeIcons[i],
								Int32Rect.Empty,
								BitmapSizeOptions.FromEmptyOptions()
							);
							bmp.Freeze();
							result.Add(new ExternalIconFramePreview(i, bmp));
						} catch (Exception ex) {
							Debug.WriteLine(ex);
						}
					}
				} finally {
					for (int i = 0; i < largeIcons.Length; i++) {
						if (largeIcons[i] != nint.Zero) {
							_ = DestroyIcon(largeIcons[i]);
						}
					}
				}
			}
			if (result.Count > 0) {
				return result;
			}
		}

		ImageSource? single = LoadExternalIconPreview(expanded, 0);
		if (single is not null) {
			result.Add(new ExternalIconFramePreview(0, single));
		}
		return result;
	}

	private void StoreNativeIconInCache(string cacheKey, ImageSource? frozenIcon) {
		lock (lruSync) {
			if (lruMap.TryGetValue(cacheKey, out LinkedListNode<(string Key, ImageSource? Icon)>? existing)) {
				existing.Value = (cacheKey, frozenIcon);
				lruOrder.Remove(existing);
				lruOrder.AddFirst(existing);
				return;
			}

			if (lruMap.Count >= MaxNativeIconCacheSize && lruOrder.Last is not null) {
				LinkedListNode<(string Key, ImageSource? Icon)> evicted = lruOrder.Last;
				lruOrder.RemoveLast();
				_ = lruMap.Remove(evicted.Value.Key);
			}

			LinkedListNode<(string Key, ImageSource? Icon)> added = lruOrder.AddFirst((cacheKey, frozenIcon));
			lruMap[cacheKey] = added;
		}
	}

	private void RunStaIconWorkerLoop() {
		ChannelReader<IconWorkRequest> reader = extractionChannel.Reader;
		List<string> completedBatch = new(32);

		while (true) {
			try {
				if (!reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult()) {
					break;
				}

				completedBatch.Clear();
				while (completedBatch.Count < 32 && reader.TryRead(out IconWorkRequest req)) {
					_ = pendingCacheKeys.TryRemove(req.CacheKey, out _);
					if (TryGetCachedNativeIcon(req.CacheKey, out _)) {
						continue;
					}
					if (req.Kind == IconExtractionKind.PathShellIcon && ExplorerSelfHandleCoordinator.IsPathBlocked(req.PayloadPath)) {
						continue;
					}

					ImageSource? extracted;
					Volatile.Write(ref activeWorkerPath, req.Kind == IconExtractionKind.PathShellIcon ? req.PayloadPath : null);
					try {
						if (req.Kind == IconExtractionKind.PathShellIcon && ExplorerSelfHandleCoordinator.IsPathBlocked(req.PayloadPath)) {
							continue;
						}
						extracted = req.Kind switch {
							IconExtractionKind.GenericFolderShellIcon => ExtractShellIconByAttributesSafe("folder", FileAttributeDirectory),
							IconExtractionKind.GenericFileShellIcon => ExtractShellIconByAttributesSafe("file", FileAttributeNormal),
							IconExtractionKind.ExtensionShellIcon => ExtractShellIconByAttributesSafe("dummy" + req.PayloadPath, FileAttributeNormal),
							IconExtractionKind.ExternalCustomFileIcon => LoadExternalIconPreview(req.PayloadPath, req.IconIndex),
							_ => ExtractFrozenShellIconSafe(req.PayloadPath),
						};
					} finally {
						Volatile.Write(ref activeWorkerPath, null);
					}
					StoreNativeIconInCache(req.CacheKey, extracted);
					if (extracted is not null) {
						completedBatch.Add(req.CacheKey);
					}
				}

				if (completedBatch.Count > 0 && NativeIconsLoaded is not null) {
					string[] snapshot = completedBatch.ToArray();
					Dispatcher? uiDispatcher = Application.Current?.Dispatcher;
					if (uiDispatcher is not null && !uiDispatcher.HasShutdownStarted) {
						_ = uiDispatcher.BeginInvoke(() => NativeIconsLoaded?.Invoke(snapshot), DispatcherPriority.Background);
					} else {
						NativeIconsLoaded?.Invoke(snapshot);
					}
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
	}

	private static ImageSource? TryLoadFrozenImageFromFileNoLock(string filePath) {
		try {
			using FileStream fs = new(filePath, new FileStreamOptions {
				Mode = FileMode.Open,
				Access = FileAccess.Read,
				Share = FileShare.ReadWrite | FileShare.Delete,
				BufferSize = 8192,
				Options = FileOptions.SequentialScan,
			});
			if (fs.Length is <= 0 or > (16L * 1024L * 1024L)) {
				return null;
			}
			byte[] bytes = new byte[fs.Length];
			int readTotal = 0;
			while (readTotal < bytes.Length) {
				int got = fs.Read(bytes, readTotal, bytes.Length - readTotal);
				if (got <= 0) {
					break;
				}
				readTotal += got;
			}
			if (readTotal <= 0) {
				return null;
			}

			using MemoryStream ms = new(bytes, 0, readTotal, writable: false);
			BitmapImage bmp = new();
			bmp.BeginInit();
			bmp.CacheOption = BitmapCacheOption.OnLoad;
			bmp.DecodePixelWidth = 64;
			bmp.StreamSource = ms;
			bmp.EndInit();
			bmp.Freeze();
			return bmp;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return null;
		}
	}

	private static ImageSource? TryExtractFrozenIconByIndex(string containerPath, int index) {
		nint[] largeIcons = new nint[1];
		try {
			uint count = ExtractIconExW(containerPath, index, largeIcons, null, 1);
			if (count == 0 || largeIcons[0] == nint.Zero) {
				return null;
			}
			BitmapSource bmp = Imaging.CreateBitmapSourceFromHIcon(
				largeIcons[0],
				Int32Rect.Empty,
				BitmapSizeOptions.FromEmptyOptions()
			);
			bmp.Freeze();
			return bmp;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return null;
		} finally {
			if (largeIcons[0] != nint.Zero) {
				_ = DestroyIcon(largeIcons[0]);
			}
		}
	}

	private static ImageSource? ExtractShellIconByAttributesSafe(string dummyName, uint fileAttributes) {
		ShFileInfoW info = default;
		try {
			uint flags = ShgfiIcon | ShgfiLargeIcon | ShgfiUseFileAttributes;
			nint res = SHGetFileInfoW(dummyName, fileAttributes, ref info, (uint)Marshal.SizeOf<ShFileInfoW>(), flags);
			if (res == nint.Zero || info.hIcon == nint.Zero) {
				return null;
			}

			BitmapSource bitmap = Imaging.CreateBitmapSourceFromHIcon(
				info.hIcon,
				Int32Rect.Empty,
				BitmapSizeOptions.FromEmptyOptions()
			);
			bitmap.Freeze();
			return bitmap;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return null;
		} finally {
			if (info.hIcon != nint.Zero) {
				_ = DestroyIcon(info.hIcon);
			}
		}
	}

	private static ImageSource? ExtractFrozenShellIconSafe(string fullPath) {
		ShFileInfoW info = default;
		try {
			// 高 DPI 显示器下直接请求 SHGFI_LARGEICON（系统按 DPI 提供 32/48/64 清晰帧），缩放至 16~20 DIP 远比 SMALLICON 锐利
			uint flags = ShgfiIcon | ShgfiLargeIcon;
			nint res = SHGetFileInfoW(fullPath, 0, ref info, (uint)Marshal.SizeOf<ShFileInfoW>(), flags);
			if (res == nint.Zero || info.hIcon == nint.Zero) {
				return null;
			}

			BitmapSource bitmap = Imaging.CreateBitmapSourceFromHIcon(
				info.hIcon,
				Int32Rect.Empty,
				BitmapSizeOptions.FromEmptyOptions()
			);
			bitmap.Freeze();
			return bitmap;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return null;
		} finally {
			if (info.hIcon != nint.Zero) {
				_ = DestroyIcon(info.hIcon);
			}
		}
	}

	private static string QueryRegistryFileTypeName(string extension) {
		try {
			ShFileInfoW info = default;
			uint flags = ShgfiTypeName | ShgfiUseFileAttributes;
			nint res = SHGetFileInfoW("dummy" + extension, FileAttributeNormal, ref info, (uint)Marshal.SizeOf<ShFileInfoW>(), flags);
			if (res != nint.Zero && !string.IsNullOrWhiteSpace(info.szTypeName)) {
				return info.szTypeName.Trim();
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		string clean = extension.TrimStart('.').ToUpperInvariant();
		return string.IsNullOrEmpty(clean) ? "文件" : $"{clean} 文件";
	}

	private static FrozenDictionary<string, ExtensionProfile> BuildExtensionTable() {
		Dictionary<string, ExtensionProfile> map = new(StringComparer.OrdinalIgnoreCase) {
			// 程序、库与系统快捷方式（按路径提取各自原生应用图标）
			[".exe"] = new(IconNameEnum.WindowApps_Regular, FileIconTintKind.Executable, "应用程序", ExtractPerFileNativeIcon: true),
			[".lnk"] = new(IconNameEnum.Link_Regular, FileIconTintKind.Executable, "快捷方式", ExtractPerFileNativeIcon: true),
			[".ico"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, "图标文件", ExtractPerFileNativeIcon: true),
			[".cur"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, "光标文件", ExtractPerFileNativeIcon: true),
			[".ani"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, "动态光标文件", ExtractPerFileNativeIcon: true),
			[".msi"] = new(IconNameEnum.WindowApps_Regular, FileIconTintKind.Executable, "Windows 安装包", ExtractPerFileNativeIcon: true),
			[".url"] = new(IconNameEnum.Link_Regular, FileIconTintKind.Default, "Internet 快捷方式", ExtractPerFileNativeIcon: true),
			[".scr"] = new(IconNameEnum.WindowApps_Regular, FileIconTintKind.Executable, "屏幕保护程序", ExtractPerFileNativeIcon: true),
			[".dll"] = new(IconNameEnum.Settings_Regular, FileIconTintKind.Config, "应用程序扩展"),
			[".pdb"] = new(IconNameEnum.Database_Regular, FileIconTintKind.Config, "程序调试符号"),
			[".sys"] = new(IconNameEnum.ShieldLock_Regular, FileIconTintKind.Warning, "系统驱动文件"),

			// 脚本与终端
			[".bat"] = new(IconNameEnum.WindowConsole_Regular, FileIconTintKind.Executable, "Windows 批处理文件"),
			[".cmd"] = new(IconNameEnum.WindowConsole_Regular, FileIconTintKind.Executable, "Windows 命令脚本"),
			[".ps1"] = new(IconNameEnum.WindowConsole_Regular, FileIconTintKind.Code, "PowerShell 脚本"),
			[".sh"] = new(IconNameEnum.WindowConsole_Regular, FileIconTintKind.Code, "Shell 脚本"),
			[".iss"] = new(IconNameEnum.Archive_Regular, FileIconTintKind.Code, "Inno Setup 安装脚本"),

			// .NET 与各类源码
			[".cs"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, "C# 源代码"),
			[".xaml"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, "XAML 视图文件"),
			[".csproj"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Config, "C# 项目文件"),
			[".slnx"] = new(IconNameEnum.Apps_Regular, FileIconTintKind.Code, "Visual Studio 解决方案"),
			[".sln"] = new(IconNameEnum.Apps_Regular, FileIconTintKind.Code, "Visual Studio 解决方案"),
			[".props"] = new(IconNameEnum.Settings_Regular, FileIconTintKind.Config, "MSBuild 属性文件"),
			[".targets"] = new(IconNameEnum.Settings_Regular, FileIconTintKind.Config, "MSBuild 目标文件"),
			[".py"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, "Python 源代码"),
			[".go"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, "Go 源代码"),
			[".rs"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, "Rust 源代码"),
			[".cpp"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, "C++ 源代码"),
			[".c"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, "C 源代码"),
			[".h"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, "C/C++ 头文件"),
			[".ts"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, "TypeScript 源代码"),
			[".tsx"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, "TSX 组件文件"),
			[".js"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, "JavaScript 文件"),
			[".jsx"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, "JSX 组件文件"),
			[".html"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, "HTML 网页"),
			[".htm"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, "HTML 网页"),
			[".css"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, "CSS 样式表"),
			[".java"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, "Java 源代码"),
			[".kt"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, "Kotlin 源代码"),

			// 结构化配置与数据库
			[".json"] = new(IconNameEnum.Braces_Regular, FileIconTintKind.Data, "JSON 文件"),
			[".jsonl"] = new(IconNameEnum.Braces_Regular, FileIconTintKind.Data, "JSON Lines 数据"),
			[".ndjson"] = new(IconNameEnum.Braces_Regular, FileIconTintKind.Data, "NDJSON 数据"),
			[".xml"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Config, "XML 文档"),
			[".yaml"] = new(IconNameEnum.Settings_Regular, FileIconTintKind.Config, "YAML 配置文件"),
			[".yml"] = new(IconNameEnum.Settings_Regular, FileIconTintKind.Config, "YAML 配置文件"),
			[".toml"] = new(IconNameEnum.Settings_Regular, FileIconTintKind.Config, "TOML 配置文件"),
			[".ini"] = new(IconNameEnum.Settings_Regular, FileIconTintKind.Config, "配置设置"),
			[".config"] = new(IconNameEnum.Settings_Regular, FileIconTintKind.Config, "应用程序配置"),
			[".editorconfig"] = new(IconNameEnum.Settings_Regular, FileIconTintKind.Config, "EditorConfig 规范"),
			[".gitignore"] = new(IconNameEnum.Settings_Regular, FileIconTintKind.Config, "Git 忽略配置"),
			[".gitattributes"] = new(IconNameEnum.Settings_Regular, FileIconTintKind.Config, "Git 属性配置"),
			[".env"] = new(IconNameEnum.Key_Regular, FileIconTintKind.Warning, "环境变量配置"),
			[".sql"] = new(IconNameEnum.Database_Regular, FileIconTintKind.Data, "SQL 脚本"),
			[".db"] = new(IconNameEnum.Database_Regular, FileIconTintKind.Data, "数据库文件"),
			[".sqlite"] = new(IconNameEnum.Database_Regular, FileIconTintKind.Data, "SQLite 数据库"),
			[".sqlite3"] = new(IconNameEnum.Database_Regular, FileIconTintKind.Data, "SQLite 数据库"),

			// 表格、文档与文本
			[".csv"] = new(IconNameEnum.Table_Regular, FileIconTintKind.Data, "CSV 逗号分隔值"),
			[".tsv"] = new(IconNameEnum.Table_Regular, FileIconTintKind.Data, "TSV 制表符分隔值"),
			[".xlsx"] = new(IconNameEnum.Table_Regular, FileIconTintKind.Data, "Excel 工作簿"),
			[".xls"] = new(IconNameEnum.Table_Regular, FileIconTintKind.Data, "Excel 97-2003 工作簿"),
			[".xlsb"] = new(IconNameEnum.Table_Regular, FileIconTintKind.Data, "Excel 二进制工作簿"),
			[".md"] = new(IconNameEnum.Notebook_Regular, FileIconTintKind.Document, "Markdown 文档"),
			[".txt"] = new(IconNameEnum.DocumentText_Regular, FileIconTintKind.Document, "文本文档"),
			[".log"] = new(IconNameEnum.DocumentText_Regular, FileIconTintKind.Config, "日志文件"),
			[".pdf"] = new(IconNameEnum.DocumentPdf_Regular, FileIconTintKind.Document, "PDF 文档"),
			[".docx"] = new(IconNameEnum.DocumentText_Regular, FileIconTintKind.Document, "Word 文档"),
			[".doc"] = new(IconNameEnum.DocumentText_Regular, FileIconTintKind.Document, "Word 97-2003 文档"),
			[".pptx"] = new(IconNameEnum.SlideText_Regular, FileIconTintKind.Document, "PowerPoint 演示文稿"),
			[".ppt"] = new(IconNameEnum.SlideText_Regular, FileIconTintKind.Document, "PowerPoint 97-2003 演示文稿"),
			[".rtf"] = new(IconNameEnum.DocumentText_Regular, FileIconTintKind.Document, "富文本文档"),

			// 压缩包与安装包
			[".zip"] = new(IconNameEnum.FolderZip_Regular, FileIconTintKind.Archive, "ZIP 压缩归档"),
			[".7z"] = new(IconNameEnum.FolderZip_Regular, FileIconTintKind.Archive, "7-Zip 压缩归档"),
			[".rar"] = new(IconNameEnum.FolderZip_Regular, FileIconTintKind.Archive, "RAR 压缩归档"),
			[".tar"] = new(IconNameEnum.FolderZip_Regular, FileIconTintKind.Archive, "TAR 归档"),
			[".gz"] = new(IconNameEnum.FolderZip_Regular, FileIconTintKind.Archive, "GZIP 压缩归档"),
			[".xz"] = new(IconNameEnum.FolderZip_Regular, FileIconTintKind.Archive, "XZ 压缩归档"),
			[".nupkg"] = new(IconNameEnum.Archive_Regular, FileIconTintKind.Archive, "NuGet 程序包"),

			// 图像、音频与视频
			[".png"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, "PNG 图像"),
			[".jpg"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, "JPEG 图像"),
			[".jpeg"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, "JPEG 图像"),
			[".gif"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, "GIF 图像"),
			[".webp"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, "WebP 图像"),
			[".bmp"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, "BMP 位图"),
			[".svg"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, "SVG 矢量图像"),
			[".tif"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, "TIFF 图像"),
			[".tiff"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, "TIFF 图像"),
			[".heic"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, "HEIC 图像"),
			[".mp4"] = new(IconNameEnum.Video_Regular, FileIconTintKind.Media, "MP4 视频"),
			[".mkv"] = new(IconNameEnum.Video_Regular, FileIconTintKind.Media, "MKV 视频"),
			[".webm"] = new(IconNameEnum.Video_Regular, FileIconTintKind.Media, "WebM 视频"),
			[".mov"] = new(IconNameEnum.Video_Regular, FileIconTintKind.Media, "QuickTime 视频"),
			[".avi"] = new(IconNameEnum.Video_Regular, FileIconTintKind.Media, "AVI 视频"),
			[".wmv"] = new(IconNameEnum.Video_Regular, FileIconTintKind.Media, "WMV 视频"),
			[".mp3"] = new(IconNameEnum.MusicNote2_Regular, FileIconTintKind.Media, "MP3 音频"),
			[".flac"] = new(IconNameEnum.MusicNote2_Regular, FileIconTintKind.Media, "FLAC 无损音频"),
			[".wav"] = new(IconNameEnum.MusicNote2_Regular, FileIconTintKind.Media, "WAV 音频"),
			[".ogg"] = new(IconNameEnum.MusicNote2_Regular, FileIconTintKind.Media, "OGG 音频"),
			[".m4a"] = new(IconNameEnum.MusicNote2_Regular, FileIconTintKind.Media, "M4A 音频"),
			[".aac"] = new(IconNameEnum.MusicNote2_Regular, FileIconTintKind.Media, "AAC 音频"),
		};
		return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct ShFileInfoW {
		public nint hIcon;
		public int iIcon;
		public uint dwAttributes;

		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
		public string szDisplayName;

		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
		public string szTypeName;
	}

	[DllImport("shell32.dll", EntryPoint = "SHGetFileInfoW", CharSet = CharSet.Unicode, ExactSpelling = true)]
	private static extern nint SHGetFileInfoW(
		string pszPath,
		uint dwFileAttributes,
		ref ShFileInfoW psfi,
		uint cbFileInfo,
		uint uFlags
	);

	[DllImport("shell32.dll", EntryPoint = "ExtractIconExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
	private static extern uint ExtractIconExW(
		string lpszFile,
		int nIconIndex,
		nint[]? phiconLarge,
		nint[]? phiconSmall,
		uint nIcons
	);

	[DllImport("user32.dll", EntryPoint = "DestroyIcon", SetLastError = true, ExactSpelling = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool DestroyIcon(nint hIcon);
}
