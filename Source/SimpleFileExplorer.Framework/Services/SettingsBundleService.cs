using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.Logging;
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimpleFileExplorer.Framework.Services;

public sealed class SettingsExportBundle {
	public const int CurrentSchemaVersion = 1;

	public int SchemaVersion { get; set; } = CurrentSchemaVersion;

	public string AppName { get; set; } = AppConfig.AppName;

	public string AppVersion { get; set; } = string.Empty;

	public DateTime ExportedAtUtc { get; set; } = DateTime.UtcNow;

	public AppSettingsModel? Settings { get; set; }

	public QuickAccessConfigModel? QuickAccess { get; set; }
}

public sealed record SettingsImportSummary(
	int ColorFilterRuleCount,
	int CustomIconRuleCount,
	int CustomHideRuleCount,
	int FolderViewRuleCount,
	int QuickAccessItemCount,
	int SavedWorkspaceCount
);

/// <summary>
/// 配置与个人规则一键导出 / 导入服务（覆盖全部偏好、颜色/图标/隐藏/视图规则、快捷键、快捷工具、工作区快照与快速访问）。
/// </summary>
public static class SettingsBundleService {
	private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

	private static readonly JsonSerializerOptions BundleJsonOptions = new() {
		WriteIndented = true,
		PropertyNameCaseInsensitive = true,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		Converters = { new JsonStringEnumConverter() },
	};

	public static SettingsExportBundle CreateCurrentBundle() => new() {
		SchemaVersion = SettingsExportBundle.CurrentSchemaVersion,
		AppName = AppConfig.AppName,
		AppVersion = AppManagerEx.Instance.FullProductString,
		ExportedAtUtc = DateTime.UtcNow,
		Settings = AppSettingsService.Instance.Model,
		QuickAccess = QuickAccessService.Instance.Model,
	};

	public static string SerializeBundle(SettingsExportBundle bundle) => JsonSerializer.Serialize(bundle, BundleJsonOptions);

	public static bool TryParseBundle(string json, out SettingsExportBundle? bundle, out string? errorMessage) {
		bundle = null;
		errorMessage = null;
		if (string.IsNullOrWhiteSpace(json)) {
			errorMessage = "配置文件为空。";
			return false;
		}

		try {
			SettingsExportBundle? parsed = JsonSerializer.Deserialize<SettingsExportBundle>(json, BundleJsonOptions);
			if (parsed is null) {
				errorMessage = "无法解析配置文件内容。";
				return false;
			}
			if (!string.IsNullOrWhiteSpace(parsed.AppName)
				&& !string.Equals(parsed.AppName, AppConfig.AppName, StringComparison.OrdinalIgnoreCase)) {
				errorMessage = $"该文件属于其他应用 ({parsed.AppName})，无法导入。";
				return false;
			}
			if (parsed.SchemaVersion <= 0 || parsed.SchemaVersion > SettingsExportBundle.CurrentSchemaVersion) {
				errorMessage = $"不支持的配置备份版本 (v{parsed.SchemaVersion})。";
				return false;
			}
			if (parsed.Settings is null) {
				errorMessage = "备份文件缺少核心配置节点 (Settings)。";
				return false;
			}

			bundle = parsed;
			return true;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			errorMessage = $"JSON 格式错误: {ex.Message}";
			return false;
		}
	}

	public static bool ExportToFile(string filePath, out string? errorMessage) {
		errorMessage = null;
		try {
			string? dir = Path.GetDirectoryName(filePath);
			if (!string.IsNullOrEmpty(dir)) {
				_ = Directory.CreateDirectory(dir);
			}
			SettingsExportBundle bundle = CreateCurrentBundle();
			string json = SerializeBundle(bundle);
			File.WriteAllText(filePath, json, Utf8NoBom);
			AppLogger.Info(AppLogCategory.Lifecycle, $"Exported settings backup: \"{filePath}\" ({json.Length:N0} chars)");
			return true;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			AppLogger.Error(AppLogCategory.Lifecycle, "ExportSettingsBundle", ex, $"Failed to export settings backup: {filePath}");
			errorMessage = ex.Message;
			return false;
		}
	}

	public static bool ImportFromFile(string filePath, out SettingsImportSummary? summary, out string? errorMessage) {
		summary = null;
		errorMessage = null;
		try {
			if (!File.Exists(filePath)) {
				errorMessage = "指定的配置备份文件不存在。";
				return false;
			}

			string json = File.ReadAllText(filePath, Encoding.UTF8);
			if (!TryParseBundle(json, out SettingsExportBundle? bundle, out errorMessage) || bundle?.Settings is null) {
				return false;
			}

			AppSettingsService.Instance.ReplaceModelAndSave(bundle.Settings);
			if (bundle.QuickAccess is not null) {
				QuickAccessService.Instance.ReplaceAllItems(bundle.QuickAccess);
			}

			AppSettingsModel applied = AppSettingsService.Instance.Model;
			FileNameColorFilterService.Instance.InvalidateCompiledRules();
			ThemeManager.Instance.SetTheme(applied.Theme);
			KeyboardShortcutService.Instance.ReloadFromSettings();

			summary = new SettingsImportSummary(
				ColorFilterRuleCount: applied.ColorFilterRules.Count,
				CustomIconRuleCount: applied.CustomIconRules.Count,
				CustomHideRuleCount: applied.CustomHideRules.Count,
				FolderViewRuleCount: applied.FolderViewRules.Count,
				QuickAccessItemCount: QuickAccessService.Instance.GetItems().Count,
				SavedWorkspaceCount: applied.SavedTabWorkspaces.Count
			);

			AppLogger.Info(AppLogCategory.Lifecycle, $"Imported settings backup: \"{filePath}\"");
			return true;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			AppLogger.Error(AppLogCategory.Lifecycle, "ImportSettingsBundle", ex, $"Failed to import settings backup: {filePath}");
			errorMessage = ex.Message;
			return false;
		}
	}
}
