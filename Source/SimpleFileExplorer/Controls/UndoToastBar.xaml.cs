using RW.Icons;
using SimpleFileExplorer.Strings;
using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace SimpleFileExplorer.Controls;

public sealed record UndoToastNotification(
	string Message,
	IconNameEnum Icon,
	Func<Task>? UndoAsync,
	string? UndoButtonText = null,
	int DurationMs = 7000
);

/// <summary>
/// Gmail 风格底部非阻塞撤销 Toast（Snackbar）：
/// 1. 浮于主工作区右下角状态栏上方，全程 Focusable=False 不抢键盘焦点；
/// 2. 支持单条替换（不叠罗汉）、鼠标悬停自动暂停倒计时、一键撤销与关闭；
/// 3. 关闭或悬停时完全停表，空闲零 CPU/GPU 开销。
/// </summary>
public partial class UndoToastBar : UserControl {
	private DispatcherTimer? countdownTimer;
	private UndoToastNotification? activeNotification;
	private long lastTickTimestamp;
	private double totalDurationMs = 7000.0;
	private double remainingMs;
	private bool isHoverPaused;
	private bool isExecutingUndo;
	private int hideSequence;

	public bool IsToastOpen => activeNotification is not null && Visibility == Visibility.Visible;

	public string ActiveMessage => ToastMessageText.Text;

	public UndoToastBar() {
		InitializeComponent();
		Unloaded += UndoToastBar_Unloaded;
	}

	public void ShowToast(UndoToastNotification notification) {
		if (notification is null || string.IsNullOrWhiteSpace(notification.Message)) {
			return;
		}

		hideSequence++;
		activeNotification = notification;
		isExecutingUndo = false;
		isHoverPaused = false;
		totalDurationMs = Math.Clamp(notification.DurationMs, 1500, 15000);
		remainingMs = totalDurationMs;

		ToastIconView.Icon = notification.Icon;
		ToastMessageText.Text = notification.Message;
		ToastMessageText.ToolTip = notification.Message;

		bool hasUndo = notification.UndoAsync is not null;
		UndoDivider.Visibility = hasUndo ? Visibility.Visible : Visibility.Collapsed;
		UndoActionButton.Visibility = hasUndo ? Visibility.Visible : Visibility.Collapsed;
		UndoActionButton.IsEnabled = hasUndo;
		UndoActionLabel.Text = string.IsNullOrWhiteSpace(notification.UndoButtonText) ? AppStrings.Common_Undo : notification.UndoButtonText;

		CountdownScaleTransform.ScaleX = 1.0;

		Visibility = Visibility.Visible;
		IsHitTestVisible = true;
		AnimateIn();
		StartCountdownTimer();
	}

	public void Dismiss() {
		if (activeNotification is null && Visibility != Visibility.Visible) {
			return;
		}

		activeNotification = null;
		isExecutingUndo = false;
		isHoverPaused = false;
		StopCountdownTimer();
		AnimateOut();
	}

	private void AnimateIn() {
		ToastCardBorder.BeginAnimation(OpacityProperty, null);
		ToastSlideTransform.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null);

		CubicEase ease = new() { EasingMode = EasingMode.EaseOut };
		DoubleAnimation fadeIn = new(ToastCardBorder.Opacity, 1.0, TimeSpan.FromMilliseconds(150)) {
			EasingFunction = ease,
		};
		DoubleAnimation slideIn = new(ToastSlideTransform.Y, 0.0, TimeSpan.FromMilliseconds(160)) {
			EasingFunction = ease,
		};
		ToastCardBorder.BeginAnimation(OpacityProperty, fadeIn);
		ToastSlideTransform.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, slideIn);
	}

	private void AnimateOut() {
		int capturedSeq = ++hideSequence;
		IsHitTestVisible = false;

		CubicEase ease = new() { EasingMode = EasingMode.EaseIn };
		DoubleAnimation fadeOut = new(ToastCardBorder.Opacity, 0.0, TimeSpan.FromMilliseconds(130)) {
			EasingFunction = ease,
		};
		DoubleAnimation slideOut = new(ToastSlideTransform.Y, 10.0, TimeSpan.FromMilliseconds(130)) {
			EasingFunction = ease,
		};
		fadeOut.Completed += (_, _) => {
			if (capturedSeq != hideSequence) {
				return;
			}
			Visibility = Visibility.Collapsed;
			ToastCardBorder.BeginAnimation(OpacityProperty, null);
			ToastSlideTransform.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null);
			ToastCardBorder.Opacity = 0.0;
			ToastSlideTransform.Y = 12.0;
		};
		ToastCardBorder.BeginAnimation(OpacityProperty, fadeOut);
		ToastSlideTransform.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, slideOut);
	}

	private void StartCountdownTimer() {
		if (countdownTimer is null) {
			countdownTimer = new DispatcherTimer(DispatcherPriority.Normal) {
				Interval = TimeSpan.FromMilliseconds(33),
			};
			countdownTimer.Tick += CountdownTimer_Tick;
		}
		lastTickTimestamp = Stopwatch.GetTimestamp();
		if (!countdownTimer.IsEnabled) {
			countdownTimer.Start();
		}
	}

	private void StopCountdownTimer() {
		if (countdownTimer is not null && countdownTimer.IsEnabled) {
			countdownTimer.Stop();
		}
	}

	private void CountdownTimer_Tick(object? sender, EventArgs e) {
		if (activeNotification is null || isHoverPaused || isExecutingUndo) {
			StopCountdownTimer();
			return;
		}

		long now = Stopwatch.GetTimestamp();
		double elapsedMs = (now - lastTickTimestamp) * 1000.0 / Stopwatch.Frequency;
		lastTickTimestamp = now;

		remainingMs = Math.Max(0.0, remainingMs - elapsedMs);
		CountdownScaleTransform.ScaleX = totalDurationMs > 0.0 ? Math.Clamp(remainingMs / totalDurationMs, 0.0, 1.0) : 0.0;

		if (remainingMs <= 0.0) {
			Dismiss();
		}
	}

	private void ToastCardBorder_MouseEnter(object sender, MouseEventArgs e) {
		if (activeNotification is null || isExecutingUndo) {
			return;
		}
		isHoverPaused = true;
		StopCountdownTimer();
	}

	private void ToastCardBorder_MouseLeave(object sender, MouseEventArgs e) {
		if (activeNotification is null || isExecutingUndo) {
			return;
		}
		isHoverPaused = false;
		if (remainingMs > 0.0) {
			StartCountdownTimer();
		} else {
			Dismiss();
		}
	}

	private async void UndoActionButton_Click(object sender, RoutedEventArgs e) {
		UndoToastNotification? current = activeNotification;
		if (current?.UndoAsync is null || isExecutingUndo) {
			return;
		}

		isExecutingUndo = true;
		UndoActionButton.IsEnabled = false;
		StopCountdownTimer();
		activeNotification = null;
		AnimateOut();

		try {
			await current.UndoAsync();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		} finally {
			isExecutingUndo = false;
		}
	}

	private void DismissToastButton_Click(object sender, RoutedEventArgs e) => Dismiss();

	private void UndoToastBar_Unloaded(object sender, RoutedEventArgs e) {
		StopCountdownTimer();
		countdownTimer?.Tick -= CountdownTimer_Tick;
		countdownTimer = null;
		activeNotification = null;
	}
}
