using RW.Common.WPF.Helpers;
using SimpleFileExplorer.Strings;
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
		this.viewModel.RequestWindowClose += OnViewModelRequestWindowClose;
		this.viewModel.WelcomeQuickJumpRequested += ToggleQuickJumpPalette;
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

		this.viewModel.QueryIsTreeFocused = () => FolderTreeView.IsKeyboardFocusWithin;
		this.viewModel.TreeFocusRequested += OnTreeFocusRequested;
		FolderTreeView.GotKeyboardFocus += (_, _) => this.viewModel.NotifyCommandBarFocusContextChanged();
		FolderTreeView.LostKeyboardFocus += (_, _) => this.viewModel.NotifyCommandBarFocusContextChanged();
		FolderTreeView.NavigateRequested += loc => {
			this.viewModel.NotifyCommandBarFocusContextChanged();
			ExplorerTabViewModel? curTab = this.viewModel.ActiveTab;
			if (curTab is not null
				&& curTab.HasLoadedOnce
				&& !curTab.IsLoading
				&& !curTab.IsErrorState
				&& !curTab.IsShowingSearchResults
				&& !curTab.IsDedicatedSearchTab
				&& !curTab.IsBranchViewActive
				&& curTab.CurrentLocation == loc) {
				return;
			}
			this.viewModel.TreeController.TryAutoCollapseAfterNavigation(this.viewModel.TreeController.SelectedNode);
			_ = this.viewModel.NavigateActiveTabAsync(loc, recordHistory: true, selectChildFullPath: null, syncTree: false);
		};
		FolderTreeView.OpenInNewTabRequested += (loc, fromQa) => _ = this.viewModel.OpenNewTabFromTreeNode(loc, fromQa);
		FolderTreeView.FilesDropped += ScheduleIncomingFileDrop;
		FolderTreeView.QuickAccessPinDropped += req => this.viewModel.PinDirectoriesToQuickAccessAt(req.DirectoryPaths, req.InsertIndex);
		FolderTreeView.NodeContextMenuRequested += OnTreeNodeContextMenuRequested;
		FolderTreeView.TypeAheadStateChanged += this.viewModel.UpdateTypeAheadStatus;
		this.viewModel.RecentLocationsPopupRequested += OnRecentLocationsPopupRequested;
		this.viewModel.UndoToastRequested += OnUndoToastRequested;

		FileDetailsView.ItemActivated += this.viewModel.ActivateItem;
		FileDetailsView.OpenInNewTabRequested += loc => _ = this.viewModel.OpenLocationFromActiveListInNewTab(loc, activate: true);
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
		FileThumbnailsView.OpenInNewTabRequested += loc => _ = this.viewModel.OpenLocationFromActiveListInNewTab(loc, activate: true);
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
		FileWaterfallView.OpenInNewTabRequested += loc => _ = this.viewModel.OpenLocationFromActiveListInNewTab(loc, activate: true);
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
		FileThisPcView.OpenInNewTabRequested += loc => _ = this.viewModel.OpenLocationFromActiveListInNewTab(loc, activate: true);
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
	private bool isWindowClosing;

	private void OnViewModelRequestWindowClose() {
		if (isWindowClosing) {
			return;
		}
		TabQuickSwitcherPopup.IsOpen = false;
		Close();
	}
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
				isMax ? AppStrings.Window_RestoreDown : AppStrings.Window_Maximize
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

	[DllImport("user32.dll")]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool ReleaseCapture();

	[DllImport("user32.dll", EntryPoint = "SendMessageW")]
	private static extern nint SendMessageW(nint hWnd, int msg, nint wParam, nint lParam);

	private void BeginNativeWindowCaptionDrag() {
		try {
			nint hwnd = new WindowInteropHelper(this).Handle;
			if (hwnd == 0) {
				return;
			}
			const int WmNcLButtonDown = 0x00A1;
			const nint HtCaption = 0x0002;
			_ = ReleaseCapture();
			_ = SendMessageW(hwnd, WmNcLButtonDown, HtCaption, 0);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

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

	internal void PersistFullWindowSessionNow() {
		if (AppManagerEx.Instance.IsIsolatedVerifySession) {
			return;
		}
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

	private void MainWindow_Closing(object? sender, CancelEventArgs e) {
		isWindowClosing = true;
		CancelTabReorderDrag();
		viewModel.FinalizeAllClosingTabsImmediately();
		CloseQuickLookWindowIfOpen();
		RightPreviewPane.DisposeMediaResources();
		FileWaterfallView.DisposeMediaResources();
		// 关闭最后一个窗口前将完整几何尺寸、左树宽度、列宽及全部打开标签页落盘保存
		if (!AppManagerEx.Instance.IsIsolatedVerifySession && ExplorerWindowManager.Instance.WindowCount <= 1) {
			PersistFullWindowSessionNow();
		} else if (!AppManagerEx.Instance.IsIsolatedVerifySession
			&& !AppManagerEx.Instance.IsShuttingDown
			&& ExplorerWindowManager.Instance.WindowCount > 1) {
			ExplorerWindowManager.Instance.TransferClosingWindowTabsToRemainingWindow(this);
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

		// 常驻核心：左侧 [新建 + sep + 撤销 + 重做] + 右侧 [视图 + 视图规则▾ + 展开 + 左侧树 + 预览 + sep + 设置Split]
		double fixedLeftCore = split + sep + (split + 2.0) + split;
		double fixedRightCore = (btn + 2.0) + (split + 2.0) + (btn + 2.0) + (btn + 2.0) + (btn + 2.0) + sep + split;
		double fixedCoreWidth = fixedLeftCore + fixedRightCore;

		// 中间快速跳转区（Margin 8,0,8,0 = 16px；紧凑 28px，展开「🔍 快速跳转」额外约 64px 含安全余量）
		const double quickJumpCompactWidth = 28.0 + 16.0;
		const double quickJumpWideExtraWidth = 64.0;
		double overflowBtnWidth = btn + 4.0;

		// 溢出顺序（靠前的先收进 »）：系统组 -> 工具定位组 -> 路径属性组 -> 右侧排序分组 -> 编辑组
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
			// Group 2: 终端 / 固定 / 属性
			new("Properties", 2, btn, sep),
			new("QuickAccessPin", 2, btn, sep),
			new("Terminal", 2, split + 2.0, sep),
			// Group 5: 右侧 排序 / 分组（与视图按钮紧邻并排，无额外分隔线）
			new("GroupBy", 5, btn + 2.0, 0.0),
			new("SortBy", 5, btn, 0.0),
			// Group 1: 剪切 / 复制(含路径) / 粘贴 / 重命名 / 删除
			new("Delete", 1, btn, sep),
			new("Rename", 1, btn, sep),
			new("Paste", 1, split + 2.0, sep),
			new("Copy", 1, split + 2.0, sep),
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
		CopySplitContainer.Visibility = Vis("Copy");
		PasteButtonsPanel.Visibility = Vis("Paste");
		RenameSelectionButton.Visibility = Vis("Rename");
		DeleteSelectionButton.Visibility = Vis("Delete");
		CommandBarEditSep.Visibility = (CutSelectionButton.Visibility == Visibility.Visible
			|| CopySplitContainer.Visibility == Visibility.Visible
			|| PasteButtonsPanel.Visibility == Visibility.Visible
			|| RenameSelectionButton.Visibility == Visibility.Visible
			|| DeleteSelectionButton.Visibility == Visibility.Visible)
			? Visibility.Visible
			: Visibility.Collapsed;

		TerminalSplitContainer.Visibility = Vis("Terminal");
		QuickAccessPinToolbarButton.Visibility = Vis("QuickAccessPin");
		PropertiesToolbarButton.Visibility = Vis("Properties");
		CommandBarPathSep.Visibility = (TerminalSplitContainer.Visibility == Visibility.Visible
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

		CommandBarOverflowButton.Visibility = plan.ShowOverflowButton ? Visibility.Visible : Visibility.Collapsed;

		// 极窄工作区顶栏（例如 480px 最小窗 + 左侧树开启 + 命令栏仅位于右侧工作区顶部时可用宽度约 224px）：
		// 优先保住 [新建] [»] 与右侧 [左侧树开关] [预览开关] [设置/更多]，避免右侧开关被挤出窗口外
		bool ultraCompactBar = availableWidth > 0.0 && availableWidth < 368.0;
		Visibility ultraVis = ultraCompactBar ? Visibility.Collapsed : Visibility.Visible;
		CommandBarUndoSep?.Visibility = ultraVis;
		UndoSplitContainer?.Visibility = ultraVis;
		RedoSplitContainer?.Visibility = ultraVis;
		ViewOptionsToolbarButton?.Visibility = ultraVis;
		FolderViewRulesDropdownButton?.Visibility = ultraVis;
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
			? AppStrings.Shortcut_Title_NavQuickJumpPalette
			: LocalizationManager.FormatText(AppStrings.Toolbar_Tooltip_QuickJumpWithShortcutFormat, qjShortcut);
	}

	internal static (string Header, string InputGestureText) ResolveRenameOverflowMenuLabel(int selectedCount) =>
		selectedCount > 1
			? (AppStrings.Menu_BatchRenameEllipsis, KeyboardShortcutService.Instance.GetPrimaryDisplayText(ShortcutActionIds.FileBatchRename))
			: (AppStrings.Shortcut_Title_FileRename, KeyboardShortcutService.Instance.GetPrimaryDisplayText(ShortcutActionIds.FileRename));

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
				MenuItem item = CreateMenuItem(AppStrings.Common_Cut, GetShortcutGesture(ShortcutActionIds.FileCut), IconNameEnum.Cut_Regular, () => viewModel.CutSelectionCommand.Execute(null));
				item.IsEnabled = viewModel.CutSelectionCommand.CanExecute(null);
				_ = menu.Items.Add(item);
			}
			if (Has("Copy")) {
				MenuItem item = CreateMenuItem(AppStrings.Common_Copy, GetShortcutGesture(ShortcutActionIds.FileCopy), IconNameEnum.Copy_Regular, () => viewModel.CopySelectionCommand.Execute(null));
				item.IsEnabled = viewModel.CopySelectionCommand.CanExecute(null);
				_ = menu.Items.Add(item);
				_ = menu.Items.Add(BuildSubmenuFromContextMenu(
					AppStrings.Toolbar_Tooltip_CopyPath,
					IconNameEnum.Copy_Regular,
					ExplorerContextMenuBuilder.BuildTopToolbarCopyPathMenu(CommandBarOverflowButton, viewModel),
					viewModel.CanCopyCommandBarPath
				));
			}
			if (Has("Paste")) {
				MenuItem pasteItem = CreateMenuItem(AppStrings.Common_Paste, GetShortcutGesture(ShortcutActionIds.FilePaste), IconNameEnum.ClipboardPaste_Regular, () => viewModel.PasteCommandBarCommand.Execute(null));
				pasteItem.IsEnabled = viewModel.PasteCommandBarCommand.CanExecute(null);
				_ = menu.Items.Add(pasteItem);
				_ = menu.Items.Add(CreateMenuItem(
					AppStrings.Toolbar_Menu_ViewClipboard,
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
				MenuItem item = CreateMenuItem(AppStrings.Shortcut_Title_FileDelete, GetShortcutGesture(ShortcutActionIds.FileDelete), IconNameEnum.Delete_Regular, () => viewModel.DeleteSelectionCommand.Execute(null));
				item.IsEnabled = viewModel.DeleteSelectionCommand.CanExecute(null);
				_ = menu.Items.Add(item);
			}
			addedAnyGroup = true;
		}

		// 2. 终端、固定与属性组
		if (Has("Terminal") || Has("QuickAccessPin") || Has("Properties")) {
			AppendGroupSeparatorIfNeeded();
			if (Has("Terminal")) {
				_ = menu.Items.Add(BuildSubmenuFromContextMenu(
					AppStrings.Toolbar_Menu_Terminal,
					IconNameEnum.WindowConsole_Regular,
					ExplorerContextMenuBuilder.BuildTopToolbarTerminalMenu(CommandBarOverflowButton, viewModel),
					viewModel.CanOpenCommandBarTerminal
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
					AppStrings.Toolbar_Menu_Properties,
					GetShortcutGesture(ShortcutActionIds.FileProperties),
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
					AppStrings.Toolbar_Tooltip_Selection,
					IconNameEnum.SelectAllOn_Regular,
					ExplorerContextMenuBuilder.BuildTopToolbarSelectionMenu(CommandBarOverflowButton, viewModel),
					viewModel.HasCurrentEntries
				));
			}
			if (Has("Analysis")) {
				_ = menu.Items.Add(BuildSubmenuFromContextMenu(
					AppStrings.Toolbar_Tooltip_AnalysisDiagnostics,
					IconNameEnum.DataPie_Regular,
					ExplorerContextMenuBuilder.BuildTopToolbarAnalysisMenu(CommandBarOverflowButton, viewModel)
				));
			}
			if (Has("DevAndEditTools")) {
				MenuItem toolsSub = new() {
					Header = new TextBlock { Text = AppStrings.Toolbar_Tooltip_Tools, FontSize = 12.0 },
					Icon = new IconView { Icon = IconNameEnum.Apps_Regular, FontSize = 16.0 },
				};
				PopulateDevAndEditToolsMenuItems(toolsSub.Items);
				_ = menu.Items.Add(toolsSub);
			}
			if (Has("LocateInTree")) {
				MenuItem item = CreateMenuItem(
					AppStrings.Shortcut_Title_NavLocateInTree,
					GetShortcutGesture(ShortcutActionIds.NavLocateInTree),
					IconNameEnum.MyLocation_Regular,
					() => viewModel.LocateInTreeCommand.Execute(null)
				);
				item.IsEnabled = viewModel.LocateInTreeCommand.CanExecute(null);
				_ = menu.Items.Add(item);
			}
			if (Has("OpenInExplorer")) {
				MenuItem item = CreateMenuItem(
					AppStrings.Toolbar_Tooltip_OpenInExplorer,
					GetShortcutGesture(ShortcutActionIds.FileRevealInExplorer),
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

		// 5. 右侧排序 / 分组（极窄窗时才溢出）
		if (Has("SortBy") || Has("GroupBy")) {
			AppendGroupSeparatorIfNeeded();
			if (Has("SortBy")) {
				_ = menu.Items.Add(BuildSubmenuFromContextMenu(
					AppStrings.Toolbar_Tooltip_SortBy,
					IconNameEnum.ArrowSort_Regular,
					ExplorerContextMenuBuilder.BuildTopToolbarSortMenu(CommandBarOverflowButton, viewModel)
				));
			}
			if (Has("GroupBy")) {
				_ = menu.Items.Add(BuildSubmenuFromContextMenu(
					AppStrings.Toolbar_Tooltip_GroupBy,
					IconNameEnum.GroupList_Regular,
					ExplorerContextMenuBuilder.BuildTopToolbarGroupMenu(CommandBarOverflowButton, viewModel)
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

		bool effectiveOpen = isOpen && viewModel.HasActiveTab && !viewModel.IsFullCanvasWorkbenchTab;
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
				Text = AppStrings.Toolbar_Menu_DockRight,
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
				Text = AppStrings.Toolbar_Menu_DockBottom,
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

}
