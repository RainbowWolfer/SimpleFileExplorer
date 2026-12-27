using System;
using System.Globalization;
using System.Windows.Data;

namespace SimpleFileExplorer.Framework.Converters;

/// <summary>
/// 防止 WPF 原生 <see cref="System.Windows.Controls.Primitives.Track"/> 在超长列表或超宽表格下
/// 将滑块长度压缩到极小值（如 8.5px）并裁剪掉 Thumb 的 MinHeight/MinWidth 下半截圆角。
/// 通过反算最小有效 ViewportSize，让 Track 原生按精确线性密度分配 >= MinThumbLength 的滑块槽位。
/// </summary>
public sealed class ScrollBarMinThumbViewportConverter : IMultiValueConverter {
	public double MinThumbLength { get; set; } = 28.0;

	public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) {
		if (values is null || values.Length < 4) {
			return double.NaN;
		}

		if (values[0] is not double viewport
			|| values[1] is not double minimum
			|| values[2] is not double maximum
			|| values[3] is not double trackLength) {
			return double.NaN;
		}

		if (double.IsNaN(viewport) || double.IsInfinity(viewport) || viewport < 0.0) {
			return viewport;
		}

		double range = maximum - minimum;
		if (double.IsNaN(range) || double.IsInfinity(range) || range <= 0.0
			|| double.IsNaN(trackLength) || double.IsInfinity(trackLength) || trackLength <= 0.0) {
			return viewport;
		}

		double minThumb = Math.Clamp(MinThumbLength, 0.0, trackLength * 0.5);
		if (minThumb <= 0.0) {
			return viewport;
		}

		double denominator = trackLength - minThumb;
		if (denominator <= 0.0) {
			return viewport;
		}

		double minViewport = range * (minThumb / denominator);
		return Math.Max(viewport, minViewport);
	}

	public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) {
		throw new NotSupportedException();
	}
}
