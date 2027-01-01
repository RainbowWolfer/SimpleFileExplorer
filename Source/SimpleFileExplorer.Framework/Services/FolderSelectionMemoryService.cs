using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.FileSystem;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace SimpleFileExplorer.Framework.Services;

public readonly record struct FolderSelectionSnapshot(
	string? FocusedPath,
	string[] SelectedPaths,
	double VerticalOffset,
	long LastUpdatedUtcTicks
);

public sealed class PersistedFolderSelectionEntry {
	public string LocationKey { get; set; } = string.Empty;

	public string? FocusedPath { get; set; }

	public List<string> SelectedPaths { get; set; } = [];

	public double VerticalOffset { get; set; }

	public long LastUpdatedUtcTicks { get; set; }
}

public sealed class PersistedFolderSelectionDocument {
	public List<PersistedFolderSelectionEntry> Entries { get; set; } = [];
}

public interface IFolderSelectionMemoryService {
	event Action? MemoryChanged;

	int RememberedFolderCount { get; }

	bool TryGet(ExplorerLocation location, out FolderSelectionSnapshot snapshot);

	void Record(
		ExplorerLocation location,
		string? focusedPath,
		IReadOnlyCollection<string>? selectedPaths,
		double verticalOffset
	);

	void Remove(ExplorerLocation location);

	void ReplaceRememberedPath(ExplorerLocation location, string oldFullPath, string newFullPath);

	void ClearAll();

	void FlushToDisk();
}

/// <summary>
/// 每列表默认选中项与纵向滚动位置跨会话记忆服务：
/// 1. 仅记录在列表中被成功进入或打开（Enter / 双击 / 新标签或新窗口打开）的目标项与当时滚动位置，单纯选中/浏览不覆盖；
/// 2. 内存 O(1) 查询与写入，LRU 有界上限（1,024 个目录），后台防抖原子落盘（.tmp 替换），关闭时同步 Flush。
/// </summary>
public sealed class FolderSelectionMemoryService : IFolderSelectionMemoryService, IDisposable {
	public const int MaxRememberedFolders = 1024;
	public const int MaxSelectedPathsPerFolder = 256;
	private const int SaveDebounceMilliseconds = 800;

	private static readonly JsonSerializerOptions SerializerOptions = new() {
		WriteIndented = false,
	};

	public static FolderSelectionMemoryService Instance { get; } = new(FolderConfig.FolderSelectionMemoryFilePath);

	private readonly string? backingFilePath;
	private readonly object syncGate = new();
	private readonly Dictionary<string, FolderSelectionSnapshot> entries = new(StringComparer.OrdinalIgnoreCase);
	private readonly Timer? saveDebounceTimer;
	private bool isDirty;
	private bool isDisposed;

	public event Action? MemoryChanged;

	public FolderSelectionMemoryService(string? backingFilePath) {
		this.backingFilePath = string.IsNullOrWhiteSpace(backingFilePath) ? null : backingFilePath;
		if (this.backingFilePath is not null) {
			saveDebounceTimer = new Timer(OnSaveDebounceTimerTick, null, Timeout.Infinite, Timeout.Infinite);
			LoadFromDisk();
		}
	}

	public int RememberedFolderCount {
		get {
			lock (syncGate) {
				return entries.Count;
			}
		}
	}

	public static string NormalizeLocationKey(ExplorerLocation location) {
		switch (location.Kind) {
			case LocationKind.ThisPc:
				// “此电脑”驱动器根页不参与跨会话选中记忆
				return string.Empty;
			case LocationKind.QuickAccess:
				return "quickaccess://root";
			case LocationKind.RecycleBin:
				return "recyclebin://root";
			case LocationKind.LocalPath: {
				string raw = (location.Path ?? string.Empty).Trim();
				if (raw.Length == 0) {
					return string.Empty;
				}
				if (raw.Length == 2 && char.IsAsciiLetter(raw[0]) && raw[1] == ':') {
					return $"{char.ToUpperInvariant(raw[0])}:\\";
				}
				if (raw.Length == 3 && char.IsAsciiLetter(raw[0]) && raw[1] == ':' && (raw[2] == '\\' || raw[2] == '/')) {
					return $"{char.ToUpperInvariant(raw[0])}:\\";
				}
				return raw.Replace('/', '\\').TrimEnd('\\');
			}
			default:
				return (location.AddressText ?? string.Empty).Trim();
		}
	}

