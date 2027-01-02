using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.PluginSdk;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;

namespace SimpleFileExplorer.Framework.Services;

public enum PluginTrackKind : byte {
	Lightweight = 0,
	CoreSdk = 1,
}

public enum PluginRuntimeState : byte {
	Disabled = 0,
	SafeModeSkipped = 1,
	StandbyLazy = 2,
	Active = 3,
	Faulted = 4,
}

public sealed class PluginActivationManifestModel {
	[JsonPropertyName("extensions")]
	public string[]? Extensions { get; set; }

	[JsonPropertyName("schemes")]
	public string[]? Schemes { get; set; }

	[JsonPropertyName("eagerUi")]
	public bool EagerUi { get; set; }
}

public sealed class PluginScriptCommandManifest {
	[JsonPropertyName("id")]
	public string Id { get; set; } = string.Empty;

	[JsonPropertyName("title")]
	public string Title { get; set; } = string.Empty;

	[JsonPropertyName("executable")]
	public string Executable { get; set; } = string.Empty;

	[JsonPropertyName("arguments")]
	public string Arguments { get; set; } = string.Empty;

	[JsonPropertyName("workingDirectory")]
	public string? WorkingDirectory { get; set; }

	[JsonPropertyName("placement")]
	public string[]? Placement { get; set; }

	[JsonPropertyName("extensions")]
	public string[]? Extensions { get; set; }

	[JsonPropertyName("minSelection")]
	public int MinSelection { get; set; }

	[JsonPropertyName("maxSelection")]
	public int MaxSelection { get; set; } = 64;

	[JsonPropertyName("showWindow")]
	public bool ShowWindow { get; set; }

	[JsonPropertyName("refreshAfterExit")]
	public bool RefreshAfterExit { get; set; }
}

public sealed class PluginManifestModel {
	[JsonPropertyName("id")]
	public string Id { get; set; } = string.Empty;

	[JsonPropertyName("name")]
	public string Name { get; set; } = string.Empty;

	[JsonPropertyName("version")]
	public string Version { get; set; } = "1.0.0";

	[JsonPropertyName("author")]
	public string Author { get; set; } = string.Empty;

	[JsonPropertyName("description")]
	public string Description { get; set; } = string.Empty;

	[JsonPropertyName("minAppVersion")]
	public string? MinAppVersion { get; set; }

	[JsonPropertyName("entryAssembly")]
	public string? EntryAssembly { get; set; }

	[JsonPropertyName("entryType")]
	public string? EntryType { get; set; }

	[JsonPropertyName("activation")]
	public PluginActivationManifestModel? Activation { get; set; }

	[JsonPropertyName("grammars")]
	public string[]? Grammars { get; set; }

	[JsonPropertyName("themes")]
	public string[]? Themes { get; set; }

	[JsonPropertyName("commands")]
	public PluginScriptCommandManifest[]? Commands { get; set; }
}

public sealed class PluginThemeDefinitionDto {
	[JsonPropertyName("id")]
	public string Id { get; set; } = string.Empty;

	[JsonPropertyName("name")]
	public string Name { get; set; } = string.Empty;

	[JsonPropertyName("dark")]
	public Dictionary<string, string>? Dark { get; set; }

	[JsonPropertyName("light")]
	public Dictionary<string, string>? Light { get; set; }
}

public sealed record PluginThemeContribution(
	string ThemeId,
	string DisplayName,
	string OwnerPluginId,
	IReadOnlyDictionary<string, Color> DarkOverrides,
	IReadOnlyDictionary<string, Color> LightOverrides
);

public sealed record PluginDescriptor(
	string Id,
	string Name,
	string Version,
	string Author,
	string Description,
	string PluginDirectory,
	PluginTrackKind TrackKind,
	PluginRuntimeState State,
	int ConsecutiveFailures,
	string? LastErrorMessage,
	IReadOnlyList<string> CapabilityLabels,
	IReadOnlyList<string> ContributedThemeIds
);

public sealed record PluginMenuCommandDescriptor(
	string PluginId,
	string CommandId,
	string Title,
	PluginCommandPlacement Placement,
	Func<PluginCommandContext, Task> ExecuteAsync
);

public sealed record PluginDockPanelDescriptor(
	string PluginId,
	string PanelId,
	string Title,
	Func<UIElement> CreateViewOnUiThread,
	Action<string?, IReadOnlyList<string>> NotifyContextChanged
);

public sealed record PluginTabViewDescriptor(
	string PluginId,
	string TabTypeId,
	string Title,
	bool ShowInToolsMenu,
	Func<string, string, UIElement> CreateViewOnUiThread
);

public interface IPluginHostUiBridge {
	string? GetActiveDirectoryPath();

	IReadOnlyList<string> GetSelectedPaths();

	void NavigateTo(string pathOrUri, bool openInNewTab);

	void RefreshActiveTab();

	void ShowStatusMessage(string message);
}

public interface IPluginManagerService : IDisposable {
	bool IsSafeMode { get; }

	bool IsPluginSystemEnabled { get; }

	event Action? PluginsChanged;

	event Action? DockPanelsChanged;

	event Action? ColumnValuesUpdated;

	void AttachUiBridge(IPluginHostUiBridge? bridge);

	void InitializeOnStartup(IReadOnlyList<string>? startupArgs, IEnumerable<string>? extraScanRoots = null);

	void ActivateEagerUiPlugins();

	IReadOnlyList<PluginDescriptor> GetPlugins();

	IReadOnlyList<PluginThemeContribution> GetContributedThemes();

	void ApplySelectedPluginTheme(string? themeId);

	void SetPluginSystemEnabled(bool enabled);

	void SetPluginEnabled(string pluginId, bool enabled);

	void RetryOrReloadPlugin(string pluginId);

	void ReloadAllPlugins();

	string ScaffoldSamplePlugin(string? targetRootOverride = null);

	Task<FilePreviewSnapshot?> TryBuildPluginPreviewAsync(FileEntry entry, CancellationToken cancellationToken = default);

	bool HasThumbnailPluginForExtension(string? extension);

	Task<PluginThumbnailResult?> TryDecodePluginThumbnailAsync(string fullPath, string? extension, int targetPixelEdge, CancellationToken cancellationToken = default);

	bool IsDeclaredPluginScheme(string? scheme);

	IFileSystemProvider? TryResolveLazyVfsProvider(string scheme);

	bool HasActiveColumnPlugin { get; }

	string ActiveColumnHeaderTitle { get; }

	string? QueryOrQueueColumnValue(in FileEntry entry, out bool isPending);

	IReadOnlyList<PluginDockPanelDescriptor> GetDockPanels();

	IReadOnlyList<PluginTabViewDescriptor> GetTabViews();

	string? GetTabViewTitle(string tabTypeId);

	UIElement? TryCreateTabView(string tabTypeId, string path, string query, out string title, out string? errorMessage);

	IReadOnlyList<PluginMenuCommandDescriptor> GetCommandsForPlacement(PluginCommandPlacement placement, PluginCommandContext context);

	void NotifyWorkspaceContextChanged(string? activeDirectoryPath, IReadOnlyList<string> selectedPaths);

	void NotifyPluginUiFault(string pluginId, string stage, Exception ex);

	void RegisterInMemoryPluginForTesting(PluginManifestModel manifest, Func<ISfePlugin> factory);

	void ResetForTesting();
}

/// <summary>
/// 双轨插件体系核心托管服务（M27）：
/// - 轻量免编译层：直接扫描 Plugins/&lt;id&gt;/plugin.json，加载 JSON 语法高亮表、深浅色主题覆盖与外部脚本命令；
/// - 核心强类型层：基于可回收 AssemblyLoadContext 与零文件锁流式加载，按后缀/协议/eagerUi 懒激活；
/// - 安全护栏：--safe-mode 纯净跳过、调用异常隔离与连续 3 次失败自动熔断卸载。
/// </summary>
public sealed class PluginManagerService : IPluginManagerService {
	public const int MaxConsecutiveFailures = 3;
	private const int DefaultAsyncTimeoutMs = 8000;
	private const int VfsAsyncTimeoutMs = 15000;
	private const int MaxColumnCacheEntries = 2048;

	private static readonly FrozenSet<string> ProtectedBuiltInSchemes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		ExplorerLocation.SchemeThisPc,
		ExplorerLocation.SchemeQuickAccess,
		ExplorerLocation.SchemeLocal,
		ExplorerLocation.SchemeSearch,
		ExplorerLocation.SchemeArchive,
		ExplorerLocation.SchemeRecycleBin,
		ExplorerLocation.SchemeGit,
		ExplorerLocation.SchemePlugin,
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private static readonly JsonSerializerOptions ManifestJsonOptions = new() {
		PropertyNameCaseInsensitive = true,
		ReadCommentHandling = JsonCommentHandling.Skip,
		AllowTrailingCommas = true,
	};

	public static PluginManagerService Instance { get; } = new();

	private readonly object syncRoot = new();
	private readonly List<PluginRecord> records = [];
	private readonly List<string> configuredExtraScanRoots = [];
	private readonly ConcurrentDictionary<string, CachedColumnEntry> columnCache = new(StringComparer.OrdinalIgnoreCase);
	private readonly ConcurrentDictionary<string, byte> columnInFlight = new(StringComparer.OrdinalIgnoreCase);
	private readonly List<IPluginHostUiBridge> uiBridges = [];

	private bool themeHooked;
	private int columnNotifyScheduled;

	public bool IsSafeMode { get; private set; }

	public bool IsPluginSystemEnabled => AppSettingsService.Instance.Model.EnablePluginSystem;

	public event Action? PluginsChanged;

	public event Action? DockPanelsChanged;

	public event Action? ColumnValuesUpdated;

	private PluginManagerService() {
	}

	public static bool ContainsSafeModeArgument(IReadOnlyList<string>? args) {
		if (args is null || args.Count == 0) {
			return false;
		}
		foreach (string raw in args) {
			if (string.Equals(raw?.Trim(), "--safe-mode", StringComparison.OrdinalIgnoreCase)) {
				return true;
			}
		}
		return false;
	}

	public void AttachUiBridge(IPluginHostUiBridge? bridge) {
		if (bridge is null) {
			return;
		}
		lock (syncRoot) {
			uiBridges.RemoveAll(b => ReferenceEquals(b, bridge));
			uiBridges.Insert(0, bridge);
		}
	}

	private IPluginHostUiBridge? GetPrimaryBridge() {
		lock (syncRoot) {
			return uiBridges.Count > 0 ? uiBridges[0] : null;
		}
	}

