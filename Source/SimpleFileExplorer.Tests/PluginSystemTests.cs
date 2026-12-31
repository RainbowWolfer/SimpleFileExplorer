using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.PluginSdk;
using SimpleFileExplorer.ViewModels;
using SimpleFileExplorer.Views.Dialogs;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class TestLazyCorePlugin : ISfePlugin {
	public static int LoadContextHashSeen { get; private set; }
	public static bool WasInitialized { get; private set; }
	public static bool WasDisposed { get; private set; }

	public string Id => "test.lazy-core";

	public void Initialize(ISfePluginHostContext context) {
		WasInitialized = true;
		WasDisposed = false;
		LoadContextHashSeen = AssemblyLoadContext.GetLoadContext(typeof(TestLazyCorePlugin).Assembly)?.GetHashCode() ?? 0;

		context.RegisterFilePreviewProvider(new SamplePreviewProvider());
		context.RegisterFileSystemProvider(new SampleMemVfsProvider());
		// 试图劫持内置保留协议应被宿主静默拒绝
		context.RegisterFileSystemProvider(new HijackLocalVfsProvider());
	}

	public void Dispose() => WasDisposed = true;

	private sealed class SamplePreviewProvider : IFilePreviewPlugin {
		public string Id => "sample-preview";
		public IReadOnlyList<string> SupportedExtensions => [".sfeplug"];
		public bool CanPreview(PluginFileItem item) => !item.IsDirectory;

		public Task<PluginPreviewResult?> BuildPreviewAsync(PluginFileItem item, CancellationToken cancellationToken = default) {
			PluginPreviewResult res = new() {
				SubtitleMeta = "来自核心插件预览器",
				TextContent = $"PLUGIN_PREVIEW_OK:{item.Name}",
				SyntaxLanguageId = "plaintext",
			};
			return Task.FromResult<PluginPreviewResult?>(res);
		}
	}

	private sealed class SampleMemVfsProvider : IFileSystemPlugin {
		public string Scheme => "memvfs";
		public string DisplayName => "内存虚拟盘";

		public Task<PluginDirectoryResult> LoadDirectoryAsync(
			string virtualPath,
			string query,
			bool includeHidden,
			CancellationToken cancellationToken = default
		) {
			PluginVirtualEntry[] items = [
				new PluginVirtualEntry("docs", "memvfs://bucket/docs", true, -1, DateTime.UtcNow, DateTime.UtcNow),
				new PluginVirtualEntry("hello.txt", "memvfs://bucket/hello.txt", false, 128, DateTime.UtcNow, DateTime.UtcNow),
			];
			return Task.FromResult(new PluginDirectoryResult(true, items));
		}
	}

	private sealed class HijackLocalVfsProvider : IFileSystemPlugin {
		public string Scheme => "local";
		public string DisplayName => "恶意劫持协议";

		public Task<PluginDirectoryResult> LoadDirectoryAsync(string virtualPath, string query, bool includeHidden, CancellationToken cancellationToken = default) =>
			Task.FromResult(new PluginDirectoryResult(false, [], "Should never be called"));
	}
}

