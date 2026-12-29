using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace SimpleFileExplorer.Controls;

/// <summary>
/// 预览面板文本 / 代码 / 十六进制查找高亮绘制层：
/// 位于透明只读 <see cref="TextBox"/> 下方，采用视口二分裁剪仅测量可见行范围内的匹配项，
/// 同时渲染全部可见匹配项与当前活跃匹配项，不依赖 <see cref="TextBox"/> 自身键盘焦点。
/// </summary>
internal sealed class PreviewFindHighlightOverlay : FrameworkElement {
	private static readonly SolidColorBrush FallbackPassiveFill = CreateFrozenBrush(Color.FromArgb(0x59, 0xD9, 0x77, 0x06));
	private static readonly SolidColorBrush FallbackPassiveBorder = CreateFrozenBrush(Color.FromArgb(0x73, 0xF5, 0x9E, 0x0B));
	private static readonly SolidColorBrush FallbackActiveFill = CreateFrozenBrush(Color.FromArgb(0xC2, 0xB4, 0x53, 0x09));
	private static readonly SolidColorBrush FallbackActiveBorder = CreateFrozenBrush(Color.FromRgb(0xFB, 0xBF, 0x24));

	private TextBox? targetTextBox;
	private ScrollViewer? hostScrollViewer;
	private IReadOnlyList<int>? matchOffsets;
	private int matchLength;
	private int activeMatchIndex = -1;
	private bool isFindActive;
	private bool deferredInvalidatePending;

	public PreviewFindHighlightOverlay() {
		IsHitTestVisible = false;
		Focusable = false;
		SnapsToDevicePixels = true;
	}

	public void Attach(TextBox textBox, ScrollViewer scrollViewer) {
		targetTextBox = textBox;
		hostScrollViewer = scrollViewer;
		InvalidateVisual();
	}

	public void UpdateMatches(
		bool findActive,
		IReadOnlyList<int>? offsets,
		int queryLength,
		int currentIndex
	) {
		isFindActive = findActive;
		matchOffsets = offsets;
		matchLength = queryLength;
		activeMatchIndex = currentIndex;
		InvalidateVisual();
	}

	internal IReadOnlyList<Rect> CollectVisibleMatchRects(out List<Rect> activeRects) {
		activeRects = [];
		List<Rect> passiveRects = [];
		CollectVisibleMatchRectsCore(passiveRects, activeRects, scheduleDeferredWhenNotReady: false);
		return passiveRects;
	}

	protected override void OnRender(DrawingContext drawingContext) {
		base.OnRender(drawingContext);

		if (!isFindActive || targetTextBox is null || matchOffsets is null || matchOffsets.Count == 0 || matchLength <= 0) {
			return;
		}

		List<Rect> passiveRects = [];
		List<Rect> activeRects = [];
		CollectVisibleMatchRectsCore(passiveRects, activeRects, scheduleDeferredWhenNotReady: true);
		if (passiveRects.Count == 0 && activeRects.Count == 0) {
			return;
		}

		Brush passiveFill = (TryFindResource("Brush.Highlight.FindMatch.Background") as Brush) ?? FallbackPassiveFill;
		Brush passiveBorder = (TryFindResource("Brush.Highlight.FindMatch.Border") as Brush) ?? FallbackPassiveBorder;
		Brush activeFill = (TryFindResource("Brush.Highlight.FindMatch.ActiveBackground") as Brush) ?? FallbackActiveFill;
		Brush activeBorder = (TryFindResource("Brush.Highlight.FindMatch.ActiveBorder") as Brush) ?? FallbackActiveBorder;

		Pen passivePen = new(passiveBorder, 1.0);
		Pen activePen = new(activeBorder, 1.5);

		foreach (Rect rect in passiveRects) {
			drawingContext.DrawRoundedRectangle(passiveFill, passivePen, rect, 2.0, 2.0);
		}

		foreach (Rect rect in activeRects) {
			Rect inflated = new(
				Math.Max(0.0, rect.X - 1.0),
				Math.Max(0.0, rect.Y - 0.5),
				rect.Width + 2.0,
				rect.Height + 1.0
			);
			drawingContext.DrawRoundedRectangle(activeFill, activePen, inflated, 2.5, 2.5);
		}
	}

