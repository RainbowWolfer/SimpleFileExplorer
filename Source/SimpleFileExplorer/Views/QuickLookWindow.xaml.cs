using RW.Common.WPF.Helpers;
using SimpleFileExplorer.Strings;
using RW.Icons;
using SimpleFileExplorer.Framework.Controls;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace SimpleFileExplorer.Views;

public partial class QuickLookWindow : WindowBase {
	private readonly FilePreviewPaneViewModel previewVm;
	private FileEntry? currentEntry;
	private bool isClosingSafe;

	public event Action<int>? StepSelectionRequested;

	public event Action<FileEntry>? OpenCurrentRequested;

	public event Action<string>? StatusNotificationRequested;

	public QuickLookWindow() {
		InitializeComponent();

		previewVm = new FilePreviewPaneViewModel {
			DockPosition = PreviewPaneDockPosition.Bottom,
			IsFloatingQuickLookMode = true,
			IsOpen = true,
		};
		previewVm.SyncDefaultWordWrapFromSettings();
		previewVm.AttachStatusNotificationHandler(msg => StatusNotificationRequested?.Invoke(msg));
		previewVm.AttachCloseHandler(CloseSafely);

		PreviewPaneControl.DataContext = previewVm;
		PreviewPaneControl.ForwardedMediaHostKeyDown += OnForwardedMediaHostKeyDown;
		PreviewPaneControl.FocusReturnRequested += () => _ = Focus();
		StateChanged += OnQuickLookStateChanged;
	}

	internal static Rect ComputeCenteredBounds(
		Rect ownerBounds,
		Rect workArea,
		double? rememberedWidth = null,
		double? rememberedHeight = null
	) {
		double maxW = Math.Max(520.0, workArea.Width - 48.0);
		double maxH = Math.Max(380.0, workArea.Height - 48.0);
		double defaultW = Math.Clamp(ownerBounds.Width * 0.78, 720.0, 1180.0);
		double defaultH = Math.Clamp(ownerBounds.Height * 0.80, 520.0, 820.0);

		double targetW = Math.Clamp(rememberedWidth ?? defaultW, 520.0, maxW);
		double targetH = Math.Clamp(rememberedHeight ?? defaultH, 380.0, maxH);

		double centerX = ownerBounds.Width > 0.0
			? ownerBounds.Left + (ownerBounds.Width / 2.0)
			: workArea.Left + (workArea.Width / 2.0);
		double centerY = ownerBounds.Height > 0.0
			? ownerBounds.Top + (ownerBounds.Height / 2.0)
			: workArea.Top + (workArea.Height / 2.0);

		double left = Math.Clamp(centerX - (targetW / 2.0), workArea.Left + 12.0, Math.Max(workArea.Left + 12.0, workArea.Right - targetW - 12.0));
		double top = Math.Clamp(centerY - (targetH / 2.0), workArea.Top + 12.0, Math.Max(workArea.Top + 12.0, workArea.Bottom - targetH - 12.0));
		return new Rect(Math.Round(left), Math.Round(top), Math.Round(targetW), Math.Round(targetH));
	}

	public void PositionCenteredOver(Window owner, double? rememberedWidth = null, double? rememberedHeight = null) {
		Rect ownerBounds = owner.WindowState == WindowState.Maximized
			? SystemParameters.WorkArea
			: new Rect(owner.Left, owner.Top, owner.ActualWidth > 0 ? owner.ActualWidth : owner.Width, owner.ActualHeight > 0 ? owner.ActualHeight : owner.Height);
		Rect bounds = ComputeCenteredBounds(ownerBounds, SystemParameters.WorkArea, rememberedWidth, rememberedHeight);
		Left = bounds.Left;
		Top = bounds.Top;
		Width = bounds.Width;
		Height = bounds.Height;
	}

	public void UpdatePreviewTarget(FileEntry? entry, int zeroBasedIndex, int totalCount) {
		currentEntry = entry;
		Title = entry is FileEntry target && target.Name.Length > 0 ? LocalizationManager.FormatText(AppStrings.QuickLook_WindowTitleNamedFormat, target.Name) : AppStrings.Ctx_QuickLook;

		if (totalCount > 1 && zeroBasedIndex >= 0 && zeroBasedIndex < totalCount) {
			QuickLookIndexText.Text = $"{zeroBasedIndex + 1} / {totalCount}";
			QuickLookIndexText.Visibility = Visibility.Visible;
			QuickLookPrevButton.IsEnabled = zeroBasedIndex > 0;
			QuickLookNextButton.IsEnabled = zeroBasedIndex < totalCount - 1;
		} else {
			QuickLookIndexText.Visibility = Visibility.Collapsed;
			QuickLookPrevButton.IsEnabled = false;
			QuickLookNextButton.IsEnabled = false;
		}

		QuickLookOpenExternalButton.IsEnabled = entry is not null && entry.Value.Kind != FileEntryKind.Drive;
		previewVm.UpdateTargetEntry(entry);
	}

