using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Views.Dialogs;
using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class ColorFilterAndTreeTests {
	[Fact]
	public void ResolveStyle_EvaluatesAttributesZeroByteAndExtensionsWithRestrainedDefaults() {
		DateTime now = new(2026, 12, 26, 22, 0, 0);
		AppSettingsModel settings = new() {
			EnableColorFilters = true,
			HighlightFolderStructure = true,
			HighlightSpecialAttributes = true,
			HighlightByExtension = true,
			HighlightRecentModified = false,
		};

		// 1. 超长路径始终高亮加粗预警（即便关闭着色总开关也不屏蔽路径越界警示）
		string longPath = @"D:\Repo\" + new string('a', 260) + ".txt";
		FileEntry overlongEntry = new("long.txt", longPath, ".txt", FileEntryKind.File, FileAttributes.Normal, 128, now, now);
		AppSettingsModel disabledSettings = new() { EnableColorFilters = false };
		FileNameVisualStyle overlongStyle = FileNameColorFilterService.Instance.ResolveStyle(in overlongEntry, disabledSettings, now);
		Assert.Equal(FileNameColorKind.OverlongPath, overlongStyle.ColorKind);
		Assert.True(overlongStyle.IsBold);

		// 2. Junction / 符号链接优先于普通文件夹或文件规则
		FileEntry junctionEntry = new("LinkDir", @"D:\Repo\LinkDir", string.Empty, FileEntryKind.Directory, FileAttributes.Directory | FileAttributes.ReparsePoint, -1, now, now);
		Assert.Equal(FileNameColorKind.ReparsePoint, FileNameColorFilterService.Instance.ResolveStyle(in junctionEntry, settings, now).ColorKind);

		// 3. 0 字节空文件优先于普通扩展名规则
		FileEntry emptyTxt = new("empty.txt", @"D:\Repo\empty.txt", ".txt", FileEntryKind.File, FileAttributes.Normal, 0, now, now);
		Assert.Equal(FileNameColorKind.EmptyZeroByteFile, FileNameColorFilterService.Instance.ResolveStyle(in emptyTxt, settings, now).ColorKind);

		// 4. 关键扩展名分类着色 vs 普通代码文件克制留白
		FileEntry batEntry = new("Build Debug.bat", @"D:\Repo\Build Debug.bat", ".bat", FileEntryKind.File, FileAttributes.Normal, 1024, now, now);
		FileEntry dllEntry = new("RW.Icons.dll", @"D:\Repo\RW.Icons.dll", ".dll", FileEntryKind.File, FileAttributes.Normal, 4096, now, now);
		FileEntry zipEntry = new("Release.7z", @"D:\Repo\Release.7z", ".7z", FileEntryKind.File, FileAttributes.Normal, 8192, now, now);
		FileEntry pngEntry = new("AppIcon.png", @"D:\Repo\AppIcon.png", ".png", FileEntryKind.File, FileAttributes.Normal, 2048, now, now);
		FileEntry csEntry = new("Program.cs", @"D:\Repo\Program.cs", ".cs", FileEntryKind.File, FileAttributes.Normal, 512, now, now);
		FileEntry mdEntry = new("ROADMAP.md", @"D:\Repo\ROADMAP.md", ".md", FileEntryKind.File, FileAttributes.Normal, 512, now, now);

		Assert.Equal(FileNameColorKind.ExecutableOrScript, FileNameColorFilterService.Instance.ResolveStyle(in batEntry, settings, now).ColorKind);
		Assert.Equal(FileNameColorKind.LibraryBinary, FileNameColorFilterService.Instance.ResolveStyle(in dllEntry, settings, now).ColorKind);
		Assert.Equal(FileNameColorKind.ArchivePackage, FileNameColorFilterService.Instance.ResolveStyle(in zipEntry, settings, now).ColorKind);
		Assert.Equal(FileNameColorKind.ImageAsset, FileNameColorFilterService.Instance.ResolveStyle(in pngEntry, settings, now).ColorKind);
		Assert.Equal(FileNameColorKind.Default, FileNameColorFilterService.Instance.ResolveStyle(in csEntry, settings, now).ColorKind);
		Assert.Equal(FileNameColorKind.Default, FileNameColorFilterService.Instance.ResolveStyle(in mdEntry, settings, now).ColorKind);

		// 关闭扩展名分类后自动回退主文本色
		settings.HighlightByExtension = false;
		Assert.Equal(FileNameColorKind.Default, FileNameColorFilterService.Instance.ResolveStyle(in batEntry, settings, now).ColorKind);
	}

	[Fact]
	public void ResolveStyle_RecentModifiedLadder_Distinguishes30MinutesAndSameDay() {
		DateTime now = new(2026, 12, 26, 18, 0, 0);
		AppSettingsModel settings = new() {
			EnableColorFilters = true,
			HighlightRecentModified = true,
		};

		FileEntry tenMinsAgo = new("HotFix.cs", @"D:\Repo\HotFix.cs", ".cs", FileEntryKind.File, FileAttributes.Normal, 320, now.AddMinutes(-10), now);
		FileEntry morningToday = new("Morning.cs", @"D:\Repo\Morning.cs", ".cs", FileEntryKind.File, FileAttributes.Normal, 320, now.AddHours(-5), now);
		FileEntry yesterday = new("Old.cs", @"D:\Repo\Old.cs", ".cs", FileEntryKind.File, FileAttributes.Normal, 320, now.AddDays(-1), now);

		FileNameVisualStyle hotStyle = FileNameColorFilterService.Instance.ResolveStyle(in tenMinsAgo, settings, now);
		Assert.Equal(FileNameColorKind.ModifiedLast30Minutes, hotStyle.ColorKind);
		Assert.True(hotStyle.IsBold);

		FileNameVisualStyle todayStyle = FileNameColorFilterService.Instance.ResolveStyle(in morningToday, settings, now);
		Assert.Equal(FileNameColorKind.ModifiedToday, todayStyle.ColorKind);
		Assert.False(todayStyle.IsBold);

		Assert.Equal(FileNameColorKind.Default, FileNameColorFilterService.Instance.ResolveStyle(in yesterday, settings, now).ColorKind);
	}

	[Fact]
	public async Task ProbeDirectoryChildFoldersAsync_DetectsEmptyAndLeafFoldersAndInvalidatesCleanly() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M7_ColorProbe_" + Guid.NewGuid().ToString("N"));
		string emptyDir = Path.Combine(sandbox, "EmptyFolder");
		string leafDir = Path.Combine(sandbox, "DLLs");
		string branchDir = Path.Combine(sandbox, "Source");

		try {
			_ = Directory.CreateDirectory(emptyDir);
			_ = Directory.CreateDirectory(leafDir);
			_ = Directory.CreateDirectory(Path.Combine(branchDir, "NestedSub"));

			await File.WriteAllBytesAsync(Path.Combine(leafDir, "Core.dll"), new byte[128]);
			await File.WriteAllBytesAsync(Path.Combine(branchDir, "App.slnx"), new byte[64]);

			FileEntry[] entries = [
				new FileEntry("EmptyFolder", emptyDir, string.Empty, FileEntryKind.Directory, FileAttributes.Directory, -1, default, default),
				new FileEntry("DLLs", leafDir, string.Empty, FileEntryKind.Directory, FileAttributes.Directory, -1, default, default),
				new FileEntry("Source", branchDir, string.Empty, FileEntryKind.Directory, FileAttributes.Directory, -1, default, default),
			];

			await FileNameColorFilterService.Instance.ProbeDirectoryChildFoldersAsync(entries);

			AppSettingsModel settings = new() {
				EnableColorFilters = true,
				HighlightFolderStructure = true,
			};
			DateTime now = DateTime.Now;

			FileNameVisualStyle emptyStyle = FileNameColorFilterService.Instance.ResolveStyle(in entries[0], settings, now);
			Assert.Equal(FileNameColorKind.EmptyFolder, emptyStyle.ColorKind);
			Assert.True(emptyStyle.IsBold);

			FileNameVisualStyle leafStyle = FileNameColorFilterService.Instance.ResolveStyle(in entries[1], settings, now);
			Assert.Equal(FileNameColorKind.LeafFolderNoSubdirs, leafStyle.ColorKind);
			Assert.False(leafStyle.IsBold);

			FileNameVisualStyle branchStyle = FileNameColorFilterService.Instance.ResolveStyle(in entries[2], settings, now);
			Assert.Equal(FileNameColorKind.Default, branchStyle.ColorKind);

			// 在原叶子目录 DLLs 下新建子文件夹并触发失效重探后，应自动转为普通有子目录文件夹色
			string addedChildDir = Path.Combine(leafDir, "x64");
			_ = Directory.CreateDirectory(addedChildDir);
			FileNameColorFilterService.Instance.InvalidateAffectedPathsAndAncestors([addedChildDir]);
			Assert.False(FileNameColorFilterService.Instance.TryGetCachedFolderState(leafDir, out _));

			await FileNameColorFilterService.Instance.ProbeDirectoryChildFoldersAsync(entries);
			Assert.Equal(FileNameColorKind.Default, FileNameColorFilterService.Instance.ResolveStyle(in entries[1], settings, now).ColorKind);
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
	public void SettingsDialogViewModel_RoundTripsColorFilterAndTreeTrackingOptions() {
		SettingsDialogParameter param = new(
			Theme: AppTheme.Dark,
			ListFontSize: 14,
			ShowHiddenItems: false,
			ShowProtectedSystemFiles: false,
			ConfirmDragDrop: true,
			DefaultTerminal: TerminalKind.WindowsTerminal,
			EnableColorFilters: true,
			HighlightFolderStructure: true,
			HighlightSpecialAttributes: true,
			HighlightByExtension: true,
			HighlightRecentModified: false,
			TreeActivePathLine: TreePathLineStyle.Magenta
		);

		SettingsDialogViewModel vm = new();
		vm.InitializeDialogCommands();
		((DevExpress.Mvvm.ISupportParentViewModel)vm).ParentViewModel = new object();
		((DevExpress.Mvvm.ISupportParameter)vm).Parameter = param;

		Assert.True(vm.IsGeneralTab);
		Assert.True(vm.IsTreeLineMagenta);

		vm.IsColorAndTreeTab = true;
		Assert.Equal(System.Windows.Visibility.Visible, vm.ColorAndTreeTabVisibility);
		vm.HighlightRecentModified = true;
		vm.IsTreeLineAccent = true;

		DialogCommandResult cmdResult = new();
		vm.ConfirmCommand.Execute(cmdResult);

		Assert.True(cmdResult.DialogResultFlag);
		Assert.NotNull(param.Result);
		Assert.True(param.Result!.HighlightRecentModified);
		Assert.Equal(TreePathLineStyle.AccentBlue, param.Result.TreeActivePathLine);
	}
}
