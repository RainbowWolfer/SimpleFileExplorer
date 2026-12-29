using RW.Icons;
using SimpleFileExplorer.Framework.Configs;
using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SimpleFileExplorer.Framework.Controls;

/// <summary>
/// 跟随全局深浅色主题的统一对话框消息框门面（支持键盘 Y/N/Enter/Esc 快捷响应、全文复制与单元测试免弹窗拦截钩子）。
/// </summary>
public static class ThemedMessageBox {
	/// <summary>
	/// 供自动化单元测试注入的无界面拦截器；未设置时走真实主题窗口（无 Application 宿主时自动安全返回默认结果）。
	/// </summary>
	public static Func<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult, MessageBoxResult>? TestOverrideHandler { get; set; }

	public static MessageBoxResult Show(
		string messageBoxText,
		string? caption = null,
		MessageBoxButton button = MessageBoxButton.OK,
		MessageBoxImage icon = MessageBoxImage.None,
		MessageBoxResult defaultResult = MessageBoxResult.None
	) {
		return Show(owner: null, messageBoxText, caption, button, icon, defaultResult);
	}

	public static MessageBoxResult Show(
		Window? owner,
		string messageBoxText,
		string? caption = null,
		MessageBoxButton button = MessageBoxButton.OK,
		MessageBoxImage icon = MessageBoxImage.None,
		MessageBoxResult defaultResult = MessageBoxResult.None
	) {
		string safeText = messageBoxText ?? string.Empty;
		string safeCaption = string.IsNullOrWhiteSpace(caption) ? AppConfig.AppDisplayName : caption.Trim();
		MessageBoxResult resolvedDefault = ResolveDefaultResult(button, defaultResult);

		Func<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult, MessageBoxResult>? handler = TestOverrideHandler;
		if (handler is not null) {
			return handler(safeText, safeCaption, button, icon, resolvedDefault);
		}

		Application? app = Application.Current;
		if (app is null) {
			return resolvedDefault;
		}

		Dispatcher dispatcher = app.Dispatcher;
		if (!dispatcher.CheckAccess()) {
			return dispatcher.Invoke(() => ShowCoreOnUiThread(owner, safeText, safeCaption, button, icon, resolvedDefault));
		}

		return ShowCoreOnUiThread(owner, safeText, safeCaption, button, icon, resolvedDefault);
	}

	internal static MessageBoxResult ResolveDefaultResult(MessageBoxButton button, MessageBoxResult requestedDefault) {
		return button switch {
			MessageBoxButton.OK => MessageBoxResult.OK,
			MessageBoxButton.OKCancel => requestedDefault is MessageBoxResult.Cancel
				? MessageBoxResult.Cancel
				: MessageBoxResult.OK,
			MessageBoxButton.YesNo => requestedDefault is MessageBoxResult.No
				? MessageBoxResult.No
				: MessageBoxResult.Yes,
			MessageBoxButton.YesNoCancel => requestedDefault is MessageBoxResult.No or MessageBoxResult.Cancel
				? requestedDefault
				: MessageBoxResult.Yes,
			_ => MessageBoxResult.OK,
		};
	}

	internal static MessageBoxResult ResolveCancelOrCloseResult(MessageBoxButton button) {
		return button switch {
			MessageBoxButton.OK => MessageBoxResult.OK,
			MessageBoxButton.YesNo => MessageBoxResult.No,
			MessageBoxButton.OKCancel => MessageBoxResult.Cancel,
			MessageBoxButton.YesNoCancel => MessageBoxResult.Cancel,
			_ => MessageBoxResult.Cancel,
		};
	}

	private static MessageBoxResult ShowCoreOnUiThread(
		Window? owner,
		string text,
		string caption,
		MessageBoxButton button,
		MessageBoxImage icon,
		MessageBoxResult resolvedDefault
	) {
		Window? effectiveOwner = ResolveSafeOwner(owner);
		ThemedMessageBoxWindow dialog = new(text, caption, button, icon, resolvedDefault);
		if (effectiveOwner is not null) {
			dialog.Owner = effectiveOwner;
			dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
		} else {
			dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
		}

		_ = dialog.ShowDialog();
		return dialog.SelectedResult;
	}

	private static Window? ResolveSafeOwner(Window? candidate) {
		if (candidate is not null && candidate.IsLoaded && candidate.IsVisible) {
			return candidate;
		}

		Application? app = Application.Current;
		if (app is null) {
			return null;
		}

		foreach (Window win in app.Windows) {
			if (win.IsActive && win.IsLoaded && win.IsVisible) {
				return win;
			}
		}

		Window? main = app.MainWindow;
		if (main is not null && main.IsLoaded && main.IsVisible) {
			return main;
		}

		return null;
	}
}

