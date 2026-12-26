using DevExpress.Mvvm;
using SimpleFileExplorer.Framework.Interfaces;
using RW.Base.WPF.Extensions;
using System;
using System.Diagnostics;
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

	private T? model;

	/// <inheritdoc/>
	public abstract string FilePath { get; }

	/// <inheritdoc/>
	public T Model {
		get => model ??= GetDefaultModel();
		protected set => model = value ?? GetDefaultModel();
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
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			LoadSettingsException(ex);
		}
	}

	/// <inheritdoc/>
	public virtual async Task LoadSettingsAsync() {
		await Task.Run(LoadSettings);
	}

	/// <inheritdoc/>
	public virtual void SaveSettings() {
		try {
			string? dir = Path.GetDirectoryName(FilePath);
			if (!string.IsNullOrEmpty(dir)) {
				_ = Directory.CreateDirectory(dir);
			}
			string json = JsonSerializer.Serialize(Model, DefaultJsonOptions);
			File.WriteAllText(FilePath, json);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			SaveSettingsException(ex);
		}
	}

	/// <inheritdoc/>
	public virtual async Task SaveSettingsAsync() {
		await Task.Run(SaveSettings);
	}

	protected virtual void LoadSettingsException(Exception exception) {
		DebugLog.LogHandledException(exception, "LoadSettings");
	}

	protected virtual void SaveSettingsException(Exception exception) {
		DebugLog.LogHandledException(exception, "SaveSettings");
	}
}
