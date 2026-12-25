using System.Text.Json;

namespace OptionsTrader.WinForms;

// "Saliendo de Bollinger con Volatilidad" (panel 2 of the Charts tab): the arrows the live candle fired, kept on disk so they come back when the
// chart is reloaded or the app restarted. One line per arrow in C:\OptionsData\BbVol\{SYMBOL}_{yyyyMMdd}.jsonl ({"time":unix seconds,"dir":"up"|"down","kind":"arrow"|"dot","ts":unix seconds of the instant it fired}; the last line of a candle and kind wins; a line without kind is an arrow).
internal static class BbVolSignalStore
{
    private static readonly string Folder = @"C:\OptionsData\BbVol";
    private static readonly object Gate = new();

    private static string PathFor(string symbol, DateTime day) =>
        Path.Combine(Folder, $"{symbol.TrimStart('$')}_{day:yyyyMMdd}.jsonl");

    // The arrow's own day (Eastern, as the session counts it) decides its file.
    public static void Append(string symbol, long time, string dir, string kind = "arrow", long? ts = null)
    {
        try
        {
            var eastern = TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeSeconds(time).UtcDateTime, TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"));
            lock (Gate)
            {
                Directory.CreateDirectory(Folder);
                File.AppendAllText(PathFor(symbol, eastern.Date), JsonSerializer.Serialize(new { time, dir, kind, ts }) + Environment.NewLine);
            }
        }
        catch { /* best-effort: an arrow that is not saved is still on the chart */ }
    }

    // The arrows of the last days (the chart keeps 3 days of candles), as the JSON array chart.html takes.
    public static string LoadRecentJson(string symbol, int days = 5)
    {
        var list = new List<object>();
        try
        {
            lock (Gate)
            {
                for (var i = 0; i < days; i++)
                {
                    var path = PathFor(symbol, DateTime.Today.AddDays(-i));
                    if (!File.Exists(path)) continue;
                    foreach (var line in File.ReadLines(path))
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(line);
                            list.Add(new { time = doc.RootElement.GetProperty("time").GetInt64(), dir = doc.RootElement.GetProperty("dir").GetString(), kind = doc.RootElement.TryGetProperty("kind", out var k) ? k.GetString() : "arrow", ts = doc.RootElement.TryGetProperty("ts", out var tsEl) && tsEl.ValueKind == JsonValueKind.Number ? tsEl.GetInt64() : (long?)null });
                        }
                        catch { /* a damaged line is skipped */ }
                    }
                }
            }
        }
        catch { }
        return JsonSerializer.Serialize(list);
    }
}

// Settings > "BB Vol": show the arrows or not (the analysis and the saving go on either way). On by default (no file yet = on).
internal static class BbVolSettingsStore
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OptionsTrader", "bbvol.json");

    public static bool Visible => Load(); // read each time: several instances share the file

    private static bool Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return true;
            using var doc = JsonDocument.Parse(File.ReadAllText(SettingsPath));
            return !doc.RootElement.TryGetProperty("Visible", out var val) || val.GetBoolean();
        }
        catch { return true; }
    }

    public static void Save(bool value)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new { Visible = value }));
        }
        catch { /* best-effort */ }
    }
}
