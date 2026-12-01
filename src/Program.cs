using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Collections.Concurrent;
using System.Globalization;
using System.Windows.Forms;

namespace PlexWatchSync;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}

internal sealed class WatchRecord
{
    public string Key { get; set; } = "";
    public string RatingKey { get; set; } = "";
    public string Type { get; set; } = "";
    public string Title { get; set; } = "";
    public long ViewedAt { get; set; }
    public string? Guid { get; set; }
    public string? GrandparentGuid { get; set; }
    public string? GrandparentRatingKey { get; set; }
    public string? GrandparentTitle { get; set; }
    public int? Season { get; set; }
    public int? Episode { get; set; }
    public int? ViewCount { get; set; }
    public List<string> Guids { get; set; } = new();
    public List<string> GrandparentGuids { get; set; } = new();
    public Dictionary<string, string> Ids => ParseIds(Guids.Append(Guid ?? ""));
    public Dictionary<string, string> ShowIds => ParseIds(GrandparentGuids.Append(GrandparentGuid ?? ""));
    public string DateText => DateTimeOffset.FromUnixTimeSeconds(ViewedAt).ToLocalTime().ToString("g");
    public string Detail => Type == "episode"
        ? $"{GrandparentTitle} — S{Season:00}E{Episode:00}: {Title}"
        : Title;

    static Dictionary<string, string> ParseIds(IEnumerable<string> values)
    {
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values)
        {
            var match = Regex.Match(value, @"(?:^|[./:])(tmdb|imdb|tvdb)://?([^/?#]+)", RegexOptions.IgnoreCase);
            if (!match.Success) continue;
            var type = match.Groups[1].Value.ToLowerInvariant();
            var id = match.Groups[2].Value;
            if (type == "imdb" && !id.StartsWith("tt", StringComparison.OrdinalIgnoreCase)) id = "tt" + id;
            ids.TryAdd(type, id);
        }
        return ids;
    }
}

internal sealed class PlexMetadata
{
    public string? Guid { get; init; }
    public List<string> Guids { get; init; } = new();
    public string? GrandparentGuid { get; init; }
    public string? GrandparentRatingKey { get; init; }
    public string? GrandparentTitle { get; init; }
    public int? Season { get; init; }
    public int? Episode { get; init; }
    public int? ViewCount { get; init; }
}

internal sealed class PreviewChange
{
    public string Destination { get; init; } = "";
    public bool Remove { get; init; }
    public WatchRecord Record { get; init; } = new();
    public string? TraktHistoryId { get; init; }
}

