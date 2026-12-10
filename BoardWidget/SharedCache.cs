using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeAIUsageWidget;

// The last usage result, saved in %USERPROFILE%\.claude-ai-usage\cache.json so it survives
// restarts of the widget and isn't fetched more often than needed. It also holds the
// back-off after an HTTP 429.
// Format: { plan, updatedAt, windows: [{ label, percentUsed, resetsAt }], failures, backoffUntil }
static class SharedCache
{
    public static readonly TimeSpan AutoInterval = TimeSpan.FromMinutes(4.5);
    public static readonly TimeSpan ManualInterval = TimeSpan.FromMinutes(1);

    static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude-ai-usage", "cache.json");

    static JsonObject Read()
    {
        try { return JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject ?? new JsonObject(); }
        catch { return new JsonObject(); }
    }

    static void Write(JsonObject data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, data.ToJsonString());
        File.Move(tmp, FilePath, overwrite: true);
    }

    static DateTimeOffset? Time(JsonObject c, string key) =>
        c[key] is JsonValue v && v.TryGetValue<string>(out var s) && DateTimeOffset.TryParse(s, out var t) ? t : null;

    public static UsageSnapshot? Load()
    {
        var c = Read();
        if (Time(c, "updatedAt") is not { } updated || c["windows"] is not JsonArray arr) return null;
        var windows = arr.OfType<JsonObject>().Select(w => new UsageWindow(
            w["label"]?.GetValue<string>() ?? "",
            w["percentUsed"]?.GetValue<int>() ?? 0,
            Time(w, "resetsAt"))).ToList();
        return new UsageSnapshot(c["plan"]?.GetValue<string>() ?? "", windows, updated);
    }

    public static DateTimeOffset? BackoffUntil()
    {
        var until = Time(Read(), "backoffUntil");
        return until > DateTimeOffset.UtcNow ? until : null;
    }

    public static bool IsFresh(bool manual) =>
        Time(Read(), "updatedAt") is { } t && DateTimeOffset.UtcNow - t < (manual ? ManualInterval : AutoInterval);

    public static void Save(UsageSnapshot s)
    {
        var windows = new JsonArray();
        foreach (var w in s.Windows)
            windows.Add(new JsonObject
            {
                ["label"] = w.Label,
                ["percentUsed"] = w.PercentUsed,
                ["resetsAt"] = w.ResetsAt?.ToString("o"),
            });
        Write(new JsonObject
        {
            ["plan"] = s.Plan,
            ["updatedAt"] = s.UpdatedAt.ToUniversalTime().ToString("o"),
            ["windows"] = windows,
            ["failures"] = 0,
            ["backoffUntil"] = null,
        });
    }

    // After a 429, wait 5, 10, 20, then 30 minutes (or longer if the server says so).
    public static DateTimeOffset Backoff(TimeSpan? retryAfter)
    {
        var c = Read();
        int failures = (c["failures"] is JsonValue f && f.TryGetValue<int>(out var n) ? n : 0) + 1;
        var wait = TimeSpan.FromMinutes(Math.Min(30, 5 * Math.Pow(2, failures - 1)));
        if (retryAfter > wait) wait = retryAfter.Value;
        var until = DateTimeOffset.UtcNow + wait;
        c["failures"] = failures;
        c["backoffUntil"] = until.ToString("o");
        try { Write(c); } catch { }
        return until;
    }
}

class LoginExpiredException() : Exception("login expired");

class RateLimitedException(TimeSpan? retryAfter) : Exception("rate-limited")
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