	public void ReleaseHandlesUnderPaths(IReadOnlyList<string> normalizedPaths) =>
		previewVm.ReleasePreviewHandlesUnderPaths(normalizedPaths);

	public void CloseSafely() {
		if (isClosingSafe) {
			return;
		}
		isClosingSafe = true;
		try {
			Close();
		} catch {
		}
	}

	protected override void OnClosing(CancelEventArgs e) {
		isClosingSafe = true;
		try {
			PreviewPaneControl.DisposeMediaResources();
		} catch {
		}
		try {
			previewVm.Dispose();
		} catch {
		}
		base.OnClosing(e);
	}

	private void OnQuickLookStateChanged(object? sender, EventArgs e) {
		QuickLookMaxRestoreIcon.Icon = WindowState == WindowState.Maximized
			? IconNameEnum.SquareMultiple_Regular
			: IconNameEnum.Maximize_Regular;
	}

	private void OnForwardedMediaHostKeyDown(object? sender, KeyEventArgs e) {
		if (HandleNavigationKey(e.Key, Keyboard.Modifiers, isTextInputFocused: false)) {
			e.Handled = true;
		}
	}

	private void QuickLookWindow_PreviewKeyDown(object sender, KeyEventArgs e) {
		Key actualKey = e.Key switch {
			Key.System => e.SystemKey,
			Key.ImeProcessed => e.ImeProcessedKey,
			Key.DeadCharProcessed => e.DeadCharProcessedKey,
			_ => e.Key,
		};
		ModifierKeys mods = Keyboard.Modifiers;
		DependencyObject? focusedObj = Keyboard.FocusedElement as DependencyObject;
		bool isTextInputFocused = focusedObj is TextBoxBase
			|| ViewHelper.FindVisualParent<TextBoxBase>(focusedObj) is not null;

		if (HandleNavigationKey(actualKey, mods, isTextInputFocused)) {
			e.Handled = true;
		}
	}

	private bool HandleNavigationKey(Key key, ModifierKeys mods, bool isTextInputFocused) {
		if (isTextInputFocused) {
			return false;
		}

		if (mods == ModifierKeys.None) {
			if (key is Key.Space or Key.Escape) {
				CloseSafely();
				return true;
			}
			if (key == Key.Up) {
				StepSelectionRequested?.Invoke(-1);
				return true;
			}
			if (key == Key.Down) {
				StepSelectionRequested?.Invoke(1);
				return true;
			}
			if (key == Key.Left && previewVm.ActiveKind is not (FilePreviewKind.PdfDocument or FilePreviewKind.MediaVideo or FilePreviewKind.MediaAudio)) {
				StepSelectionRequested?.Invoke(-1);
				return true;
			}
			if (key == Key.Right && previewVm.ActiveKind is not (FilePreviewKind.PdfDocument or FilePreviewKind.MediaVideo or FilePreviewKind.MediaAudio)) {
				StepSelectionRequested?.Invoke(1);
				return true;
			}
			if (key == Key.Enter && currentEntry is FileEntry target && target.Kind != FileEntryKind.Drive) {
				OpenCurrentRequested?.Invoke(target);
				CloseSafely();
				return true;
			}
		}

		if (KeyboardShortcutService.Instance.TryResolveAction(mods, key, isTextInputFocused: false, out string actionId)
			&& string.Equals(actionId, ShortcutActionIds.PreviewQuickLook, StringComparison.Ordinal)) {
			CloseSafely();
			return true;
		}

		return false;
	}

	private void QuickLookPrevButton_Click(object sender, RoutedEventArgs e) => StepSelectionRequested?.Invoke(-1);

	private void QuickLookNextButton_Click(object sender, RoutedEventArgs e) => StepSelectionRequested?.Invoke(1);

	private void QuickLookOpenExternalButton_Click(object sender, RoutedEventArgs e) {
		if (currentEntry is FileEntry target && target.Kind != FileEntryKind.Drive) {
			OpenCurrentRequested?.Invoke(target);
			CloseSafely();
		}
	}

	private void QuickLookMaxRestoreButton_Click(object sender, RoutedEventArgs e) =>
		WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

	private void QuickLookCloseButton_Click(object sender, RoutedEventArgs e) => CloseSafely();
}
