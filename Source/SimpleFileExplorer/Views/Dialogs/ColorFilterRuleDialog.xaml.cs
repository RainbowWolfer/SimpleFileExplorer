using DevExpress.Mvvm;
using RW.Icons;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Framework.ViewModelServices;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SimpleFileExplorer.Views.Dialogs;

public partial class ColorFilterRuleDialog : UserControl {
	public ColorFilterRuleDialog() {
		InitializeComponent();
		DataContext = new ColorFilterRuleDialogViewModel();
	}
}

internal enum RuleConditionMode {
	Extension = 0,
	FolderStructure = 1,
	Attribute = 2,
	FileSize = 3,
	ModifiedTime = 4,
	PathLength = 5,
	NamePattern = 6,
	CustomExpression = 7,
}

internal enum RuleSizeOperatorKind {
	ZeroEmpty = 0,
	GreaterOrEqual = 1,
	LessOrEqual = 2,
	Range = 3,
}

internal enum RuleTimePresetKind {
	WithinDuration = 0,
	Today = 1,
	Yesterday = 2,
}

internal sealed record ColorFilterRuleDialogParameter(
	ColorFilterRuleModel? ExistingRule
) {
	public ColorFilterRuleModel? ResultRule { get; set; }
}

internal sealed class ColorFilterRuleDialogViewModel : DialogViewModelOkCancel<ColorFilterRuleDialogParameter> {
	private static readonly FontFamily MonospaceLabelFont = new("Consolas, Microsoft YaHei UI");
	private static readonly FontFamily StandardUiFont = new("Microsoft YaHei UI");

