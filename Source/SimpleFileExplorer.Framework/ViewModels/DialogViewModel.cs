using SimpleFileExplorer.Framework.Controls;
using SimpleFileExplorer.Framework.Mvvm;
using SimpleFileExplorer.Framework.ViewModelServices;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SimpleFileExplorer.Framework.ViewModels;

public interface IDialogViewModel {
	string DialogTitle { get; }
	bool CustomDialogIcon { get; }
	ImageSource? DialogIcon { get; }

	DialogWindowParameter DialogWindowParameter { get; }

	IReadOnlyList<DialogCommand> DialogCommands { get; }

	IDelegateCommand LoadedCommand { get; }

	void InitializeDialogCommands();

	void AttachDialogWrapper(DialogWindowWrapper wrapper);

	void OnWindowInitialized(Window window);

	DialogCommandResult? HandleDialogCommand(DialogCommand command);

	void OnWindowClosed();
}

public class DialogCommand : BindableBase {
	public object? Tag { get; set => SetProperty(ref field, value, nameof(Tag)); }

	public string Content { get; set => SetProperty(ref field, value, nameof(Content)); }

	public object? Icon { get; set => SetProperty(ref field, value, nameof(Icon)); }

	public ICommand? Command { get; set => SetProperty(ref field, value, nameof(Command)); }

	public bool IsEnabled { get; set => SetProperty(ref field, value, nameof(IsEnabled)); }

	public bool IsPrimary { get; set => SetProperty(ref field, value, nameof(IsPrimary)); }

	public DialogCommand() {
		Tag = null;
		Content = string.Empty;
		Icon = null;
		Command = null;
		IsEnabled = true;
	}

	public DialogCommand(object tag, string content, ICommand command) {
		Tag = tag;
		Content = content;
		Icon = null;
		Command = command;
		IsEnabled = true;
	}

	public DialogCommand(object tag, string content, object? icon, ICommand command, bool isEnabled) {
		Tag = tag;
		Content = content;
		Icon = icon;
		Command = command;
		IsEnabled = isEnabled;
	}
}

public class DialogCommandResult {
	public bool CloseWindow { get; set; } = true;
	public bool? DialogResultFlag { get; set; } = null;
}

public interface IDialogOwnerSetter {
	Window? Owner { get; }
}

public record class DialogWindowParameter(
	WindowStartupLocation WindowStartupLocation = WindowStartupLocation.CenterOwner,
	ResizeMode ResizeMode = ResizeMode.NoResize,
	SizeToContent SizeToContent = SizeToContent.WidthAndHeight,
	WindowStyle WindowStyle = WindowStyle.SingleBorderWindow,
	bool ShowInTaskbar = true,
	bool AllowsTransparency = false,
	bool AllowDrop = true,
	bool TopMost = false,
	bool EscapeToClose = true
) {
	public static DialogWindowParameter Default { get; } = new();

	public static DialogWindowParameter Resizable { get; } = Default with {

	};
}

public abstract class DialogViewModel<T> : ViewModelBase, IDialogViewModel {
	private WeakReference<DialogWindowWrapper>? attachedDialogWrapper;

	[DebuggerBrowsable(DebuggerBrowsableState.Never)]
	protected IMessageBoxServiceEx MessageBoxService => field ??= new MessageBoxServiceEx(ResolveOwnerWindow);

	[DebuggerBrowsable(DebuggerBrowsableState.Never)]
	protected IDispatcherServiceEx DispatcherService => DispatcherServiceEx.Instance;

	[DebuggerBrowsable(DebuggerBrowsableState.Never)]
	protected ICurrentDialogService CurrentDialogService => field ??= new CurrentDialogService(TryGetAttachedDialogWrapper);

	protected IUIObjectService<UserControl>? GetDialogUserControlService() =>
		TryGetAttachedView() is UserControl control ? new UIObjectService<UserControl>(control) : null;

	private bool isParameterLoaded;
	private bool isParentViewModelLoaded;

	public string DialogTitle { get; set => SetProperty(ref field, value ?? string.Empty, nameof(DialogTitle)); } = string.Empty;

	public bool CustomDialogIcon { get; set => SetProperty(ref field, value, nameof(CustomDialogIcon)); }

	public ImageSource? DialogIcon { get; set => SetProperty(ref field, value, nameof(DialogIcon)); }

	public virtual DialogWindowParameter DialogWindowParameter { get; } = DialogWindowParameter.Default;

	public IReadOnlyList<DialogCommand> DialogCommands { get; set => SetProperty(ref field, value, nameof(DialogCommands)); } = [];

	public new T Parameter { get; protected set => SetProperty(ref field, value, nameof(Parameter)); } = default!;

	public new object ParentViewModel { get; set => SetProperty(ref field, value, nameof(ParentViewModel)); } = default!;

