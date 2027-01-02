using RW.Icons;
using SimpleFileExplorer.Controls;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.Utilities;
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
			SimpleFileExplorer.Strings.AppStrings.SysTools_ReconnectNone,
			SystemToolsService.FormatReconnectSummaryMessage(new NetworkDriveReconnectSummary(0, 0, 0, 0, []))
		);

		Assert.Equal(
			SimpleFileExplorer.Strings.LocalizationManager.FormatText(SimpleFileExplorer.Strings.AppStrings.SysTools_ReconnectAllConnectedFormat, 2),
			SystemToolsService.FormatReconnectSummaryMessage(new NetworkDriveReconnectSummary(2, 0, 2, 0, []))
		);

		Assert.Equal(
			SimpleFileExplorer.Strings.LocalizationManager.FormatText(SimpleFileExplorer.Strings.AppStrings.SysTools_ReconnectSuccessFormat, 1, 2),
			SystemToolsService.FormatReconnectSummaryMessage(new NetworkDriveReconnectSummary(2, 1, 1, 0, []))
		);

		Assert.Equal(
			SimpleFileExplorer.Strings.LocalizationManager.FormatText(SimpleFileExplorer.Strings.AppStrings.SysTools_ReconnectAllFailedFormat, 2, " (Y:, Z:)"),
			SystemToolsService.FormatReconnectSummaryMessage(new NetworkDriveReconnectSummary(2, 0, 0, 2, ["Y:", "Z:"]))
		);

		Assert.Equal(
			SimpleFileExplorer.Strings.LocalizationManager.FormatText(SimpleFileExplorer.Strings.AppStrings.SysTools_ReconnectMixedFormat, 1, 1, 1, " (Z:)"),
			SystemToolsService.FormatReconnectSummaryMessage(new NetworkDriveReconnectSummary(3, 1, 1, 1, ["Z:"]))
		);
	}

	[Fact]
	public async Task DefaultThumbnailCardSize_AppliesOnViewModeToggleAndRespectsExplicitZoom() {
		AppSettingsModel model = AppSettingsService.Instance.Model;
		int origDefaultW = model.DefaultDirectoryView.ThumbnailCardSize;
		int origDefaultH = model.DefaultDirectoryView.ThumbnailCardHeight;
		int origLegacyW = model.ThumbnailCardSize;
		int origLegacyH = model.ThumbnailCardHeight;
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_DefThumb_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);

		try {
			using MainWindowViewModel vm = new();
			await vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(sandbox), recordHistory: false, syncTree: false);
			vm.ActiveTab!.MatchedFolderViewRuleId = null;
			vm.ActiveTab.HasExplicitThumbnailSizeOverride = false;
			vm.SetViewMode(ExplorerViewMode.Details);

			// 配置非方形自定义宽高（16:9 横屏 240×135）
			vm.SetDefaultThumbnailCardSize(240, 135);
			Assert.Equal(240, model.DefaultDirectoryView.ThumbnailCardSize);
			Assert.Equal(135, model.DefaultDirectoryView.ThumbnailCardHeight);
			Assert.Equal(240, model.ThumbnailCardSize);
			Assert.Equal(135, model.ThumbnailCardHeight);

			// 从列表切到缩略图应采用配置的 240×135
			vm.ToggleViewModeCommand.Execute(null);
			Assert.Equal(ExplorerViewMode.Thumbnails, vm.CurrentViewMode);
			Assert.Equal(240, vm.ThumbnailCardSize);
			Assert.Equal(135, vm.ThumbnailCardHeight);

			// 在当前目录手动缩放应等比保持 16:9 比例
			vm.AdjustThumbnailCardSizeDelta(80);
			Assert.Equal(320, vm.ThumbnailCardSize);
			Assert.Equal(180, vm.ThumbnailCardHeight);
			Assert.True(vm.ActiveTab.HasExplicitThumbnailSizeOverride);

			vm.ToggleViewModeCommand.Execute(null);
			Assert.Equal(ExplorerViewMode.Waterfall, vm.CurrentViewMode);
			vm.ToggleViewModeCommand.Execute(null);
			Assert.Equal(ExplorerViewMode.Details, vm.CurrentViewMode);
			vm.ToggleViewModeCommand.Execute(null);
			Assert.Equal(ExplorerViewMode.Thumbnails, vm.CurrentViewMode);
			Assert.Equal(320, vm.ThumbnailCardSize);
			Assert.Equal(180, vm.ThumbnailCardHeight);

			// 复位尺寸后回到默认 240×135 px
			vm.ResetCurrentViewSizeToDefault();
			Assert.Equal(240, vm.ThumbnailCardSize);
			Assert.Equal(135, vm.ThumbnailCardHeight);
			Assert.False(vm.ActiveTab.HasExplicitThumbnailSizeOverride);

			// 支持更大范围（如 640×480）及预设规范化与槽位去重
			List<ThumbnailSizePresetModel> normalized = ThumbnailSizePresetModel.NormalizePresets([
				new ThumbnailSizePresetModel { Id = "p1", Name = "海报竖图", Width = 360, Height = 540, ShortcutSlot = 1 },
				new ThumbnailSizePresetModel { Id = "p2", Name = "超大图", Width = 2000, Height = 10, ShortcutSlot = 1 },
				new ThumbnailSizePresetModel { Id = "p3", Name = "宽屏", Width = 320, Height = 180, ShortcutSlot = 3 },
			]);
			Assert.Equal(3, normalized.Count);
			Assert.Equal("海报竖图 360×540 px", normalized[0].DisplayLabel);
			Assert.Equal(1, normalized[0].ShortcutSlot);
			Assert.Equal(ThumbnailSizePresetModel.MaxDimension, normalized[1].Width);
			Assert.Equal(ThumbnailSizePresetModel.MinDimension, normalized[1].Height);
			Assert.Equal(0, normalized[1].ShortcutSlot);
			Assert.Equal(3, normalized[2].ShortcutSlot);

			// 验证快捷槽位直切对应自定义缩略图尺寸，未绑定槽位安全提示
			List<ThumbnailSizePresetModel> origPresets = ThumbnailSizePresetModel.NormalizePresets(model.ThumbnailSizePresets);
			try {
				model.ThumbnailSizePresets = normalized;
				vm.SetViewMode(ExplorerViewMode.Details);
				vm.ApplyThumbnailPresetByShortcutSlot(3);
				Assert.Equal(ExplorerViewMode.Thumbnails, vm.CurrentViewMode);
				Assert.Equal(320, vm.ThumbnailCardSize);
				Assert.Equal(180, vm.ThumbnailCardHeight);
				Assert.Contains("宽屏", vm.StatusMetricsText);

				vm.ApplyThumbnailPresetByShortcutSlot(2);
				Assert.Contains(SimpleFileExplorer.Strings.LocalizationManager.FormatText(SimpleFileExplorer.Strings.AppStrings.MainVm_Status_ThumbSlotUnboundFormat, 2), vm.StatusMetricsText);
			} finally {
				model.ThumbnailSizePresets = origPresets;
			}
		} finally {
			model.DefaultDirectoryView.ThumbnailCardSize = origDefaultW;
			model.DefaultDirectoryView.ThumbnailCardHeight = origDefaultH;
			model.ThumbnailCardSize = origLegacyW;
			model.ThumbnailCardHeight = origLegacyH;
			AppSettingsService.Instance.SaveAndNotify();
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public void ThumbnailCacheService_UnifiesDecodeBucketAndOptimizesOpaqueVsTransparentAlpha() {
		Assert.Equal(256, ThumbnailCacheService.ComputeTargetDecodeEdgePx(144, 104, 1.5));
		Assert.Equal(384, ThumbnailCacheService.ComputeTargetDecodeEdgePx(208, 150, 1.5));
		Assert.Equal(512, ThumbnailCacheService.ComputeTargetDecodeEdgePx(280, 202, 1.5));
		Assert.Equal(1024, ThumbnailCacheService.ComputeTargetDecodeEdgePx(640, 480, 1.5));

		string tempDir = Path.Combine(Path.GetTempPath(), "SFE_ThumbAlpha_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(tempDir);
		try {
			// 1. 纯不透明 BGRA32 PNG 缓存应自动走紧凑 JPEG 负载（payloadFormat = 1）
			byte[] opaquePixels = new byte[32 * 32 * 4];
			for (int i = 0; i < opaquePixels.Length; i += 4) {
				opaquePixels[i] = 40;
				opaquePixels[i + 1] = 120;
				opaquePixels[i + 2] = 220;
				opaquePixels[i + 3] = 255;
			}
			System.Windows.Media.Imaging.BitmapSource opaqueBmp = System.Windows.Media.Imaging.BitmapSource.Create(
				32, 32, 96, 96, PixelFormats.Bgra32, null, opaquePixels, 32 * 4
			);
			opaqueBmp.Freeze();

			string opaqueCache = Path.Combine(tempDir, "opaque.sfet");
			Assert.True(ThumbnailCacheService.TryWriteToDiskCache(opaqueCache, opaqueBmp, ".png", 256, 32, 32));
			byte[] opaqueHeader = File.ReadAllBytes(opaqueCache);
			Assert.Equal(1, opaqueHeader[20]);
			Assert.True(ThumbnailCacheService.TryReadFromDiskCache(opaqueCache, out System.Windows.Media.Imaging.BitmapSource? opaqueRead, out int ow, out int oh, out int oe));
			Assert.NotNull(opaqueRead);
			Assert.Equal(32, ow);
			Assert.Equal(32, oh);
			Assert.Equal(256, oe);

			// 2. 含真实半透明像素的 PNG 必须保留 PNG 负载（payloadFormat = 2）与透明通道
			byte[] alphaPixels = new byte[32 * 32 * 4];
			Array.Copy(opaquePixels, alphaPixels, opaquePixels.Length);
			alphaPixels[3] = 64;
			System.Windows.Media.Imaging.BitmapSource alphaBmp = System.Windows.Media.Imaging.BitmapSource.Create(
				32, 32, 96, 96, PixelFormats.Bgra32, null, alphaPixels, 32 * 4
			);
			alphaBmp.Freeze();

			string alphaCache = Path.Combine(tempDir, "alpha.sfet");
			Assert.True(ThumbnailCacheService.TryWriteToDiskCache(alphaCache, alphaBmp, ".png", 256, 32, 32));
			byte[] alphaHeader = File.ReadAllBytes(alphaCache);
			Assert.Equal(2, alphaHeader[20]);
		} finally {
			try {
				if (Directory.Exists(tempDir)) {
					Directory.Delete(tempDir, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public async Task ThumbnailCacheService_ReusesHigherBucketDiskCacheWithoutSourceReadAndPreventsViewportZombieDrop() {
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		bool origEnableDisk = settings.EnableThumbnailDiskCache;
		bool origCacheLocal = settings.CacheThumbnailsLocalDisk;
		string origCustomCacheDir = settings.CustomThumbnailCacheDirectory;

		string cacheSandbox = Path.Combine(Path.GetTempPath(), "SFE_CrossBucketLifo_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(cacheSandbox);

		try {
			settings.EnableThumbnailDiskCache = true;
			settings.CacheThumbnailsLocalDisk = true;
			settings.CustomThumbnailCacheDirectory = cacheSandbox;
			ThumbnailCacheService.Instance.ClearCache();

			byte[] samplePixels = new byte[24 * 24 * 4];
			for (int i = 0; i < samplePixels.Length; i += 4) {
				samplePixels[i] = 80;
				samplePixels[i + 1] = 160;
				samplePixels[i + 2] = 240;
				samplePixels[i + 3] = 255;
			}
			System.Windows.Media.Imaging.BitmapSource sampleBmp = System.Windows.Media.Imaging.BitmapSource.Create(
				24, 24, 96, 96, PixelFormats.Bgra32, null, samplePixels, 24 * 4
			);
			sampleBmp.Freeze();

			// 1. 统一缓存防降级覆盖：已有 768 分桶缓存时，256 写入不得覆盖高清缓存
			DateTime fixedMtime = new(2026, 12, 30, 20, 0, 0, DateTimeKind.Utc);
			string unifiedFile = ThumbnailCacheService.BuildUnifiedDiskCacheFilePathCore(
				@"C:\VirtualCollection\UnifiedHiRes.jpg",
				sizeBytes: 1_048_576L,
				modifiedTicks: fixedMtime.Ticks,
				cacheRootDir: cacheSandbox
			);
			Assert.True(ThumbnailCacheService.TryWriteToDiskCache(unifiedFile, sampleBmp, ".jpg", 768, 2048, 1536));
			Assert.True(ThumbnailCacheService.TryWriteToDiskCache(unifiedFile, sampleBmp, ".jpg", 256, 2048, 1536));
			Assert.True(ThumbnailCacheService.TryReadFromDiskCache(unifiedFile, out _, out _, out _, out int keptEdge));
			Assert.Equal(768, keptEdge);

			// 2. 跨分桶复用与 LIFO 溢出零僵死验证：预置 300 个旧版 _768.sfet（源文件根本不存在，确保 100% 走磁盘缓存而非重读源盘）
			const int totalItems = 300;
			FileEntry[] entries = new FileEntry[totalItems];
			for (int i = 0; i < totalItems; i++) {
				string virtualSourcePath = $@"C:\VirtualCollection\Sub\{i:D8}.jpg";
				long sizeBytes = 500_000L + i;
				string legacy768Path = ThumbnailCacheService.BuildDiskCacheFilePathCore(
					virtualSourcePath,
					sizeBytes,
					fixedMtime.Ticks,
					decodeBucketPx: 768,
					cacheRootDir: cacheSandbox
				);
				Assert.True(ThumbnailCacheService.TryWriteToDiskCache(legacy768Path, sampleBmp, ".jpg", 768, 1920, 1080));
				entries[i] = new FileEntry(
					Name: $"{i:D8}.jpg",
					FullPath: virtualSourcePath,
					Extension: ".jpg",
					Kind: FileEntryKind.File,
					Attributes: FileAttributes.Normal,
					SizeBytes: sizeBytes,
					ModifiedTime: fixedMtime,
					CreatedTime: fixedMtime
				);
			}

			// 模拟快速拖滚动条瞬间滑过 180 张卡片（远超 MaxViewportQueueDepth = 96，迫使前排 0..8 被栈尾淘汰）
			for (int i = 0; i < 180; i++) {
				_ = ThumbnailCacheService.Instance.ResolveThumbnail(in entries[i], requestedDecodePixelEdge: 384, autoQueue: true);
			}

			// 模拟滚回顶部重新请求被淘汰的 0..8 号卡片，验证绝不会因溢出丢弃而永久卡在占位符（零僵死）且 384 请求直接命中 _768.sfet
			for (int i = 0; i < 9; i++) {
				_ = ThumbnailCacheService.Instance.ResolveThumbnail(in entries[i], requestedDecodePixelEdge: 384, autoQueue: true);
			}

			long deadline = Environment.TickCount64 + 4000;
			bool allTopNineReady = false;
			while (Environment.TickCount64 < deadline) {
				allTopNineReady = true;
				for (int i = 0; i < 9; i++) {
					ThumbnailVisualSnapshot snap = ThumbnailCacheService.Instance.ResolveThumbnail(
						in entries[i],
						requestedDecodePixelEdge: 384,
						autoQueue: false
					);
					if (snap.IsPending || snap.Thumbnail is null || snap.NaturalWidth != 1920 || snap.NaturalHeight != 1080) {
						allTopNineReady = false;
						break;
					}
				}
				if (allTopNineReady) {
					break;
				}
				await Task.Delay(15);
			}
			Assert.True(allTopNineReady, "滚回曾被视口队列淘汰的卡片后，应以 384 分桶直接复用已有 _768.sfet 并迅速就绪，不得卡死在占位图标。");

			// 3. 重启预生成快速跳过验证：300 个已有 _768.sfet 的条目（无源文件）在 384 分桶预生成下应瞬间全部完成
			ThumbnailCacheService.Instance.ClearCache();
			TaskCompletionSource<ThumbnailPreGenProgress> doneTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
			void OnProgress(ThumbnailPreGenProgress p) {
				if (!p.IsRunning && p.TotalCount == totalItems && p.CompletedCount == totalItems) {
					_ = doneTcs.TrySetResult(p);
				}
			}

			ThumbnailCacheService.Instance.PreGenerationProgressChanged += OnProgress;
			try {
				ThumbnailCacheService.Instance.StartFolderPreGeneration(entries, requestedDecodePixelEdge: 384);
				Task completedTask = await Task.WhenAny(doneTcs.Task, Task.Delay(4000));
				Assert.Same(doneTcs.Task, completedTask);
				ThumbnailPreGenProgress finalProg = await doneTcs.Task;
				Assert.Equal(totalItems, finalProg.CompletedCount);
				Assert.Equal(totalItems, finalProg.TotalCount);
			} finally {
				ThumbnailCacheService.Instance.PreGenerationProgressChanged -= OnProgress;
			}
		} finally {
			ThumbnailCacheService.Instance.ClearCache();
			settings.EnableThumbnailDiskCache = origEnableDisk;
			settings.CacheThumbnailsLocalDisk = origCacheLocal;
			settings.CustomThumbnailCacheDirectory = origCustomCacheDir;
			try {
				if (Directory.Exists(cacheSandbox)) {
					Directory.Delete(cacheSandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public async Task ThumbnailPackStore_SupportsVolumeRollingConcurrentReadsCrashRecoveryAndLegacySfetCompaction() {
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		bool origEnableDisk = settings.EnableThumbnailDiskCache;
		string origCustomCacheDir = settings.CustomThumbnailCacheDirectory;

		string rootSandbox = Path.Combine(Path.GetTempPath(), "SFE_PackEngine_" + Guid.NewGuid().ToString("N"));
		string packDir = Path.Combine(rootSandbox, "PackVolTest");
		string migrateDir = Path.Combine(rootSandbox, "LegacyMigrateTest");
		_ = Directory.CreateDirectory(packDir);
		_ = Directory.CreateDirectory(migrateDir);

		try {
			DateTime mtime = new(2026, 12, 31, 4, 0, 0, DateTimeKind.Utc);

			// 1. 校验零分配哈希键与旧版 .sfet 文件名（含中文与特殊字符路径）100% 比特级一致
			string unicodePath = @"F:\Collection\手办 & 3D Models\角色_[测试01].png";
			string unifiedSfet = ThumbnailCacheService.BuildUnifiedDiskCacheFilePathCore(unicodePath, 987_654L, mtime.Ticks, packDir);
			Assert.True(ThumbnailPackStore.TryParseLegacySfetFileName(unifiedSfet, out ThumbnailPackKey parsedUnifiedKey, out byte unifiedFlags, out int unifiedBucket));
			Assert.Equal(ThumbnailPackStore.EntryFlagNone, unifiedFlags);
			Assert.Equal(0, unifiedBucket);
			Assert.Equal(ThumbnailPackStore.ComputeKey(unicodePath, 987_654L, mtime.Ticks, 0), parsedUnifiedKey);

			string legacySfet = ThumbnailCacheService.BuildDiskCacheFilePathCore(unicodePath, 987_654L, mtime.Ticks, 768, packDir);
			Assert.True(ThumbnailPackStore.TryParseLegacySfetFileName(legacySfet, out ThumbnailPackKey parsedLegacyKey, out byte legacyFlags, out int legacyBucket));
			Assert.Equal(ThumbnailPackStore.EntryFlagLegacyBucket, legacyFlags);
			Assert.Equal(768, legacyBucket);
			Assert.Equal(ThumbnailPackStore.ComputeKey(unicodePath, 987_654L, mtime.Ticks, 768), parsedLegacyKey);

			// 准备一段合法 JPEG 缩略图字节流供多卷写入测试
			byte[] pixels = new byte[48 * 48 * 4];
			for (int i = 0; i < pixels.Length; i += 4) {
				pixels[i] = (byte)(i & 0xFF);
				pixels[i + 1] = (byte)((i * 3) & 0xFF);
				pixels[i + 2] = (byte)((i * 7) & 0xFF);
				pixels[i + 3] = 255;
			}
			System.Windows.Media.Imaging.BitmapSource testBmp = System.Windows.Media.Imaging.BitmapSource.Create(
				48, 48, 96, 96, PixelFormats.Bgra32, null, pixels, 48 * 4
			);
			testBmp.Freeze();

			byte[] jpegPayload;
			using (MemoryStream ms = new()) {
				System.Windows.Media.Imaging.JpegBitmapEncoder enc = new() { QualityLevel = 84 };
				enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(testBmp));
				enc.Save(ms);
				jpegPayload = ms.ToArray();
			}

			// 2. 分卷自动切包（设单卷上限 32 KB）+ 多线程无锁并发 RandomAccess.Read 压测
			const int initialCount = 60;
			using (ThumbnailPackStore store = new(packDir, maxPackBytes: 32 * 1024, autoStartCompaction: false)) {
				for (int i = 0; i < initialCount; i++) {
					string p = $@"F:\Collection\PackItem_{i:D5}.jpg";
					ThumbnailPackKey k = ThumbnailPackStore.ComputeKey(p, 100_000L + i, mtime.Ticks);
					Assert.True(store.TryAppendPayload(k, jpegPayload, payloadFormat: 1, flags: 0, decodedEdgePx: 512, naturalWidth: 2560 + i, naturalHeight: 1440));
				}

				store.FlushAndReleaseHandles(forceCheckpoint: true);
				string[] pakFiles = Directory.GetFiles(packDir, "thumbpack_*.pak", SearchOption.TopDirectoryOnly);
				Assert.True(pakFiles.Length >= 2, $"预期自动切分为至少 2 个 .pak 分卷，实际为 {pakFiles.Length}");
				Assert.Empty(Directory.GetFiles(packDir, "*.sfet", SearchOption.AllDirectories));

				Task[] readers = new Task[8];
				for (int r = 0; r < readers.Length; r++) {
					int workerIdx = r;
					readers[r] = Task.Run(() => {
						for (int step = 0; step < initialCount; step++) {
							int itemIdx = (step + (workerIdx * 7)) % initialCount;
							string p = $@"F:\Collection\PackItem_{itemIdx:D5}.jpg";
							Assert.True(store.TryReadBestThumbnail(p, 100_000L + itemIdx, mtime.Ticks, 384, out System.Windows.Media.Imaging.BitmapSource? bmp, out int nw, out int nh, out int edge));
							Assert.NotNull(bmp);
							Assert.Equal(2560 + itemIdx, nw);
							Assert.Equal(1440, nh);
							Assert.Equal(512, edge);
						}
					});
				}
				await Task.WhenAll(readers);

				// 3. 对抗测试 A：再追加 12 条仅写 .jnl 不写 .idx 快照，模拟进程强退并在 .jnl 尾部注入 19 字节断电残缺记录
				for (int i = initialCount; i < initialCount + 12; i++) {
					string p = $@"F:\Collection\PackItem_{i:D5}.jpg";
					ThumbnailPackKey k = ThumbnailPackStore.ComputeKey(p, 100_000L + i, mtime.Ticks);
					Assert.True(store.TryAppendPayload(k, jpegPayload, payloadFormat: 1, flags: 0, decodedEdgePx: 512, naturalWidth: 2560 + i, naturalHeight: 1440, flushImmediately: true));
				}
				store.SimulateUngracefulCloseWithoutCheckpointForTesting();
			}

			string jnlPath = Path.Combine(packDir, "thumbpack.jnl");
			Assert.True(File.Exists(jnlPath));
			using (FileStream corruptStream = new(jnlPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) {
				corruptStream.Write(new byte[19]);
			}

			using (ThumbnailPackStore recoveredFromJnl = new(packDir, maxPackBytes: 32 * 1024, autoStartCompaction: false)) {
				Assert.Equal(initialCount + 12, recoveredFromJnl.EntryCount);
				string lastPath = $@"F:\Collection\PackItem_{initialCount + 11:D5}.jpg";
				Assert.True(recoveredFromJnl.TryLookupDimensions(lastPath, 100_000L + initialCount + 11, mtime.Ticks, out int recW, out int recH));
				Assert.Equal(2560 + initialCount + 11, recW);
				Assert.Equal(1440, recH);
			}

			// 4. 对抗测试 B：彻底删除 thumbpack.idx 与 thumbpack.jnl，验证仅凭 .pak 自描述记录头 100% 自愈重建索引
			File.Delete(Path.Combine(packDir, "thumbpack.idx"));
			if (File.Exists(jnlPath)) {
				File.Delete(jnlPath);
			}

			using (ThumbnailPackStore rebuiltStore = new(packDir, maxPackBytes: 32 * 1024, autoStartCompaction: false)) {
				Assert.Equal(initialCount + 12, rebuiltStore.EntryCount);
				Assert.True(File.Exists(Path.Combine(packDir, "thumbpack.idx")));
				Assert.True(rebuiltStore.TryReadBestThumbnail(@"F:\Collection\PackItem_00068.jpg", 100_068L, mtime.Ticks, 512, out System.Windows.Media.Imaging.BitmapSource? rbBmp, out int rbW, out _, out _));
				Assert.NotNull(rbBmp);
				Assert.Equal(2560 + 68, rbW);
			}

			// 5. 旧版散落 00..FF\*.sfet 零损归并 + 同键低分桶去重 + 空分片目录自动清理 + FileExtendedMetadataService 零 IO 分辨率直查
			const int legacyFileCount = 36;
			for (int i = 0; i < legacyFileCount; i++) {
				string vPath = $@"F:\Collection\LegacySub\Photo_{i:D4}.png";
				long sz = 800_000L + i;
				string sfet768 = ThumbnailCacheService.BuildDiskCacheFilePathCore(vPath, sz, mtime.Ticks, 768, migrateDir);
				Assert.True(ThumbnailCacheService.TryWriteToDiskCache(sfet768, testBmp, ".png", 768, 3840, 2160));
				if (i < 8) {
					string sfet384 = ThumbnailCacheService.BuildDiskCacheFilePathCore(vPath, sz, mtime.Ticks, 384, migrateDir);
					Assert.True(ThumbnailCacheService.TryWriteToDiskCache(sfet384, testBmp, ".png", 384, 3840, 2160));
				}
			}

			Assert.Equal(legacyFileCount + 8, Directory.GetFiles(migrateDir, "*.sfet", SearchOption.AllDirectories).Length);

			settings.EnableThumbnailDiskCache = true;
			settings.CustomThumbnailCacheDirectory = migrateDir;
			ThumbnailCacheService.Instance.ClearCache();

			ThumbnailPackStore activeStore = ThumbnailCacheService.Instance.GetOrOpenPackStore(migrateDir, autoStartCompaction: false);
			int migratedFiles = activeStore.CompactAllLegacySfetFilesSynchronously();
			Assert.Equal(legacyFileCount + 8, migratedFiles);
			Assert.False(activeStore.HasPendingLegacySfetFiles);
			Assert.Empty(Directory.GetFiles(migrateDir, "*.sfet", SearchOption.AllDirectories));
			Assert.Empty(Directory.GetDirectories(migrateDir));

			// 源文件根本不存在于磁盘，但详细信息列表的「尺寸」列直接通过常驻内存索引 0 IO 秒出 "3840×2160 (16:9)"
			FileEntry virtualEntry = new(
				Name: "Photo_0005.png",
				FullPath: @"F:\Collection\LegacySub\Photo_0005.png",
				Extension: ".png",
				Kind: FileEntryKind.File,
				Attributes: FileAttributes.Normal,
				SizeBytes: 800_005L,
				ModifiedTime: mtime,
				CreatedTime: mtime
			);
			FileExtendedMetadata meta = FileExtendedMetadataService.Instance.QueryMetadata(
				in virtualEntry,
				needDimensions: true,
				needMediaInfo: false,
				needFileVersion: false,
				autoQueue: false
			);
			Assert.Equal("3840×2160 (16:9)", meta.DimensionsText);
			Assert.Equal(3840L * 2160L, meta.PixelArea);

			ThumbnailDiskCacheStats stats = await ThumbnailCacheService.Instance.QueryDiskCacheStatsAsync();
			Assert.Equal(legacyFileCount + 8, stats.FileCount);
			Assert.True(stats.TotalBytes > 1024);

			int cleared = await ThumbnailCacheService.Instance.ClearDiskCacheAsync();
			Assert.Equal(legacyFileCount + 8, cleared);
			ThumbnailDiskCacheStats afterClear = await ThumbnailCacheService.Instance.QueryDiskCacheStatsAsync();
			Assert.Equal(0, afterClear.FileCount);
			Assert.Equal(0L, afterClear.TotalBytes);

			// 6. 对抗测试 C：伪造后缀/坏文件头（HTML 网页存成 .jpg、加密资产存成 .png、WebM/MP4 存成 .gif）零异常预检与持久化负缓存墓碑
			Assert.Equal(
				ThumbnailCacheService.SniffedHeaderKind.UnrecognizedOrCorrupt,
				ThumbnailCacheService.SniffImageOrMediaHeader("<!DOCTYPE html><html>Error</html>"u8, out _)
			);
			Assert.Equal(
				ThumbnailCacheService.SniffedHeaderKind.MisnamedVideoContainer,
				ThumbnailCacheService.SniffImageOrMediaHeader([0x1A, 0x45, 0xDF, 0xA3, 0x9F, 0x42, 0x86, 0x81], out _)
			);
			Assert.Equal(
				ThumbnailCacheService.SniffedHeaderKind.MisnamedVideoContainer,
				ThumbnailCacheService.SniffImageOrMediaHeader([0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m'], out _)
			);
			Assert.Equal(
				ThumbnailCacheService.SniffedHeaderKind.OptionalWicCodecImage,
				ThumbnailCacheService.SniffImageOrMediaHeader([0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'h', (byte)'e', (byte)'i', (byte)'c'], out uint heicBrand)
			);
			Assert.Equal(0x68656963U, heicBrand);

			string badImgPath = Path.Combine(rootSandbox, "FakeHtmlAsImage.jpg");
			await File.WriteAllTextAsync(badImgPath, "<!DOCTYPE html><html><body>404 Not Found</body></html>");
			FileInfo badFi = new(badImgPath);
			FileEntry badEntry = new(
				Name: badFi.Name,
				FullPath: badFi.FullName,
				Extension: ".jpg",
				Kind: FileEntryKind.File,
				Attributes: FileAttributes.Normal,
				SizeBytes: badFi.Length,
				ModifiedTime: badFi.LastWriteTime,
				CreatedTime: badFi.CreationTime
			);

			_ = ThumbnailCacheService.Instance.ResolveThumbnail(in badEntry, 384, autoQueue: true);
			long badDeadline = Environment.TickCount64 + 3000;
			bool negativeRecorded = false;
			while (Environment.TickCount64 < badDeadline) {
				ThumbnailVisualSnapshot badSnap = ThumbnailCacheService.Instance.ResolveThumbnail(in badEntry, 384, autoQueue: false);
				if (!badSnap.IsPending && badSnap.Thumbnail is null) {
					negativeRecorded = true;
					break;
				}
				await Task.Delay(15);
			}
			Assert.True(negativeRecorded);

			// 刷盘模拟重启并删掉原坏文件：重启后负缓存墓碑仍在，且不会污染「已缓存有效缩略图项数」统计
			ThumbnailCacheService.Instance.ClearCache();
			File.Delete(badImgPath);

			ThumbnailPackStore reopenedAfterBad = ThumbnailCacheService.Instance.GetOrOpenPackStore(migrateDir, autoStartCompaction: false);
			Assert.True(reopenedAfterBad.IsKnownUnreadable(badEntry.FullPath, badEntry.SizeBytes, badEntry.ModifiedTime.Ticks));
			Assert.True(reopenedAfterBad.ContainsSatisfying(badEntry.FullPath, badEntry.SizeBytes, badEntry.ModifiedTime.Ticks, 384));
			Assert.Equal(0, reopenedAfterBad.EntryCount);
		} finally {
			ThumbnailCacheService.Instance.ClearCache();
			settings.EnableThumbnailDiskCache = origEnableDisk;
			settings.CustomThumbnailCacheDirectory = origCustomCacheDir;
			try {
				if (Directory.Exists(rootSandbox)) {
					Directory.Delete(rootSandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public void SystemToolsService_EnumeratesUniqueExistingSpecialSystemFoldersAndBuildsSubmenu() {
		IReadOnlyList<SpecialSystemFolderEntry> folders = SystemToolsService.Instance.GetSpecialSystemFolders();
		Assert.NotEmpty(folders);

		HashSet<string> uniquePaths = new(StringComparer.OrdinalIgnoreCase);
		HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
		foreach (SpecialSystemFolderEntry entry in folders) {
			Assert.True(Directory.Exists(entry.FullPath), $"系统目录不存在: {entry.FullPath}");
			Assert.True(uniquePaths.Add(entry.FullPath), $"系统目录重复: {entry.FullPath}");
			Assert.True(ids.Add(entry.Id));
			Assert.DoesNotContain("·", entry.DisplayName, StringComparison.Ordinal);
			Assert.DoesNotContain("(虚拟)", entry.DisplayName, StringComparison.Ordinal);
		}

		Assert.Contains("appdata_roaming", ids);
		Assert.Contains("appdata_local", ids);
		Assert.Contains("temp", ids);
		Assert.Contains("program_data", ids);
		Assert.Contains("windows_tools", ids);
		Assert.Contains("program_files", ids);
		Assert.Contains("windows", ids);
		Assert.Contains("system32", ids);
		Assert.Contains("hosts_etc", ids);

		Exception? staError = null;
		System.Threading.Thread sta = new(() => {
			try {
				using MainWindowViewModel vm = new();
				System.Windows.Controls.MenuItem submenu = SimpleFileExplorer.Views.ExplorerContextMenuBuilder.BuildSpecialSystemFoldersSubmenu(vm, openInNewTab: false);
				Assert.True(submenu.Items.Count >= folders.Count + 2);
				List<string> labels = [];
				foreach (object obj in submenu.Items) {
					if (obj is System.Windows.Controls.MenuItem mi) {
						string? text = mi.Header is System.Windows.Controls.TextBlock tb ? tb.Text : mi.Header as string;
						if (!string.IsNullOrEmpty(text)) {
							labels.Add(text);
						}
					}
				}
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.SysTools_Folder_WindowsTools, labels);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.QuickJump_Cmd_WindowsToolsWindow, labels);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.QuickJump_Cmd_ControlPanel, labels);
			} catch (Exception ex) {
				staError = ex;
			}
		});
		sta.SetApartmentState(System.Threading.ApartmentState.STA);
		sta.Start();
		sta.Join();
		if (staError is not null) {
			throw staError;
		}
	}

	[Fact]
	public void PathAliasService_ResolvesExactSubpathEnvAndRejectsInvalidNames() {
		Assert.True(PathAliasModel.IsValidAliasName("proj"));
		Assert.True(PathAliasModel.IsValidAliasName("my-work_2"));
		Assert.False(PathAliasModel.IsValidAliasName(""));
		Assert.False(PathAliasModel.IsValidAliasName("C:"));
		Assert.False(PathAliasModel.IsValidAliasName("bad/name"));
		Assert.False(PathAliasModel.IsValidAliasName("has space"));

		List<PathAliasModel> aliases = [
			new PathAliasModel { Alias = "proj", TargetPath = @"D:\Source\repos", Enabled = true },
			new PathAliasModel { Alias = "win", TargetPath = "%SystemRoot%", Enabled = true },
			new PathAliasModel { Alias = "off", TargetPath = @"C:\Temp", Enabled = false },
		];

		Assert.True(PathAliasService.TryResolve("PROJ", aliases, out string exact, out _));
		Assert.Equal(@"D:\Source\repos", exact);

		Assert.True(PathAliasService.TryResolve("proj/SimpleFileExplorer/Source", aliases, out string subpath, out _));
		Assert.Equal(@"D:\Source\repos\SimpleFileExplorer\Source", subpath);

		Assert.True(PathAliasService.TryResolve("win\\System32", aliases, out string envSub, out _));
		Assert.EndsWith(@"\System32", envSub, StringComparison.OrdinalIgnoreCase);
		Assert.False(envSub.Contains('%'));

		Assert.False(PathAliasService.TryResolve("off", aliases, out _, out _));
		Assert.False(PathAliasService.TryResolve(@"\\server\share", aliases, out _, out _));

		IReadOnlyList<(PathAliasModel Alias, string ExpandedTargetPath)> matched = PathAliasService.QueryMatchingAliases("pr", aliases);
		Assert.Single(matched);
		Assert.Equal("proj", matched[0].Alias.Alias);
	}

	[Fact]
	public void RecentOpenedFilesAndLocations_PruneMissingAndRestoreSnapshots() {
		string sandboxDir = Path.Combine(Path.GetTempPath(), "sfe_recent_test_" + Guid.NewGuid().ToString("N"));
		string existingSubDir = Path.Combine(sandboxDir, "AliveDir");
		string missingSubDir = Path.Combine(sandboxDir, "GoneDir");
		string aliveFile = Path.Combine(sandboxDir, "alive.txt");
		string goneFile = Path.Combine(sandboxDir, "gone.txt");
		string filesJson = Path.Combine(sandboxDir, "recent_files.json");
		string dirsJson = Path.Combine(sandboxDir, "recent_dirs.json");

		try {
			_ = Directory.CreateDirectory(existingSubDir);
			File.WriteAllText(aliveFile, "ok");

			using RecentOpenedFilesService fileSvc = new(filesJson, initialMaxCount: 20);
			fileSvc.RecordOpen(aliveFile);
			fileSvc.RecordOpen(goneFile);
			Assert.Equal(2, fileSvc.Count);
			Assert.Equal("gone.txt", fileSvc.GetSnapshot()[0].FileName);

			int prunedFiles = fileSvc.PruneMissingFiles(out List<RecentOpenedFileEntry> removedFiles);
			Assert.Equal(1, prunedFiles);
			Assert.Single(removedFiles);
			Assert.Single(fileSvc.GetSnapshot());
			Assert.Equal("alive.txt", fileSvc.GetSnapshot()[0].FileName);

			fileSvc.RestoreSnapshot(removedFiles);
			Assert.Equal(2, fileSvc.Count);
			fileSvc.FlushToDisk();

			using RecentOpenedFilesService reloaded = new(filesJson, initialMaxCount: 20);
			Assert.Equal(2, reloaded.Count);

			using RecentVisitedLocationsService dirSvc = new(dirsJson, initialMaxCount: 20);
			dirSvc.RecordLocalPath(existingSubDir);
			dirSvc.RecordLocalPath(missingSubDir);
			int prunedDirs = dirSvc.PruneMissingDirectories(out List<RecentVisitedLocationEntry> removedDirs);
			Assert.Equal(1, prunedDirs);
			Assert.Single(removedDirs);
			Assert.Single(dirSvc.GetSnapshot());
			dirSvc.RestoreSnapshot(removedDirs);
			Assert.Equal(2, dirSvc.Count);
		} finally {
			try {
				if (Directory.Exists(sandboxDir)) {
					Directory.Delete(sandboxDir, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public void FileTransferTargetsService_DetectsSelfOrDescendantWithoutPrefixFalsePositive() {
		string[] sources = [@"D:\Work\Alpha", @"D:\Work\notes.txt"];

		Assert.True(FileTransferTargetsService.IsTargetInsideAnySourceDirectory(sources, @"D:\Work\Alpha", out _));
		Assert.True(FileTransferTargetsService.IsTargetInsideAnySourceDirectory(sources, @"D:\Work\Alpha\Nested\Sub", out _));
		Assert.False(FileTransferTargetsService.IsTargetInsideAnySourceDirectory(sources, @"D:\Work\AlphaBackup", out _));
		Assert.False(FileTransferTargetsService.IsTargetInsideAnySourceDirectory(sources, @"D:\Archive", out _));
	}

	[Fact]
	public void SelectionRuleMatcher_HandlesWildcardsNegationRegexScopeAndModes() {
		DateTime now = DateTime.UtcNow;
		FileEntry[] entries = [
			new FileEntry("photo1.png", @"C:\T\photo1.png", ".png", FileEntryKind.File, FileAttributes.Normal, 100, now, now),
			new FileEntry("photo1_thumb.png", @"C:\T\photo1_thumb.png", ".png", FileEntryKind.File, FileAttributes.Normal, 20, now, now),
			new FileEntry("Cover.JPG", @"C:\T\Cover.JPG", ".JPG", FileEntryKind.File, FileAttributes.Normal, 200, now, now),
			new FileEntry("png_assets", @"C:\T\png_assets", string.Empty, FileEntryKind.Directory, FileAttributes.Directory, 0, now, now),
			new FileEntry("readme.md", @"C:\T\readme.md", ".md", FileEntryKind.File, FileAttributes.Normal, 50, now, now),
		];

		// 多段通配符 + ! 排除 + 仅文件
		SelectionRuleMatchResult wild = SelectionRuleMatcher.Evaluate(
			entries,
			new SelectionRuleOptions("*.png;*.jpg;!*_thumb*", UseRegex: false, CaseSensitive: false, Scope: SelectionRuleScope.FilesOnly)
		);
		Assert.True(wild.IsValid);
		Assert.Equal([0, 2], wild.MatchedIndices);
		Assert.Equal(2, wild.MatchedFileCount);
		Assert.Equal(0, wild.MatchedFolderCount);

		// 正则 + 区分大小写
		SelectionRuleMatchResult rx = SelectionRuleMatcher.Evaluate(
			entries,
			new SelectionRuleOptions(@"^Cover\.JPG$", UseRegex: true, CaseSensitive: true, Scope: SelectionRuleScope.All)
		);
		Assert.True(rx.IsValid);
		Assert.Equal([2], rx.MatchedIndices);

		// 非法正则优雅报错
		SelectionRuleMatchResult invalid = SelectionRuleMatcher.Evaluate(
			entries,
			new SelectionRuleOptions("[unclosed", UseRegex: true)
		);
		Assert.False(invalid.IsValid);
		Assert.False(string.IsNullOrEmpty(invalid.ErrorMessage));

		// 仅文件夹
		SelectionRuleMatchResult folderOnly = SelectionRuleMatcher.Evaluate(
			entries,
			new SelectionRuleOptions("*png*", UseRegex: false, Scope: SelectionRuleScope.FoldersOnly)
		);
		Assert.Equal([3], folderOnly.MatchedIndices);

		// 替换 / 追加 / 排除组合
		Assert.Equal([0, 2, 4], SelectionRuleMatcher.ComputeResultSelection([4], [0, 2], SelectionRuleApplyMode.Add));
		Assert.Equal([4], SelectionRuleMatcher.ComputeResultSelection([0, 2, 4], [0, 2], SelectionRuleApplyMode.Subtract));
		Assert.Equal([0, 2], SelectionRuleMatcher.ComputeResultSelection([4], [0, 2], SelectionRuleApplyMode.Replace));
	}

	[Fact]
	public void TrySubmitAddressInput_RejectsInvalidAndMissingPathsWithReadableError() {
		Exception? staError = null;
		Thread sta = new(() => {
			try {
				using MainWindowViewModel vm = new();
				Assert.False(vm.TrySubmitAddressInput(@"\Program Files", out string? badFormatErr));
				Assert.False(string.IsNullOrWhiteSpace(badFormatErr));

				string missingDir = @"C:\SFE_Definitely_Missing_Path_" + Guid.NewGuid().ToString("N");
				Assert.False(vm.TrySubmitAddressInput(missingDir, out string? missingErr));
				Assert.Contains(SimpleFileExplorer.Strings.LocalizationManager.FormatText(SimpleFileExplorer.Strings.AppStrings.Nav_Err_PathNotFoundFormat, missingDir), missingErr ?? string.Empty);

				Assert.True(vm.TrySubmitAddressInput("此电脑", out string? thisPcErr));
				Assert.Null(thisPcErr);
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
}