	private static readonly IReadOnlyList<SettingChoiceItem<RuleConditionMode>> BuiltInConditionModes = [
		new SettingChoiceItem<RuleConditionMode>(RuleConditionMode.Extension, "文件扩展名"),
		new SettingChoiceItem<RuleConditionMode>(RuleConditionMode.FolderStructure, "文件夹结构（空目录 / 叶子目录）"),
		new SettingChoiceItem<RuleConditionMode>(RuleConditionMode.Attribute, "文件或目录属性（符号链接 / 系统 / 加密…）"),
		new SettingChoiceItem<RuleConditionMode>(RuleConditionMode.FileSize, "文件大小"),
		new SettingChoiceItem<RuleConditionMode>(RuleConditionMode.ModifiedTime, "修改时间"),
		new SettingChoiceItem<RuleConditionMode>(RuleConditionMode.PathLength, "完整路径长度预警"),
		new SettingChoiceItem<RuleConditionMode>(RuleConditionMode.NamePattern, "文件名通配或正则"),
		new SettingChoiceItem<RuleConditionMode>(RuleConditionMode.CustomExpression, "自定义组合表达式（高级）"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<string>> BuiltInFolderStructureOptions = [
		new SettingChoiceItem<string>("folder:empty", "空文件夹（不含任何文件或子目录）"),
		new SettingChoiceItem<string>("folder:leaf", "无子目录的叶子文件夹（仅含文件）"),
		new SettingChoiceItem<string>("folder:branch", "含子目录的分支文件夹"),
		new SettingChoiceItem<string>("type:dir", "所有文件夹"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<string>> BuiltInAttributeOptions = [
		new SettingChoiceItem<string>("attr:reparse", "符号链接 / 目录联接 (Symlink · Junction)"),
		new SettingChoiceItem<string>("attr:system", "系统属性 (System)"),
		new SettingChoiceItem<string>("attr:hidden", "隐藏属性 (Hidden)"),
		new SettingChoiceItem<string>("attr:readonly", "只读属性 (ReadOnly)"),
		new SettingChoiceItem<string>("attr:encrypted", "EFS 加密 (Encrypted)"),
		new SettingChoiceItem<string>("attr:compressed", "NTFS 压缩 (Compressed)"),
		new SettingChoiceItem<string>("attr:archive", "归档属性 (Archive)"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<RuleSizeOperatorKind>> BuiltInSizeOperators = [
		new SettingChoiceItem<RuleSizeOperatorKind>(RuleSizeOperatorKind.ZeroEmpty, "0 字节空文件"),
		new SettingChoiceItem<RuleSizeOperatorKind>(RuleSizeOperatorKind.GreaterOrEqual, "大于等于 (>=)"),
		new SettingChoiceItem<RuleSizeOperatorKind>(RuleSizeOperatorKind.LessOrEqual, "小于等于 (<=)"),
		new SettingChoiceItem<RuleSizeOperatorKind>(RuleSizeOperatorKind.Range, "大小区间 (最小..最大)"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<RuleTimePresetKind>> BuiltInTimePresets = [
		new SettingChoiceItem<RuleTimePresetKind>(RuleTimePresetKind.Today, "今日修改"),
		new SettingChoiceItem<RuleTimePresetKind>(RuleTimePresetKind.Yesterday, "昨日修改"),
		new SettingChoiceItem<RuleTimePresetKind>(RuleTimePresetKind.WithinDuration, "最近指定时长内"),
	];

	private static readonly IReadOnlyList<SettingChoiceItem<bool>> BuiltInNamePatternKinds = [
		new SettingChoiceItem<bool>(false, "通配符 (* / ?)"),
		new SettingChoiceItem<bool>(true, "正则表达式"),
	];

	private bool ruleEnabled = true;
	private bool isLoadingModel;
	private string lastValidGeneratedExpression = "*.slnx; *.sln";

	public IDialogServiceEx ColorPickerDialog => GetService<IDialogServiceEx>(nameof(ColorPickerDialog));

	public IReadOnlyList<SettingChoiceItem<RuleConditionMode>> ConditionModeOptions => BuiltInConditionModes;
	public IReadOnlyList<SettingChoiceItem<string>> FolderStructureOptions => BuiltInFolderStructureOptions;
	public IReadOnlyList<SettingChoiceItem<string>> AttributeOptions => BuiltInAttributeOptions;
	public IReadOnlyList<SettingChoiceItem<RuleSizeOperatorKind>> SizeOperatorOptions => BuiltInSizeOperators;
	public IReadOnlyList<SettingChoiceItem<RuleTimePresetKind>> TimePresetOptions => BuiltInTimePresets;
	public IReadOnlyList<SettingChoiceItem<bool>> NamePatternKindOptions => BuiltInNamePatternKinds;

	// ==================== 第一层：规则名称与结构化条件属性 ====================

	public string RuleNameInput {
		get => GetProperty(() => RuleNameInput) ?? string.Empty;
		set {
			if (SetProperty(() => RuleNameInput, value)) {
				RaisePropertyChanged(nameof(RuleNamePlaceholderVisibility));
				RefreshSamplePreview();
			}
		}
	}

	public Visibility RuleNamePlaceholderVisibility =>
		string.IsNullOrEmpty(RuleNameInput) ? Visibility.Visible : Visibility.Collapsed;

	public RuleConditionMode SelectedConditionMode {
		get => GetProperty(() => SelectedConditionMode);
		set {
			RuleConditionMode previous = SelectedConditionMode;
			if (SetProperty(() => SelectedConditionMode, value)) {
				if (!isLoadingModel && value == RuleConditionMode.CustomExpression && previous != RuleConditionMode.CustomExpression) {
					if (!string.IsNullOrWhiteSpace(lastValidGeneratedExpression)) {
						CustomExpressionInput = lastValidGeneratedExpression;
					}
				}
				SimpleModeValidationError = string.Empty;
				RaiseConditionModeNotifications();
				OnConditionFieldsChanged();
			}
		}
	}

	public string ActiveParameterLabel => SelectedConditionMode switch {
		RuleConditionMode.Extension => "扩展名",
		RuleConditionMode.FolderStructure => "目录状态",
		RuleConditionMode.Attribute => "目标属性",
		RuleConditionMode.FileSize => "大小条件",
		RuleConditionMode.ModifiedTime => "时间范围",
		RuleConditionMode.PathLength => "路径阈值",
		RuleConditionMode.NamePattern => "匹配模式",
		RuleConditionMode.CustomExpression => "表达式",
		_ => "匹配参数",
	};

	public Visibility ModeExtensionVisibility => SelectedConditionMode == RuleConditionMode.Extension ? Visibility.Visible : Visibility.Collapsed;
	public Visibility ModeFolderStructureVisibility => SelectedConditionMode == RuleConditionMode.FolderStructure ? Visibility.Visible : Visibility.Collapsed;
	public Visibility ModeAttributeVisibility => SelectedConditionMode == RuleConditionMode.Attribute ? Visibility.Visible : Visibility.Collapsed;
	public Visibility ModeFileSizeVisibility => SelectedConditionMode == RuleConditionMode.FileSize ? Visibility.Visible : Visibility.Collapsed;
	public Visibility ModeModifiedTimeVisibility => SelectedConditionMode == RuleConditionMode.ModifiedTime ? Visibility.Visible : Visibility.Collapsed;
	public Visibility ModePathLengthVisibility => SelectedConditionMode == RuleConditionMode.PathLength ? Visibility.Visible : Visibility.Collapsed;
	public Visibility ModeNamePatternVisibility => SelectedConditionMode == RuleConditionMode.NamePattern ? Visibility.Visible : Visibility.Collapsed;
	public Visibility ModeCustomExpressionVisibility => SelectedConditionMode == RuleConditionMode.CustomExpression ? Visibility.Visible : Visibility.Collapsed;

	public string ExtensionInput {
		get => GetProperty(() => ExtensionInput) ?? string.Empty;
		set {
			if (SetProperty(() => ExtensionInput, value)) {
				RaisePropertyChanged(nameof(ExtensionPlaceholderVisibility));
				OnConditionFieldsChanged();
			}
		}
	}

	public Visibility ExtensionPlaceholderVisibility =>
		string.IsNullOrEmpty(ExtensionInput) ? Visibility.Visible : Visibility.Collapsed;

	public string SelectedFolderStructureToken {
		get => GetProperty(() => SelectedFolderStructureToken) ?? "folder:empty";
		set {
			if (SetProperty(() => SelectedFolderStructureToken, value)) {
				OnConditionFieldsChanged();
			}
		}
	}

	public string SelectedAttributeToken {
		get => GetProperty(() => SelectedAttributeToken) ?? "attr:reparse";
		set {
			if (SetProperty(() => SelectedAttributeToken, value)) {
				OnConditionFieldsChanged();
			}
		}
	}

	public RuleSizeOperatorKind SelectedSizeOperator {
		get => GetProperty(() => SelectedSizeOperator);
		set {
			if (SetProperty(() => SelectedSizeOperator, value)) {
				if (!isLoadingModel) {
					if (value == RuleSizeOperatorKind.Range && !SizeValueInput.Contains("..", StringComparison.Ordinal)) {
						SizeValueInput = "1MB..50MB";
					} else if (value is RuleSizeOperatorKind.GreaterOrEqual or RuleSizeOperatorKind.LessOrEqual
						&& (string.IsNullOrWhiteSpace(SizeValueInput) || SizeValueInput.Contains("..", StringComparison.Ordinal))) {
						SizeValueInput = "100MB";
					}
				}
				RaisePropertyChanged(nameof(SizeValueInputVisibility));
				RaisePropertyChanged(nameof(SizeValuePlaceholder));
				RaisePropertyChanged(nameof(SizeValuePlaceholderVisibility));
				OnConditionFieldsChanged();
			}
		}
	}

	public Visibility SizeValueInputVisibility =>
		SelectedSizeOperator == RuleSizeOperatorKind.ZeroEmpty ? Visibility.Collapsed : Visibility.Visible;

	public string SizeValueInput {
		get => GetProperty(() => SizeValueInput) ?? string.Empty;
		set {
			if (SetProperty(() => SizeValueInput, value)) {
				RaisePropertyChanged(nameof(SizeValuePlaceholderVisibility));
				OnConditionFieldsChanged();
			}
		}
	}

	public string SizeValuePlaceholder =>
		SelectedSizeOperator == RuleSizeOperatorKind.Range ? "如 1MB..50MB" : "如 100MB 或 512KB";

	public Visibility SizeValuePlaceholderVisibility =>
		string.IsNullOrEmpty(SizeValueInput) ? Visibility.Visible : Visibility.Collapsed;

	public RuleTimePresetKind SelectedTimePreset {
		get => GetProperty(() => SelectedTimePreset);
		set {
			if (SetProperty(() => SelectedTimePreset, value)) {
				RaisePropertyChanged(nameof(TimeDurationInputVisibility));
				OnConditionFieldsChanged();
			}
		}
	}

	public Visibility TimeDurationInputVisibility =>
		SelectedTimePreset == RuleTimePresetKind.WithinDuration ? Visibility.Visible : Visibility.Collapsed;

	public string TimeDurationInput {
		get => GetProperty(() => TimeDurationInput) ?? string.Empty;
		set {
			if (SetProperty(() => TimeDurationInput, value)) {
				OnConditionFieldsChanged();
			}
		}
	}

	public string PathLengthThresholdInput {
		get => GetProperty(() => PathLengthThresholdInput) ?? string.Empty;
		set {
			if (SetProperty(() => PathLengthThresholdInput, value)) {
				OnConditionFieldsChanged();
			}
		}
	}

	public bool IsRegexNamePattern {
		get => GetProperty(() => IsRegexNamePattern);
		set {
			if (SetProperty(() => IsRegexNamePattern, value)) {
				OnConditionFieldsChanged();
			}
		}
	}

	public string NamePatternInput {
		get => GetProperty(() => NamePatternInput) ?? string.Empty;
		set {
			if (SetProperty(() => NamePatternInput, value)) {
				OnConditionFieldsChanged();
			}
		}
	}

	public string CustomExpressionInput {
		get => GetProperty(() => CustomExpressionInput) ?? string.Empty;
		set {
			if (SetProperty(() => CustomExpressionInput, value)) {
				RefreshCustomDiagnostic();
				OnConditionFieldsChanged();
			}
		}
	}

	public bool IsSyntaxHelpOpen {
		get => GetProperty(() => IsSyntaxHelpOpen);
		set => SetProperty(() => IsSyntaxHelpOpen, value);
	}

	public string CustomDiagnosticMessage {
		get => GetProperty(() => CustomDiagnosticMessage) ?? string.Empty;
		private set => SetProperty(() => CustomDiagnosticMessage, value);
	}

	public SolidColorBrush CustomDiagnosticBrush {
		get => GetProperty(() => CustomDiagnosticBrush);
		private set => SetProperty(() => CustomDiagnosticBrush, value);
	}

	public string SimpleModeValidationError {
		get => GetProperty(() => SimpleModeValidationError) ?? string.Empty;
		private set {
			if (SetProperty(() => SimpleModeValidationError, value)) {
				RaisePropertyChanged(nameof(SimpleModeErrorVisibility));
			}
		}
	}

	public Visibility SimpleModeErrorVisibility =>
		string.IsNullOrEmpty(SimpleModeValidationError) || SelectedConditionMode == RuleConditionMode.CustomExpression
			? Visibility.Collapsed
			: Visibility.Visible;

	// ==================== 第二层：外观样式属性 ====================

	public string? TextColorHex {
		get => GetProperty(() => TextColorHex);
		set {
			if (SetProperty(() => TextColorHex, value)) {
				RaiseColorPropertiesChanged();
				RefreshSamplePreview();
			}
		}
	}

	public string? BackColorHex {
		get => GetProperty(() => BackColorHex);
		set {
			if (SetProperty(() => BackColorHex, value)) {
				RaiseColorPropertiesChanged();
				RefreshSamplePreview();
			}
		}
	}

	public bool IsBold {
		get => GetProperty(() => IsBold);
		set {
			if (SetProperty(() => IsBold, value)) {
				RaisePropertyChanged(nameof(SampleFontWeight));
			}
		}
	}

	public bool HasTextColor => ColorHexHelper.TryParseHexColor(TextColorHex, out _);

	public bool HasBackColor => ColorHexHelper.TryParseHexColor(BackColorHex, out _);

	public string TextColorDisplayLabel => HasTextColor ? TextColorHex!.ToUpperInvariant() : "默认字色";

	public string BackColorDisplayLabel => HasBackColor ? BackColorHex!.ToUpperInvariant() : "无背景";

	public FontFamily TextColorLabelFontFamily => HasTextColor ? MonospaceLabelFont : StandardUiFont;

	public FontFamily BackColorLabelFontFamily => HasBackColor ? MonospaceLabelFont : StandardUiFont;

	public SolidColorBrush TextColorLabelForeground => FileNameColorFilterService.Instance.GetFrozenBrush(
		HasTextColor
			? (ThemeManager.Instance.IsDark ? Color.FromRgb(243, 244, 246) : Color.FromRgb(17, 24, 39))
			: (ThemeManager.Instance.IsDark ? Color.FromRgb(156, 163, 175) : Color.FromRgb(102, 112, 133))
	);

	public SolidColorBrush BackColorLabelForeground => FileNameColorFilterService.Instance.GetFrozenBrush(
		HasBackColor
			? (ThemeManager.Instance.IsDark ? Color.FromRgb(243, 244, 246) : Color.FromRgb(17, 24, 39))
			: (ThemeManager.Instance.IsDark ? Color.FromRgb(156, 163, 175) : Color.FromRgb(102, 112, 133))
	);

	public Visibility ClearTextColorVisibility => HasTextColor ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ClearBackColorVisibility => HasBackColor ? Visibility.Visible : Visibility.Collapsed;

	public SolidColorBrush PreviewTextSwatchBrush {
		get => GetProperty(() => PreviewTextSwatchBrush);
		private set => SetProperty(() => PreviewTextSwatchBrush, value);
	}

	public SolidColorBrush PreviewBackSwatchBrush {
		get => GetProperty(() => PreviewBackSwatchBrush);
		private set => SetProperty(() => PreviewBackSwatchBrush, value);
	}

	// ==================== 第三层：单行真实预览属性 ====================

	public bool IsPreviewDarkSurface {
		get => GetProperty(() => IsPreviewDarkSurface);
		set {
			if (SetProperty(() => IsPreviewDarkSurface, value)) {
				RaisePropertyChanged(nameof(PreviewThemeToggleIcon));
				RaisePropertyChanged(nameof(PreviewThemeToggleLabel));
				RefreshSamplePreview();
			}
		}
	}

	public IconNameEnum PreviewThemeToggleIcon =>
		IsPreviewDarkSurface ? IconNameEnum.WeatherSunny_Regular : IconNameEnum.WeatherMoon_Regular;

	public string PreviewThemeToggleLabel =>
		IsPreviewDarkSurface ? "试看浅色底板" : "试看深色底板";

	public SolidColorBrush PreviewRowSurfaceBrush {
		get => GetProperty(() => PreviewRowSurfaceBrush);
		private set => SetProperty(() => PreviewRowSurfaceBrush, value);
	}

	public SolidColorBrush PreviewRowBorderBrush {
		get => GetProperty(() => PreviewRowBorderBrush);
		private set => SetProperty(() => PreviewRowBorderBrush, value);
	}

	public SolidColorBrush PreviewSecondaryTextBrush {
		get => GetProperty(() => PreviewSecondaryTextBrush);
		private set => SetProperty(() => PreviewSecondaryTextBrush, value);
	}

	public IconNameEnum PreviewSampleIcon {
		get => GetProperty(() => PreviewSampleIcon);
		private set => SetProperty(() => PreviewSampleIcon, value);
	}

	public SolidColorBrush PreviewSampleIconBrush {
		get => GetProperty(() => PreviewSampleIconBrush);
		private set => SetProperty(() => PreviewSampleIconBrush, value);
	}

	public string PreviewSampleFileName {
		get => GetProperty(() => PreviewSampleFileName) ?? "SampleFile.ext";
		private set => SetProperty(() => PreviewSampleFileName, value);
	}

	public string PreviewSampleSizeText {
		get => GetProperty(() => PreviewSampleSizeText) ?? "128 KB";
		private set => SetProperty(() => PreviewSampleSizeText, value);
	}

	public SolidColorBrush SamplePillBackgroundBrush {
		get => GetProperty(() => SamplePillBackgroundBrush);
		private set => SetProperty(() => SamplePillBackgroundBrush, value);
	}

	public CornerRadius SamplePillCornerRadius {
		get => GetProperty(() => SamplePillCornerRadius);
		private set => SetProperty(() => SamplePillCornerRadius, value);
	}

	public Thickness SamplePillPadding {
		get => GetProperty(() => SamplePillPadding);
		private set => SetProperty(() => SamplePillPadding, value);
	}

	public SolidColorBrush SampleTextBrush {
		get => GetProperty(() => SampleTextBrush);
		private set => SetProperty(() => SampleTextBrush, value);
	}

	public FontWeight SampleFontWeight => IsBold ? FontWeights.SemiBold : FontWeights.Normal;

	// ==================== 命令 ====================

	public IDelegateCommand ToggleSyntaxHelpPopupCommand => field ??= new DelegateCommand(() => {
		IsSyntaxHelpOpen = !IsSyntaxHelpOpen;
	});

	public IDelegateCommand TogglePreviewThemeCommand => field ??= new DelegateCommand(() => {
		IsPreviewDarkSurface = !IsPreviewDarkSurface;
	});

	public IDelegateCommand PickTextColorCommand => field ??= new DelegateCommand(() => {
		ColorPickerDialogParameter param = new("选择文本颜色", TextColorHex ?? "#5B8DEF");
		if (ColorPickerDialog.ShowOKCancel(this, param) && !string.IsNullOrEmpty(param.ResultHexColor)) {
			TextColorHex = param.ResultHexColor;
		}
	});

	public IDelegateCommand ClearTextColorCommand => field ??= new DelegateCommand(() => TextColorHex = null);

	public IDelegateCommand PickBackColorCommand => field ??= new DelegateCommand(() => {
		ColorPickerDialogParameter param = new("选择背景胶囊颜色", BackColorHex ?? "#D94235");
		if (ColorPickerDialog.ShowOKCancel(this, param) && !string.IsNullOrEmpty(param.ResultHexColor)) {
			BackColorHex = param.ResultHexColor;
		}
	});

	public IDelegateCommand ClearBackColorCommand => field ??= new DelegateCommand(() => BackColorHex = null);

	public ColorFilterRuleDialogViewModel() {
		DialogTitle = "新建颜色过滤规则";
		ConfirmDialogCommand.Content = "确定";
		CancelDialogCommand.Content = "取消";

		isLoadingModel = true;
		IsPreviewDarkSurface = ThemeManager.Instance.IsDark;
		SelectedFolderStructureToken = "folder:empty";
		SelectedAttributeToken = "attr:reparse";
		SelectedSizeOperator = RuleSizeOperatorKind.GreaterOrEqual;
		SizeValueInput = "100MB";
		SelectedTimePreset = RuleTimePresetKind.WithinDuration;
		TimeDurationInput = "30m";
		PathLengthThresholdInput = "260";
		NamePatternInput = "report_*.csv";
		SelectedConditionMode = RuleConditionMode.Extension;
		ExtensionInput = "*.slnx; *.sln";
		RuleNameInput = string.Empty;
		TextColorHex = "#5B8DEF";
		BackColorHex = null;
		IsBold = false;
		isLoadingModel = false;

		RefreshCustomDiagnostic();
		RefreshSamplePreview();
	}

	protected override void OnInitialized() {
		isLoadingModel = true;
		IsPreviewDarkSurface = ThemeManager.Instance.IsDark;
		SimpleModeValidationError = string.Empty;

		if (Parameter?.ExistingRule is ColorFilterRuleModel rawExisting) {
			ColorFilterRuleModel existing = rawExisting.Clone();
			DialogTitle = "编辑颜色过滤规则";
			ruleEnabled = existing.IsEnabled;
			RuleNameInput = existing.Name;
			TextColorHex = existing.TextColorHex;
			BackColorHex = existing.BackColorHex;
			IsBold = existing.IsBold;
			ApplyExpressionToStructuredFields(existing.Expression);
		} else {
			DialogTitle = "新建颜色过滤规则";
			ruleEnabled = true;
			RuleNameInput = string.Empty;
			SelectedConditionMode = RuleConditionMode.Extension;
			ExtensionInput = "*.slnx; *.sln";
			TextColorHex = "#5B8DEF";
			BackColorHex = null;
			IsBold = false;
		}

		isLoadingModel = false;
		RefreshCustomDiagnostic();
		RefreshSamplePreview();
	}

	public string BuildEffectiveExpression() {
		switch (SelectedConditionMode) {
			case RuleConditionMode.Extension:
				return NormalizeExtensionListToExpression(ExtensionInput);

			case RuleConditionMode.FolderStructure:
				return SelectedFolderStructureToken;

			case RuleConditionMode.Attribute:
				return SelectedAttributeToken;

			case RuleConditionMode.FileSize: {
				string val = SizeValueInput.Trim();
				return SelectedSizeOperator switch {
					RuleSizeOperatorKind.ZeroEmpty => "size:0",
					RuleSizeOperatorKind.GreaterOrEqual => string.IsNullOrEmpty(val) ? string.Empty : $"size:>={val.TrimStart('>', '=')}",
					RuleSizeOperatorKind.LessOrEqual => string.IsNullOrEmpty(val) ? string.Empty : $"size:<={val.TrimStart('<', '=')}",
					RuleSizeOperatorKind.Range => string.IsNullOrEmpty(val) ? string.Empty : $"size:{val}",
					_ => "size:0",
				};
			}

			case RuleConditionMode.ModifiedTime: {
				string dur = TimeDurationInput.Trim().TrimStart('<', '=');
				return SelectedTimePreset switch {
					RuleTimePresetKind.Today => "modified:today",
					RuleTimePresetKind.Yesterday => "modified:yesterday",
					RuleTimePresetKind.WithinDuration => string.IsNullOrEmpty(dur) ? string.Empty : $"modified:<={dur}",
					_ => "modified:today",
				};
			}

			case RuleConditionMode.PathLength: {
				string lenText = PathLengthThresholdInput.Trim().TrimStart('>', '=');
				return string.IsNullOrEmpty(lenText) ? string.Empty : $"pathlen:>={lenText}";
			}

			case RuleConditionMode.NamePattern: {
				string pat = NamePatternInput.Trim();
				if (string.IsNullOrEmpty(pat)) {
					return string.Empty;
				}
				return IsRegexNamePattern ? $"regex:{pat}" : $"name:{pat}";
			}

			case RuleConditionMode.CustomExpression:
			default: {
				string pure = ColorFilterExpressionCompiler.StripTrailingComment(CustomExpressionInput, out string? inlineComment).Trim();
				if (!string.IsNullOrWhiteSpace(inlineComment) && string.IsNullOrWhiteSpace(RuleNameInput)) {
					RuleNameInput = inlineComment;
				}
				return pure;
			}
		}
	}

	private static string NormalizeExtensionListToExpression(string raw) {
		if (string.IsNullOrWhiteSpace(raw)) {
			return string.Empty;
		}

		string[] parts = raw.Split([';', ',', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		if (parts.Length == 0) {
			return string.Empty;
		}

		List<string> normalized = new(parts.Length);
		for (int i = 0; i < parts.Length; i++) {
			string token = parts[i].Trim();
			if (token.Length == 0) {
				continue;
			}
			if (token.StartsWith("ext:", StringComparison.OrdinalIgnoreCase)) {
				token = token[4..].Trim();
			}
			if (token.Contains('*') || token.Contains('?')) {
				normalized.Add(token);
			} else {
				string ext = token.TrimStart('.');
				if (ext.Length > 0) {
					normalized.Add("*." + ext);
				}
			}
		}

		return string.Join("; ", normalized);
	}

	private void ApplyExpressionToStructuredFields(string rawExpression) {
		string expr = ColorFilterExpressionCompiler.StripTrailingComment(rawExpression, out string? comment).Trim();
		if (!string.IsNullOrWhiteSpace(comment) && string.IsNullOrWhiteSpace(RuleNameInput)) {
			RuleNameInput = comment;
		}

		CustomExpressionInput = expr;
		if (string.IsNullOrEmpty(expr)) {
			SelectedConditionMode = RuleConditionMode.Extension;
			ExtensionInput = string.Empty;
			return;
		}

		// 若包含顶层 OR (" | " / "||") 或取反 '!'，直接进入高级表达式模式，确保 100% 无损回显
		if (expr.Contains("||", StringComparison.Ordinal)
			|| expr.Contains(" | ", StringComparison.Ordinal)
			|| expr.StartsWith('!')) {
			SelectedConditionMode = RuleConditionMode.CustomExpression;
			return;
		}

		// 1. 文件夹结构预设
		if (expr.Equals("folder:empty", StringComparison.OrdinalIgnoreCase)
			|| expr.Equals("folder:leaf", StringComparison.OrdinalIgnoreCase)
			|| expr.Equals("folder:nosubs", StringComparison.OrdinalIgnoreCase)
			|| expr.Equals("folder:branch", StringComparison.OrdinalIgnoreCase)
			|| expr.Equals("folder:hassubs", StringComparison.OrdinalIgnoreCase)
			|| expr.Equals("type:dir", StringComparison.OrdinalIgnoreCase)
			|| expr.Equals("type:folder", StringComparison.OrdinalIgnoreCase)) {
			SelectedConditionMode = RuleConditionMode.FolderStructure;
			SelectedFolderStructureToken = expr.ToLowerInvariant() switch {
				"folder:empty" => "folder:empty",
				"folder:leaf" or "folder:nosubs" => "folder:leaf",
				"folder:branch" or "folder:hassubs" => "folder:branch",
				_ => "type:dir",
			};
			return;
		}

		// 2. 单一文件/目录属性预设
		if (expr.StartsWith("attr:", StringComparison.OrdinalIgnoreCase) && !expr.Contains(' ') && !expr.Contains('|') && !expr.Contains(';')) {
			string attrVal = expr[5..].Trim().ToLowerInvariant();
			string? mappedAttr = attrVal switch {
				"reparse" or "junction" or "symlink" or "link" => "attr:reparse",
				"system" or "s" => "attr:system",
				"hidden" or "h" => "attr:hidden",
				"readonly" or "r" => "attr:readonly",
				"encrypted" or "e" => "attr:encrypted",
				"compressed" or "c" => "attr:compressed",
				"archive" or "a" => "attr:archive",
				_ => null,
			};
			if (mappedAttr is not null) {
				SelectedConditionMode = RuleConditionMode.Attribute;
				SelectedAttributeToken = mappedAttr;
				return;
			}
		}

		// 3. 文件大小预设
		if (expr.StartsWith("size:", StringComparison.OrdinalIgnoreCase) && !expr.Contains(' ')) {
			string sizeArg = expr[5..].Trim();
			if (sizeArg == "0") {
				SelectedConditionMode = RuleConditionMode.FileSize;
				SelectedSizeOperator = RuleSizeOperatorKind.ZeroEmpty;
				return;
			}
			if (sizeArg.Contains("..", StringComparison.Ordinal)) {
				SelectedConditionMode = RuleConditionMode.FileSize;
				SelectedSizeOperator = RuleSizeOperatorKind.Range;
				SizeValueInput = sizeArg;
				return;
			}
			if (sizeArg.StartsWith(">=", StringComparison.Ordinal)) {
				SelectedConditionMode = RuleConditionMode.FileSize;
				SelectedSizeOperator = RuleSizeOperatorKind.GreaterOrEqual;
				SizeValueInput = sizeArg[2..].Trim();
				return;
			}
			if (sizeArg.StartsWith("<=", StringComparison.Ordinal)) {
				SelectedConditionMode = RuleConditionMode.FileSize;
				SelectedSizeOperator = RuleSizeOperatorKind.LessOrEqual;
				SizeValueInput = sizeArg[2..].Trim();
				return;
			}
		}

		// 4. 修改时间预设
		if ((expr.StartsWith("modified:", StringComparison.OrdinalIgnoreCase) || expr.StartsWith("age:", StringComparison.OrdinalIgnoreCase))
			&& !expr.Contains(' ')) {
			int colon = expr.IndexOf(':');
			string timeArg = expr[(colon + 1)..].Trim();
			if (timeArg.Equals("today", StringComparison.OrdinalIgnoreCase)) {
				SelectedConditionMode = RuleConditionMode.ModifiedTime;
				SelectedTimePreset = RuleTimePresetKind.Today;
				return;
			}
			if (timeArg.Equals("yesterday", StringComparison.OrdinalIgnoreCase)) {
				SelectedConditionMode = RuleConditionMode.ModifiedTime;
				SelectedTimePreset = RuleTimePresetKind.Yesterday;
				return;
			}
			if (timeArg.StartsWith("<=", StringComparison.Ordinal) && timeArg.Length > 2) {
				SelectedConditionMode = RuleConditionMode.ModifiedTime;
				SelectedTimePreset = RuleTimePresetKind.WithinDuration;
				TimeDurationInput = timeArg[2..].Trim();
				return;
			}
		}

		// 5. 路径长度预警预设
		if (expr.StartsWith("pathlen:>=", StringComparison.OrdinalIgnoreCase) && !expr.Contains(' ')) {
			string threshold = expr[10..].Trim();
			if (int.TryParse(threshold, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) {
				SelectedConditionMode = RuleConditionMode.PathLength;
				PathLengthThresholdInput = threshold;
				return;
			}
		}

		// 6. 正则或 name: 通配预设
		if (expr.StartsWith("regex:", StringComparison.OrdinalIgnoreCase) && !expr.Contains(' ')) {
			SelectedConditionMode = RuleConditionMode.NamePattern;
			IsRegexNamePattern = true;
			NamePatternInput = expr[6..].Trim();
			return;
		}
		if (expr.StartsWith("name:", StringComparison.OrdinalIgnoreCase) && !expr.Contains(' ')) {
			SelectedConditionMode = RuleConditionMode.NamePattern;
			IsRegexNamePattern = false;
			NamePatternInput = expr[5..].Trim();
			return;
		}

		// 7. 纯扩展名列表（如 "*.exe; *.bat; *.ps1" 或 "ext:exe;bat"）
		if (TryExtractSimpleExtensionList(expr, out string displayExtList)) {
			SelectedConditionMode = RuleConditionMode.Extension;
			ExtensionInput = displayExtList;
			return;
		}

		// 其余多条件复合表达式进入高级模式
		SelectedConditionMode = RuleConditionMode.CustomExpression;
	}

	private static bool TryExtractSimpleExtensionList(string expr, out string formattedList) {
		formattedList = string.Empty;
		string body = expr;
		if (body.StartsWith("ext:", StringComparison.OrdinalIgnoreCase)) {
			body = body[4..].Trim();
			if (body.Contains(' ')) {
				return false;
			}
			formattedList = NormalizeExtensionListToExpression(body);
			return formattedList.Length > 0;
		}

		if (body.Contains(':')) {
			return false;
		}

		string[] parts = body.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		if (parts.Length == 0) {
			return false;
		}

		List<string> items = new(parts.Length);
		for (int i = 0; i < parts.Length; i++) {
			string p = parts[i];
			if (p.Length < 3 || !p.StartsWith("*.", StringComparison.Ordinal) || p.Contains(' ') || p.AsSpan(2).IndexOfAny('*', '?') >= 0) {
				return false;
			}
			items.Add(p);
		}

		formattedList = string.Join("; ", items);
		return true;
	}

	private void OnConditionFieldsChanged() {
		if (!string.IsNullOrEmpty(SimpleModeValidationError)) {
			SimpleModeValidationError = string.Empty;
		}

		if (SelectedConditionMode != RuleConditionMode.CustomExpression) {
			string candidate = BuildEffectiveExpression();
			CompiledColorFilterExpression compiled = ColorFilterExpressionCompiler.Compile(candidate);
			if (compiled.IsValid) {
				lastValidGeneratedExpression = candidate;
			}
		}

		RefreshSamplePreview();
	}

	private void RefreshCustomDiagnostic() {
		string trimmed = CustomExpressionInput.Trim();
		if (trimmed.Length == 0) {
			CustomDiagnosticMessage = "提示：多个条件以空格分隔表示“且”，以 | 分隔表示“或”，条件前加 ! 取反。";
			CustomDiagnosticBrush = FileNameColorFilterService.Instance.GetFrozenBrush(
				ThemeManager.Instance.IsDark ? Color.FromRgb(156, 163, 175) : Color.FromRgb(102, 112, 133)
			);
			return;
		}

		CompiledColorFilterExpression compiled = ColorFilterExpressionCompiler.Compile(trimmed);
		if (compiled.IsValid) {
			CustomDiagnosticMessage = $"匹配语义：{compiled.HumanSummary}";
			CustomDiagnosticBrush = FileNameColorFilterService.Instance.GetFrozenBrush(
				ThemeManager.Instance.IsDark ? Color.FromRgb(52, 211, 153) : Color.FromRgb(21, 128, 61)
			);
		} else {
			CustomDiagnosticMessage = $"语法提示：{compiled.ErrorMessage}";
			CustomDiagnosticBrush = FileNameColorFilterService.Instance.GetFrozenBrush(
				ThemeManager.Instance.IsDark ? Color.FromRgb(248, 113, 113) : Color.FromRgb(220, 38, 38)
			);
		}
	}

	private void RefreshSamplePreview() {
		bool dark = IsPreviewDarkSurface;

		PreviewRowSurfaceBrush = FileNameColorFilterService.Instance.GetFrozenBrush(
			dark ? Color.FromRgb(20, 22, 27) : Color.FromRgb(255, 255, 255)
		);
		PreviewRowBorderBrush = FileNameColorFilterService.Instance.GetFrozenBrush(
			dark ? Color.FromRgb(52, 57, 68) : Color.FromRgb(208, 213, 221)
		);
		PreviewSecondaryTextBrush = FileNameColorFilterService.Instance.GetFrozenBrush(
			dark ? Color.FromRgb(156, 163, 175) : Color.FromRgb(102, 112, 133)
		);

		bool hasFg = ColorHexHelper.TryParseHexColor(TextColorHex, out Color fg);
		bool hasBg = ColorHexHelper.TryParseHexColor(BackColorHex, out Color bg);

		PreviewTextSwatchBrush = hasFg
			? FileNameColorFilterService.Instance.GetFrozenBrush(fg)
			: FileNameColorFilterService.Instance.GetFrozenBrush(Color.FromArgb(0, 0, 0, 0));

		PreviewBackSwatchBrush = hasBg
			? FileNameColorFilterService.Instance.GetFrozenBrush(bg)
			: FileNameColorFilterService.Instance.GetFrozenBrush(Color.FromArgb(0, 0, 0, 0));

		SamplePillBackgroundBrush = hasBg
			? FileNameColorFilterService.Instance.GetFrozenBrush(bg)
			: FileNameColorFilterService.Instance.GetFrozenBrush(Color.FromArgb(0, 0, 0, 0));
		SamplePillCornerRadius = new CornerRadius(hasBg ? 3.5 : 0.0);
		SamplePillPadding = hasBg ? new Thickness(6, 1, 6, 1) : new Thickness(0, 1, 0, 1);

		Color effectiveFg = hasFg
			? (!hasBg ? ColorHexHelper.EnsureReadableOnThemeSurface(fg, dark) : fg)
			: (dark ? Color.FromRgb(243, 244, 246) : Color.FromRgb(17, 24, 39));
		SampleTextBrush = FileNameColorFilterService.Instance.GetFrozenBrush(effectiveFg);

		bool isFolderSample = SelectedConditionMode == RuleConditionMode.FolderStructure
			|| (SelectedConditionMode == RuleConditionMode.CustomExpression
				&& (CustomExpressionInput.Contains("folder:", StringComparison.OrdinalIgnoreCase)
					|| CustomExpressionInput.Contains("type:dir", StringComparison.OrdinalIgnoreCase)));

		if (isFolderSample) {
			PreviewSampleIcon = IconNameEnum.Folder_Regular;
			PreviewSampleIconBrush = FileNameColorFilterService.Instance.GetFrozenBrush(
				dark ? Color.FromRgb(245, 176, 65) : Color.FromRgb(217, 138, 0)
			);
			PreviewSampleFileName = SelectedFolderStructureToken switch {
				"folder:empty" => "Empty_Directory",
				"folder:leaf" => "Assets_LeafFolder",
				"folder:branch" => "Source_Workspace",
				_ => "Project_Folder",
			};
			PreviewSampleSizeText = string.Empty;
		} else {
			PreviewSampleIcon = IconNameEnum.Document_Regular;
			PreviewSampleIconBrush = FileNameColorFilterService.Instance.GetFrozenBrush(
				dark ? Color.FromRgb(156, 163, 175) : Color.FromRgb(71, 84, 103)
			);
			PreviewSampleFileName = BuildRealisticSampleFileName();
			PreviewSampleSizeText = (SelectedConditionMode == RuleConditionMode.FileSize && SelectedSizeOperator == RuleSizeOperatorKind.ZeroEmpty)
				? "0 KB"
				: "128 KB";
		}
	}

	private string BuildRealisticSampleFileName() {
		switch (SelectedConditionMode) {
			case RuleConditionMode.Extension: {
				string normalized = NormalizeExtensionListToExpression(ExtensionInput);
				int semi = normalized.IndexOf(';');
				string first = (semi > 0 ? normalized[..semi] : normalized).Trim();
				if (first.StartsWith("*.", StringComparison.Ordinal) && first.Length > 2) {
					return "Sample_Item" + first[1..];
				}
				return "Sample_Item.ext";
			}

			case RuleConditionMode.Attribute:
				return SelectedAttributeToken switch {
					"attr:reparse" => "Linked_Tools_Dir",
					"attr:system" => "pagefile.sys",
					"attr:hidden" => ".gitconfig",
					"attr:encrypted" => "Vault_Secret.dat",
					"attr:compressed" => "Archived_Trace.log",
					_ => "Sample_File.dat",
				};

			case RuleConditionMode.FileSize:
				return SelectedSizeOperator == RuleSizeOperatorKind.ZeroEmpty
					? "ZeroByte_Placeholder.txt"
					: "Release_Bundle.zip";

			case RuleConditionMode.ModifiedTime:
				return "Recent_Document.md";

			case RuleConditionMode.PathLength:
				return "Deep_Nested_LongPath_File.docx";

			case RuleConditionMode.NamePattern:
				return "Report_2026_Summary.csv";

			default:
				return "Sample_Document.ext";
		}
	}

	private void RaiseConditionModeNotifications() {
		RaisePropertyChanged(nameof(ActiveParameterLabel));
		RaisePropertyChanged(nameof(ModeExtensionVisibility));
		RaisePropertyChanged(nameof(ModeFolderStructureVisibility));
		RaisePropertyChanged(nameof(ModeAttributeVisibility));
		RaisePropertyChanged(nameof(ModeFileSizeVisibility));
		RaisePropertyChanged(nameof(ModeModifiedTimeVisibility));
		RaisePropertyChanged(nameof(ModePathLengthVisibility));
		RaisePropertyChanged(nameof(ModeNamePatternVisibility));
		RaisePropertyChanged(nameof(ModeCustomExpressionVisibility));
		RaisePropertyChanged(nameof(SimpleModeErrorVisibility));
	}

	private void RaiseColorPropertiesChanged() {
		RaisePropertyChanged(nameof(HasTextColor));
		RaisePropertyChanged(nameof(HasBackColor));
		RaisePropertyChanged(nameof(TextColorDisplayLabel));
		RaisePropertyChanged(nameof(BackColorDisplayLabel));
		RaisePropertyChanged(nameof(TextColorLabelFontFamily));
		RaisePropertyChanged(nameof(BackColorLabelFontFamily));
		RaisePropertyChanged(nameof(TextColorLabelForeground));
		RaisePropertyChanged(nameof(BackColorLabelForeground));
		RaisePropertyChanged(nameof(ClearTextColorVisibility));
		RaisePropertyChanged(nameof(ClearBackColorVisibility));
	}

	protected override bool Validate(out string message) {
		string effectiveExpr = BuildEffectiveExpression();
		CompiledColorFilterExpression compiled = ColorFilterExpressionCompiler.Compile(effectiveExpr);
		if (!compiled.IsValid) {
			message = compiled.ErrorMessage ?? "请填写有效的匹配条件参数。";
			SimpleModeValidationError = message;
			return false;
		}
		if (!HasTextColor && !HasBackColor && !IsBold) {
			message = "请至少为该规则设置文本颜色、背景胶囊颜色或勾选粗体文本。";
			SimpleModeValidationError = message;
			return false;
		}
		SimpleModeValidationError = string.Empty;
		message = string.Empty;
		return true;
	}

	protected override bool OnConfirmed() {
		if (Parameter is not null) {
			string effectiveExpr = BuildEffectiveExpression();
			ColorFilterRuleModel result = new() {
				IsEnabled = ruleEnabled,
				Name = RuleNameInput.Trim(),
				Expression = effectiveExpr.Trim(),
				TextColorHex = HasTextColor ? TextColorHex : null,
				BackColorHex = HasBackColor ? BackColorHex : null,
				IsBold = IsBold,
			};
			result.NormalizeInPlace();
			Parameter.ResultRule = result;
		}
		return true;
	}
}
