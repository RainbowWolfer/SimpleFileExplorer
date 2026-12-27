using RW.Common.WPF.Helpers;
using RW.Icons;
using SimpleFileExplorer.Controls;
using SimpleFileExplorer.Framework.Controls;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace SimpleFileExplorer.Views;

public partial class MainWindow : WindowBase {
	private const double TabDragThresholdDip = 12.0;

	private readonly MainWindowViewModel viewModel;
	private ExplorerTabViewModel? draggingTab;
	private Border? draggingTabBorder;
	private Point tabMouseDownInStrip;
	private bool isTabDragging;
	private DispatcherTimer? tabDragHoverSwitchTimer;
	private ExplorerTabViewModel? pendingDragSwitchTab;
	private Border? highlightedDropTabBorder;
	private double rememberedPreviewPaneWidth = 360.0;
	private double rememberedPreviewPaneHeight = 240.0;
	private PreviewPaneDockPosition appliedPreviewDockPosition = PreviewPaneDockPosition.Right;
	private bool isPreviewLayoutInitialized;

	public MainWindow() : this(new MainWindowViewModel(), restoreWindowPlacement: false) {
	}

	internal MainWindow(MainWindowViewModel viewModel, bool restoreWindowPlacement) {
		this.viewModel = viewModel;
		InitializeComponent();
		DataContext = viewModel;

		if (restoreWindowPlacement) {
			ApplySavedWindowPlacement();
		}

		this.viewModel.QueryCurrentScrollOffsets = () => this.viewModel.IsThisPcSpecialView
			? FileThisPcView.GetScrollOffsets()
			: (this.viewModel.IsThumbnailsView
				? FileThumbnailsView.GetScrollOffsets()
				: FileDetailsView.GetScrollOffsets());
		this.viewModel.QueryOwnerHwnd = () => new WindowInteropHelper(this).Handle;
		this.viewModel.QueryIsUserInteracting = () => RenameOverlay.IsEditing
			|| FileDetailsView.IsPointerInteracting
			|| FileThumbnailsView.IsPointerInteracting
			|| FileThisPcView.IsPointerInteracting;
		this.viewModel.ApplyScrollOffsetsRequested += (h, v) => {
			if (this.viewModel.IsThisPcSpecialView) {
				FileThisPcView.SetScrollOffsets(h, v);
			} else if (this.viewModel.IsThumbnailsView) {
				FileThumbnailsView.SetScrollOffsets(h, v);
			} else {
				FileDetailsView.SetScrollOffsets(h, v);
			}
		};
		this.viewModel.ScrollRowIntoViewRequested += idx => {
			if (this.viewModel.IsThisPcSpecialView) {
				FileThisPcView.ScrollRowIntoView(idx);
			} else if (this.viewModel.IsThumbnailsView) {
				FileThumbnailsView.ScrollRowIntoView(idx);
			} else {
				FileDetailsView.ScrollRowIntoView(idx);
			}
		};
		this.viewModel.RequestInlineRenameForPath += BeginInlineRenameForFullPath;
		this.viewModel.CancelInlineRenameRequested += () => RenameOverlay.CancelEdit(returnFocusToList: false);
		this.viewModel.ActiveTabIndexChanged += ScrollTabIndexIntoView;
		this.viewModel.PreviewPaneOpenStateChanged += ApplyPreviewPaneLayout;
		this.viewModel.PreviewPaneLayoutChanged += () => ApplyPreviewPaneLayout(this.viewModel.IsPreviewPaneOpen);
		this.viewModel.ActiveViewModeChanged += mode => {
			this.viewModel.UpdateTypeAheadStatus(string.Empty, hasMatch: false);
			_ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => {
				if (mode is ExplorerViewMode.ThisPcContentBars or ExplorerViewMode.ThisPcTiles) {
					_ = FileThisPcView.Focus();
				} else if (mode == ExplorerViewMode.Thumbnails) {
					_ = FileThumbnailsView.Focus();
				} else {
					_ = FileDetailsView.Focus();
				}
			});
		};
		ApplyPreviewPaneLayout(this.viewModel.IsPreviewPaneOpen);
		Loaded += (_, _) => {
			if (this.viewModel.ActiveTab is not null) {
				int idx = this.viewModel.Tabs.IndexOf(this.viewModel.ActiveTab);
				if (idx >= 0) {
					ScrollTabIndexIntoView(idx);
				}
			}
			if (!AddressBar.IsEditing && !RenameOverlay.IsEditing) {
				_ = ActiveItemsView.Focus();
			}
		};

