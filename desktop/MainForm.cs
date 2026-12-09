using System.Diagnostics;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace TrafficViewer;

enum Health { Connecting, Good, Paused, Bad }

/// <summary>
/// The window: header figures over the device table. It only displays; the
/// server does the polling and storage, and this follows its live feed.
/// </summary>
sealed class MainForm : Form
{
    const string AppName = "Squire's Live Traffic Monitor";
    const int SnapshotAfterTicks = 3;
    const int SideBySideFromWidth = 720;        // narrower than this, the graph goes under the table
    static readonly int[] GraphMinutes = { 1, 2, 3, 4, 5, 10, 20, 30 };   // the server keeps 30 minutes per second
    static readonly int[] AverageChoices = { 0, 1, 2, 3, 5, 10, 15, 30 };   // seconds; 0 = as dashboard, 1 = off
    static readonly (SortBy Mode, string Name)[] SortChoices =
    {
        (SortBy.Total, "data transferred"), (SortBy.Speed, "speed, up and down combined"),
        (SortBy.Download, "download speed"), (SortBy.Upload, "upload speed"),
    };

    readonly ViewerSettings settings;
    readonly string? snapshotPath;
    readonly bool transient;            // a demo or test run: nothing about it is saved to the settings file
    readonly bool snapshotPaused;       // test aid: press "Pause graph" just before the snapshot
    readonly TrafficState state = new();
    FeedClient feed;                    // replaced when the server address is changed
    CancellationTokenSource stop = new();
    readonly ToolStrip toolbar = new()
    {
        Dock = DockStyle.Top, GripStyle = ToolStripGripStyle.Hidden, BackColor = Theme.Surface,
        ForeColor = Theme.Text, Renderer = new ToolbarRenderer(),
        Padding = new Padding(6, 2, 6, 2),
    };
    readonly ToolStripDropDownButton graphButton = new("Graph")
    {
        DisplayStyle = ToolStripItemDisplayStyle.Text, ForeColor = Theme.Text,
        ToolTipText = "How much time the graph covers.",
    };
    readonly ToolStripDropDownButton averageButton = new("Average")
    {
        DisplayStyle = ToolStripItemDisplayStyle.Text, ForeColor = Theme.Text,
        ToolTipText = "How many seconds each speed and graph point is averaged over. More is smoother; off shows every second as it is.",
    };
    readonly ToolStripDropDownButton sortButton = new("Sort")
    {
        DisplayStyle = ToolStripItemDisplayStyle.Text, ForeColor = Theme.Text,
        ToolTipText = "The order of the device list. Colours always follow data transferred this month.",
    };
    readonly ToolStripButton activeButton = new("Active only")
    {
        DisplayStyle = ToolStripItemDisplayStyle.Text, ForeColor = Theme.Text, CheckOnClick = true,
        ToolTipText = "List only the devices moving traffic right now. A device stays for a few seconds after it " +
                      "goes quiet. Nothing is removed: click again to see every device.",
    };
    readonly ToolStripButton pauseButton = new("Pause graph")
    {
        DisplayStyle = ToolStripItemDisplayStyle.Text, ForeColor = Theme.Text, CheckOnClick = true,
        Tag = ToolbarRenderer.AlertTag,
        ToolTipText = "Hold the graph still so you can look at it. The monitor keeps recording, the table and " +
                      "header keep updating, and the graph catches up when you resume.",
    };
    readonly HeaderView header = new() { Dock = DockStyle.Top };
    readonly TableView table = new() { Dock = DockStyle.Fill };
    readonly GraphView graph = new() { Dock = DockStyle.Fill };
    // Table and graph share the window, with a divider the user can drag.
    readonly SplitContainer split = new() { Dock = DockStyle.Fill, BackColor = Theme.Page, SplitterWidth = 5 };
    bool fetchingNames;
    bool userMovingDivider;             // set while the user drags the divider
    int liveTicks;

