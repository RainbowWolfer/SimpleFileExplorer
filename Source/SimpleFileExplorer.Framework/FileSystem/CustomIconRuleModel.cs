using RW.Icons;
using System;
using System.Collections.Generic;
using System.Windows.Media;

namespace SimpleFileExplorer.Framework.FileSystem;

public enum FileIconStyleMode : byte {
	SystemNative = 0,
	Hybrid = 1,
	MinimalVector = 2,
}

public enum CustomIconSourceKind : byte {
	BuiltInVector = 0,
	ExternalFile = 1,
}

/// <summary>
/// 用户可自由配置的自定义图标规则（支持通配符 <c>* ? ;</c>、路径片段或正则表达式，可选内置 <c>RW.Icons</c> 或外部图标文件）。
/// </summary>
public sealed class CustomIconRuleModel {
	public bool IsEnabled { get; set; } = true;

	public string Name { get; set; } = string.Empty;

	public string Expression { get; set; } = string.Empty;

	public SearchTargetKind TargetKind { get; set; } = SearchTargetKind.All;

	public bool UseRegex { get; set; }

	public bool CaseSensitive { get; set; }

	public CustomIconSourceKind SourceKind { get; set; } = CustomIconSourceKind.BuiltInVector;

	public IconNameEnum BuiltInIcon { get; set; } = IconNameEnum.Folder_Regular;

	/// <summary>内置矢量图标自定义前景色（如 <c>#60A5FA</c>）；留空时跟随主题语义默认色。</summary>
	public string IconColorHex { get; set; } = string.Empty;

	/// <summary>外部图标或图片路径（支持 <c>.ico / .png / .jpg / .webp / .bmp / .exe / .dll</c>）。</summary>
	public string ExternalIconPath { get; set; } = string.Empty;

	/// <summary>从 <c>.exe / .dll</c> 等多图标容器中提取的 0 基图标索引。</summary>
	public int ExternalIconIndex { get; set; }

	public CustomIconRuleModel Clone() {
		return new CustomIconRuleModel {
			IsEnabled = IsEnabled,
			Name = Name,
			Expression = Expression,
			TargetKind = TargetKind,
			UseRegex = UseRegex,
			CaseSensitive = CaseSensitive,
			SourceKind = SourceKind,
			BuiltInIcon = BuiltInIcon,
			IconColorHex = IconColorHex,
			ExternalIconPath = ExternalIconPath,
			ExternalIconIndex = ExternalIconIndex,
		};
	}

	public void NormalizeInPlace() {
		Name = (Name ?? string.Empty).Trim();
		Expression = (Expression ?? string.Empty).Trim();
		IconColorHex = (IconColorHex ?? string.Empty).Trim();
		ExternalIconPath = (ExternalIconPath ?? string.Empty).Trim();
		if (ExternalIconIndex < 0) {
			ExternalIconIndex = 0;
		}
		if (!Enum.IsDefined(TargetKind)) {
			TargetKind = SearchTargetKind.All;
		}
		if (!Enum.IsDefined(SourceKind)) {
			SourceKind = CustomIconSourceKind.BuiltInVector;
		}
		if (!Enum.IsDefined(BuiltInIcon)) {
			BuiltInIcon = IconNameEnum.Folder_Regular;
		}
		if (Name.Length == 0 && Expression.Length > 0) {
			Name = Expression.Length > 32 ? Expression[..32] : Expression;
		}
	}

	public static List<CustomIconRuleModel> CreateDefaultRules() {
		return [
			new CustomIconRuleModel {
				IsEnabled = true,
				Name = "源码与仓库目录",
				Expression = "src;source;repos;.git",
				TargetKind = SearchTargetKind.DirectoriesOnly,
				SourceKind = CustomIconSourceKind.BuiltInVector,
				BuiltInIcon = IconNameEnum.Code_Regular,
				IconColorHex = "#60A5FA",
			},
			new CustomIconRuleModel {
				IsEnabled = true,
				Name = "构建与依赖目录",
				Expression = "bin;obj;node_modules;dist;build;target;packages",
				TargetKind = SearchTargetKind.DirectoriesOnly,
				SourceKind = CustomIconSourceKind.BuiltInVector,
				BuiltInIcon = IconNameEnum.Box_Regular,
				IconColorHex = "#94A3B8",
			},
			new CustomIconRuleModel {
				IsEnabled = true,
				Name = "配置文件",
				Expression = "*.json;*.yaml;*.yml;*.toml;*.ini;*.config;*.editorconfig",
				TargetKind = SearchTargetKind.FilesOnly,
				SourceKind = CustomIconSourceKind.BuiltInVector,
				BuiltInIcon = IconNameEnum.Settings_Regular,
				IconColorHex = "#F59E0B",
			},
			new CustomIconRuleModel {
				IsEnabled = true,
				Name = "脚本与自动化",
				Expression = "*.ps1;*.bat;*.cmd;*.sh",
				TargetKind = SearchTargetKind.FilesOnly,
				SourceKind = CustomIconSourceKind.BuiltInVector,
				BuiltInIcon = IconNameEnum.WindowConsole_Regular,
				IconColorHex = "#34D399",
			},
		];
	}
}

