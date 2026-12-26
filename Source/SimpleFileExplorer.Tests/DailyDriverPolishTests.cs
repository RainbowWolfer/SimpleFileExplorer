using Microsoft.Win32;
using RW.Icons;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using SimpleFileExplorer.Views.Dialogs;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class DailyDriverPolishTests {
	[Fact]
	public async Task ClosedTabRestore_PreservesLocationViewModeSortHistoryAndOriginalSlot() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M13_Tabs_" + Guid.NewGuid().ToString("N"));
		string dirA = Path.Combine(sandbox, "Alpha");
		string dirA1 = Path.Combine(dirA, "Sub");
		string dirB = Path.Combine(sandbox, "Beta");
		string dirC = Path.Combine(sandbox, "Gamma");
		_ = Directory.CreateDirectory(dirA1);
		_ = Directory.CreateDirectory(dirB);
		_ = Directory.CreateDirectory(dirC);

		using MainWindowViewModel vm = MainWindowViewModel.CreateSingleTab(dirA);
		try {
			await vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(dirA), recordHistory: false, syncTree: false);
			await vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(dirA1), recordHistory: true, syncTree: false);
			Assert.True(vm.CanGoBack);

			ExplorerTabViewModel tabB = vm.OpenNewTab(
				ExplorerLocation.FromLocalPath(dirB),
				activate: true,
				sortOptions: new FileSortOptions(FileSortColumn.Size, Ascending: false, FoldersFirst: true),
				viewMode: ExplorerViewMode.Thumbnails
			);
			_ = vm.OpenNewTab(ExplorerLocation.FromLocalPath(dirC), activate: false);
			Assert.Equal(3, vm.Tabs.Count);
			Assert.False(vm.CanRestoreClosedTab);

			// 关闭中间的 Beta 标签页（索引 1）
			vm.CloseTab(tabB);
			Assert.Equal(2, vm.Tabs.Count);
			Assert.True(vm.CanRestoreClosedTab);
			Assert.Equal("Beta", vm.NextClosedTabTitle);

			// Ctrl+Shift+T 恢复：回到原索引 1，且保留 Thumbnails 视图模式与 Size 降序排序
			ExplorerTabViewModel? restoredB = vm.RestoreLastClosedTab();
			Assert.NotNull(restoredB);
			Assert.Equal(3, vm.Tabs.Count);
			Assert.Same(restoredB, vm.Tabs[1]);
			Assert.Equal(ExplorerLocation.FromLocalPath(dirB), restoredB!.CurrentLocation);
			Assert.Equal(ExplorerViewMode.Thumbnails, restoredB.ViewMode);
			Assert.Equal(FileSortColumn.Size, restoredB.SortOptions.Column);
			Assert.False(restoredB.SortOptions.Ascending);

			// 关闭带后退历史栈的第 0 个标签页并恢复，验证后退栈完整保留
			vm.CloseTab(vm.Tabs[0]);
			ExplorerTabViewModel? restoredA = vm.RestoreLastClosedTab();
			Assert.NotNull(restoredA);
			Assert.Equal(ExplorerLocation.FromLocalPath(dirA1), restoredA!.CurrentLocation);
			Assert.True(restoredA.History.CanGoBack);
			Assert.Equal(ExplorerLocation.FromLocalPath(dirA), restoredA.History.BackStack[^1].Location);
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
	public void QuickAccessService_RenameMoveItemAndMoveRelativeRestoreCleanly() {
		List<QuickAccessItemModel> backup = [];
		foreach (QuickAccessItemModel orig in QuickAccessService.Instance.GetItems()) {
			backup.Add(new QuickAccessItemModel {
				Title = orig.Title,
				Path = orig.Path,
				Icon = orig.Icon,
			});
		}

		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M13_QA_" + Guid.NewGuid().ToString("N"));
		string p1 = Path.Combine(sandbox, "One");
		string p2 = Path.Combine(sandbox, "Two");
		string p3 = Path.Combine(sandbox, "Three");
		_ = Directory.CreateDirectory(p1);
		_ = Directory.CreateDirectory(p2);
		_ = Directory.CreateDirectory(p3);

		try {
			QuickAccessService.Instance.Model.Items.Clear();
			Assert.True(QuickAccessService.Instance.Pin(p1, "一"));
			Assert.True(QuickAccessService.Instance.Pin(p2, "二"));
			Assert.True(QuickAccessService.Instance.Pin(p3, "三"));

			Assert.True(QuickAccessService.Instance.Rename(p2, "项目二别名"));
			Assert.Equal("项目二别名", QuickAccessService.Instance.GetItems()[1].Title);

			// 将索引 0 拖拽移动到索引 2
			Assert.True(QuickAccessService.Instance.MoveItem(0, 2));
			Assert.Equal("项目二别名", QuickAccessService.Instance.GetItems()[0].Title);
			Assert.Equal("三", QuickAccessService.Instance.GetItems()[1].Title);
			Assert.Equal("一", QuickAccessService.Instance.GetItems()[2].Title);

			// 向上移动一位
			Assert.True(QuickAccessService.Instance.MoveRelative(p1, -1));
			Assert.Equal("一", QuickAccessService.Instance.GetItems()[1].Title);
		} finally {
			QuickAccessService.Instance.Model.Items.Clear();
			QuickAccessService.Instance.Model.Items.AddRange(backup);
			QuickAccessService.Instance.SaveSettings();
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public void ExplorerClipboardService_DistinguishesNavigablePathPngStreamAndPlainTextDirectSave() {
		string tempDir = Path.GetTempPath().TrimEnd('\\');
		DateTime fixedTime = new(2026, 12, 27, 4, 30, 15);

		// 1. 单行真实存在的本地目录路径 -> 优先判定为 NavigableTextPath（智能跳转而非落盘 .txt）
		DataObject pathObj = new();
		pathObj.SetData(DataFormats.UnicodeText, tempDir);
		ClipboardInspectionResult pathRes = ExplorerClipboardService.InspectDataObject(pathObj);
		Assert.Equal(ClipboardPayloadKind.NavigableTextPath, pathRes.Kind);

		// 2. 多行代码/日志纯文本 -> 判定为 PlainTextContent 并导出无 BOM UTF-8 字节
		string snippet = "line 1: hello\nline 2: 剪贴板直存测试";
		DataObject textObj = new();
		textObj.SetData(DataFormats.UnicodeText, snippet);
		ClipboardInspectionResult textRes = ExplorerClipboardService.InspectDataObject(textObj);
		Assert.Equal(ClipboardPayloadKind.PlainTextContent, textRes.Kind);
		Assert.True(ExplorerClipboardService.TryExtractDirectPasteFilePayloadFromDataObject(
			textObj,
			fixedTime,
			out string txtName,
			out byte[] txtBytes
		));
		Assert.Equal("Clipboard_20261227_043015.txt", txtName);
		Assert.False(txtBytes.Length >= 3 && txtBytes[0] == 0xEF && txtBytes[1] == 0xBB && txtBytes[2] == 0xBF);
		Assert.Equal(snippet, Encoding.UTF8.GetString(txtBytes));

		// 3. 含 PNG 流的截图剪贴板 -> 判定为 ImageBitmap 并无损直取 PNG 字节
		byte[] fakePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x01];
		DataObject pngObj = new();
		pngObj.SetData("PNG", new MemoryStream(fakePng, writable: false));
		ClipboardInspectionResult pngRes = ExplorerClipboardService.InspectDataObject(pngObj);
		Assert.Equal(ClipboardPayloadKind.ImageBitmap, pngRes.Kind);
		Assert.True(ExplorerClipboardService.TryExtractDirectPasteFilePayloadFromDataObject(
			pngObj,
			fixedTime,
			out string pngName,
			out byte[] extractedPng
		));
		Assert.Equal("Clipboard_20261227_043015.png", pngName);
		Assert.Equal(fakePng, extractedPng);
	}

	[Fact]
	public async Task AddressAutoCompleteService_RanksPrefixAheadOfSubstringAndIncludesRecentHistory() {
		List<string> origRecents = [.. AppSettingsService.Instance.Model.RecentVisitedDirectories];
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M13_Auto_" + Guid.NewGuid().ToString("N"));
		string dirProj = Path.Combine(sandbox, "ProjectCore");
		string dirMyProj = Path.Combine(sandbox, "MyProjectDocs");
		string dirOther = Path.Combine(sandbox, "Assets");
		string recentExtra = Path.Combine(sandbox, "OldProjectArchive");
		_ = Directory.CreateDirectory(dirProj);
		_ = Directory.CreateDirectory(dirMyProj);
		_ = Directory.CreateDirectory(dirOther);

		try {
			AppSettingsService.Instance.Model.RecentVisitedDirectories.Clear();
			AddressAutoCompleteService.Instance.RecordVisitedDirectory(recentExtra);

			string query = Path.Combine(sandbox, "Proj");
			IReadOnlyList<AddressSuggestionItem> suggestions = await AddressAutoCompleteService.Instance.QuerySuggestionsAsync(
				query,
				includeHidden: false,
				maxResults: 10,
				cancellationToken: CancellationToken.None
			);

			// 前缀命中 ProjectCore 排第一，子串命中 MyProjectDocs 排第二，最近访问历史排在真实目录之后
			Assert.True(suggestions.Count >= 3);
			Assert.Equal(ExplorerLocation.NormalizeLocalPath(dirProj), suggestions[0].FullPath, ignoreCase: true);
			Assert.EndsWith("\\", suggestions[0].CompletionText, StringComparison.Ordinal);
			Assert.Equal(ExplorerLocation.NormalizeLocalPath(dirMyProj), suggestions[1].FullPath, ignoreCase: true);
			Assert.Contains(suggestions, s => s.IsRecentHistory && string.Equals(s.FullPath, ExplorerLocation.NormalizeLocalPath(recentExtra), StringComparison.OrdinalIgnoreCase));
		} finally {
			AppSettingsService.Instance.Model.RecentVisitedDirectories.Clear();
			AppSettingsService.Instance.Model.RecentVisitedDirectories.AddRange(origRecents);
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public void ShellIntegrationService_RegistersAndUnregistersHkcuContextMenuInSandboxSubKey() {
		string sandboxRegPrefix = @"Software\SimpleFileExplorer_UnitTest_" + Guid.NewGuid().ToString("N");
		string dummyExe = Environment.ProcessPath!;

		try {
			Assert.False(ShellIntegrationService.Instance.IsFolderContextMenuRegistered(sandboxRegPrefix));

			Assert.True(ShellIntegrationService.Instance.RegisterFolderContextMenu(
				out string? regErr,
				executablePathOverride: dummyExe,
				classesRootSubKeyOverride: sandboxRegPrefix
			));
			Assert.Null(regErr);
			Assert.True(ShellIntegrationService.Instance.IsFolderContextMenuRegistered(sandboxRegPrefix));

			using (RegistryKey? cmdKey = Registry.CurrentUser.OpenSubKey($@"{sandboxRegPrefix}\Directory\Background\shell\SimpleFileExplorer\command")) {
				Assert.NotNull(cmdKey);
				string? cmdVal = cmdKey!.GetValue(null) as string;
				Assert.Contains("\"%V\"", cmdVal, StringComparison.Ordinal);
			}

			Assert.True(ShellIntegrationService.Instance.UnregisterFolderContextMenu(
				out string? unregErr,
				classesRootSubKeyOverride: sandboxRegPrefix
			));
			Assert.Null(unregErr);
			Assert.False(ShellIntegrationService.Instance.IsFolderContextMenuRegistered(sandboxRegPrefix));
		} finally {
			try {
				Registry.CurrentUser.DeleteSubKeyTree(sandboxRegPrefix, throwOnMissingSubKey: false);
			} catch {
			}
		}
	}

	[Fact]
	public void SettingsDialogViewModel_ExposesKeyboardShortcutGroupsAndSearchableShortcutCategory() {
		SettingsDialogViewModel vm = new();
		Assert.Equal(4, vm.ShortcutGroups.Count);
		vm.SearchFilterText = "Ctrl+Shift+T";
		Assert.Contains(vm.VisibleNavigationNodes, n => n.Key == SettingsCategoryKeys.KeyboardShortcuts);
	}
}
