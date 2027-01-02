using SimpleFileExplorer.Framework.Mvvm;
using RW.Common.WPF.Helpers;
using RW.Icons;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SimpleFileExplorer.Views.Dialogs;

public enum StorageAnalysisInitialTab : byte {
	SpaceBreakdown = 0,
	DuplicateFinder = 1,
}

public partial class StorageAnalysisDialog : UserControl {
	public StorageAnalysisDialog() {
		InitializeComponent();
		DataContext = new StorageAnalysisDialogViewModel();
	}

	private void SpaceListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e) {
		DependencyObject? src = e.OriginalSource as DependencyObject;
		if (ViewHelper.FindVisualParent<Button>(src) is not null) {
			return;
		}
		if (ViewHelper.FindVisualParent<ListBoxItem>(src) is { DataContext: SpaceBreakdownRowViewModel row }
			&& DataContext is StorageAnalysisDialogViewModel vm) {
			if (row.IsDirectory) {
				vm.DrillIntoFolderRowCommand.Execute(row);
			} else {
				vm.RevealRowInExplorerCommand.Execute(row.FullPath);
			}
			e.Handled = true;
		}
	}
}

internal sealed record StorageAnalysisDialogParameter(
	string InitialDirectory,
	StorageAnalysisInitialTab InitialTab = StorageAnalysisInitialTab.SpaceBreakdown,
	Action<string>? RevealPathInMainWindowCallback = null
) {
	public bool AnyFilesDeleted { get; set; }
}

internal sealed record MinSizeChoiceOption(long Value, string Label);

internal sealed class SpaceBreakdownRowViewModel {
	private const double MaxBarTrackPx = 114.0;

	public SpaceBreakdownItem Model { get; }

	public bool IsDirectory => Model.IsDirectory;

	public string FullPath => Model.FullPath;

	public string DisplayLabel => Model.RelativeParentPath is @".\" or ""
		? Model.Name
		: $@"{Model.RelativeParentPath}\{Model.Name}";

	public IconNameEnum Icon => Model.IsDirectory ? IconNameEnum.Folder_Regular : IconNameEnum.Document_Regular;

	public SolidColorBrush IconBrush { get; }

	public SolidColorBrush BarFillBrush { get; }

	public double BarFillWidth => Model.SizeBytes <= 0
		? 0.0
		: Math.Clamp(Model.RatioOfScope * MaxBarTrackPx, 2.0, MaxBarTrackPx);

	public string PercentText => Model.PercentText;

	public string FileCountText => Model.IsDirectory ? $"{Model.FileCount:N0}" : "1";

	public string SizeText => FileFormatHelper.FormatSize(Model.SizeBytes);

	public Visibility DrillDownVisibility => Model.IsDirectory ? Visibility.Visible : Visibility.Collapsed;

	public SpaceBreakdownRowViewModel(SpaceBreakdownItem model, bool isDarkTheme) {
		Model = model;
		Color folderColor = isDarkTheme ? Color.FromRgb(245, 176, 65) : Color.FromRgb(217, 138, 0);
		Color fileColor = isDarkTheme ? Color.FromRgb(59, 130, 246) : Color.FromRgb(37, 99, 235);
		Color chosen = model.IsDirectory ? folderColor : fileColor;
		IconBrush = FileNameColorFilterService.Instance.GetFrozenBrush(chosen);
		BarFillBrush = IconBrush;
	}
}

internal sealed class DuplicateFlatRowViewModel : BindableBase {
	private readonly Action? onCheckedChanged;

	public bool IsGroupHeader { get; init; }

	public int GroupNumber { get; init; }

	public string GroupTitleText { get; init; } = string.Empty;

	public string HashSummaryText { get; init; } = string.Empty;

	public string FullPath { get; init; } = string.Empty;

	public string DisplayPath { get; init; } = string.Empty;

	public long FileSizeBytes { get; init; }

	public string ModifiedText { get; init; } = string.Empty;

	public Visibility GroupHeaderVisibility => IsGroupHeader ? Visibility.Visible : Visibility.Collapsed;

	public Visibility FileCopyVisibility => IsGroupHeader ? Visibility.Collapsed : Visibility.Visible;

