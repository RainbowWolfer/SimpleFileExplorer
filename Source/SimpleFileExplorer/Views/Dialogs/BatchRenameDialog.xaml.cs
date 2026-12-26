using DevExpress.Mvvm;
using RW.Icons;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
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

	public string ProposedName {
		get => GetProperty(() => ProposedName) ?? OriginalName;
		private set => SetProperty(() => ProposedName, value);
	}

	public string ProposedDisplayText {
		get => GetProperty(() => ProposedDisplayText) ?? OriginalName;
		private set => SetProperty(() => ProposedDisplayText, value);
	}

	public string ProposedTooltip {
		get => GetProperty(() => ProposedTooltip) ?? OriginalName;
		private set => SetProperty(() => ProposedTooltip, value);
	}

	public BatchRenameRowStatus Status {
		get => GetProperty(() => Status);
		private set => SetProperty(() => Status, value);
	}

	public FontWeight ProposedFontWeight {
		get => GetProperty(() => ProposedFontWeight);
		private set => SetProperty(() => ProposedFontWeight, value);
	}

	public SolidColorBrush ProposedBrush {
		get => GetProperty(() => ProposedBrush);
		private set => SetProperty(() => ProposedBrush, value);
	}

	public SolidColorBrush ArrowBrush {
		get => GetProperty(() => ArrowBrush);
		private set => SetProperty(() => ArrowBrush, value);
	}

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

	public BatchRenameSourceItem ToSourceItem() {
		return new BatchRenameSourceItem(
			FullPath: FullPath,
			ParentDirectory: ParentDirectory,
			OriginalName: OriginalName,
			IsDirectory: IsDirectory,
			ModifiedTime: ModifiedTime,
			IsIncluded: IsIncluded
		);
	}

	public void ApplyComputedRow(BatchRenamePreviewRow row) {
		bool isDark = ThemeManager.Instance.IsDark;
		ProposedName = row.ProposedName;
		Status = row.Status;

		switch (row.Status) {
			case BatchRenameRowStatus.Ready:
				ProposedDisplayText = row.IsOverlongPath ? $"{row.ProposedName} [路径>=260]" : row.ProposedName;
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
					? $"[无效: {row.ErrorMessage}]"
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
	private static readonly IReadOnlyList<SettingChoiceItem<BatchRenameScope>> BuiltInScopes = [
		new SettingChoiceItem<BatchRenameScope>(BatchRenameScope.StemOnly, "仅主文件名（保留扩展名）"),
		new SettingChoiceItem<BatchRenameScope>(BatchRenameScope.FullName, "完整名称（含扩展名）"),
		new SettingChoiceItem<BatchRenameScope>(BatchRenameScope.ExtensionOnly, "仅扩展名"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<BatchRenameNumberingMode>> BuiltInNumberingModes = [
		new SettingChoiceItem<BatchRenameNumberingMode>(BatchRenameNumberingMode.None, "不添加序号"),
		new SettingChoiceItem<BatchRenameNumberingMode>(BatchRenameNumberingMode.SuffixIndex, "末尾追加序号 (名称_001)"),
		new SettingChoiceItem<BatchRenameNumberingMode>(BatchRenameNumberingMode.PrefixIndex, "开头添加序号 (001_名称)"),
		new SettingChoiceItem<BatchRenameNumberingMode>(BatchRenameNumberingMode.ReplaceWithBaseAndIndex, "全新基名 + 序号 (基名_001)"),
		new SettingChoiceItem<BatchRenameNumberingMode>(BatchRenameNumberingMode.CustomTemplate, "自定义模板 ({name}_{n})"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<int>> BuiltInPaddingDigits = [
		new SettingChoiceItem<int>(1, "1 位 (1)"),
		new SettingChoiceItem<int>(2, "2 位 (01)"),
		new SettingChoiceItem<int>(3, "3 位 (001)"),
		new SettingChoiceItem<int>(4, "4 位 (0001)"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<BatchRenameDateMode>> BuiltInDateModes = [
		new SettingChoiceItem<BatchRenameDateMode>(BatchRenameDateMode.None, "不添加修改日期"),
		new SettingChoiceItem<BatchRenameDateMode>(BatchRenameDateMode.PrefixIsoDate, "前缀 yyyy-MM-dd_"),
		new SettingChoiceItem<BatchRenameDateMode>(BatchRenameDateMode.SuffixIsoDate, "后缀 _yyyy-MM-dd"),
		new SettingChoiceItem<BatchRenameDateMode>(BatchRenameDateMode.PrefixCompactDate, "前缀 yyyyMMdd_"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<BatchRenameCaseMode>> BuiltInCaseModes = [
		new SettingChoiceItem<BatchRenameCaseMode>(BatchRenameCaseMode.None, "保持大小写不变"),
		new SettingChoiceItem<BatchRenameCaseMode>(BatchRenameCaseMode.Lowercase, "全部小写 (lowercase)"),
		new SettingChoiceItem<BatchRenameCaseMode>(BatchRenameCaseMode.Uppercase, "全部大写 (UPPERCASE)"),
		new SettingChoiceItem<BatchRenameCaseMode>(BatchRenameCaseMode.LowercaseExtensionOnly, "仅扩展名小写 (.jpg)"),
		new SettingChoiceItem<BatchRenameCaseMode>(BatchRenameCaseMode.TitleCase, "单词首字母大写 (Title)"),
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
		get => GetProperty(() => SelectedScope);
		set {
			if (SetProperty(() => SelectedScope, value)) {
				RecomputePlan();
			}
		}
	}

	public string FindText {
		get => GetProperty(() => FindText) ?? string.Empty;
		set {
			if (SetProperty(() => FindText, value)) {
				RecomputePlan();
			}
		}
	}

	public string ReplaceText {
		get => GetProperty(() => ReplaceText) ?? string.Empty;
		set {
			if (SetProperty(() => ReplaceText, value)) {
				RecomputePlan();
			}
		}
	}

	public bool UseRegex {
		get => GetProperty(() => UseRegex);
		set {
			if (SetProperty(() => UseRegex, value)) {
				RecomputePlan();
			}
		}
	}

	public bool MatchCase {
		get => GetProperty(() => MatchCase);
		set {
			if (SetProperty(() => MatchCase, value)) {
				RecomputePlan();
			}
		}
	}

	public BatchRenameNumberingMode SelectedNumberingMode {
		get => GetProperty(() => SelectedNumberingMode);
		set {
			if (SetProperty(() => SelectedNumberingMode, value)) {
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
		SelectedNumberingMode == BatchRenameNumberingMode.CustomTemplate ? "模板" : "新基名";

	public string CustomBaseOrTemplate {
		get => GetProperty(() => CustomBaseOrTemplate) ?? string.Empty;
		set {
			if (SetProperty(() => CustomBaseOrTemplate, value)) {
				RecomputePlan();
			}
		}
	}

	public string StartNumberText {
		get => GetProperty(() => StartNumberText) ?? "1";
		set {
			if (SetProperty(() => StartNumberText, value)) {
				RecomputePlan();
			}
		}
	}

	public int SelectedPaddingDigits {
		get => GetProperty(() => SelectedPaddingDigits);
		set {
			if (SetProperty(() => SelectedPaddingDigits, value)) {
				RecomputePlan();
			}
		}
	}

	public BatchRenameDateMode SelectedDateMode {
		get => GetProperty(() => SelectedDateMode);
		set {
			if (SetProperty(() => SelectedDateMode, value)) {
				RecomputePlan();
			}
		}
	}

	public BatchRenameCaseMode SelectedCaseMode {
		get => GetProperty(() => SelectedCaseMode);
		set {
			if (SetProperty(() => SelectedCaseMode, value)) {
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

	public string PlanSummaryText {
		get => GetProperty(() => PlanSummaryText) ?? string.Empty;
		private set => SetProperty(() => PlanSummaryText, value);
	}

	public SolidColorBrush SummaryBadgeBrush {
		get => GetProperty(() => SummaryBadgeBrush);
		private set => SetProperty(() => SummaryBadgeBrush, value);
	}

	public IDelegateCommand ResetOptionsCommand => field ??= new DelegateCommand(ResetRuleFieldsToDefault);

	public BatchRenameDialogViewModel() {
		DialogTitle = "批量重命名";
		ConfirmDialogCommand.Content = "开始重命名";
		ConfirmDialogCommand.IsEnabled = false;
		CancelDialogCommand.Content = "取消";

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
			DialogTitle = $"批量重命名（共 {entries.Count} 个项目）";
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
			PlanSummaryText = $"检测到 {plan.ErrorCount} 项名称冲突或非法字符，请调整规则后再执行";
			SummaryBadgeBrush = FileNameColorFilterService.Instance.GetFrozenBrush(
				isDark ? Color.FromRgb(248, 113, 113) : Color.FromRgb(220, 38, 38)
			);
		} else if (plan.ChangedReadyCount == 0) {
			PlanSummaryText = $"在左侧设置重命名规则以预览变更（共 {PreviewRows.Count} 项）";
			SummaryBadgeBrush = FileNameColorFilterService.Instance.GetFrozenBrush(
				isDark ? Color.FromRgb(156, 163, 175) : Color.FromRgb(102, 112, 133)
			);
		} else {
			PlanSummaryText = $"准备就绪：将重命名 {plan.ChangedReadyCount} / {PreviewRows.Count} 个项目（支持 Ctrl+Z 整批撤销）";
			SummaryBadgeBrush = FileNameColorFilterService.Instance.GetFrozenBrush(
				isDark ? Color.FromRgb(52, 211, 153) : Color.FromRgb(21, 128, 61)
			);
		}

		ConfirmDialogCommand.IsEnabled = plan.CanExecute;
	}

	protected override bool Validate(out string message) {
		RecomputePlan();
		if (latestPlan is null) {
			message = "没有可重命名的项目";
			return false;
		}
		if (latestPlan.GlobalRegexError is not null) {
			message = latestPlan.GlobalRegexError;
			return false;
		}
		if (latestPlan.ErrorCount > 0) {
			message = $"仍有 {latestPlan.ErrorCount} 个项目存在重名冲突或非法字符。";
			return false;
		}
		if (latestPlan.ChangedReadyCount == 0) {
			message = "没有任何项目名称发生变化。";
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
