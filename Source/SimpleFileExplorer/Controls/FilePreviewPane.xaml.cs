using FlyleafLib;
using FlyleafLib.Controls.WPF;
using FlyleafLib.MediaFramework.MediaStream;
using FlyleafLib.MediaPlayer;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Services;
using SimpleFileExplorer.Strings;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace SimpleFileExplorer.Controls;

public partial class FilePreviewPane : UserControl {
	private FilePreviewPaneViewModel? attachedVm;

	private FlyleafHost? mediaFlyleafHost;
	private Player? mediaPlayer;
	private FileStream? activeMediaStream;
	private MediaPreviewData? activeMediaData;
	private int mediaLoadToken;
	private bool isScrubbingSeek;
	private bool pendingLoopPlay;
	private bool pendingPlayAfterSeek;
	private bool mediaDisposed;
	private Window? hookedSurfaceWindow;
	private Window? hookedOverlayWindow;
	private Window? lastKnownHostWindow;
	private readonly DispatcherTimer mediaProgressTimer;
	private readonly List<int> findMatchOffsets = [];
	private readonly List<HexByteRange> hexFindMatches = [];
	private readonly List<SyntaxLanguageOptionItem> allLanguageOptions = [];

	private sealed record SyntaxLanguageOptionItem(
		string? OverrideId,
		string DisplayName,
		string ShortLabel,
		string CheckMark
	);

	internal IReadOnlyList<int> DebugFindMatchOffsets => findMatchOffsets;

	internal int DebugCurrentFindMatchIndex { get; private set; } = -1;

	public event EventHandler<KeyEventArgs>? ForwardedMediaHostKeyDown;

	public event Action? FocusReturnRequested;

	public FilePreviewPane() {
		InitializeComponent();
		PreviewLanguagePopup.CustomPopupPlacementCallback = PlaceLanguagePopupWithinBounds;
		PreviewImageZoomPopup.CustomPopupPlacementCallback = PlaceImageZoomPopupWithinBounds;
		PreviewImageCanvas.ViewportStateChanged += OnPreviewImageViewportStateChanged;
		PreviewImageCanvas.GifPlaybackStateChanged += OnPreviewImageGifStateChanged;
		PreviewImageCanvas.CopyImageRequested += OnPreviewImageCopyRequested;
		mediaProgressTimer = new DispatcherTimer(
			TimeSpan.FromMilliseconds(100),
			DispatcherPriority.Normal,
			OnMediaProgressTick,
			Dispatcher
		) {
			IsEnabled = false,
		};

		DataContextChanged += OnDataContextChanged;
		Loaded += OnPaneLoaded;
		IsVisibleChanged += OnPaneIsVisibleChanged;
		SizeChanged += OnPaneSizeChanged;
		Unloaded += OnPaneUnloaded;
	}

	private void OnPaneLoaded(object sender, RoutedEventArgs e) {
		ApplyHeaderCompactness();
		if (Window.GetWindow(this) is { } hostWindow) {
			lastKnownHostWindow = hostWindow;
		}
		if (mediaFlyleafHost is not null) {
			AttachSurfaceHooks();
			if (IsVisible && activeMediaData is { IsVideo: true, IsArchiveEntry: false } && string.IsNullOrEmpty(attachedVm?.MediaPlaybackError)) {
				ShowMediaSurface();
			}
		}
	}

	private void PreviewLanguagePillButton_Click(object sender, RoutedEventArgs e) {
		DockPageSwitcherPopup.IsOpen = false;
		PreviewImageZoomPopup.IsOpen = false;
		PreviewLanguagePopup.IsOpen = !PreviewLanguagePopup.IsOpen;
	}

	private void DockPageDropdownButton_Click(object sender, RoutedEventArgs e) {
		PreviewLanguagePopup.IsOpen = false;
		PreviewImageZoomPopup.IsOpen = false;
		DockPageSwitcherPopup.IsOpen = !DockPageSwitcherPopup.IsOpen;
	}

	private void PreviewImageZoomPopupButton_Click(object sender, RoutedEventArgs e) {
		PreviewLanguagePopup.IsOpen = false;
		DockPageSwitcherPopup.IsOpen = false;
		PreviewImageZoomPopup.IsOpen = !PreviewImageZoomPopup.IsOpen;
	}

	private void ZoomOptionFitWindowButton_Click(object sender, RoutedEventArgs e) {
		attachedVm?.FitImageCommand.Execute(null);
		PreviewImageZoomPopup.IsOpen = false;
	}

	private void ZoomOptionFitWidthButton_Click(object sender, RoutedEventArgs e) {
		attachedVm?.FitImageWidthCommand.Execute(null);
		PreviewImageZoomPopup.IsOpen = false;
	}

	private void ZoomOptionActualSizeButton_Click(object sender, RoutedEventArgs e) {
		attachedVm?.ActualSizeImageCommand.Execute(null);
		PreviewImageZoomPopup.IsOpen = false;
	}

	private void PreviewImageZoomPopup_PreviewKeyDown(object sender, KeyEventArgs e) {
		Key key = e.Key == Key.System ? e.SystemKey : e.Key;
		if (key == Key.Escape) {
			PreviewImageZoomPopup.IsOpen = false;
			e.Handled = true;
		}
	}

	private void DockPopupPreviewOption_Click(object sender, RoutedEventArgs e) {
		if (attachedVm is not null) {
			attachedVm.ActiveDockPage = Framework.Enums.InspectorDockPage.Preview;
		}
		DockPageSwitcherPopup.IsOpen = false;
	}

	private void DockPopupGitOption_Click(object sender, RoutedEventArgs e) {
		if (attachedVm is not null && attachedVm.IsGitDockTabAvailable) {
			attachedVm.ActiveDockPage = Framework.Enums.InspectorDockPage.Git;
		}
		DockPageSwitcherPopup.IsOpen = false;
	}

	private void DockPluginTabButton_Click(object sender, RoutedEventArgs e) {
		if (sender is FrameworkElement { Tag: PluginDockTabItemViewModel item } && attachedVm is not null) {
			attachedVm.SelectPluginDockPanel(item);
		}
		DockPageSwitcherPopup.IsOpen = false;
	}

	private void InspectorGitStageButton_Click(object sender, RoutedEventArgs e) {
		if (sender is FrameworkElement { Tag: GitWorkbenchFileItemViewModel item } && attachedVm is not null) {
			_ = attachedVm.GitSubPane.StageItemAsync(item);
		}
	}

	private void InspectorGitUnstageButton_Click(object sender, RoutedEventArgs e) {
		if (sender is FrameworkElement { Tag: GitWorkbenchFileItemViewModel item } && attachedVm is not null) {
			_ = attachedVm.GitSubPane.UnstageItemAsync(item);
		}
	}

	private void InspectorGitDiscardButton_Click(object sender, RoutedEventArgs e) {
		if (sender is FrameworkElement { Tag: GitWorkbenchFileItemViewModel item } && attachedVm is not null) {
			_ = attachedVm.GitSubPane.DiscardItemAsync(item);
		}
	}

