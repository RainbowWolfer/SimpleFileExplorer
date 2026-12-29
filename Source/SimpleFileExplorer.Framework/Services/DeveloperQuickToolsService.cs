using SimpleFileExplorer.Framework.FileSystem;
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace SimpleFileExplorer.Framework.Services;

public sealed class CustomQuickToolModel {
	public string Name { get; set; } = string.Empty;

	public string ExecutablePath { get; set; } = string.Empty;

	/// <summary>支持占位符：<c>{dir}</c> 当前目录、<c>{file}</c> 当前选中文件（无则回退至目录）、<c>{sln}</c> 最近解决方案路径。</summary>
	public string ArgumentsTemplate { get; set; } = "\"{dir}\"";

	public CustomQuickToolModel Clone() {
		return new CustomQuickToolModel {
			Name = Name,
			ExecutablePath = ExecutablePath,
			ArgumentsTemplate = ArgumentsTemplate,
		};
	}
}

public sealed class WorkspaceTabEntryModel {
	public string Path { get; set; } = "此电脑";

	public bool IsLocked { get; set; }

	public FileSortColumn SortColumn { get; set; } = FileSortColumn.Name;

	public bool SortAscending { get; set; } = true;

	public ExplorerViewMode ViewMode { get; set; } = ExplorerViewMode.Details;
}

public sealed class TabWorkspaceSnapshotModel {
	public string Name { get; set; } = string.Empty;

	public int ActiveTabIndex { get; set; }

	public List<WorkspaceTabEntryModel> Tabs { get; set; } = [];

	public TabWorkspaceSnapshotModel Clone() {
		List<WorkspaceTabEntryModel> tabsCopy = new(Tabs.Count);
		foreach (WorkspaceTabEntryModel t in Tabs) {
			tabsCopy.Add(new WorkspaceTabEntryModel {
				Path = t.Path,
				IsLocked = t.IsLocked,
				SortColumn = t.SortColumn,
				SortAscending = t.SortAscending,
				ViewMode = t.ViewMode,
			});
		}
		return new TabWorkspaceSnapshotModel {
			Name = Name,
			ActiveTabIndex = ActiveTabIndex,
			Tabs = tabsCopy,
		};
	}
}

public interface IDeveloperQuickToolsService {
	bool IsBuildNoiseEntry(in FileEntry entry);

	string? FindNearestSolutionFile(string? localDirectoryPath);

	bool OpenSolutionInVisualStudio(string solutionFilePath);

	bool OpenDirectoryInVsCode(string localDirectoryPath);

	bool LaunchCustomTool(
		CustomQuickToolModel tool,
		string? currentDirectory,
		string? selectedItemPath,
		string? nearestSolutionPath,
		out string? errorMessage
	);
}

/// <summary>
/// 开发者清爽过滤（一键隐藏构建与包缓存噪音）、Visual Studio <c>.slnx / .sln</c> 嗅探与外部快捷工具启动服务。
/// </summary>
public sealed class DeveloperQuickToolsService : IDeveloperQuickToolsService {
	private static readonly FrozenSet<string> BuildNoiseDirectoryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		"bin", "obj", ".vs", ".git", ".idea", "node_modules", "__pycache__", ".pytest_cache",
		".mypy_cache", "TestResults", "packages", ".next", ".nuxt", ".turbo", ".gradle", "coverage", "target",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private static readonly string[] BuildNoiseFileSuffixList = [
		".csproj.user", ".vbproj.user", ".fsproj.user", ".vcxproj.user", ".suo", ".pyc", ".DS_Store", "Thumbs.db",
	];

	public static DeveloperQuickToolsService Instance { get; } = new();

	private DeveloperQuickToolsService() {
	}

	public static bool IsBuildNoiseDirectoryName(ReadOnlySpan<char> directoryName) {
		if (directoryName.IsEmpty) {
			return false;
		}
		FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> lookup = BuildNoiseDirectoryNames.GetAlternateLookup<ReadOnlySpan<char>>();
		return lookup.Contains(directoryName);
	}

	public static bool IsBuildNoiseFileName(ReadOnlySpan<char> fileName) {
		if (fileName.IsEmpty) {
			return false;
		}
		for (int i = 0; i < BuildNoiseFileSuffixList.Length; i++) {
			if (fileName.EndsWith(BuildNoiseFileSuffixList[i].AsSpan(), StringComparison.OrdinalIgnoreCase)) {
				return true;
			}
		}
		return false;
	}

	public bool IsBuildNoiseEntry(in FileEntry entry) {
		if (entry.Kind == FileEntryKind.Drive || string.IsNullOrEmpty(entry.Name)) {
			return false;
		}

		if (entry.Kind == FileEntryKind.Directory) {
			return BuildNoiseDirectoryNames.Contains(entry.Name);
		}

		return IsBuildNoiseFileName(entry.Name.AsSpan());
	}

