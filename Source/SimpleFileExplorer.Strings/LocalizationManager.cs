using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;

namespace SimpleFileExplorer.Strings;

/// <summary>
/// 基于本地 JSON 语言包的极速多语言管理器（启动期加载，运行期 <see cref="FrozenDictionary{TKey, TValue}"/> O(1) 零分配查询）：
/// 1. 自动按优先级合并：内置嵌入兜底 → <c>&lt;AppDir&gt;\Languages\*.json</c> → <c>&lt;UserDataDir&gt;\Languages\*.json</c>；
/// 2. 任意第三方仅需在 <c>Languages\</c> 放入新 JSON 文件即可扩展语种，无需修改源代码或重新编译；
/// 3. 默认语言为英语 (<c>en</c>)，缺失键按 <c>fallback → en → 代码内联英文默认值</c> 安全逐级兜底，损坏 JSON 自动跳过不崩溃。
/// </summary>
public static class LocalizationManager {
	public const string DefaultLanguageCode = "en";
	public const string SystemLanguageCode = "system";
	public const string LanguagesFolderName = "Languages";

	private const string EmbeddedResourcePrefix = "SimpleFileExplorer.Strings.Languages.";

	private static readonly JsonDocumentOptions LenientJsonOptions = new() {
		CommentHandling = JsonCommentHandling.Skip,
		AllowTrailingCommas = true,
	};

	private static readonly LanguagePackInfo DefaultEnglishInfo = new(
		Code: DefaultLanguageCode,
		NativeName: "English",
		EnglishName: "English",
		Culture: "en-US",
		Fallback: DefaultLanguageCode,
		Author: "RainbowWolfer",
		Version: "1.0",
		FilePath: null,
		IsBuiltIn: true,
		TranslatedCount: 0,
		TotalBaselineCount: 0
	);

	private static FrozenDictionary<string, string> activeStrings = FrozenDictionary<string, string>.Empty;
	private static readonly List<string> loadWarnings = [];

	/// <summary>配置中请求使用的语言代码（如 <c>en</c>、<c>zh-Hans</c>、<c>system</c> 或任意自定义语言包 code）。</summary>
	public static string ConfiguredLanguageCode { get; private set; } = DefaultLanguageCode;

	/// <summary>命令行 <c>--lang=</c> 覆盖值（为空表示未覆盖）。</summary>
	public static string? CliOverrideLanguageCode { get; private set; }

	/// <summary>启动时实际解析并生效的语言包代码。</summary>
	public static string ActiveLanguageCode { get; private set; } = DefaultLanguageCode;

	/// <summary>当前生效语言包的元数据。</summary>
	public static LanguagePackInfo ActivePack { get; private set; } = DefaultEnglishInfo;

	/// <summary>当前生效的 <see cref="CultureInfo"/>。</summary>
	public static CultureInfo ActiveCulture { get; private set; } = CultureInfo.GetCultureInfo("en-US");

	/// <summary>程序内置语言包目录（<c>&lt;AppDir&gt;\Languages</c>）。</summary>
	public static string? AppLanguagesDirectory { get; private set; }

	/// <summary>用户自定义语言包目录（<c>&lt;LocalAppData&gt;\...\Languages</c>）。</summary>
	public static string? UserLanguagesDirectory { get; private set; }

	/// <summary>最近一次加载语言包期间收集的英文警告（供日志系统启用后落盘）。</summary>
	public static IReadOnlyList<string> LoadWarnings => loadWarnings;

	private sealed class ParsedLanguagePack {
		public required string Code { get; init; }
		public required string NativeName { get; init; }
		public required string EnglishName { get; init; }
		public required string Culture { get; init; }
		public required string Fallback { get; init; }
		public required string Author { get; init; }
		public required string Version { get; init; }
		public string? FilePath { get; init; }
		public bool IsBuiltIn { get; init; }
		public required Dictionary<string, string> Strings { get; init; }
	}

