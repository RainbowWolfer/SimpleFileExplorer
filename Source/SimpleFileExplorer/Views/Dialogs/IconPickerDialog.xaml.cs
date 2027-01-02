using SimpleFileExplorer.Framework.Mvvm;
using Microsoft.Win32;
using RW.Icons;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SimpleFileExplorer.Views.Dialogs;

public partial class IconPickerDialog : UserControl {
	public IconPickerDialog() {
		InitializeComponent();
		DataContext = new IconPickerDialogViewModel();
	}

	private void BuiltInIconTile_Click(object sender, RoutedEventArgs e) {
		if (DataContext is IconPickerDialogViewModel vm
			&& sender is FrameworkElement { Tag: BuiltInIconCell cell }) {
			vm.SelectBuiltInCell(cell);
		}
	}

	private void BuiltInIconTile_MouseDoubleClick(object sender, MouseButtonEventArgs e) {
		if (DataContext is IconPickerDialogViewModel vm
			&& sender is FrameworkElement { Tag: BuiltInIconCell cell }) {
			vm.SelectBuiltInCell(cell);
			vm.ConfirmFromDoubleClick();
		}
	}

	private void ColorSwatch_Click(object sender, RoutedEventArgs e) {
		if (DataContext is IconPickerDialogViewModel vm
			&& sender is FrameworkElement { Tag: string hex }) {
			vm.IconColorHex = hex;
		}
	}

	private void ExternalFrameTile_Click(object sender, RoutedEventArgs e) {
		if (DataContext is IconPickerDialogViewModel vm
			&& sender is FrameworkElement { Tag: ExternalIconFrameCell cell }) {
			vm.SelectExternalFrame(cell);
		}
	}

	private void ExternalFrameTile_MouseDoubleClick(object sender, MouseButtonEventArgs e) {
		if (DataContext is IconPickerDialogViewModel vm
			&& sender is FrameworkElement { Tag: ExternalIconFrameCell cell }) {
			vm.SelectExternalFrame(cell);
			vm.ConfirmFromDoubleClick();
		}
	}
}

internal sealed record IconPickerDialogParameter(
	CustomIconSourceKind InitialSourceKind = CustomIconSourceKind.BuiltInVector,
	IconNameEnum InitialBuiltInIcon = IconNameEnum.Folder_Regular,
	string? InitialColorHex = null,
	string? InitialExternalPath = null,
	int InitialExternalIndex = 0
) {
	public CustomIconSourceKind ResultSourceKind { get; set; } = InitialSourceKind;
	public IconNameEnum ResultBuiltInIcon { get; set; } = InitialBuiltInIcon;
	public string ResultColorHex { get; set; } = InitialColorHex ?? string.Empty;
	public string ResultExternalPath { get; set; } = InitialExternalPath ?? string.Empty;
	public int ResultExternalIndex { get; set; } = InitialExternalIndex;
}

internal sealed class IconColorSwatchOption {
	public string Name { get; }
	public string Hex { get; }
	public Brush Brush { get; }

	public IconColorSwatchOption(string name, string hex, Color color) {
		Name = name;
		Hex = hex;
		SolidColorBrush b = new(color);
		b.Freeze();
		Brush = b;
	}
}

internal sealed class BuiltInIconCell : BindableBase {
	private static readonly Brush TransparentBrush = Brushes.Transparent;
	private bool isSelected;

	public IconNameEnum Icon { get; }
	public string FullName { get; }
	public string ShortLabel { get; }

	public bool IsSelected {
		get => isSelected;
		set {
			if (SetProperty(ref isSelected, value, nameof(IsSelected))) {
				RaisePropertyChanged(nameof(SelectionBackground));
				RaisePropertyChanged(nameof(SelectionBorderBrush));
			}
		}
	}

	public Brush SelectionBackground => isSelected
		? (Application.Current?.TryFindResource("Brush.Surface.Selected") as Brush ?? TransparentBrush)
		: TransparentBrush;