		FolderTreeView.NavigateRequested += loc => _ = this.viewModel.NavigateActiveTabAsync(loc, recordHistory: true, selectChildFullPath: null, syncTree: false);
		FolderTreeView.OpenInNewTabRequested += loc => _ = this.viewModel.OpenNewTab(loc, activate: true);
		FolderTreeView.FilesDropped += ScheduleIncomingFileDrop;
		FolderTreeView.NodeContextMenuRequested += OnTreeNodeContextMenuRequested;
		FolderTreeView.TypeAheadStateChanged += this.viewModel.UpdateTypeAheadStatus;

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
		FileThumbnailsView.TypeAheadStateChanged += this.viewModel.UpdateTypeAheadStatus;
		FileThumbnailsView.DragOutCompleted += effect => {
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
		FileThisPcView.TypeAheadStateChanged += this.viewModel.UpdateTypeAheadStatus;

		RenameOverlay.RenameCommitted += (src, newName) => _ = this.viewModel.CommitInlineRenameAsync(src, newName);
		RenameOverlay.EditEnded += returnFocus => {
			FileDetailsView.EditingRowIndex = -1;
			FileThumbnailsView.EditingRowIndex = -1;
			if (returnFocus) {
				_ = ActiveItemsView.Focus();
			}
			this.viewModel.FlushDeferredDirectoryWatch();
		};

		AddressBar.BreadcrumbNavigateRequested += (loc, openNewTab) => {
			if (openNewTab) {
				_ = this.viewModel.OpenNewTab(loc, activate: true);
			} else {
				_ = this.viewModel.NavigateActiveTabAsync(loc, recordHistory: true, selectChildFullPath: null, syncTree: true);
			}
		};
		AddressBar.FilesDropped += ScheduleIncomingFileDrop;
		AddressBar.AddressSubmitted += raw => {
			this.viewModel.SubmitAddressInput(raw);
			_ = ActiveItemsView.Focus();
		};
		AddressBar.PathCopied += this.viewModel.NotifyPathCopied;

		FilterSearchBox.LiveFilterTextChanged += this.viewModel.ApplyLiveFilterToActiveTab;
		FilterSearchBox.RecursiveSearchSubmitted += query => _ = this.viewModel.StartRecursiveSearchInActiveTabAsync(query);
		FilterSearchBox.StopSearchRequested += this.viewModel.StopActiveSearch;
		FilterSearchBox.ClearRequested += this.viewModel.ClearFilterOrExitSearch;
		FilterSearchBox.FocusResultsListRequested += () => _ = ActiveItemsView.Focus();
		RightPreviewPane.ForwardedMediaHostKeyDown += (_, args) => MainWindow_PreviewKeyDown(this, args);
		RightPreviewPane.FocusReturnRequested += () => {
			if (!AddressBar.IsEditing && !RenameOverlay.IsEditing) {
				_ = ActiveItemsView.Focus();
			}
		};

		Closing += MainWindow_Closing;
		SizeChanged += MainWindow_SizeChanged;
		UpdateResponsiveChromeAndPanes();
	}

	private void ApplySavedWindowPlacement() {
		ExplorerSessionModel session = ExplorerSessionService.Instance.Model;

		if (session.SidebarWidth >= 168.0 && session.SidebarWidth <= 520.0) {
			SidebarColumn.Width = new GridLength(session.SidebarWidth);
		}
		if (session.PreviewPaneWidth >= 220.0 && session.PreviewPaneWidth <= 720.0) {
			rememberedPreviewPaneWidth = session.PreviewPaneWidth;
		}
		if (session.PreviewPaneHeight >= 140.0 && session.PreviewPaneHeight <= 640.0) {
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
		RightPreviewPane.DisposeMediaResources();
		// 关闭最后一个窗口前将完整几何尺寸、左树宽度、列宽及全部打开标签页落盘保存
		if (ExplorerWindowManager.Instance.WindowCount <= 1) {
			bool isMax = WindowState == WindowState.Maximized;
			Rect bounds = isMax && !RestoreBounds.IsEmpty ? RestoreBounds : new Rect(Left, Top, ActualWidth, ActualHeight);
			double previewWidthToSave = viewModel.IsPreviewPaneOpen
				&& appliedPreviewDockPosition == PreviewPaneDockPosition.Right
				&& PreviewPaneColumn.ActualWidth >= 220.0
				? PreviewPaneColumn.ActualWidth
				: rememberedPreviewPaneWidth;
			double previewHeightToSave = viewModel.IsPreviewPaneOpen
				&& appliedPreviewDockPosition == PreviewPaneDockPosition.Bottom
				&& PreviewPaneRow.ActualHeight >= 140.0
				? PreviewPaneRow.ActualHeight
				: rememberedPreviewPaneHeight;
			viewModel.SaveFullWindowSession(
				bounds.Left,
				bounds.Top,
				bounds.Width,
				bounds.Height,
				isMax,
				SidebarColumn.ActualWidth,
				previewWidthToSave,
				previewHeightToSave
			);
		}
	}

	private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e) {
		UpdateResponsiveChromeAndPanes();
	}

