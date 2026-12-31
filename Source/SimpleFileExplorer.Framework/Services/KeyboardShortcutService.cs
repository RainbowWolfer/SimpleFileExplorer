using System;
using System.Collections.Generic;
using System.Windows.Input;

namespace SimpleFileExplorer.Framework.Services;

public enum ShortcutScope : byte {
	/// <summary>在窗口任意位置（含地址栏、搜索框等文本输入框内）均生效。</summary>
	Global = 0,

	/// <summary>仅在非文本输入框焦点下生效，输入文字与编辑重命名时自动让路。</summary>
	WorkspaceOnly = 1,
}

public enum ShortcutSlot : byte {
	Primary = 0,
	Secondary = 1,
}

public sealed class ShortcutBindingModel {
	/// <summary>第一快捷键文本；<c>null</c> 表示跟随默认，<c>""</c> 表示显式清空（未绑定）。</summary>
	public string? Primary { get; set; }

	/// <summary>第二快捷键文本；<c>null</c> 表示跟随默认，<c>""</c> 表示显式清空（未绑定）。</summary>
	public string? Secondary { get; set; }

	public ShortcutBindingModel Clone() => new() {
		Primary = Primary,
		Secondary = Secondary,
	};
}

public sealed record ShortcutActionDefinition(
	string Id,
	string Category,
	string Title,
	string Description,
	ShortcutScope Scope,
	string? DefaultPrimary = null,
	string? DefaultSecondary = null
);

public sealed record ShortcutConflictInfo(
	string ChordText,
	IReadOnlyList<string> ConflictingActionIds,
	IReadOnlyList<string> ConflictingActionTitles
);

public readonly record struct ShortcutChord(ModifierKeys Modifiers, Key Key) {
	public bool IsEmpty => Key == Key.None;

	public static Key NormalizeKey(Key key) => key switch {
		Key.NumPad0 => Key.D0,
		Key.NumPad1 => Key.D1,
		Key.NumPad2 => Key.D2,
		Key.NumPad3 => Key.D3,
		Key.NumPad4 => Key.D4,
		Key.NumPad5 => Key.D5,
		Key.NumPad6 => Key.D6,
		Key.NumPad7 => Key.D7,
		Key.NumPad8 => Key.D8,
		Key.NumPad9 => Key.D9,
		Key.Return => Key.Enter,
		Key.Back => Key.Back,
		Key.Next => Key.PageDown,
		Key.Prior => Key.PageUp,
		Key.Snapshot => Key.PrintScreen,
		_ => key,
	};

	public static ModifierKeys NormalizeModifiers(ModifierKeys mods) => mods & (ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt);

	public static bool IsModifierKey(Key key) => key is Key.LeftCtrl or Key.RightCtrl
			or Key.LeftShift or Key.RightShift
			or Key.LeftAlt or Key.RightAlt
			or Key.LWin or Key.RWin
			or Key.System
			or Key.DeadCharProcessed;

	public static bool IsAllowedUnmodifiedKey(Key key) => key is (>= Key.F1 and <= Key.F12)
			or Key.Space
			or Key.Back
			or Key.Delete
			or Key.Insert
			or Key.Home
			or Key.End
			or Key.PageUp
			or Key.PageDown
			or Key.Tab
			or Key.Pause
			or Key.PrintScreen
			or Key.BrowserBack
			or Key.BrowserForward
			or Key.BrowserRefresh
			or Key.BrowserHome;

	public static bool ValidateForBinding(ModifierKeys rawModifiers, Key rawKey, out ShortcutChord normalizedChord, out string rejectReason) {
		normalizedChord = default;
		rejectReason = string.Empty;

		Key key = rawKey == Key.System ? Key.None : rawKey;
		if (key == Key.None || IsModifierKey(key)) {
			rejectReason = "请再按一个主键以完成组合键录制";
			return false;
		}

		if ((rawModifiers & ModifierKeys.Windows) != 0) {
			rejectReason = "不支持使用 Win 徽标键（系统全局保留）";
			return false;
		}

		key = NormalizeKey(key);
		ModifierKeys mods = NormalizeModifiers(rawModifiers);

		if (key == Key.Escape) {
			rejectReason = "Esc 键保留用于取消录制、停止扫描与清除筛选";
			return false;
		}

		bool hasCtrlOrAlt = (mods & (ModifierKeys.Control | ModifierKeys.Alt)) != 0;
		if (!hasCtrlOrAlt && !IsAllowedUnmodifiedKey(key)) {
			rejectReason = "为避免与列表打字快跳冲突，不允许单独绑定字母/数字/标点键（请搭配 Ctrl 或 Alt）";
			return false;
		}

		normalizedChord = new ShortcutChord(mods, key);
		return true;
	}

	public string ToDisplayString() {
		if (IsEmpty) {
			return string.Empty;
		}

		List<string> parts = new(4);
		if ((Modifiers & ModifierKeys.Control) != 0) {
			parts.Add("Ctrl");
		}
		if ((Modifiers & ModifierKeys.Shift) != 0) {
			parts.Add("Shift");
		}
		if ((Modifiers & ModifierKeys.Alt) != 0) {
			parts.Add("Alt");
		}
		parts.Add(FormatKeyToken(Key));
		return string.Join("+", parts);
	}

	public static bool TryParse(string? raw, out ShortcutChord chord) {
		chord = default;
		if (string.IsNullOrWhiteSpace(raw)) {
			return false;
		}

		string[] tokens = raw.Trim().Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		if (tokens.Length == 0) {
			return false;
		}

		ModifierKeys mods = ModifierKeys.None;
		Key key = Key.None;

		for (int i = 0; i < tokens.Length; i++) {
			string token = tokens[i];
			if (i < tokens.Length - 1) {
				if (string.Equals(token, "Ctrl", StringComparison.OrdinalIgnoreCase)
					|| string.Equals(token, "Control", StringComparison.OrdinalIgnoreCase)) {
					mods |= ModifierKeys.Control;
				} else if (string.Equals(token, "Shift", StringComparison.OrdinalIgnoreCase)) {
					mods |= ModifierKeys.Shift;
				} else if (string.Equals(token, "Alt", StringComparison.OrdinalIgnoreCase)) {
					mods |= ModifierKeys.Alt;
				} else {
					return false;
				}
			} else {
				if (!TryParseKeyToken(token, out key)) {
					return false;
				}
			}
		}

		if (key == Key.None) {
			return false;
		}

		chord = new ShortcutChord(NormalizeModifiers(mods), NormalizeKey(key));
		return true;
	}

	private static string FormatKeyToken(Key key) {
		if (key is >= Key.D0 and <= Key.D9) {
			return ((char)('0' + (key - Key.D0))).ToString();
		}

		return key switch {
			Key.OemComma => ",",
			Key.OemPeriod => ".",
			Key.OemQuestion => "/",
			Key.OemSemicolon => ";",
			Key.OemQuotes => "'",
			Key.OemOpenBrackets => "[",
			Key.OemCloseBrackets => "]",
			Key.OemPipe => "\\",
			Key.OemMinus => "-",
			Key.OemPlus => "=",
			Key.OemTilde => "`",
			Key.Back => "Backspace",
			Key.PageUp => "PageUp",
			Key.PageDown => "PageDown",
			Key.Add => "Num+",
			Key.Subtract => "Num-",
			Key.Multiply => "Num*",
			Key.Divide => "Num/",
			Key.Decimal => "Num.",
			_ => key.ToString(),
		};
	}

	private static bool TryParseKeyToken(string token, out Key key) {
		key = Key.None;
		if (token.Length == 1) {
			char ch = token[0];
			if (ch is >= '0' and <= '9') {
				key = Key.D0 + (ch - '0');
				return true;
			}
			if (ch is >= 'a' and <= 'z') {
				ch = char.ToUpperInvariant(ch);
			}
			if (ch is >= 'A' and <= 'Z') {
				key = Key.A + (ch - 'A');
				return true;
			}
			switch (ch) {
				case ',':
					key = Key.OemComma;
					return true;
				case '.':
					key = Key.OemPeriod;
					return true;
				case '/':
					key = Key.OemQuestion;
					return true;
				case ';':
					key = Key.OemSemicolon;
					return true;
				case '\'':
					key = Key.OemQuotes;
					return true;
				case '[':
					key = Key.OemOpenBrackets;
					return true;
				case ']':
					key = Key.OemCloseBrackets;
					return true;
				case '\\':
					key = Key.OemPipe;
					return true;
				case '-':
					key = Key.OemMinus;
					return true;
				case '=':
					key = Key.OemPlus;
					return true;
				case '`':
					key = Key.OemTilde;
					return true;
			}
		}

		if (string.Equals(token, "Backspace", StringComparison.OrdinalIgnoreCase)
			|| string.Equals(token, "Back", StringComparison.OrdinalIgnoreCase)) {
			key = Key.Back;
			return true;
		}
		if (string.Equals(token, "Del", StringComparison.OrdinalIgnoreCase)) {
			key = Key.Delete;
			return true;
		}
		if (string.Equals(token, "Ins", StringComparison.OrdinalIgnoreCase)) {
			key = Key.Insert;
			return true;
		}
		if (string.Equals(token, "Num+", StringComparison.OrdinalIgnoreCase)) {
			key = Key.Add;
			return true;
		}
		if (string.Equals(token, "Num-", StringComparison.OrdinalIgnoreCase)) {
			key = Key.Subtract;
			return true;
		}
		if (string.Equals(token, "Num*", StringComparison.OrdinalIgnoreCase)) {
			key = Key.Multiply;
			return true;
		}
		if (string.Equals(token, "Num/", StringComparison.OrdinalIgnoreCase)) {
			key = Key.Divide;
			return true;
		}
		if (string.Equals(token, "Num.", StringComparison.OrdinalIgnoreCase)) {
			key = Key.Decimal;
			return true;
		}
		if (string.Equals(token, "OemComma", StringComparison.OrdinalIgnoreCase)) {
			key = Key.OemComma;
			return true;
		}

		return Enum.TryParse(token, ignoreCase: true, out key) && key != Key.None && !IsModifierKey(key);
	}
}

