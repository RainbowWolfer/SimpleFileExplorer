using Microsoft.Win32;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Shell;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace SimpleFileExplorer.Framework.Services;

public enum TerminalKind : byte {
	AutoPreferred = 0,
	WindowsTerminal = 1,
	PowerShell = 2,
	CommandPrompt = 3,
	ElevatedTerminal = 4,
}

public interface IShellIntegrationService {
	bool ShowPropertiesDialog(nint ownerHwnd, string targetPath);

	bool ShowPropertiesDialog(nint ownerHwnd, IReadOnlyList<string> targetPaths);

	bool ShowOpenWithDialog(nint ownerHwnd, string filePath);

	bool OpenTerminal(string workingDirectory, TerminalKind kind = TerminalKind.AutoPreferred);

	bool RevealInSystemExplorer(string targetPath, bool selectTarget = true);

	bool RevealPathsInSystemExplorer(IReadOnlyList<string> targetPaths);

	bool OpenFolderAndSelectItemsInSystemExplorer(string folderPath, IReadOnlyList<string>? selectedChildPaths);

	bool OpenShellLocationInSystemExplorer(string shellTarget);

	bool ShowNativeContextMenu(
		nint ownerHwnd,
		IReadOnlyList<string> targetPaths,
		Point screenPixelPoint,
		bool isFolderBackground = false,
		bool includeExtendedVerbs = false
	);

	bool TryProbeNativeContextMenuCount(
		IReadOnlyList<string> targetPaths,
		bool isFolderBackground,
		out int menuItemCount
	);

	bool IsFolderContextMenuRegistered(string? classesRootSubKeyOverride = null);

	bool RegisterFolderContextMenu(
		out string? errorMessage,
		string? executablePathOverride = null,
		string? classesRootSubKeyOverride = null
	);

	bool UnregisterFolderContextMenu(
		out string? errorMessage,
		string? classesRootSubKeyOverride = null
	);
}

/// <summary>
/// Windows Shell 系统级集成服务：
/// 1. 原生 Win32 <c>IContextMenu / IContextMenu2 / IContextMenu3</c> 弹出菜单（支持 7-Zip、Git、VS Code 等第三方自绘菜单扩展）；
/// 2. <c>SHObjectProperties</c> 原生属性对话框、<c>SHOpenWithDialog</c> 打开方式对话框；
/// 3. Windows Terminal / PowerShell / CMD / 提权管理员终端启动与系统 Explorer 定位。
/// </summary>
public sealed class ShellIntegrationService : IShellIntegrationService {
	public const string ThisPcShellParsingName = "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}";
	public const string RecycleBinShellParsingName = "::{645FF040-5081-101B-9F08-00AA002F954E}";
	public const string QuickAccessShellParsingName = "shell:::{679f85cb-0220-4080-b29b-5540cc05aab6}";

	private const uint CmdIdFirst = 1;
	private const uint CmdIdLast = 0x7FFF;

	public static ShellIntegrationService Instance { get; } = new();

	private ShellIntegrationService() {
	}

	public static bool IsShellNamespaceParsingName(string? path) {
		if (string.IsNullOrWhiteSpace(path)) {
			return false;
		}
		string trimmed = path.Trim();
		return trimmed.StartsWith("::", StringComparison.Ordinal)
			|| trimmed.StartsWith("shell:", StringComparison.OrdinalIgnoreCase);
	}

	public static bool TryResolveNativeShellMenuTarget(
		ExplorerLocation location,
		bool isFolderBackground,
		out string shellTarget
	) {
		shellTarget = string.Empty;
		switch (location.Kind) {
			case LocationKind.LocalPath:
				if (!string.IsNullOrWhiteSpace(location.Path)) {
					shellTarget = location.Path;
					return true;
				}
				return false;

			case LocationKind.ThisPc:
				shellTarget = ThisPcShellParsingName;
				return true;

			case LocationKind.RecycleBin:
				shellTarget = RecycleBinShellParsingName;
				return true;

			case LocationKind.QuickAccess:
				// Windows Shell 的快速访问虚拟目录未实现背景 IContextMenu（CreateViewObject 返回 E_NOINTERFACE），仅节点本身支持外壳菜单
				if (!isFolderBackground) {
					shellTarget = QuickAccessShellParsingName;
					return true;
				}
				return false;

			case LocationKind.Custom:
				if (location.IsArchiveLocation
					&& !isFolderBackground
					&& string.IsNullOrEmpty(ExplorerLocation.NormalizeArchiveInnerPath(location.Query))
					&& !string.IsNullOrWhiteSpace(location.Path)) {
					shellTarget = location.Path;
					return true;
				}
				return false;

			default:
				return false;
		}
	}

	public bool ShowPropertiesDialog(nint ownerHwnd, string targetPath) {
		if (string.IsNullOrWhiteSpace(targetPath)) {
			return false;
		}

		try {
			string normalized = ExplorerLocation.NormalizeLocalPath(targetPath);
			if (ShellContextMenuNative.SHObjectProperties(
				ownerHwnd,
				ShellContextMenuNative.ShopFilePath,
				normalized,
				null
			)) {
				return true;
			}

			// 自定义外壳命名空间目录（如 C:\Windows\Fonts）下 SHObjectProperties 会因 fontext.dll 拒绝原始文件名而失败，
			// 回退到带 IFileSystemBindData 的 IContextMenu("properties") / SHMultiFileProperties。
			if (TryInvokePropertiesViaContextMenu(ownerHwnd, [normalized])) {
				return true;
			}

			return TryShowMultiFileProperties([normalized]);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		} finally {
			ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
		}
	}

