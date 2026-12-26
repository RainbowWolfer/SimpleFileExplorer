using SimpleFileExplorer.Framework.FileSystem;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;

namespace SimpleFileExplorer.Framework.Services;

public enum ClipboardPayloadKind : byte {
	None = 0,
	FileDrop = 1,
	NavigableTextPath = 2,
}

public readonly record struct ClipboardInspectionResult(
	ClipboardPayloadKind Kind,
	IReadOnlyList<string> FilePaths,
	bool IsMoveEffect,
	string? NavigableTextPath
);

public interface IExplorerClipboardService {
	event Action? CutPathsChanged;

	bool HasPendingCutPaths { get; }

	bool IsPendingCut(string fullPath);

	void ClearPendingCut();

	void CompletePendingCutOperation();

	bool SetFileClipboard(IReadOnlyList<string> paths, bool isCut);

	bool SetPlainText(string text);

	ClipboardInspectionResult InspectClipboard();
}

/// <summary>
/// 系统剪贴板（<c>CF_HDROP</c> + <c>Preferred DropEffect</c>）互通与跨窗口待剪切半透明标记服务。
/// </summary>
public sealed class ExplorerClipboardService : IExplorerClipboardService {
	public const string PreferredDropEffectFormat = "Preferred DropEffect";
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
		ClearPendingCut();
		try {
			Clipboard.Clear();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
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

	public ClipboardInspectionResult InspectClipboard() {
		try {
			IDataObject? dataObject = Clipboard.GetDataObject();
			return InspectDataObject(dataObject);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return new ClipboardInspectionResult(ClipboardPayloadKind.None, [], IsMoveEffect: false, NavigableTextPath: null);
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
		if (dataObject.GetDataPresent(DataFormats.UnicodeText) || dataObject.GetDataPresent(DataFormats.Text)) {
			string? rawText = (dataObject.GetData(DataFormats.UnicodeText) ?? dataObject.GetData(DataFormats.Text)) as string;
			if (TryExtractNavigablePathFromText(rawText, out string? validPath)) {
				return new ClipboardInspectionResult(
					ClipboardPayloadKind.NavigableTextPath,
					[],
					IsMoveEffect: false,
					NavigableTextPath: validPath
				);
			}
		}

		return new ClipboardInspectionResult(ClipboardPayloadKind.None, [], IsMoveEffect: false, NavigableTextPath: null);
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
		if (unquoted.Length == 0 || unquoted.Length > 4096) {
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
