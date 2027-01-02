using SimpleFileExplorer.Framework.Mvvm;
using Microsoft.Win32;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SimpleFileExplorer.Views.Dialogs;

public partial class ArchiveExtractConfirmDialog : UserControl {
	public ArchiveExtractConfirmDialog() {
		InitializeComponent();
		DataContext = new ArchiveExtractConfirmDialogViewModel();
	}
}

internal enum ArchiveExtractDialogStage : byte {
	Confirm = 0,
	Extracting = 1,
	Conflict = 2,
}

internal sealed record ArchiveConflictPolicyChoice(
	ArchiveExtractConflictPolicy Value,
	string Label
);

internal sealed record ArchiveExtractConfirmDialogParameter(
	ArchiveExtractPreviewInfo Preview,
	string HostDirectory,
	bool AllowSubfolderToggle = true,
	bool? InitialSubfolderOverride = null,
	IReadOnlyList<string>? SelectedInnerPaths = null,
	string? BaseInnerFolderToStrip = null
) {
	public bool Confirmed { get; set; }

	public bool ExtractIntoNamedSubfolder { get; set; } = true;

	public string FinalDestinationDirectory { get; set; } = string.Empty;

	public ArchiveExtractConflictPolicy SelectedConflictPolicy { get; set; } = ArchiveExtractConflictPolicy.Ask;

	public ArchiveExtractResult? ExtractResult { get; set; }
}

internal sealed class ArchiveExtractConfirmDialogViewModel : DialogViewModel<ArchiveExtractConfirmDialogParameter> {
	private static IReadOnlyList<ArchiveConflictPolicyChoice> BuiltInConflictPolicyChoices => [
		new ArchiveConflictPolicyChoice(ArchiveExtractConflictPolicy.Ask, AppStrings.Extract_Policy_Ask),
		new ArchiveConflictPolicyChoice(ArchiveExtractConflictPolicy.OverwriteAll, AppStrings.Extract_Policy_OverwriteAll),
		new ArchiveConflictPolicyChoice(ArchiveExtractConflictPolicy.SkipAll, AppStrings.Extract_Policy_SkipAll),
		new ArchiveConflictPolicyChoice(ArchiveExtractConflictPolicy.AutoRenameAll, AppStrings.Extract_Policy_AutoRenameAll),
	];

	private Window? hostWindow;
	private string activeBaseDirectory = string.Empty;
	private long? cachedFreeDiskBytes;
	private CancellationTokenSource? extractCts;
	private TaskCompletionSource<ArchiveExtractConflictDecision>? pendingConflictTcs;
	private bool isClosingFromFinishedExtract;
	private long extractStartTimestamp;
	private double smoothedBytesPerSecond;
	private long lastSpeedSampleBytes;
	private long lastSpeedSampleTimestamp;

