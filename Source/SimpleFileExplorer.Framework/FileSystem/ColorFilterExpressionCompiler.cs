using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace SimpleFileExplorer.Framework.FileSystem;

public enum NumericCompareOp : byte {
	Equal = 0,
	NotEqual = 1,
	Greater = 2,
	GreaterOrEqual = 3,
	Less = 4,
	LessOrEqual = 5,
	RangeInclusive = 6,
}

public readonly record struct ColorFilterEvaluationContext(
	DateTime NowLocal,
	Func<string, FolderStructureState> FolderStateResolver,
	Func<string, long> DirectorySizeResolver
);

public delegate bool CompiledRuleTermPredicate(in FileEntry entry, in ColorFilterEvaluationContext context);

/// <summary>
/// SFE 现代颜色过滤器表达式编译器：
/// 语法正交直观、零历史包袱，预编译为无分配委托链供虚拟化视口微秒级求值。
/// <para>
/// 支持语法：
/// <list type="bullet">
/// <item><c>// 注释</c>：行尾任意说明文字；</item>
/// <item>逻辑组合：<c>|</c> 表示或（OR）；空格或 <c>&amp;&amp;</c> 连接多个条件表示且（AND）；条件前加 <c>!</c> 取反；</item>
/// <item>名称通配列表：<c>*.exe; *.bat; *.ps1</c> 或 <c>name:report_*.csv</c>（分号连接多个文件名通配模式）；</item>
/// <item>正则匹配：<c>regex:^v\d+\.\d+</c>；</item>
/// <item>项目类型：<c>type:dir</c>（或 <c>type:folder</c>）、<c>type:file</c>；</item>
/// <item>目录结构：<c>folder:empty</c>、<c>folder:leaf</c>（别名 <c>nosubs</c>）、<c>folder:branch</c>（别名 <c>hassubs</c>）；</item>
/// <item>文件属性：<c>attr:reparse</c>（别名 <c>junction</c>/<c>symlink</c>）、<c>hidden</c>、<c>system</c>、<c>readonly</c>、<c>encrypted</c>、<c>compressed</c>、<c>archive</c>；</item>
/// <item>长度判断：<c>pathlen:&gt;=260</c>、<c>namelen:&gt;80</c>；</item>
/// <item>容量判断：<c>size:0</c>、<c>size:&gt;=100MB</c>、<c>size:1MB..50MB</c>（支持 B/KB/MB/GB/TB）；</item>
/// <item>时间距今：<c>modified:&lt;=30m</c>（别名 <c>age:</c>）、<c>modified:today</c>、<c>modified:yesterday</c>、<c>created:&lt;=7d</c>（支持 s/m/h/d/w）。</item>
/// </list>
/// </para>
/// </summary>
public sealed class CompiledColorFilterExpression {
	private readonly CompiledRuleTermPredicate[][] orBranches;

	public bool IsValid { get; }

	public bool NeedsFolderStructureProbe { get; }

	public string? ErrorMessage { get; }

	public string HumanSummary { get; }

	internal CompiledColorFilterExpression(
		bool isValid,
		bool needsFolderStructureProbe,
		string? errorMessage,
		string humanSummary,
		CompiledRuleTermPredicate[][] orBranches
	) {
		IsValid = isValid;
		NeedsFolderStructureProbe = needsFolderStructureProbe;
		ErrorMessage = errorMessage;
		HumanSummary = humanSummary;
		this.orBranches = orBranches;
	}

	public bool IsMatch(in FileEntry entry, in ColorFilterEvaluationContext context) {
		if (!IsValid || orBranches.Length == 0) {
			return false;
		}

		for (int b = 0; b < orBranches.Length; b++) {
			CompiledRuleTermPredicate[] andTerms = orBranches[b];
			bool allMatched = true;
			for (int t = 0; t < andTerms.Length; t++) {
				if (!andTerms[t](in entry, in context)) {
					allMatched = false;
					break;
				}
			}
			if (allMatched) {
				return true;
			}
		}

		return false;
	}
}

