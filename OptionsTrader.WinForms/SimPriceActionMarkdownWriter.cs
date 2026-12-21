namespace OptionsTrader.WinForms;

// One "Cargar" of the Simulator = one run: where its combined panel-1+2 screenshots go and which
// markdown note references them. Each Cargar gets its OWN image folder (timestamped), so reloading the
// same data day never overwrites images an earlier note still points at.
internal sealed class SimPriceActionRun
{
    public required string Symbol { get; init; }
    public required DateOnly DataDate { get; init; }
    public required DateTime Started { get; init; }
    public required string MdPath { get; init; }
    public required string ImageFolder { get; init; }
    public string HeaderLine { get; init; } = string.Empty;
    public string ReloadLabel { get; init; } = "Recarga"; // separator word when this run appends to an existing note
    public bool HeaderDone { get; set; }
}

// Simulator "RTH Price Action" note (..._RTH_PriceAction.md): the combined panel 1 + panel 2 screenshot
// at the close of every 15m candle, plus one at each Bollinger-momentum event (Validación / Toque).
// Candle-close entries sit at the left margin (the vertical line of images); event entries are
// indented to the right so they stand out. Append-only — a replay takes ~6.5 h, so entries are
// written as they happen. The name carries symbol + data date so it never clashes with the live
// app's daily "{date}_{PC}_RTH_PriceAction.md" (see DailyChartSnapshotsMarkdownWriter).
internal static class SimPriceActionMarkdownWriter
{
    private const string VaultFolder = @"C:\ObsidianVault\RobertVault\0010-Options\12-DailyTrades";
    private const string ImagesRoot = @"C:\OptionsData\Simulator\PriceAction";

    // Inline em-spaces in front of the label/image: plain Markdown + HTML entities, so the shift to the
    // right survives any renderer (a <div> wrapper around Markdown is not reliable in Obsidian). Tune here.
    private static readonly string EventIndent = string.Concat(Enumerable.Repeat("&emsp;", 6));

    public static SimPriceActionRun CreateRun(string symbol, DateOnly dataDate, DateOnly? exp)
    {
        var started = DateTime.Now;
        var runDateStr = started.ToString("yyyy_MM_dd");
        var expPart = exp.HasValue ? $"_exp{exp.Value:yyyyMMdd}" : string.Empty;
        var fileName = $"{runDateStr}_{Environment.MachineName}_{symbol}_Sim_{dataDate:yyyy_MM_dd}{expPart}_RTH_PriceAction.md";
        return new SimPriceActionRun
        {
            Symbol = symbol,
            DataDate = dataDate,
            Started = started,
            MdPath = Path.Combine(VaultFolder, runDateStr, fileName),
            ImageFolder = Path.Combine(ImagesRoot, symbol, dataDate.ToString("yyyyMMdd"), started.ToString("yyyyMMdd_HHmmss")),
            HeaderLine = $"# {symbol} — Price Action RTH (simulación) — datos {dataDate:yyyy-MM-dd}{(exp.HasValue ? $" · exp {exp.Value:yyyy-MM-dd}" : string.Empty)}"
        };
    }

    // Simulator PUT/CALL setup note (..._BBSetup.md): one entry per signal with a description of what held and the combined
    // panel 1 + 2 image at that moment. Apart from the candle-close note so only the signals are in it; its own image
    // folder per Cargar, like CreateRun.
    public static SimPriceActionRun CreateSetupRun(string symbol, DateOnly dataDate, DateOnly? exp)
    {
        var started = DateTime.Now;
        var runDateStr = started.ToString("yyyy_MM_dd");
        var expPart = exp.HasValue ? $"_exp{exp.Value:yyyyMMdd}" : string.Empty;
        return new SimPriceActionRun
        {
            Symbol = symbol,
            DataDate = dataDate,
            Started = started,
            MdPath = Path.Combine(VaultFolder, runDateStr, $"{runDateStr}_{Environment.MachineName}_{symbol}_Sim_{dataDate:yyyy_MM_dd}{expPart}_BBSetup.md"),
            ImageFolder = Path.Combine(@"C:\OptionsData\Simulator\BbSetup", symbol, dataDate.ToString("yyyyMMdd"), started.ToString("yyyyMMdd_HHmmss")),
            HeaderLine = $"# {symbol} — Señales PUT/CALL (Bollinger 15m RTH, simulación) — datos {dataDate:yyyy-MM-dd}{(exp.HasValue ? $" · exp {exp.Value:yyyy-MM-dd}" : string.Empty)}"
        };
    }

