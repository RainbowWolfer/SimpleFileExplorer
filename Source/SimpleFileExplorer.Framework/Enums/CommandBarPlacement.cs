namespace SimpleFileExplorer.Framework.Enums;

/// <summary>
/// 顶部命令工具栏的停靠布局位置。
/// </summary>
public enum CommandBarPlacement : byte {
	/// <summary>
	/// 全宽顶栏：命令工具栏贴窗口最左跨过目录树与工作区，目录树位于工具栏下方。
	/// </summary>
	FullWidth = 0,

	/// <summary>
	/// 工作区顶部：左侧目录树向上通顶贴齐标题栏下沿，命令工具栏位于右侧工作区顶部、标签栏上方。
	/// </summary>
	WorkspaceTop = 1,

	/// <summary>
	/// 标签栏下方：左侧目录树向上通顶贴齐标题栏下沿，右侧依次排布标签栏、命令工具栏与地址栏。
	/// </summary>
	BelowTabStrip = 2,
}