	private void UpdateResponsiveChromeAndPanes() {
		if (FilterBoxColumn is not null) {
			FilterBoxColumn.Width = new GridLength(ActualWidth > 0 && ActualWidth < 860.0 ? 156.0 : 220.0);
		}
		if (viewModel.IsPreviewPaneOpen && ActualWidth > 0) {
			ApplyPreviewPaneLayout(isOpen: true);
		}
	}

	private void ApplyPreviewPaneLayout(bool isOpen) {
		if (isPreviewLayoutInitialized) {
			if (appliedPreviewDockPosition == PreviewPaneDockPosition.Right && PreviewPaneColumn.ActualWidth >= 180.0) {
				rememberedPreviewPaneWidth = PreviewPaneColumn.ActualWidth;
			} else if (appliedPreviewDockPosition == PreviewPaneDockPosition.Bottom && PreviewPaneRow.ActualHeight >= 140.0) {
				rememberedPreviewPaneHeight = PreviewPaneRow.ActualHeight;
			}
		}

		PreviewPaneDockPosition dock = viewModel.PreviewPaneDockPosition;
		appliedPreviewDockPosition = dock;
		isPreviewLayoutInitialized = true;

		if (!isOpen) {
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
			PreviewSplitterRow.Height = GridLength.Auto;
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
			double sidebarW = SidebarColumn.ActualWidth > 0 ? SidebarColumn.ActualWidth : SidebarColumn.Width.Value;
			if (windowW < 860.0 && sidebarW > 180.0 && (windowW - sidebarW) < 520.0) {
				sidebarW = Math.Max(168.0, windowW - 520.0);
				SidebarColumn.Width = new GridLength(sidebarW);
			}
			double rightAreaW = Math.Max(300.0, windowW - sidebarW - 20.0);
			double maxPreview = Math.Max(180.0, Math.Min(720.0, rightAreaW - 250.0));
			double minPreview = Math.Min(220.0, maxPreview);
			double targetWidth = Math.Clamp(rememberedPreviewPaneWidth, minPreview, maxPreview);
			PreviewSplitterColumn.Width = GridLength.Auto;
			PreviewGridSplitter.Visibility = Visibility.Visible;
			PreviewPaneColumn.MinWidth = minPreview;
			PreviewPaneColumn.MaxWidth = maxPreview;
			PreviewPaneColumn.Width = new GridLength(targetWidth);
		}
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
		bool ctrl = (mods & ModifierKeys.Control) != 0;
		bool shift = (mods & ModifierKeys.Shift) != 0;
		bool alt = (mods & ModifierKeys.Alt) != 0;

		Key actualKey = e.Key == Key.System ? e.SystemKey : e.Key;

		// 切入地址栏明文编辑（任何位置均生效）
		if ((ctrl && !shift && !alt && actualKey == Key.L)
			|| (!ctrl && !shift && alt && actualKey == Key.D)
			|| (mods == ModifierKeys.None && actualKey == Key.F4)) {
			AddressBar.EnterEditMode();
			e.Handled = true;
			return;
		}

		// Alt+P 随时开关右侧内联预览面板（与 Windows 资源管理器热键一致）
		if (!ctrl && !shift && alt && actualKey == Key.P) {
			viewModel.IsPreviewPaneOpen = !viewModel.IsPreviewPaneOpen;
			e.Handled = true;
			return;
		}

		if (ctrl && !shift && !alt) {
			switch (actualKey) {
				case Key.F:
					FilterSearchBox.ActivateBox(recursiveSearchMode: true);
					e.Handled = true;
					return;
				case Key.OemComma:
					viewModel.ShowSettingsCommand.Execute(null);
					e.Handled = true;
					return;
				case Key.T:
					viewModel.NewTabCommand.Execute(null);
					e.Handled = true;
					return;
				case Key.W:
					viewModel.CloseActiveTabCommand.Execute(null);
					e.Handled = true;
					return;
				case Key.N:
					viewModel.NewWindowCommand.Execute(null);
					e.Handled = true;
					return;
				case Key.R:
					viewModel.RefreshCommand.Execute(null);
					e.Handled = true;
					return;
				case Key.Tab:
					viewModel.SwitchRelativeTab(1);
					e.Handled = true;
					return;
				case >= Key.D1 and <= Key.D9:
					viewModel.ActivateTabByNumberShortcut((actualKey - Key.D1) + 1);
					e.Handled = true;
					return;
			}
		}

		if (ctrl && shift && !alt && actualKey == Key.F) {
			FilterSearchBox.ActivateBox(recursiveSearchMode: false);
			e.Handled = true;
			return;
		}

		if (ctrl && shift && !alt && actualKey == Key.T) {
			_ = viewModel.RestoreLastClosedTab();
			e.Handled = true;
			return;
		}

		if (ctrl && shift && !alt && actualKey == Key.Tab) {
			viewModel.SwitchRelativeTab(-1);
			e.Handled = true;
			return;
		}

		if (mods == ModifierKeys.None && actualKey == Key.F5) {
			viewModel.RefreshCommand.Execute(null);
			e.Handled = true;
			return;
		}

		if (!ctrl && shift && !alt && actualKey == Key.F5) {
			_ = viewModel.CalculateAllFolderSizesInActiveTabAsync();
			e.Handled = true;
			return;
		}

		// 若当前键盘焦点在 TextBox 等输入控件中（使用 ViewHelper.FindVisualParent 兼容 ContentElement），不拦截文本编辑快捷键
		if (Keyboard.FocusedElement is DependencyObject focusedObj
			&& ViewHelper.FindVisualParent<TextBoxBase>(focusedObj) is not null) {
			return;
		}

		// ==================== M4/M6 文件操作与过滤退出快捷键（仅在非文本输入框焦点时生效） ====================
		if (mods == ModifierKeys.None && actualKey == Key.Escape) {
			if (viewModel.StopActiveBranchScan() || viewModel.StopActiveFolderSizeCalculation() || viewModel.StopActiveHashCalculation()) {
				e.Handled = true;
				return;
			}
			if (viewModel.HasActiveFilterOrSearch) {
				int activeSelCount = viewModel.IsThumbnailsView ? FileThumbnailsView.SelectedCount : FileDetailsView.SelectedCount;
				if (viewModel.IsSearchRunning) {
					viewModel.StopActiveSearch();
				} else if (activeSelCount == 0) {
					viewModel.ClearFilterOrExitSearch();
				}
			}
		}

		if (mods == ModifierKeys.None && actualKey == Key.F2) {
			viewModel.RequestRenameSelectedEntry();
			e.Handled = true;
			return;
		}

		if (mods == ModifierKeys.None && actualKey == Key.F3) {
			viewModel.IsPreviewPaneOpen = !viewModel.IsPreviewPaneOpen;
			e.Handled = true;
			return;
		}

		if (!ctrl && !alt && actualKey == Key.Delete) {
			_ = viewModel.DeleteSelectionAsync(permanent: shift);
			e.Handled = true;
			return;
		}

		if (ctrl && shift && !alt) {
			switch (actualKey) {
				case Key.N:
					_ = viewModel.CreateNewFolderInCurrentTabAsync();
					e.Handled = true;
					return;
				case Key.C:
					viewModel.CopySelectedPathsAsText();
					e.Handled = true;
					return;
				case Key.B:
					viewModel.IsDevCleanModeEnabled = !viewModel.IsDevCleanModeEnabled;
					e.Handled = true;
					return;
				case Key.S:
					viewModel.PromptSaveCurrentWorkspace();
					e.Handled = true;
					return;
				case Key.D1:
					viewModel.SetViewMode(ExplorerViewMode.Details);
					e.Handled = true;
					return;
				case Key.D2:
					viewModel.SetViewMode(ExplorerViewMode.Thumbnails);
					e.Handled = true;
					return;
				case Key.H:
					_ = viewModel.CalculateAllFileHashesInActiveTabAsync();
					e.Handled = true;
					return;
				case Key.D:
					viewModel.ShowStorageAnalysis(null, Views.Dialogs.StorageAnalysisInitialTab.SpaceBreakdown);
					e.Handled = true;
					return;
				case Key.V:
					viewModel.SaveCurrentViewAsFolderRule();
					e.Handled = true;
					return;
			}
		}

		if (ctrl && !shift && !alt) {
			switch (actualKey) {
				case Key.C:
					viewModel.CopySelectionToClipboard();
					e.Handled = true;
					return;
				case Key.X:
					viewModel.CutSelectionToClipboard();
					e.Handled = true;
					return;
				case Key.V:
					_ = viewModel.PasteOrSmartJumpFromClipboardAsync();
					e.Handled = true;
					return;
				case Key.Z:
					_ = viewModel.UndoLastFileOperationAsync();
					e.Handled = true;
					return;
				case Key.Y:
					_ = viewModel.RedoLastFileOperationAsync();
					e.Handled = true;
					return;
				case Key.M:
					_ = viewModel.ShowBatchRenameForSelectionAsync();
					e.Handled = true;
					return;
				case Key.B:
					if (viewModel.ToggleBranchViewCommand.CanExecute(null)) {
						viewModel.ToggleBranchViewCommand.Execute(null);
					}
					e.Handled = true;
					return;
			}
		}

		if (!ctrl && !shift && alt) {
			switch (actualKey) {
				case Key.D4:
				case Key.NumPad4:
					if (viewModel.ToggleBranchViewCommand.CanExecute(null)) {
						viewModel.ToggleBranchViewCommand.Execute(null);
					}
					e.Handled = true;
					return;
				case Key.Enter:
					viewModel.ShowPropertiesForSelectedOrCurrent();
					e.Handled = true;
					return;
				case Key.Left:
					if (viewModel.CanGoBack) {
						viewModel.GoBack();
					}
					e.Handled = true;
					return;
				case Key.Right:
					if (viewModel.CanGoForward) {
						viewModel.GoForward();
					}
					e.Handled = true;
					return;
				case Key.Up:
					if (viewModel.CanGoUp) {
						viewModel.GoUp();
					}
					e.Handled = true;
					return;
			}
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
		if (e.Delta != 0 && TabStripScroller.ScrollableWidth > 0) {
			TabStripScroller.ScrollToHorizontalOffset(TabStripScroller.HorizontalOffset - (e.Delta * 0.45));
			e.Handled = true;
		}
	}

	private void TabCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
		if (sender is not Border { Tag: ExplorerTabViewModel tab } border) {
			return;
		}

		// 若点在标签右侧关闭 Button 上，交由关闭命令自身响应
		if (e.OriginalSource is DependencyObject src && ViewHelper.FindVisualParent<Button>(src) is not null) {
			return;
		}

		viewModel.ActivateTab(tab);

		draggingTab = tab;
		draggingTabBorder = border;
		isTabDragging = false;
		tabMouseDownInStrip = e.GetPosition(TabsItemsControl);
		_ = border.CaptureMouse();
		e.Handled = true;
	}

