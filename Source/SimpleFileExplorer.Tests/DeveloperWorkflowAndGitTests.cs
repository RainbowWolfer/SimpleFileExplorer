using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class DeveloperWorkflowAndGitTests {
	[Fact]
	public void GitStatusService_DiscoversStandardRepoWorktreeAndDetachedHeadFast() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M11_GitDiscover_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);

		try {
			// 1. 非仓库目录 0 进程极速返回 false
			string plainDir = Path.Combine(sandbox, "PlainFolder");
			_ = Directory.CreateDirectory(plainDir);
			Assert.False(GitStatusService.Instance.TryDiscoverRepositoryFast(plainDir, out _, out _, out _));

			// 2. 标准 .git/HEAD 仓库在深层子目录嗅探分支名
			string repoRoot = Path.Combine(sandbox, "MyRepo");
			string dotGit = Path.Combine(repoRoot, ".git");
			string nestedSrc = Path.Combine(repoRoot, "src", "Core", "Services");
			_ = Directory.CreateDirectory(dotGit);
			_ = Directory.CreateDirectory(nestedSrc);
			File.WriteAllText(Path.Combine(dotGit, "HEAD"), "ref: refs/heads/feature/m11-dev\n", Encoding.UTF8);

			Assert.True(GitStatusService.Instance.TryDiscoverRepositoryFast(
				nestedSrc,
				out string foundRoot,
				out string foundBranch,
				out bool isDetached
			));
			Assert.Equal(ExplorerLocation.NormalizeLocalPath(repoRoot), foundRoot);
			Assert.Equal("feature/m11-dev", foundBranch);
			Assert.False(isDetached);

			// 3. Git Worktree (.git 文本指针文件) + Detached HEAD 短哈希识别
			string actualWorktreeGit = Path.Combine(sandbox, "ActualWorktreeGit");
			_ = Directory.CreateDirectory(actualWorktreeGit);
			File.WriteAllText(Path.Combine(actualWorktreeGit, "HEAD"), "a995ad0123456789abcdef0123456789abcdef01\n", Encoding.UTF8);

			string worktreeRoot = Path.Combine(sandbox, "MyWorktree");
			string worktreeSub = Path.Combine(worktreeRoot, "Views");
			_ = Directory.CreateDirectory(worktreeSub);
			File.WriteAllText(Path.Combine(worktreeRoot, ".git"), "gitdir: ../ActualWorktreeGit\n", Encoding.UTF8);

			Assert.True(GitStatusService.Instance.TryDiscoverRepositoryFast(
				worktreeSub,
				out string wtFoundRoot,
				out string wtBranch,
				out bool wtDetached
			));
			Assert.Equal(ExplorerLocation.NormalizeLocalPath(worktreeRoot), wtFoundRoot);
			Assert.Equal("a995ad0", wtBranch);
			Assert.True(wtDetached);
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
	public void GitStatusService_ParsesPorcelainNulRecordsAndAggregatesParentFolderBadges() {
		const string repoRoot = @"D:\DemoRepo";
		string rawPorcelain = string.Join(
			'\0',
			" M src/App/Program.cs",
			"A  src/Core/Model.cs",
			"?? docs/todo.md",
			" D legacy/old.txt",
			"R  src/Core/RenamedNew.cs",
			"src/Core/RenamedOld.cs",
			"UU src/App/Sub/Conflict.cs",
			""
		);

		Dictionary<string, GitEntryBadgeKind> badges = new(StringComparer.OrdinalIgnoreCase);
		GitStatusService.ParsePorcelainNulOutput(
			rawPorcelain,
			repoRoot,
			badges,
			out int modifiedCount,
			out int addedCount,
			out int deletedCount,
			out int untrackedCount,
			out int conflictedCount
		);

		Assert.Equal(2, modifiedCount);
		Assert.Equal(1, addedCount);
		Assert.Equal(1, deletedCount);
		Assert.Equal(1, untrackedCount);
		Assert.Equal(1, conflictedCount);

		GitRepositorySnapshot snap = new(
			isRepository: true,
			repositoryRoot: repoRoot,
			branchName: "main",
			isDetachedHead: false,
			modifiedCount: modifiedCount,
			addedCount: addedCount,
			deletedCount: deletedCount,
			untrackedCount: untrackedCount,
			conflictedCount: conflictedCount,
			badgesByPath: badges
		);

		Assert.Equal(6, snap.TotalChangedCount);
		Assert.Equal("main · 6 变更", snap.StatusBarText);

		Assert.True(snap.TryGetBadge(@"D:\DemoRepo\src\App\Program.cs", out GitEntryBadgeKind progBadge));
		Assert.Equal(GitEntryBadgeKind.Modified, progBadge);

		Assert.True(snap.TryGetBadge(@"D:\DemoRepo\src\Core\Model.cs", out GitEntryBadgeKind modelBadge));
		Assert.Equal(GitEntryBadgeKind.Added, modelBadge);

		Assert.True(snap.TryGetBadge(@"D:\DemoRepo\docs\todo.md", out GitEntryBadgeKind docBadge));
		Assert.Equal(GitEntryBadgeKind.Untracked, docBadge);

		Assert.True(snap.TryGetBadge(@"D:\DemoRepo\docs", out GitEntryBadgeKind docsDirBadge));
		Assert.Equal(GitEntryBadgeKind.Untracked, docsDirBadge);

		// 父文件夹向上聚合应取最高优先级状态（src/Core 同时含 Added 与 Modified(Rename) -> Modified；src/App 含 Modified 与子目录 Conflicted -> Conflicted）
		Assert.True(snap.TryGetBadge(@"D:\DemoRepo\src\Core", out GitEntryBadgeKind coreDirBadge));
		Assert.Equal(GitEntryBadgeKind.Modified, coreDirBadge);

		Assert.True(snap.TryGetBadge(@"D:\DemoRepo\src\App", out GitEntryBadgeKind appDirBadge));
		Assert.Equal(GitEntryBadgeKind.Conflicted, appDirBadge);

		Assert.True(snap.TryGetBadge(@"D:\DemoRepo\src", out GitEntryBadgeKind srcDirBadge));
		Assert.Equal(GitEntryBadgeKind.Conflicted, srcDirBadge);
	}

	[Fact]
	public void DeveloperQuickToolsService_IdentifiesBuildNoiseAndPrefersSlnxOverSln() {
		DateTime now = DateTime.Now;
		FileEntry binDir = new("bin", @"D:\Repo\bin", string.Empty, FileEntryKind.Directory, FileAttributes.Directory, 0, now, now);
		FileEntry objDir = new("obj", @"D:\Repo\obj", string.Empty, FileEntryKind.Directory, FileAttributes.Directory, 0, now, now);
		FileEntry nodeModules = new("node_modules", @"D:\Repo\node_modules", string.Empty, FileEntryKind.Directory, FileAttributes.Directory, 0, now, now);
		FileEntry srcDir = new("Source", @"D:\Repo\Source", string.Empty, FileEntryKind.Directory, FileAttributes.Directory, 0, now, now);
		FileEntry csprojUser = new("App.csproj.user", @"D:\Repo\App.csproj.user", ".user", FileEntryKind.File, FileAttributes.Normal, 64, now, now);
		FileEntry csproj = new("App.csproj", @"D:\Repo\App.csproj", ".csproj", FileEntryKind.File, FileAttributes.Normal, 512, now, now);

		Assert.True(DeveloperQuickToolsService.Instance.IsBuildNoiseEntry(in binDir));
		Assert.True(DeveloperQuickToolsService.Instance.IsBuildNoiseEntry(in objDir));
		Assert.True(DeveloperQuickToolsService.Instance.IsBuildNoiseEntry(in nodeModules));
		Assert.True(DeveloperQuickToolsService.Instance.IsBuildNoiseEntry(in csprojUser));
		Assert.False(DeveloperQuickToolsService.Instance.IsBuildNoiseEntry(in srcDir));
		Assert.False(DeveloperQuickToolsService.Instance.IsBuildNoiseEntry(in csproj));

		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M11_Sln_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);

		try {
			string repoRoot = Path.Combine(sandbox, "SolutionRoot");
			string subProject = Path.Combine(repoRoot, "Source", "Client");
			_ = Directory.CreateDirectory(subProject);

			string legacySln = Path.Combine(repoRoot, "Demo.sln");
			File.WriteAllText(legacySln, string.Empty);
			Assert.Equal(legacySln, DeveloperQuickToolsService.Instance.FindNearestSolutionFile(subProject));

			// 同目录同时存在 .slnx 与 .sln 时，优先选用现代 .slnx
			string modernSlnx = Path.Combine(repoRoot, "Demo.slnx");
			File.WriteAllText(modernSlnx, "<Solution />");
			Assert.Equal(modernSlnx, DeveloperQuickToolsService.Instance.FindNearestSolutionFile(subProject));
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
	public async Task MainWindowViewModel_CustomHideRulesTopmostAndTabWorkspaceSnapshotRoundTrip() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M11_Vm_" + Guid.NewGuid().ToString("N"));
		string dirA = Path.Combine(sandbox, "ProjectAlpha");
		string dirB = Path.Combine(sandbox, "ProjectBeta");
		_ = Directory.CreateDirectory(Path.Combine(dirA, "bin"));
		_ = Directory.CreateDirectory(Path.Combine(dirA, "obj"));
		_ = Directory.CreateDirectory(Path.Combine(dirA, ".vs"));
		_ = Directory.CreateDirectory(Path.Combine(dirA, "src"));
		await File.WriteAllTextAsync(Path.Combine(dirA, "Alpha.slnx"), "<Solution />");
		await File.WriteAllTextAsync(Path.Combine(dirA, "Alpha.csproj.user"), "<Project />");
		await File.WriteAllTextAsync(Path.Combine(dirA, "~$Draft.docx"), "lock");
		await File.WriteAllTextAsync(Path.Combine(dirA, "Program.cs"), "class Program {}");

		_ = Directory.CreateDirectory(Path.Combine(dirB, "docs"));
		await File.WriteAllTextAsync(Path.Combine(dirB, "README.md"), "# Beta");

		bool origEnableHide = AppSettingsService.Instance.Model.EnableCustomHideRules;
		bool origHideInit = AppSettingsService.Instance.Model.CustomHideRulesInitialized;
		bool origShowPin = AppSettingsService.Instance.Model.ShowTopmostButtonInTitleBar;
		List<CustomHideRuleModel> origHideRules = [];
		foreach (CustomHideRuleModel r in AppSettingsService.Instance.Model.CustomHideRules) {
			origHideRules.Add(r.Clone());
		}
		List<TabWorkspaceSnapshotModel> origWorkspaces = [];
		foreach (TabWorkspaceSnapshotModel ws in AppSettingsService.Instance.Model.SavedTabWorkspaces) {
			origWorkspaces.Add(ws.Clone());
		}

		try {
			AppSettingsService.Instance.Model.EnableCustomHideRules = false;
			AppSettingsService.Instance.Model.CustomHideRulesInitialized = true;
			AppSettingsService.Instance.Model.CustomHideRules = CustomHideRuleModel.CreateDefaultRules();
			AppSettingsService.Instance.Model.ShowTopmostButtonInTitleBar = true;

			using MainWindowViewModel vm = MainWindowViewModel.CreateSingleTab(dirA);
			await vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(dirA), recordHistory: false, syncTree: false);

			// 标题栏窗口置顶按钮显隐与状态切换校验
			Assert.True(vm.ShowTopmostButtonInTitleBar);
			Assert.Equal(System.Windows.Visibility.Visible, vm.TitleBarTopmostButtonVisibility);
			Assert.False(vm.IsWindowTopmost);
			vm.ToggleWindowTopmostCommand.Execute(null);
			Assert.True(vm.IsWindowTopmost);
			Assert.Equal(RW.Icons.IconNameEnum.Pin_Filled, vm.TitleBarTopmostIcon);
			vm.ShowTopmostButtonInTitleBar = false;
			Assert.Equal(System.Windows.Visibility.Collapsed, vm.TitleBarTopmostButtonVisibility);
			vm.ToggleWindowTopmostCommand.Execute(null);
			Assert.False(vm.IsWindowTopmost);

			Assert.True(vm.CanOpenNearestSolution);
			Assert.EndsWith("Alpha.slnx", vm.DetectedSolutionPath ?? string.Empty, StringComparison.OrdinalIgnoreCase);
			Assert.Equal(8, vm.CurrentEntries.Length);

			// 开启自定义隐藏规则：默认规则即时隐藏 bin / obj / .vs / Alpha.csproj.user / ~$Draft.docx 共 5 项，仅剩 src / Alpha.slnx / Program.cs
			vm.IsCustomHideRulesEnabled = true;
			Assert.Equal(3, vm.CurrentEntries.Length);
			Assert.DoesNotContain(vm.CurrentEntries, e => string.Equals(e.Name, "bin", StringComparison.OrdinalIgnoreCase));
			Assert.DoesNotContain(vm.CurrentEntries, e => string.Equals(e.Name, "Alpha.csproj.user", StringComparison.OrdinalIgnoreCase));
			Assert.DoesNotContain(vm.CurrentEntries, e => string.Equals(e.Name, "~$Draft.docx", StringComparison.OrdinalIgnoreCase));
			Assert.Contains("已按规则隐藏 5 项", vm.StatusSummaryText);

			// 逆流程：混合非法正则表达式规则、仅目录正则规则与禁用规则，验证非法正则安全跳过且有效规则正常生效
			CompiledCustomHideFilter customCompiled = CompiledCustomHideFilter.Compile([
				new CustomHideRuleModel { IsEnabled = true, Name = "非法正则", Expression = "([broken_regex", UseRegex = true },
				new CustomHideRuleModel { IsEnabled = false, Name = "已禁用", Expression = "Program.cs", TargetKind = SearchTargetKind.FilesOnly },
				new CustomHideRuleModel { IsEnabled = true, Name = "仅隐藏目录正则", Expression = @"^(bin|obj|\.vs)$", TargetKind = SearchTargetKind.DirectoriesOnly, UseRegex = true },
			]);
			Assert.Equal(1, customCompiled.ActiveRuleCount);
			DateTime now = DateTime.Now;
			FileEntry binFileFake = new("bin", @"D:\Fake\bin", string.Empty, FileEntryKind.File, FileAttributes.Normal, 10, now, now);
			FileEntry binDirReal = new("bin", @"D:\Fake\bin", string.Empty, FileEntryKind.Directory, FileAttributes.Directory, 0, now, now);
			Assert.False(customCompiled.ShouldHide(in binFileFake));
			Assert.True(customCompiled.ShouldHide(in binDirReal));

			// 关闭自定义隐藏规则：无需重新扫描磁盘即可 0ms 还原全部 8 项
			vm.IsCustomHideRulesEnabled = false;
			Assert.Equal(8, vm.CurrentEntries.Length);

			// 打开第二个标签页并锁定第一个标签，保存为标签组工作区快照
			vm.ToggleTabLock(vm.Tabs[0]);
			ExplorerTabViewModel secondTab = vm.OpenNewTab(ExplorerLocation.FromLocalPath(dirB), activate: true);
			await vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(dirB), recordHistory: false, syncTree: false);
			Assert.Equal(2, vm.Tabs.Count);
			Assert.Same(secondTab, vm.ActiveTab);

			TabWorkspaceSnapshotModel captured = vm.CaptureCurrentTabWorkspaceSnapshot("双仓库联调工作区");
			Assert.Equal("双仓库联调工作区", captured.Name);
			Assert.Equal(1, captured.ActiveTabIndex);
			Assert.Equal(2, captured.Tabs.Count);
			Assert.True(captured.Tabs[0].IsLocked);

			// 切换至单标签“此电脑”后一键还原工作区快照
			using MainWindowViewModel vmRestored = MainWindowViewModel.CreateSingleTab(null);
			await vmRestored.RestoreTabWorkspaceAsync(captured);
			Assert.Equal(2, vmRestored.Tabs.Count);
			Assert.True(vmRestored.Tabs[0].IsLocked);
			Assert.Equal(ExplorerLocation.NormalizeLocalPath(dirA), vmRestored.Tabs[0].CurrentLocation.Path);
			Assert.Equal(ExplorerLocation.NormalizeLocalPath(dirB), vmRestored.ActiveTab?.CurrentLocation.Path);
			Assert.Equal(2, vmRestored.CurrentEntries.Length);
		} finally {
			AppSettingsService.Instance.Model.EnableCustomHideRules = origEnableHide;
			AppSettingsService.Instance.Model.CustomHideRulesInitialized = origHideInit;
			AppSettingsService.Instance.Model.CustomHideRules = origHideRules;
			AppSettingsService.Instance.Model.ShowTopmostButtonInTitleBar = origShowPin;
			AppSettingsService.Instance.Model.SavedTabWorkspaces = origWorkspaces;
			AppSettingsService.Instance.SaveSettings();
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}
}
