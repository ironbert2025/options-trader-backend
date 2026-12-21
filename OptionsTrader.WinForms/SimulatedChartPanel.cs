using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using OptionsTrader.Application.DTOs.Streaming;

namespace OptionsTrader.WinForms;

// Minimal, standalone chart panel for SimulatorForm — reuses the SAME chart.html/Lightweight
// Charts asset as the live ChartPanel, but has NO streaming connection and NO REST history fetch.
// It only ever shows whatever candle list it's told to via CargarHastaPasoAsync — SimulatorForm
// recomputes and pushes that list on every step.
//
// Deliberately NOT a subclass or variant of ChartPanel — completely separate so nothing here can
// ever affect the live chart's behavior, even by accident. Cross-SMA and T-Line+SMA20 signal
// detection (Hourly15 only) are ported copies of ChartPanel's own logic, evaluated against
// whichever hourly candle just became "closed" as the simulator steps forward — no Telegram, no
// disk persistence (not even the T-Line itself), matching this being a practice-only sandbox.
public class SimulatedChartPanel : Panel
{
    private readonly Label _header;
    private readonly ChartPanelMode _mode;
    private WebView2 _webView = null!;
    private TaskCompletionSource? _readyTcs;

    // CargarHastaPasoAsync is called fire-and-forget (SimulatorForm never awaits it) on every ◀/▶,
    // "+1 Min", and "Ir a hora" click — a rapid sequence of clicks can have an OLDER call still
    // awaiting (e.g. _readyTcs, or the loadHistory script call itself) when a NEWER one is issued,
    // and if that older call happens to finish LAST, it clobbers the chart with stale/smaller data
    // — reported as "jumped to 12:30 but the chart only filled to 11am" and "+1 Min then rendered
    // a much bigger jump than 1 minute" (a stale earlier full-day or different-time render winning
    // the race). Each call captures its own generation number and bails out at every await point
    // once a newer call has started, instead of letting a stale one apply its (older) result.
    private int _renderGeneration;

    public SimulatedChartPanel(string title, ChartPanelMode mode)
    {
        _mode = mode;
        _header = new Label
        {
            Dock      = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = Color.White,
            BackColor = Color.FromArgb(19, 23, 34),
            Text      = title
        };

        // "Largo - Corto" trend words (Alcista - Alcista, ...) at the left of the title, same as the Charts tab panel
        // (ChartPanel._trendHost). Hidden until the page reports the first trend_state.
        _trendHost = new FlowLayoutPanel
        {
            Dock = DockStyle.Left, AutoSize = true, WrapContents = false, FlowDirection = FlowDirection.LeftToRight,
            BackColor = Color.FromArgb(19, 23, 34), Margin = Padding.Empty, Padding = new Padding(6, 0, 0, 0), Visible = false
        };
        _trendLongLabel = new Label { AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Font = new Font(Font, FontStyle.Bold), BackColor = Color.Transparent, Margin = new Padding(0, 4, 0, 0) };
        var trendDashLabel = new Label { AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Font = new Font(Font, FontStyle.Bold), ForeColor = Color.Silver, BackColor = Color.Transparent, Margin = new Padding(0, 4, 0, 0), Text = " - " };
        _trendShortLabel = new Label { AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Font = new Font(Font, FontStyle.Bold), BackColor = Color.Transparent, Margin = new Padding(0, 4, 0, 0) };
        _trendHost.Controls.Add(_trendLongLabel);
        _trendHost.Controls.Add(trendDashLabel);
        _trendHost.Controls.Add(_trendShortLabel);

        var headerRow = new Panel { Dock = DockStyle.Top, Height = 22, BackColor = Color.FromArgb(19, 23, 34) };
        headerRow.Controls.Add(_header);
        headerRow.Controls.Add(_trendHost);

        _webView = new WebView2 { Dock = DockStyle.Fill };

        Controls.Add(_webView);
        Controls.Add(headerRow);

        HandleCreated += async (s, e) => await InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        _readyTcs = new TaskCompletionSource();
        try
        {
            await _webView.EnsureCoreWebView2Async();

            var chartPath = Path.Combine(AppContext.BaseDirectory, "ChartAssets", "chart.html");
            var navDone = new TaskCompletionSource();
            _webView.CoreWebView2.NavigationCompleted += (s, args) =>
            {
                if (args.IsSuccess) navDone.TrySetResult();
            };

            // Same cache-busting pattern as ChartPanel — avoids WebView2 serving a stale cached
            // copy of chart.html across window instances within the same process.
            var chartUri = new Uri(chartPath).AbsoluteUri + $"?v={File.GetLastWriteTimeUtc(chartPath).Ticks}";
            _webView.CoreWebView2.Navigate(chartUri);
            await navDone.Task;

            // Same SMA/Bollinger overlays as the live ChartPanel.LoadHistoryAsync, per mode —
            // 1h gets SMA 20/40/100/200 + Bollinger, 15m RTH gets Bollinger only, RTH+Overnight
            // gets neither (matches the live chart exactly).
            if (_mode == ChartPanelMode.Hourly15)
            {
                await _webView.CoreWebView2.ExecuteScriptAsync("configureSmas([20,40,100,200]);");
                await _webView.CoreWebView2.ExecuteScriptAsync("enableSalto();"); // "1er Salto" label, 1h panel only
                await _webView.CoreWebView2.ExecuteScriptAsync("enableTrendReport();"); // trend text for the log
                await _webView.CoreWebView2.ExecuteScriptAsync("configureBollinger(20, 2);");

                // Light gray fill between the bands — same as panel 2 (15m RTH), per explicit request.
                await _webView.CoreWebView2.ExecuteScriptAsync("enableBollingerFill();");

                _webView.CoreWebView2.WebMessageReceived += CoreWebView2_WebMessageReceived;
            }
            else if (_mode == ChartPanelMode.Fifteen_RTH)
            {
                await _webView.CoreWebView2.ExecuteScriptAsync("configureBollinger(20, 2);");
                await _webView.CoreWebView2.ExecuteScriptAsync("setHideAxisHours(true);"); // panel 2: only the date at 9:30 on the time axis (hover still shows the hour)

                // White markers over the current upper/lower Bollinger band values, bounded to the
                // forming candle's width — also enabled on the live chart's own 15m RTH panel.
                await _webView.CoreWebView2.ExecuteScriptAsync("enableBollingerEdgeMarkers();");

                // Light gray fill between the bands — per explicit request, panel 2 (15m RTH) only.
                await _webView.CoreWebView2.ExecuteScriptAsync("enableBollingerFill();");
                await _webView.CoreWebView2.ExecuteScriptAsync("configureCandleDetail(true);"); // double click on a candle -> its 1-minute candles

                // Needed for "dzsz_delete" — this chart only ever shows MIRRORED zones (never
                // arms DZ/SZ itself), but the mirrored copy is still independently selectable/
                // deletable there, and that deletion needs to reach C# to relay to the sibling.
                _webView.CoreWebView2.WebMessageReceived += CoreWebView2_WebMessageReceived;
            }
            else if (_mode == ChartPanelMode.Fifteen_Full)
            {
                // Gray shading for overnight/weekend gaps — same as ChartPanel.LoadHistoryAsync's
                // "only on the 15m RTH+Overnight panel" call. recalculateOvernightBands() re-runs
                // automatically on every loadHistory() (chart.html), so it stays in sync as the
                // simulator steps forward — no extra wiring needed here beyond enabling it once.
                await _webView.CoreWebView2.ExecuteScriptAsync("configureOvernightBands();");

                // Needed for "dzsz" messages (DZ/SZ mirroring onto the RTH chart, and Demand Zone
                // rebote tracking below) — this is the only chart with DZ/SZ armed.
                _webView.CoreWebView2.WebMessageReceived += CoreWebView2_WebMessageReceived;
            }

            _readyTcs.TrySetResult();
        }
        catch (Exception ex)
        {
            _readyTcs.TrySetException(ex);
        }
    }

    private bool _visibleDaysSet;

    // Must be called before CargarHastaPasoAsync whenever the user loads a DIFFERENT simulation
    // day (SimulatorForm.LoadSelectedDay) — this WebView instance is reused across day loads
    // (unlike the live chart, created once per session), so without this the previous day's
    // pan/zoom state would stick and get reapplied to the new day's candles, visually misplacing
    // them (e.g. the new day's 9:30 candle landing wherever the old view's edge used to be).
    // Stepping ◀/▶ within the same day must NOT call this — that's what preserves pan/zoom there.

    public async Task ResetViewForNewDayAsync()
    {
        if (_readyTcs != null) await _readyTcs.Task;
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync("resetViewForNewDay();");
        _visibleDaysSet = false;
        PLines.Clear();
    }

