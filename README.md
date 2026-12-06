# Claude AI Usage Monitor

A Windows 11 **Widgets board** widget (Win+W) showing how much of your Claude plan is left, and when it resets:
every limit (5-hour, weekly, per-model when your plan has them) with % left, a bar and the reset time.
Small, medium and large sizes, with a **Refresh** button.

> **Unofficial.** This is a personal project, not made, endorsed or supported by Anthropic.
> It uses the usage endpoint that Claude Code itself uses (`https://api.anthropic.com/api/oauth/usage`),
> which is **not publicly documented** and may change or stop working at any time.

## How it works

The widget reads the login that Claude Code saves on your PC (`%USERPROFILE%\.claude\.credentials.json`),
**fresh each time and only in memory**, and sends it **only to `api.anthropic.com`** to ask for your usage.
It never stores or copies the token.

To stay well within Anthropic's rate limits, the last result is saved in
`%USERPROFILE%\.claude-ai-usage\cache.json`, and:

- a fetch happens at most every **5 minutes** (once a minute when you click Refresh or open the board);
- after an HTTP **429** ("too many requests"), it waits **5, 10, 20, then 30 minutes** before trying again,
  and keeps showing the last numbers with a "rate-limited, next try HH:mm" note.

You need to be signed in to Claude Code on the PC with a Claude subscription (Pro, Max, …).

## Install

Requirements: Windows 11 on **ARM64** (change `win-arm64` / `arm64` in the project, manifest and
script for x64), the [.NET SDK 10](https://dotnet.microsoft.com/download), Windows App Runtime 1.8,
and **Developer Mode** on (Settings → System → For developers).

```powershell
powershell -ExecutionPolicy Bypass -File .\BoardWidget\deploy.ps1
```

This builds to `%USERPROFILE%\Apps\ClaudeAIUsageWidget` and registers it as a development package. Then press
**Win+W** → **+** → **Claude AI Usage** → **Pin**. Re-run the script after a code change: the widget is updated in place.
Run it from a normal PowerShell window (in a packaged terminal, writes to AppData are redirected).

## Files

| File | Purpose |
|---|---|
| `BoardWidget/Program.cs` | Entry point and COM class factory |
| `BoardWidget/WidgetProvider.cs` | `IWidgetProvider` implementation and Adaptive Card templates |
| `BoardWidget/UsageClient.cs` | Reads the Claude Code login and fetches usage |
| `BoardWidget/SharedCache.cs` | Saved result and back-off after HTTP 429 |
| `BoardWidget/Package/AppxManifest.xml` | Package manifest (COM server + widget definition) |
| `BoardWidget/deploy.ps1` | Build, generate icons, register the package |
