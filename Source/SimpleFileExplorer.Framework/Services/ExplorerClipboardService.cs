using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;

namespace SimpleFileExplorer.Framework.Services;

public enum ClipboardPayloadKind : byte {
	None = 0,
	FileDrop = 1,
	NavigableTextPath = 2,
	ImageBitmap = 3,
	PlainTextContent = 4,
	ArchiveEntries = 5,
}

public sealed record ArchiveClipboardPayload(
	string ArchiveLocalPath,
	string BaseInnerFolder,
	IReadOnlyList<string> SelectedInnerPaths
);

public readonly record struct ClipboardInspectionResult(
	ClipboardPayloadKind Kind,
	IReadOnlyList<string> FilePaths,
	bool IsMoveEffect,
	string? NavigableTextPath,
	string? RawTextContent = null,
	ArchiveClipboardPayload? ArchivePayload = null
);

public readonly record struct ClipboardImagePreviewInfo(
	BitmapSource? PreviewBitmap,
	int PixelWidth,
	int PixelHeight,
	int BitsPerPixel
);

public interface IExplorerClipboardService {
	event Action? CutPathsChanged;

	bool HasPendingCutPaths { get; }

	bool IsPendingCut(string fullPath);

	void ClearPendingCut();

	void CompletePendingCutOperation();

	bool ClearClipboard();

	bool SetFileClipboard(IReadOnlyList<string> paths, bool isCut);

	bool RemovePathsFromFileClipboard(IReadOnlyCollection<string> pathsToRemove);

	bool SetCurrentFileClipboardMode(bool isCut);

	bool SetArchiveEntriesClipboard(
		string archiveLocalPath,
		string? baseInnerFolder,
		IReadOnlyList<string> innerRelativePaths,
		IReadOnlyList<string>? stagedLocalFilePaths = null
	);

	bool SetPlainText(string text);

	ClipboardInspectionResult InspectClipboard();

	bool TryExtractClipboardImagePreview(out ClipboardImagePreviewInfo preview);

	string BuildShortSummaryTooltip(ClipboardInspectionResult? snapshotOverride = null);

	bool TryExtractDirectPasteFilePayload(out string suggestedFileName, out byte[] fileBytes);
}

/// <summary>
/// 系统剪贴板（<c>CF_HDROP</c> + <c>Preferred DropEffect</c>）互通与跨窗口待剪切半透明标记服务。
/// </summary>
public sealed class ExplorerClipboardService : IExplorerClipboardService {
	public const string PreferredDropEffectFormat = "Preferred DropEffect";
	public const string ArchiveEntriesClipboardFormat = "SimpleFileExplorer.ArchiveEntries.v1";
	private const uint DropEffectCopy = 1;
	private const uint DropEffectMove = 2;
	private const uint DropEffectLink = 4;

	public static ExplorerClipboardService Instance { get; } = new();

	private readonly object gate = new();
	private HashSet<string> pendingCutSet = new(StringComparer.OrdinalIgnoreCase);

	public event Action? CutPathsChanged;

	public bool HasPendingCutPaths {
		get {
			lock (gate) {
				return pendingCutSet.Count > 0;
			}
		}
	}

	private ExplorerClipboardService() {
	}

	public bool IsPendingCut(string fullPath) {
		if (string.IsNullOrEmpty(fullPath)) {
			return false;
		}
		lock (gate) {
			return pendingCutSet.Count > 0 && pendingCutSet.Contains(fullPath);
		}
	}

	public void ClearPendingCut() {
		bool hadAny;
		lock (gate) {
			hadAny = pendingCutSet.Count > 0;
			if (hadAny) {
				pendingCutSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			}
		}
		if (hadAny) {
			CutPathsChanged?.Invoke();
		}
	}

	public void CompletePendingCutOperation() {
		_ = ClearClipboard();
	}

	public bool ClearClipboard() {
		ClearPendingCut();
		try {
			Clipboard.Clear();
			return true;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		}
	}

	public bool RemovePathsFromFileClipboard(IReadOnlyCollection<string> pathsToRemove) {
		if (pathsToRemove is null || pathsToRemove.Count == 0) {
			return false;
		}

		ClipboardInspectionResult current = InspectClipboard();
		if (current.Kind != ClipboardPayloadKind.FileDrop || current.FilePaths.Count == 0) {
			return false;
		}

		List<string> remaining = FilterRemainingPaths(current.FilePaths, pathsToRemove);
		if (remaining.Count == current.FilePaths.Count) {
			return false;
		}
		if (remaining.Count == 0) {
			return ClearClipboard();
		}

		return SetFileClipboard(remaining, isCut: current.IsMoveEffect);
	}

