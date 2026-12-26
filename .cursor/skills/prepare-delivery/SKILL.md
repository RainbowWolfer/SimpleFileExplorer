---
name: prepare-delivery
description: >-
  对「客户交付副本」做检查与必要改造：去除 DNGuard HVM / Protected 发布、关闭本项目 HVM 试用（EnableTrial）、
  按询问清理 demo/测试/占位/mock，并检查帮助文档、开发目录、内部 NuGet、Clean 等交付项。
  Use when 用户点名交付检查、客户交付、去掉加密/HVM/DNGuard/Protected、EnableTrial、准备交付包、prepare-delivery。
disable-model-invocation: true
---

# 客户交付检查与操作

交付副本的检查与改造只发生在用户**手动指定**的交付目录。不得把当前工作区当成交付目标。唯一例外是操作 S：关闭本项目（当前工作区）的 HVM 试用，并**同时**去掉本项目与交付目录两边 installer 的 Trial 字样。

## 硬性边界（强制遵守）

1. **必须先拿到交付目录的绝对路径**。未提供则停止，不扫描、不改文件。
2. **禁止**把当前工作区**根目录**（或解析后与之等价的路径）当作交付目录，即使当前仓库已经是业务项目。工作区下的子目录副本（例如 `交付/2026年8月13日/`）**允许**。
3. **禁止**由 AI 整库复制项目。只提示用户手动复制到子目录或其它交付专用目录，再把该路径发回来。
4. 除「操作 S」外，所有读写、删除、脚本修改 **只允许**发生在该交付目录内。禁止改本模板仓库。
5. **禁止**删除来自模板的基础设施代码，即使零引用（见「禁止删除的模板代码」）。
6. **禁止**修改 `nuget.config` / `NuGet.Config`，禁止 `dotnet pack` / `nuget push`。内部包本地化只检查、询问。
7. **installer 去 Trial 必须两边一起改**（归操作 S，不要塞进操作 A）：`{SourceRoot}/Installer` 与 `{DeliveryRoot}/Installer` 同时去掉 Trial / 试用字样。禁止只改本项目或只改交付目录。

**操作 S（唯一允许改本项目的例外）**：

- 本项目 `{SourceRoot}`：`.hvmprj` 的 `<EnableTrial>` 改为 `false`（不要改 `TrialDays`、试用到期文案、LicenseSettings）
- 本项目 **与** 交付目录：两边 `Installer/*.iss` 一起去掉 Trial / 试用字样（只改安装脚本描述，例如 `Installer (Trial)` → `Installer`）
- 本项目 `.cursor/rules/project-phase.mdc` 的「当前阶段」改为 `交付`（模板仓库跳过，保持模板默认 `本地开发`）。交付副本若仍有该文件，同样改为 `交付`。只改那一行。

当前工作区若是本模板仓库（存在 `Generator/GeneratorConsole`）：**跳过本项目**的 EnableTrial 与 installer 修改。本模板已不含 `.hvmprj`、DNGuard 和 `Release - Protected`，不要把这些加密文件加回模板。**交付目录 installer 去 Trial 仍做**。并提醒：完整关闭试用请在实际业务项目里执行。

未满足第 1～2 条时，只输出下面的提示，然后结束本轮：

> 请先把**完整项目**手动复制到交付专用目录（例如 `交付/2026年8月13日/` 或其它磁盘路径），然后把该目录的**绝对路径**发给我。  
> 我不会使用当前项目路径，也不会代为复制。

若用户给的路径不存在：说明目录无效，请对方确认复制完成后再发路径。

---

## 会改文件 vs 只检查

| 类别 | 何时动手 | 内容 |
|---|---|---|
| **操作 S** | 扫描后确认（客户交付默认建议执行） | **本项目** `EnableTrial=false`；**本项目 + 交付目录** installer 一起去掉 Trial 字样；本项目阶段改为 `交付` |
| **操作 A** | 扫描后确认（客户交付默认建议执行） | **交付副本**：去掉 DNGuard HVM / Protected；有「HVM / 未加密」显示控件则移除（installer 去 Trial 归操作 S，两边一起做） |
| **操作 B** | **必须先问，默认不删** | 测试代码、demo 项目、TODO、占位符、mocking |
| **检查 C～G** | **只报告 + 提醒，不改文件** | 帮助文档三件套、开发残留目录、内部 NuGet、Clean、绝对路径、密钥、产品信息、截图占位 |

