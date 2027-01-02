<div align="center">

<img src="Source/SimpleFileExplorer.Resources/Images/AppIcon.png" alt="Simple File Explorer Logo" width="104" height="104" />

# Simple File Explorer

**A fast, keyboard-friendly tabbed file manager for Windows, built for everyday browsing across folders, archives and large workspaces.**

*Built with .NET 10 and WPF for snappy high-density desktop workflows and touch-friendly Surface controls.*

English | [简体中文](README_zh.md)

[![CI](https://github.com/RainbowWolfer/SimpleFileExplorer/actions/workflows/ci.yml/badge.svg)](https://github.com/RainbowWolfer/SimpleFileExplorer/actions/workflows/ci.yml)
[![Latest Release](https://img.shields.io/github/v/release/RainbowWolfer/SimpleFileExplorer?include_prereleases&style=flat-square)](https://github.com/RainbowWolfer/SimpleFileExplorer/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/RainbowWolfer/SimpleFileExplorer/total?style=flat-square)](https://github.com/RainbowWolfer/SimpleFileExplorer/releases)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20(x64%20%7C%20ARM64)-0078D6?style=flat-square&logo=windows)](https://github.com/RainbowWolfer/SimpleFileExplorer/releases)
[![.NET](https://img.shields.io/badge/.NET-10.0%20WPF-512BD4?style=flat-square&logo=dotnet)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/github/license/RainbowWolfer/SimpleFileExplorer?style=flat-square)](LICENSE)

[Website](https://rainbowwolfer.github.io/SimpleFileExplorer/) · [Download](https://github.com/RainbowWolfer/SimpleFileExplorer/releases/latest) · [Discussions](https://github.com/RainbowWolfer/SimpleFileExplorer/discussions) · [Report a Bug](https://github.com/RainbowWolfer/SimpleFileExplorer/issues/new?template=bug_report.yml) · [Request a Feature](https://github.com/RainbowWolfer/SimpleFileExplorer/issues/new?template=feature_request.yml) · [Changelog](CHANGELOG.md)

</div>

---

## Preview

<p align="center">
  <img src="docs/images/overview-dark.png" alt="Dark theme showing tabs, color-coded file list, active path guide line and Markdown preview pane" width="900" />
  <br />
  <sub><b>Tabs, color-coded browsing and Markdown preview</b>: open multiple folders side by side, trace your current folder in the tree, and read files right inside the preview pane (<code>F3</code>).</sub>
</p>

<p align="center">
  <img src="docs/images/archive-bottom-preview.png" alt="Inside a ZIP archive with an amber context banner, matching address bar and bottom-docked preview pane" width="900" />
  <br />
  <sub><b>Inline archive browsing &amp; bottom-docked preview</b>: step directly into <code>.zip</code>, <code>.7z</code>, <code>.rar</code> and <code>.tar.*</code> archives with a clear read-only banner, quick extract actions, and a toggleable right/bottom preview pane.</sub>
</p>

<p align="center">
  <img src="docs/images/light-theme.png" alt="Light theme showing structured JSON preview alongside formatted output" width="900" />
  <br />
  <sub><b>Light theme &amp; structured JSON preview</b>: switch cleanly between Dark, Light and System themes, and inspect JSON, CSV, code, images, fonts, PDFs and .NET assemblies without locking files on disk.</sub>
</p>

---

## Highlights

- **Tabs, customizable chrome & virtualized views**: Manage folders side by side with single-process multi-tab and multi-window support (tab locking, custom aliases, workspace snapshots, `Ctrl+Shift+T` restore), flexible top command bar & status bar layouts with automatic `»` overflow, manual sidebar toggle (`F8`), an L-shaped active path guide line in the folder tree, smooth virtualized Details, Thumbnails (with custom size presets & chunked disk cache) and This PC views, and **Branch View** (`Ctrl+B` / `Alt+4`).
- **Quick Jump, dedicated search tabs & dual-slot shortcuts**: Jump across tabs, Quick Access, path aliases, recent folders and system folders with **Quick Jump** (`Ctrl+P`), filter large directories in milliseconds (`Ctrl+Shift+F`), run multi-criteria recursive searches in dedicated tabs (`Ctrl+Alt+F`), autocomplete paths in the breadcrumb bar (`Tab`), and customize **primary + secondary shortcuts** with conflict detection.
- **Per-folder view presets & color filter rules**: Keep clean global defaults while binding custom view modes, grouping, column layouts or thumbnail sizes to specific paths, wildcards or regex rules (`Ctrl+Shift+V`). Highlight files and folders by extension, empty/leaf folder status, size, age or pattern.
- **Dockable preview pane (`F3` / `Alt+P`) & Quick Look (`Space`)**: Inspect code, logs, Markdown, CSV tables, structured JSON outlines, linked Hex/ASCII bytes, images, audio/video media, fonts, multi-page PDFs and PE/.NET assembly metadata without locking files on disk. Dock the pane on the **Right** or **Bottom**, or press `Space` for a centered floating Quick Look window with `↑`/`↓` stepping.
- **Inline archive browsing, everyday tools & external language packs**: Step directly inside `.zip`, `.7z`, `.rar`, `.tar.*` and `.nupkg` archives with context banners, cross-app `Ctrl+C`/`Ctrl+X` copy-paste and drag-out extraction; use the Clipboard Inspector, undoable batch rename (`Ctrl+M`), disk usage & 3-stage duplicate analysis (`Ctrl+Shift+D`), locked-file process lookup, status-bar Git cues, System Folders/Tools menus, an optional background NTFS MFT indexer, and external JSON language packs (`en` / `zh-Hans`, extensible in `Languages/`).

---

## Keyboard & Touch Reference

> Every action below supports customizable **Primary** and **Secondary** key bindings in **Settings → Keyboard Shortcuts** (`Ctrl+,`).

| Action | Default Shortcut / Gesture |
| --- | --- |
| New tab · Close tab · Restore closed tab | `Ctrl+T` · `Ctrl+W` (or middle-click) · `Ctrl+Shift+T` |
| Back · Forward · Up one folder | `Alt+Left` · `Alt+Right` · `Alt+Up` |
| Edit address bar (with `Tab` autocomplete) | `Ctrl+L` / `Alt+D` / `F4` |
| Type-ahead jump · Live filter · Recursive search · Search tab | Direct typing · `Ctrl+Shift+F` · `Ctrl+F` · `Ctrl+Alt+F` |
| Quick Jump palette · Toggle sidebar tree | `Ctrl+P` · `F8` |
| Details view · Thumbnails view · Branch View | `Ctrl+Shift+1` · `Ctrl+Shift+2` · `Ctrl+B` (`Alt+4`) |
| Floating Quick Look · Toggle preview pane | `Space` · `F3` / `Alt+P` |
| Rename · Batch rename · New folder | `F2` · `Ctrl+M` · `Ctrl+Shift+N` |
| Calculate folder sizes · Disk usage & duplicates | `Shift+F5` · `Ctrl+Shift+D` |
| Toggle dev clean mode (hide build noise) | `Ctrl+Shift+B` |
| Save folder view rule · Open Settings | `Ctrl+Shift+V` · `Ctrl+,` |
| Zoom list font or thumbnail size | `Ctrl + Mouse Wheel` |
| Native Explorer context menu | `Shift + Right-click` |

---

## Download

### Requirements
- Windows 10 (version 19041 or later) or Windows 11, on **x64** or **ARM64**.

### Which file?
Every [release](https://github.com/RainbowWolfer/SimpleFileExplorer/releases/latest) includes 4 release packages:

1. **x64 or ARM64?** Most PCs are x64 (`Win64`). Pick `ARM64` for Snapdragon laptops and tablets such as Surface Pro 11.
2. **Installer or Portable?**
   - **Installer** is a compact framework-dependent setup. You can choose **All Users** (`C:\Program Files\RainbowWolfer\SimpleFileExplorer\`) or **Current User** installation, and it installs the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) automatically if missing.
   - **Portable** is a lightweight framework-dependent `.zip` package containing the single-file executable, FFmpeg libraries, and external `Languages/*.json` packs. Requires the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0); extract anywhere and run with zero installation.

| File | Package |
| --- | --- |
| `SimpleFileExplorer_V*_Win64_Installer.exe` | x64 installer, framework-dependent (**recommended for most PCs**) |
| `SimpleFileExplorer_V*_Win64_Portable.zip` | x64 portable `.zip`, framework-dependent |
| `SimpleFileExplorer_V*_ARM64_Installer.exe` | ARM64 installer, framework-dependent (**recommended for Snapdragon / Surface Pro**) |
| `SimpleFileExplorer_V*_ARM64_Portable.zip` | ARM64 portable `.zip`, framework-dependent |

> [!NOTE]
> **Windows SmartScreen**: Simple File Explorer is not signed with a paid commercial code-signing certificate, so Windows may show *"Windows protected your PC"* on first launch. Click **More info → Run anyway**. Every release package is built by GitHub Actions from the public source code, and you can verify downloads against `SHA256SUMS.txt`.

---

## About This Project

- **Why build it**: I wanted a daily-driver Windows file manager that starts immediately, supports real tabs and color rules, previews code/JSON/archives without locking files, and stays smooth on both a desktop PC and a Surface Pro.
- **How it is developed**: Built and iterated alongside AI coding assistants while I direct the architecture, UX decisions and visual polish under strict `.editorconfig` rules, a zero-warning compiler gate and automated unit tests.
- **Privacy**: The app is 100% offline with zero telemetry and zero background network requests.

---

## Building from Source

### Prerequisites
- Windows 10 (19041+) or Windows 11
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- Optional: Visual Studio 2026 or JetBrains Rider
- Optional, for installers: [Inno Setup 7](https://jrsoftware.org/isinfo.php)

```powershell
git clone https://github.com/RainbowWolfer/SimpleFileExplorer.git
cd SimpleFileExplorer

# Local packages in ./Nugets are restored automatically via nuget.config
dotnet restore SimpleFileExplorer.slnx
dotnet build SimpleFileExplorer.slnx -c Debug -m:1 -warnaserror
dotnet test Source/SimpleFileExplorer.Tests/SimpleFileExplorer.Tests.csproj -c Debug -m:1 --no-build

# Build all 4 release packages (Win64 / ARM64 x Installer / Portable)
powershell -ExecutionPolicy Bypass -File "Scripts\Build Release Matrix.ps1"
```

---

## License

Licensed under the [MIT License](LICENSE). Copyright © 2026 **RainbowWolfer**.
