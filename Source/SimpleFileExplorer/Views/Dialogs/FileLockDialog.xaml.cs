using DevExpress.Mvvm;
using RW.Icons;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SimpleFileExplorer.Views.Dialogs;

public partial class FileLockDialog : UserControl {
	public FileLockDialog() {
		InitializeComponent();
		DataContext = new FileLockDialogViewModel();
	}
}

internal sealed record FileLockDialogParameter(
	IReadOnlyList<string> TargetPaths,
	string? PendingOperationDescription = null,
	IReadOnlyList<LockingProcessInfo>? PreloadedProcesses = null
) {
	public bool ShouldRetryOperation { get; set; }
}

internal sealed class LockingProcessRowViewModel : BindableBase {
	private readonly Action onSelectionChanged;

	public LockingProcessInfo Model { get; }

	public int ProcessId => Model.ProcessId;

	public string ProcessName => Model.ProcessName;

	public bool CanTerminate => Model.CanTerminate;

	public string PidDisplay => $"PID {Model.ProcessId}";

	public string RoleSubtitle {
		get {
			if (Model.IsCurrentProcess) {
				return "· 当前资源管理器自身（不可结束）";
			}
			if (Model.IsCriticalSystem) {
				return "· 系统关键进程";
			}
			if (!string.IsNullOrEmpty(Model.ServiceShortName)) {
				return $"· 服务 ({Model.ServiceShortName})";
			}
			return Model.Kind switch {
				LockingAppKind.Console => "· 命令行进程",
				LockingAppKind.ExplorerShell => "· Windows 资源管理器",
				LockingAppKind.Service => "· 后台服务",
				_ => !string.Equals(Model.DisplayTitle, Model.ProcessName, StringComparison.OrdinalIgnoreCase)
					? $"· {Model.DisplayTitle}"
					: "· 应用程序",
			};
		}
	}

	public string ExecutablePathDisplay =>
		!string.IsNullOrEmpty(Model.ExecutablePath) ? Model.ExecutablePath : "系统受保护路径或无法读取映像路径";

	public IconNameEnum FallbackIcon => Model.Kind switch {
		LockingAppKind.Console => IconNameEnum.WindowConsole_Regular,
		LockingAppKind.Service or LockingAppKind.CriticalSystem => IconNameEnum.Shield_Regular,
		_ => IconNameEnum.Apps_Regular,
	};

	public ImageSource? NativeIcon {
		get => GetProperty(() => NativeIcon);
		set {
			if (SetProperty(() => NativeIcon, value)) {
				RaisePropertyChanged(nameof(NativeIconVisibility));
				RaisePropertyChanged(nameof(FallbackIconVisibility));
			}
		}
	}

	public Visibility NativeIconVisibility => NativeIcon is not null ? Visibility.Visible : Visibility.Collapsed;

	public Visibility FallbackIconVisibility => NativeIcon is null ? Visibility.Visible : Visibility.Collapsed;

	public bool IsSelectedForKill {
		get => GetProperty(() => IsSelectedForKill);
		set {
			if (SetProperty(() => IsSelectedForKill, value)) {
				onSelectionChanged();
			}
		}
	}

	public LockingProcessRowViewModel(LockingProcessInfo model, Action onSelectionChanged) {
		Model = model;
		this.onSelectionChanged = onSelectionChanged;
		SetProperty(() => IsSelectedForKill, model.CanTerminate);

		if (!string.IsNullOrEmpty(model.ExecutablePath)) {
			if (FileIconService.Instance.TryGetCachedNativeIcon(model.ExecutablePath, out ImageSource? cached) && cached is not null) {
				NativeIcon = cached;
			} else {
				FileIconService.Instance.QueueNativeIconLoad(model.ExecutablePath);
			}
		}
	}
}

internal sealed class FileLockDialogViewModel : DialogViewModel<FileLockDialogParameter> {
	private readonly DialogCommand primaryActionCommand;
	private readonly DialogCommand cancelOrCloseCommand;
	private Window? hostWindow;
	private bool suppressSelectAllSync;

	public override DialogWindowParameter DialogWindowParameter { get; } = new(
		WindowStartupLocation: WindowStartupLocation.CenterOwner,
		ResizeMode: ResizeMode.CanResize,
		SizeToContent: SizeToContent.Manual
	);

	public ObservableCollection<LockingProcessRowViewModel> Processes { get; } = [];

	public LockingProcessRowViewModel? SelectedProcess {
		get => GetProperty(() => SelectedProcess);
		set {
			if (SetProperty(() => SelectedProcess, value)) {
				RaisePropertyChanged(nameof(CanRevealSelectedProcess));
			}
		}
	}

