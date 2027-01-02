using SimpleFileExplorer.Controls;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class WaterfallViewAndMediaTests {
	[Fact]
	public void HorizontalJustified_AlignsFullRowsFlushAndKeepsOrphanTailNatural() {
		double[] ratios = [1.75, 1.50, 0.70, 0.75, 0.75, 1.33, 1.00];
		WaterfallLayoutParameters p = new(
			ViewportWidth: 920.0,
			OuterPadding: 10.0,
			Gap: 8.0,
			BaseSize: 200.0,
			Orientation: WaterfallOrientation.Horizontal,
			FooterHeight: 0.0
		);

		WaterfallLayoutSnapshot snap = WaterfallLayoutEngine.Build(ratios.Length, ratios, null, in p);
		Assert.Equal(ratios.Length, snap.Tiles.Length);
		Assert.True(snap.TotalExtentHeight > 200.0);

		// 验证第 0 行所有卡片等高、首卡贴左边、尾卡严丝合缝贴右边界 (920 - 10 = 910)
		int firstRowLane = snap.Tiles[0].LaneIndex;
		List<WaterfallTileLayout> row0 = [];
		foreach (WaterfallTileLayout t in snap.Tiles) {
			if (t.LaneIndex == firstRowLane) {
				row0.Add(t);
			}
		}

		Assert.True(row0.Count >= 2);
		Assert.Equal(10.0, row0[0].Bounds.Left, precision: 2);
		Assert.Equal(910.0, row0[^1].Bounds.Right, precision: 2);
		for (int i = 1; i < row0.Count; i++) {
			Assert.Equal(row0[0].Bounds.Top, row0[i].Bounds.Top, precision: 2);
			Assert.Equal(row0[0].Bounds.Height, row0[i].Bounds.Height, precision: 2);
		}

		// 验证单张孤图尾行不会被硬拉到 900px 宽
		double[] singleItem = [1.0];
		WaterfallLayoutSnapshot singleSnap = WaterfallLayoutEngine.Build(1, singleItem, null, in p);
		Assert.Equal(200.0, singleSnap.Tiles[0].Bounds.Width, precision: 2);
		Assert.Equal(200.0, singleSnap.Tiles[0].Bounds.Height, precision: 2);
	}

	[Fact]
	public void HorizontalJustified_AlwaysBottomFooter_KeepsImageAndCardHeightAligned() {
		double[] ratios = [1.6, 0.8, 1.4, 1.2];
		WaterfallLayoutParameters p = new(
			ViewportWidth: 820.0,
			OuterPadding: 10.0,
			Gap: 8.0,
			BaseSize: 180.0,
			Orientation: WaterfallOrientation.Horizontal,
			FooterHeight: 26.0
		);

		WaterfallLayoutSnapshot snap = WaterfallLayoutEngine.Build(ratios.Length, ratios, null, in p);
		for (int i = 0; i < snap.Tiles.Length; i++) {
			WaterfallTileLayout t = snap.Tiles[i];
			Assert.Equal(26.0, t.Bounds.Height - t.ImageBounds.Height, precision: 2);
			Assert.Equal(t.Bounds.Width, t.ImageBounds.Width, precision: 2);
		}
	}

	[Fact]
	public void VerticalMasonry_UsesSkylineShortestColumnAndStretchesColumnsFullWidth() {
		double[] ratios = [1.8, 0.55, 1.0, 0.7, 1.5, 0.6, 1.2, 0.8];
		WaterfallLayoutParameters p = new(
			ViewportWidth: 844.0,
			OuterPadding: 10.0,
			Gap: 8.0,
			BaseSize: 200.0,
			Orientation: WaterfallOrientation.Vertical,
			FooterHeight: 0.0
		);

		WaterfallLayoutSnapshot snap = WaterfallLayoutEngine.Build(ratios.Length, ratios, null, in p);
		Assert.Equal(4, snap.ColumnCount);

		// 验证最右列严丝合缝贴右边界，且第 5 张卡片落入当时最短列（横图所在列 0）
		double rightmostEdge = 0.0;
		for (int i = 0; i < snap.Tiles.Length; i++) {
			rightmostEdge = Math.Max(rightmostEdge, snap.Tiles[i].Bounds.Right);
		}
		Assert.Equal(834.0, rightmostEdge, precision: 1);
		Assert.Equal(0, snap.Tiles[4].LaneIndex);
		Assert.True(snap.Tiles[1].Bounds.Height > snap.Tiles[0].Bounds.Height);
	}

	[Fact]
	public void GroupingAndCollapsedSections_ExcludeHiddenTilesFromHitTestAndNavigation() {
		double[] ratios = [1.5, 1.0, 0.75, 1.4, 0.8, 1.2];
		FileEntryGroupSection[] groups = [
			new("g1", "今天", StartIndex: 0, Count: 2, IsCollapsed: false),
			new("g2", "昨天", StartIndex: 2, Count: 2, IsCollapsed: true),
			new("g3", "更早", StartIndex: 4, Count: 2, IsCollapsed: false),
		];
		WaterfallLayoutParameters p = new(
			ViewportWidth: 800.0,
			OuterPadding: 10.0,
			Gap: 8.0,
			BaseSize: 180.0,
			Orientation: WaterfallOrientation.Vertical,
			FooterHeight: 0.0
		);

		WaterfallLayoutSnapshot snap = WaterfallLayoutEngine.Build(ratios.Length, ratios, groups, in p);
		Assert.True(snap.HasGroups);
		Assert.Equal(3, snap.GroupMetrics.Length);
		Assert.True(snap.Tiles[0].IsVisible);
		Assert.True(snap.Tiles[1].IsVisible);
		Assert.False(snap.Tiles[2].IsVisible);
		Assert.False(snap.Tiles[3].IsVisible);
		Assert.True(snap.Tiles[4].IsVisible);
		Assert.True(snap.Tiles[5].IsVisible);

		// 命中折叠分组标题头应返回组 1，且 2D 框选不应选中折叠组内卡片
		double g2HeaderMidY = (snap.GroupMetrics[1].HeaderTop + snap.GroupMetrics[1].HeaderBottom) * 0.5;
		Assert.Equal(1, snap.HitTestGroupHeader(g2HeaderMidY));

		bool[] hitMask = new bool[ratios.Length];
		snap.CollectIntersectingTiles(new Rect(0.0, 0.0, 800.0, snap.TotalExtentHeight), hitMask);
		Assert.True(hitMask[0]);
		Assert.True(hitMask[1]);
		Assert.False(hitMask[2]);
		Assert.False(hitMask[3]);
		Assert.True(hitMask[4]);
		Assert.True(hitMask[5]);

		// 纵向向下跨组导航应自动跳过折叠组 g2 直接落到 g3
		double anchorX = snap.Tiles[0].CenterX;
		int downTarget = snap.FindNavigationTarget(0, WaterfallNavDirection.Down, 600.0, ref anchorX);
		Assert.True(downTarget is 4 or 5);
	}

	[Fact]
	public void SpatialIndexAndNavigation_HandlesExtremeAspectRatiosAndNarrowViewport() {
		double[] extremeRatios = [0.001, 1000.0, double.NaN, double.PositiveInfinity, -5.0, 1.0, 0.5, 2.0];
		WaterfallLayoutParameters p = new(
			ViewportWidth: 110.0,
			OuterPadding: 8.0,
			Gap: 6.0,
			BaseSize: 200.0,
			Orientation: WaterfallOrientation.Horizontal,
			FooterHeight: 26.0
		);

		WaterfallLayoutSnapshot snap = WaterfallLayoutEngine.Build(extremeRatios.Length, extremeRatios, null, in p);
		Assert.Equal(extremeRatios.Length, snap.Tiles.Length);
		for (int i = 0; i < snap.Tiles.Length; i++) {
			WaterfallTileLayout tile = snap.Tiles[i];
			Assert.True(double.IsFinite(tile.Bounds.Width) && tile.Bounds.Width > 0.0);
			Assert.True(double.IsFinite(tile.Bounds.Height) && tile.Bounds.Height > 0.0);
			Assert.Equal(i, snap.HitTestTile(new Point(tile.CenterX, tile.CenterY)));
		}

		List<int> visible = [];
		HashSet<int> scratch = [];
		snap.CollectVisibleTiles(0.0, 300.0, visible, scratch);
		Assert.NotEmpty(visible);
		Assert.Equal(0, snap.FindTopVisibleAnchorIndex(0.0));

		double anchor = double.NaN;
		int right = snap.FindNavigationTarget(0, WaterfallNavDirection.Right, 400.0, ref anchor);
		Assert.Equal(1, right);
		int end = snap.FindNavigationTarget(right, WaterfallNavDirection.End, 400.0, ref anchor);
		Assert.Equal(extremeRatios.Length - 1, end);
		int home = snap.FindNavigationTarget(end, WaterfallNavDirection.Home, 400.0, ref anchor);
		Assert.Equal(0, home);
	}

	[Fact]
	public void FolderViewRule_AndShortcuts_SupportWaterfallViewAndRejectThisPcWaterfall() {
		AppSettingsModel settings = AppSettingsModel.CreateWithDefaults();
		settings.DefaultThisPcView.ViewMode = ExplorerViewMode.Waterfall;
		settings.DefaultThisPcView.NormalizeInPlace(isThisPc: true);
		Assert.Equal(ExplorerViewMode.ThisPcContentBars, settings.DefaultThisPcView.ViewMode);

		ExplorerLocation photosLoc = ExplorerLocation.FromLocalPath(@"F:\Collection\Photos");
		CurrentFolderViewSnapshot wfSnap = new(
			ViewMode: ExplorerViewMode.Waterfall,
			ListFontSize: 14,
			ThumbnailCardSize: 208,
			SortOptions: FileSortOptions.Default,
			GroupOptions: FileGroupOptions.CreateDefaultFor(FileGroupBy.ModifiedTime),
			Columns: [],
			VisualFilter: "",
			ThumbnailCardHeight: 150,
			WaterfallBaseSize: 260
		);

		FolderViewRuleModel saved = FolderViewProfileService.Instance.SaveOrUpdateRuleForLocation(
			photosLoc,
			in wfSnap,
			includeSubfolders: true,
			autoSaveChanges: true,
			settingsOverride: settings
		);

		Assert.Equal(ExplorerViewMode.Waterfall, saved.ViewMode);
		Assert.Equal(260, saved.WaterfallBaseSize);
		Assert.Contains(SimpleFileExplorer.Strings.AppStrings.ViewProfile_WaterfallHorizontal, saved.GetAppliedSummary(), StringComparison.Ordinal);

		ResolvedFolderViewProfile resolved = FolderViewProfileService.Instance.ResolveProfile(
			ExplorerLocation.FromLocalPath(@"F:\Collection\Photos\2026"),
			settings
		);
		Assert.Equal(ExplorerViewMode.Waterfall, resolved.ViewMode);
		Assert.Equal(260, resolved.WaterfallBaseSize);

		// 快捷键定义校验
		ShortcutActionDefinition? wfDef = KeyboardShortcutService.GetDefinition(ShortcutActionIds.ViewWaterfall);
		Assert.NotNull(wfDef);
		Assert.Equal("Ctrl+Shift+3", wfDef.DefaultPrimary);
		Assert.NotNull(KeyboardShortcutService.GetDefinition(ShortcutActionIds.ViewWaterfallToggleOrientation));

		// 动图与视频扩展名识别校验
		Assert.True(WaterfallMediaPreviewController.IsAnimatedImageExtension(".gif"));
		Assert.True(WaterfallMediaPreviewController.IsAnimatedImageExtension(".WEBP"));
		Assert.False(WaterfallMediaPreviewController.IsAnimatedImageExtension(".png"));
		Assert.True(WaterfallMediaPreviewController.IsVideoExtension(".mp4"));
		Assert.True(WaterfallMediaPreviewController.IsVideoExtension(".webm"));
		Assert.False(WaterfallMediaPreviewController.IsVideoExtension(".txt"));
	}

	[Theory]
	[InlineData(WaterfallOrientation.Horizontal)]
	[InlineData(WaterfallOrientation.Vertical)]
	public void ScrollAnchor_WithBranchViewGroups_RoundTripsNormalAndMaximizedWithZeroDrift(WaterfallOrientation orientation) {
		const int totalItems = 2880;
		const int groupCount = 120;
		const int itemsPerGroup = totalItems / groupCount;
		const double normalWidth = 880.0;
		const double maximizedWidth = 2180.0;
		const double normalViewportHeight = 640.0;
		const double maximizedViewportHeight = 1140.0;

		double[] ratios = new double[totalItems];
		for (int i = 0; i < totalItems; i++) {
			ratios[i] = (i % 7) switch {
				0 => 1.78,
				1 => 0.72,
				2 => 1.00,
				3 => 1.45,
				4 => 0.56,
				5 => 2.20,
				_ => 1.33,
			};
		}

		FileEntryGroupSection[] groups = new FileEntryGroupSection[groupCount];
		for (int g = 0; g < groupCount; g++) {
			bool collapsed = (g % 9) == 4;
			groups[g] = new FileEntryGroupSection(
				Key: $"dir:group_{g:D3}",
				Title: $"3D Models › Characters › Group_{g:D3}",
				StartIndex: g * itemsPerGroup,
				Count: itemsPerGroup,
				IsCollapsed: collapsed,
				Depth: 2,
				DirectoryPath: $@"F:\Collection\3D Models\Characters\Group_{g:D3}"
			);
		}

		WaterfallLayoutParameters normalParams = new(normalWidth, 10.0, 8.0, 200.0, orientation, FooterHeight: 0.0);
		WaterfallLayoutParameters maxParams = new(maximizedWidth, 10.0, 8.0, 200.0, orientation, FooterHeight: 0.0);
		WaterfallLayoutParameters midParams = new(1420.0, 10.0, 8.0, 200.0, orientation, FooterHeight: 0.0);
		WaterfallLayoutParameters narrowParams = new(620.0, 10.0, 8.0, 200.0, orientation, FooterHeight: 0.0);

		WaterfallLayoutSnapshot normalSnap = WaterfallLayoutEngine.Build(totalItems, ratios, groups, in normalParams);
		WaterfallLayoutSnapshot maxSnap = WaterfallLayoutEngine.Build(totalItems, ratios, groups, in maxParams);
		WaterfallLayoutSnapshot midSnap = WaterfallLayoutEngine.Build(totalItems, ratios, groups, in midParams);
		WaterfallLayoutSnapshot narrowSnap = WaterfallLayoutEngine.Build(totalItems, ratios, groups, in narrowParams);

		Assert.True(normalSnap.TotalExtentHeight > maxSnap.TotalExtentHeight * 1.6);

		double normalMaxV = Math.Max(0.0, normalSnap.TotalExtentHeight - normalViewportHeight);
		double[] testOffsets = [
			0.0,
			normalSnap.GroupMetrics[35].HeaderTop + 6.0,
			normalSnap.Tiles[512].Bounds.Top + (normalSnap.Tiles[512].Bounds.Height * 0.42),
			normalMaxV,
		];

		foreach (double initialOffset in testOffsets) {
			WaterfallScrollAnchor anchor = normalSnap.CaptureScrollAnchor(initialOffset, normalWidth);
			Assert.True(anchor.IsValid);

			for (int cycle = 0; cycle < 10; cycle++) {
				double atMax = maxSnap.ResolveAnchoredVerticalOffset(in anchor, maximizedWidth, maximizedViewportHeight, allowExactWidthShortcut: true);
				double atMid = midSnap.ResolveAnchoredVerticalOffset(in anchor, 1420.0, 900.0, allowExactWidthShortcut: true);
				double atNarrow = narrowSnap.ResolveAnchoredVerticalOffset(in anchor, 620.0, 560.0, allowExactWidthShortcut: true);
				double backToNormal = normalSnap.ResolveAnchoredVerticalOffset(in anchor, normalWidth, normalViewportHeight, allowExactWidthShortcut: true);

				Assert.True(atMax >= 0.0 && atMax <= Math.Max(0.0, maxSnap.TotalExtentHeight - maximizedViewportHeight) + 0.01);
				Assert.True(atMid >= 0.0);
				Assert.True(atNarrow >= 0.0);
				Assert.Equal(initialOffset, backToNormal, precision: 2);
			}
		}

		// 验证分组头锚点在最大化与还原期间严格停靠在同一个分组标题处
		double grp35Offset = normalSnap.GroupMetrics[35].HeaderTop + 6.0;
		WaterfallScrollAnchor grpAnchor = normalSnap.CaptureScrollAnchor(grp35Offset, normalWidth);
		Assert.Equal(WaterfallAnchorKind.GroupHeader, grpAnchor.Kind);
		Assert.Equal(35, grpAnchor.TargetIndex);
		double maxGrpOffset = maxSnap.ResolveAnchoredVerticalOffset(in grpAnchor, maximizedWidth, maximizedViewportHeight, allowExactWidthShortcut: false);
		Assert.Equal(maxSnap.GroupMetrics[35].HeaderTop + 6.0, maxGrpOffset, precision: 2);

		// 验证最大化期间发生异步原图宽高比校准后（InvalidateExactWidthMatch），还原窗口仍精确锚定原目标卡片
		double cardOffset = normalSnap.Tiles[512].Bounds.Top + (normalSnap.Tiles[512].Bounds.Height * 0.35);
		WaterfallScrollAnchor cardAnchor = normalSnap.CaptureScrollAnchor(cardOffset, normalWidth).InvalidateExactWidthMatch();
		Assert.Equal(WaterfallAnchorKind.TileRatio, cardAnchor.Kind);
		ratios[10] = 2.45;
		ratios[88] = 0.48;
		WaterfallLayoutSnapshot updatedNormalSnap = WaterfallLayoutEngine.Build(totalItems, ratios, groups, in normalParams);
		double resolvedAfterRatioUpdate = updatedNormalSnap.ResolveAnchoredVerticalOffset(
			in cardAnchor,
			normalWidth,
			normalViewportHeight,
			allowExactWidthShortcut: false
		);
		WaterfallTileLayout targetTile = updatedNormalSnap.Tiles[cardAnchor.TargetIndex];
		double expectedY = targetTile.Bounds.Top + (cardAnchor.OffsetOrRatio * targetTile.Bounds.Height);
		Assert.Equal(expectedY, resolvedAfterRatioUpdate, precision: 2);
	}

	[Fact]
	public void SortAndGroupInPlace_ParentDirectoryLargeScale_PreservesNaturalTreeOrderAndPoolsExtensions() {
		Assert.True(ReferenceEquals(FolderConfig.DefaultThumbnailCacheFolder, FolderConfig.DefaultThumbnailCacheFolder));
		Assert.True(ReferenceEquals(FileEntry.ExtractNormalizedExtension("Texture.PNG"), FileEntry.ExtractNormalizedExtension("sprite.png")));

		const string rootPath = @"F:\Collection";
		const int folderCount = 400;
		const int filesPerFolder = 50;
		List<FileEntry> list = new((folderCount * (filesPerFolder + 1)) + 4);
		DateTime now = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Local);

		list.Add(new FileEntry("root_10.png", @"F:\Collection\root_10.png", ".png", FileEntryKind.File, FileAttributes.Normal, 1024, now, now));
		list.Add(new FileEntry("root_2.png", @"F:\Collection\root_2.png", ".png", FileEntryKind.File, FileAttributes.Normal, 1024, now, now));

		for (int f = folderCount; f >= 1; f--) {
			string dirPath = $@"F:\Collection\Category_{(f % 20) + 1}\Folder_{f}";
			list.Add(new FileEntry($"Folder_{f}", dirPath, string.Empty, FileEntryKind.Directory, FileAttributes.Directory, -1, now, now));
			for (int k = filesPerFolder; k >= 1; k--) {
				string fileName = $"img_{k}.png";
				list.Add(new FileEntry(
					Name: fileName,
					FullPath: $@"{dirPath}\{fileName}",
					Extension: FileEntry.ExtractNormalizedExtension(fileName),
					Kind: FileEntryKind.File,
					Attributes: FileAttributes.Normal,
					SizeBytes: k * 512L,
					ModifiedTime: now,
					CreatedTime: now
				));
			}
		}

		FileEntry[] entries = list.ToArray();
		FileEntryComparer branchComparer = new(
			new FileSortOptions(FileSortColumn.ParentPath, Ascending: true, FoldersFirst: true),
			branchTreeRootPath: rootPath
		);

		Stopwatch sw = Stopwatch.StartNew();
		FileEntryGroupSection[] sections = FileGroupingEngine.SortAndGroupInPlace(
			entries,
			FileGroupOptions.CreateDefaultFor(FileGroupBy.ParentDirectory),
			branchComparer,
			collapsedGroupKeys: null,
			nowLocal: now,
			searchRootPath: rootPath
		);
		sw.Stop();

		Assert.True(sections.Length > 20);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Group_Dir_Current, sections[0].Title);

		// 校验连续区间完整性、自然序分组标题与同组内「直属文件优先于子文件夹 + 自然序文件名」
		int cursor = 0;
		for (int s = 0; s < sections.Length; s++) {
			FileEntryGroupSection sec = sections[s];
			Assert.Equal(cursor, sec.StartIndex);
			Assert.True(sec.Count > 0);
			cursor += sec.Count;

			bool seenDirInGroup = false;
			string? prevFileName = null;
			for (int i = sec.StartIndex; i < sec.EndIndexExclusive; i++) {
				if (entries[i].IsDirectoryLike) {
					seenDirInGroup = true;
				} else {
					Assert.False(seenDirInGroup);
					if (prevFileName is not null) {
						Assert.True(NaturalSortComparer.CompareNatural(prevFileName.AsSpan(), entries[i].Name.AsSpan()) <= 0);
					}
					prevFileName = entries[i].Name;
				}
			}
		}
		Assert.Equal(entries.Length, cursor);
		Assert.Equal("root_2.png", entries[0].Name);
		Assert.Equal("root_10.png", entries[1].Name);
	}

	[Fact]
	public void FileSelectionModel_ActiveBoundsAndRestoreAllSelected_TrackAccuratelyAt350kScale() {
		const int total = 360_000;
		DateTime now = new(2027, 1, 1, 12, 0, 0);
		FileEntry[] entries = new FileEntry[total];
		for (int i = 0; i < total; i++) {
			bool isDir = (i % 10) == 0;
			entries[i] = new FileEntry(
				Name: isDir ? $"dir_{i}" : $"file_{i}.png",
				FullPath: isDir ? $@"F:\Mock\dir_{i}" : $@"F:\Mock\file_{i}.png",
				Extension: isDir ? string.Empty : ".png",
				Kind: isDir ? FileEntryKind.Directory : FileEntryKind.File,
				Attributes: isDir ? FileAttributes.Directory : FileAttributes.Normal,
				SizeBytes: isDir ? -1L : 100L,
				ModifiedTime: now,
				CreatedTime: now
			);
		}

		FileSelectionModel sel = new();
		sel.Reset(total);
		Assert.Equal(0, sel.SelectedCount);
		Assert.Equal(-1, sel.MinSelectedIndex);
		Assert.Equal(-1, sel.MaxSelectedIndex);
		Assert.False(sel.IsAllSelected);

		sel.SelectSingle(350_000);
		Assert.Equal(1, sel.SelectedCount);
		Assert.Equal(350_000, sel.MinSelectedIndex);
		Assert.Equal(350_000, sel.MaxSelectedIndex);

		sel.ToggleAt(12);
		Assert.Equal(2, sel.SelectedCount);
		Assert.Equal(12, sel.MinSelectedIndex);
		Assert.Equal(350_000, sel.MaxSelectedIndex);

		// 取消边界项后区间应收紧
		sel.ToggleAt(350_000);
		Assert.Equal(1, sel.SelectedCount);
		Assert.Equal(12, sel.MinSelectedIndex);
		Assert.Equal(12, sel.MaxSelectedIndex);

		sel.ToggleAt(12);
		Assert.Equal(0, sel.SelectedCount);
		Assert.Equal(-1, sel.MinSelectedIndex);
		Assert.Equal(-1, sel.MaxSelectedIndex);

		// Shift 区间选与连续分组选
		sel.SelectSingle(100);
		sel.SelectRangeTo(105, keepExisting: false);
		Assert.Equal(6, sel.SelectedCount);
		Assert.Equal(100, sel.MinSelectedIndex);
		Assert.Equal(105, sel.MaxSelectedIndex);

		sel.SelectContiguousGroup(200, 4, appendOrToggle: false);
		Assert.Equal(4, sel.SelectedCount);
		Assert.Equal(200, sel.MinSelectedIndex);
		Assert.Equal(203, sel.MaxSelectedIndex);

		sel.SelectContiguousGroup(200, 4, appendOrToggle: true);
		Assert.Equal(0, sel.SelectedCount);
		Assert.Equal(-1, sel.MinSelectedIndex);
		Assert.Equal(-1, sel.MaxSelectedIndex);

		// 框选范围与掩码范围
		sel.ApplyMarqueeRange(500, 504, invertBaseline: false, baseline: ReadOnlySpan<bool>.Empty, focusCandidateIndex: 504);
		Assert.Equal(5, sel.SelectedCount);
		Assert.Equal(500, sel.MinSelectedIndex);
		Assert.Equal(504, sel.MaxSelectedIndex);

		bool[] mask = new bool[520];
		mask[502] = true;
		mask[510] = true;
		mask[511] = true;
		sel.ApplyMarqueeMaskRange(mask, 502, 511, invertBaseline: false, baseline: ReadOnlySpan<bool>.Empty, focusCandidateIndex: 511);
		Assert.Equal(3, sel.SelectedCount);
		Assert.Equal(502, sel.MinSelectedIndex);
		Assert.Equal(511, sel.MaxSelectedIndex);

		FileSelectionStats stats = sel.ComputeStats(entries, static _ => 1000L);
		Assert.Equal(3, stats.SelectedCount);
		Assert.Equal(1, stats.SelectedDirectoryCount);
		Assert.Equal(2, stats.SelectedFileCount);
		Assert.Equal(200L, stats.TotalSelectedFileBytes);
		Assert.Equal(1, stats.CalculatedDirectoryCount);
		Assert.Equal(1200L, stats.TotalKnownBytes);

		// 全选快路径与反选
		sel.RestoreAllSelected(entries, @"F:\Mock\file_350001.png");
		Assert.True(sel.IsAllSelected);
		Assert.Equal(total, sel.SelectedCount);
		Assert.Equal(0, sel.MinSelectedIndex);
		Assert.Equal(total - 1, sel.MaxSelectedIndex);
		Assert.Equal(350_001, sel.FocusedIndex);

		sel.InvertSelection();
		Assert.Equal(0, sel.SelectedCount);
		Assert.Equal(-1, sel.MinSelectedIndex);
		Assert.Equal(-1, sel.MaxSelectedIndex);
		Assert.False(sel.IsAllSelected);
	}

	[Fact]
	public void FilterEntriesWithMatcher_ParallelLargeDataset_PreservesExactSequentialOrder() {
		const int count = 25_000;
		DateTime now = new(2027, 1, 1, 12, 0, 0);
		FileEntry[] source = new FileEntry[count];
		string[] extensions = [".png", ".dll", ".txt", ".json", ".jpg"];
		for (int i = 0; i < count; i++) {
			string ext = extensions[i % extensions.Length];
			string prefix = (i % 7) == 0 ? "Alpha_Beta" : ((i % 3) == 0 ? "Gamma" : "Delta");
			string name = $"{prefix}_{i:D5}{ext}";
			source[i] = new FileEntry(
				Name: name,
				FullPath: $@"F:\Mock\{name}",
				Extension: ext,
				Kind: FileEntryKind.File,
				Attributes: FileAttributes.Normal,
				SizeBytes: i,
				ModifiedTime: now,
				CreatedTime: now
			);
		}

		string[] queries = ["*.png;*.dll", "alpha beta", "gamma_0"];
		foreach (string query in queries) {
			FileQueryMatcher matcher = new(query);
			List<string> expected = [];
			for (int i = 0; i < source.Length; i++) {
				if (matcher.IsMatch(source[i].Name.AsSpan())) {
					expected.Add(source[i].Name);
				}
			}

			FileEntry[] actual = MainWindowViewModel.FilterEntriesWithMatcher(source, matcher);
			Assert.Equal(expected.Count, actual.Length);
			for (int i = 0; i < expected.Count; i++) {
				Assert.Equal(expected[i], actual[i].Name);
			}
		}
	}

	[Fact]
	public void DetailsColumnLayout_BranchViewReorderResetAndRowNumberAutoWidth_WorkAccurately() {
		DetailsColumnLayout layout = new();
		layout.SetColumnMode(DetailsColumnMode.BranchView);
		Assert.Equal(DetailsColumnKind.RowNumber, layout.VisibleColumns[0].Kind);
		Assert.Equal(DetailsColumnKind.ParentPath, layout.VisibleColumns[1].Kind);
		Assert.Equal(DetailsColumnKind.Name, layout.VisibleColumns[2].Kind);

		layout.SetColumnWidth(DetailsColumnKind.RowNumber, 46.0);
		layout.EnsureRowNumberWidthForCount(365_874, listFontSize: 14.0);
		Assert.True(layout.VisibleColumns[0].Width >= 60.0);

		Assert.True(layout.MoveVisibleColumn(DetailsColumnKind.ParentPath, 3));
		Assert.Equal(DetailsColumnKind.Name, layout.VisibleColumns[1].Kind);

		layout.ResetCurrentColumnWidths();
		Assert.Equal(DetailsColumnKind.RowNumber, layout.VisibleColumns[0].Kind);
		Assert.Equal(DetailsColumnKind.ParentPath, layout.VisibleColumns[1].Kind);
		Assert.Equal(DetailsColumnKind.Name, layout.VisibleColumns[2].Kind);
		Assert.Equal(60.0, layout.VisibleColumns[0].Width);
	}

	[Fact]
	public void WaterfallMediaPreviewController_ResumesHoverDwellAfterPauseAndScrollSettle() {
		Exception? threadException = null;
		Thread staThread = new(() => {
			Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
			try {
				using WaterfallMediaPreviewController controller = new(dispatcher);
				WaterfallMediaCandidate videoA = new(
					ItemIndex: 0,
					FullPath: @"C:\Mock\Rightmost_X(3).mp4",
					Extension: ".mp4",
					SizeBytes: 4_171_049,
					DistanceToViewportCenter: 10.0,
					IsHovered: true
				);
				WaterfallMediaCandidate videoB = new(
					ItemIndex: 1,
					FullPath: @"C:\Mock\Other.mp4",
					Extension: ".mp4",
					SizeBytes: 2_048_000,
					DistanceToViewportCenter: 40.0,
					IsHovered: false
				);
				WaterfallMediaCandidate[] candidates = [videoA, videoB];

				// 场景 1：窗口失焦或滚动中先悬停到视频，随后恢复激活/滚稳时必须自动重启 140ms 防抖计时器
				controller.SetPaused(true);
				controller.SyncActiveTargets(candidates, hoveredItemIndex: 0, WaterfallMediaPlaybackMode.Off, WaterfallMediaPlaybackMode.Hover);
				Assert.Equal(videoA.FullPath, controller.PendingHoverPath);
				Assert.Null(controller.ConfirmedHoverPath);
				Assert.False(controller.IsHoverDwellTimerEnabled);

				controller.SetPaused(false);
				Assert.Equal(videoA.FullPath, controller.PendingHoverPath);
				Assert.True(controller.IsHoverDwellTimerEnabled);

				// 场景 2：140ms 防抖中途发生短暂滚动或失焦（停止计时器），恢复后必须重新启动防抖，不得死锁
				controller.SetPaused(true);
				Assert.False(controller.IsHoverDwellTimerEnabled);
				controller.SetPaused(false);
				Assert.True(controller.IsHoverDwellTimerEnabled);

				// 场景 3：未取消的正常切换应立刻替换待悬停目标并保持计时器运行
				controller.SyncActiveTargets(candidates, hoveredItemIndex: 1, WaterfallMediaPlaybackMode.Off, WaterfallMediaPlaybackMode.Hover);
				Assert.Equal(videoB.FullPath, controller.PendingHoverPath);
				Assert.Null(controller.ConfirmedHoverPath);
				Assert.True(controller.IsHoverDwellTimerEnabled);

				// 场景 4：鼠标移出卡片后立即清空悬停目标并停表
				controller.SyncActiveTargets(candidates, hoveredItemIndex: -1, WaterfallMediaPlaybackMode.Off, WaterfallMediaPlaybackMode.Hover);
				Assert.Null(controller.PendingHoverPath);
				Assert.Null(controller.ConfirmedHoverPath);
				Assert.False(controller.IsHoverDwellTimerEnabled);
			} catch (Exception ex) {
				threadException = ex;
			} finally {
				dispatcher.InvokeShutdown();
			}
		});
		staThread.SetApartmentState(ApartmentState.STA);
		staThread.Start();
		Assert.True(staThread.Join(5000));
		if (threadException is not null) {
			throw threadException;
		}
	}

	[Fact]
	public void WaterfallMediaPreviewController_CancelledDecodeNeverBlacklists_AndStaticCacheInvalidatesOnSizeChange() {
		Exception? threadException = null;
		Thread staThread = new(() => {
			Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
			try {
				using WaterfallMediaPreviewController controller = new(dispatcher);
				WaterfallMediaCandidate video = new(
					ItemIndex: 0,
					FullPath: @"C:\Mock\X(3).mp4",
					Extension: ".mp4",
					SizeBytes: 4_171_049,
					DistanceToViewportCenter: 0.0,
					IsHovered: true
				);
				WaterfallMediaCandidate gif = new(
					ItemIndex: 1,
					FullPath: @"C:\Mock\single.gif",
					Extension: ".gif",
					SizeBytes: 12_345,
					DistanceToViewportCenter: 20.0,
					IsHovered: false
				);

				// 取消中的解码退出绝不能拉黑视频或进入冷却
				controller.RecordSlotFailureOutcomeForTest(video.FullPath, isConfirmedStaticImage: false, video.SizeBytes, wasCancelled: true);
				Assert.False(controller.IsStaticImageCached(video.FullPath));
				Assert.False(controller.IsInTransientFailureCooldown(video.FullPath));
				Assert.True(controller.CanStartCandidateForTest(video));

				// 非取消的视频瞬时解码失败只进短冷却，StopAll（切目录/隐藏恢复）会立即解除，永不永久拉黑
				controller.RecordSlotFailureOutcomeForTest(video.FullPath, isConfirmedStaticImage: false, video.SizeBytes, wasCancelled: false);
				Assert.False(controller.IsStaticImageCached(video.FullPath));
				Assert.True(controller.IsInTransientFailureCooldown(video.FullPath));
				Assert.False(controller.CanStartCandidateForTest(video));

				controller.StopAll();
				Assert.False(controller.IsInTransientFailureCooldown(video.FullPath));
				Assert.True(controller.CanStartCandidateForTest(video));

				// 静态单帧 GIF 命中缓存后拦截，但同名文件被替换（尺寸变化）后自动放行重判
				controller.RecordSlotFailureOutcomeForTest(gif.FullPath, isConfirmedStaticImage: true, gif.SizeBytes, wasCancelled: false);
				Assert.True(controller.IsStaticImageCached(gif.FullPath));
				Assert.False(controller.CanStartCandidateForTest(gif));

				WaterfallMediaCandidate updatedGif = gif with { SizeBytes = 99_999 };
				Assert.True(controller.CanStartCandidateForTest(updatedGif));
			} catch (Exception ex) {
				threadException = ex;
			} finally {
				dispatcher.InvokeShutdown();
			}
		});
		staThread.SetApartmentState(ApartmentState.STA);
		staThread.Start();
		Assert.True(staThread.Join(5000));
		if (threadException is not null) {
			throw threadException;
		}
	}
}
