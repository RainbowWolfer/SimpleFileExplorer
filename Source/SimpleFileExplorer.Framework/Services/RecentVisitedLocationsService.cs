using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace SimpleFileExplorer.Framework.Services;

public enum TreeRecentIndicatorStyle : byte {
	EdgeDots = 0,
	DotsWithLeaderLine = 1,
}

public readonly record struct RecentVisitedLocationEntry(
	string NormalizedPath,
	string DisplayName,
	long LastVisitedUtcTicks
);

public sealed class PersistedRecentLocationItem {
	public string Path { get; set; } = string.Empty;

	public long LastVisitedUtcTicks { get; set; }
}

public sealed class PersistedRecentLocationsDocument {
	public List<PersistedRecentLocationItem> Items { get; set; } = [];
}

public interface IRecentVisitedLocationsService {
	event Action? Changed;

	int Count { get; }

	IReadOnlyList<RecentVisitedLocationEntry> GetSnapshot();

	bool TryGetRecency(string? localPath, out int rank, out int totalCount, out long lastVisitedUtcTicks);

	void RecordVisit(ExplorerLocation location);

	void RecordLocalPath(string? localPath);

	void Remove(string? localPath);

	int PruneMissingDirectories(out List<RecentVisitedLocationEntry> removedEntries);

	void ClearAll();

	void ApplyMaxCount(int maxCount);

	void FlushToDisk();
}

/// <summary>
/// 跨标签共享、重启持久化的最近访问目录记录服务（MRU 队列，默认保留最近 20 个真实目录）：
/// 1. 供目录树 O(1) 零分配查询新近排名（用于热度圆点尺寸/透明度衰减与引线绘制）；
/// 2. 供 Ctrl+H 快捷弹出菜单一键跳转或新标签打开；
/// 3. 后台防抖原子 .tmp 写盘 + 退出同步 Flush，杜绝阻塞 UI。
/// </summary>
public sealed class RecentVisitedLocationsService : IRecentVisitedLocationsService, IDisposable {
	public const int DefaultMaxCount = 20;
	public const int MinMaxCount = 5;
	public const int MaxAllowedCount = 100;
	private const int SaveDebounceMilliseconds = 600;

	private static readonly JsonSerializerOptions SerializerOptions = new() {
		WriteIndented = false,
	};

	public static RecentVisitedLocationsService Instance { get; } = new(FolderConfig.RecentVisitedLocationsFilePath);

	private readonly string? backingFilePath;
	private readonly object syncGate = new();
	private readonly List<RecentVisitedLocationEntry> ordered = [];
	private readonly Dictionary<string, (int Rank, long UtcTicks)> rankIndex = new(StringComparer.OrdinalIgnoreCase);
	private readonly Timer? saveDebounceTimer;
	private int maxCount = DefaultMaxCount;
	private bool isDirty;
	private bool isDisposed;

	public event Action? Changed;

