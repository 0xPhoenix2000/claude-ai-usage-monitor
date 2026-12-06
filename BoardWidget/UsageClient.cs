using System.Net.Http.Headers;
using System.Text.Json;

namespace ClaudeAIUsageWidget;

record UsageWindow(string Label, int PercentUsed, DateTimeOffset? ResetsAt);
record UsageSnapshot(string Plan, List<UsageWindow> Windows, DateTimeOffset UpdatedAt);

// Reads the Claude Code login (fresh each time, never stored elsewhere) and asks
// Anthropic for the account's plan usage. Same source as the tray app.
static class UsageClient
{
    const string UsageUrl = "https://api.anthropic.com/api/oauth/usage";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    static readonly (string Key, string Label)[] Names =
    {
        ("five_hour", "5-hour limit"),
        ("seven_day", "Weekly · all models"),
        ("seven_day_opus", "Weekly · Opus"),
        ("seven_day_sonnet", "Weekly · Sonnet"),
    };

    static string CredPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", ".credentials.json");

    public static async Task<UsageSnapshot> FetchAsync()
    {
        string token;
        string plan = "";
        try
        {
            using var creds = JsonDocument.Parse(await File.ReadAllTextAsync(CredPath));
            var oauth = creds.RootElement.GetProperty("claudeAiOauth");
            token = oauth.GetProperty("accessToken").GetString() ?? throw new Exception("empty token");
            if (oauth.TryGetProperty("subscriptionType", out var sub) && sub.ValueKind == JsonValueKind.String)
            {
                var s = sub.GetString() ?? "";
                plan = s.Length > 0 ? char.ToUpper(s[0]) + s[1..] : "";
            }
        }
        catch (Exception ex)
        {
            throw new Exception("Can't read your Claude login (" + ex.GetType().Name + "). Open Claude Code once.");
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, UsageUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("anthropic-beta", "oauth-2025-04-20");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.UserAgent.ParseAdd("claude-usage-widget");
        using var resp = await Http.SendAsync(req);
        if ((int)resp.StatusCode == 429)
            throw new RateLimitedException(resp.Headers.RetryAfter?.Delta);
        if (!resp.IsSuccessStatusCode)
            throw new Exception("Usage request failed: HTTP " + (int)resp.StatusCode +
                (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized ? " (login expired, open Claude Code to renew it)" : ""));

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var windows = new List<UsageWindow>();
        foreach (var (key, label) in Names)
        {
            if (!doc.RootElement.TryGetProperty(key, out var w) || w.ValueKind != JsonValueKind.Object) continue;
            if (!w.TryGetProperty("utilization", out var u) || u.ValueKind != JsonValueKind.Number) continue;
            DateTimeOffset? resets = null;
            if (w.TryGetProperty("resets_at", out var r) && r.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(r.GetString(), out var t)) resets = t;
            windows.Add(new UsageWindow(label, (int)Math.Round(u.GetDouble()), resets));
        }
        if (windows.Count == 0) throw new Exception("Unexpected usage reply");
        return new UsageSnapshot(plan, windows, DateTimeOffset.Now);
    }
}
