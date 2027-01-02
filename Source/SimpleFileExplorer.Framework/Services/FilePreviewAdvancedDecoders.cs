using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Utilities;
using SimpleFileExplorer.Strings;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace SimpleFileExplorer.Framework.Services;

public sealed record JsonOutlineNode(
	int Depth,
	string KeyOrIndex,
	string TypeBadge,
	string ValueSummary,
	bool IsContainer
) {
	public double IndentWidth => Depth * 14.0;
}

public sealed record StructuredJsonPreviewData(
	string RootKindSummary,
	int TopLevelChildCount,
	IReadOnlyList<JsonOutlineNode> OutlineNodes,
	bool OutlineTruncated,
	string PrettyFormattedJson,
	string PrettyLineNumbersGutter
);

public sealed record FontSpecimenPreviewData(
	string FamilyName,
	string SubfamilyName,
	string FullName,
	string VersionText,
	string DesignerOrVendor,
	string OutlineFormat,
	int GlyphCount,
	FontFamily PreviewFontFamily,
	IReadOnlyList<PreviewKeyValueItem> Properties
);

public sealed record PdfDocumentPreviewData(
	int PageCount,
	int CurrentPageNumber,
	double PageWidthPoints,
	double PageHeightPoints,
	BitmapSource RenderedPageBitmap
);

/// <summary>
/// M15 进阶内联预览解码器（JSON 结构化大纲与美化、OpenType/TrueType 零锁字体瀑布流样张、Windows 原生 Direct2D PDF 多页渲染）。
/// 所有输入均基于已释放原始文件句柄的内存字节缓冲，天然同时支持本地文件与 <c>archive://</c> 压缩包内文件。
/// </summary>
internal static class FilePreviewAdvancedDecoders {
	private const int MaxJsonOutlineNodes = 240;
	private const int MaxPrettyJsonLines = 450;
	private const uint PdfRenderWidthPx = 1360u;

	private static readonly JsonDocumentOptions RelaxedJsonDocOptions = new() {
		CommentHandling = JsonCommentHandling.Skip,
		AllowTrailingCommas = true,
		MaxDepth = 64,
	};

	private static readonly JsonWriterOptions PrettyJsonWriterOptions = new() {
		Indented = true,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	};

	public static StructuredJsonPreviewData? TryParseStructuredJson(
		string rawText,
		bool isRawTextTruncated
	) {
		if (isRawTextTruncated || string.IsNullOrWhiteSpace(rawText)) {
			return null;
		}

		ReadOnlySpan<char> trimmed = rawText.AsSpan().Trim();
		if (trimmed.Length < 2) {
			return null;
		}
		char first = trimmed[0];
		if (first is not '{' and not '[' and not '/') {
			return null;
		}

		try {
			using JsonDocument doc = JsonDocument.Parse(rawText, RelaxedJsonDocOptions);
			JsonElement root = doc.RootElement;

			string rootKindSummary;
			int topCount = 0;
			if (root.ValueKind == JsonValueKind.Object) {
				foreach (JsonProperty _ in root.EnumerateObject()) {
					topCount++;
				}
				rootKindSummary = LocalizationManager.FormatText(AppStrings.Preview_JsonObjectSummaryFormat, topCount.ToString("N0"));
			} else if (root.ValueKind == JsonValueKind.Array) {
				topCount = root.GetArrayLength();
				rootKindSummary = LocalizationManager.FormatText(AppStrings.Preview_JsonArraySummaryFormat, topCount.ToString("N0"));
			} else {
				return null;
			}

			List<JsonOutlineNode> nodes = new(Math.Min(MaxJsonOutlineNodes, 64));
			bool outlineTruncated = false;
			WalkJsonElement(root, depth: 0, keyLabel: "$", nodes, ref outlineTruncated);

			using MemoryStream prettyMs = new(Math.Min(rawText.Length * 2, 131072));
			using (Utf8JsonWriter writer = new(prettyMs, PrettyJsonWriterOptions)) {
				root.WriteTo(writer);
			}
			string fullPretty = Encoding.UTF8.GetString(prettyMs.GetBuffer(), 0, (int)prettyMs.Length);
			ClampTextLinesWithGutter(fullPretty, MaxPrettyJsonLines, out string clampedPretty, out string prettyGutter);

			return new StructuredJsonPreviewData(
				RootKindSummary: rootKindSummary,
				TopLevelChildCount: topCount,
				OutlineNodes: nodes,
				OutlineTruncated: outlineTruncated,
				PrettyFormattedJson: clampedPretty,
				PrettyLineNumbersGutter: prettyGutter
			);
		} catch {
			return null;
		}
	}

