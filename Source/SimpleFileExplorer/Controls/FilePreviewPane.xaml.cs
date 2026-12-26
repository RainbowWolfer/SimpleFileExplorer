using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SimpleFileExplorer.Controls;

public partial class FilePreviewPane : UserControl {
	private FilePreviewPaneViewModel? attachedVm;
	private bool isPanningImage;
	private Point lastPanMousePoint;

	public FilePreviewPane() {
		InitializeComponent();
		DataContextChanged += OnDataContextChanged;
	}

	private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e) {
		if (attachedVm is not null) {
			attachedVm.TabularDataChanged -= RebuildCsvTableVisual;
			attachedVm.ResetImageTransformRequested -= ResetImageTransforms;
		}

		attachedVm = e.NewValue as FilePreviewPaneViewModel;
		if (attachedVm is not null) {
			attachedVm.TabularDataChanged += RebuildCsvTableVisual;
			attachedVm.ResetImageTransformRequested += ResetImageTransforms;
		}
	}

	private void ResetImageTransforms() {
		if (attachedVm is not null) {
			ImageScaleTransform.ScaleX = attachedVm.ImageZoomScale;
			ImageScaleTransform.ScaleY = attachedVm.ImageZoomScale;
		} else {
			ImageScaleTransform.ScaleX = 1.0;
			ImageScaleTransform.ScaleY = 1.0;
		}
		ImageTranslateTransform.X = 0.0;
		ImageTranslateTransform.Y = 0.0;
	}

	private void ImageViewportBorder_PreviewMouseWheel(object sender, MouseWheelEventArgs e) {
		if (attachedVm?.PreviewBitmap is null || e.Delta == 0) {
			return;
		}

		double baseScale = attachedVm.IsImageFitMode ? ComputeCurrentFitScale() : attachedVm.ImageZoomScale;
		double factor = e.Delta > 0 ? 1.18 : (1.0 / 1.18);
		double nextScale = Math.Clamp(baseScale * factor, 0.1, 8.0);

		attachedVm.IsImageFitMode = false;
		attachedVm.ImageZoomScale = nextScale;
		ImageScaleTransform.ScaleX = nextScale;
		ImageScaleTransform.ScaleY = nextScale;
		e.Handled = true;
	}

	private void ImageViewportBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
		if (attachedVm?.PreviewBitmap is null) {
			return;
		}

		if (e.ClickCount == 2) {
			if (attachedVm.IsImageFitMode) {
				attachedVm.ActualSizeImageCommand.Execute(null);
			} else {
				attachedVm.FitImageCommand.Execute(null);
			}
			e.Handled = true;
			return;
		}

		if (!attachedVm.IsImageFitMode) {
			isPanningImage = true;
			lastPanMousePoint = e.GetPosition(ImageViewportBorder);
			_ = ImageViewportBorder.CaptureMouse();
			e.Handled = true;
		}
	}

	private void ImageViewportBorder_MouseMove(object sender, MouseEventArgs e) {
		if (!isPanningImage) {
			return;
		}
		if (e.LeftButton != MouseButtonState.Pressed) {
			EndImagePan();
			return;
		}

		Point cur = e.GetPosition(ImageViewportBorder);
		Vector delta = cur - lastPanMousePoint;
		lastPanMousePoint = cur;
		ImageTranslateTransform.X += delta.X;
		ImageTranslateTransform.Y += delta.Y;
	}

	private void ImageViewportBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
		if (isPanningImage) {
			EndImagePan();
			e.Handled = true;
		}
	}

	private void EndImagePan() {
		isPanningImage = false;
		if (ImageViewportBorder.IsMouseCaptured) {
			ImageViewportBorder.ReleaseMouseCapture();
		}
	}

	private void ImageViewportBorder_ManipulationDelta(object sender, ManipulationDeltaEventArgs e) {
		if (attachedVm?.PreviewBitmap is null) {
			return;
		}

		double scaleFactor = (e.DeltaManipulation.Scale.X + e.DeltaManipulation.Scale.Y) * 0.5;
		if (Math.Abs(scaleFactor - 1.0) > 0.001) {
			double baseScale = attachedVm.IsImageFitMode ? ComputeCurrentFitScale() : attachedVm.ImageZoomScale;
			double nextScale = Math.Clamp(baseScale * scaleFactor, 0.1, 8.0);
			attachedVm.IsImageFitMode = false;
			attachedVm.ImageZoomScale = nextScale;
			ImageScaleTransform.ScaleX = nextScale;
			ImageScaleTransform.ScaleY = nextScale;
		}

		if (!attachedVm.IsImageFitMode) {
			ImageTranslateTransform.X += e.DeltaManipulation.Translation.X;
			ImageTranslateTransform.Y += e.DeltaManipulation.Translation.Y;
		}

		e.Handled = true;
	}

	private double ComputeCurrentFitScale() {
		if (attachedVm?.PreviewBitmap is null) {
			return 1.0;
		}

		double availW = Math.Max(32.0, ImageViewportBorder.ActualWidth - 24.0);
		double availH = Math.Max(32.0, ImageViewportBorder.ActualHeight - 24.0);
		double bmpW = Math.Max(1.0, attachedVm.PreviewBitmap.Width);
		double bmpH = Math.Max(1.0, attachedVm.PreviewBitmap.Height);
		return Math.Min(1.0, Math.Min(availW / bmpW, availH / bmpH));
	}

	private void RebuildCsvTableVisual(TabularPreviewData? table) {
		CsvTableHostGrid.Children.Clear();
		CsvTableHostGrid.RowDefinitions.Clear();
		CsvTableHostGrid.ColumnDefinitions.Clear();

		if (table is null || table.Headers.Count == 0) {
			return;
		}

		int colCount = table.Headers.Count;
		for (int c = 0; c < colCount; c++) {
			CsvTableHostGrid.ColumnDefinitions.Add(new ColumnDefinition {
				Width = GridLength.Auto,
				MinWidth = 72.0,
				MaxWidth = 260.0,
			});
		}

		CsvTableHostGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(28.0) });
		for (int r = 0; r < table.Rows.Count; r++) {
			CsvTableHostGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(26.0) });
		}

		// 表头行
		for (int c = 0; c < colCount; c++) {
			Border headerCell = new() {
				Padding = new Thickness(10, 0, 10, 0),
				BorderThickness = new Thickness(0, 0, 1, 1),
			};
			headerCell.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.Header");
			headerCell.SetResourceReference(Border.BorderBrushProperty, "Brush.Border.Subtle");

			TextBlock headerText = new() {
				Text = table.Headers[c],
				FontSize = 12.0,
				FontWeight = FontWeights.SemiBold,
				VerticalAlignment = VerticalAlignment.Center,
				TextTrimming = TextTrimming.CharacterEllipsis,
				ToolTip = table.Headers[c],
			};
			headerText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Secondary");
			headerCell.Child = headerText;

			Grid.SetRow(headerCell, 0);
			Grid.SetColumn(headerCell, c);
			_ = CsvTableHostGrid.Children.Add(headerCell);
		}

		// 数据行（斑马纹 + 单行省略）
		for (int r = 0; r < table.Rows.Count; r++) {
			IReadOnlyList<string> rowCells = table.Rows[r];
			bool isAlt = (r & 1) == 1;

			for (int c = 0; c < colCount; c++) {
				string val = c < rowCells.Count ? rowCells[c] : string.Empty;
				Border dataCell = new() {
					Padding = new Thickness(10, 0, 10, 0),
					BorderThickness = new Thickness(0, 0, 1, 1),
				};
				if (isAlt) {
					dataCell.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.RowAlternate");
				}
				dataCell.SetResourceReference(Border.BorderBrushProperty, "Brush.Border.Subtle");

				TextBlock cellText = new() {
					Text = val,
					FontSize = 12.0,
					VerticalAlignment = VerticalAlignment.Center,
					TextTrimming = TextTrimming.CharacterEllipsis,
					ToolTip = val.Length > 24 ? val : null,
				};
				cellText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Primary");
				dataCell.Child = cellText;

				Grid.SetRow(dataCell, r + 1);
				Grid.SetColumn(dataCell, c);
				_ = CsvTableHostGrid.Children.Add(dataCell);
			}
		}
	}
}