	public bool IsBusy {
		get => GetProperty(() => IsBusy);
		private set {
			if (SetProperty(() => IsBusy, value)) {
				RaisePropertyChanged(nameof(IsNotBusy));
				RaisePropertyChanged(nameof(UnlockedEmptyVisibility));
				SyncActionButtonsState();
			}
		}
	}

	public bool IsNotBusy => !IsBusy;

	public bool HasProcesses => Processes.Count > 0;

	public bool HasKillableProcesses {
		get {
			foreach (LockingProcessRowViewModel row in Processes) {
				if (row.CanTerminate) {
					return true;
				}
			}
			return false;
		}
	}

	public bool HasSelectedKillableProcesses {
		get {
			foreach (LockingProcessRowViewModel row in Processes) {
				if (row.CanTerminate && row.IsSelectedForKill) {
					return true;
				}
			}
			return false;
		}
	}

	public bool? SelectAllKillable {
		get {
			int killable = 0;
			int checkedCount = 0;
			foreach (LockingProcessRowViewModel row in Processes) {
				if (!row.CanTerminate) {
					continue;
				}
				killable++;
				if (row.IsSelectedForKill) {
					checkedCount++;
				}
			}
			if (killable == 0) {
				return false;
			}
			if (checkedCount == 0) {
				return false;
			}
			return checkedCount == killable ? true : null;
		}
		set {
			if (suppressSelectAllSync) {
				return;
			}
			bool target = value == true;
			suppressSelectAllSync = true;
			foreach (LockingProcessRowViewModel row in Processes) {
				if (row.CanTerminate) {
					row.IsSelectedForKill = target;
				}
			}
			suppressSelectAllSync = false;
			OnRowSelectionChanged();
		}
	}

	public bool CanRevealSelectedProcess =>
		SelectedProcess is not null && !string.IsNullOrEmpty(SelectedProcess.Model.ExecutablePath);

	public Visibility UnlockedEmptyVisibility =>
		!IsBusy && Processes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

	public IconNameEnum SummaryIcon =>
		Processes.Count > 0 ? IconNameEnum.LockClosed_Regular : IconNameEnum.LockOpen_Regular;

	public SolidColorBrush SummaryIconBrush => FileNameColorFilterService.Instance.GetFrozenBrush(
		Processes.Count > 0
			? (ThemeManager.Instance.IsDark ? Color.FromRgb(251, 191, 36) : Color.FromRgb(180, 83, 9))
			: (ThemeManager.Instance.IsDark ? Color.FromRgb(52, 211, 153) : Color.FromRgb(21, 128, 61))
	);

	public string SummaryHeaderText {
		get => GetProperty(() => SummaryHeaderText) ?? "正在检查文件占用状态...";
		private set => SetProperty(() => SummaryHeaderText, value);
	}

	public string TargetPathsTooltip {
		get => GetProperty(() => TargetPathsTooltip) ?? string.Empty;
		private set => SetProperty(() => TargetPathsTooltip, value);
	}

	public string PendingContextText {
		get => GetProperty(() => PendingContextText) ?? string.Empty;
		private set {
			if (SetProperty(() => PendingContextText, value)) {
				RaisePropertyChanged(nameof(PendingContextVisibility));
			}
		}
	}

	public Visibility PendingContextVisibility =>
		string.IsNullOrEmpty(PendingContextText) ? Visibility.Collapsed : Visibility.Visible;

	public string FeedbackMessage {
		get => GetProperty(() => FeedbackMessage) ?? string.Empty;
		private set {
			if (SetProperty(() => FeedbackMessage, value)) {
				RaisePropertyChanged(nameof(FeedbackVisibility));
			}
		}
	}

	public SolidColorBrush FeedbackBrush {
		get => GetProperty(() => FeedbackBrush);
		private set => SetProperty(() => FeedbackBrush, value);
	}

	public Visibility FeedbackVisibility =>
		string.IsNullOrEmpty(FeedbackMessage) ? Visibility.Collapsed : Visibility.Visible;

	private bool HasPendingRetryOperation => !string.IsNullOrWhiteSpace(Parameter?.PendingOperationDescription);

	// ==================== 命令 ====================

	public IDelegateCommand RefreshLocksCommand => field ??= new DelegateCommand(() => _ = RefreshInspectionAsync());

	public IDelegateCommand RevealProcessExecutableCommand => field ??= new DelegateCommand(() => {
		if (SelectedProcess?.Model.ExecutablePath is string exe && !string.IsNullOrEmpty(exe)) {
			_ = ShellIntegrationService.Instance.RevealInSystemExplorer(exe, selectTarget: true);
		}
	});