public static class ColorFilterExpressionCompiler {
	public static CompiledColorFilterExpression Compile(string? rawExpression) {
		string codeOnly = StripTrailingComment(rawExpression, out _).Trim();
		if (codeOnly.Length == 0) {
			return Invalid(AppStrings.ColorFilter_Err_EmptyExpression);
		}

		List<string> rawOrBranches = SplitTopLevelOrBranches(codeOnly);
		List<CompiledRuleTermPredicate[]> compiledBranches = new(rawOrBranches.Count);
		StringBuilder summaryBuilder = new();
		bool needsFolderProbe = false;

		for (int b = 0; b < rawOrBranches.Count; b++) {
			string branchText = rawOrBranches[b].Trim();
			if (branchText.Length == 0) {
				continue;
			}

			List<string> tokens = TokenizeAndBranch(branchText);
			if (tokens.Count == 0) {
				continue;
			}

			List<CompiledRuleTermPredicate> andPredicates = new(tokens.Count);
			List<string> termSummaries = new(tokens.Count);

			for (int i = 0; i < tokens.Count; i++) {
				string token = tokens[i];
				if (string.Equals(token, "&&", StringComparison.Ordinal)
					|| string.Equals(token, "AND", StringComparison.OrdinalIgnoreCase)) {
					continue;
				}

				if (!TryCompileSingleTerm(
					token,
					out CompiledRuleTermPredicate? predicate,
					out string termDesc,
					out bool termNeedsFolderProbe,
					out string? error)) {
					return Invalid(error ?? LocalizationManager.Format(nameof(AppStrings.ColorFilter_Err_ParseTokenFormat), "Unable to parse condition: {0}", token));
				}

				if (predicate is not null) {
					andPredicates.Add(predicate);
					termSummaries.Add(termDesc);
					if (termNeedsFolderProbe) {
						needsFolderProbe = true;
					}
				}
			}

			if (andPredicates.Count == 0) {
				return Invalid(AppStrings.ColorFilter_Err_EmptyBranch);
			}

			compiledBranches.Add(andPredicates.ToArray());
			if (summaryBuilder.Length > 0) {
				_ = summaryBuilder.Append(AppStrings.ColorFilter_Summary_OrSeparator);
			}
			_ = summaryBuilder.Append(string.Join(AppStrings.ColorFilter_Summary_AndSeparator, termSummaries));
		}

		if (compiledBranches.Count == 0) {
			return Invalid(AppStrings.ColorFilter_Err_NoValidConditions);
		}

		return new CompiledColorFilterExpression(
			isValid: true,
			needsFolderStructureProbe: needsFolderProbe,
			errorMessage: null,
			humanSummary: summaryBuilder.ToString(),
			orBranches: compiledBranches.ToArray()
		);
	}

	public static string StripTrailingComment(string? raw, out string? commentText) {
		commentText = null;
		if (string.IsNullOrEmpty(raw)) {
			return string.Empty;
		}

		int idx = raw.IndexOf("//", StringComparison.Ordinal);
		if (idx < 0) {
			return raw;
		}

		commentText = raw[(idx + 2)..].Trim();
		return raw[..idx];
	}

	private static CompiledColorFilterExpression Invalid(string error) => new(
			isValid: false,
			needsFolderStructureProbe: false,
			errorMessage: error,
			humanSummary: error,
			orBranches: []
		);

	private static List<string> SplitTopLevelOrBranches(string code) {
		// 注意：attr:hidden|system 内部的 '|' 是属性位或，顶层两边有空格的 ' | ' 或独立 '|'（不在紧跟冒号的属性列表中）才拆分支
		List<string> branches = [];
		int start = 0;
		bool inQuotes = false;

		for (int i = 0; i < code.Length; i++) {
			char ch = code[i];
			if (ch == '"') {
				inQuotes = !inQuotes;
				continue;
			}
			if (inQuotes) {
				continue;
			}

			if (ch == '|' && (i + 1 >= code.Length || code[i + 1] != '|')) {
				if (IsInsideColonValueToken(code, i)) {
					continue;
				}
				branches.Add(code[start..i]);
				start = i + 1;
			} else if (ch == '|' && i + 1 < code.Length && code[i + 1] == '|') {
				branches.Add(code[start..i]);
				i++;
				start = i + 1;
			}
		}

		branches.Add(code[start..]);
		return branches;
	}

	private static bool IsInsideColonValueToken(string code, int pipeIndex) {
		// 向左找最近的空白或冒号：若先遇到 `attr:` 或 `ext:` 则属于单原子内部多值
		for (int i = pipeIndex - 1; i >= 0; i--) {
			char c = code[i];
			if (char.IsWhiteSpace(c)) {
				return false;
			}
			if (c == ':') {
				int keyStart = i - 1;
				while (keyStart >= 0 && (char.IsLetter(code[keyStart]) || code[keyStart] == '!')) {
					keyStart--;
				}
				string prefix = code[(keyStart + 1)..i].TrimStart('!');
				return prefix.Equals("attr", StringComparison.OrdinalIgnoreCase)
					|| prefix.Equals("ext", StringComparison.OrdinalIgnoreCase)
					|| prefix.Equals("name", StringComparison.OrdinalIgnoreCase);
			}
		}
		return false;
	}

	private static List<string> TokenizeAndBranch(string branch) {
		// 支持引号包裹含空格通配，并自动将 `*.exe; *.bat; *.ps1`（分号后紧跟空格的裸通配列表）合并为同一个通配组 Token！
		List<string> rawTokens = [];
		StringBuilder cur = new();
		bool inQuotes = false;

		for (int i = 0; i < branch.Length; i++) {
			char ch = branch[i];
			if (ch == '"') {
				inQuotes = !inQuotes;
				continue;
			}

			if (!inQuotes && char.IsWhiteSpace(ch)) {
				if (cur.Length > 0) {
					// 若当前刚以 ';' 结尾（如 "*.exe; *.bat"），吞掉分号后的空白继续拼接同一通配组
					if (cur[^1] == ';') {
						continue;
					}
					rawTokens.Add(cur.ToString());
					_ = cur.Clear();
				}
				continue;
			}

			// 若前一个 token 不含 ':' 且当前紧跟 ';'，也归入同一通配组
			if (!inQuotes && ch == ';' && cur.Length == 0 && rawTokens.Count > 0 && !rawTokens[^1].Contains(':')) {
				_ = cur.Append(rawTokens[^1]).Append(';');
				rawTokens.RemoveAt(rawTokens.Count - 1);
				continue;
			}

			// 若在 `size: >= 100MB` 或 `modified: <= 30m` 中冒号或比较符后误敲了空格，自动粘合
			if (cur.Length == 0 && rawTokens.Count > 0 && NeedsValueContinuation(rawTokens[^1])) {
				_ = cur.Append(rawTokens[^1]);
				rawTokens.RemoveAt(rawTokens.Count - 1);
			}

			_ = cur.Append(ch);
		}

		if (cur.Length > 0) {
			rawTokens.Add(cur.ToString());
		}

		return rawTokens;
	}

