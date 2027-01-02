using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Strings;
using SimpleFileExplorer.Framework.Services;
using System;
using System.Collections.Generic;

namespace SimpleFileExplorer.ViewModels;

public enum DetailsColumnMode : byte {
	NormalDirectory = 0,
	ThisPc = 1,
	SearchResults = 2,
	RecycleBin = 3,
	BranchView = 4,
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

/// <summary>
/// 详细信息表格列配置模型：
/// 分别维护“常规文件夹模式”与“此电脑磁盘模式”两套列宽与显隐状态，切换目录时无缝保留用户手工调宽结果。
/// </summary>
public sealed class DetailsColumnLayout {
	private readonly List<DetailsColumnDefinition> directoryColumns;
	private readonly List<DetailsColumnDefinition> thisPcColumns;
	private readonly List<DetailsColumnDefinition> searchResultColumns;
	private readonly List<DetailsColumnDefinition> recycleBinColumns;
	private readonly List<DetailsColumnDefinition> branchViewColumns;
	private readonly List<DetailsColumnDefinition> visibleColumns = [];

	public DetailsColumnMode Mode { get; private set; } = DetailsColumnMode.NormalDirectory;

	public bool IsThisPcMode => Mode == DetailsColumnMode.ThisPc;

	public IReadOnlyList<DetailsColumnDefinition> ActiveAllColumns => Mode switch {
		DetailsColumnMode.ThisPc => thisPcColumns,
		DetailsColumnMode.SearchResults => searchResultColumns,
		DetailsColumnMode.RecycleBin => recycleBinColumns,
		DetailsColumnMode.BranchView => branchViewColumns,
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
				Header = AppStrings.DetailsCol_Header_Name,
				DefaultWidth = 210.0,
				Width = 210.0,
				MinWidth = 120.0,
				IsRightAligned = false,
				CanHide = false,
				SortColumn = FileSortColumn.Name,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.Type,
				Header = AppStrings.DetailsCol_Header_Type,
				DefaultWidth = 120.0,
				Width = 120.0,
				MinWidth = 72.0,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.Type,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.Size,
				Header = AppStrings.DetailsCol_Header_Size,
				DefaultWidth = 164.0,
				Width = 164.0,
				MinWidth = 76.0,
				IsRightAligned = true,
				CanHide = true,
				SortColumn = FileSortColumn.Size,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.ModifiedTime,
				Header = AppStrings.DetailsCol_Header_ModifiedDate,
				DefaultWidth = 142.0,
				Width = 142.0,
				MinWidth = 96.0,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.ModifiedTime,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.CreatedTime,
				Header = AppStrings.DetailsCol_Header_CreatedDate,
				DefaultWidth = 142.0,
				Width = 142.0,
				MinWidth = 96.0,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.CreatedTime,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.ImageDimensions,
				Header = AppStrings.DetailsCol_Header_DimensionsRatio,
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
				Header = AppStrings.DetailsCol_Header_DurationBitrate,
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
				Header = AppStrings.DetailsCol_Header_FileVersion,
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
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.PluginInfo,
				Header = PluginManagerService.Instance.ActiveColumnHeaderTitle,
				DefaultWidth = 140.0,
				Width = 140.0,
				MinWidth = 88.0,
				DefaultIsVisible = false,
				IsVisible = false,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.PluginInfo,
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
				Header = AppStrings.DetailsCol_Header_Name,
				DefaultWidth = 196.0,
				Width = 196.0,
				MinWidth = 120.0,
				IsRightAligned = false,
				CanHide = false,
				SortColumn = FileSortColumn.Name,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.Type,
				Header = AppStrings.DetailsCol_Header_Type,
				DefaultWidth = 136.0,
				Width = 136.0,
				MinWidth = 80.0,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.Type,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.Size,
				Header = AppStrings.DetailsCol_Header_TotalSize,
				DefaultWidth = 96.0,
				Width = 96.0,
				MinWidth = 72.0,
				IsRightAligned = true,
				CanHide = true,
				SortColumn = FileSortColumn.Size,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.DriveFreeSpace,
				Header = AppStrings.Column_DriveFreeSpace,
				DefaultWidth = 96.0,
				Width = 96.0,
				MinWidth = 72.0,
				IsRightAligned = true,
				CanHide = true,
				SortColumn = FileSortColumn.DriveFreeSpace,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.DriveUsageBar,
				Header = AppStrings.Column_DriveUsageBar,
				DefaultWidth = 190.0,
				Width = 190.0,
				MinWidth = 110.0,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = null,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.DriveUsedSpace,
				Header = AppStrings.DetailsCol_Header_UsedSpace,
				DefaultWidth = 96.0,
				Width = 96.0,
				MinWidth = 72.0,
				DefaultIsVisible = false,
				IsVisible = false,
				IsRightAligned = true,
				CanHide = true,
				SortColumn = FileSortColumn.DriveUsedSpace,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.DriveUsedPercent,
				Header = AppStrings.DetailsCol_Header_UsedPercent,
				DefaultWidth = 88.0,
				Width = 88.0,
				MinWidth = 68.0,
				DefaultIsVisible = false,
				IsVisible = false,
				IsRightAligned = true,
				CanHide = true,
				SortColumn = FileSortColumn.DriveUsedPercent,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.DriveFileSystem,
				Header = AppStrings.DetailsCol_Header_FileSystem,
				DefaultWidth = 88.0,
				Width = 88.0,
				MinWidth = 68.0,
				DefaultIsVisible = false,
				IsVisible = false,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.DriveFileSystem,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.DriveVolumeSerial,
				Header = AppStrings.DetailsCol_Header_VolumeSerial,
				DefaultWidth = 104.0,
				Width = 104.0,
				MinWidth = 84.0,
				DefaultIsVisible = false,
				IsVisible = false,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.DriveVolumeSerial,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.DriveClusterSize,
				Header = AppStrings.DetailsCol_Header_ClusterSize,
				DefaultWidth = 84.0,
				Width = 84.0,
				MinWidth = 64.0,
				DefaultIsVisible = false,
				IsVisible = false,
				IsRightAligned = true,
				CanHide = true,
				SortColumn = FileSortColumn.DriveClusterSize,
			},
		];

