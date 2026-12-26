using DevExpress.Mvvm.UI;
using SimpleFileExplorer.Framework.Controls;
using SimpleFileExplorer.Framework.ViewModels;
using ViewHelper = RW.Common.WPF.Helpers.ViewHelper;

namespace SimpleFileExplorer.Framework.ViewModelServices;

public interface ICurrentDialogService {
	void SubmitDialogCommand(DialogCommand command);
}

public class CurrentDialogService : ServiceBase, ICurrentDialogService {
	public void SubmitDialogCommand(DialogCommand command) {
		if (ViewHelper.FindVisualParent<DialogWindowWrapper>(AssociatedObject) is { } target) {
			target.ExecuteCommand(command);
		}
	}
}