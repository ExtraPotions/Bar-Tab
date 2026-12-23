<img src="assets/icon.svg" width="64" height="64" alt="">

# Bar Tab

AI usage limits and reset timers, right on the Windows 11 taskbar. Each enabled provider sits left of the notification area (or beside [Juice Bar](https://github.com/ExtraPotions/Juice-Bar) if installed), with a brand icon and a colour-coded level: green, amber at 50% remaining and below, red at 20% remaining and below.

<img src="assets/taskbar.png" width="460" alt="Bar Tab on the Windows 11 taskbar, hovering Claude">

- **Hover** a provider on the taskbar to see every separate limit and reset time.
- **Click** to open the Windows 11 Acrylic flyout panel with separate bars for each window (five-hour, weekly, per-model), local reset times, countdowns, banked reset credits, and a **Runs out** time when a limit is on pace to run out before it resets.
- **Drag** tiles on the taskbar (side by side or across stacked rows) or use **Settings → Providers** to reorder.
- **Right-click** for quick actions, Style, Layout, per-provider Taskbar bucket, monitor selection, optional system tray icon, and Start with Windows.

## Flyout and settings

<img src="assets/flyout.png" width="340" alt="Bar Tab Acrylic usage flyout"> <img src="assets/settings.gif" width="340" alt="Bar Tab Settings tabs cycling General, Providers, and Alerts">

## Styles

<img src="assets/styles.gif" width="680" alt="Every Bar Tab style (Ring, Num, %, Bar) and layout (Side by side and Stacked), dark and light taskbar">

## Providers

Bar Tab asks official CLIs for a read-only usage report that starts no chat and uses no tokens, reads local sessions read-only, and optionally accepts DPAPI-encrypted API keys for key-based providers:

- **Claude** (`claude -p` stream-json `get_usage`, including banked resets)
- **Codex** (`codex app-server` `account/rateLimits/read`, multi-account `CODEX_HOME`, and optional banked-reset redemption via `account/rateLimitResetCredit/consume`)
- **Cursor** (read-only `%APPDATA%\Cursor\User\globalStorage\state.vscdb` + `api2.cursor.sh`)
- **Antigravity** (`agy usage --json` / `agy -p "/usage"`)
- **T3 Code** (optional toggle in Settings to read from a local T3 Code server, including Grok Build and T3-scoped accounts)
- **GitHub Copilot** (opt-in, `gh api copilot_internal/user`)
- **Gemini CLI** (opt-in, read-only `~/.gemini/oauth_creds.json` + `retrieveUserQuota`)
- **Kiro** (opt-in, `kiro-cli chat --no-interactive "/usage"`)
- **Amp** (opt-in, `amp usage` CLI or API key)
- **Ollama**, **OpenRouter**, **Z.ai** (including banked resets), and **OpenCode** (opt-in, DPAPI-encrypted API keys)

Turned-off providers are never run or read, and turning one off drops its in-memory readings immediately. When a check fails, Bar Tab keeps the last valid reading marked out of date with the reason instead of showing 0%.

## Settings

Open Settings from the gear button in the flyout (`Ctrl+,`):

- **General:** Left or Used display, Short or Detailed countdowns, banked resets, allow using banked resets, Style (`Ring`, `Number`, `Percentage`, `Bar`), Layout (`Side by side`, `Stacked`), Taskbar strip toggle, optional System tray icon toggle, Start with Windows, daily GitHub update check (the flyout's **Update** button installs a newer release in place), T3 Code source, multi-account Codex, and **Copy diagnostics**, which copies each provider's status, failures and limits to the clipboard for a bug report. The flyout follows Windows' Dark/Light theme, Transparency effects (Windows 11 Acrylic), and accent color automatically.
- **Providers:** reorder cards, turn each provider on or off, set DPAPI-encrypted API keys for key-based providers, and pick a specific taskbar bucket per provider (or leave on **Auto** for the tightest limit, or the one on pace to run out first when the tightest still has 10% or more left). Also reachable under **Taskbar bucket** in the right-click menu.
- **Alerts:** optional background refresh (5, 10, 15, or 30 min) with Fluent alert banners near a chosen threshold, at 100%, on reset, when a limit goes on pace to run out before it resets, and optional **Auto-use reset at 100%** for banked resets. Pauses automatically while the PC is locked or displays are off.

## Requirements

- Windows 11 x64

Bar Tab is a single native exe of about 3.7 MB; nothing else needs to be installed.

## Install

1. Download `BarTab.exe` from the [latest release](https://github.com/ExtraPotions/Bar-Tab/releases/latest).
2. Put it in a permanent folder (for example `%LOCALAPPDATA%\Programs\BarTab`) and run it.

Settings are saved in `%APPDATA%\BarTab\settings.json`.

## Build

Needs the .NET 10 SDK and Visual Studio's "Desktop development with C++" workload (for the Native AOT linker).

```
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/check.ps1
dotnet publish -c Release -o publish
```

The exe lands in `publish\BarTab.exe`.

## Command line

| Command | Result |
| --- | --- |
| `BarTab.exe --list` | Print live provider usage limits, taskbars, and current settings |
| `BarTab.exe --list --t3` | Print live usage limits with the local T3 Code source enabled |
| `BarTab.exe --startup on\|off` | Turn Start with Windows on or off |
| `BarTab.exe --render <file.png>` | Export a preview sheet of styles, layouts, flyouts, and settings |

## Verifying a download

Bar Tab is not code signed, so Windows SmartScreen may warn on first run. Every release is built by GitHub Actions from this repository and carries a signed build provenance attestation. To check that a download came from that build:

```
gh attestation verify BarTab.exe --repo ExtraPotions/Bar-Tab
```

## Privacy and credentials

- Usage readings, including the recent readings used to work out the pace of use, stay in memory only and are never written to disk.
- Only your preferences are saved in `%APPDATA%\BarTab\settings.json`.
- Optional API keys for key-based providers are encrypted per Windows user account with Windows DPAPI in `%APPDATA%\BarTab\keys.dat`, never logged, and wiped from memory after use.
- Cursor's local SQLite state is opened strictly read-only (`mode=ro`) and decrypted tokens are wiped from memory immediately after use.
- **Copy diagnostics** builds its report from memory and puts it only on the clipboard. It never includes API keys or tokens.
- Bar Tab sends no telemetry and runs no server of its own. The optional daily update check queries `api.github.com` with no tokens or user data and can be turned off in Settings.
- **Update** downloads `BarTab.exe` only from this repository's GitHub releases, checks it against the SHA-256 digest GitHub publishes for that file, and only then swaps it in and restarts. If anything fails, the running copy stays as it is and the release page opens instead.

## License

[MIT](LICENSE)