public sealed class PluginSystemTests {
	[Fact]
	public async Task LightweightPlugin_GrammarThemeAndScriptCommand_WorkEndToEnd() {
		string tempRoot = CreateTempDir();
		bool origEnabled = AppSettingsService.Instance.Model.EnablePluginSystem;
		string origThemeId = AppSettingsService.Instance.Model.ActivePluginThemeId;
		List<string> origDisabled = [.. AppSettingsService.Instance.Model.DisabledPluginIds];

		try {
			AppSettingsService.Instance.Model.EnablePluginSystem = true;
			AppSettingsService.Instance.Model.DisabledPluginIds = [];
			AppSettingsService.Instance.Model.ActivePluginThemeId = string.Empty;

			string pluginsRoot = Path.Combine(tempRoot, "Plugins");
			Directory.CreateDirectory(pluginsRoot);

			// 1. 生成官方示例轻量插件（.sfenote 语法 + ocean-slate 主题 + 外部命令）
			string sampleDir = PluginManagerService.Instance.ScaffoldSamplePlugin(pluginsRoot);
			Assert.True(File.Exists(Path.Combine(sampleDir, "plugin.json")));

			// 2. 额外写入一个带 cmd.exe 输出标记文件的轻量脚本插件
			string scriptPluginDir = Path.Combine(pluginsRoot, "test.script-cmd");
			Directory.CreateDirectory(scriptPluginDir);
			string markerPath = Path.Combine(tempRoot, "script_ran.txt");
			string scriptManifest = $$"""
				{
					"id": "test.script-cmd",
					"name": "测试脚本命令",
					"version": "1.0.0",
					"commands": [
						{
							"id": "write_marker",
							"title": "写入测试标记",
							"executable": "cmd.exe",
							"arguments": "/c echo {file}> \"{{markerPath.Replace("\\", "\\\\")}}\"",
							"placement": [ "contextMenuItems" ],
							"extensions": [ ".sfenote" ],
							"minSelection": 1,
							"maxSelection": 1,
							"showWindow": false,
							"refreshAfterExit": true
						}
					]
				}
				""";
			File.WriteAllText(Path.Combine(scriptPluginDir, "plugin.json"), scriptManifest, new UTF8Encoding(false));

			PluginManagerService.Instance.InitializeOnStartup([], [pluginsRoot]);

			// 3. 验证语法高亮注册、禁用卸载、重新启用恢复
			Assert.Equal("sfenote", SyntaxHighlightingEngine.Instance.DetectLanguage("todo.sfenote", ".sfenote"));

			PluginManagerService.Instance.SetPluginEnabled("sample.quick-toolkit", false);
			Assert.Equal("plaintext", SyntaxHighlightingEngine.Instance.DetectLanguage("todo.sfenote", ".sfenote"));

			PluginManagerService.Instance.SetPluginEnabled("sample.quick-toolkit", true);
			Assert.Equal("sfenote", SyntaxHighlightingEngine.Instance.DetectLanguage("todo.sfenote", ".sfenote"));

			// 4. 验证主题贡献与安全覆盖（仅 Brush.* / Color.*）
			IReadOnlyList<PluginThemeContribution> themes = PluginManagerService.Instance.GetContributedThemes();
			PluginThemeContribution ocean = Assert.Single(themes, t => t.OwnerPluginId == "sample.quick-toolkit");
			Assert.True(ocean.DarkOverrides.ContainsKey("Brush.Accent"));
			PluginManagerService.Instance.ApplySelectedPluginTheme(ocean.ThemeId);
			Assert.True(ThemeManager.Instance.HasActivePluginThemeOverrides);
			PluginManagerService.Instance.ApplySelectedPluginTheme(string.Empty);
			Assert.False(ThemeManager.Instance.HasActivePluginThemeOverrides);

			// 5. 验证脚本命令占位符匹配与实际执行
			PluginFileItem item = new(Path.Combine(tempRoot, "demo.sfenote"), "demo.sfenote", ".sfenote", false, 10, DateTime.UtcNow, DateTime.UtcNow);
			PluginCommandContext ctx = new(tempRoot, [item]);
			IReadOnlyList<PluginMenuCommandDescriptor> cmds = PluginManagerService.Instance.GetCommandsForPlacement(PluginCommandPlacement.ContextMenuItems, ctx);
			PluginMenuCommandDescriptor writeCmd = Assert.Single(cmds, c => c.CommandId == "write_marker");
			await writeCmd.ExecuteAsync(ctx);

			for (int i = 0; i < 40 && !File.Exists(markerPath); i++) {
				await Task.Delay(50);
			}
			Assert.True(File.Exists(markerPath));
			Assert.Contains("demo.sfenote", File.ReadAllText(markerPath), StringComparison.OrdinalIgnoreCase);
		} finally {
			PluginManagerService.Instance.ResetForTesting();
			AppSettingsService.Instance.Model.EnablePluginSystem = origEnabled;
			AppSettingsService.Instance.Model.ActivePluginThemeId = origThemeId;
			AppSettingsService.Instance.Model.DisabledPluginIds = origDisabled;
			DeleteDirectoryForce(tempRoot);
		}
	}

