param([string]$CompilerPath, [switch]$VerifyDownload)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
if (!$CompilerPath) {
    $command = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($command) { $CompilerPath = $command.Source }
    else { $CompilerPath = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe' }
}
if (!(Test-Path -LiteralPath $CompilerPath)) { throw 'Inno Setup compiler missing. Supply -CompilerPath or install Inno Setup 6.' }
$output = Join-Path $projectRoot 'artifacts\runtime-prerequisite-tests'
New-Item -ItemType Directory -Path $output -Force | Out-Null
& $CompilerPath /Qp ("/O" + $output) (Join-Path $projectRoot 'setup\dotnet-runtime-tests.iss')
if ($LASTEXITCODE -ne 0) { throw 'Runtime prerequisite tests did not compile.' }
$report = Join-Path $output 'result.txt'
$arguments = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /RESULTFILE="' + $report + '" /LOG="' + (Join-Path $output 'tests.log') + '"'
$testProcess = Start-Process -FilePath (Join-Path $output 'runtime-prerequisite-tests.exe') -ArgumentList $arguments -PassThru -WindowStyle Hidden
if (!$testProcess.WaitForExit(30000)) { $testProcess.Kill(); throw 'Runtime prerequisite tests timed out.' }
if ($testProcess.ExitCode -ne 0 -or !(Test-Path -LiteralPath $report)) { throw 'Runtime prerequisite tests failed. See artifacts/runtime-prerequisite-tests/tests.log.' }
$result = Get-Content -LiteralPath $report -Raw
if (!$result.StartsWith('PASS ')) { throw $result }
Write-Output $result

if ($VerifyDownload) {
    $runtimeInstaller = Join-Path $output 'windowsdesktop-runtime-11-win-x64.exe'
    Invoke-WebRequest 'https://aka.ms/dotnet/11.0/windowsdesktop-runtime-win-x64.exe' -OutFile $runtimeInstaller -TimeoutSec 180
    $verifier = Join-Path $PSScriptRoot 'verify-dotnet-installer.ps1'
    $powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    & $powershell -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $verifier -InstallerPath $runtimeInstaller
    if ($LASTEXITCODE -ne 0) { throw 'Official Microsoft installer signature verification failed.' }
    $unsigned = Join-Path $output 'unsigned.exe'
    Set-Content -LiteralPath $unsigned -Value 'unsigned fixture' -Encoding ascii
    & $powershell -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $verifier -InstallerPath $unsigned *> (Join-Path $output 'unsigned-verification.log')
    if ($LASTEXITCODE -eq 0) { throw 'Unsigned installer was incorrectly accepted.' }
    Write-Output 'PASS official HTTPS download and Windows signature verification; unsigned executable rejected. No runtime was installed or removed.'
    $global:LASTEXITCODE = 0
}
