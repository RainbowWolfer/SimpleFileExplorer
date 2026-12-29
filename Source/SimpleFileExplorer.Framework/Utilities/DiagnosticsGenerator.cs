using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Controls;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Framework.Services;
using Newtonsoft.Json;
using RW.Base.WPF.Extensions;
using RW.Base.WPF.Interfaces;
using RW.Base.WPF.Models;
using RW.Common.WPF.Helpers;
using RW.Common.WPF.Utilities;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.Utilities;

/// <summary> 诊断信息生成类，用于生成应用程序的诊断信息压缩包 </summary>
public class DiagnosticsGenerator(IApplication application) {
	public int MaxLogDays => Math.Max(1, AppSettingsService.Instance.Model.LogRetentionDays);

	public async Task GenerateDiagnostics(string zipFilePath, bool revealInExplorer = true) {
		Stopwatch stopwatch = Stopwatch.StartNew();

		try {
			AppLogger.Info(AppLogCategory.Lifecycle, $"开始导出诊断压缩包 -> \"{zipFilePath}\" (保留窗口={MaxLogDays} 天)");
			_ = AppLogService.Instance.Flush(2000);

			await Task.Run(() => {
				Dictionary<string, PathConfig> folders = new() {
					[FolderConfig.DataFolder] = new PathConfig(IgnoreDateCutOff: true),
					[FolderConfig.LoggingFolder] = new PathConfig(),
					[FolderConfig.DebugFolder] = new PathConfig(),
				};

				CreateDiagnosticsZip(zipFilePath, stopwatch, folders);

				if (revealInExplorer) {
					_ = zipFilePath.ShowInExplorerWithMessage();
				}
			});

			AppLogger.Info(AppLogCategory.Lifecycle, $"诊断压缩包导出成功: \"{zipFilePath}\" ({stopwatch.Elapsed.TotalMilliseconds:F1} ms)");
		} catch (Exception ex) {
			AppLogger.Error(AppLogCategory.Lifecycle, "GenerateDiagnostics", ex, $"导出诊断包失败: {zipFilePath}");
			_ = DispatcherHelper.AppDispatcher.BeginInvoke(() => {
				try {
					_ = ThemedMessageBox.Show(
						$"生成诊断信息发生错误\n{ex.Message}",
						AppConfig.AppDisplayName,
						System.Windows.MessageBoxButton.OK,
						System.Windows.MessageBoxImage.Error
					);
				} catch (Exception uiEx) {
					Debug.WriteLine(uiEx);
					NativeMessageBoxService.Error("生成诊断信息发生错误", ex);
				}
			});
		} finally {
			stopwatch.Stop();
			Debug.WriteLine(stopwatch.ElapsedMilliseconds);
		}

	}

	private void CreateDiagnosticsZip(
		string zipPath,
		Stopwatch stopwatch,
		Dictionary<string, PathConfig> folders
	) {
		// 确保目标文件不存在
		if (File.Exists(zipPath)) {
			File.Delete(zipPath);
		}

		using FileStream zipToOpen = new(zipPath, FileMode.CreateNew);
		using ZipArchive archive = new(zipToOpen, ZipArchiveMode.Create);

		DateTime cutoff = DateTime.Now.AddDays(-Math.Abs(MaxLogDays));

		foreach (KeyValuePair<string, PathConfig> folder in folders) {
			string path = folder.Key;
			PathConfig config = folder.Value;

			if (!Directory.Exists(path)) {
				continue;
			}

			foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)) {
				try {
					if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) {
						continue;
					}
					if (!config.IgnoreDateCutOff) {
						DateTime lastWrite = File.GetLastWriteTime(file);
						if (lastWrite < cutoff) {
							continue;
						}
					}

					string? parentFolder = Path.GetDirectoryName(path);
					string? parentParentFolder = parentFolder is not null ? Path.GetDirectoryName(parentFolder) : null;
					string baseRoot = parentParentFolder ?? parentFolder ?? path;

					// 保持相对路径
					string relativePath = Path.GetRelativePath(baseRoot, file);
					string entryName = relativePath.Replace('\\', '/'); // Zip 内部统一用 /

					ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);

					using Stream entryStream = entry.Open();
					using FileStream fileStream = new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); // 允许并发读写或删除

					fileStream.CopyTo(entryStream);
				} catch (Exception ex) {
					AppLogger.Error(AppLogCategory.Lifecycle, "CreateDiagnosticsZip", ex, $"打包文件失败: {file}");
				}
			}
		}

		AppDiagnosticsModel model = AppDiagnosticsModel.Create(application, stopwatch.ElapsedMilliseconds);

		string json = JsonConvert.SerializeObject(model, Formatting.Indented);

		ZipArchiveEntry jsonEntry = archive.CreateEntry("AppDiagnostics.json");
		using StreamWriter writer = new(jsonEntry.Open());
		writer.Write(json);
	}

	private record class PathConfig(bool IgnoreDateCutOff = false);
}