    // One signal: a heading (time + direction + candle), the description lines, then the image — or the reason there is none.
    public static void AppendSetup(SimPriceActionRun run, string heading, string details, string? imagePath, string? noteWhenNoImage) =>
        Append(run, $"### {heading}\n\n{details}\n\n" + (imagePath != null
            ? $"{ImageMarkdown(imagePath)}\n\n"
            : $"_({noteWhenNoImage ?? "sin imagen: captura no disponible"})_\n\n"));

    // Live Charts tab: ONE note per symbol per trading day ({date}_{PC}_{SYMBOL}_RTH_PriceAction.md), kept
    // apart from the all-tickers Open/Close note (DailyChartSnapshotsMarkdownWriter), which is rewritten
    // whole at the close and would erase these entries. Images sit with the other live snapshots.
    public static SimPriceActionRun CreateLiveRun(string symbol, DateOnly day)
    {
        var started = DateTime.Now;
        var dayStr = day.ToString("yyyy_MM_dd");
        return new SimPriceActionRun
        {
            Symbol = symbol,
            DataDate = day,
            Started = started,
            MdPath = Path.Combine(VaultFolder, dayStr, $"{dayStr}_{Environment.MachineName}_{symbol}_RTH_PriceAction.md"),
            ImageFolder = Path.Combine(@"C:\OptionsData\ChartSnapshots", symbol, "PriceAction", day.ToString("yyyyMMdd")),
            HeaderLine = $"# {symbol} — Price Action RTH — {day:yyyy-MM-dd}",
            ReloadLabel = "Reinicio"
        };
    }

    // Live Charts tab, 1-minute note: one entry per minute between 9:30 and 11:00 Eastern ({date}_{PC}_{SYMBOL}_RTH_1Min.md),
    // with its own image folder so deleting the note can delete exactly its images (see TwoPanelChartsControl).
    public static SimPriceActionRun CreateOneMinuteRun(string symbol, DateOnly day)
    {
        var dayStr = day.ToString("yyyy_MM_dd");
        return new SimPriceActionRun
        {
            Symbol = symbol,
            DataDate = day,
            Started = DateTime.Now,
            MdPath = Path.Combine(VaultFolder, dayStr, $"{dayStr}_{Environment.MachineName}_{symbol}_RTH_1Min.md"),
            ImageFolder = Path.Combine(@"C:\OptionsData\ChartSnapshots", symbol, "OneMin", day.ToString("yyyyMMdd")),
            HeaderLine = $"# {symbol} — 1 minuto 9:30–11:00 — {day:yyyy-MM-dd}",
            ReloadLabel = "Reinicio"
        };
    }

    // Charts tab "practice" note ({date}_{PC}_{SYMBOL}_Practice.md): click an Ask = Open, click the Bid of the same row = Close, each with
    // its images (charts, options grid, external screen) one below the other. A practice is NOT a trade (nothing reaches history/balance).
    public static SimPriceActionRun CreatePracticeRun(string symbol, DateOnly day, bool simulation = false)
    {
        var dayStr = day.ToString("yyyy_MM_dd");
        return new SimPriceActionRun
        {
            Symbol = symbol,
            DataDate = day,
            Started = DateTime.Now,
            MdPath = Path.Combine(VaultFolder, dayStr, $"{dayStr}_{Environment.MachineName}_{symbol}_{(simulation ? "Sim_Practice" : "Practice")}.md"),
            ImageFolder = Path.Combine(@"C:\OptionsData\ChartSnapshots", symbol, simulation ? "SimPractice" : "Practice", day.ToString("yyyyMMdd")),
            HeaderLine = $"# {symbol} — Práctica — {day:yyyy-MM-dd}",
            ReloadLabel = "Reinicio"
        };
    }

    // Demo / Real trades opened from the Charts tab also get their own note per symbol ({date}_{PC}_{SYMBOL}_Demo.md / _Real.md), with the
    // layout of the practice note. The _Trades / _Real_Trades diaries are not touched.
    public static SimPriceActionRun CreateTradeNoteRun(string symbol, DateOnly day, bool real)
    {
        var dayStr = day.ToString("yyyy_MM_dd");
        var kind = real ? "Real" : "Demo";
        return new SimPriceActionRun
        {
            Symbol = symbol,
            DataDate = day,
            Started = DateTime.Now,
            MdPath = Path.Combine(VaultFolder, dayStr, $"{dayStr}_{Environment.MachineName}_{symbol}_{kind}.md"),
            ImageFolder = Path.Combine(@"C:\OptionsData\ChartSnapshots", symbol, $"{kind}Note", day.ToString("yyyyMMdd")),
            HeaderLine = $"# {symbol} — {kind} — {day:yyyy-MM-dd}",
            ReloadLabel = "Reinicio"
        };
    }