	public bool TryGet(ExplorerLocation location, out FolderSelectionSnapshot snapshot) {
		string key = NormalizeLocationKey(location);
		if (string.IsNullOrEmpty(key)) {
			snapshot = default;
			return false;
		}

		lock (syncGate) {
			return entries.TryGetValue(key, out snapshot);
		}
	}

	public void Record(
		ExplorerLocation location,
		string? focusedPath,
		IReadOnlyCollection<string>? selectedPaths,
		double verticalOffset
	) {
		string key = NormalizeLocationKey(location);
		if (string.IsNullOrEmpty(key)) {
			return;
		}

		string? cleanFocus = string.IsNullOrWhiteSpace(focusedPath) ? null : focusedPath.Trim();
		string[] normalizedSelected = BuildCappedSelectedArray(selectedPaths, cleanFocus);

		if (cleanFocus is null && normalizedSelected.Length == 0) {
			Remove(location);
			return;
		}

		double sanitizedOffset = double.IsNaN(verticalOffset) || double.IsInfinity(verticalOffset) || verticalOffset < 0.0
			? 0.0
			: Math.Round(verticalOffset, 1);

		FolderSelectionSnapshot next = new(
			FocusedPath: cleanFocus ?? (normalizedSelected.Length > 0 ? normalizedSelected[0] : null),
			SelectedPaths: normalizedSelected,
			VerticalOffset: sanitizedOffset,
			LastUpdatedUtcTicks: DateTime.UtcNow.Ticks
		);

		bool countChanged = false;
		lock (syncGate) {
			bool existed = entries.TryGetValue(key, out FolderSelectionSnapshot existing);
			if (existed && AreSnapshotsEquivalent(in existing, in next)) {
				return;
			}

			entries[key] = next;
			if (!existed) {
				countChanged = true;
				TrimExcessLocked();
			}
			isDirty = true;
			ScheduleDebouncedSaveLocked();
		}

		if (countChanged) {
			MemoryChanged?.Invoke();
		}
	}

	public void Remove(ExplorerLocation location) {
		string key = NormalizeLocationKey(location);
		if (string.IsNullOrEmpty(key)) {
			return;
		}

		bool removed;
		lock (syncGate) {
			removed = entries.Remove(key);
			if (removed) {
				isDirty = true;
				ScheduleDebouncedSaveLocked();
			}
		}

		if (removed) {
			MemoryChanged?.Invoke();
		}
	}

	public void ReplaceRememberedPath(ExplorerLocation location, string oldFullPath, string newFullPath) {
		string key = NormalizeLocationKey(location);
		if (string.IsNullOrEmpty(key) || string.IsNullOrWhiteSpace(oldFullPath) || string.IsNullOrWhiteSpace(newFullPath)) {
			return;
		}

		string cleanOld = oldFullPath.Trim();
		string cleanNew = newFullPath.Trim();
		if (string.Equals(cleanOld, cleanNew, StringComparison.OrdinalIgnoreCase)) {
			return;
		}

		lock (syncGate) {
			if (!entries.TryGetValue(key, out FolderSelectionSnapshot existing)) {
				return;
			}

			bool changed = false;
			string? nextFocus = existing.FocusedPath;
			if (!string.IsNullOrEmpty(nextFocus) && string.Equals(nextFocus, cleanOld, StringComparison.OrdinalIgnoreCase)) {
				nextFocus = cleanNew;
				changed = true;
			}

			string[] nextSelected = existing.SelectedPaths;
			if (existing.SelectedPaths.Length > 0) {
				string[]? cloned = null;
				for (int i = 0; i < existing.SelectedPaths.Length; i++) {
					if (string.Equals(existing.SelectedPaths[i], cleanOld, StringComparison.OrdinalIgnoreCase)) {
						cloned ??= [.. existing.SelectedPaths];
						cloned[i] = cleanNew;
						changed = true;
					}
				}
				if (cloned is not null) {
					nextSelected = cloned;
				}
			}

			if (!changed) {
				return;
			}

			entries[key] = new FolderSelectionSnapshot(
				FocusedPath: nextFocus,
				SelectedPaths: nextSelected,
				VerticalOffset: existing.VerticalOffset,
				LastUpdatedUtcTicks: DateTime.UtcNow.Ticks
			);
			isDirty = true;
			ScheduleDebouncedSaveLocked();
		}
	}

