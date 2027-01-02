using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Controls;
using System;
using System.Windows;
using System.Windows.Threading;

namespace SimpleFileExplorer.Framework.ViewModelServices;

public enum MessageResult {
	None = 0,
	OK = 1,
	Cancel = 2,
	Yes = 6,
	No = 7,
}

public enum MessageButton {
	OK = 0,
	OKCancel = 1,
	YesNoCancel = 3,
	YesNo = 4,
}

public enum MessageIcon {
	None = 0,
	Error = 16,
	Question = 32,
	Warning = 48,
	Information = 64,
}

public interface IMessageBoxService {
	MessageResult Show(string messageBoxText, string caption, MessageButton button, MessageIcon icon, MessageResult defaultResult);
}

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

/// <summary>
/// 纯 C# 主题化消息框服务（无 WPF <c>DependencyObject</c> 线程亲和性限制），自动解析宿主窗口作为 Owner。
/// </summary>
public class MessageBoxServiceEx : IMessageBoxServiceEx {
	private readonly Func<Window?>? ownerResolver;

	public string MessageTitle { get; set; }

	public MessageBoxServiceEx(Func<Window?>? ownerResolver = null) {
		this.ownerResolver = ownerResolver;
		MessageTitle = AppConfig.AppDisplayName;
	}

	public virtual MessageResult Show(string messageBoxText, string caption, MessageButton button, MessageIcon icon, MessageResult defaultResult) {
		Dispatcher? dispatcher = Application.Current?.Dispatcher;
		if (dispatcher is not null && !dispatcher.CheckAccess()) {
			return dispatcher.Invoke(() => ShowOnUIThread(messageBoxText, caption, button, icon, defaultResult));
		}
		return ShowOnUIThread(messageBoxText, caption, button, icon, defaultResult);
	}

	private MessageResult ShowOnUIThread(string messageBoxText, string caption, MessageButton button, MessageIcon icon, MessageResult defaultResult) {
		Window? owner = ownerResolver?.Invoke();
		MessageBoxResult rawResult = ThemedMessageBox.Show(
			owner: owner,
			messageBoxText: messageBoxText,
			caption: caption,
			button: ToMessageBoxButton(button),
			icon: ToMessageBoxImage(icon),
			defaultResult: ToMessageBoxResult(defaultResult)
		);
		return ToMessageResult(rawResult);
	}

	public void ShowInformation(string content) => _ = Show(content, MessageTitle, MessageButton.OK, MessageIcon.Information, MessageResult.OK);

	public void ShowWarning(string content) => _ = Show(content, MessageTitle, MessageButton.OK, MessageIcon.Warning, MessageResult.OK);

	public void ShowError(string content, Exception exception) {
		if (exception is null) {
			ShowError(content);
		} else {
			_ = Show(content + "\n" + exception.Message, MessageTitle, MessageButton.OK, MessageIcon.Error, MessageResult.OK);
		}
	}

	public void ShowError(string content) => _ = Show(content, MessageTitle, MessageButton.OK, MessageIcon.Error, MessageResult.OK);

	public bool ShowYesNoQuestion(string content) =>
		Show(content, MessageTitle, MessageButton.YesNo, MessageIcon.Question, MessageResult.No) == MessageResult.Yes;

	public bool ShowYesNoWarning(string content) =>
		Show(content, MessageTitle, MessageButton.YesNo, MessageIcon.Warning, MessageResult.No) == MessageResult.Yes;

	public bool ShowYesNoError(string content) =>
		Show(content, MessageTitle, MessageButton.YesNo, MessageIcon.Error, MessageResult.No) == MessageResult.Yes;

	public bool ShowOkCancelQuestion(string content) =>
		Show(content, MessageTitle, MessageButton.OKCancel, MessageIcon.Question, MessageResult.OK) == MessageResult.OK;

	public bool ShowOkCancelWarning(string content) =>
		Show(content, MessageTitle, MessageButton.OKCancel, MessageIcon.Warning, MessageResult.OK) == MessageResult.OK;

	public bool ShowOkCancelError(string content) =>
		Show(content, MessageTitle, MessageButton.OKCancel, MessageIcon.Error, MessageResult.OK) == MessageResult.OK;

	public MessageResult ShowYesNoCancelQuestion(string content) =>
		Show(content, MessageTitle, MessageButton.YesNoCancel, MessageIcon.Question, MessageResult.Cancel);

	public MessageResult ShowYesNoCancelWarning(string content) =>
		Show(content, MessageTitle, MessageButton.YesNoCancel, MessageIcon.Warning, MessageResult.Cancel);

	public MessageResult ShowYesNoCancelError(string content) =>
		Show(content, MessageTitle, MessageButton.YesNoCancel, MessageIcon.Error, MessageResult.Cancel);

	private static MessageBoxButton ToMessageBoxButton(MessageButton button) => button switch {
		MessageButton.OKCancel => MessageBoxButton.OKCancel,
		MessageButton.YesNoCancel => MessageBoxButton.YesNoCancel,
		MessageButton.YesNo => MessageBoxButton.YesNo,
		_ => MessageBoxButton.OK,
	};

	private static MessageBoxImage ToMessageBoxImage(MessageIcon icon) => icon switch {
		MessageIcon.Error => MessageBoxImage.Error,
		MessageIcon.Question => MessageBoxImage.Question,
		MessageIcon.Warning => MessageBoxImage.Warning,
		MessageIcon.Information => MessageBoxImage.Information,
		_ => MessageBoxImage.None,
	};

	private static MessageBoxResult ToMessageBoxResult(MessageResult result) => result switch {
		MessageResult.OK => MessageBoxResult.OK,
		MessageResult.Cancel => MessageBoxResult.Cancel,
		MessageResult.Yes => MessageBoxResult.Yes,
		MessageResult.No => MessageBoxResult.No,
		_ => MessageBoxResult.None,
	};

	private static MessageResult ToMessageResult(MessageBoxResult result) => result switch {
		MessageBoxResult.OK => MessageResult.OK,
		MessageBoxResult.Cancel => MessageResult.Cancel,
		MessageBoxResult.Yes => MessageResult.Yes,
		MessageBoxResult.No => MessageResult.No,
		_ => MessageResult.None,
	};
}
