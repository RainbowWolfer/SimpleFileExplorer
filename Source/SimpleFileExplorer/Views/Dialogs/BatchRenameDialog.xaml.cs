using SimpleFileExplorer.Framework.Mvvm;
using RW.Icons;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SimpleFileExplorer.Views.Dialogs;

public partial class BatchRenameDialog : UserControl {
	public BatchRenameDialog() {
		InitializeComponent();
		DataContext = new BatchRenameDialogViewModel();
	}
}

internal sealed record BatchRenameDialogParameter(
	IReadOnlyList<FileEntry> SelectedEntries
) {
	public IReadOnlyList<(string SourcePath, string NewName)>? ResultOperations { get; set; }
}

internal sealed class BatchRenameRowItemViewModel : BindableBase {
	private readonly Action onInclusionToggled;

	public string FullPath { get; }

	public string ParentDirectory { get; }

	public string OriginalName { get; }

	public bool IsDirectory { get; }

	public DateTime ModifiedTime { get; }

	public IconNameEnum ItemIcon => IsDirectory ? IconNameEnum.Folder_Regular : IconNameEnum.Document_Regular;

	public SolidColorBrush ItemIconBrush => FileNameColorFilterService.Instance.GetFrozenBrush(
		IsDirectory
			? (ThemeManager.Instance.IsDark ? Color.FromRgb(245, 176, 65) : Color.FromRgb(217, 138, 0))
			: (ThemeManager.Instance.IsDark ? Color.FromRgb(156, 163, 175) : Color.FromRgb(71, 84, 103))
	);

	public bool IsIncluded {
		get => GetProperty(() => IsIncluded);
		set {
			if (SetProperty(() => IsIncluded, value)) {
				RaisePropertyChanged(nameof(RowOpacity));
				onInclusionToggled();
			}
		}
	}

	public double RowOpacity => IsIncluded ? 1.0 : 0.45;

	public string ProposedName { get => field ?? OriginalName; private set => SetProperty(ref field, value, nameof(ProposedName)); }

	public string ProposedDisplayText { get => field ?? OriginalName; private set => SetProperty(ref field, value, nameof(ProposedDisplayText)); }

	public string ProposedTooltip { get => field ?? OriginalName; private set => SetProperty(ref field, value, nameof(ProposedTooltip)); }

	public BatchRenameRowStatus Status { get; private set => SetProperty(ref field, value, nameof(Status)); }

	public FontWeight ProposedFontWeight { get; private set => SetProperty(ref field, value, nameof(ProposedFontWeight)); }

	public SolidColorBrush ProposedBrush { get; private set => SetProperty(ref field, value, nameof(ProposedBrush)); }

	public SolidColorBrush ArrowBrush { get; private set => SetProperty(ref field, value, nameof(ArrowBrush)); }

	public BatchRenameRowItemViewModel(FileEntry entry, Action onInclusionToggled) {
		this.onInclusionToggled = onInclusionToggled;
		FullPath = entry.FullPath;
		ParentDirectory = Path.GetDirectoryName(entry.FullPath) ?? string.Empty;
		OriginalName = entry.Name;
		IsDirectory = entry.IsDirectoryLike;
		ModifiedTime = entry.ModifiedTime;
		SetProperty(() => IsIncluded, true);
		ApplyComputedRow(new BatchRenamePreviewRow(
			Index: 0,
			Source: ToSourceItem(),
			ProposedName: entry.Name,
			Status: BatchRenameRowStatus.Unchanged,
			ErrorMessage: null,
			IsOverlongPath: false
		));
	}

	public BatchRenameSourceItem ToSourceItem() => new(
			FullPath: FullPath,
			ParentDirectory: ParentDirectory,
			OriginalName: OriginalName,
			IsDirectory: IsDirectory,
			ModifiedTime: ModifiedTime,
			IsIncluded: IsIncluded
		);

