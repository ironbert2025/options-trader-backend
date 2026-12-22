using System.Text;

namespace OptionsTrader.WinForms;

// The day's note of the four ETFs ({date}_{PC}_ETFs_PriceAction.md, in that day's folder of the vault): one entry per 15-minute candle,
// 9:30 to 16:00 — the time, the four ToS Imagen charts 2 x 2 and, under them, the five charts of Block Mov.
internal static class EtfPriceActionNote
{
    private const string VaultFolder = @"C:\ObsidianVault\RobertVault\0010-Options\12-DailyTrades";
    private const string ImageRoot = @"C:\OptionsData\ChartSnapshots\ETFs\PriceAction";

    private static readonly string[] Layout = { "SPY", "QQQ", "IWM", "DIA" };

    public sealed record Entry(string Symbol, byte[]? Png);

    public static string PathFor(DateTime day) =>
        Path.Combine(VaultFolder, day.ToString("yyyy_MM_dd"), $"{day:yyyy_MM_dd}_{Environment.MachineName}_ETFs_PriceAction.md");

    private static string ImageFolder(DateTime day) => Path.Combine(ImageRoot, day.ToString("yyyyMMdd"));

    // One writer per candle: false when this entry was already taken (restart, or a second instance with the ETFs window open).
    public static bool TryClaim(DateTime boundary)
    {
        try
        {
            Directory.CreateDirectory(ImageFolder(boundary));
            using var claim = new FileStream(Path.Combine(ImageFolder(boundary), $"{boundary:HHmm}.done"), FileMode.CreateNew);
            return true;
        }
        catch (IOException) { return false; }
    }

    public static void Append(DateTime boundary, IReadOnlyList<Entry> entries, byte[]? blockPng)
    {
        var path = PathFor(boundary);
        var images = ImageFolder(boundary);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Directory.CreateDirectory(images);

        string Image(string name, byte[] png)
        {
            var file = Path.Combine(images, $"{boundary:HHmm}_{name}.png");
            File.WriteAllBytes(file, png);
            return $"![]({new Uri(file).AbsoluteUri})";
        }

        var text = new StringBuilder();
        if (!File.Exists(path)) text.AppendLine($"# ETFs — Price Action — {boundary:yyyy-MM-dd}").AppendLine();
        text.AppendLine($"**{boundary:HH:mm:ss}{(boundary.TimeOfDay == new TimeSpan(9, 30, 0) ? " — Open" : string.Empty)}**").AppendLine();
        // two by two, in the order given: SPY and QQQ above, IWM and DIA below (a Markdown table needs its header row: left empty)
        text.AppendLine("| | |").AppendLine("|---|---|");
        foreach (var pair in entries.OrderBy(e => Array.IndexOf(Layout, e.Symbol)).Chunk(2))
            text.AppendLine("| " + string.Join(" | ", pair.Select(e => e.Png == null ? "_(sin imagen)_" : Image(e.Symbol, e.Png))) + " |");
        text.AppendLine();
        text.AppendLine(blockPng == null ? "_(sin imagen de Mov en Bloque)_" : Image("bloque", blockPng)).AppendLine();
        text.AppendLine("---").AppendLine();
        File.AppendAllText(path, text.ToString());
    }
}
