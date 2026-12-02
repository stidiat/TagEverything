param([string]$CompilerPath, [switch]$SmokeTest)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
[xml]$versionProperties = Get-Content -LiteralPath (Join-Path $projectRoot 'Directory.Build.props') -Raw
$version = [string]$versionProperties.Project.PropertyGroup.Version
$installerFileName = "TagEverything-V$version-Win-x64.exe"
if (!$CompilerPath) {
    $command = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($command) { $CompilerPath = $command.Source }
    else { $CompilerPath = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe' }
}
if (!(Test-Path -LiteralPath $CompilerPath)) { throw 'Inno Setup compiler missing. Supply -CompilerPath or install Inno Setup 6.' }
& $CompilerPath "/DMyAppVersion=$version" (Join-Path $projectRoot 'installer.iss')
if ($LASTEXITCODE -ne 0) { throw 'Production installer compilation failed.' }
$installerPath = Join-Path $projectRoot "Installer\$installerFileName"
$checksum = (Get-FileHash -LiteralPath $installerPath -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath (Join-Path $projectRoot 'Installer\SHA256SUMS.txt') -Value "$checksum  $installerFileName" -Encoding ascii
if ($SmokeTest) {
    & (Join-Path $PSScriptRoot 'test-runtime-prerequisite.ps1') -CompilerPath $CompilerPath
    $smokeOutput = Join-Path $projectRoot 'artifacts\installer-smoke'
    New-Item -ItemType Directory -Path $smokeOutput -Force | Out-Null
    # Use the same payload/runtime check, without modifying shell associations or global uninstall registration.
    & $CompilerPath '/DSmokeTest' "/DMyAppVersion=$version" ("/O" + $smokeOutput) (Join-Path $projectRoot 'installer.iss')
    if ($LASTEXITCODE -ne 0) { throw 'Smoke installer compilation failed.' }
    & (Join-Path $PSScriptRoot 'test-installer.ps1') -InstallerPath (Join-Path $smokeOutput $installerFileName)
}