	private void InspectorGitCommitBox_PreviewKeyDown(object sender, KeyEventArgs e) {
		if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control && attachedVm?.GitSubPane.CommitButtonEnabled == true) {
			attachedVm.GitSubPane.CommitCommand.Execute(null);
			e.Handled = true;
		}
	}

	private CustomPopupPlacement[] PlaceLanguagePopupWithinBounds(Size popupSize, Size targetSize, Point offset) =>
		PlaceHeaderButtonPopupWithinBounds(PreviewLanguagePillButton, popupSize, targetSize);

	private CustomPopupPlacement[] PlaceImageZoomPopupWithinBounds(Size popupSize, Size targetSize, Point offset) =>
		PlaceHeaderButtonPopupWithinBounds(PreviewImageZoomPopupButton, popupSize, targetSize);

	private CustomPopupPlacement[] PlaceHeaderButtonPopupWithinBounds(FrameworkElement anchorButton, Size popupSize, Size targetSize) {
		double rightAlignedX = targetSize.Width - popupSize.Width;
		double leftAlignedX = 0.0;
		double belowY = targetSize.Height + 4.0;
		double aboveY = -popupSize.Height - 4.0;

		bool preferRightAlign = true;
		if (Window.GetWindow(this) is { } hostWindow && anchorButton.IsLoaded) {
			Point btnInWin = anchorButton.TranslatePoint(new Point(0.0, 0.0), hostWindow);
			if (btnInWin.X + popupSize.Width <= hostWindow.ActualWidth - 8.0) {
				preferRightAlign = false;
			}
		}

		return preferRightAlign
			? [
				new CustomPopupPlacement(new Point(rightAlignedX, belowY), PopupPrimaryAxis.Horizontal),
				new CustomPopupPlacement(new Point(leftAlignedX, belowY), PopupPrimaryAxis.Horizontal),
				new CustomPopupPlacement(new Point(rightAlignedX, aboveY), PopupPrimaryAxis.Vertical),
			]
			: [
				new CustomPopupPlacement(new Point(leftAlignedX, belowY), PopupPrimaryAxis.Horizontal),
				new CustomPopupPlacement(new Point(rightAlignedX, belowY), PopupPrimaryAxis.Horizontal),
				new CustomPopupPlacement(new Point(leftAlignedX, aboveY), PopupPrimaryAxis.Vertical),
			];
	}

	private void PreviewLanguagePopup_Opened(object sender, EventArgs e) {
		RebuildLanguageOptions(filter: string.Empty);
		PreviewLanguageFilterTextBox.Text = string.Empty;
		PreviewLanguageFilterPlaceholder.Visibility = Visibility.Visible;
		_ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => {
			_ = PreviewLanguageFilterTextBox.Focus();
		});
	}

	private void RebuildLanguageOptions(string filter) {
		allLanguageOptions.Clear();
		if (attachedVm is null) {
			PreviewLanguageListBox.ItemsSource = null;
			return;
		}
		string q = filter.Trim();
		SyntaxGrammarDefinition detected = SyntaxHighlightingEngine.Instance.ResolveLanguageByIdOrAlias(attachedVm.DetectedSyntaxLanguageId);
		bool isAuto = string.IsNullOrWhiteSpace(attachedVm.OverrideSyntaxLanguageId);
		if (q.Length == 0 || "自动检测 auto".Contains(q, StringComparison.OrdinalIgnoreCase) || detected.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)) {
			allLanguageOptions.Add(new SyntaxLanguageOptionItem(null, LocalizationManager.FormatText(AppStrings.PreviewPane_SyntaxAutoFormat, detected.DisplayName), AppStrings.PreviewPane_SyntaxAutoBadge, isAuto ? "✓" : string.Empty));
		}

		IReadOnlyList<SyntaxGrammarDefinition> grammars = SyntaxHighlightingEngine.Instance.GetAllGrammars();
		for (int i = 0; i < grammars.Count; i++) {
			SyntaxGrammarDefinition g = grammars[i];
			if (q.Length > 0
				&& !g.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)
				&& !g.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
				&& !g.ShortLabel.Contains(q, StringComparison.OrdinalIgnoreCase)) {
				continue;
			}
			bool selected = !isAuto && string.Equals(attachedVm.OverrideSyntaxLanguageId, g.Id, StringComparison.OrdinalIgnoreCase);
			allLanguageOptions.Add(new SyntaxLanguageOptionItem(g.Id, g.DisplayName, g.ShortLabel, selected ? "✓" : string.Empty));
		}

		PreviewLanguageListBox.ItemsSource = null;
		PreviewLanguageListBox.ItemsSource = allLanguageOptions;
		if (allLanguageOptions.Count > 0) {
			int activeIdx = allLanguageOptions.FindIndex(x => x.CheckMark.Length > 0);
			PreviewLanguageListBox.SelectedIndex = activeIdx >= 0 ? activeIdx : 0;
			PreviewLanguageListBox.ScrollIntoView(PreviewLanguageListBox.SelectedItem);
		}
	}

	private void PreviewLanguageFilterTextBox_TextChanged(object sender, TextChangedEventArgs e) {
		string text = PreviewLanguageFilterTextBox.Text ?? string.Empty;
		PreviewLanguageFilterPlaceholder.Visibility = text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
		if (PreviewLanguagePopup.IsOpen) {
			RebuildLanguageOptions(text);
		}
	}

	private void PreviewLanguagePopup_PreviewKeyDown(object sender, KeyEventArgs e) {
		Key key = e.Key == Key.System ? e.SystemKey : e.Key;
		if (key == Key.Escape) {
			PreviewLanguagePopup.IsOpen = false;
			e.Handled = true;
			return;
		}
		if (key == Key.Down) {
			if (allLanguageOptions.Count > 0) {
				int next = Math.Min(allLanguageOptions.Count - 1, PreviewLanguageListBox.SelectedIndex + 1);
				PreviewLanguageListBox.SelectedIndex = next;
				PreviewLanguageListBox.ScrollIntoView(PreviewLanguageListBox.SelectedItem);
			}
			e.Handled = true;
			return;
		}
		if (key == Key.Up) {
			if (allLanguageOptions.Count > 0) {
				int prev = Math.Max(0, PreviewLanguageListBox.SelectedIndex - 1);
				PreviewLanguageListBox.SelectedIndex = prev;
				PreviewLanguageListBox.ScrollIntoView(PreviewLanguageListBox.SelectedItem);
			}
			e.Handled = true;
			return;
		}
		if (key == Key.Enter) {
			ApplySelectedLanguageOption();
			e.Handled = true;
		}
	}

	private void PreviewLanguageListBox_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
		if (RW.Common.WPF.Helpers.ViewHelper.FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject) is { } lbi
			&& lbi.DataContext is SyntaxLanguageOptionItem opt) {
			CommitLanguageOption(opt);
			e.Handled = true;
		}
	}

	private void ApplySelectedLanguageOption() {
		if (PreviewLanguageListBox.SelectedItem is SyntaxLanguageOptionItem opt) {
			CommitLanguageOption(opt);
		}
	}

	private void CommitLanguageOption(SyntaxLanguageOptionItem opt) {
		if (attachedVm is not null) {
			attachedVm.OverrideSyntaxLanguageId = opt.OverrideId;
		}
		PreviewLanguagePopup.IsOpen = false;
	}

	private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e) {
		if (attachedVm is not null) {
			attachedVm.TabularDataChanged -= RebuildCsvTableVisual;
			attachedVm.ImageDataChanged -= OnImageDataChanged;
			attachedVm.ImageFitModeRequested -= OnImageFitModeRequested;
			attachedVm.GifTogglePlayPauseRequested -= OnGifTogglePlayPauseRequested;
			attachedVm.GifRewindRequested -= OnGifRewindRequested;
			attachedVm.ResolveCurrentPreviewBitmapCallback = null;
			attachedVm.MediaDataChanged -= OnMediaDataChanged;
			attachedVm.MediaStopRequested -= StopAndHideMedia;
			attachedVm.RawTextReloaded -= OnRawTextReloaded;
			attachedVm.PropertyChanged -= OnAttachedVmPropertyChanged;
		}

		attachedVm = e.NewValue as FilePreviewPaneViewModel;
		if (attachedVm is not null) {
			attachedVm.TabularDataChanged += RebuildCsvTableVisual;
			attachedVm.ImageDataChanged += OnImageDataChanged;
			attachedVm.ImageFitModeRequested += OnImageFitModeRequested;
			attachedVm.GifTogglePlayPauseRequested += OnGifTogglePlayPauseRequested;
			attachedVm.GifRewindRequested += OnGifRewindRequested;
			attachedVm.ResolveCurrentPreviewBitmapCallback = PreviewImageCanvas.GetCurrentClipboardBitmap;
			attachedVm.MediaDataChanged += OnMediaDataChanged;
			attachedVm.MediaStopRequested += StopAndHideMedia;
			attachedVm.RawTextReloaded += OnRawTextReloaded;
			attachedVm.PropertyChanged += OnAttachedVmPropertyChanged;
			if (attachedVm.CurrentImageData is not null) {
				OnImageDataChanged(attachedVm.CurrentImageData, preserveViewport: false);
			}
		} else {
			PreviewImageCanvas.Clear();
		}
	}

	private void OnImageDataChanged(ImagePreviewData? data, bool preserveViewport) {
		PreviewImageCanvas.SetContent(data, preserveViewport);
		SyncImageViewportAndGifToVm();
	}

	private void OnImageFitModeRequested(PreviewImageFitMode mode) => PreviewImageCanvas.ApplyFitModeImmediate(mode);

	private void OnGifTogglePlayPauseRequested() => PreviewImageCanvas.ToggleGifPlayPause();

	private void OnGifRewindRequested() => PreviewImageCanvas.RewindGif();

	private void OnPreviewImageViewportStateChanged() {
		if (attachedVm is null) {
			return;
		}
		attachedVm.ImageZoomScale = PreviewImageCanvas.ImageScale;
		attachedVm.CurrentImageFitMode = PreviewImageCanvas.ActiveFitMode;
	}

	private void OnPreviewImageGifStateChanged() => SyncImageViewportAndGifToVm();

	private void OnPreviewImageCopyRequested() => attachedVm?.CopyPreviewImageCommand.Execute(null);

	private void SyncImageViewportAndGifToVm() {
		if (attachedVm is null) {
			return;
		}
		attachedVm.ImageZoomScale = PreviewImageCanvas.ImageScale;
		attachedVm.CurrentImageFitMode = PreviewImageCanvas.ActiveFitMode;
		attachedVm.IsAnimatedGif = PreviewImageCanvas.IsAnimatedGif;
		attachedVm.IsGifPlaying = PreviewImageCanvas.IsGifPlaying;
		attachedVm.GifCurrentFrame = PreviewImageCanvas.GifCurrentFrame;
		attachedVm.GifFrameCount = PreviewImageCanvas.GifFrameCount;
	}

	private void OnAttachedVmPropertyChanged(object? sender, PropertyChangedEventArgs e) {
		if (e.PropertyName == nameof(FilePreviewPaneViewModel.DockPosition)) {
			if (IsVisible && activeMediaData is { IsVideo: true, IsArchiveEntry: false } && string.IsNullOrEmpty(attachedVm?.MediaPlaybackError)) {
				_ = Dispatcher.BeginInvoke(() => {
					if (IsVisible && activeMediaData is { IsVideo: true, IsArchiveEntry: false } && string.IsNullOrEmpty(attachedVm?.MediaPlaybackError)) {
						ShowMediaSurface();
					}
				}, DispatcherPriority.Loaded);
			}
			return;
		}

		if (e.PropertyName is nameof(FilePreviewPaneViewModel.TextCodeViewVisibility) or nameof(FilePreviewPaneViewModel.BinaryHexViewVisibility)) {
			if (!IsFindSupportedInCurrentView() && PreviewFindBar.Visibility == Visibility.Visible) {
				ClosePreviewFindBar(returnFocusToWorkspace: false);
			}
			return;
		}

		if (e.PropertyName == nameof(FilePreviewPaneViewModel.IsOpen)) {
			if (attachedVm?.IsOpen != true) {
				PreviewImageCanvas.Clear();
			}
			return;
		}

		if (e.PropertyName == nameof(FilePreviewPaneViewModel.IsTextWordWrapEnabled)) {
			if (PreviewFindBar.Visibility == Visibility.Visible) {
				_ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => {
					SyncFindHighlightOverlay();
					if ((uint)DebugCurrentFindMatchIndex < (uint)findMatchOffsets.Count) {
						CodePreviewView.ScrollOffsetIntoView(findMatchOffsets[DebugCurrentFindMatchIndex], (PreviewFindTextBox.Text ?? string.Empty).Length, onlyIfOutsideViewport: true);
					}
				});
			}
		}
	}

	private bool IsFindSupportedInCurrentView() => attachedVm is not null
			&& (attachedVm.TextCodeViewVisibility == Visibility.Visible || attachedVm.BinaryHexViewVisibility == Visibility.Visible);

	private void HexPreviewView_SelectionChanged() => attachedVm?.HexSelectionSummary = HexPreviewView.GetSelectionSummaryText();

	private void OnRawTextReloaded() {
		if (attachedVm?.ImageToolbarVisibility != Visibility.Visible) {
			PreviewImageZoomPopup.IsOpen = false;
		}
		if (attachedVm?.SyntaxLanguageSelectorVisibility != Visibility.Visible) {
			PreviewLanguagePopup.IsOpen = false;
		}
		if (attachedVm?.ActiveKind == FilePreviewKind.Markdown && MarkdownPreviewListBox.Items.Count > 0) {
			MarkdownPreviewListBox.ScrollIntoView(MarkdownPreviewListBox.Items[0]);
		}

		if (!IsFindSupportedInCurrentView()) {
			if (PreviewFindBar.Visibility == Visibility.Visible) {
				ClosePreviewFindBar(returnFocusToWorkspace: false);
			}
			return;
		}

		if (PreviewFindBar.Visibility == Visibility.Visible) {
			RecomputeFindMatches(scrollToMatch: false, preserveCurrentMatchOffset: true);
		}
	}

	private void FilePreviewPane_PreviewKeyDown(object sender, KeyEventArgs e) {
		Key actualKey = e.Key == Key.System ? e.SystemKey : e.Key;
		if (actualKey == Key.F
			&& Keyboard.Modifiers == ModifierKeys.Control
			&& IsFindSupportedInCurrentView()) {
			OpenPreviewFindBar();
			e.Handled = true;
			return;
		}

		if (actualKey == Key.Escape && PreviewFindBar.Visibility == Visibility.Visible) {
			ClosePreviewFindBar(returnFocusToWorkspace: true);
			e.Handled = true;
		}
	}

	private void PreviewFindToggleButton_Click(object sender, RoutedEventArgs e) {
		if (PreviewFindBar.Visibility == Visibility.Visible) {
			ClosePreviewFindBar(returnFocusToWorkspace: false);
		} else {
			OpenPreviewFindBar();
		}
	}

	private void OpenPreviewFindBar() {
		if (!IsFindSupportedInCurrentView()) {
			return;
		}
		string seededSelection = string.Empty;
		if (attachedVm?.BinaryHexViewVisibility == Visibility.Visible) {
			if (HexPreviewView.HasSelection && HexPreviewView.SelectionByteCount <= 32) {
				seededSelection = HexPreviewView.ActiveSelectionPane == HexSelectionPane.Ascii
					? HexPreviewView.GetSelectedAsciiText()
					: HexPreviewView.GetSelectedHexText();
			}
		} else {
			seededSelection = CodePreviewView.GetSelectedSingleLineText();
		}

		PreviewFindBar.Visibility = Visibility.Visible;
		if (seededSelection.Length > 0 && !string.Equals(PreviewFindTextBox.Text, seededSelection, StringComparison.Ordinal)) {
			PreviewFindTextBox.Text = seededSelection;
		} else {
			RecomputeFindMatches(scrollToMatch: true, preserveCurrentMatchOffset: false);
		}
		_ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => {
			_ = PreviewFindTextBox.Focus();
			PreviewFindTextBox.SelectAll();
		});
	}

	private void ClosePreviewFindBar(bool returnFocusToWorkspace) {
		PreviewFindBar.Visibility = Visibility.Collapsed;
		findMatchOffsets.Clear();
		hexFindMatches.Clear();
		DebugCurrentFindMatchIndex = -1;
		PreviewFindMatchCountText.Text = string.Empty;
		PreviewFindMatchCountText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Muted");
		SyncFindHighlightOverlay();
		if (returnFocusToWorkspace) {
			FocusReturnRequested?.Invoke();
		}
	}

	private void PreviewFindTextBox_TextChanged(object sender, TextChangedEventArgs e) {
		PreviewFindPlaceholder.Visibility = string.IsNullOrEmpty(PreviewFindTextBox.Text)
			? Visibility.Visible
			: Visibility.Collapsed;
		if (PreviewFindBar.Visibility == Visibility.Visible) {
			RecomputeFindMatches(scrollToMatch: true, preserveCurrentMatchOffset: false);
		}
	}

	private void PreviewFindTextBox_PreviewKeyDown(object sender, KeyEventArgs e) {
		Key actualKey = e.Key == Key.System ? e.SystemKey : e.Key;
		if (actualKey == Key.Enter) {
			NavigateFindMatch((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1);
			e.Handled = true;
			return;
		}
		if (actualKey == Key.Escape) {
			ClosePreviewFindBar(returnFocusToWorkspace: true);
			e.Handled = true;
		}
	}

	private void PreviewFindPrevButton_Click(object sender, RoutedEventArgs e) => NavigateFindMatch(-1);

	private void PreviewFindNextButton_Click(object sender, RoutedEventArgs e) => NavigateFindMatch(1);

	private void PreviewFindCloseButton_Click(object sender, RoutedEventArgs e) => ClosePreviewFindBar(returnFocusToWorkspace: false);

	private void RecomputeFindMatches(bool scrollToMatch, bool preserveCurrentMatchOffset) {
		int previousAnchorOffset = (preserveCurrentMatchOffset && (uint)DebugCurrentFindMatchIndex < (uint)findMatchOffsets.Count)
			? findMatchOffsets[DebugCurrentFindMatchIndex]
			: -1;

		findMatchOffsets.Clear();
		hexFindMatches.Clear();
		DebugCurrentFindMatchIndex = -1;

		string query = PreviewFindTextBox.Text ?? string.Empty;
		if (query.Length == 0) {
			PreviewFindMatchCountText.Text = string.Empty;
			PreviewFindMatchCountText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Muted");
			SyncFindHighlightOverlay();
			return;
		}

		bool isHexMode = attachedVm?.BinaryHexViewVisibility == Visibility.Visible;
		if (isHexMode) {
			byte[] bytes = attachedVm?.BinaryHexBytes ?? [];
			SearchHexOrAsciiBytes(bytes, query, hexFindMatches);
			for (int i = 0; i < hexFindMatches.Count; i++) {
				findMatchOffsets.Add(hexFindMatches[i].ByteOffset);
			}
		} else {
			string source = attachedVm?.RawTextContent ?? string.Empty;
			if (source.Length > 0) {
				int searchFrom = 0;
				while (searchFrom <= source.Length - query.Length) {
					int found = source.IndexOf(query, searchFrom, StringComparison.OrdinalIgnoreCase);
					if (found < 0) {
						break;
					}
					findMatchOffsets.Add(found);
					searchFrom = found + Math.Max(1, query.Length);
					if (findMatchOffsets.Count >= 10000) {
						break;
					}
				}
			}
		}

		if (findMatchOffsets.Count == 0) {
			PreviewFindMatchCountText.Text = AppStrings.PreviewPane_FindNoMatch;
			PreviewFindMatchCountText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Danger");
			SyncFindHighlightOverlay();
			return;
		}

		int resolvedIndex = 0;
		bool preservedExistingAnchor = false;
		if (previousAnchorOffset >= 0) {
			int sameIdx = findMatchOffsets.BinarySearch(previousAnchorOffset);
			if (sameIdx >= 0) {
				resolvedIndex = sameIdx;
				preservedExistingAnchor = true;
			}
		}

		DebugCurrentFindMatchIndex = resolvedIndex;
		UpdateFindMatchCounterText();
		SyncFindHighlightOverlay();

		if (scrollToMatch || !preservedExistingAnchor) {
			if (isHexMode) {
				HexPreviewView.ScrollByteIntoView(hexFindMatches[DebugCurrentFindMatchIndex].ByteOffset, onlyIfOutsideViewport: true);
			} else {
				ScrollToCurrentMatch(query.Length, onlyIfOutsideViewport: true);
			}
		}
	}

	private static void SearchHexOrAsciiBytes(byte[] bytes, string rawQuery, List<HexByteRange> results) {
		if (bytes.Length == 0 || string.IsNullOrWhiteSpace(rawQuery)) {
			return;
		}

		// 1. 若输入符合十六进制字节序列（如 "4D 53 46" 或 "0x4D53"），优先按字节匹配
		if (TryParseHexBytePattern(rawQuery, out byte[] hexPattern) && hexPattern.Length > 0) {
			FindExactBytePattern(bytes, hexPattern, results);
			if (results.Count > 0) {
				return;
			}
		}

		// 2. 回退为不区分大小写的 ASCII 字节序列匹配
		byte[] asciiLower = new byte[rawQuery.Length];
		for (int i = 0; i < rawQuery.Length; i++) {
			char ch = rawQuery[i];
			if (ch > 127) {
				return;
			}
			asciiLower[i] = (byte)char.ToLowerInvariant(ch);
		}

		int maxStart = bytes.Length - asciiLower.Length;
		for (int pos = 0; pos <= maxStart; pos++) {
			bool matched = true;
			for (int j = 0; j < asciiLower.Length; j++) {
				byte b = bytes[pos + j];
				byte folded = (b is >= ((byte)'A') and <= ((byte)'Z')) ? (byte)(b + 32) : b;
				if (folded != asciiLower[j]) {
					matched = false;
					break;
				}
			}
			if (matched) {
				results.Add(new HexByteRange(pos, asciiLower.Length));
				pos += asciiLower.Length - 1;
				if (results.Count >= 10000) {
					break;
				}
			}
		}
	}

	private static bool TryParseHexBytePattern(string raw, out byte[] pattern) {
		pattern = [];
		string trimmed = raw.Trim();
		if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) {
			trimmed = trimmed[2..];
		}

		List<byte> parsed = [];
		string[] tokens = trimmed.Split([' ', '\t', '-', ','], StringSplitOptions.RemoveEmptyEntries);
		if (tokens.Length == 0) {
			return false;
		}

		if (tokens.Length == 1 && tokens[0].Length >= 2 && (tokens[0].Length % 2) == 0) {
			string compact = tokens[0];
			// 仅当包含空格/0x 前缀或全部是偶数位纯十六进制字符时按字节解析
			for (int i = 0; i < compact.Length; i += 2) {
				if (!byte.TryParse(compact.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b)) {
					return false;
				}
				parsed.Add(b);
			}
			pattern = parsed.ToArray();
			return true;
		}

		foreach (string tok in tokens) {
			string clean = tok.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? tok[2..] : tok;
			if (clean.Length is < 1 or > 2
				|| !byte.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b)) {
				return false;
			}
			parsed.Add(b);
		}
		pattern = parsed.ToArray();
		return parsed.Count > 0;
	}

	private static void FindExactBytePattern(byte[] haystack, byte[] needle, List<HexByteRange> results) {
		int maxStart = haystack.Length - needle.Length;
		for (int pos = 0; pos <= maxStart; pos++) {
			bool ok = true;
			for (int j = 0; j < needle.Length; j++) {
				if (haystack[pos + j] != needle[j]) {
					ok = false;
					break;
				}
			}
			if (ok) {
				results.Add(new HexByteRange(pos, needle.Length));
				pos += needle.Length - 1;
				if (results.Count >= 10000) {
					break;
				}
			}
		}
	}

	private void NavigateFindMatch(int delta) {
		string query = PreviewFindTextBox.Text ?? string.Empty;
		if (query.Length == 0) {
			return;
		}
		if (findMatchOffsets.Count == 0) {
			RecomputeFindMatches(scrollToMatch: true, preserveCurrentMatchOffset: false);
			return;
		}

		DebugCurrentFindMatchIndex = (DebugCurrentFindMatchIndex + delta + findMatchOffsets.Count) % findMatchOffsets.Count;
		UpdateFindMatchCounterText();
		SyncFindHighlightOverlay();
		if (attachedVm?.BinaryHexViewVisibility == Visibility.Visible) {
			if ((uint)DebugCurrentFindMatchIndex < (uint)hexFindMatches.Count) {
				HexPreviewView.ScrollByteIntoView(hexFindMatches[DebugCurrentFindMatchIndex].ByteOffset, onlyIfOutsideViewport: true);
			}
		} else {
			ScrollToCurrentMatch(query.Length, onlyIfOutsideViewport: true);
		}
	}

	private void UpdateFindMatchCounterText() {
		if (findMatchOffsets.Count == 0 || DebugCurrentFindMatchIndex < 0) {
			PreviewFindMatchCountText.Text = AppStrings.PreviewPane_FindNoMatch;
			PreviewFindMatchCountText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Danger");
			return;
		}
		string suffix = findMatchOffsets.Count >= 10000 ? "+" : string.Empty;
		PreviewFindMatchCountText.Text = $"{DebugCurrentFindMatchIndex + 1} / {findMatchOffsets.Count}{suffix}";
		PreviewFindMatchCountText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Secondary");
	}

	private void SyncFindHighlightOverlay() {
		string query = PreviewFindTextBox.Text ?? string.Empty;
		bool active = PreviewFindBar.Visibility == Visibility.Visible
			&& query.Length > 0
			&& findMatchOffsets.Count > 0;

		if (attachedVm?.BinaryHexViewVisibility == Visibility.Visible) {
			CodePreviewView.SetSearchHighlights([], 0, -1);
			HexPreviewView.SetSearchHighlights(active ? hexFindMatches : [], active ? DebugCurrentFindMatchIndex : -1);
			return;
		}

		HexPreviewView.SetSearchHighlights([], -1);
		CodePreviewView.SetSearchHighlights(
			active ? findMatchOffsets : [],
			active ? query.Length : 0,
			active ? DebugCurrentFindMatchIndex : -1
		);
	}

	private void ScrollToCurrentMatch(int matchLength, bool onlyIfOutsideViewport) {
		if ((uint)DebugCurrentFindMatchIndex >= (uint)findMatchOffsets.Count || matchLength <= 0) {
			return;
		}
		CodePreviewView.ScrollOffsetIntoView(findMatchOffsets[DebugCurrentFindMatchIndex], matchLength, onlyIfOutsideViewport);
	}

	private void OnPaneIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) {
		if (!IsVisible) {
			PreviewLanguagePopup.IsOpen = false;
			DockPageSwitcherPopup.IsOpen = false;
			PreviewImageZoomPopup.IsOpen = false;
			ReleaseHiddenMediaStream();
		} else if (activeMediaData is { IsArchiveEntry: false } data
			&& attachedVm is { IsOpen: true } vm) {
			if (activeMediaStream is null) {
				OnMediaDataChanged(data);
			} else if (data.IsVideo && string.IsNullOrEmpty(vm.MediaPlaybackError) && mediaPlayer is not null) {
				ShowMediaSurface();
			}
		}
	}

	private void OnPaneSizeChanged(object sender, SizeChangedEventArgs e) {
		if (e.WidthChanged) {
			ApplyHeaderCompactness();
		}
		if (mediaFlyleafHost is { Visibility: Visibility.Visible } && mediaPlayer is not null && !IsPlayerPlaying(mediaPlayer)) {
			mediaPlayer.RequestRender();
		}
	}

	private void ApplyHeaderCompactness() {
		double w = ActualWidth;
		if (w <= 0.0) {
			return;
		}
		DockDropdownSwitcherTitleText?.Visibility = w >= 248.0 ? Visibility.Visible : Visibility.Collapsed;
	}

	private void OnPaneUnloaded(object sender, RoutedEventArgs e) => ReleaseHiddenMediaStream();

	private void MediaFlyleafHost_SurfaceOrOverlayCreated(object? sender, EventArgs e) {
		if (mediaDisposed || !IsLoaded) {
			return;
		}
		AttachSurfaceHooks();
		ReclaimFocusFromMediaHostIfNeeded();
		_ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => {
			if (!mediaDisposed) {
				ReclaimFocusFromMediaHostIfNeeded();
			}
		});
		if (IsVisible && activeMediaData is { IsVideo: true, IsArchiveEntry: false } && string.IsNullOrEmpty(attachedVm?.MediaPlaybackError)) {
			ShowMediaSurface();
			if (mediaPlayer is not null && !IsPlayerPlaying(mediaPlayer)) {
				try {
					mediaPlayer.RequestRender();
				} catch (Exception ex) {
					Debug.WriteLine(ex);
				}
			}
		}
	}

	private void MediaFlyleafHost_Loaded(object sender, RoutedEventArgs e) {
		if (mediaDisposed) {
			return;
		}
		AttachSurfaceHooks();
		ReclaimFocusFromMediaHostIfNeeded();
		_ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => {
			if (!mediaDisposed) {
				ReclaimFocusFromMediaHostIfNeeded();
			}
		});
		if (IsVisible && activeMediaData is { IsVideo: true, IsArchiveEntry: false } && string.IsNullOrEmpty(attachedVm?.MediaPlaybackError)) {
			ShowMediaSurface();
		}
	}

	private void AttachSurfaceHooks() {
		if (mediaFlyleafHost is null) {
			return;
		}
		if ((Window.GetWindow(this) ?? mediaFlyleafHost.Owner) is { } detectedHost) {
			lastKnownHostWindow = detectedHost;
		}

		Window? currentSurface = mediaFlyleafHost.Surface;
		if (!ReferenceEquals(hookedSurfaceWindow, currentSurface)) {
			if (hookedSurfaceWindow is not null) {
				hookedSurfaceWindow.MouseLeftButtonDown -= MediaSurface_MouseLeftButtonDown;
				hookedSurfaceWindow.PreviewKeyDown -= MediaHostWindow_PreviewKeyDown;
				hookedSurfaceWindow.IsVisibleChanged -= MediaHostWindow_IsVisibleChanged;
				hookedSurfaceWindow.GotKeyboardFocus -= MediaHostWindow_FocusStolen;
				hookedSurfaceWindow.Activated -= MediaHostWindow_FocusStolen;
				hookedSurfaceWindow = null;
			}
			if (currentSurface is not null) {
				hookedSurfaceWindow = currentSurface;
				TryDisableShowActivated(hookedSurfaceWindow);
				hookedSurfaceWindow.MouseLeftButtonDown += MediaSurface_MouseLeftButtonDown;
				hookedSurfaceWindow.PreviewKeyDown += MediaHostWindow_PreviewKeyDown;
				hookedSurfaceWindow.IsVisibleChanged += MediaHostWindow_IsVisibleChanged;
				hookedSurfaceWindow.GotKeyboardFocus += MediaHostWindow_FocusStolen;
				hookedSurfaceWindow.Activated += MediaHostWindow_FocusStolen;
			}
		}

		Window? currentOverlay = mediaFlyleafHost.Overlay;
		if (ReferenceEquals(currentOverlay, currentSurface)) {
			currentOverlay = null;
		}
		if (!ReferenceEquals(hookedOverlayWindow, currentOverlay)) {
			if (hookedOverlayWindow is not null) {
				hookedOverlayWindow.PreviewKeyDown -= MediaHostWindow_PreviewKeyDown;
				hookedOverlayWindow.IsVisibleChanged -= MediaHostWindow_IsVisibleChanged;
				hookedOverlayWindow.GotKeyboardFocus -= MediaHostWindow_FocusStolen;
				hookedOverlayWindow.Activated -= MediaHostWindow_FocusStolen;
				hookedOverlayWindow = null;
			}
			if (currentOverlay is not null) {
				hookedOverlayWindow = currentOverlay;
				TryDisableShowActivated(hookedOverlayWindow);
				hookedOverlayWindow.PreviewKeyDown += MediaHostWindow_PreviewKeyDown;
				hookedOverlayWindow.IsVisibleChanged += MediaHostWindow_IsVisibleChanged;
				hookedOverlayWindow.GotKeyboardFocus += MediaHostWindow_FocusStolen;
				hookedOverlayWindow.Activated += MediaHostWindow_FocusStolen;
			}
		}
	}

	private static void TryDisableShowActivated(Window window) {
		try {
			window.ShowActivated = false;
			window.Focusable = false;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private void MediaHostWindow_FocusStolen(object? sender, EventArgs e) => _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => {
		if (!mediaDisposed) {
			ReclaimFocusFromMediaHostIfNeeded();
		}
	});

	private void DetachSurfaceHooks() {
		if (hookedSurfaceWindow is not null) {
			hookedSurfaceWindow.MouseLeftButtonDown -= MediaSurface_MouseLeftButtonDown;
			hookedSurfaceWindow.PreviewKeyDown -= MediaHostWindow_PreviewKeyDown;
			hookedSurfaceWindow.IsVisibleChanged -= MediaHostWindow_IsVisibleChanged;
			hookedSurfaceWindow.GotKeyboardFocus -= MediaHostWindow_FocusStolen;
			hookedSurfaceWindow.Activated -= MediaHostWindow_FocusStolen;
			hookedSurfaceWindow = null;
		}
		if (hookedOverlayWindow is not null) {
			hookedOverlayWindow.PreviewKeyDown -= MediaHostWindow_PreviewKeyDown;
			hookedOverlayWindow.IsVisibleChanged -= MediaHostWindow_IsVisibleChanged;
			hookedOverlayWindow.GotKeyboardFocus -= MediaHostWindow_FocusStolen;
			hookedOverlayWindow.Activated -= MediaHostWindow_FocusStolen;
			hookedOverlayWindow = null;
		}
	}

	private void MediaHostWindow_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) {
		if (sender is Window { IsVisible: false }) {
			ReclaimFocusFromMediaHostIfNeeded();
		}
	}

	private void MediaHostWindow_PreviewKeyDown(object sender, KeyEventArgs e) {
		if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None) {
			ToggleMediaPlayPause();
			e.Handled = true;
			return;
		}
		ForwardedMediaHostKeyDown?.Invoke(this, e);
	}

	private void MediaSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
		ToggleMediaPlayPause();
		ReclaimFocusFromMediaHostIfNeeded();
		e.Handled = true;
	}

	public void DisposeMediaResources() {
		if (mediaDisposed) {
			return;
		}
		mediaDisposed = true;
		mediaLoadToken++;
		isScrubbingSeek = false;
		mediaProgressTimer.Stop();
		pendingLoopPlay = false;
		pendingPlayAfterSeek = false;
		activeMediaData = null;

		Window? hostWindow = ResolveHostWindow();
		ReclaimFocusFromMediaHostIfNeeded(hostWindow);
		DetachSurfaceHooks();
		HideMediaSurface(hostWindow);

		FlyleafHost? host = mediaFlyleafHost;
		mediaFlyleafHost = null;
		if (host is not null) {
			host.SurfaceCreated -= MediaFlyleafHost_SurfaceOrOverlayCreated;
			host.OverlayCreated -= MediaFlyleafHost_SurfaceOrOverlayCreated;
			host.Loaded -= MediaFlyleafHost_Loaded;
			try {
				host.Player = null;
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
			MediaHostContainer.Child = null;
		}

		Player? player = mediaPlayer;
		mediaPlayer = null;
		if (player is not null) {
			player.OpenCompleted -= OnMediaPlayerOpenCompleted;
			player.PropertyChanged -= OnMediaPlayerPropertyChanged;
			player.SeekResultCompleted -= OnMediaPlayerSeekResultCompleted;
			try {
				player.Stop();
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
			try {
				player.Dispose();
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}

		if (host is not null && Engine.Config is not null) {
			try {
				host.Dispose();
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}

		DisposeActiveMediaStream();
		lastKnownHostWindow = null;
	}

	private void DisposeActiveMediaStream() {
		FileStream? fs = activeMediaStream;
		activeMediaStream = null;
		if (fs is not null) {
			try {
				fs.Dispose();
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
	}

	private FlyleafHost? EnsureMediaFlyleafHost() {
		if (mediaDisposed || Engine.Config is null) {
			return null;
		}
		if (mediaFlyleafHost is not null) {
			AttachSurfaceHooks();
			return mediaFlyleafHost;
		}

		FlyleafHost host = new() {
			AttachedDragMove = AttachedDragMoveOptions.None,
			DetachedDragMove = AvailableWindows.None,
			KeyBindings = AvailableWindows.None,
			ToggleFullScreenOnDoubleClick = AvailableWindows.None,
			Visibility = Visibility.Collapsed,
		};
		host.SurfaceCreated += MediaFlyleafHost_SurfaceOrOverlayCreated;
		host.OverlayCreated += MediaFlyleafHost_SurfaceOrOverlayCreated;
		host.Loaded += MediaFlyleafHost_Loaded;
		mediaFlyleafHost = host;
		MediaHostContainer.Child = host;
		AttachSurfaceHooks();
		return host;
	}

	private Player? EnsureMediaPlayer(bool requireVideoHost) {
		if (mediaDisposed) {
			return null;
		}
		if (!FlyleafMediaEngine.EnsureStarted() || Engine.Config is null) {
			return null;
		}

		if (mediaPlayer is null) {
			Config config = new();
			config.Playback.AutoPlay = false;
			config.Playback.SeekAccurate = false;

			Player player = new(config) {
				Stats = false,
				LoopPlayback = attachedVm?.IsMediaLoopEnabled == true,
			};
			player.Audio.Volume = Math.Clamp(attachedVm?.MediaVolume ?? 80, 0, 100);
			player.Audio.Mute = attachedVm?.IsMediaMuted == true;

			player.OpenCompleted += OnMediaPlayerOpenCompleted;
			player.PropertyChanged += OnMediaPlayerPropertyChanged;
			player.SeekResultCompleted += OnMediaPlayerSeekResultCompleted;

			mediaPlayer = player;
		}

		if (requireVideoHost) {
			FlyleafHost? host = EnsureMediaFlyleafHost();
			if (host is not null && !ReferenceEquals(host.Player, mediaPlayer)) {
				host.Player = mediaPlayer;
			}
			AttachSurfaceHooks();
		}

		return mediaPlayer;
	}

	private void OnMediaDataChanged(MediaPreviewData? data) {
		if (data is null) {
			StopAndHideMedia();
			return;
		}

		activeMediaData = data;
		int token = ++mediaLoadToken;
		pendingLoopPlay = false;
		pendingPlayAfterSeek = false;
		mediaProgressTimer.Stop();

		if (attachedVm is null) {
			return;
		}

		if (data.IsArchiveEntry) {
			StopPlayerKeepingData(token);
			HideMediaSurface();
			attachedVm.IsMediaLoading = false;
			attachedVm.IsMediaPlaying = false;
			return;
		}

		if (!IsVisible || !attachedVm.IsOpen) {
			StopPlayerKeepingData(token);
			HideMediaSurface();
			return;
		}

		if (mediaPlayer is not null) {
			try {
				mediaPlayer.Stop();
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
		DisposeActiveMediaStream();

		if (!data.IsVideo) {
			HideMediaSurface();
		}

		attachedVm.IsMediaLoading = true;
		attachedVm.IsMediaPlaying = false;
		attachedVm.MediaPlaybackError = null;
		attachedVm.MediaPositionSeconds = 0.0;

		_ = OpenMediaNonBlockingAsync(data, token);
	}

	private async System.Threading.Tasks.Task OpenMediaNonBlockingAsync(MediaPreviewData data, int token) {
		string rawMediaPath = data.MediaPath;
		(bool engineReady, FileStream? openedStream, string? streamError) = await System.Threading.Tasks.Task.Run(() => {
			bool started = FlyleafMediaEngine.EnsureStarted();
			if (!started) {
				return (false, null, null);
			}

			try {
				string openPath = rawMediaPath;
				if (openPath.Length >= 248 && !openPath.StartsWith(@"\\?\", StringComparison.Ordinal)) {
					openPath = openPath.StartsWith(@"\\", StringComparison.Ordinal)
						? (@"\\?\UNC\" + openPath[2..])
						: (@"\\?\" + openPath);
				}
				FileStream fs = new(
					openPath,
					FileMode.Open,
					FileAccess.Read,
					FileShare.ReadWrite | FileShare.Delete,
					bufferSize: 65536,
					FileOptions.RandomAccess
				);
				return (true, fs, (string?)null);
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				return (true, null, ex.Message);
			}
		});

		if (mediaDisposed || token != mediaLoadToken || attachedVm is null || !IsVisible || !attachedVm.IsOpen) {
			openedStream?.Dispose();
			return;
		}

		if (!engineReady) {
			openedStream?.Dispose();
			HideMediaSurface();
			attachedVm.IsMediaLoading = false;
			attachedVm.IsMediaPlaying = false;
			attachedVm.MediaPlaybackError = FlyleafMediaEngine.LastError ?? AppStrings.PreviewPane_MediaEngineUnavailable;
			return;
		}

		if (openedStream is null) {
			HideMediaSurface();
			attachedVm.IsMediaLoading = false;
			attachedVm.IsMediaPlaying = false;
			attachedVm.MediaPlaybackError = LocalizationManager.FormatText(AppStrings.PreviewPane_MediaOpenFailedFormat, streamError);
			return;
		}

		Player? player = EnsureMediaPlayer(requireVideoHost: data.IsVideo);
		if (player is null) {
			openedStream.Dispose();
			HideMediaSurface();
			attachedVm.IsMediaLoading = false;
			attachedVm.IsMediaPlaying = false;
			attachedVm.MediaPlaybackError = FlyleafMediaEngine.LastError ?? AppStrings.PreviewPane_MediaEngineUnavailable;
			return;
		}

		DisposeActiveMediaStream();
		activeMediaStream = openedStream;
		player.LoopPlayback = attachedVm.IsMediaLoopEnabled;
		player.Audio.Volume = Math.Clamp(attachedVm.MediaVolume, 0, 100);
		player.Audio.Mute = attachedVm.IsMediaMuted;
		attachedVm.IsMediaLoading = true;
		attachedVm.IsMediaPlaying = false;
		attachedVm.MediaPlaybackError = null;
		attachedVm.MediaPositionSeconds = 0.0;

		if (data.IsVideo) {
			ShowMediaSurface();
		} else {
			HideMediaSurface();
		}

		player.OpenAsync(
			openedStream,
			defaultPlaylistItem: true,
			defaultVideo: data.IsVideo,
			defaultAudio: true,
			defaultSubtitles: false
		);
	}

	private void OnMediaPlayerOpenCompleted(object? sender, OpenCompletedArgs e) {
		int capturedToken = mediaLoadToken;
		_ = Dispatcher.BeginInvoke(() => {
			if (mediaDisposed || capturedToken != mediaLoadToken || attachedVm is null || mediaPlayer is null || !ReferenceEquals(sender, mediaPlayer) || activeMediaData is null) {
				return;
			}

			attachedVm.IsMediaLoading = false;
			if (!string.IsNullOrWhiteSpace(e.Error)) {
				HideMediaSurface();
				attachedVm.IsMediaPlaying = false;
				attachedVm.MediaPlaybackError = LocalizationManager.FormatText(AppStrings.PreviewPane_MediaDecodeFailedFormat, e.Error);
				return;
			}

			double durationSec = mediaPlayer.Duration > 0
				? (mediaPlayer.Duration / (double)TimeSpan.TicksPerSecond)
				: (activeMediaData.Duration100Ns > 0 ? TimeSpan.FromTicks(activeMediaData.Duration100Ns).TotalSeconds : 0.0);
			attachedVm.MediaDurationSeconds = durationSec;
			attachedVm.MediaPositionSeconds = 0.0;
			attachedVm.IsMediaPlaying = IsPlayerPlaying(mediaPlayer);

			ApplyEnrichedMediaMetadata(mediaPlayer, activeMediaData, durationSec);

			if (activeMediaData.IsVideo && IsVisible && attachedVm.IsOpen) {
				ShowMediaSurface();
				try {
					mediaPlayer.Seek(0, forward: false);
					mediaPlayer.RequestRender();
				} catch (Exception ex) {
					Debug.WriteLine(ex);
				}
			} else {
				HideMediaSurface();
			}
		});
	}

	private void ApplyEnrichedMediaMetadata(Player player, MediaPreviewData data, double durationSec) {
		if (attachedVm is null) {
			return;
		}

		VideoStream? vStream = player.Video.Stream;
		AudioStream? aStream = player.Audio.Stream;

		int width = vStream is { Width: > 0 } ? (int)vStream.Width : data.VideoWidth;
		int height = vStream is { Height: > 0 } ? (int)vStream.Height : data.VideoHeight;
		double fps = vStream is { FPS: > 0 } ? vStream.FPS : 0.0;
		string vCodec = vStream?.Codec?.ToUpperInvariant() ?? string.Empty;
		string aCodec = aStream?.Codec?.ToUpperInvariant() ?? string.Empty;
		int sampleRate = aStream is { SampleRate: > 0 } ? aStream.SampleRate : player.Audio.SampleRate;
		int channels = aStream is { Channels: > 0 } ? aStream.Channels : 0;

		double bitrateKbps = 0.0;
		if (player.Video.BitRate > 0) {
			bitrateKbps = player.Video.BitRate;
		} else if (data.BitrateBps > 0) {
			bitrateKbps = data.BitrateBps / 1000.0;
		} else if (durationSec >= 0.2 && data.FileSizeBytes > 0) {
			bitrateKbps = data.FileSizeBytes * 8.0 / (durationSec * 1000.0);
		}

		string rateText = bitrateKbps >= 2500.0
			? $"{bitrateKbps / 1000.0:F1} Mbps"
			: (bitrateKbps > 0 ? $"{Math.Round(bitrateKbps):F0} kbps" : string.Empty);

		List<string> subtitleParts = [];
		if (data.IsVideo && width > 0 && height > 0) {
			subtitleParts.Add($"{width}×{height}");
		}
		if (data.IsVideo && fps > 0.0) {
			subtitleParts.Add($"{fps:0.##}fps");
		}
		if (data.IsVideo && !string.IsNullOrEmpty(vCodec)) {
			subtitleParts.Add(string.IsNullOrEmpty(aCodec) ? vCodec : $"{vCodec}/{aCodec}");
		} else if (!data.IsVideo && !string.IsNullOrEmpty(aCodec)) {
			subtitleParts.Add(aCodec);
		}
		subtitleParts.Add(FileFormatHelper.FormatSize(data.FileSizeBytes));

		List<PreviewKeyValueItem> props = [
			new PreviewKeyValueItem(AppStrings.Preview_Prop_Format, data.ContainerLabel),
			new PreviewKeyValueItem(AppStrings.Preview_Prop_FileSize, FileFormatHelper.FormatSize(data.FileSizeBytes)),
		];
		if (data.IsVideo && width > 0 && height > 0) {
			props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_Resolution, FileExtendedMetadataService.FormatDimensionsWithAspectRatio(width, height)));
		}
		if (data.IsVideo && !string.IsNullOrEmpty(vCodec)) {
			props.Add(new PreviewKeyValueItem(AppStrings.PreviewPane_MediaProp_VideoCodec, fps > 0.0 ? $"{vCodec} ({fps:0.##} fps)" : vCodec));
		}
		if (!string.IsNullOrEmpty(aCodec)) {
			props.Add(new PreviewKeyValueItem(AppStrings.PreviewPane_MediaProp_AudioCodec, aCodec));
		}
		if (sampleRate > 0) {
			string chLabel = channels switch {
				1 => AppStrings.PreviewPane_AudioMono,
				2 => AppStrings.PreviewPane_AudioStereo,
				> 2 => LocalizationManager.FormatText(AppStrings.PreviewPane_AudioChannelsFormat, channels),
				_ => string.Empty,
			};
			props.Add(new PreviewKeyValueItem(AppStrings.PreviewPane_MediaProp_SampleRate, string.IsNullOrEmpty(chLabel) ? $"{sampleRate:N0} Hz" : $"{sampleRate:N0} Hz, {chLabel}"));
		}
		if (durationSec > 0.0) {
			props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_Duration, FormatDurationClock(durationSec)));
		}
		if (!string.IsNullOrEmpty(rateText)) {
			props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_Bitrate, rateText));
		}

		attachedVm.UpdateMediaMetadataFromPlayer(string.Join(" · ", subtitleParts), props);
	}

	private void OnMediaPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e) {
		if (mediaDisposed || mediaPlayer is null || !ReferenceEquals(sender, mediaPlayer) || e.PropertyName != nameof(Player.Status)) {
			return;
		}
		Player player = mediaPlayer;
		int capturedToken = mediaLoadToken;
		_ = Dispatcher.BeginInvoke(() => {
			if (mediaDisposed || capturedToken != mediaLoadToken || attachedVm is null || !ReferenceEquals(mediaPlayer, player)) {
				return;
			}
			bool playing = IsPlayerPlaying(player);
			attachedVm.IsMediaPlaying = playing;
			if (playing) {
				if (!mediaProgressTimer.IsEnabled) {
					mediaProgressTimer.Start();
				}
			} else {
				mediaProgressTimer.Stop();
			}

			if (player.Status == Status.Ended) {
				if (attachedVm.IsMediaLoopEnabled && IsVisible && attachedVm.IsOpen) {
					pendingLoopPlay = true;
					player.Seek(0, forward: false);
				} else {
					attachedVm.IsMediaPlaying = false;
					if (attachedVm.MediaDurationSeconds > 0.0) {
						attachedVm.MediaPositionSeconds = attachedVm.MediaDurationSeconds;
					}
				}
			}
		});
	}

	private void OnMediaPlayerSeekResultCompleted(object? sender, FlyleafSeekResult e) {
		if ((!pendingLoopPlay && !pendingPlayAfterSeek) || mediaDisposed || mediaPlayer is null || !ReferenceEquals(sender, mediaPlayer)) {
			return;
		}
		int capturedToken = mediaLoadToken;
		_ = Dispatcher.BeginInvoke(() => {
			if (mediaDisposed || capturedToken != mediaLoadToken || mediaPlayer is null || !ReferenceEquals(sender, mediaPlayer) || attachedVm is null || (!pendingLoopPlay && !pendingPlayAfterSeek)) {
				return;
			}
			bool shouldPlay = (pendingLoopPlay && attachedVm.IsMediaLoopEnabled) || pendingPlayAfterSeek;
			pendingLoopPlay = false;
			pendingPlayAfterSeek = false;
			if (!e.Cancelled && shouldPlay && IsVisible && attachedVm.IsOpen) {
				mediaPlayer.Play();
				attachedVm.IsMediaPlaying = true;
				mediaProgressTimer.Start();
			}
		});
	}

	private void OnMediaProgressTick(object? sender, EventArgs e) {
		if (mediaPlayer is null || attachedVm is null) {
			mediaProgressTimer.Stop();
			return;
		}
		bool playing = IsPlayerPlaying(mediaPlayer);
		attachedVm.IsMediaPlaying = playing;
		if (!isScrubbingSeek) {
			double curSec = Math.Max(0.0, mediaPlayer.CurTime / (double)TimeSpan.TicksPerSecond);
			attachedVm.MediaPositionSeconds = attachedVm.MediaDurationSeconds > 0.0
				? Math.Min(curSec, attachedVm.MediaDurationSeconds)
				: curSec;
		}
		if (!playing) {
			mediaProgressTimer.Stop();
		}
	}

	private void StopPlayerKeepingData(int token) {
		isScrubbingSeek = false;
		mediaProgressTimer.Stop();
		pendingLoopPlay = false;
		pendingPlayAfterSeek = false;
		if (token == mediaLoadToken && mediaPlayer is not null) {
			try {
				mediaPlayer.Stop();
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
		DisposeActiveMediaStream();
	}

	private void StopAndHideMedia() {
		mediaLoadToken++;
		isScrubbingSeek = false;
		pendingLoopPlay = false;
		pendingPlayAfterSeek = false;
		mediaProgressTimer.Stop();
		activeMediaData = null;

		if (mediaPlayer is not null) {
			try {
				mediaPlayer.Stop();
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
		DisposeActiveMediaStream();
		HideMediaSurface();
		if (attachedVm is not null) {
			attachedVm.IsMediaPlaying = false;
			attachedVm.IsMediaLoading = false;
		}
	}

	private void ReleaseHiddenMediaStream() {
		StopPlayerKeepingData(mediaLoadToken);
		if (attachedVm is not null) {
			attachedVm.IsMediaPlaying = false;
			attachedVm.IsMediaLoading = false;
		}
		HideMediaSurface();
	}

	private void ShowMediaSurface() {
		if (!IsLoaded || !IsVisible || activeMediaData is not { IsVideo: true, IsArchiveEntry: false } || mediaFlyleafHost is null) {
			return;
		}
		Window? hostWindow = Window.GetWindow(this) ?? mediaFlyleafHost.Owner;
		if (hostWindow is not null) {
			lastKnownHostWindow = hostWindow;
		}
		IInputElement? prevFocus = hostWindow is not null ? FocusManager.GetFocusedElement(hostWindow) : null;
		MediaHostContainer.Visibility = Visibility.Visible;
		mediaFlyleafHost.Visibility = Visibility.Visible;
		try {
			bool shownAny = false;
			if (mediaFlyleafHost.Surface is { IsVisible: false } surface) {
				TryDisableShowActivated(surface);
				surface.Show();
				shownAny = true;
			}
			if (mediaFlyleafHost.Overlay is { IsVisible: false } overlay && !ReferenceEquals(overlay, mediaFlyleafHost.Surface)) {
				TryDisableShowActivated(overlay);
				overlay.Show();
				shownAny = true;
			}
			if (shownAny) {
				ReclaimFocusFromMediaHostIfNeeded(hostWindow, prevFocus);
			}
			mediaFlyleafHost.InvalidateMeasure();
			mediaFlyleafHost.InvalidateVisual();
			if (mediaPlayer is not null && !IsPlayerPlaying(mediaPlayer)) {
				mediaPlayer.RequestRender();
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private void HideMediaSurface(Window? hostOverride = null) {
		try {
			ReclaimFocusFromMediaHostIfNeeded(hostOverride);
			if (mediaFlyleafHost is not null) {
				mediaFlyleafHost.Overlay?.Hide();
				mediaFlyleafHost.Surface?.Hide();
				mediaFlyleafHost.Visibility = Visibility.Collapsed;
			}
			MediaHostContainer.Visibility = Visibility.Collapsed;
			ReclaimFocusFromMediaHostIfNeeded(hostOverride);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private Window? ResolveHostWindow() =>
		Window.GetWindow(this) ?? mediaFlyleafHost?.Owner ?? lastKnownHostWindow;

	private void ReclaimFocusFromMediaHostIfNeeded(Window? hostOverride = null, IInputElement? preferredFocus = null) {
		Window? hostWindow = hostOverride ?? ResolveHostWindow();
		if (hostWindow is null || !hostWindow.IsVisible) {
			return;
		}
		nint focusedHwnd = GetFocus();
		nint surfaceHwnd = mediaFlyleafHost?.SurfaceHandle ?? nint.Zero;
		nint overlayHwnd = mediaFlyleafHost?.OverlayHandle ?? nint.Zero;
		bool hostOwnsWin32Focus = focusedHwnd != nint.Zero
			&& ((surfaceHwnd != nint.Zero && (focusedHwnd == surfaceHwnd || IsChild(surfaceHwnd, focusedHwnd)))
				|| (overlayHwnd != nint.Zero && (focusedHwnd == overlayHwnd || IsChild(overlayHwnd, focusedHwnd))));
		bool hostOwnsWpfFocus = mediaFlyleafHost?.Surface?.IsKeyboardFocusWithin == true
			|| mediaFlyleafHost?.Overlay?.IsKeyboardFocusWithin == true;
		bool nullFocusOnActiveHost = focusedHwnd == nint.Zero && hostWindow.IsActive;
		if (hostOwnsWin32Focus || hostOwnsWpfFocus || nullFocusOnActiveHost) {
			if (PresentationSource.FromVisual(hostWindow) is HwndSource { IsDisposed: false } source && source.Handle != nint.Zero) {
				_ = SetFocus(source.Handle);
			}
			UIElement? restoreTarget = (preferredFocus ?? FocusManager.GetFocusedElement(hostWindow)) as UIElement;
			if (restoreTarget is not null and not Window && restoreTarget.IsVisible && restoreTarget.Focusable) {
				_ = Keyboard.Focus(restoreTarget);
			} else if (FocusReturnRequested is not null) {
				FocusReturnRequested.Invoke();
			} else {
				_ = hostWindow.Focus();
			}
		}
	}

	private void ToggleMediaPlayPause() {
		if (mediaPlayer is null || attachedVm is null || activeMediaData is null || activeMediaData.IsArchiveEntry) {
			return;
		}
		pendingLoopPlay = false;
		pendingPlayAfterSeek = false;
		if (IsPlayerPlaying(mediaPlayer)) {
			mediaPlayer.Pause();
			attachedVm.IsMediaPlaying = false;
			mediaProgressTimer.Stop();
		} else {
			if (mediaPlayer.Status == Status.Ended) {
				pendingPlayAfterSeek = true;
				mediaPlayer.Seek(0, forward: false);
				return;
			}
			mediaPlayer.Play();
			attachedVm.IsMediaPlaying = true;
			mediaProgressTimer.Start();
		}
	}

	private void MediaPlayPauseButton_Click(object sender, RoutedEventArgs e) => ToggleMediaPlayPause();

	private void MediaLoopButton_Click(object sender, RoutedEventArgs e) {
		if (attachedVm is null) {
			return;
		}
		bool next = !attachedVm.IsMediaLoopEnabled;
		attachedVm.IsMediaLoopEnabled = next;
		mediaPlayer?.LoopPlayback = next;
	}

	private void MediaMuteButton_Click(object sender, RoutedEventArgs e) {
		if (attachedVm is null) {
			return;
		}
		bool next = !attachedVm.IsMediaMuted;
		attachedVm.IsMediaMuted = next;
		mediaPlayer?.Audio.Mute = next;
	}

	private void MediaVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) {
		if (attachedVm is null) {
			return;
		}
		int vol = Math.Clamp((int)Math.Round(e.NewValue), 0, 100);
		attachedVm.MediaVolume = vol;
		if (mediaPlayer is not null) {
			mediaPlayer.Audio.Volume = vol;
			if (vol > 0 && mediaPlayer.Audio.Mute && attachedVm.IsMediaMuted) {
				attachedVm.IsMediaMuted = false;
				mediaPlayer.Audio.Mute = false;
			}
		}
	}

	private void MediaSeekSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
		pendingLoopPlay = false;
		pendingPlayAfterSeek = false;
		isScrubbingSeek = true;
	}

	private void MediaSeekSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
		if (!isScrubbingSeek) {
			return;
		}
		CommitSeekFromSlider();
		isScrubbingSeek = false;
	}

	private void MediaSeekSlider_DragStarted(object sender, DragStartedEventArgs e) {
		pendingLoopPlay = false;
		pendingPlayAfterSeek = false;
		isScrubbingSeek = true;
	}

	private void MediaSeekSlider_DragCompleted(object sender, DragCompletedEventArgs e) {
		if (!isScrubbingSeek) {
			return;
		}
		CommitSeekFromSlider();
		isScrubbingSeek = false;
	}

	private void MediaSeekSlider_LostMouseCapture(object sender, MouseEventArgs e) {
		if (isScrubbingSeek && Mouse.LeftButton != MouseButtonState.Pressed) {
			isScrubbingSeek = false;
		}
	}

	private void MediaSeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) {
		if (isScrubbingSeek && attachedVm is not null) {
			attachedVm.MediaPositionSeconds = e.NewValue;
		}
	}

	private void CommitSeekFromSlider() {
		if (mediaPlayer is null || attachedVm is null || attachedVm.MediaDurationSeconds <= 0.0) {
			return;
		}
		int targetMs = (int)Math.Clamp(Math.Round(MediaSeekSlider.Value * 1000.0), 0.0, attachedVm.MediaDurationSeconds * 1000.0);
		attachedVm.MediaPositionSeconds = targetMs / 1000.0;
		mediaPlayer.Seek(targetMs, forward: false);
	}

	private static bool IsPlayerPlaying(Player player) => player.IsPlaying || player.Status == Status.Playing;

	private static string FormatDurationClock(double seconds) {
		if (!double.IsFinite(seconds) || seconds <= 0.0) {
			return "00:00";
		}
		TimeSpan ts = TimeSpan.FromSeconds(seconds < 1.0 ? 1.0 : seconds);
		return ts.TotalHours >= 1.0
			? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
			: $"{ts.Minutes:D2}:{ts.Seconds:D2}";
	}

	[DllImport("user32.dll")]
	private static extern nint GetFocus();

	[DllImport("user32.dll")]
	private static extern nint SetFocus(nint hWnd);

	[DllImport("user32.dll")]
	private static extern bool IsChild(nint hWndParent, nint hWnd);

	private void RebuildCsvTableVisual(TabularPreviewData? table) {
		CsvTableHostGrid.Children.Clear();
		CsvTableHostGrid.RowDefinitions.Clear();
		CsvTableHostGrid.ColumnDefinitions.Clear();

		if (table is null || table.Headers.Count == 0) {
			return;
		}

		int colCount = table.Headers.Count;
		for (int c = 0; c < colCount; c++) {
			CsvTableHostGrid.ColumnDefinitions.Add(new ColumnDefinition {
				Width = GridLength.Auto,
				MinWidth = 72.0,
				MaxWidth = 260.0,
			});
		}

		CsvTableHostGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(28.0) });
		for (int r = 0; r < table.Rows.Count; r++) {
			CsvTableHostGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(26.0) });
		}

		// 表头行
		for (int c = 0; c < colCount; c++) {
			Border headerCell = new() {
				Padding = new Thickness(10, 0, 10, 0),
				BorderThickness = new Thickness(0, 0, 1, 1),
			};
			headerCell.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.Header");
			headerCell.SetResourceReference(Border.BorderBrushProperty, "Brush.Border.Subtle");

			TextBlock headerText = new() {
				Text = table.Headers[c],
				FontSize = 12.0,
				FontWeight = FontWeights.SemiBold,
				VerticalAlignment = VerticalAlignment.Center,
				TextTrimming = TextTrimming.CharacterEllipsis,
				ToolTip = table.Headers[c],
			};
			headerText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Secondary");
			headerCell.Child = headerText;

			Grid.SetRow(headerCell, 0);
			Grid.SetColumn(headerCell, c);
			_ = CsvTableHostGrid.Children.Add(headerCell);
		}

		// 数据行（斑马纹 + 单行省略）
		for (int r = 0; r < table.Rows.Count; r++) {
			IReadOnlyList<string> rowCells = table.Rows[r];
			bool isAlt = (r & 1) == 1;

			for (int c = 0; c < colCount; c++) {
				string val = c < rowCells.Count ? rowCells[c] : string.Empty;
				Border dataCell = new() {
					Padding = new Thickness(10, 0, 10, 0),
					BorderThickness = new Thickness(0, 0, 1, 1),
				};
				if (isAlt) {
					dataCell.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.RowAlternate");
				}
				dataCell.SetResourceReference(Border.BorderBrushProperty, "Brush.Border.Subtle");

				TextBlock cellText = new() {
					Text = val,
					FontSize = 12.0,
					VerticalAlignment = VerticalAlignment.Center,
					TextTrimming = TextTrimming.CharacterEllipsis,
					ToolTip = val.Length > 24 ? val : null,
				};
				cellText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Primary");
				dataCell.Child = cellText;

				Grid.SetRow(dataCell, r + 1);
				Grid.SetColumn(dataCell, c);
				_ = CsvTableHostGrid.Children.Add(dataCell);
			}
		}
	}
}
