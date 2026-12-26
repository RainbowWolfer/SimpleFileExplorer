---
name: convert-to-containerless
description: >-
  将当前基于模板的 WPF 项目改造为无 Autofac 容器模式（EnableContainer=false），
  同步改写本项目代码与 .cursor rules/skills，可选移除启动页，并套用小工具启动加速清单。
  Use when 用户点名无容器化、关闭容器、小工具改造、convert-to-containerless、EnableContainer、加快启动。
disable-model-invocation: true
---

# 无容器化改造（小工具模式）

本 skill **会修改当前项目代码与本项目的 rules/skills**。模板默认仍启用容器；仅在用户点名触发本 skill 时执行改造。

**不要修改** `initialize-new-project` skill。

## 核心边界（强制遵守）

关掉的是 **Autofac / DllLoader / `IStartup` / `IAppInitialize*` / `IAppClosedHandler`（经容器）/ `IoC.Resolve*`** 这一套。

**保留** DevExpress MVVM 的 ViewModel 服务：

- `ViewModelBaseEx` 中的 `GetService<IMessageBoxServiceEx>()` 等
- XAML 中 `<dxmvvm:Interaction.Behaviors>` 注册的 `TypedUIObjectService`、对话框服务等
- 这些与 Autofac 无关，无容器模式下继续使用

关闭容器后，XAML `{core:DISource ...}` 虽有无参构造兜底，但**应改为** code-behind / 父级 `DataContext = new XxxViewModel()`。

要求项目已使用 **RW.Base.WPF** 的 `ApplicationBase`（提供 `EnableContainer` 与 `PreMainWindowDelayMilliseconds`）。

---

## Step 0 — 交互确认

开始改造前，用 AskQuestion（或等价确认）收集：

1. **确认执行无容器化改造**（会改代码与本项目 rules/skills；确认后继续）
2. **是否移除启动页**（`AppSplashScreen` / `AppSplashScreenViewModel` 及 `App.xaml.cs` 中 Show/Close/延时演示逻辑）
3. **是否套用启动加速清单**（见 Step 2.6；小工具默认建议 **是**。移除启动页时必须把 `PreMainWindowDelayMilliseconds` 设为 `0`）

未确认第 1 项则停止，不改任何文件。

---

## Step 1 — 扫描现状

在改造前搜索并记录命中，避免漏改：

| 搜索关键词 | 典型位置 |
|---|---|
| `DISource` | Views XAML、`Source/XAML_Preset.txt` |
| `ISingletonDependency` / `ITransientDependency` | Services |
| `IAppInitialize` / `IAppInitializeAsync` / `IAppClosedHandler` | Services |
| `IStartup` | `Framework/Startup.cs` |
| `IoC` | `ServicePool` 等 |
| `ServicePool.GetService` / `ServicePool.Register` | Framework |
| `AppSplashScreen` | App、Views、ViewModels（仅当用户选择移除启动页） |
| `ResourceKeys.Initialize` / `GetImageSource` | Resources、App 启动路径 |
| `Task.Delay` / `PreMainWindowDelayMilliseconds` | App、RW.Base.WPF 启动路径 |
| `CliBootstrap` / `IContainer` / Autofac | CLI 项目（若有） |
| `WebBrowser` | MainWindow 等首屏 XAML |

---

## Step 2 — 代码改造

按项目实际文件调整；以下以模板结构为准。将 `SimpleFileExplorer` 替换为当前项目名。

### 2.0 容器服务 / 容器对象 → 静态化对照（模板清单）

下列对象在有容器时靠 Autofac 注册或 `IoC.Resolve` / `DISource` 取得；无容器后统一改为**静态入口 + 显式初始化**（或 code-behind `new`）。业务项目若有同类自建服务，按同一模式处理。