		searchResultColumns = [
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.RowNumber,
				Header = "#",
				DefaultWidth = 60.0,
				Width = 60.0,
				MinWidth = 38.0,
				IsRightAligned = true,
				CanHide = true,
				SortColumn = null,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.Name,
				Header = AppStrings.DetailsCol_Header_Name,
				DefaultWidth = 224.0,
				Width = 224.0,
				MinWidth = 120.0,
				IsRightAligned = false,
				CanHide = false,
				SortColumn = FileSortColumn.Name,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.ParentPath,
				Header = AppStrings.Column_ParentPath,
				DefaultWidth = 248.0,
				Width = 248.0,
				MinWidth = 100.0,
				IsRightAligned = false,
				CanHide = false,
				SortColumn = FileSortColumn.ParentPath,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.Type,
				Header = AppStrings.DetailsCol_Header_Type,
				DefaultWidth = 112.0,
				Width = 112.0,
				MinWidth = 72.0,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.Type,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.Size,
				Header = AppStrings.DetailsCol_Header_Size,
				DefaultWidth = 164.0,
				Width = 164.0,
				MinWidth = 76.0,
				IsRightAligned = true,
				CanHide = true,
				SortColumn = FileSortColumn.Size,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.ModifiedTime,
				Header = AppStrings.DetailsCol_Header_ModifiedDate,
				DefaultWidth = 142.0,
				Width = 142.0,
				MinWidth = 96.0,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.ModifiedTime,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.ImageDimensions,
				Header = AppStrings.DetailsCol_Header_DimensionsRatio,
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
				Header = AppStrings.DetailsCol_Header_DurationBitrate,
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
				Header = AppStrings.DetailsCol_Header_FileVersion,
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

		recycleBinColumns = [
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
				Header = AppStrings.DetailsCol_Header_Name,
				DefaultWidth = 228.0,
				Width = 228.0,
				MinWidth = 120.0,
				IsRightAligned = false,
				CanHide = false,
				SortColumn = FileSortColumn.Name,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.ParentPath,
				Header = AppStrings.DetailsCol_Header_OriginalLocation,
				DefaultWidth = 256.0,
				Width = 256.0,
				MinWidth = 100.0,
				IsRightAligned = false,
				CanHide = false,
				SortColumn = FileSortColumn.ParentPath,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.ModifiedTime,
				Header = AppStrings.DetailsCol_Header_DeletedDate,
				DefaultWidth = 148.0,
				Width = 148.0,
				MinWidth = 96.0,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.ModifiedTime,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.Size,
				Header = AppStrings.DetailsCol_Header_Size,
				DefaultWidth = 140.0,
				Width = 140.0,
				MinWidth = 76.0,
				IsRightAligned = true,
				CanHide = true,
				SortColumn = FileSortColumn.Size,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.Type,
				Header = AppStrings.DetailsCol_Header_Type,
				DefaultWidth = 120.0,
				Width = 120.0,
				MinWidth = 72.0,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.Type,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.CreatedTime,
				Header = AppStrings.DetailsCol_Header_CreatedDate,
				DefaultWidth = 142.0,
				Width = 142.0,
				MinWidth = 96.0,
				DefaultIsVisible = false,
				IsVisible = false,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.CreatedTime,
			},
		];

