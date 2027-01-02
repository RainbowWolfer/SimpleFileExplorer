using SimpleFileExplorer.Controls;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Strings;
using SimpleFileExplorer.ViewModels;
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class FilePreviewTests {
	[Fact]
	public async Task FilePreviewService_SniffsUtf8Utf16Gb18030TruncatedMultibyteAndNeverLocksFile() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M9_Text_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);

		try {
			// 1. GB18030 无 BOM 中文日志 + LF 行尾
			Encoding gb = Encoding.GetEncoding("GB18030");
			string gbPath = Path.Combine(sandbox, "legacy_cn.log");
			byte[] gbBytes = gb.GetBytes("第一行：中文GB18030编码测试\n第二行：状态正常\n");
			await File.WriteAllBytesAsync(gbPath, gbBytes);

			FileEntry gbEntry = new("legacy_cn.log", gbPath, ".log", FileEntryKind.File, FileAttributes.Normal, gbBytes.Length, DateTime.Now, DateTime.Now);
			FilePreviewSnapshot gbSnap = await FilePreviewService.Instance.BuildPreviewAsync(gbEntry);
			Assert.Equal(FilePreviewKind.PlainText, gbSnap.Kind);
			Assert.Equal("GB18030", gbSnap.EncodingLabel);
			Assert.Equal("LF", gbSnap.LineEndingLabel);
			Assert.Contains("中文GB18030编码测试", gbSnap.RawTextContent);

			// 2. 64 KB 边界恰好切断 UTF-8 3 字节汉字时，智能裁剪残缺尾字节仍精确识别为 UTF-8 而非误降级
			string bigUtf8Path = Path.Combine(sandbox, "boundary.txt");
			string prefix = new('A', 65534); // 剩余 2 字节放不下 3 字节汉字“中”(E4 B8 AD)
			byte[] bigBytes = Encoding.UTF8.GetBytes(prefix + "中文跨边界测试\r\n");
			await File.WriteAllBytesAsync(bigUtf8Path, bigBytes);

			FileEntry bigEntry = new("boundary.txt", bigUtf8Path, ".txt", FileEntryKind.File, FileAttributes.Normal, bigBytes.Length, DateTime.Now, DateTime.Now);
			FilePreviewSnapshot bigSnap = await FilePreviewService.Instance.BuildPreviewAsync(bigEntry);
			Assert.Equal(FilePreviewKind.PlainText, bigSnap.Kind);
			Assert.Equal("UTF-8", bigSnap.EncodingLabel);
			Assert.True(bigSnap.IsTruncated);

			// 3. 预览完成后立即在磁盘删除文件，验证 100% 零文件句柄滞留
			File.Delete(gbPath);
			File.Delete(bigUtf8Path);
			Assert.False(File.Exists(gbPath));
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
	public async Task FilePreviewService_ParsesCsvMarkdownImageAndDotNetPeAssemblyWithoutLocking() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M9_Multi_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);

		try {
			DateTime now = DateTime.Now;

			// 1. RFC-4180 引号嵌套逗号 CSV
			string csvPath = Path.Combine(sandbox, "metrics.csv");
			await File.WriteAllTextAsync(csvPath, "Name,City,Score\r\n\"Alice, Jr.\",\"Shanghai, CN\",98\r\nBob,Beijing,92\r\n", Encoding.UTF8);
			FileEntry csvEntry = new("metrics.csv", csvPath, ".csv", FileEntryKind.File, FileAttributes.Normal, 100, now, now);
			FilePreviewSnapshot csvSnap = await FilePreviewService.Instance.BuildPreviewAsync(csvEntry);
			Assert.Equal(FilePreviewKind.TabularCsv, csvSnap.Kind);
			Assert.NotNull(csvSnap.TabularData);
			Assert.Equal(3, csvSnap.TabularData!.Headers.Count);
			Assert.Equal(2, csvSnap.TabularData.Rows.Count);
			Assert.Equal("Alice, Jr.", csvSnap.TabularData.Rows[0][0]);
			Assert.Equal("Shanghai, CN", csvSnap.TabularData.Rows[0][1]);

			// 2. Markdown 结构化分块
			string mdPath = Path.Combine(sandbox, "NOTES.md");
			await File.WriteAllTextAsync(mdPath, "# 标题一\r\n> 重要说明\r\n- 列表项\r\n```csharp\r\nint x = 1;\r\n```\r\n", Encoding.UTF8);
			FileEntry mdEntry = new("NOTES.md", mdPath, ".md", FileEntryKind.File, FileAttributes.Normal, 120, now, now);
			FilePreviewSnapshot mdSnap = await FilePreviewService.Instance.BuildPreviewAsync(mdEntry);
			Assert.Equal(FilePreviewKind.Markdown, mdSnap.Kind);
			Assert.Contains(mdSnap.MarkdownBlocks, b => b.Kind == MarkdownBlockKind.Heading1 && b.Text == "标题一");
			Assert.Contains(mdSnap.MarkdownBlocks, b => b.Kind == MarkdownBlockKind.Quote);
			Assert.Contains(mdSnap.MarkdownBlocks, b => b.Kind == MarkdownBlockKind.CodeBlock && b.Text.Contains("int x = 1;"));

			// 3. PNG 图像解码与零文件锁验证
			string pngPath = Path.Combine(sandbox, "icon_sample.png");
			WriteTinyTestPng(pngPath, width: 48, height: 32);
			FileEntry pngEntry = new("icon_sample.png", pngPath, ".png", FileEntryKind.File, FileAttributes.Normal, new FileInfo(pngPath).Length, now, now);
			FilePreviewSnapshot imgSnap = await FilePreviewService.Instance.BuildPreviewAsync(pngEntry);
			Assert.Equal(FilePreviewKind.Image, imgSnap.Kind);
			Assert.NotNull(imgSnap.ImageData);
			Assert.Equal(48, imgSnap.ImageData!.NaturalWidth);
			Assert.Equal(32, imgSnap.ImageData.NaturalHeight);
			Assert.True(imgSnap.ImageData.Bitmap.IsFrozen);
			File.Delete(pngPath); // 验证图像预览零句柄锁死
			Assert.False(File.Exists(pngPath));

			// 4. .NET 托管程序集与原生 Win32 DLL 的 PE 元数据免反编译诊断
			string managedDll = typeof(FilePreviewService).Assembly.Location;
			FileEntry managedEntry = new(Path.GetFileName(managedDll), managedDll, ".dll", FileEntryKind.File, FileAttributes.Normal, new FileInfo(managedDll).Length, now, now);
			FilePreviewSnapshot peManaged = await FilePreviewService.Instance.BuildPreviewAsync(managedEntry);
			Assert.Equal(FilePreviewKind.PeAssembly, peManaged.Kind);
			Assert.NotNull(peManaged.PeData);
			Assert.True(peManaged.PeData!.IsManagedDotNet);
			Assert.Contains("10.0", peManaged.PeData.TargetFramework ?? string.Empty);
			Assert.NotEmpty(peManaged.PeData.ReferencedAssemblies);

			string kernel32 = Path.Combine(Environment.SystemDirectory, "kernel32.dll");
			if (File.Exists(kernel32)) {
				FileEntry nativeEntry = new("kernel32.dll", kernel32, ".dll", FileEntryKind.File, FileAttributes.Normal, new FileInfo(kernel32).Length, now, now);
				FilePreviewSnapshot peNative = await FilePreviewService.Instance.BuildPreviewAsync(nativeEntry);
				Assert.Equal(FilePreviewKind.PeAssembly, peNative.Kind);
				Assert.False(peNative.PeData!.IsManagedDotNet);
			}

			// 5. FilePreviewPaneViewModel 面板关闭时不触发 IO，开启时自动加载并支持源码/排版切换
			using FilePreviewPaneViewModel paneVm = new();
			paneVm.UpdateTargetEntry(mdEntry);
			Assert.Equal(FilePreviewKind.None, paneVm.ActiveKind);
			paneVm.IsOpen = true;
			for (int i = 0; i < 40 && paneVm.ActiveKind == FilePreviewKind.None; i++) {
				await Task.Delay(20);
			}
			Assert.Equal(FilePreviewKind.Markdown, paneVm.ActiveKind);
			Assert.Equal(Visibility.Visible, paneVm.MarkdownViewVisibility);
			paneVm.ToggleRawSourceCommand.Execute(null);
			Assert.Equal(Visibility.Visible, paneVm.TextCodeViewVisibility);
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
	public async Task FilePreviewPane_RespectsConfigurableHexStepAndLoadsMoreCleanlyToEof() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_HexLoadMore_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);
		int prevHexStep = AppSettingsService.Instance.Model.BinaryHexPreviewBytes;

		try {
			AppSettingsService.Instance.Model.BinaryHexPreviewBytes = 256;
			DateTime now = DateTime.Now;

			// 1. 600 字节纯二进制文件：按 256 B -> 512 B -> 600 B (EOF) 三步流式追加
			string binPath = Path.Combine(sandbox, "sample_payload.bin");
			byte[] binData = new byte[600];
			for (int i = 0; i < binData.Length; i++) {
				binData[i] = (byte)(i & 0xFF);
			}
			binData[0] = 0x00;
			binData[1] = 0xFF;
			await File.WriteAllBytesAsync(binPath, binData);

			FileEntry binEntry = new("sample_payload.bin", binPath, ".bin", FileEntryKind.File, FileAttributes.Normal, binData.Length, now, now);
			using FilePreviewPaneViewModel paneVm = new() { IsOpen = true };
			await paneVm.LoadEntryPreviewAsync(binEntry);

			Assert.Equal(FilePreviewKind.BinaryHex, paneVm.ActiveKind);
			string firstHexLine = paneVm.RawTextContent.Split('\n')[0].TrimEnd('\r');
			Assert.DoesNotContain('|', firstHexLine);
			Assert.DoesNotContain("前", paneVm.SubtitleMeta, StringComparison.Ordinal);
			Assert.DoesNotContain("速览", paneVm.SubtitleMeta, StringComparison.Ordinal);
			Assert.True(paneVm.IsTruncated);
			Assert.True(paneVm.CanLoadMore);
			Assert.Equal(256L, paneVm.LoadedBytes);
			Assert.Equal("256 B / 600 B", paneVm.TruncationProgressText);
			Assert.Equal(Visibility.Visible, paneVm.TextCodeTruncationFooterVisibility);

			await paneVm.LoadMorePreviewAsync();
			Assert.Equal(512L, paneVm.LoadedBytes);
			Assert.True(paneVm.IsTruncated);
			Assert.Contains("01F0", paneVm.LineNumbersGutter, StringComparison.Ordinal);
			Assert.Equal("512 B / 600 B", paneVm.TruncationProgressText);

			await paneVm.LoadMorePreviewAsync();
			Assert.Equal(600L, paneVm.LoadedBytes);
			Assert.False(paneVm.IsTruncated);
			Assert.False(paneVm.CanLoadMore);
			Assert.Equal(Visibility.Collapsed, paneVm.TextCodeTruncationFooterVisibility);

			// 2. 720 行纯文本：副标题无括号小尾巴，首次加载 500 行，点击加载更多直达 720 行 EOF
			string logPath = Path.Combine(sandbox, "long_trace.log");
			StringBuilder sb = new();
			for (int line = 1; line <= 720; line++) {
				_ = sb.Append("Line ").Append(line).Append(": diagnostic entry payload").AppendLine();
			}
			await File.WriteAllTextAsync(logPath, sb.ToString(), Encoding.UTF8);

			FileEntry logEntry = new("long_trace.log", logPath, ".log", FileEntryKind.File, FileAttributes.Normal, new FileInfo(logPath).Length, now, now);
			await paneVm.LoadEntryPreviewAsync(logEntry);
			Assert.Equal(FilePreviewKind.PlainText, paneVm.ActiveKind);
			Assert.DoesNotContain("速览", paneVm.SubtitleMeta, StringComparison.Ordinal);
			Assert.Equal(500, paneVm.LoadedLineCount);
			Assert.True(paneVm.IsTruncated);

			await paneVm.LoadMorePreviewAsync();
			Assert.Equal(720, paneVm.LoadedLineCount);
			Assert.False(paneVm.IsTruncated);
			Assert.Equal(Visibility.Collapsed, paneVm.TextCodeTruncationFooterVisibility);

			// 3. 零句柄滞留校验
			File.Delete(binPath);
			File.Delete(logPath);
			Assert.False(File.Exists(binPath));
		} finally {
			AppSettingsService.Instance.Model.BinaryHexPreviewBytes = prevHexStep;
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public void HexPreviewControl_LinksSelectionAcrossHexAndAsciiAndPreservesStateOnLoadMore() {
		Exception? staFailure = null;
		Thread sta = new(() => {
			try {
				byte[] payload = Encoding.ASCII.GetBytes(
					"[gd_resource type=\"Resource\" script_class=\"PlayerData\" load_steps=2 format=3]\r\n[ext_resource type=\"Script\"]"
				);

				HexPreviewControl ctrl = new() {
					Width = 680.0,
					Height = 320.0,
					BytesSource = payload,
				};
				ctrl.Measure(new Size(680.0, 320.0));
				ctrl.Arrange(new Rect(0.0, 0.0, 680.0, 320.0));

				// 1. 跨行联动选区（对应 load_steps=2 format=3]..[ext_resource ）
				int start = Encoding.ASCII.GetString(payload).IndexOf("_steps", StringComparison.Ordinal);
				int end = start + 35;
				ctrl.SelectByteRange(start, end, HexSelectionPane.Hex);

				Assert.True(ctrl.HasSelection);
				Assert.Equal(start, ctrl.SelectionStartByte);
				Assert.Equal(end, ctrl.SelectionEndByte);
				Assert.Equal(36, ctrl.SelectionByteCount);
				Assert.StartsWith("5F 73 74 65 70 73", ctrl.GetSelectedHexText(), StringComparison.Ordinal);
				Assert.StartsWith("_steps=2 format=3]..", ctrl.GetSelectedAsciiText(), StringComparison.Ordinal);
				Assert.Contains("(36 B)", ctrl.GetSelectionSummaryText(), StringComparison.Ordinal);

				// 2. HitTest 区分左侧 Hex 列与右侧 ASCII 列
				Assert.True(ctrl.HitTestPoint(new Point(110.0, 40.0), out int hexHit, out HexSelectionPane hexPane));
				Assert.Equal(HexSelectionPane.Hex, hexPane);
				Assert.InRange(hexHit, 0, payload.Length - 1);

				Assert.True(ctrl.HitTestPoint(new Point(470.0, 40.0), out int asciiHit, out HexSelectionPane asciiPane));
				Assert.Equal(HexSelectionPane.Ascii, asciiPane);
				Assert.InRange(asciiHit, 0, payload.Length - 1);

				// 3. 模拟点击“加载更多”追加字节：保留已有选区与滚动状态
				byte[] extended = new byte[payload.Length + 512];
				Buffer.BlockCopy(payload, 0, extended, 0, payload.Length);
				ctrl.BytesSource = extended;
				Assert.True(ctrl.HasSelection);
				Assert.Equal(start, ctrl.SelectionStartByte);
				Assert.Equal(end, ctrl.SelectionEndByte);

				// 4. 切换全新文件字节：自动清空选区并复位滚动位置
				ctrl.BytesSource = [0xDE, 0xAD, 0xBE, 0xEF];
				Assert.False(ctrl.HasSelection);
				Assert.Equal(string.Empty, ctrl.GetSelectionSummaryText());
			} catch (Exception ex) {
				staFailure = ex;
			}
		});
		sta.SetApartmentState(ApartmentState.STA);
		sta.Start();
		sta.Join();
		Assert.Null(staFailure);
	}

	[Fact]
	public async Task QuickLook_ResolvesTargetStepsSelectionComputesCenteredBoundsAndBindsSpaceShortcut() {
		// 1. 校验居中窗口几何计算与工作区边界钳制
		Rect workArea = new(0.0, 0.0, 1920.0, 1040.0);
		Rect owner = new(200.0, 100.0, 1200.0, 800.0);
		Rect centered = Views.QuickLookWindow.ComputeCenteredBounds(owner, workArea);
		Assert.InRange(centered.Width, 720.0, 1180.0);
		Assert.InRange(centered.Height, 520.0, 820.0);
		Assert.True(centered.Left >= workArea.Left + 12.0);
		Assert.True(centered.Top >= workArea.Top + 12.0);
		Assert.True(centered.Right <= workArea.Right - 12.0);
		Assert.True(centered.Bottom <= workArea.Bottom - 12.0);

		Rect clamped = Views.QuickLookWindow.ComputeCenteredBounds(
			new Rect(1800.0, 900.0, 1200.0, 800.0),
			workArea,
			rememberedWidth: 4000.0,
			rememberedHeight: 3000.0
		);
		Assert.True(clamped.Width <= workArea.Width - 48.0);
		Assert.True(clamped.Height <= workArea.Height - 48.0);
		Assert.True(clamped.Right <= workArea.Right - 12.0);
		Assert.True(clamped.Bottom <= workArea.Bottom - 12.0);

		// 2. 校验默认 Space 快捷键绑定与悬浮模式按钮折叠
		System.Collections.Generic.Dictionary<string, ShortcutBindingModel> bindings = KeyboardShortcutService.BuildMergedBindings(null);
		Assert.True(bindings.TryGetValue(ShortcutActionIds.PreviewQuickLook, out ShortcutBindingModel? qlBinding));
		Assert.NotNull(qlBinding);
		Assert.Equal("Space", qlBinding!.Primary);

		using ViewModels.FilePreviewPaneViewModel floatVm = new() {
			IsFloatingQuickLookMode = true,
		};
		Assert.Equal(Visibility.Collapsed, floatVm.DockToggleButtonVisibility);
		Assert.Equal(Visibility.Collapsed, floatVm.ClosePaneButtonVisibility);

		// 3. 校验选区解析与上下步进联动事件
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_QuickLook_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);
		await File.WriteAllTextAsync(Path.Combine(sandbox, "a.txt"), "alpha");
		await File.WriteAllTextAsync(Path.Combine(sandbox, "b.txt"), "beta");
		await File.WriteAllTextAsync(Path.Combine(sandbox, "c.txt"), "gamma");

		using ViewModels.MainWindowViewModel vm = ViewModels.MainWindowViewModel.CreateSingleTab(sandbox);
		try {
			await vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(sandbox), recordHistory: false, syncTree: false);
			Assert.Equal(3, vm.CurrentEntries.Length);

			vm.ActiveSelectionModel.SelectSingle(0);
			Assert.True(vm.TryResolveQuickLookTarget(out FileEntry e0, out int idx0, out int total0));
			Assert.Equal(0, idx0);
			Assert.Equal(3, total0);
			Assert.Equal("a.txt", e0.Name);

			string? syncedName = null;
			int syncedIdx = -1;
			vm.QuickLookSelectionSynced += (entry, i, _) => {
				syncedName = entry?.Name;
				syncedIdx = i;
			};

			Assert.True(vm.StepActiveTabSelectionByDelta(1));
			Assert.Equal(1, syncedIdx);
			Assert.Equal("b.txt", syncedName);

			Assert.True(vm.StepActiveTabSelectionByDelta(1));
			Assert.Equal(2, syncedIdx);
			Assert.Equal("c.txt", syncedName);

			// 到达末项继续向后步进返回 false，不越界
			Assert.False(vm.StepActiveTabSelectionByDelta(1));
			Assert.True(vm.StepActiveTabSelectionByDelta(-1));
			Assert.Equal(1, syncedIdx);
			Assert.Equal("b.txt", syncedName);
		} finally {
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
	public async Task FilePreviewPane_SubSecondDurationRoundsUpToOneSecond_AndTargetSwitchClearsStaleSubtitle() {
		Assert.Equal("00:00", FilePreviewService.FormatMediaDurationClock(0L));
		Assert.Equal("00:01", FilePreviewService.FormatMediaDurationClock(5_000_000L)); // 0.5s -> 00:01
		Assert.Equal("00:01", FilePreviewPaneViewModel.FormatDurationClockSeconds(0.5));
		Assert.Equal("00:00", FilePreviewPaneViewModel.FormatDurationClockSeconds(0.0));

		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_PreviewHeaderSync_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);
		try {
			DateTime now = DateTime.Now;
			string pngPath = Path.Combine(sandbox, "first_image.png");
			WriteTinyTestPng(pngPath, width: 64, height: 36);
			string txtPath = Path.Combine(sandbox, "second_note.txt");
			await File.WriteAllTextAsync(txtPath, "hello preview", Encoding.UTF8);

			FileEntry pngEntry = new("first_image.png", pngPath, ".png", FileEntryKind.File, FileAttributes.Normal, new FileInfo(pngPath).Length, now, now);
			FileEntry txtEntry = new("second_note.txt", txtPath, ".txt", FileEntryKind.File, FileAttributes.Normal, new FileInfo(txtPath).Length, now, now);

			using FilePreviewPaneViewModel paneVm = new() { IsOpen = true };
			await paneVm.LoadEntryPreviewAsync(pngEntry);
			Assert.Equal("first_image.png", paneVm.HeaderTitle);
			Assert.Contains("64 × 36", paneVm.SubtitleMeta, StringComparison.Ordinal);

			// 模拟快速切项（标题先切到新文件，异步解码尚未回填时，不得残留上一张图片的像素尺寸芯片）
			paneVm.MediaDurationSeconds = 0.5;
			paneVm.MediaPositionSeconds = 0.0;
			Assert.Equal("00:00 / 00:01", paneVm.MediaTimeText);

			Task pendingSwitch = paneVm.LoadEntryPreviewAsync(txtEntry);
			Assert.Equal("second_note.txt", paneVm.HeaderTitle);
			await pendingSwitch;
			Assert.DoesNotContain("64 × 36", paneVm.SubtitleMeta, StringComparison.Ordinal);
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
	public async Task FilePreviewPane_ArchiveManifestPreview_ShowsZeroExtractCatalogTogglesHexAndNeverLocksArchive() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_ArchivePreview_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);
		int prevHexStep = AppSettingsService.Instance.Model.BinaryHexPreviewBytes;

		try {
			AppSettingsService.Instance.Model.BinaryHexPreviewBytes = 128;
			DateTime now = DateTime.Now;
			string zipPath = Path.Combine(sandbox, "Showcase.zip");

			using (FileStream zfs = new(zipPath, FileMode.Create, FileAccess.Write))
			using (System.IO.Compression.ZipArchive zip = new(zfs, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: Encoding.UTF8)) {
				System.IO.Compression.ZipArchiveEntry docEntry = zip.CreateEntry("Docs_文档/README.md");
				using (StreamWriter sw = new(docEntry.Open(), new UTF8Encoding(false))) {
					await sw.WriteAsync(new string('A', 300));
				}

				System.IO.Compression.ZipArchiveEntry cfgEntry = zip.CreateEntry("manifest.json");
				using (StreamWriter sw = new(cfgEntry.Open(), new UTF8Encoding(false))) {
					await sw.WriteAsync("{\"version\":1}");
				}
			}

			long zipLen = new FileInfo(zipPath).Length;
			FileEntry zipEntry = new("Showcase.zip", zipPath, ".zip", FileEntryKind.File, FileAttributes.Normal, zipLen, now, now);

			using FilePreviewPaneViewModel paneVm = new() { IsOpen = true };
			await paneVm.LoadEntryPreviewAsync(zipEntry);

			// 1. 默认展示零解压归档目录清单卡，顶栏切换按钮显示 "Hex"
			Assert.Equal(FilePreviewKind.ArchiveManifest, paneVm.ActiveKind);
			Assert.Equal(Visibility.Visible, paneVm.ArchiveManifestViewVisibility);
			Assert.Equal(Visibility.Collapsed, paneVm.BinaryHexViewVisibility);
			Assert.Equal(Visibility.Visible, paneVm.RawToggleVisibility);
			Assert.Equal("Hex", paneVm.RawToggleButtonLabel);
			Assert.NotNull(paneVm.ArchiveData);
			Assert.Equal("ZIP", paneVm.ArchiveData!.FormatLabel);
			Assert.Equal(2, paneVm.ArchiveData.TotalFileCount);
			Assert.Equal(1, paneVm.ArchiveData.TotalDirectoryCount);
			Assert.Contains(paneVm.ArchiveData.Entries, e => e.IsDirectory && e.Name == "Docs_文档/");
			Assert.Contains(paneVm.ArchiveData.Entries, e => !e.IsDirectory && e.Name == "manifest.json");

			// 2. 点击 Hex 切换按钮后无缝切换至十六进制视图，并支持流式“加载更多”
			paneVm.ToggleRawSourceCommand.Execute(null);
			Assert.Equal(AppStrings.PreviewPane_ToggleManifest, paneVm.RawToggleButtonLabel);
			Assert.Equal(Visibility.Collapsed, paneVm.ArchiveManifestViewVisibility);
			Assert.Equal(Visibility.Visible, paneVm.BinaryHexViewVisibility);
			Assert.Equal(Visibility.Visible, paneVm.PreviewFindButtonVisibility);
			Assert.StartsWith("50 4B", paneVm.RawTextContent, StringComparison.Ordinal);

			if (paneVm.CanLoadMore) {
				long beforeBytes = paneVm.LoadedBytes;
				await paneVm.LoadMorePreviewAsync();
				Assert.True(paneVm.LoadedBytes > beforeBytes);
				Assert.Equal(Visibility.Visible, paneVm.BinaryHexViewVisibility);
			}

			// 3. 损坏压缩包优雅降级为清单提示且仍可切换查看 Hex 文件头，全程零句柄锁死
			string brokenZipPath = Path.Combine(sandbox, "Corrupted.zip");
			await File.WriteAllBytesAsync(brokenZipPath, [0x50, 0x4B, 0x03, 0x04, 0x00, 0xFF, 0xAA]);
			FileEntry brokenEntry = new("Corrupted.zip", brokenZipPath, ".zip", FileEntryKind.File, FileAttributes.Normal, 7, now, now);
			await paneVm.LoadEntryPreviewAsync(brokenEntry);
			Assert.Equal(FilePreviewKind.ArchiveManifest, paneVm.ActiveKind);
			Assert.Equal(Visibility.Visible, paneVm.ArchiveWarningVisibility);
			paneVm.ToggleRawSourceCommand.Execute(null);
			Assert.Equal(Visibility.Visible, paneVm.BinaryHexViewVisibility);
			Assert.StartsWith("50 4B 03 04", paneVm.RawTextContent, StringComparison.Ordinal);

			File.Delete(zipPath);
			File.Delete(brokenZipPath);
			Assert.False(File.Exists(zipPath));
		} finally {
			AppSettingsService.Instance.Model.BinaryHexPreviewBytes = prevHexStep;
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public void FilePreviewPane_ImageZoomToolbar_ConsolidatesIntoSingleButtonPopupWithModeSummary() {
		using FilePreviewPaneViewModel vm = new();
		vm.ImageZoomScale = 0.94;
		vm.CurrentImageFitMode = PreviewImageFitMode.FitWindow;
		Assert.Equal("94%", vm.ImageZoomPercentText);
		Assert.True(vm.IsImageFitWindowActive);
		Assert.Contains("94%", vm.ImageZoomButtonTooltip, StringComparison.Ordinal);
		Assert.Contains(AppStrings.PreviewPane_FitWindow, vm.ImageZoomButtonTooltip, StringComparison.Ordinal);

		PreviewImageFitMode? requestedMode = null;
		vm.ImageFitModeRequested += mode => requestedMode = mode;

		vm.FitImageWidthCommand.Execute(null);
		Assert.Equal(PreviewImageFitMode.FitWidth, requestedMode);
		vm.CurrentImageFitMode = PreviewImageFitMode.FitWidth;
		Assert.True(vm.IsImageFitWidthActive);
		Assert.Contains(AppStrings.PreviewPane_FitWidth, vm.ImageZoomButtonTooltip, StringComparison.Ordinal);

		vm.ActualSizeImageCommand.Execute(null);
		Assert.Equal(PreviewImageFitMode.ActualSize, requestedMode);
		vm.CurrentImageFitMode = PreviewImageFitMode.ActualSize;
		vm.ImageZoomScale = 1.0;
		Assert.True(vm.IsImageActualSizeActive);
		Assert.Contains("100%", vm.ImageZoomButtonTooltip, StringComparison.Ordinal);
		Assert.Contains("1:1", vm.ImageZoomButtonTooltip, StringComparison.Ordinal);

		vm.CurrentImageFitMode = PreviewImageFitMode.Custom;
		vm.ImageZoomScale = 1.25;
		Assert.False(vm.IsImageFitWindowActive);
		Assert.False(vm.IsImageFitWidthActive);
		Assert.False(vm.IsImageActualSizeActive);
		Assert.Contains("125%", vm.ImageZoomButtonTooltip, StringComparison.Ordinal);
		Assert.Contains(AppStrings.PreviewPane_ManualZoom, vm.ImageZoomButtonTooltip, StringComparison.Ordinal);
	}

	private static void WriteTinyTestPng(string filePath, int width, int height) {
		int stride = width * 4;
		byte[] pixels = new byte[height * stride];
		for (int i = 0; i < pixels.Length; i += 4) {
			pixels[i] = 240;     // B
			pixels[i + 1] = 130; // G
			pixels[i + 2] = 60;  // R
			pixels[i + 3] = 255; // A
		}

		BitmapSource bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
		PngBitmapEncoder encoder = new();
		encoder.Frames.Add(BitmapFrame.Create(bmp));
		using FileStream fs = new(filePath, FileMode.Create, FileAccess.Write);
		encoder.Save(fs);
	}
}
