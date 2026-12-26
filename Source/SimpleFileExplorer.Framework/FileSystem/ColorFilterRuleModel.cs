using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Media;

namespace SimpleFileExplorer.Framework.FileSystem;

/// <summary>
/// 单条可持久化、可自由排序的颜色过滤器规则定义。
/// </summary>
public sealed class ColorFilterRuleModel {
	public bool IsEnabled { get; set; } = true;

	public string Expression { get; set; } = string.Empty;

	public string? TextColorHex { get; set; }

	public string? BackColorHex { get; set; }

	public bool IsBold { get; set; }

	public ColorFilterRuleModel Clone() {
		return new ColorFilterRuleModel {
			IsEnabled = IsEnabled,
			Expression = Expression,
			TextColorHex = TextColorHex,
			BackColorHex = BackColorHex,
			IsBold = IsBold,
		};
	}

	public static List<ColorFilterRuleModel> CreateDefaultRules() {
		return [
			new ColorFilterRuleModel {
				IsEnabled = true,
				Expression = "pathlen:>=260 // 超长路径 (>= 260 字符)",
				TextColorHex = "#FFFFFF",
				BackColorHex = "#D94235",
				IsBold = false,
			},
			new ColorFilterRuleModel {
				IsEnabled = true,
				Expression = "attr:reparse // 符号链接与目录联接 (Junction / Symlink)",
				TextColorHex = "#D946EF",
				BackColorHex = null,
				IsBold = false,
			},
			new ColorFilterRuleModel {
				IsEnabled = true,
				Expression = "attr:system // 系统属性项目",
				TextColorHex = "#EF4444",
				BackColorHex = null,
				IsBold = false,
			},
			new ColorFilterRuleModel {
				IsEnabled = true,
				Expression = "attr:encrypted // EFS 加密项目",
				TextColorHex = "#22C55E",
				BackColorHex = null,
				IsBold = false,
			},
			new ColorFilterRuleModel {
				IsEnabled = true,
				Expression = "attr:compressed // NTFS 压缩项目",
				TextColorHex = "#3B82F6",
				BackColorHex = null,
				IsBold = false,
			},
			new ColorFilterRuleModel {
				IsEnabled = false,
				Expression = "modified:<=30m // 最近 30 分钟内修改",
				TextColorHex = "#FEF08A",
				BackColorHex = "#5C9E1B",
				IsBold = false,
			},
			new ColorFilterRuleModel {
				IsEnabled = false,
				Expression = "modified:today // 今日修改",
				TextColorHex = "#FFFFFF",
				BackColorHex = "#65A30D",
				IsBold = false,
			},
			new ColorFilterRuleModel {
				IsEnabled = false,
				Expression = "type:dir // 所有文件夹统一样式",
				TextColorHex = "#64748B",
				BackColorHex = null,
				IsBold = false,
			},
			new ColorFilterRuleModel {
				IsEnabled = true,
				Expression = "size:0 // 0 字节空文件",
				TextColorHex = "#38BDF8",
				BackColorHex = null,
				IsBold = false,
			},
			new ColorFilterRuleModel {
				IsEnabled = true,
				Expression = "folder:empty // 空文件夹",
				TextColorHex = "#A1A8B5",
				BackColorHex = null,
				IsBold = true,
			},
			new ColorFilterRuleModel {
				IsEnabled = true,
				Expression = "folder:leaf // 无子目录的叶子文件夹",
				TextColorHex = "#5B8DEF",
				BackColorHex = null,
				IsBold = false,
			},
			new ColorFilterRuleModel {
				IsEnabled = true,
				Expression = "*.exe; *.bat; *.cmd; *.ps1; *.msi // 可执行程序与脚本",
				TextColorHex = "#E07E8D",
				BackColorHex = null,
				IsBold = false,
			},
			new ColorFilterRuleModel {
				IsEnabled = true,
				Expression = "*.htm; *.html; *.php // 网页文档",
				TextColorHex = "#4A90E2",
				BackColorHex = null,
				IsBold = false,
			},
			new ColorFilterRuleModel {
				IsEnabled = true,
				Expression = "*.txt; *.ini; *.cfg; *.log // 纯文本与配置日志",
				TextColorHex = "#38A050",
				BackColorHex = null,
				IsBold = false,
			},
			new ColorFilterRuleModel {
				IsEnabled = true,
				Expression = "*.png; *.jpg; *.jpeg; *.gif; *.bmp; *.webp; *.svg; *.ico // 图像素材",
				TextColorHex = "#B84B8C",
				BackColorHex = null,
				IsBold = false,
			},
			new ColorFilterRuleModel {
				IsEnabled = true,
				Expression = "*.zip; *.rar; *.7z; *.tar; *.gz; *.nupkg // 压缩归档包",
				TextColorHex = "#DF7A1E",
				BackColorHex = null,
				IsBold = false,
			},
			new ColorFilterRuleModel {
				IsEnabled = true,
				Expression = "*.dll; *.ocx; *.sys // 动态链接库与驱动",
				TextColorHex = "#A855F7",
				BackColorHex = null,
				IsBold = false,
			},
			new ColorFilterRuleModel {
				IsEnabled = true,
				Expression = "*.mp3; *.wav; *.flac; *.mp4; *.mkv; *.webm // 音频与视频",
				TextColorHex = "#F97316",
				BackColorHex = null,
				IsBold = false,
			},
		];
	}
}

