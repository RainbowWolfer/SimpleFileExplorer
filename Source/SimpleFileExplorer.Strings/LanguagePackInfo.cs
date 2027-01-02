namespace SimpleFileExplorer.Strings;

/// <summary>
/// 本地 JSON 语言包元数据描述（用于设置页自动枚举所有内置与用户自定义语言包）。
/// </summary>
public sealed record LanguagePackInfo(
	string Code,
	string NativeName,
	string EnglishName,
	string Culture,
	string Fallback,
	string Author,
	string Version,
	string? FilePath,
	bool IsBuiltIn,
	int TranslatedCount,
	int TotalBaselineCount
) {
	public string DisplayLabel => string.IsNullOrWhiteSpace(EnglishName)
		|| string.Equals(NativeName, EnglishName, System.StringComparison.OrdinalIgnoreCase)
			? NativeName
			: $"{NativeName} ({EnglishName})";
}
