using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace SimpleFileExplorer.Framework.FileSystem;

public enum LocationKind : byte {
	ThisPc = 0,
	QuickAccess = 1,
	LocalPath = 2,
	Search = 3,
	Custom = 4,
	RecycleBin = 5,
}

public readonly record struct ExplorerBreadcrumbSegment(string Label, ExplorerLocation Location);

/// <summary>
/// 统一资源管理器位置寻址结构体（零堆分配友好的值类型）。
/// 同时支持虚拟根节点（此电脑 / 快速访问）、本地与 UNC 路径、搜索视图以及后续阶段挂载的自定义协议（如 sftp / archive）。
/// </summary>
public readonly struct ExplorerLocation : IEquatable<ExplorerLocation> {
	public const string SchemeThisPc = "this-pc";
	public const string SchemeQuickAccess = "quick-access";
	public const string SchemeLocal = "local";
	public const string SchemeSearch = "search";
	public const string SchemeArchive = "archive";
	public const string SchemeRecycleBin = "recycle-bin";
	public const string SchemeGit = "git";
	public const string SchemePlugin = "plugin";
	public const string SchemeMtp = "mtp";
	public const string ArchiveInnerSeparator = "!/";
	public const string CanonicalThisPc = $"{SchemeThisPc}://";
	public const string CanonicalQuickAccess = $"{SchemeQuickAccess}://";
	public const string CanonicalRecycleBin = $"{SchemeRecycleBin}://";

	private readonly string? scheme;
	private readonly string? path;
	private readonly string? query;

	public LocationKind Kind { get; }

	public string Scheme => scheme ?? SchemeThisPc;

	public string Path => path ?? string.Empty;

	public string Query => query ?? string.Empty;

	public static ExplorerLocation ThisPc => new(LocationKind.ThisPc, SchemeThisPc, string.Empty, string.Empty);

	public static ExplorerLocation QuickAccess => new(LocationKind.QuickAccess, SchemeQuickAccess, string.Empty, string.Empty);

	public static ExplorerLocation RecycleBin => new(LocationKind.RecycleBin, SchemeRecycleBin, string.Empty, string.Empty);

	private ExplorerLocation(LocationKind kind, string scheme, string path, string query) {
		Kind = kind;
		this.scheme = scheme;
		this.path = path;
		this.query = query;
	}

	public static ExplorerLocation FromLocalPath(string rawPath) {
		if (string.IsNullOrWhiteSpace(rawPath)) {
			return ThisPc;
		}
		string normalized = NormalizeLocalPath(rawPath);
		return normalized.Length == 0
			? ThisPc
			: new ExplorerLocation(LocationKind.LocalPath, SchemeLocal, normalized, string.Empty);
	}

	public static ExplorerLocation CreateSearch(ExplorerLocation scope, string searchQuery) {
		string basePath = scope.Kind == LocationKind.LocalPath ? scope.Path : string.Empty;
		return new ExplorerLocation(LocationKind.Search, SchemeSearch, basePath, (searchQuery ?? string.Empty).Trim());
	}

	public static ExplorerLocation CreateCustom(string customScheme, string customPath, string? customQuery = null) {
		if (string.IsNullOrWhiteSpace(customScheme)) {
			throw new ArgumentException("Scheme cannot be empty.", nameof(customScheme));
		}
		return new ExplorerLocation(
			LocationKind.Custom,
			customScheme.Trim().ToLowerInvariant(),
			(customPath ?? string.Empty).Trim(),
			(customQuery ?? string.Empty).Trim()
		);
	}

	public static ExplorerLocation CreateArchive(string archiveLocalPath, string? innerRelativePath = null) {
		string normArchive = NormalizeLocalPath(archiveLocalPath);
		string normInner = NormalizeArchiveInnerPath(innerRelativePath);
		return new ExplorerLocation(LocationKind.Custom, SchemeArchive, normArchive, normInner);
	}

	public static ExplorerLocation CreateGitWorkbench(string repoRootPath, string? filterRelativePath = null) {
		string normRoot = NormalizeLocalPath(repoRootPath);
		string normFilter = NormalizeArchiveInnerPath(filterRelativePath);
		return new ExplorerLocation(LocationKind.Custom, SchemeGit, normRoot, normFilter);
	}

	public static ExplorerLocation CreatePluginTab(string tabTypeId, string? path = null, string? query = null) {
		string normTab = (tabTypeId ?? string.Empty).Trim().ToLowerInvariant();
		string normPath = (path ?? string.Empty).Trim().Trim('/');
		string combined = string.IsNullOrEmpty(normPath) ? normTab : $"{normTab}/{normPath}";
		return new ExplorerLocation(LocationKind.Custom, SchemePlugin, combined, (query ?? string.Empty).Trim());
	}

	public static ExplorerLocation CreateMtp(string deviceId, string? objectId = null) {
		string normDevice = (deviceId ?? string.Empty).Trim();
		string normObj = (objectId ?? string.Empty).Trim();
		if (string.Equals(normObj, WpdComNative.DeviceObjectId, StringComparison.OrdinalIgnoreCase)) {
			normObj = string.Empty;
		}
		return new ExplorerLocation(LocationKind.Custom, SchemeMtp, normDevice, normObj);
	}

	public bool IsArchiveLocation =>
		Kind == LocationKind.Custom && string.Equals(Scheme, SchemeArchive, StringComparison.OrdinalIgnoreCase);

	public bool IsGitLocation =>
		Kind == LocationKind.Custom && string.Equals(Scheme, SchemeGit, StringComparison.OrdinalIgnoreCase);

	public bool IsPluginLocation =>
		Kind == LocationKind.Custom && string.Equals(Scheme, SchemePlugin, StringComparison.OrdinalIgnoreCase);

	public bool IsMtpLocation =>
		Kind == LocationKind.Custom && string.Equals(Scheme, SchemeMtp, StringComparison.OrdinalIgnoreCase);

	public bool IsMtpDeviceRoot => IsMtpLocation && string.IsNullOrEmpty(Query);

	public string PluginTabTypeId {
		get {
			if (!IsPluginLocation) {
				return string.Empty;
			}
			int slash = Path.IndexOf('/');
			return slash >= 0 ? Path[..slash] : Path;
		}
	}

	public string PluginTabSubPath {
		get {
			if (!IsPluginLocation) {
				return string.Empty;
			}
			int slash = Path.IndexOf('/');
			return slash >= 0 && slash < Path.Length - 1 ? Path[(slash + 1)..] : string.Empty;
		}
	}

	public static string NormalizeArchiveInnerPath(string? rawInner) {
		if (string.IsNullOrWhiteSpace(rawInner)) {
			return string.Empty;
		}

		string normalized = rawInner.Trim().Replace('\\', '/').Trim('/');
		if (normalized.Length == 0) {
			return string.Empty;
		}

		string[] parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
		List<string> safeParts = new(parts.Length);
		foreach (string part in parts) {
			if (part == ".") {
				continue;
			}
			if (part == "..") {
				if (safeParts.Count > 0) {
					safeParts.RemoveAt(safeParts.Count - 1);
				}
				continue;
			}
			safeParts.Add(part);
		}

		return safeParts.Count == 0 ? string.Empty : string.Join('/', safeParts);
	}

	public static string FormatArchiveVirtualPath(string archiveLocalPath, string? innerRelativePath) {
		string normArchive = NormalizeLocalPath(archiveLocalPath);
		string normInner = NormalizeArchiveInnerPath(innerRelativePath);
		return normInner.Length == 0
			? $"{SchemeArchive}://{normArchive}"
			: $"{SchemeArchive}://{normArchive}{ArchiveInnerSeparator}{normInner}";
	}

	public static bool TryParseArchiveVirtualPath(
		string? rawText,
		out string archiveLocalPath,
		out string innerRelativePath
	) {
		archiveLocalPath = string.Empty;
		innerRelativePath = string.Empty;
		if (string.IsNullOrWhiteSpace(rawText)) {
			return false;
		}

		string trimmed = rawText.Trim().Trim('"').Trim();
		const string prefix = "archive://";
		if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
			return false;
		}

		string body = trimmed[prefix.Length..];
		int sepIdx = body.IndexOf(ArchiveInnerSeparator, StringComparison.Ordinal);
		string rawArchive = sepIdx >= 0 ? body[..sepIdx] : body;
		string rawInner = sepIdx >= 0 ? body[(sepIdx + ArchiveInnerSeparator.Length)..] : string.Empty;

		string normArchive = NormalizeLocalPath(rawArchive);
		if (!IsPlausibleWindowsPath(normArchive)) {
			return false;
		}

		archiveLocalPath = normArchive;
		innerRelativePath = NormalizeArchiveInnerPath(rawInner);
		return true;
	}

	public static bool TryParseGitVirtualPath(
		string? rawText,
		out string repoRootPath,
		out string filterRelativePath
	) {
		repoRootPath = string.Empty;
		filterRelativePath = string.Empty;
		if (string.IsNullOrWhiteSpace(rawText)) {
			return false;
		}

		string trimmed = rawText.Trim().Trim('"').Trim();
		const string prefix = "git://";
		if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
			return false;
		}

		string body = trimmed[prefix.Length..];
		int queryIdx = body.IndexOf("?file=", StringComparison.OrdinalIgnoreCase);
		string rawRepo = queryIdx >= 0 ? body[..queryIdx] : body;
		string rawFile = queryIdx >= 0 ? body[(queryIdx + 6)..] : string.Empty;

		string normRepo = NormalizeLocalPath(rawRepo);
		if (!IsPlausibleWindowsPath(normRepo)) {
			return false;
		}

		repoRootPath = normRepo;
		filterRelativePath = NormalizeArchiveInnerPath(rawFile);
		return true;
	}

	public static string FormatMtpVirtualPath(string deviceId, string? objectId) {
		string normDevice = (deviceId ?? string.Empty).Trim();
		string normObj = (objectId ?? string.Empty).Trim();
		if (string.Equals(normObj, WpdComNative.DeviceObjectId, StringComparison.OrdinalIgnoreCase)) {
			normObj = string.Empty;
		}
		string escapedDev = Uri.EscapeDataString(normDevice);
		return normObj.Length == 0
			? $"{SchemeMtp}://{escapedDev}"
			: $"{SchemeMtp}://{escapedDev}/{Uri.EscapeDataString(normObj)}";
	}

	public static bool TryParseMtpVirtualPath(
		string? rawText,
		out string deviceId,
		out string objectId
	) {
		deviceId = string.Empty;
		objectId = string.Empty;
		if (string.IsNullOrWhiteSpace(rawText)) {
			return false;
		}

		string trimmed = rawText.Trim().Trim('"').Trim();
		const string prefix = "mtp://";
		if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
			return false;
		}

		string body = trimmed[prefix.Length..].Trim();
		if (body.Length == 0) {
			return false;
		}

		int slashIdx = body.IndexOf('/');
		string rawDev = slashIdx >= 0 ? body[..slashIdx] : body;
		string rawObj = slashIdx >= 0 && slashIdx < body.Length - 1 ? body[(slashIdx + 1)..] : string.Empty;

		try {
			string decodedDev = Uri.UnescapeDataString(rawDev).Trim();
			if (decodedDev.Length == 0) {
				return false;
			}
			string decodedObj = rawObj.Length > 0 ? Uri.UnescapeDataString(rawObj).Trim() : string.Empty;
			if (string.Equals(decodedObj, WpdComNative.DeviceObjectId, StringComparison.OrdinalIgnoreCase)) {
				decodedObj = string.Empty;
			}
			deviceId = decodedDev;
			objectId = decodedObj;
			return true;
		} catch {
			return false;
		}
	}

	public static bool TryParse(string? rawInput, out ExplorerLocation location) {
		location = ThisPc;
		if (string.IsNullOrWhiteSpace(rawInput)) {
			return true;
		}

		string trimmed = rawInput.Trim().Trim('"').Trim();
		if (trimmed.Length == 0) {
			return true;
		}

		if (IsThisPcAlias(trimmed)) {
			location = ThisPc;
			return true;
		}

		if (IsQuickAccessAlias(trimmed)) {
			location = QuickAccess;
			return true;
		}

		if (IsRecycleBinAlias(trimmed)) {
			location = RecycleBin;
			return true;
		}

		// 展开 %APPDATA%、%USERPROFILE% 等环境变量
		string expanded = Environment.ExpandEnvironmentVariables(trimmed);

		// 支持 archive://<本地压缩包路径>!/<包内相对路径>
		if (TryParseArchiveVirtualPath(expanded, out string archiveFile, out string archiveInner)) {
			location = CreateArchive(archiveFile, archiveInner);
			return true;
		}

		// 支持 git://<仓库根目录>[?file=<相对路径>]
		if (TryParseGitVirtualPath(expanded, out string gitRepoRoot, out string gitFilterFile)) {
			location = CreateGitWorkbench(gitRepoRoot, gitFilterFile);
			return true;
		}

		// 支持 mtp://<escapedDeviceId>[/<escapedObjectId>]
		if (TryParseMtpVirtualPath(expanded, out string mtpDeviceId, out string mtpObjectId)) {
			location = CreateMtp(mtpDeviceId, mtpObjectId);
			return true;
		}

		// 支持 plugin://<tabTypeId>[/<subPath>][?<query>]
		if (expanded.StartsWith("plugin://", StringComparison.OrdinalIgnoreCase)) {
			string body = expanded[9..].Trim();
			int qIdx = body.IndexOf('?');
			string pathPart = qIdx >= 0 ? body[..qIdx] : body;
			string queryPart = qIdx >= 0 ? body[(qIdx + 1)..] : string.Empty;
			int slashIdx = pathPart.IndexOf('/');
			string tabId = slashIdx >= 0 ? pathPart[..slashIdx] : pathPart;
			string subPath = slashIdx >= 0 && slashIdx < pathPart.Length - 1 ? pathPart[(slashIdx + 1)..] : string.Empty;
			if (!string.IsNullOrWhiteSpace(tabId)) {
				location = CreatePluginTab(tabId, subPath, queryPart);
				return true;
			}
		}

		// 支持已注册/声明的插件 VFS 自定义协议（例如 memvfs://bucket/docs）
		int schemeSep = expanded.IndexOf("://", StringComparison.Ordinal);
		if (schemeSep > 1) {
			string candidateScheme = expanded[..schemeSep].Trim().ToLowerInvariant();
			if (Services.PluginManagerService.Instance.IsDeclaredPluginScheme(candidateScheme)) {
				string body = expanded[(schemeSep + 3)..];
				int qIdx = body.IndexOf('?');
				string pathPart = qIdx >= 0 ? body[..qIdx] : body;
				string queryPart = qIdx >= 0 ? body[(qIdx + 1)..] : string.Empty;
				location = CreateCustom(candidateScheme, pathPart, queryPart);
				return true;
			}
		}

		// 支持 file:/// URI
		if (expanded.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
			&& Uri.TryCreate(expanded, UriKind.Absolute, out Uri? fileUri)
			&& fileUri.IsFile) {
			location = FromLocalPath(fileUri.LocalPath);
			return location.Kind == LocationKind.LocalPath;
		}

		string normalized = NormalizeLocalPath(expanded);
		if (IsPlausibleWindowsPath(normalized)) {
			location = new ExplorerLocation(LocationKind.LocalPath, SchemeLocal, normalized, string.Empty);
			return true;
		}

		return false;
	}

	public static string NormalizeLocalPath(string rawPath) {
		if (string.IsNullOrWhiteSpace(rawPath)) {
			return string.Empty;
		}

		string s = rawPath.Trim().Trim('"').Trim();
		if (s.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) {
			s = @"\\" + s[8..];
		} else if (s.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase)) {
			s = s[4..];
		}

		s = s.Replace('/', '\\');

		// 处理盘符路径（如 "d:"、"d:\"、"D:\Source\repos\"）
		if (s.Length >= 2 && char.IsAsciiLetter(s[0]) && s[1] == ':') {
			char upperDrive = char.ToUpperInvariant(s[0]);
			if (s.Length == 2) {
				return $"{upperDrive}:\\";
			}

			// 折叠连续反斜杠
			string rest = CollapseBackslashes(s[2..]);
			if (rest.Length == 0 || rest == "\\") {
				return $"{upperDrive}:\\";
			}

			if (!rest.StartsWith('\\')) {
				rest = "\\" + rest;
			}
			rest = rest.TrimEnd('\\');
			return rest.Length == 0 ? $"{upperDrive}:\\" : $"{upperDrive}:{rest}";
		}

		// 处理 UNC 路径（如 "\\192.168.31.44\McpTestBench\Apps\"）
		if (s.StartsWith(@"\\", StringComparison.Ordinal)) {
			string rest = CollapseBackslashes(s[2..]).Trim('\\');
			return rest.Length == 0 ? string.Empty : @"\\" + rest;
		}

		return s;
	}

	/// <summary>
	/// 将真实存在的本地非网络盘路径逐段校准为磁盘上的实际大小写（如 C:\WINDOWS\system32 -> C:\Windows\System32）。
	/// 使用 FindFirstFileExW 仅查询目录项自身名称，绝不穿透符号链接、Junction 或 subst 虚拟盘；
	/// UNC 路径、网络映射盘或不存在的路径直接原样返回，避免阻塞 UI。
	/// </summary>
	public static string ResolveCanonicalLocalPathCasing(string rawPath) {
		string normalized = NormalizeLocalPath(rawPath);
		if (normalized.Length <= 3
			|| normalized.StartsWith(@"\\", StringComparison.Ordinal)
			|| !char.IsAsciiLetter(normalized[0])
			|| normalized[1] != ':'
			|| normalized[2] != '\\') {
			return normalized;
		}

		// 跳过网络映射盘与无效根路径，避免对脱机共享盘触发阻塞性 I/O
		string root = normalized[..3];
		uint driveType = PathCasingNative.GetDriveTypeW(root);
		if (driveType is PathCasingNative.DriveNoRootDir or PathCasingNative.DriveRemote) {
			return normalized;
		}

		if (!System.IO.Path.Exists(normalized)) {
			return normalized;
		}

		StringBuilder resolved = new(normalized.Length);
		_ = resolved.Append(normalized, 0, 2); // "C:"

		int segmentStart = 3;
		int length = normalized.Length;
		while (segmentStart < length) {
			int nextSep = normalized.IndexOf('\\', segmentStart);
			int segmentEnd = nextSep < 0 ? length : nextSep;
			string segment = normalized[segmentStart..segmentEnd];
			if (segment.Length > 0) {
				string canonicalSegment = ResolveSingleSegmentCasing(resolved, segment);
				_ = resolved.Append('\\').Append(canonicalSegment);
			}
			segmentStart = segmentEnd + 1;
		}

		return resolved.Length == 2 ? root : resolved.ToString();
	}

	public ExplorerLocation WithCanonicalCasing() {
		if (Kind == LocationKind.LocalPath && Path.Length > 3) {
			string canonical = ResolveCanonicalLocalPathCasing(Path);
			return string.Equals(canonical, Path, StringComparison.Ordinal)
				? this
				: new ExplorerLocation(LocationKind.LocalPath, SchemeLocal, canonical, string.Empty);
		}
		if (IsArchiveLocation && Path.Length > 3) {
			string canonicalArchive = ResolveCanonicalLocalPathCasing(Path);
			return string.Equals(canonicalArchive, Path, StringComparison.Ordinal)
				? this
				: new ExplorerLocation(LocationKind.Custom, SchemeArchive, canonicalArchive, Query);
		}
		if (IsGitLocation && Path.Length > 3) {
			string canonicalRepo = ResolveCanonicalLocalPathCasing(Path);
			return string.Equals(canonicalRepo, Path, StringComparison.Ordinal)
				? this
				: new ExplorerLocation(LocationKind.Custom, SchemeGit, canonicalRepo, Query);
		}
		return this;
	}

	private static string ResolveSingleSegmentCasing(StringBuilder resolvedPrefix, string segment) {
		if (segment is "." or ".."
			|| segment.Contains('*', StringComparison.Ordinal)
			|| segment.Contains('?', StringComparison.Ordinal)) {
			return segment;
		}

		string probePath = $"{resolvedPrefix}\\{segment}";
		string nativeProbe = probePath.Length >= 248 ? @"\\?\" + probePath : probePath;
		nint handle = PathCasingNative.FindFirstFileExW(
			nativeProbe,
			PathCasingNative.FindExInfoBasic,
			out PathCasingNative.Win32FindDataW findData,
			PathCasingNative.FindExSearchNameMatch,
			0,
			0
		);
		if (handle == PathCasingNative.InvalidHandleValue || handle == 0) {
			return segment;
		}

		try {
			return string.IsNullOrEmpty(findData.cFileName) ? segment : findData.cFileName;
		} finally {
			_ = PathCasingNative.FindClose(handle);
		}
	}

	private static class PathCasingNative {
		public const nint InvalidHandleValue = -1;
		public const uint DriveNoRootDir = 1;
		public const uint DriveRemote = 4;
		public const int FindExInfoBasic = 1;
		public const int FindExSearchNameMatch = 0;

		[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
		public struct Win32FindDataW {
			public uint dwFileAttributes;
			public FILETIME ftCreationTime;
			public FILETIME ftLastAccessTime;
			public FILETIME ftLastWriteTime;
			public uint nFileSizeHigh;
			public uint nFileSizeLow;
			public uint dwReserved0;
			public uint dwReserved1;

			[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
			public string cFileName;

			[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
			public string cAlternateFileName;
		}

		[DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
		public static extern uint GetDriveTypeW(string lpRootPathName);

		[DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
		public static extern nint FindFirstFileExW(
			string lpFileName,
			int fInfoLevelId,
			out Win32FindDataW lpFindFileData,
			int fSearchOp,
			nint lpSearchFilter,
			uint dwAdditionalFlags
		);

		[DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		public static extern bool FindClose(nint hFindFile);
	}

	public bool IsDriveRoot =>
		Kind == LocationKind.LocalPath
		&& Path.Length == 3
		&& char.IsAsciiLetter(Path[0])
		&& Path[1] == ':'
		&& Path[2] == '\\';

	public bool IsUncRoot {
		get {
			if (Kind != LocationKind.LocalPath || !Path.StartsWith(@"\\", StringComparison.Ordinal)) {
				return false;
			}
			ReadOnlySpan<char> rest = Path.AsSpan(2);
			int firstSlash = rest.IndexOf('\\');
			if (firstSlash <= 0 || firstSlash >= rest.Length - 1) {
				return true;
			}
			return rest[(firstSlash + 1)..].IndexOf('\\') < 0;
		}
	}

	/// <summary>文化无关的规范持久化地址（用于会话、工作区、规则与日志，永不随界面语言变动）。</summary>
	public string CanonicalAddress => Kind switch {
		LocationKind.ThisPc => CanonicalThisPc,
		LocationKind.QuickAccess => CanonicalQuickAccess,
		LocationKind.RecycleBin => CanonicalRecycleBin,
		LocationKind.LocalPath => Path,
		LocationKind.Search => string.IsNullOrEmpty(Path) ? $"{SchemeSearch}://{Query}" : $"{SchemeSearch}://{Path}?q={Query}",
		LocationKind.Custom when IsArchiveLocation => FormatArchiveVirtualPath(Path, Query),
		LocationKind.Custom when IsMtpLocation => FormatMtpVirtualPath(Path, Query),
		LocationKind.Custom when IsGitLocation => string.IsNullOrEmpty(Query) ? $"{SchemeGit}://{Path}" : $"{SchemeGit}://{Path}?file={Query}",
		LocationKind.Custom when IsPluginLocation => string.IsNullOrEmpty(Query) ? $"{SchemePlugin}://{Path}" : $"{SchemePlugin}://{Path}?{Query}",
		LocationKind.Custom => string.IsNullOrEmpty(Query) ? $"{Scheme}://{Path}" : $"{Scheme}://{Path}?{Query}",
		_ => CanonicalThisPc,
	};

	public string AddressText => Kind switch {
		LocationKind.ThisPc => AppStrings.Location_ThisPc,
		LocationKind.QuickAccess => AppStrings.Location_QuickAccess,
		LocationKind.RecycleBin => AppStrings.Location_RecycleBin,
		LocationKind.LocalPath => Path,
		LocationKind.Search => string.IsNullOrEmpty(Path)
			? $"{SchemeSearch}://{Query}"
			: LocalizationManager.Format(nameof(AppStrings.Location_SearchPathFormat), "{0} [Search: {1}]", Path, Query),
		LocationKind.Custom when IsArchiveLocation => FormatArchiveVirtualPath(Path, Query),
		LocationKind.Custom when IsMtpLocation => FormatMtpVirtualPath(Path, Query),
		LocationKind.Custom when IsGitLocation => string.IsNullOrEmpty(Query) ? $"{SchemeGit}://{Path}" : $"{SchemeGit}://{Path}?file={Query}",
		LocationKind.Custom when IsPluginLocation => string.IsNullOrEmpty(Query) ? $"{SchemePlugin}://{Path}" : $"{SchemePlugin}://{Path}?{Query}",
		LocationKind.Custom => string.IsNullOrEmpty(Query) ? $"{Scheme}://{Path}" : $"{Scheme}://{Path}?{Query}",
		_ => AppStrings.Location_ThisPc,
	};

	public string DisplayName {
		get {
			switch (Kind) {
				case LocationKind.ThisPc:
					return AppStrings.Location_ThisPc;
				case LocationKind.QuickAccess:
					return AppStrings.Location_QuickAccess;
				case LocationKind.RecycleBin:
					return AppStrings.Location_RecycleBin;
				case LocationKind.Search:
					return LocalizationManager.Format(nameof(AppStrings.Location_SearchFormat), "Search: {0}", Query);
				case LocationKind.LocalPath:
					if (IsDriveRoot) {
						return Path[..2];
					}
					if (IsUncRoot) {
						return Path;
					}
					int lastSep = Path.LastIndexOf('\\');
					return lastSep >= 0 && lastSep < Path.Length - 1 ? Path[(lastSep + 1)..] : Path;
				case LocationKind.Custom when IsArchiveLocation:
					if (!string.IsNullOrEmpty(Query)) {
						int slash = Query.LastIndexOf('/');
						return slash >= 0 && slash < Query.Length - 1 ? Query[(slash + 1)..] : Query;
					}
					int archSep = Path.LastIndexOf('\\');
					return archSep >= 0 && archSep < Path.Length - 1 ? Path[(archSep + 1)..] : Path;
				case LocationKind.Custom when IsGitLocation:
					int gitSep = Path.LastIndexOf('\\');
					string repoLeaf = gitSep >= 0 && gitSep < Path.Length - 1 ? Path[(gitSep + 1)..] : Path;
					if (!string.IsNullOrEmpty(Query)) {
						int qSlash = Query.LastIndexOf('/');
						string qLeaf = qSlash >= 0 && qSlash < Query.Length - 1 ? Query[(qSlash + 1)..] : Query;
						return $"Git: {qLeaf} ({repoLeaf})";
					}
					return $"Git: {repoLeaf}";
				case LocationKind.Custom when IsMtpLocation:
					return MtpFileSystemProvider.Instance.GetObjectDisplayName(Path, Query);
				case LocationKind.Custom when IsPluginLocation:
					return Services.PluginManagerService.Instance.GetTabViewTitle(PluginTabTypeId) ?? PluginTabTypeId;
				default:
					return AddressText;
			}
		}
	}

	/// <summary>
	/// 生成贴合多仓库开发习惯的紧凑标签页标题：&lt;drive&gt;: &lt;parent&gt;/&lt;folder&gt;（例如 "D: repos/adp-pro"、"Z: /"）。
	/// </summary>
	public string GetSmartTabTitle() {
		if (IsArchiveLocation) {
			int archSep = Path.LastIndexOf('\\');
			string archiveLeaf = archSep >= 0 && archSep < Path.Length - 1 ? Path[(archSep + 1)..] : Path;
			if (string.IsNullOrEmpty(Query)) {
				return archiveLeaf;
			}
			int innerSep = Query.LastIndexOf('/');
			string innerLeaf = innerSep >= 0 && innerSep < Query.Length - 1 ? Query[(innerSep + 1)..] : Query;
			return $"{archiveLeaf}: {innerLeaf}";
		}

		if (IsMtpLocation) {
			string devName = MtpFileSystemProvider.Instance.GetDeviceDisplayName(Path);
			if (string.IsNullOrEmpty(Query)) {
				return devName;
			}
			string objName = MtpFileSystemProvider.Instance.GetObjectDisplayName(Path, Query);
			return $"{devName}: {objName}";
		}

		if (IsGitLocation || IsPluginLocation) {
			return DisplayName;
		}

		if (Kind != LocationKind.LocalPath) {
			return DisplayName;
		}

		if (IsDriveRoot) {
			return $"{Path[0]}: /";
		}

		if (Path.Length > 3 && char.IsAsciiLetter(Path[0]) && Path[1] == ':' && Path[2] == '\\') {
			char drive = Path[0];
			string relative = Path[3..];
			int lastSlash = relative.LastIndexOf('\\');
			if (lastSlash < 0) {
				return $"{drive}: {relative}";
			}

			string folder = relative[(lastSlash + 1)..];
			string beforeFolder = relative[..lastSlash];
			int prevSlash = beforeFolder.LastIndexOf('\\');
			string parent = prevSlash >= 0 ? beforeFolder[(prevSlash + 1)..] : beforeFolder;
			return $"{drive}: {parent}/{folder}";
		}

		if (Path.StartsWith(@"\\", StringComparison.Ordinal)) {
			string[] parts = Path[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length == 1) {
				return $@"\\{parts[0]}";
			}
			if (parts.Length == 2) {
				return $@"\\{parts[0]}: {parts[1]}";
			}
			return $@"\\{parts[0]}: {parts[^2]}/{parts[^1]}";
		}

		return DisplayName;
	}

	public ExplorerLocation? GetParent() {
		if (IsArchiveLocation) {
			if (!string.IsNullOrEmpty(Query)) {
				int slash = Query.LastIndexOf('/');
				string parentInner = slash > 0 ? Query[..slash] : string.Empty;
				return CreateArchive(Path, parentInner);
			}
			int hostSlash = Path.LastIndexOf('\\');
			if (hostSlash < 0) {
				return ThisPc;
			}
			if (hostSlash == 2 && Path.Length > 3 && Path[1] == ':') {
				return FromLocalPath(Path[..3]);
			}
			string hostParent = Path[..hostSlash];
			return hostParent.Length == 0 ? ThisPc : FromLocalPath(hostParent);
		}

		if (IsMtpLocation) {
			if (string.IsNullOrEmpty(Query)) {
				return ThisPc;
			}
			return MtpFileSystemProvider.Instance.TryGetParentObjectId(Path, Query, out string parentObjId)
				? CreateMtp(Path, parentObjId)
				: CreateMtp(Path, string.Empty);
		}

		if (Kind != LocationKind.LocalPath) {
			return null;
		}

		if (IsDriveRoot || IsUncRoot) {
			return ThisPc;
		}

		int lastSlash = Path.LastIndexOf('\\');
		if (lastSlash < 0) {
			return ThisPc;
		}

		if (lastSlash == 2 && Path.Length > 3 && Path[1] == ':') {
			return FromLocalPath(Path[..3]);
		}

		string parentPath = Path[..lastSlash];
		return parentPath.Length == 0 ? ThisPc : FromLocalPath(parentPath);
	}

	public IReadOnlyList<ExplorerBreadcrumbSegment> GetBreadcrumbs() {
		List<ExplorerBreadcrumbSegment> segments = [new ExplorerBreadcrumbSegment(AppStrings.Location_ThisPc, ThisPc)];

		if (Kind == LocationKind.QuickAccess) {
			return [new ExplorerBreadcrumbSegment(AppStrings.Location_QuickAccess, QuickAccess)];
		}

		if (Kind == LocationKind.RecycleBin) {
			return [new ExplorerBreadcrumbSegment(AppStrings.Location_RecycleBin, RecycleBin)];
		}

		if (IsArchiveLocation) {
			int hostSlash = Path.LastIndexOf('\\');
			if (hostSlash >= 0) {
				string hostParent = (hostSlash == 2 && Path.Length > 3 && Path[1] == ':')
					? Path[..3]
					: Path[..hostSlash];
				if (hostParent.Length > 0) {
					IReadOnlyList<ExplorerBreadcrumbSegment> parentCrumbs = FromLocalPath(hostParent).GetBreadcrumbs();
					segments = [.. parentCrumbs];
				}
			}

			string archiveName = hostSlash >= 0 && hostSlash < Path.Length - 1 ? Path[(hostSlash + 1)..] : Path;
			segments.Add(new ExplorerBreadcrumbSegment(archiveName, CreateArchive(Path, string.Empty)));

			if (!string.IsNullOrEmpty(Query)) {
				string[] innerParts = Query.Split('/', StringSplitOptions.RemoveEmptyEntries);
				string runningInner = string.Empty;
				foreach (string part in innerParts) {
					runningInner = runningInner.Length == 0 ? part : $"{runningInner}/{part}";
					segments.Add(new ExplorerBreadcrumbSegment(part, CreateArchive(Path, runningInner)));
				}
			}
			return segments;
		}

		if (IsMtpLocation) {
			return MtpFileSystemProvider.Instance.GetBreadcrumbChain(Path, Query);
		}

		if (IsGitLocation) {
			if (!string.IsNullOrEmpty(Path)) {
				IReadOnlyList<ExplorerBreadcrumbSegment> repoCrumbs = FromLocalPath(Path).GetBreadcrumbs();
				segments = [.. repoCrumbs];
			}
			segments.Add(new ExplorerBreadcrumbSegment(
				string.IsNullOrEmpty(Query)
					? AppStrings.Location_GitWorkbench
					: LocalizationManager.Format(nameof(AppStrings.Location_GitHistoryFormat), "Git History: {0}", System.IO.Path.GetFileName(Query)),
				this
			));
			return segments;
		}

		if (Kind != LocationKind.LocalPath) {
			if (Kind != LocationKind.ThisPc) {
				segments.Add(new ExplorerBreadcrumbSegment(DisplayName, this));
			}
			return segments;
		}

		if (Path.Length >= 3 && char.IsAsciiLetter(Path[0]) && Path[1] == ':' && Path[2] == '\\') {
			string driveRoot = Path[..3];
			segments.Add(new ExplorerBreadcrumbSegment(Path[..2], FromLocalPath(driveRoot)));

			if (Path.Length > 3) {
				string[] parts = Path[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
				string running = driveRoot.TrimEnd('\\');
				foreach (string part in parts) {
					running = $"{running}\\{part}";
					segments.Add(new ExplorerBreadcrumbSegment(part, FromLocalPath(running)));
				}
			}
			return segments;
		}

		if (Path.StartsWith(@"\\", StringComparison.Ordinal)) {
			string[] parts = Path[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length >= 2) {
				string running = $@"\\{parts[0]}\{parts[1]}";
				segments.Add(new ExplorerBreadcrumbSegment(running, FromLocalPath(running)));
				for (int i = 2; i < parts.Length; i++) {
					running = $"{running}\\{parts[i]}";
					segments.Add(new ExplorerBreadcrumbSegment(parts[i], FromLocalPath(running)));
				}
			} else if (parts.Length == 1) {
				string host = $@"\\{parts[0]}";
				segments.Add(new ExplorerBreadcrumbSegment(host, FromLocalPath(host)));
			}
		}

		return segments;
	}

	public bool Equals(ExplorerLocation other) => Kind == other.Kind
			&& string.Equals(Scheme, other.Scheme, StringComparison.OrdinalIgnoreCase)
			&& string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase)
			&& string.Equals(Query, other.Query, StringComparison.Ordinal);

	public override bool Equals(object? obj) => obj is ExplorerLocation other && Equals(other);

	public override int GetHashCode() {
		HashCode hash = new();
		hash.Add(Kind);
		hash.Add(Scheme, StringComparer.OrdinalIgnoreCase);
		hash.Add(Path, StringComparer.OrdinalIgnoreCase);
		hash.Add(Query, StringComparer.Ordinal);
		return hash.ToHashCode();
	}

	public static bool operator ==(ExplorerLocation left, ExplorerLocation right) => left.Equals(right);

	public static bool operator !=(ExplorerLocation left, ExplorerLocation right) => !left.Equals(right);

	public override string ToString() => AddressText;

	private static bool IsThisPcAlias(string text) => text.Equals("此电脑", StringComparison.OrdinalIgnoreCase)
			|| text.Equals("计算机", StringComparison.OrdinalIgnoreCase)
			|| text.Equals("我的电脑", StringComparison.OrdinalIgnoreCase)
			|| text.Equals("This PC", StringComparison.OrdinalIgnoreCase)
			|| text.Equals("My Computer", StringComparison.OrdinalIgnoreCase)
			|| text.Equals("this-pc://", StringComparison.OrdinalIgnoreCase)
			|| text.Equals("this-pc", StringComparison.OrdinalIgnoreCase);

	private static bool IsQuickAccessAlias(string text) => text.Equals("快速访问", StringComparison.OrdinalIgnoreCase)
			|| text.Equals("Quick Access", StringComparison.OrdinalIgnoreCase)
			|| text.Equals("quick-access://", StringComparison.OrdinalIgnoreCase)
			|| text.Equals("quick-access", StringComparison.OrdinalIgnoreCase);

	private static bool IsRecycleBinAlias(string text) => text.Equals("回收站", StringComparison.OrdinalIgnoreCase)
			|| text.Equals("Recycle Bin", StringComparison.OrdinalIgnoreCase)
			|| text.Equals("recycle-bin://", StringComparison.OrdinalIgnoreCase)
			|| text.Equals("recycle-bin", StringComparison.OrdinalIgnoreCase)
			|| text.Equals("shell:RecycleBinFolder", StringComparison.OrdinalIgnoreCase);

	private static bool IsPlausibleWindowsPath(string normalized) {
		if (normalized.Length >= 3 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':' && normalized[2] == '\\') {
			return true;
		}
		if (normalized.StartsWith(@"\\", StringComparison.Ordinal) && normalized.Length > 2) {
			return true;
		}
		return false;
	}

	private static string CollapseBackslashes(string input) {
		if (!input.Contains(@"\\", StringComparison.Ordinal)) {
			return input;
		}
		Span<char> buffer = input.Length <= 512 ? stackalloc char[input.Length] : new char[input.Length];
		int count = 0;
		bool prevSlash = false;
		foreach (char ch in input) {
			if (ch == '\\') {
				if (!prevSlash) {
					buffer[count++] = ch;
					prevSlash = true;
				}
			} else {
				buffer[count++] = ch;
				prevSlash = false;
			}
		}
		return new string(buffer[..count]);
	}
}