    // Replaces the whole visible candle series with the given list — used instead of the live
    // ChartPanel's incremental "extend current bucket" logic, since a step-through simulator can
    // simply recompute "everything up to the current step" on every ◀/▶ click; no need to
    // replicate ChartPanel's live-bucket state machine here.
    //
    // visibleDays matches the live chart's own default zoom (7 for the 1h panel, 3 for the 15m
    // ones — see ChartPanel.LoadHistoryAsync) so the simulator reads the same as a real chart.
    public async Task CargarHastaPasoAsync(List<CandleData> candles, int visibleDays, DateOnly simDate)
    {
        var myGeneration = ++_renderGeneration;

        if (_readyTcs != null) await _readyTcs.Task;
        if (myGeneration != _renderGeneration) return; // superseded while waiting for the WebView to be ready
        if (_webView.CoreWebView2 == null || candles.Count == 0) return;

        if (!_visibleDaysSet)
        {
            await _webView.CoreWebView2.ExecuteScriptAsync($"configureVisibleDays({visibleDays});");
            _visibleDaysSet = true;
        }
        if (myGeneration != _renderGeneration) return;

        // The literal fake-epoch encoding of simDate's own Y/M/D (no timezone conversion needed —
        // chart.html's dayStartOf() just extracts the date digits back out, so this only has to
        // carry the right digits, not a real instant). See configureSimDay's own comment for why
        // the Bollinger open-snapshot capture needs this instead of inferring "today" from candles.
        var simDayFakeEpoch = new DateTimeOffset(simDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds();
        await _webView.CoreWebView2.ExecuteScriptAsync($"configureSimDay({simDayFakeEpoch});");
        if (myGeneration != _renderGeneration) return;

        await RunScriptAsync("loadHistory", candles);
        if (myGeneration != _renderGeneration) return; // a newer step/jump landed while this one was still sending

        if (_mode == ChartPanelMode.Hourly15 || _mode == ChartPanelMode.Fifteen_Full || _mode == ChartPanelMode.Fifteen_RTH)
            EvaluateNewlyClosedCandles(candles, simDate);

        if (myGeneration != _renderGeneration) return;
        await DrawPrevDayCloseAsync(candles, myGeneration, simDate);
    }

    // Dashed red reference line at the previous day's close — ported from ChartPanel's identical
    // copy. `simDate` is the actual replayed day (passed down from SimulatorForm's own _simDate),
    // NOT inferred from the candle list's own max date — inferring it that way used to break right
    // at 9:30:00 open on RTH-only panels (Fifteen_RTH/Hourly15): at that exact instant, before any
    // of today's RTH candle exists yet, the "most recent date present" in `candles` was still
    // YESTERDAY, so "the day before that" silently fell back two days instead of one (e.g. showing
    // 09-02's close instead of 09-03's), self-correcting only once the next step produced today's
    // first RTH candle. Using the real simDate sidesteps that boundary case entirely.
    //
    // Takes the caller's generation number and re-checks it right before actually sending the
    // script — CargarHastaPasoAsync already checks it before calling this, but that only guards
    // against STARTING a stale draw, not against one that already started (e.g. from a previous
    // simulated day's still-in-flight render) landing out of order and overwriting a newer,
    // correct one.
    private async Task DrawPrevDayCloseAsync(List<CandleData> candles, int myGeneration, DateOnly simDate)
    {
        if (candles.Count == 0 || _webView.CoreWebView2 == null) return;

        var prior = candles
            .Select(c => (Candle: c, Date: DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(c.Time, EasternZone))))
            .Where(x => x.Date < simDate)
            .ToList();
        if (prior.Count == 0) return;

        var prevDate = prior.Max(x => x.Date);
        var lastBar = prior.Where(x => x.Date == prevDate).OrderBy(x => x.Candle.Time).Last().Candle;

        if (myGeneration != _renderGeneration) return;

        var timeArg  = ToFakeUtcEpochSeconds(lastBar.Time);
        var priceStr = lastBar.Close.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _webView.CoreWebView2.ExecuteScriptAsync($"markPrevDayClose({timeArg}, {priceStr});");
    }

    // Same green "Stk=xxx" line as the live ChartPanel.MarkStrikeAsync — fired when a demo trade
    // opens in the Simulator. Accumulates, never auto-removed.
    // Screenshot of this panel's chart (the WebView2 content) — same approach as the live
    // ChartPanel.CaptureImageAsync: force a repaint and give the compositor a moment BEFORE
    // CapturePreview (ExecuteScriptAsync resolving only means the JS ran, not that the frame was
    // painted), with a timeout so a minimized/non-composited window gives null instead of hanging.
    // Used by SimulatorForm's RTH Price Action notes. Returns null on any failure.
    private static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(15);

    public async Task<Bitmap?> CaptureImageAsync()
    {
        try
        {
            if (_webView.CoreWebView2 == null) return null;
            await _webView.CoreWebView2.ExecuteScriptAsync("forceRepaint();");
            await Task.Delay(80);

            var captureTask = CapturePreviewBitmapAsync();
            var completed = await Task.WhenAny(captureTask, Task.Delay(CaptureTimeout));
            return completed == captureTask ? await captureTask : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<Bitmap> CapturePreviewBitmapAsync()
    {
        using var stream = new MemoryStream();
        await _webView.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
        stream.Position = 0;
        using var decoded = new Bitmap(stream);
        return new Bitmap(decoded); // independent copy — a Bitmap decoded from a stream needs that stream alive
    }

    // Bottom-right "HH:mm:ss    price" overlay, same one the live Charts tab shows (chart.html
    // setLastTickTime). Skips identical text so a render that changes nothing doesn't repaint.
    private string _lastTickText = string.Empty;
    public void SetLastTickTime(string text)
    {
        if (text == _lastTickText || _webView.CoreWebView2 == null) return;
        _lastTickText = text;
        _ = _webView.CoreWebView2.ExecuteScriptAsync($"setLastTickTime('{text}');");
    }

    // Open revisit (first 15m candle): dotted line at the open, titled with the direction and moment; cleared when the
    // replay is rewound or another day is loaded.
    public void MarkOpenRevisit(decimal open, string title)
    {
        if (_webView.CoreWebView2 == null) return;
        var openStr = open.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _ = _webView.CoreWebView2.ExecuteScriptAsync($"markOpenRevisit({openStr}, {System.Text.Json.JsonSerializer.Serialize(title)});");
    }

    // PUT / CALL setup arrow on the 15m candle (bucketStartUtc) where the setup fired.
    public void MarkBbSetup(DateTime bucketStartUtc, bool isCall)
    {
        if (_webView.CoreWebView2 == null) return;
        _ = _webView.CoreWebView2.ExecuteScriptAsync($"markBbSetup({ToFakeUtcEpochSeconds(bucketStartUtc)}, {(isCall ? "true" : "false")});");
    }

    public void ClearBbSetupMarkers()
    {
        if (_webView.CoreWebView2 == null) return;
        _ = _webView.CoreWebView2.ExecuteScriptAsync("clearBbSetupMarkers();");
    }

    public void ClearOpenRevisit()
    {
        if (_webView.CoreWebView2 == null) return;
        _ = _webView.CoreWebView2.ExecuteScriptAsync("clearOpenRevisit();");
    }

    // dashed: the half-length dashed line of a strike simulated along with the clicked one.
    public async Task MarkStrikeAsync(decimal strike, bool dashed = false, string? color = null)
    {
        if (_webView.CoreWebView2 == null) return;
        var priceStr = strike.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _webView.CoreWebView2.ExecuteScriptAsync($"markStrike({priceStr}, null, {(dashed ? "true" : "false")}, {(color == null ? "null" : $"'{color}'")});");
    }

    // White line at the underlying spot price the moment a demo trade was opened — panel 3 only,
    // bounded to just the entry candle's own width. No time argument needed — chart.html's
    // markEntrySpot anchors to whichever candle is CURRENTLY last in the series (the one actually
    // forming right when the trade opens), same convention MarkStrikeAsync/the premarket line
    // already use, and computes the candle-width span itself from the chart's own bar spacing.
    // Accumulates, one segment per trade, never auto-removed.
    // isClose/isCall: per explicit request, only the CLOSE line gets a "C" label (above for a
    // Call, below for a Put) — omitted for the open call.
    public async Task MarkEntrySpotAsync(decimal price, string color = "#ffffff", bool isClose = false, bool isCall = false, string? pairId = null, decimal? strike = null, DateTime? eventTimeUtc = null)
    {
        if (_webView.CoreWebView2 == null) return;
        var priceStr = price.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var strikeArg = strike.HasValue ? strike.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "null";
        var isCloseStr = isClose ? "true" : "false";
        var isCallStr = isCall ? "true" : "false";
        var eventSeconds = eventTimeUtc.HasValue ? ToFakeUtcEpochSeconds(eventTimeUtc.Value) : (long?)null;
        var eventArg = eventSeconds.HasValue ? eventSeconds.Value.ToString() : "null";
        await _webView.CoreWebView2.ExecuteScriptAsync($"markEntrySpot({priceStr}, undefined, {JsonSerializer.Serialize(color)}, {isCloseStr}, {isCallStr}, {JsonSerializer.Serialize(pairId)}, {strikeArg}, {eventArg});");
        if (eventSeconds.HasValue) KeepSpotMark(new TradeSpotMark(price, eventSeconds.Value, color, isClose, isCall, pairId));
        if (eventSeconds.HasValue) OnEntrySpotMarked?.Invoke(price, eventSeconds.Value, isClose);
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


    // Fired when a trade open/close rayita is marked (price, chart seconds, isClose) — see the candle-detail window.
    public event Action<decimal, long, bool>? OnEntrySpotMarked;

    // Fires (pairId, strike) when a trade's open/close rayitas are deleted on this chart — SimulatorForm
    // relays it to the other chart's RemoveTradeMarksAsync (same idea as ChartPanel's own event).
    public event Action<string?, decimal?>? OnTradeMarksDeletedEvent;

    public async Task RemoveTradeMarksAsync(string? pairId, decimal? strike)
    {
        if (_webView.CoreWebView2 == null) return;
        var strikeArg = strike.HasValue ? strike.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "null";
        await _webView.CoreWebView2.ExecuteScriptAsync($"removeTradeMarks({JsonSerializer.Serialize(pairId)}, {strikeArg});");
    }

    // Blue premarket spot-price line — panels 1 (Hourly15) and 2 (Fifteen_RTH) only, per explicit
    // request, same startPreMarketLine/updatePreMarketLine primitive the live chart uses.
    // anchorFakeEpoch is the simulated day's own 9:30 ET open (see ToFakeUtcEpochSeconds), pinning
    // the line's left edge there instead of wherever the last-loaded candle happens to be.
    public async Task StartPreMarketLineAsync(long anchorFakeEpoch)
    {
        // Awaits WebView2 readiness first — called from LoadSelectedDay right after construction/
        // a fresh day load, when InitializeAsync's own CoreWebView2 setup can still be in flight.
        // Without this, the CoreWebView2-null check below just silently no-ops, arming never
        // actually happens, and every later updatePreMarketLineAuto call is a no-op forever (its
        // own JS-side guard requires _armed) — confirmed live as "premarket line never appears".
        if (_readyTcs != null) await _readyTcs.Task;
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"startPreMarketLine({anchorFakeEpoch});");
    }

    // updatePreMarketLineAuto computes the "Expuesto" direction JS-side (against whatever
    // recalculateBollinger() already has for THIS panel), so the Simulator doesn't need its own
    // copy of the live chart's GetBollingerDirection math in C#.
    public async Task UpdatePreMarketLineAsync(decimal price)
    {
        if (_readyTcs != null) await _readyTcs.Task;
        if (_webView.CoreWebView2 == null) return;
        var priceStr = price.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _webView.CoreWebView2.ExecuteScriptAsync($"updatePreMarketLineAuto({priceStr});");
    }

    // "Spot fuera de BB" red label — panel 15m RTH only, RTH hours only, per explicit request
    // ("igual que en tab charts panel 2"). Same JS-side Bollinger comparison as
    // UpdatePreMarketLineAsync's "Expuesto" — see computeBollingerExposedDirection.
    public async Task UpdateSpotOutsideBBAsync(decimal price)
    {
        if (_readyTcs != null) await _readyTcs.Task;
        if (_webView.CoreWebView2 == null) return;
        var priceStr = price.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _webView.CoreWebView2.ExecuteScriptAsync($"updateSpotOutsideBBAuto({priceStr});");
    }

    // Shows/hides the white Bollinger-band edge markers (panel 15m RTH only) — a toolbar checkbox,
    // per explicit request. The underlying calculation keeps running either way; this only toggles
    // the draw.
    public async Task SetBollingerEdgeMarkersVisibleAsync(bool show)
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"setBollingerEdgeMarkersVisible({(show ? "true" : "false")});");
    }

