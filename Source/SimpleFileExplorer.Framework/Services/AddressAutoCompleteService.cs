using RW.Icons;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.Services;

public sealed record AddressSuggestionItem(
	string DisplayPath,
	string FullPath,
	string CompletionText,
	IconNameEnum Icon,
	bool IsRecentHistory,
	string? CustomBadgeText = null
) {
	public string BadgeText => !string.IsNullOrEmpty(CustomBadgeText)
		? CustomBadgeText
		: (IsRecentHistory ? AppStrings.AddressAutoComplete_RecentBadge : string.Empty);
}

public interface IAddressAutoCompleteService {
	void RecordVisitedDirectory(string? localDirectoryPath);

	IReadOnlyList<string> GetRecentDirectories();

	Task<IReadOnlyList<AddressSuggestionItem>> QuerySuggestionsAsync(
		string? rawInput,
		bool includeHidden,
		int maxResults = 16,
		CancellationToken cancellationToken = default
	);
}

/// <summary>
/// 地址栏明文编辑态智能路径补全与最近访问历史服务（M13）：
/// 1. 维护跨会话最近访问目录 LRU 列表（上限 24 条）；
/// 2. 支持环境变量展开（如 <c>%APPDATA%\</c>）、盘符前缀匹配、父目录子文件夹异步前缀/子串提示（带 350ms 超时隔离防网络路径阻塞）；
/// 3. 生成带尾部 <c>\</c> 的 <see cref="AddressSuggestionItem.CompletionText"/> 供 <c>Tab</c> 键连续逐级下钻补全。
/// </summary>
public sealed class AddressAutoCompleteService : IAddressAutoCompleteService {
	private const int MaxRecentDirectories = 24;
	private const int DirectoryProbeTimeoutMs = 350;

	public static AddressAutoCompleteService Instance { get; } = new();

	private readonly object historyGate = new();

	private AddressAutoCompleteService() {
	}

	public void RecordVisitedDirectory(string? localDirectoryPath) {
		if (string.IsNullOrWhiteSpace(localDirectoryPath)) {
			return;
		}

		string normalized = ExplorerLocation.NormalizeLocalPath(localDirectoryPath);
		if (normalized.Length < 2) {
			return;
		}

		lock (historyGate) {
			List<string> list = AppSettingsService.Instance.Model.RecentVisitedDirectories;
			for (int i = list.Count - 1; i >= 0; i--) {
				if (string.Equals(list[i], normalized, StringComparison.OrdinalIgnoreCase)) {
					list.RemoveAt(i);
				}
			}

			list.Insert(0, normalized);
			while (list.Count > MaxRecentDirectories) {
				list.RemoveAt(list.Count - 1);
			}
		}
	}

	public IReadOnlyList<string> GetRecentDirectories() {
		lock (historyGate) {
			return [.. AppSettingsService.Instance.Model.RecentVisitedDirectories];
		}
	}

