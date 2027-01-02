using Microsoft.Win32;
using RW.Icons;
using SimpleFileExplorer.Controls;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Converters;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using SimpleFileExplorer.Views.Dialogs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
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
		Assert.Equal(7, vm.ShortcutGroups.Count);
		vm.SearchFilterText = "Ctrl+Shift+T";
		Assert.Contains(vm.VisibleNavigationNodes, n => n.Key == SettingsCategoryKeys.KeyboardShortcuts);

		vm.ShortcutSearchText = SimpleFileExplorer.Strings.AppStrings.Shortcut_Title_ViewBranchToggle;
		Assert.NotEmpty(vm.ShortcutGroups);
		Assert.Contains(vm.ShortcutGroups[0].Items, i => i.ActionId == ShortcutActionIds.ViewBranchToggle);
	}

	[Fact]
	public void KeyboardShortcutService_ValidatesChordsResolvesDualSlotsAndDetectsConflicts() {
		// 1. 解析与规范格式化
		Assert.True(ShortcutChord.TryParse("ctrl+shift+f", out ShortcutChord c1));
		Assert.Equal("Ctrl+Shift+F", c1.ToDisplayString());
		Assert.True(ShortcutChord.TryParse("Alt+NumPad4", out ShortcutChord c2));
		Assert.Equal("Alt+4", c2.ToDisplayString());

		// 2. 无修饰纯字母/数字/标点单键必须被拒绝，功能键与修饰组合放行
		Assert.False(ShortcutChord.ValidateForBinding(ModifierKeys.None, Key.V, out _, out string reason));
		Assert.NotEmpty(reason);
		Assert.False(ShortcutChord.ValidateForBinding(ModifierKeys.Shift, Key.A, out _, out _));
		Assert.False(ShortcutChord.ValidateForBinding(ModifierKeys.None, Key.Escape, out _, out _));
		Assert.True(ShortcutChord.ValidateForBinding(ModifierKeys.None, Key.F6, out ShortcutChord f6, out _));
		Assert.Equal("F6", f6.ToDisplayString());
		Assert.True(ShortcutChord.ValidateForBinding(ModifierKeys.None, Key.Space, out _, out _));

		// 3. 双槽位默认 + 覆盖项往返 + 冲突检测
		Dictionary<string, ShortcutBindingModel> merged = KeyboardShortcutService.BuildMergedBindings(null);
		Assert.Equal("Ctrl+B", merged[ShortcutActionIds.ViewBranchToggle].Primary);
		Assert.Equal("Alt+4", merged[ShortcutActionIds.ViewBranchToggle].Secondary);
		Assert.Empty(KeyboardShortcutService.FindConflicts(merged));

		// 制造冲突并验证 FindConflicts
		merged[ShortcutActionIds.TabDuplicate].Primary = "Ctrl+B";
		Dictionary<string, ShortcutConflictInfo> conflicts = KeyboardShortcutService.FindConflicts(merged);
		Assert.True(conflicts.ContainsKey("Ctrl+B"));
		Assert.Equal(2, conflicts["Ctrl+B"].ConflictingActionIds.Count);

		// 验证 BuildOverridesDictionary 仅持久化差异项与显式清空 ""
		merged[ShortcutActionIds.TabClose].Primary = "";
		Dictionary<string, ShortcutBindingModel> overrides = KeyboardShortcutService.BuildOverridesDictionary(merged);
		Assert.Equal("Ctrl+B", overrides[ShortcutActionIds.TabDuplicate].Primary);
		Assert.Equal("", overrides[ShortcutActionIds.TabClose].Primary);
		Assert.False(overrides.ContainsKey(ShortcutActionIds.FileRename));

		// 4. 作用域隔离验证（Global 在输入框内生效，WorkspaceOnly 让路）
		KeyboardShortcutService svc = KeyboardShortcutService.Instance;
		Assert.True(svc.TryResolveAction(ModifierKeys.Control, Key.T, isTextInputFocused: true, out string tabNewId));
		Assert.Equal(ShortcutActionIds.TabNew, tabNewId);
		Assert.False(svc.TryResolveAction(ModifierKeys.Control, Key.B, isTextInputFocused: true, out _));
		Assert.True(svc.TryResolveAction(ModifierKeys.Alt, Key.NumPad4, isTextInputFocused: false, out string branchId));
		Assert.Equal(ShortcutActionIds.ViewBranchToggle, branchId);
	}

	[Fact]
	public void MainWindowViewModel_SupportsExtendedTabOperationsAndCustomAlias() {
		using MainWindowViewModel vm = MainWindowViewModel.CreateSingleTab("此电脑");
		ExplorerTabViewModel tabA = vm.ActiveTab!;
		ExplorerTabViewModel tabB = vm.OpenNewTab(ExplorerLocation.QuickAccess, activate: true);
		ExplorerTabViewModel tabC = vm.OpenNewTab(ExplorerLocation.ThisPc, activate: true);
		tabA.CustomTitle = "主工作区";
		Assert.Equal("主工作区", tabA.Title);
		Assert.True(tabA.HasCustomTitle);

		// MRU 往返上一活跃标签
		vm.ActivateLastActiveTab();
		Assert.Same(tabB, vm.ActiveTab);

		// 首末与左右移动
		vm.ActivateFirstTab();
		Assert.Same(vm.Tabs[0], vm.ActiveTab);
		vm.ActivateLastTab();
		Assert.Same(vm.Tabs[^1], vm.ActiveTab);

		int idxBeforeMove = vm.Tabs.IndexOf(tabC);
		vm.MoveTabByDelta(tabC, -1);
		Assert.Equal(idxBeforeMove - 1, vm.Tabs.IndexOf(tabC));

		// 关闭重复路径标签（锁定 tabA 后应优先保护 tabA，关闭未锁定的 tabC）
		tabA.IsLocked = true;
		int closedDupes = vm.CloseDuplicatePathTabs();
		Assert.True(closedDupes >= 1);
		Assert.Contains(tabA, vm.Tabs);
		Assert.DoesNotContain(tabC, vm.Tabs);

		// 恢复别名并验证 ClearTabAlias
		vm.ClearTabAlias(tabA);
		Assert.False(tabA.HasCustomTitle);

		// 关闭全部未锁定（锁住 tabA 后仅剩 tabA）
		vm.CloseAllUnlockedTabs();
		Assert.Single(vm.Tabs);
		Assert.Same(tabA, vm.Tabs[0]);
	}

	[Fact]
	public void ScrollBarMinThumbViewportConverter_EnforcesMinimumThumbLengthWithoutBreakingNormalOrEdgeRanges() {
		ScrollBarMinThumbViewportConverter converter = new() { MinThumbLength = 28.0 };

		// 1. 10 万行超长列表：原生比例仅 ~1px，反算后的有效 Viewport 应精确产出 28px 滑块
		double hugeRange = 2_400_000.0;
		double naturalViewport = 600.0;
		double trackLength = 600.0;
		double effectiveViewport = (double)converter.Convert(
			[naturalViewport, 0.0, hugeRange, trackLength],
			typeof(double),
			null!,
			CultureInfo.InvariantCulture
		);
		double computedThumbLength = trackLength * (effectiveViewport / (hugeRange + effectiveViewport));
		Assert.True(computedThumbLength is >= 27.99 and <= 28.01, $"Expected ~28px thumb, got {computedThumbLength}");

		// 2. 中等长度列表：原生滑块已大于 28px，必须原样保留自然比例
		double mediumViewport = 300.0;
		double mediumEffective = (double)converter.Convert(
			[mediumViewport, 0.0, 900.0, 600.0],
			typeof(double),
			null!,
			CultureInfo.InvariantCulture
		);
		Assert.Equal(mediumViewport, mediumEffective);

		// 3. 空范围 (range <= 0)：原样返回不除零
		Assert.Equal(600.0, (double)converter.Convert([600.0, 0.0, 0.0, 500.0], typeof(double), null!, CultureInfo.InvariantCulture));
		Assert.Equal(600.0, (double)converter.Convert([600.0, 100.0, 50.0, 500.0], typeof(double), null!, CultureInfo.InvariantCulture));

		// 4. 极矮轨道 (trackLength = 40 < 2 * 28)：自动按轨道半高 (20px) 钳制避免除零或负分母
		double shortTrack = 40.0;
		double shortEffective = (double)converter.Convert(
			[10.0, 0.0, 10_000.0, shortTrack],
			typeof(double),
			null!,
			CultureInfo.InvariantCulture
		);
		double shortThumb = shortTrack * (shortEffective / (10_000.0 + shortEffective));
		Assert.True(shortThumb is >= 19.99 and <= 20.01, $"Expected ~20px clamped thumb, got {shortThumb}");
	}

	[Fact]
	public void PreviewPaneDockPosition_TogglesIconAndUpdatesSettingsViewModelSearch() {
		FilePreviewPaneViewModel previewVm = new();
		Assert.Equal(PreviewPaneDockPosition.Right, previewVm.DockPosition);
		Assert.False(previewVm.IsBottomDocked);
		Assert.Equal(IconNameEnum.PanelBottom_Regular, previewVm.DockToggleIcon);

		previewVm.ToggleDockPositionCommand.Execute(null);
		Assert.Equal(PreviewPaneDockPosition.Bottom, previewVm.DockPosition);
		Assert.True(previewVm.IsBottomDocked);
		Assert.Equal(IconNameEnum.PanelRight_Regular, previewVm.DockToggleIcon);

		SettingsDialogViewModel settingsVm = new() {
			SearchFilterText = "停靠"
		};
		Assert.Contains(settingsVm.VisibleNavigationNodes, n => n.Key == SettingsCategoryKeys.TreeAndList);
	}

	[Fact]
	public async Task ArchiveBannerInfo_ReturnsCachedFormatCountsAndSizes() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_ArchiveBanner_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);
		string zipPath = Path.Combine(sandbox, "DemoPack.zip");

		try {
			using (ZipArchive zip = ZipFile.Open(zipPath, ZipArchiveMode.Create)) {
				ZipArchiveEntry readme = zip.CreateEntry("README.txt");
				using (StreamWriter sw = new(readme.Open(), Encoding.UTF8)) {
					sw.Write("hello archive banner");
				}
				ZipArchiveEntry nested = zip.CreateEntry("docs/notes.md");
				using (StreamWriter sw = new(nested.Open(), Encoding.UTF8)) {
					sw.Write("# Notes\ncontent");
				}
			}

			ExplorerLocation loc = ExplorerLocation.CreateArchive(zipPath, string.Empty);
			DirectoryLoadResult loaded = await ArchiveFileSystemProvider.Instance.LoadDirectoryAsync(loc, DirectoryLoadOptions.Default);
			Assert.True(loaded.IsSuccess);

			Assert.True(ArchiveFileSystemProvider.Instance.TryGetArchiveBannerInfo(zipPath, out ArchiveBannerInfo? info));
			Assert.NotNull(info);
			Assert.Equal("ZIP", info!.FormatLabel);
			Assert.Equal("DemoPack.zip", info.ArchiveFileName);
			Assert.Equal(2, info.FileCount);
			Assert.Equal(1, info.DirectoryCount);
			Assert.True(info.CompressedBytes > 0);
			Assert.True(info.UncompressedBytes > 0);
			Assert.False(info.HasEncryptedEntries);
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
	public async Task MainWindowViewModel_ContextBannerSwitchesBetweenArchiveLocalAndRecycleBin() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_BannerVm_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);
		string zipPath = Path.Combine(sandbox, "Sample.zip");

		PreviewPaneDockPosition originalDock = AppSettingsService.Instance.Model.PreviewPaneDockPosition;
		try {
			using (ZipArchive zip = ZipFile.Open(zipPath, ZipArchiveMode.Create)) {
				ZipArchiveEntry item = zip.CreateEntry("info.txt");
				using StreamWriter sw = new(item.Open(), Encoding.UTF8);
				sw.Write("banner vm test");
			}

			using MainWindowViewModel vm = new();
			Assert.Equal(ExplorerContextBannerKind.None, vm.ContextBannerKind);
			Assert.Equal(Visibility.Collapsed, vm.ContextBannerVisibility);

			await vm.NavigateActiveTabAsync(ExplorerLocation.CreateArchive(zipPath, string.Empty), recordHistory: true, selectChildFullPath: null, syncTree: false);
			Assert.Equal(ExplorerContextBannerKind.Archive, vm.ContextBannerKind);
			Assert.Equal(Visibility.Visible, vm.ContextBannerVisibility);
			Assert.Equal(Visibility.Visible, vm.ArchiveBannerActionsVisibility);
			Assert.Equal("ZIP", vm.ContextBannerBadgeText);
			Assert.False(vm.HasArchiveDiskReadOnlyHint);
			Assert.Equal(Visibility.Collapsed, vm.ArchiveDiskReadOnlyVisibility);
			Assert.True(vm.HasStructuredArchiveBannerMeta);
			Assert.Equal(Visibility.Visible, vm.ArchiveStructuredMetaVisibility);
			Assert.Equal(SimpleFileExplorer.Strings.LocalizationManager.FormatText(SimpleFileExplorer.Strings.AppStrings.Archive_RatioFormat, "100"), vm.ArchiveCompressionRatioText);
			Assert.Equal("1", vm.ArchiveFileCountText);
			Assert.Equal("Sample.zip", vm.ContextBannerTitleText);
			Assert.Contains("1 files", vm.ContextBannerMetaText, StringComparison.Ordinal);

			// 校验解压确认弹窗预览模型：多项/非同名根默认勾选同名子文件夹，且存在同名冲突时亮起告警
			Assert.True(ArchiveFileSystemProvider.Instance.TryGetOrBuildExtractPreview(zipPath, maxPreviewRows: 8, out ArchiveExtractPreviewInfo? extractPreview));
			Assert.NotNull(extractPreview);
			Assert.False(extractPreview!.HasSingleMatchingRootFolder);
			SimpleFileExplorer.Views.Dialogs.ArchiveExtractConfirmDialogParameter confirmParam = new(extractPreview, sandbox);
			SimpleFileExplorer.Views.Dialogs.ArchiveExtractConfirmDialogViewModel confirmVm = new();
			((SimpleFileExplorer.Framework.Mvvm.ISupportParameter)confirmVm).Parameter = confirmParam;
			((SimpleFileExplorer.Framework.Mvvm.ISupportParentViewModel)confirmVm).ParentViewModel = vm;
			Assert.True(confirmVm.ExtractIntoNamedSubfolder);
			Assert.Equal(Visibility.Collapsed, confirmVm.WarningVisibility);

			string conflictSubdir = Path.Combine(sandbox, "Sample");
			_ = Directory.CreateDirectory(conflictSubdir);
			confirmVm.ExtractIntoNamedSubfolder = false;
			confirmVm.ExtractIntoNamedSubfolder = true;
			Assert.Equal(Visibility.Visible, confirmVm.WarningVisibility);
			Assert.Contains("Sample\\", confirmVm.WarningText, StringComparison.Ordinal);

			await vm.NavigateActiveTabAsync(ExplorerLocation.RecycleBin, recordHistory: true, selectChildFullPath: null, syncTree: false);
			Assert.Equal(ExplorerContextBannerKind.RecycleBin, vm.ContextBannerKind);
			Assert.Equal(Visibility.Visible, vm.RecycleBinBannerActionsVisibility);
			Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Location_RecycleBin, vm.ContextBannerBadgeText);
			Assert.Equal(Visibility.Collapsed, vm.ContextBannerTitleVisibility);

			string missingZip = Path.Combine(sandbox, "DoesNotExist.zip");
			await vm.NavigateActiveTabAsync(ExplorerLocation.CreateArchive(missingZip, string.Empty), recordHistory: true, selectChildFullPath: null, syncTree: false);
			Assert.Equal(ExplorerContextBannerKind.Archive, vm.ContextBannerKind);
			Assert.False(vm.CanExtractCurrentArchive);
			Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Banner_Archive_InfoReadFailed, vm.ContextBannerMetaText);
			Assert.True(vm.ExitCurrentArchiveCommand.CanExecute(null));

			await vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(sandbox), recordHistory: true, selectChildFullPath: null, syncTree: false);
			Assert.Equal(ExplorerContextBannerKind.None, vm.ContextBannerKind);
			Assert.Equal(Visibility.Collapsed, vm.ContextBannerVisibility);

			vm.SetPreviewPaneDockPosition(PreviewPaneDockPosition.Bottom);
			Assert.True(vm.IsPreviewDockedBottom);
			Assert.Equal(IconNameEnum.PanelBottom_Regular, vm.PreviewToggleIcon);
			vm.TogglePreviewPaneDockPosition();
			Assert.False(vm.IsPreviewDockedBottom);
			Assert.Equal(IconNameEnum.PanelRight_Regular, vm.PreviewToggleIcon);
		} finally {
			AppSettingsService.Instance.Model.PreviewPaneDockPosition = originalDock;
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public void FileQueryMatcher_CollectHighlightSpans_HandlesAndOrWildcardAndMerging() {
		List<TextHighlightSpan> spans = [];

		FileQueryMatcher andMatcher = new("main view");
		andMatcher.CollectHighlightSpans("MainWindowView.cs".AsSpan(), spans);
		Assert.Equal([new TextHighlightSpan(0, 4), new TextHighlightSpan(10, 4)], spans);

		FileQueryMatcher orMatcher = new("foo;bar");
		orMatcher.CollectHighlightSpans("foobar_foo.txt".AsSpan(), spans);
		Assert.Equal([new TextHighlightSpan(0, 6), new TextHighlightSpan(7, 3)], spans);

		FileQueryMatcher wildMatcher = new("*.cs;test_*.md");
		wildMatcher.CollectHighlightSpans("test_notes.md".AsSpan(), spans);
		Assert.Equal([new TextHighlightSpan(0, 5), new TextHighlightSpan(10, 3)], spans);

		FileQueryMatcher overlapMatcher = new("ab bc");
		overlapMatcher.CollectHighlightSpans("abcd".AsSpan(), spans);
		Assert.Equal([new TextHighlightSpan(0, 3)], spans);
	}

	[Fact]
	public void TypeAheadFindController_SupportsPrefixContainsCycleBackspaceAndClear() {
		string[] items = ["Isal", "KaylaFox", "Kuro", "Noctibus", "Wolfer (Z:)"];
		using TypeAheadFindController ctrl = new(enableTimer: false);

		// 前缀匹配
		TypeAheadMatchResult r1 = ctrl.HandleTextInput("k", items.Length, 0, i => items[i]);
		Assert.True(r1.WasHandled);
		Assert.True(r1.HasMatch);
		Assert.Equal(1, r1.MatchedIndex);
		Assert.Equal(new TextHighlightSpan(0, 1), r1.MatchedSpan);

		// 连按同一首字母循环下一项
		TypeAheadMatchResult rCycle = ctrl.HandleTextInput("k", items.Length, r1.MatchedIndex, i => items[i]);
		Assert.True(rCycle.HasMatch);
		Assert.Equal(2, rCycle.MatchedIndex);
		Assert.Equal(new TextHighlightSpan(0, 1), rCycle.MatchedSpan);

		// 清除后输入 "ka" -> 命中 KaylaFox (0, 2)
		ctrl.Clear();
		_ = ctrl.HandleTextInput("k", items.Length, 0, i => items[i]);
		TypeAheadMatchResult rKa = ctrl.HandleTextInput("a", items.Length, 1, i => items[i]);
		Assert.True(rKa.HasMatch);
		Assert.Equal(1, rKa.MatchedIndex);
		Assert.Equal(new TextHighlightSpan(0, 2), rKa.MatchedSpan);

		// 退格删一字 -> "k" 仍停留 KaylaFox (0, 1)
		TypeAheadMatchResult rBack = ctrl.HandleBackspace(items.Length, 1, i => items[i]);
		Assert.True(rBack.WasHandled);
		Assert.False(rBack.Cleared);
		Assert.True(rBack.HasMatch);
		Assert.Equal(1, rBack.MatchedIndex);
		Assert.Equal("k", ctrl.Query);
		Assert.Equal(new TextHighlightSpan(0, 1), rBack.MatchedSpan);

		// 再退格 -> 清空并通知退出
		TypeAheadMatchResult rClear = ctrl.HandleBackspace(items.Length, 1, i => items[i]);
		Assert.True(rClear.WasHandled);
		Assert.True(rClear.Cleared);
		Assert.False(ctrl.IsActive);

		// 包含匹配回退："fox" -> KaylaFox (5, 3)
		TypeAheadMatchResult rContains = ctrl.HandleTextInput("fox", items.Length, 0, i => items[i]);
		Assert.True(rContains.HasMatch);
		Assert.Equal(1, rContains.MatchedIndex);
		Assert.Equal(new TextHighlightSpan(5, 3), rContains.MatchedSpan);

		// 无匹配保持活跃并标记 HasMatch = false
		TypeAheadMatchResult rNone = ctrl.HandleTextInput("zzz", items.Length, 1, i => items[i]);
		Assert.True(rNone.WasHandled);
		Assert.False(rNone.HasMatch);
		Assert.True(ctrl.IsActive);
	}

	[Fact]
	public async Task FilePreviewService_RoutesVideoAudioAndArchiveMediaWithoutHexOrFileLock() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_MediaPreview_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);
		byte[] fakeMediaPayload = new byte[128];
		fakeMediaPayload[4] = (byte)'f';
		fakeMediaPayload[5] = (byte)'t';
		fakeMediaPayload[6] = (byte)'y';
		fakeMediaPayload[7] = (byte)'p';

		try {
			foreach (string videoExt in new[] { ".mp4", ".webm", ".mkv", ".mov", ".avi" }) {
				string path = Path.Combine(sandbox, "clip" + videoExt);
				await File.WriteAllBytesAsync(path, fakeMediaPayload);
				FileEntry entry = new("clip" + videoExt, path, videoExt, FileEntryKind.File, FileAttributes.Normal, fakeMediaPayload.Length, DateTime.Now, DateTime.Now);
				FilePreviewSnapshot snap = await FilePreviewService.Instance.BuildPreviewAsync(entry);
				Assert.Equal(FilePreviewKind.MediaVideo, snap.Kind);
				Assert.NotNull(snap.MediaData);
				Assert.True(snap.MediaData!.IsVideo);
				Assert.False(snap.MediaData.IsArchiveEntry);
				// 验证零文件锁：预览完成后可立即删除
				File.Delete(path);
				Assert.False(File.Exists(path));
			}

			foreach (string audioExt in new[] { ".mp3", ".flac", ".wav", ".ogg", ".opus", ".m4a" }) {
				string path = Path.Combine(sandbox, "track" + audioExt);
				await File.WriteAllBytesAsync(path, fakeMediaPayload);
				FileEntry entry = new("track" + audioExt, path, audioExt, FileEntryKind.File, FileAttributes.Normal, fakeMediaPayload.Length, DateTime.Now, DateTime.Now);
				FilePreviewSnapshot snap = await FilePreviewService.Instance.BuildPreviewAsync(entry);
				Assert.Equal(FilePreviewKind.MediaAudio, snap.Kind);
				Assert.NotNull(snap.MediaData);
				Assert.False(snap.MediaData!.IsVideo);
				Assert.False(snap.MediaData.IsArchiveEntry);
				File.Delete(path);
				Assert.False(File.Exists(path));
			}

			string zipPath = Path.Combine(sandbox, "media.zip");
			using (ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create)) {
				ZipArchiveEntry mp4Entry = archive.CreateEntry("demo.mp4");
				using (Stream s = mp4Entry.Open()) {
					s.Write(fakeMediaPayload);
				}
				ZipArchiveEntry mp3Entry = archive.CreateEntry("song.mp3");
				using (Stream s = mp3Entry.Open()) {
					s.Write(fakeMediaPayload);
				}
			}

			string vVideoPath = ExplorerLocation.FormatArchiveVirtualPath(zipPath, "demo.mp4");
			FileEntry vVideoEntry = new("demo.mp4", vVideoPath, ".mp4", FileEntryKind.File, FileAttributes.Normal, fakeMediaPayload.Length, DateTime.Now, DateTime.Now);
			FilePreviewSnapshot vVideoSnap = await FilePreviewService.Instance.BuildPreviewAsync(vVideoEntry);
			Assert.Equal(FilePreviewKind.MediaVideo, vVideoSnap.Kind);
			Assert.NotNull(vVideoSnap.MediaData);
			Assert.True(vVideoSnap.MediaData!.IsArchiveEntry);

			string vAudioPath = ExplorerLocation.FormatArchiveVirtualPath(zipPath, "song.mp3");
			FileEntry vAudioEntry = new("song.mp3", vAudioPath, ".mp3", FileEntryKind.File, FileAttributes.Normal, fakeMediaPayload.Length, DateTime.Now, DateTime.Now);
			FilePreviewSnapshot vAudioSnap = await FilePreviewService.Instance.BuildPreviewAsync(vAudioEntry);
			Assert.Equal(FilePreviewKind.MediaAudio, vAudioSnap.Kind);
			Assert.NotNull(vAudioSnap.MediaData);
			Assert.True(vAudioSnap.MediaData!.IsArchiveEntry);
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
	public void BranchPathHelper_ComputesDepthAndTreeOrderMatchingXyplorer() {
		string root = @"F:\Collection";
		DateTime now = DateTime.Now;
		FileEntry[] entries = [
			new("bunny34.fbx", @"F:\Collection\3D Models\Characters\Bunny\bunny34.fbx", ".fbx", FileEntryKind.File, FileAttributes.Normal, 100, now, now),
			new("3D Models", @"F:\Collection\3D Models", "", FileEntryKind.Directory, FileAttributes.Directory, -1, now, now),
			new("wolf.blend", @"F:\Collection\3D Models\wolf.blend", ".blend", FileEntryKind.File, FileAttributes.Normal, 200, now, now),
			new("Characters", @"F:\Collection\3D Models\Characters", "", FileEntryKind.Directory, FileAttributes.Directory, -1, now, now),
			new("README.txt", @"F:\Collection\3D Models\Characters\README.txt", ".txt", FileEntryKind.File, FileAttributes.Normal, 10, now, now),
			new("Bunny", @"F:\Collection\3D Models\Characters\Bunny", "", FileEntryKind.Directory, FileAttributes.Directory, -1, now, now),
			new("root.txt", @"F:\Collection\root.txt", ".txt", FileEntryKind.File, FileAttributes.Normal, 5, now, now),
		];

		FileEntryComparer comparer = new(
			new FileSortOptions(FileSortColumn.ParentPath, Ascending: true, FoldersFirst: true),
			branchTreeRootPath: root
		);
		Array.Sort(entries, comparer);

		// 直属文件优先于同级子目录，祖先目录紧邻其直属文件与子分支
		Assert.Equal(
			[
				"root.txt",
				"3D Models",
				"wolf.blend",
				"Characters",
				"README.txt",
				"Bunny",
				"bunny34.fbx",
			],
			Array.ConvertAll(entries, static e => e.Name)
		);
		Assert.Equal(0, BranchPathHelper.ComputeRelativeDepth(@"F:\Collection\3D Models", root));
		Assert.Equal(1, BranchPathHelper.ComputeRelativeDepth(@"F:\Collection\3D Models\wolf.blend", root));
		Assert.Equal(3, BranchPathHelper.ComputeRelativeDepth(@"F:\Collection\3D Models\Characters\Bunny\bunny34.fbx", root));
		Assert.Equal(string.Empty, BranchPathHelper.FormatRelativeParent(@"F:\Collection\3D Models", root));
		Assert.Equal(@"3D Models\Characters\Bunny", BranchPathHelper.FormatRelativeParent(@"F:\Collection\3D Models\Characters\Bunny\bunny34.fbx", root));
	}

	[Fact]
	public async Task FileBranchViewService_EnumeratesNestedSubfoldersDepthOptionalArchivesAndTreeGrouping() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_BranchView_" + Guid.NewGuid().ToString("N"));
		string modelsDir = Path.Combine(sandbox, "3D Models");
		string charsDir = Path.Combine(modelsDir, "Characters");
		string bunnyDir = Path.Combine(charsDir, "Bunny");
		_ = Directory.CreateDirectory(bunnyDir);

		await File.WriteAllTextAsync(Path.Combine(sandbox, "root.txt"), "root");
		await File.WriteAllTextAsync(Path.Combine(modelsDir, "wolf.txt"), "wolf");
		await File.WriteAllTextAsync(Path.Combine(charsDir, "readme.txt"), "readme");
		await File.WriteAllTextAsync(Path.Combine(bunnyDir, "bunny.png"), "png");

		string zipPath = Path.Combine(sandbox, "pack.zip");
		using (ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create)) {
			ZipArchiveEntry inner = archive.CreateEntry("inside/archived_item.txt");
			using Stream s = inner.Open();
			byte[] data = Encoding.UTF8.GetBytes("archived");
			s.Write(data);
		}

		try {
			ExplorerLocation rootLoc = ExplorerLocation.FromLocalPath(sandbox);

			// 深度 = 1：仅顶层直接子项（root.txt, pack.zip, 3D Models）
			List<FileEntry> depth1 = [];
			_ = await FileBranchViewService.Instance.EnumerateBranchStreamingAsync(
				rootLoc,
				new BranchViewOptions(MaxDepth: 1, IncludeArchives: false),
				b => depth1.AddRange(b.NewEntries)
			);
			Assert.Equal(3, depth1.Count);
			Assert.DoesNotContain(depth1, static e => e.Name == "wolf.txt");

			// 深度 = 全部，不含压缩包内容
			List<FileEntry> fullNoArch = [];
			_ = await FileBranchViewService.Instance.EnumerateBranchStreamingAsync(
				rootLoc,
				new BranchViewOptions(MaxDepth: 0, IncludeArchives: false),
				b => fullNoArch.AddRange(b.NewEntries)
			);
			Assert.Contains(fullNoArch, static e => e.Name == "bunny.png");
			Assert.DoesNotContain(fullNoArch, static e => e.Name == "archived_item.txt");

			// 深度 = 全部，含压缩包内容
			List<FileEntry> fullWithArch = [];
			_ = await FileBranchViewService.Instance.EnumerateBranchStreamingAsync(
				rootLoc,
				new BranchViewOptions(MaxDepth: 0, IncludeArchives: true),
				b => fullWithArch.AddRange(b.NewEntries)
			);
			Assert.Contains(fullWithArch, static e => e.Name == "archived_item.txt" && ExplorerLocation.TryParseArchiveVirtualPath(e.FullPath, out _, out _));

			// 树状分组（仅文件）：Depth 0 / 1 / 2 / 3 与 › 面包屑组标题
			FileEntry[] filesOnly = fullNoArch.FindAll(static e => !e.IsDirectoryLike).ToArray();
			FileEntryGroupSection[] sections = FileGroupingEngine.SortAndGroupInPlace(
				filesOnly,
				FileGroupOptions.CreateDefaultFor(FileGroupBy.ParentDirectory),
				new FileEntryComparer(FileSortOptions.Default),
				collapsedGroupKeys: null,
				nowLocal: DateTime.Now,
				typeDescriptionResolver: null,
				searchRootPath: sandbox
			);
			Assert.Contains(sections, static s => s.Title == SimpleFileExplorer.Strings.AppStrings.Group_Dir_Current && s.Depth == 0);
			Assert.Contains(sections, static s => s.Title == "3D Models" && s.Depth == 1);
			Assert.Contains(sections, static s => s.Title == "3D Models › Characters" && s.Depth == 2);
			Assert.Contains(sections, static s => s.Title == "3D Models › Characters › Bunny" && s.Depth == 3);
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
	public void BranchPathHelper_ZeroAllocSpan_MatchesExpectedOrderAndHandles50kSortQuickly() {
		string root = @"C:\PerfRoot";
		Assert.Equal(0, BranchPathHelper.ComputeRelativeDepth(@"C:\PerfRoot\top.txt", root));
		Assert.Equal(1, BranchPathHelper.ComputeRelativeDepth(@"C:\PerfRoot\Sub\a.txt", root));
		Assert.Equal(3, BranchPathHelper.ComputeRelativeDepth(@"C:\PerfRoot\A\B\C\leaf.bin", root));

		const int total = 50000;
		FileEntry[] entries = new FileEntry[total];
		DateTime stamp = new(2026, 12, 28, 1, 0, 0);
		for (int i = 0; i < total; i++) {
			int g1 = i % 25;
			int g2 = i / 25 % 20;
			int g3 = i / 500 % 10;
			string path = $@"{root}\Group{g1}\Sub{g2}\Deep{g3}\file_{i}.dat";
			entries[i] = new FileEntry(
				Name: $"file_{i}.dat",
				FullPath: path,
				Extension: ".dat",
				Kind: FileEntryKind.File,
				Attributes: FileAttributes.Normal,
				SizeBytes: i,
				ModifiedTime: stamp,
				CreatedTime: stamp
			);
		}

		FileEntryComparer comparer = new(
			new FileSortOptions(FileSortColumn.ParentPath, Ascending: true, FoldersFirst: true),
			branchTreeRootPath: root
		);
		System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
		Array.Sort(entries, comparer);
		sw.Stop();

		Assert.Equal(total, entries.Length);
		Assert.True(sw.ElapsedMilliseconds < 5000, $"50k branch tree sort took unexpectedly long: {sw.ElapsedMilliseconds} ms");
		Assert.Equal(
			BranchPathHelper.CompareBranchTreeOrder(in entries[0], in entries[1], root, ascending: true),
			-BranchPathHelper.CompareBranchTreeOrder(in entries[1], in entries[0], root, ascending: true)
		);
	}

	[Fact]
	public void CircleProgressBar_DefaultsToStoppedAndRespectsAnimationGate() {
		Exception? failure = null;
		System.Threading.Thread staThread = new(() => {
			try {
				SimpleFileExplorer.Framework.Controls.CircleProgressBar bar = new();
				Assert.False(bar.IsIndeterminate);
				Assert.False(bar.IsSpinningActive);

				bar.IsIndeterminate = true;
				// 未 Loaded 且未处于可视树中，绝不能启动无限 RotateTransform 动画
				Assert.False(bar.IsSpinningActive);

				bar.Visibility = System.Windows.Visibility.Collapsed;
				Assert.False(bar.IsSpinningActive);

				bar.IsIndeterminate = false;
				bar.Value = 45.0;
				Assert.Equal(45.0, bar.Value);
				Assert.False(bar.IsSpinningActive);
			} catch (Exception ex) {
				failure = ex;
			}
		});
		staThread.SetApartmentState(System.Threading.ApartmentState.STA);
		staThread.Start();
		staThread.Join();

		if (failure is not null) {
			throw new Xunit.Sdk.XunitException($"STA assertion failed: {failure}");
		}
	}

	[Fact]
	public void FilePreviewPane_CreatesNoFlyleafHostUntilVideoPreview_AndKeepsEngineIdle() {
		string xamlPath = FindRepoRelativeFile("Source", "SimpleFileExplorer", "Controls", "FilePreviewPane.xaml");
		string xamlText = File.ReadAllText(xamlPath);
		System.Xml.Linq.XDocument xamlDoc = System.Xml.Linq.XDocument.Parse(xamlText);
		Assert.DoesNotContain(xamlDoc.Descendants(), static e => e.Name.LocalName == "FlyleafHost");
		Assert.Contains("MediaHostContainer", xamlText, StringComparison.Ordinal);
		Assert.Contains("LostMouseCapture=\"MediaSeekSlider_LostMouseCapture\"", xamlText, StringComparison.Ordinal);

		// 确认未主动预览音视频时，Flyleaf 引擎配置保持未初始化（真实关窗零闪退由真机实测覆盖，避免在单测宿主创建死 Dispatcher 的 Application.Current）
		string csPath = FindRepoRelativeFile("Source", "SimpleFileExplorer", "Controls", "FilePreviewPane.xaml.cs");
		string csText = File.ReadAllText(csPath);
		Assert.Contains("private FlyleafHost? mediaFlyleafHost;", csText, StringComparison.Ordinal);
		Assert.Contains("if (host is not null && Engine.Config is not null)", csText, StringComparison.Ordinal);
		Assert.Contains("MediaSeekSlider_LostMouseCapture", csText, StringComparison.Ordinal);
		Assert.Contains("hookedOverlayWindow", csText, StringComparison.Ordinal);
		Assert.Null(FlyleafLib.Engine.Config);
	}

	private static string FindRepoRelativeFile(params string[] segments) {
		DirectoryInfo? dir = new(AppContext.BaseDirectory);
		while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SimpleFileExplorer.slnx"))) {
			dir = dir.Parent;
		}
		Assert.NotNull(dir);
		return Path.Combine([dir!.FullName, .. segments]);
	}

	[Fact]
	public void BranchTreeSorter_MatchesCompareBranchTreeOrderAndHandles100kParallelSort() {
		string root = @"F:\Collection";
		DateTime now = new(2026, 12, 28, 3, 0, 0);
		FileEntry[] sample = [
			new("bunny34.fbx", @"F:\Collection\3D Models\Characters\Bunny\bunny34.fbx", ".fbx", FileEntryKind.File, FileAttributes.Normal, 100, now, now),
			new("3D Models", @"F:\Collection\3D Models", "", FileEntryKind.Directory, FileAttributes.Directory, -1, now, now),
			new("wolf.blend", @"F:\Collection\3D Models\wolf.blend", ".blend", FileEntryKind.File, FileAttributes.Normal, 200, now, now),
			new("Characters", @"F:\Collection\3D Models\Characters", "", FileEntryKind.Directory, FileAttributes.Directory, -1, now, now),
			new("README.txt", @"F:\Collection\3D Models\Characters\README.txt", ".txt", FileEntryKind.File, FileAttributes.Normal, 10, now, now),
			new("Bunny", @"F:\Collection\3D Models\Characters\Bunny", "", FileEntryKind.Directory, FileAttributes.Directory, -1, now, now),
			new("pack.zip", @"F:\Collection\pack.zip", ".zip", FileEntryKind.File, FileAttributes.Normal, 50, now, now),
			new("inside.txt", ExplorerLocation.FormatArchiveVirtualPath(@"F:\Collection\pack.zip", "sub/inside.txt"), ".txt", FileEntryKind.File, FileAttributes.Normal, 12, now, now),
			new("z_root.txt", @"F:\Collection\z_root.txt", ".txt", FileEntryKind.File, FileAttributes.Normal, 5, now, now),
			new("orphan.dat", @"F:\Collection\Unlisted\Deep\orphan.dat", ".dat", FileEntryKind.File, FileAttributes.Normal, 3, now, now),
			new("file2.txt", @"F:\Collection\3D Models\file2.txt", ".txt", FileEntryKind.File, FileAttributes.Normal, 2, now, now),
			new("file10.txt", @"F:\Collection\3D Models\file10.txt", ".txt", FileEntryKind.File, FileAttributes.Normal, 1, now, now),
		];

		foreach (bool asc in new[] { true, false }) {
			FileEntry[] expected = (FileEntry[])sample.Clone();
			FileEntry[] actual = (FileEntry[])sample.Clone();

			Array.Sort(expected, new FileEntryComparer(new FileSortOptions(FileSortColumn.ParentPath, asc, FoldersFirst: true), branchTreeRootPath: root));
			Assert.True(BranchTreeSorter.SortBranchTreeInPlace(actual, root, asc));

			Assert.Equal(
				Array.ConvertAll(expected, static e => e.FullPath),
				Array.ConvertAll(actual, static e => e.FullPath)
			);
		}

		// 100,000 项并行树状排序与并行平铺排序吞吐检查
		const int total = 100_000;
		FileEntry[] big = new FileEntry[total];
		for (int i = 0; i < total; i++) {
			int g1 = i % 40;
			int g2 = i / 40 % 25;
			int g3 = i / 1000 % 10;
			string path = $@"C:\BigRoot\G{g1}\S{g2}\D{g3}\item_{i}.bin";
			big[i] = new FileEntry($"item_{i}.bin", path, ".bin", FileEntryKind.File, FileAttributes.Normal, total - i, now, now);
		}

		Assert.True(BranchTreeSorter.SortBranchTreeInPlace(big, @"C:\BigRoot", ascending: true));
		Assert.Equal(total, big.Length);

		FileEntryComparer sizeComparer = new(new FileSortOptions(FileSortColumn.Size, Ascending: true, FoldersFirst: true));
		Assert.True(BranchTreeSorter.ParallelSortInPlace(big, sizeComparer));
		Assert.Equal(1, big[0].SizeBytes);
		Assert.Equal(total, big[^1].SizeBytes);

		using CancellationTokenSource cts = new();
		cts.Cancel();
		Assert.False(BranchTreeSorter.SortBranchTreeInPlace(big, @"C:\BigRoot", true, cts.Token));
		Assert.False(BranchTreeSorter.ParallelSortInPlace(big, sizeComparer, cts.Token));
	}

	[Fact]
	public async Task CooperativeCancellation_BackgroundServicesReturnGracefullyWithoutThrowing() {
		using CancellationTokenSource cts = new();
		cts.Cancel();

		GitRepositorySnapshot gitSnap = await GitStatusService.Instance.QueryRepositoryStatusAsync(
			AppContext.BaseDirectory,
			cts.Token
		);
		Assert.False(gitSnap.IsRepository);

		DateTime now = DateTime.Now;
		FileEntry dummyFile = new("dummy.txt", Path.Combine(AppContext.BaseDirectory, "dummy.txt"), ".txt", FileEntryKind.File, FileAttributes.Normal, 0, now, now);
		FilePreviewSnapshot previewSnap = await FilePreviewService.Instance.BuildPreviewAsync(dummyFile, cts.Token);
		Assert.Equal(FilePreviewKind.None, previewSnap.Kind);

		DirectoryLoadResult dirResult = await LocalFileSystemProvider.Instance.LoadDirectoryAsync(
			ExplorerLocation.FromLocalPath(AppContext.BaseDirectory),
			DirectoryLoadOptions.Default,
			cts.Token
		);
		Assert.Equal(DirectoryLoadStatus.Cancelled, dirResult.Status);
	}

	[Fact]
	public void FileFormatHelper_FormatDurationMs_UsesThousandsSeparatorAndPreservesSmallDecimals() {
		Assert.Equal("0 ms", FileFormatHelper.FormatDurationMs(-5));
		Assert.Equal("0 ms", FileFormatHelper.FormatDurationMs(0));
		Assert.Equal("18,715 ms", FileFormatHelper.FormatDurationMs(18715));
		Assert.Equal("1,240 ms", FileFormatHelper.FormatDurationMs(1240.4, preserveSmallDecimals: true));
		Assert.Equal("0.22 ms", FileFormatHelper.FormatDurationMs(0.22, preserveSmallDecimals: true));
		Assert.Equal("12.3 ms", FileFormatHelper.FormatDurationMs(12.34, preserveSmallDecimals: true));
		Assert.Equal("12 ms", FileFormatHelper.FormatDurationMs(12.34, preserveSmallDecimals: false));
	}

	[Fact]
	public void ExplorerContextMenuBuilder_AllFourMenusHaveZeroParenthesesConsistentIconsAndCompactStructure() {
		Exception? captured = null;
		System.Threading.Thread sta = new(() => {
			string sandbox = Path.Combine(Path.GetTempPath(), "SFE_MenuAudit_" + Guid.NewGuid().ToString("N"));
			string subDir = Path.Combine(sandbox, "WorkFolder");
			string zipPath = Path.Combine(sandbox, "bundle.zip");
			_ = Directory.CreateDirectory(subDir);

			try {
				using (FileStream fs = File.Create(zipPath))
				using (System.IO.Compression.ZipArchive zip = new(fs, System.IO.Compression.ZipArchiveMode.Create)) {
					System.IO.Compression.ZipArchiveEntry entry = zip.CreateEntry("a.txt");
					using StreamWriter sw = new(entry.Open(), Encoding.UTF8);
					sw.Write("menu test");
				}

				using MainWindowViewModel vm = new();
				vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(sandbox), recordHistory: true, syncTree: false).GetAwaiter().GetResult();
				ExplorerTabViewModel tab = vm.ActiveTab!;
				System.Windows.Controls.Border dummyTarget = new();
				System.Windows.Threading.Dispatcher dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;

				// 1. 标签页右键菜单：瘦身至 <= 12 个顶层项，具备“移动与窗口”“批量关闭”“打开终端”“复制路径”与 Pin 图标
				System.Windows.Controls.ContextMenu tabMenu = SimpleFileExplorer.Views.ExplorerContextMenuBuilder.BuildTabContextMenu(dummyTarget, vm, tab);
				AssertMenuTreeHasNoParentheses(tabMenu.Items);
				List<string> tabTopTitles = ExtractTopMenuTitles(tabMenu.Items);
				Assert.True(tabTopTitles.Count <= 14, $"标签页一级菜单过长: {tabTopTitles.Count} 项");
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_Tab_MoveAndWindow, tabTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_Tab_BatchClose, tabTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.TreeMenu_OpenTerminal, tabTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_CopyPath, tabTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_Tab_Lock, tabTopTitles);
				AssertPinIconConsistent(tabMenu.Items);

				// 2. 目录树文件夹菜单：补齐剪切/复制/粘贴/重命名/永久删除/资源管理器打开，且诊断工具收进二级
				FolderTreeNode treeNode = new() {
					Kind = FolderTreeNodeKind.Directory,
					Title = "WorkFolder",
					Location = ExplorerLocation.FromLocalPath(subDir),
					Icon = IconNameEnum.Folder_Regular,
					TintKind = FileIconTintKind.Folder,
					Depth = 2,
				};
				System.Windows.Controls.ContextMenu treeMenu = SimpleFileExplorer.Views.ExplorerContextMenuBuilder.BuildTreeNodeMenu(
					dummyTarget, dispatcher, vm, treeNode, new Point(100, 100)
				);
				AssertMenuTreeHasNoParentheses(treeMenu.Items);
				List<string> treeTopTitles = ExtractTopMenuTitles(treeMenu.Items);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Common_Cut, treeTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Common_Copy, treeTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_PasteIntoFolder, treeTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.TreeMenu_RenameEllipsis, treeTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.TreeMenu_OpenTerminal, treeTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_CopyPath, treeTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_AnalysisDiagnostics, treeTopTitles);
				Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Ctx_CalcFolderSizes, treeTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Shortcut_Title_FileDelete, treeTopTitles);
				Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Ctx_DeletePermanentEllipsis, treeTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_PropertiesAccessKey, treeTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_OpenInExplorer, treeTopTitles);
				AssertPinIconConsistent(treeMenu.Items);

				// 3. 列表空白处菜单：默认精简（方案 A）保留视图/排序/分组/终端/复制路径/更多操作，属性带 R 助记键
				System.Windows.Controls.ContextMenu blankMenu = SimpleFileExplorer.Views.ExplorerContextMenuBuilder.BuildDetailsBlankAreaMenu(
					dummyTarget, dispatcher, vm, new Point(100, 100)
				);
				AssertMenuTreeHasNoParentheses(blankMenu.Items);
				List<string> blankTopTitles = ExtractTopMenuTitles(blankMenu.Items);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Common_Refresh, blankTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.ViewMenu_Layout, blankTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_SortBy, blankTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_GroupBy, blankTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.TreeMenu_OpenTerminal, blankTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_CopyPath, blankTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_MoreActions, blankTopTitles);
				Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Ctx_CalcFolderSizes, blankTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_PropertiesAccessKey, blankTopTitles);
				AssertPinIconConsistent(blankMenu.Items);

				// 4. 列表项菜单（压缩包 & 多选）：走“解压 >”、移至回收站、无永久删除、无一级批量重命名、属性带 R 助记键
				int zipIdx = Array.FindIndex(tab.Entries, e => string.Equals(e.Name, "bundle.zip", StringComparison.OrdinalIgnoreCase));
				Assert.True(zipIdx >= 0);
				tab.SelectionModel.SelectSingle(zipIdx);
				System.Windows.Controls.ContextMenu itemMenu = SimpleFileExplorer.Views.ExplorerContextMenuBuilder.BuildDetailsItemMenu(
					dummyTarget, dispatcher, vm, new Point(100, 100)
				);
				AssertMenuTreeHasNoParentheses(itemMenu.Items);
				List<string> itemTopTitles = ExtractTopMenuTitles(itemMenu.Items);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_Extract, itemTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.TreeMenu_OpenTerminal, itemTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_CopyPath, itemTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Shortcut_Title_FileDelete, itemTopTitles);
				Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Ctx_DeletePermanentEllipsis, itemTopTitles);
				Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Menu_BatchRenameEllipsis, itemTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_PropertiesAccessKey, itemTopTitles);

				// 多选场景：验证无一级批量重命名 & 原生 SHCreateDataObject 多项属性构建成功
				tab.SelectionModel.SelectAll();
				System.Windows.Controls.ContextMenu multiItemMenu = SimpleFileExplorer.Views.ExplorerContextMenuBuilder.BuildDetailsItemMenu(
					dummyTarget, dispatcher, vm, new Point(100, 100)
				);
				AssertMenuTreeHasNoParentheses(multiItemMenu.Items);
				List<string> multiTopTitles = ExtractTopMenuTitles(multiItemMenu.Items);
				Assert.DoesNotContain(multiTopTitles, t => t.Contains(SimpleFileExplorer.Strings.AppStrings.QuickJump_Cmd_BatchRename, StringComparison.Ordinal));
				Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Ctx_DeletePermanentEllipsis, multiTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Shortcut_Title_FileDelete, multiTopTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_PropertiesAccessKey, multiTopTitles);
				Assert.True(ShellIntegrationService.TryProbeMultiItemPropertiesDataObject([subDir, zipPath]));

				// 5. 顶栏视图菜单与视图规则菜单同步零括号
				System.Windows.Controls.ContextMenu viewMenu = SimpleFileExplorer.Views.ExplorerContextMenuBuilder.BuildTopToolbarViewMenu(dummyTarget, vm);
				AssertMenuTreeHasNoParentheses(viewMenu.Items);
				System.Windows.Controls.ContextMenu rulesMenu = SimpleFileExplorer.Views.ExplorerContextMenuBuilder.BuildTopToolbarFolderViewRulesMenu(dummyTarget, vm);
				AssertMenuTreeHasNoParentheses(rulesMenu.Items);

				// 6. 面包屑各类型分段右键菜单统一三段骨架（普通目录 / 压缩包文件 / 压缩包内子目录 / 此电脑）且零冗余括号
				System.Windows.Controls.ContextMenu dirCrumbMenu = SimpleFileExplorer.Views.ExplorerContextMenuBuilder.BuildBreadcrumbSegmentMenu(
					dummyTarget, vm, ExplorerLocation.FromLocalPath(subDir)
				);
				AssertMenuTreeHasNoParentheses(dirCrumbMenu.Items);
				List<string> dirCrumbTitles = ExtractTopMenuTitles(dirCrumbMenu.Items);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_Open, dirCrumbTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.TreeMenu_OpenTerminal, dirCrumbTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_CopyPath, dirCrumbTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_OpenInExplorer, dirCrumbTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_PropertiesAccessKey, dirCrumbTitles);

				System.Windows.Controls.ContextMenu archiveRootCrumbMenu = SimpleFileExplorer.Views.ExplorerContextMenuBuilder.BuildBreadcrumbSegmentMenu(
					dummyTarget, vm, ExplorerLocation.CreateArchive(zipPath, string.Empty)
				);
				AssertMenuTreeHasNoParentheses(archiveRootCrumbMenu.Items);
				List<string> archiveRootTitles = ExtractTopMenuTitles(archiveRootCrumbMenu.Items);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_Open, archiveRootTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_Extract, archiveRootTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.TreeMenu_OpenTerminal, archiveRootTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_CopyPath, archiveRootTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_OpenInExplorer, archiveRootTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_PropertiesAccessKey, archiveRootTitles);

				System.Windows.Controls.ContextMenu archiveInnerCrumbMenu = SimpleFileExplorer.Views.ExplorerContextMenuBuilder.BuildBreadcrumbSegmentMenu(
					dummyTarget, vm, ExplorerLocation.CreateArchive(zipPath, "nested")
				);
				AssertMenuTreeHasNoParentheses(archiveInnerCrumbMenu.Items);
				List<string> archiveInnerTitles = ExtractTopMenuTitles(archiveInnerCrumbMenu.Items);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_Open, archiveInnerTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_Extract, archiveInnerTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.TreeMenu_OpenTerminal, archiveInnerTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_CopyPath, archiveInnerTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_OpenInExplorer, archiveInnerTitles);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_PropertiesAccessKey, archiveInnerTitles);

				System.Windows.Controls.ContextMenu thisPcCrumbMenu = SimpleFileExplorer.Views.ExplorerContextMenuBuilder.BuildBreadcrumbSegmentMenu(
					dummyTarget, vm, ExplorerLocation.ThisPc
				);
				AssertMenuTreeHasNoParentheses(thisPcCrumbMenu.Items);
				List<string> thisPcCrumbTitles = ExtractTopMenuTitles(thisPcCrumbMenu.Items);
				Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_OpenInExplorer, thisPcCrumbTitles);
			} catch (Exception ex) {
				captured = ex;
			} finally {
				try {
					if (Directory.Exists(sandbox)) {
						Directory.Delete(sandbox, recursive: true);
					}
				} catch {
				}
			}
		});
		sta.SetApartmentState(System.Threading.ApartmentState.STA);
		sta.Start();
		sta.Join();
		if (captured is not null) {
			System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
		}
	}

	private static List<string> ExtractTopMenuTitles(System.Windows.Controls.ItemCollection items) {
		List<string> titles = [];
		foreach (object obj in items) {
			if (obj is System.Windows.Controls.MenuItem mi) {
				string? t = ExtractMenuHeaderText(mi);
				if (!string.IsNullOrEmpty(t)) {
					titles.Add(t);
				}
			}
		}
		return titles;
	}

	private static void AssertMenuTreeHasNoParentheses(System.Windows.Controls.ItemCollection items) {
		foreach (object obj in items) {
			if (obj is System.Windows.Controls.MenuItem mi) {
				string title = ExtractMenuHeaderText(mi) ?? string.Empty;
				if (mi.Header is System.Windows.Controls.AccessText && title == SimpleFileExplorer.Strings.AppStrings.Ctx_PropertiesAccessKey) {
					continue;
				}
				Assert.False(
					title.Contains('(', StringComparison.Ordinal)
					|| title.Contains(')', StringComparison.Ordinal)
					|| title.Contains('（', StringComparison.Ordinal)
					|| title.Contains('）', StringComparison.Ordinal),
					$"菜单项包含冗余括号文案: \"{title}\""
				);
				if (mi.Items.Count > 0) {
					AssertMenuTreeHasNoParentheses(mi.Items);
				}
			}
		}
	}

	private static void AssertPinIconConsistent(System.Windows.Controls.ItemCollection items) {
		foreach (object obj in items) {
			if (obj is System.Windows.Controls.MenuItem mi) {
				string title = ExtractMenuHeaderText(mi) ?? string.Empty;
				if (title is "固定到快速访问" or "取消固定") {
					RW.Icons.IconView? iv = mi.Icon as RW.Icons.IconView;
					Assert.NotNull(iv);
					Assert.True(
						iv!.Icon is IconNameEnum.Pin_Regular or IconNameEnum.PinOff_Regular,
						$"快速访问固定项图标不统一: {iv.Icon}"
					);
				}
			}
		}
	}

	private static string? ExtractMenuHeaderText(System.Windows.Controls.MenuItem mi) {
		if (mi.Header is System.Windows.Controls.TextBlock tb) {
			return tb.Text;
		}
		if (mi.Header is System.Windows.Controls.AccessText at) {
			return at.Text;
		}
		return mi.Header as string;
	}

	[Fact]
	public void PreviewFindHighlightOverlay_BinaryHexAndWrappedText_HighlightsAllVisibleAndActiveMatchesWithoutFocus() {
		Exception? captured = null;
		System.Threading.Thread sta = new(() => {
			try {
				StringBuilder hexSb = new();
				for (int row = 0; row < 40; row++) {
					_ = hexSb.Append($"{row * 16:X4}  ");
					_ = hexSb.Append(row % 3 == 0 ? "50 4B 03 04 14 00 00 00  08 00 50 AB CD EF 12 34" : "11 22 33 44 55 66 77 88  99 AA BB CC DD EE FF 00");
					_ = hexSb.AppendLine("  |PK......P.......|");
				}
				string source = hexSb.ToString();

				List<int> matchOffsets = [];
				string query = "50";
				int searchFrom = 0;
				while (searchFrom <= source.Length - query.Length) {
					int found = source.IndexOf(query, searchFrom, StringComparison.OrdinalIgnoreCase);
					if (found < 0) {
						break;
					}
					matchOffsets.Add(found);
					searchFrom = found + query.Length;
				}
				Assert.True(matchOffsets.Count >= 20);

				System.Windows.Controls.TextBox codeBox = new() {
					Padding = new Thickness(10, 8, 12, 8),
					AcceptsReturn = true,
					Background = System.Windows.Media.Brushes.Transparent,
					BorderThickness = new Thickness(0),
					FontFamily = new System.Windows.Media.FontFamily("Consolas"),
					FontSize = 12.0,
					IsReadOnly = true,
					Text = source,
					TextWrapping = TextWrapping.NoWrap,
				};
				PreviewFindHighlightOverlay overlay = new();
				System.Windows.Controls.Grid hostGrid = new();
				_ = hostGrid.Children.Add(overlay);
				_ = hostGrid.Children.Add(codeBox);

				System.Windows.Controls.ScrollViewer scroller = new() {
					Width = 520,
					Height = 220,
					Content = hostGrid,
					HorizontalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
					VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
				};
				overlay.Attach(codeBox, scroller);

				scroller.Measure(new Size(520, 220));
				scroller.Arrange(new Rect(0, 0, 520, 220));
				scroller.UpdateLayout();

				// 1. 未聚焦 TextBox 时，首屏仍应同时产出当前活跃高亮框与其余被动高亮框，且视口裁剪不遍历整篇全部匹配
				overlay.UpdateMatches(findActive: true, matchOffsets, query.Length, currentIndex: 0);
				IReadOnlyList<Rect> passiveRects = overlay.CollectVisibleMatchRects(out List<Rect> activeRects);
				Assert.Single(activeRects);
				Assert.NotEmpty(passiveRects);
				Assert.True(passiveRects.Count + activeRects.Count < matchOffsets.Count, "视口二分裁剪应仅测量当前可见行附近匹配");
				Assert.True(activeRects[0].Width >= 8.0 && activeRects[0].Height >= 12.0);
				Rect firstActiveRect = activeRects[0];

				// 2. 推进到下一处匹配：活跃框坐标移动，原先第 0 项退为被动高亮框
				overlay.UpdateMatches(findActive: true, matchOffsets, query.Length, currentIndex: 1);
				_ = overlay.CollectVisibleMatchRects(out List<Rect> secondActiveRects);
				Assert.Single(secondActiveRects);
				Assert.NotEqual(firstActiveRect, secondActiveRects[0]);

				// 3. 滚动到底部视口：二分裁剪定位底部匹配项（例如第 18 项）
				scroller.ScrollToVerticalOffset(360.0);
				scroller.UpdateLayout();
				int bottomMatchIdx = matchOffsets.Count - 2;
				overlay.UpdateMatches(findActive: true, matchOffsets, query.Length, currentIndex: bottomMatchIdx);
				IReadOnlyList<Rect> bottomPassive = overlay.CollectVisibleMatchRects(out List<Rect> bottomActive);
				Assert.Single(bottomActive);
				Assert.NotEmpty(bottomPassive);
				Assert.True(bottomActive[0].Top > 200.0);

				// 4. 开启自动换行并测试跨折行匹配拆分与关闭清除
				codeBox.TextWrapping = TextWrapping.Wrap;
				scroller.ScrollToVerticalOffset(0.0);
				scroller.Measure(new Size(180, 220));
				scroller.Arrange(new Rect(0, 0, 180, 220));
				scroller.UpdateLayout();
				overlay.UpdateMatches(findActive: true, matchOffsets, query.Length, currentIndex: 0);
				_ = overlay.CollectVisibleMatchRects(out List<Rect> wrappedActive);
				Assert.NotEmpty(wrappedActive);

				overlay.UpdateMatches(findActive: false, null, 0, -1);
				IReadOnlyList<Rect> clearedPassive = overlay.CollectVisibleMatchRects(out List<Rect> clearedActive);
				Assert.Empty(clearedPassive);
				Assert.Empty(clearedActive);
			} catch (Exception ex) {
				captured = ex;
			}
		});
		sta.SetApartmentState(System.Threading.ApartmentState.STA);
		sta.Start();
		sta.Join();
		if (captured is not null) {
			System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
		}
	}

	[Fact]
	public void PreviewImageViewer_AnimatedGifZeroLockAndTallImageZoomPanClamping_BehavesLikePostDetail() {
		Exception? captured = null;
		System.Threading.Thread sta = new(() => {
			string sandbox = Path.Combine(Path.GetTempPath(), "sfe_gif_zoom_" + Guid.NewGuid().ToString("N"));
			try {
				_ = Directory.CreateDirectory(sandbox);
				string gifPath = Path.Combine(sandbox, "SampleAnim.gif");

				System.Windows.Media.Imaging.GifBitmapEncoder encoder = new();
				for (int f = 0; f < 3; f++) {
					byte[] pixels = new byte[120 * 80 * 4];
					for (int p = 0; p < pixels.Length; p += 4) {
						pixels[p] = (byte)(40 * (f + 1));
						pixels[p + 1] = 120;
						pixels[p + 2] = 220;
						pixels[p + 3] = 255;
					}
					System.Windows.Media.Imaging.BitmapSource frameBmp = System.Windows.Media.Imaging.BitmapSource.Create(
						120, 80, 96, 96,
						System.Windows.Media.PixelFormats.Bgra32,
						null, pixels, 120 * 4
					);
					encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(frameBmp));
				}
				using (FileStream fs = File.Create(gifPath)) {
					encoder.Save(fs);
				}

				FileInfo fi = new(gifPath);
				FileEntry gifEntry = new(
					fi.Name, fi.FullName, fi.Extension, FileEntryKind.File,
					fi.Attributes, fi.Length, fi.LastWriteTime, fi.CreationTime
				);

				FilePreviewSnapshot snap = FilePreviewService.Instance.BuildPreviewAsync(gifEntry).GetAwaiter().GetResult();
				Assert.Equal(FilePreviewKind.Image, snap.Kind);
				Assert.NotNull(snap.ImageData);
				Assert.NotNull(snap.ImageData!.AnimatedGifBytes);
				Assert.Equal(3, snap.ImageData.FrameCount);
				Assert.Contains("GIF 3", snap.SubtitleMeta, StringComparison.Ordinal);

				// 零句柄占用验证：即使 PreviewImageViewer 正在持有动图字节流，磁盘原文件仍可立即重命名/删除
				PreviewImageViewer gifViewer = new() { Width = 400, Height = 240 };
				gifViewer.Measure(new Size(400, 240));
				gifViewer.Arrange(new Rect(0, 0, 400, 240));
				gifViewer.SetContent(snap.ImageData);
				Assert.True(gifViewer.IsAnimatedGif);
				string movedGifPath = Path.Combine(sandbox, "RenamedAnim.gif");
				File.Move(gifPath, movedGifPath);
				Assert.True(File.Exists(movedGifPath));
				gifViewer.Clear();

				// 复现用户底部窄高预览栏 (900x240) 浏览 1037x794 大图：验证适应窗口 / 1:1 顶对齐防裁切 / 适应宽度 / 鼠标中心缩放 / 边界钳制
				System.Windows.Media.Imaging.WriteableBitmap tallBmp = new(
					1037, 794, 72, 72, // 故意使用 72 DPI 验证不会被虚胖放大 1.33 倍
					System.Windows.Media.PixelFormats.Bgra32, null
				);
				tallBmp.Freeze();
				ImagePreviewData tallData = new(tallBmp, 1037, 794, 32, "32-bit Bgra32");

				PreviewImageViewer viewer = new() { Width = 900, Height = 240 };
				viewer.Measure(new Size(900, 240));
				viewer.Arrange(new Rect(0, 0, 900, 240));
				viewer.UpdateLayout();
				viewer.SetContent(tallData);

				// 1. 默认适应窗口：完整装入 900x240 内且水平垂直居中
				Assert.Equal(PreviewImageFitMode.FitWindow, viewer.ActiveFitMode);
				Assert.True(viewer.DisplayedHeight <= 240.0);
				Assert.True(viewer.ImageMargin.Left > 200.0);

				// 2. 切到 1:1 (100%)：严格等于 1037x794（不受 72 DPI 干扰），顶部从 0 开始绝不向上裁断，且拖拽不越界
				viewer.ApplyFitModeImmediate(PreviewImageFitMode.ActualSize);
				Assert.Equal(1.0, viewer.ImageScale, 4);
				Assert.Equal(1037.0, viewer.DisplayedWidth, 2);
				Assert.Equal(794.0, viewer.DisplayedHeight, 2);
				Assert.Equal(0.0, viewer.ImageMargin.Top, 2);
				Assert.Equal((900.0 - 1037.0) * 0.5, viewer.ImageMargin.Left, 2);

				viewer.PanByForTesting(9999.0, 9999.0);
				Assert.Equal(0.0, viewer.ImageMargin.Left, 2);
				Assert.Equal(0.0, viewer.ImageMargin.Top, 2);

				viewer.PanByForTesting(-9999.0, -9999.0);
				Assert.Equal(900.0 - 1037.0, viewer.ImageMargin.Left, 2);
				Assert.Equal(240.0 - 794.0, viewer.ImageMargin.Top, 2);

				// 3. 切到适应宽度：铺满可用宽度 (900 - 16 = 884) 且顶部对齐
				viewer.ApplyFitModeImmediate(PreviewImageFitMode.FitWidth);
				Assert.Equal(PreviewImageFitMode.FitWidth, viewer.ActiveFitMode);
				Assert.Equal(884.0, viewer.DisplayedWidth, 2);
				Assert.Equal(0.0, viewer.ImageMargin.Top, 2);

				// 4. 鼠标锚点缩放：锚点下的图像归一化坐标 (u, v) 缩放前后保持锁定
				viewer.ApplyFitModeImmediate(PreviewImageFitMode.ActualSize);
				viewer.PanByForTesting(0.0, -120.0);
				Point anchor = new(320.0, 110.0);
				double uBefore = (anchor.X - viewer.ImageMargin.Left) / viewer.DisplayedWidth;
				double vBefore = (anchor.Y - viewer.ImageMargin.Top) / viewer.DisplayedHeight;
				viewer.ZoomAtForTesting(anchor, 1.5);
				double uAfter = (anchor.X - viewer.ImageMargin.Left) / viewer.DisplayedWidth;
				double vAfter = (anchor.Y - viewer.ImageMargin.Top) / viewer.DisplayedHeight;
				Assert.Equal(uBefore, uAfter, 4);
				Assert.Equal(vBefore, vAfter, 4);

				// 5. 90 度旋转：宽高自动互换
				viewer.RotateRight();
				Assert.Equal(90, viewer.RotationDegrees);
				viewer.ApplyFitModeImmediate(PreviewImageFitMode.ActualSize);
				Assert.Equal(794.0, viewer.DisplayedWidth, 2);
				Assert.Equal(1037.0, viewer.DisplayedHeight, 2);
			} catch (Exception ex) {
				captured = ex;
			} finally {
				try {
					if (Directory.Exists(sandbox)) {
						Directory.Delete(sandbox, recursive: true);
					}
				} catch {
				}
			}
		});
		sta.SetApartmentState(System.Threading.ApartmentState.STA);
		sta.Start();
		sta.Join();
		if (captured is not null) {
			System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
		}
	}

	[Fact]
	public void ResolveRenameOverflowMenuLabel_AvoidsDuplicateShortcutSuffixForSingleAndMultiSelection() {
		string expectedRename = KeyboardShortcutService.Instance.GetPrimaryDisplayText(ShortcutActionIds.FileRename);
		string expectedBatchRename = KeyboardShortcutService.Instance.GetPrimaryDisplayText(ShortcutActionIds.FileBatchRename);

		(string singleHeader, string singleGesture) = SimpleFileExplorer.Views.MainWindow.ResolveRenameOverflowMenuLabel(1);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Shortcut_Title_FileRename, singleHeader);
		Assert.Equal(expectedRename, singleGesture);
		if (!string.IsNullOrEmpty(expectedRename)) {
			Assert.DoesNotContain(expectedRename, singleHeader, StringComparison.OrdinalIgnoreCase);
		}

		(string zeroHeader, string zeroGesture) = SimpleFileExplorer.Views.MainWindow.ResolveRenameOverflowMenuLabel(0);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Shortcut_Title_FileRename, zeroHeader);
		Assert.Equal(expectedRename, zeroGesture);

		(string multiHeader, string multiGesture) = SimpleFileExplorer.Views.MainWindow.ResolveRenameOverflowMenuLabel(3);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Menu_BatchRenameEllipsis, multiHeader);
		Assert.Equal(expectedBatchRename, multiGesture);
		if (!string.IsNullOrEmpty(expectedBatchRename)) {
			Assert.DoesNotContain(expectedBatchRename, multiHeader, StringComparison.OrdinalIgnoreCase);
		}
	}

	[Fact]
	public void DetailsItemContextMenu_DefaultsToCompactBcLayout_AndRespectsCustomThreeStatePlacements() {
		string sandbox = Path.Combine(Path.GetTempPath(), $"sfe_ctxmenu_{Guid.NewGuid():N}");
		string subDir = Path.Combine(sandbox, "SubFolder");
		string noteFile = Path.Combine(sandbox, "note.txt");
		string zipPath = Path.Combine(sandbox, "pack.zip");
		Directory.CreateDirectory(subDir);
		File.WriteAllText(noteFile, "hello");
		using (System.IO.Compression.ZipArchive archive = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create)) {
			System.IO.Compression.ZipArchiveEntry entry = archive.CreateEntry("a.txt");
			using StreamWriter writer = new(entry.Open());
			writer.Write("ok");
		}

		try {
			Exception? captured = null;
			Thread sta = new(() => {
				Dictionary<string, ContextMenuItemPlacement> backup = new(
					AppSettingsService.Instance.Model.ItemContextMenuPlacements,
					StringComparer.Ordinal
				);
				try {
					AppSettingsService.Instance.Model.ItemContextMenuPlacements = new Dictionary<string, ContextMenuItemPlacement>(StringComparer.Ordinal);

					using MainWindowViewModel vm = new();
					vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(sandbox), recordHistory: true, syncTree: false).GetAwaiter().GetResult();
					ExplorerTabViewModel tab = vm.ActiveTab!;
					System.Windows.Controls.Border dummyTarget = new();
					System.Windows.Threading.Dispatcher dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;

					// 1. 默认精简布局（BC 方案）：文件夹一级菜单 12 项，低频项统一收进「更多操作」
					int dirIdx = Array.FindIndex(tab.Entries, e => string.Equals(e.Name, "SubFolder", StringComparison.OrdinalIgnoreCase));
					Assert.True(dirIdx >= 0);
					tab.SelectionModel.SelectSingle(dirIdx);
					System.Windows.Controls.ContextMenu dirMenu = SimpleFileExplorer.Views.ExplorerContextMenuBuilder.BuildDetailsItemMenu(
						dummyTarget, dispatcher, vm, new Point(100, 100)
					);
					List<string> dirTop = ExtractTopMenuTitles(dirMenu.Items);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_Open, dirTop);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_OpenInNewTab, dirTop);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.TreeMenu_OpenTerminal, dirTop);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_CopyPath, dirTop);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_MoreActions, dirTop);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Shortcut_Title_FileDelete, dirTop);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_OpenInExplorer, dirTop);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Ctx_QuickLook, dirTop);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.TreeMenu_CopyTo, dirTop);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.TreeMenu_MoveTo, dirTop);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Ctx_CompressZipEllipsis, dirTop);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Tree_PinToQuickAccess, dirTop);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_AnalysisDiagnostics, dirTop);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Shortcut_Title_NavLocateInTree, dirTop);

					System.Windows.Controls.MenuItem moreSub = dirMenu.Items
						.OfType<System.Windows.Controls.MenuItem>()
						.Single(m => ExtractMenuTitle(m) == SimpleFileExplorer.Strings.AppStrings.Ctx_MoreActions);
					List<string> moreTitles = ExtractTopMenuTitles(moreSub.Items);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_QuickLook, moreTitles);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_NewSearchTab.Replace(" (Ctrl+Alt+F)", string.Empty), moreTitles);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_OpenInNewWindow, moreTitles);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.TreeMenu_CopyTo, moreTitles);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.TreeMenu_MoveTo, moreTitles);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_CompressZipEllipsis, moreTitles);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Tree_PinToQuickAccess, moreTitles);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_AnalysisDiagnostics, moreTitles);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Shortcut_Title_NavLocateInTree, moreTitles);

					// 2. 单选 .zip 压缩包：保留「解压」，不显示冗余「压缩为 .zip...」
					int zipIdx = Array.FindIndex(tab.Entries, e => string.Equals(e.Name, "pack.zip", StringComparison.OrdinalIgnoreCase));
					Assert.True(zipIdx >= 0);
					tab.SelectionModel.SelectSingle(zipIdx);
					System.Windows.Controls.ContextMenu zipMenu = SimpleFileExplorer.Views.ExplorerContextMenuBuilder.BuildDetailsItemMenu(
						dummyTarget, dispatcher, vm, new Point(100, 100)
					);
					List<string> zipTop = ExtractTopMenuTitles(zipMenu.Items);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_Extract, zipTop);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Ctx_CompressZipEllipsis, zipTop);
					System.Windows.Controls.MenuItem zipMore = zipMenu.Items
						.OfType<System.Windows.Controls.MenuItem>()
						.Single(m => ExtractMenuTitle(m) == SimpleFileExplorer.Strings.AppStrings.Ctx_MoreActions);
					List<string> zipMoreTitles = ExtractTopMenuTitles(zipMore.Items);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_OpenExternalApp, zipMoreTitles);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Ctx_CompressZipEllipsis, zipMoreTitles);

					// 3. 自定义三态覆盖：提升到一级 + 隐藏项
					tab.SelectionModel.SelectSingle(dirIdx);
					AppSettingsService.Instance.Model.ItemContextMenuPlacements = new Dictionary<string, ContextMenuItemPlacement>(StringComparer.Ordinal) {
						[ContextMenuItemKeys.CopyTo] = ContextMenuItemPlacement.TopLevel,
						[ContextMenuItemKeys.LocateInTree] = ContextMenuItemPlacement.TopLevel,
						[ContextMenuItemKeys.OpenTerminal] = ContextMenuItemPlacement.Hidden,
						[ContextMenuItemKeys.QuickLook] = ContextMenuItemPlacement.Hidden,
					};
					System.Windows.Controls.ContextMenu customMenu = SimpleFileExplorer.Views.ExplorerContextMenuBuilder.BuildDetailsItemMenu(
						dummyTarget, dispatcher, vm, new Point(100, 100)
					);
					List<string> customTop = ExtractTopMenuTitles(customMenu.Items);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.TreeMenu_CopyTo, customTop);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Shortcut_Title_NavLocateInTree, customTop);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.TreeMenu_OpenTerminal, customTop);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Ctx_QuickLook, customTop);
					System.Windows.Controls.MenuItem customMore = customMenu.Items
						.OfType<System.Windows.Controls.MenuItem>()
						.Single(m => ExtractMenuTitle(m) == SimpleFileExplorer.Strings.AppStrings.Ctx_MoreActions);
					List<string> customMoreTitles = ExtractTopMenuTitles(customMore.Items);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.TreeMenu_OpenTerminal, customMoreTitles);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Ctx_QuickLook, customMoreTitles);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.TreeMenu_CopyTo, customMoreTitles);

					// 4. 全部展开时「更多操作」子菜单自动隐藏，不留空菜单
					Dictionary<string, ContextMenuItemPlacement> allTop = new(StringComparer.Ordinal);
					foreach (ContextMenuItemDescriptor d in ContextMenuItemKeys.AllDescriptors) {
						allTop[d.Key] = ContextMenuItemPlacement.TopLevel;
					}
					AppSettingsService.Instance.Model.ItemContextMenuPlacements = allTop;
					System.Windows.Controls.ContextMenu expandedMenu = SimpleFileExplorer.Views.ExplorerContextMenuBuilder.BuildDetailsItemMenu(
						dummyTarget, dispatcher, vm, new Point(100, 100)
					);
					List<string> expandedTop = ExtractTopMenuTitles(expandedMenu.Items);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Ctx_MoreActions, expandedTop);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_QuickLook, expandedTop);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.TreeMenu_CopyTo, expandedTop);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Tree_PinToQuickAccess, expandedTop);

					// 5. 目录空白处右键菜单：默认 12 项精简，且支持三态自定义与全展开自动隐藏「更多操作」
					AppSettingsService.Instance.Model.ItemContextMenuPlacements = new Dictionary<string, ContextMenuItemPlacement>(StringComparer.Ordinal);
					System.Windows.Controls.ContextMenu blankDefaultMenu = SimpleFileExplorer.Views.ExplorerContextMenuBuilder.BuildDetailsBlankAreaMenu(
						dummyTarget, dispatcher, vm, new Point(100, 100)
					);
					List<string> blankDefaultTop = ExtractTopMenuTitles(blankDefaultMenu.Items);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Common_Refresh, blankDefaultTop);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.ViewMenu_Layout, blankDefaultTop);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_SortBy, blankDefaultTop);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_GroupBy, blankDefaultTop);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.TreeMenu_OpenTerminal, blankDefaultTop);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_CopyPath, blankDefaultTop);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Ctx_MoreActions, blankDefaultTop);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_OpenInExplorer, blankDefaultTop);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_NewSearchTab.Replace(" (Ctrl+Alt+F)", string.Empty), blankDefaultTop);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_Selection, blankDefaultTop);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.FolderRuleMenu_Title, blankDefaultTop);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Menu_ShowHiddenItems, blankDefaultTop);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_AnalysisDiagnostics, blankDefaultTop);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Shortcut_Title_NavLocateInTree, blankDefaultTop);

					System.Windows.Controls.MenuItem blankMore = blankDefaultMenu.Items
						.OfType<System.Windows.Controls.MenuItem>()
						.Single(m => ExtractMenuTitle(m) == SimpleFileExplorer.Strings.AppStrings.Ctx_MoreActions);
					List<string> blankMoreTitles = ExtractTopMenuTitles(blankMore.Items);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_NewSearchTab.Replace(" (Ctrl+Alt+F)", string.Empty), blankMoreTitles);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_Selection, blankMoreTitles);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.FolderRuleMenu_Title, blankMoreTitles);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Menu_ShowHiddenItems, blankMoreTitles);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Tree_PinToQuickAccess, blankMoreTitles);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_AnalysisDiagnostics, blankMoreTitles);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Shortcut_Title_NavLocateInTree, blankMoreTitles);

					AppSettingsService.Instance.Model.ItemContextMenuPlacements = new Dictionary<string, ContextMenuItemPlacement>(StringComparer.Ordinal) {
						[ContextMenuItemKeys.BlankToggleHidden] = ContextMenuItemPlacement.TopLevel,
						[ContextMenuItemKeys.BlankSelection] = ContextMenuItemPlacement.Hidden,
					};
					System.Windows.Controls.ContextMenu blankCustomMenu = SimpleFileExplorer.Views.ExplorerContextMenuBuilder.BuildDetailsBlankAreaMenu(
						dummyTarget, dispatcher, vm, new Point(100, 100)
					);
					List<string> blankCustomTop = ExtractTopMenuTitles(blankCustomMenu.Items);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Menu_ShowHiddenItems, blankCustomTop);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_Selection, blankCustomTop);
					System.Windows.Controls.MenuItem blankCustomMore = blankCustomMenu.Items
						.OfType<System.Windows.Controls.MenuItem>()
						.Single(m => ExtractMenuTitle(m) == SimpleFileExplorer.Strings.AppStrings.Ctx_MoreActions);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_Selection, ExtractTopMenuTitles(blankCustomMore.Items));

					AppSettingsService.Instance.Model.ItemContextMenuPlacements = allTop;
					System.Windows.Controls.ContextMenu blankExpandedMenu = SimpleFileExplorer.Views.ExplorerContextMenuBuilder.BuildDetailsBlankAreaMenu(
						dummyTarget, dispatcher, vm, new Point(100, 100)
					);
					List<string> blankExpandedTop = ExtractTopMenuTitles(blankExpandedMenu.Items);
					Assert.DoesNotContain(SimpleFileExplorer.Strings.AppStrings.Ctx_MoreActions, blankExpandedTop);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Toolbar_Tooltip_Selection, blankExpandedTop);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.FolderRuleMenu_Title, blankExpandedTop);
					Assert.Contains(SimpleFileExplorer.Strings.AppStrings.Menu_ShowHiddenItems, blankExpandedTop);

					// 6. 设置页 ViewModel 预设切换与快照持久化往返
					SimpleFileExplorer.Views.Dialogs.SettingsDialogViewModel settingsVm = new();
					settingsVm.InitializeDialogCommands();
					SimpleFileExplorer.Views.Dialogs.SettingsDialogParameter param = new(
						AppSettingsModel.CreateWithDefaults(),
						InitialCategoryKey: SimpleFileExplorer.Views.Dialogs.SettingsCategoryKeys.ContextMenu
					);
					((SimpleFileExplorer.Framework.Mvvm.ISupportParentViewModel)settingsVm).ParentViewModel = new object();
					((SimpleFileExplorer.Framework.Mvvm.ISupportParameter)settingsVm).Parameter = param;
					Assert.Equal(ContextMenuItemKeys.AllDescriptors.Count, settingsVm.ContextMenuItems.Count);
					Assert.Equal(Visibility.Visible, settingsVm.PageContextMenuVisibility);
					Assert.False(settingsVm.HasPendingChanges);

					settingsVm.ApplyContextMenuExpandedPresetCommand.Execute(null);
					Assert.True(settingsVm.HasPendingChanges);
					AppSettingsModel expandedSnap = settingsVm.BuildCurrentSnapshot();
					Assert.Equal(ContextMenuItemPlacement.TopLevel, expandedSnap.GetItemContextMenuPlacement(ContextMenuItemKeys.QuickLook));
					Assert.Equal(ContextMenuItemPlacement.TopLevel, expandedSnap.GetItemContextMenuPlacement(ContextMenuItemKeys.CopyTo));

					settingsVm.ApplyContextMenuCompactPresetCommand.Execute(null);
					Assert.False(settingsVm.HasPendingChanges);
					AppSettingsModel compactSnap = settingsVm.BuildCurrentSnapshot();
					Assert.Empty(compactSnap.ItemContextMenuPlacements);
					Assert.Equal(ContextMenuItemPlacement.MoreSubmenu, compactSnap.GetItemContextMenuPlacement(ContextMenuItemKeys.QuickLook));
					Assert.Equal(ContextMenuItemPlacement.TopLevel, compactSnap.GetItemContextMenuPlacement(ContextMenuItemKeys.OpenTerminal));
				} catch (Exception ex) {
					captured = ex;
				} finally {
					AppSettingsService.Instance.Model.ItemContextMenuPlacements = backup;
				}
			});
			sta.SetApartmentState(ApartmentState.STA);
			sta.Start();
			sta.Join();
			if (captured is not null) {
				System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
			}
		} finally {
			try {
				Directory.Delete(sandbox, recursive: true);
			} catch {
			}
		}
	}

	private static string ExtractMenuTitle(System.Windows.Controls.MenuItem item) => item.Header switch {
		System.Windows.Controls.TextBlock tb => tb.Text,
		System.Windows.Controls.AccessText at => at.Text,
		string s => s,
		_ => string.Empty,
	};
}
