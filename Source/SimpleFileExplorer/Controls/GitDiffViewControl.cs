using DiffPlex.DiffBuilder.Model;
using SimpleFileExplorer.Strings;
using RW.Icons;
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

namespace SimpleFileExplorer.Controls;

/// <summary>
/// 高性能虚拟化语法高亮 Git Diff 控件：
/// 支持单栏 Inline 与双栏并排（Side-by-Side）切换；
/// 仅绘制当前视口可见行，在 DiffPlex 增删底色与行内 SubPieces 高亮之上叠加 M25 的 14 类 SyntaxHighlightingEngine 词法着色。
/// </summary>
public sealed class GitDiffViewControl : FrameworkElement, IScrollInfo {
	public static readonly DependencyProperty DiffDocumentProperty = DependencyProperty.Register(
		nameof(DiffDocument),
		typeof(GitDiffDocument),
		typeof(GitDiffViewControl),
		new FrameworkPropertyMetadata(null, OnDiffOrModeChanged)
	);

	public static readonly DependencyProperty IsSideBySideModeProperty = DependencyProperty.Register(
		nameof(IsSideBySideMode),
		typeof(bool),
		typeof(GitDiffViewControl),
		new FrameworkPropertyMetadata(false, OnDiffOrModeChanged)
	);

	private static readonly Typeface MonoTypeface = new(
		new FontFamily("Consolas, Cascadia Mono, Courier New, Microsoft YaHei UI"),
		FontStyles.Normal,
		FontWeights.Normal,
		FontStretches.Normal
	);

	private const double FontSizeDip = 12.0;
	private const double RowHeightDip = 20.0;
	private const double TopPadDip = 4.0;
	private const double BottomPadDip = 8.0;
	private const double LineNumColWidthDip = 42.0;
	private const double MarkerColWidthDip = 18.0;
	private const double TextPadLeftDip = 6.0;
	private const double TextPadRightDip = 16.0;

	private readonly List<SyntaxSpan> reusableSpans = new(64);
	private readonly Dictionary<int, FormattedText> lineNumCache = new(128);
	private Brush[] syntaxBrushes = [];
	private Brush plainTextBrush = Brushes.White;
	private Brush gutterBgBrush = Brushes.Transparent;
	private Brush borderBrush = Brushes.Gray;
	private Brush lineNumBrush = Brushes.Gray;
	private Brush diffInsertedBg = Brushes.DarkGreen;
	private Brush diffInsertedInlineBg = Brushes.Green;
	private Brush diffInsertedText = Brushes.LightGreen;
	private Brush diffDeletedBg = Brushes.DarkRed;
	private Brush diffDeletedInlineBg = Brushes.Red;
	private Brush diffDeletedText = Brushes.LightCoral;
	private Brush diffModifiedBg = Brushes.Olive;
	private Brush diffImaginaryBg = Brushes.DimGray;
	private Brush selectionRowBg = Brushes.SteelBlue;
	private Pen borderPen = new(Brushes.Gray, 1.0);

	private double charWidth = 6.6;
	private double dpiScale = 1.0;
	private SyntaxGrammarDefinition activeGrammar = SyntaxHighlightingEngine.Instance.PlainTextGrammar;
	private int maxLineLengthChars = 80;
	private int selectedStartRow = -1;
	private int selectedEndRow = -1;
	private bool isDraggingRows;
	private bool themeHooked;

	public GitDiffDocument? DiffDocument {
		get => (GitDiffDocument?)GetValue(DiffDocumentProperty);
		set => SetValue(DiffDocumentProperty, value);
	}

	public bool IsSideBySideMode {
		get => (bool)GetValue(IsSideBySideModeProperty);
		set => SetValue(IsSideBySideModeProperty, value);
	}

	public int RowCount {
		get {
			GitDiffDocument? doc = DiffDocument;
			if (doc is null || doc.IsBinaryOrOversized) {
				return 0;
			}
			return IsSideBySideMode ? doc.SideBySideRows.Count : doc.UnifiedRows.Count;
		}
	}

	private readonly TouchTapHoldRecognizer touchRecognizer;

