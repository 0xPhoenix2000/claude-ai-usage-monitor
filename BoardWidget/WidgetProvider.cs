using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Windows.Widgets;
using Microsoft.Windows.Widgets.Providers;

namespace ClaudeAIUsageWidget;

[ComVisible(true)]
[ComDefaultInterface(typeof(IWidgetProvider))]
[Guid("7F3A2C91-5B4E-4D8A-9C61-2E8B0F4A7D35")] // must match the CLSID in AppxManifest.xml
public sealed class WidgetProvider : IWidgetProvider
{
    static readonly object Gate = new();
    static readonly Dictionary<string, WidgetSize> Widgets = new(); // widget id -> size
    static Timer? refreshTimer;
    static UsageSnapshot? last;
    static string? lastError;
    static string? rateNote;
    static int refreshing;

    // Expired login: no request is sent until Claude Code has rewritten its login file.
    static bool loginExpired;
    static DateTime expiredFileStamp;
    static FileSystemWatcher? credWatcher;
    const string ExpiredMessage =
        "Claude login expired. Click Renew login, let Claude Code start, then close it.";

    public WidgetProvider()
    {
        // After a restart, pick up widgets the board already has pinned.
        foreach (var info in WidgetManager.GetDefault().GetWidgetInfos())
            lock (Gate) Widgets[info.WidgetContext.Id] = info.WidgetContext.Size;

        lock (Gate)
        {
            // Checks every minute; fetches only when the shared result is old enough.
            refreshTimer ??= new Timer(_ => _ = RefreshAsync(false), null, TimeSpan.Zero, TimeSpan.FromMinutes(1));
            if (credWatcher == null) WatchCredentials();
        }
    }