	public void ApplyComputedRow(BatchRenamePreviewRow row) {
		bool isDark = ThemeManager.Instance.IsDark;
		ProposedName = row.ProposedName;
		Status = row.Status;

		switch (row.Status) {
			case BatchRenameRowStatus.Ready:
				ProposedDisplayText = row.IsOverlongPath ? LocalizationManager.FormatText(AppStrings.BatchRename_PathTooLongFormat, row.ProposedName) : row.ProposedName;
				ProposedTooltip = row.ProposedName;
				ProposedFontWeight = FontWeights.SemiBold;
				ProposedBrush = FileNameColorFilterService.Instance.GetFrozenBrush(
					row.IsOverlongPath
						? (isDark ? Color.FromRgb(251, 191, 36) : Color.FromRgb(180, 83, 9))
						: (isDark ? Color.FromRgb(96, 165, 250) : Color.FromRgb(29, 78, 216))
				);
				ArrowBrush = ProposedBrush;
				break;

			case BatchRenameRowStatus.ConflictOrInvalid:
				ProposedDisplayText = string.IsNullOrEmpty(row.ProposedName)
					? LocalizationManager.FormatText(AppStrings.BatchRename_InvalidFormat, row.ErrorMessage)
					: $"{row.ProposedName}  [{row.ErrorMessage}]";
				ProposedTooltip = row.ErrorMessage ?? row.ProposedName;
				ProposedFontWeight = FontWeights.SemiBold;
				ProposedBrush = FileNameColorFilterService.Instance.GetFrozenBrush(
					isDark ? Color.FromRgb(248, 113, 113) : Color.FromRgb(220, 38, 38)
				);
				ArrowBrush = ProposedBrush;
				break;

			default:
				ProposedDisplayText = row.ProposedName;
				ProposedTooltip = row.ProposedName;
				ProposedFontWeight = FontWeights.Normal;
				ProposedBrush = FileNameColorFilterService.Instance.GetFrozenBrush(
					isDark ? Color.FromRgb(110, 118, 129) : Color.FromRgb(152, 162, 179)
				);
				ArrowBrush = ProposedBrush;
				break;
		}
	}
}

internal sealed class BatchRenameDialogViewModel : DialogViewModelOkCancel<BatchRenameDialogParameter> {
	private static IReadOnlyList<SettingChoiceItem<BatchRenameScope>> BuiltInScopes => [
		new SettingChoiceItem<BatchRenameScope>(BatchRenameScope.StemOnly, AppStrings.BatchRename_ScopeStemOnly),
		new SettingChoiceItem<BatchRenameScope>(BatchRenameScope.FullName, AppStrings.BatchRename_ScopeFullName),
		new SettingChoiceItem<BatchRenameScope>(BatchRenameScope.ExtensionOnly, AppStrings.BatchRename_ScopeExtOnly),
	];

	private static IReadOnlyList<SettingChoiceItem<BatchRenameNumberingMode>> BuiltInNumberingModes => [
		new SettingChoiceItem<BatchRenameNumberingMode>(BatchRenameNumberingMode.None, AppStrings.BatchRename_NumNone),
		new SettingChoiceItem<BatchRenameNumberingMode>(BatchRenameNumberingMode.SuffixIndex, AppStrings.BatchRename_NumSuffix),
		new SettingChoiceItem<BatchRenameNumberingMode>(BatchRenameNumberingMode.PrefixIndex, AppStrings.BatchRename_NumPrefix),
		new SettingChoiceItem<BatchRenameNumberingMode>(BatchRenameNumberingMode.ReplaceWithBaseAndIndex, AppStrings.BatchRename_NumReplaceBase),
		new SettingChoiceItem<BatchRenameNumberingMode>(BatchRenameNumberingMode.CustomTemplate, AppStrings.BatchRename_NumCustomTemplate),
	];

	private static IReadOnlyList<SettingChoiceItem<int>> BuiltInPaddingDigits => [
		new SettingChoiceItem<int>(1, LocalizationManager.FormatText(AppStrings.BatchRename_DigitsFormat, 1)),
		new SettingChoiceItem<int>(2, LocalizationManager.FormatText(AppStrings.BatchRename_DigitsFormat, 2)),
		new SettingChoiceItem<int>(3, LocalizationManager.FormatText(AppStrings.BatchRename_DigitsFormat, 3)),
		new SettingChoiceItem<int>(4, LocalizationManager.FormatText(AppStrings.BatchRename_DigitsFormat, 4)),
	];

	private static IReadOnlyList<SettingChoiceItem<BatchRenameDateMode>> BuiltInDateModes => [
		new SettingChoiceItem<BatchRenameDateMode>(BatchRenameDateMode.None, AppStrings.BatchRename_DateNone),
		new SettingChoiceItem<BatchRenameDateMode>(BatchRenameDateMode.PrefixIsoDate, AppStrings.BatchRename_DatePrefixIso),
		new SettingChoiceItem<BatchRenameDateMode>(BatchRenameDateMode.SuffixIsoDate, AppStrings.BatchRename_DateSuffixIso),
		new SettingChoiceItem<BatchRenameDateMode>(BatchRenameDateMode.PrefixCompactDate, AppStrings.BatchRename_DatePrefixCompact),
	];

