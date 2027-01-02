using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimpleFileExplorer.Framework.Services;

public enum SyntaxTokenKind : byte {
	Plain = 0,
	Comment = 1,
	Keyword = 2,
	ControlKeyword = 3,
	Type = 4,
	Function = 5,
	String = 6,
	Number = 7,
	Attribute = 8,
	Preprocessor = 9,
	Operator = 10,
	DiffAdded = 11,
	DiffDeleted = 12,
	Warning = 13,
}

public readonly record struct SyntaxSpan(int Start, int Length, SyntaxTokenKind Kind);

public readonly record struct SyntaxLineSlice(int StartOffset, int Length);

public readonly record struct SyntaxLineState(byte StateKind, byte SubGrammarIndex);

public enum SyntaxBlockStateKind : byte {
	Normal = 0,
	BlockComment = 1,
	MultiLineStringDouble = 2,
	MultiLineStringSingle = 3,
	MultiLineBacktick = 4,
	TripleDoubleQuoteString = 5,
	TripleSingleQuoteString = 6,
	VerbatimDoubleQuoteString = 7,
	XmlComment = 8,
	XmlTag = 9,
	XmlCData = 10,
	MarkdownFence = 11,
	InnoCodeSection = 12,
	CppRawString = 13,
}

[Flags]
public enum SyntaxGrammarFlags : ushort {
	None = 0,
	CaseInsensitiveKeywords = 1 << 0,
	SlashSlashComment = 1 << 1,
	HashComment = 1 << 2,
	DashDashComment = 1 << 3,
	SemicolonComment = 1 << 4,
	RemComment = 1 << 5,
	SlashStarComment = 1 << 6,
	AngleHashComment = 1 << 7,
	ParenStarComment = 1 << 8,
	XmlStyleComment = 1 << 9,
	DoubleQuoteString = 1 << 10,
	SingleQuoteString = 1 << 11,
	BacktickString = 1 << 12,
	TripleQuoteString = 1 << 13,
	VerbatimAtString = 1 << 14,
	PreprocessorHash = 1 << 15,
}

public enum SyntaxSpecialMode : byte {
	Standard = 0,
	Xml = 1,
	Html = 2,
	Json = 3,
	Yaml = 4,
	Toml = 5,
	Ini = 6,
	InnoSetup = 7,
	Markdown = 8,
	Diff = 9,
	Log = 10,
	Csv = 11,
	Batch = 12,
	PowerShell = 13,
	Dockerfile = 14,
	Css = 15,
	Asm = 16,
}

public sealed class SyntaxGrammarDefinition {
	public required string Id { get; init; }
	public required string DisplayName { get; init; }
	public required string ShortLabel { get; init; }
	public string[] Extensions { get; init; } = [];
	public string[] ExactFileNames { get; init; } = [];
	public string[] FileNamePrefixes { get; init; } = [];
	public string[] Aliases { get; init; } = [];
	public SyntaxGrammarFlags Flags { get; init; } = SyntaxGrammarFlags.None;
	public SyntaxSpecialMode SpecialMode { get; init; } = SyntaxSpecialMode.Standard;
	public string[] Keywords { get; init; } = [];
	public string[] ControlKeywords { get; init; } = [];
	public string[] BuiltInTypes { get; init; } = [];
	public string[] BuiltInFunctions { get; init; } = [];
	public char IdentifierExtraChars { get; init; } = '_';
	public bool AllowDashInIdentifier { get; init; }
	public bool AllowDollarVariable { get; init; }
	public bool AllowAtAttribute { get; init; }
	public bool AllowSquareAttribute { get; init; }
	public bool HighlightFunctionCalls { get; init; } = true;
	public bool HighlightPascalCaseTypes { get; init; }
	public bool AllowSingleQuoteCharOnly { get; init; }
	public bool HasCppRawString { get; init; }
	public bool HasPercentSingleComment { get; init; }
	public bool HasQuoteApostropheComment { get; init; }
	public bool HasLuaLongBracket { get; init; }
	public bool IsCustomPluginGrammar { get; init; }

	internal byte RegistryIndex { get; set; }
	internal FrozenSet<string> KeywordSet { get; private set; } = FrozenSet<string>.Empty;
	internal FrozenSet<string> ControlKeywordSet { get; private set; } = FrozenSet<string>.Empty;
	internal FrozenSet<string> TypeSet { get; private set; } = FrozenSet<string>.Empty;
	internal FrozenSet<string> FunctionSet { get; private set; } = FrozenSet<string>.Empty;

	internal void CompileSets() {
		StringComparer comparer = (Flags & SyntaxGrammarFlags.CaseInsensitiveKeywords) != 0
			? StringComparer.OrdinalIgnoreCase
			: StringComparer.Ordinal;
		KeywordSet = Keywords.Length > 0 ? Keywords.ToFrozenSet(comparer) : FrozenSet<string>.Empty;
		ControlKeywordSet = ControlKeywords.Length > 0 ? ControlKeywords.ToFrozenSet(comparer) : FrozenSet<string>.Empty;
		TypeSet = BuiltInTypes.Length > 0 ? BuiltInTypes.ToFrozenSet(comparer) : FrozenSet<string>.Empty;
		FunctionSet = BuiltInFunctions.Length > 0 ? BuiltInFunctions.ToFrozenSet(comparer) : FrozenSet<string>.Empty;
	}
}

public sealed class SyntaxGrammarJsonDto {
	[JsonPropertyName("id")]
	public string Id { get; set; } = string.Empty;

	[JsonPropertyName("displayName")]
	public string? DisplayName { get; set; }

	[JsonPropertyName("shortLabel")]
	public string? ShortLabel { get; set; }

	[JsonPropertyName("extensions")]
	public string[]? Extensions { get; set; }

	[JsonPropertyName("fileNames")]
	public string[]? FileNames { get; set; }

	[JsonPropertyName("fileNamePrefixes")]
	public string[]? FileNamePrefixes { get; set; }

	[JsonPropertyName("aliases")]
	public string[]? Aliases { get; set; }

	[JsonPropertyName("caseInsensitive")]
	public bool CaseInsensitive { get; set; }

	[JsonPropertyName("comments")]
	public string[]? Comments { get; set; }

	[JsonPropertyName("strings")]
	public string[]? Strings { get; set; }

	[JsonPropertyName("preprocessorHash")]
	public bool PreprocessorHash { get; set; }

	[JsonPropertyName("keywords")]
	public string[]? Keywords { get; set; }

	[JsonPropertyName("controlKeywords")]
	public string[]? ControlKeywords { get; set; }

	[JsonPropertyName("types")]
	public string[]? Types { get; set; }

	[JsonPropertyName("functions")]
	public string[]? Functions { get; set; }

	[JsonPropertyName("highlightFunctionCalls")]
	public bool HighlightFunctionCalls { get; set; } = true;

	[JsonPropertyName("highlightPascalCaseTypes")]
	public bool HighlightPascalCaseTypes { get; set; }
}

public sealed class SyntaxDocumentModel {
	public const int MaxHighlightCharsPerLine = 4096;

	private readonly string text;
	private readonly SyntaxGrammarDefinition grammar;
	private readonly SyntaxLineSlice[] lines;
	private readonly SyntaxLineState[] startStates;
	private readonly SyntaxHighlightingEngine engine;

	public string Text => text;
	public SyntaxGrammarDefinition Grammar => grammar;
	public int LineCount => lines.Length;
	public int MaxLineLength { get; }

	internal SyntaxDocumentModel(
		string text,
		SyntaxGrammarDefinition grammar,
		SyntaxLineSlice[] lines,
		SyntaxLineState[] startStates,
		int maxLineLength,
		SyntaxHighlightingEngine engine
	) {
		this.text = text;
		this.grammar = grammar;
		this.lines = lines;
		this.startStates = startStates;
		MaxLineLength = maxLineLength;
		this.engine = engine;
	}

	public SyntaxLineSlice GetLineSlice(int lineIndex) => lines[lineIndex];

	public SyntaxLineState GetLineStartState(int lineIndex) => startStates[lineIndex];

	public ReadOnlySpan<char> GetLineSpan(int lineIndex) {
		SyntaxLineSlice slice = lines[lineIndex];
		return slice.Length == 0 ? ReadOnlySpan<char>.Empty : text.AsSpan(slice.StartOffset, slice.Length);
	}

	public int FindLineIndexByCharOffset(int charOffset) {
		if (lines.Length <= 1 || charOffset <= 0) {
			return 0;
		}
		if (charOffset >= text.Length) {
			return lines.Length - 1;
		}
		int low = 0;
		int high = lines.Length - 1;
		while (low <= high) {
			int mid = low + ((high - low) >> 1);
			int start = lines[mid].StartOffset;
			int end = start + lines[mid].Length;
			if (charOffset < start) {
				high = mid - 1;
			} else if (mid + 1 < lines.Length && charOffset >= lines[mid + 1].StartOffset) {
				low = mid + 1;
			} else if (charOffset > end && mid + 1 < lines.Length) {
				low = mid + 1;
			} else {
				return mid;
			}
		}
		return Math.Clamp(low, 0, lines.Length - 1);
	}

	public void TokenizeLine(int lineIndex, List<SyntaxSpan> destination) {
		destination.Clear();
		if ((uint)lineIndex >= (uint)lines.Length) {
			return;
		}
		SyntaxLineSlice slice = lines[lineIndex];
		if (slice.Length == 0) {
			return;
		}
		ReadOnlySpan<char> fullLine = text.AsSpan(slice.StartOffset, slice.Length);
		SyntaxLineState state = startStates[lineIndex];
		engine.TokenizeLineInternal(fullLine, grammar, state, destination);
	}
}

/// <summary>
/// 高性能表驱动多语言词法高亮引擎：
/// - 预索引阶段仅保存每行切片与 2 字节跨行状态（20 万行约 1.6 MB，< 100 ms）；
/// - 渲染阶段按需词法着色当前可见视口行；
/// - 单行超过 4,096 字符自动熔断词法扫描，免疫单行压缩 JS/JSON 性能炸弹；
/// - 支持运行时通过 JSON 注册自定义语法（M27 轻量层插件接口）。
/// </summary>
public sealed class SyntaxHighlightingEngine {
	public static SyntaxHighlightingEngine Instance { get; } = new();

	private static readonly JsonSerializerOptions GrammarJsonOptions = new() {
		PropertyNameCaseInsensitive = true,
		ReadCommentHandling = JsonCommentHandling.Skip,
		AllowTrailingCommas = true,
	};

	private readonly object syncRoot = new();
	private readonly List<SyntaxGrammarDefinition> grammarsByIndex = [];
	private readonly ConcurrentDictionary<string, SyntaxGrammarDefinition> byIdOrAlias = new(StringComparer.OrdinalIgnoreCase);
	private readonly ConcurrentDictionary<string, SyntaxGrammarDefinition> byExtension = new(StringComparer.OrdinalIgnoreCase);
	private readonly ConcurrentDictionary<string, SyntaxGrammarDefinition> byExactFileName = new(StringComparer.OrdinalIgnoreCase);
	private readonly List<(string Prefix, SyntaxGrammarDefinition Grammar)> byFileNamePrefix = [];

	private SyntaxGrammarDefinition plainTextGrammar = null!;
	private SyntaxGrammarDefinition pascalFallbackGrammar = null!;

	private SyntaxHighlightingEngine() {
		List<SyntaxGrammarDefinition> builtIns = BuiltInSyntaxGrammars.CreateAll();
		foreach (SyntaxGrammarDefinition def in builtIns) {
			RegisterGrammarCore(def, overwriteExisting: true);
		}
		plainTextGrammar = ResolveLanguageByIdOrAlias("plaintext");
		pascalFallbackGrammar = ResolveLanguageByIdOrAlias("innosetup");
	}

	public IReadOnlyList<SyntaxGrammarDefinition> GetAllGrammars() {
		lock (syncRoot) {
			return [.. grammarsByIndex];
		}
	}

	public SyntaxGrammarDefinition PlainTextGrammar => plainTextGrammar;

	public void TokenizeSingleLine(ReadOnlySpan<char> line, SyntaxGrammarDefinition grammar, List<SyntaxSpan> destination) =>
		TokenizeLineInternal(line, grammar, default, destination);

	public SyntaxGrammarDefinition RegisterCustomGrammar(SyntaxGrammarDefinition definition) {
		ArgumentNullException.ThrowIfNull(definition);
		if (string.IsNullOrWhiteSpace(definition.Id)) {
			throw new ArgumentException("Grammar Id cannot be empty.", nameof(definition));
		}
		lock (syncRoot) {
			RegisterGrammarCore(definition, overwriteExisting: true);
		}
		return definition;
	}

