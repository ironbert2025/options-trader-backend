using System.Globalization;

namespace OptionsTrader.WinForms;

// Persists T-Line drawings per symbol AND panel (modeTag), so panel 1 (1h) and panel 2 (15m RTH)
// each keep their own fully independent set of lines instead of sharing one file — multiple lines
// per panel are allowed (no "1 at a time" cap). Times are the same "ET digits disguised as UTC"
// epoch seconds chart.html already works in (see ChartPanel.ToChartJson) — stored and round-tripped
// as opaque longs here, never interpreted as a real UTC instant on the C# side.
internal static class TLineStore
{
    private const string OutputFolder = @"C:\OptionsData\ChartDrawings";
    private const string Header = "Time1,Price1,Time2,Price2,Created";
    private static readonly TimeZoneInfo EasternZone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");

    private static string PathFor(string symbol, string modeTag) => Path.Combine(OutputFolder, symbol, $"{symbol}_TLines_{modeTag}.csv");

    public static List<(long T1, decimal P1, long T2, decimal P2)> Load(string symbol, string modeTag) =>
        LoadWithCreated(symbol, modeTag).Select(l => (l.T1, l.P1, l.T2, l.P2)).ToList();

    // Each line with the day it was drawn (the optional 5th column; null for a line saved before it existed).
    public static List<(long T1, decimal P1, long T2, decimal P2, DateOnly? Created)> LoadWithCreated(string symbol, string modeTag)
    {
        var path = PathFor(symbol, modeTag);
        var result = new List<(long, decimal, long, decimal, DateOnly?)>();
        if (!File.Exists(path)) return result;

        try
        {
            var lines = File.ReadAllLines(path);
            for (int i = 1; i < lines.Length; i++)
            {
                var parts = lines[i].Split(',');
                if (parts.Length < 4) continue;
                if (!long.TryParse(parts[0], out var t1)) continue;
                if (!decimal.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var p1)) continue;
                if (!long.TryParse(parts[2], out var t2)) continue;
                if (!decimal.TryParse(parts[3], NumberStyles.Any, CultureInfo.InvariantCulture, out var p2)) continue;
                DateOnly? created = parts.Length >= 5 && DateOnly.TryParseExact(parts[4].Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var c) ? c : null;
                result.Add((t1, p1, t2, p2, created));
            }
        }
        catch
        {
            // Corrupt/partial file — treat as empty; the next Append rebuilds it cleanly.
        }
        return result;
    }

    public static DateOnly TodayEastern() => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone));

    // created: the day the line was drawn (today when null). A line copied from another store keeps its own day.
    public static void Append(string symbol, string modeTag, long t1, decimal p1, long t2, decimal p2, DateOnly? created = null)
    {
        var path = PathFor(symbol, modeTag);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var isNew = !File.Exists(path);
        using var writer = new StreamWriter(path, append: true);
        if (isNew) writer.WriteLine(Header);
        writer.WriteLine(Row(t1, p1, t2, p2, created ?? TodayEastern()));
    }

    private static string Row(long t1, decimal p1, long t2, decimal p2, DateOnly? created) =>
        $"{t1},{p1.ToString(CultureInfo.InvariantCulture)},{t2},{p2.ToString(CultureInfo.InvariantCulture)}" +
        (created != null ? "," + created.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Empty);

    public static void Clear(string symbol, string modeTag)
    {
        var path = PathFor(symbol, modeTag);
        if (File.Exists(path)) File.Delete(path);
    }

    // Removes the first stored line whose 4 values exactly match (identifies a line since it has
    // no separate id) — used when the user deletes a T-Line via the Delete key so it doesn't come
    // back on the next session.
    public static void Remove(string symbol, string modeTag, long t1, decimal p1, long t2, decimal p2)
    {
        var path = PathFor(symbol, modeTag);
        var existing = LoadWithCreated(symbol, modeTag);
        var idx = existing.FindIndex(l => l.T1 == t1 && l.P1 == p1 && l.T2 == t2 && l.P2 == p2);
        if (idx == -1) return;
        existing.RemoveAt(idx);
        Rewrite(path, existing);
    }

    private static void Rewrite(string path, List<(long T1, decimal P1, long T2, decimal P2, DateOnly? Created)> lines)
    {
        using var writer = new StreamWriter(path, append: false);
        writer.WriteLine(Header);
        foreach (var l in lines) writer.WriteLine(Row(l.T1, l.P1, l.T2, l.P2, l.Created));
    }

    // ---- Expiry (panel 2 / the "RTH" store only): a line drawn on day D lives all of D and all of the next trading day, and is gone
    // from the morning of the second trading day after D (Mon -> Mon and Tue, gone Wed; Fri -> Fri and Mon, gone Tue). Weekends do not count;
    // holidays are not known. The drawing day is the stored one, or, for a line saved before that existed, the day of its 2nd click.
    private static DateOnly DrawnDay(DateOnly? created, long t2) =>
        created ?? DateOnly.FromDateTime(DateTime.UnixEpoch.AddSeconds(t2)); // t2 is "ET digits disguised as UTC": its date is the ET date

    public static DateOnly ExpiryDay(DateOnly? created, long t2)
    {
        var day = DrawnDay(created, t2);
        for (var counted = 0; counted < 2;)
        {
            day = day.AddDays(1);
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) counted++;
        }
        return day;
    }

    public static bool IsExpired(DateOnly? created, long t2, DateOnly todayEastern) => todayEastern >= ExpiryDay(created, t2);

    // Drops the expired lines of a store from its file; returns how many went.
    public static int RemoveExpired(string symbol, string modeTag)
    {
        var path = PathFor(symbol, modeTag);
        var existing = LoadWithCreated(symbol, modeTag);
        var today = TodayEastern();
        var kept = existing.Where(l => !IsExpired(l.Created, l.T2, today)).ToList();
        if (kept.Count == existing.Count) return 0;
        Rewrite(path, kept);
        return existing.Count - kept.Count;
    }
}
