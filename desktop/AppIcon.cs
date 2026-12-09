namespace TrafficViewer;

/// <summary>The program's icon: the same app.ico the monitor uses for its tray
/// icon (drawn by tools/make_icon.py), built into the viewer.</summary>
static class AppIcon
{
    public static readonly Icon Value = Load();

    static Icon Load()
    {
        using var stream = typeof(AppIcon).Assembly.GetManifestResourceStream("app.ico")
            ?? throw new InvalidOperationException("app.ico is missing from the build");
        return new Icon(stream);
    }
}