	private void TabCard_MouseMove(object sender, MouseEventArgs e) {
		if (draggingTab is null || draggingTabBorder is null || e.LeftButton != MouseButtonState.Pressed) {
			return;
		}

		Point curPos = e.GetPosition(TabsItemsControl);
		if (!isTabDragging) {
			if (Math.Abs(curPos.X - tabMouseDownInStrip.X) < TabDragThresholdDip) {
				return;
			}
			isTabDragging = true;
		}

		int fromIndex = viewModel.Tabs.IndexOf(draggingTab);
		if (fromIndex < 0) {
			return;
		}

		for (int i = 0; i < viewModel.Tabs.Count; i++) {
			if (i == fromIndex) {
				continue;
			}
			if (TabsItemsControl.ItemContainerGenerator.ContainerFromIndex(i) is FrameworkElement container
				&& container.ActualWidth > 0) {
				Point containerLeft = container.TranslatePoint(new Point(0, 0), TabsItemsControl);
				double midX = containerLeft.X + (container.ActualWidth * 0.5);
				if ((fromIndex < i && curPos.X > midX) || (fromIndex > i && curPos.X < midX)) {
					viewModel.ReorderTab(fromIndex, i);
					break;
				}
			}
		}
	}

	private void TabCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
		if (draggingTabBorder is not null && draggingTabBorder.IsMouseCaptured) {
			draggingTabBorder.ReleaseMouseCapture();
		}
		draggingTab = null;
		draggingTabBorder = null;
		isTabDragging = false;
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

