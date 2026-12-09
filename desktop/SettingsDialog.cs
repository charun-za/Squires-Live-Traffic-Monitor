namespace TrafficViewer;

/// <summary>
/// This viewer's own settings: which monitor to watch and how the window is
/// laid out. Settings about the traffic itself (units, averaging, ignored
/// devices, blur) belong to the server and are changed in the web dashboard.
/// </summary>
sealed class SettingsDialog : Form
{
    readonly TextBox server = new() { Dock = DockStyle.Fill };
    readonly CheckBox onTop = new() { Text = "Keep this window on top of others", AutoSize = true };
    readonly CheckBox showTable = new() { Text = "Show the device table", AutoSize = true };
    readonly CheckBox showGraph = new() { Text = "Show the graph", AutoSize = true };
    readonly CheckBox lightTheme = new() { Text = "Light colours (instead of dark)", AutoSize = true };
    readonly NumericUpDown boldAbove = new() { Minimum = 0, Maximum = 1_000_000, Increment = 10, Width = 90 };
    readonly Label problem = new() { AutoSize = true, ForeColor = Theme.Critical };

    public SettingsDialog(ViewerSettings settings)
    {
        Text = "Viewer settings";
        Icon = AppIcon.Value;
        Font = new Font("Segoe UI", 9f);
        BackColor = Theme.Surface;
        ForeColor = Theme.Text;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(14);

        server.Text = settings.Server;
        server.BackColor = Theme.Page;
        server.ForeColor = Theme.Text;
        server.BorderStyle = BorderStyle.FixedSingle;
        onTop.Checked = settings.AlwaysOnTop;
        showTable.Checked = settings.ShowTable;
        showGraph.Checked = settings.ShowGraph;
        lightTheme.Checked = settings.LightTheme;
        boldAbove.Value = Math.Clamp(settings.BoldAboveKb, 0, (int)boldAbove.Maximum);
        boldAbove.BackColor = Theme.Page;
        boldAbove.ForeColor = Theme.Text;

        var ok = new Button { Text = "OK", AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = Theme.Page };
        var cancel = new Button { Text = "Cancel", AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = Theme.Page, DialogResult = DialogResult.Cancel };
        ok.Click += (_, _) => Confirm();
        AcceptButton = ok;
        CancelButton = cancel;
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);

        var layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill, MinimumSize = new Size(380, 0) };
        void Add(Control control, int gapAbove = 6)
        {
            control.Margin = new Padding(0, gapAbove, 0, 0);
            layout.Controls.Add(control);
        }
        Add(new Label { Text = "Traffic monitor address", AutoSize = true, ForeColor = Theme.Text2 }, 0);
        Add(server, 4);
        Add(new Label
        {
            Text = "The machine running server.py, for example http://192.168.1.10:8765",
            AutoSize = true, ForeColor = Theme.Text2,
        }, 4);
        Add(onTop, 16);
        Add(showTable);
        Add(showGraph);
        Add(lightTheme, 16);
        // One line: "Show a device in bold when it uses more than [100] KB/s".
        var boldRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        boldRow.Controls.Add(new Label { Text = "Show a device in bold above", AutoSize = true, Margin = new Padding(0, 5, 6, 0) });
        boldRow.Controls.Add(boldAbove);
        boldRow.Controls.Add(new Label { Text = "KB/s, download and upload together (0 = never)", AutoSize = true, ForeColor = Theme.Text2, Margin = new Padding(6, 5, 0, 0) });
        Add(boldRow, 12);
        Add(problem, 10);
        Add(buttons, 10);
        Controls.Add(layout);
    }

    /// <summary>Close with OK only if the entries make sense; otherwise say what is wrong.</summary>
    void Confirm()
    {
        if (!Uri.TryCreate(server.Text.Trim(), UriKind.Absolute, out var address) ||
            (address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps))
        {
            problem.Text = "The address must start with http:// or https://";
            return;
        }
        if (!showTable.Checked && !showGraph.Checked)
        {
            problem.Text = "Show at least one of the table and the graph.";
            return;
        }
        DialogResult = DialogResult.OK;
        Close();
    }

    /// <summary>Copy the entries into <paramref name="settings"/>. Returns true if the server address changed.</summary>
    public bool Apply(ViewerSettings settings)
    {
        string address = server.Text.Trim().TrimEnd('/');
        bool serverChanged = !string.Equals(address, settings.Server.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        settings.Server = address;
        settings.AlwaysOnTop = onTop.Checked;
        settings.ShowTable = showTable.Checked;
        settings.ShowGraph = showGraph.Checked;
        settings.LightTheme = lightTheme.Checked;
        settings.BoldAboveKb = (int)boldAbove.Value;
        return serverChanged;
    }
}
