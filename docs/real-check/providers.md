# Providers

**What it does:** every provider has a card in the flyout, a tile on the taskbar and a switch in Settings. Cursor and Grok Build exist only when T3 Code reports them.

**Ways in:** click a tile or the tray icon for the cards, then the gear and **Providers** for the switches.

**Try it** (`run` stands for `python docs/real-check/walk.py run <folder>`)

1. `run flyout wait:9 shot:cards click:330,23 click:178,71 shot:providers`
   - Cards: Claude, Codex, one more per further Codex account, Antigravity. A missing CLI is named on its card. No Cursor.
   - Providers: the same ones switched on, then GitHub Copilot, Ollama, Amp, Kiro, OpenRouter, Z.ai and OpenCode switched off. No Cursor and no Gemini CLI.
2. `run flyout wait:8 click:330,23 click:178,71 click:318,115 click:26,23 shot:cards`
   - The first provider was switched off, and its card is gone at once.
3. With T3 Code running: `run flyout click:330,23 click:326,455 click:26,23 wait:7 shot:cards click:330,23 click:178,71 shot:providers`
   - The accounts carry their T3 Code names, and Grok Build is among them.

**Stand-ins:** the unit tests write T3 Code's answers by hand. Last compared with the real T3 Code on 2026-12-30. It had no Cursor account of its own, so that card was only seen with a stand-in server (`T3CODE_HOME` and `T3_QUOTA_TOKEN_FILE` point the test copy at one).

**Traps**

- Claude's CLI needs a few seconds. Pictures taken earlier show "Refreshing".
- If T3 Code source is switched on while a CLI is still answering, that answer can replace T3 Code's until the next refresh.
- White edges in a picture after the panel grew come from the hidden desktop.