    public MainForm(ViewerSettings settings, string? snapshotPath, bool snapshotPaused = false, bool demo = false)
    {
        this.snapshotPaused = snapshotPaused;
        transient = demo || snapshotPath is not null;
        this.settings = settings;
        this.snapshotPath = snapshotPath;
        feed = new FeedClient(settings.Server);

        Text = demo ? AppName + " (demo data)" : AppName;
        Icon = AppIcon.Value;
        Font = new Font("Segoe UI", 9f);
        BackColor = Theme.Page;
        ForeColor = Theme.Text;
        MinimumSize = new Size(280, 170);
        Size = new Size(settings.Width, settings.Height);
        if (settings.Left != int.MinValue)
        {
            // Only reuse the saved position if it is still on a connected screen.
            var wanted = new Rectangle(settings.Left, settings.Top, settings.Width, settings.Height);
            if (Screen.AllScreens.Any(screen => screen.WorkingArea.IntersectsWith(wanted)))
            {
                StartPosition = FormStartPosition.Manual;
                Bounds = wanted;
            }
        }
        TopMost = settings.AlwaysOnTop;

        // Docking is laid out from the last control added to the first, so the
        // toolbar claims the top edge, the header the next strip, and the table
        // and graph fill what is left.
        split.Panel1.Controls.Add(table);
        split.Panel2.Controls.Add(graph);
        split.Panel1MinSize = split.Panel2MinSize = 60;
        // SplitterMoved also fires when the control rearranges itself during
        // layout; SplitterMoving fires only for a move the user is making.
        split.SplitterMoving += (_, _) => userMovingDivider = true;
        split.SplitterMoved += (_, _) => RememberSplit();
        table.DeviceClicked += ip => _ = ToggleIgnoredAsync(ip);
        table.ColumnWidthsChanged += () => settings.ColumnWidths = table.CustomWidths;
        Controls.Add(split);
        Controls.Add(header);
        BuildToolbar();
        Controls.Add(toolbar);

        ApplyTheme();
        feed = Connect();
    }