	private static bool NeedsValueContinuation(string prevToken) {
		if (prevToken.EndsWith(':')) {
			return true;
		}
		int colon = prevToken.IndexOf(':');
		if (colon > 0) {
			ReadOnlySpan<char> after = prevToken.AsSpan(colon + 1);
			return after is ">" or ">=" or "<" or "<=" or "=" or "==" or "!=";
		}
		return false;
	}

	private static bool TryCompileSingleTerm(
		string rawToken,
		out CompiledRuleTermPredicate? predicate,
		out string description,
		out bool needsFolderProbe,
		out string? error
	) {
		predicate = null;
		description = string.Empty;
		needsFolderProbe = false;
		error = null;

		bool negated = false;
		string token = rawToken.Trim();
		while (token.StartsWith('!')) {
			negated = !negated;
			token = token[1..].TrimStart();
		}

		if (token.Length == 0) {
			error = AppStrings.ColorFilter_Err_MissingNegationTarget;
			return false;
		}

		int colonIdx = token.IndexOf(':');
		CompiledRuleTermPredicate? innerPred;
		string innerDesc;

		if (colonIdx <= 0) {
			// 裸文件名 / 扩展名通配列表（如 *.exe;*.bat;*.ps1）
			if (!TryCompileGlobList(token, filesOnlyByDefault: false, out innerPred, out innerDesc, out error)) {
				return false;
			}
		} else {
			string key = token[..colonIdx].Trim();
			string val = token[(colonIdx + 1)..].Trim();
			if (val.Length == 0) {
				error = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Err_MissingParamFormat), "Missing value after condition '{0}:'", key);
				return false;
			}

