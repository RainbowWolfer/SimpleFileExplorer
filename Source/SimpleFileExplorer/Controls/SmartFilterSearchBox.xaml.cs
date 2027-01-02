using RW.Icons;
using SimpleFileExplorer.Strings;
using SimpleFileExplorer.Framework.FileSystem;
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace SimpleFileExplorer.Controls;

/// <summary>
/// 顶栏二合一实时过滤与异步递归搜索输入框：
/// 1. 过滤态（Ctrl+Shift+F）：敲击即筛当前目录，按回车或下方向键直接跳入结果列表；
/// 2. 递归搜索态（Ctrl+F 或在过滤态按 Ctrl+Enter）：支持右侧展开多维搜索条件面板（目标类型、正则/大小写、文件大小、修改时间、深度、自定义隐藏规则、压缩包穿透及文件内容扫描）。
/// </summary>
public partial class SmartFilterSearchBox : UserControl {
	public static readonly DependencyProperty QueryTextProperty = DependencyProperty.Register(
		nameof(QueryText),
		typeof(string),
		typeof(SmartFilterSearchBox),
		new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnStatePropertyChanged)
	);

	public static readonly DependencyProperty IsRecursiveSearchModeProperty = DependencyProperty.Register(
		nameof(IsRecursiveSearchMode),
		typeof(bool),
		typeof(SmartFilterSearchBox),
		new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnStatePropertyChanged)
	);

	public static readonly DependencyProperty IsSearchRunningProperty = DependencyProperty.Register(
		nameof(IsSearchRunning),
		typeof(bool),
		typeof(SmartFilterSearchBox),
		new PropertyMetadata(false, OnStatePropertyChanged)
	);

	public static readonly DependencyProperty HasActiveFilterOrSearchProperty = DependencyProperty.Register(
		nameof(HasActiveFilterOrSearch),
		typeof(bool),
		typeof(SmartFilterSearchBox),
		new PropertyMetadata(false, OnStatePropertyChanged)
	);

	public static readonly DependencyProperty FilterProfileProperty = DependencyProperty.Register(
		nameof(FilterProfile),
		typeof(RecursiveSearchFilterProfile),
		typeof(SmartFilterSearchBox),
		new FrameworkPropertyMetadata(
			RecursiveSearchFilterProfile.Default,
			FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
			OnStatePropertyChanged
		)
	);

	public static readonly DependencyProperty DefaultShowHiddenItemsProperty = DependencyProperty.Register(
		nameof(DefaultShowHiddenItems),
		typeof(bool),
		typeof(SmartFilterSearchBox),
		new PropertyMetadata(false, OnStatePropertyChanged)
	);

	private bool suppressTextCallback;
	private bool suppressPopupSync;
	private bool isImeComposing;
	private long lastPopupClosedTick;
	private Window? attachedHostWindow;

	public string QueryText {
		get => (string)GetValue(QueryTextProperty);
		set => SetValue(QueryTextProperty, value);
	}

	public bool IsRecursiveSearchMode {
		get => (bool)GetValue(IsRecursiveSearchModeProperty);
		set => SetValue(IsRecursiveSearchModeProperty, value);
	}

	public bool IsSearchRunning {
		get => (bool)GetValue(IsSearchRunningProperty);
		set => SetValue(IsSearchRunningProperty, value);
	}

	public bool HasActiveFilterOrSearch {
		get => (bool)GetValue(HasActiveFilterOrSearchProperty);
		set => SetValue(HasActiveFilterOrSearchProperty, value);
	}

	public RecursiveSearchFilterProfile FilterProfile {
		get => (GetValue(FilterProfileProperty) as RecursiveSearchFilterProfile) ?? RecursiveSearchFilterProfile.Default;
		set => SetValue(FilterProfileProperty, value ?? RecursiveSearchFilterProfile.Default);
	}

	public bool DefaultShowHiddenItems {
		get => (bool)GetValue(DefaultShowHiddenItemsProperty);
		set => SetValue(DefaultShowHiddenItemsProperty, value);
	}

	public bool IsOptionsPopupOpen {
		get => SearchOptionsPopup.IsOpen;
		set => SearchOptionsPopup.IsOpen = value;
	}

	public event Action<string>? LiveFilterTextChanged;

	public event Action<string>? RecursiveSearchSubmitted;

	public event Action<string>? RecursiveSearchInNewTabSubmitted;

	public event Action? StopSearchRequested;

	public event Action? ClearRequested;

	public event Action? FocusResultsListRequested;

	public event Action? ConfigureCustomHideRulesRequested;

	public SmartFilterSearchBox() {
		InitializeComponent();
		Loaded += SmartFilterSearchBox_Loaded;
		Unloaded += SmartFilterSearchBox_Unloaded;
		TextCompositionManager.AddPreviewTextInputStartHandler(QueryTextBox, QueryTextBox_PreviewTextInputStart);
		TextCompositionManager.AddPreviewTextInputUpdateHandler(QueryTextBox, QueryTextBox_PreviewTextInputUpdate);
		TextCompositionManager.AddPreviewTextInputHandler(QueryTextBox, QueryTextBox_PreviewTextInput);
		SyncPopupControlsFromProfile();
		UpdateVisualState();
	}

	public void ActivateBox(bool recursiveSearchMode) {
		IsRecursiveSearchMode = recursiveSearchMode;
		UpdateVisualState();

		_ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => {
			_ = QueryTextBox.Focus();
			Keyboard.Focus(QueryTextBox);
			QueryTextBox.SelectAll();
		});
	}

	private void SmartFilterSearchBox_Loaded(object sender, RoutedEventArgs e) {
		Window? host = Window.GetWindow(this);
		if (!ReferenceEquals(attachedHostWindow, host)) {
			DetachHostWindowEvents();
			attachedHostWindow = host;
			if (attachedHostWindow is not null) {
				attachedHostWindow.Deactivated += HostWindow_DeactivatedOrMoved;
				attachedHostWindow.LocationChanged += HostWindow_DeactivatedOrMoved;
				attachedHostWindow.StateChanged += HostWindow_DeactivatedOrMoved;
			}
		}
	}

	private void SmartFilterSearchBox_Unloaded(object sender, RoutedEventArgs e) {
		SearchOptionsPopup.IsOpen = false;
		DetachHostWindowEvents();
	}

	private void DetachHostWindowEvents() {
		if (attachedHostWindow is not null) {
			attachedHostWindow.Deactivated -= HostWindow_DeactivatedOrMoved;
			attachedHostWindow.LocationChanged -= HostWindow_DeactivatedOrMoved;
			attachedHostWindow.StateChanged -= HostWindow_DeactivatedOrMoved;
			attachedHostWindow = null;
		}
	}

	private void HostWindow_DeactivatedOrMoved(object? sender, EventArgs e) {
		if (SearchOptionsPopup.IsOpen && SearchOptionsPopup.StaysOpen == false) {
			SearchOptionsPopup.IsOpen = false;
		}
	}

	private static void OnStatePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is not SmartFilterSearchBox box) {
			return;
		}

		if (e.Property == QueryTextProperty) {
			string incoming = (e.NewValue as string) ?? string.Empty;
			if (!string.Equals(box.QueryTextBox.Text, incoming, StringComparison.Ordinal)) {
				box.suppressTextCallback = true;
				box.QueryTextBox.Text = incoming;
				box.suppressTextCallback = false;
			}
		} else if (e.Property == IsRecursiveSearchModeProperty && e.NewValue is false) {
			box.SearchOptionsPopup.IsOpen = false;
		}

		if (e.Property == FilterProfileProperty || e.Property == DefaultShowHiddenItemsProperty || e.Property == QueryTextProperty) {
			box.SyncPopupControlsFromProfile();
		}

		box.UpdateVisualState();
	}

	private void UpdateVisualState() {
		bool isRecursive = IsRecursiveSearchMode;
		bool isRunning = IsSearchRunning;
		string currentText = QueryTextBox.Text ?? string.Empty;
		bool hasText = currentText.Length > 0;
		RecursiveSearchFilterProfile profile = FilterProfile;
		bool hasAdvFilters = isRecursive && profile.HasActiveFilters;
		bool isActive = hasText || HasActiveFilterOrSearch || isRunning || hasAdvFilters;

		ModeIcon.Icon = isRecursive ? IconNameEnum.Search_Regular : IconNameEnum.Filter_Regular;
		ModeIcon.SetResourceReference(
			IconView.ForegroundProperty,
			(isRecursive || isActive) ? "Brush.Accent.Text" : "Brush.Text.Muted"
		);

		ModeToggleButton.ToolTip = isRecursive
			? AppStrings.FilterBox_Tooltip_ModeRecursive
			: AppStrings.FilterBox_Tooltip_ModeLiveFilter;

		WatermarkText.Text = isRecursive
			? (profile.CanRunWithoutNameQuery ? AppStrings.FilterBox_Placeholder_RunByFilters : AppStrings.FilterBox_Placeholder_RecursiveSearch)
			: AppStrings.FilterBox_Placeholder_LiveFilter;
		WatermarkText.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;

		StopSearchButton.Visibility = isRunning ? Visibility.Visible : Visibility.Collapsed;
		ClearQueryButton.Visibility = (!isRunning && (hasText || HasActiveFilterOrSearch))
			? Visibility.Visible
			: Visibility.Collapsed;
		bool canRunRecursiveNow = isRecursive && !isRunning && (currentText.Trim().Length > 0 || profile.CanRunWithoutNameQuery);
		RunSearchButton.Visibility = canRunRecursiveNow ? Visibility.Visible : Visibility.Collapsed;

		SearchOptionsDivider.Visibility = isRecursive ? Visibility.Visible : Visibility.Collapsed;
		SearchOptionsButton.Visibility = isRecursive ? Visibility.Visible : Visibility.Collapsed;
		ActiveFilterDot.Visibility = hasAdvFilters ? Visibility.Visible : Visibility.Collapsed;

		bool highlightOptionsBtn = SearchOptionsPopup.IsOpen || hasAdvFilters;
		SearchOptionsIcon.SetResourceReference(
			IconView.ForegroundProperty,
			highlightOptionsBtn ? "Brush.Accent.Text" : "Brush.Text.Secondary"
		);
		SearchOptionsChevron.SetResourceReference(
			IconView.ForegroundProperty,
			highlightOptionsBtn ? "Brush.Accent.Text" : "Brush.Text.Muted"
		);
		SearchOptionsButton.ToolTip = hasAdvFilters
			? LocalizationManager.FormatText(AppStrings.FilterBox_Tooltip_RecursiveFiltersCountFormat, profile.ActiveFilterCount)
			: AppStrings.FilterBox_Tooltip_RecursiveFilters;

		bool hasFocus = QueryTextBox.IsKeyboardFocusWithin || SearchOptionsPopup.IsOpen;
		OuterBorder.SetResourceReference(
			Border.BorderBrushProperty,
			(hasFocus || isActive) ? "Brush.Accent" : "Brush.Border.Default"
		);

		UpdatePopupValidationAndFooter();
	}

	private void SyncPopupControlsFromProfile() {
		if (suppressPopupSync) {
			return;
		}

		suppressPopupSync = true;
		try {
			RecursiveSearchFilterProfile p = FilterProfile;

			TargetAllPill.IsChecked = p.TargetKind == SearchTargetKind.All;
			TargetFilesPill.IsChecked = p.TargetKind == SearchTargetKind.FilesOnly;
			TargetDirsPill.IsChecked = p.TargetKind == SearchTargetKind.DirectoriesOnly;

			SyntaxWildcardPill.IsChecked = !p.UseRegex;
			SyntaxRegexPill.IsChecked = p.UseRegex;
			CaseSensitivePill.IsChecked = p.CaseSensitive;

			SizeAnyPill.IsChecked = p.SizePreset == SearchSizePreset.Any;
			SizeEmptyPill.IsChecked = p.SizePreset == SearchSizePreset.EmptyZero;
			SizeTinyPill.IsChecked = p.SizePreset == SearchSizePreset.TinyUnder16KB;
			SizeSmallPill.IsChecked = p.SizePreset == SearchSizePreset.Small16KBTo1MB;
			SizeMediumPill.IsChecked = p.SizePreset == SearchSizePreset.Medium1MBTo100MB;
			SizeLargePill.IsChecked = p.SizePreset == SearchSizePreset.LargeOver100MB;
			SizeHugePill.IsChecked = p.SizePreset == SearchSizePreset.HugeOver1GB;
			SizeCustomPill.IsChecked = p.SizePreset == SearchSizePreset.CustomRange;
			CustomSizePanel.Visibility = p.SizePreset == SearchSizePreset.CustomRange ? Visibility.Visible : Visibility.Collapsed;

			if (!string.Equals(CustomMinSizeTextBox.Text, p.CustomMinSizeText, StringComparison.Ordinal)) {
				CustomMinSizeTextBox.Text = p.CustomMinSizeText;
			}
			if (!string.Equals(CustomMaxSizeTextBox.Text, p.CustomMaxSizeText, StringComparison.Ordinal)) {
				CustomMaxSizeTextBox.Text = p.CustomMaxSizeText;
			}
			CustomMinWatermark.Visibility = string.IsNullOrEmpty(CustomMinSizeTextBox.Text) ? Visibility.Visible : Visibility.Collapsed;
			CustomMaxWatermark.Visibility = string.IsNullOrEmpty(CustomMaxSizeTextBox.Text) ? Visibility.Visible : Visibility.Collapsed;

			DateAnyPill.IsChecked = p.DatePreset == SearchDatePreset.Any;
			DateTodayPill.IsChecked = p.DatePreset == SearchDatePreset.Today;
			Date24hPill.IsChecked = p.DatePreset == SearchDatePreset.Last24Hours;
			Date7dPill.IsChecked = p.DatePreset == SearchDatePreset.Last7Days;
			Date30dPill.IsChecked = p.DatePreset == SearchDatePreset.Last30Days;
			Date1yPill.IsChecked = p.DatePreset == SearchDatePreset.Last1Year;

			DepthAllPill.IsChecked = p.MaxDepth <= 0;
			Depth1Pill.IsChecked = p.MaxDepth == 1;
			Depth2Pill.IsChecked = p.MaxDepth == 2;
			Depth3Pill.IsChecked = p.MaxDepth == 3;
			Depth5Pill.IsChecked = p.MaxDepth == 5;

			if (!string.Equals(ContentQueryTextBox.Text, p.ContentQuery, StringComparison.Ordinal)) {
				ContentQueryTextBox.Text = p.ContentQuery;
			}
			bool hasContent = !string.IsNullOrEmpty(ContentQueryTextBox.Text);
			ContentQueryWatermark.Visibility = hasContent ? Visibility.Collapsed : Visibility.Visible;
			ClearContentQueryButton.Visibility = hasContent ? Visibility.Visible : Visibility.Collapsed;

			bool fileFiltersApplicable = p.TargetKind != SearchTargetKind.DirectoriesOnly;
			SizeSectionPanel.IsEnabled = fileFiltersApplicable;
			SizeSectionPanel.Opacity = fileFiltersApplicable ? 1.0 : 0.45;
			ContentSectionPanel.IsEnabled = fileFiltersApplicable;
			ContentSectionPanel.Opacity = fileFiltersApplicable ? 1.0 : 0.45;

			ApplyCustomHideRulesCheckBox.IsChecked = p.ApplyCustomHideRules;
			IncludeHiddenCheckBox.IsChecked = p.ResolveIncludeHidden(DefaultShowHiddenItems);
			SearchArchivesCheckBox.IsChecked = p.SearchInsideArchives;
		} finally {
			suppressPopupSync = false;
		}

		UpdatePopupValidationAndFooter();
	}

	private bool EvaluateValidationState(out string? regexError, out string? sizeError) {
		regexError = null;
		sizeError = null;

		RecursiveSearchFilterProfile p = FilterProfile;
		string trimmedQuery = (QueryTextBox.Text ?? string.Empty).Trim();

		if (p.UseRegex && trimmedQuery.Length > 0) {
			FileQueryMatcher testMatcher = new(trimmedQuery, useRegex: true, caseSensitive: p.CaseSensitive);
			if (testMatcher.IsInvalidRegex) {
				regexError = LocalizationManager.FormatText(AppStrings.FilterBox_Error_InvalidRegexFormat, testMatcher.RegexError);
			}
		}

		if (p.TargetKind != SearchTargetKind.DirectoriesOnly
			&& !p.TryResolveSizeBounds(out _, out _, out string? resolvedSizeErr)) {
			sizeError = resolvedSizeErr;
		}

		return regexError is null && sizeError is null;
	}

	private void UpdatePopupValidationAndFooter() {
		bool isValid = EvaluateValidationState(out string? regexErr, out string? sizeErr);

		RegexValidationText.Text = regexErr ?? string.Empty;
		RegexValidationText.Visibility = regexErr is not null ? Visibility.Visible : Visibility.Collapsed;

		SizeValidationText.Text = sizeErr ?? string.Empty;
		SizeValidationText.Visibility = sizeErr is not null ? Visibility.Visible : Visibility.Collapsed;

		RecursiveSearchFilterProfile p = FilterProfile;
		int activeCount = p.ActiveFilterCount;
		PopupActiveCountBadge.Visibility = activeCount > 0 ? Visibility.Visible : Visibility.Collapsed;
		PopupActiveCountText.Text = activeCount > 0 ? LocalizationManager.FormatText(AppStrings.FilterBox_Popup_ActiveCountFormat, activeCount) : string.Empty;

		ResetFiltersButton.IsEnabled = activeCount > 0;
		string trimmedQuery = (QueryTextBox.Text ?? string.Empty).Trim();
		bool canSubmit = isValid && (trimmedQuery.Length > 0 || p.CanRunWithoutNameQuery);
		RunSearchFromPopupButton.IsEnabled = canSubmit;
		RunSearchNewTabFromPopupButton.IsEnabled = canSubmit;
	}

	private void ApplyProfileMutation(RecursiveSearchFilterProfile updated) {
		FilterProfile = updated;
		SyncPopupControlsFromProfile();
		UpdateVisualState();
	}

	private void ModeToggleButton_Click(object sender, RoutedEventArgs e) {
		IsRecursiveSearchMode = !IsRecursiveSearchMode;
		UpdateVisualState();

		if (!IsRecursiveSearchMode && !HasActiveFilterOrSearch) {
			LiveFilterTextChanged?.Invoke(QueryTextBox.Text ?? string.Empty);
		}

		_ = QueryTextBox.Focus();
		QueryTextBox.SelectAll();
	}

	private void SearchOptionsButton_Click(object sender, RoutedEventArgs e) {
		if (!IsRecursiveSearchMode) {
			return;
		}

		if (SearchOptionsPopup.IsOpen) {
			SearchOptionsPopup.IsOpen = false;
			return;
		}

		if (Environment.TickCount64 - lastPopupClosedTick < 180) {
			return;
		}

		SyncPopupControlsFromProfile();
		SearchOptionsPopup.IsOpen = true;
	}

	private void CloseOptionsPopupButton_Click(object sender, RoutedEventArgs e) {
		SearchOptionsPopup.IsOpen = false;
		_ = QueryTextBox.Focus();
	}

	private void SearchOptionsPopup_Opened(object sender, EventArgs e) {
		PopupCardBorder.UpdateLayout();
		double outerW = OuterBorder.ActualWidth > 0 ? OuterBorder.ActualWidth : 240.0;
		double cardW = PopupCardBorder.ActualWidth > 0 ? PopupCardBorder.ActualWidth + 8.0 : 356.0;
		SearchOptionsPopup.HorizontalOffset = outerW - cardW;
		UpdateVisualState();
	}

	private void SearchOptionsPopup_Closed(object sender, EventArgs e) {
		SearchOptionsPopup.StaysOpen = false;
		lastPopupClosedTick = Environment.TickCount64;
		UpdateVisualState();
	}

	private void PopupCardBorder_ContextMenuOpening(object sender, ContextMenuEventArgs e) => SearchOptionsPopup.StaysOpen = true;

	private void PopupCardBorder_ContextMenuClosing(object sender, ContextMenuEventArgs e) => _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () => {
		if (SearchOptionsPopup.IsOpen) {
			SearchOptionsPopup.StaysOpen = false;
		}
	});

	private void PopupCardBorder_PreviewKeyDown(object sender, KeyEventArgs e) {
		Key actualKey = e.Key == Key.System ? e.SystemKey : e.Key;
		ModifierKeys mods = Keyboard.Modifiers;

		if (actualKey == Key.Escape) {
			SearchOptionsPopup.IsOpen = false;
			_ = QueryTextBox.Focus();
			Keyboard.Focus(QueryTextBox);
			e.Handled = true;
			return;
		}

		if (actualKey == Key.Enter) {
			bool openInNewTab = (mods & ModifierKeys.Alt) != 0;
			if (openInNewTab || mods == ModifierKeys.None) {
				TrySubmitRecursiveSearchFromUi(closePopupIfOpen: true, openInNewTab: openInNewTab);
				e.Handled = true;
			}
		}
	}

	private void TargetKindPill_Click(object sender, RoutedEventArgs e) {
		if (suppressPopupSync || sender is not ToggleButton btn || btn.Tag is not string rawTag) {
			return;
		}
		if (!Enum.TryParse(rawTag, out SearchTargetKind kind)) {
			return;
		}
		ApplyProfileMutation(FilterProfile with { TargetKind = kind });
	}

	private void SyntaxModePill_Click(object sender, RoutedEventArgs e) {
		if (suppressPopupSync || sender is not ToggleButton btn || btn.Tag is not string rawTag) {
			return;
		}
		bool useRegex = string.Equals(rawTag, "Regex", StringComparison.Ordinal);
		ApplyProfileMutation(FilterProfile with { UseRegex = useRegex });
	}

	private void CaseSensitivePill_Click(object sender, RoutedEventArgs e) {
		if (suppressPopupSync) {
			return;
		}
		ApplyProfileMutation(FilterProfile with { CaseSensitive = CaseSensitivePill.IsChecked == true });
	}

	private void SizePresetPill_Click(object sender, RoutedEventArgs e) {
		if (suppressPopupSync || sender is not ToggleButton btn || btn.Tag is not string rawTag) {
			return;
		}
		if (!Enum.TryParse(rawTag, out SearchSizePreset preset)) {
			return;
		}
		ApplyProfileMutation(FilterProfile with { SizePreset = preset });
		if (preset == SearchSizePreset.CustomRange) {
			_ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => _ = CustomMinSizeTextBox.Focus());
		}
	}

	private void CustomSizeTextBox_TextChanged(object sender, TextChangedEventArgs e) {
		if (suppressPopupSync) {
			return;
		}
		string minRaw = CustomMinSizeTextBox.Text ?? string.Empty;
		string maxRaw = CustomMaxSizeTextBox.Text ?? string.Empty;
		CustomMinWatermark.Visibility = minRaw.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
		CustomMaxWatermark.Visibility = maxRaw.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

		suppressPopupSync = true;
		try {
			FilterProfile = FilterProfile with {
				SizePreset = SearchSizePreset.CustomRange,
				CustomMinSizeText = minRaw,
				CustomMaxSizeText = maxRaw,
			};
		} finally {
			suppressPopupSync = false;
		}
		UpdateVisualState();
	}

	private void DatePresetPill_Click(object sender, RoutedEventArgs e) {
		if (suppressPopupSync || sender is not ToggleButton btn || btn.Tag is not string rawTag) {
			return;
		}
		if (!Enum.TryParse(rawTag, out SearchDatePreset preset)) {
			return;
		}
		ApplyProfileMutation(FilterProfile with { DatePreset = preset });
	}

	private void MaxDepthPill_Click(object sender, RoutedEventArgs e) {
		if (suppressPopupSync || sender is not ToggleButton btn || btn.Tag is not string rawTag) {
			return;
		}
		if (!int.TryParse(rawTag, out int depth)) {
			return;
		}
		ApplyProfileMutation(FilterProfile with { MaxDepth = Math.Max(0, depth) });
	}

	private void ContentQueryTextBox_TextChanged(object sender, TextChangedEventArgs e) {
		if (suppressPopupSync) {
			return;
		}
		string raw = ContentQueryTextBox.Text ?? string.Empty;
		ContentQueryWatermark.Visibility = raw.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
		ClearContentQueryButton.Visibility = raw.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

		suppressPopupSync = true;
		try {
			FilterProfile = FilterProfile with { ContentQuery = raw };
		} finally {
			suppressPopupSync = false;
		}
		UpdateVisualState();
	}

	private void ClearContentQueryButton_Click(object sender, RoutedEventArgs e) {
		ContentQueryTextBox.Text = string.Empty;
		_ = ContentQueryTextBox.Focus();
	}

	private void ScopeCheckBox_Click(object sender, RoutedEventArgs e) {
		if (suppressPopupSync) {
			return;
		}

		bool checkedHidden = IncludeHiddenCheckBox.IsChecked == true;
		bool? hiddenOverride = checkedHidden == DefaultShowHiddenItems ? null : checkedHidden;

		ApplyProfileMutation(FilterProfile with {
			ApplyCustomHideRules = ApplyCustomHideRulesCheckBox.IsChecked == true,
			IncludeHiddenOverride = hiddenOverride,
			SearchInsideArchives = SearchArchivesCheckBox.IsChecked == true,
		});
	}

	private void ConfigureHideRulesFromPopupButton_Click(object sender, RoutedEventArgs e) {
		SearchOptionsPopup.IsOpen = false;
		ConfigureCustomHideRulesRequested?.Invoke();
	}

	private void ResetFiltersButton_Click(object sender, RoutedEventArgs e) => ApplyProfileMutation(RecursiveSearchFilterProfile.Default);

	private void RunSearchFromPopupButton_Click(object sender, RoutedEventArgs e) => TrySubmitRecursiveSearchFromUi(closePopupIfOpen: true, openInNewTab: false);

	private void RunSearchNewTabFromPopupButton_Click(object sender, RoutedEventArgs e) => TrySubmitRecursiveSearchFromUi(closePopupIfOpen: true, openInNewTab: true);

	private void RunSearchButton_Click(object sender, RoutedEventArgs e) {
		bool openInNewTab = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
		TrySubmitRecursiveSearchFromUi(closePopupIfOpen: true, openInNewTab: openInNewTab);
	}

	private void RunSearchButton_MouseUp(object sender, MouseButtonEventArgs e) {
		if (e.ChangedButton == MouseButton.Middle) {
			TrySubmitRecursiveSearchFromUi(closePopupIfOpen: true, openInNewTab: true);
			e.Handled = true;
		}
	}

	private void TrySubmitRecursiveSearchFromUi(bool closePopupIfOpen, bool openInNewTab = false) {
		if (!IsRecursiveSearchMode) {
			IsRecursiveSearchMode = true;
		}

		string rawText = QueryTextBox.Text ?? string.Empty;
		if (!string.Equals(QueryText, rawText, StringComparison.Ordinal)) {
			QueryText = rawText;
		}

		if (!EvaluateValidationState(out _, out _)) {
			if (!SearchOptionsPopup.IsOpen) {
				SyncPopupControlsFromProfile();
				SearchOptionsPopup.IsOpen = true;
			}
			return;
		}

		string text = rawText.Trim();
		if (text.Length == 0 && !FilterProfile.CanRunWithoutNameQuery) {
			return;
		}

		if (closePopupIfOpen && SearchOptionsPopup.IsOpen) {
			SearchOptionsPopup.IsOpen = false;
		}

		if (openInNewTab) {
			RecursiveSearchInNewTabSubmitted?.Invoke(text);
		} else {
			RecursiveSearchSubmitted?.Invoke(text);
		}
	}

	private void StopSearchButton_Click(object sender, RoutedEventArgs e) => StopSearchRequested?.Invoke();

	private void ClearQueryButton_Click(object sender, RoutedEventArgs e) {
		ClearRequested?.Invoke();
		FocusResultsListRequested?.Invoke();
	}

	private void QueryTextBox_TextChanged(object sender, TextChangedEventArgs e) {
		if (suppressTextCallback) {
			return;
		}

		string latest = QueryTextBox.Text ?? string.Empty;
		QueryText = latest;
		UpdateVisualState();

		if (!IsRecursiveSearchMode) {
			LiveFilterTextChanged?.Invoke(latest);
		}
	}

	private void QueryTextBox_PreviewTextInputStart(object sender, TextCompositionEventArgs e) => isImeComposing = true;

	private void QueryTextBox_PreviewTextInputUpdate(object sender, TextCompositionEventArgs e) => isImeComposing = !string.IsNullOrEmpty(e.TextComposition?.CompositionText);

	private void QueryTextBox_PreviewTextInput(object sender, TextCompositionEventArgs e) => isImeComposing = false;

	private void QueryTextBox_PreviewKeyDown(object sender, KeyEventArgs e) {
		if (e.Key == Key.ImeProcessed || isImeComposing) {
			return;
		}

		Key actualKey = e.Key == Key.System ? e.SystemKey : e.Key;
		ModifierKeys mods = Keyboard.Modifiers;
		bool ctrl = (mods & ModifierKeys.Control) != 0;
		bool alt = (mods & ModifierKeys.Alt) != 0;

		if (actualKey == Key.Enter) {
			if (alt) {
				TrySubmitRecursiveSearchFromUi(closePopupIfOpen: true, openInNewTab: true);
			} else if (IsRecursiveSearchMode || ctrl) {
				TrySubmitRecursiveSearchFromUi(closePopupIfOpen: true, openInNewTab: false);
			} else {
				FocusResultsListRequested?.Invoke();
			}
			e.Handled = true;
			return;
		}

		if (actualKey == Key.Down && alt && IsRecursiveSearchMode) {
			if (!SearchOptionsPopup.IsOpen) {
				SyncPopupControlsFromProfile();
				SearchOptionsPopup.IsOpen = true;
			}
			e.Handled = true;
			return;
		}

		if (actualKey == Key.Down && mods == ModifierKeys.None) {
			FocusResultsListRequested?.Invoke();
			e.Handled = true;
			return;
		}

		if (actualKey == Key.Escape) {
			if (SearchOptionsPopup.IsOpen) {
				SearchOptionsPopup.IsOpen = false;
			} else if (IsSearchRunning) {
				StopSearchRequested?.Invoke();
			} else if ((QueryTextBox.Text?.Length ?? 0) > 0 || HasActiveFilterOrSearch) {
				ClearRequested?.Invoke();
				FocusResultsListRequested?.Invoke();
			} else {
				FocusResultsListRequested?.Invoke();
			}
			e.Handled = true;
		}
	}

	private void QueryTextBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => UpdateVisualState();

	private void QueryTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) {
		isImeComposing = false;
		UpdateVisualState();
	}
}
