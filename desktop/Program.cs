namespace TrafficViewer;

static class Program
{
    const string DemoServer = "http://127.0.0.1:8766";      // where server.py --demo listens
#if DEMO
    const bool DemoBuild = true;        // built with -c Demo: always a demo, no flag needed
#else
    const bool DemoBuild = false;
#endif

    /// <summary>
    /// TrafficViewer.exe [--server http://host:8765] [--size 900x450] [--snapshot file.png]
    ///
    /// --server    which traffic monitor to watch (remembered for next time)
    /// --size      open at this width x height instead of the remembered size
    /// --light     use light colours (remembered); --dark switches back
    /// --defaults  start from the default settings instead of the remembered ones
    /// --demo      watch the demo monitor (py -3 server.py --demo) for this run only;
    ///             nothing about the run is remembered, so the real setup is untouched.
    ///             The Demo build (dotnet build -c Demo) behaves this way always.
    /// --snapshot  for testing: save a picture of the window and its table as
    ///             text once live data has arrived, then exit. Add
    ///             --snapshot-paused to picture it with the graph paused.
    /// </summary>
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        // --defaults ignores the saved settings for this run (window, columns, theme).
        var settings = args.Contains("--defaults") ? new ViewerSettings() : ViewerSettings.Load();
        string? snapshot = null;
        for (int i = 0; i + 1 < args.Length; i++)
        {
            if (args[i] == "--server")
                settings.Server = args[i + 1];
            else if (args[i] == "--snapshot")
                snapshot = args[i + 1];
            else if (args[i] == "--size" && args[i + 1].Split('x') is [var w, var h] &&
                     int.TryParse(w, out int width) && int.TryParse(h, out int height))
                (settings.Width, settings.Height) = (width, height);
        }
        if (args.Contains("--light"))
            settings.LightTheme = true;
        else if (args.Contains("--dark"))
            settings.LightTheme = false;
        bool demo = DemoBuild || args.Contains("--demo");
        if (demo)
            settings.Server = DemoServer;
        Theme.Use(settings.LightTheme);     // before any control is created: they take their colours from it
        Application.Run(new MainForm(settings, snapshot, args.Contains("--snapshot-paused"), demo));
    }
}