| 对象 | 有容器时 | 无容器后目标写法 |
|---|---|---|
| `EnumDisplayService` | `IAppInitialize` 自动跑 | 去掉生命周期接口；`public static void Initialize()`；在 `ServicePool.Initialize` / `App` 启动路径调用 |
| `ExeAppConfigService` | `IAppInitializeAsync` | `Instance` + `InitializeAsync()`；日志改用 `DebugLog`。**若实现体为空/无业务用途，启动路径不要调用**（见 2.6） |
| 其它实现 `ISingletonDependency` / `ITransientDependency` 的业务服务 | Autofac 约定注册 + 构造注入 | `public static XxxService Instance { get; }`；依赖改为静态入口或构造时 `new` |
| 实现 `IAppClosedHandler` 的清理逻辑 | 关窗前容器按 Priority 调用 | 在 `App` 关闭路径显式调用清理方法 |
| `AppSettingsService` / `AppProfilesService` | 已有 `Instance`，但仍经 `ServicePool.Register` 注册进容器 | **保留** `Instance`；删除向 `ContainerBuilder` 的注册；注释改为「仅静态 Instance」 |
| `ServicePool` 日志 | 经 `IoC` 取日志 | `=>` 直接 `DebugLog` |
| `ServicePool.EventAggregator` | `IoC.Resolve<IEventAggregator>()` | `=> EventAggregator.Current`（`RW.Base.WPF.Events`） |
| `ServicePool.Mapper` | Startup 里 `RegisterInstance(mapper)` 后 Resolve | **不要**在启动 `Initialize()` 里强制 `TryCompile`；改为 `GetOrCreateMapper()` 按需创建（见 2.6）。业务若确有启动期映射需求再显式调用 |
| `ServicePool.GetService<T>()` / `Register(..., ContainerBuilder)` | 缓存 + `IoC` | 删除通用 Resolve；改为具名静态属性或 `Initialize()` 填充固定字段 |
| `Startup`（`IStartup`） | 容器 Build 前执行 | 必要逻辑挪到 `App.BeforeLoadingModules` / `ServicePool.Initialize()`；类可删 |
| View / Dialog 的 ViewModel | XAML `{core:DISource Type=...}` | code-behind：`DataContext = new XxxViewModel()` |
| ViewModel Primary Constructor 注入的**容器服务** | Autofac 构造注入 | 改为 `XxxService.Instance` 或字段内 `new`；**不要**改 ViewModel 服务 |
| CLI（若有独立 Autofac 扫描 `ISingletonDependency`） | `CliBootstrap.BuildContainer()` | 改为 `CliBootstrap.Initialize()` + `CreateCommands()` / 直接使用 `XxxService.Instance`，去掉 Autofac 包引用 |
| 宿主才能提供的实现（如 WebView2 PDF） | 容器 `IEnumerable<T>` 可选注入 | `DocumentExportService.Instance.ConfigurePdfExporter(...)` 一类显式 Configure，由 GUI / CLI 在启动时调用 |

静态单例推荐形态（与现有 `AppSettingsService` 对齐）：

```csharp
// 跨程序集（主项目 / CLI）要访问 Instance 时，实现类必须是 public
public class XxxService : IXxxService
{
    public static XxxService Instance { get; } = new();

    private XxxService() { }

    public void Initialize() // 或 InitializeAsync
    {
        // 原 IAppInitialize* 中的逻辑
    }
}
```

**可见性注意：** `internal class` + `public static Instance` 无法被其它程序集使用。主 App / CLI 引用 Framework 服务时，实现类用 **`public class`**（接口仍 `public`）。

调用方：`XxxService.Instance` / `await XxxService.Instance.InitializeAsync()`，在 `App` / CLI 启动路径集中触发。

有构造依赖的服务示例：

```csharp
public class ProjectWriter : IProjectWriter
{
    public static ProjectWriter Instance { get; } = new();

    private readonly IHtmlScanner htmlScanner = HtmlScanner.Instance;

    private ProjectWriter() { }
}
```

宿主注入扩展点示例：

```csharp
public class DocumentExportService : IDocumentExportService
{
    public static DocumentExportService Instance { get; } = new();
    private IPdfDocumentExporter? pdfExporter;

    private DocumentExportService() { }

    public void ConfigurePdfExporter(IPdfDocumentExporter? exporter) => pdfExporter = exporter;
}
```

在 `App.BeforeLoadingModules` / `CliBootstrap.Initialize`：

```csharp
ServicePool.Initialize();
DocumentExportService.Instance.ConfigurePdfExporter(PdfDocumentExporter.Instance);
```

### 2.1 App：关闭容器

在 `App.xaml.cs` 中：

```csharp
protected override bool EnableContainer => false;

// 无启动页时必须设为 0
protected override int PreMainWindowDelayMilliseconds => 0;
```

容器关闭后 `BeforeModulesInitialize` / `AfterModulesInitialize` / `IAppInitialize*` 不会走容器路径；可删除仅服务于「演示延时 / 模块加载」的空逻辑，或改为显式初始化调用点（见 2.3、2.6）。

### 2.2 显式初始化原生命周期服务

#### EnumDisplayService

去掉 `IAppInitialize` / `IPriority`，改为显式方法，例如：

```csharp
public class EnumDisplayService : IEnumDisplayService
{
    public static EnumDisplayManagerBase EnumDisplayManager { get; } = new _EnumDisplayManager();

    public static void Initialize()
    {
        EnumDisplayConverter.EnumDisplayManager = EnumDisplayManager;
    }
}
```

优先在 `ServicePool.Initialize()` 中调用，避免散落多处。

#### ExeAppConfigService（及同类）

去掉 `IAppInitializeAsync`；改为静态 `Instance` + 显式 `InitializeAsync()`。日志用 `DebugLog`。

