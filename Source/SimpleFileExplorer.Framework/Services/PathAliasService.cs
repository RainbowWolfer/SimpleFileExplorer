using SimpleFileExplorer.Framework.FileSystem;
using System;
using System.Collections.Generic;
using System.IO;

namespace SimpleFileExplorer.Framework.Services;

/// <summary>用户自定义路径别名项（在地址栏与 Ctrl+P 输入短别名直达目标目录，支持子路径拼接）。</summary>
public sealed class PathAliasModel {
	public string Alias { get; set; } = string.Empty;

	public string TargetPath { get; set; } = string.Empty;

	public bool Enabled { get; set; } = true;

	public void NormalizeInPlace() {
		Alias = (Alias ?? string.Empty).Trim();
		TargetPath = (TargetPath ?? string.Empty).Trim().Trim('"').Trim();
	}

	public PathAliasModel Clone() => new() {
		Alias = Alias,
		TargetPath = TargetPath,
		Enabled = Enabled,
	};

	public static bool IsValidAliasName(string? alias) {
		if (string.IsNullOrWhiteSpace(alias)) {
			return false;
		}

		string trimmed = alias.Trim();
		if (trimmed.Length is 0 or > 48) {
			return false;
		}

		for (int i = 0; i < trimmed.Length; i++) {
			char ch = trimmed[i];
			if (char.IsWhiteSpace(ch) || ch is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|') {
				return false;
			}
		}

		return true;
	}
}

public interface IPathAliasService {
	IReadOnlyList<PathAliasModel> GetEnabledAliases();

	bool TryResolve(string? rawInput, out string resolvedPath, out PathAliasModel? matchedAlias);

	IReadOnlyList<(PathAliasModel Alias, string ExpandedTargetPath)> QueryMatchingAliases(string? rawInput, int maxResults = 6);
}

/// <summary>
/// 路径别名解析与检索服务：
/// 支持精确别名（如 <c>proj</c>）及子路径拼接（如 <c>proj\SimpleFileExplorer</c>），目标路径支持环境变量展开。
/// </summary>
public sealed class PathAliasService : IPathAliasService {
	public static PathAliasService Instance { get; } = new();

	private PathAliasService() {
	}

	public IReadOnlyList<PathAliasModel> GetEnabledAliases() => GetEnabledAliasesFrom(AppSettingsService.Instance.Model.PathAliases);

	public static IReadOnlyList<PathAliasModel> GetEnabledAliasesFrom(IReadOnlyList<PathAliasModel>? source) {
		if (source is null || source.Count == 0) {
			return [];
		}

		List<PathAliasModel> list = new(source.Count);
		HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
		foreach (PathAliasModel item in source) {
			if (item is null || !item.Enabled) {
				continue;
			}
			string name = (item.Alias ?? string.Empty).Trim();
			string target = (item.TargetPath ?? string.Empty).Trim().Trim('"').Trim();
			if (!PathAliasModel.IsValidAliasName(name) || target.Length == 0 || !seen.Add(name)) {
				continue;
			}
			list.Add(new PathAliasModel {
				Alias = name,
				TargetPath = target,
				Enabled = true,
			});
		}

		return list;
	}

	public static string ExpandTargetPath(string rawTargetPath) {
		if (string.IsNullOrWhiteSpace(rawTargetPath)) {
			return string.Empty;
		}
		string expanded = Environment.ExpandEnvironmentVariables(rawTargetPath.Trim().Trim('"').Trim()).Replace('/', '\\');
		return ExplorerLocation.NormalizeLocalPath(expanded);
	}

	public bool TryResolve(string? rawInput, out string resolvedPath, out PathAliasModel? matchedAlias)
		=> TryResolve(rawInput, AppSettingsService.Instance.Model.PathAliases, out resolvedPath, out matchedAlias);