public static class ColorHexHelper {
	public static bool TryParseHexColor(string? raw, out Color color) {
		color = default;
		if (string.IsNullOrWhiteSpace(raw)) {
			return false;
		}

		ReadOnlySpan<char> span = raw.AsSpan().Trim();
		if (span.Length > 0 && span[0] == '#') {
			span = span[1..];
		}

		if (span.Length == 6
			&& uint.TryParse(span, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb)) {
			byte r = (byte)((rgb >> 16) & 0xFF);
			byte g = (byte)((rgb >> 8) & 0xFF);
			byte b = (byte)(rgb & 0xFF);
			color = Color.FromRgb(r, g, b);
			return true;
		}

		if (span.Length == 8
			&& uint.TryParse(span, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint argb)) {
			byte a = (byte)((argb >> 24) & 0xFF);
			byte r = (byte)((argb >> 16) & 0xFF);
			byte g = (byte)((argb >> 8) & 0xFF);
			byte b = (byte)(argb & 0xFF);
			color = Color.FromArgb(a, r, g, b);
			return true;
		}

		return false;
	}

	public static string ToHexRgb(Color color) {
		return $"#{color.R:X2}{color.G:X2}{color.B:X2}";
	}

	/// <summary>
	/// 当无背景胶囊的纯文本颜色在当前深色/浅色底板上亮度过近时，保持原色相与饱和度，自动微调 HSL 明度保证清晰可读。
	/// </summary>
	public static Color EnsureReadableOnThemeSurface(Color textColor, bool isDarkSurface) {
		RgbToHsl(textColor, out double h, out double s, out double l);
		if (isDarkSurface) {
			// 深色背景（L ~ 0.10）：若文字明度低于 0.52（如深蓝 #0000FF / 深紫 #7800F0），自动提亮至 >= 0.58
			if (l < 0.54) {
				return HslToRgb(h, Math.Min(1.0, Math.Max(s, 0.45)), Math.Max(0.58, l + 0.24));
			}
		} else {
			// 浅色背景（L ~ 0.98）：若文字明度高于 0.46（如亮青 #38BDF8 / 亮黄 #FEF08A），自动压深至 <= 0.40
			if (l > 0.46) {
				return HslToRgb(h, Math.Min(1.0, s * 1.05), Math.Min(0.40, l * 0.62));
			}
		}
		return textColor;
	}

	public static void RgbToHsl(Color c, out double h, out double s, out double l) {
		double r = c.R / 255.0;
		double g = c.G / 255.0;
		double b = c.B / 255.0;

		double max = Math.Max(r, Math.Max(g, b));
		double min = Math.Min(r, Math.Min(g, b));
		l = (max + min) * 0.5;

		if (Math.Abs(max - min) < 1e-6) {
			h = 0.0;
			s = 0.0;
			return;
		}

		double d = max - min;
		s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);

