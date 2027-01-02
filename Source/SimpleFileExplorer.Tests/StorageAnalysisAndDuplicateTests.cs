using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class StorageAnalysisAndDuplicateTests {
	[Fact]
	public async Task StorageAnalysisService_ThreeStageDuplicateFunnelCatchesMiddleByteDiffPrunesBuildNoiseAndEnforcesRetentionSafety() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M16_Dup_" + Guid.NewGuid().ToString("N"));
		string dirOriginal = Path.Combine(sandbox, "Assets");
		string dirDeepCopy = Path.Combine(sandbox, "Backup", "2026", "Assets");
		string dirBuildNoise = Path.Combine(sandbox, "bin", "Debug");
		_ = Directory.CreateDirectory(dirOriginal);
		_ = Directory.CreateDirectory(dirDeepCopy);
		_ = Directory.CreateDirectory(dirBuildNoise);

		try {
			// 1. 构造 24 KB 大文件：A 与 B 完全相同（真重复）；C 与 A 的首 4KB、尾 4KB 与总长度完全一致，仅中间第 10,000 字节不同！
			// 该用例专门验证第 2 阶段 8KB 边缘指纹碰撞后，第 3 阶段全量流式 XXH3 能 100% 剔除伪重复 C！
			byte[] bigPayloadA = new byte[24576];
			new Random(42).NextBytes(bigPayloadA);
			byte[] bigPayloadMidDiff = (byte[])bigPayloadA.Clone();
			bigPayloadMidDiff[10000] ^= 0xFF;

			string pathA = Path.Combine(dirOriginal, "hero_texture.bin");
			string pathB = Path.Combine(dirDeepCopy, "hero_texture_copy.bin");
			string pathC = Path.Combine(dirOriginal, "hero_texture_modified_mid.bin");
			string pathInBin = Path.Combine(dirBuildNoise, "hero_texture_build_output.bin");

			await File.WriteAllBytesAsync(pathA, bigPayloadA);
			await File.WriteAllBytesAsync(pathB, bigPayloadA);
			await File.WriteAllBytesAsync(pathC, bigPayloadMidDiff);
			await File.WriteAllBytesAsync(pathInBin, bigPayloadA);

			File.SetLastWriteTime(pathA, new DateTime(2026, 5, 1, 10, 0, 0));
			File.SetLastWriteTime(pathB, new DateTime(2026, 12, 20, 18, 30, 0));

			// 2. 构造另一组小文件重复（<= 8KB，第 2 阶段直接一步算出全量 XXH3）
			byte[] smallPayload = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];
			string small1 = Path.Combine(sandbox, "config.dat");
			string small2 = Path.Combine(dirDeepCopy, "config_bak.dat");
			await File.WriteAllBytesAsync(small1, smallPayload);
			await File.WriteAllBytesAsync(small2, smallPayload);

			// 3. 构造唯一大小文件（第 1 阶段直接零 I/O 淘汰）
			await File.WriteAllBytesAsync(Path.Combine(sandbox, "unique.txt"), [99, 100, 101]);

			// 开启应用自定义隐藏规则（默认规则将 bin/Debug 排除在外）
			DuplicateScanReport report = await StorageAnalysisService.Instance.ScanDuplicateFilesAsync(
				sandbox,
				new DuplicateScanOptions(
					MinFileSizeBytes: 1,
					ApplyCustomHideRules: true,
					CustomHideFilter: CompiledCustomHideFilter.Compile(CustomHideRuleModel.CreateDefaultRules())
				),
				cancellationToken: CancellationToken.None
			);

			Assert.Equal(2, report.Groups.Count);
			// 第 1 组必为浪费空间更大的 24 KB 组（仅含 pathA 与 pathB，伪碰撞 pathC 与 bin 目录下的副本均被精准排除！）
			DuplicateFileGroup g1 = report.Groups[0];
			Assert.Equal(24576L, g1.FileSizeBytes);
			Assert.Equal(2, g1.Copies.Count);
			Assert.DoesNotContain(g1.Copies, c => string.Equals(c.FullPath, pathC, StringComparison.OrdinalIgnoreCase));
			Assert.DoesNotContain(g1.Copies, c => string.Equals(c.FullPath, pathInBin, StringComparison.OrdinalIgnoreCase));
			Assert.Equal(24576L + 12L, report.TotalReclaimableBytes);

			// 验证三种智能勾选策略均严格保留每组最优 1 份
			HashSet<string> keepOldest = StorageAnalysisService.Instance.SelectRedundantPathsByStrategy(
				report.Groups,
				DuplicateRetentionStrategy.KeepOldestModified
			);
			Assert.Equal(2, keepOldest.Count);
			Assert.DoesNotContain(pathA, keepOldest);
			Assert.Contains(pathB, keepOldest);

			HashSet<string> keepNewest = StorageAnalysisService.Instance.SelectRedundantPathsByStrategy(
				report.Groups,
				DuplicateRetentionStrategy.KeepNewestModified
			);
			Assert.Equal(2, keepNewest.Count);
			Assert.Contains(pathA, keepNewest);
			Assert.DoesNotContain(pathB, keepNewest);

			HashSet<string> keepShortest = StorageAnalysisService.Instance.SelectRedundantPathsByStrategy(
				report.Groups,
				DuplicateRetentionStrategy.KeepShortestPath
			);
			Assert.DoesNotContain(small1, keepShortest);
			Assert.Contains(small2, keepShortest);

			// 4. 验证空间占用下钻分析（子目录排序、占比总和与前 100 大单文件排行）
			DirectorySpaceAnalysisReport space = await StorageAnalysisService.Instance.AnalyzeDirectorySpaceAsync(
				sandbox,
				includeHidden: false,
				includeProtectedSystem: false,
				cancellationToken: CancellationToken.None
			);
			Assert.True(space.TotalBytes >= (24576L * 4) + 27L);
			Assert.True(space.DirectChildren.Count >= 3);
			Assert.True(space.DirectChildren[0].SizeBytes >= space.DirectChildren[1].SizeBytes);
			Assert.NotEmpty(space.TopLargestFiles);
			Assert.Equal(24576L, space.TopLargestFiles[0].SizeBytes);

			// 5. 模拟外部 MFT 守护尚未刷新 USN 日志时向缓存写入陈旧的 0 B 快照，验证空间分析能自动识破并回退磁盘重算
			Dictionary<string, FolderSizeMetrics> staleZeroBatch = new(StringComparer.OrdinalIgnoreCase) {
				[dirOriginal] = new FolderSizeMetrics(0L, 0L, 0L, DateTime.UtcNow.Ticks),
			};
			FolderSizeService.Instance.InjectIndexedMetricsBatch(staleZeroBatch);

			DirectorySpaceAnalysisReport spaceAfterStaleZero = await StorageAnalysisService.Instance.AnalyzeDirectorySpaceAsync(
				sandbox,
				includeHidden: false,
				includeProtectedSystem: false,
				cancellationToken: CancellationToken.None
			);
			Assert.True(spaceAfterStaleZero.TotalBytes >= (24576L * 4) + 27L);
			Assert.Contains(spaceAfterStaleZero.DirectChildren, c => c.Name == "Assets" && c.SizeBytes >= 24576L * 2);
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
	public void StorageAnalysisDialog_UsesRestrainedDesktopCopyWithoutSloganNoise() {
		Views.Dialogs.StorageAnalysisDialogViewModel vm = new();
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Storage_ScanDuplicates, vm.DuplicateScanButtonText);
		Assert.Equal(string.Empty, vm.DuplicateSummaryText);
		Assert.DoesNotContain("极速", vm.DuplicateScanButtonText, StringComparison.Ordinal);
		Assert.DoesNotContain("查杀", vm.DuplicateEmptyHintText, StringComparison.Ordinal);
		Assert.DoesNotContain("三级漏斗", vm.DuplicateEmptyHintText, StringComparison.Ordinal);

		ShortcutActionDefinition? def = KeyboardShortcutService.GetDefinition(ShortcutActionIds.ToolsStorageAnalysis);
		Assert.NotNull(def);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Shortcut_Title_ToolsStorageAnalysis, def!.Title);
		Assert.DoesNotContain("三级漏斗", def.Description, StringComparison.Ordinal);
	}
}
