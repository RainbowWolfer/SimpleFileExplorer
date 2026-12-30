using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class FolderSizeAndFormattingTests {
	[Fact]
	public void FormatSizeByMode_CoversAllNineUnitModesAccurately() {
		Assert.Equal(string.Empty, FileFormatHelper.FormatSizeByMode(-1, FileSizeUnitMode.KbCeiling));

		// 1. KB (向上取整)
		Assert.Equal("0 KB", FileFormatHelper.FormatSizeByMode(0, FileSizeUnitMode.KbCeiling));
		Assert.Equal("1 KB", FileFormatHelper.FormatSizeByMode(1, FileSizeUnitMode.KbCeiling));
		Assert.Equal("1 KB", FileFormatHelper.FormatSizeByMode(1024, FileSizeUnitMode.KbCeiling));
		Assert.Equal("2 KB", FileFormatHelper.FormatSizeByMode(1025, FileSizeUnitMode.KbCeiling));
		Assert.Equal("1,234 KB", FileFormatHelper.FormatSizeByMode(1234L * 1024L, FileSizeUnitMode.KbCeiling));

		// 2. 动态自适应 & 动态取整
		Assert.Equal("512 B", FileFormatHelper.FormatSizeByMode(512, FileSizeUnitMode.Dynamic));
		Assert.Equal("1.50 MB", FileFormatHelper.FormatSizeByMode(1536L * 1024L, FileSizeUnitMode.Dynamic));
		Assert.Equal("2 MB", FileFormatHelper.FormatSizeByMode(1536L * 1024L, FileSizeUnitMode.DynamicRounded));

		// 3. 字节（千分位）与原始字节数
		Assert.Equal("1,234,567 B", FileFormatHelper.FormatSizeByMode(1234567, FileSizeUnitMode.BytesFormatted));
		Assert.Equal("1234567", FileFormatHelper.FormatSizeByMode(1234567, FileSizeUnitMode.RawBytes));

		// 4. 固定单位 KB / MB / GB / TB
		Assert.Equal("1.50 KB", FileFormatHelper.FormatSizeByMode(1536, FileSizeUnitMode.FixedKb));
		Assert.Equal("2.50 MB", FileFormatHelper.FormatSizeByMode(2560L * 1024L, FileSizeUnitMode.FixedMb));
		Assert.Equal("1.25 GB", FileFormatHelper.FormatSizeByMode(1280L * 1024L * 1024L, FileSizeUnitMode.FixedGb));
		Assert.Equal("2.00 TB", FileFormatHelper.FormatSizeByMode(2L * 1024L * 1024L * 1024L * 1024L, FileSizeUnitMode.FixedTb));
	}

	[Fact]
	public void AppSettingsModel_StatusBarSizeUnitMode_DefaultsToDynamicIndependentlyOfListUnitMode() {
		AppSettingsModel model = new();
		Assert.Equal(FileSizeUnitMode.KbCeiling, model.SizeUnitMode);
		Assert.Equal(FileSizeUnitMode.Dynamic, model.StatusBarSizeUnitMode);

		long sampleBytes = 137_298L * 1024L;
		Assert.Equal("137,298 KB", FileFormatHelper.FormatSizeByMode(sampleBytes, model.SizeUnitMode));
		Assert.Equal("134 MB", FileFormatHelper.FormatSizeByMode(sampleBytes, model.StatusBarSizeUnitMode));
		Assert.Equal("2.63 MB", FileFormatHelper.FormatSizeByMode(2_690L * 1024L, model.StatusBarSizeUnitMode));
	}

	[Fact]
	public void ComputeMagnitudeBlockSpec_FollowsBinaryTierOrderOfMagnitude() {
		MagnitudeBlockSpec zeroSpec = FileFormatHelper.ComputeMagnitudeBlockSpec(0);
		Assert.Equal(0, zeroSpec.FullBlockCount);
		Assert.Equal(0.0, zeroSpec.TrailingPartialFillRatio);

		MagnitudeBlockSpec subKbSpec = FileFormatHelper.ComputeMagnitudeBlockSpec(200);
		Assert.Equal(0, subKbSpec.FullBlockCount);
		Assert.InRange(subKbSpec.TrailingPartialFillRatio, 0.16, 0.94);

		MagnitudeBlockSpec kb34Spec = FileFormatHelper.ComputeMagnitudeBlockSpec(34L * 1024L);
		MagnitudeBlockSpec kb209Spec = FileFormatHelper.ComputeMagnitudeBlockSpec(209L * 1024L);
		Assert.Equal(1, kb34Spec.FullBlockCount);
		Assert.Equal(1, kb209Spec.FullBlockCount);
		Assert.True(kb209Spec.TrailingPartialFillRatio > kb34Spec.TrailingPartialFillRatio);

		MagnitudeBlockSpec mbSpec = FileFormatHelper.ComputeMagnitudeBlockSpec(16L * 1024L * 1024L);
		Assert.Equal(2, mbSpec.FullBlockCount);
		Assert.True(mbSpec.TrailingPartialFillRatio > 0.0);

		MagnitudeBlockSpec gbSpec = FileFormatHelper.ComputeMagnitudeBlockSpec(4L * 1024L * 1024L * 1024L);
		Assert.Equal(3, gbSpec.FullBlockCount);
		Assert.True(gbSpec.TrailingPartialFillRatio > 0.0);

		MagnitudeBlockSpec tbSpec = FileFormatHelper.ComputeMagnitudeBlockSpec(3L * 1024L * 1024L * 1024L * 1024L);
		Assert.Equal(4, tbSpec.FullBlockCount);
		Assert.True(tbSpec.TrailingPartialFillRatio > 0.0);

		MagnitudeBlockSpec pbSpec = FileFormatHelper.ComputeMagnitudeBlockSpec(2L * 1024L * 1024L * 1024L * 1024L * 1024L);
		Assert.Equal(5, pbSpec.FullBlockCount);
		Assert.Equal(0.0, pbSpec.TrailingPartialFillRatio);
	}

	[Fact]
	public async Task FolderSizeService_ComputesCountsSkipsJunctionsPersistsAndInvalidatesAncestors() {
		string sandboxRoot = Path.Combine(Path.GetTempPath(), "SFE_FolderSize_" + Guid.NewGuid().ToString("N"));
		string cacheFile = Path.Combine(sandboxRoot, "FolderSizeCache.json");
		string alphaDir = Path.Combine(sandboxRoot, "Alpha");
		string alphaNested = Path.Combine(alphaDir, "Nested");
		string alphaEmptySub = Path.Combine(alphaDir, "EmptySub");
		string externalTarget = Path.Combine(sandboxRoot, "ExternalTarget");
		string junctionInAlpha = Path.Combine(alphaDir, "JunctionLink");
		string betaDir = Path.Combine(sandboxRoot, "Beta");

		bool prevCacheFlag = AppSettingsService.Instance.Model.CacheFolderSizes;
		AppSettingsService.Instance.Model.CacheFolderSizes = true;

		try {
			_ = Directory.CreateDirectory(alphaNested);
			_ = Directory.CreateDirectory(alphaEmptySub);
			_ = Directory.CreateDirectory(externalTarget);
			_ = Directory.CreateDirectory(betaDir);

			await File.WriteAllBytesAsync(Path.Combine(alphaDir, "root.bin"), new byte[1500]);
			await File.WriteAllBytesAsync(Path.Combine(alphaNested, "child1.bin"), new byte[2500]);
			await File.WriteAllBytesAsync(Path.Combine(alphaNested, "child2.bin"), new byte[1000]);
			await File.WriteAllBytesAsync(Path.Combine(externalTarget, "huge_external.bin"), new byte[90000]);
			await File.WriteAllBytesAsync(Path.Combine(betaDir, "b.bin"), new byte[777]);

			// 创建目录联接（Junction / ReparsePoint），验证扫描时自动计入子目录个数但不跨重解析点重复累计字节与文件数
			bool junctionCreated = TryCreateDirectoryJunction(junctionInAlpha, externalTarget);

			FolderSizeService svc = new(cacheFile, autoLoadFromDisk: false);
			await svc.CalculateFoldersAsync([alphaDir, alphaNested, betaDir]);

			Assert.True(svc.TryGetCachedMetrics(alphaDir, out FolderSizeMetrics alphaMetrics));
			Assert.Equal(5000L, alphaMetrics.TotalBytes);
			Assert.Equal(3L, alphaMetrics.FileCount);
			Assert.Equal(junctionCreated ? 3L : 2L, alphaMetrics.SubdirectoryCount);
			Assert.False(alphaMetrics.IsPartialInProgress);

			Assert.True(svc.TryGetCachedMetrics(betaDir, out FolderSizeMetrics betaMetrics));
			Assert.Equal(777L, betaMetrics.TotalBytes);
			Assert.Equal(1L, betaMetrics.FileCount);

			// 跨重启持久化落盘与重新加载验证
			svc.FlushPersistedCacheNow();
			Assert.True(File.Exists(cacheFile));

			FolderSizeService reloaded = new(cacheFile, autoLoadFromDisk: true);
			Assert.True(reloaded.TryGetCachedMetrics(alphaDir, out FolderSizeMetrics reloadedAlpha));
			Assert.Equal(5000L, reloadedAlpha.TotalBytes);
			Assert.Equal(3L, reloadedAlpha.FileCount);

			// 修改深层子目录时，自动向上级联失效子目录与父目录缓存，但保留兄弟目录 Beta
			reloaded.InvalidateAffectedPathsAndAncestors([Path.Combine(alphaNested, "new.txt")]);
			Assert.False(reloaded.TryGetCachedMetrics(alphaNested, out _));
			Assert.False(reloaded.TryGetCachedMetrics(alphaDir, out _));
			Assert.True(reloaded.TryGetCachedMetrics(betaDir, out _));

			// 清除当前父目录直接子项缓存
			reloaded.ClearDirectoryChildrenCache(sandboxRoot);
			Assert.False(reloaded.TryGetCachedMetrics(betaDir, out _));
		} finally {
			AppSettingsService.Instance.Model.CacheFolderSizes = prevCacheFlag;
			TryDeleteSandboxDirectory(sandboxRoot, junctionInAlpha);
		}
	}

	[Fact]
	public async Task FolderSizeService_PreCancelledToken_DoesNotPolluteCache() {
		string sandboxRoot = Path.Combine(Path.GetTempPath(), "SFE_FolderCancel_" + Guid.NewGuid().ToString("N"));
		string targetDir = Path.Combine(sandboxRoot, "Work");
		try {
			_ = Directory.CreateDirectory(targetDir);
			await File.WriteAllBytesAsync(Path.Combine(targetDir, "a.dat"), new byte[4096]);

			FolderSizeService svc = new(Path.Combine(sandboxRoot, "cache.json"), autoLoadFromDisk: false);
			using CancellationTokenSource cts = new();
			cts.Cancel();

			await svc.CalculateFoldersAsync([targetDir], cancellationToken: cts.Token);
			Assert.False(svc.TryGetCachedMetrics(targetDir, out _));
		} finally {
			TryDeleteSandboxDirectory(sandboxRoot, junctionPath: null);
		}
	}

	[Fact]
	public void FileEntryComparer_SizeSort_RanksCalculatedFoldersAheadOfUncalculatedInBothDirections() {
		Dictionary<string, long> folderSizes = new(StringComparer.OrdinalIgnoreCase) {
			[@"D:\Test\DirSmall"] = 20_480L,
			[@"D:\Test\DirLarge"] = 512_000L,
		};

		long ResolveSize(FileEntry entry) {
			if (entry.Kind == FileEntryKind.Directory) {
				return folderSizes.TryGetValue(entry.FullPath, out long s) ? s : -1L;
			}
			return entry.SizeBytes;
		}

		FileEntry[] sample = [
			new FileEntry("FileHuge.zip", @"D:\Test\FileHuge.zip", ".zip", FileEntryKind.File, FileAttributes.Normal, 9_000_000L, default, default),
			new FileEntry("DirUnknown", @"D:\Test\DirUnknown", string.Empty, FileEntryKind.Directory, FileAttributes.Directory, -1L, default, default),
			new FileEntry("DirLarge", @"D:\Test\DirLarge", string.Empty, FileEntryKind.Directory, FileAttributes.Directory, -1L, default, default),
			new FileEntry("FileSmall.txt", @"D:\Test\FileSmall.txt", ".txt", FileEntryKind.File, FileAttributes.Normal, 1_024L, default, default),
			new FileEntry("DirSmall", @"D:\Test\DirSmall", string.Empty, FileEntryKind.Directory, FileAttributes.Directory, -1L, default, default),
		];

		FileEntry[] asc = (FileEntry[])sample.Clone();
		Array.Sort(asc, new FileEntryComparer(new FileSortOptions(FileSortColumn.Size, Ascending: true, FoldersFirst: true), effectiveSizeResolver: ResolveSize));
		Assert.Equal(["DirSmall", "DirLarge", "DirUnknown", "FileSmall.txt", "FileHuge.zip"], Array.ConvertAll(asc, static e => e.Name));

		FileEntry[] desc = (FileEntry[])sample.Clone();
		Array.Sort(desc, new FileEntryComparer(new FileSortOptions(FileSortColumn.Size, Ascending: false, FoldersFirst: true), effectiveSizeResolver: ResolveSize));
		Assert.Equal(["DirLarge", "DirSmall", "DirUnknown", "FileHuge.zip", "FileSmall.txt"], Array.ConvertAll(desc, static e => e.Name));
	}

	[Fact]
	public void DetailsColumnLayout_MigratesUntouchedLegacy84PxSizeColumnWidth() {
		DetailsColumnLayout layout = new();
		layout.ApplySnapshots(
			dirSnap: [new ColumnStateSnapshot(DetailsColumnKind.Size, 84.0, true)],
			pcSnap: [new ColumnStateSnapshot(DetailsColumnKind.Size, 96.0, true)],
			searchSnap: [new ColumnStateSnapshot(DetailsColumnKind.Size, 212.0, true)]
		);

		double dirSizeWidth = 0.0;
		foreach (DetailsColumnDefinition col in layout.VisibleColumns) {
			if (col.Kind == DetailsColumnKind.Size) {
				dirSizeWidth = col.Width;
			}
		}
		Assert.Equal(164.0, dirSizeWidth);

		layout.SetColumnMode(DetailsColumnMode.SearchResults);
		double searchSizeWidth = 0.0;
		foreach (DetailsColumnDefinition col in layout.VisibleColumns) {
			if (col.Kind == DetailsColumnKind.Size) {
				searchSizeWidth = col.Width;
			}
		}
		Assert.Equal(212.0, searchSizeWidth);
	}

	private static bool TryCreateDirectoryJunction(string linkPath, string targetPath) {
		try {
			ProcessStartInfo psi = new("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"") {
				CreateNoWindow = true,
				UseShellExecute = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
			};
			using Process? proc = Process.Start(psi);
			if (proc is null) {
				return false;
			}
			proc.WaitForExit(3000);
			return proc.ExitCode == 0 && Directory.Exists(linkPath);
		} catch {
			return false;
		}
	}

	private static void TryDeleteSandboxDirectory(string sandboxRoot, string? junctionPath) {
		try {
			if (!string.IsNullOrEmpty(junctionPath) && Directory.Exists(junctionPath)) {
				Directory.Delete(junctionPath, recursive: false);
			}
			if (Directory.Exists(sandboxRoot)) {
				Directory.Delete(sandboxRoot, recursive: true);
			}
		} catch {
		}
	}
}