public static class ShortcutActionIds {
	// 1. 导航与地址栏
	public const string NavBack = "nav.back";
	public const string NavForward = "nav.forward";
	public const string NavUp = "nav.up";
	public const string NavFocusAddress = "nav.focus_address";
	public const string NavRefresh = "nav.refresh";
	public const string NavLocateInTree = "nav.locate_in_tree";
	public const string NavRecentLocations = "nav.recent_locations";
	public const string NavQuickJumpPalette = "nav.quick_jump_palette";
	public const string NavGoThisPc = "nav.go_this_pc";
	public const string NavGoQuickAccess = "nav.go_quick_access";
	public const string NavGoRecycleBin = "nav.go_recycle_bin";
	public const string NavGoDesktop = "nav.go_desktop";
	public const string NavGoDownloads = "nav.go_downloads";
	public const string NavGoDocuments = "nav.go_documents";
	public const string NavGoDriveRoot = "nav.go_drive_root";

	// 2. 多标签、工作区与多窗口
	public const string TabNew = "tab.new";
	public const string TabClose = "tab.close";
	public const string TabRestoreClosed = "tab.restore_closed";
	public const string TabDuplicate = "tab.duplicate";
	public const string TabToggleLock = "tab.toggle_lock";
	public const string TabRenameAlias = "tab.rename_alias";
	public const string TabNext = "tab.next";
	public const string TabPrevious = "tab.previous";
	public const string TabSwitchLastActive = "tab.switch_last_active";
	public const string TabFirst = "tab.first";
	public const string TabLast = "tab.last";
	public const string TabMoveLeft = "tab.move_left";
	public const string TabMoveRight = "tab.move_right";
	public const string TabCloseOthers = "tab.close_others";
	public const string TabCloseLeft = "tab.close_left";
	public const string TabCloseRight = "tab.close_right";
	public const string TabCloseAllUnlocked = "tab.close_all_unlocked";
	public const string TabCloseDuplicates = "tab.close_duplicates";
	public const string TabMoveToNewWindow = "tab.move_to_new_window";
	public const string TabSaveWorkspace = "tab.save_workspace";
	public const string TabQuickSwitch = "tab.quick_switch";
	public const string WindowNew = "window.new";
	public const string WindowToggleTopmost = "window.toggle_topmost";
	public const string TabActivate1 = "tab.activate_1";
	public const string TabActivate2 = "tab.activate_2";
	public const string TabActivate3 = "tab.activate_3";
	public const string TabActivate4 = "tab.activate_4";
	public const string TabActivate5 = "tab.activate_5";
	public const string TabActivate6 = "tab.activate_6";
	public const string TabActivate7 = "tab.activate_7";
	public const string TabActivate8 = "tab.activate_8";
	public const string TabActivate9 = "tab.activate_9";