public partial class ThemedMessageBoxWindow : WindowBase {
	private readonly MessageBoxButton buttonMode;
	private readonly string fullCopyPayload;
	private Button? initialFocusButton;
	private DispatcherTimer? copyFeedbackTimer;

	public MessageBoxResult SelectedResult { get; private set; }

	public ThemedMessageBoxWindow(
		string messageText,
		string caption,
		MessageBoxButton button,
		MessageBoxImage icon,
		MessageBoxResult resolvedDefault
	) {
		InitializeComponent();

		buttonMode = button;
		SelectedResult = ThemedMessageBox.ResolveCancelOrCloseResult(button);
		Title = caption;
		CaptionTextBlock.Text = caption;
		MessageTextBox.Text = messageText;
		fullCopyPayload = string.IsNullOrWhiteSpace(caption)
			? messageText
			: $"[{caption}]{Environment.NewLine}{messageText}";

		ConfigureSemanticIcon(icon);
		BuildActionButtons(button, icon, resolvedDefault);

		Loaded += ThemedMessageBoxWindow_Loaded;
		Closed += ThemedMessageBoxWindow_Closed;
	}

	private void ThemedMessageBoxWindow_Loaded(object sender, RoutedEventArgs e) {
		if (initialFocusButton is not null) {
			_ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => {
				_ = initialFocusButton.Focus();
				Keyboard.Focus(initialFocusButton);
			});
		}
	}

	private void ThemedMessageBoxWindow_Closed(object? sender, EventArgs e) {
		if (copyFeedbackTimer is not null) {
			copyFeedbackTimer.Stop();
			copyFeedbackTimer = null;
		}
	}

	private void ConfigureSemanticIcon(MessageBoxImage icon) {
		if (icon == MessageBoxImage.None) {
			SemanticIconContainer.Visibility = Visibility.Collapsed;
			return;
		}

		SemanticIconContainer.Visibility = Visibility.Visible;
		if (icon == MessageBoxImage.Error) {
			// MessageBoxImage.Hand / Stop / Error 同值 (16)
			SemanticIconView.Icon = IconNameEnum.ErrorCircle_Regular;
			SemanticIconView.SetResourceReference(ForegroundProperty, "Brush.Danger");
			SemanticIconContainer.SetResourceReference(Border.BorderBrushProperty, "Brush.Danger");
			SemanticIconContainer.Background = new SolidColorBrush(Color.FromArgb(30, 239, 68, 68));
		} else if (icon == MessageBoxImage.Warning) {
			// MessageBoxImage.Exclamation / Warning 同值 (48)
			SemanticIconView.Icon = IconNameEnum.Warning_Regular;
			SemanticIconView.SetResourceReference(ForegroundProperty, "Brush.Warning");
			SemanticIconContainer.SetResourceReference(Border.BorderBrushProperty, "Brush.Warning");
			SemanticIconContainer.Background = new SolidColorBrush(Color.FromArgb(30, 245, 158, 11));
		} else if (icon == MessageBoxImage.Question) {
			SemanticIconView.Icon = IconNameEnum.QuestionCircle_Regular;
			SemanticIconView.SetResourceReference(ForegroundProperty, "Brush.Accent.Text");
			SemanticIconContainer.SetResourceReference(Border.BorderBrushProperty, "Brush.Accent");
			SemanticIconContainer.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.Selected");
		} else {
			// MessageBoxImage.Asterisk / Information 同值 (64)
			SemanticIconView.Icon = IconNameEnum.Info_Regular;
			SemanticIconView.SetResourceReference(ForegroundProperty, "Brush.Accent.Text");
			SemanticIconContainer.SetResourceReference(Border.BorderBrushProperty, "Brush.Accent");
			SemanticIconContainer.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.Selected");
		}
	}

	private void BuildActionButtons(MessageBoxButton button, MessageBoxImage icon, MessageBoxResult defaultResult) {
		ButtonsHostPanel.Children.Clear();
		bool hasCautionTone = icon == MessageBoxImage.Warning || icon == MessageBoxImage.Error;

		switch (button) {
			case MessageBoxButton.OK:
				AddActionButton("确定", MessageBoxResult.OK, isPrimary: true, isCautionAffirmative: false, isCancel: true);
				break;

			case MessageBoxButton.OKCancel:
				AddActionButton(
					"确定",
					MessageBoxResult.OK,
					isPrimary: defaultResult == MessageBoxResult.OK,
					isCautionAffirmative: hasCautionTone && defaultResult != MessageBoxResult.OK,
					isCancel: false
				);
				AddActionButton(
					"取消",
					MessageBoxResult.Cancel,
					isPrimary: defaultResult == MessageBoxResult.Cancel,
					isCautionAffirmative: false,
					isCancel: true
				);
				break;

			case MessageBoxButton.YesNo:
				AddActionButton(
					"是",
					MessageBoxResult.Yes,
					isPrimary: defaultResult == MessageBoxResult.Yes,
					isCautionAffirmative: hasCautionTone && defaultResult != MessageBoxResult.Yes,
					isCancel: false
				);
				AddActionButton(
					"否",
					MessageBoxResult.No,
					isPrimary: defaultResult == MessageBoxResult.No,
					isCautionAffirmative: false,
					isCancel: true
				);
				break;

			case MessageBoxButton.YesNoCancel:
				AddActionButton(
					"是",
					MessageBoxResult.Yes,
					isPrimary: defaultResult == MessageBoxResult.Yes,
					isCautionAffirmative: hasCautionTone && defaultResult != MessageBoxResult.Yes,
					isCancel: false
				);
				AddActionButton(
					"否",
					MessageBoxResult.No,
					isPrimary: defaultResult == MessageBoxResult.No,
					isCautionAffirmative: false,
					isCancel: false
				);
				AddActionButton(
					"取消",
					MessageBoxResult.Cancel,
					isPrimary: defaultResult == MessageBoxResult.Cancel,
					isCautionAffirmative: false,
					isCancel: true
				);
				break;
		}
	}

	private void AddActionButton(
		string label,
		MessageBoxResult result,
		bool isPrimary,
		bool isCautionAffirmative,
		bool isCancel
	) {
		Button btn = new() {
			MinWidth = 76.0,
			Height = 28.0,
			Padding = new Thickness(14, 0, 14, 0),
			Margin = new Thickness(ButtonsHostPanel.Children.Count > 0 ? 8.0 : 0.0, 0, 0, 0),
			Content = new TextBlock {
				Text = label,
				FontSize = 12.0,
				TextWrapping = TextWrapping.NoWrap,
				VerticalAlignment = VerticalAlignment.Center,
			},
			IsDefault = isPrimary,
			IsCancel = isCancel,
			Focusable = true,
			IsTabStop = true,
		};

		btn.SetResourceReference(
			StyleProperty,
			isPrimary ? "DialogPrimaryButtonStyle" : "DialogActionButtonStyle"
		);

		if (isCautionAffirmative && !isPrimary) {
			btn.SetResourceReference(BorderBrushProperty, "Brush.Warning");
		}

		btn.Click += (_, _) => CommitResultAndClose(result);
		_ = ButtonsHostPanel.Children.Add(btn);

		if (isPrimary || initialFocusButton is null) {
			initialFocusButton = btn;
		}
	}

	private void CommitResultAndClose(MessageBoxResult result) {
		SelectedResult = result;
		try {
			DialogResult = result is MessageBoxResult.OK or MessageBoxResult.Yes;
		} catch (InvalidOperationException) {
			Close();
		}
	}

	private void TitleCloseButton_Click(object sender, RoutedEventArgs e) {
		CommitResultAndClose(ThemedMessageBox.ResolveCancelOrCloseResult(buttonMode));
	}

	private void CopyContentButton_Click(object sender, RoutedEventArgs e) {
		CopyFullMessageToClipboard();
	}

	private void CopyFullMessageToClipboard() {
		try {
			Clipboard.SetText(fullCopyPayload);
			CopyButtonIcon.Icon = IconNameEnum.Checkmark_Regular;
			CopyButtonLabel.Text = "已复制";

			copyFeedbackTimer?.Stop();
			copyFeedbackTimer = new DispatcherTimer {
				Interval = TimeSpan.FromMilliseconds(1200),
			};
			copyFeedbackTimer.Tick += (_, _) => {
				copyFeedbackTimer?.Stop();
				CopyButtonIcon.Icon = IconNameEnum.Copy_Regular;
				CopyButtonLabel.Text = "复制";
			};
			copyFeedbackTimer.Start();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private void ThemedMessageBoxWindow_PreviewKeyDown(object sender, KeyEventArgs e) {
		ModifierKeys mods = Keyboard.Modifiers;
		Key key = e.Key == Key.System ? e.SystemKey : e.Key;

		if (key == Key.Escape && mods == ModifierKeys.None) {
			CommitResultAndClose(ThemedMessageBox.ResolveCancelOrCloseResult(buttonMode));
			e.Handled = true;
			return;
		}

		if (key == Key.C && mods == ModifierKeys.Control) {
			if (MessageTextBox.SelectionLength == 0) {
				CopyFullMessageToClipboard();
				e.Handled = true;
			}
			return;
		}

		if (buttonMode is MessageBoxButton.YesNo or MessageBoxButton.YesNoCancel
			&& (mods == ModifierKeys.None || mods == ModifierKeys.Alt)) {
			if (key == Key.Y) {
				CommitResultAndClose(MessageBoxResult.Yes);
				e.Handled = true;
				return;
			}
			if (key == Key.N) {
				CommitResultAndClose(MessageBoxResult.No);
				e.Handled = true;
				return;
			}
		}
	}
}