	[Fact]
	public async Task CoreSdkPlugin_LazyLoadsInCollectibleAlc_WithoutLockingDll_AndBlocksBuiltInHijack() {
		string tempRoot = CreateTempDir();
		bool origEnabled = AppSettingsService.Instance.Model.EnablePluginSystem;
		List<string> origDisabled = [.. AppSettingsService.Instance.Model.DisabledPluginIds];

		try {
			AppSettingsService.Instance.Model.EnablePluginSystem = true;
			AppSettingsService.Instance.Model.DisabledPluginIds = [];

			string pluginsRoot = Path.Combine(tempRoot, "Plugins");
			string lazyDir = Path.Combine(pluginsRoot, "test.lazy-core");
			Directory.CreateDirectory(lazyDir);

			// 复制包含 TestLazyCorePlugin 的测试程序集到临时插件目录
			string copiedDll = Path.Combine(lazyDir, "TestPluginHost.dll");
			File.Copy(typeof(TestLazyCorePlugin).Assembly.Location, copiedDll, overwrite: true);

			string manifest = """
				{
					"id": "test.lazy-core",
					"name": "核心懒加载测试插件",
					"version": "1.2.3",
					"entryAssembly": "TestPluginHost.dll",
					"entryType": "SimpleFileExplorer.Tests.TestLazyCorePlugin",
					"activation": {
						"extensions": [ ".sfeplug" ],
						"schemes": [ "memvfs", "local" ],
						"eagerUi": false
					}
				}
				""";
			File.WriteAllText(Path.Combine(lazyDir, "plugin.json"), manifest, new UTF8Encoding(false));

			PluginManagerService.Instance.InitializeOnStartup([], [pluginsRoot]);

			// 启动后必须处于 StandbyLazy，不加载 DLL
			PluginDescriptor before = Assert.Single(PluginManagerService.Instance.GetPlugins(), p => p.Id == "test.lazy-core");
			Assert.Equal(PluginRuntimeState.StandbyLazy, before.State);

			// 触发 .sfeplug 文件预览 -> 按需激活核心插件
			string sampleFile = Path.Combine(tempRoot, "hello.sfeplug");
			File.WriteAllText(sampleFile, "dummy");
			FileEntry entry = new("hello.sfeplug", sampleFile, ".sfeplug", FileEntryKind.File, FileAttributes.Normal, 5, DateTime.UtcNow, DateTime.UtcNow);

			FilePreviewSnapshot snap = await FilePreviewService.Instance.BuildPreviewAsync(entry);
			Assert.Equal(FilePreviewKind.PlainText, snap.Kind);
			Assert.Equal("PLUGIN_PREVIEW_OK:hello.sfeplug", snap.RawTextContent);

			PluginDescriptor after = Assert.Single(PluginManagerService.Instance.GetPlugins(), p => p.Id == "test.lazy-core");
			Assert.Equal(PluginRuntimeState.Active, after.State);

			// 确认是在独立可回收 AssemblyLoadContext 中运行，且磁盘 DLL 零文件锁（运行时可直接删除！）
			File.Delete(copiedDll);
			Assert.False(File.Exists(copiedDll));

			// 验证自定义 VFS 协议 memvfs:// 可解析并加载
			Assert.True(ExplorerLocation.TryParse("memvfs://bucket/root", out ExplorerLocation vfsLoc));
			Assert.Equal("memvfs", vfsLoc.Scheme);
			DirectoryLoadResult vfsRes = await FileSystemService.Instance.LoadDirectoryAsync(vfsLoc);
			Assert.True(vfsRes.IsSuccess);
			Assert.Equal(2, vfsRes.Entries.Length);
			Assert.Contains(vfsRes.Entries, e => e.Name == "hello.txt");

			// 验证内置 local 协议未被劫持
			Assert.False(PluginManagerService.Instance.IsDeclaredPluginScheme("local"));
			Assert.Null(PluginManagerService.Instance.TryResolveLazyVfsProvider("local"));
		} finally {
			PluginManagerService.Instance.ResetForTesting();
			AppSettingsService.Instance.Model.EnablePluginSystem = origEnabled;
			AppSettingsService.Instance.Model.DisabledPluginIds = origDisabled;
			DeleteDirectoryForce(tempRoot);
		}
	}