	public bool IsMarkedForRecycle {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsMarkedForRecycle))) {
				RaisePropertyChanged(nameof(ActionBadgeText));
				onCheckedChanged?.Invoke();
			}
		}
	}

	public string ActionBadgeText => IsMarkedForRecycle ? AppStrings.Storage_BadgeToClean : AppStrings.Storage_BadgeKeep;

	public DuplicateFlatRowViewModel(Action? onCheckedChanged = null) => this.onCheckedChanged = onCheckedChanged;
}

internal sealed class StorageAnalysisDialogViewModel : DialogViewModel<StorageAnalysisDialogParameter> {
	private static IReadOnlyList<MinSizeChoiceOption> BuiltInMinSizeOptions => [
		new MinSizeChoiceOption(1L, AppStrings.Settings_Keys_FilterAll),
		new MinSizeChoiceOption(10L * 1024L, ">= 10 KB"),
		new MinSizeChoiceOption(100L * 1024L, ">= 100 KB"),
		new MinSizeChoiceOption(1024L * 1024L, ">= 1 MB"),
		new MinSizeChoiceOption(10L * 1024L * 1024L, ">= 10 MB"),
	];

	private readonly Stack<string> drillBackStack = new();
	private readonly DialogCommand closeDialogCommand;
	private CancellationTokenSource? spaceScanCts;
	private CancellationTokenSource? dupScanCts;
	private DirectorySpaceAnalysisReport? latestSpaceReport;
	private DuplicateScanReport? latestDuplicateReport;
	private Window? hostWindow;

	public override DialogWindowParameter DialogWindowParameter { get; } = new(
		WindowStartupLocation: WindowStartupLocation.CenterOwner,
		ResizeMode: ResizeMode.CanResize,
		SizeToContent: SizeToContent.Manual
	);

	public IReadOnlyList<MinSizeChoiceOption> MinSizeOptions => BuiltInMinSizeOptions;

	public ObservableCollection<SpaceBreakdownRowViewModel> ActiveSpaceRows { get; } = [];

	public ObservableCollection<DuplicateFlatRowViewModel> DuplicateRows { get; } = [];

