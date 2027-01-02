using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;

namespace SimpleFileExplorer.Framework.FileOperations;

public readonly record struct FileDropRequest(
	IReadOnlyList<string> SourcePaths,
	string TargetDirectory,
	bool IsMove,
	bool TargetIsRecycleBin = false
);

/// <summary>
/// 跨列表、目录树与标签栏共享的原生 OLE 文件拖拽判定器：
/// 遵循 Windows 资源管理器标准修饰键语义（同卷默认移动、跨卷默认复制、Ctrl 强制复制、Shift 强制移动），
/// 并自动拦截“文件夹拖入自身/子目录”与“同目录内无意义微抖移动”。
/// </summary>
public static class ExplorerDropHelper {
	public const double TouchSafeDragThresholdDip = 12.0;
	public const string QuickAccessPinSourceFormat = "SimpleFileExplorer.QuickAccessPinSource";

	public static DataObject CreateDirectoryReferenceDataObject(string localDirectoryPath) {
		string normalized = ExplorerLocation.NormalizeLocalPath(localDirectoryPath);
		DataObject data = new();
		data.SetData(DataFormats.FileDrop, new[] { normalized });
		data.SetData(QuickAccessPinSourceFormat, true);
		return data;
	}

	public static bool IsQuickAccessPinSource(IDataObject? data) => data is not null && data.GetDataPresent(QuickAccessPinSourceFormat);

	public static DragDropEffects ResolveQuickAccessPinDropEffect(
		IDataObject? data,
		DragDropEffects allowedEffects,
		out List<string> directoryPaths
	) {
		directoryPaths = [];
		if ((allowedEffects & (DragDropEffects.Link | DragDropEffects.Copy | DragDropEffects.Move)) == 0) {
			return DragDropEffects.None;
		}

		if (!TryExtractFileDropPaths(data, out List<string> extracted)) {
			return DragDropEffects.None;
		}

		HashSet<string> dedupe = new(StringComparer.OrdinalIgnoreCase);
		foreach (string src in extracted) {
			if (!dedupe.Add(src) || QuickAccessService.IsProtectedRecycleBinPath(src)) {
				continue;
			}
			string extSrc = Win32FileSystemNative.ToExtendedLengthPath(src);
			if (Directory.Exists(extSrc)) {
				directoryPaths.Add(src);
			}
		}

		if (directoryPaths.Count == 0) {
			return DragDropEffects.None;
		}

		if ((allowedEffects & DragDropEffects.Link) != 0) {
			return DragDropEffects.Link;
		}
		if ((allowedEffects & DragDropEffects.Copy) != 0) {
			return DragDropEffects.Copy;
		}
		return DragDropEffects.Move;
	}

	public static bool TryExtractFileDropPaths(IDataObject? data, out List<string> normalizedPaths) {
		normalizedPaths = [];
		if (data is null || !data.GetDataPresent(DataFormats.FileDrop)) {
			return false;
		}

		if (data.GetData(DataFormats.FileDrop) is not string[] rawPaths || rawPaths.Length == 0) {
			return false;
		}

		normalizedPaths = new List<string>(rawPaths.Length);
		foreach (string raw in rawPaths) {
			if (!string.IsNullOrWhiteSpace(raw)) {
				normalizedPaths.Add(ExplorerLocation.NormalizeLocalPath(raw));
			}
		}

		return normalizedPaths.Count > 0;
	}

