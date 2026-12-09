# Builds the installer from source and runs it: installs to %LOCALAPPDATA%\Programs\UsageWidget, starts with
# Windows (per-user, no admin) and launches the widget. Needs the .NET SDK.
#   powershell -ExecutionPolicy Bypass -File install.ps1              # build + install + start
#   powershell -ExecutionPolicy Bypass -File install.ps1 -BuildOnly   # only build dist\UsageWidgetSetup.exe
param([switch]$BuildOnly, [switch]$NoStart, [switch]$NoAutostart)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$setup = Join-Path $root 'dist\UsageWidgetSetup.exe'

Write-Host 'Building...'
& dotnet build (Join-Path $root 'setup\Setup.csproj') -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
New-Item -ItemType Directory -Force (Split-Path $setup) | Out-Null
Copy-Item (Join-Path $root 'setup\bin\Release\net48\UsageWidgetSetup.exe') $setup -Force
Write-Host "Built $setup"
if ($BuildOnly) { return }

$setupArgs = @('/silent')
if ($NoStart) { $setupArgs += '/nostart' }
if ($NoAutostart) { $setupArgs += '/noautostart' }
# Not -Wait: that would also wait for the widget the installer starts.
$p = Start-Process $setup -ArgumentList $setupArgs -PassThru
$null = $p.Handle # keeps ExitCode readable after exit
$p.WaitForExit()
if ($p.ExitCode -ne 0) { throw 'Install failed. Run dist\UsageWidgetSetup.exe to see the error.' }
Write-Host 'Installed.'
