# Simple File Explorer

基于 `.NET 10` 与 `WPF` 从头构建的高性能、高密度、面向开发者与重度桌面用户的 Windows 文件资源管理器。

---

## 核心特性

### 1. 极致轻快与单进程多窗口地基
- **无容器毫秒级冷启动**：关闭 Autofac IoC 反射扫描与启动闪屏（`EnableContainer = false`），配置与多标签会话采用 `System.Text.Json` 轻量持久化。
- **单进程多窗口 + 命名管道协同**：外部命令行或系统文件夹右键传入路径时，经命名管道秒速投递至最近活跃窗口新建标签；应用内 `Ctrl+N` 秒开同进程独立窗口（共享图标、缩略图与 MFT 索引缓存，便于双窗并排跨目录拖拽对拷）。
- **自研像素级虚拟化渲染引擎**：抛弃原生笨重的 `DataGrid` 与嵌套 `TreeView`，自研轻量像素平滑滚动详细信息视图（`ExplorerDetailsView`，支持列头拖拽调宽与左右换位）、二维虚拟化缩略图网格视图（`ExplorerThumbnailsView`）、「此电脑」横向宽容量条/多列磁贴视图（`ExplorerThisPcView`）与扁平懒加载目录树（`ExplorerTreeView`），全视图原生支持**可折叠虚拟化分组**（按修改/创建日期、类型、大小分级、首字母、驱动器类型分组，单击组标题一键全选整组），内置慢速/离线网络盘异步超时熔断隔离。
- **文件夹视图规则引擎（Folder View Profiles）**：维护「全局默认文件夹视图」与「此电脑默认视图」双基准（临时调列宽/切视图不污染全局默认），支持按精确路径（含子文件夹）、通配符（如 `F:\Collection\Patreon\*; *\Screenshots*`）或正则绑定专属视图（如图片/视频目录自动套用 `280px` 最大缩略图 + 按修改日期分组），按智能精确度优先级自动匹配并支持分项继承。
- **集中式分片缩略图磁盘缓存与全目录预生成**：缩略图默认采用无黑边**等比裁剪铺满（`UniformToFill` / StretchToFill）**（可快切 `Uniform / Fill / ScaleDown`），进入目录后台双优先级自动预生成全目录缩略图并持久化至 `LocalAppData` 分片缓存（24B 头内联原始分辨率，绝不污染原图目录，跨重启秒开）。
- **原生内置「回收站」与可配置系统目录树**：左侧目录树在「此电脑」盘符上方挂载可展开子树的系统入口（`用户主目录 / 桌面 / 下载 / 文档 / OneDrive` 等均可勾选显隐与排序），底部内置独立「回收站」节点，支持标签页内原生浏览（`原位置 / 删除日期` 专属列）、安全无覆盖还原、彻底删除、右键清空与拖入删除（配深浅色主题「移动 / 复制 / 取消」防误触拖拽确认弹窗）。
- **纯自研语义主题、图标与像素级紧凑度定制**：内置 `深色 / 浅色 / 跟随系统` 实时热切换（联动 Windows 11 原生 `DWMWA_USE_IMMERSIVE_DARK_MODE` 沉浸标题栏）、4 档全局紧凑度预设 + 23 项五大区域直接数值边距输入（支持 `0` 与负数）、`RW.Icons 2.0` 锐利矢量图标 + 后台 STA 原生 Shell 图标异步 LRU 缓存，全界面严格遵守正偶数字号阶梯规范（`10 ~ 28 px`）。

### 2. UIPI 安全双进程 NTFS MFT / USN 秒级索引引擎
- **拖拽 100% 畅通的双进程架构**：主窗口始终保持**普通用户权限（`asInvoker` / Medium Integrity）**运行，确保桌面、浏览器、微信、IDE 向本软件拖入文件绝不被 Windows UIPI 安全策略拦截；按需通过单二进制 `--ntfs-indexer-daemon` 无窗口提权守护子进程直读本地 NTFS 卷 `$MFT` 物理簇并实时监听 `USN Change Journal` 增量日志，经显式 SDDL 安全命名管道通信。
- **文件夹大小 `0ms` 免扫直显 & 全盘毫秒秒搜**：本地已索引 NTFS 卷进入任意目录即刻直显所有子文件夹总大小与 `[N]` 文件计数，全盘数十万至百万级文件毫秒级瞬时搜索；未开启索引或访问非 NTFS / 网络盘时自动无感回退至 `Shift+F5` 按需计算与 `FindFirstFileExW` 流式扫描。

