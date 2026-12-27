#ifndef MyAppVersion
  #define MyAppVersion "1.2.10"
#endif

[Setup]
AppName=TagEverything
AppVersion={#MyAppVersion}
AppVerName=TagEverything
DefaultDirName={autopf}\TagEverything
DefaultGroupName=TagEverything
OutputDir=.\Installer
OutputBaseFilename=TagEverything-V{#MyAppVersion}-Win-x64
SetupIconFile=TagEverything.UI\Assets\TagEverything.ico
UninstallDisplayIcon={app}\bin\TagEverything.ico
Compression=lzma
LZMAUseSeparateProcess=yes
CompressionThreads=1
SolidCompression=yes
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
ChangesAssociations=yes
#ifdef SmokeTest
AppId=TagEverything-Isolated-Smoke
PrivilegesRequired=lowest
CreateUninstallRegKey=no
#else
PrivilegesRequired=admin
#endif

[Files]
Source: "publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "scripts\verify-dotnet-installer.ps1"; Flags: dontcopy

[Icons]
#ifndef SmokeTest
Name: "{group}\TagEverything"; Filename: "{app}\TagEverything.exe"; IconFilename: "{app}\bin\TagEverything.ico"
Name: "{autodesktop}\TagEverything"; Filename: "{app}\TagEverything.exe"; IconFilename: "{app}\bin\TagEverything.ico"; Tasks: desktopicon
#endif

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Registry]
#ifndef SmokeTest
Root: HKCR; Subkey: ".library"; ValueType: string; ValueName: ""; ValueData: "TagEverythingLibrary"; Flags: uninsdeletevalue
Root: HKCR; Subkey: "TagEverythingLibrary"; ValueType: string; ValueName: ""; ValueData: "TagEverything Library File"; Flags: uninsdeletekey
Root: HKCR; Subkey: "TagEverythingLibrary\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\bin\TagEverything.ico"",0"
Root: HKCR; Subkey: "TagEverythingLibrary\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\TagEverything.exe"" ""%1"""
#endif

[Run]
Filename: "{app}\TagEverything.exe"; Description: "{cm:LaunchProgram,TagEverything}"; Flags: nowait postinstall skipifsilent; Check: CanLaunchApplication

[Code]
var
  DeleteSettingsOnUninstall: Boolean;
  SettingsPath: String;
  RuntimeDownloadPage: TDownloadWizardPage;
  RuntimeInstallPage: TOutputProgressWizardPage;

#include "setup/dotnet-runtime.iss"

function HasDesktopRuntime: Boolean;
var
  Root: String;
begin
  if not RegQueryStringValue(HKLM64, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64', 'InstallLocation', Root) then
    Root := ExpandConstant('{pf64}\dotnet');
  Result := HasDesktopRuntimeAt(Root);
end;

procedure InitializeWizard;
begin
  RuntimeDownloadPage := CreateDownloadPage('下载 .NET 11 运行环境',
    '正在从 Microsoft 下载 .NET 11 Desktop Runtime（x64）。', nil);
  RuntimeDownloadPage.ShowBaseNameInsteadOfUrl := True;
  RuntimeInstallPage := CreateOutputProgressPage('安装 .NET 11 运行环境',
    '正在运行 Microsoft Windows 安装程序，请稍候。');
end;

function InstallDesktopRuntime(var ResultCode: Integer): String;
var
  InstallerPath, Parameters: String;
  VerificationCode: Integer;
begin
  Result := '';
  InstallerPath := ExpandConstant('{tmp}\windowsdesktop-runtime-11-win-x64.exe');
  RuntimeDownloadPage.Clear;
  RuntimeDownloadPage.Add('https://aka.ms/dotnet/11.0/windowsdesktop-runtime-win-x64.exe',
    'windowsdesktop-runtime-11-win-x64.exe', '');
  RuntimeDownloadPage.Show;
  try
    try
      RuntimeDownloadPage.Download;
    except
      Log('Runtime download failed: ' + GetExceptionMessage);
      if RuntimeDownloadPage.AbortedByUser then
        Result := '.NET 11 下载已取消。请重试后继续安装。'
      else
        Result := '无法下载 .NET 11 运行环境。请检查网络连接，然后重试。' + #13#10 + GetExceptionMessage;
    end;
  finally
    RuntimeDownloadPage.Hide;
  end;
  if Result <> '' then
    Exit;

  RuntimeInstallPage.SetText('正在验证 Microsoft 数字签名…', '');
  RuntimeInstallPage.Show;
  try
    ExtractTemporaryFile('verify-dotnet-installer.ps1');
    Parameters := '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' +
      ExpandConstant('{tmp}\verify-dotnet-installer.ps1') + '" -InstallerPath "' + InstallerPath + '"';
    if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Parameters,
      '', SW_HIDE, ewWaitUntilTerminated, VerificationCode) then
      Result := '无法启动 Windows 数字签名验证。请重试。'
    else if VerificationCode <> 0 then
      Result := '.NET 11 安装包的 Microsoft 数字签名验证失败。请检查网络连接并重试。';
    if Result <> '' then
      Exit;

    RuntimeInstallPage.SetText('正在安装 .NET 11 Desktop Runtime（x64）…', '此过程可能需要几分钟。');
    Parameters := '/install /quiet /norestart /log "' + ExpandConstant('{tmp}\dotnet11-install.log') + '"';
    if not Exec(InstallerPath, Parameters, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
      Result := '无法启动 Microsoft .NET 11 安装程序。Windows 错误代码：' + IntToStr(ResultCode) + '。';
  finally
    RuntimeInstallPage.Hide;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := EnsureDesktopRuntime(NeedsRestart);
end;

function NeedRestart: Boolean;
begin
  Result := RuntimeRestartRequired;
end;

function CanLaunchApplication: Boolean;
begin
  Result := not RuntimeRestartRequired;
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo,
  MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
begin
  Result := MemoDirInfo + NewLine + NewLine + MemoGroupInfo + NewLine + NewLine + MemoTasksInfo;
  if not HasDesktopRuntime then
  begin
    Result := Result + NewLine + NewLine + '所需运行环境：' + NewLine + Space +
      '将自动从 Microsoft 下载并安装 .NET 11 Desktop Runtime（x64）。';
  end;
end;

function InitializeUninstall: Boolean;
var
  LocalData: String;
  OptionsForm: TSetupForm;
  DeleteCheckBox: TNewCheckBox;
  PathLabel: TNewStaticText;
  ContinueButton, CancelButton: TNewButton;
begin
  Result := True;
  DeleteSettingsOnUninstall := False;
  if UninstallSilent then
    Exit;

  LocalData := ExpandConstant('{localappdata}');
  if (LocalData = '') or not DirExists(LocalData) then
    Exit;
  SettingsPath := AddBackslash(LocalData) + 'TagEverything';

#if VER >= EncodeVer(6, 6, 0)
  OptionsForm := CreateCustomForm(430, 136, True, True);
#else
  OptionsForm := CreateCustomForm;
  OptionsForm.ClientWidth := ScaleX(430);
  OptionsForm.ClientHeight := ScaleY(136);
#endif
  try
    OptionsForm.Caption := 'TagEverything 卸载选项';
    OptionsForm.BorderStyle := bsDialog;
    OptionsForm.Position := poScreenCenter;

    DeleteCheckBox := TNewCheckBox.Create(OptionsForm);
    DeleteCheckBox.Parent := OptionsForm;
    DeleteCheckBox.SetBounds(ScaleX(16), ScaleY(14), ScaleX(398), ScaleY(22));
    DeleteCheckBox.Caption := '删除配置文件';
    DeleteCheckBox.Checked := False;

    PathLabel := TNewStaticText.Create(OptionsForm);
    PathLabel.Parent := OptionsForm;
    PathLabel.AutoSize := False;
    PathLabel.WordWrap := True;
    PathLabel.SetBounds(ScaleX(16), ScaleY(42), ScaleX(398), ScaleY(44));
    PathLabel.Caption := '勾选后将删除以下目录及其中所有文件：' + #13#10 + SettingsPath;

    ContinueButton := TNewButton.Create(OptionsForm);
    ContinueButton.Parent := OptionsForm;
    ContinueButton.SetBounds(ScaleX(218), ScaleY(96), ScaleX(92), ScaleY(28));
    ContinueButton.Caption := '继续卸载';
    ContinueButton.Default := True;
    ContinueButton.ModalResult := mrOk;

    CancelButton := TNewButton.Create(OptionsForm);
    CancelButton.Parent := OptionsForm;
    CancelButton.SetBounds(ScaleX(322), ScaleY(96), ScaleX(92), ScaleY(28));
    CancelButton.Caption := '取消';
    CancelButton.Cancel := True;
    CancelButton.ModalResult := mrCancel;

    Result := OptionsForm.ShowModal = mrOk;
    DeleteSettingsOnUninstall := Result and DeleteCheckBox.Checked;
  finally
    OptionsForm.Free;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if (CurUninstallStep <> usPostUninstall) or not DeleteSettingsOnUninstall then
    Exit;
  if not DirExists(SettingsPath) then
    Exit;
  if not DelTree(SettingsPath, True, True, True) then
    MsgBox('部分配置文件无法删除，请手动检查：' + #13#10 + SettingsPath, mbError, MB_OK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  SourcePath, ExpectedDirectory, Script, Parameters: String;
  ResultCode: Integer;
begin
  { The original setup loader may still hold the downloaded file open at ssDone.
    A hidden helper retries deletion after a successful installation only. }
  if CurStep <> ssDone then
    Exit;
  SourcePath := ExpandConstant('{srcexe}');
  ExpectedDirectory := AddBackslash(ExpandConstant('{app}')) + 'Updates';
  if CompareText(RemoveBackslashUnlessRoot(ExtractFileDir(SourcePath)), ExpectedDirectory) <> 0 then
    Exit;
  if CompareText(ExtractFileName(SourcePath), 'TagEverything-V{#MyAppVersion}-Win-x64.exe') <> 0 then
    Exit;
  StringChangeEx(SourcePath, '''', '''''', True);
  Script := '$ErrorActionPreference = ''Stop''; $file = ''' + SourcePath + '''; ' +
    'for ($i = 0; $i -lt 120; $i++) { ' +
    'try { [System.IO.File]::Delete($file); break } ' +
    'catch { Start-Sleep -Milliseconds 500 } }';
  Parameters := '-NoProfile -NonInteractive -WindowStyle Hidden -Command "& { ' + Script + ' }"';
  if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Parameters,
    '', SW_HIDE, ewNoWait, ResultCode) then
    Log('Unable to schedule downloaded installer cleanup: ' + IntToStr(ResultCode));
end;
