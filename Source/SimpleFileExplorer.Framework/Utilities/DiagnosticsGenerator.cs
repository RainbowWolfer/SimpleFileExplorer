using RW.Common.WPF.Helpers;
using RW.Common.WPF.Utilities;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Controls;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.NetworkInformation;
using System.Numerics;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.Utilities;

/// <summary> 诊断信息快照模型（使用 System.Text.Json 序列化）。 </summary>
public sealed class AppDiagnosticsSnapshot {
	public required string AppName { get; init; }
	public required string Version { get; init; }
	public required string BuildMode { get; init; }
	public required string FullProductString { get; init; }

	public required DateTime AppStartTime { get; init; }
	public required DateTime RecordTime { get; init; }
	public required long ElapsedMilliseconds { get; init; }
	public required long StopWatchElapsedMilliseconds { get; init; }

	public required string SystemDescription { get; init; }
	public required string OperatingSystem { get; init; }
	public required string DotNetFramework { get; init; }
	public required bool Is64BitOperatingSystem { get; init; }
	public required string OSArchitecture { get; init; }
	public required int ProcessorCount { get; init; }

	public required string[] AppArgs { get; init; }
	public required int ProcessId { get; init; }
	public required bool Is64BitProcess { get; init; }
	public required string ProcessArchitecture { get; init; }
	public required int ThreadCount { get; init; }
	public required int HandleCount { get; init; }
	public required string CpuTime { get; init; }
	public required long WorkingSet { get; init; }

	public required long GCMemoryAllocated { get; init; }
	public required long GCHeapSize { get; init; }
	public required long GCFragmentedBytes { get; init; }
	public required bool IsServerGC { get; init; }
	public required bool IsHardwareAccelerated { get; init; }

	public required bool IsAdmin { get; init; }
	public required bool NetworkAvailable { get; init; }

	public required string CurrentDirectory { get; init; }
	public required string AppDataDirectory { get; init; }
	public required string[] CommandLineArgs { get; init; }
	public required string[] LoadedAssemblies { get; init; }

	public static AppDiagnosticsSnapshot Create(long stopWatchElapsedMilliseconds) {
		using Process process = Process.GetCurrentProcess();
		GCMemoryInfo gcInfo = GC.GetGCMemoryInfo();
		AppManagerEx appManager = AppManagerEx.Instance;

		return new AppDiagnosticsSnapshot {
			AppName = appManager.AppName,
			Version = appManager.AppVersion.FullVersion,
			BuildMode = appManager.BuildMode,
			FullProductString = appManager.FullProductString,

			AppStartTime = appManager.AppStartTime,
			RecordTime = DateTime.Now,
			ElapsedMilliseconds = Environment.TickCount64,
			StopWatchElapsedMilliseconds = stopWatchElapsedMilliseconds,

			SystemDescription = RuntimeInformation.OSDescription,
			OperatingSystem = Environment.OSVersion.VersionString,
			DotNetFramework = RuntimeInformation.FrameworkDescription,
			Is64BitOperatingSystem = Environment.Is64BitOperatingSystem,
			OSArchitecture = RuntimeInformation.OSArchitecture.ToString(),
			ProcessorCount = Environment.ProcessorCount,

			AppArgs = [.. appManager.StartupArgs],
			ProcessId = process.Id,
			Is64BitProcess = Environment.Is64BitProcess,
			ProcessArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
			ThreadCount = process.Threads.Count,
			HandleCount = process.HandleCount,
			CpuTime = process.TotalProcessorTime.ToString(),
			WorkingSet = Environment.WorkingSet,

			GCMemoryAllocated = GC.GetTotalMemory(forceFullCollection: false),
			GCHeapSize = gcInfo.HeapSizeBytes,
			GCFragmentedBytes = gcInfo.FragmentedBytes,
			IsServerGC = GCSettings.IsServerGC,
			IsHardwareAccelerated = Vector.IsHardwareAccelerated,

			IsAdmin = SystemHelper.IsAdministrator,
			NetworkAvailable = NetworkInterface.GetIsNetworkAvailable(),

			CurrentDirectory = Environment.CurrentDirectory,
			AppDataDirectory = FolderConfig.LocalAppFolder,
			CommandLineArgs = Environment.GetCommandLineArgs(),
			LoadedAssemblies = [.. AppDomain.CurrentDomain.GetAssemblies()
				.Where(static a => !a.IsDynamic)
				.Select(static a => $"{a.GetName().Name}, v{a.GetName().Version}, {TryGetAssemblyLocation(a)}")],
		};
	}