### 3. 压缩包免解压内联直读浏览 VFS
- 原生挂载 `ArchiveFileSystemProvider`（`archive://<path>!/<inner>`），支持 **`.zip / .7z / .rar / .tar / .tar.gz / .tgz / .tar.bz2 / .tbz2 / .tar.xz / .txz`**（自动兼容老旧 ANSI/CP936 中文压缩包文件名）。
- 双击压缩包直接在当前标签页像普通文件夹一样分层进入、面包屑跳转、自底向上汇总包内子目录大小、`Ctrl+F` 包内 `< 1ms` 过滤、`F3` 右侧免落盘流式预览，以及 `Ctrl+C -> Ctrl+V` 或直接拖拽包内文件到外部目录按需安全解压（内置 Zip-Slip 路径越界防护）。

### 4. 零文件锁右侧内联预览面板（`F3` / `Alt+P`）
所有预览一律以 `FileShare.ReadWrite | FileShare.Delete` 读入内存后立即释放文件句柄，**绝不锁死正在查看或等待编译覆盖的文件**：
- **代码 / 文本 / 日志**：自动嗅探 `UTF-8 / UTF-16 / UTF-32 / GB18030` 编码与行尾符，零行高漂移带行号只读速览；
- **结构化数据**：`.json / .jsonc`（容忍 `//` 注释与尾随逗号）大纲摘要与中文免转义缩进美化、Markdown 排版、`CSV / TSV` 引号感知斑马纹表格（均可一键切换源码）；
- **图像、字体与多页 PDF**：高清图像缩放平移与像素尺寸角标；`.ttf / .otf / .ttc` OpenType SFNT 表元数据解析与多字号中英数瀑布流样张（`XXH3` 内容寻址零锁渲染）；基于系统原生 Direct2D（`Windows.Data.Pdf`）的 `.pdf` 多页高清翻页速览；
- **程序集与二进制诊断**：`.exe / .dll` 免反编译直读 PE 架构（`x64 / ARM64 / x86 / AnyCPU`）、子系统、版本资源、`.NET TargetFramework` 与依赖程序集清单；未知二进制回退至十六进制速览。

### 5. 开发者与效率工具箱
- **SFE 颜色过滤器表达式引擎**：支持通配、正则、`folder:empty|leaf|branch`、`pathlen:>=260`、文件属性、容量区间与相对修改时间的布尔组合着色规则，配三层渐进式可视化规则编辑器与左树激活路径 `L` 型彩色追踪线。
- **文件占用一键揪凶手 & 可视化批量重命名**：基于 Windows `Restart Manager API` 秒查锁死文件/目录的进程并支持一键结束进程自动重试；多选 `F2` / `Ctrl+M` 打开带实时冲突拦截与 `Ctrl+Z` 整批可逆撤销的批量重命名工作台。
- **极速重复文件查杀与空间占用下钻（`Ctrl+Shift+D`）**：「同大小初筛（直连 MFT）→ 首尾 4 KB `XXH3-64` 边缘指纹 → 并行全量 `XXH3-64`」三级漏斗极速查重，支持智能保留策略并安全移入系统回收站；同窗集成目录空间占比条与子树前 100 大文件下钻分析。
- **Git 原生感知与日常顺手细节**：状态栏分支与 `M / + / ? / D / !` 变更标记、`Ctrl+Shift+B` 一键隐藏 `bin / obj / node_modules` 构建噪音、顶栏 VS / VS Code / 自定义外部工具槽、`Ctrl+Shift+S` 标签组快照、`Ctrl+Shift+T` 恢复已关闭标签、地址栏 `Tab` 路径自动补全、剪贴板截图/文本 `Ctrl+V` 直存 `.png / .txt` 文件、动态扩展列（图像尺寸比例、音视频时长码率、PE 版本、`XXH3 / SHA-256` 哈希校验列）及免 UAC `HKCU` 系统文件夹右键菜单开关。

---

## 常用快捷键速查