操作 S / A / B 必须等用户明确同意后才改文件。检查项只提醒，不擅自改。

---

## 禁止删除的模板代码

以下即使没有任何引用也 **不得删除**（它们是模板基础设施，交付后客户仍可能用）：

- `Framework` 控件 / 基类 / 转换器 / MarkupExtension（如 `DataGridEx`、`LoadingStatus`、`HorizontalIconText`）
- `Resources` / `Strings` / `Shared` 中的通用工具与资源
- 未使用的 `IconNameEnum` 项、主题、颜色资源
- 模块扫描、`IAppModule`、对话框基类、ViewModel 基类等框架接线

与「占位/demo」的区分：

| 保留 | 可纳入操作 B（询问后才动） |
|---|---|
| 未引用的演示控件 | 主窗口里仍在的演示按钮、图标展台 |
| 未引用的 Framework Converter | `throw new NotImplementedException()` 的业务方法 |
| 空壳但仍是模板分层的项目 | `*Tests`、`Demo`、`Mocks/` 下的模拟实现 |

拿不准时：**保留，并在报告里标「疑似占位，未删」**。

---

## Step 0 — 锁定交付目录与本项目

1. 解析用户给出的绝对路径，记为 `{DeliveryRoot}`。
2. 规范化后与当前工作区根目录比较：仅当 `{DeliveryRoot}` **等于**工作区根（或盘符/斜杠差异下的等价路径）时 **拒绝**，重新提示复制。`{SourceRoot}\交付\...` 这类子目录副本允许。
3. 确认 `{DeliveryRoot}` 下能看到解决方案（`*.slnx` / `*.sln`）或 `Source/`。看不到则询问是否路径给错、复制是否完整。
4. 记 `{SourceRoot}` = 当前工作区根目录（本项目）。若存在 `Generator/GeneratorConsole`，视为本模板仓库：操作 S **跳过本项目侧**（EnableTrial、本项目 installer），交付目录 installer 去 Trial 仍属操作 S。
5. 交付副本上的 Grep / 读写限定在 `{DeliveryRoot}`。操作 S 可改 `{SourceRoot}` 的 `*.hvmprj`、`project-phase.mdc`，以及 `{SourceRoot}` **和** `{DeliveryRoot}` 两边的 `Installer/*.iss`（去 Trial）。交付副本的 `project-phase.mdc` 若存在也可改为 `交付`。

---

## Step 1 — 扫描（只读）

在 `{DeliveryRoot}` 内搜索并列出命中，不要此时改文件。第 1.4 节额外扫描 `{SourceRoot}` 的 hvmprj 与两边 Installer。

### 1.1 加密与 Protected

- `*.hvmprj`、`Write-HvmConfig.ps1`、`hvm_config.json`
- `Build Release and Encrypt.bat`、`DNGuardCMD`、`DNGuard`
- `Release - Protected`
- `SecurityChecker` / `IsEncrypted`
- `AppManager` 中的 `HVM` 属性
- UI / 日志 / 关于 / 复制信息里的 `HVM`、`未加密`

### 1.2 HVM / 未加密显示控件（项目各异，禁止写死路径）

每个交付项目 UI 都可能不同。不要假设一定在 `MainWindow.xaml`。

搜索范围：全部 `*.xaml`、`*.cs`（View / ViewModel）。命中示例：

- 文本或资源：`未加密`、`HVM`
- 绑定：`AppManager.HVM`、`HVM`
- 徽章 / `TextBlock` / `Border` / `DataTrigger` / `Style.Triggers` 根据 HVM 变色或显示

