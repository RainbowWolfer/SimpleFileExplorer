using RW.Icons;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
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
	bool NeedsAsyncNativeIcon
);

public interface IIconCacheService {
	FileIconVisual ResolveVisual(in FileEntry entry, bool autoQueueNativeIcon = true);

	string GetTypeDescription(in FileEntry entry);

	void QueueNativeIconLoad(string fullPath);

	bool TryGetCachedNativeIcon(string fullPath, out ImageSource? icon);

	void ClearNativeIconCache();

	Task QuiescePathsAsync(IReadOnlyList<string> normalizedTargets, int timeoutMilliseconds = 600);

	event Action<IReadOnlyList<string>>? NativeIconsLoaded;
}

/// <summary>
/// 混合分层文件图标与类型描述缓存服务：
/// 1. 第一层（0 ms 零磁盘 IO）：文件夹、驱动器及常见代码/文档/媒体/归档扩展名直接映射为锐利的 RW.Icons 2.0 枚举与语义色；
/// 2. 第二层（后台 STA 异步通道）：.exe / .lnk / .ico / .url / .msi 等程序与快捷方式异步提取系统原生图标，Freeze 后存入有界 LRU 缓存并批量通知 UI 重绘；
/// 3. 类型描述优先命中内存静态字典，未知后缀通过 SHGFI_USEFILEATTRIBUTES（不访问磁盘）查询注册表关联名并缓存。
/// </summary>
public sealed class FileIconService : IIconCacheService {
	private const int MaxNativeIconCacheSize = 1024;
	private const uint FileAttributeNormal = 0x00000080;
	private const uint ShgfiIcon = 0x000000100;
	private const uint ShgfiSmallIcon = 0x000000001;
	private const uint ShgfiLargeIcon = 0x000000000;
	private const uint ShgfiTypeName = 0x000000400;
	private const uint ShgfiUseFileAttributes = 0x000000010;

	public static FileIconService Instance { get; } = new();

	private readonly record struct ExtensionProfile(
		IconNameEnum Icon,
		FileIconTintKind Tint,
		string TypeDescription,
		bool ExtractNativeIcon = false
	);

	private static readonly FrozenDictionary<string, ExtensionProfile> KnownExtensions = BuildExtensionTable();

	private readonly ConcurrentDictionary<string, string> shellTypeNameCache = new(StringComparer.OrdinalIgnoreCase);
	private readonly ConcurrentDictionary<string, byte> pendingNativePaths = new(StringComparer.OrdinalIgnoreCase);
	private readonly Channel<string> extractionChannel;
	private string? activeWorkerPath;

	private readonly object lruSync = new();
	private readonly Dictionary<string, LinkedListNode<(string Path, ImageSource? Icon)>> lruMap =
		new(MaxNativeIconCacheSize, StringComparer.OrdinalIgnoreCase);
	private readonly LinkedList<(string Path, ImageSource? Icon)> lruOrder = new();

	public event Action<IReadOnlyList<string>>? NativeIconsLoaded;