internal sealed class SyncState
{
    public HashSet<string> trakt_synced { get; set; } = new(StringComparer.Ordinal);
    public HashSet<string> letterboxd_synced { get; set; } = new(StringComparer.Ordinal);
    public HashSet<string> trakt_removed { get; set; } = new(StringComparer.Ordinal);
    public HashSet<string> letterboxd_removed { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, WatchRecord> trakt_records { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, WatchRecord> letterboxd_records { get; set; } = new(StringComparer.Ordinal);
}

internal sealed class LogEntry
{
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;
    public string Level { get; init; } = "INFO";
    public string Summary { get; init; } = "";
    public string? Detail { get; init; }
}

internal sealed class SavedSettings
{
    public string PlexUrl { get; set; } = "http://localhost:32400";
    public string PlexToken { get; set; } = "";
    public string PlexAccount { get; set; } = "";
    public string TraktClient { get; set; } = "";
    public string TraktRedirect { get; set; } = "http://127.0.0.1:43781/callback";
    public string TraktToken { get; set; } = "";
    public string LetterboxdToken { get; set; } = "";
}

internal static class LocalProtection
{
    [StructLayout(LayoutKind.Sequential)]
    struct DataBlob { public int Size; public IntPtr Data; }
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptProtectData(ref DataBlob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);
    [DllImport("crypt32.dll", SetLastError = true)]
    static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);
    [DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr memory);
    public static byte[] Protect(byte[] data) => Transform(data, true);
    public static byte[] Unprotect(byte[] data) => Transform(data, false);
    static byte[] Transform(byte[] data, bool protect)
    {
        var input = new DataBlob { Size = data.Length, Data = Marshal.AllocHGlobal(data.Length) };
        Marshal.Copy(data, 0, input.Data, data.Length);
        try
        {
            DataBlob output;
            var ok = protect
                ? CryptProtectData(ref input, "Plex Watch Sync settings", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!ok) throw new InvalidOperationException("Windows could not protect or read the saved settings.");
            var result = new byte[output.Size]; Marshal.Copy(output.Data, result, 0, output.Size); LocalFree(output.Data); return result;
        }
        finally { Marshal.FreeHGlobal(input.Data); }
    }
}

internal sealed class MainForm : Form
{
    const string TraktApi = "https://api.trakt.tv";
    const string LetterboxdApi = "https://api.letterboxd.com/api/v0";
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(45) };
    readonly TextBox plexUrl = Field("http://localhost:32400");
    readonly TextBox plexToken = Field();
    readonly TextBox plexAccount = Field();
    readonly TextBox traktClient = Field();
    readonly TextBox traktRedirect = Field("http://127.0.0.1:43781/callback");
    readonly TextBox traktToken = Field();
    readonly Button connectTraktButton = new() { Text = "Connect Trakt (PKCE)", AutoSize = true };
    readonly TextBox letterboxdToken = Field();
    readonly Panel plexLight = TrafficLight();
    readonly Panel traktLight = TrafficLight();
    readonly Panel letterboxdLight = TrafficLight();
    readonly Label plexResult = new() { Text = "Not checked", AutoSize = true };
    readonly Label traktResult = new() { Text = "Not checked", AutoSize = true };
    readonly Label letterboxdResult = new() { Text = "Not checked", AutoSize = true };
    readonly ListView preview = new();
    readonly Label status = new();
    readonly ToolTip statusToolTip = new() { AutoPopDelay = 20000, InitialDelay = 350, ReshowDelay = 100 };
    readonly Button previewButton = new() { Text = "Preview changes", AutoSize = true };
    readonly Button applyButton = new() { Text = "Apply previewed changes", AutoSize = true, Enabled = false };
    readonly Button saveSettingsButton = new() { Text = "Save & test connections", AutoSize = true };
    readonly Panel mainPage = new() { Dock = DockStyle.Fill };
    readonly Panel settingsPage = new() { Dock = DockStyle.Fill, Visible = false };
    readonly Panel helpPage = new() { Dock = DockStyle.Fill, Visible = false };
    readonly Panel logPage = new() { Dock = DockStyle.Fill, Visible = false };
    readonly RichTextBox helpText = new() { Dock = DockStyle.Fill, ReadOnly = true, DetectUrls = true, BorderStyle = BorderStyle.FixedSingle, Font = new Font("Segoe UI", 10) };
    readonly RichTextBox logOutput = new() { Dock = DockStyle.Fill, ReadOnly = true, DetectUrls = false, BorderStyle = BorderStyle.FixedSingle, Font = new Font("Consolas", 9), WordWrap = false };
    readonly ComboBox logMode = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 125 };
    readonly List<LogEntry> logEntries = new();
    List<PreviewChange> plan = new();
    SyncState state = new();
    readonly string appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PlexWatchSync");
    string StatePath => Path.Combine(appData, "state.json");
    string SettingsPath => Path.Combine(appData, "settings.dpapi");

    static TextBox Field(string value = "") => new() { Text = value, Dock = DockStyle.Fill };
    static Panel TrafficLight() => new() { Size = new Size(18, 18), BackColor = Color.Gray, Margin = new Padding(3, 4, 8, 3) };

    public MainForm()
    {
        Text = "Plex Watch History Sync";
        Width = 1050; Height = 720; MinimumSize = new Size(820, 560);
        StartPosition = FormStartPosition.CenterScreen;
        status.TextChanged += (_, _) => statusToolTip.SetToolTip(status, status.Text);
        AppendLog("Application started.", "Version 1.1.0.");
        LoadSavedSettings();
        BuildLayout();
        previewButton.Click += async (_, _) => await PreviewAsync();
        applyButton.Click += async (_, _) => await ApplyAsync();
    }

    void BuildLayout()
    {
        Controls.Add(mainPage); Controls.Add(settingsPage); Controls.Add(helpPage); Controls.Add(logPage);
        BuildMainPage(); BuildSettingsPage(); BuildHelpPage(); BuildLogPage();
        ShowPage(mainPage);
    }

    void BuildMainPage()
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(14), ColumnCount = 1, RowCount = 3 };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        mainPage.Controls.Add(root);
        var head = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 4, RowCount = 1, Padding = new Padding(0, 0, 0, 10) };
        head.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); head.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); head.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); head.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var intro = new Label { Text = "Preview your Plex watch history, then apply the changes you reviewed.", AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(0, 7, 0, 0) };
        var logButton = new Button { Text = "Log", AutoSize = true, Margin = new Padding(4) };
        var helpButton = new Button { Text = "Help", AutoSize = true, Margin = new Padding(4) };
        var settingsButton = new Button { Text = "⚙", AccessibleName = "Settings", AccessibleDescription = "Open connection settings", Font = new Font("Segoe UI Symbol", 12), Size = new Size(42, 32), Margin = new Padding(4) };
        logButton.Click += (_, _) => { RenderLog(); ShowPage(logPage); };
        helpButton.Click += (_, _) => ShowPage(helpPage); settingsButton.Click += (_, _) => ShowPage(settingsPage);
        head.Controls.Add(intro, 0, 0); head.Controls.Add(logButton, 1, 0); head.Controls.Add(helpButton, 2, 0); head.Controls.Add(settingsButton, 3, 0);
        root.Controls.Add(head, 0, 0);

        preview.View = View.Details; preview.FullRowSelect = true; preview.GridLines = true;
        preview.Dock = DockStyle.Fill;
        preview.Columns.Add("Destination", 130); preview.Columns.Add("Title", 490); preview.Columns.Add("Watched", 150); preview.Columns.Add("Match ID", 180);
        root.Controls.Add(preview, 0, 1);

        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, RowCount = 1, Padding = new Padding(0, 10, 0, 0) };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        status.Text = "Ready. Preview does not change either account.";
        status.AutoSize = false; status.Dock = DockStyle.Fill; status.AutoEllipsis = true;
        status.TextAlign = ContentAlignment.MiddleLeft; status.Margin = new Padding(3, 4, 8, 3);
        bottom.Controls.Add(status, 0, 0); bottom.Controls.Add(previewButton, 1, 0); bottom.Controls.Add(applyButton, 2, 0);
        root.Controls.Add(bottom, 0, 2);
    }

    void BuildSettingsPage()
    {
        var fields = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Padding = new Padding(0, 0, 0, 10) };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 185));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddField(fields, "Plex server URL", plexUrl);
        AddField(fields, "Plex token", plexToken, true);
        AddField(fields, "Plex account ID (optional)", plexAccount);
        AddTraktConnectField(fields);
        AddField(fields, "Trakt redirect URI", traktRedirect);
        AddField(fields, "Trakt access token", traktToken, true);
        AddField(fields, "Letterboxd access token", letterboxdToken, true);
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20), ColumnCount = 1, RowCount = 4 };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); root.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        settingsPage.Controls.Add(root);
        root.Controls.Add(new Label { Text = "Connection settings", Font = new Font("Segoe UI", 16, FontStyle.Bold), AutoSize = true, Padding = new Padding(0, 0, 0, 14) }, 0, 0);
        root.Controls.Add(fields, 0, 1);
        fields.RowStyles.Add(new RowStyle(SizeType.AutoSize)); fields.RowCount++;
        fields.Controls.Add(new Label { Text = "Saved credentials are encrypted for this Windows account.", AutoSize = true, ForeColor = Color.DimGray, Padding = new Padding(0, 6, 0, 6) }, 0, fields.RowCount - 1);
        fields.SetColumnSpan(fields.GetControlFromPosition(0, fields.RowCount - 1)!, 2);

        var checks = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, RowCount = 4, Padding = new Padding(0, 8, 0, 12) };
        checks.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 190)); checks.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 34)); checks.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        checks.Controls.Add(new Label { Text = "Service access test", Font = new Font("Segoe UI", 11, FontStyle.Bold), AutoSize = true, Padding = new Padding(0, 0, 0, 7) }, 0, 0);
        AddCheckRow(checks, 1, "Plex", plexLight, plexResult); AddCheckRow(checks, 2, "Trakt", traktLight, traktResult); AddCheckRow(checks, 3, "Letterboxd", letterboxdLight, letterboxdResult);
        root.Controls.Add(checks, 0, 2);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        var back = new Button { Text = "Back", AutoSize = true };
        back.Click += (_, _) => ShowPage(mainPage); saveSettingsButton.Click += async (_, _) => await SaveAndTestAsync();
        connectTraktButton.Click += async (_, _) => await ConnectTraktPkceAsync();
        buttons.Controls.Add(back); buttons.Controls.Add(saveSettingsButton); root.Controls.Add(buttons, 0, 3);
    }

    void AddTraktConnectField(TableLayoutPanel fields)
    {
        var row = fields.RowCount++;
        fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        fields.Controls.Add(new Label { Text = "Trakt client ID", AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(0, 5, 5, 5) }, 0, row);
        var line = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false, Margin = new Padding(3, 2, 3, 3) };
        traktClient.Width = 380; traktClient.Dock = DockStyle.None;
        line.Controls.Add(traktClient); line.Controls.Add(connectTraktButton); fields.Controls.Add(line, 1, row);
    }

    static void AddCheckRow(TableLayoutPanel panel, int row, string name, Panel light, Label result)
    {
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.Controls.Add(new Label { Text = name, AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(0, 4, 0, 4) }, 0, row);
        panel.Controls.Add(light, 1, row); panel.Controls.Add(result, 2, row);
    }

    void BuildHelpPage()
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20), ColumnCount = 1, RowCount = 3 };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); root.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        helpPage.Controls.Add(root);
        root.Controls.Add(new Label { Text = "Help: connection details", Font = new Font("Segoe UI", 16, FontStyle.Bold), AutoSize = true, Padding = new Padding(0, 0, 0, 12) }, 0, 0);
        helpText.Text =
            "PLEX SERVER URL AND TOKEN\n" +
            "Use the local server address, usually http://<server-name-or-IP>:32400. In Plex Web, open a media item, choose Get Info, then View XML. Copy the value after X-Plex-Token= from the XML page address into Plex token. See https://support.plex.tv/articles/204059436-finding-an-authentication-token-x-plex-token/. Plex may issue temporary tokens, so you might need to get a fresh one if it stops working. Keep it private.\n\n" +
            "PLEX ACCOUNT ID (OPTIONAL)\n" +
            "Leave blank for an unfiltered history request. On a shared server, provide the Plex account ID whose viewing history should be synced; otherwise the history may include other users.\n\n" +
            "TRAKT CLIENT ID AND ACCESS TOKEN\n" +
            "Create a Development app at https://developer.trakt.tv/apps. Copy its Client ID into Trakt client ID. In the app's redirect URI settings, add exactly http://127.0.0.1:43781/callback and enter the same value in Trakt redirect URI. Then choose Connect Trakt (PKCE). Trakt opens in your browser and the app fills in the access token after you approve it. PKCE needs no client secret (see https://developer.trakt.tv/docs/pkce). Keep this as a Development app for your personal use. Access tokens expire after seven days; reconnect when a token expires.\n\n" +
            "LETTERBOXD ACCESS TOKEN\n" +
            "Request third-party API access at https://letterboxd.com/api-beta/access/. After Letterboxd approves your client, complete its Authorization Code OAuth flow with the content:modify scope (see https://api-docs.letterboxd.com/), then paste the user access token into Letterboxd access token. A client secret alone cannot update your account. Letterboxd approval is required.\n\n" +
            "ABOUT TRAKT\n" +
            "Plex Watch History Sync uses Trakt but is not endorsed or certified by Trakt.\n\n" +
            "OPEN THE FULL README\n" +
            "The README contains links and more detailed setup steps.";
        helpText.LinkClicked += (_, e) =>
        {
            if (Uri.TryCreate(e.LinkText, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        };
        root.Controls.Add(helpText, 0, 1);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        var back = new Button { Text = "Back", AutoSize = true };
        var readme = new Button { Text = "Open full README", AutoSize = true };
        back.Click += (_, _) => ShowPage(mainPage); readme.Click += (_, _) => OpenReadme();
        buttons.Controls.Add(back); buttons.Controls.Add(readme); root.Controls.Add(buttons, 0, 2);
    }

    void BuildLogPage()
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(14), ColumnCount = 1, RowCount = 4 };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        logPage.Controls.Add(root);
        root.Controls.Add(new Label { Text = "Activity log", Font = new Font("Segoe UI", 16, FontStyle.Bold), AutoSize = true, Padding = new Padding(0, 0, 0, 10) }, 0, 0);
        root.Controls.Add(new Label { Text = "Simple shows key actions. Verbose adds troubleshooting details. Tokens and credentials are never written to the log. The log is kept for this session; use Copy log to save it elsewhere.", AutoSize = true, ForeColor = Color.DimGray, Padding = new Padding(0, 0, 0, 8) }, 0, 1);
        logOutput.BackColor = Color.White;
        root.Controls.Add(logOutput, 0, 2);
        var controls = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.LeftToRight, Padding = new Padding(0, 10, 0, 0), WrapContents = true };
        var back = new Button { Text = "Back", AutoSize = true };
        var clear = new Button { Text = "Clear log", AutoSize = true };
        var copy = new Button { Text = "Copy log", AutoSize = true };
        logMode.Items.AddRange(new object[] { "Simple", "Verbose" });
        logMode.SelectedIndex = 0;
        logMode.SelectedIndexChanged += (_, _) => RenderLog();
        back.Click += (_, _) => ShowPage(mainPage);
        clear.Click += (_, _) => { logEntries.Clear(); RenderLog(); };
        copy.Click += (_, _) => { if (logOutput.TextLength > 0) Clipboard.SetText(logOutput.Text); };
        controls.Controls.Add(new Label { Text = "Output:", AutoSize = true, Padding = new Padding(0, 7, 0, 0) });
        controls.Controls.Add(logMode); controls.Controls.Add(copy); controls.Controls.Add(clear); controls.Controls.Add(back);
        root.Controls.Add(controls, 0, 3);
    }

    void AppendLog(string summary, string? detail = null, string level = "INFO")
    {
        logEntries.Add(new LogEntry { Timestamp = DateTimeOffset.Now, Level = level, Summary = summary, Detail = detail });
        if (logEntries.Count > 1000) logEntries.RemoveAt(0);
        if (logPage.Visible) RenderLog();
    }

    void RenderLog()
    {
        var verbose = logMode.SelectedItem?.ToString() == "Verbose";
        logOutput.Clear();
        foreach (var entry in logEntries)
        {
            logOutput.AppendText($"{entry.Timestamp:yyyy-MM-dd HH:mm:ss} [{entry.Level}] {entry.Summary}\r\n");
            if (verbose && !string.IsNullOrWhiteSpace(entry.Detail))
                logOutput.AppendText("    " + entry.Detail!.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal).Replace("\n", "\r\n    ", StringComparison.Ordinal) + "\r\n");
        }
        logOutput.SelectionStart = logOutput.TextLength;
        logOutput.ScrollToCaret();
    }

    void ShowPage(Control page)
    {
        mainPage.Visible = settingsPage.Visible = helpPage.Visible = logPage.Visible = false;
        page.Visible = true; page.BringToFront();
    }

    void OpenReadme()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "README-plex-watch-sync.md");
        if (!File.Exists(path))
        {
            MessageBox.Show(this, "The README file is not beside the app. Open the app bundle and keep the README with the executable.", "README not found", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    static void AddField(TableLayoutPanel panel, string label, TextBox box, bool secret = false)
    {
        var row = panel.RowCount++;
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(0, 5, 5, 5) }, 0, row);
        if (secret) box.UseSystemPasswordChar = true;
        box.Margin = new Padding(3, 2, 3, 3);
        panel.Controls.Add(box, 1, row);
    }

    string Value(TextBox field) => field.Text.Trim();
    void Busy(bool busy, string message)
    {
        previewButton.Enabled = !busy; applyButton.Enabled = !busy && applyButton.Tag is true;
        status.Text = message; UseWaitCursor = busy;
    }
    void SetPreviewReady(bool ready)
    {
        applyButton.Tag = ready;
        applyButton.Enabled = ready;
    }
    SyncState LoadState()
    {
        if (!File.Exists(StatePath)) return new SyncState();
        try { return JsonSerializer.Deserialize<SyncState>(File.ReadAllText(StatePath)) ?? new SyncState(); }
        catch { return new SyncState(); }
    }
    void SaveState()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
        File.WriteAllText(StatePath, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
    }

    void LoadSavedSettings()
    {
        if (!File.Exists(SettingsPath)) return;
        try
        {
            var saved = JsonSerializer.Deserialize<SavedSettings>(LocalProtection.Unprotect(File.ReadAllBytes(SettingsPath)));
            if (saved == null) return;
            plexUrl.Text = saved.PlexUrl; plexToken.Text = saved.PlexToken; plexAccount.Text = saved.PlexAccount;
            traktClient.Text = saved.TraktClient; traktRedirect.Text = saved.TraktRedirect; traktToken.Text = saved.TraktToken; letterboxdToken.Text = saved.LetterboxdToken;
        }
        catch { /* Keep fields empty if saved settings cannot be read. */ }
    }

    async Task SaveAndTestAsync()
    {
        try
        {
            var saved = new SavedSettings { PlexUrl = Value(plexUrl), PlexToken = Value(plexToken), PlexAccount = Value(plexAccount),
                TraktClient = Value(traktClient), TraktRedirect = Value(traktRedirect), TraktToken = Value(traktToken), LetterboxdToken = Value(letterboxdToken) };
            Directory.CreateDirectory(appData);
            var clear = JsonSerializer.SerializeToUtf8Bytes(saved);
            File.WriteAllBytes(SettingsPath, LocalProtection.Protect(clear));
            Array.Clear(clear);
            AppendLog("Settings saved.", "Credential values are excluded from the log.");
        }
        catch (Exception ex)
        {
            AppendLog("Could not save settings.", FriendlyError(ex), "ERROR");
            MessageBox.Show(this, "Settings could not be saved: " + ex.Message, "Save failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        SetTestResult(plexLight, plexResult, null, "Checking…");
        var traktConfigured = Value(traktClient).Length > 0 && Value(traktToken).Length > 0;
        var letterboxdConfigured = Value(letterboxdToken).Length > 0;
        SetTestResult(traktLight, traktResult, null, traktConfigured ? "Checking…" : "Not configured (sync skipped)");
        SetTestResult(letterboxdLight, letterboxdResult, null, letterboxdConfigured ? "Checking…" : "Not configured (sync skipped)");
        if (!traktConfigured) AppendLog("Trakt connection test skipped.", "Trakt sync is disabled because the client ID or access token is missing.");
        if (!letterboxdConfigured) AppendLog("Letterboxd connection test skipped.", "Letterboxd sync is disabled because its access token is missing.");
        saveSettingsButton.Enabled = false; UseWaitCursor = true;
        try
        {
            var checks = new List<Task<bool>> { TestOneAsync("Plex", TestPlexAsync, plexLight, plexResult) };
            if (traktConfigured) checks.Add(TestOneAsync("Trakt", TestTraktAsync, traktLight, traktResult));
            if (letterboxdConfigured) checks.Add(TestOneAsync("Letterboxd", TestLetterboxdAsync, letterboxdLight, letterboxdResult));
            var results = await Task.WhenAll(checks);
            var skipped = 2 - (traktConfigured ? 1 : 0) - (letterboxdConfigured ? 1 : 0);
            status.Text = $"Settings saved. {results.Count(result => result)}/{results.Length} configured services connected; {skipped} destination(s) not configured and will be skipped.";
            AppendLog("Connection checks finished.", status.Text);
        }
        finally { saveSettingsButton.Enabled = true; UseWaitCursor = false; }
    }

    async Task<bool> TestOneAsync(string service, Func<Task> test, Panel light, Label result)
    {
        try { await test(); SetTestResult(light, result, true, "Connected"); AppendLog($"{service} connection succeeded.", "The service access check completed successfully."); return true; }
        catch (Exception ex) { var detail = FriendlyError(ex); SetTestResult(light, result, false, detail); AppendLog($"{service} connection failed.", detail, "ERROR"); return false; }
    }

    static string FriendlyError(Exception ex)
    {
        if (ex is HttpRequestException httpError && httpError.StatusCode.HasValue)
            return $"Failed ({(int)httpError.StatusCode.Value} {httpError.StatusCode.Value})";
        return "Failed (" + (ex is InvalidOperationException ? ex.Message : "check address, token, or network") + ")";
    }

    static void SetTestResult(Panel light, Label label, bool? success, string message)
    {
        light.BackColor = success switch { true => Color.ForestGreen, false => Color.Firebrick, _ => Color.Gray };
        label.Text = message;
    }

    async Task TestPlexAsync()
    {
        var url = Value(plexUrl).TrimEnd('/');
        if (!Uri.TryCreate(url, UriKind.Absolute, out _)) throw new InvalidOperationException("enter a valid Plex URL");
        if (Value(plexToken).Length == 0) throw new InvalidOperationException("enter a Plex token");
        var query = "?X-Plex-Container-Start=0&X-Plex-Container-Size=1";
        if (Value(plexAccount).Length > 0) query += "&accountID=" + Uri.EscapeDataString(Value(plexAccount));
        using var request = new HttpRequestMessage(HttpMethod.Get, url + "/status/sessions/history/all" + query);
        request.Headers.TryAddWithoutValidation("X-Plex-Token", Value(plexToken));
        request.Headers.TryAddWithoutValidation("X-Plex-Client-Identifier", "plex-watch-sync-gui");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await http.SendAsync(request); response.EnsureSuccessStatusCode();
    }

    async Task TestTraktAsync()
    {
        if (Value(traktClient).Length == 0 || Value(traktToken).Length == 0) throw new InvalidOperationException("enter a Trakt client ID and access token");
        using var request = new HttpRequestMessage(HttpMethod.Get, TraktApi + "/users/settings");
        request.Headers.TryAddWithoutValidation("trakt-api-version", "2");
        request.Headers.TryAddWithoutValidation("trakt-api-key", Value(traktClient));
        request.Headers.UserAgent.ParseAdd("PlexWatchSync/1.1.0");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Value(traktToken));
        using var response = await http.SendAsync(request); response.EnsureSuccessStatusCode();
    }

    async Task TestLetterboxdAsync()
    {
        if (Value(letterboxdToken).Length == 0) throw new InvalidOperationException("enter a Letterboxd access token");
        using var request = new HttpRequestMessage(HttpMethod.Get, LetterboxdApi + "/members/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Value(letterboxdToken));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await http.SendAsync(request); response.EnsureSuccessStatusCode();
    }

    async Task<JsonDocument> TraktGetJsonAsync(string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, TraktApi + path);
        request.Headers.TryAddWithoutValidation("trakt-api-version", "2");
        request.Headers.TryAddWithoutValidation("trakt-api-key", Value(traktClient));
        request.Headers.UserAgent.ParseAdd("PlexWatchSync/1.1.0");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Value(traktToken));
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    async Task<int?> ResolveTraktIdAsync(Dictionary<string, string> ids, string type)
    {
        var id = ids.GetValueOrDefault("imdb") is { Length: > 0 } imdb ? ("imdb", imdb)
            : ids.GetValueOrDefault("tmdb") is { Length: > 0 } tmdb ? ("tmdb", tmdb)
            : ids.GetValueOrDefault("tvdb") is { Length: > 0 } tvdb ? ("tvdb", tvdb) : ("", "");
        if (id.Item1.Length == 0) return null;
        using var doc = await TraktGetJsonAsync($"/search/{id.Item1}/{Uri.EscapeDataString(id.Item2)}?type={type}");
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
        var property = type == "movie" ? "movie" : "show";
        foreach (var result in doc.RootElement.EnumerateArray())
        {
            if (result.TryGetProperty(property, out var media) && media.TryGetProperty("ids", out var mediaIds) &&
                mediaIds.TryGetProperty("trakt", out var traktId) && int.TryParse(traktId.ToString(), out var value)) return value;
        }
        return null;
    }

    async Task<string?> FindTraktHistoryEventIdAsync(WatchRecord record)
    {
        string type;
        int? traktItemId;
        if (record.Type == "movie")
        {
            type = "movies";
            traktItemId = await ResolveTraktIdAsync(record.Ids, "movie");
        }
        else if (record.Type == "episode" && record.Season.HasValue && record.Episode.HasValue)
        {
            var showId = await ResolveTraktIdAsync(record.ShowIds, "show");
            if (!showId.HasValue) return null;
            using var episodeDoc = await TraktGetJsonAsync($"/shows/{showId.Value}/seasons/{record.Season.Value}/episodes/{record.Episode.Value}");
            if (!episodeDoc.RootElement.TryGetProperty("ids", out var episodeIds) || !episodeIds.TryGetProperty("trakt", out var episodeTraktId) ||
                !int.TryParse(episodeTraktId.ToString(), out var episodeValue)) return null;
            type = "episodes"; traktItemId = episodeValue;
        }
        else return null;
        if (!traktItemId.HasValue) return null;

        for (var page = 1; page <= 20; page++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{TraktApi}/sync/history/{type}/{traktItemId.Value}?page={page}&limit=100");
            request.Headers.TryAddWithoutValidation("trakt-api-version", "2");
            request.Headers.TryAddWithoutValidation("trakt-api-key", Value(traktClient));
            request.Headers.UserAgent.ParseAdd("PlexWatchSync/1.1.0");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Value(traktToken));
            using var response = await http.SendAsync(request);
            response.EnsureSuccessStatusCode();
            var pages = response.Headers.TryGetValues("X-Pagination-Page-Count", out var pageValues) && int.TryParse(pageValues.FirstOrDefault(), out var pageCount) ? pageCount : page;
            using var history = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (history.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in history.RootElement.EnumerateArray())
                {
                    if (!entry.TryGetProperty("id", out var eventId) || !long.TryParse(eventId.ToString(), out var numericEventId) || !entry.TryGetProperty("watched_at", out var watchedAt) ||
                        !DateTimeOffset.TryParse(watchedAt.ToString(), out var watchedTime)) continue;
                    if (watchedTime.ToUnixTimeSeconds() == record.ViewedAt) return numericEventId.ToString(CultureInfo.InvariantCulture);
                }
            }
            if (page >= pages || page >= 20) break;
        }
        return null;
    }

    async Task ConnectTraktPkceAsync()
    {
        if (Value(traktClient).Length == 0)
        {
            MessageBox.Show(this, "Enter your Trakt Client ID first.", "Trakt Client ID needed", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        connectTraktButton.Enabled = false; UseWaitCursor = true;
        try
        {
            var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
            var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            var stateValue = Base64Url(RandomNumberGenerator.GetBytes(32));
            using var listener = new TcpListener(IPAddress.Loopback, 43781);
            listener.Start();
            const int port = 43781;
            var redirect = Value(traktRedirect);
            if (redirect != "http://127.0.0.1:43781/callback")
                throw new InvalidOperationException("Set the redirect URI to http://127.0.0.1:43781/callback and register that exact URI in your Trakt Development app.");
            var authorize = "https://auth.trakt.tv/oauth/authorize" +
                "?response_type=code&client_id=" + Uri.EscapeDataString(Value(traktClient)) +
                "&redirect_uri=" + Uri.EscapeDataString(redirect) +
                "&code_challenge=" + Uri.EscapeDataString(challenge) +
                "&code_challenge_method=S256&state=" + Uri.EscapeDataString(stateValue);
            Process.Start(new ProcessStartInfo(authorize) { UseShellExecute = true });
            status.Text = "Waiting for Trakt authorization in your browser…";
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            var query = await ReadCallbackAsync(client, port, timeout.Token);
            if (query.TryGetValue("error", out var error)) throw new InvalidOperationException("Trakt authorization was not completed: " + error);
            if (!query.TryGetValue("state", out var returnedState) || returnedState != stateValue)
                throw new InvalidOperationException("The authorization response did not match this sign-in request. Please try again.");
            if (!query.TryGetValue("code", out var code) || code.Length == 0)
                throw new InvalidOperationException("Trakt did not return an authorization code. Please try again.");

            var body = new { code, client_id = Value(traktClient), redirect_uri = redirect, grant_type = "authorization_code", code_verifier = verifier };
            using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, "https://auth.trakt.tv/oauth/token") { Content = JsonContent.Create(body) };
            tokenRequest.Headers.UserAgent.ParseAdd("PlexWatchSync/1.1.0");
            tokenRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await http.SendAsync(tokenRequest);
            var responseText = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                var detail = $"HTTP {(int)response.StatusCode}";
                try
                {
                    using var errorDoc = JsonDocument.Parse(responseText);
                    var root = errorDoc.RootElement;
                    var errorName = root.TryGetProperty("error", out var errorValue) ? errorValue.ToString() : "";
                    var description = root.TryGetProperty("error_description", out var descValue) ? descValue.ToString() : "";
                    if (errorName.Length > 0) detail += ": " + errorName;
                    if (description.Length > 0) detail += " — " + description;
                    if (errorName.Length == 0 && description.Length == 0) detail += ": " + responseText.Trim()[..Math.Min(500, responseText.Trim().Length)];
                }
                catch { if (responseText.Trim().Length > 0) detail += ": " + responseText.Trim()[..Math.Min(500, responseText.Trim().Length)]; }
                throw new InvalidOperationException("Trakt token exchange failed (" + detail + "). Redirect URI sent: " + redirect + ". Check the exact URI registered in your Trakt app.");
            }
            using var document = JsonDocument.Parse(responseText);
            if (!document.RootElement.TryGetProperty("access_token", out var token))
                throw new InvalidOperationException("Trakt did not return an access token.");
            traktToken.Text = token.GetString() ?? "";
            await SaveAndTestAsync();
        }
        catch (OperationCanceledException)
        {
            MessageBox.Show(this, "The Trakt authorization timed out. Choose Connect Trakt (PKCE) to try again.", "Authorization timed out", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Trakt authorization failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { connectTraktButton.Enabled = true; UseWaitCursor = false; }
    }

    static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    static async Task<Dictionary<string, string>> ReadCallbackAsync(TcpClient client, int port, CancellationToken cancellationToken)
    {
        var stream = client.GetStream();
        using var request = new MemoryStream();
        var buffer = new byte[1];
        while (request.Length < 16384)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, 1), cancellationToken);
            if (read == 0) break;
            request.WriteByte(buffer[0]);
            if (request.Length >= 4)
            {
                var data = request.GetBuffer(); var n = (int)request.Length;
                if (data[n - 4] == 13 && data[n - 3] == 10 && data[n - 2] == 13 && data[n - 1] == 10) break;
            }
        }
        var line = Encoding.ASCII.GetString(request.ToArray()).Split("\r\n", StringSplitOptions.None).FirstOrDefault() ?? "";
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var queryValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (parts.Length >= 2 && Uri.TryCreate($"http://127.0.0.1:{port}" + parts[1], UriKind.Absolute, out var uri))
            foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var keyValue = pair.Split('=', 2);
                queryValues[Uri.UnescapeDataString(keyValue[0].Replace('+', ' '))] = keyValue.Length > 1 ? Uri.UnescapeDataString(keyValue[1].Replace('+', ' ')) : "";
            }
        var html = "<html><body><h2>Trakt authorization received</h2><p>Return to Plex Watch History Sync while it finishes connecting.</p></body></html>";
        var bytes = Encoding.UTF8.GetBytes(html);
        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, cancellationToken); await stream.WriteAsync(bytes, cancellationToken); await stream.FlushAsync(cancellationToken);
        return queryValues;
    }

    async Task<List<WatchRecord>> ReadPlexAsync()
    {
        var url = Value(plexUrl).TrimEnd('/');
        if (!Uri.TryCreate(url, UriKind.Absolute, out _)) throw new InvalidOperationException("Enter a valid Plex server URL.");
        if (Value(plexToken).Length == 0) throw new InvalidOperationException("Enter your Plex token.");
        var all = new List<WatchRecord>();
        const int pageSize = 100;
        for (var offset = 0; ;)
        {
            var query = $"?sort=viewedAt%3Aasc&X-Plex-Container-Start={offset}&X-Plex-Container-Size={pageSize}";
            if (Value(plexAccount).Length > 0) query += "&accountID=" + Uri.EscapeDataString(Value(plexAccount));
            using var request = new HttpRequestMessage(HttpMethod.Get, url + "/status/sessions/history/all" + query);
            request.Headers.TryAddWithoutValidation("X-Plex-Token", Value(plexToken));
            request.Headers.TryAddWithoutValidation("X-Plex-Client-Identifier", "plex-watch-sync-gui");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await http.SendAsync(request);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var container = document.RootElement.GetProperty("MediaContainer");
            var records = container.TryGetProperty("Metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Array
                ? metadata.EnumerateArray().ToList() : new List<JsonElement>();
            var total = container.TryGetProperty("totalSize", out var size) ? size.GetInt32() : records.Count;
            foreach (var item in records)
            {
                string Get(string name) => item.TryGetProperty(name, out var p) ? p.ToString() : "";
                var guids = new List<string>();
                if (item.TryGetProperty("Guid", out var guidArray) && guidArray.ValueKind == JsonValueKind.Array)
                    foreach (var entry in guidArray.EnumerateArray())
                        if (entry.TryGetProperty("id", out var id)) guids.Add(id.GetString() ?? "");
                if (Get("guid") is { Length: > 0 } primary) guids.Add(primary);
                var historyKey = Get("historyKey");
                if (historyKey.Length == 0) historyKey = Get("ratingKey") + ":" + Get("viewedAt");
                long.TryParse(Get("viewedAt"), out var viewed);
                int? AsNullableInt(string name) => int.TryParse(Get(name), out var value) ? value : null;
                all.Add(new WatchRecord { Key = historyKey, RatingKey = Get("ratingKey"), Type = Get("type"), Title = Get("title"), ViewedAt = viewed,
                    Guid = Get("guid"), Guids = guids, GrandparentGuid = Get("grandparentGuid"),
                    GrandparentRatingKey = Get("grandparentRatingKey"), GrandparentTitle = Get("grandparentTitle"),
                    Season = AsNullableInt("parentIndex"), Episode = AsNullableInt("index") });
            }
            offset += records.Count;
            if (records.Count == 0 || offset >= total) break;
        }
        await EnrichHistoryAsync(all);
        return all;
    }

    async Task EnrichHistoryAsync(List<WatchRecord> records)
    {
        using var throttle = new SemaphoreSlim(8);
        var cache = new ConcurrentDictionary<string, Lazy<Task<PlexMetadata?>>>(StringComparer.Ordinal);
        Task<PlexMetadata?> GetMetadata(string ratingKey) => cache.GetOrAdd(ratingKey,
            key => new Lazy<Task<PlexMetadata?>>(() => FetchMetadataAsync(key))).Value;

        await Task.WhenAll(records.Select(async record =>
        {
            if (string.IsNullOrWhiteSpace(record.RatingKey)) return;
            await throttle.WaitAsync();
            try
            {
                var metadata = await GetMetadata(record.RatingKey);
                if (metadata == null) return;
                record.Guid ??= metadata.Guid;
                record.Guids = record.Guids.Concat(metadata.Guids).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                record.GrandparentGuid ??= metadata.GrandparentGuid;
                record.GrandparentRatingKey ??= metadata.GrandparentRatingKey;
                record.GrandparentTitle ??= metadata.GrandparentTitle;
                record.Season ??= metadata.Season; record.Episode ??= metadata.Episode;
                record.ViewCount ??= metadata.ViewCount;
                if (record.Type == "episode" && !string.IsNullOrWhiteSpace(record.GrandparentRatingKey))
                {
                    var show = await GetMetadata(record.GrandparentRatingKey!);
                    if (show != null)
                    {
                        record.GrandparentGuid ??= show.Guid;
                        record.GrandparentGuids = record.GrandparentGuids.Concat(show.Guids).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    }
                }
            }
            finally { throttle.Release(); }
        }));
    }

    async Task<PlexMetadata?> FetchMetadataAsync(string ratingKey)
    {
        var url = Value(plexUrl).TrimEnd('/');
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"{url}/library/metadata/{Uri.EscapeDataString(ratingKey)}?includeGuids=1");
        request.Headers.TryAddWithoutValidation("X-Plex-Token", Value(plexToken));
        request.Headers.TryAddWithoutValidation("X-Plex-Client-Identifier", "plex-watch-sync-gui");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await http.SendAsync(request);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (!document.RootElement.TryGetProperty("MediaContainer", out var container) ||
            !container.TryGetProperty("Metadata", out var metadataArray) || metadataArray.ValueKind != JsonValueKind.Array || metadataArray.GetArrayLength() == 0)
            return null;
        var item = metadataArray[0];
        string? Get(string name) => item.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;
        int? GetInt(string name) => int.TryParse(Get(name), out var value) ? value : null;
        var guids = new List<string>();
        if (item.TryGetProperty("Guid", out var guidArray) && guidArray.ValueKind == JsonValueKind.Array)
            foreach (var entry in guidArray.EnumerateArray())
                if (entry.TryGetProperty("id", out var id)) guids.Add(id.GetString() ?? "");
        return new PlexMetadata { Guid = Get("guid"), Guids = guids, GrandparentGuid = Get("grandparentGuid"),
            GrandparentRatingKey = Get("grandparentRatingKey"), GrandparentTitle = Get("grandparentTitle"),
            Season = GetInt("parentIndex"), Episode = GetInt("index"), ViewCount = GetInt("viewCount") };
    }

    async Task PreviewAsync()
    {
        SetPreviewReady(false); preview.Items.Clear(); plan.Clear(); AppendLog("Plex history preview started."); Busy(true, "Reading Plex history…");
        try
        {
            state = LoadState();
            var all = await ReadPlexAsync();
            AppendLog("Plex history loaded.", $"Records: {all.Count}; films: {all.Count(r => r.Type == "movie")}; episodes: {all.Count(r => r.Type == "episode")}.");
            var migrated = false;
            foreach (var record in all.Where(r => r.ViewCount > 0))
            {
                if (state.trakt_synced.Contains(record.Key) && !state.trakt_records.ContainsKey(record.Key)) { state.trakt_records[record.Key] = record; migrated = true; }
                if (state.letterboxd_synced.Contains(record.Key) && !state.letterboxd_records.ContainsKey(record.Key)) { state.letterboxd_records[record.Key] = record; migrated = true; }
            }
            if (migrated) { SaveState(); AppendLog("Removal tracking initialized for currently watched synced items.", "Previously synced records that Plex already reports as unwatched cannot be safely backfilled, so they are left untouched."); }
            var traktConfigured = Value(traktClient).Length > 0 && Value(traktToken).Length > 0;
            var letterboxdConfigured = Value(letterboxdToken).Length > 0;
            var alreadyTrakt = 0; var alreadyLetterboxd = 0; var skippedTrakt = 0; var skippedLetterboxd = 0; var unmatched = 0;
            foreach (var item in all)
            {
                var matchable = false;
                if (item.Type == "movie")
                {
                    var id = item.Ids.GetValueOrDefault("tmdb") ?? item.Ids.GetValueOrDefault("imdb");
                    if (id != null)
                    {
                        matchable = true;
                        if (state.letterboxd_synced.Contains(item.Key))
                        {
                            if (!state.letterboxd_records.ContainsKey(item.Key) || item.ViewCount != 0) alreadyLetterboxd++;
                        }
                        else if (state.letterboxd_removed.Contains(item.Key) && item.ViewCount.GetValueOrDefault() <= 0) { }
                        else if (letterboxdConfigured) AddPreview("Letterboxd", item.Detail, item.DateText, id, item);
                        else skippedLetterboxd++;
                    }
                }
                var traktId = item.Type == "episode"
                    ? item.ShowIds.GetValueOrDefault("tmdb") ?? item.ShowIds.GetValueOrDefault("imdb") ?? item.ShowIds.GetValueOrDefault("tvdb")
                    : item.Type == "movie" ? item.Ids.GetValueOrDefault("tmdb") ?? item.Ids.GetValueOrDefault("imdb") : null;
                var completeEpisode = item.Type != "episode" || (item.Season.HasValue && item.Episode.HasValue);
                if (traktId != null && completeEpisode && (item.Type == "movie" || item.Type == "episode"))
                {
                    matchable = true;
                    if (state.trakt_synced.Contains(item.Key))
                    {
                        if (!state.trakt_records.ContainsKey(item.Key) || item.ViewCount != 0) alreadyTrakt++;
                    }
                    else if (state.trakt_removed.Contains(item.Key) && item.ViewCount.GetValueOrDefault() <= 0) { }
                    else if (traktConfigured) AddPreview("Trakt", item.Detail, item.DateText, traktId, item);
                    else skippedTrakt++;
                }
                if (!matchable) unmatched++;
            }
            var removals = await AddUnwatchedPreviewAsync(all, traktConfigured, letterboxdConfigured);
            var skippedNote = string.Join("; ", new[] {
                skippedTrakt > 0 ? $"Trakt skipped for {skippedTrakt} items (client ID and access token not both set)" : null,
                skippedLetterboxd > 0 ? $"Letterboxd skipped for {skippedLetterboxd} films (no access token)" : null
            }.Where(note => note != null));
            if (plan.Count == 0) status.Text = $"Plex history: {all.Count} records. Already synced — Trakt: {alreadyTrakt}, Letterboxd: {alreadyLetterboxd}; unmatched: {unmatched}. {skippedNote}. No updates for configured services.";
            else { status.Text = $"Preview ready: {plan.Count} destination updates from {all.Count} Plex history records." + (skippedNote.Length > 0 ? " " + skippedNote + "." : ""); SetPreviewReady(true); }
            AppendLog(plan.Count == 0 ? "Preview finished with no updates." : "Preview is ready.", $"Destination updates: {plan.Count}; removals: {removals}; already synced in Trakt: {alreadyTrakt}; already synced in Letterboxd: {alreadyLetterboxd}; unmatched: {unmatched}; {skippedNote}");
        }
        catch (Exception ex) { AppendLog("Plex history preview failed.", FriendlyError(ex), "ERROR"); MessageBox.Show(this, ex.Message, "Could not preview", MessageBoxButtons.OK, MessageBoxIcon.Error); status.Text = "Preview failed."; }
        finally { previewButton.Enabled = true; UseWaitCursor = false; }
    }

    void AddPreview(string destination, string title, string date, string id, WatchRecord record, bool remove = false, string? traktHistoryId = null)
    {
        var row = new ListViewItem(remove ? $"Remove from {destination}" : destination);
        row.SubItems.Add(remove ? "Remove watched status: " + title : title);
        row.SubItems.Add(remove ? "Unwatched in Plex" : date); row.SubItems.Add(id);
        row.Tag = record; row.BackColor = destination == "Letterboxd" ? Color.FromArgb(255, 249, 229) : Color.FromArgb(235, 246, 255);
        if (remove) row.BackColor = Color.FromArgb(255, 232, 232);
        preview.Items.Add(row); plan.Add(new PreviewChange { Destination = destination, Remove = remove, Record = record, TraktHistoryId = traktHistoryId });
    }

    async Task<int> AddUnwatchedPreviewAsync(List<WatchRecord> currentHistory, bool traktConfigured, bool letterboxdConfigured)
    {
        var currentByKey = currentHistory.GroupBy(r => r.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var currentCounts = currentHistory.Where(r => !string.IsNullOrWhiteSpace(r.RatingKey) && r.ViewCount.HasValue)
            .GroupBy(r => r.RatingKey, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().ViewCount, StringComparer.Ordinal);
        var tracked = new List<(string Destination, WatchRecord Snapshot)>();
        if (traktConfigured)
            tracked.AddRange(state.trakt_records.Where(pair => state.trakt_synced.Contains(pair.Key) && !state.trakt_removed.Contains(pair.Key) && pair.Value.ViewCount > 0)
                .Select(pair => ("Trakt", pair.Value)));
        if (letterboxdConfigured)
            tracked.AddRange(state.letterboxd_records.Where(pair => state.letterboxd_synced.Contains(pair.Key) && !state.letterboxd_removed.Contains(pair.Key) && pair.Value.ViewCount > 0 && pair.Value.Type == "movie")
                .Select(pair => ("Letterboxd", pair.Value)));

        var needFetch = tracked.Select(pair => pair.Snapshot.RatingKey).Where(key => !string.IsNullOrWhiteSpace(key) && !currentCounts.ContainsKey(key))
            .Distinct(StringComparer.Ordinal).ToList();
        var fetched = new ConcurrentDictionary<string, PlexMetadata?>(StringComparer.Ordinal);
        using (var throttle = new SemaphoreSlim(8))
        {
            await Task.WhenAll(needFetch.Select(async key =>
            {
                await throttle.WaitAsync();
                try { fetched[key] = await FetchMetadataAsync(key); }
                finally { throttle.Release(); }
            }));
        }

        int? CurrentCount(WatchRecord snapshot)
        {
            if (currentByKey.TryGetValue(snapshot.Key, out var current) && current.ViewCount.HasValue) return current.ViewCount;
            if (!string.IsNullOrWhiteSpace(snapshot.RatingKey) && currentCounts.TryGetValue(snapshot.RatingKey, out var count)) return count;
            return !string.IsNullOrWhiteSpace(snapshot.RatingKey) && fetched.TryGetValue(snapshot.RatingKey, out var metadata) ? metadata?.ViewCount : null;
        }

        var removals = tracked.Where(pair => CurrentCount(pair.Snapshot) == 0)
            .GroupBy(pair => pair.Destination == "Trakt"
                ? "Trakt|" + pair.Snapshot.Key
                : "Letterboxd|" + (pair.Snapshot.RatingKey.Length > 0 ? pair.Snapshot.RatingKey : pair.Snapshot.Key), StringComparer.Ordinal)
            .Select(group => group.First()).ToList();
        var added = 0;
        foreach (var pair in removals)
        {
            var record = currentByKey.GetValueOrDefault(pair.Snapshot.Key) ?? pair.Snapshot;
            var matchId = pair.Destination == "Letterboxd"
                ? record.Ids.GetValueOrDefault("tmdb") ?? record.Ids.GetValueOrDefault("imdb")
                : record.Type == "episode"
                    ? record.ShowIds.GetValueOrDefault("tmdb") ?? record.ShowIds.GetValueOrDefault("imdb") ?? record.ShowIds.GetValueOrDefault("tvdb")
                    : record.Ids.GetValueOrDefault("tmdb") ?? record.Ids.GetValueOrDefault("imdb");
            var valid = matchId != null && (pair.Destination != "Trakt" || (record.Type != "episode" || (record.Season.HasValue && record.Episode.HasValue)));
            if (!valid) continue;
            string? historyId = null;
            if (pair.Destination == "Trakt")
            {
                try { historyId = await FindTraktHistoryEventIdAsync(record); }
                catch (Exception ex) { AppendLog("Could not check a Trakt history item for removal.", FriendlyError(ex), "WARN"); }
                if (historyId == null)
                {
                    AppendLog("No matching Trakt history play was found for a removal candidate.", $"Plex event timestamp: {record.DateText}; this item was not added to the removal preview.", "WARN");
                    continue;
                }
            }
            AddPreview(pair.Destination, record.Detail, record.DateText,
                historyId == null ? matchId! : "Trakt event " + historyId, record, remove: true, traktHistoryId: historyId);
            added++;
        }
        return added;
    }

    async Task ApplyAsync()
    {
        if (plan.Count == 0) return;
        var needsTrakt = plan.Any(change => change.Destination == "Trakt");
        var needsLetterboxd = plan.Any(change => change.Destination == "Letterboxd");
        var missing = new List<string>();
        if (needsTrakt && Value(traktClient).Length == 0) missing.Add("Trakt client ID");
        if (needsTrakt && Value(traktToken).Length == 0) missing.Add("Trakt access token (use Connect Trakt)");
        if (needsLetterboxd && Value(letterboxdToken).Length == 0) missing.Add("Letterboxd access token");
        if (missing.Count > 0)
        { MessageBox.Show(this, "Before applying this preview, add the following in Settings:\n\n• " + string.Join("\n• ", missing), "Missing service details", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
        var uniqueKeys = plan.Select(change => change.Record.Key).Distinct().Count();
        var traktRemovals = plan.Where(change => change.Destination == "Trakt" && change.Remove).ToList();
        var letterboxdRemovals = plan.Where(change => change.Destination == "Letterboxd" && change.Remove).ToList();
        var confirm = $"Apply the {plan.Count} changes shown in the preview ({uniqueKeys} Plex history entries)?";
        if (traktRemovals.Count > 0) confirm += "\n\nTrakt removals delete only the matching watch-history plays.";
        if (letterboxdRemovals.Count > 0) confirm += "\n\nLetterboxd removals clear the film's watched flag. Letterboxd may reject this if a diary entry, rating, or review exists.";
        if (MessageBox.Show(this, confirm, "Confirm sync", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        AppendLog("Applying the reviewed preview.", $"Destination rows: {plan.Count}; Trakt selected: {needsTrakt}; Letterboxd selected: {needsLetterboxd}.");
        Busy(true, "Applying previewed changes…");
        try
        {
            state = LoadState();
            var traktRecords = plan.Where(change => change.Destination == "Trakt" && !change.Remove)
                .Select(change => change.Record).Where(r => !state.trakt_synced.Contains(r.Key) && TraktIds(r).Count > 0)
                .GroupBy(r => r.Key).Select(g => g.First()).ToList();
            if (traktRecords.Count > 0)
            {
                var body = new Dictionary<string, List<object>>();
                var movies = new List<object>(); var episodes = new List<object>();
                foreach (var r in traktRecords)
                {
                    var ids = TraktIds(r);
                    var entry = new Dictionary<string, object> { ["watched_at"] = DateTimeOffset.FromUnixTimeSeconds(r.ViewedAt).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), ["ids"] = ids };
                    if (r.Type == "movie") movies.Add(entry);
                    else if (r.Season.HasValue && r.Episode.HasValue) { entry["season"] = r.Season.Value; entry["number"] = r.Episode.Value; episodes.Add(entry); }
                }
                if (movies.Count > 0) body["movies"] = movies;
                if (episodes.Count > 0) body["episodes"] = episodes;
                using var request = new HttpRequestMessage(HttpMethod.Post, TraktApi + "/sync/history") { Content = JsonContent.Create(body) };
                request.Headers.TryAddWithoutValidation("trakt-api-version", "2");
                request.Headers.TryAddWithoutValidation("trakt-api-key", Value(traktClient));
                request.Headers.UserAgent.ParseAdd("PlexWatchSync/1.1.0");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Value(traktToken));
                using var response = await http.SendAsync(request); response.EnsureSuccessStatusCode();
                foreach (var r in traktRecords)
                {
                    state.trakt_synced.Add(r.Key); state.trakt_removed.Remove(r.Key); state.trakt_records[r.Key] = r;
                }
                SaveState();
            }
            if (traktRemovals.Count > 0)
            {
                var eventIds = traktRemovals.Select(change => long.TryParse(change.TraktHistoryId, out var id) ? id : (long?)null)
                    .Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToList();
                if (eventIds.Count == 0) throw new InvalidOperationException("Trakt removal was not sent because the preview did not contain valid history event IDs.");
                using var request = new HttpRequestMessage(HttpMethod.Post, TraktApi + "/sync/history/remove") { Content = JsonContent.Create(new { ids = eventIds }) };
                request.Headers.TryAddWithoutValidation("trakt-api-version", "2");
                request.Headers.TryAddWithoutValidation("trakt-api-key", Value(traktClient));
                request.Headers.UserAgent.ParseAdd("PlexWatchSync/1.1.0");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Value(traktToken));
                using var response = await http.SendAsync(request); response.EnsureSuccessStatusCode();
                foreach (var change in traktRemovals)
                {
                    state.trakt_synced.Remove(change.Record.Key);
                    state.trakt_removed.Add(change.Record.Key);
                }
                SaveState();
            }
            var letterboxdRecords = plan.Where(change => change.Destination == "Letterboxd" && !change.Remove)
                .Select(change => change.Record).Where(r => r.Type == "movie" && !state.letterboxd_synced.Contains(r.Key))
                .GroupBy(r => r.Key).Select(g => g.First()).ToList();
            foreach (var r in letterboxdRecords)
            {
                var ids = r.Ids;
                var id = ids.TryGetValue("tmdb", out var tmdb) ? "tmdb:" + tmdb : "imdb:" + ids["imdb"];
                var pathId = Uri.EscapeDataString(id).Replace("%3A", ":", StringComparison.OrdinalIgnoreCase);
                using var request = new HttpRequestMessage(HttpMethod.Patch, $"{LetterboxdApi}/film/{pathId}/me")
                { Content = JsonContent.Create(new { watched = true }) };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Value(letterboxdToken));
                using var response = await http.SendAsync(request); response.EnsureSuccessStatusCode();
                state.letterboxd_synced.Add(r.Key); state.letterboxd_removed.Remove(r.Key); state.letterboxd_records[r.Key] = r; SaveState();
            }
            var letterboxdRemovedCount = 0;
            foreach (var group in letterboxdRemovals.GroupBy(change => LetterboxdFilmId(change.Record), StringComparer.Ordinal))
            {
                var record = group.First().Record;
                var id = group.Key;
                var pathId = Uri.EscapeDataString(id).Replace("%3A", ":", StringComparison.OrdinalIgnoreCase);
                using var request = new HttpRequestMessage(HttpMethod.Patch, $"{LetterboxdApi}/film/{pathId}/me")
                { Content = JsonContent.Create(new { watched = false }) };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Value(letterboxdToken));
                using var response = await http.SendAsync(request);
                response.EnsureSuccessStatusCode();
                var responseText = await response.Content.ReadAsStringAsync();
                if (responseText.Length > 0)
                {
                    using var responseDoc = JsonDocument.Parse(responseText);
                    if (responseDoc.RootElement.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var message in messages.EnumerateArray())
                            if (message.TryGetProperty("code", out var code) && code.ToString().Contains("UnableToRemoveWatch", StringComparison.OrdinalIgnoreCase))
                                throw new InvalidOperationException(message.TryGetProperty("title", out var title) ? title.ToString() : "Letterboxd could not clear the watched status. A diary entry, rating, or review may still exist.");
                    }
                }
                foreach (var entry in state.letterboxd_records.Where(pair => LetterboxdFilmId(pair.Value) == id).ToList())
                {
                    state.letterboxd_synced.Remove(entry.Key); state.letterboxd_removed.Add(entry.Key);
                }
                foreach (var change in group)
                {
                    state.letterboxd_synced.Remove(change.Record.Key); state.letterboxd_removed.Add(change.Record.Key);
                }
                SaveState(); letterboxdRemovedCount++;
            }
            SetPreviewReady(false);
            status.Text = $"Applied {traktRecords.Count} Trakt additions, {traktRemovals.Count} Trakt removals, {letterboxdRecords.Count} Letterboxd additions, and {letterboxdRemovedCount} Letterboxd removals.";
            AppendLog("Sync completed.", status.Text);
            MessageBox.Show(this, status.Text, "Sync complete", MessageBoxButtons.OK, MessageBoxIcon.Information);
            await PreviewAsync();
        }
        catch (Exception ex) { AppendLog("Sync stopped after an error.", FriendlyError(ex) + " Successfully completed items are saved in the local state file.", "ERROR"); MessageBox.Show(this, ex.Message, "Sync failed", MessageBoxButtons.OK, MessageBoxIcon.Error); status.Text = "Sync stopped. Successfully completed items are saved in the state file."; }
        finally { previewButton.Enabled = true; UseWaitCursor = false; if (plan.Count == 0) SetPreviewReady(false); }
    }

    static Dictionary<string, string> TraktIds(WatchRecord r)
    {
        var ids = r.Type == "episode" ? r.ShowIds : r.Ids;
        return ids.Where(p => p.Key is "tmdb" or "imdb" or "tvdb").ToDictionary(p => p.Key, p => p.Value);
    }

    static string LetterboxdFilmId(WatchRecord record)
    {
        var ids = record.Ids;
        return ids.TryGetValue("tmdb", out var tmdb) ? "tmdb:" + tmdb : ids.TryGetValue("imdb", out var imdb) ? "imdb:" + imdb : "";
    }
}


