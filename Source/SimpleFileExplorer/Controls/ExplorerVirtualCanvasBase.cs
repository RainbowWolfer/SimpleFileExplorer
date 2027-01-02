using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SimpleFileExplorer.Controls;

/// <summary>
/// 四个自研像素级虚拟化文件视图（详细信息 / 缩略图 / 瀑布流 / 此电脑）的公共抽象基类：
/// 统一托管 <see cref="IScrollInfo"/> 视口与滚动协议、文档坐标虚线框选状态机与边缘自动平滑滚屏、
/// 屏幕像素安全换算，以及冻结画刷/画笔与公共主题色板基类。
/// </summary>
public abstract class ExplorerVirtualCanvasBase : FrameworkElement, IScrollInfo {
	protected const double MarqueeStartThreshold = 4.0;

	protected Size extent;
	protected Size viewport;

	protected bool isMarqueeCandidate;
	protected bool isMarqueeDragging;
	protected bool marqueeInvertBaseline;
	protected bool[] marqueeBaseline = [];
	protected bool[] marqueeHitMask = [];
	protected int marqueePrevHitMin = -1;
	protected int marqueePrevHitMax = -1;
	protected Point marqueeMouseDownScreen;
	protected Point marqueeStartDoc;
	protected Point marqueeCurrentScreen;
	private DispatcherTimer? autoScrollTimer;

	#region IScrollInfo

	public bool CanVerticallyScroll { get; set; }

	public bool CanHorizontallyScroll { get; set; }

	public double ExtentWidth => extent.Width;

	public double ExtentHeight => extent.Height;

	public double ViewportWidth => viewport.Width;

	public double ViewportHeight => viewport.Height;

	public double HorizontalOffset { get; protected set; }

	public double VerticalOffset { get; protected set; }

	public ScrollViewer? ScrollOwner { get; set; }

	protected virtual bool SupportsHorizontalScroll => false;

	protected virtual double VerticalLineStep => 36.0;

	protected virtual double HorizontalLineStep => 24.0;

	protected virtual double HorizontalWheelStep => 64.0;

	protected virtual double VerticalPageStep => Math.Max(96.0, viewport.Height - 48.0);

	protected virtual double VerticalWheelStep => 72.0;

	public void LineUp() => SetVerticalOffset(VerticalOffset - VerticalLineStep);

	public void LineDown() => SetVerticalOffset(VerticalOffset + VerticalLineStep);

	public void LineLeft() {
		if (SupportsHorizontalScroll) {
			SetHorizontalOffset(HorizontalOffset - HorizontalLineStep);
		}
	}

	public void LineRight() {
		if (SupportsHorizontalScroll) {
			SetHorizontalOffset(HorizontalOffset + HorizontalLineStep);
		}
	}

	public void PageUp() => SetVerticalOffset(VerticalOffset - VerticalPageStep);

	public void PageDown() => SetVerticalOffset(VerticalOffset + VerticalPageStep);

	public void PageLeft() {
		if (SupportsHorizontalScroll) {
			SetHorizontalOffset(HorizontalOffset - viewport.Width);
		}
	}

	public void PageRight() {
		if (SupportsHorizontalScroll) {
			SetHorizontalOffset(HorizontalOffset + viewport.Width);
		}
	}

	public void MouseWheelUp() {
		if (SupportsHorizontalScroll && (Keyboard.Modifiers & ModifierKeys.Shift) != 0) {
			MouseWheelLeft();
			return;
		}
		SetVerticalOffset(VerticalOffset - VerticalWheelStep);
	}

	public void MouseWheelDown() {
		if (SupportsHorizontalScroll && (Keyboard.Modifiers & ModifierKeys.Shift) != 0) {
			MouseWheelRight();
			return;
		}
		SetVerticalOffset(VerticalOffset + VerticalWheelStep);
	}

	public void MouseWheelLeft() {
		if (SupportsHorizontalScroll) {
			SetHorizontalOffset(HorizontalOffset - HorizontalWheelStep);
		}
	}

