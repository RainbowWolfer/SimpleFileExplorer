namespace SimpleFileExplorer.Shared;

/// <summary>
/// 文本输入长度上限。XAML 的 <c>MaxLength</c> 必须引用这些常量，禁止写裸数字。
/// </summary>
public static class InputLimits {
	/// <summary>
	/// 会作为常规短路径片段或别名的输入。
	/// </summary>
	public const int Path = 100;

	/// <summary>
	/// 单个 NTFS 文件名或文件夹名上限（255 字符）。
	/// </summary>
	public const int FileName = 255;

	/// <summary>
	/// 地址栏完整路径或 URI 输入上限（兼容 Windows 扩展长路径）。
	/// </summary>
	public const int FullPath = 4096;

	/// <summary>
	/// 过滤框与搜索关键词输入上限。
	/// </summary>
	public const int SearchQuery = 512;

	/// <summary>
	/// 名称、描述、显示文本等非路径用途。
	/// </summary>
	public const int Text = 250;
}
