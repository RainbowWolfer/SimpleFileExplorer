using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class FolderViewsAndGroupingTests {
	[Fact]
	public void FolderViewProfile_SpecificityPriority_ResolvesExactOverDeeperWildcardOverParentSubfolders() {
		AppSettingsModel settings = AppSettingsModel.CreateWithDefaults();
		settings.EnableFolderViewRules = true;
		settings.DefaultDirectoryView = DefaultFolderViewModel.CreateDirectoryDefault();

		// 规则故意按“宽泛在前、具体在后”排列，验证智能精确度匹配无需依赖手工顺序
		FolderViewRuleModel broadRegex = new() {
			Id = "r_regex",
			Pattern = @"regex:Patreon",
			ApplyViewModeAndSize = true,
			ViewMode = ExplorerViewMode.Thumbnails,
			ThumbnailCardSize = 96,
		};
		FolderViewRuleModel parentSubfolderRule = new() {
			Id = "r_parent_sub",
			Pattern = @"F:\Collection\Patreon",
			IncludeSubfolders = true,
			ApplyViewModeAndSize = true,
			ViewMode = ExplorerViewMode.Thumbnails,
			ThumbnailCardSize = 144,
		};
		FolderViewRuleModel deeperWildcardRule = new() {
			Id = "r_deep_glob",
			Pattern = @"F:\Collection\Patreon\Odd Eyres Productions\*",
			ApplyViewModeAndSize = true,
			ViewMode = ExplorerViewMode.Thumbnails,
			ThumbnailCardSize = 208,
		};
		FolderViewRuleModel exactChildRule = new() {
			Id = "r_exact",
			Pattern = @"F:\Collection\Patreon\Odd Eyres Productions\SpecialSet",
			ApplyViewModeAndSize = true,
			ViewMode = ExplorerViewMode.Thumbnails,
			ThumbnailCardSize = 280,
		};

		settings.FolderViewRules = [broadRegex, parentSubfolderRule, deeperWildcardRule, exactChildRule];

		// 1) 精确命中最高优先
		ResolvedFolderViewProfile pExact = FolderViewProfileService.Instance.ResolveProfile(
			ExplorerLocation.FromLocalPath(@"F:\Collection\Patreon\Odd Eyres Productions\SpecialSet"),
			settings
		);
		Assert.Equal("r_exact", pExact.MatchedRule?.Id);
		Assert.Equal(280, pExact.ThumbnailCardSize);

		// 2) 更长固定前缀的通配符优先于上层父目录含子文件夹规则
		ResolvedFolderViewProfile pDeepGlob = FolderViewProfileService.Instance.ResolveProfile(
			ExplorerLocation.FromLocalPath(@"F:\Collection\Patreon\Odd Eyres Productions\2026_Pack"),
			settings
		);
		Assert.Equal("r_deep_glob", pDeepGlob.MatchedRule?.Id);
		Assert.Equal(208, pDeepGlob.ThumbnailCardSize);

		// 3) Patreon 下其他普通子目录命中父目录 IncludeSubfolders 规则（优先于宽泛正则）
		ResolvedFolderViewProfile pSub = FolderViewProfileService.Instance.ResolveProfile(
			ExplorerLocation.FromLocalPath(@"F:\Collection\Patreon\AnotherArtist"),
			settings
		);
		Assert.Equal("r_parent_sub", pSub.MatchedRule?.Id);
		Assert.Equal(144, pSub.ThumbnailCardSize);

		// 4) 未命中任何规则的普通目录回退到全局默认视图
		ResolvedFolderViewProfile pDefault = FolderViewProfileService.Instance.ResolveProfile(
			ExplorerLocation.FromLocalPath(@"D:\Source\repos\SimpleFileExplorer"),
			settings
		);
		Assert.Null(pDefault.MatchedRule);
		Assert.Equal(ExplorerViewMode.Details, pDefault.ViewMode);
	}

	[Fact]
	public void FolderViewProfile_PartialOverride_InheritsDefaultColumnsAndSupportsAutoSave() {
		AppSettingsModel settings = AppSettingsModel.CreateWithDefaults();
		settings.DefaultDirectoryView.Columns = [
			new ColumnStateSnapshot(DetailsColumnKind.Name, 360.0, true),
			new ColumnStateSnapshot(DetailsColumnKind.Size, 180.0, true),
			new ColumnStateSnapshot(DetailsColumnKind.ModifiedTime, 150.0, true),
		];

		// 媒体目录仅勾选覆盖“视图模式(280px 缩略图) + 排序分组”，不勾选“列布局”
		FolderViewRuleModel mediaRule = new() {
			Id = "media_rule",
			Pattern = @"*\Screenshots*",
			AutoSaveChanges = true,
			ApplyViewModeAndSize = true,
			ViewMode = ExplorerViewMode.Thumbnails,
			ThumbnailCardSize = 280,
			ApplySortAndGroup = true,
			SortColumn = FileSortColumn.ModifiedTime,
			SortAscending = false,
			GroupBy = FileGroupBy.ModifiedTime,
			GroupAscending = false,
			ApplyColumnLayout = false,
		};
		settings.FolderViewRules = [mediaRule];

		ResolvedFolderViewProfile resolved = FolderViewProfileService.Instance.ResolveProfile(
			ExplorerLocation.FromLocalPath(@"C:\Users\RainbowWolfer\Pictures\Screenshots"),
			settings
		);
		Assert.Equal(ExplorerViewMode.Thumbnails, resolved.ViewMode);
		Assert.Equal(280, resolved.ThumbnailCardSize);
		Assert.Equal(FileGroupBy.ModifiedTime, resolved.GroupOptions.GroupBy);
		// 未勾选列布局覆盖时，动态继承全局默认列宽 360px
		Assert.Equal(360.0, resolved.Columns[0].Width);

		// 开启 AutoSaveChanges 时，目录内调缩略图尺寸自动回写到该规则
		CurrentFolderViewSnapshot tweaked = new(
			ViewMode: ExplorerViewMode.Thumbnails,
			ListFontSize: 14,
			ThumbnailCardSize: 208,
			SortOptions: new FileSortOptions(FileSortColumn.Name, Ascending: true),
			GroupOptions: FileGroupOptions.CreateDefaultFor(FileGroupBy.Type),
			Columns: resolved.Columns
		);
		bool saved = FolderViewProfileService.Instance.TryAutoSaveMatchedRule("media_rule", in tweaked, settings);
		Assert.True(saved);
		Assert.Equal(208, mediaRule.ThumbnailCardSize);
		Assert.Equal(FileGroupBy.Type, mediaRule.GroupBy);

		// 此电脑默认采用图 5 横向宽容量条 + 按驱动器类型分组
		ResolvedFolderViewProfile thisPc = FolderViewProfileService.Instance.ResolveProfile(ExplorerLocation.ThisPc, settings);
		Assert.Equal(ExplorerViewMode.ThisPcContentBars, thisPc.ViewMode);
		Assert.Equal(FileGroupBy.DriveType, thisPc.GroupOptions.GroupBy);
	}

	[Fact]
	public void DetailsColumnLayout_MoveVisibleColumnAndApplySnapshots_PreservesReorderedPosition() {
		DetailsColumnLayout layout = new();
		// 默认可见列顺序: RowNumber(0), Name(1), Type(2), Size(3), ModifiedTime(4), CreatedTime(5)
		Assert.Equal(DetailsColumnKind.Type, layout.VisibleColumns[2].Kind);
		Assert.Equal(DetailsColumnKind.ModifiedTime, layout.VisibleColumns[4].Kind);

		// 将“修改日期”拖拽移动到“类型”之前（目标可见槽位 2）
		bool moved = layout.MoveVisibleColumn(DetailsColumnKind.ModifiedTime, targetVisibleInsertIndex: 2);
		Assert.True(moved);
		layout.SetColumnWidth(DetailsColumnKind.ModifiedTime, 188.0);

		Assert.Equal(DetailsColumnKind.ModifiedTime, layout.VisibleColumns[2].Kind);
		Assert.Equal(DetailsColumnKind.Type, layout.VisibleColumns[3].Kind);

		(List<ColumnStateSnapshot> dirSnap, List<ColumnStateSnapshot> pcSnap) = layout.ExportSnapshots();

		DetailsColumnLayout restored = new();
		restored.ApplySnapshots(dirSnap, pcSnap);
		Assert.Equal(DetailsColumnKind.ModifiedTime, restored.VisibleColumns[2].Kind);
		Assert.Equal(188.0, restored.VisibleColumns[2].Width);
		Assert.Equal(DetailsColumnKind.Type, restored.VisibleColumns[3].Kind);
	}

	[Fact]
	public void FileGroupingEngine_DateAndSizeAndDriveGrouping_RespectsFolderMixingAndCollapseRules() {
		DateTime now = new(2026, 12, 27, 15, 0, 0);
		DateTime todayTime = new(2026, 12, 27, 10, 30, 0);
		DateTime yesterdayTime = new(2026, 12, 26, 18, 0, 0);
		DateTime olderTime = new(2025, 5, 1, 9, 0, 0);

		FileEntry[] entries = [
			new FileEntry("old_note.txt", @"C:\Demo\old_note.txt", ".txt", FileEntryKind.File, FileAttributes.Archive, 512, olderTime, olderTime),
			new FileEntry("today_pic.png", @"C:\Demo\today_pic.png", ".png", FileEntryKind.File, FileAttributes.Archive, 2 * 1024 * 1024, todayTime, todayTime),
			new FileEntry("TodayDocs", @"C:\Demo\TodayDocs", string.Empty, FileEntryKind.Directory, FileAttributes.Directory, -1, todayTime, todayTime),
			new FileEntry("yesterday_installer.exe", @"C:\Demo\yesterday_installer.exe", ".exe", FileEntryKind.File, FileAttributes.Archive, 40 * 1024 * 1024, yesterdayTime, yesterdayTime),
		];

		FileEntryComparer withinCmp = new(new FileSortOptions(FileSortColumn.Name, Ascending: true, FoldersFirst: true));
		HashSet<string> collapsed = new(StringComparer.Ordinal) { "date:yesterday" };

		// 1) 按修改日期递减分组：今天 -> 昨天(已折叠) -> 更早；“今天”组内子文件夹 TodayDocs 排在文件 today_pic.png 之前
		FileEntryGroupSection[] dateGroups = FileGroupingEngine.SortAndGroupInPlace(
			entries,
			FileGroupOptions.CreateDefaultFor(FileGroupBy.ModifiedTime),
			withinCmp,
			collapsed,
			now
		);

		Assert.Equal(3, dateGroups.Length);
		Assert.Equal("今天", dateGroups[0].Title);
		Assert.Equal(2, dateGroups[0].Count);
		Assert.Equal(FileEntryKind.Directory, entries[dateGroups[0].StartIndex].Kind);
		Assert.Equal("昨天", dateGroups[1].Title);
		Assert.True(dateGroups[1].IsCollapsed);
		Assert.Equal("更早", dateGroups[2].Title);

		// 2) 按大小分级分组：子文件夹自动独立置顶为“文件夹”分组
		FileEntryGroupSection[] sizeGroups = FileGroupingEngine.SortAndGroupInPlace(
			entries,
			FileGroupOptions.CreateDefaultFor(FileGroupBy.Size),
			withinCmp,
			collapsedGroupKeys: null,
			now
		);
		Assert.Equal("文件夹", sizeGroups[0].Title);
		Assert.Equal(1, sizeGroups[0].Count);
		Assert.Equal("TodayDocs", entries[sizeGroups[0].StartIndex].Name);

		// 3) “此电脑”按驱动器类型分组：设备和驱动器 -> 网络位置
		FileEntry[] drives = [
			new FileEntry("McpTestBench (Z:)", @"Z:\", string.Empty, FileEntryKind.Drive, FileAttributes.Directory, 400L * 1024 * 1024 * 1024, default, default, 240L * 1024 * 1024 * 1024, DriveKind.Network, "NTFS", true),
			new FileEntry("Windows 11 (C:)", @"C:\", string.Empty, FileEntryKind.Drive, FileAttributes.Directory, 1000L * 1024 * 1024 * 1024, default, default, 260L * 1024 * 1024 * 1024, DriveKind.Fixed, "NTFS", true),
		];
		FileEntryGroupSection[] driveGroups = FileGroupingEngine.SortAndGroupInPlace(
			drives,
			FileGroupOptions.CreateDefaultFor(FileGroupBy.DriveType),
			withinCmp,
			collapsedGroupKeys: null,
			now
		);
		Assert.Equal(2, driveGroups.Length);
		Assert.Equal("设备和驱动器", driveGroups[0].Title);
		Assert.Equal(@"C:\", drives[driveGroups[0].StartIndex].FullPath);
		Assert.Equal("网络位置", driveGroups[1].Title);
		Assert.Equal(@"Z:\", drives[driveGroups[1].StartIndex].FullPath);
	}

	[Fact]
	public void FileSelectionModel_SelectContiguousGroup_SupportsSingleAndCtrlToggle() {
		FileSelectionModel sel = new();
		sel.Reset(6, initialSelectedIndex: -1);

		sel.SelectContiguousGroup(startIndex: 0, groupCount: 2, appendOrToggle: false);
		Assert.Equal(2, sel.SelectedCount);
		Assert.True(sel.IsSelected(0));
		Assert.True(sel.IsSelected(1));
		Assert.False(sel.IsSelected(2));

		// Ctrl 追加选中第二组 [2..4]
		sel.SelectContiguousGroup(startIndex: 2, groupCount: 3, appendOrToggle: true);
		Assert.Equal(5, sel.SelectedCount);
		Assert.True(sel.IsSelected(4));

		// Ctrl 再次点击已全选的第一组 [0..1]，仅取消第一组
		sel.SelectContiguousGroup(startIndex: 0, groupCount: 2, appendOrToggle: true);
		Assert.Equal(3, sel.SelectedCount);
		Assert.False(sel.IsSelected(0));
		Assert.True(sel.IsSelected(2));
	}
}