	public Brush SelectionBorderBrush => isSelected
		? (Application.Current?.TryFindResource("Brush.Accent") as Brush ?? TransparentBrush)
		: TransparentBrush;

	public BuiltInIconCell(IconNameEnum icon, string fullName, string shortLabel, bool isSelected) {
		Icon = icon;
		FullName = fullName;
		ShortLabel = shortLabel;
		this.isSelected = isSelected;
	}
}

internal sealed class BuiltInIconRow {
	public IReadOnlyList<BuiltInIconCell> Cells { get; }

	public BuiltInIconRow(IReadOnlyList<BuiltInIconCell> cells) => Cells = cells;
}

internal sealed class ExternalIconFrameCell : BindableBase {
	private static readonly Brush TransparentBrush = Brushes.Transparent;
	private bool isSelected;

	public int Index { get; }
	public string IndexLabel { get; }
	public ImageSource Icon { get; }

	public bool IsSelected {
		get => isSelected;
		set {
			if (SetProperty(ref isSelected, value, nameof(IsSelected))) {
				RaisePropertyChanged(nameof(SelectionBackground));
				RaisePropertyChanged(nameof(SelectionBorderBrush));
			}
		}
	}

	public Brush SelectionBackground => isSelected
		? (Application.Current?.TryFindResource("Brush.Surface.Selected") as Brush ?? TransparentBrush)
		: TransparentBrush;

	public Brush SelectionBorderBrush => isSelected
		? (Application.Current?.TryFindResource("Brush.Accent") as Brush ?? TransparentBrush)
		: TransparentBrush;

	public ExternalIconFrameCell(int index, ImageSource icon, bool isSelected) {
		Index = index;
		IndexLabel = $"#{index}";
		Icon = icon;
		this.isSelected = isSelected;
	}
}

internal sealed class ExternalIconFrameRow {
	public IReadOnlyList<ExternalIconFrameCell> Cells { get; }

	public ExternalIconFrameRow(IReadOnlyList<ExternalIconFrameCell> cells) => Cells = cells;
}

internal sealed class IconPickerDialogViewModel : DialogViewModelOkCancel<IconPickerDialogParameter> {
	private const int GridColumns = 8;

	private readonly record struct CachedIconDescriptor(
		IconNameEnum Icon,
		string FullName,
		string ShortLabel,
		bool IsFilled
	);

	private static readonly CachedIconDescriptor[] AllBuiltInIcons = BuildIconCatalog();

	private CancellationTokenSource? externalLoadCts;
	private Window? hostWindow;
	private BuiltInIconCell? currentSelectedBuiltInCell;
	private ExternalIconFrameCell? currentSelectedExternalCell;
	private bool isBuiltInTabSelected = true;
	private bool isVariantAll = true;
	private bool isVariantRegular;
	private bool isVariantFilled;
	private IconNameEnum selectedBuiltInIcon = IconNameEnum.Folder_Regular;
	private string iconColorHex = string.Empty;
	private string externalFilePath = string.Empty;
	private int selectedExternalIndex;
	private bool hasExternalFrames;

	public ObservableCollection<BuiltInIconRow> BuiltInRows { get; } = [];

	public ObservableCollection<ExternalIconFrameRow> ExternalFrameRows { get; } = [];

	public IReadOnlyList<IconColorSwatchOption> ColorSwatches { get; } = [
		new(AppStrings.IconPicker_ColorSky, "#38BDF8", Color.FromRgb(56, 189, 248)),
		new(AppStrings.IconPicker_ColorAmber, "#F59E0B", Color.FromRgb(245, 158, 11)),
		new(AppStrings.IconPicker_ColorEmerald, "#34D399", Color.FromRgb(52, 211, 153)),
		new(AppStrings.IconPicker_ColorLavender, "#A78BFA", Color.FromRgb(167, 139, 250)),
		new(AppStrings.IconPicker_ColorPink, "#F472B6", Color.FromRgb(244, 114, 182)),
		new(AppStrings.IconPicker_ColorCoral, "#FB7185", Color.FromRgb(251, 113, 133)),
		new(AppStrings.IconPicker_ColorOrange, "#FB923C", Color.FromRgb(251, 146, 60)),
		new(AppStrings.IconPicker_ColorCobalt, "#60A5FA", Color.FromRgb(96, 165, 250)),
		new(AppStrings.IconPicker_ColorSlate, "#94A3B8", Color.FromRgb(148, 163, 184)),
		new(AppStrings.IconPicker_ColorYellow, "#EAB308", Color.FromRgb(234, 179, 8)),
	];

