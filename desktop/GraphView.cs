using System.Drawing.Drawing2D;
using System.Globalization;

namespace TrafficViewer;

/// <summary>
/// The stacked traffic graph: download above the zero line, upload mirrored
/// below it on the same scale, one coloured band per device. A port of the
/// dashboard's graph (index.html and mirroredAxis in common.js), so the two
/// read the same.
/// </summary>
sealed class GraphView : Control
{
    const int TooltipRows = 10;             // devices listed per direction before "and N more"
    const TextFormatFlags Label = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;

    GraphData data = GraphData.Empty;
    Preferences prefs = new();
    Func<string, string> nameOf = _ => "";
    int windowSeconds = 300;
    int hover = -1;                         // index of the point under the mouse, or -1
    Point mouse;

    public GraphView()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Surface;
    }

    public void SetData(GraphData newData, Preferences newPrefs, Func<string, string> names, int seconds)
    {
        (data, prefs, nameOf, windowSeconds) = (newData, newPrefs, names, seconds);
        if (hover >= data.Points.Count)
            hover = -1;
        Invalidate();
    }

    // --- scale helpers (see niceStep / unitSize / niceIn in common.js) -------
    /// <summary>Round a raw gridline spacing up to 1, 2, 2.5, 5 or 10 times a power of ten.</summary>
    static double NiceStep(double raw)
    {
        double power = Math.Pow(10, Math.Floor(Math.Log10(raw))), m = raw / power;
        return (m <= 1 ? 1 : m <= 2 ? 2 : m <= 2.5 ? 2.5 : m <= 5 ? 5 : 10) * power;
    }

    /// <summary>Size of the unit a value is displayed in (1, K, M, ...), so gridlines land on round numbers of it.</summary>
    static double UnitSize(double value, double unitBase)
    {
        double size = 1;
        while (value >= size * unitBase)
            size *= unitBase;
        return size;
    }

    static double NiceIn(double value, int parts, double unitBase)
    {
        double unit = UnitSize(value, unitBase);
        return NiceStep(value / unit / parts) * unit;
    }

    static double Peak(List<Series> stack, int count)
    {
        double peak = 0;
        for (int i = 0; i < count; i++)
            peak = Math.Max(peak, stack.Sum(series => series.Values[i]));
        return peak;
    }

    static Color ColourOf(Series series) => series.Slot == DeviceRow.NoSlot ? Theme.Other : Theme.Slots[series.Slot];

    string Rate(double bytesPerSecond) => Format.Rate(bytesPerSecond, prefs.Bits);

    static string Clock(double time) =>
        DateTimeOffset.FromUnixTimeMilliseconds((long)(time * 1000)).LocalDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    int Pad => LogicalToDeviceUnits(8);

    /// <summary>The area the data is drawn in: inside the axis labels on the left and below.</summary>
    Rectangle PlotArea()
    {
        int left = TextRenderer.MeasureText("999.99 kbit/s", Font, Size.Empty, Label).Width + Pad * 2;
        return new Rectangle(left, Pad, Width - left - Pad, Height - Pad - Font.Height - Pad);
    }

    // --- painting --------------------------------------------------------
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        int pad = Pad;
        var plot = PlotArea();
        if (plot.Width < LogicalToDeviceUnits(40) || plot.Height < LogicalToDeviceUnits(30))
            return;                         // too small to draw anything useful

        var points = data.Points;
        int count = points.Count;
        double k = prefs.Bits ? 8 : 1;      // the axis works in displayed units
        double unitBase = prefs.Bits ? 1000 : 1024;

        // Vertical scale. The top edge is exactly the highest download in view,
        // with no headroom, so the tallest point touches the top of the plot.
        // Upload likewise gets exactly the room it needs, but never less than
        // 12% of the height, so a quiet upload stays visible.
        double top = Math.Max(Peak(data.Down, count) * k, unitBase);
        double bottom = Math.Max(top * 0.12, Peak(data.Up, count) * k);
        double step = NiceIn(Math.Max(top, bottom), 5, unitBase);
        float YOf(double shown) => (float)(plot.Top + plot.Height * (top - shown) / (top + bottom));
        float Y(double bytesPerSecond) => YOf(bytesPerSecond * k);      // upload is passed negative

        using var gridPen = new Pen(Theme.Grid);
        using var axisPen = new Pen(Theme.Axis);
        void GridLine(double shown)
        {
            int y = (int)Math.Round(YOf(shown));
            g.DrawLine(Math.Abs(shown) < step / 2 ? axisPen : gridPen, plot.Left, y, plot.Right, y);
            string text = Rate(Math.Abs(shown) / k);
            int width = TextRenderer.MeasureText(g, text, Font, Size.Empty, Label).Width;
            TextRenderer.DrawText(g, text, Font, new Point(plot.Left - pad - width, y - Font.Height / 2), Theme.Text2, Label);
        }
        double lowest = -Math.Floor(bottom / step) * step, highest = lowest;
        for (double shown = lowest; shown <= top + step * 1e-6; shown += step)
        {
            GridLine(shown);
            highest = shown;
        }
        int labelGap = Font.Height + LogicalToDeviceUnits(2);
        if (YOf(-bottom) - YOf(lowest) > labelGap)          // name the edges where there is room
            GridLine(-bottom);
        if (YOf(highest) - YOf(top) > labelGap)
            GridLine(top);

        // Horizontal scale: the window ends at the newest point.
        double end = count > 0 ? points[^1].Time : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        double start = end - windowSeconds;
        float X(double time) => (float)(plot.Left + (time - start) / windowSeconds * plot.Width);

        if (count > 0)
        {
            var clip = g.Save();
            g.SetClip(plot);
            using (var gap = new SolidBrush(Theme.GapFill))
                for (int i = 0; i < count; i++)
                    if (points[i].Gap)
                    {
                        float x0 = X(i > 0 ? points[i - 1].Time : points[i].Time - 1);
                        g.FillRectangle(gap, x0, plot.Top, X(points[i].Time) - x0, plot.Height);
                    }
            if (count >= 2)
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                DrawStack(g, data.Down, X, Y, +1);
                DrawStack(g, data.Up, X, Y, -1);
                g.SmoothingMode = SmoothingMode.None;
            }
            g.Restore(clip);
            int zero = (int)Math.Round(Y(0));
            g.DrawLine(axisPen, plot.Left, zero, plot.Right, zero);
        }

        DrawTimeAxis(g, plot, start, end, X, pad);
        if (hover >= 0 && hover < count)
            DrawHover(g, plot, X(points[hover].Time));
    }

    /// <summary>One stacked area; sign +1 grows up from the zero line, -1 grows down.</summary>
    void DrawStack(Graphics g, List<Series> stack, Func<double, float> X, Func<double, float> Y, int sign)
    {
        var points = data.Points;
        int count = points.Count;
        var runs = new List<(int First, int Last)>();       // stretches of recorded points
        for (int i = 0; i < count; i++)
        {
            if (points[i].Gap)
                continue;
            if (runs.Count > 0 && runs[^1].Last == i - 1)
                runs[^1] = (runs[^1].First, i);
            else
                runs.Add((i, i));
        }

        var floor = new double[count];
        using var seam = new Pen(Theme.Surface, 1.5f) { LineJoin = LineJoin.Round };
        foreach (var series in stack)
        {
            if (!series.Values.Any(v => v > 0))
                continue;
            using var brush = new SolidBrush(ColourOf(series));
            foreach (var (first, last) in runs)
            {
                if (first == last)
                    continue;                               // a lone point has no width to fill
                int n = last - first + 1;
                var outline = new PointF[n * 2];
                for (int i = 0; i < n; i++)
                {
                    float x = X(points[first + i].Time);
                    outline[i] = new PointF(x, Y(sign * (floor[first + i] + series.Values[first + i])));
                    outline[n * 2 - 1 - i] = new PointF(x, Y(sign * floor[first + i]));
                }
                g.FillPolygon(brush, outline);
                g.DrawLines(seam, outline.AsSpan(0, n).ToArray());     // surface-coloured seam between bands
            }
            for (int i = 0; i < count; i++)
                floor[i] += series.Values[i];
        }
    }

    /// <summary>
    /// Time labels along the bottom, plus a dashed marker wherever the window
    /// crosses local midnight, labelled with the new day (or the new month,
    /// when the monthly totals have just reset).
    /// </summary>
    void DrawTimeAxis(Graphics g, Rectangle plot, double start, double end, Func<double, float> X, int pad)
    {
        // As many evenly spaced labels as fit without touching: 5, 3 or just the two ends.
        int room = TextRenderer.MeasureText(g, "00:00:00", Font, Size.Empty, Label).Width * 3 / 2;
        int intervals = new[] { 4, 2, 1 }.FirstOrDefault(n => (n + 1) * room <= plot.Width, 1);
        for (int i = 0; i <= intervals; i++)
        {
            string text = Clock(start + (end - start) * i / intervals);
            int width = TextRenderer.MeasureText(g, text, Font, Size.Empty, Label).Width;
            int x = plot.Left + plot.Width * i / intervals;
            x = i == 0 ? x : i == intervals ? x - width : x - width / 2;
            TextRenderer.DrawText(g, text, Font, new Point(x, plot.Bottom + pad / 2), Theme.Text2, Label);
        }

        var midnight = DateTimeOffset.FromUnixTimeSeconds((long)start).LocalDateTime.Date.AddDays(1);
        using var dashed = new Pen(Theme.Text2) { DashStyle = DashStyle.Dash };
        for (; new DateTimeOffset(midnight).ToUnixTimeSeconds() <= end; midnight = midnight.AddDays(1))
        {
            int x = (int)Math.Round(X(new DateTimeOffset(midnight).ToUnixTimeSeconds()));
            g.DrawLine(dashed, x, plot.Top, x, plot.Bottom);
            string text = midnight.Day == 1
                ? midnight.ToString("MMM yyyy", CultureInfo.CurrentCulture) + " · totals reset"
                : midnight.ToString("d MMM", CultureInfo.CurrentCulture);
            TextRenderer.DrawText(g, text, Font, new Point(x + LogicalToDeviceUnits(5), plot.Top + 2), Theme.Text, Label);
        }
    }

    // --- hover -----------------------------------------------------------
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        mouse = e.Location;
        var points = data.Points;
        if (points.Count == 0)
            return;
        // Nearest point to the pointer along the time axis.
        var plot = PlotArea();
        double time = points[^1].Time - windowSeconds + (e.X - plot.Left) / (double)Math.Max(1, plot.Width) * windowSeconds;
        int best = 0;
        for (int i = 1; i < points.Count; i++)
            if (Math.Abs(points[i].Time - time) < Math.Abs(points[best].Time - time))
                best = i;
        hover = best;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hover = -1;
        Invalidate();
    }

    /// <summary>A crosshair at the hovered point and a box listing who was using what then.</summary>
    void DrawHover(Graphics g, Rectangle plot, float x)
    {
        using (var line = new Pen(Theme.Text2))
            g.DrawLine(line, (int)x, plot.Top, (int)x, plot.Bottom);

        var point = data.Points[hover];
        string note = point.Gap ? " · nothing recorded" : point.Coarse ? " · 1-minute average" : "";
        var lines = new List<(Color? Key, string Text, string Value)> { (null, Clock(point.Time) + note, "") };
        void Section(string title, List<Series> stack)
        {
            var rows = stack.Where(series => series.Values[hover] >= 1).OrderByDescending(series => series.Values[hover]).ToList();
            lines.Add((null, $"{title} {Rate(rows.Sum(series => series.Values[hover]))}", ""));
            foreach (var series in rows.Take(TooltipRows))
                lines.Add((ColourOf(series), LabelOf(series), Rate(series.Values[hover])));
            if (rows.Count > TooltipRows)
                lines.Add((null, $"and {rows.Count - TooltipRows} more", ""));
        }
        Section("▼ download", data.Down);
        Section("▲ upload", data.Up);

        int pad = LogicalToDeviceUnits(7), square = LogicalToDeviceUnits(10), rowHeight = Font.Height + LogicalToDeviceUnits(2);
        int textWidth = lines.Max(l => TextRenderer.MeasureText(g, l.Text, Font, Size.Empty, Label).Width);
        int valueWidth = lines.Max(l => TextRenderer.MeasureText(g, l.Value, Font, Size.Empty, Label).Width);
        var box = new Rectangle(0, 0, pad * 3 + square + textWidth + pad * 2 + valueWidth, pad * 2 + rowHeight * lines.Count);
        box.X = mouse.X + LogicalToDeviceUnits(14);
        if (box.Right > Width - 4)
            box.X = mouse.X - LogicalToDeviceUnits(14) - box.Width;        // flip to the left of the pointer
        box.X = Math.Max(4, box.X);
        box.Y = Math.Clamp(mouse.Y - box.Height / 2, 4, Math.Max(4, Height - box.Height - 4));

        using (var back = new SolidBrush(Theme.TipBack))
        using (var edge = new Pen(Theme.Axis))
        {
            g.FillRectangle(back, box);
            g.DrawRectangle(edge, box);
        }
        int y = box.Top + pad;
        foreach (var (key, text, value) in lines)
        {
            if (key is Color colour)
            {
                using var brush = new SolidBrush(colour);
                g.FillRectangle(brush, box.Left + pad, y + (rowHeight - square) / 2, square, square);
            }
            int textLeft = box.Left + pad + (key is null ? 0 : square + pad);
            TextRenderer.DrawText(g, text, Font, new Point(textLeft, y), key is null ? Theme.Text2 : Theme.Text, Theme.TipBack, Label);
            if (value.Length > 0)
            {
                int width = TextRenderer.MeasureText(g, value, Font, Size.Empty, Label).Width;
                TextRenderer.DrawText(g, value, Font, new Point(box.Right - pad - width, y), Theme.Text, Theme.TipBack, Label);
            }
            y += rowHeight;
        }
    }

    /// <summary>A device's name, else its address; hidden when the matching blur choice is on.</summary>
    string LabelOf(Series series)
    {
        if (series.Ip is null)
            return "Other";
        string name = nameOf(series.Ip);
        bool hidden = name.Length > 0 ? prefs.BlurNames : prefs.BlurIps;
        string text = name.Length > 0 ? name : series.Ip;
        return hidden ? new string('▒', Math.Min(text.Length, 14)) : text;
    }
}
