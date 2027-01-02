using RW.Icons;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class FileSystemCoreTests {
	[Fact]
	public void ExplorerLocation_NormalizesPathsAndComputesSmartTabTitles() {
		ExplorerLocation repoLoc = ExplorerLocation.FromLocalPath("d:/Source//repos/adp-pro/");
		Assert.Equal(LocationKind.LocalPath, repoLoc.Kind);
		Assert.Equal(@"D:\Source\repos\adp-pro", repoLoc.Path);
		Assert.Equal("D: repos/adp-pro", repoLoc.GetSmartTabTitle());
		Assert.Equal("adp-pro", repoLoc.DisplayName);

		ExplorerLocation firstLevel = repoLoc.GetParent()!.Value.GetParent()!.Value;
		Assert.Equal(@"D:\Source", firstLevel.Path);
		Assert.Equal("D: Source", firstLevel.GetSmartTabTitle());

		ExplorerLocation driveRoot = firstLevel.GetParent()!.Value;
		Assert.True(driveRoot.IsDriveRoot);
		Assert.Equal(@"D:\", driveRoot.Path);
		Assert.Equal("D: /", driveRoot.GetSmartTabTitle());
		Assert.Equal(ExplorerLocation.ThisPc, driveRoot.GetParent());
		Assert.Null(ExplorerLocation.ThisPc.GetParent());

		ExplorerLocation uncLoc = ExplorerLocation.FromLocalPath(@"\\192.168.31.44\McpTestBench\Apps\");
		Assert.Equal(@"\\192.168.31.44\McpTestBench\Apps", uncLoc.Path);
		Assert.Equal(@"\\192.168.31.44: McpTestBench/Apps", uncLoc.GetSmartTabTitle());

		ExplorerLocation uncRoot = uncLoc.GetParent()!.Value;
		Assert.True(uncRoot.IsUncRoot);
		Assert.Equal(@"\\192.168.31.44\McpTestBench", uncRoot.Path);
		Assert.Equal(ExplorerLocation.ThisPc, uncRoot.GetParent());
	}

	[Fact]
	public void ExplorerLocation_TryParse_HandlesAliasesEnvVarsQuotesAndBreadcrumbs() {
		Assert.True(ExplorerLocation.TryParse("此电脑", out ExplorerLocation thisPc));
		Assert.Equal(ExplorerLocation.ThisPc, thisPc);

		Assert.True(ExplorerLocation.TryParse("快速访问", out ExplorerLocation quickAccess));
		Assert.Equal(ExplorerLocation.QuickAccess, quickAccess);

		Assert.True(ExplorerLocation.TryParse("\"z:\"", out ExplorerLocation zRoot));
		Assert.Equal(@"Z:\", zRoot.Path);

		Assert.True(ExplorerLocation.TryParse("%TEMP%", out ExplorerLocation tempLoc));
		Assert.Equal(LocationKind.LocalPath, tempLoc.Kind);
		Assert.True(tempLoc.Path.Length >= 3);

		Assert.True(ExplorerLocation.TryParse("file:///D:/Source/repos/SimpleFileExplorer", out ExplorerLocation uriLoc));
		Assert.Equal(@"D:\Source\repos\SimpleFileExplorer", uriLoc.Path);

		IReadOnlyList<ExplorerBreadcrumbSegment> crumbs = uriLoc.GetBreadcrumbs();
		Assert.Equal(5, crumbs.Count);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Location_ThisPc, crumbs[0].Label);
		Assert.Equal("D:", crumbs[1].Label);
		Assert.Equal("Source", crumbs[2].Label);
		Assert.Equal("repos", crumbs[3].Label);
		Assert.Equal("SimpleFileExplorer", crumbs[4].Label);
	}

	[Fact]
	public void NaturalSortComparer_SortsNumericRunsAndSatisfiesStrictWeakOrdering() {
		string[] names = [
			"file100.txt",
			"file10.txt",
			"file2.txt",
			"file02.txt",
			"file1.txt",
			"File999999999999999999999999999999.txt",
			"File999999999999999999999999999998.txt",
		];

		Array.Sort(names, (a, b) => NaturalSortComparer.CompareNatural(a.AsSpan(), b.AsSpan()));

		Assert.Equal("file1.txt", names[0]);
		Assert.Equal("file02.txt", names[1]);
		Assert.Equal("file2.txt", names[2]);
		Assert.Equal("file10.txt", names[3]);
		Assert.Equal("file100.txt", names[4]);
		Assert.Equal("File999999999999999999999999999998.txt", names[5]);
		Assert.Equal("File999999999999999999999999999999.txt", names[6]);
	}

	[Fact]
	public void NaturalSortComparer_PlacesSymbolsAndUnderscoreBeforeDigitsAndLetters() {
		string[] names = [
			"中文目录",
			"SteamRecordings",
			"EA Games",
			"_",
			"_archive",
			"~temp",
			"[Backup]",
			".git",
			"-notes",
			"10_ten",
			"2_two",
		];

		Array.Sort(names, (a, b) => NaturalSortComparer.CompareNatural(a.AsSpan(), b.AsSpan()));

		// 符号类全部排在数字与字母之前
		int idxUnderscore = Array.IndexOf(names, "_");
		int idxUnderscoreArchive = Array.IndexOf(names, "_archive");
		int idxDotGit = Array.IndexOf(names, ".git");
		int idxBracket = Array.IndexOf(names, "[Backup]");
		int idxTilde = Array.IndexOf(names, "~temp");
		int idxTwo = Array.IndexOf(names, "2_two");
		int idxTen = Array.IndexOf(names, "10_ten");
		int idxEa = Array.IndexOf(names, "EA Games");
		int idxSteam = Array.IndexOf(names, "SteamRecordings");
		int idxCjk = Array.IndexOf(names, "中文目录");

		Assert.True(idxDotGit < idxTwo);
		Assert.True(idxBracket < idxTwo);
		Assert.True(idxUnderscore < idxTwo);
		Assert.True(idxUnderscoreArchive < idxTwo);
		Assert.True(idxTilde < idxTwo);
		Assert.True(idxTwo < idxTen);
		Assert.True(idxTen < idxEa);
		Assert.True(idxEa < idxSteam);
		Assert.True(idxSteam < idxCjk);

		// 列头首次点击默认排序方向策略
		Assert.False(NaturalSortComparer.GetInitialSortAscending(FileSortColumn.Size, ColumnClickSortOrderMode.SmartByColumn));
		Assert.False(NaturalSortComparer.GetInitialSortAscending(FileSortColumn.ModifiedTime, ColumnClickSortOrderMode.SmartByColumn));
		Assert.False(NaturalSortComparer.GetInitialSortAscending(FileSortColumn.CreatedTime, ColumnClickSortOrderMode.SmartByColumn));
		Assert.False(NaturalSortComparer.GetInitialSortAscending(FileSortColumn.ImageDimensions, ColumnClickSortOrderMode.SmartByColumn));
		Assert.False(NaturalSortComparer.GetInitialSortAscending(FileSortColumn.MediaDuration, ColumnClickSortOrderMode.SmartByColumn));
		Assert.True(NaturalSortComparer.GetInitialSortAscending(FileSortColumn.Name, ColumnClickSortOrderMode.SmartByColumn));
		Assert.True(NaturalSortComparer.GetInitialSortAscending(FileSortColumn.Type, ColumnClickSortOrderMode.SmartByColumn));
		Assert.False(NaturalSortComparer.GetInitialSortAscending(FileSortColumn.Name, ColumnClickSortOrderMode.DescendingFirst));
		Assert.True(NaturalSortComparer.GetInitialSortAscending(FileSortColumn.Size, ColumnClickSortOrderMode.AscendingFirst));

		// 验证反对称性与传递性（严格弱序）
		for (int i = 0; i < names.Length; i++) {
			Assert.Equal(0, NaturalSortComparer.CompareNatural(names[i].AsSpan(), names[i].AsSpan()));
			for (int j = i + 1; j < names.Length; j++) {
				int ij = NaturalSortComparer.CompareNatural(names[i].AsSpan(), names[j].AsSpan());
				int ji = NaturalSortComparer.CompareNatural(names[j].AsSpan(), names[i].AsSpan());
				Assert.True(ij < 0, $"Expected '{names[i]}' < '{names[j]}'");
				Assert.True(ji > 0, $"Expected '{names[j]}' > '{names[i]}'");
			}
		}
	}

	[Fact]
	public void FileEntryComparer_KeepsFoldersFirstAcrossAscendingAndDescendingSorts() {
		DateTime now = DateTime.Now;
		FileEntry[] entries = [
			new("zebra.txt", @"D:\zebra.txt", ".txt", FileEntryKind.File, FileAttributes.Normal, 9000, now, now),
			new("alpha.txt", @"D:\alpha.txt", ".txt", FileEntryKind.File, FileAttributes.Normal, 100, now, now),
			new(" Docs", @"D:\ Docs", string.Empty, FileEntryKind.Directory, FileAttributes.Directory, -1, now, now),
			new("Src", @"D:\Src", string.Empty, FileEntryKind.Directory, FileAttributes.Directory, -1, now, now),
		];

		Array.Sort(entries, new FileEntryComparer(new FileSortOptions(FileSortColumn.Size, Ascending: false, FoldersFirst: true)));

		Assert.Equal(FileEntryKind.Directory, entries[0].Kind);
		Assert.Equal(FileEntryKind.Directory, entries[1].Kind);
		Assert.Equal("zebra.txt", entries[2].Name);
		Assert.Equal("alpha.txt", entries[3].Name);
	}

	[Fact]
	public async Task LocalFileSystemProvider_EnumeratesHiddenProtectedAndOverlongPathsCorrectly() {
		string tempRoot = Path.Combine(Path.GetTempPath(), "SFE_Test_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(tempRoot);

		try {
			string subDir = Path.Combine(tempRoot, "SubFolder");
			_ = Directory.CreateDirectory(subDir);

			string normalFile = Path.Combine(tempRoot, "readme.md");
			await File.WriteAllBytesAsync(normalFile, new byte[128]);

			string hiddenFile = Path.Combine(tempRoot, ".editorconfig");
			await File.WriteAllBytesAsync(hiddenFile, new byte[32]);
			File.SetAttributes(hiddenFile, FileAttributes.Hidden);

			string protectedFile = Path.Combine(tempRoot, "sysguard.dat");
			await File.WriteAllBytesAsync(protectedFile, new byte[16]);
			File.SetAttributes(protectedFile, FileAttributes.Hidden | FileAttributes.System);

			// 构造超过 260 字符的超长子目录与文件
			string longSegment1 = new('a', 110);
			string longSegment2 = new('b', 110);
			string overlongDir = @"\\?\" + Path.Combine(tempRoot, longSegment1, longSegment2);
			_ = Directory.CreateDirectory(overlongDir);
			string overlongFile = overlongDir + @"\overlong_payload_file.json";
			await File.WriteAllBytesAsync(overlongFile, new byte[256]);

			ExplorerLocation rootLoc = ExplorerLocation.FromLocalPath(tempRoot);

			// 1. 默认：不显示 Hidden 和 ProtectedSystem
			DirectoryLoadResult defaultRes = await LocalFileSystemProvider.Instance.LoadDirectoryAsync(
				rootLoc,
				new DirectoryLoadOptions(IncludeHidden: false, IncludeProtectedSystem: false)
			);
			Assert.True(defaultRes.IsSuccess);
			Assert.Equal(2, defaultRes.DirectoryCount); // SubFolder + longSegment1
			Assert.Equal(1, defaultRes.FileCount);      // readme.md
			Assert.NotNull(defaultRes.VolumeFreeBytes);

			// 2. 开启显示隐藏项（如 .git / .editorconfig），但继续隐藏受保护操作系统文件（Hidden + System）
			DirectoryLoadResult hiddenRes = await LocalFileSystemProvider.Instance.LoadDirectoryAsync(
				rootLoc,
				new DirectoryLoadOptions(IncludeHidden: true, IncludeProtectedSystem: false)
			);
			Assert.True(hiddenRes.IsSuccess);
			Assert.Equal(2, hiddenRes.FileCount); // readme.md + .editorconfig

			// 3. 开启受保护操作系统文件后可见全部 3 个文件
			DirectoryLoadResult allRes = await LocalFileSystemProvider.Instance.LoadDirectoryAsync(
				rootLoc,
				new DirectoryLoadOptions(IncludeHidden: true, IncludeProtectedSystem: true)
			);
			Assert.Equal(3, allRes.FileCount);

			// 4. 枚举 > 260 字符的超长目录
			string normalOverlongDir = Path.Combine(tempRoot, longSegment1, longSegment2);
			Assert.True(normalOverlongDir.Length > 250);
			DirectoryLoadResult longRes = await LocalFileSystemProvider.Instance.LoadDirectoryAsync(
				ExplorerLocation.FromLocalPath(normalOverlongDir),
				DirectoryLoadOptions.Default
			);
			Assert.True(longRes.IsSuccess);
			Assert.Single(longRes.Entries);
			Assert.True(longRes.Entries[0].IsOverlongPath);
			Assert.Equal(256, longRes.Entries[0].SizeBytes);
			Assert.Equal(".json", longRes.Entries[0].Extension);

			// 5. 仅枚举子文件夹（供左侧目录树懒加载）
			IReadOnlyList<FileEntry> childDirs = await LocalFileSystemProvider.Instance.LoadChildDirectoriesAsync(rootLoc);
			Assert.Equal(2, childDirs.Count);
			Assert.All(childDirs, d => Assert.Equal(FileEntryKind.Directory, d.Kind));
		} finally {
			try {
				string extendedClean = @"\\?\" + tempRoot;
				foreach (string f in Directory.EnumerateFiles(extendedClean, "*", SearchOption.AllDirectories)) {
					File.SetAttributes(f, FileAttributes.Normal);
				}
				Directory.Delete(extendedClean, recursive: true);
			} catch {
			}
		}
	}

	[Fact]
	public async Task LocalFileSystemProvider_EnumeratesThisPcDrivesAndHandlesMissingOrCancelled() {
		DirectoryLoadResult drivesRes = await FileSystemService.Instance.LoadDirectoryAsync(ExplorerLocation.ThisPc);
		Assert.True(drivesRes.IsSuccess);
		Assert.NotEmpty(drivesRes.Entries);
		Assert.Contains(drivesRes.Entries, d => d.Kind == FileEntryKind.Drive && d.FullPath.StartsWith("C:", StringComparison.OrdinalIgnoreCase));
		foreach (FileEntry netDrive in drivesRes.Entries) {
			if (netDrive.DriveKind == DriveKind.Network) {
				string? remoteUnc = LocalFileSystemProvider.TryGetNetworkDriveRemotePath(netDrive.FullPath);
				if (!string.IsNullOrEmpty(remoteUnc)) {
					Assert.EndsWith($"({char.ToUpperInvariant(netDrive.FullPath[0])}:)", netDrive.Name);
					Assert.DoesNotContain("网络驱动器 (", netDrive.Name);
				}
			}
		}

		ExplorerLocation missingLoc = ExplorerLocation.FromLocalPath(@"C:\__NonExistent_SFE_Folder_998877__");
		DirectoryLoadResult missingRes = await FileSystemService.Instance.LoadDirectoryAsync(missingLoc);
		Assert.Equal(DirectoryLoadStatus.NotFound, missingRes.Status);

		using CancellationTokenSource cts = new();
		cts.Cancel();
		DirectoryLoadResult cancelledRes = await FileSystemService.Instance.LoadDirectoryAsync(
			ExplorerLocation.FromLocalPath(@"C:\Windows"),
			DirectoryLoadOptions.Default,
			cts.Token
		);
		Assert.Equal(DirectoryLoadStatus.Cancelled, cancelledRes.Status);
	}

	[Fact]
	public async Task FileIconService_ResolvesSemanticIconsInstantlyAndExtractsFrozenExeIconAsync() {
		DateTime now = DateTime.Now;
		FileEntry csFile = new("Program.cs", @"D:\Program.cs", ".cs", FileEntryKind.File, FileAttributes.Normal, 42, now, now);
		FileIconVisual csVisual = FileIconService.Instance.ResolveVisual(in csFile, autoQueueNativeIcon: false);
		Assert.Equal(IconNameEnum.Code_Regular, csVisual.FallbackIcon);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.FileType_CSharp, FileIconService.Instance.GetTypeDescription(in csFile));

		FileEntry junctionDir = new("LinkDir", @"D:\LinkDir", string.Empty, FileEntryKind.Directory, FileAttributes.Directory | FileAttributes.ReparsePoint, -1, now, now);
		FileIconVisual junctionVisual = FileIconService.Instance.ResolveVisual(in junctionDir);
		Assert.Equal(IconNameEnum.FolderLink_Regular, junctionVisual.FallbackIcon);

		string notepadPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe");
		if (File.Exists(notepadPath)) {
			FileIconService.Instance.ClearNativeIconCache();
			FileEntry exeEntry = new("notepad.exe", notepadPath, ".exe", FileEntryKind.File, FileAttributes.Normal, 1024, now, now);

			TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
			void Handler(IReadOnlyList<string> paths) {
				foreach (string p in paths) {
					if (string.Equals(p, notepadPath, StringComparison.OrdinalIgnoreCase)) {
						_ = tcs.TrySetResult(true);
					}
				}
			}

			FileIconService.Instance.NativeIconsLoaded += Handler;
			try {
				FileIconVisual initial = FileIconService.Instance.ResolveVisual(in exeEntry, autoQueueNativeIcon: true);
				Assert.Equal(IconNameEnum.WindowApps_Regular, initial.FallbackIcon);

				if (initial.NativeIcon is null) {
					Task completed = await Task.WhenAny(tcs.Task, Task.Delay(3000));
					Assert.Same(tcs.Task, completed);
				}

				Assert.True(FileIconService.Instance.TryGetCachedNativeIcon(notepadPath, out ImageSource? cachedIcon));
				Assert.NotNull(cachedIcon);
				Assert.True(cachedIcon!.IsFrozen);
			} finally {
				FileIconService.Instance.NativeIconsLoaded -= Handler;
			}
		}
	}

	[Fact]
	public void ExplorerLocation_ResolvesCanonicalOnDiskCasingWithoutExpandingJunctions() {
		// 1. 校准 Windows 历史全大写/全小写系统路径（如 C:\WINDOWS\system32\drivers\etc -> C:\Windows\System32\drivers\etc）
		string etcDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc");
		if (Directory.Exists(etcDir)) {
			string upperInput = etcDir.ToUpperInvariant();
			string lowerInput = etcDir.ToLowerInvariant();
			string canonicalFromUpper = ExplorerLocation.ResolveCanonicalLocalPathCasing(upperInput);
			string canonicalFromLower = ExplorerLocation.ResolveCanonicalLocalPathCasing(lowerInput);
			Assert.Equal(canonicalFromUpper, canonicalFromLower, StringComparer.Ordinal);
			Assert.Contains(@"\Windows\", canonicalFromUpper, StringComparison.Ordinal);
			Assert.Contains(@"\System32\", canonicalFromUpper, StringComparison.Ordinal);
		}

		// 2. 系统特殊文件夹列表自动校准大小写
		IReadOnlyList<SpecialSystemFolderEntry> specialFolders = SystemToolsService.Instance.GetSpecialSystemFolders();
		foreach (SpecialSystemFolderEntry entry in specialFolders) {
			if (entry.Id is "windows" or "system32" or "hosts_etc" or "fonts") {
				Assert.DoesNotContain(@"\WINDOWS", entry.FullPath, StringComparison.Ordinal);
			}
		}

		// 3. 混合大小写目录与目录联接点（Junction）校准：还原真实目录名且不穿透展开联接目标
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_Casing_" + Guid.NewGuid().ToString("N"));
		string targetDir = Path.Combine(sandbox, "RealTargetFolder", "InnerLeaf");
		string junctionPath = Path.Combine(sandbox, "MyCustomJunction");
		_ = Directory.CreateDirectory(targetDir);

		try {
			string wrongCaseTarget = targetDir.ToLowerInvariant();
			string resolvedTarget = ExplorerLocation.ResolveCanonicalLocalPathCasing(wrongCaseTarget);
			Assert.EndsWith(@"\RealTargetFolder\InnerLeaf", resolvedTarget, StringComparison.Ordinal);

			// 验证 WithCanonicalCasing 与大小写不敏感相等性保持兼容
			ExplorerLocation lowerLoc = ExplorerLocation.FromLocalPath(wrongCaseTarget);
			ExplorerLocation canonicalLoc = lowerLoc.WithCanonicalCasing();
			Assert.Equal(lowerLoc, canonicalLoc);
			Assert.EndsWith(@"\RealTargetFolder\InnerLeaf", canonicalLoc.Path, StringComparison.Ordinal);

			// 验证 ExplorerTabViewModel.ApplyLocationMetadata 在仅大小写变化时仍会刷新 CurrentLocation
			ViewModels.ExplorerTabViewModel tabVm = new(lowerLoc);
			Assert.Equal(lowerLoc.Path, tabVm.CurrentLocation.Path, StringComparer.Ordinal);
			tabVm.ApplyLocationMetadata(canonicalLoc);
			Assert.Equal(canonicalLoc.Path, tabVm.CurrentLocation.Path, StringComparer.Ordinal);

			// 创建目录联接点并验证校准后保留联接点自身名称（不展开成 RealTargetFolder）
			using System.Diagnostics.Process? mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo {
				FileName = "cmd.exe",
				Arguments = $"/c mklink /J \"{junctionPath}\" \"{Path.Combine(sandbox, "RealTargetFolder")}\"",
				CreateNoWindow = true,
				UseShellExecute = false,
			});
			mklink?.WaitForExit(5000);
			if (Directory.Exists(junctionPath)) {
				string junctionInnerWrongCase = Path.Combine(junctionPath, "innerleaf").ToLowerInvariant();
				string resolvedJunction = ExplorerLocation.ResolveCanonicalLocalPathCasing(junctionInnerWrongCase);
				Assert.EndsWith(@"\MyCustomJunction\InnerLeaf", resolvedJunction, StringComparison.Ordinal);
			}

			// 4. 对抗边界：UNC、不存在路径与通配符安全原样放行
			Assert.Equal(
				@"\\192.168.31.44\McpTestBench\Apps",
				ExplorerLocation.ResolveCanonicalLocalPathCasing(@"\\192.168.31.44\McpTestBench\Apps\")
			);
			string missing = Path.Combine(sandbox, "NotExist_AbC", "Leaf");
			Assert.Equal(missing, ExplorerLocation.ResolveCanonicalLocalPathCasing(missing));
		} finally {
			try {
				if (Directory.Exists(junctionPath)) {
					Directory.Delete(junctionPath, recursive: false);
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
}
