using DevExpress.Mvvm;
using RW.Common.WPF.Helpers;
using RW.Icons;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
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
		get => GetProperty(() => IsMarkedForRecycle);
		set {
			if (SetProperty(() => IsMarkedForRecycle, value)) {
				RaisePropertyChanged(nameof(ActionBadgeText));
				onCheckedChanged?.Invoke();
			}
		}
	}

	public string ActionBadgeText => IsMarkedForRecycle ? "待清理" : "保留";

	public DuplicateFlatRowViewModel(Action? onCheckedChanged = null) => this.onCheckedChanged = onCheckedChanged;
}

internal sealed class StorageAnalysisDialogViewModel : DialogViewModel<StorageAnalysisDialogParameter> {
	private static readonly IReadOnlyList<MinSizeChoiceOption> BuiltInMinSizeOptions = [
		new MinSizeChoiceOption(1L, "全部"),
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
		get => GetProperty(() => TargetDirectory) ?? string.Empty;
		private set {
			if (SetProperty(() => TargetDirectory, value)) {
				DrillUpDirectoryCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public StorageAnalysisInitialTab ActiveTab {
		get => GetProperty(() => ActiveTab);
		set {
			if (SetProperty(() => ActiveTab, value)) {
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
		get => GetProperty(() => ShowTopFilesOnly);
		set {
			if (SetProperty(() => ShowTopFilesOnly, value)) {
				RebuildSpaceRowsFromReport();
			}
		}
	}

	public bool IsSpaceScanning {
		get => GetProperty(() => IsSpaceScanning);
		private set {
			if (SetProperty(() => IsSpaceScanning, value)) {
				RaisePropertyChanged(nameof(ScanActionIcon));
				RaisePropertyChanged(nameof(ScanActionText));
			}
		}
	}

	public bool IsDuplicateScanning {
		get => GetProperty(() => IsDuplicateScanning);
		private set {
			if (SetProperty(() => IsDuplicateScanning, value)) {
				RaisePropertyChanged(nameof(ScanActionIcon));
				RaisePropertyChanged(nameof(DuplicateScanButtonText));
				RaiseDuplicateActionStates();
			}
		}
	}

	public IconNameEnum ScanActionIcon => (IsSpaceMode ? IsSpaceScanning : IsDuplicateScanning)
		? IconNameEnum.Dismiss_Regular
		: IconNameEnum.ArrowClockwise_Regular;

	public string ScanActionText => IsSpaceScanning ? "停止" : "重新扫描";

	public string DuplicateScanButtonText => IsDuplicateScanning ? "停止扫描" : "扫描重复文件";

	public string SpaceSummaryText {
		get => GetProperty(() => SpaceSummaryText) ?? "准备就绪";
		private set => SetProperty(() => SpaceSummaryText, value);
	}

	public string DuplicateSummaryText {
		get => GetProperty(() => DuplicateSummaryText) ?? string.Empty;
		private set => SetProperty(() => DuplicateSummaryText, value);
	}

	public string DuplicateEmptyHintText {
		get => GetProperty(() => DuplicateEmptyHintText) ?? "选择最小体积与排除规则后开始扫描，支持按保留策略一键勾选冗余副本";
		private set => SetProperty(() => DuplicateEmptyHintText, value);
	}

	public Visibility DuplicateEmptyHintVisibility =>
		DuplicateRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

	public bool ApplyCustomHideRules {
		get => GetProperty(() => ApplyCustomHideRules);
		set => SetProperty(() => ApplyCustomHideRules, value);
	}

	public long SelectedMinSizeBytes {
		get => GetProperty(() => SelectedMinSizeBytes);
		set => SetProperty(() => SelectedMinSizeBytes, value);
	}

	public int CheckedDuplicateCount {
		get => GetProperty(() => CheckedDuplicateCount);
		private set {
			if (SetProperty(() => CheckedDuplicateCount, value)) {
				RaisePropertyChanged(nameof(RecycleDuplicatesButtonLabel));
				RecycleCheckedDuplicatesCommand.RaiseCanExecuteChanged();
			}
		}
	}

	public long CheckedReclaimableBytes {
		get => GetProperty(() => CheckedReclaimableBytes);
		private set {
			if (SetProperty(() => CheckedReclaimableBytes, value)) {
				RaisePropertyChanged(nameof(RecycleDuplicatesButtonLabel));
			}
		}
	}

	public string RecycleDuplicatesButtonLabel => CheckedDuplicateCount > 0
		? $"移入回收站 (已选 {CheckedDuplicateCount:N0} 项，释放 {FileFormatHelper.FormatSize(CheckedReclaimableBytes)})"
		: "将勾选副本移入回收站";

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
			Title = "选择要进行空间分析或重复文件清理的目录",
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
			DuplicateEmptyHintText = "选择最小体积与排除规则后开始扫描，支持按保留策略一键勾选冗余副本";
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
		DialogTitle = "空间占用与重复文件分析 - Simple File Explorer";
		ApplyCustomHideRules = true;
		SelectedMinSizeBytes = 1L;

		IDelegateCommand closeCmd = new DelegateCommand<DialogCommandResult>(r => {
			r.CloseWindow = true;
			r.DialogResultFlag = true;
		});
		closeDialogCommand = new DialogCommand(MessageBoxResult.OK, "关闭", closeCmd) {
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
			SpaceSummaryText = "目标目录不存在或无法访问";
			return;
		}

		spaceScanCts?.Cancel();
		spaceScanCts?.Dispose();
		CancellationTokenSource cts = new();
		spaceScanCts = cts;
		IsSpaceScanning = true;
		SpaceSummaryText = "正在统计空间占用...";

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
			string engineTag = report.UsedMftFastPath ? "MFT 秒级直取" : "实时扫描";
			SpaceSummaryText = $"总计 {FileFormatHelper.FormatSize(report.TotalBytes)}，{report.TotalFileCount:N0} 文件 / {report.TotalDirectoryCount:N0} 目录 ({engineTag}，{report.ElapsedMilliseconds:F0} ms)";
		} catch (OperationCanceledException) {
			SpaceSummaryText = "已中止空间分析";
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			SpaceSummaryText = $"分析失败：{ex.Message}";
		} finally {
			if (ReferenceEquals(spaceScanCts, cts)) {
				IsSpaceScanning = false;
			}
		}
	}

	public async Task RunDuplicateScanAsync(string directory) {
		if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) {
			DuplicateSummaryText = "目标目录不存在或无法访问";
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
		DuplicateEmptyHintText = "正在扫描重复文件...";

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
				DuplicateEmptyHintText = $"已扫描 {report.TotalCandidateFilesScanned:N0} 个候选文件，未发现任何重复内容 ({report.ElapsedMilliseconds:F0} ms)";
				DuplicateSummaryText = $"零重复 ({report.TotalCandidateFilesScanned:N0} 文件，{report.ElapsedMilliseconds:F0} ms)";
			} else {
				DuplicateSummaryText = $"发现 {report.Groups.Count:N0} 组重复 ({report.TotalRedundantFileCount:N0} 项冗余，可释放 {FileFormatHelper.FormatSize(report.TotalReclaimableBytes)}，{report.ElapsedMilliseconds:F0} ms)";
				// 默认自动套用“保留最早修改的一份”智能预选，开箱即可确认清理
				ApplySmartDuplicateStrategy(DuplicateRetentionStrategy.KeepOldestModified);
			}
		} catch (OperationCanceledException) {
			DuplicateSummaryText = "已中止重复文件扫描";
			DuplicateEmptyHintText = "扫描已中止";
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			DuplicateSummaryText = $"查重失败：{ex.Message}";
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
				GroupTitleText = $"组 #{group.GroupNumber}   单文件 {FileFormatHelper.FormatSize(group.FileSizeBytes)} × {group.Copies.Count} 份   可释放 {FileFormatHelper.FormatSize(group.ReclaimableBytes)}",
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
				$"注意：有 {allCopiesCheckedGroups} 个重复文件组的“全部副本”均已勾选，删除后将不再保留任何副本。\n\n仍要将所选 {toRecycle.Count:N0} 个文件移入系统回收站吗？",
				"防全删安全确认",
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
