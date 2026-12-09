using System.Globalization;
using System.Text.Json;

namespace OptionsTrader.WinForms;

// The journal of the zones the user points at with an arrow in ToS Imagen: one row per arrow, in C:\OptionsData\ZoneJournal\zones_yyyy-MM-dd.jsonl
// (one file per session day, so the desktop's and the laptop's files merge by copying). Rows are rewritten as the day goes on:
// drawn -> touched -> fired (the rebound signal). Statistics are read from these files (tools\zone_stats.py).
internal static class ZoneJournal
{
    public const string Folder = @"C:\OptionsData\ZoneJournal";
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    // What the page evaluated for one arrow (indexes are 15m candles of the session: 0 = 9:30 ... 25 = 15:45; -1 = none).
    internal sealed record Evaluation(string Key, string Day, double P1, double P2, int FromI, string? Kind, double? Proximal, double? Distal,
        string? Error, int TouchedI, int SignalI, bool Through);

    internal sealed class Row
    {
        public string Key { get; set; } = "";
        public string Symbol { get; set; } = "";
        public string Day { get; set; } = "";
        public int Weekday { get; set; }             // 1 = Monday ... 5 = Friday
        public string WeekdayName { get; set; } = "";
        public string? Kind { get; set; }             // SZ / DZ
        public double? Proximal { get; set; }
        public double? Distal { get; set; }
        public string? Error { get; set; }            // the zone could not be resolved ("zona sin distal"...)
        public double ArrowFrom { get; set; }
        public double ArrowTo { get; set; }
        public int FromI { get; set; }
        public string DrawnAt { get; set; } = "";     // Eastern wall clock when the journal first saw the arrow
        public bool Touched { get; set; }
        public string? TouchedBar { get; set; }       // start of the 15m candle that first reached the proximal
        public bool Fired { get; set; }               // the rebound signal happened
        public string? FiredBar { get; set; }
        public bool? Through { get; set; }            // the price went past the distal before the signal
        public string? FiredAt { get; set; }          // Eastern wall clock when the journal saw the signal
        public string? DrawnImage { get; set; }
        public string? FiredImage { get; set; }
        public string Machine { get; set; } = Environment.MachineName;
    }

    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
    private static string Clock() => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Eastern).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    private static string BarTime(int i) { var t = 9 * 60 + 30 + i * 15; return $"{t / 60:00}:{t % 60:00}"; }
    private static string FilePath(string day) => Path.Combine(Folder, $"zones_{day}.jsonl");
    internal static string ImagePath(string key, string kind) =>
        Path.Combine(Folder, "images", Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..12] + $"_{kind}.png");

    // Merges the page's evaluations into that day's file. Returns which rows are new (drawn) or have just fired, so their images can be taken.
    internal static (List<Row> NewRows, List<Row> NewlyFired) Upsert(string symbol, string day, IEnumerable<Evaluation> evaluations)
    {
        var newRows = new List<Row>();
        var newlyFired = new List<Row>();
        if (!DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return (newRows, newlyFired);
        lock (Gate)
        {
            Directory.CreateDirectory(Folder);
            var rows = Load(day);
            foreach (var e in evaluations)
            {
                var row = rows.FirstOrDefault(r => r.Key == e.Key && r.Symbol == symbol);
                if (row == null)
                {
                    row = new Row
                    {
                        Key = e.Key, Symbol = symbol, Day = day, Weekday = (int)date.DayOfWeek, WeekdayName = date.DayOfWeek.ToString(),
                        ArrowFrom = e.P1, ArrowTo = e.P2, FromI = e.FromI, DrawnAt = Clock()
                    };
                    rows.Add(row);
                    newRows.Add(row);
                }
                if (e.Kind != null) { row.Kind = e.Kind; row.Proximal = e.Proximal; row.Distal = e.Distal; row.Error = null; }
                else if (row.Kind == null) row.Error = e.Error; // never lose a resolved zone to a later failure to resolve it
                if (e.TouchedI >= 0 && !row.Touched) { row.Touched = true; row.TouchedBar = BarTime(e.TouchedI); }
                if (e.SignalI >= 0)
                {
                    if (!row.Fired) newlyFired.Add(row);
                    row.Fired = true; row.FiredBar = BarTime(e.SignalI); row.Through = e.Through;
                    row.FiredAt ??= Clock();
                    if (!row.Touched) { row.Touched = true; row.TouchedBar ??= row.FiredBar; }
                }
            }
            Save(day, rows);
        }
        return (newRows, newlyFired);
    }

    internal static void SetImage(string symbol, string day, string key, string kind, string path)
    {
        lock (Gate)
        {
            var rows = Load(day);
            var row = rows.FirstOrDefault(r => r.Key == key && r.Symbol == symbol);
            if (row == null) return;
            if (kind == "drawn") row.DrawnImage = path; else row.FiredImage = path;
            Save(day, rows);
        }
    }

    private static List<Row> Load(string day)
    {
        var path = FilePath(day);
        var rows = new List<Row>();
        if (!File.Exists(path)) return rows;
        foreach (var line in File.ReadAllLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try { if (JsonSerializer.Deserialize<Row>(line, Json) is { } r) rows.Add(r); } catch { /* a damaged line is skipped */ }
        }
        return rows;
    }

    private static void Save(string day, List<Row> rows)
    {
        var path = FilePath(day);
        var temp = path + ".tmp";
        File.WriteAllLines(temp, rows.OrderBy(r => r.Symbol).ThenBy(r => r.DrawnAt).Select(r => JsonSerializer.Serialize(r, Json)));
        File.Move(temp, path, true);
    }
}
