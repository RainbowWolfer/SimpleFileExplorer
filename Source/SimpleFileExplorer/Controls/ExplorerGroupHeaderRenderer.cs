using RW.Icons;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.ViewModels;
using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SimpleFileExplorer.Controls;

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
				Text = $"选中此组全部项目 ({captured.Count:N0})",
				FontSize = 12.0,
			},
			Icon = new IconView { Icon = IconNameEnum.Checkmark_Regular, FontSize = 16.0 },
			IsEnabled = selectionModel is not null && captured.Count > 0,
		};
		selectGroupItem.Click += (_, _) => selectionModel?.SelectContiguousGroup(captured.StartIndex, captured.Count, appendOrToggle: false);
		_ = menu.Items.Add(selectGroupItem);

		MenuItem toggleSelfItem = new() {
			Header = new TextBlock {
				Text = captured.IsCollapsed ? "展开此分组" : "折叠此分组",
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
			Header = new TextBlock { Text = "展开所有分组", FontSize = 12.0 },
		};
		expandAllItem.Click += (_, _) => setAllCollapsedCallback?.Invoke(false);
		_ = menu.Items.Add(expandAllItem);

		MenuItem collapseAllItem = new() {
			Header = new TextBlock { Text = "折叠所有分组", FontSize = 12.0 },
		};
		collapseAllItem.Click += (_, _) => setAllCollapsedCallback?.Invoke(true);
		_ = menu.Items.Add(collapseAllItem);

		menu.IsOpen = true;
	}
}
