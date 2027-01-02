# Contributing to Simple File Explorer

Thank you for your interest in contributing to **Simple File Explorer**!

> **Project Philosophy**: Simple File Explorer is a personal daily-driver Windows file manager built around speed, high information density, and clean keyboard/touch interaction. Bug fixes, archive/encoding edge cases, UX polish, and performance improvements are very welcome. For larger architectural changes or new virtual file system providers, please open an issue or discussion first so we can align before you invest time coding.

## Development Environment

- **OS**: Windows 10 (19041+) or Windows 11 (`x64` or `ARM64`)
- **SDK**: [.NET 10 SDK](https://dotnet.microsoft.com/download) (C# 14)
- **IDE**: Visual Studio 2026 or JetBrains Rider (with WPF desktop workload)
- **Optional (Installer)**: [Inno Setup 7](https://jrsoftware.org/isinfo.php)

### Local NuGet Packages

This repository includes a local NuGet feed configured in `nuget.config` pointing to `./Nugets`. Running `dotnet restore SimpleFileExplorer.slnx` automatically resolves both public NuGet packages and bundled `RW.*` libraries.

*(Note: Self-hosted WPF MCP diagnostic probes are conditionally referenced only when `Configuration == 'Debug'` and are verified to leave zero probe DLLs in `Release` outputs.)*

## Code Style & Quality Gates

Please follow the rules enforced by `.editorconfig` and `AGENTS.md`:

1. **Indentation & Encoding**: **Tabs** (width 4), **CRLF**, and **UTF-8 without BOM** across `.cs`, `.xaml`, and `.iss` files.
2. **Braces & Namespaces**: **K&R same-line opening braces** (`csharp_new_line_before_open_brace = none`) and file-scoped namespaces (`namespace SimpleFileExplorer.Services;`).
3. **Explicit Types**: Use explicit local variable types instead of `var` (`csharp_style_var_* = false`), paired with target-typed `new(...)` and collection expressions `[]`.
4. **Even FontSize Scale**: All UI font sizes and icon optical sizes must use positive even integers (`10 / 12 / 14 / 16 / 18 / 20 / 24 / 28`) for crisp multi-DPI pixel snapping.
5. **Icons & Input Safety**: Use `RW.Icons` (`<icons:IconView/>` or `{icons:Icon ...}`) instead of font/emoji icons, and set `MaxLength` on editable text inputs.
6. **Zero Warnings Gate**: Every change must build with **0 Warnings, 0 Errors** (`-warnaserror`) and pass all xUnit tests in `SimpleFileExplorer.Tests`.

## Translations & Language Packs

Simple File Explorer loads UI text from external JSON language packs (`en.json` is the default and fallback; `zh-Hans.json` is bundled alongside it).

- **Built-in packs**: located in `Source/SimpleFileExplorer.Strings/Languages/` and copied to `Languages/` beside the executable.
- **Custom / community packs without rebuilding**: copy `en.json` to `<culture>.json` (for example `ja.json` or `de.json`), translate the string values, and place the file in either `<AppDir>\Languages\` or `%LOCALAPPDATA%\RainbowWolfer\SimpleFileExplorer\Languages\`.
- **Quick testing**: launch with `--lang=<code>` (for example `SimpleFileExplorer.exe --lang=ja`) to preview your translation immediately. Missing keys fall back to `en.json` automatically.
- **Sync check for PRs**: when adding or editing built-in strings in `Source/SimpleFileExplorer.Strings/Languages/`, run:
  ```powershell
  powershell -ExecutionPolicy Bypass -File Scripts\Sync-LanguagePacks.ps1 -CheckOnly
  ```

## Pull Request Workflow

1. **Fork & Clone** the repository.
2. **Create a branch** from `main`:
   ```bash
   git checkout -b fix/your-topic
   ```
3. **Build and test** before committing:
   ```powershell
   dotnet build SimpleFileExplorer.slnx -c Debug -m:1 -warnaserror
   dotnet test Source/SimpleFileExplorer.Tests/SimpleFileExplorer.Tests.csproj -c Debug -m:1 --no-build
   ```
4. **Open a Pull Request** targeting `main` and fill out the PR template (include Dark and Light theme screenshots if you modified UI).

## Code of Conduct

Please review our [Code of Conduct](CODE_OF_CONDUCT.md) before participating.
