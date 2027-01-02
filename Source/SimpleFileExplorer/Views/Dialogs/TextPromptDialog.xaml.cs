using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Strings;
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
	string? ConfirmButtonText = null
) {
	public string? ResultText { get; set; }
}

internal sealed class TextPromptDialogViewModel : DialogViewModelOkCancel<TextPromptDialogParameter> {
	public string PromptLabel { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(PromptLabel)); } = string.Empty;

	public string InputValue { get; set => SetProperty(ref field, value ?? string.Empty, nameof(InputValue)); } = string.Empty;

	public TextPromptDialogViewModel() {
		DialogTitle = AppStrings.TextPrompt_DefaultTitle;
		ConfirmDialogCommand.Content = AppStrings.Common_Ok;
		CancelDialogCommand.Content = AppStrings.Common_Cancel;
	}

	protected override void OnInitialized() {
		if (Parameter is null) {
			return;
		}
		DialogTitle = Parameter.DialogTitle;
		PromptLabel = Parameter.PromptLabel;
		InputValue = Parameter.InitialText;
		ConfirmDialogCommand.Content = string.IsNullOrEmpty(Parameter.ConfirmButtonText)
			? AppStrings.Common_Ok
			: Parameter.ConfirmButtonText;
	}

	protected override bool Validate(out string message) {
		if (string.IsNullOrWhiteSpace(InputValue)) {
			message = AppStrings.TextPrompt_ErrEmpty;
			return false;
		}
		message = string.Empty;
		return true;
	}

	protected override bool OnConfirmed() {
		Parameter?.ResultText = InputValue.Trim();
		return true;
	}
}
