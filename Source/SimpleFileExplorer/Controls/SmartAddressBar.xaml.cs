using RW.Common.WPF.Helpers;
using SimpleFileExplorer.Strings;
using RW.Icons;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Controls;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.Utilities;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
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
	bool ShowDropdownArrow,
	Thickness SegmentPadding,
	bool UseVectorSeparator,
	string SeparatorText,
	int SeparatorFontSize,
	Thickness SeparatorMargin,
	Thickness SeparatorPadding
) {
	public Visibility VectorSeparatorVisibility => ShowDropdownArrow && UseVectorSeparator ? Visibility.Visible : Visibility.Collapsed;

	public Visibility TextSeparatorVisibility => ShowDropdownArrow && !UseVectorSeparator ? Visibility.Visible : Visibility.Collapsed;
}

public readonly record struct BreadcrumbContextMenuRequest(
	Button SegmentButton,
	ExplorerLocation Location,
	Point ScreenPixelPoint,
	bool PreferNativeShellMenu
);

/// <summary>
/// 二合一智能分段面包屑与明文路径地址栏：
/// 1. 常态展示分段可点击面包屑（左键跳转、中键新标签页打开、小箭头异步弹出子文件夹直达菜单）；
/// 2. 点击空白区/左侧图标或按 Ctrl+L / Alt+D / F4 原位切换为全选明文路径输入框，按 Enter 提交、Esc/失焦平滑切回。
/// </summary>
public readonly record struct AddressSubmitOutcome(bool Accepted, string? ErrorMessage = null);

public partial class SmartAddressBar : UserControl {
	public static readonly DependencyProperty LocationProperty = DependencyProperty.Register(
		nameof(Location),
		typeof(ExplorerLocation),
		typeof(SmartAddressBar),
		new PropertyMetadata(ExplorerLocation.ThisPc, OnLocationChanged)
	);
	private bool suppressAutoCompleteOnTextChange;
	private CancellationTokenSource? autoCompleteCts;
	private bool hasValidationError;

	public Func<string, AddressSubmitOutcome>? AddressSubmitHandler { get; set; }
	private readonly SmoothHorizontalScrollController breadcrumbSmoothScroll;

	public ExplorerLocation Location {
		get => (ExplorerLocation)GetValue(LocationProperty);
		set => SetValue(LocationProperty, value);
	}

	public bool IsEditing { get; private set; }

	public event Action<ExplorerLocation, bool>? BreadcrumbNavigateRequested;

	public event Action<BreadcrumbContextMenuRequest>? BreadcrumbContextMenuRequested;

	public event Action<string>? AddressSubmitted;

	public event Action? EditCancelled;

	public event Action<string>? PathCopied;

	public event Action<FileDropRequest>? FilesDropped;

	public event Action? ConfigureBreadcrumbStyleRequested;

	public event Action? PromptCustomBreadcrumbSeparatorRequested;

	private Button? activeDropSegmentButton;
	private Button? pendingDragSourceButton;
	private string? pendingDragDirectoryPath;
	private Point pendingDragStartPoint;
	private bool suppressNextDragSourceClick;

	public SmartAddressBar() {
		TextBoxContextMenuManager.EnsureInitialized();
		InitializeComponent();
		breadcrumbSmoothScroll = new SmoothHorizontalScrollController(BreadcrumbScroller, wheelStepScale: 0.65);
		TextBoxContextMenuManager.AttachPasteAndSubmitHandler(AddressTextBox, SubmitPastedAddress);
		TextBoxContextMenuManager.AttachContextMenuClosedCallback(AddressTextBox, OnAddressTextBoxContextMenuClosed);
		Loaded += SmartAddressBar_Loaded;
		Unloaded += SmartAddressBar_Unloaded;
		RebuildBreadcrumbVisuals();
	}

	private void SmartAddressBar_Loaded(object sender, RoutedEventArgs e) {
		AppSettingsService.Instance.SettingsChanged -= OnAppSettingsChanged;
		AppSettingsService.Instance.SettingsChanged += OnAppSettingsChanged;
		RebuildBreadcrumbVisuals();
	}

	private void SmartAddressBar_Unloaded(object sender, RoutedEventArgs e) => AppSettingsService.Instance.SettingsChanged -= OnAppSettingsChanged;

	private void OnAppSettingsChanged() {
		if (Dispatcher.CheckAccess()) {
			RebuildBreadcrumbVisuals();
		} else {
			_ = Dispatcher.BeginInvoke(RebuildBreadcrumbVisuals);
		}
	}

	private void SubmitPastedAddress(string pastedAddress) {
		if (string.IsNullOrWhiteSpace(pastedAddress)) {
			return;
		}
		SubmitAddressCore(pastedAddress);
	}

