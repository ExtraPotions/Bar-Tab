<img src="assets/icon.svg" width="64" height="64" alt="">

# Bar Tab

AI usage limits right on the Windows 11 taskbar. Each enabled provider sits left of the notification area (or beside [Juice Bar](https://github.com/ExtraPotions/Juice-Bar) if installed), with a colour-coded level: green, amber at 50% remaining and below, red at 20% remaining and below.

- **Hover** a provider on the taskbar to see every separate limit and reset time.
- **Click** to open the flyout panel with separate bars for each window (five-hour, weekly, per-model), reset times, countdowns, and banked reset credits.
- **Drag** tiles on the taskbar or use the **Providers** tab in Settings to reorder.
- **Right-click** for quick actions, display style, monitor selection, optional system tray icon, and Start with Windows.

## Providers

Bar Tab asks official CLIs for a read-only usage report that starts no chat and uses no tokens, reads local sessions read-only, and optionally accepts DPAPI-encrypted API keys for key-based providers:

- **Claude** (`claude -p` stream-json `get_usage`, including banked resets)
- **Codex** (`codex app-server` `account/rateLimits/read`, multi-account `CODEX_HOME`, and optional banked-reset redemption via `account/rateLimitResetCredit/consume`)
- **Cursor** (read-only `%APPDATA%\Cursor\User\globalStorage\state.vscdb` + `api2.cursor.sh`)
- **Antigravity** (`agy usage --json` / `agy -p "/usage"`)
- **T3 Code** (optional toggle in Settings to read from a local T3 Code server, including Grok Build and T3-scoped accounts)
- **GitHub Copilot** (`gh api copilot_internal/user`)
- **Gemini CLI** (read-only `~/.gemini/oauth_creds.json` + `retrieveUserQuota`)
- **Kiro** (`kiro-cli chat --no-interactive "/usage"`)
- **Amp** (`amp usage` CLI or API key)
- **Ollama**, **OpenRouter**, **Z.ai** (including banked resets), and **OpenCode** (optional DPAPI-encrypted API keys stored in `%APPDATA%\BarTab\keys.dat`)

Turned-off providers are never run or read, and turning one off drops its in-memory readings immediately. When a check fails, Bar Tab keeps the last valid reading marked out of date with the reason instead of showing 0%.

## Settings

Open Settings from the gear button in the flyout (`Ctrl+,`):

- **General:** Left or Used display, Short or Detailed countdowns, banked resets, allow using banked resets, Style (Ring, Number, Percentage, Bar), Layout (Side by side, Stacked), Taskbar strip toggle, optional System tray icon toggle, Start with Windows, daily GitHub update check, T3 Code source, and multi-account Codex. The flyout follows Windows' Dark/Light theme, Transparency effects (Windows 11 Acrylic), and accent color automatically.
- **Providers:** reorder cards, turn each provider on or off, set DPAPI-encrypted API keys for key-based providers, and pick a specific taskbar bucket per provider (or leave on **Auto** for the tightest limit). Also reachable under **Taskbar bucket** in the right-click menu.
- **Alerts:** optional background refresh (5, 10, 15, or 30 min) with Fluent alert banners near a chosen threshold, at 100%, on reset, and optional **Auto-use reset at 100%** for banked resets. Pauses automatically while the PC is locked or displays are off.

## Requirements

- Windows 11 x64

Bar Tab is a single native exe; nothing else needs to be installed.

## Build

Needs the .NET 10 SDK and Visual Studio's "Desktop development with C++" workload (for the Native AOT linker).

```
dotnet publish -c Release -o publish
```

The exe lands in `publish\BarTab.exe`.

## Command line

| Command | Result |
| --- | --- |
| `BarTab.exe --list` | Print live provider usage limits, taskbars, and current settings |
| `BarTab.exe --list --t3` | Print live usage limits with the local T3 Code source enabled |
| `BarTab.exe --startup on\|off` | Turn Start with Windows on or off |
| `BarTab.exe --render <file.png>` | Export a preview sheet of the taskbar strip, flyout, and settings |

## Privacy

Usage readings stay in memory only and are never written to disk. Only your preferences are saved in `%APPDATA%\BarTab\settings.json`. There is no telemetry and no Bar Tab server.

## License

[MIT](LICENSE)
