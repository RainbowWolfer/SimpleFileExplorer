using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.FileSystem;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace SimpleFileExplorer.Framework.Services;

public readonly record struct RecentOpenedFileEntry(
	string NormalizedPath,
	string FileName,
	string DirectoryPath,
	long LastOpenedUtcTicks
);

public sealed class PersistedRecentFileItem {
	public string Path { get; set; } = string.Empty;

	public long LastOpenedUtcTicks { get; set; }
}

public sealed class PersistedRecentFilesDocument {
	public List<PersistedRecentFileItem> Items { get; set; } = [];
}

public interface IRecentOpenedFilesService {
	event Action? Changed;

	int Count { get; }

	IReadOnlyList<RecentOpenedFileEntry> GetSnapshot();

	void RecordOpen(string? localFilePath);

	void Remove(string? localFilePath);

	int PruneMissingFiles(out List<RecentOpenedFileEntry> removedEntries);

	void ClearAll();

	void RestoreSnapshot(IReadOnlyList<RecentOpenedFileEntry> entries);

	void ApplyMaxCount(int maxCount);

	void FlushToDisk();
}

/// <summary>
/// 跨会话持久化的最近打开文件 MRU 记录服务（默认保留最近 50 项）：
/// 1. 在通过本程序外部打开本地文件时自动记录；
/// 2. 供历史浮层「最近文件」标签页与 Ctrl+P 快速跳转面板直达打开或定位所在目录；
/// 3. 支持单条移除、一键清理失效文件及撤销恢复。
/// </summary>
public sealed class RecentOpenedFilesService : IRecentOpenedFilesService, IDisposable {
	public const int DefaultMaxCount = 50;
	public const int MinMaxCount = 10;
	public const int MaxAllowedCount = 200;
	private const int SaveDebounceMilliseconds = 600;

	private static readonly JsonSerializerOptions SerializerOptions = new() {
		WriteIndented = false,
	};

	public static RecentOpenedFilesService Instance { get; } = new(FolderConfig.RecentOpenedFilesFilePath);

	private readonly string? backingFilePath;
	private readonly object syncGate = new();
	private readonly List<RecentOpenedFileEntry> ordered = [];
	private readonly Timer? saveDebounceTimer;
	private int maxCount = DefaultMaxCount;
	private bool isDirty;
	private bool isDisposed;

	public event Action? Changed;

	public RecentOpenedFilesService(string? backingFilePath, int initialMaxCount = DefaultMaxCount) {
		this.backingFilePath = string.IsNullOrWhiteSpace(backingFilePath) ? null : backingFilePath;
		maxCount = Math.Clamp(initialMaxCount, MinMaxCount, MaxAllowedCount);
		if (this.backingFilePath is not null) {
			saveDebounceTimer = new Timer(OnSaveDebounceTimerTick, null, Timeout.Infinite, Timeout.Infinite);
			LoadFromDisk();
		}
	}

	public int Count {
		get {
			lock (syncGate) {
				return ordered.Count;
			}
		}
	}

	public static string NormalizeFileKey(string? rawPath) {
		if (string.IsNullOrWhiteSpace(rawPath)) {
			return string.Empty;
		}

		string trimmed = rawPath.Trim().Trim('"').Replace('/', '\\');
		if (ExplorerLocation.TryParseArchiveVirtualPath(trimmed, out _, out _)
			|| trimmed.Contains("::", StringComparison.Ordinal)
			|| trimmed.StartsWith("archive:", StringComparison.OrdinalIgnoreCase)) {
			return string.Empty;
		}

		string normalized = ExplorerLocation.NormalizeLocalPath(trimmed);
		if (normalized.Length < 4 || normalized.EndsWith('\\')) {
			return string.Empty;
		}

		string name = Path.GetFileName(normalized);
		return string.IsNullOrWhiteSpace(name) ? string.Empty : normalized;
	}

	public IReadOnlyList<RecentOpenedFileEntry> GetSnapshot() {
		lock (syncGate) {
			return [.. ordered];
		}
	}