	private static IReadOnlyList<SettingChoiceItem<BatchRenameCaseMode>> BuiltInCaseModes => [
		new SettingChoiceItem<BatchRenameCaseMode>(BatchRenameCaseMode.None, AppStrings.BatchRename_CaseNone),
		new SettingChoiceItem<BatchRenameCaseMode>(BatchRenameCaseMode.Lowercase, AppStrings.BatchRename_CaseLower),
		new SettingChoiceItem<BatchRenameCaseMode>(BatchRenameCaseMode.Uppercase, AppStrings.BatchRename_CaseUpper),
		new SettingChoiceItem<BatchRenameCaseMode>(BatchRenameCaseMode.LowercaseExtensionOnly, AppStrings.BatchRename_CaseLowerExt),
		new SettingChoiceItem<BatchRenameCaseMode>(BatchRenameCaseMode.TitleCase, AppStrings.BatchRename_CaseTitle),
	];

	private bool suppressRecompute;
	private bool suppressAllToggle;
	private BatchRenamePlanResult? latestPlan;

	public override DialogWindowParameter DialogWindowParameter { get; } = new(
		WindowStartupLocation: WindowStartupLocation.CenterOwner,
		ResizeMode: ResizeMode.CanResize,
		SizeToContent: SizeToContent.Manual
	);

	public IReadOnlyList<SettingChoiceItem<BatchRenameScope>> ScopeOptions => BuiltInScopes;
	public IReadOnlyList<SettingChoiceItem<BatchRenameNumberingMode>> NumberingModeOptions => BuiltInNumberingModes;
	public IReadOnlyList<SettingChoiceItem<int>> PaddingDigitsOptions => BuiltInPaddingDigits;
	public IReadOnlyList<SettingChoiceItem<BatchRenameDateMode>> DateModeOptions => BuiltInDateModes;
	public IReadOnlyList<SettingChoiceItem<BatchRenameCaseMode>> CaseModeOptions => BuiltInCaseModes;

	public ObservableCollection<BatchRenameRowItemViewModel> PreviewRows { get; } = [];

	// ==================== 规则参数绑定 ====================

