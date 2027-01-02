using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Views.Dialogs;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class ColorFilterAndTreeTests {
	[Fact]
	public void DefaultRules_AllCompileValidlyAndRespectFirstMatchPriority() {
		List<ColorFilterRuleModel> defaults = ColorFilterRuleModel.CreateDefaultRules();
		Assert.Equal(18, defaults.Count);

		foreach (ColorFilterRuleModel rule in defaults) {
			Assert.False(string.IsNullOrWhiteSpace(rule.Name), $"默认规则缺少独立名称: {rule.Expression}");
			Assert.DoesNotContain("//", rule.Expression, StringComparison.Ordinal);
			CompiledColorFilterExpression compiled = ColorFilterExpressionCompiler.Compile(rule.Expression);
			Assert.True(compiled.IsValid, $"默认规则编译失败: {rule.Expression} -> {compiled.ErrorMessage}");
		}

		DateTime now = new(2026, 12, 26, 22, 0, 0);
		AppSettingsModel settings = AppSettingsModel.CreateWithDefaults();
		FileNameColorFilterService.Instance.InvalidateCompiledRules();

		// 1. 超长路径命中第 1 条（白字 #FFFFFF + 红底胶囊 #D94235）
		string longPath = @"D:\Repo\" + new string('x', 260) + ".bat";
		FileEntry overlongBat = new("long.bat", longPath, ".bat", FileEntryKind.File, FileAttributes.Normal, 128, now, now);
		ResolvedColorFilterStyle overlongStyle = FileNameColorFilterService.Instance.ResolveEntryStyle(in overlongBat, settings, isDarkSurface: true, now);
		Assert.True(overlongStyle.IsMatched);
		Assert.NotNull(overlongStyle.BackgroundBrush);
		Assert.Equal(Color.FromRgb(0xD9, 0x42, 0x35), overlongStyle.BackgroundBrush!.Color);
		Assert.Equal(Color.FromRgb(0xFF, 0xFF, 0xFF), overlongStyle.ForegroundBrush!.Color);

		// 2. 0 字节 .txt 命中 size:0（排在 *.txt 之前）
		FileEntry emptyTxt = new("zero.txt", @"D:\Repo\zero.txt", ".txt", FileEntryKind.File, FileAttributes.Normal, 0, now, now);
		ResolvedColorFilterStyle zeroStyle = FileNameColorFilterService.Instance.ResolveEntryStyle(in emptyTxt, settings, isDarkSurface: true, now);
		Assert.True(zeroStyle.IsMatched);
		Assert.Equal(Color.FromRgb(0x38, 0xBD, 0xF8), zeroStyle.ForegroundBrush!.Color);

		// 3. 普通 .bat 命中 *.exe; *.bat; *.cmd; *.ps1; *.msi
		FileEntry batEntry = new("Build.bat", @"D:\Repo\Build.bat", ".bat", FileEntryKind.File, FileAttributes.Normal, 2048, now, now);
		ResolvedColorFilterStyle batStyle = FileNameColorFilterService.Instance.ResolveEntryStyle(in batEntry, settings, isDarkSurface: true, now);
		Assert.True(batStyle.IsMatched);
		Assert.Null(batStyle.BackgroundBrush);

		// 4. 普通 .cs / .md 不在规则列表中，保持清爽未命中态
		FileEntry csEntry = new("Program.cs", @"D:\Repo\Program.cs", ".cs", FileEntryKind.File, FileAttributes.Normal, 2048, now, now);
		Assert.False(FileNameColorFilterService.Instance.ResolveEntryStyle(in csEntry, settings, isDarkSurface: true, now).IsMatched);
	}

	[Fact]
	public void ExpressionCompiler_EvaluatesCombinatorsNegationRangesRegexAndAge() {
		DateTime now = new(2026, 12, 26, 18, 0, 0);
		ColorFilterEvaluationContext ctx = new(
			NowLocal: now,
			FolderStateResolver: static _ => FolderStructureState.Unknown,
			DirectorySizeResolver: static _ => -1L
		);

		// 复合 AND + 取反 + 容量区间 + 修改时间：普通文件、非隐藏、1MB..50MB、30 分钟内修改
		CompiledColorFilterExpression complex = ColorFilterExpressionCompiler.Compile(
			"type:file !attr:hidden size:1MB..50MB modified:<=30m // 近期大文件"
		);
		Assert.True(complex.IsValid);

		FileEntry hit = new("dump.bin", @"D:\dump.bin", ".bin", FileEntryKind.File, FileAttributes.Normal, 10L * 1024L * 1024L, now.AddMinutes(-12), now);
		FileEntry hiddenMiss = new("dump.bin", @"D:\dump.bin", ".bin", FileEntryKind.File, FileAttributes.Hidden, 10L * 1024L * 1024L, now.AddMinutes(-12), now);
		FileEntry smallMiss = new("dump.bin", @"D:\dump.bin", ".bin", FileEntryKind.File, FileAttributes.Normal, 512L, now.AddMinutes(-12), now);
		FileEntry oldMiss = new("dump.bin", @"D:\dump.bin", ".bin", FileEntryKind.File, FileAttributes.Normal, 10L * 1024L * 1024L, now.AddHours(-3), now);

		Assert.True(complex.IsMatch(in hit, in ctx));
		Assert.False(complex.IsMatch(in hiddenMiss, in ctx));
		Assert.False(complex.IsMatch(in smallMiss, in ctx));
		Assert.False(complex.IsMatch(in oldMiss, in ctx));

		// OR 组合 + 正则匹配
		CompiledColorFilterExpression orExpr = ColorFilterExpressionCompiler.Compile("regex:^release_v\\d+ | ext:slnx;csproj");
		Assert.True(orExpr.IsValid);

		FileEntry relDir = new("release_v2", @"D:\release_v2", string.Empty, FileEntryKind.Directory, FileAttributes.Directory, -1, now, now);
		FileEntry slnxFile = new("App.slnx", @"D:\App.slnx", ".slnx", FileEntryKind.File, FileAttributes.Normal, 100, now, now);
		FileEntry txtFile = new("notes.txt", @"D:\notes.txt", ".txt", FileEntryKind.File, FileAttributes.Normal, 100, now, now);

		Assert.True(orExpr.IsMatch(in relDir, in ctx));
		Assert.True(orExpr.IsMatch(in slnxFile, in ctx));
		Assert.False(orExpr.IsMatch(in txtFile, in ctx));

		// 非法语法给出清晰诊断
		CompiledColorFilterExpression bad = ColorFilterExpressionCompiler.Compile("unknownKey:123");
		Assert.False(bad.IsValid);
		Assert.NotNull(bad.ErrorMessage);
	}

	[Fact]
	public async Task ProbeDirectoryChildFoldersAsync_MatchesFolderEmptyAndLeafExpressions() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_DslFolder_" + Guid.NewGuid().ToString("N"));
		string emptyDir = Path.Combine(sandbox, "EmptyDir");
		string leafDir = Path.Combine(sandbox, "DLLs");
		string branchDir = Path.Combine(sandbox, "Source");

		try {
			_ = Directory.CreateDirectory(emptyDir);
			_ = Directory.CreateDirectory(leafDir);
			_ = Directory.CreateDirectory(Path.Combine(branchDir, "Core"));

			await File.WriteAllBytesAsync(Path.Combine(leafDir, "A.dll"), new byte[64]);

			FileEntry[] entries = [
				new FileEntry("EmptyDir", emptyDir, string.Empty, FileEntryKind.Directory, FileAttributes.Directory, -1, default, default),
				new FileEntry("DLLs", leafDir, string.Empty, FileEntryKind.Directory, FileAttributes.Directory, -1, default, default),
				new FileEntry("Source", branchDir, string.Empty, FileEntryKind.Directory, FileAttributes.Directory, -1, default, default),
			];

			await FileNameColorFilterService.Instance.ProbeDirectoryChildFoldersAsync(entries);

			AppSettingsModel settings = AppSettingsModel.CreateWithDefaults();
			DateTime now = DateTime.Now;

			ResolvedColorFilterStyle emptyStyle = FileNameColorFilterService.Instance.ResolveEntryStyle(in entries[0], settings, isDarkSurface: true, now);
			Assert.True(emptyStyle.IsMatched);
			Assert.True(emptyStyle.IsBold);

			ResolvedColorFilterStyle leafStyle = FileNameColorFilterService.Instance.ResolveEntryStyle(in entries[1], settings, isDarkSurface: true, now);
			Assert.True(leafStyle.IsMatched);
			Assert.False(leafStyle.IsBold);

			ResolvedColorFilterStyle branchStyle = FileNameColorFilterService.Instance.ResolveEntryStyle(in entries[2], settings, isDarkSurface: true, now);
			Assert.False(branchStyle.IsMatched);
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
	public void ColorHexHelper_ThemeContrastAndHsvRoundTripWorkAccurately() {
		Color pureBlue = Color.FromRgb(0x00, 0x00, 0xFF);
		Color boostedOnDark = ColorHexHelper.EnsureReadableOnThemeSurface(pureBlue, isDarkSurface: true);
		ColorHexHelper.RgbToHsl(boostedOnDark, out _, out _, out double darkL);
		Assert.True(darkL >= 0.54);

		Color brightSky = Color.FromRgb(0x7D, 0xD3, 0xFC);
		Color darkenedOnLight = ColorHexHelper.EnsureReadableOnThemeSurface(brightSky, isDarkSurface: false);
		ColorHexHelper.RgbToHsl(darkenedOnLight, out _, out _, out double lightL);
		Assert.True(lightL <= 0.45);

		Color sample = Color.FromRgb(0xD9, 0x46, 0xEF);
		ColorHexHelper.RgbToHsv(sample, out double h, out double s, out double v);
		Color restored = ColorHexHelper.HsvToRgb(h, s, v);
		Assert.InRange(Math.Abs(sample.R - restored.R), 0, 2);
		Assert.InRange(Math.Abs(sample.G - restored.G), 0, 2);
		Assert.InRange(Math.Abs(sample.B - restored.B), 0, 2);
	}

	[Fact]
	public void SettingsCenterAndRuleDialogs_SupportSearchJumpStructuredModesAndLegacyMigration() {
		// 0. 旧版行尾 `// 注释` 自动拆分为独立 Name 与纯净 Expression
		ColorFilterRuleModel legacy = new() {
			Expression = "pathlen:>=260 // 超长路径 (>= 260 字符)",
			TextColorHex = "#FFFFFF",
			BackColorHex = "#D94235",
		};
		legacy.NormalizeInPlace();
		Assert.Equal("超长路径 (>= 260 字符)", legacy.Name);
		Assert.Equal("pathlen:>=260", legacy.Expression);

		SettingsDialogViewModel settingsVm = new();
		Assert.Equal(18, settingsVm.ColorRules.Count);
		Assert.Equal(Visibility.Collapsed, settingsVm.EmptyRulesVisibility);

		// 1. 左侧“跳转到设定...”搜索框实时过滤定位分类
		settingsVm.SearchFilterText = "小方块";
		Assert.Equal(SettingsCategoryKeys.SizeAndSort, settingsVm.SelectedCategoryKey);

		settingsVm.SearchFilterText = string.Empty;
		settingsVm.SelectedCategoryKey = SettingsCategoryKeys.ColorFilters;

		// 2. 规则上下移动、删除与空状态切换
		ColorFilterRuleItemViewModel secondRule = settingsVm.ColorRules[1];
		settingsVm.SelectedColorRule = secondRule;
		Assert.True(settingsVm.CanMoveRuleUp);
		settingsVm.MoveRuleUpCommand.Execute(null);
		Assert.Same(secondRule, settingsVm.ColorRules[0]);

		settingsVm.DeleteRuleCommand.Execute(null);
		Assert.Equal(17, settingsVm.ColorRules.Count);

		while (settingsVm.HasSelectedRule) {
			settingsVm.DeleteRuleCommand.Execute(null);
		}
		Assert.Equal(Visibility.Visible, settingsVm.EmptyRulesVisibility);

		settingsVm.ResetDefaultRulesCommand.Execute(null);
		Assert.Equal(18, settingsVm.ColorRules.Count);
		Assert.Equal(Visibility.Collapsed, settingsVm.EmptyRulesVisibility);

		// 3. 全部 18 条内置规则在编辑弹窗中均自动映射为直观可视化条件模式（无需落入高级 DSL 模式）
		foreach (ColorFilterRuleModel builtIn in ColorFilterRuleModel.CreateDefaultRules()) {
			ColorFilterRuleDialogParameter editParam = new(ExistingRule: builtIn);
			ColorFilterRuleDialogViewModel editVm = new();
			editVm.InitializeDialogCommands();
			((SimpleFileExplorer.Framework.Mvvm.ISupportParentViewModel)editVm).ParentViewModel = new object();
			((SimpleFileExplorer.Framework.Mvvm.ISupportParameter)editVm).Parameter = editParam;

			Assert.NotEqual(RuleConditionMode.CustomExpression, editVm.SelectedConditionMode);
			Assert.Equal(builtIn.Name, editVm.RuleNameInput);
			Assert.Equal(builtIn.Expression, editVm.BuildEffectiveExpression());
		}

		// 4. 新建规则：裸扩展名归一化、切换到高级组合模式自动继承当前条件并提交成功
		ColorFilterRuleDialogParameter createParam = new(ExistingRule: null);
		ColorFilterRuleDialogViewModel ruleVm = new();
		ruleVm.InitializeDialogCommands();
		((SimpleFileExplorer.Framework.Mvvm.ISupportParentViewModel)ruleVm).ParentViewModel = new object();
		((SimpleFileExplorer.Framework.Mvvm.ISupportParameter)ruleVm).Parameter = createParam;

		ruleVm.RuleNameInput = "大型日志文件";
		ruleVm.SelectedConditionMode = RuleConditionMode.Extension;
		ruleVm.ExtensionInput = "log; trace";
		Assert.Equal("*.log; *.trace", ruleVm.BuildEffectiveExpression());

		ruleVm.SelectedConditionMode = RuleConditionMode.CustomExpression;
		Assert.Equal("*.log; *.trace", ruleVm.CustomExpressionInput);
		ruleVm.CustomExpressionInput = "*.log; *.trace size:>=10MB";

		DialogCommandResult confirmRes = new();
		ruleVm.ConfirmCommand.Execute(confirmRes);
		Assert.True(confirmRes.DialogResultFlag);
		Assert.NotNull(createParam.ResultRule);
		Assert.Equal("大型日志文件", createParam.ResultRule!.Name);
		Assert.Equal("*.log; *.trace size:>=10MB", createParam.ResultRule.Expression);
	}

	[Fact]
	public async Task QuickAccessSubtreeExpansion_StaysAnchoredInQuickAccessAndLocatesInRealDriveTree() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_QuickAccessTree_" + Guid.NewGuid().ToString("N"));
		string localDir = Path.Combine(sandbox, "Local");
		string packagesDir = Path.Combine(localDir, "Packages");
		string roamingDir = Path.Combine(sandbox, "Roaming");

		bool pinnedByTest = false;
		try {
			_ = Directory.CreateDirectory(packagesDir);
			_ = Directory.CreateDirectory(roamingDir);

			// 校验默认“在目录树中定位”快捷键 Alt+L 注册成功
			Assert.True(
				KeyboardShortcutService.Instance.TryResolveAction(
					System.Windows.Input.ModifierKeys.Alt,
					System.Windows.Input.Key.L,
					isTextInputFocused: false,
					out string resolvedActionId
				)
			);
			Assert.Equal(ShortcutActionIds.NavLocateInTree, resolvedActionId);

			pinnedByTest = QuickAccessService.Instance.Pin(sandbox, "TestAppDataPin");
			Assert.True(pinnedByTest);

			using ViewModels.FolderTreeController ctrl = new();
			await ctrl.InitializeDrivesAsync();

			ViewModels.FolderTreeNode? pinNode = null;
			foreach (ViewModels.FolderTreeNode candidate in ctrl.QuickAccessRoot.Children) {
				if (string.Equals(candidate.Location.Path, ExplorerLocation.NormalizeLocalPath(sandbox), StringComparison.OrdinalIgnoreCase)) {
					pinNode = candidate;
					break;
				}
			}
			Assert.NotNull(pinNode);
			Assert.True(pinNode!.CanExpand);
			Assert.False(pinNode.IsExpanded);

			// 1. 展开“快速访问”固定项子目录（如 AppData -> Local / Roaming）
			await ctrl.ToggleExpandAsync(pinNode);
			Assert.True(pinNode.IsExpanded);
			Assert.Equal(2, pinNode.Children.Count);

			ViewModels.FolderTreeNode? localChild = null;
			foreach (ViewModels.FolderTreeNode sub in pinNode.Children) {
				if (string.Equals(sub.Title, "Local", StringComparison.OrdinalIgnoreCase)) {
					localChild = sub;
					break;
				}
			}
			Assert.NotNull(localChild);
			Assert.Equal(2, localChild!.Depth);
			Assert.True(ViewModels.FolderTreeController.IsInQuickAccessSubtree(localChild));

			// 2. 点击快速访问节点后，主列表继续下钻（如进入 Local\Packages），左侧树保持驻留在快速访问而不跳往“此电脑”
			ctrl.SelectNode(localChild, scrollIntoView: false);
			await ctrl.SyncToLocationAsync(ExplorerLocation.FromLocalPath(packagesDir), scrollIntoView: true);
			Assert.True(ViewModels.FolderTreeController.IsInQuickAccessSubtree(ctrl.SelectedNode));
			Assert.Same(localChild, ctrl.SelectedNode);

			// 3. 克隆与快照导出/恢复均完整保留快速访问展开子树及驻留选中态
			using ViewModels.FolderTreeController clonedCtrl = new();
			clonedCtrl.CloneFullStateFrom(ctrl);
			Assert.True(ViewModels.FolderTreeController.IsInQuickAccessSubtree(clonedCtrl.SelectedNode));
			Assert.Equal("Local", clonedCtrl.SelectedNode!.Title);

			ViewModels.FolderTreeStateSnapshot snap = ctrl.ExportStateSnapshot();
			Assert.True(snap.IsSelectedInQuickAccess);
			Assert.NotNull(snap.ExpandedQuickAccessPaths);
			Assert.Contains(ExplorerLocation.NormalizeLocalPath(sandbox), snap.ExpandedQuickAccessPaths!);

			using ViewModels.FolderTreeController restoredCtrl = new();
			await restoredCtrl.RestoreStateSnapshotAsync(snap, driveDonor: ctrl);
			Assert.True(ViewModels.FolderTreeController.IsInQuickAccessSubtree(restoredCtrl.SelectedNode));
			Assert.Equal("Local", restoredCtrl.SelectedNode!.Title);

			// 4. 触发“在目录树中定位”：脱离快速访问，直接在“此电脑”真实物理盘符分支下逐级展开并选中 Packages
			ViewModels.FolderTreeNode? locatedNode = await ctrl.LocateInRealTreeAsync(ExplorerLocation.FromLocalPath(packagesDir));
			Assert.NotNull(locatedNode);
			Assert.False(ViewModels.FolderTreeController.IsInQuickAccessSubtree(locatedNode));
			Assert.Equal(ExplorerLocation.NormalizeLocalPath(packagesDir), locatedNode!.Location.Path, ignoreCase: true);
			Assert.Same(locatedNode, ctrl.SelectedNode);
		} finally {
			if (pinnedByTest) {
				_ = QuickAccessService.Instance.Unpin(sandbox);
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
