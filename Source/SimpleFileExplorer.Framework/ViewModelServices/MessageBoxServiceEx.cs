using DevExpress.Mvvm;
using DevExpress.Mvvm.UI;
using SimpleFileExplorer.Framework.Configs;
using System;
using System.Windows;

namespace SimpleFileExplorer.Framework.ViewModelServices;

public interface IMessageBoxServiceEx : IMessageBoxService {
	void ShowInformation(string content);
	void ShowWarning(string content);
	void ShowError(string content);
	void ShowError(string content, Exception exception);
	bool ShowYesNoQuestion(string content);
	bool ShowYesNoWarning(string content);
	bool ShowYesNoError(string content);
	bool ShowOkCancelQuestion(string content);
	bool ShowOkCancelWarning(string content);
	bool ShowOkCancelError(string content);
	MessageResult ShowYesNoCancelQuestion(string content);
	MessageResult ShowYesNoCancelWarning(string content);
	MessageResult ShowYesNoCancelError(string content);
}

public class MessageBoxServiceEx : ServiceBase, IMessageBoxServiceEx {
	protected readonly Guid id = Guid.NewGuid();

	public string MessageTitle { get; set; } = string.Empty;

	public MessageBoxServiceEx() {
		MessageTitle = AppConfig.AppDisplayName;
	}

	public virtual MessageResult Show(string messageBoxText, string caption, MessageButton button, MessageIcon icon, MessageResult defaultResult) {
		Window window = Window.GetWindow(AssociatedObject);
		if (window == null) {
			return MessageBox.Show(
				messageBoxText: messageBoxText,
				caption: caption,
				button: button.ToMessageBoxButton(),
				icon: icon.ToMessageBoxImage(),
				defaultResult: defaultResult.ToMessageBoxResult()
			).ToMessageResult();
		} else {
			return MessageBox.Show(
				owner: window,
				messageBoxText: messageBoxText,
				caption: caption,
				button: button.ToMessageBoxButton(),
				icon: icon.ToMessageBoxImage(),
				defaultResult: defaultResult.ToMessageBoxResult()
			).ToMessageResult();
		}
	}

	public void ShowInformation(string content) {
		_ = this.ShowMessage(content, MessageTitle, MessageButton.OK, MessageIcon.Information, MessageResult.OK);
	}

	public void ShowWarning(string content) {
		_ = this.ShowMessage(content, MessageTitle, MessageButton.OK, MessageIcon.Warning, MessageResult.OK);
	}

	public void ShowError(string content, Exception exception) {
		if (exception is null) {
			ShowError(content);
		} else {
			_ = this.ShowMessage(content + "\n" + exception.Message, MessageTitle, MessageButton.OK, MessageIcon.Error, MessageResult.OK);
		}
	}

	public void ShowError(string content) {
		_ = this.ShowMessage(content, MessageTitle, MessageButton.OK, MessageIcon.Error, MessageResult.OK);
	}

	public bool ShowYesNoQuestion(string content) {
		MessageResult result = this.ShowMessage(content, MessageTitle, MessageButton.YesNo, MessageIcon.Question, MessageResult.No);
		return result == MessageResult.Yes;
	}

	public bool ShowYesNoWarning(string content) {
		MessageResult result = this.ShowMessage(content, MessageTitle, MessageButton.YesNo, MessageIcon.Warning, MessageResult.No);
		return result == MessageResult.Yes;
	}

	public bool ShowYesNoError(string content) {
		MessageResult result = this.ShowMessage(content, MessageTitle, MessageButton.YesNo, MessageIcon.Error, MessageResult.No);
		return result == MessageResult.Yes;
	}

	public bool ShowOkCancelQuestion(string content) {
		MessageResult result = this.ShowMessage(content, MessageTitle, MessageButton.OKCancel, MessageIcon.Question, MessageResult.OK);
		return result == MessageResult.OK;
	}

	public bool ShowOkCancelWarning(string content) {
		MessageResult result = this.ShowMessage(content, MessageTitle, MessageButton.OKCancel, MessageIcon.Warning, MessageResult.OK);
		return result == MessageResult.OK;
	}

	public bool ShowOkCancelError(string content) {
		MessageResult result = this.ShowMessage(content, MessageTitle, MessageButton.OKCancel, MessageIcon.Error, MessageResult.OK);
		return result == MessageResult.OK;
	}

	public MessageResult ShowYesNoCancelQuestion(string content) {
		return this.ShowMessage(content, MessageTitle, MessageButton.YesNoCancel, MessageIcon.Question, MessageResult.Cancel);
	}

	public MessageResult ShowYesNoCancelWarning(string content) {
		return this.ShowMessage(content, MessageTitle, MessageButton.YesNoCancel, MessageIcon.Warning, MessageResult.Cancel);
	}

	public MessageResult ShowYesNoCancelError(string content) {
		return this.ShowMessage(content, MessageTitle, MessageButton.YesNoCancel, MessageIcon.Error, MessageResult.Cancel);
	}

}