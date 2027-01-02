using RW.Icons;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.Utilities;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SimpleFileExplorer.Views.Dialogs;

public partial class SelectByRuleDialog : UserControl {
	public SelectByRuleDialog() {
		InitializeComponent();
		DataContext = new SelectByRuleDialogViewModel();
		Loaded += (_, _) => {
			_ = PatternTextBox.Focus();
			PatternTextBox.SelectAll();
		};
	}
}

internal sealed record SelectByRuleDialogParameter(
	FileEntry[] Entries,
	string InitialPattern,
	IReadOnlyList<string> RecentPatterns
) {
	public SelectionRuleOptions? ResultOptions { get; set; }
}

internal sealed class SelectByRuleDialogViewModel : DialogViewModelOkCancel<SelectByRuleDialogParameter> {
	private FileEntry[] entries = [];
	private bool isUpdatingHistorySelection;
	private string? lastValidationError;

	public ObservableCollection<string> RecentPatterns { get; } = [];

	public Visibility HasRecentPatternsVisibility => RecentPatterns.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

	public string? SelectedHistoryPattern {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SelectedHistoryPattern)) && !isUpdatingHistorySelection && !string.IsNullOrWhiteSpace(value)) {
				PatternText = value;
			}
		}
	}

	public string PatternText {
		get;
		set {
			if (SetProperty(ref field, value, nameof(PatternText))) {
				RaisePropertyChanged(nameof(WatermarkVisibility));
				RefreshLivePreview();
			}
		}
	} = string.Empty;

	public Visibility WatermarkVisibility => string.IsNullOrEmpty(PatternText) ? Visibility.Visible : Visibility.Collapsed;

	public string PatternWatermark => IsRegexMode
		? AppStrings.SelectRule_RegexExample
		: AppStrings.SelectRule_WildcardExample;

	public bool IsWildcardMode {
		get => !IsRegexMode;
		set {
			if (value && IsRegexMode) {
				IsRegexMode = false;
			}
		}
	}

	public bool IsRegexMode {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsRegexMode))) {
				RaisePropertyChanged(nameof(IsWildcardMode));
				RaisePropertyChanged(nameof(PatternWatermark));
				RefreshLivePreview();
			}
		}
	}

	public bool CaseSensitive {
		get;
		set {
			if (SetProperty(ref field, value, nameof(CaseSensitive))) {
				RefreshLivePreview();
			}
		}
	}

	public SelectionRuleScope Scope {
		get;
		set {
			if (SetProperty(ref field, value, nameof(Scope))) {
				RaisePropertyChanged(nameof(IsScopeAll));
				RaisePropertyChanged(nameof(IsScopeFilesOnly));
				RaisePropertyChanged(nameof(IsScopeFoldersOnly));
				RefreshLivePreview();
			}
		}
	}

	public bool IsScopeAll {
		get => Scope == SelectionRuleScope.All;
		set {
			if (value) {
				Scope = SelectionRuleScope.All;
			}
		}
	}

	public bool IsScopeFilesOnly {
		get => Scope == SelectionRuleScope.FilesOnly;
		set {
			if (value) {
				Scope = SelectionRuleScope.FilesOnly;
			}
		}
	}

	public bool IsScopeFoldersOnly {
		get => Scope == SelectionRuleScope.FoldersOnly;
		set {
			if (value) {
				Scope = SelectionRuleScope.FoldersOnly;
			}
		}
	}

	public SelectionRuleApplyMode ApplyMode {
		get;
		set {
			if (SetProperty(ref field, value, nameof(ApplyMode))) {
				RaisePropertyChanged(nameof(IsApplyReplace));
				RaisePropertyChanged(nameof(IsApplyAdd));
				RaisePropertyChanged(nameof(IsApplySubtract));
				ConfirmDialogCommand.Content = value switch {
					SelectionRuleApplyMode.Add => AppStrings.SelectRule_Add,
					SelectionRuleApplyMode.Subtract => AppStrings.SelectRule_Subtract,
					_ => AppStrings.SelectRule_SelectVerb,
				};
			}
		}
	}

	public bool IsApplyReplace {
		get => ApplyMode == SelectionRuleApplyMode.Replace;
		set {
			if (value) {
				ApplyMode = SelectionRuleApplyMode.Replace;
			}
		}
	}

	public bool IsApplyAdd {
		get => ApplyMode == SelectionRuleApplyMode.Add;
		set {
			if (value) {
				ApplyMode = SelectionRuleApplyMode.Add;
			}
		}
	}

	public bool IsApplySubtract {
		get => ApplyMode == SelectionRuleApplyMode.Subtract;
		set {
			if (value) {
				ApplyMode = SelectionRuleApplyMode.Subtract;
			}
		}
	}

	public string PreviewStatusText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(PreviewStatusText)); } = string.Empty;

	public IconNameEnum PreviewStatusIcon { get; private set => SetProperty(ref field, value, nameof(PreviewStatusIcon)); }

	public Brush PreviewStatusBrush { get; private set => SetProperty(ref field, value, nameof(PreviewStatusBrush)); } = Brushes.Gray;

	public SelectByRuleDialogViewModel() {
		DialogTitle = AppStrings.SelectRule_DialogTitle;
		ConfirmDialogCommand.Content = AppStrings.SelectRule_SelectVerb;
		CancelDialogCommand.Content = AppStrings.Common_Cancel;
		PreviewStatusIcon = IconNameEnum.Filter_Regular;
	}

	protected override void OnInitialized() {
		if (Parameter is null) {
			return;
		}

		entries = Parameter.Entries ?? [];
		RecentPatterns.Clear();
		if (Parameter.RecentPatterns is not null) {
			foreach (string item in Parameter.RecentPatterns) {
				if (!string.IsNullOrWhiteSpace(item)) {
					RecentPatterns.Add(item);
				}
			}
		}
		RaisePropertyChanged(nameof(HasRecentPatternsVisibility));

		isUpdatingHistorySelection = true;
		SelectedHistoryPattern = null;
		isUpdatingHistorySelection = false;

		PatternText = Parameter.InitialPattern ?? string.Empty;
		RefreshLivePreview();
	}

	private void RefreshLivePreview() {
		string trimmed = PatternText.Trim();
		if (trimmed.Length == 0) {
			lastValidationError = null;
			PreviewStatusIcon = IconNameEnum.Filter_Regular;
			PreviewStatusBrush = ResolveBrush("Brush.Text.Secondary");
			PreviewStatusText = LocalizationManager.FormatText(AppStrings.SelectRule_IdlePromptFormat, entries.Length.ToString("N0"));
			return;
		}

		SelectionRuleOptions opts = BuildCurrentOptions();
		SelectionRuleMatchResult res = SelectionRuleMatcher.Evaluate(entries.AsSpan(), opts);
		if (!res.IsValid) {
			lastValidationError = res.ErrorMessage;
			PreviewStatusIcon = IconNameEnum.ErrorCircle_Regular;
			PreviewStatusBrush = ResolveBrush("Brush.Danger");
			PreviewStatusText = res.ErrorMessage ?? AppStrings.SelectRule_InvalidRule;
			return;
		}

		lastValidationError = null;
		if (res.MatchedIndices.Count == 0) {
			PreviewStatusIcon = IconNameEnum.Info_Regular;
			PreviewStatusBrush = ResolveBrush("Brush.Text.Secondary");
			PreviewStatusText = AppStrings.SelectRule_NoMatches;
			return;
		}

		PreviewStatusIcon = IconNameEnum.CheckmarkCircle_Regular;
		PreviewStatusBrush = ResolveBrush("Brush.Accent.Text");
		if (res.MatchedFileCount > 0 && res.MatchedFolderCount > 0) {
			PreviewStatusText = LocalizationManager.FormatText(AppStrings.SelectRule_MatchedMixedFormat, res.MatchedIndices.Count.ToString("N0"), res.MatchedFileCount.ToString("N0"), res.MatchedFolderCount.ToString("N0"));
		} else if (res.MatchedFolderCount > 0) {
			PreviewStatusText = LocalizationManager.FormatText(AppStrings.SelectRule_MatchedFoldersFormat, res.MatchedFolderCount.ToString("N0"));
		} else {
			PreviewStatusText = LocalizationManager.FormatText(AppStrings.SelectRule_MatchedFilesFormat, res.MatchedFileCount.ToString("N0"));
		}
	}

	private SelectionRuleOptions BuildCurrentOptions() => new(
		Pattern: PatternText.Trim(),
		UseRegex: IsRegexMode,
		CaseSensitive: CaseSensitive,
		Scope: Scope,
		ApplyMode: ApplyMode
	);

	private static Brush ResolveBrush(string resourceKey) {
		if (Application.Current?.TryFindResource(resourceKey) is Brush b) {
			return b;
		}
		return ThemeManager.Instance.IsDark ? Brushes.LightGray : Brushes.DimGray;
	}

	protected override bool Validate(out string message) {
		if (string.IsNullOrWhiteSpace(PatternText)) {
			message = AppStrings.SelectRule_ErrEmpty;
			return false;
		}
		if (!string.IsNullOrEmpty(lastValidationError)) {
			message = lastValidationError;
			return false;
		}
		message = string.Empty;
		return true;
	}

	protected override bool OnConfirmed() {
		if (Parameter is not null) {
			Parameter.ResultOptions = BuildCurrentOptions();
		}
		return true;
	}
}
