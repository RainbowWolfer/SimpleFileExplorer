using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using SimpleFileExplorer.Views;
using SimpleFileExplorer.Views.Dialogs;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class RecycleBinSpacingAndThumbnailCacheTests {
	[Fact]
	public async Task RecycleBinService_ParsesDollarIV1AndV2AndRestoresWithConflictProtection() {
		string sandbox = Path.Combine(Path.GetTempPath(), $"SfeRecycleTest_{Guid.NewGuid():N}");
		string fakeSidFolder = Path.Combine(sandbox, "FakeRecycleSid");
		string origFolder = Path.Combine(sandbox, "OriginalWork");
		_ = Directory.CreateDirectory(fakeSidFolder);
		_ = Directory.CreateDirectory(origFolder);

		try {
			// 1. 验证 Windows 10/11 $I v2 变长路径二进制头解析与扫描还原
			string origFile1 = Path.Combine(origFolder, "report.md");
			DateTime deletedUtc = new(2026, 12, 27, 8, 30, 0, DateTimeKind.Utc);
			string backingR1 = Path.Combine(fakeSidFolder, "$R112233.md");
			string headerI1 = Path.Combine(fakeSidFolder, "$I112233.md");
			File.WriteAllText(backingR1, "# Hello Recycle", Encoding.UTF8);
			WriteDollarIV2Header(headerI1, originalSize: 15L, deletedUtc, origFile1);

			// 2. 验证 Windows Vista/7 $I v1 固定 520B 路径头解析
			string origFile2 = Path.Combine(origFolder, "legacy.txt");
			byte[] v1Bytes = BuildDollarIV1Bytes(originalSize: 128L, deletedUtc, origFile2);
			Assert.True(RecycleBinService.TryParseDollarIHeader(v1Bytes, out long v1Size, out _, out string v1Path));
			Assert.Equal(128L, v1Size);
			Assert.Equal(origFile2, v1Path);

			// 3. 扫描模拟 SID 回收站目录
			List<FileEntry> scanned = [];
			Dictionary<string, RecycleBinEntryMetadata> map = new(StringComparer.OrdinalIgnoreCase);
			int dirCount = 0;
			int fileCount = 0;
			long totalBytes = 0;
			RecycleBinService.ScanSingleSidRecycleFolder(fakeSidFolder, scanned, map, ref dirCount, ref fileCount, ref totalBytes);

			Assert.Single(scanned);
			Assert.Equal("report.md", scanned[0].Name);
			Assert.Equal(backingR1, scanned[0].FullPath);
			Assert.Equal(15L, scanned[0].SizeBytes);

			// 预先在原位置放一个同名文件，验证无覆盖安全还原（自动附加 " (还原)" 后缀）
			File.WriteAllText(origFile1, "Existing Newer File", Encoding.UTF8);

			RecycleBinOperationResult restoreRes = await RecycleBinService.Instance.RestoreItemsAsync([backingR1]);
			Assert.True(restoreRes.IsSuccess);
			Assert.Equal(1, restoreRes.ProcessedCount);
			Assert.Equal("Existing Newer File", File.ReadAllText(origFile1, Encoding.UTF8));

			string conflictRestoredPath = Path.Combine(origFolder, $"report{SimpleFileExplorer.Strings.AppStrings.RecycleBin_RestoredSuffix}.md");
			Assert.True(File.Exists(conflictRestoredPath));
			Assert.Equal("# Hello Recycle", File.ReadAllText(conflictRestoredPath, Encoding.UTF8));
			Assert.False(File.Exists(backingR1));
			Assert.False(File.Exists(headerI1));

			// 4. 验证彻底删除（同时清除 $R 目录与 $I 元数据头）
			string backingDirR2 = Path.Combine(fakeSidFolder, "$R998877");
			string headerDirI2 = Path.Combine(fakeSidFolder, "$I998877");
			_ = Directory.CreateDirectory(backingDirR2);
			File.WriteAllText(Path.Combine(backingDirR2, "child.txt"), "inside");
			WriteDollarIV2Header(headerDirI2, originalSize: 6L, deletedUtc, Path.Combine(origFolder, "OldSubDir"));

			RecycleBinOperationResult permDelRes = await RecycleBinService.Instance.DeletePermanentlyAsync([backingDirR2]);
			Assert.True(permDelRes.IsSuccess);
			Assert.Equal(1, permDelRes.ProcessedCount);
			Assert.False(Directory.Exists(backingDirR2));
			Assert.False(File.Exists(headerDirI2));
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
	public async Task ThumbnailCacheService_DiskCacheSfetEnvelopeRoundTripsDimensionsAndClearsCleanly() {
		string cacheSandbox = Path.Combine(Path.GetTempPath(), $"SfeThumbCacheTest_{Guid.NewGuid():N}");
		_ = Directory.CreateDirectory(cacheSandbox);

		try {
			int width = 32;
			int height = 20;
			byte[] pixels = new byte[width * height * 4];
			for (int i = 0; i < pixels.Length; i += 4) {
				pixels[i] = 240;     // B
				pixels[i + 1] = 120; // G
				pixels[i + 2] = 40;  // R
				pixels[i + 3] = 255; // A
			}
			BitmapSource sourceBmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
			sourceBmp.Freeze();

			string cacheFile = ThumbnailCacheService.BuildDiskCacheFilePathCore(
				@"D:\Photos\Wallpaper_4K.png",
				sizeBytes: 4_194_304L,
				modifiedTicks: 638_700_000_000_000_000L,
				decodeBucketPx: 256,
				cacheRootDir: cacheSandbox
			);

			bool wrote = ThumbnailCacheService.TryWriteToDiskCache(
				cacheFile,
				sourceBmp,
				sourceExtension: ".png",
				decodedEdgePx: 256,
				naturalWidth: 3840,
				naturalHeight: 2160
			);
			Assert.True(wrote);
			Assert.True(File.Exists(cacheFile));

			bool readOk = ThumbnailCacheService.TryReadFromDiskCache(
				cacheFile,
				out BitmapSource? loadedBmp,
				out int natW,
				out int natH,
				out int edgePx
			);
			Assert.True(readOk);
			Assert.NotNull(loadedBmp);
			Assert.Equal(width, loadedBmp!.PixelWidth);
			Assert.Equal(height, loadedBmp.PixelHeight);
			Assert.Equal(3840, natW);
			Assert.Equal(2160, natH);
			Assert.Equal(256, edgePx);

			AppSettingsModel customSettings = new() { CustomThumbnailCacheDirectory = cacheSandbox };
			ThumbnailDiskCacheStats stats = await ThumbnailCacheService.Instance.QueryDiskCacheStatsAsync(customSettings);
			Assert.Equal(1, stats.FileCount);
			Assert.True(stats.TotalBytes > 24);

			int cleared = await ThumbnailCacheService.Instance.ClearDiskCacheAsync(customSettings);
			Assert.Equal(1, cleared);

			ThumbnailDiskCacheStats afterClear = await ThumbnailCacheService.Instance.QueryDiskCacheStatsAsync(customSettings);
			Assert.Equal(0, afterClear.FileCount);
		} finally {
			try {
				if (Directory.Exists(cacheSandbox)) {
					Directory.Delete(cacheSandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public void UiSpacingSettings_SupportsPresetsZeroAndNegativeDirectNumericInputsSafely() {
		UiSpacingSettingsModel model = UiSpacingSettingsModel.CreateForPreset(UiDensityPreset.Compact);
		Assert.Equal(UiDensityPreset.Compact, model.Preset);
		Assert.Equal(24, model.TreeRowHeight);
		Assert.Equal(ThumbnailStretchMode.UniformToFill, new AppSettingsModel().ThumbnailStretchMode);

		bool mutated = false;
		SpacingNumberFieldViewModel field = new(
			"行垂直附加间距",
			"px",
			model,
			static m => m.DetailsRowVerticalPadding,
			static (m, v) => m.DetailsRowVerticalPadding = v,
			() => mutated = true
		) {
			// 输入单独负号 "-" 过渡态不抛错且不破坏原值，继续输入 "-4" 立即生效
			TextValue = "-"
		};
		Assert.Equal(10, model.DetailsRowVerticalPadding);

		field.TextValue = "-4";
		Assert.True(mutated);
		Assert.Equal(-4, model.DetailsRowVerticalPadding);
		// 即使附加间距为负值，最终有效行高仍保持 >= 字号的安全正值
		Assert.True(model.ComputeEffectiveDetailsRowHeight(14) >= 14.0);

		field.TextValue = "0";
		Assert.Equal(0, model.DetailsRowVerticalPadding);

		// 验证面包屑分隔符符号、偶数字号阶梯对齐与密度预设切换保符号行为
		model.BreadcrumbSeparatorStyle = BreadcrumbSeparatorStyle.Slash;
		Assert.False(model.UseVectorBreadcrumbSeparator);
		Assert.Equal("/", model.ResolveBreadcrumbSeparatorText());

		model.BreadcrumbSeparatorSize = 13;
		model.BreadcrumbSeparatorMargin = -3;
		model.BreadcrumbSeparatorPadding = 5;
		model.BreadcrumbSegmentHorizontalPadding = 9;
		model.NormalizeInPlace();
		Assert.Equal(14, model.BreadcrumbSeparatorSize);
		Assert.Equal(14, model.EffectiveBreadcrumbSeparatorSize);
		Assert.Equal(-3, model.BreadcrumbSeparatorMargin);
		Assert.Equal(5, model.BreadcrumbSeparatorPadding);
		Assert.Equal(9, model.BreadcrumbSegmentHorizontalPadding);

		// 切换全局密度预设仅更新尺寸/边距，不覆盖用户已选的 "/" 分隔符样式
		model.ApplyPresetInPlace(UiDensityPreset.Standard);
		Assert.Equal(BreadcrumbSeparatorStyle.Slash, model.BreadcrumbSeparatorStyle);
		Assert.Equal(0, model.EffectiveBreadcrumbSeparatorSize & 1);

		// 自定义分隔符空串回退 ">" 与超长截断防呆
		model.BreadcrumbSeparatorStyle = BreadcrumbSeparatorStyle.CustomText;
		model.BreadcrumbCustomSeparator = "   ";
		model.NormalizeInPlace();
		Assert.Equal(">", model.ResolveBreadcrumbSeparatorText());

		model.BreadcrumbCustomSeparator = "  ::>><<==!!  ";
		model.NormalizeInPlace();
		Assert.Equal(8, model.BreadcrumbCustomSeparator.Length);
		UiSpacingSettingsModel cloned = model.Clone();
		Assert.Equal(BreadcrumbSeparatorStyle.CustomText, cloned.BreadcrumbSeparatorStyle);
		Assert.Equal(model.BreadcrumbCustomSeparator, cloned.BreadcrumbCustomSeparator);
	}

	[Fact]
	public async Task MainWindowViewModel_IncludesFullVersionInTitleAndAllowsMoveToCopyOverrideInDragConfirm() {
		string sandbox = Path.Combine(Path.GetTempPath(), $"SfeDropOverrideTest_{Guid.NewGuid():N}");
		string srcDir = Path.Combine(sandbox, "Src");
		string dstDir = Path.Combine(sandbox, "Dst");
		_ = Directory.CreateDirectory(srcDir);
		_ = Directory.CreateDirectory(dstDir);
		string srcFile = Path.Combine(srcDir, "sample.txt");
		File.WriteAllText(srcFile, "payload");

		bool prevConfirm = AppSettingsService.Instance.Model.ConfirmDragDrop;
		AppSettingsService.Instance.Model.ConfirmDragDrop = true;
		MainWindowViewModel vm = new();

		try {
			// 窗口标题包含完整构建版本串且不出现 Administrator 字样
			Assert.Contains("Simple File Explorer - ", vm.TitleName, StringComparison.Ordinal);
			Assert.DoesNotContain("Administrator", vm.TitleName, StringComparison.OrdinalIgnoreCase);

			// 验证回收站地址解析与专属列模式
			Assert.True(ExplorerLocation.TryParse("回收站", out ExplorerLocation rbLoc));
			Assert.Equal(LocationKind.RecycleBin, rbLoc.Kind);
			vm.ColumnLayout.SetColumnMode(DetailsColumnMode.RecycleBin);
			Assert.Contains(vm.ColumnLayout.VisibleColumns, static c => c.Header == SimpleFileExplorer.Strings.AppStrings.DetailsCol_Header_OriginalLocation);
			Assert.Contains(vm.ColumnLayout.VisibleColumns, static c => c.Header == SimpleFileExplorer.Strings.AppStrings.DetailsCol_Header_DeletedDate);

			// 模拟同盘默认判定为 Move，但用户在拖拽确认弹窗中临场改点“复制 (Copy)”
			vm.ConfirmFileDropCallback = static _ => DragDropConfirmChoice.Copy;
			await vm.ExecuteFileDropAsync(new FileDropRequest(
				SourcePaths: [srcFile],
				TargetDirectory: dstDir,
				IsMove: true
			));

			Assert.True(File.Exists(srcFile));
			Assert.True(File.Exists(Path.Combine(dstDir, "sample.txt")));
		} finally {
			AppSettingsService.Instance.Model.ConfirmDragDrop = prevConfirm;
			vm.Dispose();
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public void SystemTreeEntryConfigModel_DefaultEntriesMatchExpectedOrderAndFlags() {
		List<SystemTreeEntryConfigModel> defaults = SystemTreeEntryConfigModel.CreateDefaultEntries();
		Assert.Equal(8, defaults.Count);

		(SystemTreeFolderKind Kind, bool Enabled)[] expected = [
			(SystemTreeFolderKind.OneDrive, false),
			(SystemTreeFolderKind.UserProfile, true),
			(SystemTreeFolderKind.Desktop, true),
			(SystemTreeFolderKind.Documents, true),
			(SystemTreeFolderKind.Downloads, true),
			(SystemTreeFolderKind.Pictures, true),
			(SystemTreeFolderKind.Videos, true),
			(SystemTreeFolderKind.Music, true),
		];

		for (int i = 0; i < expected.Length; i++) {
			Assert.Equal(expected[i].Kind, defaults[i].Kind);
			Assert.Equal(expected[i].Enabled, defaults[i].IsEnabled);
		}
	}

	[Fact]
	public async Task QuickAccessService_BlocksRecycleBinPathsFromPinningAndDragDrop() {
		Assert.True(QuickAccessService.IsProtectedRecycleBinPath(@"C:\$Recycle.Bin"));
		Assert.True(QuickAccessService.IsProtectedRecycleBinPath(@"C:\$Recycle.Bin\S-1-5-21-12345\$R4M47Z4"));
		Assert.True(QuickAccessService.IsProtectedRecycleBinPath(@"D:\$recycle.bin\S-1-5-21-99\$RABCD"));
		Assert.False(QuickAccessService.IsProtectedRecycleBinPath(@"D:\Source\repos\SimpleFileExplorer"));

		string fakeBinItem = @"C:\$Recycle.Bin\S-1-5-21-12345\$R4M47Z4";
		Assert.False(QuickAccessService.Instance.Pin(fakeBinItem));
		Assert.False(QuickAccessService.Instance.PinAt(fakeBinItem, 0));
		Assert.False(QuickAccessService.Instance.PinManyAt([fakeBinItem], 0, out int added, out int moved));
		Assert.Equal(0, added);
		Assert.Equal(0, moved);
		Assert.False(QuickAccessService.Instance.IsPinned(fakeBinItem));

		using MainWindowViewModel vm = new();
		await vm.NavigateActiveTabAsync(ExplorerLocation.RecycleBin, recordHistory: false, syncTree: false);
		Assert.Null(vm.ResolveCommandBarQuickAccessPinTarget(out _));
		Assert.False(vm.CanToggleCommandBarQuickAccessPin);
	}

	[Fact]
	public async Task CommandBarQuickAccessPin_PrioritizesFocusedTreeDriveOverPreselectedListChild() {
		string systemDriveRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
		string sandboxRoot = Path.Combine(Path.GetTempPath(), $"SfePinTreeFocus_{Guid.NewGuid():N}");
		string childDir = Path.Combine(sandboxRoot, "Uplay");
		_ = Directory.CreateDirectory(childDir);

		try {
			Assert.Equal(RW.Icons.IconNameEnum.HardDrive_Regular, QuickAccessService.ResolveSemanticPinIcon(systemDriveRoot));

			using MainWindowViewModel vm = new();
			await vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(sandboxRoot), recordHistory: false, syncTree: false);
			for (int i = 0; i < 80 && (vm.ActiveTab is null || !vm.ActiveTab.HasLoadedOnce || vm.ActiveTab.Entries.Length == 0); i++) {
				await Task.Delay(15);
			}
			Assert.NotNull(vm.ActiveTab);
			Assert.Single(vm.ActiveTab!.Entries);
			vm.ActiveTab.SelectionModel.SelectSingle(0); // 模拟右侧列表自动记住选中子目录 Uplay

			FolderTreeNode driveNode = new() {
				Kind = FolderTreeNodeKind.Drive,
				Title = "SSD2 (C:)",
				Location = ExplorerLocation.FromLocalPath(systemDriveRoot),
				Depth = 1,
				Icon = RW.Icons.IconNameEnum.HardDrive_Regular,
				TintKind = FileIconTintKind.Drive,
				Parent = vm.TreeController.ThisPcRoot,
			};
			vm.TreeController.SelectNode(driveNode);

			// 1. 焦点在左侧目录树时：Pin 目标应为树中选中的磁盘节点（而非右侧预选的 Uplay）
			vm.QueryIsTreeFocused = () => true;
			string? treeTarget = vm.ResolveCommandBarQuickAccessPinTarget(out string? treeAlias);
			Assert.Equal(ExplorerLocation.NormalizeLocalPath(systemDriveRoot), ExplorerLocation.NormalizeLocalPath(treeTarget ?? string.Empty));
			Assert.Equal("SSD2 (C:)", treeAlias);
			Assert.Contains("SSD2 (C:)", vm.CommandBarPinTooltip);

			// 2. 焦点在左树且选中「此电脑」根节点时：不可固定，绝不偷偷回退去固定右侧列表项
			vm.TreeController.SelectNode(vm.TreeController.ThisPcRoot);
			Assert.Null(vm.ResolveCommandBarQuickAccessPinTarget(out _));
			Assert.False(vm.CanToggleCommandBarQuickAccessPin);

			// 3. 焦点切回右侧列表时：Pin 目标恢复为右侧选中的子目录 Uplay
			vm.QueryIsTreeFocused = () => false;
			string? listTarget = vm.ResolveCommandBarQuickAccessPinTarget(out _);
			Assert.Equal(ExplorerLocation.NormalizeLocalPath(childDir), ExplorerLocation.NormalizeLocalPath(listTarget ?? string.Empty));
			Assert.Contains("Uplay", vm.CommandBarPinTooltip);
		} finally {
			if (Directory.Exists(sandboxRoot)) {
				try {
					Directory.Delete(sandboxRoot, recursive: true);
				} catch {
				}
			}
		}
	}

	[Fact]
	public async Task BlankAreaContextMenu_CapsUndoHeaderMaxWidthWithEllipsisAndTooltip() {
		string sandbox = Path.Combine(Path.GetTempPath(), $"SfeUndoWidthTest_{Guid.NewGuid():N}");
		_ = Directory.CreateDirectory(sandbox);
		string longName = "SimpleExcelViewer_V0.3.0_Win64_Installer_VeryLongFolderName_ForTestingContextMenuWidthTruncation";

		Exception? threadEx = null;
		double undoHeaderMaxWidth = double.PositiveInfinity;
		TextTrimming undoHeaderTrimming = TextTrimming.None;
		string? undoToolTip = null;
		string? undoText = null;

		try {
			FileOperationService.Instance.ClearHistory();
			FileOperationResult createRes = await FileOperationService.Instance.CreateFolderAsync(sandbox, longName, FileOperationContext.HeadlessSilent);
			Assert.True(createRes.IsSuccess, createRes.ErrorMessage);

			Thread sta = new(() => {
				try {
					using MainWindowViewModel vm = new();
					vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(sandbox), recordHistory: false, syncTree: false).GetAwaiter().GetResult();
					Border anchor = new();
					ContextMenu menu = ExplorerContextMenuBuilder.BuildDetailsBlankAreaMenu(anchor, anchor.Dispatcher, vm, new Point(0, 0));
					MenuItem? undoItem = menu.Items
						.OfType<MenuItem>()
						.FirstOrDefault(m => m.Header is TextBlock tb && tb.Text.StartsWith($"{SimpleFileExplorer.Strings.AppStrings.Common_Undo} ", StringComparison.Ordinal));
					Assert.NotNull(undoItem);
					TextBlock tb = Assert.IsType<TextBlock>(undoItem.Header);
					undoHeaderMaxWidth = tb.MaxWidth;
					undoHeaderTrimming = tb.TextTrimming;
					undoText = tb.Text;
					undoToolTip = undoItem.ToolTip as string;
				} catch (Exception ex) {
					threadEx = ex;
				}
			});
			sta.SetApartmentState(ApartmentState.STA);
			sta.Start();
			sta.Join();

			Assert.Null(threadEx);
			Assert.True(undoHeaderMaxWidth <= 240.0);
			Assert.Equal(TextTrimming.CharacterEllipsis, undoHeaderTrimming);
			Assert.Equal(undoText, undoToolTip);
			Assert.Contains(longName, undoText, StringComparison.Ordinal);
		} finally {
			FileOperationService.Instance.ClearHistory();
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	private static void WriteDollarIV2Header(string filePath, long originalSize, DateTime deletedUtc, string originalFullPath) {
		string nullTerminated = originalFullPath + '\0';
		byte[] pathBytes = Encoding.Unicode.GetBytes(nullTerminated);
		byte[] total = new byte[28 + pathBytes.Length];
		BinaryPrimitives.WriteInt64LittleEndian(total.AsSpan(0, 8), 2L);
		BinaryPrimitives.WriteInt64LittleEndian(total.AsSpan(8, 8), originalSize);
		BinaryPrimitives.WriteInt64LittleEndian(total.AsSpan(16, 8), deletedUtc.ToFileTimeUtc());
		BinaryPrimitives.WriteUInt32LittleEndian(total.AsSpan(24, 4), (uint)nullTerminated.Length);
		Buffer.BlockCopy(pathBytes, 0, total, 28, pathBytes.Length);
		File.WriteAllBytes(filePath, total);
	}

	private static byte[] BuildDollarIV1Bytes(long originalSize, DateTime deletedUtc, string originalFullPath) {
		byte[] total = new byte[24 + 520];
		BinaryPrimitives.WriteInt64LittleEndian(total.AsSpan(0, 8), 1L);
		BinaryPrimitives.WriteInt64LittleEndian(total.AsSpan(8, 8), originalSize);
		BinaryPrimitives.WriteInt64LittleEndian(total.AsSpan(16, 8), deletedUtc.ToFileTimeUtc());
		byte[] pathBytes = Encoding.Unicode.GetBytes(originalFullPath);
		Buffer.BlockCopy(pathBytes, 0, total, 24, Math.Min(518, pathBytes.Length));
		return total;
	}
}
