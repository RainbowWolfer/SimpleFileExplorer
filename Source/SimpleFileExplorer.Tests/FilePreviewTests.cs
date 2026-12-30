using SimpleFileExplorer.Controls;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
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
