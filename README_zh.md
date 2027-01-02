<div align="center">

<img src="Source/SimpleFileExplorer.Resources/Images/AppIcon.png" alt="Simple File Explorer Logo" width="104" height="104" />

# Simple File Explorer

**一款轻快顺手、支持多标签与全键盘流的 Windows 文件资源管理器，专为日常高频目录浏览、代码素材管理与大工作区协同打造。**

*基于 .NET 10 与 WPF 构建，兼顾台式机高密度操作与 Surface 触屏体验。*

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

## 核心功能与协同

- **多标签、灵活布局与高密度虚拟化视图**：单进程多标签 / 多窗口并排协同（支持标签锁定、自定义别名、工作区快照与 `Ctrl+Shift+T` 恢复），顶部命令栏支持三种停靠布局与按实际宽度自动 `»` 溢出，底部状态栏支持全宽/工作区跨度切换，左侧目录树支持 `F8` 手动显隐与 `L` 型路径追踪线，配合虚拟化详细信息表、支持自定义预设与分卷磁盘缓存的缩略图网格，以及一键拉平层级的**展开视图**（`Ctrl+B` / `Alt+4`）。
- **快速跳转、独立搜索标签与双槽快捷键**：按 `Ctrl+P` 在标签页、快速访问、路径别名、最近目录与系统特殊文件夹间模糊直达；支持字符快跳、毫秒级实时过滤（`Ctrl+Shift+F`）、独立多条件递归搜索标签页（`Ctrl+Alt+F`）、面包屑 `Tab` 补全，以及全部操作的**第一 / 第二双快捷键**自定义录制与冲突检测。
- **按目录定制的专属视图与颜色规则**：在保持清爽全局默认布局的同时，可按精确路径、通配符或正则为图片库、代码仓自动切换缩略图尺寸、分组或列宽（`Ctrl+Shift+V`），并按扩展名、空目录/叶目录、容量或修改时间为项目着色。
- **侧边/底部预览（`F3` / `Alt+P`）与空格悬浮速览（`Space`）**：不锁文件即看代码、日志、Markdown、CSV 表格、结构化 JSON、Hex/ASCII 联动十六进制、图片、音视频媒体、字体样张、多页 PDF 与 .NET 程序集元数据；既可常驻停靠在右侧或底部，也可选中文件直接按 `Space` 弹出居中悬浮预览大窗并用方向键连续翻看。
- **压缩包直读、日常工具箱与外置语言包**：双击直接分层浏览 `.zip`、`.7z`、`.rar`、`.tar.*`、`.nupkg`，支持包内 `Ctrl+C`/`Ctrl+X` 跨应用复制粘贴与直接拖出解压；内置剪贴板内容查看器、可撤销批量重命名（`Ctrl+M`）、空间占用分析与三级查重（`Ctrl+Shift+D`）、占用进程定位、状态栏 Git 分支提示、系统文件夹/工具快捷入口、配置一键导出/导入、按需开启的本地 NTFS MFT 秒级索引，以及开箱即用的中英双语外置 JSON 语言包（可在 `Languages/` 目录自由扩展）。

---

## 常用快捷键与手势

> 下表所有操作均可在 **设置 → 快捷键配置**（`Ctrl+,`）中自定义第一、第二两套按键。

| 操作 | 默认快捷键 / 手势 |
| --- | --- |
| 新建标签 · 关闭标签 · 恢复已关闭标签 | `Ctrl+T` · `Ctrl+W`（或中键点击） · `Ctrl+Shift+T` |
| 后退 · 前进 · 返回上级 | `Alt+Left` · `Alt+Right` · `Alt+Up` |
| 编辑地址栏（支持 `Tab` 自动补全） | `Ctrl+L` / `Alt+D` / `F4` |
| 打字快跳 / 实时过滤 / 递归搜索 / 独立搜索标签 | 直接输入字符 / `Ctrl+Shift+F` / `Ctrl+F` / `Ctrl+Alt+F` |
| 快速跳转面板 / 显示或隐藏左侧目录树 | `Ctrl+P` / `F8` |
| 详细信息视图 / 缩略图视图 / 展开视图 | `Ctrl+Shift+1` / `Ctrl+Shift+2` / `Ctrl+B`（`Alt+4`） |
| 空格键悬浮预览 / 开关内联预览面板 | `Space` / `F3` 或 `Alt+P` |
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
每个 [Release](https://github.com/RainbowWolfer/SimpleFileExplorer/releases/latest) 固定提供 4 个发行包：

1. **x64 还是 ARM64？** 绝大多数电脑选 `Win64`（x64）；高通骁龙本或平板（如 Surface Pro 11）选 `ARM64`。
2. **安装版还是便携版？**
   - **安装版（Installer）** 体积小巧（框架依赖），安装时可自由选择 **为所有用户安装（管理员）** 或 **仅为当前用户安装**；缺少 [.NET 10 桌面运行时](https://dotnet.microsoft.com/download/dotnet/10.0) 时会自动引导下载安装。
   - **便携版（Portable）** 为轻量框架依赖 `.zip` 压缩包，内含单文件主程序、FFmpeg 预览库与外置 `Languages/*.json` 语言包；需系统已安装 [.NET 10 桌面运行时](https://dotnet.microsoft.com/download/dotnet/10.0)，解压到任意目录即用，免安装。

| 文件 | 说明 |
| --- | --- |
| `SimpleFileExplorer_V*_Win64_Installer.exe` | x64 安装版，框架依赖（**绝大多数电脑推荐**） |
| `SimpleFileExplorer_V*_Win64_Portable.zip` | x64 便携版 `.zip`，框架依赖免安装 |
| `SimpleFileExplorer_V*_ARM64_Installer.exe` | ARM64 安装版，框架依赖（**骁龙本 / Surface Pro 推荐**） |
| `SimpleFileExplorer_V*_ARM64_Portable.zip` | ARM64 便携版 `.zip`，框架依赖免安装 |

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