	public SyntaxGrammarDefinition RegisterCustomGrammarFromJson(string json) {
		if (string.IsNullOrWhiteSpace(json)) {
			throw new ArgumentException("Grammar JSON cannot be empty.", nameof(json));
		}
		SyntaxGrammarJsonDto? dto = JsonSerializer.Deserialize<SyntaxGrammarJsonDto>(json, GrammarJsonOptions)
			?? throw new InvalidOperationException("Failed to deserialize grammar JSON definition.");
		if (string.IsNullOrWhiteSpace(dto.Id)) {
			throw new InvalidOperationException("Grammar JSON is missing required 'id' field.");
		}

		SyntaxGrammarFlags flags = SyntaxGrammarFlags.None;
		if (dto.CaseInsensitive) {
			flags |= SyntaxGrammarFlags.CaseInsensitiveKeywords;
		}
		if (dto.PreprocessorHash) {
			flags |= SyntaxGrammarFlags.PreprocessorHash;
		}
		if (dto.Comments is not null) {
			foreach (string c in dto.Comments) {
				flags |= c.Trim().ToLowerInvariant() switch {
					"//" => SyntaxGrammarFlags.SlashSlashComment,
					"#" => SyntaxGrammarFlags.HashComment,
					"--" => SyntaxGrammarFlags.DashDashComment,
					";" => SyntaxGrammarFlags.SemicolonComment,
					"rem" => SyntaxGrammarFlags.RemComment,
					"/*" => SyntaxGrammarFlags.SlashStarComment,
					"<#" => SyntaxGrammarFlags.AngleHashComment,
					"(*" => SyntaxGrammarFlags.ParenStarComment,
					"<!--" => SyntaxGrammarFlags.XmlStyleComment,
					_ => SyntaxGrammarFlags.None,
				};
			}
		}
		if (dto.Strings is not null) {
			foreach (string s in dto.Strings) {
				flags |= s.Trim().ToLowerInvariant() switch {
					"\"" => SyntaxGrammarFlags.DoubleQuoteString,
					"'" => SyntaxGrammarFlags.SingleQuoteString,
					"`" => SyntaxGrammarFlags.BacktickString,
					"\"\"\"" => SyntaxGrammarFlags.TripleQuoteString,
					"@\"" => SyntaxGrammarFlags.VerbatimAtString,
					_ => SyntaxGrammarFlags.None,
				};
			}
		} else {
			flags |= SyntaxGrammarFlags.DoubleQuoteString | SyntaxGrammarFlags.SingleQuoteString;
		}

		string trimmedId = dto.Id.Trim();
		SyntaxGrammarDefinition def = new() {
			Id = trimmedId,
			DisplayName = string.IsNullOrWhiteSpace(dto.DisplayName) ? trimmedId : dto.DisplayName.Trim(),
			ShortLabel = string.IsNullOrWhiteSpace(dto.ShortLabel) ? trimmedId : dto.ShortLabel.Trim(),
			Extensions = dto.Extensions ?? [],
			ExactFileNames = dto.FileNames ?? [],
			FileNamePrefixes = dto.FileNamePrefixes ?? [],
			Aliases = dto.Aliases ?? [],
			Flags = flags,
			SpecialMode = SyntaxSpecialMode.Standard,
			Keywords = dto.Keywords ?? [],
			ControlKeywords = dto.ControlKeywords ?? [],
			BuiltInTypes = dto.Types ?? [],
			BuiltInFunctions = dto.Functions ?? [],
			HighlightFunctionCalls = dto.HighlightFunctionCalls,
			HighlightPascalCaseTypes = dto.HighlightPascalCaseTypes,
			IsCustomPluginGrammar = true,
		};

		return RegisterCustomGrammar(def);
	}

	public bool UnregisterCustomGrammar(string grammarId) {
		if (string.IsNullOrWhiteSpace(grammarId)) {
			return false;
		}
		string key = grammarId.Trim();
		lock (syncRoot) {
			int removeIdx = -1;
			for (int i = 0; i < grammarsByIndex.Count; i++) {
				SyntaxGrammarDefinition g = grammarsByIndex[i];
				if (g.Id.Equals(key, StringComparison.OrdinalIgnoreCase)) {
					if (!g.IsCustomPluginGrammar) {
						return false;
					}
					removeIdx = i;
					break;
				}
			}
			if (removeIdx < 0) {
				return false;
			}

			grammarsByIndex.RemoveAt(removeIdx);
			byIdOrAlias.Clear();
			byExtension.Clear();
			byExactFileName.Clear();
			byFileNamePrefix.Clear();

			// 先重新索引内置语法，再索引剩余自定义语法，保证卸载后自动恢复被覆盖的内置后缀映射
			for (int pass = 0; pass < 2; pass++) {
				bool wantCustom = pass == 1;
				for (int i = 0; i < grammarsByIndex.Count; i++) {
					SyntaxGrammarDefinition g = grammarsByIndex[i];
					if (g.IsCustomPluginGrammar != wantCustom) {
						continue;
					}
					g.RegistryIndex = (byte)i;
					IndexGrammarMappingsLocked(g);
				}
			}
			plainTextGrammar = ResolveLanguageByIdOrAlias("plaintext");
			pascalFallbackGrammar = ResolveLanguageByIdOrAlias("innosetup");
			return true;
		}
	}

	private void IndexGrammarMappingsLocked(SyntaxGrammarDefinition def) {
		byIdOrAlias[def.Id] = def;
		foreach (string alias in def.Aliases) {
			if (!string.IsNullOrWhiteSpace(alias)) {
				byIdOrAlias[alias.Trim()] = def;
			}
		}
		foreach (string ext in def.Extensions) {
			if (!string.IsNullOrWhiteSpace(ext)) {
				string normalizedExt = ext.StartsWith('.') ? ext : "." + ext;
				byExtension[normalizedExt] = def;
			}
		}
		foreach (string fn in def.ExactFileNames) {
			if (!string.IsNullOrWhiteSpace(fn)) {
				byExactFileName[fn.Trim()] = def;
			}
		}
		foreach (string prefix in def.FileNamePrefixes) {
			if (!string.IsNullOrWhiteSpace(prefix)) {
				string p = prefix.Trim();
				byFileNamePrefix.RemoveAll(item => item.Prefix.Equals(p, StringComparison.OrdinalIgnoreCase));
				byFileNamePrefix.Add((p, def));
			}
		}
	}

	private void RegisterGrammarCore(SyntaxGrammarDefinition def, bool overwriteExisting) {
		def.CompileSets();
		if (byIdOrAlias.TryGetValue(def.Id, out SyntaxGrammarDefinition? existing) && existing.Id.Equals(def.Id, StringComparison.OrdinalIgnoreCase)) {
			if (!overwriteExisting) {
				return;
			}
			def.RegistryIndex = existing.RegistryIndex;
			grammarsByIndex[existing.RegistryIndex] = def;
		} else {
			if (grammarsByIndex.Count >= 254) {
				throw new InvalidOperationException("Maximum grammar registration limit (254) reached.");
			}
			def.RegistryIndex = (byte)grammarsByIndex.Count;
			grammarsByIndex.Add(def);
		}

		IndexGrammarMappingsLocked(def);
	}

	public SyntaxGrammarDefinition ResolveLanguageByIdOrAlias(string? idOrAlias) {
		if (string.IsNullOrWhiteSpace(idOrAlias)) {
			return plainTextGrammar;
		}
		string key = idOrAlias.Trim();
		if (byIdOrAlias.TryGetValue(key, out SyntaxGrammarDefinition? g)) {
			return g;
		}
		if (key.StartsWith('.')) {
			if (byExtension.TryGetValue(key, out SyntaxGrammarDefinition? byExt)) {
				return byExt;
			}
		} else if (byExtension.TryGetValue("." + key, out SyntaxGrammarDefinition? byExtNoDot)) {
			return byExtNoDot;
		}
		return plainTextGrammar;
	}

	private SyntaxGrammarDefinition GetGrammarByRegistryIndex(byte index) {
		lock (syncRoot) {
			if (index < grammarsByIndex.Count) {
				return grammarsByIndex[index];
			}
		}
		return plainTextGrammar;
	}

	public string DetectLanguage(string? fileName, string? extension, string? contentSample = null) {
		// 1. 精确文件名匹配（Dockerfile, Makefile, .editorconfig, go.mod 等）
		if (!string.IsNullOrWhiteSpace(fileName)) {
			string trimmedName = fileName.Trim();
			if (byExactFileName.TryGetValue(trimmedName, out SyntaxGrammarDefinition? exact)) {
				return exact.Id;
			}
			// 前缀匹配（Dockerfile.dev, .env.local, CMakeLists.txt.user 等）
			lock (syncRoot) {
				for (int i = 0; i < byFileNamePrefix.Count; i++) {
					(string prefix, SyntaxGrammarDefinition def) = byFileNamePrefix[i];
					if (trimmedName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
						return def.Id;
					}
				}
			}
		}

		// 2. 扩展名匹配
		string ext = string.IsNullOrWhiteSpace(extension) && !string.IsNullOrWhiteSpace(fileName)
			? System.IO.Path.GetExtension(fileName)
			: (extension ?? string.Empty);
		if (!string.IsNullOrEmpty(ext)) {
			string normExt = ext.StartsWith('.') ? ext : "." + ext;
			if (byExtension.TryGetValue(normExt, out SyntaxGrammarDefinition? extMatch)) {
				return extMatch.Id;
			}
		}

		// 3. 首行内容嗅探（Shebang、XML、HTML、Diff、Registry、JSON、结构化日志）
		if (!string.IsNullOrEmpty(contentSample)) {
			string? sniffed = SniffLanguageFromContent(contentSample);
			if (sniffed is not null) {
				return sniffed;
			}
		}

		return "plaintext";
	}

	private string? SniffLanguageFromContent(string content) {
		ReadOnlySpan<char> span = content.AsSpan(0, Math.Min(content.Length, 512));
		int lineEnd = span.IndexOfAny('\r', '\n');
		ReadOnlySpan<char> firstLine = (lineEnd >= 0 ? span[..lineEnd] : span).TrimStart();
		if (firstLine.IsEmpty) {
			return null;
		}

		if (firstLine.StartsWith("#!", StringComparison.Ordinal)) {
			string shebang = firstLine.ToString().ToLowerInvariant();
			if (shebang.Contains("python", StringComparison.Ordinal)) {
				return "python";
			}
			if (shebang.Contains("pwsh", StringComparison.Ordinal) || shebang.Contains("powershell", StringComparison.Ordinal)) {
				return "powershell";
			}
			if (shebang.Contains("node", StringComparison.Ordinal) || shebang.Contains("deno", StringComparison.Ordinal) || shebang.Contains("bun", StringComparison.Ordinal)) {
				return "typescript";
			}
			if (shebang.Contains("ruby", StringComparison.Ordinal)) {
				return "ruby";
			}
			if (shebang.Contains("php", StringComparison.Ordinal)) {
				return "php";
			}
			if (shebang.Contains("lua", StringComparison.Ordinal)) {
				return "lua";
			}
			if (shebang.Contains("bash", StringComparison.Ordinal) || shebang.Contains("sh", StringComparison.Ordinal) || shebang.Contains("zsh", StringComparison.Ordinal) || shebang.Contains("fish", StringComparison.Ordinal)) {
				return "shell";
			}
		}

		if (firstLine.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase)) {
			return "xml";
		}
		if (firstLine.StartsWith("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase) || firstLine.StartsWith("<html", StringComparison.OrdinalIgnoreCase)) {
			return "html";
		}
		if (firstLine.StartsWith("diff --git ", StringComparison.Ordinal)
			|| (firstLine.StartsWith("--- ", StringComparison.Ordinal) && span.IndexOf("\n+++ ", StringComparison.Ordinal) >= 0)
			|| (firstLine.StartsWith("@@ ", StringComparison.Ordinal) && firstLine.IndexOf(" @@", StringComparison.Ordinal) > 3)) {
			return "diff";
		}
		if (firstLine.StartsWith("Windows Registry Editor", StringComparison.OrdinalIgnoreCase)) {
			return "ini";
		}
		if (firstLine.StartsWith("<?php", StringComparison.OrdinalIgnoreCase)) {
			return "php";
		}
		if (firstLine.Length >= 20
			&& char.IsDigit(firstLine[0]) && char.IsDigit(firstLine[1]) && char.IsDigit(firstLine[2]) && char.IsDigit(firstLine[3])
			&& firstLine[4] is '-' or '/'
			&& (firstLine.Contains("[INFO]", StringComparison.OrdinalIgnoreCase)
				|| firstLine.Contains("[WARN]", StringComparison.OrdinalIgnoreCase)
				|| firstLine.Contains("[ERROR]", StringComparison.OrdinalIgnoreCase)
				|| firstLine.Contains("[DEBUG]", StringComparison.OrdinalIgnoreCase)
				|| firstLine.Contains("[TRACE]", StringComparison.OrdinalIgnoreCase)
				|| firstLine.Contains("[FATAL]", StringComparison.OrdinalIgnoreCase))) {
			return "log";
		}
		if (firstLine[0] is '{' or '[') {
			ReadOnlySpan<char> trimmedAll = span.Trim();
			if (trimmedAll.Length >= 2 && (trimmedAll.IndexOf("\":", StringComparison.Ordinal) >= 0 || (trimmedAll[0] == '[' && trimmedAll[^1] == ']'))) {
				return "json";
			}
		}
		return null;
	}

