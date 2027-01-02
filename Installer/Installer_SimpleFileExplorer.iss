; ================================================
; Installer_SimpleFileExplorer.iss - Inno Setup 7+ 安装脚本 (Win64 / ARM64)
; Non-commercial use only
; ================================================
#if Ver < EncodeVer(7,0,0)
  #error Inno Setup 7.0 or newer is required to compile this installer.
#endif

; ==================== 应用基本信息 ====================
; MyAppName：代码用软件名称（exe / 安装路径 / 输出文件名）
#define MyAppName "SimpleFileExplorer"
; MyAppDisplayName：显示与输出用软件名称（开始菜单、桌面快捷方式、卸载列表）
#define MyAppDisplayName "Simple File Explorer"
; MyAppPublisher / MyAppCompanyName：作者与组织名称统一为 RainbowWolfer
#define MyAppPublisher "RainbowWolfer"
#define MyAppCompanyName "RainbowWolfer"
#define MyAppURL "https://github.com/RainbowWolfer"
#define MyAppExeName "SimpleFileExplorer.exe"
#define MyAppId "{{042524E9-8155-4AAF-BFDC-958F2388A60E}"
#define FileDescription MyAppName + " Installer"
#define CopyrightYear "2026"

; ==================== 目标架构 (x64 / arm64) ====================
#ifndef TargetArch
  #define TargetArch "x64"
#endif

#if TargetArch == "arm64"
  #define ArchTag "ARM64"
  #define ArchAllowed "arm64"
  #define ArchInstall64 "arm64"
#else
  #define ArchTag "Win64"
  #define ArchAllowed "x64compatible"
  #define ArchInstall64 "x64compatible"
#endif

; ==================== 构建产物路径 ====================
; 相对 Installer 脚本目录；切换发布目录可通过 /DBuildOutputDir=... 覆盖
#ifndef BuildOutputDir
  #define BuildOutputDir ".\..\bin\Release\net10.0-windows10.0.19041.0"
#endif

#define MainExePath BuildOutputDir + "\" + MyAppExeName
#if FileExists(MainExePath)
  #define ExeFileVersion GetVersionNumbersString(MainExePath)
#else
  #define ExeFileVersion "0.0.1.0"
#endif

#ifndef MyAppVersion
  #if Copy(ExeFileVersion, Len(ExeFileVersion) - 1, 2) == ".0"
    #define MyAppVersion Copy(ExeFileVersion, 1, Len(ExeFileVersion) - 2)
  #else
    #define MyAppVersion ExeFileVersion
  #endif
#endif

; ==================== 安装包输出 ====================
#ifndef SetupOutputDir
  #define SetupOutputDir ".\Setup Files"
#endif

#ifndef SetupOutputBaseFilename
  #define SetupOutputBaseFilename MyAppName + "_V" + MyAppVersion + "_" + ArchTag + "_Installer"
#endif

; ==================== .NET Desktop 运行时依赖 ====================
; 与 CodeDependencies.iss 中 Dependency_AddDotNet100Desktop 的最低修订号保持同步
; 若 .\Prerequisites\ 下放入对应离线安装包则自动按需离线安装；否则在线自动下载并校验 SHA-256
#define DotNetDesktopMinRevision 16
#define DotNetDesktopInstaller "dotnet100desktop_" + TargetArch + ".exe"
#define DotNetDesktopInstallerSource ".\Prerequisites\" + DotNetDesktopInstaller
#define HasOfflineDotNetInstaller FileExists(DotNetDesktopInstallerSource)

; ==================== 用户数据目录（卸载可选删除） ====================
; 对应程序内 FolderConfig.AppFolder = LocalAppData\CompanyName\AppName
#define MyAppDataDir "{localappdata}\" + MyAppCompanyName + "\" + MyAppName

