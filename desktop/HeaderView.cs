using System.Drawing.Drawing2D;

namespace TrafficViewer;

/// <summary>
/// The headline figures under the toolbar: three blocks side by side
/// (download, upload, and the two combined), each with its current speed in
/// large type and this month's total beneath. The connection status sits at
/// the top right.
/// </summary>
sealed class HeaderView : Control
{
    const TextFormatFlags Line = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;

    /// <summary>One block. <paramref name="Speed"/> is "1.88 MB/s"; the number and unit are drawn differently.</summary>
    readonly record struct Stat(string Label, string Glyph, bool Download, bool Upload, string Speed, string Total, string TotalNote);

    Stat[] stats = Array.Empty<Stat>();
    string status = "";
    Health health = Health.Connecting;
    Font? numberFont, labelFont, totalFont;

    public HeaderView()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Surface;
    }

    /// <summary>The header as one line of text, for the snapshot test aid.</summary>
    public string Summary =>
        string.Join(" | ", stats.Select(s => $"{s.Label} {s.Speed} ({s.Total}{s.TotalNote})")) + " | " + status;

    public void SetStatus(string text, Health kind)
    {
        (status, health) = (text, kind);
        Invalidate();
    }

    /// <summary>Speeds and month totals are summed over the devices that are not ignored.</summary>
    public void SetFigures(IReadOnlyList<DeviceRow> rows, string period, bool bits)
    {
        var counted = rows.Where(row => !row.Ignored).ToList();
        double down = counted.Sum(row => row.RxSpeed), up = counted.Sum(row => row.TxSpeed);
        long rx = counted.Sum(row => row.RxTotal), tx = counted.Sum(row => row.TxTotal);
        string month = period.Length > 0 ? " in " + period : " this month";
        stats = new[]
        {
            new Stat("DOWNLOAD", "▼", true, false, Format.Rate(down, bits), Format.Bytes(rx), month),
            new Stat("UPLOAD", "▲", false, true, Format.Rate(up, bits), Format.Bytes(tx), month),
            new Stat("COMBINED", "", false, false, Format.Rate(down + up, bits), Format.Bytes(rx + tx), month),
        };
        Invalidate();
    }

    /// <summary>
    /// Download and upload each have a colour (the first two device colours),
    /// used for the arrow and the large figure. Combined stays in the text colour.
    /// </summary>
    static Color ColourOf(Stat stat) => stat.Download ? Theme.Slots[0] : stat.Upload ? Theme.Slots[1] : Theme.Text;

    /// <summary>
    /// The colour of a block's figures: the speed and the month total beneath
    /// it. Download and upload use their own colour; on the light theme it is
    /// deepened so the text stays readable on white. Combined is plain text.
    /// </summary>
    static Color FigureColourOf(Stat stat) =>
        !stat.Download && !stat.Upload ? Theme.Text
        : Theme.Light ? Theme.Mix(ColourOf(stat), Color.Black, 0.28) : ColourOf(stat);

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        numberFont?.Dispose();
        labelFont?.Dispose();
        totalFont?.Dispose();
        numberFont = new Font(Font.FontFamily, Font.Size * 2.1f, FontStyle.Bold);
        labelFont = new Font(Font.FontFamily, Font.Size * 0.85f, FontStyle.Bold);
        totalFont = new Font(Font.FontFamily, Font.Size * 1.15f, FontStyle.Bold);
        Height = LogicalToDeviceUnits(8) + labelFont.Height + numberFont.Height + totalFont.Height + LogicalToDeviceUnits(10);
    }

    protected override void OnParentChanged(EventArgs e)
    {
        base.OnParentChanged(e);
        OnFontChanged(e);                   // the font is inherited from the form
    }

    /// <summary>Distance from the top of a line of text to its baseline, in pixels.</summary>
    static float Baseline(Font font)
    {
        var family = font.FontFamily;
        return font.GetHeight() * family.GetCellAscent(font.Style) / family.GetLineSpacing(font.Style);
    }

    int Measure(Graphics g, string text, Font font) => TextRenderer.MeasureText(g, text, font, Size.Empty, Line).Width;

    protected override void OnPaint(PaintEventArgs e)
    {
        if (numberFont is null || labelFont is null || totalFont is null)
            return;
        var g = e.Graphics;
        int pad = LogicalToDeviceUnits(12), gap = LogicalToDeviceUnits(16);
        int top = LogicalToDeviceUnits(8);
        int numberTop = top + labelFont.Height;
        int totalTop = numberTop + numberFont.Height;
        // The unit sits on the same baseline as the big number beside it, and
        // the "in Dec 2026" note on the same baseline as the total it follows.
        int unitTop = numberTop + (int)Math.Round(Baseline(numberFont) - Baseline(Font));
        int noteTop = totalTop + (int)Math.Round(Baseline(totalFont) - Baseline(Font));
        // Every block is as wide as the widest figures it could show (speed on
        // one line, total and its note on the next), so the layout does not
        // shift as the numbers change and nothing is cut short.
        string note = stats.Length > 0 ? stats[0].TotalNote : "";
        int blockWidth = Math.Max(Measure(g, "999.99", numberFont) + Measure(g, " kbit/s", Font),
                                  Measure(g, "999.99 GB", totalFont) + Measure(g, note, Font));
        using var divider = new Pen(Theme.Grid);

        int x = pad;
        foreach (var stat in stats)
        {
            if (x + blockWidth > Width - pad)
                break;                      // no room for this block; the ones before it matter more
            if (x > pad)
                g.DrawLine(divider, x - gap, top + 2, x - gap, Height - top - 2);

            int labelLeft = x;
            if (stat.Glyph.Length > 0)
            {
                TextRenderer.DrawText(g, stat.Glyph, labelFont, new Point(x, top), ColourOf(stat), Line);
                labelLeft += Measure(g, stat.Glyph + " ", labelFont);
            }
            TextRenderer.DrawText(g, stat.Label, labelFont, new Point(labelLeft, top), Theme.Text2, Line);

            var parts = stat.Speed.Split(' ', 2);
            // The speed: a large number in the block's colour, its unit smaller and grey beside it.
            TextRenderer.DrawText(g, parts[0], numberFont, new Point(x, numberTop), FigureColourOf(stat), Line);
            if (parts.Length > 1)
                TextRenderer.DrawText(g, " " + parts[1], Font, new Point(x + Measure(g, parts[0], numberFont), unitTop), Theme.Text2, Line);

            int totalWidth = Measure(g, stat.Total, totalFont);
            TextRenderer.DrawText(g, stat.Total, totalFont, new Point(x, totalTop), FigureColourOf(stat), Line);
            TextRenderer.DrawText(g, stat.TotalNote, Font, new Rectangle(x + totalWidth, noteTop,
                                  Math.Max(0, blockWidth - totalWidth), Font.Height),
                                  Theme.Text2, Line | TextFormatFlags.EndEllipsis);
            x += blockWidth + gap * 2;
        }

        // Status at the top right: a coloured dot, with its text when there is room beside the blocks.
        int dot = LogicalToDeviceUnits(8);
        int statusWidth = Measure(g, status, Font);
        int statusLeft = Width - pad - statusWidth;
        bool roomForText = statusLeft - dot - LogicalToDeviceUnits(8) > x - gap;
        int dotLeft = roomForText ? statusLeft - dot - LogicalToDeviceUnits(6) : Width - pad - dot;
        using (var brush = new SolidBrush(health switch
               {
                   Health.Good => Theme.Good,
                   Health.Paused => Theme.Warning,
                   Health.Bad => Theme.Critical,
                   _ => Theme.Text2,
               }))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.FillEllipse(brush, dotLeft, top + (Font.Height - dot) / 2, dot, dot);
            g.SmoothingMode = SmoothingMode.None;
        }
        if (roomForText)
            TextRenderer.DrawText(g, status, Font, new Point(statusLeft, top), Theme.Text2, Line);

        using var border = new Pen(Theme.Axis);
        g.DrawLine(border, 0, Height - 1, Width, Height - 1);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            numberFont?.Dispose();
            labelFont?.Dispose();
            totalFont?.Dispose();
        }
        base.Dispose(disposing);
    }
}
