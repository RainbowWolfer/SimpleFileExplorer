using SimpleFileExplorer.Controls;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class SyntaxHighlightingAndStressTests {
	[Theory]
	[InlineData("Program.cs", ".cs", "csharp")]
	[InlineData("native.cpp", ".cpp", "cpp")]
	[InlineData("MainWindow.xaml", ".xaml", "xml")]
	[InlineData("SimpleFileExplorer.csproj", ".csproj", "xml")]
	[InlineData("settings.jsonc", ".jsonc", "json")]
	[InlineData("app.tsx", ".tsx", "typescript")]
	[InlineData("App.vue", ".vue", "html")]
	[InlineData("styles.scss", ".scss", "css")]
	[InlineData("script.py", ".py", "python")]
	[InlineData("main.rs", ".rs", "rust")]
	[InlineData("go.mod", ".mod", "go")]
	[InlineData("Main.kt", ".kt", "java")]
	[InlineData("deploy.ps1", ".ps1", "powershell")]
	[InlineData(".bashrc", "", "shell")]
	[InlineData("build.bat", ".bat", "batch")]
	[InlineData("schema.sql", ".sql", "sql")]
	[InlineData("ci.yml", ".yml", "yaml")]
	[InlineData("Cargo.toml", ".toml", "toml")]
	[InlineData(".editorconfig", ".editorconfig", "ini")]
	[InlineData("Installer.iss", ".iss", "innosetup")]
	[InlineData("README.md", ".md", "markdown")]
	[InlineData("fix.patch", ".patch", "diff")]
	[InlineData("app.log", ".log", "log")]
	[InlineData("Dockerfile", "", "dockerfile")]
	[InlineData("Dockerfile.dev", ".dev", "dockerfile")]
	[InlineData("CMakeLists.txt", ".txt", "cmake")]
	[InlineData("Makefile", "", "cmake")]
	[InlineData("data.csv", ".csv", "csv")]
	[InlineData("shader.hlsl", ".hlsl", "shader")]
	[InlineData("service.proto", ".proto", "idl")]
	[InlineData("main.tf", ".tf", "hcl")]
	[InlineData("main.zig", ".zig", "zig")]
	[InlineData("boot.asm", ".asm", "asm")]
	[InlineData("player.gd", ".gd", "gdscript")]
	[InlineData("init.lua", ".lua", "lua")]
	public void SyntaxHighlightingEngine_DetectsBuiltInLanguagesByNameAndExtension(string fileName, string ext, string expectedId) {
		string detected = SyntaxHighlightingEngine.Instance.DetectLanguage(fileName, ext);
		Assert.Equal(expectedId, detected);
	}

	[Fact]
	public void SyntaxHighlightingEngine_SniffsShebangAndContentAndSupportsCustomJsonGrammar() {
		SyntaxHighlightingEngine engine = SyntaxHighlightingEngine.Instance;

		Assert.Equal("python", engine.DetectLanguage("run_job", "", "#!/usr/bin/env python3\nprint('ok')\n"));
		Assert.Equal("shell", engine.DetectLanguage("entry", "", "#!/bin/bash\necho hi\n"));
		Assert.Equal("xml", engine.DetectLanguage("payload", "", "<?xml version=\"1.0\"?>\n<root/>"));
		Assert.Equal("html", engine.DetectLanguage("page", "", "<!DOCTYPE html>\n<html></html>"));
		Assert.Equal("diff", engine.DetectLanguage("changes", "", "diff --git a/a.cs b/a.cs\n+new line\n"));
		Assert.Equal("ini", engine.DetectLanguage("regdump", "", "Windows Registry Editor Version 5.00\r\n[HKCU]"));
		Assert.Equal("json", engine.DetectLanguage("blob", "", "{\n  \"name\": \"sfe\"\n}"));
		Assert.Equal("log", engine.DetectLanguage("output", "", "2026-12-31 18:00:00.123 [ERROR] boom"));

		// 验证关键 Token 着色准确率
		SyntaxDocumentModel xamlDoc = engine.BuildDocumentModel("<TextBlock Foreground=\"{DynamicResource Brush.Accent}\" Text=\"hi\"/>", "xml");
		List<SyntaxSpan> spans = [];
		xamlDoc.TokenizeLine(0, spans);
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.Type);
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.Attribute);
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.ControlKeyword); // DynamicResource

		SyntaxDocumentModel jsonDoc = engine.BuildDocumentModel("  \"key\": \"value\", // comment", "json");
		jsonDoc.TokenizeLine(0, spans);
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.Attribute); // "key"
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.String);    // "value"
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.Comment);   // // comment

		SyntaxDocumentModel issDoc = engine.BuildDocumentModel("[Code]\nfunction InitializeSetup(): Boolean;\nbegin\n  Result := True;\nend;", "innosetup");
		issDoc.TokenizeLine(0, spans);
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.Type);
		issDoc.TokenizeLine(1, spans);
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.Keyword);
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.ControlKeyword || s.Kind == SyntaxTokenKind.Keyword);

		SyntaxDocumentModel logDoc = engine.BuildDocumentModel("2026-12-31 18:00:00 [ERROR] NullReferenceException", "log");
		logDoc.TokenizeLine(0, spans);
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.Number);
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.DiffDeleted);

		// 验证运行时 JSON 注册自定义语法（M27 轻量层插件接口）
		string customJson = """
			{
				"id": "sfetestdsl",
				"displayName": "SFE Test DSL",
				"shortLabel": "TDSL",
				"extensions": [".sfetdsl"],
				"comments": ["//"],
				"keywords": ["rule", "match"],
				"controlKeywords": ["when", "then"]
			}
			""";
		SyntaxGrammarDefinition customDef = engine.RegisterCustomGrammarFromJson(customJson);
		Assert.True(customDef.IsCustomPluginGrammar);
		Assert.Equal("sfetestdsl", engine.DetectLanguage("demo.sfetdsl", ".sfetdsl"));
		SyntaxDocumentModel customDoc = engine.BuildDocumentModel("rule r1 when x == 1 // ok", "sfetestdsl");
		customDoc.TokenizeLine(0, spans);
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.Keyword);
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.ControlKeyword);
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.Comment);
	}

	[Fact]
	public void SyntaxHighlightingEngine_HandlesMultiLineStatesUnclosedBlocksAndSurrogatePairs() {
		SyntaxHighlightingEngine engine = SyntaxHighlightingEngine.Instance;
		List<SyntaxSpan> spans = [];

		// 1. C# 跨行块注释 + 代理对 Emoji
		string cs = "int a = 1; /* start\nmiddle 🚀 comment\nend */ return a;";
		SyntaxDocumentModel csDoc = engine.BuildDocumentModel(cs, "csharp");
		csDoc.TokenizeLine(1, spans);
		Assert.Single(spans);
		Assert.Equal(SyntaxTokenKind.Comment, spans[0].Kind);
		csDoc.TokenizeLine(2, spans);
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.Comment);
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.ControlKeyword);

		// 2. Python 三引号多行字符串
		string py = "doc = \"\"\"line1\nline2\n\"\"\"\nprint(doc)";
		SyntaxDocumentModel pyDoc = engine.BuildDocumentModel(py, "python");
		pyDoc.TokenizeLine(1, spans);
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.String);
		pyDoc.TokenizeLine(3, spans);
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.Function);

		// 3. XML 跨行注释与未闭合状态容错
		string xml = "<Root>\n<!-- open\nstill comment\n-->\n<Item/>";
		SyntaxDocumentModel xmlDoc = engine.BuildDocumentModel(xml, "xml");
		xmlDoc.TokenizeLine(2, spans);
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.Comment);
		xmlDoc.TokenizeLine(4, spans);
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.Type);

		// 4. Markdown 围栏代码块委托子语言高亮
		string md = "# Title\n```csharp\npublic void Foo() { return; }\n```\nafter";
		SyntaxDocumentModel mdDoc = engine.BuildDocumentModel(md, "markdown");
		mdDoc.TokenizeLine(2, spans);
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.Keyword);
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.ControlKeyword);
		mdDoc.TokenizeLine(4, spans);
		Assert.Empty(spans);

		// 5. 空文件与未闭合字符串/混合行尾零异常
		SyntaxDocumentModel emptyDoc = engine.BuildDocumentModel(string.Empty, "csharp");
		Assert.Equal(1, emptyDoc.LineCount);
		emptyDoc.TokenizeLine(0, spans);
		Assert.Empty(spans);

		SyntaxDocumentModel unclosedDoc = engine.BuildDocumentModel("string s = \"unterminated\rnext line\r\n/* unclosed", "csharp");
		Assert.Equal(3, unclosedDoc.LineCount);
		unclosedDoc.TokenizeLine(0, spans);
		unclosedDoc.TokenizeLine(1, spans);
		unclosedDoc.TokenizeLine(2, spans);
		Assert.Contains(spans, s => s.Kind == SyntaxTokenKind.Comment);
	}

	[Fact]
	public void CodePreviewControl_Stress200kLinesAnd2MbMinifiedSingleLineAndWordWrapFind() {
		Exception? failure = null;
		Thread sta = new(() => {
			try {
				// ===== 压力测试 1：200,000 行巨型 C# 代码 =====
				const int lineCount = 200_000;
				StringBuilder bigSb = new(lineCount * 42);
				for (int i = 0; i < lineCount; i++) {
					_ = bigSb.Append("public int ComputeValue").Append(i).Append("() { return ").Append(i).Append("; } // ok\n");
				}
				string hugeText = bigSb.ToString();

				Stopwatch swIndex = Stopwatch.StartNew();
				SyntaxDocumentModel hugeModel = SyntaxHighlightingEngine.Instance.BuildDocumentModel(hugeText, "csharp");
				swIndex.Stop();
				Assert.Equal(lineCount + 1, hugeModel.LineCount);
				Assert.True(swIndex.ElapsedMilliseconds < 1500, $"200k 行索引过慢: {swIndex.ElapsedMilliseconds} ms");

				CodePreviewControl ctrl = new() {
					Width = 760.0,
					Height = 480.0,
					LanguageId = "csharp",
					ShowLineNumbers = true,
					IsWordWrapEnabled = false,
					TextSource = hugeText,
				};
				ctrl.Measure(new Size(760.0, 480.0));
				ctrl.Arrange(new Rect(0.0, 0.0, 760.0, 480.0));

				DrawingVisual dv = new();
				// 预热 1 帧
				using (DrawingContext warm = dv.RenderOpen()) {
					ctrl.ForceRenderForBenchmark(warm);
				}

				// 连续 200 次全量跨度跳跃滚动并渲染
				Stopwatch swScroll = Stopwatch.StartNew();
				for (int step = 0; step < 200; step++) {
					double targetY = (step % 2 == 0) ? (step * 19_000.0) : Math.Max(0.0, ctrl.ExtentHeight - 480.0 - (step * 500.0));
					ctrl.SetVerticalOffset(targetY);
					using DrawingContext dc = dv.RenderOpen();
					ctrl.ForceRenderForBenchmark(dc);
				}
				swScroll.Stop();
				Assert.True(swScroll.ElapsedMilliseconds < 1800, $"200k 行 200 帧跳跃滚动渲染过慢: {swScroll.ElapsedMilliseconds} ms");

				// ===== 压力测试 2：单行 2 MB .min.js 压缩炸弹 =====
				const int minifiedLen = 2 * 1024 * 1024;
				string chunk = "function a(b,c){return b+c*42+\"hello_world\";}const z=12345;";
				StringBuilder minSb = new(minifiedLen + chunk.Length);
				while (minSb.Length < minifiedLen) {
					_ = minSb.Append(chunk);
				}
				string minifiedJs = minSb.ToString();

				Stopwatch swMin = Stopwatch.StartNew();
				ctrl.LanguageId = "typescript";
				ctrl.TextSource = minifiedJs;
				ctrl.Measure(new Size(760.0, 480.0));
				ctrl.Arrange(new Rect(0.0, 0.0, 760.0, 480.0));
				using (DrawingContext dc = dv.RenderOpen()) {
					ctrl.ForceRenderForBenchmark(dc);
				}
				ctrl.SetHorizontalOffset(120_000.0);
				using (DrawingContext dc = dv.RenderOpen()) {
					ctrl.ForceRenderForBenchmark(dc);
				}
				swMin.Stop();
				Assert.True(swMin.ElapsedMilliseconds < 800, $"2 MB 单行压缩 JS 渲染过慢: {swMin.ElapsedMilliseconds} ms");

				// ===== 压力测试 3：50,000 行自动换行 + 查找高亮跳转 =====
				StringBuilder wrapSb = new(50_000 * 60);
				for (int i = 0; i < 50_000; i++) {
					_ = wrapSb.Append("Line ").Append(i).Append(" 中文混排宽度测试 alpha_beta_gamma_delta_epsilon_123456\n");
				}
				string wrapText = wrapSb.ToString();
				int targetMatchOffset = wrapText.IndexOf("Line 42000", StringComparison.Ordinal);
				Assert.True(targetMatchOffset > 0);

				ctrl.LanguageId = "plaintext";
				ctrl.TextSource = wrapText;
				ctrl.IsWordWrapEnabled = true;
				ctrl.Measure(new Size(360.0, 320.0));
				ctrl.Arrange(new Rect(0.0, 0.0, 360.0, 320.0));
				ctrl.SetSearchHighlights([targetMatchOffset], 10, 0);
				ctrl.ScrollOffsetIntoView(targetMatchOffset, 10, onlyIfOutsideViewport: true);
				using (DrawingContext dc = dv.RenderOpen()) {
					ctrl.ForceRenderForBenchmark(dc);
				}
				Assert.True(ctrl.VerticalOffset > 0.0);
			} catch (Exception ex) {
				failure = ex;
			}
		});
		sta.SetApartmentState(ApartmentState.STA);
		sta.Start();
		sta.Join();
		if (failure is not null) {
			System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
		}
	}

	[Fact]
	public async Task FilePreviewService_And_ViewModel_TagDetectedLanguageAndResetOverrideOnFileSwitch() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_SyntaxVM_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(sandbox);
		try {
			string dockerPath = Path.Combine(sandbox, "Dockerfile");
			await File.WriteAllTextAsync(dockerPath, "FROM mcr.microsoft.com/dotnet/runtime:10.0\nRUN echo hi\n");
			string csPath = Path.Combine(sandbox, "Sample.cs");
			await File.WriteAllTextAsync(csPath, "public sealed class Sample { }\n");

			DateTime now = DateTime.Now;
			FileEntry dockerEntry = new("Dockerfile", dockerPath, string.Empty, FileEntryKind.File, FileAttributes.Normal, 64, now, now);
			FileEntry csEntry = new("Sample.cs", csPath, ".cs", FileEntryKind.File, FileAttributes.Normal, 32, now, now);

			FilePreviewSnapshot dockerSnap = await FilePreviewService.Instance.BuildPreviewAsync(dockerEntry);
			Assert.Equal(FilePreviewKind.PlainText, dockerSnap.Kind);
			Assert.Equal("dockerfile", dockerSnap.DetectedSyntaxLanguageId);

			using FilePreviewPaneViewModel vm = new() { IsOpen = true };
			await vm.LoadEntryPreviewAsync(dockerEntry);
			Assert.Equal("dockerfile", vm.DetectedSyntaxLanguageId);
			Assert.Equal("Docker", vm.SyntaxLanguagePillLabel);

			// 手动覆盖为 Python，切到新文件应自动恢复为自动检测的 C#
			vm.OverrideSyntaxLanguageId = "python";
			Assert.Equal("python", vm.EffectiveSyntaxLanguageId);
			Assert.Equal("Python", vm.SyntaxLanguagePillLabel);

			await vm.LoadEntryPreviewAsync(csEntry);
			Assert.Null(vm.OverrideSyntaxLanguageId);
			Assert.Equal("csharp", vm.EffectiveSyntaxLanguageId);
			Assert.Equal("C#", vm.SyntaxLanguagePillLabel);

			// 验证 Markdown 围栏代码块语言解析
			MarkdownBlockItemViewModel mdCodeVm = new(new MarkdownPreviewBlock(MarkdownBlockKind.CodeBlock, "let x = 1;", "ts"));
			Assert.Equal("typescript", mdCodeVm.CodeLanguageId);
		} finally {
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}
}
