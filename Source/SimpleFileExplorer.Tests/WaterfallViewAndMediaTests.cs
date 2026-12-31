using SimpleFileExplorer.Controls;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using System;
using System.Collections.Generic;
using System.Windows;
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
		settings.EnableFolderViewRules = true;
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
		Assert.Contains("瀑布流", saved.GetAppliedSummary(), StringComparison.Ordinal);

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
}
