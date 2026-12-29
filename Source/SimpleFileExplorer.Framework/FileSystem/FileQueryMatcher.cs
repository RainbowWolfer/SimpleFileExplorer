using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace SimpleFileExplorer.Framework.FileSystem;

public readonly record struct TextHighlightSpan(int Start, int Length);

/// <summary>
/// 高速零分配文件名过滤/搜索匹配器：
/// 1. 含 <c>*</c> 或 <c>?</c> 通配符时按 Glob 规则匹配（支持分号 <c>;</c> 分隔多组通配符并集，如 <c>*.cs;*.xaml</c>）；
/// 2. 无通配符但含分号 <c>;</c> 时按多关键词 OR 子串匹配；
/// 3. 普通空格分隔多词（如 <c>main view</c>）按全部命中 AND 子串匹配；
/// 4. 可选正则表达式模式（内置 50ms 超时熔断防灾难性回溯）、大小写敏感切换及空关键词全匹配模式（用于纯条件递归搜索）。
/// </summary>
public sealed class FileQueryMatcher {
	private static readonly TimeSpan SafeRegexTimeout = TimeSpan.FromMilliseconds(50);

	public static FileQueryMatcher Empty { get; } = new(string.Empty);

	public static FileQueryMatcher MatchAll { get; } = new(string.Empty, useRegex: false, caseSensitive: false, matchAllWhenEmpty: true);

	private readonly string[] patterns;
	private readonly bool isWildcardMode;
	private readonly bool isDisjunctiveOr;
	private readonly StringComparison stringComparison;
	private readonly Regex? compiledRegex;

	public string RawQuery { get; }

	public bool UseRegex { get; }

	public bool CaseSensitive { get; }

	public bool MatchAllWhenEmpty { get; }

	public string? RegexError { get; }

	public bool IsInvalidRegex => RegexError is not null;

	public bool IsEmpty => !UseRegex && patterns.Length == 0 && !MatchAllWhenEmpty;

	public bool HasEffectiveCriteria =>
		!IsInvalidRegex
		&& (MatchAllWhenEmpty || (UseRegex ? compiledRegex is not null : patterns.Length > 0));

	public FileQueryMatcher(string? rawQuery)
		: this(rawQuery, useRegex: false, caseSensitive: false, matchAllWhenEmpty: false) {
	}

	public FileQueryMatcher(string? rawQuery, bool useRegex, bool caseSensitive, bool matchAllWhenEmpty = false) {
		RawQuery = rawQuery?.Trim() ?? string.Empty;
		UseRegex = useRegex;
		CaseSensitive = caseSensitive;
		MatchAllWhenEmpty = matchAllWhenEmpty;
		stringComparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

		if (RawQuery.Length == 0) {
			patterns = [];
			isWildcardMode = false;
			isDisjunctiveOr = false;
			return;
		}

		if (useRegex) {
			patterns = [];
			isWildcardMode = false;
			isDisjunctiveOr = false;
			RegexOptions opts = RegexOptions.Compiled | RegexOptions.CultureInvariant;
			if (!caseSensitive) {
				opts |= RegexOptions.IgnoreCase;
			}
			try {
				compiledRegex = new Regex(RawQuery, opts, SafeRegexTimeout);
			} catch (ArgumentException ex) {
				RegexError = ex.Message;
			}
			return;
		}

		isWildcardMode = RawQuery.Contains('*') || RawQuery.Contains('?');
		if (isWildcardMode || RawQuery.Contains(';')) {
			isDisjunctiveOr = true;
			string[] parts = RawQuery.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
			List<string> cleaned = new(parts.Length);
			foreach (string p in parts) {
				if (p.Length > 0) {
					cleaned.Add(isWildcardMode && !p.Contains('*') && !p.Contains('?') ? $"*{p}*" : p);
				}
			}
			patterns = cleaned.ToArray();
		} else {
			isDisjunctiveOr = false;
			patterns = RawQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		}
	}

	public bool IsMatch(ReadOnlySpan<char> fileName) {
		if (IsInvalidRegex) {
			return false;
		}

		if (UseRegex) {
			if (compiledRegex is null) {
				return MatchAllWhenEmpty;
			}
			if (fileName.IsEmpty) {
				return false;
			}
			try {
				return compiledRegex.IsMatch(fileName);
			} catch (RegexMatchTimeoutException) {
				return false;
			}
		}

		if (patterns.Length == 0) {
			return true;
		}
		if (fileName.IsEmpty) {
			return false;
		}

		if (isWildcardMode) {
			for (int i = 0; i < patterns.Length; i++) {
				bool matched = CaseSensitive
					? MatchesWildcardOrdinal(fileName, patterns[i].AsSpan())
					: MatchesWildcardIgnoreCase(fileName, patterns[i].AsSpan());
				if (matched) {
					return true;
				}
			}
			return false;
		}

		if (isDisjunctiveOr) {
			for (int i = 0; i < patterns.Length; i++) {
				if (fileName.Contains(patterns[i].AsSpan(), stringComparison)) {
					return true;
				}
			}
			return false;
		}

		// 空格分隔多关键词 AND 匹配
		for (int i = 0; i < patterns.Length; i++) {
			if (!fileName.Contains(patterns[i].AsSpan(), stringComparison)) {
				return false;
			}
		}
		return true;
	}

