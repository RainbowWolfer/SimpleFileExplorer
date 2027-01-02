# Changelog

All notable changes to **Simple File Explorer** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added
- **Localization & external JSON language packs**:
  - Switched default UI language to English (`en`) with external JSON language packs (`en.json` and `zh-Hans.json`) loaded from `Languages/` and `%LOCALAPPDATA%\RainbowWolfer\SimpleFileExplorer\Languages\` so new languages can be added without recompiling.
  - Added a Language selector in **Settings → General**, `--lang=<code>` CLI override for testing, and `Scripts/Sync-LanguagePacks.ps1 -CheckOnly` validation in CI.
- **Last-tab behavior, Welcome page & This PC options**:
  - Added a dedicated **Tabs** settings page with configurable last-tab close behavior (exit app, keep a **This PC** tab, or show a quick-launch **Welcome** page).
  - Added blank tab-strip right-click menu and left-drag window move support.
  - Added optional **This PC** display toggles and MTP/WPD portable device listing (such as connected phones).
- **Floating Quick Look preview (`Space`)**: press `Space` (or right-click → **Quick Look**) to preview the focused item in a centered, theme-adaptive floating window reusing the full preview engine (images, animated GIF/WebP, SVG, audio/video, PDF, code/text, Hex, metadata) with `↑`/`↓` stepping and instant `Space`/`Esc` dismissal.
- **Customizable window chrome & automatic command bar overflow**:
  - Top command bar with exact-width progressive overflow into a dedicated `»` menu so no commands disappear on narrower windows.
  - Configurable top command bar placement (**Full Width**, **Workspace Top**, **Below Tab Strip**) and bottom status bar span (**Full Width**, **Workspace Only**), switchable via Settings or bar right-click menus.
  - Manual **Show/Hide Sidebar Tree** toggle (`F8`, toolbar button next to Preview, bar right-click menu, and global Settings sync), replacing automatic narrow-window sidebar hiding/shrinking.
  - Merged **Settings / More** split button and configurable tab-strip `+`/`∨` button placement (**Fixed Right** or **After Last Tab**).
- **Productivity & workspace tools**:
  - **Quick Jump palette (`Ctrl+P`)** with keyboard navigation across open tabs, Quick Access, recent folders, path aliases, and system folders.
  - **Dedicated recursive search tabs (`Ctrl+Alt+F`)** with multi-criteria workbench, live cancel/supersede, and full browser back/forward history integration.
  - **Multi-format Clipboard Inspector** popup on the Paste split button (files, image preview with paste-to-PNG, text preview, clear/remove/locate).
  - **Path aliases**, **frequent copy/move target submenus**, **Select by Rule (`Ctrl+Shift+...`)**, **recent visited/opened files popups**, **Gmail-style Undo Toast**, **System Folders & Windows Tools** toolbar menus, and **Settings bundle export/import (`.json`)**.
  - **Customizable thumbnail size presets** (named `Width × Height` slots with 3 assignable shortcuts) and independent **This PC** default view sizing.
  - **Virtualized Hex preview** with linked Hex/ASCII selection, **inline preview pane dock position** (`Right` or `Bottom`), and **Archive / Recycle Bin context banners**.
  - **Cross-app archive copy/cut & drag-out extraction**: `Ctrl+C` and `Ctrl+X` inside archives both safely copy and stage standard `CF_HDROP` (`FileDrop`) files for direct pasting into Desktop, Windows Explorer, or external apps alongside direct drag-out extraction.
- **Performance & architecture**:
  - Stripped `RW.Base.WPF` / Autofac / Mapster in favor of a containerless `Program.Main` single-instance native WPF startup and compile-time Mapperly mappers.
  - Upgraded thumbnail disk caching to a persistent in-memory hash index + chunked `.pak` storage with magic-header pre-checks, corrupt-file negative cache, and LIFO viewport scheduling.
  - Added canonical on-disk path casing normalization (preserving symlinks/junctions) for local navigation and system folder shortcuts.

### Changed
- **Installer privilege selection**: the Inno Setup 7 installer now allows choosing between **All Users (Admin)** and **Current User (Non-Admin)** installation, gating the optional NTFS Windows service task to admin installs.
- **Framework-dependent Portable `.zip`**: switched portable release packages from self-contained to compact framework-dependent single-file `.zip` archives bundling FFmpeg and external `Languages/*.json` packs (requires .NET 10 Desktop Runtime).
- **Details view selection & marquee drag**: clamped row selection highlight to the last column edge and started marquee selection when dragging from non-text whitespace on unselected rows while preserving item drag on selected rows.

### Fixed
- Fixed Windows **Properties** dialog and **Open in File Explorer** inside custom Shell Namespace Extension folders (such as `C:\Windows\Fonts`) via `IFileSystemBindData` PIDL fallback and direct parent-folder reveal.
- Fixed native `Shift + Right-click` Shell context menus to follow dark theme and work consistently on directories as well as files.
- Fixed custom list/tree tooltips freezing in place or disappearing permanently after timeout, and fixed Details view horizontal grid lines extending past the last column.
- Added in-place invalid-path error hint popup on the address bar instead of silently reverting user input.
- Fixed status bar pill button height to scale symmetrically with UI density presets (no bottom-edge clipping on hover).
- Prevented scrollbar thumb caps from clipping into half-circles on very long directories (`C:\Windows\System32`).
- Fixed flaky recursive search unit test race on fast NVMe drives with a deterministic per-instance test gate.

## [0.0.2] - 2026-12-27

### Added
- Added local 4-package release matrix script (`Win64` / `ARM64` × `Installer` / `Portable`) with PE header validation and zero Debug MCP probe checks.
- Added GitHub Actions `CI` and `Release` workflows with SHA-256 verified Inno Setup 7 packaging and automated `RELEASE_NOTES.md` generation.
- Full .NET 10 / WPF containerless desktop explorer foundation (multi-tab single-process multi-window, virtualized Details / Thumbnails / This PC / Tree views, folder view rules, centralized thumbnail disk cache, built-in Recycle Bin, zero-lock inline preview pane, inline archive browsing, optional UIPI-safe NTFS MFT / USN indexer, color filter expression engine, batch rename, Restart Manager file lock finder, duplicate finder & disk usage analyzer, Dark / Light / System themes, and touch-friendly controls).
