# Usage Widget

A small Windows desktop widget that shows the plan limits of every AI account signed in on this PC.
It reads the same data T3 Code's **Usage → Limits** page shows:

| Provider | Accounts found automatically | Data source |
| --- | --- | --- |
| **Codex** | `~/.codex`, `CODEX_HOME`, Codex instances in T3 Code | `chatgpt.com/backend-api/wham/usage` with the Codex CLI login |
| **Claude** | `~/.claude`, `CLAUDE_CONFIG_DIR`, Claude instances in T3 Code | `api.anthropic.com/api/oauth/usage` with the Claude Code login |
| **Antigravity** | Every Antigravity instance in T3 Code | Google Cloud Code `retrieveUserQuotaSummary` with T3's Google login |

Each row shows how much of the limit is **left**. The solid part of the bar is what's left, the hatched part is
what's used, and the tick mark is the **even-pace point** (how much would be left now if usage were spread evenly
across the window). If the solid part ends left of the tick, you're using it faster than an even pace.
The right column counts down to the reset. Hover any row or header for details.

## Install

Download **UsageWidgetSetup.exe** from the repository's **Releases** page and run it. It installs for the current
user only (no admin), to `%LOCALAPPDATA%\Programs\UsageWidget`, and offers **Start with Windows**. It needs nothing
else: the .NET Framework 4.8 it runs on ships with Windows 10 and 11.

The installer isn't code-signed, so Windows SmartScreen may warn the first time: choose **More info → Run anyway**.

- **Update:** run a newer `UsageWidgetSetup.exe`. Your settings and startup choice are kept.
- **Remove:** Windows Settings → Apps → Usage Widget.
- **Unattended:** `UsageWidgetSetup.exe /silent` (optional `/nostart`, `/noautostart`).

## Several Claude accounts at once

Each Claude Code login lives in its own config folder, so two accounts can stay signed in side by side
instead of logging out and back in:

```powershell
powershell -ExecutionPolicy Bypass -File add-claude-account.ps1 -Name work            # opens the browser once
powershell -ExecutionPolicy Bypass -File add-claude-account.ps1 -Name work -Email me@company.com
```

This signs the second account into `~/.claude-work`, creates a `claude-work` command (plain `claude` keeps your
main account), and adds the account to the widget, which labels Claude accounts by email.
If the browser is already signed in to your main account, switch accounts there (or use a private window)
when it opens. The script warns you if you end up signing in with the same account twice.

To use it in **T3 Code**, add another Claude provider instance and set its home path to `~/.claude-work`.
If you give it a name there, the widget shows that name instead of the email.

`-Relogin` signs that account in again, and `-Remove` signs it out and removes the command and the widget entry.
The new folder has its own settings, plugins and history; copy `settings.json` from `~/.claude` if you want the same setup.

## Use

- **Drag** it anywhere; it snaps to screen edges and remembers its position.
- **Right-click** (widget or tray icon) for: Refresh now, Position (on desktop / normal / always on top),
  Size, Opacity, Check every, Accounts (show/hide each), Start with Windows, Show tray icon, Exit.
- **Click the tray icon** to bring the widget up when windows cover it. Hover the tray icon for a summary.
- *On desktop* mode keeps it under your windows and visible on Show desktop (Win+D), like a gadget.

## Resource use

One self-painted window, no browser engine. It idles at about 10 MB of RAM and wakes every 15 seconds to update
countdowns, and once a minute (configurable) to check the accounts. Failed checks back off from 15 seconds up to
10 minutes, and rate-limit replies are respected.

## Logins and privacy

- Tokens never leave your PC except in requests to each provider's own API, exactly as the official apps send them.
- The widget never writes Claude or Codex logins itself, so it can't sign either tool out.
- Codex: if a token expires while you aren't using Codex, the widget marks it *stale* until Codex next runs.
- Claude: if an account's token has expired (typically a second account you haven't used for a while), the widget
  asks Claude Code itself for that account's usage. Claude Code renews the token with its own locking, and no
  prompt or model request is sent. It takes 1–2 seconds, briefly uses about 250 MB, and happens at most every
  10 minutes per account, only while the token is expired. After that the cheap direct check takes over again.
- When two folders hold the same Claude account (for example a copied backup), only the most recently used one is
  shown and ever renewed, so a stale copy can never invalidate your live login.
- Antigravity's Google access token is refreshed in memory. Google refresh tokens don't rotate, so this is safe for T3.

## Settings

`%APPDATA%\UsageWidget\settings.ini` (right-click → Edit settings file, then Reload settings):

```ini
mode=desktop          # desktop | normal | top
opacity=100
scale=1               # on top of Windows display scaling
refresh_seconds=60
tray_icon=1
claude_dirs=          # extra Claude config dirs, separated by ';'
codex_dirs=           # extra Codex homes, separated by ';'
t3_dir=               # T3 Code data folder if it isn't ~/.t3
hidden_accounts=
```

## Build from source

```powershell
powershell -ExecutionPolicy Bypass -File install.ps1              # build the installer and run it
powershell -ExecutionPolicy Bypass -File install.ps1 -BuildOnly   # only build dist\UsageWidgetSetup.exe
powershell -ExecutionPolicy Bypass -File tools\make-icon.ps1      # only if you change the icon
```

Building needs the .NET SDK. The version number is in `Directory.Build.props`. To publish a new version:
`gh release create v1.0.1 dist\UsageWidgetSetup.exe`.

Code layout: `src/Sources.cs` (account discovery and the three providers), `src/UsageService.cs` (polling and
backoff), `src/WidgetForm.cs` (drawing and interaction), `src/Program.cs` (tray, menu and app lifetime),
`setup/Setup.cs` (installer and uninstaller; the widget is embedded in it).