| 类别 | 快捷键 | 功能说明 |
| :--- | :--- | :--- |
| **标签与窗口** | `Ctrl+T` / `Ctrl+W` / `Ctrl+Shift+T` | 新建标签页 / 关闭当前标签页 / 恢复最近关闭的标签页 |
| | `Ctrl+Tab` / `Ctrl+Shift+Tab` | 循环切换下一个 / 上一个标签页 |
| | `Ctrl+N` / `Ctrl+Shift+S` | 新建同进程独立窗口 / 保存当前标签组工作区快照 |
| **导航与地址栏** | `Alt+Left` / `Alt+Right` / `Alt+Up` | 后退 / 前进 / 返回上级目录（自动高亮刚退出的子目录） |
| | `Ctrl+L` / `Alt+D` / `F4` | 聚焦地址栏明文编辑态（支持 `Tab` 逐级路径自动补全） |
| | `F5` / `Shift+F5` | 刷新当前视图 / 按需计算并缓存当前目录所有子文件夹大小 |
| **过滤与搜索** | `Ctrl+Shift+F` / `Ctrl+F` | 当前目录实时过滤 / 递归子目录搜索（已索引卷自动走 MFT 秒搜） |
| **视图与预览** | `Ctrl+Shift+1` / `Ctrl+Shift+2` | 切换详细信息表格视图 / 虚拟化缩略图网格视图 |
| | `Ctrl+Shift+V` | 将当前视图模式、分组与列布局一键保存为当前目录专属视图规则 |
| | `F3` / `Alt+P` | 开合右侧零文件锁内联预览面板 |
| | `Ctrl + 鼠标滚轮` | 表格偶数字号阶梯缩放 / 缩略图卡片无级缩放 / 预览画布缩放 |
| | `Ctrl+Shift+B` | 切换「开发者清爽模式」（一键隐藏/恢复构建与版本控制噪音目录） |
| **文件与工具** | `F2` / `Ctrl+M` | 单项原位重命名（`>= 260` 字符预警）/ 多选可视化批量重命名 |
| | `Ctrl+Shift+N` | 新建文件夹并立即进入内联重命名 |
| | `Ctrl+C / X / V` | 复制 / 剪切 / 粘贴（支持剪贴板截图或纯文本直存文件、压缩包内按需解压） |
| | `Delete` / `Shift+Delete` | 移入系统回收站 / 永久删除（经原生 `IFileOperation` 执行） |
| | `Ctrl+Z` / `Ctrl+Y` | 撤销 / 重做最近一次应用内文件操作 |
| | `Ctrl+Shift+D` / `Ctrl+Shift+H` | 打开空间占用下钻与极速重复文件查杀 / 计算选中项 `XXH3 / SHA-256` 哈希 |
| | `Shift + 右键` / `Ctrl+,` | 直接唤起原生 Win32 系统扩展右键菜单 / 打开配置中心 |

---

## 目录结构

```text
SimpleFileExplorer/
├── Source/
│   ├── SimpleFileExplorer/            # 主程序（单进程多窗口管理、主工作台视图、虚拟化列表/网格/树与业务对话框）
│   ├── SimpleFileExplorer.Framework/  # 框架层（VFS 契约、本地与压缩包 Provider、MFT/USN 引擎、IFileOperation、零锁预览、空间与查重服务、深浅色主题）
│   ├── SimpleFileExplorer.Resources/  # 多档位光学定制 AppIcon.ico 与静态资源
│   ├── SimpleFileExplorer.Strings/    # 多语言字符串资源
│   ├── SimpleFileExplorer.Shared/     # 共享常量与输入安全限长（InputLimits）
│   └── SimpleFileExplorer.Tests/      # xUnit 全链路回归测试套件
├── Installer/                         # Inno Setup 7 安装/卸载脚本（支持 x64 / ARM64 与自动清理右键注册表）
├── Nugets/                            # 仓库内置本地离线私有 NuGet 依赖包
└── ROADMAP.md                         # 架构基线与 M1 ~ M24 演进档案
```

---

## 本地构建、测试与安装包编译

### 环境要求
- Windows 10 `19041`（2004）或 Windows 11（`x64` / `ARM64`）
- `.NET 10.0 SDK`
- （可选，用于编译安装包）`Inno Setup 7.0+`

### 1. 编译与运行单元测试
```powershell
# Debug 开发构建（零警告门禁）
dotnet build "SimpleFileExplorer.slnx" -c Debug -p:TreatWarningsAsErrors=true

# 运行全套单元测试
dotnet test "Source\SimpleFileExplorer.Tests\SimpleFileExplorer.Tests.csproj" -c Debug -p:TreatWarningsAsErrors=true
```

### 2. 构建 Release 产物并生成 Windows 安装包
```powershell
# 1) 构建纯净 Release 产物（自动剥离一切调试探针 DLL 与非 Windows runtimes）
dotnet build "SimpleFileExplorer.slnx" -c Release -p:TreatWarningsAsErrors=true

# 2) 调用 Inno Setup 7 一键打包脚本（产物输出至 Installer\Setup Files\）
cmd /c ""Installer\Build Installer.bat" --no-pause --arch x64"
```
> 若需制作内嵌 `.NET 10 Desktop Runtime` 的纯离线安装包，可按 `Installer\Prerequisites\README.txt` 中的文件名与 SHA-256 指引放入官方运行时安装程序，脚本在编译时会自动启用 `dontcopy nocompression` 按需极速解包。

---

## 版权信息

Copyright © 2026 **RainbowWolfer**. All rights reserved.
