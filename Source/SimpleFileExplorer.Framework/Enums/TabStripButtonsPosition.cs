namespace SimpleFileExplorer.Framework.Enums;

/// <summary>
/// 标签栏「新建 (+)」与「标签切换 (v)」按钮的停靠位置。
/// </summary>
public enum TabStripButtonsPosition : byte {
	/// <summary>
	/// 固定停靠在标签栏最右侧（位于视图控制按钮组之前）。
	/// </summary>
	FixedRight = 0,

	/// <summary>
	/// 紧跟最后一个标签页右侧；当标签页超出可视宽度时自动吸附到右侧边缘并开启横向滚动。
	/// </summary>
	AfterLastTab = 1,
}