	public void MouseWheelRight() {
		if (SupportsHorizontalScroll) {
			SetHorizontalOffset(HorizontalOffset + HorizontalWheelStep);
		}
	}

	public void SetHorizontalOffset(double offset) {
		if (!SupportsHorizontalScroll) {
			return;
		}
		double max = Math.Max(0.0, extent.Width - viewport.Width);
		double clamped = Math.Clamp(double.IsNaN(offset) ? 0.0 : offset, 0.0, max);
		if (Math.Abs(clamped - HorizontalOffset) > 0.01) {
			HorizontalOffset = clamped;
			ScrollOwner?.InvalidateScrollInfo();
			InvalidateVisual();
			OnHorizontalOffsetChanged();
		}
	}

	public void SetVerticalOffset(double offset) {
		OnBeforeSetVerticalOffset();
		double max = Math.Max(0.0, extent.Height - viewport.Height);
		double clamped = Math.Clamp(double.IsNaN(offset) ? 0.0 : offset, 0.0, max);
		if (Math.Abs(clamped - VerticalOffset) > 0.01) {
			VerticalOffset = clamped;
			OnVerticalOffsetChangedBeforeNotify();
			ScrollOwner?.InvalidateScrollInfo();
			InvalidateVisual();
			OnVerticalOffsetChangedAfterNotify();
		} else {
			OnVerticalOffsetUnchanged(clamped);
		}
	}

	public Rect MakeVisible(Visual visual, Rect rectangle) => rectangle;

	protected virtual void OnBeforeSetVerticalOffset() {
	}

	protected virtual void OnVerticalOffsetChangedBeforeNotify() {
	}

	protected virtual void OnVerticalOffsetChangedAfterNotify() {
	}

	protected virtual void OnVerticalOffsetUnchanged(double clampedOffset) {
	}

	protected virtual void OnHorizontalOffsetChanged() {
	}

	#endregion

	#region Marquee Selection & Edge Auto-Scroll

	protected abstract FileSelectionModel? MarqueeSelectionModel { get; }

	protected virtual double MarqueeTopBound => 0.0;

	protected virtual bool ClampMarqueeLeftRightToViewport => true;

	protected virtual double MarqueeAutoScrollMinStep => 8.0;

	protected virtual bool NotifySelectionModelMarqueeEnd => true;

	protected abstract void UpdateMarqueeSelectionCore(Point currentScreenPos);

	protected virtual void OnAfterFinishMarqueeDrag() {
	}

	protected Point ScreenToMarqueeDocumentPoint(Point screenPoint) => new(
		screenPoint.X + (SupportsHorizontalScroll ? HorizontalOffset : 0.0),
		screenPoint.Y - MarqueeTopBound + VerticalOffset
	);

	protected void BeginMarqueeCandidate(Point screenPos, bool invertBaseline) {
		FileSelectionModel? sel = MarqueeSelectionModel;
		if (sel is null) {
			return;
		}
		isMarqueeCandidate = true;
		isMarqueeDragging = false;
		marqueeInvertBaseline = invertBaseline;
		marqueeBaseline = invertBaseline ? sel.CaptureBaselineSnapshot() : [];
		marqueeMouseDownScreen = screenPos;
		marqueeCurrentScreen = screenPos;
		marqueeStartDoc = ScreenToMarqueeDocumentPoint(screenPos);
		_ = CaptureMouse();
	}

	protected void PrepareMarqueeHitMask(int itemCount, int minCapacity = 256) {
		if (marqueeHitMask.Length < itemCount) {
			marqueeHitMask = new bool[Math.Max(itemCount, minCapacity)];
			marqueePrevHitMin = -1;
			marqueePrevHitMax = -1;
		} else if (marqueePrevHitMin >= 0 && marqueePrevHitMax >= marqueePrevHitMin) {
			int clrLo = Math.Clamp(marqueePrevHitMin, 0, itemCount - 1);
			int clrHi = Math.Clamp(marqueePrevHitMax, clrLo, itemCount - 1);
			Array.Clear(marqueeHitMask, clrLo, clrHi - clrLo + 1);
		}
	}

