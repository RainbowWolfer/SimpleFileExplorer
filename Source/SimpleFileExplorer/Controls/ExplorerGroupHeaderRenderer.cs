using RW.Icons;
using SimpleFileExplorer.Strings;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.ViewModels;
using System;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SimpleFileExplorer.Controls;

public readonly record struct GroupHeaderContextMenuRequest(
	UIElement PlacementTarget,
	FileEntryGroupSection Section,
	FileSelectionModel? SelectionModel,
	FileEntry[]? Entries,
	Point ScreenPixelPoint,
	bool PreferNativeShellMenu
);

internal readonly record struct GroupHeaderSummaryMetrics(
	int FileCount,
	int DirectoryCount,
	int DriveCount,
	long TotalBytes
);

/// <summary>
/// 详细信息表格、缩略图网格与“此电脑”视图共享的虚拟化分组标题头绘制与交互辅助器。
/// 遵循正偶数字号阶梯（14px 组名 + 12px 计数）与 32px 触屏友好折叠箭头热区。
/// </summary>
internal static class ExplorerGroupHeaderRenderer {
	public const double GroupHeaderHeight = 32.0;
	public const double ChevronHitZoneWidth = 32.0;
	public const double DepthIndentStep = 14.0;
	public const int MaxVisualDepth = 6;

	public static bool IsChevronHit(double localXInHeader, int depth = 0) {
		double indent = Math.Min(Math.Max(0, depth), MaxVisualDepth) * DepthIndentStep;
		return localXInHeader >= indent && localXInHeader <= indent + ChevronHitZoneWidth;
	}

	public static string? ResolveGroupDirectoryPath(in FileEntryGroupSection section, FileEntry[]? entries) {
		if (!string.IsNullOrWhiteSpace(section.DirectoryPath)) {
			return section.DirectoryPath;
		}
		if (!section.Key.StartsWith("dir:", StringComparison.OrdinalIgnoreCase)
			|| entries is null
			|| section.Count <= 0
			|| (uint)section.StartIndex >= (uint)entries.Length) {
			return null;
		}
		string fullPath = entries[section.StartIndex].FullPath;
		if (Framework.Services.RecycleBinService.Instance.TryGetMetadata(fullPath, out Framework.Services.RecycleBinEntryMetadata rbMeta)) {
			return string.IsNullOrWhiteSpace(rbMeta.OriginalDirectory) ? null : rbMeta.OriginalDirectory;
		}
		return FileGroupingEngine.ResolveExactParentDirectoryPath(fullPath);
	}

	public static bool TryResolveNavigableGroupLocation(
		string? directoryPath,
		out ExplorerLocation location,
		out bool isLocalExistingDirectory,
		out bool isArchiveLocation
	) {
		location = default;
		isLocalExistingDirectory = false;
		isArchiveLocation = false;
		if (string.IsNullOrWhiteSpace(directoryPath)) {
			return false;
		}

		if (ExplorerLocation.TryParseArchiveVirtualPath(directoryPath, out string archFile, out string archInner)) {
			if (!File.Exists(archFile)) {
				return false;
			}
			location = ExplorerLocation.CreateArchive(archFile, archInner);
			isArchiveLocation = true;
			return true;
		}

		if (Directory.Exists(directoryPath)) {
			location = ExplorerLocation.FromLocalPath(directoryPath);
			isLocalExistingDirectory = true;
			return true;
		}

		return false;
	}

	public static GroupHeaderSummaryMetrics ComputeGroupMetrics(in FileEntryGroupSection section, FileEntry[]? entries) {
		if (entries is null || section.Count <= 0 || section.StartIndex < 0) {
			return default;
		}

		int start = section.StartIndex;
		int end = Math.Min(entries.Length, start + section.Count);
		int files = 0;
		int dirs = 0;
		int drives = 0;
		long totalBytes = 0;

		for (int i = start; i < end; i++) {
			ref readonly FileEntry item = ref entries[i];
			switch (item.Kind) {
				case FileEntryKind.File:
					files++;
					if (item.SizeBytes > 0) {
						totalBytes += item.SizeBytes;
					}
					break;
				case FileEntryKind.Directory:
					dirs++;
					break;
				case FileEntryKind.Drive:
					drives++;
					if (item.IsDriveOnline && item.SizeBytes > 0) {
						totalBytes += item.SizeBytes;
					}
					break;
			}
		}

		return new GroupHeaderSummaryMetrics(files, dirs, drives, totalBytes);
	}

