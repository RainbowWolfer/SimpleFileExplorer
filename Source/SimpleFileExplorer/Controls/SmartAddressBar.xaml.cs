using RW.Icons;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SimpleFileExplorer.Controls;

public sealed record BreadcrumbViewItem(
	string Label,
	string ToolTip,
	ExplorerLocation Location,
	bool ShowDropdownArrow
);

/// <summary>
/// 二合一智能分段面包屑与明文路径地址栏：
/// 1. 常态展示分段可点击面包屑（左键跳转、中键新标签页打开、小箭头异步弹出子文件夹直达菜单）；
/// 2. 点击空白区/左侧图标或按 Ctrl+L / Alt+D / F4 原位切换为全选明文路径输入框，按 Enter 提交、Esc/失焦平滑切回。
/// </summary>
public partial class SmartAddressBar : UserControl {
	public static readonly DependencyProperty LocationProperty = DependencyProperty.Register(
		nameof(Location),
		typeof(ExplorerLocation),
		typeof(SmartAddressBar),
		new PropertyMetadata(ExplorerLocation.ThisPc, OnLocationChanged)
	);

	private bool isEditing;

	public ExplorerLocation Location {
		get => (ExplorerLocation)GetValue(LocationProperty);
		set => SetValue(LocationProperty, value);
	}

	public bool IsEditing => isEditing;

	public event Action<ExplorerLocation, bool>? BreadcrumbNavigateRequested;

	public event Action<string>? AddressSubmitted;

	public event Action<string>? PathCopied;

	public SmartAddressBar() {
		InitializeComponent();
		RebuildBreadcrumbVisuals();
	}

	public void EnterEditMode() {
		if (isEditing) {
			AddressTextBox.SelectAll();
			_ = AddressTextBox.Focus();
			return;
		}

		isEditing = true;
		AddressTextBox.Text = Location.AddressText;
		BreadcrumbScroller.Visibility = Visibility.Collapsed;
		AddressTextBox.Visibility = Visibility.Visible;
		OuterBorder.SetResourceReference(Border.BorderBrushProperty, "Brush.Accent");

		_ = Dispatcher.BeginInvoke(() => {
			_ = AddressTextBox.Focus();
			AddressTextBox.SelectAll();
		}, DispatcherPriority.Input);
	}

	public void ExitEditMode() {
		if (!isEditing) {
			return;
		}

		isEditing = false;
		AddressTextBox.Visibility = Visibility.Collapsed;
		BreadcrumbScroller.Visibility = Visibility.Visible;
		OuterBorder.SetResourceReference(Border.BorderBrushProperty, "Brush.Border.Default");
	}