	public IDelegateCommand CopyDetailsCommand => field ??= new DelegateCommand(() => {
		if (Processes.Count == 0) {
			return;
		}
		StringBuilder sb = new();
		foreach (LockingProcessRowViewModel row in Processes) {
			if (sb.Length > 0) {
				_ = sb.AppendLine();
			}
			_ = sb.Append($"{row.ProcessName}\tPID {row.ProcessId}\t{row.ExecutablePathDisplay}");
		}
		if (ExplorerClipboardService.Instance.SetPlainText(sb.ToString())) {
			SetFeedback($"已复制 {Processes.Count} 条占用进程信息到剪贴板", isError: false);
		}
	});

	public IDelegateCommand PrimaryCommand { get; }

	public IDelegateCommand CloseOrCancelCommand { get; }

	public FileLockDialogViewModel() {
		DialogTitle = "文件占用检查与解锁";
		FeedbackBrush = FileNameColorFilterService.Instance.GetFrozenBrush(Color.FromRgb(156, 163, 175));

		PrimaryCommand = new DelegateCommand<DialogCommandResult>(OnPrimaryActionExecuted);
		CloseOrCancelCommand = new DelegateCommand<DialogCommandResult>(OnCloseExecuted);

		primaryActionCommand = new DialogCommand(MessageBoxResult.OK, "结束选中进程", PrimaryCommand) {
			IsPrimary = true,
			IsEnabled = false,
		};
		cancelOrCloseCommand = new DialogCommand(MessageBoxResult.Cancel, "关闭", CloseOrCancelCommand);

		FileIconService.Instance.NativeIconsLoaded += OnNativeIconsLoaded;
	}

	protected override IEnumerable<DialogCommand> GetDialogCommands() {
		yield return primaryActionCommand;
		yield return cancelOrCloseCommand;
	}

	public override void OnWindowInitialized(Window window) {
		base.OnWindowInitialized(window);
		hostWindow = window;
		window.MinWidth = 520.0;
		window.MinHeight = 340.0;
		window.Width = 580.0;
		window.Height = 390.0;
	}

	public override void OnWindowClosed() {
		base.OnWindowClosed();
		FileIconService.Instance.NativeIconsLoaded -= OnNativeIconsLoaded;
	}

	protected override void OnInitialized() {
		if (Parameter is null) {
			return;
		}

		TargetPathsTooltip = string.Join(Environment.NewLine, Parameter.TargetPaths);
		if (HasPendingRetryOperation) {
			DialogTitle = "操作受阻 — 文件被进程占用";
			PendingContextText = $"无法完成「{Parameter.PendingOperationDescription}」。结束下方占用进程后将自动重试该操作。";
			cancelOrCloseCommand.Content = "取消";
		} else {
			DialogTitle = "查看文件占用";
			PendingContextText = string.Empty;
			cancelOrCloseCommand.Content = "关闭";
		}

		if (Parameter.PreloadedProcesses is not null) {
			PopulateProcessRows(Parameter.PreloadedProcesses);
		} else {
			_ = RefreshInspectionAsync();
		}
	}

	public async Task RefreshInspectionAsync() {
		if (Parameter is null || IsBusy) {
			return;
		}

		IsBusy = true;
		FeedbackMessage = string.Empty;
		SummaryHeaderText = "正在扫描占用句柄...";

		try {
			IReadOnlyList<LockingProcessInfo> locks = await FileLockInspectorService.Instance.InspectLocksAsync(Parameter.TargetPaths);
			PopulateProcessRows(locks);
		} finally {
			IsBusy = false;
		}
	}

	private void PopulateProcessRows(IReadOnlyList<LockingProcessInfo> locks) {
		Processes.Clear();
		foreach (LockingProcessInfo info in locks) {
			Processes.Add(new LockingProcessRowViewModel(info, OnRowSelectionChanged));
		}
		SelectedProcess = Processes.Count > 0 ? Processes[0] : null;

		string targetSubject = BuildTargetSubjectLabel();
		SummaryHeaderText = Processes.Count > 0
			? $"检测到 {Processes.Count} 个进程正在占用 {targetSubject}"
			: $"{targetSubject} 当前未被任何进程占用";

		RaisePropertyChanged(nameof(HasProcesses));
		RaisePropertyChanged(nameof(HasKillableProcesses));
		RaisePropertyChanged(nameof(UnlockedEmptyVisibility));
		RaisePropertyChanged(nameof(SummaryIcon));
		RaisePropertyChanged(nameof(SummaryIconBrush));
		OnRowSelectionChanged();
	}

