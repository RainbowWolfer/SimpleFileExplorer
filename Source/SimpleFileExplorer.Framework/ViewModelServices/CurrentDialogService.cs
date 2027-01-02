using SimpleFileExplorer.Framework.Controls;
using SimpleFileExplorer.Framework.ViewModels;
using System;

namespace SimpleFileExplorer.Framework.ViewModelServices;

public interface ICurrentDialogService {
	void SubmitDialogCommand(DialogCommand command);
}

public sealed class CurrentDialogService(Func<DialogWindowWrapper?> wrapperResolver) : ICurrentDialogService {
	public void SubmitDialogCommand(DialogCommand command) => wrapperResolver()?.ExecuteCommand(command);
}
