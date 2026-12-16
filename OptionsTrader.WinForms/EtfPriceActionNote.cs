using System.Globalization;
using System.Text;

namespace OptionsTrader.WinForms;

// The day's note of the four ETFs: each chart as it stands after the close, with the session's open / high / low / close, in that
// day's folder of the vault ({date}_{PC}_ETFs_PriceAction.md). Written once per day.
internal static class EtfPriceActionNote
{
    private const string VaultFolder = @"C:\ObsidianVault\RobertVault\0010-Options\12-DailyTrades";
    private const string ImageRoot = @"C:\OptionsData\ChartSnapshots\ETFs\PriceAction";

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
        foreach (var e in entries)
        {
            text.AppendLine($"## {e.Symbol}").AppendLine();
            if (e.Session is { } s)
                text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Apertura {s.Open:F2} · Máximo {s.High:F2} · Mínimo {s.Low:F2} · Cierre {s.Close:F2}")).AppendLine();
            if (e.Png != null)
            {
                var file = Path.Combine(images, $"{e.Symbol}.png");
                File.WriteAllBytes(file, e.Png);
                text.AppendLine($"![{e.Symbol}]({new Uri(file).AbsoluteUri})").AppendLine();
            }
            else text.AppendLine("_(sin imagen)_").AppendLine();
            text.AppendLine("**Notas:**").AppendLine().AppendLine("---").AppendLine();
        }
        File.WriteAllText(path, text.ToString());
    }
}