    /// <summary>
    /// Put the current <see cref="Theme"/> on everything that holds a colour of
    /// its own. The table, graph and header read the theme each time they
    /// paint, so they only need their background set and a redraw.
    /// </summary>
    void ApplyTheme()
    {
        BackColor = split.BackColor = Theme.Page;
        ForeColor = Theme.Text;
        toolbar.BackColor = header.BackColor = table.BackColor = graph.BackColor = Theme.Surface;
        toolbar.ForeColor = Theme.Text;
        foreach (ToolStripItem item in toolbar.Items)
            item.ForeColor = Theme.Text;
        foreach (var list in new[] { graphButton, averageButton, sortButton })
            foreach (ToolStripItem item in list.DropDownItems)
                item.ForeColor = Theme.Text;
        if (pauseButton.Checked)
            pauseButton.ForeColor = Theme.OnWarning;
        ApplyTitleBar();
        Invalidate(true);
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    const int DwmUseImmersiveDarkMode = 20;     // Windows 10 2004 and later

    /// <summary>
    /// Ask Windows for a dark or light title bar to match the theme. This is a
    /// request: older Windows versions and custom desktop themes ignore it, so
    /// a failure is not an error.
    /// </summary>
    void ApplyTitleBar()
    {
        if (!IsHandleCreated)
            return;
        int dark = Theme.Light ? 0 : 1;
        _ = DwmSetWindowAttribute(Handle, DwmUseImmersiveDarkMode, ref dark, sizeof(int));
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyTitleBar();
    }

    /// <summary>
    /// The strip across the top of the window. Left: drop-downs for how much
    /// time the graph covers and how much the figures are averaged, then the
    /// pause button. Right: this viewer's settings, and shortcuts that open
    /// the web dashboard's pages in the browser.
    /// </summary>
    void BuildToolbar()
    {
        // The product name leads the toolbar, as it does on the web pages.
        toolbar.Items.Add(new ToolStripLabel(AppName)
        {
            Font = new Font(Font, FontStyle.Bold), ForeColor = Theme.Text, Margin = new Padding(0, 1, 8, 2),
        });
        graphButton.DropDown.Renderer = toolbar.Renderer;
        foreach (int minutes in GraphMinutes)
        {
            var item = new ToolStripMenuItem { ForeColor = Theme.Text, Tag = minutes };
            item.Click += (_, _) =>
            {
                settings.GraphSeconds = minutes * 60;
                ShowGraphChoice();
                Render();
            };
            graphButton.DropDownItems.Add(item);
        }
        ShowGraphChoice();
        toolbar.Items.Add(graphButton);
        averageButton.DropDown.Renderer = toolbar.Renderer;
        foreach (int seconds in AverageChoices)
        {
            var item = new ToolStripMenuItem { ForeColor = Theme.Text, Tag = seconds };
            item.Click += (_, _) =>
            {
                settings.AverageSeconds = seconds;
                ShowAverageChoice();
                Render();
            };
            averageButton.DropDownItems.Add(item);
        }
        toolbar.Items.Add(averageButton);
        sortButton.DropDown.Renderer = toolbar.Renderer;
        foreach (var (mode, _) in SortChoices)
        {
            var item = new ToolStripMenuItem { ForeColor = Theme.Text, Tag = mode };
            item.Click += (_, _) =>
            {
                settings.Sort = mode;
                ShowSortChoice();
                Render();
            };
            sortButton.DropDownItems.Add(item);
        }
        ShowSortChoice();
        toolbar.Items.Add(sortButton);
        activeButton.Checked = settings.ActiveOnly;
        activeButton.CheckedChanged += (_, _) =>
        {
            settings.ActiveOnly = activeButton.Checked;
            Render();
        };
        toolbar.Items.Add(activeButton);
        toolbar.Items.Add(new ToolStripSeparator());

        pauseButton.CheckedChanged += (_, _) =>
        {
            // Amber with dark text while paused, so it cannot be overlooked.
            pauseButton.Text = pauseButton.Checked ? "Graph paused · resume" : "Pause graph";
            pauseButton.ForeColor = pauseButton.Checked ? Theme.OnWarning : Theme.Text;
            Render();                       // on resume, draw everything that arrived meanwhile
        };
        toolbar.Items.Add(pauseButton);

        // Right-aligned items are placed from the right edge inwards, so the
        // first one added here ends up furthest right.
        void AddRight(string text, string tip, Action action)
        {
            var button = new ToolStripButton(text)
            {
                DisplayStyle = ToolStripItemDisplayStyle.Text, ForeColor = Theme.Text,
                Alignment = ToolStripItemAlignment.Right, ToolTipText = tip,
            };
            button.Click += (_, _) => action();
            toolbar.Items.Add(button);
        }
        AddRight("Settings…", "This window's settings", OpenSettings);
        toolbar.Items.Add(new ToolStripSeparator { Alignment = ToolStripItemAlignment.Right });
        AddRight("Web settings", "Open the dashboard's settings page in the browser", () => OpenInBrowser("/settings"));
        AddRight("History", "Open the history page in the browser", () => OpenInBrowser("/history"));
        AddRight("Dashboard", "Open the live dashboard in the browser", () => OpenInBrowser("/"));
    }

    /// <summary>Show the sort order on its toolbar button and mark it in the list.</summary>
    void ShowSortChoice()
    {
        sortButton.Text = "Sort: " + SortChoices.First(choice => choice.Mode == settings.Sort).Name;
        foreach (ToolStripMenuItem item in sortButton.DropDownItems)
        {
            var mode = (SortBy)item.Tag!;
            item.Text = (mode == settings.Sort ? "✓  " : "     ") + SortChoices.First(choice => choice.Mode == mode).Name;
        }
    }

    /// <summary>Show the graph length on its toolbar button and mark it in the list.</summary>
    void ShowGraphChoice()
    {
        graphButton.Text = $"Graph: {settings.GraphSeconds / 60} min";
        // A tick drawn by Windows would be black on the dark list, so the
        // current choice is marked in the text instead (as for averaging).
        foreach (ToolStripMenuItem item in graphButton.DropDownItems)
        {
            int minutes = (int)item.Tag!;
            item.Text = (minutes * 60 == settings.GraphSeconds ? "✓  " : "     ") + (minutes == 1 ? "1 minute" : $"{minutes} minutes");
        }
    }

    /// <summary>
    /// Ignore a device, or stop ignoring it: an ignored device is left out of
    /// the graph, the colours and the header figures, and stays in the table,
    /// marked, so it can be clicked back. The list is the dashboard's own
    /// "ignored" preference, saved on the server, so the web page shows the
    /// same devices ignored the next time it loads.
    /// </summary>
    async Task ToggleIgnoredAsync(string ip)
    {
        var ignored = state.Prefs.Ignored;
        if (!ignored.Remove(ip))
            ignored.Add(ip);
        Render();
        try
        {
            await feed.PostJsonAsync("/api/prefs", JsonSerializer.Serialize(new { ignored }), stop.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            ShowStatus("could not save the ignored devices on the monitor", Health.Bad);
        }
    }

    static string AverageName(int seconds) => seconds == 1 ? "off" : $"{seconds} s";

    /// <summary>
    /// Apply the viewer's averaging choice and show it on the toolbar. Choice 0
    /// follows whatever the dashboard is set to, which is only known once
    /// the feed has connected, so this is called again on every redraw.
    /// </summary>
    void ShowAverageChoice()
    {
        state.AverageOverride = settings.AverageSeconds == 0 ? null : settings.AverageSeconds;
        string Name(int seconds) => seconds == 0 ? $"as dashboard ({AverageName(state.Prefs.AverageSeconds)})" : AverageName(seconds);
        string text = "Average: " + Name(settings.AverageSeconds);
        if (averageButton.Text == text)
            return;
        averageButton.Text = text;
        // A tick drawn by Windows would be black on the dark list, so the
        // current choice is marked in the text instead.
        foreach (ToolStripMenuItem item in averageButton.DropDownItems)
            item.Text = ((int)item.Tag! == settings.AverageSeconds ? "✓  " : "     ") + Name((int)item.Tag!);
    }

    /// <summary>The settings window. Changes apply when it is closed with OK.</summary>
    void OpenSettings()
    {
        using var dialog = new SettingsDialog(settings) { TopMost = TopMost };
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;
        bool serverChanged = dialog.Apply(settings);
        if (!transient)
            settings.Save();
        TopMost = settings.AlwaysOnTop;
        if (Theme.Light != settings.LightTheme)
        {
            Theme.Use(settings.LightTheme);
            ApplyTheme();
        }
        Arrange();
        Render();                           // the "bold above" speed may have changed
        if (serverChanged)
        {
            stop.Cancel();
            stop.Dispose();
            feed.Dispose();
            stop = new CancellationTokenSource();
            feed = Connect();
            StartFeed();
        }
    }

    /// <summary>A feed client for the configured server, wired to this window.</summary>
    FeedClient Connect()
    {
        var client = new FeedClient(settings.Server);
        // After the server address is changed, late events from the old
        // connection are dropped: only the current client may update the window.
        client.Message += doc => Post(() => { if (client == feed) OnMessage(doc); else doc.Dispose(); }, doc);
        client.Problem += text => Post(() => { if (client == feed) ShowStatus(text, Health.Bad); });
        ShowStatus("connecting to " + settings.Server, Health.Connecting);
        return client;
    }

    void StartFeed()
    {
        var (client, token) = (feed, stop.Token);
        _ = Task.Run(() => client.RunAsync(token));
    }

    void OpenInBrowser(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(settings.Server.TrimEnd('/') + path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ShowStatus("could not open the browser", Health.Bad);
        }
    }

    /// <summary>
    /// Run an action on the UI thread. Feed events arrive on a background
    /// thread and may arrive after the window has closed, in which case the
    /// action is dropped and <paramref name="unused"/> is disposed instead.
    /// </summary>
    void Post(Action action, IDisposable? unused = null)
    {
        if (!IsDisposed && IsHandleCreated)
        {
            try
            {
                BeginInvoke(action);
                return;
            }
            catch (InvalidOperationException)
            {
                // The window closed between the check and the call.
            }
        }
        unused?.Dispose();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        table.CustomWidths = settings.ColumnWidths;     // here, not earlier: the widths scale with the display's DPI
        Arrange();
        StartFeed();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        Arrange();
    }

    /// <summary>
    /// Lay out the table and graph for the current window size: side by side
    /// when the window is wide, stacked when it is narrow, keeping the divider
    /// at the share of the space the user last chose.
    /// </summary>
    void Arrange()
    {
        if (!IsHandleCreated || WindowState == FormWindowState.Minimized)
            return;
        split.Panel1Collapsed = !settings.ShowTable;
        split.Panel2Collapsed = !settings.ShowGraph;
        if (!settings.ShowTable || !settings.ShowGraph)
            return;
        // "Vertical" is SplitContainer's name for a vertical divider: panels side by side.
        split.Orientation = split.Width >= LogicalToDeviceUnits(SideBySideFromWidth) ? Orientation.Vertical : Orientation.Horizontal;
        int room = split.Orientation == Orientation.Vertical ? split.Width : split.Height;
        int most = room - split.Panel2MinSize - split.SplitterWidth;
        if (most >= split.Panel1MinSize)
            split.SplitterDistance = Math.Clamp((int)(room * settings.Split), split.Panel1MinSize, most);
    }

    /// <summary>Keep the divider position, as a share of the window, when the user drags it.</summary>
    void RememberSplit()
    {
        if (!userMovingDivider)
            return;
        userMovingDivider = false;
        int room = split.Orientation == Orientation.Vertical ? split.Width : split.Height;
        if (room > 0)
            settings.Split = Math.Clamp((double)split.SplitterDistance / room, 0.1, 0.9);
    }

    void OnMessage(JsonDocument doc)
    {
        using (doc)
        {
            var root = doc.RootElement;
            string? type = root.GetProperty("type").GetString();
            if (type == "status")
            {
                ShowStatus(root.GetProperty("error").GetString() ?? "the monitor reported a problem", Health.Bad);
                return;
            }
            int serverNames = state.Apply(root);
            if (serverNames != state.NamesVersion && !fetchingNames)
                _ = RefreshNamesAsync();
            if (type == "tick")
                liveTicks++;
        }

        if (state.Paused)
            ShowStatus("traffic polling paused", Health.Paused);
        else if (state.Connections is int connections)
            ShowStatus($"{connections} connections · poll {state.PollMs} ms", Health.Good);
        else
            ShowStatus("connected", Health.Good);

        if (snapshotPath is not null && liveTicks == SnapshotAfterTicks)
        {
            if (snapshotPaused)
                pauseButton.Checked = true;     // picture the paused look, with data already on the graph
            SaveSnapshotAndExit(snapshotPath);
        }
    }

    /// <summary>Names and duplicate flags are fetched only when the server says they changed.</summary>
    async Task RefreshNamesAsync()
    {
        fetchingNames = true;
        try
        {
            using var doc = await feed.GetJsonAsync("/api/names", stop.Token);
            state.ApplyNames(doc.RootElement);
            Render();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            // The next message with a newer names version tries again.
        }
        finally
        {
            fetchingNames = false;
        }
    }

    void ShowStatus(string text, Health health)
    {
        header.SetStatus(text, health);
        Render();
    }

    void Render()
    {
        ShowAverageChoice();
        var rows = state.Rows(settings.Sort, settings.BoldAboveKb * 1024.0);
        header.SetFigures(rows, state.PeriodLabel, state.Prefs.Bits);     // always every device
        // "Active only" narrows the list, not the figures: the header and graph still count every device.
        table.HighlightBusy = settings.BoldAboveKb > 0;
        table.EmptyText = settings.ActiveOnly ? "No device is moving traffic right now." : "Waiting for traffic data…";
        table.SetRows(settings.ActiveOnly ? rows.Where(row => state.IsActive(row.Ip)).ToList() : rows, state.Prefs);
        // "Pause graph" only holds the picture still: readings keep arriving
        // and are kept, so nothing is missing when the graph resumes.
        if (!pauseButton.Checked)
            graph.SetData(state.BuildGraph(settings.GraphSeconds), state.Prefs, state.NameOf, settings.GraphSeconds);
    }

    /// <summary>Test aid: a picture of the window, and the table as text beside it.</summary>
    void SaveSnapshotAndExit(string path)
    {
        Update();
        using (var picture = new Bitmap(Width, Height))
        {
            DrawToBitmap(picture, new Rectangle(0, 0, Width, Height));
            picture.Save(path, ImageFormat.Png);
        }
        var text = new StringBuilder();
        text.AppendLine(header.Summary);
        foreach (var row in state.Rows(settings.Sort, settings.BoldAboveKb * 1024.0))
            text.AppendLine(string.Join("\t", row.Ip, row.Name,
                Format.Rate(row.RxSpeed, state.Prefs.Bits), Format.Rate(row.TxSpeed, state.Prefs.Bits),
                Format.Bytes(row.RxTotal), Format.Bytes(row.TxTotal), Format.Bytes(row.Total),
                "slot " + row.Slot.ToString(CultureInfo.InvariantCulture),
                row.Ignored ? "ignored" : "", row.Flagged ? "duplicate" : "", row.Busy ? "bold" : ""));
        File.WriteAllText(Path.ChangeExtension(path, ".txt"), text.ToString());
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        stop.Cancel();
        if (transient)
            return;                         // a demo or test run must not change the real setup
        var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        (settings.Left, settings.Top, settings.Width, settings.Height) = (bounds.Left, bounds.Top, bounds.Width, bounds.Height);
        settings.Save();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            feed.Dispose();
            stop.Dispose();
        }
        base.Dispose(disposing);
    }
}
