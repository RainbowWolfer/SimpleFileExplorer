# Changelog

All notable changes to **Simple File Explorer** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added
- Configurable **inline preview pane dock position** (`Right` or `Bottom`):
  - One-click toggle button in the preview pane header, right-click menu on the toolbar preview toggle button, and a selector in **Settings → Tree & List**.
  - Independent persisted width (Right) and height (Bottom) with narrow/short window clamping and a compact 2-column key-value summary layout when docked at the bottom.
- Prominent **context banner** above the file list for non-local browsing states:
  - **Archive view** (`archive://`): warm-amber banner showing format badge, compressed → uncompressed size, file/folder counts, encrypted-entry hint, and quick **Extract to sibling / Extract to... / Exit** actions, plus matching address bar tint.
  - **Recycle Bin**: rose banner showing item count and total size with **Restore all** and **Empty Recycle Bin...** actions, plus matching address bar tint.
- GitHub Pages bilingual website (`docs/`), rewritten bilingual READMEs with real screenshots, MIT license, community governance files, and Issue/PR templates.

### Fixed
- Prevented scrollbar thumb caps from clipping into half-circles on very long directories (e.g. `C:\Windows\System32`) by enforcing a minimum effective thumb viewport length.
- Fixed toolbar preview right-click menu so the active dock option shows a clear accent checkmark instead of being hidden by `MenuItem.Icon`.
- Disabled archive extract actions and updated banner text to **Unable to read archive info** when an archive fails to load.

## [0.0.2] - 2026-12-27

### Added
- Added local 4-package release matrix script (`Win64` / `ARM64` × `Installer` / `Portable`) with PE header validation and zero Debug MCP probe checks.
- Added GitHub Actions `CI` and `Release` workflows with SHA-256 verified Inno Setup 7 packaging and automated `RELEASE_NOTES.md` generation.
- Full .NET 10 / WPF containerless desktop explorer foundation (multi-tab single-process multi-window, virtualized Details / Thumbnails / This PC / Tree views, folder view rules, centralized thumbnail disk cache, built-in Recycle Bin, zero-lock inline preview pane, inline archive browsing, optional UIPI-safe NTFS MFT / USN indexer, color filter expression engine, batch rename, Restart Manager file lock finder, duplicate finder & disk usage analyzer, Dark / Light / System themes, and touch-friendly controls).