	public void RecordOpen(string? localFilePath) {
		string key = NormalizeFileKey(localFilePath);
		if (key.Length == 0) {
			return;
		}

		long nowTicks = DateTime.UtcNow.Ticks;
		string fileName = Path.GetFileName(key);
		string dirPath = Path.GetDirectoryName(key) ?? string.Empty;

		lock (syncGate) {
			for (int i = ordered.Count - 1; i >= 0; i--) {
				if (string.Equals(ordered[i].NormalizedPath, key, StringComparison.OrdinalIgnoreCase)) {
					ordered.RemoveAt(i);
					break;
				}
			}

			ordered.Insert(0, new RecentOpenedFileEntry(key, fileName, dirPath, nowTicks));
			if (ordered.Count > maxCount) {
				ordered.RemoveRange(maxCount, ordered.Count - maxCount);
			}
			isDirty = true;
			ScheduleDebouncedSaveLocked();
		}

		Changed?.Invoke();
	}

	public void Remove(string? localFilePath) {
		string key = NormalizeFileKey(localFilePath);
		if (key.Length == 0) {
			return;
		}

		bool removed = false;
		lock (syncGate) {
			for (int i = ordered.Count - 1; i >= 0; i--) {
				if (string.Equals(ordered[i].NormalizedPath, key, StringComparison.OrdinalIgnoreCase)) {
					ordered.RemoveAt(i);
					removed = true;
					break;
				}
			}
			if (removed) {
				isDirty = true;
				ScheduleDebouncedSaveLocked();
			}
		}

		if (removed) {
			Changed?.Invoke();
		}
	}

	public int PruneMissingFiles(out List<RecentOpenedFileEntry> removedEntries) {
		removedEntries = [];
		List<RecentOpenedFileEntry> snapshot = GetSnapshot() is List<RecentOpenedFileEntry> list ? list : [.. GetSnapshot()];
		if (snapshot.Count == 0) {
			return 0;
		}

		HashSet<string> missingKeys = new(StringComparer.OrdinalIgnoreCase);
		foreach (RecentOpenedFileEntry entry in snapshot) {
			if (!FileExistsSafe(entry.NormalizedPath)) {
				_ = missingKeys.Add(entry.NormalizedPath);
			}
		}

		if (missingKeys.Count == 0) {
			return 0;
		}

		lock (syncGate) {
			for (int i = ordered.Count - 1; i >= 0; i--) {
				if (missingKeys.Contains(ordered[i].NormalizedPath)) {
					removedEntries.Add(ordered[i]);
					ordered.RemoveAt(i);
				}
			}
			if (removedEntries.Count > 0) {
				isDirty = true;
				ScheduleDebouncedSaveLocked();
			}
		}

		if (removedEntries.Count > 0) {
			Changed?.Invoke();
		}
		return removedEntries.Count;
	}

	public void ClearAll() {
		bool hadAny;
		lock (syncGate) {
			hadAny = ordered.Count > 0;
			ordered.Clear();
			if (hadAny) {
				isDirty = true;
				ScheduleDebouncedSaveLocked();
			}
		}
		if (hadAny) {
			Changed?.Invoke();
		}
	}

	public void RestoreSnapshot(IReadOnlyList<RecentOpenedFileEntry> entries) {
		if (entries is null || entries.Count == 0) {
			return;
		}

		bool restored = false;
		lock (syncGate) {
			HashSet<string> existing = new(StringComparer.OrdinalIgnoreCase);
			foreach (RecentOpenedFileEntry item in ordered) {
				_ = existing.Add(item.NormalizedPath);
			}

			foreach (RecentOpenedFileEntry entry in entries) {
				string key = NormalizeFileKey(entry.NormalizedPath);
				if (key.Length == 0 || !existing.Add(key)) {
					continue;
				}
				string fileName = string.IsNullOrWhiteSpace(entry.FileName) ? Path.GetFileName(key) : entry.FileName;
				string dirPath = string.IsNullOrWhiteSpace(entry.DirectoryPath) ? (Path.GetDirectoryName(key) ?? string.Empty) : entry.DirectoryPath;
				ordered.Add(new RecentOpenedFileEntry(key, fileName, dirPath, entry.LastOpenedUtcTicks));
				restored = true;
			}

			if (restored) {
				ordered.Sort(static (a, b) => b.LastOpenedUtcTicks.CompareTo(a.LastOpenedUtcTicks));
				if (ordered.Count > maxCount) {
					ordered.RemoveRange(maxCount, ordered.Count - maxCount);
				}
				isDirty = true;
				ScheduleDebouncedSaveLocked();
			}
		}

		if (restored) {
			Changed?.Invoke();
		}
	}