public readonly record struct CompiledCustomIconMatch(
	CustomIconSourceKind SourceKind,
	IconNameEnum BuiltInIcon,
	Brush? CustomBrush,
	string ExternalIconPath,
	int ExternalIconIndex
);

/// <summary>
/// 预编译无锁自定义图标规则匹配引擎，可在列表/缩略图/目录树/标签页热路径零分配高速复用。
/// </summary>
public sealed class CompiledCustomIconRuleEngine {
	private readonly record struct CompiledRule(
		SearchTargetKind TargetKind,
		bool MatchFullPath,
		FileQueryMatcher Matcher,
		CompiledCustomIconMatch MatchResult
	);

	public static CompiledCustomIconRuleEngine Empty { get; } = new([]);

	private readonly CompiledRule[] rules;

	public bool HasActiveRules => rules.Length > 0;

	public int ActiveRuleCount => rules.Length;

	private CompiledCustomIconRuleEngine(CompiledRule[] rules) {
		this.rules = rules;
	}

	public static CompiledCustomIconRuleEngine Compile(IReadOnlyList<CustomIconRuleModel>? sourceRules) {
		if (sourceRules is null || sourceRules.Count == 0) {
			return Empty;
		}

		List<CompiledRule> list = new(sourceRules.Count);
		for (int i = 0; i < sourceRules.Count; i++) {
			CustomIconRuleModel? rule = sourceRules[i];
			if (rule is null || !rule.IsEnabled || string.IsNullOrWhiteSpace(rule.Expression)) {
				continue;
			}
			if (rule.SourceKind == CustomIconSourceKind.ExternalFile && string.IsNullOrWhiteSpace(rule.ExternalIconPath)) {
				continue;
			}

			FileQueryMatcher matcher = new(
				rule.Expression,
				useRegex: rule.UseRegex,
				caseSensitive: rule.CaseSensitive,
				matchAllWhenEmpty: false
			);
			if (!matcher.HasEffectiveCriteria) {
				continue;
			}

			bool matchFullPath = rule.Expression.IndexOf('\\') >= 0 || rule.Expression.IndexOf('/') >= 0;
			Brush? frozenBrush = TryParseFrozenBrush(rule.IconColorHex);
			CompiledCustomIconMatch result = new(
				SourceKind: rule.SourceKind,
				BuiltInIcon: rule.BuiltInIcon,
				CustomBrush: frozenBrush,
				ExternalIconPath: rule.ExternalIconPath.Trim(),
				ExternalIconIndex: Math.Max(0, rule.ExternalIconIndex)
			);
			list.Add(new CompiledRule(rule.TargetKind, matchFullPath, matcher, result));
		}

		return list.Count == 0 ? Empty : new CompiledCustomIconRuleEngine(list.ToArray());
	}

	public bool TryMatch(
		ReadOnlySpan<char> nameSpan,
		ReadOnlySpan<char> fullPathSpan,
		bool isDirectory,
		out CompiledCustomIconMatch match
	) {
		if (rules.Length == 0 || (nameSpan.IsEmpty && fullPathSpan.IsEmpty)) {
			match = default;
			return false;
		}

		for (int i = 0; i < rules.Length; i++) {
			ref readonly CompiledRule r = ref rules[i];
			if (isDirectory && r.TargetKind == SearchTargetKind.FilesOnly) {
				continue;
			}
			if (!isDirectory && r.TargetKind == SearchTargetKind.DirectoriesOnly) {
				continue;
			}

			ReadOnlySpan<char> target = r.MatchFullPath && !fullPathSpan.IsEmpty ? fullPathSpan : nameSpan;
			if (!target.IsEmpty && r.Matcher.IsMatch(target)) {
				match = r.MatchResult;
				return true;
			}
		}

		match = default;
		return false;
	}

	public static Brush? TryParseFrozenBrush(string? hex) {
		if (string.IsNullOrWhiteSpace(hex)) {
			return null;
		}
		try {
			object? parsed = ColorConverter.ConvertFromString(hex.Trim());
			if (parsed is Color color) {
				SolidColorBrush brush = new(color);
				brush.Freeze();
				return brush;
			}
		} catch {
		}
		return null;
	}
}