		branchViewColumns = [
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.RowNumber,
				Header = "#",
				DefaultWidth = 60.0,
				Width = 60.0,
				MinWidth = 38.0,
				IsRightAligned = true,
				CanHide = true,
				SortColumn = null,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.ParentPath,
				Header = AppStrings.DetailsCol_Header_Path,
				DefaultWidth = 180.0,
				Width = 180.0,
				MinWidth = 88.0,
				IsRightAligned = false,
				CanHide = false,
				SortColumn = FileSortColumn.ParentPath,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.Name,
				Header = AppStrings.DetailsCol_Header_Name,
				DefaultWidth = 260.0,
				Width = 260.0,
				MinWidth = 140.0,
				IsRightAligned = false,
				CanHide = false,
				SortColumn = FileSortColumn.Name,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.Type,
				Header = AppStrings.DetailsCol_Header_Type,
				DefaultWidth = 112.0,
				Width = 112.0,
				MinWidth = 72.0,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.Type,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.Size,
				Header = AppStrings.DetailsCol_Header_Size,
				DefaultWidth = 152.0,
				Width = 152.0,
				MinWidth = 76.0,
				IsRightAligned = true,
				CanHide = true,
				SortColumn = FileSortColumn.Size,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.ModifiedTime,
				Header = AppStrings.DetailsCol_Header_ModifiedDate,
				DefaultWidth = 142.0,
				Width = 142.0,
				MinWidth = 96.0,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.ModifiedTime,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.CreatedTime,
				Header = AppStrings.DetailsCol_Header_CreatedDate,
				DefaultWidth = 142.0,
				Width = 142.0,
				MinWidth = 96.0,
				DefaultIsVisible = false,
				IsVisible = false,
				IsRightAligned = false,
				CanHide = true,
				SortColumn = FileSortColumn.CreatedTime,
			},
			new DetailsColumnDefinition {
				Kind = DetailsColumnKind.ImageDimensions,
				Header = AppStrings.DetailsCol_Header_DimensionsRatio,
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
				Header = AppStrings.DetailsCol_Header_DurationBitrate,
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
				Header = AppStrings.DetailsCol_Header_FileVersion,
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

	public void SetMode(bool isThisPcMode) => SetColumnMode(isThisPcMode ? DetailsColumnMode.ThisPc : DetailsColumnMode.NormalDirectory);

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

	public void EnsureRowNumberWidthForCount(int entryCount, double listFontSize = 14.0) {
		double baseWidth = entryCount >= 1_000_000 ? 68.0
			: entryCount >= 100_000 ? 60.0
			: entryCount >= 10_000 ? 52.0
			: 46.0;
		double scale = Math.Max(1.0, listFontSize / 14.0);
		double minNeeded = Math.Ceiling(baseWidth * scale);
		foreach (DetailsColumnDefinition col in ActiveAllColumns) {
			if (col.Kind == DetailsColumnKind.RowNumber) {
				if (col.IsVisible && col.Width < minNeeded) {
					SetColumnWidth(DetailsColumnKind.RowNumber, minNeeded);
				}
				return;
			}
		}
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
		foreach (DetailsColumnDefinition col in branchViewColumns) {
			if (col.Kind == DetailsColumnKind.FileHash && !string.Equals(col.Header, nextHeader, StringComparison.Ordinal)) {
				col.Header = nextHeader;
				changed = true;
			}
		}
		if (changed) {
			LayoutChanged?.Invoke();
		}
	}

	public void SyncPluginColumnHeader(string headerTitle) {
		string nextHeader = string.IsNullOrWhiteSpace(headerTitle) ? AppStrings.Plugin_Cap_ExtColumn : headerTitle.Trim();
		bool changed = false;
		foreach (DetailsColumnDefinition col in directoryColumns) {
			if (col.Kind == DetailsColumnKind.PluginInfo && !string.Equals(col.Header, nextHeader, StringComparison.Ordinal)) {
				col.Header = nextHeader;
				changed = true;
			}
		}
		if (changed) {
			LayoutChanged?.Invoke();
		}
	}

	public static string FormatHashColumnHeader(FileHashAlgorithm algorithm) => algorithm == FileHashAlgorithm.Sha256 ? AppStrings.DetailsCol_Header_Sha256Hash : AppStrings.DetailsCol_Header_Xxh3Hash;

	public void ResetCurrentColumnWidths() {
		ResetColumnsToFactory(Mode);
		RebuildVisible();
		LayoutChanged?.Invoke();
	}

	public bool MoveVisibleColumn(DetailsColumnKind sourceKind, int targetVisibleInsertIndex) {
		if (visibleColumns.Count <= 1) {
			return false;
		}

		int fromVisIdx = -1;
		for (int i = 0; i < visibleColumns.Count; i++) {
			if (visibleColumns[i].Kind == sourceKind) {
				fromVisIdx = i;
				break;
			}
		}

		if (fromVisIdx < 0) {
			return false;
		}

		int clampedInsert = Math.Clamp(targetVisibleInsertIndex, 0, visibleColumns.Count);
		if (clampedInsert == fromVisIdx || clampedInsert == fromVisIdx + 1) {
			return false;
		}

		List<DetailsColumnDefinition> activeList = GetMutableList(Mode);
		DetailsColumnDefinition movingCol = visibleColumns[fromVisIdx];
		int oldFullIndex = activeList.IndexOf(movingCol);
		if (oldFullIndex < 0) {
			return false;
		}

		activeList.RemoveAt(oldFullIndex);
		if (clampedInsert >= visibleColumns.Count) {
			DetailsColumnDefinition lastVis = visibleColumns[^1];
			int anchorIdx = activeList.IndexOf(lastVis);
			activeList.Insert(anchorIdx + 1, movingCol);
		} else {
			DetailsColumnDefinition beforeVis = visibleColumns[clampedInsert];
			int anchorIdx = activeList.IndexOf(beforeVis);
			activeList.Insert(Math.Max(0, anchorIdx), movingCol);
		}

		RebuildVisible();
		LayoutChanged?.Invoke();
		return true;
	}

	private List<DetailsColumnDefinition> GetMutableList(DetailsColumnMode mode) => mode switch {
		DetailsColumnMode.ThisPc => thisPcColumns,
		DetailsColumnMode.SearchResults => searchResultColumns,
		DetailsColumnMode.RecycleBin => recycleBinColumns,
		DetailsColumnMode.BranchView => branchViewColumns,
		_ => directoryColumns,
	};

	private static readonly DetailsColumnKind[] FactoryDirectoryOrder = [
		DetailsColumnKind.RowNumber,
		DetailsColumnKind.Name,
		DetailsColumnKind.Type,
		DetailsColumnKind.Size,
		DetailsColumnKind.ModifiedTime,
		DetailsColumnKind.CreatedTime,
		DetailsColumnKind.ImageDimensions,
		DetailsColumnKind.MediaInfo,
		DetailsColumnKind.FileVersion,
		DetailsColumnKind.FileHash,
		DetailsColumnKind.PluginInfo,
	];

	private static readonly DetailsColumnKind[] FactoryThisPcOrder = [
		DetailsColumnKind.RowNumber,
		DetailsColumnKind.Name,
		DetailsColumnKind.Type,
		DetailsColumnKind.Size,
		DetailsColumnKind.DriveFreeSpace,
		DetailsColumnKind.DriveUsageBar,
	];

	private static readonly DetailsColumnKind[] FactorySearchOrder = [
		DetailsColumnKind.RowNumber,
		DetailsColumnKind.Name,
		DetailsColumnKind.ParentPath,
		DetailsColumnKind.Type,
		DetailsColumnKind.Size,
		DetailsColumnKind.ModifiedTime,
		DetailsColumnKind.ImageDimensions,
		DetailsColumnKind.MediaInfo,
		DetailsColumnKind.FileVersion,
		DetailsColumnKind.FileHash,
	];

	private static readonly DetailsColumnKind[] FactoryRecycleBinOrder = [
		DetailsColumnKind.RowNumber,
		DetailsColumnKind.Name,
		DetailsColumnKind.ParentPath,
		DetailsColumnKind.ModifiedTime,
		DetailsColumnKind.Size,
		DetailsColumnKind.Type,
		DetailsColumnKind.CreatedTime,
	];

	private static readonly DetailsColumnKind[] FactoryBranchOrder = [
		DetailsColumnKind.RowNumber,
		DetailsColumnKind.ParentPath,
		DetailsColumnKind.Name,
		DetailsColumnKind.Type,
		DetailsColumnKind.Size,
		DetailsColumnKind.ModifiedTime,
		DetailsColumnKind.CreatedTime,
		DetailsColumnKind.ImageDimensions,
		DetailsColumnKind.MediaInfo,
		DetailsColumnKind.FileVersion,
		DetailsColumnKind.FileHash,
	];

	private void ResetColumnsToFactory(DetailsColumnMode targetMode) {
		List<DetailsColumnDefinition> list = GetMutableList(targetMode);
		DetailsColumnKind[] order = targetMode switch {
			DetailsColumnMode.ThisPc => FactoryThisPcOrder,
			DetailsColumnMode.SearchResults => FactorySearchOrder,
			DetailsColumnMode.RecycleBin => FactoryRecycleBinOrder,
			DetailsColumnMode.BranchView => FactoryBranchOrder,
			_ => FactoryDirectoryOrder,
		};

		Dictionary<DetailsColumnKind, DetailsColumnDefinition> byKind = new(list.Count);
		foreach (DetailsColumnDefinition col in list) {
			col.Width = col.DefaultWidth;
			col.IsVisible = col.DefaultIsVisible;
			byKind[col.Kind] = col;
		}

		list.Clear();
		foreach (DetailsColumnKind kind in order) {
			if (byKind.Remove(kind, out DetailsColumnDefinition? found)) {
				list.Add(found);
			}
		}
		foreach (DetailsColumnDefinition leftover in byKind.Values) {
			list.Add(leftover);
		}
	}

	public List<ColumnStateSnapshot> ExportActiveModeSnapshots() {
		IReadOnlyList<DetailsColumnDefinition> cols = ActiveAllColumns;
		List<ColumnStateSnapshot> snap = new(cols.Count);
		foreach (DetailsColumnDefinition col in cols) {
			snap.Add(new ColumnStateSnapshot(col.Kind, col.Width, col.IsVisible));
		}
		return snap;
	}

	public static List<ColumnStateSnapshot> CreateFactoryDirectorySnapshots() {
		DetailsColumnLayout temp = new();
		return temp.ExportSnapshots().DirectoryCols;
	}

	public static List<ColumnStateSnapshot> CreateFactoryThisPcSnapshots() {
		DetailsColumnLayout temp = new();
		return temp.ExportSnapshots().ThisPcCols;
	}

	public static List<ColumnStateSnapshot> CreateFactoryBranchSnapshots() {
		DetailsColumnLayout temp = new();
		return temp.ExportBranchSnapshots();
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

	public List<ColumnStateSnapshot> ExportBranchSnapshots() {
		List<ColumnStateSnapshot> branchSnap = new(branchViewColumns.Count);
		foreach (DetailsColumnDefinition col in branchViewColumns) {
			branchSnap.Add(new ColumnStateSnapshot(col.Kind, col.Width, col.IsVisible));
		}
		return branchSnap;
	}

	public void ApplySnapshots(
		IReadOnlyList<ColumnStateSnapshot>? dirSnap,
		IReadOnlyList<ColumnStateSnapshot>? pcSnap,
		IReadOnlyList<ColumnStateSnapshot>? searchSnap = null,
		IReadOnlyList<ColumnStateSnapshot>? branchSnap = null
	) {
		ApplyToList(directoryColumns, dirSnap, migrateLegacyNarrowSizeColumn: true);
		ApplyToList(thisPcColumns, pcSnap, migrateLegacyNarrowSizeColumn: false);
		ApplyToList(searchResultColumns, searchSnap, migrateLegacyNarrowSizeColumn: true);
		ApplyToList(branchViewColumns, branchSnap, migrateLegacyNarrowSizeColumn: true);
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

		Dictionary<DetailsColumnKind, DetailsColumnDefinition> remaining = new(target.Count);
		foreach (DetailsColumnDefinition col in target) {
			remaining[col.Kind] = col;
		}

		List<DetailsColumnDefinition> reordered = new(target.Count);
		foreach (ColumnStateSnapshot snap in snapshots) {
			if (!remaining.Remove(snap.Kind, out DetailsColumnDefinition? col)) {
				continue;
			}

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
			reordered.Add(col);
		}

		// 旧版快照未涵盖的新增扩展列按原相对顺序追加在末尾
		if (remaining.Count > 0) {
			foreach (DetailsColumnDefinition orig in target) {
				if (remaining.ContainsKey(orig.Kind)) {
					reordered.Add(orig);
				}
			}
		}

		target.Clear();
		target.AddRange(reordered);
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
