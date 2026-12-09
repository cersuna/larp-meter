# Same as uninstalling Usage Widget from Windows Settings > Apps.
# Pass -RemoveSettings to also delete %APPDATA%\UsageWidget (position and preferences).
param([switch]$RemoveSettings)
$ErrorActionPreference = 'Stop'
$uninstaller = Join-Path $env:LOCALAPPDATA 'Programs\UsageWidget\uninstall.exe'
if (-not (Test-Path $uninstaller)) { throw 'Usage Widget is not installed.' }
$uninstallArgs = @('/uninstall', '/silent')
if ($RemoveSettings) { $uninstallArgs += '/removesettings' }
$p = Start-Process $uninstaller -ArgumentList $uninstallArgs -PassThru
$null = $p.Handle # keeps ExitCode readable after exit
$p.WaitForExit()
if ($p.ExitCode -ne 0) { throw 'Uninstall failed. Run it from Windows Settings > Apps to see the error.' }
Write-Host 'Usage Widget removed.'