	// 3. 文件与文件夹操作
	public const string FileRename = "file.rename";
	public const string FileBatchRename = "file.batch_rename";
	public const string FileNewFolder = "file.new_folder";
	public const string FileNewTextFile = "file.new_text_file";
	public const string FileDelete = "file.delete";
	public const string FileDeletePermanent = "file.delete_permanent";
	public const string FileCopy = "file.copy";
	public const string FileCut = "file.cut";
	public const string FilePaste = "file.paste";
	public const string FileUndo = "file.undo";
	public const string FileRedo = "file.redo";
	public const string FileSelectAll = "file.select_all";
	public const string FileInvertSelection = "file.invert_selection";
	public const string FileSelectSameExtension = "file.select_same_extension";
	public const string FileSelectByPattern = "file.select_by_pattern";
	public const string FileProperties = "file.properties";
	public const string FileOpenWith = "file.open_with";
	public const string FileRevealInExplorer = "file.reveal_in_explorer";
	public const string FileOpenInNewTab = "file.open_in_new_tab";

	// 4. 路径与剪贴板扩展
	public const string PathCopySelected = "path.copy_selected";
	public const string PathCopyCurrentDir = "path.copy_current_dir";
	public const string PathCopyForwardSlash = "path.copy_forward_slash";
	public const string PathCopyNameOnly = "path.copy_name_only";
	public const string PathCopyStemOnly = "path.copy_stem_only";
	public const string PathCopyParentDir = "path.copy_parent_dir";

	// 5. 视图、排序、分组与展开视图
	public const string ViewDetails = "view.details";
	public const string ViewThumbnails = "view.thumbnails";
	public const string ViewWaterfall = "view.waterfall";
	public const string ViewWaterfallToggleOrientation = "view.waterfall_toggle_orientation";
	public const string ViewCycleMode = "view.cycle_mode";
	public const string ViewBranchToggle = "view.branch_toggle";
	public const string ViewBranchToggleFolders = "view.branch_toggle_folders";
	public const string ViewBranchCycleDepth = "view.branch_cycle_depth";
	public const string ViewBranchToggleArchives = "view.branch_toggle_archives";
	public const string ViewSortName = "view.sort_name";
	public const string ViewSortModified = "view.sort_modified";
	public const string ViewSortSize = "view.sort_size";
	public const string ViewSortType = "view.sort_type";
	public const string ViewGroupNone = "view.group_none";
	public const string ViewGroupModified = "view.group_modified";
	public const string ViewGroupType = "view.group_type";
	public const string ViewGroupSize = "view.group_size";
	public const string ViewGroupParentDir = "view.group_parent_dir";
	public const string ViewGroupsCollapseAll = "view.groups_collapse_all";
	public const string ViewGroupsExpandAll = "view.groups_expand_all";
	public const string ViewZoomIn = "view.zoom_in";
	public const string ViewZoomOut = "view.zoom_out";
	public const string ViewThumbSlot1 = "view.thumb_slot_1";
	public const string ViewThumbSlot2 = "view.thumb_slot_2";
	public const string ViewThumbSlot3 = "view.thumb_slot_3";
	public const string ViewThumbCycleStretch = "view.thumb_cycle_stretch";

	public static string? GetThumbnailSlotActionId(int slot) => slot switch {
		1 => ViewThumbSlot1,
		2 => ViewThumbSlot2,
		3 => ViewThumbSlot3,
		_ => null,
	};
	public const string ViewSaveFolderRule = "view.save_folder_rule";
	public const string ViewRevertFolderRule = "view.revert_folder_rule";
	public const string ViewToggleSidebar = "view.toggle_sidebar";

	// 6. 预览、筛选与搜索
	public const string PreviewToggle = "preview.toggle";
	public const string PreviewToggleDock = "preview.toggle_dock";
	public const string PreviewQuickLook = "preview.quick_look";
	public const string SearchLiveFilter = "search.live_filter";
	public const string SearchRecursive = "search.recursive";
	public const string SearchNewTab = "search.new_tab";
	public const string SearchDetachToNewTab = "search.detach_to_new_tab";
	public const string SearchClear = "search.clear";

	// 7. 工具、外观与诊断
	public const string ToolsCalcFolderSizes = "tools.calc_folder_sizes";
	public const string ToolsCalcHashes = "tools.calc_hashes";
	public const string ToolsCompareSelected = "tools.compare_selected";
	public const string ToolsStorageAnalysis = "tools.storage_analysis";
	public const string ToolsOpenGitWorkbench = "tools.open_git_workbench";
	public const string ToolsToggleCustomHide = "tools.toggle_custom_hide";
	public const string ToolsToggleHidden = "tools.toggle_hidden";
	public const string ToolsOpenTerminal = "tools.open_terminal";
	public const string ToolsToggleQuickAccessPin = "tools.toggle_quick_access_pin";
	public const string ToolsClearTreeRecentLocations = "tools.clear_tree_recent_locations";
	public const string ToolsCycleTheme = "tools.cycle_theme";
	public const string ToolsOpenSettings = "tools.open_settings";
}

public interface IKeyboardShortcutService {
	IReadOnlyList<ShortcutActionDefinition> Definitions { get; }

	ShortcutBindingModel GetEffectiveBinding(string actionId);

	string GetPrimaryDisplayText(string actionId);

	string GetCombinedDisplayText(string actionId);

	bool TryResolveAction(ModifierKeys modifiers, Key key, bool isTextInputFocused, out string actionId);

	void ReloadFromSettings();
}

/// <summary>
/// 全局双槽位（第一 / 第二快捷键）可配置快捷键服务：
/// 统一维护约 80+ 个动作定义、默认绑定、覆盖项持久化、冲突检测与毫秒级按键反查索引。
/// </summary>
public sealed class KeyboardShortcutService : IKeyboardShortcutService {
	public const string CategoryNavigation = "导航与地址栏";
	public const string CategoryTabs = "多标签、工作区与多窗口";
	public const string CategoryFileOps = "文件与文件夹操作";
	public const string CategoryPathClipboard = "路径与剪贴板扩展";
	public const string CategoryViewBranch = "视图、排序、分组与展开视图";
	public const string CategoryPreviewSearch = "预览、筛选与搜索";
	public const string CategoryToolsAppearance = "工具、外观与诊断";

