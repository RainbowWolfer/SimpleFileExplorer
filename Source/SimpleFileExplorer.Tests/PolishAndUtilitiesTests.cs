using RW.Icons;
using SimpleFileExplorer.Controls;
using SimpleFileExplorer.Framework.Configs;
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
				Assert.Contains("槽位 2", vm.StatusMetricsText);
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
}