	public static bool TryResolve(
		string? rawInput,
		IReadOnlyList<PathAliasModel>? aliases,
		out string resolvedPath,
		out PathAliasModel? matchedAlias
	) {
		resolvedPath = string.Empty;
		matchedAlias = null;

		if (string.IsNullOrWhiteSpace(rawInput) || aliases is null || aliases.Count == 0) {
			return false;
		}

		string trimmed = rawInput.Trim().Trim('"').Trim();
		if (trimmed.Length == 0 || trimmed.StartsWith(@"\\", StringComparison.Ordinal)) {
			return false;
		}

		string normalizedInput = trimmed.Replace('/', '\\');
		int slashIdx = normalizedInput.IndexOf('\\');
		string head = slashIdx >= 0 ? normalizedInput[..slashIdx] : normalizedInput;
		string tail = slashIdx >= 0 ? normalizedInput[(slashIdx + 1)..].TrimStart('\\') : string.Empty;

		if (!PathAliasModel.IsValidAliasName(head)) {
			return false;
		}

		foreach (PathAliasModel item in aliases) {
			if (item is null || !item.Enabled) {
				continue;
			}
			string candidateName = (item.Alias ?? string.Empty).Trim();
			if (!string.Equals(candidateName, head, StringComparison.OrdinalIgnoreCase)) {
				continue;
			}

			string expandedBase = ExpandTargetPath(item.TargetPath);
			if (expandedBase.Length == 0) {
				continue;
			}

			string combined = tail.Length > 0 ? Path.Combine(expandedBase, tail) : expandedBase;
			resolvedPath = ExplorerLocation.NormalizeLocalPath(combined);
			matchedAlias = item;
			return true;
		}

		return false;
	}

	public IReadOnlyList<(PathAliasModel Alias, string ExpandedTargetPath)> QueryMatchingAliases(string? rawInput, int maxResults = 6)
		=> QueryMatchingAliases(rawInput, AppSettingsService.Instance.Model.PathAliases, maxResults);

	public static IReadOnlyList<(PathAliasModel Alias, string ExpandedTargetPath)> QueryMatchingAliases(
		string? rawInput,
		IReadOnlyList<PathAliasModel>? aliases,
		int maxResults = 6
	) {
		int cap = Math.Clamp(maxResults, 1, 32);
		IReadOnlyList<PathAliasModel> enabled = GetEnabledAliasesFrom(aliases);
		if (enabled.Count == 0) {
			return [];
		}

		string trimmed = (rawInput ?? string.Empty).Trim().Trim('"').Trim().Replace('/', '\\');
		if (trimmed.Length == 0 || trimmed.Contains(':', StringComparison.Ordinal) || trimmed.StartsWith(@"\\", StringComparison.Ordinal)) {
			return [];
		}

		int slashIdx = trimmed.IndexOf('\\');
		string queryHead = slashIdx >= 0 ? trimmed[..slashIdx] : trimmed;
		string queryTail = slashIdx >= 0 ? trimmed[(slashIdx + 1)..].TrimStart('\\') : string.Empty;

		List<(PathAliasModel Alias, string ExpandedTargetPath)> prefixMatches = new(cap);
		List<(PathAliasModel Alias, string ExpandedTargetPath)> containsMatches = new(cap);

		foreach (PathAliasModel item in enabled) {
			string expandedBase = ExpandTargetPath(item.TargetPath);
			if (expandedBase.Length == 0) {
				continue;
			}

			if (slashIdx >= 0) {
				if (string.Equals(item.Alias, queryHead, StringComparison.OrdinalIgnoreCase)) {
					string combined = queryTail.Length > 0 ? Path.Combine(expandedBase, queryTail) : expandedBase;
					prefixMatches.Add((item, ExplorerLocation.NormalizeLocalPath(combined)));
					break;
				}
				continue;
			}

			if (item.Alias.StartsWith(queryHead, StringComparison.OrdinalIgnoreCase)) {
				prefixMatches.Add((item, expandedBase));
			} else if (item.Alias.Contains(queryHead, StringComparison.OrdinalIgnoreCase)) {
				containsMatches.Add((item, expandedBase));
			}
		}

		List<(PathAliasModel Alias, string ExpandedTargetPath)> result = new(Math.Min(cap, prefixMatches.Count + containsMatches.Count));
		foreach ((PathAliasModel Alias, string ExpandedTargetPath) m in prefixMatches) {
			result.Add(m);
			if (result.Count >= cap) {
				return result;
			}
		}
		foreach ((PathAliasModel Alias, string ExpandedTargetPath) m in containsMatches) {
			result.Add(m);
			if (result.Count >= cap) {
				return result;
			}
		}

		return result;
	}
}
