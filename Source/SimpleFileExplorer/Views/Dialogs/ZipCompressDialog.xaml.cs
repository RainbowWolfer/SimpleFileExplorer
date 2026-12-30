using DevExpress.Mvvm;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.ViewModels;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SimpleFileExplorer.Views.Dialogs;

public partial class ZipCompressDialog : UserControl {
	public ZipCompressDialog() {
		InitializeComponent();
		DataContext = new ZipCompressDialogViewModel();
		Loaded += OnLoaded;
	}

	private void OnLoaded(object sender, RoutedEventArgs e) {
		_ = Dispatcher.BeginInvoke(() => {
			if (ZipNameTextBox.IsVisible) {
				_ = ZipNameTextBox.Focus();
				string text = ZipNameTextBox.Text ?? string.Empty;
				int dotIdx = text.LastIndexOf('.');
				if (dotIdx > 0) {
					ZipNameTextBox.Select(0, dotIdx);
				} else {
					ZipNameTextBox.SelectAll();
				}
			}
		});
	}

	private void ZipNameTextBox_PreviewKeyDown(object sender, KeyEventArgs e) {
		if (e.Key == Key.Enter && DataContext is ZipCompressDialogViewModel vm && vm.CanStartCompress) {
			vm.TriggerStartFromKeyboard();
			e.Handled = true;
		}
	}
}

internal sealed record ZipCompressionLevelChoice(CompressionLevel Value, string Label);

internal sealed record ZipCompressDialogParameter(
	IReadOnlyList<string> SourcePaths,
	string DestinationDirectory,
	string SuggestedFileName
) {
	public ZipCompressionResult? Result { get; set; }
}

internal sealed class ZipCompressDialogViewModel : DialogViewModel<ZipCompressDialogParameter> {
	private static readonly IReadOnlyList<ZipCompressionLevelChoice> LevelChoices = [
		new ZipCompressionLevelChoice(CompressionLevel.Optimal, "标准压缩"),
		new ZipCompressionLevelChoice(CompressionLevel.Fastest, "快速压缩"),
		new ZipCompressionLevelChoice(CompressionLevel.SmallestSize, "极限压缩"),
		new ZipCompressionLevelChoice(CompressionLevel.NoCompression, "仅存储（不压缩）"),
	];

	private Window? hostWindow;
	private CancellationTokenSource? compressCts;
	private bool isClosingFromFinished;
	private readonly DialogCommand startDialogCommand;
	private readonly DialogCommand cancelDialogCommand;

	public IReadOnlyList<ZipCompressionLevelChoice> CompressionLevelChoices => LevelChoices;

	public bool IsCompressing {
		get => GetProperty(() => IsCompressing);
		private set {
			if (SetProperty(() => IsCompressing, value)) {
				RaisePropertyChanged(nameof(ConfirmStageVisibility));
				RaisePropertyChanged(nameof(ProgressStageVisibility));
				RaisePropertyChanged(nameof(StageBadgeText));
				RaisePropertyChanged(nameof(CanStartCompress));
				startDialogCommand.IsEnabled = CanStartCompress;
				cancelDialogCommand.Content = value ? "取消压缩" : "取消";
			}
		}
	}

	public Visibility ConfirmStageVisibility => IsCompressing ? Visibility.Collapsed : Visibility.Visible;

	public Visibility ProgressStageVisibility => IsCompressing ? Visibility.Visible : Visibility.Collapsed;

	public string HeaderSummaryText {
		get => GetProperty(() => HeaderSummaryText) ?? "压缩为 ZIP";
		private set => SetProperty(() => HeaderSummaryText, value);
	}

	public string StageBadgeText => IsCompressing ? $"{ProgressPercent:F0}%" : "ZIP";

	public string DestinationDirectory {
		get => GetProperty(() => DestinationDirectory) ?? string.Empty;
		private set => SetProperty(() => DestinationDirectory, value);
	}

	public string OutputFileName {
		get => GetProperty(() => OutputFileName) ?? string.Empty;
		set {
			if (SetProperty(() => OutputFileName, value)) {
				ValidateFileName();
			}
		}
	}

	public CompressionLevel SelectedCompressionLevel {
		get => GetProperty(() => SelectedCompressionLevel);
		set => SetProperty(() => SelectedCompressionLevel, value);
	}

	public string ValidationErrorText {
		get => GetProperty(() => ValidationErrorText) ?? string.Empty;
		private set {
			if (SetProperty(() => ValidationErrorText, value)) {
				RaisePropertyChanged(nameof(ValidationErrorVisibility));
				RaisePropertyChanged(nameof(CanStartCompress));
				startDialogCommand.IsEnabled = CanStartCompress;
			}
		}
	}

	public Visibility ValidationErrorVisibility => string.IsNullOrEmpty(ValidationErrorText)
		? Visibility.Collapsed
		: Visibility.Visible;

	public bool CanStartCompress => !IsCompressing && string.IsNullOrEmpty(ValidationErrorText) && !string.IsNullOrWhiteSpace(OutputFileName);

	public double ProgressPercent {
		get => GetProperty(() => ProgressPercent);
		private set {
			if (SetProperty(() => ProgressPercent, value)) {
				RaisePropertyChanged(nameof(StageBadgeText));
			}
		}
	}

	public string ProgressCountText {
		get => GetProperty(() => ProgressCountText) ?? string.Empty;
		private set => SetProperty(() => ProgressCountText, value);
	}

