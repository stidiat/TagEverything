[Setup]
AppName=TagEverything runtime prerequisite tests
AppVersion=1.0
DefaultDirName={tmp}\TagEverything-runtime-tests
CreateAppDir=no
Uninstallable=no
PrivilegesRequired=lowest
OutputBaseFilename=runtime-prerequisite-tests

[Code]
#include "dotnet-runtime.iss"

var
  FixtureRoot, InstallError: String;
  InstallCode, InstallCalls, Assertions, TestExitCode: Integer;
  InstallMakesRuntimeAvailable: Boolean;

procedure Require(Condition: Boolean; const Description: String);
begin
  Assertions := Assertions + 1;
  if not Condition then
    RaiseException(Description);
end;

procedure Touch(const Path: String);
begin
  ForceDirectories(ExtractFileDir(Path));
  if not SaveStringToFile(Path, 'fixture', False) then
    RaiseException('Unable to create runtime fixture: ' + Path);
end;

procedure AddFramework(const Framework, Version, RequiredFile: String);
begin
  Touch(FixtureRoot + '\shared\' + Framework + '\' + Version + '\' + RequiredFile);
end;

procedure AddRuntime(const Version: String);
begin
  Touch(FixtureRoot + '\dotnet.exe');
  AddFramework('Microsoft.WindowsDesktop.App', Version, 'PresentationFramework.dll');
  AddFramework('Microsoft.NETCore.App', Version, 'coreclr.dll');
end;

procedure Reset;
begin
  DelTree(FixtureRoot, True, True, True);
  RuntimeRestartRequired := False;
  InstallError := '';
  InstallCode := 0;
  InstallCalls := 0;
  InstallMakesRuntimeAvailable := True;
end;

function HasDesktopRuntime: Boolean;
begin
  Result := HasDesktopRuntimeAt(FixtureRoot);
end;

function InstallDesktopRuntime(var ResultCode: Integer): String;
begin
  InstallCalls := InstallCalls + 1;
  ResultCode := InstallCode;
  Result := InstallError;
  if InstallMakesRuntimeAvailable and (Result = '') then
    AddRuntime('11.0.0');
end;

procedure CheckInstall(Code: Integer; Available, Success, Restart: Boolean);
var
  NeedsRestart: Boolean;
  Error: String;
begin
  Reset;
  InstallCode := Code;
  InstallMakesRuntimeAvailable := Available;
  NeedsRestart := False;
  Error := EnsureDesktopRuntime(NeedsRestart);
  Require((Error = '') = Success, 'Unexpected result for installer code ' + IntToStr(Code));
  Require(InstallCalls = 1, 'Missing runtime must be installed once');
  Require(RuntimeRestartRequired = Restart, 'Restart state must reflect the installer result');
  Require(NeedsRestart = (Restart and not Available), 'Restart before continuing is needed only when runtime remains unavailable');
end;

procedure RunTests;
var
  NeedsRestart: Boolean;
  Error: String;
begin
  FixtureRoot := ExpandConstant('{tmp}\runtime-fixture');
  Reset;
  AddRuntime('9.0.23');
  AddRuntime('10.0.13');
  AddRuntime('12.0.0');
  AddRuntime('11.0.0-preview.1');
  Require(not HasDesktopRuntime, 'Other major versions and previews must not satisfy .NET 11');
  AddFramework('Microsoft.WindowsDesktop.App', '11.0.7', 'PresentationFramework.dll');
  Require(not HasDesktopRuntime, 'Desktop framework without stable core runtime is incomplete');
  AddFramework('Microsoft.NETCore.App', '11.0.8', 'coreclr.dll');
  Require(HasDesktopRuntime, 'Stable desktop and core patch versions can roll forward independently');
  NeedsRestart := False;
  Require(EnsureDesktopRuntime(NeedsRestart) = '', 'Existing runtime should allow installation');
  Require(InstallCalls = 0, 'Existing runtime must skip download and execution');
  Reset;
  AddFramework('Microsoft.NETCore.App', '11.0.0', 'coreclr.dll');
  Touch(FixtureRoot + '\dotnet.exe');
  Require(not HasDesktopRuntime, 'Core runtime alone cannot run WPF');

  CheckInstall(0, True, True, False);
  NeedsRestart := False;
  Require(EnsureDesktopRuntime(NeedsRestart) = '', 'Rechecking an installed runtime succeeds');
  Require(InstallCalls = 1, 'A repeated preparation must not reinstall the runtime');
  CheckInstall(0, False, False, False);
  CheckInstall(1602, False, False, False);
  CheckInstall(1618, False, False, False);
  CheckInstall(1603, False, False, False);
  CheckInstall(3010, True, True, True);
  CheckInstall(3010, False, False, True);
  CheckInstall(1641, True, True, True);
  CheckInstall(1641, False, False, True);

  Reset;
  InstallError := 'download canceled or signature verification failed';
  NeedsRestart := False;
  Error := EnsureDesktopRuntime(NeedsRestart);
  Require(Error = InstallError, 'Download/verification failures must block application installation');
  Require(not NeedsRestart, 'Download failure must not request a reboot');
  InstallError := '';
  Require(EnsureDesktopRuntime(NeedsRestart) = '', 'Retry after a download failure should succeed');
end;

procedure InitializeWizard;
var
  Report: String;
begin
  try
    RunTests;
    Report := 'PASS runtime prerequisite tests: ' + IntToStr(Assertions) + ' assertions';
  except
    TestExitCode := 1;
    Report := 'FAIL: ' + GetExceptionMessage;
  end;
  Log(Report);
  SaveStringToFile(ExpandConstant('{param:RESULTFILE}'), Report, False);
end;

function GetCustomSetupExitCode: Integer;
begin
  Result := TestExitCode;
end;
