using System;
using System.Collections.Generic;

namespace SimpleFileExplorer.Framework.Configs;

/// <summary>
/// 文件/文件夹右键菜单可配置项的显示位置。
/// </summary>
public enum ContextMenuItemPlacement {
	/// <summary>直接显示在一级右键菜单。</summary>
	TopLevel = 0,

	/// <summary>收纳至「更多操作」二级子菜单。</summary>
	MoreSubmenu = 1,

	/// <summary>从右键菜单中隐藏。</summary>
	Hidden = 2,
}

public sealed record ContextMenuItemDescriptor(
	string Key,
	string GroupTitle,
	string DisplayTitle,
	ContextMenuItemPlacement DefaultPlacement
);

public static class ContextMenuItemKeys {
	public const string QuickLook = "quick_look";
	public const string OpenSearchTab = "open_search_tab";
	public const string OpenInNewWindow = "open_in_new_window";
	public const string OpenArchiveExternally = "open_archive_externally";
	public const string CopyTo = "copy_to";
	public const string MoveTo = "move_to";
	public const string CompressToZip = "compress_to_zip";
	public const string OpenTerminal = "open_terminal";
	public const string CopyPath = "copy_path";
	public const string PinToQuickAccess = "pin_to_quick_access";
	public const string AnalysisAndDiagnostics = "analysis_and_diagnostics";
	public const string GitActions = "git_actions";
	public const string PluginCommands = "plugin_commands";
	public const string LocateInTree = "locate_in_tree";
	public const string RevealInExplorer = "reveal_in_explorer";
	public const string BlankSelection = "blank_selection";
	public const string BlankFolderViewRules = "blank_folder_view_rules";
	public const string BlankToggleHidden = "blank_toggle_hidden";

	public static IReadOnlyList<ContextMenuItemDescriptor> AllDescriptors { get; } = [
		// 打开与导航
		new(QuickLook, "打开与导航", "快速预览", ContextMenuItemPlacement.MoreSubmenu),
		new(OpenSearchTab, "打开与导航", "在此新建搜索标签页", ContextMenuItemPlacement.MoreSubmenu),
		new(OpenInNewWindow, "打开与导航", "在新窗口中打开", ContextMenuItemPlacement.MoreSubmenu),
		new(OpenArchiveExternally, "打开与导航", "外部程序打开（压缩包）", ContextMenuItemPlacement.MoreSubmenu),

		// 整理与打包
		new(CopyTo, "整理与打包", "复制到", ContextMenuItemPlacement.MoreSubmenu),
		new(MoveTo, "整理与打包", "移动到", ContextMenuItemPlacement.MoreSubmenu),
		new(CompressToZip, "整理与打包", "压缩为 .zip...", ContextMenuItemPlacement.MoreSubmenu),

		// 快捷与工具
		new(OpenTerminal, "快捷与工具", "打开终端", ContextMenuItemPlacement.TopLevel),
		new(CopyPath, "快捷与工具", "复制路径", ContextMenuItemPlacement.TopLevel),
		new(PinToQuickAccess, "快捷与工具", "固定到快速访问", ContextMenuItemPlacement.MoreSubmenu),
		new(AnalysisAndDiagnostics, "快捷与工具", "分析与诊断", ContextMenuItemPlacement.MoreSubmenu),
		new(GitActions, "快捷与工具", "Git 工作台与文件历史", ContextMenuItemPlacement.MoreSubmenu),
		new(PluginCommands, "快捷与工具", "插件扩展命令", ContextMenuItemPlacement.MoreSubmenu),

		// 定位
		new(LocateInTree, "定位", "在目录树中定位", ContextMenuItemPlacement.MoreSubmenu),
		new(RevealInExplorer, "定位", "在资源管理器中打开", ContextMenuItemPlacement.TopLevel),

		// 目录空白处
		new(BlankSelection, "目录空白处", "选择", ContextMenuItemPlacement.MoreSubmenu),
		new(BlankFolderViewRules, "目录空白处", "文件夹视图规则", ContextMenuItemPlacement.MoreSubmenu),
		new(BlankToggleHidden, "目录空白处", "显示隐藏项目", ContextMenuItemPlacement.MoreSubmenu),
	];

	private static readonly Dictionary<string, ContextMenuItemDescriptor> DescriptorMap = BuildDescriptorMap();

	private static Dictionary<string, ContextMenuItemDescriptor> BuildDescriptorMap() {
		Dictionary<string, ContextMenuItemDescriptor> map = new(AllDescriptors.Count, StringComparer.Ordinal);
		for (int i = 0; i < AllDescriptors.Count; i++) {
			ContextMenuItemDescriptor d = AllDescriptors[i];
			map[d.Key] = d;
		}
		return map;
	}

	public static ContextMenuItemPlacement GetDefaultPlacement(string key) =>
		DescriptorMap.TryGetValue(key, out ContextMenuItemDescriptor? descriptor)
			? descriptor.DefaultPlacement
			: ContextMenuItemPlacement.MoreSubmenu;

	public static ContextMenuItemPlacement ResolvePlacement(
		IReadOnlyDictionary<string, ContextMenuItemPlacement>? overrides,
		string key
	) {
		if (overrides is not null
			&& overrides.TryGetValue(key, out ContextMenuItemPlacement configured)
			&& Enum.IsDefined(configured)) {
			return configured;
		}
		return GetDefaultPlacement(key);
	}

	/// <summary>
	/// 仅保留与默认精简配置（BC 方案）不同的覆盖项，保持持久化 JSON 简洁。
	/// </summary>
	public static Dictionary<string, ContextMenuItemPlacement> NormalizeOverrides(
		IReadOnlyDictionary<string, ContextMenuItemPlacement>? source
	) {
		Dictionary<string, ContextMenuItemPlacement> result = new(StringComparer.Ordinal);
		if (source is null || source.Count == 0) {
			return result;
		}
		foreach (KeyValuePair<string, ContextMenuItemPlacement> kv in source) {
			if (!DescriptorMap.TryGetValue(kv.Key, out ContextMenuItemDescriptor? descriptor)) {
				continue;
			}
			if (!Enum.IsDefined(kv.Value)) {
				continue;
			}
			if (kv.Value != descriptor.DefaultPlacement) {
				result[kv.Key] = kv.Value;
			}
		}
		return result;
	}
}
