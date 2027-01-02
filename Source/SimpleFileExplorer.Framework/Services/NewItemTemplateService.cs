using Microsoft.Win32;
using RW.Icons;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace SimpleFileExplorer.Framework.Services;

public enum NewItemTemplateSource : byte {
	UserTemplateFile = 0,
	UserTemplateDirectory = 1,
	SystemShellNew = 2,
}

public sealed record NewItemTemplateEntry(
	string DisplayTitle,
	string RightBadgeText,
	string PreferredCreateName,
	IconNameEnum Icon,
	NewItemTemplateSource Source,
	string? TemplateSourcePath,
	byte[]? InitialBytes
);

public interface INewItemTemplateService {
	string TemplatesDirectoryPath { get; }

	void EnsureDefaultTemplatesSeeded();

	IReadOnlyList<NewItemTemplateEntry> GetCustomTemplates(string? overrideTemplatesDirectory = null);

	IReadOnlyList<NewItemTemplateEntry> GetSystemShellNewTemplates(ISet<string>? excludeExtensions = null);

	void InvalidateSystemShellNewCache();
}

/// <summary>
/// 双源融合新建模板服务：
/// 1. 读取用户自定义 <c>Templates</c> 模板目录（同时支持带预设内容的文件模板与完整多级子目录骨架模板，首次启动自动播种常用模板）；
/// 2. 读取并缓存本机 Windows 注册表 <c>ShellNew</c> 新建项（兼容 Office Click-to-Run VFS、二进制 Data 头与 NullFile，自动与自定义模板扩展名去重）。
/// </summary>
public sealed class NewItemTemplateService : INewItemTemplateService {
	private static readonly string[] FallbackProbeExtensions = [
		".docx", ".xlsx", ".pptx", ".rtf", ".zip", ".rar", ".7z", ".bmp", ".txt", ".accdb", ".pub", ".vsdx", ".psd"
	];

	private static readonly HashSet<string> ExcludedShellNewClasses = new(StringComparer.OrdinalIgnoreCase) {
		"Folder",
		"Directory",
		"Briefcase",
		".lnk",
		".library-ms",
		".url",
		".DeskLink",
		".searchconnector-ms",
	};

	public static NewItemTemplateService Instance { get; } = new();

	private readonly Lock shellNewGate = new();
	private List<NewItemTemplateEntry>? cachedShellNewEntries;
	private long cachedShellNewTimestampTicks;
	private static readonly long ShellNewCacheTtlTicks = Stopwatch.Frequency * 60;

	public string TemplatesDirectoryPath => FolderConfig.TemplatesFolder;

	private NewItemTemplateService() {
	}

