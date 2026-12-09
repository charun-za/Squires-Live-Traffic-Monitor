namespace TrafficViewer;

/// <summary>
/// The colours everything is drawn in. There are two sets, dark and light,
/// taken from the web dashboard's palette (common.css / common.js); call
/// <see cref="Use"/> to switch. Controls read these when they paint, so a
/// switch takes effect on the next redraw.
/// </summary>
static class Theme
{
    public static bool Light { get; private set; }
    public static Color Page { get; private set; }          // behind the panels
    public static Color Surface { get; private set; }       // the panels themselves
    public static Color Text { get; private set; }
    public static Color Text2 { get; private set; }         // secondary text: labels, axis values
    public static Color Grid { get; private set; }
    public static Color Axis { get; private set; }
    public static Color Other { get; private set; }         // devices ranked below the coloured ones
    public static Color GapFill { get; private set; }       // graph shading where nothing was recorded
    public static Color TipBack { get; private set; }       // the graph's hover box
    public static Color Hover { get; private set; }         // toolbar button under the pointer
    public static Color Pressed { get; private set; }       // toolbar button pressed or ticked
    public static Color Down { get; private set; }          // the download figures in the header
    public static Color Up { get; private set; }            // the upload figures in the header

    // Status colours are the same in both sets, and are never used for a device.
    public static readonly Color Good = ColorTranslator.FromHtml("#0aac23");
    public static readonly Color Warning = ColorTranslator.FromHtml("#fbb315");
    public static readonly Color Critical = ColorTranslator.FromHtml("#dc3c3d");
    /// <summary>Text on top of the warning colour, which is bright in both sets.</summary>
    public static readonly Color OnWarning = ColorTranslator.FromHtml("#191919");

    /// <summary>
    /// The 30 device colours, in rank order: eight base hues, then three more
    /// tiers of the same hues at other lightnesses (the last tier stops at six).
    /// Neighbouring slots always differ in hue.
    /// </summary>
    public static Color[] Slots { get; private set; } = Array.Empty<Color>();

    static Theme() => Use(light: false);

    public static void Use(bool light)
    {
        Light = light;
        Color Hex(string dark, string lightHex) => ColorTranslator.FromHtml(light ? lightHex : dark);
        Page = Hex("#0b0b0b", "#f3f3f3");
        Surface = Hex("#191919", "#ffffff");
        Text = Hex("#efefef", "#191919");
        Text2 = Hex("#9c9c9c", "#666666");
        Grid = Hex("#303030", "#e7e7e7");
        Axis = Hex("#474747", "#c2c2c2");
        Other = Hex("#6e6e6e", "#a3a3a3");
        TipBack = Hex("#242424", "#ffffff");
        Down = Hex("#338ced", "#257de0");
        Up = Hex("#e76624", "#f47230");
        GapFill = light ? Color.FromArgb(18, 0, 0, 0) : Color.FromArgb(15, 255, 255, 255);
        // Buttons shade towards the text colour: lighter on dark, darker on light.
        Hover = Mix(Surface, Text, 0.10);
        Pressed = Mix(Surface, Text, 0.18);
        Slots = BuildSlots(light);
    }

    static Color[] BuildSlots(bool light)
    {
        // Each set uses the steps of the eight hues chosen for its own surface.
        // The order follows Attix5's list: the biggest user is green, the next
        // blue, then orange, yellow and so on.
        var hues = (light
                //        green      blue       orange     yellow     violet     magenta    aqua       red
                ? new[] { "#008a17", "#257de0", "#f47230", "#f2a600", "#6a4ce2", "#ee7fac", "#00b894", "#ec4647" }
                : new[] { "#0aac23", "#338ced", "#e76624", "#d28e05", "#9887ef", "#e24d8b", "#00a888", "#eb6263" })
            .Select(ColorTranslator.FromHtml).ToArray();
        var slots = new List<Color>(hues);
        if (light)
        {
            // Pale tints vanish on white, so the light set leans darker instead.
            slots.AddRange(hues.Select(c => Mix(c, Color.Black, 0.35)));
            slots.AddRange(hues.Select(c => Mix(c, Color.White, 0.40)));
            slots.AddRange(hues.Take(6).Select(c => Mix(c, Color.Black, 0.60)));
        }
        else
        {
            slots.AddRange(hues.Select(c => Mix(c, Color.White, 0.40)));
            slots.AddRange(hues.Select(c => Mix(c, Color.Black, 0.38)));
            slots.AddRange(hues.Take(6).Select(c => Mix(c, Color.White, 0.72)));
        }
        return slots.ToArray();
    }