			switch (key.ToLowerInvariant()) {
				case "name":
					if (!TryCompileGlobList(val, filesOnlyByDefault: false, out innerPred, out innerDesc, out error)) {
						return false;
					}
					break;

				case "ext":
					if (!TryCompileExtensionList(val, out innerPred, out innerDesc, out error)) {
						return false;
					}
					break;

				case "regex":
					if (!TryCompileRegex(val, out innerPred, out innerDesc, out error)) {
						return false;
					}
					break;

				case "type":
					if (!TryCompileType(val, out innerPred, out innerDesc, out error)) {
						return false;
					}
					break;

				case "folder":
					if (!TryCompileFolderStructure(val, out innerPred, out innerDesc, out error)) {
						return false;
					}
					needsFolderProbe = true;
					break;

				case "attr":
					if (!TryCompileAttributes(val, out innerPred, out innerDesc, out error)) {
						return false;
					}
					break;

				case "pathlen":
					if (!TryCompileLength(val, checkFullPath: true, out innerPred, out innerDesc, out error)) {
						return false;
					}
					break;

				case "namelen":
					if (!TryCompileLength(val, checkFullPath: false, out innerPred, out innerDesc, out error)) {
						return false;
					}
					break;

				case "size":
					if (!TryCompileSize(val, out innerPred, out innerDesc, out error)) {
						return false;
					}
					break;

				case "modified":
				case "age":
					if (!TryCompileTimeAge(val, useCreatedTime: false, out innerPred, out innerDesc, out error)) {
						return false;
					}
					break;

				case "created":
					if (!TryCompileTimeAge(val, useCreatedTime: true, out innerPred, out innerDesc, out error)) {
						return false;
					}
					break;

				default:
					error = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Err_UnknownPrefixFormat), "Unknown condition prefix '{0}:' (supported: type/folder/attr/size/modified/created/pathlen/namelen/ext/name/regex)", key);
					return false;
			}
		}

		if (innerPred is null) {
			error = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Err_CompileTokenFormat), "Unable to compile condition: {0}", rawToken);
			return false;
		}

		if (negated) {
			CompiledRuleTermPredicate captured = innerPred;
			predicate = (in FileEntry entry, in ColorFilterEvaluationContext ctx) => !captured(in entry, in ctx);
			description = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Summary_NotFormat), "NOT({0})", innerDesc);
		} else {
			predicate = innerPred;
			description = innerDesc;
		}

		return true;
	}

	private static bool TryCompileGlobList(
		string rawPatterns,
		bool filesOnlyByDefault,
		out CompiledRuleTermPredicate? predicate,
		out string description,
		out string? error
	) {
		predicate = null;
		description = string.Empty;
		error = null;

		string[] parts = rawPatterns.Split([';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		if (parts.Length == 0) {
			error = AppStrings.ColorFilter_Err_EmptyPattern;
			return false;
		}

		// 快速路径优化：若全部为纯扩展名形如 `*.exe`，直接走零通配回溯的后缀比较！
		bool allSimpleExtensions = true;
		List<string> simpleExts = new(parts.Length);
		for (int i = 0; i < parts.Length; i++) {
			string p = parts[i];
			if (p.Length >= 2 && p[0] == '*' && p[1] == '.' && p.AsSpan(2).IndexOfAny('*', '?') < 0) {
				simpleExts.Add(p[1..]);
			} else {
				allSimpleExtensions = false;
			}
		}

		if (allSimpleExtensions) {
			HashSet<string> extSet = new(simpleExts, StringComparer.OrdinalIgnoreCase);
			predicate = (in FileEntry entry, in ColorFilterEvaluationContext _) =>
				entry.Kind == FileEntryKind.File && !string.IsNullOrEmpty(entry.Extension) && extSet.Contains(entry.Extension);
			description = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Summary_ExtFormat), "Extension ∈ {{{0}}}", string.Join(", ", simpleExts));
			return true;
		}

		string[] patterns = parts;
		predicate = (in FileEntry entry, in ColorFilterEvaluationContext _) => {
			if (entry.Kind == FileEntryKind.Drive) {
				return false;
			}
			if (filesOnlyByDefault && entry.Kind != FileEntryKind.File) {
				return false;
			}
			ReadOnlySpan<char> nameSpan = entry.Name.AsSpan();
			for (int i = 0; i < patterns.Length; i++) {
				if (MatchesWildcard(nameSpan, patterns[i].AsSpan())) {
					return true;
				}
			}
			return false;
		};
		description = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Summary_NameMatchFormat), "Name matches {0}", string.Join(" / ", patterns));
		return true;
	}

	private static bool TryCompileExtensionList(
		string rawExts,
		out CompiledRuleTermPredicate? predicate,
		out string description,
		out string? error
	) {
		predicate = null;
		description = string.Empty;
		error = null;

		string[] parts = rawExts.Split([';', '|', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		if (parts.Length == 0) {
			error = AppStrings.ColorFilter_Err_MissingExt;
			return false;
		}

		HashSet<string> extSet = new(parts.Length, StringComparer.OrdinalIgnoreCase);
		List<string> normalizedLabels = new(parts.Length);
		foreach (string raw in parts) {
			string clean = raw.StartsWith("*.", StringComparison.Ordinal)
				? raw[1..]
				: (raw.StartsWith('.') ? raw : "." + raw);
			_ = extSet.Add(clean);
			normalizedLabels.Add(clean);
		}

		predicate = (in FileEntry entry, in ColorFilterEvaluationContext _) =>
			entry.Kind == FileEntryKind.File && !string.IsNullOrEmpty(entry.Extension) && extSet.Contains(entry.Extension);
		description = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Summary_ExtFormat), "Extension ∈ {{{0}}}", string.Join(", ", normalizedLabels));
		return true;
	}

	private static bool TryCompileRegex(
		string pattern,
		out CompiledRuleTermPredicate? predicate,
		out string description,
		out string? error
	) {
		predicate = null;
		description = string.Empty;
		error = null;

		try {
			Regex regex = new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(25));
			predicate = (in FileEntry entry, in ColorFilterEvaluationContext _) => {
				if (entry.Kind == FileEntryKind.Drive) {
					return false;
				}
				try {
					return regex.IsMatch(entry.Name);
				} catch (RegexMatchTimeoutException) {
					return false;
				}
			};
			description = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Summary_RegexFormat), "Regex /{0}/", pattern);
			return true;
		} catch (ArgumentException ex) {
			error = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Err_InvalidRegexFormat), "Invalid regular expression syntax: {0}", ex.Message);
			return false;
		}
	}

	private static bool TryCompileType(
		string val,
		out CompiledRuleTermPredicate? predicate,
		out string description,
		out string? error
	) {
		predicate = null;
		description = string.Empty;
		error = null;

		switch (val.ToLowerInvariant()) {
			case "dir":
			case "folder":
			case "directory":
				predicate = static (in FileEntry entry, in ColorFilterEvaluationContext _) => entry.Kind == FileEntryKind.Directory;
				description = AppStrings.ColorFilter_Summary_Folder;
				return true;

			case "file":
				predicate = static (in FileEntry entry, in ColorFilterEvaluationContext _) => entry.Kind == FileEntryKind.File;
				description = AppStrings.ColorFilter_Summary_File;
				return true;

			default:
				error = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Err_InvalidTypeFormat), "Invalid type:{0} (supported: type:dir or type:file)", val);
				return false;
		}
	}

	private static bool TryCompileFolderStructure(
		string val,
		out CompiledRuleTermPredicate? predicate,
		out string description,
		out string? error
	) {
		predicate = null;
		description = string.Empty;
		error = null;

		FolderStructureState targetState;
		switch (val.ToLowerInvariant()) {
			case "empty":
				targetState = FolderStructureState.Empty;
				description = AppStrings.ColorFilter_Summary_EmptyFolder;
				break;
			case "leaf":
			case "nosubs":
				targetState = FolderStructureState.LeafWithFiles;
				description = AppStrings.ColorFilter_Summary_LeafFolder;
				break;
			case "branch":
			case "hassubs":
				targetState = FolderStructureState.HasSubfolders;
				description = AppStrings.ColorFilter_Summary_BranchFolder;
				break;
			default:
				error = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Err_InvalidFolderFormat), "Invalid folder:{0} (supported: folder:empty, folder:leaf, or folder:branch)", val);
				return false;
		}

		predicate = (in FileEntry entry, in ColorFilterEvaluationContext ctx) =>
			entry.Kind == FileEntryKind.Directory && ctx.FolderStateResolver(entry.FullPath) == targetState;
		return true;
	}

	private static bool TryCompileAttributes(
		string val,
		out CompiledRuleTermPredicate? predicate,
		out string description,
		out string? error
	) {
		predicate = null;
		description = string.Empty;
		error = null;

		string[] parts = val.Split(['|', ';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		if (parts.Length == 0) {
			error = AppStrings.ColorFilter_Err_MissingAttr;
			return false;
		}

		FileAttributes anyMask = 0;
		List<string> labels = new(parts.Length);

		foreach (string p in parts) {
			switch (p.ToLowerInvariant()) {
				case "reparse":
				case "junction":
				case "symlink":
				case "link":
					anyMask |= FileAttributes.ReparsePoint;
					labels.Add(AppStrings.ColorFilter_Attr_Reparse);
					break;
				case "hidden":
				case "h":
					anyMask |= FileAttributes.Hidden;
					labels.Add(AppStrings.ColorFilter_Attr_Hidden);
					break;
				case "system":
				case "s":
					anyMask |= FileAttributes.System;
					labels.Add(AppStrings.ColorFilter_Attr_System);
					break;
				case "readonly":
				case "r":
					anyMask |= FileAttributes.ReadOnly;
					labels.Add(AppStrings.ColorFilter_Attr_ReadOnly);
					break;
				case "encrypted":
				case "e":
					anyMask |= FileAttributes.Encrypted;
					labels.Add(AppStrings.ColorFilter_Attr_Encrypted);
					break;
				case "compressed":
				case "c":
					anyMask |= FileAttributes.Compressed;
					labels.Add(AppStrings.ColorFilter_Attr_Compressed);
					break;
				case "archive":
				case "a":
					anyMask |= FileAttributes.Archive;
					labels.Add(AppStrings.ColorFilter_Attr_Archive);
					break;
				case "dir":
				case "d":
					anyMask |= FileAttributes.Directory;
					labels.Add(AppStrings.ColorFilter_Attr_Directory);
					break;
				default:
					error = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Err_UnknownAttrFormat), "Unknown attribute '{0}' (supported: reparse/hidden/system/readonly/encrypted/compressed/archive)", p);
					return false;
			}
		}

		predicate = (in FileEntry entry, in ColorFilterEvaluationContext _) =>
			entry.Kind != FileEntryKind.Drive && (entry.Attributes & anyMask) != 0;
		description = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Summary_AttrFormat), "Attributes: {0}", string.Join("/", labels));
		return true;
	}

	private static bool TryCompileLength(
		string val,
		bool checkFullPath,
		out CompiledRuleTermPredicate? predicate,
		out string description,
		out string? error
	) {
		predicate = null;
		description = string.Empty;

		if (!TryParseCompareOperator(val, out NumericCompareOp op, out string rhsText, out string opSymbol)) {
			error = AppStrings.ColorFilter_Err_InvalidLengthFormat;
			return false;
		}

		if (op == NumericCompareOp.RangeInclusive) {
			int dots = rhsText.IndexOf("..", StringComparison.Ordinal);
			if (!long.TryParse(rhsText[..dots], NumberStyles.Integer, CultureInfo.InvariantCulture, out long minL)
				|| !long.TryParse(rhsText[(dots + 2)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long maxL)) {
				error = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Err_InvalidLengthRangeFormat), "Invalid length range '{0}' (e.g. namelen:10..50)", rhsText);
				return false;
			}
			error = null;
			predicate = (in FileEntry entry, in ColorFilterEvaluationContext _) => {
				int len = checkFullPath ? entry.FullPath.Length : entry.Name.Length;
				return len >= minL && len <= maxL;
			};
			description = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Summary_LengthRangeFormat), "{0} ∈ [{1}, {2}]", checkFullPath ? AppStrings.ColorFilter_Summary_PathLength : AppStrings.ColorFilter_Summary_NameLength, minL, maxL);
			return true;
		}

		if (!long.TryParse(rhsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long threshold) || threshold < 0) {
			error = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Err_InvalidLengthNumberFormat), "Length value '{0}' must be a non-negative integer", rhsText);
			return false;
		}

		error = null;
		predicate = (in FileEntry entry, in ColorFilterEvaluationContext _) => {
			int len = checkFullPath ? entry.FullPath.Length : entry.Name.Length;
			return EvaluateLongCompare(len, op, threshold);
		};
		description = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Summary_LengthCompareFormat), "{0} {1} {2}", checkFullPath ? AppStrings.ColorFilter_Summary_PathLength : AppStrings.ColorFilter_Summary_NameLength, opSymbol, threshold);
		return true;
	}

	private static bool TryCompileSize(
		string val,
		out CompiledRuleTermPredicate? predicate,
		out string description,
		out string? error
	) {
		predicate = null;
		description = string.Empty;

		if (!TryParseCompareOperator(val, out NumericCompareOp op, out string rhsText, out string opSymbol)) {
			error = AppStrings.ColorFilter_Err_InvalidSizeFormat;
			return false;
		}

		if (op == NumericCompareOp.RangeInclusive) {
			int dots = rhsText.IndexOf("..", StringComparison.Ordinal);
			if (!TryParseByteSizeLiteral(rhsText[..dots], out long minBytes)
				|| !TryParseByteSizeLiteral(rhsText[(dots + 2)..], out long maxBytes)) {
				error = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Err_InvalidSizeRangeFormat), "Invalid size range '{0}' (e.g. size:1MB..50MB)", rhsText);
				return false;
			}
			error = null;
			predicate = (in FileEntry entry, in ColorFilterEvaluationContext ctx) => {
				long bytes = ResolveEntrySize(in entry, in ctx);
				return bytes >= 0 && bytes >= minBytes && bytes <= maxBytes;
			};
			description = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Summary_SizeRangeFormat), "Size ∈ [{0}, {1}]", FileFormatHelper.FormatSize(minBytes), FileFormatHelper.FormatSize(maxBytes));
			return true;
		}

		if (!TryParseByteSizeLiteral(rhsText, out long targetBytes)) {
			error = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Err_InvalidSizeValueFormat), "Unrecognized size value '{0}' (supports numbers or B/KB/MB/GB/TB suffixes)", rhsText);
			return false;
		}

		error = null;
		bool zeroFileDefault = op == NumericCompareOp.Equal && targetBytes == 0;
		predicate = (in FileEntry entry, in ColorFilterEvaluationContext ctx) => {
			if (entry.Kind == FileEntryKind.Drive) {
				return false;
			}
			// `size:0` 默认专指 0 字节空文件（空文件夹由语义更明确的 `folder:empty` 表达）
			if (zeroFileDefault && entry.Kind != FileEntryKind.File) {
				return false;
			}
			long bytes = ResolveEntrySize(in entry, in ctx);
			return bytes >= 0 && EvaluateLongCompare(bytes, op, targetBytes);
		};
		description = zeroFileDefault
			? AppStrings.ColorFilter_Summary_EmptyFile
			: LocalizationManager.Format(nameof(AppStrings.ColorFilter_Summary_SizeCompareFormat), "Size {0} {1}", opSymbol, FileFormatHelper.FormatSize(targetBytes));
		return true;
	}

	private static long ResolveEntrySize(in FileEntry entry, in ColorFilterEvaluationContext ctx) {
		if (entry.Kind == FileEntryKind.Directory) {
			return ctx.DirectorySizeResolver(entry.FullPath);
		}
		return entry.SizeBytes;
	}

	private static bool TryCompileTimeAge(
		string val,
		bool useCreatedTime,
		out CompiledRuleTermPredicate? predicate,
		out string description,
		out string? error
	) {
		predicate = null;
		description = string.Empty;
		error = null;

		string timeLabel = useCreatedTime ? AppStrings.ColorFilter_Summary_Created : AppStrings.ColorFilter_Summary_Modified;
		string lower = val.ToLowerInvariant();

		if (lower == "today") {
			predicate = (in FileEntry entry, in ColorFilterEvaluationContext ctx) => {
				DateTime dt = useCreatedTime ? entry.CreatedTime : entry.ModifiedTime;
				return dt.Year > 1980 && dt.Date == ctx.NowLocal.Date;
			};
			description = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Summary_TimeTodayFormat), "{0} today", timeLabel);
			return true;
		}

		if (lower == "yesterday") {
			predicate = (in FileEntry entry, in ColorFilterEvaluationContext ctx) => {
				DateTime dt = useCreatedTime ? entry.CreatedTime : entry.ModifiedTime;
				return dt.Year > 1980 && dt.Date == ctx.NowLocal.Date.AddDays(-1);
			};
			description = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Summary_TimeYesterdayFormat), "{0} yesterday", timeLabel);
			return true;
		}

		if (!TryParseCompareOperator(val, out NumericCompareOp op, out string rhsText, out string opSymbol)) {
			error = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Err_InvalidTimeFormat), "Invalid time condition '{0}' (e.g. modified:<=30m, modified:today, modified:>30d)", val);
			return false;
		}

		if (op == NumericCompareOp.RangeInclusive) {
			int dots = rhsText.IndexOf("..", StringComparison.Ordinal);
			if (!TryParseDurationLiteral(rhsText[..dots], out TimeSpan minSpan)
				|| !TryParseDurationLiteral(rhsText[(dots + 2)..], out TimeSpan maxSpan)) {
				error = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Err_InvalidTimeRangeFormat), "Invalid time range '{0}' (e.g. modified:1h..24h)", rhsText);
				return false;
			}
			predicate = (in FileEntry entry, in ColorFilterEvaluationContext ctx) => {
				DateTime dt = useCreatedTime ? entry.CreatedTime : entry.ModifiedTime;
				if (dt.Year <= 1980) {
					return false;
				}
				TimeSpan age = ctx.NowLocal - dt;
				return age >= minSpan && age <= maxSpan;
			};
			description = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Summary_TimeRangeFormat), "{0} age ∈ [{1}]", timeLabel, rhsText);
			return true;
		}

		// 若无显式比较符（如 `modified:30m`），按直觉解释为 `<= 30m`（最近 30 分钟内）！
		if (op == NumericCompareOp.Equal && !val.StartsWith('=')) {
			op = NumericCompareOp.LessOrEqual;
			opSymbol = "<=";
		}

		if (!TryParseDurationLiteral(rhsText, out TimeSpan thresholdSpan)) {
			error = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Err_InvalidTimeSpanFormat), "Unrecognized duration '{0}' (supports s/m/min/h/d/w or today/yesterday)", rhsText);
			return false;
		}

		TimeSpan clockSkewTolerance = TimeSpan.FromMinutes(-5);
		predicate = (in FileEntry entry, in ColorFilterEvaluationContext ctx) => {
			DateTime dt = useCreatedTime ? entry.CreatedTime : entry.ModifiedTime;
			if (dt.Year <= 1980) {
				return false;
			}
			TimeSpan age = ctx.NowLocal - dt;
			if (age < clockSkewTolerance) {
				return false;
			}
			if (age < TimeSpan.Zero) {
				age = TimeSpan.Zero;
			}
			return EvaluateLongCompare(age.Ticks, op, thresholdSpan.Ticks);
		};
		description = LocalizationManager.Format(nameof(AppStrings.ColorFilter_Summary_TimeCompareFormat), "{0} age {1} {2}", timeLabel, opSymbol, rhsText);
		return true;
	}

	private static bool TryParseCompareOperator(
		string raw,
		out NumericCompareOp op,
		out string remainder,
		out string symbol
	) {
		ReadOnlySpan<char> s = raw.AsSpan().Trim();
		if (s.IndexOf("..", StringComparison.Ordinal) > 0 && !s.StartsWith(">") && !s.StartsWith("<") && !s.StartsWith("=")) {
			op = NumericCompareOp.RangeInclusive;
			remainder = s.ToString();
			symbol = "..";
			return true;
		}

		if (s.StartsWith(">=", StringComparison.Ordinal)) {
			op = NumericCompareOp.GreaterOrEqual;
			remainder = s[2..].Trim().ToString();
			symbol = ">=";
			return remainder.Length > 0;
		}
		if (s.StartsWith("<=", StringComparison.Ordinal)) {
			op = NumericCompareOp.LessOrEqual;
			remainder = s[2..].Trim().ToString();
			symbol = "<=";
			return remainder.Length > 0;
		}
		if (s.StartsWith("!=", StringComparison.Ordinal) || s.StartsWith("<>", StringComparison.Ordinal)) {
			op = NumericCompareOp.NotEqual;
			remainder = s[2..].Trim().ToString();
			symbol = "!=";
			return remainder.Length > 0;
		}
		if (s.StartsWith("==", StringComparison.Ordinal)) {
			op = NumericCompareOp.Equal;
			remainder = s[2..].Trim().ToString();
			symbol = "=";
			return remainder.Length > 0;
		}
		if (s.StartsWith(">", StringComparison.Ordinal)) {
			op = NumericCompareOp.Greater;
			remainder = s[1..].Trim().ToString();
			symbol = ">";
			return remainder.Length > 0;
		}
		if (s.StartsWith("<", StringComparison.Ordinal)) {
			op = NumericCompareOp.Less;
			remainder = s[1..].Trim().ToString();
			symbol = "<";
			return remainder.Length > 0;
		}
		if (s.StartsWith("=", StringComparison.Ordinal)) {
			op = NumericCompareOp.Equal;
			remainder = s[1..].Trim().ToString();
			symbol = "=";
			return remainder.Length > 0;
		}

		op = NumericCompareOp.Equal;
		remainder = s.ToString();
		symbol = "=";
		return remainder.Length > 0;
	}

	private static bool EvaluateLongCompare(long lhs, NumericCompareOp op, long rhs) => op switch {
		NumericCompareOp.Equal => lhs == rhs,
		NumericCompareOp.NotEqual => lhs != rhs,
		NumericCompareOp.Greater => lhs > rhs,
		NumericCompareOp.GreaterOrEqual => lhs >= rhs,
		NumericCompareOp.Less => lhs < rhs,
		NumericCompareOp.LessOrEqual => lhs <= rhs,
		_ => false,
	};

	private static bool TryParseByteSizeLiteral(string raw, out long bytes) {
		bytes = 0;
		ReadOnlySpan<char> s = raw.AsSpan().Trim();
		if (s.IsEmpty) {
			return false;
		}

		int unitStart = s.Length;
		while (unitStart > 0 && char.IsLetter(s[unitStart - 1])) {
			unitStart--;
		}

		ReadOnlySpan<char> numPart = s[..unitStart].Trim();
		ReadOnlySpan<char> unitPart = s[unitStart..].Trim();

		if (!double.TryParse(numPart, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) || val < 0.0) {
			return false;
		}

		double mult;
		if (unitPart.IsEmpty || unitPart.Equals("B", StringComparison.OrdinalIgnoreCase)) {
			mult = 1.0;
		} else if (unitPart.Equals("K", StringComparison.OrdinalIgnoreCase)
			|| unitPart.Equals("KB", StringComparison.OrdinalIgnoreCase)
			|| unitPart.Equals("KIB", StringComparison.OrdinalIgnoreCase)) {
			mult = 1024.0;
		} else if (unitPart.Equals("M", StringComparison.OrdinalIgnoreCase)
			|| unitPart.Equals("MB", StringComparison.OrdinalIgnoreCase)
			|| unitPart.Equals("MIB", StringComparison.OrdinalIgnoreCase)) {
			mult = 1024.0 * 1024.0;
		} else if (unitPart.Equals("G", StringComparison.OrdinalIgnoreCase)
			|| unitPart.Equals("GB", StringComparison.OrdinalIgnoreCase)
			|| unitPart.Equals("GIB", StringComparison.OrdinalIgnoreCase)) {
			mult = 1024.0 * 1024.0 * 1024.0;
		} else if (unitPart.Equals("T", StringComparison.OrdinalIgnoreCase)
			|| unitPart.Equals("TB", StringComparison.OrdinalIgnoreCase)
			|| unitPart.Equals("TIB", StringComparison.OrdinalIgnoreCase)) {
			mult = 1024.0 * 1024.0 * 1024.0 * 1024.0;
		} else {
			return false;
		}

		double product = val * mult;
		if (double.IsNaN(product) || double.IsInfinity(product) || product > long.MaxValue) {
			return false;
		}

		bytes = (long)Math.Round(product);
		return true;
	}

	private static bool TryParseDurationLiteral(string raw, out TimeSpan span) {
		span = default;
		ReadOnlySpan<char> s = raw.AsSpan().Trim();
		if (s.IsEmpty) {
			return false;
		}

		int unitStart = s.Length;
		while (unitStart > 0 && char.IsLetter(s[unitStart - 1])) {
			unitStart--;
		}

		ReadOnlySpan<char> numPart = s[..unitStart].Trim();
		ReadOnlySpan<char> unitPart = s[unitStart..].Trim();

		if (!double.TryParse(numPart, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) || val < 0.0) {
			return false;
		}

		if (unitPart.Equals("s", StringComparison.OrdinalIgnoreCase)
			|| unitPart.Equals("sec", StringComparison.OrdinalIgnoreCase)) {
			span = TimeSpan.FromSeconds(val);
			return true;
		}
		if (unitPart.IsEmpty
			|| unitPart.Equals("m", StringComparison.OrdinalIgnoreCase)
			|| unitPart.Equals("min", StringComparison.OrdinalIgnoreCase)) {
			span = TimeSpan.FromMinutes(val);
			return true;
		}
		if (unitPart.Equals("h", StringComparison.OrdinalIgnoreCase)
			|| unitPart.Equals("hr", StringComparison.OrdinalIgnoreCase)) {
			span = TimeSpan.FromHours(val);
			return true;
		}
		if (unitPart.Equals("d", StringComparison.OrdinalIgnoreCase)
			|| unitPart.Equals("day", StringComparison.OrdinalIgnoreCase)) {
			span = TimeSpan.FromDays(val);
			return true;
		}
		if (unitPart.Equals("w", StringComparison.OrdinalIgnoreCase)
			|| unitPart.Equals("wk", StringComparison.OrdinalIgnoreCase)) {
			span = TimeSpan.FromDays(val * 7.0);
			return true;
		}

		return false;
	}

	private static bool MatchesWildcard(ReadOnlySpan<char> text, ReadOnlySpan<char> pattern) {
		int ti = 0;
		int pi = 0;
		int starIdx = -1;
		int matchIdx = 0;

		while (ti < text.Length) {
			if (pi < pattern.Length && (pattern[pi] == '?' || char.ToUpperInvariant(pattern[pi]) == char.ToUpperInvariant(text[ti]))) {
				ti++;
				pi++;
			} else if (pi < pattern.Length && pattern[pi] == '*') {
				starIdx = pi;
				matchIdx = ti;
				pi++;
			} else if (starIdx != -1) {
				pi = starIdx + 1;
				matchIdx++;
				ti = matchIdx;
			} else {
				return false;
			}
		}

		while (pi < pattern.Length && pattern[pi] == '*') {
			pi++;
		}

		return pi == pattern.Length;
	}
}
