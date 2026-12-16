using System.Globalization;
using System.Text;

namespace OptionsTrader.WinForms;

// The day's note of the four ETFs: each chart as it stands after the close, with the session's open / high / low / close, in that
// day's folder of the vault ({date}_{PC}_ETFs_PriceAction.md). Written once per day.
internal static class EtfPriceActionNote
{
    private const string VaultFolder = @"C:\ObsidianVault\RobertVault\0010-Options\12-DailyTrades";
    private const string ImageRoot = @"C:\OptionsData\ChartSnapshots\ETFs\PriceAction";

    private static readonly string[] Layout = { "SPY", "QQQ", "IWM", "DIA" };

    public sealed record Entry(string Symbol, byte[]? Png, (decimal Open, decimal High, decimal Low, decimal Close)? Session);

    public static string PathFor(DateTime day) =>
        Path.Combine(VaultFolder, day.ToString("yyyy_MM_dd"), $"{day:yyyy_MM_dd}_{Environment.MachineName}_ETFs_PriceAction.md");

    public static void Write(DateTime day, IReadOnlyList<Entry> entries)
    {
        var path = PathFor(day);
        var images = Path.Combine(ImageRoot, day.ToString("yyyyMMdd"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Directory.CreateDirectory(images);
        var text = new StringBuilder();
        text.AppendLine($"# ETFs — Price Action — {day:yyyy-MM-dd}").AppendLine();
        // two by two, in the order given: SPY and QQQ above, IWM and DIA below
        foreach (var pair in entries.OrderBy(e => Array.IndexOf(Layout, e.Symbol)).Chunk(2))
        {
            string Row(Func<Entry, string> cell) => "| " + string.Join(" | ", pair.Select(cell)) + " |";
            text.AppendLine(Row(e => e.Symbol));
            text.AppendLine(Row(_ => "---"));
            text.AppendLine(Row(e =>
            {
                if (e.Png == null) return "_(sin imagen)_";
                var file = Path.Combine(images, $"{e.Symbol}.png");
                File.WriteAllBytes(file, e.Png);
                return $"![{e.Symbol}]({new Uri(file).AbsoluteUri})";
            }));
            text.AppendLine(Row(e => e.Session is { } s
                ? string.Create(CultureInfo.InvariantCulture, $"Apertura {s.Open:F2} · Máximo {s.High:F2} · Mínimo {s.Low:F2} · Cierre {s.Close:F2}")
                : ""));
            text.AppendLine().AppendLine($"**Notas {string.Join(" / ", pair.Select(e => e.Symbol))}:**").AppendLine().AppendLine("---").AppendLine();
        }
        File.WriteAllText(path, text.ToString());
    }
}