	public bool ShowPropertiesDialog(nint ownerHwnd, IReadOnlyList<string> targetPaths) {
		if (targetPaths is null || targetPaths.Count == 0) {
			return false;
		}

		List<string> validPaths = new(targetPaths.Count);
		HashSet<string> dedupe = new(StringComparer.OrdinalIgnoreCase);
		foreach (string raw in targetPaths) {
			if (string.IsNullOrWhiteSpace(raw)) {
				continue;
			}
			string norm = ExplorerLocation.NormalizeLocalPath(raw);
			if (norm.Length > 0 && dedupe.Add(norm)) {
				validPaths.Add(norm);
			}
		}

		if (validPaths.Count == 0) {
			return false;
		}
		if (validPaths.Count == 1) {
			return ShowPropertiesDialog(ownerHwnd, validPaths[0]);
		}

		if (AllShareSameParentDirectory(validPaths) && TryInvokePropertiesViaContextMenu(ownerHwnd, validPaths)) {
			ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
			return true;
		}

		try {
			if (TryShowMultiFileProperties(validPaths)) {
				return true;
			}
			return ShowPropertiesDialog(ownerHwnd, validPaths[0]);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return ShowPropertiesDialog(ownerHwnd, validPaths[0]);
		} finally {
			ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
		}
	}

	private static bool TryShowMultiFileProperties(IReadOnlyList<string> normalizedPaths) {
		List<nint> allocatedPidls = new(normalizedPaths.Count + 1);
		nint dataObjPtr = 0;
		try {
			if (!TryCreateMultiItemDataObject(normalizedPaths, allocatedPidls, out dataObjPtr) || dataObjPtr == 0) {
				return false;
			}

			int hr = ShellContextMenuNative.SHMultiFileProperties(dataObjPtr, 0);
			return hr >= 0;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		} finally {
			if (dataObjPtr != 0) {
				_ = Marshal.Release(dataObjPtr);
			}
			foreach (nint pidl in allocatedPidls) {
				if (pidl != 0) {
					Marshal.FreeCoTaskMem(pidl);
				}
			}
		}
	}

	private static bool AllShareSameParentDirectory(IReadOnlyList<string> normalizedPaths) {
		if (normalizedPaths.Count <= 1) {
			return true;
		}
		string? firstParent = Path.GetDirectoryName(normalizedPaths[0]);
		if (string.IsNullOrEmpty(firstParent)) {
			return false;
		}
		for (int i = 1; i < normalizedPaths.Count; i++) {
			if (!string.Equals(Path.GetDirectoryName(normalizedPaths[i]), firstParent, StringComparison.OrdinalIgnoreCase)) {
				return false;
			}
		}
		return true;
	}

	private static bool TryInvokePropertiesViaContextMenu(nint ownerHwnd, IReadOnlyList<string> normalizedPaths) {
		List<nint> allocatedPidls = new(normalizedPaths.Count + 1);
		List<object> comObjects = new(4);
		nint hMenu = 0;
		nint verbAnsi = 0;
		nint verbUni = 0;
		try {
			if (!TryAcquireShellContextMenu(
				ownerHwnd,
				normalizedPaths,
				isFolderBackground: false,
				allocatedPidls,
				comObjects,
				out ShellContextMenuNative.IContextMenu? contextMenu,
				out string workingDirectory
			) || contextMenu is null) {
				return false;
			}

			hMenu = ShellContextMenuNative.CreatePopupMenu();
			if (hMenu == 0) {
				return false;
			}

			int hrQuery = contextMenu.QueryContextMenu(
				hMenu,
				0,
				CmdIdFirst,
				CmdIdLast,
				ShellContextMenuNative.CmfNormal
			);
			if (hrQuery < 0) {
				return false;
			}

			verbAnsi = Marshal.StringToHGlobalAnsi("properties");
			verbUni = Marshal.StringToHGlobalUni("properties");

			ShellContextMenuNative.CmInvokeCommandInfoEx invokeInfo = new() {
				cbSize = (uint)Marshal.SizeOf<ShellContextMenuNative.CmInvokeCommandInfoEx>(),
				fMask = ShellContextMenuNative.CmicMaskUnicode,
				hwnd = ownerHwnd,
				lpVerb = verbAnsi,
				lpVerbW = verbUni,
				lpDirectory = workingDirectory,
				lpDirectoryW = workingDirectory,
				nShow = ShellContextMenuNative.SwShowNormal,
			};

			int hrInvoke = contextMenu.InvokeCommand(in invokeInfo);
			return hrInvoke >= 0;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		} finally {
			if (verbAnsi != 0) {
				Marshal.FreeHGlobal(verbAnsi);
			}
			if (verbUni != 0) {
				Marshal.FreeHGlobal(verbUni);
			}
			if (hMenu != 0) {
				_ = ShellContextMenuNative.DestroyMenu(hMenu);
			}
			for (int i = comObjects.Count - 1; i >= 0; i--) {
				try {
					_ = Marshal.FinalReleaseComObject(comObjects[i]);
				} catch {
				}
			}
			foreach (nint pidl in allocatedPidls) {
				if (pidl != 0) {
					Marshal.FreeCoTaskMem(pidl);
				}
			}
		}
	}

	internal static bool TryProbeMultiItemPropertiesDataObject(IReadOnlyList<string> targetPaths) {
		List<nint> allocatedPidls = [];
		nint dataObjPtr = 0;
		try {
			return TryCreateMultiItemDataObject(targetPaths, allocatedPidls, out dataObjPtr) && dataObjPtr != 0;
		} finally {
			if (dataObjPtr != 0) {
				_ = Marshal.Release(dataObjPtr);
			}
			foreach (nint pidl in allocatedPidls) {
				if (pidl != 0) {
					Marshal.FreeCoTaskMem(pidl);
				}
			}
		}
	}