	public bool IsBuiltInTabSelected {
		get => isBuiltInTabSelected;
		set {
			if (SetProperty(ref isBuiltInTabSelected, value, nameof(IsBuiltInTabSelected))) {
				RaisePropertyChanged(nameof(IsExternalTabSelected));
				RaisePropertyChanged(nameof(BuiltInTabVisibility));
				RaisePropertyChanged(nameof(ExternalTabVisibility));
				RaisePreviewChanged();
			}
		}
	}

	public bool IsExternalTabSelected {
		get => !isBuiltInTabSelected;
		set => IsBuiltInTabSelected = !value;
	}

	public Visibility BuiltInTabVisibility => isBuiltInTabSelected ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ExternalTabVisibility => isBuiltInTabSelected ? Visibility.Collapsed : Visibility.Visible;

	public bool IsVariantAll {
		get => isVariantAll;
		set {
			if (SetProperty(ref isVariantAll, value, nameof(IsVariantAll)) && value) {
				isVariantRegular = false;
				isVariantFilled = false;
				RaisePropertyChanged(nameof(IsVariantRegular));
				RaisePropertyChanged(nameof(IsVariantFilled));
				RebuildBuiltInGrid();
			}
		}
	}

	public bool IsVariantRegular {
		get => isVariantRegular;
		set {
			if (SetProperty(ref isVariantRegular, value, nameof(IsVariantRegular)) && value) {
				isVariantAll = false;
				isVariantFilled = false;
				RaisePropertyChanged(nameof(IsVariantAll));
				RaisePropertyChanged(nameof(IsVariantFilled));
				RebuildBuiltInGrid();
			}
		}
	}

	public bool IsVariantFilled {
		get => isVariantFilled;
		set {
			if (SetProperty(ref isVariantFilled, value, nameof(IsVariantFilled)) && value) {
				isVariantAll = false;
				isVariantRegular = false;
				RaisePropertyChanged(nameof(IsVariantAll));
				RaisePropertyChanged(nameof(IsVariantRegular));
				RebuildBuiltInGrid();
			}
		}
	}

	public string BuiltInSearchQuery {
		get;
		set {
			string next = value ?? string.Empty;
			if (SetProperty(ref field, next, nameof(BuiltInSearchQuery))) {
				RaisePropertyChanged(nameof(BuiltInSearchPlaceholderVisibility));
				RebuildBuiltInGrid();
			}
		}
	} = string.Empty;

	public Visibility BuiltInSearchPlaceholderVisibility =>
		string.IsNullOrEmpty(BuiltInSearchQuery) ? Visibility.Visible : Visibility.Collapsed;

	public IconNameEnum SelectedBuiltInIcon {
		get => selectedBuiltInIcon;
		set {
			if (SetProperty(ref selectedBuiltInIcon, value, nameof(SelectedBuiltInIcon))) {
				RaisePreviewChanged();
			}
		}
	}

	public string IconColorHex {
		get => iconColorHex;
		set {
			string next = (value ?? string.Empty).Trim();
			if (SetProperty(ref iconColorHex, next, nameof(IconColorHex))) {
				RaisePropertyChanged(nameof(PreviewBuiltInBrush));
				RaisePreviewChanged();
			}
		}
	}