	public void ApplyMaxCount(int newMaxCount) {
		int clamped = Math.Clamp(newMaxCount, MinMaxCount, MaxAllowedCount);
		bool trimmed = false;
		lock (syncGate) {
			maxCount = clamped;
			if (ordered.Count > maxCount) {
				ordered.RemoveRange(maxCount, ordered.Count - maxCount);
				isDirty = true;
				ScheduleDebouncedSaveLocked();
				trimmed = true;
			}
		}
		if (trimmed) {
			Changed?.Invoke();
		}
	}

	public void FlushToDisk() {
		if (backingFilePath is null) {
			return;
		}

		PersistedRecentFilesDocument? snapshot = null;
		lock (syncGate) {
			if (!isDirty) {
				return;
			}
			isDirty = false;
			snapshot = BuildDocumentLocked();
		}

		WriteDocumentToDisk(backingFilePath, snapshot);
	}

	private static bool FileExistsSafe(string path) {
		try {
			return File.Exists(path);
		} catch {
			return false;
		}
	}

	private void ScheduleDebouncedSaveLocked() {
		if (isDisposed || saveDebounceTimer is null) {
			return;
		}
		try {
			_ = saveDebounceTimer.Change(SaveDebounceMilliseconds, Timeout.Infinite);
		} catch (ObjectDisposedException) {
		}
	}

	private void OnSaveDebounceTimerTick(object? state) {
		try {
			FlushToDisk();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private PersistedRecentFilesDocument BuildDocumentLocked() {
		PersistedRecentFilesDocument doc = new() {
			Items = new List<PersistedRecentFileItem>(ordered.Count),
		};
		for (int i = 0; i < ordered.Count; i++) {
			RecentOpenedFileEntry e = ordered[i];
			doc.Items.Add(new PersistedRecentFileItem {
				Path = e.NormalizedPath,
				LastOpenedUtcTicks = e.LastOpenedUtcTicks,
			});
		}
		return doc;
	}

	private void LoadFromDisk() {
		if (backingFilePath is null || !File.Exists(backingFilePath)) {
			return;
		}
		try {
			string json = File.ReadAllText(backingFilePath);
			PersistedRecentFilesDocument? doc = JsonSerializer.Deserialize<PersistedRecentFilesDocument>(json, SerializerOptions);
			if (doc?.Items is null || doc.Items.Count == 0) {
				return;
			}

			lock (syncGate) {
				ordered.Clear();
				HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
				foreach (PersistedRecentFileItem item in doc.Items) {
					if (ordered.Count >= maxCount) {
						break;
					}
					string key = NormalizeFileKey(item?.Path);
					if (key.Length == 0 || !seen.Add(key)) {
						continue;
					}
					ordered.Add(new RecentOpenedFileEntry(
						key,
						Path.GetFileName(key),
						Path.GetDirectoryName(key) ?? string.Empty,
						item!.LastOpenedUtcTicks
					));
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private static void WriteDocumentToDisk(string targetPath, PersistedRecentFilesDocument doc) {
		try {
			string? dir = Path.GetDirectoryName(targetPath);
			if (!string.IsNullOrEmpty(dir)) {
				_ = Directory.CreateDirectory(dir);
			}
			string tmpPath = targetPath + ".tmp";
			string json = JsonSerializer.Serialize(doc, SerializerOptions);
			File.WriteAllText(tmpPath, json);
			File.Move(tmpPath, targetPath, overwrite: true);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	public void Dispose() {
		lock (syncGate) {
			if (isDisposed) {
				return;
			}
			isDisposed = true;
		}
		try {
			saveDebounceTimer?.Dispose();
		} catch {
		}
		FlushToDisk();
	}
}
