using RW.Icons;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.Utilities;
using SimpleFileExplorer.Framework.ViewModels;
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
		get => GetProperty(() => SelectedHistoryPattern);
		set {
			if (SetProperty(() => SelectedHistoryPattern, value) && !isUpdatingHistorySelection && !string.IsNullOrWhiteSpace(value)) {
				PatternText = value;
			}
		}
	}

	public string PatternText {
		get => GetProperty(() => PatternText) ?? string.Empty;
		set {
			if (SetProperty(() => PatternText, value)) {
				RaisePropertyChanged(nameof(WatermarkVisibility));
				RefreshLivePreview();
			}
		}
	}

	public Visibility WatermarkVisibility => string.IsNullOrEmpty(PatternText) ? Visibility.Visible : Visibility.Collapsed;

	public string PatternWatermark => IsRegexMode
		? @"示例：^IMG_\d+\.(png|jpg)$"
		: "示例：*.png;*.jpg 或 *.log;!*debug*";

	public bool IsWildcardMode {
		get => !IsRegexMode;
		set {
			if (value && IsRegexMode) {
				IsRegexMode = false;
			}
		}
	}

	public bool IsRegexMode {
		get => GetProperty(() => IsRegexMode);
		set {
			if (SetProperty(() => IsRegexMode, value)) {
				RaisePropertyChanged(nameof(IsWildcardMode));
				RaisePropertyChanged(nameof(PatternWatermark));
				RefreshLivePreview();
			}
		}
	}

	public bool CaseSensitive {
		get => GetProperty(() => CaseSensitive);
		set {
			if (SetProperty(() => CaseSensitive, value)) {
				RefreshLivePreview();
			}
		}
	}

	public SelectionRuleScope Scope {
		get => GetProperty(() => Scope);
		set {
			if (SetProperty(() => Scope, value)) {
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
		get => GetProperty(() => ApplyMode);
		set {
			if (SetProperty(() => ApplyMode, value)) {
				RaisePropertyChanged(nameof(IsApplyReplace));
				RaisePropertyChanged(nameof(IsApplyAdd));
				RaisePropertyChanged(nameof(IsApplySubtract));
				ConfirmDialogCommand.Content = value switch {
					SelectionRuleApplyMode.Add => "追加选中",
					SelectionRuleApplyMode.Subtract => "取消匹配项",
					_ => "选中",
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

	public string PreviewStatusText {
		get => GetProperty(() => PreviewStatusText) ?? string.Empty;
		private set => SetProperty(() => PreviewStatusText, value);
	}

	public IconNameEnum PreviewStatusIcon {
		get => GetProperty(() => PreviewStatusIcon);
		private set => SetProperty(() => PreviewStatusIcon, value);
	}

	public Brush PreviewStatusBrush {
		get => GetProperty(() => PreviewStatusBrush) ?? Brushes.Gray;
		private set => SetProperty(() => PreviewStatusBrush, value);
	}

	public SelectByRuleDialogViewModel() {
		DialogTitle = "按规则选中";
		ConfirmDialogCommand.Content = "选中";
		CancelDialogCommand.Content = "取消";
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
			PreviewStatusText = $"当前列表共 {entries.Length:N0} 项，请输入匹配规则";
			return;
		}

		SelectionRuleOptions opts = BuildCurrentOptions();
		SelectionRuleMatchResult res = SelectionRuleMatcher.Evaluate(entries.AsSpan(), opts);
		if (!res.IsValid) {
			lastValidationError = res.ErrorMessage;
			PreviewStatusIcon = IconNameEnum.ErrorCircle_Regular;
			PreviewStatusBrush = ResolveBrush("Brush.Danger");
			PreviewStatusText = res.ErrorMessage ?? "规则无效";
			return;
		}

		lastValidationError = null;
		if (res.MatchedIndices.Count == 0) {
			PreviewStatusIcon = IconNameEnum.Info_Regular;
			PreviewStatusBrush = ResolveBrush("Brush.Text.Secondary");
			PreviewStatusText = "当前列表无匹配项目";
			return;
		}

		PreviewStatusIcon = IconNameEnum.CheckmarkCircle_Regular;
		PreviewStatusBrush = ResolveBrush("Brush.Accent.Text");
		if (res.MatchedFileCount > 0 && res.MatchedFolderCount > 0) {
			PreviewStatusText = $"匹配 {res.MatchedIndices.Count:N0} 项（文件 {res.MatchedFileCount:N0}，文件夹 {res.MatchedFolderCount:N0}）";
		} else if (res.MatchedFolderCount > 0) {
			PreviewStatusText = $"匹配 {res.MatchedFolderCount:N0} 个文件夹";
		} else {
			PreviewStatusText = $"匹配 {res.MatchedFileCount:N0} 个文件";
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
			message = "请输入匹配规则。";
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
