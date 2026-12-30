using RW.Common.Models;
using RW.Common.WPF.Helpers;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;

namespace SimpleFileExplorer.Framework.Configs;

/// <summary>
/// 应用程序元数据与生命周期状态管理器（原生无框架基类实现，全局唯一）。
/// </summary>
public sealed class AppManagerEx {
	public static AppManagerEx Instance { get; } = new();

	private IReadOnlyList<string> startupArgs = [];

	public Guid SessionID { get; }

	public DateTime AppStartTime { get; }

	public bool IsShuttingDown { get; set; }

	public bool IsAppInitialized { get; set; }

	public FileVersionInfo? FileVersionInfo { get; }

	public Version AssemblyVersion { get; }

	public string FullProductString { get; }

	public VersionStruct AppVersion { get; }

	public string AppFullVersion { get; }

	public string Author => AppConfig.CompanyName;

	public string AppName => AppConfig.AppName;

	public string AppFullName => $"{Author}.{AppName}";

	public string BuildMode => AppConfig.BuildMode;

	public bool IsRelease => AppConfig.IsRelease;

	public IReadOnlyList<string> StartupArgs => startupArgs;

	private AppManagerEx() {
		SessionID = Guid.NewGuid();
		AppStartTime = DateTime.Now;

		Assembly currentAssembly = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
		string exePath = Environment.ProcessPath ?? string.Empty;
		if (string.IsNullOrWhiteSpace(exePath) && !string.IsNullOrWhiteSpace(currentAssembly.Location)) {
			exePath = currentAssembly.Location;
		}

		FileVersionInfo? fvi = null;
		if (!string.IsNullOrWhiteSpace(exePath)) {
			try {
				fvi = FileVersionInfo.GetVersionInfo(exePath);
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}

		FileVersionInfo = fvi;
		AssemblyVersion = currentAssembly.GetName().Version ?? new Version(0, 0, 0, 0);

		string? asmInfoVer = currentAssembly
			.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
		FullProductString = !string.IsNullOrWhiteSpace(asmInfoVer)
			? asmInfoVer
			: !string.IsNullOrWhiteSpace(fvi?.ProductVersion)
				? fvi.ProductVersion
				: AssemblyVersion.ToString();

		AppVersion = fvi is not null
			? VersionStruct.FromFileVersionInfo(fvi)
			: new VersionStruct(
				AssemblyVersion.Major,
				AssemblyVersion.Minor,
				AssemblyVersion.Build >= 0 ? AssemblyVersion.Build : 0,
				AssemblyVersion.Revision >= 0 ? AssemblyVersion.Revision : 0
			);

		AppFullVersion = string.Join(" - ", BuildFullVersionSegments());
	}

	public void SetStartupArgs(IReadOnlyList<string>? args) {
		startupArgs = args is null || args.Count == 0 ? [] : [.. args];
	}

	public string GetDebugInfo() {
		return string.Join(Environment.NewLine, [
			$"{FileVersionInfo}",
			$"Session: {SessionID}",
			$"StartTime: {AppStartTime}",
			$"AppName: {AppName}",
			$"BuildMode: {BuildMode}",
			$"IsRelease: {IsRelease}",
			$"FullProductString: {FullProductString}",
		]);
	}

	private IEnumerable<string> BuildFullVersionSegments() {
		yield return AppVersion.FullVersion;
		yield return BuildMode;
		switch (SystemHelper.TryGetIsAdministrator) {
			case null:
				yield return "UAC Unknown";
				break;
			case true:
				yield return "Administrator";
				break;
			case false:
				break;
		}
	}
}