	private void OnAddressTextBoxContextMenuClosed(bool actionExecuted) => _ = Dispatcher.BeginInvoke(() => {
		if (!IsEditing
			|| AddressTextBox.IsKeyboardFocusWithin
			|| TextBoxContextMenuManager.GetIsContextMenuOpen(AddressTextBox)) {
			return;
		}
		if (actionExecuted) {
			_ = AddressTextBox.Focus();
			_ = Keyboard.Focus(AddressTextBox);
			return;
		}

		IInputElement? focused = Keyboard.FocusedElement;
		if (focused is DependencyObject focusedDep
			&& focused is not Window
			&& ViewHelper.FindVisualParent<SmartAddressBar>(focusedDep) is null) {
			ExitEditMode();
		} else {
			_ = AddressTextBox.Focus();
			_ = Keyboard.Focus(AddressTextBox);
		}
	}, DispatcherPriority.Input);

	public void EnterEditMode() {
		if (IsEditing) {
			AddressTextBox.SelectAll();
			_ = AddressTextBox.Focus();
			return;
		}

		IsEditing = true;
		suppressAutoCompleteOnTextChange = true;
		AddressTextBox.Text = Location.AddressText;
		suppressAutoCompleteOnTextChange = false;
		BreadcrumbScroller.Visibility = Visibility.Collapsed;
		AddressTextBox.Visibility = Visibility.Visible;
		GoPathButton.Visibility = Visibility.Visible;
		OuterBorder.SetResourceReference(Border.BorderBrushProperty, "Brush.Accent");

		_ = Dispatcher.BeginInvoke(() => {
			_ = AddressTextBox.Focus();
			AddressTextBox.SelectAll();
		}, DispatcherPriority.Input);
	}

	public void ExitEditMode() {
		if (!IsEditing) {
			CloseAutoCompletePopup();
			ClearValidationError();
			return;
		}

		IsEditing = false;
		CloseAutoCompletePopup();
		ClearValidationError();
		AddressTextBox.Visibility = Visibility.Collapsed;
		GoPathButton.Visibility = Visibility.Collapsed;
		BreadcrumbScroller.Visibility = Visibility.Visible;
		ApplyContextBorderBrush();
	}

	private void ApplyContextBorderBrush() {
		if (IsEditing) {
			OuterBorder.SetResourceReference(
				Border.BorderBrushProperty,
				hasValidationError ? "Brush.Danger" : "Brush.Accent"
			);
			return;
		}

		ExplorerLocation loc = Location;
		if (loc.IsArchiveLocation) {
			OuterBorder.SetResourceReference(Border.BorderBrushProperty, "Brush.Banner.Archive.Border");
		} else if (loc.Kind == LocationKind.RecycleBin) {
			OuterBorder.SetResourceReference(Border.BorderBrushProperty, "Brush.Banner.RecycleBin.Border");
		} else {
			OuterBorder.SetResourceReference(Border.BorderBrushProperty, "Brush.Border.Default");
		}
	}

