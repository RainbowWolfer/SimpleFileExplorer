using RW.Icons;
using SimpleFileExplorer.Strings;
using System;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;

namespace SimpleFileExplorer.Framework.Controls;

/// <summary>
/// 全局统一深浅色主题 TextBox / PasswordBox 右键菜单管理器：
/// 1. 拦截并替代 WPF 内置未主题化的白色 Aero EditorContextMenu，复用全局 ContextMenu / MenuItem 样式与 RW.Icons；
/// 2. 自动区分可编辑态（撤销/重做/剪切/复制/粘贴/删除/全选）与只读预览态（复制/全选）；
/// 3. 维护 <see cref="IsContextMenuOpenProperty"/> 与关闭回调，防止地址栏、原位重命名框在打开右键菜单瞬间因临时失焦误退编辑态。
/// </summary>
public static class TextBoxContextMenuManager {
	private static readonly object ManagedMenuTag = new();
	private static int initializedFlag;

	private sealed record PasteAndSubmitRegistration(string Title, Action<string> Callback);

	public static readonly DependencyProperty IsContextMenuOpenProperty = DependencyProperty.RegisterAttached(
		"IsContextMenuOpen",
		typeof(bool),
		typeof(TextBoxContextMenuManager),
		new PropertyMetadata(false)
	);

	private static readonly DependencyProperty PasteAndSubmitRegistrationProperty = DependencyProperty.RegisterAttached(
		"PasteAndSubmitRegistration",
		typeof(PasteAndSubmitRegistration),
		typeof(TextBoxContextMenuManager),
		new PropertyMetadata(null)
	);

	private static readonly DependencyProperty ContextMenuClosedCallbackProperty = DependencyProperty.RegisterAttached(
		"ContextMenuClosedCallback",
		typeof(Action<bool>),
		typeof(TextBoxContextMenuManager),
		new PropertyMetadata(null)
	);

	public static bool GetIsContextMenuOpen(DependencyObject element) => element is not null && (bool)element.GetValue(IsContextMenuOpenProperty);

	private static void SetIsContextMenuOpen(DependencyObject element, bool value) => element?.SetValue(IsContextMenuOpenProperty, value);

	public static void AttachPasteAndSubmitHandler(TextBox textBox, Action<string> onPasteAndSubmit, string? title = null) {
		if (textBox is null || onPasteAndSubmit is null) {
			return;
		}
		EnsureInitialized();
		EnsureManagedContextMenuAssigned(textBox);
		textBox.SetValue(PasteAndSubmitRegistrationProperty, new PasteAndSubmitRegistration(title ?? AppStrings.TextBoxMenu_PasteAndGo, onPasteAndSubmit));
	}

	public static void AttachContextMenuClosedCallback(FrameworkElement element, Action<bool> onClosed) {
		if (element is null) {
			return;
		}
		EnsureInitialized();
		EnsureManagedContextMenuAssigned(element);
		element.SetValue(ContextMenuClosedCallbackProperty, onClosed);
	}

