using System.Globalization;
using System.Text;

namespace OptionsTrader.WinForms;

// One line per CLOSED position (Practice, Demo or Real) in C:\OptionsData\Stats\trade_stats.csv, for statistics by symbol, Call/Put and
// distance from the ATM. Each PC keeps its own file; the instances of the PC share it.
// Level: the strike's position from the ATM at the Open, as in the options grid; negative when it was in the money.
// DeltaSpot: spot move from Open to Close, positive when it favored the position (up for a Call, down for a Put); empty when unknown.
// Date / WeekDay / Time are those of the Open, Eastern time.
internal static class TradeStatsCsv
{
    private const string Folder = @"C:\OptionsData\Stats";
    private static readonly string FilePath = Path.Combine(Folder, "trade_stats.csv");
    // Where a line goes when the main file stays locked (open in Excel): same format, nothing is lost.
    private static readonly string PendingPath = Path.Combine(Folder, "trade_stats_pending.csv");
    private const string Header = "TradeType,Symbol,Type,Level,PnL%,DeltaSpot,Date,WeekDay,Time,Duration";

    public static void Append(string tradeType, string symbol, string optionType, int level, bool itm, decimal pnlPercent,
        decimal? entrySpot, decimal? exitSpot, DateTime openedEt, TimeSpan duration)
    {
        try
        {
            var inv = CultureInfo.InvariantCulture;
            var call = optionType.Equals("CALL", StringComparison.OrdinalIgnoreCase);
            var delta = entrySpot is > 0m && exitSpot is > 0m
                ? (call ? exitSpot.Value - entrySpot.Value : entrySpot.Value - exitSpot.Value).ToString("0.00", inv)
                : string.Empty;
            var line = string.Join(",",
                tradeType, symbol.TrimStart('$'), call ? "CALL" : "PUT",
                level > 0 ? (itm ? -level : level).ToString(inv) : string.Empty,
                pnlPercent.ToString("0.0", inv), delta,
                openedEt.ToString("yyyy-MM-dd", inv), openedEt.DayOfWeek.ToString(), openedEt.ToString("HH:mm:ss", inv),
                string.Create(inv, $"{(int)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}"));

            Directory.CreateDirectory(Folder);
            if (!TryWrite(FilePath, line)) TryWrite(PendingPath, line);
        }
        catch { /* statistics must never get in the way of closing a position */ }
    }

    private static bool TryWrite(string path, string line)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
                var isNew = stream.Length == 0;
                stream.Seek(0, SeekOrigin.End);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                if (isNew) writer.WriteLine(Header);
                writer.WriteLine(line);
                return true;
            }
            catch (IOException) { Thread.Sleep(50); }
        }
        return false;
    }
}
