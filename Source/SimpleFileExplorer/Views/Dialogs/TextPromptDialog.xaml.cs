using SimpleFileExplorer.Framework.ViewModels;
using System.Windows.Controls;

namespace SimpleFileExplorer.Views.Dialogs;

public partial class TextPromptDialog : UserControl {
	public TextPromptDialog() {
		InitializeComponent();
		DataContext = new TextPromptDialogViewModel();
		Loaded += (_, _) => {
			_ = InputTextBox.Focus();
			InputTextBox.SelectAll();
		};
	}
}

internal sealed record TextPromptDialogParameter(
	string DialogTitle,
	string PromptLabel,
	string InitialText = "",
	string ConfirmButtonText = "确定"
) {
	public string? ResultText { get; set; }
}

internal sealed class TextPromptDialogViewModel : DialogViewModelOkCancel<TextPromptDialogParameter> {
	public string PromptLabel {
		get => GetProperty(() => PromptLabel) ?? string.Empty;
		private set => SetProperty(() => PromptLabel, value);
	}

	public string InputValue {
		get => GetProperty(() => InputValue) ?? string.Empty;
		set => SetProperty(() => InputValue, value);
	}

	public TextPromptDialogViewModel() {
		DialogTitle = "输入名称";
		ConfirmDialogCommand.Content = "确定";
		CancelDialogCommand.Content = "取消";
	}

	protected override void OnInitialized() {
		if (Parameter is null) {
			return;
		}
		DialogTitle = Parameter.DialogTitle;
		PromptLabel = Parameter.PromptLabel;
		InputValue = Parameter.InitialText;
		ConfirmDialogCommand.Content = Parameter.ConfirmButtonText;
	}

	protected override bool Validate(out string message) {
		if (string.IsNullOrWhiteSpace(InputValue)) {
			message = "输入内容不能为空。";
			return false;
		}
		message = string.Empty;
		return true;
	}

	protected override bool OnConfirmed() {
		if (Parameter is not null) {
			Parameter.ResultText = InputValue.Trim();
		}
		return true;
	}
}