	private void CollectVisibleMatchRectsCore(
		List<Rect> passiveRects,
		List<Rect> activeRects,
		bool scheduleDeferredWhenNotReady
	) {
		if (!isFindActive || targetTextBox is null || matchOffsets is null || matchOffsets.Count == 0 || matchLength <= 0) {
			return;
		}

		string text = targetTextBox.Text ?? string.Empty;
		if (text.Length == 0) {
			return;
		}

		Rect probe = SafeGetCharRect(targetTextBox, matchOffsets[0], trailingEdge: false);
		if (probe.IsEmpty) {
			if (scheduleDeferredWhenNotReady) {
				ScheduleDeferredInvalidate();
			}
			return;
		}

		double viewTop;
		double viewBottom;
		if (hostScrollViewer is not null && hostScrollViewer.ViewportHeight > 0.0) {
			viewTop = Math.Max(0.0, hostScrollViewer.VerticalOffset - 48.0);
			viewBottom = hostScrollViewer.VerticalOffset + hostScrollViewer.ViewportHeight + 48.0;
		} else {
			viewTop = 0.0;
			viewBottom = Math.Max(ActualHeight, targetTextBox.ActualHeight) + 48.0;
		}

		int count = matchOffsets.Count;
		int lo = 0;
		int hi = count - 1;
		while (lo < hi) {
			int mid = lo + ((hi - lo) >> 1);
			Rect midRect = SafeGetCharRect(targetTextBox, matchOffsets[mid], trailingEdge: false);
			if (!midRect.IsEmpty && midRect.Bottom < viewTop) {
				lo = mid + 1;
			} else {
				hi = mid;
			}
		}
		lo = Math.Max(0, lo - 1);

		int drawnMatches = 0;
		for (int i = lo; i < count; i++) {
			int startOffset = matchOffsets[i];
			if (startOffset < 0 || startOffset >= text.Length) {
				continue;
			}
			int endExclusive = Math.Min(text.Length, startOffset + matchLength);
			if (endExclusive <= startOffset) {
				continue;
			}

			Rect startRect = SafeGetCharRect(targetTextBox, startOffset, trailingEdge: false);
			if (startRect.IsEmpty) {
				continue;
			}
			if (startRect.Top > viewBottom) {
				break;
			}

			List<Rect> bucket = i == activeMatchIndex ? activeRects : passiveRects;
			AppendMatchLineRects(targetTextBox, text, startOffset, endExclusive, startRect, bucket);

			drawnMatches++;
			if (drawnMatches >= 600) {
				break;
			}
		}
	}

	private static void AppendMatchLineRects(
		TextBox textBox,
		string text,
		int startOffset,
		int endExclusive,
		Rect startRect,
		List<Rect> targetBucket
	) {
		int lastCharIdx = endExclusive - 1;
		while (lastCharIdx > startOffset && (text[lastCharIdx] == '\r' || text[lastCharIdx] == '\n')) {
			lastCharIdx--;
		}

		Rect endRect = SafeGetCharEndRect(textBox, text, lastCharIdx);
		if (!endRect.IsEmpty && Math.Abs(endRect.Top - startRect.Top) <= 2.0 && endRect.Right > startRect.Left) {
			targetBucket.Add(BuildLineMatchRect(startRect, endRect));
			return;
		}

		bool hasSegment = false;
		Rect segStart = default;
		Rect segEnd = default;

		for (int c = startOffset; c <= lastCharIdx; c++) {
			char ch = text[c];
			if (ch == '\r' || ch == '\n') {
				if (hasSegment) {
					targetBucket.Add(BuildLineMatchRect(segStart, segEnd));
					hasSegment = false;
				}
				continue;
			}

			Rect cLead = SafeGetCharRect(textBox, c, trailingEdge: false);
			Rect cEnd = SafeGetCharEndRect(textBox, text, c);
			if (cLead.IsEmpty || cEnd.IsEmpty) {
				continue;
			}

			if (!hasSegment) {
				segStart = cLead;
				segEnd = cEnd;
				hasSegment = true;
			} else if (Math.Abs(cLead.Top - segStart.Top) > 2.0) {
				targetBucket.Add(BuildLineMatchRect(segStart, segEnd));
				segStart = cLead;
				segEnd = cEnd;
			} else {
				segEnd = cEnd;
			}
		}

		if (hasSegment) {
			targetBucket.Add(BuildLineMatchRect(segStart, segEnd));
		}
	}

	private static Rect BuildLineMatchRect(Rect lead, Rect trail) {
		double x = lead.Left;
		double y = Math.Min(lead.Top, trail.Top);
		double width = Math.Max(3.0, trail.Right - lead.Left);
		double height = Math.Max(12.0, Math.Max(lead.Height, trail.Height));
		return new Rect(x, y, width, height);
	}

	private static Rect SafeGetCharEndRect(TextBox textBox, string text, int charIndex) {
		Rect lead = SafeGetCharRect(textBox, charIndex, trailingEdge: false);
		Rect trail = SafeGetCharRect(textBox, charIndex, trailingEdge: true);
		if (!trail.IsEmpty && !lead.IsEmpty && Math.Abs(trail.Top - lead.Top) <= 2.0 && trail.X > lead.X) {
			return trail;
		}

		if (charIndex + 1 < text.Length && text[charIndex + 1] != '\r' && text[charIndex + 1] != '\n') {
			Rect nextLead = SafeGetCharRect(textBox, charIndex + 1, trailingEdge: false);
			if (!nextLead.IsEmpty && !lead.IsEmpty && Math.Abs(nextLead.Top - lead.Top) <= 2.0 && nextLead.X > lead.X) {
				return nextLead;
			}
		}

		if (!lead.IsEmpty) {
			double fallbackAdvance = Math.Max(6.0, textBox.FontSize * 0.6);
			return new Rect(lead.X + fallbackAdvance, lead.Y, 0.0, lead.Height);
		}
		return trail;
	}

	private static Rect SafeGetCharRect(TextBox textBox, int charIndex, bool trailingEdge) {
		try {
			return textBox.GetRectFromCharacterIndex(charIndex, trailingEdge);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return Rect.Empty;
		}
	}

	private void ScheduleDeferredInvalidate() {
		if (deferredInvalidatePending) {
			return;
		}
		deferredInvalidatePending = true;
		_ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => {
			deferredInvalidatePending = false;
			if (isFindActive) {
				InvalidateVisual();
			}
		});
	}

	private static SolidColorBrush CreateFrozenBrush(Color color) {
		SolidColorBrush brush = new(color);
		brush.Freeze();
		return brush;
	}
}