	protected Rect GetCurrentMarqueeScreenRect() {
		double topBound = MarqueeTopBound;
		double startScreenX = SupportsHorizontalScroll ? (marqueeStartDoc.X - HorizontalOffset) : marqueeStartDoc.X;
		double startScreenY = marqueeStartDoc.Y - VerticalOffset + topBound;

		double left = Math.Min(startScreenX, marqueeCurrentScreen.X);
		double right = Math.Max(startScreenX, marqueeCurrentScreen.X);
		if (ClampMarqueeLeftRightToViewport) {
			left = Math.Max(0.0, left);
			right = Math.Min(RenderSize.Width, right);
		}
		double top = Math.Max(topBound, Math.Min(startScreenY, marqueeCurrentScreen.Y));
		double bottom = Math.Min(RenderSize.Height, Math.Max(startScreenY, marqueeCurrentScreen.Y));
		return new Rect(left, top, Math.Max(0.0, right - left), Math.Max(0.0, bottom - top));
	}

	protected void UpdateAutoScrollTimer(Point pos) {
		double topBound = MarqueeTopBound;
		bool needVerticalScroll = pos.Y < topBound || pos.Y > RenderSize.Height;
		bool needHorizontalScroll = SupportsHorizontalScroll && (pos.X < 0.0 || pos.X > RenderSize.Width);
		if (!needVerticalScroll && !needHorizontalScroll) {
			StopAutoScrollTimer();
			return;
		}

		if (autoScrollTimer is null) {
			autoScrollTimer = new DispatcherTimer(DispatcherPriority.Render) {
				Interval = TimeSpan.FromMilliseconds(16),
			};
			autoScrollTimer.Tick += OnAutoScrollTick;
		}

		if (!autoScrollTimer.IsEnabled) {
			autoScrollTimer.Start();
		}
	}

	private void OnAutoScrollTick(object? sender, EventArgs e) {
		if (!isMarqueeDragging) {
			StopAutoScrollTimer();
			return;
		}

		double topBound = MarqueeTopBound;
		double minStep = MarqueeAutoScrollMinStep;
		double dy = 0.0;
		if (marqueeCurrentScreen.Y < topBound) {
			double dist = Math.Min(120.0, topBound - marqueeCurrentScreen.Y);
			dy = -Math.Max(minStep, dist * 0.35);
		} else if (marqueeCurrentScreen.Y > RenderSize.Height) {
			double dist = Math.Min(120.0, marqueeCurrentScreen.Y - RenderSize.Height);
			dy = Math.Max(minStep, dist * 0.35);
		}

		if (Math.Abs(dy) > 0.1) {
			SetVerticalOffset(VerticalOffset + dy);
		}

		if (SupportsHorizontalScroll) {
			double dx = 0.0;
			if (marqueeCurrentScreen.X < 0.0) {
				dx = -Math.Max(6.0, Math.Min(100.0, -marqueeCurrentScreen.X) * 0.3);
			} else if (marqueeCurrentScreen.X > RenderSize.Width) {
				dx = Math.Max(6.0, Math.Min(100.0, marqueeCurrentScreen.X - RenderSize.Width) * 0.3);
			}
			if (Math.Abs(dx) > 0.1) {
				SetHorizontalOffset(HorizontalOffset + dx);
			}
		}

		UpdateMarqueeSelectionCore(marqueeCurrentScreen);
		InvalidateVisual();
	}

	protected void StopAutoScrollTimer() {
		if (autoScrollTimer is not null) {
			autoScrollTimer.Stop();
			autoScrollTimer.Tick -= OnAutoScrollTick;
			autoScrollTimer = null;
		}
	}

