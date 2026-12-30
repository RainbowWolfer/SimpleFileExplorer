using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace SimpleFileExplorer.Controls;

internal enum VirtualToolTipActionKind {
	None,
	ScheduleShow,
	CloseAndScheduleShow,
	OpenNow,
	UpdateOpenContent,
	CloseAndCancel,
}

internal readonly record struct VirtualToolTipDecision(
	VirtualToolTipActionKind Kind,
	int DelayMs = 0,
	string? Content = null
);

/// <summary>
/// 纯逻辑状态机，管理自绘虚拟化列表（Details / Thumbnails / ThisPc / Tree）的逐项 ToolTip 生命周期：
/// - 切项时关闭旧浮层并以短防抖在新鼠标处重开，避免固定在首行不动；
/// - 每项独立计时显示时长，超时隐藏后移至其它项可正常重新弹出，彻底规避 WPF 单控件 ShowDuration 永久锁死。
/// </summary>
internal sealed class VirtualItemToolTipState {
	public const int InitialShowDelayMs = 500;
	public const int FastReshowDelayMs = 140;
	public const int BetweenShowDelayMs = 700;
	public const int ShowDurationMs = 10_000;
	public const double PointerSettleMoveThresholdDip = 4.0;
	public const double SameItemRepositionDistanceDip = 96.0;

	private object? activeItemKey;
	private string? pendingContent;
	private bool isOpen;
	private bool isShowScheduled;
	private bool timedOutOnCurrentItem;
	private long lastWarmCloseTickMs = -1;
	private Point lastPointerPos;
	private Point openAnchorPos;

	public object? ActiveItemKey => activeItemKey;

	public string? PendingContent => pendingContent;

	public bool IsOpen => isOpen;

	public bool IsShowScheduled => isShowScheduled;

	public VirtualToolTipDecision UpdateHover(object? itemKey, string? content, Point pointerPos, long nowTickMs) {
		if (itemKey is null || string.IsNullOrEmpty(content)) {
			return Hide(nowTickMs, preserveWarmWindow: isOpen);
		}

		if (Equals(activeItemKey, itemKey)) {
			pendingContent = content;
			if (isOpen) {
				if (DistanceSquared(pointerPos, openAnchorPos) >= SameItemRepositionDistanceDip * SameItemRepositionDistanceDip) {
					isOpen = false;
					lastWarmCloseTickMs = nowTickMs;
					lastPointerPos = pointerPos;
					isShowScheduled = true;
					return new VirtualToolTipDecision(VirtualToolTipActionKind.CloseAndScheduleShow, FastReshowDelayMs, content);
				}
				return new VirtualToolTipDecision(VirtualToolTipActionKind.UpdateOpenContent, 0, content);
			}
			return OnPointerMovedInCurrentItem(pointerPos, nowTickMs);
		}

		bool wasOpen = isOpen;
		bool warm = wasOpen || (lastWarmCloseTickMs >= 0 && nowTickMs - lastWarmCloseTickMs <= BetweenShowDelayMs);
		if (wasOpen) {
			isOpen = false;
			lastWarmCloseTickMs = nowTickMs;
		}

		activeItemKey = itemKey;
		pendingContent = content;
		timedOutOnCurrentItem = false;
		lastPointerPos = pointerPos;
		isShowScheduled = true;

		int delayMs = warm ? FastReshowDelayMs : InitialShowDelayMs;
		return new VirtualToolTipDecision(
			wasOpen ? VirtualToolTipActionKind.CloseAndScheduleShow : VirtualToolTipActionKind.ScheduleShow,
			delayMs,
			content
		);
	}

	public VirtualToolTipDecision OnPointerMovedInCurrentItem(Point pointerPos, long nowTickMs) {
		if (activeItemKey is null || string.IsNullOrEmpty(pendingContent)) {
			return new VirtualToolTipDecision(VirtualToolTipActionKind.None);
		}

		if (isOpen) {
			if (DistanceSquared(pointerPos, openAnchorPos) >= SameItemRepositionDistanceDip * SameItemRepositionDistanceDip) {
				isOpen = false;
				lastWarmCloseTickMs = nowTickMs;
				lastPointerPos = pointerPos;
				isShowScheduled = true;
				return new VirtualToolTipDecision(VirtualToolTipActionKind.CloseAndScheduleShow, FastReshowDelayMs, pendingContent);
			}
			return new VirtualToolTipDecision(VirtualToolTipActionKind.None);
		}

		if (timedOutOnCurrentItem) {
			return new VirtualToolTipDecision(VirtualToolTipActionKind.None);
		}

		if (isShowScheduled
			&& DistanceSquared(pointerPos, lastPointerPos) >= PointerSettleMoveThresholdDip * PointerSettleMoveThresholdDip) {
			lastPointerPos = pointerPos;
			bool warm = lastWarmCloseTickMs >= 0 && nowTickMs - lastWarmCloseTickMs <= BetweenShowDelayMs;
			int delayMs = warm ? FastReshowDelayMs : InitialShowDelayMs;
			return new VirtualToolTipDecision(VirtualToolTipActionKind.ScheduleShow, delayMs, pendingContent);
		}

		return new VirtualToolTipDecision(VirtualToolTipActionKind.None);
	}

