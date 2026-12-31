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
	public static string ExeFolder => AppDomain.CurrentDomain.BaseDirectory;
	public static DirectoryInfo ExeFolderInfo { get; } = new DirectoryInfo(ExeFolder);


	public static string ExePropertiesFolder => Path.Combine(ExeFolder, "Properties");
	public static string ExeAppConfigFile => Path.Combine(ExePropertiesFolder, "AppConfig.json");

	/// <summary> AppData/Local </summary>
	public static string LocalFolder => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

	/// <summary> AppData/Local/CompanyName/AppName（CompanyName 为公司名字符串，AppName 为代码软件名） </summary>
	public static string LocalAppFolder => GetFolderPath(Path.Combine(LocalFolder, $"{AppConfig.CompanyName}", $"{AppConfig.AppName}"));

	/// <summary> 日志目录 </summary>
	[Initialize] public static string LoggingFolder => GetFolderPath(Path.Combine(LocalAppFolder, "Logs"));
	/// <summary> 数据目录 </summary>
	[Initialize] public static string DataFolder => GetFolderPath(Path.Combine(LocalAppFolder, "Data"));
	/// <summary> 调试目录 </summary>
	[Initialize] public static string DebugFolder => GetFolderPath(Path.Combine(LocalAppFolder, "Debug"));
	/// <summary> 默认集中式缩略图磁盘缓存目录 </summary>
	public static string DefaultThumbnailCacheFolder => GetFolderPath(Path.Combine(LocalAppFolder, "ThumbnailCache"));
	/// <summary> 用户自定义新建文件与目录骨架模板目录 </summary>
	[Initialize] public static string TemplatesFolder => GetFolderPath(Path.Combine(LocalAppFolder, "Templates"));
	/// <summary> 用户级插件目录（LocalAppData） </summary>
	[Initialize] public static string PluginsFolder => GetFolderPath(Path.Combine(LocalAppFolder, "Plugins"));
	/// <summary> 便携版应用同级插件目录 </summary>
	public static string PortablePluginsFolder => Path.Combine(ExeFolder, "Plugins");
	/// <summary> 插件私有数据根目录 </summary>
	[Initialize] public static string PluginDataRootFolder => GetFolderPath(Path.Combine(LocalAppFolder, "PluginData"));


	public static string AppSettingsFilePath => Path.Combine(DataFolder, "AppSettings.json");
	public static string AppProfilesFilePath => Path.Combine(DataFolder, "AppProfiles.json");
	public static string QuickAccessFilePath => Path.Combine(DataFolder, "QuickAccess.json");
	public static string FolderSizeCacheFilePath => Path.Combine(DataFolder, "FolderSizeCache.json");
	public static string FolderSelectionMemoryFilePath => Path.Combine(DataFolder, "FolderSelectionMemory.json");
	public static string RecentVisitedLocationsFilePath => Path.Combine(DataFolder, "RecentVisitedLocations.json");
	public static string RecentOpenedFilesFilePath => Path.Combine(DataFolder, "RecentOpenedFiles.json");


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