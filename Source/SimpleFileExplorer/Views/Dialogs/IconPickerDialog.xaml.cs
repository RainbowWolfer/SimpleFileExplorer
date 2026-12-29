using DevExpress.Mvvm;
using Microsoft.Win32;
using RW.Icons;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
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

	public BuiltInIconRow(IReadOnlyList<BuiltInIconCell> cells) {
		Cells = cells;
	}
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

	public ExternalIconFrameRow(IReadOnlyList<ExternalIconFrameCell> cells) {
		Cells = cells;
	}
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
	private string builtInSearchQuery = string.Empty;
	private IconNameEnum selectedBuiltInIcon = IconNameEnum.Folder_Regular;
	private string iconColorHex = string.Empty;
	private string externalFilePath = string.Empty;
	private int selectedExternalIndex;
	private ImageSource? previewExternalImage;
	private string builtInMatchCountText = string.Empty;
	private string externalFrameStatusText = string.Empty;
	private string externalEmptyMessage = "请选择 .ico / .png / .exe / .dll 图标文件";
	private bool hasExternalFrames;

	public ObservableCollection<BuiltInIconRow> BuiltInRows { get; } = [];

	public ObservableCollection<ExternalIconFrameRow> ExternalFrameRows { get; } = [];

	public IReadOnlyList<IconColorSwatchOption> ColorSwatches { get; } = [
		new("天青", "#38BDF8", Color.FromRgb(56, 189, 248)),
		new("琥珀", "#F59E0B", Color.FromRgb(245, 158, 11)),
		new("翠绿", "#34D399", Color.FromRgb(52, 211, 153)),
		new("薰衣草", "#A78BFA", Color.FromRgb(167, 139, 250)),
		new("玫粉", "#F472B6", Color.FromRgb(244, 114, 182)),
		new("珊瑚红", "#FB7185", Color.FromRgb(251, 113, 133)),
		new("暖橙", "#FB923C", Color.FromRgb(251, 146, 60)),
		new("钴蓝", "#60A5FA", Color.FromRgb(96, 165, 250)),
		new("岩灰", "#94A3B8", Color.FromRgb(148, 163, 184)),
		new("柠黄", "#EAB308", Color.FromRgb(234, 179, 8)),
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
		get => builtInSearchQuery;
		set {
			string next = value ?? string.Empty;
			if (SetProperty(ref builtInSearchQuery, next, nameof(BuiltInSearchQuery))) {
				RaisePropertyChanged(nameof(BuiltInSearchPlaceholderVisibility));
				RebuildBuiltInGrid();
			}
		}
	}

	public Visibility BuiltInSearchPlaceholderVisibility =>
		string.IsNullOrEmpty(builtInSearchQuery) ? Visibility.Visible : Visibility.Collapsed;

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
		get => previewExternalImage;
		private set {
			if (SetProperty(ref previewExternalImage, value, nameof(PreviewExternalImage))) {
				RaisePreviewChanged();
			}
		}
	}

	public Visibility PreviewBuiltInVisibility => (isBuiltInTabSelected || previewExternalImage is null)
		? Visibility.Visible
		: Visibility.Collapsed;

	public Visibility PreviewExternalVisibility => (!isBuiltInTabSelected && previewExternalImage is not null)
		? Visibility.Visible
		: Visibility.Collapsed;

	public string PreviewSummaryText {
		get {
			if (isBuiltInTabSelected) {
				string name = selectedBuiltInIcon.ToString();
				return string.IsNullOrWhiteSpace(iconColorHex) ? name : $"{name} · {iconColorHex}";
			}
			if (string.IsNullOrWhiteSpace(externalFilePath)) {
				return "未选择外部图标";
			}
			string fileName = Path.GetFileName(externalFilePath);
			return $"{fileName} #{selectedExternalIndex}";
		}
	}

	public string BuiltInMatchCountText {
		get => builtInMatchCountText;
		private set => SetProperty(ref builtInMatchCountText, value, nameof(BuiltInMatchCountText));
	}

	public string ExternalFrameStatusText {
		get => externalFrameStatusText;
		private set => SetProperty(ref externalFrameStatusText, value, nameof(ExternalFrameStatusText));
	}

	public string ExternalEmptyMessage {
		get => externalEmptyMessage;
		private set => SetProperty(ref externalEmptyMessage, value, nameof(ExternalEmptyMessage));
	}

	public Visibility ExternalEmptyVisibility => hasExternalFrames ? Visibility.Collapsed : Visibility.Visible;

	public IDelegateCommand ClearColorCommand => field ??= new DelegateCommand(() => {
		IconColorHex = string.Empty;
	});

	public IDelegateCommand BrowseExternalFileCommand => field ??= new DelegateCommand(() => {
		OpenFileDialog dlg = new() {
			Title = "选择图标或图像文件",
			Filter = "图标与图像 (*.ico;*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.exe;*.dll)|*.ico;*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.exe;*.dll|所有文件 (*.*)|*.*",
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
		DialogTitle = "选择图标";
		ConfirmDialogCommand.Content = "确定";
		CancelDialogCommand.Content = "取消";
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
		string query = builtInSearchQuery.Trim();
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

		BuiltInMatchCountText = $"共 {matched.Count:N0} 项";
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
			ExternalEmptyMessage = "请选择 .ico / .png / .exe / .dll 图标文件";
			return;
		}

		string expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
		if (!File.Exists(expanded)) {
			PreviewExternalImage = null;
			ExternalFrameStatusText = string.Empty;
			ExternalEmptyMessage = "文件不存在";
			return;
		}

		ExternalFrameStatusText = "正在读取...";
		ExternalEmptyMessage = "正在提取图标...";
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
			ExternalFrameStatusText = "0 项";
			ExternalEmptyMessage = "未能从该文件提取到可用图标";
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
		ExternalFrameStatusText = $"共 {frames.Count:N0} 个图标";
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
				message = "请选择有效的外部图标或图像文件。";
				return false;
			}
		} else if (!string.IsNullOrWhiteSpace(iconColorHex) && !ColorHexHelper.TryParseHexColor(iconColorHex, out _)) {
			message = "颜色格式无效，请输入如 #38BDF8 的十六进制色值或留空。";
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
