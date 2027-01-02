using SimpleFileExplorer.Strings;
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

	public ShortcutBindingModel Clone() => SettingsModelMapper.Clone(this);
}

public sealed record ShortcutActionDefinition(
	string Id,
	Func<string> CategoryResolver,
	Func<string> TitleResolver,
	Func<string> DescriptionResolver,
	ShortcutScope Scope,
	string? DefaultPrimary = null,
	string? DefaultSecondary = null
) {
	public string Category => CategoryResolver();

	public string Title => TitleResolver();

	public string Description => DescriptionResolver();
}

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
			rejectReason = AppStrings.Shortcut_Err_NeedPrimaryKey;
			return false;
		}

		if ((rawModifiers & ModifierKeys.Windows) != 0) {
			rejectReason = AppStrings.Shortcut_Err_WinKeyReserved;
			return false;
		}

		key = NormalizeKey(key);
		ModifierKeys mods = NormalizeModifiers(rawModifiers);

		if (key == Key.Escape) {
			rejectReason = AppStrings.Shortcut_Err_EscReserved;
			return false;
		}

		bool hasCtrlOrAlt = (mods & (ModifierKeys.Control | ModifierKeys.Alt)) != 0;
		if (!hasCtrlOrAlt && !IsAllowedUnmodifiedKey(key)) {
			rejectReason = AppStrings.Shortcut_Err_UnmodifiedCharBlocked;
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
	public static string CategoryNavigation => AppStrings.Shortcut_Cat_Navigation;
	public static string CategoryTabs => AppStrings.Shortcut_Cat_Tabs;
	public static string CategoryFileOps => AppStrings.Shortcut_Cat_FileOps;
	public static string CategoryPathClipboard => AppStrings.Shortcut_Cat_PathClipboard;
	public static string CategoryViewBranch => AppStrings.Shortcut_Cat_ViewBranch;
	public static string CategoryPreviewSearch => AppStrings.Shortcut_Cat_PreviewSearch;
	public static string CategoryToolsAppearance => AppStrings.Shortcut_Cat_ToolsAppearance;

	private static readonly Func<string> ResolveCategoryNavigation = static () => AppStrings.Shortcut_Cat_Navigation;
	private static readonly Func<string> ResolveCategoryTabs = static () => AppStrings.Shortcut_Cat_Tabs;
	private static readonly Func<string> ResolveCategoryFileOps = static () => AppStrings.Shortcut_Cat_FileOps;
	private static readonly Func<string> ResolveCategoryPathClipboard = static () => AppStrings.Shortcut_Cat_PathClipboard;
	private static readonly Func<string> ResolveCategoryViewBranch = static () => AppStrings.Shortcut_Cat_ViewBranch;
	private static readonly Func<string> ResolveCategoryPreviewSearch = static () => AppStrings.Shortcut_Cat_PreviewSearch;
	private static readonly Func<string> ResolveCategoryToolsAppearance = static () => AppStrings.Shortcut_Cat_ToolsAppearance;

	public static readonly IReadOnlyList<ShortcutActionDefinition> AllDefinitions = [
		// 1. 导航与地址栏
		new(ShortcutActionIds.NavBack, ResolveCategoryNavigation, static () => AppStrings.Shortcut_Title_NavBack, static () => AppStrings.Shortcut_Desc_NavBack, ShortcutScope.WorkspaceOnly, "Alt+Left", "BrowserBack"),
		new(ShortcutActionIds.NavForward, ResolveCategoryNavigation, static () => AppStrings.Shortcut_Title_NavForward, static () => AppStrings.Shortcut_Desc_NavForward, ShortcutScope.WorkspaceOnly, "Alt+Right", "BrowserForward"),
		new(ShortcutActionIds.NavUp, ResolveCategoryNavigation, static () => AppStrings.Shortcut_Title_NavUp, static () => AppStrings.Shortcut_Desc_NavUp, ShortcutScope.WorkspaceOnly, "Alt+Up", null),
		new(ShortcutActionIds.NavFocusAddress, ResolveCategoryNavigation, static () => AppStrings.Shortcut_Title_NavFocusAddress, static () => AppStrings.Shortcut_Desc_NavFocusAddress, ShortcutScope.Global, "Ctrl+L", "Alt+D"),
		new(ShortcutActionIds.NavRefresh, ResolveCategoryNavigation, static () => AppStrings.Shortcut_Title_NavRefresh, static () => AppStrings.Shortcut_Desc_NavRefresh, ShortcutScope.Global, "F5", "Ctrl+R"),
		new(ShortcutActionIds.NavLocateInTree, ResolveCategoryNavigation, static () => AppStrings.Shortcut_Title_NavLocateInTree, static () => AppStrings.Shortcut_Desc_NavLocateInTree, ShortcutScope.Global, "Alt+L", null),
		new(ShortcutActionIds.NavRecentLocations, ResolveCategoryNavigation, static () => AppStrings.Shortcut_Title_NavRecentLocations, static () => AppStrings.Shortcut_Desc_NavRecentLocations, ShortcutScope.Global, "Ctrl+H", null),
		new(ShortcutActionIds.NavQuickJumpPalette, ResolveCategoryNavigation, static () => AppStrings.Shortcut_Title_NavQuickJumpPalette, static () => AppStrings.Shortcut_Desc_NavQuickJumpPalette, ShortcutScope.Global, "Ctrl+P", "Ctrl+K"),
		new(ShortcutActionIds.NavGoThisPc, ResolveCategoryNavigation, static () => AppStrings.Shortcut_Title_NavGoThisPc, static () => AppStrings.Shortcut_Desc_NavGoThisPc, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.NavGoQuickAccess, ResolveCategoryNavigation, static () => AppStrings.Shortcut_Title_NavGoQuickAccess, static () => AppStrings.Shortcut_Desc_NavGoQuickAccess, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.NavGoRecycleBin, ResolveCategoryNavigation, static () => AppStrings.Shortcut_Title_NavGoRecycleBin, static () => AppStrings.Shortcut_Desc_NavGoRecycleBin, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.NavGoDesktop, ResolveCategoryNavigation, static () => AppStrings.Shortcut_Title_NavGoDesktop, static () => AppStrings.Shortcut_Desc_NavGoDesktop, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.NavGoDownloads, ResolveCategoryNavigation, static () => AppStrings.Shortcut_Title_NavGoDownloads, static () => AppStrings.Shortcut_Desc_NavGoDownloads, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.NavGoDocuments, ResolveCategoryNavigation, static () => AppStrings.Shortcut_Title_NavGoDocuments, static () => AppStrings.Shortcut_Desc_NavGoDocuments, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.NavGoDriveRoot, ResolveCategoryNavigation, static () => AppStrings.Shortcut_Title_NavGoDriveRoot, static () => AppStrings.Shortcut_Desc_NavGoDriveRoot, ShortcutScope.WorkspaceOnly, null, null),

		// 2. 多标签、工作区与多窗口
		new(ShortcutActionIds.TabNew, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabNew, static () => AppStrings.Shortcut_Desc_TabNew, ShortcutScope.Global, "Ctrl+T", null),
		new(ShortcutActionIds.TabClose, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabClose, static () => AppStrings.Shortcut_Desc_TabClose, ShortcutScope.Global, "Ctrl+W", null),
		new(ShortcutActionIds.TabRestoreClosed, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabRestoreClosed, static () => AppStrings.Shortcut_Desc_TabRestoreClosed, ShortcutScope.Global, "Ctrl+Shift+T", null),
		new(ShortcutActionIds.TabDuplicate, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabDuplicate, static () => AppStrings.Shortcut_Desc_TabDuplicate, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabToggleLock, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabToggleLock, static () => AppStrings.Shortcut_Desc_TabToggleLock, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabRenameAlias, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabRenameAlias, static () => AppStrings.Shortcut_Desc_TabRenameAlias, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabNext, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabNext, static () => AppStrings.Shortcut_Desc_TabNext, ShortcutScope.Global, "Ctrl+Tab", "Ctrl+PageDown"),
		new(ShortcutActionIds.TabPrevious, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabPrevious, static () => AppStrings.Shortcut_Desc_TabPrevious, ShortcutScope.Global, "Ctrl+Shift+Tab", "Ctrl+PageUp"),
		new(ShortcutActionIds.TabSwitchLastActive, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabSwitchLastActive, static () => AppStrings.Shortcut_Desc_TabSwitchLastActive, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabFirst, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabFirst, static () => AppStrings.Shortcut_Desc_TabFirst, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabLast, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabLast, static () => AppStrings.Shortcut_Desc_TabLast, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabMoveLeft, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabMoveLeft, static () => AppStrings.Shortcut_Desc_TabMoveLeft, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabMoveRight, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabMoveRight, static () => AppStrings.Shortcut_Desc_TabMoveRight, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabCloseOthers, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabCloseOthers, static () => AppStrings.Shortcut_Desc_TabCloseOthers, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabCloseLeft, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabCloseLeft, static () => AppStrings.Shortcut_Desc_TabCloseLeft, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabCloseRight, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabCloseRight, static () => AppStrings.Shortcut_Desc_TabCloseRight, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabCloseAllUnlocked, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabCloseAllUnlocked, static () => AppStrings.Shortcut_Desc_TabCloseAllUnlocked, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabCloseDuplicates, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabCloseDuplicates, static () => AppStrings.Shortcut_Desc_TabCloseDuplicates, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabMoveToNewWindow, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabMoveToNewWindow, static () => AppStrings.Shortcut_Desc_TabMoveToNewWindow, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.TabSaveWorkspace, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabSaveWorkspace, static () => AppStrings.Shortcut_Desc_TabSaveWorkspace, ShortcutScope.WorkspaceOnly, "Ctrl+Shift+S", null),
		new(ShortcutActionIds.TabQuickSwitch, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabQuickSwitch, static () => AppStrings.Shortcut_Desc_TabQuickSwitch, ShortcutScope.Global, "Ctrl+Shift+A", null),
		new(ShortcutActionIds.WindowNew, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_WindowNew, static () => AppStrings.Shortcut_Desc_WindowNew, ShortcutScope.Global, "Ctrl+N", null),
		new(ShortcutActionIds.WindowToggleTopmost, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_WindowToggleTopmost, static () => AppStrings.Shortcut_Desc_WindowToggleTopmost, ShortcutScope.Global, null, null),
		new(ShortcutActionIds.TabActivate1, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabActivate1, static () => AppStrings.Shortcut_Desc_TabActivate1, ShortcutScope.Global, "Ctrl+1", null),
		new(ShortcutActionIds.TabActivate2, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabActivate2, static () => AppStrings.Shortcut_Desc_TabActivate2, ShortcutScope.Global, "Ctrl+2", null),
		new(ShortcutActionIds.TabActivate3, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabActivate3, static () => AppStrings.Shortcut_Desc_TabActivate3, ShortcutScope.Global, "Ctrl+3", null),
		new(ShortcutActionIds.TabActivate4, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabActivate4, static () => AppStrings.Shortcut_Desc_TabActivate4, ShortcutScope.Global, "Ctrl+4", null),
		new(ShortcutActionIds.TabActivate5, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabActivate5, static () => AppStrings.Shortcut_Desc_TabActivate5, ShortcutScope.Global, "Ctrl+5", null),
		new(ShortcutActionIds.TabActivate6, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabActivate6, static () => AppStrings.Shortcut_Desc_TabActivate6, ShortcutScope.Global, "Ctrl+6", null),
		new(ShortcutActionIds.TabActivate7, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabActivate7, static () => AppStrings.Shortcut_Desc_TabActivate7, ShortcutScope.Global, "Ctrl+7", null),
		new(ShortcutActionIds.TabActivate8, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabActivate8, static () => AppStrings.Shortcut_Desc_TabActivate8, ShortcutScope.Global, "Ctrl+8", null),
		new(ShortcutActionIds.TabActivate9, ResolveCategoryTabs, static () => AppStrings.Shortcut_Title_TabActivate9, static () => AppStrings.Shortcut_Desc_TabActivate9, ShortcutScope.Global, "Ctrl+9", null),

		// 3. 文件与文件夹操作
		new(ShortcutActionIds.FileRename, ResolveCategoryFileOps, static () => AppStrings.Shortcut_Title_FileRename, static () => AppStrings.Shortcut_Desc_FileRename, ShortcutScope.WorkspaceOnly, "F2", null),
		new(ShortcutActionIds.FileBatchRename, ResolveCategoryFileOps, static () => AppStrings.Shortcut_Title_FileBatchRename, static () => AppStrings.Shortcut_Desc_FileBatchRename, ShortcutScope.WorkspaceOnly, "Ctrl+M", null),
		new(ShortcutActionIds.FileNewFolder, ResolveCategoryFileOps, static () => AppStrings.Shortcut_Title_FileNewFolder, static () => AppStrings.Shortcut_Desc_FileNewFolder, ShortcutScope.WorkspaceOnly, "Ctrl+Shift+N", null),
		new(ShortcutActionIds.FileNewTextFile, ResolveCategoryFileOps, static () => AppStrings.Shortcut_Title_FileNewTextFile, static () => AppStrings.Shortcut_Desc_FileNewTextFile, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.FileDelete, ResolveCategoryFileOps, static () => AppStrings.Shortcut_Title_FileDelete, static () => AppStrings.Shortcut_Desc_FileDelete, ShortcutScope.WorkspaceOnly, "Delete", null),
		new(ShortcutActionIds.FileDeletePermanent, ResolveCategoryFileOps, static () => AppStrings.Shortcut_Title_FileDeletePermanent, static () => AppStrings.Shortcut_Desc_FileDeletePermanent, ShortcutScope.WorkspaceOnly, "Shift+Delete", null),
		new(ShortcutActionIds.FileCopy, ResolveCategoryFileOps, static () => AppStrings.Shortcut_Title_FileCopy, static () => AppStrings.Shortcut_Desc_FileCopy, ShortcutScope.WorkspaceOnly, "Ctrl+C", null),
		new(ShortcutActionIds.FileCut, ResolveCategoryFileOps, static () => AppStrings.Shortcut_Title_FileCut, static () => AppStrings.Shortcut_Desc_FileCut, ShortcutScope.WorkspaceOnly, "Ctrl+X", null),
		new(ShortcutActionIds.FilePaste, ResolveCategoryFileOps, static () => AppStrings.Shortcut_Title_FilePaste, static () => AppStrings.Shortcut_Desc_FilePaste, ShortcutScope.WorkspaceOnly, "Ctrl+V", null),
		new(ShortcutActionIds.FileUndo, ResolveCategoryFileOps, static () => AppStrings.Shortcut_Title_FileUndo, static () => AppStrings.Shortcut_Desc_FileUndo, ShortcutScope.WorkspaceOnly, "Ctrl+Z", null),
		new(ShortcutActionIds.FileRedo, ResolveCategoryFileOps, static () => AppStrings.Shortcut_Title_FileRedo, static () => AppStrings.Shortcut_Desc_FileRedo, ShortcutScope.WorkspaceOnly, "Ctrl+Y", null),
		new(ShortcutActionIds.FileSelectAll, ResolveCategoryFileOps, static () => AppStrings.Shortcut_Title_FileSelectAll, static () => AppStrings.Shortcut_Desc_FileSelectAll, ShortcutScope.WorkspaceOnly, "Ctrl+A", null),
		new(ShortcutActionIds.FileInvertSelection, ResolveCategoryFileOps, static () => AppStrings.Shortcut_Title_FileInvertSelection, static () => AppStrings.Shortcut_Desc_FileInvertSelection, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.FileSelectSameExtension, ResolveCategoryFileOps, static () => AppStrings.Shortcut_Title_FileSelectSameExtension, static () => AppStrings.Shortcut_Desc_FileSelectSameExtension, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.FileSelectByPattern, ResolveCategoryFileOps, static () => AppStrings.Shortcut_Title_FileSelectByPattern, static () => AppStrings.Shortcut_Desc_FileSelectByPattern, ShortcutScope.WorkspaceOnly, "Ctrl+G", null),
		new(ShortcutActionIds.FileProperties, ResolveCategoryFileOps, static () => AppStrings.Shortcut_Title_FileProperties, static () => AppStrings.Shortcut_Desc_FileProperties, ShortcutScope.WorkspaceOnly, "Alt+Enter", null),
		new(ShortcutActionIds.FileOpenWith, ResolveCategoryFileOps, static () => AppStrings.Shortcut_Title_FileOpenWith, static () => AppStrings.Shortcut_Desc_FileOpenWith, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.FileRevealInExplorer, ResolveCategoryFileOps, static () => AppStrings.Shortcut_Title_FileRevealInExplorer, static () => AppStrings.Shortcut_Desc_FileRevealInExplorer, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.FileOpenInNewTab, ResolveCategoryFileOps, static () => AppStrings.Shortcut_Title_FileOpenInNewTab, static () => AppStrings.Shortcut_Desc_FileOpenInNewTab, ShortcutScope.WorkspaceOnly, null, null),

		// 4. 路径与剪贴板扩展
		new(ShortcutActionIds.PathCopySelected, ResolveCategoryPathClipboard, static () => AppStrings.Shortcut_Title_PathCopySelected, static () => AppStrings.Shortcut_Desc_PathCopySelected, ShortcutScope.WorkspaceOnly, "Ctrl+Shift+C", null),
		new(ShortcutActionIds.PathCopyCurrentDir, ResolveCategoryPathClipboard, static () => AppStrings.Shortcut_Title_PathCopyCurrentDir, static () => AppStrings.Shortcut_Desc_PathCopyCurrentDir, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.PathCopyForwardSlash, ResolveCategoryPathClipboard, static () => AppStrings.Shortcut_Title_PathCopyForwardSlash, static () => AppStrings.Shortcut_Desc_PathCopyForwardSlash, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.PathCopyNameOnly, ResolveCategoryPathClipboard, static () => AppStrings.Shortcut_Title_PathCopyNameOnly, static () => AppStrings.Shortcut_Desc_PathCopyNameOnly, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.PathCopyStemOnly, ResolveCategoryPathClipboard, static () => AppStrings.Shortcut_Title_PathCopyStemOnly, static () => AppStrings.Shortcut_Desc_PathCopyStemOnly, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.PathCopyParentDir, ResolveCategoryPathClipboard, static () => AppStrings.Shortcut_Title_PathCopyParentDir, static () => AppStrings.Shortcut_Desc_PathCopyParentDir, ShortcutScope.WorkspaceOnly, null, null),

		// 5. 视图、排序、分组与展开视图
		new(ShortcutActionIds.ViewDetails, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewDetails, static () => AppStrings.Shortcut_Desc_ViewDetails, ShortcutScope.WorkspaceOnly, "Ctrl+Shift+1", null),
		new(ShortcutActionIds.ViewThumbnails, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewThumbnails, static () => AppStrings.Shortcut_Desc_ViewThumbnails, ShortcutScope.WorkspaceOnly, "Ctrl+Shift+2", null),
		new(ShortcutActionIds.ViewWaterfall, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewWaterfall, static () => AppStrings.Shortcut_Desc_ViewWaterfall, ShortcutScope.WorkspaceOnly, "Ctrl+Shift+3", null),
		new(ShortcutActionIds.ViewWaterfallToggleOrientation, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewWaterfallToggleOrientation, static () => AppStrings.Shortcut_Desc_ViewWaterfallToggleOrientation, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewCycleMode, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewCycleMode, static () => AppStrings.Shortcut_Desc_ViewCycleMode, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewBranchToggle, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewBranchToggle, static () => AppStrings.Shortcut_Desc_ViewBranchToggle, ShortcutScope.WorkspaceOnly, "Ctrl+B", "Alt+4"),
		new(ShortcutActionIds.ViewToggleSidebar, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewToggleSidebar, static () => AppStrings.Shortcut_Desc_ViewToggleSidebar, ShortcutScope.Global, "F8", null),
		new(ShortcutActionIds.ViewBranchToggleFolders, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewBranchToggleFolders, static () => AppStrings.Shortcut_Desc_ViewBranchToggleFolders, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewBranchCycleDepth, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewBranchCycleDepth, static () => AppStrings.Shortcut_Desc_ViewBranchCycleDepth, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewBranchToggleArchives, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewBranchToggleArchives, static () => AppStrings.Shortcut_Desc_ViewBranchToggleArchives, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewSortName, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewSortName, static () => AppStrings.Shortcut_Desc_ViewSortName, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewSortModified, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewSortModified, static () => AppStrings.Shortcut_Desc_ViewSortModified, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewSortSize, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewSortSize, static () => AppStrings.Shortcut_Desc_ViewSortSize, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewSortType, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewSortType, static () => AppStrings.Shortcut_Desc_ViewSortType, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewGroupNone, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewGroupNone, static () => AppStrings.Shortcut_Desc_ViewGroupNone, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewGroupModified, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewGroupModified, static () => AppStrings.Shortcut_Desc_ViewGroupModified, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewGroupType, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewGroupType, static () => AppStrings.Shortcut_Desc_ViewGroupType, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewGroupSize, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewGroupSize, static () => AppStrings.Shortcut_Desc_ViewGroupSize, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewGroupParentDir, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewGroupParentDir, static () => AppStrings.Shortcut_Desc_ViewGroupParentDir, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewGroupsCollapseAll, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewGroupsCollapseAll, static () => AppStrings.Shortcut_Desc_ViewGroupsCollapseAll, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewGroupsExpandAll, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewGroupsExpandAll, static () => AppStrings.Shortcut_Desc_ViewGroupsExpandAll, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewZoomIn, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewZoomIn, static () => AppStrings.Shortcut_Desc_ViewZoomIn, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewZoomOut, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewZoomOut, static () => AppStrings.Shortcut_Desc_ViewZoomOut, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewThumbSlot1, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewThumbSlot1, static () => AppStrings.Shortcut_Desc_ViewThumbSlot1, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewThumbSlot2, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewThumbSlot2, static () => AppStrings.Shortcut_Desc_ViewThumbSlot2, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewThumbSlot3, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewThumbSlot3, static () => AppStrings.Shortcut_Desc_ViewThumbSlot3, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewThumbCycleStretch, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewThumbCycleStretch, static () => AppStrings.Shortcut_Desc_ViewThumbCycleStretch, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ViewSaveFolderRule, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewSaveFolderRule, static () => AppStrings.Shortcut_Desc_ViewSaveFolderRule, ShortcutScope.WorkspaceOnly, "Ctrl+Shift+V", null),
		new(ShortcutActionIds.ViewRevertFolderRule, ResolveCategoryViewBranch, static () => AppStrings.Shortcut_Title_ViewRevertFolderRule, static () => AppStrings.Shortcut_Desc_ViewRevertFolderRule, ShortcutScope.WorkspaceOnly, null, null),

		// 6. 预览、筛选与搜索
		new(ShortcutActionIds.PreviewToggle, ResolveCategoryPreviewSearch, static () => AppStrings.Shortcut_Title_PreviewToggle, static () => AppStrings.Shortcut_Desc_PreviewToggle, ShortcutScope.Global, "F3", "Alt+P"),
		new(ShortcutActionIds.PreviewToggleDock, ResolveCategoryPreviewSearch, static () => AppStrings.Shortcut_Title_PreviewToggleDock, static () => AppStrings.Shortcut_Desc_PreviewToggleDock, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.PreviewQuickLook, ResolveCategoryPreviewSearch, static () => AppStrings.Shortcut_Title_PreviewQuickLook, static () => AppStrings.Shortcut_Desc_PreviewQuickLook, ShortcutScope.WorkspaceOnly, "Space", null),
		new(ShortcutActionIds.SearchLiveFilter, ResolveCategoryPreviewSearch, static () => AppStrings.Shortcut_Title_SearchLiveFilter, static () => AppStrings.Shortcut_Desc_SearchLiveFilter, ShortcutScope.Global, "Ctrl+Shift+F", null),
		new(ShortcutActionIds.SearchRecursive, ResolveCategoryPreviewSearch, static () => AppStrings.Shortcut_Title_SearchRecursive, static () => AppStrings.Shortcut_Desc_SearchRecursive, ShortcutScope.Global, "Ctrl+F", null),
		new(ShortcutActionIds.SearchNewTab, ResolveCategoryPreviewSearch, static () => AppStrings.Shortcut_Title_SearchNewTab, static () => AppStrings.Shortcut_Desc_SearchNewTab, ShortcutScope.Global, "Ctrl+Alt+F", null),
		new(ShortcutActionIds.SearchDetachToNewTab, ResolveCategoryPreviewSearch, static () => AppStrings.Shortcut_Title_SearchDetachToNewTab, static () => AppStrings.Shortcut_Desc_SearchDetachToNewTab, ShortcutScope.Global, null, null),
		new(ShortcutActionIds.SearchClear, ResolveCategoryPreviewSearch, static () => AppStrings.Shortcut_Title_SearchClear, static () => AppStrings.Shortcut_Desc_SearchClear, ShortcutScope.WorkspaceOnly, null, null),

		// 7. 工具、外观与诊断
		new(ShortcutActionIds.ToolsCalcFolderSizes, ResolveCategoryToolsAppearance, static () => AppStrings.Shortcut_Title_ToolsCalcFolderSizes, static () => AppStrings.Shortcut_Desc_ToolsCalcFolderSizes, ShortcutScope.Global, "Shift+F5", null),
		new(ShortcutActionIds.ToolsCalcHashes, ResolveCategoryToolsAppearance, static () => AppStrings.Shortcut_Title_ToolsCalcHashes, static () => AppStrings.Shortcut_Desc_ToolsCalcHashes, ShortcutScope.WorkspaceOnly, "Ctrl+Shift+H", null),
		new(ShortcutActionIds.ToolsCompareSelected, ResolveCategoryToolsAppearance, static () => AppStrings.Shortcut_Title_ToolsCompareSelected, static () => AppStrings.Shortcut_Desc_ToolsCompareSelected, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ToolsStorageAnalysis, ResolveCategoryToolsAppearance, static () => AppStrings.Shortcut_Title_ToolsStorageAnalysis, static () => AppStrings.Shortcut_Desc_ToolsStorageAnalysis, ShortcutScope.WorkspaceOnly, "Ctrl+Shift+D", null),
		new(ShortcutActionIds.ToolsOpenGitWorkbench, ResolveCategoryToolsAppearance, static () => AppStrings.Shortcut_Title_ToolsOpenGitWorkbench, static () => AppStrings.Shortcut_Desc_ToolsOpenGitWorkbench, ShortcutScope.Global, "Ctrl+Shift+G", null),
		new(ShortcutActionIds.ToolsToggleCustomHide, ResolveCategoryToolsAppearance, static () => AppStrings.Shortcut_Title_ToolsToggleCustomHide, static () => AppStrings.Shortcut_Desc_ToolsToggleCustomHide, ShortcutScope.WorkspaceOnly, "Ctrl+Shift+B", null),
		new(ShortcutActionIds.ToolsToggleHidden, ResolveCategoryToolsAppearance, static () => AppStrings.Shortcut_Title_ToolsToggleHidden, static () => AppStrings.Shortcut_Desc_ToolsToggleHidden, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ToolsOpenTerminal, ResolveCategoryToolsAppearance, static () => AppStrings.Shortcut_Title_ToolsOpenTerminal, static () => AppStrings.Shortcut_Desc_ToolsOpenTerminal, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ToolsToggleQuickAccessPin, ResolveCategoryToolsAppearance, static () => AppStrings.Shortcut_Title_ToolsToggleQuickAccessPin, static () => AppStrings.Shortcut_Desc_ToolsToggleQuickAccessPin, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ToolsClearTreeRecentLocations, ResolveCategoryToolsAppearance, static () => AppStrings.Shortcut_Title_ToolsClearTreeRecentLocations, static () => AppStrings.Shortcut_Desc_ToolsClearTreeRecentLocations, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ToolsCycleTheme, ResolveCategoryToolsAppearance, static () => AppStrings.Shortcut_Title_ToolsCycleTheme, static () => AppStrings.Shortcut_Desc_ToolsCycleTheme, ShortcutScope.WorkspaceOnly, null, null),
		new(ShortcutActionIds.ToolsOpenSettings, ResolveCategoryToolsAppearance, static () => AppStrings.Shortcut_Title_ToolsOpenSettings, static () => AppStrings.Shortcut_Desc_ToolsOpenSettings, ShortcutScope.Global, "Ctrl+,", null),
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
