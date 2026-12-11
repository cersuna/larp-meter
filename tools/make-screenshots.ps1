# Renders the README pictures in docs\ from the real widget windows, filled with made-up demo data
# (no accounts, logs, settings or network are touched). Build first: dotnet build -c Release
#   powershell -ExecutionPolicy Bypass -File tools\make-screenshots.ps1
param([float]$Scale = 1.5)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
$root = Split-Path $PSScriptRoot
$exe = Join-Path $root 'bin\Release\net48\UsageWidget.exe'
if (-not (Test-Path $exe)) { throw "Build first: dotnet build -c Release" }
$docs = Join-Path $root 'docs'; New-Item -ItemType Directory -Force $docs | Out-Null
$work = Join-Path $env:TEMP 'UsageWidget-screenshots'; Remove-Item -Recurse -Force $work -EA SilentlyContinue; New-Item -ItemType Directory $work | Out-Null

$asm = [Reflection.Assembly]::LoadFrom($exe)
function T($n) { $asm.GetType("UsageWidget.$n", $true) }
$NP = [Reflection.BindingFlags]'NonPublic,Public,Instance'; $SP = [Reflection.BindingFlags]'NonPublic,Public,Static'

$settingsT = T 'Settings'; $sectionsT = T 'Sections'
$folder = $settingsT.GetField('Folder', $SP); [void]$folder.GetValue($null); $folder.SetValue($null, $work) # never the real settings
$settings = $settingsT.GetMethod('Load').Invoke($null, @())
$settingsT.GetField('Scale').SetValue($settings, $Scale)
$settingsT.GetField('Show').SetValue($settings, [Enum]::ToObject($sectionsT, 7))
$settingsT.GetField('TokenRange').SetValue($settings, 60)

$now = [DateTime]::UtcNow
$svcT = T 'UsageService'; $service = [Activator]::CreateInstance($svcT, [object[]]@($settings))
$accounts = $svcT.GetField('Accounts').GetValue($service)
$winT = T 'LimitWindow'; $accT = T 'AccountState'
function Window($label, $full, $used, $resetMinutes, $length, $order) {
  $w = [Activator]::CreateInstance($winT)
  $w.Label = $label; $w.FullLabel = $full; $w.UsedPercent = $used; $w.Order = $order
  if ($resetMinutes) { $w.ResetsAt = $now.AddMinutes($resetMinutes); $w.WindowMinutes = $length }
  $w
}
function Account($source, $name, $plan, $windows) {
  $a = [Activator]::CreateInstance($accT)
  $a.Source = $source; $a.Name = $name; $a.Plan = $plan; $a.UpdatedAt = $now; $a.NextDue = [DateTime]::MaxValue
  $list = [Activator]::CreateInstance([Collections.Generic.List``1].MakeGenericType($winT))
  foreach ($w in $windows) { $list.Add($w) }
  $a.Windows = $list
  $accounts.Add($a); $a
}
$claude1 = [Activator]::CreateInstance((T 'ClaudeSource'), [object[]]@('C:\demo\.claude'))
$claude2 = [Activator]::CreateInstance((T 'ClaudeSource'), [object[]]@('C:\demo\.claude-work'))
$codex = [Activator]::CreateInstance((T 'CodexSource'), [object[]]@('C:\demo\.codex'))
$ag = [Activator]::CreateInstance((T 'AntigravitySource'), [object[]]@('C:\demo\antigravity', 'demo', $null))
$a1 = Account $claude1 'personal' 'Max 5x' @(
  (Window 'Session' 'Current session (5 hours)' 38 134 300 0),
  (Window 'Weekly' 'Weekly, all models' 47 (3 * 1440 + 310) 10080 1),
  (Window 'Opus weekly' 'Weekly, Opus' 21 (3 * 1440 + 310) 10080 2))
$a2 = Account $claude2 'work' 'Pro' @(
  (Window 'Session' 'Current session (5 hours)' 82 48 300 0),
  (Window 'Weekly' 'Weekly, all models' 64 (5 * 1440 + 125) 10080 1))
$a3 = Account $codex $null 'Plus' @(
  (Window 'Session' '5-hour limit' 26 222 300 0),
  (Window 'Weekly' 'Weekly limit' 58 (6 * 1440 + 70) 10080 1))
$a4 = Account $ag $null $null @(
  (Window 'Gemini 5h' 'Gemini Pro, 5 hours' 8 255 300 0),
  (Window 'Gemini weekly' 'Gemini Pro, weekly' 39 (2 * 1440 + 1380) 10080 1))
$svcT.GetProperty('Discovered').GetSetMethod($true).Invoke($service, @($true))