	public VirtualToolTipDecision RefreshContentIfMatching(object? itemKey, string? content) {
		if (itemKey is null || !Equals(activeItemKey, itemKey)) {
			return new VirtualToolTipDecision(VirtualToolTipActionKind.None);
		}

		if (string.IsNullOrEmpty(content)) {
			return Hide(nowTickMs: 0, preserveWarmWindow: false);
		}

		pendingContent = content;
		if (isOpen) {
			return new VirtualToolTipDecision(VirtualToolTipActionKind.UpdateOpenContent, 0, content);
		}
		return new VirtualToolTipDecision(VirtualToolTipActionKind.None);
	}

	public VirtualToolTipDecision OnShowTimerElapsed() {
		isShowScheduled = false;
		if (activeItemKey is null || string.IsNullOrEmpty(pendingContent) || timedOutOnCurrentItem) {
			return new VirtualToolTipDecision(VirtualToolTipActionKind.None);
		}

		isOpen = true;
		openAnchorPos = lastPointerPos;
		return new VirtualToolTipDecision(VirtualToolTipActionKind.OpenNow, ShowDurationMs, pendingContent);
	}

	public VirtualToolTipDecision OnAutoHideTimerElapsed() {
		isShowScheduled = false;
		lastWarmCloseTickMs = -1;
		timedOutOnCurrentItem = activeItemKey is not null;
		if (!isOpen) {
			return new VirtualToolTipDecision(VirtualToolTipActionKind.None);
		}

		isOpen = false;
		return new VirtualToolTipDecision(VirtualToolTipActionKind.CloseAndCancel);
	}

	public VirtualToolTipDecision Hide(long nowTickMs, bool preserveWarmWindow) {
		bool hadVisualOrTimer = isOpen || isShowScheduled;
		if (isOpen && preserveWarmWindow) {
			lastWarmCloseTickMs = nowTickMs;
		} else if (!preserveWarmWindow) {
			lastWarmCloseTickMs = -1;
		}

		isOpen = false;
		isShowScheduled = false;
		timedOutOnCurrentItem = false;
		activeItemKey = null;
		pendingContent = null;

		return hadVisualOrTimer
			? new VirtualToolTipDecision(VirtualToolTipActionKind.CloseAndCancel)
			: new VirtualToolTipDecision(VirtualToolTipActionKind.None);
	}

	private static double DistanceSquared(Point a, Point b) {
		double dx = a.X - b.X;
		double dy = a.Y - b.Y;
		return dx * dx + dy * dy;
	}
}

/// <summary>
/// 自绘虚拟化列表控件专用 ToolTip 控制器。
/// 托管独立 <see cref="ToolTip"/> 浮层并跟随每次切项在最新鼠标位置重新定位，
/// 自动在点击、滚轮、键盘输入、拖拽、失活、卸载时立即关闭且空闲零定时器开销。
/// </summary>
internal sealed class VirtualItemToolTipController {
	private readonly FrameworkElement owner;
	private readonly Func<bool>? suppressPredicate;
	private readonly VirtualItemToolTipState state = new();
	private readonly DispatcherTimer showTimer;
	private readonly DispatcherTimer autoHideTimer;

	private ToolTip? toolTip;
	private TextBlock? contentBlock;
	private Window? subscribedWindow;

