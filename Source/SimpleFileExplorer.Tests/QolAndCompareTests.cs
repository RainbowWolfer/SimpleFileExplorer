using DiffPlex.DiffBuilder.Model;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class QolAndCompareTests {
	[Fact]
	public void ResolveAdjacentRenameTargetPath_WrapsAndSkipsDrives() {
		FileEntry[] entries = [
			CreateEntry(@"C:\", "C:", FileEntryKind.Drive),
			CreateEntry(@"D:\Work\a.txt", "a.txt", FileEntryKind.File),
			CreateEntry(@"D:\Work\Sub", "Sub", FileEntryKind.Directory),
			CreateEntry(@"D:\Work\b.png", "b.png", FileEntryKind.File),
		];

		Assert.Equal(@"D:\Work\Sub", MainWindowViewModel.ResolveAdjacentRenameTargetPath(entries, @"D:\Work\a.txt", +1));
		Assert.Equal(@"D:\Work\b.png", MainWindowViewModel.ResolveAdjacentRenameTargetPath(entries, @"D:\Work\Sub", +1));
		// 末项 Tab 回绕并跳过 Drive
		Assert.Equal(@"D:\Work\a.txt", MainWindowViewModel.ResolveAdjacentRenameTargetPath(entries, @"D:\Work\b.png", +1));
		// 首文件 Shift+Tab 回绕至末项并跳过 Drive
		Assert.Equal(@"D:\Work\b.png", MainWindowViewModel.ResolveAdjacentRenameTargetPath(entries, @"D:\Work\a.txt", -1));

		FileEntry[] single = [CreateEntry(@"D:\Work\only.txt", "only.txt", FileEntryKind.File)];
		Assert.Null(MainWindowViewModel.ResolveAdjacentRenameTargetPath(single, @"D:\Work\only.txt", +1));
	}

	[Fact]
	public void SelectSameExtensionAndWildcardPattern_MatchAccurately() {
		FileEntry[] entries = [
			CreateEntry(@"D:\Mix\FolderA", "FolderA", FileEntryKind.Directory),
			CreateEntry(@"D:\Mix\FolderB", "FolderB", FileEntryKind.Directory),
			CreateEntry(@"D:\Mix\shot1.png", "shot1.png", FileEntryKind.File),
			CreateEntry(@"D:\Mix\shot2.PNG", "shot2.PNG", FileEntryKind.File),
			CreateEntry(@"D:\Mix\notes.md", "notes.md", FileEntryKind.File),
			CreateEntry(@"D:\Mix\README", "README", FileEntryKind.File),
			CreateEntry(@"D:\Mix\LICENSE", "LICENSE", FileEntryKind.File),
		];

		List<int> pngs = MainWindowViewModel.FindSameExtensionIndices(entries, 2, out string pngLabel);
		Assert.Equal(".png", pngLabel);
		Assert.Equal([2, 3], pngs);

		List<int> folders = MainWindowViewModel.FindSameExtensionIndices(entries, 0, out string dirLabel);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Group_Folder, dirLabel);
		Assert.Equal([0, 1], folders);

		List<int> noExt = MainWindowViewModel.FindSameExtensionIndices(entries, 5, out string noExtLabel);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.MainVm_Select_NoExtFiles, noExtLabel);
		Assert.Equal([5, 6], noExt);

		List<int> multiPattern = MainWindowViewModel.FindPatternMatchingIndices(entries, "*.png;*.md");
		Assert.Equal([2, 3, 4], multiPattern);

		Assert.Empty(MainWindowViewModel.FindPatternMatchingIndices(entries, "*.zip"));

		FileSelectionModel sel = new();
		sel.Reset(entries.Length);
		int selected = sel.SelectIndices([2, 3, 3, 99, -1]);
		Assert.Equal(2, selected);
		Assert.Equal(2, sel.SelectedCount);
		Assert.True(sel.IsSelected(2));
		Assert.True(sel.IsSelected(3));
		Assert.Equal(2, sel.FocusedIndex);
	}

	[Fact]
	public async Task FileCompareService_TextDiffProducesSideBySideSubSpansAndIgnoreWhitespace() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_Diff_Text_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);
		try {
			string leftFile = Path.Combine(sandbox, "left.txt");
			string rightFile = Path.Combine(sandbox, "right.txt");
			File.WriteAllText(leftFile, "line1\r\nhello world\r\nold line\r\n", Encoding.UTF8);
			File.WriteAllText(rightFile, "line1\r\nhello diffplex\r\nnew line\r\nextra\r\n", Encoding.UTF8);

			FileCompareSnapshot snap = await FileCompareService.Instance.CompareAsync(leftFile, rightFile, ignoreWhitespace: false);
			Assert.Equal(FileCompareResultKind.TextFiles, snap.Kind);
			Assert.False(snap.IsIdentical);
			Assert.True(snap.SideBySideRows.Count >= 4);
			Assert.True(snap.UnifiedRows.Count >= 4);
			Assert.NotEmpty(snap.SideBySideDiffBlockStarts);

			// 行 2 (hello world -> hello diffplex) 应包含行内字符/词级 SubSpans
			SideBySideDiffRow modifiedRow = snap.SideBySideRows[1];
			Assert.True(modifiedRow.HasDifference);
			Assert.NotEmpty(modifiedRow.Left.SubSpans);
			Assert.NotEmpty(modifiedRow.Right.SubSpans);
			Assert.Contains(modifiedRow.Right.SubSpans, s => s.Kind == ChangeType.Inserted);

			// 仅空白差异在 ignoreWhitespace=true 时应判定一致
			string wsLeft = Path.Combine(sandbox, "ws1.txt");
			string wsRight = Path.Combine(sandbox, "ws2.txt");
			File.WriteAllText(wsLeft, "  alpha  \r\nbeta\r\n", Encoding.UTF8);
			File.WriteAllText(wsRight, "alpha\r\n  beta  \r\n", Encoding.UTF8);

			FileCompareSnapshot wsStrict = await FileCompareService.Instance.CompareAsync(wsLeft, wsRight, ignoreWhitespace: false);
			Assert.False(wsStrict.IsIdentical);
			FileCompareSnapshot wsIgnored = await FileCompareService.Instance.CompareAsync(wsLeft, wsRight, ignoreWhitespace: true);
			Assert.True(wsIgnored.IsIdentical);
		} finally {
			TryDeleteDirectory(sandbox);
		}
	}

	[Fact]
	public async Task FileCompareService_BinaryAndDirectoryCompareWorkAccurately() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_Diff_BinDir_" + Guid.NewGuid().ToString("N"));
		string dirL = Path.Combine(sandbox, "Left");
		string dirR = Path.Combine(sandbox, "Right");
		_ = Directory.CreateDirectory(Path.Combine(dirL, "Sub"));
		_ = Directory.CreateDirectory(Path.Combine(dirR, "Sub"));
		try {
			// 二进制文件对比（含 NUL 字节）
			string bin1 = Path.Combine(sandbox, "a.bin");
			string bin2 = Path.Combine(sandbox, "b.bin");
			string bin3 = Path.Combine(sandbox, "c.bin");
			byte[] payload = [0x00, 0x01, 0x02, 0xFF, 0x42, 0x00, 0x7A];
			byte[] payloadDiff = [0x00, 0x01, 0x02, 0xFE, 0x42, 0x00, 0x7A];
			File.WriteAllBytes(bin1, payload);
			File.WriteAllBytes(bin2, payload);
			File.WriteAllBytes(bin3, payloadDiff);

			FileCompareSnapshot sameBin = await FileCompareService.Instance.CompareAsync(bin1, bin2);
			Assert.Equal(FileCompareResultKind.BinaryFiles, sameBin.Kind);
			Assert.True(sameBin.IsIdentical);
			Assert.NotNull(sameBin.BinaryData);
			Assert.Equal(sameBin.BinaryData!.LeftSha256, sameBin.BinaryData.RightSha256);
			Assert.Equal(sameBin.BinaryData.LeftXxHash3, sameBin.BinaryData.RightXxHash3);

			FileCompareSnapshot diffBin = await FileCompareService.Instance.CompareAsync(bin1, bin3);
			Assert.Equal(FileCompareResultKind.BinaryFiles, diffBin.Kind);
			Assert.False(diffBin.IsIdentical);
			Assert.NotEqual(diffBin.BinaryData!.LeftSha256, diffBin.BinaryData.RightSha256);

			// 目录递归对比
			DateTime fixedTime = new(2026, 6, 1, 12, 0, 0);
			string sameL = Path.Combine(dirL, "same.txt");
			string sameR = Path.Combine(dirR, "same.txt");
			File.WriteAllText(sameL, "equal");
			File.WriteAllText(sameR, "equal");
			File.SetLastWriteTime(sameL, fixedTime);
			File.SetLastWriteTime(sameR, fixedTime);

			File.WriteAllText(Path.Combine(dirL, "Sub", "mod.txt"), "v1");
			File.WriteAllText(Path.Combine(dirR, "Sub", "mod.txt"), "v2_longer");
			File.WriteAllText(Path.Combine(dirL, "only_left.txt"), "L");
			File.WriteAllText(Path.Combine(dirR, "only_right.txt"), "R");

			FileCompareSnapshot dirSnap = await FileCompareService.Instance.CompareAsync(dirL, dirR);
			Assert.Equal(FileCompareResultKind.Directories, dirSnap.Kind);
			Assert.False(dirSnap.IsIdentical);
			Assert.NotNull(dirSnap.DirectoryData);
			Assert.Equal(1, dirSnap.DirectoryData!.LeftOnlyCount);
			Assert.Equal(1, dirSnap.DirectoryData.RightOnlyCount);
			Assert.Equal(1, dirSnap.DirectoryData.ModifiedCount);

			// 文件与文件夹混比应返回明确错误
			FileCompareSnapshot mismatch = await FileCompareService.Instance.CompareAsync(bin1, dirL);
			Assert.Equal(FileCompareResultKind.Error, mismatch.Kind);
			Assert.False(string.IsNullOrWhiteSpace(mismatch.ErrorMessage));
		} finally {
			TryDeleteDirectory(sandbox);
		}
	}

	[Fact]
	public void ExternalCompareArgsAndNewShortcuts_WorkWithoutConflicts() {
		string argsPlaceholder = FileCompareService.Instance.BuildExternalToolArguments(
			"--diff \"{left}\" \"{right}\"",
			@"C:\a 1.txt",
			@"D:\b 2.txt"
		);
		Assert.Equal("--diff \"C:\\a 1.txt\" \"D:\\b 2.txt\"", argsPlaceholder);

		string argsAppend = FileCompareService.Instance.BuildExternalToolArguments(
			"/u /e",
			@"C:\left.txt",
			@"D:\right.txt"
		);
		Assert.Equal("/u /e \"C:\\left.txt\" \"D:\\right.txt\"", argsAppend);

		Assert.NotNull(KeyboardShortcutService.GetDefinition(ShortcutActionIds.TabQuickSwitch));
		Assert.NotNull(KeyboardShortcutService.GetDefinition(ShortcutActionIds.WindowToggleTopmost));
		Assert.NotNull(KeyboardShortcutService.GetDefinition(ShortcutActionIds.FileSelectSameExtension));
		Assert.NotNull(KeyboardShortcutService.GetDefinition(ShortcutActionIds.FileSelectByPattern));
		Assert.NotNull(KeyboardShortcutService.GetDefinition(ShortcutActionIds.ToolsCompareSelected));

		Dictionary<string, ShortcutBindingModel> defaults = KeyboardShortcutService.BuildMergedBindings(null);
		Dictionary<string, ShortcutConflictInfo> conflicts = KeyboardShortcutService.FindConflicts(defaults);
		Assert.Empty(conflicts);

		Assert.True(KeyboardShortcutService.Instance.TryResolveAction(
			ModifierKeys.Control | ModifierKeys.Shift,
			Key.A,
			isTextInputFocused: false,
			out string actionId
		));
		Assert.Equal(ShortcutActionIds.TabQuickSwitch, actionId);
	}

	[Fact]
	public async Task ArchiveExtract_ProgressConflictPoliciesAndCancellationWorkCleanly() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_Extract_Flow_" + Guid.NewGuid().ToString("N"));
		string zipPath = Path.Combine(sandbox, "pack.zip");
		string destDir = Path.Combine(sandbox, "out");
		_ = Directory.CreateDirectory(destDir);
		try {
			using (ZipArchive zip = ZipFile.Open(zipPath, ZipArchiveMode.Create)) {
				WriteZipEntry(zip, "a.txt", "NEW_A_CONTENT");
				WriteZipEntry(zip, "b.txt", "NEW_B_CONTENT");
				WriteZipEntry(zip, "c.txt", "NEW_C_CONTENT");
			}

			// 预置重名文件 a.txt 与 b.txt
			File.WriteAllText(Path.Combine(destDir, "a.txt"), "OLD_A");
			File.WriteAllText(Path.Combine(destDir, "b.txt"), "OLD_B");

			// 1. 交互式冲突抉择：a.txt 跳过，b.txt 自动重命名，c.txt 正常解压
			List<string> promptedPaths = [];
			List<ArchiveExtractProgress> progressReports = [];
			ArchiveExtractOptions interactiveOptions = new(
				ConflictPolicy: ArchiveExtractConflictPolicy.Ask,
				Progress: new SynchronousProgress<ArchiveExtractProgress>(progressReports.Add),
				ConflictResolver: (prompt, _) => {
					promptedPaths.Add(prompt.RelativeInnerPath);
					ArchiveExtractConflictResolution res = prompt.RelativeInnerPath.Equals("a.txt", StringComparison.OrdinalIgnoreCase)
						? ArchiveExtractConflictResolution.Skip
						: ArchiveExtractConflictResolution.AutoRename;
					return Task.FromResult(new ArchiveExtractConflictDecision(res, ApplyToAll: false));
				}
			);

			ArchiveExtractResult r1 = await ArchiveFileSystemProvider.Instance.ExtractItemsToDirectoryAsync(
				zipPath,
				selectedInnerPaths: null,
				destinationDirectory: destDir,
				baseInnerFolderToStrip: null,
				cancellationToken: CancellationToken.None,
				options: interactiveOptions
			);

			Assert.True(r1.IsSuccess);
			Assert.False(r1.IsCancelled);
			Assert.Equal(2, r1.ExtractedFileCount); // b (2).txt + c.txt
			Assert.Equal(1, r1.SkippedFileCount);   // a.txt
			Assert.Equal(1, r1.RenamedFileCount);   // b (2).txt
			Assert.Equal(["a.txt", "b.txt"], promptedPaths);
			Assert.Equal("OLD_A", File.ReadAllText(Path.Combine(destDir, "a.txt")));
			Assert.Equal("OLD_B", File.ReadAllText(Path.Combine(destDir, "b.txt")));
			Assert.Equal("NEW_B_CONTENT", File.ReadAllText(Path.Combine(destDir, "b (2).txt")));
			Assert.Equal("NEW_C_CONTENT", File.ReadAllText(Path.Combine(destDir, "c.txt")));
			Assert.NotEmpty(progressReports);
			Assert.Equal(3, progressReports[^1].CompletedFileCount);

			// 2. ApplyToAll=true 仅询问一次，后续重名自动跳过
			int askCount = 0;
			ArchiveExtractResult r2 = await ArchiveFileSystemProvider.Instance.ExtractItemsToDirectoryAsync(
				zipPath,
				selectedInnerPaths: null,
				destinationDirectory: destDir,
				baseInnerFolderToStrip: null,
				cancellationToken: CancellationToken.None,
				options: new ArchiveExtractOptions(
					ConflictPolicy: ArchiveExtractConflictPolicy.Ask,
					ConflictResolver: (_, _) => {
						askCount++;
						return Task.FromResult(new ArchiveExtractConflictDecision(ArchiveExtractConflictResolution.Skip, ApplyToAll: true));
					}
				)
			);
			Assert.True(r2.IsSuccess);
			Assert.Equal(1, askCount);
			Assert.Equal(3, r2.SkippedFileCount);
			Assert.Equal(0, r2.ExtractedFileCount);

			// 3. 在冲突提示中选 Cancel 立即安全中止
			ArchiveExtractResult r3 = await ArchiveFileSystemProvider.Instance.ExtractItemsToDirectoryAsync(
				zipPath,
				selectedInnerPaths: null,
				destinationDirectory: destDir,
				baseInnerFolderToStrip: null,
				cancellationToken: CancellationToken.None,
				options: new ArchiveExtractOptions(
					ConflictPolicy: ArchiveExtractConflictPolicy.Ask,
					ConflictResolver: (_, _) => Task.FromResult(new ArchiveExtractConflictDecision(ArchiveExtractConflictResolution.Cancel, ApplyToAll: false))
				)
			);
			Assert.False(r3.IsSuccess);
			Assert.True(r3.IsCancelled);
		} finally {
			TryDeleteDirectory(sandbox);
		}
	}

	[Fact]
	public void SmoothHorizontalScrollController_ConvergesMonotonicallyAndSettles() {
		double cur = 0.0;
		double target = 240.0;
		int frames = 0;
		bool settled = false;
		while (!settled && frames < 120) {
			double next = SimpleFileExplorer.Framework.Utilities.SmoothHorizontalScrollController.StepTowardsTarget(
				cur,
				target,
				elapsedSeconds: 1.0 / 60.0,
				out settled
			);
			Assert.True(next > cur);
			Assert.True(next <= target);
			cur = next;
			frames++;
		}
		Assert.True(settled);
		Assert.Equal(target, cur);
		Assert.InRange(frames, 10, 45);
	}

	private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T> {
		public void Report(T value) => handler(value);
	}

	private static void WriteZipEntry(ZipArchive zip, string entryName, string content) {
		ZipArchiveEntry entry = zip.CreateEntry(entryName);
		using Stream s = entry.Open();
		byte[] bytes = Encoding.UTF8.GetBytes(content);
		s.Write(bytes, 0, bytes.Length);
	}

	private static FileEntry CreateEntry(string fullPath, string name, FileEntryKind kind) => new() {
		FullPath = fullPath,
		Name = name,
		Kind = kind,
	};

	private static void TryDeleteDirectory(string path) {
		try {
			if (Directory.Exists(path)) {
				Directory.Delete(path, recursive: true);
			}
		} catch {
		}
	}
}