	public static readonly IReadOnlyList<ShortcutActionDefinition> AllDefinitions = [
		// 1. 导航与地址栏
		new(ShortcutActionIds.NavBack, CategoryNavigation, "后退", "返回上一浏览目录并还原焦点与滚动位置", ShortcutScope.WorkspaceOnly, "Alt+Left", "BrowserBack"),
		new(ShortcutActionIds.NavForward, CategoryNavigation, "前进", "前进至下一浏览目录", ShortcutScope.WorkspaceOnly, "Alt+Right", "BrowserForward"),
		new(ShortcutActionIds.NavUp, CategoryNavigation, "返回上级目录", "进入父目录并自动选中刚才退出的子文件夹", ShortcutScope.WorkspaceOnly, "Alt+Up", null),
		new(ShortcutActionIds.NavFocusAddress, CategoryNavigation, "编辑地址栏", "切换地址栏到明文路径编辑态", ShortcutScope.Global, "Ctrl+L", "Alt+D"),
		new(ShortcutActionIds.NavRefresh, CategoryNavigation, "刷新目录", "原位刷新当前目录与左侧目录树", ShortcutScope.Global, "F5", "Ctrl+R"),
		new(ShortcutActionIds.NavLocateInTree, CategoryNavigation, "在目录树中定位", "在左侧目录树真实路径下展开并选中当前列表选中项或当前目录", ShortcutScope.Global, "Alt+L", null),
		new(ShortcutActionIds.NavRecentLocations, CategoryNavigation, "最近访问目录", "打开最近访问目录快捷列表，支持一键跳转与新标签打开", ShortcutScope.Global, "Ctrl+H", null),
		new(ShortcutActionIds.NavQuickJumpPalette, CategoryNavigation, "快速跳转面板", "一键模糊检索已打开标签、快速访问、最近目录、工作区与常用命令", ShortcutScope.Global, "Ctrl+P", "Ctrl+K"),
		new(ShortcutActionIds.NavGoThisPc, CategoryNavigation, "跳转「此电脑」", "在当前标签页直接打开此电脑", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.NavGoQuickAccess, CategoryNavigation, "跳转「快速访问」", "在当前标签页打开快速访问视图", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.NavGoRecycleBin, CategoryNavigation, "跳转「回收站」", "在当前标签页打开回收站视图", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.NavGoDesktop, CategoryNavigation, "跳转「桌面」", "在当前标签页打开系统桌面目录", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.NavGoDownloads, CategoryNavigation, "跳转「下载」", "在当前标签页打开系统下载目录", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.NavGoDocuments, CategoryNavigation, "跳转「文档」", "在当前标签页打开系统文档目录", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.NavGoDriveRoot, CategoryNavigation, "跳转当前盘符根目录", "回到当前所在磁盘根目录", ShortcutScope.WorkspaceOnly, null, null),

		// 2. 多标签、工作区与多窗口
		new(ShortcutActionIds.TabNew, CategoryTabs, "新建标签页", "打开新的「此电脑」标签页", ShortcutScope.Global, "Ctrl+T", null),
		new(ShortcutActionIds.TabClose, CategoryTabs, "关闭当前标签页", "关闭当前未锁定标签页", ShortcutScope.Global, "Ctrl+W", null),
		new(ShortcutActionIds.TabRestoreClosed, CategoryTabs, "恢复关闭的标签页", "按顺序恢复最近关闭的标签页与历史栈", ShortcutScope.Global, "Ctrl+Shift+T", null),
		new(ShortcutActionIds.TabDuplicate, CategoryTabs, "复制当前标签页", "在右侧克隆当前标签页路径、排序与视图状态", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabToggleLock, CategoryTabs, "锁定 / 解锁当前标签页", "切换当前标签页防误关锁定状态", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabRenameAlias, CategoryTabs, "重命名标签页别名", "设置当前标签页的自定义显示名称", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabNext, CategoryTabs, "下一个标签页", "向后循环切换标签页", ShortcutScope.Global, "Ctrl+Tab", "Ctrl+PageDown"),
		new(ShortcutActionIds.TabPrevious, CategoryTabs, "上一个标签页", "向前循环切换标签页", ShortcutScope.Global, "Ctrl+Shift+Tab", "Ctrl+PageUp"),
		new(ShortcutActionIds.TabSwitchLastActive, CategoryTabs, "往返上一活跃标签页", "在当前标签与上一个最近浏览的标签间快速来回切换", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabFirst, CategoryTabs, "切换到首个标签页", "激活最左侧标签页", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabLast, CategoryTabs, "切换到末个标签页", "激活最右侧标签页", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabMoveLeft, CategoryTabs, "标签页向左移动", "将当前标签页在标签栏左移一位", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabMoveRight, CategoryTabs, "标签页向右移动", "将当前标签页在标签栏右移一位", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabCloseOthers, CategoryTabs, "关闭其他标签页", "关闭除当前与已锁定外的所有标签页", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabCloseLeft, CategoryTabs, "关闭左侧标签页", "关闭当前标签页左侧未锁定的全部标签页", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabCloseRight, CategoryTabs, "关闭右侧标签页", "关闭当前标签页右侧未锁定的全部标签页", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabCloseAllUnlocked, CategoryTabs, "关闭全部未锁定标签页", "一键清理所有未锁定标签页", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabCloseDuplicates, CategoryTabs, "关闭重复路径标签页", "保留首个/锁定/活跃项，关闭其余同路径未锁定标签", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabMoveToNewWindow, CategoryTabs, "标签页移至新窗口", "将当前标签页分离至独立窗口", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabSaveWorkspace, CategoryTabs, "保存工作区快照", "将当前全部标签页保存为命名工作区", ShortcutScope.WorkspaceOnly, "Ctrl+Shift+S", null),
		new(ShortcutActionIds.TabQuickSwitch, CategoryTabs, "标签页快速检索切换", "弹出可模糊搜索的标签页列表并直达切换", ShortcutScope.Global, "Ctrl+Shift+A", null),
		new(ShortcutActionIds.WindowNew, CategoryTabs, "新建独立窗口", "打开新的独立资源管理器窗口", ShortcutScope.Global, "Ctrl+N", null),
		new(ShortcutActionIds.WindowToggleTopmost, CategoryTabs, "窗口置顶", "切换当前窗口始终保持在最前端", ShortcutScope.Global, null, null),
		new(ShortcutActionIds.TabActivate1, CategoryTabs, "切换到第 1 个标签页", "直接激活第 1 个标签页", ShortcutScope.Global, "Ctrl+1", null),
		new(ShortcutActionIds.TabActivate2, CategoryTabs, "切换到第 2 个标签页", "直接激活第 2 个标签页", ShortcutScope.Global, "Ctrl+2", null),
		new(ShortcutActionIds.TabActivate3, CategoryTabs, "切换到第 3 个标签页", "直接激活第 3 个标签页", ShortcutScope.Global, "Ctrl+3", null),
		new(ShortcutActionIds.TabActivate4, CategoryTabs, "切换到第 4 个标签页", "直接激活第 4 个标签页", ShortcutScope.Global, "Ctrl+4", null),
		new(ShortcutActionIds.TabActivate5, CategoryTabs, "切换到第 5 个标签页", "直接激活第 5 个标签页", ShortcutScope.Global, "Ctrl+5", null),
		new(ShortcutActionIds.TabActivate6, CategoryTabs, "切换到第 6 个标签页", "直接激活第 6 个标签页", ShortcutScope.Global, "Ctrl+6", null),
		new(ShortcutActionIds.TabActivate7, CategoryTabs, "切换到第 7 个标签页", "直接激活第 7 个标签页", ShortcutScope.Global, "Ctrl+7", null),
		new(ShortcutActionIds.TabActivate8, CategoryTabs, "切换到第 8 个标签页", "直接激活第 8 个标签页", ShortcutScope.Global, "Ctrl+8", null),
		new(ShortcutActionIds.TabActivate9, CategoryTabs, "切换到第 9 个/末个标签页", "激活第 9 个或最后一个标签页", ShortcutScope.Global, "Ctrl+9", null),

		// 3. 文件与文件夹操作
		new(ShortcutActionIds.FileRename, CategoryFileOps, "重命名", "单选原位重命名；多选自动打开批量重命名器", ShortcutScope.WorkspaceOnly, "F2", null),
		new(ShortcutActionIds.FileBatchRename, CategoryFileOps, "批量重命名器", "打开可视化规则批量重命名对话框", ShortcutScope.WorkspaceOnly, "Ctrl+M", null),
		new(ShortcutActionIds.FileNewFolder, CategoryFileOps, "新建文件夹", "在当前目录创建新文件夹并进入内联重命名", ShortcutScope.WorkspaceOnly, "Ctrl+Shift+N", null),
		new(ShortcutActionIds.FileNewTextFile, CategoryFileOps, "新建文本文档", "在当前目录快速创建空白 .txt 文件", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.FileDelete, CategoryFileOps, "移至回收站", "将所选项目移入系统回收站", ShortcutScope.WorkspaceOnly, "Delete", null),
		new(ShortcutActionIds.FileDeletePermanent, CategoryFileOps, "永久删除", "跳过回收站永久删除所选项目", ShortcutScope.WorkspaceOnly, "Shift+Delete", null),
		new(ShortcutActionIds.FileCopy, CategoryFileOps, "复制", "复制所选项目到剪贴板", ShortcutScope.WorkspaceOnly, "Ctrl+C", null),
		new(ShortcutActionIds.FileCut, CategoryFileOps, "剪切", "剪切所选项目到剪贴板", ShortcutScope.WorkspaceOnly, "Ctrl+X", null),
		new(ShortcutActionIds.FilePaste, CategoryFileOps, "粘贴 / 智能跳转 / 直存", "粘贴文件；若为路径则跳转；若为截图/文本则直存为文件", ShortcutScope.WorkspaceOnly, "Ctrl+V", null),
		new(ShortcutActionIds.FileUndo, CategoryFileOps, "撤销文件操作", "撤销最近一次创建/移动/重命名/删除", ShortcutScope.WorkspaceOnly, "Ctrl+Z", null),
		new(ShortcutActionIds.FileRedo, CategoryFileOps, "重做文件操作", "重做已撤销的文件操作", ShortcutScope.WorkspaceOnly, "Ctrl+Y", null),
		new(ShortcutActionIds.FileSelectAll, CategoryFileOps, "全选", "选中当前列表中的全部项目", ShortcutScope.WorkspaceOnly, "Ctrl+A", null),
		new(ShortcutActionIds.FileInvertSelection, CategoryFileOps, "反选", "反转当前列表的选中状态", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.FileSelectSameExtension, CategoryFileOps, "选中相同扩展名", "一键选中当前目录内与焦点项同扩展名的全部项目", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.FileSelectByPattern, CategoryFileOps, "按规则选中...", "按通配符或正则表达式批量选中、追加或排除匹配项", ShortcutScope.WorkspaceOnly, "Ctrl+G", null),
		new(ShortcutActionIds.FileProperties, CategoryFileOps, "属性窗口", "打开所选项目或当前目录的系统属性", ShortcutScope.WorkspaceOnly, "Alt+Enter", null),
		new(ShortcutActionIds.FileOpenWith, CategoryFileOps, "打开方式...", "弹出系统「打开方式」选择框", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.FileRevealInExplorer, CategoryFileOps, "在资源管理器中打开", "打开 explorer.exe 并定位选中项或当前目录", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.FileOpenInNewTab, CategoryFileOps, "在新标签页打开所选文件夹", "将当前选中的文件夹在后台新标签打开", ShortcutScope.WorkspaceOnly, null, null),

		// 4. 路径与剪贴板扩展
		new(ShortcutActionIds.PathCopySelected, CategoryPathClipboard, "复制完整路径", "复制所选项目或当前目录完整路径", ShortcutScope.WorkspaceOnly, "Ctrl+Shift+C", null),
		new(ShortcutActionIds.PathCopyCurrentDir, CategoryPathClipboard, "复制当前目录路径", "始终复制地址栏所在当前目录完整路径", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.PathCopyForwardSlash, CategoryPathClipboard, "复制正斜杠路径", "将选中项路径转为 / 分隔后复制", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.PathCopyNameOnly, CategoryPathClipboard, "仅复制文件名", "复制选中项完整文件名", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.PathCopyStemOnly, CategoryPathClipboard, "仅复制主文件名", "复制选中项主文件名", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.PathCopyParentDir, CategoryPathClipboard, "复制父目录路径", "复制选中项所在上级目录路径", ShortcutScope.WorkspaceOnly, null, null),

		// 5. 视图、排序、分组与展开视图
		new(ShortcutActionIds.ViewDetails, CategoryViewBranch, "详细信息视图", "切换到虚拟化详细信息表格", ShortcutScope.WorkspaceOnly, "Ctrl+Shift+1", null),
		new(ShortcutActionIds.ViewThumbnails, CategoryViewBranch, "缩略图视图", "切换到高帧率二维缩略图网格", ShortcutScope.WorkspaceOnly, "Ctrl+Shift+2", null),
		new(ShortcutActionIds.ViewWaterfall, CategoryViewBranch, "瀑布流视图", "切换到自适应真实比例的横向或纵向瀑布流画廊", ShortcutScope.WorkspaceOnly, "Ctrl+Shift+3", null),
		new(ShortcutActionIds.ViewWaterfallToggleOrientation, CategoryViewBranch, "切换瀑布流方向", "在横向等高齐边与纵向等宽错落瀑布之间切换", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewCycleMode, CategoryViewBranch, "循环切换视图模式", "在详细信息、缩略图与瀑布流视图间切换", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewBranchToggle, CategoryViewBranch, "展开视图", "开关树状展开列表 / 按子目录分组缩略图", ShortcutScope.WorkspaceOnly, "Ctrl+B", "Alt+4"),
		new(ShortcutActionIds.ViewToggleSidebar, CategoryViewBranch, "显示/隐藏左侧目录树", "手动显示或隐藏左侧导航目录树面板", ShortcutScope.Global, "F8", null),
		new(ShortcutActionIds.ViewBranchToggleFolders, CategoryViewBranch, "展开视图：含文件夹 / 仅文件", "展开视图内切换是否包含子文件夹行", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewBranchCycleDepth, CategoryViewBranch, "展开视图：循环切换深度", "在 全部 / 1层 / 2层 / 3层 间切换", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewBranchToggleArchives, CategoryViewBranch, "展开视图：开关含压缩包", "同时展开子目录中的压缩包内容", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewSortName, CategoryViewBranch, "按名称排序", "切换按名称升序/降序排序", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewSortModified, CategoryViewBranch, "按修改日期排序", "切换按修改日期升序/降序排序", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewSortSize, CategoryViewBranch, "按大小排序", "切换按大小升序/降序排序", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewSortType, CategoryViewBranch, "按类型排序", "切换按类型升序/降序排序", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewGroupNone, CategoryViewBranch, "取消分组", "恢复平铺无分组显示", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewGroupModified, CategoryViewBranch, "按修改日期分组", "切换按修改日期分组及方向", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewGroupType, CategoryViewBranch, "按类型分组", "切换按文件类型分组及方向", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewGroupSize, CategoryViewBranch, "按大小分级分组", "切换按大小等级分组及方向", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewGroupParentDir, CategoryViewBranch, "按所在文件夹分组", "按相对/父级子目录折叠分组", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewGroupsCollapseAll, CategoryViewBranch, "折叠全部分组", "一次性收起当前视图全部组标题", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewGroupsExpandAll, CategoryViewBranch, "展开全部分组", "一次性展开当前视图全部组标题", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewZoomIn, CategoryViewBranch, "放大字号 / 缩略图", "放大偶数字号阶梯或缩略图卡片尺寸", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewZoomOut, CategoryViewBranch, "缩小字号 / 缩略图", "缩小偶数字号阶梯或缩略图卡片尺寸", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewThumbSlot1, CategoryViewBranch, "缩略图快捷槽位 1", "切至绑定到槽位 1 的自定义缩略图尺寸预设", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewThumbSlot2, CategoryViewBranch, "缩略图快捷槽位 2", "切至绑定到槽位 2 的自定义缩略图尺寸预设", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewThumbSlot3, CategoryViewBranch, "缩略图快捷槽位 3", "切至绑定到槽位 3 的自定义缩略图尺寸预设", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewThumbCycleStretch, CategoryViewBranch, "切换缩略图裁剪模式", "循环切换铺满 / 适应 / 拉伸 / 仅缩小", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewSaveFolderRule, CategoryViewBranch, "保存为当前目录视图规则", "将当前视图模式、列宽与分组保存为专属规则", ShortcutScope.WorkspaceOnly, "Ctrl+Shift+V", null),
		new(ShortcutActionIds.ViewRevertFolderRule, CategoryViewBranch, "还原目录默认视图", "清除临时调整，还原关联规则或默认视图", ShortcutScope.WorkspaceOnly, null, null),

		// 6. 预览、筛选与搜索
		new(ShortcutActionIds.PreviewToggle, CategoryPreviewSearch, "开关内联预览面板", "显示或隐藏零锁音视频/文本/图像/PDF 预览", ShortcutScope.Global, "F3", "Alt+P"),
		new(ShortcutActionIds.PreviewToggleDock, CategoryPreviewSearch, "切换预览停靠位置", "在右侧停靠与底部停靠之间切换预览面板", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.PreviewQuickLook, CategoryPreviewSearch, "空格键悬浮快速预览", "居中弹出悬浮预览大窗速览当前选中项，再按即关", ShortcutScope.WorkspaceOnly, "Space", null),
		new(ShortcutActionIds.SearchLiveFilter, CategoryPreviewSearch, "实时过滤本目录", "激活当前目录毫秒级实时过滤框", ShortcutScope.Global, "Ctrl+Shift+F", null),
		new(ShortcutActionIds.SearchRecursive, CategoryPreviewSearch, "递归搜索子目录", "启动当前目录及子目录递归搜索", ShortcutScope.Global, "Ctrl+F", null),
		new(ShortcutActionIds.SearchNewTab, CategoryPreviewSearch, "新建搜索标签页", "以当前目录为范围新建独立递归搜索标签页", ShortcutScope.Global, "Ctrl+Alt+F", null),
		new(ShortcutActionIds.SearchDetachToNewTab, CategoryPreviewSearch, "将当前搜索独立为新标签", "把当前标签页的搜索结果与条件零重扫剥离至独立搜索标签页", ShortcutScope.Global, null, null),
		new(ShortcutActionIds.SearchClear, CategoryPreviewSearch, "清除过滤 / 退出搜索", "一键清空过滤条件并恢复完整列表", ShortcutScope.WorkspaceOnly, null, null),

		// 7. 工具、外观与诊断
		new(ShortcutActionIds.ToolsCalcFolderSizes, CategoryToolsAppearance, "计算全部文件夹大小", "按需统计当前目录全部子文件夹大小", ShortcutScope.Global, "Shift+F5", null),
		new(ShortcutActionIds.ToolsCalcHashes, CategoryToolsAppearance, "计算全部文件哈希", "计算 XXH3 / SHA-256 哈希并显示哈希列", ShortcutScope.WorkspaceOnly, "Ctrl+Shift+H", null),
		new(ShortcutActionIds.ToolsCompareSelected, CategoryToolsAppearance, "对比选中的两项", "对选中的 2 个文件或 2 个文件夹执行差异对比", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ToolsStorageAnalysis, CategoryToolsAppearance, "空间分析与重复文件查杀", "打开空间占用下钻与三级漏斗查重窗口", ShortcutScope.WorkspaceOnly, "Ctrl+Shift+D", null),
		new(ShortcutActionIds.ToolsOpenGitWorkbench, CategoryToolsAppearance, "打开 Git 工作台", "在独立标签页打开当前仓库的 Git 提交树与变更工作台", ShortcutScope.Global, "Ctrl+Shift+G", null),
		new(ShortcutActionIds.ToolsToggleCustomHide, CategoryToolsAppearance, "开关自定义隐藏规则", "按配置的自定义隐藏表达式过滤或恢复列表项", ShortcutScope.WorkspaceOnly, "Ctrl+Shift+B", null),
		new(ShortcutActionIds.ToolsToggleHidden, CategoryToolsAppearance, "显示 / 隐藏隐藏文件", "切换当前窗口隐藏项目可见性", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ToolsOpenTerminal, CategoryToolsAppearance, "在默认终端打开当前目录", "启动配置的终端并定位到当前文件夹", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ToolsToggleQuickAccessPin, CategoryToolsAppearance, "固定 / 取消固定到快速访问", "切换当前目录在左侧快速访问栏的固定状态", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ToolsClearTreeRecentLocations, CategoryToolsAppearance, "清除最近访问目录标记", "清空最近访问目录记录与目录树左侧热度圆点", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ToolsCycleTheme, CategoryToolsAppearance, "循环切换主题", "在深色 / 浅色 / 跟随系统之间切换", ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ToolsOpenSettings, CategoryToolsAppearance, "打开配置中心", "打开设置与快捷键配置对话框", ShortcutScope.Global, "Ctrl+,", null),
	];

