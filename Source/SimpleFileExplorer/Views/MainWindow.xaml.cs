using RW.Common.WPF.Helpers;
using RW.Icons;
using SimpleFileExplorer.Controls;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Controls;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.Utilities;
using SimpleFileExplorer.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace SimpleFileExplorer.Views;

public partial class MainWindow : WindowBase {
	private const double TabDragThresholdDip = 12.0;
	private const double DefaultFilterBoxWidth = 240.0;

	private const string InternalTabReorderDragFormat = "SimpleFileExplorer.InternalTabReorder";

	private readonly MainWindowViewModel viewModel;
	private ExplorerTabViewModel? draggingTab;
	private ExplorerTabViewModel? oleDraggingTab;
	private bool isOleTabOverTabStrip;
	private Border? draggingTabBorder;
	private Point tabMouseDownInStrip;
	private bool isTabDragging;
	private int pendingTabInsertSlot = -1;
	private TabDropInsertAdorner? tabDropInsertAdorner;
	private AdornerLayer? tabDropAdornerLayer;
	private DispatcherTimer? tabDragHoverSwitchTimer;
	private ExplorerTabViewModel? pendingDragSwitchTab;
	private Border? highlightedDropTabBorder;
	private double rememberedSidebarWidth = 248.0;
	private double rememberedFilterBoxWidth = DefaultFilterBoxWidth;
	private double rememberedPreviewPaneWidth = 360.0;
	private double rememberedPreviewPaneHeight = 240.0;
	private PreviewPaneDockPosition appliedPreviewDockPosition = PreviewPaneDockPosition.Right;
	private QuickLookWindow? activeQuickLookWindow;
	private double? rememberedQuickLookWidth;
	private double? rememberedQuickLookHeight;
	private bool forceFocusNextWorkspaceSync;
	private readonly SmoothHorizontalScrollController tabStripSmoothScroll;

	public MainWindow() : this(new MainWindowViewModel(), restoreWindowPlacement: false) {
	}

	internal MainWindow(MainWindowViewModel viewModel, bool restoreWindowPlacement) {
		this.viewModel = viewModel;
		InitializeComponent();
		tabStripSmoothScroll = new SmoothHorizontalScrollController(TabStripScroller, wheelStepScale: 0.75);
		DataContext = viewModel;

		if (restoreWindowPlacement) {
			ApplySavedWindowPlacement();
		}

		this.viewModel.QueryCurrentScrollOffsets = () => this.viewModel.IsThisPcSpecialView
			? FileThisPcView.GetScrollOffsets()
			: (this.viewModel.IsThumbnailsView
				? FileThumbnailsView.GetScrollOffsets()
				: (this.viewModel.IsWaterfallView
					? FileWaterfallView.GetScrollOffsets()
					: FileDetailsView.GetScrollOffsets()));
		this.viewModel.QueryOwnerHwnd = () => new WindowInteropHelper(this).Handle;
		this.viewModel.QueryPixelsPerDip = () => VisualTreeHelper.GetDpi(this).PixelsPerDip;
		this.viewModel.QueryIsUserInteracting = () => RenameOverlay.IsEditing
			|| FileDetailsView.IsPointerInteracting
			|| FileThumbnailsView.IsPointerInteracting
			|| FileWaterfallView.IsPointerInteracting
			|| FileThisPcView.IsPointerInteracting;
		this.viewModel.ApplyScrollOffsetsRequested += (h, v) => {
			if (this.viewModel.IsThisPcSpecialView) {
				FileThisPcView.SetScrollOffsets(h, v);
			} else if (this.viewModel.IsThumbnailsView) {
				FileThumbnailsView.SetScrollOffsets(h, v);
			} else if (this.viewModel.IsWaterfallView) {
				FileWaterfallView.SetScrollOffsets(h, v);
			} else {
				FileDetailsView.SetScrollOffsets(h, v);
			}
		};
		this.viewModel.ScrollRowIntoViewRequested += idx => {
			if (this.viewModel.IsThisPcSpecialView) {
				FileThisPcView.ScrollRowIntoView(idx);
			} else if (this.viewModel.IsThumbnailsView) {
				FileThumbnailsView.ScrollRowIntoView(idx);
			} else if (this.viewModel.IsWaterfallView) {
				FileWaterfallView.ScrollRowIntoView(idx);
			} else {
				FileDetailsView.ScrollRowIntoView(idx);
			}
		};
		this.viewModel.RequestInlineRenameForPath += BeginInlineRenameForFullPath;
		this.viewModel.CancelInlineRenameRequested += () => RenameOverlay.CancelEdit(returnFocusToList: false);
		this.viewModel.AnimateTabCloseRequested = AnimateTabCloseHeader;
		this.viewModel.ActiveTabIndexChanged += ScrollTabIndexIntoView;
		this.viewModel.PreviewPaneOpenStateChanged += ApplyPreviewPaneLayout;
		this.viewModel.PreviewPaneLayoutChanged += () => {
			ApplyPreviewPaneLayout(this.viewModel.IsPreviewPaneOpen);
			ApplyFilterBoxResponsiveWidth();
		};
		this.viewModel.ChromeLayoutChanged += ApplyChromeBarLayout;
		this.viewModel.QuickLookToggleRequested += ToggleQuickLookWindow;
		this.viewModel.QuickLookSelectionSynced += OnQuickLookSelectionSynced;
		this.viewModel.PreviewHandlesReleaseRequested += paths => activeQuickLookWindow?.ReleaseHandlesUnderPaths(paths);
		this.viewModel.ActiveViewModeChanged += _ => {
			this.viewModel.UpdateTypeAheadStatus(string.Empty, hasMatch: false);
			FocusActiveItemsViewIfAppropriate(forceEvenIfTreeFocused: true);
		};
		this.viewModel.WorkspaceSurfaceSynced += () => {
			bool forceFocus = forceFocusNextWorkspaceSync;
			forceFocusNextWorkspaceSync = false;
			FocusActiveItemsViewIfAppropriate(forceEvenIfTreeFocused: forceFocus);
		};
		ApplyChromeBarLayout();
		ApplyPreviewPaneLayout(this.viewModel.IsPreviewPaneOpen);
		Loaded += (_, _) => {
			PromoteSnapLayoutHookToTop();
			if (this.viewModel.ActiveTab is not null) {
				int idx = this.viewModel.Tabs.IndexOf(this.viewModel.ActiveTab);
				if (idx >= 0) {
					ScrollTabIndexIntoView(idx);
				}
			}
			FocusActiveItemsViewIfAppropriate(forceEvenIfTreeFocused: false);
		};
		Activated += (_, _) => {
			if (Keyboard.FocusedElement is null || ReferenceEquals(Keyboard.FocusedElement, this)) {
				FocusActiveItemsViewIfAppropriate(forceEvenIfTreeFocused: false);
			}
		};

		this.viewModel.TreeFocusRequested += OnTreeFocusRequested;
		FolderTreeView.NavigateRequested += loc => _ = this.viewModel.NavigateActiveTabAsync(loc, recordHistory: true, selectChildFullPath: null, syncTree: false);
		FolderTreeView.OpenInNewTabRequested += (loc, fromQa) => _ = this.viewModel.OpenNewTabFromTreeNode(loc, fromQa);
		FolderTreeView.FilesDropped += ScheduleIncomingFileDrop;
		FolderTreeView.QuickAccessPinDropped += req => this.viewModel.PinDirectoriesToQuickAccessAt(req.DirectoryPaths, req.InsertIndex);
		FolderTreeView.NodeContextMenuRequested += OnTreeNodeContextMenuRequested;
		FolderTreeView.TypeAheadStateChanged += this.viewModel.UpdateTypeAheadStatus;
		this.viewModel.RecentLocationsPopupRequested += OnRecentLocationsPopupRequested;
		this.viewModel.UndoToastRequested += OnUndoToastRequested;

		FileDetailsView.ItemActivated += this.viewModel.ActivateItem;
		FileDetailsView.OpenInNewTabRequested += loc => _ = this.viewModel.OpenNewTab(loc, activate: true);
		FileDetailsView.NavigateUpRequested += this.viewModel.GoUp;
		FileDetailsView.SortColumnClicked += this.viewModel.ApplyColumnSort;
		FileDetailsView.FontZoomStepRequested += this.viewModel.AdjustListFontSize;
		FileDetailsView.ViewportOrLayoutChanged += SyncRenameOverlayPosition;
		FileDetailsView.FilesDropped += ScheduleIncomingFileDrop;
		FileDetailsView.ContextMenuRequested += OnDetailsContextMenuRequested;
		FileDetailsView.CalculateFolderSizesRequested += () => _ = this.viewModel.CalculateAllFolderSizesInActiveTabAsync();
		FileDetailsView.ManageNtfsIndexRequested += () => this.viewModel.ShowSettingsAtCategory(Dialogs.SettingsCategoryKeys.NtfsIndex);
		FileDetailsView.ClearCurrentFolderSizeCacheRequested += this.viewModel.ClearCurrentDirectoryFolderSizeCache;
		FileDetailsView.ClearAllFolderSizeCacheRequested += this.viewModel.ClearAllFolderSizeCache;
		FileDetailsView.CalculateAllHashesRequested += () => _ = this.viewModel.CalculateAllFileHashesInActiveTabAsync();
		FileDetailsView.CalculateSelectedHashesRequested += () => _ = this.viewModel.CalculateSelectedFileHashesAsync();
		FileDetailsView.CopySelectedHashesRequested += this.viewModel.CopySelectedFileHashesToClipboard;
		FileDetailsView.ClearHashCacheRequested += this.viewModel.ClearAllFileHashCache;
		FileDetailsView.GroupToggleCollapseRequested += this.viewModel.ToggleGroupCollapsed;
		FileDetailsView.AllGroupsCollapseStateRequested += this.viewModel.SetAllGroupsCollapsed;
		FileDetailsView.GroupHeaderContextMenuRequested += OnGroupHeaderContextMenuRequested;
		FileDetailsView.TypeAheadStateChanged += this.viewModel.UpdateTypeAheadStatus;
		FileDetailsView.DragOutCompleted += effect => {
			if (effect == DragDropEffects.Move) {
				this.viewModel.RefreshCommand.Execute(null);
			}
		};

		FileThumbnailsView.ItemActivated += this.viewModel.ActivateItem;
		FileThumbnailsView.OpenInNewTabRequested += loc => _ = this.viewModel.OpenNewTab(loc, activate: true);
		FileThumbnailsView.NavigateUpRequested += this.viewModel.GoUp;
		FileThumbnailsView.CardZoomDeltaRequested += this.viewModel.AdjustThumbnailCardSizeDelta;
		FileThumbnailsView.ViewportOrLayoutChanged += SyncRenameOverlayPosition;
		FileThumbnailsView.FilesDropped += ScheduleIncomingFileDrop;
		FileThumbnailsView.ContextMenuRequested += OnDetailsContextMenuRequested;
		FileThumbnailsView.GroupToggleCollapseRequested += this.viewModel.ToggleGroupCollapsed;
		FileThumbnailsView.AllGroupsCollapseStateRequested += this.viewModel.SetAllGroupsCollapsed;
		FileThumbnailsView.GroupHeaderContextMenuRequested += OnGroupHeaderContextMenuRequested;
		FileThumbnailsView.TypeAheadStateChanged += this.viewModel.UpdateTypeAheadStatus;
		FileThumbnailsView.DragOutCompleted += effect => {
			if (effect == DragDropEffects.Move) {
				this.viewModel.RefreshCommand.Execute(null);
			}
		};

		FileWaterfallView.ItemActivated += this.viewModel.ActivateItem;
		FileWaterfallView.OpenInNewTabRequested += loc => _ = this.viewModel.OpenNewTab(loc, activate: true);
		FileWaterfallView.NavigateUpRequested += this.viewModel.GoUp;
		FileWaterfallView.BaseSizeZoomDeltaRequested += this.viewModel.AdjustWaterfallBaseSizeDelta;
		FileWaterfallView.ViewportOrLayoutChanged += SyncRenameOverlayPosition;
		FileWaterfallView.FilesDropped += ScheduleIncomingFileDrop;
		FileWaterfallView.ContextMenuRequested += OnDetailsContextMenuRequested;
		FileWaterfallView.GroupToggleCollapseRequested += this.viewModel.ToggleGroupCollapsed;
		FileWaterfallView.AllGroupsCollapseStateRequested += this.viewModel.SetAllGroupsCollapsed;
		FileWaterfallView.GroupHeaderContextMenuRequested += OnGroupHeaderContextMenuRequested;
		FileWaterfallView.TypeAheadStateChanged += this.viewModel.UpdateTypeAheadStatus;
		FileWaterfallView.DragOutCompleted += effect => {
			if (effect == DragDropEffects.Move) {
				this.viewModel.RefreshCommand.Execute(null);
			}
		};

		FileThisPcView.ItemActivated += this.viewModel.ActivateItem;
		FileThisPcView.OpenInNewTabRequested += loc => _ = this.viewModel.OpenNewTab(loc, activate: true);
		FileThisPcView.FilesDropped += ScheduleIncomingFileDrop;
		FileThisPcView.ContextMenuRequested += OnDetailsContextMenuRequested;
		FileThisPcView.GroupToggleCollapseRequested += this.viewModel.ToggleGroupCollapsed;
		FileThisPcView.AllGroupsCollapseStateRequested += this.viewModel.SetAllGroupsCollapsed;
		FileThisPcView.GroupHeaderContextMenuRequested += OnGroupHeaderContextMenuRequested;
		FileThisPcView.TypeAheadStateChanged += this.viewModel.UpdateTypeAheadStatus;

		RenameOverlay.RenameCommitted += (src, newName, stepDelta) => {
			string? nextTarget = stepDelta != 0
				? MainWindowViewModel.ResolveAdjacentRenameTargetPath(viewModel.CurrentEntries, src, stepDelta)
				: null;
			_ = this.viewModel.CommitInlineRenameAsync(src, newName, nextTarget);
		};
		RenameOverlay.AdjacentRenameRequested += (currentPath, stepDelta) => {
			string? nextTarget = MainWindowViewModel.ResolveAdjacentRenameTargetPath(viewModel.CurrentEntries, currentPath, stepDelta);
			if (!string.IsNullOrEmpty(nextTarget)) {
				BeginInlineRenameForFullPath(nextTarget);
			} else {
				FocusActiveItemsViewIfAppropriate(forceEvenIfTreeFocused: true);
			}
		};
		RenameOverlay.EditEnded += returnFocus => {
			FileDetailsView.EditingRowIndex = -1;
			FileThumbnailsView.EditingRowIndex = -1;
			FileWaterfallView.EditingRowIndex = -1;
			if (returnFocus) {
				FocusActiveItemsViewIfAppropriate(forceEvenIfTreeFocused: true);
			}
			this.viewModel.FlushDeferredDirectoryWatch();
		};

		AddressBar.BreadcrumbNavigateRequested += (loc, openNewTab) => {
			forceFocusNextWorkspaceSync = true;
			if (openNewTab) {
				_ = this.viewModel.OpenNewTab(loc, activate: true);
			} else {
				_ = this.viewModel.NavigateActiveTabAsync(loc, recordHistory: true, selectChildFullPath: null, syncTree: true);
			}
		};
		AddressBar.BreadcrumbContextMenuRequested += OnBreadcrumbContextMenuRequested;
		AddressBar.FilesDropped += ScheduleIncomingFileDrop;
		AddressBar.AddressSubmitHandler = raw => {
			if (this.viewModel.TrySubmitAddressInput(raw, out string? errorMessage)) {
				forceFocusNextWorkspaceSync = true;
				FocusActiveItemsViewIfAppropriate(forceEvenIfTreeFocused: true);
				return new AddressSubmitOutcome(Accepted: true);
			}
			return new AddressSubmitOutcome(Accepted: false, ErrorMessage: errorMessage);
		};
		AddressBar.EditCancelled += () => FocusActiveItemsViewIfAppropriate(forceEvenIfTreeFocused: true);
		AddressBar.PathCopied += this.viewModel.NotifyPathCopied;
		AddressBar.ConfigureBreadcrumbStyleRequested += () => this.viewModel.ShowSettingsAtCategory(Dialogs.SettingsCategoryKeys.UiSpacing);
		AddressBar.PromptCustomBreadcrumbSeparatorRequested += this.viewModel.PromptCustomBreadcrumbSeparator;

		FilterSearchBox.LiveFilterTextChanged += this.viewModel.ApplyLiveFilterToActiveTab;
		FilterSearchBox.RecursiveSearchSubmitted += query => {
			bool keepSearchBoxFocus = FilterSearchBox.IsKeyboardFocusWithin;
			if (!keepSearchBoxFocus) {
				forceFocusNextWorkspaceSync = true;
			}
			_ = this.viewModel.StartRecursiveSearchInActiveTabAsync(query);
			if (!keepSearchBoxFocus) {
				FocusActiveItemsViewIfAppropriate(forceEvenIfTreeFocused: true);
			}
		};
		FilterSearchBox.RecursiveSearchInNewTabSubmitted += query => {
			_ = this.viewModel.StartRecursiveSearchInNewTabAsync(query);
		};
		FilterSearchBox.StopSearchRequested += this.viewModel.StopActiveSearch;
		FilterSearchBox.ClearRequested += this.viewModel.ClearFilterOrExitSearch;
		FilterSearchBox.FocusResultsListRequested += FocusActiveItemsViewFromInputBox;
		FilterSearchBox.ConfigureCustomHideRulesRequested += () => this.viewModel.ShowSettingsAtCategory(Dialogs.SettingsCategoryKeys.CustomHideRules);
		this.viewModel.FocusSearchWorkbenchInputRequested += FocusWorkbenchQueryInput;
		RightPreviewPane.ForwardedMediaHostKeyDown += (_, args) => MainWindow_PreviewKeyDown(this, args);
		RightPreviewPane.FocusReturnRequested += () => FocusActiveItemsViewIfAppropriate(forceEvenIfTreeFocused: false);
		QuickJumpPalette.Closed += () => FocusActiveItemsViewIfAppropriate(forceEvenIfTreeFocused: true);

		Closing += MainWindow_Closing;
		Closed += MainWindow_Closed;
		SizeChanged += MainWindow_SizeChanged;
		StateChanged += MainWindow_StateChanged;
		SourceInitialized += MainWindow_SourceInitialized;
		UpdateWindowChromeStateVisuals();
		UpdateResponsiveChromeAndPanes();
	}

	private HwndSource? titleBarHookSource;
	private DispatcherTimer? maxButtonHoverPollTimer;
	private DispatcherTimer? deviceChangeDebounceTimer;
	private bool pendingDeviceChangeWasRemoval;
	private bool isMaxButtonHovered;
	private bool isMaxButtonPressed;

	private void MainWindow_SourceInitialized(object? sender, EventArgs e) {
		nint hwnd = new WindowInteropHelper(this).Handle;
		if (hwnd != 0) {
			titleBarHookSource = HwndSource.FromHwnd(hwnd);
			PromoteSnapLayoutHookToTop();
		}
		UpdateWindowChromeStateVisuals();
	}

	private void PromoteSnapLayoutHookToTop() {
		if (titleBarHookSource is null) {
			return;
		}
		titleBarHookSource.RemoveHook(TitleBarSnapLayoutWndProc);
		titleBarHookSource.AddHook(TitleBarSnapLayoutWndProc);
	}

	private void MainWindow_Closed(object? sender, EventArgs e) {
		StopMaxButtonHoverPollTimer();
		deviceChangeDebounceTimer?.Stop();
		titleBarHookSource?.RemoveHook(TitleBarSnapLayoutWndProc);
		titleBarHookSource = null;
	}

	protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi) {
		base.OnDpiChanged(oldDpi, newDpi);
		UpdateWindowChromeStateVisuals();
	}

	private void MainWindow_StateChanged(object? sender, EventArgs e) => UpdateWindowChromeStateVisuals();

	private void UpdateWindowChromeStateVisuals() {
		bool isMax = WindowState == WindowState.Maximized;
		TitleBarMaxRestoreIcon?.Icon = isMax ? IconNameEnum.SquareMultiple_Regular : IconNameEnum.Maximize_Regular;
		if (TitleBarMaxRestoreButton is not null) {
			System.Windows.Automation.AutomationProperties.SetName(
				TitleBarMaxRestoreButton,
				isMax ? "向下还原" : "最大化"
			);
		}

		if (WindowChromeRootBorder is null) {
			return;
		}
		if (!isMax) {
			WindowChromeRootBorder.Padding = new Thickness(0);
			return;
		}

		nint hwnd = new WindowInteropHelper(this).Handle;
		if (hwnd != 0 && GetWindowRect(hwnd, out NativeRect winRect)) {
			nint hMon = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
			NativeMonitorInfo monInfo = new() { cbSize = Marshal.SizeOf<NativeMonitorInfo>() };
			if (hMon != 0 && GetMonitorInfoW(hMon, ref monInfo)) {
				DpiScale dpi = VisualTreeHelper.GetDpi(this);
				double sx = dpi.DpiScaleX > 0.0 ? dpi.DpiScaleX : 1.0;
				double sy = dpi.DpiScaleY > 0.0 ? dpi.DpiScaleY : 1.0;
				double left = Math.Clamp((monInfo.rcWork.Left - winRect.Left) / sx, 0.0, 20.0);
				double top = Math.Clamp((monInfo.rcWork.Top - winRect.Top) / sy, 0.0, 20.0);
				double right = Math.Clamp((winRect.Right - monInfo.rcWork.Right) / sx, 0.0, 20.0);
				double bottom = Math.Clamp((winRect.Bottom - monInfo.rcWork.Bottom) / sy, 0.0, 20.0);
				WindowChromeRootBorder.Padding = new Thickness(left, top, right, bottom);
				return;
			}
		}

		Thickness fallback = SystemParameters.WindowResizeBorderThickness;
		WindowChromeRootBorder.Padding = new Thickness(fallback.Left + 3, fallback.Top + 3, fallback.Right + 3, fallback.Bottom + 3);
	}

	private void TitleBarAppIconButton_Click(object sender, RoutedEventArgs e) {
		Point screenPt = PointToScreen(new Point(0, 30));
		DpiScale dpi = VisualTreeHelper.GetDpi(this);
		Point dipScreenPt = new(
			dpi.DpiScaleX > 0 ? screenPt.X / dpi.DpiScaleX : screenPt.X,
			dpi.DpiScaleY > 0 ? screenPt.Y / dpi.DpiScaleY : screenPt.Y
		);
		SystemCommands.ShowSystemMenu(this, dipScreenPt);
	}

	private void TitleBarAppIconButton_MouseDoubleClick(object sender, MouseButtonEventArgs e) {
		if (e.ChangedButton == MouseButton.Left) {
			e.Handled = true;
			Close();
		}
	}

	private void TitleBarMinimizeButton_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

	private void TitleBarMaxRestoreButton_Click(object sender, RoutedEventArgs e) => ToggleWindowMaximizeRestore();

	private void ToggleWindowMaximizeRestore() {
		if (WindowState == WindowState.Maximized) {
			SystemCommands.RestoreWindow(this);
		} else {
			SystemCommands.MaximizeWindow(this);
		}
	}

	private void TitleBarCloseButton_Click(object sender, RoutedEventArgs e) => Close();

	private const int WmNcHitTest = 0x0084;
	private const int WmNcMouseMove = 0x00A0;
	private const int WmNcLButtonDown = 0x00A1;
	private const int WmNcLButtonUp = 0x00A2;
	private const int WmMouseMove = 0x0200;
	private const int WmDeviceChange = 0x0219;
	private const int WmNcMouseLeave = 0x02A2;
	private const int DbtDevNodesChanged = 0x0007;
	private const int DbtDeviceArrival = 0x8000;
	private const int DbtDeviceRemoveComplete = 0x8004;
	private const int HtMaxButton = 9;
	private const uint MonitorDefaultToNearest = 2;

	private nint TitleBarSnapLayoutWndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled) {
		switch (msg) {
			case WmDeviceChange: {
				int eventCode = (int)(wParam.ToInt64() & 0xFFFF);
				if (eventCode is DbtDeviceArrival or DbtDeviceRemoveComplete or DbtDevNodesChanged) {
					ScheduleDeviceChangeRefresh(isRemoval: eventCode == DbtDeviceRemoveComplete);
				}
				break;
			}

			case WmNcHitTest:
				if (IsScreenPointInsideMaxRestoreButton(lParam)) {
					handled = true;
					return new nint(HtMaxButton);
				}
				break;

			case WmNcMouseMove: {
				int hitTest = (int)(wParam.ToInt64() & 0xFFFF);
				if (hitTest == HtMaxButton) {
					ApplyMaxRestoreButtonVisualState(hovered: true, pressed: isMaxButtonPressed);
				} else if (isMaxButtonHovered || isMaxButtonPressed) {
					ApplyMaxRestoreButtonVisualState(hovered: false, pressed: false);
				}
				break;
			}

			case WmNcLButtonDown: {
				int hitTest = (int)(wParam.ToInt64() & 0xFFFF);
				if (hitTest == HtMaxButton) {
					ApplyMaxRestoreButtonVisualState(hovered: true, pressed: true);
					handled = true;
					return nint.Zero;
				}
				break;
			}

			case WmNcLButtonUp: {
				int hitTest = (int)(wParam.ToInt64() & 0xFFFF);
				if (hitTest == HtMaxButton) {
					bool wasPressedOnMax = isMaxButtonPressed;
					ApplyMaxRestoreButtonVisualState(hovered: true, pressed: false);
					if (wasPressedOnMax) {
						ToggleWindowMaximizeRestore();
					}
					handled = true;
					return nint.Zero;
				}
				if (isMaxButtonPressed) {
					ApplyMaxRestoreButtonVisualState(hovered: false, pressed: false);
				}
				break;
			}

			case WmNcMouseLeave:
				if (isMaxButtonHovered || isMaxButtonPressed) {
					ApplyMaxRestoreButtonVisualState(hovered: false, pressed: false);
				}
				break;

			case WmMouseMove:
				if (isMaxButtonHovered || isMaxButtonPressed) {
					ApplyMaxRestoreButtonVisualState(hovered: false, pressed: false);
				}
				break;
		}

		return nint.Zero;
	}

	private bool IsScreenPointInsideMaxRestoreButton(nint lParam) {
		long raw = lParam.ToInt64();
		int screenX = (short)(raw & 0xFFFF);
		int screenY = (short)((raw >> 16) & 0xFFFF);
		return IsScreenCoordinatesInsideMaxRestoreButton(screenX, screenY);
	}

	private bool IsScreenCoordinatesInsideMaxRestoreButton(int screenX, int screenY) {
		if (TitleBarMaxRestoreButton is null
			|| !TitleBarMaxRestoreButton.IsVisible
			|| TitleBarMaxRestoreButton.ActualWidth <= 0.0
			|| TitleBarMaxRestoreButton.ActualHeight <= 0.0
			|| ResizeMode is ResizeMode.NoResize or ResizeMode.CanMinimize
			|| PresentationSource.FromVisual(TitleBarMaxRestoreButton) is null) {
			return false;
		}

		try {
			Point pt = TitleBarMaxRestoreButton.PointFromScreen(new Point(screenX, screenY));
			// 常规窗口保留顶部 4 DIP 给 WindowChrome 上边框缩放热区，最大化时全高可命中
			double topResizeInset = WindowState == WindowState.Maximized ? 0.0 : 4.0;
			return pt.X >= 0.0
				&& pt.X < TitleBarMaxRestoreButton.ActualWidth
				&& pt.Y >= topResizeInset
				&& pt.Y < TitleBarMaxRestoreButton.ActualHeight;
		} catch (InvalidOperationException) {
			return false;
		}
	}

	private void EnsureMaxButtonHoverPollTimerRunning() {
		if (maxButtonHoverPollTimer is null) {
			maxButtonHoverPollTimer = new DispatcherTimer(DispatcherPriority.Background) {
				Interval = TimeSpan.FromMilliseconds(80),
			};
			maxButtonHoverPollTimer.Tick += (_, _) => {
				if (!isMaxButtonHovered && !isMaxButtonPressed) {
					StopMaxButtonHoverPollTimer();
					return;
				}
				if (!GetCursorPos(out NativePoint pt) || !IsScreenCoordinatesInsideMaxRestoreButton(pt.X, pt.Y)) {
					ApplyMaxRestoreButtonVisualState(hovered: false, pressed: false);
				}
			};
		}
		if (!maxButtonHoverPollTimer.IsEnabled) {
			maxButtonHoverPollTimer.Start();
		}
	}

	private void StopMaxButtonHoverPollTimer() {
		if (maxButtonHoverPollTimer is not null && maxButtonHoverPollTimer.IsEnabled) {
			maxButtonHoverPollTimer.Stop();
		}
	}

	private void ApplyMaxRestoreButtonVisualState(bool hovered, bool pressed) {
		if (isMaxButtonHovered == hovered && isMaxButtonPressed == pressed) {
			return;
		}
		isMaxButtonHovered = hovered;
		isMaxButtonPressed = pressed;

		if (hovered || pressed) {
			EnsureMaxButtonHoverPollTimerRunning();
		} else {
			StopMaxButtonHoverPollTimer();
		}

		if (TitleBarMaxRestoreButton is null) {
			return;
		}

		if (pressed) {
			TitleBarMaxRestoreButton.SetResourceReference(BackgroundProperty, "Brush.Surface.Pressed");
			TitleBarMaxRestoreButton.SetResourceReference(ForegroundProperty, "Brush.Text.Primary");
		} else if (hovered) {
			TitleBarMaxRestoreButton.SetResourceReference(BackgroundProperty, "Brush.Surface.Hover");
			TitleBarMaxRestoreButton.SetResourceReference(ForegroundProperty, "Brush.Text.Primary");
		} else {
			TitleBarMaxRestoreButton.ClearValue(BackgroundProperty);
			TitleBarMaxRestoreButton.ClearValue(ForegroundProperty);
		}
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct NativePoint {
		public int X;
		public int Y;
	}

	[DllImport("user32.dll")]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool GetCursorPos(out NativePoint lpPoint);

	[StructLayout(LayoutKind.Sequential)]
	private struct NativeRect {
		public int Left;
		public int Top;
		public int Right;
		public int Bottom;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct NativeMonitorInfo {
		public int cbSize;
		public NativeRect rcMonitor;
		public NativeRect rcWork;
		public uint dwFlags;
	}

	[DllImport("user32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool GetWindowRect(nint hWnd, out NativeRect lpRect);

	[DllImport("user32.dll")]
	private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool GetMonitorInfoW(nint hMonitor, ref NativeMonitorInfo lpmi);

	private void ApplySavedWindowPlacement() {
		ExplorerSessionModel session = ExplorerSessionService.Instance.Model;

		if (session.SidebarWidth is >= 136.0 and <= 520.0) {
			rememberedSidebarWidth = session.SidebarWidth;
			SidebarColumn.Width = new GridLength(session.SidebarWidth);
		}
		if (session.FilterBoxWidth is >= 148.0 and <= 640.0) {
			rememberedFilterBoxWidth = session.FilterBoxWidth;
		}
		if (session.PreviewPaneWidth is >= 220.0 and <= 720.0) {
			rememberedPreviewPaneWidth = session.PreviewPaneWidth;
		}
		if (session.PreviewPaneHeight is >= 140.0 and <= 640.0) {
			rememberedPreviewPaneHeight = session.PreviewPaneHeight;
		}

		Rect workArea = SystemParameters.WorkArea;
		if (session.WindowWidth >= MinWidth && session.WindowHeight >= MinHeight) {
			Width = Math.Min(session.WindowWidth, workArea.Width);
			Height = Math.Min(session.WindowHeight, workArea.Height);
		}

		if (session.WindowLeft is double savedLeft && session.WindowTop is double savedTop) {
			double vLeft = SystemParameters.VirtualScreenLeft;
			double vTop = SystemParameters.VirtualScreenTop;
			double vRight = vLeft + SystemParameters.VirtualScreenWidth;
			double vBottom = vTop + SystemParameters.VirtualScreenHeight;

			if (savedLeft + 120.0 <= vRight && savedLeft + Width - 120.0 >= vLeft
				&& savedTop + 60.0 <= vBottom && savedTop >= vTop) {
				WindowStartupLocation = WindowStartupLocation.Manual;
				Left = savedLeft;
				Top = savedTop;
			}
		}

		if (session.IsMaximized) {
			WindowState = WindowState.Maximized;
		}
	}

	private void MainWindow_Closing(object? sender, CancelEventArgs e) {
		CancelTabReorderDrag();
		viewModel.FinalizeAllClosingTabsImmediately();
		CloseQuickLookWindowIfOpen();
		RightPreviewPane.DisposeMediaResources();
		FileWaterfallView.DisposeMediaResources();
		// 关闭最后一个窗口前将完整几何尺寸、左树宽度、列宽及全部打开标签页落盘保存
		if (!AppManagerEx.Instance.IsIsolatedVerifySession && ExplorerWindowManager.Instance.WindowCount <= 1) {
			bool isMax = WindowState == WindowState.Maximized;
			Rect bounds = isMax && !RestoreBounds.IsEmpty ? RestoreBounds : new Rect(Left, Top, ActualWidth, ActualHeight);
			double currentSideForCheck = viewModel.IsSidebarVisible ? rememberedSidebarWidth : 0.0;
			bool isPreviewUnclampedByWindow = ActualWidth <= 0.0
				|| ActualWidth >= currentSideForCheck + 220.0 + rememberedPreviewPaneWidth + 18.0;
			double previewWidthToSave = viewModel.IsPreviewPaneOpen
				&& appliedPreviewDockPosition == PreviewPaneDockPosition.Right
				&& isPreviewUnclampedByWindow
				&& PreviewPaneColumn.ActualWidth >= 220.0
				? PreviewPaneColumn.ActualWidth
				: rememberedPreviewPaneWidth;
			bool isPreviewHeightUnclamped = ActualHeight <= 0.0
				|| WorkspaceContentGrid.ActualHeight >= rememberedPreviewPaneHeight + 150.0;
			double previewHeightToSave = viewModel.IsPreviewPaneOpen
				&& appliedPreviewDockPosition == PreviewPaneDockPosition.Bottom
				&& isPreviewHeightUnclamped
				&& PreviewPaneRow.ActualHeight >= 140.0
				? PreviewPaneRow.ActualHeight
				: rememberedPreviewPaneHeight;
			double filterBoxWidthToSave = FilterBoxColumn.ActualWidth >= 140.0
				&& (ActualWidth <= 0 || ActualWidth >= 860.0)
				? FilterBoxColumn.ActualWidth
				: rememberedFilterBoxWidth;
			bool isSidebarUnclampedByWindow = ActualWidth <= 0.0 || ActualWidth >= rememberedSidebarWidth + 244.0;
			double sidebarWidthToSave = viewModel.IsSidebarVisible
				&& isSidebarUnclampedByWindow
				&& SidebarColumn.ActualWidth >= 136.0
				? SidebarColumn.ActualWidth
				: rememberedSidebarWidth;
			viewModel.SaveFullWindowSession(
				bounds.Left,
				bounds.Top,
				bounds.Width,
				bounds.Height,
				isMax,
				sidebarWidthToSave,
				previewWidthToSave,
				previewHeightToSave,
				filterBoxWidthToSave
			);
		}
	}

	private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e) {
		if (WindowState == WindowState.Maximized) {
			UpdateWindowChromeStateVisuals();
		}
		UpdateResponsiveChromeAndPanes();
	}

	private void ToolbarLayoutGrid_SizeChanged(object sender, SizeChangedEventArgs e) {
		if (e.WidthChanged) {
			ApplyFilterBoxResponsiveWidth();
		}
	}

	private void OnTreeFocusRequested() {
		if (!viewModel.IsSidebarVisible) {
			viewModel.SetSidebarVisible(true);
		}
		_ = FolderTreeView.Focus();
		Keyboard.Focus(FolderTreeView);
	}

	private void SidebarGridSplitter_DragCompleted(object sender, DragCompletedEventArgs e) {
		if (viewModel.IsSidebarVisible && SidebarColumn.ActualWidth >= 136.0) {
			rememberedSidebarWidth = Math.Clamp(SidebarColumn.ActualWidth, 136.0, 520.0);
			ExplorerSessionService.Instance.Model.SidebarWidth = Math.Round(rememberedSidebarWidth);
		}
	}

	private void ApplySidebarVisibility() {
		if (SidebarColumn is null || SidebarBorder is null || SidebarGridSplitter is null || SidebarSplitterColumn is null) {
			return;
		}

		double winW = ActualWidth > 0.0 ? ActualWidth : (Width > 0.0 ? Width : 1080.0);
		double maxSidebarForWindow = Math.Max(136.0, Math.Min(520.0, winW - 244.0));
		bool visible = viewModel.IsSidebarVisible;
		if (!visible) {
			if (SidebarBorder.Visibility == Visibility.Visible
				&& SidebarColumn.ActualWidth >= 136.0
				&& winW >= rememberedSidebarWidth + 244.0) {
				rememberedSidebarWidth = Math.Clamp(SidebarColumn.ActualWidth, 136.0, 520.0);
			}
			SidebarBorder.Visibility = Visibility.Collapsed;
			SidebarGridSplitter.Visibility = Visibility.Collapsed;
			SidebarColumn.MinWidth = 0.0;
			SidebarColumn.MaxWidth = double.PositiveInfinity;
			SidebarColumn.Width = new GridLength(0.0);
			SidebarSplitterColumn.Width = new GridLength(0.0);
		} else {
			SidebarBorder.Visibility = Visibility.Visible;
			SidebarGridSplitter.Visibility = Visibility.Visible;
			SidebarColumn.MinWidth = 136.0;
			SidebarColumn.MaxWidth = maxSidebarForWindow;
			SidebarSplitterColumn.Width = new GridLength(1.0);
			SidebarColumn.Width = new GridLength(Math.Clamp(rememberedSidebarWidth, 136.0, maxSidebarForWindow));
		}
	}

	private void FilterBoxGridSplitter_DragDelta(object sender, DragDeltaEventArgs e) {
		if (FilterBoxColumn.ActualWidth >= 112.0) {
			rememberedFilterBoxWidth = Math.Clamp(FilterBoxColumn.ActualWidth, 148.0, 640.0);
		}
	}

	private void FilterBoxGridSplitter_DragCompleted(object sender, DragCompletedEventArgs e) {
		if (FilterBoxColumn.ActualWidth >= 112.0) {
			rememberedFilterBoxWidth = Math.Clamp(FilterBoxColumn.ActualWidth, 148.0, 640.0);
		}
		ExplorerSessionService.Instance.Model.FilterBoxWidth = Math.Round(rememberedFilterBoxWidth);
	}

	private void FilterBoxGridSplitter_MouseDoubleClick(object sender, MouseButtonEventArgs e) {
		rememberedFilterBoxWidth = DefaultFilterBoxWidth;
		ExplorerSessionService.Instance.Model.FilterBoxWidth = DefaultFilterBoxWidth;
		ApplyFilterBoxResponsiveWidth();
		e.Handled = true;
	}

	private void ApplyFilterBoxResponsiveWidth() {
		if (FilterBoxColumn is null) {
			return;
		}

		if (viewModel.IsFullCanvasWorkbenchTab) {
			FilterBoxColumn.MinWidth = 0.0;
			FilterBoxColumn.MaxWidth = 0.0;
			FilterBoxColumn.Width = new GridLength(0.0);
			if (FilterBoxGridSplitter is not null) {
				FilterBoxGridSplitter.Visibility = Visibility.Collapsed;
			}
			if (FilterSearchBox is not null) {
				FilterSearchBox.Visibility = Visibility.Collapsed;
			}
			if (ToolbarLayoutGrid is not null && ToolbarLayoutGrid.ColumnDefinitions.Count >= 3) {
				ToolbarLayoutGrid.ColumnDefinitions[2].Width = new GridLength(0.0);
			}
			return;
		}
		if (FilterBoxGridSplitter is not null) {
			FilterBoxGridSplitter.Visibility = Visibility.Visible;
		}
		if (FilterSearchBox is not null) {
			FilterSearchBox.Visibility = Visibility.Visible;
		}
		if (ToolbarLayoutGrid is not null && ToolbarLayoutGrid.ColumnDefinitions.Count >= 3) {
			ToolbarLayoutGrid.ColumnDefinitions[2].Width = new GridLength(8.0);
		}

		double winW = ActualWidth > 0.0 ? ActualWidth : (Width > 0.0 ? Width : 1080.0);
		double sideW = !viewModel.IsSidebarVisible
			? 0.0
			: (SidebarColumn.ActualWidth > 0.0 ? SidebarColumn.ActualWidth : rememberedSidebarWidth);
		// 直接基于窗口实际宽度与侧边栏宽度计算工具栏真实可用宽度，避免固定列宽反向撑大 ToolbarLayoutGrid.ActualWidth
		double gridW = Math.Max(260.0, winW - sideW - 18.0);

		double navW = (ToolbarNavStack is not null && ToolbarNavStack.ActualWidth > 0.0)
			? ToolbarNavStack.ActualWidth + 4.0
			: 152.0;
		const double splitterWidth = 8.0;

		double rawAvailable = Math.Max(112.0, gridW - navW - splitterWidth);
		double effectiveAddressMin = rawAvailable >= 308.0
			? 160.0
			: Math.Max(56.0, Math.Floor(rawAvailable * 0.48));
		AddressBarColumn?.MinWidth = effectiveAddressMin;

		double maxFilterWidth = Math.Min(640.0, Math.Max(56.0, rawAvailable - effectiveAddressMin));
		double minFilterWidth = Math.Min(148.0, maxFilterWidth);
		double clampedTarget = Math.Clamp(rememberedFilterBoxWidth, minFilterWidth, maxFilterWidth);

		FilterBoxColumn.MinWidth = minFilterWidth;
		FilterBoxColumn.MaxWidth = maxFilterWidth;
		FilterBoxColumn.Width = new GridLength(clampedTarget);
	}

	private void UpdateResponsiveChromeAndPanes() {
		ApplySidebarVisibility();
		ApplyCommandBarResponsiveness();
		ApplyFilterBoxResponsiveWidth();
		UpdateStatusBarResponsiveness();
		UpdateArchiveBannerResponsiveness();
		if (viewModel.IsPreviewPaneOpen && ActualWidth > 0) {
			ApplyPreviewPaneLayout(isOpen: true);
		}
	}

	private void StatusBarBorder_SizeChanged(object sender, SizeChangedEventArgs e) {
		if (e.WidthChanged) {
			UpdateStatusBarResponsiveness();
		}
	}

	private void UpdateStatusBarResponsiveness() {
		if (StatusBarBorder is null || StatusMetricsTextBlock is null || StatusMetricsResponsiveHost is null) {
			return;
		}
		double barW = StatusBarBorder.ActualWidth > 0.0
			? StatusBarBorder.ActualWidth
			: (ActualWidth > 0.0 ? ActualWidth : 1080.0);
		if (barW < 420.0) {
			StatusMetricsResponsiveHost.Visibility = Visibility.Collapsed;
		} else {
			StatusMetricsResponsiveHost.Visibility = Visibility.Visible;
			StatusMetricsTextBlock.MaxWidth = Math.Clamp(barW - 336.0, 84.0, 340.0);
		}
	}

	private void ContextBannerBar_SizeChanged(object sender, SizeChangedEventArgs e) {
		if (e.WidthChanged) {
			UpdateArchiveBannerResponsiveness();
		}
	}

	private void UpdateArchiveBannerResponsiveness() {
		if (ContextBannerBar is null || ArchiveBannerSizeGroup is null || ArchiveBannerCountGroup is null) {
			return;
		}
		double bannerW = ContextBannerBar.ActualWidth;
		if (bannerW <= 0.0) {
			ArchiveBannerSizeGroup.Visibility = Visibility.Visible;
			ArchiveBannerCountGroup.Visibility = Visibility.Visible;
			if (ContextBannerChipsResponsiveHost is not null) {
				ContextBannerChipsResponsiveHost.Visibility = Visibility.Visible;
			}
			return;
		}
		ArchiveBannerSizeGroup.Visibility = bannerW >= 588.0 ? Visibility.Visible : Visibility.Collapsed;
		ArchiveBannerCountGroup.Visibility = bannerW >= 752.0 ? Visibility.Visible : Visibility.Collapsed;
		if (ContextBannerChipsResponsiveHost is not null) {
			ContextBannerChipsResponsiveHost.Visibility = bannerW >= 540.0 ? Visibility.Visible : Visibility.Collapsed;
		}
	}

	private void TabStripScroller_SizeChanged(object sender, SizeChangedEventArgs e) {
		if (e.WidthChanged && viewModel.ActiveTab is not null) {
			int idx = viewModel.Tabs.IndexOf(viewModel.ActiveTab);
			if (idx >= 0) {
				ScrollTabIndexIntoView(idx);
			}
		}
	}

	internal readonly record struct ChromeGridPlacement(
		int CommandBarRow,
		int CommandBarColumn,
		int CommandBarColumnSpan,
		int TabStripRow,
		int SidebarRow,
		int SidebarRowSpan,
		int StatusBarColumn,
		int StatusBarColumnSpan
	);

	internal static ChromeGridPlacement ComputeChromeGridPlacement(
		CommandBarPlacement commandBarPlacement,
		StatusBarSpanMode statusBarSpanMode
	) {
		CommandBarPlacement normTop = Enum.IsDefined(commandBarPlacement)
			? commandBarPlacement
			: CommandBarPlacement.FullWidth;
		StatusBarSpanMode normBottom = Enum.IsDefined(statusBarSpanMode)
			? statusBarSpanMode
			: StatusBarSpanMode.FullWidth;

		int commandRow;
		int commandCol;
		int commandColSpan;
		int tabRow;
		int sidebarStartRow;

		switch (normTop) {
			case CommandBarPlacement.WorkspaceTop:
				commandRow = 0;
				commandCol = 2;
				commandColSpan = 1;
				tabRow = 1;
				sidebarStartRow = 0;
				break;
			case CommandBarPlacement.BelowTabStrip:
				tabRow = 0;
				commandRow = 1;
				commandCol = 2;
				commandColSpan = 1;
				sidebarStartRow = 0;
				break;
			default:
				commandRow = 0;
				commandCol = 0;
				commandColSpan = 3;
				tabRow = 1;
				sidebarStartRow = 1;
				break;
		}

		int statusCol = normBottom == StatusBarSpanMode.WorkspaceOnly ? 2 : 0;
		int statusColSpan = normBottom == StatusBarSpanMode.WorkspaceOnly ? 1 : 3;
		int sidebarEndRow = normBottom == StatusBarSpanMode.WorkspaceOnly ? 3 : 2;
		int sidebarRowSpan = sidebarEndRow - sidebarStartRow + 1;

		return new ChromeGridPlacement(
			CommandBarRow: commandRow,
			CommandBarColumn: commandCol,
			CommandBarColumnSpan: commandColSpan,
			TabStripRow: tabRow,
			SidebarRow: sidebarStartRow,
			SidebarRowSpan: sidebarRowSpan,
			StatusBarColumn: statusCol,
			StatusBarColumnSpan: statusColSpan
		);
	}

	private void ApplyChromeBarLayout() {
		if (TopCommandBar is null
			|| TabStripRootGrid is null
			|| SidebarBorder is null
			|| SidebarGridSplitter is null
			|| StatusBarBorder is null) {
			return;
		}

		ChromeGridPlacement layout = ComputeChromeGridPlacement(
			viewModel.CommandBarPlacement,
			viewModel.StatusBarSpanMode
		);

		Grid.SetRow(TopCommandBar, layout.CommandBarRow);
		Grid.SetColumn(TopCommandBar, layout.CommandBarColumn);
		Grid.SetColumnSpan(TopCommandBar, layout.CommandBarColumnSpan);

		Grid.SetRow(TabStripRootGrid, layout.TabStripRow);
		Grid.SetColumn(TabStripRootGrid, 2);

		Grid.SetRow(SidebarBorder, layout.SidebarRow);
		Grid.SetRowSpan(SidebarBorder, layout.SidebarRowSpan);

		Grid.SetRow(SidebarGridSplitter, layout.SidebarRow);
		Grid.SetRowSpan(SidebarGridSplitter, layout.SidebarRowSpan);

		Grid.SetRow(StatusBarBorder, 3);
		Grid.SetColumn(StatusBarBorder, layout.StatusBarColumn);
		Grid.SetColumnSpan(StatusBarBorder, layout.StatusBarColumnSpan);

		ApplySidebarVisibility();
		ApplyFilterBoxResponsiveWidth();
		ApplyCommandBarResponsiveness();
	}

	private void TopCommandBar_SizeChanged(object sender, SizeChangedEventArgs e) =>
		ApplyCommandBarResponsiveness();

	private void TopCommandBar_MouseRightButtonUp(object sender, MouseButtonEventArgs e) {
		if (e.Handled || ViewHelper.FindVisualParent<ButtonBase>(e.OriginalSource as DependencyObject) is not null) {
			return;
		}

		e.Handled = true;
		ContextMenu menu = ExplorerContextMenuBuilder.BuildTopCommandBarContextMenu(TopCommandBar, viewModel);
		menu.IsOpen = true;
	}

	private void StatusBarBorder_MouseRightButtonUp(object sender, MouseButtonEventArgs e) {
		if (e.Handled || ViewHelper.FindVisualParent<ButtonBase>(e.OriginalSource as DependencyObject) is not null) {
			return;
		}

		e.Handled = true;
		ContextMenu menu = ExplorerContextMenuBuilder.BuildStatusBarContextMenu(StatusBarBorder, viewModel);
		menu.IsOpen = true;
	}

	internal readonly record struct CommandBarOverflowSlot(
		string Id,
		int GroupId,
		double ItemWidth,
		double LeadingSeparatorWidth
	);

	internal readonly record struct CommandBarOverflowPlan(
		bool UseWideQuickJump,
		bool ShowOverflowButton,
		HashSet<string> OverflowedIds
	);

	private HashSet<string> currentOverflowedCommandBarIds = new(StringComparer.Ordinal);

	internal static CommandBarOverflowPlan ComputeCommandBarOverflowPlan(
		double availableWidth,
		double fixedCoreWidth,
		double quickJumpCompactWidth,
		double quickJumpWideExtraWidth,
		double overflowButtonWidth,
		IReadOnlyList<CommandBarOverflowSlot> overflowOrderSlots
	) {
		Dictionary<int, int> remainingInGroup = [];
		Dictionary<int, double> groupSeparatorWidth = [];
		double overflowableItemsWidth = 0.0;

		foreach (CommandBarOverflowSlot slot in overflowOrderSlots) {
			overflowableItemsWidth += slot.ItemWidth;
			remainingInGroup[slot.GroupId] = remainingInGroup.TryGetValue(slot.GroupId, out int c) ? c + 1 : 1;
			if (!groupSeparatorWidth.ContainsKey(slot.GroupId)) {
				groupSeparatorWidth[slot.GroupId] = slot.LeadingSeparatorWidth;
			}
		}

		double separatorsWidth = 0.0;
		foreach (double sepW in groupSeparatorWidth.Values) {
			separatorsWidth += sepW;
		}

		double totalCompactWidth = fixedCoreWidth + quickJumpCompactWidth + overflowableItemsWidth + separatorsWidth;
		if (totalCompactWidth + quickJumpWideExtraWidth <= availableWidth) {
			return new CommandBarOverflowPlan(
				UseWideQuickJump: true,
				ShowOverflowButton: false,
				OverflowedIds: new HashSet<string>(StringComparer.Ordinal)
			);
		}

		if (totalCompactWidth <= availableWidth) {
			return new CommandBarOverflowPlan(
				UseWideQuickJump: false,
				ShowOverflowButton: false,
				OverflowedIds: new HashSet<string>(StringComparer.Ordinal)
			);
		}

		HashSet<string> overflowed = new(StringComparer.Ordinal);
		double currentWidth = totalCompactWidth + overflowButtonWidth;
		foreach (CommandBarOverflowSlot slot in overflowOrderSlots) {
			if (currentWidth <= availableWidth) {
				break;
			}
			_ = overflowed.Add(slot.Id);
			currentWidth -= slot.ItemWidth;
			int nextRemaining = remainingInGroup[slot.GroupId] - 1;
			remainingInGroup[slot.GroupId] = nextRemaining;
			if (nextRemaining == 0) {
				currentWidth -= groupSeparatorWidth[slot.GroupId];
			}
		}

		return new CommandBarOverflowPlan(
			UseWideQuickJump: false,
			ShowOverflowButton: overflowed.Count > 0,
			OverflowedIds: overflowed
		);
	}

	private void ApplyCommandBarResponsiveness() {
		if (CommandBarEditGroup is null || CommandBarPathGroup is null || CommandBarOverflowButton is null) {
			return;
		}

		double rawBarW = TopCommandBar is not null && TopCommandBar.ActualWidth > 0.0
			? TopCommandBar.ActualWidth
			: (ActualWidth > 0.0 ? ActualWidth : (Width > 0.0 ? Width : 1080.0));
		Thickness barPad = TopCommandBar?.Padding ?? new Thickness(8.0, 0.0, 8.0, 0.0);
		double availableWidth = Math.Max(0.0, rawBarW - barPad.Left - barPad.Right);

		double btn = viewModel.UiToolbarButtonSize;
		double split = btn + 14.0;
		const double sep = 13.0; // Width=1 + Margin=6,0

		// 常驻核心：左侧 [新建 + sep + 撤销 + 重做] + 右侧 [视图Split + 展开 + 左侧树 + 预览 + sep + 设置Split]
		double fixedLeftCore = split + sep + (split + 2.0) + split;
		double fixedRightCore = split + (btn + 2.0) + (btn + 2.0) + (btn + 2.0) + sep + split;
		double fixedCoreWidth = fixedLeftCore + fixedRightCore;

		// 中间快速跳转区（Margin 8,0,8,0 = 16px；紧凑 28px，展开「🔍 快速跳转」额外约 64px 含安全余量）
		const double quickJumpCompactWidth = 28.0 + 16.0;
		const double quickJumpWideExtraWidth = 64.0;
		double overflowBtnWidth = btn + 4.0;

		// 溢出顺序（靠前的先收进 »）：系统组 -> 工具定位组 -> 路径属性组 -> 右侧排序分组隐藏 -> 编辑组
		CommandBarOverflowSlot[] slots = [
			// Group 4: 系统文件夹与系统工具
			new("SystemTools", 4, btn + 2.0, sep),
			new("SystemFolders", 4, btn, sep),
			// Group 3: 选择 / 分析 / 工具 / 定位 / 资源管理器
			new("OpenInExplorer", 3, btn, sep),
			new("LocateInTree", 3, btn, sep),
			new("DevAndEditTools", 3, btn, sep),
			new("Analysis", 3, btn, sep),
			new("Selection", 3, btn, sep),
			// Group 2: 终端 / 复制路径 / 固定 / 属性
			new("Properties", 2, btn, sep),
			new("QuickAccessPin", 2, btn, sep),
			new("CopyPath", 2, split + 2.0, sep),
			new("Terminal", 2, split + 2.0, sep),
			// Group 5: 右侧 排序 / 分组 / 隐藏项
			new("GroupBy", 5, btn + 2.0, sep),
			new("SortBy", 5, btn, sep),
			new("ShowHidden", 5, btn + 2.0, sep),
			// Group 1: 剪切 / 复制 / 粘贴 / 重命名 / 删除
			new("Delete", 1, btn, sep),
			new("Rename", 1, btn, sep),
			new("Paste", 1, split + 2.0, sep),
			new("Copy", 1, btn, sep),
			new("Cut", 1, btn, sep),
		];

		CommandBarOverflowPlan plan = ComputeCommandBarOverflowPlan(
			availableWidth,
			fixedCoreWidth,
			quickJumpCompactWidth,
			quickJumpWideExtraWidth,
			overflowBtnWidth,
			slots
		);
		currentOverflowedCommandBarIds = plan.OverflowedIds;

		Visibility Vis(string id) => plan.OverflowedIds.Contains(id) ? Visibility.Collapsed : Visibility.Visible;

		// 应用每个按钮可见性
		CutSelectionButton.Visibility = Vis("Cut");
		CopySelectionButton.Visibility = Vis("Copy");
		PasteButtonsPanel.Visibility = Vis("Paste");
		RenameSelectionButton.Visibility = Vis("Rename");
		DeleteSelectionButton.Visibility = Vis("Delete");
		CommandBarEditSep.Visibility = (CutSelectionButton.Visibility == Visibility.Visible
			|| CopySelectionButton.Visibility == Visibility.Visible
			|| PasteButtonsPanel.Visibility == Visibility.Visible
			|| RenameSelectionButton.Visibility == Visibility.Visible
			|| DeleteSelectionButton.Visibility == Visibility.Visible)
			? Visibility.Visible
			: Visibility.Collapsed;

		TerminalSplitContainer.Visibility = Vis("Terminal");
		CopyPathSplitContainer.Visibility = Vis("CopyPath");
		QuickAccessPinToolbarButton.Visibility = Vis("QuickAccessPin");
		PropertiesToolbarButton.Visibility = Vis("Properties");
		CommandBarPathSep.Visibility = (TerminalSplitContainer.Visibility == Visibility.Visible
			|| CopyPathSplitContainer.Visibility == Visibility.Visible
			|| QuickAccessPinToolbarButton.Visibility == Visibility.Visible
			|| PropertiesToolbarButton.Visibility == Visibility.Visible)
			? Visibility.Visible
			: Visibility.Collapsed;

		SelectionPopupToolbarButton.Visibility = Vis("Selection");
		AnalysisPopupToolbarButton.Visibility = Vis("Analysis");
		DevAndEditToolsButton.Visibility = Vis("DevAndEditTools");
		LocateInTreeToolbarButton.Visibility = Vis("LocateInTree");
		OpenInSystemExplorerToolbarButton.Visibility = Vis("OpenInExplorer");
		CommandBarToolsSep.Visibility = (SelectionPopupToolbarButton.Visibility == Visibility.Visible
			|| AnalysisPopupToolbarButton.Visibility == Visibility.Visible
			|| DevAndEditToolsButton.Visibility == Visibility.Visible
			|| LocateInTreeToolbarButton.Visibility == Visibility.Visible
			|| OpenInSystemExplorerToolbarButton.Visibility == Visibility.Visible)
			? Visibility.Visible
			: Visibility.Collapsed;

		SystemFoldersToolbarButton.Visibility = Vis("SystemFolders");
		SystemToolsToolbarButton.Visibility = Vis("SystemTools");
		CommandBarSystemSep.Visibility = (SystemFoldersToolbarButton.Visibility == Visibility.Visible
			|| SystemToolsToolbarButton.Visibility == Visibility.Visible)
			? Visibility.Visible
			: Visibility.Collapsed;

		SortByPopupToolbarButton.Visibility = Vis("SortBy");
		GroupByPopupToolbarButton.Visibility = Vis("GroupBy");
		ShowHiddenToolbarButton.Visibility = Vis("ShowHidden");
		CommandBarRightDisplaySep.Visibility = (SortByPopupToolbarButton.Visibility == Visibility.Visible
			|| GroupByPopupToolbarButton.Visibility == Visibility.Visible
			|| ShowHiddenToolbarButton.Visibility == Visibility.Visible)
			? Visibility.Visible
			: Visibility.Collapsed;

		CommandBarOverflowButton.Visibility = plan.ShowOverflowButton ? Visibility.Visible : Visibility.Collapsed;

		// 极窄工作区顶栏（例如 480px 最小窗 + 左侧树开启 + 命令栏仅位于右侧工作区顶部时可用宽度约 224px）：
		// 优先保住 [新建] [»] 与右侧 [左侧树开关] [预览开关] [设置/更多]，避免右侧开关被挤出窗口外
		bool ultraCompactBar = availableWidth > 0.0 && availableWidth < 368.0;
		Visibility ultraVis = ultraCompactBar ? Visibility.Collapsed : Visibility.Visible;
		CommandBarUndoSep?.Visibility = ultraVis;
		UndoSplitContainer?.Visibility = ultraVis;
		RedoSplitContainer?.Visibility = ultraVis;
		ViewModeSplitContainer?.Visibility = ultraVis;
		BranchViewToggleButton?.Visibility = ultraVis;
		QuickJumpToolbarButton.Visibility = availableWidth > 0.0 && availableWidth < 252.0
			? Visibility.Collapsed
			: Visibility.Visible;

		// 中间靠右的快速跳转有框按钮：空间充裕显示「🔍 快速跳转」，空间收紧先收敛为 28×26 有框搜索图标
		QuickJumpTriggerLabel.Visibility = plan.UseWideQuickJump ? Visibility.Visible : Visibility.Collapsed;
		QuickJumpToolbarButton.Width = plan.UseWideQuickJump ? double.NaN : 28.0;
		QuickJumpToolbarButton.Padding = plan.UseWideQuickJump ? new Thickness(8.0, 0.0, 8.0, 0.0) : new Thickness(0.0);
		QuickJumpToolbarButton.HorizontalContentAlignment = HorizontalAlignment.Center;
		string qjShortcut = KeyboardShortcutService.Instance.GetPrimaryDisplayText(ShortcutActionIds.NavQuickJumpPalette);
		QuickJumpToolbarButton.ToolTip = string.IsNullOrEmpty(qjShortcut)
			? "快速跳转面板"
			: $"快速跳转面板 ({qjShortcut})";
	}

	internal static (string Header, string InputGestureText) ResolveRenameOverflowMenuLabel(int selectedCount) =>
		selectedCount > 1
			? ("批量重命名...", "Ctrl+M")
			: ("重命名", "F2");

	private void CommandBarOverflowButton_Click(object sender, RoutedEventArgs e) {
		if (currentOverflowedCommandBarIds.Count == 0) {
			return;
		}

		ContextMenu menu = new() {
			PlacementTarget = CommandBarOverflowButton,
			Placement = PlacementMode.Bottom,
		};

		bool Has(string id) => currentOverflowedCommandBarIds.Contains(id);
		bool addedAnyGroup = false;

		void AppendGroupSeparatorIfNeeded() {
			if (addedAnyGroup) {
				_ = menu.Items.Add(new Separator());
			}
		}

		MenuItem BuildSubmenuFromContextMenu(string title, IconNameEnum icon, ContextMenu source, bool isEnabled = true) {
			MenuItem sub = new() {
				Header = new TextBlock { Text = title, FontSize = 12.0 },
				Icon = new IconView { Icon = icon, FontSize = 16.0 },
				IsEnabled = isEnabled && source.Items.Count > 0,
			};
			List<object> detached = new(source.Items.Count);
			foreach (object item in source.Items) {
				detached.Add(item);
			}
			source.Items.Clear();
			foreach (object item in detached) {
				_ = sub.Items.Add(item);
			}
			return sub;
		}

		// 1. 编辑组
		if (Has("Cut") || Has("Copy") || Has("Paste") || Has("Rename") || Has("Delete")) {
			AppendGroupSeparatorIfNeeded();
			if (Has("Cut")) {
				MenuItem item = CreateMenuItem("剪切", "Ctrl+X", IconNameEnum.Cut_Regular, () => viewModel.CutSelectionCommand.Execute(null));
				item.IsEnabled = viewModel.CutSelectionCommand.CanExecute(null);
				_ = menu.Items.Add(item);
			}
			if (Has("Copy")) {
				MenuItem item = CreateMenuItem("复制", "Ctrl+C", IconNameEnum.Copy_Regular, () => viewModel.CopySelectionCommand.Execute(null));
				item.IsEnabled = viewModel.CopySelectionCommand.CanExecute(null);
				_ = menu.Items.Add(item);
			}
			if (Has("Paste")) {
				MenuItem pasteItem = CreateMenuItem("粘贴", "Ctrl+V", IconNameEnum.ClipboardPaste_Regular, () => viewModel.PasteCommandBarCommand.Execute(null));
				pasteItem.IsEnabled = viewModel.PasteCommandBarCommand.CanExecute(null);
				_ = menu.Items.Add(pasteItem);
				_ = menu.Items.Add(CreateMenuItem(
					"查看剪贴板",
					null,
					IconNameEnum.ClipboardTextLtr_Regular,
					() => OpenClipboardInspectorPopup(CommandBarOverflowButton)
				));
			}
			if (Has("Rename")) {
				(string renameHeader, string renameGesture) = ResolveRenameOverflowMenuLabel(viewModel.ActiveSelectedCount);
				MenuItem item = CreateMenuItem(renameHeader, renameGesture, IconNameEnum.Rename_Regular, () => viewModel.RenameOrBatchRenameCommand.Execute(null));
				item.IsEnabled = viewModel.RenameOrBatchRenameCommand.CanExecute(null);
				_ = menu.Items.Add(item);
			}
			if (Has("Delete")) {
				MenuItem item = CreateMenuItem("移至回收站", "Delete", IconNameEnum.Delete_Regular, () => viewModel.DeleteSelectionCommand.Execute(null));
				item.IsEnabled = viewModel.DeleteSelectionCommand.CanExecute(null);
				_ = menu.Items.Add(item);
			}
			addedAnyGroup = true;
		}

		// 2. 终端、路径、固定与属性组
		if (Has("Terminal") || Has("CopyPath") || Has("QuickAccessPin") || Has("Properties")) {
			AppendGroupSeparatorIfNeeded();
			if (Has("Terminal")) {
				_ = menu.Items.Add(BuildSubmenuFromContextMenu(
					"终端",
					IconNameEnum.WindowConsole_Regular,
					ExplorerContextMenuBuilder.BuildTopToolbarTerminalMenu(CommandBarOverflowButton, viewModel),
					viewModel.CanOpenCommandBarTerminal
				));
			}
			if (Has("CopyPath")) {
				_ = menu.Items.Add(BuildSubmenuFromContextMenu(
					"复制路径",
					IconNameEnum.ClipboardLink_Regular,
					ExplorerContextMenuBuilder.BuildTopToolbarCopyPathMenu(CommandBarOverflowButton, viewModel),
					viewModel.CanCopyCommandBarPath
				));
			}
			if (Has("QuickAccessPin")) {
				MenuItem item = CreateMenuItem(
					viewModel.CommandBarPinTooltip,
					null,
					viewModel.CommandBarPinIcon,
					() => viewModel.ToggleCommandBarQuickAccessPinCommand.Execute(null)
				);
				item.IsEnabled = viewModel.ToggleCommandBarQuickAccessPinCommand.CanExecute(null);
				_ = menu.Items.Add(item);
			}
			if (Has("Properties")) {
				MenuItem item = CreateMenuItem(
					"属性",
					"Alt+Enter",
					IconNameEnum.Info_Regular,
					() => viewModel.ShowCommandBarPropertiesCommand.Execute(null)
				);
				item.IsEnabled = viewModel.ShowCommandBarPropertiesCommand.CanExecute(null);
				_ = menu.Items.Add(item);
			}
			addedAnyGroup = true;
		}

		// 3. 选择、分析、工具与定位组
		if (Has("Selection") || Has("Analysis") || Has("DevAndEditTools") || Has("LocateInTree") || Has("OpenInExplorer")) {
			AppendGroupSeparatorIfNeeded();
			if (Has("Selection")) {
				_ = menu.Items.Add(BuildSubmenuFromContextMenu(
					"选择",
					IconNameEnum.SelectAllOn_Regular,
					ExplorerContextMenuBuilder.BuildTopToolbarSelectionMenu(CommandBarOverflowButton, viewModel),
					viewModel.HasCurrentEntries
				));
			}
			if (Has("Analysis")) {
				_ = menu.Items.Add(BuildSubmenuFromContextMenu(
					"分析与诊断",
					IconNameEnum.DataPie_Regular,
					ExplorerContextMenuBuilder.BuildTopToolbarAnalysisMenu(CommandBarOverflowButton, viewModel)
				));
			}
			if (Has("DevAndEditTools")) {
				MenuItem toolsSub = new() {
					Header = new TextBlock { Text = "工具", FontSize = 12.0 },
					Icon = new IconView { Icon = IconNameEnum.Apps_Regular, FontSize = 16.0 },
				};
				PopulateDevAndEditToolsMenuItems(toolsSub.Items);
				_ = menu.Items.Add(toolsSub);
			}
			if (Has("LocateInTree")) {
				MenuItem item = CreateMenuItem(
					"在目录树中定位",
					KeyboardShortcutService.Instance.GetPrimaryDisplayText(ShortcutActionIds.NavLocateInTree),
					IconNameEnum.MyLocation_Regular,
					() => viewModel.LocateInTreeCommand.Execute(null)
				);
				item.IsEnabled = viewModel.LocateInTreeCommand.CanExecute(null);
				_ = menu.Items.Add(item);
			}
			if (Has("OpenInExplorer")) {
				MenuItem item = CreateMenuItem(
					"在资源管理器中打开",
					null,
					IconNameEnum.FileExplorer,
					() => viewModel.OpenCurrentDirectoryInSystemExplorerCommand.Execute(null)
				);
				item.IsEnabled = viewModel.OpenCurrentDirectoryInSystemExplorerCommand.CanExecute(null);
				_ = menu.Items.Add(item);
			}
			addedAnyGroup = true;
		}

		// 4. 系统文件夹与系统工具
		if (Has("SystemFolders") || Has("SystemTools")) {
			AppendGroupSeparatorIfNeeded();
			if (Has("SystemFolders")) {
				_ = menu.Items.Add(ExplorerContextMenuBuilder.BuildSpecialSystemFoldersSubmenu(viewModel, openInNewTab: false));
			}
			if (Has("SystemTools")) {
				_ = menu.Items.Add(ExplorerContextMenuBuilder.BuildSystemToolsSubmenu(viewModel));
			}
			addedAnyGroup = true;
		}

		// 5. 右侧排序 / 分组 / 隐藏项（极窄窗时才溢出）
		if (Has("SortBy") || Has("GroupBy") || Has("ShowHidden")) {
			AppendGroupSeparatorIfNeeded();
			if (Has("SortBy")) {
				_ = menu.Items.Add(BuildSubmenuFromContextMenu(
					"排序方式",
					IconNameEnum.ArrowSort_Regular,
					ExplorerContextMenuBuilder.BuildTopToolbarSortMenu(CommandBarOverflowButton, viewModel)
				));
			}
			if (Has("GroupBy")) {
				_ = menu.Items.Add(BuildSubmenuFromContextMenu(
					"分组依据",
					IconNameEnum.GroupList_Regular,
					ExplorerContextMenuBuilder.BuildTopToolbarGroupMenu(CommandBarOverflowButton, viewModel)
				));
			}
			if (Has("ShowHidden")) {
				_ = menu.Items.Add(CreateMenuItem(
					"显示隐藏项目",
					null,
					viewModel.ShowHiddenItems ? IconNameEnum.Checkmark_Regular : viewModel.HiddenToggleIcon,
					() => viewModel.ToggleHiddenItemsCommand.Execute(null)
				));
			}
		}

		if (menu.Items.Count > 0) {
			menu.IsOpen = true;
		}
	}

	private void PreviewGridSplitter_DragCompleted(object sender, DragCompletedEventArgs e) {
		if (viewModel.IsPreviewPaneOpen
			&& appliedPreviewDockPosition == PreviewPaneDockPosition.Right
			&& PreviewPaneColumn.ActualWidth >= 180.0) {
			rememberedPreviewPaneWidth = Math.Clamp(PreviewPaneColumn.ActualWidth, 220.0, 720.0);
			ExplorerSessionService.Instance.Model.PreviewPaneWidth = Math.Round(rememberedPreviewPaneWidth);
		}
	}

	private void PreviewHorizontalGridSplitter_DragCompleted(object sender, DragCompletedEventArgs e) {
		if (viewModel.IsPreviewPaneOpen
			&& appliedPreviewDockPosition == PreviewPaneDockPosition.Bottom
			&& PreviewPaneRow.ActualHeight >= 140.0) {
			rememberedPreviewPaneHeight = Math.Clamp(PreviewPaneRow.ActualHeight, 140.0, 640.0);
			ExplorerSessionService.Instance.Model.PreviewPaneHeight = Math.Round(rememberedPreviewPaneHeight);
		}
	}

	private void ApplyPreviewPaneLayout(bool isOpen) {
		PreviewPaneDockPosition dock = viewModel.PreviewPaneDockPosition;
		appliedPreviewDockPosition = dock;

		bool effectiveOpen = isOpen && !viewModel.IsFullCanvasWorkbenchTab;
		if (!effectiveOpen) {
			PreviewPaneColumn.MinWidth = 0.0;
			PreviewPaneColumn.MaxWidth = double.PositiveInfinity;
			PreviewPaneColumn.Width = new GridLength(0.0);
			PreviewSplitterColumn.Width = new GridLength(0.0);
			PreviewGridSplitter.Visibility = Visibility.Collapsed;

			PreviewPaneRow.MinHeight = 0.0;
			PreviewPaneRow.MaxHeight = double.PositiveInfinity;
			PreviewPaneRow.Height = new GridLength(0.0);
			PreviewSplitterRow.Height = new GridLength(0.0);
			PreviewHorizontalGridSplitter.Visibility = Visibility.Collapsed;
			return;
		}

		if (dock == PreviewPaneDockPosition.Bottom) {
			PreviewPaneColumn.MinWidth = 0.0;
			PreviewPaneColumn.MaxWidth = double.PositiveInfinity;
			PreviewPaneColumn.Width = new GridLength(0.0);
			PreviewSplitterColumn.Width = new GridLength(0.0);
			PreviewGridSplitter.Visibility = Visibility.Collapsed;

			Grid.SetRow(RightPreviewPane, 2);
			Grid.SetColumn(RightPreviewPane, 0);

			double workspaceH = WorkspaceContentGrid.ActualHeight > 0
				? WorkspaceContentGrid.ActualHeight
				: Math.Max(260.0, (ActualHeight > 0 ? ActualHeight : (Height > 0 ? Height : 680.0)) - 136.0);
			double maxHeight = Math.Max(140.0, Math.Min(640.0, workspaceH - 150.0));
			double minHeight = Math.Min(160.0, maxHeight);
			double targetHeight = Math.Clamp(rememberedPreviewPaneHeight, minHeight, maxHeight);
			PreviewSplitterRow.Height = new GridLength(1.0);
			PreviewHorizontalGridSplitter.Visibility = Visibility.Visible;
			PreviewPaneRow.MinHeight = minHeight;
			PreviewPaneRow.MaxHeight = maxHeight;
			PreviewPaneRow.Height = new GridLength(targetHeight);
		} else {
			PreviewPaneRow.MinHeight = 0.0;
			PreviewPaneRow.MaxHeight = double.PositiveInfinity;
			PreviewPaneRow.Height = new GridLength(0.0);
			PreviewSplitterRow.Height = new GridLength(0.0);
			PreviewHorizontalGridSplitter.Visibility = Visibility.Collapsed;

			Grid.SetRow(RightPreviewPane, 0);
			Grid.SetColumn(RightPreviewPane, 2);

			double windowW = ActualWidth > 0 ? ActualWidth : (Width > 0 ? Width : 1080.0);
			double sidebarW = !viewModel.IsSidebarVisible
				? 0.0
				: (SidebarColumn.ActualWidth > 0 ? SidebarColumn.ActualWidth : rememberedSidebarWidth);
			double rightAreaW = windowW - sidebarW - 18.0;
			if (rightAreaW < 424.0) {
				// 极窄窗口下暂时收拢右侧预览列宽（不修改 IsPreviewPaneOpen 与记忆宽度，拉宽窗口后自动恢复原宽）
				PreviewPaneColumn.MinWidth = 0.0;
				PreviewPaneColumn.MaxWidth = double.PositiveInfinity;
				PreviewPaneColumn.Width = new GridLength(0.0);
				PreviewSplitterColumn.Width = new GridLength(0.0);
				PreviewGridSplitter.Visibility = Visibility.Collapsed;
				return;
			}
			double maxPreview = Math.Max(140.0, Math.Min(720.0, rightAreaW - 204.0));
			double minPreview = Math.Min(220.0, maxPreview);
			double targetWidth = Math.Clamp(rememberedPreviewPaneWidth, minPreview, maxPreview);
			PreviewSplitterColumn.Width = new GridLength(1.0);
			PreviewGridSplitter.Visibility = Visibility.Visible;
			PreviewPaneColumn.MinWidth = minPreview;
			PreviewPaneColumn.MaxWidth = maxPreview;
			PreviewPaneColumn.Width = new GridLength(targetWidth);
		}
	}

	private bool TryTriggerQuickLookFromKeyboard() {
		if (viewModel.HasTypeAheadStatus) {
			return false;
		}

		// 若焦点正位于按钮、复选框或左侧目录树，放行空格键保留控件默认交互
		DependencyObject? focusedObj = Keyboard.FocusedElement as DependencyObject;
		if (focusedObj is ButtonBase
			|| ViewHelper.FindVisualParent<ButtonBase>(focusedObj) is not null
			|| FolderTreeView.IsKeyboardFocusWithin) {
			return false;
		}

		if (activeQuickLookWindow is not null) {
			CloseQuickLookWindowIfOpen();
			return true;
		}

		if (!viewModel.TryResolveQuickLookTarget(out _, out _, out _)) {
			return false;
		}

		ToggleQuickLookWindow();
		return true;
	}

	private void ToggleQuickLookWindow() {
		if (activeQuickLookWindow is not null) {
			CloseQuickLookWindowIfOpen();
			return;
		}

		if (!viewModel.TryResolveQuickLookTarget(out FileEntry entry, out int index, out int totalCount)) {
			return;
		}

		QuickLookWindow win = new() {
			Owner = this,
		};
		win.PositionCenteredOver(this, rememberedQuickLookWidth, rememberedQuickLookHeight);
		win.StepSelectionRequested += delta => _ = viewModel.StepActiveTabSelectionByDelta(delta);
		win.OpenCurrentRequested += target => viewModel.ActivateItem(target);
		win.StatusNotificationRequested += viewModel.ReportStatusMessage;
		win.Closed += (_, _) => {
			if (win.WindowState == WindowState.Normal && win.ActualWidth >= 520.0 && win.ActualHeight >= 380.0) {
				rememberedQuickLookWidth = win.ActualWidth;
				rememberedQuickLookHeight = win.ActualHeight;
			}
			if (ReferenceEquals(activeQuickLookWindow, win)) {
				activeQuickLookWindow = null;
			}
			if (IsVisible) {
				FocusActiveItemsViewIfAppropriate(forceEvenIfTreeFocused: false);
			}
		};

		activeQuickLookWindow = win;
		win.UpdatePreviewTarget(entry, index, totalCount);
		win.Show();
		_ = win.Activate();
	}

	private void OnQuickLookSelectionSynced(FileEntry? entry, int index, int totalCount) {
		if (activeQuickLookWindow is null) {
			return;
		}
		activeQuickLookWindow.UpdatePreviewTarget(entry, index, totalCount);
	}

	private void CloseQuickLookWindowIfOpen() {
		QuickLookWindow? win = activeQuickLookWindow;
		activeQuickLookWindow = null;
		win?.CloseSafely();
	}

	private void PreviewPaneToggleButton_MouseRightButtonUp(object sender, MouseButtonEventArgs e) {
		if (sender is not Button anchor) {
			return;
		}
		ContextMenu menu = new() {
			PlacementTarget = anchor,
			Placement = PlacementMode.Bottom,
		};

		bool isRight = viewModel.PreviewPaneDockPosition == PreviewPaneDockPosition.Right;
		IconView rightIcon = new() {
			Icon = isRight ? IconNameEnum.Checkmark_Regular : IconNameEnum.PanelRight_Regular,
			FontSize = 16.0,
		};
		if (isRight) {
			rightIcon.SetResourceReference(IconView.ForegroundProperty, "Brush.Accent.Text");
		}
		MenuItem rightItem = new() {
			Header = new TextBlock {
				Text = "停靠在右侧",
				FontSize = 12.0,
				FontWeight = isRight ? FontWeights.SemiBold : FontWeights.Normal,
			},
			Icon = rightIcon,
		};
		rightItem.Click += (_, _) => viewModel.SetPreviewPaneDockPosition(PreviewPaneDockPosition.Right);

		bool isBottom = viewModel.PreviewPaneDockPosition == PreviewPaneDockPosition.Bottom;
		IconView bottomIcon = new() {
			Icon = isBottom ? IconNameEnum.Checkmark_Regular : IconNameEnum.PanelBottom_Regular,
			FontSize = 16.0,
		};
		if (isBottom) {
			bottomIcon.SetResourceReference(IconView.ForegroundProperty, "Brush.Accent.Text");
		}
		MenuItem bottomItem = new() {
			Header = new TextBlock {
				Text = "停靠在底部",
				FontSize = 12.0,
				FontWeight = isBottom ? FontWeights.SemiBold : FontWeights.Normal,
			},
			Icon = bottomIcon,
		};
		bottomItem.Click += (_, _) => viewModel.SetPreviewPaneDockPosition(PreviewPaneDockPosition.Bottom);

		_ = menu.Items.Add(rightItem);
		_ = menu.Items.Add(bottomItem);
		menu.IsOpen = true;
		e.Handled = true;
	}

	#region 全局键盘快捷键与鼠标侧键路由（严格隔离输入框焦点）

	private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e) {
		ModifierKeys mods = Keyboard.Modifiers;
		Key actualKey = e.Key == Key.System ? e.SystemKey : e.Key;

		// 快速跳转面板打开时，优先拦截上下方向键 / PageUp / PageDown / Tab / Enter / Esc，防止焦点漂移后失灵
		if (QuickJumpPalette.IsOpen && QuickJumpPalette.HandleNavigationKeyDown(e)) {
			return;
		}

		// 若当前键盘焦点在 TextBox 等输入控件中（使用 ViewHelper.FindVisualParent 兼容 ContentElement），仅允许 Global 作用域热键
		bool isTextInputFocused = Keyboard.FocusedElement is DependencyObject focusedObj
			&& ViewHelper.FindVisualParent<TextBoxBase>(focusedObj) is not null;

		// 若因跨视图折叠（如目录 <-> 此电脑）或浮层关闭导致焦点落空在 Window 根节点，立即自愈回当前活跃主列表，确保首个方向键/回车/字母直达列表
		if (!isTextInputFocused
			&& (Keyboard.FocusedElement is null
				|| ReferenceEquals(Keyboard.FocusedElement, this)
				|| (Keyboard.FocusedElement is UIElement focusedUi && !focusedUi.IsVisible))) {
			ApplyFocusToActiveItemsView();
		}

		if (!isTextInputFocused && mods == ModifierKeys.None && actualKey == Key.Tab) {
			if (FolderTreeView.IsKeyboardFocusWithin) {
				ApplyFocusToActiveItemsView();
			} else if (FolderTreeView.IsVisible && FolderTreeView.IsEnabled) {
				FocusManager.SetFocusedElement(this, FolderTreeView);
				_ = Keyboard.Focus(FolderTreeView);
			}
			e.Handled = true;
			return;
		}

		if (!isTextInputFocused && mods == ModifierKeys.None && actualKey == Key.Escape) {
			if (draggingTab is not null) {
				CancelTabReorderDrag();
				e.Handled = true;
				return;
			}
			if (ClipboardInspectorPopup.IsOpen) {
				ClipboardInspectorPopup.IsOpen = false;
				e.Handled = true;
				return;
			}
			if (RecentHistoryPopup.IsOpen) {
				RecentHistoryPopup.IsOpen = false;
				e.Handled = true;
				return;
			}
			if (TabQuickSwitcherPopup.IsOpen) {
				TabQuickSwitcherPopup.IsOpen = false;
				e.Handled = true;
				return;
			}
			if (activeQuickLookWindow is not null) {
				CloseQuickLookWindowIfOpen();
				e.Handled = true;
				return;
			}
			if (viewModel.StopActiveBranchScan() || viewModel.StopActiveFolderSizeCalculation() || viewModel.StopActiveHashCalculation()) {
				e.Handled = true;
				return;
			}
			if (viewModel.HasActiveFilterOrSearch) {
				int activeSelCount = viewModel.IsThumbnailsView
					? FileThumbnailsView.SelectedCount
					: (viewModel.IsWaterfallView ? FileWaterfallView.SelectedCount : FileDetailsView.SelectedCount);
				if (viewModel.IsSearchRunning) {
					viewModel.StopActiveSearch();
				} else if (activeSelCount == 0) {
					viewModel.ClearFilterOrExitSearch();
				}
			}
			return;
		}

		if (KeyboardShortcutService.Instance.TryResolveAction(mods, actualKey, isTextInputFocused, out string actionId)) {
			if (ExecuteShortcutAction(actionId)) {
				e.Handled = true;
			}
			return;
		}

		// 保留 F4 作为地址栏直达兜底（仅在用户未将其另作他用时生效）
		if (mods == ModifierKeys.None && actualKey == Key.F4) {
			AddressBar.EnterEditMode();
			e.Handled = true;
		}
	}

	private bool ExecuteShortcutAction(string actionId) {
		AppLogger.Trace(AppLogCategory.UiAndInput, $"触发快捷键动作: {actionId}");
		switch (actionId) {
			// 1. 导航与地址栏
			case ShortcutActionIds.NavBack:
				if (viewModel.CanGoBack) {
					viewModel.GoBack();
				}
				return true;
			case ShortcutActionIds.NavForward:
				if (viewModel.CanGoForward) {
					viewModel.GoForward();
				}
				return true;
			case ShortcutActionIds.NavUp:
				if (viewModel.CanGoUp) {
					viewModel.GoUp();
				}
				return true;
			case ShortcutActionIds.NavFocusAddress:
				AddressBar.EnterEditMode();
				return true;
			case ShortcutActionIds.NavRefresh:
				viewModel.RefreshCommand.Execute(null);
				return true;
			case ShortcutActionIds.NavLocateInTree:
				_ = viewModel.LocateSelectedOrCurrentInTreeAsync();
				return true;
			case ShortcutActionIds.NavRecentLocations:
				ShowRecentLocationsMenu(RecentLocationsButton);
				return true;
			case ShortcutActionIds.NavQuickJumpPalette:
				ToggleQuickJumpPalette();
				return true;
			case ShortcutActionIds.NavGoThisPc:
				_ = viewModel.NavigateActiveTabAsync(ExplorerLocation.ThisPc, recordHistory: true, syncTree: true);
				return true;
			case ShortcutActionIds.NavGoQuickAccess:
				_ = viewModel.NavigateActiveTabAsync(ExplorerLocation.QuickAccess, recordHistory: true, syncTree: true);
				return true;
			case ShortcutActionIds.NavGoRecycleBin:
				_ = viewModel.NavigateActiveTabAsync(ExplorerLocation.RecycleBin, recordHistory: true, syncTree: true);
				return true;
			case ShortcutActionIds.NavGoDesktop:
				viewModel.NavigateToSystemFolderKind(SystemTreeFolderKind.Desktop);
				return true;
			case ShortcutActionIds.NavGoDownloads:
				viewModel.NavigateToSystemFolderKind(SystemTreeFolderKind.Downloads);
				return true;
			case ShortcutActionIds.NavGoDocuments:
				viewModel.NavigateToSystemFolderKind(SystemTreeFolderKind.Documents);
				return true;
			case ShortcutActionIds.NavGoDriveRoot:
				viewModel.GoToCurrentDriveRoot();
				return true;

			// 2. 多标签、工作区与多窗口
			case ShortcutActionIds.TabNew:
				viewModel.NewTabCommand.Execute(null);
				return true;
			case ShortcutActionIds.TabClose:
				viewModel.CloseActiveTabCommand.Execute(null);
				return true;
			case ShortcutActionIds.TabRestoreClosed:
				_ = viewModel.RestoreLastClosedTab();
				return true;
			case ShortcutActionIds.TabDuplicate:
				viewModel.DuplicateTab(viewModel.ActiveTab);
				return true;
			case ShortcutActionIds.TabToggleLock:
				viewModel.ToggleTabLock(viewModel.ActiveTab);
				return true;
			case ShortcutActionIds.TabRenameAlias:
				viewModel.PromptRenameTabAlias(viewModel.ActiveTab);
				return true;
			case ShortcutActionIds.TabNext:
				viewModel.SwitchRelativeTab(1);
				return true;
			case ShortcutActionIds.TabPrevious:
				viewModel.SwitchRelativeTab(-1);
				return true;
			case ShortcutActionIds.TabSwitchLastActive:
				viewModel.ActivateLastActiveTab();
				return true;
			case ShortcutActionIds.TabFirst:
				viewModel.ActivateFirstTab();
				return true;
			case ShortcutActionIds.TabLast:
				viewModel.ActivateLastTab();
				return true;
			case ShortcutActionIds.TabMoveLeft:
				viewModel.MoveTabByDelta(viewModel.ActiveTab, -1);
				return true;
			case ShortcutActionIds.TabMoveRight:
				viewModel.MoveTabByDelta(viewModel.ActiveTab, 1);
				return true;
			case ShortcutActionIds.TabCloseOthers:
				viewModel.CloseOtherTabs(viewModel.ActiveTab);
				return true;
			case ShortcutActionIds.TabCloseLeft:
				viewModel.CloseTabsToLeft(viewModel.ActiveTab);
				return true;
			case ShortcutActionIds.TabCloseRight:
				viewModel.CloseTabsToRight(viewModel.ActiveTab);
				return true;
			case ShortcutActionIds.TabCloseAllUnlocked:
				viewModel.CloseAllUnlockedTabs();
				return true;
			case ShortcutActionIds.TabCloseDuplicates:
				_ = viewModel.CloseDuplicatePathTabs();
				return true;
			case ShortcutActionIds.TabMoveToNewWindow:
				viewModel.MoveTabToNewWindow(viewModel.ActiveTab);
				return true;
			case ShortcutActionIds.TabSaveWorkspace:
				viewModel.PromptSaveCurrentWorkspace();
				return true;
			case ShortcutActionIds.TabQuickSwitch:
				OpenTabQuickSwitcherPopup(AllTabsDropdownButton);
				return true;
			case ShortcutActionIds.WindowNew:
				viewModel.NewWindowCommand.Execute(null);
				return true;
			case ShortcutActionIds.WindowToggleTopmost:
				viewModel.ToggleWindowTopmost();
				return true;
			case ShortcutActionIds.TabActivate1:
				viewModel.ActivateTabByNumberShortcut(1);
				return true;
			case ShortcutActionIds.TabActivate2:
				viewModel.ActivateTabByNumberShortcut(2);
				return true;
			case ShortcutActionIds.TabActivate3:
				viewModel.ActivateTabByNumberShortcut(3);
				return true;
			case ShortcutActionIds.TabActivate4:
				viewModel.ActivateTabByNumberShortcut(4);
				return true;
			case ShortcutActionIds.TabActivate5:
				viewModel.ActivateTabByNumberShortcut(5);
				return true;
			case ShortcutActionIds.TabActivate6:
				viewModel.ActivateTabByNumberShortcut(6);
				return true;
			case ShortcutActionIds.TabActivate7:
				viewModel.ActivateTabByNumberShortcut(7);
				return true;
			case ShortcutActionIds.TabActivate8:
				viewModel.ActivateTabByNumberShortcut(8);
				return true;
			case ShortcutActionIds.TabActivate9:
				viewModel.ActivateTabByNumberShortcut(9);
				return true;

			// 3. 文件与文件夹操作
			case ShortcutActionIds.FileRename:
				viewModel.RequestRenameSelectedEntry();
				return true;
			case ShortcutActionIds.FileBatchRename:
				_ = viewModel.ShowBatchRenameForSelectionAsync();
				return true;
			case ShortcutActionIds.FileNewFolder:
				_ = viewModel.CreateNewFolderInCurrentTabAsync();
				return true;
			case ShortcutActionIds.FileNewTextFile:
				_ = viewModel.CreateNewFileInCurrentTabAsync("新建文本文档.txt");
				return true;
			case ShortcutActionIds.FileDelete:
				_ = viewModel.DeleteSelectionAsync(permanent: false);
				return true;
			case ShortcutActionIds.FileDeletePermanent:
				_ = viewModel.DeleteSelectionAsync(permanent: true);
				return true;
			case ShortcutActionIds.FileCopy:
				viewModel.CopySelectionToClipboard();
				return true;
			case ShortcutActionIds.FileCut:
				viewModel.CutSelectionToClipboard();
				return true;
			case ShortcutActionIds.FilePaste:
				_ = viewModel.PasteOrSmartJumpFromClipboardAsync();
				return true;
			case ShortcutActionIds.FileUndo:
				_ = viewModel.UndoLastFileOperationAsync();
				return true;
			case ShortcutActionIds.FileRedo:
				_ = viewModel.RedoLastFileOperationAsync();
				return true;
			case ShortcutActionIds.FileSelectAll:
				viewModel.ActiveSelectionModel.SelectAll();
				return true;
			case ShortcutActionIds.FileInvertSelection:
				viewModel.InvertSelectionInActiveTab();
				return true;
			case ShortcutActionIds.FileSelectSameExtension:
				_ = viewModel.SelectSameExtensionInActiveTab();
				return true;
			case ShortcutActionIds.FileSelectByPattern:
				viewModel.PromptSelectByPatternInActiveTab();
				return true;
			case ShortcutActionIds.FileProperties:
				viewModel.ShowPropertiesForSelectedOrCurrent();
				return true;
			case ShortcutActionIds.FileOpenWith:
				viewModel.ShowOpenWithForSelected();
				return true;
			case ShortcutActionIds.FileRevealInExplorer:
				viewModel.RevealSelectedOrCurrentInSystemExplorer();
				return true;
			case ShortcutActionIds.FileOpenInNewTab:
				viewModel.OpenSelectedFolderInNewTab();
				return true;

			// 4. 路径与剪贴板扩展
			case ShortcutActionIds.PathCopySelected:
				viewModel.CopySelectedPathsAsText();
				return true;
			case ShortcutActionIds.PathCopyCurrentDir:
				viewModel.CopyCurrentDirectoryPathToClipboard();
				return true;
			case ShortcutActionIds.PathCopyForwardSlash:
				viewModel.CopyFormattedPathsToClipboard(PathCopyFormat.ForwardSlashFullPath);
				return true;
			case ShortcutActionIds.PathCopyNameOnly:
				viewModel.CopyFormattedPathsToClipboard(PathCopyFormat.NameOnly);
				return true;
			case ShortcutActionIds.PathCopyStemOnly:
				viewModel.CopyFormattedPathsToClipboard(PathCopyFormat.StemWithoutExtension);
				return true;
			case ShortcutActionIds.PathCopyParentDir:
				viewModel.CopyFormattedPathsToClipboard(PathCopyFormat.ParentDirectory);
				return true;

			// 5. 视图、排序、分组与展开视图
			case ShortcutActionIds.ViewDetails:
				viewModel.SetViewMode(ExplorerViewMode.Details);
				return true;
			case ShortcutActionIds.ViewThumbnails:
				viewModel.SetViewMode(ExplorerViewMode.Thumbnails);
				return true;
			case ShortcutActionIds.ViewWaterfall:
				viewModel.SetViewMode(ExplorerViewMode.Waterfall);
				return true;
			case ShortcutActionIds.ViewWaterfallToggleOrientation:
				viewModel.ToggleWaterfallOrientation();
				return true;
			case ShortcutActionIds.ViewCycleMode:
				viewModel.ToggleViewModeCommand.Execute(null);
				return true;
			case ShortcutActionIds.ViewBranchToggle:
				if (viewModel.ToggleBranchViewCommand.CanExecute(null)) {
					viewModel.ToggleBranchViewCommand.Execute(null);
				}
				return true;
			case ShortcutActionIds.ViewBranchToggleFolders:
				if (viewModel.ToggleBranchIncludeFoldersCommand.CanExecute(null)) {
					viewModel.ToggleBranchIncludeFoldersCommand.Execute(null);
				}
				return true;
			case ShortcutActionIds.ViewBranchCycleDepth:
				if (viewModel.CycleBranchMaxDepthCommand.CanExecute(null)) {
					viewModel.CycleBranchMaxDepthCommand.Execute(null);
				}
				return true;
			case ShortcutActionIds.ViewBranchToggleArchives:
				if (viewModel.ToggleBranchIncludeArchivesCommand.CanExecute(null)) {
					viewModel.ToggleBranchIncludeArchivesCommand.Execute(null);
				}
				return true;
			case ShortcutActionIds.ViewSortName:
				viewModel.ToggleSortByColumnFromShortcut(FileSortColumn.Name);
				return true;
			case ShortcutActionIds.ViewSortModified:
				viewModel.ToggleSortByColumnFromShortcut(FileSortColumn.ModifiedTime);
				return true;
			case ShortcutActionIds.ViewSortSize:
				viewModel.ToggleSortByColumnFromShortcut(FileSortColumn.Size);
				return true;
			case ShortcutActionIds.ViewSortType:
				viewModel.ToggleSortByColumnFromShortcut(FileSortColumn.Type);
				return true;
			case ShortcutActionIds.ViewGroupNone:
				viewModel.SetGrouping(FileGroupBy.None);
				return true;
			case ShortcutActionIds.ViewGroupModified:
				viewModel.SetGrouping(FileGroupBy.ModifiedTime);
				return true;
			case ShortcutActionIds.ViewGroupType:
				viewModel.SetGrouping(FileGroupBy.Type);
				return true;
			case ShortcutActionIds.ViewGroupSize:
				viewModel.SetGrouping(FileGroupBy.Size);
				return true;
			case ShortcutActionIds.ViewGroupParentDir:
				viewModel.SetGrouping(FileGroupBy.ParentDirectory);
				return true;
			case ShortcutActionIds.ViewGroupsCollapseAll:
				viewModel.SetAllGroupsCollapsed(collapseAll: true);
				return true;
			case ShortcutActionIds.ViewGroupsExpandAll:
				viewModel.SetAllGroupsCollapsed(collapseAll: false);
				return true;
			case ShortcutActionIds.ViewZoomIn:
				viewModel.ZoomActiveView(1);
				return true;
			case ShortcutActionIds.ViewZoomOut:
				viewModel.ZoomActiveView(-1);
				return true;
			case ShortcutActionIds.ViewThumbSlot1:
				viewModel.ApplyThumbnailPresetByShortcutSlot(1);
				return true;
			case ShortcutActionIds.ViewThumbSlot2:
				viewModel.ApplyThumbnailPresetByShortcutSlot(2);
				return true;
			case ShortcutActionIds.ViewThumbSlot3:
				viewModel.ApplyThumbnailPresetByShortcutSlot(3);
				return true;
			case ShortcutActionIds.ViewThumbCycleStretch:
				viewModel.CycleThumbnailStretchMode();
				return true;
			case ShortcutActionIds.ViewSaveFolderRule:
				viewModel.SaveCurrentViewAsFolderRule();
				return true;
			case ShortcutActionIds.ViewRevertFolderRule:
				viewModel.RevertCurrentFolderViewToProfile();
				return true;
			case ShortcutActionIds.ViewToggleSidebar:
				viewModel.ToggleSidebar();
				return true;

			// 6. 预览、筛选与搜索
			case ShortcutActionIds.PreviewToggle:
				viewModel.IsPreviewPaneOpen = !viewModel.IsPreviewPaneOpen;
				return true;
			case ShortcutActionIds.PreviewToggleDock:
				viewModel.TogglePreviewPaneDockPosition();
				return true;
			case ShortcutActionIds.PreviewQuickLook:
				return TryTriggerQuickLookFromKeyboard();
			case ShortcutActionIds.SearchLiveFilter:
				FilterSearchBox.ActivateBox(recursiveSearchMode: false);
				return true;
			case ShortcutActionIds.SearchRecursive:
				FilterSearchBox.ActivateBox(recursiveSearchMode: true);
				return true;
			case ShortcutActionIds.SearchNewTab:
				_ = viewModel.OpenNewDedicatedSearchTabAsync();
				return true;
			case ShortcutActionIds.SearchDetachToNewTab:
				_ = viewModel.DetachActiveSearchToNewTab();
				return true;
			case ShortcutActionIds.SearchClear:
				viewModel.ClearFilterOrExitSearch();
				return true;

			// 7. 工具、外观与诊断
			case ShortcutActionIds.ToolsCalcFolderSizes:
				_ = viewModel.CalculateAllFolderSizesInActiveTabAsync();
				return true;
			case ShortcutActionIds.ToolsCalcHashes:
				_ = viewModel.CalculateAllFileHashesInActiveTabAsync();
				return true;
			case ShortcutActionIds.ToolsCompareSelected:
				viewModel.CompareSelectedTwoItems();
				return true;
			case ShortcutActionIds.ToolsStorageAnalysis:
				viewModel.ShowStorageAnalysis(null, Views.Dialogs.StorageAnalysisInitialTab.SpaceBreakdown);
				return true;
			case ShortcutActionIds.ToolsToggleCustomHide:
				viewModel.IsCustomHideRulesEnabled = !viewModel.IsCustomHideRulesEnabled;
				return true;
			case ShortcutActionIds.ToolsToggleHidden:
				viewModel.ToggleHiddenItemsCommand.Execute(null);
				return true;
			case ShortcutActionIds.ToolsOpenTerminal:
				viewModel.OpenTabDirectoryInTerminal(viewModel.ActiveTab);
				return true;
			case ShortcutActionIds.ToolsOpenGitWorkbench:
				viewModel.OpenGitWorkbench();
				return true;
			case ShortcutActionIds.ToolsToggleQuickAccessPin:
				viewModel.ToggleCurrentDirectoryQuickAccessPin();
				return true;
			case ShortcutActionIds.ToolsClearTreeRecentLocations:
				_ = viewModel.PromptAndClearRecentVisitedLocationsWithUndoAsync();
				return true;
			case ShortcutActionIds.ToolsCycleTheme:
				viewModel.CycleThemeCommand.Execute(null);
				return true;
			case ShortcutActionIds.ToolsOpenSettings:
				viewModel.ShowSettingsCommand.Execute(null);
				return true;

			default:
				return false;
		}
	}

	private void MainWindow_PreviewMouseUp(object sender, MouseButtonEventArgs e) {
		if (e.ChangedButton == MouseButton.XButton1) {
			if (viewModel.CanGoBack) {
				viewModel.GoBack();
			}
			e.Handled = true;
		} else if (e.ChangedButton == MouseButton.XButton2) {
			if (viewModel.CanGoForward) {
				viewModel.GoForward();
			}
			e.Handled = true;
		}
	}

	private void FileDetailsView_PreviewMouseWheel(object sender, MouseWheelEventArgs e) {
		if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && e.Delta != 0) {
			viewModel.AdjustListFontSize(e.Delta > 0 ? 1 : -1);
			e.Handled = true;
		}
	}

	#endregion

	#region 多标签点击、中键关闭、触屏安全拖拽重排与右键菜单

	private void TabStripScroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e) {
		if (tabStripSmoothScroll.HandleMouseWheel(e.Delta)) {
			e.Handled = true;
		}
	}

	private void TabCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
		if (sender is not Border { Tag: ExplorerTabViewModel tab } border || tab.IsClosing) {
			return;
		}

		// 若点在标签右侧关闭 Button 上，交由关闭命令自身响应
		if (e.OriginalSource is DependencyObject src && ViewHelper.FindVisualParent<Button>(src) is not null) {
			return;
		}

		forceFocusNextWorkspaceSync = true;
		viewModel.ActivateTab(tab);

		if (Controls.TouchTapHoldStateMachine.IsTouchPromotedMouseEvent(e)) {
			return;
		}

		draggingTab = tab;
		draggingTabBorder = border;
		isTabDragging = false;
		pendingTabInsertSlot = -1;
		tabMouseDownInStrip = e.GetPosition(TabsItemsControl);
		_ = border.CaptureMouse();
		e.Handled = true;
	}

	private void TabCard_MouseMove(object sender, MouseEventArgs e) {
		if (draggingTab is null || draggingTabBorder is null || e.LeftButton != MouseButtonState.Pressed) {
			return;
		}

		// 若拖拽轨迹离开标签栏（向下、向上或向左拖向侧边栏），且当前标签为本地目录，平滑转入 OLE 目录拖拽以支持固定到快速访问；
		// 若用户在中途把鼠标拖回标签栏，仍无缝恢复标签重排指示器与邻近让位体验，避免出现禁止图标或指示器丢失
		Point posInHost = e.GetPosition(TabStripHostPanel);
		double hostHeight = TabStripHostPanel.ActualHeight > 0.0 ? TabStripHostPanel.ActualHeight : 34.0;
		bool draggedOutOfTabStrip = posInHost.Y > hostHeight + 12.0
			|| posInHost.Y < -16.0
			|| posInHost.X < -24.0;

		if (draggedOutOfTabStrip
			&& draggingTab.CurrentLocation.Kind == LocationKind.LocalPath
			&& !string.IsNullOrWhiteSpace(draggingTab.CurrentLocation.Path)
			&& Directory.Exists(draggingTab.CurrentLocation.Path)) {
			Border dragSource = draggingTabBorder;
			ExplorerTabViewModel tab = draggingTab;
			string tabDirPath = tab.CurrentLocation.Path;
			CancelTabReorderDrag();

			oleDraggingTab = tab;
			isOleTabOverTabStrip = false;
			if (FindTabMotionHostForItem(tab) is TabHeaderMotionHost oleSrcHost) {
				oleSrcHost.SetDragGhostState(true);
			}

			void OnTabOleGiveFeedback(object s, GiveFeedbackEventArgs args) {
				if (isOleTabOverTabStrip) {
					if (args.Effects == DragDropEffects.None || !IsCursorInsideTabStripRoot()) {
						LeaveOleTabStripHover();
						return;
					}
					args.UseDefaultCursors = false;
					Mouse.SetCursor(Cursors.Arrow);
					args.Handled = true;
				}
			}

			DataObject dataObj = ExplorerDropHelper.CreateDirectoryReferenceDataObject(tabDirPath);
			dataObj.SetData(InternalTabReorderDragFormat, true);
			dragSource.GiveFeedback += OnTabOleGiveFeedback;
			try {
				_ = DragDrop.DoDragDrop(dragSource, dataObj, DragDropEffects.Link | DragDropEffects.Copy);
			} finally {
				dragSource.GiveFeedback -= OnTabOleGiveFeedback;
				LeaveOleTabStripHover();
				if (oleDraggingTab is not null && FindTabMotionHostForItem(oleDraggingTab) is TabHeaderMotionHost endHost) {
					endHost.SetDragGhostState(false);
				}
				oleDraggingTab = null;
			}
			e.Handled = true;
			return;
		}

		Point curPos = e.GetPosition(TabsItemsControl);
		if (!isTabDragging) {
			if (Math.Abs(curPos.X - tabMouseDownInStrip.X) < TabDragThresholdDip) {
				return;
			}
			isTabDragging = true;
			if (FindTabMotionHostForItem(draggingTab) is TabHeaderMotionHost srcHost) {
				srcHost.SetDragGhostState(true);
			}
		}

		int fromIndex = viewModel.Tabs.IndexOf(draggingTab);
		if (fromIndex < 0) {
			CancelTabReorderDrag();
			return;
		}

		AutoScrollTabStripNearEdges(e.GetPosition(TabStripScroller));
		UpdateTabReorderDropVisuals(fromIndex, curPos.X);
	}

	private void AutoScrollTabStripNearEdges(Point posInScroller) {
		if (TabStripScroller.ScrollableWidth <= 0.5) {
			return;
		}
		if (posInScroller.X < 28.0 && TabStripScroller.HorizontalOffset > 0.0) {
			TabStripScroller.ScrollToHorizontalOffset(Math.Max(0.0, TabStripScroller.HorizontalOffset - 12.0));
		} else if (posInScroller.X > TabStripScroller.ViewportWidth - 28.0
			&& TabStripScroller.HorizontalOffset < TabStripScroller.ScrollableWidth) {
			TabStripScroller.ScrollToHorizontalOffset(Math.Min(TabStripScroller.ScrollableWidth, TabStripScroller.HorizontalOffset + 12.0));
		}
	}

	private bool IsInternalTabReorderOleDrag(IDataObject? data) =>
		oleDraggingTab is not null && data is not null && data.GetDataPresent(InternalTabReorderDragFormat);

	private void LeaveOleTabStripHover() {
		if (!isOleTabOverTabStrip && pendingTabInsertSlot < 0 && tabDropInsertAdorner is null) {
			return;
		}
		isOleTabOverTabStrip = false;
		pendingTabInsertSlot = -1;
		HideTabDropInsertAdorner();
		ApplyTabNeighborParting(-1, -1);
	}

	private void TabStrip_PreviewDragEnter(object sender, DragEventArgs e) => HandleOleTabReorderDragOver(e);

	private void TabStrip_PreviewDragOver(object sender, DragEventArgs e) => HandleOleTabReorderDragOver(e);

	private void HandleOleTabReorderDragOver(DragEventArgs e) {
		if (!IsInternalTabReorderOleDrag(e.Data)) {
			return;
		}

		ClearTabDropHighlight();
		StopTabDragSwitchTimer();

		int fromIndex = oleDraggingTab is not null ? viewModel.Tabs.IndexOf(oleDraggingTab) : -1;
		if (fromIndex < 0) {
			LeaveOleTabStripHover();
			e.Effects = DragDropEffects.None;
			e.Handled = true;
			return;
		}

		isOleTabOverTabStrip = true;
		if (FindTabMotionHostAtIndex(fromIndex) is TabHeaderMotionHost srcHost) {
			srcHost.SetDragGhostState(true);
		}

		AutoScrollTabStripNearEdges(e.GetPosition(TabStripScroller));
		UpdateTabReorderDropVisuals(fromIndex, e.GetPosition(TabsItemsControl).X);
		e.Effects = DragDropEffects.Link;
		e.Handled = true;
	}

	private bool IsCursorInsideTabStripRoot() {
		if (!GetCursorPos(out NativePoint screenPt) || !TabStripRootGrid.IsVisible) {
			return false;
		}
		try {
			Point local = TabStripRootGrid.PointFromScreen(new Point(screenPt.X, screenPt.Y));
			return local.X >= 0.0
				&& local.Y >= 0.0
				&& local.X <= TabStripRootGrid.ActualWidth
				&& local.Y <= TabStripRootGrid.ActualHeight;
		} catch {
			return false;
		}
	}

	private void TabStrip_PreviewDragLeave(object sender, DragEventArgs e) {
		if (!IsInternalTabReorderOleDrag(e.Data)) {
			return;
		}

		if (!IsCursorInsideTabStripRoot()) {
			LeaveOleTabStripHover();
		}
		e.Handled = true;
	}

	private void TabStrip_PreviewDrop(object sender, DragEventArgs e) {
		if (!IsInternalTabReorderOleDrag(e.Data)) {
			return;
		}

		ExplorerTabViewModel? movedTab = oleDraggingTab;
		int finalSlot = pendingTabInsertSlot;
		LeaveOleTabStripHover();
		if (movedTab is not null && FindTabMotionHostForItem(movedTab) is TabHeaderMotionHost dropSrcHost) {
			dropSrcHost.SetDragGhostState(false);
		}

		if (movedTab is not null && finalSlot >= 0) {
			int fromIndex = viewModel.Tabs.IndexOf(movedTab);
			if (TabReorderDropMath.IsEffectiveMove(fromIndex, finalSlot, viewModel.Tabs.Count)) {
				int targetIndex = TabReorderDropMath.ComputeFinalTargetIndex(fromIndex, finalSlot, viewModel.Tabs.Count);
				viewModel.ReorderTab(fromIndex, targetIndex);
			}
		}

		e.Effects = DragDropEffects.Link;
		e.Handled = true;
	}

	private void TabStrip_DragOver(object sender, DragEventArgs e) {
		// 外部文件拖过标签栏空白处（未命中任何 TabCardBorder）时明确禁用放置
		if (!IsInternalTabReorderOleDrag(e.Data)) {
			e.Effects = DragDropEffects.None;
			e.Handled = true;
		}
	}

	private void TabCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
		ExplorerTabViewModel? movedTab = draggingTab;
		bool wasDragging = isTabDragging;
		int finalSlot = pendingTabInsertSlot;

		CancelTabReorderDrag();

		if (wasDragging && movedTab is not null && finalSlot >= 0) {
			int fromIndex = viewModel.Tabs.IndexOf(movedTab);
			if (TabReorderDropMath.IsEffectiveMove(fromIndex, finalSlot, viewModel.Tabs.Count)) {
				int targetIndex = TabReorderDropMath.ComputeFinalTargetIndex(fromIndex, finalSlot, viewModel.Tabs.Count);
				viewModel.ReorderTab(fromIndex, targetIndex);
			}
		}
	}

	private void TabCard_LostMouseCapture(object sender, MouseEventArgs e) {
		if (draggingTab is not null) {
			CancelTabReorderDrag();
		}
	}

	private void UpdateTabReorderDropVisuals(int fromIndex, double pointerXInItems) {
		int count = viewModel.Tabs.Count;
		if (count <= 1) {
			pendingTabInsertSlot = -1;
			HideTabDropInsertAdorner();
			ApplyTabNeighborParting(-1, fromIndex);
			return;
		}

		(double Left, double Width)[] bounds = new (double Left, double Width)[count];
		int validCount = 0;
		for (int i = 0; i < count; i++) {
			if (TabsItemsControl.ItemContainerGenerator.ContainerFromIndex(i) is FrameworkElement container
				&& container.ActualWidth > 0.0) {
				Point leftPt = container.TranslatePoint(new Point(0.0, 0.0), TabsItemsControl);
				bounds[i] = (leftPt.X, container.ActualWidth);
				validCount++;
			} else {
				double fallbackLeft = i > 0 ? bounds[i - 1].Left + bounds[i - 1].Width : 0.0;
				bounds[i] = (fallbackLeft, 120.0);
			}
		}
		if (validCount == 0) {
			return;
		}

		int slot = TabReorderDropMath.ComputeInsertionSlot(pointerXInItems, bounds);
		pendingTabInsertSlot = slot;

		if (!TabReorderDropMath.IsEffectiveMove(fromIndex, slot, count)) {
			HideTabDropInsertAdorner();
			ApplyTabNeighborParting(-1, fromIndex);
			return;
		}

		double gapXInItems;
		if (slot <= 0) {
			gapXInItems = bounds[0].Left - 1.0;
		} else if (slot >= count) {
			gapXInItems = bounds[count - 1].Left + bounds[count - 1].Width + 1.0;
		} else {
			double prevRight = bounds[slot - 1].Left + bounds[slot - 1].Width;
			double nextLeft = bounds[slot].Left;
			gapXInItems = (prevRight + nextLeft) * 0.5;
		}

		Point gapInHost = TabsItemsControl.TranslatePoint(new Point(gapXInItems, 0.0), TabStripHostPanel);
		Point scrollerTopLeft = TabStripScroller.TranslatePoint(new Point(0.0, 0.0), TabStripHostPanel);
		double scrollerRight = scrollerTopLeft.X + TabStripScroller.ActualWidth;
		double hostH = TabStripHostPanel.ActualHeight > 0.0 ? TabStripHostPanel.ActualHeight : 34.0;

		EnsureTabDropInsertAdorner();
		tabDropInsertAdorner?.UpdatePosition(
			targetX: gapInHost.X,
			topY: Math.Max(2.0, scrollerTopLeft.Y - 1.0),
			bottomY: hostH - 1.0,
			visibleLeft: scrollerTopLeft.X,
			visibleRight: scrollerRight
		);

		ApplyTabNeighborParting(slot, fromIndex);
	}

	private void ApplyTabNeighborParting(int insertSlot, int draggingFromIndex) {
		const double partShiftDip = 3.0;
		int count = viewModel.Tabs.Count;
		for (int i = 0; i < count; i++) {
			TabHeaderMotionHost? host = FindTabMotionHostAtIndex(i);
			if (host is null) {
				continue;
			}
			double targetOffset = 0.0;
			if (insertSlot >= 0 && i != draggingFromIndex) {
				if (i == insertSlot - 1) {
					targetOffset = -partShiftDip;
				} else if (i == insertSlot) {
					targetOffset = partShiftDip;
				}
			}
			host.SetDragPartOffset(targetOffset, animate: true);
		}
	}

	private void EnsureTabDropInsertAdorner() {
		if (tabDropInsertAdorner is not null) {
			return;
		}
		AdornerLayer? layer = AdornerLayer.GetAdornerLayer(TabStripHostPanel);
		if (layer is null) {
			return;
		}
		tabDropAdornerLayer = layer;
		tabDropInsertAdorner = new TabDropInsertAdorner(TabStripHostPanel);
		layer.Add(tabDropInsertAdorner);
	}

	private void HideTabDropInsertAdorner() {
		if (tabDropInsertAdorner is not null) {
			tabDropInsertAdorner.Reset();
			tabDropAdornerLayer?.Remove(tabDropInsertAdorner);
			tabDropInsertAdorner = null;
			tabDropAdornerLayer = null;
		}
	}

	private void CancelTabReorderDrag() {
		if (draggingTabBorder is not null && draggingTabBorder.IsMouseCaptured) {
			draggingTabBorder.ReleaseMouseCapture();
		}
		if (draggingTab is not null && FindTabMotionHostForItem(draggingTab) is TabHeaderMotionHost srcHost) {
			srcHost.SetDragGhostState(false);
		}
		HideTabDropInsertAdorner();
		ApplyTabNeighborParting(-1, -1);
		draggingTab = null;
		draggingTabBorder = null;
		isTabDragging = false;
		pendingTabInsertSlot = -1;
	}

	private void AnimateTabCloseHeader(ExplorerTabViewModel tab, Action onCompleted) {
		TabAnimationStyle style = AppSettingsService.Instance.Model.TabAnimationStyle;
		if (style == TabAnimationStyle.None) {
			onCompleted();
			return;
		}
		TabHeaderMotionHost? host = FindTabMotionHostForItem(tab);
		if (host is null) {
			onCompleted();
			return;
		}
		host.PlayExitAnimation(style, onCompleted);
	}

	private TabHeaderMotionHost? FindTabMotionHostForItem(ExplorerTabViewModel tab) {
		if (TabsItemsControl.ItemContainerGenerator.ContainerFromItem(tab) is DependencyObject container) {
			return FindVisualChildMotionHost(container);
		}
		return null;
	}

	private TabHeaderMotionHost? FindTabMotionHostAtIndex(int index) {
		if (TabsItemsControl.ItemContainerGenerator.ContainerFromIndex(index) is DependencyObject container) {
			return FindVisualChildMotionHost(container);
		}
		return null;
	}

	private static TabHeaderMotionHost? FindVisualChildMotionHost(DependencyObject root) {
		int count = VisualTreeHelper.GetChildrenCount(root);
		for (int i = 0; i < count; i++) {
			DependencyObject child = VisualTreeHelper.GetChild(root, i);
			if (child is TabHeaderMotionHost host) {
				return host;
			}
			TabHeaderMotionHost? nested = FindVisualChildMotionHost(child);
			if (nested is not null) {
				return nested;
			}
		}
		return null;
	}

	private void TabCard_MouseUp(object sender, MouseButtonEventArgs e) {
		if (e.ChangedButton == MouseButton.Middle && sender is Border { Tag: ExplorerTabViewModel tab }) {
			viewModel.CloseTab(tab);
			e.Handled = true;
		}
	}

	private void TabCard_MouseRightButtonUp(object sender, MouseButtonEventArgs e) {
		if (sender is not Border { Tag: ExplorerTabViewModel tab } border) {
			return;
		}

		ContextMenu menu = ExplorerContextMenuBuilder.BuildTabContextMenu(border, viewModel, tab);
		menu.IsOpen = true;
		e.Handled = true;
	}

	private sealed class TabQuickSwitchRowItem(ExplorerTabViewModel tab) {
		public ExplorerTabViewModel Tab { get; } = tab;
		public string Title => Tab.Title;
		public string AddressText => Tab.AddressText;
		public IconNameEnum Icon => Tab.IsActive ? IconNameEnum.Checkmark_Regular : Tab.TabIcon;
		public bool IsActive => Tab.IsActive;
		public Visibility LockVisibility => Tab.IsLocked ? Visibility.Visible : Visibility.Collapsed;
		public Visibility CloseButtonVisibility => Tab.IsLocked ? Visibility.Collapsed : Visibility.Visible;
	}

	private void AllTabsDropdownButton_Click(object sender, RoutedEventArgs e) {
		if (TabQuickSwitcherPopup.IsOpen) {
			TabQuickSwitcherPopup.IsOpen = false;
			return;
		}
		OpenTabQuickSwitcherPopup(AllTabsDropdownButton);
	}

	private double ComputeTabQuickSwitcherHorizontalOffset(FrameworkElement anchor, double popupWidth) {
		try {
			Point rightEdge = anchor.TransformToAncestor(this).Transform(new Point(anchor.ActualWidth, 0.0));
			if (rightEdge.X < popupWidth + 8.0) {
				return 0.0;
			}
		} catch {
		}
		return Math.Min(0.0, anchor.ActualWidth - popupWidth);
	}

	private void OpenTabQuickSwitcherPopup(UIElement anchorTarget) {
		TabQuickSwitcherPopup.PlacementTarget = anchorTarget;
		TabQuickSwitcherPopup.Placement = ReferenceEquals(anchorTarget, StatusTabsCountButton)
			? PlacementMode.Top
			: PlacementMode.Bottom;
		if (anchorTarget is FrameworkElement fe) {
			TabQuickSwitcherPopup.HorizontalOffset = ComputeTabQuickSwitcherHorizontalOffset(fe, 376.0);
		} else {
			TabQuickSwitcherPopup.HorizontalOffset = 0.0;
		}

		TabQuickSearchBox.Text = string.Empty;
		RefreshTabQuickSwitcherList();
		TabQuickSwitcherPopup.IsOpen = true;

		_ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => {
			if (!TabQuickSwitcherPopup.IsOpen) {
				return;
			}
			_ = TabQuickSearchBox.Focus();
			_ = Keyboard.Focus(TabQuickSearchBox);
		});
	}

	private void TabQuickSwitcherPopup_Opened(object? sender, EventArgs e) {
		if (TabQuickSwitcherPopup.PlacementTarget is FrameworkElement fe) {
			double popupWidth = TabQuickSwitcherPopup.Child is FrameworkElement child && child.ActualWidth > 0
				? child.ActualWidth
				: 376.0;
			TabQuickSwitcherPopup.HorizontalOffset = ComputeTabQuickSwitcherHorizontalOffset(fe, popupWidth);
		}
	}

	private void TabQuickNewTab_Click(object sender, RoutedEventArgs e) {
		TabQuickSwitcherPopup.IsOpen = false;
		viewModel.NewTabCommand.Execute(null);
	}

	private void TabQuickNewSearchTab_Click(object sender, RoutedEventArgs e) {
		TabQuickSwitcherPopup.IsOpen = false;
		_ = viewModel.OpenNewDedicatedSearchTabAsync();
	}

	private void NewTabStripButton_MouseRightButtonUp(object sender, MouseButtonEventArgs e) {
		if (sender is not UIElement target) {
			return;
		}
		ContextMenu menu = ExplorerContextMenuBuilder.BuildNewTabButtonMenu(target, viewModel);
		menu.IsOpen = true;
		e.Handled = true;
	}

	private void FocusWorkbenchQueryInput() => _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => {
		SearchWorkbenchPanel.UpdateLayout();
		if (SearchWorkbenchPanel.IsVisible && WorkbenchQueryTextBox.IsVisible) {
			_ = WorkbenchQueryTextBox.Focus();
			Keyboard.Focus(WorkbenchQueryTextBox);
			WorkbenchQueryTextBox.SelectAll();
		}
	});

	private void WorkbenchInput_PreviewKeyDown(object sender, KeyEventArgs e) {
		Key actualKey = e.Key == Key.System ? e.SystemKey : e.Key;
		ModifierKeys mods = Keyboard.Modifiers;
		if (actualKey == Key.Enter) {
			bool inNewTab = (mods & ModifierKeys.Alt) != 0;
			_ = viewModel.ExecuteWorkbenchSearchAsync(openInNewTab: inNewTab);
			e.Handled = true;
			return;
		}

		if (actualKey == Key.Down && mods == ModifierKeys.None) {
			FocusActiveItemsViewFromInputBox();
			e.Handled = true;
			return;
		}

		if (actualKey == Key.Escape && viewModel.IsSearchRunning) {
			viewModel.StopActiveSearch();
			e.Handled = true;
		}
	}

	private void RefreshTabQuickSwitcherList() {
		string query = (TabQuickSearchBox.Text ?? string.Empty).Trim();
		TabQuickSearchPlaceholder.Visibility = query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

		List<TabQuickSwitchRowItem> items = new(viewModel.Tabs.Count);
		int activeRowIndex = -1;
		foreach (ExplorerTabViewModel tab in viewModel.Tabs) {
			if (query.Length > 0
				&& !tab.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
				&& !tab.AddressText.Contains(query, StringComparison.OrdinalIgnoreCase)) {
				continue;
			}
			if (tab.IsActive) {
				activeRowIndex = items.Count;
			}
			items.Add(new TabQuickSwitchRowItem(tab));
		}

		TabQuickSwitchListBox.ItemsSource = items;
		TabQuickCountLabel.Text = query.Length == 0
			? $"{items.Count}"
			: $"{items.Count}/{viewModel.Tabs.Count}";

		if (items.Count > 0) {
			int targetIdx = query.Length == 0 && activeRowIndex >= 0 ? activeRowIndex : 0;
			TabQuickSwitchListBox.SelectedIndex = targetIdx;
			TabQuickSwitchListBox.ScrollIntoView(items[targetIdx]);
		} else {
			TabQuickSwitchListBox.SelectedIndex = -1;
		}

		if (viewModel.CanRestoreClosedTab) {
			TabQuickRestoreLabel.Text = viewModel.NextClosedTabTitle is { Length: > 0 } closedTitle
				? $"恢复关闭的标签页: {closedTitle}"
				: "恢复关闭的标签页";
			TabQuickRestorePanel.Visibility = Visibility.Visible;
		} else {
			TabQuickRestorePanel.Visibility = Visibility.Collapsed;
		}
	}

	private void TabQuickSearchBox_TextChanged(object sender, TextChangedEventArgs e) {
		if (TabQuickSwitcherPopup.IsOpen) {
			RefreshTabQuickSwitcherList();
		}
	}

	private void TabQuickSearchBox_PreviewKeyDown(object sender, KeyEventArgs e) {
		Key actualKey = e.Key == Key.System ? e.SystemKey : e.Key;
		if (actualKey == Key.Escape) {
			TabQuickSwitcherPopup.IsOpen = false;
			e.Handled = true;
			return;
		}

		if (actualKey == Key.Down) {
			int count = TabQuickSwitchListBox.Items.Count;
			if (count > 0) {
				int next = (TabQuickSwitchListBox.SelectedIndex + 1) % count;
				TabQuickSwitchListBox.SelectedIndex = next;
				TabQuickSwitchListBox.ScrollIntoView(TabQuickSwitchListBox.SelectedItem);
			}
			e.Handled = true;
			return;
		}

		if (actualKey == Key.Up) {
			int count = TabQuickSwitchListBox.Items.Count;
			if (count > 0) {
				int prev = TabQuickSwitchListBox.SelectedIndex <= 0 ? count - 1 : TabQuickSwitchListBox.SelectedIndex - 1;
				TabQuickSwitchListBox.SelectedIndex = prev;
				TabQuickSwitchListBox.ScrollIntoView(TabQuickSwitchListBox.SelectedItem);
			}
			e.Handled = true;
			return;
		}

		if (actualKey == Key.Enter) {
			if (TabQuickSwitchListBox.SelectedItem is TabQuickSwitchRowItem chosen) {
				TabQuickSwitcherPopup.IsOpen = false;
				viewModel.ActivateTab(chosen.Tab);
			}
			e.Handled = true;
			return;
		}

		if (actualKey == Key.W && Keyboard.Modifiers == ModifierKeys.Control) {
			if (TabQuickSwitchListBox.SelectedItem is TabQuickSwitchRowItem chosen && !chosen.Tab.IsLocked) {
				viewModel.CloseTab(chosen.Tab);
				RefreshTabQuickSwitcherList();
			}
			e.Handled = true;
		}
	}

	private void TabQuickSwitchRow_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
		if (e.OriginalSource is DependencyObject src && ViewHelper.FindVisualParent<Button>(src) is not null) {
			return;
		}
		if (sender is FrameworkElement { DataContext: TabQuickSwitchRowItem chosen }) {
			TabQuickSwitcherPopup.IsOpen = false;
			viewModel.ActivateTab(chosen.Tab);
			e.Handled = true;
		}
	}

	private void TabQuickSwitchRow_MouseUp(object sender, MouseButtonEventArgs e) {
		if (e.ChangedButton == MouseButton.Middle && sender is FrameworkElement { DataContext: TabQuickSwitchRowItem chosen }) {
			if (!chosen.Tab.IsLocked) {
				viewModel.CloseTab(chosen.Tab);
				RefreshTabQuickSwitcherList();
			}
			e.Handled = true;
		}
	}

	private void TabQuickSwitchCloseRow_Click(object sender, RoutedEventArgs e) {
		if (sender is Button { Tag: ExplorerTabViewModel tab } && !tab.IsLocked) {
			viewModel.CloseTab(tab);
			RefreshTabQuickSwitcherList();
		}
		e.Handled = true;
	}

	private void TabQuickRestoreClosed_Click(object sender, RoutedEventArgs e) {
		TabQuickSwitcherPopup.IsOpen = false;
		_ = viewModel.RestoreLastClosedTab();
	}

	private void TabQuickSwitcherPopup_Closed(object? sender, EventArgs e) => FocusActiveItemsViewIfAppropriate(forceEvenIfTreeFocused: true);

	#region 剪贴板内容查看器浮层

	private sealed record ClipboardInspectorRowItem(
		string FullPath,
		string DisplayName,
		string RightMetaText,
		string Subtitle,
		string FullToolTip,
		IconNameEnum Icon,
		Brush IconBrush,
		double RowOpacity,
		Visibility LocateVisibility,
		Visibility RemoveVisibility,
		bool IsExistingFileOrDir
	);

	private ClipboardInspectionResult currentClipboardSnapshot;
	private List<ClipboardInspectorRowItem> allClipboardRowItems = [];

	private void PasteToolbarButton_ToolTipOpening(object sender, ToolTipEventArgs e) {
		if (sender is Button btn) {
			btn.ToolTip = ExplorerClipboardService.Instance.BuildShortSummaryTooltip();
		}
	}

	private void PasteDropdownButton_Click(object sender, RoutedEventArgs e) {
		if (ClipboardInspectorPopup.IsOpen) {
			ClipboardInspectorPopup.IsOpen = false;
			return;
		}
		OpenClipboardInspectorPopup(PasteSplitContainer);
	}

	private void OpenClipboardInspectorPopup(UIElement anchorTarget) {
		ClipboardInspectorPopup.PlacementTarget = anchorTarget;
		ClipboardInspectorPopup.Placement = PlacementMode.Bottom;
		ClipboardInspectorPopup.HorizontalOffset = ComputeClipboardPopupHorizontalOffset(anchorTarget, 420.0);

		ClipboardFilterBox.Text = string.Empty;
		RefreshClipboardInspectorContent();
		ClipboardInspectorPopup.IsOpen = true;
	}

	private double ComputeClipboardPopupHorizontalOffset(UIElement anchor, double popupWidth) {
		try {
			if (anchor is FrameworkElement fe) {
				Point leftTop = fe.TransformToAncestor(this).Transform(new Point(0.0, 0.0));
				double winWidth = ActualWidth > 0.0 ? ActualWidth : 1080.0;
				if (leftTop.X + popupWidth > winWidth - 8.0) {
					return Math.Max(-leftTop.X + 8.0, (winWidth - 8.0) - (leftTop.X + popupWidth));
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		return 0.0;
	}

	private void ClipboardInspectorPopup_Opened(object? sender, EventArgs e) {
		if (ClipboardInspectorPopup.PlacementTarget is UIElement anchor) {
			double popupWidth = ClipboardInspectorPopup.Child is FrameworkElement child && child.ActualWidth > 0
				? child.ActualWidth
				: 420.0;
			ClipboardInspectorPopup.HorizontalOffset = ComputeClipboardPopupHorizontalOffset(anchor, popupWidth);
		}
	}

	private void ClipboardInspectorPopup_Closed(object? sender, EventArgs e) {
		ClipboardImagePreview.Source = null;
		FocusActiveItemsViewIfAppropriate(forceEvenIfTreeFocused: true);
	}

	private void ClipboardInspectorPopup_PreviewKeyDown(object sender, KeyEventArgs e) {
		Key actualKey = e.Key == Key.System ? e.SystemKey : e.Key;
		if (actualKey == Key.Escape) {
			ClipboardInspectorPopup.IsOpen = false;
			e.Handled = true;
		}
	}

	private void RefreshClipboardInspectorContent() {
		ClipboardInspectionResult snap = ExplorerClipboardService.Instance.InspectClipboard();
		currentClipboardSnapshot = snap;
		allClipboardRowItems = [];
		ClipboardImagePreview.Source = null;

		ClipboardEmptyPanel.Visibility = Visibility.Collapsed;
		ClipboardItemsListBox.Visibility = Visibility.Collapsed;
		ClipboardImagePanel.Visibility = Visibility.Collapsed;
		ClipboardTextPanel.Visibility = Visibility.Collapsed;
		ClipboardFilterContainer.Visibility = Visibility.Collapsed;
		ClipboardToggleModeButton.Visibility = Visibility.Collapsed;
		ClipboardSecondaryActionButton.Visibility = Visibility.Collapsed;

		Brush textSecondaryBrush = TryFindResource("Brush.Text.Secondary") as Brush ?? Brushes.Gray;
		Brush textTertiaryBrush = TryFindResource("Brush.Text.Tertiary") as Brush ?? Brushes.Gray;
		Brush accentTextBrush = TryFindResource("Brush.Accent.Text") as Brush ?? Brushes.DodgerBlue;
		Brush folderBrush = TryFindResource("Brush.Folder") as Brush ?? Brushes.Goldenrod;
		Brush warningBrush = TryFindResource("Brush.Warning") as Brush ?? Brushes.Orange;

		switch (snap.Kind) {
			case ClipboardPayloadKind.FileDrop: {
				long totalKnownBytes = 0;
				List<ClipboardInspectorRowItem> rows = new(snap.FilePaths.Count);
				for (int i = 0; i < snap.FilePaths.Count; i++) {
					string path = snap.FilePaths[i];
					string displayName = Path.GetFileName(path);
					if (string.IsNullOrEmpty(displayName)) {
						displayName = path;
					}
					string parentDir = Path.GetDirectoryName(path) ?? string.Empty;

					bool isDir = Directory.Exists(path);
					bool isFile = !isDir && File.Exists(path);
					bool exists = isDir || isFile;

					IconNameEnum icon;
					Brush iconBrush;
					string rightMeta;
					string subtitle;
					if (!exists) {
						icon = IconNameEnum.Warning_Regular;
						iconBrush = warningBrush;
						rightMeta = "不存在";
						subtitle = string.IsNullOrEmpty(parentDir) ? "路径已失效" : parentDir;
					} else if (isDir) {
						icon = IconNameEnum.Folder_Regular;
						iconBrush = folderBrush;
						rightMeta = string.Empty;
						subtitle = string.IsNullOrEmpty(parentDir) ? "文件夹" : parentDir;
					} else {
						string ext = Path.GetExtension(path);
						long sizeBytes = 0;
						try {
							FileInfo fi = new(path);
							if (fi.Exists) {
								sizeBytes = fi.Length;
								totalKnownBytes += sizeBytes;
							}
						} catch (Exception ex) {
							Debug.WriteLine(ex);
						}
						FileEntry probe = new(displayName, path, ext, FileEntryKind.File, FileAttributes.Normal, sizeBytes, default, default);
						FileIconVisual vis = FileIconService.Instance.ResolveVisual(in probe, autoQueueNativeIcon: false);
						icon = vis.FallbackIcon;
						iconBrush = vis.CustomFallbackBrush ?? textSecondaryBrush;
						rightMeta = FileFormatHelper.FormatSize(sizeBytes);
						subtitle = parentDir;
					}

					string tip = exists ? path : $"{path}\n此路径当前已不存在";
					rows.Add(new ClipboardInspectorRowItem(
						FullPath: path,
						DisplayName: displayName,
						RightMetaText: rightMeta,
						Subtitle: subtitle,
						FullToolTip: tip,
						Icon: icon,
						IconBrush: iconBrush,
						RowOpacity: (snap.IsMoveEffect || !exists) ? 0.72 : 1.0,
						LocateVisibility: exists ? Visibility.Visible : Visibility.Collapsed,
						RemoveVisibility: Visibility.Visible,
						IsExistingFileOrDir: exists
					));
				}

				allClipboardRowItems = rows;
				string modeLabel = snap.IsMoveEffect ? "剪切" : "复制";
				string sizeSuffix = totalKnownBytes > 0 ? $"（{FileFormatHelper.FormatSize(totalKnownBytes)}）" : string.Empty;
				ClipboardSummaryBadgeText.Text = $"{modeLabel} {rows.Count:N0} 项{sizeSuffix}";
				ClipboardSummaryBadgeText.Foreground = snap.IsMoveEffect ? warningBrush : textTertiaryBrush;

				ClipboardToggleModeButton.Visibility = Visibility.Visible;
				ClipboardToggleModeText.Text = snap.IsMoveEffect ? "改为复制" : "改为剪切";

				if (rows.Count > 6) {
					ClipboardFilterContainer.Visibility = Visibility.Visible;
				}
				ClipboardItemsListBox.Visibility = Visibility.Visible;
				ApplyClipboardListFilter();

				ClipboardClearButton.IsEnabled = true;
				ClipboardPrimaryActionIcon.Icon = IconNameEnum.ClipboardPaste_Regular;
				ClipboardPrimaryActionText.Text = "粘贴到此目录";
				ClipboardPrimaryActionButton.IsEnabled = viewModel.CanModifyCurrentDirectory;
				ClipboardPrimaryActionButton.Visibility = Visibility.Visible;
				break;
			}

			case ClipboardPayloadKind.ArchiveEntries when snap.ArchivePayload is not null: {
				ArchiveClipboardPayload arch = snap.ArchivePayload;
				string archName = Path.GetFileName(arch.ArchiveLocalPath);
				List<ClipboardInspectorRowItem> rows = new(arch.SelectedInnerPaths.Count);
				for (int i = 0; i < arch.SelectedInnerPaths.Count; i++) {
					string inner = arch.SelectedInnerPaths[i];
					string leaf = Path.GetFileName(inner.TrimEnd('/'));
					if (string.IsNullOrEmpty(leaf)) {
						leaf = inner;
					}
					rows.Add(new ClipboardInspectorRowItem(
						FullPath: ExplorerLocation.FormatArchiveVirtualPath(arch.ArchiveLocalPath, inner),
						DisplayName: leaf,
						RightMetaText: string.Empty,
						Subtitle: $"{archName} › {inner}",
						FullToolTip: $"{arch.ArchiveLocalPath}\n{inner}",
						Icon: IconNameEnum.FolderZip_Regular,
						IconBrush: textSecondaryBrush,
						RowOpacity: 1.0,
						LocateVisibility: Visibility.Collapsed,
						RemoveVisibility: Visibility.Collapsed,
						IsExistingFileOrDir: false
					));
				}

				allClipboardRowItems = rows;
				ClipboardSummaryBadgeText.Text = $"压缩包内 {rows.Count:N0} 项";
				ClipboardSummaryBadgeText.Foreground = textTertiaryBrush;
				if (rows.Count > 6) {
					ClipboardFilterContainer.Visibility = Visibility.Visible;
				}
				ClipboardItemsListBox.Visibility = Visibility.Visible;
				ApplyClipboardListFilter();

				ClipboardClearButton.IsEnabled = true;
				ClipboardPrimaryActionIcon.Icon = IconNameEnum.ClipboardPaste_Regular;
				ClipboardPrimaryActionText.Text = "解压到此目录";
				ClipboardPrimaryActionButton.IsEnabled = viewModel.CanModifyCurrentDirectory;
				ClipboardPrimaryActionButton.Visibility = Visibility.Visible;
				break;
			}

			case ClipboardPayloadKind.ImageBitmap: {
				if (ExplorerClipboardService.Instance.TryExtractClipboardImagePreview(out ClipboardImagePreviewInfo imgInfo)
					&& imgInfo.PreviewBitmap is not null) {
					ClipboardImagePreview.Source = imgInfo.PreviewBitmap;
					ClipboardImageMetaText.Text = $"{imgInfo.PixelWidth:N0} × {imgInfo.PixelHeight:N0}，{imgInfo.BitsPerPixel}-bit";
					ClipboardSummaryBadgeText.Text = $"图像 {imgInfo.PixelWidth:N0}×{imgInfo.PixelHeight:N0}";
				} else {
					ClipboardImageMetaText.Text = "剪贴板位图图像";
					ClipboardSummaryBadgeText.Text = "图像";
				}
				ClipboardSummaryBadgeText.Foreground = accentTextBrush;
				ClipboardImagePanel.Visibility = Visibility.Visible;

				ClipboardClearButton.IsEnabled = true;
				ClipboardPrimaryActionIcon.Icon = IconNameEnum.ClipboardPaste_Regular;
				ClipboardPrimaryActionText.Text = "粘贴为 PNG";
				ClipboardPrimaryActionButton.IsEnabled = viewModel.CanModifyCurrentDirectory;
				ClipboardPrimaryActionButton.Visibility = Visibility.Visible;
				break;
			}

			case ClipboardPayloadKind.NavigableTextPath when !string.IsNullOrEmpty(snap.NavigableTextPath): {
				ClipboardSummaryBadgeText.Text = "路径文本";
				ClipboardSummaryBadgeText.Foreground = accentTextBrush;
				ClipboardTextPreview.Text = snap.NavigableTextPath;
				ClipboardTextPanel.Visibility = Visibility.Visible;

				ClipboardClearButton.IsEnabled = true;
				ClipboardSecondaryActionText.Text = "粘贴为 .txt";
				ClipboardSecondaryActionButton.IsEnabled = viewModel.CanModifyCurrentDirectory;
				ClipboardSecondaryActionButton.Visibility = Visibility.Visible;

				ClipboardPrimaryActionIcon.Icon = IconNameEnum.ArrowRight_Regular;
				ClipboardPrimaryActionText.Text = "跳转到此路径";
				ClipboardPrimaryActionButton.IsEnabled = true;
				ClipboardPrimaryActionButton.Visibility = Visibility.Visible;
				break;
			}

			case ClipboardPayloadKind.PlainTextContent when !string.IsNullOrEmpty(snap.RawTextContent): {
				string raw = snap.RawTextContent;
				const int maxPreviewChars = 1200;
				ClipboardSummaryBadgeText.Text = $"文本（{raw.Length:N0} 字符）";
				ClipboardSummaryBadgeText.Foreground = textTertiaryBrush;
				ClipboardTextPreview.Text = raw.Length > maxPreviewChars
					? raw[..maxPreviewChars] + "\n..."
					: raw;
				ClipboardTextPanel.Visibility = Visibility.Visible;

				ClipboardClearButton.IsEnabled = true;
				ClipboardPrimaryActionIcon.Icon = IconNameEnum.ClipboardPaste_Regular;
				ClipboardPrimaryActionText.Text = "粘贴为 .txt";
				ClipboardPrimaryActionButton.IsEnabled = viewModel.CanModifyCurrentDirectory;
				ClipboardPrimaryActionButton.Visibility = Visibility.Visible;
				break;
			}

			default: {
				ClipboardSummaryBadgeText.Text = string.Empty;
				ClipboardEmptyPanel.Visibility = Visibility.Visible;
				ClipboardClearButton.IsEnabled = false;
				ClipboardPrimaryActionButton.Visibility = Visibility.Collapsed;
				break;
			}
		}
	}

	private void ApplyClipboardListFilter() {
		string query = (ClipboardFilterBox.Text ?? string.Empty).Trim();
		ClipboardFilterPlaceholder.Visibility = query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
		if (query.Length == 0) {
			ClipboardItemsListBox.ItemsSource = allClipboardRowItems;
			return;
		}

		List<ClipboardInspectorRowItem> filtered = new(allClipboardRowItems.Count);
		for (int i = 0; i < allClipboardRowItems.Count; i++) {
			ClipboardInspectorRowItem row = allClipboardRowItems[i];
			if (row.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
				|| row.Subtitle.Contains(query, StringComparison.OrdinalIgnoreCase)
				|| row.FullPath.Contains(query, StringComparison.OrdinalIgnoreCase)) {
				filtered.Add(row);
			}
		}
		ClipboardItemsListBox.ItemsSource = filtered;
	}

	private void ClipboardFilterBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyClipboardListFilter();

	private void ClipboardRefreshButton_Click(object sender, RoutedEventArgs e) => RefreshClipboardInspectorContent();

	private void ClipboardCloseButton_Click(object sender, RoutedEventArgs e) => ClipboardInspectorPopup.IsOpen = false;

	private void ClipboardToggleModeButton_Click(object sender, RoutedEventArgs e) {
		if (currentClipboardSnapshot.Kind != ClipboardPayloadKind.FileDrop) {
			return;
		}
		bool targetIsCut = !currentClipboardSnapshot.IsMoveEffect;
		if (ExplorerClipboardService.Instance.SetCurrentFileClipboardMode(targetIsCut)) {
			RefreshClipboardInspectorContent();
		}
	}

	private void ClipboardLocateItemButton_Click(object sender, RoutedEventArgs e) {
		if (sender is not Button { Tag: ClipboardInspectorRowItem row } || !row.IsExistingFileOrDir) {
			return;
		}

		ClipboardInspectorPopup.IsOpen = false;
		string? parentDir = Path.GetDirectoryName(row.FullPath);
		if (!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir)) {
			_ = viewModel.NavigateActiveTabAsync(
				ExplorerLocation.FromLocalPath(parentDir),
				recordHistory: true,
				selectChildFullPath: row.FullPath,
				syncTree: true
			);
		} else if (Directory.Exists(row.FullPath)) {
			_ = viewModel.NavigateActiveTabAsync(
				ExplorerLocation.FromLocalPath(row.FullPath),
				recordHistory: true,
				selectChildFullPath: null,
				syncTree: true
			);
		}
		e.Handled = true;
	}

	private void ClipboardRemoveItemButton_Click(object sender, RoutedEventArgs e) {
		if (sender is not Button { Tag: ClipboardInspectorRowItem row }) {
			return;
		}
		if (ExplorerClipboardService.Instance.RemovePathsFromFileClipboard([row.FullPath])) {
			RefreshClipboardInspectorContent();
		}
		e.Handled = true;
	}

	private void ClipboardClearButton_Click(object sender, RoutedEventArgs e) {
		_ = ExplorerClipboardService.Instance.ClearClipboard();
		RefreshClipboardInspectorContent();
	}

	private void ClipboardPrimaryActionButton_Click(object sender, RoutedEventArgs e) {
		ClipboardInspectorPopup.IsOpen = false;
		_ = viewModel.PasteOrSmartJumpFromClipboardAsync();
	}

	private void ClipboardSecondaryActionButton_Click(object sender, RoutedEventArgs e) {
		if (currentClipboardSnapshot.Kind == ClipboardPayloadKind.NavigableTextPath
			&& !string.IsNullOrEmpty(currentClipboardSnapshot.NavigableTextPath)
			&& viewModel.CanModifyCurrentDirectory
			&& !string.IsNullOrEmpty(viewModel.CurrentLocalDirectoryPath)) {
			ClipboardInspectorPopup.IsOpen = false;
			_ = SaveRawTextToCurrentDirectoryAsync(currentClipboardSnapshot.NavigableTextPath);
		}
	}

	private async System.Threading.Tasks.Task SaveRawTextToCurrentDirectoryAsync(string textContent) {
		string? targetDir = viewModel.CurrentLocalDirectoryPath;
		if (string.IsNullOrEmpty(targetDir) || !Directory.Exists(targetDir)) {
			return;
		}

		try {
			string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
			string candidate = Path.Combine(targetDir, $"Clipboard_{stamp}.txt");
			int suffix = 1;
			while (File.Exists(candidate)) {
				candidate = Path.Combine(targetDir, $"Clipboard_{stamp}_{suffix}.txt");
				suffix++;
			}
			await File.WriteAllTextAsync(candidate, textContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
			await viewModel.RefreshActiveTabAsync();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	#endregion

	private void StatusSelectionSummary_Click(object sender, RoutedEventArgs e) => viewModel.HandleStatusBarSelectionClick();

	private void StatusSelectionSummary_MouseRightButtonUp(object sender, MouseButtonEventArgs e) {
		if (!viewModel.HasSelectionSummary) {
			return;
		}

		AppSettingsModel settings = AppSettingsService.Instance.Model;
		ContextMenu menu = new() {
			PlacementTarget = StatusSelectionSummaryButton,
			Placement = PlacementMode.Top,
		};

		_ = menu.Items.Add(CreateMenuItem(
			"复制选中统计",
			null,
			IconNameEnum.Copy_Regular,
			viewModel.HandleStatusBarSelectionClick
		));
		_ = menu.Items.Add(new Separator());

		void AddUnitChoice(ItemCollection targetItems, string label, FileSizeUnitMode mode) {
			bool active = settings.StatusBarSizeUnitMode == mode;
			MenuItem unitItem = new() {
				Header = new TextBlock { Text = label, FontSize = 12.0 },
				Icon = active ? new IconView { Icon = IconNameEnum.CircleSmall_Filled, FontSize = 16.0 } : null,
			};
			unitItem.Click += (_, _) => {
				if (settings.StatusBarSizeUnitMode != mode) {
					settings.StatusBarSizeUnitMode = mode;
					AppSettingsService.Instance.SaveAndNotify();
				}
			};
			_ = targetItems.Add(unitItem);
		}

		AddUnitChoice(menu.Items, "动态自适应", FileSizeUnitMode.Dynamic);
		AddUnitChoice(menu.Items, "动态取整", FileSizeUnitMode.DynamicRounded);
		AddUnitChoice(menu.Items, "KB 向上取整", FileSizeUnitMode.KbCeiling);
		AddUnitChoice(menu.Items, "字节", FileSizeUnitMode.BytesFormatted);
		AddUnitChoice(menu.Items, "原始字节数", FileSizeUnitMode.RawBytes);

		bool isFixedSubActive = settings.StatusBarSizeUnitMode is FileSizeUnitMode.FixedKb
			or FileSizeUnitMode.FixedMb
			or FileSizeUnitMode.FixedGb
			or FileSizeUnitMode.FixedTb;
		MenuItem fixedUnitSubmenu = new() {
			Header = new TextBlock { Text = "固定单位", FontSize = 12.0 },
			Icon = isFixedSubActive ? new IconView { Icon = IconNameEnum.CircleSmall_Filled, FontSize = 16.0 } : null,
		};
		AddUnitChoice(fixedUnitSubmenu.Items, "KB", FileSizeUnitMode.FixedKb);
		AddUnitChoice(fixedUnitSubmenu.Items, "MB", FileSizeUnitMode.FixedMb);
		AddUnitChoice(fixedUnitSubmenu.Items, "GB", FileSizeUnitMode.FixedGb);
		AddUnitChoice(fixedUnitSubmenu.Items, "TB", FileSizeUnitMode.FixedTb);
		_ = menu.Items.Add(fixedUnitSubmenu);

		menu.IsOpen = true;
		e.Handled = true;
	}

	private void StatusGitBranch_Click(object sender, RoutedEventArgs e) => viewModel.OpenGitWorkbench();

	private void StatusGitBranch_MouseRightButtonUp(object sender, MouseButtonEventArgs e) {
		if (!viewModel.HasGitRepository) {
			return;
		}
		ContextMenu menu = new() {
			PlacementTarget = StatusGitBranchButton,
			Placement = PlacementMode.Top,
		};
		_ = menu.Items.Add(CreateMenuItem(
			"打开 Git 工作台",
			KeyboardShortcutService.Instance.GetPrimaryDisplayText(ShortcutActionIds.ToolsOpenGitWorkbench),
			IconNameEnum.Branch_Regular,
			() => viewModel.OpenGitWorkbench()
		));
		_ = menu.Items.Add(CreateMenuItem(
			"在副面板查看 Git 变更",
			null,
			IconNameEnum.PanelRight_Regular,
			viewModel.ShowGitInspectorSubPane
		));
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateMenuItem(
			$"复制分支名：{viewModel.CurrentGitSnapshot.BranchName}",
			null,
			IconNameEnum.Copy_Regular,
			viewModel.CopyCurrentGitBranchName
		));
		if (!string.IsNullOrEmpty(viewModel.CurrentGitSnapshot.RepositoryRoot)) {
			string repoRoot = viewModel.CurrentGitSnapshot.RepositoryRoot;
			_ = menu.Items.Add(CreateMenuItem(
				"打开终端",
				null,
				IconNameEnum.WindowConsole_Regular,
				() => viewModel.OpenTerminalAt(repoRoot, AppSettingsService.Instance.Model.DefaultTerminal)
			));
		}
		menu.IsOpen = true;
		e.Handled = true;
	}

	private void StatusTabsCount_Click(object sender, RoutedEventArgs e) => OpenTabQuickSwitcherPopup(StatusTabsCountButton);

	private void StatusViewSize_Click(object sender, RoutedEventArgs e) {
		ContextMenu menu = new() {
			PlacementTarget = StatusViewSizeButton,
			Placement = PlacementMode.Top,
		};
		_ = menu.Items.Add(CreateMenuItem(
			"放大",
			null,
			IconNameEnum.ZoomIn_Regular,
			() => viewModel.AdjustActiveViewZoom(1)
		));
		_ = menu.Items.Add(CreateMenuItem(
			"缩小",
			null,
			IconNameEnum.ZoomOut_Regular,
			() => viewModel.AdjustActiveViewZoom(-1)
		));
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateMenuItem(
			"恢复默认",
			null,
			IconNameEnum.ArrowReset_Regular,
			viewModel.ResetCurrentViewSizeToDefault
		));
		menu.IsOpen = true;
	}

	private void StatusTopmostPin_Click(object sender, RoutedEventArgs e) => viewModel.ToggleWindowTopmost();

	private void MoreToolbarButton_Click(object sender, RoutedEventArgs e) {
		ContextMenu menu = new() {
			PlacementTarget = SettingsSplitContainer,
			Placement = PlacementMode.Bottom,
		};

		MenuItem workspacesSub = new() {
			Header = new TextBlock { Text = "工作区", FontSize = 12.0 },
			Icon = new IconView { Icon = IconNameEnum.BookmarkMultiple_Regular, FontSize = 16.0 },
		};
		PopulateWorkspacesMenuItems(workspacesSub.Items);
		_ = menu.Items.Add(workspacesSub);

		MenuItem hiddenItem = CreateMenuItem(
			"显示隐藏项目",
			null,
			viewModel.ShowHiddenItems ? IconNameEnum.Checkmark_Regular : viewModel.HiddenToggleIcon,
			() => viewModel.ToggleHiddenItemsCommand.Execute(null)
		);
		_ = menu.Items.Add(hiddenItem);

		MenuItem customHideItem = CreateMenuItem(
			"自定义隐藏规则",
			KeyboardShortcutService.Instance.GetPrimaryDisplayText(ShortcutActionIds.ToolsToggleCustomHide),
			viewModel.IsCustomHideRulesEnabled ? IconNameEnum.Checkmark_Regular : IconNameEnum.EyeOff_Regular,
			() => viewModel.ToggleCustomHideRulesCommand.Execute(null)
		);
		_ = menu.Items.Add(customHideItem);

		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateMenuItem(
			"查看剪贴板",
			null,
			IconNameEnum.ClipboardPaste_Regular,
			() => OpenClipboardInspectorPopup(SettingsSplitContainer)
		));
		_ = menu.Items.Add(CreateMenuItem(
			"空间分析...",
			"Ctrl+Shift+D",
			IconNameEnum.DataPie_Regular,
			() => viewModel.OpenStorageAnalysisCommand.Execute(null)
		));
		_ = menu.Items.Add(CreateMenuItem(
			"打开配置目录",
			null,
			IconNameEnum.FolderOpen_Regular,
			() => viewModel.OpenConfigDirectory(openInNewTab: true)
		));
		_ = menu.Items.Add(CreateMenuItem(
			"新建窗口",
			"Ctrl+N",
			IconNameEnum.WindowNew_Regular,
			() => viewModel.NewWindowCommand.Execute(null)
		));
		_ = menu.Items.Add(CreateMenuItem(
			"窗口置顶",
			KeyboardShortcutService.Instance.GetPrimaryDisplayText(ShortcutActionIds.WindowToggleTopmost),
			viewModel.IsWindowTopmost ? IconNameEnum.Checkmark_Regular : IconNameEnum.Pin_Regular,
			viewModel.ToggleWindowTopmost
		));

		_ = menu.Items.Add(new Separator());
		MenuItem themeSub = new() {
			Header = new TextBlock { Text = "外观主题", FontSize = 12.0 },
			Icon = new IconView { Icon = IconNameEnum.DarkTheme_Regular, FontSize = 16.0 },
		};
		AppTheme activeTheme = ThemeManager.Instance.Theme;
		_ = themeSub.Items.Add(CreateMenuItem(
			"深色主题",
			null,
			activeTheme == AppTheme.Dark ? IconNameEnum.Checkmark_Regular : IconNameEnum.WeatherMoon_Regular,
			() => viewModel.SetAppTheme(AppTheme.Dark)
		));
		_ = themeSub.Items.Add(CreateMenuItem(
			"浅色主题",
			null,
			activeTheme == AppTheme.Light ? IconNameEnum.Checkmark_Regular : IconNameEnum.WeatherSunny_Regular,
			() => viewModel.SetAppTheme(AppTheme.Light)
		));
		_ = themeSub.Items.Add(CreateMenuItem(
			"跟随系统",
			null,
			activeTheme == AppTheme.System ? IconNameEnum.Checkmark_Regular : IconNameEnum.DarkTheme_Regular,
			() => viewModel.SetAppTheme(AppTheme.System)
		));
		_ = menu.Items.Add(themeSub);

		_ = menu.Items.Add(CreateMenuItem(
			"关于",
			null,
			IconNameEnum.Info_Regular,
			() => viewModel.ShowAboutCommand.Execute(null)
		));

		menu.IsOpen = true;
	}

	private void PopulateWorkspacesMenuItems(ItemCollection items) {
		_ = items.Add(CreateMenuItem(
			"保存工作区...",
			"Ctrl+Shift+S",
			IconNameEnum.BookmarkAdd_Regular,
			viewModel.PromptSaveCurrentWorkspace
		));

		List<TabWorkspaceSnapshotModel> savedList = AppSettingsService.Instance.Model.SavedTabWorkspaces;
		if (savedList.Count > 0) {
			_ = items.Add(new Separator());
			foreach (TabWorkspaceSnapshotModel ws in savedList) {
				TabWorkspaceSnapshotModel captured = ws;
				MenuItem wsItem = CreateMenuItem(
					captured.Name,
					$"{captured.Tabs.Count} 标签",
					IconNameEnum.Bookmark_Regular,
					() => _ = viewModel.RestoreTabWorkspaceAsync(captured)
				);
				_ = items.Add(wsItem);
			}

			_ = items.Add(new Separator());
			MenuItem manageMenu = new() {
				Header = new TextBlock { Text = "管理工作区", FontSize = 12.0 },
			};
			foreach (TabWorkspaceSnapshotModel ws in savedList) {
				TabWorkspaceSnapshotModel captured = ws;
				_ = manageMenu.Items.Add(CreateMenuItem(
					$"覆盖“{captured.Name}”",
					null,
					IconNameEnum.ArrowClockwise_Regular,
					() => viewModel.SaveOrUpdateWorkspaceSnapshot(captured.Name)
				));
				_ = manageMenu.Items.Add(CreateMenuItem(
					$"删除“{captured.Name}”",
					null,
					IconNameEnum.Delete_Regular,
					() => viewModel.DeleteWorkspaceSnapshot(captured)
				));
			}
			_ = items.Add(manageMenu);
		}
	}

	private void ViewOptionsDropdownButton_Click(object sender, RoutedEventArgs e) {
		ContextMenu menu = ExplorerContextMenuBuilder.BuildTopToolbarViewMenu(ViewOptionsDropdownButton, viewModel);
		menu.IsOpen = true;
	}

	private void TerminalDropdownButton_Click(object sender, RoutedEventArgs e) {
		ContextMenu menu = ExplorerContextMenuBuilder.BuildTopToolbarTerminalMenu(TerminalSplitContainer, viewModel);
		if (menu.Items.Count > 0) {
			menu.IsOpen = true;
		}
	}

	private void CopyPathDropdownButton_Click(object sender, RoutedEventArgs e) {
		ContextMenu menu = ExplorerContextMenuBuilder.BuildTopToolbarCopyPathMenu(CopyPathSplitContainer, viewModel);
		if (menu.Items.Count > 0) {
			menu.IsOpen = true;
		}
	}

	private void SelectionPopupToolbarButton_Click(object sender, RoutedEventArgs e) {
		ContextMenu menu = ExplorerContextMenuBuilder.BuildTopToolbarSelectionMenu(SelectionPopupToolbarButton, viewModel);
		if (menu.Items.Count > 0) {
			menu.IsOpen = true;
		}
	}

	private void AnalysisPopupToolbarButton_Click(object sender, RoutedEventArgs e) {
		ContextMenu menu = ExplorerContextMenuBuilder.BuildTopToolbarAnalysisMenu(AnalysisPopupToolbarButton, viewModel);
		if (menu.Items.Count > 0) {
			menu.IsOpen = true;
		}
	}

	private void SortByPopupToolbarButton_Click(object sender, RoutedEventArgs e) {
		ContextMenu menu = ExplorerContextMenuBuilder.BuildTopToolbarSortMenu(SortByPopupToolbarButton, viewModel);
		if (menu.Items.Count > 0) {
			menu.IsOpen = true;
		}
	}

	private void GroupByPopupToolbarButton_Click(object sender, RoutedEventArgs e) {
		ContextMenu menu = ExplorerContextMenuBuilder.BuildTopToolbarGroupMenu(GroupByPopupToolbarButton, viewModel);
		if (menu.Items.Count > 0) {
			menu.IsOpen = true;
		}
	}

	private void BannerBranchOptionsButton_Click(object sender, RoutedEventArgs e) {
		KeyboardShortcutService ks = KeyboardShortcutService.Instance;
		string? GestureOrNull(string id) {
			string text = ks.GetPrimaryDisplayText(id);
			return string.IsNullOrEmpty(text) ? null : text;
		}

		ContextMenu menu = new() {
			PlacementTarget = BannerBranchOptionsButton,
			Placement = PlacementMode.Relative,
		};
		menu.Opened += (_, _) => {
			menu.HorizontalOffset = Math.Min(0.0, BannerBranchOptionsButton.ActualWidth - menu.ActualWidth);
			menu.VerticalOffset = BannerBranchOptionsButton.ActualHeight + 2.0;
		};

		bool includeFolders = viewModel.BranchIncludeFolders;
		_ = menu.Items.Add(CreateMenuItem(
			"包含文件夹",
			includeFolders ? null : GestureOrNull(ShortcutActionIds.ViewBranchToggleFolders),
			includeFolders ? IconNameEnum.Checkmark_Regular : IconNameEnum.Folder_Regular,
			() => viewModel.SetBranchIncludeFolders(true)
		));
		_ = menu.Items.Add(CreateMenuItem(
			"仅显示文件",
			includeFolders ? GestureOrNull(ShortcutActionIds.ViewBranchToggleFolders) : null,
			!includeFolders ? IconNameEnum.Checkmark_Regular : IconNameEnum.Document_Regular,
			() => viewModel.SetBranchIncludeFolders(false)
		));

		if (viewModel.CurrentLocation.Kind == LocationKind.LocalPath) {
			_ = menu.Items.Add(new Separator());
			bool includeArchives = viewModel.BranchIncludeArchives;
			_ = menu.Items.Add(CreateMenuItem(
				"包含压缩包内容",
				GestureOrNull(ShortcutActionIds.ViewBranchToggleArchives),
				includeArchives ? IconNameEnum.Checkmark_Regular : IconNameEnum.FolderZip_Regular,
				() => viewModel.SetBranchIncludeArchives(!includeArchives)
			));
		}

		_ = menu.Items.Add(new Separator());
		(int Depth, string Label)[] depthChoices = [
			(0, "全部层级"),
			(1, "1 层"),
			(2, "2 层"),
			(3, "3 层"),
			(5, "5 层"),
		];
		int curDepth = viewModel.BranchMaxDepth;
		foreach ((int depth, string label) in depthChoices) {
			int capturedDepth = depth;
			_ = menu.Items.Add(CreateMenuItem(
				label,
				null,
				curDepth == capturedDepth ? IconNameEnum.Checkmark_Regular : null,
				() => viewModel.SetBranchMaxDepth(capturedDepth)
			));
		}

		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateMenuItem(
			"刷新",
			GestureOrNull(ShortcutActionIds.NavRefresh),
			IconNameEnum.ArrowClockwise_Regular,
			() => viewModel.RefreshCommand.Execute(null)
		));

		menu.IsOpen = true;
	}

	private void BannerExtractMoreSplitButton_Click(object sender, RoutedEventArgs e) {
		ContextMenu menu = new() {
			PlacementTarget = BannerExtractSplitHost,
			Placement = PlacementMode.Relative,
		};
		menu.Opened += (_, _) => {
			menu.HorizontalOffset = Math.Min(0.0, BannerExtractSplitHost.ActualWidth - menu.ActualWidth);
			menu.VerticalOffset = BannerExtractSplitHost.ActualHeight + 2.0;
		};

		MenuItem siblingItem = CreateMenuItem(
			"解压到同级...",
			null,
			IconNameEnum.FolderArrowRight_Regular,
			() => viewModel.ExtractCurrentArchiveToSiblingCommand.Execute(null)
		);
		siblingItem.IsEnabled = viewModel.CanExtractCurrentArchive;
		_ = menu.Items.Add(siblingItem);

		MenuItem extractAllToItem = CreateMenuItem(
			"解压到...",
			null,
			IconNameEnum.ArchiveArrowBack_Regular,
			() => _ = viewModel.ExtractAllArchiveEntriesToChosenFolderAsync()
		);
		extractAllToItem.IsEnabled = viewModel.CanExtractCurrentArchive;
		_ = menu.Items.Add(extractAllToItem);

		int selectedCount = viewModel.ActiveSelectedCount;
		if (selectedCount > 0) {
			MenuItem extractSelItem = CreateMenuItem(
				$"解压所选 {selectedCount:N0} 项...",
				null,
				IconNameEnum.FolderOpen_Regular,
				() => _ = viewModel.ExtractSelectedArchiveEntriesAsync(explicitDestinationDirectory: null)
			);
			extractSelItem.IsEnabled = viewModel.CanExtractCurrentArchive;
			_ = menu.Items.Add(extractSelItem);
		}

		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateMenuItem(
			"在资源管理器中打开",
			null,
			IconNameEnum.FileExplorer,
			viewModel.RevealCurrentArchiveInSystemExplorer
		));
		_ = menu.Items.Add(CreateMenuItem(
			"退出",
			null,
			IconNameEnum.ArrowExit_Regular,
			viewModel.ExitCurrentArchiveToHostDirectory
		));

		menu.IsOpen = true;
	}

	private void UndoDropdownButton_Click(object sender, RoutedEventArgs e) {
		IReadOnlyList<string> history = FileOperationService.Instance.GetUndoHistoryDescriptions(maxCount: 25);
		if (history.Count == 0) {
			return;
		}

		ContextMenu menu = new() {
			PlacementTarget = UndoSplitContainer,
			Placement = PlacementMode.Bottom,
		};

		string undoKey = KeyboardShortcutService.Instance.GetPrimaryDisplayText(ShortcutActionIds.FileUndo);
		for (int i = 0; i < history.Count; i++) {
			int stepCount = i + 1;
			string badge = stepCount == 1
				? (!string.IsNullOrEmpty(undoKey) ? undoKey : "1 步")
				: $"{stepCount} 步";
			_ = menu.Items.Add(CreateMenuItem(
				history[i],
				badge,
				IconNameEnum.ArrowUndo_Regular,
				() => _ = viewModel.UndoFileOperationStepsAsync(stepCount)
			));
		}

		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateMenuItem(
			"清空记录...",
			null,
			IconNameEnum.Delete_Regular,
			viewModel.PromptClearUndoRedoHistory
		));

		menu.IsOpen = true;
	}

	private void RedoDropdownButton_Click(object sender, RoutedEventArgs e) {
		IReadOnlyList<string> history = FileOperationService.Instance.GetRedoHistoryDescriptions(maxCount: 25);
		if (history.Count == 0) {
			return;
		}

		ContextMenu menu = new() {
			PlacementTarget = RedoSplitContainer,
			Placement = PlacementMode.Bottom,
		};

		string redoKey = KeyboardShortcutService.Instance.GetPrimaryDisplayText(ShortcutActionIds.FileRedo);
		for (int i = 0; i < history.Count; i++) {
			int stepCount = i + 1;
			string badge = stepCount == 1
				? (!string.IsNullOrEmpty(redoKey) ? redoKey : "1 步")
				: $"{stepCount} 步";
			_ = menu.Items.Add(CreateMenuItem(
				history[i],
				badge,
				IconNameEnum.ArrowRedo_Regular,
				() => _ = viewModel.RedoFileOperationStepsAsync(stepCount)
			));
		}

		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateMenuItem(
			"清空记录...",
			null,
			IconNameEnum.Delete_Regular,
			viewModel.PromptClearUndoRedoHistory
		));

		menu.IsOpen = true;
	}

	private void DevAndEditToolsButton_Click(object sender, RoutedEventArgs e) {
		ContextMenu menu = new() {
			PlacementTarget = DevAndEditToolsButton,
			Placement = PlacementMode.Bottom,
		};

		PopulateDevAndEditToolsMenuItems(menu.Items);
		menu.IsOpen = true;
	}

	private void PopulateDevAndEditToolsMenuItems(ItemCollection targetItems) {
		MenuItem batchRenameItem = CreateMenuItem(
			"批量重命名...",
			"Ctrl+M",
			IconNameEnum.Rename_Regular,
			() => _ = viewModel.ShowBatchRenameForSelectionAsync()
		);
		batchRenameItem.IsEnabled = viewModel.CanModifyCurrentDirectory && viewModel.ActiveSelectedCount > 0;
		_ = targetItems.Add(batchRenameItem);

		MenuItem compareItem = CreateMenuItem(
			"对比选中项...",
			KeyboardShortcutService.Instance.GetPrimaryDisplayText(ShortcutActionIds.ToolsCompareSelected),
			IconNameEnum.BranchCompare_Regular,
			() => viewModel.CompareSelectedTwoItems()
		);
		compareItem.IsEnabled = viewModel.CanCompareSelectedTwoItems(out _, out _);
		_ = targetItems.Add(compareItem);

		MenuItem selectSub = new() {
			Header = new TextBlock { Text = "选择", FontSize = 12.0 },
			Icon = new IconView { Icon = IconNameEnum.SelectAllOn_Regular, FontSize = 16.0 },
			IsEnabled = viewModel.CurrentEntries.Length > 0,
		};
		_ = selectSub.Items.Add(CreateMenuItem(
			"全选",
			"Ctrl+A",
			IconNameEnum.SelectAllOn_Regular,
			viewModel.ActiveSelectionModel.SelectAll
		));
		_ = selectSub.Items.Add(CreateMenuItem(
			"反选",
			null,
			IconNameEnum.SelectAllOff_Regular,
			viewModel.InvertSelectionInActiveTab
		));
		_ = selectSub.Items.Add(new Separator());
		MenuItem sameExtItem = CreateMenuItem(
			"选中相同扩展名",
			null,
			IconNameEnum.DocumentMultiple_Regular,
			() => _ = viewModel.SelectSameExtensionInActiveTab()
		);
		sameExtItem.IsEnabled = viewModel.ActiveSelectionModel.FocusedIndex >= 0;
		_ = selectSub.Items.Add(sameExtItem);
		_ = selectSub.Items.Add(CreateMenuItem(
			"按规则选中...",
			KeyboardShortcutService.Instance.GetPrimaryDisplayText(ShortcutActionIds.FileSelectByPattern),
			IconNameEnum.Filter_Regular,
			viewModel.PromptSelectByPatternInActiveTab
		));
		_ = targetItems.Add(selectSub);

		_ = targetItems.Add(new Separator());

		MenuItem slnItem = CreateMenuItem(
			"用 Visual Studio 打开",
			null,
			IconNameEnum.CodeBlock_Regular,
			() => viewModel.OpenNearestSolutionCommand.Execute(null)
		);
		slnItem.IsEnabled = viewModel.OpenNearestSolutionCommand.CanExecute(null);
		slnItem.ToolTip = viewModel.OpenSolutionTooltip;
		_ = targetItems.Add(slnItem);

		MenuItem gitWorkbenchItem = CreateMenuItem(
			"打开 Git 工作台",
			KeyboardShortcutService.Instance.GetPrimaryDisplayText(ShortcutActionIds.ToolsOpenGitWorkbench),
			IconNameEnum.Branch_Regular,
			() => viewModel.OpenGitWorkbench()
		);
		gitWorkbenchItem.IsEnabled = viewModel.HasGitRepository || !string.IsNullOrEmpty(viewModel.CurrentLocalDirectoryPath);
		_ = targetItems.Add(gitWorkbenchItem);

		SimpleFileExplorer.PluginSdk.PluginCommandContext toolsPluginCtx = viewModel.BuildPluginCommandContextForSelection();
		IReadOnlyList<PluginMenuCommandDescriptor> pluginToolsCmds = PluginManagerService.Instance.GetCommandsForPlacement(
			SimpleFileExplorer.PluginSdk.PluginCommandPlacement.ToolsMenu,
			toolsPluginCtx
		);
		IReadOnlyList<PluginTabViewDescriptor> pluginToolTabs = PluginManagerService.Instance.GetTabViews();
		if (pluginToolsCmds.Count > 0 || pluginToolTabs.Count > 0) {
			_ = targetItems.Add(new Separator());
			foreach (PluginTabViewDescriptor tabDesc in pluginToolTabs) {
				if (!tabDesc.ShowInToolsMenu) {
					continue;
				}
				PluginTabViewDescriptor capturedTab = tabDesc;
				_ = targetItems.Add(CreateMenuItem(
					capturedTab.Title,
					null,
					IconNameEnum.AppsAddIn_Regular,
					() => _ = viewModel.OpenNewTab(ExplorerLocation.CreatePluginTab(capturedTab.TabTypeId), activate: true)
				));
			}
			foreach (PluginMenuCommandDescriptor pCmd in pluginToolsCmds) {
				PluginMenuCommandDescriptor capturedCmd = pCmd;
				_ = targetItems.Add(CreateMenuItem(
					capturedCmd.Title,
					null,
					IconNameEnum.AppsAddIn_Regular,
					() => _ = capturedCmd.ExecuteAsync(toolsPluginCtx)
				));
			}
		}
		_ = targetItems.Add(CreateMenuItem(
			"管理插件...",
			null,
			IconNameEnum.AppsAddIn_Regular,
			() => viewModel.ShowSettingsAtCategory(Views.Dialogs.SettingsCategoryKeys.Plugins)
		));

		MenuItem vsCodeItem = CreateMenuItem(
			"用 VS Code 打开",
			null,
			IconNameEnum.Code_Regular,
			() => viewModel.OpenInVsCodeCommand.Execute(null)
		);
		vsCodeItem.IsEnabled = viewModel.OpenInVsCodeCommand.CanExecute(null);
		_ = targetItems.Add(vsCodeItem);

		_ = targetItems.Add(new Separator());

		List<CustomQuickToolModel> tools = AppSettingsService.Instance.Model.CustomQuickTools;
		if (tools.Count > 0) {
			foreach (CustomQuickToolModel tool in tools) {
				CustomQuickToolModel captured = tool;
				MenuItem runItem = CreateMenuItem(
					captured.Name,
					null,
					IconNameEnum.Apps_Regular,
					() => viewModel.LaunchCustomQuickTool(captured)
				);
				runItem.ToolTip = $"{captured.ExecutablePath} {captured.ArgumentsTemplate}";
				_ = targetItems.Add(runItem);
			}
			_ = targetItems.Add(new Separator());
		}

		_ = targetItems.Add(CreateMenuItem(
			"添加外部工具...",
			null,
			IconNameEnum.Add_Regular,
			() => viewModel.PromptAddOrEditCustomQuickTool(existing: null)
		));

		if (tools.Count > 0) {
			MenuItem manageSub = new() {
				Header = new TextBlock { Text = "管理工具", FontSize = 12.0 },
			};
			foreach (CustomQuickToolModel tool in tools) {
				CustomQuickToolModel captured = tool;
				_ = manageSub.Items.Add(CreateMenuItem(
					$"编辑“{captured.Name}”...",
					null,
					IconNameEnum.Edit_Regular,
					() => viewModel.PromptAddOrEditCustomQuickTool(captured)
				));
				_ = manageSub.Items.Add(CreateMenuItem(
					$"移除“{captured.Name}”",
					null,
					IconNameEnum.Delete_Regular,
					() => viewModel.DeleteCustomQuickTool(captured)
				));
			}
			_ = targetItems.Add(manageSub);
		}
	}

	private void RecentLocationsButton_Click(object sender, RoutedEventArgs e) => ShowRecentLocationsMenu(RecentLocationsButton);

	private void OnUndoToastRequested(UndoToastNotification notification) {
		if (Dispatcher.CheckAccess()) {
			ActionUndoToast.ShowToast(notification);
		} else {
			_ = Dispatcher.BeginInvoke(() => ActionUndoToast.ShowToast(notification));
		}
	}

	private bool recentHistoryShowingFiles;

	private sealed record RecentHistoryDisplayRow(
		bool IsFile,
		string FullPath,
		string DisplayName,
		string Subtitle,
		string RelativeTimeText,
		IconNameEnum Icon,
		Brush IconBrush,
		IconNameEnum SecondaryActionIcon,
		string SecondaryActionTooltip
	);

	private void OnRecentLocationsPopupRequested() => ShowRecentLocationsMenu(RecentLocationsButton);

	private void ShowRecentLocationsMenu(UIElement placementTarget) {
		if (RecentHistoryPopup.IsOpen && ReferenceEquals(RecentHistoryPopup.PlacementTarget, placementTarget)) {
			RecentHistoryPopup.IsOpen = false;
			return;
		}

		RecentHistoryPopup.PlacementTarget = placementTarget;
		RecentHistoryPopup.Placement = PlacementMode.Bottom;
		RecentHistoryPopup.HorizontalOffset = ComputeClipboardPopupHorizontalOffset(placementTarget, 440.0);
		RecentHistoryFilterBox.Text = string.Empty;
		RefreshRecentHistoryPopupContent();
		RecentHistoryPopup.IsOpen = true;
	}

	private void RecentHistoryPopup_Opened(object? sender, EventArgs e) {
		if (RecentHistoryPopup.PlacementTarget is UIElement anchor) {
			double popupWidth = RecentHistoryPopup.Child is FrameworkElement child && child.ActualWidth > 0
				? child.ActualWidth
				: 440.0;
			RecentHistoryPopup.HorizontalOffset = ComputeClipboardPopupHorizontalOffset(anchor, popupWidth);
		}
	}

	private void RecentHistoryPopup_Closed(object? sender, EventArgs e) => FocusActiveItemsViewIfAppropriate(forceEvenIfTreeFocused: true);

	private void RecentHistoryPopup_PreviewKeyDown(object sender, KeyEventArgs e) {
		if (e.Key == Key.Escape) {
			RecentHistoryPopup.IsOpen = false;
			e.Handled = true;
		}
	}

	private void RecentTabDirsButton_Click(object sender, RoutedEventArgs e) {
		recentHistoryShowingFiles = false;
		RefreshRecentHistoryPopupContent();
	}

	private void RecentTabFilesButton_Click(object sender, RoutedEventArgs e) {
		recentHistoryShowingFiles = true;
		RefreshRecentHistoryPopupContent();
	}

	private void RecentHistoryCloseButton_Click(object sender, RoutedEventArgs e) => RecentHistoryPopup.IsOpen = false;

	private void RecentHistoryFilterBox_TextChanged(object sender, TextChangedEventArgs e) {
		RecentHistoryFilterPlaceholder.Visibility = string.IsNullOrEmpty(RecentHistoryFilterBox.Text)
			? Visibility.Visible
			: Visibility.Collapsed;
		RefreshRecentHistoryPopupContent();
	}

	private void RefreshRecentHistoryPopupContent() {
		IReadOnlyList<RecentVisitedLocationEntry> dirs = RecentVisitedLocationsService.Instance.GetSnapshot();
		IReadOnlyList<RecentOpenedFileEntry> files = RecentOpenedFilesService.Instance.GetSnapshot();

		RecentTabDirsText.Text = dirs.Count > 0 ? $"最近目录 ({dirs.Count})" : "最近目录";
		RecentTabFilesText.Text = files.Count > 0 ? $"最近文件 ({files.Count})" : "最近文件";

		Brush selectedBg = ResolveThemeBrush("Brush.Surface.Selected");
		Brush accentBorder = ResolveThemeBrush("Brush.Accent");
		Brush transparent = Brushes.Transparent;
		Brush defaultBorder = ResolveThemeBrush("Brush.Border.Default");

		RecentTabDirsButton.Background = !recentHistoryShowingFiles ? selectedBg : transparent;
		RecentTabDirsButton.BorderBrush = !recentHistoryShowingFiles ? accentBorder : defaultBorder;
		RecentTabFilesButton.Background = recentHistoryShowingFiles ? selectedBg : transparent;
		RecentTabFilesButton.BorderBrush = recentHistoryShowingFiles ? accentBorder : defaultBorder;

		string filter = (RecentHistoryFilterBox.Text ?? string.Empty).Trim();
		DateTime nowUtc = DateTime.UtcNow;
		Brush folderBrush = ResolveThemeBrush("Brush.Folder");
		Brush fileBrush = ResolveThemeBrush("Brush.Text.Secondary");

		List<RecentHistoryDisplayRow> rows = [];
		if (!recentHistoryShowingFiles) {
			foreach (RecentVisitedLocationEntry entry in dirs) {
				if (filter.Length > 0
					&& !entry.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase)
					&& !entry.NormalizedPath.Contains(filter, StringComparison.OrdinalIgnoreCase)) {
					continue;
				}
				rows.Add(new RecentHistoryDisplayRow(
					IsFile: false,
					FullPath: entry.NormalizedPath,
					DisplayName: entry.DisplayName,
					Subtitle: entry.NormalizedPath,
					RelativeTimeText: RecentVisitedLocationsService.FormatRelativeVisitedTime(entry.LastVisitedUtcTicks, nowUtc),
					Icon: IconNameEnum.Folder_Regular,
					IconBrush: folderBrush,
					SecondaryActionIcon: IconNameEnum.TabDesktopNewPage_Regular,
					SecondaryActionTooltip: "在新标签页打开"
				));
			}
		} else {
			foreach (RecentOpenedFileEntry entry in files) {
				if (filter.Length > 0
					&& !entry.FileName.Contains(filter, StringComparison.OrdinalIgnoreCase)
					&& !entry.NormalizedPath.Contains(filter, StringComparison.OrdinalIgnoreCase)) {
					continue;
				}
				rows.Add(new RecentHistoryDisplayRow(
					IsFile: true,
					FullPath: entry.NormalizedPath,
					DisplayName: entry.FileName,
					Subtitle: entry.DirectoryPath,
					RelativeTimeText: RecentVisitedLocationsService.FormatRelativeVisitedTime(entry.LastOpenedUtcTicks, nowUtc),
					Icon: IconNameEnum.Document_Regular,
					IconBrush: fileBrush,
					SecondaryActionIcon: IconNameEnum.MyLocation_Regular,
					SecondaryActionTooltip: "打开所在目录并选中"
				));
			}
		}

		RecentHistoryListBox.ItemsSource = rows;
		bool isEmpty = rows.Count == 0;
		RecentHistoryEmptyPanel.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
		RecentHistoryListBox.Visibility = isEmpty ? Visibility.Collapsed : Visibility.Visible;
		RecentHistoryEmptyText.Text = filter.Length > 0
			? "没有匹配的记录"
			: (recentHistoryShowingFiles ? "暂无最近打开的文件" : "暂无最近访问目录");

		int totalInTab = recentHistoryShowingFiles ? files.Count : dirs.Count;
		RecentHistoryPruneButton.IsEnabled = totalInTab > 0;
		RecentHistoryClearButton.IsEnabled = totalInTab > 0;
		RecentHistoryFooterCountText.Text = filter.Length > 0
			? $"{rows.Count} / {totalInTab} 项"
			: $"{totalInTab} 项";
	}

	private Brush ResolveThemeBrush(string key) => TryFindResource(key) is Brush b ? b : Brushes.Gray;

	private void RecentHistoryRow_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
		if (e.OriginalSource is DependencyObject src && ViewHelper.FindVisualParent<Button>(src) is not null) {
			return;
		}
		if (sender is not FrameworkElement { DataContext: RecentHistoryDisplayRow row }) {
			return;
		}

		RecentHistoryPopup.IsOpen = false;
		bool ctrlHeld = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
		if (!row.IsFile) {
			ExplorerLocation loc = ExplorerLocation.FromLocalPath(row.FullPath);
			if (ctrlHeld) {
				_ = viewModel.OpenNewTab(loc, activate: true);
			} else {
				_ = viewModel.NavigateActiveTabAsync(loc, recordHistory: true, syncTree: true);
			}
		} else {
			if (ctrlHeld) {
				viewModel.NavigateToFileLocationAndSelect(row.FullPath, inNewTab: false);
			} else {
				viewModel.OpenLocalFileExternally(row.FullPath, row.DisplayName);
			}
		}
		e.Handled = true;
	}

	private void RecentHistoryRow_PreviewMouseUp(object sender, MouseButtonEventArgs e) {
		if (e.ChangedButton != MouseButton.Middle) {
			return;
		}
		if (sender is not FrameworkElement { DataContext: RecentHistoryDisplayRow row }) {
			return;
		}

		RecentHistoryPopup.IsOpen = false;
		if (!row.IsFile) {
			_ = viewModel.OpenNewTab(ExplorerLocation.FromLocalPath(row.FullPath), activate: true);
		} else {
			viewModel.NavigateToFileLocationAndSelect(row.FullPath, inNewTab: true);
		}
		e.Handled = true;
	}

	private void RecentHistorySecondaryActionButton_Click(object sender, RoutedEventArgs e) {
		if (sender is not Button { Tag: RecentHistoryDisplayRow row }) {
			return;
		}
		RecentHistoryPopup.IsOpen = false;
		if (!row.IsFile) {
			_ = viewModel.OpenNewTab(ExplorerLocation.FromLocalPath(row.FullPath), activate: true);
		} else {
			viewModel.NavigateToFileLocationAndSelect(row.FullPath, inNewTab: false);
		}
		e.Handled = true;
	}

	private void RecentHistoryRemoveItemButton_Click(object sender, RoutedEventArgs e) {
		if (sender is not Button { Tag: RecentHistoryDisplayRow row }) {
			return;
		}
		if (!row.IsFile) {
			RecentVisitedLocationsService.Instance.Remove(row.FullPath);
		} else {
			RecentOpenedFilesService.Instance.Remove(row.FullPath);
		}
		RefreshRecentHistoryPopupContent();
		e.Handled = true;
	}

	private void RecentHistoryPruneButton_Click(object sender, RoutedEventArgs e) {
		if (!recentHistoryShowingFiles) {
			viewModel.PruneMissingRecentVisitedLocationsWithUndo();
		} else {
			viewModel.PruneMissingRecentOpenedFilesWithUndo();
		}
		RefreshRecentHistoryPopupContent();
		e.Handled = true;
	}

	private void RecentHistoryClearButton_Click(object sender, RoutedEventArgs e) {
		RecentHistoryPopup.IsOpen = false;
		if (!recentHistoryShowingFiles) {
			_ = viewModel.PromptAndClearRecentVisitedLocationsWithUndoAsync();
		} else {
			_ = viewModel.PromptAndClearRecentOpenedFilesWithUndoAsync();
		}
		e.Handled = true;
	}

	private void SystemFoldersToolbarButton_Click(object sender, RoutedEventArgs e) {
		ContextMenu menu = ExplorerContextMenuBuilder.BuildTopToolbarSystemFoldersMenu(SystemFoldersToolbarButton, viewModel);
		menu.IsOpen = true;
	}

	private void SystemToolsToolbarButton_Click(object sender, RoutedEventArgs e) {
		ContextMenu menu = ExplorerContextMenuBuilder.BuildTopToolbarSystemToolsMenu(SystemToolsToolbarButton, viewModel);
		menu.IsOpen = true;
	}

	private void QuickJumpToolbarButton_Click(object sender, RoutedEventArgs e) => ToggleQuickJumpPalette();

	private void ToggleQuickJumpPalette() {
		if (QuickJumpPalette.IsOpen) {
			QuickJumpPalette.Close(notifyClosed: true);
			return;
		}
		QuickJumpPalette.Open(BuildQuickJumpItems());
	}

	private List<QuickJumpItem> BuildQuickJumpItems() {
		List<QuickJumpItem> items = [];
		HashSet<string> seenPaths = new(StringComparer.OrdinalIgnoreCase);

		// 1. 已打开标签页
		foreach (ExplorerTabViewModel tab in viewModel.Tabs) {
			ExplorerTabViewModel capturedTab = tab;
			string subtitle = tab.CurrentLocation.Kind == LocationKind.LocalPath
				? tab.CurrentLocation.Path
				: tab.AddressText;
			if (!string.IsNullOrEmpty(subtitle)) {
				_ = seenPaths.Add(subtitle);
			}
			items.Add(new QuickJumpItem(
				Kind: QuickJumpItemKind.OpenTab,
				Title: tab.Title,
				Subtitle: subtitle,
				CategoryLabel: tab.IsActive ? "当前标签" : "标签",
				Icon: tab.TabIcon,
				ShortcutText: null,
				Execute: _ => viewModel.ActivateTab(capturedTab),
				BasePriority: 60,
				ExtraKeywords: "tab 标签"
			));
		}

		// 2. 快速访问固定目录
		foreach (QuickAccessItemModel pin in QuickAccessService.Instance.GetItems()) {
			string pinPath = pin.Path;
			string displayTitle = !string.IsNullOrWhiteSpace(pin.Title)
				? pin.Title
				: Path.GetFileName(pinPath.TrimEnd('\\', '/'));
			if (string.IsNullOrWhiteSpace(displayTitle)) {
				displayTitle = pinPath;
			}
			_ = seenPaths.Add(pinPath);
			items.Add(new QuickJumpItem(
				Kind: QuickJumpItemKind.QuickAccess,
				Title: displayTitle,
				Subtitle: pinPath,
				CategoryLabel: "快速访问",
				Icon: pin.Icon,
				ShortcutText: null,
				Execute: newTab => {
					ExplorerLocation loc = ExplorerLocation.FromLocalPath(pinPath);
					if (newTab) {
						_ = viewModel.OpenNewTab(loc, activate: true);
					} else {
						_ = viewModel.NavigateActiveTabAsync(loc, recordHistory: true, syncTree: true);
					}
				},
				BasePriority: 45,
				ExtraKeywords: "quick access pin 收藏 快速访问"
			));
		}

		// 2.5 用户自定义路径别名（优先级高于快速访问，输入短别名直达）
		foreach (PathAliasModel alias in PathAliasService.Instance.GetEnabledAliases()) {
			string expandedTarget = PathAliasService.ExpandTargetPath(alias.TargetPath);
			if (expandedTarget.Length == 0) {
				continue;
			}
			string capturedTarget = expandedTarget;
			items.Add(new QuickJumpItem(
				Kind: QuickJumpItemKind.QuickAccess,
				Title: alias.Alias,
				Subtitle: capturedTarget,
				CategoryLabel: "路径别名",
				Icon: IconNameEnum.Bookmark_Regular,
				ShortcutText: null,
				Execute: newTab => {
					ExplorerLocation loc = ExplorerLocation.FromLocalPath(capturedTarget);
					if (newTab) {
						_ = viewModel.OpenNewTab(loc, activate: true);
					} else {
						_ = viewModel.NavigateActiveTabAsync(loc, recordHistory: true, syncTree: true);
					}
				},
				BasePriority: 52,
				ExtraKeywords: $"alias 别名 {alias.Alias} {capturedTarget}"
			));
		}

		// 3. 最近访问目录
		foreach (RecentVisitedLocationEntry recent in RecentVisitedLocationsService.Instance.GetSnapshot()) {
			if (!seenPaths.Add(recent.NormalizedPath)) {
				continue;
			}
			string targetPath = recent.NormalizedPath;
			items.Add(new QuickJumpItem(
				Kind: QuickJumpItemKind.RecentLocation,
				Title: recent.DisplayName,
				Subtitle: targetPath,
				CategoryLabel: "最近",
				Icon: IconNameEnum.History_Regular,
				ShortcutText: null,
				Execute: newTab => {
					ExplorerLocation loc = ExplorerLocation.FromLocalPath(targetPath);
					if (newTab) {
						_ = viewModel.OpenNewTab(loc, activate: true);
					} else {
						_ = viewModel.NavigateActiveTabAsync(loc, recordHistory: true, syncTree: true);
					}
				},
				BasePriority: 30,
				ExtraKeywords: "recent history 最近 历史"
			));
		}

		// 3.5 最近打开的文件（回车打开，Ctrl+回车打开所在目录并选中）
		foreach (RecentOpenedFileEntry recentFile in RecentOpenedFilesService.Instance.GetSnapshot()) {
			string capturedPath = recentFile.NormalizedPath;
			string capturedName = recentFile.FileName;
			items.Add(new QuickJumpItem(
				Kind: QuickJumpItemKind.RecentLocation,
				Title: recentFile.FileName,
				Subtitle: recentFile.DirectoryPath,
				CategoryLabel: "最近文件",
				Icon: IconNameEnum.Document_Regular,
				ShortcutText: null,
				Execute: locateInFolder => {
					if (locateInFolder) {
						viewModel.NavigateToFileLocationAndSelect(capturedPath, inNewTab: false);
					} else {
						viewModel.OpenLocalFileExternally(capturedPath, capturedName);
					}
				},
				BasePriority: 28,
				ExtraKeywords: $"recent file 最近 文件 {recentFile.FileName} {recentFile.NormalizedPath}"
			));
		}

		// 4. 工作区快照
		foreach (TabWorkspaceSnapshotModel ws in AppSettingsService.Instance.Model.SavedTabWorkspaces) {
			TabWorkspaceSnapshotModel capturedWs = ws;
			items.Add(new QuickJumpItem(
				Kind: QuickJumpItemKind.Workspace,
				Title: ws.Name,
				Subtitle: $"{ws.Tabs.Count} 个标签页",
				CategoryLabel: "工作区",
				Icon: IconNameEnum.BookmarkMultiple_Regular,
				ShortcutText: null,
				Execute: _unused => { _ = viewModel.RestoreTabWorkspaceAsync(capturedWs); },
				BasePriority: 20,
				ExtraKeywords: "workspace snapshot 工作区 快照"
			));
		}

		// 5. 高频快捷命令
		void AddCmd(string title, string subtitle, IconNameEnum icon, string? shortcut, Action action, string keywords) {
			items.Add(new QuickJumpItem(
				Kind: QuickJumpItemKind.Command,
				Title: title,
				Subtitle: subtitle,
				CategoryLabel: "命令",
				Icon: icon,
				ShortcutText: shortcut,
				Execute: _ => action(),
				BasePriority: 10,
				ExtraKeywords: keywords
			));
		}

		AddCmd("选项设置", "打开配置中心", IconNameEnum.Settings_Regular, "Ctrl+,", () => viewModel.ShowSettingsCommand.Execute(null), "settings config 设置 配置");
		AddCmd("插件扩展管理", "查看、启停或新建轻量插件", IconNameEnum.AppsAddIn_Regular, null, () => viewModel.ShowSettingsAtCategory(Views.Dialogs.SettingsCategoryKeys.Plugins), "plugin extension addon safe mode 插件 扩展 安全模式");
		SimpleFileExplorer.PluginSdk.PluginCommandContext qjPluginCtx = viewModel.BuildPluginCommandContextForSelection();
		foreach (PluginTabViewDescriptor qjTab in PluginManagerService.Instance.GetTabViews()) {
			PluginTabViewDescriptor capturedTab = qjTab;
			AddCmd(capturedTab.Title, "打开插件工作台标签页", IconNameEnum.AppsAddIn_Regular, null, () => _ = viewModel.OpenNewTab(ExplorerLocation.CreatePluginTab(capturedTab.TabTypeId), activate: true), $"plugin tab {capturedTab.TabTypeId} 插件");
		}
		foreach (PluginMenuCommandDescriptor qjCmd in PluginManagerService.Instance.GetCommandsForPlacement(SimpleFileExplorer.PluginSdk.PluginCommandPlacement.QuickJump, qjPluginCtx)) {
			PluginMenuCommandDescriptor capturedCmd = qjCmd;
			AddCmd(capturedCmd.Title, "执行插件命令", IconNameEnum.AppsAddIn_Regular, null, () => _ = capturedCmd.ExecuteAsync(qjPluginCtx), $"plugin command {capturedCmd.CommandId} 插件");
		}
		AddCmd("打开配置目录", "在新标签页打开应用配置与数据目录", IconNameEnum.FolderOpen_Regular, null, () => viewModel.OpenConfigDirectory(openInNewTab: true), "config folder settings data appdata 配置目录 设置目录");
		AddCmd("按规则选中...", "按通配符或正则表达式批量选中匹配项", IconNameEnum.Filter_Regular, KeyboardShortcutService.Instance.GetPrimaryDisplayText(ShortcutActionIds.FileSelectByPattern), viewModel.PromptSelectByPatternInActiveTab, "select pattern wildcard regex 按规则选中 选择过滤器 通配符 正则");
		AddCmd("新建标签页", "打开新的此电脑标签", IconNameEnum.Add_Regular, "Ctrl+T", () => _ = viewModel.OpenNewTab(ExplorerLocation.ThisPc, activate: true), "new tab 新建 标签");
		AddCmd("存储分析与重复文件清理", "扫描当前目录空间占用与重复文件", IconNameEnum.DataPie_Regular, "Ctrl+Shift+D", () => viewModel.ShowStorageAnalysis(null, Views.Dialogs.StorageAnalysisInitialTab.SpaceBreakdown), "storage duplicate 存储 空间 重复");
		if (viewModel.HasGitRepository || !string.IsNullOrEmpty(viewModel.CurrentLocalDirectoryPath)) {
			AddCmd("打开 Git 工作台", "在新标签页查看提交树、分支与代码差异", IconNameEnum.Branch_Regular, KeyboardShortcutService.Instance.GetPrimaryDisplayText(ShortcutActionIds.ToolsOpenGitWorkbench), () => viewModel.OpenGitWorkbench(), "git commit branch diff graph workbench 提交 历史 分支 差异 工作台");
		}
		AddCmd("切换预览面板", "展开或隐藏右侧/底部预览栏", IconNameEnum.PanelRight_Regular, "F3", () => viewModel.IsPreviewPaneOpen = !viewModel.IsPreviewPaneOpen, "preview 预览");
		AddCmd("在目录树中定位", "展开左侧树并选中当前位置", IconNameEnum.MyLocation_Regular, "Alt+L", () => _ = viewModel.LocateSelectedOrCurrentInTreeAsync(), "locate tree 定位 目录树");
		AddCmd("批量重命名", "打开多选可视化批量重命名器", IconNameEnum.Rename_Regular, "Ctrl+M", () => _ = viewModel.ShowBatchRenameForSelectionAsync(), "batch rename 批量 重命名");
		AddCmd("压缩所选项为 .zip", "将当前选中文件或文件夹打包为 ZIP", IconNameEnum.FolderZip_Regular, null, () => _ = viewModel.PromptAndCompressSelectionToZipAsync(), "zip compress archive 压缩 打包");
		AddCmd("保存当前工作区快照", "保存当前全部标签页组合", IconNameEnum.BookmarkMultiple_Regular, "Ctrl+Shift+S", viewModel.PromptSaveCurrentWorkspace, "save workspace 保存 工作区");
		AddCmd("切换深浅色主题", "在深色与浅色主题间即时切换", IconNameEnum.DarkTheme_Regular, null, () => viewModel.CycleThemeCommand.Execute(null), "theme dark light 主题 深色 浅色");
		AddCmd("切换显示隐藏项目", "显示或隐藏带有隐藏属性的文件与文件夹", IconNameEnum.Eye_Regular, null, () => viewModel.ToggleHiddenItemsCommand.Execute(null), "hidden 隐藏");
		AddCmd("跳转此电脑", "打开磁盘与系统目录总览", IconNameEnum.Desktop_Regular, null, () => _ = viewModel.NavigateActiveTabAsync(ExplorerLocation.ThisPc, recordHistory: true, syncTree: true), "this pc computer 此电脑");
		AddCmd("跳转快速访问", "打开快速访问视图", IconNameEnum.Star_Regular, null, () => _ = viewModel.NavigateActiveTabAsync(ExplorerLocation.QuickAccess, recordHistory: true, syncTree: true), "quick access 快速访问");
		AddCmd("跳转回收站", "打开系统回收站视图", IconNameEnum.Delete_Regular, null, () => _ = viewModel.NavigateActiveTabAsync(ExplorerLocation.RecycleBin, recordHistory: true, syncTree: true), "recycle bin trash 回收站");
		AddCmd("映射网络驱动器", "打开 Windows 映射网络驱动器向导", IconNameEnum.Link_Regular, null, () => _ = viewModel.ShowMapNetworkDriveDialogAsync(), "map network drive smb nas 映射 网络 驱动器 磁盘");
		AddCmd("断开网络驱动器", "选择并断开已映射的网络驱动器", IconNameEnum.PlugDisconnected_Regular, null, () => _ = viewModel.ShowDisconnectNetworkDriveDialogAsync(), "disconnect network drive 断开 网络 驱动器 磁盘");
		AddCmd("重新连接全部网络驱动器", "后台尝试重连所有持久映射的网络盘", IconNameEnum.ArrowSync_Regular, null, () => _ = viewModel.ReconnectAllNetworkDrivesAsync(), "reconnect network drives 重连 网络 驱动器 磁盘");
		AddCmd("打开系统网络邻居", "在系统资源管理器中浏览局域网共享", IconNameEnum.Globe_Regular, null, viewModel.OpenNetworkNeighborhood, "network neighborhood smb lan 网络 邻居 服务器");
		AddCmd("Windows 设置", "打开 Windows 系统设置", IconNameEnum.Settings_Regular, null, viewModel.OpenWindowsSettings, "windows settings 系统 设置");
		AddCmd("控制面板", "打开经典 Windows 控制面板", IconNameEnum.Options_Regular, null, viewModel.OpenControlPanel, "control panel 控制面板");
		AddCmd("Windows 工具（系统窗口）", "打开 Windows 系统管理工具合集", IconNameEnum.Wrench_Regular, null, viewModel.OpenWindowsToolsNative, "windows tools admin 系统工具 管理工具 控制面板");
		AddCmd("所有控制面板任务", "打开 Windows 所有控制面板项合集（上帝模式）", IconNameEnum.Grid_Regular, null, viewModel.OpenAllControlPanelTasks, "god mode control panel tasks 上帝模式 控制面板 任务");
		AddCmd("磁盘管理", "打开 Windows 磁盘管理", IconNameEnum.HardDrive_Regular, null, viewModel.OpenDiskManagement, "disk management diskmgmt 磁盘管理 分区");

		// 6. 系统特殊文件夹（输入 temp / appdata / startup / hosts / system32 / public 等直接跳转）
		foreach (SpecialSystemFolderEntry sysFolder in SystemToolsService.Instance.GetSpecialSystemFolders()) {
			if (!seenPaths.Add(sysFolder.FullPath)) {
				continue;
			}
			ExplorerLocation capturedLoc = ExplorerLocation.FromLocalPath(sysFolder.FullPath);
			items.Add(new QuickJumpItem(
				Kind: QuickJumpItemKind.QuickAccess,
				Title: sysFolder.DisplayName,
				Subtitle: sysFolder.FullPath,
				CategoryLabel: "系统文件夹",
				Icon: sysFolder.Id == "windows_tools" ? IconNameEnum.Wrench_Regular : IconNameEnum.Folder_Regular,
				ShortcutText: null,
				Execute: openInNewTab => {
					if (openInNewTab) {
						_ = viewModel.OpenNewTab(capturedLoc, activate: true);
					} else {
						_ = viewModel.NavigateActiveTabAsync(capturedLoc, recordHistory: true, syncTree: true);
					}
				},
				BasePriority: 15,
				ExtraKeywords: $"system folder 系统文件夹 {sysFolder.SearchKeywords}"
			));
		}

		return items;
	}

	private void ScheduleDeviceChangeRefresh(bool isRemoval) {
		if (isRemoval) {
			pendingDeviceChangeWasRemoval = true;
		}
		if (deviceChangeDebounceTimer is null) {
			deviceChangeDebounceTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) {
				Interval = TimeSpan.FromMilliseconds(350),
			};
			deviceChangeDebounceTimer.Tick += (_, _) => {
				deviceChangeDebounceTimer?.Stop();
				bool hadRemoval = pendingDeviceChangeWasRemoval;
				pendingDeviceChangeWasRemoval = false;
				_ = viewModel.HandleSystemDeviceVolumesChangedAsync(hadRemoval);
			};
		}
		deviceChangeDebounceTimer.Stop();
		deviceChangeDebounceTimer.Start();
	}

	private void BackButton_PreviewMouseUp(object sender, MouseButtonEventArgs e) {
		if (e.ChangedButton != MouseButton.Middle) {
			return;
		}
		ExplorerTabViewModel? tab = viewModel.ActiveTab;
		if (tab is null || !tab.History.CanGoBack || tab.History.BackStack.Count == 0) {
			return;
		}
		ExplorerLocation target = tab.History.BackStack[^1].Location;
		e.Handled = true;
		_ = viewModel.OpenNewTab(target, activate: true);
	}

	private void ForwardButton_PreviewMouseUp(object sender, MouseButtonEventArgs e) {
		if (e.ChangedButton != MouseButton.Middle) {
			return;
		}
		ExplorerTabViewModel? tab = viewModel.ActiveTab;
		if (tab is null || !tab.History.CanGoForward || tab.History.ForwardStack.Count == 0) {
			return;
		}
		ExplorerLocation target = tab.History.ForwardStack[^1].Location;
		e.Handled = true;
		_ = viewModel.OpenNewTab(target, activate: true);
	}

	private void UpButton_PreviewMouseUp(object sender, MouseButtonEventArgs e) {
		if (e.ChangedButton != MouseButton.Middle) {
			return;
		}
		ExplorerTabViewModel? tab = viewModel.ActiveTab;
		if (tab is null) {
			return;
		}
		ExplorerLocation? parent = tab.CurrentLocation.GetParent();
		if (parent is not null) {
			e.Handled = true;
			_ = viewModel.OpenNewTab(parent.Value, activate: true);
		}
	}

	private void BackButton_MouseRightButtonUp(object sender, MouseButtonEventArgs e) {
		ExplorerTabViewModel? tab = viewModel.ActiveTab;
		if (tab is null || !tab.History.CanGoBack) {
			return;
		}

		ContextMenu menu = new() {
			PlacementTarget = BackButton,
			Placement = PlacementMode.Bottom,
		};

		IReadOnlyList<NavigationHistoryEntry> backList = tab.History.BackStack;
		int count = 0;
		for (int i = backList.Count - 1; i >= 0 && count < 20; i--, count++) {
			int targetIndex = i;
			NavigationHistoryEntry entry = backList[i];
			IconNameEnum icon = entry.IsSearchEntry ? IconNameEnum.Search_Regular : ExplorerTabViewModel.ResolveLocationIcon(entry.Location);
			MenuItem item = CreateMenuItem(entry.GetHistoryDisplayTitle(), null, icon, () => {
				if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) {
					_ = viewModel.OpenNewTab(entry.Location, activate: true);
				} else {
					viewModel.JumpBackToHistoryIndex(targetIndex);
				}
			});
			item.PreviewMouseUp += (_, args) => {
				if (args.ChangedButton == MouseButton.Middle) {
					args.Handled = true;
					menu.IsOpen = false;
					_ = viewModel.OpenNewTab(entry.Location, activate: true);
				}
			};
			_ = menu.Items.Add(item);
		}

		menu.IsOpen = true;
		e.Handled = true;
	}

	private void ForwardButton_MouseRightButtonUp(object sender, MouseButtonEventArgs e) {
		ExplorerTabViewModel? tab = viewModel.ActiveTab;
		if (tab is null || !tab.History.CanGoForward) {
			return;
		}

		ContextMenu menu = new() {
			PlacementTarget = ForwardButton,
			Placement = PlacementMode.Bottom,
		};

		IReadOnlyList<NavigationHistoryEntry> fwdList = tab.History.ForwardStack;
		int count = 0;
		for (int i = fwdList.Count - 1; i >= 0 && count < 20; i--, count++) {
			int targetIndex = i;
			NavigationHistoryEntry entry = fwdList[i];
			IconNameEnum icon = entry.IsSearchEntry ? IconNameEnum.Search_Regular : ExplorerTabViewModel.ResolveLocationIcon(entry.Location);
			MenuItem item = CreateMenuItem(entry.GetHistoryDisplayTitle(), null, icon, () => {
				if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) {
					_ = viewModel.OpenNewTab(entry.Location, activate: true);
				} else {
					viewModel.JumpForwardToHistoryIndex(targetIndex);
				}
			});
			item.PreviewMouseUp += (_, args) => {
				if (args.ChangedButton == MouseButton.Middle) {
					args.Handled = true;
					menu.IsOpen = false;
					_ = viewModel.OpenNewTab(entry.Location, activate: true);
				}
			};
			_ = menu.Items.Add(item);
		}

		menu.IsOpen = true;
		e.Handled = true;
	}

	private static MenuItem CreateMenuItem(string text, string? gesture, IconNameEnum? icon, Action onClick) {
		MenuItem item = new() {
			Header = new TextBlock { Text = text, FontSize = 12.0 },
			InputGestureText = gesture ?? string.Empty,
			Icon = icon is IconNameEnum ic ? new IconView { Icon = ic, FontSize = 16.0 } : null,
		};
		item.Click += (_, _) => onClick();
		return item;
	}

	#endregion

	#region M4 原位重命名锚定、新建文件模板菜单、标签栏 OLE 拖拽与二次确认

	private FrameworkElement ActiveItemsView => viewModel.IsThisPcSpecialView
		? FileThisPcView
		: (viewModel.IsThumbnailsView
			? FileThumbnailsView
			: (viewModel.IsWaterfallView ? FileWaterfallView : FileDetailsView));

	private void FocusActiveItemsViewIfAppropriate(bool forceEvenIfTreeFocused) {
		if (AddressBar.IsEditing || RenameOverlay.IsEditing || FilterSearchBox.IsKeyboardFocusWithin) {
			return;
		}
		if (!forceEvenIfTreeFocused && FolderTreeView.IsKeyboardFocusWithin) {
			return;
		}
		if (Keyboard.FocusedElement is DependencyObject focusedObj
			&& ViewHelper.FindVisualParent<TextBoxBase>(focusedObj) is not null) {
			return;
		}

		ApplyFocusToActiveItemsView();
		_ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => {
			if (AddressBar.IsEditing || RenameOverlay.IsEditing || FilterSearchBox.IsKeyboardFocusWithin) {
				return;
			}
			if (!forceEvenIfTreeFocused && FolderTreeView.IsKeyboardFocusWithin) {
				return;
			}
			if (Keyboard.FocusedElement is DependencyObject latestFocused
				&& ViewHelper.FindVisualParent<TextBoxBase>(latestFocused) is not null) {
				return;
			}
			ApplyFocusToActiveItemsView();
		});
	}

	private void FocusActiveItemsViewFromInputBox() {
		if (AddressBar.IsEditing || RenameOverlay.IsEditing) {
			return;
		}
		ApplyFocusToActiveItemsView();
		_ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => {
			if (!AddressBar.IsEditing && !RenameOverlay.IsEditing) {
				ApplyFocusToActiveItemsView();
			}
		});
	}

	private void ApplyFocusToActiveItemsView() {
		FrameworkElement target = ActiveItemsView;
		FocusManager.SetFocusedElement(this, target);
		if (IsActive && target.IsVisible && target.Focusable && target.IsEnabled) {
			_ = Keyboard.Focus(target);
		}
	}

	private bool shiftHeldOnEmptyOverlayRightDown;

	private void EmptyOrErrorOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
		if (e.OriginalSource is DependencyObject src && ViewHelper.FindVisualParent<Button>(src) is not null) {
			return;
		}
		FocusActiveItemsViewIfAppropriate(forceEvenIfTreeFocused: true);
	}

	private void EmptyOrErrorOverlay_MouseRightButtonDown(object sender, MouseButtonEventArgs e) {
		if (e.OriginalSource is DependencyObject src && ViewHelper.FindVisualParent<Button>(src) is not null) {
			shiftHeldOnEmptyOverlayRightDown = false;
			return;
		}
		shiftHeldOnEmptyOverlayRightDown = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
	}

	private void EmptyOrErrorOverlay_MouseRightButtonUp(object sender, MouseButtonEventArgs e) {
		bool shiftHeld = shiftHeldOnEmptyOverlayRightDown || (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
		shiftHeldOnEmptyOverlayRightDown = false;
		if (e.OriginalSource is DependencyObject src && ViewHelper.FindVisualParent<Button>(src) is not null) {
			return;
		}
		Point localPt = e.GetPosition(ActiveItemsView);
		Point screenPixels;
		try {
			screenPixels = EmptyOrErrorOverlay.PointToScreen(e.GetPosition(EmptyOrErrorOverlay));
		} catch {
			screenPixels = localPt;
		}
		OnDetailsContextMenuRequested(new DetailsContextMenuRequest(
			IsBlankArea: true,
			LocalPoint: localPt,
			ScreenPixelPoint: screenPixels,
			PreferNativeShellMenu: shiftHeld
		));
		e.Handled = true;
	}

	private void BeginInlineRenameForFullPath(string targetFullPath) {
		if (string.IsNullOrEmpty(targetFullPath)) {
			return;
		}

		bool isThumbs = viewModel.IsThumbnailsView;
		bool isWaterfall = viewModel.IsWaterfallView;
		FileEntry[] entries = isThumbs
			? FileThumbnailsView.Entries
			: (isWaterfall ? FileWaterfallView.Entries : FileDetailsView.Entries);
		if (entries is null || entries.Length == 0) {
			return;
		}

		int rowIdx = -1;
		for (int i = 0; i < entries.Length; i++) {
			if (string.Equals(entries[i].FullPath, targetFullPath, StringComparison.OrdinalIgnoreCase)) {
				rowIdx = i;
				break;
			}
		}

		if (rowIdx < 0) {
			return;
		}

		if (isThumbs) {
			FileThumbnailsView.SelectionModel?.SelectSingle(rowIdx);
			FileThumbnailsView.ScrollRowIntoView(rowIdx);
		} else if (isWaterfall) {
			FileWaterfallView.SelectionModel?.SelectSingle(rowIdx);
			FileWaterfallView.ScrollRowIntoView(rowIdx);
		} else {
			FileDetailsView.SelectionModel?.SelectSingle(rowIdx);
			FileDetailsView.ScrollRowIntoView(rowIdx);
		}

		_ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => {
			bool latestIsThumbs = viewModel.IsThumbnailsView;
			bool latestIsWaterfall = viewModel.IsWaterfallView;
			FileEntry[] latest = latestIsThumbs
				? FileThumbnailsView.Entries
				: (latestIsWaterfall ? FileWaterfallView.Entries : FileDetailsView.Entries);
			if (latest is null || (uint)rowIdx >= (uint)latest.Length) {
				return;
			}
			if (!string.Equals(latest[rowIdx].FullPath, targetFullPath, StringComparison.OrdinalIgnoreCase)) {
				return;
			}

			Rect anchorBounds;
			Size hostSize;
			int fontSize;
			if (latestIsThumbs) {
				if (!FileThumbnailsView.TryGetNameCellTextBounds(rowIdx, out anchorBounds)) {
					return;
				}
				RenameOverlay.TopViewportInset = 2.0;
				FileThumbnailsView.EditingRowIndex = rowIdx;
				hostSize = FileThumbnailsView.RenderSize;
				fontSize = FileThumbnailsView.CardSize >= 192 ? 14 : 12;
			} else if (latestIsWaterfall) {
				if (!FileWaterfallView.TryGetNameCellTextBounds(rowIdx, out anchorBounds)) {
					return;
				}
				RenameOverlay.TopViewportInset = 2.0;
				FileWaterfallView.EditingRowIndex = rowIdx;
				hostSize = FileWaterfallView.RenderSize;
				fontSize = 12;
			} else {
				if (!FileDetailsView.TryGetNameCellTextBounds(rowIdx, out anchorBounds)) {
					return;
				}
				RenameOverlay.TopViewportInset = ExplorerDetailsView.HeaderHeight;
				FileDetailsView.EditingRowIndex = rowIdx;
				hostSize = FileDetailsView.RenderSize;
				fontSize = FileDetailsView.RowFontSize;
			}

			RenameOverlay.BeginEdit(rowIdx, in latest[rowIdx], anchorBounds, hostSize, fontSize);
		});
	}

	private void SyncRenameOverlayPosition() {
		if (!RenameOverlay.IsEditing) {
			return;
		}

		int rowIdx = RenameOverlay.ActiveRowIndex;
		if (viewModel.IsThumbnailsView) {
			if (FileThumbnailsView.TryGetNameCellTextBounds(rowIdx, out Rect thumbAnchor)) {
				RenameOverlay.UpdatePosition(thumbAnchor, FileThumbnailsView.RenderSize);
			} else {
				RenameOverlay.CancelEdit(returnFocusToList: false);
			}
		} else if (viewModel.IsWaterfallView) {
			if (FileWaterfallView.TryGetNameCellTextBounds(rowIdx, out Rect wfAnchor)) {
				RenameOverlay.UpdatePosition(wfAnchor, FileWaterfallView.RenderSize);
			} else {
				RenameOverlay.CancelEdit(returnFocusToList: false);
			}
		} else {
			if (FileDetailsView.TryGetNameCellTextBounds(rowIdx, out Rect anchorBounds)) {
				RenameOverlay.UpdatePosition(anchorBounds, FileDetailsView.RenderSize);
			} else {
				RenameOverlay.CancelEdit(returnFocusToList: false);
			}
		}
	}

	private void NewItemDropdownButton_Click(object sender, RoutedEventArgs e) {
		if (!viewModel.CanModifyCurrentDirectory) {
			return;
		}

		ContextMenu menu = new() {
			PlacementTarget = NewItemSplitContainer,
			Placement = PlacementMode.Bottom,
		};

		ExplorerContextMenuBuilder.PopulateNewItemMenuItems(menu.Items, viewModel);
		menu.IsOpen = true;
	}

	private void ScheduleIncomingFileDrop(FileDropRequest request) =>
		// 严禁在 OLE OnDrop 同步栈帧中弹窗或跑耗时 IO，否则会冻住拖拽来源进程（如系统桌面/微信）
		_ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () => {
			_ = viewModel.ExecuteFileDropAsync(request);
		});

	private void TabCard_DragEnter(object sender, DragEventArgs e) => EvaluateTabCardIncomingDrag(sender as Border, e);

	private void TabCard_DragOver(object sender, DragEventArgs e) => EvaluateTabCardIncomingDrag(sender as Border, e);

	private void TabCard_DragLeave(object sender, DragEventArgs e) {
		ClearTabDropHighlight();
		StopTabDragSwitchTimer();
	}

	private void TabCard_Drop(object sender, DragEventArgs e) {
		ClearTabDropHighlight();
		StopTabDragSwitchTimer();

		if (sender is not Border { Tag: ExplorerTabViewModel tab }) {
			e.Effects = DragDropEffects.None;
			e.Handled = true;
			return;
		}

		string? targetDir = tab.CurrentLocation.Kind == LocationKind.LocalPath ? tab.CurrentLocation.Path : null;
		DragDropEffects resolved = ExplorerDropHelper.ResolveDropEffect(
			e.Data,
			e.KeyStates,
			e.AllowedEffects,
			targetDir,
			out List<string> sourcePaths
		);

		e.Effects = resolved;
		e.Handled = true;

		if (resolved is DragDropEffects.Copy or DragDropEffects.Move
			&& !string.IsNullOrEmpty(targetDir)
			&& sourcePaths.Count > 0) {
			ScheduleIncomingFileDrop(new FileDropRequest(
				SourcePaths: sourcePaths,
				TargetDirectory: targetDir,
				IsMove: resolved == DragDropEffects.Move
			));
		}
	}

	private void EvaluateTabCardIncomingDrag(Border? border, DragEventArgs e) {
		if (border is not { Tag: ExplorerTabViewModel tab } || !e.Data.GetDataPresent(DataFormats.FileDrop)) {
			ClearTabDropHighlight();
			StopTabDragSwitchTimer();
			e.Effects = DragDropEffects.None;
			e.Handled = true;
			return;
		}

		// 拖拽文件悬停在非活跃标签页上 550ms 自动切到该标签，方便进一步拖进其内部子目录
		if (!tab.IsActive) {
			ArmTabDragSwitchTimer(tab);
		} else {
			StopTabDragSwitchTimer();
		}

		string? targetDir = tab.CurrentLocation.Kind == LocationKind.LocalPath ? tab.CurrentLocation.Path : null;
		DragDropEffects resolved = ExplorerDropHelper.ResolveDropEffect(
			e.Data,
			e.KeyStates,
			e.AllowedEffects,
			targetDir,
			out _
		);

		if (resolved != DragDropEffects.None) {
			SetTabDropHighlight(border);
		} else {
			ClearTabDropHighlight();
		}

		e.Effects = resolved;
		e.Handled = true;
	}

	private void ArmTabDragSwitchTimer(ExplorerTabViewModel targetTab) {
		if (ReferenceEquals(pendingDragSwitchTab, targetTab) && tabDragHoverSwitchTimer is not null && tabDragHoverSwitchTimer.IsEnabled) {
			return;
		}

		pendingDragSwitchTab = targetTab;
		if (tabDragHoverSwitchTimer is null) {
			tabDragHoverSwitchTimer = new DispatcherTimer {
				Interval = TimeSpan.FromMilliseconds(550),
			};
			tabDragHoverSwitchTimer.Tick += (_, _) => {
				tabDragHoverSwitchTimer?.Stop();
				ExplorerTabViewModel? toActivate = pendingDragSwitchTab;
				pendingDragSwitchTab = null;
				if (toActivate is not null) {
					viewModel.ActivateTab(toActivate);
				}
			};
		}
		tabDragHoverSwitchTimer.Stop();
		tabDragHoverSwitchTimer.Start();
	}

	private void StopTabDragSwitchTimer() {
		pendingDragSwitchTab = null;
		tabDragHoverSwitchTimer?.Stop();
	}

	private void SetTabDropHighlight(Border border) {
		if (ReferenceEquals(highlightedDropTabBorder, border)) {
			return;
		}
		ClearTabDropHighlight();
		highlightedDropTabBorder = border;
		if (TryFindResource("Brush.Accent") is Brush accent) {
			border.BorderBrush = accent;
		}
	}

	private void ClearTabDropHighlight() {
		if (highlightedDropTabBorder is not null) {
			if (TryFindResource("Brush.Border.Subtle") is Brush subtle) {
				highlightedDropTabBorder.BorderBrush = subtle;
			}
			highlightedDropTabBorder = null;
		}
	}

	private void ScrollTabIndexIntoView(int tabIndex) => _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => {
		if ((uint)tabIndex < (uint)viewModel.Tabs.Count
			&& TabsItemsControl.ItemContainerGenerator.ContainerFromIndex(tabIndex) is FrameworkElement container) {
			container.BringIntoView();
		}
	});

	private void OnGroupHeaderContextMenuRequested(GroupHeaderContextMenuRequest request) {
		RenameOverlay.CancelEdit(returnFocusToList: false);

		if (request.PreferNativeShellMenu) {
			FileEntryGroupSection section = request.Section;
			string? dirPath = ExplorerGroupHeaderRenderer.ResolveGroupDirectoryPath(in section, request.Entries);
			if (!string.IsNullOrWhiteSpace(dirPath)
				&& Directory.Exists(dirPath)
				&& viewModel.ShowNativeShellMenu(
					[dirPath],
					request.ScreenPixelPoint,
					isFolderBackground: false,
					includeExtendedVerbs: true
				)) {
				return;
			}
		}

		ContextMenu menu = ExplorerContextMenuBuilder.BuildGroupHeaderMenu(
			request.PlacementTarget,
			viewModel,
			request,
			Dispatcher
		);
		if (menu.Items.Count > 0) {
			menu.IsOpen = true;
		}
	}

	private void OnBreadcrumbContextMenuRequested(BreadcrumbContextMenuRequest request) {
		RenameOverlay.CancelEdit(returnFocusToList: false);

		if (request.PreferNativeShellMenu
			&& ShellIntegrationService.TryResolveNativeShellMenuTarget(request.Location, isFolderBackground: false, out string shellTarget)
			&& viewModel.ShowNativeShellMenu(
				[shellTarget],
				request.ScreenPixelPoint,
				isFolderBackground: false,
				includeExtendedVerbs: true
			)) {
			return;
		}

		ContextMenu menu = ExplorerContextMenuBuilder.BuildBreadcrumbSegmentMenu(
			request.SegmentButton,
			viewModel,
			request.Location,
			Dispatcher,
			request.ScreenPixelPoint
		);
		if (menu.Items.Count > 0) {
			menu.IsOpen = true;
		}
	}

	private void OnDetailsContextMenuRequested(DetailsContextMenuRequest request) {
		RenameOverlay.CancelEdit(returnFocusToList: false);

		if (request.PreferNativeShellMenu) {
			if (request.IsBlankArea) {
				if (ShellIntegrationService.TryResolveNativeShellMenuTarget(viewModel.CurrentLocation, isFolderBackground: true, out string bgTarget)
					&& viewModel.ShowNativeShellMenu(
						[bgTarget],
						request.ScreenPixelPoint,
						isFolderBackground: true,
						includeExtendedVerbs: true
					)) {
					return;
				}
			} else if (viewModel.ActiveTab is not null) {
				List<FileEntry> selected = viewModel.ActiveTab.SelectionModel.GetSelectedEntries(viewModel.ActiveTab.Entries);
				List<string> paths = new(selected.Count);
				foreach (FileEntry entry in selected) {
					if (!string.IsNullOrWhiteSpace(entry.FullPath)
						&& !entry.FullPath.StartsWith($"{ExplorerLocation.SchemeArchive}://", StringComparison.OrdinalIgnoreCase)) {
						paths.Add(entry.FullPath);
					}
				}
				if (paths.Count > 0
					&& viewModel.ShowNativeShellMenu(
						paths,
						request.ScreenPixelPoint,
						isFolderBackground: false,
						includeExtendedVerbs: true
					)) {
					return;
				}
			}
		}

		UIElement anchorTarget = ActiveItemsView;
		ContextMenu menu = request.IsBlankArea
			? ExplorerContextMenuBuilder.BuildDetailsBlankAreaMenu(anchorTarget, Dispatcher, viewModel, request.ScreenPixelPoint)
			: ExplorerContextMenuBuilder.BuildDetailsItemMenu(anchorTarget, Dispatcher, viewModel, request.ScreenPixelPoint);

		if (menu.Items.Count > 0) {
			menu.IsOpen = true;
		}
	}

	private void OnTreeNodeContextMenuRequested(TreeContextMenuRequest request) {
		RenameOverlay.CancelEdit(returnFocusToList: false);

		if (request.PreferNativeShellMenu
			&& ShellIntegrationService.TryResolveNativeShellMenuTarget(request.Node.Location, isFolderBackground: false, out string treeTarget)
			&& viewModel.ShowNativeShellMenu(
				[treeTarget],
				request.ScreenPixelPoint,
				isFolderBackground: false,
				includeExtendedVerbs: true
			)) {
			return;
		}

		ContextMenu menu = ExplorerContextMenuBuilder.BuildTreeNodeMenu(
			FolderTreeView,
			Dispatcher,
			viewModel,
			request.Node,
			request.ScreenPixelPoint
		);

		if (menu.Items.Count > 0) {
			menu.IsOpen = true;
		}
	}

	#endregion
}
