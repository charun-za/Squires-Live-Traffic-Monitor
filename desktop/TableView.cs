namespace TrafficViewer;

/// <summary>
/// The device table, drawn directly for speed and to match the dashboard.
/// Every column is always present. The host column takes up the slack; when
/// the table is too narrow even with a short host column, it scrolls sideways
/// rather than dropping anything. Its scroll bars are its own (ThinScroll).
/// </summary>
sealed class TableView : Control
{
    enum Column { Host, Ip, RxSpeed, TxSpeed, RxTotal, TxTotal, Total }

    const int MinHostWidth = 110;           // the host column never shrinks below this; the table scrolls instead
    static readonly Dictionary<Column, string> Titles = new()
    {
        [Column.Host] = "Host", [Column.Ip] = "IP", [Column.RxSpeed] = "Down speed", [Column.TxSpeed] = "Up speed",
        [Column.RxTotal] = "Download total", [Column.TxTotal] = "Upload total", [Column.Total] = "Total",
    };
    const TextFormatFlags Cell = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix |
                                 TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                                 TextFormatFlags.PreserveGraphicsClipping;
    const int WheelRows = 3;

    readonly ThinScroll down = new(vertical: true), across = new(vertical: false);
    List<DeviceRow> rows = new();
    Preferences prefs = new();
    const double QuietDim = 0.55;           // how far a quiet row's text moves from the text colour towards grey
    const int MaxColumnWidth = 500;         // a column cannot be dragged wider than this (logical pixels)
    const int MinDraggedHostWidth = 60;     // nor the host column narrower than this
    const string RowsHint = "Click a device to leave it out of the graph and the figures above. Click it again to bring it back.";
    const string HeadingHint = "Drag the edge of a column heading to resize the column. Double-click the edge to put it back.";

    readonly Dictionary<Column, int> widths = new();        // default width of each column except Host
    readonly Dictionary<Column, int> minWidths = new();     // the least each can be dragged to: its heading stays readable
    readonly Dictionary<Column, int> custom = new();        // widths the user has dragged, overriding the defaults
    // Quick to appear and slow to go, so it is easy to catch.
    readonly ToolTip hint = new() { InitialDelay = 250, ReshowDelay = 100, AutoPopDelay = 12000, ShowAlways = true };
    string shownHint = "";
    Font? struckFont;                       // the row font with a line through it, for ignored devices
    Font? boldFont;                         // the row font in bold, for devices using a lot right now
    int rowHeight = 20;
    int viewWidth, viewHeight;              // the area rows are drawn in, inside the heading and scroll bars
    int hoverRow = -1, pressedRow = -1;     // row under the pointer, and row the button went down on
    Column? resizing;                       // column whose edge is being dragged
    int resizeFromX, resizeFromWidth;

    /// <summary>
    /// A device's row was clicked (its IP is passed). The owner toggles
    /// whether that device is ignored.
    /// </summary>
    public event Action<string>? DeviceClicked;
    /// <summary>
    /// True when busy devices are being picked out in bold. Quiet rows are then
    /// drawn a little greyer, so the bold ones stand out more.
    /// </summary>
    public bool HighlightBusy { get; set; }
    /// <summary>What to say when there are no rows to list.</summary>
    public string EmptyText { get; set; } = "Waiting for traffic data…";
    /// <summary>The user finished resizing a column, or reset one; read <see cref="CustomWidths"/>.</summary>
    public event Action? ColumnWidthsChanged;

