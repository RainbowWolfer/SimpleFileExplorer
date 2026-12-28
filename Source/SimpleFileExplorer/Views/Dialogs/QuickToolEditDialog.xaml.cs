using DevExpress.Mvvm;
using Microsoft.Win32;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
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
	public string ToolName {
		get => GetProperty(() => ToolName) ?? string.Empty;
		set => SetProperty(() => ToolName, value);
	}

	public string ExecutablePath {
		get => GetProperty(() => ExecutablePath) ?? string.Empty;
		set => SetProperty(() => ExecutablePath, value);
	}

	public string ArgumentsTemplate {
		get => GetProperty(() => ArgumentsTemplate) ?? "\"{dir}\"";
		set => SetProperty(() => ArgumentsTemplate, value);
	}

	public IDelegateCommand BrowseExecutableCommand => field ??= new DelegateCommand(() => {
		OpenFileDialog dlg = new() {
			Title = "选择外部工具程序",
			Filter = "可执行程序 (*.exe;*.cmd;*.bat)|*.exe;*.cmd;*.bat|所有文件 (*.*)|*.*",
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
		DialogTitle = "添加快捷外部工具";
		ConfirmDialogCommand.Content = "确定";
		CancelDialogCommand.Content = "取消";
		ArgumentsTemplate = "\"{dir}\"";
	}

	protected override void OnInitialized() {
		if (Parameter?.ExistingTool is CustomQuickToolModel existing) {
			DialogTitle = "编辑快捷外部工具";
			ToolName = existing.Name;
			ExecutablePath = existing.ExecutablePath;
			ArgumentsTemplate = existing.ArgumentsTemplate;
		} else {
			DialogTitle = "添加快捷外部工具";
			ArgumentsTemplate = "\"{dir}\"";
		}
	}

	protected override bool Validate(out string message) {
		if (string.IsNullOrWhiteSpace(ToolName)) {
			message = "请填写工具显示名称。";
			return false;
		}
		if (string.IsNullOrWhiteSpace(ExecutablePath)) {
			message = "请选择或填写可执行程序路径。";
			return false;
		}
		message = string.Empty;
		return true;
	}

	protected override bool OnConfirmed() {
		if (Parameter is not null) {
			Parameter.ResultTool = new CustomQuickToolModel {
				Name = ToolName.Trim(),
				ExecutablePath = ExecutablePath.Trim(),
				ArgumentsTemplate = ArgumentsTemplate.Trim(),
			};
		}
		return true;
	}
}
