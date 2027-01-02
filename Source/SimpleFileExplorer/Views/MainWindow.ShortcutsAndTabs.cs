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
	#region 全局键盘快捷键与鼠标侧键路由（严格隔离输入框焦点）

	internal static Key ResolveActualKey(KeyEventArgs e) => e.Key switch {
		Key.System => e.SystemKey,
		Key.ImeProcessed => e.ImeProcessedKey,
		Key.DeadCharProcessed => e.DeadCharProcessedKey,
		_ => e.Key,
	};

	private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e) {
		ModifierKeys mods = Keyboard.Modifiers;
		Key actualKey = ResolveActualKey(e);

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
		AppLogger.Trace(AppLogCategory.UiAndInput, $"Triggered shortcut action: {actionId}");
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
				_ = viewModel.CreateNewFileInCurrentTabAsync(AppStrings.FileOp_CreateFileDefaultName);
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
		public Visibility CloseButtonVisibility => Tab.CloseButtonVisibility;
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

	private bool isTabStripWindowDragPending;
	private Point tabStripWindowDragStart;

	private static bool IsTabStripBlankArea(DependencyObject? originalSource) =>
		ViewHelper.FindVisualParent<ButtonBase>(originalSource) is null
		&& ViewHelper.FindVisualParent<TabHeaderMotionHost>(originalSource) is null
		&& ViewHelper.FindVisualParent<Popup>(originalSource) is null;

	private void TabStripRootGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
		if (e.Handled || !IsTabStripBlankArea(e.OriginalSource as DependencyObject)) {
			return;
		}

		if (e.ClickCount == 2) {
			isTabStripWindowDragPending = false;
			if (TabStripRootGrid.IsMouseCaptured) {
				TabStripRootGrid.ReleaseMouseCapture();
			}
			viewModel.NewTabCommand.Execute(null);
			e.Handled = true;
			return;
		}

		isTabStripWindowDragPending = true;
		tabStripWindowDragStart = e.GetPosition(this);
		_ = TabStripRootGrid.CaptureMouse();
		e.Handled = true;
	}

	private void TabStripRootGrid_MouseMove(object sender, MouseEventArgs e) {
		if (!isTabStripWindowDragPending) {
			return;
		}

		if (e.LeftButton != MouseButtonState.Pressed) {
			isTabStripWindowDragPending = false;
			if (TabStripRootGrid.IsMouseCaptured) {
				TabStripRootGrid.ReleaseMouseCapture();
			}
			return;
		}

		Point current = e.GetPosition(this);
		if (Math.Abs(current.X - tabStripWindowDragStart.X) < 4.0
			&& Math.Abs(current.Y - tabStripWindowDragStart.Y) < 4.0) {
			return;
		}

		isTabStripWindowDragPending = false;
		if (TabStripRootGrid.IsMouseCaptured) {
			TabStripRootGrid.ReleaseMouseCapture();
		}
		e.Handled = true;
		BeginNativeWindowCaptionDrag();
	}

	private void TabStripRootGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
		if (!isTabStripWindowDragPending) {
			return;
		}
		isTabStripWindowDragPending = false;
		if (TabStripRootGrid.IsMouseCaptured) {
			TabStripRootGrid.ReleaseMouseCapture();
		}
		e.Handled = true;
	}

	private void TabStripRootGrid_LostMouseCapture(object sender, MouseEventArgs e) =>
		isTabStripWindowDragPending = false;

	private void TabStripRootGrid_MouseUp(object sender, MouseButtonEventArgs e) {
		if (e.Handled || e.ChangedButton != MouseButton.Middle || !IsTabStripBlankArea(e.OriginalSource as DependencyObject)) {
			return;
		}
		viewModel.NewTabCommand.Execute(null);
		e.Handled = true;
	}

	private void TabStripRootGrid_MouseRightButtonUp(object sender, MouseButtonEventArgs e) {
		if (e.Handled || !IsTabStripBlankArea(e.OriginalSource as DependencyObject)) {
			return;
		}
		e.Handled = true;
		ContextMenu menu = ExplorerContextMenuBuilder.BuildTabStripBlankContextMenu(TabStripRootGrid, viewModel);
		menu.IsOpen = true;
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
		Key actualKey = ResolveActualKey(e);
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
				? LocalizationManager.FormatText(AppStrings.Tab_RestoreClosedNamedFormat, closedTitle)
				: AppStrings.Shortcut_Title_TabRestoreClosed;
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
		Key actualKey = ResolveActualKey(e);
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
				if (!isWindowClosing) {
					RefreshTabQuickSwitcherList();
				}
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
				if (!isWindowClosing) {
					RefreshTabQuickSwitcherList();
				}
			}
			e.Handled = true;
		}
	}

	private void TabQuickSwitchCloseRow_Click(object sender, RoutedEventArgs e) {
		if (sender is Button { Tag: ExplorerTabViewModel tab } && !tab.IsLocked) {
			viewModel.CloseTab(tab);
			if (!isWindowClosing) {
				RefreshTabQuickSwitcherList();
			}
		}
		e.Handled = true;
	}

	private void TabQuickRestoreClosed_Click(object sender, RoutedEventArgs e) {
		TabQuickSwitcherPopup.IsOpen = false;
		_ = viewModel.RestoreLastClosedTab();
	}

	private void TabQuickSwitcherPopup_Closed(object? sender, EventArgs e) => FocusActiveItemsViewIfAppropriate(forceEvenIfTreeFocused: true);

	#endregion
}