		ContextMenu menu = new() {
			PlacementTarget = border,
			Placement = PlacementMode.Bottom,
		};

		_ = menu.Items.Add(CreateMenuItem("新建标签页", "Ctrl+T", IconNameEnum.Add_Regular, () => viewModel.NewTabCommand.Execute(null)));
		MenuItem restoreClosedItem = CreateMenuItem(
			viewModel.NextClosedTabTitle is { Length: > 0 } lastClosed
				? $"恢复关闭的标签页 ({lastClosed})"
				: "恢复关闭的标签页",
			"Ctrl+Shift+T",
			IconNameEnum.ArrowCounterclockwise_Regular,
			() => _ = viewModel.RestoreLastClosedTab()
		);
		restoreClosedItem.IsEnabled = viewModel.CanRestoreClosedTab;
		_ = menu.Items.Add(restoreClosedItem);
		_ = menu.Items.Add(CreateMenuItem("复制标签页", null, IconNameEnum.Copy_Regular, () => viewModel.DuplicateTab(tab)));
		_ = menu.Items.Add(CreateMenuItem(
			tab.IsLocked ? "解锁标签页" : "锁定标签页（防误关）",
			null,
			tab.IsLocked ? IconNameEnum.LockOpen_Regular : IconNameEnum.LockClosed_Regular,
			() => viewModel.ToggleTabLock(tab)
		));
		_ = menu.Items.Add(CreateMenuItem("移至新窗口", null, IconNameEnum.WindowNew_Regular, () => viewModel.MoveTabToNewWindow(tab)));

		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateMenuItem("复制完整路径", null, IconNameEnum.Copy_Regular, () => {
			try {
				Clipboard.SetDataObject(tab.AddressText, copy: true);
				viewModel.NotifyPathCopied(tab.AddressText);
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}));