	public string TargetDirectory {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(TargetDirectory))) {
				DrillUpDirectoryCommand.RaiseCanExecuteChanged();
			}
		}
	} = string.Empty;

	public StorageAnalysisInitialTab ActiveTab {
		get;
		set {
			if (SetProperty(ref field, value, nameof(ActiveTab))) {
				RaisePropertyChanged(nameof(IsSpaceMode));
				RaisePropertyChanged(nameof(IsDuplicateMode));
				RaisePropertyChanged(nameof(SpaceModeVisibility));
				RaisePropertyChanged(nameof(DuplicateModeVisibility));

				if (value == StorageAnalysisInitialTab.SpaceBreakdown && latestSpaceReport is null && !IsSpaceScanning) {
					_ = RunSpaceAnalysisAsync(TargetDirectory);
				}
			}
		}
	}

	public bool IsSpaceMode => ActiveTab == StorageAnalysisInitialTab.SpaceBreakdown;

	public bool IsDuplicateMode => ActiveTab == StorageAnalysisInitialTab.DuplicateFinder;

	public Visibility SpaceModeVisibility => IsSpaceMode ? Visibility.Visible : Visibility.Collapsed;

	public Visibility DuplicateModeVisibility => IsDuplicateMode ? Visibility.Visible : Visibility.Collapsed;

	public bool ShowTopFilesOnly {
		get;
		set {
			if (SetProperty(ref field, value, nameof(ShowTopFilesOnly))) {
				RebuildSpaceRowsFromReport();
			}
		}
	}

	public bool IsSpaceScanning {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(IsSpaceScanning))) {
				RaisePropertyChanged(nameof(ScanActionIcon));
				RaisePropertyChanged(nameof(ScanActionText));
			}
		}
	}

	public bool IsDuplicateScanning {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(IsDuplicateScanning))) {
				RaisePropertyChanged(nameof(ScanActionIcon));
				RaisePropertyChanged(nameof(DuplicateScanButtonText));
				RaiseDuplicateActionStates();
			}
		}
	}

	public IconNameEnum ScanActionIcon => (IsSpaceMode ? IsSpaceScanning : IsDuplicateScanning)
		? IconNameEnum.Dismiss_Regular
		: IconNameEnum.ArrowClockwise_Regular;

	public string ScanActionText => IsSpaceScanning ? AppStrings.Storage_Stop : AppStrings.Storage_Rescan;

	public string DuplicateScanButtonText => IsDuplicateScanning ? AppStrings.Storage_StopScan : AppStrings.Storage_ScanDuplicates;

	public string SpaceSummaryText { get; private set => SetProperty(ref field, value ?? AppStrings.Storage_Ready, nameof(SpaceSummaryText)); } = AppStrings.Storage_Ready;

	public string DuplicateSummaryText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(DuplicateSummaryText)); } = string.Empty;

	public string DuplicateEmptyHintText { get; private set => SetProperty(ref field, value ?? AppStrings.Storage_DupIdleHint, nameof(DuplicateEmptyHintText)); } = AppStrings.Storage_DupIdleHint;

	public Visibility DuplicateEmptyHintVisibility =>
		DuplicateRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

	public bool ApplyCustomHideRules { get; set => SetProperty(ref field, value, nameof(ApplyCustomHideRules)); }

	public long SelectedMinSizeBytes { get; set => SetProperty(ref field, value, nameof(SelectedMinSizeBytes)); }

	public int CheckedDuplicateCount {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(CheckedDuplicateCount))) {
				RaisePropertyChanged(nameof(RecycleDuplicatesButtonLabel));
				RecycleCheckedDuplicatesCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public long CheckedReclaimableBytes {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(CheckedReclaimableBytes))) {
				RaisePropertyChanged(nameof(RecycleDuplicatesButtonLabel));
			}
		}
	}

	public string RecycleDuplicatesButtonLabel => CheckedDuplicateCount > 0
		? LocalizationManager.FormatText(AppStrings.Storage_RecycleCheckedFormat, CheckedDuplicateCount.ToString("N0"), FileFormatHelper.FormatSize(CheckedReclaimableBytes))
		: AppStrings.Storage_RecycleChecked;

	public IDelegateCommand SwitchToSpaceTabCommand => field ??= new DelegateCommand(() => {
		ActiveTab = StorageAnalysisInitialTab.SpaceBreakdown;
	});

	public IDelegateCommand SwitchToDuplicateTabCommand => field ??= new DelegateCommand(() => {
		ActiveTab = StorageAnalysisInitialTab.DuplicateFinder;
	});

	public IDelegateCommand ShowDirectChildrenBreakdownCommand => field ??= new DelegateCommand(() => {
		ShowTopFilesOnly = false;
	});

	public IDelegateCommand ShowTopLargestFilesCommand => field ??= new DelegateCommand(() => {
		ShowTopFilesOnly = true;
	});

	public IDelegateCommand DrillIntoFolderRowCommand => field ??= new DelegateCommand<SpaceBreakdownRowViewModel>(row => {
		if (row is null || !row.IsDirectory || string.IsNullOrEmpty(row.FullPath)) {
			return;
		}
		if (!string.IsNullOrEmpty(TargetDirectory)) {
			drillBackStack.Push(TargetDirectory);
		}
		TargetDirectory = row.FullPath;
		ShowTopFilesOnly = false;
		_ = RunSpaceAnalysisAsync(row.FullPath);
	});

	public IDelegateCommand DrillUpDirectoryCommand => field ??= new DelegateCommand(
		() => {
			string? nextDir = null;
			if (drillBackStack.Count > 0) {
				nextDir = drillBackStack.Pop();
			} else if (!string.IsNullOrEmpty(TargetDirectory)) {
				nextDir = Path.GetDirectoryName(TargetDirectory);
			}
			if (!string.IsNullOrEmpty(nextDir) && Directory.Exists(nextDir)) {
				TargetDirectory = ExplorerLocation.NormalizeLocalPath(nextDir);
				if (IsSpaceMode) {
					_ = RunSpaceAnalysisAsync(TargetDirectory);
				}
			}
		},
		() => drillBackStack.Count > 0 || (!string.IsNullOrEmpty(TargetDirectory) && !string.IsNullOrEmpty(Path.GetDirectoryName(TargetDirectory)))
	);

	public IDelegateCommand BrowseTargetDirectoryCommand => field ??= new DelegateCommand(() => {
		Microsoft.Win32.OpenFolderDialog dlg = new() {
			Title = AppStrings.Storage_BrowseTitle,
			InitialDirectory = Directory.Exists(TargetDirectory) ? TargetDirectory : string.Empty,
		};
		bool? accepted = dlg.ShowDialog();
		SimpleFileExplorer.Framework.FileOperations.ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
		if (accepted == true && !string.IsNullOrWhiteSpace(dlg.FolderName)) {
			drillBackStack.Clear();
			TargetDirectory = ExplorerLocation.NormalizeLocalPath(dlg.FolderName);
			latestSpaceReport = null;
			latestDuplicateReport = null;
			DuplicateRows.Clear();
			CheckedDuplicateCount = 0;
			CheckedReclaimableBytes = 0;
			DuplicateSummaryText = string.Empty;
			DuplicateEmptyHintText = AppStrings.Storage_DupIdleHint;
			RaisePropertyChanged(nameof(DuplicateEmptyHintVisibility));
			if (IsSpaceMode) {
				_ = RunSpaceAnalysisAsync(TargetDirectory);
			} else {
				_ = RunDuplicateScanAsync(TargetDirectory);
			}
		}
	});

	public IDelegateCommand RefreshSpaceAnalysisCommand => field ??= new DelegateCommand(() => {
		if (IsSpaceScanning) {
			spaceScanCts?.Cancel();
			return;
		}
		_ = RunSpaceAnalysisAsync(TargetDirectory);
	});

	public IDelegateCommand StartOrStopDuplicateScanCommand => field ??= new DelegateCommand(() => {
		if (IsDuplicateScanning) {
			dupScanCts?.Cancel();
			return;
		}
		_ = RunDuplicateScanAsync(TargetDirectory);
	});

	public IDelegateCommand SelectKeepOldestCommand => field ??= new DelegateCommand(
		() => ApplySmartDuplicateStrategy(DuplicateRetentionStrategy.KeepOldestModified),
		() => !IsDuplicateScanning && latestDuplicateReport is { Groups.Count: > 0 }
	);

	public IDelegateCommand SelectKeepNewestCommand => field ??= new DelegateCommand(
		() => ApplySmartDuplicateStrategy(DuplicateRetentionStrategy.KeepNewestModified),
		() => !IsDuplicateScanning && latestDuplicateReport is { Groups.Count: > 0 }
	);

	public IDelegateCommand SelectKeepShortestPathCommand => field ??= new DelegateCommand(
		() => ApplySmartDuplicateStrategy(DuplicateRetentionStrategy.KeepShortestPath),
		() => !IsDuplicateScanning && latestDuplicateReport is { Groups.Count: > 0 }
	);

	public IDelegateCommand ClearDuplicateChecksCommand => field ??= new DelegateCommand(
		() => {
			foreach (DuplicateFlatRowViewModel row in DuplicateRows) {
				if (!row.IsGroupHeader && row.IsMarkedForRecycle) {
					row.IsMarkedForRecycle = false;
				}
			}
			RecountCheckedDuplicates();
		},
		() => !IsDuplicateScanning && DuplicateRows.Count > 0
	);

	public IDelegateCommand RecycleCheckedDuplicatesCommand => field ??= new DelegateCommand(
		() => _ = RecycleCheckedDuplicatesCoreAsync(),
		() => !IsDuplicateScanning && CheckedDuplicateCount > 0
	);

	public IDelegateCommand RevealRowInExplorerCommand => field ??= new DelegateCommand<string>(path => {
		if (!string.IsNullOrWhiteSpace(path)) {
			Parameter?.RevealPathInMainWindowCallback?.Invoke(path);
		}
	});

	public StorageAnalysisDialogViewModel() {
		DialogTitle = AppStrings.Storage_DialogTitle;
		ApplyCustomHideRules = true;
		SelectedMinSizeBytes = 1L;

		IDelegateCommand closeCmd = new DelegateCommand<DialogCommandResult>(r => {
			r.CloseWindow = true;
			r.DialogResultFlag = true;
		});
		closeDialogCommand = new DialogCommand(MessageBoxResult.OK, AppStrings.Common_Close, closeCmd) {
			IsPrimary = true,
		};
	}

	protected override IEnumerable<DialogCommand> GetDialogCommands() {
		yield return closeDialogCommand;
	}

	public override void OnWindowInitialized(Window window) {
		base.OnWindowInitialized(window);
		hostWindow = window;
		window.MinWidth = 760.0;
		window.MinHeight = 480.0;
		window.Width = 920.0;
		window.Height = 620.0;
	}

	public override void OnWindowClosed() {
		spaceScanCts?.Cancel();
		spaceScanCts?.Dispose();
		spaceScanCts = null;
		dupScanCts?.Cancel();
		dupScanCts?.Dispose();
		dupScanCts = null;
		base.OnWindowClosed();
	}

	protected override void OnInitialized() {
		if (Parameter is null) {
			return;
		}

		TargetDirectory = ExplorerLocation.NormalizeLocalPath(Parameter.InitialDirectory);
		ActiveTab = Parameter.InitialTab;
		if (Parameter.InitialTab == StorageAnalysisInitialTab.SpaceBreakdown) {
			_ = RunSpaceAnalysisAsync(TargetDirectory);
		} else {
			_ = RunDuplicateScanAsync(TargetDirectory);
		}
	}

	public async Task RunSpaceAnalysisAsync(string directory) {
		if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) {
			SpaceSummaryText = AppStrings.Storage_TargetInaccessible;
			return;
		}

		spaceScanCts?.Cancel();
		spaceScanCts?.Dispose();
		CancellationTokenSource cts = new();
		spaceScanCts = cts;
		IsSpaceScanning = true;
		SpaceSummaryText = AppStrings.Storage_ScanningSpace;

		try {
			AppSettingsModel settings = AppSettingsService.Instance.Model;
			DirectorySpaceAnalysisReport report = await StorageAnalysisService.Instance.AnalyzeDirectorySpaceAsync(
				directory,
				includeHidden: settings.ShowHiddenItems,
				includeProtectedSystem: settings.ShowProtectedSystemFiles,
				onProgress: msg => {
					System.Windows.Threading.Dispatcher? disp = Application.Current?.Dispatcher;
					if (disp is not null && !disp.CheckAccess()) {
						_ = disp.BeginInvoke(() => {
							if (IsSpaceScanning) {
								SpaceSummaryText = msg;
							}
						});
					} else if (IsSpaceScanning) {
						SpaceSummaryText = msg;
					}
				},
				cancellationToken: cts.Token
			);

			if (cts.Token.IsCancellationRequested) {
				return;
			}

			latestSpaceReport = report;
			RebuildSpaceRowsFromReport();
			string engineTag = report.UsedMftFastPath ? AppStrings.Storage_EngineMft : AppStrings.Storage_EngineLive;
			SpaceSummaryText = LocalizationManager.FormatText(AppStrings.Storage_SpaceSummaryFormat, FileFormatHelper.FormatSize(report.TotalBytes), report.TotalFileCount.ToString("N0"), report.TotalDirectoryCount.ToString("N0"), engineTag, report.ElapsedMilliseconds.ToString("F0"));
		} catch (OperationCanceledException) {
			SpaceSummaryText = AppStrings.Storage_SpaceAborted;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			SpaceSummaryText = LocalizationManager.FormatText(AppStrings.Storage_SpaceFailedFormat, ex.Message);
		} finally {
			if (ReferenceEquals(spaceScanCts, cts)) {
				IsSpaceScanning = false;
			}
		}
	}

	public async Task RunDuplicateScanAsync(string directory) {
		if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) {
			DuplicateSummaryText = AppStrings.Storage_TargetInaccessible;
			return;
		}

		dupScanCts?.Cancel();
		dupScanCts?.Dispose();
		CancellationTokenSource cts = new();
		dupScanCts = cts;
		IsDuplicateScanning = true;
		DuplicateRows.Clear();
		CheckedDuplicateCount = 0;
		CheckedReclaimableBytes = 0;
		RaisePropertyChanged(nameof(DuplicateEmptyHintVisibility));
		DuplicateEmptyHintText = AppStrings.Storage_ScanningDuplicates;

		try {
			AppSettingsModel settings = AppSettingsService.Instance.Model;
			DuplicateScanOptions opts = new(
				MinFileSizeBytes: SelectedMinSizeBytes,
				ApplyCustomHideRules: ApplyCustomHideRules,
				IncludeHidden: settings.ShowHiddenItems,
				IncludeProtectedSystem: settings.ShowProtectedSystemFiles
			);

			DuplicateScanReport report = await StorageAnalysisService.Instance.ScanDuplicateFilesAsync(
				directory,
				opts,
				onProgress: msg => {
					System.Windows.Threading.Dispatcher? disp = Application.Current?.Dispatcher;
					if (disp is not null && !disp.CheckAccess()) {
						_ = disp.BeginInvoke(() => {
							if (IsDuplicateScanning) {
								DuplicateSummaryText = msg;
							}
						});
					} else if (IsDuplicateScanning) {
						DuplicateSummaryText = msg;
					}
				},
				cancellationToken: cts.Token
			);

			if (cts.Token.IsCancellationRequested) {
				return;
			}

			latestDuplicateReport = report;
			RebuildDuplicateFlatRows(report);

			if (report.Groups.Count == 0) {
				DuplicateEmptyHintText = LocalizationManager.FormatText(AppStrings.Storage_NoDupHintFormat, report.TotalCandidateFilesScanned.ToString("N0"), report.ElapsedMilliseconds.ToString("F0"));
				DuplicateSummaryText = LocalizationManager.FormatText(AppStrings.Storage_ZeroDupSummaryFormat, report.TotalCandidateFilesScanned.ToString("N0"), report.ElapsedMilliseconds.ToString("F0"));
			} else {
				DuplicateSummaryText = LocalizationManager.FormatText(AppStrings.Storage_DupFoundSummaryFormat, report.Groups.Count.ToString("N0"), report.TotalRedundantFileCount.ToString("N0"), FileFormatHelper.FormatSize(report.TotalReclaimableBytes), report.ElapsedMilliseconds.ToString("F0"));
				// 默认自动套用“保留最早修改的一份”智能预选，开箱即可确认清理
				ApplySmartDuplicateStrategy(DuplicateRetentionStrategy.KeepOldestModified);
			}
		} catch (OperationCanceledException) {
			DuplicateSummaryText = AppStrings.Storage_DupAbortedSummary;
			DuplicateEmptyHintText = AppStrings.Storage_DupAbortedHint;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			DuplicateSummaryText = LocalizationManager.FormatText(AppStrings.Storage_DupFailedFormat, ex.Message);
		} finally {
			if (ReferenceEquals(dupScanCts, cts)) {
				IsDuplicateScanning = false;
				RaiseDuplicateActionStates();
				RaisePropertyChanged(nameof(DuplicateEmptyHintVisibility));
			}
		}
	}

	private void RebuildSpaceRowsFromReport() {
		ActiveSpaceRows.Clear();
		if (latestSpaceReport is null) {
			return;
		}

		bool isDark = ThemeManager.Instance.IsDark;
		IReadOnlyList<SpaceBreakdownItem> src = ShowTopFilesOnly
			? latestSpaceReport.TopLargestFiles
			: latestSpaceReport.DirectChildren;

		foreach (SpaceBreakdownItem item in src) {
			ActiveSpaceRows.Add(new SpaceBreakdownRowViewModel(item, isDark));
		}
	}

	private void RebuildDuplicateFlatRows(DuplicateScanReport report) {
		DuplicateRows.Clear();
		foreach (DuplicateFileGroup group in report.Groups) {
			DuplicateRows.Add(new DuplicateFlatRowViewModel {
				IsGroupHeader = true,
				GroupNumber = group.GroupNumber,
				GroupTitleText = LocalizationManager.FormatText(AppStrings.Storage_GroupTitleFormat, group.GroupNumber, FileFormatHelper.FormatSize(group.FileSizeBytes), group.Copies.Count, FileFormatHelper.FormatSize(group.ReclaimableBytes)),
				HashSummaryText = $"XXH3: {group.XxHash3Hex}",
			});

			foreach (DuplicateFileCandidate copy in group.Copies) {
				string relDisplay = copy.RelativeDirectory == @".\"
					? copy.Name
					: $@"{copy.RelativeDirectory}\{copy.Name}";
				DuplicateRows.Add(new DuplicateFlatRowViewModel(RecountCheckedDuplicates) {
					IsGroupHeader = false,
					GroupNumber = group.GroupNumber,
					FullPath = copy.FullPath,
					DisplayPath = relDisplay,
					FileSizeBytes = copy.SizeBytes,
					ModifiedText = FileFormatHelper.FormatDateTime(copy.ModifiedTime),
				});
			}
		}
		RaisePropertyChanged(nameof(DuplicateEmptyHintVisibility));
		RaiseDuplicateActionStates();
	}

	private void ApplySmartDuplicateStrategy(DuplicateRetentionStrategy strategy) {
		if (latestDuplicateReport is null) {
			return;
		}

		HashSet<string> chosen = StorageAnalysisService.Instance.SelectRedundantPathsByStrategy(
			latestDuplicateReport.Groups,
			strategy
		);

		foreach (DuplicateFlatRowViewModel row in DuplicateRows) {
			if (!row.IsGroupHeader) {
				row.IsMarkedForRecycle = chosen.Contains(row.FullPath);
			}
		}
		RecountCheckedDuplicates();
	}

	private void RecountCheckedDuplicates() {
		int count = 0;
		long bytes = 0;
		foreach (DuplicateFlatRowViewModel row in DuplicateRows) {
			if (!row.IsGroupHeader && row.IsMarkedForRecycle) {
				count++;
				bytes += row.FileSizeBytes;
			}
		}
		CheckedDuplicateCount = count;
		CheckedReclaimableBytes = bytes;
	}

	private async Task RecycleCheckedDuplicatesCoreAsync() {
		List<string> toRecycle = [];
		Dictionary<int, (int Total, int Checked)> groupCheckStats = [];

		foreach (DuplicateFlatRowViewModel row in DuplicateRows) {
			if (row.IsGroupHeader) {
				continue;
			}
			groupCheckStats.TryGetValue(row.GroupNumber, out (int Total, int Checked) st);
			st.Total++;
			if (row.IsMarkedForRecycle) {
				st.Checked++;
				toRecycle.Add(row.FullPath);
			}
			groupCheckStats[row.GroupNumber] = st;
		}

		if (toRecycle.Count == 0) {
			return;
		}

		int allCopiesCheckedGroups = 0;
		foreach (KeyValuePair<int, (int Total, int Checked)> kv in groupCheckStats) {
			if (kv.Value.Total > 0 && kv.Value.Checked >= kv.Value.Total) {
				allCopiesCheckedGroups++;
			}
		}

		if (allCopiesCheckedGroups > 0 && hostWindow is not null) {
			MessageBoxResult confirmAll = SimpleFileExplorer.Framework.Controls.ThemedMessageBox.Show(
				hostWindow,
				LocalizationManager.FormatText(AppStrings.Storage_WarnAllCopiesCheckedFormat, allCopiesCheckedGroups, toRecycle.Count.ToString("N0")),
				AppStrings.Storage_WarnAllCopiesTitle,
				MessageBoxButton.OKCancel,
				MessageBoxImage.Warning,
				MessageBoxResult.Cancel
			);
			if (confirmAll != MessageBoxResult.OK) {
				return;
			}
		}

		nint ownerHwnd = hostWindow is not null ? new System.Windows.Interop.WindowInteropHelper(hostWindow).Handle : 0;
		FileOperationResult delRes = await FileOperationService.Instance.DeleteAsync(
			toRecycle,
			permanent: false,
			context: new FileOperationContext(OwnerHwnd: ownerHwnd, SilentMode: ownerHwnd == 0, RecordUndo: true)
		);

		if (delRes.IsSuccess) {
			Parameter?.AnyFilesDeleted = true;
			await RunDuplicateScanAsync(TargetDirectory);
		}
	}

	private void RaiseDuplicateActionStates() {
		SelectKeepOldestCommand.RaiseCanExecuteChanged();
		SelectKeepNewestCommand.RaiseCanExecuteChanged();
		SelectKeepShortestPathCommand.RaiseCanExecuteChanged();
		ClearDuplicateChecksCommand.RaiseCanExecuteChanged();
		RecycleCheckedDuplicatesCommand.RaiseCanExecuteChanged();
	}
}