	public DialogViewModel() {

	}

	public void InitializeDialogCommands() => DialogCommands = [.. GetDialogCommands()];

	public void AttachDialogWrapper(DialogWindowWrapper wrapper) =>
		attachedDialogWrapper = new WeakReference<DialogWindowWrapper>(wrapper);

	private DialogWindowWrapper? TryGetAttachedDialogWrapper() =>
		attachedDialogWrapper is not null && attachedDialogWrapper.TryGetTarget(out DialogWindowWrapper? wrapper)
			? wrapper
			: null;

	protected override void OnParameterChanged(object? parameter) {
		base.OnParameterChanged(parameter);
		isParameterLoaded = true;
		if (parameter is T typedParameter) {
			Parameter = typedParameter;
		}
		TryInitialize();
	}

	protected override void OnParentViewModelChanged(object? parentViewModel) {
		base.OnParentViewModelChanged(parentViewModel);
		isParentViewModelLoaded = true;
		if (parentViewModel is not null) {
			ParentViewModel = parentViewModel;
		}
		TryInitialize();
	}

	private void TryInitialize() {
		if (isParameterLoaded && isParentViewModelLoaded) {
			OnInitialized();
		}
	}

	protected virtual void OnInitialized() {

	}

	protected virtual IEnumerable<DialogCommand> GetDialogCommands() {
		yield break;
	}

	public virtual void OnWindowInitialized(Window window) {

	}

	public virtual void OnWindowClosed() {

	}

	public virtual DialogCommandResult? HandleDialogCommand(DialogCommand command) {
		ICommand? targetCommand = command.Command;
		if (targetCommand is null) {
			return null;
		}

		DialogCommandResult result = new();

		if (command.IsEnabled && targetCommand.CanExecute(result)) {
			targetCommand.Execute(result);
		}

		return result;
	}

	public IDelegateCommand LoadedCommand => field ??= new DelegateCommand(Loaded);
	protected virtual void Loaded() {

	}
}

public abstract class DialogViewModelOk<T> : DialogViewModel<T> {
	protected DialogCommand ConfirmDialogCommand { get; }

	public DialogViewModelOk() => ConfirmDialogCommand = new DialogCommand(MessageBoxResult.OK, "OK", ConfirmCommand);

	protected override IEnumerable<DialogCommand> GetDialogCommands() {
		yield return ConfirmDialogCommand;
	}

	private DelegateCommand<DialogCommandResult>? confirmCommand;
	public IDelegateCommand ConfirmCommand => confirmCommand ??= new(Confirm);
	protected virtual void Confirm(DialogCommandResult result) {
		result.CloseWindow = true;
		result.DialogResultFlag = true;
		OnConfirmed();
	}

	protected virtual void OnConfirmed() {

	}
}

public abstract class DialogViewModelOkCancel<T> : DialogViewModel<T> {
	protected DialogCommand ConfirmDialogCommand { get; }
	protected DialogCommand CancelDialogCommand { get; }

	public DialogViewModelOkCancel() {
		ConfirmDialogCommand = new DialogCommand(MessageBoxResult.OK, "Confirm", ConfirmCommand) {
			IsPrimary = true,
		};
		CancelDialogCommand = new DialogCommand(MessageBoxResult.Cancel, "Cancel", CancelCommand);
	}

	protected override IEnumerable<DialogCommand> GetDialogCommands() {
		yield return ConfirmDialogCommand;
		yield return CancelDialogCommand;
	}

	private DelegateCommand<DialogCommandResult>? confirmCommand;
	public IDelegateCommand ConfirmCommand => confirmCommand ??= new(Confirm);
	protected virtual void Confirm(DialogCommandResult result) {
		if (Validate(out string message)) {
			if (OnConfirmed()) {
				result.CloseWindow = true;
				result.DialogResultFlag = true;
			} else {
				result.CloseWindow = false;
				result.DialogResultFlag = null;
			}
		} else {
			result.CloseWindow = false;
			result.DialogResultFlag = null;
			ShowErrorDialog(message);
		}
	}

	private DelegateCommand<DialogCommandResult>? cancelCommand;
	public IDelegateCommand CancelCommand => cancelCommand ??= new(Cancel);
	protected virtual void Cancel(DialogCommandResult result) {
		result.CloseWindow = true;
		result.DialogResultFlag = false;
	}

	protected virtual bool Validate(out string message) {
		message = string.Empty;
		return true;
	}

	protected virtual void ShowErrorDialog(string message) => MessageBoxService.ShowError(message);

	protected virtual bool OnConfirmed() => true;
}

public abstract class DialogViewModel : DialogViewModel<object>;
public abstract class DialogViewModelOk : DialogViewModelOk<object>;
public abstract class DialogViewModelOkCancel : DialogViewModelOkCancel<object>;