# Token history: a made-up, stock-like curve per account for the last two hours.
$feedT = T 'TokenFeed'; $feed = [Activator]::CreateInstance($feedT, $true)
$feedT.GetMethod('SetAccounts').Invoke($feed, [object[]]@(,$svcT.GetProperty('Visible').GetValue($service))) | Out-Null
$tracks = $feedT.GetField('tracks', $NP).GetValue($feed)
$nowMinute = [long][Math]::Floor(($now - [DateTime]::new(1970, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)).TotalMinutes)
$rng = New-Object Random 7
$shapes = @{ $a1.Key = @(210000, 0.97, 62, 20); $a2.Key = @(80000, 0.95, 24, 12); $a3.Key = @(120000, 0.96, 85, 25) }
foreach ($key in $shapes.Keys) {
  $t = $tracks[$key]; $peak, $busy, $quietStart, $quietLen = $shapes[$key]
  $level = $peak * 0.5
  for ($m = $nowMinute - 119; $m -le $nowMinute; $m++) {
    $age = $nowMinute - $m
    $level = [Math]::Max($peak * 0.2, [Math]::Min($peak * 1.1, $level + ($rng.NextDouble() - 0.47) * $peak * 0.22))
    $quiet = ($age -ge $quietStart -and $age -lt $quietStart + $quietLen) -or $rng.NextDouble() -gt $busy
    $value = if ($quiet) { 0 } else { [long]($level * (0.8 + 0.4 * $rng.NextDouble()) * (0.45 + 0.55 * (1 - $age / 120.0))) }
    $i = [int]($m % 1440); $t.Minute[$i] = $m; $t.Tokens[$i] = [long]$value
  }
  $t.GetType().GetField('Ready').SetValue($t, $true)
}

# GitHub: a year of made-up contributions and three commits.
$ghT = T 'GitHubFeed'; $github = [Activator]::CreateInstance($ghT, $true)
$dayT = T 'GitHubDay'; $commitT = T 'GitHubCommit'
$weekListT = [Collections.Generic.List``1].MakeGenericType($dayT)
$weeks = [Activator]::CreateInstance([Collections.Generic.List``1].MakeGenericType($weekListT))
$today = [DateTime]::Today; $start = $today.AddDays(-7 * 52 - [int]$today.DayOfWeek); $total = 0
for ($d = $start; $d -le $today; $d = $d.AddDays(1)) {
  if ($d.DayOfWeek -eq 'Sunday' -or $weeks.Count -eq 0) { $weeks.Add([Activator]::CreateInstance($weekListT)) }
  $recent = 1 - ($today - $d).TotalDays / 380
  $weekend = $d.DayOfWeek -eq 'Saturday' -or $d.DayOfWeek -eq 'Sunday'
  $chance = 0.12 + 0.6 * $recent - $(if ($weekend) { 0.15 } else { 0 })
  $count = if ($rng.NextDouble() -lt $chance) { 1 + [int]([Math]::Pow($rng.NextDouble(), 2.4) * 12 * (0.3 + $recent)) } else { 0 }
  if ($d -eq $today) { $count = 6 }
  $day = [Activator]::CreateInstance($dayT); $day.Date = $d; $day.Count = $count
  $day.Level = if ($count -eq 0) { 0 } elseif ($count -le 2) { 1 } elseif ($count -le 5) { 2 } elseif ($count -le 8) { 3 } else { 4 }
  $weeks[$weeks.Count - 1].Add($day); $total += $count
}
$ghT.GetField('Weeks').SetValue($github, $weeks)
$ghT.GetField('Total').SetValue($github, $total)
$ghT.GetField('Login').SetValue($github, 'you')
$ghT.GetField('UpdatedAt').SetValue($github, [Nullable[DateTime]]$now)
$commits = $ghT.GetField('Commits').GetValue($github)
foreach ($c in @(@('larp-meter', 'Separate windows for limits, tokens and GitHub', 14), @('dotfiles', 'Add Claude and Codex aliases', 95), @('blog', 'Draft: what I learned shipping a tiny widget', 260))) {
  $x = [Activator]::CreateInstance($commitT); $x.Repo = $c[0]; $x.Message = $c[1]; $x.When = $now.AddMinutes(-$c[2]); $commits.Add($x)
}

# Render each window offscreen.
$formT = T 'WidgetForm'; $ctor = $formT.GetConstructors($NP)[0]
foreach ($name in 'Limits', 'Tokens', 'GitHub') {
  $sec = [Enum]::Parse($sectionsT, $name)
  # A saved spot on screen means the window never looks for room beside others (it's never shown anyway).
  [void]$settingsT.GetMethod('SetPosition').Invoke($settings, [object[]]@($sec, [Drawing.Point]::new(100, 100)))
  $form = $ctor.Invoke(@($sec, $service, $settings, $feed, $github, $null, [Drawing.SystemIcons]::Application, $null, $null, $null))
  $null = $form.Handle
  $formT.GetMethod('Relayout').Invoke($form, @()) | Out-Null
  $bmp = New-Object Drawing.Bitmap $form.ClientSize.Width, $form.ClientSize.Height
  $form.DrawToBitmap($bmp, (New-Object Drawing.Rectangle 0, 0, $bmp.Width, $bmp.Height))
  $bmp.Save((Join-Path $work ($name.ToLower() + '.png'))); $bmp.Dispose()
  $form.Dispose()
}

