using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SimpleFileExplorer.Controls;

/// <summary>
/// 按 Markdown 块类型精确分派最轻量模板，彻底避免普通段落/标题也实例化隐藏的 CodePreviewControl 或表格控件。
/// </summary>
public sealed class MarkdownBlockTemplateSelector : DataTemplateSelector {
	public DataTemplate? Heading1Template { get; set; }
	public DataTemplate? Heading2Template { get; set; }
	public DataTemplate? Heading3Template { get; set; }
	public DataTemplate? ParagraphTemplate { get; set; }
	public DataTemplate? QuoteTemplate { get; set; }
	public DataTemplate? CodeBlockTemplate { get; set; }
	public DataTemplate? TableTemplate { get; set; }

	public override DataTemplate? SelectTemplate(object item, DependencyObject container) {
		if (item is not MarkdownBlockItemViewModel vm) {
			return base.SelectTemplate(item, container);
		}

		return vm.Block.Kind switch {
			MarkdownBlockKind.Heading1 => Heading1Template,
			MarkdownBlockKind.Heading2 => Heading2Template,
			MarkdownBlockKind.Heading3 => Heading3Template,
			MarkdownBlockKind.Quote => QuoteTemplate,
			MarkdownBlockKind.CodeBlock => CodeBlockTemplate,
			MarkdownBlockKind.Table => TableTemplate,
			_ => ParagraphTemplate,
		};
	}
}

/// <summary>
/// 轻量级 GFM 表格渲染控件：列宽按内容权重等比分配并自动换行，深浅色全动态资源绑定。
/// </summary>
public sealed class MarkdownTableControl : Border {
	public static readonly DependencyProperty TableBlockProperty = DependencyProperty.Register(
		nameof(TableBlock),
		typeof(MarkdownPreviewBlock),
		typeof(MarkdownTableControl),
		new PropertyMetadata(null, OnTableBlockChanged)
	);

	public MarkdownPreviewBlock? TableBlock {
		get => (MarkdownPreviewBlock?)GetValue(TableBlockProperty);
		set => SetValue(TableBlockProperty, value);
	}

	public MarkdownTableControl() {
		Margin = new Thickness(0, 4, 0, 10);
		CornerRadius = new CornerRadius(4);
		BorderThickness = new Thickness(1);
		SnapsToDevicePixels = true;
		ClipToBounds = true;
		SetResourceReference(BorderBrushProperty, "Brush.Border.Default");
		SetResourceReference(BackgroundProperty, "Brush.Surface");
	}

	private static void OnTableBlockChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is MarkdownTableControl ctrl) {
			ctrl.RebuildTable(e.NewValue as MarkdownPreviewBlock);
		}
	}

	private void RebuildTable(MarkdownPreviewBlock? block) {
		if (block is null || block.Kind != MarkdownBlockKind.Table || block.TableHeaders is not { Count: > 0 } headers) {
			Child = null;
			return;
		}

		IReadOnlyList<IReadOnlyList<string>> rows = block.TableRows ?? [];
		IReadOnlyList<MarkdownTableAlignment> alignments = block.TableAlignments ?? [];
		int colCount = headers.Count;

		// 按各列视觉字符长度计算合理比例权重（短列紧凑、长说明列宽敞）
		double[] weights = new double[colCount];
		for (int c = 0; c < colCount; c++) {
			int maxLen = EstimateDisplayLength(headers[c]);
			for (int r = 0; r < rows.Count; r++) {
				if (c < rows[r].Count) {
					int cellLen = EstimateDisplayLength(rows[r][c]);
					if (cellLen > maxLen) {
						maxLen = cellLen;
					}
				}
			}
			weights[c] = Math.Clamp(Math.Sqrt(Math.Max(4, maxLen)), 1.0, 3.6);
		}

		Grid grid = new() { SnapsToDevicePixels = true };
		for (int c = 0; c < colCount; c++) {
			grid.ColumnDefinitions.Add(new ColumnDefinition {
				Width = new GridLength(weights[c], GridUnitType.Star),
				MinWidth = 48.0,
			});
		}

		int totalRows = 1 + rows.Count;
		for (int r = 0; r < totalRows; r++) {
			grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		}

		// 表头行
		for (int c = 0; c < colCount; c++) {
			Border cellBorder = new() {
				Padding = new Thickness(10, 6, 10, 6),
				BorderThickness = new Thickness(c > 0 ? 1 : 0, 0, 0, rows.Count > 0 ? 1 : 0),
				SnapsToDevicePixels = true,
			};
			cellBorder.SetResourceReference(BackgroundProperty, "Brush.Surface.Header");
			cellBorder.SetResourceReference(BorderBrushProperty, "Brush.Border.Default");

			TextBlock tb = new() {
				Text = headers[c],
				FontSize = 12,
				FontWeight = FontWeights.SemiBold,
				TextWrapping = TextWrapping.Wrap,
				TextAlignment = MapAlignment(c < alignments.Count ? alignments[c] : MarkdownTableAlignment.Left),
			};
			tb.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Primary");
			cellBorder.Child = tb;

			Grid.SetRow(cellBorder, 0);
			Grid.SetColumn(cellBorder, c);
			_ = grid.Children.Add(cellBorder);
		}

		// 数据行（轻斑马纹）
		for (int r = 0; r < rows.Count; r++) {
			IReadOnlyList<string> row = rows[r];
			bool isAlt = (r % 2) == 1;
			bool hasBottomBorder = r < rows.Count - 1;
			for (int c = 0; c < colCount; c++) {
				Border cellBorder = new() {
					Padding = new Thickness(10, 5, 10, 5),
					BorderThickness = new Thickness(c > 0 ? 1 : 0, 0, 0, hasBottomBorder ? 1 : 0),
					SnapsToDevicePixels = true,
				};
				cellBorder.SetResourceReference(BackgroundProperty, isAlt ? "Brush.Surface.RowAlternate" : "Brush.Surface");
				cellBorder.SetResourceReference(BorderBrushProperty, "Brush.Border.Subtle");

				TextBlock tb = new() {
					Text = c < row.Count ? row[c] : string.Empty,
					FontSize = 12,
					LineHeight = 18,
					TextWrapping = TextWrapping.Wrap,
					TextAlignment = MapAlignment(c < alignments.Count ? alignments[c] : MarkdownTableAlignment.Left),
				};
				tb.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Primary");
				cellBorder.Child = tb;

				Grid.SetRow(cellBorder, r + 1);
				Grid.SetColumn(cellBorder, c);
				_ = grid.Children.Add(cellBorder);
			}
		}

		Child = grid;
	}

	private static TextAlignment MapAlignment(MarkdownTableAlignment alignment) => alignment switch {
		MarkdownTableAlignment.Center => TextAlignment.Center,
		MarkdownTableAlignment.Right => TextAlignment.Right,
		_ => TextAlignment.Left,
	};

	private static int EstimateDisplayLength(string text) {
		if (string.IsNullOrEmpty(text)) {
			return 0;
		}
		int len = 0;
		int limit = Math.Min(text.Length, 80);
		for (int i = 0; i < limit; i++) {
			len += text[i] > 127 ? 2 : 1;
		}
		return len;
	}
}