	public string? FindNearestSolutionFile(string? localDirectoryPath) {
		if (string.IsNullOrWhiteSpace(localDirectoryPath) || localDirectoryPath.StartsWith(@"\\", StringComparison.Ordinal)) {
			return null;
		}

		string? walk = ExplorerLocation.NormalizeLocalPath(localDirectoryPath);
		for (int depth = 0; depth < 3 && !string.IsNullOrEmpty(walk); depth++) {
			try {
				if (Directory.Exists(walk)) {
					// 优先匹配现代 .slnx，其次 .sln
					string[] slnxFiles = Directory.GetFiles(walk, "*.slnx", SearchOption.TopDirectoryOnly);
					if (slnxFiles.Length > 0) {
						Array.Sort(slnxFiles, StringComparer.OrdinalIgnoreCase);
						return slnxFiles[0];
					}

					string[] slnFiles = Directory.GetFiles(walk, "*.sln", SearchOption.TopDirectoryOnly);
					if (slnFiles.Length > 0) {
						Array.Sort(slnFiles, StringComparer.OrdinalIgnoreCase);
						return slnFiles[0];
					}
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}

			string? parent = Path.GetDirectoryName(walk);
			if (string.IsNullOrEmpty(parent) || string.Equals(parent, walk, StringComparison.OrdinalIgnoreCase)) {
				break;
			}
			walk = parent;
		}

		return null;
	}

	public bool OpenSolutionInVisualStudio(string solutionFilePath) {
		if (string.IsNullOrWhiteSpace(solutionFilePath) || !File.Exists(solutionFilePath)) {
			return false;
		}

		try {
			ProcessStartInfo psi = new(solutionFilePath) {
				UseShellExecute = true,
				WorkingDirectory = Path.GetDirectoryName(solutionFilePath) ?? string.Empty,
			};
			_ = Process.Start(psi);
			return true;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		}
	}

	public bool OpenDirectoryInVsCode(string localDirectoryPath) {
		if (string.IsNullOrWhiteSpace(localDirectoryPath) || !Directory.Exists(localDirectoryPath)) {
			return false;
		}

		string? codeExe = TryResolveVsCodeExecutable();
		try {
			if (!string.IsNullOrEmpty(codeExe)) {
				ProcessStartInfo directPsi = new(codeExe) {
					UseShellExecute = false,
					WorkingDirectory = localDirectoryPath,
				};
				directPsi.ArgumentList.Add(localDirectoryPath);
				_ = Process.Start(directPsi);
				return true;
			}

			// 回退至 PATH 中的 code.cmd（隐藏控制台窗口防止闪黑框）
			ProcessStartInfo cmdPsi = new("cmd.exe") {
				Arguments = $"/c code \"{localDirectoryPath}\"",
				UseShellExecute = false,
				CreateNoWindow = true,
				WorkingDirectory = localDirectoryPath,
			};
			_ = Process.Start(cmdPsi);
			return true;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		}
	}

	private static string? TryResolveVsCodeExecutable() {
		string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
		string userInstall = Path.Combine(localAppData, "Programs", "Microsoft VS Code", "Code.exe");
		if (File.Exists(userInstall)) {
			return userInstall;
		}

		string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
		string systemInstall = Path.Combine(progFiles, "Microsoft VS Code", "Code.exe");
		if (File.Exists(systemInstall)) {
			return systemInstall;
		}

		return null;
	}

	public bool LaunchCustomTool(
		CustomQuickToolModel tool,
		string? currentDirectory,
		string? selectedItemPath,
		string? nearestSolutionPath,
		out string? errorMessage
	) {
		errorMessage = null;
		if (tool is null || string.IsNullOrWhiteSpace(tool.ExecutablePath)) {
			errorMessage = "快捷工具可执行程序路径为空";
			return false;
		}

		string exe = Environment.ExpandEnvironmentVariables(tool.ExecutablePath.Trim().Trim('"'));
		string dirVal = currentDirectory ?? string.Empty;
		string fileVal = !string.IsNullOrEmpty(selectedItemPath) ? selectedItemPath : dirVal;
		string slnVal = !string.IsNullOrEmpty(nearestSolutionPath) ? nearestSolutionPath : dirVal;

		string rawArgs = string.IsNullOrWhiteSpace(tool.ArgumentsTemplate) ? string.Empty : tool.ArgumentsTemplate;
		string expandedArgs = rawArgs
			.Replace("{dir}", dirVal, StringComparison.OrdinalIgnoreCase)
			.Replace("{file}", fileVal, StringComparison.OrdinalIgnoreCase)
			.Replace("{sln}", slnVal, StringComparison.OrdinalIgnoreCase);

		try {
			ProcessStartInfo psi = new(exe) {
				Arguments = expandedArgs,
				UseShellExecute = true,
				WorkingDirectory = !string.IsNullOrEmpty(dirVal) && Directory.Exists(dirVal) ? dirVal : string.Empty,
			};
			_ = Process.Start(psi);
			return true;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			errorMessage = $"无法启动“{tool.Name}”：{ex.Message}";
			return false;
		}
	}
}
