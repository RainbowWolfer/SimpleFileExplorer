using RW.Icons;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace SimpleFileExplorer.Framework.Services;

public sealed class QuickAccessItemModel {
	public string Title { get; set; } = string.Empty;

	public string Path { get; set; } = string.Empty;

	public IconNameEnum Icon { get; set; } = IconNameEnum.Folder_Regular;
}

public sealed class QuickAccessConfigModel {
	public bool InitializedDefaults { get; set; } = false;

	public List<QuickAccessItemModel> Items { get; set; } = [];
}

public interface IQuickAccessService {
	IReadOnlyList<QuickAccessItemModel> GetItems();

	bool Pin(string localPath, string? customTitle = null, IconNameEnum icon = IconNameEnum.Folder_Regular);

	bool PinAt(string localPath, int insertIndex, string? customTitle = null, IconNameEnum icon = IconNameEnum.Folder_Regular);

	bool PinManyAt(IReadOnlyList<string> localPaths, int insertIndex, out int addedCount, out int movedCount);

	bool TryGetItem(string localPath, out QuickAccessItemModel? item, out int index);

	bool Unpin(string localPath);

	bool Rename(string localPath, string newTitle);

	bool MoveItem(int fromIndex, int toIndex);

	bool MoveRelative(string localPath, int delta);

	int IndexOf(string localPath);

	bool IsPinned(string localPath);

	event Action? Changed;
}

public sealed class QuickAccessService : JsonSettingsServiceBase<QuickAccessConfigModel>, IQuickAccessService {
	private static readonly Guid DownloadsKnownFolderGuid = new("374DE290-123F-4565-9164-39C4925E467B");

	public static QuickAccessService Instance { get; }

	static QuickAccessService() {
		Instance = new QuickAccessService();
		Instance.LoadSettings();
		Instance.PruneProtectedItems();
		Instance.EnsureSeededDefaults();
	}

	public static bool IsProtectedRecycleBinPath(string? path) {
		if (string.IsNullOrWhiteSpace(path)) {
			return false;
		}
		string normalized = ExplorerLocation.NormalizeLocalPath(path);
		if (normalized.Length == 0) {
			return false;
		}
		if (normalized.Contains(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase)
			|| normalized.EndsWith(@"\$Recycle.Bin", StringComparison.OrdinalIgnoreCase)) {
			return true;
		}
		return RecycleBinService.Instance.TryGetMetadata(normalized, out _);
	}

	private void PruneProtectedItems() {
		if (Model.Items is null || Model.Items.Count == 0) {
			return;
		}
		int removed = Model.Items.RemoveAll(item => item is null || IsProtectedRecycleBinPath(item.Path));
		if (removed > 0) {
			SaveSettings();
		}
	}

	private QuickAccessService() {
	}

	public override string FilePath => FolderConfig.QuickAccessFilePath;

	public event Action? Changed;

	public override QuickAccessConfigModel GetDefaultModel() => new();

	public IReadOnlyList<QuickAccessItemModel> GetItems() => Model.Items;

	public void ReplaceAllItems(QuickAccessConfigModel? replacement) {
		List<QuickAccessItemModel> cleaned = [];
		HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
		if (replacement?.Items is not null) {
			foreach (QuickAccessItemModel item in replacement.Items) {
				if (item is null || string.IsNullOrWhiteSpace(item.Path)) {
					continue;
				}
				string normalized = ExplorerLocation.NormalizeLocalPath(item.Path);
				if (normalized.Length == 0 || IsProtectedRecycleBinPath(normalized) || !seen.Add(normalized)) {
					continue;
				}
				cleaned.Add(new QuickAccessItemModel {
					Title = string.IsNullOrWhiteSpace(item.Title)
						? ExplorerLocation.FromLocalPath(normalized).DisplayName
						: item.Title.Trim(),
					Path = normalized,
					Icon = item.Icon,
				});
			}
		}

		Model = new QuickAccessConfigModel {
			InitializedDefaults = true,
			Items = cleaned,
		};
		SaveSettings();
		Changed?.Invoke();
	}

	public bool IsPinned(string localPath) {
		string normalized = ExplorerLocation.NormalizeLocalPath(localPath);
		if (normalized.Length == 0) {
			return false;
		}
		foreach (QuickAccessItemModel item in Model.Items) {
			if (string.Equals(item.Path, normalized, StringComparison.OrdinalIgnoreCase)) {
				return true;
			}
		}
		return false;
	}

	public bool Pin(string localPath, string? customTitle = null, IconNameEnum icon = IconNameEnum.Folder_Regular) {
		string normalized = ExplorerLocation.NormalizeLocalPath(localPath);
		if (normalized.Length == 0 || IsProtectedRecycleBinPath(normalized) || IsPinned(normalized)) {
			return false;
		}

		ExplorerLocation loc = ExplorerLocation.FromLocalPath(normalized);
		string title = string.IsNullOrWhiteSpace(customTitle) ? loc.DisplayName : customTitle.Trim();
		IconNameEnum effectiveIcon = icon == IconNameEnum.Folder_Regular
			? ResolveSemanticPinIcon(normalized)
			: icon;

		Model.Items.Add(new QuickAccessItemModel {
			Title = title,
			Path = normalized,
			Icon = effectiveIcon,
		});
		SaveSettings();
		Changed?.Invoke();
		return true;
	}