	private static void OnLocationChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is SmartAddressBar bar) {
			if (bar.isEditing) {
				bar.ExitEditMode();
			}
			bar.RebuildBreadcrumbVisuals();
		}
	}

	private void RebuildBreadcrumbVisuals() {
		ExplorerLocation loc = Location;
		LeadingIcon.Icon = ExplorerTabViewModel.ResolveLocationIcon(loc);
		LeadingIcon.SetResourceReference(
			IconView.ForegroundProperty,
			loc.Kind is LocationKind.ThisPc || loc.IsDriveRoot ? "Brush.Drive" : "Brush.Folder"
		);

		IReadOnlyList<ExplorerBreadcrumbSegment> rawSegments = loc.GetBreadcrumbs();
		List<BreadcrumbViewItem> viewItems = new(rawSegments.Count);

		for (int i = 0; i < rawSegments.Count; i++) {
			ExplorerBreadcrumbSegment seg = rawSegments[i];
			bool canHaveSubfolders = seg.Location.Kind is LocationKind.ThisPc or LocationKind.LocalPath;
			viewItems.Add(new BreadcrumbViewItem(
				Label: seg.Label,
				ToolTip: seg.Location.AddressText,
				Location: seg.Location,
				ShowDropdownArrow: canHaveSubfolders
			));
		}

		BreadcrumbItemsControl.ItemsSource = viewItems;

		_ = Dispatcher.BeginInvoke(() => {
			if (BreadcrumbItemsControl.ActualWidth <= BreadcrumbScroller.ViewportWidth) {
				BreadcrumbScroller.ScrollToLeftEnd();
			} else {
				BreadcrumbScroller.ScrollToHorizontalOffset(Math.Max(0.0, BreadcrumbItemsControl.ActualWidth - BreadcrumbScroller.ViewportWidth + 4.0));
			}
		}, DispatcherPriority.Loaded);
	}

	private void LeadingIconButton_Click(object sender, RoutedEventArgs e) {
		EnterEditMode();
	}

	private void BlankArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
		if (e.OriginalSource is DependencyObject src) {
			// 若点击来自具体的分段 Button，交由 Button 自身处理
			Button? hitBtn = RW.Common.WPF.Helpers.ViewHelper.FindVisualParent<Button>(src);
			if (hitBtn is not null) {
				return;
			}
		}

		EnterEditMode();
		e.Handled = true;
	}

	private void BreadcrumbScroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e) {
		if (e.Delta != 0 && BreadcrumbScroller.ScrollableWidth > 0) {
			BreadcrumbScroller.ScrollToHorizontalOffset(BreadcrumbScroller.HorizontalOffset - (e.Delta * 0.4));
			e.Handled = true;
		}
	}

	private void SegmentButton_Click(object sender, RoutedEventArgs e) {
		if (sender is Button { Tag: BreadcrumbViewItem item }) {
			bool openNewTab = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
			BreadcrumbNavigateRequested?.Invoke(item.Location, openNewTab);
		}
	}

	private void SegmentButton_MouseUp(object sender, MouseButtonEventArgs e) {
		if (e.ChangedButton == MouseButton.Middle && sender is Button { Tag: BreadcrumbViewItem item }) {
			BreadcrumbNavigateRequested?.Invoke(item.Location, true);
			e.Handled = true;
		}
	}

	private async void SegmentDropdownButton_Click(object sender, RoutedEventArgs e) {
		if (sender is not Button { Tag: BreadcrumbViewItem item } arrowButton) {
			return;
		}

		try {
			AppSettingsModel settings = AppSettingsService.Instance.Model;
			IReadOnlyList<FileEntry> subDirs = await FileSystemService.Instance.LoadChildDirectoriesAsync(
				item.Location,
				includeHidden: settings.ShowHiddenItems,
				includeProtectedSystem: settings.ShowProtectedSystemFiles
			);

			ContextMenu menu = new() {
				PlacementTarget = arrowButton,
				Placement = PlacementMode.Bottom,
			};

			if (subDirs.Count == 0) {
				MenuItem emptyItem = new() {
					Header = new TextBlock { Text = "(无子文件夹)", FontSize = 12.0 },
					IsEnabled = false,
				};
				_ = menu.Items.Add(emptyItem);
			} else {
				int maxDisplay = Math.Min(subDirs.Count, 200);
				for (int i = 0; i < maxDisplay; i++) {
					FileEntry sub = subDirs[i];
					ExplorerLocation targetLoc = sub.ToLocation();
					bool isCurrentBranch = Location.Kind == LocationKind.LocalPath
						&& (Location == targetLoc || Location.Path.StartsWith(targetLoc.Path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));

					IconNameEnum iconEnum = sub.Kind == FileEntryKind.Drive
						? IconNameEnum.HardDrive_Regular
						: (isCurrentBranch ? IconNameEnum.FolderOpen_Regular : IconNameEnum.Folder_Regular);

					MenuItem subItem = new() {
						Header = new TextBlock {
							Text = sub.Name,
							FontSize = 12.0,
							FontWeight = isCurrentBranch ? FontWeights.SemiBold : FontWeights.Normal,
						},
						Icon = new IconView {
							Icon = iconEnum,
							FontSize = 16.0,
						},
					};
					subItem.Click += (_, _) => BreadcrumbNavigateRequested?.Invoke(targetLoc, (Keyboard.Modifiers & ModifierKeys.Control) != 0);
					subItem.MouseUp += (_, args) => {
						if (args.ChangedButton == MouseButton.Middle) {
							menu.IsOpen = false;
							BreadcrumbNavigateRequested?.Invoke(targetLoc, true);
							args.Handled = true;
						}
					};
					_ = menu.Items.Add(subItem);
				}
			}

			menu.IsOpen = true;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private void CopyPathButton_Click(object sender, RoutedEventArgs e) {
		string text = Location.AddressText;
		if (string.IsNullOrEmpty(text)) {
			return;
		}
		try {
			Clipboard.SetDataObject(text, copy: true);
			PathCopied?.Invoke(text);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private void AddressTextBox_PreviewKeyDown(object sender, KeyEventArgs e) {
		if (e.Key == Key.Enter) {
			string submitted = AddressTextBox.Text;
			ExitEditMode();
			AddressSubmitted?.Invoke(submitted);
			e.Handled = true;
		} else if (e.Key == Key.Escape) {
			ExitEditMode();
			e.Handled = true;
		}
	}

	private void AddressTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) {
		ExitEditMode();
	}
}