	protected void FinishMarqueeDrag() {
		StopAutoScrollTimer();
		isMarqueeCandidate = false;
		bool wasDragging = isMarqueeDragging;
		isMarqueeDragging = false;
		marqueeBaseline = [];
		if (marqueePrevHitMin >= 0 && marqueePrevHitMax >= marqueePrevHitMin && marqueeHitMask.Length > 0) {
			int clrLo = Math.Clamp(marqueePrevHitMin, 0, marqueeHitMask.Length - 1);
			int clrHi = Math.Clamp(marqueePrevHitMax, clrLo, marqueeHitMask.Length - 1);
			Array.Clear(marqueeHitMask, clrLo, clrHi - clrLo + 1);
		}
		marqueePrevHitMin = -1;
		marqueePrevHitMax = -1;
		if (IsMouseCaptured) {
			ReleaseMouseCapture();
		}
		if (NotifySelectionModelMarqueeEnd) {
			MarqueeSelectionModel?.SetMarqueeSelecting(false);
		}
		OnAfterFinishMarqueeDrag();
		if (wasDragging) {
			InvalidateVisual();
		}
	}

	#endregion

	#region Shared Helpers & Palette Base

	protected Point SafePointToScreenPixels(Point localPoint) {
		try {
			return PointToScreen(localPoint);
		} catch {
			return localPoint;
		}
	}

	internal static SolidColorBrush CreateFrozenBrush(Color color) {
		SolidColorBrush brush = new(color);
		brush.Freeze();
		return brush;
	}

	internal static Pen CreateFrozenPen(Color color, double thickness) {
		Pen pen = new(CreateFrozenBrush(color), thickness);
		pen.Freeze();
		return pen;
	}

	protected abstract class ExplorerPaletteBrushesBase {
		public SolidColorBrush Surface { get; }
		public SolidColorBrush RowHover { get; }
		public SolidColorBrush MarqueeFill { get; }
		public SolidColorBrush DropTargetFill { get; }
		public SolidColorBrush TextPrimary { get; }
		public SolidColorBrush TextSecondary { get; }
		public SolidColorBrush TextMuted { get; }
		public SolidColorBrush Accent { get; }
		public SolidColorBrush WarningIcon { get; }
		public SolidColorBrush HighlightStrongBg { get; }
		public SolidColorBrush HighlightStrongText { get; }
		public SolidColorBrush HighlightSoftBg { get; }
		public SolidColorBrush HighlightSoftText { get; }

		public Pen FocusOutlinePen { get; }
		public Pen MarqueeBorderPen { get; }
		public Pen DropTargetPen { get; }

		protected ExplorerPaletteBrushesBase(
			ExplorerPalette p,
			bool isDark,
			byte focusOutlineAlpha = 140,
			double focusOutlineThickness = 1.0,
			double dropTargetThickness = 1.5
		) {
			Surface = CreateFrozenBrush(p.Surface);
			RowHover = CreateFrozenBrush(p.RowHover);
			MarqueeFill = CreateFrozenBrush(p.SelectionMarqueeFill);
			DropTargetFill = CreateFrozenBrush(Color.FromArgb((byte)(isDark ? 64 : 44), p.Accent.R, p.Accent.G, p.Accent.B));
			TextPrimary = CreateFrozenBrush(p.TextPrimary);
			TextSecondary = CreateFrozenBrush(p.TextSecondary);
			TextMuted = CreateFrozenBrush(p.TextMuted);
			Accent = CreateFrozenBrush(p.Accent);
			WarningIcon = CreateFrozenBrush(isDark ? Color.FromRgb(251, 191, 36) : Color.FromRgb(217, 119, 6));
			HighlightStrongBg = CreateFrozenBrush(isDark ? Color.FromRgb(234, 179, 8) : Color.FromRgb(253, 224, 71));
			HighlightStrongText = CreateFrozenBrush(Color.FromRgb(17, 24, 39));
			HighlightSoftBg = CreateFrozenBrush(isDark ? Color.FromRgb(90, 70, 20) : Color.FromRgb(254, 240, 138));
			HighlightSoftText = CreateFrozenBrush(isDark ? Color.FromRgb(254, 240, 138) : Color.FromRgb(113, 63, 18));

			FocusOutlinePen = CreateFrozenPen(Color.FromArgb(focusOutlineAlpha, p.Accent.R, p.Accent.G, p.Accent.B), focusOutlineThickness);
			MarqueeBorderPen = CreateFrozenPen(p.SelectionMarqueeStroke, 1.0);
			DropTargetPen = CreateFrozenPen(p.Accent, dropTargetThickness);
		}
	}