	/// <summary>
	/// 从启动命令行参数中提取 <c>--lang=code</c> 或 <c>--lang code</c> 调试覆盖参数。
	/// </summary>
	public static string? ExtractLanguageOverrideFromArgs(IReadOnlyList<string>? args) {
		if (args is null || args.Count == 0) {
			return null;
		}

		for (int i = 0; i < args.Count; i++) {
			string raw = (args[i] ?? string.Empty).Trim().Trim('"');
			if (raw.StartsWith("--lang=", StringComparison.OrdinalIgnoreCase)) {
				string val = raw[7..].Trim().Trim('"');
				if (val.Length > 0) {
					return val;
				}
			} else if (string.Equals(raw, "--lang", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count) {
				string next = (args[i + 1] ?? string.Empty).Trim().Trim('"');
				if (next.Length > 0 && !next.StartsWith("--", StringComparison.Ordinal)) {
					return next;
				}
			}
		}

		return null;
	}

	/// <summary>
	/// 在启动期（创建任何窗口之前）初始化语言包与活动文化。
	/// </summary>
	public static void Initialize(
		string? appBaseDirectory,
		string? userDataDirectory,
		string? configuredLanguageCode,
		string? cliOverrideCode = null,
		CultureInfo? systemCultureOverride = null
	) {
		loadWarnings.Clear();

		AppLanguagesDirectory = string.IsNullOrWhiteSpace(appBaseDirectory)
			? null
			: Path.Combine(appBaseDirectory, LanguagesFolderName);
		UserLanguagesDirectory = string.IsNullOrWhiteSpace(userDataDirectory)
			? null
			: Path.Combine(userDataDirectory, LanguagesFolderName);

		ConfiguredLanguageCode = NormalizeCodeOrDefault(configuredLanguageCode);
		CliOverrideLanguageCode = string.IsNullOrWhiteSpace(cliOverrideCode) ? null : cliOverrideCode.Trim();

		string requestedCode = !string.IsNullOrWhiteSpace(CliOverrideLanguageCode)
			? CliOverrideLanguageCode
			: ConfiguredLanguageCode;

		Dictionary<string, ParsedLanguagePack> packs = LoadAllPacks(AppLanguagesDirectory, UserLanguagesDirectory, loadWarnings);
		int baselineCount = packs.TryGetValue(DefaultLanguageCode, out ParsedLanguagePack? enPack) ? enPack.Strings.Count : 0;

		string resolvedCode = ResolveLanguageCode(requestedCode, packs, systemCultureOverride ?? CultureInfo.InstalledUICulture);
		if (!packs.ContainsKey(resolvedCode)) {
			if (!string.Equals(resolvedCode, DefaultLanguageCode, StringComparison.OrdinalIgnoreCase)) {
				loadWarnings.Add($"Requested language pack '{requestedCode}' was not found; falling back to '{DefaultLanguageCode}'.");
			}
			resolvedCode = DefaultLanguageCode;
		}

		Dictionary<string, string> merged = BuildMergedStringTable(resolvedCode, packs);
		activeStrings = merged.ToFrozenDictionary(StringComparer.Ordinal);
		ActiveLanguageCode = resolvedCode;

		if (packs.TryGetValue(resolvedCode, out ParsedLanguagePack? activeParsed)) {
			ActivePack = ToDescriptor(activeParsed, baselineCount);
			ActiveCulture = ResolveCultureInfo(activeParsed.Culture, resolvedCode);
		} else {
			ActivePack = DefaultEnglishInfo;
			ActiveCulture = CultureInfo.GetCultureInfo("en-US");
		}
	}

	/// <summary>
	/// 扫描内置嵌入资源、程序目录与用户目录，返回全部可用语言包清单（按代码与名称稳定排序）。
	/// </summary>
	public static IReadOnlyList<LanguagePackInfo> DiscoverAvailableLanguages(
		string? appBaseDirectory = null,
		string? userDataDirectory = null
	) {
		string? appDir = !string.IsNullOrWhiteSpace(appBaseDirectory)
			? Path.Combine(appBaseDirectory, LanguagesFolderName)
			: AppLanguagesDirectory;
		string? userDir = !string.IsNullOrWhiteSpace(userDataDirectory)
			? Path.Combine(userDataDirectory, LanguagesFolderName)
			: UserLanguagesDirectory;

		Dictionary<string, ParsedLanguagePack> packs = LoadAllPacks(appDir, userDir, warnings: null);
		int baselineCount = packs.TryGetValue(DefaultLanguageCode, out ParsedLanguagePack? enPack) ? enPack.Strings.Count : 0;

		List<LanguagePackInfo> list = new(packs.Count);
		foreach (ParsedLanguagePack pack in packs.Values) {
			list.Add(ToDescriptor(pack, baselineCount));
		}

		list.Sort(static (a, b) => {
			if (string.Equals(a.Code, DefaultLanguageCode, StringComparison.OrdinalIgnoreCase)) {
				return -1;
			}
			if (string.Equals(b.Code, DefaultLanguageCode, StringComparison.OrdinalIgnoreCase)) {
				return 1;
			}
			return StringComparer.OrdinalIgnoreCase.Compare(a.Code, b.Code);
		});

		return list;
	}

	/// <summary>
	/// 判断目标语言代码对应的语言包是否与当前生效语言包不同（供设置页决定是否提示重启）。
	/// </summary>
	public static bool RequiresRestartForCode(string? candidateConfiguredCode, CultureInfo? systemCultureOverride = null) {
		string normalized = NormalizeCodeOrDefault(candidateConfiguredCode);
		Dictionary<string, ParsedLanguagePack> packs = LoadAllPacks(AppLanguagesDirectory, UserLanguagesDirectory, warnings: null);
		string resolved = ResolveLanguageCode(normalized, packs, systemCultureOverride ?? CultureInfo.InstalledUICulture);
		if (!packs.ContainsKey(resolved)) {
			resolved = DefaultLanguageCode;
		}
		return !string.Equals(resolved, ActiveLanguageCode, StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>O(1) 获取本地化字符串；缺失时回退到编译期英文默认值。</summary>
	public static string Get(string key, string fallback) {
		if (string.IsNullOrEmpty(key)) {
			return fallback;
		}
		return activeStrings.TryGetValue(key, out string? value) && value.Length > 0
			? value
			: fallback;
	}

	/// <summary>尝试按动态键查找本地化字符串（供枚举显示服务等使用）。</summary>
	public static bool TryGet(string key, out string value) {
		if (!string.IsNullOrEmpty(key)
			&& activeStrings.TryGetValue(key, out string? found)
			&& found.Length > 0) {
			value = found;
			return true;
		}
		value = string.Empty;
		return false;
	}

	/// <summary>
	/// 安全格式化本地化模板字符串；若第三方翻译占位符写错（如 <c>{2}</c> 越界），自动降级使用英文模板防崩溃。
	/// </summary>
	public static string Format(string key, string fallbackTemplate, params object?[] args) {
		string template = Get(key, fallbackTemplate);
		try {
			return string.Format(ActiveCulture, template, args);
		} catch (FormatException) {
			try {
				return string.Format(ActiveCulture, fallbackTemplate, args);
			} catch (FormatException) {
				return fallbackTemplate;
			}
		}
	}

	/// <summary>
	/// 安全格式化已由 <see cref="AppStrings"/> 解析出的模板文本；若翻译占位符异常则回退原文本防崩溃。
	/// </summary>
	public static string FormatText(string template, params object?[] args) {
		if (string.IsNullOrEmpty(template) || args.Length == 0) {
			return template;
		}
		try {
			return string.Format(ActiveCulture, template, args);
		} catch (FormatException) {
			return template;
		}
	}

	public static string NormalizeCodeOrDefault(string? raw) {
		if (string.IsNullOrWhiteSpace(raw)) {
			return DefaultLanguageCode;
		}
		string trimmed = raw.Trim();
		if (string.Equals(trimmed, SystemLanguageCode, StringComparison.OrdinalIgnoreCase)) {
			return SystemLanguageCode;
		}
		return trimmed;
	}

	private static Dictionary<string, ParsedLanguagePack> LoadAllPacks(
		string? appLanguagesDir,
		string? userLanguagesDir,
		List<string>? warnings
	) {
		Dictionary<string, ParsedLanguagePack> packs = new(StringComparer.OrdinalIgnoreCase);

		// 1. 内置嵌入 JSON 兜底（防止外部 Languages 目录被误删导致启动失败）
		Assembly asm = typeof(LocalizationManager).Assembly;
		foreach (string resourceName in asm.GetManifestResourceNames()) {
			if (!resourceName.StartsWith(EmbeddedResourcePrefix, StringComparison.OrdinalIgnoreCase)
				|| !resourceName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) {
				continue;
			}
			string fileStem = resourceName[EmbeddedResourcePrefix.Length..^5];
			using Stream? stream = asm.GetManifestResourceStream(resourceName);
			if (stream is null) {
				continue;
			}
			if (TryParsePackStream(stream, defaultCode: fileStem, filePath: null, isBuiltIn: true, warnings, out ParsedLanguagePack? parsed)
				&& parsed is not null) {
				packs[parsed.Code] = parsed;
			}
		}

		// 2. 程序目录 Languages\*.json（覆盖同名内置资源，允许直接修改或新增社区语言包）
		LoadPacksFromDirectory(appLanguagesDir, isBuiltInDirectory: true, packs, warnings);

		// 3. 用户数据目录 Languages\*.json（最高优先级，跨版本升级不丢失）
		LoadPacksFromDirectory(userLanguagesDir, isBuiltInDirectory: false, packs, warnings);

		return packs;
	}

	private static void LoadPacksFromDirectory(
		string? directoryPath,
		bool isBuiltInDirectory,
		Dictionary<string, ParsedLanguagePack> target,
		List<string>? warnings
	) {
		if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath)) {
			return;
		}

		string[] files;
		try {
			files = Directory.GetFiles(directoryPath, "*.json", SearchOption.TopDirectoryOnly);
		} catch (Exception ex) {
			warnings?.Add($"Failed to enumerate language directory '{directoryPath}': {ex.Message}");
			return;
		}

		Array.Sort(files, StringComparer.OrdinalIgnoreCase);
		foreach (string file in files) {
			string fileStem = Path.GetFileNameWithoutExtension(file);
			if (string.IsNullOrWhiteSpace(fileStem)) {
				continue;
			}
			try {
				using FileStream stream = new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
				if (TryParsePackStream(stream, defaultCode: fileStem, filePath: file, isBuiltIn: isBuiltInDirectory, warnings, out ParsedLanguagePack? parsed)
					&& parsed is not null) {
					target[parsed.Code] = parsed;
				}
			} catch (Exception ex) {
				warnings?.Add($"Failed to read language pack '{file}': {ex.Message}");
			}
		}
	}

	private static bool TryParsePackStream(
		Stream stream,
		string defaultCode,
		string? filePath,
		bool isBuiltIn,
		List<string>? warnings,
		out ParsedLanguagePack? pack
	) {
		pack = null;
		try {
			using JsonDocument doc = JsonDocument.Parse(stream, LenientJsonOptions);
			if (doc.RootElement.ValueKind != JsonValueKind.Object) {
				warnings?.Add($"Language pack '{filePath ?? defaultCode}' root JSON element is not an object.");
				return false;
			}

			string code = defaultCode;
			string nativeName = defaultCode;
			string englishName = defaultCode;
			string culture = defaultCode;
			string fallback = DefaultLanguageCode;
			string author = string.Empty;
			string version = "1.0";

			if (doc.RootElement.TryGetProperty("$meta", out JsonElement meta) && meta.ValueKind == JsonValueKind.Object) {
				code = ReadOptionalString(meta, "code") ?? code;
				nativeName = ReadOptionalString(meta, "nativeName") ?? code;
				englishName = ReadOptionalString(meta, "englishName") ?? nativeName;
				culture = ReadOptionalString(meta, "culture") ?? code;
				fallback = ReadOptionalString(meta, "fallback") ?? DefaultLanguageCode;
				author = ReadOptionalString(meta, "author") ?? string.Empty;
				version = ReadOptionalString(meta, "version") ?? "1.0";
			}

			Dictionary<string, string> strings = new(StringComparer.Ordinal);
			if (doc.RootElement.TryGetProperty("strings", out JsonElement strObj) && strObj.ValueKind == JsonValueKind.Object) {
				foreach (JsonProperty prop in strObj.EnumerateObject()) {
					if (prop.Value.ValueKind == JsonValueKind.String) {
						string? val = prop.Value.GetString();
						if (!string.IsNullOrEmpty(val)) {
							strings[prop.Name] = val;
						}
					}
				}
			}

			if (strings.Count == 0) {
				warnings?.Add($"Language pack '{filePath ?? defaultCode}' contains no string entries; skipping.");
				return false;
			}

			pack = new ParsedLanguagePack {
				Code = code,
				NativeName = nativeName,
				EnglishName = englishName,
				Culture = culture,
				Fallback = fallback,
				Author = author,
				Version = version,
				FilePath = filePath,
				IsBuiltIn = isBuiltIn,
				Strings = strings,
			};
			return true;
		} catch (Exception ex) {
			warnings?.Add($"Invalid JSON in language pack '{filePath ?? defaultCode}': {ex.Message}");
			return false;
		}
	}

	private static string? ReadOptionalString(JsonElement obj, string propertyName) {
		if (obj.TryGetProperty(propertyName, out JsonElement elem) && elem.ValueKind == JsonValueKind.String) {
			string? raw = elem.GetString()?.Trim();
			return string.IsNullOrEmpty(raw) ? null : raw;
		}
		return null;
	}

	private static string ResolveLanguageCode(
		string requestedCode,
		Dictionary<string, ParsedLanguagePack> packs,
		CultureInfo systemCulture
	) {
		if (string.Equals(requestedCode, SystemLanguageCode, StringComparison.OrdinalIgnoreCase)) {
			return MatchCultureToPack(systemCulture, packs);
		}

		if (packs.ContainsKey(requestedCode)) {
			return packs[requestedCode].Code;
		}

		// 允许按 culture 别名匹配（例如命令行传入 --lang=zh-CN 自动命中 zh-Hans）
		try {
			CultureInfo probe = CultureInfo.GetCultureInfo(requestedCode);
			return MatchCultureToPack(probe, packs);
		} catch (CultureNotFoundException) {
			return DefaultLanguageCode;
		}
	}

	private static string MatchCultureToPack(CultureInfo culture, Dictionary<string, ParsedLanguagePack> packs) {
		// 1. 沿父文化链精确匹配 pack.Code 或 pack.Culture（如 zh-CN -> zh-Hans -> zh）
		CultureInfo current = culture;
		for (int depth = 0; depth < 4 && !string.IsNullOrEmpty(current.Name); depth++) {
			if (packs.TryGetValue(current.Name, out ParsedLanguagePack? direct)) {
				return direct.Code;
			}
			foreach (ParsedLanguagePack candidate in packs.Values) {
				if (string.Equals(candidate.Culture, current.Name, StringComparison.OrdinalIgnoreCase)) {
					return candidate.Code;
				}
			}
			if (Equals(current.Parent, current) || string.IsNullOrEmpty(current.Parent.Name)) {
				break;
			}
			current = current.Parent;
		}

		// 2. 两位 ISO 语言前缀回退（如 zh-SG -> zh-Hans，en-GB -> en）
		string twoLetter = culture.TwoLetterISOLanguageName;
		if (!string.IsNullOrEmpty(twoLetter)) {
			if (packs.TryGetValue(twoLetter, out ParsedLanguagePack? isoDirect)) {
				return isoDirect.Code;
			}
			foreach (ParsedLanguagePack candidate in packs.Values) {
				if (candidate.Code.StartsWith($"{twoLetter}-", StringComparison.OrdinalIgnoreCase)
					|| candidate.Culture.StartsWith($"{twoLetter}-", StringComparison.OrdinalIgnoreCase)) {
					return candidate.Code;
				}
			}
		}

		return DefaultLanguageCode;
	}

	private static Dictionary<string, string> BuildMergedStringTable(
		string targetCode,
		Dictionary<string, ParsedLanguagePack> packs
	) {
		// 收集回退链：[en, ..., fallback, targetCode]，从底层依次覆盖
		List<string> chain = [];
		HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);

		string? cursor = targetCode;
		for (int depth = 0; depth < 5 && !string.IsNullOrWhiteSpace(cursor); depth++) {
			if (!visited.Add(cursor)) {
				break;
			}
			chain.Add(cursor);
			if (packs.TryGetValue(cursor, out ParsedLanguagePack? pack)
				&& !string.Equals(pack.Fallback, cursor, StringComparison.OrdinalIgnoreCase)) {
				cursor = pack.Fallback;
			} else {
				break;
			}
		}

		if (visited.Add(DefaultLanguageCode)) {
			chain.Add(DefaultLanguageCode);
		}

		chain.Reverse();

		Dictionary<string, string> merged = new(StringComparer.Ordinal);
		foreach (string code in chain) {
			if (!packs.TryGetValue(code, out ParsedLanguagePack? pack)) {
				continue;
			}
			foreach (KeyValuePair<string, string> kv in pack.Strings) {
				merged[kv.Key] = kv.Value;
			}
		}

		return merged;
	}

	private static CultureInfo ResolveCultureInfo(string packCulture, string packCode) {
		try {
			return CultureInfo.GetCultureInfo(packCulture);
		} catch (CultureNotFoundException) {
			try {
				return CultureInfo.GetCultureInfo(packCode);
			} catch (CultureNotFoundException) {
				return CultureInfo.GetCultureInfo("en-US");
			}
		}
	}

	private static LanguagePackInfo ToDescriptor(ParsedLanguagePack pack, int baselineCount) => new(
		Code: pack.Code,
		NativeName: pack.NativeName,
		EnglishName: pack.EnglishName,
		Culture: pack.Culture,
		Fallback: pack.Fallback,
		Author: pack.Author,
		Version: pack.Version,
		FilePath: pack.FilePath,
		IsBuiltIn: pack.IsBuiltIn,
		TranslatedCount: pack.Strings.Count,
		TotalBaselineCount: Math.Max(baselineCount, pack.Strings.Count)
	);
}
