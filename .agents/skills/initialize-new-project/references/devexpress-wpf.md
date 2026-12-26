# DevExpress WPF（完整版）配置要点

仅当用户选择 DevExpress WPF（完整版）时，将以下要点写入初始化 Plan：

1. **添加 DevExpress NuGet 包到主项目**（`Source/SimpleFileExplorer/SimpleFileExplorer.csproj`，版本号按公司内部 NuGet 源当前一致版本填写）：
   - 核心必选：`DevExpress.Wpf.Core`、主题包（如 `DevExpress.Wpf.Themes.Win11Light`）
   - 常用控件（按原型按需勾选）：`DevExpress.Wpf.Grid`（含 DataGrid / TreeList）、`DevExpress.Wpf.LayoutControl`、`DevExpress.Wpf.Docking`、`DevExpress.Wpf.Ribbon`
   - 可选重型控件：`DevExpress.Wpf.Charts`、`DevExpress.Wpf.RichEdit`、`DevExpress.RichEdit.Export`、`DevExpress.Wpf.PdfViewer`、`DevExpress.Wpf.Printing`、`DevExpress.Wpf.NavBar`、`DevExpress.Wpf.Gauges`

2. **移除独立 `DevExpressMvvm` 引用**：
   - `DevExpress.Wpf.Core` 已内置 DevExpress.Mvvm，从 `Source/SimpleFileExplorer.Framework/SimpleFileExplorer.Framework.csproj` 移除 `PackageReference Include="DevExpressMvvm"` 避免类型冲突。

3. **主题配置**：
   - 主题通过 NuGet 包自动加载，`App.xaml` 无需手动合并主题资源字典。
   - 可选主题包：`Win11Light` / `Win11Dark` / `Office2019White` / `Office2019Colorful` / `VS2019Blue` / `VS2019Dark`。
   - 启动时切换主题：
     ```csharp
     using DevExpress.Xpf.Core;

     ApplicationThemeHelper.UpdateApplicationThemeName("Win11.Light");
     ```

4. **Plan 中应包含的 Rules 更新**：
   - 新建 `.cursor/rules/devexpress-wpf.mdc`（或在 `AGENTS.md` 中补充），记录常用控件与主题约定。
   - 更新 `.cursor/rules/architecture.mdc` 的「核心技术组件」章节。
