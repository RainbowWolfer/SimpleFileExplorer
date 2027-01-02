using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace SimpleFileExplorer.Tests;

[Collection("NonParallelLocalization")]
public sealed class LocalizationTests : IDisposable {
	private static readonly Regex PlaceholderRegex = new(@"(?<!\{)\{(\d+)(?:[^}]*)\}(?!\})", RegexOptions.Compiled);
	private readonly string tempDir;

	public LocalizationTests() {
		tempDir = Path.Combine(Path.GetTempPath(), $"sfe-loc-test-{Guid.NewGuid():N}");
		_ = Directory.CreateDirectory(tempDir);
		LocalizationManager.Initialize(appBaseDirectory: null, userDataDirectory: null, configuredLanguageCode: LocalizationManager.DefaultLanguageCode);
	}

	public void Dispose() {
		LocalizationManager.Initialize(appBaseDirectory: null, userDataDirectory: null, configuredLanguageCode: LocalizationManager.DefaultLanguageCode);
		try {
			if (Directory.Exists(tempDir)) {
				Directory.Delete(tempDir, recursive: true);
			}
		} catch {
			// Best-effort temp cleanup.
		}
	}

	[Fact]
	public void BuiltInLanguagePacks_HaveIdenticalKeysAndPlaceholders() {
		string langDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, LocalizationManager.LanguagesFolderName);
		Assert.True(Directory.Exists(langDir), $"Expected Languages folder at {langDir}");

		string enPath = Path.Combine(langDir, "en.json");
		string zhPath = Path.Combine(langDir, "zh-Hans.json");
		Assert.True(File.Exists(enPath));
		Assert.True(File.Exists(zhPath));

		Dictionary<string, string> enMap = ReadStringTable(enPath);
		Dictionary<string, string> zhMap = ReadStringTable(zhPath);

		Assert.NotEmpty(enMap);
		Assert.Equal(enMap.Count, zhMap.Count);