	public SyntaxDocumentModel BuildDocumentModel(string? text, string? languageId) {
		string safeText = text ?? string.Empty;
		SyntaxGrammarDefinition grammar = ResolveLanguageByIdOrAlias(languageId);

		// 估算行数减少数组扩容次数
		int estimatedLines = Math.Max(16, Math.Min(safeText.Length / 32 + 1, 262144));
		List<SyntaxLineSlice> slices = new(estimatedLines);
		List<SyntaxLineState> startStates = new(estimatedLines);

		int len = safeText.Length;
		int lineStart = 0;
		int maxLineLen = 0;
		SyntaxLineState curState = default;

		bool isPlain = grammar.Id == "plaintext";

		int i = 0;
		while (i < len) {
			char c = safeText[i];
			if (c is '\r' or '\n') {
				int lineLen = i - lineStart;
				slices.Add(new SyntaxLineSlice(lineStart, lineLen));
				startStates.Add(curState);
				if (lineLen > maxLineLen) {
					maxLineLen = lineLen;
				}
				if (!isPlain && lineLen > 0) {
					int scanLen = Math.Min(lineLen, SyntaxDocumentModel.MaxHighlightCharsPerLine);
					curState = AdvanceLineState(safeText.AsSpan(lineStart, scanLen), grammar, curState);
				}
				if (c == '\r' && i + 1 < len && safeText[i + 1] == '\n') {
					i += 2;
				} else {
					i++;
				}
				lineStart = i;
			} else {
				i++;
			}
		}

		// 最后一行（或空文本保留 1 个空行）
		int lastLen = len - lineStart;
		slices.Add(new SyntaxLineSlice(lineStart, lastLen));
		startStates.Add(curState);
		if (lastLen > maxLineLen) {
			maxLineLen = lastLen;
		}

		return new SyntaxDocumentModel(safeText, grammar, slices.ToArray(), startStates.ToArray(), maxLineLen, this);
	}

	private SyntaxLineState AdvanceLineState(
		ReadOnlySpan<char> line,
		SyntaxGrammarDefinition grammar,
		SyntaxLineState state
	) {
		SyntaxBlockStateKind kind = (SyntaxBlockStateKind)state.StateKind;
		SyntaxSpecialMode mode = grammar.SpecialMode;

		if (mode == SyntaxSpecialMode.Markdown) {
			return AdvanceMarkdownLineState(line, state);
		}
		if (mode == SyntaxSpecialMode.InnoSetup) {
			ReadOnlySpan<char> trimmed = line.Trim();
			if (trimmed.Length >= 3 && trimmed[0] == '[') {
				if (trimmed.Equals("[Code]", StringComparison.OrdinalIgnoreCase)) {
					return new SyntaxLineState((byte)SyntaxBlockStateKind.InnoCodeSection, 0);
				}
				return default;
			}
			if (kind == SyntaxBlockStateKind.InnoCodeSection) {
				return AdvanceStandardLineState(line, pascalFallbackGrammar, default);
			}
			return default;
		}
		if (mode is SyntaxSpecialMode.Diff or SyntaxSpecialMode.Log or SyntaxSpecialMode.Csv or SyntaxSpecialMode.Batch or SyntaxSpecialMode.Dockerfile or SyntaxSpecialMode.Asm or SyntaxSpecialMode.Ini or SyntaxSpecialMode.Yaml) {
			return default;
		}
		if (mode == SyntaxSpecialMode.Toml) {
			return AdvanceTomlLineState(line, state);
		}
		if (mode is SyntaxSpecialMode.Xml or SyntaxSpecialMode.Html) {
			return AdvanceMarkupLineState(line, state, isHtml: mode == SyntaxSpecialMode.Html);
		}

		return AdvanceStandardLineState(line, grammar, state);
	}