	private static readonly Dictionary<string, ShortcutActionDefinition> DefinitionMap = BuildDefinitionMap();

	public static KeyboardShortcutService Instance { get; } = new();

	private readonly object syncLock = new();
	private Dictionary<string, ShortcutBindingModel> effectiveBindings = new(StringComparer.Ordinal);
	private Dictionary<ShortcutChord, List<ShortcutActionDefinition>> chordLookup = [];

	public IReadOnlyList<ShortcutActionDefinition> Definitions => AllDefinitions;

	public event Action? ShortcutsChanged;

	private KeyboardShortcutService() => ReloadFromSettings(notify: false);

	private static Dictionary<string, ShortcutActionDefinition> BuildDefinitionMap() {
		Dictionary<string, ShortcutActionDefinition> map = new(AllDefinitions.Count, StringComparer.Ordinal);
		foreach (ShortcutActionDefinition def in AllDefinitions) {
			map[def.Id] = def;
		}
		return map;
	}

	public static ShortcutActionDefinition? GetDefinition(string actionId) => DefinitionMap.TryGetValue(actionId, out ShortcutActionDefinition? def) ? def : null;

	public void ReloadFromSettings() => ReloadFromSettings(notify: true);

	private void ReloadFromSettings(bool notify) {
		Dictionary<string, ShortcutBindingModel>? overrides = AppSettingsService.Instance.Model.CustomShortcuts;
		Dictionary<string, ShortcutBindingModel> merged = BuildMergedBindings(overrides);
		Dictionary<ShortcutChord, List<ShortcutActionDefinition>> lookup = BuildChordLookup(merged);

		lock (syncLock) {
			effectiveBindings = merged;
			chordLookup = lookup;
		}

		if (notify) {
			ShortcutsChanged?.Invoke();
		}
	}

