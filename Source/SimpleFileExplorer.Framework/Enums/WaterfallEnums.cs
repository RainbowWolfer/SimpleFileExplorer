namespace SimpleFileExplorer.Framework.Enums;

/// <summary>
/// 瀑布流视图排版方向：
/// <see cref="Horizontal"/> 为横向等高齐边画廊（Justified Gallery），
/// <see cref="Vertical"/> 为纵向等宽错落瀑布（Column Masonry）。
/// </summary>
public enum WaterfallOrientation : byte {
	Horizontal = 0,
	Vertical = 1,
}

/// <summary>
/// 瀑布流视图卡片文件名展示方式：
/// <see cref="HoverOverlay"/> 为纯图悬浮名（悬停或选中时底部浮现），
/// <see cref="AlwaysBottom"/> 为卡片底部常驻单行文件名。
/// </summary>
public enum WaterfallLabelMode : byte {
	HoverOverlay = 0,
	AlwaysBottom = 1,
}

/// <summary>
/// 瀑布流视图内动图（GIF / 动态 WebP）与视频的动态播放策略。
/// </summary>
public enum WaterfallMediaPlaybackMode : byte {
	Off = 0,
	Hover = 1,
	AutoPlayVisible = 2,
}

public static class WaterfallViewLimits {
	public const int MinBaseSize = 96;
	public const int MaxBaseSize = 420;
	public const int DefaultBaseSize = 200;

	public static int ClampBaseSize(int value) {
		if (value <= 0) {
			return DefaultBaseSize;
		}
		return System.Math.Clamp(value, MinBaseSize, MaxBaseSize);
	}
}