	private FileIconService() {
		extractionChannel = Channel.CreateBounded<string>(new BoundedChannelOptions(2048) {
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

	public FileIconVisual ResolveVisual(in FileEntry entry, bool autoQueueNativeIcon = true) {
		if (entry.Kind == FileEntryKind.Drive) {
			IconNameEnum driveIcon = entry.DriveKind switch {
				DriveKind.Network => IconNameEnum.FolderGlobe_Regular,
				DriveKind.Removable => IconNameEnum.UsbStick_Regular,
				_ => IconNameEnum.HardDrive_Regular,
			};
			FileIconTintKind driveTint = entry.IsDriveOnline ? FileIconTintKind.Drive : FileIconTintKind.Warning;
			return new FileIconVisual(driveIcon, driveTint, null, NeedsAsyncNativeIcon: false);
		}

		if (entry.Kind == FileEntryKind.Directory) {
			IconNameEnum folderIcon = entry.IsReparsePoint ? IconNameEnum.FolderLink_Regular : IconNameEnum.Folder_Regular;
			return new FileIconVisual(folderIcon, FileIconTintKind.Folder, null, NeedsAsyncNativeIcon: false);
		}

		string ext = entry.Extension;
		if (!string.IsNullOrEmpty(ext) && KnownExtensions.TryGetValue(ext, out ExtensionProfile profile)) {
			if (!profile.ExtractNativeIcon) {
				return new FileIconVisual(profile.Icon, profile.Tint, null, NeedsAsyncNativeIcon: false);
			}

			if (TryGetCachedNativeIcon(entry.FullPath, out ImageSource? cached)) {
				return new FileIconVisual(profile.Icon, profile.Tint, cached, NeedsAsyncNativeIcon: false);
			}

			if (autoQueueNativeIcon) {
				QueueNativeIconLoad(entry.FullPath);
			}
			return new FileIconVisual(profile.Icon, profile.Tint, null, NeedsAsyncNativeIcon: true);
		}

		return new FileIconVisual(IconNameEnum.Document_Regular, FileIconTintKind.Default, null, NeedsAsyncNativeIcon: false);
	}

	public string GetTypeDescription(in FileEntry entry) {
		if (entry.Kind == FileEntryKind.Drive) {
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

	public bool TryGetCachedNativeIcon(string fullPath, out ImageSource? icon) {
		if (string.IsNullOrWhiteSpace(fullPath)) {
			icon = null;
			return false;
		}

		lock (lruSync) {
			if (lruMap.TryGetValue(fullPath, out LinkedListNode<(string Path, ImageSource? Icon)>? node)) {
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
		if (TryGetCachedNativeIcon(fullPath, out _)) {
			return;
		}
		if (pendingNativePaths.TryAdd(fullPath, 0)) {
			_ = extractionChannel.Writer.TryWrite(fullPath);
		}
	}

	public async Task QuiescePathsAsync(IReadOnlyList<string> normalizedTargets, int timeoutMilliseconds = 600) {
		if (normalizedTargets is null || normalizedTargets.Count == 0) {
			return;
		}

		List<string> retained = [];
		while (extractionChannel.Reader.TryRead(out string? queuedPath)) {
			if (ExplorerSelfHandleCoordinator.IsSameOrDescendantOfAny(queuedPath, normalizedTargets)) {
				_ = pendingNativePaths.TryRemove(queuedPath, out _);
			} else {
				retained.Add(queuedPath);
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

	private void StoreNativeIconInCache(string fullPath, ImageSource? frozenIcon) {
		lock (lruSync) {
			if (lruMap.TryGetValue(fullPath, out LinkedListNode<(string Path, ImageSource? Icon)>? existing)) {
				existing.Value = (fullPath, frozenIcon);
				lruOrder.Remove(existing);
				lruOrder.AddFirst(existing);
				return;
			}

			if (lruMap.Count >= MaxNativeIconCacheSize && lruOrder.Last is not null) {
				LinkedListNode<(string Path, ImageSource? Icon)> evicted = lruOrder.Last;
				lruOrder.RemoveLast();
				_ = lruMap.Remove(evicted.Value.Path);
			}

			LinkedListNode<(string Path, ImageSource? Icon)> added = lruOrder.AddFirst((fullPath, frozenIcon));
			lruMap[fullPath] = added;
		}
	}

	private void RunStaIconWorkerLoop() {
		ChannelReader<string> reader = extractionChannel.Reader;
		List<string> completedBatch = new(32);

		while (true) {
			try {
				if (!reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult()) {
					break;
				}

				completedBatch.Clear();
				while (completedBatch.Count < 32 && reader.TryRead(out string? path)) {
					_ = pendingNativePaths.TryRemove(path, out _);
					if (ExplorerSelfHandleCoordinator.IsPathBlocked(path) || TryGetCachedNativeIcon(path, out _)) {
						continue;
					}

					ImageSource? extracted;
					Volatile.Write(ref activeWorkerPath, path);
					try {
						if (ExplorerSelfHandleCoordinator.IsPathBlocked(path)) {
							continue;
						}
						extracted = ExtractFrozenShellIconSafe(path);
					} finally {
						Volatile.Write(ref activeWorkerPath, null);
					}
					StoreNativeIconInCache(path, extracted);
					if (extracted is not null) {
						completedBatch.Add(path);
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
			// 程序、库与系统快捷方式（第二层异步提取原生应用图标）
			[".exe"] = new(IconNameEnum.WindowApps_Regular, FileIconTintKind.Executable, "应用程序", ExtractNativeIcon: true),
			[".lnk"] = new(IconNameEnum.Link_Regular, FileIconTintKind.Executable, "快捷方式", ExtractNativeIcon: true),
			[".ico"] = new(IconNameEnum.Image_Regular, FileIconTintKind.Media, "图标文件", ExtractNativeIcon: true),
			[".msi"] = new(IconNameEnum.WindowApps_Regular, FileIconTintKind.Executable, "Windows 安装包", ExtractNativeIcon: true),
			[".url"] = new(IconNameEnum.Link_Regular, FileIconTintKind.Default, "Internet 快捷方式", ExtractNativeIcon: true),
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

	[DllImport("user32.dll", EntryPoint = "DestroyIcon", SetLastError = true, ExactSpelling = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool DestroyIcon(nint hIcon);
}