	public RecentVisitedLocationsService(string? backingFilePath, int initialMaxCount = DefaultMaxCount) {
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

	public static string NormalizeDirectoryKey(string? rawPath) {
		if (string.IsNullOrWhiteSpace(rawPath)) {
			return string.Empty;
		}
		string trimmed = rawPath.Trim().Replace('/', '\\');
		if (ExplorerLocation.TryParseArchiveVirtualPath(trimmed, out _, out _)
			|| trimmed.Contains("::", StringComparison.Ordinal)
			|| trimmed.StartsWith("archive:", StringComparison.OrdinalIgnoreCase)) {
			return string.Empty;
		}
		if (trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':') {
			return $"{char.ToUpperInvariant(trimmed[0])}:\\";
		}
		if (trimmed.Length == 3 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':' && trimmed[2] == '\\') {
			return $"{char.ToUpperInvariant(trimmed[0])}:\\";
		}
		if (trimmed.StartsWith(@"\\", StringComparison.Ordinal)) {
			return trimmed.TrimEnd('\\');
		}
		return trimmed.TrimEnd('\\');
	}

	public static string ResolveDisplayName(string normalizedPath) {
		if (string.IsNullOrEmpty(normalizedPath)) {
			return string.Empty;
		}
		if (normalizedPath.Length == 3 && normalizedPath[1] == ':' && normalizedPath[2] == '\\') {
			return normalizedPath;
		}
		string leaf = Path.GetFileName(normalizedPath);
		return string.IsNullOrEmpty(leaf) ? normalizedPath : leaf;
	}

	public static string FormatRelativeVisitedTime(long utcTicks, DateTime? nowUtcOverride = null) {
		if (utcTicks <= 0) {
			return string.Empty;
		}
		DateTime visitedUtc = new(utcTicks, DateTimeKind.Utc);
		DateTime nowUtc = nowUtcOverride ?? DateTime.UtcNow;
		TimeSpan elapsed = nowUtc - visitedUtc;
		if (elapsed.TotalSeconds < 60.0) {
			return AppStrings.RecentTime_JustNow;
		}
		if (elapsed.TotalMinutes < 60.0) {
			return LocalizationManager.Format(nameof(AppStrings.RecentTime_MinutesAgoFormat), "{0} min ago", (int)Math.Floor(elapsed.TotalMinutes));
		}
		if (elapsed.TotalHours < 24.0) {
			return LocalizationManager.Format(nameof(AppStrings.RecentTime_HoursAgoFormat), "{0} hr ago", (int)Math.Floor(elapsed.TotalHours));
		}
		DateTime visitedLocal = visitedUtc.ToLocalTime();
		DateTime nowLocal = nowUtc.ToLocalTime();
		if (visitedLocal.Date == nowLocal.Date.AddDays(-1)) {
			return LocalizationManager.Format(nameof(AppStrings.RecentTime_YesterdayFormat), "Yesterday {0}", visitedLocal.ToString("HH:mm", LocalizationManager.ActiveCulture));
		}
		if (visitedLocal.Year == nowLocal.Year) {
			return $"{visitedLocal:MM/dd HH:mm}";
		}
		return $"{visitedLocal:yyyy/MM/dd}";
	}

	public IReadOnlyList<RecentVisitedLocationEntry> GetSnapshot() {
		lock (syncGate) {
			return [.. ordered];
		}
	}

	public bool TryGetRecency(string? localPath, out int rank, out int totalCount, out long lastVisitedUtcTicks) {
		string key = NormalizeDirectoryKey(localPath);
		if (key.Length == 0) {
			rank = -1;
			totalCount = 0;
			lastVisitedUtcTicks = 0;
			return false;
		}

		lock (syncGate) {
			totalCount = ordered.Count;
			if (rankIndex.TryGetValue(key, out (int Rank, long UtcTicks) hit)) {
				rank = hit.Rank;
				lastVisitedUtcTicks = hit.UtcTicks;
				return true;
			}
		}

		rank = -1;
		lastVisitedUtcTicks = 0;
		return false;
	}

	public void RecordVisit(ExplorerLocation location) {
		if (location.Kind != LocationKind.LocalPath || location.IsArchiveLocation) {
			return;
		}
		RecordLocalPath(location.Path);
	}

	public void RecordLocalPath(string? localPath) {
		string key = NormalizeDirectoryKey(localPath);
		if (key.Length == 0) {
			return;
		}

		long nowTicks = DateTime.UtcNow.Ticks;
		bool changed = false;

		lock (syncGate) {
			if (ordered.Count > 0 && string.Equals(ordered[0].NormalizedPath, key, StringComparison.OrdinalIgnoreCase)) {
				ordered[0] = ordered[0] with { LastVisitedUtcTicks = nowTicks };
				rankIndex[key] = (0, nowTicks);
				isDirty = true;
				ScheduleDebouncedSaveLocked();
				changed = true;
			} else {
				for (int i = ordered.Count - 1; i >= 0; i--) {
					if (string.Equals(ordered[i].NormalizedPath, key, StringComparison.OrdinalIgnoreCase)) {
						ordered.RemoveAt(i);
						break;
					}
				}
				ordered.Insert(0, new RecentVisitedLocationEntry(key, ResolveDisplayName(key), nowTicks));
				if (ordered.Count > maxCount) {
					ordered.RemoveRange(maxCount, ordered.Count - maxCount);
				}
				RebuildIndexLocked();
				isDirty = true;
				ScheduleDebouncedSaveLocked();
				changed = true;
			}
		}

		if (changed) {
			Changed?.Invoke();
		}
	}

	public void Remove(string? localPath) {
		string key = NormalizeDirectoryKey(localPath);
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
				RebuildIndexLocked();
				isDirty = true;
				ScheduleDebouncedSaveLocked();
			}
		}

