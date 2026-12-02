param([Parameter(Mandatory)][string]$InstallerPath)
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'check-runtime.ps1')
$installer = (Resolve-Path -LiteralPath $InstallerPath).Path
$smokeRoot = Join-Path ([IO.Path]::GetTempPath()) ('TagEverything-install-smoke-' + [guid]::NewGuid().ToString('N'))
$target = Join-Path $smokeRoot "app update's directory"
$library = Join-Path $smokeRoot 'library'
New-Item -ItemType Directory -Path $library -Force | Out-Null
$settings = Join-Path $env:LOCALAPPDATA 'TagEverything\settings.json'
$settingsExisted = Test-Path -LiteralPath $settings
if ($settingsExisted) { Copy-Item -LiteralPath $settings -Destination (Join-Path $smokeRoot 'settings.backup') }
$appProcess = $null
try {
    $installArgs = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NOICONS /TASKS="" /DIR="' + $target + '" /LOG="' + (Join-Path $smokeRoot 'install.log') + '"'
    $installation = Start-Process -FilePath $installer -ArgumentList $installArgs -Wait -PassThru -WindowStyle Hidden
    if ($installation.ExitCode -ne 0) { throw "Installer failed: $($installation.ExitCode)" }
    $installLog = Get-Content -LiteralPath (Join-Path $smokeRoot 'install.log') -Raw
    if (!$installLog.Contains('.NET 11 Desktop Runtime (x64) is already installed; skipping download.')) {
        throw 'Installer did not detect the existing .NET 11 runtime.'
    }
    $exe = Join-Path $target 'TagEverything.exe'
    if (!(Test-Path -LiteralPath $exe)) { throw 'Main executable missing after installation.' }
    $appProcess = Start-Process -FilePath $exe -ArgumentList ('"' + $library + '"') -PassThru -WindowStyle Hidden
    $ready = $false
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        Start-Sleep -Milliseconds 250
        $appProcess.Refresh()
        if ($appProcess.HasExited) { throw 'Installed application exited before startup completed.' }
        if ($appProcess.MainWindowTitle -eq 'TagEverything · 文件库' -and (Test-Path -LiteralPath (Join-Path $library 'TagEverythingData\library.db'))) { $ready = $true; break }
    }
    if (!$ready) { throw 'Installed application did not initialize a library/window.' }
    $appProcess.CloseMainWindow() | Out-Null
    if (!$appProcess.WaitForExit(10000)) { throw 'Installed application did not exit normally.' }
    if ($appProcess.ExitCode -ne 0) { throw "Application failed: $($appProcess.ExitCode)" }
    # The updater bootstrap must connect before loading settings or opening the library.
    # An impossible expected tag guarantees this probe cannot download or run an installer.
    $pipeName = 'TagEverything-Update-' + [guid]::NewGuid().ToString('N')
    $pipe = [IO.Pipes.NamedPipeServerStream]::new($pipeName, [IO.Pipes.PipeDirection]::InOut, 1,
        [IO.Pipes.PipeTransmissionMode]::Byte, [IO.Pipes.PipeOptions]::Asynchronous -bor [IO.Pipes.PipeOptions]::CurrentUserOnly)
    $worker = $null
    $reader = $null
    try {
        $worker = Start-Process -FilePath $exe -ArgumentList @('--update-worker', $pipeName, 'V0.0.0') -PassThru -WindowStyle Hidden
        $pipe.WaitForConnectionAsync().WaitAsync([TimeSpan]::FromSeconds(15)).GetAwaiter().GetResult()
        $reader = [IO.StreamReader]::new($pipe)
        $message = $reader.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(30)).GetAwaiter().GetResult() | ConvertFrom-Json
        if ($message.Kind -ne 'error') { throw 'Updater accepted an unexpected release tag.' }
        if (!$worker.WaitForExit(5000) -or $worker.ExitCode -ne 1) { throw 'Updater bootstrap did not exit cleanly after rejecting the tag.' }
    } finally {
        if ($reader) { $reader.Dispose() }
        $pipe.Dispose()
        if ($worker -and !$worker.HasExited) { $worker.Kill(); $worker.WaitForExit() }
        if ($worker) { $worker.Dispose() }
    }
    # Run the downloaded setup from within a path containing spaces and an apostrophe.
    # The cleanup helper must wait for the setup loader to release the executable.
    $updates = Join-Path $target 'Updates'
    New-Item -ItemType Directory -Path $updates -Force | Out-Null
    $downloadedInstaller = Join-Path $updates ([IO.Path]::GetFileName($installer))
    Copy-Item -LiteralPath $installer -Destination $downloadedInstaller
    $update = Start-Process -FilePath $downloadedInstaller -ArgumentList $installArgs -Wait -PassThru -WindowStyle Hidden
    if ($update.ExitCode -ne 0) { throw "Update installer failed: $($update.ExitCode)" }
    for ($attempt = 0; $attempt -lt 80 -and (Test-Path -LiteralPath $downloadedInstaller); $attempt++) {
        Start-Sleep -Milliseconds 250
    }
    if (Test-Path -LiteralPath $downloadedInstaller) { throw 'Installed update did not remove its downloaded installer.' }
    if (!(Test-Path -LiteralPath $installer)) { throw 'Update cleanup removed the original external installer.' }
    $uninstaller = Join-Path $target 'unins000.exe'
    $uninstall = Start-Process -FilePath $uninstaller -ArgumentList '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -Wait -PassThru -WindowStyle Hidden
    if ($uninstall.ExitCode -ne 0 -or (Test-Path -LiteralPath $exe)) { throw 'Uninstall smoke check failed.' }
    Write-Output 'PASS: installer, first library startup, normal shutdown, updater bootstrap, update installation and installer cleanup, uninstall.'
} finally {
    if ($appProcess -and !$appProcess.HasExited) { $appProcess.Kill(); $appProcess.WaitForExit() }
    if ($settingsExisted) { Copy-Item -LiteralPath (Join-Path $smokeRoot 'settings.backup') -Destination $settings -Force }
    elseif (Test-Path -LiteralPath $settings) { Remove-Item -LiteralPath $settings }
    Write-Output "Installer logs retained: $smokeRoot"
}
