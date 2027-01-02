using RW.Icons;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Strings;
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
		Func<string> TypeDescriptionResolver,
		bool ExtractPerFileNativeIcon = false
	) {
		public string TypeDescription => TypeDescriptionResolver();
	}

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
				return string.IsNullOrWhiteSpace(entry.DriveFormat) ? AppStrings.Mtp_PortableDevice : entry.DriveFormat;
			}
			string baseLabel = entry.DriveKind switch {
				DriveKind.Fixed => AppStrings.Drive_LocalDisk,
				DriveKind.Removable => AppStrings.Drive_RemovableDisk,
				DriveKind.Network => AppStrings.Drive_NetworkDrive,
				DriveKind.CdRom => AppStrings.Drive_CdRom,
				DriveKind.Ram => AppStrings.Drive_RamDisk,
				_ => AppStrings.FileType_DiskDrive,
			};
			if (!entry.IsDriveOnline) {
				return LocalizationManager.FormatText(AppStrings.FileType_DriveOfflineFormat, baseLabel);
			}
			return string.IsNullOrEmpty(entry.DriveFormat) ? baseLabel : $"{baseLabel} ({entry.DriveFormat})";
		}

		if (entry.Kind == FileEntryKind.Directory) {
			return entry.IsReparsePoint ? AppStrings.FileType_FolderSymlink : AppStrings.Group_Folder;
		}

		string ext = entry.Extension;
		if (string.IsNullOrEmpty(ext)) {
			return AppStrings.Group_File;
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
		return string.IsNullOrEmpty(clean) ? AppStrings.Group_File : LocalizationManager.FormatText(AppStrings.Group_FileExtFormat, clean);
	}

	private static FrozenDictionary<string, ExtensionProfile> BuildExtensionTable() {
		Dictionary<string, ExtensionProfile> map = new(StringComparer.OrdinalIgnoreCase) {
			// 程序、库与系统快捷方式（按路径提取各自原生应用图标）
			[".exe"] = new(IconNameEnum.WindowApps_Regular, FileIconTintKind.Executable, static () => AppStrings.FileType_App, ExtractPerFileNativeIcon: true),
			[".lnk"] = new(IconNameEnum.Link_Regular, FileIconTintKind.Executable, static () => AppStrings.FileType_Shortcut, ExtractPerFileNativeIcon: true),
			[".ico"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Ico, ExtractPerFileNativeIcon: true),
			[".cur"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Cur, ExtractPerFileNativeIcon: true),
			[".ani"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Ani, ExtractPerFileNativeIcon: true),
			[".msi"] = new(IconNameEnum.WindowApps_Regular, FileIconTintKind.Executable, static () => AppStrings.FileType_Msi, ExtractPerFileNativeIcon: true),
			[".url"] = new(IconNameEnum.Link_Regular, FileIconTintKind.Default, static () => AppStrings.FileType_InternetShortcut, ExtractPerFileNativeIcon: true),
			[".scr"] = new(IconNameEnum.WindowApps_Regular, FileIconTintKind.Executable, static () => AppStrings.FileType_Scr, ExtractPerFileNativeIcon: true),
			[".dll"] = new(IconNameEnum.Settings_Regular, FileIconTintKind.Config, static () => AppStrings.FileType_AppExt),
			[".pdb"] = new(IconNameEnum.Database_Regular, FileIconTintKind.Config, static () => AppStrings.FileType_Pdb),
			[".sys"] = new(IconNameEnum.ShieldLock_Regular, FileIconTintKind.Warning, static () => AppStrings.FileType_Sys),

			// 脚本与终端
			[".bat"] = new(IconNameEnum.WindowConsole_Regular, FileIconTintKind.Executable, static () => AppStrings.FileType_Bat),
			[".cmd"] = new(IconNameEnum.WindowConsole_Regular, FileIconTintKind.Executable, static () => AppStrings.FileType_Cmd),
			[".ps1"] = new(IconNameEnum.WindowConsole_Regular, FileIconTintKind.Code, static () => AppStrings.FileType_PowerShell),
			[".sh"] = new(IconNameEnum.WindowConsole_Regular, FileIconTintKind.Code, static () => AppStrings.FileType_ShellScript),
			[".iss"] = new(IconNameEnum.Archive_Regular, FileIconTintKind.Code, static () => AppStrings.FileType_Iss),

			// .NET 与各类源码
			[".cs"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, static () => AppStrings.FileType_CSharp),
			[".xaml"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, static () => AppStrings.FileType_Xaml),
			[".csproj"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Config, static () => AppStrings.FileType_Csproj),
			[".slnx"] = new(IconNameEnum.Apps_Regular, FileIconTintKind.Code, static () => AppStrings.FileType_Sln),
			[".sln"] = new(IconNameEnum.Apps_Regular, FileIconTintKind.Code, static () => AppStrings.FileType_Sln),
			[".props"] = new(IconNameEnum.Settings_Regular, FileIconTintKind.Config, static () => AppStrings.FileType_MsBuildProps),
			[".targets"] = new(IconNameEnum.Settings_Regular, FileIconTintKind.Config, static () => AppStrings.FileType_MsBuildTargets),
			[".py"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, static () => AppStrings.FileType_Python),
			[".go"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, static () => AppStrings.FileType_Go),
			[".rs"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, static () => AppStrings.FileType_Rust),
			[".cpp"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, static () => AppStrings.FileType_Cpp),
			[".c"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, static () => AppStrings.FileType_C),
			[".h"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, static () => AppStrings.FileType_CHeader),
			[".ts"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, static () => AppStrings.FileType_Ts),
			[".tsx"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, static () => AppStrings.FileType_Tsx),
			[".js"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, static () => AppStrings.FileType_Js),
			[".jsx"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, static () => AppStrings.FileType_Jsx),
			[".html"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, static () => AppStrings.FileType_Html),
			[".htm"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, static () => AppStrings.FileType_Html),
			[".css"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, static () => AppStrings.FileType_Css),
			[".java"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, static () => AppStrings.FileType_Java),
			[".kt"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Code, static () => AppStrings.FileType_Kotlin),

			// 结构化配置与数据库
			[".json"] = new(IconNameEnum.Braces_Regular, FileIconTintKind.Data, static () => AppStrings.FileType_Json),
			[".jsonl"] = new(IconNameEnum.Braces_Regular, FileIconTintKind.Data, static () => AppStrings.FileType_Jsonl),
			[".ndjson"] = new(IconNameEnum.Braces_Regular, FileIconTintKind.Data, static () => AppStrings.FileType_Ndjson),
			[".xml"] = new(IconNameEnum.Code_Regular, FileIconTintKind.Config, static () => AppStrings.FileType_Xml),
			[".yaml"] = new(IconNameEnum.Settings_Regular, FileIconTintKind.Config, static () => AppStrings.FileType_Yaml),
			[".yml"] = new(IconNameEnum.Settings_Regular, FileIconTintKind.Config, static () => AppStrings.FileType_Yaml),
			[".toml"] = new(IconNameEnum.Settings_Regular, FileIconTintKind.Config, static () => AppStrings.FileType_Toml),
			[".ini"] = new(IconNameEnum.Settings_Regular, FileIconTintKind.Config, static () => AppStrings.FileType_Ini),
			[".config"] = new(IconNameEnum.Settings_Regular, FileIconTintKind.Config, static () => AppStrings.FileType_AppConfig),
			[".editorconfig"] = new(IconNameEnum.Settings_Regular, FileIconTintKind.Config, static () => AppStrings.FileType_EditorConfig),
			[".gitignore"] = new(IconNameEnum.Settings_Regular, FileIconTintKind.Config, static () => AppStrings.FileType_GitIgnore),
			[".gitattributes"] = new(IconNameEnum.Settings_Regular, FileIconTintKind.Config, static () => AppStrings.FileType_GitAttributes),
			[".env"] = new(IconNameEnum.Key_Regular, FileIconTintKind.Warning, static () => AppStrings.FileType_Env),
			[".sql"] = new(IconNameEnum.Database_Regular, FileIconTintKind.Data, static () => AppStrings.FileType_Sql),
			[".db"] = new(IconNameEnum.Database_Regular, FileIconTintKind.Data, static () => AppStrings.FileType_Database),
			[".sqlite"] = new(IconNameEnum.Database_Regular, FileIconTintKind.Data, static () => AppStrings.FileType_Sqlite),
			[".sqlite3"] = new(IconNameEnum.Database_Regular, FileIconTintKind.Data, static () => AppStrings.FileType_Sqlite),

			// 表格、文档与文本
			[".csv"] = new(IconNameEnum.Table_Regular, FileIconTintKind.Data, static () => AppStrings.FileType_Csv),
			[".tsv"] = new(IconNameEnum.Table_Regular, FileIconTintKind.Data, static () => AppStrings.FileType_Tsv),
			[".xlsx"] = new(IconNameEnum.Table_Regular, FileIconTintKind.Data, static () => AppStrings.FileType_Xlsx),
			[".xls"] = new(IconNameEnum.Table_Regular, FileIconTintKind.Data, static () => AppStrings.FileType_Xls),
			[".xlsb"] = new(IconNameEnum.Table_Regular, FileIconTintKind.Data, static () => AppStrings.FileType_Xlsb),
			[".md"] = new(IconNameEnum.Notebook_Regular, FileIconTintKind.Document, static () => AppStrings.FileType_Markdown),
			[".txt"] = new(IconNameEnum.DocumentText_Regular, FileIconTintKind.Document, static () => AppStrings.FileType_Text),
			[".log"] = new(IconNameEnum.DocumentText_Regular, FileIconTintKind.Config, static () => AppStrings.FileType_Log),
			[".pdf"] = new(IconNameEnum.DocumentPdf_Regular, FileIconTintKind.Document, static () => AppStrings.FileType_Pdf),
			[".docx"] = new(IconNameEnum.DocumentText_Regular, FileIconTintKind.Document, static () => AppStrings.FileType_Docx),
			[".doc"] = new(IconNameEnum.DocumentText_Regular, FileIconTintKind.Document, static () => AppStrings.FileType_Doc),
			[".pptx"] = new(IconNameEnum.SlideText_Regular, FileIconTintKind.Document, static () => AppStrings.FileType_Pptx),
			[".ppt"] = new(IconNameEnum.SlideText_Regular, FileIconTintKind.Document, static () => AppStrings.FileType_Ppt),
			[".rtf"] = new(IconNameEnum.DocumentText_Regular, FileIconTintKind.Document, static () => AppStrings.FileType_Rtf),

			// 压缩包与安装包
			[".zip"] = new(IconNameEnum.FolderZip_Regular, FileIconTintKind.Archive, static () => AppStrings.FileType_Zip),
			[".7z"] = new(IconNameEnum.FolderZip_Regular, FileIconTintKind.Archive, static () => AppStrings.FileType_7z),
			[".rar"] = new(IconNameEnum.FolderZip_Regular, FileIconTintKind.Archive, static () => AppStrings.FileType_Rar),
			[".tar"] = new(IconNameEnum.FolderZip_Regular, FileIconTintKind.Archive, static () => AppStrings.FileType_Tar),
			[".gz"] = new(IconNameEnum.FolderZip_Regular, FileIconTintKind.Archive, static () => AppStrings.FileType_Gz),
			[".xz"] = new(IconNameEnum.FolderZip_Regular, FileIconTintKind.Archive, static () => AppStrings.FileType_Xz),
			[".nupkg"] = new(IconNameEnum.Archive_Regular, FileIconTintKind.Archive, static () => AppStrings.FileType_Nupkg),

			// 图像、音频与视频
			[".png"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Png),
			[".jpg"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Jpeg),
			[".jpeg"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Jpeg),
			[".gif"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Gif),
			[".webp"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Webp),
			[".bmp"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Bmp),
			[".svg"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Svg),
			[".tif"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Tiff),
			[".tiff"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Tiff),
			[".heic"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Heic),
			[".mp4"] = new(IconNameEnum.Video_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Mp4),
			[".mkv"] = new(IconNameEnum.Video_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Mkv),
			[".webm"] = new(IconNameEnum.Video_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Webm),
			[".mov"] = new(IconNameEnum.Video_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Mov),
			[".avi"] = new(IconNameEnum.Video_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Avi),
			[".wmv"] = new(IconNameEnum.Video_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Wmv),
			[".mp3"] = new(IconNameEnum.MusicNote2_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Mp3),
			[".flac"] = new(IconNameEnum.MusicNote2_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Flac),
			[".wav"] = new(IconNameEnum.MusicNote2_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Wav),
			[".ogg"] = new(IconNameEnum.MusicNote2_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Ogg),
			[".m4a"] = new(IconNameEnum.MusicNote2_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_M4a),
			[".aac"] = new(IconNameEnum.MusicNote2_Regular, FileIconTintKind.Media, static () => AppStrings.FileType_Aac),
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