	protected abstract class ExplorerFilePaletteBrushesBase : ExplorerPaletteBrushesBase {
		public SolidColorBrush DangerText { get; }
		public SolidColorBrush GitModified { get; }
		public SolidColorBrush GitAdded { get; }
		public SolidColorBrush GitUntracked { get; }
		public SolidColorBrush GitDeleted { get; }

		private readonly SolidColorBrush folderTint;
		private readonly SolidColorBrush driveTint;
		private readonly SolidColorBrush codeTint;
		private readonly SolidColorBrush configTint;
		private readonly SolidColorBrush dataTint;
		private readonly SolidColorBrush documentTint;
		private readonly SolidColorBrush archiveTint;
		private readonly SolidColorBrush mediaTint;
		private readonly SolidColorBrush executableTint;

		protected ExplorerFilePaletteBrushesBase(
			ExplorerPalette p,
			bool isDark,
			byte focusOutlineAlpha = 140,
			double focusOutlineThickness = 1.0,
			double dropTargetThickness = 1.5
		) : base(p, isDark, focusOutlineAlpha, focusOutlineThickness, dropTargetThickness) {
			DangerText = CreateFrozenBrush(isDark ? Color.FromRgb(248, 113, 113) : Color.FromRgb(220, 38, 38));
			GitModified = CreateFrozenBrush(isDark ? Color.FromRgb(251, 191, 36) : Color.FromRgb(180, 83, 9));
			GitAdded = CreateFrozenBrush(isDark ? Color.FromRgb(52, 211, 153) : Color.FromRgb(21, 128, 61));
			GitUntracked = CreateFrozenBrush(isDark ? Color.FromRgb(96, 165, 250) : Color.FromRgb(37, 99, 235));
			GitDeleted = CreateFrozenBrush(isDark ? Color.FromRgb(248, 113, 113) : Color.FromRgb(220, 38, 38));

			folderTint = CreateFrozenBrush(p.FolderIcon);
			driveTint = CreateFrozenBrush(p.Accent);
			codeTint = CreateFrozenBrush(isDark ? Color.FromRgb(56, 189, 248) : Color.FromRgb(2, 132, 199));
			configTint = CreateFrozenBrush(isDark ? Color.FromRgb(148, 163, 184) : Color.FromRgb(100, 116, 139));
			dataTint = CreateFrozenBrush(isDark ? Color.FromRgb(52, 211, 153) : Color.FromRgb(21, 128, 61));
			documentTint = CreateFrozenBrush(isDark ? Color.FromRgb(147, 197, 253) : Color.FromRgb(37, 99, 235));
			archiveTint = CreateFrozenBrush(isDark ? Color.FromRgb(251, 146, 60) : Color.FromRgb(194, 65, 12));
			mediaTint = CreateFrozenBrush(isDark ? Color.FromRgb(244, 114, 182) : Color.FromRgb(190, 24, 93));
			executableTint = CreateFrozenBrush(isDark ? Color.FromRgb(192, 132, 252) : Color.FromRgb(126, 34, 206));
		}

		public Brush GetIconTintBrush(FileIconTintKind kind) => kind switch {
			FileIconTintKind.Folder => folderTint,
			FileIconTintKind.Drive => driveTint,
			FileIconTintKind.Code => codeTint,
			FileIconTintKind.Config => configTint,
			FileIconTintKind.Data => dataTint,
			FileIconTintKind.Document => documentTint,
			FileIconTintKind.Archive => archiveTint,
			FileIconTintKind.Media => mediaTint,
			FileIconTintKind.Executable => executableTint,
			FileIconTintKind.Warning => WarningIcon,
			_ => TextSecondary,
		};
	}

	#endregion
}