	public bool PinAt(string localPath, int insertIndex, string? customTitle = null, IconNameEnum icon = IconNameEnum.Folder_Regular) {
		string normalized = ExplorerLocation.NormalizeLocalPath(localPath);
		if (normalized.Length == 0 || IsProtectedRecycleBinPath(normalized)) {
			return false;
		}

		int existingIdx = IndexOf(normalized);
		if (existingIdx >= 0) {
			int targetIdx = insertIndex > existingIdx ? (insertIndex - 1) : insertIndex;
			return MoveItem(existingIdx, Math.Clamp(targetIdx, 0, Math.Max(0, Model.Items.Count - 1)));
		}

		ExplorerLocation loc = ExplorerLocation.FromLocalPath(normalized);
		string title = string.IsNullOrWhiteSpace(customTitle) ? loc.DisplayName : customTitle.Trim();
		IconNameEnum effectiveIcon = icon == IconNameEnum.Folder_Regular
			? ResolveSemanticPinIcon(normalized)
			: icon;

		int clampedInsert = Math.Clamp(insertIndex, 0, Model.Items.Count);
		Model.Items.Insert(clampedInsert, new QuickAccessItemModel {
			Title = title,
			Path = normalized,
			Icon = effectiveIcon,
		});
		SaveSettings();
		Changed?.Invoke();
		return true;
	}

	public bool PinManyAt(IReadOnlyList<string> localPaths, int insertIndex, out int addedCount, out int movedCount) {
		addedCount = 0;
		movedCount = 0;
		if (localPaths is null || localPaths.Count == 0) {
			return false;
		}

		int cursor = Math.Clamp(insertIndex, 0, Model.Items.Count);
		HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

		foreach (string raw in localPaths) {
			string normalized = ExplorerLocation.NormalizeLocalPath(raw);
			if (normalized.Length == 0 || IsProtectedRecycleBinPath(normalized) || !seen.Add(normalized)) {
				continue;
			}

			int existingIdx = IndexOf(normalized);
			if (existingIdx >= 0) {
				int targetIdx = cursor > existingIdx ? (cursor - 1) : cursor;
				targetIdx = Math.Clamp(targetIdx, 0, Math.Max(0, Model.Items.Count - 1));
				if (targetIdx != existingIdx) {
					QuickAccessItemModel moving = Model.Items[existingIdx];
					Model.Items.RemoveAt(existingIdx);
					Model.Items.Insert(targetIdx, moving);
					movedCount++;
				}
				cursor = Math.Min(Model.Items.Count, targetIdx + 1);
			} else {
				ExplorerLocation loc = ExplorerLocation.FromLocalPath(normalized);
				int clampedInsert = Math.Clamp(cursor, 0, Model.Items.Count);
				Model.Items.Insert(clampedInsert, new QuickAccessItemModel {
					Title = loc.DisplayName,
					Path = normalized,
					Icon = ResolveSemanticPinIcon(normalized),
				});
				addedCount++;
				cursor = clampedInsert + 1;
			}
		}

		if (addedCount == 0 && movedCount == 0) {
			return false;
		}

		SaveSettings();
		Changed?.Invoke();
		return true;
	}

	public int IndexOf(string localPath) {
		string normalized = ExplorerLocation.NormalizeLocalPath(localPath);
		if (normalized.Length == 0) {
			return -1;
		}
		for (int i = 0; i < Model.Items.Count; i++) {
			if (string.Equals(Model.Items[i].Path, normalized, StringComparison.OrdinalIgnoreCase)) {
				return i;
			}
		}
		return -1;
	}

	public bool Rename(string localPath, string newTitle) {
		if (string.IsNullOrWhiteSpace(newTitle)) {
			return false;
		}
		int idx = IndexOf(localPath);
		if (idx < 0) {
			return false;
		}

		string trimmed = newTitle.Trim();
		if (string.Equals(Model.Items[idx].Title, trimmed, StringComparison.Ordinal)) {
			return true;
		}

		Model.Items[idx].Title = trimmed;
		SaveSettings();
		Changed?.Invoke();
		return true;
	}

	public bool MoveItem(int fromIndex, int toIndex) {
		int count = Model.Items.Count;
		if ((uint)fromIndex >= (uint)count || count <= 1) {
			return false;
		}

		int clampedTarget = Math.Clamp(toIndex, 0, count - 1);
		if (fromIndex == clampedTarget) {
			return false;
		}

		QuickAccessItemModel moving = Model.Items[fromIndex];
		Model.Items.RemoveAt(fromIndex);
		Model.Items.Insert(clampedTarget, moving);
		SaveSettings();
		Changed?.Invoke();
		return true;
	}