	public static Dictionary<string, ShortcutBindingModel> BuildMergedBindings(IReadOnlyDictionary<string, ShortcutBindingModel>? overrides) {
		Dictionary<string, ShortcutBindingModel> merged = new(AllDefinitions.Count, StringComparer.Ordinal);
		foreach (ShortcutActionDefinition def in AllDefinitions) {
			string primary = def.DefaultPrimary ?? string.Empty;
			string secondary = def.DefaultSecondary ?? string.Empty;

			if (overrides is not null && overrides.TryGetValue(def.Id, out ShortcutBindingModel? ov) && ov is not null) {
				if (ov.Primary is not null) {
					primary = NormalizeStoredChordText(ov.Primary);
				}
				if (ov.Secondary is not null) {
					secondary = NormalizeStoredChordText(ov.Secondary);
				}
			}

			merged[def.Id] = new ShortcutBindingModel {
				Primary = primary,
				Secondary = secondary,
			};
		}
		return merged;
	}

	public static Dictionary<string, ShortcutBindingModel> BuildOverridesDictionary(IReadOnlyDictionary<string, ShortcutBindingModel> effective) {
		Dictionary<string, ShortcutBindingModel> overrides = new(StringComparer.Ordinal);
		foreach (ShortcutActionDefinition def in AllDefinitions) {
			string defPrimary = NormalizeStoredChordText(def.DefaultPrimary);
			string defSecondary = NormalizeStoredChordText(def.DefaultSecondary);

			string curPrimary = defPrimary;
			string curSecondary = defSecondary;
			if (effective.TryGetValue(def.Id, out ShortcutBindingModel? cur) && cur is not null) {
				curPrimary = NormalizeStoredChordText(cur.Primary);
				curSecondary = NormalizeStoredChordText(cur.Secondary);
			}

			bool primaryChanged = !string.Equals(curPrimary, defPrimary, StringComparison.OrdinalIgnoreCase);
			bool secondaryChanged = !string.Equals(curSecondary, defSecondary, StringComparison.OrdinalIgnoreCase);
			if (primaryChanged || secondaryChanged) {
				overrides[def.Id] = new ShortcutBindingModel {
					Primary = primaryChanged ? curPrimary : null,
					Secondary = secondaryChanged ? curSecondary : null,
				};
			}
		}
		return overrides;
	}