**若方法体读完配置却无赋值/无对外 API（空壳）**：不要在启动路径 await 它（见 2.6）。保留类文件以便日后扩展即可。

#### 其它 `ISingletonDependency` 服务

改为 `public static Instance` 风格；跨程序集可见性见 2.0。

### 2.3 ServicePool / Startup

- `ServicePool`：删除对 `IoC` 的 `GetService`/`Resolve`；改为静态入口。`Register(..., ContainerBuilder)` 删除或改为无 ContainerBuilder 的 `Initialize()`。
- `Initialize()` 建议只做：**FolderConfig**、**EnumDisplayService.Initialize**，以及项目真正需要的同步初始化。
- **Mapper**：改为按需 `GetOrCreateMapper()`，不要在每次启动 `TryCompile`（空 `IRegister` 也有开销）。
- `Startup.cs`：删除或清空；必要逻辑已迁到 `ServicePool.Initialize` / `App.BeforeLoadingModules`。

```csharp
public static class ServicePool
{
    public static IEventAggregator EventAggregator => EventAggregator.Current;
    public static IMapper? Mapper { get; private set; }

    public static void Initialize()
    {
        FolderConfig.Initialize();
        EnumDisplayService.Initialize();
    }

    public static IMapper GetOrCreateMapper()
    {
        if (Mapper is not null)
        {
            return Mapper;
        }

        MapperConfigEx mapperConfig = new();
        mapperConfig.ApplyRegister([new FrameworkMapper()]);
        mapperConfig.TryCompile();
        Mapper = mapperConfig.CreateMapper();
        return Mapper;
    }
}
```

事件聚合器：

```csharp
using RW.Base.WPF.Events;

IEventAggregator ea = EventAggregator.Current;
```

### 2.4 View / ViewModel 绑定

对所有使用 `DataContext="{core:DISource Type=...}"` 的 View / Dialog：

1. 从 XAML 移除该 `DataContext` 行（保留 `d:DataContext` 设计时实例可选）
2. 在 code-behind 构造函数中赋值：

```csharp
public MainWindow()
{
    InitializeComponent();
    DataContext = new MainWindowViewModel();
}
```

对话框由 DialogService `Activator.CreateInstance(ContentType)` 创建 View 时，依赖 code-behind 已赋 DataContext，而不是 DISource。

同步更新 `Source/XAML_Preset.txt`。

ViewModel 继续继承 `ViewModelBaseEx`；容器服务改为 `XxxService.Instance`：

```csharp
internal class MainWindowViewModel : ViewModelBaseEx
{
    private readonly IProjectJsonStore projectJsonStore = ProjectJsonStore.Instance;
    // ...
}
```

### 2.5 可选：移除启动页

仅当用户确认移除时执行：

1. 删除：
   - `Views/AppSplashScreen.xaml` + `.xaml.cs`
   - `ViewModels/AppSplashScreenViewModel.cs`
2. 改写 `App.xaml.cs`：
   - 去掉 Splash 字段、Show/Close
   - 去掉 `InitializeStatusReport()` 对 Splash VM 的依赖（用基类默认即可）
   - 去掉仅为演示启动页的 `Task.Delay`
   - **必须** `protected override int PreMainWindowDelayMilliseconds => 0;`（否则 `ApplicationBase` 仍会在显示主窗口前固定等待约 200ms）
3. 清理 `wpf-core` 项目结构示意中的 `AppSplashScreen` 行

若**保留**启动页：可保留默认 `PreMainWindowDelayMilliseconds`（200）；Splash DataContext 用代码赋值，不依赖容器。

### 2.6 启动加速清单（小工具推荐默认执行）

无容器改造常与「小工具、要启动快」一起做。下列项在实战中已验证，用户确认套用启动加速（或默认建议是）时执行。

#### 2.6.1 去掉主窗口前固定延时（约 200ms）

`RW.Base.WPF` 的 `ApplicationBase`：

```csharp
protected virtual int PreMainWindowDelayMilliseconds => 200;
```

无启动页时在 `App` 覆写为 `0`。可用日志确认：`AfterModulesInitialize` 结束到 `GetMainWindow` 进入的间隔应从 ~200ms 降到个位数毫秒。

#### 2.6.2 ResourceKeys：禁止启动时全量预热图标

图标在 `RW.Icons` 里。`IconLibrary.GetImageSource` / `GetGeometry` 按枚举懒加载并缓存。不要在 `ResourceKeys` 再写一份同名扩展，也不要在启动时遍历全部 `IconNameEnum`。

#### 2.6.3 ServicePool：Mapper 按需创建

扫描业务是否使用 `ServicePool.Mapper` / `.Adapt<>`。未使用则：

- `Initialize()` 不 `TryCompile` / `CreateMapper`
- 提供 `GetOrCreateMapper()` 供日后使用

