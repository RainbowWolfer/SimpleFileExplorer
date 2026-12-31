namespace SimpleFileExplorer.Framework.Enums;

/// <summary>
/// 底部状态栏的横向跨度模式。
/// </summary>
public enum StatusBarSpanMode : byte {
	/// <summary>
	/// 全宽：底部状态栏横跨左侧目录树与右侧工作区。
	/// </summary>
	FullWidth = 0,

	/// <summary>
	/// 仅右侧工作区：左侧目录树向下通底，状态栏仅显示在右侧工作区底部。
	/// </summary>
	WorkspaceOnly = 1,
}
