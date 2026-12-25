using System.Globalization;
using OptionsTrader.Application.DTOs.Options;
using OptionsTrader.Application.DTOs.Streaming;
using OptionsTrader.Domain.Enums;

namespace OptionsTrader.WinForms;

// One frozen-in-time snapshot the simulator can step to — the options-chain poll cycle (Call +
// Put quotes) and the underlying price closest to that moment, both read from files the app
// already wrote while running live that day.
public sealed class SimulationStep
{
    public DateTime Time { get; init; }
    public List<OptionQuoteDto> Quotes { get; init; } = new();
    public decimal UnderlyingPrice { get; init; }
    public TimeOnly? QuotesFrozenAt { get; init; } // past the last recorded options poll: its quotes, carried on
}

// Reads whatever CsvLogger / TickPriceStore / LevelOneTickStore already saved for a given
// (symbol, day) into an in-memory replay timeline. READ-ONLY — never writes to any of those
// files, and completely separate from the live polling/streaming code paths (ChartPanel,
// SchwabStreamerClient, Form1's polling loop are never touched by this class).
internal static class SimulationDataLoader
{
    private const string IvFolder            = @"C:\OptionsData\Trades\Iv";
    private const string TicksFolder         = @"C:\OptionsData\MarketData\Ticks";
    private const string TicksLevelOneFolder = @"C:\OptionsData\MarketData\TicksLevelOne";