    // The number of the next trade of such a note = its "— Demo #" / "— Real #" sections + 1.
    public static int NextTradeNoteNumber(SimPriceActionRun run, bool real)
    {
        try
        {
            if (!File.Exists(run.MdPath)) return 1;
            var mark = real ? "— Real #" : "— Demo #";
            using var stream = new FileStream(run.MdPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var count = 0;
            for (string? line; (line = reader.ReadLine()) != null;)
                if (line.StartsWith("### ", StringComparison.Ordinal) && line.Contains(mark, StringComparison.Ordinal)) count++;
            return count + 1;
        }
        catch { return 1; }
    }

    // The number of the next practice of the day = the "## Práctica" sections already in the note + 1 (survives app restarts).
    public static int NextPracticeNumber(SimPriceActionRun run)
    {
        try
        {
            if (!File.Exists(run.MdPath)) return 1;
            using var stream = new FileStream(run.MdPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var count = 0;
            for (string? line; (line = reader.ReadLine()) != null;)
                if (line.StartsWith("## Práctica", StringComparison.Ordinal) || (line.StartsWith("### ", StringComparison.Ordinal) && line.Contains("— Práctica #", StringComparison.Ordinal))) count++;
            return count + 1;
        }
        catch { return 1; }
    }

    // heading: the "## Práctica #n — ..." line, only for an Open. Same layout as the 1-minute note: LEFT the charts with the options grid
    // right below, RIGHT the external screen (any image may be missing).
    public static void AppendPractice(SimPriceActionRun run, string? heading, string caption, bool closes, string? chartPath, string? optionsPath, string? externalPath, string? projection = null,
        string? belowExternalPath = null) // belowExternalPath: a picture under the external one (the 1-minute chart of a close)
    {
        // projection: the Open's projection table, right under the heading (before the Open line), like the entries of _Sim_Trades.md.
        var text = (heading != null ? $"{heading}\n\n" : string.Empty) + (!string.IsNullOrWhiteSpace(projection) ? $"{projection.Trim()}\n\n" : string.Empty) + $"{caption}\n\n";
        var left = string.Join("<br>", new[] { chartPath, optionsPath }.Where(p => p != null).Select(p => ImageMarkdown(p!)));
        var right = string.Join("<br>", new[] { externalPath, belowExternalPath }.Where(p => p != null).Select(p => ImageMarkdown(p!)));
        if (left.Length > 0 && right.Length > 0) text += $"| | |\n|---|---|\n| {left} | {right} |\n\n";
        else if (left.Length > 0) text += $"{left}\n\n";
        else if (right.Length > 0) text += $"{right.Replace("<br>", "\n\n")}\n\n";
        if (closes) text += "---\n\n";
        Append(run, text);
    }

    private static string ImageMarkdown(string imagePath) => $"![]({new Uri(imagePath).AbsoluteUri})";

    // The external-screen screenshot, when there is one, goes to the RIGHT of the combined image: a two-column table, so
    // the entry is as tall as the taller image and the next entry starts below it. Without the combined image
    // (chart not visible) the external one stands alone under the note.
    private static string ImagesBlock(string? imagePath, string? externalPath, string? tradeLogPath = null)
    {
        string block;
        if (imagePath != null && externalPath != null)
            block = $"| | |\n|---|---|\n| {ImageMarkdown(imagePath)} | {ImageMarkdown(externalPath)} |\n\n";
        else if (imagePath != null) block = $"{ImageMarkdown(imagePath)}\n\n";
        else block = externalPath != null ? $"{ImageMarkdown(externalPath)}\n\n" : string.Empty;
        // A trade's Close also carries the TradeLog screenshot (the Trades + Logger part of the window), below the charts.
        return tradeLogPath != null ? block + $"{ImageMarkdown(tradeLogPath)}\n\n" : block;
    }

    // Candle close: label (just the time) + image, left margin.
    public static void AppendCandleClose(SimPriceActionRun run, string timeLabel, string? imagePath, string? noteWhenNoImage = null, string? externalImagePath = null, string? tradeLogPath = null) =>
        Append(run, imagePath != null
            ? $"**{timeLabel}**\n\n{ImagesBlock(imagePath, externalImagePath, tradeLogPath)}"
            : $"**{timeLabel}** _({noteWhenNoImage ?? "sin imagen: captura no disponible"})_\n\n{ImagesBlock(null, externalImagePath, tradeLogPath)}");

    // 1-minute note entry: label, then a two-column table — LEFT the combined panel 1 + 2 image with the options-grid image
    // (Hoy / Próxima tabs) right below it, RIGHT the external screen. Any image may be missing.
    // When a trade opened/closed since the previous entry, the trades grid as it is at THIS minute (live PnL) goes below the
    // options grid, with a caption line per event ("Open 10:41:12 · PUT 185").
    public static void AppendOneMinute(SimPriceActionRun run, string label, string? chartPath, string? optionsPath, string? externalPath, string? noteWhenNoImage,
        string? tradesPath = null, string? tradeCaption = null, string? optionsHtml = null)
    {
        // optionsHtml: the options grid as hand-made HTML tables (Calls above, Puts below). The entry is then ONE HTML table of three cells side
        // by side — chart | tables | ThinkOrSwim — on a single line (OneMinutePdfExporter reads the note line by line and looks for this exact
        // opening), and the trade caption + trades grid, when there are, go in a div right under it.
        if (!string.IsNullOrEmpty(optionsHtml) && chartPath != null)
        {
            static string Img(string path) => $"<img src=\"{new Uri(path).AbsoluteUri}\">";
            var row = $"<table class=\"om\"><tr><td valign=\"top\">{Img(chartPath)}</td><td valign=\"top\">{optionsHtml}</td>" +
                      (externalPath != null ? $"<td valign=\"top\">{Img(externalPath)}</td>" : string.Empty) + "</tr></table>";
            var extra = string.Empty;
            if (tradesPath != null)
            {
                var caption = string.IsNullOrEmpty(tradeCaption) ? string.Empty : System.Text.RegularExpressions.Regex.Replace(tradeCaption, "_([^_]+)_", "<i>$1</i>") + "<br>";
                extra = $"<div class=\"om-extra\">{caption}{Img(tradesPath)}</div>\n\n";
            }
            Append(run, $"**{label}**\n\n{row}\n\n{extra}");
            return;
        }
        var parts = new List<string>();
        if (chartPath != null) parts.Add(ImageMarkdown(chartPath));
        if (optionsPath != null) parts.Add(ImageMarkdown(optionsPath));
        if (tradesPath != null)
        {
            if (!string.IsNullOrEmpty(tradeCaption)) parts.Add(tradeCaption);
            parts.Add(ImageMarkdown(tradesPath));
        }
        var left = parts.Count > 0 ? string.Join("<br>", parts) : null;
        var head = chartPath != null ? $"**{label}**" : $"**{label}** _({noteWhenNoImage ?? "sin imagen: captura no disponible"})_";
        string body;
        if (left != null && externalPath != null) body = $"| | |\n|---|---|\n| {left} | {ImageMarkdown(externalPath)} |\n\n";
        else if (left != null) body = $"{left}\n\n";
        else body = externalPath != null ? $"{ImageMarkdown(externalPath)}\n\n" : string.Empty;
        Append(run, $"{head}\n\n{body}");
    }

    // Event: label (time + description) + image, indented. note replaces the image when there is none.
    public static void AppendEvent(SimPriceActionRun run, string label, string? imagePath, string? noteWhenNoImage) =>
        Append(run, imagePath != null
            ? $"{EventIndent}**{label}**\n\n{EventIndent}{ImageMarkdown(imagePath)}\n\n"
            : $"{EventIndent}**{label}** _({noteWhenNoImage ?? "sin imagen"})_\n\n");

    public static void AppendNote(SimPriceActionRun run, string note) => Append(run, $"_{note}_\n\n");

    private static void Append(SimPriceActionRun run, string block)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(run.MdPath)!);
            var isNew = !File.Exists(run.MdPath);
            var prefix = string.Empty;
            if (!run.HeaderDone)
            {
                run.HeaderDone = true;
                // First write of this Cargar: file header if the note is new, otherwise a reload separator.
                prefix = isNew
                    ? $"{run.HeaderLine}\n\nCorrida: {run.Started:yyyy-MM-dd HH:mm:ss}\n\n---\n\n"
                    : $"---\n\n_{run.ReloadLabel} {run.Started:HH:mm:ss}_\n\n";
            }
            var text = (prefix + block).Replace("\n", Environment.NewLine);

            WithRetry(() =>
            {
                using var stream = new FileStream(run.MdPath, FileMode.Append, FileAccess.Write, FileShare.None);
                using var writer = new StreamWriter(stream);
                writer.Write(text);
            });
        }
        catch
        {
            // Best-effort, same as every other local store here — never let this affect playback.
        }
    }

    private static void WithRetry(Action action)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try { action(); return; }
            catch (IOException) { Thread.Sleep(50); }
            catch { return; }
        }
    }
}