记录**具体文件与控件**，准备在操作 A 中只移除这些显示，而不是整页重写。

### 1.3 操作 B 候选（询问用）

| 类型 | 搜索线索 |
|---|---|
| 测试 | `*Test*.csproj`、`Tests/`、xUnit / NUnit / MSTest、`[Fact]` / `[Test]` |
| Demo 项目 | 解决方案中名称含 `Demo` / `Sample` 的 csproj；独立 Demo 目录 |
| TODO / 占位 | `TODO`、`FIXME`、`HACK`、`占位`、`placeholder`、`NotImplementedException`、`HELLO WORLD` |
| Mock | `Mocks/`、`Mock`、`Fake`、`Stub`（注意不要把业务词「Factory」误判为 Fake） |

只列**业务侧**命中。模板基础设施即使名字像示例也不进删除候选。

### 1.4 试用开关与 installer Trial（操作 S 扫描）

- `{SourceRoot}`：读取 `*.hvmprj` 的 `<EnableTrial>`（本模板已不含 `.hvmprj`）
- **两边都搜**：`{SourceRoot}/Installer` 与 `{DeliveryRoot}/Installer` 中的 `Trial` / `试用`（本模板 installer 已不含 Trial）

当前工作区是本模板仓库时：不要改模板，也不要加回 `.hvmprj`；交付目录 installer 仍要扫描。搜索 `Trial` / `试用` 时**只看 `Installer/*.iss`**，不要把 `.hvmprj` 里的试用到期文案当成 installer 文案去改。

### 1.5 检查项（不改，只提醒）

**C. 帮助文档三件套**

- 有 `*.chmproj`？
- 同目录或 `HelpDoc/` 下是否已有 `.hhp` + `.hhc` + `.hhk`（HTML Help 三件套）？
- 是否已有 `.chm` 成品？
- 是否仍有 `.screenshot-ph` 截图占位？有则**提醒**补图/替换，不要代为改 hhp/hhc/hhk/chm。

只询问是否需要转换；**不要**生成或改 hhp/hhc/hhk/chm。日常 HelpSmith 工程只维护 `.chmproj` + `source/`。

**D. 不应随交付走的目录/文件**

是否仍存在：`.git`、`.cursor`、`.vs`、`bin`、`obj`、`*.user`、`*.suo`、参考文档、原型图（如 `原型`、`prototype`、`*.rp`、设计稿、内部 wiki 导出）。

**E. 内部 NuGet vs 本地源码**

- `PackageReference` 是否仍指向客户环境无法 restore 的内部包（本模板为 `RW.*`，源在 `Nugets`）
- 是否已改为 `ProjectReference`，或把库源码拷进交付目录
- 有无内部 feed（只读 `nuget.config`，不修改）

客户机器若没有内部 NuGet 源，仅靠 PackageReference 将无法 restore——在报告里写清楚。

**F. Clean**

- `{DeliveryRoot}` 及子项目是否还有 `bin/`、`obj/`
- 是否执行过解决方案 `dotnet clean`（根据目录是否为空/是否存在判断，不要自己跑 clean）

**G. 补充提醒（发现了就说，不改文件）**