	public ArchiveExtractDialogStage CurrentStage {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(CurrentStage))) {
				RaiseStageProperties();
			}
		}
	}

	public Visibility ConfirmStageVisibility => CurrentStage == ArchiveExtractDialogStage.Confirm ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ProgressStageVisibility => CurrentStage == ArchiveExtractDialogStage.Extracting ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ConflictStageVisibility => CurrentStage == ArchiveExtractDialogStage.Conflict ? Visibility.Visible : Visibility.Collapsed;

	public string StageBadgeText => CurrentStage switch {
		ArchiveExtractDialogStage.Extracting => ProgressPercentText,
		ArchiveExtractDialogStage.Conflict => AppStrings.Extract_Stage_Conflict,
		_ => AppStrings.Extract_Stage_Confirm,
	};

	public Brush StageBadgeBrush => CurrentStage switch {
		ArchiveExtractDialogStage.Extracting => GetThemeBrush("Brush.Accent.Text", Brushes.DodgerBlue),
		ArchiveExtractDialogStage.Conflict => GetThemeBrush("Brush.Warning", Brushes.Goldenrod),
		_ => GetThemeBrush("Brush.Text.Muted", Brushes.Gray),
	};

	public string ArchiveFileNameText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(ArchiveFileNameText)); } = string.Empty;

	public string ArchiveFullPathText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(ArchiveFullPathText)); } = string.Empty;

	public string FormatBadgeText { get; private set => SetProperty(ref field, value ?? "ARCHIVE", nameof(FormatBadgeText)); } = "ARCHIVE";

	public string ContentCountLineText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(ContentCountLineText)); } = string.Empty;

	public string SizeAndRatioLineText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(SizeAndRatioLineText)); } = string.Empty;

	public string DiskFreeLineText { get; private set => SetProperty(ref field, value ?? AppStrings.Extract_Unknown, nameof(DiskFreeLineText)); } = AppStrings.Extract_Unknown;

	public Brush DiskFreeLineBrush { get; private set => SetProperty(ref field, value, nameof(DiskFreeLineBrush)); } = Brushes.Gray;

	public Visibility SubfolderCheckBoxVisibility =>
		Parameter?.AllowSubfolderToggle == false ? Visibility.Collapsed : Visibility.Visible;

	public bool ExtractIntoNamedSubfolder {
		get => GetProperty(() => ExtractIntoNamedSubfolder);
		set {
			if (SetProperty(() => ExtractIntoNamedSubfolder, value)) {
				UpdateDestinationAndConflictState();
			}
		}
	}

	public string SubfolderCheckBoxLabel { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(SubfolderCheckBoxLabel)); } = string.Empty;

	public string TargetOutputPathText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(TargetOutputPathText)); } = string.Empty;

	public IReadOnlyList<ArchiveConflictPolicyChoice> ConflictPolicyChoices => BuiltInConflictPolicyChoices;

	public ArchiveExtractConflictPolicy SelectedConflictPolicy {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SelectedConflictPolicy))) {
				UpdateDestinationAndConflictState();
			}
		}
	}

	public string WarningText {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(WarningText))) {
				RaisePropertyChanged(nameof(WarningVisibility));
			}
		}
	} = string.Empty;

	public Visibility WarningVisibility =>
		string.IsNullOrEmpty(WarningText) ? Visibility.Collapsed : Visibility.Visible;

	// ==================== 进度态属性 ====================

	public string ExtractingDestinationHeadline { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(ExtractingDestinationHeadline)); } = string.Empty;

	public double ProgressPercent {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(ProgressPercent))) {
				RaisePropertyChanged(nameof(ProgressPercentText));
				RaisePropertyChanged(nameof(StageBadgeText));
				RaisePropertyChanged(nameof(ConflictPausedProgressText));
			}
		}
	}

	public string ProgressPercentText => $"{Math.Clamp(ProgressPercent, 0.0, 100.0):0.0}%";

	public string ProgressBytesAndSpeedText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(ProgressBytesAndSpeedText)); } = string.Empty;

	public string ProgressFileCountText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(ProgressFileCountText)); } = string.Empty;

	public string CurrentExtractingEntryText { get; private set => SetProperty(ref field, value ?? AppStrings.Extract_Preparing, nameof(CurrentExtractingEntryText)); } = AppStrings.Extract_Preparing;

	public string ProgressEtaText { get; private set => SetProperty(ref field, value ?? AppStrings.Extract_EstimatingTime, nameof(ProgressEtaText)); } = AppStrings.Extract_EstimatingTime;

	public bool IsCancelRequested {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(IsCancelRequested))) {
				RaisePropertyChanged(nameof(CanRequestCancelExtracting));
				RaisePropertyChanged(nameof(CancelExtractingButtonText));
				CancelExtractingCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public bool CanRequestCancelExtracting => CurrentStage == ArchiveExtractDialogStage.Extracting && !IsCancelRequested;

	public string CancelExtractingButtonText => IsCancelRequested ? AppStrings.Extract_Cancelling : AppStrings.Extract_CancelExtracting;

	// ==================== 原位冲突态属性 ====================

	public string ConflictPausedProgressText => LocalizationManager.FormatText(AppStrings.Extract_PausedProgressFormat, ProgressPercentText);

	public string ConflictRelativePathText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(ConflictRelativePathText)); } = string.Empty;

	public string ConflictDestinationFullPathText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(ConflictDestinationFullPathText)); } = string.Empty;

	public string ConflictExistingSizeText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(ConflictExistingSizeText)); } = string.Empty;

	public string ConflictExistingDateText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(ConflictExistingDateText)); } = string.Empty;

	public string ConflictIncomingSizeText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(ConflictIncomingSizeText)); } = string.Empty;

	public string ConflictIncomingDateText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(ConflictIncomingDateText)); } = string.Empty;

	public bool ApplyConflictToAll { get; set => SetProperty(ref field, value, nameof(ApplyConflictToAll)); }

	// ==================== 命令 ====================

	public IDelegateCommand BrowseTargetDirectoryCommand => field ??= new DelegateCommand(BrowseTargetDirectory);

	public IDelegateCommand StartExtractCommand => field ??= new DelegateCommand(StartExtractionFlow);

	public IDelegateCommand CancelBeforeStartCommand => field ??= new DelegateCommand(CancelBeforeStart);

	public IDelegateCommand CancelExtractingCommand => field ??= new DelegateCommand(RequestCancelExtraction, () => CanRequestCancelExtracting);

	public IDelegateCommand ResolveConflictOverwriteCommand => field ??= new DelegateCommand(() => CompleteConflictDecision(ArchiveExtractConflictResolution.Overwrite));

	public IDelegateCommand ResolveConflictSkipCommand => field ??= new DelegateCommand(() => CompleteConflictDecision(ArchiveExtractConflictResolution.Skip));

	public IDelegateCommand ResolveConflictRenameCommand => field ??= new DelegateCommand(() => CompleteConflictDecision(ArchiveExtractConflictResolution.AutoRename));

	public IDelegateCommand ResolveConflictCancelCommand => field ??= new DelegateCommand(() => CompleteConflictDecision(ArchiveExtractConflictResolution.Cancel));

	public ArchiveExtractConfirmDialogViewModel() {
		DialogTitle = AppStrings.Extract_DialogTitle;
		CurrentStage = ArchiveExtractDialogStage.Confirm;
		SelectedConflictPolicy = ArchiveExtractConflictPolicy.Ask;
		DiskFreeLineBrush = GetThemeBrush("Brush.Text.Primary", Brushes.Gray);
	}

	protected override IEnumerable<DialogCommand> GetDialogCommands() {
		yield break;
	}

	public override void OnWindowInitialized(Window window) {
		base.OnWindowInitialized(window);
		hostWindow = window;
		window.Closing += OnHostWindowClosing;
	}

	public override void OnWindowClosed() {
		hostWindow?.Closing -= OnHostWindowClosing;
		hostWindow = null;
		RequestCancelExtraction();
		base.OnWindowClosed();
	}

	private void OnHostWindowClosing(object? sender, CancelEventArgs e) {
		if (!isClosingFromFinishedExtract && CurrentStage != ArchiveExtractDialogStage.Confirm) {
			e.Cancel = true;
			RequestCancelExtraction();
		}
	}

	protected override void OnInitialized() {
		if (Parameter is null) {
			return;
		}

		ArchiveExtractPreviewInfo info = Parameter.Preview;
		ArchiveFileNameText = info.ArchiveFileName;
		ArchiveFullPathText = info.ArchiveLocalPath;
		FormatBadgeText = info.FormatLabel;
		activeBaseDirectory = Parameter.HostDirectory;

		ContentCountLineText = LocalizationManager.FormatText(AppStrings.Extract_ContentCountFormat, info.TotalFileCount.ToString("N0"), info.TotalDirectoryCount.ToString("N0"));
		string ratioPart = ArchiveFileSystemProvider.FormatCompressionRatioText(info.CompressedBytes, info.UncompressedBytes);
		SizeAndRatioLineText = string.IsNullOrEmpty(ratioPart)
			? $"{FileFormatHelper.FormatSize(info.CompressedBytes)} → {FileFormatHelper.FormatSize(info.UncompressedBytes)}"
			: $"{FileFormatHelper.FormatSize(info.CompressedBytes)} → {FileFormatHelper.FormatSize(info.UncompressedBytes)}（{ratioPart}）";

		string stem = ArchiveFileSystemProvider.StripArchiveExtension(info.ArchiveFileName);
		SubfolderCheckBoxLabel = LocalizationManager.FormatText(AppStrings.Extract_SubfolderCheckFormat, stem);

		bool defaultSubfolder = Parameter.InitialSubfolderOverride ?? (!info.HasSingleMatchingRootFolder && Parameter.AllowSubfolderToggle);
		Parameter.ExtractIntoNamedSubfolder = defaultSubfolder;
		SetProperty(() => ExtractIntoNamedSubfolder, defaultSubfolder);
		SelectedConflictPolicy = Parameter.SelectedConflictPolicy;
		RaisePropertyChanged(nameof(SubfolderCheckBoxVisibility));

		RefreshDiskSpaceAndTargetState();
	}

	private void BrowseTargetDirectory() {
		if (Parameter is null) {
			return;
		}
		OpenFolderDialog dlg = new() {
			Title = AppStrings.Extract_BrowseTitle,
			InitialDirectory = Directory.Exists(activeBaseDirectory) ? activeBaseDirectory : string.Empty,
		};
		bool? accepted = dlg.ShowDialog(hostWindow);
		ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
		if (accepted == true && !string.IsNullOrWhiteSpace(dlg.FolderName)) {
			activeBaseDirectory = dlg.FolderName;
			RefreshDiskSpaceAndTargetState();
		}
	}

	private void RefreshDiskSpaceAndTargetState() {
		cachedFreeDiskBytes = TryQueryAvailableFreeSpace(activeBaseDirectory);
		if (cachedFreeDiskBytes is long freeBytes) {
			DiskFreeLineText = FileFormatHelper.FormatSize(freeBytes);
			bool insufficient = Parameter is not null && Parameter.Preview.UncompressedBytes > freeBytes;
			DiskFreeLineBrush = insufficient
				? GetThemeBrush("Brush.Danger", Brushes.IndianRed)
				: GetThemeBrush("Brush.Success", Brushes.MediumSeaGreen);
		} else {
			DiskFreeLineText = AppStrings.Extract_Unknown;
			DiskFreeLineBrush = GetThemeBrush("Brush.Text.Muted", Brushes.Gray);
		}
		UpdateDestinationAndConflictState();
	}

	private string ComputeFinalDestinationDirectory() {
		if (Parameter is null) {
			return activeBaseDirectory;
		}
		if (Parameter.AllowSubfolderToggle && ExtractIntoNamedSubfolder) {
			string stem = ArchiveFileSystemProvider.StripArchiveExtension(Parameter.Preview.ArchiveFileName);
			return Path.Combine(activeBaseDirectory, stem);
		}
		return activeBaseDirectory;
	}

	private void UpdateDestinationAndConflictState() {
		if (Parameter is null) {
			return;
		}

		ArchiveExtractPreviewInfo info = Parameter.Preview;
		string stem = ArchiveFileSystemProvider.StripArchiveExtension(info.ArchiveFileName);
		string targetDir = ComputeFinalDestinationDirectory();

		TargetOutputPathText = targetDir.EndsWith('\\') ? targetDir : (targetDir + "\\");

		List<string> warnings = [];
		if (cachedFreeDiskBytes is long freeBytes && info.UncompressedBytes > freeBytes) {
			warnings.Add(LocalizationManager.FormatText(AppStrings.Extract_WarnLowSpaceFormat, FileFormatHelper.FormatSize(freeBytes), FileFormatHelper.FormatSize(info.UncompressedBytes)));
		}

		string conflictActionSuffix = SelectedConflictPolicy switch {
			ArchiveExtractConflictPolicy.OverwriteAll => AppStrings.Extract_SuffixOverwrite,
			ArchiveExtractConflictPolicy.SkipAll => AppStrings.Extract_SuffixSkip,
			ArchiveExtractConflictPolicy.AutoRenameAll => AppStrings.Extract_SuffixAutoRename,
			_ => AppStrings.Extract_SuffixAsk,
		};

		try {
			if (Parameter.AllowSubfolderToggle && ExtractIntoNamedSubfolder) {
				if (File.Exists(targetDir)) {
					warnings.Add(LocalizationManager.FormatText(AppStrings.Extract_WarnSameNameFileFormat, stem));
				} else if (Directory.Exists(targetDir)) {
					warnings.Add(LocalizationManager.FormatText(AppStrings.Extract_WarnSubfolderExistsFormat, stem, conflictActionSuffix));
				}
			} else if (info.AllTopLevelNames.Count > 0) {
				int conflictCount = 0;
				foreach (string topName in info.AllTopLevelNames) {
					string candidate = Path.Combine(targetDir, topName);
					if (Directory.Exists(candidate) || File.Exists(candidate)) {
						conflictCount++;
					}
				}
				if (conflictCount > 0) {
					warnings.Add(LocalizationManager.FormatText(AppStrings.Extract_WarnDestConflictsFormat, conflictCount.ToString("N0"), conflictActionSuffix));
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		if (info.HasEncryptedEntries) {
			warnings.Add(AppStrings.Extract_WarnEncrypted);
		}

		WarningText = warnings.Count > 0 ? string.Join("；", warnings) : string.Empty;
	}

	private void CancelBeforeStart() {
		Parameter?.Confirmed = false;
		CloseHostWindow(dialogResultFlag: false);
	}

	private void StartExtractionFlow() {
		if (Parameter is null || CurrentStage != ArchiveExtractDialogStage.Confirm) {
			return;
		}

		string finalDest = ComputeFinalDestinationDirectory();
		Parameter.Confirmed = true;
		Parameter.ExtractIntoNamedSubfolder = Parameter.AllowSubfolderToggle && ExtractIntoNamedSubfolder;
		Parameter.FinalDestinationDirectory = finalDest;
		Parameter.SelectedConflictPolicy = SelectedConflictPolicy;

		if (hostWindow is null) {
			// 无窗单元测试场景下仅确认参数，不启动后台磁盘 IO
			return;
		}

		_ = RunExtractionInPlaceAsync(finalDest);
	}

	private async Task RunExtractionInPlaceAsync(string finalDest) {
		if (Parameter is null) {
			return;
		}

		ArchiveExtractPreviewInfo preview = Parameter.Preview;
		string leafDestName = Path.GetFileName(finalDest.TrimEnd('\\', '/'));
		ExtractingDestinationHeadline = string.IsNullOrEmpty(leafDestName)
			? LocalizationManager.FormatText(AppStrings.Extract_ExtractingToFormat, finalDest)
			: LocalizationManager.FormatText(AppStrings.Extract_ExtractingToLeafFormat, leafDestName);

		ProgressPercent = 0.0;
		ProgressBytesAndSpeedText = $"0 B / {FileFormatHelper.FormatSize(preview.UncompressedBytes)}";
		ProgressFileCountText = LocalizationManager.FormatText(AppStrings.Extract_FileCountProgressFormat, 0, preview.TotalFileCount.ToString("N0"));
		CurrentExtractingEntryText = AppStrings.Extract_InitStream;
		ProgressEtaText = AppStrings.Extract_EstimatingTime;
		IsCancelRequested = false;

		extractStartTimestamp = Stopwatch.GetTimestamp();
		lastSpeedSampleTimestamp = extractStartTimestamp;
		lastSpeedSampleBytes = 0L;
		smoothedBytesPerSecond = 0.0;

		extractCts?.Dispose();
		CancellationTokenSource cts = new();
		extractCts = cts;

		CurrentStage = ArchiveExtractDialogStage.Extracting;
		DialogTitle = LocalizationManager.FormatText(AppStrings.Extract_ExtractingTitleFormat, preview.ArchiveFileName);

		Progress<ArchiveExtractProgress> progressReporter = new(UpdateProgressOnUi);
		ArchiveExtractOptions options = new(
			ConflictPolicy: SelectedConflictPolicy,
			ExpectedTotalFileCount: preview.TotalFileCount,
			ExpectedTotalBytes: preview.UncompressedBytes,
			Progress: progressReporter,
			ConflictResolver: ResolveConflictOnUiAsync
		);

		ArchiveExtractResult result;
		try {
			result = await ArchiveFileSystemProvider.Instance.ExtractItemsToDirectoryAsync(
				preview.ArchiveLocalPath,
				selectedInnerPaths: Parameter.SelectedInnerPaths,
				destinationDirectory: finalDest,
				baseInnerFolderToStrip: Parameter.BaseInnerFolderToStrip,
				cancellationToken: cts.Token,
				options: options
			);
		} catch (OperationCanceledException) {
			result = new ArchiveExtractResult(
				IsSuccess: false,
				ExtractedFileCount: 0,
				DestinationDirectory: finalDest,
				CreatedTopLevelPaths: [],
				ErrorMessage: AppStrings.Extract_Cancelled,
				IsCancelled: true
			);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			result = ArchiveExtractResult.Fail(LocalizationManager.FormatText(AppStrings.Extract_FailedFormat, ex.Message));
		}

		Parameter.ExtractResult = result;
		isClosingFromFinishedExtract = true;
		CloseHostWindow(dialogResultFlag: result.IsSuccess);
	}

	private void UpdateProgressOnUi(ArchiveExtractProgress p) {
		if (CurrentStage == ArchiveExtractDialogStage.Confirm) {
			return;
		}

		double pct;
		if (p.TotalBytes > 0) {
			pct = Math.Clamp(p.ExtractedBytes * 100.0 / p.TotalBytes, 0.0, 100.0);
		} else if (p.TotalFileCount > 0) {
			pct = Math.Clamp(p.CompletedFileCount * 100.0 / p.TotalFileCount, 0.0, 100.0);
		} else {
			pct = 0.0;
		}
		ProgressPercent = pct;

		long now = Stopwatch.GetTimestamp();
		double sampleSeconds = (now - lastSpeedSampleTimestamp) / (double)Stopwatch.Frequency;
		if (sampleSeconds >= 0.25) {
			long deltaBytes = Math.Max(0L, p.ExtractedBytes - lastSpeedSampleBytes);
			double instantBps = deltaBytes / sampleSeconds;
			smoothedBytesPerSecond = smoothedBytesPerSecond <= 0.0
				? instantBps
				: ((smoothedBytesPerSecond * 0.65) + (instantBps * 0.35));
			lastSpeedSampleTimestamp = now;
			lastSpeedSampleBytes = p.ExtractedBytes;
		} else if (smoothedBytesPerSecond <= 0.0) {
			double totalSec = (now - extractStartTimestamp) / (double)Stopwatch.Frequency;
			if (totalSec >= 0.08 && p.ExtractedBytes > 0) {
				smoothedBytesPerSecond = p.ExtractedBytes / totalSec;
			}
		}

		string speedSuffix = smoothedBytesPerSecond >= 1024.0
			? $"，{FileFormatHelper.FormatSize((long)smoothedBytesPerSecond)}/s"
			: string.Empty;
		ProgressBytesAndSpeedText = $"{FileFormatHelper.FormatSize(p.ExtractedBytes)} / {FileFormatHelper.FormatSize(p.TotalBytes)}{speedSuffix}";
		ProgressFileCountText = LocalizationManager.FormatText(AppStrings.Extract_FileCountProgressFormat, p.CompletedFileCount.ToString("N0"), p.TotalFileCount.ToString("N0"));
		if (!string.IsNullOrEmpty(p.CurrentEntryRelativePath)) {
			CurrentExtractingEntryText = p.CurrentEntryRelativePath;
		}

		if (IsCancelRequested) {
			ProgressEtaText = AppStrings.Extract_AbortingAndCleaning;
		} else if (smoothedBytesPerSecond >= 1024.0 && p.TotalBytes > p.ExtractedBytes) {
			double remainSec = (p.TotalBytes - p.ExtractedBytes) / smoothedBytesPerSecond;
			ProgressEtaText = FormatEtaText(remainSec);
		} else if (pct >= 99.5) {
			ProgressEtaText = AppStrings.Extract_AlmostDone;
		} else {
			ProgressEtaText = AppStrings.Extract_InProgress;
		}
	}

	private async Task<ArchiveExtractConflictDecision> ResolveConflictOnUiAsync(
		ArchiveExtractConflictPrompt prompt,
		CancellationToken cancellationToken
	) {
		TaskCompletionSource<ArchiveExtractConflictDecision> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
		using CancellationTokenRegistration reg = cancellationToken.Register(() => {
			_ = tcs.TrySetResult(new ArchiveExtractConflictDecision(ArchiveExtractConflictResolution.Cancel, ApplyToAll: false));
		});

		_ = Application.Current?.Dispatcher.BeginInvoke(() => {
			if (cancellationToken.IsCancellationRequested) {
				_ = tcs.TrySetResult(new ArchiveExtractConflictDecision(ArchiveExtractConflictResolution.Cancel, ApplyToAll: false));
				return;
			}

			pendingConflictTcs = tcs;
			ConflictRelativePathText = prompt.RelativeInnerPath;
			ConflictDestinationFullPathText = prompt.DestinationPath;
			ConflictExistingSizeText = FormatConflictFileSize(prompt.ExistingSizeBytes);
			ConflictExistingDateText = prompt.ExistingModifiedLocal > DateTime.MinValue
				? prompt.ExistingModifiedLocal.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture)
				: AppStrings.Extract_UnknownTime;
			ConflictIncomingSizeText = FormatConflictFileSize(prompt.IncomingSizeBytes);
			ConflictIncomingDateText = prompt.IncomingModifiedLocal is DateTime incDt
				? incDt.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture)
				: AppStrings.Extract_UnknownTime;
			ApplyConflictToAll = false;
			CurrentStage = ArchiveExtractDialogStage.Conflict;
		});

		return await tcs.Task.ConfigureAwait(false);
	}

	private void CompleteConflictDecision(ArchiveExtractConflictResolution resolution) {
		bool applyAll = ApplyConflictToAll;
		TaskCompletionSource<ArchiveExtractConflictDecision>? tcs = Interlocked.Exchange(ref pendingConflictTcs, null);
		if (resolution == ArchiveExtractConflictResolution.Cancel) {
			IsCancelRequested = true;
			try {
				extractCts?.Cancel();
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		} else {
			CurrentStage = ArchiveExtractDialogStage.Extracting;
		}
		_ = tcs?.TrySetResult(new ArchiveExtractConflictDecision(resolution, applyAll));
	}

	private void RequestCancelExtraction() {
		if (CurrentStage == ArchiveExtractDialogStage.Confirm) {
			return;
		}
		IsCancelRequested = true;
		ProgressEtaText = AppStrings.Extract_AbortingAndCleaning;
		try {
			extractCts?.Cancel();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		TaskCompletionSource<ArchiveExtractConflictDecision>? tcs = Interlocked.Exchange(ref pendingConflictTcs, null);
		_ = tcs?.TrySetResult(new ArchiveExtractConflictDecision(ArchiveExtractConflictResolution.Cancel, ApplyToAll: false));
	}

	private void CloseHostWindow(bool dialogResultFlag) {
		if (hostWindow is null) {
			return;
		}
		try {
			hostWindow.DialogResult = dialogResultFlag;
		} catch (InvalidOperationException) {
			hostWindow.Close();
		}
	}

	private void RaiseStageProperties() {
		RaisePropertyChanged(nameof(ConfirmStageVisibility));
		RaisePropertyChanged(nameof(ProgressStageVisibility));
		RaisePropertyChanged(nameof(ConflictStageVisibility));
		RaisePropertyChanged(nameof(StageBadgeText));
		RaisePropertyChanged(nameof(StageBadgeBrush));
		RaisePropertyChanged(nameof(CanRequestCancelExtracting));
		CancelExtractingCommand.RaiseCanExecuteChanged();
	}

	private static string FormatConflictFileSize(long bytes) {
		long safe = Math.Max(0L, bytes);
		return safe < 1024L
			? $"{safe:N0} B"
			: $"{FileFormatHelper.FormatSize(safe)} ({safe:N0} B)";
	}

	private static string FormatEtaText(double seconds) {
		if (!double.IsFinite(seconds) || seconds < 1.0) {
			return AppStrings.Extract_EtaUnder1s;
		}
		if (seconds < 60.0) {
			return LocalizationManager.FormatText(AppStrings.Extract_EtaSecondsFormat, (int)Math.Ceiling(seconds));
		}
		int mins = (int)(seconds / 60.0);
		int remSec = (int)Math.Ceiling(seconds % 60.0);
		return LocalizationManager.FormatText(AppStrings.Extract_EtaMinutesSecondsFormat, mins, remSec);
	}

	private static Brush GetThemeBrush(string key, Brush fallback) => Application.Current?.TryFindResource(key) as Brush ?? fallback;

	private static long? TryQueryAvailableFreeSpace(string directoryPath) {
		if (string.IsNullOrWhiteSpace(directoryPath)) {
			return null;
		}
		try {
			string? root = Path.GetPathRoot(directoryPath);
			if (string.IsNullOrWhiteSpace(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) {
				return null;
			}
			DriveInfo di = new(root);
			if (di.IsReady) {
				return di.AvailableFreeSpace;
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		return null;
	}
}