	public async Task<IReadOnlyList<AddressSuggestionItem>> QuerySuggestionsAsync(
		string? rawInput,
		bool includeHidden,
		int maxResults = 16,
		CancellationToken cancellationToken = default
	) {
		int cap = Math.Clamp(maxResults, 1, 64);
		IReadOnlyList<string> recents = GetRecentDirectories();
		string trimmed = (rawInput ?? string.Empty).Trim().Trim('"');

		if (trimmed.Length == 0) {
			return BuildRecentOnlySuggestions(recents, filter: string.Empty, cap);
		}

		string expanded = Environment.ExpandEnvironmentVariables(trimmed).Replace('/', '\\');
		List<AddressSuggestionItem> results = new(cap);
		HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

		// 0. 路径别名匹配（如输入 "proj" 或 "proj\Sub" 时置顶提示别名目标，支持按 Tab 继续下钻）
		IReadOnlyList<(PathAliasModel Alias, string ExpandedTargetPath)> aliasHits = PathAliasService.Instance.QueryMatchingAliases(trimmed, maxResults: Math.Min(6, cap));
		foreach ((PathAliasModel Alias, string ExpandedTargetPath) hit in aliasHits) {
			if (seen.Add(hit.ExpandedTargetPath)) {
				string completion = hit.ExpandedTargetPath.EndsWith('\\') ? hit.ExpandedTargetPath : hit.ExpandedTargetPath + "\\";
				results.Add(new AddressSuggestionItem(
					DisplayPath: $"{hit.Alias.Alias} -> {hit.ExpandedTargetPath}",
					FullPath: hit.ExpandedTargetPath,
					CompletionText: completion,
					Icon: IconNameEnum.Bookmark_Regular,
					IsRecentHistory: false,
					CustomBadgeText: AppStrings.AddressAutoComplete_AliasBadge
				));
				if (results.Count >= cap) {
					return results;
				}
			}
		}

		// 若输入已完整命中别名并带有子路径（如 "proj\S"），同时展开底层真实路径继续补全子文件夹
		if (PathAliasService.Instance.TryResolve(trimmed, out string aliasExpandedPath, out _)
			&& (trimmed.Contains('\\') || trimmed.Contains('/'))) {
			expanded = trimmed.EndsWith('\\') || trimmed.EndsWith('/')
				? (aliasExpandedPath.EndsWith('\\') ? aliasExpandedPath : aliasExpandedPath + "\\")
				: aliasExpandedPath;
		}

		// 1. 单字母或 "C:" 盘符输入：直接列出匹配的就绪驱动器根路径
		if ((expanded.Length == 1 && char.IsLetter(expanded[0]))
			|| (expanded.Length == 2 && char.IsLetter(expanded[0]) && expanded[1] == ':')) {
			string drivePrefix = char.ToUpperInvariant(expanded[0]).ToString();
			try {
				IReadOnlyList<FileEntry> drives = await FileSystemService.Instance.LoadChildDirectoriesAsync(
					ExplorerLocation.ThisPc,
					includeHidden: includeHidden,
					includeProtectedSystem: false,
					cancellationToken: cancellationToken
				).ConfigureAwait(false);

				foreach (FileEntry d in drives) {
					if (d.FullPath.StartsWith(drivePrefix, StringComparison.OrdinalIgnoreCase)) {
						string norm = ExplorerLocation.NormalizeLocalPath(d.FullPath);
						if (seen.Add(norm)) {
							results.Add(CreateItem(norm, IconNameEnum.HardDrive_Regular, isRecent: false));
							if (results.Count >= cap) {
								return results;
							}
						}
					}
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}

			AppendMatchingRecents(recents, expanded, parentDir: null, leafFilter: string.Empty, seen, results, cap);
			return results;
		}

		// 2. 拆分 (parentDir, leafFilter) 异步探测匹配的子文件夹
		string? parentDir = null;
		string leafFilter = string.Empty;

		if (expanded.EndsWith('\\')) {
			parentDir = ExplorerLocation.NormalizeLocalPath(expanded);
			leafFilter = string.Empty;
		} else {
			try {
				string? p = Path.GetDirectoryName(expanded);
				if (!string.IsNullOrWhiteSpace(p)) {
					parentDir = ExplorerLocation.NormalizeLocalPath(p);
					leafFilter = Path.GetFileName(expanded);
				}
			} catch {
			}
		}

		if (!string.IsNullOrWhiteSpace(parentDir) && parentDir.Length >= 2 && !cancellationToken.IsCancellationRequested) {
			CancellationTokenSource? rawTimeoutCts = null;
			try {
				rawTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			} catch (ObjectDisposedException) {
				return results;
			}
			using CancellationTokenSource timeoutCts = rawTimeoutCts;
			timeoutCts.CancelAfter(DirectoryProbeTimeoutMs);

			try {
				IReadOnlyList<FileEntry> subDirs = await FileSystemService.Instance.LoadChildDirectoriesAsync(
					ExplorerLocation.FromLocalPath(parentDir),
					includeHidden: includeHidden,
					includeProtectedSystem: false,
					cancellationToken: timeoutCts.Token
				).ConfigureAwait(false);

				List<FileEntry> prefixHits = [];
				List<FileEntry> containsHits = [];

				for (int i = 0; i < subDirs.Count; i++) {
					FileEntry entry = subDirs[i];
					if (leafFilter.Length == 0 || entry.Name.StartsWith(leafFilter, StringComparison.OrdinalIgnoreCase)) {
						prefixHits.Add(entry);
					} else if (entry.Name.Contains(leafFilter, StringComparison.OrdinalIgnoreCase)) {
						containsHits.Add(entry);
					}
				}

				foreach (FileEntry entry in prefixHits) {
					string norm = ExplorerLocation.NormalizeLocalPath(entry.FullPath);
					if (seen.Add(norm)) {
						results.Add(CreateItem(norm, IconNameEnum.Folder_Regular, isRecent: false));
						if (results.Count >= cap) {
							return results;
						}
					}
				}

				foreach (FileEntry entry in containsHits) {
					string norm = ExplorerLocation.NormalizeLocalPath(entry.FullPath);
					if (seen.Add(norm)) {
						results.Add(CreateItem(norm, IconNameEnum.Folder_Regular, isRecent: false));
						if (results.Count >= cap) {
							return results;
						}
					}
				}
			} catch (OperationCanceledException) {
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}

		// 3. 追加匹配的最近访问历史路径
		AppendMatchingRecents(recents, expanded, parentDir, leafFilter, seen, results, cap);
		return results;
	}

	private static List<AddressSuggestionItem> BuildRecentOnlySuggestions(
		IReadOnlyList<string> recents,
		string filter,
		int cap
	) {
		List<AddressSuggestionItem> list = new(Math.Min(recents.Count, cap));
		HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
		AppendMatchingRecents(recents, filter, parentDir: null, leafFilter: string.Empty, seen, list, cap);
		return list;
	}

	private static void AppendMatchingRecents(
		IReadOnlyList<string> recents,
		string filter,
		string? parentDir,
		string leafFilter,
		HashSet<string> seen,
		List<AddressSuggestionItem> dest,
		int cap
	) {
		for (int i = 0; i < recents.Count && dest.Count < cap; i++) {
			string path = recents[i];
			if (string.IsNullOrWhiteSpace(path)) {
				continue;
			}
			if (filter.Length > 0) {
				bool fullMatch = path.Contains(filter, StringComparison.OrdinalIgnoreCase);
				bool siblingMatch = !fullMatch
					&& !string.IsNullOrEmpty(parentDir)
					&& path.StartsWith(parentDir, StringComparison.OrdinalIgnoreCase)
					&& (leafFilter.Length == 0 || path[parentDir.Length..].Contains(leafFilter, StringComparison.OrdinalIgnoreCase));
				if (!fullMatch && !siblingMatch) {
					continue;
				}
			}
			string norm = ExplorerLocation.NormalizeLocalPath(path);
			if (seen.Add(norm)) {
				bool isDrive = norm.Length <= 3 && norm.EndsWith(":\\", StringComparison.Ordinal);
				dest.Add(CreateItem(
					norm,
					isDrive ? IconNameEnum.HardDrive_Regular : IconNameEnum.History_Regular,
					isRecent: true
				));
			}
		}
	}

	private static AddressSuggestionItem CreateItem(string normalizedPath, IconNameEnum icon, bool isRecent) {
		string completion = normalizedPath.EndsWith('\\') ? normalizedPath : normalizedPath + "\\";
		return new AddressSuggestionItem(
			DisplayPath: normalizedPath,
			FullPath: normalizedPath,
			CompletionText: completion,
			Icon: icon,
			IsRecentHistory: isRecent
		);
	}
}