	public VirtualItemToolTipController(FrameworkElement owner, Func<bool>? suppressPredicate = null) {
		this.owner = owner;
		this.suppressPredicate = suppressPredicate;

		showTimer = new DispatcherTimer(DispatcherPriority.Background, owner.Dispatcher);
		showTimer.Tick += OnShowTimerTick;

		autoHideTimer = new DispatcherTimer(DispatcherPriority.Background, owner.Dispatcher);
		autoHideTimer.Tick += OnAutoHideTimerTick;

		owner.MouseLeave += OnOwnerHideEvent;
		owner.Unloaded += OnOwnerUnloaded;
		owner.IsVisibleChanged += OnOwnerIsVisibleChanged;
		owner.DragEnter += OnOwnerHideEvent;
		owner.DragOver += OnOwnerHideEvent;
		owner.AddHandler(UIElement.PreviewMouseDownEvent, new MouseButtonEventHandler(OnOwnerHideEvent), handledEventsToo: true);
		owner.AddHandler(UIElement.PreviewMouseWheelEvent, new MouseWheelEventHandler(OnOwnerHideEvent), handledEventsToo: true);
		owner.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnOwnerHideEvent), handledEventsToo: true);
	}

	public void UpdateHover(object? itemKey, string? content, Point pointerPositionInOwner) {
		if (ShouldSuppressNow()) {
			Hide();
			return;
		}

		long now = Environment.TickCount64;
		VirtualToolTipDecision decision = state.UpdateHover(itemKey, content, pointerPositionInOwner, now);
		ApplyDecision(decision);
	}

	public void OnPointerMovedInCurrentItem(Point pointerPositionInOwner) {
		if (ShouldSuppressNow()) {
			Hide();
			return;
		}

		long now = Environment.TickCount64;
		VirtualToolTipDecision decision = state.OnPointerMovedInCurrentItem(pointerPositionInOwner, now);
		ApplyDecision(decision);
	}

	public void RefreshContentIfMatching(object? itemKey, string? content) {
		VirtualToolTipDecision decision = state.RefreshContentIfMatching(itemKey, content);
		ApplyDecision(decision);
	}

	public void Hide() {
		VirtualToolTipDecision decision = state.Hide(Environment.TickCount64, preserveWarmWindow: false);
		ApplyDecision(decision);
	}

	private void OnShowTimerTick(object? sender, EventArgs e) {
		showTimer.Stop();
		if (ShouldSuppressNow() || !CanOpenNow()) {
			Hide();
			return;
		}

		VirtualToolTipDecision decision = state.OnShowTimerElapsed();
		ApplyDecision(decision);
	}

	private void OnAutoHideTimerTick(object? sender, EventArgs e) {
		autoHideTimer.Stop();
		VirtualToolTipDecision decision = state.OnAutoHideTimerElapsed();
		ApplyDecision(decision);
	}

	private void OnOwnerHideEvent(object? sender, EventArgs e) {
		Hide();
	}

	private void OnOwnerUnloaded(object sender, RoutedEventArgs e) {
		Hide();
		DetachWindowDeactivated();
	}

	private void OnOwnerIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) {
		if (!owner.IsVisible) {
			Hide();
		}
	}

	private void OnWindowDeactivated(object? sender, EventArgs e) {
		Hide();
	}

	private bool ShouldSuppressNow() {
		if (suppressPredicate is not null && suppressPredicate()) {
			return true;
		}
		return Mouse.LeftButton == MouseButtonState.Pressed
			|| Mouse.RightButton == MouseButtonState.Pressed
			|| Mouse.MiddleButton == MouseButtonState.Pressed;
	}

	private bool CanOpenNow() {
		if (!owner.IsLoaded || !owner.IsVisible || !owner.IsMouseOver) {
			return false;
		}
		Window? win = Window.GetWindow(owner);
		return win is null || win.IsActive;
	}

	private void ApplyDecision(VirtualToolTipDecision decision) {
		switch (decision.Kind) {
			case VirtualToolTipActionKind.None:
				return;

			case VirtualToolTipActionKind.ScheduleShow:
				autoHideTimer.Stop();
				RestartShowTimer(decision.DelayMs);
				return;

			case VirtualToolTipActionKind.CloseAndScheduleShow:
				ClosePopupOnly();
				autoHideTimer.Stop();
				RestartShowTimer(decision.DelayMs);
				return;

			case VirtualToolTipActionKind.OpenNow:
				OpenPopup(decision.Content ?? string.Empty, decision.DelayMs);
				return;

			case VirtualToolTipActionKind.UpdateOpenContent:
				if (contentBlock is not null) {
					contentBlock.Text = decision.Content ?? string.Empty;
				}
				return;

			case VirtualToolTipActionKind.CloseAndCancel:
				showTimer.Stop();
				autoHideTimer.Stop();
				ClosePopupOnly();
				return;
		}
	}

	private void RestartShowTimer(int delayMs) {
		showTimer.Stop();
		showTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(16, delayMs));
		showTimer.Start();
	}

	private void OpenPopup(string text, int durationMs) {
		ToolTip tip = EnsureToolTip();
		if (contentBlock is not null) {
			contentBlock.Text = text;
		}

		AttachWindowDeactivated();
		// 先关闭再打开，确保 PlacementMode.Mouse 按当前实时光标坐标重新定位
		if (tip.IsOpen) {
			tip.IsOpen = false;
		}
		tip.PlacementTarget = owner;
		tip.Placement = PlacementMode.Mouse;
		tip.IsOpen = true;

		autoHideTimer.Stop();
		autoHideTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1000, durationMs));
		autoHideTimer.Start();
	}

	private void ClosePopupOnly() {
		if (toolTip is not null && toolTip.IsOpen) {
			toolTip.IsOpen = false;
		}
	}

	private ToolTip EnsureToolTip() {
		if (toolTip is null) {
			contentBlock = new TextBlock {
				TextWrapping = TextWrapping.Wrap,
				MaxWidth = 480.0,
			};
			toolTip = new ToolTip {
				PlacementTarget = owner,
				Placement = PlacementMode.Mouse,
				StaysOpen = true,
				IsHitTestVisible = false,
				Focusable = false,
				Content = contentBlock,
			};
		}
		return toolTip;
	}

	private void AttachWindowDeactivated() {
		Window? win = Window.GetWindow(owner);
		if (ReferenceEquals(win, subscribedWindow)) {
			return;
		}
		DetachWindowDeactivated();
		if (win is not null) {
			subscribedWindow = win;
			subscribedWindow.Deactivated += OnWindowDeactivated;
		}
	}

	private void DetachWindowDeactivated() {
		if (subscribedWindow is not null) {
			subscribedWindow.Deactivated -= OnWindowDeactivated;
			subscribedWindow = null;
		}
	}
}