	public static Dictionary<string, ShortcutConflictInfo> FindConflicts(IReadOnlyDictionary<string, ShortcutBindingModel> effective) {
		Dictionary<string, List<ShortcutActionDefinition>> byChord = new(StringComparer.OrdinalIgnoreCase);
		foreach (ShortcutActionDefinition def in AllDefinitions) {
			if (!effective.TryGetValue(def.Id, out ShortcutBindingModel? binding) || binding is null) {
				continue;
			}

			AddChordBucket(byChord, NormalizeStoredChordText(binding.Primary), def);
			string secondary = NormalizeStoredChordText(binding.Secondary);
			if (!string.Equals(secondary, NormalizeStoredChordText(binding.Primary), StringComparison.OrdinalIgnoreCase)) {
				AddChordBucket(byChord, secondary, def);
			}
		}

		Dictionary<string, ShortcutConflictInfo> conflicts = new(StringComparer.OrdinalIgnoreCase);
		foreach (KeyValuePair<string, List<ShortcutActionDefinition>> kv in byChord) {
			if (kv.Value.Count <= 1) {
				continue;
			}
			List<string> ids = new(kv.Value.Count);
			List<string> titles = new(kv.Value.Count);
			for (int i = 0; i < kv.Value.Count; i++) {
				ids.Add(kv.Value[i].Id);
				titles.Add(kv.Value[i].Title);
			}
			conflicts[kv.Key] = new ShortcutConflictInfo(kv.Key, ids, titles);
		}
		return conflicts;
	}

