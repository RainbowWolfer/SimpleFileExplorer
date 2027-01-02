using SimpleFileExplorer.Framework.Mvvm;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SimpleFileExplorer.Views.Dialogs;

public partial class ColorPickerDialog : UserControl {
	private bool draggingSv;
	private bool draggingHue;

	public ColorPickerDialog() {
		InitializeComponent();
		DataContext = new ColorPickerDialogViewModel();
	}

	private void SvSurfaceBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
		draggingSv = true;
		_ = SvSurfaceBorder.CaptureMouse();
		UpdateSvFromMouse(e.GetPosition(SvSurfaceBorder));
		e.Handled = true;
	}

	private void SvSurfaceBorder_MouseMove(object sender, MouseEventArgs e) {
		if (draggingSv && e.LeftButton == MouseButtonState.Pressed) {
			UpdateSvFromMouse(e.GetPosition(SvSurfaceBorder));
		}
	}

	private void SvSurfaceBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
		if (draggingSv) {
			draggingSv = false;
			SvSurfaceBorder.ReleaseMouseCapture();
			e.Handled = true;
		}
	}

	private void HueBarBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
		draggingHue = true;
		_ = HueBarBorder.CaptureMouse();
		UpdateHueFromMouse(e.GetPosition(HueBarBorder));
		e.Handled = true;
	}

	private void HueBarBorder_MouseMove(object sender, MouseEventArgs e) {
		if (draggingHue && e.LeftButton == MouseButtonState.Pressed) {
			UpdateHueFromMouse(e.GetPosition(HueBarBorder));
		}
	}

	private void HueBarBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
		if (draggingHue) {
			draggingHue = false;
			HueBarBorder.ReleaseMouseCapture();
			e.Handled = true;
		}
	}

	private void UpdateSvFromMouse(Point pos) {
		if (DataContext is not ColorPickerDialogViewModel vm) {
			return;
		}
		double w = Math.Max(1.0, SvSurfaceBorder.ActualWidth);
		double h = Math.Max(1.0, SvSurfaceBorder.ActualHeight);
		double s = Math.Clamp(pos.X / w, 0.0, 1.0);
		double v = Math.Clamp(1.0 - (pos.Y / h), 0.0, 1.0);
		vm.SetSaturationAndValue(s, v);
	}

	private void UpdateHueFromMouse(Point pos) {
		if (DataContext is not ColorPickerDialogViewModel vm) {
			return;
		}
		double h = Math.Max(1.0, HueBarBorder.ActualHeight);
		double hueDeg = Math.Clamp(pos.Y / h, 0.0, 1.0) * 360.0;
		if (hueDeg >= 360.0) {
			hueDeg = 359.9;
		}
		vm.SetHueDegrees(hueDeg);
	}
}

internal sealed record ColorSwatchOption(string Hex, SolidColorBrush SwatchBrush);

internal sealed record ColorPickerDialogParameter(
	string Title,
	string? InitialHexColor
) {
	public string? ResultHexColor { get; set; }
}

internal sealed class ColorPickerDialogViewModel : DialogViewModelOkCancel<ColorPickerDialogParameter> {
	private const double SvCanvasWidth = 210.0;
	private const double SvCanvasHeight = 154.0;
	private const double HueBarHeight = 154.0;

	private static readonly IReadOnlyList<ColorSwatchOption> BuiltInSwatches = BuildSwatches();

	private bool suppressSync;
	private double hueDegrees;
	private double saturation = 0.75;
	private double valueBrightness = 0.90;
	private Color currentColor = Color.FromRgb(59, 130, 246);

	public IReadOnlyList<ColorSwatchOption> PresetSwatches => BuiltInSwatches;

	public SolidColorBrush PureHueBrush { get; private set => SetProperty(ref field, value, nameof(PureHueBrush)); }

	public SolidColorBrush SelectedColorBrush { get; private set => SetProperty(ref field, value, nameof(SelectedColorBrush)); }

	public SolidColorBrush InitialColorBrush { get; private set => SetProperty(ref field, value, nameof(InitialColorBrush)); }

	public double SvCursorLeft { get; private set => SetProperty(ref field, value, nameof(SvCursorLeft)); }

	public double SvCursorTop { get; private set => SetProperty(ref field, value, nameof(SvCursorTop)); }

	public double HueIndicatorTop { get; private set => SetProperty(ref field, value, nameof(HueIndicatorTop)); }

	public string HexInput {
		get;
		set {
			if (SetProperty(ref field, value, nameof(HexInput)) && !suppressSync) {
				if (ColorHexHelper.TryParseHexColor(value, out Color parsed)) {
					ApplyRgbColor(parsed, updateHexText: false, updateRgbText: true);
				}
			}
		}
	} = string.Empty;

	public string RedInput {
		get;
		set {
			if (SetProperty(ref field, value, nameof(RedInput)) && !suppressSync) {
				TrySyncFromRgbBoxes();
			}
		}
	} = "0";

	public string GreenInput {
		get;
		set {
			if (SetProperty(ref field, value, nameof(GreenInput)) && !suppressSync) {
				TrySyncFromRgbBoxes();
			}
		}
	} = "0";

	public string BlueInput {
		get;
		set {
			if (SetProperty(ref field, value, nameof(BlueInput)) && !suppressSync) {
				TrySyncFromRgbBoxes();
			}
		}
	} = "0";

