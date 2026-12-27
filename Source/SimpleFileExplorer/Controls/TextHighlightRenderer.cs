using SimpleFileExplorer.Framework.FileSystem;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace SimpleFileExplorer.Controls;

/// <summary>
/// 基于 <see cref="FormattedText.BuildHighlightGeometry"/> 的精准字符级高亮绘制器，同时兼容单行省略与多行居中换行文本。
/// </summary>
internal static class TextHighlightRenderer {
	public static void DrawFormattedTextWithHighlight(
		DrawingContext dc,
		FormattedText ft,
		Point origin,
		int textLength,
		TextHighlightSpan span,
		Brush highlightBackground,
		Brush highlightForeground,
		double cornerRadius = 2.0
	) {
		DrawSingleSpan(dc, ft, origin, textLength, span, highlightBackground, highlightForeground, cornerRadius);
		dc.DrawText(ft, origin);
	}

	public static void DrawFormattedTextWithHighlights(
		DrawingContext dc,
		FormattedText ft,
		Point origin,
		int textLength,
		IReadOnlyList<TextHighlightSpan> spans,
		Brush highlightBackground,
		Brush highlightForeground,
		double cornerRadius = 2.0
	) {
		for (int i = 0; i < spans.Count; i++) {
			DrawSingleSpan(dc, ft, origin, textLength, spans[i], highlightBackground, highlightForeground, cornerRadius);
		}
		dc.DrawText(ft, origin);
	}

	private static void DrawSingleSpan(
		DrawingContext dc,
		FormattedText ft,
		Point origin,
		int textLength,
		TextHighlightSpan span,
		Brush highlightBackground,
		Brush highlightForeground,
		double cornerRadius
	) {
		if (textLength <= 0 || span.Length <= 0 || span.Start >= textLength) {
			return;
		}

		int start = span.Start < 0 ? 0 : span.Start;
		int maxLen = textLength - start;
		int len = span.Length > maxLen ? maxLen : span.Length;
		if (len <= 0) {
			return;
		}

		Geometry? geom = ft.BuildHighlightGeometry(origin, start, len);
		if (geom is not null && !geom.IsEmpty()) {
			Rect bounds = geom.Bounds;
			bool isSingleLineBox = ft.MaxLineCount == 1 || bounds.Height <= ft.Height * 0.72;
			if (isSingleLineBox && bounds.Width > 0.0 && bounds.Height > 0.0) {
				Rect padded = new(bounds.X - 0.5, bounds.Y, bounds.Width + 1.0, bounds.Height);
				dc.DrawRoundedRectangle(highlightBackground, null, padded, cornerRadius, cornerRadius);
			} else {
				dc.DrawGeometry(highlightBackground, null, geom);
			}
		}

		ft.SetForegroundBrush(highlightForeground, start, len);
	}
}
