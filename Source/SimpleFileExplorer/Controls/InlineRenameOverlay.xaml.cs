using RW.Common.WPF.Helpers;
using SimpleFileExplorer.Strings;
using SimpleFileExplorer.Framework.Controls;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Shared;
using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SimpleFileExplorer.Controls;

/// <summary>
/// 文件列表原位内联重命名浮层控件：
/// 1. 像素级贴合当前行“名称”列文本区域，自动继承列表正偶数字号；
/// 2. 文件默认仅选中扩展名前的主文件名（连续按 F2 循环切换：主文件名 -> 全名 -> 扩展名）；
/// 3. 实时校验非法字符、保留设备名、重名冲突与完整路径 >= 260 超长预警。
/// </summary>
public partial class InlineRenameOverlay : UserControl {
	private int activeRowIndex = -1;
	private string parentDirectory = string.Empty;
	private string originalName = string.Empty;
	private bool isDirectory;
	private bool isClosing;

	public bool IsEditing => Visibility == Visibility.Visible && activeRowIndex >= 0;

	public int ActiveRowIndex => IsEditing ? activeRowIndex : -1;

	public string SourceFullPath { get; private set; } = string.Empty;

	public double TopViewportInset { get; set; } = ExplorerDetailsView.HeaderHeight;

	/// <summary>提交重命名请求：(源完整路径, 新文件名, Tab 连续步进方向：0=不跳转 / +1=下一项 / -1=上一项)。</summary>
	public event Action<string, string, int>? RenameCommitted;

	/// <summary>未改名时通过 Tab / Shift+Tab 直接跳转至相邻项继续重命名：(当前源路径, 步进方向 +1 / -1)。</summary>
	public event Action<string, int>? AdjacentRenameRequested;

	/// <summary>取消或结束编辑（参数指示是否将焦点交还主列表）。</summary>
	public event Action<bool>? EditEnded;

	public InlineRenameOverlay() {
		TextBoxContextMenuManager.EnsureInitialized();
		InitializeComponent();
		TextBoxContextMenuManager.AttachContextMenuClosedCallback(RenameTextBox, OnRenameTextBoxContextMenuClosed);
	}

	private void OnRenameTextBoxContextMenuClosed(bool actionExecuted) => _ = Dispatcher.BeginInvoke(() => {
		if (isClosing
			|| !IsEditing
			|| RenameTextBox.IsKeyboardFocusWithin
			|| TextBoxContextMenuManager.GetIsContextMenuOpen(RenameTextBox)) {
			return;
		}
		if (actionExecuted) {
			_ = RenameTextBox.Focus();
			_ = Keyboard.Focus(RenameTextBox);
			return;
		}

		IInputElement? focused = Keyboard.FocusedElement;
		if (focused is DependencyObject focusedDep
			&& focused is not Window
			&& ViewHelper.FindVisualParent<InlineRenameOverlay>(focusedDep) is null) {
			TryCommitOrClose(fromFocusLoss: true);
		} else {
			_ = RenameTextBox.Focus();
			_ = Keyboard.Focus(RenameTextBox);
		}
	}, DispatcherPriority.Input);

