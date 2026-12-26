using RW.Icons;
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace SimpleFileExplorer.Controls;

/// <summary>
/// 顶栏二合一实时过滤与异步递归搜索输入框：
/// 1. 过滤态（Ctrl+Shift+F）：敲击即筛当前目录（支持子串、多词与、* / ? / ; 通配符），按回车或下方向键直接跳入结果列表；
/// 2. 递归搜索态（Ctrl+F 或在过滤态按 Ctrl+Enter）：多线程扫描全部子目录并流式回填结果，搜索中支持一键停止。
/// </summary>
public partial class SmartFilterSearchBox : UserControl {
	public static readonly DependencyProperty QueryTextProperty = DependencyProperty.Register(
		nameof(QueryText),
		typeof(string),
		typeof(SmartFilterSearchBox),
		new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnStatePropertyChanged)
	);

	public static readonly DependencyProperty IsRecursiveSearchModeProperty = DependencyProperty.Register(
		nameof(IsRecursiveSearchMode),
		typeof(bool),
		typeof(SmartFilterSearchBox),
		new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnStatePropertyChanged)
	);

	public static readonly DependencyProperty IsSearchRunningProperty = DependencyProperty.Register(
		nameof(IsSearchRunning),
		typeof(bool),
		typeof(SmartFilterSearchBox),
		new PropertyMetadata(false, OnStatePropertyChanged)
	);

	public static readonly DependencyProperty HasActiveFilterOrSearchProperty = DependencyProperty.Register(
		nameof(HasActiveFilterOrSearch),
		typeof(bool),
		typeof(SmartFilterSearchBox),
		new PropertyMetadata(false, OnStatePropertyChanged)
	);

	private bool suppressTextCallback;

	public string QueryText {
		get => (string)GetValue(QueryTextProperty);
		set => SetValue(QueryTextProperty, value);
	}

	public bool IsRecursiveSearchMode {
		get => (bool)GetValue(IsRecursiveSearchModeProperty);
		set => SetValue(IsRecursiveSearchModeProperty, value);
	}

	public bool IsSearchRunning {
		get => (bool)GetValue(IsSearchRunningProperty);
		set => SetValue(IsSearchRunningProperty, value);
	}

	public bool HasActiveFilterOrSearch {
		get => (bool)GetValue(HasActiveFilterOrSearchProperty);
		set => SetValue(HasActiveFilterOrSearchProperty, value);
	}

	public event Action<string>? LiveFilterTextChanged;

	public event Action<string>? RecursiveSearchSubmitted;

	public event Action? StopSearchRequested;

	public event Action? ClearRequested;

	public event Action? FocusResultsListRequested;

	public SmartFilterSearchBox() {
		InitializeComponent();
		UpdateVisualState();
	}

	public void ActivateBox(bool recursiveSearchMode) {
		IsRecursiveSearchMode = recursiveSearchMode;
		UpdateVisualState();

		_ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => {
			_ = QueryTextBox.Focus();
			Keyboard.Focus(QueryTextBox);
			QueryTextBox.SelectAll();
		});
	}

	private static void OnStatePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is not SmartFilterSearchBox box) {
			return;
		}

		if (e.Property == QueryTextProperty) {
			string incoming = (e.NewValue as string) ?? string.Empty;
			if (!string.Equals(box.QueryTextBox.Text, incoming, StringComparison.Ordinal)) {
				box.suppressTextCallback = true;
				box.QueryTextBox.Text = incoming;
				box.suppressTextCallback = false;
			}
		}

		box.UpdateVisualState();
	}

	private void UpdateVisualState() {
		bool isRecursive = IsRecursiveSearchMode;
		bool isRunning = IsSearchRunning;
		string currentText = QueryTextBox.Text ?? string.Empty;
		bool hasText = currentText.Length > 0;
		bool isActive = hasText || HasActiveFilterOrSearch || isRunning;

		ModeIcon.Icon = isRecursive ? IconNameEnum.Search_Regular : IconNameEnum.Filter_Regular;
		ModeIcon.SetResourceReference(
			IconView.ForegroundProperty,
			(isRecursive || isActive) ? "Brush.Accent.Text" : "Brush.Text.Muted"
		);

		ModeToggleButton.ToolTip = isRecursive
			? "当前：递归搜索子目录 (Ctrl+F，按回车开始) · 点击切换为当前目录实时过滤"
			: "当前：实时过滤本目录 (Ctrl+Shift+F，输入即筛) · 点击切换为递归搜索子目录";

		WatermarkText.Text = isRecursive
			? "递归搜索子目录 (回车开始)..."
			: "实时过滤本目录 (* ? ;) ...";
		WatermarkText.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;

		StopSearchButton.Visibility = isRunning ? Visibility.Visible : Visibility.Collapsed;
		ClearQueryButton.Visibility = (!isRunning && (hasText || HasActiveFilterOrSearch))
			? Visibility.Visible
			: Visibility.Collapsed;

		bool hasFocus = QueryTextBox.IsKeyboardFocusWithin;
		OuterBorder.SetResourceReference(
			Border.BorderBrushProperty,
			(hasFocus || isActive) ? "Brush.Accent" : "Brush.Border.Default"
		);
	}

	private void ModeToggleButton_Click(object sender, RoutedEventArgs e) {
		IsRecursiveSearchMode = !IsRecursiveSearchMode;
		UpdateVisualState();

		if (!IsRecursiveSearchMode && !HasActiveFilterOrSearch) {
			LiveFilterTextChanged?.Invoke(QueryTextBox.Text ?? string.Empty);
		}

		_ = QueryTextBox.Focus();
		QueryTextBox.SelectAll();
	}

	private void StopSearchButton_Click(object sender, RoutedEventArgs e) {
		StopSearchRequested?.Invoke();
	}

	private void ClearQueryButton_Click(object sender, RoutedEventArgs e) {
		ClearRequested?.Invoke();
		FocusResultsListRequested?.Invoke();
	}

	private void QueryTextBox_TextChanged(object sender, TextChangedEventArgs e) {
		if (suppressTextCallback) {
			return;
		}

		string latest = QueryTextBox.Text ?? string.Empty;
		QueryText = latest;
		UpdateVisualState();

		if (!IsRecursiveSearchMode) {
			LiveFilterTextChanged?.Invoke(latest);
		} else if (latest.Length == 0 && HasActiveFilterOrSearch && !IsSearchRunning) {
			ClearRequested?.Invoke();
		}
	}

	private void QueryTextBox_PreviewKeyDown(object sender, KeyEventArgs e) {
		ModifierKeys mods = Keyboard.Modifiers;
		bool ctrl = (mods & ModifierKeys.Control) != 0;

		if (e.Key == Key.Enter) {
			string text = (QueryTextBox.Text ?? string.Empty).Trim();
			if (IsRecursiveSearchMode || ctrl) {
				if (!IsRecursiveSearchMode) {
					IsRecursiveSearchMode = true;
				}
				if (text.Length > 0) {
					RecursiveSearchSubmitted?.Invoke(text);
				}
			} else {
				FocusResultsListRequested?.Invoke();
			}
			e.Handled = true;
			return;
		}

		if (e.Key == Key.Down && mods == ModifierKeys.None) {
			FocusResultsListRequested?.Invoke();
			e.Handled = true;
			return;
		}

		if (e.Key == Key.Escape) {
			if (IsSearchRunning) {
				StopSearchRequested?.Invoke();
			} else if ((QueryTextBox.Text?.Length ?? 0) > 0 || HasActiveFilterOrSearch) {
				ClearRequested?.Invoke();
				FocusResultsListRequested?.Invoke();
			} else {
				FocusResultsListRequested?.Invoke();
			}
			e.Handled = true;
		}
	}

	private void QueryTextBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) {
		UpdateVisualState();
	}

	private void QueryTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) {
		UpdateVisualState();
	}
}