	public IDelegateCommand PickPresetCommand => field ??= new DelegateCommand<string>(hex => {
		if (ColorHexHelper.TryParseHexColor(hex, out Color c)) {
			ApplyRgbColor(c, updateHexText: true, updateRgbText: true);
		}
	});

	public ColorPickerDialogViewModel() {
		DialogTitle = AppStrings.ColorPicker_DialogTitle;
		ConfirmDialogCommand.Content = AppStrings.Common_Ok;
		CancelDialogCommand.Content = AppStrings.Common_Cancel;

		Color defaultCol = Color.FromRgb(91, 141, 239);
		InitialColorBrush = FileNameColorFilterService.Instance.GetFrozenBrush(defaultCol);
		ApplyRgbColor(defaultCol, updateHexText: true, updateRgbText: true);
	}

	protected override void OnInitialized() {
		if (Parameter is null) {
			return;
		}
		if (!string.IsNullOrWhiteSpace(Parameter.Title)) {
			DialogTitle = Parameter.Title;
		}

		Color init = ColorHexHelper.TryParseHexColor(Parameter.InitialHexColor, out Color parsed)
			? parsed
			: Color.FromRgb(91, 141, 239);
		InitialColorBrush = FileNameColorFilterService.Instance.GetFrozenBrush(init);
		ApplyRgbColor(init, updateHexText: true, updateRgbText: true);
	}

	public void SetSaturationAndValue(double s, double v) {
		saturation = Math.Clamp(s, 0.0, 1.0);
		valueBrightness = Math.Clamp(v, 0.0, 1.0);
		UpdateFromHsv();
	}

	public void SetHueDegrees(double hDeg) {
		hueDegrees = Math.Clamp(hDeg, 0.0, 359.9);
		UpdateFromHsv();
	}

	private void UpdateFromHsv() {
		currentColor = ColorHexHelper.HsvToRgb(hueDegrees, saturation, valueBrightness);
		RefreshBrushesAndText(updateHexText: true, updateRgbText: true);
	}

	private void TrySyncFromRgbBoxes() {
		if (byte.TryParse(RedInput.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out byte r)
			&& byte.TryParse(GreenInput.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out byte g)
			&& byte.TryParse(BlueInput.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out byte b)) {
			ApplyRgbColor(Color.FromRgb(r, g, b), updateHexText: true, updateRgbText: false);
		}
	}

	private void ApplyRgbColor(Color color, bool updateHexText, bool updateRgbText) {
		currentColor = Color.FromRgb(color.R, color.G, color.B);
		ColorHexHelper.RgbToHsv(currentColor, out double h, out double s, out double v);
		if (s > 1e-4) {
			hueDegrees = h;
		}
		saturation = s;
		valueBrightness = v;
		RefreshBrushesAndText(updateHexText, updateRgbText);
	}

	private void RefreshBrushesAndText(bool updateHexText, bool updateRgbText) {
		Color pureHue = ColorHexHelper.HsvToRgb(hueDegrees, 1.0, 1.0);
		PureHueBrush = FileNameColorFilterService.Instance.GetFrozenBrush(pureHue);
		SelectedColorBrush = FileNameColorFilterService.Instance.GetFrozenBrush(currentColor);

		SvCursorLeft = Math.Clamp((saturation * SvCanvasWidth) - 6.0, -4.0, SvCanvasWidth - 8.0);
		SvCursorTop = Math.Clamp(((1.0 - valueBrightness) * SvCanvasHeight) - 6.0, -4.0, SvCanvasHeight - 8.0);
		HueIndicatorTop = Math.Clamp((hueDegrees / 360.0 * HueBarHeight) - 2.5, 0.0, HueBarHeight - 5.0);

		suppressSync = true;
		try {
			if (updateHexText) {
				HexInput = ColorHexHelper.ToHexRgb(currentColor);
			}
			if (updateRgbText) {
				RedInput = currentColor.R.ToString(CultureInfo.InvariantCulture);
				GreenInput = currentColor.G.ToString(CultureInfo.InvariantCulture);
				BlueInput = currentColor.B.ToString(CultureInfo.InvariantCulture);
			}
		} finally {
			suppressSync = false;
		}
	}

	protected override bool Validate(out string message) {
		if (ColorHexHelper.TryParseHexColor(HexInput, out Color parsed)) {
			currentColor = Color.FromRgb(parsed.R, parsed.G, parsed.B);
			message = string.Empty;
			return true;
		}

		message = AppStrings.ColorPicker_InvalidHex;
		return false;
	}

	protected override bool OnConfirmed() {
		Parameter?.ResultHexColor = ColorHexHelper.ToHexRgb(currentColor);
		return true;
	}

	private static IReadOnlyList<ColorSwatchOption> BuildSwatches() {
		string[] hexes = [
			"#D94235", "#EF4444", "#E07E8D", "#B84B8C", "#D946EF", "#A855F7",
			"#6366F1", "#3B82F6", "#5B8DEF", "#4A90E2", "#38BDF8", "#14B8A6",
			"#22C55E", "#38A050", "#65A30D", "#5C9E1B", "#A3E635", "#FEF08A",
			"#FBBF24", "#DF7A1E", "#F97316", "#A1A8B5", "#64748B", "#FFFFFF",
		];

		List<ColorSwatchOption> list = new(hexes.Length);
		foreach (string hex in hexes) {
			_ = ColorHexHelper.TryParseHexColor(hex, out Color c);
			list.Add(new ColorSwatchOption(hex, FileNameColorFilterService.Instance.GetFrozenBrush(c)));
		}
		return list;
	}
}
