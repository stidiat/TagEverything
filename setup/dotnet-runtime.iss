{ Shared prerequisite logic. The installer and isolated tests supply the two
  platform operations below; tests never install or remove a system runtime. }
var
  RuntimeRestartRequired: Boolean;

function HasDesktopRuntime: Boolean; forward;
function InstallDesktopRuntime(var ResultCode: Integer): String; forward;

function HasSharedFramework(const Root, Framework, RequiredFile: String): Boolean;
var
  RuntimePath: String;
  FindRec: TFindRec;
begin
  Result := False;
  RuntimePath := AddBackslash(Root) + 'shared\' + Framework + '\';
  if FindFirst(RuntimePath + '11.0.*', FindRec) then
  begin
    try
      repeat
        { A preview cannot satisfy an application targeting the stable runtime. }
        if (Pos('-', FindRec.Name) = 0) and
           FileExists(RuntimePath + FindRec.Name + '\' + RequiredFile) then
        begin
          Result := True;
          Break;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function HasDesktopRuntimeAt(const Root: String): Boolean;
begin
  Result := FileExists(AddBackslash(Root) + 'dotnet.exe') and
    HasSharedFramework(Root, 'Microsoft.WindowsDesktop.App', 'PresentationFramework.dll') and
    HasSharedFramework(Root, 'Microsoft.NETCore.App', 'coreclr.dll');
end;

function EnsureDesktopRuntime(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  Result := '';
  if HasDesktopRuntime then
  begin
    Log('.NET 11 Desktop Runtime (x64) is already installed; skipping download.');
    Exit;
  end;

  Log('.NET 11 Desktop Runtime (x64) is missing; installing the Microsoft prerequisite.');
  ResultCode := -1;
  Result := InstallDesktopRuntime(ResultCode);
  if Result <> '' then
    Exit;

  Log('Microsoft .NET installer exit code: ' + IntToStr(ResultCode));
  if ResultCode = 1602 then
    Result := '.NET 11 运行环境安装已取消。请重试后继续安装 TagEverything。'
  else if ResultCode = 1618 then
    Result := '另一个 Windows 安装程序正在运行。请等待其完成，然后重试。'
  else if (ResultCode <> 0) and (ResultCode <> 3010) and (ResultCode <> 1641) then
    Result := '.NET 11 运行环境安装失败，错误代码：' + IntToStr(ResultCode) + '。请重试。';
  if Result <> '' then
    Exit;

  RuntimeRestartRequired := (ResultCode = 3010) or (ResultCode = 1641);
  if not HasDesktopRuntime then
  begin
    NeedsRestart := RuntimeRestartRequired;
    if NeedsRestart then
      Result := '.NET 11 运行环境需要重启 Windows。请重启后重新运行 TagEverything 安装程序。'
    else
      Result := '安装后仍未检测到 .NET 11 Desktop Runtime（x64）。请重试，或从 https://dotnet.microsoft.com/download/dotnet/11.0 手动安装。';
  end;
end;