	public static DragDropEffects ResolveDropEffect(
		IDataObject? data,
		DragDropKeyStates keyStates,
		DragDropEffects allowedEffects,
		string? targetDirectory,
		out List<string> sourcePaths
	) {
		sourcePaths = [];
		if (string.IsNullOrWhiteSpace(targetDirectory)) {
			return DragDropEffects.None;
		}

		if (!TryExtractFileDropPaths(data, out sourcePaths)) {
			return DragDropEffects.None;
		}

		bool ctrl = (keyStates & DragDropKeyStates.ControlKey) != 0;
		bool shift = (keyStates & DragDropKeyStates.ShiftKey) != 0;

		// 从标签页头或面包屑拖出的目录引用默认仅用于固定到快速访问，禁止在普通文件夹上意外触发移动/复制（按住 Ctrl 显式复制除外）
		if (IsQuickAccessPinSource(data) && !ctrl) {
			sourcePaths = [];
			return DragDropEffects.None;
		}

		// 便携设备 (MTP) 存储卷或子文件夹仅支持复制上传，不允许落到设备根节点
		if (ExplorerLocation.TryParseMtpVirtualPath(targetDirectory, out _, out string mtpTargetObj)) {
			if (string.IsNullOrWhiteSpace(mtpTargetObj) || (allowedEffects & DragDropEffects.Copy) == 0) {
				sourcePaths = [];
				return DragDropEffects.None;
			}
			return DragDropEffects.Copy;
		}

		string normTarget = ExplorerLocation.NormalizeLocalPath(targetDirectory);

		DragDropEffects preferred;
		if (ctrl && !shift) {
			preferred = DragDropEffects.Copy;
		} else if (shift && !ctrl) {
			preferred = DragDropEffects.Move;
		} else {
			bool allSameVolume = AreAllOnSameVolume(sourcePaths, normTarget);
			preferred = allSameVolume ? DragDropEffects.Move : DragDropEffects.Copy;
		}

		DragDropEffects resolved = DragDropEffects.None;
		if ((allowedEffects & preferred) != 0) {
			resolved = preferred;
		} else if ((allowedEffects & DragDropEffects.Copy) != 0) {
			resolved = DragDropEffects.Copy;
		} else if ((allowedEffects & DragDropEffects.Move) != 0) {
			resolved = DragDropEffects.Move;
		}

		if (resolved == DragDropEffects.None) {
			return DragDropEffects.None;
		}

		bool allAlreadyInTargetFolder = true;
		foreach (string src in sourcePaths) {
			// 禁止把文件夹移动/复制到其自身或其子目录
			string extSrc = Win32FileSystemNative.ToExtendedLengthPath(src);
			if (Directory.Exists(extSrc)) {
				if (string.Equals(src, normTarget, StringComparison.OrdinalIgnoreCase)) {
					return DragDropEffects.None;
				}
				string prefix = src.EndsWith('\\') ? src : src + '\\';
				if (normTarget.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
					return DragDropEffects.None;
				}
			}

			string? srcParent = Path.GetDirectoryName(src);
			if (srcParent is null || !string.Equals(ExplorerLocation.NormalizeLocalPath(srcParent), normTarget, StringComparison.OrdinalIgnoreCase)) {
				allAlreadyInTargetFolder = false;
			}
		}

		// 在同一目录空白处无 Ctrl 松手（Move 到原目录）视作无操作，防止手指或鼠标轻拖误弹确认框
		if (resolved == DragDropEffects.Move && allAlreadyInTargetFolder) {
			return DragDropEffects.None;
		}

		return resolved;
	}

	public static DragDropEffects ResolveRecycleBinDropEffect(
		IDataObject? data,
		DragDropEffects allowedEffects,
		out List<string> sourcePaths
	) {
		sourcePaths = [];
		if (IsQuickAccessPinSource(data)) {
			return DragDropEffects.None;
		}
		if ((allowedEffects & DragDropEffects.Move) == 0 && (allowedEffects & DragDropEffects.Copy) == 0) {
			return DragDropEffects.None;
		}

		if (!TryExtractFileDropPaths(data, out List<string> extracted)) {
			return DragDropEffects.None;
		}

		List<string> valid = new(extracted.Count);
		foreach (string src in extracted) {
			// 禁止把驱动器根目录或已经在 $Recycle.Bin 中的条目再次拖入回收站
			if (src.Length <= 3 || src.Contains(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase)) {
				continue;
			}
			valid.Add(src);
		}

		if (valid.Count == 0) {
			return DragDropEffects.None;
		}

		sourcePaths = valid;
		return (allowedEffects & DragDropEffects.Move) != 0 ? DragDropEffects.Move : DragDropEffects.Copy;
	}

	private static bool AreAllOnSameVolume(IReadOnlyList<string> sources, string targetDirectory) {
		string? targetRoot = Path.GetPathRoot(targetDirectory);
		if (string.IsNullOrEmpty(targetRoot)) {
			return false;
		}

		foreach (string src in sources) {
			string? srcRoot = Path.GetPathRoot(src);
			if (string.IsNullOrEmpty(srcRoot) || !string.Equals(srcRoot, targetRoot, StringComparison.OrdinalIgnoreCase)) {
				return false;
			}
		}

		return true;
	}
}
