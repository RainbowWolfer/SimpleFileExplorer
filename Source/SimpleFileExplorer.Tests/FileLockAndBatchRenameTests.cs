using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Views.Dialogs;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class FileLockAndBatchRenameTests {
	[Fact]
	public void BatchRenameEngine_TransformsRegexNumberingDatesCaseAndDetectsCollisions() {
		DateTime modDate = new(2026, 12, 27, 9, 30, 0);
		List<BatchRenameSourceItem> items = [
			new BatchRenameSourceItem(@"D:\Photos\IMG_2041.JPG", @"D:\Photos", "IMG_2041.JPG", IsDirectory: false, modDate),
			new BatchRenameSourceItem(@"D:\Photos\IMG_2042.JPG", @"D:\Photos", "IMG_2042.JPG", IsDirectory: false, modDate),
			new BatchRenameSourceItem(@"D:\Photos\RAW_Subdir", @"D:\Photos", "RAW_Subdir", IsDirectory: true, modDate, IsIncluded: false),
		];

		// 1. 正则提取 + 前缀修改日期 + 扩展名转小写 + 序号模板
		BatchRenameOptions opts = new(
			Scope: BatchRenameScope.StemOnly,
			FindText: @"^IMG_(\d+)$",
			ReplaceText: "Trip_$1",
			UseRegex: true,
			NumberingMode: BatchRenameNumberingMode.SuffixIndex,
			StartNumber: 1,
			PaddingDigits: 2,
			DateMode: BatchRenameDateMode.PrefixIsoDate,
			CaseMode: BatchRenameCaseMode.LowercaseExtensionOnly
		);

		BatchRenamePlanResult plan = BatchRenameEngine.ComputePlan(items, opts);
		Assert.True(plan.CanExecute);
		Assert.Equal(2, plan.ChangedReadyCount);
		Assert.Equal(0, plan.ErrorCount);
		Assert.Equal("2026-12-27_Trip_2041_01.jpg", plan.Rows[0].ProposedName);
		Assert.Equal("2026-12-27_Trip_2042_02.jpg", plan.Rows[1].ProposedName);
		Assert.Equal(BatchRenameRowStatus.Excluded, plan.Rows[2].Status);

		// 2. 批次内撞名冲突精准拦截（全部替换为固定无序号同名字符串）
		BatchRenamePlanResult dupPlan = BatchRenameEngine.ComputePlan(
			items,
			new BatchRenameOptions(
				Scope: BatchRenameScope.StemOnly,
				FindText: @"IMG_\d+",
				ReplaceText: "SameName",
				UseRegex: true
			)
		);
		Assert.False(dupPlan.CanExecute);
		Assert.Equal(2, dupPlan.ErrorCount);
		Assert.Equal(BatchRenameRowStatus.ConflictOrInvalid, dupPlan.Rows[0].Status);
		Assert.Equal(BatchRenameRowStatus.ConflictOrInvalid, dupPlan.Rows[1].Status);

		// 3. 非法正则表达式温和提示且不抛未捕获异常
		BatchRenamePlanResult badRxPlan = BatchRenameEngine.ComputePlan(
			items,
			new BatchRenameOptions(FindText: "[unclosed", UseRegex: true)
		);
		Assert.False(badRxPlan.CanExecute);
		Assert.NotNull(badRxPlan.GlobalRegexError);
	}

	[Fact]
	public async Task BatchRenameAsync_HandlesSwapsShiftsCaseOnlyRenameAndSingleStepUndoRedo() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M8_BatchRen_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);

		string pathA = Path.Combine(sandbox, "Alpha.txt");
		string pathB = Path.Combine(sandbox, "Beta.txt");
		string pathShift2 = Path.Combine(sandbox, "item_02.log");
		string pathShift1 = Path.Combine(sandbox, "item_01.log");
		string pathCase = Path.Combine(sandbox, "readme.md");

		await File.WriteAllTextAsync(pathA, "content-A");
		await File.WriteAllTextAsync(pathB, "content-B");
		await File.WriteAllTextAsync(pathShift2, "log-2");
		await File.WriteAllTextAsync(pathShift1, "log-1");
		await File.WriteAllTextAsync(pathCase, "doc-case");

		try {
			FileOperationService.Instance.ClearHistory();

			// 同时包含：A <-> B 互换、02->01 & 01->00 移位、readme.md -> README.md 纯大小写变更
			List<(string SourcePath, string NewName)> batchOps = [
				(pathA, "Beta.txt"),
				(pathB, "Alpha.txt"),
				(pathShift2, "item_01.log"),
				(pathShift1, "item_00.log"),
				(pathCase, "README.md"),
			];

			FileOperationResult renRes = await FileOperationService.Instance.BatchRenameAsync(
				batchOps,
				FileOperationContext.HeadlessSilent
			);
			Assert.True(renRes.IsSuccess, renRes.ErrorMessage);
			Assert.Equal("content-A", await File.ReadAllTextAsync(pathB));
			Assert.Equal("content-B", await File.ReadAllTextAsync(pathA));
			Assert.Equal("log-2", await File.ReadAllTextAsync(Path.Combine(sandbox, "item_01.log")));
			Assert.Equal("log-1", await File.ReadAllTextAsync(Path.Combine(sandbox, "item_00.log")));

			string[] mdFilesAfter = Directory.GetFiles(sandbox, "*.md");
			Assert.Single(mdFilesAfter);
			Assert.Equal("README.md", Path.GetFileName(mdFilesAfter[0]));

			// Ctrl+Z 一次调用即可将全部 5 个项目原子还原回初始名称与对应内容
			Assert.True(FileOperationService.Instance.CanUndo);
			FileOperationResult undoRes = await FileOperationService.Instance.UndoAsync(FileOperationContext.HeadlessSilent);
			Assert.True(undoRes.IsSuccess, undoRes.ErrorMessage);
			Assert.Equal("content-A", await File.ReadAllTextAsync(pathA));
			Assert.Equal("content-B", await File.ReadAllTextAsync(pathB));
			Assert.Equal("log-2", await File.ReadAllTextAsync(pathShift2));
			Assert.Equal("log-1", await File.ReadAllTextAsync(pathShift1));
			Assert.Equal("readme.md", Path.GetFileName(Directory.GetFiles(sandbox, "*.md")[0]));

			// Ctrl+Y 一次调用重新应用整批重命名
			Assert.True(FileOperationService.Instance.CanRedo);
			FileOperationResult redoRes = await FileOperationService.Instance.RedoAsync(FileOperationContext.HeadlessSilent);
			Assert.True(redoRes.IsSuccess, redoRes.ErrorMessage);
			Assert.Equal("content-A", await File.ReadAllTextAsync(pathB));
			Assert.Equal("content-B", await File.ReadAllTextAsync(pathA));
			Assert.Equal("README.md", Path.GetFileName(Directory.GetFiles(sandbox, "*.md")[0]));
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
	public async Task FileLockInspectorService_DetectsChildProcessExclusiveLockOnFileAndDirectoryAndUnlocksCleanly() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M8_Lock_" + Guid.NewGuid().ToString("N"));
		string nestedDir = Path.Combine(sandbox, "SubModule");
		_ = Directory.CreateDirectory(nestedDir);
		string lockedFile = Path.Combine(nestedDir, "LockedArtifact.dll");
		await File.WriteAllBytesAsync(lockedFile, [1, 2, 3, 4]);

		string readySignalFile = Path.Combine(sandbox, "lock_ready.flag");
		string psScript = $"$fs = [System.IO.File]::Open('{lockedFile.Replace("'", "''")}', 'Open', 'ReadWrite', 'None'); " +
			$"[System.IO.File]::WriteAllText('{readySignalFile.Replace("'", "''")}', 'locked'); " +
			"Start-Sleep -Seconds 30";

		ProcessStartInfo psi = new("powershell.exe") {
			Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -Command \"{psScript}\"",
			UseShellExecute = false,
			CreateNoWindow = true,
		};

		using Process lockerProc = Process.Start(psi)!;
		try {
			for (int i = 0; i < 60 && !File.Exists(readySignalFile); i++) {
				await Task.Delay(50);
			}
			Assert.True(File.Exists(readySignalFile), "测试占用子进程未能在预期时间内建立文件锁");

			// 1. 微秒级内核 DELETE 权限共享冲突探测命中
			Assert.True(FileLockInspectorService.Instance.HasImmediateDeleteSharingViolation([lockedFile]));

			// 2. 无论直接检查文件还是检查上层父目录 sandbox，均能通过 Restart Manager 精确定位到占用子进程 PID
			IReadOnlyList<LockingProcessInfo> dirLocks = await FileLockInspectorService.Instance.InspectLocksAsync([sandbox]);
			Assert.Contains(dirLocks, p => p.ProcessId == lockerProc.Id && p.CanTerminate);

			// 3. 调用安全结束接口释放占用后，共享冲突消失且目录可干净删除
			ProcessTerminationSummary termSummary = await FileLockInspectorService.Instance.TerminateProcessesAsync(dirLocks);
			Assert.True(termSummary.AllSucceeded);
			Assert.False(FileLockInspectorService.Instance.HasImmediateDeleteSharingViolation([lockedFile]));
		} finally {
			try {
				if (!lockerProc.HasExited) {
					lockerProc.Kill();
				}
			} catch {
			}
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public void BatchRenameDialogViewModel_UpdatesPreviewAndProducesResultOperations() {
		DateTime now = new(2026, 12, 27, 1, 0, 0);
		List<FileEntry> entries = [
			new FileEntry("Draft_A.txt", @"D:\Docs\Draft_A.txt", ".txt", FileEntryKind.File, FileAttributes.Normal, 10, now, now),
			new FileEntry("Draft_B.txt", @"D:\Docs\Draft_B.txt", ".txt", FileEntryKind.File, FileAttributes.Normal, 20, now, now),
		];

		BatchRenameDialogParameter param = new(entries);
		BatchRenameDialogViewModel vm = new();
		vm.InitializeDialogCommands();
		((DevExpress.Mvvm.ISupportParentViewModel)vm).ParentViewModel = new object();
		((DevExpress.Mvvm.ISupportParameter)vm).Parameter = param;

		vm.FindText = "Draft";
		vm.ReplaceText = "Final";
		vm.SelectedNumberingMode = BatchRenameNumberingMode.SuffixIndex;
		vm.SelectedPaddingDigits = 2;

		Assert.Equal("Final_A_01.txt", vm.PreviewRows[0].ProposedName);
		Assert.Equal("Final_B_02.txt", vm.PreviewRows[1].ProposedName);

		DialogCommandResult res = new();
		vm.ConfirmCommand.Execute(res);
		Assert.True(res.DialogResultFlag);
		Assert.NotNull(param.ResultOperations);
		Assert.Equal(2, param.ResultOperations!.Count);
	}
}
