using System;

namespace SimpleFileExplorer.Framework.Enums;

/// <summary>
/// 全局日志输出详细度阈值配置。
/// </summary>
public enum AppLogVerbosity : byte {
	Off = 0,
	WarnAndError = 1,
	Info = 2,
	Debug = 3,
	Trace = 4,
}

/// <summary>
/// 单条日志事件的严重级别（数值越小越严重，便于 O(1) 阈值比较）。
/// </summary>
public enum AppLogSeverity : byte {
	Fatal = 1,
	Error = 2,
	Warn = 3,
	Info = 4,
	Debug = 5,
	Trace = 6,
}

/// <summary>
/// 可独立勾选的八大业务子系统日志分类。
/// </summary>
[Flags]
public enum AppLogCategory : uint {
	None = 0u,
	Lifecycle = 1u << 0,
	Navigation = 1u << 1,
	FileSystem = 1u << 2,
	FileOps = 1u << 3,
	Archive = 1u << 4,
	Preview = 1u << 5,
	NtfsAndMeta = 1u << 6,
	UiAndInput = 1u << 7,

	CoreDefault = Lifecycle | FileSystem | FileOps | Archive,
	All = Lifecycle | Navigation | FileSystem | FileOps | Archive | Preview | NtfsAndMeta | UiAndInput,
}