    // Refresh as soon as Claude Code rewrites its login file (e.g. after renewing it).
    static void WatchCredentials()
    {
        try
        {
            credWatcher = new FileSystemWatcher(UsageClient.CredentialsFolder, UsageClient.CredentialsFileName)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime,
            };
            FileSystemEventHandler onChange = (s, e) =>
            {
                if (!loginExpired) return;
                Log.Write("login file changed, retrying");
                // Let Claude Code finish writing the file first.
                Task.Delay(TimeSpan.FromSeconds(2)).ContinueWith(_ => RefreshAsync(true));
            };
            credWatcher.Changed += onChange;
            credWatcher.Created += onChange;
            credWatcher.Renamed += (s, e) => onChange(s, e);
            credWatcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) { Log.Write("can't watch the login file: " + ex.Message); }
    }

    // Opens Claude Code in a terminal; starting it renews an expired login.
    static void OpenClaudeCode()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var exe = Path.Combine(home, ".local", "bin", "claude.exe");
        if (!File.Exists(exe)) exe = "claude"; // installed elsewhere, found on PATH
        try
        {
            Process.Start(new ProcessStartInfo("wt.exe", $"--title \"Renew Claude login\" \"{exe}\"")
            { UseShellExecute = true, WorkingDirectory = home });
        }
        catch
        {
            // No Windows Terminal: use a plain PowerShell window.
            Process.Start(new ProcessStartInfo("powershell.exe", $"-NoExit -Command \"& '{exe}'\"")
            { UseShellExecute = true, WorkingDirectory = home });
        }
        Log.Write("opened Claude Code to renew the login");
    }

    public void CreateWidget(WidgetContext ctx)
    {
        Log.Write("CreateWidget " + ctx.Size);
        lock (Gate) Widgets[ctx.Id] = ctx.Size;
        Push(ctx.Id, ctx.Size);
        _ = RefreshAsync(false);
    }

    public void DeleteWidget(string widgetId, string customState)
    {
        Log.Write("DeleteWidget");
        bool none;
        lock (Gate) { Widgets.Remove(widgetId); none = Widgets.Count == 0; }
        if (none) Program.Exit.Set();
    }

    public void OnActionInvoked(WidgetActionInvokedArgs args)
    {
        if (args.Verb == "refresh") _ = RefreshAsync(true);
        else if (args.Verb == "renew") OpenClaudeCode();
    }

    public void OnWidgetContextChanged(WidgetContextChangedArgs args)
    {
        var ctx = args.WidgetContext;
        lock (Gate) Widgets[ctx.Id] = ctx.Size;
        Push(ctx.Id, ctx.Size);
    }

    public void Activate(WidgetContext ctx) => _ = RefreshAsync(true); // board opened
    public void Deactivate(string widgetId) { }

    // Uses the saved result when it is fresh enough, waits out the back-off after an
    // HTTP 429, and only otherwise asks Anthropic.
    static async Task RefreshAsync(bool manual)
    {
        if (Interlocked.Exchange(ref refreshing, 1) == 1) return;
        try
        {
            bool renewed = false;
            if (loginExpired)
            {
                if (UsageClient.CredentialsWriteTime() == expiredFileStamp)
                    return; // still the expired login: don't ask Anthropic, just keep showing the button
                loginExpired = false; // Claude Code rewrote its login: try it straight away
                renewed = true;
            }

            if (!renewed && SharedCache.IsFresh(manual))
            {
                last = SharedCache.Load();
                lastError = null;
            }
            else if (!renewed && SharedCache.BackoffUntil() is { } until)
            {
                last ??= SharedCache.Load();
                rateNote = "rate-limited, next try " + until.ToLocalTime().ToString("HH:mm");
            }
            else
            {
                last = await UsageClient.FetchAsync();
                SharedCache.Save(last);
                lastError = null;
                rateNote = null;
                Log.Write("fetch OK");
            }
        }
        catch (LoginExpiredException)
        {
            loginExpired = true;
            expiredFileStamp = UsageClient.CredentialsWriteTime();
            last ??= SharedCache.Load();
            lastError = ExpiredMessage;
            rateNote = null;
            Log.Write("login expired, waiting for Claude Code to renew it");
        }
        catch (RateLimitedException ex)
        {
            var until = SharedCache.Backoff(ex.RetryAfter);
            last ??= SharedCache.Load();
            rateNote = "rate-limited, next try " + until.ToLocalTime().ToString("HH:mm");
            Log.Write("fetch 429, waiting until " + until.ToLocalTime().ToString("HH:mm"));
        }
        catch (Exception ex)
        {
            lastError = ex.Message;
            Log.Write("fetch ERROR " + ex.Message);
        }
        finally { Interlocked.Exchange(ref refreshing, 0); }

        KeyValuePair<string, WidgetSize>[] all;
        lock (Gate) all = Widgets.ToArray();
        foreach (var w in all) Push(w.Key, w.Value);
    }

    static void Push(string id, WidgetSize size)
    {
        try
        {
            WidgetManager.GetDefault().UpdateWidget(new WidgetUpdateRequestOptions(id)
            {
                Template = size == WidgetSize.Small ? Templates.Small : Templates.Medium,
                Data = BuildData(),
            });
        }
        catch (Exception ex) { Log.Write("UpdateWidget failed: " + ex.Message); }
    }

    static string BuildData()
    {
        var s = last;
        var rows = new List<object>();
        if (s != null)
            foreach (var w in s.Windows)
                rows.Add(new
                {
                    label = w.Label,
                    left = (100 - w.PercentUsed) + "% left",
                    bar = Bar(w.PercentUsed),
                    detail = w.ResetsAt is { } r && r <= DateTimeOffset.Now
                        // The limit has reset since these numbers were fetched: they're out of date.
                        ? $"{w.PercentUsed}% used before it reset at {r.ToLocalTime():HH:mm} · new numbers on next update"
                        : w.PercentUsed + "% used" + (w.ResetsAt is { } r2 ? " · resets in " + Until(r2) : ""),
                    color = Color(w.PercentUsed),
                });
        var first = rows.Count > 0 ? rows[0] : new { label = "5-hour limit", left = "–", bar = Bar(0), detail = "Loading…", color = "Default" };

        return JsonSerializer.Serialize(new
        {
            title = "Claude AI Usage" + (string.IsNullOrEmpty(s?.Plan) ? "" : " · " + s!.Plan),
            first,
            windows = rows,
            footer = string.Join(" · ", new[] {
                s == null ? null : "Updated " + s.UpdatedAt.ToLocalTime().ToString("HH:mm"), rateNote }
                .Where(x => !string.IsNullOrEmpty(x))),
            error = lastError ?? "",
            loginExpired,
        });
    }

    static string Bar(int used)
    {
        int filled = Math.Clamp((int)Math.Round(used / 10.0), 0, 10);
        return new string('▰', filled) + new string('▱', 10 - filled);
    }

    static string Color(int used) => used >= 90 ? "Attention" : used >= 70 ? "Warning" : "Accent";

    static string Until(DateTimeOffset t)
    {
        var d = t - DateTimeOffset.Now;
        if (d.TotalMinutes < 1) return "now";
        if (d.TotalDays >= 1) return $"{(int)d.TotalDays}d {d.Hours}h";
        if (d.TotalHours >= 1) return $"{(int)d.TotalHours}h {d.Minutes}m";
        return $"{d.Minutes}m";
    }
}

