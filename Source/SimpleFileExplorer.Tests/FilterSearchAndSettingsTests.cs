using RW.Icons;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.ViewModels;
using SimpleFileExplorer.Views.Dialogs;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class FilterSearchAndSettingsTests {
	[Fact]
	public void FileQueryMatcher_MatchesSubstringsMultiTokenAndWildcardGlobs() {
		FileQueryMatcher sub = new("road");
		Assert.True(sub.IsMatch("ROADMAP.md"));
		Assert.False(sub.IsMatch("README.md"));

		FileQueryMatcher multiAnd = new("main xaml");
		Assert.True(multiAnd.IsMatch("MainWindow.xaml.cs"));
		Assert.False(multiAnd.IsMatch("MainWindowViewModel.cs"));

		FileQueryMatcher semiOr = new(".json; .ps1");
		Assert.True(semiOr.IsMatch("appsettings.json"));
		Assert.True(semiOr.IsMatch("deploy.ps1"));
		Assert.False(semiOr.IsMatch("Program.cs"));

		FileQueryMatcher wildcard = new("*.cs;report_202?.pdf");
		Assert.True(wildcard.IsMatch("ExplorerDetailsView.cs"));
		Assert.True(wildcard.IsMatch("Report_2026.pdf"));
		Assert.False(wildcard.IsMatch("Report_20260.pdf"));
		Assert.False(wildcard.IsMatch("MainWindow.xaml"));
	}

	[Fact]
	public async Task RecursiveFileSearchService_StreamsNestedHitsRespectsHiddenGateAndSupportsCancellation() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M6_Search_" + Guid.NewGuid().ToString("N"));
		string deepDir = Path.Combine(sandbox, "Level1", "Level2", "Level3");
		_ = Directory.CreateDirectory(deepDir);

		string visibleCs1 = Path.Combine(sandbox, "Level1", "AlphaService.cs");
		string visibleCs2 = Path.Combine(deepDir, "BetaEngine.cs");
		string hiddenCs = Path.Combine(deepDir, ".HiddenProbe.cs");

		await File.WriteAllTextAsync(visibleCs1, "// alpha");
		await File.WriteAllTextAsync(visibleCs2, "// beta");
		await File.WriteAllTextAsync(hiddenCs, "// hidden");
		File.SetAttributes(hiddenCs, FileAttributes.Hidden);

		for (int i = 0; i < 40; i++) {
			await File.WriteAllTextAsync(Path.Combine(deepDir, $"BulkItem_{i:D2}.txt"), "data");
		}

		try {
			List<FileEntry> visibleHits = [];
			RecursiveSearchSummary summaryNoHidden = await RecursiveFileSearchService.Instance.SearchDirectoryStreamingAsync(
				sandbox,
				new FileQueryMatcher("*.cs"),
				new RecursiveSearchOptions(IncludeHidden: false, IncludeProtectedSystem: false),
				batch => visibleHits.AddRange(batch.NewMatches)
			);

			Assert.False(summaryNoHidden.WasCancelled);
			Assert.Equal(2, summaryNoHidden.TotalMatchedCount);
			Assert.Equal(2, visibleHits.Count);

			List<FileEntry> withHiddenHits = [];
			RecursiveSearchSummary summaryWithHidden = await RecursiveFileSearchService.Instance.SearchDirectoryStreamingAsync(
				sandbox,
				new FileQueryMatcher("*.cs"),
				new RecursiveSearchOptions(IncludeHidden: true, IncludeProtectedSystem: false),
				batch => withHiddenHits.AddRange(batch.NewMatches)
			);
			Assert.Equal(3, summaryWithHidden.TotalMatchedCount);
			Assert.Equal(3, withHiddenHits.Count);

			// 验证在首批发回时触发 CancellationTokenSource 能毫秒级中止后续扫描
			using CancellationTokenSource cts = new();
			int callbackCount = 0;
			RecursiveSearchSummary cancelledSummary = await RecursiveFileSearchService.Instance.SearchDirectoryStreamingAsync(
				sandbox,
				new FileQueryMatcher("BulkItem_*.txt"),
				new RecursiveSearchOptions(BatchFlushIntervalMs: 30, BatchFlushCountThreshold: 16),
				_ => {
					callbackCount++;
					cts.Cancel();
				},
				cts.Token
			);

			Assert.True(cancelledSummary.WasCancelled);
			Assert.True(callbackCount >= 1);
		} finally {
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public async Task MainWindowViewModel_LiveFilterRecursiveSearchColumnSwitchAndOpenContainingFolder() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M6_Vm_" + Guid.NewGuid().ToString("N"));
		string nestedCore = Path.Combine(sandbox, "src", "core");
		_ = Directory.CreateDirectory(nestedCore);

		await File.WriteAllTextAsync(Path.Combine(sandbox, "readme.md"), "# doc");
		await File.WriteAllTextAsync(Path.Combine(sandbox, "config.json"), "{}");
		await File.WriteAllTextAsync(Path.Combine(sandbox, "build.ps1"), "Write-Host ok");
		string deepTarget = Path.Combine(nestedCore, "DeepKernel.cs");
		await File.WriteAllTextAsync(deepTarget, "class DeepKernel {}");

		using MainWindowViewModel vm = MainWindowViewModel.CreateSingleTab(sandbox);

		try {
			await vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(sandbox), recordHistory: false, syncTree: false);
			Assert.Equal(4, vm.CurrentEntries.Length);
			Assert.Equal(DetailsColumnMode.NormalDirectory, vm.ColumnLayout.Mode);

			// 1. 当前目录毫秒级实时过滤（Live Filter）与清空恢复
			vm.ApplyLiveFilterToActiveTab("*.json;*.ps1");
			Assert.Equal(2, vm.CurrentEntries.Length);
			Assert.True(vm.HasFilterOrSearchBadge);
			Assert.Equal(DetailsColumnMode.NormalDirectory, vm.ColumnLayout.Mode);

			vm.ClearFilterOrExitSearch();
			Assert.Equal(4, vm.CurrentEntries.Length);
			Assert.False(vm.HasFilterOrSearchBadge);

			// 2. 异步流式递归子目录搜索：自动切入 SearchResults 列布局（含“所在路径”列）
			await vm.StartRecursiveSearchInActiveTabAsync("DeepKernel");
			Assert.True(vm.IsShowingSearchResults);
			Assert.False(vm.IsSearchRunning);
			Assert.Equal(DetailsColumnMode.SearchResults, vm.ColumnLayout.Mode);
			Assert.Contains(vm.ColumnLayout.VisibleColumns, c => c.Kind == DetailsColumnKind.ParentPath);
			Assert.Single(vm.CurrentEntries);
			Assert.Equal(deepTarget, vm.CurrentEntries[0].FullPath, ignoreCase: true);

			// 3. 右键“在新标签页打开所在文件夹并选中”：新标签进入 src\core 并精准选中 DeepKernel.cs，原搜索标签保持不变
			ExplorerTabViewModel searchTab = vm.ActiveTab!;
			vm.OpenContainingFolderAndSelect(vm.CurrentEntries[0], inNewTab: true);

			for (int i = 0; i < 40 && (!vm.ActiveTab!.HasLoadedOnce || vm.ActiveTab.IsLoading); i++) {
				await Task.Delay(25);
			}

			Assert.Equal(2, vm.Tabs.Count);
			Assert.NotSame(searchTab, vm.ActiveTab);
			Assert.Equal(ExplorerLocation.FromLocalPath(nestedCore), vm.CurrentLocation);
			Assert.Equal(DetailsColumnMode.NormalDirectory, vm.ColumnLayout.Mode);
			Assert.Equal(deepTarget, vm.ActiveTab!.GetFocusedItemPath(), ignoreCase: true);

			// 切回原搜索标签页，搜索结果与“所在路径”列依然完整保留
			vm.ActivateTab(searchTab);
			Assert.True(vm.IsShowingSearchResults);
			Assert.Equal(DetailsColumnMode.SearchResults, vm.ColumnLayout.Mode);
			Assert.Single(vm.CurrentEntries);
		} finally {
			vm.Dispose();
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public void SettingsDialogViewModel_MapsOptionsSupportsLiveApplyAndProducesResultOnConfirm() {
		AppSettingsModel? liveApplied = null;
		AppSettingsModel source = AppSettingsModel.CreateWithDefaults();
		source.Theme = AppTheme.Dark;
		source.ListFontSize = 14;
		source.ShowHiddenItems = false;
		source.ShowProtectedSystemFiles = false;
		source.ConfirmDragDrop = true;
		source.DefaultTerminal = TerminalKind.WindowsTerminal;
		SettingsDialogParameter param = new(
			SourceSettings: source,
			ApplyCallback: snap => liveApplied = snap
		);

		SettingsDialogViewModel dialogVm = new();
		dialogVm.InitializeDialogCommands();
		((SimpleFileExplorer.Framework.Mvvm.ISupportParentViewModel)dialogVm).ParentViewModel = new object();
		((SimpleFileExplorer.Framework.Mvvm.ISupportParameter)dialogVm).Parameter = param;

		Assert.Equal(AppTheme.Dark, dialogVm.SelectedTheme);
		Assert.Equal(14, dialogVm.SelectedFontSize);
		Assert.Equal(TerminalKind.WindowsTerminal, dialogVm.SelectedTerminal);

		// 初始未修改任何设置时，“应用”按钮与命令均处于禁用状态；切换分类或搜索不触发未保存状态
		Assert.False(dialogVm.HasPendingChanges);
		Assert.False(dialogVm.DialogCommands[0].IsEnabled);
		Assert.False(dialogVm.ApplyCommand.CanExecute(null));
		dialogVm.SelectedCategoryKey = SettingsCategoryKeys.About;
		dialogVm.SearchFilterText = "主题";
		dialogVm.SearchFilterText = string.Empty;
		Assert.False(dialogVm.HasPendingChanges);
		Assert.False(dialogVm.DialogCommands[0].IsEnabled);

		// 修改设置再改回原值，“应用”自动恢复禁用；修改子项（如日志分类、边距微调、规则勾选）也会即时启用“应用”
		dialogVm.SelectedTheme = AppTheme.Light;
		Assert.True(dialogVm.HasPendingChanges);
		Assert.True(dialogVm.DialogCommands[0].IsEnabled);
		dialogVm.SelectedTheme = AppTheme.Dark;
		Assert.False(dialogVm.HasPendingChanges);
		Assert.False(dialogVm.DialogCommands[0].IsEnabled);

		dialogVm.LogCategoryItems[0].IsEnabled = !dialogVm.LogCategoryItems[0].IsEnabled;
		Assert.True(dialogVm.HasPendingChanges);
		dialogVm.LogCategoryItems[0].IsEnabled = !dialogVm.LogCategoryItems[0].IsEnabled;
		Assert.False(dialogVm.HasPendingChanges);

		dialogVm.AddCustomHideRuleCommand.Execute(null);
		Assert.True(dialogVm.HasPendingChanges);
		dialogVm.CustomHideRules[^1].DeleteSelfCommand.Execute(null);
		Assert.False(dialogVm.HasPendingChanges);

		dialogVm.SelectedTheme = AppTheme.Light;
		dialogVm.SelectedFontSize = 18;
		dialogVm.ShowHiddenItems = true;
		dialogVm.ConfirmDragDrop = false;
		dialogVm.SelectedTerminal = TerminalKind.PowerShell;
		Assert.True(dialogVm.HasPendingChanges);
		Assert.True(dialogVm.DialogCommands[0].IsEnabled);

		// 点击“应用”不关闭窗口（CloseWindow == false），立即触发实时回调，并将当前快照重置为新基线使“应用”重新禁用
		DialogCommandResult applyResult = new();
		dialogVm.ApplyCommand.Execute(applyResult);
		Assert.False(applyResult.CloseWindow);
		Assert.Null(applyResult.DialogResultFlag);
		Assert.NotNull(liveApplied);
		Assert.Equal(AppTheme.Light, liveApplied!.Theme);
		Assert.False(dialogVm.HasPendingChanges);
		Assert.False(dialogVm.DialogCommands[0].IsEnabled);
		Assert.False(dialogVm.ApplyCommand.CanExecute(null));

		// 点击“确定”关闭窗口并写入最终 Result
		DialogCommandResult cmdResult = new();
		dialogVm.ConfirmCommand.Execute(cmdResult);

		Assert.True(cmdResult.CloseWindow);
		Assert.True(cmdResult.DialogResultFlag);
		Assert.NotNull(param.Result);
		Assert.Equal(AppTheme.Light, param.Result!.Theme);
		Assert.Equal(18, param.Result.ListFontSize);
		Assert.True(param.Result.ShowHiddenItems);
		Assert.False(param.Result.ConfirmDragDrop);
		Assert.Equal(TerminalKind.PowerShell, param.Result.DefaultTerminal);
	}

	[Fact]
	public void SettingsDialogViewModel_NavigationTreeExpanderAndActiveTreeLinesWorkCorrectly() {
		SettingsDialogViewModel vm = new();
		// 默认全部展开：4 个分组头 (Browsing / Appearance / FilesAndSearch / ControlAndSystem: 5-4-4-6) + 19 个子页 = 23 个节点
		Assert.Equal(23, vm.VisibleNavigationNodes.Count);

		// 切换到“大小与排序”（Browsing 组第 4 个子项，可见索引 4；该组末尾第 5 个子项为“缩略图”，可见索引 5）
		vm.SelectedCategoryKey = SettingsCategoryKeys.SizeAndSort;
		SettingsNavNode browsingGroup = vm.VisibleNavigationNodes[0];
		SettingsNavNode leaf0 = vm.VisibleNavigationNodes[1];
		SettingsNavNode leafTabs = vm.VisibleNavigationNodes[2];
		SettingsNavNode leafSelected = vm.VisibleNavigationNodes[4];
		SettingsNavNode leafLastInBrowsing = vm.VisibleNavigationNodes[5];
		SettingsNavNode appearanceGroup = vm.VisibleNavigationNodes[6];
		SettingsNavNode filesGroup = vm.VisibleNavigationNodes[11];
		SettingsNavNode controlGroup = vm.VisibleNavigationNodes[16];
		SettingsNavNode aboutLeafLastInControl = vm.VisibleNavigationNodes[22];

		Assert.True(browsingGroup.IsGroupHeader);
		Assert.Equal("Browsing", browsingGroup.GroupKey);
		Assert.True(browsingGroup.IsExpanded);
		Assert.True(browsingGroup.ContainsSelectedChild);
		Assert.Equal(SettingsCategoryKeys.Tabs, leafTabs.Key);
		Assert.True(appearanceGroup.IsGroupHeader);
		Assert.Equal("Appearance", appearanceGroup.GroupKey);
		Assert.True(filesGroup.IsGroupHeader);
		Assert.Equal("FilesAndSearch", filesGroup.GroupKey);
		Assert.True(controlGroup.IsGroupHeader);
		Assert.Equal("ControlAndSystem", controlGroup.GroupKey);
		Assert.Equal(SettingsCategoryKeys.About, aboutLeafLastInControl.Key);
		Assert.True(aboutLeafLastInControl.IsLastInGroup);

		// L 型激活树状线：第 0 项上下全亮、横支不亮；选中项上竖与横支亮、下竖不亮；末尾项 IsLastInGroup 为 true
		Assert.True(leaf0.IsTreeTopLineActive);
		Assert.True(leaf0.IsTreeBottomLineActive);
		Assert.False(leaf0.IsTreeBranchTickActive);

		Assert.True(leafSelected.IsSelected);
		Assert.True(leafSelected.IsTreeTopLineActive);
		Assert.False(leafSelected.IsTreeBottomLineActive);
		Assert.True(leafSelected.IsTreeBranchTickActive);
		Assert.False(leafSelected.IsLastInGroup);

		Assert.False(leafLastInBrowsing.IsTreeTopLineActive);
		Assert.True(leafLastInBrowsing.IsLastInGroup);

		// 折叠 Browsing 组（隐藏 5 个子项）后剩余 23 - 5 = 18 节点，且 Browsing 头仍保留 ContainsSelectedChild 提示
		vm.ToggleGroupExpandCommand.Execute("Browsing");
		Assert.Equal(18, vm.VisibleNavigationNodes.Count);
		Assert.False(vm.VisibleNavigationNodes[0].IsExpanded);
		Assert.True(vm.VisibleNavigationNodes[0].ContainsSelectedChild);

		// 输入搜索词时自动临时展开命中分组（测试跨 4 个分组的新老关键词检索），清空搜索词后恢复折叠态
		vm.SearchFilterText = "Shift+F5";
		Assert.Equal(2, vm.VisibleNavigationNodes.Count);
		Assert.True(vm.VisibleNavigationNodes[0].IsExpanded);

		vm.SearchFilterText = "路径别名";
		Assert.Equal(2, vm.VisibleNavigationNodes.Count);
		Assert.Equal(SettingsCategoryKeys.PathAliases, vm.VisibleNavigationNodes[1].Key);

		vm.SearchFilterText = "隐藏规则";
		Assert.Equal(2, vm.VisibleNavigationNodes.Count);
		Assert.Equal(SettingsCategoryKeys.CustomHideRules, vm.VisibleNavigationNodes[1].Key);

		vm.SearchFilterText = "系统图标";
		Assert.Equal(2, vm.VisibleNavigationNodes.Count);
		Assert.Equal(SettingsCategoryKeys.IconRules, vm.VisibleNavigationNodes[1].Key);

		vm.SearchFilterText = "置顶按钮";
		Assert.Equal(2, vm.VisibleNavigationNodes.Count);
		Assert.Equal(SettingsCategoryKeys.ThemeAndFont, vm.VisibleNavigationNodes[1].Key);

		vm.SearchFilterText = "GitHub";
		Assert.Equal(2, vm.VisibleNavigationNodes.Count);
		Assert.Equal(SettingsCategoryKeys.About, vm.VisibleNavigationNodes[1].Key);

		vm.SearchFilterText = string.Empty;
		Assert.Equal(18, vm.VisibleNavigationNodes.Count);
		Assert.False(vm.VisibleNavigationNodes[0].IsExpanded);

		// 检索「欢迎页」命中 Browsing 组内的独立「标签页」页面并自动展开该组
		vm.SearchFilterText = "欢迎页";
		Assert.Equal(2, vm.VisibleNavigationNodes.Count);
		Assert.Equal(SettingsCategoryKeys.Tabs, vm.VisibleNavigationNodes[1].Key);
		vm.SearchFilterText = string.Empty;
		Assert.Equal(23, vm.VisibleNavigationNodes.Count);
		Assert.True(vm.VisibleNavigationNodes[0].IsExpanded);
	}

	[Fact]
	public void SettingsDialogViewModel_AboutPageThemeSwitchAndThemedMessageBoxRoutingWorkCorrectly() {
		SettingsDialogViewModel vm = new() {
			SelectedCategoryKey = SettingsCategoryKeys.About,
		};

		Assert.Equal(System.Windows.Visibility.Visible, vm.PageAboutVisibility);
		Assert.False(string.IsNullOrWhiteSpace(vm.AboutInformationalVersion));
		Assert.False(string.IsNullOrWhiteSpace(vm.AboutFileVersion));
		Assert.Equal(8, vm.AboutEnvironmentItems.Count);
		Assert.Equal(6, vm.AboutPathItems.Count);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Settings_Item_Locate, vm.AboutPathItems[0].OpenActionLabel);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Settings_Item_Locate, vm.AboutPathItems[1].OpenActionLabel);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Ctx_Open, vm.AboutPathItems[2].OpenActionLabel);

		vm.CustomThumbnailCacheDirectory = @"D:\CustomThumbCache";
		vm.RefreshAboutEnvironmentSnapshot();
		Assert.Equal(@"D:\CustomThumbCache", vm.AboutPathItems[4].TargetPath);

		string diagText = vm.BuildAboutDiagnosticSummaryText();
		Assert.Contains("Simple File Explorer", diagText);
		Assert.Contains(SimpleFileExplorer.Framework.Configs.AppConfig.GitHubRepoUrl, diagText);
		Assert.Contains("[Environment]", diagText);
		Assert.Contains("[Paths]", diagText);

		// ThemedMessageBox 安全关闭语义与 MessageBoxServiceEx 接管校验
		Assert.Equal(
			System.Windows.MessageBoxResult.No,
			SimpleFileExplorer.Framework.Controls.ThemedMessageBox.ResolveCancelOrCloseResult(System.Windows.MessageBoxButton.YesNo)
		);
		Assert.Equal(
			System.Windows.MessageBoxResult.Cancel,
			SimpleFileExplorer.Framework.Controls.ThemedMessageBox.ResolveCancelOrCloseResult(System.Windows.MessageBoxButton.OKCancel)
		);
		Assert.Equal(
			System.Windows.MessageBoxResult.No,
			SimpleFileExplorer.Framework.Controls.ThemedMessageBox.ResolveDefaultResult(
				System.Windows.MessageBoxButton.YesNo,
				System.Windows.MessageBoxResult.No
			)
		);

		List<(string Text, System.Windows.MessageBoxButton Button, System.Windows.MessageBoxImage Icon, System.Windows.MessageBoxResult Default)> capturedCalls = [];
		try {
			SimpleFileExplorer.Framework.Controls.ThemedMessageBox.TestOverrideHandler = (txt, _, btn, ico, def) => {
				capturedCalls.Add((txt, btn, ico, def));
				return btn == System.Windows.MessageBoxButton.YesNo
					? System.Windows.MessageBoxResult.Yes
					: System.Windows.MessageBoxResult.OK;
			};

			SimpleFileExplorer.Framework.ViewModelServices.MessageBoxServiceEx svc = new();
			Assert.True(svc.ShowYesNoWarning("清除 4,293 条缓存？"));
			svc.ShowError("操作失败");

			Assert.Equal(2, capturedCalls.Count);
			Assert.Equal(System.Windows.MessageBoxButton.YesNo, capturedCalls[0].Button);
			Assert.Equal(System.Windows.MessageBoxImage.Warning, capturedCalls[0].Icon);
			Assert.Equal(System.Windows.MessageBoxResult.No, capturedCalls[0].Default);
			Assert.Equal(System.Windows.MessageBoxImage.Error, capturedCalls[1].Icon);
		} finally {
			SimpleFileExplorer.Framework.Controls.ThemedMessageBox.TestOverrideHandler = null;
		}

		// 直接设置外观主题校验
		AppTheme origTheme = SimpleFileExplorer.Framework.Services.AppSettingsService.Instance.Model.Theme;
		try {
			using MainWindowViewModel mainVm = MainWindowViewModel.CreateSingleTab(null);
			mainVm.SetAppTheme(AppTheme.Light);
			Assert.Equal(AppTheme.Light, SimpleFileExplorer.Framework.Services.ThemeManager.Instance.Theme);
			Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Menu_ThemeLight, mainVm.CurrentThemeLabel);

			mainVm.SetAppTheme(AppTheme.System);
			Assert.Equal(AppTheme.System, SimpleFileExplorer.Framework.Services.ThemeManager.Instance.Theme);
			Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Menu_ThemeSystem, mainVm.CurrentThemeLabel);
		} finally {
			SimpleFileExplorer.Framework.Services.ThemeManager.Instance.SetTheme(origTheme);
			SimpleFileExplorer.Framework.Services.AppSettingsService.Instance.Model.Theme = origTheme;
			SimpleFileExplorer.Framework.Services.AppSettingsService.Instance.SaveSettings();
		}
	}

	[Fact]
	public void SettingsDialogViewModel_CustomHideRulesAndTitleBarPinRoundTrip() {
		AppSettingsModel? applied = null;
		AppSettingsModel source = AppSettingsModel.CreateWithDefaults();
		source.Theme = AppTheme.Dark;
		source.ListFontSize = 14;
		source.ShowHiddenItems = false;
		source.ShowProtectedSystemFiles = false;
		source.ConfirmDragDrop = true;
		source.DefaultTerminal = TerminalKind.WindowsTerminal;
		source.ShowTopmostButtonInTitleBar = true;
		source.EnableCustomHideRules = true;
		source.CustomHideRules = CustomHideRuleModel.CreateDefaultRules();
		SettingsDialogParameter param = new(
			SourceSettings: source,
			InitialCategoryKey: SettingsCategoryKeys.CustomHideRules,
			ApplyCallback: r => applied = r
		);

		SettingsDialogViewModel vm = new();
		vm.InitializeDialogCommands();
		((SimpleFileExplorer.Framework.Mvvm.ISupportParentViewModel)vm).ParentViewModel = new object();
		((SimpleFileExplorer.Framework.Mvvm.ISupportParameter)vm).Parameter = param;

		Assert.Equal(System.Windows.Visibility.Visible, vm.PageCustomHideRulesVisibility);
		Assert.True(vm.EnableCustomHideRules);
		Assert.True(vm.ShowTopmostButtonInTitleBar);
		Assert.Equal(4, vm.CustomHideRules.Count);

		// 新增一条正则隐藏规则并测试非法正则实时校验与修正
		vm.AddCustomHideRuleCommand.Execute(null);
		Assert.Equal(5, vm.CustomHideRules.Count);
		CustomHideRuleItemViewModel added = vm.CustomHideRules[^1];
		added.Name = "自定义缓存目录";
		added.TargetKind = SearchTargetKind.DirectoriesOnly;
		added.UseRegex = true;
		added.Expression = "([unclosed";
		Assert.True(added.HasRegexError);
		Assert.NotEmpty(added.RegexErrorMessage);

		added.Expression = "^_cache_";
		Assert.False(added.HasRegexError);
		vm.ShowTopmostButtonInTitleBar = false;

		DialogCommandResult applyResult = new();
		vm.ApplyCommand.Execute(applyResult);
		Assert.NotNull(applied);
		Assert.False(applied!.ShowTopmostButtonInTitleBar);

		DialogCommandResult cmdResult = new();
		vm.ConfirmCommand.Execute(cmdResult);
		Assert.True(cmdResult.CloseWindow);
		Assert.NotNull(param.Result);
		Assert.False(param.Result!.ShowTopmostButtonInTitleBar);
		Assert.True(param.Result.EnableCustomHideRules);
		Assert.NotNull(param.Result.CustomHideRules);
		Assert.Equal(5, param.Result.CustomHideRules!.Count);
		Assert.Equal("^_cache_", param.Result.CustomHideRules[^1].Expression);
		Assert.Equal(SearchTargetKind.DirectoriesOnly, param.Result.CustomHideRules[^1].TargetKind);
		Assert.True(param.Result.CustomHideRules[^1].UseRegex);
	}

	[Fact]
	public void AppSettingsModel_CloneDeepIsolatesMutableCollections_AndTabViewStateRoundTrips() {
		AppSettingsModel orig = AppSettingsModel.CreateWithDefaults();
		orig.FolderViewRules = [
			new FolderViewRuleModel { Id = "r1", Name = "Rule1", Pattern = @"C:\Demo" },
		];
		orig.CustomShortcuts["test.action"] = new ShortcutBindingModel { Primary = "Ctrl+Alt+K" };
		AppSettingsModel clone = orig.Clone();
		clone.FolderViewRules[0].Name = "Mutated";
		clone.CustomShortcuts["test.action"].Primary = "F9";
		clone.ColorFilterRules.Clear();
		Assert.Equal("Rule1", orig.FolderViewRules[0].Name);
		Assert.Equal("Ctrl+Alt+K", orig.CustomShortcuts["test.action"].Primary);
		Assert.NotEmpty(orig.ColorFilterRules);

		ExplorerTabViewModel srcTab = new(ExplorerLocation.FromLocalPath(@"C:\Demo")) {
			ViewMode = SimpleFileExplorer.Framework.FileSystem.ExplorerViewMode.Waterfall,
			WaterfallBaseSize = 260,
			WaterfallOrientation = SimpleFileExplorer.Framework.Enums.WaterfallOrientation.Vertical,
			WaterfallLabelMode = SimpleFileExplorer.Framework.Enums.WaterfallLabelMode.AlwaysBottom,
			ThumbnailStretchMode = ThumbnailStretchMode.Uniform,
			HasExplicitWaterfallOptionsOverride = true,
			HasExplicitThumbnailStretchOverride = true,
			HasAdHocViewTweaks = true,
			IsBranchViewActive = true,
			BranchIncludeFolders = false,
			BranchIncludeFoldersUserOverride = true,
			BranchMaxDepth = 3,
			BranchIncludeArchives = true,
			FilterOrSearchQuery = "webp",
			DirectoryColumnSnapshots = [new SimpleFileExplorer.Framework.FileSystem.ColumnStateSnapshot(SimpleFileExplorer.Framework.FileSystem.DetailsColumnKind.Name, 290, true)],
			BranchColumnSnapshots = [new SimpleFileExplorer.Framework.FileSystem.ColumnStateSnapshot(SimpleFileExplorer.Framework.FileSystem.DetailsColumnKind.ParentPath, 310, true)],
		};
		SimpleFileExplorer.ViewModels.TabViewStateSnapshot snap = srcTab.ExportViewStateSnapshot();
		ExplorerTabViewModel dstTab = new(ExplorerLocation.FromLocalPath(@"C:\Demo"));
		dstTab.ApplyViewStateSnapshot(snap);
		Assert.Equal(SimpleFileExplorer.Framework.FileSystem.ExplorerViewMode.Waterfall, dstTab.ViewMode);
		Assert.Equal(260, dstTab.WaterfallBaseSize);
		Assert.Equal(SimpleFileExplorer.Framework.Enums.WaterfallOrientation.Vertical, dstTab.WaterfallOrientation);
		Assert.Equal(SimpleFileExplorer.Framework.Enums.WaterfallLabelMode.AlwaysBottom, dstTab.WaterfallLabelMode);
		Assert.Equal(ThumbnailStretchMode.Uniform, dstTab.ThumbnailStretchMode);
		Assert.True(dstTab.HasExplicitWaterfallOptionsOverride);
		Assert.True(dstTab.HasExplicitThumbnailStretchOverride);
		Assert.True(dstTab.HasAdHocViewTweaks);
		Assert.True(dstTab.IsBranchViewActive);
		Assert.False(dstTab.BranchIncludeFolders);
		Assert.Equal(3, dstTab.BranchMaxDepth);
		Assert.True(dstTab.BranchIncludeArchives);
		Assert.Equal("webp", dstTab.FilterOrSearchQuery);
		Assert.Equal(290, dstTab.DirectoryColumnSnapshots[0].Width);
		Assert.Equal(310, dstTab.BranchColumnSnapshots[0].Width);
	}

	[Fact]
	public void AppLogService_SupportsCategoryFilteringSizeRollingRetentionAndConcurrentClear() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_Logs_" + Guid.NewGuid().ToString("N"));
		string logDir = Path.Combine(sandbox, "Logs");
		string debugDir = Path.Combine(sandbox, "Debug", "Handled");
		_ = Directory.CreateDirectory(logDir);
		_ = Directory.CreateDirectory(debugDir);

		// 预置一个超过保留期（45 天前）的旧日志与一个异常快照文件
		string expiredLog = Path.Combine(logDir, "sfe-test-2020-01-01.log");
		File.WriteAllText(expiredLog, "expired");
		File.SetLastWriteTime(expiredLog, DateTime.Now.AddDays(-45));
		string dummyDump = Path.Combine(debugDir, "Handled-1.json");
		File.WriteAllText(dummyDump, "<ErrorModel/>");

		try {
			using AppLogService svc = new(logDir, Path.Combine(sandbox, "Debug"), filePrefix: "sfe-test", maxSingleFileBytes: 4200);
			svc.BindUiThread(Environment.CurrentManagedThreadId);
			svc.ApplyConfiguration(AppLogVerbosity.Info, AppLogCategory.FileOps, retentionDaysValue: 14);

			// 1) 低级别 (Debug / Trace) 与未勾选分类 (Navigation Info) 均被门控拦截，Error 穿透未勾选分类
			svc.Enqueue(AppLogSeverity.Debug, AppLogCategory.FileOps, "should_not_appear_debug");
			svc.Enqueue(AppLogSeverity.Info, AppLogCategory.Navigation, "should_not_appear_nav");
			svc.Enqueue(AppLogSeverity.Info, AppLogCategory.FileOps, "allowed_fileops_info");
			svc.Enqueue(AppLogSeverity.Error, AppLogCategory.Navigation, "critical_nav_error_bypasses_filter");

			Assert.True(svc.Flush(2000));
			Assert.False(File.Exists(expiredLog));

			IReadOnlyList<AppLogEntry> recent = svc.GetRecentEntriesSnapshot();
			Assert.Equal(2, recent.Count);
			Assert.Equal("allowed_fileops_info", recent[0].Message);
			Assert.True(recent[0].IsUiThread);
			Assert.Equal("critical_nav_error_bypasses_filter", recent[1].Message);

			// 2) 连续写入超过 4.2 KB 触发分卷 (.log -> .1.log)，且写流打开期间外部可并发读取
			string padding = new('X', 220);
			for (int i = 0; i < 24; i++) {
				svc.Enqueue(AppLogSeverity.Info, AppLogCategory.FileOps, $"bulk-{i:D2}-{padding}");
			}
			Assert.True(svc.Flush(2000));

			string[] logFiles = Directory.GetFiles(logDir, "sfe-test-*.log");
			Assert.True(logFiles.Length >= 2);
			using (FileStream concurrentRead = new(logFiles[0], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
				Assert.True(concurrentRead.Length > 0);
			}

			AppLogDiskStats statsBeforeClear = svc.QueryDiskStats();
			Assert.True(statsBeforeClear.LogFileCount >= 2);
			Assert.Equal(1, statsBeforeClear.DebugDumpCount);

			// 3) 一键清空全部日志与 Debug 快照后可无缝继续写入新日志
			svc.ClearAllLogs();
			AppLogDiskStats statsAfterClear = svc.QueryDiskStats();
			Assert.Equal(0, statsAfterClear.LogFileCount);
			Assert.Equal(0, statsAfterClear.DebugDumpCount);
			Assert.Empty(svc.GetRecentEntriesSnapshot());

			svc.Enqueue(AppLogSeverity.Info, AppLogCategory.FileOps, "fresh_after_clear");
			Assert.True(svc.Flush(2000));
			Assert.Equal(1, svc.QueryDiskStats().LogFileCount);
		} finally {
			try {
				Directory.Delete(sandbox, recursive: true);
			} catch {
			}
		}
	}

	[Fact]
	public void AppLogger_InterpolatedStringHandler_SkipsFormattingEvaluationWhenDisabled() {
		AppLogVerbosity origVerbosity = AppLogService.Instance.Verbosity;
		AppLogCategory origCategories = AppLogService.Instance.EnabledCategories;
		int origRetention = AppLogService.Instance.RetentionDays;

		try {
			int sideEffectCounter = 0;
			AppLogService.Instance.ApplyConfiguration(AppLogVerbosity.Info, AppLogCategory.FileOps, 30);

			// 级别不足（Trace / Debug < Info）：插值表达式内部参数完全不求值
			AppLogger.Trace(AppLogCategory.FileOps, $"skip_trace={++sideEffectCounter}");
			AppLogger.Debug(AppLogCategory.FileOps, $"skip_debug={++sideEffectCounter}");
			// 分类未启用（Preview 未勾选）：插值表达式内部参数同样不求值
			AppLogger.Info(AppLogCategory.Preview, $"skip_cat={++sideEffectCounter}");
			Assert.Equal(0, sideEffectCounter);

			// 命中级别 + 分类时正常求值 1 次
			AppLogger.Info(AppLogCategory.FileOps, $"hit_info={++sideEffectCounter}");
			Assert.Equal(1, sideEffectCounter);
		} finally {
			AppLogService.Instance.ApplyConfiguration(origVerbosity, origCategories, origRetention);
		}
	}

	[Fact]
	public void FileQueryMatcher_SupportsRegexCaseSensitivityHighlightSpansAndInvalidRegexGuard() {
		FileQueryMatcher regexCi = new(@"^report_\d{4}\.pdf$", useRegex: true, caseSensitive: false);
		Assert.False(regexCi.IsInvalidRegex);
		Assert.True(regexCi.IsMatch("Report_2026.pdf"));
		Assert.False(regexCi.IsMatch("Report_26.pdf"));

		List<TextHighlightSpan> spans = [];
		FileQueryMatcher regexPartial = new(@"\d{4}", useRegex: true, caseSensitive: false);
		regexPartial.CollectHighlightSpans("Log_2026_1229.txt", spans);
		Assert.Equal(2, spans.Count);
		Assert.Equal(new TextHighlightSpan(4, 4), spans[0]);
		Assert.Equal(new TextHighlightSpan(9, 4), spans[1]);

		FileQueryMatcher csWildcard = new("Main*.cs", useRegex: false, caseSensitive: true);
		Assert.True(csWildcard.IsMatch("MainWindow.cs"));
		Assert.False(csWildcard.IsMatch("mainWindow.cs"));

		FileQueryMatcher invalidRegex = new("[unclosed_group(", useRegex: true, caseSensitive: false);
		Assert.True(invalidRegex.IsInvalidRegex);
		Assert.False(invalidRegex.HasEffectiveCriteria);
		Assert.False(invalidRegex.IsMatch("anything.txt"));
	}

	[Fact]
	public async Task RecursiveFileSearchService_SupportsAdvancedFiltersContentEncodingsArchivePenetrationAndZeroHandleLeak() {
		Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
		Assert.True(RecursiveSearchFilterProfile.TryParseSizeText("16 KB", out long kb16) && kb16 == 16 * 1024L);
		Assert.True(RecursiveSearchFilterProfile.TryParseSizeText("1.5 MB", out long mb15) && mb15 == (long)(1.5 * 1024 * 1024));
		Assert.False(RecursiveSearchFilterProfile.TryParseSizeText("invalid_size", out _));

		RecursiveSearchFilterProfile inverted = new(
			SizePreset: SearchSizePreset.CustomRange,
			CustomMinSizeText: "50 MB",
			CustomMaxSizeText: "10 MB"
		);
		Assert.False(inverted.TryResolveSizeBounds(out _, out _, out string? invErr));
		Assert.NotNull(invErr);

		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_AdvSearch_" + Guid.NewGuid().ToString("N"));
		string subLevel1 = Path.Combine(sandbox, "src");
		string subLevel2 = Path.Combine(subLevel1, "deep");
		string buildNoiseDir = Path.Combine(sandbox, "node_modules", "pkg");
		_ = Directory.CreateDirectory(subLevel2);
		_ = Directory.CreateDirectory(buildNoiseDir);

		string utf8File = Path.Combine(sandbox, "root_note.txt");
		string utf16File = Path.Combine(subLevel1, "utf16_config.ini");
		string gb18030File = Path.Combine(subLevel2, "gbk_legacy.txt");
		string binaryFile = Path.Combine(subLevel1, "fake_text.dat");
		string oldLargeFile = Path.Combine(subLevel1, "archive_blob.LogData");
		string noiseFile = Path.Combine(buildNoiseDir, "bundle_match.txt");
		string zipFile = Path.Combine(subLevel1, "packaged.zip");

		// 构造跨 16KB 滑动块边界的长文本文件，确保跨块关键词不会漏检
		string crossChunkContent = new string('A', 16380) + "NEEDLE_TOKEN_ALPHA" + new string('B', 4096);
		await File.WriteAllTextAsync(utf8File, crossChunkContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
		await File.WriteAllTextAsync(utf16File, "Header\r\nNEEDLE_TOKEN_ALPHA=1\r\n", Encoding.Unicode);
		await File.WriteAllBytesAsync(gb18030File, Encoding.GetEncoding(54936).GetBytes("中文旧版编码测试 NEEDLE_TOKEN_ALPHA 结尾"));

		byte[] rawBinary = Encoding.UTF8.GetBytes("NEEDLE_TOKEN_ALPHA");
		byte[] binaryWithNull = new byte[rawBinary.Length + 8];
		binaryWithNull[2] = 0x00;
		Buffer.BlockCopy(rawBinary, 0, binaryWithNull, 8, rawBinary.Length);
		await File.WriteAllBytesAsync(binaryFile, binaryWithNull);

		await File.WriteAllTextAsync(oldLargeFile, new string('Z', 40 * 1024));
		File.SetLastWriteTime(oldLargeFile, DateTime.Now.AddDays(-60));
		await File.WriteAllTextAsync(noiseFile, "NEEDLE_TOKEN_ALPHA inside node_modules");

		using (FileStream zipFs = new(zipFile, FileMode.Create, FileAccess.Write))
		using (ZipArchive zip = new(zipFs, ZipArchiveMode.Create)) {
			ZipArchiveEntry entry = zip.CreateEntry("inner/packed_doc.txt");
			using StreamWriter sw = new(entry.Open(), Encoding.UTF8);
			await sw.WriteAsync("inside zip NEEDLE_TOKEN_ALPHA ok");
		}

		try {
			// 1) 空文件名 + 纯文件内容扫描 + 应用自定义隐藏规则 + 穿透压缩包内部：命中 UTF-8 / UTF-16 / GB18030 / Zip 内文件共 4 项，跳过含 NUL 二进制与 node_modules
			CompiledCustomHideFilter defaultHideFilter = CompiledCustomHideFilter.Compile(CustomHideRuleModel.CreateDefaultRules());
			RecursiveSearchFilterProfile contentAndArchiveProfile = new(
				ApplyCustomHideRules: true,
				SearchInsideArchives: true,
				ContentQuery: "NEEDLE_TOKEN_ALPHA"
			);
			List<FileEntry> contentHits = [];
			RecursiveSearchSummary contentSummary = await RecursiveFileSearchService.Instance.SearchDirectoryStreamingAsync(
				sandbox,
				FileQueryMatcher.MatchAll,
				new RecursiveSearchOptions(FilterProfile: contentAndArchiveProfile, CustomHideFilter: defaultHideFilter),
				b => contentHits.AddRange(b.NewMatches)
			);
			Assert.Equal(4, contentSummary.TotalMatchedCount);
			Assert.Contains(contentHits, e => string.Equals(e.Name, "root_note.txt", StringComparison.OrdinalIgnoreCase));
			Assert.Contains(contentHits, e => string.Equals(e.Name, "utf16_config.ini", StringComparison.OrdinalIgnoreCase));
			Assert.Contains(contentHits, e => string.Equals(e.Name, "gbk_legacy.txt", StringComparison.OrdinalIgnoreCase));
			Assert.Contains(contentHits, e => string.Equals(e.Name, "packed_doc.txt", StringComparison.OrdinalIgnoreCase));
			Assert.DoesNotContain(contentHits, e => string.Equals(e.Name, "fake_text.dat", StringComparison.OrdinalIgnoreCase));
			Assert.DoesNotContain(contentHits, e => string.Equals(e.Name, "bundle_match.txt", StringComparison.OrdinalIgnoreCase));

			// 1b) 自定义隐藏规则动态生效：用户自建隐藏规则排除 src 目录与 *.txt 后，即使 node_modules 不在规则内也能被正常搜到
			CompiledCustomHideFilter userCustomHide = CompiledCustomHideFilter.Compile([
				new CustomHideRuleModel { IsEnabled = true, Name = "排除 src", Expression = "src", TargetKind = SearchTargetKind.DirectoriesOnly },
				new CustomHideRuleModel { IsEnabled = true, Name = "排除根笔记", Expression = "root_note.txt", TargetKind = SearchTargetKind.FilesOnly },
			]);
			List<FileEntry> customHideHits = [];
			_ = await RecursiveFileSearchService.Instance.SearchDirectoryStreamingAsync(
				sandbox,
				FileQueryMatcher.MatchAll,
				new RecursiveSearchOptions(
					FilterProfile: new RecursiveSearchFilterProfile(ApplyCustomHideRules: true, ContentQuery: "NEEDLE_TOKEN_ALPHA"),
					CustomHideFilter: userCustomHide
				),
				b => customHideHits.AddRange(b.NewMatches)
			);
			Assert.Single(customHideHits);
			Assert.Equal("bundle_match.txt", customHideHits[0].Name);

			// 2) 深度限制 MaxDepth = 1：仅扫描顶层（root_note.txt + src + node_modules），不深入子目录
			List<FileEntry> depth1Dirs = [];
			_ = await RecursiveFileSearchService.Instance.SearchDirectoryStreamingAsync(
				sandbox,
				FileQueryMatcher.MatchAll,
				new RecursiveSearchOptions(
					FilterProfile: new RecursiveSearchFilterProfile(
						TargetKind: SearchTargetKind.DirectoriesOnly,
						MaxDepth: 1,
						ApplyCustomHideRules: true
					),
					CustomHideFilter: defaultHideFilter
				),
				b => depth1Dirs.AddRange(b.NewMatches)
			);
			Assert.Single(depth1Dirs);
			Assert.Equal("src", depth1Dirs[0].Name);

			// 3) 自定义大小 (>= 32 KB) + 时间过滤 (最近 7 天)：60 天前的 40KB 文件被时间窗口拦截
			List<FileEntry> recentLargeHits = [];
			_ = await RecursiveFileSearchService.Instance.SearchDirectoryStreamingAsync(
				sandbox,
				FileQueryMatcher.MatchAll,
				new RecursiveSearchOptions(FilterProfile: new RecursiveSearchFilterProfile(
					TargetKind: SearchTargetKind.FilesOnly,
					SizePreset: SearchSizePreset.CustomRange,
					CustomMinSizeText: "32 KB",
					DatePreset: SearchDatePreset.Last7Days
				)),
				b => recentLargeHits.AddRange(b.NewMatches)
			);
			Assert.DoesNotContain(recentLargeHits, e => string.Equals(e.Name, "archive_blob.LogData", StringComparison.OrdinalIgnoreCase));

			// 4) 验证扫描完成后全部文件与压缩包均零句柄锁死：可立即原位移动与整树删除
			string movedUtf8 = Path.Combine(sandbox, "root_note_moved.txt");
			File.Move(utf8File, movedUtf8);
			string movedZip = Path.Combine(subLevel1, "packaged_moved.zip");
			File.Move(zipFile, movedZip);
		} finally {
			if (Directory.Exists(sandbox)) {
				Directory.Delete(sandbox, recursive: true);
			}
		}
	}

	[Fact]
	public async Task MainWindowViewModel_SupportsConditionOnlySearchPerTabFilterProfileAndAdversarialRegexGuard() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_VmAdvSearch_" + Guid.NewGuid().ToString("N"));
		string childDir = Path.Combine(sandbox, "Nested");
		_ = Directory.CreateDirectory(childDir);

		await File.WriteAllTextAsync(Path.Combine(sandbox, "small.txt"), "tiny");
		string bigPath = Path.Combine(childDir, "heavy.bin");
		await File.WriteAllBytesAsync(bigPath, new byte[24 * 1024]);

		using MainWindowViewModel vm = MainWindowViewModel.CreateSingleTab(sandbox);
		try {
			await vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(sandbox), recordHistory: false, syncTree: false);
			ExplorerTabViewModel tab1 = vm.ActiveTab!;

			// 1) 为 Tab 1 设置自定义大小条件 (>= 16 KB)，然后打开 Tab 2，验证每个 Tab 的 SearchFilterProfile 独立隔离
			RecursiveSearchFilterProfile tab1Profile = new(
				TargetKind: SearchTargetKind.FilesOnly,
				SizePreset: SearchSizePreset.Small16KBTo1MB
			);
			vm.ActiveSearchFilterProfile = tab1Profile;
			Assert.Equal(SearchTargetKind.FilesOnly, tab1.SearchFilterProfile.TargetKind);

			ExplorerTabViewModel tab2 = vm.OpenNewTab(ExplorerLocation.FromLocalPath(childDir), activate: true);
			for (int i = 0; i < 40 && (!tab2.HasLoadedOnce || tab2.IsLoading); i++) {
				await Task.Delay(25);
			}
			Assert.Equal(RecursiveSearchFilterProfile.Default, vm.ActiveSearchFilterProfile);

			vm.ActivateTab(tab1);
			Assert.Equal(tab1Profile, vm.ActiveSearchFilterProfile);

			// 2) 空文件名纯条件搜索：直接按已设 Small16KBTo1MB 条件命中 heavy.bin
			await vm.StartRecursiveSearchInActiveTabAsync(string.Empty);
			Assert.True(vm.IsShowingSearchResults);
			Assert.Single(vm.CurrentEntries);
			Assert.Equal(bigPath, vm.CurrentEntries[0].FullPath, ignoreCase: true);

			vm.ClearFilterOrExitSearch();
			Assert.False(vm.IsShowingSearchResults);
			// 退出搜索结果后，该标签页预设的高级条件仍保留以便下次复用
			Assert.Equal(tab1Profile, vm.ActiveSearchFilterProfile);

			// 3) 逆流程：非法正则表达式不会卡入搜索运行态或崩溃
			vm.ActiveSearchFilterProfile = new RecursiveSearchFilterProfile(UseRegex: true);
			await vm.StartRecursiveSearchInActiveTabAsync("([broken_regex");
			Assert.False(vm.IsSearchRunning);
			Assert.False(vm.IsShowingSearchResults);
		} finally {
			vm.Dispose();
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public async Task RecursiveSearch_MidFlightEnterSupersedesPreviousQueryWithoutClobberingAndPreservesDraftInput() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_MidFlightSearch_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);

		for (int d = 0; d < 36; d++) {
			string branch = Path.Combine(sandbox, $"Branch_{d:D2}", "SubA", "SubB");
			_ = Directory.CreateDirectory(branch);
			for (int f = 0; f < 8; f++) {
				await File.WriteAllTextAsync(Path.Combine(branch, $"filler_{d}_{f}.txt"), "x");
			}
		}

		string webmA = Path.Combine(sandbox, "Branch_05", "SubA", "clip_alpha.webm");
		string webmB = Path.Combine(sandbox, "Branch_28", "SubA", "SubB", "clip_beta.webm");
		await File.WriteAllBytesAsync(webmA, [0x1A, 0x45, 0xDF, 0xA3]);
		await File.WriteAllBytesAsync(webmB, [0x1A, 0x45, 0xDF, 0xA3]);

		bool prevMft = AppSettingsService.Instance.Model.EnableNtfsMftIndex;
		AppSettingsService.Instance.Model.EnableNtfsMftIndex = false;
		using MainWindowViewModel vm = MainWindowViewModel.CreateSingleTab(sandbox);
		try {
			await vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(sandbox), recordHistory: false, syncTree: false);
			ExplorerTabViewModel tab1 = vm.ActiveTab!;
			int initialTopCount = vm.CurrentEntries.Length;
			Assert.Equal(36, initialTopCount);

			// 1) 在递归搜索态输入待搜词但尚未回车：不提前过滤当前目录，且切标签往返不会丢失已输入草稿
			vm.IsRecursiveSearchMode = true;
			vm.ActiveQueryText = ".wbem";
			Assert.Equal(initialTopCount, vm.CurrentEntries.Length);

			ExplorerTabViewModel tab2 = vm.OpenNewTab(ExplorerLocation.FromLocalPath(Path.Combine(sandbox, "Branch_00")), activate: true);
			for (int i = 0; i < 40 && (!tab2.HasLoadedOnce || tab2.IsLoading); i++) {
				await Task.Delay(20);
			}
			vm.ActivateTab(tab1);
			Assert.Equal(".wbem", vm.ActiveQueryText);

			// 2) 核心竞态回归：首轮误输 .wbem 回车还在后台流式扫描时，用户立即改为 .webm 再按回车
			// 旧的已取消搜索协程绝不能在 await 恢复后把状态覆盖回「搜索已停止，未找到匹配「.wbem」的项目」或关掉 IsSearchRunning
			Task firstSearch = vm.StartRecursiveSearchInActiveTabAsync(".wbem");
			vm.ActiveQueryText = ".webm";
			Task secondSearch = vm.StartRecursiveSearchInActiveTabAsync(".webm");
			await Task.WhenAll(firstSearch, secondSearch);

			Assert.True(vm.IsShowingSearchResults);
			Assert.False(vm.IsSearchRunning);
			Assert.Equal(".webm", vm.ActiveQueryText);
			Assert.DoesNotContain(".wbem", vm.EmptyMessage, StringComparison.OrdinalIgnoreCase);
			Assert.DoesNotContain("搜索已停止", vm.FilterOrSearchBadgeText, StringComparison.Ordinal);
			Assert.Equal(2, vm.CurrentEntries.Length);
			Assert.Contains(vm.CurrentEntries, e => string.Equals(e.FullPath, webmA, StringComparison.OrdinalIgnoreCase));
			Assert.Contains(vm.CurrentEntries, e => string.Equals(e.FullPath, webmB, StringComparison.OrdinalIgnoreCase));

			// 3) 先退回普通目录态（ContextBannerKind == None），再发起原位递归搜索：
			// 验证 WPF 绑定订阅方收到的最后一次 IsSearchBannerBusy PropertyChanged 通知值必为 true（杜绝圆环只显底轨不旋转）
			vm.ClearFilterOrExitSearch();
			Assert.Equal(ExplorerContextBannerKind.None, vm.ContextBannerKind);

			bool latestObservedBannerBusy = false;
			vm.PropertyChanged += (_, args) => {
				if (string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSearchBannerBusy), StringComparison.Ordinal)) {
					latestObservedBannerBusy = vm.IsSearchBannerBusy;
				}
			};

			TaskCompletionSource<bool> gateStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
			vm.TestSearchGateAsync = async ct => {
				_ = gateStarted.TrySetResult(true);
				await Task.Delay(Timeout.Infinite, ct);
			};
			try {
				Task thirdSearch = vm.StartRecursiveSearchInActiveTabAsync(".never_exists_ext");
				await gateStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
				Assert.True(vm.IsSearchRunning);
				Assert.Equal(ExplorerContextBannerKind.SearchResults, vm.ContextBannerKind);
				Assert.True(vm.IsSearchBannerBusy);
				Assert.True(latestObservedBannerBusy);
				Assert.Equal(System.Windows.Visibility.Visible, vm.SearchBannerSpinnerVisibility);
				vm.StopActiveSearch();
				await thirdSearch;
				Assert.False(vm.IsSearchRunning);
				Assert.False(vm.IsSearchBannerBusy);
				Assert.False(latestObservedBannerBusy);
				Assert.Equal(System.Windows.Visibility.Collapsed, vm.SearchBannerSpinnerVisibility);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Search_Badge_PrefixStopped.TrimEnd(':', ' '), vm.FilterOrSearchBadgeText, StringComparison.Ordinal);
			} finally {
				vm.TestSearchGateAsync = null;
			}

			// 4) 逆流程：退出搜索或清空输入框（Ctrl+A / Delete）绝不能把用户从递归搜索态偷偷踢回实时过滤态
			vm.ClearFilterOrExitSearch();
			Assert.True(vm.IsRecursiveSearchMode);
			Assert.False(vm.IsShowingSearchResults);
		} finally {
			AppSettingsService.Instance.Model.EnableNtfsMftIndex = prevMft;
			vm.Dispose();
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public async Task BackgroundServices_DisposedCancellationTokenSource_NeverThrowsObjectDisposedException() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_DisposedCts_" + Guid.NewGuid().ToString("N"));
		string subDir = Path.Combine(sandbox, "Child");
		_ = Directory.CreateDirectory(subDir);
		string sampleFile = Path.Combine(subDir, "item.txt");
		await File.WriteAllTextAsync(sampleFile, "hello");

		CancellationToken disposedToken;
		using (CancellationTokenSource cts = new()) {
			disposedToken = cts.Token;
			cts.Cancel();
		}

		try {
			FileEntry dirEntry = new(
				Name: "Child",
				FullPath: subDir,
				Extension: string.Empty,
				Kind: FileEntryKind.Directory,
				Attributes: FileAttributes.Directory,
				SizeBytes: 0,
				ModifiedTime: DateTime.Now,
				CreatedTime: DateTime.Now
			);
			FileEntry fileEntry = new(
				Name: "item.txt",
				FullPath: sampleFile,
				Extension: ".txt",
				Kind: FileEntryKind.File,
				Attributes: FileAttributes.Normal,
				SizeBytes: 5,
				ModifiedTime: DateTime.Now,
				CreatedTime: DateTime.Now
			);

			await FileNameColorFilterService.Instance.ProbeDirectoryChildFoldersAsync([dirEntry], disposedToken);
			await FolderSizeService.Instance.CalculateFoldersAsync([subDir], cancellationToken: disposedToken);
			int hashed = await FileExtendedMetadataService.Instance.CalculateHashesAsync(
				[fileEntry],
				FileHashAlgorithm.XxHash3,
				progressCallback: null,
				disposedToken
			);
			Assert.Equal(0, hashed);

			RecursiveSearchSummary searchRes = await RecursiveFileSearchService.Instance.SearchDirectoryStreamingAsync(
				sandbox,
				new FileQueryMatcher("*.txt"),
				new RecursiveSearchOptions(),
				_ => { },
				disposedToken
			);
			Assert.True(searchRes.WasCancelled);

			GitRepositorySnapshot gitSnap = await GitStatusService.Instance.QueryRepositoryStatusAsync(
				AppContext.BaseDirectory,
				disposedToken
			);
			Assert.False(gitSnap.IsRepository);

			IReadOnlyList<AddressSuggestionItem> suggestions = await AddressAutoCompleteService.Instance.QuerySuggestionsAsync(
				sandbox + "\\",
				includeHidden: false,
				cancellationToken: disposedToken
			);
			Assert.NotNull(suggestions);
		} finally {
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public async Task DedicatedSearchTab_SupportsNewTabSearchZeroRescanDetachInlineWorkbenchFolderProtectionAndCloseRestore() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_DedicatedSearchTab_" + Guid.NewGuid().ToString("N"));
		string dirVideos = Path.Combine(sandbox, "Videos", "Clips");
		string dirDocs = Path.Combine(sandbox, "Docs", "Notes");
		_ = Directory.CreateDirectory(dirVideos);
		_ = Directory.CreateDirectory(dirDocs);

		string webmFile = Path.Combine(dirVideos, "intro.webm");
		string mdMatch = Path.Combine(dirDocs, "roadmap.md");
		string mdOther = Path.Combine(dirDocs, "draft.md");
		await File.WriteAllBytesAsync(webmFile, [0x1A, 0x45, 0xDF, 0xA3]);
		await File.WriteAllTextAsync(mdMatch, "SearchTabMagicToken inside markdown");
		await File.WriteAllTextAsync(mdOther, "unrelated text");

		bool prevMft = AppSettingsService.Instance.Model.EnableNtfsMftIndex;
		bool prevOpenFolderSetting = AppSettingsService.Instance.Model.OpenFoldersInNewTabFromSearchTab;
		AppSettingsService.Instance.Model.EnableNtfsMftIndex = false;
		AppSettingsService.Instance.Model.OpenFoldersInNewTabFromSearchTab = true;

		using MainWindowViewModel vm = MainWindowViewModel.CreateSingleTab(sandbox);
		try {
			await vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(sandbox), recordHistory: false, syncTree: false);
			ExplorerTabViewModel homeTab = vm.ActiveTab!;
			Assert.Equal(2, vm.CurrentEntries.Length);

			// 1) Alt+Enter / 在新标签页搜索：新开独立搜索 Tab 执行，原目录 Tab 保持不变
			ExplorerTabViewModel? searchTab1 = await vm.StartRecursiveSearchInNewTabAsync(".webm");
			Assert.NotNull(searchTab1);
			Assert.True(searchTab1!.IsDedicatedSearchTab);
			Assert.False(searchTab1.IsSearchWorkbenchExpanded);
			Assert.Equal(RW.Icons.IconNameEnum.Search_Regular, searchTab1.TabIcon);
			Assert.Contains(SimpleFileExplorer.Strings.LocalizationManager.FormatText(SimpleFileExplorer.Strings.AppStrings.Tab_SearchRootTitleFormat, ".webm"), searchTab1.Title, StringComparison.Ordinal);
			Assert.Equal(ExplorerContextBannerKind.SearchResults, vm.ContextBannerKind);
			Assert.Equal(System.Windows.Visibility.Collapsed, vm.SearchBannerDetachVisibility);
			Assert.Equal(SimpleFileExplorer.Strings.AppStrings.MainVm_Tooltip_ClearSearch, vm.StatusFilterActionLabel);
			Assert.Equal(SimpleFileExplorer.Strings.LocalizationManager.FormatText(SimpleFileExplorer.Strings.AppStrings.Search_MatchedCountFormat, 1), vm.StatusSummaryText);
			Assert.Single(vm.CurrentEntries);
			Assert.Equal(webmFile, vm.CurrentEntries[0].FullPath, ignoreCase: true);

			// 切回原目录 Tab：确认未被搜索冲掉，依然展示 Videos / Docs 两个顶层目录
			vm.ActivateTab(homeTab);
			Assert.False(homeTab.IsDedicatedSearchTab);
			Assert.False(homeTab.IsShowingSearchResults);
			Assert.Equal(2, vm.CurrentEntries.Length);

			// 2) 在原目录 Tab 原位执行搜索后，点“独立为新标签”零重扫剥离
			await vm.StartRecursiveSearchInActiveTabAsync(".md");
			Assert.True(homeTab.IsShowingSearchResults);
			Assert.False(homeTab.IsDedicatedSearchTab);
			Assert.Equal(ExplorerContextBannerKind.SearchResults, vm.ContextBannerKind);
			Assert.Equal(System.Windows.Visibility.Visible, vm.SearchBannerDetachVisibility);
			Assert.Equal(2, vm.CurrentEntries.Length);

			ExplorerTabViewModel? detachedTab = vm.DetachActiveSearchToNewTab();
			Assert.NotNull(detachedTab);
			Assert.True(detachedTab!.IsDedicatedSearchTab);
			Assert.Equal(2, vm.CurrentEntries.Length);
			Assert.False(homeTab.IsShowingSearchResults);
			Assert.Equal(2, homeTab.Entries.Length);

			// 3) 空白新建搜索标签页默认展开方案 B 内嵌工作台配置栏，支持范围+内容多维筛选与非法路径防呆
			ExplorerTabViewModel blankSearchTab = await vm.OpenNewDedicatedSearchTabAsync(ExplorerLocation.FromLocalPath(sandbox));
			Assert.True(blankSearchTab.IsDedicatedSearchTab);
			Assert.True(vm.IsSearchWorkbenchExpanded);
			Assert.Equal(System.Windows.Visibility.Visible, vm.SearchWorkbenchVisibility);
			Assert.Equal(SimpleFileExplorer.Strings.AppStrings.MainVm_Search_StatusAwaitingInput, vm.StatusSummaryText);
			Assert.Equal(string.Empty, vm.EmptyPrimaryActionLabel);

			// 逆流程：输入不存在的搜索范围路径不会崩溃或卡入运行态
			vm.WorkbenchRootPathText = Path.Combine(sandbox, "NonExistentSubRoot_999");
			vm.ActiveQueryText = "*.md";
			await vm.ExecuteWorkbenchSearchAsync(openInNewTab: false);
			Assert.False(vm.IsSearchRunning);

			// 正向多维工作台搜索：限定范围 dirDocs + 内容包含 SearchTabMagicToken
			vm.WorkbenchRootPathText = dirDocs;
			vm.ActiveQueryText = "*.md";
			vm.WorkbenchTargetKind = SearchTargetKind.FilesOnly;
			vm.WorkbenchContentQuery = "SearchTabMagicToken";
			await vm.ExecuteWorkbenchSearchAsync(openInNewTab: false);
			Assert.Single(vm.CurrentEntries);
			Assert.Equal(mdMatch, vm.CurrentEntries[0].FullPath, ignoreCase: true);

			// 4) 在独立搜索标签页搜出文件夹并双击打开：默认在新标签页打开文件夹，保护当前搜索标签页不被冲掉
			vm.WorkbenchRootPathText = sandbox;
			vm.ActiveQueryText = "Clips";
			vm.WorkbenchTargetKind = SearchTargetKind.DirectoriesOnly;
			vm.WorkbenchContentQuery = string.Empty;
			await vm.ExecuteWorkbenchSearchAsync(openInNewTab: false);
			FileEntry matchedFolder = Assert.Single(vm.CurrentEntries);
			Assert.True(matchedFolder.IsDirectoryLike);

			int tabCountBeforeOpenFolder = vm.Tabs.Count;
			vm.ActivateItem(matchedFolder);
			Assert.Equal(tabCountBeforeOpenFolder + 1, vm.Tabs.Count);
			Assert.False(vm.ActiveTab!.IsDedicatedSearchTab);
			Assert.True(blankSearchTab.IsDedicatedSearchTab);
			Assert.Single(blankSearchTab.Entries);

			// 5) 关闭独立搜索标签页后按 Ctrl+Shift+T（RestoreLastClosedTab）完整恢复搜索结果快照与筛选条件
			vm.CloseTab(blankSearchTab);
			ExplorerTabViewModel? restoredSearchTab = vm.RestoreLastClosedTab();
			Assert.NotNull(restoredSearchTab);
			Assert.True(restoredSearchTab!.IsDedicatedSearchTab);
			Assert.Equal("Clips", restoredSearchTab.FilterOrSearchQuery);
			Assert.Equal(SearchTargetKind.DirectoriesOnly, restoredSearchTab.SearchFilterProfile.TargetKind);
			Assert.Single(restoredSearchTab.Entries);
		} finally {
			AppSettingsService.Instance.Model.EnableNtfsMftIndex = prevMft;
			AppSettingsService.Instance.Model.OpenFoldersInNewTabFromSearchTab = prevOpenFolderSetting;
			vm.Dispose();
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public async Task SearchRefreshAndBackForwardHistory_PreservesSearchResultsAcrossRefreshAndSideButtonNavigation() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_SearchHistRefresh_" + Guid.NewGuid().ToString("N"));
		string subDir = Path.Combine(sandbox, "SubFolder");
		_ = Directory.CreateDirectory(subDir);

		string mdOne = Path.Combine(subDir, "alpha.md");
		string txtOne = Path.Combine(subDir, "beta.txt");
		await File.WriteAllTextAsync(mdOne, "one");
		await File.WriteAllTextAsync(txtOne, "two");

		bool prevMft = AppSettingsService.Instance.Model.EnableNtfsMftIndex;
		AppSettingsService.Instance.Model.EnableNtfsMftIndex = false;
		using MainWindowViewModel vm = MainWindowViewModel.CreateSingleTab(sandbox);
		try {
			await vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(sandbox), recordHistory: false, syncTree: false);
			ExplorerTabViewModel tab = vm.ActiveTab!;
			Assert.False(vm.CanGoBack);
			Assert.Single(vm.CurrentEntries);

			// 1) 原位搜索 .md -> 后退栈压入原目录；按刷新（F5）原地重搜新文件而不退出搜索且不污染历史栈
			await vm.StartRecursiveSearchInActiveTabAsync(".md");
			Assert.True(vm.IsShowingSearchResults);
			Assert.True(vm.CanGoBack);
			Assert.Single(vm.CurrentEntries);
			int backCountBeforeRefresh = tab.History.BackStack.Count;

			string mdTwo = Path.Combine(subDir, "gamma.md");
			await File.WriteAllTextAsync(mdTwo, "three");
			await vm.RefreshActiveTabAsync();
			Assert.True(vm.IsShowingSearchResults);
			Assert.Equal(2, vm.CurrentEntries.Length);
			Assert.Equal(backCountBeforeRefresh, tab.History.BackStack.Count);

			// 2) 在搜索态继续搜 .txt -> 连续后退/前进在 [.txt] <-> [.md] <-> [原目录] 间完整往返
			await vm.StartRecursiveSearchInActiveTabAsync(".txt");
			Assert.Single(vm.CurrentEntries);
			Assert.Equal(txtOne, vm.CurrentEntries[0].FullPath, ignoreCase: true);

			vm.GoBack();
			Assert.True(vm.IsShowingSearchResults);
			Assert.Equal(".md", vm.ActiveQueryText);
			Assert.Equal(2, vm.CurrentEntries.Length);
			Assert.True(vm.CanGoForward);

			vm.GoBack();
			for (int i = 0; i < 40 && tab.IsLoading; i++) {
				await Task.Delay(20);
			}
			Assert.False(vm.IsShowingSearchResults);
			Assert.Equal(ExplorerLocation.NormalizeLocalPath(sandbox), vm.CurrentLocalDirectoryPath);
			Assert.Equal(string.Empty, vm.ActiveQueryText);
			Assert.Equal(string.Empty, vm.FilterOrSearchBadgeText);
			Assert.Single(vm.CurrentEntries);
			Assert.True(vm.CanGoForward);

			// 模拟鼠标侧键前进：精准回到 .md 搜索页 -> 再次前进回到 .txt 搜索页
			vm.GoForward();
			Assert.True(vm.IsShowingSearchResults);
			Assert.Equal(".md", vm.ActiveQueryText);
			Assert.Equal(2, vm.CurrentEntries.Length);

			vm.GoForward();
			Assert.True(vm.IsShowingSearchResults);
			Assert.Equal(".txt", vm.ActiveQueryText);
			Assert.Single(vm.CurrentEntries);

			// 3) 空白独立搜索标签页按刷新保持在独立搜索标签页，不会错误跳回普通目录
			ExplorerTabViewModel blankSearch = await vm.OpenNewDedicatedSearchTabAsync(ExplorerLocation.FromLocalPath(sandbox));
			await vm.RefreshActiveTabAsync();
			Assert.True(blankSearch.IsDedicatedSearchTab);
			Assert.True(vm.IsDedicatedSearchTab);
			Assert.Equal(ExplorerContextBannerKind.SearchResults, vm.ContextBannerKind);
		} finally {
			AppSettingsService.Instance.Model.EnableNtfsMftIndex = prevMft;
			vm.Dispose();
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public void CustomIconRuleEngine_ShouldMatchWildcardPathRegexAndPriority() {
		List<CustomIconRuleModel> defaults = CustomIconRuleModel.CreateDefaultRules();
		Assert.Equal(4, defaults.Count);

		List<CustomIconRuleModel> rules = [
			new() {
				IsEnabled = true,
				Name = "无效正则安全跳过",
				Expression = "[unclosed",
				TargetKind = SearchTargetKind.All,
				UseRegex = true,
				SourceKind = CustomIconSourceKind.BuiltInVector,
				BuiltInIcon = IconNameEnum.Warning_Regular,
			},
			new() {
				IsEnabled = true,
				Name = "精确路径高优先",
				Expression = @"*\WorkRepos\*",
				TargetKind = SearchTargetKind.DirectoriesOnly,
				SourceKind = CustomIconSourceKind.BuiltInVector,
				BuiltInIcon = IconNameEnum.FolderBriefcase_Regular,
				IconColorHex = "#38BDF8",
			},
			new() {
				IsEnabled = true,
				Name = "通用源码目录",
				Expression = "src;source",
				TargetKind = SearchTargetKind.DirectoriesOnly,
				SourceKind = CustomIconSourceKind.BuiltInVector,
				BuiltInIcon = IconNameEnum.Code_Regular,
				IconColorHex = "#A78BFA",
			},
			new() {
				IsEnabled = true,
				Name = "外部图标规则",
				Expression = "*.custompkg",
				TargetKind = SearchTargetKind.FilesOnly,
				SourceKind = CustomIconSourceKind.ExternalFile,
				ExternalIconPath = @"C:\Windows\System32\shell32.dll",
				ExternalIconIndex = 3,
			},
		];

		CompiledCustomIconRuleEngine engine = CompiledCustomIconRuleEngine.Compile(rules);
		Assert.True(engine.HasActiveRules);

		// 1) 完整路径规则优先命中（含 \ 触发全路径匹配）
		Assert.True(engine.TryMatch("src".AsSpan(), @"D:\WorkRepos\src".AsSpan(), isDirectory: true, out CompiledCustomIconMatch pathHit));
		Assert.Equal(CustomIconSourceKind.BuiltInVector, pathHit.SourceKind);
		Assert.Equal(IconNameEnum.FolderBriefcase_Regular, pathHit.BuiltInIcon);
		Assert.NotNull(pathHit.CustomBrush);
		Assert.True(pathHit.CustomBrush!.IsFrozen);

		// 2) 非 WorkRepos 下的 src 命中普通源码规则
		Assert.True(engine.TryMatch("src".AsSpan(), @"D:\Other\src".AsSpan(), isDirectory: true, out CompiledCustomIconMatch dirHit));
		Assert.Equal(IconNameEnum.Code_Regular, dirHit.BuiltInIcon);

		// 3) TargetKind 隔离：同名文件不命中 DirectoriesOnly 规则
		Assert.False(engine.TryMatch("src".AsSpan(), @"D:\Other\src".AsSpan(), isDirectory: false, out _));

		// 4) 外部图标文件规则
		Assert.True(engine.TryMatch("demo.custompkg".AsSpan(), @"D:\demo.custompkg".AsSpan(), isDirectory: false, out CompiledCustomIconMatch extHit));
		Assert.Equal(CustomIconSourceKind.ExternalFile, extHit.SourceKind);
		Assert.Equal(@"C:\Windows\System32\shell32.dll", extHit.ExternalIconPath);
		Assert.Equal(3, extHit.ExternalIconIndex);
	}

	[Fact]
	public void FileIconService_ShouldRespectPriorityChainAndExtractExternalIcons() {
		AppSettingsModel model = AppSettingsService.Instance.Model;
		FileIconStyleMode prevMode = model.IconStyleMode;
		bool prevEnabled = model.EnableCustomIconRules;
		List<CustomIconRuleModel> prevRules = [.. model.CustomIconRules];
		try {
			// 1) MinimalVector 模式不返回原生图标
			model.IconStyleMode = FileIconStyleMode.MinimalVector;
			model.EnableCustomIconRules = false;
			FileIconService.Instance.ReloadFromSettings();

			FileEntry jsonFile = new(
				Name: "appsettings.json",
				FullPath: @"D:\Proj\appsettings.json",
				Extension: ".json",
				Kind: FileEntryKind.File,
				Attributes: FileAttributes.Normal,
				SizeBytes: 128,
				ModifiedTime: DateTime.Now,
				CreatedTime: DateTime.Now
			);
			FileIconVisual minimalVis = FileIconService.Instance.ResolveVisual(in jsonFile, autoQueueNativeIcon: false);
			Assert.Null(minimalVis.NativeIcon);
			Assert.Null(minimalVis.CustomFallbackBrush);

			// 2) 自定义图标规则优先级高于 SystemNative
			model.IconStyleMode = FileIconStyleMode.SystemNative;
			model.EnableCustomIconRules = true;
			model.CustomIconRules = [
				new CustomIconRuleModel {
					IsEnabled = true,
					Name = "JSON 强制青色内置图标",
					Expression = "*.json",
					TargetKind = SearchTargetKind.FilesOnly,
					SourceKind = CustomIconSourceKind.BuiltInVector,
					BuiltInIcon = IconNameEnum.BracesVariable_Regular,
					IconColorHex = "#34D399",
				},
			];
			FileIconService.Instance.ReloadFromSettings();

			FileIconVisual overridden = FileIconService.Instance.ResolveVisual(in jsonFile, autoQueueNativeIcon: false);
			Assert.Null(overridden.NativeIcon);
			Assert.Equal(IconNameEnum.BracesVariable_Regular, overridden.FallbackIcon);
			Assert.NotNull(overridden.CustomFallbackBrush);

			// 3) 外部系统 DLL 图标枚举与非法路径安全兜底
			string shell32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "shell32.dll");
			IReadOnlyList<ExternalIconFramePreview> frames = FileIconService.EnumerateExternalFileIcons(shell32, maxCount: 24);
			Assert.Equal(24, frames.Count);
			Assert.All(frames, static f => Assert.NotNull(f.Icon));

			Assert.Null(FileIconService.LoadExternalIconPreview(@"Z:\__non_existent_icon_file__.ico", 0));
			Assert.Empty(FileIconService.EnumerateExternalFileIcons(@"Z:\__non_existent_icon_file__.dll", 16));
		} finally {
			model.IconStyleMode = prevMode;
			model.EnableCustomIconRules = prevEnabled;
			model.CustomIconRules = prevRules;
			FileIconService.Instance.ReloadFromSettings();
		}
	}

	[Fact]
	public void RecentVisitedLocationsService_ShouldTrackMruPersistAndResolveCtrlHShortcut() {
		string tempFile = Path.Combine(Path.GetTempPath(), $"sfe_recent_{Guid.NewGuid():N}.json");
		try {
			using (RecentVisitedLocationsService svc = new(tempFile, initialMaxCount: 5)) {
				svc.RecordVisit(ExplorerLocation.ThisPc);
				svc.RecordLocalPath(@"D:\Alpha\");
				svc.RecordLocalPath(@"D:\Beta");
				svc.RecordLocalPath(@"D:\Gamma");
				svc.RecordLocalPath(@"D:\Alpha");
				svc.RecordLocalPath(@"D:\Archive.zip::inner");
				Assert.Equal(3, svc.Count);

				Assert.True(svc.TryGetRecency(@"D:\Alpha", out int alphaRank, out int total, out long alphaTicks));
				Assert.Equal(0, alphaRank);
				Assert.Equal(3, total);
				Assert.Equal(SimpleFileExplorer.Strings.AppStrings.RecentTime_JustNow, RecentVisitedLocationsService.FormatRelativeVisitedTime(alphaTicks, DateTime.UtcNow));

				Assert.True(svc.TryGetRecency(@"D:\Gamma", out int gammaRank, out _, out _));
				Assert.Equal(1, gammaRank);

				svc.RecordLocalPath(@"D:\Delta");
				svc.RecordLocalPath(@"D:\Epsilon");
				svc.RecordLocalPath(@"D:\Zeta");
				Assert.Equal(5, svc.Count);
				Assert.False(svc.TryGetRecency(@"D:\Beta", out _, out _, out _));

				svc.FlushToDisk();
			}

			// 模拟重启恢复持久化记录
			using (RecentVisitedLocationsService reloaded = new(tempFile, initialMaxCount: 5)) {
				Assert.Equal(5, reloaded.Count);
				IReadOnlyList<RecentVisitedLocationEntry> snap = reloaded.GetSnapshot();
				Assert.Equal(@"D:\Zeta", snap[0].NormalizedPath);
				Assert.Equal("Zeta", snap[0].DisplayName);

				reloaded.ClearAll();
				Assert.Equal(0, reloaded.Count);
			}

			// 校验 Ctrl+H 快捷键默认绑定无冲突
			Dictionary<string, ShortcutBindingModel> defaults = KeyboardShortcutService.BuildMergedBindings(null);
			Assert.True(defaults.TryGetValue(ShortcutActionIds.NavRecentLocations, out ShortcutBindingModel? recentBinding));
			Assert.NotNull(recentBinding);
			Assert.Equal("Ctrl+H", recentBinding!.Primary);
		} finally {
			try {
				if (File.Exists(tempFile)) {
					File.Delete(tempFile);
				}
			} catch {
			}
		}
	}

	[Fact]
	public void ChromeBarLayout_ComputesAllSixGridCombinationsAndSyncsSettings() {
		// 1. 校验 3 种顶部命令栏位置 × 2 种底部状态栏跨度的全部 6 种网格坐标组合
		Views.MainWindow.ChromeGridPlacement fullFull = Views.MainWindow.ComputeChromeGridPlacement(
			CommandBarPlacement.FullWidth, StatusBarSpanMode.FullWidth);
		Assert.Equal((0, 0, 3, 1, 1, 2, 0, 3), (
			fullFull.CommandBarRow, fullFull.CommandBarColumn, fullFull.CommandBarColumnSpan,
			fullFull.TabStripRow, fullFull.SidebarRow, fullFull.SidebarRowSpan,
			fullFull.StatusBarColumn, fullFull.StatusBarColumnSpan));

		Views.MainWindow.ChromeGridPlacement topFull = Views.MainWindow.ComputeChromeGridPlacement(
			CommandBarPlacement.WorkspaceTop, StatusBarSpanMode.FullWidth);
		Assert.Equal((0, 2, 1, 1, 0, 3, 0, 3), (
			topFull.CommandBarRow, topFull.CommandBarColumn, topFull.CommandBarColumnSpan,
			topFull.TabStripRow, topFull.SidebarRow, topFull.SidebarRowSpan,
			topFull.StatusBarColumn, topFull.StatusBarColumnSpan));

		Views.MainWindow.ChromeGridPlacement belowFull = Views.MainWindow.ComputeChromeGridPlacement(
			CommandBarPlacement.BelowTabStrip, StatusBarSpanMode.FullWidth);
		Assert.Equal((1, 2, 1, 0, 0, 3, 0, 3), (
			belowFull.CommandBarRow, belowFull.CommandBarColumn, belowFull.CommandBarColumnSpan,
			belowFull.TabStripRow, belowFull.SidebarRow, belowFull.SidebarRowSpan,
			belowFull.StatusBarColumn, belowFull.StatusBarColumnSpan));

		Views.MainWindow.ChromeGridPlacement fullWs = Views.MainWindow.ComputeChromeGridPlacement(
			CommandBarPlacement.FullWidth, StatusBarSpanMode.WorkspaceOnly);
		Assert.Equal((0, 0, 3, 1, 1, 3, 2, 1), (
			fullWs.CommandBarRow, fullWs.CommandBarColumn, fullWs.CommandBarColumnSpan,
			fullWs.TabStripRow, fullWs.SidebarRow, fullWs.SidebarRowSpan,
			fullWs.StatusBarColumn, fullWs.StatusBarColumnSpan));

		Views.MainWindow.ChromeGridPlacement topWs = Views.MainWindow.ComputeChromeGridPlacement(
			CommandBarPlacement.WorkspaceTop, StatusBarSpanMode.WorkspaceOnly);
		Assert.Equal((0, 2, 1, 1, 0, 4, 2, 1), (
			topWs.CommandBarRow, topWs.CommandBarColumn, topWs.CommandBarColumnSpan,
			topWs.TabStripRow, topWs.SidebarRow, topWs.SidebarRowSpan,
			topWs.StatusBarColumn, topWs.StatusBarColumnSpan));

		Views.MainWindow.ChromeGridPlacement belowWs = Views.MainWindow.ComputeChromeGridPlacement(
			CommandBarPlacement.BelowTabStrip, StatusBarSpanMode.WorkspaceOnly);
		Assert.Equal((1, 2, 1, 0, 0, 4, 2, 1), (
			belowWs.CommandBarRow, belowWs.CommandBarColumn, belowWs.CommandBarColumnSpan,
			belowWs.TabStripRow, belowWs.SidebarRow, belowWs.SidebarRowSpan,
			belowWs.StatusBarColumn, belowWs.StatusBarColumnSpan));

		// 非法枚举值安全回退到默认全宽
		Views.MainWindow.ChromeGridPlacement fallback = Views.MainWindow.ComputeChromeGridPlacement(
			(CommandBarPlacement)99, (StatusBarSpanMode)99);
		Assert.Equal(fullFull, fallback);

		// 2. 校验 ViewModel 切换触发 ChromeLayoutChanged 并同步设置，测试结束还原用户原值
		CommandBarPlacement origTop = AppSettingsService.Instance.Model.CommandBarPlacement;
		StatusBarSpanMode origBottom = AppSettingsService.Instance.Model.StatusBarSpanMode;
		bool origSidebar = AppSettingsService.Instance.Model.ShowSidebarTree;
		using MainWindowViewModel vm = new();
		int layoutChangedCount = 0;
		vm.ChromeLayoutChanged += () => layoutChangedCount++;

		try {
			CommandBarPlacement nextTop = origTop == CommandBarPlacement.BelowTabStrip
				? CommandBarPlacement.WorkspaceTop
				: CommandBarPlacement.BelowTabStrip;
			vm.SetCommandBarPlacement(nextTop);
			Assert.Equal(nextTop, vm.CommandBarPlacement);
			Assert.True(layoutChangedCount >= 1);

			int countAfterTop = layoutChangedCount;
			StatusBarSpanMode nextBottom = origBottom == StatusBarSpanMode.WorkspaceOnly
				? StatusBarSpanMode.FullWidth
				: StatusBarSpanMode.WorkspaceOnly;
			vm.SetStatusBarSpanMode(nextBottom);
			Assert.Equal(nextBottom, vm.StatusBarSpanMode);
			Assert.True(layoutChangedCount > countAfterTop);

			int countAfterBottom = layoutChangedCount;
			vm.ToggleSidebar();
			Assert.Equal(!origSidebar, vm.IsSidebarVisible);
			Assert.True(layoutChangedCount > countAfterBottom);

			// 验证 F8 默认绑定至显示/隐藏左侧目录树
			Dictionary<string, ShortcutBindingModel> shortcutDefaults = KeyboardShortcutService.BuildMergedBindings(null);
			Assert.True(shortcutDefaults.TryGetValue(ShortcutActionIds.ViewToggleSidebar, out ShortcutBindingModel? sidebarBinding));
			Assert.NotNull(sidebarBinding);
			Assert.Equal("F8", sidebarBinding!.Primary);
		} finally {
			AppSettingsService.Instance.Model.CommandBarPlacement = origTop;
			AppSettingsService.Instance.Model.StatusBarSpanMode = origBottom;
			AppSettingsService.Instance.Model.ShowSidebarTree = origSidebar;
			AppSettingsService.Instance.SaveAndNotify();
		}
	}

	[Fact]
	public void CommandBarOverflow_ComputesProgressiveItemOverflowAndSeparatorReclaim() {
		Views.MainWindow.CommandBarOverflowSlot[] slots = [
			new("SystemTools", 4, 30.0, 13.0),
			new("SystemFolders", 4, 28.0, 13.0),
			new("OpenInExplorer", 3, 28.0, 13.0),
			new("LocateInTree", 3, 28.0, 13.0),
		];
		// fixedCore=200, quickJumpCompact=44, quickJumpWideExtra=64, overflowBtn=32
		// items = 30+28+28+28 = 114, seps = 13+13 = 26 -> totalCompact = 384, totalWide = 448

		// 1. 宽裕时全量展示且快速跳转展开、不显示 »
		Views.MainWindow.CommandBarOverflowPlan wide = Views.MainWindow.ComputeCommandBarOverflowPlan(
			availableWidth: 460.0, fixedCoreWidth: 200.0, quickJumpCompactWidth: 44.0,
			quickJumpWideExtraWidth: 64.0, overflowButtonWidth: 32.0, overflowOrderSlots: slots);
		Assert.True(wide.UseWideQuickJump);
		Assert.False(wide.ShowOverflowButton);
		Assert.Empty(wide.OverflowedIds);

		// 2. 介于 totalCompact(384) 与 totalWide(448) 之间：仅收窄快速跳转标签，所有按钮依然保留且不显示 »
		Views.MainWindow.CommandBarOverflowPlan compactNoOverflow = Views.MainWindow.ComputeCommandBarOverflowPlan(
			availableWidth: 400.0, fixedCoreWidth: 200.0, quickJumpCompactWidth: 44.0,
			quickJumpWideExtraWidth: 64.0, overflowButtonWidth: 32.0, overflowOrderSlots: slots);
		Assert.False(compactNoOverflow.UseWideQuickJump);
		Assert.False(compactNoOverflow.ShowOverflowButton);
		Assert.Empty(compactNoOverflow.OverflowedIds);

		// 3. 略小于 totalCompact(384)：计入 »(32) 后共 416，需释放 >= 46px -> 溢出 SystemTools(30) + SystemFolders(28) + 回收 Group4 分隔线(13) = 71px，保留 Group3 全部按钮
		Views.MainWindow.CommandBarOverflowPlan partialOverflow = Views.MainWindow.ComputeCommandBarOverflowPlan(
			availableWidth: 370.0, fixedCoreWidth: 200.0, quickJumpCompactWidth: 44.0,
			quickJumpWideExtraWidth: 64.0, overflowButtonWidth: 32.0, overflowOrderSlots: slots);
		Assert.False(partialOverflow.UseWideQuickJump);
		Assert.True(partialOverflow.ShowOverflowButton);
		Assert.Contains("SystemTools", partialOverflow.OverflowedIds);
		Assert.Contains("SystemFolders", partialOverflow.OverflowedIds);
		Assert.DoesNotContain("OpenInExplorer", partialOverflow.OverflowedIds);
		Assert.DoesNotContain("LocateInTree", partialOverflow.OverflowedIds);

		// 4. 极窄窗口：全部可溢出项均按序收进 »，不抛出异常
		Views.MainWindow.CommandBarOverflowPlan narrow = Views.MainWindow.ComputeCommandBarOverflowPlan(
			availableWidth: 200.0, fixedCoreWidth: 200.0, quickJumpCompactWidth: 44.0,
			quickJumpWideExtraWidth: 64.0, overflowButtonWidth: 32.0, overflowOrderSlots: slots);
		Assert.True(narrow.ShowOverflowButton);
		Assert.Equal(4, narrow.OverflowedIds.Count);
	}
}
