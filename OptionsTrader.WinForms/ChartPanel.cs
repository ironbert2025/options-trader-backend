using System.Linq;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using OptionsTrader.Application.DTOs.Streaming;
using OptionsTrader.Application.Interfaces;
using OptionsTrader.Infrastructure.Schwab;

namespace OptionsTrader.WinForms;

// Which candle interval and session window a given ChartPanel shows.
public enum ChartPanelMode
{
    Hourly15,       // 1h candles, regular session only (9:30 AM - 4:00 PM ET)
    Fifteen_RTH,    // 15m candles, regular session only
    Fifteen_Full    // 15m candles, regular session + pre/after-hours (whatever Schwab returns)
}

// A price's position relative to a Bollinger Bands(20,2) envelope — used by the premarket
// "Expuesto en 3 charts" check (see ChartPanel.GetBollingerDirection/GetDailyBollingerDirection
// and MultiChartForm's wiring of OnPreMarketPriceUpdated).
public enum BollingerDirection { None, Above, Below }

// One WebView2-hosted candlestick chart. Does NOT own a streaming connection — it's handed a
// SchwabStreamerClient for one-off REST history fetches (GetHistoricalCandlesAsync, no per-
// account limit on that) and a separate ICandleFeed for live ticks. In this app instance's own
// process the live feed might be that SAME SchwabStreamerClient (if this instance is the "hub"
// that owns the one Schwab streaming connection allowed per account) or a CandleHubClient
// relaying another instance's connection over localhost (if it isn't) — ChartPanel doesn't need
// to know which.
public class ChartPanel : Panel
{
    // Piso/Techo auto-analysis (1h panel only) — computed ONCE per running app instance (this
    // process = one ticker, so "once per instance" and "once per symbol" are the same thing
    // here), the first time Live Chart is opened and only if that happens before 9:30 AM ET.
    // Static so the decision survives closing and reopening the Live Chart window later the same
    // day (the WebView/ChartPanel itself gets fully disposed and recreated on each open) — see
    // EvaluatePisoTechoOnce, called from LoadHistoryAsync's Hourly15 branch.
    private static bool s_pisoTechoAnalyzed;
    // The ET calendar date s_pisoTechoAnalyzed/s_pisoTechoResult* were last computed for — without
    // this, "only the first time this process's lifetime" meant a process left running across a
    // day boundary (this app isn't necessarily restarted daily) kept showing a PRIOR day's frozen
    // Piso/Techo determination forever, never re-evaluating against the new day's actual premarket
    // state — confirmed live, AAPL: SMA200 still marked "Techo" from a previous session even though
    // today's premarket price had already opened above it. See EvaluatePisoTechoOnce.
    private static DateOnly? s_pisoTechoAnalyzedDate;
    // One independent result PER SMA (not per pair) — within the (20,40) pair, 20 and 40 can each
    // independently say "Piso", "Techo", or null. This matters when price opens BETWEEN the two:
    // e.g. bearish alignment (20 < 40) with 20 < price < 40 means 40 still hasn't been broken
    // (Techo) but 20 already has (nothing) — evaluating the pair as one unit would have missed
    // this and left both blank. See EvaluatePisoTechoPair.
    private static string? s_pisoTechoResult20;
    private static string? s_pisoTechoResult40;
    private static string? s_pisoTechoResult100;
    private static string? s_pisoTechoResult200;

    // Runs once, at the RTH market-open transition (see Streamer_OnNewCandle's !sameDay branch) —
    // if the actual opening price already broke a Piso/Techo SMA before the regular session even
    // started (gapped through it), that label no longer means anything and gets removed. Static
    // for the same "survives closing/reopening Live Chart" reason as s_pisoTechoAnalyzed.
    private static bool s_pisoTechoOpenValidated;

    // Auto-armed Cruce/Rebote watch, one entry PER PERIOD (not per pair) — when a pair comes back
    // Piso or Techo, BOTH its periods get armed independently (20 and 40 each watch their own
    // line separately, even though they're always the same direction within a pair — Piso/Techo
    // is decided per pair, never split). Runs independently, same precedent as
    // EvaluateDemandZoneRebounds.
    private sealed class PisoTechoWatch
    {
        public int Period;
        public bool WatchingUp; // true = Techo (expects reject down / cross up), false = Piso (expects bounce up / cross down)
        public bool Done;
    }
    private static readonly List<PisoTechoWatch> s_pisoTechoWatches = new();

    // "1er Rebote: 90%" label (1h panel only) — true once ANY closed candle's High has reached the
    // SMA20 Techo level since it was armed, regardless of whether that touch actually resolved into
    // a full Cruce/Rebote. Reset whenever the SMA20 Techo watch gets (re)armed. Static for the same
    // reason as the rest of this feature — survives closing/reopening the Live Chart same-session.
    private static bool s_sma20TechoTouched;

    // Blue premarket-price line + "Expuesto" text, keyed by "{symbol}_{mode}" — remembers the
    // frozen price/Bollinger-exposure it had right at market open so it can be redrawn exactly as
    // it was if the user closes and reopens the Live Chart mid-RTH-session (LoadHistoryAsync only
    // calls startPreMarketLine() itself when opened BEFORE 9:30, so without this a reopen after the
    // open would otherwise lose the line entirely). Static/in-memory only — same-session lifetime,
    // like s_sma20TechoTouched above; cleared implicitly by the Date check once a new day starts.
    private static readonly Dictionary<string, (DateOnly Date, decimal Price, BollingerDirection Exposed)> s_preMarketLineState = new();

    private readonly string _symbol;
    private readonly SchwabStreamerClient _historyClient;
    private readonly ICandleFeed _liveFeed;
    private readonly ChartPanelMode _mode;
    // Display only (the 4-ETF window): candles, Bollinger, live price and the visual reference lines — none of the panel's signals, alerts,
    // saved drawings, feeds to other windows or watches, so it never duplicates what a main chart of the same symbol already does.
    private readonly bool _quiet;
    private int _intervalMinutes; // mutable only for Fifteen_Full, via ToggleIntervalAsync (5m <-> 15m)
    private readonly bool _rthOnly;
    private readonly Label _header;
    // Finviz Target Price text — panel 2 (15m RTH) only, see SetTargetPriceAsync. Lives in the
    // header row next to "SYMBOL — 15m RTH" (right-aligned), not inside the chart itself anymore —
    // per explicit request. Hidden (Visible=false) reserves no space for the other 2 panels/modes.
    private readonly Label _targetPriceHeaderLabel;
    private FlowLayoutPanel _trendHost = null!;
    private StrikeLabel _trendLongLabel = null!, _trendShortLabel = null!;
    private Label _trendDashLabel = null!;
    // Header trend words the user can click: 0 = automatic, 1 = struck out (white line), 2 = "Lateral"; valid for today only (TrendLabelOverrideStore).
    private int _trendLongMode, _trendShortMode;
    private (string Text, Color? Color)? _autoLong, _autoShort; // the last calculated words (what "automatic" shows)

    private void CycleTrendLabel(bool isLong)
    {
        if (isLong) _trendLongMode = (_trendLongMode + 1) % 3; else _trendShortMode = (_trendShortMode + 1) % 3;
        ApplyTrendLabels();
        TrendLabelOverrideStore.Save(_symbol, _mode.ToString(), _trendLongMode, _trendShortMode);
    }

    private void ApplyTrendLabels()
    {
        static void Set(StrikeLabel label, int mode, (string Text, Color? Color)? auto)
        {
            if (mode == 2) { label.Text = "Lateral"; label.ForeColor = Color.Gray; label.Struck = false; return; }
            if (auto is not { } a) { label.Struck = false; return; }
            label.Text = a.Text; label.ForeColor = a.Color ?? Color.White; label.Struck = mode == 1;
        }
        Set(_trendLongLabel, _trendLongMode, _autoLong);
        Set(_trendShortLabel, _trendShortMode, _autoShort);
    }
    private WebView2 _webView = null!;
    private bool _closing;

    // The session-filtered 1-minute candles from the last historical fetch, cached so
    // ToggleIntervalAsync can re-aggregate at a different interval without re-fetching from Schwab.
    private List<CandleData> _rawHistory = new();

    // Auto-drawn prev-day High/Low red H-Lines (see DrawPrevDayHiLoAsync) fire exactly once per
    // chart open — either synchronously at load (after 9:30, or Fifteen_Full before it) or on the
    // first pre-market tick (Hourly15/Fifteen_RTH before 9:30). This guards against firing twice.
    private bool _drewPrevDayHiLo;

    // Guards against double-subscribing WebMessageReceived when LoadHistoryAsync re-runs after a
    // WebView2 renderer crash (see ProcessFailed handling below) — without this, a crash-recovery
    // reload would leave every drawn T-Line/arrow/rect etc. double-processed (appended to its store
    // twice, moved twice, etc.) for the rest of the session.
    private bool _webMessageHandlerAttached;

    // WebView2's own crash-recovery reload is blocked by Chromium's same-origin policy for file://
    // URLs whenever the cache-busting query string changed since the page loaded (confirmed live:
    // "Unsafe attempt to load URL chart.html?v=X from frame with URL chart.html?v=Y — 'file:' URLs
    // are treated as unique security origins") — that leaves the panel permanently blank after a
    // renderer crash, since nothing else ever re-Navigates it. ProcessFailed (subscribed once,
    // guarded by _processFailedHandlerAttached) detects that and re-runs LoadHistoryAsync itself —
    // an explicit host-initiated Navigate() isn't subject to that frame-origin check.
    private bool _processFailedHandlerAttached;
    private bool _crashReloadInProgress;

    // All-Time High reference line (all 3 panels) — see AllTimeHighStore. Null until loaded (or if
    // no file exists yet for this symbol). _athTodaysHigh only tracked on the 1h panel (avoids
    // 3 redundant file writes at the close) — running max of every live price seen today, compared
    // against _athValue at 16:00 ET to decide whether to persist a new one (EvaluateAllTimeHighAtClose).
    private decimal? _athValue;
    private decimal? _athTodaysHigh;
    private bool _athEvaluatedAtClose;

    // Fires (newValue) once the 1h panel persists a new All-Time High at the RTH close —
    // MultiChartForm mirrors it onto the other 2 panels (see MarkAllTimeHighAsync).
    public event Action<decimal>? OnAllTimeHighUpdatedEvent;

    // Temporary diagnostic — fires every time DrawPrevDayHiLoAsync actually runs its computation,
    // regardless of whether it ends up drawing anything, so a "why isn't this panel showing the
    // line" report can be answered from crossLog instead of guessing.
    public event Action<string>? OnPrevDayHiLoDebugEvent;

    // Temporary diagnostic — best-effort, never throws into a live-tick handler. Used to chase the
    // "last 15m RTH candle of yesterday visually stretches into today's open" report; safe to
    // remove once that's confirmed fixed.
    private static void DebugLog(string message)
    {
        try
        {
            Directory.CreateDirectory(@"C:\OptionsData\EventLog");
            File.AppendAllText(@"C:\OptionsData\EventLog\dayreset_debug.log",
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
        }
        catch { /* best-effort diagnostic logging */ }
    }

    // The bucket currently being built from live 1-min ticks, and which bucket index it belongs
    // to (so we know when a new tick starts a new bucket vs. extends the current one).
    private CandleData? _liveBucket;
    private long? _liveBucketIndex;
    private DateTime _liveAnchor;

    // Closed candles (Hourly15/Fifteen_RTH) kept for computing SMA/Bollinger ourselves in C# (same
    // simple-average formula as the JS overlay) — used by the Piso/Techo watch system, T-Line
    // signal, and the premarket Bollinger-exposure check.
    private readonly List<CandleData> _closedCandles = new();

    // ==================================================================================
    // "Trigger Call/Put" wick analysis (15m RTH panel only, per explicit request) — armed once by
    // drawing 2 diagonal Arrows (one red, one green) where the red one's vertical size is SMALLER
    // than the green one's; once armed it stays armed regardless of deleting either arrow
    // afterward. Then watches the FIRST 15m RTH candle of the session (bucket index 0) for a
    // lower-wick-then-recover (Call) or upper-wick-then-reverse (Put) pattern, firing at most once
    // per day. All state resets on a new trading day (see EvaluateWickTrigger's date check).
    // ==================================================================================
    private decimal? _lastRedArrowSize;
    private decimal? _lastGreenArrowSize;
    private bool _wickAnalysisArmed;
    private enum WickState { None, DippedBelow, RoseAbove }
    private WickState _wickState = WickState.None;
    private decimal _wickLow;
    private decimal _wickHigh;
    private bool _wickTriggerFiredToday;
    private DateOnly _wickStateDate;

    // ---- Candle detail (15m RTH panel): double click on a candle -> window with its 1-minute candles ----
    // The 1-minute candles of the live session — ticks decide the minute, the official bar settles it —
    // for the window. History (_rawHistory, the 1-minute candles loaded at startup) covers what happened
    // before this app started.
    private readonly MinuteCandleStore _minuteStore = new();

    // Fired with the 15-minute bucket's start (UTC) when the user double-clicks one of this panel's candles.
    // The "Ask/Bid" button: armed, the next candle click raises this with the 15m bucket start and whether the candle is green (calls).
    internal event Action<DateTime, bool>? OnAskBidCandlePicked;
    public async Task<bool> SetAskBidPickAsync(bool on) =>
        _webView.CoreWebView2 != null && await _webView.CoreWebView2.ExecuteScriptAsync($"setAskBidPick({(on ? "true" : "false")});") == "true";

    internal event Action<DateTime, double?, double?, double?, string?>? OnCandleDetailRequested; // bucket start, price min, price max and bar width (px) of this chart's view

    // Fired (on the UI thread) when the 1-minute candles changed — a tick or a bar; the window redraws.
    internal event Action? OnMinuteCandlesChanged;

    // Trade time of the newest Level 1 tick this panel applied (now, before the first one) — the
    // "clock" of the live candle-detail window.
    internal DateTime LastTickUtc => _lastTickUtc == DateTime.MinValue ? DateTime.UtcNow : _lastTickUtc;

    // CSS px per candle at this chart's current zoom (the ToS Imagen window draws its candles with the same width); null while the page is not up.
    // Panel 2 of the Charts tab only: the "Saliendo de Bollinger con Volatilidad" arrows (set before the page loads).
    internal bool BbVolEnabled { get; set; }

    // Settings > BB Vol: show or hide the arrows.
    internal async Task SetBbVolVisibleAsync(bool visible)
    {
        try { if (_webView.CoreWebView2 != null) await _webView.CoreWebView2.ExecuteScriptAsync($"setBbVolVisible({(visible ? "true" : "false")});"); }
        catch { /* the chart is going away */ }
    }

    internal async Task<double?> GetBarSpacingAsync()
    {
        if (_webView.CoreWebView2 == null) return null;
        var result = await _webView.CoreWebView2.ExecuteScriptAsync("chart.timeScale().options().barSpacing");
        return double.TryParse(result, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;
    }

    // The "1 Min Chart" button: same as a double click on the newest candle of this chart — the one still forming
    // during the session — so it opens the 1-minute window through the same OnCandleDetailRequested path.
    public async Task RequestLastCandleDetailAsync()
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync("openCandleDetailForLast();");
    }

    internal List<CandleData> GetMinuteCandles(DateTime startUtc, DateTime endUtc) =>
        _minuteStore.GetRange(startUtc, endUtc, _rawHistory);

    internal MinuteBucketState GetMinuteBucketState(DateTime bucketStartUtc)
    {
        if (_liveBucket != null && _liveBucket.Time == bucketStartUtc) return MinuteBucketState.Forming;
        var end = bucketStartUtc.AddMinutes(15);
        // The bucket closed, but the bar of its last minute is delivered after the boundary.
        if (_liveBucket != null && _liveBucket.Time > bucketStartUtc && DateTime.UtcNow < end.AddSeconds(90)
            && !_minuteStore.IsOfficial(end.AddMinutes(-1)))
            return MinuteBucketState.Settling;
        return MinuteBucketState.Closed;
    }

    private void RaiseMinuteCandlesChanged()
    {
        if (OnMinuteCandlesChanged == null || _closing || !IsHandleCreated) return;
        BeginInvoke(() => OnMinuteCandlesChanged?.Invoke());
    }

    internal static double? ReadNullableDouble(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number ? el.GetDouble() : null;

    // Inverse of FakeUtcEpochSeconds: the chart's "ET wall-clock digits disguised as UTC" back to a real UTC instant.
    public static DateTime UtcFromFakeEpochSeconds(long seconds)
    {
        var wall = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
        return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), EasternZone);
    }

    // Fires "Trigger Call" or "Trigger Put" when the wick-recovery pattern completes — relayed by
    // TwoPanelChartsControl into Form1.LogLine.
    public event Action<string>? OnWickTriggerEvent;

    // Fires ONCE, the moment the arrow pair arms the wick analysis (the "Trigger Call/Put" watch) —
    // the host uses it to default the ΔSpot textbox to 1 so the estimate can be computed right away.
    public event Action? OnWickAnalysisArmedEvent;

    // Fires every time a diagonal arrow is placed while there is a red AND a green one of different size: true = the red one is the bigger
    // (Put scenario), false = the green one is (Call scenario). The host scrolls its options grid to that side.
    public event Action<bool>? OnArrowScenarioEvent;

    // ==================================================================================
    // Bollinger momentum (panel 2 / Fifteen_RTH only) — the live port of what the Simulator's
    // "Validación / Toque" detection does; see BollingerMomentumDetector for the rule. Fed ONLY by the
    // Level 1 ticks (Streamer_OnLevelOneTick: ordered, with their own trade time — the 6 s polling
    // feed and the 1 min CHART_EQUITY bars are not ticks). One detector lives for the whole process
    // and carries across days (it resets its per-session state itself). Re-arm policy and the 5 s
    // "moving" window are fixed (NextCandle / default), no selector in the live app. Events reach
    // the UI thread through OnBbMomentumEvent (the ticks arrive on the feed's own thread).
    // ==================================================================================
    internal event Action<BbMomentumEvent>? OnBbMomentumEvent;
    private BollingerMomentumDetector? _bbMomentum;

    // Fires (closed bucket 0..25, the tick's UTC time) when a Level 1 tick shows a 15m RTH candle just
    // closed — i.e. the first tick of the next bucket (bucket 26 = the first tick from 16:00 on, which
    // closes the 15:45 candle). Drives the live RTH Price Action screenshots. A tick far from the boundary
    // (a long gap with no ticks) still reports it; the host decides whether it is too late to image.
    internal event Action<int, DateTime>? OnRthCandleClosedEvent;
    // Fires once a day with the tick's UTC time when the first RTH tick (first 15m candle, bucket 0) arrives — the 9:30
    // open. The host decides whether it is late (app started well after 9:30) and writes the Open entry of the note.
    internal event Action<DateTime>? OnRthOpenEvent;
    private int _lastRthBucket = -2;           // -2 = no tick yet; -1 premarket; 0..25 RTH; 26 from 16:00
    private DateOnly _lastRthBucketDay;

    private void TrackRthCandleClose(DateTime utcTime)
    {
        if (_mode != ChartPanelMode.Fifteen_RTH) return;
        var eastern = TimeZoneInfo.ConvertTimeFromUtc(utcTime, EasternZone);
        var tod = eastern.TimeOfDay;
        var bucket = tod < new TimeSpan(9, 30, 0) ? -1
                   : tod >= new TimeSpan(16, 0, 0) ? 26
                   : (int)Math.Floor((tod - new TimeSpan(9, 30, 0)).TotalMinutes / 15.0);

        var day = DateOnly.FromDateTime(eastern);
        if (day != _lastRthBucketDay)
        {
            if (!_closing && IsHandleCreated) BeginInvoke(async () => await PurgeExpiredTLinesAsync()); // a new day: the T-Lines that just expired go
            _lastRthBucketDay = day; _lastRthBucket = bucket;
            if (bucket == 0 && !_closing && IsHandleCreated) BeginInvoke(() => OnRthOpenEvent?.Invoke(utcTime)); // first tick ever, already in RTH
            return;                                                                                         // new session / first tick ever
        }
        if (bucket <= _lastRthBucket) return;                                                    // same bucket (or an out-of-order tick)

        var previous = _lastRthBucket;
        _lastRthBucket = bucket;
        if (previous < 0 && bucket == 0 && !_closing && IsHandleCreated)
            BeginInvoke(() => OnRthOpenEvent?.Invoke(utcTime));                                  // the first RTH tick after the premarket: the open
        if (previous < 0 || _closing || !IsHandleCreated) return;                               // premarket closes nothing
        for (var k = previous; k <= Math.Min(bucket - 1, 25); k++)
        {
            var closed = k;
            BeginInvoke(() => OnRthCandleClosedEvent?.Invoke(closed, utcTime));
        }
    }

    // ---- Open revisit (first 15m candle): see OpenRevisitDetector. Panel 2 only, fed by the Level 1 ticks. ----
    internal event Action<OpenRevisitEvent>? OnOpenRevisitEvent;
    private OpenRevisitDetector? _openRevisit;
    private DateOnly _openRevisitDay;
    private volatile bool _openRevisitLoading;
    private DateOnly _openRevisitLoadingDay;

    // Reads the candle as it is DRAWN (the live 15m bucket the ticks just updated), not its own copy of the ticks.
    private void FeedOpenRevisit(DateTime utcTime, CandleData bucket)
    {
        if (_mode != ChartPanelMode.Fifteen_RTH) return;
        var eastern = TimeZoneInfo.ConvertTimeFromUtc(utcTime, EasternZone);
        var day = DateOnly.FromDateTime(eastern);

        // The wick floor (a fraction of the median first-candle range of the previous days, from the saved tick files)
        // is prepared in the background — premarket included, so it is ready at 9:30. Until then ticks pass by.
        if (_openRevisit == null || _openRevisitDay != day)
        {
            if (!_openRevisitLoading || _openRevisitLoadingDay != day)
            {
                _openRevisitLoading = true;
                _openRevisitLoadingDay = day;
                var symbol = _symbol;
                _ = Task.Run(() =>
                {
                    var median = TickFileMinuteCandles.MedianFirstCandleRange(symbol, day);
                    if (median != null)
                    {
                        _openRevisit = new OpenRevisitDetector(median.Value);
                        _openRevisitDay = day;
                    }
                    // fewer than 5 days of tick files: nothing to detect against today (not retried until tomorrow)
                });
            }
            return;
        }

        if (eastern.TimeOfDay < new TimeSpan(9, 30, 0) || eastern.TimeOfDay >= new TimeSpan(9, 45, 0)) return;
        if (TimeZoneInfo.ConvertTimeFromUtc(bucket.Time, EasternZone).TimeOfDay != new TimeSpan(9, 30, 0)) return; // first candle only

        var ev = _openRevisit.OnCandle(utcTime, bucket.Open, bucket.High, bucket.Low, bucket.Close);
        if (ev == null || _closing || !IsHandleCreated) return;
        BeginInvoke(async () =>
        {
            OnOpenRevisitEvent?.Invoke(ev);
            if (_webView.CoreWebView2 == null) return;
            var open = ev.Open.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var title = $"OPEN {(ev.BodyUp ? "▲" : "▼")} {TimeZoneInfo.ConvertTimeFromUtc(ev.TimeUtc, EasternZone):HH:mm:ss}";
            await _webView.CoreWebView2.ExecuteScriptAsync($"markOpenRevisit({open}, {JsonSerializer.Serialize(title)});");
        });
    }

    private void FeedBbMomentum(decimal price, DateTime utcTime)
    {
        if (_mode != ChartPanelMode.Fifteen_RTH) return;
        var eastern = TimeZoneInfo.ConvertTimeFromUtc(utcTime, EasternZone);
        if (eastern.TimeOfDay < new TimeSpan(9, 30, 0) || eastern.TimeOfDay >= new TimeSpan(16, 0, 0)) return;

        if (_bbMomentum == null)
        {
            var seed = BuildBbMomentumSeed(eastern);
            if (seed == null) return; // history not loaded yet (or too short) — try again on the next tick
            _bbMomentum = new BollingerMomentumDetector(seed, BbRearmPolicy.NextCandle, BollingerMomentumDetector.DefaultMovingWindow);
        }

        var events = _bbMomentum.OnTick(utcTime, price);
        if (events.Count == 0 || _closing || !IsHandleCreated) return;
        foreach (var ev in events)
        {
            var e = ev;
            BeginInvoke(() => OnBbMomentumEvent?.Invoke(e));
        }
    }

    // Closes of the already-COMPLETED 15m RTH candles at this moment: every candle of earlier days plus
    // today's whose bucket is before the one now forming. _closedCandles can also hold the candle still
    // forming (the history load seeds the live bucket with the last historical bar) and, after a bucket
    // change, the same candle twice — both are filtered/deduped here. Needs 20 for a first band value.
    private List<decimal>? BuildBbMomentumSeed(DateTime easternNow)
    {
        List<CandleData> snapshot;
        try { snapshot = _closedCandles.ToList(); }
        catch { return null; } // history load mutating the list right now — next tick

        static int BucketOf(TimeSpan tod) => (int)Math.Floor((tod - new TimeSpan(9, 30, 0)).TotalMinutes / 15.0);
        var currentBucket = BucketOf(easternNow.TimeOfDay);

        var closes = snapshot
            .Select(c => (Candle: c, Eastern: TimeZoneInfo.ConvertTimeFromUtc(c.Time, EasternZone)))
            .Where(x => x.Eastern.Date < easternNow.Date
                        || (x.Eastern.Date == easternNow.Date && x.Eastern.TimeOfDay >= new TimeSpan(9, 30, 0) && BucketOf(x.Eastern.TimeOfDay) < currentBucket))
            .GroupBy(x => x.Candle.Time)
            .Select(g => g.Last().Candle)
            .OrderBy(c => c.Time)
            .Select(c => c.Close)
            .ToList();
        return closes.Count >= 20 ? closes : null;
    }

    private void HandleDiagonalArrowPlaced(decimal p1, decimal p2, bool red)
    {
        if (_mode != ChartPanelMode.Fifteen_RTH) return;
        ResetWickStateIfNewDay();

        var size = Math.Abs(p1 - p2);
        if (red) _lastRedArrowSize = size; else _lastGreenArrowSize = size;

        // Arms on EITHER inequality — a pair drawn the other way (green shorter than red, i.e.
        // arming for the Put scenario) must arm just as well, per explicit request. Only an exact
        // tie (r == g) leaves it unarmed.
        if (!_wickAnalysisArmed && _lastRedArrowSize is { } r && _lastGreenArrowSize is { } g && r != g)
        {
            _wickAnalysisArmed = true;
            OnWickAnalysisArmedEvent?.Invoke();
        }

        if (_lastRedArrowSize is { } redSize && _lastGreenArrowSize is { } greenSize && redSize != greenSize)
            OnArrowScenarioEvent?.Invoke(redSize > greenSize);
    }

    private void HandleDiagonalArrowDeleted(bool red)
    {
        if (_mode != ChartPanelMode.Fifteen_RTH) return;
        // Per explicit request: once armed, deleting an arrow afterward does NOT disarm — only
        // drops the cached size so a still-not-armed comparison starts fresh.
        if (red) _lastRedArrowSize = null; else _lastGreenArrowSize = null;
    }