		if (removed) {
			Changed?.Invoke();
		}
	}

	public int PruneMissingDirectories(out List<RecentVisitedLocationEntry> removedEntries) {
		removedEntries = [];
		IReadOnlyList<RecentVisitedLocationEntry> snapshot = GetSnapshot();
		if (snapshot.Count == 0) {
			return 0;
		}

		HashSet<string> missingKeys = new(StringComparer.OrdinalIgnoreCase);
		foreach (RecentVisitedLocationEntry entry in snapshot) {
			if (!DirectoryExistsSafe(entry.NormalizedPath)) {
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
				RebuildIndexLocked();
				isDirty = true;
				ScheduleDebouncedSaveLocked();
			}
		}

		if (removedEntries.Count > 0) {
			Changed?.Invoke();
		}
		return removedEntries.Count;
	}

	private static bool DirectoryExistsSafe(string path) {
		try {
			return Directory.Exists(path);
		} catch {
			return false;
		}
	}

	public void ClearAll() {
		bool hadAny;
		lock (syncGate) {
			hadAny = ordered.Count > 0;
			ordered.Clear();
			rankIndex.Clear();
			if (hadAny) {
				isDirty = true;
				ScheduleDebouncedSaveLocked();
			}
		}
		if (hadAny) {
			Changed?.Invoke();
		}
	}

	public void RestoreSnapshot(IReadOnlyList<RecentVisitedLocationEntry> entries) {
		if (entries is null || entries.Count == 0) {
			return;
		}

		bool restored = false;
		lock (syncGate) {
			foreach (RecentVisitedLocationEntry entry in entries) {
				string key = NormalizeDirectoryKey(entry.NormalizedPath);
				if (key.Length == 0 || rankIndex.ContainsKey(key)) {
					continue;
				}
				string displayName = string.IsNullOrWhiteSpace(entry.DisplayName)
					? ResolveDisplayName(key)
					: entry.DisplayName;
				ordered.Add(new RecentVisitedLocationEntry(key, displayName, entry.LastVisitedUtcTicks));
				restored = true;
			}
			if (restored) {
				ordered.Sort(static (a, b) => b.LastVisitedUtcTicks.CompareTo(a.LastVisitedUtcTicks));
				if (ordered.Count > maxCount) {
					ordered.RemoveRange(maxCount, ordered.Count - maxCount);
				}
				RebuildIndexLocked();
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
				RebuildIndexLocked();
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

		PersistedRecentLocationsDocument? snapshot = null;
		lock (syncGate) {
			if (!isDirty) {
				return;
			}
			isDirty = false;
			snapshot = BuildDocumentLocked();
		}

		WriteDocumentToDisk(backingFilePath, snapshot);
	}

	private void RebuildIndexLocked() {
		rankIndex.Clear();
		for (int i = 0; i < ordered.Count; i++) {
			RecentVisitedLocationEntry item = ordered[i];
			rankIndex[item.NormalizedPath] = (i, item.LastVisitedUtcTicks);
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

	private PersistedRecentLocationsDocument BuildDocumentLocked() {
		PersistedRecentLocationsDocument doc = new() {
			Items = new List<PersistedRecentLocationItem>(ordered.Count),
		};
		for (int i = 0; i < ordered.Count; i++) {
			RecentVisitedLocationEntry e = ordered[i];
			doc.Items.Add(new PersistedRecentLocationItem {
				Path = e.NormalizedPath,
				LastVisitedUtcTicks = e.LastVisitedUtcTicks,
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
			PersistedRecentLocationsDocument? doc = JsonSerializer.Deserialize<PersistedRecentLocationsDocument>(json, SerializerOptions);
			if (doc?.Items is null || doc.Items.Count == 0) {
				return;
			}

			lock (syncGate) {
				ordered.Clear();
				HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
				foreach (PersistedRecentLocationItem item in doc.Items) {
					if (ordered.Count >= maxCount) {
						break;
					}
					string key = NormalizeDirectoryKey(item?.Path);
					if (key.Length == 0 || !seen.Add(key)) {
						continue;
					}
					ordered.Add(new RecentVisitedLocationEntry(key, ResolveDisplayName(key), item!.LastVisitedUtcTicks));
				}
				RebuildIndexLocked();
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private static void WriteDocumentToDisk(string targetPath, PersistedRecentLocationsDocument doc) {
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
