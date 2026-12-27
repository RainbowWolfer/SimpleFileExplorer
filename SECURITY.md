# Security Policy

## Supported Versions

Only the latest release of **Simple File Explorer** receives security updates and bug fixes. Please make sure you are running the most recent version from [GitHub Releases](https://github.com/RainbowWolfer/SimpleFileExplorer/releases/latest).

| Version | Supported |
| --- | --- |
| Latest Release | :white_check_mark: |
| Older Releases | :x: |

## Offline Design & Local Privilege Boundaries

- **100% Offline**: Simple File Explorer makes zero network requests, collects zero telemetry, and runs no background update daemons.
- **UIPI-Safe Dual-Process Design**: The main window always runs with standard user privileges (`asInvoker` / Medium Integrity) so drag-and-drop from other apps works normally. When optional NTFS MFT / USN indexing is explicitly enabled, only the headless `--ntfs-indexer-daemon` child process requests elevation and communicates over an SDDL-restricted named pipe.
- **Archive Extraction Safety**: Inline archive extraction (`archive://`) enforces Zip-Slip path traversal checks so malicious archive entries cannot write outside the target directory.
- **Read-Only Previews**: Inline file previews open files with `FileShare.ReadWrite | FileShare.Delete` and release handles immediately after reading into memory.
- **Local Data**: Settings, color filter rules, thumbnail cache shards, and session state are stored locally under `%LOCALAPPDATA%\RainbowWolfer\SimpleFileExplorer\`.

## Reporting a Vulnerability

If you discover a security vulnerability (such as archive path traversal, named-pipe privilege escalation, or unsafe parser behavior on malformed files), **please do not open a public GitHub issue**.

Instead, please report it privately via GitHub's [Private Vulnerability Reporting](https://github.com/RainbowWolfer/SimpleFileExplorer/security/advisories/new) or contact **@RainbowWolfer** directly through GitHub profile contact channels. We will review and respond as promptly as possible.
