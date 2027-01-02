using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.Services;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class FileOperationsAndClipboardTests {
	[Fact]
	public void FileNameValidator_ValidatesIllegalCharsReservedNamesOverlongWarningAndSelectionCycling() {
		// 非法字符与保留设备名拦截
		FileNameValidationResult invalidChars = FileNameValidator.ValidateRename("bad:name.txt", @"D:\Work");
		Assert.False(invalidChars.IsValid);

		FileNameValidationResult trailingDot = FileNameValidator.ValidateRename("trailing.", @"D:\Work");
		Assert.False(trailingDot.IsValid);

		FileNameValidationResult reservedDevice = FileNameValidator.ValidateRename("con.txt", @"D:\Work");
		Assert.False(reservedDevice.IsValid);

		// >= 260 字符超长路径实时预警（允许通过但标记 IsOverlongPath）
		string deepParent = @"D:\" + new string('a', 245);
		FileNameValidationResult overlong = FileNameValidator.ValidateRename("long_document_name.txt", deepParent);
		Assert.True(overlong.IsValid);
		Assert.True(overlong.IsOverlongPath);
		Assert.True(overlong.FullPathLength >= 260);

		// F2 智能选区与连续按 F2 三段循环（主文件名 -> 全名 -> 扩展名 -> 主文件名）
		(int s0, int l0) = FileNameValidator.GetInitialSelectionRange("archive.tar.gz", isDirectory: false);
		Assert.Equal(0, s0);
		Assert.Equal(11, l0); // "archive.tar"

		(int s1, int l1) = FileNameValidator.GetNextCycledSelectionRange("archive.tar.gz", isDirectory: false, s0, l0);
		Assert.Equal((0, 14), (s1, l1)); // 全选

		(int s2, int l2) = FileNameValidator.GetNextCycledSelectionRange("archive.tar.gz", isDirectory: false, s1, l1);
		Assert.Equal((12, 2), (s2, l2)); // "gz"

		(int s3, int l3) = FileNameValidator.GetNextCycledSelectionRange("archive.tar.gz", isDirectory: false, s2, l2);
		Assert.Equal((0, 11), (s3, l3)); // 回到主文件名

		// 单点隐藏配置文件与带点目录默认全选
		Assert.Equal((0, 10), FileNameValidator.GetInitialSelectionRange(".gitignore", isDirectory: false));
		Assert.Equal((0, 6), FileNameValidator.GetInitialSelectionRange("v2.0.1", isDirectory: true));
	}

	[Fact]
	public async Task FileOperationService_CreateRenameCaseOnlyCopyCollisionMoveAndUndoRedo_WorksEndToEnd() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M4_Ops_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);
		FileOperationService svc = FileOperationService.Instance;
		svc.ClearHistory();
		FileOperationContext ctx = FileOperationContext.HeadlessSilent;

		try {
			// 1. 连续新建文件夹自动递增防重名，并验证撤销/重做
			FileOperationResult dir1 = await svc.CreateFolderAsync(sandbox, "新建文件夹", ctx);
			FileOperationResult dir2 = await svc.CreateFolderAsync(sandbox, "新建文件夹", ctx);
			Assert.True(dir1.IsSuccess);
			Assert.True(dir2.IsSuccess);
			string folder1Path = dir1.AffectedDestinationPaths[0];
			string folder2Path = dir2.AffectedDestinationPaths[0];
			Assert.Equal("新建文件夹", Path.GetFileName(folder1Path));
			Assert.Equal("新建文件夹 (2)", Path.GetFileName(folder2Path));

			FileOperationResult undoDir2 = await svc.UndoAsync(ctx);
			Assert.True(undoDir2.IsSuccess);
			Assert.False(Directory.Exists(folder2Path));

			FileOperationResult redoDir2 = await svc.RedoAsync(ctx);
			Assert.True(redoDir2.IsSuccess);
			Assert.True(Directory.Exists(folder2Path));

			// 2. 新建文件 + NTFS 仅大小写变更重命名（readme.md -> README.md）+ 撤销重做
			byte[] helloBytes = Encoding.UTF8.GetBytes("Hello SimpleFileExplorer M4");
			FileOperationResult createdFile = await svc.CreateFileAsync(sandbox, "readme.md", helloBytes, ctx);
			Assert.True(createdFile.IsSuccess);
			string lowerPath = createdFile.AffectedDestinationPaths[0];

			FileOperationResult caseRenamed = await svc.RenameAsync(lowerPath, "README.md", ctx);
			Assert.True(caseRenamed.IsSuccess);
			string[] actualFilesAfterCaseRename = Directory.GetFiles(sandbox);
			Assert.Single(actualFilesAfterCaseRename);
			Assert.Equal("README.md", Path.GetFileName(actualFilesAfterCaseRename[0]));

			FileOperationResult undoCaseRename = await svc.UndoAsync(ctx);
			Assert.True(undoCaseRename.IsSuccess);
			Assert.Equal("readme.md", Path.GetFileName(Directory.GetFiles(sandbox)[0]));

			FileOperationResult redoCaseRename = await svc.RedoAsync(ctx);
			Assert.True(redoCaseRename.IsSuccess);
			string upperPath = Directory.GetFiles(sandbox)[0];
			Assert.Equal("README.md", Path.GetFileName(upperPath));

			// 3. 同目录内复制自动冲突改名（FOF_RENAMEONCOLLISION）与撤销清理
			FileOperationResult sameDirCopy = await svc.CopyAsync([upperPath], sandbox, ctx);
			Assert.True(sameDirCopy.IsSuccess);
			Assert.Single(sameDirCopy.AffectedDestinationPaths);
			string copiedDuplicatePath = sameDirCopy.AffectedDestinationPaths[0];
			Assert.NotEqual(upperPath, copiedDuplicatePath, StringComparer.OrdinalIgnoreCase);
			Assert.True(File.Exists(copiedDuplicatePath));

			FileOperationResult undoCopy = await svc.UndoAsync(ctx);
			Assert.True(undoCopy.IsSuccess);
			Assert.False(File.Exists(copiedDuplicatePath));
			Assert.True(File.Exists(upperPath));

			// 4. 禁止将文件夹移动到其自身的子目录中
			string subChild = Path.Combine(folder1Path, "Nested");
			_ = Directory.CreateDirectory(subChild);
			FileOperationResult illegalSelfMove = await svc.MoveAsync([folder1Path], subChild, ctx);
			Assert.Equal(FileOperationStatus.InvalidTarget, illegalSelfMove.Status);

			// 5. 合法移动文件到子目录 + 撤销移回原处 + 重做再次移入
			FileOperationResult moveRes = await svc.MoveAsync([upperPath], folder1Path, ctx);
			Assert.True(moveRes.IsSuccess);
			string movedFilePath = Path.Combine(folder1Path, "README.md");
			Assert.True(File.Exists(movedFilePath));
			Assert.False(File.Exists(upperPath));

			FileOperationResult undoMove = await svc.UndoAsync(ctx);
			Assert.True(undoMove.IsSuccess);
			Assert.True(File.Exists(upperPath));
			Assert.False(File.Exists(movedFilePath));

			FileOperationResult redoMove = await svc.RedoAsync(ctx);
			Assert.True(redoMove.IsSuccess);
			Assert.True(File.Exists(movedFilePath));
		} finally {
			svc.ClearHistory();
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public async Task FileOperationService_DeleteToRecycleBin_UndoRestoresAndCleanupLeavesZeroResidue() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M4_Recycle_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);
		string victimFile = Path.Combine(sandbox, "recycle_roundtrip.txt");
		const string expectedPayload = "RecycleBin-Restore-Verification-2026";
		await File.WriteAllTextAsync(victimFile, expectedPayload, Encoding.UTF8);

		FileOperationService svc = FileOperationService.Instance;
		svc.ClearHistory();
		FileOperationContext ctx = FileOperationContext.HeadlessSilent;

		try {
			// 1. 删除至回收站
			FileOperationResult delRes = await svc.DeleteAsync([victimFile], permanent: false, ctx);
			Assert.True(delRes.IsSuccess);
			Assert.False(File.Exists(victimFile));
			Assert.True(svc.CanUndo);

			// 2. Ctrl+Z 撤销：直接从 Windows 回收站原位还原文件并校验内容零损
			FileOperationResult undoRes = await svc.UndoAsync(ctx);
			Assert.True(undoRes.IsSuccess);
			Assert.True(File.Exists(victimFile));
			Assert.Equal(expectedPayload, await File.ReadAllTextAsync(victimFile, Encoding.UTF8));

			// 3. Ctrl+Y 重做：再次移入回收站
			FileOperationResult redoRes = await svc.RedoAsync(ctx);
			Assert.True(redoRes.IsSuccess);
			Assert.False(File.Exists(victimFile));

			// 4. 再次撤销还原并在 finally 中走直接物理清理，保证不向开发机回收站留任何测试残余
			FileOperationResult finalRestore = await svc.UndoAsync(ctx);
			Assert.True(finalRestore.IsSuccess);
			Assert.True(File.Exists(victimFile));
		} finally {
			svc.ClearHistory();
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public async Task ExplorerClipboardAndDropHelper_InspectsDataObjectAndResolvesDropEffects() {
		TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
		Thread staThread = new(() => {
			try {
				RunClipboardAndDropAssertionsOnSta();
				tcs.SetResult(true);
			} catch (Exception ex) {
				tcs.SetException(ex);
			}
		}) {
			IsBackground = true,
		};
		staThread.SetApartmentState(ApartmentState.STA);
		staThread.Start();
		_ = await tcs.Task;
	}

	private static void RunClipboardAndDropAssertionsOnSta() {
		string tempDir = Path.GetTempPath().TrimEnd('\\');
		string sampleFile = typeof(FileOperationsAndClipboardTests).Assembly.Location;

		StringCollection files = [sampleFile];
		DataObject copyData = ExplorerClipboardService.BuildFileDropDataObject(files, isCut: false);
		ClipboardInspectionResult copyInspect = ExplorerClipboardService.InspectDataObject(copyData);
		Assert.Equal(ClipboardPayloadKind.FileDrop, copyInspect.Kind);
		Assert.False(copyInspect.IsMoveEffect);
		Assert.Single(copyInspect.FilePaths);

		DataObject cutData = ExplorerClipboardService.BuildFileDropDataObject(files, isCut: true);
		ClipboardInspectionResult cutInspect = ExplorerClipboardService.InspectDataObject(cutData);
		Assert.Equal(ClipboardPayloadKind.FileDrop, cutInspect.Kind);
		Assert.True(cutInspect.IsMoveEffect);

		// 纯文本路径智能识别（带引号有效路径识别为 NavigableTextPath，多行普通代码文本识别为 PlainTextContent 直存文件，空白文本为 None）
		DataObject textPathData = new(DataFormats.UnicodeText, $"\"{sampleFile}\"");
		ClipboardInspectionResult pathInspect = ExplorerClipboardService.InspectDataObject(textPathData);
		Assert.Equal(ClipboardPayloadKind.NavigableTextPath, pathInspect.Kind);
		Assert.Equal(sampleFile, pathInspect.NavigableTextPath, ignoreCase: true);

		DataObject multiLineCode = new(DataFormats.UnicodeText, "int x = 1;\nint y = 2;");
		Assert.Equal(ClipboardPayloadKind.PlainTextContent, ExplorerClipboardService.InspectDataObject(multiLineCode).Kind);

		DataObject whitespaceOnly = new(DataFormats.UnicodeText, "   \r\n  ");
		Assert.Equal(ClipboardPayloadKind.None, ExplorerClipboardService.InspectDataObject(whitespaceOnly).Kind);

		// OLE 拖拽修饰键与防自拖判定
		string? sampleParent = Path.GetDirectoryName(sampleFile);
		Assert.NotNull(sampleParent);

		// 拖到原所在目录且未按 Ctrl（默认同卷 Move）-> 判定为 None 防误触
		DragDropEffects sameFolderMove = ExplorerDropHelper.ResolveDropEffect(
			copyData,
			DragDropKeyStates.LeftMouseButton,
			DragDropEffects.Copy | DragDropEffects.Move,
			sampleParent,
			out _
		);
		Assert.Equal(DragDropEffects.None, sameFolderMove);

		// 拖到原所在目录并按住 Ctrl -> 允许同目录复制副本
		DragDropEffects sameFolderCtrlCopy = ExplorerDropHelper.ResolveDropEffect(
			copyData,
			DragDropKeyStates.LeftMouseButton | DragDropKeyStates.ControlKey,
			DragDropEffects.Copy | DragDropEffects.Move,
			sampleParent,
			out _
		);
		Assert.Equal(DragDropEffects.Copy, sameFolderCtrlCopy);

		// 同卷拖到不同目录 -> 默认 Move
		if (!string.Equals(sampleParent, tempDir, StringComparison.OrdinalIgnoreCase)
			&& string.Equals(Path.GetPathRoot(sampleParent), Path.GetPathRoot(tempDir), StringComparison.OrdinalIgnoreCase)) {
			DragDropEffects sameVolDifferentFolder = ExplorerDropHelper.ResolveDropEffect(
				copyData,
				DragDropKeyStates.LeftMouseButton,
				DragDropEffects.Copy | DragDropEffects.Move,
				tempDir,
				out _
			);
			Assert.Equal(DragDropEffects.Move, sameVolDifferentFolder);
		}
	}

	[Fact]
	public async Task NewItemTemplateService_SeedsFileAndDirectoryTemplatesInstantiatesAndGuardsSelfRecursion() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_Tmpl_" + Guid.NewGuid().ToString("N"));
		string templatesDir = Path.Combine(sandbox, "Templates");
		string workDir = Path.Combine(sandbox, "Workspace");
		_ = Directory.CreateDirectory(templatesDir);
		_ = Directory.CreateDirectory(workDir);

		FileOperationService svc = FileOperationService.Instance;
		FileOperationContext ctx = new(OwnerHwnd: 0, SilentMode: true, RecordUndo: false);

		try {
			// 1. 默认模板播种（含带 UTF-8 BOM 的 .ps1）
			NewItemTemplateService.SeedDefaultTemplatesIntoDirectory(templatesDir);
			string seededPs1 = Path.Combine(templatesDir, SimpleFileExplorer.Strings.AppStrings.NewItem_SeedPowerShellScript);
			Assert.True(File.Exists(seededPs1));
			byte[] ps1Raw = await File.ReadAllBytesAsync(seededPs1);
			Assert.True(ps1Raw.Length >= 3 && ps1Raw[0] == 0xEF && ps1Raw[1] == 0xBB && ps1Raw[2] == 0xBF);

			// 2. 添加一个多级子目录骨架模板（目录内含嵌套子目录与预设文件）
			string dirSkeleton = Path.Combine(templatesDir, "C# 模块骨架");
			string dirSkeletonSrc = Path.Combine(dirSkeleton, "src");
			_ = Directory.CreateDirectory(dirSkeletonSrc);
			await File.WriteAllTextAsync(Path.Combine(dirSkeleton, "README.md"), "# 模块说明\n", Encoding.UTF8);
			await File.WriteAllTextAsync(Path.Combine(dirSkeletonSrc, "Module.cs"), "namespace Demo;\n", Encoding.UTF8);

			IReadOnlyList<NewItemTemplateEntry> custom = NewItemTemplateService.Instance.GetCustomTemplates(templatesDir);
			Assert.True(custom.Count >= 6);

			string expectedMdTitle = Path.GetFileNameWithoutExtension(SimpleFileExplorer.Strings.AppStrings.NewItem_SeedMarkdownFile);
			NewItemTemplateEntry? mdTmpl = null;
			NewItemTemplateEntry? folderTmpl = null;
			foreach (NewItemTemplateEntry item in custom) {
				if (item.DisplayTitle == expectedMdTitle && item.RightBadgeText == ".md") {
					mdTmpl = item;
				} else if (item.DisplayTitle == "C# 模块骨架" && item.Source == NewItemTemplateSource.UserTemplateDirectory) {
					folderTmpl = item;
				}
			}
			Assert.NotNull(mdTmpl);
			Assert.NotNull(folderTmpl);
			Assert.Equal(SimpleFileExplorer.Strings.AppStrings.NewItem_FolderBadge, folderTmpl!.RightBadgeText);

			// 3. 实例化文件模板（含同名二次创建自动追加 "(2)" 避让）
			FileOperationResult f1 = await svc.CreateFromTemplateAsync(mdTmpl!, workDir, ctx);
			FileOperationResult f2 = await svc.CreateFromTemplateAsync(mdTmpl!, workDir, ctx);
			Assert.True(f1.IsSuccess);
			Assert.True(f2.IsSuccess);
			Assert.Contains(SimpleFileExplorer.Strings.AppStrings.NewItem_SeedMarkdownHeader.Trim(), await File.ReadAllTextAsync(f1.AffectedDestinationPaths[0], Encoding.UTF8), StringComparison.Ordinal);
			Assert.Equal($"{expectedMdTitle} (2).md", Path.GetFileName(f2.AffectedDestinationPaths[0]));

			// 4. 实例化多级目录骨架模板（完整复制嵌套子目录与文件，二次创建自动重命名避让）
			FileOperationResult d1 = await svc.CreateFromTemplateAsync(folderTmpl, workDir, ctx);
			FileOperationResult d2 = await svc.CreateFromTemplateAsync(folderTmpl, workDir, ctx);
			Assert.True(d1.IsSuccess);
			Assert.True(d2.IsSuccess);
			string createdDir1 = d1.AffectedDestinationPaths[0];
			Assert.True(File.Exists(Path.Combine(createdDir1, "README.md")));
			Assert.True(File.Exists(Path.Combine(createdDir1, "src", "Module.cs")));
			Assert.Equal("C# 模块骨架 (2)", Path.GetFileName(d2.AffectedDestinationPaths[0]));

			// 5. 逆流程对抗：尝试在目录模板自身或其子目录内实例化该目录模板，必须安全拦截防死循环
			FileOperationResult selfRes = await svc.CreateFromTemplateAsync(folderTmpl, dirSkeletonSrc, ctx);
			Assert.False(selfRes.IsSuccess);
			Assert.Equal(FileOperationStatus.InvalidTarget, selfRes.Status);

			// 6. 系统注册表 ShellNew 扫描：去重已存在的扩展名，且显示标题不含括号注脚
			HashSet<string> exclude = new(StringComparer.OrdinalIgnoreCase) { ".txt", ".md" };
			IReadOnlyList<NewItemTemplateEntry> sys = NewItemTemplateService.Instance.GetSystemShellNewTemplates(exclude);
			foreach (NewItemTemplateEntry sysItem in sys) {
				Assert.NotEqual(".txt", sysItem.RightBadgeText, StringComparer.OrdinalIgnoreCase);
				Assert.NotEqual(".md", sysItem.RightBadgeText, StringComparer.OrdinalIgnoreCase);
				Assert.DoesNotContain("(", sysItem.DisplayTitle, StringComparison.Ordinal);
				Assert.DoesNotContain("（", sysItem.DisplayTitle, StringComparison.Ordinal);
			}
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
	public async Task UndoRedoHistoryStack_SupportsMultiStepUndoAndRedoWithAccurateDescriptions() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_MultiUndo_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);

		FileOperationService svc = FileOperationService.Instance;
		svc.ClearHistory();
		FileOperationContext ctx = new(OwnerHwnd: 0, SilentMode: true, RecordUndo: true);

		try {
			Assert.Empty(svc.GetUndoHistoryDescriptions());
			Assert.Empty(svc.GetRedoHistoryDescriptions());

			FileOperationResult step1 = await svc.CreateFolderAsync(sandbox, "AlphaDir", ctx);
			FileOperationResult step2 = await svc.CreateFileAsync(sandbox, "BetaNote.txt", Encoding.UTF8.GetBytes("hello"), ctx);
			FileOperationResult step3 = await svc.RenameAsync(step2.AffectedDestinationPaths[0], "BetaRenamed.txt", ctx);
			Assert.True(step1.IsSuccess);
			Assert.True(step2.IsSuccess);
			Assert.True(step3.IsSuccess);

			IReadOnlyList<string> undoStack = svc.GetUndoHistoryDescriptions();
			Assert.Equal(3, undoStack.Count);
			Assert.Contains("BetaRenamed.txt", undoStack[0], StringComparison.OrdinalIgnoreCase);
			Assert.Contains("BetaNote.txt", undoStack[1], StringComparison.OrdinalIgnoreCase);
			Assert.Contains("AlphaDir", undoStack[2], StringComparison.OrdinalIgnoreCase);

			// 连续撤销前 2 步（重命名 + 新建文件），保留第 1 步创建的文件夹
			FileOperationResult multiUndo = await svc.UndoStepsAsync(2, ctx);
			Assert.True(multiUndo.IsSuccess);
			Assert.True(Directory.Exists(Path.Combine(sandbox, "AlphaDir")));
			Assert.False(File.Exists(Path.Combine(sandbox, "BetaRenamed.txt")));
			Assert.False(File.Exists(Path.Combine(sandbox, "BetaNote.txt")));

			Assert.Single(svc.GetUndoHistoryDescriptions());
			Assert.Equal(2, svc.GetRedoHistoryDescriptions().Count);

			// 连续重做 2 步（恢复新建文件并再次重命名为 BetaRenamed.txt）
			FileOperationResult multiRedo = await svc.RedoStepsAsync(2, ctx);
			Assert.True(multiRedo.IsSuccess);
			Assert.True(File.Exists(Path.Combine(sandbox, "BetaRenamed.txt")));
			Assert.Equal(3, svc.GetUndoHistoryDescriptions().Count);
			Assert.Empty(svc.GetRedoHistoryDescriptions());
		} finally {
			svc.ClearHistory();
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public void ClipboardInspector_FormatsSummariesFiltersRemovalsAndExtractsImagePreview() {
		// 1. 单条与批量移出路径（大小写与斜杠规范化无关）
		IReadOnlyList<string> existing = [
			@"F:\Collection\A\One.png",
			@"F:\Collection\B\Two.jpg",
			@"F:\Collection\C\Three.txt",
		];
		List<string> afterOneRemoved = ExplorerClipboardService.FilterRemainingPaths(existing, [@"f:/collection/b/two.jpg"]);
		Assert.Equal(2, afterOneRemoved.Count);
		Assert.DoesNotContain(afterOneRemoved, static p => p.EndsWith("Two.jpg", StringComparison.OrdinalIgnoreCase));

		List<string> afterAllRemoved = ExplorerClipboardService.FilterRemainingPaths(existing, existing);
		Assert.Empty(afterAllRemoved);

		// 2. 动态摘要 ToolTip 覆盖全部 6 种剪贴板载荷形态
		ExplorerClipboardService svc = ExplorerClipboardService.Instance;
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Clipboard_PasteDefault, svc.BuildShortSummaryTooltip(new ClipboardInspectionResult(ClipboardPayloadKind.None, [], false, null)));
		Assert.Equal(
			SimpleFileExplorer.Strings.LocalizationManager.FormatText(SimpleFileExplorer.Strings.AppStrings.Clipboard_PasteCutItemFormat, "One.png"),
			svc.BuildShortSummaryTooltip(new ClipboardInspectionResult(ClipboardPayloadKind.FileDrop, [@"F:\Collection\One.png"], IsMoveEffect: true, null))
		);
		Assert.Equal(
			SimpleFileExplorer.Strings.LocalizationManager.FormatText(SimpleFileExplorer.Strings.AppStrings.Clipboard_PasteCopyItemsFormat, 3),
			svc.BuildShortSummaryTooltip(new ClipboardInspectionResult(ClipboardPayloadKind.FileDrop, existing, IsMoveEffect: false, null))
		);
		Assert.Equal(
			SimpleFileExplorer.Strings.LocalizationManager.FormatText(SimpleFileExplorer.Strings.AppStrings.Clipboard_PasteArchiveItemsFormat, 2),
			svc.BuildShortSummaryTooltip(new ClipboardInspectionResult(
				ClipboardPayloadKind.ArchiveEntries,
				[],
				false,
				null,
				ArchivePayload: new ArchiveClipboardPayload(@"D:\a.zip", "", ["x.png", "y.png"])
			))
		);
		Assert.Equal(
			SimpleFileExplorer.Strings.AppStrings.Clipboard_PasteImage,
			svc.BuildShortSummaryTooltip(new ClipboardInspectionResult(ClipboardPayloadKind.ImageBitmap, [], false, null))
		);
		Assert.Equal(
			SimpleFileExplorer.Strings.AppStrings.Clipboard_PastePathText,
			svc.BuildShortSummaryTooltip(new ClipboardInspectionResult(ClipboardPayloadKind.NavigableTextPath, [], false, @"C:\Windows"))
		);
		Assert.Equal(
			SimpleFileExplorer.Strings.LocalizationManager.FormatText(SimpleFileExplorer.Strings.AppStrings.Clipboard_PasteTextFormat, 12),
			svc.BuildShortSummaryTooltip(new ClipboardInspectionResult(ClipboardPayloadKind.PlainTextContent, [], false, null, RawTextContent: "Hello World!"))
		);

		// 3. 图像预览提取（从内存 PNG 字节流验证保留原图尺寸 640×400 且预览缩略图按 <= 360px 限宽防大内存抖动，零触碰系统剪贴板）
		Exception? staError = null;
		Thread sta = new(() => {
			try {
				byte[] px = new byte[640 * 400 * 4];
				for (int i = 0; i < px.Length; i += 4) {
					px[i] = 200;
					px[i + 1] = 120;
					px[i + 2] = 40;
					px[i + 3] = 255;
				}
				System.Windows.Media.Imaging.BitmapSource bigBmp = System.Windows.Media.Imaging.BitmapSource.Create(
					640, 400, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, px, 640 * 4
				);
				bigBmp.Freeze();

				byte[] pngBytes;
				using (MemoryStream ms = new()) {
					System.Windows.Media.Imaging.PngBitmapEncoder enc = new();
					enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bigBmp));
					enc.Save(ms);
					pngBytes = ms.ToArray();
				}

				DataObject pngDataObj = new();
				pngDataObj.SetData("PNG", new MemoryStream(pngBytes, writable: false));

				Assert.True(ExplorerClipboardService.TryExtractImagePreviewFromDataObject(pngDataObj, out ClipboardImagePreviewInfo info));
				Assert.NotNull(info.PreviewBitmap);
				Assert.True(info.PreviewBitmap!.IsFrozen);
				Assert.Equal(640, info.PixelWidth);
				Assert.Equal(400, info.PixelHeight);
				Assert.True(info.PreviewBitmap.PixelWidth <= 360);
			} catch (Exception ex) {
				staError = ex;
			}
		});
		sta.SetApartmentState(ApartmentState.STA);
		sta.Start();
		sta.Join();
		if (staError is not null) {
			throw staError;
		}
	}
}
