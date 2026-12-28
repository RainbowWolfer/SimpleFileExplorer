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
		SettingsDialogResult? liveApplied = null;
		SettingsDialogParameter param = new(
			Theme: AppTheme.Dark,
			ListFontSize: 14,
			ShowHiddenItems: false,
			ShowProtectedSystemFiles: false,
			ConfirmDragDrop: true,
			DefaultTerminal: TerminalKind.WindowsTerminal,
			ApplyCallback: snap => liveApplied = snap
		);

		SettingsDialogViewModel dialogVm = new();
		dialogVm.InitializeDialogCommands();
		((DevExpress.Mvvm.ISupportParentViewModel)dialogVm).ParentViewModel = new object();
		((DevExpress.Mvvm.ISupportParameter)dialogVm).Parameter = param;

		Assert.Equal(AppTheme.Dark, dialogVm.SelectedTheme);
		Assert.Equal(14, dialogVm.SelectedFontSize);
		Assert.Equal(TerminalKind.WindowsTerminal, dialogVm.SelectedTerminal);

		dialogVm.SelectedTheme = AppTheme.Light;
		dialogVm.SelectedFontSize = 18;
		dialogVm.ShowHiddenItems = true;
		dialogVm.ConfirmDragDrop = false;
		dialogVm.SelectedTerminal = TerminalKind.PowerShell;

		// 点击“应用”不关闭窗口（CloseWindow == false），但立即触发实时回调
		DialogCommandResult applyResult = new();
		dialogVm.ApplyCommand.Execute(applyResult);
		Assert.False(applyResult.CloseWindow);
		Assert.Null(applyResult.DialogResultFlag);
		Assert.NotNull(liveApplied);
		Assert.Equal(AppTheme.Light, liveApplied!.Theme);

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
		// 默认全部展开：2 个分组头 + 12 个子页 = 14 个节点
		Assert.Equal(14, vm.VisibleNavigationNodes.Count);

		// 切换到“大小与排序”（General 组第 4 个子项，可见索引 4）
		vm.SelectedCategoryKey = SettingsCategoryKeys.SizeAndSort;
		SettingsNavNode generalGroup = vm.VisibleNavigationNodes[0];
		SettingsNavNode leaf0 = vm.VisibleNavigationNodes[1];
		SettingsNavNode leaf1 = vm.VisibleNavigationNodes[4];
		SettingsNavNode leaf2 = vm.VisibleNavigationNodes[5];
		SettingsNavNode leafLast = vm.VisibleNavigationNodes[9];

		Assert.True(generalGroup.IsGroupHeader);
		Assert.True(generalGroup.IsExpanded);
		Assert.True(generalGroup.ContainsSelectedChild);

		// L 型激活树状线：第 0 项上下全亮、横支不亮；选中项上竖与横支亮、下竖不亮；末尾项 IsLastInGroup 为 true
		Assert.True(leaf0.IsTreeTopLineActive);
		Assert.True(leaf0.IsTreeBottomLineActive);
		Assert.False(leaf0.IsTreeBranchTickActive);

		Assert.True(leaf1.IsSelected);
		Assert.True(leaf1.IsTreeTopLineActive);
		Assert.False(leaf1.IsTreeBottomLineActive);
		Assert.True(leaf1.IsTreeBranchTickActive);

		Assert.False(leaf2.IsTreeTopLineActive);
		Assert.False(leaf2.IsLastInGroup);
		Assert.True(leafLast.IsLastInGroup);

		// 折叠 General 组后仅剩 General 头 + Appearance 组（1 头 + 3 子项）= 5 节点，且 General 头仍保留 ContainsSelectedChild 提示
		vm.ToggleGroupExpandCommand.Execute("General");
		Assert.Equal(5, vm.VisibleNavigationNodes.Count);
		Assert.False(vm.VisibleNavigationNodes[0].IsExpanded);
		Assert.True(vm.VisibleNavigationNodes[0].ContainsSelectedChild);

		// 输入搜索词时自动临时展开命中分组，清空搜索词后恢复折叠态
		vm.SearchFilterText = "Shift+F5";
		Assert.Equal(2, vm.VisibleNavigationNodes.Count);
		Assert.True(vm.VisibleNavigationNodes[0].IsExpanded);

		vm.SearchFilterText = string.Empty;
		Assert.Equal(5, vm.VisibleNavigationNodes.Count);
		Assert.False(vm.VisibleNavigationNodes[0].IsExpanded);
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
			using (AppLogService svc = new(logDir, Path.Combine(sandbox, "Debug"), filePrefix: "sfe-test", maxSingleFileBytes: 4200)) {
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
			}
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
}