	private static void AddChordBucket(
		Dictionary<string, List<ShortcutActionDefinition>> byChord,
		string chordText,
		ShortcutActionDefinition def
	) {
		if (string.IsNullOrEmpty(chordText)) {
			return;
		}
		if (!byChord.TryGetValue(chordText, out List<ShortcutActionDefinition>? list)) {
			list = [];
			byChord[chordText] = list;
		}
		list.Add(def);
	}

	public static string NormalizeStoredChordText(string? raw) {
		if (string.IsNullOrWhiteSpace(raw)) {
			return string.Empty;
		}
		return ShortcutChord.TryParse(raw, out ShortcutChord chord) ? chord.ToDisplayString() : string.Empty;
	}

	private static Dictionary<ShortcutChord, List<ShortcutActionDefinition>> BuildChordLookup(
		IReadOnlyDictionary<string, ShortcutBindingModel> merged
	) {
		Dictionary<ShortcutChord, List<ShortcutActionDefinition>> map = [];
		foreach (ShortcutActionDefinition def in AllDefinitions) {
			if (!merged.TryGetValue(def.Id, out ShortcutBindingModel? binding) || binding is null) {
				continue;
			}
			RegisterLookupEntry(map, binding.Primary, def);
			RegisterLookupEntry(map, binding.Secondary, def);
		}
		return map;
	}

	private static void RegisterLookupEntry(
		Dictionary<ShortcutChord, List<ShortcutActionDefinition>> map,
		string? rawChord,
		ShortcutActionDefinition def
	) {
		if (!ShortcutChord.TryParse(rawChord, out ShortcutChord chord)) {
			return;
		}
		if (!map.TryGetValue(chord, out List<ShortcutActionDefinition>? list)) {
			list = [];
			map[chord] = list;
		}
		if (!list.Contains(def)) {
			list.Add(def);
		}
	}

	public ShortcutBindingModel GetEffectiveBinding(string actionId) {
		lock (syncLock) {
			if (effectiveBindings.TryGetValue(actionId, out ShortcutBindingModel? b)) {
				return b.Clone();
			}
		}
		return new ShortcutBindingModel { Primary = string.Empty, Secondary = string.Empty };
	}

	public string GetPrimaryDisplayText(string actionId) {
		ShortcutBindingModel b = GetEffectiveBinding(actionId);
		if (!string.IsNullOrEmpty(b.Primary)) {
			return b.Primary;
		}
		return b.Secondary ?? string.Empty;
	}

	public string GetCombinedDisplayText(string actionId) {
		ShortcutBindingModel b = GetEffectiveBinding(actionId);
		bool hasP = !string.IsNullOrEmpty(b.Primary);
		bool hasS = !string.IsNullOrEmpty(b.Secondary);
		if (hasP && hasS && !string.Equals(b.Primary, b.Secondary, StringComparison.OrdinalIgnoreCase)) {
			return $"{b.Primary} / {b.Secondary}";
		}
		if (hasP) {
			return b.Primary!;
		}
		if (hasS) {
			return b.Secondary!;
		}
		return string.Empty;
	}

	public bool TryResolveAction(ModifierKeys rawModifiers, Key rawKey, bool isTextInputFocused, out string actionId) {
		actionId = string.Empty;
		Key key = rawKey == Key.System ? Key.None : ShortcutChord.NormalizeKey(rawKey);
		if (key == Key.None || ShortcutChord.IsModifierKey(key) || (rawModifiers & ModifierKeys.Windows) != 0) {
			return false;
		}

		ShortcutChord chord = new(ShortcutChord.NormalizeModifiers(rawModifiers), key);
		lock (syncLock) {
			if (!chordLookup.TryGetValue(chord, out List<ShortcutActionDefinition>? candidates) || candidates.Count == 0) {
				return false;
			}

			// 冲突共存时优先匹配当前焦点上下文允许的最后一个动作（稳定可预期）
			for (int i = candidates.Count - 1; i >= 0; i--) {
				ShortcutActionDefinition def = candidates[i];
				if (isTextInputFocused && def.Scope != ShortcutScope.Global) {
					continue;
				}
				actionId = def.Id;
				return true;
			}
		}

		return false;
	}
}
