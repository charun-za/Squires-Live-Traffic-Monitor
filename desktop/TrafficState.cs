using System.Globalization;
using System.Net;
using System.Text.Json;

namespace TrafficViewer;

/// <summary>
/// One reading from the server: bytes per second per device over the interval
/// ending at <see cref="Time"/>. A gap carries no data (polling was paused or
/// the monitor was down). A coarse reading is a one-minute average loaded
/// after a server restart rather than a live one-second reading.
/// </summary>
sealed record Tick(double Time, Dictionary<string, (long Rx, long Tx)> Rates, bool Gap, bool Coarse);

/// <summary>
/// One line of the device table. <paramref name="Busy"/> marks a device moving
/// data faster than the "bold above" speed, which the table draws in bold.
/// </summary>
sealed record DeviceRow(string Ip, string Name, double RxSpeed, double TxSpeed, long RxTotal, long TxTotal,
                        int Slot, bool Ignored, bool Flagged, bool Busy)
{
    public const int NoSlot = -1;
    public long Total => RxTotal + TxTotal;
}

/// <summary>How the device table is ordered.</summary>
enum SortBy { Total, Speed, Download, Upload }

/// <summary>One band of the stacked graph: a device, or "Other" when <see cref="Ip"/> is null.</summary>
sealed record Series(string? Ip, int Slot, double[] Values);

/// <summary>What the graph draws: the points in view and, per direction, a stack of series in bytes per second.</summary>
sealed record GraphData(IReadOnlyList<Tick> Points, List<Series> Down, List<Series> Up)
{
    public static readonly GraphData Empty = new(Array.Empty<Tick>(), new List<Series>(), new List<Series>());
}

/// <summary>
/// The display choices saved on the server and shared with the web dashboard
/// (the "prefs" object in the feed's first message).
/// </summary>
sealed class Preferences
{
    public bool Bits { get; private set; }
    public int AverageSeconds { get; private set; } = 5;
    public bool ShowKnown { get; private set; }
    public bool BlurNames { get; private set; }
    public bool BlurIps { get; private set; }
    /// <summary>Devices unticked in the dashboard: left out of the header figures and colours.</summary>
    public HashSet<string> Ignored { get; } = new();
    /// <summary>ip -> the duplicate warning that was cleared from the live view.</summary>
    public Dictionary<string, string> Dismissed { get; } = new();

