using SimpleFileExplorer.Framework.FileSystem;
using System;
using System.Collections.Generic;
using System.IO;

namespace SimpleFileExplorer.Framework.Services;

public interface IFileTransferTargetsService {
	IReadOnlyList<string> GetRecentTargets(string? excludeDirectory = null, int maxCount = 8);

	void RecordTarget(string? destinationDirectory);

	void RemoveTarget(string? destinationDirectory);
}

/// <summary>
/// 「复制到 / 移动到常用目标」历史目标目录维护与路径合法性校验服务。
/// </summary>
public sealed class FileTransferTargetsService : IFileTransferTargetsService {
	public const int MaxStoredTargets = 12;

	public static FileTransferTargetsService Instance { get; } = new();

	private readonly object syncGate = new();

	private FileTransferTargetsService() {
	}

	public IReadOnlyList<string> GetRecentTargets(string? excludeDirectory = null, int maxCount = 8) {
		int cap = Math.Clamp(maxCount, 1, MaxStoredTargets);
		string excluded = NormalizeDir(excludeDirectory);

		List<string> snapshot;
		lock (syncGate) {
			snapshot = [.. AppSettingsService.Instance.Model.RecentTransferTargets];
		}

		List<string> results = new(Math.Min(cap, snapshot.Count));
		HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
		foreach (string raw in snapshot) {
			string norm = NormalizeDir(raw);
			if (norm.Length == 0 || !seen.Add(norm)) {
				continue;
			}
			if (excluded.Length > 0 && string.Equals(norm, excluded, StringComparison.OrdinalIgnoreCase)) {
				continue;
			}
			if (!DirectoryExistsSafe(norm)) {
				continue;
			}
			results.Add(norm);
			if (results.Count >= cap) {
				break;
			}
		}

		return results;
	}

	public void RecordTarget(string? destinationDirectory) {
		string norm = NormalizeDir(destinationDirectory);
		if (norm.Length == 0) {
			return;
		}

		lock (syncGate) {
			List<string> list = AppSettingsService.Instance.Model.RecentTransferTargets;
			for (int i = list.Count - 1; i >= 0; i--) {
				if (string.Equals(NormalizeDir(list[i]), norm, StringComparison.OrdinalIgnoreCase)) {
					list.RemoveAt(i);
				}
			}

			list.Insert(0, norm);
			while (list.Count > MaxStoredTargets) {
				list.RemoveAt(list.Count - 1);
			}
		}

		AppSettingsService.Instance.SaveSettings();
	}

	public void RemoveTarget(string? destinationDirectory) {
		string norm = NormalizeDir(destinationDirectory);
		if (norm.Length == 0) {
			return;
		}

		bool removed = false;
		lock (syncGate) {
			List<string> list = AppSettingsService.Instance.Model.RecentTransferTargets;
			for (int i = list.Count - 1; i >= 0; i--) {
				if (string.Equals(NormalizeDir(list[i]), norm, StringComparison.OrdinalIgnoreCase)) {
					list.RemoveAt(i);
					removed = true;
				}
			}
		}

		if (removed) {
			AppSettingsService.Instance.SaveSettings();
		}
	}

	/// <summary>校验目标目录是否为任一源目录自身或其子目录，避免递归自复制/自移动。</summary>
	public static bool IsTargetInsideAnySourceDirectory(IReadOnlyList<string> sourcePaths, string destinationDirectory, out string? conflictingSource) {
		conflictingSource = null;
		string normDest = NormalizeDir(destinationDirectory);
		if (normDest.Length == 0 || sourcePaths is null || sourcePaths.Count == 0) {
			return false;
		}

		string destPrefix = normDest.EndsWith('\\') ? normDest : normDest + "\\";
		foreach (string src in sourcePaths) {
			string normSrc = NormalizeDir(src);
			if (normSrc.Length == 0) {
				continue;
			}

			if (string.Equals(normDest, normSrc, StringComparison.OrdinalIgnoreCase)) {
				conflictingSource = src;
				return true;
			}

			string srcPrefix = normSrc.EndsWith('\\') ? normSrc : normSrc + "\\";
			if (destPrefix.StartsWith(srcPrefix, StringComparison.OrdinalIgnoreCase)) {
				conflictingSource = src;
				return true;
			}
		}

		return false;
	}

	private static string NormalizeDir(string? rawPath) {
		if (string.IsNullOrWhiteSpace(rawPath)) {
			return string.Empty;
		}
		return ExplorerLocation.NormalizeLocalPath(rawPath.Trim().Trim('"'));
	}

	private static bool DirectoryExistsSafe(string path) {
		try {
			return Directory.Exists(path);
		} catch {
			return false;
		}
	}
}
