<div align="center">

<img src="docs/icon.png" width="84" alt="" />

# Larp Meter

**A tiny Windows desktop widget that shows how much of your Claude, Codex and Antigravity limits is left,<br>
how fast you're burning tokens, and what you've shipped on GitHub.**

<br>

<img src="https://skillicons.dev/icons?i=cs,dotnet,windows,powershell,github" alt="C#, .NET, Windows, PowerShell, GitHub" />

<br><br>

<img src="https://img.shields.io/badge/tracks-claude-D97757?style=for-the-badge&logo=claude&logoColor=white" alt="Tracks Claude" />
<img src="https://img.shields.io/badge/tracks-codex-C4C0AA?style=for-the-badge" alt="Tracks Codex" />
<img src="https://img.shields.io/badge/tracks-antigravity-7A8AFF?style=for-the-badge&logo=googlegemini&logoColor=white" alt="Tracks Antigravity" />
<img src="https://img.shields.io/badge/reads-github-2EA043?style=for-the-badge&logo=github&logoColor=white" alt="Reads GitHub" />
<br>
<img src="https://img.shields.io/badge/built_with-C%23_%2F_.NET_4.8-512BD4?style=for-the-badge&logo=dotnet&logoColor=white" alt="Built with C# and .NET 4.8" />
<img src="https://img.shields.io/badge/runs_on-windows_10_%2F_11-0078D4?style=for-the-badge" alt="Runs on Windows 10 and 11" />
<img src="https://img.shields.io/badge/idle_ram-~10_MB-3A3A3A?style=for-the-badge" alt="About 10 MB of RAM when idle" />

<br><br>

<a href="https://github.com/cersuna/larp-meter/releases/latest"><img src="https://img.shields.io/badge/download-LarpMeterSetup.exe-2EA043?style=for-the-badge&logo=github&logoColor=white" alt="Download LarpMeterSetup.exe" /></a>

<br><br>

<img src="docs/hero.png" alt="The Limits and Tokens windows on a desktop" width="100%" />

</div>

---

## ✨ What it does

Running out of Claude or Codex in the middle of a task is annoying, and checking four usage pages to avoid it is
worse. **Larp Meter** keeps every limit on your desktop, in three small windows you can put anywhere:

- 📊 **Every limit, every account.** Session and weekly limits for each Claude, Codex and Antigravity account
  signed in on the PC, with a countdown to each reset.
- 🎯 **Pace at a glance.** A tick on each bar marks where you'd be at an even pace, so you see early whether
  you'll run out before the reset.
- 📈 **Live token graph.** A stock-style tokens-per-minute line for each Claude and Codex account, updated every
  5 seconds, with the change from the period before (▲ / ▼).
- 🟩 **GitHub activity.** Your contribution calendar, streak and latest commits.
- 👥 **Several Claude accounts.** Side by side, without logging out and back in.
- 🪶 **Featherweight.** About 10 MB of RAM, no browser engine, starts with Windows if you like.
- 🔒 **Private.** Your logins never leave the PC except in requests to each provider's own API.

## 🪟 Three windows

|    | Window     | Shows                                                       | Updates                         |
| -- | ---------- | ----------------------------------------------------------- | ------------------------------- |
| 📊 | **Limits** | % left of every limit, reset countdowns, even-pace ticks    | every minute (configurable)     |
| 📈 | **Tokens** | tokens per minute over 1h / 6h / 24h, total and change      | every 5 seconds, from local logs |
| 🟩 | **GitHub** | contribution calendar, streak, three latest commits         | every 10 minutes, via `gh`      |

Open or close any of them with **Limits · Tokens · GitHub** in a window's footer (underlined = open) or
right-click → **Windows**. Drag each one anywhere: they snap to the screen edges and to each other with an even
gap, and remember their spots.

<div align="center">
<img src="docs/github.png" alt="The GitHub window" width="430" />
</div>

### Reading a limit bar

| You see       | It means                                                                       |
| ------------- | ------------------------------------------------------------------------------ |
| Solid part    | what's **left**                                                                |
| Hatched part  | what's used                                                                    |
| Tick mark     | where you'd be at an **even pace**. Solid ending left of it = using it faster  |
| `↻ 2h 13m`    | time until that limit resets                                                   |
| Amber / red % | less than 25% / 10% left                                                       |

Hover any row, header or point on a graph for the exact numbers.

## 📦 Install