	public static void EnsureInitialized() {
		if (Interlocked.CompareExchange(ref initializedFlag, 1, 0) != 0) {
			return;
		}

		EventManager.RegisterClassHandler(typeof(TextBoxBase), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnTargetElementLoaded));
		EventManager.RegisterClassHandler(typeof(TextBoxBase), UIElement.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnTargetGotKeyboardFocus));
		EventManager.RegisterClassHandler(typeof(TextBoxBase), UIElement.PreviewMouseRightButtonDownEvent, new MouseButtonEventHandler(OnTargetPreviewMouseRightButtonDown));
		EventManager.RegisterClassHandler(typeof(TextBoxBase), FrameworkElement.ContextMenuOpeningEvent, new ContextMenuEventHandler(OnTargetContextMenuOpening));

		EventManager.RegisterClassHandler(typeof(PasswordBox), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnTargetElementLoaded));
		EventManager.RegisterClassHandler(typeof(PasswordBox), UIElement.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnTargetGotKeyboardFocus));
		EventManager.RegisterClassHandler(typeof(PasswordBox), UIElement.PreviewMouseRightButtonDownEvent, new MouseButtonEventHandler(OnTargetPreviewMouseRightButtonDown));
		EventManager.RegisterClassHandler(typeof(PasswordBox), FrameworkElement.ContextMenuOpeningEvent, new ContextMenuEventHandler(OnTargetContextMenuOpening));
	}

	private static void OnTargetElementLoaded(object sender, RoutedEventArgs e) {
		if (sender is FrameworkElement fe) {
			EnsureManagedContextMenuAssigned(fe);
		}
	}

	private static void OnTargetGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) {
		if (sender is FrameworkElement fe) {
			EnsureManagedContextMenuAssigned(fe);
		}
	}

	private static void OnTargetPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e) {
		if (sender is FrameworkElement fe) {
			EnsureManagedContextMenuAssigned(fe);
		}
	}

	private static void EnsureManagedContextMenuAssigned(FrameworkElement fe) {
		if (fe.ContextMenu is not null) {
			return;
		}
		// 仅当调用方未显式把 ContextMenu 置为 null 禁用菜单时才自动注入受管主题菜单
		if (fe.ReadLocalValue(FrameworkElement.ContextMenuProperty) != DependencyProperty.UnsetValue) {
			return;
		}

		fe.ContextMenu = new ContextMenu {
			Tag = ManagedMenuTag,
		};
	}

	private static bool IsManagedContextMenu(ContextMenu? menu) => menu is not null && ReferenceEquals(menu.Tag, ManagedMenuTag);

	private static void OnTargetContextMenuOpening(object sender, ContextMenuEventArgs e) {
		if (sender is not FrameworkElement fe) {
			return;
		}

		EnsureManagedContextMenuAssigned(fe);
		ContextMenu? menu = fe.ContextMenu;
		if (!IsManagedContextMenu(menu) || menu is null) {
			return;
		}

		bool actionExecuted = false;
		void MarkExecuted() => actionExecuted = true;

		if (fe is TextBox textBox) {
			PopulateTextBoxMenuItems(menu, textBox, MarkExecuted);
		} else if (fe is RichTextBox richTextBox) {
			PopulateRichTextBoxMenuItems(menu, richTextBox, MarkExecuted);
		} else if (fe is PasswordBox passwordBox) {
			PopulatePasswordBoxMenuItems(menu, passwordBox, MarkExecuted);
		} else {
			return;
		}

		if (menu.Items.Count == 0) {
			e.Handled = true;
			return;
		}

		bool previousInactiveSelection = false;
		if (fe is TextBoxBase tbb) {
			previousInactiveSelection = tbb.IsInactiveSelectionHighlightEnabled;
			tbb.IsInactiveSelectionHighlightEnabled = true;
		}

		SetIsContextMenuOpen(fe, true);

		RoutedEventHandler? closedHandler = null;
		closedHandler = (_, _) => {
			menu.Closed -= closedHandler;
			if (fe is TextBoxBase tbRestore) {
				tbRestore.IsInactiveSelectionHighlightEnabled = previousInactiveSelection;
			}
			SetIsContextMenuOpen(fe, false);
			if (fe.GetValue(ContextMenuClosedCallbackProperty) is Action<bool> callback) {
				callback.Invoke(actionExecuted);
			}
		};
		menu.Closed += closedHandler;

		_ = fe.Dispatcher.BeginInvoke(() => {
			if (!menu.IsOpen && GetIsContextMenuOpen(fe)) {
				menu.Closed -= closedHandler;
				if (fe is TextBoxBase tbCleanup) {
					tbCleanup.IsInactiveSelectionHighlightEnabled = previousInactiveSelection;
				}
				SetIsContextMenuOpen(fe, false);
			}
		}, System.Windows.Threading.DispatcherPriority.Background);
	}

	public static void PopulateTextBoxMenuItems(ContextMenu menu, TextBox textBox, Action? onItemExecuted = null) {
		if (menu is null || textBox is null) {
			return;
		}

		menu.Items.Clear();
		bool hasSelection = textBox.SelectionLength > 0;
		bool hasText = !string.IsNullOrEmpty(textBox.Text);
		string? clipboardSingleLine = TryReadClipboardText(singleLineTrimmed: true);
		bool hasClipboardText = TryHasClipboardText();

		if (textBox.IsReadOnly) {
			_ = menu.Items.Add(CreateMenuItem(
				AppStrings.Common_Copy,
				"Ctrl+C",
				IconNameEnum.Copy_Regular,
				isEnabled: hasSelection,
				() => {
					onItemExecuted?.Invoke();
					FocusControl(textBox);
					textBox.Copy();
				}
			));
			_ = menu.Items.Add(CreateMenuItem(
				AppStrings.Common_SelectAll,
				"Ctrl+A",
				IconNameEnum.SelectAllOn_Regular,
				isEnabled: hasText,
				() => {
					onItemExecuted?.Invoke();
					FocusControl(textBox);
					textBox.SelectAll();
				}
			));
			return;
		}

		if (textBox.GetValue(PasteAndSubmitRegistrationProperty) is PasteAndSubmitRegistration pasteAndSubmit) {
			string capturedTarget = clipboardSingleLine ?? string.Empty;
			_ = menu.Items.Add(CreateMenuItem(
				pasteAndSubmit.Title,
				null,
				IconNameEnum.FolderArrowRight_Regular,
				isEnabled: !string.IsNullOrWhiteSpace(capturedTarget) && textBox.IsEnabled,
				() => {
					onItemExecuted?.Invoke();
					string? latest = TryReadClipboardText(singleLineTrimmed: true);
					string finalText = !string.IsNullOrWhiteSpace(latest) ? latest : capturedTarget;
					if (!string.IsNullOrWhiteSpace(finalText)) {
						pasteAndSubmit.Callback.Invoke(finalText);
					}
				}
			));
			_ = menu.Items.Add(new Separator());
		}

		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Common_Undo,
			"Ctrl+Z",
			IconNameEnum.ArrowUndo_Regular,
			isEnabled: textBox.CanUndo && textBox.IsEnabled,
			() => {
				onItemExecuted?.Invoke();
				FocusControl(textBox);
				_ = textBox.Undo();
			}
		));
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Common_Redo,
			"Ctrl+Y",
			IconNameEnum.ArrowRedo_Regular,
			isEnabled: textBox.CanRedo && textBox.IsEnabled,
			() => {
				onItemExecuted?.Invoke();
				FocusControl(textBox);
				_ = textBox.Redo();
			}
		));

		_ = menu.Items.Add(new Separator());

		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Common_Cut,
			"Ctrl+X",
			IconNameEnum.Cut_Regular,
			isEnabled: hasSelection && textBox.IsEnabled,
			() => {
				onItemExecuted?.Invoke();
				FocusControl(textBox);
				textBox.Cut();
			}
		));
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Common_Copy,
			"Ctrl+C",
			IconNameEnum.Copy_Regular,
			isEnabled: hasSelection,
			() => {
				onItemExecuted?.Invoke();
				FocusControl(textBox);
				textBox.Copy();
			}
		));
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Common_Paste,
			"Ctrl+V",
			IconNameEnum.ClipboardPaste_Regular,
			isEnabled: hasClipboardText && textBox.IsEnabled,
			() => {
				onItemExecuted?.Invoke();
				FocusControl(textBox);
				textBox.Paste();
			}
		));
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Common_Delete,
			"Delete",
			IconNameEnum.Delete_Regular,
			isEnabled: hasSelection && textBox.IsEnabled,
			() => {
				onItemExecuted?.Invoke();
				FocusControl(textBox);
				if (EditingCommands.Delete.CanExecute(null, textBox)) {
					EditingCommands.Delete.Execute(null, textBox);
				} else {
					textBox.SelectedText = string.Empty;
				}
			}
		));

		_ = menu.Items.Add(new Separator());

		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Common_SelectAll,
			"Ctrl+A",
			IconNameEnum.SelectAllOn_Regular,
			isEnabled: hasText,
			() => {
				onItemExecuted?.Invoke();
				FocusControl(textBox);
				textBox.SelectAll();
			}
		));
	}

	private static void PopulateRichTextBoxMenuItems(ContextMenu menu, RichTextBox richTextBox, Action? onItemExecuted) {
		menu.Items.Clear();
		bool hasSelection = !richTextBox.Selection.IsEmpty;
		bool hasClipboardText = TryHasClipboardText();

		if (!richTextBox.IsReadOnly) {
			_ = menu.Items.Add(CreateMenuItem(AppStrings.Common_Undo, "Ctrl+Z", IconNameEnum.ArrowUndo_Regular, richTextBox.CanUndo, () => {
				onItemExecuted?.Invoke();
				FocusControl(richTextBox);
				_ = richTextBox.Undo();
			}));
			_ = menu.Items.Add(CreateMenuItem(AppStrings.Common_Redo, "Ctrl+Y", IconNameEnum.ArrowRedo_Regular, richTextBox.CanRedo, () => {
				onItemExecuted?.Invoke();
				FocusControl(richTextBox);
				_ = richTextBox.Redo();
			}));
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateMenuItem(AppStrings.Common_Cut, "Ctrl+X", IconNameEnum.Cut_Regular, hasSelection, () => {
				onItemExecuted?.Invoke();
				FocusControl(richTextBox);
				richTextBox.Cut();
			}));
		}

		_ = menu.Items.Add(CreateMenuItem(AppStrings.Common_Copy, "Ctrl+C", IconNameEnum.Copy_Regular, hasSelection, () => {
			onItemExecuted?.Invoke();
			FocusControl(richTextBox);
			richTextBox.Copy();
		}));

		if (!richTextBox.IsReadOnly) {
			_ = menu.Items.Add(CreateMenuItem(AppStrings.Common_Paste, "Ctrl+V", IconNameEnum.ClipboardPaste_Regular, hasClipboardText, () => {
				onItemExecuted?.Invoke();
				FocusControl(richTextBox);
				richTextBox.Paste();
			}));
			_ = menu.Items.Add(new Separator());
		}

		_ = menu.Items.Add(CreateMenuItem(AppStrings.Common_SelectAll, "Ctrl+A", IconNameEnum.SelectAllOn_Regular, true, () => {
			onItemExecuted?.Invoke();
			FocusControl(richTextBox);
			richTextBox.SelectAll();
		}));
	}

	private static void PopulatePasswordBoxMenuItems(ContextMenu menu, PasswordBox passwordBox, Action? onItemExecuted) {
		menu.Items.Clear();
		bool hasClipboardText = TryHasClipboardText();
		bool hasPassword = passwordBox.SecurePassword.Length > 0;

		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Common_Paste,
			"Ctrl+V",
			IconNameEnum.ClipboardPaste_Regular,
			isEnabled: hasClipboardText && passwordBox.IsEnabled,
			() => {
				onItemExecuted?.Invoke();
				FocusControl(passwordBox);
				passwordBox.Paste();
			}
		));
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Common_SelectAll,
			"Ctrl+A",
			IconNameEnum.SelectAllOn_Regular,
			isEnabled: hasPassword,
			() => {
				onItemExecuted?.Invoke();
				FocusControl(passwordBox);
				passwordBox.SelectAll();
			}
		));
	}

	public static MenuItem CreateMenuItem(
		string title,
		string? gestureText,
		IconNameEnum icon,
		bool isEnabled,
		Action onClick
	) {
		MenuItem item = new() {
			Header = new TextBlock {
				Text = title,
				FontSize = 12.0,
			},
			InputGestureText = gestureText ?? string.Empty,
			Icon = new IconView {
				Icon = icon,
				FontSize = 16.0,
			},
			IsEnabled = isEnabled,
		};
		item.Click += (_, _) => onClick();
		return item;
	}

	public static string? TryReadClipboardText(bool singleLineTrimmed) {
		try {
			if (!Clipboard.ContainsText()) {
				return null;
			}
			string raw = Clipboard.GetText();
			if (string.IsNullOrEmpty(raw)) {
				return null;
			}
			if (!singleLineTrimmed) {
				return raw;
			}
			ReadOnlySpan<char> span = raw.AsSpan().Trim();
			int nl = span.IndexOfAny('\r', '\n');
			if (nl >= 0) {
				span = span[..nl].Trim();
			}
			return span.Length > 0 ? span.ToString() : null;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return null;
		}
	}

	private static bool TryHasClipboardText() {
		try {
			return Clipboard.ContainsText();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return false;
		}
	}

	private static void FocusControl(UIElement element) {
		if (!element.IsKeyboardFocusWithin) {
			_ = element.Focus();
			_ = Keyboard.Focus(element);
		}
	}
}
