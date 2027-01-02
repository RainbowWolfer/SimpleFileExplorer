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

/// <summary>
/// 高性能自绘虚拟化多语言语法高亮代码预览控件：
/// - 仅绘制当前可见视口行（20 万行流畅滚动）；
/// - NoWrap 模式对超长单行做视口横向字符切片（2 MB 单行 .min.js 渲染 &lt; 1 ms）；
/// - WordWrap 模式维护折行前缀和并用二分查找定位，逻辑行号保持对齐；
/// - 完整支持字符级拖拽选区、双击选词、三击/点行号选行、Ctrl+C/A、方向键与页内查找高亮。
/// </summary>
public sealed class CodePreviewControl : FrameworkElement, IScrollInfo {
	public static readonly DependencyProperty TextSourceProperty = DependencyProperty.Register(
		nameof(TextSource),
		typeof(string),
		typeof(CodePreviewControl),
		new FrameworkPropertyMetadata(string.Empty, OnTextOrLanguageChanged)
	);

	public static readonly DependencyProperty LanguageIdProperty = DependencyProperty.Register(
		nameof(LanguageId),
		typeof(string),
		typeof(CodePreviewControl),
		new FrameworkPropertyMetadata("plaintext", OnTextOrLanguageChanged)
	);

	public static readonly DependencyProperty IsWordWrapEnabledProperty = DependencyProperty.Register(
		nameof(IsWordWrapEnabled),
		typeof(bool),
		typeof(CodePreviewControl),
		new FrameworkPropertyMetadata(false, OnLayoutOptionChanged)
	);

	public static readonly DependencyProperty ShowLineNumbersProperty = DependencyProperty.Register(
		nameof(ShowLineNumbers),
		typeof(bool),
		typeof(CodePreviewControl),
		new FrameworkPropertyMetadata(true, OnLayoutOptionChanged)
	);

	public static readonly DependencyProperty IsAutoHeightBlockProperty = DependencyProperty.Register(
		nameof(IsAutoHeightBlock),
		typeof(bool),
		typeof(CodePreviewControl),
		new FrameworkPropertyMetadata(false, OnLayoutOptionChanged)
	);

	private static readonly Typeface MonoTypeface = new(
		new FontFamily("Consolas, Cascadia Mono, Courier New, Microsoft YaHei UI"),
		FontStyles.Normal,
		FontWeights.Normal,
		FontStretches.Normal
	);

	private const double FontSizeDip = 12.0;
	private const double RowHeightDip = 20.0;
	private const double TextTopPaddingDip = 6.0;
	private const double TextBottomPaddingDip = 8.0;
	private const double CodeLeftPaddingDip = 10.0;
	private const double CodeRightPaddingDip = 16.0;
	private const double GutterLeftPadDip = 8.0;
	private const double GutterRightPadDip = 8.0;
	private const int MaxHorizontalSliceMarginChars = 16;

	private readonly struct WrapSegment {
		public int StartCharInLine { get; }
		public int Length { get; }

		public WrapSegment(int startCharInLine, int length) {
			StartCharInLine = startCharInLine;
			Length = length;
		}
	}

	private SyntaxDocumentModel document;
	private readonly List<SyntaxSpan> reusableSpans = new(64);
	private Brush[] tokenBrushes = [];
	private Brush plainTextBrush = Brushes.White;
	private Brush lineNumberBrush = Brushes.Gray;
	private Brush gutterBgBrush = Brushes.Transparent;
	private Brush gutterBorderBrush = Brushes.Transparent;
	private Brush selectionBrush = Brushes.SteelBlue;
	private Brush findMatchBgBrush = Brushes.Goldenrod;
	private Brush findMatchBorderBrush = Brushes.Gold;
	private Brush findActiveBgBrush = Brushes.DarkOrange;
	private Brush findActiveBorderBrush = Brushes.Orange;
	private Pen gutterBorderPen = new(Brushes.Transparent, 1.0);
	private Pen findMatchBorderPen = new(Brushes.Gold, 1.0);
	private Pen findActiveBorderPen = new(Brushes.Orange, 1.0);
	private readonly Dictionary<int, FormattedText> lineNumberFtCache = new(128);
	private double cachedLineNumberCacheDpi = -1.0;
	private Brush? cachedLineNumberCacheBrush;
	private GlyphTypeface? asciiGlyphTypeface;
	private ushort[] asciiGlyphMap = [];
	private double asciiGlyphAdvanceDip;
	private double asciiBaselineOffsetDip;

	private double charWidth = 6.6;
	private double gutterWidthDip = 36.0;
	private double dpiScale = 1.0;

	// 折行布局缓存（仅 IsWordWrapEnabled == true 时填充）
	private int[] wrapPrefixVisualRows = [];
	private int totalVisualRows = 1;
	private double cachedWrapWidth = -1.0;
	private List<WrapSegment>[]? cachedLineSegments;

	// 选区（基于 document.Text 的绝对字符偏移）
	private int selectionAnchorOffset = -1;
	private int selectionEndOffset = -1;
	private bool isDraggingSelection;
	private bool isDraggingFromGutter;
	private int dragGutterAnchorLine = -1;
	private DispatcherTimer? dragAutoScrollTimer;
	private double dragAutoScrollDeltaY;
	private double dragAutoScrollDeltaX;

	// 查找高亮
	private IReadOnlyList<int> findMatchOffsets = [];
	private int findMatchLength;
	private int activeFindMatchIndex = -1;

	private bool themeHooked;

	public string TextSource {
		get => (string)GetValue(TextSourceProperty);
		set => SetValue(TextSourceProperty, value);
	}

	public string LanguageId {
		get => (string)GetValue(LanguageIdProperty);
		set => SetValue(LanguageIdProperty, value);
	}

	public bool IsWordWrapEnabled {
		get => (bool)GetValue(IsWordWrapEnabledProperty);
		set => SetValue(IsWordWrapEnabledProperty, value);
	}

	public bool ShowLineNumbers {
		get => (bool)GetValue(ShowLineNumbersProperty);
		set => SetValue(ShowLineNumbersProperty, value);
	}

	public bool IsAutoHeightBlock {
		get => (bool)GetValue(IsAutoHeightBlockProperty);
		set => SetValue(IsAutoHeightBlockProperty, value);
	}

	public bool HasSelection =>
		document.Text.Length > 0
		&& selectionAnchorOffset >= 0
		&& selectionEndOffset >= 0
		&& selectionAnchorOffset != selectionEndOffset;

	public int SelectionStartOffset => HasSelection ? Math.Min(selectionAnchorOffset, selectionEndOffset) : -1;

	public int SelectionEndOffset => HasSelection ? Math.Max(selectionAnchorOffset, selectionEndOffset) : -1;

	public int LogicalLineCount => document.LineCount;

	private readonly TouchTapHoldRecognizer touchRecognizer;

	public event Action? SelectionChanged;

	public CodePreviewControl() {
		Focusable = true;
		ClipToBounds = true;
		SnapsToDevicePixels = true;
		IsManipulationEnabled = true;
		Cursor = Cursors.IBeam;

		touchRecognizer = new TouchTapHoldRecognizer(
			this,
			onTap: pos => {
				_ = Focus();
				if (HasSelection) {
					ClearSelection();
				}
			},
			onDoubleTap: pos => {
				_ = Focus();
				(_, int charOffset, _) = HitTestPoint(pos);
				SelectWordAt(charOffset);
			},
			onLongPress: pos => OpenContextMenuAt(pos)
		);

		document = SyntaxHighlightingEngine.Instance.BuildDocumentModel(string.Empty, "plaintext");
		RefreshThemeBrushes();
		MeasureFontMetrics();

		Loaded += (_, _) => {
			if (!themeHooked) {
				ThemeManager.Instance.ThemeChanged += OnThemeChanged;
				themeHooked = true;
			}
			RefreshThemeBrushes();
			MeasureFontMetrics();
			InvalidateWrapCache();
			RecalculateMetrics();
			InvalidateVisual();
		};
		Unloaded += (_, _) => {
			if (themeHooked) {
				ThemeManager.Instance.ThemeChanged -= OnThemeChanged;
				themeHooked = false;
			}
			StopDragAutoScroll();
		};
	}

