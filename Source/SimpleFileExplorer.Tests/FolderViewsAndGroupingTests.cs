using SimpleFileExplorer.Controls;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using SimpleFileExplorer.Views;
using SimpleFileExplorer.Views.Dialogs;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class FolderViewsAndGroupingTests {
	[Fact]
	public void FolderViewProfile_SpecificityPriority_ResolvesExactOverDeeperWildcardOverParentSubfolders() {
		AppSettingsModel settings = AppSettingsModel.CreateWithDefaults();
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
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Group_Date_Today, dateGroups[0].Title);
		Assert.Equal(2, dateGroups[0].Count);
		Assert.Equal(FileEntryKind.Directory, entries[dateGroups[0].StartIndex].Kind);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Group_Date_Yesterday, dateGroups[1].Title);
		Assert.True(dateGroups[1].IsCollapsed);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Group_Date_Older, dateGroups[2].Title);

		// 2) 按大小分级分组：子文件夹自动独立置顶为“文件夹”分组
		FileEntryGroupSection[] sizeGroups = FileGroupingEngine.SortAndGroupInPlace(
			entries,
			FileGroupOptions.CreateDefaultFor(FileGroupBy.Size),
			withinCmp,
			collapsedGroupKeys: null,
			now
		);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Group_Folder, sizeGroups[0].Title);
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
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Group_Drive_DevicesAndDrives, driveGroups[0].Title);
		Assert.Equal(@"C:\", drives[driveGroups[0].StartIndex].FullPath);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Group_Drive_NetworkLocations, driveGroups[1].Title);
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

	[Fact]
	public void DriveSorting_SortsByDriveLetterAndFileSystemInsteadOfVolumeLabelPrefix() {
		FileEntry[] drives = [
			new FileEntry("HDD1 (F:)", @"F:\", string.Empty, FileEntryKind.Drive, FileAttributes.Directory, 5_460_000_000_000L, default, default, 1_460_000_000_000L, DriveKind.Fixed, "NTFS", true),
			new FileEntry("HDD_L (H:)", @"H:\", string.Empty, FileEntryKind.Drive, FileAttributes.Directory, 899_000_000_000L, default, default, 51_400_000_000L, DriveKind.Fixed, "NTFS", true),
			new FileEntry("Wolfer (Z:)", @"Z:\", string.Empty, FileEntryKind.Drive, FileAttributes.Directory, 403_000_000_000L, default, default, 247_000_000_000L, DriveKind.Network, "NTFS", true),
			new FileEntry("SSD1 (D:)", @"D:\", string.Empty, FileEntryKind.Drive, FileAttributes.Directory, 1_860_000_000_000L, default, default, 312_000_000_000L, DriveKind.Fixed, "NTFS", true),
			new FileEntry("Windows 11 (C:)", @"C:\", string.Empty, FileEntryKind.Drive, FileAttributes.Directory, 1_860_000_000_000L, default, default, 262_000_000_000L, DriveKind.Fixed, "NTFS", true),
			new FileEntry("SSD2 (E:)", @"E:\", string.Empty, FileEntryKind.Drive, FileAttributes.Directory, 1_820_000_000_000L, default, default, 438_000_000_000L, DriveKind.Fixed, "exFAT", true),
		];

		// 1) 按“盘符 / 名称”递增 + 按驱动器类型分组：组内必须严格按盘符 C: -> D: -> E: -> F: -> H:，而非卷标首字母 H -> S -> W
		FileEntryComparer ascNameCmp = new(new FileSortOptions(FileSortColumn.Name, Ascending: true, FoldersFirst: true));
		FileEntryGroupSection[] ascGroups = FileGroupingEngine.SortAndGroupInPlace(
			drives,
			FileGroupOptions.CreateDefaultFor(FileGroupBy.DriveType),
			ascNameCmp,
			collapsedGroupKeys: null,
			DateTime.Now
		);

		Assert.Equal(2, ascGroups.Length);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Group_Drive_DevicesAndDrives, ascGroups[0].Title);
		Assert.Equal(5, ascGroups[0].Count);
		Assert.Equal(@"C:\", drives[0].FullPath);
		Assert.Equal(@"D:\", drives[1].FullPath);
		Assert.Equal(@"E:\", drives[2].FullPath);
		Assert.Equal(@"F:\", drives[3].FullPath);
		Assert.Equal(@"H:\", drives[4].FullPath);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Group_Drive_NetworkLocations, ascGroups[1].Title);
		Assert.Equal(@"Z:\", drives[5].FullPath);

		// 2) 按“盘符 / 名称”递减：组内按 H: -> F: -> E: -> D: -> C:
		FileEntryComparer descNameCmp = new(new FileSortOptions(FileSortColumn.Name, Ascending: false, FoldersFirst: true));
		_ = FileGroupingEngine.SortAndGroupInPlace(
			drives,
			FileGroupOptions.CreateDefaultFor(FileGroupBy.DriveType),
			descNameCmp,
			collapsedGroupKeys: null,
			DateTime.Now
		);
		Assert.Equal(@"H:\", drives[0].FullPath);
		Assert.Equal(@"F:\", drives[1].FullPath);
		Assert.Equal(@"E:\", drives[2].FullPath);
		Assert.Equal(@"D:\", drives[3].FullPath);
		Assert.Equal(@"C:\", drives[4].FullPath);

		// 3) 按“文件系统”递增：exFAT (E:) 排在 NTFS 之前，且相同 NTFS 内部按 C: -> D: -> F: -> H: 稳定决胜
		FileEntryComparer fsCmp = new(new FileSortOptions(FileSortColumn.Type, Ascending: true, FoldersFirst: true));
		_ = FileGroupingEngine.SortAndGroupInPlace(
			drives,
			FileGroupOptions.CreateDefaultFor(FileGroupBy.DriveType),
			fsCmp,
			collapsedGroupKeys: null,
			DateTime.Now
		);
		Assert.Equal(@"E:\", drives[0].FullPath);
		Assert.Equal(@"C:\", drives[1].FullPath);
		Assert.Equal(@"D:\", drives[2].FullPath);
		Assert.Equal(@"F:\", drives[3].FullPath);
		Assert.Equal(@"H:\", drives[4].FullPath);
	}

	[Fact]
	public async Task RefreshActiveTabAsync_PreservesExactSelectionAcrossRepeatedRefreshesInGroupedView() {
		string sandbox = Path.Combine(Path.GetTempPath(), $"SfeGroupedRefresh_{Guid.NewGuid():N}");
		_ = Directory.CreateDirectory(sandbox);

		try {
			// 构造按名称排序为 alpha.txt(小) -> beta.bin(大) -> delta.bin(大) -> gamma.txt(小)，
			// 启用“按大小分级”分组后，tab.Entries 顺序变为 大文件(beta, delta) -> 微小文件(alpha, gamma)，与原始枚举顺序发生错位置换。
			string alpha = Path.Combine(sandbox, "alpha.txt");
			string beta = Path.Combine(sandbox, "beta.bin");
			string delta = Path.Combine(sandbox, "delta.bin");
			string gamma = Path.Combine(sandbox, "gamma.txt");

			File.WriteAllBytes(alpha, new byte[128]);
			File.WriteAllBytes(beta, new byte[2 * 1024 * 1024]);
			File.WriteAllBytes(delta, new byte[3 * 1024 * 1024]);
			File.WriteAllBytes(gamma, new byte[256]);

			using MainWindowViewModel vm = MainWindowViewModel.CreateSingleTab(sandbox);
			await vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(sandbox), recordHistory: false, syncTree: false);
			vm.SetGrouping(FileGroupBy.Size, ascendingOverride: false);

			// 在分组后的列表中定位 beta.bin（在分组后位于索引 0，而在未分组原始数组中位于索引 1）
			int betaGroupedIndex = -1;
			int gammaGroupedIndex = -1;
			for (int i = 0; i < vm.CurrentEntries.Length; i++) {
				if (string.Equals(vm.CurrentEntries[i].FullPath, beta, StringComparison.OrdinalIgnoreCase)) {
					betaGroupedIndex = i;
				} else if (string.Equals(vm.CurrentEntries[i].FullPath, gamma, StringComparison.OrdinalIgnoreCase)) {
					gammaGroupedIndex = i;
				}
			}
			Assert.True(betaGroupedIndex >= 0);
			Assert.True(gammaGroupedIndex >= 0);

			// 1) 单选连续按 4 次 F5 刷新：选中项必须始终死锁在 beta.bin，绝不跳变到其他项
			vm.ActiveSelectionModel.SelectSingle(betaGroupedIndex);
			for (int round = 0; round < 4; round++) {
				await vm.RefreshActiveTabAsync();
				Assert.Equal(1, vm.ActiveSelectionModel.SelectedCount);
				int focused = vm.ActiveSelectionModel.FocusedIndex;
				Assert.True(vm.ActiveSelectionModel.IsSelected(focused));
				Assert.Equal(beta, vm.CurrentEntries[focused].FullPath, ignoreCase: true);
			}

			// 2) 多选（beta.bin + gamma.txt）连续按 F5 刷新：两项多选及焦点项完整保留
			vm.ActiveSelectionModel.SelectSingle(betaGroupedIndex);
			vm.ActiveSelectionModel.ToggleAt(gammaGroupedIndex);
			await vm.RefreshActiveTabAsync();
			Assert.Equal(2, vm.ActiveSelectionModel.SelectedCount);
			List<FileEntry> multiAfterRefresh = vm.ActiveSelectionModel.GetSelectedEntries(vm.CurrentEntries);
			Assert.Contains(multiAfterRefresh, e => string.Equals(e.FullPath, beta, StringComparison.OrdinalIgnoreCase));
			Assert.Contains(multiAfterRefresh, e => string.Equals(e.FullPath, gamma, StringComparison.OrdinalIgnoreCase));
			Assert.Equal(gamma, vm.CurrentEntries[vm.ActiveSelectionModel.FocusedIndex].FullPath, ignoreCase: true);

			// 3) 点击空白处清空选中后按 F5 刷新：保持未选中状态，不无故跳选第 0 项
			vm.ActiveSelectionModel.ClearSelection(keepFocus: false);
			await vm.RefreshActiveTabAsync();
			Assert.Equal(0, vm.ActiveSelectionModel.SelectedCount);
		} finally {
			try {
				Directory.Delete(sandbox, recursive: true);
			} catch {
			}
		}
	}

	[Fact]
	public void FormatNetworkDriveDisplayName_MatchesWindowsExplorerConvention() {
		Assert.Equal(
			@"McpTestBench (\\192.168.31.44) (Z:)",
			LocalFileSystemProvider.FormatNetworkDriveDisplayName('z', @"\\192.168.31.44\McpTestBench", null, "Wolfer")
		);

		Assert.Equal(
			@"Projects (\\nas.local\Share) (Y:)",
			LocalFileSystemProvider.FormatNetworkDriveDisplayName('Y', @"\\nas.local\Share\Projects\", null, "Data")
		);

		Assert.Equal(
			"测试靶机 (Z:)",
			LocalFileSystemProvider.FormatNetworkDriveDisplayName('Z', @"\\192.168.31.44\McpTestBench", "测试靶机", "Wolfer")
		);

		Assert.Equal(
			"files (https://dav.example.com) (W:)",
			LocalFileSystemProvider.FormatNetworkDriveDisplayName('W', "https://dav.example.com/files/", null, null)
		);

		Assert.Equal(
			"RcloneDrive (R:)",
			LocalFileSystemProvider.FormatNetworkDriveDisplayName('R', null, null, "RcloneDrive")
		);

		Assert.Equal(
			$"{SimpleFileExplorer.Strings.AppStrings.Drive_NetworkDrive} (Z:)",
			LocalFileSystemProvider.FormatNetworkDriveDisplayName('Z', null, null, string.Empty)
		);
	}

	[Fact]
	public void GroupHeader_ResolvesDirectoryPathBuildsRichTooltipAndContextMenu() {
		string sandbox = Path.Combine(Path.GetTempPath(), $"SfeGroupHdrMenu_{Guid.NewGuid():N}");
		string deepSub = Path.Combine(sandbox, "Phones", "2026_02", "Comic_Vol1");
		_ = Directory.CreateDirectory(deepSub);

		try {
			DateTime now = DateTime.Now;
			string rootFile = Path.Combine(sandbox, "cover.jpg");
			string deepFile1 = Path.Combine(deepSub, "001.jpg");
			string deepFile2 = Path.Combine(deepSub, "002.jpg");
			File.WriteAllBytes(rootFile, new byte[2048]);
			File.WriteAllBytes(deepFile1, new byte[4096]);
			File.WriteAllBytes(deepFile2, new byte[6144]);

			FileEntry[] entries = [
				new FileEntry("cover.jpg", rootFile, ".jpg", FileEntryKind.File, FileAttributes.Normal, 2048, now, now),
				new FileEntry("001.jpg", deepFile1, ".jpg", FileEntryKind.File, FileAttributes.Normal, 4096, now, now),
				new FileEntry("002.jpg", deepFile2, ".jpg", FileEntryKind.File, FileAttributes.Normal, 6144, now, now),
			];

			FileEntryComparer cmp = new(new FileSortOptions(FileSortColumn.Name, Ascending: true, FoldersFirst: true));
			FileEntryGroupSection[] sections = FileGroupingEngine.SortAndGroupInPlace(
				entries,
				FileGroupOptions.CreateDefaultFor(FileGroupBy.ParentDirectory),
				cmp,
				collapsedGroupKeys: null,
				now,
				searchRootPath: sandbox
			);

			Assert.Equal(2, sections.Length);
			Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Group_Dir_Current, sections[0].Title);
			Assert.Equal(ExplorerLocation.NormalizeLocalPath(sandbox), sections[0].DirectoryPath);
			Assert.Equal("Phones › 2026_02 › Comic_Vol1", sections[1].Title);
			Assert.Equal(ExplorerLocation.NormalizeLocalPath(deepSub), sections[1].DirectoryPath);

			// 1. 验证目录分组 ToolTip 包含完整未截断路径、文件计数与总大小
			string deepTooltip = ExplorerGroupHeaderRenderer.BuildGroupHeaderTooltipText(in sections[1], entries);
			Assert.Contains(ExplorerLocation.NormalizeLocalPath(deepSub), deepTooltip, StringComparison.OrdinalIgnoreCase);
			Assert.Contains("2 files", deepTooltip, StringComparison.Ordinal);

			// 2. 验证非目录分组（按类型）ToolTip 显示组标题与统计，且不误判为可打开目录
			FileEntryGroupSection[] typeSections = FileGroupingEngine.SortAndGroupInPlace(
				[.. entries],
				FileGroupOptions.CreateDefaultFor(FileGroupBy.Type),
				cmp,
				collapsedGroupKeys: null,
				now
			);
			Assert.Single(typeSections);
			Assert.Null(typeSections[0].DirectoryPath);
			string typeTooltip = ExplorerGroupHeaderRenderer.BuildGroupHeaderTooltipText(in typeSections[0], entries);
			Assert.StartsWith(typeSections[0].Title, typeTooltip, StringComparison.Ordinal);
			Assert.Contains("3 files", typeTooltip, StringComparison.Ordinal);

			// 3. 在 STA 线程验证目录分组头 vs 非目录分组头右键菜单项（零弹窗、零抢焦点）
			Exception? staError = null;
			Thread staThread = new(() => {
				try {
					using MainWindowViewModel vm = new();
					Border dummyTarget = new();
					FileSelectionModel sel = new();

					ContextMenu dirMenu = ExplorerContextMenuBuilder.BuildGroupHeaderMenu(
						dummyTarget,
						vm,
						new GroupHeaderContextMenuRequest(
							PlacementTarget: dummyTarget,
							Section: sections[1],
							SelectionModel: sel,
							Entries: entries,
							ScreenPixelPoint: new Point(100, 100),
							PreferNativeShellMenu: false
						),
						uiDispatcher: null
					);

					List<string> dirHeaders = ExtractMenuItemHeaders(dirMenu.Items);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_OpenContainingFolder, dirHeaders);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_OpenInNewTab, dirHeaders);
					Assert.Contains(SimpleFileExplorer.Strings.LocalizationManager.FormatText(SimpleFileExplorer.Strings.AppStrings.GroupHeader_SelectAllInGroupFormat, "2"), dirHeaders);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_CopyPath, dirHeaders);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Shortcut_Title_NavLocateInTree, dirHeaders);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_OpenInExplorer, dirHeaders);

					MenuItem? copySub = FindMenuItemByHeader(dirMenu.Items, SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_CopyPath);
					Assert.NotNull(copySub);
					List<string> copyHeaders = ExtractMenuItemHeaders(copySub!.Items);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.AddressBar_Menu_CopyFullPath, copyHeaders);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Shortcut_Title_PathCopyForwardSlash, copyHeaders);
					Assert.Contains(SimpleFileExplorer.Strings.LocalizationManager.FormatText(SimpleFileExplorer.Strings.AppStrings.Ctx_CopyAllGroupPathsFormat, "2"), copyHeaders);

					ContextMenu nonDirMenu = ExplorerContextMenuBuilder.BuildGroupHeaderMenu(
						dummyTarget,
						vm,
						new GroupHeaderContextMenuRequest(
							PlacementTarget: dummyTarget,
							Section: typeSections[0],
							SelectionModel: sel,
							Entries: entries,
							ScreenPixelPoint: new Point(100, 100),
							PreferNativeShellMenu: false
						),
						uiDispatcher: null
					);

					List<string> nonDirHeaders = ExtractMenuItemHeaders(nonDirMenu.Items);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Ctx_OpenContainingFolder, nonDirHeaders);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Shortcut_Title_NavLocateInTree, nonDirHeaders);
					Assert.Contains(SimpleFileExplorer.Strings.LocalizationManager.FormatText(SimpleFileExplorer.Strings.AppStrings.GroupHeader_SelectAllInGroupFormat, "3"), nonDirHeaders);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_CopyGroupTitle, nonDirHeaders);
					Assert.Contains(SimpleFileExplorer.Strings.LocalizationManager.FormatText(SimpleFileExplorer.Strings.AppStrings.Ctx_CopyAllGroupPathsFormat, "3"), nonDirHeaders);
				} catch (Exception ex) {
					staError = ex;
				}
			});
			staThread.SetApartmentState(ApartmentState.STA);
			staThread.Start();
			staThread.Join();
			if (staError is not null) {
				throw staError;
			}
		} finally {
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public void ThisPcView_UsesIndependentDefaultThumbnailSizeAndOmitsRedundantFolderRuleItems() {
		AppSettingsModel settings = AppSettingsModel.CreateWithDefaults();
		settings.DefaultDirectoryView.ThumbnailCardSize = 280;
		settings.DefaultDirectoryView.ThumbnailCardHeight = 202;
		settings.DefaultThisPcView.ThumbnailCardSize = 144;
		settings.DefaultThisPcView.ThumbnailCardHeight = 128;
		settings.FolderViewRules = [
			new FolderViewRuleModel {
				Id = "legacy-thispc",
				IsEnabled = true,
				Pattern = "此电脑",
				ApplyViewModeAndSize = true,
				ViewMode = ExplorerViewMode.Details,
				ThumbnailCardSize = 320,
				ThumbnailCardHeight = 320,
			},
		];

		// 此电脑仅受 DefaultThisPcView 控制，不受普通目录 280×202 或旧“此电脑”路径规则干扰
		ResolvedFolderViewProfile resolved = FolderViewProfileService.Instance.ResolveProfile(ExplorerLocation.ThisPc, settings);
		Assert.Null(resolved.MatchedRule);
		Assert.Equal(144, resolved.ThumbnailCardSize);
		Assert.Equal(128, resolved.ThumbnailCardHeight);

		Exception? staError = null;
		Thread sta = new(() => {
			try {
				using MainWindowViewModel vm = new();
				int savedDirW = AppSettingsService.Instance.Model.DefaultDirectoryView.ThumbnailCardSize;
				int savedDirH = AppSettingsService.Instance.Model.DefaultDirectoryView.ThumbnailCardHeight;
				int savedPcW = AppSettingsService.Instance.Model.DefaultThisPcView.ThumbnailCardSize;
				int savedPcH = AppSettingsService.Instance.Model.DefaultThisPcView.ThumbnailCardHeight;
				try {
					AppSettingsService.Instance.Model.DefaultDirectoryView.ThumbnailCardSize = 280;
					AppSettingsService.Instance.Model.DefaultDirectoryView.ThumbnailCardHeight = 202;
					AppSettingsService.Instance.Model.DefaultThisPcView.ThumbnailCardSize = 152;
					AppSettingsService.Instance.Model.DefaultThisPcView.ThumbnailCardHeight = 132;

					vm.SetViewMode(ExplorerViewMode.Thumbnails);
					Assert.Equal(152, vm.ThumbnailCardSize);
					Assert.Equal(132, vm.ThumbnailCardHeight);

					Button anchor = new();
					ContextMenu viewMenu = ExplorerContextMenuBuilder.BuildTopToolbarViewMenu(anchor, vm);
					List<string> viewHeaders = ExtractMenuItemHeaders(viewMenu.Items);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.ViewMenu_CardSize, viewHeaders);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_GroupBy, viewHeaders);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_SortBy, viewHeaders);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.FolderRuleMenu_SaveRule, viewHeaders);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.FolderRuleMenu_SetThisPcDefault, viewHeaders);

					ContextMenu rulesMenu = ExplorerContextMenuBuilder.BuildTopToolbarFolderViewRulesMenu(anchor, vm);
					List<string> ruleHeaders = ExtractMenuItemHeaders(rulesMenu.Items);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.FolderRuleMenu_SetThisPcDefault, ruleHeaders);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.FolderRuleMenu_ManageRules, ruleHeaders);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.FolderRuleMenu_SaveRule, ruleHeaders);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.FolderRuleMenu_UpdateRule, ruleHeaders);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.FolderRuleMenu_EditRule, ruleHeaders);
					Assert.DoesNotContain("自动匹配视图规则", ruleHeaders);
				} finally {
					AppSettingsService.Instance.Model.DefaultDirectoryView.ThumbnailCardSize = savedDirW;
					AppSettingsService.Instance.Model.DefaultDirectoryView.ThumbnailCardHeight = savedDirH;
					AppSettingsService.Instance.Model.DefaultThisPcView.ThumbnailCardSize = savedPcW;
					AppSettingsService.Instance.Model.DefaultThisPcView.ThumbnailCardHeight = savedPcH;
				}
			} catch (Exception ex) {
				staError = ex;
			}
		});
		sta.SetApartmentState(ApartmentState.STA);
		sta.Start();
		sta.Join();
		if (staError is not null) {
			throw staError;
		}
	}

	[Fact]
	public void SaveRule_AutoEnablesMasterSwitch_DefaultsAutoSaveTrue_AndPersistsWaterfallAndStretch() {
		AppSettingsModel settings = AppSettingsModel.CreateWithDefaults();
		settings.DefaultDirectoryView.ViewMode = ExplorerViewMode.Details;
		settings.DefaultDirectoryView.WaterfallOrientation = WaterfallOrientation.Horizontal;
		settings.DefaultDirectoryView.WaterfallLabelMode = WaterfallLabelMode.HoverOverlay;
		settings.DefaultDirectoryView.ThumbnailStretchMode = ThumbnailStretchMode.UniformToFill;

		ExplorerLocation loc = ExplorerLocation.FromLocalPath(@"C:\TestRule\Gallery");
		CurrentFolderViewSnapshot snap = new(
			ViewMode: ExplorerViewMode.Waterfall,
			ListFontSize: 14,
			ThumbnailCardSize: 220,
			SortOptions: new FileSortOptions(FileSortColumn.ModifiedTime, Ascending: false, FoldersFirst: true),
			GroupOptions: FileGroupOptions.None,
			Columns: [],
			VisualFilter: "png",
			ThumbnailCardHeight: 160,
			WaterfallBaseSize: 260,
			WaterfallOrientation: WaterfallOrientation.Vertical,
			WaterfallLabelMode: WaterfallLabelMode.AlwaysBottom,
			ThumbnailStretchMode: ThumbnailStretchMode.Uniform
		);

		FolderViewRuleModel saved = FolderViewProfileService.Instance.SaveOrUpdateRuleForLocation(loc, in snap, settingsOverride: settings);
		Assert.True(saved.AutoSaveChanges);
		Assert.Equal(WaterfallOrientation.Vertical, saved.WaterfallOrientation);
		Assert.Equal(WaterfallLabelMode.AlwaysBottom, saved.WaterfallLabelMode);
		Assert.Equal(ThumbnailStretchMode.Uniform, saved.ThumbnailStretchMode);
		Assert.True(saved.ApplyVisualFilter);
		Assert.Equal("png", saved.VisualFilter);

		// 再次手动保存但清空过滤词，且保留用户手工关闭的 AutoSaveChanges / 开启的 IncludeSubfolders
		saved.AutoSaveChanges = false;
		saved.IncludeSubfolders = true;
		CurrentFolderViewSnapshot clearedFilterSnap = snap with { VisualFilter = "", WaterfallBaseSize = 320 };
		FolderViewRuleModel updated = FolderViewProfileService.Instance.SaveOrUpdateRuleForLocation(loc, in clearedFilterSnap, settingsOverride: settings);
		Assert.False(updated.AutoSaveChanges);
		Assert.True(updated.IncludeSubfolders);
		Assert.False(updated.ApplyVisualFilter);
		Assert.Equal(string.Empty, updated.VisualFilter);
		Assert.Equal(320, updated.WaterfallBaseSize);

		// 开启 AutoSaveChanges 后自动回写瀑布流方向、标签模式与填充模式
		updated.AutoSaveChanges = true;
		CurrentFolderViewSnapshot tweaked = clearedFilterSnap with {
			WaterfallBaseSize = 180,
			WaterfallOrientation = WaterfallOrientation.Horizontal,
			WaterfallLabelMode = WaterfallLabelMode.HoverOverlay,
			ThumbnailStretchMode = ThumbnailStretchMode.ScaleDown,
			VisualFilter = "jpg",
		};
		updated.ApplyVisualFilter = true;
		updated.VisualFilter = "old";
		Assert.True(FolderViewProfileService.Instance.TryAutoSaveMatchedRule(updated.Id, in tweaked, settings));
		ResolvedFolderViewProfile resolved = FolderViewProfileService.Instance.ResolveProfile(loc, settings);
		Assert.Equal(180, resolved.WaterfallBaseSize);
		Assert.Equal(WaterfallOrientation.Horizontal, resolved.WaterfallOrientation);
		Assert.Equal(WaterfallLabelMode.HoverOverlay, resolved.WaterfallLabelMode);
		Assert.Equal(ThumbnailStretchMode.ScaleDown, resolved.ThumbnailStretchMode);
		Assert.Equal("jpg", resolved.VisualFilter);

		// 在 AutoSaveChanges 下清空过滤词，应自动关闭 ApplyVisualFilter
		CurrentFolderViewSnapshot clearedAgain = tweaked with { VisualFilter = "   " };
		Assert.True(FolderViewProfileService.Instance.TryAutoSaveMatchedRule(updated.Id, in clearedAgain, settings));
		Assert.False(updated.ApplyVisualFilter);
		Assert.Equal(string.Empty, updated.VisualFilter);
	}

	[Fact]
	public void BranchViewRule_RoundTripsOptionsAndBranchColumns_AndNormalizesOnExit() {
		AppSettingsModel settings = AppSettingsModel.CreateWithDefaults();
		ExplorerLocation loc = ExplorerLocation.FromLocalPath(@"C:\TestRule\Branch");
		List<ColumnStateSnapshot> dirCols = [
			new ColumnStateSnapshot(DetailsColumnKind.Name, 210, true),
			new ColumnStateSnapshot(DetailsColumnKind.Size, 120, true),
		];
		List<ColumnStateSnapshot> branchCols = [
			new ColumnStateSnapshot(DetailsColumnKind.ParentPath, 300, true),
			new ColumnStateSnapshot(DetailsColumnKind.Name, 250, true),
			new ColumnStateSnapshot(DetailsColumnKind.FileVersion, 120, true),
		];

		CurrentFolderViewSnapshot branchSnap = new(
			ViewMode: ExplorerViewMode.Details,
			ListFontSize: 16,
			ThumbnailCardSize: 200,
			SortOptions: new FileSortOptions(FileSortColumn.ParentPath, Ascending: true, FoldersFirst: true),
			GroupOptions: FileGroupOptions.CreateDefaultFor(FileGroupBy.ParentDirectory),
			Columns: dirCols,
			WaterfallBaseSize: 200,
			IsBranchViewActive: true,
			BranchIncludeFolders: false,
			BranchMaxDepth: 2,
			BranchIncludeArchives: true,
			BranchColumns: branchCols
		);

		FolderViewRuleModel rule = FolderViewProfileService.Instance.SaveOrUpdateRuleForLocation(loc, in branchSnap, settingsOverride: settings);
		Assert.True(rule.ApplyBranchView);
		Assert.True(rule.EnableBranchView);
		Assert.False(rule.BranchIncludeFolders);
		Assert.Equal(2, rule.BranchMaxDepth);
		Assert.True(rule.BranchIncludeArchives);
		Assert.Equal(3, rule.BranchColumns.Count);

		ResolvedFolderViewProfile resolved = FolderViewProfileService.Instance.ResolveProfile(loc, settings);
		Assert.True(resolved.EnableBranchView);
		Assert.False(resolved.BranchIncludeFolders);
		Assert.Equal(2, resolved.BranchMaxDepth);
		Assert.True(resolved.BranchIncludeArchives);
		Assert.Equal(3, resolved.BranchColumns.Count);
		Assert.Equal(300, resolved.BranchColumns[0].Width);

		// DetailsColumnLayout 应用 BranchColumns 不污染常规列
		DetailsColumnLayout layout = new();
		layout.ApplySnapshots(dirCols, null, null, branchCols);
		layout.SetColumnMode(DetailsColumnMode.BranchView);
		Assert.Equal(300, layout.VisibleColumns[0].Width);
		layout.SetColumnMode(DetailsColumnMode.NormalDirectory);
		Assert.Equal(210, layout.VisibleColumns[0].Width);

		// 退出展开视图后再次保存，应关闭 EnableBranchView 并将 ParentPath/ParentDirectory 归一化
		CurrentFolderViewSnapshot normalSnap = branchSnap with {
			IsBranchViewActive = false,
			Columns = dirCols,
		};
		FolderViewRuleModel exited = FolderViewProfileService.Instance.SaveOrUpdateRuleForLocation(loc, in normalSnap, settingsOverride: settings);
		Assert.False(exited.EnableBranchView);
		Assert.Equal(FileSortColumn.Name, exited.SortColumn);
		Assert.Equal(FileGroupBy.None, exited.GroupBy);
	}

	[Fact]
	public void FolderViewRuleDialogViewModel_PreservesExtendedSortGroupWaterfallAndBranchFields() {
		Exception? staError = null;
		Thread sta = new(() => {
			try {
				FolderViewRuleModel existing = new() {
					Id = "dlg-roundtrip",
					IsEnabled = true,
					Name = "全字段规则",
					Pattern = @"C:\TestRule\AllFields",
					IncludeSubfolders = true,
					AutoSaveChanges = true,
					ApplyViewModeAndSize = true,
					ViewMode = ExplorerViewMode.Waterfall,
					WaterfallBaseSize = 260,
					WaterfallOrientation = WaterfallOrientation.Vertical,
					WaterfallLabelMode = WaterfallLabelMode.AlwaysBottom,
					ThumbnailStretchMode = ThumbnailStretchMode.Uniform,
					ApplySortAndGroup = true,
					SortColumn = FileSortColumn.ParentPath,
					SortAscending = false,
					GroupBy = FileGroupBy.ParentDirectory,
					GroupAscending = true,
					ApplyColumnLayout = true,
					Columns = [new ColumnStateSnapshot(DetailsColumnKind.Name, 240, true)],
					BranchColumns = [new ColumnStateSnapshot(DetailsColumnKind.ParentPath, 310, true)],
					ApplyVisualFilter = true,
					VisualFilter = ".webp",
					ApplyBranchView = true,
					EnableBranchView = true,
					BranchIncludeFolders = false,
					BranchMaxDepth = 3,
					BranchIncludeArchives = true,
				};

				FolderViewRuleDialogParameter param = new(
					EditKind: FolderViewEditKind.CustomRule,
					ExistingRule: existing
				);
				FolderViewRuleDialogViewModel vm = new();
				((SimpleFileExplorer.Framework.Mvvm.ISupportParameter)vm).Parameter = param;
				System.Reflection.MethodInfo? onInitialized = typeof(FolderViewRuleDialogViewModel)
					.GetMethod("OnInitialized", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
				Assert.NotNull(onInitialized);
				_ = onInitialized!.Invoke(vm, null);

				Assert.Equal(FileSortColumn.ParentPath, vm.SelectedSortColumn);
				Assert.Equal(FileGroupBy.ParentDirectory, vm.SelectedGroupBy);
				Assert.True(vm.ApplyBranchView);
				Assert.True(vm.EnableBranchView);
				Assert.False(vm.BranchIncludeFolders);
				Assert.Equal(3, vm.SelectedBranchMaxDepth);
				Assert.True(vm.BranchIncludeArchives);

				// 验证 Validate 与 OnConfirmed 写出完整字段（通过反射调用受保护方法避免弹模态窗）
				System.Reflection.MethodInfo? validate = typeof(FolderViewRuleDialogViewModel)
					.GetMethod("Validate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
				Assert.NotNull(validate);
				object?[] validateArgs = [string.Empty];
				Assert.True((bool)validate!.Invoke(vm, validateArgs)!);

				System.Reflection.MethodInfo? onConfirmed = typeof(FolderViewRuleDialogViewModel)
					.GetMethod("OnConfirmed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
				Assert.NotNull(onConfirmed);
				bool ok = (bool)onConfirmed!.Invoke(vm, null)!;
				Assert.True(ok);
				Assert.NotNull(param.ResultRule);

				FolderViewRuleModel result = param.ResultRule!;
				Assert.Equal(FileSortColumn.ParentPath, result.SortColumn);
				Assert.Equal(FileGroupBy.ParentDirectory, result.GroupBy);
				Assert.Equal(WaterfallOrientation.Vertical, result.WaterfallOrientation);
				Assert.Equal(WaterfallLabelMode.AlwaysBottom, result.WaterfallLabelMode);
				Assert.Equal(ThumbnailStretchMode.Uniform, result.ThumbnailStretchMode);
				Assert.True(result.ApplyBranchView);
				Assert.True(result.EnableBranchView);
				Assert.False(result.BranchIncludeFolders);
				Assert.Equal(3, result.BranchMaxDepth);
				Assert.True(result.BranchIncludeArchives);
				Assert.Single(result.BranchColumns);
				Assert.Equal(310, result.BranchColumns[0].Width);
			} catch (Exception ex) {
				staError = ex;
			}
		});
		sta.SetApartmentState(ApartmentState.STA);
		sta.Start();
		sta.Join();
		if (staError is not null) {
			throw staError;
		}
	}

	[Fact]
	public void CloseAndRestoreTab_PreservesWaterfallStretchColumnsBranchAndRuleId() {
		Exception? staError = null;
		Thread sta = new(() => {
			try {
				using MainWindowViewModel vm = new();
				ExplorerLocation targetLoc = ExplorerLocation.FromLocalPath(@"C:\TestRule\RestoreTabWf");
				List<FolderViewRuleModel> savedRules = [.. AppSettingsService.Instance.Model.FolderViewRules];
				try {
					FolderViewRuleModel rule = new() {
						Id = "restore-wf-rule",
						IsEnabled = true,
						Name = "RestoreWF",
						Pattern = targetLoc.Path,
						AutoSaveChanges = true,
						ApplyViewModeAndSize = true,
						ViewMode = ExplorerViewMode.Waterfall,
						WaterfallBaseSize = 140,
						WaterfallOrientation = WaterfallOrientation.Vertical,
						WaterfallLabelMode = WaterfallLabelMode.AlwaysBottom,
						ThumbnailStretchMode = ThumbnailStretchMode.Uniform,
						ApplyColumnLayout = true,
						Columns = [new ColumnStateSnapshot(DetailsColumnKind.Name, 315, true)],
					};
					AppSettingsService.Instance.Model.FolderViewRules = [rule];

					ExplorerTabViewModel tab = vm.OpenNewTab(targetLoc, activate: true);
					tab.ViewMode = ExplorerViewMode.Waterfall;
					tab.WaterfallBaseSize = 140;
					tab.WaterfallOrientation = WaterfallOrientation.Vertical;
					tab.WaterfallLabelMode = WaterfallLabelMode.AlwaysBottom;
					tab.ThumbnailStretchMode = ThumbnailStretchMode.Uniform;
					tab.DirectoryColumnSnapshots = [new ColumnStateSnapshot(DetailsColumnKind.Name, 315, true)];
					tab.MatchedFolderViewRuleId = rule.Id;
					tab.MatchedFolderViewRuleTitle = rule.Name;
					tab.FilterOrSearchQuery = "png";

					vm.CloseTab(tab);
					ExplorerTabViewModel? restored = vm.RestoreLastClosedTab();
					Assert.NotNull(restored);
					Assert.Equal(ExplorerViewMode.Waterfall, restored!.ViewMode);
					Assert.Equal(140, restored.WaterfallBaseSize);
					Assert.Equal(WaterfallOrientation.Vertical, restored.WaterfallOrientation);
					Assert.Equal(WaterfallLabelMode.AlwaysBottom, restored.WaterfallLabelMode);
					Assert.Equal(ThumbnailStretchMode.Uniform, restored.ThumbnailStretchMode);
					Assert.Equal(rule.Id, restored.MatchedFolderViewRuleId);
					Assert.Single(restored.DirectoryColumnSnapshots);
					Assert.Equal(315, restored.DirectoryColumnSnapshots[0].Width);
					Assert.Equal("png", restored.FilterOrSearchQuery);
				} finally {
					AppSettingsService.Instance.Model.FolderViewRules = savedRules;
				}
			} catch (Exception ex) {
				staError = ex;
			}
		});
		sta.SetApartmentState(ApartmentState.STA);
		sta.Start();
		sta.Join();
		if (staError is not null) {
			throw staError;
		}
	}

	[Fact]
	public void FolderViewRule_SubfoldersOnlyScopeAndTrailingWildcard_ExcludeParentFolderAndKeepLegacyCompat() {
		AppSettingsModel settings = AppSettingsModel.CreateWithDefaults();
		settings.DefaultDirectoryView.ViewMode = ExplorerViewMode.Details;

		// 1) 三态范围：SubfoldersOnly —— F:\Collection 自身走默认布局，所有子目录命中缩略图规则
		FolderViewRuleModel subOnlyRule = new() {
			Id = "r_sub_only",
			Pattern = @"F:\Collection",
			MatchScope = FolderRuleMatchScope.SubfoldersOnly,
			AutoSaveChanges = true,
			ApplyViewModeAndSize = true,
			ViewMode = ExplorerViewMode.Thumbnails,
			ThumbnailCardSize = 280,
			ThumbnailCardHeight = 202,
			ApplySortAndGroup = true,
			SortColumn = FileSortColumn.CreatedTime,
			SortAscending = false,
		};
		settings.FolderViewRules = [subOnlyRule];

		ResolvedFolderViewProfile parentProfile = FolderViewProfileService.Instance.ResolveProfile(
			ExplorerLocation.FromLocalPath(@"F:\Collection"),
			settings
		);
		Assert.Null(parentProfile.MatchedRule);
		Assert.Equal(ExplorerViewMode.Details, parentProfile.ViewMode);

		ResolvedFolderViewProfile child1Profile = FolderViewProfileService.Instance.ResolveProfile(
			ExplorerLocation.FromLocalPath(@"F:\Collection\VRChat"),
			settings
		);
		Assert.Equal("r_sub_only", child1Profile.MatchedRule?.Id);
		Assert.Equal(ExplorerViewMode.Thumbnails, child1Profile.ViewMode);
		Assert.Equal(280, child1Profile.ThumbnailCardSize);

		ResolvedFolderViewProfile child2Profile = FolderViewProfileService.Instance.ResolveProfile(
			ExplorerLocation.FromLocalPath(@"F:\Collection\VRChat\Avatars"),
			settings
		);
		Assert.Equal("r_sub_only", child2Profile.MatchedRule?.Id);
		Assert.Equal(ExplorerViewMode.Thumbnails, child2Profile.ViewMode);

		// 2) 在 F:\Collection 自身点击“保存视图规则”时不得覆盖仅子目录规则，二者可独立共存
		CurrentFolderViewSnapshot parentSnap = new(
			ViewMode: ExplorerViewMode.Waterfall,
			ListFontSize: 14,
			ThumbnailCardSize: 208,
			SortOptions: FileSortOptions.Default,
			GroupOptions: FileGroupOptions.None,
			Columns: []
		);
		FolderViewRuleModel savedParentExact = FolderViewProfileService.Instance.SaveOrUpdateRuleForLocation(
			ExplorerLocation.FromLocalPath(@"F:\Collection"),
			in parentSnap,
			includeSubfolders: false,
			autoSaveChanges: true,
			settingsOverride: settings
		);
		Assert.NotEqual(subOnlyRule.Id, savedParentExact.Id);
		Assert.Equal(2, settings.FolderViewRules.Count);
		Assert.Equal(savedParentExact.Id, FolderViewProfileService.Instance.ResolveProfile(ExplorerLocation.FromLocalPath(@"F:\Collection"), settings).MatchedRule?.Id);
		Assert.Equal(subOnlyRule.Id, FolderViewProfileService.Instance.ResolveProfile(ExplorerLocation.FromLocalPath(@"F:\Collection\AI"), settings).MatchedRule?.Id);

		// 3) 尾部通配符 F:\Collection\* 与 F:\* 严格只匹配子目录，绝不再误命中父目录或盘符本身
		FolderViewRuleModel globSubRule = new() {
			Id = "r_glob_sub",
			Pattern = @"F:\Collection\*",
			ApplyViewModeAndSize = true,
			ViewMode = ExplorerViewMode.Thumbnails,
			ThumbnailCardSize = 208,
		};
		FolderViewRuleModel driveGlobRule = new() {
			Id = "r_drive_glob",
			Pattern = @"G:\*",
			ApplyViewModeAndSize = true,
			ViewMode = ExplorerViewMode.Waterfall,
		};
		FolderViewRuleModel screenshotsRule = new() {
			Id = "r_shots",
			Pattern = @"*\Screenshots*",
			ApplyViewModeAndSize = true,
			ViewMode = ExplorerViewMode.Thumbnails,
		};
		settings.FolderViewRules = [globSubRule, driveGlobRule, screenshotsRule];

		Assert.Null(FolderViewProfileService.Instance.ResolveProfile(ExplorerLocation.FromLocalPath(@"F:\Collection"), settings).MatchedRule);
		Assert.Equal("r_glob_sub", FolderViewProfileService.Instance.ResolveProfile(ExplorerLocation.FromLocalPath(@"F:\Collection\AI"), settings).MatchedRule?.Id);
		Assert.Equal("r_glob_sub", FolderViewProfileService.Instance.ResolveProfile(ExplorerLocation.FromLocalPath(@"F:\Collection\AI\Sub"), settings).MatchedRule?.Id);

		Assert.Null(FolderViewProfileService.Instance.ResolveProfile(ExplorerLocation.FromLocalPath(@"G:\"), settings).MatchedRule);
		Assert.Equal("r_drive_glob", FolderViewProfileService.Instance.ResolveProfile(ExplorerLocation.FromLocalPath(@"G:\Media"), settings).MatchedRule?.Id);

		Assert.Equal("r_shots", FolderViewProfileService.Instance.ResolveProfile(ExplorerLocation.FromLocalPath(@"C:\Users\Screenshots"), settings).MatchedRule?.Id);
		Assert.Equal("r_shots", FolderViewProfileService.Instance.ResolveProfile(ExplorerLocation.FromLocalPath(@"C:\Users\Screenshots_2026"), settings).MatchedRule?.Id);

		// 4) JSON 反序列化兼容：旧配置仅含 IncludeSubfolders 时正确映射，新配置任意字段顺序均保持 SubfoldersOnly
		FolderViewRuleModel? legacySub = System.Text.Json.JsonSerializer.Deserialize<FolderViewRuleModel>(
			"""{"Pattern":"F:\\Collection","IncludeSubfolders":true}"""
		);
		Assert.NotNull(legacySub);
		Assert.Equal(FolderRuleMatchScope.ThisFolderAndSubfolders, legacySub!.MatchScope);
		Assert.True(legacySub.IncludeSubfolders);

		FolderViewRuleModel? orderA = System.Text.Json.JsonSerializer.Deserialize<FolderViewRuleModel>(
			"""{"Pattern":"F:\\Collection","IncludeSubfolders":true,"MatchScope":2}"""
		);
		FolderViewRuleModel? orderB = System.Text.Json.JsonSerializer.Deserialize<FolderViewRuleModel>(
			"""{"Pattern":"F:\\Collection","MatchScope":2,"IncludeSubfolders":true}"""
		);
		Assert.Equal(FolderRuleMatchScope.SubfoldersOnly, orderA!.MatchScope);
		Assert.Equal(FolderRuleMatchScope.SubfoldersOnly, orderB!.MatchScope);
		Assert.True(FolderViewProfileService.IsWildcardOrRegexPattern(@"F:\Collection\*"));
		Assert.True(FolderViewProfileService.IsWildcardOrRegexPattern(@"regex:^F:\\Collection\\.+"));
		Assert.False(FolderViewProfileService.IsWildcardOrRegexPattern(@"F:\Collection"));
	}

	[Fact]
	public void FolderViewRuleDialog_SwitchingViewModeToWaterfall_SelectsValidSizeItemInComboBox() {
		Exception? staError = null;
		Thread sta = new(() => {
			try {
				FolderViewRuleDialogViewModel vm = new();
				FolderViewRuleModel existing = new() {
					Id = "r_test_wf",
					Pattern = @"F:\Collection",
					ViewMode = ExplorerViewMode.Thumbnails,
					ThumbnailCardSize = 280,
					ThumbnailCardHeight = 202,
					WaterfallBaseSize = 200,
					ListFontSize = 14,
				};
				FolderViewRuleDialogParameter param = new(
					EditKind: FolderViewEditKind.CustomRule,
					ExistingRule: existing
				);
				((SimpleFileExplorer.Framework.Mvvm.ISupportParameter)vm).Parameter = param;
				((SimpleFileExplorer.Framework.Mvvm.ISupportParentViewModel)vm).ParentViewModel = new object();

				ComboBox fontBox = new() {
					DataContext = vm,
					DisplayMemberPath = "Label",
					SelectedValuePath = "Value",
				};
				_ = fontBox.SetBinding(ItemsControl.ItemsSourceProperty, new System.Windows.Data.Binding(nameof(FolderViewRuleDialogViewModel.FontSizeOptions)));
				_ = fontBox.SetBinding(System.Windows.Controls.Primitives.Selector.SelectedValueProperty, new System.Windows.Data.Binding(nameof(FolderViewRuleDialogViewModel.SelectedListFontSize)));
				_ = fontBox.SetBinding(UIElement.VisibilityProperty, new System.Windows.Data.Binding(nameof(FolderViewRuleDialogViewModel.DetailsSizeVisibility)));

				ComboBox thumbBox = new() {
					DataContext = vm,
					DisplayMemberPath = "Label",
					SelectedValuePath = "Value",
				};
				_ = thumbBox.SetBinding(ItemsControl.ItemsSourceProperty, new System.Windows.Data.Binding(nameof(FolderViewRuleDialogViewModel.ThumbnailSizeOptions)));
				_ = thumbBox.SetBinding(System.Windows.Controls.Primitives.Selector.SelectedValueProperty, new System.Windows.Data.Binding(nameof(FolderViewRuleDialogViewModel.SelectedThumbnailSizeKey)));
				_ = thumbBox.SetBinding(UIElement.VisibilityProperty, new System.Windows.Data.Binding(nameof(FolderViewRuleDialogViewModel.ThumbnailsSizeVisibility)));

				ComboBox wfBox = new() {
					DataContext = vm,
					DisplayMemberPath = "Label",
					SelectedValuePath = "Value",
				};
				_ = wfBox.SetBinding(ItemsControl.ItemsSourceProperty, new System.Windows.Data.Binding(nameof(FolderViewRuleDialogViewModel.WaterfallSizeOptions)));
				_ = wfBox.SetBinding(System.Windows.Controls.Primitives.Selector.SelectedValueProperty, new System.Windows.Data.Binding(nameof(FolderViewRuleDialogViewModel.SelectedWaterfallBaseSize)));
				_ = wfBox.SetBinding(UIElement.VisibilityProperty, new System.Windows.Data.Binding(nameof(FolderViewRuleDialogViewModel.WaterfallSizeVisibility)));

				Assert.Equal(Visibility.Visible, thumbBox.Visibility);
				Assert.Equal(Visibility.Collapsed, wfBox.Visibility);
				Assert.Equal("280|202", thumbBox.SelectedValue);
				Assert.True(thumbBox.SelectedIndex >= 0);

				// 切换为瀑布流：独立尺寸下拉框立刻可见且已选中 200 px 标准项，SelectedIndex >= 0 绝不空白
				vm.SelectedViewMode = ExplorerViewMode.Waterfall;
				Assert.Equal(Visibility.Visible, wfBox.Visibility);
				Assert.Equal(Visibility.Collapsed, thumbBox.Visibility);
				Assert.Equal(200, wfBox.SelectedValue);
				Assert.NotNull(wfBox.SelectedItem);
				Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Settings_Choice_Wf200, ((SettingChoiceItem<int>)wfBox.SelectedItem!).Label);
				Assert.True(wfBox.SelectedIndex >= 0);

				// 修改瀑布流为 320 px 后切回详细信息、再切回瀑布流与缩略图，均保持有效选中且不互相覆盖
				wfBox.SelectedIndex = 4; // 320 px 宽大
				Assert.Equal(320, vm.SelectedWaterfallBaseSize);

				vm.SelectedViewMode = ExplorerViewMode.Details;
				Assert.Equal(Visibility.Visible, fontBox.Visibility);
				Assert.Equal(14, fontBox.SelectedValue);
				Assert.True(fontBox.SelectedIndex >= 0);

				vm.SelectedViewMode = ExplorerViewMode.Waterfall;
				Assert.Equal(Visibility.Visible, wfBox.Visibility);
				Assert.Equal(320, wfBox.SelectedValue);
				Assert.True(wfBox.SelectedIndex >= 0);

				vm.SelectedViewMode = ExplorerViewMode.Thumbnails;
				Assert.Equal(Visibility.Visible, thumbBox.Visibility);
				Assert.Equal("280|202", thumbBox.SelectedValue);
				Assert.True(thumbBox.SelectedIndex >= 0);
			} catch (Exception ex) {
				staError = ex;
			}
		});
		sta.SetApartmentState(ApartmentState.STA);
		sta.Start();
		sta.Join();
		if (staError is not null) {
			throw staError;
		}
	}

	[Fact]
	public void TopToolbarViewMenu_OmitsSortAndGroup_AndPlacesGenerateThumbnailsLastAfterSeparator() {
		string tempDir = Path.Combine(Path.GetTempPath(), $"sfe_viewmenu_{Guid.NewGuid():N}");
		Directory.CreateDirectory(tempDir);
		try {
			Exception? staError = null;
			Thread sta = new(() => {
				try {
					using MainWindowViewModel vm = new();
					ExplorerTabViewModel tab = vm.OpenNewTab(ExplorerLocation.FromLocalPath(tempDir), activate: true);
					Assert.Equal(LocationKind.LocalPath, tab.CurrentLocation.Kind);

					Button anchor = new();
					ContextMenu viewMenu = ExplorerContextMenuBuilder.BuildTopToolbarViewMenu(anchor, vm);
					List<string> headers = ExtractMenuItemHeaders(viewMenu.Items);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_GroupBy, headers);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_SortBy, headers);

					int count = viewMenu.Items.Count;
					Assert.True(count >= 3);
					MenuItem lastItem = Assert.IsType<MenuItem>(viewMenu.Items[count - 1]);
					Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Ctx_GenerateAllThumbnails, ExtractSingleHeader(lastItem));
					_ = Assert.IsType<Separator>(viewMenu.Items[count - 2]);
					MenuItem beforeSepItem = Assert.IsType<MenuItem>(viewMenu.Items[count - 3]);
					Assert.Equal(SimpleFileExplorer.Strings.AppStrings.ViewMenu_ThumbWaterfallSettings, ExtractSingleHeader(beforeSepItem));
				} catch (Exception ex) {
					staError = ex;
				}
			});
			sta.SetApartmentState(ApartmentState.STA);
			sta.Start();
			sta.Join();
			if (staError is not null) {
				throw staError;
			}
		} finally {
			try {
				Directory.Delete(tempDir, recursive: true);
			} catch {
			}
		}
	}

	[Fact]
	public void MenuShortcutHints_ReflectCustomShortcutOverridesDynamically() {
		Exception? staError = null;
		Thread sta = new(() => {
			Dictionary<string, ShortcutBindingModel> backup = new(
				AppSettingsService.Instance.Model.CustomShortcuts,
				StringComparer.Ordinal
			);
			try {
				AppSettingsService.Instance.Model.CustomShortcuts[ShortcutActionIds.ViewSaveFolderRule] = new ShortcutBindingModel { Primary = "Alt+Shift+V" };
				AppSettingsService.Instance.Model.CustomShortcuts[ShortcutActionIds.ViewRevertFolderRule] = new ShortcutBindingModel { Primary = "Alt+Shift+R" };
				AppSettingsService.Instance.Model.CustomShortcuts[ShortcutActionIds.ViewDetails] = new ShortcutBindingModel { Primary = "Alt+1" };
				AppSettingsService.Instance.Model.CustomShortcuts[ShortcutActionIds.FileRename] = new ShortcutBindingModel { Primary = "Ctrl+F2" };
				AppSettingsService.Instance.Model.CustomShortcuts[ShortcutActionIds.FileBatchRename] = new ShortcutBindingModel { Primary = "Ctrl+Shift+M" };
				KeyboardShortcutService.Instance.ReloadFromSettings();

				using MainWindowViewModel vm = new();
				Button anchor = new();

				ContextMenu viewMenu = ExplorerContextMenuBuilder.BuildTopToolbarViewMenu(anchor, vm);
				MenuItem? detailsItem = FindMenuItemByHeader(viewMenu.Items, SimpleFileExplorer.Strings.AppStrings.ViewMenu_DetailsTable);
				Assert.NotNull(detailsItem);
				Assert.Equal("Alt+1", detailsItem!.InputGestureText);

				ContextMenu rulesMenu = ExplorerContextMenuBuilder.BuildTopToolbarFolderViewRulesMenu(anchor, vm);
				MenuItem? saveRuleItem = FindMenuItemByHeader(rulesMenu.Items, SimpleFileExplorer.Strings.AppStrings.FolderRuleMenu_SetThisPcDefault);
				Assert.NotNull(saveRuleItem);
				Assert.Equal("Shift+Alt+V", saveRuleItem!.InputGestureText);

				MenuItem? revertRuleItem = FindMenuItemByHeader(rulesMenu.Items, SimpleFileExplorer.Strings.AppStrings.FolderRuleMenu_RevertDefault);
				Assert.NotNull(revertRuleItem);
				Assert.Equal("Shift+Alt+R", revertRuleItem!.InputGestureText);

				(string singleHeader, string singleGesture) = MainWindow.ResolveRenameOverflowMenuLabel(1);
				Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Shortcut_Title_FileRename, singleHeader);
				Assert.Equal("Ctrl+F2", singleGesture);

				(string multiHeader, string multiGesture) = MainWindow.ResolveRenameOverflowMenuLabel(3);
				Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Menu_BatchRenameEllipsis, multiHeader);
				Assert.Equal("Ctrl+Shift+M", multiGesture);
			} catch (Exception ex) {
				staError = ex;
			} finally {
				AppSettingsService.Instance.Model.CustomShortcuts = backup;
				KeyboardShortcutService.Instance.ReloadFromSettings();
			}
		});
		sta.SetApartmentState(ApartmentState.STA);
		sta.Start();
		sta.Join();
		if (staError is not null) {
			throw staError;
		}
	}

	private static string ExtractSingleHeader(MenuItem mi) =>
		mi.Header is TextBlock tb ? tb.Text : (mi.Header as string ?? string.Empty);

	private static List<string> ExtractMenuItemHeaders(ItemCollection items) {
		List<string> list = [];
		foreach (object item in items) {
			if (item is MenuItem mi) {
				if (mi.Header is TextBlock tb) {
					list.Add(tb.Text);
				} else if (mi.Header is string s) {
					list.Add(s);
				}
			}
		}
		return list;
	}

	private static MenuItem? FindMenuItemByHeader(ItemCollection items, string targetHeader) {
		foreach (object item in items) {
			if (item is MenuItem mi) {
				string? text = mi.Header is TextBlock tb ? tb.Text : mi.Header as string;
				if (string.Equals(text, targetHeader, StringComparison.Ordinal)) {
					return mi;
				}
			}
		}
		return null;
	}
}