    // Reads a file that may still be open for writing RIGHT NOW — CsvLogger/TickPriceStore/
    // LevelOneTickStore keep their StreamWriter open for the whole live polling session (not a
    // quick open-write-close per line), so loading "today" while the market's still running can
    // catch it mid-write. FileShare.ReadWrite lets this open alongside that writer instead of
    // fighting it for the handle, plus a short retry in case of a genuinely transient collision
    // (e.g. the writer mid-flush) — same idea as EventLogStore/TradeHistoryStore's WithRetry.
    private static string[] ReadAllLinesShared(string path)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                var lines = new List<string>();
                while (reader.ReadLine() is { } line) lines.Add(line);
                return lines.ToArray();
            }
            catch (IOException)
            {
                Thread.Sleep(50);
            }
        }
        return Array.Empty<string>();
    }

    // True when this symbol/day has a Level 1 tick file — the Bollinger momentum detection needs real
    // tick-resolution prices to form the 15m candle (the TickPriceStore fallback is 1-minute bars).
    public static bool HasLevelOneTicks(string symbol, DateOnly date) =>
        File.Exists(Path.Combine(TicksLevelOneFolder, symbol, $"{symbol}_L1Ticks_{date:yyyyMMdd}.csv"));

    // Days that actually have recorded options-chain data for this symbol, newest first — used
    // to limit the simulator's date picker to dates that can actually be replayed.
    public static List<DateOnly> GetAvailableDates(string symbol)
    {
        if (!Directory.Exists(IvFolder)) return new();

        var dates = new HashSet<DateOnly>();
        foreach (var file in Directory.EnumerateFiles(IvFolder, $"{symbol}_Call_*.csv"))
        {
            var name  = Path.GetFileNameWithoutExtension(file); // {Symbol}_Call_{yyyyMMdd}_{expDate}
            var parts = name.Split('_');
            if (parts.Length >= 3 &&
                DateTime.TryParseExact(parts[2], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                dates.Add(DateOnly.FromDateTime(d));
        }
        return dates.OrderByDescending(d => d).ToList();
    }

    // Expiration dates recorded for this symbol on this day that have BOTH a Call and a Put file
    // (a simulation needs both), ascending — the nearest one is what LoadDay uses by default.
    public static List<DateOnly> GetAvailableExpirations(string symbol, DateOnly date)
    {
        var dateStr = date.ToString("yyyyMMdd");
        HashSet<string> Exps(string type) => Directory.Exists(IvFolder)
            ? Directory.EnumerateFiles(IvFolder, $"{symbol}_{type}_{dateStr}_*.csv")
                .Select(f => Path.GetFileNameWithoutExtension(f).Split('_'))
                .Where(p => p.Length >= 4)
                .Select(p => p[3]).ToHashSet()
            : new HashSet<string>();
        var both = Exps("Call").Intersect(Exps("Put"));
        var result = new List<DateOnly>();
        foreach (var e in both)
            if (DateTime.TryParseExact(e, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                result.Add(DateOnly.FromDateTime(d));
        return result.OrderBy(d => d).ToList();
    }

    // Builds the full step timeline for one symbol/day. Steps are the options-chain poll
    // snapshots (Call+Put grouped by Time) — the finest granularity actually recorded.
    // extendToClose: once the options polls end (usually 11:00), the replay goes on to 16:00 with the underlying's ticks.
    public static List<SimulationStep> LoadDay(string symbol, DateOnly date, DateOnly? exp = null, bool extendToClose = false)
    {
        var dateStr = date.ToString("yyyyMMdd");
        var expPattern = exp.HasValue ? exp.Value.ToString("yyyyMMdd") : "*"; // null = every expiration -> nearest wins below

        // If both the current AND next expiration were logged that day and no expiration was picked, prefer the nearer
        // expiration (smaller date suffix) — same one the live grid shows by default.
        var callFile = Directory.EnumerateFiles(IvFolder, $"{symbol}_Call_{dateStr}_{expPattern}.csv").OrderBy(f => f).FirstOrDefault();
        var putFile  = Directory.EnumerateFiles(IvFolder, $"{symbol}_Put_{dateStr}_{expPattern}.csv").OrderBy(f => f).FirstOrDefault();

        var byTime = new SortedDictionary<TimeOnly, List<OptionQuoteDto>>();
        if (callFile != null) ReadQuotesInto(callFile, symbol, OptionType.Call, byTime);
        if (putFile  != null) ReadQuotesInto(putFile,  symbol, OptionType.Put,  byTime);

        var prices = LoadUnderlyingTicks(symbol, date);
        FillRecordingGapsWithSyntheticSteps(byTime);
        var lastPoll = byTime.Count > 0 ? byTime.Keys.Last() : (TimeOnly?)null;
        if (extendToClose && lastPoll != null) ExtendToClose(byTime, prices, date);

        var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        var steps = new List<SimulationStep>();
        foreach (var (time, quotes) in byTime)
        {
            // Step.Time is stored as real UTC (same convention as CandleData.Time) so it can be
            // compared directly against _underlyingCandles in SimulatorForm — the CSV's own Time
            // column is Eastern wall-clock, converted here just like TickPriceStore's rows are.
            var stepTimeEastern = date.ToDateTime(time);
            var stepTimeUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(stepTimeEastern, DateTimeKind.Unspecified), eastern);
            steps.Add(new SimulationStep
            {
                Time            = stepTimeUtc,
                Quotes          = quotes,
                QuotesFrozenAt  = time > lastPoll ? lastPoll : null,
                UnderlyingPrice = NearestPriceAt(prices, stepTimeEastern) ?? quotes.FirstOrDefault()?.SpotPrice ?? 0m
            });
        }
        return steps;
    }

    // One step per slow-cadence interval after the last options poll, up to the underlying's last tick of the session, each with that last
    // poll's quotes (there are none newer).
    private static void ExtendToClose(SortedDictionary<TimeOnly, List<OptionQuoteDto>> byTime, List<(DateTime Time, decimal Price)> ticks, DateOnly date)
    {
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        var close = date.ToDateTime(new TimeOnly(16, 0));
        var end = ticks.Select(t => TimeZoneInfo.ConvertTimeFromUtc(t.Time, eastern))
            .Where(t => DateOnly.FromDateTime(t) == date && t <= close)
            .DefaultIfEmpty().Max();
        if (end == default) return;

        var from = date.ToDateTime(byTime.Keys.Last());
        var quotes = byTime.Values.Last();
        for (var t = from + SlowCadence; t < end; t += SlowCadence) byTime[TimeOnly.FromDateTime(t)] = quotes;
        if (end > from) byTime[TimeOnly.FromDateTime(end)] = quotes;
    }

    // Raw underlying price ticks for the day, as "flat" candles (Open=High=Low=Close=price) so
    // they can be fed straight into CandleAggregation.AggregateToInterval — the same aggregation
    // the live chart uses, just replaying pre-recorded prices instead of live ones. Prefers
    // LevelOneTickStore (finer resolution) when present for that day, falls back to TickPriceStore.
    private static List<CandleData> LoadUnderlyingCandlesForDay(string symbol, DateOnly date) =>
        LoadUnderlyingTicks(symbol, date)
            .Select(t => new CandleData { Time = t.Time, Open = t.Price, High = t.Price, Low = t.Price, Close = t.Price })
            .ToList();

    // Same idea as the live chart's "days visible" default zoom (7 days for the 1h panel, 3 for
    // the 15m panels) — the simulator should show that same amount of surrounding context, not
    // just the single replayed day, so it reads the same as a real live chart. Prior days come
    // from whichever tick files happen to exist for this symbol; if capture only started
    // recently there may be fewer than requested, which is a genuine data limit, not a bug.
    public static List<CandleData> LoadUnderlyingCandlesWithContext(string symbol, DateOnly date, int contextDays)
    {
        var priorDates = GetAvailableTickDates(symbol)
            .Where(d => d < date)
            .OrderByDescending(d => d)
            .Take(contextDays);

        var candles = new List<CandleData>();
        foreach (var d in priorDates) candles.AddRange(LoadUnderlyingCandlesForDay(symbol, d));
        candles.AddRange(LoadUnderlyingCandlesForDay(symbol, date));
        return candles.OrderBy(c => c.Time).ToList();
    }

    // Same as above but for the 1h panel specifically: HourlyCandleStore already has ~200 days of
    // real OHLC persisted (far better than our flat per-tick candles), so use that for every day
    // BEFORE the replayed one, and only fall back to flat tick-built candles for the target date
    // itself (which still needs to build up step by step as the simulator advances).
    public static List<CandleData> LoadHourlyCandlesWithContext(string symbol, DateOnly date)
    {
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        var priorFromStore = HourlyCandleStore.Load(symbol)
            .Where(c => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(c.Time, eastern)) < date);

        return priorFromStore
            .Concat(LoadUnderlyingCandlesForDay(symbol, date))
            .OrderBy(c => c.Time)
            .ToList();
    }

    // Days that actually have recorded underlying tick data for this symbol — used by
    // FourEtfSimulatorForm, which (unlike SimulatorForm) needs no options-chain/IV data at all, so
    // GetAvailableDates' IV-folder-based listing would show dates with no underlying ticks to play.
    public static List<DateOnly> GetAvailableTickDates(string symbol)
    {
        var dates = new HashSet<DateOnly>();

        void Scan(string folder, string pattern)
        {
            var dir = Path.Combine(folder, symbol);
            if (!Directory.Exists(dir)) return;
            foreach (var file in Directory.EnumerateFiles(dir, pattern))
            {
                var parts = Path.GetFileNameWithoutExtension(file).Split('_');
                var last  = parts[^1]; // {Symbol}_Ticks_{yyyyMMdd} / {Symbol}_L1Ticks_{yyyyMMdd}
                if (DateTime.TryParseExact(last, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                    dates.Add(DateOnly.FromDateTime(d));
            }
        }

        Scan(TicksLevelOneFolder, $"{symbol}_L1Ticks_*.csv");
        Scan(TicksFolder, $"{symbol}_Ticks_*.csv");
        return dates.ToList();
    }

    private static List<(DateTime Time, decimal Price)> LoadUnderlyingTicks(string symbol, DateOnly date)
    {
        var dateStr = date.ToString("yyyyMMdd");
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");

        var l1Path = Path.Combine(TicksLevelOneFolder, symbol, $"{symbol}_L1Ticks_{dateStr}.csv");
        var path   = File.Exists(l1Path) ? l1Path : Path.Combine(TicksFolder, symbol, $"{symbol}_Ticks_{dateStr}.csv");
        if (!File.Exists(path)) return new();

        var result = new List<(DateTime, decimal)>();
        var lines  = ReadAllLinesShared(path);
        for (int i = 1; i < lines.Length; i++)
        {
            var parts = lines[i].Split(',');
            if (parts.Length < 2) continue;
            // Time-of-day only (both TickPriceStore and LevelOneTickStore, post date-column-drop
            // migration) — the date already comes from the file name, combined with the parsed
            // time-of-day here. Falls back to parsing the OLD "yyyy-MM-dd HH:mm:ss.fff" format
            // (just take its TimeOfDay) for any file that has a mix of both — confirmed live on
            // AAPL_L1Ticks_20260904.csv, where the still-running (not yet rebuilt) live-capture
            // process kept appending old-format rows for hours after the one-time migration
            // converted the file's rows that existed up to that point. Without this fallback,
            // TimeSpan.TryParse silently drops every old-format row, which starved the Simulator's
            // intraday chart of ~97% of that day's ticks (everything after ~9:10 AM never loaded).
            TimeSpan timeOfDay;
            if (!TimeSpan.TryParse(parts[0], CultureInfo.InvariantCulture, out timeOfDay))
            {
                if (!DateTime.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.None, out var oldFormatDateTime)) continue;
                timeOfDay = oldFormatDateTime.TimeOfDay;
            }
            var eastTime = date.ToDateTime(TimeOnly.MinValue) + timeOfDay;
            if (!decimal.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var price)) continue;
            // A missing/mis-mapped field on the wire shows up as a 0 price — LevelOneTickStore
            // saves every tick regardless (by design, for later comparison), but the live chart
            // never plots these (SchwabStreamerClient only raises OnLevelOneTick when
            // lastPrice > 0). Skip them here too, or a single 0-to-real-price "candle" per
            // contaminated bucket blows out the whole chart's Y-axis.
            if (price <= 0) continue;

            // Stored as Eastern wall-clock (see TickPriceStore/LevelOneTickStore) — convert back
            // to real UTC so it lines up with CandleAggregation's own Eastern conversions.
            var utcTime = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(eastTime, DateTimeKind.Unspecified), eastern);
            result.Add((utcTime, price));
        }
        return RemoveOutlierTicks(result.OrderBy(t => t.Item1).ToList());
    }

    // Drops isolated bad prints — a single tick that jumps far from its neighbor and snaps right
    // back on the very next tick (e.g. a stale/bad quote during thin pre-market liquidity), which
    // otherwise shows up as a fake long wick in whichever bucket it lands in. Only fires when the
    // NEXT tick reverts close to where the PREVIOUS one was — a real, sustained move (even a fast
    // one) never gets touched, since the follow-up tick stays away from the pre-jump price too.
    private static List<(DateTime Time, decimal Price)> RemoveOutlierTicks(List<(DateTime Time, decimal Price)> ticks)
    {
        if (ticks.Count < 3) return ticks;

        const decimal outlierPct = 0.004m; // 0.4% — comfortably above normal tick-to-tick noise
        var result = new List<(DateTime, decimal)> { ticks[0] };

        for (int i = 1; i < ticks.Count - 1; i++)
        {
            var prev = ticks[i - 1].Price;
            var cur  = ticks[i].Price;
            var next = ticks[i + 1].Price;

            var jump    = Math.Abs(cur - prev);
            var reverts = Math.Abs(next - prev);

            if (prev > 0 && jump / prev >= outlierPct && reverts / prev < outlierPct)
                continue; // isolated spike that snaps back right after — drop it

            result.Add(ticks[i]);
        }

        result.Add(ticks[^1]);
        return result;
    }

    // Latest price at or before the given step time — a step's underlying price should reflect
    // "what the market was doing AT that snapshot", not a price from later.
    private static decimal? NearestPriceAt(List<(DateTime Time, decimal Price)> ticks, DateTime stepTimeEastern)
    {
        if (ticks.Count == 0) return null;
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        var stepUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(stepTimeEastern, DateTimeKind.Unspecified), eastern);

        decimal? best = null;
        foreach (var (time, price) in ticks)
        {
            if (time > stepUtc) break;
            best = price;
        }
        return best ?? ticks[0].Price;
    }

    // Real polling cadence, per explicit request: every 6s until 11:00 AM ET, then every 60s the
    // rest of RTH (Form1.PollAsync's own _throttledAfter11 switch — see Form1.cs). Whenever two
    // consecutive REAL options-chain snapshots (from Trades\Iv) are further apart than that cadence
    // allows (a genuine recording gap — the app wasn't polling for that stretch, not just normal
    // per-day timing noise), this fills the gap with SYNTHETIC steps at the expected cadence so
    // "Ir a hora"/"+1 Min"/Play advance through it the same way they would have in a real run,
    // instead of jumping the whole gap in one step (see StepOneMinute's own gap-logging fallback,
    // which now only fires for gaps THIS couldn't fill — e.g. before any real snapshot exists yet).
    //
    // A synthetic step's Quotes are the LAST real snapshot carried forward frozen (no real options
    // data exists to show otherwise — the underlying price still moves via ticks, only the chain
    // stays stale until the next real snapshot) — no visual "stale" marker, per explicit request.
    // Never fills before the FIRST real snapshot of the day (nothing to carry forward yet) — that
    // edge case is left alone, same as it worked before this change.
    private static readonly TimeOnly ThrottleTime = new(11, 0);
    private static readonly TimeSpan FastCadence = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan SlowCadence = TimeSpan.FromMinutes(1);
    // Real polls jitter a bit around the nominal cadence — only treat a gap as a genuine recording
    // gap once it's comfortably past what jitter alone could explain.
    private static readonly TimeSpan GapTolerance = TimeSpan.FromSeconds(20);

    private static void FillRecordingGapsWithSyntheticSteps(SortedDictionary<TimeOnly, List<OptionQuoteDto>> byTime)
    {
        var realTimes = byTime.Keys.ToList(); // SortedDictionary — already ascending
        if (realTimes.Count < 2) return;

        var synthetic = new List<(TimeOnly Time, List<OptionQuoteDto> Quotes)>();

        for (int i = 0; i < realTimes.Count - 1; i++)
        {
            var from = realTimes[i];
            var to = realTimes[i + 1];
            var expectedCadence = from < ThrottleTime ? FastCadence : SlowCadence;
            if (to - from <= expectedCadence + GapTolerance) continue; // normal jitter, not a gap

            var frozenQuotes = byTime[from]; // last real snapshot, carried forward unchanged
            var t = from.Add(expectedCadence);
            while (t < to.Add(-GapTolerance)) // stop short of `to` so we don't crowd the next real step
            {
                synthetic.Add((t, frozenQuotes));
                t = t.Add((t < ThrottleTime) ? FastCadence : SlowCadence);
            }
        }

        foreach (var (time, quotes) in synthetic)
            byTime[time] = quotes; // TimeOnly keys are unique by construction (built off real gaps) — no overwrite risk
    }

    // The day's underlying price as the polling CSVs (Trades\Iv, SpotPrice column) saw it, as flat candles: one sample per poll, against
    // the websocket's tick files. For the "ToS Imagen" window's source choice in the Simulator.
    public static List<CandleData> LoadPollingSpotCandles(string symbol, DateOnly date)
    {
        if (!Directory.Exists(IvFolder)) return new();
        var byTime = new SortedDictionary<TimeOnly, List<OptionQuoteDto>>();
        foreach (var (side, type) in new[] { ("Call", OptionType.Call), ("Put", OptionType.Put) })
            foreach (var file in Directory.EnumerateFiles(IvFolder, $"{symbol}_{side}_{date:yyyyMMdd}_*.csv"))
                ReadQuotesInto(file, symbol, type, byTime);

        var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        var ticks = new List<(DateTime Time, decimal Price)>();
        foreach (var (time, quotes) in byTime)
        {
            var price = quotes.FirstOrDefault(q => q.SpotPrice > 0)?.SpotPrice;
            if (price != null) ticks.Add((TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(time), eastern), price.Value));
        }
        return RemoveOutlierTicks(ticks)
            .Select(t => new CandleData { Time = t.Time, Open = t.Price, High = t.Price, Low = t.Price, Close = t.Price })
            .ToList();
    }

    private static void ReadQuotesInto(string path, string symbol, OptionType type, SortedDictionary<TimeOnly, List<OptionQuoteDto>> byTime)
    {
        var lines = ReadAllLinesShared(path);
        for (int i = 1; i < lines.Length; i++)
        {
            var p = lines[i].Split(',');
            if (p.Length < 12) continue;
            if (!TimeOnly.TryParse(p[0], out var time)) continue;

            var spot        = ParseDecimal(p[1]);
            var strike      = ParseDecimal(p[2]);
            var intrinsic   = ParseDecimal(p[5]);

            var quote = new OptionQuoteDto
            {
                Symbol             = symbol,
                OptionType         = type,
                SpotPrice          = spot,
                StrikePrice        = strike,
                Bid                = ParseDecimal(p[3]),
                Ask                = ParseDecimal(p[4]),
                IntrinsicValue     = intrinsic,
                ExtrinsicValue     = ParseDecimal(p[6]),
                Delta              = ParseDecimal(p[7]),
                Gamma              = ParseDecimal(p[8]),
                Theta              = ParseDecimal(p[9]),
                Vega               = ParseDecimal(p[10]),
                ImpliedVolatility  = ParseDecimal(p[11]),
                // CsvLogger doesn't log Schwab's own "inTheMoney" flag — derived from intrinsic
                // value instead (same idea: a real intrinsic value means the option is ITM).
                InTheMoney         = intrinsic > 0
            };

            if (!byTime.TryGetValue(time, out var list))
                byTime[time] = list = new List<OptionQuoteDto>();
            list.Add(quote);
        }
    }

    private static decimal ParseDecimal(string s) =>
        decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : 0m;
}
