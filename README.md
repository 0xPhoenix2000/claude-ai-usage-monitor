# Claude AI Usage Monitor

See how much of your Claude plan is left, and when it resets, without opening Claude:

- **Tray app:** an icon in the Windows notification area showing the % left in your 5-hour limit,
  with a panel listing every limit (5-hour, weekly, per-model when your plan has them).
- **Widgets board widget:** the same numbers on the Windows 11 Widgets board (Win+W), in small, medium or large.

> **Unofficial.** This is a personal project, not made, endorsed or supported by Anthropic.
> It uses the usage endpoint that Claude Code itself uses (`https://api.anthropic.com/api/oauth/usage`),
> which is **not publicly documented** and may change or stop working at any time.

## How it works

Both apps read the login that Claude Code saves on your PC (`%USERPROFILE%\.claude\.credentials.json`),
**fresh each time and only in memory**, and send it **only to `api.anthropic.com`** to ask for your usage.
They never store or copy the token.

To stay well within Anthropic's rate limits, the two apps share one result in
`%USERPROFILE%\.claude-ai-usage\cache.json`:

- a fetch happens at most every **5 minutes** (once a minute when you click Refresh or open the board);
- after an HTTP **429** ("too many requests"), both apps wait **5, 10, 20, then 30 minutes** before trying again,
  and keep showing the last numbers with a "rate-limited, next try HH:mm" note.

You need to be signed in to Claude Code on the PC with a Claude subscription (Pro, Max, …).

## Tray app (`UsageWidget.cs`)

Built with the C# compiler that comes with Windows (.NET Framework 4.x), no SDK needed:

```powershell
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /target:winexe /r:System.Web.Extensions.dll "/out:Claude AI Usage.exe" UsageWidget.cs
```

Run `Claude AI Usage.exe`. Click the tray icon to show or hide the panel (drag it by its title);
right-click for **Refresh now**, **Start with Windows** and **Exit**.

## Widgets board widget (`BoardWidget/`)

A packaged COM server implementing the Windows App SDK's `IWidgetProvider`.

Requirements: Windows 11 on **ARM64** (change `win-arm64` / `arm64` in the project, manifest and
script for x64), the [.NET SDK 10](https://dotnet.microsoft.com/download), Windows App Runtime 1.8,
and **Developer Mode** on (Settings → System → For developers).

```powershell
powershell -ExecutionPolicy Bypass -File .\BoardWidget\deploy.ps1
```

This builds to `%USERPROFILE%\Apps\ClaudeAIUsageWidget` and registers it as a development package. Then press
**Win+W** → **+** → **Claude AI Usage** → **Pin**. Re-run the script after a code change: the widget is updated in place.
Run it from a normal PowerShell window (in a packaged terminal, writes to AppData are redirected).

| File | Purpose |
|---|---|
| `BoardWidget/Program.cs` | Entry point and COM class factory |
| `BoardWidget/WidgetProvider.cs` | `IWidgetProvider` implementation and Adaptive Card templates |
| `BoardWidget/UsageClient.cs` | Reads the Claude Code login and fetches usage |
| `BoardWidget/SharedCache.cs` | Result and back-off shared with the tray app |
| `BoardWidget/Package/AppxManifest.xml` | Package manifest (COM server + widget definition) |
| `BoardWidget/deploy.ps1` | Build, generate icons, register the package |