    public TableView()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Surface;
    }

    public void SetRows(List<DeviceRow> newRows, Preferences newPrefs)
    {
        (rows, prefs) = (newRows, newPrefs);
        UpdateScroll();
        Invalidate();
    }

    /// <summary>
    /// The column widths the user has set, by column name, in logical pixels
    /// (so they mean the same at any display scaling). Columns not listed use
    /// their default width.
    /// </summary>
    public Dictionary<string, int> CustomWidths
    {
        get => custom.ToDictionary(entry => entry.Key.ToString(), entry => entry.Value * 96 / DeviceDpi);
        set
        {
            custom.Clear();
            foreach (var (name, width) in value)
                if (Enum.TryParse<Column>(name, out var column) && width > 0)
                    custom[column] = LogicalToDeviceUnits(Math.Min(width, MaxColumnWidth));
            UpdateScroll();
            Invalidate();
        }
    }

    int Pad => LogicalToDeviceUnits(8);
    int Square => LogicalToDeviceUnits(12);                 // the colour key
    int KeyWidth => Pad + Square + Pad;                     // the unnamed first column holding it
    /// <summary>A column's width: what the user dragged it to, else its default. Not for Host, which flexes.</summary>
    int WidthOf(Column column) => custom.TryGetValue(column, out int width) ? width : widths[column];
    /// <summary>Width of everything except the host column.</summary>
    int FixedWidth => KeyWidth + widths.Keys.Sum(WidthOf);
    /// <summary>The host column's width if the user set one, else the least it may flex down to.</summary>
    int HostFloor => custom.TryGetValue(Column.Host, out int width) ? width : LogicalToDeviceUnits(MinHostWidth);
    /// <summary>The narrowest the whole table can be drawn.</summary>
    int MinTableWidth => FixedWidth + HostFloor;

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        Measure();
    }

    protected override void OnParentChanged(EventArgs e)
    {
        base.OnParentChanged(e);
        Measure();                          // the font is inherited from the form
    }

    /// <summary>Column widths from the widest text each can hold in the current font.</summary>
    void Measure()
    {
        struckFont?.Dispose();
        struckFont = new Font(Font, FontStyle.Strikeout);
        boldFont?.Dispose();
        boldFont = new Font(Font, FontStyle.Bold);
        // Measured in bold, the wider of the two, so a busy row's figures still fit.
        int Wide(string sample) => TextRenderer.MeasureText(sample, boldFont).Width + Pad;
        rowHeight = Font.Height + LogicalToDeviceUnits(8);
        widths[Column.Ip] = Wide("192.168.100.100");
        widths[Column.RxSpeed] = widths[Column.TxSpeed] = Wide("999.99 kbit/s");
        widths[Column.RxTotal] = widths[Column.TxTotal] = widths[Column.Total] = Wide("Download total");
        foreach (var column in Enum.GetValues<Column>())
            minWidths[column] = column == Column.Host ? LogicalToDeviceUnits(MinDraggedHostWidth) : Wide(Titles[column]);
        UpdateScroll();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        UpdateScroll();
    }

    /// <summary>
    /// Work out which scroll bars are needed and how much room is left for
    /// rows. Each bar takes room from the other direction, so a bar that was
    /// not needed can become needed once the other one appears.
    /// </summary>
    void UpdateScroll()
    {
        if (widths.Count == 0)
            return;
        int bar = LogicalToDeviceUnits(ThinScroll.Thickness);
        int width = ClientSize.Width, height = Math.Max(0, ClientSize.Height - rowHeight);
        int content = rows.Count * rowHeight;
        bool sideways = MinTableWidth > width;
        bool vertical = content > height - (sideways ? bar : 0);
        if (vertical && !sideways)
            sideways = MinTableWidth > width - bar;
        viewWidth = Math.Max(0, width - (vertical ? bar : 0));
        viewHeight = Math.Max(0, height - (sideways ? bar : 0));
        down.Layout(content, viewHeight, new Rectangle(viewWidth, rowHeight, bar, viewHeight));
        across.Layout(MinTableWidth, viewWidth, new Rectangle(0, rowHeight + viewHeight, viewWidth, bar));
    }

    // --- scrolling -------------------------------------------------------
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        int notches = e.Delta / 120;
        if (ModifierKeys.HasFlag(Keys.Shift))
            across.ScrollBy(-notches * LogicalToDeviceUnits(60));       // Shift + wheel scrolls sideways
        else
            down.ScrollBy(-notches * WheelRows * rowHeight);
        Invalidate();
    }

    /// <summary>Index of the device row at a point, or -1 for the heading, the scroll bars and empty space.</summary>
    int RowAt(Point p)
    {
        if (p.X < 0 || p.X >= viewWidth || p.Y < rowHeight || p.Y >= rowHeight + viewHeight)
            return -1;
        int index = (p.Y - rowHeight + down.Value) / rowHeight;
        return index < rows.Count ? index : -1;
    }

    /// <summary>
    /// The column whose right-hand edge in the heading row is under a point,
    /// if any. That edge is the handle for resizing the column.
    /// </summary>
    Column? EdgeAt(Point p)
    {
        if (p.Y < 0 || p.Y >= rowHeight || p.X >= viewWidth)
            return null;
        int grip = LogicalToDeviceUnits(4);
        int x = -across.Value + KeyWidth;
        foreach (var (column, width) in Columns())
        {
            x += width;
            if (Math.Abs(p.X - (x - Pad / 2)) <= grip)
                return column;
        }
        return null;
    }

    /// <summary>The tooltip says what a click does here, so it differs between the heading and the rows.</summary>
    void ShowHint(string text)
    {
        if (text == shownHint)
            return;
        shownHint = text;
        hint.SetToolTip(this, text);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left)
            return;
        if (EdgeAt(e.Location) is Column edge)
        {
            resizing = edge;
            resizeFromX = e.X;
            resizeFromWidth = Columns().First(entry => entry.Column == edge).Width;
            pressedRow = -1;
            return;
        }
        bool onBar = down.MouseDown(e.Location) | across.MouseDown(e.Location);
        pressedRow = onBar ? -1 : RowAt(e.Location);
        if (onBar)
            Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (resizing is Column column)
        {
            // Within reason: never narrower than the heading text, never absurdly wide.
            custom[column] = Math.Clamp(resizeFromWidth + e.X - resizeFromX, minWidths[column], LogicalToDeviceUnits(MaxColumnWidth));
            UpdateScroll();
            Invalidate();
            return;
        }
        bool redraw = down.MouseMove(e.Location) | across.MouseMove(e.Location);
        bool onEdge = e.Button == MouseButtons.None && EdgeAt(e.Location) is not null;
        int row = e.Button == MouseButtons.None ? RowAt(e.Location) : hoverRow;     // no hover change mid-drag
        Cursor = onEdge ? Cursors.VSplit : row >= 0 ? Cursors.Hand : Cursors.Default;
        ShowHint(e.Y < rowHeight ? HeadingHint : row >= 0 ? RowsHint : "");
        if (row != hoverRow)
        {
            hoverRow = row;
            redraw = true;
        }
        if (redraw)
            Invalidate();
    }

    /// <summary>Double-clicking a column's edge puts that column back to its default width.</summary>
    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button == MouseButtons.Left && EdgeAt(e.Location) is Column edge && custom.Remove(edge))
        {
            resizing = null;
            UpdateScroll();
            Invalidate();
            ColumnWidthsChanged?.Invoke();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (resizing is not null)
        {
            resizing = null;
            ColumnWidthsChanged?.Invoke();
            return;
        }
        bool wasScrolling = down.MouseUp() | across.MouseUp();
        // A click is a press and release on the same row, and not the end of a scroll-bar drag.
        if (!wasScrolling && e.Button == MouseButtons.Left && pressedRow >= 0 && pressedRow == RowAt(e.Location))
            DeviceClicked?.Invoke(rows[pressedRow].Ip);
        pressedRow = -1;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        bool redraw = down.MouseLeave() | across.MouseLeave();
        Cursor = Cursors.Default;
        if (hoverRow >= 0)
        {
            hoverRow = -1;
            redraw = true;
        }
        if (redraw)
            Invalidate();
    }

    // --- drawing ---------------------------------------------------------
    /// <summary>
    /// Every column, left to right, with its width. Unless the user has set
    /// its width, the host column takes whatever the others leave, but never
    /// less than its minimum.
    /// </summary>
    List<(Column Column, int Width)> Columns()
    {
        int host = custom.ContainsKey(Column.Host) ? HostFloor : Math.Max(viewWidth - FixedWidth, HostFloor);
        return Enum.GetValues<Column>().Select(c => (c, c == Column.Host ? host : WidthOf(c))).ToList();
    }

    string TextOf(DeviceRow row, Column column) => column switch
    {
        Column.Host => row.Name,
        Column.Ip => row.Ip,
        // Blank rather than "0 B/s" keeps the busy rows easy to pick out.
        Column.RxSpeed => row.RxSpeed >= 1 ? Format.Rate(row.RxSpeed, prefs.Bits) : "",
        Column.TxSpeed => row.TxSpeed >= 1 ? Format.Rate(row.TxSpeed, prefs.Bits) : "",
        Column.RxTotal => row.Total > 0 ? Format.Bytes(row.RxTotal) : "",
        Column.TxTotal => row.Total > 0 ? Format.Bytes(row.TxTotal) : "",
        _ => row.Total > 0 ? Format.Bytes(row.Total) : "",
    };

    static TextFormatFlags Align(Column column) =>
        column is Column.Host or Column.Ip ? TextFormatFlags.Left : TextFormatFlags.Right;

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        if (widths.Count == 0)
            return;
        var columns = Columns();
        int origin = -across.Value;         // sideways scroll shifts everything left
        using var gridPen = new Pen(Theme.Grid);
        using var axisPen = new Pen(Theme.Axis);

        // Heading row. It scrolls sideways with the columns but not vertically.
        g.SetClip(new Rectangle(0, 0, viewWidth, rowHeight));
        int x = origin + KeyWidth;
        foreach (var (column, columnWidth) in columns)
        {
            var box = new Rectangle(x, 0, columnWidth - Pad, rowHeight);
            TextRenderer.DrawText(g, Titles[column], Font, box, Theme.Text2, Cell | Align(column));
            x += columnWidth;
            // A short tick at the column's right edge: the handle for resizing it.
            int edge = x - Pad / 2;
            g.DrawLine(column == resizing ? axisPen : gridPen, edge, rowHeight / 4, edge, rowHeight - 1 - rowHeight / 4);
        }
        g.DrawLine(axisPen, 0, rowHeight - 1, viewWidth, rowHeight - 1);

        // Body: only the rows in view.
        g.SetClip(new Rectangle(0, rowHeight, viewWidth, viewHeight));
        if (rows.Count == 0)
        {
            TextRenderer.DrawText(g, EmptyText, Font, new Point(Pad, rowHeight + Pad), Theme.Text2,
                                  TextFormatFlags.PreserveGraphicsClipping);
        }
        for (int i = down.Value / rowHeight; i < rows.Count; i++)
        {
            int y = rowHeight + i * rowHeight - down.Value;
            if (y >= rowHeight + viewHeight)
                break;
            // Row background: a tint for ignored devices, a lighter one under the pointer.
            double tint = (rows[i].Ignored ? 0.07 : 0) + (i == hoverRow ? 0.06 : 0);
            if (tint > 0)
            {
                using var back = new SolidBrush(Theme.Mix(Theme.Surface, Theme.Text, tint));
                g.FillRectangle(back, 0, y, viewWidth, rowHeight - 1);
            }
            DrawRow(g, rows[i], columns, origin, y);
            g.DrawLine(gridPen, 0, y + rowHeight - 1, viewWidth, y + rowHeight - 1);
        }

        g.ResetClip();
        int inset = LogicalToDeviceUnits(3);
        down.Paint(g, inset);
        across.Paint(g, inset);
    }

    /// <summary>Draw one device at height <paramref name="y"/>, with the table's left edge at <paramref name="origin"/>.</summary>
    void DrawRow(Graphics g, DeviceRow row, List<(Column Column, int Width)> columns, int origin, int y)
    {
        int square = Square;
        // Colour key: the device's rank colour, or grey when it has traffic
        // but ranks below the 30 coloured devices.
        Color? key = row.Slot != DeviceRow.NoSlot ? Theme.Slots[row.Slot]
                   : !row.Ignored && row.RxSpeed + row.TxSpeed >= 1 ? Theme.Other : null;
        var keyBox = new Rectangle(origin + Pad, y + (rowHeight - square) / 2, square, square);
        if (row.Ignored)
        {
            // An empty outline where the colour would be: this device has none while ignored.
            using var outline = new Pen(Theme.Text2);
            g.DrawRectangle(outline, keyBox.X, keyBox.Y, keyBox.Width - 1, keyBox.Height - 1);
        }
        else if (key is Color colour)
        {
            using var brush = new SolidBrush(colour);
            g.FillRectangle(brush, keyBox);
        }

        // Ignored devices are dimmed and their name struck through; devices
        // with no traffic this month are dimmed.
        // Bold alone is easy to miss, so when busy rows are being picked out the
        // quiet ones step back to a soft grey and only the busy ones are full strength.
        Color ink = row.Ignored ? Theme.Mix(Theme.Text2, Theme.Surface, 0.25)
                  : row.Total <= 0 ? Theme.Text2
                  : HighlightBusy && !row.Busy ? Theme.Mix(Theme.Text, Theme.Text2, QuietDim) : Theme.Text;
        // An ignored device's name is struck through; a busy device's whole line is bold.
        Font FontFor(Column column) =>
            row.Ignored ? (column == Column.Host ? struckFont : null) ?? Font
            : row.Busy ? boldFont ?? Font : Font;
        int x = origin + KeyWidth;
        foreach (var (column, columnWidth) in columns)
        {
            var box = new Rectangle(x, y, columnWidth - Pad, rowHeight);
            string text = TextOf(row, column);
            bool blurred = (column == Column.Host && prefs.BlurNames) || (column == Column.Ip && prefs.BlurIps);
            if (blurred)
                DrawHidden(g, text, box);
            else
                TextRenderer.DrawText(g, text, FontFor(column), box, column == Column.Ip ? Theme.Text2 : ink, Cell | Align(column));

            if (column == Column.Host && row.Flagged)
            {
                // A duplicate warning, placed just after the name.
                // Measured as plain single-line text: with the cell's ellipsis flags the
                // measurement can come back short and put the mark on top of the name.
                const TextFormatFlags Plain = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
                int nameWidth = Math.Min(TextRenderer.MeasureText(g, text, FontFor(column), Size.Empty, Plain).Width, box.Width);
                var mark = new Rectangle(x + nameWidth + LogicalToDeviceUnits(4), y, box.Width - nameWidth, rowHeight);
                if (mark.Width > LogicalToDeviceUnits(12))
                    TextRenderer.DrawText(g, "⚠", Font, mark, Theme.Warning, Cell);
            }
            x += columnWidth;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            struckFont?.Dispose();
            boldFont?.Dispose();
            hint.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>
    /// The privacy "blur": a plain bar the length of the hidden text. Unlike a
    /// real blur it gives nothing away, and it is cheap to draw.
    /// </summary>
    void DrawHidden(Graphics g, string text, Rectangle box)
    {
        if (text.Length == 0)
            return;
        int width = Math.Min(TextRenderer.MeasureText(g, text, Font, Size.Empty, Cell).Width, box.Width);
        int height = Font.Height / 2;
        using var brush = new SolidBrush(Theme.Mix(Theme.Text2, Theme.Surface, 0.6));
        g.FillRectangle(brush, box.Left, box.Top + (box.Height - height) / 2, width, height);
    }
}
