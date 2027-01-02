using FlyleafLib;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Strings;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Services;

/// <summary>
/// 惰性初始化的 Flyleaf / FFmpeg 媒体播放引擎（仅在首次预览音视频文件时于后台线程启动，零阻塞 UI 线程与程序冷启动）。
/// </summary>
internal static class FlyleafMediaEngine {
	private static readonly object Gate = new();
	private static bool initialized;
	private static bool available;

	public static bool IsInitialized {
		get {
			lock (Gate) {
				return initialized;
			}
		}
	}

	public static bool IsAvailable {
		get {
			lock (Gate) {
				return available;
			}
		}
	}

	public static string? LastError {
		get {
			lock (Gate) {
				return field;
			}
		}

		private set;
	}

	public static Task<bool> EnsureStartedAsync() {
		lock (Gate) {
			if (initialized) {
				return Task.FromResult(available);
			}
		}
		return Task.Run(EnsureStarted);
	}

	public static bool EnsureStarted() {
		lock (Gate) {
			if (initialized) {
				return available;
			}

			initialized = true;
			string ffmpegDir = Path.Combine(AppContext.BaseDirectory, "FFmpeg");
			if (!Directory.Exists(ffmpegDir)) {
				available = false;
				LastError = AppStrings.PreviewPane_FfmpegMissing;
				return false;
			}

			Stopwatch sw = Stopwatch.StartNew();
			try {
				EngineConfig config = new() {
#if DEBUG
					LogOutput = ":debug",
					LogLevel = LogLevel.Debug,
					FFmpegLogLevel = Flyleaf.FFmpeg.LogLevel.Warning,
#else
					LogOutput = string.Empty,
					LogLevel = LogLevel.Quiet,
					FFmpegLogLevel = Flyleaf.FFmpeg.LogLevel.Quiet,
#endif
					PluginsPath = ":Plugins",
					FFmpegPath = ":FFmpeg",
					UIRefresh = false,
				};
				Engine.Start(config);
				available = Engine.Config is not null;
				LastError = available ? null : AppStrings.PreviewPane_MediaConfigInitFailed;
				AppLogger.Info(
					AppLogCategory.Preview,
					$"Flyleaf/FFmpeg media engine initialized: Available={available}, elapsed={sw.Elapsed.TotalMilliseconds:F1} ms"
				);
				return available;
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				available = false;
				LastError = LocalizationManager.FormatText(AppStrings.PreviewPane_MediaInitFailedFormat, ex.Message);
				AppLogger.Warn(AppLogCategory.Preview, $"Flyleaf/FFmpeg media engine initialization failed ({sw.Elapsed.TotalMilliseconds:F1} ms)", ex);
				return false;
			}
		}
	}
}
