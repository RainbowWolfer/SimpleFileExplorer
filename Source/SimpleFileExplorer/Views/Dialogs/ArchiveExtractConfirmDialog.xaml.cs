using DevExpress.Mvvm;
using Microsoft.Win32;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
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
	private static readonly IReadOnlyList<ArchiveConflictPolicyChoice> BuiltInConflictPolicyChoices = [
		new ArchiveConflictPolicyChoice(ArchiveExtractConflictPolicy.Ask, "遇到重名时询问"),
		new ArchiveConflictPolicyChoice(ArchiveExtractConflictPolicy.OverwriteAll, "全部覆盖"),
		new ArchiveConflictPolicyChoice(ArchiveExtractConflictPolicy.SkipAll, "全部跳过"),
		new ArchiveConflictPolicyChoice(ArchiveExtractConflictPolicy.AutoRenameAll, "全部自动重命名"),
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
		get => GetProperty(() => CurrentStage);
		private set {
			if (SetProperty(() => CurrentStage, value)) {
				RaiseStageProperties();
			}
		}
	}

	public Visibility ConfirmStageVisibility => CurrentStage == ArchiveExtractDialogStage.Confirm ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ProgressStageVisibility => CurrentStage == ArchiveExtractDialogStage.Extracting ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ConflictStageVisibility => CurrentStage == ArchiveExtractDialogStage.Conflict ? Visibility.Visible : Visibility.Collapsed;

	public string StageBadgeText => CurrentStage switch {
		ArchiveExtractDialogStage.Extracting => ProgressPercentText,
		ArchiveExtractDialogStage.Conflict => "等待抉择",
		_ => "确认解压",
	};

	public Brush StageBadgeBrush => CurrentStage switch {
		ArchiveExtractDialogStage.Extracting => GetThemeBrush("Brush.Accent.Text", Brushes.DodgerBlue),
		ArchiveExtractDialogStage.Conflict => GetThemeBrush("Brush.Warning", Brushes.Goldenrod),
		_ => GetThemeBrush("Brush.Text.Muted", Brushes.Gray),
	};

	public string ArchiveFileNameText {
		get => GetProperty(() => ArchiveFileNameText) ?? string.Empty;
		private set => SetProperty(() => ArchiveFileNameText, value);
	}

	public string ArchiveFullPathText {
		get => GetProperty(() => ArchiveFullPathText) ?? string.Empty;
		private set => SetProperty(() => ArchiveFullPathText, value);
	}

	public string FormatBadgeText {
		get => GetProperty(() => FormatBadgeText) ?? "ARCHIVE";
		private set => SetProperty(() => FormatBadgeText, value);
	}

	public string ContentCountLineText {
		get => GetProperty(() => ContentCountLineText) ?? string.Empty;
		private set => SetProperty(() => ContentCountLineText, value);
	}

	public string SizeAndRatioLineText {
		get => GetProperty(() => SizeAndRatioLineText) ?? string.Empty;
		private set => SetProperty(() => SizeAndRatioLineText, value);
	}

	public string DiskFreeLineText {
		get => GetProperty(() => DiskFreeLineText) ?? "未知";
		private set => SetProperty(() => DiskFreeLineText, value);
	}

	public Brush DiskFreeLineBrush {
		get => GetProperty(() => DiskFreeLineBrush) ?? Brushes.Gray;
		private set => SetProperty(() => DiskFreeLineBrush, value);
	}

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

	public string SubfolderCheckBoxLabel {
		get => GetProperty(() => SubfolderCheckBoxLabel) ?? string.Empty;
		private set => SetProperty(() => SubfolderCheckBoxLabel, value);
	}

	public string TargetOutputPathText {
		get => GetProperty(() => TargetOutputPathText) ?? string.Empty;
		private set => SetProperty(() => TargetOutputPathText, value);
	}

	public IReadOnlyList<ArchiveConflictPolicyChoice> ConflictPolicyChoices => BuiltInConflictPolicyChoices;

	public ArchiveExtractConflictPolicy SelectedConflictPolicy {
		get => GetProperty(() => SelectedConflictPolicy);
		set {
			if (SetProperty(() => SelectedConflictPolicy, value)) {
				UpdateDestinationAndConflictState();
			}
		}
	}

	public string WarningText {
		get => GetProperty(() => WarningText) ?? string.Empty;
		private set {
			if (SetProperty(() => WarningText, value)) {
				RaisePropertyChanged(nameof(WarningVisibility));
			}
		}
	}

	public Visibility WarningVisibility =>
		string.IsNullOrEmpty(WarningText) ? Visibility.Collapsed : Visibility.Visible;

	// ==================== 进度态属性 ====================

	public string ExtractingDestinationHeadline {
		get => GetProperty(() => ExtractingDestinationHeadline) ?? string.Empty;
		private set => SetProperty(() => ExtractingDestinationHeadline, value);
	}

	public double ProgressPercent {
		get => GetProperty(() => ProgressPercent);
		private set {
			if (SetProperty(() => ProgressPercent, value)) {
				RaisePropertyChanged(nameof(ProgressPercentText));
				RaisePropertyChanged(nameof(StageBadgeText));
				RaisePropertyChanged(nameof(ConflictPausedProgressText));
			}
		}
	}

	public string ProgressPercentText => $"{Math.Clamp(ProgressPercent, 0.0, 100.0):0.0}%";

	public string ProgressBytesAndSpeedText {
		get => GetProperty(() => ProgressBytesAndSpeedText) ?? string.Empty;
		private set => SetProperty(() => ProgressBytesAndSpeedText, value);
	}

	public string ProgressFileCountText {
		get => GetProperty(() => ProgressFileCountText) ?? string.Empty;
		private set => SetProperty(() => ProgressFileCountText, value);
	}

	public string CurrentExtractingEntryText {
		get => GetProperty(() => CurrentExtractingEntryText) ?? "正在准备解压...";
		private set => SetProperty(() => CurrentExtractingEntryText, value);
	}

	public string ProgressEtaText {
		get => GetProperty(() => ProgressEtaText) ?? "正在计算剩余时间...";
		private set => SetProperty(() => ProgressEtaText, value);
	}

	public bool IsCancelRequested {
		get => GetProperty(() => IsCancelRequested);
		private set {
			if (SetProperty(() => IsCancelRequested, value)) {
				RaisePropertyChanged(nameof(CanRequestCancelExtracting));
				RaisePropertyChanged(nameof(CancelExtractingButtonText));
				CancelExtractingCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public bool CanRequestCancelExtracting => CurrentStage == ArchiveExtractDialogStage.Extracting && !IsCancelRequested;

	public string CancelExtractingButtonText => IsCancelRequested ? "正在取消..." : "取消解压";

	// ==================== 原位冲突态属性 ====================

	public string ConflictPausedProgressText => $"已暂停 · {ProgressPercentText}";

	public string ConflictRelativePathText {
		get => GetProperty(() => ConflictRelativePathText) ?? string.Empty;
		private set => SetProperty(() => ConflictRelativePathText, value);
	}

	public string ConflictDestinationFullPathText {
		get => GetProperty(() => ConflictDestinationFullPathText) ?? string.Empty;
		private set => SetProperty(() => ConflictDestinationFullPathText, value);
	}

	public string ConflictExistingSizeText {
		get => GetProperty(() => ConflictExistingSizeText) ?? string.Empty;
		private set => SetProperty(() => ConflictExistingSizeText, value);
	}

	public string ConflictExistingDateText {
		get => GetProperty(() => ConflictExistingDateText) ?? string.Empty;
		private set => SetProperty(() => ConflictExistingDateText, value);
	}

	public string ConflictIncomingSizeText {
		get => GetProperty(() => ConflictIncomingSizeText) ?? string.Empty;
		private set => SetProperty(() => ConflictIncomingSizeText, value);
	}

	public string ConflictIncomingDateText {
		get => GetProperty(() => ConflictIncomingDateText) ?? string.Empty;
		private set => SetProperty(() => ConflictIncomingDateText, value);
	}

	public bool ApplyConflictToAll {
		get => GetProperty(() => ApplyConflictToAll);
		set => SetProperty(() => ApplyConflictToAll, value);
	}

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
		DialogTitle = "解压归档";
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
		if (hostWindow is not null) {
			hostWindow.Closing -= OnHostWindowClosing;
			hostWindow = null;
		}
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

		ContentCountLineText = $"{info.TotalFileCount:N0} 个文件 · {info.TotalDirectoryCount:N0} 个文件夹";
		string ratioPart = ArchiveFileSystemProvider.FormatCompressionRatioText(info.CompressedBytes, info.UncompressedBytes);
		SizeAndRatioLineText = string.IsNullOrEmpty(ratioPart)
			? $"{FileFormatHelper.FormatSize(info.CompressedBytes)} → {FileFormatHelper.FormatSize(info.UncompressedBytes)}"
			: $"{FileFormatHelper.FormatSize(info.CompressedBytes)} → {FileFormatHelper.FormatSize(info.UncompressedBytes)}（{ratioPart}）";

		string stem = ArchiveFileSystemProvider.StripArchiveExtension(info.ArchiveFileName);
		SubfolderCheckBoxLabel = $"解压到同名子文件夹 “{stem}\\”";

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
			Title = "选择解压目标文件夹",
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
			DiskFreeLineText = "未知";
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
			warnings.Add($"目标磁盘剩余空间 ({FileFormatHelper.FormatSize(freeBytes)}) 小于解压所需大小 ({FileFormatHelper.FormatSize(info.UncompressedBytes)})");
		}

		string conflictActionSuffix = SelectedConflictPolicy switch {
			ArchiveExtractConflictPolicy.OverwriteAll => "重名文件将被覆盖",
			ArchiveExtractConflictPolicy.SkipAll => "重名文件将被跳过",
			ArchiveExtractConflictPolicy.AutoRenameAll => "重名文件将自动重命名",
			_ => "遇到重名文件时将逐个询问",
		};

		try {
			if (Parameter.AllowSubfolderToggle && ExtractIntoNamedSubfolder) {
				if (File.Exists(targetDir)) {
					warnings.Add($"同级目录已存在同名文件 “{stem}”，无法创建同名文件夹");
				} else if (Directory.Exists(targetDir)) {
					warnings.Add($"同名文件夹 “{stem}\\” 已存在，{conflictActionSuffix}");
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
					warnings.Add($"目标目录已存在 {conflictCount:N0} 个同名项，{conflictActionSuffix}");
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		if (info.HasEncryptedEntries) {
			warnings.Add("归档包含密码加密条目，加密文件无法直接解压");
		}

		WarningText = warnings.Count > 0 ? string.Join("；", warnings) : string.Empty;
	}

	private void CancelBeforeStart() {
		if (Parameter is not null) {
			Parameter.Confirmed = false;
		}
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
			? $"正在解压至 {finalDest}"
			: $"正在解压至 {leafDestName}\\";

		ProgressPercent = 0.0;
		ProgressBytesAndSpeedText = $"0 B / {FileFormatHelper.FormatSize(preview.UncompressedBytes)}";
		ProgressFileCountText = $"0 / {preview.TotalFileCount:N0} 个文件";
		CurrentExtractingEntryText = "正在初始化解压流...";
		ProgressEtaText = "正在计算剩余时间...";
		IsCancelRequested = false;

		extractStartTimestamp = Stopwatch.GetTimestamp();
		lastSpeedSampleTimestamp = extractStartTimestamp;
		lastSpeedSampleBytes = 0L;
		smoothedBytesPerSecond = 0.0;

		extractCts?.Dispose();
		CancellationTokenSource cts = new();
		extractCts = cts;

		CurrentStage = ArchiveExtractDialogStage.Extracting;
		DialogTitle = $"正在解压 - {preview.ArchiveFileName}";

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
				ErrorMessage: "已取消解压操作",
				IsCancelled: true
			);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			result = ArchiveExtractResult.Fail($"解压失败：{ex.Message}");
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
			pct = Math.Clamp((p.ExtractedBytes * 100.0) / p.TotalBytes, 0.0, 100.0);
		} else if (p.TotalFileCount > 0) {
			pct = Math.Clamp((p.CompletedFileCount * 100.0) / p.TotalFileCount, 0.0, 100.0);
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
			? $" · {FileFormatHelper.FormatSize((long)smoothedBytesPerSecond)}/s"
			: string.Empty;
		ProgressBytesAndSpeedText = $"{FileFormatHelper.FormatSize(p.ExtractedBytes)} / {FileFormatHelper.FormatSize(p.TotalBytes)}{speedSuffix}";
		ProgressFileCountText = $"{p.CompletedFileCount:N0} / {p.TotalFileCount:N0} 个文件";
		if (!string.IsNullOrEmpty(p.CurrentEntryRelativePath)) {
			CurrentExtractingEntryText = p.CurrentEntryRelativePath;
		}

		if (IsCancelRequested) {
			ProgressEtaText = "正在安全中止并清理未完成文件...";
		} else if (smoothedBytesPerSecond >= 1024.0 && p.TotalBytes > p.ExtractedBytes) {
			double remainSec = (p.TotalBytes - p.ExtractedBytes) / smoothedBytesPerSecond;
			ProgressEtaText = FormatEtaText(remainSec);
		} else if (pct >= 99.5) {
			ProgressEtaText = "即将完成...";
		} else {
			ProgressEtaText = "正在解压...";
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
				: "未知时间";
			ConflictIncomingSizeText = FormatConflictFileSize(prompt.IncomingSizeBytes);
			ConflictIncomingDateText = prompt.IncomingModifiedLocal is DateTime incDt
				? incDt.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture)
				: "未知时间";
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
		ProgressEtaText = "正在安全中止并清理未完成文件...";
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
			return "预计剩余不到 1 秒";
		}
		if (seconds < 60.0) {
			return $"预计剩余约 {(int)Math.Ceiling(seconds)} 秒";
		}
		int mins = (int)(seconds / 60.0);
		int remSec = (int)Math.Ceiling(seconds % 60.0);
		return $"预计剩余约 {mins} 分 {remSec} 秒";
	}

	private static Brush GetThemeBrush(string key, Brush fallback) {
		return Application.Current?.TryFindResource(key) as Brush ?? fallback;
	}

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
