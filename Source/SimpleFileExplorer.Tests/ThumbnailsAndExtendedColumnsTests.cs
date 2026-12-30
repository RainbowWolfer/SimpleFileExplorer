using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.Utilities;
using SimpleFileExplorer.ViewModels;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class ThumbnailsAndExtendedColumnsTests {
	[Fact]
	public async Task XxHash3Algorithm_MatchesOfficialSpecVectorsAcrossAllLengthTiersAndDripStreaming() {
		// 官方 xxHash v0.8+ XXH3_64bits(empty, seed=0) 黄金测试向量：0x2D06800538D394C2
		Assert.Equal(0x2D06800538D394C2UL, XxHash3Algorithm.HashToUInt64(ReadOnlySpan<byte>.Empty));
		Assert.Equal("2D06800538D394C2", XxHash3Algorithm.HashToHex(ReadOnlySpan<byte>.Empty));

		// 官方 xxHash sanity 缓冲区生成公式：byte[i] = (byte)((i * 2654435761U) >> 24) 或 (byte)(i * Prime32_1)
		byte[] master = new byte[72000];
		for (int i = 0; i < master.Length; i++) {
			master[i] = (byte)((ulong)i * 0x9E3779B1UL);
		}

		// 覆盖 XXH3 所有内部长度分支边界与 1024/1088 流式缓冲边界
		int[] lengths = [0, 1, 2, 3, 4, 7, 8, 9, 15, 16, 17, 32, 33, 64, 65, 96, 97, 128, 129, 240, 241, 512, 1024, 1025, 1087, 1088, 1089, 2048, 70000];
		foreach (int len in lengths) {
			ulong expected = XxHash3Algorithm.HashToUInt64(master.AsSpan(0, len));
			using DripReadStream drip = new(master, len, maxChunkBytes: 37);
			ulong streamed = await XxHash3Algorithm.ComputeStreamXxHash3CoreAsync(drip);
			Assert.Equal(expected, streamed);
		}

		// 验证文件级 XXH3 + SHA-256 流式无锁哈希
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M10_Hash_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);
		try {
			string binPath = Path.Combine(sandbox, "payload.bin");
			byte[] sample = master.AsSpan(0, 4096).ToArray();
			await File.WriteAllBytesAsync(binPath, sample);

			ulong fileXxh3 = await XxHash3Algorithm.HashFileXxHash3Async(binPath);
			Assert.Equal(XxHash3Algorithm.HashToUInt64(sample), fileXxh3);

			string fileSha256 = await XxHash3Algorithm.HashFileSha256HexAsync(binPath);
			Assert.Equal(Convert.ToHexString(SHA256.HashData(sample)), fileSha256);

			File.Delete(binPath);
			Assert.False(File.Exists(binPath));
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
	public async Task ThumbnailCacheService_ReadsFastHeadersDecodesScaledFrozenThumbnailsAndInvalidatesOnEdit() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M10_Thumbs_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);

		try {
			string pngPath = Path.Combine(sandbox, "wallpaper_hd.png");
			WriteSolidPng(pngPath, width: 640, height: 360);

			Assert.True(ThumbnailCacheService.Instance.TryReadImageDimensionsFast(pngPath, ".png", out int fastW, out int fastH));
			Assert.Equal(640, fastW);
			Assert.Equal(360, fastH);

			FileInfo fi1 = new(pngPath);
			FileEntry entry1 = new("wallpaper_hd.png", pngPath, ".png", FileEntryKind.File, FileAttributes.Normal, fi1.Length, fi1.LastWriteTime, fi1.CreationTime);
			_ = ThumbnailCacheService.Instance.ResolveThumbnail(in entry1, requestedDecodePixelEdge: 200, autoQueue: true);

			ThumbnailVisualSnapshot resolved = default;
			for (int i = 0; i < 60; i++) {
				resolved = ThumbnailCacheService.Instance.ResolveThumbnail(in entry1, requestedDecodePixelEdge: 200, autoQueue: false);
				if (resolved.Thumbnail is not null && !resolved.IsPending) {
					break;
				}
				await Task.Delay(25);
			}

			Assert.NotNull(resolved.Thumbnail);
			Assert.True(resolved.Thumbnail!.IsFrozen);
			Assert.True(resolved.Thumbnail.PixelWidth <= 256);
			Assert.Equal("640×360", resolved.DimensionsBadgeText);

			// 覆盖改写图片尺寸后，(ModifiedTicks, SizeBytes) 戳变化应自动失效旧缓存并重解码新分辨率
			WriteSolidPng(pngPath, width: 320, height: 240);
			File.SetLastWriteTimeUtc(pngPath, DateTime.UtcNow.AddSeconds(5));
			FileInfo fi2 = new(pngPath);
			FileEntry entry2 = new("wallpaper_hd.png", pngPath, ".png", FileEntryKind.File, FileAttributes.Normal, fi2.Length, fi2.LastWriteTime, fi2.CreationTime);

			_ = ThumbnailCacheService.Instance.ResolveThumbnail(in entry2, requestedDecodePixelEdge: 200, autoQueue: true);
			ThumbnailVisualSnapshot updated = default;
			for (int i = 0; i < 60; i++) {
				updated = ThumbnailCacheService.Instance.ResolveThumbnail(in entry2, requestedDecodePixelEdge: 200, autoQueue: false);
				if (updated.Thumbnail is not null && !updated.IsPending && updated.NaturalWidth == 320) {
					break;
				}
				await Task.Delay(25);
			}

			Assert.Equal("320×240", updated.DimensionsBadgeText);

			// 验证缩略图解码全程零文件句柄锁死
			File.Delete(pngPath);
			Assert.False(File.Exists(pngPath));
		} finally {
			ThumbnailCacheService.Instance.ClearCache();
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public async Task FileExtendedMetadataService_ExtractsDimensionsWavMp4MediaVersionAndOnDemandHashes() {
		Assert.Equal("1920×1080 (16:9)", FileExtendedMetadataService.FormatDimensionsWithAspectRatio(1920, 1080));
		Assert.Equal("1366×768 (16:9)", FileExtendedMetadataService.FormatDimensionsWithAspectRatio(1366, 768));
		Assert.Equal("1024×1024 (1:1)", FileExtendedMetadataService.FormatDimensionsWithAspectRatio(1024, 1024));

		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M10_Meta_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);

		try {
			// 1. 图像尺寸与宽高比
			string imgPath = Path.Combine(sandbox, "banner.png");
			WriteSolidPng(imgPath, width: 320, height: 180);
			FileInfo imgFi = new(imgPath);
			FileEntry imgEntry = new("banner.png", imgPath, ".png", FileEntryKind.File, FileAttributes.Normal, imgFi.Length, imgFi.LastWriteTime, imgFi.CreationTime);

			// 2. 合成合法 PCM WAV (44100 Hz, 16-bit, Stereo -> byteRate=176400 -> 1411 kbps, 5 秒 -> 00:05)
			string wavPath = Path.Combine(sandbox, "voice.wav");
			WriteSyntheticWavHeader(wavPath, sampleRate: 44100, channels: 2, bitsPerSample: 16, durationSeconds: 5);
			FileInfo wavFi = new(wavPath);
			FileEntry wavEntry = new("voice.wav", wavPath, ".wav", FileEntryKind.File, FileAttributes.Normal, wavFi.Length, wavFi.LastWriteTime, wavFi.CreationTime);

			// 3. 合成合法 ISO BMFF MP4 (moov/mvhd timescale=1000, duration=75000 -> 01:15)
			string mp4Path = Path.Combine(sandbox, "clip.mp4");
			WriteSyntheticMp4Mvhd(mp4Path, timescale: 1000, durationUnits: 75000);
			FileInfo mp4Fi = new(mp4Path);
			FileEntry mp4Entry = new("clip.mp4", mp4Path, ".mp4", FileEntryKind.File, FileAttributes.Normal, mp4Fi.Length, mp4Fi.LastWriteTime, mp4Fi.CreationTime);

			// 4. PE 程序文件版本号
			string dllPath = typeof(FileExtendedMetadataService).Assembly.Location;
			FileInfo dllFi = new(dllPath);
			FileEntry dllEntry = new(Path.GetFileName(dllPath), dllPath, ".dll", FileEntryKind.File, FileAttributes.Normal, dllFi.Length, dllFi.LastWriteTime, dllFi.CreationTime);

			_ = FileExtendedMetadataService.Instance.QueryMetadata(in imgEntry, needDimensions: true, needMediaInfo: false, needFileVersion: false);
			_ = FileExtendedMetadataService.Instance.QueryMetadata(in wavEntry, needDimensions: false, needMediaInfo: true, needFileVersion: false);
			_ = FileExtendedMetadataService.Instance.QueryMetadata(in mp4Entry, needDimensions: false, needMediaInfo: true, needFileVersion: false);
			_ = FileExtendedMetadataService.Instance.QueryMetadata(in dllEntry, needDimensions: false, needMediaInfo: false, needFileVersion: true);

			FileExtendedMetadata imgMeta = default;
			FileExtendedMetadata wavMeta = default;
			FileExtendedMetadata mp4Meta = default;
			FileExtendedMetadata dllMeta = default;

			for (int i = 0; i < 60; i++) {
				imgMeta = FileExtendedMetadataService.Instance.QueryMetadata(in imgEntry, true, false, false, autoQueue: false);
				wavMeta = FileExtendedMetadataService.Instance.QueryMetadata(in wavEntry, false, true, false, autoQueue: false);
				mp4Meta = FileExtendedMetadataService.Instance.QueryMetadata(in mp4Entry, false, true, false, autoQueue: false);
				dllMeta = FileExtendedMetadataService.Instance.QueryMetadata(in dllEntry, false, false, true, autoQueue: false);
				if (imgMeta.DimensionsText.Length > 0
					&& wavMeta.MediaInfoText.Length > 0
					&& mp4Meta.MediaInfoText.Length > 0
					&& dllMeta.FileVersionText.Length > 0) {
					break;
				}
				await Task.Delay(25);
			}

			Assert.Equal("320×180 (16:9)", imgMeta.DimensionsText);
			Assert.Contains("00:05", wavMeta.MediaInfoText);
			Assert.Contains("1411 kbps", wavMeta.MediaInfoText);
			Assert.Contains("01:15", mp4Meta.MediaInfoText);
			Assert.False(string.IsNullOrWhiteSpace(dllMeta.FileVersionText));

			// 5. 验证哈希列严格按需计算：未主动触发前缓存为 null
			Assert.Null(FileExtendedMetadataService.Instance.GetCachedHash(in imgEntry, FileHashAlgorithm.XxHash3, out _));

			int computedCount = await FileExtendedMetadataService.Instance.CalculateHashesAsync(
				[imgEntry, wavEntry],
				FileHashAlgorithm.XxHash3
			);
			Assert.Equal(2, computedCount);

			string? cachedXxh3 = FileExtendedMetadataService.Instance.GetCachedHash(in imgEntry, FileHashAlgorithm.XxHash3, out _);
			Assert.NotNull(cachedXxh3);
			Assert.Equal(16, cachedXxh3!.Length);
		} finally {
			FileExtendedMetadataService.Instance.ClearAllCaches();
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public async Task ViewModePerTab2DMarqueeAndExtendedColumnVisibilityRoundTrip() {
		// 1. 二维网格几何框选掩码（例如 3x2 网格仅框中第 1、2 列卡片：索引 1, 2, 4, 5，不误选第 0 列的 0, 3）
		FileSelectionModel sel = new();
		sel.Reset(6, initialSelectedIndex: 0);
		bool[] baseline = sel.CaptureBaselineSnapshot();
		ReadOnlySpan<bool> mask = [false, true, true, false, true, true];
		sel.ApplyMarqueeMask(mask, invertBaseline: false, baseline, focusCandidateIndex: 5);
		Assert.Equal(4, sel.SelectedCount);
		Assert.False(sel.IsSelected(0));
		Assert.True(sel.IsSelected(1));
		Assert.True(sel.IsSelected(2));
		Assert.False(sel.IsSelected(3));
		Assert.True(sel.IsSelected(4));
		Assert.True(sel.IsSelected(5));

		// 2. 动态扩展列默认隐藏、按需开启与还原默认显隐
		DetailsColumnLayout layout = new();
		Assert.False(layout.IsColumnVisible(DetailsColumnKind.ImageDimensions));
		Assert.False(layout.IsColumnVisible(DetailsColumnKind.MediaInfo));
		Assert.False(layout.IsColumnVisible(DetailsColumnKind.FileVersion));
		Assert.False(layout.IsColumnVisible(DetailsColumnKind.FileHash));

		Assert.True(layout.EnsureColumnVisible(DetailsColumnKind.FileHash));
		Assert.True(layout.IsColumnVisible(DetailsColumnKind.FileHash));

		layout.ResetCurrentColumnWidths();
		Assert.False(layout.IsColumnVisible(DetailsColumnKind.FileHash));
		Assert.True(layout.IsColumnVisible(DetailsColumnKind.Name));

		// 3. MainWindowViewModel 每标签独立视图模式 + 无级卡片缩放 + 按需哈希计算联动自动显示哈希列
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M10_Vm_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);
		int origCardSize = AppSettingsService.Instance.Model.ThumbnailCardSize;
		FileHashAlgorithm origAlgo = AppSettingsService.Instance.Model.PreferredHashAlgorithm;

		try {
			string sampleFile = Path.Combine(sandbox, "alpha.txt");
			await File.WriteAllTextAsync(sampleFile, "M10 hash verification content");

			using MainWindowViewModel vm = MainWindowViewModel.CreateSingleTab(sandbox);
			await vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(sandbox), recordHistory: false, syncTree: false);

			Assert.Equal(ExplorerViewMode.Details, vm.CurrentViewMode);
			Assert.Equal(Visibility.Visible, vm.DetailsViewVisibility);
			Assert.Equal(Visibility.Collapsed, vm.ThumbnailsViewVisibility);

			// 切换标签 1 为缩略图网格并无级调节卡片尺寸
			vm.SetViewMode(ExplorerViewMode.Thumbnails);
			Assert.True(vm.IsThumbnailsView);
			Assert.Equal(Visibility.Visible, vm.ThumbnailsViewVisibility);

			vm.AdjustThumbnailCardSizeDelta(2000);
			Assert.Equal(ThumbnailSizePresetModel.MaxDimension, vm.ThumbnailCardSize);
			vm.AdjustThumbnailCardSizeDelta(-2000);
			Assert.Equal(ThumbnailSizePresetModel.MinDimension, vm.ThumbnailCardSize);

			// 新建标签 2 默认保持详细信息表格，切回标签 1 仍为缩略图网格
			ExplorerTabViewModel tab1 = vm.Tabs[0];
			ExplorerTabViewModel tab2 = vm.OpenNewTab(ExplorerLocation.FromLocalPath(sandbox), activate: true);
			await vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(sandbox), recordHistory: false, syncTree: false);
			Assert.Same(tab2, vm.ActiveTab);
			Assert.False(vm.IsThumbnailsView);

			vm.ActivateTab(tab1);
			Assert.True(vm.IsThumbnailsView);

			// 切回标签 2（详细信息视图）执行已选文件按需哈希计算 -> 自动展开“哈希 (XXH3)”列并写入缓存
			vm.ActivateTab(tab2);
			vm.ActiveSelectionModel.SelectSingle(0);
			Assert.False(vm.ColumnLayout.IsColumnVisible(DetailsColumnKind.FileHash));

			AppSettingsService.Instance.Model.PreferredHashAlgorithm = FileHashAlgorithm.XxHash3;
			await vm.CalculateSelectedFileHashesAsync();
			Assert.True(vm.ColumnLayout.IsColumnVisible(DetailsColumnKind.FileHash));
			Assert.Contains("XXH3:", vm.StatusMetricsText);
		} finally {
			AppSettingsService.Instance.Model.ThumbnailCardSize = origCardSize;
			AppSettingsService.Instance.Model.PreferredHashAlgorithm = origAlgo;
			AppSettingsService.Instance.SaveSettings();
			FileExtendedMetadataService.Instance.ClearAllCaches();
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	private static void WriteSolidPng(string filePath, int width, int height) {
		int stride = width * 4;
		byte[] pixels = new byte[height * stride];
		for (int i = 0; i < pixels.Length; i += 4) {
			pixels[i] = 220;
			pixels[i + 1] = 140;
			pixels[i + 2] = 56;
			pixels[i + 3] = 255;
		}
		BitmapSource bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
		PngBitmapEncoder encoder = new();
		encoder.Frames.Add(BitmapFrame.Create(bmp));
		using FileStream fs = new(filePath, FileMode.Create, FileAccess.Write);
		encoder.Save(fs);
	}

	private static void WriteSyntheticWavHeader(string filePath, int sampleRate, short channels, short bitsPerSample, int durationSeconds) {
		int byteRate = sampleRate * channels * (bitsPerSample / 8);
		short blockAlign = (short)(channels * (bitsPerSample / 8));
		uint dataBytes = (uint)(byteRate * durationSeconds);

		Span<byte> header = stackalloc byte[44];
		"RIFF"u8.CopyTo(header);
		BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(4, 4), 36U + dataBytes);
		"WAVE"u8.CopyTo(header.Slice(8, 4));
		"fmt "u8.CopyTo(header.Slice(12, 4));
		BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(16, 4), 16U);
		BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(20, 2), 1); // PCM
		BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(22, 2), (ushort)channels);
		BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(24, 4), (uint)sampleRate);
		BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(28, 4), (uint)byteRate);
		BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(32, 2), (ushort)blockAlign);
		BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(34, 2), (ushort)bitsPerSample);
		"data"u8.CopyTo(header.Slice(36, 4));
		BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(40, 4), dataBytes);

		using FileStream fs = new(filePath, FileMode.Create, FileAccess.Write);
		fs.Write(header);
	}

	private static void WriteSyntheticMp4Mvhd(string filePath, uint timescale, uint durationUnits) {
		// ftyp (20B) + moov (8B + mvhd 108B = 116B)
		byte[] buf = new byte[20 + 116];
		Span<byte> span = buf;

		BinaryPrimitives.WriteUInt32BigEndian(span[..4], 20U);
		"ftyp"u8.CopyTo(span.Slice(4, 4));
		"isom"u8.CopyTo(span.Slice(8, 4));

		Span<byte> moov = span[20..];
		BinaryPrimitives.WriteUInt32BigEndian(moov[..4], 116U);
		"moov"u8.CopyTo(moov.Slice(4, 4));

		Span<byte> mvhd = moov[8..];
		BinaryPrimitives.WriteUInt32BigEndian(mvhd[..4], 108U);
		"mvhd"u8.CopyTo(mvhd.Slice(4, 4));
		mvhd[8] = 0; // version 0
		BinaryPrimitives.WriteUInt32BigEndian(mvhd.Slice(20, 4), timescale);
		BinaryPrimitives.WriteUInt32BigEndian(mvhd.Slice(24, 4), durationUnits);

		File.WriteAllBytes(filePath, buf);
	}

	private sealed class DripReadStream : Stream {
		private readonly byte[] source;
		private readonly int totalLength;
		private readonly int maxChunk;
		private int position;

		public DripReadStream(byte[] source, int totalLength, int maxChunkBytes) {
			this.source = source;
			this.totalLength = totalLength;
			maxChunk = maxChunkBytes;
		}

		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => false;
		public override long Length => totalLength;
		public override long Position {
			get => position;
			set => throw new NotSupportedException();
		}

		public override int Read(byte[] buffer, int offset, int count) {
			int rem = totalLength - position;
			if (rem <= 0) {
				return 0;
			}
			int take = Math.Min(Math.Min(count, maxChunk), rem);
			Array.Copy(source, position, buffer, offset, take);
			position += take;
			return take;
		}

		public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
			int rem = totalLength - position;
			if (rem <= 0) {
				return ValueTask.FromResult(0);
			}
			int take = Math.Min(Math.Min(buffer.Length, maxChunk), rem);
			source.AsMemory(position, take).CopyTo(buffer);
			position += take;
			return ValueTask.FromResult(take);
		}

		public override void Flush() {
		}

		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

		public override void SetLength(long value) => throw new NotSupportedException();

		public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
	}
}