	private static bool TryCreateMultiItemDataObject(
		IReadOnlyList<string> normalizedPaths,
		List<nint> allocatedPidls,
		out nint dataObjPtr
	) {
		dataObjPtr = 0;
		if (normalizedPaths.Count == 0) {
			return false;
		}

		// 检查是否全部位于同一父目录；同父目录走 (parentPidl + relativeChildPidls)，跨目录（搜索/展开视图）走 (0 + absolutePidls)
		string? commonParent = Path.GetDirectoryName(normalizedPaths[0]);
		bool allSameParent = !string.IsNullOrEmpty(commonParent);
		if (allSameParent) {
			for (int i = 1; i < normalizedPaths.Count; i++) {
				if (!string.Equals(Path.GetDirectoryName(normalizedPaths[i]), commonParent, StringComparison.OrdinalIgnoreCase)) {
					allSameParent = false;
					break;
				}
			}
		}

		List<nint> itemFullPidls = new(normalizedPaths.Count);
		bool usedFsFallback = false;
		foreach (string p in normalizedPaths) {
			if (ShellContextMenuNative.TryParseDisplayNameWithFsFallback(
				p,
				forceFsBindData: usedFsFallback,
				out nint pidl,
				out bool itemUsedFallback
			)) {
				if (itemUsedFallback) {
					usedFsFallback = true;
				}
				allocatedPidls.Add(pidl);
				itemFullPidls.Add(pidl);
			}
		}

		if (itemFullPidls.Count == 0) {
			return false;
		}

		if (allSameParent && !string.IsNullOrEmpty(commonParent)) {
			if (ShellContextMenuNative.TryParseDisplayNameWithFsFallback(
				commonParent,
				forceFsBindData: usedFsFallback,
				out nint parentPidl,
				out _
			)) {
				allocatedPidls.Add(parentPidl);
				List<nint> relChildren = new(itemFullPidls.Count);
				foreach (nint fullPidl in itemFullPidls) {
					nint last = ShellContextMenuNative.ILFindLastID(fullPidl);
					if (last != 0) {
						relChildren.Add(last);
					}
				}
				if (relChildren.Count > 0) {
					nint[] relArray = relChildren.ToArray();
					int hrCreate = ShellContextMenuNative.SHCreateDataObject(
						parentPidl,
						(uint)relArray.Length,
						relArray,
						0,
						in ShellContextMenuNative.IidIDataObject,
						out dataObjPtr
					);
					if (hrCreate >= 0 && dataObjPtr != 0) {
						return true;
					}
				}
			}
		}

		nint[] fullArray = itemFullPidls.ToArray();
		int hrAbs = ShellContextMenuNative.SHCreateDataObject(
			0,
			(uint)fullArray.Length,
			fullArray,
			0,
			in ShellContextMenuNative.IidIDataObject,
			out dataObjPtr
		);
		return hrAbs >= 0 && dataObjPtr != 0;
	}

	public bool ShowOpenWithDialog(nint ownerHwnd, string filePath) {
		if (string.IsNullOrWhiteSpace(filePath)) {
			return false;
		}

		try {
			string normalized = ExplorerLocation.NormalizeLocalPath(filePath);
			ShellContextMenuNative.OpenAsInfo info = new() {
				pcszFile = normalized,
				pcszClass = null,
				oaifInFlags = ShellContextMenuNative.OaifAllowRegistration
					| ShellContextMenuNative.OaifRegisterExt
					| ShellContextMenuNative.OaifExec,
			};
			int hr = ShellContextMenuNative.SHOpenWithDialog(ownerHwnd, in info);
			return hr >= 0;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		} finally {
			ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
		}
	}