	public void ClearAll() {
		bool hadEntries;
		lock (syncGate) {
			hadEntries = entries.Count > 0;
			entries.Clear();
			isDirty = true;
		}

		FlushToDisk();
		if (hadEntries) {
			MemoryChanged?.Invoke();
		}
	}

	public void FlushToDisk() {
		if (backingFilePath is null) {
			return;
		}

		PersistedFolderSelectionDocument? docToWrite = null;
		lock (syncGate) {
			if (!isDirty) {
				return;
			}
			isDirty = false;
			docToWrite = ExportDocumentLocked();
		}

		WriteDocumentAtomically(backingFilePath, docToWrite);
	}

	public void Dispose() {
		if (isDisposed) {
			return;
		}
		isDisposed = true;
		try {
			saveDebounceTimer?.Dispose();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		FlushToDisk();
	}

	private static string[] BuildCappedSelectedArray(IReadOnlyCollection<string>? selectedPaths, string? cleanFocus) {
		if (selectedPaths is null || selectedPaths.Count == 0) {
			return cleanFocus is not null ? [cleanFocus] : [];
		}

		List<string> list = new(Math.Min(selectedPaths.Count, MaxSelectedPathsPerFolder));
		bool containsFocus = false;

		foreach (string raw in selectedPaths) {
			if (string.IsNullOrWhiteSpace(raw)) {
				continue;
			}
			string item = raw.Trim();
			if (cleanFocus is not null && string.Equals(item, cleanFocus, StringComparison.OrdinalIgnoreCase)) {
				containsFocus = true;
			}
			if (list.Count < MaxSelectedPathsPerFolder) {
				list.Add(item);
			} else if (containsFocus || cleanFocus is null) {
				break;
			}
		}

		if (cleanFocus is not null && !containsFocus && list.Count > 0) {
			if (list.Count >= MaxSelectedPathsPerFolder) {
				list[^1] = cleanFocus;
			} else {
				list.Add(cleanFocus);
			}
		}

		return list.Count == 0 ? [] : [.. list];
	}

	private static bool AreSnapshotsEquivalent(in FolderSelectionSnapshot a, in FolderSelectionSnapshot b) {
		if (!string.Equals(a.FocusedPath, b.FocusedPath, StringComparison.OrdinalIgnoreCase)) {
			return false;
		}
		if (Math.Abs(a.VerticalOffset - b.VerticalOffset) >= 0.5) {
			return false;
		}
		if (a.SelectedPaths.Length != b.SelectedPaths.Length) {
			return false;
		}
		for (int i = 0; i < a.SelectedPaths.Length; i++) {
			if (!string.Equals(a.SelectedPaths[i], b.SelectedPaths[i], StringComparison.OrdinalIgnoreCase)) {
				return false;
			}
		}
		return true;
	}

	private void TrimExcessLocked() {
		if (entries.Count <= MaxRememberedFolders) {
			return;
		}

		List<KeyValuePair<string, long>> byAge = new(entries.Count);
		foreach (KeyValuePair<string, FolderSelectionSnapshot> kv in entries) {
			byAge.Add(new KeyValuePair<string, long>(kv.Key, kv.Value.LastUpdatedUtcTicks));
		}
		byAge.Sort(static (x, y) => x.Value.CompareTo(y.Value));

		int toRemove = entries.Count - MaxRememberedFolders;
		for (int i = 0; i < toRemove; i++) {
			_ = entries.Remove(byAge[i].Key);
		}
	}

	private void ScheduleDebouncedSaveLocked() {
		if (saveDebounceTimer is null || isDisposed) {
			return;
		}
		try {
			_ = saveDebounceTimer.Change(SaveDebounceMilliseconds, Timeout.Infinite);
		} catch (ObjectDisposedException) {
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private void OnSaveDebounceTimerTick(object? _) => FlushToDisk();

	private PersistedFolderSelectionDocument ExportDocumentLocked() {
		List<PersistedFolderSelectionEntry> exported = new(entries.Count);
		foreach (KeyValuePair<string, FolderSelectionSnapshot> kv in entries) {
			FolderSelectionSnapshot snap = kv.Value;
			exported.Add(new PersistedFolderSelectionEntry {
				LocationKey = kv.Key,
				FocusedPath = snap.FocusedPath,
				SelectedPaths = [.. snap.SelectedPaths],
				VerticalOffset = snap.VerticalOffset,
				LastUpdatedUtcTicks = snap.LastUpdatedUtcTicks,
			});
		}
		exported.Sort(static (a, b) => b.LastUpdatedUtcTicks.CompareTo(a.LastUpdatedUtcTicks));
		return new PersistedFolderSelectionDocument {
			Entries = exported,
		};
	}

	private void LoadFromDisk() {
		if (backingFilePath is null || !File.Exists(backingFilePath)) {
			return;
		}

		try {
			string json = File.ReadAllText(backingFilePath);
			if (string.IsNullOrWhiteSpace(json)) {
				return;
			}

			PersistedFolderSelectionDocument? doc = JsonSerializer.Deserialize<PersistedFolderSelectionDocument>(json, SerializerOptions);
			if (doc?.Entries is null || doc.Entries.Count == 0) {
				return;
			}

			bool prunedLegacyIgnored = false;
			lock (syncGate) {
				entries.Clear();
				foreach (PersistedFolderSelectionEntry item in doc.Entries) {
					if (item is null || string.IsNullOrWhiteSpace(item.LocationKey)) {
						continue;
					}
					string normalizedKey = item.LocationKey.Trim();
					if (string.Equals(normalizedKey, "thispc://root", StringComparison.OrdinalIgnoreCase)) {
						prunedLegacyIgnored = true;
						continue;
					}
					string? cleanFocus = string.IsNullOrWhiteSpace(item.FocusedPath) ? null : item.FocusedPath.Trim();
					string[] selectedArr = BuildCappedSelectedArray(item.SelectedPaths, cleanFocus);
					if (cleanFocus is null && selectedArr.Length == 0) {
						continue;
					}
					double offset = double.IsNaN(item.VerticalOffset) || double.IsInfinity(item.VerticalOffset) || item.VerticalOffset < 0.0
						? 0.0
						: Math.Round(item.VerticalOffset, 1);
					long ticks = item.LastUpdatedUtcTicks > 0 ? item.LastUpdatedUtcTicks : DateTime.UtcNow.Ticks;

					entries[normalizedKey] = new FolderSelectionSnapshot(
						FocusedPath: cleanFocus ?? (selectedArr.Length > 0 ? selectedArr[0] : null),
						SelectedPaths: selectedArr,
						VerticalOffset: offset,
						LastUpdatedUtcTicks: ticks
					);
				}
				TrimExcessLocked();
				isDirty = prunedLegacyIgnored;
				if (prunedLegacyIgnored) {
					ScheduleDebouncedSaveLocked();
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private static void WriteDocumentAtomically(string targetPath, PersistedFolderSelectionDocument doc) {
		try {
			string? parentDir = Path.GetDirectoryName(targetPath);
			if (!string.IsNullOrEmpty(parentDir)) {
				_ = Directory.CreateDirectory(parentDir);
			}
			string tempPath = targetPath + ".tmp";
			string json = JsonSerializer.Serialize(doc, SerializerOptions);
			File.WriteAllText(tempPath, json);
			File.Move(tempPath, targetPath, overwrite: true);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}
}
