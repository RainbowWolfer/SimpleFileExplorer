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
		((SimpleFileExplorer.Framework.Mvvm.ISupportParentViewModel)vm).ParentViewModel = new object();
		((SimpleFileExplorer.Framework.Mvvm.ISupportParameter)vm).Parameter = param;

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

	[Fact]
	public async Task CopyDirectoryTree_WithConcurrentReadersWatcherPreviewAndCwdDrift_LeavesZeroSelfLockAndMovesCleanly() {
		// 1x1 合法 PNG 字节载荷（用于触发真实 WIC 解码与分辨率嗅探）
		byte[] validPng1x1 = Convert.FromBase64String(
			"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="
		);

		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_SelfLock_CopyMove_" + Guid.NewGuid().ToString("N"));
		string originRoot = Path.Combine(sandbox, "Origin");
		string srcUsbDir = Path.Combine(originRoot, "U盘");
		string srcSub2 = Path.Combine(srcUsbDir, "2026年12月24日", "MAX-F-U-002");
		string srcSub3 = Path.Combine(srcUsbDir, "2026年12月24日", "MAX-F-U-003");
		string docsDir = Path.Combine(sandbox, "文档");
		string archiveDestDir = Path.Combine(sandbox, "备份");

		_ = Directory.CreateDirectory(srcSub2);
		_ = Directory.CreateDirectory(srcSub3);
		_ = Directory.CreateDirectory(docsDir);
		_ = Directory.CreateDirectory(archiveDestDir);

		for (int i = 1; i <= 8; i++) {
			await File.WriteAllBytesAsync(Path.Combine(srcSub2, $"capture_{i:D2}.png"), validPng1x1);
			await File.WriteAllTextAsync(Path.Combine(srcSub3, $"log_{i:D2}.json"), $"{{\"channel\":{i}}}");
		}
		await File.WriteAllBytesAsync(Path.Combine(srcSub2, "preview_sample.mp4"), [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70]);

		string origBaseCwd = ExplorerLocation.NormalizeLocalPath(AppDomain.CurrentDomain.BaseDirectory);
		FileStream? simulatedPreviewStream = null;
		using ActiveDirectoryWatchController activeWatcher = new(_ => { });

		try {
			FileOperationService.Instance.ClearHistory();

			// 1. 递归复制多层目录树到“文档\U盘”：验证 SingleItemProgressSink 不泄漏子项 IShellItem RCW，且顶层产物路径不被深层子文件覆盖
			FileOperationResult copyRes = await FileOperationService.Instance.CopyAsync(
				[srcUsbDir],
				docsDir,
				FileOperationContext.HeadlessSilent
			);
			Assert.True(copyRes.IsSuccess, copyRes.ErrorMessage);

			string copiedUsbDir = ExplorerLocation.NormalizeLocalPath(Path.Combine(docsDir, "U盘"));
			Assert.Single(copyRes.AffectedDestinationPaths);
			Assert.Equal(copiedUsbDir, ExplorerLocation.NormalizeLocalPath(copyRes.AffectedDestinationPaths[0]));
			Assert.True(Directory.Exists(copiedUsbDir));

			// 2. 对抗注入四重自占用源：
			//    (a) 后台缩略图预生成、图标、扩展元数据、文件夹大小与结构探测并发读取刚复制的子文件；
			//    (b) 模拟内联媒体预览打开子目录视频的 FileStream；
			//    (c) ActiveDirectoryWatchController 监听其子目录“文档\U盘\2026年12月24日”；
			//    (d) 模拟外壳扩展或文件对话框将进程 Environment.CurrentDirectory 偏移至“文档\U盘”。
			string copiedDateDir = Path.Combine(copiedUsbDir, "2026年12月24日");
			string copiedSub2 = Path.Combine(copiedDateDir, "MAX-F-U-002");
			string copiedVideo = Path.Combine(copiedSub2, "preview_sample.mp4");

			DateTime now = DateTime.Now;
			List<FileEntry> childEntries = [];
			foreach (string f in Directory.GetFiles(copiedSub2)) {
				FileInfo fi = new(f);
				childEntries.Add(new FileEntry(fi.Name, fi.FullName, fi.Extension, FileEntryKind.File, FileAttributes.Normal, fi.Length, now, now));
			}

			ThumbnailCacheService.Instance.StartFolderPreGeneration(childEntries, 256, forceAll: true);
			foreach (FileEntry fe in childEntries) {
				_ = FileExtendedMetadataService.Instance.QueryMetadata(in fe, needDimensions: true, needMediaInfo: true, needFileVersion: false);
			}
			Task bgSizeTask = FolderSizeService.Instance.CalculateFoldersAsync([copiedUsbDir]);
			FileEntry usbDirEntry = new("U盘", copiedUsbDir, string.Empty, FileEntryKind.Directory, FileAttributes.Directory, 0, now, now);
			Task bgColorTask = FileNameColorFilterService.Instance.ProbeDirectoryChildFoldersAsync([usbDirEntry]);

			simulatedPreviewStream = new FileStream(
				copiedVideo,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete
			);
			activeWatcher.WatchLocation(ExplorerLocation.FromLocalPath(copiedDateDir));
			Environment.CurrentDirectory = copiedUsbDir;

			bool watcherResumed = false;
			using IDisposable hookToken = ExplorerSelfHandleCoordinator.RegisterTransientReleaseHook((targets, suspendWatchers) => {
				if (simulatedPreviewStream is not null
					&& ExplorerSelfHandleCoordinator.IsSameOrDescendantOfAny(copiedVideo, targets)) {
					simulatedPreviewStream.Dispose();
					simulatedPreviewStream = null;
				}
				if (suspendWatchers
					&& activeWatcher.CurrentWatchedPath is string watched
					&& ExplorerSelfHandleCoordinator.PathsOverlapHierarchy(watched, targets)) {
					activeWatcher.StopWatching();
					return Task.FromResult<Action?>(() => {
						watcherResumed = true;
					});
				}
				return Task.FromResult<Action?>(null);
			});

			// 3. 执行“查看文件占用”同款自释放预检：工作目录立即归位，Restart Manager 检测 0 个本进程自身占用
			await ExplorerSelfHandleCoordinator.ReleaseAndQuiesceAsync([copiedUsbDir]);
			Assert.Equal(origBaseCwd, ExplorerLocation.NormalizeLocalPath(Environment.CurrentDirectory), ignoreCase: true);

			IReadOnlyList<LockingProcessInfo> selfLocks = await FileLockInspectorService.Instance.InspectLocksAsync([copiedUsbDir]);
			Assert.DoesNotContain(selfLocks, static p => p.IsCurrentProcess);

			// 4. 紧接着立即移动整棵“文档\U盘”目录至“备份\U盘”，并验证移动 + 撤销 + 重做全程畅通无阻
			FileOperationResult moveRes = await FileOperationService.Instance.MoveAsync(
				[copiedUsbDir],
				archiveDestDir,
				FileOperationContext.HeadlessSilent
			);
			Assert.True(moveRes.IsSuccess, moveRes.ErrorMessage);
			Assert.True(watcherResumed);

			string movedUsbDir = Path.Combine(archiveDestDir, "U盘");
			Assert.False(Directory.Exists(copiedUsbDir));
			Assert.True(Directory.Exists(movedUsbDir));
			Assert.True(File.Exists(Path.Combine(movedUsbDir, "2026年12月24日", "MAX-F-U-002", "capture_01.png")));

			FileOperationResult undoMove = await FileOperationService.Instance.UndoAsync(FileOperationContext.HeadlessSilent);
			Assert.True(undoMove.IsSuccess, undoMove.ErrorMessage);
			Assert.True(Directory.Exists(copiedUsbDir));
			Assert.False(Directory.Exists(movedUsbDir));

			FileOperationResult redoMove = await FileOperationService.Instance.RedoAsync(FileOperationContext.HeadlessSilent);
			Assert.True(redoMove.IsSuccess, redoMove.ErrorMessage);
			Assert.False(Directory.Exists(copiedUsbDir));
			Assert.True(Directory.Exists(movedUsbDir));

			await Task.WhenAll(bgSizeTask, bgColorTask);
		} finally {
			simulatedPreviewStream?.Dispose();
			activeWatcher.StopWatching();
			ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}
}
