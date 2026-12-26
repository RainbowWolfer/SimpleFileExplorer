using System.ComponentModel;

namespace SimpleFileExplorer.Framework.Enums;

public enum AppTheme {
	[Description("跟随系统")]
	System = 0,

	[Description("深色")]
	Dark = 1,

	[Description("浅色")]
	Light = 2,
}
