using SimpleFileExplorer.Framework.Mvvm;
using Microsoft.Win32;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Strings;
using System.IO;
using System.Windows.Controls;

namespace SimpleFileExplorer.Views.Dialogs;

public partial class QuickToolEditDialog : UserControl {
	public QuickToolEditDialog() {
		InitializeComponent();
		DataContext = new QuickToolEditDialogViewModel();
	}
}

internal sealed record QuickToolEditDialogParameter(
	CustomQuickToolModel? ExistingTool = null
) {
	public CustomQuickToolModel? ResultTool { get; set; }
}

internal sealed class QuickToolEditDialogViewModel : DialogViewModelOkCancel<QuickToolEditDialogParameter> {
	public string ToolName { get; set => SetProperty(ref field, value ?? string.Empty, nameof(ToolName)); } = string.Empty;

	public string ExecutablePath { get; set => SetProperty(ref field, value ?? string.Empty, nameof(ExecutablePath)); } = string.Empty;

	public string ArgumentsTemplate { get; set => SetProperty(ref field, value ?? "\"{dir}\"", nameof(ArgumentsTemplate)); } = "\"{dir}\"";

	public IDelegateCommand BrowseExecutableCommand => field ??= new DelegateCommand(() => {
		OpenFileDialog dlg = new() {
			Title = AppStrings.QuickTool_BrowseTitle,
			Filter = AppStrings.Settings_Vm_ExeFilter,
			CheckFileExists = true,
			RestoreDirectory = true,
		};
		bool? accepted = dlg.ShowDialog();
		SimpleFileExplorer.Framework.FileOperations.ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
		if (accepted == true && !string.IsNullOrWhiteSpace(dlg.FileName)) {
			ExecutablePath = dlg.FileName;
			if (string.IsNullOrWhiteSpace(ToolName)) {
				ToolName = Path.GetFileNameWithoutExtension(dlg.FileName);
			}
		}
	});

	public QuickToolEditDialogViewModel() {
		DialogTitle = AppStrings.QuickTool_AddTitle;
		ConfirmDialogCommand.Content = AppStrings.Common_Ok;
		CancelDialogCommand.Content = AppStrings.Common_Cancel;
		ArgumentsTemplate = "\"{dir}\"";
	}

	protected override void OnInitialized() {
		if (Parameter?.ExistingTool is CustomQuickToolModel existing) {
			DialogTitle = AppStrings.QuickTool_EditTitle;
			ToolName = existing.Name;
			ExecutablePath = existing.ExecutablePath;
			ArgumentsTemplate = existing.ArgumentsTemplate;
		} else {
			DialogTitle = AppStrings.QuickTool_AddTitle;
			ArgumentsTemplate = "\"{dir}\"";
		}
	}

	protected override bool Validate(out string message) {
		if (string.IsNullOrWhiteSpace(ToolName)) {
			message = AppStrings.QuickTool_ErrEmptyName;
			return false;
		}
		if (string.IsNullOrWhiteSpace(ExecutablePath)) {
			message = AppStrings.QuickTool_ErrEmptyPath;
			return false;
		}
		message = string.Empty;
		return true;
	}

	protected override bool OnConfirmed() {
		Parameter?.ResultTool = new CustomQuickToolModel {
			Name = ToolName.Trim(),
			ExecutablePath = ExecutablePath.Trim(),
			ArgumentsTemplate = ArgumentsTemplate.Trim(),
		};
		return true;
	}
}
