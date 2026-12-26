namespace SimpleFileExplorer.Framework.Enums;

/// <summary>
/// 左侧目录树当前激活路径追踪引导线样式（致敬 XYplorer 路径树参考线）。
/// </summary>
public enum TreePathLineStyle : byte {
	None = 0,
	Magenta = 1,
	AccentBlue = 2,
}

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
/// 文件名语义着色分类（对应 <c>ColorFilterNameOnly=1</c>，仅作用于“名称”列文本以保持表格克制清爽）。
/// </summary>
public enum FileNameColorKind : byte {
	Default = 0,
	OverlongPath = 1,
	ReparsePoint = 2,
	EncryptedItem = 3,
	SystemItem = 4,
	ModifiedLast30Minutes = 5,
	ModifiedToday = 6,
	EmptyFolder = 7,
	LeafFolderNoSubdirs = 8,
	EmptyZeroByteFile = 9,
	ExecutableOrScript = 10,
	LibraryBinary = 11,
	ArchivePackage = 12,
	ImageAsset = 13,
	AudioVideo = 14,
	TextOrConfig = 15,
	WebMarkup = 16,
}

public readonly record struct FileNameVisualStyle(
	FileNameColorKind ColorKind,
	bool IsBold = false
) {
	public static FileNameVisualStyle Default => new(FileNameColorKind.Default, IsBold: false);
}