	public GitDiffViewControl() {
		Focusable = true;
		ClipToBounds = true;
		SnapsToDevicePixels = true;
		IsManipulationEnabled = true;

		touchRecognizer = new TouchTapHoldRecognizer(
			this,
			onTap: pos => {
				_ = Focus();
				SelectRowAt(pos.Y);
			},
			onDoubleTap: pos => {
				_ = Focus();
				SelectRowAt(pos.Y);
			},
			onLongPress: pos => {
				SelectRowAt(pos.Y);
				OpenContextMenuAt(pos);
			}
		);

		RefreshThemeBrushes();
		MeasureFontMetrics();

		Loaded += (_, _) => {
			if (!themeHooked) {
				ThemeManager.Instance.ThemeChanged += OnThemeChanged;
				themeHooked = true;
			}
			RefreshThemeBrushes();
			MeasureFontMetrics();
			RecalculateMetrics();
			InvalidateVisual();
		};
		Unloaded += (_, _) => {
			if (themeHooked) {
				ThemeManager.Instance.ThemeChanged -= OnThemeChanged;
				themeHooked = false;
			}
		};
	}

	private static void OnDiffOrModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is not GitDiffViewControl ctrl) {
			return;
		}
		ctrl.ApplyDocumentState(resetScroll: e.Property == DiffDocumentProperty);
	}

	private void ApplyDocumentState(bool resetScroll) {
		GitDiffDocument? doc = DiffDocument;
		activeGrammar = doc is not null && !string.IsNullOrWhiteSpace(doc.SyntaxLanguageId)
			? SyntaxHighlightingEngine.Instance.ResolveLanguageByIdOrAlias(doc.SyntaxLanguageId)
			: SyntaxHighlightingEngine.Instance.PlainTextGrammar;

		maxLineLengthChars = 40;
		if (doc is not null && !doc.IsBinaryOrOversized) {
			if (IsSideBySideMode) {
				for (int i = 0; i < doc.SideBySideRows.Count; i++) {
					SideBySideDiffRow row = doc.SideBySideRows[i];
					int l = Math.Max(row.Left.Text.Length, row.Right.Text.Length);
					if (l > maxLineLengthChars) {
						maxLineLengthChars = l;
					}
				}
			} else {
				for (int i = 0; i < doc.UnifiedRows.Count; i++) {
					int l = doc.UnifiedRows[i].Text.Length;
					if (l > maxLineLengthChars) {
						maxLineLengthChars = l;
					}
				}
			}
		}

		if (resetScroll) {
			VerticalOffset = 0.0;
			HorizontalOffset = 0.0;
			selectedStartRow = -1;
			selectedEndRow = -1;
		}

		RecalculateMetrics();
		ScrollOwner?.InvalidateScrollInfo();
		InvalidateVisual();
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

	private void RefreshThemeBrushes() {
		bool isDark = ThemeManager.Instance.IsDark;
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

		syntaxBrushes = table;
		plainTextBrush = table[(int)SyntaxTokenKind.Plain];
		gutterBgBrush = ResolveFrozenBrush("Brush.Syntax.GutterBackground", isDark ? Color.FromRgb(20, 22, 27) : Color.FromRgb(246, 247, 249));
		borderBrush = ResolveFrozenBrush("Brush.Border.Subtle", isDark ? Color.FromRgb(39, 43, 52) : Color.FromRgb(228, 231, 236));
		lineNumBrush = ResolveFrozenBrush("Brush.Syntax.LineNumber", isDark ? Color.FromRgb(110, 118, 129) : Color.FromRgb(140, 149, 159));

		diffInsertedBg = ResolveFrozenBrush("Brush.Diff.Inserted.Background", isDark ? Color.FromRgb(23, 51, 38) : Color.FromRgb(230, 247, 237));
		diffInsertedInlineBg = ResolveFrozenBrush("Brush.Diff.Inserted.InlineBackground", isDark ? Color.FromRgb(35, 87, 61) : Color.FromRgb(183, 235, 208));
		diffInsertedText = ResolveFrozenBrush("Brush.Diff.Inserted.Text", isDark ? Color.FromRgb(110, 231, 183) : Color.FromRgb(22, 101, 52));
		diffDeletedBg = ResolveFrozenBrush("Brush.Diff.Deleted.Background", isDark ? Color.FromRgb(58, 29, 34) : Color.FromRgb(253, 236, 236));
		diffDeletedInlineBg = ResolveFrozenBrush("Brush.Diff.Deleted.InlineBackground", isDark ? Color.FromRgb(102, 41, 51) : Color.FromRgb(248, 200, 204));
		diffDeletedText = ResolveFrozenBrush("Brush.Diff.Deleted.Text", isDark ? Color.FromRgb(252, 165, 165) : Color.FromRgb(153, 27, 27));
		diffModifiedBg = ResolveFrozenBrush("Brush.Diff.Modified.Background", isDark ? Color.FromRgb(44, 39, 22) : Color.FromRgb(254, 247, 224));
		diffImaginaryBg = ResolveFrozenBrush("Brush.Diff.Imaginary.Background", isDark ? Color.FromRgb(21, 23, 28) : Color.FromRgb(242, 244, 247));
		selectionRowBg = ResolveFrozenBrush("Brush.Syntax.SelectionBackground", isDark ? Color.FromArgb(80, 59, 130, 246) : Color.FromArgb(60, 37, 99, 235));

		borderPen = new Pen(borderBrush, 1.0);
		borderPen.Freeze();
		lineNumCache.Clear();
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
		lineNumCache.Clear();
	}

	private void RecalculateMetrics() {
		int rows = RowCount;
		ExtentHeight = rows == 0 ? 0.0 : TopPadDip + (rows * RowHeightDip) + BottomPadDip;
		if (IsSideBySideMode) {
			ExtentWidth = Math.Max(ViewportWidth, 480.0);
			HorizontalOffset = 0.0;
		} else {
			double gutter = (LineNumColWidthDip * 2.0) + MarkerColWidthDip;
			ExtentWidth = Math.Ceiling(gutter + TextPadLeftDip + (Math.Min(maxLineLengthChars, 4096) * charWidth) + TextPadRightDip);
		}
		ClampOffsets();
	}

	public void ScrollToDiffBlock(int rowIndex) {
		if (rowIndex < 0 || rowIndex >= RowCount) {
			return;
		}
		double rowTop = TopPadDip + (rowIndex * RowHeightDip);
		double anchor = ViewportHeight > 0.0 ? ViewportHeight * 0.28 : 48.0;
		SetVerticalOffset(Math.Max(0.0, rowTop - anchor));
	}

	public string GetSelectedRowsText() {
		GitDiffDocument? doc = DiffDocument;
		if (doc is null || selectedStartRow < 0 || selectedEndRow < 0) {
			return string.Empty;
		}
		int r1 = Math.Clamp(Math.Min(selectedStartRow, selectedEndRow), 0, Math.Max(0, RowCount - 1));
		int r2 = Math.Clamp(Math.Max(selectedStartRow, selectedEndRow), 0, Math.Max(0, RowCount - 1));
		StringBuilder sb = new();
		if (IsSideBySideMode) {
			for (int r = r1; r <= r2 && r < doc.SideBySideRows.Count; r++) {
				if (r > r1) {
					_ = sb.AppendLine();
				}
				_ = sb.Append(doc.SideBySideRows[r].Right.Text);
			}
		} else {
			for (int r = r1; r <= r2 && r < doc.UnifiedRows.Count; r++) {
				if (r > r1) {
					_ = sb.AppendLine();
				}
				UnifiedDiffRow row = doc.UnifiedRows[r];
				_ = sb.Append(row.Prefix).Append(row.Text);
			}
		}
		return sb.ToString();
	}

	private FormattedText GetCachedLineNumberFt(int lineNo) {
		if (!lineNumCache.TryGetValue(lineNo, out FormattedText? ft)) {
			if (lineNumCache.Count >= 512) {
				lineNumCache.Clear();
			}
			ft = new FormattedText(
				lineNo.ToString(CultureInfo.InvariantCulture),
				CultureInfo.InvariantCulture,
				FlowDirection.LeftToRight,
				MonoTypeface,
				FontSizeDip,
				lineNumBrush,
				dpiScale
			);
			lineNumCache[lineNo] = ft;
		}
		return ft;
	}

	protected override void OnRender(DrawingContext dc) {
		double width = ActualWidth;
		double height = ActualHeight;
		if (width <= 1.0 || height <= 1.0) {
			return;
		}

		dc.DrawRectangle(Brushes.Transparent, null, new Rect(0.0, 0.0, width, height));

		GitDiffDocument? doc = DiffDocument;
		if (doc is null) {
			return;
		}
		if (doc.IsBinaryOrOversized) {
			DrawCenteredMessage(dc, width, height, doc.InfoMessage ?? AppStrings.GitDiff_CannotCompare);
			return;
		}

		int totalRows = RowCount;
		if (totalRows == 0) {
			DrawCenteredMessage(dc, width, height, doc.InfoMessage ?? AppStrings.GitDiff_NoTextDiff);
			return;
		}

		int firstRow = Math.Max(0, (int)Math.Floor((VerticalOffset - TopPadDip) / RowHeightDip));
		int lastRow = Math.Min(totalRows - 1, (int)Math.Ceiling((VerticalOffset + height - TopPadDip) / RowHeightDip));
		if (lastRow < firstRow) {
			return;
		}

		if (IsSideBySideMode) {
			RenderSideBySide(dc, doc, firstRow, lastRow, width, height);
		} else {
			RenderUnified(dc, doc, firstRow, lastRow, width, height);
		}
	}

	private void DrawCenteredMessage(DrawingContext dc, double width, double height, string msg) {
		FormattedText ft = new(
			msg,
			CultureInfo.CurrentUICulture,
			FlowDirection.LeftToRight,
			new Typeface("Microsoft YaHei UI"),
			FontSizeDip,
			lineNumBrush,
			dpiScale
		);
		dc.DrawText(ft, new Point(Math.Max(12.0, (width - ft.Width) * 0.5), Math.Max(12.0, (height - ft.Height) * 0.5)));
	}

	private void RenderUnified(DrawingContext dc, GitDiffDocument doc, int firstRow, int lastRow, double width, double height) {
		double gutterW = (LineNumColWidthDip * 2.0) + MarkerColWidthDip;
		dc.DrawRectangle(gutterBgBrush, null, new Rect(0.0, 0.0, gutterW, height));
		dc.DrawLine(borderPen, new Point(Math.Floor(gutterW) - 0.5, 0.0), new Point(Math.Floor(gutterW) - 0.5, height));

		int selMin = selectedStartRow >= 0 && selectedEndRow >= 0 ? Math.Min(selectedStartRow, selectedEndRow) : -1;
		int selMax = selectedStartRow >= 0 && selectedEndRow >= 0 ? Math.Max(selectedStartRow, selectedEndRow) : -1;

		double codeClipW = Math.Max(0.0, width - gutterW);
		dc.PushClip(new RectangleGeometry(new Rect(gutterW, 0.0, codeClipW, height)));

		for (int r = firstRow; r <= lastRow; r++) {
			UnifiedDiffRow row = doc.UnifiedRows[r];
			double rowTop = TopPadDip + (r * RowHeightDip) - VerticalOffset;

			Brush? rowBg = row.Kind switch {
				ChangeType.Inserted => diffInsertedBg,
				ChangeType.Deleted => diffDeletedBg,
				ChangeType.Modified => diffModifiedBg,
				_ => null,
			};
			if (rowBg is not null) {
				dc.DrawRectangle(rowBg, null, new Rect(gutterW, rowTop, codeClipW, RowHeightDip));
			}
			if (selMin >= 0 && r >= selMin && r <= selMax) {
				dc.DrawRectangle(selectionRowBg, null, new Rect(gutterW, rowTop, codeClipW, RowHeightDip));
			}

			if (!string.IsNullOrEmpty(row.Text)) {
				double textX = gutterW + TextPadLeftDip - HorizontalOffset;
				DrawSyntaxHighlightedLine(dc, row.Text, textX, rowTop, codeClipW + HorizontalOffset);
			}
		}
		dc.Pop();

		// 左侧旧/新行号与 +/- 符号
		for (int r = firstRow; r <= lastRow; r++) {
			UnifiedDiffRow row = doc.UnifiedRows[r];
			double rowTop = TopPadDip + (r * RowHeightDip) - VerticalOffset;

			if (row.LeftLineNumber is int oldNo) {
				FormattedText oldFt = GetCachedLineNumberFt(oldNo);
				dc.DrawText(oldFt, new Point(LineNumColWidthDip - 6.0 - oldFt.Width, rowTop + Math.Max(0.0, (RowHeightDip - oldFt.Height) * 0.5)));
			}
			if (row.RightLineNumber is int newNo) {
				FormattedText newFt = GetCachedLineNumberFt(newNo);
				dc.DrawText(newFt, new Point((LineNumColWidthDip * 2.0) - 6.0 - newFt.Width, rowTop + Math.Max(0.0, (RowHeightDip - newFt.Height) * 0.5)));
			}
			if (row.Kind is ChangeType.Inserted or ChangeType.Deleted) {
				Brush signBrush = row.Kind == ChangeType.Inserted ? diffInsertedText : diffDeletedText;
				FormattedText signFt = new(
					row.Prefix,
					CultureInfo.InvariantCulture,
					FlowDirection.LeftToRight,
					MonoTypeface,
					FontSizeDip,
					signBrush,
					dpiScale
				);
				dc.DrawText(signFt, new Point((LineNumColWidthDip * 2.0) + 5.0, rowTop + Math.Max(0.0, (RowHeightDip - signFt.Height) * 0.5)));
			}
		}
	}

	private void RenderSideBySide(DrawingContext dc, GitDiffDocument doc, int firstRow, int lastRow, double width, double height) {
		double halfW = Math.Floor(width * 0.5);
		double rightOriginX = halfW + 1.0;
		double leftCodeW = Math.Max(0.0, halfW - LineNumColWidthDip);
		double rightCodeW = Math.Max(0.0, width - rightOriginX - LineNumColWidthDip);

		dc.DrawRectangle(gutterBgBrush, null, new Rect(0.0, 0.0, LineNumColWidthDip, height));
		dc.DrawRectangle(gutterBgBrush, null, new Rect(rightOriginX, 0.0, LineNumColWidthDip, height));
		dc.DrawLine(borderPen, new Point(halfW + 0.5, 0.0), new Point(halfW + 0.5, height));

		int selMin = selectedStartRow >= 0 && selectedEndRow >= 0 ? Math.Min(selectedStartRow, selectedEndRow) : -1;
		int selMax = selectedStartRow >= 0 && selectedEndRow >= 0 ? Math.Max(selectedStartRow, selectedEndRow) : -1;

		for (int r = firstRow; r <= lastRow; r++) {
			SideBySideDiffRow row = doc.SideBySideRows[r];
			double rowTop = TopPadDip + (r * RowHeightDip) - VerticalOffset;
			bool rowSel = selMin >= 0 && r >= selMin && r <= selMax;

			RenderSideHalf(dc, row.Left, 0.0, LineNumColWidthDip, leftCodeW, rowTop, isLeft: true, rowSel);
			RenderSideHalf(dc, row.Right, rightOriginX, LineNumColWidthDip, rightCodeW, rowTop, isLeft: false, rowSel);
		}
	}

	private void RenderSideHalf(
		DrawingContext dc,
		DiffLineSide side,
		double originX,
		double gutterW,
		double codeW,
		double rowTop,
		bool isLeft,
		bool isSelected
	) {
		if (side.LineNumber is int lineNo) {
			FormattedText numFt = GetCachedLineNumberFt(lineNo);
			dc.DrawText(numFt, new Point(originX + gutterW - 6.0 - numFt.Width, rowTop + Math.Max(0.0, (RowHeightDip - numFt.Height) * 0.5)));
		}

		double codeX = originX + gutterW;
		Brush? bg = side.Kind switch {
			ChangeType.Inserted => diffInsertedBg,
			ChangeType.Deleted => diffDeletedBg,
			ChangeType.Modified => isLeft ? diffDeletedBg : diffInsertedBg,
			ChangeType.Imaginary => diffImaginaryBg,
			_ => null,
		};
		if (bg is not null) {
			dc.DrawRectangle(bg, null, new Rect(codeX, rowTop, codeW, RowHeightDip));
		}
		if (isSelected) {
			dc.DrawRectangle(selectionRowBg, null, new Rect(codeX, rowTop, codeW, RowHeightDip));
		}

		dc.PushClip(new RectangleGeometry(new Rect(codeX, rowTop, codeW, RowHeightDip)));

		// 行内词级差异高亮底块（DiffPlex SubPieces）
		if (side.SubSpans.Count > 0 && side.Kind == ChangeType.Modified) {
			double runX = codeX + TextPadLeftDip;
			foreach (DiffSubSpan sub in side.SubSpans) {
				double segW = sub.Text.Length * charWidth;
				if (sub.Kind is ChangeType.Inserted or ChangeType.Deleted) {
					Brush inlineBg = sub.Kind == ChangeType.Inserted ? diffInsertedInlineBg : diffDeletedInlineBg;
					dc.DrawRectangle(inlineBg, null, new Rect(runX, rowTop + 1.0, Math.Max(2.0, segW), RowHeightDip - 2.0));
				}
				runX += segW;
			}
		}

		if (!string.IsNullOrEmpty(side.Text)) {
			DrawSyntaxHighlightedLine(dc, side.Text, codeX + TextPadLeftDip, rowTop, codeW);
		}
		dc.Pop();
	}

	private void DrawSyntaxHighlightedLine(DrawingContext dc, string rawLine, double x, double rowTop, double maxAvailableW) {
		string expanded = rawLine.Contains('\t', StringComparison.Ordinal)
			? rawLine.Replace("\t", "    ", StringComparison.Ordinal)
			: rawLine;
		int maxVisibleChars = Math.Min(expanded.Length, SyntaxDocumentModel.MaxHighlightCharsPerLine);
		if (maxVisibleChars <= 0) {
			return;
		}
		if (maxAvailableW > 0.0 && maxVisibleChars > 512) {
			int capByWidth = (int)Math.Ceiling((maxAvailableW + 200.0) / charWidth);
			maxVisibleChars = Math.Min(maxVisibleChars, Math.Max(256, capByWidth));
		}
		string shown = maxVisibleChars < expanded.Length ? expanded[..maxVisibleChars] : expanded;

		reusableSpans.Clear();
		if (activeGrammar.Id != "plaintext") {
			SyntaxHighlightingEngine.Instance.TokenizeSingleLine(shown.AsSpan(), activeGrammar, reusableSpans);
		}

		FormattedText ft = new(
			shown,
			CultureInfo.CurrentUICulture,
			FlowDirection.LeftToRight,
			MonoTypeface,
			FontSizeDip,
			plainTextBrush,
			dpiScale
		);

		for (int i = 0; i < reusableSpans.Count; i++) {
			SyntaxSpan span = reusableSpans[i];
			if (span.Start >= shown.Length) {
				break;
			}
			int safeLen = Math.Min(span.Length, shown.Length - span.Start);
			if (safeLen > 0 && (uint)span.Kind < (uint)syntaxBrushes.Length) {
				ft.SetForegroundBrush(syntaxBrushes[(int)span.Kind], span.Start, safeLen);
			}
		}

		double textY = rowTop + Math.Max(0.0, (RowHeightDip - ft.Height) * 0.5);
		dc.DrawText(ft, new Point(x, textY));
	}

	protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) {
		base.OnMouseLeftButtonDown(e);
		if (TouchTapHoldStateMachine.IsTouchPromotedMouseEvent(e)) {
			return;
		}
		_ = Focus();
		int total = RowCount;
		if (total == 0) {
			return;
		}
		int row = Math.Clamp((int)Math.Floor((e.GetPosition(this).Y - TopPadDip + VerticalOffset) / RowHeightDip), 0, total - 1);
		if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && selectedStartRow >= 0) {
			selectedEndRow = row;
		} else {
			selectedStartRow = row;
			selectedEndRow = row;
		}
		isDraggingRows = true;
		_ = CaptureMouse();
		InvalidateVisual();
		e.Handled = true;
	}

	protected override void OnMouseMove(MouseEventArgs e) {
		base.OnMouseMove(e);
		if (!isDraggingRows || RowCount == 0) {
			return;
		}
		int row = Math.Clamp((int)Math.Floor((e.GetPosition(this).Y - TopPadDip + VerticalOffset) / RowHeightDip), 0, RowCount - 1);
		if (row != selectedEndRow) {
			selectedEndRow = row;
			InvalidateVisual();
		}
	}

	protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) {
		base.OnMouseLeftButtonUp(e);
		if (isDraggingRows) {
			isDraggingRows = false;
			if (IsMouseCaptured) {
				ReleaseMouseCapture();
			}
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

	private void SelectRowAt(double localY) {
		int total = RowCount;
		if (total == 0) {
			return;
		}
		int row = Math.Clamp((int)Math.Floor((localY - TopPadDip + VerticalOffset) / RowHeightDip), 0, total - 1);
		selectedStartRow = row;
		selectedEndRow = row;
		InvalidateVisual();
	}

	private void OpenContextMenuAt(Point localPos) {
		_ = Focus();
		ContextMenu menu = new();
		MenuItem copyItem = new() {
			Header = new TextBlock { Text = AppStrings.GitDiff_CopySelectedLines },
			Icon = new IconView { Icon = IconNameEnum.Copy_Regular, FontSize = 16 },
			IsEnabled = selectedStartRow >= 0,
			InputGestureText = "Ctrl+C",
		};
		copyItem.Click += (_, _) => CopySelectionToClipboard();
		_ = menu.Items.Add(copyItem);

		MenuItem selectAll = new() {
			Header = new TextBlock { Text = AppStrings.Common_SelectAll },
			Icon = new IconView { Icon = IconNameEnum.SelectAllOn_Regular, FontSize = 16 },
			IsEnabled = RowCount > 0,
			InputGestureText = "Ctrl+A",
		};
		selectAll.Click += (_, _) => {
			if (RowCount > 0) {
				selectedStartRow = 0;
				selectedEndRow = RowCount - 1;
				InvalidateVisual();
			}
		};
		_ = menu.Items.Add(selectAll);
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
		e.ManipulationContainer = this;
		e.Mode = IsSideBySideMode ? ManipulationModes.TranslateY : ManipulationModes.Translate;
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
		if (!IsSideBySideMode && Math.Abs(t.X) > 0.01) {
			SetHorizontalOffset(HorizontalOffset - t.X);
		}
		e.Handled = true;
	}

	protected override void OnManipulationInertiaStarting(ManipulationInertiaStartingEventArgs e) {
		e.TranslationBehavior.DesiredDeceleration = 10.0 * 96.0 / (1000.0 * 1000.0);
		e.Handled = true;
	}

	protected override void OnKeyDown(KeyEventArgs e) {
		base.OnKeyDown(e);
		if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.C && selectedStartRow >= 0) {
			CopySelectionToClipboard();
			e.Handled = true;
		} else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.A && RowCount > 0) {
			selectedStartRow = 0;
			selectedEndRow = RowCount - 1;
			InvalidateVisual();
			e.Handled = true;
		}
	}

	private void CopySelectionToClipboard() {
		string text = GetSelectedRowsText();
		if (text.Length == 0) {
			return;
		}
		try {
			Clipboard.SetDataObject(text, true);
		} catch {
		}
	}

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
		double clamped = IsSideBySideMode ? 0.0 : Math.Clamp(offset, 0.0, max);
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
		HorizontalOffset = IsSideBySideMode ? 0.0 : Math.Clamp(HorizontalOffset, 0.0, maxH);
	}

	protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo) {
		base.OnRenderSizeChanged(sizeInfo);
		ViewportWidth = sizeInfo.NewSize.Width;
		ViewportHeight = sizeInfo.NewSize.Height;
		if (IsSideBySideMode) {
			ExtentWidth = Math.Max(ViewportWidth, 480.0);
		}
		ClampOffsets();
		ScrollOwner?.InvalidateScrollInfo();
		InvalidateVisual();
	}
}