	public bool MoveRelative(string localPath, int delta) {
		if (delta == 0) {
			return false;
		}
		int idx = IndexOf(localPath);
		if (idx < 0) {
			return false;
		}
		int target = idx + delta;
		if (target < 0 || target >= Model.Items.Count) {
			return false;
		}
		return MoveItem(idx, target);
	}

	public bool TryGetItem(string localPath, out QuickAccessItemModel? item, out int index) {
		item = null;
		index = IndexOf(localPath);
		if (index < 0 || index >= Model.Items.Count) {
			return false;
		}
		QuickAccessItemModel src = Model.Items[index];
		item = new QuickAccessItemModel {
			Title = src.Title,
			Path = src.Path,
			Icon = src.Icon,
		};
		return true;
	}

	public bool Unpin(string localPath) {
		string normalized = ExplorerLocation.NormalizeLocalPath(localPath);
		if (normalized.Length == 0) {
			return false;
		}

		int removed = Model.Items.RemoveAll(x => string.Equals(x.Path, normalized, StringComparison.OrdinalIgnoreCase));
		if (removed <= 0) {
			return false;
		}

		SaveSettings();
		Changed?.Invoke();
		return true;
	}

	private void EnsureSeededDefaults() {
		if (Model.InitializedDefaults) {
			return;
		}

		Model.InitializedDefaults = true;
		TryAddCandidate(AppStrings.SystemFolder_Desktop, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), IconNameEnum.Desktop_Regular);
		TryAddCandidate(AppStrings.SystemFolder_Downloads, ResolveDownloadsFolderPath(), IconNameEnum.ArrowDownload_Regular);
		TryAddCandidate(AppStrings.SystemFolder_Documents, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), IconNameEnum.Document_Regular);
		TryAddCandidate(AppStrings.SystemFolder_Pictures, Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), IconNameEnum.Image_Regular);
		TryAddCandidate(AppStrings.SystemFolder_Videos, Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), IconNameEnum.Video_Regular);
		SaveSettings();
	}

	public static IconNameEnum ResolveSemanticPinIcon(string normalizedLocalPath) {
		if (string.IsNullOrWhiteSpace(normalizedLocalPath)) {
			return IconNameEnum.Folder_Regular;
		}

		if (ExplorerLocation.FromLocalPath(normalizedLocalPath).IsDriveRoot) {
			return IconNameEnum.HardDrive_Regular;
		}

		SystemTreeFolderKind[] knownKinds = [
			SystemTreeFolderKind.Desktop,
			SystemTreeFolderKind.Downloads,
			SystemTreeFolderKind.Documents,
			SystemTreeFolderKind.Pictures,
			SystemTreeFolderKind.Videos,
			SystemTreeFolderKind.Music,
			SystemTreeFolderKind.OneDrive,
			SystemTreeFolderKind.UserProfile,
		];
		foreach (SystemTreeFolderKind kind in knownKinds) {
			string? knownPath = SystemTreeEntryConfigModel.TryResolvePhysicalPath(kind);
			if (!string.IsNullOrEmpty(knownPath)
				&& string.Equals(knownPath, normalizedLocalPath, StringComparison.OrdinalIgnoreCase)) {
				return SystemTreeEntryConfigModel.GetIcon(kind);
			}
		}

		return IconNameEnum.Folder_Regular;
	}

	public static FileIconTintKind ResolvePinTintKind(IconNameEnum icon) => icon == IconNameEnum.Folder_Regular
			? FileIconTintKind.Folder
			: FileIconTintKind.Drive;

	private void TryAddCandidate(string title, string? candidatePath, IconNameEnum icon) {
		if (string.IsNullOrWhiteSpace(candidatePath)) {
			return;
		}
		string normalized = ExplorerLocation.NormalizeLocalPath(candidatePath);
		if (normalized.Length == 0 || IsPinned(normalized)) {
			return;
		}
		if (Directory.Exists(normalized)) {
			Model.Items.Add(new QuickAccessItemModel {
				Title = title,
				Path = normalized,
				Icon = icon,
			});
		}
	}

	private static string? ResolveDownloadsFolderPath() {
		try {
			int hr = SHGetKnownFolderPath(in DownloadsKnownFolderGuid, 0, nint.Zero, out nint pszPath);
			if (hr == 0 && pszPath != nint.Zero) {
				try {
					return Marshal.PtrToStringUni(pszPath);
				} finally {
					Marshal.FreeCoTaskMem(pszPath);
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		return string.IsNullOrWhiteSpace(profile) ? null : Path.Combine(profile, "Downloads");
	}

	[DllImport("shell32.dll", ExactSpelling = true)]
	private static extern int SHGetKnownFolderPath(in Guid rfid, uint dwFlags, nint hToken, out nint ppszPath);
}
