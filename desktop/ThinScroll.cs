using System.Drawing.Drawing2D;

namespace TrafficViewer;

/// <summary>
/// A slim scroll bar drawn by the control that owns it, in the theme's
/// colours, in place of the stock Windows one. It is not a control itself:
/// the owner gives it a track rectangle, forwards mouse events to it, reads
/// <see cref="Value"/> as the scroll offset in pixels, and calls
/// <see cref="Paint"/>. Each mouse method returns true when the owner should
/// redraw.
/// </summary>
sealed class ThinScroll
{
    public const int Thickness = 12;        // width of the track, in logical pixels
    const int MinThumb = 28;                // the thumb never gets too small to grab

    readonly bool vertical;
    int content, view;                      // total length being scrolled, and how much of it shows
    Rectangle track;
    bool dragging, hot;
    int grab;                               // where on the thumb the drag took hold

    public ThinScroll(bool vertical) => this.vertical = vertical;

    /// <summary>Scroll offset in pixels, from 0 to the content that does not fit.</summary>
    public int Value { get; private set; }
    /// <summary>True when the content is longer than the view, so the bar is shown.</summary>
    public bool Needed => content > view && view > 0;

    int Max => Math.Max(0, content - view);
    int TrackLength => vertical ? track.Height : track.Width;
    int TrackStart => vertical ? track.Top : track.Left;
    int Along(Point p) => vertical ? p.Y : p.X;
    int ThumbLength => Math.Clamp((int)((long)TrackLength * view / Math.Max(1, content)), Math.Min(MinThumb, TrackLength), TrackLength);
    int ThumbStart => TrackStart + (Max == 0 ? 0 : (int)((long)(TrackLength - ThumbLength) * Value / Max));
    Rectangle Thumb => vertical ? new Rectangle(track.Left, ThumbStart, track.Width, ThumbLength)
                                : new Rectangle(ThumbStart, track.Top, ThumbLength, track.Height);

    /// <summary>Tell the bar what it scrolls and where it sits; keeps the offset in range.</summary>
    public void Layout(int contentLength, int viewLength, Rectangle trackArea)
    {
        (content, view, track) = (contentLength, viewLength, trackArea);
        Value = Needed ? Math.Clamp(Value, 0, Max) : 0;
    }

    public void ScrollBy(int pixels) => Value = Math.Clamp(Value + pixels, 0, Max);

    public bool MouseDown(Point p)
    {
        if (!Needed || !track.Contains(p))
            return false;
        if (Thumb.Contains(p))
        {
            dragging = true;
            grab = Along(p) - ThumbStart;
        }
        else
        {
            ScrollBy(Along(p) < ThumbStart ? -view : view);     // a click beside the thumb moves one page
        }
        return true;
    }

    public bool MouseMove(Point p)
    {
        if (dragging)
        {
            int free = TrackLength - ThumbLength;
            if (free > 0)
                Value = (int)Math.Clamp((long)(Along(p) - grab - TrackStart) * Max / free, 0, Max);
            return true;
        }
        bool over = Needed && track.Contains(p);
        if (over == hot)
            return false;
        hot = over;
        return true;
    }

    public bool MouseUp()
    {
        bool was = dragging;
        dragging = false;
        return was;
    }

    public bool MouseLeave()
    {
        if (!hot || dragging)
            return false;
        hot = false;
        return true;
    }

    /// <summary>Draw the thumb as a rounded bar, brighter under the pointer and while dragged.</summary>
    public void Paint(Graphics g, int inset)
    {
        if (!Needed)
            return;
        var thumb = Thumb;
        thumb.Inflate(vertical ? -inset : -1, vertical ? -1 : -inset);
        if (thumb.Width < 2 || thumb.Height < 2)
            return;
        int radius = Math.Min(thumb.Width, thumb.Height);
        using var shape = new GraphicsPath();
        shape.AddArc(thumb.Left, thumb.Top, radius, radius, 180, 90);
        shape.AddArc(thumb.Right - radius, thumb.Top, radius, radius, 270, 90);
        shape.AddArc(thumb.Right - radius, thumb.Bottom - radius, radius, radius, 0, 90);
        shape.AddArc(thumb.Left, thumb.Bottom - radius, radius, radius, 90, 90);
        shape.CloseFigure();
        using var brush = new SolidBrush(dragging ? Theme.Text2 : hot ? Theme.Mix(Theme.Axis, Theme.Text2, 0.5) : Theme.Axis);
        var before = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.FillPath(brush, shape);
        g.SmoothingMode = before;
    }
}