	public static List<string> FilterRemainingPaths(IReadOnlyList<string> existingPaths, IReadOnlyCollection<string> pathsToRemove) {
		HashSet<string> removeSet = new(StringComparer.OrdinalIgnoreCase);
		foreach (string raw in pathsToRemove) {
			if (!string.IsNullOrWhiteSpace(raw)) {
				_ = removeSet.Add(ExplorerLocation.NormalizeLocalPath(raw));
			}
		}

		List<string> remaining = new(existingPaths.Count);
		for (int i = 0; i < existingPaths.Count; i++) {
			string norm = ExplorerLocation.NormalizeLocalPath(existingPaths[i]);
			if (norm.Length > 0 && !removeSet.Contains(norm)) {
				remaining.Add(norm);
			}
		}
		return remaining;
	}

	public bool SetCurrentFileClipboardMode(bool isCut) {
		ClipboardInspectionResult current = InspectClipboard();
		if (current.Kind != ClipboardPayloadKind.FileDrop || current.FilePaths.Count == 0) {
			return false;
		}
		if (current.IsMoveEffect == isCut) {
			return true;
		}
		return SetFileClipboard(current.FilePaths, isCut);
	}

	public bool TryExtractClipboardImagePreview(out ClipboardImagePreviewInfo preview) {
		preview = default;
		try {
			IDataObject? dataObject = Clipboard.GetDataObject();
			return TryExtractImagePreviewFromDataObject(dataObject, out preview);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		}
	}

