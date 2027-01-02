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
	#region M4 原位重命名锚定、新建文件模板菜单、标签栏 OLE 拖拽与二次确认

	private FrameworkElement ActiveItemsView => viewModel.IsThisPcSpecialView
		? FileThisPcView
		: (viewModel.IsThumbnailsView
			? FileThumbnailsView
			: (viewModel.IsWaterfallView ? FileWaterfallView : FileDetailsView));

	private void FocusActiveItemsViewIfAppropriate(bool forceEvenIfTreeFocused) {
		if (!viewModel.HasActiveTab) {
			return;
		}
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
