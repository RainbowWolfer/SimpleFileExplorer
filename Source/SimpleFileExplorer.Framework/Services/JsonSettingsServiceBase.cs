using SimpleFileExplorer.Framework.Mvvm;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.Interfaces;
using SimpleFileExplorer.Framework.Logging;
using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.Services;

public abstract class JsonSettingsServiceBase<T> : BindableBase, ISettingsServiceBase<T> {
	private static readonly JsonSerializerOptions DefaultJsonOptions = new() {
		WriteIndented = true,
		PropertyNameCaseInsensitive = true,
		Converters = { new JsonStringEnumConverter() },
	};

	/// <inheritdoc/>
	public abstract string FilePath { get; }

	/// <inheritdoc/>
	public T Model {
		get => field ??= GetDefaultModel();
		protected set => field = value ?? GetDefaultModel();
	}

	protected JsonSettingsServiceBase() {
	}

	/// <inheritdoc/>
	public abstract T GetDefaultModel();

	/// <inheritdoc/>
	public virtual void LoadSettings() {
		if (!File.Exists(FilePath)) {
			return;
		}
		try {
			string json = File.ReadAllText(FilePath);
			T? loaded = JsonSerializer.Deserialize<T>(json, DefaultJsonOptions);
			Model = loaded ?? GetDefaultModel();
			AppLogger.Trace(AppLogCategory.Lifecycle, $"Loaded config file: \"{Path.GetFileName(FilePath)}\" ({json.Length} chars)");
		} catch (Exception ex) {
			LoadSettingsException(ex);
		}
	}

	/// <inheritdoc/>
	public virtual async Task LoadSettingsAsync() => await Task.Run(LoadSettings);

	/// <inheritdoc/>
	public virtual void SaveSettings() {
		try {
			string? dir = Path.GetDirectoryName(FilePath);
			if (!string.IsNullOrEmpty(dir)) {
				_ = Directory.CreateDirectory(dir);
			}
			string json = JsonSerializer.Serialize(Model, DefaultJsonOptions);
			File.WriteAllText(FilePath, json);
			AppLogger.Trace(AppLogCategory.Lifecycle, $"Saved config file: \"{Path.GetFileName(FilePath)}\" ({json.Length} chars)");
		} catch (Exception ex) {
			SaveSettingsException(ex);
		}
	}

	/// <inheritdoc/>
	public virtual async Task SaveSettingsAsync() => await Task.Run(SaveSettings);

	protected virtual void LoadSettingsException(Exception exception) => AppLogger.Error(AppLogCategory.Lifecycle, "LoadSettings", exception, $"Failed to load config file: {FilePath}");

	protected virtual void SaveSettingsException(Exception exception) => AppLogger.Error(AppLogCategory.Lifecycle, "SaveSettings", exception, $"Failed to save config file: {FilePath}");
}