	[UnconditionalSuppressMessage("SingleFile", "IL3000:Avoid accessing Assembly file path when publishing as a single file", Justification = "Diagnostic snapshot handles empty Location gracefully in single-file mode.")]
	private static string TryGetAssemblyLocation(Assembly assembly) {
		try {
			string location = assembly.Location;
			return string.IsNullOrEmpty(location) ? "(bundled)" : location;
		} catch (Exception ex) {
			return ex.Message;
		}
	}
}

/// <summary> 诊断信息生成类，用于生成应用程序的诊断信息压缩包。 </summary>
public sealed class DiagnosticsGenerator {
	private static readonly JsonSerializerOptions DiagnosticsJsonOptions = new() {
		WriteIndented = true,
	};

	private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

	public int MaxLogDays => Math.Max(1, AppSettingsService.Instance.Model.LogRetentionDays);

	public async Task GenerateDiagnostics(string zipFilePath, bool revealInExplorer = true) {
		Stopwatch stopwatch = Stopwatch.StartNew();

		try {
			AppLogger.Info(AppLogCategory.Lifecycle, $"Exporting diagnostics bundle -> \"{zipFilePath}\" (retention={MaxLogDays}d)");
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

			AppLogger.Info(AppLogCategory.Lifecycle, $"Exported diagnostics bundle: \"{zipFilePath}\" ({stopwatch.Elapsed.TotalMilliseconds:F1} ms)");
		} catch (Exception ex) {
			AppLogger.Error(AppLogCategory.Lifecycle, "GenerateDiagnostics", ex, $"Failed to export diagnostics bundle: {zipFilePath}");
			_ = DispatcherHelper.AppDispatcher.BeginInvoke(() => {
				try {
					_ = ThemedMessageBox.Show(
						$"{AppStrings.Diagnostics_GenerateErrorTitle}\n{ex.Message}",
						AppConfig.AppDisplayName,
						System.Windows.MessageBoxButton.OK,
						System.Windows.MessageBoxImage.Error
					);
				} catch (Exception uiEx) {
					Debug.WriteLine(uiEx);
					NativeMessageBoxService.Error(AppStrings.Diagnostics_GenerateErrorTitle, ex);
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

					string relativePath = Path.GetRelativePath(baseRoot, file);
					string entryName = relativePath.Replace('\\', '/');

					ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);

					using Stream entryStream = entry.Open();
					using FileStream fileStream = new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

					fileStream.CopyTo(entryStream);
				} catch (Exception ex) {
					AppLogger.Error(AppLogCategory.Lifecycle, "CreateDiagnosticsZip", ex, $"Failed to pack file into diagnostics archive: {file}");
				}
			}
		}

		AppDiagnosticsSnapshot snapshot = AppDiagnosticsSnapshot.Create(stopwatch.ElapsedMilliseconds);
		string json = JsonSerializer.Serialize(snapshot, DiagnosticsJsonOptions);

		ZipArchiveEntry jsonEntry = archive.CreateEntry("AppDiagnostics.json");
		using StreamWriter writer = new(jsonEntry.Open(), Utf8NoBom);
		writer.Write(json);
	}

	private sealed record PathConfig(bool IgnoreDateCutOff = false);
}
