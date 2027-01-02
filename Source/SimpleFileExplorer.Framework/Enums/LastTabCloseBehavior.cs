namespace SimpleFileExplorer.Framework.Enums;

/// <summary>
/// 关闭最后一个未锁定标签页时的行为策略。
/// </summary>
public enum LastTabCloseBehavior : byte {
	/// <summary>保留最后一个标签页并重置回「此电脑」（默认）。</summary>
	ResetToThisPc = 0,

	/// <summary>关闭当前窗口（若为最后一个窗口则退出程序）。</summary>
	CloseWindow = 1,

	/// <summary>关闭全部标签页并显示欢迎页。</summary>
	ShowWelcomePage = 2,
}
