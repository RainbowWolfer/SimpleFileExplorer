using RW.Icons;
using SimpleFileExplorer.Strings;
using SimpleFileExplorer.Framework.Services;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SimpleFileExplorer.Controls;

public enum HexSelectionPane : byte {
	Hex = 0,
	Ascii = 1,
}

public readonly record struct HexByteRange(int ByteOffset, int ByteLength);

/// <summary>
/// 高性能虚拟化自绘十六进制预览控件（对标 VS Code Hex Editor）：
/// - 仅绘制当前视口可见的 ~25~40 行（O(可见行数)，64 KB / 1 MB 均 < 0.5 ms）；
/// - 顶部吸顶偏移/字节/ASCII 表头；
/// - 双向联动框选：在 Hex 或 ASCII 任意一侧拖拽，两侧实时同步绘制半透明底色与贴合跨行拐角的连续外轮廓描边；
/// - 支持 Ctrl+C 按选中侧智能复制、Ctrl+A 全选、Shift+点击/方向键扩展、右键菜单与查找高亮。
/// </summary>
public sealed class HexPreviewControl : FrameworkElement, IScrollInfo {
	public const int BytesPerRow = 16;

	public static readonly DependencyProperty BytesSourceProperty = DependencyProperty.Register(
		nameof(BytesSource),
		typeof(byte[]),
		typeof(HexPreviewControl),
		new FrameworkPropertyMetadata(null, OnBytesSourceChanged)
	);

	private static readonly Typeface MonoTypeface = new(
		new FontFamily("Consolas, Cascadia Mono, Courier New, Microsoft YaHei UI"),
		FontStyles.Normal,
		FontWeights.Normal,
		FontStretches.Normal
	);

	private static readonly Typeface HeaderLabelTypeface = new(
		new FontFamily("Microsoft YaHei UI, Segoe UI"),
		FontStyles.Normal,
		FontWeights.Normal,
		FontStretches.Normal
	);

	private const double FontSizeDip = 12.0;
	private const double LeftPaddingDip = 12.0;
	private const double RightPaddingDip = 16.0;
	private const double DataTopPaddingDip = 6.0;
	private const double DataBottomPaddingDip = 10.0;
	private const double HeaderHeightDip = 26.0;
	private const double RowHeightDip = 20.0;

	private byte[] data = [];
	private double charWidth = 6.6;
	private double offsetColX;
	private double hexColX;
	private double asciiColX;
	private int selectionAnchorByte = -1;
	private int selectionEndByte = -1;
	private int hoveredByte = -1;
	private bool isDraggingSelection;
	private DispatcherTimer? dragAutoScrollTimer;
	private double dragAutoScrollDeltaY;

	private IReadOnlyList<HexByteRange> searchHighlights = [];
	private int activeSearchMatchIndex = -1;

	public byte[]? BytesSource {
		get => (byte[]?)GetValue(BytesSourceProperty);
		set => SetValue(BytesSourceProperty, value);
	}

	public bool HasSelection =>
		data.Length > 0
		&& selectionAnchorByte >= 0
		&& selectionEndByte >= 0
		&& selectionAnchorByte < data.Length
		&& selectionEndByte < data.Length;

	public int SelectionStartByte => HasSelection ? Math.Min(selectionAnchorByte, selectionEndByte) : -1;

	public int SelectionEndByte => HasSelection ? Math.Max(selectionAnchorByte, selectionEndByte) : -1;

	public int SelectionByteCount => HasSelection ? (SelectionEndByte - SelectionStartByte + 1) : 0;

	public HexSelectionPane ActiveSelectionPane { get; private set; } = HexSelectionPane.Hex;

	private readonly TouchTapHoldRecognizer touchRecognizer;

	public event Action? SelectionChanged;

	public HexPreviewControl() {
		Focusable = true;
		ClipToBounds = true;
		SnapsToDevicePixels = true;
		IsManipulationEnabled = true;
		Cursor = Cursors.IBeam;

		touchRecognizer = new TouchTapHoldRecognizer(
			this,
			onTap: pos => {
				_ = Focus();
				if (HitTestPoint(pos, out int hitByte, out HexSelectionPane hitPane)) {
					SelectByteRange(hitByte, hitByte, hitPane);
				}
			},
			onDoubleTap: pos => {
				_ = Focus();
				if (HitTestPoint(pos, out int hitByte, out HexSelectionPane hitPane)) {
					SelectByteRange(hitByte, hitByte, hitPane);
				}
			},
			onLongPress: pos => OpenContextMenuAt(pos)
		);

		MeasureFontMetrics();
		Loaded += (_, _) => {
			ThemeManager.Instance.ThemeChanged -= OnThemeChanged;
			ThemeManager.Instance.ThemeChanged += OnThemeChanged;
			MeasureFontMetrics();
			InvalidateVisual();
		};
		Unloaded += (_, _) => {
			ThemeManager.Instance.ThemeChanged -= OnThemeChanged;
			StopDragAutoScroll();
		};
	}