# ---- framing: a soft desktop backdrop, rounded corners, border and drop shadow ----
function Rounded([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
  $p = New-Object Drawing.Drawing2D.GraphicsPath; $d = 2 * $r
  $p.AddArc($x, $y, $d, $d, 180, 90); $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
  $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90); $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90); $p.CloseFigure(); $p
}
function Compose([string[]]$names, [string]$out, [int]$pad = 56, [int]$gap = 32) {
  $imgs = $names | % { [Drawing.Image]::FromFile((Join-Path $work "$_.png")) }
  $w = 2 * $pad + ($imgs | Measure-Object Width -Sum).Sum + $gap * ($imgs.Count - 1)
  $h = 2 * $pad + ($imgs | Measure-Object Height -Maximum).Maximum
  $bmp = New-Object Drawing.Bitmap $w, $h, ([Drawing.Imaging.PixelFormat]::Format32bppArgb)
  $g = [Drawing.Graphics]::FromImage($bmp)
  $g.SmoothingMode = 'AntiAlias'; $g.InterpolationMode = 'HighQualityBicubic'; $g.PixelOffsetMode = 'HighQuality'; $g.Clear([Drawing.Color]::Transparent)
  $back = Rounded 0 0 $w $h 26
  $grad = New-Object Drawing.Drawing2D.LinearGradientBrush (New-Object Drawing.Rectangle 0, 0, $w, $h), ([Drawing.Color]::FromArgb(36, 40, 58)), ([Drawing.Color]::FromArgb(15, 16, 22)), 35
  $g.FillPath($grad, $back)
  foreach ($glow in @(@(0.08, 0.05, 217, 119, 87), @(0.95, 1.0, 122, 138, 255))) { # warm top left, cool bottom right
    $cx = $w * $glow[0]; $cy = $h * $glow[1]; $rad = [Math]::Max($w, $h) * 0.55
    $gp = New-Object Drawing.Drawing2D.GraphicsPath; $gp.AddEllipse($cx - $rad, $cy - $rad, 2 * $rad, 2 * $rad)
    $pb = New-Object Drawing.Drawing2D.PathGradientBrush $gp
    $pb.CenterColor = [Drawing.Color]::FromArgb(46, $glow[2], $glow[3], $glow[4]); $pb.SurroundColors = @([Drawing.Color]::FromArgb(0, $glow[2], $glow[3], $glow[4]))
    $g.SetClip($back); $g.FillPath($pb, $gp); $g.ResetClip()
  }
  $x = $pad
  foreach ($img in $imgs) {
    $r = 12
    for ($k = 18; $k -ge 1; $k--) { # soft shadow
      $sp = Rounded ($x - $k) ($pad - $k + 10) ($img.Width + 2 * $k) ($img.Height + 2 * $k) ($r + $k)
      $g.FillPath((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb([int](5 + (18 - $k) * 0.9), 0, 0, 0))), $sp)
    }
    $frame = Rounded $x $pad $img.Width $img.Height $r
    $g.SetClip($frame); $g.DrawImage($img, $x, $pad, $img.Width, $img.Height); $g.ResetClip()
    $g.DrawPath((New-Object Drawing.Pen ([Drawing.Color]::FromArgb(70, 68, 63)), 1.5), $frame)
    $x += $img.Width + $gap
  }
  $g.Dispose(); $imgs | % { $_.Dispose() }
  $bmp.Save($out, [Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose(); "$out (${w}x${h})"
}

# The app icon's 256 px frame (stored as PNG inside the .ico).
$ico = [IO.File]::ReadAllBytes((Join-Path $root 'assets\app.ico'))
for ($i = 0; $i -lt [BitConverter]::ToUInt16($ico, 4); $i++) {
  $entry = 6 + 16 * $i
  if ($ico[$entry] -ne 0) { continue } # width 0 means 256
  $size = [BitConverter]::ToInt32($ico, $entry + 8); $offset = [BitConverter]::ToInt32($ico, $entry + 12)
  $png = New-Object byte[] $size; [Array]::Copy($ico, $offset, $png, 0, $size)
  [IO.File]::WriteAllBytes((Join-Path $docs 'icon.png'), $png); "$(Join-Path $docs 'icon.png') (256x256)"
}

Compose @('limits', 'tokens') (Join-Path $docs 'hero.png')
Compose @('github') (Join-Path $docs 'github.png')
Remove-Item -Recurse -Force $work
