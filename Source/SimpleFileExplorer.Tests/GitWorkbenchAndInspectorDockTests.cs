using SimpleFileExplorer.Framework.Controls;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Strings;
using SimpleFileExplorer.ViewModels;
using SimpleFileExplorer.Views.Dialogs;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class GitWorkbenchAndInspectorDockTests {
	[Fact]
	public async Task SandboxGitRepository_FullLifecycle_WorksEndToEnd() {
		string tempDir = Path.Combine(Path.GetTempPath(), $"SfeGitM26Test_{Guid.NewGuid():N}");
		Directory.CreateDirectory(tempDir);
		try {
			IGitWorkbenchService svc = GitWorkbenchService.Instance;

			// 1. 初始化仓库并配置本地身份与禁用签名（避免宿主 GPG 阻塞）
			GitOperationResult initRes = await svc.InitRepositoryAsync(tempDir);
			Assert.True(initRes.Success, initRes.Message);
			Assert.True(Directory.Exists(Path.Combine(tempDir, ".git")));

			RunGit(tempDir, "config user.name SfeTest");
			RunGit(tempDir, "config user.email test@example.com");
			RunGit(tempDir, "config commit.gpgsign false");

			// 2. 未born HEAD：写入文件 -> 查询状态 -> Stage -> Unstage（逆流程边界）
			string programPath = Path.Combine(tempDir, "Program.cs");
			await File.WriteAllTextAsync(programPath, "namespace Demo;\r\npublic static class Program {\r\n\tpublic static int Value() => 1;\r\n}\r\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

			GitWorkingTreeStatus initialStatus = await svc.QueryWorkingTreeStatusAsync(tempDir);
			Assert.False(initialStatus.HasCommits);
			Assert.Empty(initialStatus.StagedChanges);
			Assert.Contains(initialStatus.UnstagedChanges, c => c.RelativePath == "Program.cs");

			GitOperationResult stageRes = await svc.StageFilesAsync(tempDir, ["Program.cs"]);
			Assert.True(stageRes.Success, stageRes.Message);

			GitWorkingTreeStatus afterStage = await svc.QueryWorkingTreeStatusAsync(tempDir);
			Assert.Contains(afterStage.StagedChanges, c => c.RelativePath == "Program.cs");
			Assert.Empty(afterStage.UnstagedChanges);

			GitOperationResult unstageUnbornRes = await svc.UnstageFilesAsync(tempDir, ["Program.cs"]);
			Assert.True(unstageUnbornRes.Success, unstageUnbornRes.Message);

			GitWorkingTreeStatus afterUnstage = await svc.QueryWorkingTreeStatusAsync(tempDir);
			Assert.Empty(afterUnstage.StagedChanges);
			Assert.Contains(afterUnstage.UnstagedChanges, c => c.RelativePath == "Program.cs");

			// 3. 全部暂存并提交多行中文消息（校验无 UTF-8 BOM）
			GitOperationResult stageAllRes = await svc.StageAllAsync(tempDir);
			Assert.True(stageAllRes.Success, stageAllRes.Message);

			const string chineseSubject = "feat: 初始提交";
			const string chineseMessage = $"{chineseSubject}\n\n- 验证无 BOM UTF-8 标准输入";
			GitOperationResult commitRes = await svc.CommitAsync(tempDir, chineseMessage);
			Assert.True(commitRes.Success, commitRes.Message);

			IReadOnlyList<GitCommitInfo> firstLog = await svc.QueryCommitLogAsync(tempDir, maxCount: 20);
			Assert.Single(firstLog);
			Assert.Equal(chineseSubject, firstLog[0].Subject);
			Assert.False(firstLog[0].Subject.StartsWith('\uFEFF'));

			GitCommitDetail firstDetail = await svc.QueryCommitDetailAsync(tempDir, firstLog[0].Hash);
			Assert.DoesNotContain('\uFEFF', firstDetail.FullMessage);
			Assert.Contains("验证无 BOM UTF-8 标准输入", firstDetail.FullMessage);
			Assert.Contains(firstDetail.ChangedFiles, f => f.RelativePath == "Program.cs");

			string mainBranch = RunGit(tempDir, "rev-parse --abbrev-ref HEAD").Trim();

			// 4. 修改 C# 文件并新增未跟踪文件 -> DiffPlex + 语法高亮语言识别 + Discard 丢弃测试
			string originalProgram = await File.ReadAllTextAsync(programPath);
			string modifiedProgram = originalProgram.Replace("=> 1;", "=> 42;", StringComparison.Ordinal) + "// extra line\r\n";
			await File.WriteAllTextAsync(programPath, modifiedProgram, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

			string scratchPath = Path.Combine(tempDir, "scratch.tmp");
			await File.WriteAllTextAsync(scratchPath, "temp", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

			GitWorkingTreeStatus dirtyStatus = await svc.QueryWorkingTreeStatusAsync(tempDir);
			GitWorkingFileChange programChange = Assert.Single(dirtyStatus.UnstagedChanges, c => c.RelativePath == "Program.cs");
			GitWorkingFileChange scratchChange = Assert.Single(dirtyStatus.UnstagedChanges, c => c.RelativePath == "scratch.tmp");

			GitDiffDocument diffDoc = await svc.BuildWorkingFileDiffAsync(tempDir, programChange);
			Assert.Equal("csharp", diffDoc.SyntaxLanguageId);
			Assert.True(diffDoc.AddedLineCount > 0);
			Assert.NotEmpty(diffDoc.UnifiedRows);
			Assert.NotEmpty(diffDoc.SideBySideRows);

			GitOperationResult discardRes = await svc.DiscardUnstagedAsync(tempDir, [programChange, scratchChange]);
			Assert.True(discardRes.Success, discardRes.Message);
			Assert.False(File.Exists(scratchPath));
			Assert.Equal(originalProgram, await File.ReadAllTextAsync(programPath));

			// 5. 分支创建、双路提交与 --no-ff 合并 -> 拓扑泳道图校验
			GitOperationResult branchRes = await svc.CheckoutBranchAsync(tempDir, "feature/ui", createNew: true);
			Assert.True(branchRes.Success, branchRes.Message);

			string helperPath = Path.Combine(tempDir, "Helper.ts");
			await File.WriteAllTextAsync(helperPath, "export const answer: number = 42;\r\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
			Assert.True((await svc.StageAllAsync(tempDir)).Success);
			Assert.True((await svc.CommitAsync(tempDir, "feat: add helper")).Success);

			GitOperationResult checkoutMain = await svc.CheckoutBranchAsync(tempDir, mainBranch, createNew: false);
			Assert.True(checkoutMain.Success, checkoutMain.Message);

			await File.WriteAllTextAsync(programPath, originalProgram.Replace("=> 1;", "=> 2;", StringComparison.Ordinal), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
			Assert.True((await svc.StageAllAsync(tempDir)).Success);
			Assert.True((await svc.CommitAsync(tempDir, "chore: update main")).Success);

			RunGit(tempDir, "merge --no-ff feature/ui -m \"merge feature/ui\"");

			IReadOnlyList<GitBranchInfo> branches = await svc.QueryBranchesAsync(tempDir);
			Assert.Contains(branches, b => b.Name == "feature/ui" && !b.IsCurrent);
			Assert.Contains(branches, b => b.Name == mainBranch && b.IsCurrent);

			IReadOnlyList<GitCommitInfo> graphLog = await svc.QueryCommitLogAsync(tempDir, maxCount: 50);
			Assert.True(graphLog.Count >= 4);
			Assert.Contains(graphLog, c => c.ParentHashes.Count == 2);

			IReadOnlyList<(string Hash, IReadOnlyList<string> ParentHashes)> graphInputs =
				graphLog.Select(c => (c.Hash, c.ParentHashes)).ToList();
			IReadOnlyList<GitCommitGraphNodeLayout> layouts = GitCommitGraphLayoutEngine.BuildLayout(graphInputs);
			Assert.Equal(graphLog.Count, layouts.Count);
			Assert.True(layouts.Max(l => l.TotalLaneCount) >= 2);
			Assert.Contains(layouts, l => l.IsMergeCommit);

			// 6. 单文件历史过滤（仅命中 Helper.ts）
			IReadOnlyList<GitCommitInfo> helperHistory = await svc.QueryCommitLogAsync(tempDir, maxCount: 50, filterRelativePath: "Helper.ts");
			Assert.Single(helperHistory);
			Assert.Equal("feat: add helper", helperHistory[0].Subject);

			// 7. Stash 推入与弹出往返
			await File.WriteAllTextAsync(helperPath, "export const answer: number = 99;\r\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
			GitOperationResult stashPushRes = await svc.StashPushAsync(tempDir, "temp-wip");
			Assert.True(stashPushRes.Success, stashPushRes.Message);

			IReadOnlyList<GitStashEntry> stashesAfterPush = await svc.QueryStashesAsync(tempDir);
			Assert.Single(stashesAfterPush);
			Assert.Equal(0, (await svc.QueryWorkingTreeStatusAsync(tempDir)).TotalChangedCount);

			GitOperationResult stashPopRes = await svc.StashApplyOrPopAsync(tempDir, 0, pop: true);
			Assert.True(stashPopRes.Success, stashPopRes.Message);
			Assert.Empty(await svc.QueryStashesAsync(tempDir));
			Assert.Contains("99", await File.ReadAllTextAsync(helperPath));
		} finally {
			DeleteDirectoryForce(tempDir);
		}
	}

	[Fact]
	public void ExplorerLocation_GitWorkbench_RoundTripsWithoutMiddleDot() {
		ExplorerLocation loc = ExplorerLocation.CreateGitWorkbench(@"D:\RepoSample", @"src\App.cs");
		Assert.True(loc.IsGitLocation);
		Assert.Equal(LocationKind.Custom, loc.Kind);
		Assert.Equal("git", loc.Scheme);

		string address = loc.AddressText;
		Assert.True(ExplorerLocation.TryParse(address, out ExplorerLocation parsed));
		Assert.True(parsed.IsGitLocation);
		Assert.Equal(loc.Path, parsed.Path);
		Assert.Equal(loc.Query, parsed.Query);

		string tabTitle = loc.GetSmartTabTitle();
		Assert.Contains("RepoSample", tabTitle, StringComparison.OrdinalIgnoreCase);
		Assert.DoesNotContain('·', tabTitle);
		Assert.DoesNotContain('·', loc.DisplayName);
	}

	[Fact]
	public void InspectorDock_NonGitBehavior_AutoHideAndAlwaysShowTransitions() {
		NonGitDockBehavior original = AppSettingsService.Instance.Model.NonGitDockBehavior;
		string plainDir = Path.Combine(Path.GetTempPath(), $"SfePlainDock_{Guid.NewGuid():N}");
		Directory.CreateDirectory(plainDir);
		using FilePreviewPaneViewModel pane = new();
		try {
			GitRepositorySnapshot repoSnap = new(
				isRepository: true,
				repositoryRoot: @"D:\FakeRepo",
				branchName: "main",
				isDetachedHead: false,
				modifiedCount: 1,
				addedCount: 0,
				deletedCount: 0,
				untrackedCount: 0,
				conflictedCount: 0,
				badgesByPath: []
			);

			// AutoHideAndRestore：进入仓库切到 Git -> 去普通目录隐藏回退 Preview -> 回仓库记忆恢复 Git
			AppSettingsService.Instance.Model.NonGitDockBehavior = NonGitDockBehavior.AutoHideAndRestore;
			pane.UpdateWorkspaceGitContext(@"D:\FakeRepo", repoSnap);
			Assert.True(pane.IsGitDockTabAvailable);

			pane.ActiveDockPage = InspectorDockPage.Git;
			Assert.Equal(InspectorDockPage.Git, pane.ActiveDockPage);

			pane.UpdateWorkspaceGitContext(plainDir, GitRepositorySnapshot.NotARepository);
			Assert.False(pane.IsGitDockTabAvailable);
			Assert.Equal(InspectorDockPage.Preview, pane.ActiveDockPage);

			pane.UpdateWorkspaceGitContext(@"D:\FakeRepo", repoSnap);
			Assert.True(pane.IsGitDockTabAvailable);
			Assert.Equal(InspectorDockPage.Git, pane.ActiveDockPage);

			// 用户显式切回 Preview 后，再离开再回来应保持 Preview
			pane.ActiveDockPage = InspectorDockPage.Preview;
			pane.UpdateWorkspaceGitContext(plainDir, GitRepositorySnapshot.NotARepository);
			pane.UpdateWorkspaceGitContext(@"D:\FakeRepo", repoSnap);
			Assert.Equal(InspectorDockPage.Preview, pane.ActiveDockPage);

			// AlwaysShowWithInit：普通目录常驻显示 Git 页并允许初始化
			AppSettingsService.Instance.Model.NonGitDockBehavior = NonGitDockBehavior.AlwaysShowWithInit;
			pane.UpdateWorkspaceGitContext(plainDir, GitRepositorySnapshot.NotARepository);
			Assert.True(pane.IsGitDockTabAvailable);
			Assert.True(pane.GitSubPane.CanInitInCurrentLocation);
			pane.ActiveDockPage = InspectorDockPage.Git;
			Assert.Equal(InspectorDockPage.Git, pane.ActiveDockPage);
		} finally {
			AppSettingsService.Instance.Model.NonGitDockBehavior = original;
			DeleteDirectoryForce(plainDir);
		}
	}

	[Fact]
	public void ShortcutAndSettingsSearch_GitWorkbenchAndDockSetting_AreRegistered() {
		ShortcutActionDefinition? def = KeyboardShortcutService.GetDefinition(ShortcutActionIds.ToolsOpenGitWorkbench);
		Assert.NotNull(def);
		Assert.Equal("Ctrl+Shift+G", def.DefaultPrimary);

		SettingsDialogViewModel settingsVm = new();
		settingsVm.SearchFilterText = "非 Git";
		Assert.Contains(settingsVm.VisibleNavigationNodes, n => !n.IsGroupHeader && n.Key == SettingsCategoryKeys.TreeAndList);

		settingsVm.SearchFilterText = "副面板";
		Assert.Contains(settingsVm.VisibleNavigationNodes, n => !n.IsGroupHeader && n.Key == SettingsCategoryKeys.TreeAndList);

		settingsVm.SearchFilterText = "初始化";
		Assert.Contains(settingsVm.VisibleNavigationNodes, n => !n.IsGroupHeader && n.Key == SettingsCategoryKeys.TreeAndList);
	}

	[Fact]
	public async Task BrokenOrNonGitDirectory_DoesNotFabricateCleanWorktreeOrDuplicateErrorAndDisablesMutations() {
		string plainDir = Path.Combine(Path.GetTempPath(), $"SfeBrokenGit_{Guid.NewGuid():N}");
		_ = Directory.CreateDirectory(plainDir);
		try {
			using GitWorkbenchViewModel workbenchVm = new();
			await workbenchVm.LoadRepositoryAsync(plainDir);

			Assert.False(string.IsNullOrEmpty(workbenchVm.ErrorMessage));
			Assert.False(workbenchVm.CanOperateRepository);
			Assert.Empty(workbenchVm.CommitRows);
			Assert.False(workbenchVm.FetchCommand.CanExecute(null));
			Assert.False(workbenchVm.PullCommand.CanExecute(null));
			Assert.False(workbenchVm.PushCommand.CanExecute(null));

			using GitInspectorSubPaneViewModel subPaneVm = new();
			GitRepositorySnapshot fakeRepoSnap = new(
				isRepository: true,
				repositoryRoot: plainDir,
				branchName: "main",
				isDetachedHead: false,
				modifiedCount: 1,
				addedCount: 0,
				deletedCount: 0,
				untrackedCount: 0,
				conflictedCount: 0,
				badgesByPath: []
			);
			subPaneVm.UpdateContext(plainDir, fakeRepoSnap, shouldLoadDetails: false);
			await subPaneVm.RefreshAsync();

			Assert.False(string.IsNullOrEmpty(subPaneVm.ErrorMessage));
			Assert.False(subPaneVm.CanOperateRepository);
			Assert.False(subPaneVm.PullCommand.CanExecute(null));
			Assert.False(subPaneVm.PushCommand.CanExecute(null));
			Assert.True(string.IsNullOrEmpty(subPaneVm.ActiveDiff.InfoMessage));
		} finally {
			DeleteDirectoryForce(plainDir);
		}
	}

	[Fact]
	public async Task GitWorkbenchAndSubPane_HideCleanWorktreeRowAndShowCompactCommitTree() {
		string tempDir = Path.Combine(Path.GetTempPath(), $"SfeGitTreeUx_{Guid.NewGuid():N}");
		_ = Directory.CreateDirectory(tempDir);
		try {
			IGitWorkbenchService svc = GitWorkbenchService.Instance;
			Assert.True((await svc.InitRepositoryAsync(tempDir)).Success);
			RunGit(tempDir, "config user.name SfeTest");
			RunGit(tempDir, "config user.email test@example.com");
			RunGit(tempDir, "config commit.gpgsign false");

			string filePath = Path.Combine(tempDir, "Notes.txt");
			await File.WriteAllTextAsync(filePath, "hello\r\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
			Assert.True((await svc.StageAllAsync(tempDir)).Success);
			Assert.True((await svc.CommitAsync(tempDir, "feat: initial notes")).Success);

			// 1. 干净仓库：工作台与副面板均不显示冗余工作区首行，默认直接选中 HEAD 并载入其文件与 Diff
			using GitWorkbenchViewModel workbenchVm = new();
			await workbenchVm.LoadRepositoryAsync(tempDir);

			Assert.Single(workbenchVm.CommitRows);
			Assert.False(workbenchVm.CommitRows[0].IsWorktreeRow);
			Assert.Equal("feat: initial notes", workbenchVm.CommitRows[0].Subject);
			Assert.Same(workbenchVm.CommitRows[0], workbenchVm.SelectedCommitRow);
			Assert.DoesNotContain(workbenchVm.CommitRows, r => r.Subject.Contains("干净", StringComparison.Ordinal));
			Assert.Contains(workbenchVm.SelectedRowFiles, f => f.RelativePath == "Notes.txt");

			using GitInspectorSubPaneViewModel subPaneVm = new();
			GitRepositorySnapshot cleanSnap = new(true, tempDir, "main", false, 0, 0, 0, 0, 0, []);
			subPaneVm.UpdateContext(tempDir, cleanSnap, shouldLoadDetails: false);
			await subPaneVm.RefreshAsync();

			Assert.Single(subPaneVm.CommitRows);
			Assert.False(subPaneVm.CommitRows[0].IsWorktreeRow);
			Assert.Same(subPaneVm.CommitRows[0], subPaneVm.SelectedCommitRow);
			Assert.Equal(Visibility.Collapsed, subPaneVm.WorktreeCommitBarVisibility);
			Assert.Contains(subPaneVm.SelectedRowFiles, f => f.RelativePath == "Notes.txt");

			// 2. 产生未提交更改后：置顶出现“未提交更改”节点并自动选中，展开提交栏
			await File.WriteAllTextAsync(filePath, "hello\r\nworld\r\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
			await workbenchVm.RefreshAsync();
			await subPaneVm.RefreshAsync();

			Assert.Equal(2, workbenchVm.CommitRows.Count);
			Assert.True(workbenchVm.CommitRows[0].IsWorktreeRow);
			Assert.Equal(AppStrings.GitUi_UncommittedChanges, workbenchVm.CommitRows[0].Subject);
			Assert.Equal(LocalizationManager.FormatText(AppStrings.GitUi_FilesCountShortFormat, 1), workbenchVm.CommitRows[0].ShortHash);
			Assert.Equal(AppStrings.GitUi_WorkingTree, workbenchVm.CommitRows[0].TimeText);

			Assert.Equal(2, subPaneVm.CommitRows.Count);
			Assert.True(subPaneVm.CommitRows[0].IsWorktreeRow);
			Assert.Same(subPaneVm.CommitRows[0], subPaneVm.SelectedCommitRow);
			Assert.Equal(Visibility.Visible, subPaneVm.WorktreeCommitBarVisibility);
			Assert.Contains(subPaneVm.SelectedRowFiles, f => f.RelativePath == "Notes.txt");
		} finally {
			DeleteDirectoryForce(tempDir);
		}
	}

	[Fact]
	public async Task GitNetworkMutation_ShowsProgressDisablesButtonsAndSupportsCancellation() {
		string tempDir = Path.Combine(Path.GetTempPath(), $"SfeGitBusyUx_{Guid.NewGuid():N}");
		_ = Directory.CreateDirectory(tempDir);
		try {
			IGitWorkbenchService svc = GitWorkbenchService.Instance;
			Assert.True((await svc.InitRepositoryAsync(tempDir)).Success);
			RunGit(tempDir, "config user.name SfeTest");
			RunGit(tempDir, "config user.email test@example.com");
			RunGit(tempDir, "config commit.gpgsign false");

			using GitWorkbenchViewModel workbenchVm = new();
			await workbenchVm.LoadRepositoryAsync(tempDir);

			TaskCompletionSource<GitOperationResult> pullGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
			bool tokenCanceled = false;
			Task<bool> runningTask = workbenchVm.RunMutationAsync(GitActiveOperationKind.Pulling, async ct => {
				using CancellationTokenRegistration reg = ct.Register(() => {
					tokenCanceled = true;
					_ = pullGate.TrySetCanceled(ct);
				});
				return await pullGate.Task;
			});

			Assert.True(workbenchVm.IsBusy);
			Assert.True(workbenchVm.IsOperationInProgress);
			Assert.Equal(Visibility.Visible, workbenchVm.ProgressBarVisibility);
			Assert.True(workbenchVm.IsPulling);
			Assert.Equal(AppStrings.GitUi_Pulling, workbenchVm.PullButtonLabel);
			Assert.True(workbenchVm.CanCancelActiveOperation);
			Assert.Equal(Visibility.Visible, workbenchVm.CancelOperationVisibility);
			Assert.False(workbenchVm.CanOperateRepository);
			Assert.False(workbenchVm.FetchCommand.CanExecute(null));
			Assert.False(workbenchVm.PullCommand.CanExecute(null));
			Assert.False(workbenchVm.PushCommand.CanExecute(null));
			Assert.False(workbenchVm.RefreshCommand.CanExecute(null));

			workbenchVm.CancelActiveOperationCommand.Execute(null);
			bool result = await runningTask;

			Assert.False(result);
			Assert.True(tokenCanceled);
			Assert.Equal(AppStrings.GitUi_OperationCancelled, workbenchVm.StatusMessage);
			Assert.True(string.IsNullOrEmpty(workbenchVm.ErrorMessage));
			Assert.False(workbenchVm.IsBusy);
			Assert.False(workbenchVm.IsOperationInProgress);
			Assert.Equal(AppStrings.GitUi_Pull, workbenchVm.PullButtonLabel);
			Assert.Equal(Visibility.Collapsed, workbenchVm.CancelOperationVisibility);
			Assert.True(workbenchVm.CanOperateRepository);
			Assert.True(workbenchVm.FetchCommand.CanExecute(null));
			Assert.True(workbenchVm.RefreshCommand.CanExecute(null));

			using GitInspectorSubPaneViewModel subPaneVm = new();
			GitRepositorySnapshot snap = new(true, tempDir, "main", false, 0, 0, 0, 0, 0, []);
			subPaneVm.UpdateContext(tempDir, snap, shouldLoadDetails: false);
			await subPaneVm.RefreshAsync();

			TaskCompletionSource<GitOperationResult> fetchGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
			bool subCanceled = false;
			Task<bool> subTask = subPaneVm.ExecuteMutationAsync(GitActiveOperationKind.Fetching, async ct => {
				using CancellationTokenRegistration reg = ct.Register(() => {
					subCanceled = true;
					_ = fetchGate.TrySetCanceled(ct);
				});
				return await fetchGate.Task;
			});

			Assert.True(subPaneVm.IsOperationInProgress);
			Assert.True(subPaneVm.IsFetching);
			Assert.Equal(AppStrings.GitUi_Fetching, subPaneVm.FetchButtonLabel);
			Assert.True(subPaneVm.CanCancelActiveOperation);
			Assert.False(subPaneVm.PullCommand.CanExecute(null));
			Assert.False(subPaneVm.PushCommand.CanExecute(null));
			Assert.False(subPaneVm.RefreshCommand.CanExecute(null));

			subPaneVm.CancelActiveOperationCommand.Execute(null);
			Assert.False(await subTask);
			Assert.True(subCanceled);
			Assert.False(subPaneVm.IsOperationInProgress);
			Assert.Equal(AppStrings.GitUi_Fetch, subPaneVm.FetchButtonLabel);
			Assert.True(subPaneVm.CanOperateRepository);
		} finally {
			DeleteDirectoryForce(tempDir);
		}
	}

	[Fact]
	public void ThinLinearProgressBar_DoesNotStartAnimationWhenUnloaded() {
		Exception? threadEx = null;
		bool slidingWhileUnloaded = true;
		Thread sta = new(() => {
			try {
				ThinLinearProgressBar bar = new() {
					Width = 240,
					Height = 2,
					IsIndeterminate = true,
				};
				slidingWhileUnloaded = bar.IsSlidingActive;
			} catch (Exception ex) {
				threadEx = ex;
			}
		});
		sta.SetApartmentState(ApartmentState.STA);
		sta.Start();
		sta.Join();

		Assert.Null(threadEx);
		Assert.False(slidingWhileUnloaded);
	}

	private static string RunGit(string workingDir, string arguments) {
		ProcessStartInfo psi = new() {
			FileName = "git",
			Arguments = arguments,
			WorkingDirectory = workingDir,
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
			StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
		};
		using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git.");
		string stdout = proc.StandardOutput.ReadToEnd();
		string stderr = proc.StandardError.ReadToEnd();
		proc.WaitForExit();
		if (proc.ExitCode != 0) {
			throw new InvalidOperationException($"git {arguments} failed ({proc.ExitCode}): {stderr}");
		}
		return stdout;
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