	public static string BuildGroupHeaderTooltipText(in FileEntryGroupSection section, FileEntry[]? entries) {
		string? dirPath = ResolveGroupDirectoryPath(in section, entries);
		GroupHeaderSummaryMetrics m = ComputeGroupMetrics(in section, entries);

		string headline;
		if (!string.IsNullOrWhiteSpace(dirPath)) {
			headline = ExplorerLocation.TryParseArchiveVirtualPath(dirPath, out string archFile, out string archInner)
				? (string.IsNullOrEmpty(archInner) ? archFile : $"{archFile} › {archInner.Replace('/', '\\')}")
				: dirPath;
		} else {
			headline = section.Title;
		}

		string summaryLine;
		if (m.DriveCount > 0) {
			summaryLine = m.TotalBytes > 0
				? LocalizationManager.FormatText(AppStrings.GroupHeader_DrivesWithTotalFormat, m.DriveCount.ToString("N0"), FileFormatHelper.FormatSize(m.TotalBytes))
				: LocalizationManager.FormatText(AppStrings.GroupHeader_DrivesFormat, m.DriveCount.ToString("N0"));
		} else if (m.DirectoryCount > 0 && m.FileCount > 0) {
			string sizePart = m.TotalBytes > 0 ? LocalizationManager.FormatText(AppStrings.GroupHeader_SizeSuffixFormat, FileFormatHelper.FormatSize(m.TotalBytes)) : string.Empty;
			summaryLine = LocalizationManager.FormatText(AppStrings.GroupHeader_MixedSummaryFormat, section.Count.ToString("N0"), m.DirectoryCount.ToString("N0"), m.FileCount.ToString("N0"), sizePart);
		} else if (m.DirectoryCount > 0) {
			summaryLine = LocalizationManager.FormatText(AppStrings.GroupHeader_FoldersOnlyFormat, m.DirectoryCount.ToString("N0"));
		} else if (m.FileCount > 0) {
			string sizePart = m.TotalBytes > 0 ? LocalizationManager.FormatText(AppStrings.GroupHeader_SizeSuffixFormat, FileFormatHelper.FormatSize(m.TotalBytes)) : string.Empty;
			summaryLine = LocalizationManager.FormatText(AppStrings.GroupHeader_FilesOnlyFormat, m.FileCount.ToString("N0"), sizePart);
		} else {
			summaryLine = LocalizationManager.FormatText(AppStrings.GroupHeader_ItemsOnlyFormat, section.Count.ToString("N0"));
		}

		return $"{headline}\n{summaryLine}";
	}

