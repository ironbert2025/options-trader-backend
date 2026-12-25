using System.Globalization;
using System.Text;

namespace OptionsTrader.WinForms;

// "Tendencias del día": at 9:29:45 ET each symbol takes the initial state of the day — the two trend words of the 1h header and whether the
// price is exposed (outside the Bollinger(20,2) of the 15m RTH chart). When both words are Alcista or Bajista (and not struck), one row goes to
// Alcista-Alcista.md / Bajista-Bajista.md / Alcista-Bajista.md / Bajista-Alcista.md (Fecha, Simbolo, Expuesto, Estrategia). When the "CT 15Min" / "Sal BB Vol" button is touched the
// row's Estrategia is filled; if the initial state was NOT one of those four pairs, the row goes to General.md instead (button touched only).
// The notes sit in the 12-DailyTrades folder next to CT15Min.md as Markdown tables (Obsidian renders them). One process per symbol writes the
// same files, so a write is a read-modify-replace under a cross-process mutex; if the file is in use the write is retried every 30 s (up to 10 minutes).
internal static class TrendDayRecorder
{
    private const string Folder = @"C:\ObsidianVault\RobertVault\0010-Options\12-DailyTrades";
    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
    private static readonly TimeOnly SnapshotAt = new(9, 29, 45);

    private sealed class DayState
    {
        public DateOnly Day;
        public bool HasSnapshot;
        public string LongText = "", ShortText = "";
        public bool LongStruck, ShortStruck, Exposed;
        public List<string> Strategies = new();
    }

    private sealed class Pending
    {
        public required string File;
        public required string[] Header;
        public required string[] Row;
        public int Attempts;
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, DayState> States = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<Pending> Queue = new();
    private static System.Threading.Timer? _retryTimer;
    private static Action<string>? _log;

    private static DateTime NowEastern() => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Eastern);

    // ---- the initial state of the day (memory + a small file per symbol, so a restart later in the day keeps it)
    private static string SnapshotPath(string symbol) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OptionsTrader", $"trend_initial_{symbol}.txt");

    private static DayState StateFor(string symbol)
    {
        var today = DateOnly.FromDateTime(NowEastern());
        if (States.TryGetValue(symbol, out var st) && st.Day == today) return st;
        st = new DayState { Day = today };
        try
        {
            var path = SnapshotPath(symbol);
            if (File.Exists(path))
            {
                var l = File.ReadAllLines(path);
                if (l.Length >= 7 && l[0].Trim() == today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                {
                    st.LongText = l[1]; st.LongStruck = l[2] == "1"; st.ShortText = l[3]; st.ShortStruck = l[4] == "1"; st.Exposed = l[5] == "1";
                    st.Strategies = l[6].Split('+', StringSplitOptions.RemoveEmptyEntries).ToList();
                    st.HasSnapshot = l[1].Length > 0; // a file saved only for a strategy (no snapshot yet) has empty words
                }
            }
        }
        catch { /* unreadable = no snapshot */ }
        States[symbol] = st;
        return st;
    }

    private static void SaveState(string symbol, DayState st)
    {
        try
        {
            var path = SnapshotPath(symbol);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllLines(path, new[]
            {
                st.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), st.LongText, st.LongStruck ? "1" : "0", st.ShortText,
                st.ShortStruck ? "1" : "0", st.Exposed ? "1" : "0", string.Join("+", st.Strategies)
            });
        }
        catch { /* best effort */ }
    }

    // Called around 9:29:45 ET (once the symbol has live ticks): takes the initial state, once per day, and writes the row when it is one of the four pairs.
    public static void TakeSnapshot(string symbol, (string Text, bool Struck) longWord, (string Text, bool Struck) shortWord, bool exposed, Action<string> log)
    {
        lock (Gate)
        {
            _log = log;
            var st = StateFor(symbol);
            if (st.HasSnapshot) return;
            st.LongText = longWord.Text; st.LongStruck = longWord.Struck;
            st.ShortText = shortWord.Text; st.ShortStruck = shortWord.Struck;
            st.Exposed = exposed;
            st.HasSnapshot = true;
            SaveState(symbol, st);
            WriteRow(symbol, st);
        }
    }

    // A strategy button ("CT15Min" / "SalBBVol" / "EntBBVol") was touched. happened = false (right click): the conditions were there but the
    // strategy did not happen — kept as "~Name" in the list and written struck through. The last click wins; no duplicates.
    public static void NoteStrategy(string symbol, string strategy, Action<string> log, bool happened = true)
    {
        lock (Gate)
        {
            _log = log;
            var st = StateFor(symbol);
            var entry = happened ? strategy : "~" + strategy;
            var at = st.Strategies.FindIndex(x => x.TrimStart('~') == strategy);
            if (at >= 0) st.Strategies[at] = entry; else st.Strategies.Add(entry);
            if (st.HasSnapshot)
            {
                SaveState(symbol, st);
                WriteRow(symbol, st);
            }
            else if (TimeOnly.FromDateTime(NowEastern()) < SnapshotAt)
                SaveState(symbol, st); // before the initial state exists: remembered, written together with the row at 9:29:45
            else
            {
                // No initial state today (the app started after 9:29:45): the row still goes to General.md (Tendencia "—") so the statistics keep it.
                SaveState(symbol, st);
                WriteRow(symbol, st);
            }
        }
    }