		if (Math.Abs(max - r) < 1e-6) {
			h = ((g - b) / d) + (g < b ? 6.0 : 0.0);
		} else if (Math.Abs(max - g) < 1e-6) {
			h = ((b - r) / d) + 2.0;
		} else {
			h = ((r - g) / d) + 4.0;
		}
		h /= 6.0;
	}

	public static Color HslToRgb(double h, double s, double l) {
		h = ((h % 1.0) + 1.0) % 1.0;
		s = Math.Clamp(s, 0.0, 1.0);
		l = Math.Clamp(l, 0.0, 1.0);

		if (s < 1e-6) {
			byte gray = (byte)Math.Clamp(Math.Round(l * 255.0), 0.0, 255.0);
			return Color.FromRgb(gray, gray, gray);
		}

		double q = l < 0.5 ? l * (1.0 + s) : (l + s) - (l * s);
		double p = (2.0 * l) - q;

		byte r = (byte)Math.Clamp(Math.Round(HueToRgb(p, q, h + (1.0 / 3.0)) * 255.0), 0.0, 255.0);
		byte g = (byte)Math.Clamp(Math.Round(HueToRgb(p, q, h) * 255.0), 0.0, 255.0);
		byte b = (byte)Math.Clamp(Math.Round(HueToRgb(p, q, h - (1.0 / 3.0)) * 255.0), 0.0, 255.0);
		return Color.FromRgb(r, g, b);
	}

	private static double HueToRgb(double p, double q, double t) {
		if (t < 0.0) {
			t += 1.0;
		}
		if (t > 1.0) {
			t -= 1.0;
		}
		if (t < (1.0 / 6.0)) {
			return p + ((q - p) * 6.0 * t);
		}
		if (t < 0.5) {
			return q;
		}
		if (t < (2.0 / 3.0)) {
			return p + ((q - p) * ((2.0 / 3.0) - t) * 6.0);
		}
		return p;
	}

	public static void RgbToHsv(Color c, out double hDeg, out double s, out double v) {
		double r = c.R / 255.0;
		double g = c.G / 255.0;
		double b = c.B / 255.0;

		double max = Math.Max(r, Math.Max(g, b));
		double min = Math.Min(r, Math.Min(g, b));
		double d = max - min;

		v = max;
		s = max < 1e-6 ? 0.0 : (d / max);

		if (d < 1e-6) {
			hDeg = 0.0;
			return;
		}

		double h;
		if (Math.Abs(max - r) < 1e-6) {
			h = ((g - b) / d) % 6.0;
		} else if (Math.Abs(max - g) < 1e-6) {
			h = ((b - r) / d) + 2.0;
		} else {
			h = ((r - g) / d) + 4.0;
		}

		hDeg = h * 60.0;
		if (hDeg < 0.0) {
			hDeg += 360.0;
		}
	}

	public static Color HsvToRgb(double hDeg, double s, double v) {
		hDeg = ((hDeg % 360.0) + 360.0) % 360.0;
		s = Math.Clamp(s, 0.0, 1.0);
		v = Math.Clamp(v, 0.0, 1.0);

		double c = v * s;
		double x = c * (1.0 - Math.Abs(((hDeg / 60.0) % 2.0) - 1.0));
		double m = v - c;

		double r1;
		double g1;
		double b1;
		if (hDeg < 60.0) {
			(r1, g1, b1) = (c, x, 0.0);
		} else if (hDeg < 120.0) {
			(r1, g1, b1) = (x, c, 0.0);
		} else if (hDeg < 180.0) {
			(r1, g1, b1) = (0.0, c, x);
		} else if (hDeg < 240.0) {
			(r1, g1, b1) = (0.0, x, c);
		} else if (hDeg < 300.0) {
			(r1, g1, b1) = (x, 0.0, c);
		} else {
			(r1, g1, b1) = (c, 0.0, x);
		}

		byte r = (byte)Math.Clamp(Math.Round((r1 + m) * 255.0), 0.0, 255.0);
		byte g = (byte)Math.Clamp(Math.Round((g1 + m) * 255.0), 0.0, 255.0);
		byte b = (byte)Math.Clamp(Math.Round((b1 + m) * 255.0), 0.0, 255.0);
		return Color.FromRgb(r, g, b);
	}
}