	public Brush PreviewBuiltInBrush {
		get {
			if (ColorHexHelper.TryParseHexColor(iconColorHex, out Color parsed)) {
				return FileNameColorFilterService.Instance.GetFrozenBrush(parsed);
			}
			return Application.Current?.TryFindResource("Brush.Folder") as Brush ?? Brushes.Goldenrod;
		}
	}

	public string ExternalFilePath {
		get => externalFilePath;
		set {
			string next = (value ?? string.Empty).Trim();
			if (SetProperty(ref externalFilePath, next, nameof(ExternalFilePath))) {
				RaisePropertyChanged(nameof(ExternalPathPlaceholderVisibility));
				ScheduleLoadExternalFrames(next, preserveIndex: false);
				RaisePreviewChanged();
			}
		}
	}

	public Visibility ExternalPathPlaceholderVisibility =>
		string.IsNullOrEmpty(externalFilePath) ? Visibility.Visible : Visibility.Collapsed;

	public int SelectedExternalIndex {
		get => selectedExternalIndex;
		set {
			if (SetProperty(ref selectedExternalIndex, Math.Max(0, value), nameof(SelectedExternalIndex))) {
				RaisePreviewChanged();
			}
		}
	}

	public ImageSource? PreviewExternalImage {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(PreviewExternalImage))) {
				RaisePreviewChanged();
			}
		}
	}

	public Visibility PreviewBuiltInVisibility => (isBuiltInTabSelected || PreviewExternalImage is null)
		? Visibility.Visible
		: Visibility.Collapsed;

	public Visibility PreviewExternalVisibility => (!isBuiltInTabSelected && PreviewExternalImage is not null)
		? Visibility.Visible
		: Visibility.Collapsed;

	public string PreviewSummaryText {
		get {
			if (isBuiltInTabSelected) {
				string name = selectedBuiltInIcon.ToString();
				return string.IsNullOrWhiteSpace(iconColorHex) ? name : $"{name} ({iconColorHex})";
			}
			if (string.IsNullOrWhiteSpace(externalFilePath)) {
				return AppStrings.IconPicker_NoExternalSelected;
			}
			string fileName = Path.GetFileName(externalFilePath);
			return $"{fileName} #{selectedExternalIndex}";
		}
	}

	public string BuiltInMatchCountText {
		get;
		private set => SetProperty(ref field, value, nameof(BuiltInMatchCountText));
	} = string.Empty;

	public string ExternalFrameStatusText {
		get;
		private set => SetProperty(ref field, value, nameof(ExternalFrameStatusText));
	} = string.Empty;

	public string ExternalEmptyMessage {
		get;
		private set => SetProperty(ref field, value, nameof(ExternalEmptyMessage));
	} = AppStrings.IconPicker_SelectExternalPrompt;

	public Visibility ExternalEmptyVisibility => hasExternalFrames ? Visibility.Collapsed : Visibility.Visible;

	public IDelegateCommand ClearColorCommand => field ??= new DelegateCommand(() => {
		IconColorHex = string.Empty;
	});

	public IDelegateCommand BrowseExternalFileCommand => field ??= new DelegateCommand(() => {
		OpenFileDialog dlg = new() {
			Title = AppStrings.IconPicker_BrowseTitle,
			Filter = AppStrings.IconPicker_BrowseFilter,
			CheckFileExists = true,
			RestoreDirectory = true,
		};
		bool? accepted = dlg.ShowDialog();
		ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
		if (accepted == true && !string.IsNullOrWhiteSpace(dlg.FileName)) {
			ExternalFilePath = dlg.FileName;
		}
	});

	public DelegateCommand<string> LoadSystemIconLibraryCommand => field ??= new DelegateCommand<string>(dllName => {
		if (string.IsNullOrWhiteSpace(dllName)) {
			return;
		}
		string sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
		string fullPath = Path.Combine(sysDir, dllName.Trim());
		if (File.Exists(fullPath)) {
			ExternalFilePath = fullPath;
		}
	});

	public IconPickerDialogViewModel() {
		DialogTitle = AppStrings.IconPicker_DialogTitle;
		ConfirmDialogCommand.Content = AppStrings.Common_Ok;
		CancelDialogCommand.Content = AppStrings.Common_Cancel;
	}

	public override void OnWindowInitialized(Window window) {
		base.OnWindowInitialized(window);
		hostWindow = window;
	}

	public void ConfirmFromDoubleClick() {
		DialogCommandResult? res = HandleDialogCommand(ConfirmDialogCommand);
		if (res is { CloseWindow: true } && hostWindow is not null) {
			if (res.DialogResultFlag.HasValue) {
				hostWindow.DialogResult = res.DialogResultFlag;
			} else {
				hostWindow.Close();
			}
		}
	}

	protected override void OnInitialized() {
		if (Parameter is not null) {
			selectedBuiltInIcon = Enum.IsDefined(Parameter.InitialBuiltInIcon)
				? Parameter.InitialBuiltInIcon
				: IconNameEnum.Folder_Regular;
			iconColorHex = (Parameter.InitialColorHex ?? string.Empty).Trim();
			externalFilePath = (Parameter.InitialExternalPath ?? string.Empty).Trim();
			selectedExternalIndex = Math.Max(0, Parameter.InitialExternalIndex);
			isBuiltInTabSelected = Parameter.InitialSourceKind != CustomIconSourceKind.ExternalFile;
		}

		RaisePropertyChanged(nameof(SelectedBuiltInIcon));
		RaisePropertyChanged(nameof(IconColorHex));
		RaisePropertyChanged(nameof(PreviewBuiltInBrush));
		RaisePropertyChanged(nameof(ExternalFilePath));
		RaisePropertyChanged(nameof(ExternalPathPlaceholderVisibility));
		RaisePropertyChanged(nameof(BuiltInSearchPlaceholderVisibility));
		RaisePropertyChanged(nameof(SelectedExternalIndex));
		RaisePropertyChanged(nameof(IsBuiltInTabSelected));
		RaisePropertyChanged(nameof(IsExternalTabSelected));
		RaisePropertyChanged(nameof(BuiltInTabVisibility));
		RaisePropertyChanged(nameof(ExternalTabVisibility));

		RebuildBuiltInGrid();
		if (!string.IsNullOrWhiteSpace(externalFilePath)) {
			ScheduleLoadExternalFrames(externalFilePath, preserveIndex: true);
		}
		RaisePreviewChanged();
	}

	public void SelectBuiltInCell(BuiltInIconCell cell) {
		if (currentSelectedBuiltInCell is not null && !ReferenceEquals(currentSelectedBuiltInCell, cell)) {
			currentSelectedBuiltInCell.IsSelected = false;
		}
		currentSelectedBuiltInCell = cell;
		cell.IsSelected = true;
		SelectedBuiltInIcon = cell.Icon;
	}

	public void SelectExternalFrame(ExternalIconFrameCell cell) {
		if (currentSelectedExternalCell is not null && !ReferenceEquals(currentSelectedExternalCell, cell)) {
			currentSelectedExternalCell.IsSelected = false;
		}
		currentSelectedExternalCell = cell;
		cell.IsSelected = true;
		SelectedExternalIndex = cell.Index;
		PreviewExternalImage = cell.Icon;
	}

	private void RebuildBuiltInGrid() {
		string query = BuiltInSearchQuery.Trim();
		string[] tokens = string.IsNullOrEmpty(query)
			? []
			: query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

		List<BuiltInIconCell> matched = new(tokens.Length == 0 ? AllBuiltInIcons.Length : 256);
		currentSelectedBuiltInCell = null;

		for (int i = 0; i < AllBuiltInIcons.Length; i++) {
			ref readonly CachedIconDescriptor item = ref AllBuiltInIcons[i];
			if (isVariantRegular && item.IsFilled) {
				continue;
			}
			if (isVariantFilled && !item.IsFilled) {
				continue;
			}

			bool ok = true;
			for (int t = 0; t < tokens.Length; t++) {
				if (item.FullName.IndexOf(tokens[t], StringComparison.OrdinalIgnoreCase) < 0) {
					ok = false;
					break;
				}
			}
			if (!ok) {
				continue;
			}

			bool isSel = item.Icon == selectedBuiltInIcon;
			BuiltInIconCell cell = new(item.Icon, item.FullName, item.ShortLabel, isSel);
			if (isSel) {
				currentSelectedBuiltInCell = cell;
			}
			matched.Add(cell);
		}

		BuiltInRows.Clear();
		for (int i = 0; i < matched.Count; i += GridColumns) {
			int count = Math.Min(GridColumns, matched.Count - i);
			BuiltInIconCell[] rowCells = new BuiltInIconCell[count];
			for (int c = 0; c < count; c++) {
				rowCells[c] = matched[i + c];
			}
			BuiltInRows.Add(new BuiltInIconRow(rowCells));
		}

		BuiltInMatchCountText = LocalizationManager.FormatText(AppStrings.IconPicker_TotalCountFormat, matched.Count.ToString("N0"));
	}

	private void ScheduleLoadExternalFrames(string path, bool preserveIndex) {
		CancellationTokenSource nextCts = new();
		CancellationTokenSource? prev = Interlocked.Exchange(ref externalLoadCts, nextCts);
		if (prev is not null) {
			try {
				prev.Cancel();
			} catch {
			}
		}

		ExternalFrameRows.Clear();
		currentSelectedExternalCell = null;
		hasExternalFrames = false;
		RaisePropertyChanged(nameof(ExternalEmptyVisibility));

		if (string.IsNullOrWhiteSpace(path)) {
			PreviewExternalImage = null;
			ExternalFrameStatusText = string.Empty;
			ExternalEmptyMessage = AppStrings.IconPicker_SelectExternalPrompt;
			return;
		}

		string expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
		if (!File.Exists(expanded)) {
			PreviewExternalImage = null;
			ExternalFrameStatusText = string.Empty;
			ExternalEmptyMessage = AppStrings.IconPicker_FileNotFound;
			return;
		}

		ExternalFrameStatusText = AppStrings.IconPicker_Reading;
		ExternalEmptyMessage = AppStrings.IconPicker_Extracting;
		int targetIndex = preserveIndex ? selectedExternalIndex : 0;
		CancellationToken token = nextCts.Token;

		_ = Task.Run(() => {
			if (token.IsCancellationRequested) {
				return;
			}
			IReadOnlyList<ExternalIconFramePreview> frames = FileIconService.EnumerateExternalFileIcons(expanded, maxCount: 400);
			if (token.IsCancellationRequested) {
				return;
			}
			System.Windows.Threading.Dispatcher? disp = Application.Current?.Dispatcher;
			if (disp is null) {
				return;
			}
			_ = disp.BeginInvoke(() => {
				if (token.IsCancellationRequested) {
					return;
				}
				ApplyExternalFramesOnUi(frames, targetIndex);
			});
		});
	}

	private void ApplyExternalFramesOnUi(IReadOnlyList<ExternalIconFramePreview> frames, int targetIndex) {
		ExternalFrameRows.Clear();
		currentSelectedExternalCell = null;

		if (frames.Count == 0) {
			hasExternalFrames = false;
			PreviewExternalImage = null;
			ExternalFrameStatusText = AppStrings.IconPicker_ZeroItems;
			ExternalEmptyMessage = AppStrings.IconPicker_ExtractFailed;
			RaisePropertyChanged(nameof(ExternalEmptyVisibility));
			return;
		}

		int clampedTarget = targetIndex;
		bool matchedTarget = false;
		for (int i = 0; i < frames.Count; i++) {
			if (frames[i].Index == clampedTarget) {
				matchedTarget = true;
				break;
			}
		}
		if (!matchedTarget) {
			clampedTarget = frames[0].Index;
		}

		List<ExternalIconFrameCell> cells = new(frames.Count);
		ImageSource? pickedImage = null;
		for (int i = 0; i < frames.Count; i++) {
			ExternalIconFramePreview frame = frames[i];
			bool isSel = frame.Index == clampedTarget;
			ExternalIconFrameCell cell = new(frame.Index, frame.Icon, isSel);
			if (isSel) {
				currentSelectedExternalCell = cell;
				pickedImage = frame.Icon;
			}
			cells.Add(cell);
		}

		for (int i = 0; i < cells.Count; i += GridColumns) {
			int count = Math.Min(GridColumns, cells.Count - i);
			ExternalIconFrameCell[] rowCells = new ExternalIconFrameCell[count];
			for (int c = 0; c < count; c++) {
				rowCells[c] = cells[i + c];
			}
			ExternalFrameRows.Add(new ExternalIconFrameRow(rowCells));
		}

		hasExternalFrames = true;
		SelectedExternalIndex = clampedTarget;
		PreviewExternalImage = pickedImage;
		ExternalFrameStatusText = LocalizationManager.FormatText(AppStrings.IconPicker_IconCountFormat, frames.Count.ToString("N0"));
		RaisePropertyChanged(nameof(ExternalEmptyVisibility));
	}

	private void RaisePreviewChanged() {
		RaisePropertyChanged(nameof(PreviewBuiltInVisibility));
		RaisePropertyChanged(nameof(PreviewExternalVisibility));
		RaisePropertyChanged(nameof(PreviewSummaryText));
	}

	protected override bool Validate(out string message) {
		if (!isBuiltInTabSelected) {
			string expanded = Environment.ExpandEnvironmentVariables(externalFilePath.Trim().Trim('"'));
			if (string.IsNullOrWhiteSpace(expanded) || !File.Exists(expanded)) {
				message = AppStrings.IconPicker_ErrInvalidFile;
				return false;
			}
		} else if (!string.IsNullOrWhiteSpace(iconColorHex) && !ColorHexHelper.TryParseHexColor(iconColorHex, out _)) {
			message = AppStrings.IconPicker_ErrInvalidColor;
			return false;
		}
		message = string.Empty;
		return true;
	}

	protected override bool OnConfirmed() {
		CancelExternalLoad();
		if (Parameter is not null) {
			Parameter.ResultSourceKind = isBuiltInTabSelected
				? CustomIconSourceKind.BuiltInVector
				: CustomIconSourceKind.ExternalFile;
			Parameter.ResultBuiltInIcon = selectedBuiltInIcon;
			Parameter.ResultColorHex = iconColorHex.Trim();
			Parameter.ResultExternalPath = externalFilePath.Trim().Trim('"');
			Parameter.ResultExternalIndex = Math.Max(0, selectedExternalIndex);
		}
		return true;
	}

	protected override void Cancel(DialogCommandResult result) {
		CancelExternalLoad();
		base.Cancel(result);
	}

	private void CancelExternalLoad() {
		CancellationTokenSource? prev = Interlocked.Exchange(ref externalLoadCts, null);
		if (prev is not null) {
			try {
				prev.Cancel();
			} catch {
			}
		}
	}

	private static CachedIconDescriptor[] BuildIconCatalog() {
		IconNameEnum[] values = Enum.GetValues<IconNameEnum>();
		List<CachedIconDescriptor> list = new(values.Length);
		for (int i = 0; i < values.Length; i++) {
			IconNameEnum icon = values[i];
			if (icon == IconNameEnum.Empty) {
				continue;
			}
			string full = icon.ToString();
			bool isFilled = full.EndsWith("_Filled", StringComparison.Ordinal);
			string shortLabel = full;
			if (shortLabel.EndsWith("_Regular", StringComparison.Ordinal)) {
				shortLabel = shortLabel[..^"_Regular".Length];
			} else if (shortLabel.EndsWith("_Filled", StringComparison.Ordinal)) {
				shortLabel = shortLabel[..^"_Filled".Length];
			}
			list.Add(new CachedIconDescriptor(icon, full, shortLabel, isFilled));
		}
		return [.. list];
	}
}