	private static void OnBytesSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is not HexPreviewControl ctrl) {
			return;
		}
		byte[]? prev = e.OldValue as byte[];
		byte[]? next = e.NewValue as byte[];
		ctrl.ApplyBytesSource(prev, next);
	}

	private void ApplyBytesSource(byte[]? previous, byte[]? next) {
		byte[] resolved = next ?? [];
		bool isIncrementalAppend = previous is not null
			&& previous.Length > 0
			&& resolved.Length >= previous.Length
			&& AreLeadingBytesEqual(previous, resolved, Math.Min(previous.Length, 64));

		data = resolved;

		if (!isIncrementalAppend) {
			selectionAnchorByte = -1;
			selectionEndByte = -1;
			hoveredByte = -1;
			searchHighlights = [];
			activeSearchMatchIndex = -1;
			VerticalOffset = 0.0;
			HorizontalOffset = 0.0;
			RaiseSelectionChanged();
		} else if (HasSelection) {
			selectionAnchorByte = Math.Clamp(selectionAnchorByte, 0, data.Length - 1);
			selectionEndByte = Math.Clamp(selectionEndByte, 0, data.Length - 1);
		}

		RecalculateMetrics();
		ScrollOwner?.InvalidateScrollInfo();
		InvalidateVisual();
	}

	private static bool AreLeadingBytesEqual(byte[] a, byte[] b, int checkCount) {
		for (int i = 0; i < checkCount; i++) {
			if (a[i] != b[i]) {
				return false;
			}
		}
		return true;
	}

	private void OnThemeChanged() {
		if (!Dispatcher.CheckAccess()) {
			_ = Dispatcher.BeginInvoke(InvalidateVisual);
			return;
		}
		InvalidateVisual();
	}

	public void SelectByteRange(int startByte, int endByte, HexSelectionPane pane) {
		if (data.Length == 0) {
			ClearSelection();
			return;
		}
		int clampedStart = Math.Clamp(startByte, 0, data.Length - 1);
		int clampedEnd = Math.Clamp(endByte, 0, data.Length - 1);
		selectionAnchorByte = clampedStart;
		selectionEndByte = clampedEnd;
		ActiveSelectionPane = pane;
		RaiseSelectionChanged();
		InvalidateVisual();
	}

	public void ClearSelection() {
		if (selectionAnchorByte < 0 && selectionEndByte < 0) {
			return;
		}
		selectionAnchorByte = -1;
		selectionEndByte = -1;
		RaiseSelectionChanged();
		InvalidateVisual();
	}

	public void SetSearchHighlights(IReadOnlyList<HexByteRange> matches, int activeIndex) {
		searchHighlights = matches ?? [];
		activeSearchMatchIndex = (activeIndex >= 0 && activeIndex < searchHighlights.Count) ? activeIndex : -1;
		InvalidateVisual();
	}

	public void ScrollByteIntoView(int byteIndex, bool onlyIfOutsideViewport = true) {
		if (data.Length == 0 || byteIndex < 0 || byteIndex >= data.Length) {
			return;
		}
		int row = byteIndex / BytesPerRow;
		double rowTop = DataTopPaddingDip + (row * RowHeightDip);
		double rowBottom = rowTop + RowHeightDip;
		double dataViewportH = Math.Max(RowHeightDip, ViewportHeight - HeaderHeightDip);

		if (onlyIfOutsideViewport && rowTop >= VerticalOffset && rowBottom <= VerticalOffset + dataViewportH) {
			return;
		}

		double targetY = Math.Max(0.0, rowTop - (dataViewportH * 0.35));
		SetVerticalOffset(targetY);
	}

	public string GetSelectedHexText() {
		if (!HasSelection) {
			return string.Empty;
		}
		int start = SelectionStartByte;
		int end = SelectionEndByte;
		StringBuilder sb = new((end - start + 1) * 3);
		for (int i = start; i <= end; i++) {
			if (i > start) {
				_ = sb.Append(' ');
			}
			_ = sb.Append(data[i].ToString("X2", CultureInfo.InvariantCulture));
		}
		return sb.ToString();
	}

	public string GetSelectedAsciiText() {
		if (!HasSelection) {
			return string.Empty;
		}
		int start = SelectionStartByte;
		int end = SelectionEndByte;
		StringBuilder sb = new(end - start + 1);
		for (int i = start; i <= end; i++) {
			byte b = data[i];
			_ = sb.Append(b is >= 32 and <= 126 ? (char)b : '.');
		}
		return sb.ToString();
	}

	public string GetSelectionSummaryText() {
		if (!HasSelection) {
			return string.Empty;
		}
		int start = SelectionStartByte;
		int end = SelectionEndByte;
		int count = end - start + 1;
		return start == end
			? $"0x{start:X4} (1 B)"
			: $"0x{start:X4} - 0x{end:X4} ({count:N0} B)";
	}

	public bool CopyActiveSelectionToClipboard() {
		if (!HasSelection) {
			return false;
		}
		string payload = ActiveSelectionPane == HexSelectionPane.Ascii
			? GetSelectedAsciiText()
			: GetSelectedHexText();
		return TrySetClipboardText(payload);
	}

	private static bool TrySetClipboardText(string text) {
		if (string.IsNullOrEmpty(text)) {
			return false;
		}
		try {
			Clipboard.SetDataObject(text, true);
			return true;
		} catch {
			return false;
		}
	}

	private void RaiseSelectionChanged() => SelectionChanged?.Invoke();

	private void MeasureFontMetrics() {
		double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
		FormattedText probe = new(
			"00000000",
			CultureInfo.InvariantCulture,
			FlowDirection.LeftToRight,
			MonoTypeface,
			FontSizeDip,
			Brushes.White,
			dpi
		);
		charWidth = Math.Max(5.5, probe.WidthIncludingTrailingWhitespace / 8.0);
		RecalculateMetrics();
	}

	private void RecalculateMetrics() {
		// 布局列坐标（与 VS Code Hex Editor 一致：8 位偏移 + 冒号 | 00..07  08..0F | ASCII）
		offsetColX = LeftPaddingDip;
		hexColX = offsetColX + (11.5 * charWidth);
		// 16 字节：前 8 字节占 8*3=24 字符 + 组间 1 字符空隙 + 后 8 字节占 8*3=24 字符 = 49 字符，再留 2 字符间距
		asciiColX = hexColX + (51.0 * charWidth);
		ExtentWidth = Math.Ceiling(asciiColX + (BytesPerRow * charWidth) + RightPaddingDip);

		int totalRows = data.Length == 0 ? 0 : ((data.Length + BytesPerRow - 1) / BytesPerRow);
		ExtentHeight = HeaderHeightDip + DataTopPaddingDip + (totalRows * RowHeightDip) + DataBottomPaddingDip;

		ClampOffsets();
	}

	private double GetHexByteLeftX(int col) {
		double extraGroupGap = col >= 8 ? charWidth : 0.0;
		return hexColX + (col * 3.0 * charWidth) + extraGroupGap;
	}

	private double GetHexSelectionLeftX(int col) => Math.Floor(GetHexByteLeftX(col) - (charWidth * 0.42)) + 0.5;

	private double GetHexSelectionRightX(int col) => Math.Ceiling(GetHexByteLeftX(col) + (2.0 * charWidth) + (charWidth * 0.42)) + 0.5;

	private double GetAsciiSelectionLeftX(int col) => Math.Floor(asciiColX + (col * charWidth) - 1.0) + 0.5;

	private double GetAsciiSelectionRightX(int col) => Math.Ceiling(asciiColX + ((col + 1) * charWidth) + 1.0) + 0.5;

	private double GetRowTopY(int row) => HeaderHeightDip + DataTopPaddingDip + (row * RowHeightDip) - VerticalOffset;

	internal bool HitTestPoint(Point pt, out int byteIndex, out HexSelectionPane pane) {
		byteIndex = -1;
		pane = ActiveSelectionPane;
		if (data.Length == 0 || pt.Y < HeaderHeightDip) {
			return false;
		}

		int totalRows = (data.Length + BytesPerRow - 1) / BytesPerRow;
		double dataY = pt.Y - HeaderHeightDip - DataTopPaddingDip + VerticalOffset;
		int row = (int)Math.Floor(dataY / RowHeightDip);
		if (row < 0) {
			row = 0;
		} else if (row >= totalRows) {
			row = totalRows - 1;
		}

		double contentX = pt.X + HorizontalOffset;
		double hexEndX = GetHexByteLeftX(15) + (2.0 * charWidth);
		double dividerMidX = (hexEndX + asciiColX) * 0.5;

		int col;
		if (contentX >= dividerMidX) {
			pane = HexSelectionPane.Ascii;
			double relAscii = contentX - asciiColX;
			col = (int)Math.Floor(relAscii / charWidth);
		} else {
			pane = HexSelectionPane.Hex;
			double relHex = contentX - hexColX;
			double midGapStart = 8.0 * 3.0 * charWidth;
			if (relHex >= midGapStart) {
				relHex = Math.Max(midGapStart, relHex - charWidth);
			}
			col = (int)Math.Floor((relHex + (charWidth * 0.35)) / (3.0 * charWidth));
		}

		col = Math.Clamp(col, 0, BytesPerRow - 1);
		int candidate = (row * BytesPerRow) + col;
		if (candidate >= data.Length) {
			candidate = data.Length - 1;
		}
		byteIndex = candidate;
		return true;
	}

	protected override Size MeasureOverride(Size availableSize) {
		double w = double.IsInfinity(availableSize.Width) ? ExtentWidth : availableSize.Width;
		double h = double.IsInfinity(availableSize.Height) ? Math.Min(ExtentHeight, 400.0) : availableSize.Height;
		return new Size(Math.Max(0.0, w), Math.Max(0.0, h));
	}

	protected override Size ArrangeOverride(Size finalSize) {
		if (Math.Abs(ViewportWidth - finalSize.Width) > 0.25 || Math.Abs(ViewportHeight - finalSize.Height) > 0.25) {
			ViewportWidth = finalSize.Width;
			ViewportHeight = finalSize.Height;
			ClampOffsets();
			ScrollOwner?.InvalidateScrollInfo();
		}
		return finalSize;
	}

	protected override void OnRender(DrawingContext dc) {
		double vw = ActualWidth;
		double vh = ActualHeight;
		if (vw <= 1.0 || vh <= 1.0) {
			return;
		}

		double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
		Brush surfaceBg = ResolveBrush("Brush.Surface", Brushes.Transparent);
		Brush headerBg = ResolveBrush("Brush.Surface.Sidebar", Brushes.Transparent);
		Brush borderSubtle = ResolveBrush("Brush.Border.Subtle", Brushes.Gray);
		Brush textPrimary = ResolveBrush("Brush.Text.Primary", Brushes.White);
		Brush textSecondary = ResolveBrush("Brush.Text.Secondary", Brushes.LightGray);
		Brush textMuted = ResolveBrush("Brush.Text.Muted", Brushes.Gray);
		Brush accentBrush = ResolveBrush("Brush.Accent", Brushes.DodgerBlue);
		Brush accentTextBrush = ResolveBrush("Brush.Accent.Text", Brushes.CornflowerBlue);

		// 透明底保证整块区域可命中鼠标点击与滚轮
		dc.DrawRectangle(Brushes.Transparent, null, new Rect(0.0, 0.0, vw, vh));

		// 1. 数据视口区（严格裁剪在吸顶表头下方）
		Rect dataClipRect = new(0.0, HeaderHeightDip, vw, Math.Max(0.0, vh - HeaderHeightDip));
		dc.PushClip(new RectangleGeometry(dataClipRect));
		dc.PushTransform(new TranslateTransform(-HorizontalOffset, 0.0));

		int totalRows = data.Length == 0 ? 0 : ((data.Length + BytesPerRow - 1) / BytesPerRow);
		if (totalRows > 0 && dataClipRect.Height > 0.0) {
			int firstRow = Math.Max(0, (int)Math.Floor((VerticalOffset - DataTopPaddingDip) / RowHeightDip));
			int lastRow = Math.Min(totalRows - 1, (int)Math.Ceiling((VerticalOffset + dataClipRect.Height - DataTopPaddingDip) / RowHeightDip));

			// 1A. 悬停单字节微亮（双侧同步）
			if (hoveredByte >= 0 && hoveredByte < data.Length && !isDraggingSelection) {
				int hRow = hoveredByte / BytesPerRow;
				if (hRow >= firstRow && hRow <= lastRow) {
					int hCol = hoveredByte % BytesPerRow;
					double ry = GetRowTopY(hRow);
					Brush hoverFill = CreateAlphaBrush(accentTextBrush, 0x1E);
					dc.DrawRoundedRectangle(
						hoverFill,
						null,
						new Rect(GetHexSelectionLeftX(hCol), ry + 1.0, GetHexSelectionRightX(hCol) - GetHexSelectionLeftX(hCol), RowHeightDip - 2.0),
						2.0,
						2.0
					);
					dc.DrawRoundedRectangle(
						hoverFill,
						null,
						new Rect(GetAsciiSelectionLeftX(hCol), ry + 1.0, GetAsciiSelectionRightX(hCol) - GetAsciiSelectionLeftX(hCol), RowHeightDip - 2.0),
						2.0,
						2.0
					);
				}
			}

			// 1B. Ctrl+F 搜索命中高亮（双侧同步）
			if (searchHighlights.Count > 0) {
				DrawSearchHighlights(dc, firstRow, lastRow, accentBrush);
			}

			// 1C. 双向联动框选多边形（Hex 与 ASCII 两侧同步连续外轮廓描边 + 半透明底色）
			if (HasSelection) {
				DrawLinkedSelectionPolygons(dc, firstRow, lastRow, accentBrush, accentTextBrush);
			}

			// 1D. 仅绘制视口可见行的 偏移 / 十六进制字节 / ASCII 字符
			StringBuilder hexRowSb = new(64);
			StringBuilder asciiRowSb = new(BytesPerRow);
			double textOffsetY = Math.Floor((RowHeightDip - FontSizeDip - 2.0) * 0.5);

			for (int row = firstRow; row <= lastRow; row++) {
				int rowStart = row * BytesPerRow;
				int rowCount = Math.Min(BytesPerRow, data.Length - rowStart);
				double y = GetRowTopY(row) + textOffsetY;

				// 偏移地址列（00000000:）
				string offsetStr = $"{rowStart:X8}:";
				FormattedText offsetFt = new(
					offsetStr,
					CultureInfo.InvariantCulture,
					FlowDirection.LeftToRight,
					MonoTypeface,
					FontSizeDip,
					textMuted,
					dpi
				);
				dc.DrawText(offsetFt, new Point(offsetColX, y));

				// 16 字节十六进制串 + ASCII 串
				_ = hexRowSb.Clear();
				_ = asciiRowSb.Clear();
				for (int col = 0; col < rowCount; col++) {
					byte b = data[rowStart + col];
					if (col > 0) {
						_ = hexRowSb.Append(col == 8 ? "  " : " ");
					}
					_ = hexRowSb.Append(b.ToString("X2", CultureInfo.InvariantCulture));
					_ = asciiRowSb.Append(b is >= 32 and <= 126 ? (char)b : '.');
				}

				FormattedText hexFt = new(
					hexRowSb.ToString(),
					CultureInfo.InvariantCulture,
					FlowDirection.LeftToRight,
					MonoTypeface,
					FontSizeDip,
					textPrimary,
					dpi
				);
				dc.DrawText(hexFt, new Point(hexColX, y));

				FormattedText asciiFt = new(
					asciiRowSb.ToString(),
					CultureInfo.InvariantCulture,
					FlowDirection.LeftToRight,
					MonoTypeface,
					FontSizeDip,
					textSecondary,
					dpi
				);
				dc.DrawText(asciiFt, new Point(asciiColX, y));
			}
		}

		dc.Pop(); // TranslateTransform
		dc.Pop(); // dataClipRect

		// 2. 顶部吸顶表头行（不随垂直滚动移走，跟随水平偏移对齐列）
		Rect headerRect = new(0.0, 0.0, vw, HeaderHeightDip);
		dc.DrawRectangle(headerBg, null, headerRect);
		Pen headerBottomPen = new(borderSubtle, 1.0);
		headerBottomPen.Freeze();
		double headerLineY = Math.Floor(HeaderHeightDip) - 0.5;
		dc.DrawLine(headerBottomPen, new Point(0.0, headerLineY), new Point(vw, headerLineY));

		dc.PushClip(new RectangleGeometry(headerRect));
		dc.PushTransform(new TranslateTransform(-HorizontalOffset, 0.0));

		double headerTextY = Math.Floor((HeaderHeightDip - FontSizeDip - 2.0) * 0.5);
		FormattedText addrHeader = new(
			AppStrings.Hex_ColumnAddress,
			CultureInfo.CurrentUICulture,
			FlowDirection.LeftToRight,
			HeaderLabelTypeface,
			FontSizeDip,
			textSecondary,
			dpi
		);
		dc.DrawText(addrHeader, new Point(offsetColX, headerTextY));

		FormattedText hexHeader = new(
			"00 01 02 03 04 05 06 07  08 09 0A 0B 0C 0D 0E 0F",
			CultureInfo.InvariantCulture,
			FlowDirection.LeftToRight,
			MonoTypeface,
			FontSizeDip,
			textSecondary,
			dpi
		);
		dc.DrawText(hexHeader, new Point(hexColX, headerTextY));

		FormattedText asciiHeader = new(
			"ASCII",
			CultureInfo.InvariantCulture,
			FlowDirection.LeftToRight,
			MonoTypeface,
			FontSizeDip,
			textSecondary,
			dpi
		);
		dc.DrawText(asciiHeader, new Point(asciiColX, headerTextY));

		dc.Pop();
		dc.Pop();

		// 避免未使用变量告警
		_ = surfaceBg;
	}

	private void DrawSearchHighlights(DrawingContext dc, int firstRow, int lastRow, Brush accentBrush) {
		Brush normalFill = CreateAlphaBrush(Brushes.Goldenrod, 0x45);
		Brush activeFill = CreateAlphaBrush(accentBrush, 0x55);
		Pen activePen = new(accentBrush, 1.0);
		activePen.Freeze();

		int minVisibleByte = firstRow * BytesPerRow;
		int maxVisibleByte = ((lastRow + 1) * BytesPerRow) - 1;

		for (int i = 0; i < searchHighlights.Count; i++) {
			HexByteRange range = searchHighlights[i];
			if (range.ByteLength <= 0) {
				continue;
			}
			int start = Math.Clamp(range.ByteOffset, 0, data.Length - 1);
			int end = Math.Clamp(range.ByteOffset + range.ByteLength - 1, start, data.Length - 1);
			if (end < minVisibleByte) {
				continue;
			}
			if (start > maxVisibleByte) {
				break;
			}

			bool isCurrent = i == activeSearchMatchIndex;
			Brush fill = isCurrent ? activeFill : normalFill;
			Pen? pen = isCurrent ? activePen : null;

			DrawRangeOverlayForPane(dc, start, end, firstRow, lastRow, isHexSide: true, fill, pen);
			DrawRangeOverlayForPane(dc, start, end, firstRow, lastRow, isHexSide: false, fill, pen);
		}
	}

	private void DrawLinkedSelectionPolygons(
		DrawingContext dc,
		int firstRow,
		int lastRow,
		Brush accentBrush,
		Brush accentTextBrush
	) {
		int start = SelectionStartByte;
		int end = SelectionEndByte;
		if (start < 0 || end < start) {
			return;
		}

		// 主动拖选侧稍亮，联动镜像侧柔和跟亮（均带连续外框线，还原 VS Code Hex Editor 质感）
		Brush activeFill = CreateAlphaBrush(accentBrush, 0x42);
		Brush mirrorFill = CreateAlphaBrush(accentBrush, 0x2C);
		Pen activePen = new(CreateAlphaBrush(accentTextBrush, 0xD8), 1.0);
		Pen mirrorPen = new(CreateAlphaBrush(accentTextBrush, 0x9E), 1.0);
		activePen.Freeze();
		mirrorPen.Freeze();

		bool hexIsPrimary = ActiveSelectionPane == HexSelectionPane.Hex;
		DrawRangeOverlayForPane(
			dc,
			start,
			end,
			firstRow,
			lastRow,
			isHexSide: true,
			hexIsPrimary ? activeFill : mirrorFill,
			hexIsPrimary ? activePen : mirrorPen
		);
		DrawRangeOverlayForPane(
			dc,
			start,
			end,
			firstRow,
			lastRow,
			isHexSide: false,
			hexIsPrimary ? mirrorFill : activeFill,
			hexIsPrimary ? mirrorPen : activePen
		);
	}

	private void DrawRangeOverlayForPane(
		DrawingContext dc,
		int startByte,
		int endByte,
		int visibleFirstRow,
		int visibleLastRow,
		bool isHexSide,
		Brush fill,
		Pen? strokePen
	) {
		int startRow = startByte / BytesPerRow;
		int endRow = endByte / BytesPerRow;
		if (endRow < visibleFirstRow || startRow > visibleLastRow) {
			return;
		}

		int startCol = startByte % BytesPerRow;
		int endCol = endByte % BytesPerRow;

		// 若大选区跨越视口上下边界，按视口外扩 1 行裁剪成 O(1) 顶点多边形，保证外框线条精准无误
		int clampedStartRow = startRow;
		int clampedStartCol = startCol;
		if (clampedStartRow < visibleFirstRow - 1) {
			clampedStartRow = visibleFirstRow - 1;
			clampedStartCol = 0;
		}

		int clampedEndRow = endRow;
		int clampedEndCol = endCol;
		if (clampedEndRow > visibleLastRow + 1) {
			clampedEndRow = visibleLastRow + 1;
			clampedEndCol = BytesPerRow - 1;
		}

		double GetLeft(int c) => isHexSide ? GetHexSelectionLeftX(c) : GetAsciiSelectionLeftX(c);
		double GetRight(int c) => isHexSide ? GetHexSelectionRightX(c) : GetAsciiSelectionRightX(c);

		double yTop = Math.Floor(GetRowTopY(clampedStartRow)) + 0.5;
		double yBottom = Math.Floor(GetRowTopY(clampedEndRow) + RowHeightDip) - 0.5;

		// 情况 1：单行选区 -> 单个清晰矩形
		if (clampedStartRow == clampedEndRow) {
			double left = GetLeft(clampedStartCol);
			double right = GetRight(clampedEndCol);
			dc.DrawRectangle(fill, strokePen, new Rect(left, yTop, Math.Max(1.0, right - left), Math.Max(1.0, yBottom - yTop)));
			return;
		}

		double leftTop = GetLeft(clampedStartCol);
		double rightFull = GetRight(BytesPerRow - 1);
		double leftFull = GetLeft(0);
		double rightBottom = GetRight(clampedEndCol);
		double yAfterTop = Math.Floor(GetRowTopY(clampedStartRow) + RowHeightDip) - 0.5;
		double yBeforeBottom = Math.Floor(GetRowTopY(clampedEndRow)) + 0.5;

		// 情况 2：跨两行且水平不重叠（如首行只选后几列，次行只选前几列）-> 拆为两个独立闭合矩形，避免零宽折线
		if (clampedEndRow == clampedStartRow + 1 && rightBottom <= leftTop) {
			dc.DrawRectangle(fill, strokePen, new Rect(leftTop, yTop, Math.Max(1.0, rightFull - leftTop), Math.Max(1.0, yAfterTop - yTop)));
			dc.DrawRectangle(fill, strokePen, new Rect(leftFull, yBeforeBottom, Math.Max(1.0, rightBottom - leftFull), Math.Max(1.0, yBottom - yBeforeBottom)));
			return;
		}

		// 情况 3：标准多行连通阶梯多边形（至多 8 顶点顺时针闭合，精准还原 VS Code Hex Editor 拐角框）
		StreamGeometry poly = new();
		using (StreamGeometryContext ctx = poly.Open()) {
			ctx.BeginFigure(new Point(leftTop, yTop), isFilled: true, isClosed: true);
			ctx.LineTo(new Point(rightFull, yTop), isStroked: true, isSmoothJoin: false);

			if (clampedEndCol < BytesPerRow - 1) {
				ctx.LineTo(new Point(rightFull, yBeforeBottom), isStroked: true, isSmoothJoin: false);
				ctx.LineTo(new Point(rightBottom, yBeforeBottom), isStroked: true, isSmoothJoin: false);
			}

			ctx.LineTo(new Point(rightBottom, yBottom), isStroked: true, isSmoothJoin: false);
			ctx.LineTo(new Point(leftFull, yBottom), isStroked: true, isSmoothJoin: false);

			if (clampedStartCol > 0) {
				ctx.LineTo(new Point(leftFull, yAfterTop), isStroked: true, isSmoothJoin: false);
				ctx.LineTo(new Point(leftTop, yAfterTop), isStroked: true, isSmoothJoin: false);
			}
		}
		poly.Freeze();
		dc.DrawGeometry(fill, strokePen, poly);
	}

	protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) {
		base.OnMouseLeftButtonDown(e);
		if (TouchTapHoldStateMachine.IsTouchPromotedMouseEvent(e)) {
			return;
		}
		_ = Focus();

		Point pt = e.GetPosition(this);
		if (!HitTestPoint(pt, out int hitByte, out HexSelectionPane hitPane)) {
			return;
		}

		ActiveSelectionPane = hitPane;

		if (e.ClickCount >= 2) {
			if (hitPane == HexSelectionPane.Ascii && IsAsciiWordChar(data[hitByte])) {
				int left = hitByte;
				while (left > 0 && IsAsciiWordChar(data[left - 1])) {
					left--;
				}
				int right = hitByte;
				while (right + 1 < data.Length && IsAsciiWordChar(data[right + 1])) {
					right++;
				}
				selectionAnchorByte = left;
				selectionEndByte = right;
			} else {
				selectionAnchorByte = hitByte;
				selectionEndByte = hitByte;
			}
			RaiseSelectionChanged();
			InvalidateVisual();
			e.Handled = true;
			return;
		}

		if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && selectionAnchorByte >= 0) {
			selectionEndByte = hitByte;
		} else {
			selectionAnchorByte = hitByte;
			selectionEndByte = hitByte;
		}

		isDraggingSelection = true;
		_ = CaptureMouse();
		RaiseSelectionChanged();
		InvalidateVisual();
		e.Handled = true;
	}

	protected override void OnMouseMove(MouseEventArgs e) {
		base.OnMouseMove(e);
		Point pt = e.GetPosition(this);

		if (isDraggingSelection) {
			if (e.LeftButton != MouseButtonState.Pressed) {
				EndDragSelection();
				return;
			}

			// 拖拽超出视口上下边界时自动平滑滚动
			if (pt.Y < HeaderHeightDip) {
				StartDragAutoScroll(-RowHeightDip);
			} else if (pt.Y > ActualHeight) {
				StartDragAutoScroll(RowHeightDip);
			} else {
				StopDragAutoScroll();
			}

			Point clampedPt = new(pt.X, Math.Clamp(pt.Y, HeaderHeightDip + 1.0, Math.Max(HeaderHeightDip + 1.0, ActualHeight - 1.0)));
			if (HitTestPoint(clampedPt, out int dragByte, out _) && dragByte != selectionEndByte) {
				selectionEndByte = dragByte;
				RaiseSelectionChanged();
				InvalidateVisual();
			}
			return;
		}

		int nextHover = HitTestPoint(pt, out int hb, out _) ? hb : -1;
		if (nextHover != hoveredByte) {
			hoveredByte = nextHover;
			InvalidateVisual();
		}
	}

	protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) {
		base.OnMouseLeftButtonUp(e);
		if (isDraggingSelection) {
			EndDragSelection();
			e.Handled = true;
		}
	}

	protected override void OnLostMouseCapture(MouseEventArgs e) {
		base.OnLostMouseCapture(e);
		EndDragSelection();
	}

	protected override void OnMouseLeave(MouseEventArgs e) {
		base.OnMouseLeave(e);
		if (!isDraggingSelection && hoveredByte != -1) {
			hoveredByte = -1;
			InvalidateVisual();
		}
	}

	protected override void OnMouseRightButtonUp(MouseButtonEventArgs e) {
		base.OnMouseRightButtonUp(e);
		if (TouchTapHoldStateMachine.IsTouchPromotedMouseEvent(e)) {
			return;
		}
		OpenContextMenuAt(e.GetPosition(this));
		e.Handled = true;
	}

	private void OpenContextMenuAt(Point pt) {
		_ = Focus();

		if (HitTestPoint(pt, out int hitByte, out HexSelectionPane hitPane)) {
			if (!HasSelection || hitByte < SelectionStartByte || hitByte > SelectionEndByte) {
				selectionAnchorByte = hitByte;
				selectionEndByte = hitByte;
				ActiveSelectionPane = hitPane;
				RaiseSelectionChanged();
				InvalidateVisual();
			}
		}

		ContextMenu menu = BuildContextMenu();
		menu.Placement = PlacementMode.Relative;
		menu.HorizontalOffset = pt.X;
		menu.VerticalOffset = pt.Y;
		menu.IsOpen = true;
	}

	protected override void OnPreviewTouchDown(TouchEventArgs e) {
		base.OnPreviewTouchDown(e);
		touchRecognizer.HandlePreviewTouchDown(e);
	}

	protected override void OnPreviewTouchMove(TouchEventArgs e) {
		base.OnPreviewTouchMove(e);
		touchRecognizer.HandlePreviewTouchMove(e);
	}

	protected override void OnPreviewTouchUp(TouchEventArgs e) {
		base.OnPreviewTouchUp(e);
		touchRecognizer.HandlePreviewTouchUp(e);
	}

	protected override void OnManipulationStarting(ManipulationStartingEventArgs e) {
		e.ManipulationContainer = this;
		e.Mode = ManipulationModes.Translate;
		e.Handled = true;
	}

	protected override void OnManipulationDelta(ManipulationDeltaEventArgs e) {
		Vector t = e.DeltaManipulation.Translation;
		if (Math.Abs(t.X) > 1.0 || Math.Abs(t.Y) > 1.0) {
			touchRecognizer.NotifyManipulationMovement();
		}
		if (Math.Abs(t.Y) > 0.01) {
			SetVerticalOffset(VerticalOffset - t.Y);
		}
		if (Math.Abs(t.X) > 0.01) {
			SetHorizontalOffset(HorizontalOffset - t.X);
		}
		e.Handled = true;
	}

	protected override void OnManipulationInertiaStarting(ManipulationInertiaStartingEventArgs e) {
		e.TranslationBehavior.DesiredDeceleration = 10.0 * 96.0 / (1000.0 * 1000.0);
		e.Handled = true;
	}

	private ContextMenu BuildContextMenu() {
		ContextMenu menu = new() {
			PlacementTarget = this,
			Placement = PlacementMode.MousePoint,
		};

		bool hasSel = HasSelection;

		MenuItem copyHexItem = new() {
			Header = new TextBlock { Text = AppStrings.Hex_CopyHexBytes, FontSize = 12.0 },
			Icon = new IconView { Icon = IconNameEnum.Copy_Regular, FontSize = 16.0 },
			InputGestureText = ActiveSelectionPane == HexSelectionPane.Hex ? "Ctrl+C" : string.Empty,
			IsEnabled = hasSel,
		};
		copyHexItem.Click += (_, _) => _ = TrySetClipboardText(GetSelectedHexText());
		_ = menu.Items.Add(copyHexItem);

		MenuItem copyAsciiItem = new() {
			Header = new TextBlock { Text = AppStrings.Hex_CopyAsciiText, FontSize = 12.0 },
			Icon = new IconView { Icon = IconNameEnum.DocumentText_Regular, FontSize = 16.0 },
			InputGestureText = ActiveSelectionPane == HexSelectionPane.Ascii ? "Ctrl+C" : string.Empty,
			IsEnabled = hasSel,
		};
		copyAsciiItem.Click += (_, _) => _ = TrySetClipboardText(GetSelectedAsciiText());
		_ = menu.Items.Add(copyAsciiItem);

		MenuItem copyOffsetItem = new() {
			Header = new TextBlock { Text = AppStrings.Hex_CopyOffset, FontSize = 12.0 },
			Icon = new IconView { Icon = IconNameEnum.Code_Regular, FontSize = 16.0 },
			IsEnabled = hasSel,
		};
		copyOffsetItem.Click += (_, _) => {
			if (HasSelection) {
				_ = TrySetClipboardText($"0x{SelectionStartByte:X8}");
			}
		};
		_ = menu.Items.Add(copyOffsetItem);

		_ = menu.Items.Add(new Separator());

		MenuItem selectAllItem = new() {
			Header = new TextBlock { Text = AppStrings.Common_SelectAll, FontSize = 12.0 },
			Icon = new IconView { Icon = IconNameEnum.SelectAllOn_Regular, FontSize = 16.0 },
			InputGestureText = "Ctrl+A",
			IsEnabled = data.Length > 0,
		};
		selectAllItem.Click += (_, _) => {
			if (data.Length > 0) {
				SelectByteRange(0, data.Length - 1, ActiveSelectionPane);
			}
		};
		_ = menu.Items.Add(selectAllItem);

		return menu;
	}

	protected override void OnKeyDown(KeyEventArgs e) {
		base.OnKeyDown(e);
		if (data.Length == 0) {
			return;
		}

		ModifierKeys mods = Keyboard.Modifiers;
		if (mods == ModifierKeys.Control && e.Key == Key.C) {
			if (CopyActiveSelectionToClipboard()) {
				e.Handled = true;
			}
			return;
		}
		if (mods == ModifierKeys.Control && e.Key == Key.A) {
			SelectByteRange(0, data.Length - 1, ActiveSelectionPane);
			e.Handled = true;
			return;
		}
		if (e.Key == Key.Escape && HasSelection) {
			ClearSelection();
			e.Handled = true;
			return;
		}

		int step = e.Key switch {
			Key.Left => -1,
			Key.Right => 1,
			Key.Up => -BytesPerRow,
			Key.Down => BytesPerRow,
			Key.PageUp => -Math.Max(BytesPerRow, (int)(Math.Max(RowHeightDip, ViewportHeight - HeaderHeightDip) / RowHeightDip) * BytesPerRow),
			Key.PageDown => Math.Max(BytesPerRow, (int)(Math.Max(RowHeightDip, ViewportHeight - HeaderHeightDip) / RowHeightDip) * BytesPerRow),
			_ => 0,
		};

		if (step != 0 || e.Key is Key.Home or Key.End) {
			int cur = selectionEndByte >= 0 ? selectionEndByte : 0;
			int next;
			if (e.Key == Key.Home) {
				next = (mods & ModifierKeys.Control) != 0 ? 0 : cur / BytesPerRow * BytesPerRow;
			} else if (e.Key == Key.End) {
				next = (mods & ModifierKeys.Control) != 0
					? data.Length - 1
					: Math.Min(data.Length - 1, (cur / BytesPerRow * BytesPerRow) + BytesPerRow - 1);
			} else {
				next = Math.Clamp(cur + step, 0, data.Length - 1);
			}

			if ((mods & ModifierKeys.Shift) != 0 && selectionAnchorByte >= 0) {
				selectionEndByte = next;
			} else {
				selectionAnchorByte = next;
				selectionEndByte = next;
			}

			ScrollByteIntoView(next, onlyIfOutsideViewport: true);
			RaiseSelectionChanged();
			InvalidateVisual();
			e.Handled = true;
		}
	}

	private static bool IsAsciiWordChar(byte b) => b is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'0' and <= (byte)'9') or (byte)'_';

	private void EndDragSelection() {
		isDraggingSelection = false;
		StopDragAutoScroll();
		if (IsMouseCaptured) {
			ReleaseMouseCapture();
		}
	}

	private void StartDragAutoScroll(double deltaY) {
		dragAutoScrollDeltaY = deltaY;
		if (dragAutoScrollTimer is null) {
			dragAutoScrollTimer = new DispatcherTimer {
				Interval = TimeSpan.FromMilliseconds(45),
			};
			dragAutoScrollTimer.Tick += (_, _) => {
				if (!isDraggingSelection) {
					StopDragAutoScroll();
					return;
				}
				SetVerticalOffset(VerticalOffset + dragAutoScrollDeltaY);
				Point pt = Mouse.GetPosition(this);
				Point clamped = new(pt.X, Math.Clamp(pt.Y, HeaderHeightDip + 1.0, Math.Max(HeaderHeightDip + 1.0, ActualHeight - 1.0)));
				if (HitTestPoint(clamped, out int b, out _) && b != selectionEndByte) {
					selectionEndByte = b;
					RaiseSelectionChanged();
					InvalidateVisual();
				}
			};
		}
		if (!dragAutoScrollTimer.IsEnabled) {
			dragAutoScrollTimer.Start();
		}
	}

	private void StopDragAutoScroll() => dragAutoScrollTimer?.Stop();

	private Brush ResolveBrush(string resourceKey, Brush fallback) => TryFindResource(resourceKey) as Brush ?? fallback;

	private static Brush CreateAlphaBrush(Brush source, byte alpha) {
		Color baseColor = source is SolidColorBrush scb ? scb.Color : Colors.DodgerBlue;
		SolidColorBrush result = new(Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B));
		result.Freeze();
		return result;
	}

	// ==================== IScrollInfo 实现（高效视口虚拟化滚动） ====================

	public bool CanVerticallyScroll { get; set; } = true;

	public bool CanHorizontallyScroll { get; set; } = true;

	public double ExtentWidth { get; private set; }

	public double ExtentHeight { get; private set; }

	public double ViewportWidth { get; private set; }

	public double ViewportHeight { get; private set; }

	public double HorizontalOffset { get; private set; }

	public double VerticalOffset { get; private set; }

	public ScrollViewer? ScrollOwner { get; set; }

	public void LineUp() => SetVerticalOffset(VerticalOffset - RowHeightDip);

	public void LineDown() => SetVerticalOffset(VerticalOffset + RowHeightDip);

	public void LineLeft() => SetHorizontalOffset(HorizontalOffset - (charWidth * 3.0));

	public void LineRight() => SetHorizontalOffset(HorizontalOffset + (charWidth * 3.0));

	public void PageUp() => SetVerticalOffset(VerticalOffset - Math.Max(RowHeightDip, ViewportHeight - HeaderHeightDip));

	public void PageDown() => SetVerticalOffset(VerticalOffset + Math.Max(RowHeightDip, ViewportHeight - HeaderHeightDip));

	public void PageLeft() => SetHorizontalOffset(HorizontalOffset - Math.Max(charWidth * 4.0, ViewportWidth * 0.8));

	public void PageRight() => SetHorizontalOffset(HorizontalOffset + Math.Max(charWidth * 4.0, ViewportWidth * 0.8));

	public void MouseWheelUp() => SetVerticalOffset(VerticalOffset - (RowHeightDip * 3.0));

	public void MouseWheelDown() => SetVerticalOffset(VerticalOffset + (RowHeightDip * 3.0));

	public void MouseWheelLeft() => SetHorizontalOffset(HorizontalOffset - (charWidth * 6.0));

	public void MouseWheelRight() => SetHorizontalOffset(HorizontalOffset + (charWidth * 6.0));

	public void SetHorizontalOffset(double offset) {
		double clamped = Math.Clamp(offset, 0.0, Math.Max(0.0, ExtentWidth - ViewportWidth));
		if (Math.Abs(clamped - HorizontalOffset) > 0.1) {
			HorizontalOffset = clamped;
			ScrollOwner?.InvalidateScrollInfo();
			InvalidateVisual();
		}
	}

	public void SetVerticalOffset(double offset) {
		double clamped = Math.Clamp(offset, 0.0, Math.Max(0.0, ExtentHeight - ViewportHeight));
		if (Math.Abs(clamped - VerticalOffset) > 0.1) {
			VerticalOffset = clamped;
			ScrollOwner?.InvalidateScrollInfo();
			InvalidateVisual();
		}
	}

	public Rect MakeVisible(Visual visual, Rect rectangle) => rectangle;

	private void ClampOffsets() {
		HorizontalOffset = Math.Clamp(HorizontalOffset, 0.0, Math.Max(0.0, ExtentWidth - ViewportWidth));
		VerticalOffset = Math.Clamp(VerticalOffset, 0.0, Math.Max(0.0, ExtentHeight - ViewportHeight));
	}
}