	public bool OpenTerminal(string workingDirectory, TerminalKind kind = TerminalKind.AutoPreferred) {
		if (string.IsNullOrWhiteSpace(workingDirectory)) {
			return false;
		}

		string normalizedDir = ExplorerLocation.NormalizeLocalPath(workingDirectory);
		if (!Directory.Exists(Win32FileSystemNative.ToExtendedLengthPath(normalizedDir))) {
			return false;
		}

		string? wtExe = ResolveWindowsTerminalExecutable();
		TerminalKind effectiveKind = kind == TerminalKind.AutoPreferred
			? AppSettingsService.Instance.Model.DefaultTerminal
			: kind;
		if (effectiveKind == TerminalKind.AutoPreferred) {
			effectiveKind = TerminalKind.WindowsTerminal;
		}

		try {
			switch (effectiveKind) {
				case TerminalKind.WindowsTerminal:
					if (wtExe is not null) {
						// 使用 ArgumentList 规避驱动器根目录（如 D:\）末尾反斜杠转义双引号导致的 wt.exe 解析错误
						ProcessStartInfo wtPsi = new(wtExe) {
							WorkingDirectory = normalizedDir,
							UseShellExecute = false,
						};
						wtPsi.ArgumentList.Add("-d");
						wtPsi.ArgumentList.Add(normalizedDir);
						_ = Process.Start(wtPsi);
						return true;
					}
					goto case TerminalKind.PowerShell;

				case TerminalKind.PowerShell: {
					string psExe = ResolvePowerShellExecutable();
					ProcessStartInfo psPsi = new(psExe) {
						Arguments = "-NoExit",
						WorkingDirectory = normalizedDir,
						UseShellExecute = true,
					};
					_ = Process.Start(psPsi);
					return true;
				}

				case TerminalKind.CommandPrompt: {
					ProcessStartInfo cmdPsi = new("cmd.exe") {
						WorkingDirectory = normalizedDir,
						UseShellExecute = true,
					};
					_ = Process.Start(cmdPsi);
					return true;
				}

				case TerminalKind.ElevatedTerminal: {
					string escapedForSingleQuote = normalizedDir.Replace("'", "''", StringComparison.Ordinal);
					if (wtExe is not null) {
						// 提权启动必须走 UseShellExecute=true + Verb="runas"；安全移除盘符根多余反斜杠拼接避免 \"
						string safeQuotedDir = normalizedDir.EndsWith('\\')
							? $"\"{normalizedDir}\\\""
							: $"\"{normalizedDir}\"";
						ProcessStartInfo wtAdminPsi = new(wtExe) {
							Arguments = $"-d {safeQuotedDir}",
							Verb = "runas",
							UseShellExecute = true,
						};
						_ = Process.Start(wtAdminPsi);
						return true;
					}

					string psAdminExe = ResolvePowerShellExecutable();
					ProcessStartInfo psAdminPsi = new(psAdminExe) {
						Arguments = $"-NoExit -Command \"Set-Location -LiteralPath '{escapedForSingleQuote}'\"",
						Verb = "runas",
						UseShellExecute = true,
					};
					_ = Process.Start(psAdminPsi);
					return true;
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		return false;
	}

	internal enum OpenAndSelectPidlResult {
		Succeeded,
		ChildNotInShellNamespace,
		Failed,
	}

	public bool RevealInSystemExplorer(string targetPath, bool selectTarget = true) {
		if (string.IsNullOrWhiteSpace(targetPath)) {
			return false;
		}

		try {
			string normalized = ExplorerLocation.NormalizeLocalPath(targetPath);
			OpenAndSelectPidlResult pidlResult = OpenAndSelectPidlResult.Failed;
			string? parentDir = selectTarget ? Path.GetDirectoryName(normalized) : null;
			if (selectTarget && !string.IsNullOrEmpty(parentDir)) {
				pidlResult = TryOpenFolderAndSelectPidls(parentDir, [normalized]);
				if (pidlResult == OpenAndSelectPidlResult.Succeeded) {
					return true;
				}
			}

			string arguments = BuildExplorerRevealFallbackArguments(normalized, parentDir, selectTarget, pidlResult);
			ProcessStartInfo psi = new("explorer.exe") {
				UseShellExecute = true,
				Arguments = arguments
			};
			_ = Process.Start(psi);
			return true;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		} finally {
			ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
		}
	}

	internal static string BuildExplorerRevealFallbackArguments(
		string normalizedTarget,
		string? parentDir,
		bool selectTarget,
		OpenAndSelectPidlResult pidlResult
	) {
		// 父目录是自定义外壳命名空间扩展（如 C:\Windows\Fonts）时，传 /select,"C:\Windows\Fonts\xxx.fon"
		// 会被 explorer.exe 视为无效目标并误打开「桌面」，应直接打开父目录本身。
		if (selectTarget
			&& pidlResult == OpenAndSelectPidlResult.ChildNotInShellNamespace
			&& !string.IsNullOrEmpty(parentDir)) {
			return $"\"{parentDir}\"";
		}

		return selectTarget
			? $"/select,\"{normalizedTarget}\""
			: $"\"{normalizedTarget}\"";
	}

	public bool RevealPathsInSystemExplorer(IReadOnlyList<string> targetPaths) {
		if (targetPaths is null || targetPaths.Count == 0) {
			return false;
		}

		List<string> valid = new(targetPaths.Count);
		HashSet<string> dedupe = new(StringComparer.OrdinalIgnoreCase);
		foreach (string raw in targetPaths) {
			if (string.IsNullOrWhiteSpace(raw)) {
				continue;
			}
			string resolvedLocal = ExplorerLocation.TryParseArchiveVirtualPath(raw, out string archiveLocal, out _)
				? archiveLocal
				: raw;
			string norm = ExplorerLocation.NormalizeLocalPath(resolvedLocal);
			if (norm.Length > 0 && dedupe.Add(norm)) {
				valid.Add(norm);
			}
		}

		if (valid.Count == 0) {
			return false;
		}
		if (valid.Count == 1) {
			bool isDriveRoot = Path.GetPathRoot(valid[0]) is string root
				&& string.Equals(root.TrimEnd('\\'), valid[0].TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
			return RevealInSystemExplorer(valid[0], selectTarget: !isDriveRoot);
		}

		string? anchorParent = Path.GetDirectoryName(valid[0]);
		if (string.IsNullOrEmpty(anchorParent)) {
			return RevealInSystemExplorer(valid[0], selectTarget: false);
		}

		List<string> sameParentChildren = new(valid.Count);
		foreach (string candidate in valid) {
			if (string.Equals(Path.GetDirectoryName(candidate), anchorParent, StringComparison.OrdinalIgnoreCase)) {
				sameParentChildren.Add(candidate);
			}
		}

		return OpenFolderAndSelectItemsInSystemExplorer(anchorParent, sameParentChildren);
	}

	public bool OpenFolderAndSelectItemsInSystemExplorer(string folderPath, IReadOnlyList<string>? selectedChildPaths) {
		if (string.IsNullOrWhiteSpace(folderPath)) {
			return false;
		}

		string normFolder = ExplorerLocation.NormalizeLocalPath(folderPath);
		if (selectedChildPaths is null || selectedChildPaths.Count == 0) {
			return RevealInSystemExplorer(normFolder, selectTarget: false);
		}

		List<string> matchingChildren = new(selectedChildPaths.Count);
		HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
		foreach (string raw in selectedChildPaths) {
			if (string.IsNullOrWhiteSpace(raw) || ExplorerLocation.TryParseArchiveVirtualPath(raw, out _, out _)) {
				continue;
			}
			string normChild = ExplorerLocation.NormalizeLocalPath(raw);
			if (normChild.Length == 0 || !seen.Add(normChild)) {
				continue;
			}
			string? childParent = Path.GetDirectoryName(normChild);
			if (string.Equals(
				childParent?.TrimEnd('\\'),
				normFolder.TrimEnd('\\'),
				StringComparison.OrdinalIgnoreCase
			)) {
				matchingChildren.Add(normChild);
			}
		}

		if (matchingChildren.Count == 0) {
			return RevealInSystemExplorer(normFolder, selectTarget: false);
		}

		OpenAndSelectPidlResult pidlResult = TryOpenFolderAndSelectPidls(normFolder, matchingChildren);
		if (pidlResult == OpenAndSelectPidlResult.Succeeded) {
			return true;
		}
		if (pidlResult == OpenAndSelectPidlResult.ChildNotInShellNamespace) {
			return RevealInSystemExplorer(normFolder, selectTarget: false);
		}

		return RevealInSystemExplorer(matchingChildren[0], selectTarget: true);
	}

	internal static bool IsChildOutsideParentShellNamespace(string normalizedFolder, IReadOnlyList<string> normalizedChildren) {
		nint folderPidl = 0;
		try {
			int hrFolder = ShellContextMenuNative.SHParseDisplayName(normalizedFolder, 0, out folderPidl, 0, out _);
			if (hrFolder < 0 || folderPidl == 0) {
				return false;
			}

			bool anyExistingChild = false;
			foreach (string childPath in normalizedChildren) {
				int hrChild = ShellContextMenuNative.SHParseDisplayName(childPath, 0, out nint fullChildPidl, 0, out _);
				if (hrChild >= 0 && fullChildPidl != 0) {
					Marshal.FreeCoTaskMem(fullChildPidl);
					return false;
				}
				if (!anyExistingChild && (File.Exists(childPath) || Directory.Exists(childPath))) {
					anyExistingChild = true;
				}
			}

			return anyExistingChild;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		} finally {
			if (folderPidl != 0) {
				Marshal.FreeCoTaskMem(folderPidl);
			}
		}
	}

	private static OpenAndSelectPidlResult TryOpenFolderAndSelectPidls(string normalizedFolder, IReadOnlyList<string> normalizedChildren) {
		nint folderPidl = 0;
		List<nint> allocatedChildPidls = new(normalizedChildren.Count);
		try {
			int hrFolder = ShellContextMenuNative.SHParseDisplayName(normalizedFolder, 0, out folderPidl, 0, out _);
			if (hrFolder < 0 || folderPidl == 0) {
				return OpenAndSelectPidlResult.Failed;
			}

			List<nint> relativeChildPidls = new(normalizedChildren.Count);
			bool anyExistingChild = false;
			foreach (string childPath in normalizedChildren) {
				int hrChild = ShellContextMenuNative.SHParseDisplayName(childPath, 0, out nint fullChildPidl, 0, out _);
				if (hrChild >= 0 && fullChildPidl != 0) {
					allocatedChildPidls.Add(fullChildPidl);
					nint lastId = ShellContextMenuNative.ILFindLastID(fullChildPidl);
					if (lastId != 0) {
						relativeChildPidls.Add(lastId);
					}
				} else if (!anyExistingChild && (File.Exists(childPath) || Directory.Exists(childPath))) {
					anyExistingChild = true;
				}
			}

			if (relativeChildPidls.Count == 0) {
				return anyExistingChild
					? OpenAndSelectPidlResult.ChildNotInShellNamespace
					: OpenAndSelectPidlResult.Failed;
			}

			int hrOpen = ShellContextMenuNative.SHOpenFolderAndSelectItems(
				folderPidl,
				(uint)relativeChildPidls.Count,
				relativeChildPidls.ToArray(),
				0
			);
			return hrOpen >= 0 ? OpenAndSelectPidlResult.Succeeded : OpenAndSelectPidlResult.Failed;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return OpenAndSelectPidlResult.Failed;
		} finally {
			foreach (nint p in allocatedChildPidls) {
				if (p != 0) {
					Marshal.FreeCoTaskMem(p);
				}
			}
			if (folderPidl != 0) {
				Marshal.FreeCoTaskMem(folderPidl);
			}
			ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
		}
	}

	public bool OpenShellLocationInSystemExplorer(string shellTarget) {
		if (string.IsNullOrWhiteSpace(shellTarget)) {
			return false;
		}

		try {
			ProcessStartInfo psi = new("explorer.exe") {
				UseShellExecute = true,
				Arguments = shellTarget,
			};
			_ = Process.Start(psi);
			return true;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		}
	}

	public bool ShowNativeContextMenu(
		nint ownerHwnd,
		IReadOnlyList<string> targetPaths,
		Point screenPixelPoint,
		bool isFolderBackground = false,
		bool includeExtendedVerbs = false
	) {
		if (ownerHwnd == 0 || targetPaths is null || targetPaths.Count == 0) {
			return false;
		}

		List<nint> allocatedPidls = [];
		List<object> comObjects = [];
		nint hMenu = 0;
		HwndSource? hwndSource = null;
		HwndSourceHook? hook = null;

		try {
			ThemeManager.SyncNativeAppAndMenuTheme(ownerHwnd, forceFlush: true);

			if (!TryAcquireShellContextMenu(ownerHwnd, targetPaths, isFolderBackground, allocatedPidls, comObjects, out ShellContextMenuNative.IContextMenu? contextMenu, out string workingDirectory)
				|| contextMenu is null) {
				return false;
			}

			ShellContextMenuNative.IContextMenu2? menu2 = contextMenu as ShellContextMenuNative.IContextMenu2;
			ShellContextMenuNative.IContextMenu3? menu3 = contextMenu as ShellContextMenuNative.IContextMenu3;

			hMenu = ShellContextMenuNative.CreatePopupMenu();
			if (hMenu == 0) {
				return false;
			}

			uint queryFlags = ShellContextMenuNative.CmfNormal | ShellContextMenuNative.CmfExplore;
			if (includeExtendedVerbs || (Keyboard.Modifiers & ModifierKeys.Shift) != 0) {
				queryFlags |= ShellContextMenuNative.CmfExtendedVerbs;
			}

			int hrQuery = contextMenu.QueryContextMenu(hMenu, 0, CmdIdFirst, CmdIdLast, queryFlags);
			if (hrQuery < 0) {
				return false;
			}

			hwndSource = HwndSource.FromHwnd(ownerHwnd);
			if (hwndSource is not null && (menu2 is not null || menu3 is not null)) {
				hook = (nint _, int msg, nint wParam, nint lParam, ref bool handled) => {
					if (msg is ShellContextMenuNative.WmInitMenuPopup
						or ShellContextMenuNative.WmDrawItem
						or ShellContextMenuNative.WmMeasureItem
						or ShellContextMenuNative.WmMenuChar) {
						if (menu3 is not null) {
							int hr3 = menu3.HandleMenuMsg2((uint)msg, wParam, lParam, out nint lResult);
							if (hr3 >= 0) {
								if (msg == ShellContextMenuNative.WmMenuChar) {
									handled = true;
									return lResult;
								}
								if (msg is ShellContextMenuNative.WmDrawItem or ShellContextMenuNative.WmMeasureItem) {
									handled = true;
									return 1;
								}
								return 0;
							}
						}

						if (menu2 is not null && msg != ShellContextMenuNative.WmMenuChar) {
							int hr2 = menu2.HandleMenuMsg((uint)msg, wParam, lParam);
							if (hr2 >= 0 && msg is ShellContextMenuNative.WmDrawItem or ShellContextMenuNative.WmMeasureItem) {
								handled = true;
								return 1;
							}
						}
					}
					return 0;
				};
				hwndSource.AddHook(hook);
			}

			int px = (int)Math.Round(screenPixelPoint.X);
			int py = (int)Math.Round(screenPixelPoint.Y);

			uint selectedCmd = ShellContextMenuNative.TrackPopupMenuEx(
				hMenu,
				ShellContextMenuNative.TpmReturnCmd | ShellContextMenuNative.TpmRightButton,
				px,
				py,
				ownerHwnd,
				0
			);

			if (hook is not null && hwndSource is not null) {
				hwndSource.RemoveHook(hook);
				hook = null;
			}

			if (selectedCmd is < CmdIdFirst or > CmdIdLast) {
				return true;
			}

			uint invokeMask = ShellContextMenuNative.CmicMaskUnicode | ShellContextMenuNative.CmicMaskPtInvoke;
			ModifierKeys mods = Keyboard.Modifiers;
			if ((mods & ModifierKeys.Shift) != 0) {
				invokeMask |= ShellContextMenuNative.CmicMaskShiftDown;
			}
			if ((mods & ModifierKeys.Control) != 0) {
				invokeMask |= ShellContextMenuNative.CmicMaskControlDown;
			}

			nint verbIdPtr = (nint)(selectedCmd - CmdIdFirst);
			ShellContextMenuNative.CmInvokeCommandInfoEx invokeInfo = new() {
				cbSize = (uint)Marshal.SizeOf<ShellContextMenuNative.CmInvokeCommandInfoEx>(),
				fMask = invokeMask,
				hwnd = ownerHwnd,
				lpVerb = verbIdPtr,
				lpVerbW = verbIdPtr,
				lpDirectory = workingDirectory,
				lpDirectoryW = workingDirectory,
				nShow = ShellContextMenuNative.SwShowNormal,
				ptInvoke = new ShellContextMenuNative.Win32Point(px, py),
			};

			_ = contextMenu.InvokeCommand(in invokeInfo);
			return true;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		} finally {
			if (hook is not null && hwndSource is not null) {
				try {
					hwndSource.RemoveHook(hook);
				} catch (Exception ex) {
					Debug.WriteLine(ex);
				}
			}
			if (hMenu != 0) {
				_ = ShellContextMenuNative.DestroyMenu(hMenu);
			}
			for (int i = comObjects.Count - 1; i >= 0; i--) {
				ShellFileOperationNative.SafeReleaseCom(comObjects[i]);
			}
			foreach (nint pidl in allocatedPidls) {
				if (pidl != 0) {
					Marshal.FreeCoTaskMem(pidl);
				}
			}
			ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
		}
	}

	public bool TryProbeNativeContextMenuCount(
		IReadOnlyList<string> targetPaths,
		bool isFolderBackground,
		out int menuItemCount
	) {
		menuItemCount = 0;
		if (targetPaths is null || targetPaths.Count == 0) {
			return false;
		}

		List<nint> allocatedPidls = [];
		List<object> comObjects = [];
		nint hMenu = 0;

		try {
			if (!TryAcquireShellContextMenu(0, targetPaths, isFolderBackground, allocatedPidls, comObjects, out ShellContextMenuNative.IContextMenu? contextMenu, out _)
				|| contextMenu is null) {
				return false;
			}

			hMenu = ShellContextMenuNative.CreatePopupMenu();
			if (hMenu == 0) {
				return false;
			}

			int hr = contextMenu.QueryContextMenu(
				hMenu,
				0,
				CmdIdFirst,
				CmdIdLast,
				ShellContextMenuNative.CmfNormal | ShellContextMenuNative.CmfExplore
			);
			if (hr < 0) {
				return false;
			}

			menuItemCount = ShellContextMenuNative.GetMenuItemCount(hMenu);
			return menuItemCount > 0;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		} finally {
			if (hMenu != 0) {
				_ = ShellContextMenuNative.DestroyMenu(hMenu);
			}
			for (int i = comObjects.Count - 1; i >= 0; i--) {
				ShellFileOperationNative.SafeReleaseCom(comObjects[i]);
			}
			foreach (nint pidl in allocatedPidls) {
				if (pidl != 0) {
					Marshal.FreeCoTaskMem(pidl);
				}
			}
		}
	}

	private static bool TryAcquireShellContextMenu(
		nint ownerHwnd,
		IReadOnlyList<string> targetPaths,
		bool isFolderBackground,
		List<nint> allocatedPidls,
		List<object> comObjects,
		out ShellContextMenuNative.IContextMenu? contextMenu,
		out string workingDirectory
	) {
		contextMenu = null;
		workingDirectory = string.Empty;

		if (isFolderBackground) {
			bool isVirtualShell = IsShellNamespaceParsingName(targetPaths[0]);
			string folderPath = isVirtualShell
				? targetPaths[0].Trim()
				: ExplorerLocation.NormalizeLocalPath(targetPaths[0]);
			workingDirectory = isVirtualShell ? string.Empty : folderPath;

			int hrParse = ShellContextMenuNative.SHParseDisplayName(folderPath, 0, out nint folderPidl, 0, out _);
			if (hrParse < 0 || folderPidl == 0) {
				return false;
			}
			allocatedPidls.Add(folderPidl);

			int hrDesktop = ShellContextMenuNative.SHGetDesktopFolder(out ShellContextMenuNative.IShellFolder? desktop);
			if (hrDesktop < 0 || desktop is null) {
				return false;
			}
			comObjects.Add(desktop);

			int hrBind = desktop.BindToObject(folderPidl, 0, in ShellContextMenuNative.IidIShellFolder, out ShellContextMenuNative.IShellFolder? targetFolder);
			if (hrBind < 0 || targetFolder is null) {
				return false;
			}
			comObjects.Add(targetFolder);

			int hrView = targetFolder.CreateViewObject(ownerHwnd, in ShellContextMenuNative.IidIContextMenu, out contextMenu);
			if (hrView >= 0 && contextMenu is not null) {
				comObjects.Add(contextMenu);
				return true;
			}
			return false;
		}

		bool firstIsVirtualShell = IsShellNamespaceParsingName(targetPaths[0]);
		string firstNorm = firstIsVirtualShell
			? targetPaths[0].Trim()
			: ExplorerLocation.NormalizeLocalPath(targetPaths[0]);
		// 对条目本身弹出外壳菜单时，工作目录应取其所属父目录（而非被选中的目标文件夹自身），避免外壳扩展调用 SetCurrentDirectoryW 锁死该文件夹
		workingDirectory = firstIsVirtualShell ? string.Empty : (Path.GetDirectoryName(firstNorm) ?? firstNorm);

		nint firstPidl;
		bool usedFsFallback = false;
		if (firstIsVirtualShell) {
			int hrFirst = ShellContextMenuNative.SHParseDisplayName(firstNorm, 0, out firstPidl, 0, out _);
			if (hrFirst < 0 || firstPidl == 0) {
				return false;
			}
		} else if (!ShellContextMenuNative.TryParseDisplayNameWithFsFallback(
			firstNorm,
			forceFsBindData: false,
			out firstPidl,
			out usedFsFallback
		)) {
			return false;
		}
		allocatedPidls.Add(firstPidl);

		int hrParent = ShellContextMenuNative.SHBindToParent(
			firstPidl,
			in ShellContextMenuNative.IidIShellFolder,
			out ShellContextMenuNative.IShellFolder? parentFolder,
			out nint firstChildPidl
		);
		if (hrParent < 0 || parentFolder is null || firstChildPidl == 0) {
			return false;
		}
		comObjects.Add(parentFolder);

		string? firstParentDir = firstIsVirtualShell ? null : Path.GetDirectoryName(firstNorm);
		List<nint> childPidls = [firstChildPidl];

		for (int i = 1; i < targetPaths.Count; i++) {
			if (firstIsVirtualShell || IsShellNamespaceParsingName(targetPaths[i])) {
				continue;
			}
			string norm = ExplorerLocation.NormalizeLocalPath(targetPaths[i]);
			// IShellFolder.GetUIObjectOf 要求所有子项位于同一个父文件夹下
			if (!string.Equals(Path.GetDirectoryName(norm), firstParentDir, StringComparison.OrdinalIgnoreCase)) {
				continue;
			}
			if (ShellContextMenuNative.TryParseDisplayNameWithFsFallback(
				norm,
				forceFsBindData: usedFsFallback,
				out nint itemPidl,
				out _
			)) {
				allocatedPidls.Add(itemPidl);
				nint relChild = ShellContextMenuNative.ILFindLastID(itemPidl);
				if (relChild != 0) {
					childPidls.Add(relChild);
				}
			}
		}

		nint[] childArray = childPidls.ToArray();
		int hrUiObj = parentFolder.GetUIObjectOf(
			ownerHwnd,
			(uint)childArray.Length,
			childArray,
			in ShellContextMenuNative.IidIContextMenu,
			0,
			out contextMenu
		);

		if (hrUiObj >= 0 && contextMenu is not null) {
			comObjects.Add(contextMenu);
			return true;
		}

		return false;
	}

	private static string? ResolveWindowsTerminalExecutable() {
		string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
		if (!string.IsNullOrEmpty(localAppData)) {
			string candidate = Path.Combine(localAppData, "Microsoft", "WindowsApps", "wt.exe");
			if (File.Exists(candidate)) {
				return candidate;
			}
		}
		return FindExecutableInPath("wt.exe");
	}

	private static string ResolvePowerShellExecutable() => FindExecutableInPath("pwsh.exe") ?? "powershell.exe";

	private static string? FindExecutableInPath(string exeName) {
		string? pathEnv = Environment.GetEnvironmentVariable("PATH");
		if (string.IsNullOrEmpty(pathEnv)) {
			return null;
		}

		string[] dirs = pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		foreach (string dir in dirs) {
			try {
				string candidate = Path.Combine(dir, exeName);
				if (File.Exists(candidate)) {
					return candidate;
				}
			} catch {
			}
		}

		return null;
	}

	private const string DefaultHkcuClassesSubKey = @"Software\Classes";
	private const string ShellVerbKeyName = "SimpleFileExplorer";
	private static string ContextMenuVerbTitle => AppStrings.ShellIntegration_OpenWithVerb;

	private static readonly string[] ContextMenuTargetSubPaths = [
		@"Directory\shell\" + ShellVerbKeyName,
		@"Directory\Background\shell\" + ShellVerbKeyName,
		@"Drive\shell\" + ShellVerbKeyName,
	];

	public bool IsFolderContextMenuRegistered(string? classesRootSubKeyOverride = null) {
		string baseSubKey = string.IsNullOrWhiteSpace(classesRootSubKeyOverride)
			? DefaultHkcuClassesSubKey
			: classesRootSubKeyOverride.Trim('\\');

		try {
			string commandKeyPath = $@"{baseSubKey}\{ContextMenuTargetSubPaths[0]}\command";
			using RegistryKey? cmdKey = Registry.CurrentUser.OpenSubKey(commandKeyPath, writable: false);
			string? val = cmdKey?.GetValue(null) as string;
			return !string.IsNullOrWhiteSpace(val);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		}
	}

	public bool RegisterFolderContextMenu(
		out string? errorMessage,
		string? executablePathOverride = null,
		string? classesRootSubKeyOverride = null
	) {
		errorMessage = null;
		string? exePath = string.IsNullOrWhiteSpace(executablePathOverride)
			? Environment.ProcessPath
			: executablePathOverride;

		if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) {
			errorMessage = AppStrings.ShellIntegration_ExeNotFound;
			return false;
		}

		string baseSubKey = string.IsNullOrWhiteSpace(classesRootSubKeyOverride)
			? DefaultHkcuClassesSubKey
			: classesRootSubKeyOverride.Trim('\\');

		string iconValue = $"\"{exePath}\",0";
		string commandValue = $"\"{exePath}\" \"%V\"";

		try {
			foreach (string relVerbPath in ContextMenuTargetSubPaths) {
				string fullVerbPath = $@"{baseSubKey}\{relVerbPath}";
				using RegistryKey verbKey = Registry.CurrentUser.CreateSubKey(fullVerbPath, writable: true);
				verbKey.SetValue(null, ContextMenuVerbTitle, RegistryValueKind.String);
				verbKey.SetValue("Icon", iconValue, RegistryValueKind.String);

				using RegistryKey cmdKey = verbKey.CreateSubKey("command", writable: true);
				cmdKey.SetValue(null, commandValue, RegistryValueKind.String);
			}

			if (string.IsNullOrWhiteSpace(classesRootSubKeyOverride)) {
				NotifyShellAssociationChangedQuietly();
			}
			return true;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			errorMessage = LocalizationManager.Format(nameof(AppStrings.ShellIntegration_RegisterFailedFormat), "Failed to register system folder context menu: {0}", ex.Message);
			return false;
		}
	}

	public bool UnregisterFolderContextMenu(
		out string? errorMessage,
		string? classesRootSubKeyOverride = null
	) {
		errorMessage = null;
		string baseSubKey = string.IsNullOrWhiteSpace(classesRootSubKeyOverride)
			? DefaultHkcuClassesSubKey
			: classesRootSubKeyOverride.Trim('\\');

		try {
			foreach (string relVerbPath in ContextMenuTargetSubPaths) {
				string fullVerbPath = $@"{baseSubKey}\{relVerbPath}";
				Registry.CurrentUser.DeleteSubKeyTree(fullVerbPath, throwOnMissingSubKey: false);
			}

			if (string.IsNullOrWhiteSpace(classesRootSubKeyOverride)) {
				NotifyShellAssociationChangedQuietly();
			}
			return true;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			errorMessage = LocalizationManager.Format(nameof(AppStrings.ShellIntegration_UnregisterFailedFormat), "Failed to remove system folder context menu: {0}", ex.Message);
			return false;
		}
	}

	private static void NotifyShellAssociationChangedQuietly() {
		try {
			const int ShcneAssocChanged = 0x08000000;
			const uint ShcnfIdList = 0x0000;
			ShellFileOperationNative.SHChangeNotify(ShcneAssocChanged, ShcnfIdList, null, null);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}
}