    private static bool IsPair(DayState st) =>
        !st.LongStruck && !st.ShortStruck && st.LongText is "Alcista" or "Bajista" && st.ShortText is "Alcista" or "Bajista";

    private static string Describe(string text, bool struck) => struck ? $"{text} (tachada)" : text;

    private static void WriteRow(string symbol, DayState st)
    {
        var pair = IsPair(st);
        if (!pair && st.Strategies.Count == 0) return; // General only fills when a button is touched
        var date = st.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var expuesto = st.Exposed ? "Exp" : string.Empty;
        var estrategia = string.Join("+", st.Strategies.Select(x => x.StartsWith('~') ? $"~~{x[1..]}~~" : x));
        string file; string[] header, row;
        if (pair)
        {
            file = $"{st.LongText}-{st.ShortText}.md"; // the four combinations, one file each
            header = new[] { "Fecha", "Simbolo", "Expuesto", "Estrategia" };
            row = new[] { date, symbol, expuesto, estrategia };
        }
        else
        {
            file = "General.md";
            header = new[] { "Fecha", "Simbolo", "Expuesto", "Estrategia", "Tendencia" };
            var tendencia = st.HasSnapshot ? $"{Describe(st.LongText, st.LongStruck)} - {Describe(st.ShortText, st.ShortStruck)}" : "—";
            row = new[] { date, symbol, expuesto, estrategia, tendencia };
        }
        // a newer row of the same symbol/day/file replaces the one waiting for a retry
        Queue.RemoveAll(p => p.File == file && p.Row[0] == date && p.Row[1] == symbol);
        var item = new Pending { File = file, Header = header, Row = row };
        if (!TryUpsert(item)) Enqueue(item);
    }

    private static void Enqueue(Pending item)
    {
        Queue.Add(item);
        _log?.Invoke($"Tendencias: {item.File} no se pudo escribir (¿archivo en uso?) — reintento cada 30 s.");
        _retryTimer ??= new System.Threading.Timer(_ => Retry(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    private static void Retry()
    {
        lock (Gate)
        {
            foreach (var item in Queue.ToList())
            {
                if (TryUpsert(item)) { Queue.Remove(item); continue; }
                if (++item.Attempts >= 20) { Queue.Remove(item); _log?.Invoke($"Tendencias: {item.File} sigue bloqueado — se descarta la fila de {item.Row[1]}."); }
            }
            if (Queue.Count == 0) { _retryTimer?.Dispose(); _retryTimer = null; }
        }
    }

    private static string MdRow(string[] cells) => "| " + string.Join(" | ", cells) + " |";

    // Replaces the row of the same date + symbol or appends a new one; the file is rewritten whole (it is tiny) through a temp file.
    private static bool TryUpsert(Pending item)
    {
        Mutex? mutex = null;
        var owned = false;
        string? tmp = null;
        try
        {
            mutex = new Mutex(false, @"Global\OptionsTraderTrendCsv");
            try { owned = mutex.WaitOne(5000); } catch (AbandonedMutexException) { owned = true; }
            if (!owned) return false;

            Directory.CreateDirectory(Folder);
            var path = Path.Combine(Folder, item.File);
            var lines = new List<string>();
            if (File.Exists(path))
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                for (string? line; (line = reader.ReadLine()) != null;)
                    if (line.Length > 0) lines.Add(line);
            }
            if (lines.Count < 2)
            {
                lines.Clear();
                lines.Add(MdRow(item.Header));
                lines.Add("|" + string.Concat(item.Header.Select(_ => "---|")));
            }
            var newLine = MdRow(item.Row);
            var idx = lines.FindIndex(2, l =>
            {
                var f = l.Trim().Trim('|').Split('|');
                return f.Length >= 2 && f[0].Trim() == item.Row[0] && f[1].Trim() == item.Row[1];
            });
            if (idx >= 2) lines[idx] = newLine; else lines.Add(newLine);

            tmp = path + ".tmp";
            File.WriteAllLines(tmp, lines, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true); // fails while something holds the file open
            tmp = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            if (tmp != null) { try { File.Delete(tmp); } catch { /* leftover temp */ } }
            if (owned) { try { mutex!.ReleaseMutex(); } catch { /* not owned */ } }
            mutex?.Dispose();
        }
    }
}