    public static Preferences From(JsonElement prefs)
    {
        var p = new Preferences();
        if (prefs.ValueKind != JsonValueKind.Object)
            return p;
        p.Bits = Text(prefs, "units") == "bits";
        if (int.TryParse(Text(prefs, "avg"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var avg) && avg >= 1)
            p.AverageSeconds = avg;
        p.ShowKnown = Flag(prefs, "known");
        p.BlurNames = Flag(prefs, "blurNames");
        p.BlurIps = Flag(prefs, "blurIps");
        if (prefs.TryGetProperty("ignored", out var ignored) && ignored.ValueKind == JsonValueKind.Array)
            foreach (var ip in ignored.EnumerateArray())
                if (ip.ValueKind == JsonValueKind.String)
                    p.Ignored.Add(ip.GetString()!);
        if (prefs.TryGetProperty("dismissedFlags", out var cleared) && cleared.ValueKind == JsonValueKind.Object)
            foreach (var entry in cleared.EnumerateObject())
                if (entry.Value.ValueKind == JsonValueKind.String)
                    p.Dismissed[entry.Name] = entry.Value.GetString()!;
        return p;
    }

    // The dashboard stores every drop-down as a string, tick boxes as true/false.
    static string? Text(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static bool Flag(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}

/// <summary>
/// Everything the window shows, kept up to date from the feed. Mirrors the
/// rules of the web dashboard (index.html) so the two always agree.
/// Not thread-safe: use it from the UI thread only.
/// </summary>
sealed class TrafficState
{
    const int MaxTicks = 1800;      // per-second history kept, as in the dashboard
    // The "active only" view: a device counts as active while it has moved at
    // least this many bytes in some second within the last few seconds.
    const long ActiveFloor = 1024;
    const double ActiveLingerSeconds = 5;
    public const int Slots = 30;    // devices that get their own colour

    readonly List<Tick> ticks = new();
    Dictionary<string, (long Rx, long Tx)> totals = new();
    Dictionary<string, string> names = new();
    Dictionary<string, string> flags = new();       // ip -> its duplicate reasons, joined
    readonly Dictionary<string, double> lastActive = new();     // ip -> time of its last reading above ActiveFloor

    public IReadOnlyList<Tick> Ticks => ticks;
    public Preferences Prefs { get; private set; } = new();
    /// <summary>This viewer's own smoothing choice, in seconds; null follows the dashboard's.</summary>
    public int? AverageOverride { get; set; }
    /// <summary>Seconds of readings each speed and graph point is averaged over (1 = no averaging).</summary>
    public int AverageSeconds => AverageOverride ?? Prefs.AverageSeconds;
    /// <summary>The month the totals belong to, e.g. "Dec 2026". They restart from zero each month.</summary>
    public string PeriodLabel { get; private set; } = "";
    public int NamesVersion { get; private set; } = -1;
    public bool Paused { get; private set; }
    public int? Connections { get; private set; }
    public int? PollMs { get; private set; }

    /// <summary>
    /// Apply an "init" or "tick" feed message. Returns the names version the
    /// server is on; when it differs from <see cref="NamesVersion"/> the caller
    /// should fetch /api/names and pass it to <see cref="ApplyNames"/>.
    /// </summary>
    public int Apply(JsonElement msg)
    {
        totals = ReadPairs(msg.GetProperty("totals"));
        if (msg.TryGetProperty("period", out var period) && period.TryGetProperty("label", out var label))
            PeriodLabel = label.GetString() ?? "";
        int serverNames = msg.TryGetProperty("names_v", out var nv) ? nv.GetInt32() : NamesVersion;

        if (msg.GetProperty("type").GetString() == "init")
        {
            ApplyNames(msg);
            Prefs = Preferences.From(msg.TryGetProperty("prefs", out var prefs) ? prefs : default);
            ticks.Clear();
            lastActive.Clear();
            if (msg.TryGetProperty("history", out var history))
                foreach (var tick in history.EnumerateArray())
                    AddTick(tick);
            Paused = msg.TryGetProperty("paused", out var paused) && paused.ValueKind == JsonValueKind.True;
            Connections = PollMs = null;
        }
        else
        {
            var tick = msg.GetProperty("tick");
            AddTick(tick);
            Paused = tick.TryGetProperty("paused", out var paused) && paused.ValueKind == JsonValueKind.True;
            Connections = msg.TryGetProperty("conns", out var conns) && conns.ValueKind == JsonValueKind.Number ? conns.GetInt32() : null;
            PollMs = msg.TryGetProperty("poll_ms", out var ms) && ms.ValueKind == JsonValueKind.Number ? ms.GetInt32() : null;
        }
        return serverNames;
    }

    /// <summary>Apply device names and duplicate flags, from an init message or /api/names.</summary>
    public void ApplyNames(JsonElement msg)
    {
        names = new Dictionary<string, string>();
        foreach (var entry in msg.GetProperty("names").EnumerateObject())
            names[entry.Name] = entry.Value.GetString() ?? "";
        flags = new Dictionary<string, string>();
        if (msg.TryGetProperty("flags", out var flagged) && flagged.ValueKind == JsonValueKind.Object)
            foreach (var entry in flagged.EnumerateObject())
                flags[entry.Name] = string.Join(" | ", entry.Value.EnumerateArray().Select(reason => reason.GetString()));
        if (msg.TryGetProperty("names_v", out var nv))
            NamesVersion = nv.GetInt32();
    }

    void AddTick(JsonElement tick)
    {
        bool Is(string name) => tick.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        var reading = new Tick(tick.GetProperty("t").GetDouble(), ReadPairs(tick.GetProperty("rates")),
                               Gap: Is("paused") || Is("gap"), Coarse: Is("coarse"));
        ticks.Add(reading);
        if (ticks.Count > MaxTicks)
            ticks.RemoveAt(0);
        // Note when each device last moved a meaningful amount, for the "active only" view.
        if (!reading.Gap && !reading.Coarse)
            foreach (var (ip, rate) in reading.Rates)
                if (rate.Rx + rate.Tx >= ActiveFloor)
                    lastActive[ip] = reading.Time;
    }

    static Dictionary<string, (long, long)> ReadPairs(JsonElement obj)
    {
        var result = new Dictionary<string, (long, long)>();
        foreach (var entry in obj.EnumerateObject())
            result[entry.Name] = (entry.Value[0].GetInt64(), entry.Value[1].GetInt64());
        return result;
    }

    /// <summary>
    /// Bytes per second per device: the mean of the last few live readings
    /// (the dashboard's "Average over" choice). Gaps and post-restart minute
    /// averages are not live readings and are left out.
    /// </summary>
    Dictionary<string, (double Rx, double Tx)> CurrentSpeeds()
    {
        var recent = ticks.Skip(Math.Max(0, ticks.Count - AverageSeconds)).Where(t => !t.Gap && !t.Coarse).ToList();
        var speeds = new Dictionary<string, (double Rx, double Tx)>();
        foreach (var tick in recent)
            foreach (var (ip, rate) in tick.Rates)
            {
                speeds.TryGetValue(ip, out var sum);
                speeds[ip] = (sum.Rx + (double)rate.Rx / recent.Count, sum.Tx + (double)rate.Tx / recent.Count);
            }
        return speeds;
    }

    /// <summary>True when a device has a duplicate warning that was not cleared from the live view.</summary>
    bool Flagged(string ip) =>
        flags.TryGetValue(ip, out var key) && !(Prefs.Dismissed.TryGetValue(ip, out var cleared) && cleared == key);

    /// <summary>
    /// The device table. Colours follow the ranking by data transferred this
    /// month among the devices not ignored (the biggest user takes slot 0, and
    /// so on for the first 30), whichever way the rows are sorted, so sorting
    /// by speed does not reshuffle the colours.
    /// </summary>
    /// <param name="sort">Most data this month first, or fastest first by combined, download or upload speed.</param>
    /// <param name="boldAbove">Bytes per second above which a device counts as busy; 0 for never.</param>
    public List<DeviceRow> Rows(SortBy sort, double boldAbove)
    {
        var speeds = CurrentSpeeds();
        var ips = new HashSet<string>(totals.Keys);
        if (Prefs.ShowKnown)
            ips.UnionWith(names.Keys);

        long TotalOf(string ip) => totals.TryGetValue(ip, out var t) ? t.Rx + t.Tx : 0;
        Comparison<string> byTotal = (a, b) =>
        {
            int order = TotalOf(b).CompareTo(TotalOf(a));
            return order != 0 ? order : AddressOrder(a).CompareTo(AddressOrder(b));
        };

        var slots = RankSlots();
        var order = ips.ToList();
        if (sort != SortBy.Total)
        {
            double SpeedOf(string ip) => !speeds.TryGetValue(ip, out var s) ? 0
                : sort == SortBy.Download ? s.Rx : sort == SortBy.Upload ? s.Tx : s.Rx + s.Tx;
            order.Sort((a, b) =>
            {
                int bySpeed = SpeedOf(b).CompareTo(SpeedOf(a));
                return bySpeed != 0 ? bySpeed : byTotal(a, b);
            });
        }
        else
        {
            order.Sort(byTotal);
        }

        return order.Select(ip =>
        {
            speeds.TryGetValue(ip, out var speed);
            totals.TryGetValue(ip, out var total);
            return new DeviceRow(ip, names.GetValueOrDefault(ip, ""), speed.Rx, speed.Tx, total.Rx, total.Tx,
                                 slots.GetValueOrDefault(ip, DeviceRow.NoSlot), Prefs.Ignored.Contains(ip), Flagged(ip),
                                 Busy: boldAbove > 0 && speed.Rx + speed.Tx >= boldAbove);
        }).ToList();
    }

    public string NameOf(string ip) => names.GetValueOrDefault(ip, "");

    /// <summary>
    /// True while a device is moving traffic, for the "active only" view. It
    /// stays true for a few seconds after the device goes quiet, so rows do
    /// not flick in and out between bursts.
    /// </summary>
    public bool IsActive(string ip) =>
        ticks.Count > 0 && lastActive.TryGetValue(ip, out double seen) && ticks[^1].Time - seen <= ActiveLingerSeconds;

    /// <summary>
    /// ip -> colour slot. Colours follow the ranking by data transferred this
    /// month among the devices not ignored: the biggest user takes slot 0, and
    /// so on for the first 30. Everything else is drawn as grey "Other".
    /// </summary>
    Dictionary<string, int> RankSlots()
    {
        long TotalOf(string ip) => totals[ip].Rx + totals[ip].Tx;
        var ranked = totals.Keys.Where(ip => !Prefs.Ignored.Contains(ip)).ToList();
        ranked.Sort((a, b) =>
        {
            int order = TotalOf(b).CompareTo(TotalOf(a));
            return order != 0 ? order : AddressOrder(a).CompareTo(AddressOrder(b));
        });
        var slots = new Dictionary<string, int>();
        for (int i = 0; i < ranked.Count && i < Slots; i++)
            slots[ranked[i]] = i;
        return slots;
    }

    /// <summary>
    /// The stacked series for the graph over the last <paramref name="windowSeconds"/>:
    /// one per coloured device in rank order (biggest first, so it sits at the
    /// bottom of the stack), then "Other". Each value is smoothed over the
    /// dashboard's "Average over" seconds, reaching back before the window so
    /// its first points are averaged over as many readings as the rest. Gaps
    /// are skipped, and a coarse point stands on its own.
    /// </summary>
    public GraphData BuildGraph(int windowSeconds)
    {
        if (ticks.Count == 0)
            return GraphData.Empty;
        double from = ticks[^1].Time - windowSeconds;
        int first = ticks.FindIndex(t => t.Time >= from);
        int count = ticks.Count - first;
        int smooth = AverageSeconds;

        var owners = RankSlots().OrderBy(entry => entry.Value).Select(entry => entry.Key).ToList();
        var seriesOf = new Dictionary<string, int>();
        for (int i = 0; i < owners.Count; i++)
            seriesOf[owners[i]] = i;
        int other = owners.Count;
        var down = Enumerable.Range(0, other + 1).Select(_ => new double[count]).ToArray();
        var up = Enumerable.Range(0, other + 1).Select(_ => new double[count]).ToArray();

        for (int i = first; i < ticks.Count; i++)
        {
            int lo = ticks[i].Coarse ? i : Math.Max(0, i - smooth + 1);
            bool Counts(int j) => !ticks[j].Gap && (j == i || !ticks[j].Coarse);
            int span = 0;
            for (int j = lo; j <= i; j++)
                if (Counts(j))
                    span++;
            for (int j = lo; j <= i; j++)
            {
                if (!Counts(j))
                    continue;
                foreach (var (ip, rate) in ticks[j].Rates)
                {
                    if (Prefs.Ignored.Contains(ip))
                        continue;
                    int s = seriesOf.GetValueOrDefault(ip, other);
                    down[s][i - first] += (double)rate.Rx / span;
                    up[s][i - first] += (double)rate.Tx / span;
                }
            }
        }

        List<Series> Build(double[][] values) => values
            .Select((v, s) => new Series(s < other ? owners[s] : null, s < other ? s : DeviceRow.NoSlot, v)).ToList();
        return new GraphData(ticks.GetRange(first, count), Build(down), Build(up));
    }

    /// <summary>Numeric order for IPv4 addresses, so 192.168.1.9 sorts before 192.168.1.10.</summary>
    static uint AddressOrder(string ip)
    {
        if (IPAddress.TryParse(ip, out var address) && address.GetAddressBytes() is { Length: 4 } b)
            return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
        return uint.MaxValue;
    }
}

/// <summary>Number formatting, identical to the dashboard's.</summary>
static class Format
{
    static readonly string[] ByteUnits = { "B", "KB", "MB", "GB", "TB" };
    static readonly string[] ByteRateUnits = { "B/s", "KB/s", "MB/s", "GB/s" };
    static readonly string[] BitRateUnits = { "bit/s", "kbit/s", "Mbit/s", "Gbit/s" };

    // Byte figures use 1024-based units (1 MB = 1,048,576 bytes), as Attix5
    // does. Bit rates keep the networking convention of 1000.
    static string Scale(double value, string[] units, double unitBase)
    {
        int i = 0;
        while (value >= unitBase && i < units.Length - 1)
        {
            value /= unitBase;
            i++;
        }
        string digits = i == 0 || value >= 100 ? "0" : value >= 10 ? "0.0" : "0.00";
        return value.ToString(digits, CultureInfo.InvariantCulture) + " " + units[i];
    }

    public static string Bytes(double bytes) => Scale(bytes, ByteUnits, 1024);

    public static string Rate(double bytesPerSecond, bool bits) =>
        bits ? Scale(bytesPerSecond * 8, BitRateUnits, 1000) : Scale(bytesPerSecond, ByteRateUnits, 1024);
}
