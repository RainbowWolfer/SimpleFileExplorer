using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class AdvancedPreviewFormatsTests {
	[Fact]
	public async Task FilePreviewService_ParsesStructuredJsonZeroLockFontSpecimenAndMultiPagePdf() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M15_Prev_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);

		try {
			// 1. JSONC（含行注释、尾随逗号与 \uXXXX Unicode 中文转义）-> 结构化大纲 + 自动美化解码中文
			string jsonPath = Path.Combine(sandbox, "appsettings.json");
			string rawJson = """
			// 应用配置
			{"title":"\u4E2D\u6587\u9884\u89C8","port":5182,"features":["mft","archive","pdf",],}
			""";
			await File.WriteAllTextAsync(jsonPath, rawJson, new UTF8Encoding(false));

			FileInfo jsonFi = new(jsonPath);
			FileEntry jsonEntry = new(
				Name: "appsettings.json",
				FullPath: jsonPath,
				Extension: ".json",
				Kind: FileEntryKind.File,
				Attributes: FileAttributes.Normal,
				SizeBytes: jsonFi.Length,
				ModifiedTime: jsonFi.LastWriteTime,
				CreatedTime: jsonFi.CreationTime
			);

			FilePreviewSnapshot jsonSnap = await FilePreviewService.Instance.BuildPreviewAsync(jsonEntry, CancellationToken.None);
			Assert.Equal(FilePreviewKind.StructuredJson, jsonSnap.Kind);
			Assert.NotNull(jsonSnap.JsonData);
			Assert.Contains("中文预览", jsonSnap.JsonData!.PrettyFormattedJson, StringComparison.Ordinal);
			Assert.Contains(jsonSnap.JsonData.OutlineNodes, n => n.KeyOrIndex == "port" && n.ValueSummary == "5182");

			// 2. 真实系统字体副本 (.ttf) -> OpenType SFNT 解析 + 预览后立即删除原文件验证 100% 零文件锁！
			string sysFont = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "consola.ttf");
			if (!File.Exists(sysFont)) {
				sysFont = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf");
			}
			if (File.Exists(sysFont)) {
				string fontCopyPath = Path.Combine(sandbox, "SampleFont.ttf");
				File.Copy(sysFont, fontCopyPath, overwrite: true);
				FileInfo fontFi = new(fontCopyPath);
				FileEntry fontEntry = new(
					Name: "SampleFont.ttf",
					FullPath: fontCopyPath,
					Extension: ".ttf",
					Kind: FileEntryKind.File,
					Attributes: FileAttributes.Normal,
					SizeBytes: fontFi.Length,
					ModifiedTime: fontFi.LastWriteTime,
					CreatedTime: fontFi.CreationTime
				);

				FilePreviewSnapshot fontSnap = await FilePreviewService.Instance.BuildPreviewAsync(fontEntry, CancellationToken.None);
				Assert.Equal(FilePreviewKind.FontSpecimen, fontSnap.Kind);
				Assert.NotNull(fontSnap.FontData);
				Assert.True(fontSnap.FontData!.GlyphCount > 50);
				Assert.False(string.IsNullOrWhiteSpace(fontSnap.FontData.FamilyName));

				// 核心零锁断言：预览构建完毕后立即删除原字体文件必须零异常通过
				File.Delete(fontCopyPath);
				Assert.False(File.Exists(fontCopyPath));
			}

			// 3. 构造标准 2 页矢量 PDF 1.4 文档 -> Windows.Data.Pdf Direct2D 渲染第 1 页与翻页至第 2 页 + 零文件锁删除断言
			string pdfPath = Path.Combine(sandbox, "SpecReport.pdf");
			await File.WriteAllBytesAsync(pdfPath, BuildMinimalTwoPagePdfBytes());
			FileInfo pdfFi = new(pdfPath);
			FileEntry pdfEntry = new(
				Name: "SpecReport.pdf",
				FullPath: pdfPath,
				Extension: ".pdf",
				Kind: FileEntryKind.File,
				Attributes: FileAttributes.Normal,
				SizeBytes: pdfFi.Length,
				ModifiedTime: pdfFi.LastWriteTime,
				CreatedTime: pdfFi.CreationTime
			);

			FilePreviewSnapshot pdfPage1 = await FilePreviewService.Instance.BuildPreviewAsync(pdfEntry, CancellationToken.None);
			Assert.Equal(FilePreviewKind.PdfDocument, pdfPage1.Kind);
			Assert.NotNull(pdfPage1.PdfData);
			Assert.Equal(2, pdfPage1.PdfData!.PageCount);
			Assert.Equal(1, pdfPage1.PdfData.CurrentPageNumber);
			Assert.True(pdfPage1.PdfData.RenderedPageBitmap.PixelWidth >= 800);

			FilePreviewSnapshot pdfPage2 = await FilePreviewService.Instance.BuildPdfPagePreviewAsync(pdfEntry, pageNumber: 2, CancellationToken.None);
			Assert.Equal(FilePreviewKind.PdfDocument, pdfPage2.Kind);
			Assert.NotNull(pdfPage2.PdfData);
			Assert.Equal(2, pdfPage2.PdfData!.CurrentPageNumber);

			// 渲染 PDF 后立即删除原 PDF 文件，验证 0 句柄占用
			File.Delete(pdfPath);
			Assert.False(File.Exists(pdfPath));
		} finally {
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	internal static byte[] BuildMinimalTwoPagePdfBytes() {
		List<string> objects = [
			"1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n",
			"2 0 obj\n<< /Type /Pages /Kids [3 0 R 5 0 R] /Count 2 >>\nendobj\n",
			"3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 7 0 R >> >> /Contents 4 0 R >>\nendobj\n",
		];

		string stream1 = "BT /F1 24 Tf 64 760 Td (Simple File Explorer - PDF Direct2D Page 1) Tj ET";
		objects.Add($"4 0 obj\n<< /Length {stream1.Length} >>\nstream\n{stream1}\nendstream\nendobj\n");

		objects.Add("5 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 7 0 R >> >> /Contents 6 0 R >>\nendobj\n");
		string stream2 = "BT /F1 24 Tf 64 760 Td (Simple File Explorer - PDF Direct2D Page 2) Tj ET";
		objects.Add($"6 0 obj\n<< /Length {stream2.Length} >>\nstream\n{stream2}\nendstream\nendobj\n");
		objects.Add("7 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n");

		StringBuilder sb = new();
		_ = sb.Append("%PDF-1.4\n");
		List<int> offsets = new(objects.Count + 1) { 0 };
		foreach (string obj in objects) {
			offsets.Add(Encoding.ASCII.GetByteCount(sb.ToString()));
			_ = sb.Append(obj);
		}

		int xrefStart = Encoding.ASCII.GetByteCount(sb.ToString());
		_ = sb.Append(string.Create(CultureInfo.InvariantCulture, $"xref\n0 {offsets.Count}\n"));
		_ = sb.Append("0000000000 65535 f \n");
		for (int i = 1; i < offsets.Count; i++) {
			_ = sb.Append(offsets[i].ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
		}
		_ = sb.Append(string.Create(CultureInfo.InvariantCulture, $"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xrefStart}\n%%EOF\n"));
		return Encoding.ASCII.GetBytes(sb.ToString());
	}
}
