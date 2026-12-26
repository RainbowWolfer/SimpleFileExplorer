using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using System;
using System.Collections.Generic;

namespace SimpleFileExplorer.ViewModels;

public enum DetailsColumnKind : byte {
	RowNumber = 0,
	Name = 1,
	Type = 2,
	Size = 3,
	ModifiedTime = 4,
	CreatedTime = 5,
	DriveFreeSpace = 6,
	DriveUsageBar = 7,
	ParentPath = 8,
	ImageDimensions = 9,
	MediaInfo = 10,
	FileVersion = 11,
	FileHash = 12,
}

public enum DetailsColumnMode : byte {
	NormalDirectory = 0,
	ThisPc = 1,
	SearchResults = 2,
}

public sealed class DetailsColumnDefinition {
	public required DetailsColumnKind Kind { get; init; }

	public required string Header { get; set; }

	public required double DefaultWidth { get; init; }

	public double Width { get; set; }

	public double MinWidth { get; init; } = 52.0;

	public bool DefaultIsVisible { get; init; } = true;

	public bool IsVisible { get; set; } = true;

	public bool CanHide { get; init; } = true;

	public bool IsRightAligned { get; init; } = false;

	public FileSortColumn? SortColumn { get; init; }
}

public sealed record ColumnStateSnapshot(DetailsColumnKind Kind, double Width, bool IsVisible);

/// <summary>
/// 详细信息表格列配置模型：
/// 分别维护“常规文件夹模式”与“此电脑磁盘模式”两套列宽与显隐状态，切换目录时无缝保留用户手工调宽结果。
/// </summary>
public sealed class DetailsColumnLayout {
	private readonly List<DetailsColumnDefinition> directoryColumns;
	private readonly List<DetailsColumnDefinition> thisPcColumns;
	private readonly List<DetailsColumnDefinition> searchResultColumns;
	private readonly List<DetailsColumnDefinition> visibleColumns = [];

	public DetailsColumnMode Mode { get; private set; } = DetailsColumnMode.NormalDirectory;

	public bool IsThisPcMode => Mode == DetailsColumnMode.ThisPc;

	public IReadOnlyList<DetailsColumnDefinition> ActiveAllColumns => Mode switch {
		DetailsColumnMode.ThisPc => thisPcColumns,
		DetailsColumnMode.SearchResults => searchResultColumns,
		_ => directoryColumns,
	};

	public IReadOnlyList<DetailsColumnDefinition> VisibleColumns => visibleColumns;

	public double TotalVisibleWidth { get; private set; }

	public event Action? LayoutChanged;

	public DetailsColumnLayout() {
		directoryColumns = [
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.RowNumber,
				Header = "#",
				DefaultWidth = 46.0,
				Width = 46.0,
				MinWidth = 38.0,
				IsRightAligned = true,
				CanHide = true,
				SortColumn = null,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.Name,
				Header = "名称",
				DefaultWidth = 246.0,
				Width = 246.0,
				MinWidth = 120.0,
				IsRightAligned = false,
				CanHide = false,
				SortColumn = FileSortColumn.Name,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.Type,
				Header = "类型",
				DefaultWidth = 120.0,
				Width = 120.0,
				MinWidth = 72.0,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.Type,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.Size,
				Header = "大小",
				DefaultWidth = 164.0,
				Width = 164.0,
				MinWidth = 76.0,
				IsRightAligned = true,
				CanHide = true,
				SortColumn = FileSortColumn.Size,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.ModifiedTime,
				Header = "修改日期",
				DefaultWidth = 142.0,
				Width = 142.0,
				MinWidth = 96.0,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.ModifiedTime,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.CreatedTime,
				Header = "创建日期",
				DefaultWidth = 142.0,
				Width = 142.0,
				MinWidth = 96.0,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.CreatedTime,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.ImageDimensions,
				Header = "尺寸 / 比例",
				DefaultWidth = 136.0,
				Width = 136.0,
				MinWidth = 84.0,
				DefaultIsVisible = false,
				IsVisible = false,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.ImageDimensions,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.MediaInfo,
				Header = "时长 / 码率",
				DefaultWidth = 136.0,
				Width = 136.0,
				MinWidth = 84.0,
				DefaultIsVisible = false,
				IsVisible = false,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.MediaDuration,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.FileVersion,
				Header = "文件版本",
				DefaultWidth = 116.0,
				Width = 116.0,
				MinWidth = 76.0,
				DefaultIsVisible = false,
				IsVisible = false,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.FileVersion,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.FileHash,
				Header = FormatHashColumnHeader(AppSettingsService.Instance.Model.PreferredHashAlgorithm),
				DefaultWidth = 168.0,
				Width = 168.0,
				MinWidth = 104.0,
				DefaultIsVisible = false,
				IsVisible = false,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.FileHash,
			},
		];