	private string BuildTargetSubjectLabel() {
		if (Parameter is null || Parameter.TargetPaths.Count == 0) {
			return "目标项目";
		}
		string firstLeaf = Path.GetFileName(Parameter.TargetPaths[0]);
		if (string.IsNullOrEmpty(firstLeaf)) {
			firstLeaf = Parameter.TargetPaths[0];
		}
		return Parameter.TargetPaths.Count == 1
			? $"“{firstLeaf}”"
			: $"“{firstLeaf}”等 {Parameter.TargetPaths.Count} 个项目";
	}

	private void OnRowSelectionChanged() {
		RaisePropertyChanged(nameof(HasSelectedKillableProcesses));
		RaisePropertyChanged(nameof(SelectAllKillable));
		SyncActionButtonsState();
	}

	private void SyncActionButtonsState() {
		if (HasPendingRetryOperation) {
			if (Processes.Count == 0) {
				primaryActionCommand.Content = "立即重试";
				primaryActionCommand.IsEnabled = !IsBusy;
			} else {
				primaryActionCommand.Content = "结束进程并重试";
				primaryActionCommand.IsEnabled = !IsBusy && HasSelectedKillableProcesses;
			}
		} else {
			primaryActionCommand.Content = "结束选中进程";
			primaryActionCommand.IsEnabled = !IsBusy && HasSelectedKillableProcesses;
		}
	}

	private void OnPrimaryActionExecuted(DialogCommandResult result) {
		if (HasPendingRetryOperation && Processes.Count == 0) {
			Parameter.ShouldRetryOperation = true;
			result.CloseWindow = true;
			result.DialogResultFlag = true;
			return;
		}

		// 异步执行进程结束与二次校验，在完成后按模式刷新或关闭窗口
		result.CloseWindow = false;
		result.DialogResultFlag = null;
		_ = TerminateSelectedAndProceedAsync();
	}

	public async Task TerminateSelectedAndProceedAsync() {
		if (IsBusy || Parameter is null) {
			return;
		}

		List<LockingProcessInfo> targets = [];
		foreach (LockingProcessRowViewModel row in Processes) {
			if (row.CanTerminate && row.IsSelectedForKill) {
				targets.Add(row.Model);
			}
		}
		if (targets.Count == 0) {
			return;
		}

		IsBusy = true;
		FeedbackMessage = string.Empty;

		try {
			ProcessTerminationSummary summary = await FileLockInspectorService.Instance.TerminateProcessesAsync(targets);
			IReadOnlyList<LockingProcessInfo> remaining = await FileLockInspectorService.Instance.InspectLocksAsync(Parameter.TargetPaths);
			PopulateProcessRows(remaining);

			if (!summary.AllSucceeded) {
				SetFeedback($"部分进程未能结束：{string.Join("；", summary.FailedMessages)}", isError: true);
				return;
			}

			if (HasPendingRetryOperation) {
				if (remaining.Count == 0) {
					Parameter.ShouldRetryOperation = true;
					if (hostWindow is not null) {
						hostWindow.DialogResult = true;
						hostWindow.Close();
					}
				} else {
					SetFeedback($"已结束 {summary.TerminatedCount} 个进程，但仍有 {remaining.Count} 个进程占用目标项目。", isError: true);
				}
			} else {
				SetFeedback($"已成功结束 {summary.TerminatedCount} 个占用进程。", isError: false);
			}
		} finally {
			IsBusy = false;
		}
	}

	private void SetFeedback(string message, bool isError) {
		FeedbackBrush = FileNameColorFilterService.Instance.GetFrozenBrush(
			isError
				? (ThemeManager.Instance.IsDark ? Color.FromRgb(248, 113, 113) : Color.FromRgb(220, 38, 38))
				: (ThemeManager.Instance.IsDark ? Color.FromRgb(52, 211, 153) : Color.FromRgb(21, 128, 61))
		);
		FeedbackMessage = message;
	}

	private void OnCloseExecuted(DialogCommandResult result) {
		if (Parameter is not null) {
			Parameter.ShouldRetryOperation = false;
		}
		result.CloseWindow = true;
		result.DialogResultFlag = false;
	}

	private void OnNativeIconsLoaded(IReadOnlyList<string> loadedPaths) {
		Application.Current?.Dispatcher.BeginInvoke(() => {
			foreach (LockingProcessRowViewModel row in Processes) {
				if (row.NativeIcon is null
					&& !string.IsNullOrEmpty(row.Model.ExecutablePath)
					&& FileIconService.Instance.TryGetCachedNativeIcon(row.Model.ExecutablePath, out ImageSource? icon)
					&& icon is not null) {
					row.NativeIcon = icon;
				}
			}
		});
	}
}
