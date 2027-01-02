param(
	[string]$Version = "",
	[string]$Tag = "",
	[string]$Repository = "",
	[ValidateSet("all", "x64", "arm64")]
	[string]$ArchFilter = "all",
	[string]$OutputDir = "release-artifacts",
	[string]$NotesPath = "bin\Publish\RELEASE_NOTES.md"
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Get-PeMachineHex([string]$FilePath) {
	$stream = [System.IO.File]::OpenRead($FilePath)
	try {
		$reader = New-Object System.IO.BinaryReader($stream)
		[void]$stream.Seek(0x3C, [System.IO.SeekOrigin]::Begin)
		$peOffset = $reader.ReadInt32()
		[void]$stream.Seek($peOffset + 4, [System.IO.SeekOrigin]::Begin)
		return ("0x{0:X4}" -f $reader.ReadUInt16())
	} finally {
		$stream.Dispose()
	}
}

function Assert-CleanReleaseOutput([string]$DirPath, [string]$ExeFilePath, [string]$ExpectedMachine) {
	$actualMachine = Get-PeMachineHex $ExeFilePath
	if ($actualMachine -ne $ExpectedMachine) {
		throw "PE machine mismatch for ${ExeFilePath}: expected $ExpectedMachine, actual $actualMachine"
	}

	$probeDlls = @(Get-ChildItem -Path $DirPath -Include "MAX.MCP.*", "WpfVisualTreeMcp.*", "WpfBuddy.*" -Recurse -File -ErrorAction SilentlyContinue)
	if ($probeDlls.Count -gt 0) {
		throw "Debug MCP probe residue leaked into Release output ($DirPath): $(($probeDlls | ForEach-Object { $_.Name }) -join ', ')"
	}

	$ffmpegDir = Join-Path $DirPath "FFmpeg"
	$ffmpegDlls = @(Get-ChildItem -Path $ffmpegDir -Filter "*.dll" -File -ErrorAction SilentlyContinue)
	if ($ffmpegDlls.Count -lt 7) {
		throw "Expected at least 7 FFmpeg DLLs in $ffmpegDir, found $($ffmpegDlls.Count)."
	}
	foreach ($dll in $ffmpegDlls) {
		$dllMachine = Get-PeMachineHex $dll.FullName
		if ($dllMachine -ne $ExpectedMachine) {
			throw "FFmpeg DLL architecture mismatch for $($dll.FullName): expected $ExpectedMachine, actual $dllMachine"
		}
	}

	$langDir = Join-Path $DirPath "Languages"
	foreach ($requiredLang in @("en.json", "zh-Hans.json")) {
		$langPath = Join-Path $langDir $requiredLang
		if (-not (Test-Path $langPath)) {
			throw "Missing required language pack in Release output: $langPath"
		}
	}
}

function Resolve-RepositorySlug([string]$ExplicitRepo) {
	if (-not [string]::IsNullOrWhiteSpace($ExplicitRepo)) {
		return $ExplicitRepo.Trim().Trim('/')
	}
	if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_REPOSITORY)) {
		return $env:GITHUB_REPOSITORY.Trim().Trim('/')
	}
	try {
		$remoteUrl = (& git remote get-url origin 2>$null)
		if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($remoteUrl)) {
			if ($remoteUrl.Trim() -match 'github\.com[:/]([^/]+/[^/.]+?)(\.git)?$') {
				return $Matches[1]
			}
		}
	} catch {
	}
	return "RainbowWolfer/SimpleFileExplorer"
}

function Extract-ChangelogSection([string]$ChangelogFile, [string]$TargetVersion) {
	if (-not (Test-Path $ChangelogFile)) {
		return ""
	}

	$lines = Get-Content -Path $ChangelogFile -Encoding UTF8
	foreach ($sectionHeader in @($TargetVersion, "Unreleased")) {
		$escaped = [regex]::Escape($sectionHeader)
		$headerPattern = "^\s*##\s+\[$escaped\]"
		$capturing = $false
		$captured = New-Object System.Collections.Generic.List[string]

		foreach ($line in $lines) {
			if (-not $capturing) {
				if ($line -match $headerPattern) {
					$capturing = $true
				}
				continue
			}

			if ($line -match '^\s*##\s+\[') {
				break
			}
			$captured.Add($line)
		}

		if ($capturing) {
			$body = ($captured -join "`r`n").Trim()
			if (-not [string]::IsNullOrWhiteSpace($body)) {
				return $body
			}
		}
	}

	return ""
}

