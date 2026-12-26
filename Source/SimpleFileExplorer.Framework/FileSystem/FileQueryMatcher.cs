using System;
using System.Collections.Generic;

namespace SimpleFileExplorer.Framework.FileSystem;

/// <summary>
/// 高速零分配文件名过滤/搜索匹配器：
/// 1. 含 <c>*</c> 或 <c>?</c> 通配符时按大小写无关 Glob 规则匹配（支持分号 <c>;</c> 分隔多组通配符并集，如 <c>*.cs;*.xaml</c>）；
/// 2. 无通配符但含分号 <c>;</c> 时按多关键词“或（OR）”子串匹配；
/// 3. 普通空格分隔多词（如 <c>main view</c>）按全部命中“与（AND）”大小写无关子串匹配。
/// </summary>
public sealed class FileQueryMatcher {
	public static FileQueryMatcher Empty { get; } = new(string.Empty);

	private readonly string[] patterns;
	private readonly bool isWildcardMode;
	private readonly bool isDisjunctiveOr;

	public string RawQuery { get; }

	public bool IsEmpty => patterns.Length == 0;

	public FileQueryMatcher(string? rawQuery) {
		RawQuery = rawQuery?.Trim() ?? string.Empty;
		if (RawQuery.Length == 0) {
			patterns = [];
			isWildcardMode = false;
			isDisjunctiveOr = false;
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
		if (patterns.Length == 0) {
			return true;
		}
		if (fileName.IsEmpty) {
			return false;
		}

		if (isWildcardMode) {
			for (int i = 0; i < patterns.Length; i++) {
				if (MatchesWildcardIgnoreCase(fileName, patterns[i].AsSpan())) {
					return true;
				}
			}
			return false;
		}

		if (isDisjunctiveOr) {
			for (int i = 0; i < patterns.Length; i++) {
				if (fileName.Contains(patterns[i].AsSpan(), StringComparison.OrdinalIgnoreCase)) {
					return true;
				}
			}
			return false;
		}

		// 空格分隔多关键词 AND 匹配
		for (int i = 0; i < patterns.Length; i++) {
			if (!fileName.Contains(patterns[i].AsSpan(), StringComparison.OrdinalIgnoreCase)) {
				return false;
			}
		}
		return true;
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
