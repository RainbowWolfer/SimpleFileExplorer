using RW.Common.Attributes;
using RW.Common.Helpers;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;

namespace SimpleFileExplorer.Framework.Configs;

public static class FolderConfig {
	/// <summary> 软件 exe 路径 </summary>
	public static string ExeFolder => field ??= AppDomain.CurrentDomain.BaseDirectory;
	public static DirectoryInfo ExeFolderInfo { get; } = new DirectoryInfo(ExeFolder);


	public static string ExePropertiesFolder => field ??= Path.Combine(ExeFolder, "Properties");
	public static string ExeAppConfigFile => field ??= Path.Combine(ExePropertiesFolder, "AppConfig.json");

	private static string? localAppFolder;
	private static string? loggingFolder;
	private static string? dataFolder;
	private static string? debugFolder;
	private static string? defaultThumbnailCacheFolder;
	private static string? templatesFolder;
	private static string? pluginsFolder;
	private static string? pluginDataRootFolder;
	private static string? appSettingsFilePath;
	private static string? appProfilesFilePath;
	private static string? quickAccessFilePath;
	private static string? folderSizeCacheFilePath;
	private static string? folderSelectionMemoryFilePath;
	private static string? recentVisitedLocationsFilePath;
	private static string? recentOpenedFilesFilePath;

	/// <summary> AppData/Local </summary>
	public static string LocalFolder => field ??= Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

	/// <summary> AppData/Local/CompanyName/AppName（CompanyName 为公司名字符串，AppName 为代码软件名） </summary>
	public static string LocalAppFolder => localAppFolder ??= GetFolderPath(Path.Combine(LocalFolder, $"{AppConfig.CompanyName}", $"{AppConfig.AppName}"));

	/// <summary> 日志目录 </summary>
	[Initialize] public static string LoggingFolder => loggingFolder ??= GetFolderPath(Path.Combine(LocalAppFolder, "Logs"));
	/// <summary> 数据目录 </summary>
	[Initialize] public static string DataFolder => dataFolder ??= GetFolderPath(Path.Combine(LocalAppFolder, "Data"));
	/// <summary> 调试目录 </summary>
	[Initialize] public static string DebugFolder => debugFolder ??= GetFolderPath(Path.Combine(LocalAppFolder, "Debug"));
	/// <summary> 默认集中式缩略图磁盘缓存目录 </summary>
	public static string DefaultThumbnailCacheFolder => defaultThumbnailCacheFolder ??= GetFolderPath(Path.Combine(LocalAppFolder, "ThumbnailCache"));
	/// <summary> 用户自定义新建文件与目录骨架模板目录 </summary>
	[Initialize] public static string TemplatesFolder => templatesFolder ??= GetFolderPath(Path.Combine(LocalAppFolder, "Templates"));
	/// <summary> 用户级插件目录（LocalAppData） </summary>
	[Initialize] public static string PluginsFolder => pluginsFolder ??= GetFolderPath(Path.Combine(LocalAppFolder, "Plugins"));
	/// <summary> 便携版应用同级插件目录 </summary>
	public static string PortablePluginsFolder => field ??= Path.Combine(ExeFolder, "Plugins");
	/// <summary> 插件私有数据根目录 </summary>
	[Initialize] public static string PluginDataRootFolder => pluginDataRootFolder ??= GetFolderPath(Path.Combine(LocalAppFolder, "PluginData"));


	public static string AppSettingsFilePath => appSettingsFilePath ??= Path.Combine(DataFolder, "AppSettings.json");
	public static string AppProfilesFilePath => appProfilesFilePath ??= Path.Combine(DataFolder, "AppProfiles.json");
	public static string QuickAccessFilePath => quickAccessFilePath ??= Path.Combine(DataFolder, "QuickAccess.json");
	public static string FolderSizeCacheFilePath => folderSizeCacheFilePath ??= Path.Combine(DataFolder, "FolderSizeCache.json");
	public static string FolderSelectionMemoryFilePath => folderSelectionMemoryFilePath ??= Path.Combine(DataFolder, "FolderSelectionMemory.json");
	public static string RecentVisitedLocationsFilePath => recentVisitedLocationsFilePath ??= Path.Combine(DataFolder, "RecentVisitedLocations.json");
	public static string RecentOpenedFilesFilePath => recentOpenedFilesFilePath ??= Path.Combine(DataFolder, "RecentOpenedFiles.json");

	public static void OverrideLocalAppFolderForTesting(string testLocalAppFolder) {
		localAppFolder = GetFolderPath(testLocalAppFolder);
		loggingFolder = null;
		dataFolder = null;
		debugFolder = null;
		defaultThumbnailCacheFolder = null;
		templatesFolder = null;
		pluginsFolder = null;
		pluginDataRootFolder = null;
		appSettingsFilePath = null;
		appProfilesFilePath = null;
		quickAccessFilePath = null;
		folderSizeCacheFilePath = null;
		folderSelectionMemoryFilePath = null;
		recentVisitedLocationsFilePath = null;
		recentOpenedFilesFilePath = null;
	}


	private static string GetFolderPath(string path) {
		try {
			_ = Directory.CreateDirectory(path);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		return path;
	}

	public static void Initialize() {
		IEnumerable<PropertyInfo> initializeProperties = typeof(FolderConfig).GetPropertiesWithAttribute<InitializeAttribute>();

		foreach (PropertyInfo item in initializeProperties) {
			if (item.GetValue(null) is string str) {
				_ = Directory.CreateDirectory(str);
			}
		}

		Debug.WriteLine(ExeFolder);
		Debug.WriteLine(LocalAppFolder);
	}

}