function Get-GitChangesSection([string]$CurrentTag, [string]$RepoSlug) {
	$previousEncoding = [Console]::OutputEncoding
	[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
	try {
		$previousTag = ""
		try {
			$mergedTags = @(& git tag --merged HEAD --sort=-v:refname 2>$null)
			if ($LASTEXITCODE -eq 0 -and $mergedTags.Count -gt 0) {
				foreach ($candidate in $mergedTags) {
					$clean = "$candidate".Trim()
					if ([string]::IsNullOrWhiteSpace($clean)) {
						continue
					}
					if ($clean -ieq $CurrentTag) {
						continue
					}
					if ($clean -match '^v\d+') {
						$previousTag = $clean
						break
					}
				}
			}
		} catch {
		}

		$commitLines = New-Object System.Collections.Generic.List[string]
		try {
			$logArgs = if (-not [string]::IsNullOrWhiteSpace($previousTag)) {
				@("log", "$previousTag..HEAD", "--no-merges", "--pretty=format:%H|%h|%s")
			} else {
				@("log", "-n", "25", "--no-merges", "--pretty=format:%H|%h|%s")
			}
			$rawCommits = @(& git @logArgs 2>$null)
			if ($LASTEXITCODE -eq 0) {
				foreach ($entry in $rawCommits) {
					$text = "$entry".Trim()
					if ([string]::IsNullOrWhiteSpace($text)) {
						continue
					}
					$parts = $text -split '\|', 3
					if ($parts.Count -lt 3) {
						continue
					}
					$fullSha = $parts[0].Trim()
					$shortSha = $parts[1].Trim()
					$subject = $parts[2].Trim()
					$commitUrl = "https://github.com/$RepoSlug/commit/$fullSha"
					$commitLines.Add("- $subject ( [``$shortSha``]($commitUrl) )")
				}
			}
		} catch {
		}

		return [PSCustomObject]@{
			PreviousTag = $previousTag
			CommitLines = $commitLines
		}
	} finally {
		[Console]::OutputEncoding = $previousEncoding
	}
}

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
Set-Location $repoRoot

if ([string]::IsNullOrWhiteSpace($Version)) {
	[xml]$props = Get-Content (Join-Path $repoRoot "Source\Directory.Build.props") -Encoding UTF8
	$Version = ($props.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1).Trim()
}
$Version = $Version.TrimStart('v', 'V')
if ([string]::IsNullOrWhiteSpace($Version)) {
	throw "Could not resolve application version from Source\Directory.Build.props."
}

if ([string]::IsNullOrWhiteSpace($Tag)) {
	if ($env:GITHUB_REF_TYPE -eq 'tag' -and -not [string]::IsNullOrWhiteSpace($env:GITHUB_REF_NAME)) {
		$Tag = $env:GITHUB_REF_NAME.Trim()
	} else {
		$Tag = "v$Version"
	}
}

$repoSlug = Resolve-RepositorySlug -ExplicitRepo $Repository
$downloadBaseUrl = "https://github.com/$repoSlug/releases/download/$Tag"

$resolvedOutDir = if ([System.IO.Path]::IsPathRooted($OutputDir)) { $OutputDir } else { Join-Path $repoRoot $OutputDir }
$resolvedNotesPath = if ([System.IO.Path]::IsPathRooted($NotesPath)) { $NotesPath } else { Join-Path $repoRoot $NotesPath }

if (Test-Path $resolvedOutDir) {
	Remove-Item $resolvedOutDir -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $resolvedOutDir | Out-Null

$notesParent = Split-Path -Parent $resolvedNotesPath
if (-not [string]::IsNullOrWhiteSpace($notesParent)) {
	New-Item -ItemType Directory -Force -Path $notesParent | Out-Null
}

$projectPath = Join-Path $repoRoot "Source\SimpleFileExplorer\SimpleFileExplorer.csproj"
$tfm = "net10.0-windows10.0.19041.0"
$installerScript = Join-Path $repoRoot "Installer\Build Installer.bat"
$installerOutDir = Join-Path $repoRoot "Installer\Setup Files"
$matrixRoot = Join-Path $repoRoot "bin\Publish\matrix"
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

$allArchitectures = @(
	@{ Arch = "x64";   Rid = "win-x64";   ArchTag = "Win64"; Label = "**Windows x64** (most PCs)";                  ExpectedMachine = "0x8664" },
	@{ Arch = "arm64"; Rid = "win-arm64"; ArchTag = "ARM64"; Label = "**Windows ARM64** (Surface Pro / Snapdragon)"; ExpectedMachine = "0xAA64" }
)

$architectures = if ($ArchFilter -eq "all") {
	$allArchitectures
} else {
	@($allArchitectures | Where-Object { $_.Arch -eq $ArchFilter })
}

$builtRecords = New-Object System.Collections.Generic.List[object]

foreach ($a in $architectures) {
	# 1. Framework-Dependent ReadyToRun folder -> Inno Setup 7 Installer
	$fxDir = Join-Path $matrixRoot "$($a.Rid)-fxdep"
	if (Test-Path $fxDir) {
		Remove-Item $fxDir -Recurse -Force
	}

	Write-Host ""
	Write-Host "============================================================"
	Write-Host "[MATRIX] Publishing $($a.ArchTag) Framework-Dependent Installer payload (v$Version)..."
	Write-Host "============================================================"

	& dotnet publish $projectPath `
		-c Release `
		-f $tfm `
		-r $a.Rid `
		-p:Version=$Version `
		-p:TargetFFmpegRid=$($a.Rid) `
		-p:SelfContained=false `
		-p:PublishSingleFile=false `
		-p:PublishReadyToRun=true `
		-warnaserror `
		-o $fxDir
	if ($LASTEXITCODE -ne 0) {
		throw "Framework-dependent dotnet publish failed for $($a.Rid) (exit code $LASTEXITCODE)."
	}

	Get-ChildItem -Path $fxDir -Filter "*.pdb" -Recurse -File -ErrorAction SilentlyContinue | Remove-Item -Force
	Assert-CleanReleaseOutput -DirPath $fxDir -ExeFilePath (Join-Path $fxDir "SimpleFileExplorer.exe") -ExpectedMachine $a.ExpectedMachine

	$installerName = "SimpleFileExplorer_V$($Version)_$($a.ArchTag)_Installer.exe"
	& cmd.exe /c "call `"$installerScript`" --no-pause --arch $($a.Arch) --version `"$Version`" --input-dir `"$fxDir`""
	if ($LASTEXITCODE -ne 0) {
		throw "Inno Setup 7 installer build failed for $installerName (exit code $LASTEXITCODE)."
	}

	$builtInstaller = Join-Path $installerOutDir $installerName
	if (-not (Test-Path $builtInstaller)) {
		throw "Expected installer output not found: $builtInstaller"
	}

	$finalInstaller = Join-Path $resolvedOutDir $installerName
	Copy-Item -Path $builtInstaller -Destination $finalInstaller -Force

	# 2. Framework-Dependent Single-File ReadyToRun Portable .zip
	$portableDir = Join-Path $matrixRoot "$($a.Rid)-portable"
	if (Test-Path $portableDir) {
		Remove-Item $portableDir -Recurse -Force
	}

	Write-Host ""
	Write-Host "============================================================"
	Write-Host "[MATRIX] Publishing $($a.ArchTag) Framework-Dependent Single-File Portable .zip (v$Version)..."
	Write-Host "============================================================"

	& dotnet publish $projectPath `
		-c Release `
		-f $tfm `
		-r $a.Rid `
		-p:Version=$Version `
		-p:TargetFFmpegRid=$($a.Rid) `
		-p:SelfContained=false `
		-p:PublishSingleFile=true `
		-p:PublishReadyToRun=true `
		-p:IncludeNativeLibrariesForSelfExtract=true `
		-warnaserror `
		-o $portableDir
	if ($LASTEXITCODE -ne 0) {
		throw "Framework-dependent single-file dotnet publish failed for $($a.Rid) (exit code $LASTEXITCODE)."
	}

	Get-ChildItem -Path $portableDir -Filter "*.pdb" -Recurse -File -ErrorAction SilentlyContinue | Remove-Item -Force
	$portableSourceExe = Join-Path $portableDir "SimpleFileExplorer.exe"
	Assert-CleanReleaseOutput -DirPath $portableDir -ExeFilePath $portableSourceExe -ExpectedMachine $a.ExpectedMachine

	$portableName = "SimpleFileExplorer_V$($Version)_$($a.ArchTag)_Portable.zip"
	$finalPortable = Join-Path $resolvedOutDir $portableName
	if (Test-Path $finalPortable) {
		Remove-Item $finalPortable -Force
	}
	[System.IO.Compression.ZipFile]::CreateFromDirectory($portableDir, $finalPortable, [System.IO.Compression.CompressionLevel]::Optimal, $false)

	foreach ($pkg in @(
		@{ Name = $installerName; Path = $finalInstaller; FormatKey = "Installer" },
		@{ Name = $portableName;  Path = $finalPortable;  FormatKey = "Portable" }
	)) {
		$item = Get-Item $pkg.Path
		if ($item.Length -le 0) {
			throw "Generated artifact is empty: $($pkg.Path)"
		}
		$hash = (Get-FileHash -Path $item.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
		$sizeMb = ("{0:N1} MB" -f ($item.Length / 1MB))
		$builtRecords.Add([PSCustomObject]@{
			ArchTag     = $a.ArchTag
			FormatKey   = $pkg.FormatKey
			FileName    = $pkg.Name
			DownloadUrl = "$downloadBaseUrl/$($pkg.Name)"
			Size        = $sizeMb
			Sha256      = $hash
		})
	}
}

$expectedCount = $architectures.Count * 2
if ($builtRecords.Count -ne $expectedCount) {
	throw "Expected $expectedCount matrix artifacts, but built $($builtRecords.Count)."
}

# Write SHA256SUMS.txt
$checksumLines = $builtRecords | ForEach-Object { "$($_.Sha256)  $($_.FileName)" }
$checksumPath = Join-Path $resolvedOutDir "SHA256SUMS.txt"
[System.IO.File]::WriteAllLines($checksumPath, $checksumLines, $utf8NoBom)

function Get-MatrixRecord([string]$ArchTag, [string]$FormatKey) {
	$rec = $builtRecords | Where-Object { $_.ArchTag -eq $ArchTag -and $_.FormatKey -eq $FormatKey } | Select-Object -First 1
	if ($null -eq $rec) {
		throw "Missing matrix record for $ArchTag / $FormatKey"
	}
	return $rec
}

# Generate 4-section Release Notes: Download -> Overview -> Changes -> SHA256
$sb = New-Object System.Text.StringBuilder

[void]$sb.AppendLine('## Download')
[void]$sb.AppendLine('')
[void]$sb.AppendLine('> **Installer (`.exe`)**: Lightweight framework-dependent setup. Lets you choose All Users (admin) or Current User installation, installs the matching **.NET 10 Desktop Runtime** if missing, and adds Start Menu and optional desktop shortcuts.')
[void]$sb.AppendLine('> **Portable (`.zip`)**: Lightweight framework-dependent single-file package with FFmpeg libraries and external language packs bundled. Requires the **.NET 10 Desktop Runtime**; zero installation required - extract anywhere and run.')
[void]$sb.AppendLine('')
[void]$sb.AppendLine('| Architecture | Installer (Framework-dependent) | Portable (Framework-dependent `.zip`) |')
[void]$sb.AppendLine('| :--- | :--- | :--- |')

foreach ($row in $architectures) {
	$inst = Get-MatrixRecord -ArchTag $row.ArchTag -FormatKey "Installer"
	$port = Get-MatrixRecord -ArchTag $row.ArchTag -FormatKey "Portable"
	[void]$sb.AppendLine("| $($row.Label) | [Download ($($inst.Size))]($($inst.DownloadUrl)) | [Download ($($port.Size))]($($port.DownloadUrl)) |")
}
[void]$sb.AppendLine('')

$overviewBody = Extract-ChangelogSection -ChangelogFile (Join-Path $repoRoot "CHANGELOG.md") -TargetVersion $Version
if (-not [string]::IsNullOrWhiteSpace($overviewBody)) {
	[void]$sb.AppendLine('## Overview')
	[void]$sb.AppendLine('')
	[void]$sb.AppendLine($overviewBody)
	[void]$sb.AppendLine('')
}

$changesInfo = Get-GitChangesSection -CurrentTag $Tag -RepoSlug $repoSlug
if ($changesInfo.CommitLines.Count -gt 0 -or -not [string]::IsNullOrWhiteSpace($changesInfo.PreviousTag)) {
	[void]$sb.AppendLine('## Changes')
	[void]$sb.AppendLine('')
	if (-not [string]::IsNullOrWhiteSpace($changesInfo.PreviousTag)) {
		[void]$sb.AppendLine("Previous tag: ``$($changesInfo.PreviousTag)``")
		[void]$sb.AppendLine('')
	}
	foreach ($commitLine in $changesInfo.CommitLines) {
		[void]$sb.AppendLine($commitLine)
	}
	[void]$sb.AppendLine('')
}

[void]$sb.AppendLine('## SHA256')
[void]$sb.AppendLine('')
[void]$sb.AppendLine('| File | SHA256 |')
[void]$sb.AppendLine('| :--- | :--- |')
foreach ($rec in $builtRecords) {
	[void]$sb.AppendLine("| ``$($rec.FileName)`` | ``$($rec.Sha256)`` |")
}
[void]$sb.AppendLine('')

[System.IO.File]::WriteAllText($resolvedNotesPath, $sb.ToString(), $utf8NoBom)

Write-Host ""
Write-Host "============================================================"
Write-Host "[SUCCESS] Built all $expectedCount release artifacts + SHA256SUMS.txt"
Write-Host "          Artifacts: $resolvedOutDir"
Write-Host "          Notes:     $resolvedNotesPath"
Write-Host "============================================================"
Get-ChildItem $resolvedOutDir | Format-Table Name, Length -AutoSize
