using System.Text.Json;

namespace TrafficViewer;

/// <summary>
/// What this window remembers between runs: which server to watch, and where
/// the window was. Kept per Windows user in %AppData%\TrafficViewer. Everything
/// about the traffic itself (units, ignored devices, blur) lives on the server
/// and is shared with the web dashboard.
/// </summary>
sealed class ViewerSettings
{
    public string Server { get; set; } = "http://127.0.0.1:8765";
    public int Left { get; set; } = int.MinValue;      // MinValue: never placed, let Windows choose
    public int Top { get; set; } = int.MinValue;
    public int Width { get; set; } = 1040;
    public int Height { get; set; } = 460;
    public bool AlwaysOnTop { get; set; }
    /// <summary>Light colours instead of the default dark ones.</summary>
    public bool LightTheme { get; set; }
    public bool ShowTable { get; set; } = true;
    public bool ShowGraph { get; set; } = true;
    /// <summary>Share of the window given to the table when both parts are shown (0..1).</summary>
    public double Split { get; set; } = 0.55;
    /// <summary>Seconds each speed and graph point is averaged over; 1 is off, 0 follows the dashboard's choice.</summary>
    public int AverageSeconds { get; set; }
    /// <summary>Table column widths the user has dragged, by column name, in logical pixels.</summary>
    public Dictionary<string, int> ColumnWidths { get; set; } = new();
    /// <summary>Order of the device list.</summary>
    public SortBy Sort { get; set; } = SortBy.Total;
    /// <summary>List only the devices moving traffic right now.</summary>
    public bool ActiveOnly { get; set; }
    /// <summary>A device using more than this many KB/s is drawn in bold; 0 turns that off.</summary>
    public int BoldAboveKb { get; set; } = 100;
    /// <summary>How much time the graph covers, in seconds.</summary>
    public int GraphSeconds { get; set; } = 300;

    static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TrafficViewer", "settings.json");

    public static ViewerSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<ViewerSettings>(File.ReadAllText(FilePath)) ?? new ViewerSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // A damaged or unreadable file is not worth failing over: start from defaults.
        }
        return new ViewerSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Losing the window position is harmless.
        }
    }
}
