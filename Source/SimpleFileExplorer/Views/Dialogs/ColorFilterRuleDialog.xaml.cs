using DevExpress.Mvvm;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Framework.ViewModelServices;
using System.Collections.Generic;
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

internal sealed record RuleQuickTemplateOption(
	string Title,
	string PrefixOrFixedToken,
	string DefaultArg,
	bool HasEditableArg
);

internal sealed record ColorFilterRuleDialogParameter(
	ColorFilterRuleModel? ExistingRule
) {
	public ColorFilterRuleModel? ResultRule { get; set; }
}

internal sealed class ColorFilterRuleDialogViewModel : DialogViewModelOkCancel<ColorFilterRuleDialogParameter> {
	private static readonly IReadOnlyList<RuleQuickTemplateOption> Templates = [
		new RuleQuickTemplateOption("文件扩展名通配", string.Empty, "*.exe; *.bat; *.ps1", HasEditableArg: true),
		new RuleQuickTemplateOption("空文件夹 (0 项)", "folder:empty", string.Empty, HasEditableArg: false),
		new RuleQuickTemplateOption("无子目录叶文件夹", "folder:leaf", string.Empty, HasEditableArg: false),
		new RuleQuickTemplateOption("含子目录分支文件夹", "folder:branch", string.Empty, HasEditableArg: false),
		new RuleQuickTemplateOption("0 字节空文件", "size:0", string.Empty, HasEditableArg: false),
		new RuleQuickTemplateOption("大小条件 (>= / 区间)", "size:", ">=100MB", HasEditableArg: true),
		new RuleQuickTemplateOption("最近修改距今 (s/m/h/d)", "modified:", "<=30m", HasEditableArg: true),
		new RuleQuickTemplateOption("今日修改项目", "modified:today", string.Empty, HasEditableArg: false),
		new RuleQuickTemplateOption("符号链接 / Junction", "attr:reparse", string.Empty, HasEditableArg: false),
		new RuleQuickTemplateOption("文件属性 (hidden/system/encrypted)", "attr:", "hidden", HasEditableArg: true),
		new RuleQuickTemplateOption("完整路径超长预警", "pathlen:", ">=260", HasEditableArg: true),
		new RuleQuickTemplateOption("文件名正则匹配", "regex:", "^v\\d+\\.\\d+", HasEditableArg: true),
		new RuleQuickTemplateOption("仅限文件夹", "type:dir", string.Empty, HasEditableArg: false),
		new RuleQuickTemplateOption("仅限普通文件", "type:file", string.Empty, HasEditableArg: false),
	];

	private bool ruleEnabled = true;

	public IDialogServiceEx ColorPickerDialog => GetService<IDialogServiceEx>(nameof(ColorPickerDialog));

	public IReadOnlyList<RuleQuickTemplateOption> QuickTemplates => Templates;

	public RuleQuickTemplateOption SelectedTemplate {
		get => GetProperty(() => SelectedTemplate);
		set {
			if (SetProperty(() => SelectedTemplate, value) && value is not null) {
				TemplateArgument = value.DefaultArg;
				RaisePropertyChanged(nameof(IsTemplateArgEditable));
			}
		}
	}

	public string TemplateArgument {
		get => GetProperty(() => TemplateArgument) ?? string.Empty;
		set => SetProperty(() => TemplateArgument, value);
	}

	public bool IsTemplateArgEditable => SelectedTemplate?.HasEditableArg == true;

	public string ExpressionInput {
		get => GetProperty(() => ExpressionInput) ?? string.Empty;
		set {
			if (SetProperty(() => ExpressionInput, value)) {
				RefreshExpressionDiagnostic();
			}
		}
	}

	public string? TextColorHex {
		get => GetProperty(() => TextColorHex);
		set {
			if (SetProperty(() => TextColorHex, value)) {
				RaisePropertyChanged(nameof(HasTextColor));
				RefreshSamplePreviewBrushes();
			}
		}
	}

