[Code]
// 全局变量，用于记录用户是否选择删除配置数据
var
  ShouldDeleteAppData: Boolean;

const
  SHCNE_ASSOCCHANGED = $08000000;
  SHCNF_IDLIST = $0000;

procedure SHChangeNotify(wEventId: Integer; uFlags: Cardinal; dwItem1: Integer; dwItem2: Integer);
external 'SHChangeNotify@shell32.dll stdcall';

function IsAppProcessRunning(): Boolean;
var
  ResultCode, I: Integer;
  Output: TExecOutput;
  Prefix: String;
begin
  Result := False;
  // /FO CSV 避免长进程名在表格模式下被截断到 25 字符，并按精确映像名匹配（同时覆盖主窗口与 --ntfs-indexer-daemon 后台守护）
  Prefix := '"' + Lowercase('{#MyAppExeName}') + '",';
  if ExecAndCaptureOutput(ExpandConstant('{sys}\tasklist.exe'),
    '/NH /FO CSV /FI "IMAGENAME eq {#MyAppExeName}"', '',
    SW_HIDE, ewWaitUntilTerminated, ResultCode, Output) and (ResultCode = 0) then
  begin
    for I := 0 to GetArrayLength(Output.StdOut) - 1 do
    begin
      if Pos(Prefix, Lowercase(Trim(Output.StdOut[I]))) = 1 then
      begin
        Result := True;
        exit;
      end;
    end;
  end;
end;

procedure StopAndUninstallNtfsService();
var
  ResultCode, Attempt, I: Integer;
  Output: TExecOutput;
  LineText: String;
  StillRunning: Boolean;
  StagedDir: String;
begin
  // 优先通过 SCM 停止并注销 Everything 式 NTFS 索引 Windows 系统服务，避免占用安装目录或残留系统服务项
  if Exec(ExpandConstant('{sys}\sc.exe'), 'stop SimpleFileExplorerNtfsIndex', '', SW_HIDE, ewWaitUntilTerminated, ResultCode)
    and (ResultCode = 0) then
  begin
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

  Exec(ExpandConstant('{sys}\sc.exe'), 'delete SimpleFileExplorerNtfsIndex', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

  StagedDir := ExpandConstant('{commonappdata}\{#MyAppCompanyName}\{#MyAppName}\IndexService');
  if DirExists(StagedDir) then
  begin
    DelTree(StagedDir, True, True, True);
  end;
end;

procedure ForceStopAppProcess();
var
  ResultCode: Integer;
begin
  StopAndUninstallNtfsService();
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#MyAppExeName} /T', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(400);
end;

procedure CleanupUserShellContextMenu();
var
  RemovedAny: Boolean;
begin
  // 清理应用内通过 ShellIntegrationService 注册的当前用户文件夹/目录背景/驱动器右键菜单项
  RemovedAny := False;
  if RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\Directory\shell\SimpleFileExplorer') then
    RemovedAny := True;
  if RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\Directory\Background\shell\SimpleFileExplorer') then
    RemovedAny := True;
  if RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\Drive\shell\SimpleFileExplorer') then
    RemovedAny := True;

  if RemovedAny then
  begin
    SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, 0, 0);
  end;
end;

function PromptUninstallOptions(): Boolean;
var
  CustomForm: TSetupForm;
  ProcessRunning, HasAppData: Boolean;
  InfoLabel: TNewStaticText;
  KeepDataCheck: TNewCheckBox;
  BtnUninstall, BtnCancel: TNewButton;
  BtnWidth, BtnHeight, MarginX: Integer;