		foreach (KeyValuePair<string, string> kv in enMap) {
			Assert.True(zhMap.TryGetValue(kv.Key, out string? zhVal), $"zh-Hans.json is missing key '{kv.Key}'");
			Assert.False(string.IsNullOrWhiteSpace(kv.Value), $"en.json has empty value for '{kv.Key}'");
			Assert.False(string.IsNullOrWhiteSpace(zhVal), $"zh-Hans.json has empty value for '{kv.Key}'");

			int[] enPlaceholders = ExtractPlaceholders(kv.Value);
			int[] zhPlaceholders = ExtractPlaceholders(zhVal!);
			Assert.Equal(enPlaceholders, zhPlaceholders);
		}
	}

	[Fact]
	public void DefaultLanguage_IsEnglish_AndSwitchesToChineseCleanly() {
		AppSettingsModel defaults = AppSettingsModel.CreateWithDefaults();
		Assert.Equal("en", defaults.Language);

		LocalizationManager.Initialize(AppDomain.CurrentDomain.BaseDirectory, tempDir, "en");
		Assert.Equal("en", LocalizationManager.ActiveLanguageCode);
		Assert.Equal("This PC", AppStrings.Location_ThisPc);
		Assert.Equal("Dark", AppTheme.Dark.GetEnumDisplay());
		Assert.Equal("This PC", ExplorerLocation.ThisPc.DisplayName);
		Assert.Equal("this-pc://", ExplorerLocation.ThisPc.CanonicalAddress);

		LocalizationManager.Initialize(AppDomain.CurrentDomain.BaseDirectory, tempDir, "zh-Hans");
		Assert.Equal("zh-Hans", LocalizationManager.ActiveLanguageCode);
		Assert.Equal("此电脑", AppStrings.Location_ThisPc);
		Assert.Equal("深色", AppTheme.Dark.GetEnumDisplay());
		Assert.Equal("此电脑", ExplorerLocation.ThisPc.DisplayName);
		Assert.Equal("this-pc://", ExplorerLocation.ThisPc.CanonicalAddress);
	}

	[Fact]
	public void CustomExternalJsonPack_IsDiscovered_AndFallsBackToEnglishForMissingKeys() {
		string userLangDir = Path.Combine(tempDir, LocalizationManager.LanguagesFolderName);
		_ = Directory.CreateDirectory(userLangDir);

		string jaJson = """
			{
				// Community Japanese pack with partial translation and trailing comma
				"$meta": {
					"code": "ja",
					"nativeName": "日本語",
					"englishName": "Japanese",
					"culture": "ja-JP",
					"fallback": "en",
				},
				"strings": {
					"OK": "はい",
					"Location_ThisPc": "PC",
				},
			}
			""";
		File.WriteAllText(Path.Combine(userLangDir, "ja.json"), jaJson);
		File.WriteAllText(Path.Combine(userLangDir, "broken.json"), "{ invalid json !!!");

		IReadOnlyList<LanguagePackInfo> packs = LocalizationManager.DiscoverAvailableLanguages(AppDomain.CurrentDomain.BaseDirectory, tempDir);
		Assert.Contains(packs, p => p.Code == "ja" && p.NativeName == "日本語");

		LocalizationManager.Initialize(AppDomain.CurrentDomain.BaseDirectory, tempDir, "ja");
		Assert.Equal("ja", LocalizationManager.ActiveLanguageCode);
		Assert.Equal("はい", AppStrings.OK);
		Assert.Equal("PC", AppStrings.Location_ThisPc);
		// Missing key falls back cleanly to English baseline
		Assert.Equal("Cancel", AppStrings.Cancel);
		// Broken JSON emits a warning without crashing startup
		Assert.Contains(LocalizationManager.LoadWarnings, w => w.Contains("broken.json", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void SystemLanguageAndCliOverride_ResolveExpectedPacks() {
		Assert.Equal("en", LocalizationManager.ExtractLanguageOverrideFromArgs(["--isolated-verify", "--lang=en"]));
		Assert.Equal("zh-Hans", LocalizationManager.ExtractLanguageOverrideFromArgs(["--lang", "zh-Hans", @"C:\Temp"]));
		Assert.Null(LocalizationManager.ExtractLanguageOverrideFromArgs([@"C:\Temp"]));

		LocalizationManager.Initialize(
			AppDomain.CurrentDomain.BaseDirectory,
			tempDir,
			configuredLanguageCode: "system",
			systemCultureOverride: CultureInfo.GetCultureInfo("zh-CN")
		);
		Assert.Equal("zh-Hans", LocalizationManager.ActiveLanguageCode);

		LocalizationManager.Initialize(
			AppDomain.CurrentDomain.BaseDirectory,
			tempDir,
			configuredLanguageCode: "system",
			systemCultureOverride: CultureInfo.GetCultureInfo("de-DE")
		);
		Assert.Equal("en", LocalizationManager.ActiveLanguageCode);

		// CLI override takes precedence over configured language
		LocalizationManager.Initialize(
			AppDomain.CurrentDomain.BaseDirectory,
			tempDir,
			configuredLanguageCode: "zh-Hans",
			cliOverrideCode: "en"
		);
		Assert.Equal("en", LocalizationManager.ActiveLanguageCode);
	}

	[Fact]
	public void FormatHelper_SurvivesMalformedThirdPartyPlaceholder() {
		string userLangDir = Path.Combine(tempDir, LocalizationManager.LanguagesFolderName);
		_ = Directory.CreateDirectory(userLangDir);

		string badFormatJson = """
			{
				"$meta": { "code": "test-badfmt", "nativeName": "Test", "culture": "en-US" },
				"strings": {
					"Location_SearchFormat": "Bad {0} {5}"
				}
			}
			""";
		File.WriteAllText(Path.Combine(userLangDir, "test-badfmt.json"), badFormatJson);

		LocalizationManager.Initialize(AppDomain.CurrentDomain.BaseDirectory, tempDir, "test-badfmt");
		string formatted = LocalizationManager.Format(nameof(AppStrings.Location_SearchFormat), "Search: {0}", "hello");
		Assert.Equal("Search: hello", formatted);

		Assert.Equal("Bad {0} {5}", LocalizationManager.FormatText("Bad {0} {5}", "only-one"));
		Assert.Equal("Broken {unclosed", LocalizationManager.FormatText("Broken {unclosed", "arg"));
		Assert.Equal("Hello World", LocalizationManager.FormatText("Hello {0}", "World"));
	}

	[Fact]
	public void DynamicDescriptorsAndDialogChoices_FollowRuntimeLanguageSwitch() {
		LocalizationManager.Initialize(AppDomain.CurrentDomain.BaseDirectory, tempDir, "en");
		ShortcutActionDefinition? enShortcut = KeyboardShortcutService.GetDefinition(ShortcutActionIds.ToolsOpenSettings);
		Assert.NotNull(enShortcut);
		string enShortcutTitle = enShortcut!.Title;
		string enCtxTitle = ContextMenuItemKeys.AllDescriptors[0].DisplayTitle;
		string enPlacement = SimpleFileExplorer.Views.Dialogs.ContextMenuItemPlacementViewModel.PlacementChoices[0].Label;

		LocalizationManager.Initialize(AppDomain.CurrentDomain.BaseDirectory, tempDir, "zh-Hans");
		ShortcutActionDefinition? zhShortcut = KeyboardShortcutService.GetDefinition(ShortcutActionIds.ToolsOpenSettings);
		Assert.NotNull(zhShortcut);
		string zhShortcutTitle = zhShortcut!.Title;
		string zhCtxTitle = ContextMenuItemKeys.AllDescriptors[0].DisplayTitle;
		string zhPlacement = SimpleFileExplorer.Views.Dialogs.ContextMenuItemPlacementViewModel.PlacementChoices[0].Label;

		Assert.NotEqual(enShortcutTitle, zhShortcutTitle);
		Assert.NotEqual(enCtxTitle, zhCtxTitle);
		Assert.NotEqual(enPlacement, zhPlacement);
		Assert.Equal("Top Level", enPlacement);
		Assert.Equal("一级显示", zhPlacement);
	}

	private static Dictionary<string, string> ReadStringTable(string filePath) {
		using FileStream fs = File.OpenRead(filePath);
		using JsonDocument doc = JsonDocument.Parse(fs);
		Dictionary<string, string> map = new(StringComparer.Ordinal);
		foreach (JsonProperty prop in doc.RootElement.GetProperty("strings").EnumerateObject()) {
			map[prop.Name] = prop.Value.GetString() ?? string.Empty;
		}
		return map;
	}

	private static int[] ExtractPlaceholders(string template) {
		HashSet<int> indices = [];
		foreach (Match m in PlaceholderRegex.Matches(template)) {
			_ = indices.Add(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
		}
		return [.. indices.OrderBy(static x => x)];
	}
}