	private static void OnTextOrLanguageChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is not CodePreviewControl ctrl) {
			return;
		}
		if (e.Property == TextSourceProperty) {
			ctrl.ApplyTextAndLanguage((string?)e.OldValue, (string?)e.NewValue, ctrl.LanguageId, isTextChange: true);
		} else {
			ctrl.ApplyTextAndLanguage(ctrl.TextSource, ctrl.TextSource, (string?)e.NewValue, isTextChange: false);
		}
	}

	private static void OnLayoutOptionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is not CodePreviewControl ctrl) {
			return;
		}
		ctrl.InvalidateWrapCache();
		ctrl.RecalculateMetrics();
		ctrl.InvalidateMeasure();
		ctrl.ScrollOwner?.InvalidateScrollInfo();
		ctrl.InvalidateVisual();
	}

	private void ApplyTextAndLanguage(string? previousText, string? newText, string? languageId, bool isTextChange) {
		string resolvedText = newText ?? string.Empty;
		string resolvedLang = string.IsNullOrWhiteSpace(languageId) ? "plaintext" : languageId;

		bool preserveViewport = !isTextChange || IsIncrementalAppend(previousText, resolvedText);
		int prevLineCount = document.LineCount;

		document = SyntaxHighlightingEngine.Instance.BuildDocumentModel(resolvedText, resolvedLang);
		InvalidateWrapCache();

		if (!preserveViewport) {
			selectionAnchorOffset = -1;
			selectionEndOffset = -1;
			findMatchOffsets = [];
			findMatchLength = 0;
			activeFindMatchIndex = -1;
			VerticalOffset = 0.0;
			HorizontalOffset = 0.0;
			SelectionChanged?.Invoke();
		} else if (selectionAnchorOffset >= 0 || selectionEndOffset >= 0) {
			selectionAnchorOffset = Math.Clamp(selectionAnchorOffset, 0, resolvedText.Length);
			selectionEndOffset = Math.Clamp(selectionEndOffset, 0, resolvedText.Length);
		}

		RecalculateMetrics();
		if (IsAutoHeightBlock || prevLineCount != document.LineCount) {
			InvalidateMeasure();
		}
		ScrollOwner?.InvalidateScrollInfo();
		InvalidateVisual();
	}

	private static bool IsIncrementalAppend(string? previous, string next) {
		if (string.IsNullOrEmpty(previous) || next.Length < previous.Length) {
			return false;
		}
		int checkLen = Math.Min(previous.Length, 128);
		return previous.AsSpan(0, checkLen).SequenceEqual(next.AsSpan(0, checkLen));
	}

	private void OnThemeChanged() {
		if (!Dispatcher.CheckAccess()) {
			_ = Dispatcher.BeginInvoke(() => {
				RefreshThemeBrushes();
				InvalidateVisual();
			});
			return;
		}
		RefreshThemeBrushes();
		InvalidateVisual();
	}

	private sealed record ThemePaletteCache(
		bool IsDark,
		Brush[] TokenBrushes,
		Brush PlainTextBrush,
		Brush LineNumberBrush,
		Brush GutterBgBrush,
		Brush GutterBorderBrush,
		Brush SelectionBrush,
		Brush FindMatchBgBrush,
		Brush FindMatchBorderBrush,
		Brush FindActiveBgBrush,
		Brush FindActiveBorderBrush,
		Pen GutterBorderPen,
		Pen FindMatchBorderPen,
		Pen FindActiveBorderPen
	);

	private static ThemePaletteCache? cachedThemePalette;

	private void RefreshThemeBrushes() {
		bool isDark = ThemeManager.Instance.IsDark;
		ThemePaletteCache? cached = cachedThemePalette;
		if (cached is null || cached.IsDark != isDark) {
			Brush[] table = new Brush[14];
			table[(int)SyntaxTokenKind.Plain] = ResolveFrozenBrush("Brush.Syntax.Plain", isDark ? Color.FromRgb(243, 244, 246) : Color.FromRgb(17, 24, 39));
			table[(int)SyntaxTokenKind.Comment] = ResolveFrozenBrush("Brush.Syntax.Comment", isDark ? Color.FromRgb(106, 153, 85) : Color.FromRgb(46, 125, 50));
			table[(int)SyntaxTokenKind.Keyword] = ResolveFrozenBrush("Brush.Syntax.Keyword", isDark ? Color.FromRgb(86, 156, 214) : Color.FromRgb(5, 80, 174));
			table[(int)SyntaxTokenKind.ControlKeyword] = ResolveFrozenBrush("Brush.Syntax.ControlKeyword", isDark ? Color.FromRgb(197, 134, 192) : Color.FromRgb(130, 80, 223));
			table[(int)SyntaxTokenKind.Type] = ResolveFrozenBrush("Brush.Syntax.Type", isDark ? Color.FromRgb(78, 201, 176) : Color.FromRgb(14, 116, 144));
			table[(int)SyntaxTokenKind.Function] = ResolveFrozenBrush("Brush.Syntax.Function", isDark ? Color.FromRgb(220, 220, 170) : Color.FromRgb(121, 94, 38));
			table[(int)SyntaxTokenKind.String] = ResolveFrozenBrush("Brush.Syntax.String", isDark ? Color.FromRgb(206, 145, 120) : Color.FromRgb(163, 21, 21));
			table[(int)SyntaxTokenKind.Number] = ResolveFrozenBrush("Brush.Syntax.Number", isDark ? Color.FromRgb(181, 206, 168) : Color.FromRgb(9, 134, 88));
			table[(int)SyntaxTokenKind.Attribute] = ResolveFrozenBrush("Brush.Syntax.Attribute", isDark ? Color.FromRgb(156, 220, 254) : Color.FromRgb(3, 105, 161));
			table[(int)SyntaxTokenKind.Preprocessor] = ResolveFrozenBrush("Brush.Syntax.Preprocessor", isDark ? Color.FromRgb(167, 139, 250) : Color.FromRgb(109, 40, 217));
			table[(int)SyntaxTokenKind.Operator] = ResolveFrozenBrush("Brush.Syntax.Operator", isDark ? Color.FromRgb(156, 163, 175) : Color.FromRgb(71, 84, 103));
			table[(int)SyntaxTokenKind.DiffAdded] = ResolveFrozenBrush("Brush.Syntax.DiffAdded", isDark ? Color.FromRgb(110, 231, 183) : Color.FromRgb(22, 101, 52));
			table[(int)SyntaxTokenKind.DiffDeleted] = ResolveFrozenBrush("Brush.Syntax.DiffDeleted", isDark ? Color.FromRgb(252, 165, 165) : Color.FromRgb(185, 28, 28));
			table[(int)SyntaxTokenKind.Warning] = ResolveFrozenBrush("Brush.Syntax.Warning", isDark ? Color.FromRgb(252, 211, 77) : Color.FromRgb(180, 83, 9));

			Brush lnBrush = ResolveFrozenBrush("Brush.Syntax.LineNumber", isDark ? Color.FromRgb(110, 118, 129) : Color.FromRgb(140, 149, 159));
			Brush gBgBrush = ResolveFrozenBrush("Brush.Syntax.GutterBackground", isDark ? Color.FromRgb(20, 22, 27) : Color.FromRgb(246, 247, 249));
			Brush gBdBrush = ResolveFrozenBrush("Brush.Border.Subtle", isDark ? Color.FromRgb(39, 43, 52) : Color.FromRgb(228, 231, 236));
			Brush selBrush = ResolveFrozenBrush("Brush.Syntax.SelectionBackground", isDark ? Color.FromArgb(102, 59, 130, 246) : Color.FromArgb(77, 37, 99, 235));
			Brush fmBg = ResolveFrozenBrush("Brush.Highlight.FindMatch.Background", isDark ? Color.FromArgb(89, 217, 119, 6) : Color.FromRgb(254, 240, 138));
			Brush fmBd = ResolveFrozenBrush("Brush.Highlight.FindMatch.Border", isDark ? Color.FromArgb(115, 245, 158, 11) : Color.FromRgb(234, 179, 8));
			Brush faBg = ResolveFrozenBrush("Brush.Highlight.FindMatch.ActiveBackground", isDark ? Color.FromArgb(194, 180, 83, 9) : Color.FromRgb(253, 186, 116));
			Brush faBd = ResolveFrozenBrush("Brush.Highlight.FindMatch.ActiveBorder", isDark ? Color.FromRgb(251, 191, 36) : Color.FromRgb(217, 119, 6));

			Pen gPen = new(gBdBrush, 1.0);
			gPen.Freeze();
			Pen fmPen = new(fmBd, 1.0);
			fmPen.Freeze();
			Pen faPen = new(faBd, 1.0);
			faPen.Freeze();

			cached = new ThemePaletteCache(
				isDark,
				table,
				table[(int)SyntaxTokenKind.Plain],
				lnBrush,
				gBgBrush,
				gBdBrush,
				selBrush,
				fmBg,
				fmBd,
				faBg,
				faBd,
				gPen,
				fmPen,
				faPen
			);
			cachedThemePalette = cached;
		}

		tokenBrushes = cached.TokenBrushes;
		plainTextBrush = cached.PlainTextBrush;
		lineNumberBrush = cached.LineNumberBrush;
		gutterBgBrush = cached.GutterBgBrush;
		gutterBorderBrush = cached.GutterBorderBrush;
		selectionBrush = cached.SelectionBrush;
		findMatchBgBrush = cached.FindMatchBgBrush;
		findMatchBorderBrush = cached.FindMatchBorderBrush;
		findActiveBgBrush = cached.FindActiveBgBrush;
		findActiveBorderBrush = cached.FindActiveBorderBrush;
		gutterBorderPen = cached.GutterBorderPen;
		findMatchBorderPen = cached.FindMatchBorderPen;
		findActiveBorderPen = cached.FindActiveBorderPen;
		lineNumberFtCache.Clear();
	}

	private Brush ResolveFrozenBrush(string resourceKey, Color fallback) {
		if (TryFindResource(resourceKey) is SolidColorBrush scb) {
			return scb;
		}
		if (Application.Current?.TryFindResource(resourceKey) is SolidColorBrush appScb) {
			return appScb;
		}
		SolidColorBrush created = new(fallback);
		created.Freeze();
		return created;
	}

	private void MeasureFontMetrics() {
		DpiScale dpi = VisualTreeHelper.GetDpi(this);
		dpiScale = dpi.PixelsPerDip > 0.0 ? dpi.PixelsPerDip : 1.0;
		FormattedText probe = new(
			"00000000",
			CultureInfo.InvariantCulture,
			FlowDirection.LeftToRight,
			MonoTypeface,
			FontSizeDip,
			Brushes.White,
			dpiScale
		);
		charWidth = Math.Max(5.5, probe.WidthIncludingTrailingWhitespace / 8.0);
		InitializeAsciiGlyphFastPath();
		RecalculateMetrics();
	}

	private void InitializeAsciiGlyphFastPath() {
		Typeface consolas = new(
			new FontFamily("Consolas"),
			FontStyles.Normal,
			FontWeights.Normal,
			FontStretches.Normal
		);
		if (!consolas.TryGetGlyphTypeface(out GlyphTypeface? gtf) || gtf is null) {
			asciiGlyphTypeface = null;
			asciiGlyphMap = [];
			return;
		}

		ushort[] map = new ushort[128];
		for (int c = 0x20; c <= 0x7E; c++) {
			if (!gtf.CharacterToGlyphMap.TryGetValue(c, out ushort gi) || gi == 0) {
				asciiGlyphTypeface = null;
				asciiGlyphMap = [];
				return;
			}
			map[c] = gi;
		}

		double expectedAdv = gtf.AdvanceWidths[map['0']] * FontSizeDip;
		if (expectedAdv <= 0.0) {
			asciiGlyphTypeface = null;
			asciiGlyphMap = [];
			return;
		}
		for (int c = 0x20; c <= 0x7E; c++) {
			double adv = gtf.AdvanceWidths[map[c]] * FontSizeDip;
			if (Math.Abs(adv - expectedAdv) > 0.02) {
				asciiGlyphTypeface = null;
				asciiGlyphMap = [];
				return;
			}
		}

		asciiGlyphTypeface = gtf;
		asciiGlyphMap = map;
		asciiGlyphAdvanceDip = expectedAdv;
		charWidth = Math.Max(5.5, expectedAdv);
		asciiBaselineOffsetDip = Math.Max(FontSizeDip, ((RowHeightDip - (gtf.Height * FontSizeDip)) * 0.5) + (gtf.Baseline * FontSizeDip));
	}

	private static bool IsPurePrintableAscii(ReadOnlySpan<char> text) {
		if (text.IsEmpty) {
			return false;
		}
		for (int i = 0; i < text.Length; i++) {
			char c = text[i];
			if (c < 0x20 || c > 0x7E) {
				return false;
			}
		}
		return true;
	}

	private void DrawAsciiRun(DrawingContext dc, ReadOnlySpan<char> chars, Brush brush, double x, double baselineY) {
		if (asciiGlyphTypeface is null || chars.IsEmpty) {
			return;
		}
		bool hasNonSpace = false;
		for (int i = 0; i < chars.Length; i++) {
			if (chars[i] != ' ') {
				hasNonSpace = true;
				break;
			}
		}
		if (!hasNonSpace) {
			return;
		}

		ushort[] indices = new ushort[chars.Length];
		double[] advances = new double[chars.Length];
		double adv = asciiGlyphAdvanceDip;
		for (int i = 0; i < chars.Length; i++) {
			indices[i] = asciiGlyphMap[chars[i]];
			advances[i] = adv;
		}

		GlyphRun run = new(
			asciiGlyphTypeface,
			bidiLevel: 0,
			isSideways: false,
			renderingEmSize: FontSizeDip,
			pixelsPerDip: (float)dpiScale,
			glyphIndices: indices,
			baselineOrigin: new Point(x, baselineY),
			advanceWidths: advances,
			glyphOffsets: null,
			characters: null,
			deviceFontName: null,
			clusterMap: null,
			caretStops: null,
			language: null
		);
		dc.DrawGlyphRun(brush, run);
	}

	private void DrawAsciiHighlightedSlice(
		DrawingContext dc,
		ReadOnlySpan<char> fullLine,
		int sliceStart,
		int sliceEnd,
		double sliceOriginX,
		double rowTop
	) {
		double baselineY = rowTop + asciiBaselineOffsetDip;
		int cursor = sliceStart;
		for (int t = 0; t < reusableSpans.Count; t++) {
			SyntaxSpan span = reusableSpans[t];
			int spanStart = span.Start;
			int spanEnd = spanStart + span.Length;
			if (spanEnd <= cursor) {
				continue;
			}
			if (spanStart >= sliceEnd) {
				break;
			}
			int clampedStart = Math.Max(spanStart, cursor);
			int clampedEnd = Math.Min(spanEnd, sliceEnd);
			if (clampedStart > cursor) {
				double gapX = sliceOriginX + ((cursor - sliceStart) * asciiGlyphAdvanceDip);
				DrawAsciiRun(dc, fullLine.Slice(cursor, clampedStart - cursor), plainTextBrush, gapX, baselineY);
			}
			if (clampedEnd > clampedStart) {
				Brush spanBrush = (uint)span.Kind < (uint)tokenBrushes.Length
					? tokenBrushes[(int)span.Kind]
					: plainTextBrush;
				double runX = sliceOriginX + ((clampedStart - sliceStart) * asciiGlyphAdvanceDip);
				DrawAsciiRun(dc, fullLine.Slice(clampedStart, clampedEnd - clampedStart), spanBrush, runX, baselineY);
			}
			cursor = clampedEnd;
		}
		if (cursor < sliceEnd) {
			double tailX = sliceOriginX + ((cursor - sliceStart) * asciiGlyphAdvanceDip);
			DrawAsciiRun(dc, fullLine.Slice(cursor, sliceEnd - cursor), plainTextBrush, tailX, baselineY);
		}
	}

	private void InvalidateWrapCache() {
		cachedWrapWidth = -1.0;
		wrapPrefixVisualRows = [];
		cachedLineSegments = null;
		totalVisualRows = Math.Max(1, document.LineCount);
	}

	private void ComputeGutterWidth() {
		if (!ShowLineNumbers) {
			gutterWidthDip = 0.0;
			return;
		}
		int digits = Math.Max(2, document.LineCount.ToString(CultureInfo.InvariantCulture).Length);
		gutterWidthDip = Math.Ceiling(GutterLeftPadDip + (digits * charWidth) + GutterRightPadDip);
	}

	private double GetCodeOriginX() => gutterWidthDip + CodeLeftPaddingDip;

	private double GetAvailableCodeWidth() {
		double vw = ViewportWidth > 0.0 ? ViewportWidth : ActualWidth;
		return Math.Max(charWidth * 8.0, vw - GetCodeOriginX() - CodeRightPaddingDip);
	}

	private void EnsureWrapCache(double availableWidth) {
		if (!IsWordWrapEnabled) {
			totalVisualRows = Math.Max(1, document.LineCount);
			return;
		}
		double quantized = Math.Max(charWidth * 8.0, Math.Floor(availableWidth));
		if (cachedLineSegments is not null && Math.Abs(cachedWrapWidth - quantized) < 1.0) {
			return;
		}

		cachedWrapWidth = quantized;
		int maxCols = Math.Max(8, (int)Math.Floor(quantized / charWidth));
		int lineCount = document.LineCount;
		int[] prefix = new int[lineCount + 1];
		List<WrapSegment>[] segments = new List<WrapSegment>[lineCount];

		int running = 0;
		for (int lineIdx = 0; lineIdx < lineCount; lineIdx++) {
			prefix[lineIdx] = running;
			ReadOnlySpan<char> line = document.GetLineSpan(lineIdx);
			if (line.IsEmpty) {
				running++;
				continue;
			}
			// 绝大多数未超宽的短行直接零分配跳过，只给真正需要折行的行建 List
			if (EstimateVisualColumns(line) <= maxCols) {
				running++;
				continue;
			}
			List<WrapSegment> lineSegs = WrapLineToSegments(line, maxCols);
			segments[lineIdx] = lineSegs;
			running += lineSegs.Count;
		}
		prefix[lineCount] = running;
		wrapPrefixVisualRows = prefix;
		cachedLineSegments = segments;
		totalVisualRows = Math.Max(1, running);
	}

	private static int EstimateVisualColumns(ReadOnlySpan<char> line) {
		int cols = 0;
		for (int i = 0; i < line.Length; i++) {
			char c = line[i];
			if (char.IsHighSurrogate(c) && i + 1 < line.Length && char.IsLowSurrogate(line[i + 1])) {
				cols += 2;
				i++;
				continue;
			}
			cols += IsWideChar(c) ? 2 : 1;
		}
		return cols;
	}

	private static bool IsWideChar(char c) =>
		c is (>= '\u1100' and <= '\u115F')
			or (>= '\u2E80' and <= '\uA4CF')
			or (>= '\uAC00' and <= '\uD7A3')
			or (>= '\uF900' and <= '\uFAFF')
			or (>= '\uFE10' and <= '\uFE6F')
			or (>= '\uFF00' and <= '\uFF60')
			or (>= '\uFFE0' and <= '\uFFE6');

	private static List<WrapSegment> WrapLineToSegments(ReadOnlySpan<char> line, int maxCols) {
		List<WrapSegment> segs = [];
		int start = 0;
		int col = 0;
		int i = 0;
		while (i < line.Length) {
			int stepChars = 1;
			int stepCols = 1;
			char c = line[i];
			if (char.IsHighSurrogate(c) && i + 1 < line.Length && char.IsLowSurrogate(line[i + 1])) {
				stepChars = 2;
				stepCols = 2;
			} else if (IsWideChar(c)) {
				stepCols = 2;
			}

			if (col + stepCols > maxCols && i > start) {
				segs.Add(new WrapSegment(start, i - start));
				start = i;
				col = 0;
			}
			col += stepCols;
			i += stepChars;
		}
		if (start < line.Length) {
			segs.Add(new WrapSegment(start, line.Length - start));
		}
		if (segs.Count == 0) {
			segs.Add(new WrapSegment(0, 0));
		}
		return segs;
	}

	private void RecalculateMetrics() {
		ComputeGutterWidth();
		if (IsWordWrapEnabled) {
			double wrapW = GetAvailableCodeWidth();
			EnsureWrapCache(wrapW);
			ExtentWidth = Math.Max(ViewportWidth, gutterWidthDip + CodeLeftPaddingDip + CodeRightPaddingDip);
			ExtentHeight = TextTopPaddingDip + (totalVisualRows * RowHeightDip) + TextBottomPaddingDip;
			HorizontalOffset = 0.0;
		} else {
			totalVisualRows = Math.Max(1, document.LineCount);
			// 对极长行限制合理的滚动宽度测量开销
			int maxVisualCols = Math.Min(document.MaxLineLength + 4, 8192);
			double contentW = GetCodeOriginX() + (maxVisualCols * charWidth) + CodeRightPaddingDip;
			if (document.MaxLineLength > 8192) {
				contentW = GetCodeOriginX() + (document.MaxLineLength * charWidth) + CodeRightPaddingDip;
			}
			ExtentWidth = Math.Ceiling(contentW);
			ExtentHeight = TextTopPaddingDip + (totalVisualRows * RowHeightDip) + TextBottomPaddingDip;
		}
		ClampOffsets();
	}

	public void SetSearchHighlights(IReadOnlyList<int> matchOffsets, int matchLength, int activeIndex) {
		findMatchOffsets = matchOffsets ?? [];
		findMatchLength = Math.Max(0, matchLength);
		activeFindMatchIndex = (activeIndex >= 0 && activeIndex < findMatchOffsets.Count) ? activeIndex : -1;
		InvalidateVisual();
	}

	public void ScrollOffsetIntoView(int charOffset, int matchLength, bool onlyIfOutsideViewport = true) {
		if (document.Text.Length == 0 || charOffset < 0) {
			return;
		}
		int clamped = Math.Clamp(charOffset, 0, Math.Max(0, document.Text.Length - 1));
		int lineIdx = document.FindLineIndexByCharOffset(clamped);
		SyntaxLineSlice slice = document.GetLineSlice(lineIdx);
		int colOffset = Math.Clamp(clamped - slice.StartOffset, 0, slice.Length);

		int visualRow = lineIdx;
		int subStartCol = 0;
		if (IsWordWrapEnabled && cachedLineSegments is not null && lineIdx < wrapPrefixVisualRows.Length - 1) {
			visualRow = wrapPrefixVisualRows[lineIdx];
			List<WrapSegment>? segs = cachedLineSegments[lineIdx];
			if (segs is not null) {
				for (int s = 0; s < segs.Count; s++) {
					if (colOffset >= segs[s].StartCharInLine && colOffset < segs[s].StartCharInLine + Math.Max(1, segs[s].Length)) {
						visualRow += s;
						subStartCol = segs[s].StartCharInLine;
						break;
					}
				}
			}
		}

		double rowTop = TextTopPaddingDip + (visualRow * RowHeightDip);
		double rowBottom = rowTop + RowHeightDip;
		double viewH = Math.Max(RowHeightDip, ViewportHeight);

		if (!onlyIfOutsideViewport || rowTop < VerticalOffset + 12.0 || rowBottom > VerticalOffset + viewH - 16.0) {
			double anchorRatio = viewH > 0.0 ? (viewH * 0.35) : 48.0;
			SetVerticalOffset(Math.Max(0.0, rowTop - anchorRatio));
		}

		if (!IsWordWrapEnabled) {
			ReadOnlySpan<char> lineSpan = document.GetLineSpan(lineIdx);
			double xLeft = GetCodeOriginX() + (ComputeColumnWidthInChars(lineSpan, colOffset - subStartCol) * charWidth);
			double xRight = xLeft + (Math.Max(1, matchLength) * charWidth);
			double viewW = Math.Max(charWidth * 8.0, ViewportWidth);
			if (!onlyIfOutsideViewport || xLeft < HorizontalOffset + gutterWidthDip + 12.0 || xRight > HorizontalOffset + viewW - 20.0) {
				SetHorizontalOffset(xLeft < gutterWidthDip + 100.0 ? 0.0 : Math.Max(0.0, xLeft - gutterWidthDip - 80.0));
			}
		}
		InvalidateVisual();
	}

	public string GetSelectedText() {
		if (!HasSelection) {
			return string.Empty;
		}
		int start = SelectionStartOffset;
		int len = SelectionEndOffset - start;
		return document.Text.Substring(start, len);
	}

	public string GetSelectedSingleLineText() {
		string sel = GetSelectedText();
		if (sel.Length == 0 || sel.Contains('\n') || sel.Contains('\r')) {
			return string.Empty;
		}
		return sel;
	}

	public void SelectAll() {
		if (document.Text.Length == 0) {
			return;
		}
		selectionAnchorOffset = 0;
		selectionEndOffset = document.Text.Length;
		SelectionChanged?.Invoke();
		InvalidateVisual();
	}

	public void ClearSelection() {
		if (selectionAnchorOffset < 0 && selectionEndOffset < 0) {
			return;
		}
		selectionAnchorOffset = -1;
		selectionEndOffset = -1;
		SelectionChanged?.Invoke();
		InvalidateVisual();
	}

	public bool CopySelectionToClipboard() {
		if (!HasSelection) {
			return false;
		}
		try {
			Clipboard.SetDataObject(GetSelectedText(), true);
			return true;
		} catch {
			return false;
		}
	}

	private static double ComputeColumnWidthInChars(ReadOnlySpan<char> line, int charIndex) {
		int limit = Math.Clamp(charIndex, 0, line.Length);
		double cols = 0.0;
		for (int i = 0; i < limit; i++) {
			char c = line[i];
			if (char.IsHighSurrogate(c) && i + 1 < limit && char.IsLowSurrogate(line[i + 1])) {
				cols += 2.0;
				i++;
				continue;
			}
			cols += IsWideChar(c) ? 2.0 : 1.0;
		}
		return cols;
	}

	private static int FindCharIndexByVisualColumn(ReadOnlySpan<char> line, double targetCol) {
		if (line.IsEmpty || targetCol <= 0.0) {
			return 0;
		}
		double cols = 0.0;
		int i = 0;
		while (i < line.Length) {
			int stepChars = 1;
			double stepCols = 1.0;
			char c = line[i];
			if (char.IsHighSurrogate(c) && i + 1 < line.Length && char.IsLowSurrogate(line[i + 1])) {
				stepChars = 2;
				stepCols = 2.0;
			} else if (IsWideChar(c)) {
				stepCols = 2.0;
			}
			if (targetCol < cols + (stepCols * 0.5)) {
				return i;
			}
			cols += stepCols;
			i += stepChars;
		}
		return line.Length;
	}

	private int FindFirstLogicalLineForVisualRow(int visualRow) {
		if (!IsWordWrapEnabled || wrapPrefixVisualRows.Length <= 1) {
			return Math.Clamp(visualRow, 0, Math.Max(0, document.LineCount - 1));
		}
		int low = 0;
		int high = document.LineCount - 1;
		while (low <= high) {
			int mid = low + ((high - low) >> 1);
			int rowStart = wrapPrefixVisualRows[mid];
			int rowEnd = wrapPrefixVisualRows[mid + 1];
			if (visualRow < rowStart) {
				high = mid - 1;
			} else if (visualRow >= rowEnd) {
				low = mid + 1;
			} else {
				return mid;
			}
		}
		return Math.Clamp(low, 0, Math.Max(0, document.LineCount - 1));
	}

	private (int LineIndex, int CharOffset, bool InGutter) HitTestPoint(Point pt) {
		double codeX = GetCodeOriginX();
		bool inGutter = ShowLineNumbers && pt.X < gutterWidthDip;

		int visualRow = (int)Math.Floor((pt.Y - TextTopPaddingDip + VerticalOffset) / RowHeightDip);
		visualRow = Math.Clamp(visualRow, 0, Math.Max(0, totalVisualRows - 1));

		int lineIdx = FindFirstLogicalLineForVisualRow(visualRow);
		SyntaxLineSlice slice = document.GetLineSlice(lineIdx);
		ReadOnlySpan<char> line = document.GetLineSpan(lineIdx);

		int segStart = 0;
		int segLen = line.Length;
		if (IsWordWrapEnabled && cachedLineSegments is not null && lineIdx < wrapPrefixVisualRows.Length - 1) {
			List<WrapSegment>? segs = cachedLineSegments[lineIdx];
			int subIdx = visualRow - wrapPrefixVisualRows[lineIdx];
			if (segs is not null && (uint)subIdx < (uint)segs.Count) {
				segStart = segs[subIdx].StartCharInLine;
				segLen = segs[subIdx].Length;
			}
		}

		double relX = IsWordWrapEnabled
			? (pt.X - codeX)
			: (pt.X + HorizontalOffset - codeX);
		int localCol = FindCharIndexByVisualColumn(line.Slice(segStart, segLen), relX / charWidth);
		int absOffset = slice.StartOffset + segStart + localCol;
		return (lineIdx, Math.Clamp(absOffset, 0, document.Text.Length), inGutter);
	}

	protected override Size MeasureOverride(Size availableSize) {
		double width = double.IsFinite(availableSize.Width) && availableSize.Width > 0.0
			? availableSize.Width
			: 320.0;
		ComputeGutterWidth();
		if (IsWordWrapEnabled) {
			EnsureWrapCache(Math.Max(charWidth * 8.0, width - GetCodeOriginX() - CodeRightPaddingDip));
		} else {
			totalVisualRows = Math.Max(1, document.LineCount);
		}
		double neededHeight = TextTopPaddingDip + (totalVisualRows * RowHeightDip) + TextBottomPaddingDip;
		if (IsAutoHeightBlock) {
			ViewportWidth = width;
			ViewportHeight = neededHeight;
			ExtentHeight = neededHeight;
			return new Size(width, neededHeight);
		}
		// 非自增高模式：若父容器有明确有限高度（如 MaxHeight="360" 的 JSON 预览区），按内容实际高度与上限取小值，防止塌缩为 1 行
		if (double.IsFinite(availableSize.Height) && availableSize.Height > 0.0) {
			double desiredHeight = Math.Min(availableSize.Height, neededHeight);
			ViewportWidth = width;
			ViewportHeight = desiredHeight;
			ExtentHeight = neededHeight;
			return new Size(width, desiredHeight);
		}
		return new Size(width, Math.Min(360.0, neededHeight));
	}

	protected override void OnRender(DrawingContext dc) {
		double width = ActualWidth;
		double height = ActualHeight;
		if (width <= 1.0 || height <= 1.0) {
			return;
		}

		if (IsWordWrapEnabled) {
			EnsureWrapCache(GetAvailableCodeWidth());
		}

		// 1. 透明背景保证全区域可命中鼠标事件
		dc.DrawRectangle(Brushes.Transparent, null, new Rect(0.0, 0.0, width, height));

		// 2. 左侧固定行号栏底色与分割线
		if (ShowLineNumbers && gutterWidthDip > 0.0) {
			dc.DrawRectangle(gutterBgBrush, null, new Rect(0.0, 0.0, gutterWidthDip, height));
			double gx = Math.Floor(gutterWidthDip) - 0.5;
			dc.DrawLine(gutterBorderPen, new Point(gx, 0.0), new Point(gx, height));
		}

		if (document.LineCount == 0) {
			return;
		}

		// 计算当前可见视口行范围
		int firstVisualRow = Math.Max(0, (int)Math.Floor((VerticalOffset - TextTopPaddingDip) / RowHeightDip));
		int lastVisualRow = Math.Min(totalVisualRows - 1, (int)Math.Ceiling((VerticalOffset + height - TextTopPaddingDip) / RowHeightDip));
		if (lastVisualRow < firstVisualRow) {
			return;
		}

		double codeOriginX = GetCodeOriginX();
		double codeClipX = ShowLineNumbers ? gutterWidthDip : 0.0;
		double codeClipWidth = Math.Max(0.0, width - codeClipX);

		int selStart = SelectionStartOffset;
		int selEnd = SelectionEndOffset;
		bool hasSel = selStart >= 0 && selEnd > selStart;

		int firstLogicalLine = FindFirstLogicalLineForVisualRow(firstVisualRow);
		int lastLogicalLine = FindFirstLogicalLineForVisualRow(lastVisualRow);

		// 查找匹配区间二分定位到可见字符范围
		int firstVisibleAbsOffset = document.GetLineSlice(firstLogicalLine).StartOffset;
		SyntaxLineSlice lastLineSlice = document.GetLineSlice(lastLogicalLine);
		int lastVisibleAbsOffset = lastLineSlice.StartOffset + lastLineSlice.Length;
		int findStartIdx = findMatchLength > 0 && findMatchOffsets.Count > 0
			? FindFirstMatchAtOrAfter(firstVisibleAbsOffset - findMatchLength)
			: int.MaxValue;

		dc.PushClip(new RectangleGeometry(new Rect(codeClipX, 0.0, codeClipWidth, height)));

		// 3. 逐逻辑行词法着色并仅绘制可见子行
		for (int lineIdx = firstLogicalLine; lineIdx <= lastLogicalLine; lineIdx++) {
			SyntaxLineSlice slice = document.GetLineSlice(lineIdx);
			ReadOnlySpan<char> fullLine = document.GetLineSpan(lineIdx);
			int lineVisualRowBase = IsWordWrapEnabled && lineIdx < wrapPrefixVisualRows.Length - 1
				? wrapPrefixVisualRows[lineIdx]
				: lineIdx;

			// 先对该逻辑行执行按需词法着色（单行 > 4096 字符自动熔断）
			document.TokenizeLine(lineIdx, reusableSpans);

			List<WrapSegment>? segs = IsWordWrapEnabled && cachedLineSegments is not null
				? cachedLineSegments[lineIdx]
				: null;
			int segCount = segs?.Count ?? 1;

			for (int s = 0; s < segCount; s++) {
				int vRow = lineVisualRowBase + s;
				if (vRow < firstVisualRow) {
					continue;
				}
				if (vRow > lastVisualRow) {
					break;
				}

				double rowTop = TextTopPaddingDip + (vRow * RowHeightDip) - VerticalOffset;
				int segStart = segs is not null ? segs[s].StartCharInLine : 0;
				int segLen = segs is not null ? segs[s].Length : fullLine.Length;
				int segEnd = segStart + segLen;
				if (segLen == 0) {
					continue;
				}

				// NoWrap 横向字符切片（彻底免疫单行 2 MB .min.js）
				int sliceStart = segStart;
				int sliceEnd = segEnd;
				double sliceOriginX = codeOriginX - (IsWordWrapEnabled ? 0.0 : HorizontalOffset);

				if (!IsWordWrapEnabled && segLen > 256) {
					int estStartCol = Math.Max(0, (int)Math.Floor((HorizontalOffset - MaxHorizontalSliceMarginChars * charWidth) / charWidth));
					int estEndCol = (int)Math.Ceiling((HorizontalOffset + codeClipWidth + MaxHorizontalSliceMarginChars * charWidth) / charWidth);
					// 若全是 ASCII 或短于最大列，直接 O(1) 截断；避免遍历 2MB 整行
					bool fastAsciiSlice = document.MaxLineLength > 4096;
					if (fastAsciiSlice) {
						sliceStart = Math.Clamp(segStart + estStartCol, segStart, segEnd);
						sliceEnd = Math.Clamp(segStart + estEndCol, sliceStart, segEnd);
						if (sliceStart > segStart && char.IsLowSurrogate(fullLine[sliceStart])) {
							sliceStart--;
						}
						if (sliceEnd < segEnd && sliceEnd > sliceStart && char.IsHighSurrogate(fullLine[sliceEnd - 1])) {
							sliceEnd--;
						}
						sliceOriginX = codeOriginX - HorizontalOffset + ((sliceStart - segStart) * charWidth);
					} else {
						sliceStart = FindCharIndexByVisualColumn(fullLine.Slice(segStart, segLen), estStartCol) + segStart;
						sliceEnd = FindCharIndexByVisualColumn(fullLine.Slice(segStart, segLen), estEndCol) + segStart;
						sliceOriginX = codeOriginX - HorizontalOffset + (ComputeColumnWidthInChars(fullLine.Slice(segStart), sliceStart - segStart) * charWidth);
					}
				}

				int sliceLen = sliceEnd - sliceStart;
				if (sliceLen <= 0) {
					continue;
				}

				// 3a. 绘制查找高亮底框
				if (findStartIdx < findMatchOffsets.Count && findMatchLength > 0) {
					int segAbsStart = slice.StartOffset + sliceStart;
					int segAbsEnd = slice.StartOffset + sliceEnd;
					for (int m = findStartIdx; m < findMatchOffsets.Count; m++) {
						int matchOff = findMatchOffsets[m];
						if (matchOff >= segAbsEnd) {
							break;
						}
						int matchEnd = matchOff + findMatchLength;
						if (matchEnd <= segAbsStart) {
							continue;
						}
						int hs = Math.Max(matchOff, segAbsStart) - slice.StartOffset;
						int he = Math.Min(matchEnd, segAbsEnd) - slice.StartOffset;
						double x1 = sliceOriginX + (ComputeColumnWidthInChars(fullLine.Slice(sliceStart, sliceLen), hs - sliceStart) * charWidth);
						double x2 = sliceOriginX + (ComputeColumnWidthInChars(fullLine.Slice(sliceStart, sliceLen), he - sliceStart) * charWidth);
						bool isActive = m == activeFindMatchIndex;
						Brush fill = isActive ? findActiveBgBrush : findMatchBgBrush;
						Pen strokePen = isActive ? findActiveBorderPen : findMatchBorderPen;
						dc.DrawRoundedRectangle(fill, strokePen, new Rect(x1, rowTop + 1.0, Math.Max(4.0, x2 - x1), RowHeightDip - 2.0), 2.0, 2.0);
					}
				}

				// 3b. 绘制字符选区底色
				if (hasSel) {
					int segAbsStart = slice.StartOffset + sliceStart;
					int segAbsEnd = slice.StartOffset + sliceEnd;
					if (selEnd > segAbsStart && selStart < segAbsEnd) {
						int ss = Math.Max(selStart, segAbsStart) - slice.StartOffset;
						int se = Math.Min(selEnd, segAbsEnd) - slice.StartOffset;
						double sx1 = sliceOriginX + (ComputeColumnWidthInChars(fullLine.Slice(sliceStart, sliceLen), ss - sliceStart) * charWidth);
						double sx2 = sliceOriginX + (ComputeColumnWidthInChars(fullLine.Slice(sliceStart, sliceLen), se - sliceStart) * charWidth);
						dc.DrawRectangle(selectionBrush, null, new Rect(sx1, rowTop, Math.Max(2.0, sx2 - sx1), RowHeightDip));
					}
				}

				// 3c. 绘制语法着色文本（纯 ASCII 走零分配 GlyphRun 快路；含中文/Tab/Unicode 走 FormattedText）
				ReadOnlySpan<char> visibleSpan = fullLine.Slice(sliceStart, sliceLen);
				if (asciiGlyphTypeface is not null && IsPurePrintableAscii(visibleSpan)) {
					DrawAsciiHighlightedSlice(dc, fullLine, sliceStart, sliceEnd, sliceOriginX, rowTop);
				} else {
					string visibleText = document.Text.Substring(slice.StartOffset + sliceStart, sliceLen);
					FormattedText ft = new(
						visibleText,
						CultureInfo.CurrentUICulture,
						FlowDirection.LeftToRight,
						MonoTypeface,
						FontSizeDip,
						plainTextBrush,
						dpiScale
					);

					for (int t = 0; t < reusableSpans.Count; t++) {
						SyntaxSpan span = reusableSpans[t];
						if (span.Start + span.Length <= sliceStart) {
							continue;
						}
						if (span.Start >= sliceEnd) {
							break;
						}
						int localStart = Math.Max(span.Start, sliceStart) - sliceStart;
						int localEnd = Math.Min(span.Start + span.Length, sliceEnd) - sliceStart;
						if (localEnd > localStart && (uint)span.Kind < (uint)tokenBrushes.Length) {
							ft.SetForegroundBrush(tokenBrushes[(int)span.Kind], localStart, localEnd - localStart);
						}
					}

					double textY = rowTop + Math.Max(0.0, (RowHeightDip - ft.Height) * 0.5);
					dc.DrawText(ft, new Point(sliceOriginX, textY));
				}
			}
		}

		dc.Pop();

		// 4. 绘制左侧逻辑行号（缓存 FormattedText 逐行精确对齐基线，NoWrap/WordWrap 均零漂移）
		if (ShowLineNumbers && gutterWidthDip > 0.0) {
			if (Math.Abs(cachedLineNumberCacheDpi - dpiScale) > 0.001 || !ReferenceEquals(cachedLineNumberCacheBrush, lineNumberBrush)) {
				lineNumberFtCache.Clear();
				cachedLineNumberCacheDpi = dpiScale;
				cachedLineNumberCacheBrush = lineNumberBrush;
			}
			dc.PushClip(new RectangleGeometry(new Rect(0.0, 0.0, gutterWidthDip - 1.0, height)));
			double rightEdgeX = gutterWidthDip - GutterRightPadDip;
			Span<char> numBuf = stackalloc char[16];
			for (int lineIdx = firstLogicalLine; lineIdx <= lastLogicalLine; lineIdx++) {
				int vRow = IsWordWrapEnabled && lineIdx < wrapPrefixVisualRows.Length - 1
					? wrapPrefixVisualRows[lineIdx]
					: lineIdx;
				if (vRow < firstVisualRow || vRow > lastVisualRow) {
					continue;
				}
				int displayLineNumber = lineIdx + 1;
				double rowTop = TextTopPaddingDip + (vRow * RowHeightDip) - VerticalOffset;
				if (asciiGlyphTypeface is not null && displayLineNumber.TryFormat(numBuf, out int written, provider: CultureInfo.InvariantCulture)) {
					double numX = Math.Max(GutterLeftPadDip, rightEdgeX - (written * asciiGlyphAdvanceDip));
					DrawAsciiRun(dc, numBuf[..written], lineNumberBrush, numX, rowTop + asciiBaselineOffsetDip);
				} else {
					if (!lineNumberFtCache.TryGetValue(displayLineNumber, out FormattedText? numFt)) {
						if (lineNumberFtCache.Count >= 512) {
							lineNumberFtCache.Clear();
						}
						numFt = new FormattedText(
							displayLineNumber.ToString(CultureInfo.InvariantCulture),
							CultureInfo.InvariantCulture,
							FlowDirection.LeftToRight,
							MonoTypeface,
							FontSizeDip,
							lineNumberBrush,
							dpiScale
						);
						lineNumberFtCache[displayLineNumber] = numFt;
					}
					double numY = rowTop + Math.Max(0.0, (RowHeightDip - numFt.Height) * 0.5);
					double numX = Math.Max(GutterLeftPadDip, rightEdgeX - numFt.WidthIncludingTrailingWhitespace);
					dc.DrawText(numFt, new Point(numX, numY));
				}
			}
			dc.Pop();
		}
	}

	private int FindFirstMatchAtOrAfter(int targetOffset) {
		int low = 0;
		int high = findMatchOffsets.Count - 1;
		int ans = findMatchOffsets.Count;
		while (low <= high) {
			int mid = low + ((high - low) >> 1);
			if (findMatchOffsets[mid] >= targetOffset) {
				ans = mid;
				high = mid - 1;
			} else {
				low = mid + 1;
			}
		}
		return ans;
	}

	// ==================== 鼠标 / 键盘 / 右键菜单 ====================

	protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) {
		base.OnMouseLeftButtonDown(e);
		if (TouchTapHoldStateMachine.IsTouchPromotedMouseEvent(e)) {
			return;
		}
		_ = Focus();
		Point pt = e.GetPosition(this);
		(int lineIdx, int charOffset, bool inGutter) = HitTestPoint(pt);

		if (inGutter) {
			SyntaxLineSlice slice = document.GetLineSlice(lineIdx);
			selectionAnchorOffset = slice.StartOffset;
			selectionEndOffset = Math.Min(document.Text.Length, slice.StartOffset + slice.Length + 1);
			dragGutterAnchorLine = lineIdx;
			isDraggingFromGutter = true;
			isDraggingSelection = true;
			_ = CaptureMouse();
			SelectionChanged?.Invoke();
			InvalidateVisual();
			e.Handled = true;
			return;
		}

		if (e.ClickCount >= 3) {
			SyntaxLineSlice slice = document.GetLineSlice(lineIdx);
			selectionAnchorOffset = slice.StartOffset;
			selectionEndOffset = Math.Min(document.Text.Length, slice.StartOffset + slice.Length);
			SelectionChanged?.Invoke();
			InvalidateVisual();
			e.Handled = true;
			return;
		}

		if (e.ClickCount == 2) {
			SelectWordAt(charOffset);
			e.Handled = true;
			return;
		}

		if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && selectionAnchorOffset >= 0) {
			selectionEndOffset = charOffset;
		} else {
			selectionAnchorOffset = charOffset;
			selectionEndOffset = charOffset;
		}
		isDraggingFromGutter = false;
		isDraggingSelection = true;
		_ = CaptureMouse();
		SelectionChanged?.Invoke();
		InvalidateVisual();
		e.Handled = true;
	}

	private void SelectWordAt(int charOffset) {
		string text = document.Text;
		if (text.Length == 0) {
			return;
		}
		int pos = Math.Clamp(charOffset, 0, text.Length - 1);
		bool isWord = IsWordChar(text[pos]);
		int start = pos;
		int end = pos + 1;
		while (start > 0 && IsWordChar(text[start - 1]) == isWord && text[start - 1] is not ('\r' or '\n')) {
			start--;
		}
		while (end < text.Length && IsWordChar(text[end]) == isWord && text[end] is not ('\r' or '\n')) {
			end++;
		}
		selectionAnchorOffset = start;
		selectionEndOffset = end;
		SelectionChanged?.Invoke();
		InvalidateVisual();
	}

	private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

	protected override void OnMouseMove(MouseEventArgs e) {
		base.OnMouseMove(e);
		Point pt = e.GetPosition(this);
		if (!isDraggingSelection) {
			Cursor = (ShowLineNumbers && pt.X < gutterWidthDip) ? Cursors.Arrow : Cursors.IBeam;
			return;
		}

		UpdateDragSelectionAt(pt);

		double deltaY = 0.0;
		if (pt.Y < 8.0) {
			deltaY = -RowHeightDip * 1.5;
		} else if (pt.Y > ActualHeight - 8.0) {
			deltaY = RowHeightDip * 1.5;
		}
		double deltaX = 0.0;
		if (!IsWordWrapEnabled) {
			if (pt.X < gutterWidthDip + 8.0) {
				deltaX = -charWidth * 6.0;
			} else if (pt.X > ActualWidth - 8.0) {
				deltaX = charWidth * 6.0;
			}
		}

		if (deltaY != 0.0 || deltaX != 0.0) {
			dragAutoScrollDeltaY = deltaY;
			dragAutoScrollDeltaX = deltaX;
			StartDragAutoScroll();
		} else {
			StopDragAutoScroll();
		}
		e.Handled = true;
	}

	private void UpdateDragSelectionAt(Point pt) {
		(int lineIdx, int charOffset, _) = HitTestPoint(pt);
		if (isDraggingFromGutter && dragGutterAnchorLine >= 0) {
			int minLine = Math.Min(dragGutterAnchorLine, lineIdx);
			int maxLine = Math.Max(dragGutterAnchorLine, lineIdx);
			SyntaxLineSlice startSlice = document.GetLineSlice(minLine);
			SyntaxLineSlice endSlice = document.GetLineSlice(maxLine);
			selectionAnchorOffset = startSlice.StartOffset;
			selectionEndOffset = Math.Min(document.Text.Length, endSlice.StartOffset + endSlice.Length);
		} else {
			selectionEndOffset = charOffset;
		}
		SelectionChanged?.Invoke();
		InvalidateVisual();
	}

	protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) {
		base.OnMouseLeftButtonUp(e);
		if (isDraggingSelection) {
			isDraggingSelection = false;
			isDraggingFromGutter = false;
			StopDragAutoScroll();
			if (IsMouseCaptured) {
				ReleaseMouseCapture();
			}
			e.Handled = true;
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

	private void OpenContextMenuAt(Point localPos) {
		_ = Focus();
		ContextMenu menu = new();

		MenuItem copyItem = new() {
			Header = new TextBlock { Text = AppStrings.Common_Copy },
			Icon = new IconView { Icon = IconNameEnum.Copy_Regular, FontSize = 16 },
			IsEnabled = HasSelection,
			InputGestureText = "Ctrl+C",
		};
		copyItem.Click += (_, _) => CopySelectionToClipboard();
		_ = menu.Items.Add(copyItem);

		MenuItem selectAllItem = new() {
			Header = new TextBlock { Text = AppStrings.Common_SelectAll },
			Icon = new IconView { Icon = IconNameEnum.SelectAllOn_Regular, FontSize = 16 },
			IsEnabled = document.Text.Length > 0,
			InputGestureText = "Ctrl+A",
		};
		selectAllItem.Click += (_, _) => SelectAll();
		_ = menu.Items.Add(selectAllItem);

		menu.PlacementTarget = this;
		menu.Placement = PlacementMode.Relative;
		menu.HorizontalOffset = localPos.X;
		menu.VerticalOffset = localPos.Y;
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
		if (IsAutoHeightBlock) {
			return;
		}
		e.ManipulationContainer = this;
		e.Mode = IsWordWrapEnabled ? ManipulationModes.TranslateY : ManipulationModes.Translate;
		e.Handled = true;
	}

	protected override void OnManipulationDelta(ManipulationDeltaEventArgs e) {
		if (IsAutoHeightBlock) {
			return;
		}
		Vector t = e.DeltaManipulation.Translation;
		if (Math.Abs(t.X) > 1.0 || Math.Abs(t.Y) > 1.0) {
			touchRecognizer.NotifyManipulationMovement();
		}
		if (Math.Abs(t.Y) > 0.01) {
			SetVerticalOffset(VerticalOffset - t.Y);
		}
		if (!IsWordWrapEnabled && Math.Abs(t.X) > 0.01) {
			SetHorizontalOffset(HorizontalOffset - t.X);
		}
		e.Handled = true;
	}

	protected override void OnManipulationInertiaStarting(ManipulationInertiaStartingEventArgs e) {
		if (IsAutoHeightBlock) {
			return;
		}
		e.TranslationBehavior.DesiredDeceleration = 10.0 * 96.0 / (1000.0 * 1000.0);
		e.Handled = true;
	}

	protected override void OnKeyDown(KeyEventArgs e) {
		base.OnKeyDown(e);
		Key key = e.Key == Key.System ? e.SystemKey : e.Key;
		ModifierKeys mods = Keyboard.Modifiers;

		if (mods == ModifierKeys.Control && key == Key.C && HasSelection) {
			_ = CopySelectionToClipboard();
			e.Handled = true;
			return;
		}
		if (mods == ModifierKeys.Control && key == Key.A) {
			SelectAll();
			e.Handled = true;
			return;
		}
		if (key == Key.Down) {
			LineDown();
			e.Handled = true;
		} else if (key == Key.Up) {
			LineUp();
			e.Handled = true;
		} else if (key == Key.PageDown) {
			PageDown();
			e.Handled = true;
		} else if (key == Key.PageUp) {
			PageUp();
			e.Handled = true;
		} else if (key == Key.Home) {
			if (mods == ModifierKeys.Control) {
				SetVerticalOffset(0.0);
			} else {
				SetHorizontalOffset(0.0);
			}
			e.Handled = true;
		} else if (key == Key.End && mods == ModifierKeys.Control) {
			SetVerticalOffset(ExtentHeight);
			e.Handled = true;
		}
	}

	protected override void OnPreviewMouseWheel(MouseWheelEventArgs e) {
		if (IsAutoHeightBlock || (e.Delta > 0 && VerticalOffset <= 0.5) || (e.Delta < 0 && VerticalOffset >= Math.Max(0.0, ExtentHeight - ViewportHeight) - 0.5)) {
			if (IsAutoHeightBlock) {
				e.Handled = false;
				return;
			}
			// 滚动到边缘时将滚轮冒泡给父级 ScrollViewer
			ScrollViewer? parentScroller = FindParentScrollViewer(this);
			if (parentScroller is not null) {
				MouseWheelEventArgs bubble = new(e.MouseDevice, e.Timestamp, e.Delta) {
					RoutedEvent = UIElement.MouseWheelEvent,
					Source = this,
				};
				parentScroller.RaiseEvent(bubble);
				e.Handled = true;
			}
		}
		base.OnPreviewMouseWheel(e);
	}

	private static ScrollViewer? FindParentScrollViewer(DependencyObject start) {
		// 先跳过紧邻自己的 ScrollViewer，再找更外层容器（如 JSON 大纲页 ScrollViewer）
		DependencyObject? cur = RW.Common.WPF.Helpers.ViewHelper.GetParent(start);
		bool skippedOwn = false;
		while (cur is not null) {
			if (cur is ScrollViewer sv) {
				if (!skippedOwn) {
					skippedOwn = true;
				} else {
					return sv;
				}
			}
			cur = RW.Common.WPF.Helpers.ViewHelper.GetParent(cur);
		}
		return null;
	}

	private void StartDragAutoScroll() {
		if (dragAutoScrollTimer is null) {
			dragAutoScrollTimer = new DispatcherTimer(
				TimeSpan.FromMilliseconds(40),
				DispatcherPriority.Input,
				OnDragAutoScrollTick,
				Dispatcher
			);
		}
		if (!dragAutoScrollTimer.IsEnabled) {
			dragAutoScrollTimer.Start();
		}
	}

	private void StopDragAutoScroll() => dragAutoScrollTimer?.Stop();

	private void OnDragAutoScrollTick(object? sender, EventArgs e) {
		if (!isDraggingSelection) {
			StopDragAutoScroll();
			return;
		}
		if (dragAutoScrollDeltaY != 0.0) {
			SetVerticalOffset(VerticalOffset + dragAutoScrollDeltaY);
		}
		if (dragAutoScrollDeltaX != 0.0) {
			SetHorizontalOffset(HorizontalOffset + dragAutoScrollDeltaX);
		}
		Point pt = Mouse.GetPosition(this);
		UpdateDragSelectionAt(pt);
	}

	// ==================== 供压测与单测调用 ====================

	internal void ForceRenderForBenchmark(DrawingContext dc) => OnRender(dc);

	internal SyntaxDocumentModel CurrentDocumentModel => document;

	// ==================== IScrollInfo 实现 ====================

	public bool CanVerticallyScroll { get; set; } = true;
	public bool CanHorizontallyScroll { get; set; } = true;
	public double ExtentWidth { get; private set; }
	public double ExtentHeight { get; private set; }
	public double ViewportWidth { get; private set; }
	public double ViewportHeight { get; private set; }
	public double HorizontalOffset { get; private set; }
	public double VerticalOffset { get; private set; }
	public ScrollViewer? ScrollOwner { get; set; }

	public void LineUp() => SetVerticalOffset(VerticalOffset - RowHeightDip * 3.0);
	public void LineDown() => SetVerticalOffset(VerticalOffset + RowHeightDip * 3.0);
	public void LineLeft() => SetHorizontalOffset(HorizontalOffset - charWidth * 4.0);
	public void LineRight() => SetHorizontalOffset(HorizontalOffset + charWidth * 4.0);
	public void PageUp() => SetVerticalOffset(VerticalOffset - Math.Max(RowHeightDip, ViewportHeight - RowHeightDip));
	public void PageDown() => SetVerticalOffset(VerticalOffset + Math.Max(RowHeightDip, ViewportHeight - RowHeightDip));
	public void PageLeft() => SetHorizontalOffset(HorizontalOffset - Math.Max(charWidth * 8.0, ViewportWidth * 0.8));
	public void PageRight() => SetHorizontalOffset(HorizontalOffset + Math.Max(charWidth * 8.0, ViewportWidth * 0.8));
	public void MouseWheelUp() => SetVerticalOffset(VerticalOffset - RowHeightDip * 3.0);
	public void MouseWheelDown() => SetVerticalOffset(VerticalOffset + RowHeightDip * 3.0);
	public void MouseWheelLeft() => SetHorizontalOffset(HorizontalOffset - charWidth * 6.0);
	public void MouseWheelRight() => SetHorizontalOffset(HorizontalOffset + charWidth * 6.0);

	public void SetHorizontalOffset(double offset) {
		double max = Math.Max(0.0, ExtentWidth - ViewportWidth);
		double clamped = IsWordWrapEnabled ? 0.0 : Math.Clamp(offset, 0.0, max);
		if (Math.Abs(clamped - HorizontalOffset) > 0.01) {
			HorizontalOffset = clamped;
			ScrollOwner?.InvalidateScrollInfo();
			InvalidateVisual();
		}
	}

	public void SetVerticalOffset(double offset) {
		double max = Math.Max(0.0, ExtentHeight - ViewportHeight);
		double clamped = Math.Clamp(offset, 0.0, max);
		if (Math.Abs(clamped - VerticalOffset) > 0.01) {
			VerticalOffset = clamped;
			ScrollOwner?.InvalidateScrollInfo();
			InvalidateVisual();
		}
	}

	public Rect MakeVisible(Visual visual, Rect rectangle) => rectangle;

	private void ClampOffsets() {
		double maxV = Math.Max(0.0, ExtentHeight - ViewportHeight);
		double maxH = Math.Max(0.0, ExtentWidth - ViewportWidth);
		VerticalOffset = Math.Clamp(VerticalOffset, 0.0, maxV);
		HorizontalOffset = IsWordWrapEnabled ? 0.0 : Math.Clamp(HorizontalOffset, 0.0, maxH);
	}

	protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo) {
		base.OnRenderSizeChanged(sizeInfo);
		ViewportWidth = sizeInfo.NewSize.Width;
		ViewportHeight = sizeInfo.NewSize.Height;
		if (IsWordWrapEnabled && Math.Abs(sizeInfo.NewSize.Width - sizeInfo.PreviousSize.Width) > 1.0) {
			InvalidateWrapCache();
			RecalculateMetrics();
		} else {
			ClampOffsets();
		}
		ScrollOwner?.InvalidateScrollInfo();
		InvalidateVisual();
	}
}