	/// <summary>
	/// 收集当前文件名中所有需高亮的匹配区间，自动按起始位置排序并合并重叠/相邻区间。
	/// </summary>
	public void CollectHighlightSpans(ReadOnlySpan<char> fileName, List<TextHighlightSpan> destination) {
		destination.Clear();
		if (fileName.IsEmpty || IsInvalidRegex) {
			return;
		}

		if (UseRegex) {
			if (compiledRegex is null) {
				return;
			}
			try {
				foreach (ValueMatch match in compiledRegex.EnumerateMatches(fileName)) {
					if (match.Length > 0) {
						destination.Add(new TextHighlightSpan(match.Index, match.Length));
					}
				}
			} catch (RegexMatchTimeoutException) {
				destination.Clear();
				return;
			}
		} else {
			if (patterns.Length == 0) {
				return;
			}

			if (isWildcardMode) {
				for (int i = 0; i < patterns.Length; i++) {
					string pat = patterns[i];
					bool patMatched = CaseSensitive
						? MatchesWildcardOrdinal(fileName, pat.AsSpan())
						: MatchesWildcardIgnoreCase(fileName, pat.AsSpan());
					if (!patMatched) {
						continue;
					}
					int segStart = 0;
					while (segStart < pat.Length) {
						while (segStart < pat.Length && (pat[segStart] == '*' || pat[segStart] == '?')) {
							segStart++;
						}
						int segEnd = segStart;
						while (segEnd < pat.Length && pat[segEnd] != '*' && pat[segEnd] != '?') {
							segEnd++;
						}
						if (segEnd > segStart) {
							CollectLiteralOccurrences(fileName, pat.AsSpan(segStart, segEnd - segStart), stringComparison, destination);
						}
						segStart = segEnd;
					}
				}
			} else {
				for (int i = 0; i < patterns.Length; i++) {
					CollectLiteralOccurrences(fileName, patterns[i].AsSpan(), stringComparison, destination);
				}
			}
		}

		if (destination.Count <= 1) {
			return;
		}

		destination.Sort(static (a, b) => {
			int cmp = a.Start.CompareTo(b.Start);
			return cmp != 0 ? cmp : a.Length.CompareTo(b.Length);
		});

		int writeIdx = 0;
		TextHighlightSpan current = destination[0];
		for (int i = 1; i < destination.Count; i++) {
			TextHighlightSpan next = destination[i];
			int curEnd = current.Start + current.Length;
			if (next.Start <= curEnd) {
				int nextEnd = next.Start + next.Length;
				if (nextEnd > curEnd) {
					current = new TextHighlightSpan(current.Start, nextEnd - current.Start);
				}
			} else {
				destination[writeIdx++] = current;
				current = next;
			}
		}
		destination[writeIdx++] = current;
		if (writeIdx < destination.Count) {
			destination.RemoveRange(writeIdx, destination.Count - writeIdx);
		}
	}

	private static void CollectLiteralOccurrences(
		ReadOnlySpan<char> text,
		ReadOnlySpan<char> token,
		StringComparison comparison,
		List<TextHighlightSpan> destination
	) {
		if (token.IsEmpty || token.Length > text.Length) {
			return;
		}

		int searchFrom = 0;
		while (searchFrom <= text.Length - token.Length) {
			int rel = text[searchFrom..].IndexOf(token, comparison);
			if (rel < 0) {
				break;
			}
			int absStart = searchFrom + rel;
			destination.Add(new TextHighlightSpan(absStart, token.Length));
			searchFrom = absStart + token.Length;
		}
	}

	public static bool MatchesWildcardOrdinal(ReadOnlySpan<char> text, ReadOnlySpan<char> pattern) {
		int ti = 0;
		int pi = 0;
		int starIdx = -1;
		int matchIdx = 0;

		while (ti < text.Length) {
			if (pi < pattern.Length && (pattern[pi] == '?' || pattern[pi] == text[ti])) {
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

	public static bool MatchesWildcardIgnoreCase(ReadOnlySpan<char> text, ReadOnlySpan<char> pattern) {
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
