using FlyleafLib;
using System;
using System.Diagnostics;
using System.IO;

namespace SimpleFileExplorer.Services;

/// <summary>
/// 惰性初始化的 Flyleaf / FFmpeg 媒体播放引擎（仅在首次预览音视频文件时启动，不影响程序冷启动速度）。
/// </summary>
internal static class FlyleafMediaEngine {
	private static readonly object Gate = new();
	private static bool initialized;
	private static bool available;
	private static string? lastError;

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
				return lastError;
			}
		}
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
				lastError = "未找到 FFmpeg 运行库目录，请使用外部播放器打开";
				return false;
			}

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
				lastError = available ? null : "媒体引擎配置初始化失败，请使用外部播放器打开";
				return available;
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				available = false;
				lastError = $"媒体引擎初始化失败：{ex.Message}";
				return false;
			}
		}
	}
}