begin
  // 静默卸载（/SILENT 或 /VERYSILENT）不弹模态窗，自动保留用户数据并在需要时静默结束进程
  if UninstallSilent then
  begin
    if IsAppProcessRunning() then
    begin
      ForceStopAppProcess();
    end;
    ShouldDeleteAppData := False;
    Result := True;
    exit;
  end;

  Result := False;
  ShouldDeleteAppData := False;
  ProcessRunning := IsAppProcessRunning();
  HasAppData := DirExists(ExpandConstant('{#MyAppDataDir}'));

  // CreateCustomForm 内部自动按当前 DPI 缩放窗口尺寸，传参保持 100% DPI 基准整数值
  CustomForm := CreateCustomForm(480, 210, False, True);
  try
    CustomForm.Caption := ExpandConstant('{cm:UninstallWizardTitle}');
    CustomForm.Position := poScreenCenter;

    MarginX := ScaleX(20);

    InfoLabel := TNewStaticText.Create(CustomForm);
    InfoLabel.Parent := CustomForm;
    InfoLabel.Left := MarginX;
    InfoLabel.Top := ScaleY(18);
    InfoLabel.AutoSize := False;
    InfoLabel.Width := CustomForm.ClientWidth - (MarginX * 2);
    InfoLabel.Height := ScaleY(105);
    InfoLabel.WordWrap := True;
    if ProcessRunning then
      InfoLabel.Caption := ExpandConstant('{cm:UninstallProcessRunning}')
    else
      InfoLabel.Caption := ExpandConstant('{cm:UninstallPreparing}');

    KeepDataCheck := TNewCheckBox.Create(CustomForm);
    KeepDataCheck.Parent := CustomForm;
    KeepDataCheck.Left := MarginX;
    KeepDataCheck.Top := ScaleY(130);
    KeepDataCheck.Width := CustomForm.ClientWidth - (MarginX * 2);
    KeepDataCheck.Height := ScaleY(24);
    KeepDataCheck.Caption := ExpandConstant('{cm:KeepUserData}');
    KeepDataCheck.Checked := True;
    KeepDataCheck.Visible := HasAppData;

    BtnWidth := CustomForm.CalculateButtonWidth([
      ExpandConstant('{cm:ContinueUninstall}'),
      ExpandConstant('{cm:UninstallCancel}')
    ]);
    BtnHeight := ScaleY(26);

    BtnCancel := TNewButton.Create(CustomForm);
    BtnCancel.Parent := CustomForm;
    BtnCancel.Caption := ExpandConstant('{cm:UninstallCancel}');
    BtnCancel.ModalResult := mrCancel;
    BtnCancel.Cancel := True;
    BtnCancel.Width := BtnWidth;
    BtnCancel.Height := BtnHeight;
    BtnCancel.Left := CustomForm.ClientWidth - MarginX - BtnWidth;
    BtnCancel.Top := CustomForm.ClientHeight - ScaleY(16) - BtnHeight;

    BtnUninstall := TNewButton.Create(CustomForm);
    BtnUninstall.Parent := CustomForm;
    BtnUninstall.Caption := ExpandConstant('{cm:ContinueUninstall}');
    BtnUninstall.ModalResult := mrOk;
    BtnUninstall.Default := True;
    BtnUninstall.Width := BtnWidth;
    BtnUninstall.Height := BtnHeight;
    BtnUninstall.Left := BtnCancel.Left - ScaleX(10) - BtnWidth;
    BtnUninstall.Top := BtnCancel.Top;

    if CustomForm.ShowModal() = mrOk then
    begin
      if ProcessRunning then
      begin
        ForceStopAppProcess();
      end;
      ShouldDeleteAppData := HasAppData and (not KeepDataCheck.Checked);
      Result := True;
    end;
  finally
    CustomForm.Free;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    if not PromptUninstallOptions() then
    begin
      Abort;
    end;
    // 即使进程未运行（如服务处于已停止状态），也确保彻底注销 Windows 系统服务并清理暂存目录
    StopAndUninstallNtfsService();
  end
  else if CurUninstallStep = usPostUninstall then
  begin
    // 无条件清理 HKCU 系统文件夹右键菜单项，避免卸载后残留死链菜单
    CleanupUserShellContextMenu();

    // 仅删除应用自身数据目录，不删除上层 RainbowWolfer 厂商共享目录
    if ShouldDeleteAppData then
    begin
      DelTree(ExpandConstant('{#MyAppDataDir}'), True, True, True);
    end;
  end;
end;