	public void InitializeOnStartup(IReadOnlyList<string>? startupArgs, IEnumerable<string>? extraScanRoots = null) {
		EnsureThemeHook();
		IsSafeMode = ContainsSafeModeArgument(startupArgs);

		lock (syncRoot) {
			UnloadAllRecordsLocked();
			configuredExtraScanRoots.Clear();
			if (extraScanRoots is not null) {
				foreach (string root in extraScanRoots) {
					if (!string.IsNullOrWhiteSpace(root)) {
						configuredExtraScanRoots.Add(root);
					}
				}
			}
			DiscoverAndRegisterAllLocked(useDefaultFolders: extraScanRoots is null);
		}

		ReapplyActivePluginTheme();
		RaiseChangedEvents(includeDockPanels: true);
	}

	public void ActivateEagerUiPlugins() {
		if (IsSafeMode || !IsPluginSystemEnabled) {
			return;
		}

		List<PluginRecord> toActivate = [];
		lock (syncRoot) {
			foreach (PluginRecord rec in records) {
				if (rec.TrackKind == PluginTrackKind.CoreSdk
					&& rec.State == PluginRuntimeState.StandbyLazy
					&& rec.Manifest.Activation?.EagerUi == true) {
					toActivate.Add(rec);
				}
			}
		}

		foreach (PluginRecord rec in toActivate) {
			_ = EnsureCorePluginActivated(rec);
		}
	}

	private void EnsureThemeHook() {
		if (themeHooked) {
			return;
		}
		themeHooked = true;
		ThemeManager.Instance.ThemeChanged += OnHostThemeChanged;
	}

	private void OnHostThemeChanged() {
		bool isDark = ThemeManager.Instance.IsDark;
		List<PluginHostContext> contexts = [];
		lock (syncRoot) {
			foreach (PluginRecord rec in records) {
				if (rec.HostContext is not null) {
					contexts.Add(rec.HostContext);
				}
			}
		}
		foreach (PluginHostContext ctx in contexts) {
			try {
				ctx.RaiseThemeChanged(isDark);
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				NotifyPluginUiFault(ctx.PluginId, "ThemeChanged", ex);
			}
		}
	}

	private void DiscoverAndRegisterAllLocked(bool useDefaultFolders) {
		List<string> scanRoots = [];
		if (useDefaultFolders) {
			if (Directory.Exists(FolderConfig.PortablePluginsFolder)) {
				scanRoots.Add(FolderConfig.PortablePluginsFolder);
			}
			if (Directory.Exists(FolderConfig.PluginsFolder)) {
				scanRoots.Add(FolderConfig.PluginsFolder);
			}
		}
		scanRoots.AddRange(configuredExtraScanRoots);

		HashSet<string> disabledSet = new(
			AppSettingsService.Instance.Model.DisabledPluginIds ?? [],
			StringComparer.OrdinalIgnoreCase
		);

		Dictionary<string, PluginRecord> dedupById = new(StringComparer.OrdinalIgnoreCase);

		foreach (string root in scanRoots) {
			if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) {
				continue;
			}
			string[] subDirs;
			try {
				subDirs = Directory.GetDirectories(root);
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				continue;
			}
			Array.Sort(subDirs, StringComparer.OrdinalIgnoreCase);

			foreach (string subDir in subDirs) {
				string manifestPath = Path.Combine(subDir, "plugin.json");
				if (!File.Exists(manifestPath)) {
					continue;
				}
				PluginRecord rec = LoadManifestRecord(subDir, manifestPath);
				if (dedupById.TryGetValue(rec.Id, out PluginRecord? prev)) {
					// 后扫描目录（用户 LocalAppFolder\Plugins）覆盖同 ID 便携目录
					records.Remove(prev);
				}
				dedupById[rec.Id] = rec;
				records.Add(rec);
			}
		}

