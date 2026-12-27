@echo off
setlocal EnableExtensions
title Build Release Matrix - SimpleFileExplorer

set "SCRIPT_DIR=%~dp0"
set "REPO_ROOT=%SCRIPT_DIR%.."
set "MATRIX_SCRIPT=%REPO_ROOT%\Scripts\Build Release Matrix.ps1"

set "NO_PAUSE=0"
set "ARCH_FILTER=all"
set "APP_VERSION="

:ParseArgs
if "%~1"=="" goto :AfterArgs
if /I "%~1"=="--no-pause" (
    set "NO_PAUSE=1"
    shift
    goto :ParseArgs
)
if /I "%~1"=="--x64-only" (
    set "ARCH_FILTER=x64"
    shift
    goto :ParseArgs
)
if /I "%~1"=="--arm64-only" (
    set "ARCH_FILTER=arm64"
    shift
    goto :ParseArgs
)
if /I "%~1"=="--version" (
    set "APP_VERSION=%~2"
    shift
    shift
    goto :ParseArgs
)
shift
goto :ParseArgs
:AfterArgs

if not exist "%MATRIX_SCRIPT%" (
    echo [ERROR] Matrix script not found: %MATRIX_SCRIPT%
    goto :Fail
)

set "PS_ARGS=-ArchFilter %ARCH_FILTER%"
if defined APP_VERSION set "PS_ARGS=%PS_ARGS% -Version "%APP_VERSION%""

echo [INFO] Running release matrix build...
echo [INFO] Script: %MATRIX_SCRIPT%
echo [INFO] Arch:   %ARCH_FILTER%
if defined APP_VERSION echo [INFO] Version: %APP_VERSION%
echo.

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%MATRIX_SCRIPT%" %PS_ARGS%
if errorlevel 1 (
    echo.
    echo [ERROR] Release matrix build failed.
    goto :Fail
)

echo.
echo ==========================================
echo [SUCCESS] Release artifacts ready:
echo           %REPO_ROOT%\release-artifacts
echo           %REPO_ROOT%\Installer\Setup Files
echo ==========================================
goto :End

:Fail
echo.
echo [FAILED] Script stopped with errors.
if "%NO_PAUSE%"=="0" pause
endlocal
exit /b 1

:End
echo.
if "%NO_PAUSE%"=="0" pause
endlocal
exit /b 0