	public string ProgressBytesText {
		get => GetProperty(() => ProgressBytesText) ?? string.Empty;
		private set => SetProperty(() => ProgressBytesText, value);
	}

	public string CurrentEntryText {
		get => GetProperty(() => CurrentEntryText) ?? string.Empty;
		private set => SetProperty(() => CurrentEntryText, value);
	}

	public ZipCompressDialogViewModel() {
		DialogTitle = "压缩为 ZIP";
		SelectedCompressionLevel = CompressionLevel.Optimal;

		startDialogCommand = new DialogCommand(
			MessageBoxResult.OK,
			"开始压缩",
			new DelegateCommand<DialogCommandResult>(OnStartClicked, _ => CanStartCompress)
		) {
			IsPrimary = true,
		};

		cancelDialogCommand = new DialogCommand(
			MessageBoxResult.Cancel,
			"取消",
			new DelegateCommand<DialogCommandResult>(OnCancelClicked)
		);
	}

	protected override IEnumerable<DialogCommand> GetDialogCommands() => [startDialogCommand, cancelDialogCommand];

	public override void OnWindowInitialized(Window window) {
		base.OnWindowInitialized(window);
		hostWindow = window;
		window.Closing += OnHostWindowClosing;
	}

	protected override void OnInitialized() {
		base.OnInitialized();
		if (Parameter is null) {
			return;
		}

		DestinationDirectory = Parameter.DestinationDirectory;
		OutputFileName = Parameter.SuggestedFileName;
		HeaderSummaryText = Parameter.SourcePaths.Count == 1
			? $"压缩「{Path.GetFileName(Parameter.SourcePaths[0].TrimEnd('\\', '/'))}」"
			: $"压缩所选 {Parameter.SourcePaths.Count:N0} 项";
		ValidateFileName();
	}

	public void TriggerStartFromKeyboard() {
		if (!CanStartCompress) {
			return;
		}
		_ = RunCompressionAsync();
	}

	private void OnStartClicked(DialogCommandResult result) {
		result.CloseWindow = false;
		result.DialogResultFlag = null;
		if (!CanStartCompress) {
			return;
		}
		_ = RunCompressionAsync();
	}

	private void OnCancelClicked(DialogCommandResult result) {
		if (IsCompressing) {
			result.CloseWindow = false;
			result.DialogResultFlag = null;
			CancelActiveCompression();
			return;
		}
		result.CloseWindow = true;
		result.DialogResultFlag = false;
	}

	private void OnHostWindowClosing(object? sender, CancelEventArgs e) {
		if (IsCompressing && !isClosingFromFinished) {
			CancelActiveCompression();
			e.Cancel = true;
		}
	}

	private void CancelActiveCompression() {
		CurrentEntryText = "正在取消并清理临时文件...";
		try {
			compressCts?.Cancel();
		} catch {
		}
	}

	private void ValidateFileName() {
		string trimmed = (OutputFileName ?? string.Empty).Trim();
		if (string.IsNullOrEmpty(trimmed)) {
			ValidationErrorText = "请输入压缩包文件名。";
			return;
		}
		if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) {
			ValidationErrorText = "文件名包含非法字符。";
			return;
		}
		string normalizedName = trimmed.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
			? trimmed
			: trimmed + ".zip";
		if (!string.IsNullOrEmpty(DestinationDirectory)
			&& File.Exists(Path.Combine(DestinationDirectory, normalizedName))) {
			ValidationErrorText = $"目标目录已存在同名文件「{normalizedName}」，请修改文件名。";
			return;
		}
		ValidationErrorText = string.Empty;
	}

	private async Task RunCompressionAsync() {
		if (Parameter is null || IsCompressing) {
			return;
		}

		string trimmed = (OutputFileName ?? string.Empty).Trim();
		string finalName = trimmed.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
			? trimmed
			: trimmed + ".zip";
		string destZipPath = Path.Combine(Parameter.DestinationDirectory, finalName);

		IsCompressing = true;
		ProgressPercent = 0.0;
		ProgressCountText = "正在扫描待压缩文件...";
		ProgressBytesText = string.Empty;
		CurrentEntryText = finalName;

		CancellationTokenSource cts = new();
		compressCts = cts;

		Progress<ZipCompressionProgress> progress = new(p => {
			ProgressPercent = p.Fraction * 100.0;
			ProgressCountText = p.TotalEntries > 0
				? $"已处理 {p.ProcessedEntries:N0} / {p.TotalEntries:N0} 项"
				: "正在准备...";
			ProgressBytesText = p.TotalBytes > 0
				? $"{FileFormatHelper.FormatSize(p.ProcessedBytes)} / {FileFormatHelper.FormatSize(p.TotalBytes)}"
				: string.Empty;
			if (!string.IsNullOrEmpty(p.CurrentEntryName)) {
				CurrentEntryText = p.CurrentEntryName;
			}
		});

		ZipCompressionResult compResult = await ZipCompressionService.CompressToZipAsync(
			Parameter.SourcePaths,
			destZipPath,
			SelectedCompressionLevel,
			progress,
			cts.Token
		);

		cts.Dispose();
		compressCts = null;
		Parameter.Result = compResult;

		if (!compResult.IsSuccess && !compResult.IsCancelled) {
			IsCompressing = false;
			ValidationErrorText = compResult.ErrorMessage ?? "压缩失败。";
			return;
		}

		isClosingFromFinished = true;
		IsCompressing = false;
		if (hostWindow is not null) {
			hostWindow.DialogResult = compResult.IsSuccess;
			hostWindow.Close();
		}
	}
}
