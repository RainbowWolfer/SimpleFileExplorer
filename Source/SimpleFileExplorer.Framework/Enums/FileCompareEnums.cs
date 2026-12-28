namespace SimpleFileExplorer.Framework.Enums;

/// <summary>选中两项执行对比时的首选方式。</summary>
public enum FileCompareMode {
	BuiltIn = 0,
	ExternalTool = 1,
}

/// <summary>外部对比工具预设。</summary>
public enum ExternalCompareToolPreset {
	AutoDetect = 0,
	VsCode = 1,
	WinMerge = 2,
	BeyondCompare = 3,
	Custom = 4,
}