	public static bool TryExtractImagePreviewFromDataObject(IDataObject? dataObject, out ClipboardImagePreviewInfo preview) {
		preview = default;
		if (dataObject is null) {
			return false;
		}

		// 1. 优先读取 PNG 原始流（保留透明通道与原始尺寸）
		try {
			if (dataObject.GetDataPresent("PNG")) {
				object? pngRaw = dataObject.GetData("PNG");
				byte[]? pngBytes = null;
				if (pngRaw is Stream pngStream) {
					if (pngStream.CanSeek) {
						_ = pngStream.Seek(0, SeekOrigin.Begin);
					}
					using MemoryStream copyMs = new();
					pngStream.CopyTo(copyMs);
					pngBytes = copyMs.ToArray();
				} else if (pngRaw is byte[] arr) {
					pngBytes = arr;
				}

				if (pngBytes is not null && pngBytes.Length >= 24) {
					int natW = 0;
					int natH = 0;
					using (MemoryStream hdrMs = new(pngBytes, writable: false)) {
						BitmapDecoder dec = BitmapDecoder.Create(
							hdrMs,
							BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
							BitmapCacheOption.None
						);
						if (dec.Frames.Count > 0) {
							natW = dec.Frames[0].PixelWidth;
							natH = dec.Frames[0].PixelHeight;
						}
					}

					using MemoryStream loadMs = new(pngBytes, writable: false);
					BitmapImage bmp = new();
					bmp.BeginInit();
					bmp.CacheOption = BitmapCacheOption.OnLoad;
					bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
					if (natW > 360) {
						bmp.DecodePixelWidth = 360;
					}
					bmp.StreamSource = loadMs;
					bmp.EndInit();
					bmp.Freeze();

					preview = new ClipboardImagePreviewInfo(
						PreviewBitmap: bmp,
						PixelWidth: natW > 0 ? natW : bmp.PixelWidth,
						PixelHeight: natH > 0 ? natH : bmp.PixelHeight,
						BitsPerPixel: bmp.Format.BitsPerPixel
					);
					return true;
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		// 2. 回退读取 WPF BitmapSource / Clipboard.GetImage
		try {
			BitmapSource? rawBmp = dataObject.GetData(DataFormats.Bitmap) as BitmapSource;
			if (rawBmp is null && ReferenceEquals(dataObject, Clipboard.GetDataObject()) && Clipboard.ContainsImage()) {
				rawBmp = Clipboard.GetImage();
			}
			if (rawBmp is not null) {
				BitmapSource frozen = rawBmp.IsFrozen ? rawBmp : (BitmapSource)rawBmp.CloneCurrentValue();
				if (frozen.CanFreeze && !frozen.IsFrozen) {
					frozen.Freeze();
				}
				preview = new ClipboardImagePreviewInfo(
					PreviewBitmap: frozen,
					PixelWidth: frozen.PixelWidth,
					PixelHeight: frozen.PixelHeight,
					BitsPerPixel: frozen.Format.BitsPerPixel
				);
				return true;
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		return false;
	}

	public string BuildShortSummaryTooltip(ClipboardInspectionResult? snapshotOverride = null) {
		ClipboardInspectionResult snap = snapshotOverride ?? InspectClipboard();
		return snap.Kind switch {
			ClipboardPayloadKind.FileDrop => snap.FilePaths.Count == 1
				? LocalizationManager.Format(snap.IsMoveEffect ? nameof(AppStrings.Clipboard_PasteCutItemFormat) : nameof(AppStrings.Clipboard_PasteCopyItemFormat), snap.IsMoveEffect ? "Paste (Ctrl+V)\nCut: {0}" : "Paste (Ctrl+V)\nCopy: {0}", Path.GetFileName(snap.FilePaths[0]))
				: LocalizationManager.Format(snap.IsMoveEffect ? nameof(AppStrings.Clipboard_PasteCutItemsFormat) : nameof(AppStrings.Clipboard_PasteCopyItemsFormat), snap.IsMoveEffect ? "Paste (Ctrl+V)\nCut {0} items" : "Paste (Ctrl+V)\nCopy {0} items", snap.FilePaths.Count.ToString("N0", CultureInfo.CurrentCulture)),
			ClipboardPayloadKind.ArchiveEntries when snap.ArchivePayload is not null =>
				LocalizationManager.Format(nameof(AppStrings.Clipboard_PasteArchiveItemsFormat), "Paste (Ctrl+V)\n{0} archive item(s)", snap.ArchivePayload.SelectedInnerPaths.Count.ToString("N0", CultureInfo.CurrentCulture)),
			ClipboardPayloadKind.ImageBitmap => AppStrings.Clipboard_PasteImage,
			ClipboardPayloadKind.NavigableTextPath => AppStrings.Clipboard_PastePathText,
			ClipboardPayloadKind.PlainTextContent when !string.IsNullOrEmpty(snap.RawTextContent) =>
				LocalizationManager.Format(nameof(AppStrings.Clipboard_PasteTextFormat), "Paste (Ctrl+V)\nText ({0} chars)", snap.RawTextContent.Length.ToString("N0", CultureInfo.CurrentCulture)),
			_ => AppStrings.Clipboard_PasteDefault,
		};
	}

	public bool SetFileClipboard(IReadOnlyList<string> paths, bool isCut) {
		if (paths is null || paths.Count == 0) {
			return false;
		}

		StringCollection dropCollection = [];
		HashSet<string> nextCutSet = new(StringComparer.OrdinalIgnoreCase);

		foreach (string raw in paths) {
			if (string.IsNullOrWhiteSpace(raw)) {
				continue;
			}
			string normalized = ExplorerLocation.NormalizeLocalPath(raw);
			dropCollection.Add(normalized);
			if (isCut) {
				_ = nextCutSet.Add(normalized);
			}
		}

		if (dropCollection.Count == 0) {
			return false;
		}

		DataObject dataObj = BuildFileDropDataObject(dropCollection, isCut);

		try {
			Clipboard.SetDataObject(dataObj, copy: true);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		}

		lock (gate) {
			pendingCutSet = nextCutSet;
		}
		CutPathsChanged?.Invoke();
		return true;
	}

	public bool SetPlainText(string text) {
		if (string.IsNullOrEmpty(text)) {
			return false;
		}
		try {
			Clipboard.SetDataObject(text, copy: true);
			return true;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		}
	}

	public bool SetArchiveEntriesClipboard(
		string archiveLocalPath,
		string? baseInnerFolder,
		IReadOnlyList<string> innerRelativePaths,
		IReadOnlyList<string>? stagedLocalFilePaths = null
	) {
		if (string.IsNullOrWhiteSpace(archiveLocalPath) || innerRelativePaths is null || innerRelativePaths.Count == 0) {
			return false;
		}

		DataObject? dataObj = BuildArchiveEntriesDataObject(archiveLocalPath, baseInnerFolder, innerRelativePaths, stagedLocalFilePaths);
		if (dataObj is null) {
			return false;
		}

		ClearPendingCut();
		try {
			Clipboard.SetDataObject(dataObj, copy: true);
			return true;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		}
	}

	public static DataObject? BuildArchiveEntriesDataObject(
		string archiveLocalPath,
		string? baseInnerFolder,
		IReadOnlyList<string> innerRelativePaths,
		IReadOnlyList<string>? stagedLocalFilePaths = null
	) {
		string normArchive = ExplorerLocation.NormalizeLocalPath(archiveLocalPath);
		if (normArchive.Length == 0 || innerRelativePaths is null || innerRelativePaths.Count == 0) {
			return null;
		}

		string normBase = ExplorerLocation.NormalizeArchiveInnerPath(baseInnerFolder);
		List<string> validInners = new(innerRelativePaths.Count);
		StringBuilder textLines = new();

		foreach (string raw in innerRelativePaths) {
			string clean = ExplorerLocation.NormalizeArchiveInnerPath(raw);
			if (clean.Length > 0) {
				validInners.Add(clean);
				if (textLines.Length > 0) {
					_ = textLines.AppendLine();
				}
				_ = textLines.Append(ExplorerLocation.FormatArchiveVirtualPath(normArchive, clean));
			}
		}

		if (validInners.Count == 0) {
			return null;
		}

		// 紧凑行协议：第 1 行压缩包路径，第 2 行基准子目录，后续每行一个包内相对路径
		StringBuilder serialized = new();
		_ = serialized.AppendLine(normArchive);
		_ = serialized.AppendLine(normBase);
		foreach (string inner in validInners) {
			_ = serialized.AppendLine(inner);
		}

		DataObject obj = new();
		obj.SetData(ArchiveEntriesClipboardFormat, serialized.ToString());
		obj.SetData(DataFormats.UnicodeText, textLines.ToString());

		// 同步写入标准 CF_HDROP（FileDrop）+ DROPEFFECT_COPY，使压缩包内复制/剪切可直接粘贴到桌面、系统资源管理器或其他外部应用
		if (stagedLocalFilePaths is { Count: > 0 }) {
			StringCollection dropList = [];
			foreach (string rawStaged in stagedLocalFilePaths) {
				if (string.IsNullOrWhiteSpace(rawStaged)) {
					continue;
				}
				string normStaged = ExplorerLocation.NormalizeLocalPath(rawStaged);
				if (normStaged.Length > 0 && (File.Exists(normStaged) || Directory.Exists(normStaged))) {
					_ = dropList.Add(normStaged);
				}
			}

			if (dropList.Count > 0) {
				obj.SetFileDropList(dropList);
				byte[] effectBytes = BitConverter.GetBytes(DropEffectCopy | DropEffectLink);
				obj.SetData(PreferredDropEffectFormat, new MemoryStream(effectBytes, writable: false));
			}
		}

		return obj;
	}

	public ClipboardInspectionResult InspectClipboard() {
		try {
			IDataObject? dataObject = Clipboard.GetDataObject();
			return InspectDataObject(dataObject);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return new ClipboardInspectionResult(ClipboardPayloadKind.None, [], IsMoveEffect: false, NavigableTextPath: null);
		}
	}

	public bool TryExtractDirectPasteFilePayload(out string suggestedFileName, out byte[] fileBytes) {
		suggestedFileName = string.Empty;
		fileBytes = [];
		try {
			IDataObject? dataObject = Clipboard.GetDataObject();
			return TryExtractDirectPasteFilePayloadFromDataObject(dataObject, DateTime.Now, out suggestedFileName, out fileBytes);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		}
	}

	public static DataObject BuildFileDropDataObject(StringCollection dropCollection, bool isCut) {
		DataObject dataObj = new();
		dataObj.SetFileDropList(dropCollection);

		uint effect = isCut ? DropEffectMove : (DropEffectCopy | DropEffectLink);
		byte[] effectBytes = BitConverter.GetBytes(effect);
		dataObj.SetData(PreferredDropEffectFormat, new MemoryStream(effectBytes, writable: false));
		return dataObj;
	}

	public static ClipboardInspectionResult InspectDataObject(IDataObject? dataObject) {
		if (dataObject is null) {
			return new ClipboardInspectionResult(ClipboardPayloadKind.None, [], IsMoveEffect: false, NavigableTextPath: null);
		}

		// 优先级 0：压缩包内复制的待按需解压条目
		if (dataObject.GetDataPresent(ArchiveEntriesClipboardFormat)) {
			string? serialized = dataObject.GetData(ArchiveEntriesClipboardFormat) as string;
			if (TryParseArchiveClipboardPayload(serialized, out ArchiveClipboardPayload? archPayload) && archPayload is not null) {
				return new ClipboardInspectionResult(
					ClipboardPayloadKind.ArchiveEntries,
					[],
					IsMoveEffect: false,
					NavigableTextPath: null,
					RawTextContent: null,
					ArchivePayload: archPayload
				);
			}
		}

		// 优先级 1：检查 CF_HDROP 文件列表（复制/剪切粘贴文件）
		if (dataObject.GetDataPresent(DataFormats.FileDrop)) {
			string[]? rawFiles = dataObject.GetData(DataFormats.FileDrop) as string[];
			if (rawFiles is not null && rawFiles.Length > 0) {
				List<string> normalizedList = new(rawFiles.Length);
				foreach (string f in rawFiles) {
					if (!string.IsNullOrWhiteSpace(f)) {
						normalizedList.Add(ExplorerLocation.NormalizeLocalPath(f));
					}
				}

				if (normalizedList.Count > 0) {
					bool isMove = ReadIsMoveDropEffect(dataObject)
						|| Instance.AllMatchPendingCut(normalizedList);
					return new ClipboardInspectionResult(
						ClipboardPayloadKind.FileDrop,
						normalizedList,
						IsMoveEffect: isMove,
						NavigableTextPath: null
					);
				}
			}
		}

		// 优先级 2：若非文件剪贴板，检查是否为可直接智能跳转的文本路径
		string? rawText = null;
		if (dataObject.GetDataPresent(DataFormats.UnicodeText) || dataObject.GetDataPresent(DataFormats.Text)) {
			rawText = (dataObject.GetData(DataFormats.UnicodeText) ?? dataObject.GetData(DataFormats.Text)) as string;
			if (TryExtractNavigablePathFromText(rawText, out string? validPath)) {
				return new ClipboardInspectionResult(
					ClipboardPayloadKind.NavigableTextPath,
					[],
					IsMoveEffect: false,
					NavigableTextPath: validPath
				);
			}
		}

		// 优先级 3：检查剪贴板截图 / 图像位图（Ctrl+V 可直接落盘为无损 PNG）
		if (HasImageInDataObject(dataObject)) {
			return new ClipboardInspectionResult(
				ClipboardPayloadKind.ImageBitmap,
				[],
				IsMoveEffect: false,
				NavigableTextPath: null
			);
		}

		// 优先级 4：非路径纯文本（代码片段、报错堆栈、笔记等，Ctrl+V 可直接落盘为 UTF-8 .txt 文件）
		if (!string.IsNullOrWhiteSpace(rawText)) {
			return new ClipboardInspectionResult(
				ClipboardPayloadKind.PlainTextContent,
				[],
				IsMoveEffect: false,
				NavigableTextPath: null,
				RawTextContent: rawText
			);
		}

		return new ClipboardInspectionResult(ClipboardPayloadKind.None, [], IsMoveEffect: false, NavigableTextPath: null);
	}

	public static bool HasImageInDataObject(IDataObject? dataObject) {
		if (dataObject is null) {
			return false;
		}
		try {
			return dataObject.GetDataPresent("PNG")
				|| dataObject.GetDataPresent(DataFormats.Bitmap)
				|| dataObject.GetDataPresent(DataFormats.Dib);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		}
	}

	public static bool TryExtractDirectPasteFilePayloadFromDataObject(
		IDataObject? dataObject,
		DateTime timestamp,
		out string suggestedFileName,
		out byte[] fileBytes
	) {
		suggestedFileName = string.Empty;
		fileBytes = [];
		if (dataObject is null) {
			return false;
		}

		ClipboardInspectionResult inspected = InspectDataObject(dataObject);
		string stamp = timestamp.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);

		if (inspected.Kind == ClipboardPayloadKind.ImageBitmap) {
			// 优先直取原始 PNG 字节流（零重编码损耗，保留透明通道）
			try {
				if (dataObject.GetDataPresent("PNG")) {
					object? pngRaw = dataObject.GetData("PNG");
					if (pngRaw is Stream pngStream) {
						if (pngStream.CanSeek) {
							_ = pngStream.Seek(0, SeekOrigin.Begin);
						}
						using MemoryStream ms = new();
						pngStream.CopyTo(ms);
						byte[] extracted = ms.ToArray();
						if (extracted.Length >= 8) {
							suggestedFileName = $"Clipboard_{stamp}.png";
							fileBytes = extracted;
							return true;
						}
					} else if (pngRaw is byte[] pngArr && pngArr.Length >= 8) {
						suggestedFileName = $"Clipboard_{stamp}.png";
						fileBytes = pngArr;
						return true;
					}
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}

			try {
				BitmapSource? bmp = dataObject.GetData(DataFormats.Bitmap) as BitmapSource;
				if (bmp is null && ReferenceEquals(dataObject, Clipboard.GetDataObject()) && Clipboard.ContainsImage()) {
					bmp = Clipboard.GetImage();
				}
				if (bmp is not null) {
					PngBitmapEncoder encoder = new();
					encoder.Frames.Add(BitmapFrame.Create(bmp));
					using MemoryStream ms = new();
					encoder.Save(ms);
					byte[] encoded = ms.ToArray();
					if (encoded.Length > 0) {
						suggestedFileName = $"Clipboard_{stamp}.png";
						fileBytes = encoded;
						return true;
					}
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
			return false;
		}

		if (inspected.Kind == ClipboardPayloadKind.PlainTextContent && !string.IsNullOrEmpty(inspected.RawTextContent)) {
			UTF8Encoding utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
			suggestedFileName = $"Clipboard_{stamp}.txt";
			fileBytes = utf8NoBom.GetBytes(inspected.RawTextContent);
			return fileBytes.Length > 0;
		}

		return false;
	}

	public static bool ReadIsMoveDropEffect(IDataObject dataObject) {
		try {
			if (!dataObject.GetDataPresent(PreferredDropEffectFormat)) {
				return false;
			}
			object? raw = dataObject.GetData(PreferredDropEffectFormat);
			if (raw is Stream stream && stream.Length >= 4) {
				if (stream.CanSeek) {
					_ = stream.Seek(0, SeekOrigin.Begin);
				}
				Span<byte> buf = stackalloc byte[4];
				int read = stream.Read(buf);
				if (read == 4) {
					uint effect = BitConverter.ToUInt32(buf);
					return (effect & DropEffectMove) != 0 && (effect & DropEffectCopy) == 0;
				}
			} else if (raw is byte[] bytes && bytes.Length >= 4) {
				uint effect = BitConverter.ToUInt32(bytes, 0);
				return (effect & DropEffectMove) != 0 && (effect & DropEffectCopy) == 0;
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		return false;
	}

	public static bool TryExtractNavigablePathFromText(string? rawText, out string? validPath) {
		validPath = null;
		if (string.IsNullOrWhiteSpace(rawText)) {
			return false;
		}

		string trimmed = rawText.Trim();
		// 多行文本时不误当作单路径跳转
		if (trimmed.Contains('\n') || trimmed.Contains('\r')) {
			return false;
		}

		string unquoted = Environment.ExpandEnvironmentVariables(trimmed.Trim('"').Trim());
		if (unquoted.Length is 0 or > 4096) {
			return false;
		}

		if (!ExplorerLocation.TryParse(unquoted, out ExplorerLocation parsed)) {
			return false;
		}

		if (parsed.Kind is LocationKind.ThisPc or LocationKind.QuickAccess) {
			validPath = parsed.AddressText;
			return true;
		}

		if (parsed.Kind == LocationKind.LocalPath) {
			string ext = Win32FileSystemNative.ToExtendedLengthPath(parsed.Path);
			if (Directory.Exists(ext) || File.Exists(ext)) {
				validPath = parsed.Path;
				return true;
			}
		}

		return false;
	}

	private static bool TryParseArchiveClipboardPayload(string? serialized, out ArchiveClipboardPayload? payload) {
		payload = null;
		if (string.IsNullOrWhiteSpace(serialized)) {
			return false;
		}

		string[] lines = serialized.Split(["\r\n", "\n"], StringSplitOptions.None);
		if (lines.Length < 3) {
			return false;
		}

		string normArchive = ExplorerLocation.NormalizeLocalPath(lines[0]);
		if (normArchive.Length == 0) {
			return false;
		}

		string normBase = ExplorerLocation.NormalizeArchiveInnerPath(lines[1]);
		List<string> inners = [];
		for (int i = 2; i < lines.Length; i++) {
			string item = ExplorerLocation.NormalizeArchiveInnerPath(lines[i]);
			if (item.Length > 0) {
				inners.Add(item);
			}
		}

		if (inners.Count == 0) {
			return false;
		}

		payload = new ArchiveClipboardPayload(normArchive, normBase, inners);
		return true;
	}

	private bool AllMatchPendingCut(IReadOnlyList<string> paths) {
		lock (gate) {
			if (pendingCutSet.Count == 0 || paths.Count == 0) {
				return false;
			}
			foreach (string p in paths) {
				if (!pendingCutSet.Contains(p)) {
					return false;
				}
			}
			return true;
		}
	}
}