    private void ResetWickStateIfNewDay()
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone));
        if (_wickStateDate == today) return;
        _wickStateDate = today;
        _wickAnalysisArmed = false;
        _lastRedArrowSize = null;
        _lastGreenArrowSize = null;
        _wickState = WickState.None;
        _wickTriggerFiredToday = false;
    }

    // Called on every live tick (15m RTH panel only) — see UpdateLivePriceFromExternalSource.
    private void EvaluateWickTrigger(decimal price)
    {
        ResetWickStateIfNewDay();
        if (!_wickAnalysisArmed || _wickTriggerFiredToday) return;
        if (_liveBucket == null || _liveBucketIndex != 0) return; // only the session's 1st 15m candle

        var open = _liveBucket.Open;
        switch (_wickState)
        {
            case WickState.None:
                if (price < open) { _wickState = WickState.DippedBelow; _wickLow = price; }
                else if (price > open) { _wickState = WickState.RoseAbove; _wickHigh = price; }
                break;

            case WickState.DippedBelow:
                if (price < _wickLow) { _wickLow = price; break; }
                if (price >= open + (open - _wickLow))
                {
                    _wickTriggerFiredToday = true;
                    OnWickTriggerEvent?.Invoke("Trigger Call");
                }
                break;

            case WickState.RoseAbove:
                if (price > _wickHigh) { _wickHigh = price; break; }
                if (price <= open - (_wickHigh - open))
                {
                    _wickTriggerFiredToday = true;
                    OnWickTriggerEvent?.Invoke("Trigger Put");
                }
                break;
        }
    }

    // ---- Demand/Supply Zone rebote (15m RTH+Overnight panel only) ----
    // Every DZ/SZ line drawn (toggleDzSz — see CoreWebView2_WebMessageReceived's "dzsz" case)
    // arrives one at a time; every 2 form a pair. Geometry decides which kind of zone it is (per
    // the user's own convention — 1st click is always the green/Proximal line, 2nd is always the
    // red/Distal line, but which one ends up numerically higher tells them apart):
    //   Proximal ABOVE Distal -> Demand Zone, drawn BELOW price (bounce UP expected).
    //   Proximal BELOW Distal -> Supply Zone, drawn ABOVE price (bounce DOWN expected).
    // Cleared by ClearDrawingsAsync.
    private readonly List<decimal> _dzSzPendingPrices = new(); // holds an odd single line waiting for its pair
    private readonly List<DemandZoneState> _demandZones = new();
    private readonly List<SupplyZoneState> _supplyZones = new();

    private sealed class DemandZoneState
    {
        public decimal Proximal; // green line — upper boundary (closer to price, zone is below it)
        public decimal Distal;   // red line — lower boundary
        public bool Entered;
        public bool Done; // Confirmed (rebote fired) or Broken (Distal breached) — stop evaluating
    }

    private sealed class SupplyZoneState
    {
        public decimal Proximal; // green line — lower boundary (closer to price, zone is above it)
        public decimal Distal;   // red line — upper boundary
        public bool Entered;
        public bool Done;
    }

    // T-Line + SMA20 breakout signal (Hourly15 and Fifteen_RTH panels, see EvaluateTLineSignal):
    // multiple T-Lines can now be drawn on the same panel, each evaluated independently — this
    // tracks which ones have already fired (by their 4 defining values) so each line signals at
    // most once, the same "fires once per line" guarantee _tLineSignalFired used to give a single
    // shared line. Entries are removed when that specific line is deleted.
    private readonly HashSet<(long T1, decimal P1, long T2, decimal P2)> _tLineSignalFiredFor = new();

    // Fires with a human-readable caption when the T-Line+SMA20 breakout signal triggers — the
    // caller (MultiChartForm) both logs it and pushes the combined 3-chart Telegram snapshot.
    public event Action<string>? OnTLineSignalEvent;

    // Fires once, right after history loads (Hourly15 only — see EvaluateDailyBounce), if
    // yesterday's already-closed daily candle bounced off the daily SMA20. Purely informational —
    // the caller just logs it and shows a hint on the chart; no Telegram push, no automatic action.
    public event Action<string>? OnDailyBounceEvent;

    // Fires with a human-readable caption when a Demand Zone rebote is confirmed (15m
    // RTH+Overnight panel only — see EvaluateDemandZoneRebounds). Pushes its own screenshot to
    // Telegram the same self-contained way Cross-SMA does (SendChartToTelegramAsync below).
    public event Action<string>? OnDemandZoneReboundEvent;

    // Symmetric counterpart — Rebote en Zona de Supply (see EvaluateSupplyZoneRebounds).
    public event Action<string>? OnSupplyZoneReboundEvent;

    // Armed by EvaluateDemandZoneRebounds/EvaluateSupplyZoneRebounds the moment a rebote confirms
    // — from then on, OnAutoZonePushTickEvent fires on every closed 15m candle (below) until
    // StopAutoZonePush() disarms it (or a new rebote re-arms it later). MultiChartForm listens for
    // the tick event and pushes the combined 3-chart snapshot to Telegram each time.
    private bool _autoZonePushArmed;
    public event Action<CandleData>? OnAutoZonePushTickEvent;
    public void StopAutoZonePush() => _autoZonePushArmed = false;

    // Fires (evento, pisoTecho, caption) every time a Piso/Techo watch resolves — 1h panel only.
    // MultiChartForm uses evento/pisoTecho to arm the 15m RTH panel's "Abriendo la Volatilidad"
    // watch (see EvaluateVolatilityOpening on that panel), and mirrors caption into crossLog —
    // only the pre-market Piso/Techo LABELS are chart-only; the real-time Cruce/Rebote resolution
    // itself does get logged everywhere else (crossLog, Telegram, EventLogStore), same as every
    // other signal.
    public event Action<string, string, string>? OnPisoTechoResolvedEvent;

    // Fires (period, price) for each armed SMA — first pre-market (EvaluatePisoTechoOnce), then
    // again on every closed 1h candle for the rest of the session (see the sameDay branch below),
    // so the price always reflects that SMA's CURRENT value, not a frozen pre-market snapshot.
    // MultiChartForm forwards this to the 15m RTH/RTH+Overnight panels (MarkPisoTechoRefLineAsync)
    // to draw/move a dashed reference line at that price, same color as the SMA, so the level is
    // visible there too without needing the 1h panel open. Fires (period) alone when that level
    // gets invalidated by the market-open gap (ValidatePisoTechoAgainstOpen/
    // InvalidateIfBrokenByOpen below) — forwarded the same way to remove the matching reference line.
    public event Action<int, decimal>? OnPisoTechoLevelReadyEvent;
    // (period, duringRth): duringRth is true when the live RTH price crossed the level after the open check had run
    // (panel 2 of the Charts tab then keeps the reference line); false for a premarket cross or the open gap.
    public event Action<int, bool>? OnPisoTechoLevelRemovedEvent;

    // Fires (detail) whenever SendChartToTelegramAsync fails — previously every call site was
    // fire-and-forget with the failure silently discarded (bad/missing credentials, network error,
    // Telegram API error, or the chart WebView2 not being ready yet), leaving no trace anywhere
    // that a push never went out. MultiChartForm mirrors this into crossLog so it's diagnosable.
    public event Action<string>? OnTelegramPushFailedEvent;

    // Fires (price) when a Stk line gets deleted (selected + Delete) on THIS panel — MultiChartForm
    // uses this to remove the matching Stk line on the other 2 panels too, since markStrike draws
    // the same line on all 3 at once. See CoreWebView2_WebMessageReceived's "strike_delete" case.
    public event Action<decimal>? OnStrikeDeletedEvent;

    // Fires (price) when an H-Line gets deleted (selected + Delete) on THIS panel — covers both
    // manually-drawn H-Lines and the auto-drawn prev-day High/Low (same price drawn independently
    // on all 3 panels by markPrevDayHiLo). MultiChartForm uses this to remove the matching line on
    // the other 2 panels too. See CoreWebView2_WebMessageReceived's "hline_delete" case.
    public event Action<decimal>? OnHLineDeletedEvent;

    // Fires (time, price) when a NEW H-Line gets drawn (2 clicks) on THIS panel — MultiChartForm
    // uses this to mirror it onto the other 2 panels. See CoreWebView2_WebMessageReceived's
    // "hline_add" case and addMirroredHLine in chart.html.
    public event Action<long, decimal>? OnHLineDrawnEvent;

    private static readonly TimeZoneInfo EasternZone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");

    public ChartPanel(string symbol, SchwabStreamerClient historyClient, ICandleFeed liveFeed, ChartPanelMode mode, bool quiet = false)
    {
        _quiet         = quiet;
        _symbol        = symbol;
        _historyClient = historyClient;
        _liveFeed      = liveFeed;
        _mode          = mode;
        (_intervalMinutes, _rthOnly) = mode switch
        {
            ChartPanelMode.Hourly15     => (60, true),
            ChartPanelMode.Fifteen_RTH  => (15, true),
            ChartPanelMode.Fifteen_Full => (15, false),
            _ => (60, true)
        };

        _header = new Label
        {
            Dock      = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = Color.White,
            BackColor = Color.FromArgb(19, 23, 34),
            Text      = $"{symbol} — {ModeLabel(mode)}"
        };
        _targetPriceHeaderLabel = new Label
        {
            Dock      = DockStyle.Right,
            Width     = 130,
            TextAlign = ContentAlignment.MiddleRight,
            ForeColor = Color.FromArgb(0x26, 0xa6, 0x9a),
            BackColor = Color.FromArgb(19, 23, 34),
            Cursor    = Cursors.Hand,
            Visible   = false
        };
        _targetPriceHeaderLabel.Click += async (s, e) =>
        {
            if (_webView.CoreWebView2 != null)
                await _webView.CoreWebView2.ExecuteScriptAsync("toggleTargetPriceLine();");
        };
        // "Largo - Corto" trend words, colored per word (see TrendLogSegments) — placed here (top-left
        // header strip, beside the ticker label) instead of as a chart-canvas overlay, per explicit
        // request, so it never sits over the candles. Hidden until the first trend_state message.
        _trendHost = new FlowLayoutPanel
        {
            Dock = DockStyle.Left, AutoSize = true, WrapContents = false, FlowDirection = FlowDirection.LeftToRight,
            BackColor = Color.FromArgb(19, 23, 34), Margin = Padding.Empty, Padding = new Padding(6, 0, 0, 0), Visible = false
        };
        _trendLongLabel = new StrikeLabel { AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Font = new Font(Font, FontStyle.Bold), BackColor = Color.Transparent, Margin = new Padding(0, 4, 0, 0), Cursor = Cursors.Hand };
        _trendDashLabel = new Label { AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Font = new Font(Font, FontStyle.Bold), ForeColor = Color.Silver, BackColor = Color.Transparent, Margin = new Padding(0, 4, 0, 0), Text = " - " };
        _trendShortLabel = new StrikeLabel { AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Font = new Font(Font, FontStyle.Bold), BackColor = Color.Transparent, Margin = new Padding(0, 4, 0, 0), Cursor = Cursors.Hand };
        (_trendLongMode, _trendShortMode) = TrendLabelOverrideStore.Load(symbol, mode.ToString()); // today's choice, if any
        _trendLongLabel.Click += (s, e) => CycleTrendLabel(isLong: true);
        _trendShortLabel.Click += (s, e) => CycleTrendLabel(isLong: false);
        _trendHost.Controls.Add(_trendLongLabel);
        _trendHost.Controls.Add(_trendDashLabel);
        _trendHost.Controls.Add(_trendShortLabel);

        var headerRow = new Panel { Dock = DockStyle.Top, Height = HeaderRowHeight, BackColor = Color.FromArgb(19, 23, 34) };
        headerRow.Controls.Add(_header);
        headerRow.Controls.Add(_trendHost);
        headerRow.Controls.Add(_targetPriceHeaderLabel);

        InitializeWebView();

        Controls.Add(_webView);
        Controls.Add(headerRow);

        // "Potencial CT al Alza/Baja" and daily-bounce hints — 1h panel only, rendered as a green
        // overlay INSIDE the chart itself (chart.html's #hints div, via setTLineHint/
        // setDailyBounceHint) rather than a WinForms Label docked below the WebView. A docked
        // Label reserves its Height even with empty Text, which made the 1h panel's chart area
        // shorter than the other 2 panels (no such labels) whenever no hint was active — an
        // overlay costs no layout space either way, so all 3 panels stay the same height.

        _liveFeed.OnNewCandle     += Streamer_OnNewCandle;
        _liveFeed.OnLevelOneTick  += Streamer_OnLevelOneTick;
        _liveFeed.OnDisconnected  += Streamer_OnDisconnected;

        HandleCreated += async (s, e) => await LoadHistoryAsync();
        Disposed += (s, e) =>
        {
            _closing = true;
            _liveFeed.OnNewCandle    -= Streamer_OnNewCandle;
            _liveFeed.OnLevelOneTick -= Streamer_OnLevelOneTick;
            _liveFeed.OnDisconnected -= Streamer_OnDisconnected;
            if (_webView.CoreWebView2 != null)
                _webView.CoreWebView2.WebMessageReceived -= CoreWebView2_WebMessageReceived;
        };
    }

    private static string ModeLabel(ChartPanelMode mode) => mode switch
    {
        ChartPanelMode.Hourly15     => "1h",
        ChartPanelMode.Fifteen_RTH  => "15m RTH",
        ChartPanelMode.Fifteen_Full => "15m RTH+Overnight",
        _ => mode.ToString()
    };

    private const string CaptureExceptionLogPath = @"C:\OptionsData\EventLog\handler_exceptions.log";
    private static readonly object CaptureExceptionLogLock = new();

    // Renders this panel's actual chart content via the WebView2 engine itself — NOT a screen
    // capture. Used to build the combined 3-chart trade snapshot in MultiChartForm.
    //
    // CapturePreviewAsync can hang indefinitely (not throw — just never resolve) when the WinForms
    // window is minimized or otherwise not actually composited — Windows suspends rendering for
    // non-visible windows, and the WebView2 compositor never produces a frame to capture. Confirmed
    // live: the market-close snapshot fired on time (16:00 ET) but the resulting PNG didn't land on
    // disk until ~19:45, the exact same fire-and-forget Task just sitting there the whole time no
    // one noticed. Wrapped in a timeout so a hung capture times out and gets logged instead of
    // silently blocking whatever awaited this (a Telegram push, an Open/Close snapshot, an events
    // .md write) for hours with zero trace of why.
    private static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(15);

    public async Task<Bitmap?> CaptureImageAsync()
    {
        // Force a repaint and give WebView2's compositor a moment to actually commit the frame
        // before capturing — confirmed live: the combined-snapshot push fired right after this
        // panel's own candle-close redraw (updateLastCandle/resetToNewDayCandle) came back BLANK
        // (no candles at all) while the sibling panels, captured a beat later in the same loop,
        // came out fine. ExecuteScriptAsync resolving only means the JS call ran, not that the
        // browser has painted the result yet — capturing immediately after can catch a stale/blank
        // frame from before the redraw. A single forced repaint + short delay is cheap insurance;
        // every event this feeds (Telegram pushes, events .md) can tolerate a few extra ms.
        await _webView.CoreWebView2.ExecuteScriptAsync("forceRepaint();");
        await Task.Delay(80);

        var captureTask = CapturePreviewBitmapAsync();
        var completed = await Task.WhenAny(captureTask, Task.Delay(CaptureTimeout));
        if (completed != captureTask)
        {
            LogCaptureException(new TimeoutException(
                $"CapturePreviewAsync did not resolve within {CaptureTimeout.TotalSeconds}s — window likely minimized/not composited."));
            return null;
        }
        return await captureTask;
    }

    private async Task<Bitmap> CapturePreviewBitmapAsync()
    {
        using var stream = new MemoryStream();
        await _webView.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
        stream.Position = 0;
        return new Bitmap(stream);
    }

    private void LogCaptureException(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CaptureExceptionLogPath)!);
            lock (CaptureExceptionLogLock)
            {
                File.AppendAllText(CaptureExceptionLogPath,
                    $"[{DateTime.Now:O}] ChartPanel.CaptureImageAsync symbol={_symbol} mode={_mode}{Environment.NewLine}{ex}{Environment.NewLine}{new string('-', 80)}{Environment.NewLine}");
            }
        }
        catch
        {
            // Best-effort logging — never let a logging failure cascade.
        }
    }

    private void InitializeWebView()
    {
        _webView = new WebView2 { Dock = DockStyle.Fill };
    }

    // Toggles DZ/SZ drawing mode on/off. While on, every pair of clicks on this panel's chart
    // draws a new demand (green) + supply (red) line pair — keeps going until toggled off.
    // Called from the "DZ/SZ" toolbar button in MultiChartForm. Returns the new on/off state.
    // discardIncomplete: when this turns it OFF with a pair half drawn, the lone first line is removed (used by the Charts tab's auto-disarm).
    public async Task<bool> ToggleDzSzModeAsync(bool discardIncomplete = false)
    {
        if (_webView.CoreWebView2 == null) return false;
        var result = await _webView.CoreWebView2.ExecuteScriptAsync(discardIncomplete ? "toggleDzSz(true);" : "toggleDzSz();");
        if (discardIncomplete && result != "true") _dzSzPendingPrices.Clear(); // turned off: a lone first line was discarded, so it no longer waits for a pair
        return result == "true";
    }

    // Fires every time a DZ/SZ line is drawn on this panel (each click of the tool) — the Charts tab restarts its 15 s auto-disarm with it.
    public event Action? OnZoneLineDrawnEvent;

    // "Stk Call"/"Stk Put" toolbar buttons (TwoPanelChartsControl, panel 2 only) — up to 4 short
    // dashed reference lines pinned to the right edge, at strike prices captured once at click
    // time (see chart.html's setStkCallLines/setStkPutLines). Empty array turns them off.
    public async Task SetStkCallLinesAsync(IEnumerable<decimal> prices)
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"setStkCallLines({JsonSerializer.Serialize(prices)});");
    }

    public async Task SetStkPutLinesAsync(IEnumerable<decimal> prices)
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"setStkPutLines({JsonSerializer.Serialize(prices)});");
    }

    // "Trigger Call/Put" Ask(frozen)/Bid(live)/PnL% labels — only takes effect on strikes whose
    // Stk Call/Put line is already showing (see chart.html's setStkCallLabels' own comment).
    // TwoPanelChartsControl computes the formatted Ask/Bid text and the PnL sign; chart.html colors
    // each piece independently (Ask green, Bid orange, PnL green/red). Ported from the Simulator's
    // identical SimulatedChartPanel methods.
    public async Task SetStkCallLabelsAsync(IEnumerable<(decimal Price, string Ask, string Bid, string PnlText, bool PnlPositive)> entries)
    {
        if (_webView.CoreWebView2 == null) return;
        var payload = entries.Select(e => new { price = e.Price, label = new { ask = e.Ask, bid = e.Bid, pnlText = e.PnlText, pnlPositive = e.PnlPositive } });
        await _webView.CoreWebView2.ExecuteScriptAsync($"setStkCallLabels({JsonSerializer.Serialize(payload)});");
    }

    public async Task SetStkPutLabelsAsync(IEnumerable<(decimal Price, string Ask, string Bid, string PnlText, bool PnlPositive)> entries)
    {
        if (_webView.CoreWebView2 == null) return;
        var payload = entries.Select(e => new { price = e.Price, label = new { ask = e.Ask, bid = e.Bid, pnlText = e.PnlText, pnlPositive = e.PnlPositive } });
        await _webView.CoreWebView2.ExecuteScriptAsync($"setStkPutLabels({JsonSerializer.Serialize(payload)});");
    }

    // SMA20/40 (short-term) and SMA100/200 (long-term) trend, "up"/"down"/null each, reported by
    // chart.html only when the pair changes (1h panel). Consumers log TrendLogText(...).
    public event Action<string?, string?>? OnTrendStateChanged;

    internal const int HeaderRowHeight = 22; // the ticker and trend words strip on top of the chart

    // Panel 1: direction of the latest SMA20/40 cross (null = none) + day keys of every Salto since.
    // Relayed to panel 2's "Salto en Efecto" (see TwoPanelChartsControl / SimulatorForm).
    public event Action<bool?, long[]>? OnSaltoSetupChanged;

    // Panel 2: (active, erased, open, close) of "Salto en Efecto" — drives the 3:45 PM Telegram push.
    public event Action<bool, bool, decimal?, decimal?>? OnSaltoEffectStateChanged;

    internal static bool? ParseSaltoCrossUp(JsonElement root) =>
        root.TryGetProperty("crossUp", out var cu) && (cu.ValueKind == JsonValueKind.True || cu.ValueKind == JsonValueKind.False) ? cu.GetBoolean() : null;

    internal static long[] ParseSaltoDays(JsonElement root) =>
        root.TryGetProperty("saltoDays", out var sd) && sd.ValueKind == JsonValueKind.Array
            ? sd.EnumerateArray().Select(e => e.GetInt64()).ToArray() : Array.Empty<long>();

    public async Task SetSaltoSetupAsync(bool? crossUp, long[] saltoDays)
    {
        if (_webView.CoreWebView2 == null) return;
        var upArg = crossUp == null ? "null" : (crossUp.Value ? "true" : "false");
        await _webView.CoreWebView2.ExecuteScriptAsync($"setSaltoSetup({upArg}, [{string.Join(",", saltoDays)}]);");
    }

    // Log block for the trend state, or null when neither side has a direction. The 3 dash lines
    // (fixed reminder text, worded per trend: Piso MM when bullish, Techo MM when bearish) only
    // appear when BOTH trends agree, per explicit request. Shared by the live Charts tab and the Simulator.
    // First line is "<largo> - <corto>" (long-term SMA100/200 first, short-term SMA20/40 second),
    // each word colored: Alcista green, Bajista red, Neutral (no direction yet) gray. Segments with a
    // null color use the log's normal color.
    public static List<(string Text, Color? Color)>? TrendLogSegments(string? shortDir, string? longDir)
    {
        if (shortDir == null && longDir == null) return null; // nothing known -> log nothing
        static (string, Color?) Word(string? dir) => dir switch
        {
            "up" => ("Alcista", Color.LimeGreen),
            "down" => ("Bajista", Color.Red),
            _ => ("Neutral", Color.Gray)
        };
        var (longWord, longColor) = Word(longDir);
        var (shortWord, shortColor) = Word(shortDir);
        var segs = new List<(string, Color?)>
        {
            (longWord, longColor), (" - ", null), (shortWord, shortColor), (Environment.NewLine, null)
        };
        if (shortDir != null && shortDir == longDir)
        {
            var up = shortDir == "up";
            segs.Add(((up ? "-Sal BB Vol Alza" : "-Sal BB Vol Baja") + Environment.NewLine, null));
            segs.Add(((up ? "-Rebote en Piso MM (+ Vela Conf + Sal BB Vol)" : "-Rebote en Techo MM (+ Vela Conf + Sal BB Vol)") + Environment.NewLine, null));
            segs.Add(((up ? "-Ruptura de Piso MM (+ Vela Conf + Sal BB Vol)" : "-Ruptura de Techo MM (+ Vela Conf + Sal BB Vol)") + Environment.NewLine, null));
        }
        return segs;
    }

    public static string SegmentsToPlainText(IEnumerable<(string Text, Color? Color)> segments) =>
        string.Concat(segments.Select(s => s.Text)).TrimEnd((char)13, (char)10);

    // Appends the segments to a RichTextBox, each in its own color (null = the box's ForeColor).
    public static void AppendColored(RichTextBox box, IEnumerable<(string Text, Color? Color)> segments)
    {
        foreach (var (text, color) in segments)
        {
            box.SelectionStart = box.TextLength;
            box.SelectionLength = 0;
            box.SelectionColor = color ?? box.ForeColor;
            box.AppendText(text);
        }
        box.SelectionColor = box.ForeColor;
    }

    // "Reset Stk" button — clears the label without removing the lines/strike-price text.
    public async Task ClearStkCallLabelsAsync()
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync("clearStkCallLabels();");
    }

    public async Task ClearStkPutLabelsAsync()
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync("clearStkPutLabels();");
    }

    // Running Min/Max PnL% shown next to the strike price label, right-justified — unlike the
    // trigger-fed Ask/Bid/PnL% above the line, this runs continuously the whole time Stk Call/Put
    // is on, no 1st-15m-candle window. minText/maxText are null when nothing to show yet (e.g.
    // never gone negative/positive) — TwoPanelChartsControl decides that, this just forwards it.
    public async Task SetStkCallMinMaxAsync(IEnumerable<(decimal Price, string? MinText, string? MaxText)> entries)
    {
        if (_webView.CoreWebView2 == null) return;
        var payload = entries.Select(e => new { price = e.Price, minText = e.MinText, maxText = e.MaxText });
        await _webView.CoreWebView2.ExecuteScriptAsync($"setStkCallMinMax({JsonSerializer.Serialize(payload)});");
    }

    public async Task SetStkPutMinMaxAsync(IEnumerable<(decimal Price, string? MinText, string? MaxText)> entries)
    {
        if (_webView.CoreWebView2 == null) return;
        var payload = entries.Select(e => new { price = e.Price, minText = e.MinText, maxText = e.MaxText });
        await _webView.CoreWebView2.ExecuteScriptAsync($"setStkPutMinMax({JsonSerializer.Serialize(payload)});");
    }

    // Toggles Rect drawing mode on/off. While on, every pair of clicks draws a new sky-blue
    // rectangle between them (opposite corners, no value labels). Same toggle pattern as DZ/SZ.
    public async Task<bool> ToggleRectModeAsync()
    {
        if (_webView.CoreWebView2 == null) return false;
        var result = await _webView.CoreWebView2.ExecuteScriptAsync("toggleRect();");
        return result == "true";
    }

    // Toggles the 1h panel's gray Rect tool on/off — same 2-click draw as Rect, but filled gray
    // (marking sideways/consolidation ranges) and each rectangle can be selected by clicking its
    // border and removed with the Delete key, independent of whether the tool is armed.
    public async Task<bool> ToggleRectGrisModeAsync()
    {
        if (_webView.CoreWebView2 == null) return false;
        var result = await _webView.CoreWebView2.ExecuteScriptAsync("toggleGrayRect();");
        return result == "true";
    }

    // Toggles T-Line drawing mode on/off. While on, every pair of clicks draws a new orange line
    // segment between them (not extended to the chart edges). Same toggle pattern as Rect.
    public async Task<bool> ToggleTLineModeAsync()
    {
        if (_webView.CoreWebView2 == null) return false;
        var result = await _webView.CoreWebView2.ExecuteScriptAsync("toggleTLine();");
        return result == "true";
    }

    // Fires when a T-Line's 2nd click completes it — chart.html auto-disarms itself at that
    // point (single-shot per press), so MultiChartForm listens for this to reset the
    // corresponding button's color back to normal.
    public event Action? OnTLinePlacedEvent;

    // Fires when a rectangle's 2nd click completes it — chart.html auto-disarms itself at that
    // point (single-shot per press), so MultiChartForm listens for this to reset the "Rect"
    // button's color back to normal. Same pattern as OnTLinePlacedEvent.
    public event Action? OnRectPlacedEvent;

    // Same idea, for the OTHER "Rect" button (gray filled rectangle, panel 1) — a separate tool
    // with its own arm/disarm state in chart.html (grayRectArmed), so it needs its own event.
    public event Action? OnRectGrisPlacedEvent;

    // Toggles H-Line drawing mode on/off. While on, every click draws a new red horizontal line
    // from the click point to the right edge of the chart. Same toggle pattern as DZ/SZ.
    public async Task<bool> ToggleHLineModeAsync()
    {
        if (_webView.CoreWebView2 == null) return false;
        var result = await _webView.CoreWebView2.ExecuteScriptAsync("toggleHLine();");
        return result == "true";
    }

    // Toggles P-Line ("price alert" line) drawing mode on/off — panel 2 (15m RTH) only, per
    // explicit request. Single click draws a dashed horizontal line; single-shot (auto-disarms
    // after one placement, see chart.html's 'pline_placed' message and OnPLinePlacedEvent below).
    // No mirroring to other panels, no persistence — session-only, tracked in _pLines below.
    public async Task<bool> TogglePLineModeAsync()
    {
        if (_webView.CoreWebView2 == null) return false;
        var result = await _webView.CoreWebView2.ExecuteScriptAsync("togglePLine();");
        return result == "true";
    }

    // Fires once a P-Line is actually placed (single-shot tool auto-disarms itself in chart.html)
    // so the toolbar button's color can reset, same pattern as OnArrowPlacedEvent/OnTLinePlacedEvent.
    public event Action? OnPLinePlacedEvent;

    // Fires (price, direction) the moment a live tick crosses an armed P-Line in the expected
    // direction — see UpdateLivePriceFromExternalSource. The line itself stays drawn afterward
    // (removed from _pLines below so it can't fire twice, but chart.html's own primitive is left
    // untouched) — TwoPanelChartsControl subscribes to capture a snapshot and send the Telegram push.
    public event Action<decimal, string>? OnPLineCrossedEvent;

    // The symbol's P-Lines, shared with the 1-minute window and ToS Imagen (see PLineSet). Panel 2 owns them and watches the price.
    internal PLineSet PLines
    {
        get
        {
            if (_pLineSet != null) return _pLineSet;
            _pLineSet = new PLineSet();
            _pLineSet.Changed += async () =>
            {
                try { if (_webView.CoreWebView2 != null) await _webView.CoreWebView2.ExecuteScriptAsync($"syncPLines({_pLineSet.Json()});"); }
                catch { /* the panel is closing */ }
            };
            return _pLineSet;
        }
    }
    private PLineSet? _pLineSet;

    // The P-Lines still waiting to be reached (a crossed one leaves this list, its drawing stays) — read by the practice projection table.
    public List<decimal> PendingPLinePrices() => PLines.PendingPrices();

    // Checks every pending P-Line against the latest live price — called from UpdateLivePriceFromExternalSource, panel 2 (15m RTH) only.
    private void EvaluatePLineCross(decimal price) => PLines.Cross(price, (line, direction) => OnPLineCrossedEvent?.Invoke(line, direction));

    // Toggles Text-placement mode on/off. While on, every click writes `text` (captured by the
    // caller — MultiChartForm's own multiline textbox, not the Windows clipboard, per explicit
    // request) at that click's point — session-only, never persisted. Same
    // single-button-arms-all-3-panels convention as H-Line (see MultiChartForm's btnRthTLine
    // sibling button), but no mirroring: each panel only places text where it was itself clicked.
    public async Task<bool> ToggleTextModeAsync(string text)
    {
        if (_webView.CoreWebView2 == null) return false;
        var result = await _webView.CoreWebView2.ExecuteScriptAsync($"toggleTextMode({JsonSerializer.Serialize(text)});");
        return result == "true";
    }

    // Fires when a click while Text-placement mode is armed actually places a label — chart.html
    // auto-disarms itself at that point (single-shot per press), so MultiChartForm listens for
    // this to reset the "Text" button's color back to normal on all 3 panels.
    public event Action? OnTextPlacedEvent;

    // Toggles Arrow drawing mode on/off. While on, every pair of clicks draws a line + arrowhead
    // between them — red if the 1st click is above (higher price than) the 2nd, green otherwise.
    // Same toggle pattern as Rect/T-Line.
    // The labeled arrows ("Sal BB Vol" / "Pot Ent a BB", single-shot): arms (true) / disarms (false) the one with this label. Fires
    // OnBbVolArrowPlacedEvent when its 2nd click draws it.
    public async Task<bool> ToggleLabeledArrowModeAsync(string label)
    {
        if (_webView.CoreWebView2 == null) return false;
        var result = await _webView.CoreWebView2.ExecuteScriptAsync($"toggleArrowLabeled({JsonSerializer.Serialize(label)});");
        return result == "true";
    }

    public event Action? OnBbVolArrowPlacedEvent;

    public async Task<bool> ToggleArrowModeAsync()
    {
        if (_webView.CoreWebView2 == null) return false;
        var result = await _webView.CoreWebView2.ExecuteScriptAsync("toggleArrow();");
        return result == "true";
    }

    // Programmatic (not click-driven) red "Expired!!!" marker at the most recent candle — used
    // by the 4pm ET expiration auto-close, not exposed via any UI toggle.
    public async Task MarkExpiredAsync()
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync("markExpired();");
    }

    // Toggles the dashed vertical day-divider lines on/off — only meaningful on the 1h panel
    // (Hourly15), separates the last 5 days' worth of hourly candles with a line at the start of
    // each of the last 4 (today's candles sit to the right of the most recent one, unbounded).
    public async Task<bool> ToggleDayDividersAsync()
    {
        if (_webView.CoreWebView2 == null) return false;
        var result = await _webView.CoreWebView2.ExecuteScriptAsync("toggleDayDividers();");
        return result == "true";
    }

    // Full-width green line + "Stk=xxx" label at the given price — fired when a trade (demo or
    // real) opens, on all 3 panels. Accumulates across trades, never auto-removed.
    public async Task MarkStrikeAsync(decimal strike, bool dashed = false, string? color = null)
    {
        if (_webView.CoreWebView2 == null) return;
        var priceStr = strike.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!dashed && color == null) await _webView.CoreWebView2.ExecuteScriptAsync($"markStrike({priceStr});");
        else await _webView.CoreWebView2.ExecuteScriptAsync($"markStrike({priceStr}, null, {(dashed ? "true" : "false")}, {(color == null ? "null" : $"'{color}'")});");
    }

    // Fires (pairId, strike) when a trade's open/close spot rayitas were deleted on THIS panel — the
    // Stk line + ΔS label of that trade went with them here; the host relays this to the sibling
    // panels' RemoveTradeMarksAsync so the whole trade disappears from every chart.
    public event Action<string?, decimal?>? OnTradeMarksDeletedEvent;

    public async Task RemoveTradeMarksAsync(string? pairId, decimal? strike)
    {
        if (pairId != null) _tradeSpotMarks.RemoveAll(m => m.PairId == pairId);
        if (_webView.CoreWebView2 == null) return;
        var strikeArg = strike.HasValue ? strike.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "null";
        await _webView.CoreWebView2.ExecuteScriptAsync($"removeTradeMarks({JsonSerializer.Serialize(pairId)}, {strikeArg});");
    }

    // Puts an "R" on this strike's existing Stk line — a Refuerzo (2nd trade at the same strike)
    // happened there; the 2nd/combined trades don't draw a second line (see markStrike).
    public async Task MarkReinforcementAsync(decimal strike)
    {
        if (_webView.CoreWebView2 == null) return;
        var priceStr = strike.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _webView.CoreWebView2.ExecuteScriptAsync($"markReinforcement({priceStr});");
    }

    // Removes a Stk line at the given price — called on the 2 SIBLING panels when OnStrikeDeletedEvent
    // fires from wherever the user actually clicked + pressed Delete (see MultiChartForm).
    public async Task RemoveStrikeLineAsync(decimal strike, string? color = null)
    {
        if (_webView.CoreWebView2 == null) return;
        var priceStr = strike.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _webView.CoreWebView2.ExecuteScriptAsync(color == null ? $"removeStrikeLine({priceStr});" : $"removeStrikeLine({priceStr}, '{color}');");
    }

    // Removes an H-Line at the given price — called on the 2 SIBLING panels when
    // OnHLineDeletedEvent fires from wherever the user actually clicked + pressed Delete.
    public async Task RemoveHLineAsync(decimal price)
    {
        if (_webView.CoreWebView2 == null) return;
        var priceStr = price.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _webView.CoreWebView2.ExecuteScriptAsync($"removeHLine({priceStr});");
    }

    // Adds an H-Line to THIS panel without arming click mode — called on the 2 SIBLING panels when
    // OnHLineDrawnEvent fires from wherever the user actually drew it.
    public async Task AddMirroredHLineAsync(long time, decimal price)
    {
        if (_webView.CoreWebView2 == null) return;
        var priceStr = price.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _webView.CoreWebView2.ExecuteScriptAsync($"addMirroredHLine({time}, {priceStr});");
    }

    // Draws a T-Line on THIS panel AND persists it under this panel's own TLineStore tag ("1h"/
    // "RTH") — called when a T-Line is drawn on the corresponding DailyChartForm tab ("Hora" ->
    // this panel in Hourly15 mode, "15 Min" -> this panel in RTH mode), per explicit request that
    // those replicate onto the live chart (one-way: Daily -> live only, and it should survive the
    // live chart being closed/reopened on its own, unlike AddMirroredHLineAsync above which is
    // visual-only since H-Lines aren't stored per-panel).
    public async Task AddMirroredTLineAsync(long t1, decimal p1, long t2, decimal p2, DateOnly? created = null)
    {
        TLineStore.Append(_symbol, TLineModeTag, t1, p1, t2, p2, created);
        // Same "Potencial CT al Alza/Baja" hint a directly-drawn T-Line gets (see the "tline" case
        // in CoreWebView2_WebMessageReceived) — without this, EvaluateTLineSignal would still fire
        // the eventual breakout correctly (it reloads TLineStore fresh every candle close), but the
        // on-screen hint that tells the user the analysis is "armed" never appeared.
        UpdateTLineHint(t1, p1, t2, p2);
        if (_webView.CoreWebView2 == null) return;
        var p1Str = p1.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var p2Str = p2.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _webView.CoreWebView2.ExecuteScriptAsync($"addMirroredTLine({t1}, {p1Str}, {t2}, {p2Str});");
    }

    // Blue / Color Rects drawn on DailyChartForm's "Hora" tab, mirrored onto THIS panel (Hourly15
    // only). They live in RectStore under the Daily form's own tags — this panel reads/deletes
    // straight from those instead of keeping a second copy, so a rect deleted here can't come
    // back from a stale duplicate (the T-Line resurrection bug's cause).
    private const string HoraRectTag = "DailyHora";
    private const string HoraColorRectTag = "DailyHoraColor";

    private async Task LoadHoraRectsAsync()
    {
        if (_mode != ChartPanelMode.Hourly15 || _webView.CoreWebView2 == null) return;
        var rects = RectStore.Load(_symbol, HoraRectTag);
        if (rects.Count > 0)
            await _webView.CoreWebView2.ExecuteScriptAsync($"loadRects({JsonSerializer.Serialize(rects.Select(r => new { t1 = r.T1, p1 = r.P1, t2 = r.T2, p2 = r.P2 }))});");
        var colorRects = RectStore.Load(_symbol, HoraColorRectTag);
        if (colorRects.Count > 0)
            await _webView.CoreWebView2.ExecuteScriptAsync($"loadColorRects({JsonSerializer.Serialize(colorRects.Select(r => new { t1 = r.T1, p1 = r.P1, t2 = r.T2, p2 = r.P2 }))});");
    }

    // Circles drawn on the Hora tab (RectStore tag "DailyHoraCircle": center t1/p1, edge t2/p2).
    private const string HoraCircleTag = "DailyHoraCircle";

    private async Task LoadHoraCirclesAsync()
    {
        if (_mode != ChartPanelMode.Hourly15 || _webView.CoreWebView2 == null) return;
        var circles = RectStore.Load(_symbol, HoraCircleTag);
        if (circles.Count > 0)
            await _webView.CoreWebView2.ExecuteScriptAsync($"loadCircles({JsonSerializer.Serialize(circles.Select(r => new { t1 = r.T1, p1 = r.P1, t2 = r.T2, p2 = r.P2 }))});");
    }

    // Visual only — the Daily form already wrote/removed the RectStore entry.
    public async Task MirrorCircleAsync(bool add, long t1, decimal p1, long t2, decimal p2)
    {
        if (_mode != ChartPanelMode.Hourly15 || _webView.CoreWebView2 == null) return;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        await _webView.CoreWebView2.ExecuteScriptAsync($"{(add ? "addMirroredCircle" : "removeMirroredCircle")}({t1}, {p1.ToString(inv)}, {t2}, {p2.ToString(inv)});");
    }

    // Visual only — the Daily form already wrote/removed the RectStore entry.
    public async Task MirrorRectAsync(bool color, bool add, long t1, decimal p1, long t2, decimal p2)
    {
        if (_mode != ChartPanelMode.Hourly15 || _webView.CoreWebView2 == null) return;
        var fn = (add ? "addMirrored" : "removeMirrored") + (color ? "ColorRect" : "Rect");
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        await _webView.CoreWebView2.ExecuteScriptAsync($"{fn}({t1}, {p1.ToString(inv)}, {t2}, {p2.ToString(inv)});");
    }

    // Removes a mirrored T-Line — called when the ORIGINATING T-Line (drawn on DailyChartForm's
    // "Hora"/"15 Min" tab) gets deleted there, so the live chart's copy and its TLineStore entry
    // don't outlive it.
    public async Task RemoveMirroredTLineAsync(long t1, decimal p1, long t2, decimal p2)
    {
        TLineStore.Remove(_symbol, TLineModeTag, t1, p1, t2, p2);
        // Same disarm a directly-deleted T-Line gets (see the "tline_delete" case in
        // CoreWebView2_WebMessageReceived) — clears the "Potencial CT" hint and stops
        // EvaluateTLineSignal from ever firing for this now-gone line.
        _tLineSignalFiredFor.Remove((t1, p1, t2, p2));
        if (_webView.CoreWebView2 == null) return;
        _ = _webView.CoreWebView2.ExecuteScriptAsync("setTLineHint('');");
        var p1Str = p1.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var p2Str = p2.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _webView.CoreWebView2.ExecuteScriptAsync($"removeMirroredTLine({t1}, {p1Str}, {t2}, {p2Str});");
    }

    // Panel 2 (the "RTH" store): removes from the file AND from this chart the T-Lines that expired (see TLineStore.IsExpired).
    // Called when a new trading day starts with the app open; at chart open LoadSavedTLinesAsync already cleans the file.
    private async Task PurgeExpiredTLinesAsync()
    {
        if (TLineModeTag != "RTH") return;
        var today = TLineStore.TodayEastern();
        foreach (var l in TLineStore.LoadWithCreated(_symbol, TLineModeTag).Where(l => TLineStore.IsExpired(l.Created, l.T2, today)).ToList())
            await RemoveMirroredTLineAsync(l.T1, l.P1, l.T2, l.P2);
    }

    // Draws/updates this panel's All-Time High reference line — called on chart open (loaded from
    // AllTimeHighStore) and again on the other 2 panels when the 1h panel persists a new one at the
    // close (see OnAllTimeHighUpdatedEvent).
    public async Task MarkAllTimeHighAsync(decimal price)
    {
        _athValue = price;
        if (_webView.CoreWebView2 == null) return;
        var priceStr = price.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _webView.CoreWebView2.ExecuteScriptAsync($"markAllTimeHigh({priceStr});");
    }

    // Shows/hides the ATH reference line — a toolbar checkbox, per explicit request, same
    // show/hide-only convention as SetBollingerEdgeMarkersVisibleAsync.
    public async Task SetAllTimeHighVisibleAsync(bool show)
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"setAllTimeHighVisible({(show ? "true" : "false")});");
    }

    // Independent from SetAllTimeHighVisibleAsync above (the toolbar checkbox), driven by Form1's status-bar "ATH: xxx" label:
    // mode 0 = Auto (checkbox + proximity), 1 = Armed (always shown), 2 = Disarmed (always hidden).
    public async Task SetAllTimeHighModeAsync(int mode)
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"setAllTimeHighMode({mode});");
    }

    // Finviz analyst Target Price text, top-right of this panel (see FinvizTargetPriceService.cs
    // and TwoPanelChartsControl, the only caller — panel 2/15m RTH, individual stocks only).
    // price: null hides the label instead of showing a stale/wrong value (fetch failed, or the
    // symbol isn't in FinvizTargetPriceService's supported list).
    public async Task SetTargetPriceAsync(decimal? price)
    {
        // Waits for CoreWebView2 instead of bailing out if it isn't ready yet — the initial call
        // (TwoPanelChartsControl's HandleCreated) races ahead of this panel's own WebView2 init.
        // EnsureCoreWebView2Async is idempotent/cheap once already initialized.
        await _webView.EnsureCoreWebView2Async();
        if (_webView.CoreWebView2 == null)
        {
            DebugLog($"SetTargetPriceAsync: symbol={_symbol} mode={_mode} CoreWebView2 STILL null after EnsureCoreWebView2Async");
            return;
        }

        // CoreWebView2 existing isn't enough — that same initial call also races ahead of THIS
        // panel's own LoadHistoryAsync actually navigating to chart.html and finishing its
        // top-level <script> execution (Navigate() + NavigationCompleted can take a while: history
        // fetch, indicator setup). Calling showTargetPrice/hideTargetPrice before that finishes
        // throws "not defined" (ExecuteScriptAsync just returns null, no exception surfaces to
        // C#) and, since this is only ever called again 30 minutes later, the label silently never
        // appears for the rest of that window. Poll for the function actually existing first,
        // short retry — chart.html finishes loading well within a couple seconds in practice.
        for (int attempt = 0; attempt < 20; attempt++)
        {
            var ready = await _webView.CoreWebView2.ExecuteScriptAsync("typeof showTargetPrice === 'function'");
            if (ready == "true") break;
            if (attempt == 19)
            {
                DebugLog($"SetTargetPriceAsync: symbol={_symbol} mode={_mode} gave up waiting for showTargetPrice to be defined");
                return;
            }
            await Task.Delay(250);
        }

        if (price == null)
        {
            await _webView.CoreWebView2.ExecuteScriptAsync("hideTargetPrice();");
            _targetPriceHeaderLabel.Visible = false;
            return;
        }
        var priceStr = price.Value.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
        await _webView.CoreWebView2.ExecuteScriptAsync($"showTargetPrice({priceStr});");
        _targetPriceHeaderLabel.Text    = $"TargetP= {priceStr}";
        _targetPriceHeaderLabel.Visible = true;
    }

    // Shows/hides the white Bollinger-band edge markers (panel 15m RTH only) — a toolbar checkbox,
    // per explicit request. The underlying calculation keeps running either way (see
    // enableBollingerEdgeMarkers/recalculateBollinger in chart.html); this only toggles the draw.
    public async Task SetBollingerEdgeMarkersVisibleAsync(bool show)
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"setBollingerEdgeMarkersVisible({(show ? "true" : "false")});");
    }

    // White line at the underlying spot price the moment a trade is opened or closed — panels 2
    // (15m RTH) and 3 (RTH+Overnight). Same markEntrySpot JS function the Simulator already uses
    // (anchors to whichever candle is currently last in the series, spans 3 bar-widths).
    // Accumulates, one segment per call, never auto-removed.
    //
    // entryTime (Eastern wall-clock, same convention as CandleData.Time — see FakeUtcEpochSeconds)
    // is only passed when REPLAYING a persisted trade from a previous day (see
    // ReplayPersistedEntryMarkersAsync below) — omitted, it anchors to whichever candle is
    // currently forming, same as the original live-tick call site always did.
    // isClose/isCall: per explicit request, only the CLOSE line gets a "C" label (above for a
    // Call, below for a Put) — omitted for the open call and for replayed still-open trades.
    public async Task MarkEntrySpotAsync(decimal price, DateTime? entryTime = null, string color = "#ffffff", bool isClose = false, bool isCall = false, string? pairId = null, decimal? strike = null)
    {
        if (_webView.CoreWebView2 == null) return;
        var priceStr = price.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var strikeArg = strike.HasValue ? strike.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "null";
        var timeArg = entryTime.HasValue
            ? new DateTimeOffset(DateTime.SpecifyKind(entryTime.Value, DateTimeKind.Utc)).ToUnixTimeSeconds().ToString()
            : "undefined";
        var isCloseStr = isClose ? "true" : "false";
        var isCallStr = isCall ? "true" : "false";
        // The exact moment of the trade event (chart seconds): the given entry time, otherwise the newest tick.
        var eventSeconds = entryTime.HasValue
            ? new DateTimeOffset(DateTime.SpecifyKind(entryTime.Value, DateTimeKind.Utc)).ToUnixTimeSeconds()
            : FakeUtcEpochSeconds(_lastTickUtc == DateTime.MinValue ? DateTime.UtcNow : _lastTickUtc);
        await _webView.CoreWebView2.ExecuteScriptAsync($"markEntrySpot({priceStr}, {timeArg}, {JsonSerializer.Serialize(color)}, {isCloseStr}, {isCallStr}, {JsonSerializer.Serialize(pairId)}, {strikeArg}, {eventSeconds});");
        KeepSpotMark(new TradeSpotMark(price, eventSeconds, color, isClose, isCall, pairId));
        OnEntrySpotMarked?.Invoke(price, eventSeconds, isClose);
    }


    // The Stk lines this panel is drawing right now (price, anchor chart-seconds, solid / dashed, colour), read from the page itself so the
    // ToS Imagen window shows exactly what is on screen here (deletes, Reset Stk and practice removals included).
    // At a trade's close: its entry Ask and PnL% written over the line of its strike.
    public async Task SetStrikeResultAsync(decimal strike, decimal ask, decimal? pct)
    {
        if (_webView.CoreWebView2 == null || pct == null) return;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        await _webView.CoreWebView2.ExecuteScriptAsync($"setStrikeResult({strike.ToString(inv)}, {ask.ToString(inv)}, {pct.Value.ToString(inv)});");
    }

    internal async Task<IReadOnlyList<StrikeLineMark>> GetStrikeLinesAsync()
    {
        try
        {
            if (_webView.CoreWebView2 == null) return Array.Empty<StrikeLineMark>();
            var json = await _webView.CoreWebView2.ExecuteScriptAsync("JSON.stringify(strikeLinesPrimitive._lines.map(l => ({ time: l.time, price: l.price, label: l.label, dashed: !!l.dashed, color: l.color || null, reinforced: !!l.reinforced, result: l.result || null })))");
            var raw = JsonSerializer.Deserialize<string>(json);
            return raw == null ? Array.Empty<StrikeLineMark>() : JsonSerializer.Deserialize<List<StrikeLineMark>>(raw, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
        }
        catch { return Array.Empty<StrikeLineMark>(); }
    }

    // the trade rayitas marked on this chart (for the ToS Imagen window); dropped with their trade
    private readonly List<TradeSpotMark> _tradeSpotMarks = new();
    internal IReadOnlyList<TradeSpotMark> TradeSpotMarks => _tradeSpotMarks.ToList();
    private void KeepSpotMark(TradeSpotMark mark)
    {
        if (!_tradeSpotMarks.Any(m => m.Price == mark.Price && m.IsClose == mark.IsClose && Math.Abs(m.ChartSeconds - mark.ChartSeconds) < 900))
            _tradeSpotMarks.Add(mark);
    }


    // Fired when a trade open/close rayita is marked on this chart (price, chart seconds, isClose) — the
    // candle-detail window listens to put the same rayita on its 1-minute candle.
    internal event Action<decimal, long, bool>? OnEntrySpotMarked;

    // Redraws the white entry-spot line for every trade still open on THIS symbol (per
    // OpenTradesStore, which already survives across day boundaries and app restarts — see
    // Form1.RestoreOpenTrades/CloseExpiredTradesAsync) — called once after history loads, so a
    // trade opened yesterday for tomorrow's expiration (Fase 3, the "Próxima" tab) still shows its
    // ORIGINAL entry line today, alongside today's own if a new one was opened, per explicit
    // request ("para que se vean ambas si cierra al otro dia").
    private async Task ReplayPersistedEntryMarkersAsync()
    {
        if (_mode != ChartPanelMode.Fifteen_RTH && _mode != ChartPanelMode.Fifteen_Full) return;
        var openTrades = OpenTradesStore.Load().Where(t => t.Symbol == _symbol && t.EntrySpotPrice > 0m
            && !DeletedEntryMarkersStore.IsDeleted(_symbol, t.EntrySpotPrice, DateOnly.FromDateTime(t.EntryTime)));
        foreach (var trade in openTrades)
            await MarkEntrySpotAsync(trade.EntrySpotPrice, trade.EntryTime, trade.EntrySpotColor,
                isCall: string.Equals(trade.OptionType, "CALL", StringComparison.OrdinalIgnoreCase), pairId: trade.EntryTime.Ticks.ToString(),
                strike: decimal.TryParse(trade.StrikePrice, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var replayStrike) ? replayStrike : null);
    }

    // Re-evaluated on every live tick (all 3 panels) — purely visual, flips the ATH line green
    // while the live price is currently trading above it, gold otherwise. Independent of whether
    // today's high actually gets persisted as a new ATH (that only happens once, at the close).
    private async Task MarkAllTimeHighBrokenAsync(bool show)
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"updateAllTimeHighBroken({(show ? "true" : "false")});");
    }

    // The ATH line only clutters the chart when price is nowhere near it — shown automatically
    // (independent of the toolbar checkbox, which stays a master on/off) only while the live
    // price is within AthProximityThreshold dollars of the stored ATH value, per explicit request.
    private const decimal AthProximityThreshold = 5m;

    private async Task MarkAllTimeHighNearAsync(bool near)
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"updateAllTimeHighNear({(near ? "true" : "false")});");
    }

    // "ΔS=value" label at trade close — anchored at the trade's strike (same price as its green
    // "Stk=xxx" line), drawn just below it. See markDeltaS in chart.html for the exact rationale.
    public async Task MarkDeltaSAsync(decimal entrySpot, decimal closeSpot, decimal strike)
    {
        if (_webView.CoreWebView2 == null) return;
        var entryStr  = entrySpot.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var closeStr  = closeSpot.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var strikeStr = strike.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _webView.CoreWebView2.ExecuteScriptAsync($"markDeltaS({entryStr}, {closeStr}, {strikeStr});");
    }

    // Dashed Piso/Techo reference line (15m RTH / RTH+Overnight panels) — called by MultiChartForm
    // when the 1h panel's OnPisoTechoLevelReadyEvent/OnPisoTechoLevelRemovedEvent fire. See
    // markPisoTechoRefLine/removePisoTechoRefLine in chart.html for the rendering.
    public async Task MarkPisoTechoRefLineAsync(int period, decimal price, long sessionStartFakeEpoch, long sessionEndFakeEpoch)
    {
        // Temporary diagnostic — chasing a report where this silently never reaches chart.html on
        // ONE panel (confirmed via pisoTechoRefLineAttached staying false in DevTools) while the
        // sibling panel, called from the exact same C# call site, works fine. Safe to remove once
        // the cause is confirmed and fixed.
        if (_webView.CoreWebView2 == null)
        {
            DebugLog($"MarkPisoTechoRefLineAsync SKIPPED (CoreWebView2 null): symbol={_symbol} mode={_mode} period={period}");
            return;
        }
        try
        {
            var priceStr = price.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await _webView.CoreWebView2.ExecuteScriptAsync($"markPisoTechoRefLine({period}, {priceStr}, {sessionStartFakeEpoch}, {sessionEndFakeEpoch});");
            DebugLog($"MarkPisoTechoRefLineAsync OK: symbol={_symbol} mode={_mode} period={period} price={priceStr}");
        }
        catch (Exception ex)
        {
            DebugLog($"MarkPisoTechoRefLineAsync THREW: symbol={_symbol} mode={_mode} period={period} ex={ex}");
        }
    }

    public async Task RemovePisoTechoRefLineAsync(int period)
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"removePisoTechoRefLine({period});");
    }

    // Toggles the 1h panel's vertical arrow tools on/off. While on, every click places a
    // fixed-length vertical arrow with its tip at the clicked point — green points up, red points
    // down. Selectable by clicking the shaft and removable with Delete, same as the gray Rect
    // tool.
    public async Task<bool> ToggleFlechaVerdeModeAsync()
    {
        if (_webView.CoreWebView2 == null) return false;
        var result = await _webView.CoreWebView2.ExecuteScriptAsync("toggleGreenArrow();");
        return result == "true";
    }

    public async Task<bool> ToggleFlechaRojaModeAsync()
    {
        if (_webView.CoreWebView2 == null) return false;
        var result = await _webView.CoreWebView2.ExecuteScriptAsync("toggleRedArrow();");
        return result == "true";
    }

    // Fires (up) when a click while green/red arrow mode is armed actually places an arrow —
    // chart.html auto-disarms itself at that point (single-shot per press), so MultiChartForm
    // listens for this to reset the corresponding button's color back to normal.
    public event Action<bool>? OnArrowPlacedEvent;

    // Fires when the 2-click diagonal "Arrow" tool (ArrowButton) completes a draw — unlike the
    // vertical arrows above, this tool stays armed for drawing several in a row, so
    // TwoPanelChartsControl uses this to (re)start a 15s auto-disarm timer instead of resetting
    // the button immediately, per explicit request.
    public event Action? OnDiagonalArrowPlacedEvent;

    // Clears every DZ/SZ pair, rectangle, T-Line, H-Line, Arrow and Piso/Techo label drawn on
    // this panel, and turns all drawing modes off. Also wipes the persisted T-Line/vertical-arrow
    // files for this symbol (1h panel only) — a real "clear" should clear what's saved too.
    public async Task ClearDrawingsAsync()
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync("clearDrawings();");
        if (_mode == ChartPanelMode.Hourly15 || _mode == ChartPanelMode.Fifteen_RTH)
        {
            TLineStore.Clear(_symbol, TLineModeTag);
            _tLineSignalFiredFor.Clear();
            _ = _webView.CoreWebView2?.ExecuteScriptAsync("setTLineHint('');");
        }
        if (_mode == ChartPanelMode.Hourly15)
        {
            VerticalArrowStore.Clear(_symbol);
            RectGrisStore.Clear(_symbol);
        }
        if (_mode == ChartPanelMode.Fifteen_Full)
        {
            _dzSzPendingPrices.Clear();
            _demandZones.Clear();
            _supplyZones.Clear();
        }
    }

    // "1h" for the Hourly15 panel, "RTH" for the 15m RTH panel — T-Lines are only drawable on
    // these 2 (panel 3 lost its T-Line tool entirely, per explicit request), each with its own
    // TLineStore file so they're fully independent instead of sharing one.
    private string TLineModeTag => _mode == ChartPanelMode.Hourly15 ? "1h" : "RTH";

    // Same "Hora"/"15Min" convention EvaluateTLineSignal's own logPeriod and the Telegram-push
    // timeframe param use — CtRecordStore records need to match up with EvaluateTLineSignal's own
    // Resolve call, so this stays a single shared source instead of 3 separate inline ternaries.
    private string CtTimeframeLabel => _mode == ChartPanelMode.Hourly15 ? "Hora" : "15Min";

    // Today's 9:30 AM ET (RTH session open), as the same "ET digits disguised as UTC" fake epoch
    // every other reference line's anchor uses — see PreMarketLinePrimitive in chart.html, which
    // needs a FIXED anchor instead of "whatever candle is currently last" to stop the blue
    // pre-market price line from drifting rightward through the RTH session.
    private long GetTodaySessionOpenFakeEpoch()
    {
        var todayEastern = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone).Date;
        var sessionOpenEastern = todayEastern.AddHours(9).AddMinutes(30);
        var sessionOpenUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(sessionOpenEastern, DateTimeKind.Unspecified), EasternZone);
        return FakeUtcEpochSeconds(sessionOpenUtc);
    }

    // Sets the "Potencial CT al Alza/Baja" hint right after a T-Line finishes drawing — direction
    // comes from the slope of the line over TIME, whichever end was clicked first (technical-analysis
    // convention: a descending line acts as resistance, so breaking it is a bullish signal; an ascending
    // line acts as support, so breaking it is bearish):
    //   earlier point ABOVE the later one → descending → "al Alza"
    //   earlier point BELOW the later one → ascending  → "a la Baja"
    private void UpdateTLineHint(long t1, decimal p1, long t2, decimal p2)
    {
        // Read the line left to right in TIME, whichever end was clicked first: from the earlier point to the later one,
        // descending = resistance = "al Alza"; ascending = support = "a la Baja". (It used to compare the click order, so a line
        // drawn right to left got the opposite text.) Same time on both points: fall back to the click order.
        var (leftPrice, rightPrice) = t1 <= t2 ? (p1, p2) : (p2, p1);
        var text = leftPrice > rightPrice ? "Potencial CT al Alza" : "Potencial CT a la Baja";
        _ = _webView.CoreWebView2?.ExecuteScriptAsync($"setTLineHint({JsonSerializer.Serialize(text)});");
    }

    // Reloads this panel's own saved T-Lines (TLineModeTag-scoped) on chart open — shared by
    // Hourly15 and Fifteen_RTH, each fully independent from the other now.
    // "DailyHora" (for the 1h panel) / "Daily15Min" (for the RTH panel) — T-Lines drawn on
    // DailyChartForm's corresponding tab. Merged in here (not just relayed live via
    // MultiChartForm.AttachDailyMirroring) so this panel picks them up correctly regardless of
    // which window — this live chart or the standalone Daily one — happened to open first; relying
    // purely on the live-relay path raced against this very load (WebView2 init timing isn't
    // deterministic enough to guarantee AttachDailyMirroring's backfill runs before this executes).
    private string DailyTLineTag => _mode == ChartPanelMode.Hourly15 ? "DailyHora" : "Daily15Min";

    private async Task LoadSavedTLinesAsync()
    {
        // Panel 2 (the "RTH" store) only: a T-Line lives the day it was drawn and the next trading day (see TLineStore.IsExpired) —
        // the expired ones leave the file now, and the ones that still sit in the Daily 15Min store are not copied back.
        var expiring = TLineModeTag == "RTH";
        if (expiring) TLineStore.RemoveExpired(_symbol, TLineModeTag);
        var today = TLineStore.TodayEastern();
        var savedLines = TLineStore.Load(_symbol, TLineModeTag);
        var dailyLines = TLineStore.LoadWithCreated(_symbol, DailyTLineTag);
        foreach (var dl in dailyLines)
        {
            var line = (dl.T1, dl.P1, dl.T2, dl.P2);
            if (savedLines.Contains(line)) continue;
            if (expiring && TLineStore.IsExpired(dl.Created, dl.T2, today)) continue;
            TLineStore.Append(_symbol, TLineModeTag, line.T1, line.P1, line.T2, line.P2, dl.Created);
            savedLines.Add(line);
        }
        if (savedLines.Count == 0) return;

        var linesJson = JsonSerializer.Serialize(savedLines.Select(l => new { t1 = l.T1, p1 = l.P1, t2 = l.T2, p2 = l.P2 }));
        await _webView.CoreWebView2!.ExecuteScriptAsync($"loadTLines({linesJson});");
        UpdateTLineHint(savedLines[^1].T1, savedLines[^1].P1, savedLines[^1].T2, savedLines[^1].P2);
    }

    // Receives T-Line and vertical-arrow events from the 1h panel (window.chrome.webview.
    // postMessage from chart.html) and keeps TLineStore/VerticalArrowStore in sync with whatever
    // is actually on screen: a new one drawn gets appended, one deleted via the Delete key gets
    // removed, and a dragged arrow gets its stored position updated.
    private void CoreWebView2_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;

            switch (type)
            {
                case "tline":
                case "tline_delete":
                {
                    var t1 = root.GetProperty("t1").GetInt64();
                    var p1 = root.GetProperty("p1").GetDecimal();
                    var t2 = root.GetProperty("t2").GetInt64();
                    var p2 = root.GetProperty("p2").GetDecimal();
                    if (type == "tline")
                    {
                        // Multiple T-Lines per panel are allowed now — each evaluated
                        // independently by EvaluateTLineSignal (see _tLineSignalFiredFor).
                        TLineStore.Append(_symbol, TLineModeTag, t1, p1, t2, p2);
                        UpdateTLineHint(t1, p1, t2, p2);
                        // "Pendiente" CT record the moment the line is drawn — per explicit
                        // request, this is what proves the analysis was actually armed, separate
                        // from whether it later breaks or not (see EvaluateTLineSignal's own
                        // CtRecordStore.Resolve call, which updates THIS same record in place).
                        CtRecordStore.Add(_symbol, CtTimeframeLabel, t1, p1, t2, p2, DateTime.Now);
                    }
                    else
                    {
                        TLineStore.Remove(_symbol, TLineModeTag, t1, p1, t2, p2);
                        // Drawing only mirrors one-way (Daily -> live, see AddMirroredTLineAsync's
                        // own comment), but deletion needs to go both ways: LoadSavedTLinesAsync
                        // re-syncs anything present in DailyTLineTag but missing from TLineModeTag
                        // on every chart open — without also removing it here, a line deleted on
                        // the live chart would just reappear the next time this chart reopens
                        // (confirmed live — reported as "elimino una T-Line y me vuelve a aparecer
                        // el próximo día").
                        TLineStore.Remove(_symbol, DailyTLineTag, t1, p1, t2, p2);
                        _tLineSignalFiredFor.Remove((t1, p1, t2, p2));
                        _ = _webView.CoreWebView2?.ExecuteScriptAsync("setTLineHint('');");
                        // Deleted before it ever resolved — marked, not removed, so the CT log
                        // still shows the analysis was armed (per explicit request). No-op if it
                        // already resolved (Resolve already moved it off "Pendiente").
                        CtRecordStore.MarkDeletedUnresolved(_symbol, CtTimeframeLabel, t1, p1, t2, p2);
                    }
                    break;
                }
                case "bluerect_delete":
                case "colorrect_delete":
                {
                    // A rect mirrored from the Daily "Hora" tab, deleted here (Delete key) — remove it
                    // from the shared RectStore entry too so it doesn't reappear on next open.
                    if (_mode != ChartPanelMode.Hourly15) break;
                    var rt1 = root.GetProperty("t1").GetInt64();
                    var rp1 = root.GetProperty("p1").GetDecimal();
                    var rt2 = root.GetProperty("t2").GetInt64();
                    var rp2 = root.GetProperty("p2").GetDecimal();
                    RectStore.Remove(_symbol, type == "bluerect_delete" ? HoraRectTag : HoraColorRectTag, rt1, rp1, rt2, rp2);
                    break;
                }
                case "trade_marks_delete":
                {
                    string? tmPair = root.TryGetProperty("pairId", out var tmp) && tmp.ValueKind == JsonValueKind.String ? tmp.GetString() : null;
                    decimal? tmStrike = root.TryGetProperty("strike", out var tms) && tms.ValueKind == JsonValueKind.Number ? tms.GetDecimal() : null;
                    if (tmPair != null) _tradeSpotMarks.RemoveAll(m => m.PairId == tmPair);
                    OnTradeMarksDeletedEvent?.Invoke(tmPair, tmStrike);
                    break;
                }
                case "bbvol":
                {
                    // An arrow of "Saliendo de Bollinger con Volatilidad" fired on the forming candle: kept so it comes back after a reload.
                    if (_symbol != null && root.TryGetProperty("time", out var bbTime) && bbTime.TryGetInt64(out var bbT) && root.TryGetProperty("dir", out var bbDir))
                        BbVolSignalStore.Append(_symbol, bbT, bbDir.GetString() ?? "up", "arrow", root.TryGetProperty("ts", out var bbTs) && bbTs.TryGetInt64(out var bbTsV) ? bbTsV : null);
                    break;
                }
                case "bbvoldot":
                {
                    // The movement broke (30% retrace from the extreme back to the band): the gray dot, kept the same way.
                    if (_symbol != null && root.TryGetProperty("time", out var bdTime) && bdTime.TryGetInt64(out var bdT) && root.TryGetProperty("dir", out var bdDir))
                        BbVolSignalStore.Append(_symbol, bdT, bdDir.GetString() ?? "up", "dot", root.TryGetProperty("ts", out var bdTs) && bdTs.TryGetInt64(out var bdTsV) ? bdTsV : null);
                    break;
                }
                case "entryspot_delete":
                {
                    // A trade's open/close spot rayita deleted from the chart (Delete key). Close
                    // lines were never persisted; an OPEN line is replayed from OpenTradesStore on
                    // every chart load, so remember the deletion (symbol + price + day) to skip it there.
                    var espIsClose = root.TryGetProperty("isClose", out var esc) && esc.ValueKind == JsonValueKind.True;
                    if (root.TryGetProperty("price", out var espP) && espP.ValueKind == JsonValueKind.Number)
                        _tradeSpotMarks.RemoveAll(m => m.Price == espP.GetDecimal() && m.IsClose == espIsClose);
                    if (espIsClose) break;
                    var espPrice = root.GetProperty("price").GetDecimal();
                    var espDay = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(root.GetProperty("time").GetInt64()).UtcDateTime);
                    DeletedEntryMarkersStore.Add(_symbol, espPrice, espDay);
                    break;
                }
                case "circle_delete":
                {
                    // A circle mirrored from the Daily "Hora" tab, deleted here — drop it from the store too.
                    if (_mode != ChartPanelMode.Hourly15) break;
                    RectStore.Remove(_symbol, HoraCircleTag, root.GetProperty("t1").GetInt64(), root.GetProperty("p1").GetDecimal(),
                        root.GetProperty("t2").GetInt64(), root.GetProperty("p2").GetDecimal());
                    break;
                }
                case "tline_placed":
                {
                    // Single-shot: chart.html auto-disarms itself the moment a T-Line's 2nd click
                    // completes it — this just tells C# so the corresponding button's color
                    // resets (see MultiChartForm's btnTLine/btnRthTLine wiring).
                    OnTLinePlacedEvent?.Invoke();
                    break;
                }
                case "rect_placed":
                {
                    // Single-shot: chart.html auto-disarms itself the moment a rectangle's 2nd
                    // click completes it — this just tells C# so the "Rect" button's color resets
                    // (see MultiChartForm's btnRect wiring).
                    OnRectPlacedEvent?.Invoke();
                    break;
                }
                case "rectgris_placed":
                {
                    // Single-shot counterpart for the gray rect tool — see OnRectGrisPlacedEvent.
                    OnRectGrisPlacedEvent?.Invoke();
                    break;
                }
                case "text_placed":
                {
                    // Single-shot: chart.html auto-disarms itself the moment one label is placed
                    // (see the click handler's textArmed block) — this just tells C# so the
                    // "Text" button's color resets on all 3 panels, since arming it in the first
                    // place armed all 3 at once (see MultiChartForm's btnText.Click).
                    OnTextPlacedEvent?.Invoke();
                    break;
                }
                case "rect_add":
                case "rect_delete":
                {
                    var rt1 = root.GetProperty("t1").GetInt64();
                    var rp1 = root.GetProperty("p1").GetDecimal();
                    var rt2 = root.GetProperty("t2").GetInt64();
                    var rp2 = root.GetProperty("p2").GetDecimal();
                    if (type == "rect_add")
                        RectGrisStore.Append(_symbol, rt1, rp1, rt2, rp2);
                    else
                        RectGrisStore.Remove(_symbol, rt1, rp1, rt2, rp2);
                    break;
                }
                case "arrow_add":
                case "arrow_delete":
                {
                    var time = root.GetProperty("time").GetInt64();
                    var price = root.GetProperty("price").GetDecimal();
                    var up = root.GetProperty("up").GetBoolean();
                    if (type == "arrow_add") VerticalArrowStore.Append(_symbol, time, price, up);
                    else VerticalArrowStore.Remove(_symbol, time, price, up);
                    break;
                }
                case "arrow_placed":
                {
                    // Single-shot: chart.html auto-disarms itself the moment one arrow is placed
                    // (see the click handler's greenArrowArmed/redArrowArmed block) — this just
                    // tells C# so the corresponding button's color resets (see MultiChartForm's
                    // btnFlechaVerde/btnFlechaRoja wiring).
                    var up = root.GetProperty("up").GetBoolean();
                    OnArrowPlacedEvent?.Invoke(up);
                    break;
                }
                case "bbvol_arrow_placed":
                {
                    OnBbVolArrowPlacedEvent?.Invoke(); // the single-shot tool disarmed itself: the button's color resets
                    break;
                }
                case "diagonal_arrow_placed":
                {
                    // The 2-click diagonal "Arrow" tool (ArrowButton/ToggleArrowModeAsync) — unlike
                    // the single-click vertical arrows above, this one stays armed across multiple
                    // draws, so TwoPanelChartsControl uses this to (re)start its 15s auto-disarm
                    // timer instead of resetting the button immediately.
                    OnDiagonalArrowPlacedEvent?.Invoke();

                    var p1 = root.GetProperty("p1").GetDecimal();
                    var p2 = root.GetProperty("p2").GetDecimal();
                    var arrowRed = root.GetProperty("red").GetBoolean();
                    HandleDiagonalArrowPlaced(p1, p2, arrowRed);
                    break;
                }
                case "salto_effect_state":
                {
                    var active = root.TryGetProperty("active", out var sa) && sa.ValueKind == JsonValueKind.True;
                    var erased = root.TryGetProperty("erased", out var se) && se.ValueKind == JsonValueKind.True;
                    decimal? openP = root.TryGetProperty("open", out var so) && so.ValueKind == JsonValueKind.Number ? so.GetDecimal() : null;
                    decimal? closeP = root.TryGetProperty("close", out var sc) && sc.ValueKind == JsonValueKind.Number ? sc.GetDecimal() : null;
                    OnSaltoEffectStateChanged?.Invoke(active, erased, openP, closeP);
                    break;
                }
                case "salto_setup":
                {
                    OnSaltoSetupChanged?.Invoke(ParseSaltoCrossUp(root), ParseSaltoDays(root));
                    break;
                }
                case "open_revisit_deleted":
                    _openRevisit?.AllowOppositeAfterDelete(); // the user removed the line: report a cross the other way
                    break;
                case "askbid_candle":
                {
                    if (root.TryGetProperty("time", out var abTime) && abTime.TryGetInt64(out var abSeconds) && root.TryGetProperty("up", out var abUp))
                        OnAskBidCandlePicked?.Invoke(CandleAggregation.FifteenMinRthBucketStartUtc(UtcFromFakeEpochSeconds(abSeconds)), abUp.GetBoolean());
                    break;
                }
                case "candle_detail":
                {
                    if (root.TryGetProperty("time", out var cdTime) && cdTime.TryGetInt64(out var cdSeconds))
                        OnCandleDetailRequested?.Invoke(CandleAggregation.FifteenMinRthBucketStartUtc(UtcFromFakeEpochSeconds(cdSeconds)),
                            ReadNullableDouble(root, "priceMin"), ReadNullableDouble(root, "priceMax"), ReadNullableDouble(root, "barSpacing"),
                            root.TryGetProperty("lines", out var cdLines) && cdLines.ValueKind == JsonValueKind.Array ? cdLines.GetRawText() : null);
                    break;
                }
                case "trend_state":
                {
                    var shortDir = root.TryGetProperty("shortDir", out var sd) && sd.ValueKind == JsonValueKind.String ? sd.GetString() : null;
                    var longDir = root.TryGetProperty("longDir", out var ld) && ld.ValueKind == JsonValueKind.String ? ld.GetString() : null;
                    var segs = TrendLogSegments(shortDir, longDir);
                    if (segs == null)
                    {
                        _trendHost.Visible = false;
                    }
                    else
                    {
                        _autoLong = segs[0]; _autoShort = segs[2];
                        ApplyTrendLabels(); // the calculated words, unless the user struck them out / set "Lateral" today
                        _trendHost.Visible = true;
                    }
                    OnTrendStateChanged?.Invoke(shortDir, longDir);
                    break;
                }
                case "diagonal_arrow_deleted":
                {
                    HandleDiagonalArrowDeleted(root.GetProperty("red").GetBoolean());
                    break;
                }
                case "arrow_move":
                {
                    var oldTime = root.GetProperty("oldTime").GetInt64();
                    var oldPrice = root.GetProperty("oldPrice").GetDecimal();
                    var up = root.GetProperty("up").GetBoolean();
                    var newTime = root.GetProperty("newTime").GetInt64();
                    var newPrice = root.GetProperty("newPrice").GetDecimal();
                    VerticalArrowStore.Move(_symbol, oldTime, oldPrice, up, newTime, newPrice);
                    break;
                }
                case "dzsz":
                {
                    OnZoneLineDrawnEvent?.Invoke(); // the Charts tab restarts its 15 s auto-disarm countdown
                    var dzPrice = root.GetProperty("price").GetDecimal();
                    _dzSzPendingPrices.Add(dzPrice);
                    if (_dzSzPendingPrices.Count == 2)
                    {
                        var (demandPrice, supplyPrice) = (_dzSzPendingPrices[0], _dzSzPendingPrices[1]);
                        _dzSzPendingPrices.Clear();
                        if (demandPrice > supplyPrice) // 1st line (green) above 2nd (red) -> Demand Zone
                            _demandZones.Add(new DemandZoneState { Proximal = demandPrice, Distal = supplyPrice });
                        else if (demandPrice < supplyPrice) // 1st line (green) below 2nd (red) -> Supply Zone
                            _supplyZones.Add(new SupplyZoneState { Proximal = demandPrice, Distal = supplyPrice });
                    }
                    break;
                }
                case "strike_delete":
                {
                    // Deleted on THIS panel already (chart.html removes it locally before posting
                    // this) — fire the event so MultiChartForm can remove the matching line from
                    // the other 2 panels too (markStrike draws the same Stk line on all 3 at once).
                    var strikePrice = root.GetProperty("price").GetDecimal();
                    OnStrikeDeletedEvent?.Invoke(strikePrice);
                    break;
                }
                case "hline_delete":
                {
                    // Deleted on THIS panel already — fire the event so MultiChartForm can remove
                    // the matching line (by price) from the other 2 panels too.
                    var hLinePrice = root.GetProperty("price").GetDecimal();
                    OnHLineDeletedEvent?.Invoke(hLinePrice);
                    break;
                }
                case "hline_add":
                {
                    // Drawn on THIS panel already — fire the event so MultiChartForm can mirror it
                    // onto the other 2 panels (see AddMirroredHLineAsync).
                    var hAddTime  = root.GetProperty("time").GetInt64();
                    var hAddPrice = root.GetProperty("price").GetDecimal();
                    OnHLineDrawnEvent?.Invoke(hAddTime, hAddPrice);
                    break;
                }
                case "pline_add":
                {
                    // No mirroring (panel 2 only) — just arm the cross-detection in
                    // UpdateLivePriceFromExternalSource. No persistence, per explicit request.
                    var pAddPrice     = root.GetProperty("price").GetDecimal();
                    var pAddDirection = root.GetProperty("direction").GetString() ?? "above";
                    PLines.Add(pAddPrice, pAddDirection);
                    break;
                }
                case "pline_delete":
                {
                    // Cancels the pending alert — no mirroring to clean up (panel 2 only).
                    var pDelPrice = root.GetProperty("price").GetDecimal();
                    PLines.Remove(pDelPrice);
                    break;
                }
                case "pline_placed":
                {
                    // Single-shot tool auto-disarmed itself in chart.html — reset the toolbar
                    // button's color.
                    OnPLinePlacedEvent?.Invoke();
                    break;
                }
                // "smawatch_delete" removed — this panel no longer loads the 👁 marker (see
                // SetSmaCrossWatchAsync), so chart.html never has one to click-delete here anymore.
            }
        }
        catch
        {
            // Malformed/unexpected message from the page — ignore, not fatal.
        }
    }

    // Toggles this panel's candle interval between 15m and 5m — only meaningful for Fifteen_Full
    // (the only mode MultiChartForm wires this up for). Re-aggregates the cached 1-minute history
    // (no re-fetch from Schwab needed) at the new interval and reloads the chart + re-seeds the
    // live bucket aggregator. Returns true if now showing 5m candles.
    public async Task<bool> ToggleIntervalAsync()
    {
        _intervalMinutes = _intervalMinutes == 5 ? 15 : 5;
        _header.Text = $"{_symbol} — {_intervalMinutes}m RTH+Overnight";

        if (_webView.CoreWebView2 != null && _rawHistory.Count > 0)
        {
            var aggregated = CandleAggregation.AggregateToInterval(_rawHistory, _intervalMinutes, _rthOnly);
            if (aggregated.Count > 0)
            {
                await RunScriptAsync("loadHistory", aggregated);
                var last = aggregated[^1];
                _liveAnchor      = CandleAggregation.BucketAnchor(new[] { last }, _rthOnly);
                _liveBucketIndex = CandleAggregation.BucketIndex(last.Time, _liveAnchor, _intervalMinutes);
                _liveBucket      = last;
            }
        }

        return _intervalMinutes == 5;
    }

    // Captures this panel's chart as a PNG (via WebView2's native preview capture — pixel-exact,
    // doesn't depend on the window being visible/on top, unlike a screen-coordinate capture) and
    // pushes it to the configured Telegram channel.
    private async Task<(bool Ok, string Detail)> SendChartToTelegramAsync(string caption)
    {
        // Per-ticker "send events to Telegram" toggle (Form1's ticker-selection checkbox) — skip
        // silently, not a failure, so it doesn't spam OnTelegramPushFailedEvent/crossLog.
        if (!Form1.IsTelegramEnabledFor(_symbol))
            return (true, "Telegram events disabled for this ticker.");

        if (_webView.CoreWebView2 == null)
        {
            OnTelegramPushFailedEvent?.Invoke("Chart not loaded yet.");
            return (false, "Chart not loaded yet.");
        }

        try
        {
            var folder = @"C:\OptionsTraderPush";
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"{_symbol}_{ModeLabel(_mode)}_{DateTime.Now:yyyyMMdd_HHmmss}.png".Replace(' ', '_'));

            using (var stream = File.Create(path))
            {
                await _webView.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
            }

            var (botToken, chatId) = TelegramSettingsStore.Load();
            var (ok, detail, messageId) = await TelegramNotifier.SendPhotoAsync(botToken, chatId, path, $"{_symbol} — {caption}");
            if (ok && messageId.HasValue)
                TelegramPushStore.Append(new TelegramPush(messageId.Value, chatId, _symbol, "CrossSMA", DateTime.Now));
            if (ok)
                EventLogMarkdownWriter.AppendEvent(_symbol, caption, path);
            else
                OnTelegramPushFailedEvent?.Invoke(detail);
            return (ok, detail);
        }
        catch (Exception ex)
        {
            OnTelegramPushFailedEvent?.Invoke(ex.Message);
            return (false, ex.Message);
        }
    }

    // How much closer than the bounce-back move price has to get to the SMA to still count as a
    // "no-touch" bounce (case 2 below) — 30%: distance-to-SMA must be under 30% of the rejection
    // move for it to count as "went looking for the SMA and got rejected near it".
    private const decimal BounceProximityRatio = 0.30m;

    // Daily-candle bounce off the daily SMA20 — evaluated once per app run, right after the 1h
    // panel's history loads (only if this window is open at all; if it's closed, this never
    // runs). Checks the last already-CLOSED daily bar (yesterday — today's bar, if present in
    // `hourly`, is still forming and is excluded) against the daily SMA20, using the exact same
    // case-1/case-2 bounce formula used elsewhere (BounceProximityRatio), just on daily bars
    // instead of 1h ones, and with no Cruce detection at all — only Rebote.
    private void EvaluateDailyBounce(List<CandleData> hourly)
    {
        var daily = CandleAggregation.AggregateToDaily(hourly);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone));
        daily = daily.Where(d => d.Date < today).ToList(); // drop today's still-forming bar, if any

        const int period = TLineSmaPeriod; // 20 — reused, same "SMA20" concept as T-Line signal
        if (daily.Count < period + 1) return; // need the bounce day itself + period prior closes

        var bars = daily.Select(d => d.Candle).ToList();
        var idx = bars.Count - 1; // yesterday — the last closed daily bar
        var justClosed = bars[idx];

        decimal sum = 0;
        for (int i = idx - period + 1; i <= idx; i++) sum += bars[i].Close;
        var sma20 = sum / period;

        var isGreen = justClosed.Close > justClosed.Open;
        var isRed   = justClosed.Close < justClosed.Open;

        // Approaching from below (Open < SMA20), rejected back down — case 1 (wick crossed but
        // close rejected) or case 2 (wick fell short, but came within 30% of the rejection move).
        var bouncedDown = justClosed.Open < sma20 && isRed &&
            (justClosed.High > sma20
                ? justClosed.Close < sma20
                : (sma20 - justClosed.High) < BounceProximityRatio * (justClosed.High - justClosed.Close));

        // Mirrored: approaching from above (Open > SMA20), rejected back up.
        var bouncedUp = justClosed.Open > sma20 && isGreen &&
            (justClosed.Low < sma20
                ? justClosed.Close > sma20
                : (justClosed.Low - sma20) < BounceProximityRatio * (justClosed.Close - justClosed.Low));

        if (!bouncedDown && !bouncedUp) return;

        var direction = bouncedUp ? "al alza" : "a la baja";
        var description = $"Rebote {direction} en Diario";
        OnDailyBounceEvent?.Invoke(description);
        var hintText = $"Análisis Diario: {description}";
        _ = _webView.CoreWebView2?.ExecuteScriptAsync($"setDailyBounceHint({JsonSerializer.Serialize(hintText)});");

        var eventDirection = bouncedUp ? "Alza" : "Baja";
        EventLogStore.Append(_symbol, "Diario", "DailyBounce", eventDirection, description, justClosed.Close, $"SMA20={sma20:F2}");
    }

    private const int TLineSmaPeriod = 20;

    // T-Line + SMA20 breakout: fires once per T-Line (see _tLineSignalFiredFor) when a just-closed
    // candle crosses BOTH that T-Line and this panel's own SMA20 in the same direction and closes
    // past both — either direction counts, mirrored:
    //   Al alza:  opened BELOW the T-Line, High got above BOTH T-Line and SMA20 during the
    //             candle (approximated with High since only OHLC is available), closed above both.
    //   A la baja: opened ABOVE the T-Line, Low got below BOTH during the candle, closed below both.
    // Automatic — every T-Line on this panel (Hourly15 or Fifteen_RTH, evaluated fully
    // independently of the other panel) gets checked, no arm/disarm toggle (unlike Cross-SMA).
    private void EvaluateTLineSignal(CandleData justClosed)
    {
        var lines = TLineStore.Load(_symbol, TLineModeTag);
        if (lines.Count == 0) return;

        if (_closedCandles.Count < TLineSmaPeriod) return; // not enough history for SMA20 yet
        var sma20 = Sma(TLineSmaPeriod, _closedCandles.Count - 1);
        if (sma20 == null) return;

        var candleTimeSec = new DateTimeOffset(DateTime.SpecifyKind(justClosed.Time, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var timeframeLabel = _mode == ChartPanelMode.Hourly15 ? "Hora" : "15Min RTH";
        var logPeriod = _mode == ChartPanelMode.Hourly15 ? "Hora" : "15Min";

        // Every T-Line on this panel is evaluated independently — each fires its own signal at
        // most once (see _tLineSignalFiredFor), so 2+ lines can each break out on their own.
        foreach (var line in lines)
        {
            if (_tLineSignalFiredFor.Contains(line)) continue;

            var (t1, p1, t2, p2) = line;
            var tLineValue = TLineValueAt(t1, p1, t2, p2, candleTimeSec);

            var upBreakout = justClosed.Open < tLineValue
                && justClosed.High > tLineValue && justClosed.High > sma20.Value
                && justClosed.Close > tLineValue && justClosed.Close > sma20.Value;

            var downBreakout = justClosed.Open > tLineValue
                && justClosed.Low < tLineValue && justClosed.Low < sma20.Value
                && justClosed.Close < tLineValue && justClosed.Close < sma20.Value;

            if (!upBreakout && !downBreakout) continue;

            _tLineSignalFiredFor.Add(line);
            var direction = upBreakout ? "al alza" : "a la baja";
            var caption = $"CT {direction} en {timeframeLabel} — cierre {justClosed.Close:F2} (T-Line {tLineValue:F2}, SMA{TLineSmaPeriod} {sma20.Value:F2})";
            OnTLineSignalEvent?.Invoke(caption);

            var eventDirection = upBreakout ? "Alza" : "Baja";
            EventLogStore.Append(_symbol, logPeriod, "TLineBreakout", eventDirection, caption, justClosed.Close,
                $"TLine={tLineValue:F2};SMA{TLineSmaPeriod}={sma20.Value:F2}");
            // Updates the SAME "Pendiente" record CtRecordStore.Add created when this T-Line was
            // first drawn — never appends a new row (see ChartPanel's own "tline" message case).
            CtRecordStore.Resolve(_symbol, CtTimeframeLabel, t1, p1, t2, p2, eventDirection, DateTime.Now);
        }
    }

    // Demand Zone rebote (15m RTH+Overnight panel only): evaluated against every tracked demand
    // zone (see the "dzsz" case in CoreWebView2_WebMessageReceived) on every just-closed 15m
    // candle, independent of whichever other zones are also being tracked.
    //   Entrada: the candle's Low reaches the zone (<= Proximal) — marks it Entered. Same
    //     case-1/case-2 proximity idea used elsewhere (BounceProximityRatio): a candle whose Low
    //     falls SHORT of Proximal, but within BounceProximityRatio of the rejection move's size
    //     (Close - Low), still counts as touching it — "got close enough, rejected before
    //     actually reaching the line". Fires as an immediate confirmed rebote (Close > Proximal
    //     is guaranteed there, and Distal was never at risk).
    //   Rota (invalidated forever): the candle's Low breaches the Distal line (< Distal) at any
    //     point while/after entering — no rebote can fire for this zone again.
    //   Rebote confirmado (fires once): while Entered and not yet Broken, the candle's CLOSE ends
    //     up back outside (above) the Proximal line. Can fire on the very same candle that enters,
    //     if that candle's wick dips into the zone but still closes back above Proximal.
    private void EvaluateDemandZoneRebounds(CandleData justClosed)
    {
        foreach (var zone in _demandZones)
        {
            if (zone.Done) continue;

            if (!zone.Entered)
            {
                var touchedOrClose = justClosed.Low <= zone.Proximal ||
                    (justClosed.Low - zone.Proximal) < BounceProximityRatio * (justClosed.Close - justClosed.Low);
                if (!touchedOrClose) continue; // hasn't reached (or come close to) the zone yet
                zone.Entered = true;
            }

            if (justClosed.Low < zone.Distal)
            {
                zone.Done = true; // broken — no rebote possible for this zone anymore
                continue;
            }

            if (justClosed.Close > zone.Proximal)
            {
                zone.Done = true;
                _autoZonePushArmed = true; // start auto-pushing the combined 3-chart image on every closed candle from here
                var caption = $"Rebote en Zona de Demanda — cierre {justClosed.Close:F2} (Proximal {zone.Proximal:F2}, Distal {zone.Distal:F2})";
                OnDemandZoneReboundEvent?.Invoke(caption);
                // BeginInvoke — this runs from Streamer_OnNewCandle's background (WebSocket) thread,
                // and SendChartToTelegramAsync touches _webView.CoreWebView2 (a UI-thread-only COM
                // property) as its very first line — same threading bug class as
                // EvaluateFirstReboundLabel (see that fix's comment for the full rationale).
                BeginInvoke(async () => await SendChartToTelegramAsync(caption));
                EventLogStore.Append(_symbol, "15Min", "DemandZoneRebound", "Alza", caption, justClosed.Close,
                    $"Proximal={zone.Proximal:F2};Distal={zone.Distal:F2}");
            }
        }
    }

    // Supply Zone rebote — exact mirror of EvaluateDemandZoneRebounds, flipped: the zone sits
    // ABOVE price (Proximal below Distal), approached from below by the candle's High instead of
    // Low, broken if High breaches Distal, and confirmed once Close ends up back BELOW Proximal
    // (bearish rejection instead of bullish).
    private void EvaluateSupplyZoneRebounds(CandleData justClosed)
    {
        foreach (var zone in _supplyZones)
        {
            if (zone.Done) continue;

            if (!zone.Entered)
            {
                var touchedOrClose = justClosed.High >= zone.Proximal ||
                    (zone.Proximal - justClosed.High) < BounceProximityRatio * (justClosed.High - justClosed.Close);
                if (!touchedOrClose) continue;
                zone.Entered = true;
            }

            if (justClosed.High > zone.Distal)
            {
                zone.Done = true; // broken
                continue;
            }

            if (justClosed.Close < zone.Proximal)
            {
                zone.Done = true;
                _autoZonePushArmed = true; // start auto-pushing the combined 3-chart image on every closed candle from here
                var caption = $"Rebote en Zona de Supply — cierre {justClosed.Close:F2} (Proximal {zone.Proximal:F2}, Distal {zone.Distal:F2})";
                OnSupplyZoneReboundEvent?.Invoke(caption);
                // BeginInvoke — same threading bug class as the Demand Zone branch above.
                BeginInvoke(async () => await SendChartToTelegramAsync(caption));
                EventLogStore.Append(_symbol, "15Min", "SupplyZoneRebound", "Baja", caption, justClosed.Close,
                    $"Proximal={zone.Proximal:F2};Distal={zone.Distal:F2}");
            }
        }
    }

    // Piso/Techo auto-analysis (1h panel, once per app instance — see s_pisoTechoAnalyzed).
    // Evaluated independently for the (20,40) and (100,200) SMA pairs, each against the last
    // closed hourly candle (yesterday's close, since this only runs pre-market) and that candle's
    // own Close price. Alignment comes from the PAIR (fast vs slow), but whether each individual
    // SMA still counts as Piso/Techo depends on price vs THAT SMA specifically — not just the
    // fast one — since price can open between the two:
    //   Bearish alignment (SMA_fast < SMA_slow): a given SMA is Techo only if price is still
    //     below IT. Price below both -> both Techo. Price between them -> only the slow one is
    //     still Techo (the fast one has already been broken through -> nothing).
    //   Bullish alignment (SMA_fast > SMA_slow): a given SMA is Piso only if price is still above
    //     IT. Symmetric to the above.
    //   Anything else -> no signal for that SMA. Draws via markPisoTecho, which then tracks each
    // SMA's live position on every repaint (chart.html's smaLastPoint) — no further updates
    // needed from here.
    private async Task EvaluatePisoTechoOnce()
    {
        // Compute once per ET calendar day (not just once per process lifetime — see
        // s_pisoTechoAnalyzedDate's own comment); every later call for the SAME day (chart closed
        // and reopened) just redraws whatever was already decided, without re-analyzing.
        var todayEastern = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone));
        if (!s_pisoTechoAnalyzed || s_pisoTechoAnalyzedDate != todayEastern)
        {
            s_pisoTechoAnalyzed = true;
            s_pisoTechoAnalyzedDate = todayEastern;
            // New day — also let today's actual RTH open re-validate from scratch (see
            // ValidatePisoTechoAgainstOpen's own once-per-day guard) instead of staying permanently
            // skipped because some PRIOR day's open already flipped it.
            s_pisoTechoOpenValidated = false;

            var nowEastern = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone);
            if (nowEastern.TimeOfDay < new TimeSpan(9, 30, 0)) // only meaningful pre-market
            {
                (s_pisoTechoResult20, s_pisoTechoResult40)   = EvaluatePisoTechoPair(20, 40);
                (s_pisoTechoResult100, s_pisoTechoResult200) = EvaluatePisoTechoPair(100, 200);

                ArmPisoTechoWatch(20, s_pisoTechoResult20);
                ArmPisoTechoWatch(40, s_pisoTechoResult40);
                ArmPisoTechoWatch(100, s_pisoTechoResult100);
                ArmPisoTechoWatch(200, s_pisoTechoResult200);

                FirePisoTechoLevelReady(20, s_pisoTechoResult20);
                FirePisoTechoLevelReady(40, s_pisoTechoResult40);
                FirePisoTechoLevelReady(100, s_pisoTechoResult100);
                FirePisoTechoLevelReady(200, s_pisoTechoResult200);

                EvaluateFirstReboundLabel();
            }
        }

        await _webView.CoreWebView2.ExecuteScriptAsync(
            $"markPisoTecho(20, {ToJsStringOrNull(s_pisoTechoResult20)}, 40, {ToJsStringOrNull(s_pisoTechoResult40)});");
        await _webView.CoreWebView2.ExecuteScriptAsync(
            $"markPisoTecho(100, {ToJsStringOrNull(s_pisoTechoResult100)}, 200, {ToJsStringOrNull(s_pisoTechoResult200)});");
    }

    // Returns (fastResult, slowResult) — each independently "Piso", "Techo", or null.
    private (string? FastResult, string? SlowResult) EvaluatePisoTechoPair(int fastPeriod, int slowPeriod)
    {
        var fast = Sma(fastPeriod, _closedCandles.Count - 1);
        var slow = Sma(slowPeriod, _closedCandles.Count - 1);
        if (fast == null || slow == null || fast == slow) return (null, null);

        var price = _closedCandles[^1].Close;
        var bearish = fast < slow;
        return (EvaluateSingleSmaPisoTecho(fast.Value, price, bearish), EvaluateSingleSmaPisoTecho(slow.Value, price, bearish));
    }

    private static string? EvaluateSingleSmaPisoTecho(decimal sma, decimal price, bool bearishAlignment) =>
        bearishAlignment ? (price < sma ? "Techo" : null) : (price > sma ? "Piso" : null);

    // Arms a single SMA period's watch when it came back Piso or Techo — no-op if it didn't
    // (result == null). Each period is independent now (see EvaluatePisoTechoPair) — within the
    // same pair, one period can end up armed while the other isn't.
    private static void ArmPisoTechoWatch(int period, string? result)
    {
        if (result == null) return;
        s_pisoTechoWatches.Add(new PisoTechoWatch { Period = period, WatchingUp = result == "Techo" });
        if (period == 20 && result == "Techo") s_sma20TechoTouched = false;
    }

    // No-op if that period didn't come back Piso/Techo — otherwise fires OnPisoTechoLevelReadyEvent
    // with the SMA's current price, for MultiChartForm to draw the reference line on panels 2/3.
    private void FirePisoTechoLevelReady(int period, string? result)
    {
        if (result == null) return;
        var sma = Sma(period, _closedCandles.Count - 1);
        if (sma == null) return;
        OnPisoTechoLevelReadyEvent?.Invoke(period, sma.Value);
    }

    // Re-fires OnPisoTechoLevelReadyEvent for whichever periods already resolved Piso/Techo —
    // covers the race where EvaluatePisoTechoOnce (triggered by HandleCreated, right when this
    // panel is added to its parent form) finishes and fires the event BEFORE MultiChartForm gets a
    // chance to subscribe to it (subscription happens later in its constructor, after all 3 panels
    // are already added/handle-created). MultiChartForm calls this immediately after subscribing —
    // a safe no-op via FirePisoTechoLevelReady's own null-result guard if nothing resolved yet.
    public void ReplayPisoTechoLevels()
    {
        FirePisoTechoLevelReady(20, s_pisoTechoResult20);
        FirePisoTechoLevelReady(40, s_pisoTechoResult40);
        FirePisoTechoLevelReady(100, s_pisoTechoResult100);
        FirePisoTechoLevelReady(200, s_pisoTechoResult200);
    }

    // Runs once at market open (see Streamer_OnNewCandle) — a Piso already broken by a gap-down
    // open (price below it) or a Techo already broken by a gap-up open (price above it) no longer
    // means anything, so its label is removed and its watch unarmed. Checked independently for
    // each of the 4 SMAs, same as the rest of this feature.
    private void ValidatePisoTechoAgainstOpen(decimal openPrice)
    {
        if (s_pisoTechoOpenValidated) return;
        s_pisoTechoOpenValidated = true;

        InvalidateIfBrokenByOpen(20, ref s_pisoTechoResult20, openPrice, duringRth: false);
        InvalidateIfBrokenByOpen(40, ref s_pisoTechoResult40, openPrice, duringRth: false);
        InvalidateIfBrokenByOpen(100, ref s_pisoTechoResult100, openPrice, duringRth: false);
        InvalidateIfBrokenByOpen(200, ref s_pisoTechoResult200, openPrice, duringRth: false);
    }

    private void InvalidateIfBrokenByOpen(int period, ref string? result, decimal openPrice, bool duringRth)
    {
        if (result == null) return;

        var sma = Sma(period, _closedCandles.Count - 1);
        if (sma == null) return;

        var broken = result == "Piso" ? openPrice < sma.Value : openPrice > sma.Value;
        if (!broken) return;

        result = null;
        s_pisoTechoWatches.RemoveAll(w => w.Period == period);
        // Visually hiding the label on "broken" is disabled per explicit request — the Piso/Techo
        // label should stay on screen for the whole RTH session even after price crosses it. All
        // the internal state above still updates normally (result cleared, watch removed, rebound
        // tracking below still fires) — only the JS call that hides the on-chart text is skipped.
        // Re-enable by uncommenting.
        /*
        // BeginInvoke — this can run from Streamer_OnNewCandle's background (WebSocket) thread
        // (via ValidatePisoTechoAgainstLivePrice, the continuous premarket check), and a direct
        // ExecuteScriptAsync call from that thread silently fails, same threading bug the PM
        // indicator had — the label never actually disappeared even once C# correctly detected the
        // invalidation.
        if (IsHandleCreated)
            BeginInvoke(async () => await (_webView.CoreWebView2?.ExecuteScriptAsync($"removePisoTechoLabel({period});") ?? Task.CompletedTask));
        */
        OnPisoTechoLevelRemovedEvent?.Invoke(period, duringRth);
        if (period == 20 || period == 40) EvaluateFirstReboundLabel();
    }

    // Snaps the blue premarket line to the ACTUAL RTH open price the moment the market opens,
    // overriding whatever premarket tick it last froze at. Previously it just stopped being
    // updated once RTH started (see Streamer_OnNewCandle's premarket-tick guard), freezing at
    // "the last premarket price" — usually close to the open, but genuinely different from it
    // whenever price moves sharply in the final seconds before 9:30 (confirmed live: AAPL rallied
    // to a premarket high right up to 9:29:59, then reversed at the bell, leaving the line sitting
    // well above the real open). Called once, exactly at the market-open transition, from both
    // Hourly15 and Fifteen_RTH's own bucket-reset logic (see Streamer_OnNewCandle).
    private void FinalizePreMarketLineAtOpen(decimal openPrice, DateTime eastern)
    {
        var exposedDir = GetBollingerDirection(openPrice);
        var exposedArg = exposedDir switch
        {
            BollingerDirection.Above => "'above'",
            BollingerDirection.Below => "'below'",
            _ => "null"
        };
        s_preMarketLineState[$"{_symbol}_{_mode}"] = (DateOnly.FromDateTime(eastern), openPrice, exposedDir);
        BeginInvoke(async () =>
        {
            if (_webView.CoreWebView2 == null) return;
            await _webView.CoreWebView2.ExecuteScriptAsync(
                $"updatePreMarketLine({openPrice.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {exposedArg});");
        });
    }

    // Continuous counterpart to ValidatePisoTechoAgainstOpen — that one only checks ONCE, against
    // the actual 9:30 RTH open. This runs on every live tick instead, so a Techo the live price
    // already trades above (or a Piso it already trades below) gets invalidated the moment that
    // happens, instead of only at the open. Safe to call repeatedly — InvalidateIfBrokenByOpen is a
    // no-op per period once its result is already null.
    //
    // Public (not just called internally for THIS panel's own premarket ticks) so MultiChartForm
    // can also call it on the HOURLY (1h) panel specifically with panel 2's (Fifteen_RTH) own RTH
    // price — per explicit request, panel 2's RTH price action is allowed to continuously
    // invalidate a level all through the session (previously only the 9:30 open snapshot did),
    // but panel 3 (RTH+Overnight) must never be able to, since its price includes overnight/
    // extended-hours moves unrelated to the regular session. The SMA these levels are actually
    // about is always panel 1's own 1h SMA (_closedCandles below) regardless of which panel's
    // price is being checked — calling this on panel 2's own instance instead would silently
    // compute a 15m SMA instead of the real 1h one, which is why MultiChartForm routes panel 2's
    // price THROUGH the hourly panel's own instance rather than calling this on rthPanel directly.
    //
    // rthPrice: the price comes from the regular session (panel 2's RTH ticks) rather than the premarket. It only counts as
    // a cross DURING the session once the 9:30 open check has run — before that, a level already broken is a gap.
    public void ValidatePisoTechoAgainstLivePrice(decimal livePrice, bool rthPrice = false)
    {
        var duringRth = rthPrice && s_pisoTechoOpenValidated;
        InvalidateIfBrokenByOpen(20, ref s_pisoTechoResult20, livePrice, duringRth);
        InvalidateIfBrokenByOpen(40, ref s_pisoTechoResult40, livePrice, duringRth);
        InvalidateIfBrokenByOpen(100, ref s_pisoTechoResult100, livePrice, duringRth);
        InvalidateIfBrokenByOpen(200, ref s_pisoTechoResult200, livePrice, duringRth);
    }

    // The LAST hourly RTH bucket (15:00-16:00) never gets the normal "next bucket started" trigger
    // that closes and evaluates every other candle (see the sameDay branch in Streamer_OnNewCandle)
    // — RTH ends exactly when this bucket would close, so no further tick ever arrives today to
    // notice it's done. Previously this candle only got evaluated retroactively the NEXT time the
    // chart opens (LoadHistoryAsync's "yesterday's last bar" branch) — too late to act on same-day.
    // Fires once, right before close (15:59), treating the still-forming bucket as if it had just
    // closed: adds it to _closedCandles (for real this time — nothing else will) and runs the exact
    // same EvaluatePisoTechoWatches used for every other hourly candle, so a genuine Cruce/Rebote in
    // this last hour still gets logged/notified today instead of silently never firing.
    private bool _lastHourCandleEvaluated;

    private void EvaluateLastHourCandleBeforeCloseIfNeeded(DateTime eastern)
    {
        if (_mode != ChartPanelMode.Hourly15 || _lastHourCandleEvaluated || _liveBucket == null) return;
        if (eastern.TimeOfDay < new TimeSpan(15, 59, 0) || eastern.TimeOfDay >= new TimeSpan(16, 0, 0)) return;

        _lastHourCandleEvaluated = true;

        // A snapshot copy, not the live reference — _liveBucket keeps mutating (High/Low/Close)
        // with further ticks until the session actually ends at 16:00, and _closedCandles must
        // hold an immutable historical bar from here on, same as every other entry in it.
        var snapshot = new CandleData
        {
            Time = _liveBucket.Time, Open = _liveBucket.Open,
            High = _liveBucket.High, Low = _liveBucket.Low, Close = _liveBucket.Close
        };
        _closedCandles.Add(snapshot);
        EvaluatePisoTechoWatches(snapshot);
    }

    // All-Time High: recolors the reference line while the live price is trading above the stored
    // value (all 3 panels, premarket + RTH alike, purely visual), tracks today's running high
    // (1h panel only), and triggers the once-per-day persist check at the 16:00 close.
    private void EvaluateAllTimeHighLive(decimal livePrice, DateTime eastern)
    {
        if (_athValue != null)
        {
            BeginInvoke(async () => await MarkAllTimeHighBrokenAsync(livePrice > _athValue.Value));
            BeginInvoke(async () => await MarkAllTimeHighNearAsync(Math.Abs(livePrice - _athValue.Value) < AthProximityThreshold));
        }

        if (_mode != ChartPanelMode.Hourly15) return;

        _athTodaysHigh = _athTodaysHigh == null ? livePrice : Math.Max(_athTodaysHigh.Value, livePrice);
        EvaluateAllTimeHighAtClose(eastern);
    }

    // Fires once, right before close (15:59-16:00 ET) — same window
    // EvaluateLastHourCandleBeforeCloseIfNeeded uses, and for the same reason: CHART_EQUITY
    // typically stops ticking exactly at 16:00:00, so waiting for a tick AT OR AFTER 16:00 could
    // mean this never fires at all. Persists a new All-Time High only if today's running high
    // actually beat the stored one (or none was stored yet for this symbol), then mirrors the new
    // value onto the other 2 panels via OnAllTimeHighUpdatedEvent (MultiChartForm relays it, same
    // pattern as T-Line/H-Line draws).
    private void EvaluateAllTimeHighAtClose(DateTime eastern)
    {
        if (_mode != ChartPanelMode.Hourly15 || _athEvaluatedAtClose || _athTodaysHigh == null) return;
        if (eastern.TimeOfDay < new TimeSpan(15, 59, 0)) return;

        _athEvaluatedAtClose = true;

        // Re-read from disk right here instead of trusting the in-memory _athValue cached at
        // chart-open time — that cache can be stale/null (e.g. a Load() that happened to land
        // empty), and comparing against a stale value is exactly what let a lower "today's high"
        // clobber a real historical ATH. This is the authoritative check.
        var storedAth = AllTimeHighStore.Load(_symbol);
        if (storedAth != null && _athTodaysHigh.Value <= storedAth.Value.Value) return;

        var newValue = _athTodaysHigh.Value;
        var today = DateOnly.FromDateTime(eastern);
        AllTimeHighStore.Save(_symbol, newValue, today);
        _athValue = newValue;
        BeginInvoke(async () => await MarkAllTimeHighAsync(newValue));
        BeginInvoke(() => OnAllTimeHighUpdatedEvent?.Invoke(newValue));
    }

    // Evaluated on every closed 1h candle (see Streamer_OnNewCandle) against each still-armed
    // PisoTechoWatch — same case-1/case-2 cross-or-bounce formula used elsewhere
    // (BounceProximityRatio), against that watch's own SMA period. Resolves once per period, then
    // stops (Done) — doesn't repeat for the rest of the day. Pushes its own screenshot to
    // Telegram, same self-contained pattern as Demand Zone, with a caption explicit about which of
    // the two outcomes fired.
    private void EvaluatePisoTechoWatches(CandleData justClosed)
    {
        foreach (var watch in s_pisoTechoWatches)
        {
            if (watch.Done) continue;

            var currentSma  = Sma(watch.Period, _closedCandles.Count - 1);
            var previousSma = Sma(watch.Period, _closedCandles.Count - 2);
            if (currentSma == null) continue;

            // "1er Rebote" label tracking — a touch counts even if it doesn't go on to resolve as a
            // full Cruce/Rebote below (see crossed/bounced), so this has to be checked unconditionally
            // here, before any of the early-outs further down.
            if (watch.Period == 20 && watch.WatchingUp && justClosed.High >= currentSma)
                s_sma20TechoTouched = true;

/*
            var isGreen = justClosed.Close > justClosed.Open;
            var isRed   = justClosed.Close < justClosed.Open;

            // 2-point comparison — the PREVIOUS candle's close vs the
            // PREVIOUS SMA value, not this candle's own open vs its own (possibly already-moved)
            // SMA. The SMA itself can shift enough between candles that no single bar's open/close
            // straddles it, even though price has genuinely crossed — comparing consecutive points
            // catches that; comparing one bar's open to its own close-time SMA doesn't.
            var crossedByClose = previousSma != null && watch.WatchingUp
                ? isGreen && justClosed.Close > currentSma && _closedCandles[^2].Close <= previousSma
                : isRed   && justClosed.Close < currentSma && _closedCandles[^2].Close >= previousSma;

            // Gap cross: the previous candle closed on the "not yet broken" side, and THIS candle
            // opened straight through to the other side — a genuine cross that happened in the gap
            // between the two candles, which crossedByClose can miss if this candle's own Close
            // ends up back on the original side (e.g. it gapped down through a Piso at the open,
            // then recovered enough to close above it again).
            var crossedByGapOpen = previousSma != null && watch.WatchingUp
                ? justClosed.Open > currentSma && _closedCandles[^2].Close <= previousSma
                : justClosed.Open < currentSma && _closedCandles[^2].Close >= previousSma;

            var crossed = crossedByClose || crossedByGapOpen;

            var bounced = !crossed && (watch.WatchingUp
                ? justClosed.Open < currentSma && isRed &&
                    (justClosed.High > currentSma
                        ? justClosed.Close < currentSma
                        : (currentSma - justClosed.High) < BounceProximityRatio * (justClosed.High - justClosed.Close))
                : justClosed.Open > currentSma && isGreen &&
                    (justClosed.Low < currentSma
                        ? justClosed.Close > currentSma
                        : (justClosed.Low - currentSma) < BounceProximityRatio * (justClosed.Close - justClosed.Low)));

            if (!crossed && !bounced) continue;

            watch.Done = true;
            var pisoTecho = watch.WatchingUp ? "Techo" : "Piso";
            var evento    = crossed ? "Cruce" : "Rebote";
            var gapTag    = crossedByGapOpen && !crossedByClose ? " (gap)" : "";
            var caption   = $"{evento}{gapTag} en {pisoTecho} {watch.Period}";
            // Telegram push for this event is now MultiChartForm's job (combined 3-chart snapshot,
            // see SendPisoTechoTelegramPushAsync) instead of this panel's own single-chart one —
            // per explicit request to only send the combined image.
            EventLogStore.Append(_symbol, "Hora", $"PisoTecho{evento}", pisoTecho, caption, justClosed.Close, $"SMA{watch.Period}={currentSma.Value:F2}");
            OnPisoTechoResolvedEvent?.Invoke(evento, pisoTecho, AppendVolatilityArmSuffix(evento, pisoTecho, caption));
*/
        }

        EvaluateFirstReboundLabel();
    }

    // "1er Rebote: 90%" yellow label, bottom-right of the 1h panel — shown while SMA20 AND SMA40
    // are BOTH currently Techo, the SMA20 watch hasn't resolved yet (no Cruce/Rebote), and no candle
    // has touched SMA20 since it was armed (s_sma20TechoTouched). Re-evaluated after every closed
    // candle (see EvaluatePisoTechoWatches) and right when the pair first arms at premarket.
    private void EvaluateFirstReboundLabel()
    {
        // THREADING BUG (confirmed live, root cause of the 1h panel freezing exactly at the day's
        // first hourly bucket): _webView.CoreWebView2 is a COM property that can only be touched
        // from the UI thread — this method is called from EvaluatePisoTechoWatches, itself called
        // from Streamer_OnNewCandle's background (WebSocket/relay) thread. The null-check used to
        // run OUTSIDE the BeginInvoke below (only the ExecuteScriptAsync call was wrapped), so it
        // threw "CoreWebView2 can only be accessed from the UI thread" on every single call from
        // there — and since this runs BEFORE Streamer_OnNewCandle's own _liveBucket/_liveBucketIndex
        // reassignment for that tick, the exception (previously silently swallowed by HandleMessage's
        // catch-all, now caught per-subscriber and logged — see RaiseOnNewCandle) meant the bucket
        // never advanced past whatever it was on the very first call, forever. The entire method
        // body — including the guard — now runs inside BeginInvoke.
        if (_mode != ChartPanelMode.Hourly15) return;

        BeginInvoke(async () =>
        {
            if (_webView.CoreWebView2 == null) return;
            var watch20 = s_pisoTechoWatches.FirstOrDefault(w => w.Period == 20);
            var show = s_pisoTechoResult20 == "Techo" && s_pisoTechoResult40 == "Techo"
                && watch20 is { Done: false } && !s_sma20TechoTouched;
            await _webView.CoreWebView2.ExecuteScriptAsync($"updateFirstRebound({(show ? "true" : "false")});");
        });
    }

    // Live-tick counterpart to EvaluatePisoTechoWatches' crossedByGapOpen — that one only fires
    // once the gapping candle itself CLOSES, per request this now fires the moment the live price
    // makes it obvious mid-candle, using the SAME comparison the chart itself draws in real time:
    // the SMA recalculated with the CURRENT live price as its newest point (LiveSma), not the
    // stale previous-candle SMA. Evaluated on every tick for the still-forming candle — its Open
    // never changes, so this settles into either firing early (as soon as the live SMA moves far
    // enough) or never, well before the candle actually closes.
    private void EvaluatePisoTechoGapLive(decimal livePrice)
    {
        if (_liveBucket == null || _closedCandles.Count == 0) return;

        foreach (var watch in s_pisoTechoWatches)
        {
            if (watch.Done) continue;

            var previousSma = Sma(watch.Period, _closedCandles.Count - 1);
            var liveSma = LiveSma(watch.Period, livePrice);
            if (previousSma == null || liveSma == null) continue;

            var lastClosed = _closedCandles[^1];
            var crossedByGapLive = watch.WatchingUp
                ? _liveBucket.Open > liveSma.Value && lastClosed.Close <= previousSma.Value
                : _liveBucket.Open < liveSma.Value && lastClosed.Close >= previousSma.Value;

            if (!crossedByGapLive) continue;

            watch.Done = true;
            var pisoTecho = watch.WatchingUp ? "Techo" : "Piso";
            var caption = $"Cruce (gap) en {pisoTecho} {watch.Period}";
            // See EvaluatePisoTechoWatches — Telegram push is MultiChartForm's job now, combined image only.
            EventLogStore.Append(_symbol, "Hora", "PisoTechoCruce", pisoTecho, caption, livePrice, $"SMA{watch.Period}={liveSma.Value:F2}");
            OnPisoTechoResolvedEvent?.Invoke("Cruce", pisoTecho, AppendVolatilityArmSuffix("Cruce", pisoTecho, caption));
        }
    }

    // Same SMA window as Sma(period, endIndex), but the newest point is the LIVE price of the
    // still-forming candle instead of a closed candle's close — i.e. exactly what the chart itself
    // is drawing at this instant, before that candle has actually closed.
    private decimal? LiveSma(int period, decimal livePrice)
    {
        if (_closedCandles.Count < period - 1) return null;
        decimal sum = livePrice;
        for (int i = _closedCandles.Count - (period - 1); i < _closedCandles.Count; i++)
            sum += _closedCandles[i].Close;
        return sum / period;
    }

    private static string ToJsStringOrNull(string? value) => value == null ? "null" : $"'{value}'";

    // ==================================================================================
    // "Abriendo la Volatilidad" (15m RTH panel only) — armed BOTH ways by default the moment RTH
    // starts (first tick >= 9:30 AM ET, see ArmVolatilityOpeningWatchDefault), so it's evaluated
    // from market open even with no prior signal. Can also be armed (one side at a time, additively)
    // externally via ArmVolatilityOpeningWatch by MultiChartForm when the 1h panel resolves a
    // Cruce/Rebote — harmless if the default watch already armed both sides. From then on, evaluated
    // on every LIVE tick (not candle close — see UpdateLivePriceFromExternalSource) against the
    // Bollinger Bands computed from this panel's own closed 15m candles: fires once the band width
    // is wider than it was a few candles ago (confirming genuine expansion, not a flat/contracting
    // band) AND the SMA20 (the Bollinger middle band) is tilted in an armed direction — NOT once
    // price physically touches a band, which was too late/restrictive. Whichever side (Superior via
    // SMA20 rising / Inferior via SMA20 falling) confirms first wins, one-shot per session. Bollinger
    // is computed here in C# purely for this detection — chart.html's own copy (for drawing) is
    // separate and untouched.
    // ==================================================================================

    private const int VolatilityBollingerPeriod = 20;
    private const decimal VolatilityBollingerMult = 2m;
    private const int VolatilityWidthLookback = 1; // candles back to compare band width against

    private bool _volatilityOpeningArmedUpper;
    private bool _volatilityOpeningArmedLower;
    private bool _volatilityOpeningFired;
    private bool _volatilityOpeningDefaultArmed; // guards the automatic 9:30 AM arm-both-bands — once per session

    // Fires with a human-readable caption once "Abriendo la Volatilidad" is confirmed.
    public event Action<string>? OnVolatilityOpeningEvent;

    // Informational only — fires once, right when the watch is armed, if the Bollinger Bands
    // already show widening AT THAT INSTANT (before any tick has even been checked against them).
    // Doesn't wait for the spot to touch a band — that's still required for OnVolatilityOpeningEvent
    // itself; this is purely a heads-up that the "bands widening" half of the condition is already
    // satisfied, so from here it's just a matter of price reaching the band. Log-only (crossLog),
    // no Telegram/EventLogStore — those still only fire once the real event confirms.
    public event Action<string>? OnVolatilityAlreadyOpenEvent;

    public void ArmVolatilityOpeningWatch(bool bullish)
    {
        if (_volatilityOpeningFired) return; // already fired once this session — don't rearm
        if (bullish) _volatilityOpeningArmedUpper = true; else _volatilityOpeningArmedLower = true;

        var current = BollingerBandsAt(_closedCandles.Count - 1);
        var earlier = BollingerBandsAt(_closedCandles.Count - 1 - VolatilityWidthLookback);
        if (current == null || earlier == null) return;

        var currentWidth = current.Value.Upper - current.Value.Lower;
        var earlierWidth = earlier.Value.Upper - earlier.Value.Lower;
        if (currentWidth <= earlierWidth) return; // not open yet at arm time — nothing to report

        var bandLabel = bullish ? "Superior" : "Inferior";
        var caption = $"Bandas de Bollinger ya abiertas al armar — ancho {currentWidth:F2} (vs {earlierWidth:F2} hace {VolatilityWidthLookback} velas) — esperando que el spot toque la Banda {bandLabel}";
        OnVolatilityAlreadyOpenEvent?.Invoke(caption);
    }

    // Called once per session, on the first RTH tick (>= 9:30 AM ET) on the 15m RTH panel — arms
    // BOTH bands by default so "Abriendo la Volatilidad" is evaluated from market open even with no
    // prior Cruce/Rebote signal. Whichever band's condition (widening + price touch) confirms first
    // fires and the other side is dropped (_volatilityOpeningFired blocks further evaluation). A
    // real Cruce/Rebote via ArmVolatilityOpeningWatch can still arrive before either side fires —
    // harmless, since both directions are already armed at that point.
    private void ArmVolatilityOpeningWatchDefault()
    {
        if (_volatilityOpeningDefaultArmed || _volatilityOpeningFired) return;
        _volatilityOpeningDefaultArmed = true;
        _volatilityOpeningArmedUpper = true;
        _volatilityOpeningArmedLower = true;
    }

    // Shared by every Piso/Techo resolution path (close-based Cruce/Rebote, live gap-cross) — the
    // rule for which direction "Abriendo la Volatilidad" gets armed in, kept in one place instead
    // of duplicated in MultiChartForm. Appended directly to the caption BEFORE it's fired, so the
    // crossLog line always carries it — a downstream consumer appending it separately (the
    // previous design) turned out to silently miss it for the live gap-cross path.
    private static string AppendVolatilityArmSuffix(string evento, string pisoTecho, string caption)
    {
        var bullish = pisoTecho == "Techo" ? evento == "Cruce" : evento == "Rebote";
        var direction = bullish ? "Alza" : "Baja";
        return $"{caption} — evaluando Abriendo la Volatilidad ({direction})";
    }

    private (decimal Upper, decimal Lower)? BollingerBandsAt(int endIndex)
    {
        if (endIndex < VolatilityBollingerPeriod - 1 || endIndex >= _closedCandles.Count) return null;

        decimal sum = 0;
        for (int i = endIndex - VolatilityBollingerPeriod + 1; i <= endIndex; i++)
            sum += _closedCandles[i].Close;
        var mean = sum / VolatilityBollingerPeriod;

        decimal sqSum = 0;
        for (int i = endIndex - VolatilityBollingerPeriod + 1; i <= endIndex; i++)
        {
            var d = _closedCandles[i].Close - mean;
            sqSum += d * d;
        }
        var stdDev = (decimal)Math.Sqrt((double)(sqSum / VolatilityBollingerPeriod));

        return (mean + VolatilityBollingerMult * stdDev, mean - VolatilityBollingerMult * stdDev);
    }

    // This panel's own Bollinger(20,2) position for `price` — used by MultiChartForm's premarket
    // "Expuesto en 3 charts" check (Daily + 1h + 15m RTH all breaking the SAME band side). Reuses
    // this panel's own _closedCandles (Hourly15/Fifteen_RTH only — Fifteen_Full never populates it).
    public BollingerDirection GetBollingerDirection(decimal price)
    {
        var bands = BollingerBandsAt(_closedCandles.Count - 1);
        if (bands == null) return BollingerDirection.None;
        if (price > bands.Value.Upper) return BollingerDirection.Above;
        if (price < bands.Value.Lower) return BollingerDirection.Below;
        return BollingerDirection.None;
    }

    // "Spot fuera de BB" — red text top-center of panel 2 (15m RTH), at any hour (premarket and after-hours included), while the live price
    // is outside this panel's own Bollinger(20,2) band. Purely visual, re-evaluated on every tick.
    private bool _spotOutsideBBShown;

    private void EvaluateSpotOutsideBollinger(decimal price)
    {
        var show = GetBollingerDirection(price) != BollingerDirection.None;
        if (show == _spotOutsideBBShown) return;
        _spotOutsideBBShown = show;
        BeginInvoke(async () => await MarkSpotOutsideBBAsync(show));
    }

    private async Task MarkSpotOutsideBBAsync(bool show)
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"updateSpotOutsideBB({(show ? "true" : "false")});");
    }

    // Daily Bollinger(20,2) position for `price` — "managed in memory": there's no dedicated Daily
    // ChartPanel, so this aggregates HourlyCandleStore's persisted history (same pipeline
    // EvaluateDailyBounce uses) into daily bars on demand, dropping today's still-forming bar.
    public static BollingerDirection GetDailyBollingerDirection(string symbol, decimal price)
    {
        var hourly = HourlyCandleStore.Load(symbol);
        var daily = CandleAggregation.AggregateToDaily(hourly);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone));
        var closes = daily.Where(d => d.Date < today).Select(d => d.Candle.Close).ToList();
        if (closes.Count < VolatilityBollingerPeriod) return BollingerDirection.None;

        var window = closes.Skip(closes.Count - VolatilityBollingerPeriod).ToList();
        var mean = window.Average();
        var sqSum = window.Sum(c => (c - mean) * (c - mean));
        var stdDev = (decimal)Math.Sqrt((double)(sqSum / VolatilityBollingerPeriod));
        var upper = mean + VolatilityBollingerMult * stdDev;
        var lower = mean - VolatilityBollingerMult * stdDev;

        if (price > upper) return BollingerDirection.Above;
        if (price < lower) return BollingerDirection.Below;
        return BollingerDirection.None;
    }

    // Last `count` daily bars, aggregated from HourlyCandleStore's persisted history (same source
    // GetDailyBollingerDirection uses) — for DailyChartForm, a separate window with its own fresh
    // WebView2 (see MultiChartForm's Daily button). Toggling Daily in-place on the live 1h panel's
    // own WebView2 hit an unresolved rendering bug (candles stayed invisible until a manual
    // scroll); a brand-new page load doesn't carry over whatever state that bug depended on.
    // Merges DailyCandleStore (real daily bars from Yahoo, years of depth — see
    // scripts/backfill_daily.js) with HourlyCandleStore's own daily aggregation (fewer days —
    // capped at 1500 hourly rows — but includes today's still-forming bar and whatever the app
    // itself has collected live, which Yahoo's daily bar for "today" won't reflect intraday).
    // The hourly-aggregated version wins for any day both cover, so the most recent days are
    // always as fresh as the live 1h panel itself; DailyCandleStore just fills in the depth SMA200
    // needs beyond what 1500 hourly rows (~214 trading days) can hold on its own.
    public static List<CandleData> GetLastDailyCandles(string symbol, int count)
    {
        var hourly = HourlyCandleStore.Load(symbol);
        var fromHourly = CandleAggregation.AggregateToDaily(hourly).Select(d => d.Candle).ToList();
        var hourlyDates = fromHourly.Select(c => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(c.Time, EasternZone))).ToHashSet();

        var fromDailyStore = DailyCandleStore.Load(symbol)
            .Where(c => !hourlyDates.Contains(DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(c.Time, EasternZone))));

        var merged = fromDailyStore.Concat(fromHourly).OrderBy(c => c.Time).ToList();
        return merged.TakeLast(count).ToList();
    }

    // Fires on every premarket tick (Hourly15 panel only — see Streamer_OnNewCandle) with the
    // live price, so MultiChartForm can re-evaluate the "Expuesto en 3 charts" Bollinger check.
    public event Action<decimal>? OnPreMarketPriceUpdated;

    public async Task ShowExposureBannerAsync(string text)
    {
        if (_webView.CoreWebView2 == null) return;
        var json = JsonSerializer.Serialize(text);
        await _webView.CoreWebView2.ExecuteScriptAsync($"showExposureBanner({json});");
    }

    public async Task HideExposureBannerAsync()
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync("hideExposureBanner();");
    }

    private void EvaluateVolatilityOpening(decimal livePrice)
    {
        // "Abriendo la Volatilidad" disabled per explicit request — not used for now. Left commented
        // (not deleted) so it can be re-enabled later; same pattern as EvaluateBollingerWideningLabel's
        // own EventLogStore/Telegram block below.
        return;
        /*
        if ((!_volatilityOpeningArmedUpper && !_volatilityOpeningArmedLower) || _volatilityOpeningFired) return;

        var current = BollingerBandsAt(_closedCandles.Count - 1);
        var earlier = BollingerBandsAt(_closedCandles.Count - 1 - VolatilityWidthLookback);
        if (current == null || earlier == null) return;

        var currentWidth = current.Value.Upper - current.Value.Lower;
        var earlierWidth = earlier.Value.Upper - earlier.Value.Lower;
        if (currentWidth <= earlierWidth) return; // bands aren't actually widening yet

        // Direction is dictated by the SMA20 (Bollinger's own middle band) tilting, not by price
        // physically touching a band — waiting for a touch was too late/restrictive. Same lookback
        // as the width comparison above, so this stays in sync with "widening" being confirmed over
        // that same window.
        var smaNow = Sma(VolatilityBollingerPeriod, _closedCandles.Count - 1);
        var smaEarlier = Sma(VolatilityBollingerPeriod, _closedCandles.Count - 1 - VolatilityWidthLookback);
        if (smaNow == null || smaEarlier == null || smaNow == smaEarlier) return; // no clear tilt yet

        bool bullish = smaNow > smaEarlier;
        if (bullish && !_volatilityOpeningArmedUpper) return;
        if (!bullish && !_volatilityOpeningArmedLower) return;

        _volatilityOpeningFired = true;
        var bandLabel = bullish ? "Superior" : "Inferior";
        var direction = bullish ? "Alza" : "Baja";
        var caption = $"Abriendo la Volatilidad — SMA20 girando a la {direction} ({smaEarlier.Value:F2} → {smaNow.Value:F2}), ancho bandas {currentWidth:F2} (vs {earlierWidth:F2} hace {VolatilityWidthLookback} velas) — spot {livePrice:F2}, Banda {bandLabel}";
        OnVolatilityOpeningEvent?.Invoke(caption);
        // BeginInvoke — same threading bug class as the Demand/Supply Zone branches above.
        BeginInvoke(async () => await SendChartToTelegramAsync(caption));
        EventLogStore.Append(_symbol, "15Min", "VolatilityOpening", direction, caption, livePrice,
            $"BollUpper={current.Value.Upper:F2};BollLower={current.Value.Lower:F2}");
        */
    }

    // "BB" label — 1h and 15m RTH panels, next to "PM". Purely visual, continuous (re-evaluated on
    // every live tick, redraws/clears each time — no armed/fired state): shows while THIS panel's
    // own Bollinger Bands (each has its own copy — configureBollinger(20,2) is set up on both) are
    // CURRENTLY widening (same width comparison EvaluateVolatilityOpening itself uses on the 15m
    // RTH panel), regardless of whether a Cruce/Rebote watch happens to be armed — this is just
    // "are the bands opening right now", not the full Abriendo la Volatilidad signal (which stays
    // 15m-RTH-only). Colored to match THIS panel's own PM (SMA20 tilt), so "PM verde + BB verde"
    // reads as directional momentum AND volatility both agreeing.
    // Set once per "opening" episode (reset the moment it stops), so EvaluateBollingerWideningLabel
    // logs it exactly once instead of spamming on every tick while it holds — see the log block
    // below and OnBollingerOpeningEvent.
    private bool _bbOpeningLogged;

    // Fires (caption) the moment "BB" starts showing (PM tilted + bands opening, either in
    // aggregate or just the band on PM's own side) — MultiChartForm logs it to crossLog with a
    // timestamp. Persisted to EventLogStore in the same place, for offline review later.
    public event Action<string>? OnBollingerOpeningEvent;

    private void EvaluateBollingerWideningLabel(decimal livePrice)
    {
        if (_mode != ChartPanelMode.Fifteen_RTH && _mode != ChartPanelMode.Hourly15) return;

        var current = BollingerBandsAt(_closedCandles.Count - 1);
        var earlier = BollingerBandsAt(_closedCandles.Count - 1 - VolatilityWidthLookback);
        var smaNow = Sma(VolatilityBollingerPeriod, _closedCandles.Count - 1);
        var smaEarlier = Sma(VolatilityBollingerPeriod, _closedCandles.Count - 1 - VolatilityWidthLookback);

        bool show = false;
        bool bullish = false;
        if (current != null && earlier != null && smaNow != null && smaEarlier != null && smaNow != smaEarlier)
        {
            bullish = smaNow > smaEarlier;
            var currentWidth = current.Value.Upper - current.Value.Lower;
            var earlierWidth = earlier.Value.Upper - earlier.Value.Lower;
            var widthOpening = currentWidth > earlierWidth;

            // Counts as "opening" even if the aggregate width hasn't grown, as long as the band on
            // PM's own side moved that same direction (e.g. PM bullish and the upper band alone
            // climbed, even if the lower band climbed almost as much and kept total width flat).
            var upperOpening = bullish && current.Value.Upper > earlier.Value.Upper;
            var lowerOpening = !bullish && current.Value.Lower < earlier.Value.Lower;

            show = widthOpening || upperOpening || lowerOpening;
        }

        if (!show)
        {
            BeginInvoke(async () => await MarkBollingerWideningAsync(false, false));
            BeginInvoke(async () => await MarkBollingerDeltaAsync(false, 0));
            BeginInvoke(() => OnBollingerWideningLevelEvent?.Invoke(false, false));
            _bbOpeningLogged = false;
            return;
        }

        BeginInvoke(async () => await MarkBollingerWideningAsync(true, bullish));
        BeginInvoke(() => OnBollingerWideningLevelEvent?.Invoke(true, bullish));

        // "Abriendo Bollinger con Volatilidad" event/log/Telegram — disabled per explicit request
        // (prescindiendo de este análisis por ahora). The "BB" chart label and the "Expuesto en 3
        // charts" banner (CheckPmBbAlignment, fed by OnBollingerWideningLevelEvent above) are NOT
        // affected — only this specific logged/pushed event stops firing. Re-enable by uncommenting.
        /*
        if (!_bbOpeningLogged)
        {
            _bbOpeningLogged = true;
            var direction = bullish ? "Alza" : "Baja";
            var timeframeLabel = _mode == ChartPanelMode.Hourly15 ? "Hora" : "15Min";
            var caption = $"Abriendo Bollinger con Volatilidad — PM {direction} — SMA20 {smaEarlier!.Value:F2} → {smaNow!.Value:F2} — spot {livePrice:F2}";
            EventLogStore.Append(_symbol, timeframeLabel, "BollingerOpening", direction, caption, livePrice,
                $"BollUpper={current!.Value.Upper:F2};BollLower={current.Value.Lower:F2}");
            // The .md entry (with the combined 3-chart screenshot) is MultiChartForm's job, not
            // this panel's — it's the only one that can capture all 3 charts at once. See its
            // OnBollingerOpeningEvent wiring / SaveBollingerOpeningSnapshotAsync.
            BeginInvoke(() => OnBollingerOpeningEvent?.Invoke(caption));
        }
        */

        // "Δ" — distance from the live price to whichever band is closer, next to "BB". Only while
        // the price is still actually BETWEEN the two bands (bands widening but not broken out yet)
        // — once price crosses a band, "distance to the nearest one" stops being meaningful, so hide
        // it instead. Re-evaluated on every live tick alongside "BB" itself, same call sites.
        if (current != null && livePrice > current.Value.Lower && livePrice < current.Value.Upper)
        {
            var delta = Math.Min(current.Value.Upper - livePrice, livePrice - current.Value.Lower);
            BeginInvoke(async () => await MarkBollingerDeltaAsync(true, delta, bullish));
        }
        else
        {
            BeginInvoke(async () => await MarkBollingerDeltaAsync(false, 0));
        }
    }

    private async Task MarkBollingerWideningAsync(bool show, bool bullish)
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"updateBollingerWidening({(show ? "true" : "false")}, {(bullish ? "true" : "false")});");
    }

    private async Task MarkBollingerDeltaAsync(bool show, decimal delta, bool bullish = false)
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync(
            $"updateBollingerDelta({(show ? "true" : "false")}, {delta.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {(bullish ? "true" : "false")});");
    }

    // ==================================================================================
    // "PM" (Punto Medio) — SMA20 slope indicator, 1h and 15m RTH panels only. Continuous (unlike
    // the one-shot "Abriendo la Volatilidad"): re-evaluated on every live tick, premarket and RTH
    // alike, and just redraws — no armed/fired state to track. Green when SMA20 is tilting up
    // (current > a few candles ago), red when tilting down. Same lookback convention as the
    // SMA-direction check in EvaluateVolatilityOpening, kept independent since this isn't tied to
    // Bollinger widening at all.
    //
    // Direction is fired as an event instead of drawn directly here — MultiChartForm listens to
    // BOTH panels' events, decides whether they currently agree (same color on both), and drives
    // the actual draw (MarkPuntoMedioAsync) on both with a shared "large" flag: bigger text when
    // both panels agree, normal size when they don't — a cross-panel decision this panel alone
    // can't make.
    // ==================================================================================

    public event Action<bool>? OnPuntoMedioLevelEvent;

    // Fires (show, bullish) every time EvaluateBollingerWideningLabel re-evaluates — MultiChartForm
    // listens to both panels' events the same way it does for PM, to detect when PM AND BB both
    // agree in color across the 1h and 15m RTH panels (see BuildSmaEventControls' alignment check),
    // for backtesting: logs the exact time that alignment happens.
    public event Action<bool, bool>? OnBollingerWideningLevelEvent;

    private void EvaluatePuntoMedioSlope()
    {
        if (_mode != ChartPanelMode.Hourly15 && _mode != ChartPanelMode.Fifteen_RTH) return;

        var smaNow = Sma(VolatilityBollingerPeriod, _closedCandles.Count - 1);
        var smaEarlier = Sma(VolatilityBollingerPeriod, _closedCandles.Count - 1 - VolatilityWidthLookback);
        if (smaNow == null || smaEarlier == null || smaNow == smaEarlier) return; // no clear tilt yet

        var bullish = smaNow > smaEarlier;
        BeginInvoke(() => OnPuntoMedioLevelEvent?.Invoke(bullish));
    }

    public async Task MarkPuntoMedioAsync(bool bullish, bool large)
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"updatePuntoMedio({(bullish ? "true" : "false")}, {(large ? "true" : "false")});");
    }

    // ==================================================================================
    // "Cruce de vela con PM" — 15m RTH panel only, per explicit request. Fires when a just-closed
    // candle's Open sits on one side of the SMA20(15m) ("PM") and its Close on the other, in the
    // SAME direction PM is currently tilting (green/alcista "PM" label: crossing upward only;
    // red/bajista: crossing downward only) — i.e. the candle itself crossed through the PM line,
    // not just touched it. Log-only: written directly to the per-symbol events .md
    // (EventLogMarkdownWriter, via MultiChartForm so it can attach the combined 3-panel
    // screenshot) — never Telegram, never crossLog, per explicit request.
    // ==================================================================================

    public event Action<string>? OnPmCrossEvent;

    // Tracks which side of the current PM(15m) value the live spot was on as of the LAST tick —
    // null until the first tick that has a valid PM to compare against. Reset at the start of each
    // new RTH session (see Streamer_OnNewCandle's Fifteen_RTH day-reset branch) so a stale side
    // from a previous day can never be compared against today's price.
    private bool? _pmCrossLastSide; // true = spot above PM, false = spot below PM

    // Only the FIRST cross of the RTH session logs — per explicit request, confirmed live (AAPL):
    // price hovering right at the PM value whipsaws _pmCrossLastSide back and forth on ticks that
    // barely move (e.g. 313.00/312.99/313.00), logging the "same" cross dozens of times in one
    // session. Reset alongside _pmCrossLastSide at the day boundary above.
    private DateTime? _pmCrossLastFiredAt;

    // Live (tick-by-tick) counterpart — fires the EXACT moment the spot price crosses through the
    // current PM(15m) value, not just once a candle closes above/below it (the original version,
    // replaced per explicit request: "necesito que sea en el momento en que lo cruza... no que la
    // vela cierra por encima"). Only fires in the direction PM is currently tilting (spot crossing
    // UPWARD while PM is alcista, DOWNWARD while bajista) — a cross the "wrong" way just updates
    // the tracked side silently, no event.
    private void EvaluatePmCross(decimal livePrice)
    {
        var smaNow = Sma(VolatilityBollingerPeriod, _closedCandles.Count - 1);
        if (smaNow == null) { _pmCrossLastSide = null; return; } // no PM yet — nothing to track against

        var side = livePrice > smaNow.Value;
        var previousSide = _pmCrossLastSide;
        _pmCrossLastSide = side;

        if (previousSide == null || previousSide == side) return; // first tick, or no crossing this tick

        // Any direction counts (PM tilt irrelevant). Crosses within 30 min of the last LOGGED one
        // are ignored, which also filters the whipsaw of price hovering right at the PM value.
        var now = DateTime.Now;
        if (_pmCrossLastFiredAt != null && now - _pmCrossLastFiredAt.Value < TimeSpan.FromMinutes(30)) return;

        _pmCrossLastFiredAt = now;
        var direction = side ? "alza" : "baja"; // side==true: spot just crossed upward through PM
        var caption = $"Cruce de Spot con PM ({direction})";
        BeginInvoke(() => OnPmCrossEvent?.Invoke(caption));
    }

    // ==================================================================================
    // "D.PM" / "BB" (Daily) — 1h panel only, per explicit request. Same idea as PM/BB above but
    // computed from the DAILY chart (the same SMA20/Bollinger the "Daily" toggle button shows),
    // not this panel's own hourly candles. Managed entirely in memory here — no dedicated Daily
    // ChartPanel exists (see GetLastDailyCandles's own comment) — by aggregating
    // HourlyCandleStore's persisted history the same way GetDailyBollingerDirection does, except
    // TODAY's still-forming bar is included with the live price instead of dropped, since that's
    // the whole point of "today vs N days ago".
    //
    // Recomputed only when an hourly candle on THIS panel closes (see Streamer_OnNewCandle's
    // Hourly15 branch) — not on every tick — since it re-reads HourlyCandleStore from disk each
    // time; per explicit request, daily-timeframe data doesn't need tick-level freshness anyway.
    // ==================================================================================

    private void EvaluateDailyPmAndBb(decimal livePrice)
    {
        if (_mode != ChartPanelMode.Hourly15) return;

        var hourly = HourlyCandleStore.Load(_symbol);
        var daily = CandleAggregation.AggregateToDaily(hourly);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone));
        var closes = daily.Where(d => d.Date < today).Select(d => d.Candle.Close).ToList();
        closes.Add(livePrice); // today's still-forming bar, using the live price as its close

        var lastIdx = closes.Count - 1;

        // D.PM: today's SMA20 (live) vs SMA20 from 2 closed days ago.
        var smaToday = DailySma(closes, VolatilityBollingerPeriod, lastIdx);
        var smaTwoDaysAgo = DailySma(closes, VolatilityBollingerPeriod, lastIdx - 2);
        if (smaToday != null && smaTwoDaysAgo != null && smaToday != smaTwoDaysAgo)
        {
            var pmBullish = smaToday > smaTwoDaysAgo;
            BeginInvoke(async () => await MarkDailyPuntoMedioAsync(pmBullish));
        }
        if (smaToday != null)
            BeginInvoke(() => OnDailyPmValueEvent?.Invoke(smaToday.Value));

        // Same Daily-timeframe SMA line as D.PM above, generalized to 40/100/200 — tab Charts only
        // (panel 1/2), per explicit request. Kept as a separate event from OnDailyPmValueEvent
        // (which stays 20-only, still drawn on all 3 panels via MarkDailyPmLineAsync) rather than
        // merging them, so the existing D.PM/popup behavior can't regress.
        foreach (var period in new[] { 40, 100, 200 })
        {
            var smaTodayN = DailySma(closes, period, lastIdx);
            if (smaTodayN != null)
                BeginInvoke(() => OnDailySmaLineValueEvent?.Invoke(period, smaTodayN.Value));
        }

        // BB (Daily): today's Bollinger(20,2) (live) vs yesterday's closed bands — "open" when the
        // TOTAL width (upper - lower) is bigger than yesterday's, same "genuine expansion" test
        // ArmVolatilityOpeningWatch/EvaluateBollingerWideningLabel already use elsewhere in this
        // file. Requiring BOTH bands to individually move outward on the SAME single-day delta (the
        // original version here) was stricter than that convention and false-negatived whenever
        // only one side moved while the total width still grew.
        var bandsToday = DailyBollingerBandsAt(closes, VolatilityBollingerPeriod, lastIdx);
        var bandsYesterday = DailyBollingerBandsAt(closes, VolatilityBollingerPeriod, lastIdx - 1);
        if (bandsToday != null && bandsYesterday != null)
        {
            var widthToday = bandsToday.Value.Upper - bandsToday.Value.Lower;
            var widthYesterday = bandsYesterday.Value.Upper - bandsYesterday.Value.Lower;
            var open = widthToday > widthYesterday;
            BeginInvoke(async () => await MarkDailyBbAsync(open));

            // Daily Bollinger Band lines themselves (not just the "opening" flag above) — 1h panel
            // only, white, per explicit request.
            BeginInvoke(() => OnDailyBollingerBandsValueEvent?.Invoke(bandsToday.Value.Upper, bandsToday.Value.Lower));
        }
    }

    private static decimal? DailySma(List<decimal> closes, int period, int endIndex)
    {
        if (endIndex < period - 1 || endIndex >= closes.Count) return null;
        decimal sum = 0;
        for (int i = endIndex - period + 1; i <= endIndex; i++)
            sum += closes[i];
        return sum / period;
    }

    private static (decimal Upper, decimal Lower)? DailyBollingerBandsAt(List<decimal> closes, int period, int endIndex)
    {
        if (endIndex < period - 1 || endIndex >= closes.Count) return null;

        decimal sum = 0;
        for (int i = endIndex - period + 1; i <= endIndex; i++)
            sum += closes[i];
        var mean = sum / period;

        decimal sqSum = 0;
        for (int i = endIndex - period + 1; i <= endIndex; i++)
        {
            var d = closes[i] - mean;
            sqSum += d * d;
        }
        var stdDev = (decimal)Math.Sqrt((double)(sqSum / period));

        return (mean + VolatilityBollingerMult * stdDev, mean - VolatilityBollingerMult * stdDev);
    }

    // ==================================================================================
    // SMA cross watch (Daily) — armed from DailyChartForm's "SMA Watch" buttons (see
    // SmaDailyWatchStore.cs), monitored here for as long as this (1h) panel stays open. Fires
    // once per arm the moment the live price crosses from one side of that SMA to the other —
    // "cruce", not just getting close — same one-shot-per-watch convention as EvaluateTLineSignal
    // (_tLineSignalFiredFor). Independent of whether DailyChartForm itself is currently open; only
    // the live 1h panel needs to be, per explicit request.
    // ==================================================================================

    private readonly HashSet<int> _smaWatchPeriods = new();
    private readonly Dictionary<int, bool> _smaWatchLastSide = new(); // period -> true(above)/false(below)
    private readonly HashSet<int> _smaWatchHasBaseline = new();
    private readonly HashSet<int> _smaWatchFiredFor = new();

    // Fires (caption) when a watched SMA gets crossed — MultiChartForm relays this to Telegram
    // (with the usual 3-panel screenshot) and appends it to EventLogStore, same pattern as
    // OnTLineSignalEvent/OnPisoTechoWatchEvent.
    public event Action<string>? OnSmaCrossEvent;

    // Called by MultiChartForm when a watch is armed/disarmed from DailyChartForm (or loaded from
    // SmaDailyWatchStore at panel open). Arming (re-)baselines from scratch — even a period that
    // already fired once can fire again if re-armed after being removed.
    public void SetSmaCrossWatch(int period, bool armed)
    {
        if (armed)
        {
            _smaWatchPeriods.Add(period);
            _smaWatchHasBaseline.Remove(period);
            _smaWatchFiredFor.Remove(period);
        }
        else
        {
            _smaWatchPeriods.Remove(period);
            _smaWatchHasBaseline.Remove(period);
            _smaWatchLastSide.Remove(period);
            _smaWatchFiredFor.Remove(period);
        }
    }

    // Arms/disarms a watch from DailyChartForm (the only place this can be armed from now, per
    // explicit request) — persists via SmaDailyWatchStore (same store both windows share) and
    // updates this panel's OWN detection state. Does NOT draw the 👁 marker here anymore: the watch
    // evaluates the DAILY-timeframe SMA (see EvaluateSmaCrossWatches below), which is a different
    // value than this panel's own hourly SMA line — a marker positioned at this panel's hourly SMA
    // point was showing at the wrong price level entirely. The marker now only ever draws on
    // DailyChartForm's own chart, where the SMA it's positioned against actually matches.
    public async Task SetSmaCrossWatchAsync(int period, bool armed)
    {
        if (armed) SmaDailyWatchStore.Add(_symbol, period);
        else SmaDailyWatchStore.Remove(_symbol, period);
        SetSmaCrossWatch(period, armed);
        await Task.CompletedTask;
    }

    private void EvaluateSmaCrossWatches(decimal livePrice)
    {
        if (_mode != ChartPanelMode.Hourly15 || _smaWatchPeriods.Count == 0) return;

        var hourly = HourlyCandleStore.Load(_symbol);
        var daily = CandleAggregation.AggregateToDaily(hourly);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone));
        var closes = daily.Where(d => d.Date < today).Select(d => d.Candle.Close).ToList();
        closes.Add(livePrice); // today's still-forming bar, using the live price as its close
        var lastIdx = closes.Count - 1;

        foreach (var period in _smaWatchPeriods)
        {
            if (_smaWatchFiredFor.Contains(period)) continue;

            var sma = DailySma(closes, period, lastIdx);
            if (sma == null) continue; // not enough daily history yet for this period

            var above = livePrice > sma.Value;
            if (!_smaWatchHasBaseline.Contains(period))
            {
                // First evaluation after arming — just record which side we started on, no fire
                // (there's no "previous side" yet to have crossed FROM).
                _smaWatchHasBaseline.Add(period);
                _smaWatchLastSide[period] = above;
                continue;
            }

            if (_smaWatchLastSide[period] == above) continue; // same side — no cross yet
            _smaWatchLastSide[period] = above;

            _smaWatchFiredFor.Add(period);
            var direction = above ? "al alza" : "a la baja";
            // Same convention as the Piso/Techo system: a cross UP through the SMA means it was
            // acting as resistance (Techo) and just broke; a cross DOWN means it was acting as
            // support (Piso).
            var pisoTechoLabel = above ? "Techo" : "Piso";
            var caption = $"{_symbol} rompió el {pisoTechoLabel} {period} (Diario) {direction}";
            var eventDirection = above ? "Alza" : "Baja";
            EventLogStore.Append(_symbol, "Daily", "SmaCross", eventDirection, caption, livePrice, $"SMA{period}={sma.Value:F2}");
            OnSmaCrossEvent?.Invoke(caption);
        }
    }

    // Fires (smaValue) every time EvaluateDailyPmAndBb recomputes the Daily SMA20 (1h panel only) —
    // MultiChartForm relays this to all 3 panels (MarkDailyPmLineAsync), same "sibling relay"
    // pattern as the mirrored H-Lines, so the solid yellow "PM" reference line shows on every
    // panel, not just the one that computed it.
    public event Action<decimal>? OnDailyPmValueEvent;

    public async Task MarkDailyPmLineAsync(decimal price, long anchorFakeEpoch)
    {
        if (_webView.CoreWebView2 == null) return;
        var priceStr = price.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _webView.CoreWebView2.ExecuteScriptAsync($"markDailyPmLine({anchorFakeEpoch}, {priceStr});");
    }

    // Shows/hides the Daily "PM" (SMA20) solid yellow line — DailyChartForm's "D.PM" checkbox, per
    // explicit request. Same show/hide-only convention as SetBollingerEdgeMarkersVisibleAsync — the
    // underlying value keeps updating on every hourly close either way (EvaluateDailyPmAndBb),
    // this only toggles the draw.
    public async Task SetDailyPmLineVisibleAsync(bool show)
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"setDailyPmLineVisible({(show ? "true" : "false")});");
    }

    // Fires (period, smaValue) every time EvaluateDailyPmAndBb recomputes the Daily SMA40/100/200
    // (1h panel only) — generalized counterpart to OnDailyPmValueEvent above, but tab-Charts-only
    // (panel 1/2), per explicit request; unlike D.PM this is NOT relayed to panel 3.
    public event Action<int, decimal>? OnDailySmaLineValueEvent;

    // Same solid-line convention as MarkDailyPmLineAsync, colored to match that period's own SMA
    // (chart.html's smaColors) instead of always yellow — normally only one of these (plus D.PM) is
    // shown at a time, per explicit request.
    public async Task MarkDailySmaLineAsync(int period, decimal price, long anchorFakeEpoch)
    {
        if (_webView.CoreWebView2 == null) return;
        var priceStr = price.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _webView.CoreWebView2.ExecuteScriptAsync($"markDailySmaLine({period}, {anchorFakeEpoch}, {priceStr});");
    }

    // Fires (upper, lower) every time EvaluateDailyPmAndBb recomputes today's Daily Bollinger(20,2)
    // bands (1h panel only) — draws 2 white reference lines on panel 1, per explicit request, so
    // they're visually distinct from that panel's own (colored) Bollinger bands.
    public event Action<decimal, decimal>? OnDailyBollingerBandsValueEvent;

    public async Task MarkDailyBollingerBandsAsync(decimal upper, decimal lower, long anchorFakeEpoch)
    {
        if (_webView.CoreWebView2 == null) return;
        var upperStr = upper.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var lowerStr = lower.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _webView.CoreWebView2.ExecuteScriptAsync($"markDailyBollingerBands({anchorFakeEpoch}, {upperStr}, {lowerStr});");
    }

    public async Task SetDailySmaLineVisibleAsync(int period, bool show)
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"setDailySmaLineVisible({period}, {(show ? "true" : "false")});");
    }

    private async Task MarkDailyPuntoMedioAsync(bool bullish)
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"updateDailyPuntoMedio({(bullish ? "true" : "false")});");
    }

    private async Task MarkDailyBbAsync(bool open)
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"updateDailyBb({(open ? "true" : "false")});");
    }

    // Extrapolates the T-Line's price at any given time, not just between its 2 anchor points —
    // a trend line is meant to keep projecting forward. Falls back to p1 if the 2 points share
    // the same time (shouldn't happen — chart.html requires 2 distinct clicks).
    private static decimal TLineValueAt(long t1, decimal p1, long t2, decimal p2, long atTime)
    {
        if (t2 == t1) return p1;
        var slope = (p2 - p1) / (t2 - t1);
        return p1 + slope * (atTime - t1);
    }

    // Simple moving average of Close over the `period` candles ending at _closedCandles[endIndex].
    private decimal? Sma(int period, int endIndex)
    {
        if (endIndex < period - 1 || endIndex >= _closedCandles.Count) return null;
        decimal sum = 0;
        for (int i = endIndex - period + 1; i <= endIndex; i++)
            sum += _closedCandles[i].Close;
        return sum / period;
    }

    // Decides WHEN to evaluate the auto-drawn prev-day High/Low (see DrawPrevDayHiLoAsync),
    // called once right after this panel's historical fetch finishes loading:
    //   - At/after 9:30 AM ET: today's RTH opening price is already in `aggregated` — draw now.
    //   - Fifteen_Full before 9:30 (no blue pre-market line on this panel): use the last loaded
    //     candle's Close (most recent price available at open) — draw now.
    //   - Hourly15/Fifteen_RTH before 9:30: deferred to the first live pre-market tick, see
    //     Streamer_OnNewCandle — that's the moment the blue pre-market line itself first gets a
    //     price, per explicit request.
    private async Task EvaluatePrevDayHiLoAsync(List<CandleData> aggregated)
    {
        if (aggregated.Count == 0) return;

        var nowEastern = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone);
        if (nowEastern.TimeOfDay < new TimeSpan(9, 30, 0))
        {
            if (_mode == ChartPanelMode.Fifteen_Full)
                await DrawPrevDayHiLoAsync(aggregated, aggregated[^1].Close);
            return; // Hourly15/Fifteen_RTH: wait for the first pre-market tick instead.
        }

        var today = DateOnly.FromDateTime(nowEastern);
        var todaysFirstBar = aggregated
            .Where(c => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(c.Time, EasternZone)) == today)
            .OrderBy(c => c.Time)
            .FirstOrDefault();

        await DrawPrevDayHiLoAsync(aggregated, todaysFirstBar?.Open ?? aggregated[^1].Close);
    }

    // Finds the most recent day strictly before today with data in `candles`, and draws its
    // High/Low as red H-Lines (see markPrevDayHiLo in chart.html) — but only the side(s)
    // `referencePrice` hasn't already broken through (e.g. skips the High line on a gap-open
    // above yesterday's high). Fires at most once per chart open (see _drewPrevDayHiLo).
    private async Task DrawPrevDayHiLoAsync(List<CandleData> candles, decimal referencePrice)
    {
        if (_drewPrevDayHiLo || candles.Count == 0 || _webView.CoreWebView2 == null) return;

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone));
        var byDate = candles
            .Select(c => (Candle: c, Date: DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(c.Time, EasternZone))))
            .Where(x => x.Date < today)
            .ToList();
        if (byDate.Count == 0) return;

        var prevDate = byDate.Max(x => x.Date);
        var prevDayBars = byDate.Where(x => x.Date == prevDate).Select(x => x.Candle).ToList();

        var highBar = prevDayBars.OrderByDescending(c => c.High).First();
        var lowBar  = prevDayBars.OrderBy(c => c.Low).First();

        var drawHigh = referencePrice < highBar.High;
        var drawLow  = referencePrice > lowBar.Low;
        _drewPrevDayHiLo = true;
        OnPrevDayHiLoDebugEvent?.Invoke(
            $"{ModeLabel(_mode)}: prevDate={prevDate} high={highBar.High:F2} low={lowBar.Low:F2} ref={referencePrice:F2} drawHigh={drawHigh} drawLow={drawLow}");
        if (!drawHigh && !drawLow) return;

        // Must use the same "ET wall-clock digits disguised as UTC" epoch ToChartJson uses for
        // every candle sent to this chart (see FakeUtcEpochSeconds) — using the real UTC epoch
        // here, as this used to, put the H-Line's anchor time hours away from where that candle
        // actually sits in the chart's own (disguised) timeline, so timeToCoordinate found nothing
        // there and the line silently failed to render (intermittently "worked" only when the
        // mismatch happened to land near another real bar).
        static string TimeArg(CandleData c) => FakeUtcEpochSeconds(c.Time).ToString();
        static string PriceArg(decimal p) => p.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var highTimeJs  = drawHigh ? TimeArg(highBar) : "null";
        var highPriceJs = drawHigh ? PriceArg(highBar.High) : "null";
        var lowTimeJs   = drawLow ? TimeArg(lowBar) : "null";
        var lowPriceJs  = drawLow ? PriceArg(lowBar.Low) : "null";

        await _webView.CoreWebView2.ExecuteScriptAsync($"markPrevDayHiLo({highTimeJs}, {highPriceJs}, {lowTimeJs}, {lowPriceJs});");
    }

    // Dashed red reference line at the previous day's close — all 3 panels. Unlike the Hi/Lo
    // H-Lines above, this is a plain always-shown reference (no "already broken" check, no
    // premarket-timing deferral) — a built-in price line (see markPrevDayClose in chart.html), so
    // it's safe to call once per chart open with no extra state to track.
    //
    // Called with NO arguments on all 3 panels now — chart.html computes the anchor itself
    // directly from allCandles (findPrevDayLastCandle, RTH-filtered via isRthTime so the 15m
    // RTH+Overnight panel's overnight ticks don't count), which can never disagree with what's
    // actually rendered there. Every version of "anchored on the wrong candle" bug so far (a
    // phantom extra bucket at the 4pm boundary, HourlyCandleStore contamination, a stale "last
    // loaded candle" used as today before today's first tick landed, etc.) was really some panel's
    // own aggregation quietly drifting from what C# computed separately — removing the second
    // source of truth removes the whole bug class at once instead of chasing each new way it could
    // drift.
    private async Task DrawPrevDayCloseAsync()
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync("markPrevDayClose();");
    }

    // Loads the WebView2 + historical seed only — connecting/subscribing the shared streamer is
    // MultiChartForm's job (once for all 3 panels), not each panel's.
    private async Task LoadHistoryAsync()
    {
        try
        {
            await _webView.EnsureCoreWebView2Async();

            if (!_processFailedHandlerAttached)
            {
                _processFailedHandlerAttached = true;
                _webView.CoreWebView2.ProcessFailed += (s, e) =>
                {
                    if (_closing || _crashReloadInProgress) return;
                    _crashReloadInProgress = true;
                    DebugLog($"CoreWebView2.ProcessFailed: symbol={_symbol} mode={_mode} kind={e.ProcessFailedKind} reason={e.Reason} — reloading panel");
                    BeginInvoke(async () =>
                    {
                        try { await LoadHistoryAsync(); }
                        finally { _crashReloadInProgress = false; }
                    });
                };
            }

            var chartPath = Path.Combine(AppContext.BaseDirectory, "ChartAssets", "chart.html");
            var navDone = new TaskCompletionSource();
            _webView.CoreWebView2.NavigationCompleted += (s, args) =>
            {
                if (args.IsSuccess) navDone.TrySetResult();
            };

            // Cache-busting query string — WebView2's Chromium engine can serve a cached copy of
            // chart.html across window instances within the same app process since it's always
            // the exact same file:// URL, even after the file on disk changed. Appending the
            // file's last-write time makes every rebuild/deploy get its own distinct URL, forcing
            // a fresh read instead of a stale cached one.
            var chartUri = new Uri(chartPath).AbsoluteUri + $"?v={File.GetLastWriteTimeUtc(chartPath).Ticks}";
            _webView.CoreWebView2.Navigate(chartUri);
            await navDone.Task;

            // SMA 20/40/100/200 overlay — 1h panel (solid).
            if (_mode == ChartPanelMode.Hourly15)
            {
                await _webView.CoreWebView2.ExecuteScriptAsync("configureSmas([20,40,100,200]);");
                await _webView.CoreWebView2.ExecuteScriptAsync("enableSalto();"); // "1er Salto" label, 1h panel only
                await _webView.CoreWebView2.ExecuteScriptAsync("enableTrendReport();"); // trend text for the log
                // Counter-trend "Salto en Efecto" (chart.html evaluateCounterSalto) switched off on the 1h panel, per explicit request.
                // await _webView.CoreWebView2.ExecuteScriptAsync("enableCounterSalto();");
                await _webView.CoreWebView2.ExecuteScriptAsync("configureBollinger(20, 2);");

                // Light gray fill between the bands — same as panel 2 (15m RTH), per explicit request.
                await _webView.CoreWebView2.ExecuteScriptAsync("enableBollingerFill();");

                // Day dividers on by default (matches MultiChartForm's "Día" checkbox starting checked).
                await _webView.CoreWebView2.ExecuteScriptAsync("enableDayDividers();");

                // T-Line + vertical-arrow persistence (per symbol) — reload whatever was drawn in
                // a previous session so it reappears at the same point, and listen for new/
                // deleted/moved ones from now on so they get saved too.
                if (!_webMessageHandlerAttached)
                {
                    _webMessageHandlerAttached = true;
                    _webView.CoreWebView2.WebMessageReceived += CoreWebView2_WebMessageReceived;
                }

                await LoadSavedTLinesAsync();
                await LoadHoraRectsAsync();
                await LoadHoraCirclesAsync();

                var savedArrows = VerticalArrowStore.Load(_symbol);
                if (savedArrows.Count > 0)
                {
                    var arrowsJson = JsonSerializer.Serialize(savedArrows.Select(a => new { time = a.Time, price = a.Price, up = a.Up }));
                    await _webView.CoreWebView2.ExecuteScriptAsync($"loadArrows({arrowsJson});");
                }

                var savedRects = RectGrisStore.Load(_symbol);
                if (savedRects.Count > 0)
                {
                    var rectsJson = JsonSerializer.Serialize(savedRects.Select(r => new { t1 = r.T1, p1 = r.P1, t2 = r.T2, p2 = r.P2 }));
                    await _webView.CoreWebView2.ExecuteScriptAsync($"loadRectGris({rectsJson});");
                }
            }

            // Bollinger Bands (20, 2 std devs) — 15m RTH panel only (1h gets its own copy above).
            // Also listens for "strike_delete" (see below) — needed here too now that Stk lines
            // can be deleted from ANY of the 3 panels, not just 1h/RTH+Overnight.
            if (_mode == ChartPanelMode.Fifteen_RTH)
            {
                // SMA 20/40/100/200 overlay REMOVED, per explicit request — this panel only shows
                // its own BB (below) and the Piso/Techo dashed reference lines mirrored from panel 1
                // (MarkPisoTechoRefLineAsync), not a full SMA overlay. That was a regression from an
                // earlier session's change that added configureSmas(...) here; reverted.

                // Middle band (SMA20) drawn solid here (vs dashed on the 1h panel) — this IS part of
                // BB, stays.
                await _webView.CoreWebView2.ExecuteScriptAsync("configureBollinger(20, 2, true);");

                // White markers over the current upper/lower Bollinger band values, bounded to the
                // forming candle's width — same marker the Simulator already draws, per explicit
                // request extending it to the live app.
                await _webView.CoreWebView2.ExecuteScriptAsync("enableBollingerEdgeMarkers();");

                // Light gray fill between the bands — per explicit request, panel 2 (15m RTH) only.
                await _webView.CoreWebView2.ExecuteScriptAsync("enableBollingerFill();");
                if (!_quiet) // display only: no candle detail window, no saved drawings
                {
                    await _webView.CoreWebView2.ExecuteScriptAsync("configureCandleDetail(true);"); // double click on a candle -> its 1-minute candles

                    if (!_webMessageHandlerAttached)
                    {
                        _webMessageHandlerAttached = true;
                        _webView.CoreWebView2.WebMessageReceived += CoreWebView2_WebMessageReceived;
                    }

                    await LoadSavedTLinesAsync();
                }
            }

            // Pre-market blue line (1h and 15m RTH panels): only if the chart is opened before
            // 9:30 AM ET that day — anchored at today's actual session-open time (NOT "whatever
            // candle is currently last", which kept dragging the line rightward through RTH as new
            // candles formed — confirmed live, TSLA) and tracks live price until the market opens,
            // then freezes (see Streamer_OnNewCandle). Not persisted; a later re-open restarts the
            // whole thing.
            if (_mode == ChartPanelMode.Fifteen_RTH || _mode == ChartPanelMode.Hourly15)
            {
                var nowEastern = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone);
                var sessionOpenArg = GetTodaySessionOpenFakeEpoch();
                if (nowEastern.TimeOfDay < new TimeSpan(9, 30, 0))
                {
                    await _webView.CoreWebView2.ExecuteScriptAsync($"startPreMarketLine({sessionOpenArg});");
                }
                else if (s_preMarketLineState.TryGetValue($"{_symbol}_{_mode}", out var savedLine)
                         && savedLine.Date == DateOnly.FromDateTime(nowEastern))
                {
                    // Reopened mid-RTH-session: redraw the line/text exactly as frozen at market
                    // open instead of losing them (see s_preMarketLineState's comment).
                    var savedExposedArg = savedLine.Exposed switch
                    {
                        BollingerDirection.Above => "'above'",
                        BollingerDirection.Below => "'below'",
                        _ => "null"
                    };
                    await _webView.CoreWebView2.ExecuteScriptAsync($"startPreMarketLine({sessionOpenArg});");
                    await _webView.CoreWebView2.ExecuteScriptAsync(
                        $"updatePreMarketLine({savedLine.Price.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {savedExposedArg});");
                }
            }

            // All-Time High reference line — all 3 panels, loaded from disk if this symbol has one
            // saved yet (see AllTimeHighStore).
            var savedAth = AllTimeHighStore.Load(_symbol);
            if (savedAth != null)
            {
                _athValue = savedAth.Value.Value;
                await _webView.CoreWebView2.ExecuteScriptAsync(
                    $"markAllTimeHigh({savedAth.Value.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)});");
            }

            // Gray shading for overnight/weekend gaps — only on the 15m RTH+Overnight panel.
            // Also listens for "dzsz" messages (Demand Zone rebote detection, see
            // EvaluateDemandZoneRebounds) — this panel is the only one with DZ/SZ enabled.
            if (_mode == ChartPanelMode.Fifteen_Full)
            {
                await _webView.CoreWebView2.ExecuteScriptAsync("configureOvernightBands();");
                if (!_webMessageHandlerAttached)
                {
                    _webMessageHandlerAttached = true;
                    _webView.CoreWebView2.WebMessageReceived += CoreWebView2_WebMessageReceived;
                }
            }

            // Default zoom on open: 1h panel shows the last 10 days, the 15m RTH+Overnight panel
            // shows the last 3 — full history is still loaded underneath for SMA/Bollinger, this
            // only limits the initial visible window (user can still scroll/zoom out manually).
            var visibleDays = _mode == ChartPanelMode.Hourly15 ? 10 : _quiet ? 2 : 3;
            await _webView.CoreWebView2.ExecuteScriptAsync($"configureVisibleDays({visibleDays});");

            // Panel 2 (15m RTH) only, per explicit request: shows a fixed bar count initially
            // (instead of the calendar-day zoom above) — whether the chart is opened premarket or
            // already mid-RTH — then a fixed sliding window of that same width keeps following new
            // candles as they form live, no jarring resize between the two. 2.5 RTH trading days *
            // 26 bars/day (6.5h session / 15min) = 65 bars. See configureRthSlideWindow/
            // configureInitialBarCount in chart.html.
            if (_mode == ChartPanelMode.Fifteen_RTH)
            {
                if (!_quiet) // display only: the last 2 calendar days (configureVisibleDays above), not a fixed bar count
                {
                    await _webView.CoreWebView2.ExecuteScriptAsync("configureInitialBarCount(65);");
                    await _webView.CoreWebView2.ExecuteScriptAsync("configureRthSlideWindow(65);");
                }
                await _webView.CoreWebView2.ExecuteScriptAsync("setHideAxisHours(true);"); // panel 2: only the date at 9:30 on the time axis (hover still shows the hour)
                if (BbVolEnabled && !_quiet) // "Saliendo de Bollinger con Volatilidad": the arrows come back from the disk, the live candle fires new ones
                {
                    await _webView.CoreWebView2.ExecuteScriptAsync($"enableBbVol({(BbVolSettingsStore.Visible ? "true" : "false")});");
                    await _webView.CoreWebView2.ExecuteScriptAsync($"setBbVolSignals({BbVolSignalStore.LoadRecentJson(_symbol)});");
                }
            }

            // Schwab's pricehistory only accepts period = 1,2,3,4,5,10 for periodType=day.
            // 1h panel shows the full 10 days; the two 15m panels show the last 3 days.
            var requestDays = _mode == ChartPanelMode.Hourly15 ? 10 : 3;
            var history = await _historyClient.GetHistoricalCandlesAsync(_symbol, requestDays);
            if (history.Count > 0)
            {
                var filtered = CandleAggregation.FilterSession(history, _rthOnly);
                _rawHistory = filtered; // cached so ToggleIntervalAsync can re-aggregate without re-fetching

                // 1h panel: first bucket of the session is 9:30-10:00, every one after that is
                // aligned to the clock hour (10-11, 11-12, ...) instead of floating 60-min offsets
                // from 9:30 — the two 15m panels keep the regular fixed-interval bucketing.
                var aggregated = _mode == ChartPanelMode.Hourly15
                    ? CandleAggregation.AggregateToHourlyRthBuckets(filtered)
                    : CandleAggregation.AggregateToInterval(filtered, _intervalMinutes, _rthOnly);

                // 1h panel: persist today's fetch to disk and merge with everything saved from
                // previous sessions, so SMA 100/200 can accumulate beyond Schwab's 10-day limit.
                // ReplaceDates (not AppendIfMissing) because these bars use the new hour-aligned
                // bucketing above — for any day covered by this fetch, it replaces whatever was
                // already stored for that day instead of merging by exact Time, so old bars from
                // the previous (9:30-anchored) bucketing don't linger alongside the new ones.
                if (_mode == ChartPanelMode.Hourly15 && aggregated.Count > 0)
                {
                    HourlyCandleStore.ReplaceDates(_symbol, aggregated);
                    aggregated = HourlyCandleStore.Load(_symbol);
                    // Disabled on request (nothing deleted): the daily bounce analysis ("Análisis Diario: Rebote ... en Diario" label, log line,
                    // event-log entry). Uncomment to bring it back.
                    // EvaluateDailyBounce(aggregated);

                    // "D.PM"/"BB" (Daily) — normally only recomputed on this panel's own hourly
                    // candle close (live), which never happens premarket/weekend/before the first
                    // close of the day, leaving the label blank until then. Fire once here too,
                    // right after loading, using the last known close (most recent hourly bar) as
                    // a stand-in for "today's live price" — per explicit request, so something
                    // shows immediately on open regardless of market hours, even if it's slightly
                    // stale until the first real live tick/candle close corrects it.
                    EvaluateDailyPmAndBb(aggregated[^1].Close);

                    // "SMA Watch" — replay whatever was armed in a previous session (via
                    // DailyChartForm, possibly with that window closed since) so monitoring
                    // resumes as soon as this live panel opens, per explicit request.
                    foreach (var period in SmaDailyWatchStore.Load(_symbol))
                        SetSmaCrossWatch(period, true);
                }

                if (aggregated.Count > 0)
                {
                    await RunScriptAsync("loadHistory", aggregated);
                    // Seed the live aggregator with the last historical bucket so the first live
                    // tick extends it correctly instead of starting a spurious new one.
                    var last = aggregated[^1];
                    if (_mode == ChartPanelMode.Hourly15)
                    {
                        _liveBucketIndex = CandleAggregation.HourlyRthBucketKey(last.Time);
                    }
                    else
                    {
                        _liveAnchor      = CandleAggregation.BucketAnchor(new[] { last }, _rthOnly);
                        _liveBucketIndex = CandleAggregation.BucketIndex(last.Time, _liveAnchor, _intervalMinutes);
                    }
                    _liveBucket      = last;

                    // Seed Cross-SMA monitoring's closed-candle history — everything fetched here
                    // is already closed (it's historical data); the live aggregator (above) owns
                    // the currently-forming candle separately.
                    if (_mode == ChartPanelMode.Hourly15)
                    {
                        _closedCandles.Clear();
                        _closedCandles.AddRange(aggregated);

                        await EvaluatePisoTechoOnce();

                        // Yesterday's LAST hourly candle (15:00-16:00) never gets a same-day
                        // follow-up tick to close it live (see Streamer_OnNewCandle's sameDay
                        // check) — evaluate it once here instead, on open, same idea as
                        // EvaluateDailyBounce. Only for a PRIOR day's bar — if this instance is
                        // reopened mid-session, the last bar is today's and already got evaluated
                        // live when it originally closed, so re-checking it here would just be a
                        // duplicate (and, for the T-Line signal, a duplicate Telegram push).
                        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone));
                        var lastBarDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(last.Time, EasternZone));
                        if (lastBarDate < today)
                        {
                            EvaluateTLineSignal(last);
                            EvaluatePisoTechoWatches(last);
                        }
                    }
                    else if (_mode == ChartPanelMode.Fifteen_RTH)
                    {
                        // Own closed-candle history for this panel's Bollinger-widening watch
                        // (EvaluateVolatilityOpening) — armed externally by MultiChartForm when the
                        // 1h panel resolves a Cruce en Techo.
                        _closedCandles.Clear();
                        _closedCandles.AddRange(aggregated);

                        // Same "prior-day last bar never gets a live follow-up tick to close it"
                        // catch-up Hourly15 does above, now that this panel evaluates its own
                        // T-Lines independently too.
                        var todayRth = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone));
                        var lastBarDateRth = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(last.Time, EasternZone));
                        if (lastBarDateRth < todayRth && !_quiet)
                            EvaluateTLineSignal(last);
                    }

                    // "PM"/"BB" (hourly) — normally only recomputed on a live tick
                    // (Streamer_OnNewCandle/UpdateLivePriceFromExternalSource), which never fires
                    // outside market hours (weekends, or premarket before the feed's first tick) —
                    // leaving the labels blank until then. Fire once here too, using the last
                    // closed candle's own close as a stand-in for "live price", same fix as
                    // "D.PM"/"BB" (Daily) above, per explicit request.
                    if ((_mode == ChartPanelMode.Hourly15 || _mode == ChartPanelMode.Fifteen_RTH) && !_quiet)
                    {
                        EvaluatePuntoMedioSlope();
                        EvaluateBollingerWideningLabel(last.Close);
                    }

                    await EvaluatePrevDayHiLoAsync(aggregated);
                    await DrawPrevDayCloseAsync();
                    if (!_quiet) await ReplayPersistedEntryMarkersAsync();
                }
            }
        }
        catch (Exception ex)
        {
            if (_closing) return;
            MessageBox.Show($"Could not load the live chart for {_symbol} ({ModeLabel(_mode)}):\n\n{ex.Message}",
                "Live Chart Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // Every 1-minute tick from the shared streamer lands here for all 3 panels. Each panel
    // decides independently whether the tick belongs to its current bucket (extend it) or starts
    // a new one (append) — this is what lets one WebSocket connection feed 3 different intervals.
    // Fires for every raw 1-minute tick this panel receives, regardless of session filtering —
    // used by MultiChartForm to show a live "time — price" readout above the 15m RTH+Overnight
    // panel. Eastern wall-clock time, same conversion used everywhere else in this class.
    public event Action<DateTime, decimal>? OnLiveTick;

    // Wall-clock (ET) time + spot price of the last websocket message received, drawn in the
    // chart's bottom-right corner (chart.html setLastTickTime) so a lagging/dead stream — and what
    // it last saw — is visible. Throttled to once per distinct (time, price) pair, so same-second
    // repeats with no price change don't spam ExecuteScriptAsync.
    private string _lastArrivalShown = "";
    private void ShowWebsocketArrivalTime(decimal price)
    {
        if (_mode == ChartPanelMode.Hourly15) return; // per explicit request: panel 1 (1h) doesn't show it
        var time = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone).ToString("HH:mm:ss");
        var text = $"{time}    {price:F2}";
        if (text == _lastArrivalShown) return;
        _lastArrivalShown = text;
        // Streamer_OnNewCandle runs on the streamer's background thread — CoreWebView2 can only be
        // accessed from the UI thread (confirmed live: threw on every tick, silently aborting the
        // rest of Streamer_OnNewCandle before it ever reached the premarket-line update below).
        if (_closing || !IsHandleCreated) return;
        BeginInvoke(() =>
        {
            if (_closing || IsDisposed) return;
            var core = _webView?.CoreWebView2;
            if (core != null) _ = core.ExecuteScriptAsync($"setLastTickTime('{text}');");
        });
    }

    // Everything the pre-market price drives on the 1h and 15m RTH panels — the blue line, its
    // "Expuesto" text, the live Piso/Techo validation, the "BB" widening label and the prev-day
    // High/Low lines. Fed by BOTH the 1-minute CHART_EQUITY bars (Streamer_OnNewCandle) and the
    // LEVELONE_EQUITIES ticks (Streamer_OnLevelOneTick): Schwab sends the bars only sporadically
    // before ~7-8:30 AM (first one of the day: 07:01 / 08:29 / 08:40 on recent days) while ticks
    // arrive every second, so with bars alone the line stayed missing for the first part of the
    // morning. Callers have already checked mode and that it is before 9:30 ET.
    private void ApplyPreMarketPrice(decimal price, DateTime eastern)
    {
        if (_closing || !IsHandleCreated) return; // BeginInvoke below needs a live handle

        // Blue premarket line as an extra live validation of Piso/Techo, ahead of the
        // 9:30 open check — see ValidatePisoTechoAgainstLivePrice.
        if (_mode == ChartPanelMode.Hourly15) ValidatePisoTechoAgainstLivePrice(price);

        // "BB" next to "PM" — also live during premarket now (previously only evaluated
        // once RTH ticks started forming today's bucket), so a trader watching premarket
        // already sees whether the bands are opening before the open, not just after.
        if (!_quiet) EvaluateBollingerWideningLabel(price);

        // "Expuesto" text next to the blue premarket line itself — this panel's OWN
        // Bollinger(20,2) band (not the 3-chart combo check MultiChartForm does elsewhere):
        // above the line if price already broke the upper band, below it if it broke the
        // lower one, hidden otherwise.
        var exposedDir = GetBollingerDirection(price);
        var exposedArg = exposedDir switch
        {
            BollingerDirection.Above => "'above'",
            BollingerDirection.Below => "'below'",
            _ => "null"
        };
        if (!_quiet) s_preMarketLineState[$"{_symbol}_{_mode}"] = (DateOnly.FromDateTime(eastern), price, exposedDir); // shared with panel 2 of the same symbol

        BeginInvoke(async () =>
        {
            if (_webView.CoreWebView2 == null) return;
            await _webView.CoreWebView2.ExecuteScriptAsync(
                $"updatePreMarketLine({price.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {exposedArg});");

            // First pre-market tick this session (and only the first — DrawPrevDayHiLoAsync
            // is itself once-only) is also this panel's first real "current price", so
            // that's the moment the auto-drawn prev-day High/Low red lines get evaluated —
            // deferred here instead of at chart-open per explicit request ("que se dibuje
            // luego que se muestre la línea azul de precio premarket").
            await DrawPrevDayHiLoAsync(_rawHistory, price);
        });

        // Only from the 1h panel (fires on every premarket tick, not just the first) —
        // MultiChartForm re-evaluates the "Expuesto en 3 charts" Bollinger check from here.
        if (_mode == ChartPanelMode.Hourly15) OnPreMarketPriceUpdated?.Invoke(price);
    }

    // ---- Candle buckets: a Level 1 tick decides which candle it belongs to, by its own trade time ----
    // The 1-minute CHART_EQUITY bar of minute m is delivered AFTER m ends, so letting bars alone open
    // each new 15m/1h candle made the candle at 9:45:34 still the 9:30 one (ticks of 9:45 were folded
    // into it) and the new candle only appeared once the 9:45 bar arrived at ~9:46:00. Now the first tick
    // at/after the boundary closes the forming candle (it keeps exactly the ticks before the boundary)
    // and opens the next; bars only reconcile (official High/Low/Close, the bucket's first-minute Open).
    private DateTime _lastTickUtc = DateTime.MinValue; // trade time of the newest tick applied to _liveBucket

    // Start of the bucket `index` (UTC) — what both ticks and bars use as the candle's Time, so the
    // chart's upsert-by-time never sees two different keys for the same candle.
    private DateTime LiveBucketStartUtc(long index, DateTime eventUtc)
    {
        if (_mode == ChartPanelMode.Hourly15) return CandleAggregation.HourlyRthBucketStartUtc(eventUtc);
        var startEastern = _liveAnchor.AddMinutes(index * _intervalMinutes);
        return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(startEastern, DateTimeKind.Unspecified), EasternZone);
    }

    // Closes the forming candle (every per-mode evaluation that used to live inline in
    // Streamer_OnNewCandle) and opens the one for `index`, seeded with the given prices.
    private void RollLiveBucket(long index, DateTime eventUtc, DateTime eastern,
        decimal open, decimal high, decimal low, decimal close, out bool hourlyNewDayFirstBucket)
    {
        hourlyNewDayFirstBucket = false;
        if (_liveBucket == null) return;

        if (_mode == ChartPanelMode.Hourly15)
        {
            _closedCandles.Add(_liveBucket);
            EvaluateDailyPmAndBb(close); // "D.PM"/"BB" — recomputed once per hourly close, see method comment

            // At market open the first live event of the day always looks like "a new bucket" compared
            // to whatever _liveBucket was seeded with from history (LoadHistoryAsync seeds it with
            // YESTERDAY's last hourly bar), and that seeded bucket already closed yesterday — it must NOT
            // be evaluated again just because today's session started (that fired T-Line events at ~9:31
            // using yesterday's stale close). Only evaluate when the outgoing bucket is from the SAME
            // trading day as the new one (HourlyRthBucketKey = dayNumber*100+slot).
            var sameDay = _liveBucketIndex is { } prevIndex && prevIndex / 100 == index / 100;
            if (sameDay)
            {
                EvaluateTLineSignal(_liveBucket);
                EvaluatePisoTechoWatches(_liveBucket);

                // The Piso/Techo reference line (15m RTH/RTH+Overnight panels) tracks the live SMA, not
                // just its pre-market snapshot — re-fire with each period's CURRENT value on every closed
                // candle so MultiChartForm redraws it in place.
                FirePisoTechoLevelReady(20, s_pisoTechoResult20);
                FirePisoTechoLevelReady(40, s_pisoTechoResult40);
                FirePisoTechoLevelReady(100, s_pisoTechoResult100);
                FirePisoTechoLevelReady(200, s_pisoTechoResult200);
            }
            else
            {
                // This transition IS today's market open — `open` is the RTH opening price.
                ValidatePisoTechoAgainstOpen(open);
                FinalizePreMarketLineAtOpen(open, eastern);
                hourlyNewDayFirstBucket = true;
            }
        }
        else if (_mode == ChartPanelMode.Fifteen_Full)
        {
            EvaluateDemandZoneRebounds(_liveBucket);
            EvaluateSupplyZoneRebounds(_liveBucket);

            // Fires on EVERY closed 15m candle while armed — MultiChartForm captures+pushes the
            // combined 3-chart snapshot each time.
            if (_autoZonePushArmed) OnAutoZonePushTickEvent?.Invoke(_liveBucket);
        }
        else if (_mode == ChartPanelMode.Fifteen_RTH)
        {
            _closedCandles.Add(_liveBucket);
            if (!_quiet) EvaluateTLineSignal(_liveBucket);
        }

        _liveBucketIndex = index;
        _liveBucket = new CandleData { Time = LiveBucketStartUtc(index, eventUtc), Open = open, High = high, Low = low, Close = close };
    }

    // A bar of the bucket now forming. Adds its official extremes; its Open replaces the tick-derived
    // one when it is the bucket's first minute; its Close only when no newer tick exists already.
    private void ReconcileLiveBucketWithBar(CandleData bar, DateTime barEastern)
    {
        if (_liveBucket == null) return;
        _liveBucket.High = Math.Max(_liveBucket.High, bar.High);
        _liveBucket.Low  = Math.Min(_liveBucket.Low, bar.Low);
        if (bar.Time == _liveBucket.Time)
        {
            _liveBucket.Open = bar.Open;
            // The session's first bucket: its official open is the real RTH open — redraw the blue line there.
            if (barEastern.TimeOfDay == new TimeSpan(9, 30, 0) && _mode != ChartPanelMode.Fifteen_Full)
                FinalizePreMarketLineAtOpen(bar.Open, barEastern);
        }
        if (bar.Time.AddMinutes(1) > _lastTickUtc) _liveBucket.Close = bar.Close;
    }

    private int BucketLengthMinutes(DateTime bucketStartUtc)
    {
        if (_mode != ChartPanelMode.Hourly15) return _intervalMinutes;
        return TimeZoneInfo.ConvertTimeFromUtc(bucketStartUtc, EasternZone).TimeOfDay == new TimeSpan(9, 30, 0) ? 30 : 60;
    }

    // Late bar for a candle a tick already closed: official High/Low always, Open if it is the first
    // minute, Close if it is the last minute. Re-sent through resetToNewDayCandle (upsert + full
    // re-render) because series.update() cannot touch a bar older than the last one.
    private void ReconcileClosedBucketWithBar(CandleData bar, long index)
    {
        if (_mode == ChartPanelMode.Fifteen_Full || _closedCandles.Count == 0) return;
        var start = LiveBucketStartUtc(index, bar.Time);
        CandleData? closed = null;
        for (var i = _closedCandles.Count - 1; i >= 0 && i >= _closedCandles.Count - 4; i--)
            if (_closedCandles[i].Time == start) { closed = _closedCandles[i]; break; }
        if (closed == null) return;

        var changed = false;
        if (bar.High > closed.High) { closed.High = bar.High; changed = true; }
        if (bar.Low < closed.Low) { closed.Low = bar.Low; changed = true; }
        if (bar.Time == start && closed.Open != bar.Open) { closed.Open = bar.Open; changed = true; }
        if (bar.Time.AddMinutes(1) >= start.AddMinutes(BucketLengthMinutes(start)) && closed.Close != bar.Close)
        {
            closed.Close = bar.Close; changed = true;
        }
        if (!changed || _closing || !IsHandleCreated) return;

        var copy = new CandleData { Time = closed.Time, Open = closed.Open, High = closed.High, Low = closed.Low, Close = closed.Close };
        BeginInvoke(async () => await RunScriptAsync("resetToNewDayCandle", copy));
    }

    private void Streamer_OnNewCandle(string symbol, CandleData candle)
    {
        if (symbol != _symbol) return; // one shared connection carries all 4 tickers — ignore ticks for the others
        if (_closing || !IsHandleCreated) return;
        RestoreHeaderIfWasDisconnected();

        var eastern = TimeZoneInfo.ConvertTimeFromUtc(candle.Time, EasternZone);
        if (!_quiet)
        {
            ShowWebsocketArrivalTime(candle.Close);
            OnLiveTick?.Invoke(eastern, candle.Close);
            EvaluatePuntoMedioSlope(); // premarket + RTH alike, see method comment
            EvaluateLastHourCandleBeforeCloseIfNeeded(eastern);
            EvaluateAllTimeHighLive(candle.Close, eastern); // all 3 panels, premarket + RTH alike
            if (_mode == ChartPanelMode.Fifteen_RTH && eastern.TimeOfDay >= new TimeSpan(9, 30, 0))
                ArmVolatilityOpeningWatchDefault();
            if (_mode == ChartPanelMode.Fifteen_RTH && eastern.TimeOfDay < new TimeSpan(9, 30, 0))
                PremarketCandles.OnBar(_symbol, candle); // for the ToS Imagen window
        }
        if (_rthOnly && (eastern.TimeOfDay < new TimeSpan(9, 30, 0) || eastern.TimeOfDay > new TimeSpan(16, 0, 0)))
        {
            // Pre-market tick on the 1h/15m RTH panels — doesn't form a candle, but feeds the blue
            // pre-market line (if startPreMarketLine was called when this panel opened). Once
            // 9:30 AM ET hits this branch stops firing for that reason, which is what freezes the
            // line in place with no extra "freeze" logic needed.
            if ((_mode == ChartPanelMode.Fifteen_RTH || _mode == ChartPanelMode.Hourly15) && eastern.TimeOfDay < new TimeSpan(9, 30, 0))
                ApplyPreMarketPrice(candle.Close, eastern);
            return; // outside this panel's session — ignore the tick entirely
        }

        if (_mode == ChartPanelMode.Fifteen_RTH && !_quiet)
        {
            _minuteStore.OnBar(candle); // official 1-minute bar -> candle-detail window
            RaiseMinuteCandlesChanged();
        }

        // Fallback for the deferred draw above: if this panel was opened before 9:30 but the first
        // live tick it actually received already landed at/after 9:30 (connection/subscription race
        // — premarket window missed entirely), DrawPrevDayHiLoAsync above never fired. Catch it here
        // on the first RTH tick instead — still a no-op if it already fired (see _drewPrevDayHiLo).
        if ((_mode == ChartPanelMode.Fifteen_RTH || _mode == ChartPanelMode.Hourly15) && !_drewPrevDayHiLo)
        {
            var price = candle.Close;
            BeginInvoke(async () => await DrawPrevDayHiLoAsync(_rawHistory, price));
        }

        var isHourly = _mode == ChartPanelMode.Hourly15;

        // Set true below when this tick starts the FIRST hourly bucket of a new day (today's
        // market open) — that new bucket's Time is hours away from the seeded bucket's (yesterday's
        // last hourly bar), and candleSeries.update()'s incremental path doesn't handle that gap
        // correctly (visually "stretches" the bar) — same issue Fifteen_RTH's resetToNewDayCandle
        // was added for. Routes the send below to that same full-rerender path instead of the
        // normal incremental updateLastCandle.
        var isHourlyNewDayFirstBucket = false;

        if (_liveBucket == null)
        {
            if (isHourly)
            {
                _liveBucketIndex = CandleAggregation.HourlyRthBucketKey(candle.Time);
                var start = CandleAggregation.HourlyRthBucketStartUtc(candle.Time);
                _liveBucket = new CandleData { Time = start, Open = candle.Open, High = candle.High, Low = candle.Low, Close = candle.Close };
            }
            else
            {
                _liveAnchor      = eastern.Date.AddHours(_rthOnly ? 9 : 0).AddMinutes(_rthOnly ? 30 : 0);
                _liveBucketIndex = CandleAggregation.BucketIndex(candle.Time, _liveAnchor, _intervalMinutes);
                _liveBucket      = new CandleData { Time = candle.Time, Open = candle.Open, High = candle.High, Low = candle.Low, Close = candle.Close };
            }
        }
        else
        {
            // 15m RTH panel only: _liveAnchor is only ever set once — either at market open
            // (_liveBucket == null branch, above) or when LoadHistoryAsync seeds _liveBucket from
            // history — and never refreshed after that. BucketIndex's day-boundary separation
            // (24h = an exact multiple of any interval that divides it) should still work off a
            // stale anchor in theory, but in practice this was observed merging yesterday's last
            // seeded bucket straight into today's first live tick (a single candle spanning both
            // days' prices). Rather than trust that index math, explicitly reset for a new
            // calendar day here — unambiguous, and guarantees today's RTH candles are built
            // purely from today's live ticks, never carrying over any part of a prior day's bar.
            if (_mode == ChartPanelMode.Fifteen_RTH && _liveBucket != null)
            {
                var liveBucketDate = TimeZoneInfo.ConvertTimeFromUtc(_liveBucket.Time, EasternZone).Date;
                DebugLog($"day-reset check: symbol={_symbol} tickTime={eastern:yyyy-MM-dd HH:mm:ss} liveBucketTime={liveBucketDate:yyyy-MM-dd} willReset={eastern.Date != liveBucketDate}");
                if (eastern.Date != liveBucketDate)
                {
                    _liveAnchor      = eastern.Date.AddHours(9).AddMinutes(30);
                    _liveBucketIndex = CandleAggregation.BucketIndex(candle.Time, _liveAnchor, _intervalMinutes);
                    _liveBucket      = new CandleData { Time = candle.Time, Open = candle.Open, High = candle.High, Low = candle.Low, Close = candle.Close };
                    var freshBucket = _liveBucket;
                    _pmCrossLastSide = null; // new session — don't compare today's first tick against yesterday's last known side
                    _pmCrossLastFiredAt = null;
                    FinalizePreMarketLineAtOpen(candle.Open, eastern);
                    BeginInvoke(async () => await RunScriptAsync("resetToNewDayCandle", freshBucket));
                    return;
                }
            }

            var index = isHourly
                ? CandleAggregation.HourlyRthBucketKey(candle.Time)
                : CandleAggregation.BucketIndex(candle.Time, _liveAnchor, _intervalMinutes);
            var currentBucketIndex = _liveBucketIndex ?? long.MinValue;
            if (index > currentBucketIndex)
            {
                // Fallback only: normally a Level 1 tick has already rolled the bucket at its exact
                // boundary (see UpdateLivePriceFromExternalSource), so this bar finds the bucket open.
                // Reached when no tick opened it (ticks absent, or the feed was down across the boundary).
                RollLiveBucket(index, candle.Time, eastern, candle.Open, candle.High, candle.Low, candle.Close, out isHourlyNewDayFirstBucket);
            }
            else if (index == currentBucketIndex)
            {
                ReconcileLiveBucketWithBar(candle, eastern);
            }
            else
            {
                // A bar of a bucket that a tick has ALREADY closed (the last minute of a candle is
                // delivered after the boundary): fold its official High/Low/Close into that closed candle.
                ReconcileClosedBucketWithBar(candle, index);
                return; // an old bar says nothing about the candle now forming
            }
        }

        var toSend = _liveBucket;
        var jsFunction = isHourlyNewDayFirstBucket ? "resetToNewDayCandle" : "updateLastCandle";
        BeginInvoke(async () => await RunScriptAsync(jsFunction, toSend));

        if (_quiet) { }
        else if (_mode == ChartPanelMode.Fifteen_RTH)
        {
            EvaluateVolatilityOpening(candle.Close);
            EvaluateBollingerWideningLabel(candle.Close);
            EvaluateSpotOutsideBollinger(candle.Close);
            EvaluatePmCross(candle.Close);
        }
        else if (_mode == ChartPanelMode.Hourly15)
        {
            // EvaluatePisoTechoGapLive(candle.Close);
            EvaluateBollingerWideningLabel(candle.Close);
            EvaluateSmaCrossWatches(candle.Close);
        }
    }

    // Real-time last-price update (LEVEL_ONE_EQUITIES, much higher frequency than CHART_EQUITY's
    // 1-minute bars) — subscribed in Form1.SetUpLiveFeedAsync, feeds the currently-forming
    // candle's Close (see UpdateLivePriceFromExternalSource) on every tick instead of waiting a
    // full minute for the next CHART_EQUITY bar. ShowWebsocketArrivalTime here (not just in
    // Streamer_OnNewCandle) is what makes the bottom-right "last arrival" label track this
    // higher-frequency feed once it's flowing, per explicit request.
    private decimal _lastPreMarketTickPrice;

    private void Streamer_OnLevelOneTick(string symbol, decimal price, DateTime utcTime)
    {
        if (symbol != _symbol) return;
        if (!_quiet) ShowWebsocketArrivalTime(price);
        if (!_quiet) TrackRthCandleClose(utcTime);   // panel 2 only, ticks only
        // Pre-market tick on the 1h / 15m RTH panels: feeds the blue line etc. (see ApplyPreMarketPrice).
        // Only when the price changed — ticks come every second, most repeat the last trade.
        if (_mode == ChartPanelMode.Fifteen_RTH || _mode == ChartPanelMode.Hourly15)
        {
            var tickEastern = TimeZoneInfo.ConvertTimeFromUtc(utcTime, EasternZone);
            if (_mode == ChartPanelMode.Fifteen_RTH && !_quiet && tickEastern.TimeOfDay < new TimeSpan(9, 30, 0))
                PremarketCandles.OnTick(_symbol, utcTime, price); // every tick, for the ToS Imagen window
            if (tickEastern.TimeOfDay < new TimeSpan(9, 30, 0) && price != _lastPreMarketTickPrice)
            {
                _lastPreMarketTickPrice = price;
                ApplyPreMarketPrice(price, tickEastern);
            }
        }
        // DISABLED: the Bollinger momentum events (Validación / Toque) are switched off — no detector, no log 2 lines. Uncomment together
        // with the OnBbMomentumEvent handler in TwoPanelChartsControl to bring them back.
        // FeedBbMomentum(price, utcTime); // panel 2 only, ticks only
        UpdateLivePriceFromExternalSource(price, utcTime, decidesBucket: true);
    }

    // Every ~6s options-chain poll cycle also carries a fresh SpotPrice (Form1's own REST polling,
    // completely separate from the streaming feed) — a fallback for whenever LEVEL_ONE_EQUITIES
    // ticks are sparse/absent for this symbol, so the currently-forming candle still tracks
    // something closer to real-time than waiting a full minute for the next CHART_EQUITY bar.
    public void FeedPollingPrice(decimal price, DateTime utcTime) => UpdateLivePriceFromExternalSource(price, utcTime);

    // Only ever adjusts the CURRENTLY-forming bucket's Close (and extends High/Low if the tick
    // exceeds them) — CHART_EQUITY still owns bucket boundaries and Open, so this can't desync
    // from it, it just makes the live price shown track more recent data than waiting for the
    // next full CHART_EQUITY bar. Shared by both possible sources (LEVEL_ONE_EQUITIES ticks and
    // Form1's options-chain polling) so there's exactly one place this logic lives.
    private void UpdateLivePriceFromExternalSource(decimal price, DateTime utcTime, bool decidesBucket = false)
    {
        if (_closing || !IsHandleCreated) return;
        RestoreHeaderIfWasDisconnected();

        var eastern = TimeZoneInfo.ConvertTimeFromUtc(utcTime, EasternZone);
        if (!_quiet)
        {
        OnLiveTick?.Invoke(eastern, price); // fires regardless of session/bucket state, same as Streamer_OnNewCandle
        EvaluatePuntoMedioSlope(); // premarket + RTH alike, see method comment
        EvaluateLastHourCandleBeforeCloseIfNeeded(eastern);
        EvaluateAllTimeHighLive(price, eastern); // all 3 panels, premarket + RTH alike
        if (_mode == ChartPanelMode.Fifteen_RTH && eastern.TimeOfDay >= new TimeSpan(9, 30, 0))
            ArmVolatilityOpeningWatchDefault();
        if (eastern.TimeOfDay < new TimeSpan(9, 30, 0)) EvaluateBollingerWideningLabel(price); // "BB" live during premarket too
        }
        // "Spot fuera de BB" (red label, panel 2): any hour, not only inside the session — the in-session ticks reach it further down, but this panel ignores
        // premarket / after-hours ticks there, so those are evaluated here (same bands, same rule).
        if (_mode == ChartPanelMode.Fifteen_RTH && !_quiet && (eastern.TimeOfDay < new TimeSpan(9, 30, 0) || eastern.TimeOfDay > new TimeSpan(16, 0, 0)))
            EvaluateSpotOutsideBollinger(price);
        if (_mode == ChartPanelMode.Fifteen_RTH && !_quiet) EvaluatePLineCross(price); // panel 2 only, see TogglePLineModeAsync
        if (_mode == ChartPanelMode.Fifteen_RTH && !_quiet) EvaluateWickTrigger(price); // panel 2 only, see OnWickTriggerEvent

        if (_liveBucket == null) return; // no bucket open yet — CHART_EQUITY seeds the first one
        if (_rthOnly && (eastern.TimeOfDay < new TimeSpan(9, 30, 0) || eastern.TimeOfDay > new TimeSpan(16, 0, 0)))
            return; // outside this panel's session — ignore the tick entirely

        // Same day-reset guard Streamer_OnNewCandle has — this method (Form1's ~6s polling feed,
        // via FeedPollingPrice) had NONE, and could reach here first if a polling tick lands right
        // at 9:30 before the WebSocket's own first RTH tick gets a chance to reset _liveBucket:
        // yesterday's real closed bucket (still sitting in _liveBucket, Open correct) would get its
        // High/Close silently overwritten with TODAY's opening price — confirmed via real tick
        // data (yesterday's real 15:59 close ~302.71 vs the corrupted bucket's Close ~304.11,
        // which almost exactly matched today's 9:30 open ~304.07).
        // Hourly15 (1h panel) had this exact same gap — only Fifteen_RTH was guarded, so a raw
        // tick landing before Streamer_OnNewCandle's own day-reset could silently stretch
        // yesterday's 15:00-16:00 bar's High/Low/Close into today's open (reported live: the 4pm
        // close candle visually "extended" to today's open on the 1h panel).
        if (_mode == ChartPanelMode.Fifteen_RTH)
        {
            var liveBucketDate = TimeZoneInfo.ConvertTimeFromUtc(_liveBucket.Time, EasternZone).Date;
            if (eastern.Date != liveBucketDate)
            {
                _liveAnchor      = eastern.Date.AddHours(9).AddMinutes(30);
                _liveBucketIndex = CandleAggregation.BucketIndex(utcTime, _liveAnchor, _intervalMinutes);
                _liveBucket      = new CandleData { Time = LiveBucketStartUtc(_liveBucketIndex ?? 0, utcTime), Open = price, High = price, Low = price, Close = price };
                var freshBucket  = _liveBucket;
                if (decidesBucket)
                {
                    // The tick is the first event of the day (a Level 1 tick now beats the bar here):
                    // do what the bar path's day reset does, with the tick price as the open.
                    _pmCrossLastSide = null;
                    _pmCrossLastFiredAt = null;
                    FinalizePreMarketLineAtOpen(price, eastern);
                }
                BeginInvoke(async () => await RunScriptAsync("resetToNewDayCandle", freshBucket));
                return;
            }
        }
        else if (_mode == ChartPanelMode.Hourly15)
        {
            var liveBucketDate = TimeZoneInfo.ConvertTimeFromUtc(_liveBucket.Time, EasternZone).Date;
            if (eastern.Date != liveBucketDate)
            {
                _liveBucketIndex = CandleAggregation.HourlyRthBucketKey(utcTime);
                var start        = CandleAggregation.HourlyRthBucketStartUtc(utcTime);
                _liveBucket      = new CandleData { Time = start, Open = price, High = price, Low = price, Close = price };
                var freshBucket  = _liveBucket;
                if (decidesBucket)
                {
                    ValidatePisoTechoAgainstOpen(price);
                    FinalizePreMarketLineAtOpen(price, eastern);
                }
                BeginInvoke(async () => await RunScriptAsync("resetToNewDayCandle", freshBucket));
                return;
            }
        }

        var hourlyNewDayFirstBucket = false;
        if (decidesBucket && _liveBucketIndex is { } currentIndex && !(_rthOnly && eastern.TimeOfDay >= new TimeSpan(16, 0, 0)))
        {
            var tickIndex = _mode == ChartPanelMode.Hourly15
                ? CandleAggregation.HourlyRthBucketKey(utcTime)
                : CandleAggregation.BucketIndex(utcTime, _liveAnchor, _intervalMinutes);
            if (tickIndex > currentIndex)
                RollLiveBucket(tickIndex, utcTime, eastern, price, price, price, price, out hourlyNewDayFirstBucket);
            else if (tickIndex < currentIndex)
                return; // late tick of a candle that is already closed — its bar reconciles it
        }
        if (utcTime > _lastTickUtc) _lastTickUtc = utcTime;
        if (decidesBucket && _mode == ChartPanelMode.Fifteen_RTH && !_quiet)
        {
            _minuteStore.OnTick(utcTime, price); // Level 1 tick -> 1-minute candle for the candle-detail window
            RaiseMinuteCandlesChanged();
        }

        _liveBucket.High  = Math.Max(_liveBucket.High, price);
        _liveBucket.Low   = Math.Min(_liveBucket.Low, price);
        _liveBucket.Close = price;

        // DISABLED: the Open revisit analysis is switched off (no detection, no OPEN line on the chart, no log, no flash, and no
        // background read of the tick files for its wick floor). Uncomment to bring it back, together with the handler in
        // TwoPanelChartsControl (rthPanel.OnOpenRevisitEvent) and the Simulator's twin (SimulatorForm.FeedOpenRevisit).
        // if (decidesBucket && _mode == ChartPanelMode.Fifteen_RTH)
        //     FeedOpenRevisit(utcTime, _liveBucket); // after the candle took this tick: the alert reads the drawn candle

        var toSend = _liveBucket;
        var liveJs = hourlyNewDayFirstBucket ? "resetToNewDayCandle" : "updateLastCandle";
        BeginInvoke(async () => await RunScriptAsync(liveJs, toSend));

        if (_quiet) { }
        else if (_mode == ChartPanelMode.Fifteen_RTH)
        {
            EvaluateVolatilityOpening(price);
            EvaluateBollingerWideningLabel(price);
            EvaluateSpotOutsideBollinger(price);
            EvaluatePmCross(price);
        }
        else if (_mode == ChartPanelMode.Hourly15)
        {
            // EvaluatePisoTechoGapLive(price);
            EvaluateBollingerWideningLabel(price);
            EvaluateSmaCrossWatches(price);
        }
    }

    // Whether the header currently shows the "disconnected" message — cleared the moment real
    // data starts flowing again, so the header doesn't stay stuck on it forever after a silent
    // auto-reconnect (previously nothing ever reverted it).
    private bool _headerShowsDisconnected;

    // What the header strip of a captured image shows (see CombinedChartHeader): the title, and the
    // colored "Largo - Corto" words when this panel currently displays them (null otherwise).
    internal string HeaderTitle => NormalHeaderText();

    internal IReadOnlyList<(string Text, Color Color)>? TrendHeaderSegments() =>
        _trendHost.Visible
            ? new List<(string, Color)>
              {
                  ((_trendLongLabel.Struck ? CombinedChartHeader.StrikeMark : string.Empty) + _trendLongLabel.Text, _trendLongLabel.ForeColor),
                  (" - ", Color.Silver),
                  ((_trendShortLabel.Struck ? CombinedChartHeader.StrikeMark : string.Empty) + _trendShortLabel.Text, _trendShortLabel.ForeColor)
              }
            : null;

    // The two trend words as the header shows them right now (the calculated word or the user's "Lateral", and whether it is struck out);
    // null while the header shows no trend. Used by TrendDayRecorder (9:29:45 initial state).
    internal ((string Text, bool Struck) Long, (string Text, bool Struck) Short)? CurrentTrendWords() =>
        _trendHost.Visible
            ? ((_trendLongLabel.Text, _trendLongLabel.Struck), (_trendShortLabel.Text, _trendShortLabel.Struck))
            : null;

    private string NormalHeaderText() => _mode == ChartPanelMode.Fifteen_Full
        ? $"{_symbol} — {_intervalMinutes}m RTH+Overnight"
        : $"{_symbol} — {ModeLabel(_mode)}";

    private void RestoreHeaderIfWasDisconnected()
    {
        if (!_headerShowsDisconnected) return;
        _headerShowsDisconnected = false;
        BeginInvoke(() => _header.Text = NormalHeaderText());
        LogStreamerConnectionEvent("Reconnected");
    }

    // Same log file Form1's own polling-exception logging writes to (LogPollingException) — per
    // explicit request, so a WebSocket disconnect/reconnect and a "Polling stopped due to error"
    // can be timestamp-compared afterward to see whether they're actually correlated.
    private static readonly string StreamerConnectionLogPath = @"C:\OptionsData\EventLog\polling_exceptions.log";
    private static readonly object StreamerConnectionLogLock = new();

    private void LogStreamerConnectionEvent(string eventText)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StreamerConnectionLogPath)!);
            lock (StreamerConnectionLogLock)
            {
                File.AppendAllText(StreamerConnectionLogPath,
                    $"[{DateTime.Now:O}] ChartPanel symbol={_symbol} mode={_mode} — {eventText}{Environment.NewLine}{new string('-', 80)}{Environment.NewLine}");
            }
        }
        catch
        {
            // Best-effort logging — never let a logging failure cascade.
        }
    }

    private void Streamer_OnDisconnected(string message)
    {
        if (_closing || !IsHandleCreated) return;
        _headerShowsDisconnected = true;
        BeginInvoke(() => _header.Text = $"{_symbol} — {ModeLabel(_mode)} — {message}");
        LogStreamerConnectionEvent($"Disconnected — {message}");
    }

    // Serializes the payload as JSON and calls the given JS function with it — used for both
    // loadHistory(velas[]) and updateLastCandle(vela).
    private async Task RunScriptAsync(string jsFunction, object payload)
    {
        // With the shared streamer, ticks for this panel's symbol can start arriving before this
        // panel's own WebView2 has finished initializing (LoadHistoryAsync's
        // EnsureCoreWebView2Async/Navigate hasn't completed yet) — just drop those, the historical
        // seed load will catch the chart up once it's ready.
        if (_webView.CoreWebView2 == null) return;

        // CandleData's C# PascalCase properties need to map to Lightweight Charts' lowercase
        // fields — remap explicitly rather than relying on serializer naming policy tricks.
        await _webView.CoreWebView2.ExecuteScriptAsync($"{jsFunction}({ToChartJson(payload)});");
    }

    // Lightweight Charts renders the Unix timestamp we give it as literal UTC digits — it does
    // NOT convert to the browser's local timezone. So instead of sending the true UTC instant, we
    // convert to US Eastern wall-clock time first, then lie and mark THAT as UTC — the digits the
    // chart displays then read as New York time, regardless of what timezone the PC is set to.
    // Public alias — DailyChartForm needs the exact same "ET wall-clock digits disguised as UTC"
    // candle encoding for its own, separate loadHistory call, without duplicating it.
    public static string ToChartJsonPublic(object payload) => ToChartJson(payload);

    private static string ToChartJson(object payload)
    {
        static object Map(CandleData c)
        {
            return new
            {
                time  = FakeUtcEpochSeconds(c.Time),
                open  = c.Open,
                high  = c.High,
                low   = c.Low,
                close = c.Close
            };
        }

        return payload switch
        {
            CandleData single => JsonSerializer.Serialize(Map(single)),
            List<CandleData> many => JsonSerializer.Serialize(many.Select(Map)),
            _ => "null"
        };
    }

    // Same "ET wall-clock digits disguised as UTC" conversion ToChartJson uses for candles, split
    // out so the pre-market line's start time (not a candle) can use it too. Public so
    // MultiChartForm can compute the Piso/Techo reference line's session-start anchor the same way
    // (mirrors SimulatedChartPanel.ToFakeUtcEpochSeconds, already public for the same reason).
    public static long FakeUtcEpochSeconds(DateTime utcTime)
    {
        var easternWallClock = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcTime, DateTimeKind.Utc), EasternZone);
        var fakeUtcForDisplay = DateTime.SpecifyKind(easternWallClock, DateTimeKind.Utc);
        return new DateTimeOffset(fakeUtcForDisplay).ToUnixTimeSeconds();
    }
}