    public static Color Mix(Color from, Color towards, double amount)
    {
        int Channel(int a, int b) => (int)Math.Round(a + (b - a) * amount, MidpointRounding.AwayFromZero);
        return Color.FromArgb(Channel(from.R, towards.R), Channel(from.G, towards.G), Channel(from.B, towards.B));
    }
}

/// <summary>Toolbar colours from the current <see cref="Theme"/>; without this it draws in the stock Windows style.</summary>
sealed class ToolbarColours : ProfessionalColorTable
{
    public override Color ToolStripGradientBegin => Theme.Surface;
    public override Color ToolStripGradientMiddle => Theme.Surface;
    public override Color ToolStripGradientEnd => Theme.Surface;
    public override Color ToolStripBorder => Theme.Axis;
    public override Color SeparatorDark => Theme.Axis;
    public override Color SeparatorLight => Theme.Surface;
    public override Color ButtonSelectedBorder => Theme.Axis;
    public override Color ButtonSelectedHighlight => Theme.Hover;
    public override Color ButtonSelectedGradientBegin => Theme.Hover;
    public override Color ButtonSelectedGradientMiddle => Theme.Hover;
    public override Color ButtonSelectedGradientEnd => Theme.Hover;
    public override Color ButtonPressedHighlight => Theme.Pressed;
    public override Color ButtonPressedGradientBegin => Theme.Pressed;
    public override Color ButtonPressedGradientMiddle => Theme.Pressed;
    public override Color ButtonPressedGradientEnd => Theme.Pressed;
    // A ticked "Graph covers" button stays lit.
    public override Color ButtonCheckedHighlight => Theme.Pressed;
    public override Color ButtonCheckedGradientBegin => Theme.Pressed;
    public override Color ButtonCheckedGradientMiddle => Theme.Pressed;
    public override Color ButtonCheckedGradientEnd => Theme.Pressed;
    // Drop-down lists opened from the toolbar.
    public override Color ToolStripDropDownBackground => Theme.Surface;
    public override Color ImageMarginGradientBegin => Theme.Surface;
    public override Color ImageMarginGradientMiddle => Theme.Surface;
    public override Color ImageMarginGradientEnd => Theme.Surface;
    public override Color MenuBorder => Theme.Axis;
    public override Color MenuItemBorder => Theme.Axis;
    public override Color MenuItemSelected => Theme.Hover;
    public override Color MenuItemSelectedGradientBegin => Theme.Hover;
    public override Color MenuItemSelectedGradientEnd => Theme.Hover;
    public override Color MenuItemPressedGradientBegin => Theme.Pressed;
    public override Color MenuItemPressedGradientMiddle => Theme.Pressed;
    public override Color MenuItemPressedGradientEnd => Theme.Pressed;
}

/// <summary>
/// Draws the toolbar in the theme's colours. A ticked button marked with
/// <see cref="AlertTag"/> is filled in the warning colour instead, so a state
/// the user should not forget (the graph being paused) cannot be missed.
/// </summary>
sealed class ToolbarRenderer : ToolStripProfessionalRenderer
{
    public const string AlertTag = "alert";

    public ToolbarRenderer() : base(new ToolbarColours()) => RoundedEdges = false;

    protected override void OnRenderButtonBackground(ToolStripItemRenderEventArgs e)
    {
        if (e.Item is ToolStripButton { Checked: true, Tag: AlertTag } button)
        {
            using var brush = new SolidBrush(Theme.Warning);
            e.Graphics.FillRectangle(brush, new Rectangle(Point.Empty, button.Size));
            return;
        }
        base.OnRenderButtonBackground(e);
    }
}
