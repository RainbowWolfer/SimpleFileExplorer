using SimpleFileExplorer.Controls;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class VirtualizedWorkspaceTests {
	[Fact]
	public void FileSelectionModel_SupportsSingleCtrlShiftSelectAllAndMarqueeInvert() {
		FileSelectionModel sel = new();
		sel.Reset(newItemCount: 10, initialSelectedIndex: 0);

		Assert.Equal(1, sel.SelectedCount);
		Assert.True(sel.IsSelected(0));
		Assert.Equal(0, sel.FocusedIndex);

		// Shift 范围选 [0..4]
		sel.SelectRangeTo(4, keepExisting: false);
		Assert.Equal(5, sel.SelectedCount);
		for (int i = 0; i <= 4; i++) {
			Assert.True(sel.IsSelected(i));
		}

		// Ctrl 反选第 2 项，再追加第 8 项
		sel.ToggleAt(2);
		sel.ToggleAt(8);
		Assert.Equal(5, sel.SelectedCount);
		Assert.False(sel.IsSelected(2));
		Assert.True(sel.IsSelected(8));

		// 按住 Ctrl 虚线框选 [1..3]：在快照基础上翻转（1: T->F, 2: F->T, 3: T->F）
		bool[] baseline = sel.CaptureBaselineSnapshot();
		sel.ApplyMarqueeRange(1, 3, invertBaseline: true, baseline, focusCandidateIndex: 3);
		Assert.True(sel.IsSelected(0));
		Assert.False(sel.IsSelected(1));
		Assert.True(sel.IsSelected(2));
		Assert.False(sel.IsSelected(3));
		Assert.True(sel.IsSelected(4));
		Assert.True(sel.IsSelected(8));
		Assert.Equal(3, sel.FocusedIndex);

		// 无修饰键虚线框选 [6..7]：直接替换
		sel.ApplyMarqueeRange(6, 7, invertBaseline: false, [], focusCandidateIndex: 7);
		Assert.Equal(2, sel.SelectedCount);
		Assert.True(sel.IsSelected(6));
		Assert.True(sel.IsSelected(7));

		// Ctrl+A 全选与 Esc 清空
		sel.SelectAll();
		Assert.Equal(10, sel.SelectedCount);
		sel.ClearSelection();
		Assert.Equal(0, sel.SelectedCount);
	}

	[Fact]
	public void FileSelectionModel_PreservesSelectedPathsAndComputesStatsAcrossReSort() {
		DateTime now = DateTime.Now;
		FileEntry[] beforeSort = [
			new("DirA", @"D:\DirA", string.Empty, FileEntryKind.Directory, FileAttributes.Directory, -1, now, now),
			new("a.txt", @"D:\a.txt", ".txt", FileEntryKind.File, FileAttributes.Normal, 1024, now, now),
			new("b.txt", @"D:\b.txt", ".txt", FileEntryKind.File, FileAttributes.Normal, 4096, now, now),
		];

		FileSelectionModel sel = new();
		sel.Reset(beforeSort.Length);
		sel.SelectSingle(0);
		sel.ToggleAt(2); // 选中 DirA 与 b.txt

		FileSelectionStats stats = sel.ComputeStats(beforeSort);
		Assert.Equal(2, stats.SelectedCount);
		Assert.Equal(1, stats.SelectedDirectoryCount);
		Assert.Equal(1, stats.SelectedFileCount);
		Assert.Equal(4096, stats.TotalSelectedFileBytes);

		HashSet<string> savedPaths = sel.CaptureSelectedPaths(beforeSort, out string? focusedPath);

		// 模拟按大小降序重排（文件夹仍置顶，文件顺序变为 b.txt, a.txt）
		FileEntry[] afterSort = [
			beforeSort[0],
			beforeSort[2],
			beforeSort[1],
		];

		sel.RestoreByPaths(afterSort, savedPaths, focusedPath);
		Assert.Equal(2, sel.SelectedCount);
		Assert.True(sel.IsSelected(0)); // DirA
		Assert.True(sel.IsSelected(1)); // b.txt (现位于索引 1)
		Assert.False(sel.IsSelected(2)); // a.txt
		Assert.Equal(1, sel.FocusedIndex);
	}

	[Fact]
	public void DetailsColumnLayout_MaintainsSeparateDirectoryAndThisPcModes() {
		DetailsColumnLayout layout = new();
		Assert.False(layout.IsThisPcMode);
		Assert.Contains(layout.VisibleColumns, c => c.Kind == DetailsColumnKind.ModifiedTime);
		Assert.DoesNotContain(layout.VisibleColumns, c => c.Kind == DetailsColumnKind.DriveUsageBar);

		layout.SetColumnWidth(DetailsColumnKind.Name, 420.0);
		Assert.False(layout.ToggleColumnVisibility(DetailsColumnKind.Name)); // 名称列禁止隐藏
		Assert.True(layout.ToggleColumnVisibility(DetailsColumnKind.CreatedTime)); // 隐藏创建日期列

		// 切换到“此电脑”模式
		layout.SetMode(isThisPcMode: true);
		Assert.True(layout.IsThisPcMode);
		Assert.Contains(layout.VisibleColumns, c => c.Kind == DetailsColumnKind.DriveUsageBar);
		Assert.Contains(layout.VisibleColumns, c => c.Kind == DetailsColumnKind.DriveFreeSpace);

		// 切回普通目录模式，之前调过的列宽与显隐应完整保留
		layout.SetMode(isThisPcMode: false);
		Assert.DoesNotContain(layout.VisibleColumns, c => c.Kind == DetailsColumnKind.CreatedTime);
		Assert.Contains(layout.VisibleColumns, c => c.Kind == DetailsColumnKind.Name && Math.Abs(c.Width - 420.0) < 0.1);
	}

	[Fact]
	public async Task FolderTreeController_SyncsAndExpandsNestedTempPathCleanly() {
		string tempRoot = Path.Combine(Path.GetTempPath(), "SFE_Tree_" + Guid.NewGuid().ToString("N"));
		string nested = Path.Combine(tempRoot, "Level1", "Level2");
		_ = Directory.CreateDirectory(nested);

		try {
			FolderTreeController tree = new();
			await tree.InitializeDrivesAsync();

			ExplorerLocation target = ExplorerLocation.FromLocalPath(nested);
			await tree.SyncToLocationAsync(target);

			Assert.NotNull(tree.SelectedNode);
			Assert.Equal(target, tree.SelectedNode!.Location);
			Assert.Equal("Level2", tree.SelectedNode.Title);
			Assert.Contains(tree.VisibleNodes, n => ReferenceEquals(n, tree.SelectedNode));
		} finally {
			try {
				Directory.Delete(tempRoot, recursive: true);
			} catch {
			}
		}
	}

	[Fact]
	public void ExplorerDetailsView_RowHighlightBoundsAndCellContentHitTestWorkAccurately() {
		Exception? staFailure = null;
		Thread sta = new(() => {
			try {
				DetailsColumnLayout layout = new();
				layout.SetMode(isThisPcMode: false);
				layout.SetColumnWidth(DetailsColumnKind.Name, 320.0);
				layout.SetColumnWidth(DetailsColumnKind.Type, 140.0);
				layout.SetColumnWidth(DetailsColumnKind.Size, 160.0);

				IReadOnlyList<DetailsColumnDefinition> cols = layout.VisibleColumns;
				double totalW = layout.TotalVisibleWidth;
				Assert.True(cols.Count >= 4);
				Assert.Equal(DetailsColumnKind.RowNumber, cols[0].Kind);
				Assert.Equal(cols[0].Width, ExplorerDetailsView.GetRowHighlightDocumentLeft(cols, totalW));

				ExplorerDetailsView view = new() {
					ColumnLayout = layout,
					RowFontSize = 14,
					Entries = [
						new FileEntry {
							Name = "QQ",
							FullPath = @"D:\QQ",
							Kind = FileEntryKind.Directory,
							SizeBytes = -1,
							ModifiedTime = new DateTime(2026, 1, 28, 1, 15, 54),
							CreatedTime = new DateTime(2023, 7, 16, 14, 35, 1),
						},
						new FileEntry {
							Name = "readme.txt",
							FullPath = @"D:\readme.txt",
							Extension = ".txt",
							Kind = FileEntryKind.File,
							SizeBytes = 2048,
							ModifiedTime = new DateTime(2026, 1, 28, 1, 15, 54),
							CreatedTime = new DateTime(2023, 7, 16, 14, 35, 1),
						},
					],
				};

				double rowNumW = cols[0].Width;
				double nameLeft = rowNumW;
				double nameRight = nameLeft + cols[1].Width;
				double typeLeft = nameRight;
				double typeRight = typeLeft + cols[2].Width;
				double sizeLeft = typeRight;
				double sizeRight = sizeLeft + cols[3].Width;

				// 1. 序列号列始终不算内容命中（触发框选）
				Assert.False(view.IsPointOnRowContent(0, rowNumW * 0.5));

				// 2. 名称列：图标区与短文件名 "QQ" 上命中内容，右侧空白区不命中内容（拖动时触发框选）
				Assert.True(view.IsPointOnRowContent(0, nameLeft + 14.0));
				Assert.True(view.IsPointOnRowContent(0, nameLeft + 34.0));
				Assert.False(view.IsPointOnRowContent(0, nameRight - 24.0));

				// 3. 类型列：文字 "文件夹" 上命中，右侧空白区不命中
				Assert.True(view.IsPointOnRowContent(0, typeLeft + 16.0));
				Assert.False(view.IsPointOnRowContent(0, typeRight - 14.0));

				// 4. 大小列：无大小缓存的目录空白格不命中；文件行左半空白不命中、右对齐数值区命中
				Assert.False(view.IsPointOnRowContent(0, sizeLeft + 80.0));
				Assert.False(view.IsPointOnRowContent(1, sizeLeft + 12.0));
				Assert.True(view.IsPointOnRowContent(1, sizeRight - 24.0));

				// 5. 列尾右侧空白区不命中内容
				Assert.False(view.IsPointOnRowContent(0, totalW + 24.0));

				// 6. 隐藏行号列后高亮左边界回到 0
				Assert.True(layout.ToggleColumnVisibility(DetailsColumnKind.RowNumber));
				Assert.Equal(0.0, ExplorerDetailsView.GetRowHighlightDocumentLeft(layout.VisibleColumns, layout.TotalVisibleWidth));

				// 7. 行内拖拽决策：未选中行非文字区 → 框选；已选中行非文字区 → 拖拽项；文字/图标区 → 拖拽项；Ctrl+非文字区 → 框选/切换
				Assert.True(ExplorerDetailsView.ShouldStartMarqueeOnRowMouseDown(hitRowContent: false, wasRowAlreadySelected: false, ctrlHeld: false));
				Assert.False(ExplorerDetailsView.ShouldStartMarqueeOnRowMouseDown(hitRowContent: false, wasRowAlreadySelected: true, ctrlHeld: false));
				Assert.False(ExplorerDetailsView.ShouldStartMarqueeOnRowMouseDown(hitRowContent: true, wasRowAlreadySelected: false, ctrlHeld: false));
				Assert.False(ExplorerDetailsView.ShouldStartMarqueeOnRowMouseDown(hitRowContent: true, wasRowAlreadySelected: true, ctrlHeld: false));
				Assert.True(ExplorerDetailsView.ShouldStartMarqueeOnRowMouseDown(hitRowContent: false, wasRowAlreadySelected: true, ctrlHeld: true));
			} catch (Exception ex) {
				staFailure = ex;
			}
		});
		sta.SetApartmentState(ApartmentState.STA);
		sta.Start();
		Assert.True(sta.Join(TimeSpan.FromSeconds(8)), "ExplorerDetailsView 行高亮与内容命中测试超时");
		if (staFailure is not null) {
			throw new InvalidOperationException("ExplorerDetailsView 行高亮与内容命中测试失败", staFailure);
		}
	}
}