	private SyntaxLineState AdvanceMarkdownLineState(ReadOnlySpan<char> line, SyntaxLineState state) {
		ReadOnlySpan<char> trimmed = line.TrimStart();
		if (state.StateKind == (byte)SyntaxBlockStateKind.MarkdownFence) {
			if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal)) {
				return default;
			}
			return state;
		}

		if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal)) {
			ReadOnlySpan<char> langTag = trimmed[3..].Trim();
			int spaceIdx = langTag.IndexOfAny(' ', '\t', '{');
			if (spaceIdx >= 0) {
				langTag = langTag[..spaceIdx];
			}
			SyntaxGrammarDefinition sub = langTag.IsEmpty ? plainTextGrammar : ResolveLanguageByIdOrAlias(langTag.ToString());
			return new SyntaxLineState((byte)SyntaxBlockStateKind.MarkdownFence, sub.RegistryIndex);
		}

		return default;
	}

	private static SyntaxLineState AdvanceTomlLineState(ReadOnlySpan<char> line, SyntaxLineState state) {
		int i = 0;
		int len = line.Length;
		SyntaxBlockStateKind kind = (SyntaxBlockStateKind)state.StateKind;

		while (i < len) {
			if (kind == SyntaxBlockStateKind.TripleDoubleQuoteString) {
				int end = line[i..].IndexOf("\"\"\"", StringComparison.Ordinal);
				if (end < 0) {
					return new SyntaxLineState((byte)kind, 0);
				}
				i += end + 3;
				kind = SyntaxBlockStateKind.Normal;
				continue;
			}
			if (kind == SyntaxBlockStateKind.TripleSingleQuoteString) {
				int end = line[i..].IndexOf("'''", StringComparison.Ordinal);
				if (end < 0) {
					return new SyntaxLineState((byte)kind, 0);
				}
				i += end + 3;
				kind = SyntaxBlockStateKind.Normal;
				continue;
			}

			char c = line[i];
			if (c == '#') {
				break;
			}
			if (c == '"' && i + 2 < len && line[i + 1] == '"' && line[i + 2] == '"') {
				kind = SyntaxBlockStateKind.TripleDoubleQuoteString;
				i += 3;
				continue;
			}
			if (c == '\'' && i + 2 < len && line[i + 1] == '\'' && line[i + 2] == '\'') {
				kind = SyntaxBlockStateKind.TripleSingleQuoteString;
				i += 3;
				continue;
			}
			if (c == '"') {
				i = SkipQuotedString(line, i + 1, '"', allowEscape: true);
				continue;
			}
			if (c == '\'') {
				i = SkipQuotedString(line, i + 1, '\'', allowEscape: false);
				continue;
			}
			i++;
		}

		return new SyntaxLineState((byte)kind, 0);
	}

	private static SyntaxLineState AdvanceMarkupLineState(ReadOnlySpan<char> line, SyntaxLineState state, bool isHtml) {
		int i = 0;
		int len = line.Length;
		SyntaxBlockStateKind kind = (SyntaxBlockStateKind)state.StateKind;

		while (i < len) {
			if (kind == SyntaxBlockStateKind.XmlComment) {
				int end = line[i..].IndexOf("-->", StringComparison.Ordinal);
				if (end < 0) {
					return new SyntaxLineState((byte)kind, 0);
				}
				i += end + 3;
				kind = SyntaxBlockStateKind.Normal;
				continue;
			}
			if (kind == SyntaxBlockStateKind.XmlCData) {
				int end = line[i..].IndexOf("]]>", StringComparison.Ordinal);
				if (end < 0) {
					return new SyntaxLineState((byte)kind, 0);
				}
				i += end + 3;
				kind = SyntaxBlockStateKind.Normal;
				continue;
			}
			if (kind == SyntaxBlockStateKind.XmlTag) {
				char c = line[i];
				if (c == '"') {
					i = SkipQuotedString(line, i + 1, '"', allowEscape: false);
					continue;
				}
				if (c == '\'') {
					i = SkipQuotedString(line, i + 1, '\'', allowEscape: false);
					continue;
				}
				if (c == '>') {
					kind = SyntaxBlockStateKind.Normal;
					i++;
					continue;
				}
				i++;
				continue;
			}

			int lt = line[i..].IndexOf('<');
			if (lt < 0) {
				break;
			}
			i += lt;
			if (i + 3 < len && line.Slice(i, 4).SequenceEqual("<!--")) {
				kind = SyntaxBlockStateKind.XmlComment;
				i += 4;
				continue;
			}
			if (!isHtml && i + 8 < len && line.Slice(i, 9).SequenceEqual("<![CDATA[")) {
				kind = SyntaxBlockStateKind.XmlCData;
				i += 9;
				continue;
			}
			if (i + 1 < len && (char.IsLetter(line[i + 1]) || line[i + 1] is '/' or '?' or '!')) {
				kind = SyntaxBlockStateKind.XmlTag;
				i += 2;
				continue;
			}
			i++;
		}

		return new SyntaxLineState((byte)kind, 0);
	}

	private static SyntaxLineState AdvanceStandardLineState(
		ReadOnlySpan<char> line,
		SyntaxGrammarDefinition grammar,
		SyntaxLineState state
	) {
		SyntaxGrammarFlags flags = grammar.Flags;
		bool hasBlockComment = (flags & (SyntaxGrammarFlags.SlashStarComment | SyntaxGrammarFlags.AngleHashComment | SyntaxGrammarFlags.ParenStarComment)) != 0;
		bool hasMultiStr = (flags & (SyntaxGrammarFlags.BacktickString | SyntaxGrammarFlags.TripleQuoteString | SyntaxGrammarFlags.VerbatimAtString)) != 0 || grammar.HasCppRawString || grammar.HasLuaLongBracket;

		if (state.StateKind == 0 && !hasBlockComment && !hasMultiStr) {
			return default;
		}

		int i = 0;
		int len = line.Length;
		SyntaxBlockStateKind kind = (SyntaxBlockStateKind)state.StateKind;

		while (i < len) {
			if (kind == SyntaxBlockStateKind.BlockComment) {
				int endIdx = FindBlockCommentEnd(line[i..], flags);
				if (endIdx < 0) {
					return new SyntaxLineState((byte)kind, 0);
				}
				i += endIdx + 2;
				kind = SyntaxBlockStateKind.Normal;
				continue;
			}
			if (kind == SyntaxBlockStateKind.MultiLineBacktick) {
				int endIdx = line[i..].IndexOf('`');
				while (endIdx >= 0 && i + endIdx > 0 && line[i + endIdx - 1] == '\\') {
					int nextSearch = i + endIdx + 1;
					if (nextSearch >= len) {
						endIdx = -1;
						break;
					}
					int rel = line[nextSearch..].IndexOf('`');
					endIdx = rel < 0 ? -1 : (endIdx + 1 + rel);
				}
				if (endIdx < 0) {
					return new SyntaxLineState((byte)kind, 0);
				}
				i += endIdx + 1;
				kind = SyntaxBlockStateKind.Normal;
				continue;
			}
			if (kind == SyntaxBlockStateKind.TripleDoubleQuoteString) {
				int endIdx = line[i..].IndexOf("\"\"\"", StringComparison.Ordinal);
				if (endIdx < 0) {
					return new SyntaxLineState((byte)kind, 0);
				}
				i += endIdx + 3;
				kind = SyntaxBlockStateKind.Normal;
				continue;
			}
			if (kind == SyntaxBlockStateKind.TripleSingleQuoteString) {
				int endIdx = line[i..].IndexOf("'''", StringComparison.Ordinal);
				if (endIdx < 0) {
					return new SyntaxLineState((byte)kind, 0);
				}
				i += endIdx + 3;
				kind = SyntaxBlockStateKind.Normal;
				continue;
			}
			if (kind == SyntaxBlockStateKind.VerbatimDoubleQuoteString) {
				int q = line[i..].IndexOf('"');
				if (q < 0) {
					return new SyntaxLineState((byte)kind, 0);
				}
				int pos = i + q;
				if (pos + 1 < len && line[pos + 1] == '"') {
					i = pos + 2;
					continue;
				}
				i = pos + 1;
				kind = SyntaxBlockStateKind.Normal;
				continue;
			}
			if (kind == SyntaxBlockStateKind.CppRawString) {
				int endIdx = line[i..].IndexOf(")\"", StringComparison.Ordinal);
				if (endIdx < 0) {
					return new SyntaxLineState((byte)kind, 0);
				}
				i += endIdx + 2;
				kind = SyntaxBlockStateKind.Normal;
				continue;
			}

			char c = line[i];
			// 单行注释短路退出
			if (c == '/' && i + 1 < len && line[i + 1] == '/' && (flags & SyntaxGrammarFlags.SlashSlashComment) != 0) {
				break;
			}
			if (c == '#' && (flags & SyntaxGrammarFlags.HashComment) != 0) {
				break;
			}
			if (c == '-' && i + 1 < len && line[i + 1] == '-' && (flags & SyntaxGrammarFlags.DashDashComment) != 0) {
				break;
			}
			if (c == ';' && (flags & SyntaxGrammarFlags.SemicolonComment) != 0) {
				break;
			}
			if (c == '%' && grammar.HasPercentSingleComment) {
				break;
			}

			// 块注释开始
			if (c == '/' && i + 1 < len && line[i + 1] == '*' && (flags & SyntaxGrammarFlags.SlashStarComment) != 0) {
				kind = SyntaxBlockStateKind.BlockComment;
				i += 2;
				continue;
			}
			if (c == '<' && i + 1 < len && line[i + 1] == '#' && (flags & SyntaxGrammarFlags.AngleHashComment) != 0) {
				kind = SyntaxBlockStateKind.BlockComment;
				i += 2;
				continue;
			}
			if (c == '(' && i + 1 < len && line[i + 1] == '*' && (flags & SyntaxGrammarFlags.ParenStarComment) != 0) {
				kind = SyntaxBlockStateKind.BlockComment;
				i += 2;
				continue;
			}
			if (grammar.HasLuaLongBracket && c == '-' && i + 3 < len && line.Slice(i, 4).SequenceEqual("--[[")) {
				kind = SyntaxBlockStateKind.BlockComment;
				i += 4;
				continue;
			}

			// 多行字符串开始
			if ((flags & SyntaxGrammarFlags.VerbatimAtString) != 0 && c == '@' && i + 1 < len && line[i + 1] == '"') {
				kind = SyntaxBlockStateKind.VerbatimDoubleQuoteString;
				i += 2;
				continue;
			}
			if ((flags & SyntaxGrammarFlags.VerbatimAtString) != 0 && c == '$' && i + 2 < len && line[i + 1] == '@' && line[i + 2] == '"') {
				kind = SyntaxBlockStateKind.VerbatimDoubleQuoteString;
				i += 3;
				continue;
			}
			if (grammar.HasCppRawString && c == 'R' && i + 2 < len && line[i + 1] == '"' && line[i + 2] == '(') {
				kind = SyntaxBlockStateKind.CppRawString;
				i += 3;
				continue;
			}
			if ((flags & SyntaxGrammarFlags.TripleQuoteString) != 0 && c == '"' && i + 2 < len && line[i + 1] == '"' && line[i + 2] == '"') {
				kind = SyntaxBlockStateKind.TripleDoubleQuoteString;
				i += 3;
				continue;
			}
			if ((flags & SyntaxGrammarFlags.TripleQuoteString) != 0 && c == '\'' && i + 2 < len && line[i + 1] == '\'' && line[i + 2] == '\'') {
				kind = SyntaxBlockStateKind.TripleSingleQuoteString;
				i += 3;
				continue;
			}
			if ((flags & SyntaxGrammarFlags.BacktickString) != 0 && c == '`') {
				kind = SyntaxBlockStateKind.MultiLineBacktick;
				i++;
				continue;
			}
			if ((flags & SyntaxGrammarFlags.DoubleQuoteString) != 0 && c == '"') {
				i = SkipQuotedString(line, i + 1, '"', allowEscape: true);
				continue;
			}
			if ((flags & SyntaxGrammarFlags.SingleQuoteString) != 0 && c == '\'') {
				i = SkipQuotedString(line, i + 1, '\'', allowEscape: true);
				continue;
			}

			i++;
		}

		return new SyntaxLineState((byte)kind, 0);
	}

	private static int FindBlockCommentEnd(ReadOnlySpan<char> slice, SyntaxGrammarFlags flags) {
		if ((flags & SyntaxGrammarFlags.SlashStarComment) != 0) {
			int idx = slice.IndexOf("*/", StringComparison.Ordinal);
			if (idx >= 0) {
				return idx;
			}
		}
		if ((flags & SyntaxGrammarFlags.AngleHashComment) != 0) {
			int idx = slice.IndexOf("#>", StringComparison.Ordinal);
			if (idx >= 0) {
				return idx;
			}
		}
		if ((flags & SyntaxGrammarFlags.ParenStarComment) != 0) {
			int idx = slice.IndexOf("*)", StringComparison.Ordinal);
			if (idx >= 0) {
				return idx;
			}
		}
		return slice.IndexOf("]]", StringComparison.Ordinal);
	}

	private static int SkipQuotedString(ReadOnlySpan<char> line, int startIdx, char quoteChar, bool allowEscape) {
		int i = startIdx;
		int len = line.Length;
		while (i < len) {
			char c = line[i];
			if (allowEscape && c == '\\' && i + 1 < len) {
				i += 2;
				continue;
			}
			if (c == quoteChar) {
				return i + 1;
			}
			i++;
		}
		return len;
	}

	internal void TokenizeLineInternal(
		ReadOnlySpan<char> fullLine,
		SyntaxGrammarDefinition grammar,
		SyntaxLineState startState,
		List<SyntaxSpan> output
	) {
		if (fullLine.IsEmpty || grammar.Id == "plaintext") {
			return;
		}

		// 单行熔断保护：超过 MaxHighlightCharsPerLine 只扫描前缀，避免单行 2MB .min.js 卡死
		int scanLen = Math.Min(fullLine.Length, SyntaxDocumentModel.MaxHighlightCharsPerLine);
		if (scanLen < fullLine.Length && char.IsHighSurrogate(fullLine[scanLen - 1])) {
			scanLen--;
		}
		ReadOnlySpan<char> line = fullLine[..scanLen];

		switch (grammar.SpecialMode) {
			case SyntaxSpecialMode.Xml:
				TokenizeMarkupLine(line, startState, isHtml: false, output);
				return;
			case SyntaxSpecialMode.Html:
				TokenizeMarkupLine(line, startState, isHtml: true, output);
				return;
			case SyntaxSpecialMode.Json:
				TokenizeJsonLine(line, output);
				return;
			case SyntaxSpecialMode.Yaml:
				TokenizeYamlLine(line, output);
				return;
			case SyntaxSpecialMode.Toml:
				TokenizeTomlLine(line, startState, output);
				return;
			case SyntaxSpecialMode.Ini:
				TokenizeIniLine(line, output);
				return;
			case SyntaxSpecialMode.InnoSetup:
				TokenizeInnoSetupLine(line, startState, output);
				return;
			case SyntaxSpecialMode.Markdown:
				TokenizeMarkdownLine(line, startState, output);
				return;
			case SyntaxSpecialMode.Diff:
				TokenizeDiffLine(line, output);
				return;
			case SyntaxSpecialMode.Log:
				TokenizeLogLine(line, output);
				return;
			case SyntaxSpecialMode.Csv:
				TokenizeCsvLine(line, output);
				return;
			case SyntaxSpecialMode.Batch:
				TokenizeBatchLine(line, output);
				return;
			case SyntaxSpecialMode.PowerShell:
				TokenizePowerShellLine(line, grammar, startState, output);
				return;
			case SyntaxSpecialMode.Dockerfile:
				TokenizeDockerfileLine(line, grammar, output);
				return;
			case SyntaxSpecialMode.Css:
				TokenizeCssLine(line, grammar, startState, output);
				return;
			case SyntaxSpecialMode.Asm:
				TokenizeAsmLine(line, grammar, output);
				return;
			default:
				TokenizeStandardLine(line, grammar, startState, output);
				return;
		}
	}

	private static void AddSpan(List<SyntaxSpan> output, int start, int length, SyntaxTokenKind kind) {
		if (length <= 0 || kind == SyntaxTokenKind.Plain) {
			return;
		}
		if (output.Count > 0) {
			SyntaxSpan prev = output[^1];
			if (prev.Kind == kind && prev.Start + prev.Length == start) {
				output[^1] = new SyntaxSpan(prev.Start, prev.Length + length, kind);
				return;
			}
		}
		output.Add(new SyntaxSpan(start, length, kind));
	}

	private static bool IsIdentifierStart(char c) =>
		char.IsLetter(c) || c == '_';

	private static bool IsIdentifierPart(char c, bool allowDash) =>
		char.IsLetterOrDigit(c) || c == '_' || (allowDash && c == '-');

	private static bool IsHexDigit(char c) =>
		c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F');

	private static int ScanNumber(ReadOnlySpan<char> line, int start) {
		int i = start;
		int len = line.Length;
		if (line[i] == '0' && i + 1 < len && line[i + 1] is 'x' or 'X' or 'b' or 'B' or 'o' or 'O') {
			i += 2;
			while (i < len && (IsHexDigit(line[i]) || line[i] == '_')) {
				i++;
			}
		} else {
			while (i < len && (char.IsDigit(line[i]) || line[i] == '_')) {
				i++;
			}
			if (i + 1 < len && line[i] == '.' && char.IsDigit(line[i + 1])) {
				i++;
				while (i < len && (char.IsDigit(line[i]) || line[i] == '_')) {
					i++;
				}
			}
			if (i < len && line[i] is 'e' or 'E') {
				int exp = i + 1;
				if (exp < len && line[exp] is '+' or '-') {
					exp++;
				}
				if (exp < len && char.IsDigit(line[exp])) {
					i = exp;
					while (i < len && char.IsDigit(line[i])) {
						i++;
					}
				}
			}
		}
		while (i < len && line[i] is 'u' or 'U' or 'l' or 'L' or 'f' or 'F' or 'd' or 'D' or 'm' or 'M') {
			i++;
		}
		return i;
	}

	private static bool IsOperatorChar(char c) =>
		c is '+' or '-' or '*' or '/' or '%' or '=' or '!' or '<' or '>' or '&' or '|' or '^' or '~' or '?' or ':';

	private static void TokenizeStandardLine(
		ReadOnlySpan<char> line,
		SyntaxGrammarDefinition grammar,
		SyntaxLineState startState,
		List<SyntaxSpan> output
	) {
		SyntaxGrammarFlags flags = grammar.Flags;
		int i = 0;
		int len = line.Length;
		SyntaxBlockStateKind state = (SyntaxBlockStateKind)startState.StateKind;

		// 跨行续接状态处理
		if (state != SyntaxBlockStateKind.Normal) {
			int consumed = ConsumeContinuationState(line, state, flags, output);
			if (consumed >= len) {
				return;
			}
			i = consumed;
		}

		// 预处理指令（行首可选空白后 #define / #include / #region 等）
		if ((flags & SyntaxGrammarFlags.PreprocessorHash) != 0 && i == 0) {
			int ws = 0;
			while (ws < len && line[ws] is ' ' or '\t') {
				ws++;
			}
			if (ws < len && line[ws] == '#') {
				int dirEnd = ws + 1;
				while (dirEnd < len && line[dirEnd] is ' ' or '\t') {
					dirEnd++;
				}
				while (dirEnd < len && (char.IsLetter(line[dirEnd]) || line[dirEnd] == '_')) {
					dirEnd++;
				}
				AddSpan(output, ws, dirEnd - ws, SyntaxTokenKind.Preprocessor);
				i = dirEnd;
			}
		}

		while (i < len) {
			char c = line[i];

			if (c is ' ' or '\t') {
				i++;
				continue;
			}

			// 注释
			if (c == '/' && i + 1 < len && line[i + 1] == '/' && (flags & SyntaxGrammarFlags.SlashSlashComment) != 0) {
				AddSpan(output, i, len - i, SyntaxTokenKind.Comment);
				return;
			}
			if (c == '#' && (flags & SyntaxGrammarFlags.HashComment) != 0) {
				AddSpan(output, i, len - i, SyntaxTokenKind.Comment);
				return;
			}
			if (c == '-' && i + 1 < len && line[i + 1] == '-' && (flags & SyntaxGrammarFlags.DashDashComment) != 0) {
				if (grammar.HasLuaLongBracket && i + 3 < len && line.Slice(i, 4).SequenceEqual("--[[")) {
					int closeRel = line[(i + 4)..].IndexOf("]]", StringComparison.Ordinal);
					int endPos = closeRel < 0 ? len : (i + 4 + closeRel + 2);
					AddSpan(output, i, endPos - i, SyntaxTokenKind.Comment);
					i = endPos;
					continue;
				}
				AddSpan(output, i, len - i, SyntaxTokenKind.Comment);
				return;
			}
			if (c == ';' && (flags & SyntaxGrammarFlags.SemicolonComment) != 0) {
				AddSpan(output, i, len - i, SyntaxTokenKind.Comment);
				return;
			}
			if (c == '%' && grammar.HasPercentSingleComment) {
				AddSpan(output, i, len - i, SyntaxTokenKind.Comment);
				return;
			}
			if (c == '\'' && grammar.HasQuoteApostropheComment) {
				AddSpan(output, i, len - i, SyntaxTokenKind.Comment);
				return;
			}
			if (c == '/' && i + 1 < len && line[i + 1] == '*' && (flags & SyntaxGrammarFlags.SlashStarComment) != 0) {
				int closeRel = line[(i + 2)..].IndexOf("*/", StringComparison.Ordinal);
				int endPos = closeRel < 0 ? len : (i + 2 + closeRel + 2);
				AddSpan(output, i, endPos - i, SyntaxTokenKind.Comment);
				i = endPos;
				continue;
			}
			if (c == '<' && i + 1 < len && line[i + 1] == '#' && (flags & SyntaxGrammarFlags.AngleHashComment) != 0) {
				int closeRel = line[(i + 2)..].IndexOf("#>", StringComparison.Ordinal);
				int endPos = closeRel < 0 ? len : (i + 2 + closeRel + 2);
				AddSpan(output, i, endPos - i, SyntaxTokenKind.Comment);
				i = endPos;
				continue;
			}
			if (c == '(' && i + 1 < len && line[i + 1] == '*' && (flags & SyntaxGrammarFlags.ParenStarComment) != 0) {
				int closeRel = line[(i + 2)..].IndexOf("*)", StringComparison.Ordinal);
				int endPos = closeRel < 0 ? len : (i + 2 + closeRel + 2);
				AddSpan(output, i, endPos - i, SyntaxTokenKind.Comment);
				i = endPos;
				continue;
			}

			// 字符串
			if ((flags & SyntaxGrammarFlags.VerbatimAtString) != 0 && c == '@' && i + 1 < len && line[i + 1] == '"') {
				int endPos = SkipVerbatimDoubleQuote(line, i + 2);
				AddSpan(output, i, endPos - i, SyntaxTokenKind.String);
				i = endPos;
				continue;
			}
			if ((flags & SyntaxGrammarFlags.VerbatimAtString) != 0 && c == '$' && i + 2 < len && line[i + 1] == '@' && line[i + 2] == '"') {
				int endPos = SkipVerbatimDoubleQuote(line, i + 3);
				AddSpan(output, i, endPos - i, SyntaxTokenKind.String);
				i = endPos;
				continue;
			}
			if (grammar.HasCppRawString && c == 'R' && i + 2 < len && line[i + 1] == '"' && line[i + 2] == '(') {
				int closeRel = line[(i + 3)..].IndexOf(")\"", StringComparison.Ordinal);
				int endPos = closeRel < 0 ? len : (i + 3 + closeRel + 2);
				AddSpan(output, i, endPos - i, SyntaxTokenKind.String);
				i = endPos;
				continue;
			}
			if ((flags & SyntaxGrammarFlags.TripleQuoteString) != 0 && c == '"' && i + 2 < len && line[i + 1] == '"' && line[i + 2] == '"') {
				int closeRel = line[(i + 3)..].IndexOf("\"\"\"", StringComparison.Ordinal);
				int endPos = closeRel < 0 ? len : (i + 3 + closeRel + 3);
				AddSpan(output, i, endPos - i, SyntaxTokenKind.String);
				i = endPos;
				continue;
			}
			if ((flags & SyntaxGrammarFlags.TripleQuoteString) != 0 && c == '\'' && i + 2 < len && line[i + 1] == '\'' && line[i + 2] == '\'') {
				int closeRel = line[(i + 3)..].IndexOf("'''", StringComparison.Ordinal);
				int endPos = closeRel < 0 ? len : (i + 3 + closeRel + 3);
				AddSpan(output, i, endPos - i, SyntaxTokenKind.String);
				i = endPos;
				continue;
			}
			if ((flags & SyntaxGrammarFlags.BacktickString) != 0 && c == '`') {
				int endPos = SkipQuotedString(line, i + 1, '`', allowEscape: true);
				AddSpan(output, i, endPos - i, SyntaxTokenKind.String);
				i = endPos;
				continue;
			}
			if ((flags & SyntaxGrammarFlags.DoubleQuoteString) != 0 && c == '"') {
				int endPos = SkipQuotedString(line, i + 1, '"', allowEscape: true);
				AddSpan(output, i, endPos - i, SyntaxTokenKind.String);
				i = endPos;
				continue;
			}
			if ((flags & SyntaxGrammarFlags.SingleQuoteString) != 0 && c == '\'') {
				int endPos = SkipQuotedString(line, i + 1, '\'', allowEscape: true);
				AddSpan(output, i, endPos - i, SyntaxTokenKind.String);
				i = endPos;
				continue;
			}

			// 装饰器 / 注解 @attr
			if (grammar.AllowAtAttribute && c == '@' && i + 1 < len && IsIdentifierStart(line[i + 1])) {
				int endPos = i + 2;
				while (endPos < len && (IsIdentifierPart(line[endPos], allowDash: false) || line[endPos] == '.')) {
					endPos++;
				}
				AddSpan(output, i, endPos - i, SyntaxTokenKind.Attribute);
				i = endPos;
				continue;
			}

			// $var 变量（Shell / PHP / PowerShell）
			if (grammar.AllowDollarVariable && c == '$' && i + 1 < len) {
				if (line[i + 1] == '{') {
					int closeRel = line[(i + 2)..].IndexOf('}');
					int endPos = closeRel < 0 ? len : (i + 2 + closeRel + 1);
					AddSpan(output, i, endPos - i, SyntaxTokenKind.Attribute);
					i = endPos;
					continue;
				}
				if (IsIdentifierStart(line[i + 1]) || line[i + 1] is '?' or '!' or '@' or '*' or '#' or '0' or '1' or '2' or '3' or '4' or '5' or '6' or '7' or '8' or '9') {
					int endPos = i + 2;
					while (endPos < len && IsIdentifierPart(line[endPos], allowDash: false)) {
						endPos++;
					}
					AddSpan(output, i, endPos - i, SyntaxTokenKind.Attribute);
					i = endPos;
					continue;
				}
			}

			// C# / Rust 特性 [Attribute] / #[derive(...)]
			if (grammar.AllowSquareAttribute && c == '[' && i == 0) {
				// 留给标识符判断避免误伤数组索引
			}

			// 数字
			if (char.IsDigit(c)) {
				int endPos = ScanNumber(line, i);
				AddSpan(output, i, endPos - i, SyntaxTokenKind.Number);
				i = endPos;
				continue;
			}

			// 标识符与关键字
			if (IsIdentifierStart(c)) {
				int endPos = i + 1;
				while (endPos < len && IsIdentifierPart(line[endPos], grammar.AllowDashInIdentifier)) {
					endPos++;
				}
				string word = line.Slice(i, endPos - i).ToString();
				SyntaxTokenKind kind = ClassifyWord(word, line, endPos, grammar);
				AddSpan(output, i, endPos - i, kind);
				i = endPos;
				continue;
			}

			// 操作符
			if (IsOperatorChar(c)) {
				int endPos = i + 1;
				while (endPos < len && IsOperatorChar(line[endPos])) {
					endPos++;
				}
				AddSpan(output, i, endPos - i, SyntaxTokenKind.Operator);
				i = endPos;
				continue;
			}

			i++;
		}
	}

	private static int ConsumeContinuationState(
		ReadOnlySpan<char> line,
		SyntaxBlockStateKind state,
		SyntaxGrammarFlags flags,
		List<SyntaxSpan> output
	) {
		int len = line.Length;
		if (state == SyntaxBlockStateKind.BlockComment) {
			int closeIdx = FindBlockCommentEnd(line, flags);
			int end = closeIdx < 0 ? len : (closeIdx + 2);
			AddSpan(output, 0, end, SyntaxTokenKind.Comment);
			return end;
		}
		if (state == SyntaxBlockStateKind.MultiLineBacktick) {
			int end = SkipQuotedString(line, 0, '`', allowEscape: true);
			AddSpan(output, 0, end, SyntaxTokenKind.String);
			return end;
		}
		if (state == SyntaxBlockStateKind.TripleDoubleQuoteString) {
			int closeIdx = line.IndexOf("\"\"\"", StringComparison.Ordinal);
			int end = closeIdx < 0 ? len : (closeIdx + 3);
			AddSpan(output, 0, end, SyntaxTokenKind.String);
			return end;
		}
		if (state == SyntaxBlockStateKind.TripleSingleQuoteString) {
			int closeIdx = line.IndexOf("'''", StringComparison.Ordinal);
			int end = closeIdx < 0 ? len : (closeIdx + 3);
			AddSpan(output, 0, end, SyntaxTokenKind.String);
			return end;
		}
		if (state == SyntaxBlockStateKind.VerbatimDoubleQuoteString) {
			int end = SkipVerbatimDoubleQuote(line, 0);
			AddSpan(output, 0, end, SyntaxTokenKind.String);
			return end;
		}
		if (state == SyntaxBlockStateKind.CppRawString) {
			int closeIdx = line.IndexOf(")\"", StringComparison.Ordinal);
			int end = closeIdx < 0 ? len : (closeIdx + 2);
			AddSpan(output, 0, end, SyntaxTokenKind.String);
			return end;
		}
		return 0;
	}

	private static int SkipVerbatimDoubleQuote(ReadOnlySpan<char> line, int startIdx) {
		int i = startIdx;
		int len = line.Length;
		while (i < len) {
			if (line[i] == '"') {
				if (i + 1 < len && line[i + 1] == '"') {
					i += 2;
					continue;
				}
				return i + 1;
			}
			i++;
		}
		return len;
	}

	private static SyntaxTokenKind ClassifyWord(
		string word,
		ReadOnlySpan<char> line,
		int afterWordIdx,
		SyntaxGrammarDefinition grammar
	) {
		if (grammar.ControlKeywordSet.Contains(word)) {
			return SyntaxTokenKind.ControlKeyword;
		}
		if (grammar.KeywordSet.Contains(word)) {
			return SyntaxTokenKind.Keyword;
		}
		if (grammar.TypeSet.Contains(word)) {
			return SyntaxTokenKind.Type;
		}
		if (grammar.FunctionSet.Contains(word)) {
			return SyntaxTokenKind.Function;
		}
		if (grammar.HighlightFunctionCalls) {
			int probe = afterWordIdx;
			while (probe < line.Length && line[probe] is ' ' or '\t') {
				probe++;
			}
			if (probe < line.Length && line[probe] == '(') {
				return SyntaxTokenKind.Function;
			}
		}
		if (grammar.HighlightPascalCaseTypes && word.Length >= 2 && char.IsUpper(word[0])) {
			bool hasLower = false;
			for (int k = 1; k < word.Length; k++) {
				if (char.IsLower(word[k])) {
					hasLower = true;
					break;
				}
			}
			if (hasLower) {
				return SyntaxTokenKind.Type;
			}
		}
		return SyntaxTokenKind.Plain;
	}

	private static void TokenizeJsonLine(ReadOnlySpan<char> line, List<SyntaxSpan> output) {
		int i = 0;
		int len = line.Length;
		while (i < len) {
			char c = line[i];
			if (c is ' ' or '\t') {
				i++;
				continue;
			}
			if (c == '/' && i + 1 < len && line[i + 1] == '/') {
				AddSpan(output, i, len - i, SyntaxTokenKind.Comment);
				return;
			}
			if (c == '/' && i + 1 < len && line[i + 1] == '*') {
				int endRel = line[(i + 2)..].IndexOf("*/", StringComparison.Ordinal);
				int end = endRel < 0 ? len : (i + 2 + endRel + 2);
				AddSpan(output, i, end - i, SyntaxTokenKind.Comment);
				i = end;
				continue;
			}
			if (c == '"') {
				int end = SkipQuotedString(line, i + 1, '"', allowEscape: true);
				int probe = end;
				while (probe < len && line[probe] is ' ' or '\t') {
					probe++;
				}
				SyntaxTokenKind kind = (probe < len && line[probe] == ':')
					? SyntaxTokenKind.Attribute
					: SyntaxTokenKind.String;
				AddSpan(output, i, end - i, kind);
				i = end;
				continue;
			}
			if (c == '-' && i + 1 < len && char.IsDigit(line[i + 1])) {
				int end = ScanNumber(line, i + 1);
				AddSpan(output, i, end - i, SyntaxTokenKind.Number);
				i = end;
				continue;
			}
			if (char.IsDigit(c)) {
				int end = ScanNumber(line, i);
				AddSpan(output, i, end - i, SyntaxTokenKind.Number);
				i = end;
				continue;
			}
			if (char.IsLetter(c)) {
				int end = i + 1;
				while (end < len && char.IsLetterOrDigit(line[end])) {
					end++;
				}
				ReadOnlySpan<char> w = line.Slice(i, end - i);
				if (w.SequenceEqual("true") || w.SequenceEqual("false") || w.SequenceEqual("null")) {
					AddSpan(output, i, end - i, SyntaxTokenKind.Keyword);
				}
				i = end;
				continue;
			}
			if (c is ':' or ',') {
				AddSpan(output, i, 1, SyntaxTokenKind.Operator);
			}
			i++;
		}
	}

	private static void TokenizeMarkupLine(ReadOnlySpan<char> line, SyntaxLineState startState, bool isHtml, List<SyntaxSpan> output) {
		int i = 0;
		int len = line.Length;
		SyntaxBlockStateKind state = (SyntaxBlockStateKind)startState.StateKind;

		while (i < len) {
			if (state == SyntaxBlockStateKind.XmlComment) {
				int closeRel = line[i..].IndexOf("-->", StringComparison.Ordinal);
				int end = closeRel < 0 ? len : (i + closeRel + 3);
				AddSpan(output, i, end - i, SyntaxTokenKind.Comment);
				i = end;
				state = SyntaxBlockStateKind.Normal;
				continue;
			}
			if (state == SyntaxBlockStateKind.XmlCData) {
				int closeRel = line[i..].IndexOf("]]>", StringComparison.Ordinal);
				int end = closeRel < 0 ? len : (i + closeRel + 3);
				AddSpan(output, i, end - i, SyntaxTokenKind.String);
				i = end;
				state = SyntaxBlockStateKind.Normal;
				continue;
			}
			if (state == SyntaxBlockStateKind.XmlTag) {
				char c = line[i];
				if (c is ' ' or '\t') {
					i++;
					continue;
				}
				if (c == '>' || (c == '/' && i + 1 < len && line[i + 1] == '>') || (c == '?' && i + 1 < len && line[i + 1] == '>')) {
					int adv = (c is '/' or '?') ? 2 : 1;
					AddSpan(output, i, adv, SyntaxTokenKind.Operator);
					i += adv;
					state = SyntaxBlockStateKind.Normal;
					continue;
				}
				if (c == '=') {
					AddSpan(output, i, 1, SyntaxTokenKind.Operator);
					i++;
					continue;
				}
				if (c is '"' or '\'') {
					int end = SkipQuotedString(line, i + 1, c, allowEscape: false);
					// XAML 标记扩展内联高亮 {Binding ...} / {DynamicResource ...}
					if (!isHtml && end - i >= 4 && line[i + 1] == '{' && line[end - 2] == '}') {
						AddSpan(output, i, 1, SyntaxTokenKind.String);
						TokenizeXamlMarkupExtension(line.Slice(i + 1, end - i - 2), i + 1, output);
						AddSpan(output, end - 1, 1, SyntaxTokenKind.String);
					} else {
						AddSpan(output, i, end - i, SyntaxTokenKind.String);
					}
					i = end;
					continue;
				}
				if (IsIdentifierStart(c)) {
					int end = i + 1;
					while (end < len && (char.IsLetterOrDigit(line[end]) || line[end] is '_' or '-' or ':' or '.')) {
						end++;
					}
					AddSpan(output, i, end - i, SyntaxTokenKind.Attribute);
					i = end;
					continue;
				}
				i++;
				continue;
			}

			// Normal text outside tags
			int ltRel = line[i..].IndexOf('<');
			if (ltRel < 0) {
				// 高亮 XML 实体 &amp;
				TokenizeXmlEntities(line, i, len, output);
				return;
			}
			int lt = i + ltRel;
			TokenizeXmlEntities(line, i, lt, output);
			i = lt;

			if (i + 3 < len && line.Slice(i, 4).SequenceEqual("<!--")) {
				state = SyntaxBlockStateKind.XmlComment;
				AddSpan(output, i, 4, SyntaxTokenKind.Comment);
				i += 4;
				continue;
			}
			if (!isHtml && i + 8 < len && line.Slice(i, 9).SequenceEqual("<![CDATA[")) {
				state = SyntaxBlockStateKind.XmlCData;
				AddSpan(output, i, 9, SyntaxTokenKind.Preprocessor);
				i += 9;
				continue;
			}
			if (i + 1 < len && line[i + 1] == '!') {
				int gtRel = line[i..].IndexOf('>');
				int end = gtRel < 0 ? len : (i + gtRel + 1);
				AddSpan(output, i, end - i, SyntaxTokenKind.Preprocessor);
				i = end;
				continue;
			}
			if (i + 1 < len && (char.IsLetter(line[i + 1]) || line[i + 1] is '/' or '?')) {
				int nameStart = i + 1;
				int opLen = 1;
				if (line[nameStart] is '/' or '?') {
					opLen = 2;
					nameStart++;
				}
				AddSpan(output, i, opLen, SyntaxTokenKind.Operator);
				int nameEnd = nameStart;
				while (nameEnd < len && (char.IsLetterOrDigit(line[nameEnd]) || line[nameEnd] is '_' or '-' or ':' or '.')) {
					nameEnd++;
				}
				if (nameEnd > nameStart) {
					AddSpan(output, nameStart, nameEnd - nameStart, isHtml ? SyntaxTokenKind.Keyword : SyntaxTokenKind.Type);
				}
				i = nameEnd;
				state = SyntaxBlockStateKind.XmlTag;
				continue;
			}
			i++;
		}
	}

	private static void TokenizeXamlMarkupExtension(ReadOnlySpan<char> expr, int baseOffset, List<SyntaxSpan> output) {
		int i = 0;
		int len = expr.Length;
		while (i < len) {
			char c = expr[i];
			if (c is '{' or '}' or ',' or '=') {
				AddSpan(output, baseOffset + i, 1, SyntaxTokenKind.Preprocessor);
				i++;
				continue;
			}
			if (c is ' ' or '\t') {
				i++;
				continue;
			}
			if (IsIdentifierStart(c)) {
				int end = i + 1;
				while (end < len && (char.IsLetterOrDigit(expr[end]) || expr[end] is '_' or ':' or '.')) {
					end++;
				}
				int probe = end;
				while (probe < len && expr[probe] is ' ' or '\t') {
					probe++;
				}
				bool isNamedArg = probe < len && expr[probe] == '=';
				SyntaxTokenKind k = isNamedArg
					? SyntaxTokenKind.Attribute
					: (i <= 1 ? SyntaxTokenKind.ControlKeyword : SyntaxTokenKind.Type);
				AddSpan(output, baseOffset + i, end - i, k);
				i = end;
				continue;
			}
			AddSpan(output, baseOffset + i, 1, SyntaxTokenKind.String);
			i++;
		}
	}

	private static void TokenizeXmlEntities(ReadOnlySpan<char> line, int start, int end, List<SyntaxSpan> output) {
		int i = start;
		while (i < end) {
			int ampRel = line[i..end].IndexOf('&');
			if (ampRel < 0) {
				return;
			}
			int amp = i + ampRel;
			int semiRel = line[amp..Math.Min(end, amp + 10)].IndexOf(';');
			if (semiRel > 1) {
				AddSpan(output, amp, semiRel + 1, SyntaxTokenKind.Number);
				i = amp + semiRel + 1;
			} else {
				i = amp + 1;
			}
		}
	}

	private static void TokenizeYamlLine(ReadOnlySpan<char> line, List<SyntaxSpan> output) {
		int len = line.Length;
		int ws = 0;
		while (ws < len && line[ws] is ' ' or '\t') {
			ws++;
		}
		if (ws >= len) {
			return;
		}
		if (line[ws] == '#') {
			AddSpan(output, ws, len - ws, SyntaxTokenKind.Comment);
			return;
		}
		if (line[ws..].SequenceEqual("---") || line[ws..].SequenceEqual("...")) {
			AddSpan(output, ws, 3, SyntaxTokenKind.Preprocessor);
			return;
		}

		int pos = ws;
		if (line[pos] == '-' && (pos + 1 == len || line[pos + 1] is ' ' or '\t')) {
			AddSpan(output, pos, 1, SyntaxTokenKind.Operator);
			pos++;
			while (pos < len && line[pos] is ' ' or '\t') {
				pos++;
			}
		}

		int colonIdx = -1;
		bool inQ = false;
		char qChar = '\0';
		for (int k = pos; k < len; k++) {
			char c = line[k];
			if (inQ) {
				if (c == qChar) {
					inQ = false;
				}
			} else if (c is '"' or '\'') {
				inQ = true;
				qChar = c;
			} else if (c == ':' && (k + 1 == len || line[k + 1] is ' ' or '\t')) {
				colonIdx = k;
				break;
			} else if (c == '#' && (k == 0 || line[k - 1] is ' ' or '\t')) {
				AddSpan(output, k, len - k, SyntaxTokenKind.Comment);
				len = k;
				break;
			}
		}

		if (colonIdx > pos) {
			AddSpan(output, pos, colonIdx - pos, SyntaxTokenKind.Attribute);
			AddSpan(output, colonIdx, 1, SyntaxTokenKind.Operator);
			pos = colonIdx + 1;
			while (pos < len && line[pos] is ' ' or '\t') {
				pos++;
			}
		}

		if (pos >= len) {
			return;
		}
		int hashPos = FindUnquotedHashComment(line[pos..len]);
		if (hashPos >= 0) {
			AddSpan(output, pos + hashPos, len - (pos + hashPos), SyntaxTokenKind.Comment);
			len = pos + hashPos;
		}
		ReadOnlySpan<char> val = line[pos..len].TrimEnd();
		if (val.IsEmpty) {
			return;
		}
		if (val[0] is '"' or '\'') {
			AddSpan(output, pos, val.Length, SyntaxTokenKind.String);
		} else if (val.Equals("true", StringComparison.OrdinalIgnoreCase)
			|| val.Equals("false", StringComparison.OrdinalIgnoreCase)
			|| val.Equals("null", StringComparison.OrdinalIgnoreCase)
			|| val.SequenceEqual("~")) {
			AddSpan(output, pos, val.Length, SyntaxTokenKind.Keyword);
		} else if (char.IsDigit(val[0]) || (val[0] == '-' && val.Length > 1 && char.IsDigit(val[1]))) {
			AddSpan(output, pos, val.Length, SyntaxTokenKind.Number);
		} else if (val[0] is '&' or '*') {
			AddSpan(output, pos, val.Length, SyntaxTokenKind.Preprocessor);
		} else {
			AddSpan(output, pos, val.Length, SyntaxTokenKind.String);
		}
	}

	private static int FindUnquotedHashComment(ReadOnlySpan<char> slice) {
		bool inQ = false;
		char q = '\0';
		for (int i = 0; i < slice.Length; i++) {
			char c = slice[i];
			if (inQ) {
				if (c == '\\' && q == '"' && i + 1 < slice.Length) {
					i++;
				} else if (c == q) {
					inQ = false;
				}
			} else if (c is '"' or '\'') {
				inQ = true;
				q = c;
			} else if (c == '#' && i > 0 && slice[i - 1] is ' ' or '\t') {
				return i;
			}
		}
		return -1;
	}

	private static void TokenizeTomlLine(ReadOnlySpan<char> line, SyntaxLineState startState, List<SyntaxSpan> output) {
		int i = 0;
		int len = line.Length;
		if (startState.StateKind == (byte)SyntaxBlockStateKind.TripleDoubleQuoteString) {
			int end = ConsumeContinuationState(line, SyntaxBlockStateKind.TripleDoubleQuoteString, SyntaxGrammarFlags.None, output);
			if (end >= len) {
				return;
			}
			i = end;
		} else if (startState.StateKind == (byte)SyntaxBlockStateKind.TripleSingleQuoteString) {
			int end = ConsumeContinuationState(line, SyntaxBlockStateKind.TripleSingleQuoteString, SyntaxGrammarFlags.None, output);
			if (end >= len) {
				return;
			}
			i = end;
		}

		int ws = i;
		while (ws < len && line[ws] is ' ' or '\t') {
			ws++;
		}
		if (ws >= len) {
			return;
		}
		if (line[ws] == '#') {
			AddSpan(output, ws, len - ws, SyntaxTokenKind.Comment);
			return;
		}
		if (line[ws] == '[') {
			int closeRel = line[ws..].LastIndexOf(']');
			int end = closeRel >= 0 ? (ws + closeRel + 1) : len;
			AddSpan(output, ws, end - ws, SyntaxTokenKind.Type);
			if (end < len) {
				int hashRel = line[end..].IndexOf('#');
				if (hashRel >= 0) {
					AddSpan(output, end + hashRel, len - (end + hashRel), SyntaxTokenKind.Comment);
				}
			}
			return;
		}

		i = ws;
		bool afterEquals = false;
		while (i < len) {
			char c = line[i];
			if (c is ' ' or '\t') {
				i++;
				continue;
			}
			if (c == '#') {
				AddSpan(output, i, len - i, SyntaxTokenKind.Comment);
				return;
			}
			if (c == '=') {
				AddSpan(output, i, 1, SyntaxTokenKind.Operator);
				afterEquals = true;
				i++;
				continue;
			}
			if (c == '"' && i + 2 < len && line[i + 1] == '"' && line[i + 2] == '"') {
				int rel = line[(i + 3)..].IndexOf("\"\"\"", StringComparison.Ordinal);
				int end = rel < 0 ? len : (i + 3 + rel + 3);
				AddSpan(output, i, end - i, SyntaxTokenKind.String);
				i = end;
				continue;
			}
			if (c == '\'' && i + 2 < len && line[i + 1] == '\'' && line[i + 2] == '\'') {
				int rel = line[(i + 3)..].IndexOf("'''", StringComparison.Ordinal);
				int end = rel < 0 ? len : (i + 3 + rel + 3);
				AddSpan(output, i, end - i, SyntaxTokenKind.String);
				i = end;
				continue;
			}
			if (c is '"' or '\'') {
				int end = SkipQuotedString(line, i + 1, c, allowEscape: c == '"');
				AddSpan(output, i, end - i, afterEquals ? SyntaxTokenKind.String : SyntaxTokenKind.Attribute);
				i = end;
				continue;
			}
			if (!afterEquals && (IsIdentifierStart(c) || c == '-')) {
				int end = i + 1;
				while (end < len && (IsIdentifierPart(line[end], allowDash: true) || line[end] == '.')) {
					end++;
				}
				AddSpan(output, i, end - i, SyntaxTokenKind.Attribute);
				i = end;
				continue;
			}
			if (char.IsDigit(c)) {
				int end = ScanNumber(line, i);
				AddSpan(output, i, end - i, SyntaxTokenKind.Number);
				i = end;
				continue;
			}
			if (char.IsLetter(c)) {
				int end = i + 1;
				while (end < len && char.IsLetterOrDigit(line[end])) {
					end++;
				}
				ReadOnlySpan<char> w = line.Slice(i, end - i);
				if (w.SequenceEqual("true") || w.SequenceEqual("false")) {
					AddSpan(output, i, end - i, SyntaxTokenKind.Keyword);
				}
				i = end;
				continue;
			}
			i++;
		}
	}

	private static void TokenizeIniLine(ReadOnlySpan<char> line, List<SyntaxSpan> output) {
		int len = line.Length;
		int ws = 0;
		while (ws < len && line[ws] is ' ' or '\t') {
			ws++;
		}
		if (ws >= len) {
			return;
		}
		if (line[ws] is ';' or '#') {
			AddSpan(output, ws, len - ws, SyntaxTokenKind.Comment);
			return;
		}
		if (line[ws] == '[') {
			int closeRel = line[ws..].LastIndexOf(']');
			int end = closeRel >= 0 ? (ws + closeRel + 1) : len;
			AddSpan(output, ws, end - ws, SyntaxTokenKind.Type);
			return;
		}
		int eqIdx = line[ws..].IndexOf('=');
		if (eqIdx > 0) {
			int keyEnd = ws + eqIdx;
			AddSpan(output, ws, keyEnd - ws, SyntaxTokenKind.Attribute);
			AddSpan(output, keyEnd, 1, SyntaxTokenKind.Operator);
			int valStart = keyEnd + 1;
			while (valStart < len && line[valStart] is ' ' or '\t') {
				valStart++;
			}
			ReadOnlySpan<char> val = line[valStart..].TrimEnd();
			if (!val.IsEmpty) {
				if (val.Equals("true", StringComparison.OrdinalIgnoreCase) || val.Equals("false", StringComparison.OrdinalIgnoreCase) || val.Equals("yes", StringComparison.OrdinalIgnoreCase) || val.Equals("no", StringComparison.OrdinalIgnoreCase)) {
					AddSpan(output, valStart, val.Length, SyntaxTokenKind.Keyword);
				} else if (char.IsDigit(val[0])) {
					AddSpan(output, valStart, val.Length, SyntaxTokenKind.Number);
				} else {
					AddSpan(output, valStart, val.Length, SyntaxTokenKind.String);
				}
			}
		}
	}

	private void TokenizeInnoSetupLine(ReadOnlySpan<char> line, SyntaxLineState startState, List<SyntaxSpan> output) {
		int len = line.Length;
		int ws = 0;
		while (ws < len && line[ws] is ' ' or '\t') {
			ws++;
		}
		if (ws >= len) {
			return;
		}
		if (line[ws] == '[') {
			int closeRel = line[ws..].LastIndexOf(']');
			if (closeRel > 0) {
				AddSpan(output, ws, closeRel + 1, SyntaxTokenKind.Type);
				return;
			}
		}
		if (startState.StateKind == (byte)SyntaxBlockStateKind.InnoCodeSection) {
			TokenizeStandardLine(line, pascalFallbackGrammar, default, output);
			return;
		}
		if (line[ws] == ';') {
			AddSpan(output, ws, len - ws, SyntaxTokenKind.Comment);
			return;
		}
		if (line[ws] == '#') {
			int end = ws + 1;
			while (end < len && char.IsLetter(line[end])) {
				end++;
			}
			AddSpan(output, ws, end - ws, SyntaxTokenKind.Preprocessor);
			TokenizeInnoConstantsAndStrings(line, end, output);
			return;
		}
		// 键值段：AppName=xxx 或 Source: "xxx"; Flags: ignoreversion
		int i = ws;
		while (i < len) {
			if (line[i] == ';') {
				AddSpan(output, i, 1, SyntaxTokenKind.Operator);
				i++;
				continue;
			}
			if (line[i] is ' ' or '\t') {
				i++;
				continue;
			}
			if (IsIdentifierStart(line[i])) {
				int keyEnd = i + 1;
				while (keyEnd < len && IsIdentifierPart(line[keyEnd], allowDash: false)) {
					keyEnd++;
				}
				if (keyEnd < len && line[keyEnd] is '=' or ':') {
					AddSpan(output, i, keyEnd - i, SyntaxTokenKind.Attribute);
					AddSpan(output, keyEnd, 1, SyntaxTokenKind.Operator);
					i = keyEnd + 1;
					// 扫描值直到下一个未引用的分号
					int valStart = i;
					bool inQ = false;
					while (i < len) {
						char vc = line[i];
						if (vc == '"') {
							inQ = !inQ;
						} else if (vc == ';' && !inQ) {
							break;
						}
						i++;
					}
					TokenizeInnoConstantsAndStrings(line[..i], valStart, output);
					continue;
				}
			}
			i++;
		}
	}

	private static void TokenizeInnoConstantsAndStrings(ReadOnlySpan<char> line, int start, List<SyntaxSpan> output) {
		int i = start;
		int len = line.Length;
		while (i < len) {
			char c = line[i];
			if (c == '{') {
				int closeRel = line[i..].IndexOf('}');
				if (closeRel > 0) {
					AddSpan(output, i, closeRel + 1, SyntaxTokenKind.Preprocessor);
					i += closeRel + 1;
					continue;
				}
			}
			if (c == '"') {
				int end = SkipQuotedString(line, i + 1, '"', allowEscape: false);
				AddSpan(output, i, end - i, SyntaxTokenKind.String);
				i = end;
				continue;
			}
			i++;
		}
	}

	private void TokenizeMarkdownLine(ReadOnlySpan<char> line, SyntaxLineState startState, List<SyntaxSpan> output) {
		ReadOnlySpan<char> trimmed = line.TrimStart();
		if (startState.StateKind == (byte)SyntaxBlockStateKind.MarkdownFence) {
			if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal)) {
				AddSpan(output, 0, line.Length, SyntaxTokenKind.Preprocessor);
				return;
			}
			SyntaxGrammarDefinition sub = GetGrammarByRegistryIndex(startState.SubGrammarIndex);
			if (sub.Id != "plaintext" && sub.Id != "markdown") {
				TokenizeLineInternal(line, sub, default, output);
			} else {
				AddSpan(output, 0, line.Length, SyntaxTokenKind.String);
			}
			return;
		}

		int ws = line.Length - trimmed.Length;
		if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal)) {
			AddSpan(output, ws, trimmed.Length, SyntaxTokenKind.Preprocessor);
			return;
		}
		if (trimmed.StartsWith('#')) {
			AddSpan(output, ws, trimmed.Length, SyntaxTokenKind.Keyword);
			return;
		}
		if (trimmed.StartsWith('>')) {
			AddSpan(output, ws, trimmed.Length, SyntaxTokenKind.Comment);
			return;
		}
		if (trimmed.Length >= 2 && (trimmed[0] is '-' or '*' or '+') && trimmed[1] == ' ') {
			AddSpan(output, ws, 1, SyntaxTokenKind.Operator);
			ws += 2;
		}
		// 行内 `code` 与 [text](url)
		int i = ws;
		while (i < line.Length) {
			if (line[i] == '`') {
				int endRel = line[(i + 1)..].IndexOf('`');
				if (endRel >= 0) {
					AddSpan(output, i, endRel + 2, SyntaxTokenKind.String);
					i += endRel + 2;
					continue;
				}
			}
			if (line[i] == '[') {
				int closeBracket = line[(i + 1)..].IndexOf(']');
				if (closeBracket >= 0) {
					int after = i + 1 + closeBracket + 1;
					AddSpan(output, i, after - i, SyntaxTokenKind.Function);
					if (after < line.Length && line[after] == '(') {
						int closeParen = line[(after + 1)..].IndexOf(')');
						if (closeParen >= 0) {
							AddSpan(output, after, closeParen + 2, SyntaxTokenKind.Attribute);
							i = after + closeParen + 2;
							continue;
						}
					}
					i = after;
					continue;
				}
			}
			i++;
		}
	}

	private static void TokenizeDiffLine(ReadOnlySpan<char> line, List<SyntaxSpan> output) {
		if (line.StartsWith("diff ", StringComparison.Ordinal)
			|| line.StartsWith("index ", StringComparison.Ordinal)
			|| line.StartsWith("--- ", StringComparison.Ordinal)
			|| line.StartsWith("+++ ", StringComparison.Ordinal)
			|| line.StartsWith("new file", StringComparison.Ordinal)
			|| line.StartsWith("deleted file", StringComparison.Ordinal)) {
			AddSpan(output, 0, line.Length, SyntaxTokenKind.Keyword);
			return;
		}
		if (line.StartsWith("@@", StringComparison.Ordinal)) {
			AddSpan(output, 0, line.Length, SyntaxTokenKind.Preprocessor);
			return;
		}
		if (line[0] == '+') {
			AddSpan(output, 0, line.Length, SyntaxTokenKind.DiffAdded);
			return;
		}
		if (line[0] == '-') {
			AddSpan(output, 0, line.Length, SyntaxTokenKind.DiffDeleted);
		}
	}

	private static void TokenizeLogLine(ReadOnlySpan<char> line, List<SyntaxSpan> output) {
		int i = 0;
		int len = line.Length;

		// 检测堆栈行
		ReadOnlySpan<char> trimmed = line.TrimStart();
		if (trimmed.StartsWith("at ", StringComparison.Ordinal) || trimmed.StartsWith("---> ", StringComparison.Ordinal)) {
			AddSpan(output, 0, len, SyntaxTokenKind.DiffDeleted);
			return;
		}

		// 行首时间戳（例如 2026-12-31 18:00:00.123）
		if (len >= 8 && char.IsDigit(line[0]) && char.IsDigit(line[1])) {
			int tsEnd = 0;
			while (tsEnd < len && (char.IsDigit(line[tsEnd]) || line[tsEnd] is '-' or '/' or ':' or '.' or 'T' or 'Z' or '+')) {
				tsEnd++;
			}
			if (tsEnd >= 8 && (line[..tsEnd].IndexOf(':') >= 0 || line[..tsEnd].IndexOf('-') >= 0)) {
				AddSpan(output, 0, tsEnd, SyntaxTokenKind.Number);
				i = tsEnd;
			}
		}

		while (i < len) {
			char c = line[i];
			if (c == '0' && i + 2 < len && line[i + 1] is 'x' or 'X' && IsHexDigit(line[i + 2])) {
				int end = ScanNumber(line, i);
				AddSpan(output, i, end - i, SyntaxTokenKind.Number);
				i = end;
				continue;
			}
			if (c == '"') {
				int end = SkipQuotedString(line, i + 1, '"', allowEscape: true);
				AddSpan(output, i, end - i, SyntaxTokenKind.String);
				i = end;
				continue;
			}
			if (IsIdentifierStart(c)) {
				int end = i + 1;
				while (end < len && (char.IsLetterOrDigit(line[end]) || line[end] is '_' or '.')) {
					end++;
				}
				ReadOnlySpan<char> w = line.Slice(i, end - i);
				if (w.Equals("ERROR", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("FATAL", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("CRITICAL", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("ERR", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("FAIL", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("FAILED", StringComparison.OrdinalIgnoreCase)
					|| w.EndsWith("Exception", StringComparison.Ordinal)) {
					AddSpan(output, i, end - i, SyntaxTokenKind.DiffDeleted);
				} else if (w.Equals("WARN", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("WARNING", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("WRN", StringComparison.OrdinalIgnoreCase)) {
					AddSpan(output, i, end - i, SyntaxTokenKind.Warning);
				} else if (w.Equals("INFO", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("INF", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("SUCCESS", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("OK", StringComparison.Ordinal)) {
					AddSpan(output, i, end - i, SyntaxTokenKind.DiffAdded);
				} else if (w.Equals("DEBUG", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("DBG", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("TRACE", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("VERBOSE", StringComparison.OrdinalIgnoreCase)) {
					AddSpan(output, i, end - i, SyntaxTokenKind.Comment);
				}
				i = end;
				continue;
			}
			i++;
		}
	}

	private static void TokenizeCsvLine(ReadOnlySpan<char> line, List<SyntaxSpan> output) {
		char delimiter = line.IndexOf('\t') >= 0 ? '\t' : ',';
		int i = 0;
		int len = line.Length;
		int colIdx = 0;
		while (i < len) {
			int start = i;
			if (line[i] == '"') {
				i++;
				while (i < len) {
					if (line[i] == '"') {
						if (i + 1 < len && line[i + 1] == '"') {
							i += 2;
						} else {
							i++;
							break;
						}
					} else {
						i++;
					}
				}
			} else {
				while (i < len && line[i] != delimiter) {
					i++;
				}
			}
			if (i > start) {
				SyntaxTokenKind kind = (colIdx % 3) switch {
					0 => SyntaxTokenKind.Plain,
					1 => SyntaxTokenKind.Attribute,
					_ => SyntaxTokenKind.String,
				};
				AddSpan(output, start, i - start, kind);
			}
			if (i < len && line[i] == delimiter) {
				AddSpan(output, i, 1, SyntaxTokenKind.Operator);
				i++;
				colIdx++;
			}
		}
	}

	private static void TokenizeBatchLine(ReadOnlySpan<char> line, List<SyntaxSpan> output) {
		int len = line.Length;
		int ws = 0;
		while (ws < len && line[ws] is ' ' or '\t') {
			ws++;
		}
		if (ws >= len) {
			return;
		}
		if (line[ws] == '@' && ws + 1 < len) {
			AddSpan(output, ws, 1, SyntaxTokenKind.Preprocessor);
			ws++;
		}
		ReadOnlySpan<char> rest = line[ws..];
		if (rest.StartsWith("::", StringComparison.Ordinal)
			|| (rest.StartsWith("rem", StringComparison.OrdinalIgnoreCase) && (rest.Length == 3 || rest[3] is ' ' or '\t'))) {
			AddSpan(output, ws, len - ws, SyntaxTokenKind.Comment);
			return;
		}
		if (rest[0] == ':') {
			AddSpan(output, ws, len - ws, SyntaxTokenKind.Type);
			return;
		}

		int i = ws;
		while (i < len) {
			char c = line[i];
			if (c == '%') {
				int end = i + 1;
				if (end < len && line[end] == '~') {
					end++;
					while (end < len && line[end] is 'd' or 'p' or 'n' or 'x' or 'f' or 's' or 'a' or 't' or 'z') {
						end++;
					}
					if (end < len && char.IsDigit(line[end])) {
						end++;
					}
				} else if (end < len && char.IsDigit(line[end])) {
					end++;
				} else {
					int closeRel = line[end..].IndexOf('%');
					end = closeRel >= 0 ? (end + closeRel + 1) : end;
				}
				AddSpan(output, i, end - i, SyntaxTokenKind.Attribute);
				i = end;
				continue;
			}
			if (c == '"') {
				int end = SkipQuotedString(line, i + 1, '"', allowEscape: false);
				AddSpan(output, i, end - i, SyntaxTokenKind.String);
				i = end;
				continue;
			}
			if (IsIdentifierStart(c)) {
				int end = i + 1;
				while (end < len && IsIdentifierPart(line[end], allowDash: false)) {
					end++;
				}
				string w = line.Slice(i, end - i).ToString();
				if (w.Equals("if", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("else", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("for", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("in", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("do", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("goto", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("call", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("exit", StringComparison.OrdinalIgnoreCase)) {
					AddSpan(output, i, end - i, SyntaxTokenKind.ControlKeyword);
				} else if (w.Equals("set", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("setlocal", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("endlocal", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("echo", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("exist", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("defined", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("not", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("errorlevel", StringComparison.OrdinalIgnoreCase)
					|| w.Equals("pause", StringComparison.OrdinalIgnoreCase)) {
					AddSpan(output, i, end - i, SyntaxTokenKind.Keyword);
				}
				i = end;
				continue;
			}
			i++;
		}
	}

	private static void TokenizePowerShellLine(
		ReadOnlySpan<char> line,
		SyntaxGrammarDefinition grammar,
		SyntaxLineState startState,
		List<SyntaxSpan> output
	) {
		int i = 0;
		int len = line.Length;
		if (startState.StateKind == (byte)SyntaxBlockStateKind.BlockComment) {
			int end = ConsumeContinuationState(line, SyntaxBlockStateKind.BlockComment, grammar.Flags, output);
			if (end >= len) {
				return;
			}
			i = end;
		}
		while (i < len) {
			char c = line[i];
			if (c == '<' && i + 1 < len && line[i + 1] == '#') {
				int rel = line[(i + 2)..].IndexOf("#>", StringComparison.Ordinal);
				int end = rel < 0 ? len : (i + 2 + rel + 2);
				AddSpan(output, i, end - i, SyntaxTokenKind.Comment);
				i = end;
				continue;
			}
			if (c == '#') {
				AddSpan(output, i, len - i, SyntaxTokenKind.Comment);
				return;
			}
			if (c == '$' && i + 1 < len && (IsIdentifierStart(line[i + 1]) || line[i + 1] is '?' or '_' or '{')) {
				int end = i + 2;
				if (line[i + 1] == '{') {
					int closeRel = line[end..].IndexOf('}');
					end = closeRel < 0 ? len : (end + closeRel + 1);
				} else {
					while (end < len && (IsIdentifierPart(line[end], allowDash: false) || line[end] == ':')) {
						end++;
					}
				}
				AddSpan(output, i, end - i, SyntaxTokenKind.Attribute);
				i = end;
				continue;
			}
			if (c == '[' && i + 1 < len && char.IsLetter(line[i + 1])) {
				int closeRel = line[(i + 1)..].IndexOf(']');
				if (closeRel > 0 && closeRel < 48) {
					AddSpan(output, i, closeRel + 2, SyntaxTokenKind.Type);
					i += closeRel + 2;
					continue;
				}
			}
			if (c == '-' && (i == 0 || line[i - 1] is ' ' or '\t') && i + 1 < len && char.IsLetter(line[i + 1])) {
				int end = i + 2;
				while (end < len && IsIdentifierPart(line[end], allowDash: true)) {
					end++;
				}
				AddSpan(output, i, end - i, SyntaxTokenKind.Preprocessor);
				i = end;
				continue;
			}
			if (c is '"' or '\'') {
				int end = SkipQuotedString(line, i + 1, c, allowEscape: c == '"');
				AddSpan(output, i, end - i, SyntaxTokenKind.String);
				i = end;
				continue;
			}
			if (char.IsDigit(c)) {
				int end = ScanNumber(line, i);
				AddSpan(output, i, end - i, SyntaxTokenKind.Number);
				i = end;
				continue;
			}
			if (IsIdentifierStart(c)) {
				int end = i + 1;
				while (end < len && IsIdentifierPart(line[end], allowDash: true)) {
					end++;
				}
				string word = line.Slice(i, end - i).ToString();
				if (grammar.ControlKeywordSet.Contains(word)) {
					AddSpan(output, i, end - i, SyntaxTokenKind.ControlKeyword);
				} else if (grammar.KeywordSet.Contains(word)) {
					AddSpan(output, i, end - i, SyntaxTokenKind.Keyword);
				} else if (word.Contains('-', StringComparison.Ordinal)) {
					AddSpan(output, i, end - i, SyntaxTokenKind.Function);
				}
				i = end;
				continue;
			}
			if (IsOperatorChar(c)) {
				AddSpan(output, i, 1, SyntaxTokenKind.Operator);
			}
			i++;
		}
	}

	private static void TokenizeDockerfileLine(ReadOnlySpan<char> line, SyntaxGrammarDefinition grammar, List<SyntaxSpan> output) {
		int len = line.Length;
		int ws = 0;
		while (ws < len && line[ws] is ' ' or '\t') {
			ws++;
		}
		if (ws >= len) {
			return;
		}
		if (line[ws] == '#') {
			AddSpan(output, ws, len - ws, SyntaxTokenKind.Comment);
			return;
		}
		int cmdEnd = ws;
		while (cmdEnd < len && char.IsLetter(line[cmdEnd])) {
			cmdEnd++;
		}
		if (cmdEnd > ws) {
			string cmd = line.Slice(ws, cmdEnd - ws).ToString();
			if (grammar.KeywordSet.Contains(cmd)) {
				AddSpan(output, ws, cmdEnd - ws, SyntaxTokenKind.Keyword);
			}
		}
		int i = cmdEnd;
		while (i < len) {
			if (line[i] is '"' or '\'') {
				int end = SkipQuotedString(line, i + 1, line[i], allowEscape: true);
				AddSpan(output, i, end - i, SyntaxTokenKind.String);
				i = end;
				continue;
			}
			if (line[i] == '$' && i + 1 < len) {
				int end = i + 2;
				while (end < len && (IsIdentifierPart(line[end], allowDash: false) || line[end] is '{' or '}')) {
					end++;
				}
				AddSpan(output, i, end - i, SyntaxTokenKind.Attribute);
				i = end;
				continue;
			}
			i++;
		}
	}

	private static void TokenizeCssLine(
		ReadOnlySpan<char> line,
		SyntaxGrammarDefinition grammar,
		SyntaxLineState startState,
		List<SyntaxSpan> output
	) {
		int i = 0;
		int len = line.Length;
		if (startState.StateKind == (byte)SyntaxBlockStateKind.BlockComment) {
			int end = ConsumeContinuationState(line, SyntaxBlockStateKind.BlockComment, grammar.Flags, output);
			if (end >= len) {
				return;
			}
			i = end;
		}
		while (i < len) {
			char c = line[i];
			if (c == '/' && i + 1 < len && line[i + 1] == '*') {
				int rel = line[(i + 2)..].IndexOf("*/", StringComparison.Ordinal);
				int end = rel < 0 ? len : (i + 2 + rel + 2);
				AddSpan(output, i, end - i, SyntaxTokenKind.Comment);
				i = end;
				continue;
			}
			if (c == '/' && i + 1 < len && line[i + 1] == '/') {
				AddSpan(output, i, len - i, SyntaxTokenKind.Comment);
				return;
			}
			if (c is '"' or '\'') {
				int end = SkipQuotedString(line, i + 1, c, allowEscape: true);
				AddSpan(output, i, end - i, SyntaxTokenKind.String);
				i = end;
				continue;
			}
			if (c == '#' && i + 1 < len && IsHexDigit(line[i + 1])) {
				int end = i + 2;
				while (end < len && IsHexDigit(line[end])) {
					end++;
				}
				AddSpan(output, i, end - i, SyntaxTokenKind.Number);
				i = end;
				continue;
			}
			if (c == '@' && i + 1 < len && char.IsLetter(line[i + 1])) {
				int end = i + 2;
				while (end < len && IsIdentifierPart(line[end], allowDash: true)) {
					end++;
				}
				AddSpan(output, i, end - i, SyntaxTokenKind.Preprocessor);
				i = end;
				continue;
			}
			if (char.IsDigit(c)) {
				int end = ScanNumber(line, i);
				while (end < len && (char.IsLetter(line[end]) || line[end] == '%')) {
					end++;
				}
				AddSpan(output, i, end - i, SyntaxTokenKind.Number);
				i = end;
				continue;
			}
			if (IsIdentifierStart(c) || (c == '-' && i + 1 < len && line[i + 1] == '-')) {
				int end = i + 1;
				while (end < len && IsIdentifierPart(line[end], allowDash: true)) {
					end++;
				}
				int probe = end;
				while (probe < len && line[probe] is ' ' or '\t') {
					probe++;
				}
				if (probe < len && line[probe] == ':') {
					AddSpan(output, i, end - i, SyntaxTokenKind.Attribute);
				} else if (probe < len && line[probe] == '(') {
					AddSpan(output, i, end - i, SyntaxTokenKind.Function);
				} else {
					string w = line.Slice(i, end - i).ToString();
					if (grammar.KeywordSet.Contains(w)) {
						AddSpan(output, i, end - i, SyntaxTokenKind.Keyword);
					}
				}
				i = end;
				continue;
			}
			i++;
		}
	}

	private static void TokenizeAsmLine(ReadOnlySpan<char> line, SyntaxGrammarDefinition grammar, List<SyntaxSpan> output) {
		int i = 0;
		int len = line.Length;
		while (i < len) {
			char c = line[i];
			if (c == ';' || (c == '#' && i == 0)) {
				AddSpan(output, i, len - i, SyntaxTokenKind.Comment);
				return;
			}
			if (c is '"' or '\'') {
				int end = SkipQuotedString(line, i + 1, c, allowEscape: true);
				AddSpan(output, i, end - i, SyntaxTokenKind.String);
				i = end;
				continue;
			}
			if (char.IsDigit(c)) {
				int end = ScanNumber(line, i);
				if (end < len && line[end] is 'h' or 'H') {
					end++;
				}
				AddSpan(output, i, end - i, SyntaxTokenKind.Number);
				i = end;
				continue;
			}
			if (IsIdentifierStart(c) || c == '.') {
				int end = i + 1;
				while (end < len && IsIdentifierPart(line[end], allowDash: false)) {
					end++;
				}
				if (end < len && line[end] == ':') {
					AddSpan(output, i, end - i + 1, SyntaxTokenKind.Type);
					i = end + 1;
					continue;
				}
				string w = line.Slice(i, end - i).ToString();
				if (grammar.ControlKeywordSet.Contains(w)) {
					AddSpan(output, i, end - i, SyntaxTokenKind.ControlKeyword);
				} else if (grammar.KeywordSet.Contains(w)) {
					AddSpan(output, i, end - i, SyntaxTokenKind.Keyword);
				} else if (grammar.TypeSet.Contains(w)) {
					AddSpan(output, i, end - i, SyntaxTokenKind.Attribute);
				}
				i = end;
				continue;
			}
			i++;
		}
	}
}
