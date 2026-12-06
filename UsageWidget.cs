using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

// Claude AI Usage: a notification-area (tray) app showing Claude plan usage.
// It asks Anthropic for the account's usage, signing in with the token Claude Code
// keeps in %USERPROFILE%\.claude\.credentials.json (read fresh each time, never copied
// anywhere). The result is shared with the Widgets board widget through
// %USERPROFILE%\.claude-ai-usage\cache.json, so the two never fetch twice: a fetch
// happens at most every 5 minutes (1 minute when you ask), and after an HTTP 429
// ("too many requests") both apps wait 5, 10, 20, then 30 minutes before trying again.
// status.txt next to the exe records the last fetch result (no secrets).
class UsageWidget : Form
{
    static readonly string dataPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude-ai-usage", "cache.json");
    static readonly TimeSpan AutoInterval = TimeSpan.FromMinutes(4.5);
    static readonly TimeSpan ManualInterval = TimeSpan.FromMinutes(1);
    string rateNote;
    readonly string statusPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "status.txt");
    readonly string credPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", ".credentials.json");
    const string UsageUrl = "https://api.anthropic.com/api/oauth/usage";
    string fetchError;
    bool fetching;
    readonly FlowLayoutPanel rows = new FlowLayoutPanel();
    readonly Label header = new Label();
    readonly Label footer = new Label();
    readonly NotifyIcon tray = new NotifyIcon();
    Point dragStart;
    bool moved;
    const string AppName = "Claude AI Usage";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = "ClaudeAIUsage";
    const string OldRunName = "ClaudeUsageWidget";

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr handle);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr handle);

    static readonly Color Bg = Color.FromArgb(32, 32, 36);
    static readonly Color Fg = Color.FromArgb(235, 235, 240);
    static readonly Color Muted = Color.FromArgb(150, 150, 160);

    UsageWidget()
    {
        Text = AppName;
        FormBorderStyle = FormBorderStyle.None;
        TopMost = true;
        ShowInTaskbar = false;
        BackColor = Bg;
        ForeColor = Fg;
        Font = new Font("Segoe UI", 9.5f);
        Width = 300;
        Padding = new Padding(12, 8, 12, 10);
        StartPosition = FormStartPosition.Manual;

        // The panel stays open until you close it (✕ or a click on the tray icon).

        var menu = new ContextMenuStrip();
        menu.Items.Add("Show usage", null, (s, e) => ShowPanel());
        menu.Items.Add("Refresh now", null, (s, e) => Fetch(true));
        var autostart = new ToolStripMenuItem("Start with Windows") { Checked = IsAutostart() };
        autostart.Click += (s, e) => { SetAutostart(!autostart.Checked); autostart.Checked = IsAutostart(); };
        menu.Items.Add(autostart);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (s, e) => { tray.Visible = false; Application.Exit(); });

        tray.Text = AppName;
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (s, e) => ShowPanel();
        tray.Icon = MakeIcon(null, Muted);
        tray.MouseClick += (s, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            // A click on the icon first deactivates (hides) the open panel; don't reopen it.
            if (Visible) HidePanel();
            else ShowPanel();
        };
        tray.Visible = true;

        var top = new Panel { Dock = DockStyle.Top, Height = 26 };
        header.Dock = DockStyle.Fill;
        header.Font = new Font("Segoe UI", 10.5f, FontStyle.Bold);
        header.TextAlign = ContentAlignment.MiddleLeft;
        var close = new Button
        {
            Text = "✕", Dock = DockStyle.Right, Width = 26,
            FlatStyle = FlatStyle.Flat, ForeColor = Muted, BackColor = Bg
        };
        close.FlatAppearance.BorderSize = 0;
        close.Click += (s, e) => HidePanel();
        top.Controls.Add(header);
        top.Controls.Add(close);

        // Drag the title bar to move the panel; it then stays where you put it.
        foreach (Control c in new Control[] { top, header })
        {
            c.MouseDown += (s, e) => dragStart = e.Location;
            c.MouseMove += (s, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                Location = new Point(Location.X + e.X - dragStart.X, Location.Y + e.Y - dragStart.Y);
                moved = true;
            };
        }

        rows.Dock = DockStyle.Top;
        rows.FlowDirection = FlowDirection.TopDown;
        rows.WrapContents = false;
        rows.AutoSize = true;

        footer.Dock = DockStyle.Top;
        footer.ForeColor = Muted;
        footer.Font = new Font("Segoe UI", 8f);
        footer.Height = 20;
        footer.TextAlign = ContentAlignment.BottomLeft;

        Controls.Add(footer);
        Controls.Add(rows);
        Controls.Add(top);

        // Double-click the title to refresh now.
        header.DoubleClick += (s, e) => Fetch(true);

        // Checks every minute; fetches only when the shared result is old enough.
        var timer = new Timer { Interval = 60000 };
        timer.Tick += (s, e) => Fetch(false);
        timer.Start();
        Reload();
        Fetch(false);
    }

    static Dictionary<string, object> ReadCache()
    {
        try { return (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(File.ReadAllText(dataPath)); }
        catch { return null; }
    }

    static void WriteCache(Dictionary<string, object> data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dataPath));
        var tmp = dataPath + ".tmp";
        File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(data), new UTF8Encoding(false));
        if (File.Exists(dataPath)) File.Replace(tmp, dataPath, null); else File.Move(tmp, dataPath);
    }

    static DateTime? CacheTime(Dictionary<string, object> c, string key)
    {
        return c != null && c.ContainsKey(key) ? ParseTime(c[key] as string) : null;
    }

    // After a 429, wait 5, 10, 20, then 30 minutes (or longer if the server says so).
    static DateTime Backoff(int? retryAfterSeconds)
    {
        var c = ReadCache() ?? new Dictionary<string, object>();
        int failures = (c.ContainsKey("failures") ? Convert.ToInt32(c["failures"]) : 0) + 1;
        var wait = TimeSpan.FromMinutes(Math.Min(30, 5 * Math.Pow(2, failures - 1)));
        if (retryAfterSeconds.HasValue && retryAfterSeconds.Value > wait.TotalSeconds)
            wait = TimeSpan.FromSeconds(retryAfterSeconds.Value);
        var until = DateTime.UtcNow + wait;
        c["failures"] = failures;
        c["backoffUntil"] = until.ToString("o");
        try { WriteCache(c); } catch { }
        return until;
    }

    void Fetch(bool manual)
    {
        if (fetching) return;
        var cache = ReadCache();
        var updated = CacheTime(cache, "updatedAt");
        var backoff = CacheTime(cache, "backoffUntil");
        if (updated.HasValue && DateTime.UtcNow - updated.Value < (manual ? ManualInterval : AutoInterval))
        {
            Reload(); // fresh enough, possibly fetched by the board widget
            return;
        }
        if (backoff.HasValue && DateTime.UtcNow < backoff.Value)
        {
            rateNote = "rate-limited, next try " + backoff.Value.ToLocalTime().ToString("HH:mm");
            Reload();
            return;
        }
        string token, plan = null;
        try
        {
            var creds = (Dictionary<string, object>)new JavaScriptSerializer()
                .DeserializeObject(File.ReadAllText(credPath));
            var oauth = (Dictionary<string, object>)creds["claudeAiOauth"];
            token = (string)oauth["accessToken"];
            if (oauth.ContainsKey("subscriptionType") && oauth["subscriptionType"] is string)
            {
                var t = (string)oauth["subscriptionType"];
                plan = t.Length > 0 ? char.ToUpper(t[0]) + t.Substring(1) : null;
            }
        }
        catch (Exception ex)
        {
            SetError("Can't read Claude login (" + credPath + "): " + ex.GetType().Name);
            return;
        }

        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        var web = new WebClient { Encoding = Encoding.UTF8 };
        web.Headers[HttpRequestHeader.Authorization] = "Bearer " + token;
        web.Headers["anthropic-beta"] = "oauth-2025-04-20";
        web.Headers[HttpRequestHeader.Accept] = "application/json";
        web.Headers[HttpRequestHeader.UserAgent] = "claude-usage-widget";
        fetching = true;
        web.DownloadStringCompleted += (s, e) =>
        {
            fetching = false;
            web.Dispose();
            if (e.Error != null)
            {
                var we = e.Error as WebException;
                var resp = we == null ? null : we.Response as HttpWebResponse;
                if (resp != null && (int)resp.StatusCode == 429)
                {
                    int secs;
                    var until = Backoff(int.TryParse(resp.Headers["Retry-After"], out secs) ? secs : (int?)null);
                    rateNote = "rate-limited, next try " + until.ToLocalTime().ToString("HH:mm");
                    WriteStatus("429 rate-limited until " + until.ToLocalTime().ToString("HH:mm"));
                    Reload();
                    return;
                }
                SetError(resp != null
                    ? "Usage request failed: HTTP " + (int)resp.StatusCode +
                      (resp.StatusCode == HttpStatusCode.Unauthorized ? " (login expired - open Claude Code to renew it)" : "")
                    : "Usage request failed: " + e.Error.Message);
                return;
            }
            try { SaveUsage(e.Result, plan); fetchError = null; rateNote = null; WriteStatus("OK"); }
            catch (Exception ex) { SetError("Unexpected usage reply: " + ex.Message); return; }
            Reload();
        };
        web.DownloadStringAsync(new Uri(UsageUrl));
    }

    // Turns the API reply into the usage.json format the widget displays.
    void SaveUsage(string json, string plan)
    {
        var src = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(json);
        var names = new[,] {
            { "five_hour", "5-hour limit" },
            { "seven_day", "Weekly · all models" },
            { "seven_day_opus", "Weekly · Opus" },
            { "seven_day_sonnet", "Weekly · Sonnet" } };
        var windows = new List<object>();
        for (int i = 0; i < names.GetLength(0); i++)
        {
            object v;
            if (!src.TryGetValue(names[i, 0], out v)) continue;
            var w = v as Dictionary<string, object>;
            if (w == null || !w.ContainsKey("utilization") || w["utilization"] == null) continue;
            windows.Add(new Dictionary<string, object> {
                { "label", names[i, 1] },
                { "percentUsed", (int)Math.Round(Convert.ToDouble(w["utilization"], CultureInfo.InvariantCulture)) },
                { "resetsAt", w.ContainsKey("resets_at") ? w["resets_at"] : null } });
        }
        if (windows.Count == 0) throw new Exception("no usage windows in reply");
        WriteCache(new Dictionary<string, object> {
            { "plan", plan ?? "" },
            { "updatedAt", DateTime.UtcNow.ToString("o") },
            { "windows", windows },
            { "failures", 0 },
            { "backoffUntil", null } });
    }

    void SetError(string message)
    {
        fetchError = message;
        WriteStatus("ERROR " + message);
        Reload();
    }

    void WriteStatus(string text)
    {
        try { File.WriteAllText(statusPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + text); } catch { }
    }

    void Reload()
    {
        rows.SuspendLayout();
        rows.Controls.Clear();
        try
        {
            var data = (Dictionary<string, object>)new JavaScriptSerializer()
                .DeserializeObject(File.ReadAllText(dataPath));
            var plan = data.ContainsKey("plan") ? data["plan"] as string : null;
            header.Text = AppName + (string.IsNullOrEmpty(plan) ? "" : " · " + plan);
            var tip = new List<string>();
            int? firstUsed = null;
            foreach (Dictionary<string, object> w in (IEnumerable)data["windows"])
            {
                var label = (string)w["label"];
                var used = Convert.ToInt32(w["percentUsed"]);
                if (!firstUsed.HasValue) firstUsed = used;
                tip.Add((label.StartsWith("5-hour") ? "5h" : label.Replace("Weekly · ", "wk ")) + " " + (100 - used) + "% left");
                rows.Controls.Add(MakeRow(label, used,
                    ParseTime(w.ContainsKey("resetsAt") ? w["resetsAt"] as string : null)));
            }
            // Tray icon shows % left in the 5-hour window; tooltip lists every limit.
            SetTrayIcon(firstUsed.HasValue ? 100 - firstUsed.Value : (int?)null,
                        firstUsed.HasValue ? UsedColor(firstUsed.Value) : Muted);
            var tipText = "Claude: " + string.Join(", ", tip) + (fetchError != null ? " (!)" : "");
            tray.Text = tipText.Length > 63 ? tipText.Substring(0, 63) : tipText;
            var updated = ParseTime(data.ContainsKey("updatedAt") ? data["updatedAt"] as string : null);
            footer.Text = updated.HasValue
                ? "Updated " + updated.Value.ToLocalTime().ToString("ddd HH:mm") + " · " + Ago(updated.Value)
                : "";
            if (rateNote != null) footer.Text += (footer.Text.Length > 0 ? " · " : "") + rateNote;
            if (fetchError != null)
            {
                footer.Text = "⚠ " + fetchError;
                footer.ForeColor = Color.Salmon;
            }
            else footer.ForeColor = Muted;
        }
        catch (Exception)
        {
            header.Text = AppName;
            rows.Controls.Add(new Label { Text = fetchError ?? (rateNote != null ? "No data yet (" + rateNote + ")" : "Loading…"), AutoSize = false, Width = 268, Height = 40, ForeColor = Color.Salmon });
            footer.Text = "";
        }
        rows.ResumeLayout();
        footer.Height = fetchError != null ? 50 : 20;
        ClientSize = new Size(ClientSize.Width, 26 + rows.PreferredSize.Height + footer.Height + Padding.Vertical);
        if (Visible) PlacePanel();
    }

    void ShowPanel()
    {
        Reload();
        PlacePanel();
        Show();
        SetForegroundWindow(Handle);
        Activate();
    }

    // Renders the panel to a PNG (for checking how it looks) once usage is loaded.
    void Snapshot(string pngPath)
    {
        Reload();
        PlacePanel();
        Opacity = 0; // keep it invisible while drawing
        Show();
        using (var bmp = new Bitmap(Width, Height))
        {
            DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
            bmp.Save(pngPath, System.Drawing.Imaging.ImageFormat.Png);
        }
        Hide();
        Opacity = 1;
    }

    void HidePanel()
    {
        if (!Visible) return;
        Hide();
    }

    // Bottom-right corner of the screen, just above the taskbar (unless moved).
    void PlacePanel()
    {
        if (moved) return;
        var wa = Screen.PrimaryScreen.WorkingArea;
        Location = new Point(wa.Right - Width - 12, wa.Bottom - Height - 12);
    }

    static Color UsedColor(int used)
    {
        return used >= 90 ? Color.FromArgb(232, 90, 79)
             : used >= 70 ? Color.FromArgb(230, 170, 60)
             : Color.FromArgb(217, 119, 87);
    }

    void SetTrayIcon(int? left, Color color)
    {
        var old = tray.Icon;
        tray.Icon = MakeIcon(left, color);
        if (old != null) { DestroyIcon(old.Handle); old.Dispose(); }
    }

    // Draws a small rounded badge with the % left (or "–" when unknown).
    static Icon MakeIcon(int? left, Color color)
    {
        var size = SystemInformation.SmallIconSize;
        using (var bmp = new Bitmap(size.Width, size.Height))
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            int w = size.Width, h = size.Height, r = w / 4;
            using (var path = new System.Drawing.Drawing2D.GraphicsPath())
            {
                path.AddArc(0, 0, r * 2, r * 2, 180, 90);
                path.AddArc(w - 1 - r * 2, 0, r * 2, r * 2, 270, 90);
                path.AddArc(w - 1 - r * 2, h - 1 - r * 2, r * 2, r * 2, 0, 90);
                path.AddArc(0, h - 1 - r * 2, r * 2, r * 2, 90, 90);
                path.CloseFigure();
                using (var b = new SolidBrush(color)) g.FillPath(b, path);
            }
            var text = left.HasValue ? left.Value.ToString() : "–";
            float em = h * (text.Length >= 3 ? 0.42f : 0.58f);
            using (var f = new Font("Segoe UI", em, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(text, f, Brushes.White, new RectangleF(0, 1, w, h), sf);
            return Icon.FromHandle(bmp.GetHicon());
        }
    }

    static bool IsAutostart()
    {
        using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey))
            return k != null && (k.GetValue(RunName) != null || k.GetValue(OldRunName) != null);
    }

    static void SetAutostart(bool on)
    {
        using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey))
        {
            k.DeleteValue(OldRunName, false); // entry from before the rename
            if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\" --tray");
            else k.DeleteValue(RunName, false);
        }
    }

    // If autostart was on under the old name, point it at this (renamed) exe.
    static void MigrateAutostart()
    {
        using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey))
            if (k == null || k.GetValue(OldRunName) == null) return;
        SetAutostart(true);
    }

    Control MakeRow(string label, int used, DateTime? resetsAt)
    {
        used = Math.Max(0, Math.Min(100, used));
        // Size to the window's actual inner width (Windows may scale the form).
        int width = ClientSize.Width - Padding.Horizontal - 4;
        var row = new Panel { Width = width, Height = 58, Margin = new Padding(0, 6, 0, 0) };

        var title = new Label { Text = label, Location = new Point(0, 0), AutoSize = true };
        var left = new Label
        {
            Text = (100 - used) + "% left",
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            AutoSize = false, Width = 100, Location = new Point(width - 100, 0),
            TextAlign = ContentAlignment.TopRight
        };

        Color fill = used >= 90 ? Color.FromArgb(232, 90, 79)
                   : used >= 70 ? Color.FromArgb(230, 170, 60)
                   : Color.FromArgb(217, 119, 87);
        var bar = new Panel { Location = new Point(0, 22), Size = new Size(width, 8), BackColor = Color.FromArgb(60, 60, 66) };
        bar.Paint += (s, e) => { using (var b = new SolidBrush(fill)) e.Graphics.FillRectangle(b, 0, 0, bar.Width * used / 100, bar.Height); };

        var detail = new Label
        {
            Text = used + "% used" + (resetsAt.HasValue ? " · resets in " + Until(resetsAt.Value) : ""),
            ForeColor = Muted, Font = new Font("Segoe UI", 8.5f),
            Location = new Point(0, 34), AutoSize = true
        };

        row.Controls.AddRange(new Control[] { title, left, bar, detail });
        return row;
    }

    static DateTime? ParseTime(string s)
    {
        DateTime t;
        if (s != null && DateTime.TryParse(s, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t))
            return t;
        return null;
    }

    static string Until(DateTime utc)
    {
        var d = utc - DateTime.UtcNow;
        if (d.TotalMinutes < 1) return "now";
        if (d.TotalDays >= 1) return (int)d.TotalDays + "d " + d.Hours + "h";
        if (d.TotalHours >= 1) return (int)d.TotalHours + "h " + d.Minutes + "m";
        return d.Minutes + "m";
    }

    static string Ago(DateTime utc)
    {
        var d = DateTime.UtcNow - utc;
        if (d.TotalMinutes < 1) return "just now";
        if (d.TotalHours < 1) return (int)d.TotalMinutes + " min ago";
        if (d.TotalDays < 1) return (int)d.TotalHours + " h ago";
        return (int)d.TotalDays + " d ago";
    }

    [STAThread]
    static void Main(string[] args)
    {
        Application.EnableVisualStyles();
        bool trayOnly = Array.IndexOf(args, "--tray") >= 0;          // used at Windows start-up
        int snap = Array.IndexOf(args, "--snapshot");                  // --snapshot <file.png>
        MigrateAutostart();

        var widget = new UsageWidget();
        var handle = widget.Handle; // create the window so timers and callbacks run
        if (snap >= 0 && snap + 1 < args.Length)
        {
            // Wait for the first fetch (or 10 s), save a picture of the panel, quit.
            var path = Path.GetFullPath(args[snap + 1]);
            var started = DateTime.Now;
            var poll = new Timer { Interval = 250 };
            poll.Tick += (s, e) =>
            {
                if (widget.fetching && (DateTime.Now - started).TotalSeconds < 10) return;
                poll.Stop();
                widget.Snapshot(path);
                widget.tray.Visible = false;
                Application.Exit();
            };
            poll.Start();
        }
        else if (!trayOnly)
            widget.BeginInvoke((Action)widget.ShowPanel); // show usage right away when opened by hand
        Application.Run();
        widget.tray.Dispose();
    }
}
