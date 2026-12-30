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

Bar Tab asks official CLIs for a read-only usage report that starts no chat and uses no tokens, and optionally uses API keys you enter:

- **Claude** (`claude -p` stream-json `get_usage`, including banked resets)
- **Codex** (`codex app-server` `account/rateLimits/read`, multi-account `CODEX_HOME`, and optional banked-reset redemption via `account/rateLimitResetCredit/consume`)
- **Antigravity** (`agy usage --json` / `agy -p "/usage"`)
- **T3 Code** (optional toggle in Settings to read from a local T3 Code server, including Cursor, Grok Build and T3-scoped accounts)
- **GitHub Copilot** (opt-in, `gh api copilot_internal/user`)
- **Kiro** (opt-in, `kiro-cli chat --no-interactive "/usage"`)
- **Amp** (opt-in, `amp usage` CLI or API key)
- **Ollama**, **OpenRouter**, **Z.ai** (including banked resets), and **OpenCode** (opt-in, DPAPI-encrypted API keys)

Bar Tab does not read Cursor or Gemini CLI itself, because their terms do not let other apps use their logins.

Turned-off providers are never run or read, and turning one off drops its in-memory readings immediately. When a check fails, Bar Tab keeps the last valid reading marked out of date with the reason instead of showing 0%.

## Settings

Open Settings from the gear button in the flyout (`Ctrl+,`):

- **General:** Left or Used display, Short or Detailed countdowns, banked resets, allow using banked resets, Style (`Ring`, `Number`, `Percentage`, `Bar`), Layout (`Side by side`, `Stacked`), Taskbar strip toggle, optional System tray icon toggle, Start with Windows, daily GitHub update check (the flyout's **Update** button installs a newer release in place), T3 Code source, multi-account Codex, and **Copy diagnostics**, which copies each provider's status, plan, failures and limits to the clipboard for a bug report, with accounts numbered instead of named. The flyout follows Windows' Dark/Light theme, Transparency effects (Windows 11 Acrylic), and accent color automatically.
- **Providers:** reorder cards, turn each provider on or off, set DPAPI-encrypted API keys for key-based providers, and pick a specific taskbar bucket per provider (or leave on **Auto** for the tightest limit, or the one on pace to run out first when the tightest still has 10% or more left). Also reachable under **Taskbar bucket** in the right-click menu.
- **Alerts:** optional background refresh (5, 10, 15, or 30 min) with Fluent alert banners near a chosen threshold, at 100%, on reset, when a limit goes on pace to run out before it resets, and optional **Auto-use reset at 100%** for banked resets. Pauses automatically while the PC is locked or displays are off.

## Requirements

- Windows 11 x64

Bar Tab is a single native exe of about 3.8 MB; nothing else needs to be installed.

## Install

1. Download `BarTab.exe` from the [latest release](https://github.com/ExtraPotions/Bar-Tab/releases/latest).
2. Put it in a permanent folder (for example `%LOCALAPPDATA%\Programs\BarTab`) and run it.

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

The flyout's **Update** button downloads `BarTab.exe` only from this repository's GitHub releases, checks it against the SHA-256 digest GitHub publishes for that file, and only then swaps it in and restarts. If anything fails, the running copy stays as it is and the release page opens instead.

## Your data

Bar Tab has no server and collects no statistics. It never reads the logins of your CLIs.

**What leaves your PC**

| To | What | When |
| --- | --- | --- |
| The services of your CLIs | `claude`, `codex` and `agy`, and `gh`, `kiro-cli` and `amp` once you turn them on, fetch your usage with their own login | At start, when you open the flyout, and every 5 to 30 minutes if you turn on background refresh |
| Ollama, Amp, OpenRouter, Z.ai, OpenCode | The API key you entered for that service | The same, once you turn the provider on |
| GitHub | A request for the newest version number, and for the new `BarTab.exe` when you press **Update** | At the first start, then once a day until you turn off **Daily update check** |

Bar Tab's own requests also carry its name and version. With **T3 Code source** on, the T3 Code token goes only to the T3 Code server on your PC.

**What stays on your PC**, in `%APPDATA%\BarTab`

- `settings.json`: your preferences and the time of the last update check.
- `keys.dat`: your API keys, encrypted by Windows (DPAPI) for your Windows account. They are never logged. While Bar Tab runs, a key it has used can stay in its memory.
- `bartab.log`: when and why Bar Tab closed, including Windows shutdown and sign-out, plus updates and errors. An error can contain a file path with your Windows user name. The log starts over at 256 KB.

Usage readings stay in memory and are never written to disk. **Copy diagnostics** puts its report on the clipboard only, without API keys, tokens or account names.

**To remove everything**, turn off **Start with Windows**, quit Bar Tab, then delete `BarTab.exe` and `%APPDATA%\BarTab`.

## License

[MIT](LICENSE)
