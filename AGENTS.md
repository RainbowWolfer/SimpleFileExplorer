# SimpleFileExplorer — 项目开发约定（Gemini / Antigravity）

> **当前阶段：** 本地开发
> 合法值（仅改上一行）：`本地开发` | `交付` | `后续维护`。`本地开发` 允许大胆重构与清理无用代码；`交付` / `后续维护` 默认稳态修 bug，除非用户明确要求大改。

本文件为本项目最高优先级编码与架构速查。项目长期愿景与分阶段实施计划详见根目录 `ROADMAP.md`。

---

## 1. 技术栈与目录结构

- **技术栈**：`.NET 10.0-windows` WPF、原生 `Application` + `Program.Main` 前置单实例极速启动（无 `RW.Base.WPF` / 无 `Autofac` / 无 `DevExpressMvvm` / 无 `Mapster` / 无 `Newtonsoft.Json`）、`RW.Common`、`RW.Common.WPF`、`RW.Icons`（`v2.0.0`）、自研零依赖 MVVM 内核（`SimpleFileExplorer.Framework.Mvvm`：`BindableBase` / `DelegateCommand` / `ViewModelBase`）与强类型弹窗宿主（`DialogHost` + `ViewHost.Attach`）、纯自研深浅色/跟随系统主题字典（`ThemeManager` + `Dark.xaml` / `Light.xaml`）、`System.Text.Json` 本地配置持久化。
- **单进程多窗口**：主程序 `ShutdownMode = OnExplicitShutdown`，`Program.Main` 在加载 WPF 前优先执行 `SingleInstanceCoordinator` 互斥锁与命名管道转发，所有主窗口由 `ExplorerWindowManager.Instance` 统一创建、跟踪与销毁（关闭最后一个窗口时调用 `App.TotalShutdown()`）。
- **目录**：
  - `Source/SimpleFileExplorer/`（主程序：主窗口、多窗口管理、核心工作区视图与 ViewModel）
  - `Source/SimpleFileExplorer.Framework/`（框架层：主题管理、VFS 契约、文件系统服务、设置持久化、基础控件与 MVVM 服务）
  - `Source/SimpleFileExplorer.Resources/`（品牌图标与静态图像资源）
  - `Source/SimpleFileExplorer.Strings/`（本地化资源）
  - `Source/SimpleFileExplorer.Shared/`（共享常量与输入限长）
- **内部库本地源码路径**（查 API 先看源码，勿凭空编造签名）：
  - `LIBS_ROOT      = C:\Users\RainbowWolfer\source\repos\`
  - `RW_COMMON_ROOT = {LIBS_ROOT}RW.Common\`（含 `RW.Common` / `RW.Common.WPF` / `RW.Base.WPF`）
  - `RW_ICONS_ROOT  = {LIBS_ROOT}RW.Icons\Icons\RW.Icons\`
  - 本地离线包统一放于项目根目录 `./Nugets/`（每个包仅保留单一版本），由 `nuget.config` 的 `PrivateNuget` 源提供。

---

## 2. 编码与架构铁规则

### C# 与编辑器硬约束（对齐 `.editorconfig`）
- **Tab 缩进（宽度 4）+ CRLF**、文件级 `namespace`、不加冗余 `this.`。
- **K&R 同行左花括号**（`csharp_new_line_before_open_brace = none`）：类、方法、控制流的 `{` 均在同一行末尾。
- **禁止使用 `var`**：局部变量一律显式声明类型（配合目标类型 `new(...)` 与集合表达式 `[]`）。
- null 判断使用 `is null` / `is not null`；`catch (Exception ex)` 中写日志或弹窗前先 `Debug.WriteLine(ex);`。
- 编译保持 **0 Warnings, 0 Errors**；`Debug` 配置内置双 WPF MCP 自托管探针（`MAX.MCP.WpfProbe` + `MAX.MCP.WpfVisualTreeInspector`），`Release` 零残留。

### 无容器模式与 MVVM 核心约定
- **无 Autofac 容器**：禁止使用 `{core:DISource ...}`、`IoC.Resolve*`、`ISingletonDependency`、`IAppInitialize*`；业务服务统一定义为 `public interface IXxxService` + `public sealed class XxxService : IXxxService`（暴露 `public static XxxService Instance { get; } = new();`），View / Dialog 的 `DataContext` 在构造函数或父级 ViewModel 中显式赋值。
- **View / ViewModel 命名**：功能名 `Xxx` 不含 `View` 后缀 → `XxxView.xaml` + `XxxViewModel`（严禁 `XxxViewViewModel`）；对话框 `XxxDialog.xaml` + `XxxDialogViewModel`。
- **基类与服务**：普通页面继承 `WindowViewModelBase` / `UserControlViewModelBase` / `ViewModelBaseEx`（配 `UserControlStyle` 或 `f:ViewHost.Attach="True"`）；对话框继承 `DialogViewModel<T>` / `DialogViewModelOk<T>` / `DialogViewModelOkCancel<T>`（配 `DialogStyle.Base`，调用方直接用强类型 `DialogHost.ShowOKCancel<XxxDialog>(this, param)` / `DialogHost.ShowDialog<XxxDialog>(this, param)`，无需在 XAML 注册 Behavior）。`MessageBoxService` 与 `DispatcherService` 均为纯 C# 线程安全实现。
- **偶数字号阶梯规范**：所有 `FontSize`（含 `<icons:IconView/>` 及自绘文本字号）必须采用正偶整数（`10 / 12 / 14 / 16 / 18 / 20 / 24 / 28`），严禁出现奇数字号或 `.5` 小数。
- **从点击源向上找父节点**：从 `OriginalSource` / `FocusedElement` / `DirectlyOver` 向上遍历必须用 `RW.Common.WPF.Helpers.ViewHelper.GetParent` / `FindVisualParent`，禁止直接调用 `VisualTreeHelper.GetParent`。

---

## 3. 图标系统（`RW.Icons` v2.0+）与输入安全

- **品牌图标与内容图标分离**：`AppIcon` 仅用于窗口标题栏、任务栏与“关于”对话框；标签页、树节点、列表项及按钮统一按语义使用 `RW.Icons`（结合后台异步系统图标缓存）。
- **XAML 命名空间**：`xmlns:icons="http://schemas.rainbowwolfer.com/icons"`。
- **图标尺寸**：常规界面用 `<icons:IconView Icon="..."/>`（配偶数字号如 `14 / 16 / 20 / 24`）；菜单项统一用 `Icon="{icons:Icon ...}"`（默认 `16px`）。禁止使用字体图标或 `<Path Stretch="Uniform"/>` 包装 `IconLibrary.GetGeometry`。
- **输入限长**：所有可编辑 `TextBox` / `PasswordBox` 显式写 `MaxLength="{x:Static shared:InputLimits.Path}"` 或 `InputLimits.Text`。
