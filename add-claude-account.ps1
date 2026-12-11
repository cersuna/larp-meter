# Adds another Claude account that stays signed in next to your main one, so you never have to log out
# and back in to switch. Each account gets its own Claude Code folder (~/.claude-<name>).
#
#   powershell -ExecutionPolicy Bypass -File add-claude-account.ps1 -Name work
#   powershell -ExecutionPolicy Bypass -File add-claude-account.ps1 -Name work -Email me@company.com
#   powershell -ExecutionPolicy Bypass -File add-claude-account.ps1 -Name work -Remove
#
# Afterwards:
#   claude-work            starts Claude Code with that account (any normal claude arguments work)
#   claude                 still uses your main account
#   Larp Meter             shows both accounts
#   T3 Code                add a Claude provider instance whose home path is the new folder
param(
    [Parameter(Mandatory = $true)][string]$Name,
    [string]$Email,
    [switch]$Relogin,
    [switch]$Remove
)
$ErrorActionPreference = 'Stop'
if ($Name -notmatch '^[A-Za-z0-9][A-Za-z0-9_-]*$') { throw 'Use letters, numbers, "-" or "_" for -Name (for example: work).' }

$dir = Join-Path $env:USERPROFILE ".claude-$Name"
$claude = (Get-Command claude.exe -ErrorAction SilentlyContinue).Source
if (-not $claude) { $claude = Join-Path $env:USERPROFILE '.local\bin\claude.exe' }
if (-not (Test-Path $claude)) { throw 'Claude Code (claude.exe) was not found. Install it first.' }
$launcher = Join-Path (Split-Path $claude) "claude-$Name.cmd"
$ini = Join-Path $env:APPDATA 'LarpMeter\settings.ini'
$oldIni = Join-Path $env:APPDATA 'UsageWidget\settings.ini' # before 1.4 the widget was called Usage Widget

function Read-AccountId([string]$folder) {
    try { (Get-Content (Join-Path $folder '.credentials.json') -Raw | ConvertFrom-Json).claudeAiOauth.accountUuid } catch { $null }
}

function Read-Email([string]$folder, [string]$fallback) {
    foreach ($f in @((Join-Path $folder '.claude.json'), $fallback)) {
        if ($f -and (Test-Path $f)) { try { return (Get-Content $f -Raw | ConvertFrom-Json).oauthAccount.emailAddress } catch { } }
    }
    $null
}

# Rewrites the widget's claude_dirs list. The widget saves its own settings, so stop it first.
function Update-WidgetDirs([scriptblock]$change) {
    $running = @(Get-Process LarpMeter, UsageWidget -ErrorAction SilentlyContinue)
    $exe = if ($running.Count) { $running[0].Path } else { $null }
    $running | Stop-Process -Force
    if ($running.Count) { Start-Sleep -Milliseconds 400 }

    New-Item -ItemType Directory -Force (Split-Path $ini) | Out-Null
    if (-not (Test-Path $ini) -and (Test-Path $oldIni)) { Move-Item $oldIni $ini } # what the widget does on its next start
    $lines = [System.Collections.Generic.List[string]]::new()
    if (Test-Path $ini) { foreach ($l in [IO.File]::ReadAllLines($ini)) { $lines.Add($l) } }
    $index = -1
    for ($i = 0; $i -lt $lines.Count; $i++) { if ($lines[$i] -match '^\s*claude_dirs\s*=') { $index = $i } }
    $dirs = @()
    if ($index -ge 0) { $dirs = @(($lines[$index] -replace '^\s*claude_dirs\s*=', '').Split(';') | ForEach-Object { $_.Trim() } | Where-Object { $_ }) }
    $dirs = @(& $change $dirs)
    $line = 'claude_dirs=' + ($dirs -join ';')
    if ($index -ge 0) { $lines[$index] = $line } else { $lines.Add($line) }
    [IO.File]::WriteAllLines($ini, $lines)

    if ($exe) { Start-Process $exe }
    elseif (Test-Path (Join-Path $env:LOCALAPPDATA 'Programs\LarpMeter\LarpMeter.exe')) {
        Start-Process (Join-Path $env:LOCALAPPDATA 'Programs\LarpMeter\LarpMeter.exe')
    }
}

if ($Remove) {
    if (Test-Path (Join-Path $dir '.credentials.json')) {
        $env:CLAUDE_CONFIG_DIR = $dir
        try { & $claude auth logout | Out-Null } catch { }
        Remove-Item Env:CLAUDE_CONFIG_DIR
    }
    Remove-Item $launcher -Force -ErrorAction SilentlyContinue
    Update-WidgetDirs { param($dirs) $dirs | Where-Object { $_ -ne $dir } }
    Write-Host "Signed out and removed claude-$Name. Its folder is kept: $dir (delete it if you don't need its history)."
    Write-Host 'If you added it to T3 Code, remove that Claude instance there too.'
    return
}

New-Item -ItemType Directory -Force $dir | Out-Null
$credentials = Join-Path $dir '.credentials.json'

if ($Relogin -or -not (Test-Path $credentials)) {
    Write-Host ''
    Write-Host "Signing in the '$Name' account. A browser window opens."
    Write-Host 'If the browser is already signed in to your main Claude account, switch accounts there first'
    Write-Host '(or copy the link into a private window) so you sign in with the OTHER account.'
    Write-Host ''
    $env:CLAUDE_CONFIG_DIR = $dir
    $loginArgs = @('auth', 'login')
    if ($Email) { $loginArgs += @('--email', $Email) }
    & $claude @loginArgs
    Remove-Item Env:CLAUDE_CONFIG_DIR
    if (-not (Test-Path $credentials)) { throw "Sign-in didn't finish, so nothing was saved. Run the script again." }
}

$mainId = Read-AccountId (Join-Path $env:USERPROFILE '.claude')
$newId = Read-AccountId $dir
$newEmail = Read-Email $dir $null
if ($newId -and $newId -eq $mainId) {
    Write-Warning "This is the same Claude account as your main login ($newEmail)."
    Write-Warning "Run again with -Relogin and pick the other account in the browser."
}

# claude-<name> launcher next to claude.exe (already on PATH)
Set-Content -Path $launcher -Encoding ASCII -Value "@echo off`r`nset `"CLAUDE_CONFIG_DIR=$dir`"`r`n`"$claude`" %*"

Update-WidgetDirs { param($dirs) if ($dirs -notcontains $dir) { $dirs + $dir } else { $dirs } }

Write-Host ''
Write-Host "Done. '$Name' is signed in as $(if ($newEmail) { $newEmail } else { 'a separate account' })."
Write-Host "  Terminal : claude-$Name   (your main account stays on: claude)"
Write-Host '  Widget   : shows both accounts now'
Write-Host "  T3 Code  : add another Claude provider instance and set its home path to $dir"
Write-Host '             (name it, e.g. "Claude work"; the widget then uses that name too)'
Write-Host "  Note     : $dir has its own settings, plugins and history; copy settings.json from ~/.claude if you want the same setup."