	private static void WalkJsonElement(
		JsonElement elem,
		int depth,
		string keyLabel,
		List<JsonOutlineNode> output,
		ref bool truncated
	) {
		if (output.Count >= MaxJsonOutlineNodes) {
			truncated = true;
			return;
		}

		switch (elem.ValueKind) {
			case JsonValueKind.Object: {
				int propCount = 0;
				foreach (JsonProperty _ in elem.EnumerateObject()) {
					propCount++;
				}
				if (depth > 0) {
					output.Add(new JsonOutlineNode(depth - 1, keyLabel, "{ }", LocalizationManager.FormatText(AppStrings.Preview_JsonPropCountFormat, propCount.ToString("N0")), IsContainer: true));
				}
				if (depth >= 6) {
					return;
				}
				foreach (JsonProperty prop in elem.EnumerateObject()) {
					if (output.Count >= MaxJsonOutlineNodes) {
						truncated = true;
						return;
					}
					WalkJsonElement(prop.Value, depth + 1, prop.Name, output, ref truncated);
				}
				break;
			}

			case JsonValueKind.Array: {
				int len = elem.GetArrayLength();
				if (depth > 0) {
					output.Add(new JsonOutlineNode(depth - 1, keyLabel, "[ ]", LocalizationManager.FormatText(AppStrings.Preview_JsonItemCountFormat, len.ToString("N0")), IsContainer: true));
				}
				if (depth >= 6) {
					return;
				}
				int idx = 0;
				foreach (JsonElement item in elem.EnumerateArray()) {
					if (output.Count >= MaxJsonOutlineNodes || idx >= 32) {
						if (idx < len) {
							truncated = true;
						}
						return;
					}
					WalkJsonElement(item, depth + 1, $"[{idx}]", output, ref truncated);
					idx++;
				}
				break;
			}

			case JsonValueKind.String: {
				string s = elem.GetString() ?? string.Empty;
				string oneLine = s.Replace("\r", "\\r").Replace("\n", "\\n");
				if (oneLine.Length > 96) {
					oneLine = oneLine[..96] + "…";
				}
				output.Add(new JsonOutlineNode(Math.Max(0, depth - 1), keyLabel, "str", $"\"{oneLine}\"", IsContainer: false));
				break;
			}

			case JsonValueKind.Number: {
				output.Add(new JsonOutlineNode(Math.Max(0, depth - 1), keyLabel, "num", elem.GetRawText(), IsContainer: false));
				break;
			}

			case JsonValueKind.True:
			case JsonValueKind.False: {
				output.Add(new JsonOutlineNode(
					Math.Max(0, depth - 1),
					keyLabel,
					"bool",
					elem.ValueKind == JsonValueKind.True ? "true" : "false",
					IsContainer: false
				));
				break;
			}

			case JsonValueKind.Null: {
				output.Add(new JsonOutlineNode(Math.Max(0, depth - 1), keyLabel, "null", "null", IsContainer: false));
				break;
			}
		}
	}