	public void BeginEdit(int rowIndex, in FileEntry entry, Rect anchorBounds, Size hostViewportSize, int evenFontSize) {
		isClosing = true;

		activeRowIndex = rowIndex;
		SourceFullPath = entry.FullPath;
		parentDirectory = Path.GetDirectoryName(entry.FullPath) ?? string.Empty;
		originalName = entry.Name;
		isDirectory = entry.IsDirectoryLike;

		int safeEvenFontSize = Math.Max(12, evenFontSize & ~1);
		RenameTextBox.FontSize = safeEvenFontSize;
		RenameTextBox.Text = originalName;

		UpdatePosition(anchorBounds, hostViewportSize);
		UpdateValidationFeedback();

		Visibility = Visibility.Visible;
		isClosing = false;

		(int selStart, int selLen) = FileNameValidator.GetInitialSelectionRange(originalName, isDirectory);
		_ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => {
			if (!IsEditing) {
				return;
			}
			_ = RenameTextBox.Focus();
			Keyboard.Focus(RenameTextBox);
			RenameTextBox.Select(selStart, selLen);
		});
	}

	public void UpdatePosition(Rect anchorBounds, Size hostViewportSize) {
		if (activeRowIndex < 0) {
			return;
		}

		// 若编辑行已完全滚出顶栏下方可视区，自动收起编辑态
		if (anchorBounds.Bottom <= TopViewportInset + 4.0 || anchorBounds.Top >= hostViewportSize.Height - 4.0) {
			CancelEdit(returnFocusToList: false);
			return;
		}

		double boxLeft = Math.Max(2.0, anchorBounds.X - 4.0);
		double maxAvailWidth = Math.Max(120.0, hostViewportSize.Width - boxLeft - 6.0);
		double boxWidth = Math.Clamp(Math.Max(anchorBounds.Width + 16.0, 220.0), 120.0, maxAvailWidth);
		double boxHeight = Math.Max(24.0, anchorBounds.Height - 2.0);
		double boxTop = anchorBounds.Y + ((anchorBounds.Height - boxHeight) * 0.5);

		EditBoxBorder.Width = boxWidth;
		EditBoxBorder.Height = boxHeight;
		Canvas.SetLeft(EditBoxBorder, boxLeft);
		Canvas.SetTop(EditBoxBorder, boxTop);

		// 提示胶囊默认放在输入框正下方；若靠近底部边缘则翻转到输入框上方防裁剪
		const double estimatedBadgeHeight = 26.0;
		double badgeTop = (boxTop + boxHeight + 4.0 + estimatedBadgeHeight <= hostViewportSize.Height - 2.0)
			? (boxTop + boxHeight + 4.0)
			: Math.Max(TopViewportInset + 2.0, boxTop - estimatedBadgeHeight - 4.0);

		Canvas.SetLeft(HintBadgeBorder, boxLeft);
		Canvas.SetTop(HintBadgeBorder, badgeTop);
	}

	public void CancelEdit(bool returnFocusToList) {
		if (isClosing || Visibility != Visibility.Visible) {
			return;
		}

		isClosing = true;
		activeRowIndex = -1;
		SourceFullPath = string.Empty;
		Visibility = Visibility.Collapsed;
		isClosing = false;

		EditEnded?.Invoke(returnFocusToList);
	}

	private void TryCommitOrClose(bool fromFocusLoss, int adjacentStepDelta = 0) {
		if (isClosing || !IsEditing) {
			return;
		}

		string candidate = RenameTextBox.Text.Trim();
		FileNameValidationResult validation = FileNameValidator.ValidateRename(candidate, parentDirectory, originalName);

		if (!validation.IsValid) {
			if (fromFocusLoss) {
				// 失焦时若输入内容非法（例如留空或带非法字符），安全取消恢复原名，避免卡死界面
				CancelEdit(returnFocusToList: false);
			} else {
				UpdateValidationFeedback();
			}
			return;
		}

		if (validation.IsUnchanged) {
			string currentSource = SourceFullPath;
			bool returnFocus = !fromFocusLoss && adjacentStepDelta == 0;
			CancelEdit(returnFocusToList: returnFocus);
			if (adjacentStepDelta != 0) {
				AdjacentRenameRequested?.Invoke(currentSource, adjacentStepDelta);
			}
			return;
		}

		string targetSource = SourceFullPath;
		isClosing = true;
		activeRowIndex = -1;
		SourceFullPath = string.Empty;
		Visibility = Visibility.Collapsed;
		isClosing = false;

		EditEnded?.Invoke(!fromFocusLoss && adjacentStepDelta == 0);
		RenameCommitted?.Invoke(targetSource, candidate, adjacentStepDelta);
	}

	private void RenameTextBox_PreviewKeyDown(object sender, KeyEventArgs e) {
		if (e.Key == Key.Enter) {
			TryCommitOrClose(fromFocusLoss: false);
			e.Handled = true;
			return;
		}

		if (e.Key == Key.Escape) {
			CancelEdit(returnFocusToList: true);
			e.Handled = true;
			return;
		}

		if (e.Key == Key.Tab
			&& (Keyboard.Modifiers == ModifierKeys.None || Keyboard.Modifiers == ModifierKeys.Shift)
			&& AppSettingsService.Instance.Model.RenameTabCyclesAdjacentItem) {
			int stepDelta = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1;
			TryCommitOrClose(fromFocusLoss: false, adjacentStepDelta: stepDelta);
			e.Handled = true;
			return;
		}

		if (e.Key == Key.F2 && Keyboard.Modifiers == ModifierKeys.None) {
			string currentText = RenameTextBox.Text;
			(int nextStart, int nextLength) = FileNameValidator.GetNextCycledSelectionRange(
				currentText,
				isDirectory,
				RenameTextBox.SelectionStart,
				RenameTextBox.SelectionLength
			);
			RenameTextBox.Select(nextStart, nextLength);
			e.Handled = true;
		}
	}

	private void RenameTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) {
		if (isClosing || !IsEditing || TextBoxContextMenuManager.GetIsContextMenuOpen(RenameTextBox)) {
			return;
		}
		TryCommitOrClose(fromFocusLoss: true);
	}

	private void RenameTextBox_TextChanged(object sender, TextChangedEventArgs e) {
		if (!isClosing && Visibility == Visibility.Visible) {
			UpdateValidationFeedback();
		}
	}

	private void UpdateValidationFeedback() {
		string candidate = RenameTextBox.Text;
		FileNameValidationResult validation = FileNameValidator.ValidateRename(candidate.Trim(), parentDirectory, originalName);

		Brush accentBrush = TryFindResource("Brush.Accent") as Brush ?? Brushes.DodgerBlue;
		Brush warningBrush = TryFindResource("Brush.Warning") as Brush ?? Brushes.Goldenrod;
		Brush dangerBrush = TryFindResource("Brush.Danger") as Brush ?? Brushes.IndianRed;
		Brush secondaryTextBrush = TryFindResource("Brush.Text.Secondary") as Brush ?? Brushes.Gray;
		Brush defaultBorderBrush = TryFindResource("Brush.Border.Default") as Brush ?? Brushes.DimGray;

		if (!validation.IsValid) {
			EditBoxBorder.BorderBrush = dangerBrush;
			HintBadgeBorder.BorderBrush = dangerBrush;
			HintIcon.Foreground = dangerBrush;
			HintIcon.Visibility = Visibility.Visible;
			HintTextBlock.Foreground = dangerBrush;
			HintTextBlock.Text = $"{validation.ErrorMessage}  ({candidate.Length}/{InputLimits.FileName})";
			return;
		}

		if (validation.IsOverlongPath) {
			EditBoxBorder.BorderBrush = warningBrush;
			HintBadgeBorder.BorderBrush = warningBrush;
			HintIcon.Foreground = warningBrush;
			HintIcon.Visibility = Visibility.Visible;
			HintTextBlock.Foreground = warningBrush;
			HintTextBlock.Text = LocalizationManager.FormatText(AppStrings.InlineRename_LongPathWarningFormat, validation.FullPathLength, candidate.Length, InputLimits.FileName);
			return;
		}

		EditBoxBorder.BorderBrush = accentBrush;
		HintBadgeBorder.BorderBrush = defaultBorderBrush;
		HintIcon.Visibility = Visibility.Collapsed;
		HintTextBlock.Foreground = secondaryTextBrush;
		HintTextBlock.Text = LocalizationManager.FormatText(AppStrings.InlineRename_CharCountFormat, candidate.Length, InputLimits.FileName, validation.FullPathLength);
	}
}
