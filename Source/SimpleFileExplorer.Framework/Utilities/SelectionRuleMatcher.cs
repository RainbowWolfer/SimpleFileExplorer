using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace SimpleFileExplorer.Framework.Utilities;

public enum SelectionRuleScope : byte {
	All = 0,
	FilesOnly = 1,
	FoldersOnly = 2,
}

public enum SelectionRuleApplyMode : byte {
	Replace = 0,
	Add = 1,
	Subtract = 2,
}

public sealed record SelectionRuleOptions(
	string Pattern,
	bool UseRegex = false,
	bool CaseSensitive = false,
	SelectionRuleScope Scope = SelectionRuleScope.All,
	SelectionRuleApplyMode ApplyMode = SelectionRuleApplyMode.Replace
);

public sealed record SelectionRuleMatchResult(
	List<int> MatchedIndices,
	int MatchedFileCount,
	int MatchedFolderCount,
	string? ErrorMessage = null
) {
	public bool IsValid => string.IsNullOrEmpty(ErrorMessage);
}

/// <summary>
/// 按规则选中匹配引擎：支持多段通配符（<c>*.png;*.webp;!*_thumb*</c>）与正则表达式、大小写、作用范围及替换/追加/排除组合。
/// </summary>
public static class SelectionRuleMatcher {
	private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

	public static SelectionRuleMatchResult Evaluate(ReadOnlySpan<FileEntry> entries, SelectionRuleOptions options) {
		string raw = (options.Pattern ?? string.Empty).Trim();
		if (raw.Length == 0) {
			return new SelectionRuleMatchResult([], 0, 0, ErrorMessage: null);
		}

		Func<string, bool>? predicate;
		if (options.UseRegex) {
			try {
				RegexOptions regexOpts = RegexOptions.CultureInvariant;
				if (!options.CaseSensitive) {
					regexOpts |= RegexOptions.IgnoreCase;
				}
				Regex regex = new(raw, regexOpts, RegexTimeout);
				predicate = name => {
					try {
						return regex.IsMatch(name);
					} catch (RegexMatchTimeoutException) {
						return false;
					}
				};
			} catch (ArgumentException ex) {
				return new SelectionRuleMatchResult([], 0, 0, ErrorMessage: LocalizationManager.Format(nameof(AppStrings.SelectionRule_InvalidRegexFormat), "Regular expression syntax error: {0}", ex.Message));
			}
		} else {
			if (!TryBuildWildcardPredicate(raw, options.CaseSensitive, out predicate, out string? error)) {
				return new SelectionRuleMatchResult([], 0, 0, ErrorMessage: error);
			}
		}

		List<int> matched = [];
		int fileCount = 0;
		int folderCount = 0;

		for (int i = 0; i < entries.Length; i++) {
			FileEntry entry = entries[i];
			bool isDir = entry.IsDirectoryLike;
			if (options.Scope == SelectionRuleScope.FilesOnly && isDir) {
				continue;
			}
			if (options.Scope == SelectionRuleScope.FoldersOnly && !isDir) {
				continue;
			}

			if (predicate!(entry.Name)) {
				matched.Add(i);
				if (isDir) {
					folderCount++;
				} else {
					fileCount++;
				}
			}
		}

		return new SelectionRuleMatchResult(matched, fileCount, folderCount, ErrorMessage: null);
	}

	public static List<int> ComputeResultSelection(
		IReadOnlyCollection<int> currentSelectedIndices,
		IReadOnlyList<int> matchedIndices,
		SelectionRuleApplyMode mode
	) {
		if (mode == SelectionRuleApplyMode.Replace) {
			return [.. matchedIndices];
		}

		HashSet<int> set = currentSelectedIndices is null ? [] : [.. currentSelectedIndices];
		if (mode == SelectionRuleApplyMode.Add) {
			foreach (int idx in matchedIndices) {
				_ = set.Add(idx);
			}
		} else if (mode == SelectionRuleApplyMode.Subtract) {
			foreach (int idx in matchedIndices) {
				_ = set.Remove(idx);
			}
		}

		List<int> result = [.. set];
		result.Sort();
		return result;
	}

	private static bool TryBuildWildcardPredicate(
		string rawPattern,
		bool caseSensitive,
		out Func<string, bool>? predicate,
		out string? errorMessage
	) {
		predicate = null;
		errorMessage = null;

		string[] rawTokens = rawPattern.Split([';', ',', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		List<Regex> includes = [];
		List<Regex> excludes = [];

		RegexOptions opts = RegexOptions.CultureInvariant | RegexOptions.Singleline;
		if (!caseSensitive) {
			opts |= RegexOptions.IgnoreCase;
		}

		foreach (string rawToken in rawTokens) {
			string token = rawToken.Trim();
			if (token.Length == 0) {
				continue;
			}

			bool isExclude = token[0] == '!' && token.Length > 1;
			string core = isExclude ? token[1..].Trim() : token;
			if (core.Length == 0) {
				continue;
			}

			string normalized = (core.Contains('*') || core.Contains('?'))
				? core
				: $"*{core}*";

			string regexText = "^" + Regex.Escape(normalized).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
			Regex compiled = new(regexText, opts, RegexTimeout);
			if (isExclude) {
				excludes.Add(compiled);
			} else {
				includes.Add(compiled);
			}
		}

		if (includes.Count == 0 && excludes.Count == 0) {
			errorMessage = AppStrings.SelectionRule_EmptyInput;
			return false;
		}

		predicate = name => {
			if (includes.Count > 0) {
				bool anyInclude = false;
				for (int i = 0; i < includes.Count; i++) {
					try {
						if (includes[i].IsMatch(name)) {
							anyInclude = true;
							break;
						}
					} catch (RegexMatchTimeoutException) {
					}
				}
				if (!anyInclude) {
					return false;
				}
			}

			for (int i = 0; i < excludes.Count; i++) {
				try {
					if (excludes[i].IsMatch(name)) {
						return false;
					}
				} catch (RegexMatchTimeoutException) {
				}
			}

			return true;
		};
		return true;
	}
}