// Adaptive Card templates the Widgets board fills with the data above.
static class Templates
{
    public const string Small = """
    {
      "type": "AdaptiveCard",
      "$schema": "http://adaptivecards.io/schemas/adaptive-card.json",
      "version": "1.5",
      "body": [
        { "type": "TextBlock", "text": "${first.left}", "size": "ExtraLarge", "weight": "Bolder", "color": "${first.color}" },
        { "type": "TextBlock", "text": "${first.label}", "spacing": "None" },
        { "type": "TextBlock", "text": "${first.bar}", "color": "${first.color}", "spacing": "Small", "$when": "${!loginExpired}" },
        { "type": "TextBlock", "text": "${first.detail}", "isSubtle": true, "size": "Small", "wrap": true, "spacing": "None", "$when": "${!loginExpired}" },
        { "type": "TextBlock", "text": "${error}", "color": "Attention", "size": "Small", "wrap": true, "$when": "${error != ''}" },
        { "type": "ActionSet", "spacing": "Small", "$when": "${loginExpired}", "actions": [ { "type": "Action.Execute", "title": "Renew login", "verb": "renew", "style": "positive" } ] }
      ],
      "actions": [
        { "type": "Action.Execute", "title": "Refresh", "verb": "refresh", "$when": "${!loginExpired}" }
      ]
    }
    """;

    public const string Medium = """
    {
      "type": "AdaptiveCard",
      "$schema": "http://adaptivecards.io/schemas/adaptive-card.json",
      "version": "1.5",
      "body": [
        { "type": "TextBlock", "text": "${title}", "weight": "Bolder", "size": "Medium" },
        {
          "type": "Container",
          "$data": "${windows}",
          "spacing": "Medium",
          "items": [
            {
              "type": "ColumnSet",
              "columns": [
                { "type": "Column", "width": "stretch", "items": [ { "type": "TextBlock", "text": "${label}" } ] },
                { "type": "Column", "width": "auto", "items": [ { "type": "TextBlock", "text": "${left}", "weight": "Bolder", "color": "${color}" } ] }
              ]
            },
            { "type": "TextBlock", "text": "${bar}", "color": "${color}", "spacing": "None" },
            { "type": "TextBlock", "text": "${detail}", "isSubtle": true, "size": "Small", "spacing": "None" }
          ]
        },
        { "type": "TextBlock", "text": "${error}", "color": "Attention", "size": "Small", "wrap": true, "$when": "${error != ''}" },
        { "type": "ActionSet", "spacing": "Small", "$when": "${loginExpired}", "actions": [ { "type": "Action.Execute", "title": "Renew login", "verb": "renew", "style": "positive" } ] },
        { "type": "TextBlock", "text": "${footer}", "isSubtle": true, "size": "Small" }
      ],
      "actions": [
        { "type": "Action.Execute", "title": "Refresh", "verb": "refresh", "$when": "${!loginExpired}" }
      ]
    }
    """;
}
