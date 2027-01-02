using SimpleFileExplorer.Framework.Mvvm;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Strings;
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
	private static IReadOnlyList<ZipCompressionLevelChoice> LevelChoices => [
		new ZipCompressionLevelChoice(CompressionLevel.Optimal, AppStrings.Zip_LevelOptimal),
		new ZipCompressionLevelChoice(CompressionLevel.Fastest, AppStrings.Zip_LevelFastest),
		new ZipCompressionLevelChoice(CompressionLevel.SmallestSize, AppStrings.Zip_LevelSmallest),
		new ZipCompressionLevelChoice(CompressionLevel.NoCompression, AppStrings.Zip_LevelStore),
	];

	private Window? hostWindow;
	private CancellationTokenSource? compressCts;
	private bool isClosingFromFinished;
	private readonly DialogCommand startDialogCommand;
	private readonly DialogCommand cancelDialogCommand;

	public IReadOnlyList<ZipCompressionLevelChoice> CompressionLevelChoices => LevelChoices;

	public bool IsCompressing {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(IsCompressing))) {
				RaisePropertyChanged(nameof(ConfirmStageVisibility));
				RaisePropertyChanged(nameof(ProgressStageVisibility));
				RaisePropertyChanged(nameof(StageBadgeText));
				RaisePropertyChanged(nameof(CanStartCompress));
				startDialogCommand.IsEnabled = CanStartCompress;
				cancelDialogCommand.Content = value ? AppStrings.Zip_CancelCompression : AppStrings.Common_Cancel;
			}
		}
	}

	public Visibility ConfirmStageVisibility => IsCompressing ? Visibility.Collapsed : Visibility.Visible;

	public Visibility ProgressStageVisibility => IsCompressing ? Visibility.Visible : Visibility.Collapsed;

	public string HeaderSummaryText { get; private set => SetProperty(ref field, value ?? AppStrings.Zip_DialogTitle, nameof(HeaderSummaryText)); } = AppStrings.Zip_DialogTitle;

	public string StageBadgeText => IsCompressing ? $"{ProgressPercent:F0}%" : "ZIP";

	public string DestinationDirectory { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(DestinationDirectory)); } = string.Empty;

	public string OutputFileName {
		get;
		set {
			if (SetProperty(ref field, value, nameof(OutputFileName))) {
				ValidateFileName();
			}
		}
	} = string.Empty;

	public CompressionLevel SelectedCompressionLevel { get; set => SetProperty(ref field, value, nameof(SelectedCompressionLevel)); }

	public string ValidationErrorText {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(ValidationErrorText))) {
				RaisePropertyChanged(nameof(ValidationErrorVisibility));
				RaisePropertyChanged(nameof(CanStartCompress));
				startDialogCommand.IsEnabled = CanStartCompress;
			}
		}
	} = string.Empty;

	public Visibility ValidationErrorVisibility => string.IsNullOrEmpty(ValidationErrorText)
		? Visibility.Collapsed
		: Visibility.Visible;

	public bool CanStartCompress => !IsCompressing && string.IsNullOrEmpty(ValidationErrorText) && !string.IsNullOrWhiteSpace(OutputFileName);

	public double ProgressPercent {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(ProgressPercent))) {
				RaisePropertyChanged(nameof(StageBadgeText));
			}
		}
	}

	public string ProgressCountText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(ProgressCountText)); } = string.Empty;

	public string ProgressBytesText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(ProgressBytesText)); } = string.Empty;

	public string CurrentEntryText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(CurrentEntryText)); } = string.Empty;

	public ZipCompressDialogViewModel() {
		DialogTitle = AppStrings.Zip_DialogTitle;
		SelectedCompressionLevel = CompressionLevel.Optimal;

		startDialogCommand = new DialogCommand(
			MessageBoxResult.OK,
			AppStrings.Zip_StartButton,
			new DelegateCommand<DialogCommandResult>(OnStartClicked, _ => CanStartCompress)
		) {
			IsPrimary = true,
		};

		cancelDialogCommand = new DialogCommand(
			MessageBoxResult.Cancel,
			AppStrings.Common_Cancel,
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
			? LocalizationManager.FormatText(AppStrings.Zip_HeaderSingleFormat, Path.GetFileName(Parameter.SourcePaths[0].TrimEnd('\\', '/')))
			: LocalizationManager.FormatText(AppStrings.Zip_HeaderMultiFormat, Parameter.SourcePaths.Count.ToString("N0"));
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
		CurrentEntryText = AppStrings.Zip_CancellingCleanup;
		try {
			compressCts?.Cancel();
		} catch {
		}
	}

	private void ValidateFileName() {
		string trimmed = (OutputFileName ?? string.Empty).Trim();
		if (string.IsNullOrEmpty(trimmed)) {
			ValidationErrorText = AppStrings.Zip_ErrEmptyName;
			return;
		}
		if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) {
			ValidationErrorText = AppStrings.Zip_ErrInvalidChars;
			return;
		}
		string normalizedName = trimmed.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
			? trimmed
			: trimmed + ".zip";
		if (!string.IsNullOrEmpty(DestinationDirectory)
			&& File.Exists(Path.Combine(DestinationDirectory, normalizedName))) {
			ValidationErrorText = LocalizationManager.FormatText(AppStrings.Zip_ErrAlreadyExistsFormat, normalizedName);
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
		ProgressCountText = AppStrings.Zip_ScanningFiles;
		ProgressBytesText = string.Empty;
		CurrentEntryText = finalName;

		CancellationTokenSource cts = new();
		compressCts = cts;

		Progress<ZipCompressionProgress> progress = new(p => {
			ProgressPercent = p.Fraction * 100.0;
			ProgressCountText = p.TotalEntries > 0
				? LocalizationManager.FormatText(AppStrings.Zip_ProgressCountFormat, p.ProcessedEntries.ToString("N0"), p.TotalEntries.ToString("N0"))
				: AppStrings.Zip_Preparing;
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
			ValidationErrorText = compResult.ErrorMessage ?? AppStrings.Zip_FailedFallback;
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