		bool masterEnabled = IsPluginSystemEnabled;
		foreach (PluginRecord rec in records) {
			if (rec.State == PluginRuntimeState.Faulted) {
				continue;
			}
			if (IsSafeMode) {
				rec.State = PluginRuntimeState.SafeModeSkipped;
				continue;
			}
			if (!masterEnabled || disabledSet.Contains(rec.Id)) {
				rec.State = PluginRuntimeState.Disabled;
				continue;
			}
			ActivateLightweightContributionsLocked(rec);
			if (rec.State != PluginRuntimeState.Faulted) {
				rec.State = rec.TrackKind == PluginTrackKind.CoreSdk
					? PluginRuntimeState.StandbyLazy
					: PluginRuntimeState.Active;
			}
		}
	}

	private static PluginRecord LoadManifestRecord(string pluginDir, string manifestPath) {
		string fallbackId = Path.GetFileName(pluginDir);
		try {
			string rawJson = File.ReadAllText(manifestPath, Encoding.UTF8);
			PluginManifestModel? manifest = JsonSerializer.Deserialize<PluginManifestModel>(rawJson, ManifestJsonOptions);
			if (manifest is null) {
				return CreateFaultedRecord(fallbackId, pluginDir, "plugin.json deserialized to null");
			}
			string id = (manifest.Id ?? string.Empty).Trim();
			if (!IsValidPluginId(id)) {
				return CreateFaultedRecord(fallbackId, pluginDir, $"Invalid plugin ID: {manifest.Id}");
			}
			manifest.Id = id;
			manifest.Name = string.IsNullOrWhiteSpace(manifest.Name) ? id : manifest.Name.Trim();
			manifest.Version = string.IsNullOrWhiteSpace(manifest.Version) ? "1.0.0" : manifest.Version.Trim();
			manifest.Author = (manifest.Author ?? string.Empty).Trim();
			manifest.Description = (manifest.Description ?? string.Empty).Trim();

			PluginTrackKind track = !string.IsNullOrWhiteSpace(manifest.EntryAssembly)
				? PluginTrackKind.CoreSdk
				: PluginTrackKind.Lightweight;

			PluginRecord rec = new(id, pluginDir, manifest, track);
			IndexDeclaredActivationAndLabels(rec);
			return rec;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return CreateFaultedRecord(fallbackId, pluginDir, $"Failed to parse manifest: {ex.Message}");
		}
	}

	private static PluginRecord CreateFaultedRecord(string id, string pluginDir, string errorMessage) {
		PluginManifestModel manifest = new() {
			Id = id,
			Name = id,
			Version = "?",
			Description = errorMessage,
		};
		return new PluginRecord(id, pluginDir, manifest, PluginTrackKind.Lightweight) {
			State = PluginRuntimeState.Faulted,
			ConsecutiveFailures = MaxConsecutiveFailures,
			LastErrorMessage = errorMessage,
		};
	}

	private static bool IsValidPluginId(string id) {
		if (string.IsNullOrWhiteSpace(id) || id.Length > 96) {
			return false;
		}
		if (id.Contains("..", StringComparison.Ordinal) || id.Contains('/') || id.Contains('\\')) {
			return false;
		}
		foreach (char c in id) {
			if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')) {
				return false;
			}
		}
		return true;
	}

	private static void IndexDeclaredActivationAndLabels(PluginRecord rec) {
		rec.DeclaredExtensions.Clear();
		rec.DeclaredSchemes.Clear();
		if (rec.Manifest.Activation?.Extensions is { Length: > 0 } exts) {
			foreach (string raw in exts) {
				string norm = NormalizeExtension(raw);
				if (norm.Length > 1) {
					rec.DeclaredExtensions.Add(norm);
				}
			}
		}
		if (rec.Manifest.Activation?.Schemes is { Length: > 0 } schemes) {
			foreach (string raw in schemes) {
				string norm = (raw ?? string.Empty).Trim().ToLowerInvariant();
				if (norm.Length > 0 && !ProtectedBuiltInSchemes.Contains(norm)) {
					rec.DeclaredSchemes.Add(norm);
				}
			}
		}
	}

	private static string NormalizeExtension(string? raw) {
		if (string.IsNullOrWhiteSpace(raw)) {
			return string.Empty;
		}
		string trimmed = raw.Trim().ToLowerInvariant();
		return trimmed.StartsWith('.') ? trimmed : "." + trimmed;
	}

	private static string? ResolveSafeChildPath(string pluginDir, string relativePath) {
		if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath)) {
			return null;
		}
		string fullRoot = Path.GetFullPath(pluginDir);
		string candidate = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
		if (!candidate.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) {
			return null;
		}
		return candidate;
	}

	private void ActivateLightweightContributionsLocked(PluginRecord rec) {
		rec.RegisteredGrammarIds.Clear();
		rec.ContributedThemes.Clear();
		rec.LightweightCommands.Clear();

		try {
			// 1. JSON 语法定义（对接 M25 SyntaxHighlightingEngine）
			if (rec.Manifest.Grammars is { Length: > 0 } grammarPaths) {
				foreach (string rel in grammarPaths) {
					string? full = ResolveSafeChildPath(rec.PluginDirectory, rel);
					if (full is null || !File.Exists(full)) {
						throw new FileNotFoundException($"Grammar file not found: {rel}");
					}
					string json = File.ReadAllText(full, Encoding.UTF8);
					SyntaxGrammarDefinition def = SyntaxHighlightingEngine.Instance.RegisterCustomGrammarFromJson(json);
					rec.RegisteredGrammarIds.Add(def.Id);
				}
			}

			// 2. 深浅色主题色板（仅接受 Brush.* 与 Color.* 安全键名）
			if (rec.Manifest.Themes is { Length: > 0 } themePaths) {
				foreach (string rel in themePaths) {
					string? full = ResolveSafeChildPath(rec.PluginDirectory, rel);
					if (full is null || !File.Exists(full)) {
						throw new FileNotFoundException($"Theme file not found: {rel}");
					}
					string json = File.ReadAllText(full, Encoding.UTF8);
					PluginThemeDefinitionDto? dto = JsonSerializer.Deserialize<PluginThemeDefinitionDto>(json, ManifestJsonOptions);
					if (dto is null || string.IsNullOrWhiteSpace(dto.Id)) {
						throw new InvalidDataException($"Theme JSON is missing 'id' field: {rel}");
					}
					Dictionary<string, Color> darkMap = ParseSafeThemeColors(dto.Dark);
					Dictionary<string, Color> lightMap = ParseSafeThemeColors(dto.Light);
					string themeId = $"{rec.Id}:{dto.Id.Trim()}";
					string displayName = string.IsNullOrWhiteSpace(dto.Name) ? dto.Id.Trim() : dto.Name.Trim();
					rec.ContributedThemes.Add(new PluginThemeContribution(themeId, displayName, rec.Id, darkMap, lightMap));
				}
			}

			// 3. 轻量外部脚本命令
			if (rec.Manifest.Commands is { Length: > 0 } commands) {
				foreach (PluginScriptCommandManifest cmd in commands) {
					if (string.IsNullOrWhiteSpace(cmd.Id) || string.IsNullOrWhiteSpace(cmd.Title) || string.IsNullOrWhiteSpace(cmd.Executable)) {
						continue;
					}
					PluginCommandPlacement placement = ParsePlacementFlags(cmd.Placement);
					if (placement == PluginCommandPlacement.None) {
						placement = PluginCommandPlacement.ContextMenuItems | PluginCommandPlacement.ToolsMenu;
					}
					HashSet<string> allowedExts = new(StringComparer.OrdinalIgnoreCase);
					if (cmd.Extensions is { Length: > 0 }) {
						foreach (string rawExt in cmd.Extensions) {
							string norm = NormalizeExtension(rawExt);
							if (norm.Length > 1) {
								_ = allowedExts.Add(norm);
							}
						}
					}
					rec.LightweightCommands.Add(new RegisteredScriptCommand(cmd, placement, allowedExts));
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			TripCircuitBreakerLocked(rec, $"Lightweight resource load failed: {ex.Message}");
		}
	}

	private static Dictionary<string, Color> ParseSafeThemeColors(Dictionary<string, string>? rawMap) {
		Dictionary<string, Color> parsed = new(StringComparer.Ordinal);
		if (rawMap is null || rawMap.Count == 0) {
			return parsed;
		}
		foreach (KeyValuePair<string, string> kv in rawMap) {
			string key = kv.Key?.Trim() ?? string.Empty;
			if (!key.StartsWith("Brush.", StringComparison.Ordinal) && !key.StartsWith("Color.", StringComparison.Ordinal)) {
				continue;
			}
			if (string.IsNullOrWhiteSpace(kv.Value)) {
				continue;
			}
			try {
				object converted = ColorConverter.ConvertFromString(kv.Value.Trim());
				if (converted is Color c) {
					parsed[key] = c;
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
		return parsed;
	}

	private static PluginCommandPlacement ParsePlacementFlags(string[]? rawList) {
		if (rawList is null || rawList.Length == 0) {
			return PluginCommandPlacement.None;
		}
		PluginCommandPlacement flags = PluginCommandPlacement.None;
		foreach (string raw in rawList) {
			string key = (raw ?? string.Empty).Trim().ToLowerInvariant();
			switch (key) {
				case "contextmenu":
				case "contextmenuitems":
				case "items":
					flags |= PluginCommandPlacement.ContextMenuItems;
					break;
				case "background":
				case "contextmenudirectorybackground":
					flags |= PluginCommandPlacement.ContextMenuDirectoryBackground;
					break;
				case "tools":
				case "toolsmenu":
					flags |= PluginCommandPlacement.ToolsMenu;
					break;
				case "quickjump":
					flags |= PluginCommandPlacement.QuickJump;
					break;
				case "all":
					flags |= PluginCommandPlacement.All;
					break;
			}
		}
		return flags;
	}

	private bool EnsureCorePluginActivated(PluginRecord rec) {
		if (IsSafeMode || !IsPluginSystemEnabled) {
			return false;
		}

		bool becameActive = false;
		bool dockChanged = false;

		lock (syncRoot) {
			if (rec.State == PluginRuntimeState.Active) {
				return true;
			}
			if (rec.State != PluginRuntimeState.StandbyLazy || rec.TrackKind != PluginTrackKind.CoreSdk) {
				return false;
			}

			try {
				ISfePlugin instance;
				PluginLoadContext? loadCtx = null;

				if (rec.InMemoryFactory is not null) {
					instance = rec.InMemoryFactory();
				} else {
					string? entryRel = rec.Manifest.EntryAssembly;
					string? dllPath = string.IsNullOrWhiteSpace(entryRel)
						? null
						: ResolveSafeChildPath(rec.PluginDirectory, entryRel);
					if (dllPath is null || !File.Exists(dllPath)) {
						throw new FileNotFoundException($"Core plugin assembly not found: {entryRel}");
					}

					loadCtx = new PluginLoadContext(rec.PluginDirectory);
					Assembly asm = loadCtx.LoadAssemblyWithoutLock(dllPath);
					Type? entryType = ResolvePluginEntryType(asm, rec.Manifest.EntryType)
						?? throw new TypeLoadException($"No ISfePlugin implementation found in assembly: {rec.Manifest.EntryType ?? "(auto-discover)"}");
					instance = (ISfePlugin)(Activator.CreateInstance(entryType)
						?? throw new InvalidOperationException($"Unable to instantiate plugin type: {entryType.FullName}"));
				}

				string dataDir = GetPluginDataDirectory(rec.Id);
				PluginHostContext hostCtx = new(this, rec, dataDir);
				rec.LoadContext = loadCtx;
				rec.Instance = instance;
				rec.HostContext = hostCtx;

				instance.Initialize(hostCtx);

				rec.State = PluginRuntimeState.Active;
				rec.ConsecutiveFailures = 0;
				rec.LastErrorMessage = null;
				becameActive = true;
				dockChanged = rec.DockPanels.Count > 0;
				AppLogger.Info(AppLogCategory.Lifecycle, $"Activated core plugin on demand: {rec.Id} v{rec.Manifest.Version}");
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				TripCircuitBreakerLocked(rec, $"Initialize: {ex.Message}");
				AppLogger.Error(AppLogCategory.Lifecycle, "PluginInitialize", ex, $"Core plugin initialization failed and was faulted: {rec.Id}");
				RaiseChangedEvents(includeDockPanels: false);
				return false;
			}
		}

		if (becameActive) {
			RaiseChangedEvents(includeDockPanels: dockChanged);
		}
		return true;
	}

	private static Type? ResolvePluginEntryType(Assembly asm, string? explicitTypeName) {
		if (!string.IsNullOrWhiteSpace(explicitTypeName)) {
			Type? explicitType = asm.GetType(explicitTypeName.Trim(), throwOnError: false, ignoreCase: false);
			return explicitType is not null && typeof(ISfePlugin).IsAssignableFrom(explicitType) && !explicitType.IsAbstract
				? explicitType
				: null;
		}
		foreach (Type t in asm.GetExportedTypes()) {
			if (typeof(ISfePlugin).IsAssignableFrom(t) && !t.IsAbstract && t.GetConstructor(Type.EmptyTypes) is not null) {
				return t;
			}
		}
		return null;
	}

	private static string GetPluginDataDirectory(string pluginId) {
		string dir = Path.Combine(FolderConfig.PluginDataRootFolder, pluginId);
		try {
			_ = Directory.CreateDirectory(dir);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		return dir;
	}

	private void RecordPluginSuccess(PluginRecord rec) {
		lock (syncRoot) {
			if (rec.ConsecutiveFailures != 0) {
				rec.ConsecutiveFailures = 0;
				rec.LastErrorMessage = null;
			}
		}
	}

	private void RecordPluginFailure(PluginRecord rec, string stage, Exception ex) {
		Debug.WriteLine(ex);
		bool tripped = false;
		bool hadDock = false;
		lock (syncRoot) {
			rec.ConsecutiveFailures++;
			rec.LastErrorMessage = $"{stage}: {ex.Message}";
			if (rec.ConsecutiveFailures >= MaxConsecutiveFailures) {
				hadDock = rec.DockPanels.Count > 0;
				TripCircuitBreakerLocked(rec, rec.LastErrorMessage);
				tripped = true;
			}
		}
		AppLogger.Error(AppLogCategory.Lifecycle, $"Plugin.{stage}", ex, $"Plugin execution failed ({rec.Id}, consecutiveFailures={rec.ConsecutiveFailures}/{MaxConsecutiveFailures})");
		if (tripped) {
			RaiseChangedEvents(includeDockPanels: hadDock);
		}
	}

	public void NotifyPluginUiFault(string pluginId, string stage, Exception ex) {
		PluginRecord? rec;
		lock (syncRoot) {
			rec = FindRecordLocked(pluginId);
		}
		if (rec is not null) {
			RecordPluginFailure(rec, stage, ex);
		}
	}

	private void TripCircuitBreakerLocked(PluginRecord rec, string errorMessage) {
		CleanupRecordRuntimeLocked(rec);
		rec.State = PluginRuntimeState.Faulted;
		rec.LastErrorMessage = errorMessage;
		rec.ConsecutiveFailures = Math.Max(rec.ConsecutiveFailures, MaxConsecutiveFailures);
	}

	private void CleanupRecordRuntimeLocked(PluginRecord rec) {
		foreach (string gid in rec.RegisteredGrammarIds) {
			_ = SyntaxHighlightingEngine.Instance.UnregisterCustomGrammar(gid);
		}
		rec.RegisteredGrammarIds.Clear();

		string activeTheme = AppSettingsService.Instance.Model.ActivePluginThemeId;
		foreach (PluginThemeContribution theme in rec.ContributedThemes) {
			if (string.Equals(activeTheme, theme.ThemeId, StringComparison.OrdinalIgnoreCase)) {
				ThemeManager.Instance.ClearPluginThemeOverrides();
			}
		}
		rec.ContributedThemes.Clear();

		rec.LightweightCommands.Clear();
		rec.PreviewProviders.Clear();
		rec.ThumbnailProviders.Clear();
		rec.VfsProviders.Clear();
		rec.ColumnProviders.Clear();
		rec.DockPanels.Clear();
		rec.TabViews.Clear();
		rec.CoreCommands.Clear();

		if (rec.Instance is not null) {
			try {
				rec.Instance.Dispose();
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
			rec.Instance = null;
		}
		rec.HostContext = null;

		if (rec.LoadContext is not null) {
			try {
				rec.LoadContext.Unload();
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
			rec.LoadContext = null;
		}

		// 清理该插件缓存的列值
		List<string> staleKeys = [];
		foreach (KeyValuePair<string, CachedColumnEntry> kv in columnCache) {
			if (string.Equals(kv.Value.PluginId, rec.Id, StringComparison.OrdinalIgnoreCase)) {
				staleKeys.Add(kv.Key);
			}
		}
		foreach (string k in staleKeys) {
			_ = columnCache.TryRemove(k, out _);
		}
	}

	private void UnloadAllRecordsLocked() {
		foreach (PluginRecord rec in records) {
			CleanupRecordRuntimeLocked(rec);
		}
		records.Clear();
		columnCache.Clear();
		columnInFlight.Clear();
	}

	private PluginRecord? FindRecordLocked(string pluginId) {
		foreach (PluginRecord rec in records) {
			if (string.Equals(rec.Id, pluginId, StringComparison.OrdinalIgnoreCase)) {
				return rec;
			}
		}
		return null;
	}

	public IReadOnlyList<PluginDescriptor> GetPlugins() {
		lock (syncRoot) {
			List<PluginDescriptor> result = new(records.Count);
			foreach (PluginRecord rec in records) {
				List<string> caps = BuildCapabilityLabelsLocked(rec);
				List<string> themeIds = new(rec.ContributedThemes.Count);
				foreach (PluginThemeContribution t in rec.ContributedThemes) {
					themeIds.Add(t.ThemeId);
				}
				result.Add(new PluginDescriptor(
					rec.Id,
					rec.Manifest.Name,
					rec.Manifest.Version,
					rec.Manifest.Author,
					rec.Manifest.Description,
					rec.PluginDirectory,
					rec.TrackKind,
					rec.State,
					rec.ConsecutiveFailures,
					rec.LastErrorMessage,
					caps,
					themeIds
				));
			}
			return result;
		}
	}

	private static List<string> BuildCapabilityLabelsLocked(PluginRecord rec) {
		List<string> labels = [];
		if ((rec.Manifest.Grammars?.Length ?? 0) > 0 || rec.RegisteredGrammarIds.Count > 0) {
			labels.Add(AppStrings.Plugin_Cap_Syntax);
		}
		if ((rec.Manifest.Themes?.Length ?? 0) > 0 || rec.ContributedThemes.Count > 0) {
			labels.Add(AppStrings.Plugin_Cap_Theme);
		}
		if ((rec.Manifest.Commands?.Length ?? 0) > 0 || rec.CoreCommands.Count > 0) {
			labels.Add(AppStrings.Plugin_Cap_ExternalCommand);
		}
		if (rec.PreviewProviders.Count > 0 || (rec.State == PluginRuntimeState.StandbyLazy && rec.DeclaredExtensions.Count > 0)) {
			labels.Add(AppStrings.Plugin_Cap_FilePreview);
		}
		if (rec.ThumbnailProviders.Count > 0) {
			labels.Add(AppStrings.Plugin_Cap_Thumbnail);
		}
		if (rec.VfsProviders.Count > 0 || (rec.State == PluginRuntimeState.StandbyLazy && rec.DeclaredSchemes.Count > 0)) {
			labels.Add(AppStrings.Plugin_Cap_Vfs);
		}
		if (rec.ColumnProviders.Count > 0) {
			labels.Add(AppStrings.Plugin_Cap_ExtColumn);
		}
		if (rec.DockPanels.Count > 0) {
			labels.Add(AppStrings.Plugin_Cap_DockPanel);
		}
		if (rec.TabViews.Count > 0) {
			labels.Add(AppStrings.Plugin_Cap_WorkbenchTab);
		}
		return labels;
	}

	public IReadOnlyList<PluginThemeContribution> GetContributedThemes() {
		lock (syncRoot) {
			List<PluginThemeContribution> list = [];
			foreach (PluginRecord rec in records) {
				if (rec.State is PluginRuntimeState.Active or PluginRuntimeState.StandbyLazy) {
					list.AddRange(rec.ContributedThemes);
				}
			}
			return list;
		}
	}

	public void ApplySelectedPluginTheme(string? themeId) {
		string normalized = (themeId ?? string.Empty).Trim();
		AppSettingsService.Instance.Model.ActivePluginThemeId = normalized;
		AppSettingsService.Instance.SaveSettings();
		ReapplyActivePluginTheme();
	}

	private void ReapplyActivePluginTheme() {
		if (IsSafeMode || !IsPluginSystemEnabled) {
			ThemeManager.Instance.ClearPluginThemeOverrides();
			return;
		}
		string activeId = (AppSettingsService.Instance.Model.ActivePluginThemeId ?? string.Empty).Trim();
		if (activeId.Length == 0) {
			ThemeManager.Instance.ClearPluginThemeOverrides();
			return;
		}

		PluginThemeContribution? matched = null;
		lock (syncRoot) {
			foreach (PluginRecord rec in records) {
				if (rec.State is not (PluginRuntimeState.Active or PluginRuntimeState.StandbyLazy)) {
					continue;
				}
				foreach (PluginThemeContribution t in rec.ContributedThemes) {
					if (string.Equals(t.ThemeId, activeId, StringComparison.OrdinalIgnoreCase)) {
						matched = t;
						break;
					}
				}
				if (matched is not null) {
					break;
				}
			}
		}

		if (matched is not null) {
			ThemeManager.Instance.ApplyPluginThemeOverrides(matched.DarkOverrides, matched.LightOverrides);
		} else {
			ThemeManager.Instance.ClearPluginThemeOverrides();
		}
	}

	public void SetPluginSystemEnabled(bool enabled) {
		AppSettingsService.Instance.Model.EnablePluginSystem = enabled;
		AppSettingsService.Instance.SaveSettings();
		ReloadAllPlugins();
	}

	public void SetPluginEnabled(string pluginId, bool enabled) {
		if (string.IsNullOrWhiteSpace(pluginId)) {
			return;
		}

		AppSettingsModel model = AppSettingsService.Instance.Model;
		model.DisabledPluginIds ??= [];
		if (enabled) {
			_ = model.DisabledPluginIds.RemoveAll(id => string.Equals(id, pluginId, StringComparison.OrdinalIgnoreCase));
		} else if (!model.DisabledPluginIds.Exists(id => string.Equals(id, pluginId, StringComparison.OrdinalIgnoreCase))) {
			model.DisabledPluginIds.Add(pluginId);
		}
		AppSettingsService.Instance.SaveSettings();

		bool activateEager = false;
		PluginRecord? target;
		lock (syncRoot) {
			target = FindRecordLocked(pluginId);
			if (target is null) {
				return;
			}
			CleanupRecordRuntimeLocked(target);
			if (IsSafeMode) {
				target.State = PluginRuntimeState.SafeModeSkipped;
			} else if (!enabled || !IsPluginSystemEnabled) {
				target.State = PluginRuntimeState.Disabled;
			} else {
				target.ConsecutiveFailures = 0;
				target.LastErrorMessage = null;
				ActivateLightweightContributionsLocked(target);
				if (target.State != PluginRuntimeState.Faulted) {
					target.State = target.TrackKind == PluginTrackKind.CoreSdk
						? PluginRuntimeState.StandbyLazy
						: PluginRuntimeState.Active;
					activateEager = target.TrackKind == PluginTrackKind.CoreSdk && target.Manifest.Activation?.EagerUi == true;
				}
			}
		}

		if (activateEager && target is not null) {
			_ = EnsureCorePluginActivated(target);
		}
		ReapplyActivePluginTheme();
		RaiseChangedEvents(includeDockPanels: true);
	}

	public void RetryOrReloadPlugin(string pluginId) {
		if (string.IsNullOrWhiteSpace(pluginId)) {
			return;
		}

		PluginRecord? target;
		bool activateEager = false;
		lock (syncRoot) {
			target = FindRecordLocked(pluginId);
			if (target is null) {
				return;
			}
			string manifestPath = Path.Combine(target.PluginDirectory, "plugin.json");
			CleanupRecordRuntimeLocked(target);
			if (target.InMemoryFactory is null && File.Exists(manifestPath)) {
				PluginRecord reloaded = LoadManifestRecord(target.PluginDirectory, manifestPath);
				int idx = records.IndexOf(target);
				if (idx >= 0) {
					records[idx] = reloaded;
				}
				target = reloaded;
			} else {
				target.ConsecutiveFailures = 0;
				target.LastErrorMessage = null;
				target.State = PluginRuntimeState.StandbyLazy;
			}

			if (target.State == PluginRuntimeState.Faulted) {
				RaiseChangedEvents(includeDockPanels: true);
				return;
			}

			bool disabled = AppSettingsService.Instance.Model.DisabledPluginIds.Exists(
				id => string.Equals(id, target.Id, StringComparison.OrdinalIgnoreCase)
			);
			if (IsSafeMode) {
				target.State = PluginRuntimeState.SafeModeSkipped;
			} else if (!IsPluginSystemEnabled || disabled) {
				target.State = PluginRuntimeState.Disabled;
			} else {
				ActivateLightweightContributionsLocked(target);
				if (target.State != PluginRuntimeState.Faulted) {
					target.State = target.TrackKind == PluginTrackKind.CoreSdk
						? PluginRuntimeState.StandbyLazy
						: PluginRuntimeState.Active;
					activateEager = target.TrackKind == PluginTrackKind.CoreSdk && target.Manifest.Activation?.EagerUi == true;
				}
			}
		}

		if (activateEager && target is not null) {
			_ = EnsureCorePluginActivated(target);
		}
		ReapplyActivePluginTheme();
		RaiseChangedEvents(includeDockPanels: true);
	}

	public void ReloadAllPlugins() {
		bool useDefault;
		lock (syncRoot) {
			List<PluginRecord> inMemory = [];
			foreach (PluginRecord rec in records) {
				if (rec.InMemoryFactory is not null) {
					inMemory.Add(rec);
				}
			}
			useDefault = configuredExtraScanRoots.Count == 0;
			UnloadAllRecordsLocked();
			DiscoverAndRegisterAllLocked(useDefaultFolders: useDefault);

			foreach (PluginRecord mem in inMemory) {
				CleanupRecordRuntimeLocked(mem);
				mem.ConsecutiveFailures = 0;
				mem.LastErrorMessage = null;
				mem.State = IsSafeMode
					? PluginRuntimeState.SafeModeSkipped
					: (IsPluginSystemEnabled ? PluginRuntimeState.StandbyLazy : PluginRuntimeState.Disabled);
				records.Add(mem);
			}
		}

		ActivateEagerUiPlugins();
		ReapplyActivePluginTheme();
		RaiseChangedEvents(includeDockPanels: true);
	}

	public string ScaffoldSamplePlugin(string? targetRootOverride = null) {
		string root = string.IsNullOrWhiteSpace(targetRootOverride) ? FolderConfig.PluginsFolder : targetRootOverride;
		string pluginDir = Path.Combine(root, "sample.quick-toolkit");
		string grammarsDir = Path.Combine(pluginDir, "grammars");
		string themesDir = Path.Combine(pluginDir, "themes");
		_ = Directory.CreateDirectory(grammarsDir);
		_ = Directory.CreateDirectory(themesDir);

		UTF8Encoding utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

		string manifestJson = """
			{
				"id": "sample.quick-toolkit",
				"name": "Sample Lightweight Toolkit",
				"version": "1.0.0",
				"author": "RainbowWolfer",
				"description": "Demonstrates JSON syntax highlighting, theme palette, and external command extensions",
				"grammars": [ "grammars/sfe-note.json" ],
				"themes": [ "themes/ocean-slate.json" ],
				"commands": [
					{
						"id": "copy_line_summary",
						"title": "Count Selected File Lines",
						"executable": "powershell.exe",
						"arguments": "-NoProfile -Command \"$c = (Get-Content -LiteralPath '{file}' -ErrorAction SilentlyContinue | Measure-Object -Line).Lines; Set-Clipboard ('{file}: ' + $c + ' lines')\"",
						"placement": [ "contextMenuItems", "toolsMenu", "quickJump" ],
						"minSelection": 1,
						"maxSelection": 1,
						"showWindow": false
					}
				]
			}
			""";
		File.WriteAllText(Path.Combine(pluginDir, "plugin.json"), manifestJson, utf8NoBom);

		string grammarJson = """
			{
				"id": "sfenote",
				"displayName": "SFE Notes",
				"shortLabel": "NOTE",
				"extensions": [ ".sfenote" ],
				"comments": [ "#", "//" ],
				"strings": [ "\"" ],
				"keywords": [ "TODO", "DONE", "NOTE", "TAG", "LINK" ],
				"controlKeywords": [ "IF", "THEN", "ELSE", "END" ],
				"types": [ "TASK", "EPIC", "BUG", "IDEA" ],
				"highlightFunctionCalls": false,
				"highlightPascalCaseTypes": false
			}
			""";
		File.WriteAllText(Path.Combine(grammarsDir, "sfe-note.json"), grammarJson, utf8NoBom);

		string themeJson = """
			{
				"id": "ocean-slate",
				"name": "Ocean Slate",
				"dark": {
					"Brush.Accent": "#38BDF8",
					"Brush.Accent.Text": "#7DD3FC",
					"Brush.Surface.Selected": "#0C4A6E"
				},
				"light": {
					"Brush.Accent": "#0284C7",
					"Brush.Accent.Text": "#0369A1",
					"Brush.Surface.Selected": "#E0F2FE"
				}
			}
			""";
		File.WriteAllText(Path.Combine(themesDir, "ocean-slate.json"), themeJson, utf8NoBom);

		if (string.IsNullOrWhiteSpace(targetRootOverride)) {
			ReloadAllPlugins();
		}
		return pluginDir;
	}

	// ==================== 1. 文件预览扩展 ====================

	public async Task<FilePreviewSnapshot?> TryBuildPluginPreviewAsync(FileEntry entry, CancellationToken cancellationToken = default) {
		if (IsSafeMode || !IsPluginSystemEnabled || entry.Kind != FileEntryKind.File) {
			return null;
		}
		string ext = NormalizeExtension(entry.Extension);
		if (ext.Length == 0) {
			return null;
		}

		List<PluginRecord> lazyMatches = [];
		List<(PluginRecord Record, IFilePreviewPlugin Provider)> providers = [];
		lock (syncRoot) {
			foreach (PluginRecord rec in records) {
				if (rec.State == PluginRuntimeState.StandbyLazy && rec.DeclaredExtensions.Contains(ext)) {
					lazyMatches.Add(rec);
				} else if (rec.State == PluginRuntimeState.Active) {
					foreach (IFilePreviewPlugin p in rec.PreviewProviders) {
						if (SupportsExtension(p.SupportedExtensions, ext)) {
							providers.Add((rec, p));
						}
					}
				}
			}
		}

		foreach (PluginRecord lazy in lazyMatches) {
			if (EnsureCorePluginActivated(lazy)) {
				lock (syncRoot) {
					foreach (IFilePreviewPlugin p in lazy.PreviewProviders) {
						if (SupportsExtension(p.SupportedExtensions, ext)) {
							providers.Add((lazy, p));
						}
					}
				}
			}
		}

		if (providers.Count == 0) {
			return null;
		}

		PluginFileItem item = ToPluginFileItem(in entry);
		foreach ((PluginRecord rec, IFilePreviewPlugin provider) in providers) {
			cancellationToken.ThrowIfCancellationRequested();
			try {
				using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				timeoutCts.CancelAfter(DefaultAsyncTimeoutMs);

				bool can = provider.CanPreview(item);
				if (!can) {
					continue;
				}
				PluginPreviewResult? res = await provider.BuildPreviewAsync(item, timeoutCts.Token).ConfigureAwait(false);
				RecordPluginSuccess(rec);
				if (res is null) {
					continue;
				}
				return MapPreviewResultToSnapshot(rec.Id, in entry, res);
			} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
				throw;
			} catch (Exception ex) {
				RecordPluginFailure(rec, "Preview", ex);
			}
		}

		return null;
	}

	private static FilePreviewSnapshot MapPreviewResultToSnapshot(string pluginId, in FileEntry entry, PluginPreviewResult res) {
		if (res.CreateViewOnUiThread is not null) {
			return new FilePreviewSnapshot {
				Kind = FilePreviewKind.PluginCustomView,
				FullPath = entry.FullPath,
				FileName = entry.Name,
				SubtitleMeta = res.SubtitleMeta ?? string.Empty,
				PluginId = pluginId,
				PluginViewFactory = res.CreateViewOnUiThread,
			};
		}
		if (res.Image is not null) {
			res.Image.Freeze();
			return new FilePreviewSnapshot {
				Kind = FilePreviewKind.Image,
				FullPath = entry.FullPath,
				FileName = entry.Name,
				SubtitleMeta = res.SubtitleMeta ?? $"{res.Image.PixelWidth}×{res.Image.PixelHeight}",
				ImageData = new ImagePreviewData(
					res.Image,
					res.Image.PixelWidth,
					res.Image.PixelHeight,
					res.Image.Format.BitsPerPixel,
					res.Image.Format.ToString()
				),
				PluginId = pluginId,
			};
		}
		if (res.TextContent is not null) {
			string text = res.TextContent;
			int lines = 1;
			for (int i = 0; i < text.Length; i++) {
				if (text[i] == '\n') {
					lines++;
				}
			}
			return new FilePreviewSnapshot {
				Kind = FilePreviewKind.PlainText,
				FullPath = entry.FullPath,
				FileName = entry.Name,
				SubtitleMeta = res.SubtitleMeta ?? LocalizationManager.Format(nameof(AppStrings.Plugin_LinesMetaFormat), "{0} lines", lines.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)),
				RawTextContent = text,
				LoadedLineCount = lines,
				DetectedSyntaxLanguageId = string.IsNullOrWhiteSpace(res.SyntaxLanguageId) ? "plaintext" : res.SyntaxLanguageId,
				SyntaxLanguageOverride = res.SyntaxLanguageId,
				PluginId = pluginId,
			};
		}
		List<PreviewKeyValueItem> props = [];
		if (res.Properties is not null) {
			foreach (KeyValuePair<string, string> kv in res.Properties) {
				props.Add(new PreviewKeyValueItem(kv.Key, kv.Value));
			}
		}
		return new FilePreviewSnapshot {
			Kind = FilePreviewKind.PluginCustomView,
			FullPath = entry.FullPath,
			FileName = entry.Name,
			SubtitleMeta = res.SubtitleMeta ?? string.Empty,
			PluginId = pluginId,
			PluginProperties = props,
		};
	}

	// ==================== 2. 缩略图解码器扩展 ====================

	public bool HasThumbnailPluginForExtension(string? extension) {
		if (IsSafeMode || !IsPluginSystemEnabled) {
			return false;
		}
		string ext = NormalizeExtension(extension);
		if (ext.Length == 0) {
			return false;
		}
		lock (syncRoot) {
			foreach (PluginRecord rec in records) {
				if (rec.State == PluginRuntimeState.Active) {
					foreach (IThumbnailPlugin p in rec.ThumbnailProviders) {
						if (SupportsExtension(p.SupportedExtensions, ext)) {
							return true;
						}
					}
				} else if (rec.State == PluginRuntimeState.StandbyLazy && rec.DeclaredExtensions.Contains(ext)) {
					return true;
				}
			}
		}
		return false;
	}

	public async Task<PluginThumbnailResult?> TryDecodePluginThumbnailAsync(
		string fullPath,
		string? extension,
		int targetPixelEdge,
		CancellationToken cancellationToken = default
	) {
		if (IsSafeMode || !IsPluginSystemEnabled || string.IsNullOrWhiteSpace(fullPath)) {
			return null;
		}
		string ext = NormalizeExtension(extension ?? Path.GetExtension(fullPath));
		if (ext.Length == 0) {
			return null;
		}

		List<PluginRecord> lazyMatches = [];
		List<(PluginRecord Record, IThumbnailPlugin Provider)> providers = [];
		lock (syncRoot) {
			foreach (PluginRecord rec in records) {
				if (rec.State == PluginRuntimeState.StandbyLazy && rec.DeclaredExtensions.Contains(ext)) {
					lazyMatches.Add(rec);
				} else if (rec.State == PluginRuntimeState.Active) {
					foreach (IThumbnailPlugin p in rec.ThumbnailProviders) {
						if (SupportsExtension(p.SupportedExtensions, ext)) {
							providers.Add((rec, p));
						}
					}
				}
			}
		}

		foreach (PluginRecord lazy in lazyMatches) {
			if (EnsureCorePluginActivated(lazy)) {
				lock (syncRoot) {
					foreach (IThumbnailPlugin p in lazy.ThumbnailProviders) {
						if (SupportsExtension(p.SupportedExtensions, ext)) {
							providers.Add((lazy, p));
						}
					}
				}
			}
		}

		foreach ((PluginRecord rec, IThumbnailPlugin provider) in providers) {
			try {
				using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				timeoutCts.CancelAfter(DefaultAsyncTimeoutMs);
				PluginThumbnailResult? res = await provider.DecodeThumbnailAsync(fullPath, targetPixelEdge, timeoutCts.Token).ConfigureAwait(false);
				RecordPluginSuccess(rec);
				if (res?.Bitmap is not null) {
					if (res.Bitmap.CanFreeze && !res.Bitmap.IsFrozen) {
						res.Bitmap.Freeze();
					}
					return res;
				}
			} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
				throw;
			} catch (Exception ex) {
				RecordPluginFailure(rec, "Thumbnail", ex);
			}
		}

		return null;
	}

	// ==================== 3. 虚拟文件系统（VFS）扩展 ====================

	public bool IsDeclaredPluginScheme(string? scheme) {
		if (string.IsNullOrWhiteSpace(scheme) || IsSafeMode || !IsPluginSystemEnabled) {
			return false;
		}
		string key = scheme.Trim().ToLowerInvariant();
		if (ProtectedBuiltInSchemes.Contains(key)) {
			return false;
		}
		lock (syncRoot) {
			foreach (PluginRecord rec in records) {
				if (rec.State == PluginRuntimeState.StandbyLazy && rec.DeclaredSchemes.Contains(key)) {
					return true;
				}
				if (rec.State == PluginRuntimeState.Active) {
					foreach (IFileSystemPlugin p in rec.VfsProviders) {
						if (string.Equals(p.Scheme, key, StringComparison.OrdinalIgnoreCase)) {
							return true;
						}
					}
				}
			}
		}
		return false;
	}

	public IFileSystemProvider? TryResolveLazyVfsProvider(string scheme) {
		if (string.IsNullOrWhiteSpace(scheme) || IsSafeMode || !IsPluginSystemEnabled) {
			return null;
		}
		string key = scheme.Trim().ToLowerInvariant();
		if (ProtectedBuiltInSchemes.Contains(key)) {
			return null;
		}

		List<PluginRecord> lazyMatches = [];
		PluginRecord? activeRec = null;
		IFileSystemPlugin? activePlugin = null;

		lock (syncRoot) {
			foreach (PluginRecord rec in records) {
				if (rec.State == PluginRuntimeState.Active) {
					foreach (IFileSystemPlugin p in rec.VfsProviders) {
						if (string.Equals(p.Scheme, key, StringComparison.OrdinalIgnoreCase)) {
							activeRec = rec;
							activePlugin = p;
							break;
						}
					}
					if (activePlugin is not null) {
						break;
					}
				} else if (rec.State == PluginRuntimeState.StandbyLazy && rec.DeclaredSchemes.Contains(key)) {
					lazyMatches.Add(rec);
				}
			}
		}

		if (activeRec is not null && activePlugin is not null) {
			return new PluginFileSystemProviderAdapter(this, activeRec, activePlugin);
		}

		foreach (PluginRecord lazy in lazyMatches) {
			if (!EnsureCorePluginActivated(lazy)) {
				continue;
			}
			lock (syncRoot) {
				foreach (IFileSystemPlugin p in lazy.VfsProviders) {
					if (string.Equals(p.Scheme, key, StringComparison.OrdinalIgnoreCase)) {
						return new PluginFileSystemProviderAdapter(this, lazy, p);
					}
				}
			}
		}

		return null;
	}

	// ==================== 4. 异步扩展列 ====================

	public bool HasActiveColumnPlugin {
		get {
			if (IsSafeMode || !IsPluginSystemEnabled) {
				return false;
			}
			lock (syncRoot) {
				foreach (PluginRecord rec in records) {
					if (rec.State == PluginRuntimeState.Active && rec.ColumnProviders.Count > 0) {
						return true;
					}
				}
			}
			return false;
		}
	}

	public string ActiveColumnHeaderTitle {
		get {
			lock (syncRoot) {
				IFileColumnPlugin? first = null;
				int count = 0;
				foreach (PluginRecord rec in records) {
					if (rec.State != PluginRuntimeState.Active) {
						continue;
					}
					foreach (IFileColumnPlugin col in rec.ColumnProviders) {
						first ??= col;
						count++;
					}
				}
				return count == 1 && !string.IsNullOrWhiteSpace(first?.DisplayName)
					? first.DisplayName
					: AppStrings.Plugin_Cap_ExtColumn;
			}
		}
	}

	public string? QueryOrQueueColumnValue(in FileEntry entry, out bool isPending) {
		isPending = false;
		if (IsSafeMode || !IsPluginSystemEnabled || string.IsNullOrEmpty(entry.FullPath)) {
			return null;
		}

		string ext = NormalizeExtension(entry.Extension);
		PluginRecord? matchedRec = null;
		IFileColumnPlugin? matchedCol = null;
		lock (syncRoot) {
			foreach (PluginRecord rec in records) {
				if (rec.State != PluginRuntimeState.Active) {
					continue;
				}
				foreach (IFileColumnPlugin col in rec.ColumnProviders) {
					if (col.SupportedExtensions.Count == 0 || SupportsExtension(col.SupportedExtensions, ext)) {
						matchedRec = rec;
						matchedCol = col;
						break;
					}
				}
				if (matchedCol is not null) {
					break;
				}
			}
		}

		if (matchedRec is null || matchedCol is null) {
			return null;
		}

		string cacheKey = $"{matchedRec.Id}|{matchedCol.Id}|{entry.FullPath}|{entry.SizeBytes}|{entry.ModifiedTime.Ticks}";
		if (columnCache.TryGetValue(cacheKey, out CachedColumnEntry cached)) {
			return cached.Value;
		}

		if (columnCache.Count >= MaxColumnCacheEntries) {
			columnCache.Clear();
		}

		isPending = true;
		if (columnInFlight.TryAdd(cacheKey, 0)) {
			PluginFileItem item = ToPluginFileItem(in entry);
			PluginRecord capturedRec = matchedRec;
			IFileColumnPlugin capturedCol = matchedCol;
			_ = Task.Run(async () => {
				try {
					using CancellationTokenSource cts = new(DefaultAsyncTimeoutMs);
					string? val = await capturedCol.ComputeValueAsync(item, cts.Token).ConfigureAwait(false);
					RecordPluginSuccess(capturedRec);
					columnCache[cacheKey] = new CachedColumnEntry(capturedRec.Id, val);
					ScheduleColumnValuesUpdated();
				} catch (Exception ex) {
					RecordPluginFailure(capturedRec, "Column", ex);
					columnCache[cacheKey] = new CachedColumnEntry(capturedRec.Id, null);
				} finally {
					_ = columnInFlight.TryRemove(cacheKey, out _);
				}
			});
		}

		return null;
	}

	private void ScheduleColumnValuesUpdated() {
		if (Interlocked.CompareExchange(ref columnNotifyScheduled, 1, 0) != 0) {
			return;
		}
		_ = Task.Run(async () => {
			await Task.Delay(50).ConfigureAwait(false);
			Interlocked.Exchange(ref columnNotifyScheduled, 0);
			ColumnValuesUpdated?.Invoke();
		});
	}

	// ==================== 5. 副面板槽位与自定义工作台标签页 ====================

	public IReadOnlyList<PluginDockPanelDescriptor> GetDockPanels() {
		if (IsSafeMode || !IsPluginSystemEnabled) {
			return [];
		}
		lock (syncRoot) {
			List<PluginDockPanelDescriptor> list = [];
			foreach (PluginRecord rec in records) {
				if (rec.State != PluginRuntimeState.Active) {
					continue;
				}
				foreach (IDockPanelPlugin panel in rec.DockPanels) {
					PluginRecord capturedRec = rec;
					IDockPanelPlugin capturedPanel = panel;
					list.Add(new PluginDockPanelDescriptor(
						capturedRec.Id,
						capturedPanel.Id,
						capturedPanel.Title,
						capturedPanel.CreatePanelView,
						(dir, sel) => {
							try {
								capturedPanel.OnWorkspaceContextChanged(dir, sel);
								RecordPluginSuccess(capturedRec);
							} catch (Exception ex) {
								RecordPluginFailure(capturedRec, "DockPanelContext", ex);
							}
						}
					));
				}
			}
			return list;
		}
	}

	public IReadOnlyList<PluginTabViewDescriptor> GetTabViews() {
		if (IsSafeMode || !IsPluginSystemEnabled) {
			return [];
		}
		lock (syncRoot) {
			List<PluginTabViewDescriptor> list = [];
			foreach (PluginRecord rec in records) {
				if (rec.State != PluginRuntimeState.Active) {
					continue;
				}
				foreach (ITabViewPlugin tab in rec.TabViews) {
					PluginRecord capturedRec = rec;
					ITabViewPlugin capturedTab = tab;
					list.Add(new PluginTabViewDescriptor(
						capturedRec.Id,
						capturedTab.TabTypeId,
						capturedTab.Title,
						capturedTab.ShowInToolsMenu,
						capturedTab.CreateTabView
					));
				}
			}
			return list;
		}
	}

	public string? GetTabViewTitle(string tabTypeId) {
		if (string.IsNullOrWhiteSpace(tabTypeId)) {
			return null;
		}
		lock (syncRoot) {
			foreach (PluginRecord rec in records) {
				if (rec.State != PluginRuntimeState.Active) {
					continue;
				}
				foreach (ITabViewPlugin tab in rec.TabViews) {
					if (string.Equals(tab.TabTypeId, tabTypeId, StringComparison.OrdinalIgnoreCase)) {
						return tab.Title;
					}
				}
			}
		}
		return null;
	}

	public UIElement? TryCreateTabView(string tabTypeId, string path, string query, out string title, out string? errorMessage) {
		title = tabTypeId;
		errorMessage = null;

		PluginRecord? matchedRec = null;
		ITabViewPlugin? matchedTab = null;
		lock (syncRoot) {
			foreach (PluginRecord rec in records) {
				if (rec.State != PluginRuntimeState.Active) {
					continue;
				}
				foreach (ITabViewPlugin tab in rec.TabViews) {
					if (string.Equals(tab.TabTypeId, tabTypeId, StringComparison.OrdinalIgnoreCase)) {
						matchedRec = rec;
						matchedTab = tab;
						break;
					}
				}
				if (matchedTab is not null) {
					break;
				}
			}
		}

		if (matchedRec is null || matchedTab is null) {
			errorMessage = LocalizationManager.Format(nameof(AppStrings.Plugin_Err_TabNotFoundFormat), "Plugin tab not found: {0}", tabTypeId);
			return null;
		}

		title = matchedTab.Title;
		try {
			UIElement view = matchedTab.CreateTabView(path, query);
			RecordPluginSuccess(matchedRec);
			return view;
		} catch (Exception ex) {
			RecordPluginFailure(matchedRec, "TabView", ex);
			errorMessage = LocalizationManager.Format(nameof(AppStrings.Plugin_Err_CreateTabFailedFormat), "Failed to create plugin tab: {0}", ex.Message);
			return null;
		}
	}

	public void NotifyWorkspaceContextChanged(string? activeDirectoryPath, IReadOnlyList<string> selectedPaths) {
		IReadOnlyList<PluginDockPanelDescriptor> panels = GetDockPanels();
		foreach (PluginDockPanelDescriptor panel in panels) {
			panel.NotifyContextChanged(activeDirectoryPath, selectedPaths);
		}
	}

	// ==================== 6. 右键 / 工具 / 快速跳转命令 ====================

	public IReadOnlyList<PluginMenuCommandDescriptor> GetCommandsForPlacement(PluginCommandPlacement placement, PluginCommandContext context) {
		if (IsSafeMode || !IsPluginSystemEnabled) {
			return [];
		}

		List<PluginMenuCommandDescriptor> result = [];
		lock (syncRoot) {
			foreach (PluginRecord rec in records) {
				if (rec.State is not (PluginRuntimeState.Active or PluginRuntimeState.StandbyLazy)) {
					continue;
				}

				foreach (RegisteredScriptCommand sc in rec.LightweightCommands) {
					if ((sc.Placement & placement) == 0) {
						continue;
					}
					if (!MatchesScriptCommandSelection(sc, context)) {
						continue;
					}
					PluginRecord capturedRec = rec;
					RegisteredScriptCommand capturedCmd = sc;
					result.Add(new PluginMenuCommandDescriptor(
						capturedRec.Id,
						capturedCmd.Manifest.Id,
						capturedCmd.Manifest.Title,
						capturedCmd.Placement,
						ctx => ExecuteScriptCommandAsync(capturedRec, capturedCmd.Manifest, ctx)
					));
				}

				if (rec.State == PluginRuntimeState.Active) {
					foreach (IMenuCommandPlugin cmd in rec.CoreCommands) {
						if ((cmd.Placement & placement) == 0) {
							continue;
						}
						try {
							if (!cmd.CanExecute(context)) {
								continue;
							}
						} catch (Exception ex) {
							RecordPluginFailure(rec, "CommandCanExecute", ex);
							continue;
						}
						PluginRecord capturedRec = rec;
						IMenuCommandPlugin capturedCore = cmd;
						result.Add(new PluginMenuCommandDescriptor(
							capturedRec.Id,
							capturedCore.Id,
							capturedCore.Title,
							capturedCore.Placement,
							async ctx => {
								try {
									await capturedCore.ExecuteAsync(ctx, CancellationToken.None).ConfigureAwait(false);
									RecordPluginSuccess(capturedRec);
								} catch (Exception ex) {
									RecordPluginFailure(capturedRec, "CommandExecute", ex);
								}
							}
						));
					}
				}
			}
		}

		return result;
	}

	private static bool MatchesScriptCommandSelection(RegisteredScriptCommand sc, PluginCommandContext context) {
		int count = context.SelectedItems.Count;
		if (count < sc.Manifest.MinSelection) {
			return false;
		}
		if (sc.Manifest.MaxSelection > 0 && count > sc.Manifest.MaxSelection) {
			return false;
		}
		if (sc.AllowedExtensions.Count > 0 && count > 0) {
			foreach (PluginFileItem item in context.SelectedItems) {
				if (item.IsDirectory || !sc.AllowedExtensions.Contains(NormalizeExtension(item.Extension))) {
					return false;
				}
			}
		}
		return true;
	}

	internal static string ExpandScriptCommandArguments(
		string template,
		PluginCommandContext context,
		string pluginDir,
		string pluginDataDir
	) {
		string firstFile = context.SelectedItems.Count > 0
			? context.SelectedItems[0].FullPath
			: (context.ActiveDirectoryPath ?? string.Empty);
		string dir = context.ActiveDirectoryPath
			?? (context.SelectedItems.Count > 0 ? (Path.GetDirectoryName(context.SelectedItems[0].FullPath) ?? string.Empty) : string.Empty);

		StringBuilder filesBuilder = new();
		for (int i = 0; i < context.SelectedItems.Count; i++) {
			if (i > 0) {
				_ = filesBuilder.Append(' ');
			}
			_ = filesBuilder.Append('"').Append(context.SelectedItems[i].FullPath).Append('"');
		}

		return (template ?? string.Empty)
			.Replace("{file}", firstFile, StringComparison.OrdinalIgnoreCase)
			.Replace("{files}", filesBuilder.ToString(), StringComparison.OrdinalIgnoreCase)
			.Replace("{dir}", dir, StringComparison.OrdinalIgnoreCase)
			.Replace("{pluginDir}", pluginDir, StringComparison.OrdinalIgnoreCase)
			.Replace("{pluginDataDir}", pluginDataDir, StringComparison.OrdinalIgnoreCase);
	}

	private Task ExecuteScriptCommandAsync(PluginRecord rec, PluginScriptCommandManifest cmd, PluginCommandContext context) => Task.Run(() => {
		try {
			string dataDir = GetPluginDataDirectory(rec.Id);
			string args = ExpandScriptCommandArguments(cmd.Arguments, context, rec.PluginDirectory, dataDir);
			string workDir = !string.IsNullOrWhiteSpace(cmd.WorkingDirectory)
				? ExpandScriptCommandArguments(cmd.WorkingDirectory, context, rec.PluginDirectory, dataDir)
				: (context.ActiveDirectoryPath ?? rec.PluginDirectory);

			ProcessStartInfo psi = new() {
				FileName = cmd.Executable,
				Arguments = args,
				WorkingDirectory = Directory.Exists(workDir) ? workDir : rec.PluginDirectory,
				UseShellExecute = cmd.ShowWindow,
				CreateNoWindow = !cmd.ShowWindow,
			};
			using Process? proc = Process.Start(psi);
			if (proc is not null && cmd.RefreshAfterExit) {
				_ = proc.WaitForExit(30000);
				GetPrimaryBridge()?.RefreshActiveTab();
			}
			RecordPluginSuccess(rec);
		} catch (Exception ex) {
			RecordPluginFailure(rec, "ScriptCommand", ex);
			GetPrimaryBridge()?.ShowStatusMessage(LocalizationManager.Format(nameof(AppStrings.Plugin_Err_CommandFailedFormat), "Plugin command failed: {0}", ex.Message));
		}
	});

	// ==================== 辅助与测试接口 ====================

	public void RegisterInMemoryPluginForTesting(PluginManifestModel manifest, Func<ISfePlugin> factory) {
		ArgumentNullException.ThrowIfNull(manifest);
		ArgumentNullException.ThrowIfNull(factory);
		EnsureThemeHook();

		string tempDir = Path.Combine(FolderConfig.PluginDataRootFolder, "_in_memory", manifest.Id);
		lock (syncRoot) {
			PluginRecord? existing = FindRecordLocked(manifest.Id);
			if (existing is not null) {
				CleanupRecordRuntimeLocked(existing);
				_ = records.Remove(existing);
			}
			PluginRecord rec = new(manifest.Id, tempDir, manifest, PluginTrackKind.CoreSdk) {
				InMemoryFactory = factory,
				State = IsSafeMode
					? PluginRuntimeState.SafeModeSkipped
					: (IsPluginSystemEnabled ? PluginRuntimeState.StandbyLazy : PluginRuntimeState.Disabled),
			};
			IndexDeclaredActivationAndLabels(rec);
			records.Add(rec);

			if (!IsSafeMode && IsPluginSystemEnabled && manifest.Activation?.EagerUi == true) {
				// 释放锁后再激活避免死锁
			}
		}

		if (!IsSafeMode && IsPluginSystemEnabled && manifest.Activation?.EagerUi == true) {
			PluginRecord? target;
			lock (syncRoot) {
				target = FindRecordLocked(manifest.Id);
			}
			if (target is not null) {
				_ = EnsureCorePluginActivated(target);
			}
		} else {
			RaiseChangedEvents(includeDockPanels: true);
		}
	}

	public void ResetForTesting() {
		lock (syncRoot) {
			UnloadAllRecordsLocked();
			configuredExtraScanRoots.Clear();
			IsSafeMode = false;
		}
		ThemeManager.Instance.ClearPluginThemeOverrides();
		RaiseChangedEvents(includeDockPanels: true);
	}

	private void RaiseChangedEvents(bool includeDockPanels) {
		PluginsChanged?.Invoke();
		if (includeDockPanels) {
			DockPanelsChanged?.Invoke();
		}
	}

	private static bool SupportsExtension(IReadOnlyList<string> supported, string normalizedExt) {
		if (supported.Count == 0) {
			return false;
		}
		for (int i = 0; i < supported.Count; i++) {
			string s = supported[i];
			if (s == "*" || string.Equals(NormalizeExtension(s), normalizedExt, StringComparison.OrdinalIgnoreCase)) {
				return true;
			}
		}
		return false;
	}

	public static PluginFileItem ToPluginFileItem(in FileEntry entry) => new(
		entry.FullPath,
		entry.Name,
		entry.Extension,
		entry.IsDirectoryLike,
		entry.SizeBytes,
		entry.ModifiedTime,
		entry.CreatedTime
	);

	public void Dispose() {
		lock (syncRoot) {
			UnloadAllRecordsLocked();
		}
		ThemeManager.Instance.ClearPluginThemeOverrides();
		if (themeHooked) {
			ThemeManager.Instance.ThemeChanged -= OnHostThemeChanged;
			themeHooked = false;
		}
	}

	// ==================== 内部类型 ====================

	private readonly record struct CachedColumnEntry(string PluginId, string? Value);

	private sealed record RegisteredScriptCommand(
		PluginScriptCommandManifest Manifest,
		PluginCommandPlacement Placement,
		HashSet<string> AllowedExtensions
	);

	private sealed class PluginRecord {
		public string Id { get; }
		public string PluginDirectory { get; }
		public PluginManifestModel Manifest { get; }
		public PluginTrackKind TrackKind { get; }
		public PluginRuntimeState State { get; set; }
		public int ConsecutiveFailures { get; set; }
		public string? LastErrorMessage { get; set; }
		public Func<ISfePlugin>? InMemoryFactory { get; init; }

		public HashSet<string> DeclaredExtensions { get; } = new(StringComparer.OrdinalIgnoreCase);
		public HashSet<string> DeclaredSchemes { get; } = new(StringComparer.OrdinalIgnoreCase);
		public List<string> RegisteredGrammarIds { get; } = [];
		public List<PluginThemeContribution> ContributedThemes { get; } = [];
		public List<RegisteredScriptCommand> LightweightCommands { get; } = [];

		public List<IFilePreviewPlugin> PreviewProviders { get; } = [];
		public List<IThumbnailPlugin> ThumbnailProviders { get; } = [];
		public List<IFileSystemPlugin> VfsProviders { get; } = [];
		public List<IFileColumnPlugin> ColumnProviders { get; } = [];
		public List<IDockPanelPlugin> DockPanels { get; } = [];
		public List<ITabViewPlugin> TabViews { get; } = [];
		public List<IMenuCommandPlugin> CoreCommands { get; } = [];

		public PluginLoadContext? LoadContext { get; set; }
		public ISfePlugin? Instance { get; set; }
		public PluginHostContext? HostContext { get; set; }

		public PluginRecord(string id, string pluginDirectory, PluginManifestModel manifest, PluginTrackKind trackKind) {
			Id = id;
			PluginDirectory = pluginDirectory;
			Manifest = manifest;
			TrackKind = trackKind;
		}
	}

	private sealed class PluginLoadContext : AssemblyLoadContext {
		private readonly AssemblyDependencyResolver resolver;

		public PluginLoadContext(string pluginDirectory)
			: base(name: $"SFE-Plugin-{Path.GetFileName(pluginDirectory)}", isCollectible: true) =>
			resolver = new AssemblyDependencyResolver(pluginDirectory);

		public Assembly LoadAssemblyWithoutLock(string dllPath) {
			byte[] asmBytes = ReadAllBytesZeroLock(dllPath);
			using MemoryStream asmStream = new(asmBytes, writable: false);
			string pdbPath = Path.ChangeExtension(dllPath, ".pdb");
			if (File.Exists(pdbPath)) {
				byte[] pdbBytes = ReadAllBytesZeroLock(pdbPath);
				using MemoryStream pdbStream = new(pdbBytes, writable: false);
				return LoadFromStream(asmStream, pdbStream);
			}
			return LoadFromStream(asmStream);
		}

		protected override Assembly? Load(AssemblyName assemblyName) {
			string? name = assemblyName.Name;
			if (string.IsNullOrEmpty(name)) {
				return null;
			}
			if (name.StartsWith("SimpleFileExplorer", StringComparison.OrdinalIgnoreCase)
				|| name.StartsWith("RW.", StringComparison.OrdinalIgnoreCase)
				|| name.StartsWith("WindowsBase", StringComparison.OrdinalIgnoreCase)
				|| name.StartsWith("Presentation", StringComparison.OrdinalIgnoreCase)
				|| name.StartsWith("System", StringComparison.OrdinalIgnoreCase)) {
				return null;
			}

			foreach (Assembly loaded in Default.Assemblies) {
				if (string.Equals(loaded.GetName().Name, name, StringComparison.OrdinalIgnoreCase)) {
					return null;
				}
			}

			string? resolvedPath = resolver.ResolveAssemblyToPath(assemblyName);
			if (!string.IsNullOrEmpty(resolvedPath) && File.Exists(resolvedPath)) {
				return LoadAssemblyWithoutLock(resolvedPath);
			}
			return null;
		}

		private static byte[] ReadAllBytesZeroLock(string path) {
			using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			byte[] buf = new byte[fs.Length];
			int offset = 0;
			while (offset < buf.Length) {
				int read = fs.Read(buf, offset, buf.Length - offset);
				if (read <= 0) {
					break;
				}
				offset += read;
			}
			return buf;
		}
	}

	private sealed class PluginHostContext : ISfePluginHostContext {
		private readonly PluginManagerService manager;
		private readonly PluginRecord record;

		public string PluginId => record.Id;
		public string PluginDirectory => record.PluginDirectory;
		public string PluginDataDirectory { get; }
		public bool IsDarkTheme => ThemeManager.Instance.IsDark;

		public event Action<bool>? ThemeChanged;

		public PluginHostContext(PluginManagerService manager, PluginRecord record, string dataDirectory) {
			this.manager = manager;
			this.record = record;
			PluginDataDirectory = dataDirectory;
		}

		internal void RaiseThemeChanged(bool isDark) => ThemeChanged?.Invoke(isDark);

		public string? GetActiveDirectoryPath() => manager.GetPrimaryBridge()?.GetActiveDirectoryPath();
		public IReadOnlyList<string> GetSelectedPaths() => manager.GetPrimaryBridge()?.GetSelectedPaths() ?? [];
		public void NavigateTo(string pathOrUri, bool openInNewTab = false) => manager.GetPrimaryBridge()?.NavigateTo(pathOrUri, openInNewTab);
		public void RefreshActiveTab() => manager.GetPrimaryBridge()?.RefreshActiveTab();
		public void ShowStatusMessage(string message) => manager.GetPrimaryBridge()?.ShowStatusMessage(message);
		public void LogInfo(string message) => AppLogger.Info(AppLogCategory.Lifecycle, $"[Plugin:{PluginId}] {message}");
		public void LogWarning(string message) => AppLogger.Warn(AppLogCategory.Lifecycle, $"[Plugin:{PluginId}] {message}");
		public void LogError(string message, Exception? exception = null) => AppLogger.Error(AppLogCategory.Lifecycle, $"Plugin:{PluginId}", exception, message);

		public void RegisterFilePreviewProvider(IFilePreviewPlugin provider) {
			ArgumentNullException.ThrowIfNull(provider);
			record.PreviewProviders.Add(provider);
		}

		public void RegisterThumbnailProvider(IThumbnailPlugin provider) {
			ArgumentNullException.ThrowIfNull(provider);
			record.ThumbnailProviders.Add(provider);
		}

		public void RegisterFileSystemProvider(IFileSystemPlugin provider) {
			ArgumentNullException.ThrowIfNull(provider);
			string scheme = (provider.Scheme ?? string.Empty).Trim().ToLowerInvariant();
			if (scheme.Length == 0 || ProtectedBuiltInSchemes.Contains(scheme)) {
				LogWarning($"Rejected registration of reserved built-in scheme: {provider.Scheme}");
				return;
			}
			record.VfsProviders.Add(provider);
		}

		public void RegisterColumnProvider(IFileColumnPlugin provider) {
			ArgumentNullException.ThrowIfNull(provider);
			record.ColumnProviders.Add(provider);
		}

		public void RegisterDockPanel(IDockPanelPlugin panel) {
			ArgumentNullException.ThrowIfNull(panel);
			record.DockPanels.Add(panel);
		}

		public void RegisterTabView(ITabViewPlugin tabView) {
			ArgumentNullException.ThrowIfNull(tabView);
			record.TabViews.Add(tabView);
		}

		public void RegisterMenuCommand(IMenuCommandPlugin command) {
			ArgumentNullException.ThrowIfNull(command);
			record.CoreCommands.Add(command);
		}
	}

	private sealed class PluginFileSystemProviderAdapter : IFileSystemProvider {
		private readonly PluginManagerService manager;
		private readonly PluginRecord record;
		private readonly IFileSystemPlugin plugin;

		public string Scheme => plugin.Scheme;

		public PluginFileSystemProviderAdapter(PluginManagerService manager, PluginRecord record, IFileSystemPlugin plugin) {
			this.manager = manager;
			this.record = record;
			this.plugin = plugin;
		}

		public bool CanHandle(ExplorerLocation location) =>
			string.Equals(location.Scheme, plugin.Scheme, StringComparison.OrdinalIgnoreCase);

		public async Task<DirectoryLoadResult> LoadDirectoryAsync(
			ExplorerLocation location,
			DirectoryLoadOptions options,
			CancellationToken cancellationToken = default
		) {
			Stopwatch sw = Stopwatch.StartNew();
			try {
				using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				timeoutCts.CancelAfter(VfsAsyncTimeoutMs);

				PluginDirectoryResult res = await plugin.LoadDirectoryAsync(
					location.Path,
					location.Query,
					options.IncludeHidden,
					timeoutCts.Token
				).ConfigureAwait(false);
				manager.RecordPluginSuccess(record);

				if (!res.IsSuccess) {
					return new DirectoryLoadResult {
						Location = location,
						Status = DirectoryLoadStatus.Error,
						ErrorMessage = res.ErrorMessage ?? AppStrings.Plugin_Err_VfsDirReadFailed,
						ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
					};
				}

				List<FileEntry> entries = new(res.Entries.Count);
				int dirCount = 0;
				int fileCount = 0;
				long totalBytes = 0;

				foreach (PluginVirtualEntry ve in res.Entries) {
					if (ve.IsDirectory) {
						dirCount++;
					} else {
						fileCount++;
						if (ve.SizeBytes > 0) {
							totalBytes += ve.SizeBytes;
						}
					}
					string ext = ve.IsDirectory ? string.Empty : Path.GetExtension(ve.Name);
					entries.Add(new FileEntry(
						Name: ve.Name,
						FullPath: ve.FullVirtualPath,
						Extension: ext,
						Kind: ve.IsDirectory ? FileEntryKind.Directory : FileEntryKind.File,
						Attributes: ve.IsDirectory ? FileAttributes.Directory : FileAttributes.Normal,
						SizeBytes: ve.IsDirectory ? -1 : ve.SizeBytes,
						ModifiedTime: ve.ModifiedTime,
						CreatedTime: ve.CreatedTime
					));
				}

				return new DirectoryLoadResult {
					Location = location,
					Status = DirectoryLoadStatus.Success,
					Entries = entries.ToArray(),
					DirectoryCount = dirCount,
					FileCount = fileCount,
					TotalFileBytes = totalBytes,
					ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
				};
			} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
				return new DirectoryLoadResult {
					Location = location,
					Status = DirectoryLoadStatus.Cancelled,
					ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
				};
			} catch (Exception ex) {
				manager.RecordPluginFailure(record, "VfsLoad", ex);
				return new DirectoryLoadResult {
					Location = location,
					Status = DirectoryLoadStatus.Error,
					ErrorMessage = LocalizationManager.Format(nameof(AppStrings.Plugin_Err_VfsExceptionFormat), "Virtual file system plugin error: {0}", ex.Message),
					ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
				};
			}
		}

		public async Task<IReadOnlyList<FileEntry>> LoadChildDirectoriesAsync(
			ExplorerLocation location,
			bool includeHidden = false,
			bool includeProtectedSystem = false,
			int timeoutMilliseconds = 4000,
			CancellationToken cancellationToken = default
		) {
			DirectoryLoadResult res = await LoadDirectoryAsync(
				location,
				new DirectoryLoadOptions(includeHidden, includeProtectedSystem, FileSortOptions.Default, timeoutMilliseconds),
				cancellationToken
			).ConfigureAwait(false);
			if (!res.IsSuccess) {
				return [];
			}
			List<FileEntry> dirs = [];
			foreach (FileEntry e in res.Entries) {
				if (e.Kind == FileEntryKind.Directory) {
					dirs.Add(e);
				}
			}
			return dirs;
		}
	}
}