#### 2.6.4 跳过空壳启动初始化

`ExeAppConfigService.InitializeAsync` 若只读 JSON 且无写入字段/无对外状态：从 `BeforeModulesInitialize` 去掉调用。

同类：启动路径上「演示用」`Task.Delay`、无收益的预释放逻辑按项目判断；无收益则删。

#### 2.6.5 延后创建重型 UI（可选）

`WebBrowser`（IE 宿主）在 `InitializeComponent` 时创建往往较慢。可改为占位 `Border`，首次预览时再 `new WebBrowser()` 塞入：

```xml
<Border x:Name="PreviewBrowserHost"/>
```

```csharp
private WebBrowser? previewBrowser;

private WebBrowser EnsurePreviewBrowser()
{
    if (previewBrowser is not null)
    {
        return previewBrowser;
    }

    previewBrowser = new WebBrowser();
    PreviewBrowserHost.Child = previewBrowser;
    return previewBrowser;
}
```

AvalonEdit、WebView2 等若仍占 `InitializeComponent` 大头，可另开优化；本清单不强制。图标字典在 `RW.Icons` 里按需加载，不要再合并一份巨型几何 XAML。

#### 2.6.6 CLI

与 GUI 共用静态 `Instance`；`CliBootstrap` 只做 `ServicePool.Initialize()` + 宿主 Configure，去掉 Autofac。

### 2.7 编译验收

```powershell
dotnet build -v quiet
```

修好全部编译错误后再进入 Step 3。

---

## Step 3 — 同步改写本项目 rules / skills

改造后本项目以**无容器**为准，对 `.cursor` 做外科手术式改写（不维护「有容器 / 无容器」双轨长文）。**只描述当前正确写法**。

| 文件 | 改写要点 |
|---|---|
| `wpf-core.mdc` | `EnableContainer => false`；无启动页时 `PreMainWindowDelayMilliseconds => 0`；静态单例 + 显式 `Initialize`；DataContext code-behind `new`；**保留** ViewModel 服务 / TypedUIObjectService；可注明 ResourceKeys 懒加载、Mapper 按需 |
| `architecture.mdc` | 关闭 Autofac；事件 `EventAggregator.Current` |
| `wpf-xaml.mdc` | 去掉 `DISource`，DataContext 在 code-behind |
| `add-view` / `add-dialog` / `add-module` | code-behind `DataContext = new ...` |
| `add-service` | `XxxService.Instance` + 可选 `Initialize`；跨程序集用 `public class`；不生成容器生命周期接口 |
| `reference-enum-display` | `EnumDisplayService.Initialize()` 显式初始化 |
| `review-rules` | 检查 code-behind DataContext；可抽查启动路径无全量 `ResourceKeys.Initialize`、无启动页时 Delay=0 |
| `rw-libraries-reference.mdc` / `csharp-syntax.mdc` | 库路径可保留；业务 DI 约定以改写后的 `wpf-core` 为准 |

**不要修改** `initialize-new-project/SKILL.md`。

---

## Step 4 — 汇报

完成后向用户简要说明：

- 已设置 `EnableContainer => false`（及 `PreMainWindowDelayMilliseconds` 取值）
- 改动了哪些服务 / View 绑定 / ServicePool / Startup / CLI
- 是否移除了启动页
- 套用了哪些启动加速项（ResourceKeys 懒加载、Mapper 按需、WebBrowser 延后等）
- 同步改写了哪些 rules/skills
- 编译结果；若升了 RW.Base.WPF，提醒需与团队 NuGet 源版本一致

---

## 检查清单

- [ ] 用户已确认改造；启动页 / 启动加速选项已明确
- [ ] 已使用 `RW.Base.WPF` 的 `ApplicationBase`
- [ ] `EnableContainer => false`
- [ ] 无启动页时 `PreMainWindowDelayMilliseconds => 0`
- [ ] 无残留：依赖容器的 `IAppInitialize*` / `ISingletonDependency` 业务用法、`IoC.Resolve` 业务路径、XAML `DISource`
- [ ] 跨程序集服务实现为 `public` + `Instance`（非 `internal`）
- [ ] ViewModel 服务（Behaviors / `GetService`）仍保留可用
- [ ] 原自动初始化改为 `App` / `ServicePool` 显式调用
- [ ] 启动路径未全量预热 `ResourceKeys`（改为 `GetImageSource` 懒加载）
- [ ] 未使用的 Mapper 未在启动时 `TryCompile`
- [ ] 空壳 `ExeAppConfig` 等未挂在启动路径
- [ ] CLI（若有）已去掉 Autofac，改用静态 Instance
- [ ] 本项目相关 rules/skills 已按无容器改写
- [ ] 未改动 `initialize-new-project`
- [ ] `dotnet build -v quiet` 通过