	private static void OnLocationChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is SmartAddressBar bar) {
			if (bar.IsEditing) {
				bar.ExitEditMode();
			}
			bar.RebuildBreadcrumbVisuals();
		}
	}

	private void RebuildBreadcrumbVisuals() {
		ExplorerLocation loc = Location;
		LeadingIcon.Icon = ExplorerTabViewModel.ResolveLocationIcon(loc);
		string iconBrushKey = loc.IsGitLocation || loc.IsPluginLocation
			? "Brush.Accent.Text"
			: (loc.IsArchiveLocation
				? "Brush.Warning"
				: (loc.Kind == LocationKind.RecycleBin
					? "Brush.Danger"
					: (loc.Kind == LocationKind.ThisPc || loc.IsDriveRoot ? "Brush.Drive" : "Brush.Folder")));
		LeadingIcon.SetResourceReference(IconView.ForegroundProperty, iconBrushKey);
		ApplyContextBorderBrush();

		UiSpacingSettingsModel spacing = AppSettingsService.Instance.Model.UiSpacing;
		int segPadH = Math.Max(0, spacing.BreadcrumbSegmentHorizontalPadding);
		Thickness segPadding = new(segPadH, 0, segPadH, 0);
		bool useVectorSep = spacing.UseVectorBreadcrumbSeparator;
		string sepText = spacing.ResolveBreadcrumbSeparatorText();
		int sepFontSize = spacing.EffectiveBreadcrumbSeparatorSize;
		Thickness sepMargin = new(spacing.BreadcrumbSeparatorMargin, 0, spacing.BreadcrumbSeparatorMargin, 0);
		int sepPadH = Math.Max(0, spacing.BreadcrumbSeparatorPadding);
		Thickness sepPadding = new(sepPadH, 0, sepPadH, 0);

		IReadOnlyList<ExplorerBreadcrumbSegment> rawSegments = loc.GetBreadcrumbs();
		List<BreadcrumbViewItem> viewItems = new(rawSegments.Count);

		for (int i = 0; i < rawSegments.Count; i++) {
			ExplorerBreadcrumbSegment seg = rawSegments[i];
			bool canHaveSubfolders = seg.Location.Kind is LocationKind.ThisPc or LocationKind.LocalPath
				|| seg.Location.IsArchiveLocation;
			viewItems.Add(new BreadcrumbViewItem(
				Label: seg.Label,
				ToolTip: seg.Location.AddressText,
				Location: seg.Location,
				ShowDropdownArrow: canHaveSubfolders,
				SegmentPadding: segPadding,
				UseVectorSeparator: useVectorSep,
				SeparatorText: sepText,
				SeparatorFontSize: sepFontSize,
				SeparatorMargin: sepMargin,
				SeparatorPadding: sepPadding
			));
		}

		BreadcrumbItemsControl.ItemsSource = viewItems;

		_ = Dispatcher.BeginInvoke(() => {
			breadcrumbSmoothScroll.Stop();
			if (BreadcrumbItemsControl.ActualWidth <= BreadcrumbScroller.ViewportWidth) {
				BreadcrumbScroller.ScrollToLeftEnd();
			} else {
				BreadcrumbScroller.ScrollToHorizontalOffset(Math.Max(0.0, BreadcrumbItemsControl.ActualWidth - BreadcrumbScroller.ViewportWidth + 4.0));
			}
		}, DispatcherPriority.Loaded);
	}

	private void LeadingIconButton_Click(object sender, RoutedEventArgs e) {
		if (suppressNextDragSourceClick) {
			suppressNextDragSourceClick = false;
			return;
		}
		EnterEditMode();
	}

	private void LeadingIconButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
		suppressNextDragSourceClick = false;
		if (!TouchTapHoldStateMachine.IsTouchPromotedMouseEvent(e)
			&& sender is Button button
			&& Location.Kind == LocationKind.LocalPath
			&& !string.IsNullOrWhiteSpace(Location.Path)
			&& Directory.Exists(Location.Path)) {
			pendingDragSourceButton = button;
			pendingDragDirectoryPath = Location.Path;
			pendingDragStartPoint = e.GetPosition(this);
		} else {
			ClearPendingBreadcrumbDrag();
		}
	}

	private void SegmentButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
		suppressNextDragSourceClick = false;
		if (!TouchTapHoldStateMachine.IsTouchPromotedMouseEvent(e)
			&& sender is Button { Tag: BreadcrumbViewItem item } button
			&& item.Location.Kind == LocationKind.LocalPath
			&& !string.IsNullOrWhiteSpace(item.Location.Path)
			&& Directory.Exists(item.Location.Path)) {
			pendingDragSourceButton = button;
			pendingDragDirectoryPath = item.Location.Path;
			pendingDragStartPoint = e.GetPosition(this);
		} else {
			ClearPendingBreadcrumbDrag();
		}
	}

	private void BreadcrumbDragSource_PreviewMouseMove(object sender, MouseEventArgs e) {
		if (pendingDragSourceButton is null || string.IsNullOrEmpty(pendingDragDirectoryPath)) {
			return;
		}

		if (e.LeftButton != MouseButtonState.Pressed) {
			ClearPendingBreadcrumbDrag();
			return;
		}

		Point cur = e.GetPosition(this);
		if (Math.Abs(cur.X - pendingDragStartPoint.X) < ExplorerDropHelper.TouchSafeDragThresholdDip
			&& Math.Abs(cur.Y - pendingDragStartPoint.Y) < ExplorerDropHelper.TouchSafeDragThresholdDip) {
			return;
		}

		Button dragSource = pendingDragSourceButton;
		string dirPath = pendingDragDirectoryPath;
		ClearPendingBreadcrumbDrag();
		suppressNextDragSourceClick = true;

		if (dragSource.IsMouseCaptured) {
			dragSource.ReleaseMouseCapture();
		}

		DataObject dataObj = ExplorerDropHelper.CreateDirectoryReferenceDataObject(dirPath);
		_ = DragDrop.DoDragDrop(dragSource, dataObj, DragDropEffects.Link | DragDropEffects.Copy);
		suppressNextDragSourceClick = false;
		e.Handled = true;
	}

	private void BreadcrumbDragSource_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => ClearPendingBreadcrumbDrag();

	private void ClearPendingBreadcrumbDrag() {
		pendingDragSourceButton = null;
		pendingDragDirectoryPath = null;
	}

	private void BlankArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
		if (e.OriginalSource is DependencyObject src) {
			// 若点击来自具体的分段 Button，交由 Button 自身处理
			Button? hitBtn = ViewHelper.FindVisualParent<Button>(src);
			if (hitBtn is not null) {
				return;
			}
		}

		EnterEditMode();
		e.Handled = true;
	}

	private void BlankArea_MouseRightButtonUp(object sender, MouseButtonEventArgs e) {
		if (!ReferenceEquals(sender, LeadingIcon.Parent) && e.OriginalSource is DependencyObject src) {
			Button? hitBtn = ViewHelper.FindVisualParent<Button>(src);
			if (hitBtn is not null && hitBtn.Tag is BreadcrumbViewItem) {
				return;
			}
		}

		OpenAddressBarBlankContextMenu();
		e.Handled = true;
	}

	private void OpenAddressBarBlankContextMenu() {
		string? clipboardSingleLine = TextBoxContextMenuManager.TryReadClipboardText(singleLineTrimmed: true);
		string currentAddress = Location.AddressText;

		ContextMenu menu = new() {
			PlacementTarget = OuterBorder,
			Placement = PlacementMode.MousePoint,
		};

		_ = menu.Items.Add(TextBoxContextMenuManager.CreateMenuItem(
			AppStrings.TextBoxMenu_PasteAndGo,
			null,
			IconNameEnum.FolderArrowRight_Regular,
			isEnabled: !string.IsNullOrWhiteSpace(clipboardSingleLine),
			() => {
				string? latest = TextBoxContextMenuManager.TryReadClipboardText(singleLineTrimmed: true) ?? clipboardSingleLine;
				if (!string.IsNullOrWhiteSpace(latest)) {
					SubmitPastedAddress(latest);
				}
			}
		));

		_ = menu.Items.Add(TextBoxContextMenuManager.CreateMenuItem(
			AppStrings.AddressBar_Menu_CopyFullPath,
			null,
			IconNameEnum.Copy_Regular,
			isEnabled: !string.IsNullOrEmpty(currentAddress),
			() => {
				try {
					Clipboard.SetDataObject(currentAddress, copy: true);
					PathCopied?.Invoke(currentAddress);
				} catch (Exception ex) {
					Debug.WriteLine(ex);
				}
			}
		));

		_ = menu.Items.Add(new Separator());

		string editAddressGesture = KeyboardShortcutService.Instance.GetPrimaryDisplayText(ShortcutActionIds.NavFocusAddress);
		_ = menu.Items.Add(TextBoxContextMenuManager.CreateMenuItem(
			AppStrings.AddressBar_Menu_EditAddress,
			string.IsNullOrEmpty(editAddressGesture) ? null : editAddressGesture,
			IconNameEnum.Edit_Regular,
			isEnabled: true,
			EnterEditMode
		));

		if (ConfigureBreadcrumbStyleRequested is not null) {
			_ = menu.Items.Add(new Separator());
			_ = menu.Items.Add(TextBoxContextMenuManager.CreateMenuItem(
				AppStrings.AddressBar_Menu_BreadcrumbStyle,
				null,
				IconNameEnum.Options_Regular,
				isEnabled: true,
				() => ConfigureBreadcrumbStyleRequested?.Invoke()
			));
		}

		menu.IsOpen = true;
	}

	private void BreadcrumbScroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e) {
		if (breadcrumbSmoothScroll.HandleMouseWheel(e.Delta)) {
			e.Handled = true;
		}
	}

	private void SegmentButton_Click(object sender, RoutedEventArgs e) {
		if (suppressNextDragSourceClick) {
			suppressNextDragSourceClick = false;
			return;
		}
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

	private bool shiftHeldOnSegmentRightDown;

	private void SegmentButton_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e) => shiftHeldOnSegmentRightDown = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

	private void SegmentButton_MouseRightButtonUp(object sender, MouseButtonEventArgs e) {
		bool shiftHeld = shiftHeldOnSegmentRightDown || (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
		shiftHeldOnSegmentRightDown = false;
		if (sender is Button { Tag: BreadcrumbViewItem item } button) {
			Point screenPixels;
			try {
				screenPixels = button.PointToScreen(e.GetPosition(button));
			} catch {
				screenPixels = e.GetPosition(button);
			}
			BreadcrumbContextMenuRequested?.Invoke(new BreadcrumbContextMenuRequest(
				SegmentButton: button,
				Location: item.Location,
				ScreenPixelPoint: screenPixels,
				PreferNativeShellMenu: shiftHeld
			));
			e.Handled = true;
		}
	}

	private void SegmentDropdownButton_MouseRightButtonUp(object sender, MouseButtonEventArgs e) {
		if (sender is Button separatorButton) {
			OpenBreadcrumbSeparatorContextMenu(separatorButton);
			e.Handled = true;
		}
	}

	private void OpenBreadcrumbSeparatorContextMenu(Button separatorButton) {
		UiSpacingSettingsModel spacing = AppSettingsService.Instance.Model.UiSpacing;
		ContextMenu menu = new() {
			PlacementTarget = separatorButton,
			Placement = PlacementMode.Bottom,
		};

		// 1. 分隔符号选择
		string currentStylePreview = spacing.BreadcrumbSeparatorStyle == BreadcrumbSeparatorStyle.ChevronIcon
			? AppStrings.AddressBar_Menu_Vector
			: spacing.ResolveBreadcrumbSeparatorText();
		MenuItem symbolSub = CreateSubmenuItem(AppStrings.AddressBar_Menu_SeparatorSymbol, currentStylePreview, IconNameEnum.ChevronRight_Regular);
		(BreadcrumbSeparatorStyle Style, string Label)[] styleChoices = [
			(BreadcrumbSeparatorStyle.ChevronIcon, AppStrings.AddressBar_Menu_VectorChevron),
			(BreadcrumbSeparatorStyle.Slash, "/"),
			(BreadcrumbSeparatorStyle.Backslash, "\\"),
			(BreadcrumbSeparatorStyle.SingleAngle, "›"),
			(BreadcrumbSeparatorStyle.DoubleAngle, "»"),
			(BreadcrumbSeparatorStyle.AsciiGreater, ">"),
			(BreadcrumbSeparatorStyle.Triangle, "▸"),
			(BreadcrumbSeparatorStyle.Arrow, "→"),
			(BreadcrumbSeparatorStyle.Dot, "•"),
		];
		foreach ((BreadcrumbSeparatorStyle styleVal, string label) in styleChoices) {
			BreadcrumbSeparatorStyle capturedStyle = styleVal;
			bool isChecked = spacing.BreadcrumbSeparatorStyle == capturedStyle;
			_ = symbolSub.Items.Add(CreateOptionMenuItem(
				label,
				null,
				isChecked,
				() => ApplySpacingMutation(s => s.BreadcrumbSeparatorStyle = capturedStyle)
			));
		}
		_ = symbolSub.Items.Add(new Separator());
		bool isCustomActive = spacing.BreadcrumbSeparatorStyle == BreadcrumbSeparatorStyle.CustomText;
		string? customBadge = isCustomActive ? spacing.ResolveBreadcrumbSeparatorText() : null;
		_ = symbolSub.Items.Add(CreateOptionMenuItem(
			AppStrings.AddressBar_Menu_CustomSymbol,
			customBadge,
			isCustomActive,
			() => {
				if (PromptCustomBreadcrumbSeparatorRequested is not null) {
					PromptCustomBreadcrumbSeparatorRequested.Invoke();
				} else {
					ConfigureBreadcrumbStyleRequested?.Invoke();
				}
			}
		));
		_ = menu.Items.Add(symbolSub);

		// 2. 符号字号（严格偶数字号 10..20）
		int curSize = spacing.EffectiveBreadcrumbSeparatorSize;
		MenuItem sizeSub = CreateSubmenuItem(AppStrings.AddressBar_Menu_SymbolFontSize, $"{curSize} px", IconNameEnum.TextFontSize_Regular);
		int[] evenSizes = [10, 12, 14, 16, 18, 20];
		foreach (int sz in evenSizes) {
			int capturedSize = sz;
			_ = sizeSub.Items.Add(CreateOptionMenuItem(
				$"{capturedSize} px",
				null,
				curSize == capturedSize,
				() => ApplySpacingMutation(s => s.BreadcrumbSeparatorSize = capturedSize)
			));
		}
		_ = menu.Items.Add(sizeSub);

		// 3. 符号左右外边距（支持负值紧凑排布）
		int curMargin = spacing.BreadcrumbSeparatorMargin;
		MenuItem marginSub = CreateSubmenuItem(AppStrings.AddressBar_Menu_SymbolMargin, $"{curMargin} px", IconNameEnum.ArrowBidirectionalLeftRight_Regular);
		int[] marginPresets = [-4, -2, -1, 0, 2, 4, 6, 8];
		foreach (int mg in marginPresets) {
			int capturedMargin = mg;
			_ = marginSub.Items.Add(CreateOptionMenuItem(
				$"{capturedMargin} px",
				null,
				curMargin == capturedMargin,
				() => ApplySpacingMutation(s => s.BreadcrumbSeparatorMargin = capturedMargin)
			));
		}
		_ = menu.Items.Add(marginSub);

		// 4. 符号热区内边距
		int curPad = spacing.BreadcrumbSeparatorPadding;
		MenuItem padSub = CreateSubmenuItem(AppStrings.AddressBar_Menu_SymbolPadding, $"{curPad} px", IconNameEnum.PaddingLeft_Regular);
		int[] padPresets = [0, 1, 2, 3, 4, 6, 8];
		foreach (int pd in padPresets) {
			int capturedPad = pd;
			_ = padSub.Items.Add(CreateOptionMenuItem(
				$"{capturedPad} px",
				null,
				curPad == capturedPad,
				() => ApplySpacingMutation(s => s.BreadcrumbSeparatorPadding = capturedPad)
			));
		}
		_ = menu.Items.Add(padSub);

		// 5. 分段文字左右内边距
		int curSegPad = spacing.BreadcrumbSegmentHorizontalPadding;
		MenuItem segPadSub = CreateSubmenuItem(AppStrings.AddressBar_Menu_SegmentPadding, $"{curSegPad} px", IconNameEnum.AutoFitWidth_Regular);
		int[] segPadPresets = [2, 4, 6, 8, 10, 12];
		foreach (int spd in segPadPresets) {
			int capturedSegPad = spd;
			_ = segPadSub.Items.Add(CreateOptionMenuItem(
				$"{capturedSegPad} px",
				null,
				curSegPad == capturedSegPad,
				() => ApplySpacingMutation(s => s.BreadcrumbSegmentHorizontalPadding = capturedSegPad)
			));
		}
		_ = menu.Items.Add(segPadSub);

		_ = menu.Items.Add(new Separator());
		_ = menu.Items.Add(TextBoxContextMenuManager.CreateMenuItem(
			AppStrings.Common_RestoreDefaults,
			null,
			IconNameEnum.ArrowCounterclockwise_Regular,
			isEnabled: true,
			() => ApplySpacingMutation(s => {
				s.BreadcrumbSeparatorStyle = BreadcrumbSeparatorStyle.ChevronIcon;
				s.BreadcrumbSeparatorSize = 12;
				s.BreadcrumbSeparatorMargin = 0;
				s.BreadcrumbSeparatorPadding = 3;
				s.BreadcrumbSegmentHorizontalPadding = 6;
			})
		));

		if (ConfigureBreadcrumbStyleRequested is not null) {
			_ = menu.Items.Add(TextBoxContextMenuManager.CreateMenuItem(
				AppStrings.AddressBar_Menu_PaddingSettings,
				null,
				IconNameEnum.Options_Regular,
				isEnabled: true,
				() => ConfigureBreadcrumbStyleRequested?.Invoke()
			));
		}

		menu.IsOpen = true;
	}

	private static void ApplySpacingMutation(Action<UiSpacingSettingsModel> mutate) {
		UiSpacingSettingsModel spacing = AppSettingsService.Instance.Model.UiSpacing;
		mutate(spacing);
		spacing.Preset = UiDensityPreset.Custom;
		spacing.NormalizeInPlace();
		AppSettingsService.Instance.SaveAndNotify();
	}

	private static MenuItem CreateSubmenuItem(string title, string? rightSummary, IconNameEnum icon) => new() {
		Header = new TextBlock {
			Text = title,
			FontSize = 12.0,
		},
		InputGestureText = rightSummary ?? string.Empty,
		Icon = new IconView {
			Icon = icon,
			FontSize = 16.0,
		},
	};

	private static MenuItem CreateOptionMenuItem(string label, string? gesture, bool isChecked, Action onClick) {
		IconView? checkIcon = isChecked
			? new IconView { Icon = IconNameEnum.Checkmark_Regular, FontSize = 16.0 }
			: null;
		checkIcon?.SetResourceReference(IconView.ForegroundProperty, "Brush.Accent.Text");
		MenuItem item = new() {
			Header = new TextBlock {
				Text = label,
				FontSize = 12.0,
				FontWeight = isChecked ? FontWeights.SemiBold : FontWeights.Normal,
			},
			InputGestureText = gesture ?? string.Empty,
			Icon = checkIcon,
		};
		item.Click += (_, _) => onClick();
		return item;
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
					Header = new TextBlock { Text = AppStrings.AddressBar_Menu_NoSubfolders, FontSize = 12.0 },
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

	private void AddressTextBox_TextChanged(object sender, TextChangedEventArgs e) {
		if (!IsEditing || suppressAutoCompleteOnTextChange) {
			return;
		}
		if (hasValidationError) {
			ClearValidationError();
		}
		_ = RefreshAutoCompleteSuggestionsAsync(AddressTextBox.Text, forceShowRecentsWhenUnchanged: false);
	}

	private void AddressTextBox_PreviewKeyDown(object sender, KeyEventArgs e) {
		Key actualKey = e.Key == Key.System ? e.SystemKey : e.Key;

		if (actualKey == Key.Down) {
			if (!AutoCompletePopup.IsOpen || AutoCompleteListBox.Items.Count == 0) {
				bool showRecent = string.Equals(AddressTextBox.Text, Location.AddressText, StringComparison.OrdinalIgnoreCase);
				_ = RefreshAutoCompleteSuggestionsAsync(showRecent ? string.Empty : AddressTextBox.Text, forceShowRecentsWhenUnchanged: true);
			} else {
				int next = AutoCompleteListBox.SelectedIndex + 1;
				if (next >= AutoCompleteListBox.Items.Count) {
					next = 0;
				}
				AutoCompleteListBox.SelectedIndex = next;
				AutoCompleteListBox.ScrollIntoView(AutoCompleteListBox.SelectedItem);
			}
			e.Handled = true;
			return;
		}

		if (actualKey == Key.Up) {
			if (AutoCompletePopup.IsOpen && AutoCompleteListBox.Items.Count > 0) {
				int prev = AutoCompleteListBox.SelectedIndex <= 0
					? (AutoCompleteListBox.Items.Count - 1)
					: (AutoCompleteListBox.SelectedIndex - 1);
				AutoCompleteListBox.SelectedIndex = prev;
				AutoCompleteListBox.ScrollIntoView(AutoCompleteListBox.SelectedItem);
				e.Handled = true;
				return;
			}
		}

		if (actualKey == Key.Tab && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift)) == 0) {
			if (AutoCompletePopup.IsOpen && AutoCompleteListBox.Items.Count > 0) {
				int targetIdx = AutoCompleteListBox.SelectedIndex >= 0 ? AutoCompleteListBox.SelectedIndex : 0;
				if (AutoCompleteListBox.Items[targetIdx] is AddressSuggestionItem suggestion) {
					suppressAutoCompleteOnTextChange = true;
					AddressTextBox.Text = suggestion.CompletionText;
					AddressTextBox.CaretIndex = AddressTextBox.Text.Length;
					suppressAutoCompleteOnTextChange = false;
					_ = RefreshAutoCompleteSuggestionsAsync(AddressTextBox.Text, forceShowRecentsWhenUnchanged: false);
					e.Handled = true;
					return;
				}
			}
		}

		if (actualKey == Key.Enter) {
			SubmitCurrentEditAddress();
			e.Handled = true;
			return;
		}

		if (actualKey == Key.Escape) {
			if (ErrorHintPopup.IsOpen) {
				ClearValidationError();
			} else if (AutoCompletePopup.IsOpen) {
				CloseAutoCompletePopup();
			} else {
				ExitEditMode();
				EditCancelled?.Invoke();
			}
			e.Handled = true;
		}
	}

	private void GoPathButton_Click(object sender, RoutedEventArgs e) {
		if (!IsEditing) {
			return;
		}
		SubmitCurrentEditAddress();
		e.Handled = true;
	}

	private void SubmitCurrentEditAddress() {
		string submitted = (AutoCompletePopup.IsOpen && AutoCompleteListBox.SelectedItem is AddressSuggestionItem chosen)
			? chosen.FullPath
			: AddressTextBox.Text;
		SubmitAddressCore(submitted);
	}

	private void SuggestionRow_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
		if (sender is FrameworkElement { DataContext: AddressSuggestionItem item }) {
			SubmitAddressCore(item.FullPath);
			e.Handled = true;
		}
	}

	private void SubmitAddressCore(string rawAddress) {
		if (string.IsNullOrWhiteSpace(rawAddress)) {
			ExitEditMode();
			return;
		}

		if (AddressSubmitHandler is not null) {
			AddressSubmitOutcome outcome = AddressSubmitHandler(rawAddress);
			if (!outcome.Accepted) {
				string hint = string.IsNullOrWhiteSpace(outcome.ErrorMessage)
					? LocalizationManager.FormatText(AppStrings.AddressBar_Error_CannotOpenPathFormat, rawAddress.Trim())
					: outcome.ErrorMessage;
				ShowValidationError(hint);
				return;
			}
			ClearValidationError();
			ExitEditMode();
			return;
		}

		ClearValidationError();
		ExitEditMode();
		AddressSubmitted?.Invoke(rawAddress);
	}

	public void ShowValidationError(string errorMessage) {
		CloseAutoCompletePopup();
		hasValidationError = true;
		ErrorHintText.Text = errorMessage;
		OuterBorder.SetResourceReference(Border.BorderBrushProperty, "Brush.Danger");
		ErrorHintPopup.IsOpen = true;

		if (IsEditing) {
			_ = AddressTextBox.Focus();
			_ = Keyboard.Focus(AddressTextBox);
		}
	}

	public void ClearValidationError() {
		if (!hasValidationError && !ErrorHintPopup.IsOpen) {
			return;
		}
		hasValidationError = false;
		if (ErrorHintPopup.IsOpen) {
			ErrorHintPopup.IsOpen = false;
		}
		ApplyContextBorderBrush();
	}

	private void DismissErrorHintButton_Click(object sender, RoutedEventArgs e) {
		ClearValidationError();
		if (IsEditing) {
			_ = AddressTextBox.Focus();
			_ = Keyboard.Focus(AddressTextBox);
		}
		e.Handled = true;
	}

	private async Task RefreshAutoCompleteSuggestionsAsync(string queryText, bool forceShowRecentsWhenUnchanged) {
		_ = forceShowRecentsWhenUnchanged;
		autoCompleteCts?.Cancel();
		autoCompleteCts?.Dispose();
		CancellationTokenSource cts = new();
		autoCompleteCts = cts;
		CancellationToken token = cts.Token;

		try {
			bool showHidden = AppSettingsService.Instance.Model.ShowHiddenItems;
			IReadOnlyList<AddressSuggestionItem> items = await AddressAutoCompleteService.Instance.QuerySuggestionsAsync(
				queryText,
				includeHidden: showHidden,
				maxResults: 14,
				cancellationToken: token
			);

			if (token.IsCancellationRequested || !IsEditing) {
				return;
			}

			if (items.Count == 0) {
				CloseAutoCompletePopup();
				return;
			}

			ClearValidationError();
			AutoCompleteListBox.ItemsSource = items;
			AutoCompleteListBox.SelectedIndex = -1;
			AutoCompletePopup.IsOpen = true;
		} catch (OperationCanceledException) {
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private void CloseAutoCompletePopup() {
		autoCompleteCts?.Cancel();
		autoCompleteCts?.Dispose();
		autoCompleteCts = null;
		if (AutoCompletePopup.IsOpen) {
			AutoCompletePopup.IsOpen = false;
		}
		AutoCompleteListBox.SelectedIndex = -1;
		AutoCompleteListBox.ItemsSource = null;
	}

	private void AddressTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) {
		if (TextBoxContextMenuManager.GetIsContextMenuOpen(AddressTextBox)) {
			CloseAutoCompletePopup();
			ClearValidationError();
			return;
		}
		ExitEditMode();
	}

	private void SegmentButton_DragEnter(object sender, DragEventArgs e) => EvaluateSegmentIncomingDrag(sender as Button, e);

	private void SegmentButton_DragOver(object sender, DragEventArgs e) => EvaluateSegmentIncomingDrag(sender as Button, e);

	private void SegmentButton_DragLeave(object sender, DragEventArgs e) => ClearSegmentDropHighlight();

	private void SegmentButton_Drop(object sender, DragEventArgs e) {
		ClearSegmentDropHighlight();
		if (sender is not Button { Tag: BreadcrumbViewItem seg }) {
			e.Effects = DragDropEffects.None;
			e.Handled = true;
			return;
		}

		if (seg.Location.Kind == LocationKind.RecycleBin) {
			DragDropEffects rbEffects = ExplorerDropHelper.ResolveRecycleBinDropEffect(e.Data, e.AllowedEffects, out List<string> rbSources);
			e.Effects = rbEffects;
			e.Handled = true;
			if (rbEffects != DragDropEffects.None && rbSources.Count > 0) {
				FilesDropped?.Invoke(new FileDropRequest(
					SourcePaths: rbSources,
					TargetDirectory: ExplorerLocation.CanonicalRecycleBin,
					IsMove: true,
					TargetIsRecycleBin: true
				));
			}
			return;
		}

		string? targetDir = seg.Location.Kind == LocationKind.LocalPath ? seg.Location.Path : null;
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
			FilesDropped?.Invoke(new FileDropRequest(
				SourcePaths: sourcePaths,
				TargetDirectory: targetDir,
				IsMove: resolved == DragDropEffects.Move
			));
		}
	}

	private void EvaluateSegmentIncomingDrag(Button? btn, DragEventArgs e) {
		if (btn is not { Tag: BreadcrumbViewItem seg }) {
			ClearSegmentDropHighlight();
			e.Effects = DragDropEffects.None;
			e.Handled = true;
			return;
		}

		DragDropEffects resolved;
		if (seg.Location.Kind == LocationKind.RecycleBin) {
			resolved = ExplorerDropHelper.ResolveRecycleBinDropEffect(e.Data, e.AllowedEffects, out _);
		} else {
			string? targetDir = seg.Location.Kind == LocationKind.LocalPath ? seg.Location.Path : null;
			resolved = ExplorerDropHelper.ResolveDropEffect(e.Data, e.KeyStates, e.AllowedEffects, targetDir, out _);
		}

		if (resolved != DragDropEffects.None) {
			if (!ReferenceEquals(activeDropSegmentButton, btn)) {
				ClearSegmentDropHighlight();
				activeDropSegmentButton = btn;
				btn.SetResourceReference(BackgroundProperty, "Brush.Surface.Selected");
			}
		} else {
			ClearSegmentDropHighlight();
		}

		e.Effects = resolved;
		e.Handled = true;
	}

	private void ClearSegmentDropHighlight() {
		activeDropSegmentButton?.Background = Brushes.Transparent;
		activeDropSegmentButton = null;
	}
}
