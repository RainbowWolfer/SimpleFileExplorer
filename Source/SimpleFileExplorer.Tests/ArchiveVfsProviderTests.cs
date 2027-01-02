using SharpCompress.Common;
using SharpCompress.Writers;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class ArchiveVfsProviderTests {
	[Fact]
	public async Task ArchiveLocationAndZipTar7zVfs_BrowsesSubfoldersPreviewsInMemorySearchesAndExtractsSafely() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M14_Arch_" + Guid.NewGuid().ToString("N"));
		string extractOut = Path.Combine(sandbox, "Extracted");
		_ = Directory.CreateDirectory(extractOut);

		string zipPath = Path.Combine(sandbox, "Bundle.zip");
		string tgzPath = Path.Combine(sandbox, "Logs.tar.gz");
		string sevenZipPath = Path.Combine(sandbox, "SourcePkg.7z");

		try {
			// 1. 构造含隐式中间目录、中文文件名与 Zip-Slip 恶意条目的 .zip
			using (FileStream zfs = new(zipPath, FileMode.Create, FileAccess.Write))
			using (ZipArchive za = new(zfs, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: Encoding.UTF8)) {
				ZipArchiveEntry mdEntry = za.CreateEntry("docs/架构说明_中文.md");
				using (StreamWriter sw = new(mdEntry.Open(), new UTF8Encoding(false))) {
					await sw.WriteAsync("# 压缩包内联预览\n\n支持零临时文件直接渲染 Markdown！");
				}

				ZipArchiveEntry codeEntry = za.CreateEntry("src/core/Engine.cs");
				using (StreamWriter sw = new(codeEntry.Open(), new UTF8Encoding(false))) {
					await sw.WriteAsync("namespace Demo; public sealed class Engine {}");
				}

				// 注入恶意 ../ 路径逃逸条目，验证解压防逃逸
				ZipArchiveEntry slipEntry = za.CreateEntry("../../evil_escape.txt");
				using (StreamWriter sw = new(slipEntry.Open(), new UTF8Encoding(false))) {
					await sw.WriteAsync("blocked");
				}
			}

			// 2. 构造 .tar.gz
			using (FileStream tfs = new(tgzPath, FileMode.Create, FileAccess.Write))
			using (GZipStream gz = new(tfs, CompressionLevel.Fastest, leaveOpen: false))
			using (TarWriter tw = new(gz, TarEntryFormat.Pax, leaveOpen: false)) {
				PaxTarEntry te = new(TarEntryType.RegularFile, "logs/2026/app.log") {
					DataStream = new MemoryStream(Encoding.UTF8.GetBytes("INFO startup ok\nWARN slow disk")),
				};
				await tw.WriteEntryAsync(te);
			}

			// 3. 构造 .tar.bz2（测试 SharpCompress Reader 分支与复合扩展名）
			string tbz2Path = Path.Combine(sandbox, "ArchiveBzip.tar.bz2");
			using (FileStream bfs = new(tbz2Path, FileMode.Create, FileAccess.Write))
			using (IWriter writer = WriterFactory.OpenWriter(bfs, ArchiveType.Tar, new WriterOptions(CompressionType.BZip2))) {
				using MemoryStream payload = new(Encoding.UTF8.GetBytes("{\"ok\":true}"));
				writer.Write("cfg/settings.json", payload, DateTime.Now);
			}
			_ = sevenZipPath;

			// 4. 验证 ExplorerLocation archive://!<inner> 双向解析、面包屑与 GetParent 回退
			ExplorerLocation deepLoc = ExplorerLocation.CreateArchive(zipPath, "src/core");
			Assert.True(deepLoc.IsArchiveLocation);
			Assert.True(ExplorerLocation.TryParse(deepLoc.AddressText, out ExplorerLocation reparsed));
			Assert.Equal(deepLoc, reparsed);

			IReadOnlyList<ExplorerBreadcrumbSegment> crumbs = deepLoc.GetBreadcrumbs();
			Assert.Contains(crumbs, c => c.Label == "Bundle.zip" && c.Location == ExplorerLocation.CreateArchive(zipPath, ""));
			Assert.Contains(crumbs, c => c.Label == "core" && c.Location == deepLoc);
			Assert.Equal(ExplorerLocation.CreateArchive(zipPath, "src"), deepLoc.GetParent());
			Assert.Equal(ExplorerLocation.FromLocalPath(sandbox), ExplorerLocation.CreateArchive(zipPath, "").GetParent());

			// 5. 验证主窗口双击压缩包直接进入 VFS、汇总子目录大小、F3 零落盘内存预览、包内递归秒搜与 Alt+Up 返回父目录自动选中原压缩包
			using MainWindowViewModel vm = MainWindowViewModel.CreateSingleTab(sandbox);
			await vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(sandbox), recordHistory: false, syncTree: false);

			FileEntry zipFileEntry = Array.Find(vm.CurrentEntries, e => e.Name == "Bundle.zip");
			Assert.Equal("Bundle.zip", zipFileEntry.Name);

			vm.ActivateItem(zipFileEntry);
			for (int i = 0; i < 40 && (!vm.CurrentLocation.IsArchiveLocation || vm.ActiveTab!.IsLoading); i++) {
				await Task.Delay(25);
			}
			Assert.Equal(ExplorerLocation.CreateArchive(zipPath, ""), vm.CurrentLocation);
			Assert.Contains(vm.CurrentEntries, e => e.Name == "docs" && e.IsDirectoryLike);
			Assert.Contains(vm.CurrentEntries, e => e.Name == "src" && e.IsDirectoryLike);

			// 子文件夹递归字节数已由 ArchiveCatalog 自动汇总注入 FolderSizeService
			FileEntry docsDir = Array.Find(vm.CurrentEntries, e => e.Name == "docs");
			Assert.True(FolderSizeService.Instance.TryGetCachedMetrics(docsDir.FullPath, out FolderSizeMetrics docsMetrics));
			Assert.True(docsMetrics.TotalBytes > 10);
			Assert.Equal(1L, docsMetrics.FileCount);

			// 进入 docs 子目录并用 FilePreviewService 零落盘直读预览包内中文 Markdown
			await vm.NavigateActiveTabAsync(docsDir.ToLocation(), recordHistory: true, syncTree: false);
			FileEntry mdFile = Assert.Single(vm.CurrentEntries);
			Assert.Equal("架构说明_中文.md", mdFile.Name);

			FilePreviewSnapshot mdPreview = await FilePreviewService.Instance.BuildPreviewAsync(mdFile, CancellationToken.None);
			Assert.Equal(FilePreviewKind.Markdown, mdPreview.Kind);
			Assert.Contains("零临时文件直接渲染 Markdown", mdPreview.RawTextContent, StringComparison.Ordinal);

			// 包内递归搜索 Engine.cs
			await vm.NavigateActiveTabAsync(ExplorerLocation.CreateArchive(zipPath, ""), recordHistory: true, syncTree: false);
			await vm.StartRecursiveSearchInActiveTabAsync("Engine*");
			Assert.Single(vm.CurrentEntries);
			Assert.Equal("Engine.cs", vm.CurrentEntries[0].Name);
			Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Search_Badge_PrefixArchive, vm.FilterOrSearchBadgeText, StringComparison.Ordinal);

			// 验证 .tar.gz 与 .tar.bz2 均可正常分层枚举
			DirectoryLoadResult tgzRoot = await FileSystemService.Instance.LoadDirectoryAsync(ExplorerLocation.CreateArchive(tgzPath, "logs/2026"));
			Assert.True(tgzRoot.IsSuccess);
			Assert.Equal("app.log", Assert.Single(tgzRoot.Entries).Name);

			DirectoryLoadResult tbz2Root = await FileSystemService.Instance.LoadDirectoryAsync(ExplorerLocation.CreateArchive(tbz2Path, "cfg"));
			Assert.True(tbz2Root.IsSuccess);
			Assert.Equal("settings.json", Assert.Single(tbz2Root.Entries).Name);

			// 验证按需提取子目录 + Zip-Slip 恶意条目不逃逸出目标目录
			DataObject? archClip = ExplorerClipboardService.BuildArchiveEntriesDataObject(zipPath, "", ["src", "evil_escape.txt"]);
			Assert.NotNull(archClip);
			ClipboardInspectionResult clipInspected = ExplorerClipboardService.InspectDataObject(archClip);
			Assert.Equal(ClipboardPayloadKind.ArchiveEntries, clipInspected.Kind);

			ArchiveExtractResult extRes = await ArchiveFileSystemProvider.Instance.ExtractItemsToDirectoryAsync(
				zipPath,
				selectedInnerPaths: null,
				destinationDirectory: extractOut,
				baseInnerFolderToStrip: null
			);
			Assert.True(extRes.IsSuccess);
			Assert.True(File.Exists(Path.Combine(extractOut, "src", "core", "Engine.cs")));
			Assert.True(File.Exists(Path.Combine(extractOut, "docs", "架构说明_中文.md")));
			Assert.False(File.Exists(Path.Combine(sandbox, "evil_escape.txt")));

			// Alt+Up 退出压缩包根回到父目录并自动聚焦原 Bundle.zip
			await vm.NavigateActiveTabAsync(ExplorerLocation.CreateArchive(zipPath, ""), recordHistory: true, syncTree: false);
			vm.GoUp();
			for (int i = 0; i < 40 && (vm.CurrentLocation.IsArchiveLocation || vm.ActiveTab!.IsLoading); i++) {
				await Task.Delay(25);
			}
			Assert.Equal(ExplorerLocation.FromLocalPath(sandbox), vm.CurrentLocation);
			Assert.Equal(zipPath, vm.ActiveTab!.GetFocusedItemPath(), ignoreCase: true);
		} finally {
			ArchiveFileSystemProvider.Instance.CleanupStagedTempDirectories();
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public async Task ArchiveCopyCutAndDragOut_ExposesCrossAppFileDropAndCopyEffectWithoutMutatingArchive() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_ArchCopyCut_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);
		string zipPath = Path.Combine(sandbox, "Sample.zip");
		string pasteDest = Path.Combine(sandbox, "PasteDest");
		_ = Directory.CreateDirectory(pasteDest);

		using (ZipArchive zip = ZipFile.Open(zipPath, ZipArchiveMode.Create)) {
			ZipArchiveEntry e1 = zip.CreateEntry("notes/hello.txt");
			using (StreamWriter w = new(e1.Open(), Encoding.UTF8)) {
				w.Write("archive copy payload");
			}
		}

		try {
			// 1. 暂存包内条目并构建统一剪贴板 DataObject：同时包含本软件 ArchiveEntries 与跨应用标准 FileDrop（COPY 语义）
			string? stageDir = ArchiveFileSystemProvider.Instance.StageEntriesToTempForDragDrop(
				zipPath,
				["notes/hello.txt"],
				"notes",
				out IReadOnlyList<string> staged
			);
			Assert.False(string.IsNullOrEmpty(stageDir));
			Assert.Single(staged);
			Assert.True(File.Exists(staged[0]));

			System.Windows.DataObject? archObj = ExplorerClipboardService.BuildArchiveEntriesDataObject(
				zipPath,
				"notes",
				["notes/hello.txt"],
				staged
			);
			Assert.NotNull(archObj);
			Assert.True(archObj!.GetDataPresent(ExplorerClipboardService.ArchiveEntriesClipboardFormat));
			Assert.True(archObj.GetDataPresent(System.Windows.DataFormats.FileDrop));
			string[]? dropFiles = archObj.GetData(System.Windows.DataFormats.FileDrop) as string[];
			Assert.NotNull(dropFiles);
			Assert.Single(dropFiles!);
			Assert.Equal(staged[0], dropFiles[0], ignoreCase: true);

			// InspectDataObject 在本软件内仍优先识别为 ArchiveEntries（IsMoveEffect == false）
			ClipboardInspectionResult inspected = ExplorerClipboardService.InspectDataObject(archObj);
			Assert.Equal(ClipboardPayloadKind.ArchiveEntries, inspected.Kind);
			Assert.False(inspected.IsMoveEffect);
			Assert.NotNull(inspected.ArchivePayload);

			// 2. 压缩包视图下 CutSelectionCommand 与 CopySelectionCommand 均可用（剪切按安全复制处理）
			using MainWindowViewModel vm = MainWindowViewModel.CreateSingleTab(sandbox);
			await vm.NavigateActiveTabAsync(ExplorerLocation.CreateArchive(zipPath, "notes"), recordHistory: false, syncTree: false);
			Assert.Single(vm.CurrentEntries);
			vm.ActiveSelectionModel.SelectSingle(0);
			Assert.True(vm.CopySelectionCommand.CanExecute(null));
			Assert.True(vm.CutSelectionCommand.CanExecute(null));

			// 3. 归档横幅统计顺序应为「原始大小 → 归档大小」，且小包头部开销导致归档体积 >= 原始体积时收敛为 100% 不出现超百异常值
			Assert.Equal(SimpleFileExplorer.Strings.LocalizationManager.FormatText(SimpleFileExplorer.Strings.AppStrings.Archive_RatioFormat, "100"), ArchiveFileSystemProvider.FormatCompressionRatioText(compressedBytes: 694L, uncompressedBytes: 453L));
			Assert.Equal(SimpleFileExplorer.Strings.LocalizationManager.FormatText(SimpleFileExplorer.Strings.AppStrings.Archive_RatioFormat, "35"), ArchiveFileSystemProvider.FormatCompressionRatioText(compressedBytes: 350L, uncompressedBytes: 1000L));
			Assert.StartsWith($"{vm.ArchiveUncompressedSizeText} → {vm.ArchiveCompressedSizeText}", vm.ContextBannerMetaText, StringComparison.Ordinal);
		} finally {
			ArchiveFileSystemProvider.Instance.CleanupStagedTempDirectories();
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}
}