1. Download **LarpMeterSetup.exe** from [Releases](https://github.com/cersuna/larp-meter/releases/latest).
2. Run it. It installs for your user only (no admin rights) and can start with Windows.

> [!NOTE]
> The installer isn't code-signed, so SmartScreen may warn you the first time: choose **More info → Run anyway**.

It needs nothing else on Windows 10 or 11 (the .NET Framework 4.8 it uses is built in). For the GitHub window,
install the [GitHub CLI](https://cli.github.com) and run `gh auth login` once; the widget never sees your token.

- **Update:** run a newer `LarpMeterSetup.exe`. Your settings, window spots and startup choice are kept.
  It also replaces **Usage Widget**, the app's name before 1.4, and brings its settings along.
- **Remove:** Windows Settings → Apps → Larp Meter.
- **Unattended:** `LarpMeterSetup.exe /silent` (optional `/nostart`, `/noautostart`).

## 🔌 Where the numbers come from

Accounts are found automatically, the same ones T3 Code's **Usage → Limits** page shows:

| Provider        | Accounts found in                                              | Limits read from                                                      |
| --------------- | -------------------------------------------------------------- | --------------------------------------------------------------------- |
| **Claude**      | `~/.claude`, `CLAUDE_CONFIG_DIR`, Claude instances in T3 Code  | `api.anthropic.com/api/oauth/usage` with the Claude Code login        |
| **Codex**       | `~/.codex`, `CODEX_HOME`, Codex instances in T3 Code           | `chatgpt.com/backend-api/wham/usage` with the Codex CLI login         |
| **Antigravity** | every Antigravity instance in T3 Code                          | Google Cloud Code `retrieveUserQuotaSummary` with T3's Google login   |

The token graph reads the session logs Claude Code and Codex write on this PC (`<config dir>\projects` and
`<codex home>\sessions`): input, output and cached tokens, with each request counted once. Opening the graph reads
the last 24 hours once (about a second), then only new lines. Use from other PCs isn't included, and Antigravity
keeps no local log, so it appears only in the Limits window.

## 👥 Several Claude accounts

Each Claude Code login lives in its own config folder, so two accounts can stay signed in side by side:

```powershell
powershell -ExecutionPolicy Bypass -File add-claude-account.ps1 -Name work            # opens the browser once
powershell -ExecutionPolicy Bypass -File add-claude-account.ps1 -Name work -Email me@company.com
```

This signs the second account into `~/.claude-work`, creates a `claude-work` command (plain `claude` keeps your
main account) and adds the account to the widget. If the browser is already signed in to your main account,
switch accounts there (or use a private window); the script warns you if you sign in with the same account twice.

To use it in **T3 Code**, add another Claude provider instance with its home path set to `~/.claude-work`; a name
you give it there replaces the email in the widget. `-Relogin` signs the account in again, and `-Remove` signs it
out and removes the command and the widget entry.

## 🖱️ Everyday use

- **Drag** a window to move it. **Click** a commit to open it on GitHub.
- **Right-click** any window (or the tray icon) for Refresh now, Windows, Position (*on desktop* / normal /
  always on top), Size, Opacity, Check every, Accounts (show or hide each), Start with Windows and Exit.
- **Click the tray icon** to bring the windows up when others cover them; hover it for a one-line summary.
- *On desktop* keeps the windows under everything else and visible on Show desktop (Win+D), like gadgets.

<details>
<summary><b>🔒 Logins and privacy</b></summary>
<br>

- Tokens never leave your PC except in requests to each provider's own API, exactly as the official apps send them.
- The widget never writes Claude or Codex logins itself, so it can't sign either tool out.
- Codex: if a token expires while you aren't using Codex, the widget marks it *stale* until Codex next runs.
- Claude: if an account's token has expired (typically a second account you haven't used for a while), the widget
  asks Claude Code itself for that account's usage. Claude Code renews the token with its own locking, and no
  prompt or model request is sent. It takes 1–2 seconds, briefly uses about 250 MB, and happens at most every
  10 minutes per account, only while the token is expired.
- When two folders hold the same Claude account (for example a copied backup), only the most recently used one is
  shown and ever renewed, so a stale copy can never invalidate your live login.
- Antigravity's Google access token is refreshed in memory. Google refresh tokens don't rotate, so this is safe for T3.
- GitHub is read through the `gh` CLI; the widget never handles your GitHub token.

</details>

<details>
<summary><b>⚡ Resource use</b></summary>
<br>

Self-painted windows, no browser engine. It idles at about 10 MB of RAM and wakes every 15 seconds to update
countdowns, and once a minute (configurable) to check the accounts. Failed checks back off from 15 seconds up to
10 minutes, and rate-limit replies are respected. The token graph and GitHub window do no work while closed.

</details>

<details>
<summary><b>⚙️ Settings file</b></summary>
<br>

`%APPDATA%\LarpMeter\settings.ini` (right-click → Edit settings file, then Reload settings):

```ini
mode=desktop          # desktop | normal | top
opacity=100
scale=1               # on top of Windows display scaling
refresh_seconds=60
sections=limits       # open windows, any of: limits,tokens,github
token_range=60        # token graph range in minutes: 60 | 360 | 1440
limits_x=1586         # each window's position (tokens_x/_y, github_x/_y); set when you drag it
limits_y=24
tray_icon=1
claude_dirs=          # extra Claude config dirs, separated by ';'
codex_dirs=           # extra Codex homes, separated by ';'
t3_dir=               # T3 Code data folder if it isn't ~/.t3
hidden_accounts=
```

</details>

<details>
<summary><b>🛠️ Build from source</b></summary>
<br>

```powershell
powershell -ExecutionPolicy Bypass -File install.ps1                  # build the installer and run it
powershell -ExecutionPolicy Bypass -File install.ps1 -BuildOnly       # only build dist\LarpMeterSetup.exe
powershell -ExecutionPolicy Bypass -File tools\make-screenshots.ps1   # redraw the pictures in docs\ (demo data)
powershell -ExecutionPolicy Bypass -File tools\make-icon.ps1          # only if you change the icon
```

Building needs the .NET SDK. The version number is in `Directory.Build.props`. To publish a new version:
`gh release create v1.4.0 dist\LarpMeterSetup.exe`.

| File                 | What's in it                                                       |
| -------------------- | ------------------------------------------------------------------ |
| `src/Sources.cs`     | account discovery and the three providers                          |
| `src/UsageService.cs`| polling and backoff                                                |
| `src/TokenFeed.cs`   | token use from the session logs                                    |
| `src/GitHubFeed.cs`  | contributions and commits via `gh`                                 |
| `src/WidgetForm.cs`  | one window: drawing, placement, snapping and interaction           |
| `src/Program.cs`     | tray, menu, opening and closing the windows, app lifetime          |
| `setup/Setup.cs`     | installer and uninstaller (the widget is embedded in it)           |

</details>