    // Dashed Piso/Techo reference line (15m RTH / RTH+Overnight charts) — ported from ChartPanel,
    // called by SimulatorForm.EvaluatePisoTecho for each SMA that survived the market-open-gap
    // check. See markPisoTechoRefLine/removePisoTechoRefLine in chart.html.
    public async Task MarkPisoTechoRefLineAsync(int period, decimal price, long sessionStartFakeEpoch, long sessionEndFakeEpoch)
    {
        if (_webView.CoreWebView2 == null) return;
        var priceStr = price.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _webView.CoreWebView2.ExecuteScriptAsync($"markPisoTechoRefLine({period}, {priceStr}, {sessionStartFakeEpoch}, {sessionEndFakeEpoch});");
    }

    public async Task RemovePisoTechoRefLineAsync(int period)
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"removePisoTechoRefLine({period});");
    }

    // ---- "Saliendo de Bollinger con Volatilidad" on the 15m RTH panel, like the live Charts tab. The replayed day's ticks are fed
    // up to the simulation clock: a jump forward goes through everything in between, a jump back starts over. Nothing is saved.
    private IReadOnlyList<CandleData>? _bbVolTicks;
    private DateOnly _bbVolDay;
    private int _bbVolNext;            // the first tick not fed yet
    private DateTime _bbVolUpTo;
    private bool? _bbVolShown;

    public async Task FeedBbVolAsync(IReadOnlyList<CandleData> ticks, DateOnly day, DateTime uptoUtc)
    {
        if (_mode != ChartPanelMode.Fifteen_RTH) return;
        if (_readyTcs != null) await _readyTcs.Task;
        if (_webView.CoreWebView2 == null) return;

        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var script = new System.Text.StringBuilder();
        var visible = BbVolSettingsStore.Visible;
        if (!ReferenceEquals(ticks, _bbVolTicks) || day != _bbVolDay || uptoUtc < _bbVolUpTo)
        {
            var before = ticks.Where(t => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(t.Time, EasternZone)) < day).ToList();
            var prior = CandleAggregation.AggregateToInterval(CandleAggregation.FilterSession(before, rthOnly: true), 15, rthOnly: true);
            _bbVolNext = before.Count;
            _bbVolTicks = ticks;
            _bbVolDay = day;
            _bbVolShown = visible;
            script.Append($"enableBbVol({(visible ? "true" : "false")}); bbVolSimReset({ToChartJson(prior)});");
        }
        else if (_bbVolShown != visible)
        {
            _bbVolShown = visible;
            script.Append($"setBbVolVisible({(visible ? "true" : "false")});");
        }
        _bbVolUpTo = uptoUtc;

        var feed = new System.Text.StringBuilder();
        for (; _bbVolNext < ticks.Count && ticks[_bbVolNext].Time <= uptoUtc; _bbVolNext++)
        {
            var t = ticks[_bbVolNext];
            var eastern = TimeZoneInfo.ConvertTimeFromUtc(t.Time, EasternZone);
            var minutes = (eastern.TimeOfDay - new TimeSpan(9, 30, 0)).TotalMinutes;
            if (minutes < 0 || minutes >= 390) continue; // regular session only, like the panel
            var bucket = ToFakeUtcEpochSeconds(CandleAggregation.FifteenMinRthBucketStartUtc(t.Time));
            var ts = new DateTimeOffset(DateTime.SpecifyKind(t.Time, DateTimeKind.Utc)).ToUnixTimeSeconds();
            // a 1-minute candle (days without ticks) gives its four prices; a tick gives one
            foreach (var price in t.High == t.Low ? new[] { t.Close } : new[] { t.Open, t.High, t.Low, t.Close })
                feed.Append(string.Create(inv, $"[{bucket},{price},{ts}],"));
        }
        if (feed.Length > 0) script.Append($"bbVolSimFeed([{feed}]);");
        if (script.Length > 0) await _webView.CoreWebView2.ExecuteScriptAsync(script.ToString());
    }

    private async Task RunScriptAsync(string jsFunction, List<CandleData> candles)
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"{jsFunction}({ToChartJson(candles)});");
    }

    // Same "ET wall-clock digits disguised as UTC" trick ChartPanel uses (see its
    // FakeUtcEpochSeconds) — Lightweight Charts renders the Unix timestamp as literal UTC digits.
    private static readonly TimeZoneInfo EasternZone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");

    // Public so SimulatorForm can compute the same fake-epoch value for a candle's real UTC time
    // when it needs to compare against a DZ/SZ line's time (see AddMirroredZoneLineAsync callers).
    public static long ToFakeUtcEpochSeconds(DateTime utcTime)
    {
        var easternWallClock = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcTime, DateTimeKind.Utc), EasternZone);
        var fakeUtcForDisplay = DateTime.SpecifyKind(easternWallClock, DateTimeKind.Utc);
        return new DateTimeOffset(fakeUtcForDisplay).ToUnixTimeSeconds();
    }

    private static string ToChartJson(List<CandleData> candles)
    {
        object Map(CandleData c) => new
        {
            time  = ToFakeUtcEpochSeconds(c.Time),
            open  = c.Open,
            high  = c.High,
            low   = c.Low,
            close = c.Close
        };

        return System.Text.Json.JsonSerializer.Serialize(candles.Select(Map));
    }

    // ==================================================================================
    // "Trigger Call/Put" wick analysis — ported from ChartPanel (RTH chart only). Same rule: armed
    // once by 2 diagonal Arrows (red smaller than green in Y), stays armed regardless of deleting
    // either afterward; then watches the FIRST 15m RTH candle of the SIMULATED day (simDate, not
    // real time) for a wick-then-recover pattern, firing at most once per simulated day.
    // ==================================================================================
    private decimal? _lastRedArrowSize;
    private decimal? _lastGreenArrowSize;
    private bool _wickAnalysisArmed;
    private enum WickState { None, DippedBelow, RoseAbove }
    private WickState _wickState = WickState.None;
    private decimal _wickLow;
    private decimal _wickHigh;
    private bool _wickTriggerFiredForDay;
    private DateOnly _wickStateSimDate;

    // Fires "Trigger Call"/"Trigger Put" — SimulatorForm logs it via LogSimEvent.
    public event Action<string>? OnWickTriggerEvent;

    // Fires ONCE, the moment the arrow pair arms the wick analysis (the "Trigger Call/Put" watch) —
    // the host uses it to default the ΔSpot textbox to 1 so the estimate can be computed right away.
    public event Action? OnWickAnalysisArmedEvent;

    private void HandleDiagonalArrowPlaced(decimal p1, decimal p2, bool red)
    {
        var size = Math.Abs(p1 - p2);
        if (red) _lastRedArrowSize = size; else _lastGreenArrowSize = size;

        // Arms on EITHER inequality now, not just red < green — a pair drawn the other way
        // (green shorter than red, i.e. arming for the Put scenario) must arm just as well, per
        // explicit request. Only an exact tie (r == g) leaves it unarmed.
        if (!_wickAnalysisArmed && _lastRedArrowSize is { } r && _lastGreenArrowSize is { } g && r != g)
        {
            _wickAnalysisArmed = true;
            OnWickAnalysisArmedEvent?.Invoke();
        }
    }

    private void HandleDiagonalArrowDeleted(bool red)
    {
        // Once armed, deleting an arrow afterward does NOT disarm — only drops the cached size so
        // a still-not-armed comparison starts fresh, same as the live app.
        if (red) _lastRedArrowSize = null; else _lastGreenArrowSize = null;
    }

    // Called once per step, SYNCHRONOUSLY, by SimulatorForm.RenderChartsUpToTime — deliberately
    // NOT wired through CargarHastaPasoAsync/EvaluateNewlyClosedCandles (both async, awaiting
    // several WebView2 round trips) because this is pure C# candle-data math with no dependency on
    // the chart having actually redrawn yet. Calling it from inside that async chain made
    // OnWickTriggerEvent fire tens of milliseconds AFTER RenderGridForStep already ran and read
    // the (still unarmed) tracking state — the label update was always one step behind, which
    // combined with the tight first-15m-candle window meant it almost never fired in time when
    // stepping forward via ▶/"+1 Min"/"Vela ▶". candles[^1] is the still-forming candle for this
    // step; it's "the session's first 15m candle" when it's the only candle in the list whose date
    // matches simDate.
    // Called once by SimulatorForm.LoadSelectedDay, right after _simDate is set — BEFORE the user
    // has any chance to draw arrows. Without this, _wickStateSimDate stayed at its default value
    // until the FIRST EvaluateWickTrigger call of the day, which then saw a "date mismatch" and
    // wiped out whatever arming had already happened from arrows drawn right after loading but
    // before ever clicking Adelante/Vela — the analysis looked armed but reset itself the instant
    // stepping started.
    public void ResetWickStateForDay(DateOnly simDate)
    {
        _wickStateSimDate = simDate;
        _wickAnalysisArmed = false;
        _lastRedArrowSize = null;
        _lastGreenArrowSize = null;
        _wickState = WickState.None;
        _wickTriggerFiredForDay = false;
    }

    public void EvaluateWickTrigger(List<CandleData> candles, DateOnly simDate)
    {
        if (_wickStateSimDate != simDate) ResetWickStateForDay(simDate);

        if (!_wickAnalysisArmed || _wickTriggerFiredForDay || candles.Count == 0) return;

        var forming = candles[^1];
        var formingDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(forming.Time, EasternZone));
        if (formingDate != simDate) return;
        // Must be the FIRST candle of simDate in the list — any earlier candle sharing that date
        // means we're past the session's opening 15m bar.
        if (candles.Count > 1)
        {
            var prevDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(candles[^2].Time, EasternZone));
            if (prevDate == simDate) return;
        }

        var open = forming.Open;
        var price = forming.Close;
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
                    _wickTriggerFiredForDay = true;
                    OnWickTriggerEvent?.Invoke("Trigger Call");
                }
                break;

            case WickState.RoseAbove:
                if (price > _wickHigh) { _wickHigh = price; break; }
                if (price <= open - (_wickHigh - open))
                {
                    _wickTriggerFiredForDay = true;
                    OnWickTriggerEvent?.Invoke("Trigger Put");
                }
                break;
        }
    }

    // ==================================================================================
    // Cross-SMA (Cruce/Rebote) — ported from ChartPanel, log-only (no Telegram, no persistence).
    // ==================================================================================

    private readonly List<CandleData> _closedCandles = new();
    private readonly SortedSet<int> _crossArmedPeriods = new();
    private int? _crossActivePeriod;
    private bool _crossUp;
    private bool _crossFinished;

    private static readonly Dictionary<int, string> SmaColorNames = new()
    {
        [20] = "Yellow", [40] = "Red", [100] = "Green", [200] = "Purple"
    };

    // ==================================================================================
    // Piso/Techo auto-analysis — ported from ChartPanel. Unlike ChartPanel's version (static,
    // computed once per app instance/process), here it's an INSTANCE field recomputed once per
    // simulated DAY LOAD (called from SimulatorForm.LoadSelectedDay, same "once per day, not per
    // step" precedent as EvaluateDailyBounce) — a fresh simulated day is the closest equivalent to
    // "a new pre-market session" here, there's no real wall-clock "once per process" to anchor to.
    // ==================================================================================

    private sealed class PisoTechoWatch
    {
        public int Period;
        public bool WatchingUp; // true = Techo (expects reject down / cross up), false = Piso (expects bounce up / cross down)
        public bool Done;
    }
    private readonly List<PisoTechoWatch> _pisoTechoWatches = new();

    // Set by SimulatorForm on every LoadSelectedDay — Cruce/Rebote only fires for candles ON OR
    // AFTER this date. Without it, EvaluatePisoTechoWatches would evaluate the ENTIRE prior-
    // context backlog (now up to ~200 trading days, since HourlyCandleStore's cap grew) as
    // "already closed" the instant the day loads, firing instantly against some ancient candle
    // instead of waiting for the actual replayed-day candle that closes past the SMA.
    public DateOnly? WatchStartDate { get; set; }

    // Fires (caption, price, eventType, direction, reference) once per resolved Cruce/Rebote —
    // log-only for the simulator (no Telegram), but SimulatorForm's handler also persists it to
    // events_log.csv, same as Demand Zone, per explicit request that this one gets written to disk.
    public event Action<string, decimal, string, string, string>? OnPisoTechoOutcomeEvent;

    // Fires (period, price) for every watched SMA on every newly-closed candle — SimulatorForm
    // uses this to keep the Piso/Techo reference line on the RTH/RTH+Overnight charts tracking the
    // LIVE SMA value through the session instead of staying frozen at its pre-market snapshot.
    public event Action<int, decimal>? OnPisoTechoLevelUpdatedEvent;

    // Called once per day load with each SMA's own result already computed by SimulatorForm
    // (mirrors ChartPanel.EvaluatePisoTechoPair, computed there against _hourlyCandles before
    // _simDate) — each of the 4 SMAs is independent now (price opening between a pair's fast and
    // slow SMA means only the slow one still counts; see ChartPanel for the full rationale).
    // Remembered for EvaluateFirstReboundLabel ("1er Rebote"), same as ChartPanel's own
    // s_pisoTechoResult20/40 statics — here just per-instance since a fresh simulated day is this
    // panel's equivalent of a fresh app session.
    private string? _pisoTechoResult20;
    private string? _pisoTechoResult40;
    private bool _sma20TechoTouched;

    public async Task SetPisoTechoResultsAsync(string? result20, string? result40, string? result100, string? result200)
    {
        if (_readyTcs != null) await _readyTcs.Task;

        _pisoTechoWatches.Clear();
        ArmPisoTechoWatch(20, result20);
        ArmPisoTechoWatch(40, result40);
        ArmPisoTechoWatch(100, result100);
        ArmPisoTechoWatch(200, result200);

        _pisoTechoResult20 = result20;
        _pisoTechoResult40 = result40;
        _sma20TechoTouched = false;

        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"markPisoTecho(20, {ToJsStringOrNull(result20)}, 40, {ToJsStringOrNull(result40)});");
        await _webView.CoreWebView2.ExecuteScriptAsync($"markPisoTecho(100, {ToJsStringOrNull(result100)}, 200, {ToJsStringOrNull(result200)});");
        EvaluateFirstReboundLabel();
    }

    // "1er Rebote: 90%" yellow label, bottom-right of the 1h panel — ported from ChartPanel's
    // identical copy. Shown while SMA20 AND SMA40 are both currently Techo, the SMA20 watch hasn't
    // resolved yet (no Cruce/Rebote), and no candle has touched SMA20 since it was armed.
    private void EvaluateFirstReboundLabel()
    {
        if (_mode != ChartPanelMode.Hourly15 || _webView.CoreWebView2 == null) return;

        var watch20 = _pisoTechoWatches.FirstOrDefault(w => w.Period == 20);
        var show = _pisoTechoResult20 == "Techo" && _pisoTechoResult40 == "Techo"
            && watch20 is { Done: false } && !_sma20TechoTouched;

        _ = _webView.CoreWebView2.ExecuteScriptAsync($"updateFirstRebound({(show ? "true" : "false")});");
    }

    private void ArmPisoTechoWatch(int period, string? result)
    {
        if (result == null) return;
        _pisoTechoWatches.Add(new PisoTechoWatch { Period = period, WatchingUp = result == "Techo" });
    }

    private static string ToJsStringOrNull(string? value) => value == null ? "null" : $"'{value}'";

    // Same case-1/case-2 cross-or-bounce formula as EvaluateCrossings, evaluated per watched
    // period independently. Resolves once, then stops for the rest of the simulated day.
    private void EvaluatePisoTechoWatches(CandleData justClosed)
    {
        if (WatchStartDate is { } startDate &&
            DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(justClosed.Time, EasternZone)) < startDate)
            return; // prior-context candle (backfilled history), not part of the replayed day

        foreach (var watch in _pisoTechoWatches)
        {
            if (watch.Done) continue;

            var currentSma  = Sma(watch.Period, _closedCandles.Count - 1);
            var previousSma = Sma(watch.Period, _closedCandles.Count - 2);
            if (currentSma == null) continue;

            // "1er Rebote" label tracking — a touch counts even if it doesn't go on to resolve as a
            // full Cruce/Rebote below, so this has to be checked unconditionally, before any of the
            // early-outs further down. Ported from ChartPanel's identical copy.
            if (watch.Period == 20 && watch.WatchingUp && justClosed.High >= currentSma)
                _sma20TechoTouched = true;

            var isGreen = justClosed.Close > justClosed.Open;
            var isRed   = justClosed.Close < justClosed.Open;

            // Same 2-point comparison as EvaluateCrossings (see ChartPanel's identical fix) — the
            // PREVIOUS candle's close vs the PREVIOUS SMA, not this candle's own open vs its own
            // SMA, since the SMA itself can shift enough between candles to make a real cross miss
            // a same-bar open/close straddle check.
            var crossedByClose = previousSma != null && watch.WatchingUp
                ? isGreen && justClosed.Close > currentSma && _closedCandles[^2].Close <= previousSma
                : isRed   && justClosed.Close < currentSma && _closedCandles[^2].Close >= previousSma;

            // Gap cross: the previous candle closed on the "not yet broken" side, and THIS candle
            // opened straight through to the other side — see ChartPanel's identical copy for the
            // full rationale (crossedByClose can miss it if this candle's Close recovers back to
            // the original side after gapping through at the open).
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
            OnPisoTechoOutcomeEvent?.Invoke(AppendVolatilityArmSuffix(evento, pisoTecho, caption), justClosed.Close, $"PisoTecho{evento}", pisoTecho, $"SMA{watch.Period}={currentSma.Value:F2}");
        }

        // Reference-line update — every watched period (Done or not, so the line keeps tracking
        // the live SMA even after a Cruce/Rebote already resolved), on every newly-closed candle.
        foreach (var period in _pisoTechoWatches.Select(w => w.Period).Distinct())
        {
            var sma = Sma(period, _closedCandles.Count - 1);
            if (sma != null) OnPisoTechoLevelUpdatedEvent?.Invoke(period, sma.Value);
        }

        EvaluateFirstReboundLabel();
    }

    // Live-tick counterpart to EvaluatePisoTechoWatches' crossedByGapOpen — ported from ChartPanel.
    // No real ticks in the simulator, so "live" here means the currently-forming candle (last item
    // in the list CargarHastaPasoAsync was just given), whose Close already tracks the latest
    // price known as of this step. Evaluated on every step, not just newly-closed candles, so the
    // gap-cross can resolve well before the forming candle actually closes — same as the live app.
    private void EvaluatePisoTechoGapLive(CandleData forming)
    {
        if (_closedCandles.Count == 0) return;
        if (WatchStartDate is { } startDate &&
            DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(forming.Time, EasternZone)) < startDate)
            return;

        foreach (var watch in _pisoTechoWatches)
        {
            if (watch.Done) continue;

            var previousSma = Sma(watch.Period, _closedCandles.Count - 1);
            var liveSma = LiveSma(watch.Period, forming.Close);
            if (previousSma == null || liveSma == null) continue;

            var lastClosed = _closedCandles[^1];
            var crossedByGapLive = watch.WatchingUp
                ? forming.Open > liveSma.Value && lastClosed.Close <= previousSma.Value
                : forming.Open < liveSma.Value && lastClosed.Close >= previousSma.Value;

            if (!crossedByGapLive) continue;

            watch.Done = true;
            var pisoTecho = watch.WatchingUp ? "Techo" : "Piso";
            var caption = $"Cruce (gap) en {pisoTecho} {watch.Period}";
            OnPisoTechoOutcomeEvent?.Invoke(AppendVolatilityArmSuffix("Cruce", pisoTecho, caption), forming.Close, "PisoTechoCruce", pisoTecho, $"SMA{watch.Period}={liveSma.Value:F2}");
        }
    }

    // Same rule as ChartPanel.AppendVolatilityArmSuffix — which direction "Abriendo la
    // Volatilidad" gets armed in, appended directly to the caption so it's guaranteed to show up
    // wherever this caption ends up logged.
    private static string AppendVolatilityArmSuffix(string evento, string pisoTecho, string caption)
    {
        var bullish = pisoTecho == "Techo" ? evento == "Cruce" : evento == "Rebote";
        var direction = bullish ? "Alza" : "Baja";
        return $"{caption} — evaluando Abriendo la Volatilidad ({direction})";
    }

    // Same SMA window as Sma(period, endIndex), but the newest point is the live/forming candle's
    // Close instead of a closed candle's — i.e. what the chart itself is showing right now.
    private decimal? LiveSma(int period, decimal livePrice)
    {
        if (_closedCandles.Count < period - 1) return null;
        decimal sum = livePrice;
        for (int i = _closedCandles.Count - (period - 1); i < _closedCandles.Count; i++)
            sum += _closedCandles[i].Close;
        return sum / period;
    }

    public event Action? OnCrossSequenceFinished;
    public event Action<string>? OnCrossSequenceEvent;
    public event Action<string>? OnTLineSignalEvent;

    public (bool Armed, bool Up) ToggleCrossMonitor(int period)
    {
        if (_crossArmedPeriods.Remove(period))
        {
            if (_crossActivePeriod == period) AdvanceCrossSequence(period);
            return (false, false);
        }

        if (_crossFinished) return (false, false);

        if (_crossActivePeriod == null)
        {
            var currentPrice = _closedCandles.LastOrDefault()?.Close;
            var currentSma   = _closedCandles.Count > 0 ? Sma(period, _closedCandles.Count - 1) : null;
            if (currentPrice == null || currentSma == null) return (false, false);

            _crossUp = currentPrice < currentSma;
            _crossActivePeriod = period;
        }

        _crossArmedPeriods.Add(period);
        return (true, _crossUp);
    }

    private void AdvanceCrossSequence(int resolved)
    {
        _crossArmedPeriods.Remove(resolved);
        var next = _crossArmedPeriods.Where(p => p > resolved).OrderBy(p => p).Cast<int?>().FirstOrDefault();
        if (next == null)
        {
            _crossActivePeriod = null;
            _crossFinished = true;
            OnCrossSequenceFinished?.Invoke();
        }
        else
        {
            _crossActivePeriod = next;
        }
    }

    private const decimal BounceProximityRatio = 0.30m;

    private void EvaluateCrossings(CandleData justClosed)
    {
        if (_crossFinished || _crossActivePeriod == null) return;

        var period = _crossActivePeriod.Value;
        if (_closedCandles.Count < period + 1) return;

        var currentSma  = Sma(period, _closedCandles.Count - 1);
        var previousSma = Sma(period, _closedCandles.Count - 2);
        if (currentSma == null) return;

        var isGreen = justClosed.Close > justClosed.Open;
        var isRed   = justClosed.Close < justClosed.Open;

        var crossed = previousSma != null && _crossUp
            ? isGreen && justClosed.Close > currentSma && _closedCandles[^2].Close <= previousSma
            : isRed   && justClosed.Close < currentSma && _closedCandles[^2].Close >= previousSma;

        if (crossed)
        {
            FireCrossSequenceEvent(period, "Cruce");
            AdvanceCrossSequence(period);
            return;
        }

        var bounced = _crossUp
            ? justClosed.Open < currentSma && isRed &&
                (justClosed.High > currentSma
                    ? justClosed.Close < currentSma
                    : (currentSma - justClosed.High) < BounceProximityRatio * (justClosed.High - justClosed.Close))
            : justClosed.Open > currentSma && isGreen &&
                (justClosed.Low < currentSma
                    ? justClosed.Close > currentSma
                    : (justClosed.Low - currentSma) < BounceProximityRatio * (justClosed.Close - justClosed.Low));

        if (bounced) FireCrossSequenceEvent(period, "Rebote");
    }

    private void FireCrossSequenceEvent(int period, string eventLabel)
    {
        var direction = _crossUp ? "UP" : "DOWN";
        var colorName = SmaColorNames.TryGetValue(period, out var c) ? c : string.Empty;
        OnCrossSequenceEvent?.Invoke($"{eventLabel} {direction} SMA {period}({colorName})");
    }

    private decimal? Sma(int period, int endIndex)
    {
        if (endIndex < period - 1 || endIndex >= _closedCandles.Count) return null;
        decimal sum = 0;
        for (int i = endIndex - period + 1; i <= endIndex; i++) sum += _closedCandles[i].Close;
        return sum / period;
    }

    // ==================================================================================
    // T-Line + SMA20 breakout — ported from ChartPanel, now matching Live's multi-line,
    // per-panel-independent model: any number of T-Lines can be drawn on this instance (1h and
    // 15m RTH both get their own toggle from SimulatorForm), each evaluated independently
    // (_tLineSignalFiredFor is a HashSet, not a single bool). Still in-memory only — no
    // TLineStore, nothing about a practice T-Line should survive closing the simulator.
    // ==================================================================================

    private const int TLineSmaPeriod = 20;
    private readonly List<(long T1, decimal P1, long T2, decimal P2)> _tLines = new();
    private readonly HashSet<(long T1, decimal P1, long T2, decimal P2)> _tLineSignalFiredFor = new();
    private bool _tLineArmed;

    public async Task<bool> ToggleTLineModeAsync()
    {
        if (_webView.CoreWebView2 == null) return false;
        var result = await _webView.CoreWebView2.ExecuteScriptAsync("toggleTLine();");
        _tLineArmed = result == "true";
        return _tLineArmed;
    }

    // ---- P-Line ("price alert" line), ported from the live ChartPanel: single-click dashed horizontal line, single-shot (the tool disarms itself after one
    // placement). Each placed line is armed against the simulated spot: it fires OnPLineCrossedEvent once when the price reaches it from the side it was
    // placed on; the drawn line itself stays. Session-only.
    public async Task<bool> TogglePLineModeAsync()
    {
        if (_webView.CoreWebView2 == null) return false;
        var result = await _webView.CoreWebView2.ExecuteScriptAsync("togglePLine();");
        return result == "true";
    }

    public event Action? OnPLinePlacedEvent;
    public event Action<decimal, string>? OnPLineCrossedEvent;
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

    // Called by the Simulator with the spot at the chart clock after every render.
    public void EvaluatePLineCross(decimal price) => PLines.Cross(price, (line, direction) => OnPLineCrossedEvent?.Invoke(line, direction));

    public async Task ClearTLineAsync()
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync("clearDrawings();");
        _tLines.Clear();
        _tLineSignalFiredFor.Clear();
    }

    // ==================================================================================
    // DZ/SZ (Demand Zone / Supply Zone) — ported toggle from ChartPanel, plus a mirroring hook
    // (SimulatorForm listens for OnDzSzLineDrawn on the RTH+Overnight chart and forwards each
    // line to the 15m RTH chart's AddMirroredZoneLineAsync, at the same price).
    // ==================================================================================

    // Fires (fakeUtcTime, price, color) every time a DZ/SZ line is drawn on THIS chart.
    public event Action<long, decimal, string>? OnDzSzLineDrawn;

    // Fires (price1, price2) when a zone (demand+supply pair) gets deleted (select + Delete) on
    // THIS chart — SimulatorForm relays it to the sibling chart's RemoveMirroredZonePairAsync so
    // deleting from either the RTH or RTH+Overnight chart removes it from both.
    public event Action<decimal, decimal>? OnDzSzPairDeletedEvent;

    public async Task<bool> ToggleDzSzModeAsync()
    {
        if (_webView.CoreWebView2 == null) return false;
        var result = await _webView.CoreWebView2.ExecuteScriptAsync("toggleDzSz();");
        return result == "true";
    }

    // "Arrow" (diagonal, 2-click) — ported from the live ChartPanel/TwoPanelChartsControl, RTH
    // chart only (no "panel 1" equivalent here to also arm). Same toggle pattern as DZ/SZ. See
    // CoreWebView2_WebMessageReceived's "diagonal_arrow_placed"/"diagonal_arrow_deleted" cases for
    // the "Trigger Call/Put" wick-analysis arming this feeds.
    public async Task<bool> ToggleArrowModeAsync()
    {
        if (_webView.CoreWebView2 == null) return false;
        var result = await _webView.CoreWebView2.ExecuteScriptAsync("toggleArrow();");
        return result == "true";
    }

    // SMA20/40 + SMA100/200 trend ("up"/"down"/null each) — see ChartPanel.OnTrendStateChanged.
    public event Action<string?, string?>? OnTrendStateChanged;

    // CSS px per candle at this chart's current zoom (the ToS Imagen window draws its candles with the same width); null while the page is not up.
    internal async Task<double?> GetBarSpacingAsync()
    {
        if (_webView.CoreWebView2 == null) return null;
        var result = await _webView.CoreWebView2.ExecuteScriptAsync("chart.timeScale().options().barSpacing");
        return double.TryParse(result, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;
    }

    // The "1 Min Chart" button: same as a double click on the newest candle shown — the one forming at the
    // replay clock — through the same OnCandleDetailRequested path.
    public async Task RequestLastCandleDetailAsync()
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync("openCandleDetailForLast();");
    }

    // Double click on a candle of the 15m RTH chart -> the 15-minute bucket's start (UTC); see SimulatorForm.OpenCandleDetail.
    // The "Ask/Bid" button (same as ChartPanel's).
    public event Action<DateTime, bool>? OnAskBidCandlePicked;
    public async Task<bool> SetAskBidPickAsync(bool on) =>
        _webView.CoreWebView2 != null && await _webView.CoreWebView2.ExecuteScriptAsync($"setAskBidPick({(on ? "true" : "false")});") == "true";

    public event Action<DateTime, double?, double?, double?, string?>? OnCandleDetailRequested;

    // The user deleted the "open revisit" line (click + Delete) — the Simulator re-arms the opposite direction.
    public event Action? OnOpenRevisitDeleted;

    // Last trend state seen from the page + the header title, for the combined images' header strip
    // (CombinedChartHeader); the trend words also show in this panel's own header (_trendHost) and, when both trends agree, the reminder lines go to the log.
    private string? _trendShortDir, _trendLongDir;
    private readonly FlowLayoutPanel _trendHost;
    private readonly Label _trendLongLabel, _trendShortLabel;
    internal string HeaderTitle => _header.Text;
    internal IReadOnlyList<(string Text, Color Color)>? TrendHeaderSegments() =>
        CombinedChartHeader.TrendSegments(_trendShortDir, _trendLongDir);

    // Same as ChartPanel.OnSaltoSetupChanged — relayed to the 15m chart by SimulatorForm.
    public event Action<bool?, long[]>? OnSaltoSetupChanged;

    public async Task SetSaltoSetupAsync(bool? crossUp, long[] saltoDays)
    {
        if (_webView.CoreWebView2 == null) return;
        var upArg = crossUp == null ? "null" : (crossUp.Value ? "true" : "false");
        await _webView.CoreWebView2.ExecuteScriptAsync($"setSaltoSetup({upArg}, [{string.Join(",", saltoDays)}]);");
    }

    // Fired so SimulatorForm can (re)start its 15s auto-disarm countdown, same as the live app.
    public event Action? OnDiagonalArrowPlacedEvent;

    // Clears everything drawn on THIS chart (same as ClearTLineAsync — chart.html's
    // clearDrawings() is shared/global per WebView instance).
    public async Task ClearDzSzAsync()
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync("clearDrawings();");
        _dzSzPendingPrices.Clear();
        _demandZones.Clear();
        _supplyZones.Clear();
    }

    // ---- Demand/Supply Zone rebote — ported from ChartPanel.EvaluateDemandZoneRebounds/
    // EvaluateSupplyZoneRebounds. Log-only (no Telegram, no EventLogStore call here —
    // SimulatorForm's handler does that, since it's the one that knows the current symbol; see the
    // OnDemandZoneReboundEvent/OnSupplyZoneReboundEvent subscriptions). ----
    private readonly List<decimal> _dzSzPendingPrices = new();
    private readonly List<DemandZoneState> _demandZones = new();
    private readonly List<SupplyZoneState> _supplyZones = new();

    private sealed class DemandZoneState
    {
        public decimal Proximal; // green line — upper boundary (closer to price, zone is below it)
        public decimal Distal;   // red line — lower boundary
        public bool Entered;
        public bool Done;
    }

    private sealed class SupplyZoneState
    {
        public decimal Proximal; // green line — lower boundary (closer to price, zone is above it)
        public decimal Distal;   // red line — upper boundary
        public bool Entered;
        public bool Done;
    }

    // Fires (caption, price, proximal, distal) once per confirmed rebote.
    public event Action<string, decimal, decimal, decimal>? OnDemandZoneReboundEvent;
    public event Action<string, decimal, decimal, decimal>? OnSupplyZoneReboundEvent;

    // Same case-1/case-2 proximity idea as EvaluateCrossings' bounce detection — a candle whose
    // Low falls short of Proximal but within BounceProximityRatio of the rejection move's size
    // (Close - Low) still counts as touching it. See ChartPanel's identical copy for the full
    // rationale.
    private void EvaluateDemandZoneRebounds(CandleData justClosed)
    {
        foreach (var zone in _demandZones)
        {
            if (zone.Done) continue;

            if (!zone.Entered)
            {
                var touchedOrClose = justClosed.Low <= zone.Proximal ||
                    (justClosed.Low - zone.Proximal) < BounceProximityRatio * (justClosed.Close - justClosed.Low);
                if (!touchedOrClose) continue;
                zone.Entered = true;
            }

            if (justClosed.Low < zone.Distal)
            {
                zone.Done = true;
                continue;
            }

            if (justClosed.Close > zone.Proximal)
            {
                zone.Done = true;
                var caption = $"Rebote en Zona de Demanda — cierre {justClosed.Close:F2} (Proximal {zone.Proximal:F2}, Distal {zone.Distal:F2})";
                OnDemandZoneReboundEvent?.Invoke(caption, justClosed.Close, zone.Proximal, zone.Distal);
            }
        }
    }

    // Supply Zone rebote — exact mirror, flipped (High instead of Low, broken if High > Distal,
    // confirmed if Close ends up back BELOW Proximal). See ChartPanel's identical copy.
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
                zone.Done = true;
                continue;
            }

            if (justClosed.Close < zone.Proximal)
            {
                zone.Done = true;
                var caption = $"Rebote en Zona de Supply — cierre {justClosed.Close:F2} (Proximal {zone.Proximal:F2}, Distal {zone.Distal:F2})";
                OnSupplyZoneReboundEvent?.Invoke(caption, justClosed.Close, zone.Proximal, zone.Distal);
            }
        }
    }

    // Adds a DZ/SZ line to THIS chart without arming click mode — used to mirror a line drawn on
    // another chart. fakeUtcTime is the same "ET wall-clock digits disguised as UTC" epoch value
    // ToFakeUtcEpochSeconds/chart.html candles already use, so it can be forwarded verbatim from
    // one chart's OnDzSzLineDrawn straight into another's AddMirroredZoneLineAsync.
    public async Task AddMirroredZoneLineAsync(long fakeUtcTime, decimal price, string color)
    {
        if (_webView.CoreWebView2 == null) return;
        var priceStr = price.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _webView.CoreWebView2.ExecuteScriptAsync($"addMirroredZoneLine({fakeUtcTime}, {priceStr}, '{color}');");
    }

    // Removes a zone (demand+supply pair, matched by price) on THIS chart — called on the sibling
    // chart when OnDzSzPairDeletedEvent fires elsewhere, so a delete on either the RTH or
    // RTH+Overnight chart removes the zone from both.
    public async Task RemoveMirroredZonePairAsync(decimal price1, decimal price2)
    {
        if (_webView.CoreWebView2 == null) return;
        var p1Str = price1.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var p2Str = price2.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _webView.CoreWebView2.ExecuteScriptAsync($"removeMirroredZonePair({p1Str}, {p2Str});");
    }

    public async Task ClearMirroredZoneLinesAsync()
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync("clearMirroredZoneLines();");
    }

    private void CoreWebView2_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;

            if (type == "dzsz")
            {
                var dzTime  = root.GetProperty("time").GetInt64();
                var dzPrice = root.GetProperty("price").GetDecimal();
                var dzColor = root.GetProperty("color").GetString() ?? "#26a69a";
                OnDzSzLineDrawn?.Invoke(dzTime, dzPrice, dzColor);

                // Every 2 lines form a pair — only a genuine demand zone (green/"demand" line
                // above red/"supply") gets tracked for rebote detection (same geometry chart.html's
                // own fill uses). Only relevant on this chart (RTH+Overnight — the only one with
                // DZ/SZ armed), harmless no-op on the mirror-only RTH chart since nothing evaluates it there.
                _dzSzPendingPrices.Add(dzPrice);
                if (_dzSzPendingPrices.Count == 2)
                {
                    var (demandPrice, supplyPrice) = (_dzSzPendingPrices[0], _dzSzPendingPrices[1]);
                    _dzSzPendingPrices.Clear();
                    if (demandPrice > supplyPrice)
                        _demandZones.Add(new DemandZoneState { Proximal = demandPrice, Distal = supplyPrice });
                    else if (demandPrice < supplyPrice)
                        _supplyZones.Add(new SupplyZoneState { Proximal = demandPrice, Distal = supplyPrice });
                }
                return;
            }

            if (type == "dzsz_delete")
            {
                var price1 = root.GetProperty("price1").GetDecimal();
                var price2 = root.GetProperty("price2").GetDecimal();
                OnDzSzPairDeletedEvent?.Invoke(price1, price2);
                return;
            }

            if (type == "diagonal_arrow_placed")
            {
                OnDiagonalArrowPlacedEvent?.Invoke();
                var arrowP1 = root.GetProperty("p1").GetDecimal();
                var arrowP2 = root.GetProperty("p2").GetDecimal();
                var arrowRed = root.GetProperty("red").GetBoolean();
                HandleDiagonalArrowPlaced(arrowP1, arrowP2, arrowRed);
                return;
            }

            if (type == "trade_marks_delete")
            {
                string? tmPair = root.TryGetProperty("pairId", out var tmp) && tmp.ValueKind == JsonValueKind.String ? tmp.GetString() : null;
                decimal? tmStrike = root.TryGetProperty("strike", out var tms) && tms.ValueKind == JsonValueKind.Number ? tms.GetDecimal() : null;
                if (tmPair != null) _tradeSpotMarks.RemoveAll(m => m.PairId == tmPair);
                OnTradeMarksDeletedEvent?.Invoke(tmPair, tmStrike);
                return;
            }

            if (type == "salto_setup")
            {
                OnSaltoSetupChanged?.Invoke(ChartPanel.ParseSaltoCrossUp(root), ChartPanel.ParseSaltoDays(root));
                return;
            }

            if (type == "open_revisit_deleted")
            {
                OnOpenRevisitDeleted?.Invoke();
                return;
            }

            if (type == "askbid_candle")
            {
                if (root.TryGetProperty("time", out var abTime) && abTime.TryGetInt64(out var abSeconds) && root.TryGetProperty("up", out var abUp))
                    OnAskBidCandlePicked?.Invoke(CandleAggregation.FifteenMinRthBucketStartUtc(ChartPanel.UtcFromFakeEpochSeconds(abSeconds)), abUp.GetBoolean());
                return;
            }

            if (type == "candle_detail")
            {
                if (root.TryGetProperty("time", out var cdTime) && cdTime.TryGetInt64(out var cdSeconds))
                    OnCandleDetailRequested?.Invoke(CandleAggregation.FifteenMinRthBucketStartUtc(ChartPanel.UtcFromFakeEpochSeconds(cdSeconds)),
                        ChartPanel.ReadNullableDouble(root, "priceMin"), ChartPanel.ReadNullableDouble(root, "priceMax"), ChartPanel.ReadNullableDouble(root, "barSpacing"),
                        root.TryGetProperty("lines", out var cdLines) && cdLines.ValueKind == JsonValueKind.Array ? cdLines.GetRawText() : null);
                return;
            }

            if (type == "trend_state")
            {
                var shortDir = root.TryGetProperty("shortDir", out var sd) && sd.ValueKind == JsonValueKind.String ? sd.GetString() : null;
                var longDir = root.TryGetProperty("longDir", out var ld) && ld.ValueKind == JsonValueKind.String ? ld.GetString() : null;
                _trendShortDir = shortDir;
                _trendLongDir = longDir;
                var trendSegs = ChartPanel.TrendLogSegments(shortDir, longDir);
                if (trendSegs == null) _trendHost.Visible = false;
                else
                {
                    _trendLongLabel.Text = trendSegs[0].Text; _trendLongLabel.ForeColor = trendSegs[0].Color ?? Color.White;
                    _trendShortLabel.Text = trendSegs[2].Text; _trendShortLabel.ForeColor = trendSegs[2].Color ?? Color.White;
                    _trendHost.Visible = true;
                }
                OnTrendStateChanged?.Invoke(shortDir, longDir);
                return;
            }

            if (type == "diagonal_arrow_deleted")
            {
                HandleDiagonalArrowDeleted(root.GetProperty("red").GetBoolean());
                return;
            }

            if (type == "pline_add")
            {
                PLines.Add(root.GetProperty("price").GetDecimal(), root.GetProperty("direction").GetString() ?? "above");
                return;
            }
            if (type == "pline_delete")
            {
                var deleted = root.GetProperty("price").GetDecimal();
                PLines.Remove(deleted);
                return;
            }
            if (type == "pline_placed")
            {
                OnPLinePlacedEvent?.Invoke(); // the single-shot tool disarmed itself: the button's color resets
                return;
            }

            if (type != "tline" && type != "tline_delete") return;

            var t1 = root.GetProperty("t1").GetInt64();
            var p1 = root.GetProperty("p1").GetDecimal();
            var t2 = root.GetProperty("t2").GetInt64();
            var p2 = root.GetProperty("p2").GetDecimal();

            if (type == "tline")
            {
                _tLines.Add((t1, p1, t2, p2));
            }
            else
            {
                _tLines.Remove((t1, p1, t2, p2));
                _tLineSignalFiredFor.Remove((t1, p1, t2, p2));
            }
        }
        catch
        {
            // Malformed/unexpected message — ignore, not fatal.
        }
    }

    private void EvaluateTLineSignal(CandleData justClosed)
    {
        if (_tLines.Count == 0) return;

        if (_closedCandles.Count < TLineSmaPeriod) return;
        var sma20 = Sma(TLineSmaPeriod, _closedCandles.Count - 1);
        if (sma20 == null) return;

        var candleTimeSec = new DateTimeOffset(DateTime.SpecifyKind(justClosed.Time, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var timeframeLabel = _mode == ChartPanelMode.Hourly15 ? "Hora" : "15Min RTH";

        // Every T-Line on this panel is evaluated independently — each fires its own signal at
        // most once (see _tLineSignalFiredFor), same as ChartPanel's live equivalent.
        foreach (var line in _tLines.ToList())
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
            OnTLineSignalEvent?.Invoke($"CT {direction} en {timeframeLabel} — cierre {justClosed.Close:F2} (T-Line {tLineValue:F2}, SMA{TLineSmaPeriod} {sma20.Value:F2})");
        }
    }

    private static decimal TLineValueAt(long t1, decimal p1, long t2, decimal p2, long atTime)
    {
        if (t2 == t1) return p1;
        var slope = (p2 - p1) / (t2 - t1);
        return p1 + slope * (atTime - t1);
    }

    // ==================================================================================
    // "Abriendo la Volatilidad" — ported from ChartPanel. Only relevant on the Fifteen_RTH
    // instance; armed externally (SimulatorForm) when the Hourly15 instance resolves a
    // PisoTechoCruce/"Techo" outcome. Evaluated once per replayed closed candle (no live ticks
    // in the simulator), against that candle's own Close, instead of a continuous price feed.
    // ==================================================================================

    private const int VolatilityBollingerPeriod = 20;
    private const decimal VolatilityBollingerMult = 2m;
    private const int VolatilityWidthLookback = 1;

    private bool _volatilityOpeningArmed;
    private bool _volatilityOpeningFired;
    private bool _volatilityOpeningBullish; // true = Techo/CALL watch (upper band), false = Piso/PUT watch (lower band)

    public event Action<string>? OnVolatilityOpeningEvent;

    // Informational only, log-only — see ChartPanel's identical copy for the full rationale: fires
    // once at arm time if the bands are already widening right then, without waiting for the spot
    // to touch a band (that's still what OnVolatilityOpeningEvent itself requires).
    public event Action<string>? OnVolatilityAlreadyOpenEvent;

    public void ArmVolatilityOpeningWatch(bool bullish)
    {
        if (_volatilityOpeningFired) return;
        _volatilityOpeningArmed = true;
        _volatilityOpeningBullish = bullish;

        var current = BollingerBandsAt(_closedCandles.Count - 1);
        var earlier = BollingerBandsAt(_closedCandles.Count - 1 - VolatilityWidthLookback);
        if (current == null || earlier == null) return;

        var currentWidth = current.Value.Upper - current.Value.Lower;
        var earlierWidth = earlier.Value.Upper - earlier.Value.Lower;
        if (currentWidth <= earlierWidth) return;

        var bandLabel = bullish ? "Superior" : "Inferior";
        var caption = $"Bandas de Bollinger ya abiertas al armar — ancho {currentWidth:F2} (vs {earlierWidth:F2} hace {VolatilityWidthLookback} velas) — esperando que el spot toque la Banda {bandLabel}";
        OnVolatilityAlreadyOpenEvent?.Invoke(caption);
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

    private void EvaluateVolatilityOpening(decimal lastPrice)
    {
        if (!_volatilityOpeningArmed || _volatilityOpeningFired) return;
        var current = BollingerBandsAt(_closedCandles.Count - 1);
        var earlier = BollingerBandsAt(_closedCandles.Count - 1 - VolatilityWidthLookback);
        if (current == null || earlier == null) return;
        var currentWidth = current.Value.Upper - current.Value.Lower;
        var earlierWidth = earlier.Value.Upper - earlier.Value.Lower;
        if (currentWidth <= earlierWidth) return;

        if (_volatilityOpeningBullish)
        {
            if (lastPrice < current.Value.Upper) return;
        }
        else
        {
            if (lastPrice > current.Value.Lower) return;
        }

        _volatilityOpeningFired = true;
        var bandLabel = _volatilityOpeningBullish ? "Superior" : "Inferior";
        var bandValue = _volatilityOpeningBullish ? current.Value.Upper : current.Value.Lower;
        var caption = $"Abriendo la Volatilidad — spot {lastPrice:F2} toca Banda {bandLabel} {bandValue:F2}";
        OnVolatilityOpeningEvent?.Invoke(caption);
    }

    // ==================================================================================
    // "PM" (Punto Medio / SMA20 slope) — ported from ChartPanel.EvaluatePuntoMedioSlope. Green
    // when SMA20 is tilting up (current > a few candles ago), red when tilting down. Fired as an
    // event, same as the live version, so SimulatorForm can coordinate both panels (bigger text
    // when 1h and 15m RTH PM agree) the same way MultiChartForm does for the live charts.
    // ==================================================================================

    public event Action<bool>? OnPuntoMedioLevelEvent;

    private void EvaluatePuntoMedioSlope()
    {
        if (_mode != ChartPanelMode.Hourly15 && _mode != ChartPanelMode.Fifteen_RTH) return;

        var smaNow = Sma(VolatilityBollingerPeriod, _closedCandles.Count - 1);
        var smaEarlier = Sma(VolatilityBollingerPeriod, _closedCandles.Count - 1 - VolatilityWidthLookback);
        if (smaNow == null || smaEarlier == null || smaNow == smaEarlier) return; // no clear tilt yet

        var bullish = smaNow > smaEarlier;
        OnPuntoMedioLevelEvent?.Invoke(bullish);
    }

    public async Task MarkPuntoMedioAsync(bool bullish, bool large)
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"updatePuntoMedio({(bullish ? "true" : "false")}, {(large ? "true" : "false")});");
    }

    // "D.PM"/"BB" (Daily) + yellow reference line — same JS calls ChartPanel's live version uses.
    // Computed by SimulatorForm (which has the symbol/_hourlyCandles/_simDate this panel doesn't
    // carry) — see SimulatorForm.EvaluateDailyPmAndBb — this panel just forwards to chart.html.
    public async Task MarkDailyPuntoMedioAsync(bool bullish)
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"updateDailyPuntoMedio({(bullish ? "true" : "false")});");
    }

    public async Task MarkDailyBbAsync(bool open)
    {
        if (_webView.CoreWebView2 == null) return;
        await _webView.CoreWebView2.ExecuteScriptAsync($"updateDailyBb({(open ? "true" : "false")});");
    }

    public async Task MarkDailyPmLineAsync(decimal price, long anchorFakeEpoch)
    {
        if (_webView.CoreWebView2 == null) return;
        var priceStr = price.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _webView.CoreWebView2.ExecuteScriptAsync($"markDailyPmLine({anchorFakeEpoch}, {priceStr});");
    }

    // Daily Bollinger Band(20,2) white reference lines — same JS call ChartPanel's live version
    // uses (see its own comment); ported here for the 1h panel only, per explicit request.
    public async Task MarkDailyBollingerBandsAsync(decimal upper, decimal lower, long anchorFakeEpoch)
    {
        if (_webView.CoreWebView2 == null) return;
        var upperStr = upper.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var lowerStr = lower.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _webView.CoreWebView2.ExecuteScriptAsync($"markDailyBollingerBands({anchorFakeEpoch}, {upperStr}, {lowerStr});");
    }

    // "Stk Call"/"Stk Put" — ported from the live ChartPanel, same setStkCallLines/setStkPutLines
    // JS primitive. RTH chart only, per explicit request.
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

    // Simulator-only "Trigger Call/Put" Ask(frozen)/Bid(live)/PnL% labels — only takes effect on
    // strikes whose Stk Call/Put line is already showing (see chart.html's setStkCallLabels' own
    // comment). SimulatorForm computes the formatted Ask/Bid text and the PnL sign; chart.html
    // colors each piece independently (Ask green, Bid orange, PnL green/red).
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

    // Running Min/Max PnL% shown next to the strike price label, right-justified — runs
    // continuously the whole time Stk Call/Put is on, no 1st-15m-candle window (unlike the
    // trigger-fed Ask/Bid/PnL% above the line). Ported from ChartPanel's identical method.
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

    // ==================================================================================
    // "BB" (bands currently widening) + "Δ" (distance to nearest band) — ported from ChartPanel.
    // EvaluateBollingerWideningLabel. Purely visual, continuous, independent of the armed/fired
    // Abriendo la Volatilidad watch above — just reflects "are the bands opening right now" and,
    // while price is still between them, how far it is from whichever one is closer.
    // ==================================================================================

    private void EvaluateBollingerWideningLabel(decimal livePrice)
    {
        if (_mode != ChartPanelMode.Fifteen_RTH && _mode != ChartPanelMode.Hourly15) return;

        var current = BollingerBandsAt(_closedCandles.Count - 1);
        var earlier = BollingerBandsAt(_closedCandles.Count - 1 - VolatilityWidthLookback);
        bool show = false;
        if (current != null && earlier != null)
        {
            var currentWidth = current.Value.Upper - current.Value.Lower;
            var earlierWidth = earlier.Value.Upper - earlier.Value.Lower;
            show = currentWidth > earlierWidth;
        }

        if (!show)
        {
            _ = MarkBollingerWideningAsync(false, false);
            _ = MarkBollingerDeltaAsync(false, 0);
            return;
        }

        var smaNow = Sma(VolatilityBollingerPeriod, _closedCandles.Count - 1);
        var smaEarlier = Sma(VolatilityBollingerPeriod, _closedCandles.Count - 1 - VolatilityWidthLookback);
        if (smaNow == null || smaEarlier == null) return; // no PM color available yet — leave as-is

        var bullish = smaNow > smaEarlier;
        _ = MarkBollingerWideningAsync(true, bullish);

        if (current != null && livePrice > current.Value.Lower && livePrice < current.Value.Upper)
        {
            var delta = Math.Min(current.Value.Upper - livePrice, livePrice - current.Value.Lower);
            _ = MarkBollingerDeltaAsync(true, delta, bullish);
        }
        else
        {
            _ = MarkBollingerDeltaAsync(false, 0);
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
    // Bridges the simulator's "resend the whole candle list every step" model into the live
    // chart's "evaluate once when a candle closes" model — a candle is treated as closed once a
    // NEWER one appears after it in the list (the last candle in the list is always assumed
    // still-forming, same as the live chart's _liveBucket). Handles jumps of more than 1 candle
    // (e.g. the "Ir a hora" buttons) by evaluating every newly-closed candle in order, not just
    // the latest one, so the Cross-SMA sequence never skips a step.
    // ==================================================================================
    private void EvaluateNewlyClosedCandles(List<CandleData> candles, DateOnly simDate)
    {
        var closedNow = candles.Count > 0 ? candles.Take(candles.Count - 1).ToList() : new List<CandleData>();

        // A step going backwards (◀) or a jump to an earlier time must roll the sequence state
        // back too, or re-evaluating from scratch would replay already-fired events.
        if (closedNow.Count < _closedCandles.Count)
        {
            _closedCandles.Clear();
            _crossArmedPeriods.Clear();
            _crossActivePeriod = null;
            _crossFinished = false;
            _tLineSignalFiredFor.Clear();
            foreach (var zone in _demandZones) { zone.Entered = false; zone.Done = false; }
            foreach (var zone in _supplyZones) { zone.Entered = false; zone.Done = false; }
            foreach (var watch in _pisoTechoWatches) watch.Done = false;
            _volatilityOpeningArmed = false;
            _volatilityOpeningFired = false;
            _sma20TechoTouched = false;
        }

        for (int i = _closedCandles.Count; i < closedNow.Count; i++)
        {
            _closedCandles.Add(closedNow[i]);
            EvaluateCrossings(closedNow[i]);
            EvaluateTLineSignal(closedNow[i]);
            EvaluateDemandZoneRebounds(closedNow[i]);
            EvaluateSupplyZoneRebounds(closedNow[i]);
            EvaluatePisoTechoWatches(closedNow[i]);
            EvaluateVolatilityOpening(closedNow[i].Close);
        }

        // Every step, not just newly-closed candles — the forming (last) candle's Close already
        // tracks the latest known price for this step, so the gap-cross can resolve mid-candle.
        // Same for PM/BB/Δ — all 3 are purely-visual continuous indicators, meant to track
        // whatever price is currently showing, same as the live chart re-evaluates them on every tick.
        if (candles.Count > 0)
        {
            EvaluatePisoTechoGapLive(candles[^1]);
            EvaluatePuntoMedioSlope();
            EvaluateBollingerWideningLabel(candles[^1].Close);
        }
    }
}
