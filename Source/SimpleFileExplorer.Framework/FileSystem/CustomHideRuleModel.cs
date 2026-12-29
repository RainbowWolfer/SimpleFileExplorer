using System;
using System.Collections.Generic;

namespace SimpleFileExplorer.Framework.FileSystem;

/// <summary>
/// 用户可自由配置的列表自定义隐藏规则（支持多组通配符 <c>* ? ;</c> 或正则表达式，按文件/文件夹范围过滤）。
/// </summary>
public sealed class CustomHideRuleModel {
	public bool IsEnabled { get; set; } = true;

	public string Name { get; set; } = string.Empty;

	public string Expression { get; set; } = string.Empty;

	public SearchTargetKind TargetKind { get; set; } = SearchTargetKind.All;

	public bool UseRegex { get; set; }

	public bool CaseSensitive { get; set; }

	public CustomHideRuleModel Clone() {
		return new CustomHideRuleModel {
			IsEnabled = IsEnabled,
			Name = Name,
			Expression = Expression,
			TargetKind = TargetKind,
			UseRegex = UseRegex,
			CaseSensitive = CaseSensitive,
		};
	}

	public void NormalizeInPlace() {
		Name = (Name ?? string.Empty).Trim();
		Expression = (Expression ?? string.Empty).Trim();
		if (!Enum.IsDefined(TargetKind)) {
			TargetKind = SearchTargetKind.All;
		}
		if (Name.Length == 0 && Expression.Length > 0) {
			Name = Expression.Length > 32 ? Expression[..32] : Expression;
		}
	}

	public static List<CustomHideRuleModel> CreateDefaultRules() {
		return [
			new CustomHideRuleModel {
				IsEnabled = true,
				Name = "临时与备份锁文件",
				Expression = "~$*;*.tmp;*.bak;*.swp",
				TargetKind = SearchTargetKind.FilesOnly,
			},
			new CustomHideRuleModel {
				IsEnabled = true,
				Name = "系统缩略图与桌面配置",
				Expression = "Thumbs.db;desktop.ini;.DS_Store",
				TargetKind = SearchTargetKind.FilesOnly,
			},
			new CustomHideRuleModel {
				IsEnabled = true,
				Name = "构建产物与包依赖目录",
				Expression = "bin;obj;.vs;.git;.idea;node_modules;__pycache__;.pytest_cache;.mypy_cache;TestResults;packages;.next;.nuxt;.turbo;.gradle;coverage;target",
				TargetKind = SearchTargetKind.DirectoriesOnly,
			},
			new CustomHideRuleModel {
				IsEnabled = true,
				Name = "IDE 用户状态缓存",
				Expression = "*.csproj.user;*.vbproj.user;*.fsproj.user;*.vcxproj.user;*.suo;*.pyc",
				TargetKind = SearchTargetKind.FilesOnly,
			},
		];
	}
}

/// <summary>
/// 预编译无锁自定义隐藏规则匹配快照，可在 UI 线程与后台展开视图线程零分配高速并发复用。
/// </summary>
public sealed class CompiledCustomHideFilter {
	private readonly record struct CompiledRule(SearchTargetKind TargetKind, FileQueryMatcher Matcher);

	public static CompiledCustomHideFilter Empty { get; } = new([]);

	private readonly CompiledRule[] rules;

	public bool HasActiveRules => rules.Length > 0;

	public int ActiveRuleCount => rules.Length;

	private CompiledCustomHideFilter(CompiledRule[] rules) {
		this.rules = rules;
	}

	public static CompiledCustomHideFilter Compile(IReadOnlyList<CustomHideRuleModel>? sourceRules) {
		if (sourceRules is null || sourceRules.Count == 0) {
			return Empty;
		}

		List<CompiledRule> list = new(sourceRules.Count);
		for (int i = 0; i < sourceRules.Count; i++) {
			CustomHideRuleModel? rule = sourceRules[i];
			if (rule is null || !rule.IsEnabled || string.IsNullOrWhiteSpace(rule.Expression)) {
				continue;
			}
			FileQueryMatcher matcher = new(
				rule.Expression,
				useRegex: rule.UseRegex,
				caseSensitive: rule.CaseSensitive,
				matchAllWhenEmpty: false
			);
			if (matcher.HasEffectiveCriteria) {
				list.Add(new CompiledRule(rule.TargetKind, matcher));
			}
		}

		return list.Count == 0 ? Empty : new CompiledCustomHideFilter(list.ToArray());
	}

	public bool ShouldHide(in FileEntry entry) {
		if (rules.Length == 0 || entry.Kind == FileEntryKind.Drive || string.IsNullOrEmpty(entry.Name)) {
			return false;
		}
		return ShouldHide(entry.Name.AsSpan(), entry.IsDirectoryLike);
	}

	public bool ShouldHide(ReadOnlySpan<char> nameSpan, bool isDirectory) {
		if (rules.Length == 0 || nameSpan.IsEmpty) {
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
			if (r.Matcher.IsMatch(nameSpan)) {
				return true;
			}
		}

		return false;
	}
}