	public static void DrawGroupHeader(
		DrawingContext dc,
		Rect headerRect,
		in FileEntryGroupSection section,
		bool isHovered,
		Typeface semiBoldTypeface,
		Typeface regularTypeface,
		Brush hoverBackground,
		Brush titleForeground,
		Brush countForeground,
		Brush chevronBrush,
		Pen trailingLinePen,
		double pixelsPerDip
	) {
		if (headerRect.Width <= 12.0 || headerRect.Height <= 4.0) {
			return;
		}

		if (isHovered) {
			Rect hoverRect = new(
				headerRect.X + 2.0,
				headerRect.Y + 2.0,
				Math.Max(8.0, headerRect.Width - 4.0),
				Math.Max(4.0, headerRect.Height - 4.0)
			);
			dc.DrawRoundedRectangle(hoverBackground, null, hoverRect, 4.0, 4.0);
		}

		int clampedDepth = Math.Min(Math.Max(0, section.Depth), MaxVisualDepth);
		double indent = clampedDepth * DepthIndentStep;
		if (clampedDepth > 0) {
			for (int d = 0; d < clampedDepth; d++) {
				double gx = Math.Floor(headerRect.X + 12.0 + (d * DepthIndentStep)) + 0.5;
				dc.DrawLine(trailingLinePen, new Point(gx, headerRect.Y + 4.0), new Point(gx, headerRect.Bottom - 4.0));
			}
		}

		const double chevronGlyphSize = 14.0;
		double chevronX = headerRect.X + indent + 9.0;
		double chevronY = headerRect.Y + ((headerRect.Height - chevronGlyphSize) * 0.5);
		IconNameEnum chevronIcon = section.IsCollapsed
			? IconNameEnum.ChevronRight_Regular
			: IconNameEnum.ChevronDown_Regular;
		IconLibrary.Draw(
			dc,
			chevronIcon,
			chevronBrush,
			new Rect(chevronX, chevronY, chevronGlyphSize, chevronGlyphSize)
		);

		double titleLeft = headerRect.X + indent + ChevronHitZoneWidth;
		double maxTitleW = Math.Max(24.0, headerRect.Width - indent - ChevronHitZoneWidth - 64.0);

		FormattedText titleFt = new(
			section.Title,
			CultureInfo.CurrentUICulture,
			FlowDirection.LeftToRight,
			semiBoldTypeface,
			14.0,
			titleForeground,
			pixelsPerDip
		) {
			MaxTextWidth = maxTitleW,
			MaxLineCount = 1,
			Trimming = TextTrimming.CharacterEllipsis,
		};

		double titleY = headerRect.Y + ((headerRect.Height - titleFt.Height) * 0.5);
		dc.DrawText(titleFt, new Point(titleLeft, titleY));

		string countLabel = $"({section.Count.ToString("N0", CultureInfo.InvariantCulture)})";
		FormattedText countFt = new(
			countLabel,
			CultureInfo.InvariantCulture,
			FlowDirection.LeftToRight,
			regularTypeface,
			12.0,
			countForeground,
			pixelsPerDip
		);

		double countX = titleLeft + Math.Min(maxTitleW, titleFt.WidthIncludingTrailingWhitespace) + 6.0;
		double countY = headerRect.Y + ((headerRect.Height - countFt.Height) * 0.5) + 0.5;
		if (countX + countFt.WidthIncludingTrailingWhitespace <= headerRect.Right - 8.0) {
			dc.DrawText(countFt, new Point(countX, countY));
		}

		double lineStartX = countX + countFt.WidthIncludingTrailingWhitespace + 10.0;
		double lineEndX = headerRect.Right - 8.0;
		if (lineEndX - lineStartX >= 16.0) {
			double lineY = Math.Floor(headerRect.Y + (headerRect.Height * 0.5)) + 0.5;
			dc.DrawLine(trailingLinePen, new Point(lineStartX, lineY), new Point(lineEndX, lineY));
		}
	}

	public static void OpenGroupHeaderContextMenu(
		UIElement placementTarget,
		in FileEntryGroupSection section,
		FileSelectionModel? selectionModel,
		Action<string>? toggleGroupCallback,
		Action<bool>? setAllCollapsedCallback
	) {
		ContextMenu menu = new() {
			PlacementTarget = placementTarget,
		};

		FileEntryGroupSection captured = section;

		MenuItem selectGroupItem = new() {
			Header = new TextBlock {
				Text = LocalizationManager.FormatText(AppStrings.GroupHeader_SelectAllInGroupFormat, captured.Count.ToString("N0")),
				FontSize = 12.0,
			},
			Icon = new IconView { Icon = IconNameEnum.Checkmark_Regular, FontSize = 16.0 },
			IsEnabled = selectionModel is not null && captured.Count > 0,
		};
		selectGroupItem.Click += (_, _) => selectionModel?.SelectContiguousGroup(captured.StartIndex, captured.Count, appendOrToggle: false);
		_ = menu.Items.Add(selectGroupItem);

		MenuItem toggleSelfItem = new() {
			Header = new TextBlock {
				Text = captured.IsCollapsed ? AppStrings.GroupHeader_ExpandGroup : AppStrings.GroupHeader_CollapseGroup,
				FontSize = 12.0,
			},
			Icon = new IconView {
				Icon = captured.IsCollapsed ? IconNameEnum.ChevronDown_Regular : IconNameEnum.ChevronRight_Regular,
				FontSize = 16.0,
			},
		};
		toggleSelfItem.Click += (_, _) => toggleGroupCallback?.Invoke(captured.Key);
		_ = menu.Items.Add(toggleSelfItem);

		_ = menu.Items.Add(new Separator());

		MenuItem expandAllItem = new() {
			Header = new TextBlock { Text = AppStrings.GroupHeader_ExpandAllGroups, FontSize = 12.0 },
		};
		expandAllItem.Click += (_, _) => setAllCollapsedCallback?.Invoke(false);
		_ = menu.Items.Add(expandAllItem);

		MenuItem collapseAllItem = new() {
			Header = new TextBlock { Text = AppStrings.GroupHeader_CollapseAllGroups, FontSize = 12.0 },
		};
		collapseAllItem.Click += (_, _) => setAllCollapsedCallback?.Invoke(true);
		_ = menu.Items.Add(collapseAllItem);

		menu.IsOpen = true;
	}
}
