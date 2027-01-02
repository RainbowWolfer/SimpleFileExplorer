using SimpleFileExplorer.Strings;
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
	Func<string> GroupTitleResolver,
	Func<string> DisplayTitleResolver,
	ContextMenuItemPlacement DefaultPlacement
) {
	public string GroupTitle => GroupTitleResolver();

	public string DisplayTitle => DisplayTitleResolver();
}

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
		new(QuickLook, static () => AppStrings.ContextMenu_Group_OpenAndNav, static () => AppStrings.ContextMenu_Item_QuickLook, ContextMenuItemPlacement.MoreSubmenu),
		new(OpenSearchTab, static () => AppStrings.ContextMenu_Group_OpenAndNav, static () => AppStrings.ContextMenu_Item_OpenSearchTab, ContextMenuItemPlacement.MoreSubmenu),
		new(OpenInNewWindow, static () => AppStrings.ContextMenu_Group_OpenAndNav, static () => AppStrings.ContextMenu_Item_OpenInNewWindow, ContextMenuItemPlacement.MoreSubmenu),
		new(OpenArchiveExternally, static () => AppStrings.ContextMenu_Group_OpenAndNav, static () => AppStrings.ContextMenu_Item_OpenArchiveExternally, ContextMenuItemPlacement.MoreSubmenu),

		// 整理与打包
		new(CopyTo, static () => AppStrings.ContextMenu_Group_OrganizeAndPack, static () => AppStrings.ContextMenu_Item_CopyTo, ContextMenuItemPlacement.MoreSubmenu),
		new(MoveTo, static () => AppStrings.ContextMenu_Group_OrganizeAndPack, static () => AppStrings.ContextMenu_Item_MoveTo, ContextMenuItemPlacement.MoreSubmenu),
		new(CompressToZip, static () => AppStrings.ContextMenu_Group_OrganizeAndPack, static () => AppStrings.ContextMenu_Item_CompressToZip, ContextMenuItemPlacement.MoreSubmenu),

		// 快捷与工具
		new(OpenTerminal, static () => AppStrings.ContextMenu_Group_ShortcutsAndTools, static () => AppStrings.ContextMenu_Item_OpenTerminal, ContextMenuItemPlacement.TopLevel),
		new(CopyPath, static () => AppStrings.ContextMenu_Group_ShortcutsAndTools, static () => AppStrings.ContextMenu_Item_CopyPath, ContextMenuItemPlacement.TopLevel),
		new(PinToQuickAccess, static () => AppStrings.ContextMenu_Group_ShortcutsAndTools, static () => AppStrings.ContextMenu_Item_PinToQuickAccess, ContextMenuItemPlacement.MoreSubmenu),
		new(AnalysisAndDiagnostics, static () => AppStrings.ContextMenu_Group_ShortcutsAndTools, static () => AppStrings.ContextMenu_Item_AnalysisAndDiagnostics, ContextMenuItemPlacement.MoreSubmenu),
		new(GitActions, static () => AppStrings.ContextMenu_Group_ShortcutsAndTools, static () => AppStrings.ContextMenu_Item_GitActions, ContextMenuItemPlacement.MoreSubmenu),
		new(PluginCommands, static () => AppStrings.ContextMenu_Group_ShortcutsAndTools, static () => AppStrings.ContextMenu_Item_PluginCommands, ContextMenuItemPlacement.MoreSubmenu),

		// 定位
		new(LocateInTree, static () => AppStrings.ContextMenu_Group_Locate, static () => AppStrings.ContextMenu_Item_LocateInTree, ContextMenuItemPlacement.MoreSubmenu),
		new(RevealInExplorer, static () => AppStrings.ContextMenu_Group_Locate, static () => AppStrings.ContextMenu_Item_RevealInExplorer, ContextMenuItemPlacement.TopLevel),

		// 目录空白处
		new(BlankSelection, static () => AppStrings.ContextMenu_Group_BlankArea, static () => AppStrings.ContextMenu_Item_BlankSelection, ContextMenuItemPlacement.MoreSubmenu),
		new(BlankFolderViewRules, static () => AppStrings.ContextMenu_Group_BlankArea, static () => AppStrings.ContextMenu_Item_BlankFolderViewRules, ContextMenuItemPlacement.MoreSubmenu),
		new(BlankToggleHidden, static () => AppStrings.ContextMenu_Group_BlankArea, static () => AppStrings.ContextMenu_Item_BlankToggleHidden, ContextMenuItemPlacement.MoreSubmenu),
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
