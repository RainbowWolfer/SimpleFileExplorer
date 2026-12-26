using System.Windows.Media;

namespace SimpleFileExplorer.Framework.Enums;

/// <summary>
/// 文件夹直接子项结构态（由后台 <c>FindFirstFileExW</c> 微秒级探测或已缓存大小推导）。
/// </summary>
public enum FolderStructureState : byte {
	Unknown = 0,
	HasSubfolders = 1,
	LeafWithFiles = 2,
	Empty = 3,
}

/// <summary>
/// 单条目经过颜色过滤器有序规则列表匹配后的最终预冻结画刷样式。
/// </summary>
public readonly record struct ResolvedColorFilterStyle(
	bool IsMatched,
	SolidColorBrush? ForegroundBrush,
	SolidColorBrush? BackgroundBrush,
	bool IsBold
) {
	public static ResolvedColorFilterStyle None => default;
}
