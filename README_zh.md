<div align="center">

<img src="Source/SimpleFileExplorer.Resources/Images/AppIcon.png" alt="Simple File Explorer Logo" width="104" height="104" />

# Simple File Explorer

**一款轻快、支持多标签的 Windows 文件资源管理器，内置零锁预览、压缩包直读与可选 NTFS 秒级索引。**

*基于 .NET 10 与 WPF 构建，兼顾台式机高密度浏览与 Surface 触屏操控体验。*

[English](README.md) | 简体中文

[![CI](https://github.com/RainbowWolfer/SimpleFileExplorer/actions/workflows/ci.yml/badge.svg)](https://github.com/RainbowWolfer/SimpleFileExplorer/actions/workflows/ci.yml)
[![Latest Release](https://img.shields.io/github/v/release/RainbowWolfer/SimpleFileExplorer?include_prereleases&style=flat-square)](https://github.com/RainbowWolfer/SimpleFileExplorer/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/RainbowWolfer/SimpleFileExplorer/total?style=flat-square)](https://github.com/RainbowWolfer/SimpleFileExplorer/releases)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20(x64%20%7C%20ARM64)-0078D6?style=flat-square&logo=windows)](https://github.com/RainbowWolfer/SimpleFileExplorer/releases)
[![.NET](https://img.shields.io/badge/.NET-10.0%20WPF-512BD4?style=flat-square&logo=dotnet)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/github/license/RainbowWolfer/SimpleFileExplorer?style=flat-square)](LICENSE)

[官网](https://rainbowwolfer.github.io/SimpleFileExplorer/) · [下载](https://github.com/RainbowWolfer/SimpleFileExplorer/releases/latest) · [社区讨论](https://github.com/RainbowWolfer/SimpleFileExplorer/discussions) · [反馈 Bug](https://github.com/RainbowWolfer/SimpleFileExplorer/issues/new?template=bug_report.yml) · [功能建议](https://github.com/RainbowWolfer/SimpleFileExplorer/issues/new?template=feature_request.yml) · [更新日志](CHANGELOG.md)

</div>

---

## 界面预览

<p align="center">
  <img src="docs/images/overview-dark.png" alt="深色主题下的多标签栏、颜色着色文件列表、目录树路径追踪线与右侧 Markdown 预览面板" width="900" />
  <br />
  <sub><b>多标签页、颜色着色与 Markdown 预览</b>：多目录并排切换、左侧 L 型路径追踪线一目了然，按 <code>F3</code> 即可在右侧实时预览文件。</sub>
</p>

<p align="center">
  <img src="docs/images/archive-bottom-preview.png" alt="压缩包内浏览态：暖琥珀色只读提示横幅、联动着色的地址栏与底部停靠预览面板" width="900" />
  <br />
  <sub><b>压缩包免解压直读与底部预览</b>：直接双击进入 <code>.zip</code>、<code>.7z</code>、<code>.rar</code> 与 <code>.tar.*</code>，顶部醒目横幅区分只读归档状态并附快捷解压与退出按钮，预览面板支持右侧 / 底部自由停靠。</sub>
</p>

<p align="center">
  <img src="docs/images/light-theme.png" alt="浅色主题与结构化 JSON 大纲及格式化预览" width="900" />
  <br />
  <sub><b>浅色主题与结构化 JSON 预览</b>：支持深色 / 浅色 / 跟随系统热切换，预览 JSON、CSV、代码、图片、字体、PDF 与 .NET 程序集时均不锁死磁盘文件。</sub>
</p>

---

## 核心亮点

- **冷启动轻快与流畅虚拟化视图**：摒弃沉重的启动容器，自研虚拟化详细信息、缩略图网格、「此电脑」与扁平目录树视图，支持可折叠分组、慢速网络盘超时隔离，以及单进程多标签 / 多窗口协同（`Ctrl+N` 新建窗口，`Ctrl+Shift+T` 恢复已关闭标签）。
- **零文件锁内联预览（支持右侧 / 底部停靠）**：按 `F3` / `Alt+P` 实时预览代码、日志、Markdown、CSV 表格、JSON/JSONC 结构大纲、图片、字体样张、多页 PDF 与 PE/.NET 程序集信息。可在预览栏标题条、工具栏按钮右键菜单或设置中一键切换**右侧 / 底部停靠**（分别记忆宽高）。读取后立即释放句柄，绝不锁文件。
- **压缩包直读与回收站状态横幅**：双击 `.zip`、`.7z`、`.rar`、`.tar`、`.tar.gz`、`.tar.bz2`、`.tar.xz`、`.nupkg` 直接像普通文件夹一样分层浏览，配合暖琥珀色只读横幅显示格式、压缩前后大小、文件/目录数、加密提示及「解压到同级 / 解压到... / 退出」快捷操作；回收站也配有独立玫红色横幅与「还原全部 / 清空回收站...」。
- **可选 NTFS MFT / USN 秒级索引**：按需开启双进程索引守护后，本地 NTFS 卷可秒显文件夹大小并实现全盘毫秒级搜索；主窗口始终保持普通用户权限运行，从浏览器、微信或 IDE 拖入文件绝不被 UIPI 拦截。
- **文件夹视图规则与集中式缩略图缓存**：既保持干净的全局默认布局，又可为特定路径、通配符或正则目录绑定专属视图模式、分组与列宽；缩略图后台预生成并写入 `LocalAppData` 分片缓存，不污染原图目录。
- **顺手的日常效率工具箱**：文件/文件夹颜色过滤规则、支持 `Ctrl+Z` 撤销的多选批量重命名（`Ctrl+M`）、文件占用进程定位、极速重复文件查重与空间占用下钻（`Ctrl+Shift+D`）、Git 分支与状态提示、`Ctrl+Shift+B` 一键隐藏构建噪音、剪贴板截图/文本 `Ctrl+V` 直存文件，以及深浅色与跟随系统主题。

---

## 常用快捷键与手势

| 操作 | 快捷键 / 手势 |
| --- | --- |
| 新建标签 · 关闭标签 · 恢复已关闭标签 | `Ctrl+T` · `Ctrl+W`（或中键点击） · `Ctrl+Shift+T` |
| 后退 · 前进 · 返回上级 | `Alt+Left` · `Alt+Right` · `Alt+Up` |
| 编辑地址栏（支持 `Tab` 自动补全） | `Ctrl+L` / `Alt+D` / `F4` |
| 实时过滤 · 递归搜索 | `Ctrl+Shift+F` · `Ctrl+F` |
| 详细信息视图 · 缩略图视图 | `Ctrl+Shift+1` · `Ctrl+Shift+2` |
| 开关内联预览面板 | `F3` / `Alt+P` |
| 重命名 · 批量重命名 · 新建文件夹 | `F2` · `Ctrl+M` · `Ctrl+Shift+N` |
| 计算文件夹大小 · 空间占用与查重 | `Shift+F5` · `Ctrl+Shift+D` |
| 开发者清爽模式（隐藏构建噪音） | `Ctrl+Shift+B` |
| 保存专属文件夹视图规则 · 打开设置 | `Ctrl+Shift+V` · `Ctrl+,` |
| 缩放表格字号或缩略图尺寸 | `Ctrl + 鼠标滚轮` |
| 原生系统扩展右键菜单 | `Shift + 右键` |

---

## 下载

### 系统要求
- Windows 10（19041 及以上）或 Windows 11，原生支持 **x64** 与 **ARM64**。

### 该下哪个文件？
每个 [Release](https://github.com/RainbowWolfer/SimpleFileExplorer/releases/latest) 固定提供 4 个安装包与便携版：

1. **x64 还是 ARM64？** 绝大多数电脑选 `Win64`（x64）；高通骁龙本或平板（如 Surface Pro 11）选 `ARM64`。
2. **安装版还是便携版？**
   - **安装版（Installer）** 体积小巧（框架依赖），电脑缺少 [.NET 10 桌面运行时](https://dotnet.microsoft.com/download/dotnet/10.0) 时会自动下载安装，默认装入 `C:\Program Files\RainbowWolfer\Simple File Explorer\`，并支持添加资源管理器文件夹右键入口。
   - **便携版（Portable）** 内置完整 .NET 10 运行时，单文件 `.exe` 免安装、免管理员权限，放进任意目录或 U 盘双击即用。

| 文件 | 说明 |
| --- | --- |
| `SimpleFileExplorer_V*_Win64_Installer.exe` | x64 安装版，框架依赖（**绝大多数电脑推荐**） |
| `SimpleFileExplorer_V*_Win64_Portable.exe` | x64 单文件便携版 `.exe`，自包含免安装 |
| `SimpleFileExplorer_V*_ARM64_Installer.exe` | ARM64 安装版，框架依赖（**骁龙本 / Surface Pro 推荐**） |
| `SimpleFileExplorer_V*_ARM64_Portable.exe` | ARM64 单文件便携版 `.exe`，自包含免安装 |

> [!NOTE]
> **关于 Windows SmartScreen 提示**：本项目未购买商业代码签名证书，首次运行时 Windows 可能会提示 *“Windows 已保护你的电脑”*，点击 **“更多信息 → 仍要运行”** 即可。所有发行包均由 GitHub Actions 从公开源码自动编译生成，可配合 `SHA256SUMS.txt` 校验文件哈希。

---

## 关于这个项目

- **为什么做它**：日常需要在台式机和 Surface Pro 上高频翻看代码仓库、归档包与大量素材目录，希望有一个启动快、支持多标签与颜色规则、预览不锁文件、界面也足够克制顺手的资源管理器。
- **开发方式**：开发过程配合了 AI 编程助手协作，架构取舍、交互与视觉打磨由我把控，并通过 `.editorconfig` 风格约束、零警告编译门禁与单元测试回归。
- **隐私边界**：软件本身 100% 纯本地离线运行，零遥测、无任何后台联网请求。

---

## 从源码构建

### 环境要求
- Windows 10（19041+）或 Windows 11
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- 可选：Visual Studio 2026 或 JetBrains Rider
- 可选（打包安装包）：[Inno Setup 7](https://jrsoftware.org/isinfo.php)

```powershell
git clone https://github.com/RainbowWolfer/SimpleFileExplorer.git
cd SimpleFileExplorer

# nuget.config 已配置 ./Nugets 本地包源，会自动还原内部包
dotnet restore SimpleFileExplorer.slnx
dotnet build SimpleFileExplorer.slnx -c Debug -m:1 -warnaserror
dotnet test Source/SimpleFileExplorer.Tests/SimpleFileExplorer.Tests.csproj -c Debug -m:1 --no-build

# 一键构建全部 4 个发行包（Win64 / ARM64 × Installer / Portable）
powershell -ExecutionPolicy Bypass -File "Scripts\Build Release Matrix.ps1"
```

---

## 开源协议

基于 [MIT License](LICENSE) 开源。Copyright © 2026 **RainbowWolfer**.