	public BatchRenameScope SelectedScope {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SelectedScope))) {
				RecomputePlan();
			}
		}
	}

	public string FindText {
		get;
		set {
			if (SetProperty(ref field, value, nameof(FindText))) {
				RecomputePlan();
			}
		}
	} = string.Empty;

	public string ReplaceText {
		get;
		set {
			if (SetProperty(ref field, value, nameof(ReplaceText))) {
				RecomputePlan();
			}
		}
	} = string.Empty;

	public bool UseRegex {
		get;
		set {
			if (SetProperty(ref field, value, nameof(UseRegex))) {
				RecomputePlan();
			}
		}
	}

	public bool MatchCase {
		get;
		set {
			if (SetProperty(ref field, value, nameof(MatchCase))) {
				RecomputePlan();
			}
		}
	}

	public BatchRenameNumberingMode SelectedNumberingMode {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SelectedNumberingMode))) {
				if (!suppressRecompute) {
					if (value == BatchRenameNumberingMode.ReplaceWithBaseAndIndex
						&& (string.IsNullOrWhiteSpace(CustomBaseOrTemplate) || CustomBaseOrTemplate.Contains('{'))) {
						SetProperty(() => CustomBaseOrTemplate, "Item");
						RaisePropertyChanged(nameof(CustomBaseOrTemplate));
					} else if (value == BatchRenameNumberingMode.CustomTemplate
						&& !CustomBaseOrTemplate.Contains('{')) {
						SetProperty(() => CustomBaseOrTemplate, "{name}_{n}");
						RaisePropertyChanged(nameof(CustomBaseOrTemplate));
					}
				}
				RaiseNumberingVisibilityProperties();
				RecomputePlan();
			}
		}
	}

	public Visibility NumberingParamsVisibility =>
		SelectedNumberingMode == BatchRenameNumberingMode.None ? Visibility.Collapsed : Visibility.Visible;

	public Visibility CustomBaseOrTemplateVisibility =>
		SelectedNumberingMode is BatchRenameNumberingMode.ReplaceWithBaseAndIndex or BatchRenameNumberingMode.CustomTemplate
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility TemplateTokensHintVisibility =>
		SelectedNumberingMode == BatchRenameNumberingMode.CustomTemplate ? Visibility.Visible : Visibility.Collapsed;

	public string CustomBaseOrTemplateLabel =>
		SelectedNumberingMode == BatchRenameNumberingMode.CustomTemplate ? AppStrings.BatchRename_LabelTemplate : AppStrings.BatchRename_LabelNewBase;

	public string CustomBaseOrTemplate {
		get => GetProperty(() => CustomBaseOrTemplate) ?? string.Empty;
		set {
			if (SetProperty(() => CustomBaseOrTemplate, value)) {
				RecomputePlan();
			}
		}
	}

	public string StartNumberText {
		get;
		set {
			if (SetProperty(ref field, value, nameof(StartNumberText))) {
				RecomputePlan();
			}
		}
	} = "1";

	public int SelectedPaddingDigits {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SelectedPaddingDigits))) {
				RecomputePlan();
			}
		}
	}

	public BatchRenameDateMode SelectedDateMode {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SelectedDateMode))) {
				RecomputePlan();
			}
		}
	}

	public BatchRenameCaseMode SelectedCaseMode {
		get;
		set {
			if (SetProperty(ref field, value, nameof(SelectedCaseMode))) {
				RecomputePlan();
			}
		}
	}

	public bool? AllItemsIncluded {
		get {
			if (PreviewRows.Count == 0) {
				return false;
			}
			int inc = 0;
			foreach (BatchRenameRowItemViewModel row in PreviewRows) {
				if (row.IsIncluded) {
					inc++;
				}
			}
			if (inc == 0) {
				return false;
			}
			return inc == PreviewRows.Count ? true : null;
		}
		set {
			if (suppressAllToggle) {
				return;
			}
			bool target = value == true;
			suppressAllToggle = true;
			suppressRecompute = true;
			foreach (BatchRenameRowItemViewModel row in PreviewRows) {
				row.IsIncluded = target;
			}
			suppressRecompute = false;
			suppressAllToggle = false;
			RaisePropertyChanged(nameof(AllItemsIncluded));
			RecomputePlan();
		}
	}

	public string PlanSummaryText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(PlanSummaryText)); } = string.Empty;

	public SolidColorBrush SummaryBadgeBrush { get; private set => SetProperty(ref field, value, nameof(SummaryBadgeBrush)); }

	public IDelegateCommand ResetOptionsCommand => field ??= new DelegateCommand(ResetRuleFieldsToDefault);

	public BatchRenameDialogViewModel() {
		DialogTitle = AppStrings.BatchRename_DialogTitle;
		ConfirmDialogCommand.Content = AppStrings.BatchRename_StartButton;
		ConfirmDialogCommand.IsEnabled = false;
		CancelDialogCommand.Content = AppStrings.Common_Cancel;

		ResetRuleFieldsToDefault();
	}

	public override void OnWindowInitialized(Window window) {
		base.OnWindowInitialized(window);
		window.MinWidth = 720.0;
		window.MinHeight = 460.0;
		window.Width = 840.0;
		window.Height = 540.0;
	}

	protected override void OnInitialized() {
		PreviewRows.Clear();
		if (Parameter?.SelectedEntries is IReadOnlyList<FileEntry> entries) {
			DialogTitle = LocalizationManager.FormatText(AppStrings.BatchRename_DialogTitleCountFormat, entries.Count);
			foreach (FileEntry entry in entries) {
				if (entry.Kind != FileEntryKind.Drive && !string.IsNullOrWhiteSpace(entry.FullPath)) {
					PreviewRows.Add(new BatchRenameRowItemViewModel(entry, OnRowInclusionToggled));
				}
			}
		}

		RaisePropertyChanged(nameof(AllItemsIncluded));
		RecomputePlan();
	}

	private void OnRowInclusionToggled() {
		if (suppressRecompute) {
			return;
		}
		RaisePropertyChanged(nameof(AllItemsIncluded));
		RecomputePlan();
	}

	public void ResetRuleFieldsToDefault() {
		suppressRecompute = true;
		SelectedScope = BatchRenameScope.StemOnly;
		FindText = string.Empty;
		ReplaceText = string.Empty;
		UseRegex = false;
		MatchCase = false;
		SelectedNumberingMode = BatchRenameNumberingMode.None;
		CustomBaseOrTemplate = "{name}_{n}";
		StartNumberText = "1";
		SelectedPaddingDigits = 3;
		SelectedDateMode = BatchRenameDateMode.None;
		SelectedCaseMode = BatchRenameCaseMode.None;
		suppressRecompute = false;

		RaiseNumberingVisibilityProperties();
		RecomputePlan();
	}

	private void RaiseNumberingVisibilityProperties() {
		RaisePropertyChanged(nameof(NumberingParamsVisibility));
		RaisePropertyChanged(nameof(CustomBaseOrTemplateVisibility));
		RaisePropertyChanged(nameof(TemplateTokensHintVisibility));
		RaisePropertyChanged(nameof(CustomBaseOrTemplateLabel));
	}

	public BatchRenameOptions BuildCurrentOptions() {
		int startNum = int.TryParse(StartNumberText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedStart)
			? Math.Max(0, parsedStart)
			: 1;

		return new BatchRenameOptions(
			Scope: SelectedScope,
			FindText: FindText,
			ReplaceText: ReplaceText,
			UseRegex: UseRegex,
			MatchCase: MatchCase,
			NumberingMode: SelectedNumberingMode,
			CustomBaseOrTemplate: CustomBaseOrTemplate,
			StartNumber: startNum,
			StepNumber: 1,
			PaddingDigits: SelectedPaddingDigits,
			DateMode: SelectedDateMode,
			CaseMode: SelectedCaseMode
		);
	}

	public void RecomputePlan() {
		if (suppressRecompute) {
			return;
		}

		bool isDark = ThemeManager.Instance.IsDark;
		List<BatchRenameSourceItem> sources = new(PreviewRows.Count);
		for (int i = 0; i < PreviewRows.Count; i++) {
			sources.Add(PreviewRows[i].ToSourceItem());
		}

		BatchRenamePlanResult plan = BatchRenameEngine.ComputePlan(sources, BuildCurrentOptions());
		latestPlan = plan;

		for (int i = 0; i < plan.Rows.Count && i < PreviewRows.Count; i++) {
			PreviewRows[i].ApplyComputedRow(plan.Rows[i]);
		}

		if (plan.GlobalRegexError is not null) {
			PlanSummaryText = plan.GlobalRegexError;
			SummaryBadgeBrush = FileNameColorFilterService.Instance.GetFrozenBrush(
				isDark ? Color.FromRgb(248, 113, 113) : Color.FromRgb(220, 38, 38)
			);
		} else if (plan.ErrorCount > 0) {
			PlanSummaryText = LocalizationManager.FormatText(AppStrings.BatchRename_SummaryErrorsFormat, plan.ErrorCount);
			SummaryBadgeBrush = FileNameColorFilterService.Instance.GetFrozenBrush(
				isDark ? Color.FromRgb(248, 113, 113) : Color.FromRgb(220, 38, 38)
			);
		} else if (plan.ChangedReadyCount == 0) {
			PlanSummaryText = LocalizationManager.FormatText(AppStrings.BatchRename_SummaryIdleFormat, PreviewRows.Count);
			SummaryBadgeBrush = FileNameColorFilterService.Instance.GetFrozenBrush(
				isDark ? Color.FromRgb(156, 163, 175) : Color.FromRgb(102, 112, 133)
			);
		} else {
			PlanSummaryText = LocalizationManager.FormatText(AppStrings.BatchRename_SummaryReadyFormat, plan.ChangedReadyCount, PreviewRows.Count);
			SummaryBadgeBrush = FileNameColorFilterService.Instance.GetFrozenBrush(
				isDark ? Color.FromRgb(52, 211, 153) : Color.FromRgb(21, 128, 61)
			);
		}

		ConfirmDialogCommand.IsEnabled = plan.CanExecute;
	}

	protected override bool Validate(out string message) {
		RecomputePlan();
		if (latestPlan is null) {
			message = AppStrings.BatchRename_ErrorNoItems;
			return false;
		}
		if (latestPlan.GlobalRegexError is not null) {
			message = latestPlan.GlobalRegexError;
			return false;
		}
		if (latestPlan.ErrorCount > 0) {
			message = LocalizationManager.FormatText(AppStrings.BatchRename_ErrorUnresolvedFormat, latestPlan.ErrorCount);
			return false;
		}
		if (latestPlan.ChangedReadyCount == 0) {
			message = AppStrings.BatchRename_ErrorNoChanges;
			return false;
		}

		message = string.Empty;
		return true;
	}

	protected override bool OnConfirmed() {
		if (Parameter is null || latestPlan is null) {
			return false;
		}

		List<(string SourcePath, string NewName)> ops = new(latestPlan.ChangedReadyCount);
		foreach (BatchRenamePreviewRow row in latestPlan.Rows) {
			if (row.WillRename) {
				ops.Add((row.Source.FullPath, row.ProposedName));
			}
		}

		Parameter.ResultOperations = ops;
		return ops.Count > 0;
	}
}