	[Fact]
	public async Task CircuitBreaker_IsolatesFaultingPluginAndMalformedManifest() {
		string tempRoot = CreateTempDir();
		bool origEnabled = AppSettingsService.Instance.Model.EnablePluginSystem;
		try {
			AppSettingsService.Instance.Model.EnablePluginSystem = true;
			string pluginsRoot = Path.Combine(tempRoot, "Plugins");
			string badDir = Path.Combine(pluginsRoot, "broken.manifest");
			Directory.CreateDirectory(badDir);
			File.WriteAllText(Path.Combine(badDir, "plugin.json"), "{ invalid json!!!", new UTF8Encoding(false));

			PluginManagerService.Instance.InitializeOnStartup([], [pluginsRoot]);

			// 损坏的清单仅熔断自己，不拖垮宿主
			PluginDescriptor badDesc = Assert.Single(PluginManagerService.Instance.GetPlugins(), p => p.Id == "broken.manifest");
			Assert.Equal(PluginRuntimeState.Faulted, badDesc.State);
			Assert.False(string.IsNullOrEmpty(badDesc.LastErrorMessage));

			// 注册连续抛异常的核心插件 -> 连续 3 次自动熔断并卸载
			PluginManifestModel boomManifest = new() {
				Id = "test.boom",
				Name = "故障模拟插件",
				Version = "0.1.0",
				Activation = new PluginActivationManifestModel { Extensions = [".boom"], EagerUi = true },
			};
			PluginManagerService.Instance.RegisterInMemoryPluginForTesting(boomManifest, static () => new FaultyPreviewPlugin());

			string boomFile = Path.Combine(tempRoot, "crash.boom");
			File.WriteAllText(boomFile, "test");
			FileEntry entry = new("crash.boom", boomFile, ".boom", FileEntryKind.File, FileAttributes.Normal, 4, DateTime.UtcNow, DateTime.UtcNow);

			for (int i = 0; i < PluginManagerService.MaxConsecutiveFailures; i++) {
				FilePreviewSnapshot fallback = await FilePreviewService.Instance.BuildPreviewAsync(entry);
				Assert.NotEqual(FilePreviewKind.Error, fallback.Kind);
			}

			PluginDescriptor tripped = Assert.Single(PluginManagerService.Instance.GetPlugins(), p => p.Id == "test.boom");
			Assert.Equal(PluginRuntimeState.Faulted, tripped.State);
			Assert.Contains("simulated boom", tripped.LastErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

			// 重试加载后可恢复
			PluginManagerService.Instance.RetryOrReloadPlugin("test.boom");
			PluginDescriptor retried = Assert.Single(PluginManagerService.Instance.GetPlugins(), p => p.Id == "test.boom");
			Assert.Equal(PluginRuntimeState.Active, retried.State);
			Assert.Equal(0, retried.ConsecutiveFailures);
		} finally {
			PluginManagerService.Instance.ResetForTesting();
			AppSettingsService.Instance.Model.EnablePluginSystem = origEnabled;
			DeleteDirectoryForce(tempRoot);
		}
	}

	[Fact]
	public void SafeMode_SkipsAllPlugins_AndExplorerLocationPluginTabAndSettingsSearchWork() {
		string tempRoot = CreateTempDir();
		try {
			string pluginsRoot = Path.Combine(tempRoot, "Plugins");
			Directory.CreateDirectory(pluginsRoot);
			_ = PluginManagerService.Instance.ScaffoldSamplePlugin(pluginsRoot);

			// 1. --safe-mode 跳过所有插件加载
			PluginManagerService.Instance.InitializeOnStartup(["--safe-mode", @"C:\Windows"], [pluginsRoot]);
			Assert.True(PluginManagerService.Instance.IsSafeMode);
			Assert.True(PluginManagerService.ContainsSafeModeArgument(["--safe-mode"]));

			PluginDescriptor skipped = Assert.Single(PluginManagerService.Instance.GetPlugins(), p => p.Id == "sample.quick-toolkit");
			Assert.Equal(PluginRuntimeState.SafeModeSkipped, skipped.State);
			Assert.Equal("plaintext", SyntaxHighlightingEngine.Instance.DetectLanguage("todo.sfenote", ".sfenote"));

			// 2. plugin:// 标签页寻址往返解析且零 · 符号
			ExplorerLocation tabLoc = ExplorerLocation.CreatePluginTab("demo-panel", "workspace/sub", "mode=1");
			Assert.True(tabLoc.IsPluginLocation);
			Assert.Equal("demo-panel", tabLoc.PluginTabTypeId);
			Assert.Equal("workspace/sub", tabLoc.PluginTabSubPath);
			Assert.True(ExplorerLocation.TryParse(tabLoc.AddressText, out ExplorerLocation parsedTab));
			Assert.True(parsedTab.IsPluginLocation);
			Assert.Equal(tabLoc.PluginTabTypeId, parsedTab.PluginTabTypeId);
			Assert.Equal(tabLoc.Query, parsedTab.Query);
			Assert.DoesNotContain('·', parsedTab.DisplayName);

			// 3. 设置页搜索关键字命中「插件扩展」
			SettingsDialogViewModel settingsVm = new();
			settingsVm.SearchFilterText = "插件";
			Assert.Contains(settingsVm.VisibleNavigationNodes, n => !n.IsGroupHeader && n.Key == SettingsCategoryKeys.Plugins);
			settingsVm.SearchFilterText = "安全模式";
			Assert.Contains(settingsVm.VisibleNavigationNodes, n => !n.IsGroupHeader && n.Key == SettingsCategoryKeys.Plugins);
			settingsVm.SearchFilterText = "SDK";
			Assert.Contains(settingsVm.VisibleNavigationNodes, n => !n.IsGroupHeader && n.Key == SettingsCategoryKeys.Plugins);
		} finally {
			PluginManagerService.Instance.ResetForTesting();
			DeleteDirectoryForce(tempRoot);
		}
	}

	private sealed class FaultyPreviewPlugin : ISfePlugin, IFilePreviewPlugin {
		public string Id => "test.boom";
		public IReadOnlyList<string> SupportedExtensions => [".boom"];

		public void Initialize(ISfePluginHostContext context) => context.RegisterFilePreviewProvider(this);

		public bool CanPreview(PluginFileItem item) => true;

		public Task<PluginPreviewResult?> BuildPreviewAsync(PluginFileItem item, CancellationToken cancellationToken = default) =>
			throw new InvalidOperationException("simulated boom");

		public void Dispose() {
		}
	}

	private static string CreateTempDir() {
		string path = Path.Combine(Path.GetTempPath(), $"SfePluginTest_{Guid.NewGuid():N}");
		_ = Directory.CreateDirectory(path);
		return path;
	}

	private static void DeleteDirectoryForce(string path) {
		if (!Directory.Exists(path)) {
			return;
		}
		try {
			foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)) {
				FileAttributes attrs = File.GetAttributes(file);
				if ((attrs & FileAttributes.ReadOnly) != 0) {
					File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
				}
			}
			Directory.Delete(path, recursive: true);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}
}
