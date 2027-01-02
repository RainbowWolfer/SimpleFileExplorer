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
	#region Popups and Toolbars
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
						rightMeta = AppStrings.ClipboardPopup_Missing;
						subtitle = string.IsNullOrEmpty(parentDir) ? AppStrings.ClipboardPopup_PathInvalid : parentDir;
					} else if (isDir) {
						icon = IconNameEnum.Folder_Regular;
						iconBrush = folderBrush;
						rightMeta = string.Empty;
						subtitle = string.IsNullOrEmpty(parentDir) ? AppStrings.Group_Folder : parentDir;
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

					string tip = exists ? path : LocalizationManager.FormatText(AppStrings.ClipboardPopup_PathMissingTooltipFormat, path);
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
				string modeLabel = snap.IsMoveEffect ? AppStrings.Common_Cut : AppStrings.Common_Copy;
				string sizeSuffix = totalKnownBytes > 0 ? $"（{FileFormatHelper.FormatSize(totalKnownBytes)}）" : string.Empty;
				ClipboardSummaryBadgeText.Text = LocalizationManager.FormatText(AppStrings.ClipboardPopup_SummaryFilesFormat, modeLabel, rows.Count.ToString("N0"), sizeSuffix);
				ClipboardSummaryBadgeText.Foreground = snap.IsMoveEffect ? warningBrush : textTertiaryBrush;

				ClipboardToggleModeButton.Visibility = Visibility.Visible;
				ClipboardToggleModeText.Text = snap.IsMoveEffect ? AppStrings.ClipboardPopup_SwitchToCopy : AppStrings.ClipboardPopup_SwitchToCut;

				if (rows.Count > 6) {
					ClipboardFilterContainer.Visibility = Visibility.Visible;
				}
				ClipboardItemsListBox.Visibility = Visibility.Visible;
				ApplyClipboardListFilter();

				ClipboardClearButton.IsEnabled = true;
				ClipboardPrimaryActionIcon.Icon = IconNameEnum.ClipboardPaste_Regular;
				ClipboardPrimaryActionText.Text = AppStrings.ClipboardPopup_PasteHere;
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
				ClipboardSummaryBadgeText.Text = LocalizationManager.FormatText(AppStrings.ClipboardPopup_SummaryArchiveFormat, rows.Count.ToString("N0"));
				ClipboardSummaryBadgeText.Foreground = textTertiaryBrush;
				if (rows.Count > 6) {
					ClipboardFilterContainer.Visibility = Visibility.Visible;
				}
				ClipboardItemsListBox.Visibility = Visibility.Visible;
				ApplyClipboardListFilter();

				ClipboardClearButton.IsEnabled = true;
				ClipboardPrimaryActionIcon.Icon = IconNameEnum.ClipboardPaste_Regular;
				ClipboardPrimaryActionText.Text = AppStrings.ClipboardPopup_ExtractHere;
				ClipboardPrimaryActionButton.IsEnabled = viewModel.CanModifyCurrentDirectory;
				ClipboardPrimaryActionButton.Visibility = Visibility.Visible;
				break;
			}

			case ClipboardPayloadKind.ImageBitmap: {
				if (ExplorerClipboardService.Instance.TryExtractClipboardImagePreview(out ClipboardImagePreviewInfo imgInfo)
					&& imgInfo.PreviewBitmap is not null) {
					ClipboardImagePreview.Source = imgInfo.PreviewBitmap;
					ClipboardImageMetaText.Text = $"{imgInfo.PixelWidth:N0} × {imgInfo.PixelHeight:N0}，{imgInfo.BitsPerPixel}-bit";
					ClipboardSummaryBadgeText.Text = LocalizationManager.FormatText(AppStrings.ClipboardPopup_SummaryImageDimsFormat, imgInfo.PixelWidth.ToString("N0"), imgInfo.PixelHeight.ToString("N0"));
				} else {
					ClipboardImageMetaText.Text = AppStrings.ClipboardPopup_BitmapMeta;
					ClipboardSummaryBadgeText.Text = AppStrings.ClipboardPopup_ImageLabel;
				}
				ClipboardSummaryBadgeText.Foreground = accentTextBrush;
				ClipboardImagePanel.Visibility = Visibility.Visible;

				ClipboardClearButton.IsEnabled = true;
				ClipboardPrimaryActionIcon.Icon = IconNameEnum.ClipboardPaste_Regular;
				ClipboardPrimaryActionText.Text = AppStrings.ClipboardPopup_PasteAsPng;
				ClipboardPrimaryActionButton.IsEnabled = viewModel.CanModifyCurrentDirectory;
				ClipboardPrimaryActionButton.Visibility = Visibility.Visible;
				break;
			}

			case ClipboardPayloadKind.NavigableTextPath when !string.IsNullOrEmpty(snap.NavigableTextPath): {
				ClipboardSummaryBadgeText.Text = AppStrings.ClipboardPopup_PathTextLabel;
				ClipboardSummaryBadgeText.Foreground = accentTextBrush;
				ClipboardTextPreview.Text = snap.NavigableTextPath;
				ClipboardTextPanel.Visibility = Visibility.Visible;

				ClipboardClearButton.IsEnabled = true;
				ClipboardSecondaryActionText.Text = AppStrings.ClipboardPopup_PasteAsTxt;
				ClipboardSecondaryActionButton.IsEnabled = viewModel.CanModifyCurrentDirectory;
				ClipboardSecondaryActionButton.Visibility = Visibility.Visible;

				ClipboardPrimaryActionIcon.Icon = IconNameEnum.ArrowRight_Regular;
				ClipboardPrimaryActionText.Text = AppStrings.ClipboardPopup_NavigateToPath;
				ClipboardPrimaryActionButton.IsEnabled = true;
				ClipboardPrimaryActionButton.Visibility = Visibility.Visible;
				break;
			}

			case ClipboardPayloadKind.PlainTextContent when !string.IsNullOrEmpty(snap.RawTextContent): {
				string raw = snap.RawTextContent;
				const int maxPreviewChars = 1200;
				ClipboardSummaryBadgeText.Text = LocalizationManager.FormatText(AppStrings.ClipboardPopup_SummaryTextCharsFormat, raw.Length.ToString("N0"));
				ClipboardSummaryBadgeText.Foreground = textTertiaryBrush;
				ClipboardTextPreview.Text = raw.Length > maxPreviewChars
					? raw[..maxPreviewChars] + "\n..."
					: raw;
				ClipboardTextPanel.Visibility = Visibility.Visible;

				ClipboardClearButton.IsEnabled = true;
				ClipboardPrimaryActionIcon.Icon = IconNameEnum.ClipboardPaste_Regular;
				ClipboardPrimaryActionText.Text = AppStrings.ClipboardPopup_PasteAsTxt;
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
			AppStrings.Toolbar_Tooltip_CopySelectionStats,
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

		AddUnitChoice(menu.Items, AppStrings.Details_Menu_SizeUnit_Dynamic, FileSizeUnitMode.Dynamic);
		AddUnitChoice(menu.Items, AppStrings.Details_Menu_SizeUnit_DynamicRounded, FileSizeUnitMode.DynamicRounded);
		AddUnitChoice(menu.Items, AppStrings.Details_Menu_SizeUnit_KbCeiling, FileSizeUnitMode.KbCeiling);
		AddUnitChoice(menu.Items, AppStrings.Details_Menu_SizeUnit_Bytes, FileSizeUnitMode.BytesFormatted);
		AddUnitChoice(menu.Items, AppStrings.Details_Menu_SizeUnit_RawBytes, FileSizeUnitMode.RawBytes);

		bool isFixedSubActive = settings.StatusBarSizeUnitMode is FileSizeUnitMode.FixedKb
			or FileSizeUnitMode.FixedMb
			or FileSizeUnitMode.FixedGb
			or FileSizeUnitMode.FixedTb;
		MenuItem fixedUnitSubmenu = new() {
			Header = new TextBlock { Text = AppStrings.Details_Menu_FixedUnit, FontSize = 12.0 },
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
			AppStrings.Shortcut_Title_ToolsOpenGitWorkbench,
			KeyboardShortcutService.Instance.GetPrimaryDisplayText(ShortcutActionIds.ToolsOpenGitWorkbench),
			IconNameEnum.Branch_Regular,
			() => viewModel.OpenGitWorkbench()
		));
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Menu_Git_ViewChangesSubPane,
			null,
			IconNameEnum.PanelRight_Regular,
			viewModel.ShowGitInspectorSubPane
		));
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateMenuItem(
			LocalizationManager.FormatText(AppStrings.Menu_Git_CopyBranchFormat, viewModel.CurrentGitSnapshot.BranchName),
			null,
			IconNameEnum.Copy_Regular,
			viewModel.CopyCurrentGitBranchName
		));
		if (!string.IsNullOrEmpty(viewModel.CurrentGitSnapshot.RepositoryRoot)) {
			string repoRoot = viewModel.CurrentGitSnapshot.RepositoryRoot;
			_ = menu.Items.Add(CreateMenuItem(
				AppStrings.TreeMenu_OpenTerminal,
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
			AppStrings.Menu_ZoomIn,
			null,
			IconNameEnum.ZoomIn_Regular,
			() => viewModel.AdjustActiveViewZoom(1)
		));
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Menu_ZoomOut,
			null,
			IconNameEnum.ZoomOut_Regular,
			() => viewModel.AdjustActiveViewZoom(-1)
		));
		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Common_RestoreDefaults,
			null,
			IconNameEnum.ArrowReset_Regular,
			viewModel.ResetCurrentViewSizeToDefault
		));
		menu.IsOpen = true;
	}

	private void StatusTopmostPin_Click(object sender, RoutedEventArgs e) => viewModel.ToggleWindowTopmost();

	private void MoreToolbarButton_Click(object sender, RoutedEventArgs e) {
		ContextMenu menu = new() {
			PlacementTarget = MoreToolbarButton,
			Placement = PlacementMode.Bottom,
		};

		MenuItem workspacesSub = new() {
			Header = new TextBlock { Text = AppStrings.Menu_Workspaces, FontSize = 12.0 },
			Icon = new IconView { Icon = IconNameEnum.BookmarkMultiple_Regular, FontSize = 16.0 },
		};
		PopulateWorkspacesMenuItems(workspacesSub.Items);
		_ = menu.Items.Add(workspacesSub);

		MenuItem hiddenItem = CreateMenuItem(
			AppStrings.Menu_ShowHiddenItems,
			GetShortcutGesture(ShortcutActionIds.ToolsToggleHidden),
			viewModel.ShowHiddenItems ? IconNameEnum.Checkmark_Regular : viewModel.HiddenToggleIcon,
			() => viewModel.ToggleHiddenItemsCommand.Execute(null)
		);
		_ = menu.Items.Add(hiddenItem);

		MenuItem customHideItem = CreateMenuItem(
			AppStrings.Menu_CustomHideRules,
			GetShortcutGesture(ShortcutActionIds.ToolsToggleCustomHide),
			viewModel.IsCustomHideRulesEnabled ? IconNameEnum.Checkmark_Regular : IconNameEnum.EyeOff_Regular,
			() => viewModel.ToggleCustomHideRulesCommand.Execute(null)
		);
		_ = menu.Items.Add(customHideItem);

		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Toolbar_Menu_ViewClipboard,
			null,
			IconNameEnum.ClipboardPaste_Regular,
			() => OpenClipboardInspectorPopup(MoreToolbarButton)
		));
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Menu_StorageAnalysisEllipsis,
			GetShortcutGesture(ShortcutActionIds.ToolsStorageAnalysis),
			IconNameEnum.DataPie_Regular,
			() => viewModel.OpenStorageAnalysisCommand.Execute(null)
		));
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Menu_OpenConfigDir,
			null,
			IconNameEnum.FolderOpen_Regular,
			() => viewModel.OpenConfigDirectory(openInNewTab: true)
		));
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Menu_NewWindow,
			GetShortcutGesture(ShortcutActionIds.WindowNew),
			IconNameEnum.WindowNew_Regular,
			() => viewModel.NewWindowCommand.Execute(null)
		));
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Shortcut_Title_WindowToggleTopmost,
			GetShortcutGesture(ShortcutActionIds.WindowToggleTopmost),
			viewModel.IsWindowTopmost ? IconNameEnum.Checkmark_Regular : IconNameEnum.Pin_Regular,
			viewModel.ToggleWindowTopmost
		));

		_ = menu.Items.Add(new Separator());
		MenuItem themeSub = new() {
			Header = new TextBlock { Text = AppStrings.Menu_AppearanceTheme, FontSize = 12.0 },
			Icon = new IconView { Icon = IconNameEnum.DarkTheme_Regular, FontSize = 16.0 },
		};
		AppTheme activeTheme = ThemeManager.Instance.Theme;
		_ = themeSub.Items.Add(CreateMenuItem(
			AppStrings.Menu_ThemeDark,
			null,
			activeTheme == AppTheme.Dark ? IconNameEnum.Checkmark_Regular : IconNameEnum.WeatherMoon_Regular,
			() => viewModel.SetAppTheme(AppTheme.Dark)
		));
		_ = themeSub.Items.Add(CreateMenuItem(
			AppStrings.Menu_ThemeLight,
			null,
			activeTheme == AppTheme.Light ? IconNameEnum.Checkmark_Regular : IconNameEnum.WeatherSunny_Regular,
			() => viewModel.SetAppTheme(AppTheme.Light)
		));
		_ = themeSub.Items.Add(CreateMenuItem(
			AppStrings.Menu_ThemeSystem,
			null,
			activeTheme == AppTheme.System ? IconNameEnum.Checkmark_Regular : IconNameEnum.DarkTheme_Regular,
			() => viewModel.SetAppTheme(AppTheme.System)
		));
		_ = menu.Items.Add(themeSub);

		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Menu_About,
			null,
			IconNameEnum.Info_Regular,
			() => viewModel.ShowAboutCommand.Execute(null)
		));

		menu.IsOpen = true;
	}

	private void PopulateWorkspacesMenuItems(ItemCollection items) {
		_ = items.Add(CreateMenuItem(
			AppStrings.Menu_SaveWorkspaceEllipsis,
			GetShortcutGesture(ShortcutActionIds.TabSaveWorkspace),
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
					LocalizationManager.FormatText(AppStrings.Menu_WorkspaceTabCountFormat, captured.Tabs.Count),
					IconNameEnum.Bookmark_Regular,
					() => _ = viewModel.RestoreTabWorkspaceAsync(captured)
				);
				_ = items.Add(wsItem);
			}

			_ = items.Add(new Separator());
			MenuItem manageMenu = new() {
				Header = new TextBlock { Text = AppStrings.Menu_ManageWorkspaces, FontSize = 12.0 },
			};
			foreach (TabWorkspaceSnapshotModel ws in savedList) {
				TabWorkspaceSnapshotModel captured = ws;
				_ = manageMenu.Items.Add(CreateMenuItem(
					LocalizationManager.FormatText(AppStrings.Menu_OverwriteNamedFormat, captured.Name),
					null,
					IconNameEnum.ArrowClockwise_Regular,
					() => viewModel.SaveOrUpdateWorkspaceSnapshot(captured.Name)
				));
				_ = manageMenu.Items.Add(CreateMenuItem(
					LocalizationManager.FormatText(AppStrings.Menu_DeleteNamedFormat, captured.Name),
					null,
					IconNameEnum.Delete_Regular,
					() => viewModel.DeleteWorkspaceSnapshot(captured)
				));
			}
			_ = items.Add(manageMenu);
		}
	}

	private void ViewOptionsToolbarButton_Click(object sender, RoutedEventArgs e) {
		ContextMenu menu = ExplorerContextMenuBuilder.BuildTopToolbarViewMenu(ViewOptionsToolbarButton, viewModel);
		menu.IsOpen = true;
	}

	private void FolderViewRulesDropdownButton_Click(object sender, RoutedEventArgs e) {
		ContextMenu menu = ExplorerContextMenuBuilder.BuildTopToolbarFolderViewRulesMenu(FolderViewRulesDropdownButton, viewModel);
		menu.IsOpen = true;
	}

	private void TerminalDropdownButton_Click(object sender, RoutedEventArgs e) {
		ContextMenu menu = ExplorerContextMenuBuilder.BuildTopToolbarTerminalMenu(TerminalSplitContainer, viewModel);
		if (menu.Items.Count > 0) {
			menu.IsOpen = true;
		}
	}

	private void CopyPathDropdownButton_Click(object sender, RoutedEventArgs e) {
		ContextMenu menu = ExplorerContextMenuBuilder.BuildTopToolbarCopyPathMenu(CopySplitContainer, viewModel);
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
			AppStrings.Menu_Branch_IncludeFolders,
			includeFolders ? null : GestureOrNull(ShortcutActionIds.ViewBranchToggleFolders),
			includeFolders ? IconNameEnum.Checkmark_Regular : IconNameEnum.Folder_Regular,
			() => viewModel.SetBranchIncludeFolders(true)
		));
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Menu_Branch_FilesOnly,
			includeFolders ? GestureOrNull(ShortcutActionIds.ViewBranchToggleFolders) : null,
			!includeFolders ? IconNameEnum.Checkmark_Regular : IconNameEnum.Document_Regular,
			() => viewModel.SetBranchIncludeFolders(false)
		));

		if (viewModel.CurrentLocation.Kind == LocationKind.LocalPath) {
			_ = menu.Items.Add(new Separator());
			bool includeArchives = viewModel.BranchIncludeArchives;
			_ = menu.Items.Add(CreateMenuItem(
				AppStrings.Menu_Branch_IncludeArchives,
				GestureOrNull(ShortcutActionIds.ViewBranchToggleArchives),
				includeArchives ? IconNameEnum.Checkmark_Regular : IconNameEnum.FolderZip_Regular,
				() => viewModel.SetBranchIncludeArchives(!includeArchives)
			));
		}

		_ = menu.Items.Add(new Separator());
		(int Depth, string Label)[] depthChoices = [
			(0, AppStrings.FilterBox_Depth_All),
			(1, AppStrings.Menu_Branch_Depth1),
			(2, AppStrings.FilterBox_Depth_2Levels),
			(3, AppStrings.FilterBox_Depth_3Levels),
			(5, AppStrings.FilterBox_Depth_5Levels),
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
			AppStrings.Common_Refresh,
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
			AppStrings.Banner_Archive_ExtractSiblingEllipsis,
			null,
			IconNameEnum.FolderArrowRight_Regular,
			() => viewModel.ExtractCurrentArchiveToSiblingCommand.Execute(null)
		);
		siblingItem.IsEnabled = viewModel.CanExtractCurrentArchive;
		_ = menu.Items.Add(siblingItem);

		MenuItem extractAllToItem = CreateMenuItem(
			AppStrings.Menu_Archive_ExtractToEllipsis,
			null,
			IconNameEnum.ArchiveArrowBack_Regular,
			() => _ = viewModel.ExtractAllArchiveEntriesToChosenFolderAsync()
		);
		extractAllToItem.IsEnabled = viewModel.CanExtractCurrentArchive;
		_ = menu.Items.Add(extractAllToItem);

		int selectedCount = viewModel.ActiveSelectedCount;
		if (selectedCount > 0) {
			MenuItem extractSelItem = CreateMenuItem(
				LocalizationManager.FormatText(AppStrings.Menu_Archive_ExtractSelectedFormat, selectedCount.ToString("N0")),
				null,
				IconNameEnum.FolderOpen_Regular,
				() => _ = viewModel.ExtractSelectedArchiveEntriesAsync(explicitDestinationDirectory: null)
			);
			extractSelItem.IsEnabled = viewModel.CanExtractCurrentArchive;
			_ = menu.Items.Add(extractSelItem);
		}

		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Toolbar_Tooltip_OpenInExplorer,
			null,
			IconNameEnum.FileExplorer,
			viewModel.RevealCurrentArchiveInSystemExplorer
		));
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Banner_Exit,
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
				? (!string.IsNullOrEmpty(undoKey) ? undoKey : AppStrings.Menu_UndoStepSingle)
				: LocalizationManager.FormatText(AppStrings.Menu_UndoStepCountFormat, stepCount);
			_ = menu.Items.Add(CreateMenuItem(
				history[i],
				badge,
				IconNameEnum.ArrowUndo_Regular,
				() => _ = viewModel.UndoFileOperationStepsAsync(stepCount),
				maxHeaderWidth: 260.0
			));
		}

		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Menu_ClearHistoryEllipsis,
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
				? (!string.IsNullOrEmpty(redoKey) ? redoKey : AppStrings.Menu_UndoStepSingle)
				: LocalizationManager.FormatText(AppStrings.Menu_UndoStepCountFormat, stepCount);
			_ = menu.Items.Add(CreateMenuItem(
				history[i],
				badge,
				IconNameEnum.ArrowRedo_Regular,
				() => _ = viewModel.RedoFileOperationStepsAsync(stepCount),
				maxHeaderWidth: 260.0
			));
		}

		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(CreateMenuItem(
			AppStrings.Menu_ClearHistoryEllipsis,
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
			AppStrings.Menu_BatchRenameEllipsis,
			GetShortcutGesture(ShortcutActionIds.FileBatchRename),
			IconNameEnum.Rename_Regular,
			() => _ = viewModel.ShowBatchRenameForSelectionAsync()
		);
		batchRenameItem.IsEnabled = viewModel.CanModifyCurrentDirectory && viewModel.ActiveSelectedCount > 0;
		_ = targetItems.Add(batchRenameItem);

		MenuItem compareItem = CreateMenuItem(
			AppStrings.Menu_CompareSelectedEllipsis,
			GetShortcutGesture(ShortcutActionIds.ToolsCompareSelected),
			IconNameEnum.BranchCompare_Regular,
			() => viewModel.CompareSelectedTwoItems()
		);
		compareItem.IsEnabled = viewModel.CanCompareSelectedTwoItems(out _, out _);
		_ = targetItems.Add(compareItem);

		MenuItem selectSub = new() {
			Header = new TextBlock { Text = AppStrings.Toolbar_Tooltip_Selection, FontSize = 12.0 },
			Icon = new IconView { Icon = IconNameEnum.SelectAllOn_Regular, FontSize = 16.0 },
			IsEnabled = viewModel.CurrentEntries.Length > 0,
		};
		_ = selectSub.Items.Add(CreateMenuItem(
			AppStrings.Common_SelectAll,
			GetShortcutGesture(ShortcutActionIds.FileSelectAll),
			IconNameEnum.SelectAllOn_Regular,
			viewModel.ActiveSelectionModel.SelectAll
		));
		_ = selectSub.Items.Add(CreateMenuItem(
			AppStrings.Shortcut_Title_FileInvertSelection,
			GetShortcutGesture(ShortcutActionIds.FileInvertSelection),
			IconNameEnum.SelectAllOff_Regular,
			viewModel.InvertSelectionInActiveTab
		));
		_ = selectSub.Items.Add(new Separator());
		MenuItem sameExtItem = CreateMenuItem(
			AppStrings.Shortcut_Title_FileSelectSameExtension,
			GetShortcutGesture(ShortcutActionIds.FileSelectSameExtension),
			IconNameEnum.DocumentMultiple_Regular,
			() => _ = viewModel.SelectSameExtensionInActiveTab()
		);
		sameExtItem.IsEnabled = viewModel.ActiveSelectionModel.FocusedIndex >= 0;
		_ = selectSub.Items.Add(sameExtItem);
		_ = selectSub.Items.Add(CreateMenuItem(
			AppStrings.Shortcut_Title_FileSelectByPattern,
			GetShortcutGesture(ShortcutActionIds.FileSelectByPattern),
			IconNameEnum.Filter_Regular,
			viewModel.PromptSelectByPatternInActiveTab
		));
		_ = targetItems.Add(selectSub);

		_ = targetItems.Add(new Separator());

		MenuItem slnItem = CreateMenuItem(
			AppStrings.Menu_OpenWithVs,
			null,
			IconNameEnum.CodeBlock_Regular,
			() => viewModel.OpenNearestSolutionCommand.Execute(null)
		);
		slnItem.IsEnabled = viewModel.OpenNearestSolutionCommand.CanExecute(null);
		slnItem.ToolTip = viewModel.OpenSolutionTooltip;
		_ = targetItems.Add(slnItem);

		MenuItem gitWorkbenchItem = CreateMenuItem(
			AppStrings.Shortcut_Title_ToolsOpenGitWorkbench,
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
			AppStrings.Menu_ManagePluginsEllipsis,
			null,
			IconNameEnum.AppsAddIn_Regular,
			() => viewModel.ShowSettingsAtCategory(Views.Dialogs.SettingsCategoryKeys.Plugins)
		));

		MenuItem vsCodeItem = CreateMenuItem(
			AppStrings.Menu_OpenWithVsCode,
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
			AppStrings.Menu_AddExternalToolEllipsis,
			null,
			IconNameEnum.Add_Regular,
			() => viewModel.PromptAddOrEditCustomQuickTool(existing: null)
		));

		if (tools.Count > 0) {
			MenuItem manageSub = new() {
				Header = new TextBlock { Text = AppStrings.Menu_ManageTools, FontSize = 12.0 },
			};
			foreach (CustomQuickToolModel tool in tools) {
				CustomQuickToolModel captured = tool;
				_ = manageSub.Items.Add(CreateMenuItem(
					LocalizationManager.FormatText(AppStrings.Menu_EditNamedEllipsisFormat, captured.Name),
					null,
					IconNameEnum.Edit_Regular,
					() => viewModel.PromptAddOrEditCustomQuickTool(captured)
				));
				_ = manageSub.Items.Add(CreateMenuItem(
					LocalizationManager.FormatText(AppStrings.Menu_RemoveNamedFormat, captured.Name),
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

		RecentTabDirsText.Text = dirs.Count > 0 ? LocalizationManager.FormatText(AppStrings.RecentPopup_TabDirsCountFormat, dirs.Count) : AppStrings.RecentPopup_TabDirs;
		RecentTabFilesText.Text = files.Count > 0 ? LocalizationManager.FormatText(AppStrings.RecentPopup_TabFilesCountFormat, files.Count) : AppStrings.RecentPopup_TabFiles;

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
					SecondaryActionTooltip: AppStrings.RecentPopup_OpenInNewTab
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
					SecondaryActionTooltip: AppStrings.RecentPopup_RevealFolder
				));
			}
		}

		RecentHistoryListBox.ItemsSource = rows;
		bool isEmpty = rows.Count == 0;
		RecentHistoryEmptyPanel.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
		RecentHistoryListBox.Visibility = isEmpty ? Visibility.Collapsed : Visibility.Visible;
		RecentHistoryEmptyText.Text = filter.Length > 0
			? AppStrings.RecentPopup_NoMatches
			: (recentHistoryShowingFiles ? AppStrings.RecentPopup_EmptyFiles : AppStrings.RecentPopup_EmptyDirs);

		int totalInTab = recentHistoryShowingFiles ? files.Count : dirs.Count;
		RecentHistoryPruneButton.IsEnabled = totalInTab > 0;
		RecentHistoryClearButton.IsEnabled = totalInTab > 0;
		RecentHistoryFooterCountText.Text = filter.Length > 0
			? LocalizationManager.FormatText(AppStrings.RecentPopup_CountFilteredFormat, rows.Count, totalInTab)
			: LocalizationManager.FormatText(AppStrings.RecentPopup_CountTotalFormat, totalInTab);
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
				CategoryLabel: tab.IsActive ? AppStrings.QuickJump_Cat_ActiveTab : AppStrings.QuickJump_Cat_Tab,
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
				CategoryLabel: AppStrings.Location_QuickAccess,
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
				CategoryLabel: AppStrings.QuickJump_Cat_PathAlias,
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
				CategoryLabel: AppStrings.QuickJump_Cat_Recent,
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
				CategoryLabel: AppStrings.QuickJump_Cat_RecentFile,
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
				Subtitle: LocalizationManager.FormatText(AppStrings.QuickJump_WorkspaceSubtitleFormat, ws.Tabs.Count),
				CategoryLabel: AppStrings.QuickJump_Cat_Workspace,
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
				CategoryLabel: AppStrings.QuickJump_Cat_Command,
				Icon: icon,
				ShortcutText: shortcut,
				Execute: _ => action(),
				BasePriority: 10,
				ExtraKeywords: keywords
			));
		}

		AddCmd(AppStrings.QuickJump_Cmd_Settings, AppStrings.Shortcut_Title_ToolsOpenSettings, IconNameEnum.Settings_Regular, GetShortcutGesture(ShortcutActionIds.ToolsOpenSettings), () => viewModel.ShowSettingsCommand.Execute(null), "settings config 设置 配置");
		AddCmd(AppStrings.QuickJump_Cmd_Plugins, AppStrings.QuickJump_Cmd_PluginsDesc, IconNameEnum.AppsAddIn_Regular, null, () => viewModel.ShowSettingsAtCategory(Views.Dialogs.SettingsCategoryKeys.Plugins), "plugin extension addon safe mode 插件 扩展 安全模式");
		SimpleFileExplorer.PluginSdk.PluginCommandContext qjPluginCtx = viewModel.BuildPluginCommandContextForSelection();
		foreach (PluginTabViewDescriptor qjTab in PluginManagerService.Instance.GetTabViews()) {
			PluginTabViewDescriptor capturedTab = qjTab;
			AddCmd(capturedTab.Title, AppStrings.QuickJump_Cmd_PluginTabDesc, IconNameEnum.AppsAddIn_Regular, null, () => _ = viewModel.OpenNewTab(ExplorerLocation.CreatePluginTab(capturedTab.TabTypeId), activate: true), $"plugin tab {capturedTab.TabTypeId} 插件");
		}
		foreach (PluginMenuCommandDescriptor qjCmd in PluginManagerService.Instance.GetCommandsForPlacement(SimpleFileExplorer.PluginSdk.PluginCommandPlacement.QuickJump, qjPluginCtx)) {
			PluginMenuCommandDescriptor capturedCmd = qjCmd;
			AddCmd(capturedCmd.Title, AppStrings.QuickJump_Cmd_PluginCmdDesc, IconNameEnum.AppsAddIn_Regular, null, () => _ = capturedCmd.ExecuteAsync(qjPluginCtx), $"plugin command {capturedCmd.CommandId} 插件");
		}
		AddCmd(AppStrings.Menu_OpenConfigDir, AppStrings.QuickJump_Cmd_OpenConfigDirDesc, IconNameEnum.FolderOpen_Regular, null, () => viewModel.OpenConfigDirectory(openInNewTab: true), "config folder settings data appdata 配置目录 设置目录");
		AddCmd(AppStrings.Shortcut_Title_FileSelectByPattern, AppStrings.QuickJump_Cmd_SelectByRuleDesc, IconNameEnum.Filter_Regular, GetShortcutGesture(ShortcutActionIds.FileSelectByPattern), viewModel.PromptSelectByPatternInActiveTab, "select pattern wildcard regex 按规则选中 选择过滤器 通配符 正则");
		AddCmd(AppStrings.Shortcut_Title_TabNew, AppStrings.QuickJump_Cmd_NewTabDesc, IconNameEnum.Add_Regular, GetShortcutGesture(ShortcutActionIds.TabNew), () => _ = viewModel.OpenNewTab(ExplorerLocation.ThisPc, activate: true), "new tab 新建 标签");
		AddCmd(AppStrings.QuickJump_Cmd_StorageAnalysis, AppStrings.QuickJump_Cmd_StorageAnalysisDesc, IconNameEnum.DataPie_Regular, GetShortcutGesture(ShortcutActionIds.ToolsStorageAnalysis), () => viewModel.ShowStorageAnalysis(null, Views.Dialogs.StorageAnalysisInitialTab.SpaceBreakdown), "storage duplicate 存储 空间 重复");
		if (viewModel.HasGitRepository || !string.IsNullOrEmpty(viewModel.CurrentLocalDirectoryPath)) {
			AddCmd(AppStrings.Shortcut_Title_ToolsOpenGitWorkbench, AppStrings.QuickJump_Cmd_GitWorkbenchDesc, IconNameEnum.Branch_Regular, GetShortcutGesture(ShortcutActionIds.ToolsOpenGitWorkbench), () => viewModel.OpenGitWorkbench(), "git commit branch diff graph workbench 提交 历史 分支 差异 工作台");
		}
		AddCmd(AppStrings.QuickJump_Cmd_TogglePreview, AppStrings.QuickJump_Cmd_TogglePreviewDesc, IconNameEnum.PanelRight_Regular, GetShortcutGesture(ShortcutActionIds.PreviewToggle), () => viewModel.IsPreviewPaneOpen = !viewModel.IsPreviewPaneOpen, "preview 预览");
		AddCmd(AppStrings.Shortcut_Title_NavLocateInTree, AppStrings.QuickJump_Cmd_LocateInTreeDesc, IconNameEnum.MyLocation_Regular, GetShortcutGesture(ShortcutActionIds.NavLocateInTree), () => _ = viewModel.LocateSelectedOrCurrentInTreeAsync(), "locate tree 定位 目录树");
		AddCmd(AppStrings.QuickJump_Cmd_BatchRename, AppStrings.QuickJump_Cmd_BatchRenameDesc, IconNameEnum.Rename_Regular, GetShortcutGesture(ShortcutActionIds.FileBatchRename), () => _ = viewModel.ShowBatchRenameForSelectionAsync(), "batch rename 批量 重命名");
		AddCmd(AppStrings.QuickJump_Cmd_CompressZip, AppStrings.QuickJump_Cmd_CompressZipDesc, IconNameEnum.FolderZip_Regular, null, () => _ = viewModel.PromptAndCompressSelectionToZipAsync(), "zip compress archive 压缩 打包");
		AddCmd(AppStrings.QuickJump_Cmd_SaveWorkspace, AppStrings.QuickJump_Cmd_SaveWorkspaceDesc, IconNameEnum.BookmarkMultiple_Regular, GetShortcutGesture(ShortcutActionIds.TabSaveWorkspace), viewModel.PromptSaveCurrentWorkspace, "save workspace 保存 工作区");
		AddCmd(AppStrings.QuickJump_Cmd_ToggleTheme, AppStrings.QuickJump_Cmd_ToggleThemeDesc, IconNameEnum.DarkTheme_Regular, GetShortcutGesture(ShortcutActionIds.ToolsCycleTheme), () => viewModel.CycleThemeCommand.Execute(null), "theme dark light 主题 深色 浅色");
		AddCmd(AppStrings.QuickJump_Cmd_ToggleHidden, AppStrings.QuickJump_Cmd_ToggleHiddenDesc, IconNameEnum.Eye_Regular, GetShortcutGesture(ShortcutActionIds.ToolsToggleHidden), () => viewModel.ToggleHiddenItemsCommand.Execute(null), "hidden 隐藏");
		AddCmd(AppStrings.QuickJump_Cmd_GoThisPc, AppStrings.QuickJump_Cmd_GoThisPcDesc, IconNameEnum.Desktop_Regular, GetShortcutGesture(ShortcutActionIds.NavGoThisPc), () => _ = viewModel.NavigateActiveTabAsync(ExplorerLocation.ThisPc, recordHistory: true, syncTree: true), "this pc computer 此电脑");
		AddCmd(AppStrings.QuickJump_Cmd_GoQuickAccess, AppStrings.Shortcut_Desc_NavGoQuickAccess, IconNameEnum.Star_Regular, GetShortcutGesture(ShortcutActionIds.NavGoQuickAccess), () => _ = viewModel.NavigateActiveTabAsync(ExplorerLocation.QuickAccess, recordHistory: true, syncTree: true), "quick access 快速访问");
		AddCmd(AppStrings.QuickJump_Cmd_GoRecycleBin, AppStrings.Shortcut_Desc_NavGoRecycleBin, IconNameEnum.Delete_Regular, GetShortcutGesture(ShortcutActionIds.NavGoRecycleBin), () => _ = viewModel.NavigateActiveTabAsync(ExplorerLocation.RecycleBin, recordHistory: true, syncTree: true), "recycle bin trash 回收站");
		AddCmd(AppStrings.QuickJump_Cmd_MapNetworkDrive, AppStrings.QuickJump_Cmd_MapNetworkDriveDesc, IconNameEnum.Link_Regular, null, () => _ = viewModel.ShowMapNetworkDriveDialogAsync(), "map network drive smb nas 映射 网络 驱动器 磁盘");
		AddCmd(AppStrings.QuickJump_Cmd_DisconnectNetworkDrive, AppStrings.QuickJump_Cmd_DisconnectNetworkDriveDesc, IconNameEnum.PlugDisconnected_Regular, null, () => _ = viewModel.ShowDisconnectNetworkDriveDialogAsync(), "disconnect network drive 断开 网络 驱动器 磁盘");
		AddCmd(AppStrings.QuickJump_Cmd_ReconnectDrives, AppStrings.QuickJump_Cmd_ReconnectDrivesDesc, IconNameEnum.ArrowSync_Regular, null, () => _ = viewModel.ReconnectAllNetworkDrivesAsync(), "reconnect network drives 重连 网络 驱动器 磁盘");
		AddCmd(AppStrings.QuickJump_Cmd_NetworkNeighborhood, AppStrings.QuickJump_Cmd_NetworkNeighborhoodDesc, IconNameEnum.Globe_Regular, null, viewModel.OpenNetworkNeighborhood, "network neighborhood smb lan 网络 邻居 服务器");
		AddCmd(AppStrings.QuickJump_Cmd_WindowsSettings, AppStrings.QuickJump_Cmd_WindowsSettingsDesc, IconNameEnum.Settings_Regular, null, viewModel.OpenWindowsSettings, "windows settings 系统 设置");
		AddCmd(AppStrings.QuickJump_Cmd_ControlPanel, AppStrings.QuickJump_Cmd_ControlPanelDesc, IconNameEnum.Options_Regular, null, viewModel.OpenControlPanel, "control panel 控制面板");
		AddCmd(AppStrings.QuickJump_Cmd_WindowsToolsWindow, AppStrings.QuickJump_Cmd_WindowsToolsWindowDesc, IconNameEnum.Wrench_Regular, null, viewModel.OpenWindowsToolsNative, "windows tools admin 系统工具 管理工具 控制面板");
		AddCmd(AppStrings.QuickJump_Cmd_AllControlPanelTasks, AppStrings.QuickJump_Cmd_AllControlPanelTasksDesc, IconNameEnum.Grid_Regular, null, viewModel.OpenAllControlPanelTasks, "god mode control panel tasks 上帝模式 控制面板 任务");
		AddCmd(AppStrings.QuickJump_Cmd_DiskManagement, AppStrings.QuickJump_Cmd_DiskManagementDesc, IconNameEnum.HardDrive_Regular, null, viewModel.OpenDiskManagement, "disk management diskmgmt 磁盘管理 分区");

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
				CategoryLabel: AppStrings.Toolbar_Tooltip_SystemFolders,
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

	private static string? GetShortcutGesture(string actionId) {
		string text = KeyboardShortcutService.Instance.GetPrimaryDisplayText(actionId);
		return string.IsNullOrEmpty(text) ? null : text;
	}

	private static MenuItem CreateMenuItem(string text, string? gesture, IconNameEnum? icon, Action onClick, double? maxHeaderWidth = null) {
		TextBlock headerText = new() { Text = text, FontSize = 12.0 };
		if (maxHeaderWidth is double maxW && maxW > 0.0) {
			headerText.MaxWidth = maxW;
			headerText.TextTrimming = TextTrimming.CharacterEllipsis;
			headerText.TextWrapping = TextWrapping.NoWrap;
		}
		MenuItem item = new() {
			Header = headerText,
			InputGestureText = gesture ?? string.Empty,
			Icon = icon is IconNameEnum ic ? new IconView { Icon = ic, FontSize = 16.0 } : null,
		};
		if (maxHeaderWidth is > 0.0) {
			item.ToolTip = text;
		}
		item.Click += (_, _) => onClick();
		return item;
	}

	#endregion

}