		thisPcColumns = [
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.RowNumber,
				Header = "#",
				DefaultWidth = 46.0,
				Width = 46.0,
				MinWidth = 38.0,
				IsRightAligned = true,
				CanHide = true,
				SortColumn = null,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.Name,
				Header = "名称",
				DefaultWidth = 196.0,
				Width = 196.0,
				MinWidth = 120.0,
				IsRightAligned = false,
				CanHide = false,
				SortColumn = FileSortColumn.Name,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.Type,
				Header = "类型",
				DefaultWidth = 136.0,
				Width = 136.0,
				MinWidth = 80.0,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.Type,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.Size,
				Header = "总大小",
				DefaultWidth = 96.0,
				Width = 96.0,
				MinWidth = 72.0,
				IsRightAligned = true,
				CanHide = true,
				SortColumn = FileSortColumn.Size,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.DriveFreeSpace,
				Header = "可用空间",
				DefaultWidth = 96.0,
				Width = 96.0,
				MinWidth = 72.0,
				IsRightAligned = true,
				CanHide = true,
				SortColumn = null,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.DriveUsageBar,
				Header = "空间占用",
				DefaultWidth = 190.0,
				Width = 190.0,
				MinWidth = 110.0,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = null,
			},
		];

		searchResultColumns = [
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.RowNumber,
				Header = "#",
				DefaultWidth = 48.0,
				Width = 48.0,
				MinWidth = 38.0,
				IsRightAligned = true,
				CanHide = true,
				SortColumn = null,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.Name,
				Header = "名称",
				DefaultWidth = 224.0,
				Width = 224.0,
				MinWidth = 120.0,
				IsRightAligned = false,
				CanHide = false,
				SortColumn = FileSortColumn.Name,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.ParentPath,
				Header = "所在路径",
				DefaultWidth = 248.0,
				Width = 248.0,
				MinWidth = 100.0,
				IsRightAligned = false,
				CanHide = false,
				SortColumn = FileSortColumn.ParentPath,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.Type,
				Header = "类型",
				DefaultWidth = 112.0,
				Width = 112.0,
				MinWidth = 72.0,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.Type,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.Size,
				Header = "大小",
				DefaultWidth = 164.0,
				Width = 164.0,
				MinWidth = 76.0,
				IsRightAligned = true,
				CanHide = true,
				SortColumn = FileSortColumn.Size,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.ModifiedTime,
				Header = "修改日期",
				DefaultWidth = 142.0,
				Width = 142.0,
				MinWidth = 96.0,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.ModifiedTime,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.ImageDimensions,
				Header = "尺寸 / 比例",
				DefaultWidth = 136.0,
				Width = 136.0,
				MinWidth = 84.0,
				DefaultIsVisible = false,
				IsVisible = false,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.ImageDimensions,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.MediaInfo,
				Header = "时长 / 码率",
				DefaultWidth = 136.0,
				Width = 136.0,
				MinWidth = 84.0,
				DefaultIsVisible = false,
				IsVisible = false,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.MediaDuration,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.FileVersion,
				Header = "文件版本",
				DefaultWidth = 116.0,
				Width = 116.0,
				MinWidth = 76.0,
				DefaultIsVisible = false,
				IsVisible = false,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.FileVersion,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.FileHash,
				Header = FormatHashColumnHeader(AppSettingsService.Instance.Model.PreferredHashAlgorithm),
				DefaultWidth = 168.0,
				Width = 168.0,
				MinWidth = 104.0,
				DefaultIsVisible = false,
				IsVisible = false,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.FileHash,
			},
		];

		RebuildVisible();
	}

	public void SetMode(bool isThisPcMode) {
		SetColumnMode(isThisPcMode ? DetailsColumnMode.ThisPc : DetailsColumnMode.NormalDirectory);
	}

	public void SetColumnMode(DetailsColumnMode nextMode) {
		if (Mode == nextMode) {
			return;
		}
		Mode = nextMode;
		RebuildVisible();
		LayoutChanged?.Invoke();
	}

	public void SetColumnWidth(DetailsColumnKind kind, double requestedWidth) {
		foreach (DetailsColumnDefinition col in ActiveAllColumns) {
			if (col.Kind == kind) {
				double clamped = Math.Max(col.MinWidth, Math.Round(requestedWidth));
				if (Math.Abs(col.Width - clamped) > 0.1) {
					col.Width = clamped;
					RebuildVisible();
					LayoutChanged?.Invoke();
				}
				return;
			}
		}
	}

	public bool ToggleColumnVisibility(DetailsColumnKind kind) {
		foreach (DetailsColumnDefinition col in ActiveAllColumns) {
			if (col.Kind == kind && col.CanHide) {
				col.IsVisible = !col.IsVisible;
				RebuildVisible();
				LayoutChanged?.Invoke();
				return true;
			}
		}
		return false;
	}

	public bool IsColumnVisible(DetailsColumnKind kind) {
		for (int i = 0; i < visibleColumns.Count; i++) {
			if (visibleColumns[i].Kind == kind) {
				return true;
			}
		}
		return false;
	}

	public bool EnsureColumnVisible(DetailsColumnKind kind) {
		bool changed = false;
		foreach (DetailsColumnDefinition col in ActiveAllColumns) {
			if (col.Kind == kind && !col.IsVisible) {
				col.IsVisible = true;
				changed = true;
				break;
			}
		}
		if (changed) {
			RebuildVisible();
			LayoutChanged?.Invoke();
		}
		return changed;
	}

	public void SyncHashColumnHeader(FileHashAlgorithm algorithm) {
		string nextHeader = FormatHashColumnHeader(algorithm);
		bool changed = false;
		foreach (DetailsColumnDefinition col in directoryColumns) {
			if (col.Kind == DetailsColumnKind.FileHash && !string.Equals(col.Header, nextHeader, StringComparison.Ordinal)) {
				col.Header = nextHeader;
				changed = true;
			}
		}
		foreach (DetailsColumnDefinition col in searchResultColumns) {
			if (col.Kind == DetailsColumnKind.FileHash && !string.Equals(col.Header, nextHeader, StringComparison.Ordinal)) {
				col.Header = nextHeader;
				changed = true;
			}
		}
		if (changed) {
			LayoutChanged?.Invoke();
		}
	}

	public static string FormatHashColumnHeader(FileHashAlgorithm algorithm) {
		return algorithm == FileHashAlgorithm.Sha256 ? "哈希 (SHA-256)" : "哈希 (XXH3)";
	}

	public void ResetCurrentColumnWidths() {
		foreach (DetailsColumnDefinition col in ActiveAllColumns) {
			col.Width = col.DefaultWidth;
			col.IsVisible = col.DefaultIsVisible;
		}
		RebuildVisible();
		LayoutChanged?.Invoke();
	}

	public (List<ColumnStateSnapshot> DirectoryCols, List<ColumnStateSnapshot> ThisPcCols) ExportSnapshots() {
		List<ColumnStateSnapshot> dirSnap = new(directoryColumns.Count);
		foreach (DetailsColumnDefinition col in directoryColumns) {
			dirSnap.Add(new ColumnStateSnapshot(col.Kind, col.Width, col.IsVisible));
		}

		List<ColumnStateSnapshot> pcSnap = new(thisPcColumns.Count);
		foreach (DetailsColumnDefinition col in thisPcColumns) {
			pcSnap.Add(new ColumnStateSnapshot(col.Kind, col.Width, col.IsVisible));
		}

		return (dirSnap, pcSnap);
	}

	public List<ColumnStateSnapshot> ExportSearchSnapshots() {
		List<ColumnStateSnapshot> searchSnap = new(searchResultColumns.Count);
		foreach (DetailsColumnDefinition col in searchResultColumns) {
			searchSnap.Add(new ColumnStateSnapshot(col.Kind, col.Width, col.IsVisible));
		}
		return searchSnap;
	}

	public void ApplySnapshots(
		IReadOnlyList<ColumnStateSnapshot>? dirSnap,
		IReadOnlyList<ColumnStateSnapshot>? pcSnap,
		IReadOnlyList<ColumnStateSnapshot>? searchSnap = null
	) {
		ApplyToList(directoryColumns, dirSnap, migrateLegacyNarrowSizeColumn: true);
		ApplyToList(thisPcColumns, pcSnap, migrateLegacyNarrowSizeColumn: false);
		ApplyToList(searchResultColumns, searchSnap, migrateLegacyNarrowSizeColumn: true);
		RebuildVisible();
		LayoutChanged?.Invoke();
	}

	private static void ApplyToList(
		List<DetailsColumnDefinition> target,
		IReadOnlyList<ColumnStateSnapshot>? snapshots,
		bool migrateLegacyNarrowSizeColumn
	) {
		if (snapshots is null || snapshots.Count == 0) {
			return;
		}
		foreach (ColumnStateSnapshot snap in snapshots) {
			foreach (DetailsColumnDefinition col in target) {
				if (col.Kind == snap.Kind) {
					if (migrateLegacyNarrowSizeColumn
						&& col.Kind == DetailsColumnKind.Size
						&& Math.Abs(snap.Width - 84.0) < 0.5) {
						col.Width = col.DefaultWidth;
					} else if (snap.Width >= col.MinWidth && snap.Width <= 2000.0) {
						col.Width = Math.Round(snap.Width);
					}
					if (col.CanHide) {
						col.IsVisible = snap.IsVisible;
					}
					break;
				}
			}
		}
	}

	private void RebuildVisible() {
		visibleColumns.Clear();
		double sum = 0.0;
		foreach (DetailsColumnDefinition col in ActiveAllColumns) {
			if (col.IsVisible) {
				visibleColumns.Add(col);
				sum += col.Width;
			}
		}
		TotalVisibleWidth = sum;
	}
}
