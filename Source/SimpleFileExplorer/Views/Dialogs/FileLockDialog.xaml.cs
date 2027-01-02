using SimpleFileExplorer.Framework.Mvvm;
using RW.Icons;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Strings;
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
				return AppStrings.FileLock_CurrentExplorerSelf;
			}
			if (Model.IsCriticalSystem) {
				return AppStrings.FileLock_CriticalSystem;
			}
			if (!string.IsNullOrEmpty(Model.ServiceShortName)) {
				return LocalizationManager.FormatText(AppStrings.FileLock_ServiceNamedFormat, Model.ServiceShortName);
			}
			return Model.Kind switch {
				LockingAppKind.Console => AppStrings.FileLock_KindConsole,
				LockingAppKind.ExplorerShell => AppStrings.FileLock_KindExplorer,
				LockingAppKind.Service => AppStrings.FileLock_KindService,
				_ => !string.Equals(Model.DisplayTitle, Model.ProcessName, StringComparison.OrdinalIgnoreCase)
					? Model.DisplayTitle
					: AppStrings.FileLock_KindApp,
			};
		}
	}

	public string ExecutablePathDisplay =>
		!string.IsNullOrEmpty(Model.ExecutablePath) ? Model.ExecutablePath : AppStrings.FileLock_ProtectedPath;

	public IconNameEnum FallbackIcon => Model.Kind switch {
		LockingAppKind.Console => IconNameEnum.WindowConsole_Regular,
		LockingAppKind.Service or LockingAppKind.CriticalSystem => IconNameEnum.Shield_Regular,
		_ => IconNameEnum.Apps_Regular,
	};

	public ImageSource? NativeIcon {
		get;
		set {
			if (SetProperty(ref field, value, nameof(NativeIcon))) {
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
		get;
		set {
			if (SetProperty(ref field, value, nameof(SelectedProcess))) {
				RaisePropertyChanged(nameof(CanRevealSelectedProcess));
			}
		}
	}

	public bool IsBusy {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(IsBusy))) {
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

	public string SummaryHeaderText { get; private set => SetProperty(ref field, value ?? AppStrings.FileLock_Checking, nameof(SummaryHeaderText)); } = AppStrings.FileLock_Checking;

	public string TargetPathsTooltip { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(TargetPathsTooltip)); } = string.Empty;

	public string PendingContextText {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(PendingContextText))) {
				RaisePropertyChanged(nameof(PendingContextVisibility));
			}
		}
	} = string.Empty;

	public Visibility PendingContextVisibility =>
		string.IsNullOrEmpty(PendingContextText) ? Visibility.Collapsed : Visibility.Visible;

	public string FeedbackMessage {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(FeedbackMessage))) {
				RaisePropertyChanged(nameof(FeedbackVisibility));
			}
		}
	} = string.Empty;

	public SolidColorBrush FeedbackBrush { get; private set => SetProperty(ref field, value, nameof(FeedbackBrush)); }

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
			SetFeedback(LocalizationManager.FormatText(AppStrings.FileLock_CopiedCountFormat, Processes.Count), isError: false);
		}
	});

	public IDelegateCommand PrimaryCommand { get; }

	public IDelegateCommand CloseOrCancelCommand { get; }

	public FileLockDialogViewModel() {
		DialogTitle = AppStrings.FileLock_DialogTitle;
		FeedbackBrush = FileNameColorFilterService.Instance.GetFrozenBrush(Color.FromRgb(156, 163, 175));

		PrimaryCommand = new DelegateCommand<DialogCommandResult>(OnPrimaryActionExecuted);
		CloseOrCancelCommand = new DelegateCommand<DialogCommandResult>(OnCloseExecuted);

		primaryActionCommand = new DialogCommand(MessageBoxResult.OK, AppStrings.FileLock_EndSelected, PrimaryCommand) {
			IsPrimary = true,
			IsEnabled = false,
		};
		cancelOrCloseCommand = new DialogCommand(MessageBoxResult.Cancel, AppStrings.Common_Close, CloseOrCancelCommand);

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
			DialogTitle = AppStrings.FileLock_BlockedTitle;
			PendingContextText = LocalizationManager.FormatText(AppStrings.FileLock_BlockedContextFormat, Parameter.PendingOperationDescription);
			cancelOrCloseCommand.Content = AppStrings.Common_Cancel;
		} else {
			DialogTitle = AppStrings.FileLock_InspectTitle;
			PendingContextText = string.Empty;
			cancelOrCloseCommand.Content = AppStrings.Common_Close;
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
		SummaryHeaderText = AppStrings.FileLock_Scanning;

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
			? LocalizationManager.FormatText(AppStrings.FileLock_FoundCountFormat, Processes.Count, targetSubject)
			: LocalizationManager.FormatText(AppStrings.FileLock_UnlockedSummaryFormat, targetSubject);

		RaisePropertyChanged(nameof(HasProcesses));
		RaisePropertyChanged(nameof(HasKillableProcesses));
		RaisePropertyChanged(nameof(UnlockedEmptyVisibility));
		RaisePropertyChanged(nameof(SummaryIcon));
		RaisePropertyChanged(nameof(SummaryIconBrush));
		OnRowSelectionChanged();
	}

	private string BuildTargetSubjectLabel() {
		if (Parameter is null || Parameter.TargetPaths.Count == 0) {
			return AppStrings.FileLock_TargetItem;
		}
		string firstLeaf = Path.GetFileName(Parameter.TargetPaths[0]);
		if (string.IsNullOrEmpty(firstLeaf)) {
			firstLeaf = Parameter.TargetPaths[0];
		}
		return Parameter.TargetPaths.Count == 1
			? $"“{firstLeaf}”"
			: LocalizationManager.FormatText(AppStrings.FileLock_MultiTargetFormat, firstLeaf, Parameter.TargetPaths.Count);
	}

	private void OnRowSelectionChanged() {
		RaisePropertyChanged(nameof(HasSelectedKillableProcesses));
		RaisePropertyChanged(nameof(SelectAllKillable));
		SyncActionButtonsState();
	}

	private void SyncActionButtonsState() {
		if (HasPendingRetryOperation) {
			if (Processes.Count == 0) {
				primaryActionCommand.Content = AppStrings.FileLock_RetryNow;
				primaryActionCommand.IsEnabled = !IsBusy;
			} else {
				primaryActionCommand.Content = AppStrings.FileLock_EndAndRetry;
				primaryActionCommand.IsEnabled = !IsBusy && HasSelectedKillableProcesses;
			}
		} else {
			primaryActionCommand.Content = AppStrings.FileLock_EndSelected;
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
				SetFeedback(LocalizationManager.FormatText(AppStrings.FileLock_PartialFailedFormat, string.Join("; ", summary.FailedMessages)), isError: true);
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
					SetFeedback(LocalizationManager.FormatText(AppStrings.FileLock_StillLockedFormat, summary.TerminatedCount, remaining.Count), isError: true);
				}
			} else {
				SetFeedback(LocalizationManager.FormatText(AppStrings.FileLock_EndedSuccessFormat, summary.TerminatedCount), isError: false);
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
		Parameter?.ShouldRetryOperation = false;
		result.CloseWindow = true;
		result.DialogResultFlag = false;
	}

	private void OnNativeIconsLoaded(IReadOnlyList<string> loadedPaths) => Application.Current?.Dispatcher.BeginInvoke(() => {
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