	public string? BackColorHex {
		get => GetProperty(() => BackColorHex);
		set {
			if (SetProperty(() => BackColorHex, value)) {
				RaisePropertyChanged(nameof(HasBackColor));
				RefreshSamplePreviewBrushes();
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

	public FontWeight SampleFontWeight => IsBold ? FontWeights.SemiBold : FontWeights.Normal;

	public string ValidationMessage {
		get => GetProperty(() => ValidationMessage) ?? string.Empty;
		private set => SetProperty(() => ValidationMessage, value);
	}

	public SolidColorBrush ValidationBrush {
		get => GetProperty(() => ValidationBrush);
		private set => SetProperty(() => ValidationBrush, value);
	}

	public SolidColorBrush PreviewTextSwatchBrush {
		get => GetProperty(() => PreviewTextSwatchBrush);
		private set => SetProperty(() => PreviewTextSwatchBrush, value);
	}

	public SolidColorBrush PreviewBackSwatchBrush {
		get => GetProperty(() => PreviewBackSwatchBrush);
		private set => SetProperty(() => PreviewBackSwatchBrush, value);
	}

	public SolidColorBrush SamplePillBackgroundBrush {
		get => GetProperty(() => SamplePillBackgroundBrush);
		private set => SetProperty(() => SamplePillBackgroundBrush, value);
	}

	public SolidColorBrush DarkSurfaceTextBrush {
		get => GetProperty(() => DarkSurfaceTextBrush);
		private set => SetProperty(() => DarkSurfaceTextBrush, value);
	}

	public SolidColorBrush LightSurfaceTextBrush {
		get => GetProperty(() => LightSurfaceTextBrush);
		private set => SetProperty(() => LightSurfaceTextBrush, value);
	}

	public IDelegateCommand AppendTemplateAndCommand => field ??= new DelegateCommand(() => ApplyQuickTemplate(replaceAll: false));

	public IDelegateCommand ReplaceWithTemplateCommand => field ??= new DelegateCommand(() => ApplyQuickTemplate(replaceAll: true));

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

		SelectedTemplate = Templates[0];
		TextColorHex = "#5B8DEF";
		BackColorHex = null;
		ExpressionInput = "*.slnx; *.sln // 解决方案文件";
		RefreshSamplePreviewBrushes();
		RefreshExpressionDiagnostic();
	}

	protected override void OnInitialized() {
		if (Parameter?.ExistingRule is ColorFilterRuleModel existing) {
			DialogTitle = "编辑颜色过滤规则";
			ruleEnabled = existing.IsEnabled;
			TextColorHex = existing.TextColorHex;
			BackColorHex = existing.BackColorHex;
			IsBold = existing.IsBold;
			ExpressionInput = existing.Expression;
		} else {
			DialogTitle = "新建颜色过滤规则";
			ruleEnabled = true;
		}
		RefreshSamplePreviewBrushes();
		RefreshExpressionDiagnostic();
	}

	private void ApplyQuickTemplate(bool replaceAll) {
		RuleQuickTemplateOption? tpl = SelectedTemplate;
		if (tpl is null) {
			return;
		}

		string snippet = tpl.HasEditableArg
			? (tpl.PrefixOrFixedToken + TemplateArgument.Trim())
			: tpl.PrefixOrFixedToken;
		if (string.IsNullOrWhiteSpace(snippet)) {
			return;
		}

		if (replaceAll || string.IsNullOrWhiteSpace(ExpressionInput)) {
			ExpressionInput = snippet;
			return;
		}

		string codePart = ColorFilterExpressionCompiler.StripTrailingComment(ExpressionInput, out string? comment).Trim();
		string combined = codePart.Length > 0 ? $"{codePart} {snippet}" : snippet;
		if (!string.IsNullOrEmpty(comment)) {
			combined = $"{combined} // {comment}";
		}
		ExpressionInput = combined;
	}

	private void RefreshExpressionDiagnostic() {
		CompiledColorFilterExpression compiled = ColorFilterExpressionCompiler.Compile(ExpressionInput);
		if (compiled.IsValid) {
			ValidationMessage = $"✓ 匹配语义：{compiled.HumanSummary}";
			ValidationBrush = FileNameColorFilterService.Instance.GetFrozenBrush(
				ThemeManager.Instance.IsDark ? Color.FromRgb(74, 222, 128) : Color.FromRgb(21, 128, 61)
			);
		} else {
			ValidationMessage = $"✗ 语法错误：{compiled.ErrorMessage}";
			ValidationBrush = FileNameColorFilterService.Instance.GetFrozenBrush(
				ThemeManager.Instance.IsDark ? Color.FromRgb(248, 113, 113) : Color.FromRgb(220, 38, 38)
			);
		}
	}

	private void RefreshSamplePreviewBrushes() {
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

		bool autoContrast = AppSettingsService.Instance.Model.ColorFilterAutoEnsureContrast && !hasBg;
		Color darkFg = hasFg
			? (autoContrast ? ColorHexHelper.EnsureReadableOnThemeSurface(fg, isDarkSurface: true) : fg)
			: Color.FromRgb(243, 244, 246);
		Color lightFg = hasFg
			? (autoContrast ? ColorHexHelper.EnsureReadableOnThemeSurface(fg, isDarkSurface: false) : fg)
			: Color.FromRgb(17, 24, 39);

		DarkSurfaceTextBrush = FileNameColorFilterService.Instance.GetFrozenBrush(darkFg);
		LightSurfaceTextBrush = FileNameColorFilterService.Instance.GetFrozenBrush(lightFg);
	}

	protected override bool Validate(out string message) {
		CompiledColorFilterExpression compiled = ColorFilterExpressionCompiler.Compile(ExpressionInput);
		if (!compiled.IsValid) {
			message = compiled.ErrorMessage ?? "过滤规则表达式无效";
			return false;
		}
		if (!HasTextColor && !HasBackColor && !IsBold) {
			message = "请至少为该规则设置文本颜色、背景颜色或勾选粗体。";
			return false;
		}
		message = string.Empty;
		return true;
	}

	protected override bool OnConfirmed() {
		if (Parameter is not null) {
			Parameter.ResultRule = new ColorFilterRuleModel {
				IsEnabled = ruleEnabled,
				Expression = ExpressionInput.Trim(),
				TextColorHex = HasTextColor ? TextColorHex : null,
				BackColorHex = HasBackColor ? BackColorHex : null,
				IsBold = IsBold,
			};
		}
		return true;
	}
}