	public void EnsureDefaultTemplatesSeeded() {
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		string dir = TemplatesDirectoryPath;
		try {
			_ = Directory.CreateDirectory(dir);
			if (settings.TemplatesDirectorySeeded) {
				return;
			}

			bool alreadyHasUserEntries = false;
			foreach (string entry in Directory.EnumerateFileSystemEntries(dir)) {
				string leaf = Path.GetFileName(entry);
				if (!IsIgnoredMetadataFileName(leaf)) {
					alreadyHasUserEntries = true;
					break;
				}
			}

			if (!alreadyHasUserEntries) {
				SeedDefaultTemplatesIntoDirectory(dir);
			}

			settings.TemplatesDirectorySeeded = true;
			AppSettingsService.Instance.SaveSettings();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	public static void SeedDefaultTemplatesIntoDirectory(string directoryPath) {
		if (string.IsNullOrWhiteSpace(directoryPath)) {
			return;
		}
		_ = Directory.CreateDirectory(directoryPath);

		Encoding utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
		Encoding utf8WithBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

		WriteIfMissing(Path.Combine(directoryPath, AppStrings.NewItem_SeedTextFile), string.Empty, utf8NoBom);
		WriteIfMissing(Path.Combine(directoryPath, AppStrings.NewItem_SeedMarkdownFile), AppStrings.NewItem_SeedMarkdownHeader, utf8NoBom);
		WriteIfMissing(Path.Combine(directoryPath, AppStrings.NewItem_SeedJsonFile), "{\r\n\t\r\n}\r\n", utf8NoBom);
		// Windows PowerShell 5.1 含中文脚本需带 UTF-8 BOM 防 CP936 乱码
		WriteIfMissing(
			Path.Combine(directoryPath, AppStrings.NewItem_SeedPowerShellScript),
			"Set-StrictMode -Version Latest\r\n$ErrorActionPreference = 'Stop'\r\n\r\n",
			utf8WithBom
		);
		WriteIfMissing(
			Path.Combine(directoryPath, AppStrings.NewItem_SeedBatchScript),
			"@echo off\r\nchcp 65001 >nul\r\n\r\n",
			utf8NoBom
		);
	}

	private static void WriteIfMissing(string filePath, string content, Encoding encoding) {
		if (!File.Exists(filePath)) {
			File.WriteAllText(filePath, content, encoding);
		}
	}

	public IReadOnlyList<NewItemTemplateEntry> GetCustomTemplates(string? overrideTemplatesDirectory = null) {
		string root;
		if (!string.IsNullOrWhiteSpace(overrideTemplatesDirectory)) {
			root = overrideTemplatesDirectory;
		} else {
			EnsureDefaultTemplatesSeeded();
			root = TemplatesDirectoryPath;
		}

		if (!Directory.Exists(root)) {
			return [];
		}

		List<NewItemTemplateEntry> folderTemplates = [];
		List<NewItemTemplateEntry> fileTemplates = [];

		try {
			string[] subDirs = Directory.GetDirectories(root);
			Array.Sort(subDirs, static (a, b) => NaturalSortComparer.CompareNatural(Path.GetFileName(a), Path.GetFileName(b)));
			foreach (string subDir in subDirs) {
				string dirName = Path.GetFileName(subDir);
				if (string.IsNullOrWhiteSpace(dirName) || IsIgnoredMetadataFileName(dirName)) {
					continue;
				}
				try {
					FileAttributes attrs = File.GetAttributes(subDir);
					if ((attrs & FileAttributes.Hidden) != 0) {
						continue;
					}
				} catch (Exception ex) {
					Debug.WriteLine(ex);
				}

				folderTemplates.Add(new NewItemTemplateEntry(
					DisplayTitle: dirName,
					RightBadgeText: AppStrings.NewItem_FolderBadge,
					PreferredCreateName: dirName,
					Icon: IconNameEnum.Folder_Regular,
					Source: NewItemTemplateSource.UserTemplateDirectory,
					TemplateSourcePath: subDir,
					InitialBytes: null
				));
			}

			string[] files = Directory.GetFiles(root);
			Array.Sort(files, static (a, b) => NaturalSortComparer.CompareNatural(Path.GetFileName(a), Path.GetFileName(b)));
			foreach (string filePath in files) {
				string fileName = Path.GetFileName(filePath);
				if (string.IsNullOrWhiteSpace(fileName) || IsIgnoredMetadataFileName(fileName)) {
					continue;
				}
				try {
					FileAttributes attrs = File.GetAttributes(filePath);
					if ((attrs & FileAttributes.Hidden) != 0) {
						continue;
					}
				} catch (Exception ex) {
					Debug.WriteLine(ex);
				}

				string ext = Path.GetExtension(fileName);
				string stem = Path.GetFileNameWithoutExtension(fileName);
				string displayTitle = !string.IsNullOrEmpty(stem) ? stem : fileName;
				string badge = (!string.IsNullOrEmpty(stem) && !string.IsNullOrEmpty(ext))
					? ext.ToLowerInvariant()
					: string.Empty;

				IconNameEnum icon = ResolveSemanticFileIcon(fileName, ext);
				fileTemplates.Add(new NewItemTemplateEntry(
					DisplayTitle: displayTitle,
					RightBadgeText: badge,
					PreferredCreateName: fileName,
					Icon: icon,
					Source: NewItemTemplateSource.UserTemplateFile,
					TemplateSourcePath: filePath,
					InitialBytes: null
				));
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		if (folderTemplates.Count == 0) {
			return fileTemplates;
		}
		if (fileTemplates.Count == 0) {
			return folderTemplates;
		}

		List<NewItemTemplateEntry> combined = [.. fileTemplates, .. folderTemplates];
		return combined;
	}

	public void InvalidateSystemShellNewCache() {
		lock (shellNewGate) {
			cachedShellNewEntries = null;
			cachedShellNewTimestampTicks = 0;
		}
	}

	public IReadOnlyList<NewItemTemplateEntry> GetSystemShellNewTemplates(ISet<string>? excludeExtensions = null) {
		List<NewItemTemplateEntry> allEntries;
		long nowTicks = Stopwatch.GetTimestamp();

		lock (shellNewGate) {
			if (cachedShellNewEntries is not null && (nowTicks - cachedShellNewTimestampTicks) < ShellNewCacheTtlTicks) {
				allEntries = cachedShellNewEntries;
			} else {
				allEntries = ScanRegistryShellNewEntries();
				cachedShellNewEntries = allEntries;
				cachedShellNewTimestampTicks = nowTicks;
			}
		}

		if (excludeExtensions is null || excludeExtensions.Count == 0 || allEntries.Count == 0) {
			return allEntries;
		}

		List<NewItemTemplateEntry> filtered = new(allEntries.Count);
		foreach (NewItemTemplateEntry entry in allEntries) {
			if (!string.IsNullOrEmpty(entry.RightBadgeText) && excludeExtensions.Contains(entry.RightBadgeText)) {
				continue;
			}
			filtered.Add(entry);
		}
		return filtered;
	}

	private static List<NewItemTemplateEntry> ScanRegistryShellNewEntries() {
		List<NewItemTemplateEntry> discovered = [];
		try {
			HashSet<string> candidateExtensions = CollectCandidateShellNewExtensions();
			List<string> orderedExts = [.. candidateExtensions];
			orderedExts.Sort(StringComparer.OrdinalIgnoreCase);

			foreach (string rawExt in orderedExts) {
				if (string.IsNullOrWhiteSpace(rawExt)
					|| !rawExt.StartsWith('.')
					|| rawExt.Length < 2
					|| ExcludedShellNewClasses.Contains(rawExt)) {
					continue;
				}

				string extLower = rawExt.ToLowerInvariant();
				if (TryResolveShellNewForExtension(extLower, out string? templateFilePath, out byte[]? initialBytes)) {
					string rawTypeTitle = ResolveCleanTypeTitle(extLower);
					string safeNameStem = SanitizeFileNameComponent(rawTypeTitle);
					if (string.IsNullOrWhiteSpace(safeNameStem)) {
						safeNameStem = LocalizationManager.Format(nameof(AppStrings.Group_FileExtFormat), "{0} File", extLower.TrimStart('.').ToUpperInvariant());
					}
					string preferredName = safeNameStem.StartsWith(AppStrings.NewItem_DefaultPrefix, StringComparison.OrdinalIgnoreCase)
						? $"{safeNameStem}{extLower}"
						: LocalizationManager.Format(nameof(AppStrings.NewItem_NewPrefixFormat), "New {0}{1}", safeNameStem, extLower);
					IconNameEnum icon = ResolveSemanticFileIcon(preferredName, extLower);

					discovered.Add(new NewItemTemplateEntry(
						DisplayTitle: rawTypeTitle,
						RightBadgeText: extLower,
						PreferredCreateName: preferredName,
						Icon: icon,
						Source: NewItemTemplateSource.SystemShellNew,
						TemplateSourcePath: templateFilePath,
						InitialBytes: initialBytes
					));
				}
			}

			discovered.Sort(static (a, b) => NaturalSortComparer.CompareNatural(a.DisplayTitle, b.DisplayTitle));
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		return discovered;
	}

	private static HashSet<string> CollectCandidateShellNewExtensions() {
		HashSet<string> set = new(StringComparer.OrdinalIgnoreCase);

		try {
			using RegistryKey? postSetup = Registry.CurrentUser.OpenSubKey(
				@"Software\Microsoft\Windows\CurrentVersion\Explorer\Discardable\PostSetup\ShellNew",
				writable: false
			);
			if (postSetup?.GetValue("Classes") is string[] classes) {
				foreach (string cls in classes) {
					if (!string.IsNullOrWhiteSpace(cls) && cls.StartsWith('.')) {
						_ = set.Add(cls.Trim());
					}
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		foreach (string fb in FallbackProbeExtensions) {
			_ = set.Add(fb);
		}

		return set;
	}

	private static bool TryResolveShellNewForExtension(
		string extLower,
		out string? templateFilePath,
		out byte[]? initialBytes
	) {
		templateFilePath = null;
		initialBytes = null;

		try {
			using RegistryKey? extKey = Registry.ClassesRoot.OpenSubKey(extLower, writable: false);
			if (extKey is null) {
				return false;
			}

			string? defaultProgId = extKey.GetValue(null) as string;

			// 1. 优先检查 HKCR\.ext\<defaultProgId>\ShellNew（Office 365/2021 标准位置）
			if (!string.IsNullOrWhiteSpace(defaultProgId)) {
				using RegistryKey? progSubShellNew = extKey.OpenSubKey($@"{defaultProgId}\ShellNew", writable: false);
				if (TryExtractPayloadFromShellNewKey(progSubShellNew, out templateFilePath, out initialBytes)) {
					return true;
				}
			}

			// 2. 检查 HKCR\.ext\ShellNew
			using (RegistryKey? directShellNew = extKey.OpenSubKey("ShellNew", writable: false)) {
				if (TryExtractPayloadFromShellNewKey(directShellNew, out templateFilePath, out initialBytes)) {
					return true;
				}
			}

			// 3. 检查 HKCR\<defaultProgId>\ShellNew
			if (!string.IsNullOrWhiteSpace(defaultProgId)) {
				using RegistryKey? rootProgShellNew = Registry.ClassesRoot.OpenSubKey($@"{defaultProgId}\ShellNew", writable: false);
				if (TryExtractPayloadFromShellNewKey(rootProgShellNew, out templateFilePath, out initialBytes)) {
					return true;
				}
			}

			// 4. 兜底遍历 HKCR\.ext\*\ShellNew（如 .zip\CompressedFolder\ShellNew）
			foreach (string subName in extKey.GetSubKeyNames()) {
				if (string.Equals(subName, "ShellNew", StringComparison.OrdinalIgnoreCase)
					|| string.Equals(subName, "OpenWithProgids", StringComparison.OrdinalIgnoreCase)
					|| string.Equals(subName, "OpenWithList", StringComparison.OrdinalIgnoreCase)
					|| string.Equals(subName, "PersistentHandler", StringComparison.OrdinalIgnoreCase)) {
					continue;
				}

				using RegistryKey? subShellNew = extKey.OpenSubKey($@"{subName}\ShellNew", writable: false);
				if (TryExtractPayloadFromShellNewKey(subShellNew, out templateFilePath, out initialBytes)) {
					return true;
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		return false;
	}

	private static bool TryExtractPayloadFromShellNewKey(
		RegistryKey? shellNewKey,
		out string? templateFilePath,
		out byte[]? initialBytes
	) {
		templateFilePath = null;
		initialBytes = null;
		if (shellNewKey is null) {
			return false;
		}

		if (shellNewKey.GetValue("FileName") is string rawFileName && !string.IsNullOrWhiteSpace(rawFileName)) {
			string? resolved = TryLocateShellNewTemplateFile(rawFileName);
			if (!string.IsNullOrEmpty(resolved)) {
				templateFilePath = resolved;
				return true;
			}
		}

		object? rawData = shellNewKey.GetValue("Data");
		if (rawData is byte[] bytes) {
			initialBytes = bytes;
			return true;
		}
		if (rawData is string dataStr) {
			initialBytes = Encoding.UTF8.GetBytes(dataStr);
			return true;
		}

		if (shellNewKey.GetValue("NullFile") is not null) {
			initialBytes = [];
			return true;
		}

		return false;
	}

	private static string? TryLocateShellNewTemplateFile(string rawFileName) {
		string expanded = Environment.ExpandEnvironmentVariables(rawFileName.Trim().Trim('"'));
		if (string.IsNullOrWhiteSpace(expanded)) {
			return null;
		}

		if (Path.IsPathRooted(expanded)) {
			if (File.Exists(expanded)) {
				return expanded;
			}
			// 若完整路径失效，退化为按纯文件名在标准 ShellNew 目录搜索
			expanded = Path.GetFileName(expanded);
			if (string.IsNullOrWhiteSpace(expanded)) {
				return null;
			}
		}

		ReadOnlySpan<string> candidateRoots = [
			Environment.GetFolderPath(Environment.SpecialFolder.Templates),
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Templates"),
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Microsoft\Windows\Templates"),
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "ShellNew"),
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Microsoft Office\Root\VFS\Windows\ShellNew"),
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft Office\Root\VFS\Windows\ShellNew"),
		];

		foreach (string root in candidateRoots) {
			if (string.IsNullOrWhiteSpace(root)) {
				continue;
			}
			string candidate = Path.Combine(root, expanded);
			if (File.Exists(candidate)) {
				return candidate;
			}
		}

		return null;
	}

	private static string ResolveCleanTypeTitle(string extLower) {
		FileEntry synthetic = new(
			Name: "sample" + extLower,
			FullPath: @"C:\sample" + extLower,
			Extension: extLower,
			Kind: FileEntryKind.File,
			Attributes: FileAttributes.Normal,
			SizeBytes: 0,
			ModifiedTime: DateTime.UnixEpoch,
			CreatedTime: DateTime.UnixEpoch
		);
		string desc = FileIconService.Instance.GetTypeDescription(in synthetic);
		if (string.IsNullOrWhiteSpace(desc)) {
			return LocalizationManager.Format(nameof(AppStrings.Group_FileExtFormat), "{0} File", extLower.TrimStart('.').ToUpperInvariant());
		}

		// 剥离系统类型名中可能自带的小括号注脚（如“压缩(zipped)文件夹” -> “压缩文件夹”）
		string cleaned = StripParentheticalSegments(desc).Trim();
		return string.IsNullOrWhiteSpace(cleaned) ? desc.Trim() : cleaned;
	}

	private static string StripParentheticalSegments(string text) {
		if (text.IndexOfAny(['(', '（']) < 0) {
			return text;
		}

		StringBuilder sb = new(text.Length);
		int depth = 0;
		foreach (char ch in text) {
			if (ch is '(' or '（') {
				depth++;
				continue;
			}
			if (ch is ')' or '）') {
				if (depth > 0) {
					depth--;
					continue;
				}
			}
			if (depth == 0) {
				_ = sb.Append(ch);
			}
		}

		string collapsed = sb.ToString().Replace("  ", " ", StringComparison.Ordinal).Trim();
		return collapsed;
	}

	private static string SanitizeFileNameComponent(string raw) {
		if (string.IsNullOrWhiteSpace(raw)) {
			return string.Empty;
		}
		char[] invalid = Path.GetInvalidFileNameChars();
		StringBuilder sb = new(raw.Length);
		foreach (char ch in raw) {
			if (Array.IndexOf(invalid, ch) >= 0) {
				_ = sb.Append(' ');
			} else {
				_ = sb.Append(ch);
			}
		}
		return sb.ToString().Replace("  ", " ", StringComparison.Ordinal).Trim().TrimEnd('.');
	}

	private static IconNameEnum ResolveSemanticFileIcon(string fileName, string ext) {
		FileEntry synthetic = new(
			Name: fileName,
			FullPath: @"C:\" + fileName,
			Extension: ext,
			Kind: FileEntryKind.File,
			Attributes: FileAttributes.Normal,
			SizeBytes: 0,
			ModifiedTime: DateTime.UnixEpoch,
			CreatedTime: DateTime.UnixEpoch
		);
		return FileIconService.Instance.ResolveVisual(in synthetic, autoQueueNativeIcon: false).FallbackIcon;
	}

	private static bool IsIgnoredMetadataFileName(string name) => string.IsNullOrWhiteSpace(name)
			|| name.StartsWith("~$", StringComparison.Ordinal)
			|| string.Equals(name, "desktop.ini", StringComparison.OrdinalIgnoreCase)
			|| string.Equals(name, "Thumbs.db", StringComparison.OrdinalIgnoreCase)
			|| string.Equals(name, ".DS_Store", StringComparison.OrdinalIgnoreCase);
}
