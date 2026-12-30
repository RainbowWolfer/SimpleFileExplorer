using RW.Icons;
using SimpleFileExplorer.Controls;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class PolishAndUtilitiesTests {
	[Fact]
	public void DetailsTextLayoutCache_ReusesFormattedTextAndEvictsAcrossGenerations() {
		Exception? staException = null;
		Thread sta = new(() => {
			try {
				ExplorerDetailsView.DetailsTextLayoutCache cache = new();
				Typeface tf = new("Segoe UI");
				SolidColorBrush fg = Brushes.White;

				FormattedText ft1 = cache.GetOrCreate("Alpha.txt", tf, 14.0, fg, 200.0, 26.0, rightAligned: false, pixelsPerDip: 1.0, 0, null);
				FormattedText ft2 = cache.GetOrCreate("Alpha.txt", tf, 14.0, fg, 200.0, 26.0, rightAligned: false, pixelsPerDip: 1.0, 0, null);
				Assert.Same(ft1, ft2);

				// 写入超过单代上限 384 条后，旧代中的 Alpha.txt 仍可命中并晋升回当前代
				for (int i = 0; i < 400; i++) {
					_ = cache.GetOrCreate($"Item_{i}.txt", tf, 14.0, fg, 200.0, 26.0, rightAligned: false, pixelsPerDip: 1.0, 0, null);
				}
				FormattedText promoted = cache.GetOrCreate("Alpha.txt", tf, 14.0, fg, 200.0, 26.0, rightAligned: false, pixelsPerDip: 1.0, 0, null);
				Assert.Same(ft1, promoted);

				cache.Clear();
				Assert.Equal(0, cache.CachedCount);
			} catch (Exception ex) {
				staException = ex;
			}
		});
		sta.SetApartmentState(ApartmentState.STA);
		sta.Start();
		Assert.True(sta.Join(TimeSpan.FromSeconds(5)));
		Assert.Null(staException);
	}

	[Fact]
	public void ShouldFallbackEjectedLocation_DetectsRemovedDrivesAndIgnoresPresentOrUnc() {
		HashSet<string> activeDrives = new(StringComparer.OrdinalIgnoreCase) { @"C:\", @"D:\" };

		Assert.True(MainWindowViewModel.ShouldFallbackEjectedLocation(
			ExplorerLocation.FromLocalPath(@"E:\Photos\2026"),
			activeDrives,
			out string? ejected
		));
		Assert.Equal(@"E:\", ejected);

		Assert.False(MainWindowViewModel.ShouldFallbackEjectedLocation(
			ExplorerLocation.FromLocalPath(@"C:\Windows"),
			activeDrives,
			out _
		));

		Assert.False(MainWindowViewModel.ShouldFallbackEjectedLocation(
			ExplorerLocation.FromLocalPath(@"\\192.168.31.44\McpTestBench"),
			activeDrives,
			out _
		));

		Assert.True(MainWindowViewModel.ShouldFallbackEjectedLocation(
			ExplorerLocation.CreateArchive(@"F:\Backup\demo.zip", "docs"),
			activeDrives,
			out string? archiveEjected
		));
		Assert.Equal(@"F:\", archiveEjected);
	}

	[Fact]
	public async Task ZipCompressionService_CreatesValidZipPreservesEmptyDirsAndCleansTempOnCancel() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_ZipTest_" + Guid.NewGuid().ToString("N"));
		string folder = Path.Combine(sandbox, "ProjectA");
		string emptySub = Path.Combine(folder, "EmptyDir");
		string singleFile = Path.Combine(sandbox, "notes.txt");
		try {
			_ = Directory.CreateDirectory(emptySub);
			await File.WriteAllTextAsync(Path.Combine(folder, "hello.txt"), "hello world 1234567890");
			await File.WriteAllTextAsync(singleFile, "single file content");

			Assert.Equal("notes.zip", ZipCompressionService.SuggestDefaultZipFileName([singleFile], sandbox));
			Assert.Equal("ProjectA.zip", ZipCompressionService.SuggestDefaultZipFileName([folder], sandbox));

			string outZip = Path.Combine(sandbox, "ProjectA.zip");
			ZipCompressionResult res = await ZipCompressionService.CompressToZipAsync(
				[folder, singleFile],
				outZip,
				CompressionLevel.Optimal
			);

			Assert.True(res.IsSuccess, res.ErrorMessage);
			Assert.False(res.IsCancelled);
			Assert.True(File.Exists(outZip));
			Assert.Equal("ProjectA (2).zip", ZipCompressionService.SuggestDefaultZipFileName([folder], sandbox));

			using (ZipArchive verify = ZipFile.OpenRead(outZip)) {
				List<string> names = [];
				foreach (ZipArchiveEntry e in verify.Entries) {
					names.Add(e.FullName);
				}
				Assert.Contains("ProjectA/hello.txt", names);
				Assert.Contains("ProjectA/EmptyDir/", names);
				Assert.Contains("notes.txt", names);
			}

			// 预取消场景不应留下目标文件或 .sfe_tmp 临时垃圾
			string cancelledZip = Path.Combine(sandbox, "Cancelled.zip");
			using CancellationTokenSource cts = new();
			cts.Cancel();
			ZipCompressionResult cancelRes = await ZipCompressionService.CompressToZipAsync(
				[folder],
				cancelledZip,
				CompressionLevel.Optimal,
				cancellationToken: cts.Token
			);
			Assert.False(cancelRes.IsSuccess);
			Assert.True(cancelRes.IsCancelled);
			Assert.False(File.Exists(cancelledZip));
			Assert.Empty(Directory.GetFiles(sandbox, "*.sfe_tmp"));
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
	public void QuickJumpSearchEngine_RanksPrefixSubsequenceAndCommandMode() {
		List<QuickJumpItem> items = [
			new(QuickJumpItemKind.OpenTab, "SimpleFileExplorer", @"D:\Source\repos\SimpleFileExplorer", "标签", IconNameEnum.Folder_Regular, null, _ => { }),
			new(QuickJumpItemKind.QuickAccess, "下载", @"C:\Users\Test\Downloads", "快速访问", IconNameEnum.ArrowDownload_Regular, null, _ => { }),
			new(QuickJumpItemKind.Command, "选项设置", "打开配置中心", "命令", IconNameEnum.Settings_Regular, "Ctrl+,", _ => { }, ExtraKeywords: "settings config"),
			new(QuickJumpItemKind.Command, "切换深浅色主题", "主题切换", "命令", IconNameEnum.DarkTheme_Regular, null, _ => { }, ExtraKeywords: "theme dark light"),
		];

		List<QuickJumpItem> fuzzy = QuickJumpSearchEngine.FilterAndRank(items, "sfe");
		Assert.Single(fuzzy);
		Assert.Equal("SimpleFileExplorer", fuzzy[0].Title);

		List<QuickJumpItem> cmdsOnly = QuickJumpSearchEngine.FilterAndRank(items, ">");
		Assert.Equal(2, cmdsOnly.Count);
		Assert.All(cmdsOnly, static i => Assert.Equal(QuickJumpItemKind.Command, i.Kind));

		List<QuickJumpItem> cmdMatch = QuickJumpSearchEngine.FilterAndRank(items, ">theme");
		Assert.Single(cmdMatch);
		Assert.Equal("切换深浅色主题", cmdMatch[0].Title);
	}

	[Fact]
	public void SettingsBundleService_RoundTripsAndRejectsCorruptOrForeignBundles() {
		SettingsExportBundle bundle = SettingsBundleService.CreateCurrentBundle();
		string json = SettingsBundleService.SerializeBundle(bundle);

		Assert.True(SettingsBundleService.TryParseBundle(json, out SettingsExportBundle? parsed, out string? err));
		Assert.Null(err);
		Assert.NotNull(parsed);
		Assert.NotNull(parsed!.Settings);
		Assert.Equal(SettingsExportBundle.CurrentSchemaVersion, parsed.SchemaVersion);

		Assert.False(SettingsBundleService.TryParseBundle("{ not valid json", out _, out string? badJsonErr));
		Assert.NotNull(badJsonErr);

		Assert.False(SettingsBundleService.TryParseBundle("{\"SchemaVersion\":1,\"AppName\":\"OtherApp\",\"Settings\":{}}", out _, out string? foreignErr));
		Assert.Contains("OtherApp", foreignErr);

		Assert.False(SettingsBundleService.TryParseBundle("{\"SchemaVersion\":999,\"AppName\":\"SimpleFileExplorer\",\"Settings\":{}}", out _, out string? verErr));
		Assert.Contains("999", verErr);
	}

	[Fact]
	public void SystemToolsService_NormalizesDriveLetterAndRejectsInvalidPaths() {
		Assert.True(SystemToolsService.TryNormalizeDriveLetterName("z:", out string z1));
		Assert.Equal("Z:", z1);

		Assert.True(SystemToolsService.TryNormalizeDriveLetterName(@"  y:\Apps\Test ", out string y1));
		Assert.Equal("Y:", y1);

		Assert.True(SystemToolsService.TryNormalizeDriveLetterName("x:/share", out string x1));
		Assert.Equal("X:", x1);

		Assert.False(SystemToolsService.TryNormalizeDriveLetterName(null, out _));
		Assert.False(SystemToolsService.TryNormalizeDriveLetterName("   ", out _));
		Assert.False(SystemToolsService.TryNormalizeDriveLetterName(@"\\192.168.31.44\McpTestBench", out _));
		Assert.False(SystemToolsService.TryNormalizeDriveLetterName("Z:relative", out _));
		Assert.False(SystemToolsService.TryNormalizeDriveLetterName("1:\\", out _));
	}

	[Fact]
	public void SystemToolsService_FormatsReconnectSummaryForAllBranches() {
		Assert.Equal(
			"未发现已映射的持久网络驱动器",
			SystemToolsService.FormatReconnectSummaryMessage(new NetworkDriveReconnectSummary(0, 0, 0, 0, []))
		);

		Assert.Equal(
			"全部 2 个网络驱动器均已连接",
			SystemToolsService.FormatReconnectSummaryMessage(new NetworkDriveReconnectSummary(2, 0, 2, 0, []))
		);

		Assert.Equal(
			"已重新连接 1 个网络驱动器（共 2 个可用）",
			SystemToolsService.FormatReconnectSummaryMessage(new NetworkDriveReconnectSummary(2, 1, 1, 0, []))
		);

		Assert.Equal(
			"未能重新连接 2 个网络驱动器（Y:、Z:）",
			SystemToolsService.FormatReconnectSummaryMessage(new NetworkDriveReconnectSummary(2, 0, 0, 2, ["Y:", "Z:"]))
		);

		Assert.Equal(
			"已重新连接 1 个，1 个已连接，1 个失败（Z:）",
			SystemToolsService.FormatReconnectSummaryMessage(new NetworkDriveReconnectSummary(3, 1, 1, 1, ["Z:"]))
		);
	}

	[Fact]
	public async Task DefaultThumbnailCardSize_AppliesOnViewModeToggleAndRespectsExplicitZoom() {
		AppSettingsModel model = AppSettingsService.Instance.Model;
		int origDefault = model.DefaultDirectoryView.ThumbnailCardSize;
		int origLegacy = model.ThumbnailCardSize;
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_DefThumb_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);

		try {
			using MainWindowViewModel vm = new();
			await vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(sandbox), recordHistory: false, syncTree: false);
			vm.ActiveTab!.MatchedFolderViewRuleId = null;
			vm.ActiveTab.HasExplicitThumbnailSizeOverride = false;
			vm.SetViewMode(ExplorerViewMode.Details);

			vm.SetDefaultThumbnailCardSize(208);
			Assert.Equal(208, model.DefaultDirectoryView.ThumbnailCardSize);
			Assert.Equal(208, model.ThumbnailCardSize);

			// 从列表切到缩略图应使用配置的默认尺寸
			vm.ToggleViewModeCommand.Execute(null);
			Assert.Equal(ExplorerViewMode.Thumbnails, vm.CurrentViewMode);
			Assert.Equal(208, vm.ThumbnailCardSize);

			// 在当前目录手动缩放后，来回切换列表/缩略图应保留当前自定义尺寸
			vm.AdjustThumbnailCardSizeDelta(24);
			Assert.Equal(232, vm.ThumbnailCardSize);
			Assert.True(vm.ActiveTab.HasExplicitThumbnailSizeOverride);

			vm.ToggleViewModeCommand.Execute(null);
			Assert.Equal(ExplorerViewMode.Details, vm.CurrentViewMode);
			vm.ToggleViewModeCommand.Execute(null);
			Assert.Equal(ExplorerViewMode.Thumbnails, vm.CurrentViewMode);
			Assert.Equal(232, vm.ThumbnailCardSize);

			// 复位尺寸后回到默认缩略图尺寸 208 px
			vm.ResetCurrentViewSizeToDefault();
			Assert.Equal(208, vm.ThumbnailCardSize);
			Assert.False(vm.ActiveTab.HasExplicitThumbnailSizeOverride);
		} finally {
			model.DefaultDirectoryView.ThumbnailCardSize = origDefault;
			model.ThumbnailCardSize = origLegacy;
			AppSettingsService.Instance.SaveAndNotify();
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}
}