| 项 | 看什么 |
|---|---|
| 本机绝对路径 | 源码/脚本里的 `D:\Source\` 等盘符绝对路径；有则列出位置并提醒 |
| 密钥与配置 | 连接字符串、证书、内部 URL、账号；有则提醒是否不该随交付走 |
| 产品信息 | 版本号是否仍是占位；About / 公司名 / 版权是否已改成该产品 |
| 截图占位 | HelpDoc 中 `.screenshot-ph`（与 C 重复命中时只提醒一次） |

---

## Step 2 — 询问（先问后做）

用 AskQuestion（或等价确认）一次问清。**没有回答前不改文件。**

建议问题：

1. 确认 `{DeliveryRoot}` 就是本次交付副本（是 / 路径不对）
2. 是否执行操作 S：本项目 `EnableTrial` 改为 `false`，**本项目与交付目录两边 installer 一起**去掉 Trial 字样，并把本项目阶段改为 `交付`（建议：是；两边 installer 必须一起改）
3. 是否执行操作 A：交付副本去除 HVM 加密与 Protected，并移除 HVM/未加密显示（建议：是）
4. 是否移除测试项目（附扫描清单）
5. 是否移除 demo 项目（附扫描清单）
6. 是否移除 TODO / 占位符代码（附扫描清单；模板基础设施除外）
7. 是否移除 mocking 代码（附扫描清单）
8. 检查 C～G 若有命中：只提醒，本轮不改

操作 B 四个子项要分开问，不要捆成一个「全删」。模板仓库上操作 S 仍要问交付目录 installer 去 Trial；本项目 EnableTrial / 本项目 installer 标为跳过，不要改模板。

---

## Step 3 — 执行已批准的操作

只做用户选了「是」的项。操作 A / B 范围是 `{DeliveryRoot}`。操作 S：`EnableTrial` 只改 `{SourceRoot}`（模板仓库则跳过）；installer 去 Trial **必须同时改** `{SourceRoot}` 与 `{DeliveryRoot}`（模板仓库则只改交付目录这一边）。

### 3.0 操作 S — 关闭试用（EnableTrial + 两边 installer）

用户同意后：

1. 若 `{SourceRoot}` 不是本模板仓库：所有 `{SourceRoot}/*.hvmprj` 把 `<EnableTrial>true</EnableTrial>` 改为 `<EnableTrial>false</EnableTrial>`。不要改 `TrialDays`、试用文案、LicenseSettings，也不要动交付副本里的 hvmprj（副本若执行操作 A 会删掉这些文件）。
2. **必须两边一起改 installer**（例如 `Installer (Trial)` → `Installer`；不要改产品名、AppId、其它 define）：
   - `{SourceRoot}/Installer/*.iss`（本项目；模板仓库则跳过这一边）
   - `{DeliveryRoot}/Installer/*.iss`（交付目录）
3. 禁止只改其中一边。一边没有 `Installer` 或没有 Trial 字样时，在报告里写明，另一边该改仍要改。
4. 阶段文件：若 `{SourceRoot}` 不是本模板仓库，把 `{SourceRoot}/.cursor/rules/project-phase.mdc` 的 `**当前阶段：**` 改为 `交付`。交付副本 `{DeliveryRoot}/.cursor/rules/project-phase.mdc` 若存在，同样改为 `交付`。只改这一行，不要改阶段说明正文。模板仓库跳过本项目侧，保持模板默认 `本地开发`。

### 3.1 操作 A — 去加密 / 去 Protected / 去 HVM 显示

**删除（若存在）：**

- `*.hvmprj`
- `Build Release and Encrypt.bat`
- `Write-HvmConfig.ps1`
- `SecurityChecker.cs`（若所在目录因此变空，可删空目录）

**构建脚本：** 在交付根目录新增或改写 `Build Release.bat`：

- 清理 `bin\Release`
- `dotnet build <解决方案文件> -c Release -p:DebugType=None`
- **不要**拷贝到 `bin\Release - Protected`
- **不要**调用 `DNGuardCMD` / `Write-HvmConfig.ps1`

解决方案文件名以交付目录内实际 `*.slnx` / `*.sln` 为准，不要写死 `SimpleFileExplorer`。

**安装脚本：** 所有 `Installer/*.iss` 中，把

`Release - Protected` 改为 `Release`

（例如 `bin\Release - Protected\net8.0-windows` → `bin\Release\net8.0-windows`）。多产品/多 iss 都要改。只替换路径里的 `Release - Protected` 这一段，不要误伤其它文案。`Build Installer.bat` 通常不用动。

交付目录 installer 的 Trial 字样**只由操作 S 改**（与本项目一起）。操作 A 不要单独改 Trial。用户若拒绝操作 S，两边 installer 的 Trial 都保留，并在报告里标明。

**运行时 HVM：**

- 找到 `AppManager`（或等价）对 `HVM` 的 override：改为 `=> string.Empty`
- 去掉对 `SecurityChecker` 的 using / 调用
- `RW.Base.WPF` 的 `AppManager` 没有 `HVM`。若业务侧仍有 override 或诊断传参，删除即可

**界面（按扫描结果，项目各异）：**

- 有「未加密 / HVM」徽章、TextBlock、Trigger 就只删这些控件与绑定
- ViewModel「复制软件信息」里若有 `HVM 状态：...` 行则去掉该行
- 启动日志若有 `HVM: {AppManager.HVM}` 则去掉该条日志
- 没有对应 UI 则跳过，不要为了「对称」去改无关 XAML

改完后在交付目录内确认：无 `*.hvmprj`、无 `DNGuardCMD`、无 `Release - Protected`、无 `SecurityChecker.cs`；UI 不再显示「未加密」；残留的 `HVM` 仅允许是空 override 与诊断传参。

向用户说明发布顺序：先 `Build Release.bat`，再 `Installer\Build Installer.bat`。

### 3.2 操作 B — 仅删除用户点名同意的清单项

- 只删 Step 2 中用户选「是」且已列出的文件/项目
- 从解决方案文件中移除对应 csproj
- 删除 Mock 后，检查 DI 是否仍注册 Mock；若真实实现不存在，**停止删除并报告**，不要留下无法编译的容器注册
- 不要顺手清理「没引用的模板类」

若用户未同意任何 B 项：跳过。

---

## Step 4 — 检查项报告（不改文件）

即使操作 S / A / B 已做完，仍输出检查 C～G。格式：

```markdown
## 交付检查报告
交付目录：{DeliveryRoot}
本项目：{SourceRoot}（或：当前是模板仓库，操作 S 已跳过本项目侧）

### 已执行的操作
- S 本项目 EnableTrial=false；两边 installer 去 Trial；本项目阶段改为交付：是/否/本项目因模板仓库跳过但交付目录已改
- A 去加密：是/否/无需
- B 测试/demo/TODO/mock：各写是否及删了哪些

### 仅检查（未改，有则提醒）
| 项 | 状态 | 说明 | 建议 |
|---|---|---|---|
| C 帮助文档 .chmproj → .hhp 三件套；截图占位 | … | … | 是否由用户在 HelpSmith 导出 / 补图 |
| D .git / .cursor / .vs / bin / 参考文档 / 原型图 | 仍存在的列出 | … | 交付前是否手动删 |
| E 内部 NuGet → 本地引用或源码拷贝 | 仍是 PackageReference / 已本地化 | 列出 `RW.*` 等 | 客户能否离线 restore |
| F 解决方案 Clean（bin/obj） | 未清理 / 已干净 | … | 是否手动 clean |
| G 绝对路径 / 密钥配置 / 产品信息 | 有命中则列出 | … | 人工确认 |
```

检查项只提醒；本 skill **本轮不做**这些更改。

---

## Step 5 — 验收

- [ ] 交付副本改动只在 `{DeliveryRoot}`；本项目仅允许操作 S（EnableTrial + installer Trial + 阶段改为交付）
- [ ] 本项目 `.hvmprj` 的 `EnableTrial` 已是 `false`（或已因模板仓库跳过并说明）
- [ ] 本项目 `project-phase.mdc` 当前阶段已是 `交付`（或已因模板仓库跳过并说明）
- [ ] 本项目与交付目录 installer **两边都已**去掉 Trial / 试用字样（未只改一边；模板仓库则本项目 installer 保持原样，交付目录必须已改）
- [ ] 交付副本无 `*.hvmprj` / `DNGuardCMD` / `Release - Protected` / `SecurityChecker.cs`
- [ ] 交付副本安装脚本指向 `bin\Release\...`
- [ ] 若原先有 HVM/未加密控件，页面上已消失
- [ ] 仅残留的 `HVM` 为空 override 与诊断参数
- [ ] 未删除无引用的模板基础设施代码
- [ ] 操作 B 只包含用户明确同意的项
- [ ] 检查 C～G 已提醒且未擅自修改