[Setup]
; NOTE: The value of AppId uniquely identifies this application. Do not use the same AppId value in installers for other applications.
AppId={#MyAppId}
AppName={#MyAppDisplayName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppDisplayName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}

VersionInfoVersion={#ExeFileVersion}
VersionInfoTextVersion={#MyAppVersion}
VersionInfoProductName={#MyAppDisplayName}
VersionInfoProductVersion={#ExeFileVersion}
VersionInfoProductTextVersion={#MyAppVersion}
VersionInfoCompany={#MyAppCompanyName}
VersionInfoDescription={#FileDescription}
VersionInfoCopyright=Copyright (C) {#CopyrightYear} {#MyAppPublisher}

DefaultDirName={autopf}\{#MyAppCompanyName}\{#MyAppName}
SetupIconFile=..\Source\{#MyAppName}.Resources\Images\AppIcon.ico
UninstallDisplayIcon={app}\{#MyAppExeName}

ArchitecturesAllowed={#ArchAllowed}
ArchitecturesInstallIn64BitMode={#ArchInstall64}
ChangesAssociations=no
DisableProgramGroupPage=yes
; 默认提供「为所有用户安装（管理员）」与「仅为我安装（非管理员）」弹窗选择
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog
CloseApplications=yes
RestartApplications=no
ShowLanguageDialog=auto

Compression=lzma2/ultra
SolidCompression=yes
WizardStyle=modern dynamic
OutputDir={#SetupOutputDir}
OutputBaseFilename={#SetupOutputBaseFilename}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

#include "UninstallEx_Languages.iss"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "uninstshortcut"; Description: "{cm:CreateUninstallShortcut}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "ntfsservice"; Description: "{cm:InstallNtfsService}"; GroupDescription: "{cm:AdditionalTasks}"; Check: IsAdminInstallMode

[InstallDelete]
; 覆盖升级前清理旧版运行库、卫星资源与主程序，避免误删 unins000.exe
Type: filesandordirs; Name: "{app}\runtimes"
Type: filesandordirs; Name: "{app}\FFmpeg"
Type: filesandordirs; Name: "{app}\en"
Type: filesandordirs; Name: "{app}\zh"
Type: filesandordirs; Name: "{app}\zh-Hans"
Type: files; Name: "{app}\*.dll"
Type: files; Name: "{app}\*.pdb"
Type: files; Name: "{app}\{#MyAppExeName}"

[Files]
#if HasOfflineDotNetInstaller
; 离线运行时置于 [Files] 首位并关闭二次压缩，避免 SolidCompression 下启动解包卡顿
Source: "{#DotNetDesktopInstallerSource}"; Flags: dontcopy noencryption nocompression
#endif
Source: "{#BuildOutputDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppCompanyName}\{#MyAppDisplayName}\{#MyAppDisplayName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{autodesktop}\{#MyAppDisplayName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon; WorkingDir: "{app}"
Name: "{autoprograms}\{#MyAppCompanyName}\{#MyAppDisplayName}\{cm:UninstallProgram}"; Filename: "{uninstallexe}"; Tasks: uninstshortcut

[Run]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--ntfs-service-install"; StatusMsg: "{cm:InstallingNtfsService}"; Flags: runhidden waituntilterminated; Tasks: ntfsservice; Check: IsAdminInstallMode
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppDisplayName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[Code]
#include "CodeDependencies.iss"

function InitializeSetup: Boolean;
begin
#if HasOfflineDotNetInstaller
  if not Dependency_IsNetCoreInstalled('Microsoft.WindowsDesktop.App', 10, 0, {#DotNetDesktopMinRevision}) then
  begin
    ExtractTemporaryFile('{#DotNetDesktopInstaller}');
  end;
#endif

  Dependency_AddDotNet100Desktop;
  Result := True;
end;

procedure StopNtfsServiceBeforeUpgrade();
var
  ResultCode, Attempt: Integer;
  Output: TExecOutput;
  LineText: String;
  I: Integer;
  StillRunning: Boolean;
begin
  if not IsAdminInstallMode then
    exit;

  // 覆盖升级前先通过 SCM 优雅停止正在运行的 NTFS 索引系统服务，防止占用 {app}\*.dll
  if (not Exec(ExpandConstant('{sys}\sc.exe'), 'stop SimpleFileExplorerNtfsIndex', '', SW_HIDE, ewWaitUntilTerminated, ResultCode))
    or (ResultCode <> 0) then
    exit;

  for Attempt := 1 to 15 do
  begin
    StillRunning := False;
    if ExecAndCaptureOutput(ExpandConstant('{sys}\sc.exe'), 'query SimpleFileExplorerNtfsIndex', '',
      SW_HIDE, ewWaitUntilTerminated, ResultCode, Output) and (ResultCode = 0) then
    begin
      for I := 0 to GetArrayLength(Output.StdOut) - 1 do
      begin
        LineText := Uppercase(Output.StdOut[I]);
        if (Pos('RUNNING', LineText) > 0) or (Pos('STOP_PENDING', LineText) > 0) then
        begin
          StillRunning := True;
          break;
        end;
      end;
    end;

    if not StillRunning then
      break;
    Sleep(300);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
  begin
    StopNtfsServiceBeforeUpgrade();
  end;
end;

#include "UninstallEx.iss"