		_ = menu.Items.Add(new Separator());
		MenuItem closeSelf = CreateMenuItem("关闭标签页", "Ctrl+W", IconNameEnum.Dismiss_Regular, () => viewModel.CloseTab(tab));
		closeSelf.IsEnabled = !tab.IsLocked;
		_ = menu.Items.Add(closeSelf);

		MenuItem closeOthers = CreateMenuItem("关闭其他标签页", null, null, () => viewModel.CloseOtherTabs(tab));
		closeOthers.IsEnabled = viewModel.Tabs.Count > 1;
		_ = menu.Items.Add(closeOthers);

		int idx = viewModel.Tabs.IndexOf(tab);
		MenuItem closeRight = CreateMenuItem("关闭右侧标签页", null, null, () => viewModel.CloseTabsToRight(tab));
		closeRight.IsEnabled = idx >= 0 && idx < viewModel.Tabs.Count - 1;
		_ = menu.Items.Add(closeRight);

		menu.IsOpen = true;
		e.Handled = true;
	}

	private void AllTabsDropdownButton_Click(object sender, RoutedEventArgs e) {
		ContextMenu menu = new() {
			PlacementTarget = AllTabsDropdownButton,
			Placement = PlacementMode.Bottom,
		};

		foreach (ExplorerTabViewModel tab in viewModel.Tabs) {
			ExplorerTabViewModel captured = tab;
			MenuItem item = new() {
				Header = new TextBlock {
					Text = captured.Title,
					FontSize = 12.0,
					FontWeight = captured.IsActive ? FontWeights.SemiBold : FontWeights.Normal,
				},
				InputGestureText = captured.IsLocked ? "已锁定" : string.Empty,
				Icon = new IconView {
					Icon = captured.IsActive ? IconNameEnum.Checkmark_Regular : captured.TabIcon,
					FontSize = 16.0,
				},
				ToolTip = captured.AddressText,
			};
			item.Click += (_, _) => viewModel.ActivateTab(captured);
			_ = menu.Items.Add(item);
		}

		if (viewModel.CanRestoreClosedTab) {
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(CreateMenuItem(
				viewModel.NextClosedTabTitle is { Length: > 0 } closedTitle
					? $"恢复关闭的标签页 ({closedTitle})"
					: "恢复关闭的标签页",
				"Ctrl+Shift+T",
				IconNameEnum.ArrowCounterclockwise_Regular,
				() => _ = viewModel.RestoreLastClosedTab()
			));
		}

		menu.IsOpen = true;
	}

	private void MoreToolbarButton_Click(object sender, RoutedEventArgs e) {
		ContextMenu menu = new() {
			PlacementTarget = MoreToolbarButton,
			Placement = PlacementMode.Bottom,
		};

		MenuItem workspacesSub = new() {
			Header = new TextBlock { Text = "标签组工作区快照", FontSize = 12.0 },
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

		MenuItem devCleanItem = CreateMenuItem(
			"开发者清爽模式（隐藏构建噪音）",
			"Ctrl+Shift+B",
			viewModel.IsDevCleanModeEnabled ? IconNameEnum.Checkmark_Regular : IconNameEnum.Broom_Regular,
			() => viewModel.ToggleDevCleanModeCommand.Execute(null)
		);
		_ = menu.Items.Add(devCleanItem);

		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateMenuItem(
			"空间占用下钻与重复文件查杀...",
			"Ctrl+Shift+D",
			IconNameEnum.DataPie_Regular,
			() => viewModel.OpenStorageAnalysisCommand.Execute(null)
		));
		_ = menu.Items.Add(CreateMenuItem(
			"新建窗口",
			"Ctrl+N",
			IconNameEnum.WindowNew_Regular,
			() => viewModel.NewWindowCommand.Execute(null)
		));

		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateMenuItem(
			$"切换主题（当前：{viewModel.CurrentThemeLabel}）",
			null,
			IconNameEnum.DarkTheme_Regular,
			() => viewModel.CycleThemeCommand.Execute(null)
		));
		_ = menu.Items.Add(CreateMenuItem(
			"关于 Simple File Explorer...",
			null,
			IconNameEnum.Info_Regular,
			() => viewModel.ShowAboutCommand.Execute(null)
		));

		menu.IsOpen = true;
	}

	private void PopulateWorkspacesMenuItems(ItemCollection items) {
		_ = items.Add(CreateMenuItem(
			"保存当前标签组为工作区...",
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
				Header = new TextBlock { Text = "更新或删除工作区", FontSize = 12.0 },
			};
			foreach (TabWorkspaceSnapshotModel ws in savedList) {
				TabWorkspaceSnapshotModel captured = ws;
				_ = manageMenu.Items.Add(CreateMenuItem(
					$"用当前标签覆盖“{captured.Name}”",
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

	private void DevAndEditToolsButton_Click(object sender, RoutedEventArgs e) {
		ContextMenu menu = new() {
			PlacementTarget = DevAndEditToolsButton,
			Placement = PlacementMode.Bottom,
		};

		MenuItem undoItem = CreateMenuItem(
			viewModel.UndoOperationTooltip,
			"Ctrl+Z",
			IconNameEnum.ArrowUndo_Regular,
			() => viewModel.UndoFileOperationCommand.Execute(null)
		);
		undoItem.IsEnabled = viewModel.CanUndoFileOperation;
		_ = menu.Items.Add(undoItem);

		MenuItem redoItem = CreateMenuItem(
			viewModel.RedoOperationTooltip,
			"Ctrl+Y",
			IconNameEnum.ArrowRedo_Regular,
			() => viewModel.RedoFileOperationCommand.Execute(null)
		);
		redoItem.IsEnabled = viewModel.CanRedoFileOperation;
		_ = menu.Items.Add(redoItem);

		_ = menu.Items.Add(new Separator());

		MenuItem slnItem = CreateMenuItem(
			"用 Visual Studio 打开解决方案",
			null,
			IconNameEnum.CodeBlock_Regular,
			() => viewModel.OpenNearestSolutionCommand.Execute(null)
		);
		slnItem.IsEnabled = viewModel.OpenNearestSolutionCommand.CanExecute(null);
		slnItem.ToolTip = viewModel.OpenSolutionTooltip;
		_ = menu.Items.Add(slnItem);

		MenuItem vsCodeItem = CreateMenuItem(
			"用 VS Code 打开当前目录",
			null,
			IconNameEnum.Code_Regular,
			() => viewModel.OpenInVsCodeCommand.Execute(null)
		);
		vsCodeItem.IsEnabled = viewModel.OpenInVsCodeCommand.CanExecute(null);
		_ = menu.Items.Add(vsCodeItem);

		_ = menu.Items.Add(new Separator());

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
				_ = menu.Items.Add(runItem);
			}
			_ = menu.Items.Add(new Separator());
		}

		_ = menu.Items.Add(CreateMenuItem(
			"添加快捷外部工具...",
			null,
			IconNameEnum.Add_Regular,
			() => viewModel.PromptAddOrEditCustomQuickTool(existing: null)
		));

		if (tools.Count > 0) {
			MenuItem manageSub = new() {
				Header = new TextBlock { Text = "编辑或移除工具", FontSize = 12.0 },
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
			_ = menu.Items.Add(manageSub);
		}

		menu.IsOpen = true;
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
			MenuItem item = CreateMenuItem(entry.Location.AddressText, null, ExplorerTabViewModel.ResolveLocationIcon(entry.Location), () => {
				viewModel.JumpBackToHistoryIndex(targetIndex);
			});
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
			MenuItem item = CreateMenuItem(entry.Location.AddressText, null, ExplorerTabViewModel.ResolveLocationIcon(entry.Location), () => {
				viewModel.JumpForwardToHistoryIndex(targetIndex);
			});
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
		: (viewModel.IsThumbnailsView ? FileThumbnailsView : FileDetailsView);

	private void BeginInlineRenameForFullPath(string targetFullPath) {
		if (string.IsNullOrEmpty(targetFullPath)) {
			return;
		}

		bool isThumbs = viewModel.IsThumbnailsView;
		FileEntry[] entries = isThumbs ? FileThumbnailsView.Entries : FileDetailsView.Entries;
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
		} else {
			FileDetailsView.SelectionModel?.SelectSingle(rowIdx);
			FileDetailsView.ScrollRowIntoView(rowIdx);
		}

		_ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => {
			bool latestIsThumbs = viewModel.IsThumbnailsView;
			FileEntry[] latest = latestIsThumbs ? FileThumbnailsView.Entries : FileDetailsView.Entries;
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
			PlacementTarget = NewItemDropdownButton,
			Placement = PlacementMode.Bottom,
		};

		_ = menu.Items.Add(CreateMenuItem("文件夹", "Ctrl+Shift+N", IconNameEnum.FolderAdd_Regular, () => _ = viewModel.CreateNewFolderInCurrentTabAsync()));
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateMenuItem("文本文档 (.txt)", null, IconNameEnum.DocumentText_Regular, () => _ = viewModel.CreateNewFileInCurrentTabAsync("新建文本文档.txt")));
		_ = menu.Items.Add(CreateMenuItem("Markdown 文档 (.md)", null, IconNameEnum.Notebook_Regular, () => _ = viewModel.CreateNewFileInCurrentTabAsync("新建笔记.md")));
		_ = menu.Items.Add(CreateMenuItem("JSON 配置文件 (.json)", null, IconNameEnum.Braces_Regular, () => _ = viewModel.CreateNewFileInCurrentTabAsync("新建配置.json")));
		_ = menu.Items.Add(CreateMenuItem("PowerShell 脚本 (.ps1)", null, IconNameEnum.WindowConsole_Regular, () => _ = viewModel.CreateNewFileInCurrentTabAsync("新建脚本.ps1")));
		_ = menu.Items.Add(CreateMenuItem("批处理脚本 (.bat)", null, IconNameEnum.WindowConsole_Regular, () => _ = viewModel.CreateNewFileInCurrentTabAsync("新建批处理.bat")));

		menu.IsOpen = true;
	}

	private void ScheduleIncomingFileDrop(FileDropRequest request) {
		// 严禁在 OLE OnDrop 同步栈帧中弹窗或跑耗时 IO，否则会冻住拖拽来源进程（如系统桌面/微信）
		_ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () => {
			_ = viewModel.ExecuteFileDropAsync(request);
		});
	}

	private void TabCard_DragEnter(object sender, DragEventArgs e) {
		EvaluateTabCardIncomingDrag(sender as Border, e);
	}

	private void TabCard_DragOver(object sender, DragEventArgs e) {
		EvaluateTabCardIncomingDrag(sender as Border, e);
	}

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

	private void ScrollTabIndexIntoView(int tabIndex) {
		_ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => {
			if ((uint)tabIndex < (uint)viewModel.Tabs.Count
				&& TabsItemsControl.ItemContainerGenerator.ContainerFromIndex(tabIndex) is FrameworkElement container) {
				container.BringIntoView();
			}
		});
	}

	private void OnDetailsContextMenuRequested(DetailsContextMenuRequest request) {
		RenameOverlay.CancelEdit(returnFocusToList: false);

		if (request.PreferNativeShellMenu) {
			if (request.IsBlankArea) {
				if (!string.IsNullOrEmpty(viewModel.CurrentLocalDirectoryPath)) {
					viewModel.ShowNativeShellMenu(
						[viewModel.CurrentLocalDirectoryPath],
						request.ScreenPixelPoint,
						isFolderBackground: true,
						includeExtendedVerbs: true
					);
					return;
				}
			} else if (viewModel.ActiveTab is not null) {
				List<FileEntry> selected = viewModel.ActiveTab.SelectionModel.GetSelectedEntries(viewModel.ActiveTab.Entries);
				List<string> paths = new(selected.Count);
				foreach (FileEntry entry in selected) {
					if (!string.IsNullOrWhiteSpace(entry.FullPath)) {
						paths.Add(entry.FullPath);
					}
				}
				if (paths.Count > 0) {
					viewModel.ShowNativeShellMenu(
						paths,
						request.ScreenPixelPoint,
						isFolderBackground: false,
						includeExtendedVerbs: true
					);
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
			&& request.Node.Location.Kind == LocationKind.LocalPath
			&& !string.IsNullOrEmpty(request.Node.Location.Path)) {
			viewModel.ShowNativeShellMenu(
				[request.Node.Location.Path],
				request.ScreenPixelPoint,
				isFolderBackground: false,
				includeExtendedVerbs: true
			);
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