	private static void ClampTextLinesWithGutter(
		string text,
		int maxLines,
		out string clampedText,
		out string gutter
	) {
		StringBuilder textSb = new(Math.Min(text.Length, 32768));
		StringBuilder gutterSb = new(maxLines * 5);
		using StringReader sr = new(text);
		int lineNo = 0;
		string? line;
		while ((line = sr.ReadLine()) is not null) {
			if (lineNo >= maxLines) {
				break;
			}
			if (lineNo > 0) {
				_ = textSb.Append('\n');
				_ = gutterSb.Append('\n');
			}
			lineNo++;
			_ = textSb.Append(line);
			_ = gutterSb.Append(lineNo.ToString(CultureInfo.InvariantCulture));
		}

		if (lineNo == 0) {
			clampedText = string.Empty;
			gutter = "1";
			return;
		}

		clampedText = textSb.ToString();
		gutter = gutterSb.ToString();
	}

	public static FilePreviewSnapshot BuildFontSpecimenPreview(
		string displayFullPath,
		string ext,
		byte[] fontBytes,
		long totalLength,
		in FileEntry entry,
		CancellationToken cancellationToken
	) {
		if (fontBytes.Length < 12) {
			return new FilePreviewSnapshot {
				Kind = FilePreviewKind.Error,
				FullPath = displayFullPath,
				FileName = entry.Name,
				ErrorMessage = AppStrings.Preview_FontCorrupt,
			};
		}

		cancellationToken.ThrowIfCancellationRequested();

		ParsedSfntMetadata sfnt = ParseOpenTypeSfntMetadata(fontBytes, Path.GetFileNameWithoutExtension(entry.Name));

		// 将字节写入按 XXH3 内容寻址的独立只读临时缓存副本供 WPF DirectWrite 渲染，确保用户原字体文件 100% 零句柄占用！
		ulong hash = XxHash3Algorithm.HashToUInt64(fontBytes);
		string safeExt = string.IsNullOrWhiteSpace(ext) ? ".ttf" : ext.ToLowerInvariant();
		string cacheDir = Path.Combine(Path.GetTempPath(), "SimpleFileExplorer", "FontPreviewCache");
		_ = Directory.CreateDirectory(cacheDir);
		string stagedFontFile = Path.Combine(cacheDir, $"{hash:X16}{safeExt}");

		if (!File.Exists(stagedFontFile)) {
			string tempWrite = stagedFontFile + "." + Guid.NewGuid().ToString("N")[..6] + ".tmp";
			File.WriteAllBytes(tempWrite, fontBytes);
			try {
				File.Move(tempWrite, stagedFontFile, overwrite: true);
			} catch {
				try {
					if (File.Exists(tempWrite)) {
						File.Delete(tempWrite);
					}
				} catch {
				}
			}
		}

		string wpfFamilyTarget = sfnt.TypographicFamilyName;
		int glyphCount = sfnt.GlyphCount;

		try {
			GlyphTypeface gtf = new(new Uri(stagedFontFile, UriKind.Absolute));
			if (glyphCount <= 0) {
				glyphCount = gtf.GlyphCount;
			}

			// GlyphTypeface.FamilyNames 中的英文键 (en-US) 是 WPF "./#FamilyName" URI 匹配最稳定的标识
			CultureInfo enUs = CultureInfo.GetCultureInfo("en-US");
			if (gtf.FamilyNames.TryGetValue(enUs, out string? enFamily) && !string.IsNullOrWhiteSpace(enFamily)) {
				wpfFamilyTarget = enFamily;
			} else {
				foreach (KeyValuePair<CultureInfo, string> kv in gtf.FamilyNames) {
					if (!string.IsNullOrWhiteSpace(kv.Value)) {
						wpfFamilyTarget = kv.Value;
						break;
					}
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		string dirWithSlash = cacheDir.EndsWith(Path.DirectorySeparatorChar)
			? cacheDir
			: (cacheDir + Path.DirectorySeparatorChar);
		Uri baseDirUri = new(dirWithSlash, UriKind.Absolute);
		FontFamily previewFamily = new(baseDirUri, $"./#{wpfFamilyTarget}");

		List<PreviewKeyValueItem> props = [
			new PreviewKeyValueItem(AppStrings.Preview_Prop_FontFamily, sfnt.DisplayFamilyName),
			new PreviewKeyValueItem(AppStrings.Preview_Prop_FontStyle, sfnt.SubfamilyName),
		];
		if (!string.IsNullOrWhiteSpace(sfnt.FullName) && !string.Equals(sfnt.FullName, sfnt.DisplayFamilyName, StringComparison.Ordinal)) {
			props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_FontFullName, sfnt.FullName));
		}
		props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_FontOutline, sfnt.OutlineFormat));
		if (glyphCount > 0) {
			props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_FontGlyphs, LocalizationManager.FormatText(AppStrings.Preview_FontGlyphCountFormat, glyphCount.ToString("N0"))));
		}
		if (!string.IsNullOrWhiteSpace(sfnt.VersionText)) {
			props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_FontVersion, sfnt.VersionText));
		}
		if (!string.IsNullOrWhiteSpace(sfnt.DesignerOrVendor)) {
			props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_FontDesigner, sfnt.DesignerOrVendor));
		}
		props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_FileSize, FileFormatHelper.FormatSize(totalLength)));

		string subtitle = glyphCount > 0
			? LocalizationManager.FormatText(AppStrings.Preview_FontSubtitleFormat, sfnt.DisplayFamilyName, sfnt.SubfamilyName, glyphCount.ToString("N0"), FileFormatHelper.FormatSize(totalLength))
			: $"{sfnt.DisplayFamilyName} ({sfnt.SubfamilyName})  ·  {FileFormatHelper.FormatSize(totalLength)}";

		return new FilePreviewSnapshot {
			Kind = FilePreviewKind.FontSpecimen,
			FullPath = displayFullPath,
			FileName = entry.Name,
			SubtitleMeta = subtitle,
			SummaryItems = props,
			FontData = new FontSpecimenPreviewData(
				FamilyName: sfnt.DisplayFamilyName,
				SubfamilyName: sfnt.SubfamilyName,
				FullName: sfnt.FullName,
				VersionText: sfnt.VersionText,
				DesignerOrVendor: sfnt.DesignerOrVendor,
				OutlineFormat: sfnt.OutlineFormat,
				GlyphCount: glyphCount,
				PreviewFontFamily: previewFamily,
				Properties: props
			),
		};
	}

	public static async Task<FilePreviewSnapshot> BuildPdfDocumentPreviewAsync(
		string displayFullPath,
		byte[] pdfBytes,
		long totalLength,
		int requestedPageNumber,
		FileEntry entry,
		CancellationToken cancellationToken
	) {
		if (pdfBytes.Length < 8) {
			return new FilePreviewSnapshot {
				Kind = FilePreviewKind.Error,
				FullPath = displayFullPath,
				FileName = entry.Name,
				ErrorMessage = AppStrings.Preview_PdfEmpty,
			};
		}

		try {
			using MemoryStream pdfMs = new(pdfBytes, writable: false);
			IRandomAccessStream winRtInput = pdfMs.AsRandomAccessStream();
			PdfDocument pdfDoc = await PdfDocument.LoadFromStreamAsync(winRtInput).AsTask(cancellationToken).ConfigureAwait(false);

			if (pdfDoc.IsPasswordProtected) {
				return new FilePreviewSnapshot {
					Kind = FilePreviewKind.Error,
					FullPath = displayFullPath,
					FileName = entry.Name,
					ErrorMessage = AppStrings.Preview_PdfPasswordProtected,
				};
			}

			int totalPages = (int)pdfDoc.PageCount;
			if (totalPages <= 0) {
				return new FilePreviewSnapshot {
					Kind = FilePreviewKind.Error,
					FullPath = displayFullPath,
					FileName = entry.Name,
					ErrorMessage = AppStrings.Preview_PdfNoPages,
				};
			}

			int clampedPage = Math.Clamp(requestedPageNumber, 1, totalPages);
			double widthPt;
			double heightPt;
			byte[] pngBytes;

			using (PdfPage page = pdfDoc.GetPage((uint)(clampedPage - 1))) {
				widthPt = page.Size.Width;
				heightPt = page.Size.Height;

				PdfPageRenderOptions renderOpts = new() {
					DestinationWidth = PdfRenderWidthPx,
					BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255),
				};

				using InMemoryRandomAccessStream outRas = new();
				await page.RenderToStreamAsync(outRas, renderOpts).AsTask(cancellationToken).ConfigureAwait(false);

				Stream netOut = outRas.AsStreamForRead();
				netOut.Position = 0;
				pngBytes = new byte[(int)netOut.Length];
				int offset = 0;
				while (offset < pngBytes.Length) {
					int r = await netOut.ReadAsync(pngBytes.AsMemory(offset, pngBytes.Length - offset), cancellationToken).ConfigureAwait(false);
					if (r <= 0) {
						break;
					}
					offset += r;
				}
			}

			BitmapImage bmp = new();
			using (MemoryStream decodeMs = new(pngBytes, writable: false)) {
				bmp.BeginInit();
				bmp.CacheOption = BitmapCacheOption.OnLoad;
				bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
				bmp.StreamSource = decodeMs;
				bmp.EndInit();
				bmp.Freeze();
			}

			string meta = LocalizationManager.FormatText(AppStrings.Preview_PdfPageMetaFormat, clampedPage, totalPages, Math.Round(widthPt).ToString("0"), Math.Round(heightPt).ToString("0"), FileFormatHelper.FormatSize(totalLength));
			return new FilePreviewSnapshot {
				Kind = FilePreviewKind.PdfDocument,
				FullPath = displayFullPath,
				FileName = entry.Name,
				SubtitleMeta = meta,
				ImageData = new ImagePreviewData(
					Bitmap: bmp,
					NaturalWidth: bmp.PixelWidth,
					NaturalHeight: bmp.PixelHeight,
					BitsPerPixel: 32,
					PixelFormatLabel: "Direct2D PDF Raster"
				),
				PdfData = new PdfDocumentPreviewData(
					PageCount: totalPages,
					CurrentPageNumber: clampedPage,
					PageWidthPoints: widthPt,
					PageHeightPoints: heightPt,
					RenderedPageBitmap: bmp
				),
			};
		} catch (OperationCanceledException) {
			throw;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return new FilePreviewSnapshot {
				Kind = FilePreviewKind.Error,
				FullPath = displayFullPath,
				FileName = entry.Name,
				ErrorMessage = LocalizationManager.FormatText(AppStrings.Preview_PdfRenderFailedFormat, ex.Message),
			};
		}
	}

	private readonly record struct ParsedSfntMetadata(
		string DisplayFamilyName,
		string TypographicFamilyName,
		string SubfamilyName,
		string FullName,
		string VersionText,
		string DesignerOrVendor,
		string OutlineFormat,
		int GlyphCount
	);

	private static ParsedSfntMetadata ParseOpenTypeSfntMetadata(ReadOnlySpan<byte> data, string fallbackName) {
		int sfntOffset = 0;
		uint tag = BinaryPrimitives.ReadUInt32BigEndian(data[..4]);
		string outlineFmt = "TrueType";

		if (tag == 0x74746366u) { // 'ttcf' TrueType Collection
			outlineFmt = AppStrings.Preview_FontTrueTypeCollection;
			if (data.Length >= 16) {
				uint firstOffset = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(12, 4));
				if (firstOffset < (uint)(data.Length - 12)) {
					sfntOffset = (int)firstOffset;
				}
			}
		} else if (tag == 0x4F54544Fu) { // 'OTTO' CFF
			outlineFmt = "OpenType CFF";
		}

		if (sfntOffset + 12 > data.Length) {
			return new ParsedSfntMetadata(fallbackName, fallbackName, "Regular", fallbackName, string.Empty, string.Empty, outlineFmt, 0);
		}

		ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(sfntOffset + 4, 2));
		int nameOffset = -1;
		int nameLength = 0;
		int maxpOffset = -1;
		int maxpLength = 0;

		int dirPos = sfntOffset + 12;
		for (int i = 0; i < numTables && dirPos + 16 <= data.Length; i++, dirPos += 16) {
			uint tblTag = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(dirPos, 4));
			uint tblOff = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(dirPos + 8, 4));
			uint tblLen = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(dirPos + 12, 4));
			if (tblOff > (uint)data.Length || tblLen > (uint)(data.Length - (int)tblOff)) {
				continue;
			}

			if (tblTag == 0x6E616D65u) { // 'name'
				nameOffset = (int)tblOff;
				nameLength = (int)tblLen;
			} else if (tblTag == 0x6D617870u) { // 'maxp'
				maxpOffset = (int)tblOff;
				maxpLength = (int)tblLen;
			}
		}

		int glyphCount = 0;
		if (maxpOffset >= 0 && maxpLength >= 6) {
			glyphCount = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(maxpOffset + 4, 2));
		}

		string? zhFamily = null;
		string? enFamily = null;
		string? subFamily = null;
		string? fullName = null;
		string? version = null;
		string? vendor = null;

		if (nameOffset >= 0 && nameLength >= 6) {
			ReadOnlySpan<byte> nameTbl = data.Slice(nameOffset, nameLength);
			ushort count = BinaryPrimitives.ReadUInt16BigEndian(nameTbl.Slice(2, 2));
			ushort stringOffset = BinaryPrimitives.ReadUInt16BigEndian(nameTbl.Slice(4, 2));

			int recPos = 6;
			for (int i = 0; i < count && recPos + 12 <= nameTbl.Length; i++, recPos += 12) {
				ushort platformId = BinaryPrimitives.ReadUInt16BigEndian(nameTbl.Slice(recPos, 2));
				ushort encodingId = BinaryPrimitives.ReadUInt16BigEndian(nameTbl.Slice(recPos + 2, 2));
				ushort languageId = BinaryPrimitives.ReadUInt16BigEndian(nameTbl.Slice(recPos + 4, 2));
				ushort nameId = BinaryPrimitives.ReadUInt16BigEndian(nameTbl.Slice(recPos + 6, 2));
				ushort len = BinaryPrimitives.ReadUInt16BigEndian(nameTbl.Slice(recPos + 8, 2));
				ushort off = BinaryPrimitives.ReadUInt16BigEndian(nameTbl.Slice(recPos + 10, 2));

				int strStart = stringOffset + off;
				if (len == 0 || strStart < 0 || strStart + len > nameTbl.Length) {
					continue;
				}

				// 优先解析 Windows Unicode (Platform 3) 或 Unicode (Platform 0) 大端 UTF-16BE
				if (platformId is not 3 and not 0) {
					continue;
				}
				if (platformId == 3 && encodingId is not 1 and not 10) {
					continue;
				}

				string decoded = Encoding.BigEndianUnicode.GetString(nameTbl.Slice(strStart, len)).Trim('\0').Trim();
				if (decoded.Length == 0) {
					continue;
				}

				bool isZh = languageId is 0x0804 or 0x0404 or 0x0C04;
				bool isEn = platformId == 0 || languageId == 0x0409;

				switch (nameId) {
					case 16:
					case 1:
						if (isZh && (zhFamily is null || nameId == 16)) {
							zhFamily = decoded;
						} else if (isEn && (enFamily is null || nameId == 16)) {
							enFamily = decoded;
						} else {
							enFamily ??= decoded;
						}
						break;
					case 2:
						if (subFamily is null || isEn) {
							subFamily = decoded;
						}
						break;
					case 4:
						if (isZh || fullName is null) {
							fullName = decoded;
						}
						break;
					case 5:
						version ??= decoded;
						break;
					case 9:
					case 8:
						vendor ??= decoded;
						break;
				}
			}
		}

		string displayFam = zhFamily ?? enFamily ?? fallbackName;
		string typoFam = enFamily ?? zhFamily ?? fallbackName;
		return new ParsedSfntMetadata(
			DisplayFamilyName: displayFam,
			TypographicFamilyName: typoFam,
			SubfamilyName: subFamily ?? "Regular",
			FullName: fullName ?? displayFam,
			VersionText: version ?? string.Empty,
			DesignerOrVendor: vendor ?? string.Empty,
			OutlineFormat: outlineFmt,
			GlyphCount: glyphCount
		);
	}
}
