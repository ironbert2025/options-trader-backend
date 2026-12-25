using OptionsTrader.Application.DTOs.Options;
using OptionsTrader.Application.DTOs.Streaming;
using OptionsTrader.Application.Interfaces;
using OptionsTrader.Domain.Enums;
using OptionsTrader.Infrastructure.Schwab;
using System.Linq;

namespace OptionsTrader.WinForms;

// Panel 1 (1h) + panel 2 (15m RTH) — their ChartPanel instances, their own toolbars, and all
// event wiring that only ever involves those two panels — extracted out of MultiChartForm into a
// real UserControl so it can be embedded natively (correct keyboard routing, e.g. Delete on a
// selected T-Line) either inside MultiChartForm (alongside its own panel 3) or directly on
// Form1's "Charts" tab (no panel 3, no Form-in-Form embedding hack).
//
// Also owns the mirrored options grid ("Hoy"/"Próxima" tabs, click-to-trade) and mirrored trades
// grid (Close-button forwarding) — these aren't panel-1/2-specific in what they display (they
// mirror Form1's OWN quotes/trades, same as panel 3's own screenshot features), but Form1's
// Charts tab only ever constructs ONE TwoPanelChartsControl and never a MultiChartForm, so they
// live here too rather than being duplicated in both places. MultiChartForm's popup window still
// shows them exactly as before, now via this control instead of its own inline construction.
//
// A handful of toolbar controls that live in THIS control's own toolbar but also need to affect
// MultiChartForm's panel 3 (the shared ATH checkbox, H-Line button, and Text button/textbox — see
// MultiChartForm's own constructor) are exposed as public properties/events so MultiChartForm can
// attach an ADDITIONAL handler for its own panel 3, on top of this control's internal handling of
// panel 1/2 — see AthCheckBox/HLineButton/TextButton/ChartTextTextBox/OnTextPlaced below.
public class TwoPanelChartsControl : UserControl
{
    // "ToS Imagen": one window per instance; a second click brings it to the front. It goes with this control.
    private ToSImageForm? _tosImage;

    internal void ShowTosImage()
    {
        if (_rthPanel is not { } panel) return;
        if (_tosImage is { IsDisposed: false } open)
        {
            if (open.WindowState == FormWindowState.Minimized) open.WindowState = FormWindowState.Normal;
            open.Activate();
            return;
        }
        var window = new ToSImageForm(_symbol, panel.GetMinuteCandles, panel.GetBarSpacingAsync, tradeMarks: () => panel.TradeSpotMarks, strikeLines: panel.GetStrikeLinesAsync);
        _tosImage = window;
        window.AttachPLines(panel.PLines);
        window.ZoneFired += row => _ = SendZoneSignalAsync(window, row);
        window.EtfsRequested += () => _form1.ShowEtfTosImages(panel.GetBarSpacingAsync); // the ETFs window draws its candles as wide as this panel 2's
        void CloseWithCharts(object? s, EventArgs e) { if (!window.IsDisposed) window.Close(); }
        Disposed += CloseWithCharts;
        window.FormClosed += (s, e) => Disposed -= CloseWithCharts;
        window.Show();
    }

    // A rebound signal at one of the user's zones: the options grid scrolls to the side that trades it (Supply -> Puts below, Demand -> Calls
    // above) and then three images go to Telegram: ToS Imagen, panels 1 + 2 together and the options grid. Sent every time, whatever the
    // ticker's Telegram toggle says. An image that cannot be taken does not hold back the others.
    private async Task SendZoneSignalAsync(ToSImageForm window, ZoneJournal.Row row)
    {
        try
        {
            if (IsDisposed) return;
            var supply = row.Kind == "SZ";
            ScrollOptionsGridToSide(supply);
            await Task.Delay(800); // the grid and the signal arrow are on screen by now

            var (botToken, chatId) = TelegramSettingsStore.Load();
            if (string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(chatId))
            {
                LogTelegramPushFailure("Bot Token o Chat ID vacío");
                return;
            }

            var folder = @"C:\OptionsTraderPush";
            Directory.CreateDirectory(folder);
            var stem = Path.Combine(folder, $"{_symbol.TrimStart('$')}_Zona_{DateTime.Now:yyyyMMdd_HHmmss}");
            var images = new List<(string Path, string Label)>();

            try // the grid first: right after the scroll, before a refresh can move it
            {
                if (_tabOptions is { IsHandleCreated: true, Width: > 0, Height: > 0 } tabs)
                {
                    using var bmp = new Bitmap(tabs.Width, tabs.Height);
                    tabs.DrawToBitmap(bmp, new Rectangle(Point.Empty, tabs.Size));
                    bmp.Save(stem + "_opts.png", System.Drawing.Imaging.ImageFormat.Png);
                    images.Add((stem + "_opts.png", supply ? "Opciones (Puts)" : "Opciones (Calls)"));
                }
            }
            catch (Exception ex) { LogTelegramPushFailure($"grid de opciones: {ex.Message}"); }

            try
            {
                if (!window.IsDisposed && await window.CaptureChartPngAsync() is { } png)
                {
                    await File.WriteAllBytesAsync(stem + "_tos.png", png);
                    images.Insert(0, (stem + "_tos.png", "ToS Imagen"));
                }
                else LogTelegramPushFailure("ToS Imagen no se pudo capturar (¿minimizada?)");
            }
            catch (Exception ex) { LogTelegramPushFailure($"ToS Imagen: {ex.Message}"); }

            try
            {
                using var combined = await CaptureCombinedChartImageAsync();
                if (combined != null)
                {
                    combined.Save(stem + "_charts.png", System.Drawing.Imaging.ImageFormat.Png);
                    images.Insert(Math.Min(1, images.Count), (stem + "_charts.png", "Charts 1h / 15m"));
                }
                else LogTelegramPushFailure("No se pudo capturar el snapshot combinado de los charts.");
            }
            catch (Exception ex) { LogTelegramPushFailure($"charts: {ex.Message}"); }

            var caption = $"{_symbol} — Rebote en {(supply ? "Supply" : "Demand")} {row.Proximal:F2} / {row.Distal:F2} · vela {row.FiredBar}";
            foreach (var (path, label) in images)
            {
                var (ok, detail, messageId) = await TelegramNotifier.SendPhotoAsync(botToken, chatId, path, $"{caption}\n{label}");
                if (ok && messageId.HasValue)
                    TelegramPushStore.Append(new TelegramPush(messageId.Value, chatId, _symbol, "ZoneSignal", DateTime.Now));
                if (!ok) LogTelegramPushFailure(detail);
            }
        }
        catch (Exception ex) { LogTelegramPushFailure(ex.Message); }
    }

    // The ToS Imagen window's picture as a file (for Telegram), or null when that window is not open or cannot be captured (minimized). Never throws.
    // Settings > BB Vol: shows or hides the arrows of panel 2.
    internal void ApplyBbVolVisibility(bool visible) { if (_rthPanel != null) _ = _rthPanel.SetBbVolVisibleAsync(visible); }

    internal async Task<string?> CaptureTosImageFileAsync()
    {
        try
        {
            if (_tosImage is not { IsDisposed: false } window) { LogTelegramPushFailure("ToS Imagen cerrada: se envía sin ella"); return null; }
            if (await window.CaptureChartPngAsync() is not { } png) { LogTelegramPushFailure("ToS Imagen no se pudo capturar (¿minimizada?)"); return null; }
            var folder = @"C:\OptionsTraderPush";
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"{_symbol.TrimStart('$')}_Close_{DateTime.Now:yyyyMMdd_HHmmss_fff}_tos.png");
            await File.WriteAllBytesAsync(path, png);
            return path;
        }
        catch { return null; }
    }

    // The trades grid of this control (where the practices live) as a file for Telegram. Null when it cannot be drawn.
    private string? SaveTradesGridPicture()
    {
        try
        {
            if (_dgvTrades is not { IsHandleCreated: true, Width: > 0, Height: > 0 } grid) return null;
            var folder = @"C:\OptionsTraderPush";
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"{_symbol.TrimStart('$')}_Close_{DateTime.Now:yyyyMMdd_HHmmss_fff}_trades.png");
            using var bmp = new Bitmap(grid.Width, grid.Height);
            grid.DrawToBitmap(bmp, new Rectangle(Point.Empty, grid.Size));
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            return path;
        }
        catch { return null; }
    }

    internal Label PollingTimeLabel { get; } = new()
    {
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.TopLeft,
        Padding = new Padding(14, 2, 0, 0),
        Font = new Font("Microsoft Sans Serif", 8.25F, FontStyle.Bold),
        ForeColor = Color.DarkGoldenrod
    };

    private readonly SchwabStreamerClient _historyClient;
    private readonly ICandleFeed _liveFeed;
    private readonly string _symbol;
    private readonly Form1 _form1;

    // "Stk Call"/"Stk Put" toggle state + the strikes captured when each was last turned on —
    // needed so the "Trigger Call/Put" Ask/Bid/PnL% tracking below knows whether there's anything
    // to attach to, and which exact strikes. Ported from the Simulator's identical fields.
    private bool _stkCallOn;
    private bool _stkPutOn;
    private List<decimal> _stkCallStrikes = new();
    private List<decimal> _stkPutStrikes = new();

    // ΔSpot estimate textbox — read at the moment the trigger fires or "Reset Stk" is pressed (see
    // LogProjectedStkEstimate), next to the Poll(s) control. Built in the constructor (below), so
    // any use before that point (shouldn't happen) is guarded with a null check.
    private TextBox? _txtDeltaSpot;

    // Live spot price, updated from every raw tick (rthPanel.OnLiveTick fires premarket too) — used
    // by Stk Call/Put to pick the 4 nearest strikes when clicked BEFORE market open, since Form1's
    // own quote polling (and therefore GetQuoteSnapshot's OtmCalls/OtmPuts) doesn't run premarket
    // and can be stale relative to how far the spot has actually moved overnight by click time.
    private decimal? _lastLiveSpotPrice;

    // Picks the 4 strikes closest to _lastLiveSpotPrice from the full (unfiltered) chain — Call:
    // closest 4 AT/ABOVE spot; Put: closest 4 AT/BELOW spot — ignoring whatever stale OTM/spot
    // classification the snapshot itself carries, since only the STRIKE VALUES need to still be
    // valid (they don't change intraday), not the rest of that quote's data. Falls back to null if
    // there's no live tick yet or no chain data at all, so the caller can fall back to the normal
    // (market-open) path.
    private List<decimal>? PickStrikesNearLiveSpot(bool isCall)
    {
        if (_lastLiveSpotPrice is not { } spot) return null;
        var allQuotes = _form1.GetQuoteSnapshot(_symbol)?.AllQuotes;
        if (allQuotes == null || allQuotes.Count == 0) return null;

        var side = isCall ? OptionType.Call : OptionType.Put;
        var strikes = allQuotes.Where(q => q.OptionType == side).Select(q => q.StrikePrice).Distinct();
        var picked = isCall
            ? strikes.Where(s => s >= spot).OrderBy(s => s).Take(4)
            : strikes.Where(s => s <= spot).OrderByDescending(s => s).Take(4);
        var result = picked.ToList();
        return result.Count > 0 ? result : null;
    }

    // Running Min/Max PnL% shown next to the strike label (right-justified) — UNLIKE the
    // trigger-fed Ask/Bid/PnL% below, this runs continuously for as long as Stk Call/Put stays ON,
    // no 1st-15m-candle window, per explicit request. Captured fresh (Min/Max reset) whenever the
    // Stk button toggles ON, and again whenever "Reset Stk" re-arms that side.
    private sealed class StkMinMaxEntry
    {
        public decimal Strike;
        public decimal EntryAsk;
        public decimal? MinPct; // only ever tracks NEGATIVE values, like Form1's own UpdatePnLMinMax
        public decimal? MaxPct; // only ever tracks POSITIVE values
    }
    private readonly List<StkMinMaxEntry> _callMinMax = new();
    private readonly List<StkMinMaxEntry> _putMinMax = new();

    private void CaptureStkMinMax(bool isCall)
    {
        var list = isCall ? _callMinMax : _putMinMax;
        list.Clear();
        foreach (var (strike, ask) in CaptureStkEntries(isCall))
            list.Add(new StkMinMaxEntry { Strike = strike, EntryAsk = ask });
    }

    private async Task UpdateStkMinMaxAsync(List<OptionQuoteDto> otmCalls, List<OptionQuoteDto> otmPuts, ChartPanel? rthPanel)
    {
        if (rthPanel == null) return;
        await UpdateOneStkMinMaxSideAsync(_callMinMax, otmCalls, isCall: true, rthPanel);
        await UpdateOneStkMinMaxSideAsync(_putMinMax, otmPuts, isCall: false, rthPanel);
    }

    private async Task UpdateOneStkMinMaxSideAsync(List<StkMinMaxEntry> list, List<OptionQuoteDto> quotes, bool isCall, ChartPanel rthPanel)
    {
        if (list.Count == 0) return;

        var payload = new List<(decimal Price, string? MinText, string? MaxText)>();
        foreach (var entry in list)
        {
            var bid = quotes.FirstOrDefault(q => q.StrikePrice == entry.Strike)?.Bid;
            if (bid == null || entry.EntryAsk <= 0) continue;
            var pnlPct = (bid.Value - entry.EntryAsk) / entry.EntryAsk * 100;
            if (pnlPct < 0 && (entry.MinPct == null || pnlPct < entry.MinPct)) entry.MinPct = pnlPct;
            if (pnlPct > 0 && (entry.MaxPct == null || pnlPct > entry.MaxPct)) entry.MaxPct = pnlPct;
            payload.Add((entry.Strike, entry.MinPct.HasValue ? $"{entry.MinPct:F1}%" : null, entry.MaxPct.HasValue ? $"+{entry.MaxPct:F1}%" : null));
        }
        if (payload.Count == 0) return;

        if (isCall) await rthPanel.SetStkCallMinMaxAsync(payload);
        else await rthPanel.SetStkPutMinMaxAsync(payload);
    }

    // "Trigger Call/Put" Ask(frozen)/Bid(live)/PnL% tracking — only starts if the matching Stk
    // Call/Put button is ON at the moment the trigger fires; does nothing otherwise. Two
    // independent tracks (not one shared "which side" flag) so Call and Put can each be
    // armed/reset on their own — e.g. the "Reset Stk" button below can restart both at once if
    // both Stk buttons are on. Ported from the Simulator's identical StkTrackState.
    private sealed class StkTrackState
    {
        public List<(decimal Strike, decimal FrozenAsk)> Entries = new();
        // false = armed by the wick trigger (only updates live during the session's real 1st 15m
        // candle, 9:30-9:45 ET). true = armed/reset by the manual "Reset Stk" button (updates live
        // indefinitely until that button is pressed again).
        public bool Manual;
    }
    private readonly StkTrackState _callTrack = new();
    private readonly StkTrackState _putTrack = new();

    // Round-trip broker commission per contract, in premium units (1.30 USD / 100 shares) — fixed,
    // per explicit request (no UI to change it). Same value as the Simulator's own constant.
    private const decimal FixedCostPerContract = 0.013m;

    private List<(decimal Strike, decimal FrozenAsk)> CaptureStkEntries(bool isCall)
    {
        var strikes = isCall ? _stkCallStrikes : _stkPutStrikes;
        var quotes = _form1.GetQuoteSnapshot(_symbol)?.AllQuotes ?? new List<OptionQuoteDto>();
        var side = isCall ? OptionType.Call : OptionType.Put;
        return strikes
            .Select(strike => (Strike: strike, Ask: quotes.FirstOrDefault(q => q.OptionType == side && q.StrikePrice == strike)?.Ask))
            .Where(e => e.Ask.HasValue)
            .Select(e => (e.Strike, FrozenAsk: e.Ask!.Value))
            .ToList();
    }

    private void ArmTriggerStkTracking(string label)
    {
        var isCall = label == "Trigger Call";
        if (isCall && !_stkCallOn) return;
        if (!isCall && !_stkPutOn) return;

        var entries = CaptureStkEntries(isCall);
        if (entries.Count == 0) return;

        var track = isCall ? _callTrack : _putTrack;
        track.Entries = entries;
        track.Manual = false;

        LogProjectedStkEstimate(isCall, append: true); // below the Trigger line already in log 2, don't clear it
    }

    // "Reset Stk" toggle — ON: for each side currently shown (Stk Call/Put on), clears the label,
    // re-captures a fresh Ask for those same 4 strikes right now, re-logs the ΔSpot estimate, and
    // switches that side to update live indefinitely (no 1st-15m-candle limit). OFF: reverts to
    // the time-windowed rule, which — since real time is almost certainly past that window by
    // then — leaves whatever was last shown in place. Ported from the Simulator's identical
    // ToggleResetStk.
    private bool _resetStkOn;
    private async void ToggleResetStk(ChartPanel? rthPanel)
    {
        _resetStkOn = !_resetStkOn;
        if (!_resetStkOn)
        {
            _callTrack.Manual = false;
            _putTrack.Manual = false;
            return;
        }
        if (rthPanel == null) return;

        var callLogged = false;
        if (_stkCallOn)
        {
            await rthPanel.ClearStkCallLabelsAsync();
            CaptureStkMinMax(isCall: true); // "start fresh from this moment" also resets Min/Max
            var entries = CaptureStkEntries(isCall: true);
            if (entries.Count > 0)
            {
                _callTrack.Entries = entries;
                _callTrack.Manual = true;
                callLogged = LogProjectedStkEstimate(isCall: true);
            }
        }
        if (_stkPutOn)
        {
            await rthPanel.ClearStkPutLabelsAsync();
            CaptureStkMinMax(isCall: false);
            var entries = CaptureStkEntries(isCall: false);
            if (entries.Count > 0)
            {
                _putTrack.Entries = entries;
                _putTrack.Manual = true;
                LogProjectedStkEstimate(isCall: false, append: callLogged);
            }
        }
    }

    // ΔSpot-based projection — Delta + 0.5*Gamma*ΔSpot^2 (2nd-order Taylor estimate of the premium
    // move), minus the fixed cost, over the frozen Ask — computed using each strike's OWN
    // Delta/Gamma at the same instant it's captured, ranked with the strikes listed highest-to-
    // lowest and the single best one called out with an arrow. Log-only, skipped entirely if the
    // ΔSpot textbox is empty/invalid. Ported from the Simulator's identical LogProjectedStkEstimate.
    private bool LogProjectedStkEstimate(bool isCall, bool append = false)
    {
        if (_txtDeltaSpot == null || !decimal.TryParse(_txtDeltaSpot.Text, out var deltaSpot)) return false;

        var track = isCall ? _callTrack : _putTrack;
        var quotes = _form1.GetQuoteSnapshot(_symbol)?.AllQuotes ?? new List<OptionQuoteDto>();
        var side = isCall ? OptionType.Call : OptionType.Put;

        var estimates = new List<(decimal Strike, decimal NetPct)>();
        foreach (var (strike, frozenAsk) in track.Entries)
        {
            var quote = quotes.FirstOrDefault(q => q.OptionType == side && q.StrikePrice == strike);
            if (quote == null || frozenAsk <= 0) continue;
            var projectedMove = quote.Delta * deltaSpot + 0.5m * quote.Gamma * deltaSpot * deltaSpot;
            var netPct = (projectedMove - FixedCostPerContract) / frozenAsk * 100m;
            estimates.Add((strike, netPct));
        }
        if (estimates.Count == 0) return false;

        var bestPct = estimates.Max(e => e.NetPct);
        var sideLabel = isCall ? "Call" : "Put";
        var lines = estimates
            .OrderByDescending(e => e.Strike)
            .Select(e =>
            {
                var pctStr = $"{(e.NetPct >= 0 ? "+" : string.Empty)}{e.NetPct:F1}%";
                var line = $"    {e.Strike,7:F2}  {pctStr,8}";
                return e.NetPct == bestPct ? $"{line}  ← mejor" : line;
            });
        // Log 2 (panel 2) only ever shows the latest estimate: each new action replaces the previous
        // one (append=true only for the Put block right after the Call block of the SAME Reset Stk
        // press). No premarket filter here, unlike AppendLog.
        var text = $"{DateTime.Now:HH:mm:ss}  [Estimación {sideLabel}] ΔSpot={deltaSpot:F2}{Environment.NewLine}{string.Join(Environment.NewLine, lines)}{Environment.NewLine}";
        SetLog2Set(text, append);
        return true;
    }

    // Called on every quotes-poll refresh (RefreshOptionsGrid) — updates the live Bid/PnL% label
    // on the tracked Stk lines. A track armed by the wick trigger (Manual=false) only updates
    // while still inside the session's real first 15m RTH candle (9:30-9:45 ET); one armed/reset
    // by the "Reset Stk" button (Manual=true) updates indefinitely, until that button is pressed
    // again.
    private async Task UpdateTriggerStkLabelsAsync(List<OptionQuoteDto> otmCalls, List<OptionQuoteDto> otmPuts, ChartPanel? rthPanel)
    {
        if (rthPanel == null) return;
        var nowEt = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"));
        var inFirstCandleWindow = nowEt.TimeOfDay >= new TimeSpan(9, 30, 0) && nowEt.TimeOfDay < new TimeSpan(9, 45, 0);

        await UpdateOneStkSideAsync(_callTrack, isCall: true, otmCalls, rthPanel, inFirstCandleWindow);
        await UpdateOneStkSideAsync(_putTrack, isCall: false, otmPuts, rthPanel, inFirstCandleWindow);
    }

    private async Task UpdateOneStkSideAsync(StkTrackState track, bool isCall, List<OptionQuoteDto> quotes, ChartPanel rthPanel, bool inFirstCandleWindow)
    {
        if (track.Entries.Count == 0) return;
        if (!track.Manual && !inFirstCandleWindow) return;

        var entries = new List<(decimal Price, string Ask, string Bid, string PnlText, bool PnlPositive)>();
        foreach (var (strike, frozenAsk) in track.Entries)
        {
            var bid = quotes.FirstOrDefault(q => q.StrikePrice == strike)?.Bid;
            if (bid == null) continue;
            var pnlPct = frozenAsk > 0 ? (bid.Value - frozenAsk) / frozenAsk * 100 : 0m;
            var pnlPositive = pnlPct >= 0;
            var sign = pnlPositive ? "+" : string.Empty;
            entries.Add((strike, frozenAsk.ToString("F2"), bid.Value.ToString("F2"), $"{sign}{pnlPct:F1}%", pnlPositive));
        }
        if (entries.Count == 0) return;

        if (isCall) await rthPanel.SetStkCallLabelsAsync(entries);
        else await rthPanel.SetStkPutLabelsAsync(entries);
    }

    // Live options grid mirrored from Form1's own quotes (see Form1.OnQuotesUpdatedEvent /
    // GetQuoteSnapshot) — clicking Strike forwards into Form1.TriggerQuoteStrikeClick, which runs
    // the exact same click handler Form1's own grid would (same currently-selected trade mode).
    // +1C / +1P state and the strikes they currently show (per grid: Hoy and Próxima have their own chain).
    private int _itmCallCount, _itmPutCount; // how many ITM strikes of each side the "+1C" / "+1P" buttons have added (Reset sets both to 0)
    private HashSet<(string Type, decimal Strike)> _firstItmToday = new();
    private HashSet<(string Type, decimal Strike)> _firstItmNext = new();
    // Expiration of each options grid (from its latest snapshot) — the strike highlight is per expiration.
    private DateOnly? _todayExpiration, _nextExpiration;

    private readonly AutoItmStrikes _autoItm = new();

    // The ITM strikes a grid shows: those asked with the 1st ITM buttons, plus the ones it shows by itself (see AutoItmStrikes).
    private HashSet<(string Type, decimal Strike)> FirstItmStrikes(IReadOnlyCollection<OptionQuoteDto> allQuotes,
        IEnumerable<OptionQuoteDto> otmCalls, IEnumerable<OptionQuoteDto> otmPuts, TickerEntry ticker)
    {
        var shown = new HashSet<(string Type, decimal Strike)>();
        foreach (var k in Form1.ItmStrikes(allQuotes, isCall: true, _itmCallCount)) shown.Add(("CALL", k));
        foreach (var k in Form1.ItmStrikes(allQuotes, isCall: false, _itmPutCount)) shown.Add(("PUT", k));
        foreach (var (type, isCall, otm) in new[] { ("CALL", true, otmCalls), ("PUT", false, otmPuts) })
        {
            var side = isCall ? OptionsTrader.Domain.Enums.OptionType.Call : OptionsTrader.Domain.Enums.OptionType.Put;
            var expiration = allQuotes.FirstOrDefault()?.ExpirationDate;
            foreach (var k in _autoItm.Pick($"{_symbol}|{expiration:yyyyMMdd}|{type}",
                Form1.ItmStrikes(allQuotes, isCall, 2).ToList(), otm.Select(q => q.Ask).ToList(),
                strike => allQuotes.FirstOrDefault(q => q.OptionType == side && q.StrikePrice == strike)?.Ask, ticker.Low, ticker.High))
                shown.Add((type, k));
        }
        return shown;
    }

    private readonly DataGridView _dgvOptions = new()
    {
        Dock = DockStyle.Fill,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        RowHeadersVisible = false,
        ReadOnly = true,
        Font = new Font("Segoe UI", 8F),
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
        ColumnHeadersHeight = 24,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect
    };

    // Same grid, mirroring Form1's NEXT-expiration chain (dgvQuotesNext) — shown in its own tab
    // (Fase 2 of the tabbed options-grid feature), only when Form1.IsNextExpDateVisible is true.
    private readonly DataGridView _dgvOptionsNext = new()
    {
        Dock = DockStyle.Fill,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        RowHeadersVisible = false,
        ReadOnly = true,
        Font = new Font("Segoe UI", 8F),
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
        ColumnHeadersHeight = 24,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect
    };

    // Trades grid mirrored from Form1's own dgvTrades (see Form1.OnTradesUpdatedEvent /
    // GetTradesGrid) — full read-only copy of values + per-cell colors every refresh; Close button
    // forwards into Form1.TriggerTradeCloseClick, same handler Form1's own grid uses.
    private readonly DataGridView _dgvTrades = new()
    {
        Dock = DockStyle.Fill,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        RowHeadersVisible = false,
        Font = new Font("Segoe UI", 8F),
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
        ColumnHeadersHeight = 24,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect
    };

    // Independent from Form1's own 4-way "Trade" radios (Options Quotes tab) — a strike clicked
    // here always opens WITH target, per explicit request. Always starts on Demo+Target on connect
    // (not persisted), separate instance per TwoPanelChartsControl (only one ever exists at a time).
    // "Simulation" — same target/PnL behavior as the other 2 (always with target, auto-closes at
    // target), but the trade never touches TradeHistoryStore/OpenTradesStore/screenshots — see
    // RecordEntryAsync/CloseTradeRowAsync's isSimulation handling in Form1.cs.
    // Simulation disabled, Demo-Target default — per explicit request.
    private readonly RadioButton _rbChartsSimulation = new() { Text = "Simulation", Enabled = false, AutoSize = true, ForeColor = Color.Black, Font = new Font("Segoe UI", 8F) };
    private readonly RadioButton _rbChartsDemoTarget = new() { Text = "Demo-Target", Checked = true, AutoSize = true, ForeColor = Color.DarkOrange, Font = new Font("Segoe UI", 8F, FontStyle.Bold) };
    private readonly RadioButton _rbChartsRealTarget  = new() { Text = "Real-Target", AutoSize = true, ForeColor = Color.Green, Font = new Font("Segoe UI", 8F) };
    private bool _useRealTrade;
    private bool _useSimulation;

    private ChartPanel? _hourlyPanel;
    private ChartPanel? _rthPanel;

    public ChartPanel? HourlyPanel => _hourlyPanel;
    public ChartPanel? RthPanel => _rthPanel;

    // So Form1 can check this control is actually showing the trade's own symbol before feeding
    // it a strike/entry-spot marker — see MarkEntrySpotOnRthChartAsync below.
    public string Symbol => _symbol;

    // Set by MultiChartForm right after constructing this control, when it hosts it alongside its
    // own panel 3 — that window sends its OWN Telegram pushes / event-log screenshots (with the
    // full 3-panel image: Piso/Techo, T-Line Signal, SMA Cross, PM Cross) so this control's own
    // 2-panel-only versions (below) must stay silent there to avoid sending each event twice. Left
    // false (pushes enabled) when this control runs standalone on Form1's Charts tab, per explicit
    // request that the popup keep working exactly as it did before this control existed.
    public bool SuppressOwnTelegramPushes { get; set; }

    // Raised when the 3:45 PM "Salto en Efecto" push is due (MultiChartForm sends its own 3-panel copy).
    public event Action<string>? OnSaltoEnEfectoPushDue;

    // White entry-spot line above the candle when a trade opens/closes — panel 2 (15m RTH) only,
    // per explicit request that the Charts tab's own panel 2 show it too (previously this only
    // ever reached the popup Live Chart window's rthPanel, via MultiChartForm.
    // MarkEntrySpotOnOvernightChartAsync — the Charts tab has no equivalent since it's a whole
    // separate MultiChartForm-less control Form1 never fed this into). Same underlying primitive/
    // persistence (OpenTradesStore) as the popup, just reached through this control directly.
    public async Task MarkEntrySpotOnRthChartAsync(decimal price, string color = "#ffffff", bool isClose = false, bool isCall = false, string? pairId = null, decimal? strike = null)
    {
        // A closing line: remember the trade, so the marks of closed trades can be cleared when the next one opens.
        if (isClose && pairId != null) _closedTradeMarks.Add((pairId, strike));
        if (_rthPanel != null) await _rthPanel.MarkEntrySpotAsync(price, color: color, isClose: isClose, isCall: isCall, pairId: pairId, strike: strike);
    }

    // Trades closed since the last cleaning (their open/close rayitas, Stk line and ΔS label are still on panel 2).
    private readonly List<(string PairId, decimal? Strike)> _closedTradeMarks = new();

    // A trade is about to open: panel 2 drops what is left of the trades closed before it — rayitas, green Stk line and
    // ΔS label (the "Expired!!!" marker stays). Only panel 2, nothing is echoed to other panels. A strike still used by
    // an open trade keeps its Stk line.
    public async Task ClearClosedTradeMarksOnRthChartAsync()
    {
        if (_rthPanel == null || _closedTradeMarks.Count == 0) return;
        var openStrikes = new HashSet<decimal>();
        if (_form1.GetTradesGrid(_symbol) is { } trades)
        {
            foreach (DataGridViewRow r in trades.Rows)
            {
                if (r.Tag == null || !string.IsNullOrEmpty(r.Cells["colTradeExitTime"].Value?.ToString())) continue;
                if (decimal.TryParse(r.Cells["colTradeStrike"].Value?.ToString(), out var s)) openStrikes.Add(s);
            }
        }
        var closed = _closedTradeMarks.ToList();
        _closedTradeMarks.Clear();
        foreach (var (pairId, strike) in closed)
            await _rthPanel.RemoveTradeMarksAsync(pairId, strike is { } sv && !openStrikes.Contains(sv) ? sv : null);
    }

    // "R" on the Stk line at a Refuerzo — panel 2 (15m RTH) only, mirrors MarkStrikeOnRthChartAsync.
    public async Task MarkReinforcementOnRthChartAsync(decimal strike)
    {
        if (_rthPanel != null) await _rthPanel.MarkReinforcementAsync(strike);
    }

    // Green "Stk=xxx" line at trade open — panel 2 (15m RTH) only, same pattern as
    // MarkEntrySpotOnRthChartAsync above.
    public async Task MarkStrikeOnRthChartAsync(decimal strike, bool dashed = false, string? color = null)
    {
        if (_rthPanel != null) await _rthPanel.MarkStrikeAsync(strike, dashed, color);
    }

    // At a trade's close: entry Ask and PnL% over the Stk line of each strike (the clicked one and, as visual information, its range).
    public async Task MarkStrikeResultsOnRthChartAsync(IEnumerable<(decimal Strike, decimal Ask, decimal? Pct)> results)
    {
        if (_rthPanel == null) return;
        foreach (var r in results) await _rthPanel.SetStrikeResultAsync(r.Strike, r.Ask, r.Pct);
    }

    // A practice's lines: orange, the colour its Ask cell takes. The clicked strike solid, the others of its range dashed (half length).
    private const string PracticeLineColor = "#ffa500";


    // "ΔS=value" label at trade close — panel 2 (15m RTH) only, same pattern as
    // MarkEntrySpotOnRthChartAsync above.
    public async Task MarkDeltaSOnRthChartAsync(decimal entrySpot, decimal closeSpot, decimal strike)
    {
        if (_rthPanel != null) await _rthPanel.MarkDeltaSAsync(entrySpot, closeSpot, strike);
    }

    // Red "Expired!!!" marker at the 4pm auto-close of an expired trade — panel 2 (15m RTH) only,
    // same pattern as MarkEntrySpotOnRthChartAsync above. Mirrors MultiChartForm's own
    // MarkExpiredOnRthChartAsync (the popup Live Chart window) — CloseTradeRowAsync only ever
    // called that one, never this control, so a symbol with no popup open but the Charts tab
    // connected never got the marker at all.
    public async Task MarkExpiredOnRthChartAsync()
    {
        if (_rthPanel != null) await _rthPanel.MarkExpiredAsync();
    }

    // Small event log fed by panel 1/2 events — MultiChartForm's own panel-3/combined-screenshot
    // events also write into this SAME textbox (via AppendLog below) so the popup window still
    // shows one unified log, exactly like before the extraction.
    private readonly RichTextBox _crossLog;
    // ===== Live "RTH Price Action" note (Charts tab) =====
    // The same note the Simulator writes (SimPriceActionMarkdownWriter), live: a combined panel 1 + panel 2
    // screenshot when a 15m RTH candle closes (ChartPanel.OnRthCandleClosedEvent, from the Level 1 ticks)
    // and at each Bollinger Validación / Toque. One note per symbol per day. Only the FIRST control opened
    // for a symbol records (the tab and the popup both host panels 1/2). CapturePreview needs the chart
    // actually composited, so a capture is skipped — and noted — while the tab/popup isn't visible; the
    // user's tab is never switched for them.
    private static readonly HashSet<string> PriceActionClaims = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan PriceActionPaintDelay = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan LateCandleTolerance = TimeSpan.FromSeconds(20);
    private bool _recordsPriceAction;
    private SimPriceActionRun? _prRun;
    private DateOnly _prRunDay;
    private readonly HashSet<(DateOnly Day, int Bucket)> _prCaptured = new();
    private readonly Queue<PrLiveRequest> _prQueue = new();
    private bool _prWorking;

    private sealed record PrLiveRequest(DateOnly Day, string Label, string FileName, bool IsEvent, string? TradeLogPath = null);

    // ===== 1-minute note (Charts tab): the same two images as the candle closes (combined panel 1 + 2 and the external screen),
    // once per minute from 9:30 to 11:00 Eastern, while the "1m MD" checkbox of the Settings tab is checked (global: every symbol, every control).
    // Only the symbol on screen is captured — CapturePreview needs the chart composited — and the others write nothing.
    private static readonly TimeOnly OneMinStart = new(9, 30);
    private static readonly TimeOnly OneMinEnd = new(11, 0);
    internal static bool OneMinEnabled { get; set; } = true; // Settings tab checkbox; not persisted: every launch starts checked
    private SimPriceActionRun? _omRun;
    private DateOnly _omRunDay;
    private TabControl? _tabOptions; // the Hoy / Próxima options grid, written as HTML tables in the 1-minute note
    private readonly Dictionary<DataGridView, DataGridViewCellFormattingEventHandler> _optionsFormatters = new(); // each options grid's own cell styling

    // The form's polling time of the data now in the options grid (the label under "Fetch Quotes"), for the tables' CALLS header.
    private string? _gridPollTime;
    private bool _newPollData;

    // The options grid of the selected tab (Hoy / Próxima) as two HTML tables, Calls above and Puts below, one line (the note is
    // read line by line). Same rows, text and colors as the grid: every cell's style comes from the grid's own CellFormatting
    // handler; the Strike button is drawn like its CellPainting. Null when there is nothing to show.
    private string? BuildOptionsHtml()
    {
        try
        {
            if (_tabOptions?.SelectedTab?.Controls.OfType<DataGridView>().FirstOrDefault() is not { } grid || !_optionsFormatters.TryGetValue(grid, out var format)) return null;
            if (grid.Rows.Count == 0) return null;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            string Hex(Color c) => $"#{c.R:x2}{c.G:x2}{c.B:x2}";
            var expiration = grid == _dgvOptions ? _todayExpiration : _nextExpiration;
            var tabName = _tabOptions.SelectedTab.Text;
            var cols = new[] { "colStrikeLive", "colBidLive", "colAskLive", "colSprdLive", "colContsLive", "colLevelLive", "colRangeLive" };
            const string headStyle = "background:#f0f0f0;color:#111111;white-space:nowrap;border:1px solid #bbb;padding:1px 3px;text-align:center";
            const string cellBorder = "border:1px solid #ddd;padding:1px 3px;text-align:center;white-space:nowrap"; // "0.45 - 0.95" stays on one line

            // the form's polling time, in its own color (red while the chain is frozen)
            var pollHtml = string.IsNullOrEmpty(_gridPollTime) ? string.Empty
                : $" · <span style=\"color:{(Form1.ChainStale ? "#ff0000" : Hex(Color.DarkGoldenrod))}\">{System.Net.WebUtility.HtmlEncode(_gridPollTime)}</span>";

            string Table(string title, string type, string titleExtra = "")
            {
                var sb = new System.Text.StringBuilder();
                sb.Append("<table style=\"border-collapse:collapse;font-size:12px;margin-bottom:3px\"><tr><th colspan=\"7\" style=\"background:#e6f4ff;color:#111111;text-align:left;padding:1px 4px\">")
                  .Append(System.Net.WebUtility.HtmlEncode(title)).Append(titleExtra).Append("</th></tr><tr>");
                foreach (var name in cols) sb.Append("<th style=\"").Append(headStyle).Append("\">").Append(System.Net.WebUtility.HtmlEncode(grid.Columns[name]!.HeaderText)).Append("</th>");
                sb.Append("</tr>");
                var any = false;
                for (var r = 0; r < grid.Rows.Count; r++)
                {
                    var row = grid.Rows[r];
                    if (!string.Equals(row.Tag as string, type, StringComparison.Ordinal)) continue;
                    any = true;
                    sb.Append("<tr>");
                    foreach (var name in cols)
                    {
                        var cell = row.Cells[name];
                        var text = System.Net.WebUtility.HtmlEncode(cell.Value?.ToString() ?? string.Empty);
                        if (name == "colStrikeLive")
                        {
                            // the button, same rule as the CellPainting: green Call / red Put, light gray when blocked
                            var disabled = !decimal.TryParse(row.Cells["colBidLive"].Value?.ToString(), out var bid) || bid == 0m
                                || !int.TryParse(row.Cells["colContsLive"].Value?.ToString(), out var conts) || conts == 0 || Form1.ChainStale;
                            var btn = disabled ? Color.LightGray : (type == "PUT" ? Color.Red : Color.DarkGreen);
                            sb.Append("<td style=\"background:#ffffff;border:1px solid #ddd;padding:2px;text-align:center\"><span style=\"display:block;background:").Append(Hex(btn)).Append(";color:")
                              .Append(disabled ? "#808080" : "#ffffff").Append(";font-weight:bold;padding:1px 0;border:1px solid ").Append(Hex(ControlPaint.Dark(btn, 0.2f))).Append("\">").Append(text).Append("</span></td>");
                            continue;
                        }
                        var style = cell.InheritedStyle.Clone();
                        format(grid, new DataGridViewCellFormattingEventArgs(cell.ColumnIndex, r, cell.Value, typeof(string), style));
                        var css = string.Create(inv, $"{cellBorder};background:{Hex(style.BackColor)};color:{Hex(style.ForeColor)}");
                        if (style.Font is { } f)
                        {
                            if (f.Bold) css += ";font-weight:bold";
                            if (f.Size > grid.Font.Size + 0.5f) css += ";font-size:1.2em";
                        }
                        sb.Append("<td style=\"").Append(css).Append("\">").Append(text).Append("</td>");
                    }
                    sb.Append("</tr>");
                }
                sb.Append("</table>");
                return any ? sb.ToString() : string.Empty;
            }

            var title = string.Create(inv, $"{tabName}{(expiration is { } e ? $" · Exp {e:yyyy-MM-dd}" : string.Empty)}");
            var html = Table($"{title} · CALLS", "CALL", pollHtml) + Table("PUTS", "PUT");
            return html.Length == 0 ? null : html;
        }
        catch { return null; } // best effort: the note then has no options table
    }
    // Practice / Demo / Real positions opened or closed since the last 1-minute entry (their caption goes on that entry).
    private readonly List<(bool IsOpen, DateTime LocalTime, string Type, string Strike)> _omPendingTrades = new();

    // Called when a Demo / Real trade of this symbol (from Form1; Simulation never calls it) or a practice opens or closes. Only while
    // the 1-minute note is on and inside its 9:30-11:00 window; the grid itself is photographed by the next minute entry, not now.
    public void NoteTradeForOneMinute(bool isOpen, DateTime localTime, string type, string strike)
    {
        if (!OneMinEnabled || IsDisposed || !EnsurePriceActionClaim()) return;
        var t = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone));
        if (t < OneMinStart || t >= OneMinEnd.AddMinutes(1)) return;
        _omPendingTrades.Add((isOpen, localTime, type, strike));
    }
    private (DateOnly Day, int Minute) _omLastKey;

    // The picture of the trades grid for the 1-minute note: the header and only the open positions (Practice / Demo / Real), plus those
    // just closed — drawn on a copy of the grid, so none is left out for being scrolled out of view. Null when there is nothing to show.
    private Bitmap? CaptureTradesForOneMinute()
    {
        string Cell(DataGridViewRow r, string name) => r.Cells[name].Value?.ToString() ?? string.Empty;
        var justClosed = _omPendingTrades.Where(p => !p.IsOpen).Select(p => p.LocalTime.ToString("HH:mm:ss")).ToHashSet();
        var rows = _dgvTrades.Rows.Cast<DataGridViewRow>().Where(r =>
            Cell(r, "colTradeTimeLive").Length > 0 && Cell(r, "colTradeDemoRealLive") is "Practice" or "Demo" or "Real"
            && (Cell(r, "colTradeExitTimeLive") is var exit && (exit.Length == 0 || justClosed.Contains(exit)))).ToList();
        if (rows.Count == 0) return null;

        using var copy = new DataGridView
        {
            Font = _dgvTrades.Font, RowHeadersVisible = false, AllowUserToAddRows = false, ScrollBars = ScrollBars.None,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing, ColumnHeadersHeight = _dgvTrades.ColumnHeadersHeight,
            DefaultCellStyle = _dgvTrades.DefaultCellStyle.Clone(), BackgroundColor = _dgvTrades.BackgroundColor, GridColor = _dgvTrades.GridColor
        };
        foreach (DataGridViewColumn column in _dgvTrades.Columns) copy.Columns.Add((DataGridViewColumn)column.Clone());
        foreach (var source in rows)
        {
            var row = copy.Rows[copy.Rows.Add(source.Cells.Cast<DataGridViewCell>().Select(c => c.Value).ToArray())];
            row.DefaultCellStyle = source.DefaultCellStyle.Clone();
            for (var i = 0; i < source.Cells.Count; i++)
                if (source.Cells[i].HasStyle) row.Cells[i].Style = source.Cells[i].Style.Clone();
        }
        copy.Size = new Size(copy.Columns.GetColumnsWidth(DataGridViewElementStates.Visible) + 2,
            copy.ColumnHeadersHeight + copy.Rows.GetRowsHeight(DataGridViewElementStates.Visible) + 2);
        _ = copy.Handle;
        copy.CurrentCell = null;
        copy.ClearSelection();
        var image = new Bitmap(copy.Width, copy.Height);
        copy.DrawToBitmap(image, new Rectangle(Point.Empty, copy.Size));
        return image;
    }
    private int _omRunGeneration;
    private bool _omWorking;
    private static int _omGeneration; // bumped by the Settings delete button so a capture already in flight does not recreate the note

    // Trend CSVs (see TrendDayRecorder): from 9:29:45 to 9:30:30 ET, with live ticks, the initial state of the day is taken (once).
    private static readonly TimeOnly TrendSnapshotAt = new(9, 29, 45);

    private void TrendDayTick()
    {
        if (IsDisposed || _hourlyPanel == null || _rthPanel == null) return;
        var now = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone);
        if (now.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return;
        var t = TimeOnly.FromDateTime(now);
        if (t < TrendSnapshotAt || t >= new TimeOnly(9, 30, 30)) return;
        if (!EnsurePriceActionClaim()) return;               // one control per symbol records
        if (_lastLiveSpotPrice is not { } price) return;      // no price yet
        if (DateTime.UtcNow - _rthPanel.LastTickUtc > LateCandleTolerance) return; // no ticks: market closed
        if (_hourlyPanel.CurrentTrendWords() is not { } words) return;
        var exposed = _rthPanel.GetBollingerDirection(price) != BollingerDirection.None; // outside the 15m RTH Bollinger(20,2)
        TrendDayRecorder.TakeSnapshot(_symbol, words.Long, words.Short, exposed, TrendLog);
    }

    private void TrendLog(string message)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(() => AppendLog($"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}")); } catch { /* closing */ }
    }

    private void OneMinuteTick()
    {
        if (!OneMinEnabled || IsDisposed || _omWorking) return;
        var now = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone);
        if (now.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return;
        var t = TimeOnly.FromDateTime(now);
        if (t >= OneMinEnd.AddMinutes(1)) _omPendingTrades.Clear(); // no later entry to carry them
        if (t < OneMinStart || t >= OneMinEnd.AddMinutes(1)) return;
        var key = (DateOnly.FromDateTime(now), (int)t.ToTimeSpan().TotalMinutes);
        if (key == _omLastKey) return;
        if (!IsPriceActionVisible() || !EnsurePriceActionClaim()) return; // not the symbol on screen: nothing, not even a note
        _omLastKey = key;
        // "1 - 1/15": the 15-minute candle of the day (1 = 9:30-9:45) and the minute inside it of the 1-minute candle that has JUST
        // CLOSED at this time (9:31:00 = the 9:30 candle = 1/15, 9:45:00 = the 9:44 candle = 15/15 of candle 1). The 9:30:00 entry has no
        // closed candle yet: just the time.
        var closedMinute = key.Item2 - (int)OneMinStart.ToTimeSpan().TotalMinutes - 1; // 0-based minute of the closed candle; -1 at 9:30
        var label = closedMinute < 0 ? $"{now:HH:mm:00}" : $"{now:HH:mm:00} · {closedMinute / 15 + 1} - {closedMinute % 15 + 1}/15";
        _ = CaptureOneMinuteAsync(key.Item1, label, $"{now:HHmm}.png");
    }

    private async Task CaptureOneMinuteAsync(DateOnly day, string label, string fileName)
    {
        _omWorking = true;
        var generation = _omGeneration;
        try
        {
            if (_omRun == null || _omRunDay != day || _omRunGeneration != generation)
            {
                _omRun = SimPriceActionMarkdownWriter.CreateOneMinuteRun(_symbol, day); // fresh run = the note gets its header again
                _omRunDay = day;
                _omRunGeneration = generation;
            }
            var run = _omRun;
            string? imagePath = null, externalPath = null, optionsPath = null, optionsHtml = null, tradesPath = null, tradeCaption = null, note = null;
            try
            {
                await Task.Delay(PriceActionPaintDelay);
                if (IsDisposed) return;
                if (DateTime.UtcNow - (_rthPanel?.LastTickUtc ?? DateTime.UtcNow) > LateCandleTolerance)
                    note = "sin imagen: sin ticks";
                else
                {
                    externalPath = await ExternalScreenCapture.CaptureToFileAsync(_symbol,
                        Path.Combine(run.ImageFolder, Path.GetFileNameWithoutExtension(fileName) + "_ext.png"));
                    if (!IsPriceActionVisible()) note = "sin imagen: chart no visible";
                    else
                    {
                        using var img = await CaptureCombinedChartImageAsync();
                        if (img != null)
                        {
                            Directory.CreateDirectory(run.ImageFolder);
                            imagePath = Path.Combine(run.ImageFolder, fileName);
                            img.Save(imagePath, System.Drawing.Imaging.ImageFormat.Png);
                        }
                        // The options grid exactly as on screen (the selected Hoy / Próxima tab); best-effort, never blocks the rest.
                        optionsHtml = BuildOptionsHtml(); // hand-made tables (Calls above, Puts below); the picture is only the fallback
                        try
                        {
                            if (optionsHtml == null && _tabOptions is { IsHandleCreated: true, Width: > 0, Height: > 0 } tabs)
                            {
                                using var bmp = new Bitmap(tabs.Width, tabs.Height);
                                tabs.DrawToBitmap(bmp, new Rectangle(Point.Empty, tabs.Size));
                                Directory.CreateDirectory(run.ImageFolder);
                                optionsPath = Path.Combine(run.ImageFolder, Path.GetFileNameWithoutExtension(fileName) + "_opts.png");
                                bmp.Save(optionsPath, System.Drawing.Imaging.ImageFormat.Png);
                            }
                        }
                        catch { optionsPath = null; }
                        // The trades grid right now (its live PnL): every minute while a Practice / Demo / Real position is open, and once more
                        // after its Close; one caption per Open / Close since the last entry.
                        try
                        {
                            using var bmp = CaptureTradesForOneMinute();
                            if (bmp != null)
                            {
                                Directory.CreateDirectory(run.ImageFolder);
                                tradesPath = Path.Combine(run.ImageFolder, Path.GetFileNameWithoutExtension(fileName) + "_trades.png");
                                bmp.Save(tradesPath, System.Drawing.Imaging.ImageFormat.Png);
                                if (_omPendingTrades.Count > 0)
                                    tradeCaption = string.Join("<br>", _omPendingTrades.Select(p =>
                                        $"_{(p.IsOpen ? "Open" : "Close")} {TimeZoneInfo.ConvertTime(p.LocalTime, EasternZone):HH:mm:ss} · {p.Type} {p.Strike}_"));
                                _omPendingTrades.Clear();
                            }
                        }
                        catch { tradesPath = null; tradeCaption = null; }
                    }
                }
            }
            catch { imagePath = null; }
            if (generation != _omGeneration) return; // deleted meanwhile
            SimPriceActionMarkdownWriter.AppendOneMinute(run, label, imagePath, optionsPath, externalPath, note, tradesPath, tradeCaption, optionsHtml);
        }
        finally { _omWorking = false; }
    }

    // Settings tab "Delete 1m MD": today's 1-minute note of the selected symbol and its images (the image folder is exclusive
    // to the note) and the PDF made from it, no confirmation and permanently (not to the Recycle Bin).
    internal static void DeleteOneMinuteNoteToday(IWin32Window owner, string symbol)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone));
        var run = SimPriceActionMarkdownWriter.CreateOneMinuteRun(symbol, day);
        _omGeneration++; // a capture in flight will not write, and the next entry starts a fresh note (with its header)
        try
        {
            if (File.Exists(run.MdPath)) File.Delete(run.MdPath);
            var pdfPath = Path.ChangeExtension(run.MdPath, ".pdf");
            if (File.Exists(pdfPath)) File.Delete(pdfPath); // the PDF made from that note goes too
            if (Directory.Exists(run.ImageFolder)) Directory.Delete(run.ImageFolder, recursive: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(owner, "Could not delete everything: " + ex.Message, "1m MD", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ClaimPriceAction()
    {
        lock (PriceActionClaims) _recordsPriceAction = PriceActionClaims.Add(_symbol);
    }

    // The first control opened claims in its constructor; a control that didn't get it tries again the
    // moment it has something to record — so when the owner is disposed (Disconnect, popup closed) the
    // other one takes over instead of the symbol going unrecorded.
    private bool EnsurePriceActionClaim()
    {
        if (!_recordsPriceAction) ClaimPriceAction();
        return _recordsPriceAction;
    }

    private void ReleasePriceAction()
    {
        if (!_recordsPriceAction) return;
        lock (PriceActionClaims) PriceActionClaims.Remove(_symbol);
        _recordsPriceAction = false;
    }

    private SimPriceActionRun GetPriceActionRun(DateOnly day)
    {
        if (_prRun == null || _prRunDay != day)
        {
            _prRun = SimPriceActionMarkdownWriter.CreateLiveRun(_symbol, day);
            _prRunDay = day;
        }
        return _prRun;
    }

    private bool IsPriceActionVisible() =>
        IsHandleCreated && Visible && FindForm() is { Visible: true, WindowState: not FormWindowState.Minimized };

    // ---- Practice (Hoy options grid only): click an Ask = Open of a pretend trade (that Ask turns orange), click the Bid of the SAME row =
    // Close. Each click saves charts + options grid + external screen (one under the other) to the "_Practice.md" note of the symbol.
    // It is not a trade: nothing reaches history, balance, Premium or Telegram. One practice at a time; the pending one lives in memory only
    // (its Open stays in the note if the Close never comes).
    private sealed class PracticeState
    {
        public required string Type { get; init; }
        public required decimal Strike { get; init; }
        public required decimal Ask { get; init; }          // entry Ask (the Ask clicked)
        public required decimal EntryBid { get; init; }     // the row's Bid at that moment
        public required SimPriceActionRun Run { get; init; }
        public required int Number { get; init; }
        public decimal? StopLossPct { get; set; }            // typed in the trades grid
        public decimal? TargetPct { get; set; }              // Settings' Target % at the Open (as a Demo trade); null once deleted
        public decimal? TBid { get; set; }                   // the Bid that closes it: Round(Ask * (1 + Target%/100) + commission, 2)
        public DateTime OpenedLocal { get; } = DateTime.Now; // the Time shown in the trades grid
        public int Level { get; init; }                      // position from the ATM at the Open (statistics CSV)
        public bool Itm { get; init; }
        public decimal? EntrySpot { get; init; }
        public DateTime OpenedUtc { get; init; } = DateTime.UtcNow; // the first click, for the Duration written at the Close
        public List<PracticeMark> Marks { get; } = new();           // its trades on the strike graphs
        public List<PretendTrade> Trades { get; init; } = new(); // the pretend trades (memory only): the strikes between the ATM and the clicked one + the clicked one
        public decimal? CurrentBid, CurrentPct, MinPct, MaxPct; // live: refreshed with every options-grid update
    }

    // PnL% of the pretend position, same formula as a trade ((Bid - entry Ask) / entry Ask), and the Min / Max with the trades-grid rule:
    // Min only keeps negative values, Max only positive ones.
    private static void ApplyPracticeBid(PracticeState p, decimal bid)
    {
        p.CurrentBid = bid;
        var pct = p.Ask > 0m ? Math.Round((bid - p.Ask) / p.Ask * 100m, 1) : 0m;
        p.CurrentPct = pct;
        if (pct < 0m && (p.MinPct == null || pct < p.MinPct)) p.MinPct = pct;
        if (pct > 0m && (p.MaxPct == null || pct > p.MaxPct)) p.MaxPct = pct;
    }

    // The strike's Level as the options grid numbers it (1 = nearest to the ATM, counted apart for OTM and ITM). 0 when there is no chain.
    private (int Level, bool Itm, decimal? Spot) StrikeLevel(string type, decimal strike)
    {
        var side = type == "CALL" ? OptionsTrader.Domain.Enums.OptionType.Call : OptionsTrader.Domain.Enums.OptionType.Put;
        var quotes = _form1.GetQuoteSnapshot(_symbol)?.AllQuotes.Where(q => q.OptionType == side).ToList();
        if (quotes?.FirstOrDefault(q => q.StrikePrice == strike) is not { } clicked) return (0, false, null);
        var level = quotes.Where(q => q.InTheMoney == clicked.InTheMoney)
            .Where(q => Math.Abs(q.StrikePrice - clicked.SpotPrice) <= Math.Abs(strike - clicked.SpotPrice))
            .Select(q => q.StrikePrice).Distinct().Count();
        return (level, clicked.InTheMoney, clicked.SpotPrice);
    }

    // The pretend trades of a practice, created at the Open (see PretendTrades.AtOpen): contracts from the settings.
    private List<PretendTrade> PracticeTradesAtOpen(string type, decimal clicked, decimal clickedAsk, decimal clickedBid, DateTime entryEt)
    {
        // a practice is sized as Demo. $SPX only: when the position size does not reach one contract it still counts 1, to test the hypothetical trade
        var minimum = _symbol.TrimStart('$').Equals("SPX", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        int ContractsFor(decimal ask) => Math.Max(minimum, int.TryParse(Form1.GetContractsValue(ask, BalanceMode.Demo), out var n) ? n : 0);
        var all = _form1.GetQuoteSnapshot(_symbol)?.AllQuotes;
        var spot = _lastLiveSpotPrice ?? all?.FirstOrDefault()?.SpotPrice;
        if (all == null || all.Count == 0 || spot is not { } sp)
            return new List<PretendTrade> { new() { Strike = clicked, EntryBid = clickedBid, Ask = clickedAsk, Contracts = ContractsFor(clickedAsk), EntryTime = entryEt, IsClicked = true } };
        return PretendTrades.AtOpen(all, sp, type, clicked, clickedAsk, clickedBid, ContractsFor(clickedAsk), entryEt, ContractsFor);
    }

    // The strike graph windows ("Graph Call" / "Graph Put" of the 1-minute window and the "Ask/Bid" button); they live on if the former closes.
    private LiveStrikeGraphs? _strikeGraphs;
    private LiveStrikeGraphs StrikeGraphs()
    {
        if (_strikeGraphs == null)
        {
            _strikeGraphs = new LiveStrikeGraphs(_form1, _symbol, () => FindForm(), TradeMarksForGraphs);
            Disposed += (s, e) => _strikeGraphs?.Dispose();
        }
        return _strikeGraphs;
    }

    // The trades the strike graphs mark: those of the trades grid plus the practices (a click on an Ask), also the finished ones of the day.
    private sealed class PracticeMark { public bool Calls; public decimal Strike; public int EntrySec; public int? ExitSec; }
    private readonly List<PracticeMark> _practiceMarks = new();

    private List<GraphTradeMark> TradeMarksForGraphs()
    {
        var marks = _form1.GetTradeMarks(_symbol);
        marks.AddRange(_practiceMarks.Select(m => new GraphTradeMark(m.Calls, m.Strike, m.EntrySec, m.ExitSec)));
        return marks;
    }

    private Func<CandleDetailForm?>? _openCandleDetail; // the 1-minute window, while it is open

    // A picture of the 1-minute window for the note of a close; null when it is not open (or hidden / minimized).
    internal async Task<string?> CaptureOneMinuteWindowAsync()
    {
        try
        {
            if (_openCandleDetail?.Invoke() is not { } window) return null;
            await Task.Delay(PriceActionPaintDelay); // let it paint the white mark of the close
            using var image = await window.CaptureImageAsync();
            if (image == null) return null;
            var folder = Path.Combine(@"C:\OptionsData\ChartSnapshots", _symbol, "OneMinClose");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"{_symbol}_{DateTime.Now:yyyyMMdd_HHmmssfff}.png");
            image.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            return path;
        }
        catch { return null; }
    }

    // Every options refresh: the live Bid of each pretend trade from the chain, and its Min / Max.
    private void UpdatePracticeTrades(PracticeState p)
    {
        try
        {
            var all = _form1.GetQuoteSnapshot(_symbol)?.AllQuotes;
            if (all != null) PretendTrades.UpdateBids(p.Trades, all, p.Type);
        }
        catch { /* the last values stay */ }
    }

    // A demo / simulation trade opened from this tab: its projection table (with the pending P-Line, if any) and the pretend trades, for its note.
    // contracts: those of the trade itself. null table when there is no chain yet.
    internal (string? ProjectionMd, List<PretendTrade> Trades) BuildDemoOpenInfo(string type, decimal strike, decimal ask, decimal bid, int contracts, DateTime entryTime)
    {
        try
        {
            int ContractsFor(decimal a) => int.TryParse(Form1.GetContractsValue(a), out var n) ? n : 0;
            var all = _form1.GetQuoteSnapshot(_symbol)?.AllQuotes;
            var spot = _lastLiveSpotPrice ?? all?.FirstOrDefault()?.SpotPrice;
            if (all == null || all.Count == 0 || spot is not { } sp) return (null, new List<PretendTrade>());
            var table = BuildPracticeProjectionTable(all, sp, type, strike, NearestPLine(_rthPanel?.PendingPLinePrices(), sp));
            var trades = PretendTrades.AtOpen(all, sp, type, strike, ask, bid, contracts, entryTime, ContractsFor);
            return (string.IsNullOrWhiteSpace(table) ? null : table, trades);
        }
        catch { return (null, new List<PretendTrade>()); }
    }

    // Open: projection of the strikes between the ATM (excluded) and the clicked strike (included), same side, level 1 first — one row per strike,
    // one column per spot move in FAVOR of the leg (0.5 / 1.0 / 1.5 / 2.0 USD), with the same Delta + Gamma 2nd-order Taylor estimate as the 1-minute
    // chart (TargetEstimator): projected Bid = Bid + |Delta|·dS + ½·Gamma·dS², net per contract after the 1.30 commission, and its % of the Ask paid.
    private string PracticeProjectionTable(string type, decimal clicked)
    {
        var all = _form1.GetQuoteSnapshot(_symbol)?.AllQuotes;
        if (all == null || all.Count == 0) return string.Empty;
        var spot = _lastLiveSpotPrice ?? all.FirstOrDefault()?.SpotPrice;
        return spot is { } sp ? BuildPracticeProjectionTable(all, sp, type, clicked, NearestPLine(_rthPanel?.PendingPLinePrices(), sp)) : string.Empty;
    }

    // Shared with the Simulator (same table in its practice note).
    // The P-Line the projection uses: only ONE, the pending one nearest to the spot.
    internal static decimal? NearestPLine(IEnumerable<decimal>? prices, decimal spot) =>
        prices?.OrderBy(p => Math.Abs(p - spot)).Cast<decimal?>().FirstOrDefault();

    // pLinePrice: a P-Line marked when the trade is opened adds a last column with the move to it — only when it is on the side that favors the leg
    // (above the spot for a Call, below for a Put); on the opposite side it makes no sense and is ignored.
    internal static string BuildPracticeProjectionTable(IEnumerable<OptionQuoteDto> all, decimal sp, string type, decimal clicked, decimal? pLinePrice = null)
    {
        try
        {
            var side = type == "CALL" ? OptionsTrader.Domain.Enums.OptionType.Call : OptionsTrader.Domain.Enums.OptionType.Put;
            var quotes = all.Where(q => q.OptionType == side).GroupBy(q => q.StrikePrice).Select(g => g.First()).OrderBy(q => q.StrikePrice).ToList();
            if (quotes.Count == 0) return string.Empty;
            var atm = Form1.AtmStrike(quotes.Select(q => q.StrikePrice), sp, isCall: type == "CALL");
            var rows = clicked == atm
                ? quotes.Where(q => q.StrikePrice == clicked) // nothing between it and the ATM: its own row, so the table is never missing
                : clicked > atm
                ? quotes.Where(q => q.StrikePrice > atm && q.StrikePrice <= clicked)
                : quotes.Where(q => q.StrikePrice < atm && q.StrikePrice >= clicked);
            rows = rows.OrderByDescending(q => q.StrikePrice); // always highest strike on top, like the chart
            var strikeQuotes = rows.Select(q => new StrikeQuote(q.StrikePrice, q.Bid, q.Ask, q.Delta, q.Gamma)).ToList();
            if (strikeQuotes.Count == 0) return string.Empty;

            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var moves = new List<decimal> { 0.5m, 1.0m, 1.5m, 2.0m };
            var pLineMove = pLinePrice is { } pl ? (type == "CALL" ? pl - sp : sp - pl) : 0m;
            var withPLine = pLinePrice != null && pLineMove > 0m;
            if (withPLine) moves.Add(pLineMove);
            var perMove = moves.Select(dS => TargetEstimator.Compute(strikeQuotes, dS, _ => 1)).ToList();
            var sb = new System.Text.StringBuilder();
            sb.Append("\n\n**Proyección ").Append(type == "CALL" ? "Calls" : "Puts").Append(" entre el ATM y el strike (dS a favor; Bid proyectado → neto $/contrato (%))**\n\n");
            sb.Append(string.Create(inv, $"| Strike | Bid | Ask | Spread | Delta | Gamma | dS 0.5 | dS 1.0 | dS 1.5 | dS 2.0 |{(withPLine ? $" P-Line {pLinePrice:0.##} (dS {pLineMove:0.00}) |" : string.Empty)}\n|---|---|---|---|---|---|---|---|---|---|{(withPLine ? "---|" : string.Empty)}\n"));
            for (var i = 0; i < strikeQuotes.Count; i++)
            {
                var q = strikeQuotes[i];
                var strikeCell = q.Strike == clicked ? PretendTrades.ClickedStrike(q.Strike, type) : q.Strike.ToString("0.##", inv);
                sb.Append(string.Create(inv, $"| {strikeCell} | {q.Bid:0.00} | {q.Ask:0.00} | {(q.Bid > 0m ? (q.Ask - q.Bid).ToString("0.00", inv) : "—")} | {q.Delta:0.000} | {q.Gamma:0.000} |"));
                foreach (var list in perMove)
                {
                    var e = list[i];
                    var pct = q.Ask > 0m ? e.Net / q.Ask : 0m; // net $ per contract / (Ask × 100) × 100
                    // Same colors as the pretend trades table: green for a gain, red for a loss.
                    var result = string.Create(inv, $"{e.Net:+0.00;-0.00;0.00} $ ({pct:+0.0;-0.0;0.0}%)");
                    sb.Append(string.Create(inv, $" {e.ExitBid:0.00} → <span style=\"color:{(e.Net >= 0 ? "limegreen" : "red")}\">{result}</span> |"));
                }
                sb.Append('\n');
            }
            return sb.ToString();
        }
        catch { return string.Empty; }
    }

    // Called after every options-grid refresh: the practice row's current Bid -> C_Bid, PnL%, Min / Max; refreshes the tooltip if it is showing.
    private void UpdatePracticeStats()
    {
        if (_practice is not { } p) return;
        foreach (DataGridViewRow row in _dgvOptions.Rows)
        {
            if (row.Tag is string t && string.Equals(t, p.Type, StringComparison.OrdinalIgnoreCase) &&
                decimal.TryParse(row.Cells["colStrikeLive"].Value?.ToString(), out var k) && k == p.Strike)
            {
                if (decimal.TryParse(row.Cells["colBidLive"].Value?.ToString(), out var bid)) ApplyPracticeBid(p, bid);
                break; // the row is not shown right now: the last values stay
            }
        }
        UpdatePracticeTrades(p);
        ReevaluatePracticeTip(refreshContent: true); // the grid was just rebuilt: whatever is under the mouse now decides
        _refreshTradesGrid?.Invoke(); // its row in the trades grid
        ShowPracticeOnOneMinute();
        if (p.TBid is { } tBid && p.TargetPct is { } targetPct && p.CurrentBid is { } curBid && curBid >= tBid && !_practiceBusy && !Form1.ChainStale)
            _ = ClosePracticeByTargetAsync(p, tBid, targetPct);
        else if (p.StopLossPct is { } stop && p.CurrentPct is { } pct && pct <= -stop && !_practiceBusy && !Form1.ChainStale)
            _ = ClosePracticeByStopLossAsync(p, stop);
    }

    // The Bid reached the practice's T_Bid: it closes at the T_Bid (a limit, like a Demo trade), not at the Bid seen.
    private async Task ClosePracticeByTargetAsync(PracticeState p, decimal tBid, decimal targetPct)
    {
        _practiceBusy = true;
        try { await ClosePracticeAsync(p, tBid, pLine: null, target: targetPct); }
        catch { /* a practice must never disturb the grid */ }
        finally { _practiceBusy = false; }
    }

    // The Delete key on the T_Bid / PnL_Target cell of the open practice: it goes on without target (P-Line, StopLoss or its own Close).
    private void RemovePracticeTarget()
    {
        if (_practice is not { } p) return;
        p.TBid = p.TargetPct = null;
        _refreshTradesGrid?.Invoke();
    }

    // The practice's panel on the 1-minute window, when it is open: live while the practice is; after the Close its final numbers stay until the next practice.
    private void ShowPracticeOnOneMinute()
    {
        if (_practice is { } p) _openCandleDetail?.Invoke()?.SetPracticePanel(PracticeClosePanel(p, DateTime.UtcNow - p.OpenedUtc));
    }

    private async Task ClosePracticeByStopLossAsync(PracticeState p, decimal stop)
    {
        _practiceBusy = true;
        try { await ClosePracticeAsync(p, p.CurrentBid ?? p.EntryBid, pLine: null, stopLoss: stop); }
        catch { /* a practice must never disturb the grid */ }
        finally { _practiceBusy = false; }
    }

    // ---- The practice's row in the trades grid ("Practice" in Demo/Real): the open one and the ones closed since the app started.
    private readonly List<object?[]> _closedPracticeRows = new();
    private Action? _refreshTradesGrid; // the constructor's RefreshTradesGrid, for the code outside it

    // The same colors Form1 gives the values of a Demo trade.
    private static void ColorPracticeValues(DataGridViewRow row)
    {
        var bold = new Font(row.DataGridView!.Font, FontStyle.Bold);
        void Paint(string column, Color color, bool strong = false)
        {
            row.Cells[column].Style.ForeColor = color;
            if (strong) row.Cells[column].Style.Font = bold;
        }
        bool Negative(string column) => row.Cells[column].Value?.ToString()?.StartsWith('-') == true;
        Paint("colTradeTypeLive", row.Cells["colTradeTypeLive"].Value as string == "CALL" ? Color.Green : Color.Red);
        Paint("colTradeEntryPriceLive", Color.DodgerBlue);
        Paint("colTradeCBidLive", Color.Orange, strong: true);
        Paint("colTradePnLLive", Negative("colTradePnLLive") ? Color.Red : Color.Green);
        Paint("colTradePnLPercentLive", Negative("colTradePnLPercentLive") ? Color.Red : Color.DarkGreen, strong: true);
        Paint("colTradePnLMinLive", Color.Red);
        Paint("colTradePnLMaxLive", Color.Green);
    }

    private static object?[] PracticeRowValues(PracticeState p, DateTime? closedAt)
    {
        var contracts = p.Trades.FirstOrDefault(t => t.IsClicked)?.Contracts ?? 0;
        var bid = p.CurrentBid ?? p.EntryBid;
        return new object?[]
        {
            p.OpenedLocal.ToString("HH:mm:ss"), p.Type, p.Strike.ToString("0.##"), p.EntryBid.ToString("F2"), p.Ask.ToString("F2"),
            contracts.ToString(), p.Ask.ToString("F2"), bid.ToString("F2"), p.TBid?.ToString("F2") ?? string.Empty, ((bid - p.Ask) * contracts * 100m).ToString("F2"),
            p.CurrentPct?.ToString("F1"), p.TargetPct?.ToString("F0") ?? string.Empty, closedAt?.ToString("HH:mm:ss") ?? string.Empty, closedAt == null ? "Close" : "Closed",
            p.MinPct?.ToString("F1"), p.MaxPct?.ToString("F1"), string.Empty, "Practice", p.StopLossPct?.ToString("0.##")
        };
    }

    private void ClosePracticeFromTradesGrid()
    {
        if (_practice is not { } p || _practiceBusy) return;
        _practiceBusy = true;
        _ = CloseAsync();
        async Task CloseAsync()
        {
            try { await ClosePracticeAsync(p, p.CurrentBid ?? p.EntryBid, pLine: null); }
            catch { /* a practice must never disturb the grid */ }
            finally { _practiceBusy = false; }
        }
    }

    // value null removes the stop. Returns why it was not accepted, or null.
    private string? SetPracticeStopLoss(decimal? value)
    {
        if (_practice is not { } p) return null;
        if (value is { } stop && p.CurrentPct is { } pct && pct <= -stop)
            return $"StopLoss {stop:0.##}% rechazado: la práctica ya va en {pct:0.0}%.";
        p.StopLossPct = value;
        return null;
    }

    // ---- The red / green arrow pair points to a scenario: scroll the Hoy options grid to that side. Calls are listed first, then a separator row,
    // then the Puts. Puts: the nearest-to-spot Put goes to the top of the view (or, when the rest of the grid is shorter than the view, the grid
    // simply scrolls down to its end so every Put shows). Calls: the nearest-to-spot Call (the row just above the separator) goes to the bottom of
    // the view (all the Calls show when they fit). A later refresh keeps this position; scrolling by hand is respected until the next arrow.
    private void ScrollOptionsGridToSide(bool puts)
    {
        try
        {
            var grid = _dgvOptions;
            if (!grid.IsHandleCreated || grid.Rows.Count == 0) return;
            var separator = -1;
            for (var i = 0; i < grid.Rows.Count; i++)
                if (grid.Rows[i].Tag as string == "SEPARATOR") { separator = i; break; }

            var area = grid.ClientSize.Height - grid.ColumnHeadersHeight;
            var columnsWidth = grid.Columns.GetColumnsWidth(DataGridViewElementStates.Visible) + (grid.RowHeadersVisible ? grid.RowHeadersWidth : 0);
            if (columnsWidth > grid.ClientSize.Width) area -= SystemInformation.HorizontalScrollBarHeight; // a horizontal scroll bar takes room too
            if (area <= 0) return;

            // The first row to put at the top so that `lastRow` is the last one that still fits in the view.
            int FirstRowEndingAt(int lastRow)
            {
                var first = lastRow;
                var used = grid.Rows[lastRow].Height;
                while (first > 0 && used + grid.Rows[first - 1].Height <= area) { first--; used += grid.Rows[first].Height; }
                return first;
            }

            int target;
            if (puts)
            {
                var firstPut = separator >= 0 ? separator + 1 : 0;
                if (firstPut >= grid.Rows.Count) firstPut = grid.Rows.Count - 1;
                target = Math.Min(firstPut, FirstRowEndingAt(grid.Rows.Count - 1)); // never past the point where the grid's end is already in view
            }
            else
            {
                var lastCall = separator > 0 ? separator - 1 : Math.Min(grid.Rows.Count - 1, 0);
                target = FirstRowEndingAt(lastCall);
            }
            grid.FirstDisplayedScrollingRowIndex = Math.Clamp(target, 0, grid.Rows.Count - 1);
        }
        catch { /* the grid has no rows yet / is not visible: nothing to scroll */ }
    }

    // Shows / refreshes / hides the tooltip according to the cell under the mouse right now.
    private void ReevaluatePracticeTip(bool refreshContent)
    {
        if (_practice == null || !_dgvOptions.IsHandleCreated || !_dgvOptions.Visible) { HidePracticeTip(); return; }
        var pt = _dgvOptions.PointToClient(Cursor.Position);
        var hit = _dgvOptions.HitTest(pt.X, pt.Y);
        var over = hit.Type == DataGridViewHitTestType.Cell && IsPracticeAskCell(hit.RowIndex, hit.ColumnIndex);
        if (!over) { if (_practiceTipShown) HidePracticeTip(); return; }
        if (!_practiceTipShown || refreshContent) ShowPracticeTip();
        else _practiceTip?.PlaceNear(Cursor.Position); // already showing: just follow the cursor
    }

    // ---- Tooltip over the orange Ask: 3 colored lines (owner-drawn, a normal tooltip has one color). Dark background so orange / green / red read well.
    private PracticeTipPopup? _practiceTip;
    private bool _practiceTipShown;

    private static List<List<(string Text, Color Color)>> PracticeTipLines(PracticeState p)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string Money(decimal v) => v.ToString("0.00", inv);
        string Pct(decimal v) => (v > 0m ? "+" : string.Empty) + v.ToString("0.0", inv) + "%";
        Color PctColor(decimal v) => v > 0m ? Color.LimeGreen : v < 0m ? Color.Tomato : Color.White;
        var gray = Color.Silver;
        var cur = p.CurrentBid ?? p.EntryBid;
        var pct = p.CurrentPct ?? 0m;
        return new List<List<(string Text, Color Color)>>
        {
            new() { ("Bid ", gray), (Money(p.EntryBid), Color.White), ("   Ask ", gray), (Money(p.Ask), Color.White) },
            new() { ("C_Bid ", Color.Orange), (Money(cur), Color.Orange), ("   PnL% ", gray), (Pct(pct), PctColor(pct)) },
            new() { ("(Min ", gray), (p.MinPct is { } mn ? Pct(mn) : "—", Color.Tomato), (", Max ", gray), (p.MaxPct is { } mx ? Pct(mx) : "—", Color.LimeGreen), (")", gray) }
        };
    }

    // The panel of a practice's close: title (symbol, type, strike), the tooltip's three lines, and below them dS and Duration.
    private List<List<(string Text, Color Color)>> PracticeClosePanel(PracticeState p, TimeSpan duration)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var typeColor = p.Type == "CALL" ? Color.LimeGreen : Color.Tomato;
        var lines = new List<List<(string Text, Color Color)>>
        {
            new() { (string.Create(inv, $"{_symbol} {p.Type} {p.Strike:0.##}"), typeColor) }
        };
        lines.AddRange(PracticeTipLines(p));
        var clicked = p.Trades.FirstOrDefault(t => t.IsClicked);
        // dS: spot movement in favor since the entry, as in the pretend-trades table
        decimal? ds = clicked is { EntrySpot: { } from, CurrentSpot: { } to } ? (p.Type == "CALL" ? to - from : from - to) : null;
        lines.Add(new() { ("dS ", Color.Silver), (ds is { } d ? d.ToString("+0.00;-0.00;0.00", inv) : "—", Color.White) });
        lines.Add(new() { ("Duration ", Color.Silver), (duration.ToString(@"hh\:mm\:ss", inv), Color.White) });
        return lines;
    }

    // A small borderless window drawn by hand (see PracticeTipPopup) — shown next to the cursor while it is over the practice's orange Ask.
    private void ShowPracticeTip()
    {
        if (_practice == null) { HidePracticeTip(); return; }
        if (_practiceTip == null)
        {
            _practiceTip = new PracticeTipPopup();
            Disposed += (s, e) => _practiceTip?.Dispose();
        }
        _practiceTip.SetLines(PracticeTipLines(_practice));
        _practiceTip.PlaceNear(Cursor.Position);
        if (!_practiceTip.Visible)
        {
            if (FindForm() is { } owner) _practiceTip.Show(owner); // owned: stays above this window, hides with it
            else _practiceTip.Show();
        }
        _practiceTipShown = true;
    }

    private void HidePracticeTip()
    {
        _practiceTipShown = false;
        if (_practiceTip is { Visible: true }) _practiceTip.Hide();
    }

    private bool IsPracticeAskCell(int rowIndex, int columnIndex)
    {
        if (_practice == null || rowIndex < 0 || columnIndex != _dgvOptions.Columns["colAskLive"]!.Index) return false;
        var row = _dgvOptions.Rows[rowIndex];
        return row.Tag is string t && decimal.TryParse(row.Cells["colStrikeLive"].Value?.ToString(), out var k) && IsPracticeRow(t, k);
    }
    private PracticeState? _practice;
    private bool _practiceBusy;
    private Action? _refreshOptionsGrid; // the constructor's RefreshOptionsGrid, for the code outside it
    private bool _tradeOpening; // a Strike click is waiting for fresh quotes: further Strike clicks are ignored meanwhile

    private bool IsPracticeRow(string? rowType, decimal strike) =>
        _practice is { } p && string.Equals(p.Type, rowType, StringComparison.OrdinalIgnoreCase) && p.Strike == strike;

    private async void OnPracticeCellClick(int rowIndex, int columnIndex)
    {
        try { await HandlePracticeClickAsync(rowIndex, columnIndex); }
        catch { _practiceBusy = false; /* a practice must never disturb the grid */ }
    }

    private async Task HandlePracticeClickAsync(int rowIndex, int columnIndex)
    {
        if (rowIndex < 0 || _practiceBusy || IsDisposed) return;
        var isAsk = columnIndex == _dgvOptions.Columns["colAskLive"]!.Index;
        var isBid = columnIndex == _dgvOptions.Columns["colBidLive"]!.Index;
        if (!isAsk && !isBid) return;
        var row = _dgvOptions.Rows[rowIndex];
        if (row.Tag is not string rowType || rowType == "SEPARATOR") return;
        if (!decimal.TryParse(row.Cells["colStrikeLive"].Value?.ToString(), out var strike)) return;
        var type = rowType.ToUpperInvariant();

        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var nowEt = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone);
        var day = DateOnly.FromDateTime(nowEt);

        if (isAsk)
        {
            if (_practice != null) return; // one practice at a time: other Asks do nothing while one is active
            _practiceBusy = true; // also blocks a second click while the fresh quotes are awaited
            try
            {
                // Fresh quotes first (a request now, or wait for the one in flight); the grid is rebuilt, so the row is found again by type + strike.
                try { await _form1.EnsureFreshQuotesAsync(); } catch { /* go on with the last data */ }
                if (IsDisposed) return;
                foreach (DataGridViewRow r in _dgvOptions.Rows)
                {
                    if (r.Tag is string t && string.Equals(t, rowType, StringComparison.OrdinalIgnoreCase) &&
                        decimal.TryParse(r.Cells["colStrikeLive"].Value?.ToString(), out var k) && k == strike) { row = r; break; }
                }
                if (!decimal.TryParse(row.Cells["colAskLive"].Value?.ToString(), out var ask) || ask <= 0m) return;
                nowEt = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone);
                var run = SimPriceActionMarkdownWriter.CreatePracticeRun(_symbol, day);
                var number = SimPriceActionMarkdownWriter.NextPracticeNumber(run);
                decimal.TryParse(row.Cells["colBidLive"].Value?.ToString(), out var entryBid);
                var (level, itm, quoteSpot) = StrikeLevel(type, strike);
                _practice = new PracticeState { Level = level, Itm = itm, EntrySpot = _lastLiveSpotPrice ?? quoteSpot, Type = type, Strike = strike, Ask = ask, EntryBid = entryBid, Run = run, Number = number, Trades = PracticeTradesAtOpen(type, strike, ask, entryBid, nowEt) };
                if (decimal.TryParse(TargetSettingsStore.Load(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var practiceTargetPct) && practiceTargetPct > 0m)
                {
                    _practice.TargetPct = practiceTargetPct;
                    _practice.TBid = Math.Round(ask * (1 + practiceTargetPct / 100m) + Form1.TargetCommissionPerContract, 2); // as a Demo trade's T_Bid
                }
                var projection = PracticeProjectionTable(type, strike); // here, before any await: same chain snapshot as the clicked row and the pretend trades
                foreach (var pt in _practice.Trades)
                {
                    var mark = new PracticeMark { Calls = type == "CALL", Strike = pt.Strike, EntrySec = (int)nowEt.TimeOfDay.TotalSeconds };
                    _practice.Marks.Add(mark);
                    _practiceMarks.Add(mark);
                }
                _strikeGraphs?.RefreshMarks();
                foreach (var pt in _practice.Trades) await MarkStrikeOnRthChartAsync(pt.Strike, dashed: !pt.IsClicked, PracticeLineColor); // panel 2, before the screenshots
                ApplyPracticeBid(_practice, entryBid); // first reading: the spread already shows as the starting PnL%
                _form1.SetPracticeOpen(this, true); // the poll goes fast while it is open
                NoteTradeForOneMinute(isOpen: true, _practice.OpenedLocal, $"Practice {type}", strike.ToString("0.##"));
                ShowPracticeOnOneMinute();
                _refreshTradesGrid?.Invoke();
                _dgvOptions.Refresh(); // the orange Ask is part of the screenshot
                await MarkPracticeSpotAsync(isClose: false, type, number); // white rayita at the spot, before the screenshots
                ReevaluatePracticeTip(refreshContent: true); // the mouse is already over that Ask: show the tooltip now
                var (chart, grid, external) = await CapturePracticeImagesAsync(run, $"{nowEt:HHmmssfff}_open{number}");
                var exp = _todayExpiration is { } e ? $" · Exp {e:yyyy-MM-dd}" : string.Empty;
                var spot = _lastLiveSpotPrice is { } sp ? string.Create(inv, $" · Spot {sp:0.00}") : string.Empty;
                SimPriceActionMarkdownWriter.AppendPractice(run,
                    string.Create(inv, $"### {_symbol} ({type} {strike:0.##}, {nowEt:HH:mm:ss}) — Práctica #{number}{exp}"), // same heading shape as _Sim_Trades.md
                    string.Create(inv, $"**Open {nowEt:HH:mm:ss} ET** · Ask {ask:0.00}{spot}"),
                    closes: false, chart, grid, external, projection);
            }
            finally { _practiceBusy = false; }
            return;
        }

        // Bid: closes only the practice's own row (same type + strike); anything else does nothing.
        if (_practice is not { } p || !IsPracticeRow(type, strike)) return;
        if (!decimal.TryParse(row.Cells["colBidLive"].Value?.ToString(), out var bid) || bid < 0m) return;
        _practiceBusy = true;
        try { await ClosePracticeAsync(p, bid, pLine: null); }
        finally { _practiceBusy = false; }
    }

    // The Close of a practice: from the click on the Bid, or (pLine != null) because the spot reached the P-Line — then the entry says so and is the
    // "P-Line reached" block: the result, the pretend trades table and the images of that moment.
    // markSpot: the spot for the white rayita (the P-Line close passes the spot of the very instant of the cross, not the one after the fetch).
    private async Task ClosePracticeAsync(PracticeState p, decimal bid, decimal? pLine, decimal? markSpot = null, decimal? stopLoss = null, decimal? target = null)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var nowEt = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone);
        _practice = null;
        _form1.SetPracticeOpen(this, false);
        // Statistics CSV: only the trade of the clicked Ask, with the spot of this very moment.
        TradeStatsCsv.Append("Practice", _symbol, p.Type, p.Level, p.Itm, p.Ask > 0m ? (bid - p.Ask) / p.Ask * 100m : 0m,
            p.EntrySpot, markSpot ?? _lastLiveSpotPrice, TimeZoneInfo.ConvertTimeFromUtc(p.OpenedUtc, EasternZone), DateTime.UtcNow - p.OpenedUtc);
        foreach (var mark in p.Marks) mark.ExitSec ??= (int)nowEt.TimeOfDay.TotalSeconds;
        _strikeGraphs?.RefreshMarks();
        HidePracticeTip();
        UpdatePracticeTrades(p);
        foreach (var t in p.Trades.Where(x => x.IsClicked)) t.ApplyBid(bid); // the clicked trade closes at the Bid that was seen
        _dgvOptions.Refresh(); // orange off before the screenshot
        var duration = DateTime.UtcNow - p.OpenedUtc;
        ApplyPracticeBid(p, bid); // C_Bid / PnL% / Min / Max of the close itself
        var closedAt = DateTime.Now;
        _closedPracticeRows.Add(PracticeRowValues(p, closedAt));
        NoteTradeForOneMinute(isOpen: false, closedAt, $"Practice {p.Type}", p.Strike.ToString("0.##"));
        _refreshTradesGrid?.Invoke();
        var panel = PracticeClosePanel(p, duration); // taken now, before any await: the numbers of the close
        _openCandleDetail?.Invoke()?.SetPracticePanel(panel);
        if (_rthPanel != null)
            foreach (var pt in p.Trades) // entry Ask and PnL% over each line, before the pictures
                await _rthPanel.SetStrikeResultAsync(pt.Strike, pt.Ask, pt.CurrentBid is { } cb && pt.Ask > 0m ? Math.Round((cb - pt.Ask) / pt.Ask * 100m, 1) : null);
        await MarkPracticeSpotAsync(isClose: true, p.Type, p.Number, markSpot);
        var (chart, grid, external) = await CapturePracticeImagesAsync(p.Run, $"{nowEt:HHmmssfff}_close", panel);
        if (_rthPanel != null) foreach (var pt in p.Trades) await _rthPanel.RemoveStrikeLineAsync(pt.Strike, PracticeLineColor); // the cell is no longer orange: neither are the lines
        var oneMinute = await CaptureOneMinuteWindowAsync(); // goes under the external (ToS) picture
        var diff = bid - p.Ask;
        var pct = p.Ask > 0m ? diff / p.Ask * 100m : 0m;
        var head = pLine is { } pl ? string.Create(inv, $"**P-Line {pl:0.##} alcanzada — Close {nowEt:HH:mm:ss} ET**")
            : target is { } tg ? string.Create(inv, $"**Target {tg:0.##}% — Close {nowEt:HH:mm:ss} ET**")
            : stopLoss is { } sl ? string.Create(inv, $"**Stop Loss -{sl:0.##}% — Close {nowEt:HH:mm:ss} ET**")
            : $"**Close {nowEt:HH:mm:ss} ET**";
        SimPriceActionMarkdownWriter.AppendPractice(p.Run, null,
            string.Create(inv, $"{head} · Bid {bid:0.00} · Resultado {diff:+0.00;-0.00;0.00} ({pct:+0.0;-0.0;0.0}%) · {diff * 100m:+0.00;-0.00;0.00} $ por contrato") +
                $"\n\nDuration: {duration:hh\\:mm\\:ss}" + PretendTrades.Table(p.Type, p.Trades), // same hh:mm:ss as a trade's Duration
            closes: true, chart, grid, external, belowExternalPath: oneMinute);
        _refreshOptionsGrid?.Invoke(); // the practice's strike is no longer pinned in the grid
        if (Form1.IsTelegramEnabledFor(_symbol)) // Telegram: the charts, the trades grid and the ToS Imagen, one message after the other — marked as a practice
        {
            var cause = pLine is { } plv ? string.Create(inv, $"P-Line {plv:0.##}") : stopLoss is { } slv ? string.Create(inv, $"StopLoss -{slv:0.##}%")
                : target is { } tgv ? string.Create(inv, $"Target {tgv:0.##}%") : "Manual";
            var caption = string.Create(inv, $"PRACTICE {_symbol} {p.Type} {p.Strike:0.##} — Closed ({cause})\nEntry: {p.Ask:F2}  Exit: {bid:F2}\nPnL: {pct:+0.0;-0.0;0.0}%\nDuration: {duration:hh\\:mm\\:ss}");
            await Task.Delay(300); // the trades grid mirror repaints with the closed practice row
            var images = new List<(string Path, string Label)>();
            if (chart != null) images.Add((chart, "Charts 1h / 15m"));
            if (SaveTradesGridPicture() is { } gridPath) images.Add((gridPath, "Grid de trades"));
            if (await CaptureTosImageFileAsync() is { } tosPath) images.Add((tosPath, "ToS Imagen"));
            _ = Form1.SendClosePhotosAsync(_symbol, caption, images);
        }
    }

    // The spot reached a P-Line while a practice is open: the practice closes right there. First a fresh chain request (or waiting for the one in
    // flight) so the Bids are as current as possible — the options refresh updates the practice's trades — and then the Close is written with them
    // (if no fresh data comes, with the last Bids seen). The rayita takes the spot of the instant of the cross, not the one after the request.
    private async Task ClosePracticeByPLineAsync(decimal pLine)
    {
        if (_practice is not { } p || _practiceBusy || IsDisposed) return;
        _practiceBusy = true;
        try
        {
            var spotAtCross = _lastLiveSpotPrice;
            try { await _form1.EnsureFreshQuotesAsync(); } catch { /* the last Bids stay */ }
            if (IsDisposed) return;
            await ClosePracticeAsync(p, p.CurrentBid ?? p.EntryBid, pLine, spotAtCross);
        }
        catch { /* a practice must never disturb the chart */ }
        finally { _practiceBusy = false; }
    }

    // The white rayita of a practice click: on the 15m RTH chart (panel 2) at the live spot of this moment, same drawing as a trade's open /
    // close (the close one carries the "C"); its event also reaches the 1-minute candle window when it is open. Both rayitas of a practice
    // share a pair id so Delete removes the pair. No strike is passed: the rayita must not touch any trade's Stk line or ΔS label.
    private async Task MarkPracticeSpotAsync(bool isClose, string type, int number, decimal? spotOverride = null)
    {
        try
        {
            if (_rthPanel == null || (spotOverride ?? _lastLiveSpotPrice) is not { } spot) return;
            await _rthPanel.MarkEntrySpotAsync(spot, null, "#ffffff", isClose, isCall: type == "CALL", pairId: $"practice-{_symbol}-{number}");
            await Task.Delay(PriceActionPaintDelay); // let the chart paint it before the screenshots
        }
        catch { /* the practice goes on without the mark */ }
    }

    // The 3 pictures of a practice click, same ones as the 1-minute note: the charts (panel 1 + 2), the options grid as on screen, the external screen.
    // sidePanel: drawn to the right of the options grid picture (the close of a practice).
    // The charts and options-grid pictures of a Demo / Real trade's own note, at its Open or its Close (the external screen ones are the
    // trade's usual OpenExt / CloseExt). Never throws.
    internal async Task<(string? Chart, string? Grid)> CaptureTradeNoteImagesAsync(bool real, DateTime localTime, string what)
    {
        try
        {
            var eastern = TimeZoneInfo.ConvertTime(localTime, EasternZone);
            var run = SimPriceActionMarkdownWriter.CreateTradeNoteRun(_symbol, DateOnly.FromDateTime(eastern), real);
            _dgvOptions.Refresh();
            await Task.Delay(PriceActionPaintDelay);
            var (chart, grid, _) = await CapturePracticeImagesAsync(run, $"{eastern:HHmmssfff}_{what}");
            return (chart, grid);
        }
        catch { return (null, null); }
    }

    // One trade of the Demo / Real note, written whole at its Close so that trades open at the same time do not interleave.
    internal void WriteTradeNote(bool real, string type, string strike, DateOnly expiration, DateTime openedLocal, decimal ask, decimal spot,
        string? projection, string? openChart, string? openGrid, string? openExternal, DateTime closedLocal, decimal exitBid, string closeType,
        string? tradesTable, string? closeChart, string? closeGrid, string? closeExternal)
    {
        try
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var opened = TimeZoneInfo.ConvertTime(openedLocal, EasternZone);
            var closed = TimeZoneInfo.ConvertTime(closedLocal, EasternZone);
            var run = SimPriceActionMarkdownWriter.CreateTradeNoteRun(_symbol, DateOnly.FromDateTime(opened), real);
            var number = SimPriceActionMarkdownWriter.NextTradeNoteNumber(run, real);
            var exp = expiration == default ? string.Empty : $" · Exp {expiration:yyyy-MM-dd}";
            var spotText = spot > 0m ? string.Create(inv, $" · Spot {spot:0.00}") : string.Empty;
            SimPriceActionMarkdownWriter.AppendPractice(run,
                string.Create(inv, $"### {_symbol} ({type} {strike}, {opened:HH:mm:ss}) — {(real ? "Real" : "Demo")} #{number}{exp}"),
                string.Create(inv, $"**Open {opened:HH:mm:ss} ET** · Ask {ask:0.00}{spotText}"),
                closes: false, openChart, openGrid, openExternal, projection);
            var diff = exitBid - ask;
            var pct = ask > 0m ? diff / ask * 100m : 0m;
            var reason = closeType.ToUpperInvariant() switch { "STOPLOSS" => "Stop Loss — ", "PLINE" => "P-Line alcanzada — ", "TARGET" => "Target — ", "EXPIRED" => "Expirado — ", _ => string.Empty };
            var duration = closedLocal - openedLocal;
            SimPriceActionMarkdownWriter.AppendPractice(run, null,
                string.Create(inv, $"**{reason}Close {closed:HH:mm:ss} ET** · Bid {exitBid:0.00} · Resultado {diff:+0.00;-0.00;0.00} ({pct:+0.0;-0.0;0.0}%) · {diff * 100m:+0.00;-0.00;0.00} $ por contrato") +
                    $"\n\nDuration: {duration:hh\\:mm\\:ss}" + (string.IsNullOrWhiteSpace(tradesTable) ? string.Empty : "\n\n" + tradesTable.Trim()),
                closes: true, closeChart, closeGrid, closeExternal);
        }
        catch { /* a note must never get in the way of closing a trade */ }
    }

    private async Task<(string? Chart, string? Grid, string? External)> CapturePracticeImagesAsync(SimPriceActionRun run, string baseName,
        List<List<(string Text, Color Color)>>? sidePanel = null)
    {
        string? chart = null, grid = null, external = null;
        try { Directory.CreateDirectory(run.ImageFolder); } catch { return (null, null, null); }
        try
        {
            if (_tabOptions is { IsHandleCreated: true, Width: > 0, Height: > 0 } tabs)
            {
                using var bmp = new Bitmap(tabs.Width, tabs.Height);
                tabs.DrawToBitmap(bmp, new Rectangle(Point.Empty, tabs.Size));
                grid = Path.Combine(run.ImageFolder, baseName + "_opts.png");
                if (sidePanel == null) bmp.Save(grid, System.Drawing.Imaging.ImageFormat.Png);
                else
                {
                    const int gap = 24;
                    var size = PracticeTipPopup.Measure(sidePanel);
                    using var wide = new Bitmap(bmp.Width + gap + size.Width, Math.Max(bmp.Height, size.Height));
                    using (var g = Graphics.FromImage(wide))
                    {
                        g.DrawImageUnscaled(bmp, 0, 0);
                        PracticeTipPopup.DrawPanel(g, sidePanel, new Point(bmp.Width + gap, (wide.Height - size.Height) / 2));
                    }
                    wide.Save(grid, System.Drawing.Imaging.ImageFormat.Png);
                }
            }
        }
        catch { grid = null; }
        try { external = await ExternalScreenCapture.CaptureToFileAsync(_symbol, Path.Combine(run.ImageFolder, baseName + "_ext.png")); }
        catch { external = null; }
        try
        {
            if (IsPriceActionVisible())
            {
                using var img = await CaptureCombinedChartImageAsync();
                if (img != null)
                {
                    chart = Path.Combine(run.ImageFolder, baseName + ".png");
                    img.Save(chart, System.Drawing.Imaging.ImageFormat.Png);
                }
            }
        }
        catch { chart = null; }
        return (chart, grid, external);
    }

    // A trade opened or closed: one entry in the RTH_PriceAction note at that moment — the same combined panel 1 + 2
    // image as the 15m candle closes, same left margin, labeled with the trade's own time and "Open" / "Close".
    // (The 3 images of the _Trades note are saved separately, untouched.) Local clock time -> Eastern.
    // tradeLogImagePath: the TradeLog screenshot of a trade's Close (taken just after the close), written under the images.
    public void RecordTradeInPriceAction(bool isOpen, DateTime localTime, string? tradeLogImagePath = null)
    {
        if (IsDisposed || !EnsurePriceActionClaim()) return;
        var eastern = TimeZoneInfo.ConvertTime(localTime, EasternZone);
        var what = isOpen ? "Open" : "Close";
        var fileName = $"{eastern:HHmmssfff}_{what.ToLowerInvariant()}.png";
        EnqueuePriceAction(new PrLiveRequest(DateOnly.FromDateTime(eastern), $"{eastern:HH:mm:ss} — {what}", fileName, IsEvent: false, tradeLogImagePath));
    }

    // The 9:30 open of the session: first entry of the symbol's note (combined panel 1 + 2 image and the external one),
    // once a day. Skipped when the app only started well after 9:30 (the chart no longer looks like the open).
    private DateOnly _prOpenDay;

    private void OnLiveSessionOpened(DateTime tickUtc)
    {
        if (IsDisposed || !EnsurePriceActionClaim()) return;
        var tickEastern = TimeZoneInfo.ConvertTimeFromUtc(tickUtc, EasternZone);
        var day = DateOnly.FromDateTime(tickEastern);
        if (_prOpenDay == day) return;
        _prOpenDay = day;
        var openEastern = day.ToDateTime(new TimeOnly(9, 30));
        if (tickEastern - openEastern > LateCandleTolerance) return;
        EnqueuePriceAction(new PrLiveRequest(day, "09:30:00 — Open", "093000_open.png", IsEvent: false));
    }

    private void OnLiveCandleClosed(int bucket, DateTime tickUtc)
    {
        if (IsDisposed || !EnsurePriceActionClaim()) return;
        var tickEastern = TimeZoneInfo.ConvertTimeFromUtc(tickUtc, EasternZone);
        var day = DateOnly.FromDateTime(tickEastern);
        if (!_prCaptured.Add((day, bucket))) return; // once per candle per day

        var boundaryEastern = day.ToDateTime(new TimeOnly(9, 30)).AddMinutes(15 * (bucket + 1));
        var boundaryUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(boundaryEastern, DateTimeKind.Unspecified), EasternZone);
        var label = boundaryEastern.ToString("HH:mm:ss");
        if (tickUtc - boundaryUtc > LateCandleTolerance)
        {
            // No tick near the boundary (a gap) — the chart no longer looks like that moment.
            SimPriceActionMarkdownWriter.AppendCandleClose(GetPriceActionRun(day), label, null, "sin imagen: sin ticks en el cierre");
            return;
        }
        EnqueuePriceAction(new PrLiveRequest(day, label, label.Replace(":", "") + ".png", IsEvent: false));
    }

    private void RecordPriceActionEvent(BbMomentumEvent ev, string description)
    {
        if (IsDisposed || !EnsurePriceActionClaim()) return;
        if (ev.Kind != BbMomentumEventKind.Validation && ev.Kind != BbMomentumEventKind.Touch) return; // "perdida" has no image
        var eastern = TimeZoneInfo.ConvertTimeFromUtc(ev.TimeUtc, EasternZone);
        var timeLabel = eastern.ToString("HH:mm:ss.fff");
        var fileName = $"{timeLabel.Replace(":", "").Replace(".", "")}_{(ev.Kind == BbMomentumEventKind.Validation ? "val" : "touch")}_{(ev.Bullish ? "bull" : "bear")}.png";
        EnqueuePriceAction(new PrLiveRequest(DateOnly.FromDateTime(eastern), $"{timeLabel} — {description}", fileName, IsEvent: true));
    }

    private void EnqueuePriceAction(PrLiveRequest req)
    {
        _prQueue.Enqueue(req);
        if (!_prWorking) _ = DrainPriceActionQueueAsync();
    }

    private async Task DrainPriceActionQueueAsync()
    {
        _prWorking = true;
        try
        {
            while (_prQueue.Count > 0 && !IsDisposed)
            {
                var req = _prQueue.Dequeue();
                var run = GetPriceActionRun(req.Day);
                string? imagePath = null;
                string? note = null;
                string? externalPath = null;
                try
                {
                    await Task.Delay(PriceActionPaintDelay); // let the charts paint the tick that triggered this
                    if (IsDisposed) break;
                    // The symbol's external screen region (ThinkOrSwim charts), same instant — nothing without saved coordinates.
                    externalPath = await ExternalScreenCapture.CaptureToFileAsync(_symbol,
                        Path.Combine(run.ImageFolder, Path.GetFileNameWithoutExtension(req.FileName) + "_ext.png"));
                    if (!IsPriceActionVisible())
                    {
                        note = "sin imagen: chart no visible";
                    }
                    else
                    {
                        using var img = await CaptureCombinedChartImageAsync();
                        if (img != null)
                        {
                            Directory.CreateDirectory(run.ImageFolder);
                            imagePath = Path.Combine(run.ImageFolder, req.FileName);
                            img.Save(imagePath, System.Drawing.Imaging.ImageFormat.Png);
                        }
                    }
                }
                catch
                {
                    imagePath = null; // a failed screenshot never disturbs the charts — noted in the md
                }
                if (req.IsEvent) SimPriceActionMarkdownWriter.AppendEvent(run, req.Label, imagePath, note ?? "sin imagen: captura no disponible");
                else SimPriceActionMarkdownWriter.AppendCandleClose(run, req.Label, imagePath, note, externalPath, req.TradeLogPath);
            }
        }
        finally { _prWorking = false; }
    }

    private RichTextBox _crossLog2 = null!; // panel 2 log

    // Log 2 has two zones, redrawn together: TOP = the latest Trigger / [Estimación] / Reset Stk "set"
    // (replaced as a unit, never accumulates), BELOW = the day's Bollinger momentum events (only
    // accumulates; cleared when the trading day changes). Redrawing the whole box each time is what lets
    // a new set replace the top without wiping the history underneath.
    private string _log2Set = string.Empty;
    // Text (+ an optional second segment on the same line, e.g. commission in orange then the net in its own color).
    private readonly List<(string Text, Color Color, string? Tail, Color TailColor)> _log2Bb = new();
    private DateOnly _log2BbDay;
    private const int Log2BbMaxLines = 400;

    private void SetLog2Set(string text, bool append)
    {
        _log2Set = append ? _log2Set + text : text;
        RenderLog2(scrollToEnd: false);
    }

    private void AddLog2Bb(DateTime eventUtc, string text, Color color)
    {
        var eastern = TimeZoneInfo.ConvertTimeFromUtc(eventUtc, EasternZone);
        var day = DateOnly.FromDateTime(eastern);
        if (day != _log2BbDay) { _log2Bb.Clear(); _log2BbDay = day; }
        _log2Bb.Add(($"{eastern:HH:mm:ss.fff}  {text}", color, null, color));
        if (_log2Bb.Count > Log2BbMaxLines) _log2Bb.RemoveAt(0);
        RenderLog2(scrollToEnd: true);
    }

    // A line already formatted by its source (no event-time prefix), kept in the same day history as the Bollinger events.
    private void AddLog2Raw(string text, Color color, string? tail = null, Color? tailColor = null)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone));
        if (day != _log2BbDay) { _log2Bb.Clear(); _log2BbDay = day; }
        _log2Bb.Add((text, color, tail, tailColor ?? color));
        if (_log2Bb.Count > Log2BbMaxLines) _log2Bb.RemoveAt(0);
        RenderLog2(scrollToEnd: true);
    }

    private void RenderLog2(bool scrollToEnd)
    {
        _crossLog2.Clear();
        if (_log2Set.Length > 0) _crossLog2.AppendText(_log2Set);
        if (_log2Set.Length > 0 && _log2Bb.Count > 0) _crossLog2.AppendText(Environment.NewLine);
        foreach (var (text, color, tail, tailColor) in _log2Bb)
        {
            if (tail == null) ChartPanel.AppendColored(_crossLog2, new[] { (text + Environment.NewLine, (Color?)color) });
            else ChartPanel.AppendColored(_crossLog2, new (string, Color?)[] { (text, color), (tail + Environment.NewLine, tailColor) });
        }
        _crossLog2.SelectionStart = scrollToEnd ? _crossLog2.TextLength : 0; // a new event shows the newest line; a new set shows its top
        _crossLog2.ScrollToCaret();
    }

    // Every "Daily" window currently open for this symbol — see MultiChartForm's original comment
    // (unchanged): removed on FormClosed so a closed window's WebView2 never gets touched again.
    private readonly List<DailyChartForm> _openDailyCharts = new();

    // Shared H-Line/Text toolbar controls (panel 2's toolbar) — public so MultiChartForm can wire
    // an additional handler that also toggles panel 3, matching original combined behavior.
    public CheckBox AthCheckBox { get; }

    // Independent from AthCheckBox above — Form1's status-bar "ATH: xxx" label calls this directly
    // (not a UI control here) to force the ATH line to show on panel 1/2 regardless of price
    // proximity. MultiChartForm exposes its own wrapper to also relay this onto panel 3.
    public async Task SetAllTimeHighModeAsync(int mode)
    {
        if (_hourlyPanel != null) await _hourlyPanel.SetAllTimeHighModeAsync(mode);
        if (_rthPanel != null) await _rthPanel.SetAllTimeHighModeAsync(mode);
    }
    public Button HLineButton { get; }
    public Button TextButton { get; }
    public TextBox ChartTextTextBox { get; }

    // Diagonal "Arrow" tool (line + arrowhead, red/green by drag direction) — per explicit
    // request, arms panel 1 AND panel 2 together (this control's own click handler below); public
    // so MultiChartForm can attach an additional handler onto the same button to also arm panel 3,
    // same split-button convention as HLineButton/TextButton above.
    public Button ArrowButton { get; }

    // The Stk Call / Stk Put / Reset Stk buttons and the ΔSpot textbox (see the constructor's stkControlsInToolbar).
    public Button StkCallButton { get; private set; } = null!;
    public Button StkPutButton { get; private set; } = null!;
    public Button ResetStkButton { get; private set; } = null!;
    public TextBox DeltaSpotTextBox => _txtDeltaSpot!;

    // Fired after this control's own T-Line/H-Line-style "Text" tool disarms itself on whichever
    // of panel 1/2 didn't place the text — MultiChartForm subscribes to also disarm panel 3.
    public event Action<ChartPanel?>? OnTextPlaced;

    // stkControlsInToolbar: true (default, the popup Live Chart window) keeps "Stk Call" / "Stk Put" / "Reset Stk" and the ΔSpot textbox in this control's
    // toolbars. Form1's Charts tab passes false: the controls are still created (and wired) here, but it puts them in its Settings tab instead.
    public TwoPanelChartsControl(string symbol, SchwabStreamerClient historyClient, ICandleFeed liveFeed, Form1 form1, bool stkControlsInToolbar = true)
    {
        _symbol        = symbol;
        _historyClient = historyClient;
        _liveFeed      = liveFeed;
        _form1         = form1;

        Dock = DockStyle.Fill;

        // Toolbar strip on top — 2-column layout (one group of controls per panel, each a single
        // compact row), matching the panels below so each group sits directly above its own chart.
        // Per explicit request: Rect/↑Verde/↓Roja/Daily/Día/ATH above panel 1, H-Line/T-Line/Text/
        // Arrow/BB edges above panel 2 (T-Line still arms BOTH panels when clicked — it just sits
        // visually in the panel 2 group), "Traer todas" removed entirely.
        var toolbar = new TableLayoutPanel
        {
            Dock        = DockStyle.Top,
            Height      = 64,
            ColumnCount = 2,
            RowCount    = 2,
            Padding     = new Padding(0)
        };
        toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        toolbar.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));
        // Row 2 grew to 42f (was 32f) to fit pnlDeltaSpot (ΔSpot label+textbox stacked, 40px tall) —
        // that panel doesn't stretch with Dock=Fill like its siblings, so at 32f it stuck out past
        // the row's own bottom edge and read as "pushed down" no matter what Margin it had.
        toolbar.RowStyles.Add(new RowStyle(SizeType.Absolute, 42f));

        var toolbarLeft = new FlowLayoutPanel
        {
            Dock          = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents  = false,
            AutoScroll    = false,
            Padding       = new Padding(4, 1, 4, 0)
        };
        var toolbarRight = new FlowLayoutPanel
        {
            Dock          = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents  = false,
            AutoScroll    = false,
            Padding       = new Padding(4, 1, 4, 0)
        };
        // AWS/Telegram (panel 2 group) didn't fit alongside H-Line/T-Line/Text/Arrow/BB edges in
        // toolbarRight's half-width column — same overflow/clipping issue the SMA Watch buttons had
        // earlier. Given their own second row, aligned under panel 2's own column only (panel 1's
        // row 1 cell stays empty — nothing was added there).
        var toolbarRightRow2 = new FlowLayoutPanel
        {
            Dock          = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents  = false,
            AutoScroll    = false,
            Padding       = new Padding(4, 1, 4, 0)
        };
        // "Exp en 3"/"CT Hora"/"CT 15Min" (per explicit request) go in their own row, aligned
        // under panel 1's own column, right above panel 1's chart — same pattern as
        // toolbarRightRow2 above for panel 2's AWS/Telegram row.
        var toolbarLeftRow2 = new FlowLayoutPanel
        {
            Dock          = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents  = false,
            AutoScroll    = false,
            Padding       = new Padding(4, 1, 4, 0)
        };
        toolbar.Controls.Add(toolbarLeft, 0, 0);
        toolbar.Controls.Add(toolbarRight, 1, 0);
        toolbar.Controls.Add(toolbarLeftRow2, 0, 1);
        toolbar.Controls.Add(toolbarRightRow2, 1, 1);

        var layout = new TableLayoutPanel
        {
            Dock        = DockStyle.Fill,
            ColumnCount = 2,
            RowCount    = 1,
            Padding     = new Padding(6, 2, 6, 6)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        ChartPanel? hourlyPanel = null;
        ChartPanel? rthPanel = null;
        var modes = new[] { ChartPanelMode.Hourly15, ChartPanelMode.Fifteen_RTH };
        for (int i = 0; i < modes.Length; i++)
        {
            var panel = new ChartPanel(symbol, _historyClient, _liveFeed, modes[i])
            {
                Dock   = DockStyle.Fill,
                Margin = new Padding(6, 2, 6, 6)
            };
            layout.Controls.Add(panel, i, 0);
            if (modes[i] == ChartPanelMode.Hourly15) hourlyPanel = panel;
            if (modes[i] == ChartPanelMode.Fifteen_RTH) rthPanel = panel;
        }
        _hourlyPanel = hourlyPanel;
        _rthPanel    = rthPanel;
        if (rthPanel != null) rthPanel.BbVolEnabled = true; // panel 2 of this tab: "Saliendo de Bollinger con Volatilidad"

        // Finviz analyst Target Price — panel 2 (15m RTH) only, individual stocks only
        // (FinvizTargetPriceService's own whitelist silently no-ops for everything else, e.g. the
        // ETFs). This is scraping, not an official API, so it's deliberately NOT tied to the app's
        // normal 6s options-polling cadence — fetched once on connect, then refreshed on its own
        // low-frequency timer, out of courtesy to Finviz.
        async void RefreshTargetPrice()
        {
            if (_rthPanel == null || IsDisposed) return;
            var price = await FinvizTargetPriceService.GetTargetPriceAsync(_symbol);
            if (!IsDisposed) _ = _rthPanel.SetTargetPriceAsync(price);
        }
        // HandleCreated (not called directly here) — the RTH panel's WebView2/CoreWebView2 isn't
        // ready yet at construction time, so an immediate call would silently no-op (SetTargetPriceAsync
        // bails out while CoreWebView2 is null) and the label wouldn't appear until the first
        // 30-minute timer tick.
        HandleCreated += (s, e) => RefreshTargetPrice();
        var targetPriceTimer = new System.Windows.Forms.Timer { Interval = 30 * 60 * 1000 }; // 30 min
        targetPriceTimer.Tick += (s, e) => RefreshTargetPrice();
        targetPriceTimer.Start();
        Disposed += (s, e) => { targetPriceTimer.Stop(); targetPriceTimer.Dispose(); };

        // Stk-line/H-Line/ATH mirroring BETWEEN panel 1 and panel 2 — lives here (not just in
        // MultiChartForm) because this control is also used standalone (Form1's "Charts" tab has
        // no MultiChartForm/panel 3 at all) — confirmed live: an H-Line drawn on panel 1 there
        // never reached panel 2, since that mirroring used to be wired ONLY as part of
        // MultiChartForm's own 3-way (panel1/2/3) loop, which simply never runs outside the popup
        // window. MultiChartForm adds panel 3's OWN edges to this pair on top when it hosts this
        // control (see its constructor) — this 2-panel edge must never be duplicated there too, or
        // a draw/delete would double-fire across the pair.
        var twoPanels = new[] { hourlyPanel, rthPanel };
        foreach (var panel in twoPanels)
        {
            if (panel == null) continue;
            panel.OnStrikeDeletedEvent += price =>
            {
                foreach (var sibling in twoPanels)
                    if (sibling != null && sibling != panel) _ = sibling.RemoveStrikeLineAsync(price);
            };
            panel.OnHLineDeletedEvent += price =>
            {
                foreach (var sibling in twoPanels)
                    if (sibling != null && sibling != panel) _ = sibling.RemoveHLineAsync(price);
            };
            panel.OnTradeMarksDeletedEvent += (pairId, strike) =>
            {
                foreach (var sibling in twoPanels)
                    if (sibling != null && sibling != panel) _ = sibling.RemoveTradeMarksAsync(pairId, strike);
            };
            panel.OnHLineDrawnEvent += (time, price) =>
            {
                foreach (var sibling in twoPanels)
                    if (sibling != null && sibling != panel) _ = sibling.AddMirroredHLineAsync(time, price);
            };
        }
        if (hourlyPanel != null)
        {
            hourlyPanel.OnAllTimeHighUpdatedEvent += newValue =>
            {
                if (rthPanel != null) _ = rthPanel.MarkAllTimeHighAsync(newValue);
            };
        }

        // Piso/Techo Cruce/Rebote (panel 1) — arms panel 2's "Abriendo la Volatilidad" watch,
        // writes to this control's own crossLog, pushes the combined snapshot to Telegram, and
        // mirrors the reference line/daily PM onto panel 2. Lives here (not just in MultiChartForm)
        // for the same standalone reason as the mirroring mesh above — confirmed live: opening the
        // Charts tab without a popup Live Chart window meant these events had zero subscribers, so
        // panel 2's volatility watch never armed and nothing reached crossLog/Telegram there.
        // MultiChartForm still subscribes to the SAME hourlyPanel events (via HourlyPanel) to also
        // mirror onto its own panel 3 (overnightPanel) — this control's handlers below only ever
        // touch panel 1/2, so no double crossLog/Telegram firing when MultiChartForm hosts this.
        if (hourlyPanel != null && rthPanel != null)
        {
            hourlyPanel.OnPisoTechoResolvedEvent += (evento, pisoTecho, caption) =>
            {
                var bullish = pisoTecho == "Techo" ? evento == "Cruce" : evento == "Rebote";
                rthPanel.ArmVolatilityOpeningWatch(bullish); // plain state/event, no CoreWebView2 — safe off the UI thread

                if (IsDisposed) return;
                BeginInvoke(() =>
                {
                    AppendLog($"{DateTime.Now:HH:mm:ss}  {caption}{Environment.NewLine}");
                    if (!SuppressOwnTelegramPushes) _ = SendPisoTechoTelegramPushAsync(caption);
                });
            };

            hourlyPanel.OnPisoTechoLevelReadyEvent += (period, price) =>
            {
                if (IsDisposed) return;
                BeginInvoke(() =>
                {
                    var sessionStart = GetTodaySessionStartFakeEpoch();
                    var sessionEnd   = GetTodaySessionEndFakeEpoch();
                    _ = rthPanel.MarkPisoTechoRefLineAsync(period, price, sessionStart, sessionEnd);
                });
            };

            hourlyPanel.OnDailyPmValueEvent += price =>
            {
                if (IsDisposed) return;
                BeginInvoke(() =>
                {
                    var sessionStart = GetTodaySessionStartFakeEpoch();
                    var visible = Form1.IsDailyPmLineEnabledFor(_symbol);
                    _ = hourlyPanel.MarkDailyPmLineAsync(price, sessionStart);
                    _ = rthPanel.MarkDailyPmLineAsync(price, sessionStart);
                    // Mark always updates the line's value even while hidden, so it's already
                    // current the moment "D.PM" gets re-checked — only the draw itself is gated.
                    _ = hourlyPanel.SetDailyPmLineVisibleAsync(visible);
                    _ = rthPanel.SetDailyPmLineVisibleAsync(visible);
                });
            };

            // Daily SMA40/100/200 lines — same idea as D.PM above but tab-Charts-only (panel 1/2),
            // per explicit request; MultiChartForm/panel 3 never subscribes to this event.
            hourlyPanel.OnDailySmaLineValueEvent += (period, price) =>
            {
                if (IsDisposed) return;
                BeginInvoke(() =>
                {
                    var sessionStart = GetTodaySessionStartFakeEpoch();
                    var visible = Form1.GetDailySmaLinesEnabledFor(_symbol).Contains(period);
                    _ = hourlyPanel.MarkDailySmaLineAsync(period, price, sessionStart);
                    _ = rthPanel.MarkDailySmaLineAsync(period, price, sessionStart);
                    _ = hourlyPanel.SetDailySmaLineVisibleAsync(period, visible);
                    _ = rthPanel.SetDailySmaLineVisibleAsync(period, visible);
                });
            };

            // Daily Bollinger Band white reference lines — panel 1 (1h) ONLY, per explicit request
            // (unlike D.PM/Daily SMA above, not mirrored to panel 2).
            hourlyPanel.OnDailyBollingerBandsValueEvent += (upper, lower) =>
            {
                if (IsDisposed) return;
                BeginInvoke(() =>
                {
                    var sessionStart = GetTodaySessionStartFakeEpoch();
                    _ = hourlyPanel.MarkDailyBollingerBandsAsync(upper, lower, sessionStart);
                });
            };

            hourlyPanel.OnPisoTechoLevelRemovedEvent += (period, duringRth) =>
            {
                if (IsDisposed) return;
                // A level crossed by the regular session's price keeps its dashed line on panel 2 (it can be deleted by
                // hand: click it, then Delete). A premarket cross or the open gap still removes it.
                if (duringRth) return;
                BeginInvoke(() => _ = rthPanel.RemovePisoTechoRefLineAsync(period));
            };

            // Race fix: hourlyPanel's HandleCreated can fire EvaluatePisoTechoOnce — and this very
            // event — before the subscriptions above ever run, especially when its history loads
            // fast (e.g. plenty of HourlyCandleStore data already cached locally). Catch up
            // immediately in that case.
            hourlyPanel.ReplayPisoTechoLevels();

            // T-Line + SMA20 breakout (panel 1) — pushes the combined snapshot, same as a trade
            // close. Same standalone reasoning as the Piso/Techo wiring above: only worked in the
            // popup before, since only MultiChartForm subscribed to it.
            hourlyPanel.OnTLineSignalEvent += message =>
            {
                if (IsDisposed) return;
                BeginInvoke(() =>
                {
                    AppendLog($"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}");
                    if (!SuppressOwnTelegramPushes) _ = SendTLineSignalTelegramPushAsync(message, "Hora");
                });
            };

            // SMA cross watch (Daily) — armed from DailyChartForm's "SMA Watch" buttons. Event log
            // already appended inside ChartPanel.EvaluateSmaCrossWatches itself; this just handles
            // crossLog + the Telegram push.
            hourlyPanel.OnSmaCrossEvent += message =>
            {
                if (IsDisposed) return;
                BeginInvoke(() =>
                {
                    AppendLog($"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}");
                    if (!SuppressOwnTelegramPushes) _ = SendSmaCrossTelegramPushAsync(message);
                });
            };

            // Daily-candle bounce off SMA20 — purely informational, log only (no Telegram). Safe to
            // leave unconditional (no image/Telegram involved), so no SuppressOwnTelegramPushes
            // check needed — the popup no longer double-subscribes to this one.
            hourlyPanel.OnDailyBounceEvent += message =>
            {
                if (IsDisposed) return;
                BeginInvoke(() => AppendLog($"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}"));
            };
        }

        if (rthPanel != null)
        {
            // Panel 2's own T-Lines are independent from panel 1's — same breakout signal,
            // evaluated against panel 2's own SMA20/candles, logged/pushed identically.
            rthPanel.OnTLineSignalEvent += message =>
            {
                if (IsDisposed) return;
                BeginInvoke(() =>
                {
                    AppendLog($"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}");
                    if (!SuppressOwnTelegramPushes) _ = SendTLineSignalTelegramPushAsync(message, "15Min");
                });
            };

            // "Salto en Efecto" still valid at 3:45 PM ET -> one Telegram push per ticker/day. Panel 2
            // reports its state; the first tick at/after 15:45 (before 16:00) decides. A per-ticker/day
            // flag file keeps app restarts and extra instances from re-sending.
            (bool Active, bool Erased, decimal? Open, decimal? Close) saltoState = default;
            var saltoPushDone = false;
            rthPanel.OnSaltoEffectStateChanged += (active, erased, open, close) => saltoState = (active, erased, open, close);
            rthPanel.OnLiveTick += (eastern, livePx) =>
            {
                if (saltoPushDone || IsDisposed) return;
                var tod = eastern.TimeOfDay;
                if (tod < new TimeSpan(15, 45, 0) || tod >= new TimeSpan(16, 0, 0)) return;
                saltoPushDone = true; // decide once per app run
                if (!saltoState.Active || saltoState.Erased || saltoState.Open == null || saltoState.Close == null) return;
                var flag = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OptionsTrader", $"salto_push_{_symbol}_{eastern:yyyyMMdd}.flag");
                if (File.Exists(flag)) return;
                try { File.WriteAllText(flag, "sent"); } catch { /* best-effort */ }
                var o = saltoState.Open.Value; var c = saltoState.Close.Value;
                var dir = o > c ? "al alza" : "a la baja";
                var caption = $"Salto en Efecto {dir} sigue vigente a las 3:45 PM (Diff={Math.Abs(o - c):F2})";
                BeginInvoke(() =>
                {
                    OnSaltoEnEfectoPushDue?.Invoke(caption);
                    if (!SuppressOwnTelegramPushes) _ = SendSaltoEnEfectoTelegramPushAsync(caption);
                });
            };

            // "Cruce de vela con PM" — log-only into the per-symbol events .md with a combined
            // snapshot, never crossLog, never Telegram (per explicit request).
            rthPanel.OnPmCrossEvent += caption =>
            {
                if (IsDisposed || SuppressOwnTelegramPushes) return;
                BeginInvoke(async () =>
                {
                    string? path = null;
                    try
                    {
                        using var combined = await CaptureCombinedChartImageAsync();
                        if (combined != null)
                        {
                            var folder = @"C:\OptionsTraderPush";
                            Directory.CreateDirectory(folder);
                            path = Path.Combine(folder, $"{_symbol}_PMCross_{DateTime.Now:yyyyMMdd_HHmmss}.png");
                            combined.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                        }
                    }
                    catch
                    {
                        path = null; // best-effort — the event still gets logged below without an image
                    }

                    EventLogMarkdownWriter.AppendEvent(_symbol, caption, path);
                });
            };
        }

        // Drawing tools + toggles for BOTH panels, consolidated into a single row above the charts
        // (previously split into a 2-column layout, one per panel, each with its own Clear button).
        // T-Line now arms BOTH panels at once with one button, same convention already used for
        // H-Line/Text/Arrow below — per explicit request. Both per-panel Clear buttons are gone
        // entirely: deleting a drawing is via the Delete key on a selected item now, not a bulk
        // clear (ClearDrawingsAsync is no longer called from here).
        var btnTLine = new Button { Text = "T-Line", Size = new Size(60, 24) };
        btnTLine.Click += async (s, e) =>
        {
            bool on = false;
            if (hourlyPanel != null) on = await hourlyPanel.ToggleTLineModeAsync();
            if (rthPanel != null) on = await rthPanel.ToggleTLineModeAsync();
            btnTLine.BackColor = on ? Color.Orange : SystemColors.Control;
        };
        // Completing a T-Line (2nd click) auto-disarms itself in chart.html — reset the button
        // color here so it doesn't stay highlighted after the fact.
        if (hourlyPanel != null) hourlyPanel.OnTLinePlacedEvent += () => btnTLine.BackColor = SystemColors.Control;
        if (rthPanel != null) rthPanel.OnTLinePlacedEvent += () => btnTLine.BackColor = SystemColors.Control;

        // Filled gray rectangle marking sideways/consolidation ranges around price+SMAs (panel 1
        // only, unchanged). Click its border to select (yellow outline), then press Delete to
        // remove just that one.
        var btnRectGris = new Button { Text = "Rect", Size = new Size(60, 24) };
        btnRectGris.Click += async (s, e) =>
        {
            if (hourlyPanel == null) return;
            var on = await hourlyPanel.ToggleRectGrisModeAsync();
            btnRectGris.BackColor = on ? Color.LightGray : SystemColors.Control;
        };
        // chart.html auto-disarms this tool itself once the 2nd click completes a rectangle — per
        // explicit request, reset the button color to match. Same pattern as the sky-blue btnRect.
        if (hourlyPanel != null) hourlyPanel.OnRectGrisPlacedEvent += () => btnRectGris.BackColor = SystemColors.Control;

        // Single-click vertical arrows (panel 1 only, unchanged): green points up, red points down,
        // tip at the click point. Click the shaft to select (yellow dashed overlay), Delete removes it.
        var btnFlechaVerde = new Button { Text = "↑ Verde", Size = new Size(60, 24) };
        var btnFlechaRoja = new Button { Text = "↓ Roja", Size = new Size(60, 24) };
        btnFlechaVerde.Click += async (s, e) =>
        {
            if (hourlyPanel == null) return;
            var on = await hourlyPanel.ToggleFlechaVerdeModeAsync();
            btnFlechaVerde.BackColor = on ? Color.LightGreen : SystemColors.Control;
        };
        btnFlechaRoja.Click += async (s, e) =>
        {
            if (hourlyPanel == null) return;
            var on = await hourlyPanel.ToggleFlechaRojaModeAsync();
            btnFlechaRoja.BackColor = on ? Color.LightSalmon : SystemColors.Control;
        };
        // Placing one arrow (either color) auto-disarms itself in chart.html — reset the
        // corresponding button's color here so it doesn't stay highlighted after the fact.
        if (hourlyPanel != null)
        {
            hourlyPanel.OnArrowPlacedEvent += up =>
            {
                if (up) btnFlechaVerde.BackColor = SystemColors.Control;
                else btnFlechaRoja.BackColor = SystemColors.Control;
            };
        }

        // "Exp en 3" / "CT Hora" / "CT 15Min" — manual snapshot buttons, per explicit request. Each
        // one just captures the same panel1+2 combined image already used for trade Entry/Close,
        // saves it to its own subfolder (so the 3 never collide), and appends one entry (symbol +
        // date/time + the image) to its own FIXED-name markdown file — NOT the per-symbol/per-day
        // EventLogMarkdownWriter file (that's already covered elsewhere); these are single shared
        // files across every symbol/day that the user reviews manually. No Telegram, no other side
        // effect — purely "I clicked this because something happened, save it for me to look at".
        async void SaveManualSnapshot(string subFolder, string fileName)
        {
            // The external (ThinkOrSwim) screen region is taken first, right at the click — it is instant, while the combined
            // image takes ~250 ms — so both show nearly the same moment. Only for a symbol with saved screen coordinates.
            var external = await ExternalScreenCapture.CaptureBitmapAsync(_symbol); // ToS Imagen window or screen coordinates, per Settings
            using var combined = await CaptureCombinedChartImageAsync();
            if (combined == null) { external?.Dispose(); return; }
            var imagePath = ManualChartMarkdownStore.SaveImage(subFolder, _symbol, combined);
            string? externalPath = null;
            if (external != null && imagePath != null)
            {
                try
                {
                    externalPath = ManualChartMarkdownStore.ExternalPathFor(imagePath);
                    external.Save(externalPath, System.Drawing.Imaging.ImageFormat.Png);
                }
                catch { externalPath = null; }
            }
            external?.Dispose();
            ManualChartMarkdownStore.AppendEntry(fileName, _symbol, imagePath, externalPath);
        }

        // A clicked button stays highlighted for the whole life of this instance (never cleared, not saved across restarts), so with several instances
        // open it is clear which ones already ran it: light green = executed; amber = right click ("the conditions were there but it did not happen").
        // Each click still does its work, the highlight only tells.
        void MarkDone(Button b, bool happened)
        {
            b.FlatStyle = FlatStyle.Flat;
            b.UseVisualStyleBackColor = false;
            b.BackColor = happened ? Color.LightGreen : Color.FromArgb(255, 213, 79);
            b.FlatAppearance.BorderColor = happened ? Color.DarkGreen : Color.FromArgb(191, 120, 0);
            b.FlatAppearance.BorderSize = 2;
        }

        var btnExpEn3 = new Button { Text = "Exp en 3", Size = new Size(66, 24) }; // 5% narrower than the original 70
        btnExpEn3.Click += (s, e) => { SaveManualSnapshot("ExpEn3", "ExpuestoEn3Charts.md"); MarkDone(btnExpEn3, true); };

        var btnCtHora = new Button { Text = "CT Hora", Size = new Size(60, 24) }; // 15% narrower than the original 70 (59.5 rounded)
        btnCtHora.Click += (s, e) => { SaveManualSnapshot("CTHora", "CTHora.md"); MarkDone(btnCtHora, true); };

        var btnCt15Min = new Button { Text = "CT 15Min", Size = new Size(70, 24) };
        btnCt15Min.Click += (s, e) => { SaveManualSnapshot("CT15Min", "CT15Min.md"); TrendDayRecorder.NoteStrategy(_symbol, "CT15Min", TrendLog); MarkDone(btnCt15Min, true); };

        var btnSalBbVol = new Button { Text = "Sal BB Vol", Size = new Size(70, 24) };
        btnSalBbVol.Click += (s, e) => { SaveManualSnapshot("SalBBVol", "SalBBVol.md"); TrendDayRecorder.NoteStrategy(_symbol, "SalBBVol", TrendLog); MarkDone(btnSalBbVol, true); };

        // "Ent BB Vol": exactly what "Sal BB Vol" does (the combined charts snapshot + ThinkOrSwim region appended to a shared note, and the strategy
        // noted for the trend tables), but into its own note: EntBBVol.md (images under C:\OptionsTraderPush\EntBBVol).
        var btnEntBbVol = new Button { Text = "Ent BB Vol", Size = new Size(70, 24) };
        btnEntBbVol.Click += (s, e) => { SaveManualSnapshot("EntBBVol", "EntBBVol.md"); TrendDayRecorder.NoteStrategy(_symbol, "EntBBVol", TrendLog); MarkDone(btnEntBbVol, true); };

        // RIGHT click on a strategy button = "the conditions (T-Line) were there but the strategy did not happen": the strategy goes struck through
        // (~~name~~) in the trend tables' Estrategia cell, for the statistics. Only that cell — no snapshot, no image. A normal click later turns it back.
        void NotHappenedOnRightClick(Button b, string strategy) =>
            b.MouseUp += (s, e) =>
            {
                if (e.Button == MouseButtons.Right && b.ClientRectangle.Contains(e.Location))
                {
                    TrendDayRecorder.NoteStrategy(_symbol, strategy, TrendLog, happened: false);
                    MarkDone(b, false);
                }
            };
        NotHappenedOnRightClick(btnCt15Min, "CT15Min");
        NotHappenedOnRightClick(btnSalBbVol, "SalBBVol");
        NotHappenedOnRightClick(btnEntBbVol, "EntBBVol");

        // "Stk Call"/"Stk Put" — panel 2 only. Toggle: ON captures the grid's closest 4 Call/Put
        // strikes to spot (Level 1-4) and draws them as short dashed reference lines pinned to
        // panel 2's right edge; OFF clears them. Captured ONCE at click time — per explicit
        // request, does NOT stay in sync with the grid afterward.
        // GetQuoteSnapshot's OtmCalls is ordered DESCENDING by strike (farthest-OTM first, closest/
        // Level-1 LAST — see PopulateQuotesGrid's own countsFilter branch), the opposite of OtmPuts
        // (already closest-first) — TakeLast, not Take, to actually get Level 1-4.
        var btnStkCall = new Button { Text = "Stk Call", Size = new Size(56, 24), ForeColor = Color.DarkGreen };
        btnStkCall.Click += async (s, e) =>
        {
            _stkCallOn = !_stkCallOn;
            btnStkCall.BackColor = _stkCallOn ? Color.LightGreen : SystemColors.Control;
            _callTrack.Entries.Clear(); // toggling either button off/on cancels any in-progress tracking
            _callMinMax.Clear();
            if (!_stkCallOn) { _stkCallStrikes.Clear(); if (rthPanel != null) await rthPanel.SetStkCallLinesAsync(Array.Empty<decimal>()); return; }
            // Before market open, Form1's own quote polling hasn't started yet — GetQuoteSnapshot's
            // OtmCalls can be stale relative to how far the spot moved overnight. Pick the nearest
            // strikes off the live tick instead in that case; once the market is open, unchanged.
            var snapshot = _form1.GetQuoteSnapshot(_symbol);
            _stkCallStrikes = (!MarketHours.IsOpen ? PickStrikesNearLiveSpot(isCall: true) : null)
                ?? snapshot?.OtmCalls.TakeLast(4).Select(q => q.StrikePrice).ToList() ?? new List<decimal>();
            if (rthPanel != null) await rthPanel.SetStkCallLinesAsync(_stkCallStrikes);
            CaptureStkMinMax(isCall: true);
        };

        var btnStkPut = new Button { Text = "Stk Put", Size = new Size(56, 24), ForeColor = Color.Red };
        btnStkPut.Click += async (s, e) =>
        {
            _stkPutOn = !_stkPutOn;
            btnStkPut.BackColor = _stkPutOn ? Color.LightSalmon : SystemColors.Control;
            _putTrack.Entries.Clear();
            _putMinMax.Clear();
            if (!_stkPutOn) { _stkPutStrikes.Clear(); if (rthPanel != null) await rthPanel.SetStkPutLinesAsync(Array.Empty<decimal>()); return; }
            var snapshot = _form1.GetQuoteSnapshot(_symbol);
            _stkPutStrikes = (!MarketHours.IsOpen ? PickStrikesNearLiveSpot(isCall: false) : null)
                ?? snapshot?.OtmPuts.Take(4).Select(q => q.StrikePrice).ToList() ?? new List<decimal>();
            if (rthPanel != null) await rthPanel.SetStkPutLinesAsync(_stkPutStrikes);
            CaptureStkMinMax(isCall: false);
        };

        // Toggles the 1h panel between Daily (last 20 days, aggregated from up to ~200 trading
        // days of persisted hourly history) and plain Hourly candles.
        var btnDaily = new Button { Text = "Daily", Size = new Size(70, 24) };
        // Opens a separate window with its own fresh WebView2 instead of toggling in place on
        // this panel's own chart — see DailyChartForm's own comment for why (an unresolved
        // rendering bug in the in-place toggle: correct data/axis range, but candles stayed
        // invisible until a manual scroll).
        btnDaily.Click += (s, e) =>
        {
            var dailyCandles = ChartPanel.GetLastDailyCandles(_symbol, 250); // enough for SMA100/200 to have data
            var dailyForm = new DailyChartForm(_symbol, dailyCandles, _historyClient);
            _openDailyCharts.Add(dailyForm);
            dailyForm.FormClosed += (s2, e2) => _openDailyCharts.Remove(dailyForm);
            AttachDailyMirroring(dailyForm);
            dailyForm.Show();
        };

        // Dashed vertical lines separating the 7 hourly candles of each trading day (last 4 lines
        // = last 5 days; today's candles sit unbounded to the right of the most recent one).
        var chkDayDividers = new CheckBox { Text = "Día", AutoSize = true, Checked = true, Margin = new Padding(6, 4, 3, 3) };
        chkDayDividers.CheckedChanged += async (s, e) =>
        {
            if (hourlyPanel == null) return;
            await hourlyPanel.ToggleDayDividersAsync();
        };

        // Shows/hides the ATH reference line — drawn on all 3 panels (panel 3 lives on
        // MultiChartForm, which attaches its own additional CheckedChanged handler onto this same
        // checkbox — see MultiChartForm's constructor).
        AthCheckBox = new CheckBox { Text = "ATH", AutoSize = true, Checked = true, Margin = new Padding(3, 4, 3, 3) };
        AthCheckBox.CheckedChanged += async (s, e) =>
        {
            if (hourlyPanel != null) await hourlyPanel.SetAllTimeHighVisibleAsync(AthCheckBox.Checked);
            if (rthPanel != null) await rthPanel.SetAllTimeHighVisibleAsync(AthCheckBox.Checked);
        };

        // Single "Text" button arms text-placement mode on all panels at once — no mirroring, each
        // panel only places text where IT was clicked. Reads the Windows clipboard fresh each time
        // this button is pressed. Source text for the "Text" tool below — declared here (used by
        // TextButton.Click) but only actually added to the layout further down.
        ChartTextTextBox = new TextBox
        {
            Dock       = DockStyle.Top,
            Height     = 28,
            Multiline  = true,
            ScrollBars = ScrollBars.Vertical,
            Font       = new Font("Segoe UI", 9F)
        };
        // Enter on the last line stamps it with the current time (e.g. "9:34 Lo que escribí"),
        // copies that stamped line to the clipboard, and starts a fresh empty line for the next
        // note — per explicit request. Shift+Enter still inserts a plain newline (multi-line notes
        // before stamping). Only ever operates on the LAST line, since that's where typing/Enter
        // naturally happens; earlier lines are left alone.
        ChartTextTextBox.KeyDown += (s, e) =>
        {
            if (e.KeyCode != Keys.Enter || e.Shift) return;
            e.SuppressKeyPress = true;
            e.Handled = true;

            var lines = ChartTextTextBox.Text.Split('\n');
            var lastIndex = lines.Length - 1;
            var lastLine = lines[lastIndex].TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(lastLine)) return; // nothing typed on this line yet

            var stamped = $"{DateTime.Now:H:mm} {lastLine}";
            lines[lastIndex] = stamped;

            ChartTextTextBox.Text = string.Join(Environment.NewLine, lines) + Environment.NewLine;
            Clipboard.SetText(stamped);
            ChartTextTextBox.SelectionStart = ChartTextTextBox.Text.Length;
        };

        HLineButton = new Button { Text = "H-Line", Size = new Size(60, 24) };
        // Extra left margin, per explicit request — pushes Text/Arrow/BB edges (everything after
        // it in the flow) 40px further right, without moving H-Line/T-Line before it.
        TextButton = new Button { Text = "Text", Size = new Size(60, 24), Margin = new Padding(3, 3, 3, 3) };
        ArrowButton = new Button { Text = "Arrow", Size = new Size(60, 24) };

        // Auto-disarm H-Line 15s after the last line drawn, same behavior as the Arrow tool below —
        // per explicit request. Disarms via HLineButton.PerformClick() (only while armed) so every
        // Click handler attached to this button also runs (MultiChartForm's extra one that toggles
        // panel 3), instead of leaving that panel armed with a button that says otherwise.
        var hLineAutoDisarmTimer = new System.Windows.Forms.Timer { Interval = 15000 };
        hLineAutoDisarmTimer.Tick += (s, e) =>
        {
            hLineAutoDisarmTimer.Stop();
            if (HLineButton.BackColor == Color.LightSalmon) HLineButton.PerformClick();
        };
        Disposed += (s, e) => hLineAutoDisarmTimer.Dispose();
        void RestartHLineAutoDisarmTimer()
        {
            hLineAutoDisarmTimer.Stop();
            hLineAutoDisarmTimer.Start();
        }
        if (hourlyPanel != null) hourlyPanel.OnHLineDrawnEvent += (t, p) => RestartHLineAutoDisarmTimer();
        if (rthPanel != null) rthPanel.OnHLineDrawnEvent += (t, p) => RestartHLineAutoDisarmTimer();

        // Panel-1/2 half of the shared H-Line arm/disarm — MultiChartForm attaches its own extra
        // Click handler onto this same button to also toggle panel 3 (see its constructor), same
        // "sequential toggle → last result wins the button color" behavior as before the split.
        HLineButton.Click += async (s, e) =>
        {
            bool on = false;
            if (hourlyPanel != null) on = await hourlyPanel.ToggleHLineModeAsync();
            if (rthPanel != null) on = await rthPanel.ToggleHLineModeAsync();
            HLineButton.BackColor = on ? Color.LightSalmon : SystemColors.Control;
            if (!on) hLineAutoDisarmTimer.Stop(); // manually turned off — no countdown to run
        };

        // "P-Line" — price-alert line, panel 2 (15m RTH) ONLY, per explicit request (unlike
        // H-Line/T-Line/Text/Arrow above, no panel-1 half, no MultiChartForm panel-3 wiring).
        var btnPLine = new Button { Text = "P-Line", Size = new Size(60, 24) };
        btnPLine.Click += async (s, e) =>
        {
            if (rthPanel == null) return;
            var on = await rthPanel.TogglePLineModeAsync();
            btnPLine.BackColor = on ? Color.MediumPurple : SystemColors.Control;
        };
        // Single-shot tool — chart.html auto-disarms itself the moment the line is placed.
        if (rthPanel != null) rthPanel.OnPLinePlacedEvent += () => btnPLine.BackColor = SystemColors.Control;

        // Fires once a live tick crosses an armed P-Line — capture the combined panel1+2 snapshot
        // and push it to Telegram, same pattern as OnPmCrossEvent below. The line stays drawn on
        // the chart afterward (chart.html never removes it); only the push itself is one-shot.
        if (rthPanel != null)
        {
            rthPanel.OnPLineCrossedEvent += (price, direction) =>
            {
                if (IsDisposed) return;
                BeginInvoke(async () =>
                {
                    var arrow = direction == "above" ? "▲" : "▼";
                    var message = $"{_symbol}: precio cruzó {price:F2} {arrow}";
                    AppendLog($"{DateTime.Now:HH:mm:ss}  [P-Line] {message}{Environment.NewLine}");
                    // if (!SuppressOwnTelegramPushes)
                    //     _ = SendPLineCrossedTelegramPushAsync(message);
                    _ = ClosePracticeByPLineAsync(price); // an open practice closes when the spot reaches the P-Line
                    _ = _form1.ClosePLineTradesAsync(_symbol, price, _lastLiveSpotPrice); // so do the open demo / simulation trades (first event wins: target or P-Line)
                });
            };
        }

        // Trend text (SMA20/40 short-term, SMA100/200 long-term + reminder dashes) from panel 1, logged
        // whenever the trend pair changes — including premarket (see below).
        if (hourlyPanel != null)
        {
            // Panel 1 decides whether today is the matching 1er Salto; panel 2 draws "Salto en Efecto".
            // Not replayed: if panel 2's page isn't ready when this fires, it's lost until panel 1's value changes.
            hourlyPanel.OnSaltoSetupChanged += (crossUp, saltoDays) =>
            {
                if (IsDisposed) return;
                BeginInvoke(() => { _ = rthPanel?.SetSaltoSetupAsync(crossUp, saltoDays); });
            };
            hourlyPanel.OnTrendStateChanged += (shortDir, longDir) =>
            {
                // First 4 segments are the "<largo> - <corto>" line + its newline (now shown in the
                // header strip instead, see ChartPanel's _trendHost) — only the dash-reminder lines
                // after it (present only when shortDir == longDir) still go to this log, per
                // explicit request. Nothing logged when there are none.
                var segs = ChartPanel.TrendLogSegments(shortDir, longDir)?.Skip(4).ToList();
                if (segs == null || segs.Count == 0 || IsDisposed) return;
                // Logged immediately, premarket included — the point is to show what panel 1 is
                // already displaying before the open (AppendLog itself drops pre-9:30 text).
                BeginInvoke(() => ChartPanel.AppendColored(_crossLog, segs));
            };
        }

        // "Trigger Call"/"Trigger Put" wick analysis (panel 2 only) — see ChartPanel.
        // OnWickTriggerEvent's own comment for the full rule. Logged, no Telegram push. Also arms
        // the Ask(frozen)/Bid(live)/PnL% tracking on the Stk Call/Put lines — ported from the
        // Simulator's identical feature — but only if the matching button is already ON.
        if (rthPanel != null)
        {
            // Arrow pair armed the Trigger -> default ΔSpot to 1 (only if still empty, never over a value
            // the user typed) so the [Estimación] is computed from the very first Trigger.
            // Bollinger momentum (Validación / Toque / perdida), fed by panel 2's Level 1 ticks — see
            // ChartPanel.FeedBbMomentum. Goes to the history zone of log 2, below the Trigger set.
            // Double click on a candle of the 15m RTH chart -> window with that candle's 1-minute candles.
            // One window per symbol, re-targeted by each double click; it hooks the panel's minute updates
            // only while it is open.
            CandleDetailForm? candleDetail = null;
            _openCandleDetail = () => candleDetail is { IsDisposed: false } open ? open : null; // for the notes of a close
            Action? minutesChanged = null;
            rthPanel.OnCandleDetailRequested += async (bucketStartUtc, priceMin, priceMax, barSpacing, linesJson) =>
            {
                if (IsDisposed) return;
                if (candleDetail == null || candleDetail.IsDisposed)
                {
                    var window = new CandleDetailForm(_symbol, rthPanel.Height);
                    // Double click on a 1-minute candle: the 4 nearest OTM strikes of its side. Forming minute: the live chain;
                    // a formed one: the last poll saved at or before its last second (needs "Save to CSV" on at that time).
                    window.StrikeProvider = (minuteUtc, bullish, forming, fixedStrikes) =>
                    {
                        var snapshot = _form1.GetQuoteSnapshot(_symbol);
                        if (snapshot == null || snapshot.Value.AllQuotes.Count == 0)
                            return new StrikeQuoteResult(Array.Empty<StrikeQuote>(), "sin cadena de opciones");
                        if (forming)
                        {
                            var spot = snapshot.Value.AllQuotes[0].SpotPrice;
                            var live = fixedStrikes != null
                                ? StrikeQuotePicker.ForStrikes(snapshot.Value.AllQuotes, bullish, fixedStrikes)
                                : StrikeQuotePicker.Nearest(snapshot.Value.AllQuotes, bullish, spot);
                            return new StrikeQuoteResult(live, live.Count == 0 ? "sin datos de opciones ahora" : null, spot);
                        }
                        return OptionChainHistory.GetAtEndOfMinute(_symbol, snapshot.Value.AllQuotes[0].ExpirationDate, bullish, minuteUtc, fixedStrikes);
                    };
                    // P-Line / .50 / 1.00 and the PnL path, like in the Simulator; the estimate sizes the position with the live settings.
                    window.EnableAnalysisBar(ask => int.TryParse(Form1.GetContractsValue(ask), out var n) ? n : 0);
                    window.EnableStrikeGraphs((minuteUtc, calls) =>
                        StrikeGraphs().Open(minuteUtc, calls));
                    window.AttachPLines(rthPanel.PLines);
                    candleDetail = window;
                    minutesChanged = () => window.MarkDirty();
                    rthPanel.OnMinuteCandlesChanged += minutesChanged;
                    Action<decimal, long, bool> onMark = (price, seconds, isClose) => window.AddTrade(price, seconds, isClose);
                    rthPanel.OnEntrySpotMarked += onMark; // a trade opened/closed while the window is open gets its rayita too
                    window.FormClosed += (s2, e2) => { rthPanel.OnMinuteCandlesChanged -= minutesChanged; rthPanel.OnEntrySpotMarked -= onMark; };
                    if (FindForm() is { } owner)
                        window.DockOver(owner, () => hourlyPanel.PointToScreen(new Point(0, ChartPanel.HeaderRowHeight))); // over panel 1, its Alcista / Bajista words stay visible
                    window.Show(FindForm());
                }
                candleDetail.DockIfStillDocked();
                try
                {
                    await candleDetail.ShowBucketAsync(bucketStartUtc, rthPanel.GetMinuteCandles, rthPanel.GetMinuteBucketState, freezeWhenClosed: true, priceMin, priceMax, barSpacing, () => rthPanel.LastTickUtc, linesJson);
                }
                catch { /* diagnostics window — never disturb the charts */ }
            };

            // Open revisit (first 15m candle): the price left the open, came back through it and the body is now >= 40 %
            // of the wick. Log line and taskbar flash (no Telegram). The chart line is drawn by the
            // panel itself (ChartPanel.FeedOpenRevisit -> markOpenRevisit).
            // DISABLED (the Open revisit analysis is switched off, see ChartPanel.FeedOpenRevisit's call): no log line, no taskbar flash.
            // rthPanel.OnOpenRevisitEvent += ev =>
            // {
            // if (IsDisposed) return;
            // var arrow = ev.BodyUp ? "▲" : "▼";
            // var message = $"{_symbol}: Open revisitado {arrow} — wick {ev.Wick:F2}, body {ev.Body:F2} ({ev.Body / ev.Wick:P0}), precio {ev.Price:F2}, open {ev.Open:F2}";
            // AppendLog($"{DateTime.Now:HH:mm:ss}  [Open] {message}{Environment.NewLine}");
            // WindowFlasher.FlashUntilForeground(FindForm());
            // // No Telegram for this alert (per explicit request): line on the chart, log and taskbar flash only.
            // };

            // DISABLED (the Bollinger momentum Validación / Toque lines of log 2 are switched off; ChartPanel no longer feeds the detector).
            // rthPanel.OnBbMomentumEvent += ev =>
            // {
            // if (IsDisposed) return;
            // var (text, color) = BbMomentumText.For(ev);
            // AddLog2Bb(ev.TimeUtc, text, color);
            // // WORKAROUND (disabled on purpose): the Bollinger momentum events (Validación / Toque) used to be
            // // recorded in the RTH_PriceAction note as indented entries with their own screenshot. Only the
            // // 15-minute candle-close images are kept for now. To bring the indented entries back, uncomment the
            // // line below (the Simulator has its twin in SimulatorForm.LogBbEvent); the writer, the queue and
            // // RecordPriceActionEvent are untouched.
            // // RecordPriceActionEvent(ev, text);
            // };
            // 15m candle closes (from the same Level 1 ticks) -> RTH Price Action screenshots. The first
            // control opened for this symbol is the one that records.
            ClaimPriceAction();
            Disposed += (s, e) => ReleasePriceAction();
            rthPanel.OnRthCandleClosedEvent += OnLiveCandleClosed;
            rthPanel.OnRthOpenEvent += OnLiveSessionOpened;
            rthPanel.OnWickAnalysisArmedEvent += () =>
            {
                if (_txtDeltaSpot != null && string.IsNullOrWhiteSpace(_txtDeltaSpot.Text)) _txtDeltaSpot.Text = "1";
            };
            rthPanel.OnArrowScenarioEvent += isPut =>
            {
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke(() => ScrollOptionsGridToSide(isPut));
            };
            rthPanel.OnWickTriggerEvent += label =>
            {
                if (IsDisposed) return;
                BeginInvoke(() =>
                {
                    // Log 2 (under panel 2) holds the latest "set": this Trigger line, with its
                    // [Estimación] block (if any) appended right below by ArmTriggerStkTracking. Moved
                    // out of log 1, per explicit request. Plain text, no premarket filter (the Trigger
                    // only fires inside the session's first 15m candle anyway).
                    SetLog2Set($"{DateTime.Now:HH:mm:ss}  [{_symbol}] {label}{Environment.NewLine}", append: false);
                    ArmTriggerStkTracking(label);
                });
            };
        }

        // Panel-1/2 half of the shared Text arm/disarm — see TextButton's XML-ish comment above and
        // MultiChartForm's own extra Click handler for the panel-3 half.
        TextButton.Click += async (s, e) =>
        {
            bool on = false;
            if (hourlyPanel != null) on = await hourlyPanel.ToggleTextModeAsync(ChartTextTextBox.Text);
            if (rthPanel != null) on = await rthPanel.ToggleTextModeAsync(ChartTextTextBox.Text);
            TextButton.BackColor = on ? Color.LightBlue : SystemColors.Control;
        };

        // A click on whichever panel actually placed the text auto-disarms just THAT panel's own
        // JS state (see chart.html's textArmed handling) — the other panels armed it too (the Text
        // tool arms all 3 at once) and are still waiting for a click of their own. Force the other
        // ONE of panel 1/2 off too and reset the button, then notify MultiChartForm (via
        // OnTextPlaced) so it can do the same for panel 3.
        void DisarmTextModeInternal(ChartPanel? placedOn)
        {
            TextButton.BackColor = SystemColors.Control;
            if (hourlyPanel != null && hourlyPanel != placedOn) _ = hourlyPanel.ToggleTextModeAsync(string.Empty);
            if (rthPanel != null && rthPanel != placedOn) _ = rthPanel.ToggleTextModeAsync(string.Empty);
            OnTextPlaced?.Invoke(placedOn);
        }
        if (hourlyPanel != null) hourlyPanel.OnTextPlacedEvent += () => DisarmTextModeInternal(hourlyPanel);
        if (rthPanel != null) rthPanel.OnTextPlacedEvent += () => DisarmTextModeInternal(rthPanel);
        _disarmTextModeInternal = DisarmTextModeInternal;

        // Panel-1/2 half of the shared diagonal Arrow arm/disarm — same "stays armed until pressed
        // again" toggle as DZ/SZ (no auto-disarm-on-placement, so no reset wiring needed beyond the
        // toggle's own return value). MultiChartForm attaches an extra Click handler onto this same
        // button to also arm panel 3, same split-button convention as HLineButton/TextButton.
        // Auto-disarm the diagonal Arrow tool after 15s of no new arrow being drawn — per explicit
        // request, it stays armed for drawing several in a row (see ArrowButton.Click below,
        // "stays armed until pressed again"), but shouldn't stay armed indefinitely if the user
        // just forgets to turn it off. Restarted on every OnDiagonalArrowPlacedEvent below; each new
        // arrow pushes the deadline back out another 15s instead of the timer running independently.
        var arrowAutoDisarmTimer = new System.Windows.Forms.Timer { Interval = 15000 };
        arrowAutoDisarmTimer.Tick += async (s, e) =>
        {
            arrowAutoDisarmTimer.Stop();
            if (hourlyPanel != null) await hourlyPanel.ToggleArrowModeAsync();
            if (rthPanel != null) await rthPanel.ToggleArrowModeAsync();
            ArrowButton.BackColor = SystemColors.Control;
        };
        Disposed += (s, e) => arrowAutoDisarmTimer.Dispose();
        void RestartArrowAutoDisarmTimer()
        {
            arrowAutoDisarmTimer.Stop();
            arrowAutoDisarmTimer.Start();
        }
        if (hourlyPanel != null) hourlyPanel.OnDiagonalArrowPlacedEvent += RestartArrowAutoDisarmTimer;
        if (rthPanel != null) rthPanel.OnDiagonalArrowPlacedEvent += RestartArrowAutoDisarmTimer;

        // "DZ/SZ": a copy of the Simulator's button — the zone-lines drawing mode — but on panel 2 (15m RTH) only. While it is on, click 1 draws a green line
        // (demand) and click 2 a red one (supply), from the click to the right edge; each pair also fills the zone between its two lines; and so on, pair after
        // pair, until the button is pressed again. A line is selected with a click and removed with Delete (its pair goes with it). Session-only, like the
        // Simulator's and the popup's.
        var btnDzSz = new TwoColorButton(("DZ", Color.Green), ("/", Color.DimGray), ("SZ", Color.Red)) { Size = new Size(60, 24) }; // "DZ" green, "SZ" red
        // Like the Arrow button: it stays armed for pair after pair, but turns itself off after 15 s without a new line (the countdown restarts with every
        // line drawn). If that happens with a pair half drawn, the lone first line is discarded so the next zones still pair up correctly.
        var dzSzOn = false;
        var dzSzAutoDisarmTimer = new System.Windows.Forms.Timer { Interval = 15000 };
        dzSzAutoDisarmTimer.Tick += async (s, e) =>
        {
            dzSzAutoDisarmTimer.Stop();
            if (!dzSzOn || rthPanel == null) return;
            dzSzOn = await rthPanel.ToggleDzSzModeAsync(discardIncomplete: true);
            btnDzSz.BackColor = dzSzOn ? Color.LightGreen : SystemColors.Control;
        };
        Disposed += (s, e) => dzSzAutoDisarmTimer.Dispose();
        if (rthPanel != null)
            rthPanel.OnZoneLineDrawnEvent += () =>
            {
                if (!dzSzOn) return;
                dzSzAutoDisarmTimer.Stop();
                dzSzAutoDisarmTimer.Start();
            };
        btnDzSz.Click += async (s, e) =>
        {
            if (rthPanel == null) return;
            dzSzOn = await rthPanel.ToggleDzSzModeAsync();
            btnDzSz.BackColor = dzSzOn ? Color.LightGreen : SystemColors.Control;
            if (!dzSzOn) dzSzAutoDisarmTimer.Stop(); // turned off by hand: nothing to count down
        };

        // "Ask/Bid": the next click on a candle of panel 2 opens the Ask+Bid strike graph from that candle's start (green = calls, red = puts),
        // fed live. Display only.
        var btnAskBid = new Button { Text = "Ask/Bid", Size = new Size(56, 24) };
        var askBidArmed = false;
        btnAskBid.Click += async (s, e) =>
        {
            if (rthPanel == null) return;
            askBidArmed = await rthPanel.SetAskBidPickAsync(!askBidArmed);
            btnAskBid.BackColor = askBidArmed ? Color.Gold : SystemColors.Control;
        };
        if (rthPanel != null)
            rthPanel.OnAskBidCandlePicked += (bucketUtc, calls) => BeginInvoke(new Action(() =>
            {
                LiveStrikeGraphs.Log($"candle picked {bucketUtc:HH:mm} UTC, {(calls ? "green" : "red")}");
                if (IsDisposed) return;
                askBidArmed = false;
                btnAskBid.BackColor = SystemColors.Control;
                StrikeGraphs().Open(bucketUtc, calls, askAndBid: true, spanMinutes: 15);
            }));

        // "↗ Sal BB Vol": the same 2-click arrow on panel 2, single-shot, that also writes "Sal BB Vol" + "(Call)" / "(Put)" at its end — a visual
        // reminder that a Bollinger exit with volatility is awaited. It shares the page's arrow state with the plain Arrow tool, so each button
        // disarms the other before arming. It does not count for the red/green pair of the wick analysis nor for the options-grid scroll.
        // A second one, "↗ Ent BB Vol", is the same arrow with the label "Pot Ent a BB" (entering the band). Only one of the three arrow tools is armed at a time.
        var btnBbVolArrow = new Button { Text = "↗ Sal BB Vol", Size = new Size(90, 24) };
        var btnEntBbArrow = new Button { Text = "↗ Ent BB Vol", Size = new Size(90, 24) };
        string? armedLabel = null; // the label of the armed labeled arrow, null when none
        void ShowLabeledArrowState()
        {
            btnBbVolArrow.BackColor = armedLabel == "Sal BB Vol" ? Color.LightYellow : SystemColors.Control;
            btnEntBbArrow.BackColor = armedLabel == "Pot Ent a BB" ? Color.LightYellow : SystemColors.Control;
        }
        async Task ToggleLabeledArrowAsync(string label)
        {
            if (rthPanel == null) return;
            if (armedLabel == null && ArrowButton.BackColor != SystemColors.Control) // the plain Arrow is on: turn it off first (both panels it armed)
            {
                if (hourlyPanel != null) await hourlyPanel.ToggleArrowModeAsync();
                await rthPanel.ToggleArrowModeAsync();
                arrowAutoDisarmTimer.Stop();
                ArrowButton.BackColor = SystemColors.Control;
            }
            armedLabel = await rthPanel.ToggleLabeledArrowModeAsync(label) ? label : null; // the page switches labels or disarms
            ShowLabeledArrowState();
        }
        btnBbVolArrow.Click += async (s, e) => await ToggleLabeledArrowAsync("Sal BB Vol");
        btnEntBbArrow.Click += async (s, e) => await ToggleLabeledArrowAsync("Pot Ent a BB");
        if (rthPanel != null)
            rthPanel.OnBbVolArrowPlacedEvent += () => { armedLabel = null; ShowLabeledArrowState(); };

        ArrowButton.Click += async (s, e) =>
        {
            if (armedLabel != null && rthPanel != null) // a labeled arrow is armed: disarm it before the plain tool takes over
            {
                await rthPanel.ToggleLabeledArrowModeAsync(armedLabel); // same label again = disarm
                armedLabel = null;
                ShowLabeledArrowState();
            }
            bool on = false;
            if (hourlyPanel != null) on = await hourlyPanel.ToggleArrowModeAsync();
            if (rthPanel != null) on = await rthPanel.ToggleArrowModeAsync();
            ArrowButton.BackColor = on ? Color.LightYellow : SystemColors.Control;
            if (!on) arrowAutoDisarmTimer.Stop(); // manually turned off — no countdown to run
        };

        // Shows/hides the white Bollinger-band edge markers on this panel — checked by default
        // (matches the always-on behavior before this toggle existed).
        var chkBollingerEdges = new CheckBox { Text = "BB edges", AutoSize = true, Checked = false, Margin = new Padding(3, 4, 3, 3) };
        chkBollingerEdges.CheckedChanged += async (s, e) =>
        {
            if (rthPanel == null) return;
            await rthPanel.SetBollingerEdgeMarkersVisibleAsync(chkBollingerEdges.Checked);
        };

        // "SMA Watch" buttons removed from this toolbar entirely, per explicit request — arming is
        // Daily-chart-only now (SmaDailyWatchStore + DailyChartForm's own buttons). The SMA the
        // watch evaluates is the DAILY-timeframe SMA (see ChartPanel.EvaluateSmaCrossWatches), which
        // is a different value than this panel's own hourly SMA line — having a button/marker here
        // implied it was watching the hourly SMA, which was misleading. Arming from Daily still
        // relays into the live 1h panel's detection (AttachDailyMirroring below), unchanged.

        // The per-ticker "AWS" / "Telegram" checkboxes moved to Form1's Settings tab (next to Save Dumps / Quotes to CSV), per explicit
        // request: same per-symbol store (tickers.json), see Form1.BuildAwsTelegramSettingsCheckboxes.

        // Polling interval (seconds) — per-symbol, default 6, per explicit request to give some
        // tickers more/less granularity than others. NumericUpDown is a textbox with built-in +/-
        // buttons, matching what was asked for. Persists immediately on change and, if this symbol
        // is the one Form1 is actively polling right now, updates that live timer's Interval too
        // (no reconnect needed) — see Form1.SetPollingIntervalFor/ApplyLivePollingInterval. Also
        // drives the Charts tab's own update cadence, since it just mirrors Form1's own poll cycle
        // (OnQuotesUpdatedEvent), not a separate timer.
        var lblPollingInterval = new Label { Text = "Poll(s)", AutoSize = true, Margin = new Padding(12, 6, 2, 3) };
        var numPollingInterval = new NumericUpDown
        {
            Minimum = 1,
            Maximum = 60,
            Value   = Math.Clamp(Form1.GetPollingIntervalFor(_symbol), 1, 60),
            Width   = 50,
            Margin  = new Padding(2, 3, 3, 3)
        };
        // While a trade of the Charts tab has the poll at its fast rhythm, the box shows that value on turquoise; then the saved one
        // on white again. Showing it never saves it; what is typed meanwhile is saved as the normal value.
        var showingRhythm = false;
        void ShowPollRhythm()
        {
            var fast = _form1.FastPollSecondsFor(_symbol);
            showingRhythm = true;
            numPollingInterval.Value = Math.Clamp(fast ?? Form1.GetPollingIntervalFor(_symbol), 1, 60);
            numPollingInterval.BackColor = fast == null ? Color.White : Color.FromArgb(0, 184, 169);
            showingRhythm = false;
        }
        numPollingInterval.ValueChanged += (s, e) =>
        {
            if (showingRhythm) return;
            var seconds = (int)numPollingInterval.Value;
            Form1.SetPollingIntervalFor(_symbol, seconds);
            _form1.ApplyLivePollingInterval(_symbol, seconds);
            if (_form1.FastPollSecondsFor(_symbol) != null) BeginInvoke(ShowPollRhythm);
        };
        _form1.FastPollChanged += ShowPollRhythm;
        Disposed += (s, e) => _form1.FastPollChanged -= ShowPollRhythm;
        ShowPollRhythm();

        // "Reset Stk" + ΔSpot — ported from the Simulator, placed next to Poll(s) per explicit
        // request. See ToggleResetStk/LogProjectedStkEstimate above for the full behavior.
        var btnResetStk = new Button { Text = "Reset Stk", AutoSize = true, Margin = new Padding(12, 3, 3, 3) };
        btnResetStk.Click += (s, e) =>
        {
            ToggleResetStk(rthPanel);
            btnResetStk.BackColor = _resetStkOn ? Color.LightYellow : SystemColors.Control;
        };
        // No label — per explicit request, just the textbox (tooltip carries the "ΔSpot" meaning
        // instead of a visible label).
        _txtDeltaSpot = new TextBox { Width = 50, Margin = new Padding(3, 3, 3, 3) };
        new ToolTip().SetToolTip(_txtDeltaSpot, "ΔSpot estimado");

        // The "time — price" label of panel 2's last tick that used to sit in the toolbar was removed on request (the chart itself shows it at the
        // bottom right). The live spot is still tracked here.
        if (rthPanel != null)
        {
            rthPanel.OnLiveTick += (eastern, price) =>
            {
                _lastLiveSpotPrice = price; // see PickStrikesNearLiveSpot — fires premarket too
            };
        }

        // Panel 1 group, per explicit request/order: Rect, ↑Verde, ↓Roja, Daily, Día, ATH.
        toolbarLeft.Controls.Add(btnRectGris);
        toolbarLeft.Controls.Add(btnFlechaVerde);
        toolbarLeft.Controls.Add(btnFlechaRoja);
        toolbarLeft.Controls.Add(btnDaily);
        toolbarLeftRow2.Controls.Add(btnExpEn3);
        toolbarLeftRow2.Controls.Add(btnCtHora);
        toolbarLeftRow2.Controls.Add(btnCt15Min);
        toolbarLeftRow2.Controls.Add(btnSalBbVol);
        toolbarLeftRow2.Controls.Add(btnEntBbVol);
        StkCallButton = btnStkCall; StkPutButton = btnStkPut; ResetStkButton = btnResetStk;
        if (stkControlsInToolbar)
        {
            toolbarLeftRow2.Controls.Add(btnStkCall);
            toolbarLeftRow2.Controls.Add(btnStkPut);
        }
        // Tighter spacing (1px instead of the default 3px per side) so all six, Stk Put included, fit.
        foreach (Control c in toolbarLeftRow2.Controls) c.Margin = new Padding(1, 3, 1, 3);
        toolbarLeft.Controls.Add(chkDayDividers);
        toolbarLeft.Controls.Add(AthCheckBox);
        // "BB edges" (it still toggles panel 2's white band-edge markers): in the first row of the left toolbar, right next to the ATH checkbox.
        toolbarLeft.Controls.Add(chkBollingerEdges);

        // 1-minute note clock (9:30-11:00 ET, see OneMinuteTick); the on/off checkbox and the delete button live in the Settings tab.
        var oneMinTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        oneMinTimer.Tick += (s, e) => { OneMinuteTick(); TrendDayTick(); };
        oneMinTimer.Start();
        Disposed += (s, e) => { oneMinTimer.Stop(); oneMinTimer.Dispose(); };


        // Panel 2 group, per explicit request/order: H-Line, T-Line, Text, Arrow, BB edges, AWS, Telegram.
        toolbarRight.Controls.Add(HLineButton);
        toolbarRight.Controls.Add(btnTLine);
        toolbarRight.Controls.Add(btnPLine);
        toolbarRight.Controls.Add(TextButton);
        toolbarRight.Controls.Add(ArrowButton);
        toolbarRight.Controls.Add(btnDzSz);
        toolbarRight.Controls.Add(btnAskBid);
        // The 7th button did not fit in this half-width column (it was clipped after DZ/SZ): 1px margins and narrower buttons give the same total
        // width the six had before.
        foreach (Control c in toolbarRight.Controls) c.Margin = new Padding(1, 3, 1, 3);
        foreach (var narrow in new Control[] { HLineButton, btnTLine, btnPLine, TextButton, ArrowButton }) narrow.Width = 54;
        btnAskBid.Width = 52;
        toolbarRightRow2.Controls.Add(lblPollingInterval);
        toolbarRightRow2.Controls.Add(numPollingInterval);
        toolbarRightRow2.Controls.Add(btnBbVolArrow);
        toolbarRightRow2.Controls.Add(btnEntBbArrow);

        // The two labeled-arrow buttons sit in row 2 as a pair centered right under the "Arrow" button of row 1. Both rows start at the same x (same
        // column and padding), so the pair's left edge = Arrow's center minus half the pair's width; it is applied as the first button's left margin
        // (the flow places it after the Poll(s) controls) and recomputed on every layout, only when the value changes.
        void CenterArrowPairUnderArrow()
        {
            var pairWidth = btnBbVolArrow.Width + btnBbVolArrow.Margin.Right + btnEntBbArrow.Margin.Left + btnEntBbArrow.Width;
            var wantedLeft = ArrowButton.Left + ArrowButton.Width / 2 - pairWidth / 2;
            var previousRight = numPollingInterval.Right + numPollingInterval.Margin.Right;
            var margin = Math.Max(3, wantedLeft - previousRight);
            if (btnBbVolArrow.Margin.Left != margin) btnBbVolArrow.Margin = new Padding(margin, 3, 3, 3);
        }
        toolbarRightRow2.Layout += (s, e) => CenterArrowPairUnderArrow();
        toolbarRight.Layout += (s, e) => CenterArrowPairUnderArrow();
        if (stkControlsInToolbar)
        {
            toolbarRightRow2.Controls.Add(btnResetStk);
            toolbarRightRow2.Controls.Add(_txtDeltaSpot);
        }

        // Wraps the toolbar row + its Text-tool note box together so their relative order (toolbar
        // ChartTextTextBox does NOT live here — it already has its own home further down
        // (optionsGridHost.Controls.Add(ChartTextTextBox), unchanged, Dock=Bottom/Height=80 next to
        // the options grid). A control can only have one parent, so an earlier version of this
        // method that also added it here silently lost that fight to the later re-add — but left
        // its Dock mutated to Fill in the process, which is what actually shipped: a real bug
        // (broke the options-grid area's own layout). Fixed by leaving ChartTextTextBox alone here
        // entirely.
        var topStrip = new Panel { Dock = DockStyle.Top, Height = toolbar.Height };
        topStrip.Controls.Add(toolbar);

        // Small event log below the charts — logs Cross-SMA cruce/rebote detections (so the
        // Telegram-push feature can be sanity-checked without digging through Telegram itself).
        // Temporary/diagnostic for now.
        _crossLog = new RichTextBox
        {
            Dock       = DockStyle.Fill,
            Multiline  = true,
            ReadOnly   = true,
            ScrollBars = RichTextBoxScrollBars.Vertical,
            Font       = new Font("Consolas", 8.5F),
            BackColor  = Color.Black,
            ForeColor  = Color.LightGreen
        };

        // "PM" (Punto Medio) size coordination: each panel only knows its OWN SMA20 slope — whether
        // the 1h and 15m RTH panels currently agree (both bullish or both bearish) is a cross-panel
        // decision that has to live here. Track the latest direction from each and redraw BOTH with
        // a shared "large" flag once both are known — bigger text when they agree, normal otherwise.
        if (hourlyPanel != null && rthPanel != null)
        {
            bool? hourlyPmBullish = null;
            bool? rthPmBullish = null;

            void RedrawPuntoMedio()
            {
                if (hourlyPmBullish == null || rthPmBullish == null) return;
                var large = hourlyPmBullish == rthPmBullish;
                _ = hourlyPanel.MarkPuntoMedioAsync(hourlyPmBullish.Value, large);
                _ = rthPanel.MarkPuntoMedioAsync(rthPmBullish.Value, large);
            }

            hourlyPanel.OnPuntoMedioLevelEvent += bullish => { hourlyPmBullish = bullish; RedrawPuntoMedio(); };
            rthPanel.OnPuntoMedioLevelEvent += bullish => { rthPmBullish = bullish; RedrawPuntoMedio(); };

            // Backtesting aid: log the exact moment PM AND BB both agree in color (verde/rojo)
            // across the 1h and 15m RTH panels — i.e. both panels' SMA20 tilting the same direction
            // AND both panels' Bollinger Bands currently widening in that same direction. Logged
            // once per alignment episode (only on the false→true transition), not every tick while
            // it holds, so it doesn't spam the log.
            // DISABLED (the "PM + BB alineados en ..." log line is not wanted any more): the alignment check below only wrote that
            // log line. The PM / BB labels on the charts and RedrawPuntoMedio above are untouched. Uncomment the whole block to bring it back.
            // bool? hourlyBbBullish = null; // null = BB not currently shown on that panel
            // bool? rthBbBullish = null;
            // var pmBbAligned = false;

            // void CheckPmBbAlignment()
            // {
            // var aligned = hourlyPmBullish != null && hourlyPmBullish == rthPmBullish
            // && hourlyBbBullish != null && hourlyBbBullish == rthBbBullish
            // && hourlyPmBullish == hourlyBbBullish;

            // if (aligned && !pmBbAligned)
            // {
            // var direction = hourlyPmBullish!.Value ? "Alza (verde)" : "Baja (rojo)";
            // AppendLog($"{DateTime.Now:HH:mm:ss}  PM + BB alineados en {direction} (1h y 15m RTH){Environment.NewLine}");
            // }
            // pmBbAligned = aligned;
            // }

            // hourlyPanel.OnPuntoMedioLevelEvent += _ => CheckPmBbAlignment();
            // rthPanel.OnPuntoMedioLevelEvent += _ => CheckPmBbAlignment();
            // hourlyPanel.OnBollingerWideningLevelEvent += (show, bullish) => { hourlyBbBullish = show ? bullish : null; CheckPmBbAlignment(); };
            // rthPanel.OnBollingerWideningLevelEvent += (show, bullish) => { rthBbBullish = show ? bullish : null; CheckPmBbAlignment(); };
        }

        // Continuous RTH Piso/Techo invalidation, per explicit request: only panel 2's (Fifteen_RTH)
        // own RTH price action may invalidate a level all through the session (previously only the
        // 9:30 open snapshot did) — never panel 3's (RTH+Overnight includes overnight/extended-
        // hours moves that have nothing to do with the regular session, and lives on MultiChartForm).
        // rthPanel.OnLiveTick fires for every raw tick regardless of session, so it's filtered to RTH
        // hours here before being routed into hourlyPanel's own instance — the SMA these levels are
        // about is always panel 1's own 1h SMA, so the check must run THERE, not on rthPanel's own
        // (15m) candles.
        if (hourlyPanel != null && rthPanel != null)
        {
            rthPanel.OnLiveTick += (eastern, price) =>
            {
                if (eastern.TimeOfDay < new TimeSpan(9, 30, 0) || eastern.TimeOfDay > new TimeSpan(16, 0, 0)) return;
                hourlyPanel.ValidatePisoTechoAgainstLivePrice(price, rthPrice: true);
            };
        }
        if (rthPanel != null)
        {
            rthPanel.OnVolatilityOpeningEvent += message =>
            {
                if (IsDisposed) return;
                BeginInvoke(() => AppendLog($"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}"));
            };

            // "Ya abiertas al armar" — informational heads-up, log-only, doesn't wait for the
            // spot to actually touch a band (see ChartPanel.OnVolatilityAlreadyOpenEvent).
            rthPanel.OnVolatilityAlreadyOpenEvent += message =>
            {
                if (IsDisposed) return;
                BeginInvoke(() => AppendLog($"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}"));
            };
        }

        // "Expuesto en 3 charts" — premarket-only: on every premarket tick (fired from the 1h
        // panel, see ChartPanel.OnPreMarketPriceUpdated), check whether that price broke the SAME
        // side (upper or lower) of the Bollinger(20,2) band on Daily, 1h AND 15m RTH all at once
        // (the "3 charts" here are Daily/1h/15m RTH — not the 3 live panels; panel 3 is unrelated).
        // Shown as a yellow banner at the top of the 15m RTH panel — hidden again the moment any
        // one of the 3 stops agreeing (re-evaluated fresh on every tick, nothing latched).
        if (hourlyPanel != null && rthPanel != null)
        {
            hourlyPanel.OnPreMarketPriceUpdated += price =>
            {
                if (IsDisposed || !IsHandleCreated) return;
                var dailyDir  = ChartPanel.GetDailyBollingerDirection(_symbol, price);
                var hourlyDir = hourlyPanel.GetBollingerDirection(price);
                var rthDir    = rthPanel.GetBollingerDirection(price);

                var exposed = dailyDir != BollingerDirection.None && dailyDir == hourlyDir && dailyDir == rthDir;
                // This event is raised on the streamer's background thread, and Show/HideExposureBannerAsync
                // touch WebView2.CoreWebView2 — which only works on the UI thread. Called directly from here
                // the property threw inside the (discarded) async Task, so the banner silently never appeared
                // even with all 3 charts exposed. Marshaled like every other premarket JS call in ChartPanel.
                BeginInvoke(() => { _ = exposed ? rthPanel.ShowExposureBannerAsync("Expuesto en 3 charts") : rthPanel.HideExposureBannerAsync(); });
            };
        }

        // Blue "current price" line on any open "Daily" window(s) — today's live spot, whether
        // premarket or RTH, per explicit request. hourlyPanel's OnLiveTick fires for every raw
        // 1-minute tick regardless of session.
        if (hourlyPanel != null)
        {
            hourlyPanel.OnLiveTick += (eastern, price) =>
            {
                // BeginInvoke — this fires from Streamer_OnNewCandle's background (WebSocket)
                // thread, and UpdateLivePrice touches CoreWebView2 (same threading bug class as
                // AutoZonePush, already fixed elsewhere in this app).
                if (IsDisposed) return;
                BeginInvoke(() =>
                {
                    foreach (var dailyForm in _openDailyCharts.ToList())
                        _ = dailyForm.UpdateLivePrice(price);
                });
            };
        }

        // Live options grid — same 7 fields as Form1's dgvQuotes but ONE column set shared by
        // both Calls and Puts (one row per option) instead of a call-side/put-side pair, and
        // Bid/Ask/Sprd/Conts/Level moved to the right of Strike with Range pushed to the end
        // (Form1's own grid keeps Range/Sprd/Bid/Ask BEFORE the Strike button — different order,
        // per explicit request for this one).
        // Columns + per-cell styling + Strike-button painting — identical setup for both the
        // "today" and "next" expiration grids (Fase 2 of the tabbed options-grid feature), so this
        // is factored into one local function instead of duplicated verbatim.
        void WireOptionsGrid(DataGridView grid)
        {
            grid.Columns.AddRange(
                new DataGridViewButtonColumn { Name = "colStrikeLive", HeaderText = "Strike", Width = 46, FlatStyle = FlatStyle.Standard, UseColumnTextForButtonValue = false },
                new DataGridViewTextBoxColumn { Name = "colBidLive",   HeaderText = "Bid",   Width = 38, ReadOnly = true },
                new DataGridViewTextBoxColumn { Name = "colAskLive",   HeaderText = "Ask",   Width = 38, ReadOnly = true },
                new DataGridViewTextBoxColumn { Name = "colSprdLive",  HeaderText = "Sprd",  Width = 34, ReadOnly = true },
                new DataGridViewTextBoxColumn { Name = "colContsLive", HeaderText = "Conts", Width = 40, ReadOnly = true },
                new DataGridViewTextBoxColumn { Name = "colLevelLive", HeaderText = "Level", Width = 38, ReadOnly = true },
                new DataGridViewTextBoxColumn { Name = "colRangeLive", HeaderText = "Range", Width = 70, ReadOnly = true });
            foreach (DataGridViewColumn col in grid.Columns)
                col.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;

            // Same per-cell styling as Form1's own dgvQuotes (DgvQuotes_CellFormatting): Sprd bold
            // red, Ask bold dark green, Bid background green when that row's Sprd <= 2.
            DataGridViewCellFormattingEventHandler formatCell = (s, e) =>
            {
                if (e.RowIndex < 0) return;
                var row = grid.Rows[e.RowIndex];
                if (row.Tag as string == "SEPARATOR")
                {
                    // the thin Calls/Puts divider: one light-gray band across every cell (Bid / Range would otherwise repaint it white)
                    e.CellStyle.BackColor = Color.LightGray;
                    e.CellStyle.SelectionBackColor = Color.LightGray;
                    return;
                }
                var strikeCol = grid.Columns["colStrikeLive"]!.Index;
                var sprdCol  = grid.Columns["colSprdLive"]!.Index;
                var bidCol   = grid.Columns["colBidLive"]!.Index;
                var askCol   = grid.Columns["colAskLive"]!.Index;
                var rangeCol = grid.Columns["colRangeLive"]!.Index;

                // Practice in progress (Hoy grid): the Ask of the practice's row is orange — the strike being simulated.
                if (e.ColumnIndex == askCol && grid == _dgvOptions && row.Tag is string practiceType &&
                    decimal.TryParse(row.Cells["colStrikeLive"].Value?.ToString(), out var practiceStrike) && IsPracticeRow(practiceType, practiceStrike))
                {
                    e.CellStyle.BackColor = Color.Orange;
                    e.CellStyle.SelectionBackColor = Color.Orange;
                    e.CellStyle.ForeColor = Color.Black;
                    e.CellStyle.SelectionForeColor = Color.Black;
                    e.CellStyle.Font = new Font(grid.Font, FontStyle.Bold);
                    return;
                }

                // Per explicit request: a strike opened from THIS grid stays highlighted for the
                // rest of the session — gray while OTM, light green while ITM — on every cell
                // except Strike itself (which keeps its normal Call/Put color, per explicit
                // request). Takes priority over the Bid/Range rules below, which would otherwise
                // fight this override on every repaint. InTheMoney is stashed on the Strike cell's
                // Tag at population time (PopulateSingleSideOptionsGrid) — read fresh from THAT
                // cell (not e.Value) since it isn't tied to whichever column is currently painting.
                if (e.ColumnIndex != strikeCol && row.Tag is string rowType &&
                    decimal.TryParse(row.Cells["colStrikeLive"].Value?.ToString(), out var rowStrike) &&
                    ((grid == _dgvOptions ? _todayExpiration : _nextExpiration) is { } gridExpiration
                         && _form1.IsChartsTabStrikeHighlighted(rowType, rowStrike, gridExpiration)
                     || (grid == _dgvOptions ? _firstItmToday : _firstItmNext).Contains((rowType.ToUpperInvariant(), rowStrike))))
                {
                    var inTheMoney = row.Cells["colStrikeLive"].Tag is true;
                    e.CellStyle.BackColor = inTheMoney ? Color.LightGreen : Color.LightGray;
                    return;
                }

                if (e.ColumnIndex == sprdCol)
                {
                    e.CellStyle.ForeColor = Color.Red;
                    // Per explicit request: a wide spread (>= 5) stands out with a slightly bigger
                    // font on top of the usual bold — the Strike button stays enabled either way,
                    // this is purely a visual flag to catch the eye.
                    var wideSpread = decimal.TryParse(e.Value?.ToString(), out var sprdVal) && sprdVal >= 5;
                    e.CellStyle.Font = new Font(grid.Font.FontFamily, wideSpread ? grid.Font.Size + 2 : grid.Font.Size, FontStyle.Bold);
                    // Value above 5 (a real spread above $0.05, see FormatSprd) → light-red background too.
                    if (sprdVal > 5m) e.CellStyle.BackColor = Color.FromArgb(255, 200, 200);
                }
                else if (e.ColumnIndex == askCol)
                {
                    e.CellStyle.ForeColor = Color.DarkGreen;
                    e.CellStyle.Font = new Font(grid.Font, FontStyle.Bold);
                }
                else if (e.ColumnIndex == bidCol)
                {
                    e.CellStyle.BackColor = decimal.TryParse(row.Cells["colSprdLive"].Value?.ToString(), out var sprd) && sprd <= 2
                        ? Color.LightGreen
                        : grid.DefaultCellStyle.BackColor;
                }
                else if (e.ColumnIndex == rangeCol)
                {
                    // Same rule as Form1's dgvQuotes colRange (DgvQuotes_CellFormatting): green when
                    // this row's own Ask actually falls within "Low - High".
                    var rangeText = row.Cells["colRangeLive"].Value?.ToString();
                    var parts = rangeText?.Split(" - ", StringSplitOptions.TrimEntries);
                    var inRange = parts?.Length == 2
                        && decimal.TryParse(parts[0], out var low) && decimal.TryParse(parts[1], out var high)
                        && decimal.TryParse(row.Cells["colAskLive"].Value?.ToString(), out var ask)
                        && ask >= low && ask <= high;
                    e.CellStyle.BackColor = inRange ? Color.LightGreen : grid.DefaultCellStyle.BackColor;
                }
            };
            grid.CellFormatting += formatCell;
            _optionsFormatters[grid] = formatCell; // the 1-minute note's HTML tables read the very same styling (BuildOptionsHtml)

            // Strike button: dark green for Call rows, red for Put rows, light gray when blocked —
            // identical to DgvQuotes_CellPainting's colStrikePrice button on Form1's own grid (same
            // IsRowTradeBlocked rule: bid == 0, OR 0 contracts — spread check removed per explicit request).
            grid.CellPainting += (s, e) =>
            {
                if (e.RowIndex < 0 || e.ColumnIndex != grid.Columns["colStrikeLive"]!.Index) return;

                var val     = e.Value?.ToString();
                var row     = grid.Rows[e.RowIndex];
                var rowType = row.Tag?.ToString();
                e.PaintBackground(e.ClipBounds, true);
                if (string.IsNullOrEmpty(val)) { e.Handled = true; return; }

                var disabled =
                    !decimal.TryParse(row.Cells["colBidLive"].Value?.ToString(), out var bid) || bid == 0m
                    || !int.TryParse(row.Cells["colContsLive"].Value?.ToString(), out var conts) || conts == 0
                    || Form1.ChainStale; // frozen chain (see Form1.ObserveChainFreshness)

                var btnColor  = disabled ? Color.LightGray : (rowType == "PUT" ? Color.Red : Color.DarkGreen);
                var textColor = disabled ? Color.Gray : Color.White;
                var btnRect   = Rectangle.Inflate(e.CellBounds, -3, -3);
                using var fillBrush = new SolidBrush(btnColor);
                using var borderPen = new Pen(ControlPaint.Dark(btnColor, 0.2f));
                using var textFont  = new Font(grid.Font, FontStyle.Bold);
                e.Graphics!.FillRectangle(fillBrush, btnRect);
                e.Graphics.DrawRectangle(borderPen, btnRect);
                TextRenderer.DrawText(e.Graphics, val, textFont, btnRect, textColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
                e.Handled = true;
            };
        }
        WireOptionsGrid(_dgvOptions);
        WireOptionsGrid(_dgvOptionsNext);

        // Tab control hosting the "today" and "next" expiration grids (Fase 2 of the tabbed
        // options-grid feature) — the "Next" tab is only added while Form1.IsNextExpDateVisible is
        // true (mirrors chkHideNextExpDate on Form1), toggled in RefreshOptionsGrid below. Owner-
        // drawn so the selected tab's header can be bolded/highlighted, per explicit request.
        var tabToday = new TabPage("Hoy") { Padding = new Padding(2) };
        tabToday.Controls.Add(_dgvOptions);
        var tabNext = new TabPage("Próxima") { Padding = new Padding(2) };
        tabNext.Controls.Add(_dgvOptionsNext);
        var tabOptions = new TabControl { Dock = DockStyle.Fill, DrawMode = TabDrawMode.OwnerDrawFixed };
        _tabOptions = tabOptions;
        tabOptions.TabPages.Add(tabToday);
        tabOptions.DrawItem += (s, e) =>
        {
            var page = tabOptions.TabPages[e.Index];
            var selected = e.Index == tabOptions.SelectedIndex;
            using var backBrush = new SolidBrush(selected ? Color.FromArgb(230, 244, 255) : tabOptions.BackColor);
            e.Graphics.FillRectangle(backBrush, e.Bounds);
            using var font = new Font(tabOptions.Font, selected ? FontStyle.Bold : FontStyle.Regular);
            TextRenderer.DrawText(e.Graphics, page.Text, font, e.Bounds, selected ? Color.FromArgb(0, 90, 180) : Color.Black,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        };

        // No top/bottom padding, per explicit request — reach all the way up to the tab strip and
        // down to the trades grid, with no gap on either side.
        var optionsGridHost = new Panel { Dock = DockStyle.Right, Width = 345, Padding = new Padding(6, 0, 6, 0) };

        // ExpDate above the grid — same resolved value (handles "0DTE"/weekday shorthand etc.) as
        // everywhere else this ticker's expiration is shown.
        var lblExpDate = new Label
        {
            Dock      = DockStyle.Top,
            Height    = 20,
            TextAlign = ContentAlignment.MiddleCenter,
            Font      = new Font("Segoe UI", 9F, FontStyle.Bold),
            ForeColor = Color.DarkGoldenrod
        };
        // Next expiration date — same ResolveNext used by Form1's own "next" chain grid
        // (grpOptionsChainNext), just surfaced here as a label too (Fase 1 of the tabbed
        // options-grid feature — the grid itself follows in a later phase).
        var lblExpDateNext = new Label
        {
            Dock      = DockStyle.Top,
            Height    = 20,
            TextAlign = ContentAlignment.MiddleCenter,
            Font      = new Font("Segoe UI", 9F, FontStyle.Regular),
            ForeColor = Color.Gray
        };
        // Grid fills the rest of this column — the Text-tool note box (ChartTextTextBox) moved out
        // of here entirely, per explicit request: it now sits next to the crossLog, below the
        // trades grid (see bottomSection further down), not stacked inside the options column.
        // "+1C" / "+1P" — on the row under "Next: ...", at its right: every click ADDS one more ITM strike of that side (nearest to the spot first;
        // Form1.ItmStrikes) to the Hoy / Próxima grids with the ITM highlight, recomputed every refresh. "Reset", under them, removes all the added ones.
        var btnFirstItmCall = new Button { Text = "+1C", Dock = DockStyle.Right, Width = 40, Margin = Padding.Empty };
        var btnFirstItmPut  = new Button { Text = "+1P", Dock = DockStyle.Right, Width = 40, Margin = Padding.Empty };
        Form1.StyleFirstItmToggle(btnFirstItmCall, isCall: true, armed: false);
        Form1.StyleFirstItmToggle(btnFirstItmPut, isCall: false, armed: false);
        // Own row under "Next: ...", with 8 px of top padding: the Connect/Disconnect and Start/Stop Polling buttons
        // float over this column's top-right corner (see Form1.SetupChartsTab) and reach ~55 px down.
        var buttonsRow = new Panel { Dock = DockStyle.Top, Height = 36, Padding = new Padding(0, 8, 0, 4) }; // buttons come out 24 px tall
        // Right-docked controls stack from the last one added: Put is the rightmost, then the gap, then Call.
        buttonsRow.Controls.Add(btnFirstItmCall);
        buttonsRow.Controls.Add(new Panel { Dock = DockStyle.Right, Width = 14 }); // gap between the two buttons
        buttonsRow.Controls.Add(btnFirstItmPut);

        // "1 Min Chart": opens the 1-minute candles window of the candle now forming (another way in besides the
        // double click on a candle, which also works for candles already formed). Left side of the same row.
        var btnOneMinChart = new Button { Text = "1 Min Chart", Dock = DockStyle.Left, Width = 100 };
        btnOneMinChart.Click += (s, e) => { _ = _rthPanel?.RequestLastCandleDetailAsync(); };
        // "Fetch Quotes": a fresh chain request right now, next to "1 Min Chart" (the polling cadence can leave the
        // grid a few seconds old when entering a trade). Fills the grid, the CSV and the polling-time label.
        var btnFetchNow = new Button { Text = "Fetch Quotes", Dock = DockStyle.Left, Width = 100 };
        btnFetchNow.Click += async (s, e) =>
        {
            btnFetchNow.Enabled = false;
            try { await _form1.FetchQuotesNowAsync(); }
            catch { /* the cycle reports its own errors */ }
            finally { if (!btnFetchNow.IsDisposed) btnFetchNow.Enabled = true; }
        };
        buttonsRow.Controls.Add(btnFetchNow);
        buttonsRow.Controls.Add(new Panel { Dock = DockStyle.Left, Width = 8 }); // gap after "1 Min Chart"
        buttonsRow.Controls.Add(btnOneMinChart); // left-docked controls stack from the last one added: "1 Min Chart" is the leftmost

        // "Reset" under the +1C / +1P pair (as wide as both): removes every ITM strike they added, on both sides.
        var btnResetItm = new Button { Text = "Reset", Dock = DockStyle.Right, Width = 94, Margin = Padding.Empty };
        var resetItmRow = new Panel { Dock = DockStyle.Top, Height = 32, Padding = new Padding(0, 0, 0, 4) };
        resetItmRow.Controls.Add(btnResetItm);
        // The time of the last option-chain fetch, under "Fetch Quotes" (Form1 writes it, red while the chain is frozen).
        resetItmRow.Controls.Add(PollingTimeLabel);
        // Under "1 Min Chart" (same width + its gap, so the time starts under "Fetch Quotes"): the ToS screenshot window with today's candles live.
        var btnTosImage = new Button { Text = "ToS Imagen", Dock = DockStyle.Left, Width = 100 };
        btnTosImage.Click += (s, e) => ShowTosImage();
        resetItmRow.Controls.Add(new Panel { Dock = DockStyle.Left, Width = 8 });
        resetItmRow.Controls.Add(btnTosImage); // left-docked controls stack from the last one added: the button is the leftmost
        PollingTimeLabel.BringToFront(); // Dock=Fill goes last: it takes what the other two leave
        lblExpDateNext.Dock = DockStyle.Top;

        optionsGridHost.Controls.Add(tabOptions);
        optionsGridHost.Controls.Add(resetItmRow); // added before buttonsRow: top-docked controls stack upwards, so it sits right under it
        optionsGridHost.Controls.Add(buttonsRow);
        optionsGridHost.Controls.Add(lblExpDateNext);
        optionsGridHost.Controls.Add(lblExpDate);

        void RefreshOptionsGrid()
        {
            var snapshot = _form1.GetQuoteSnapshot(_symbol);
            if (snapshot == null) return;
            if (_dgvOptions.IsDisposed) return;
            // Same race RefreshTradesGrid had (see its own comment): wired to the whole control's
            // HandleCreated, not _dgvOptions's own — on first connect that can fire before
            // _dgvOptions's handle exists yet, silently skipping this refresh (BeginInvoke needs a
            // handle) with nothing ever retrying it. Data already sitting in the Options Quotes tab
            // (GetQuoteSnapshot) would then never show up here until the next live poll tick — per
            // explicit request, force the handle into existence instead of bailing.
            if (!_dgvOptions.IsHandleCreated) _ = _dgvOptions.Handle;
            if (!lblExpDate.IsDisposed)
                lblExpDate.Text = $"ExpDate: {ExpirationDateResolver.Resolve(snapshot.Value.Ticker.ExpDate):yyyy-MM-dd}";
            if (!lblExpDateNext.IsDisposed)
                lblExpDateNext.Text = $"Next: {ExpirationDateResolver.ResolveNext(snapshot.Value.Ticker.ExpDate):yyyy-MM-dd}";

            _ = UpdateTriggerStkLabelsAsync(snapshot.Value.OtmCalls, snapshot.Value.OtmPuts, rthPanel);
            _ = UpdateStkMinMaxAsync(snapshot.Value.OtmCalls, snapshot.Value.OtmPuts, rthPanel);

            var snapshotNext = _form1.GetQuoteSnapshotNext(_symbol);

            // Everything below is queued as ONE BeginInvoke off _dgvOptions (whose handle is
            // guaranteed created — it's part of tabToday, added to tabOptions at construction time)
            // instead of separate BeginInvoke calls per control. Doing the "Próxima" tab add/remove
            // and its grid populate in the SAME queued callback matters: TabPages.Add(tabNext)
            // creates _dgvOptionsNext's handle synchronously (its parent, tabOptions, already has
            // one), so the populate right after it can run immediately — no handle-created race
            // where the populate call gets silently skipped because tabNext hadn't been added yet
            // (which is what made the "Próxima" tab render its headers but never any rows/data).
            _dgvOptions.BeginInvoke(() =>
            {
                _firstItmToday = FirstItmStrikes(snapshot.Value.AllQuotes, snapshot.Value.OtmCalls, snapshot.Value.OtmPuts, snapshot.Value.Ticker);
                _todayExpiration = snapshot.Value.AllQuotes.Count > 0 ? snapshot.Value.AllQuotes[0].ExpirationDate : null;
                var shownToday = _todayExpiration is { } todayExp
                    ? new HashSet<(string Type, decimal Strike)>(_form1.GetChartsTabHighlightedStrikes(todayExp))
                    : new HashSet<(string Type, decimal Strike)>();
                shownToday.UnionWith(_firstItmToday);
                // The clicked strike of an open practice stays in the grid (and highlighted) however the ATM moves, until the practice closes.
                if (_practice is { } openPractice) shownToday.Add((openPractice.Type, openPractice.Strike));
                Form1.PopulateSingleSideOptionsGrid(
                    _dgvOptions, snapshot.Value.AllQuotes, snapshot.Value.OtmCalls, snapshot.Value.OtmPuts, snapshot.Value.Ticker,
                    shownToday);
                // the label says when the request of this very data left; not restamped by a redraw, when another one may be in flight
                if ((_newPollData || _gridPollTime == null) && PollingTimeLabel.Text is { Length: > 0 } polled && !polled.StartsWith("SIN", StringComparison.Ordinal))
                {
                    _gridPollTime = polled;
                    _newPollData = false;
                }
                UpdatePracticeStats(); // the practice's C_Bid / PnL% / Min / Max follow this refresh

                // "Próxima" tab: only present while Form1 itself shows the next-expiration chain
                // (mirrors chkHideNextExpDate) — added/removed here instead of once at startup so
                // toggling that checkbox on Form1 while the Live Chart is already open still takes
                // effect on the very next poll cycle.
                var shouldShowNext = _form1.IsNextExpDateVisible;
                var hasNextTab = tabOptions.TabPages.Contains(tabNext);
                if (shouldShowNext && !hasNextTab) tabOptions.TabPages.Add(tabNext);
                else if (!shouldShowNext && hasNextTab) tabOptions.TabPages.Remove(tabNext);

                if (shouldShowNext && snapshotNext != null)
                {
                    _firstItmNext = FirstItmStrikes(snapshotNext.Value.AllQuotes, snapshotNext.Value.OtmCalls, snapshotNext.Value.OtmPuts, snapshotNext.Value.Ticker);
                    _nextExpiration = snapshotNext.Value.AllQuotes.Count > 0 ? snapshotNext.Value.AllQuotes[0].ExpirationDate : null;
                    var shownNext = _nextExpiration is { } nextExp
                        ? new HashSet<(string Type, decimal Strike)>(_form1.GetChartsTabHighlightedStrikes(nextExp))
                        : new HashSet<(string Type, decimal Strike)>();
                    shownNext.UnionWith(_firstItmNext);
                    Form1.PopulateSingleSideOptionsGrid(
                        _dgvOptionsNext, snapshotNext.Value.AllQuotes, snapshotNext.Value.OtmCalls, snapshotNext.Value.OtmPuts, snapshotNext.Value.Ticker,
                        shownNext);
                }
            });
        }

        btnFirstItmCall.Click += (s, e) =>
        {
            _itmCallCount++; // one more ITM Call (the next one away from the spot)
            Form1.StyleFirstItmToggle(btnFirstItmCall, isCall: true, armed: true);
            RefreshOptionsGrid();
        };
        btnFirstItmPut.Click += (s, e) =>
        {
            _itmPutCount++; // one more ITM Put
            Form1.StyleFirstItmToggle(btnFirstItmPut, isCall: false, armed: true);
            RefreshOptionsGrid();
        };
        btnResetItm.Click += (s, e) =>
        {
            _itmCallCount = 0;
            _itmPutCount = 0;
            Form1.StyleFirstItmToggle(btnFirstItmCall, isCall: true, armed: false);
            Form1.StyleFirstItmToggle(btnFirstItmPut, isCall: false, armed: false);
            RefreshOptionsGrid();
        };

        // Strike click: forwards into Form1's own click handler — opens a trade using whatever
        // radio mode (No Trade / No Trade-Target / Trade / Trade-Target) is currently selected on
        // Form1, identical behavior to clicking Strike there directly. Reads the AWS-enabled flag
        // straight from the persisted per-ticker store instead of a live "AWS" checkbox — that
        // checkbox lives on panel 3's own toolbar (MultiChartForm), which doesn't exist when this
        // control is embedded standalone on Form1's Charts tab; the checkbox is only ever a live
        // view over this same store (see MultiChartForm's chkAws.CheckedChanged), so reading the
        // store directly is equivalent whether or not that checkbox happens to exist.
        // Demo / simulated trades first make sure the grid holds fresh quotes (EnsureFreshQuotesAsync: a request now, or wait for the one in
        // flight); the grid is rebuilt by that, so the row is looked up again by type + strike inside Form1. Real trades open at once as before.
        // _tradeOpening blocks a second click while the first one is waiting.
        _dgvOptions.CellClick += async (s, e) =>
        {
            if (e.RowIndex < 0 || e.ColumnIndex != _dgvOptions.Columns["colStrikeLive"]!.Index) return;
            var row = _dgvOptions.Rows[e.RowIndex];
            var rowType = row.Tag?.ToString();
            var strikeText = row.Cells["colStrikeLive"].Value?.ToString();
            if (string.IsNullOrEmpty(rowType) || string.IsNullOrEmpty(strikeText) || _tradeOpening) return;
            _tradeOpening = true;
            try
            {
                if (!_useRealTrade) { try { await _form1.EnsureFreshQuotesAsync(); } catch { /* go on with the last data */ } }
                if (IsDisposed) return;
                _form1.TriggerQuoteStrikeClick(_symbol, rowType, strikeText, Form1.IsAwsEnabledFor(_symbol), _useRealTrade, _useSimulation);
            }
            finally { _tradeOpening = false; }
        };

        // Ask / Bid clicks of the Hoy grid: the practice (see HandlePracticeClickAsync). Próxima does not take part.
        _dgvOptions.CellClick += (s, e) => OnPracticeCellClick(e.RowIndex, e.ColumnIndex);
        // A click on the Range cell of a row: the Ask/Bid graph of that row's side for the 15m candle forming now, with the strikes from the clicked one
        // down to the first one before the ATM (the same window as the "Ask/Bid" button).
        _dgvOptions.CellClick += (s, e) =>
        {
            if (e.RowIndex < 0 || e.ColumnIndex != _dgvOptions.Columns["colRangeLive"]!.Index) return;
            try
            {
                var row = _dgvOptions.Rows[e.RowIndex];
                if (row.Tag is not string rowType || (rowType != "CALL" && rowType != "PUT")
                    || !decimal.TryParse(row.Cells["colStrikeLive"].Value?.ToString(), out var clicked)) return;
                var chain = _form1.GetQuoteSnapshot(_symbol)?.AllQuotes;
                if (chain == null || chain.Count == 0) return;
                var side = rowType == "CALL" ? OptionsTrader.Domain.Enums.OptionType.Call : OptionsTrader.Domain.Enums.OptionType.Put;
                var strikes = Form1.RangeStrikes(chain.Where(q => q.OptionType == side).Select(q => q.StrikePrice), _lastLiveSpotPrice ?? chain[0].SpotPrice, rowType == "CALL", clicked);
                StrikeGraphs().Open(CandleAggregation.FifteenMinRthBucketStartUtc(DateTime.UtcNow), rowType == "CALL", askAndBid: true, spanMinutes: 15, explicitStrikes: strikes);
            }
            catch { /* display only */ }
        };
        // Hovering the orange Ask of the active practice shows its tooltip (entry Bid/Ask, C_Bid, PnL%, Min/Max).
        // Driven by a hit test on the mouse position (mouse move, grid refresh, the Ask click itself) — NOT by CellMouseEnter / CellMouseLeave:
        // the grid is cleared and rebuilt on every refresh, so those events are lost / fire at the wrong time.
        _dgvOptions.MouseMove += (s, e) => { if (_practice != null) ReevaluatePracticeTip(refreshContent: false); };
        _dgvOptions.MouseLeave += (s, e) => HidePracticeTip();

        // "Próxima" tab strike clicks — same idea as _dgvOptions.CellClick above, but forwards into
        // Form1.TriggerQuoteStrikeClickNext, which opens the trade with the NEXT expiration date
        // (tomorrow, for a daily ExpDate code) instead of the ticker's default resolved date.
        _dgvOptionsNext.CellClick += async (s, e) =>
        {
            if (e.RowIndex < 0 || e.ColumnIndex != _dgvOptionsNext.Columns["colStrikeLive"]!.Index) return;
            var row = _dgvOptionsNext.Rows[e.RowIndex];
            var rowType = row.Tag?.ToString();
            var strikeText = row.Cells["colStrikeLive"].Value?.ToString();
            if (string.IsNullOrEmpty(rowType) || string.IsNullOrEmpty(strikeText) || _tradeOpening) return;
            _tradeOpening = true;
            try
            {
                if (!_useRealTrade) { try { await _form1.EnsureFreshQuotesAsync(); } catch { /* go on with the last data */ } }
                if (IsDisposed) return;
                _form1.TriggerQuoteStrikeClickNext(_symbol, rowType, strikeText, Form1.IsAwsEnabledFor(_symbol), _useRealTrade, _useSimulation);
            }
            finally { _tradeOpening = false; }
        };

        _form1.OnQuotesUpdatedEvent += OnForm1QuotesUpdated;
        void OnForm1QuotesUpdated(string updatedSymbol)
        {
            if (updatedSymbol != _symbol) return;
            _newPollData = true;
            RefreshOptionsGrid();
        }
        Disposed += (s, e) => _form1.OnQuotesUpdatedEvent -= OnForm1QuotesUpdated;
        HandleCreated += (s, e) => RefreshOptionsGrid();
        _refreshOptionsGrid = RefreshOptionsGrid;

        // Trades grid — exact same 17 columns as Form1's dgvTrades, mirrored below the charts.
        _dgvTrades.Columns.AddRange(
            new DataGridViewTextBoxColumn { Name = "colTradeTimeLive",       HeaderText = "Time",        Width = 60, ReadOnly = true },
            new DataGridViewTextBoxColumn { Name = "colTradeTypeLive",       HeaderText = "Type",        Width = 36, ReadOnly = true },
            new DataGridViewTextBoxColumn { Name = "colTradeStrikeLive",     HeaderText = "Strike",       Width = 65, ReadOnly = true },
            new DataGridViewTextBoxColumn { Name = "colTradeBidLive",       HeaderText = "Bid",          Width = 46, ReadOnly = true },
            new DataGridViewTextBoxColumn { Name = "colTradeAskLive",       HeaderText = "Ask",          Width = 46, ReadOnly = true },
            new DataGridViewTextBoxColumn { Name = "colTradeContractsLive", HeaderText = "Conts",        Width = 36, ReadOnly = true },
            new DataGridViewTextBoxColumn { Name = "colTradeEntryPriceLive",HeaderText = "Entry",        Width = 65, ReadOnly = true },
            new DataGridViewTextBoxColumn { Name = "colTradeCBidLive",      HeaderText = "C_Bid",        Width = 40, ReadOnly = true },
            new DataGridViewTextBoxColumn { Name = "colTradeTBidLive",      HeaderText = "T_Bid",        Width = 40, ReadOnly = true },
            new DataGridViewTextBoxColumn { Name = "colTradePnLLive",       HeaderText = "PnL",          Width = 55, ReadOnly = true },
            new DataGridViewTextBoxColumn { Name = "colTradePnLPercentLive",HeaderText = "PnL_%",  Width = 55, ReadOnly = true },
            new DataGridViewTextBoxColumn { Name = "colTradePnLTargetLive", HeaderText = "PnL_Tgt",   Width = 55, ReadOnly = true },
            new DataGridViewTextBoxColumn { Name = "colTradeExitTimeLive",  HeaderText = "ExitTime",     Width = 60, ReadOnly = true },
            new DataGridViewButtonColumn  { Name = "colTradeCloseLive",     HeaderText = "Close",        Width = 55, FlatStyle = FlatStyle.Standard, UseColumnTextForButtonValue = false },
            new DataGridViewTextBoxColumn { Name = "colTradePnLMinLive",    HeaderText = "Min PnL%",     Width = 36, ReadOnly = true },
            new DataGridViewTextBoxColumn { Name = "colTradePnLMaxLive",    HeaderText = "Max PnL%",     Width = 36, ReadOnly = true },
            new DataGridViewTextBoxColumn { Name = "colTradeMoneynessLive", HeaderText = "OTM/ITM",      Width = 55, ReadOnly = true },
            new DataGridViewTextBoxColumn { Name = "colTradeDemoRealLive", HeaderText = "Demo/Real",    Width = 78, ReadOnly = true },
            new DataGridViewTextBoxColumn { Name = "colTradeStopLossLive", HeaderText = "StopLoss%",    Width = 68 });
        foreach (DataGridViewColumn col in _dgvTrades.Columns)
            col.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;

        // Read-only mirror — never show the blue "selected row" highlight, which would otherwise
        // mask the per-cell colors copied from Form1 (see RefreshTradesGrid) the moment a row gets
        // auto-selected (Rows.Add() always leaves the newest row selected/current).
        _dgvTrades.DefaultCellStyle.SelectionBackColor = _dgvTrades.DefaultCellStyle.BackColor;
        _dgvTrades.DefaultCellStyle.SelectionForeColor = _dgvTrades.DefaultCellStyle.ForeColor;

        // Close click: forwards into Form1's own DgvTrades_CellClick (real trades place an actual
        // SELL_TO_CLOSE order; demo trades just close in the log) — identical to clicking Close on
        // Form1's own grid for the same row.
        // StopLoss% is the only cell that is typed: one click on it (open trade or practice), Enter to accept, empty to remove.
        bool IsPracticeTradeRow(int rowIndex) => _dgvTrades.Rows[rowIndex].Cells["colTradeDemoRealLive"].Value as string == "Practice";
        _dgvTrades.EditMode = DataGridViewEditMode.EditProgrammatically;
        _dgvTrades.CellClick += (s, e) =>
        {
            if (e.RowIndex < 0 || e.ColumnIndex != _dgvTrades.Columns["colTradeStopLossLive"]!.Index) return;
            var row = _dgvTrades.Rows[e.RowIndex];
            if (string.IsNullOrEmpty(row.Cells["colTradeTimeLive"].Value?.ToString())) return;
            if (!string.IsNullOrEmpty(row.Cells["colTradeExitTimeLive"].Value?.ToString())) return;
            _dgvTrades.CurrentCell = row.Cells[e.ColumnIndex];
            _dgvTrades.BeginEdit(true);
        };
        _dgvTrades.CellEndEdit += (s, e) =>
        {
            if (e.RowIndex < 0 || e.ColumnIndex != _dgvTrades.Columns["colTradeStopLossLive"]!.Index) return;
            var text = (_dgvTrades.Rows[e.RowIndex].Cells[e.ColumnIndex].Value?.ToString() ?? string.Empty).Trim().TrimEnd('%').TrimStart('-').Trim();
            string? problem;
            decimal? value = null;
            if (text.Length > 0 && (!decimal.TryParse(text, out var typed) || typed <= 0m || typed > 100m))
                problem = $"StopLoss no válido: \"{text}\" (escribe un número entre 1 y 100).";
            else
            {
                if (text.Length > 0) value = decimal.Parse(text);
                problem = IsPracticeTradeRow(e.RowIndex) ? SetPracticeStopLoss(value) : _form1.SetTradeStopLoss(_symbol, e.RowIndex, value);
            }
            if (problem != null) AddLog2Raw($"{DateTime.Now:HH:mm:ss} {problem}", Color.Orange);
            _refreshTradesGrid?.Invoke(); // shows what is really set
        };

        _dgvTrades.CellClick += (s, e) =>
        {
            if (e.RowIndex < 0) return;
            if (IsPracticeTradeRow(e.RowIndex))
            {
                if (e.ColumnIndex == _dgvTrades.Columns["colTradeCloseLive"]!.Index
                    && string.IsNullOrEmpty(_dgvTrades.Rows[e.RowIndex].Cells["colTradeExitTimeLive"].Value?.ToString()))
                    ClosePracticeFromTradesGrid();
                return;
            }
            if (e.ColumnIndex == _dgvTrades.Columns["colTradeStrikeLive"]!.Index)
            {
                _form1.TriggerForceStrikeInQuotesGrid(_symbol, e.RowIndex);
                return;
            }
            if (e.ColumnIndex != _dgvTrades.Columns["colTradeCloseLive"]!.Index) return;
            if (!string.IsNullOrEmpty(_dgvTrades.Rows[e.RowIndex].Cells["colTradeExitTimeLive"].Value?.ToString())) return;
            _form1.TriggerTradeCloseClick(_symbol, e.RowIndex);
        };

        var tradesGridHost = new Panel { Dock = DockStyle.Top, Height = 90, Padding = new Padding(6, 0, 6, 6) };

        // Grid pinned to 90% of the host's own width (per explicit request) — Anchor instead of
        // Dock=Fill so it stays put in the same top-left spot while leaving the remaining 10% as
        // blank host background on the right. Host itself stays Dock=Top/full-width so bottomSection's
        // logRow (Dock=Fill, added before this host) keeps reserving space below it exactly as before.
        _dgvTrades.Dock = DockStyle.None;
        _dgvTrades.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Bottom;
        void ResizeTradesGrid()
        {
            var usableWidth  = tradesGridHost.ClientSize.Width - tradesGridHost.Padding.Left - tradesGridHost.Padding.Right;
            var usableHeight = tradesGridHost.ClientSize.Height - tradesGridHost.Padding.Top - tradesGridHost.Padding.Bottom;
            _dgvTrades.Location = new Point(tradesGridHost.Padding.Left, tradesGridHost.Padding.Top);
            _dgvTrades.Width  = (int)(usableWidth * 0.9);
            _dgvTrades.Height = usableHeight;

            // Charts tab's own Simulation/Demo-Target/Real-Target radios sit in the 10% freed up
            // to the right of the grid — independent of Form1's 4-way "Trade" radios (Options
            // Quotes tab).
            var radiosX = _dgvTrades.Right + 6;
            _rbChartsSimulation.Location = new Point(radiosX, tradesGridHost.Padding.Top + 2);
            _rbChartsDemoTarget.Location = new Point(radiosX, tradesGridHost.Padding.Top + 22);
            _rbChartsRealTarget.Location = new Point(radiosX, tradesGridHost.Padding.Top + 42);
        }
        tradesGridHost.SizeChanged += (s, e) => ResizeTradesGrid();
        tradesGridHost.Controls.Add(_dgvTrades);
        tradesGridHost.Controls.Add(_rbChartsSimulation);
        tradesGridHost.Controls.Add(_rbChartsDemoTarget);
        tradesGridHost.Controls.Add(_rbChartsRealTarget);
        _rbChartsSimulation.CheckedChanged += (s, e) =>
        {
            _rbChartsSimulation.Font = new Font(_rbChartsSimulation.Font, _rbChartsSimulation.Checked ? FontStyle.Bold : FontStyle.Regular);
            if (_rbChartsSimulation.Checked) { _useSimulation = true; _form1.SetBalanceMode(BalanceMode.Demo); }
        };
        _rbChartsDemoTarget.CheckedChanged += (s, e) =>
        {
            _rbChartsDemoTarget.Font = new Font(_rbChartsDemoTarget.Font, _rbChartsDemoTarget.Checked ? FontStyle.Bold : FontStyle.Regular);
            if (_rbChartsDemoTarget.Checked) { _useRealTrade = false; _useSimulation = false; _form1.SetBalanceMode(BalanceMode.Demo); }
        };
        _rbChartsRealTarget.CheckedChanged += (s, e) =>
        {
            _rbChartsRealTarget.Font = new Font(_rbChartsRealTarget.Font, _rbChartsRealTarget.Checked ? FontStyle.Bold : FontStyle.Regular);
            if (_rbChartsRealTarget.Checked) { _useRealTrade = true; _useSimulation = false; _form1.SetBalanceMode(BalanceMode.Real); }
        };
        ResizeTradesGrid();

        // Full rebuild every refresh (values + per-cell colors copied straight from Form1's own
        // dgvTrades) — simplest way to stay pixel-identical to whatever coloring Form1 applies
        // (lavender automatic-trade rows, gray-on-close, PnL colors, etc.) without re-deriving
        // those rules here. Source column order matches this grid's column order 1:1.
        // ---- Delete on the T_Bid / PnL_Target cell of an open Demo trade removes its target (see Form1.RemoveTradeTarget).
        // The mirror is rebuilt on every poll and never shows a selection, so the picked cell is remembered by the
        // trade's own (time, type, strike) and drawn with a light fill after each rebuild.
        (string Key, string Column)? targetCellPick = null;
        string RowKey(DataGridViewRow r) =>
            $"{r.Cells["colTradeTimeLive"].Value}|{r.Cells["colTradeTypeLive"].Value}|{r.Cells["colTradeStrikeLive"].Value}";
        bool IsRemovableTarget(DataGridViewRow r) =>
            string.IsNullOrEmpty(r.Cells["colTradeExitTimeLive"].Value?.ToString())
            && (string.Equals(r.Cells["colTradeDemoRealLive"].Value?.ToString(), "Demo", StringComparison.OrdinalIgnoreCase)
                || string.Equals(r.Cells["colTradeDemoRealLive"].Value?.ToString(), "Practice", StringComparison.OrdinalIgnoreCase))
            && !string.IsNullOrEmpty(r.Cells["colTradeTBidLive"].Value?.ToString());
        void ReapplyTargetCellSelection()
        {
            if (targetCellPick is not { } pick) return;
            foreach (DataGridViewRow r in _dgvTrades.Rows)
            {
                if (RowKey(r) != pick.Key) continue;
                if (!IsRemovableTarget(r)) break; // closed, or the target is already gone
                r.Cells[pick.Column].Style.BackColor = Color.FromArgb(70, 90, 130);
                return;
            }
            targetCellPick = null;
        }
        _dgvTrades.CellClick += (s, e) =>
        {
            targetCellPick = null;
            if (e.RowIndex < 0) return;
            var colName = _dgvTrades.Columns[e.ColumnIndex].Name;
            if (colName != "colTradeTBidLive" && colName != "colTradePnLTargetLive") return;
            var row = _dgvTrades.Rows[e.RowIndex];
            if (!IsRemovableTarget(row)) return;
            targetCellPick = (RowKey(row), colName);
            RefreshTradesGrid(); // redraws the grid with the pick highlighted (and clears any older one)
            _dgvTrades.Focus();
        };
        _dgvTrades.KeyDown += (s, e) =>
        {
            if (e.KeyCode != Keys.Delete || targetCellPick is not { } pick) return;
            foreach (DataGridViewRow r in _dgvTrades.Rows)
            {
                if (RowKey(r) != pick.Key) continue;
                targetCellPick = null;
                if (string.Equals(r.Cells["colTradeDemoRealLive"].Value?.ToString(), "Practice", StringComparison.OrdinalIgnoreCase)) RemovePracticeTarget();
                else _form1.RemoveTradeTarget(_symbol, r.Index);
                e.Handled = true;
                return;
            }
            targetCellPick = null;
        };

        void RefreshTradesGrid()
        {
            var sourceGrid = _form1.GetTradesGrid(_symbol);
            if (sourceGrid == null) return;
            if (_dgvTrades.IsDisposed) return;
            // This is wired to the whole control's own HandleCreated (below), not _dgvTrades's —
            // on first connect, that can fire before _dgvTrades's own handle exists yet, which used
            // to silently skip the refresh (BeginInvoke needs a handle) with nothing ever retrying
            // it: a trade already open before the Charts tab was connected this session (restored
            // on ticker select, or opened earlier) would show in Form1's own grid but never mirror
            // here until some LATER trade open/close fired OnTradesUpdatedEvent again. Force the
            // handle into existence instead of bailing — same idiom BeginInvoke needs anyway.
            if (!_dgvTrades.IsHandleCreated) _ = _dgvTrades.Handle;
            _dgvTrades.BeginInvoke(() =>
            {
                if (_dgvTrades.IsCurrentCellInEditMode) return; // a StopLoss% is being typed: rebuilding would erase it
                var scrollRowToRestore = _dgvTrades.Rows.Count > 0 ? _dgvTrades.FirstDisplayedScrollingRowIndex : -1;
                _dgvTrades.Rows.Clear();
                foreach (DataGridViewRow sourceRow in sourceGrid.Rows)
                {
                    var values = sourceRow.Cells.Cast<DataGridViewCell>().Select(c => c.Value).ToArray();
                    _dgvTrades.Rows.Add(values);
                    var mirrorRow = _dgvTrades.Rows[_dgvTrades.Rows.Count - 1];
                    mirrorRow.DefaultCellStyle.BackColor = sourceRow.DefaultCellStyle.BackColor;
                    mirrorRow.DefaultCellStyle.ForeColor = sourceRow.DefaultCellStyle.ForeColor;
                    for (int i = 0; i < sourceRow.Cells.Count && i < mirrorRow.Cells.Count; i++)
                    {
                        mirrorRow.Cells[i].Style.ForeColor = sourceRow.Cells[i].Style.ForeColor;
                        mirrorRow.Cells[i].Style.BackColor = sourceRow.Cells[i].Style.BackColor;
                        mirrorRow.Cells[i].ToolTipText = sourceRow.Cells[i].ToolTipText; // Min/Max PnL% record times
                        if (sourceRow.Cells[i].Style.Font != null)
                            mirrorRow.Cells[i].Style.Font = sourceRow.Cells[i].Style.Font;
                    }

                    // colTradeDemoReal is a hidden carrier column on Form1's own grid (see Form1's
                    // constructor) — copied in above like every other cell, but overridden here with
                    // its own fixed color since Form1 never styles it (nothing shows it there).
                    var demoRealCell = mirrorRow.Cells["colTradeDemoRealLive"];
                    var demoRealValue = demoRealCell.Value?.ToString();
                    demoRealCell.Style.ForeColor =
                        string.Equals(demoRealValue, "Simulation", StringComparison.OrdinalIgnoreCase) ? Color.Black :
                        string.Equals(demoRealValue, "Real", StringComparison.OrdinalIgnoreCase) ? Color.Green : Color.Orange;
                    mirrorRow.Cells["colTradeStopLossLive"].Value = Form1.GetTradeStopLossText(sourceRow);
                }

                // Practices are not in Form1's grid: they take its blank rows (so every trade keeps its row number), or go at the end.
                var practiceRows = _practice is { } open ? _closedPracticeRows.Append(PracticeRowValues(open, null)) : _closedPracticeRows;
                var slot = 0;
                foreach (var values in practiceRows)
                {
                    while (slot < _dgvTrades.Rows.Count && !string.IsNullOrEmpty(_dgvTrades.Rows[slot].Cells["colTradeTimeLive"].Value?.ToString())) slot++;
                    if (slot == _dgvTrades.Rows.Count) _dgvTrades.Rows.Add();
                    var target = _dgvTrades.Rows[slot];
                    for (var i = 0; i < values.Length; i++) target.Cells[i].Value = values[i];
                    var closed = values[13] as string == "Closed";
                    target.DefaultCellStyle.ForeColor = closed ? Color.Gray : _dgvTrades.DefaultCellStyle.ForeColor;
                    target.Cells["colTradeDemoRealLive"].Style.ForeColor = Color.DodgerBlue;
                    ColorPracticeValues(target);
                }
                if (scrollRowToRestore >= 0 && _dgvTrades.Rows.Count > 0)
                    _dgvTrades.FirstDisplayedScrollingRowIndex = Math.Min(scrollRowToRestore, _dgvTrades.Rows.Count - 1);

                // Rows.Add() leaves the first row selected/current by default, which paints it
                // with the grid's SelectionBackColor (blue) — masking the per-cell colors just
                // copied above. This is a read-only mirror, nothing should ever look "selected".
                _dgvTrades.ClearSelection();
                _dgvTrades.CurrentCell = null;
                ReapplyTargetCellSelection();
            });
        }

        // The two closing lines of a trade (PnL / Duration) go to the history zone of log 2, in the log's own colors.
        _form1.OnTradeCloseLogged += OnForm1TradeCloseLogged;
        void OnForm1TradeCloseLogged(string closedSymbol, string pnlLine, Color pnlColor, string durationLine)
        {
            if (closedSymbol != _symbol || IsDisposed) return;
            AddLog2Raw(pnlLine, pnlColor);
            AddLog2Raw(durationLine, Color.White);
        }
        Disposed += (s, e) => _form1.OnTradeCloseLogged -= OnForm1TradeCloseLogged;
        // Demo trade: the commission and the net PnL on one more line (commission in orange, net in its own color).
        _form1.OnTradeCommissionLogged += OnForm1TradeCommissionLogged;
        void OnForm1TradeCommissionLogged(string closedSymbol, string commissionText, string netText, Color netColor)
        {
            if (closedSymbol != _symbol || IsDisposed) return;
            AddLog2Raw(commissionText, Color.Orange, netText, netColor);
        }
        Disposed += (s, e) => _form1.OnTradeCommissionLogged -= OnForm1TradeCommissionLogged;

        _form1.OnTradesUpdatedEvent += OnForm1TradesUpdated;
        void OnForm1TradesUpdated(string updatedSymbol)
        {
            if (updatedSymbol == _symbol) RefreshTradesGrid();
        }
        Disposed += (s, e) => _form1.OnTradesUpdatedEvent -= OnForm1TradesUpdated;
        HandleCreated += (s, e) => RefreshTradesGrid();
        _refreshTradesGrid = RefreshTradesGrid;
        Disposed += (s, e) => _form1.SetPracticeOpen(this, false); // a practice goes with its control

        // logRow: crossLog (Fill — keeps the SAME effective width it always had, since that used to
        // just be "whatever's left after optionsGridHost's column", now made explicit) + the
        // Text-tool note box sitting beside it, sized to match optionsGridHost's own width so it
        // lands directly under that column — per explicit request ("deja el textbox al lado del
        // log"). bottomSection stacks the trades grid above this row, as ONE single Bottom-docked
        // unit so there's no ambiguity about width — it's simply full width, full stop.
        var logRow = new Panel { Dock = DockStyle.Fill };
        ChartTextTextBox.Dock = DockStyle.Right;
        ChartTextTextBox.Width = optionsGridHost.Width;
        // Two logs side by side (50/50): _crossLog = panel 1 events (still receives EVERYTHING for
        // now), _crossLog2 = panel 2 events (empty placeholder until events get routed to it).
        _crossLog2 = new RichTextBox
        {
            Dock       = DockStyle.Fill,
            Multiline  = true,
            ReadOnly   = true,
            ScrollBars = RichTextBoxScrollBars.Vertical,
            Font       = new Font("Consolas", 8.5F),
            BackColor  = Color.Black,
            ForeColor  = Color.LightGreen
        };
        var logsTable = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        logsTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        logsTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        logsTable.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        _crossLog.Margin = new Padding(0, 0, 2, 0);
        _crossLog2.Margin = new Padding(2, 0, 0, 0);
        logsTable.Controls.Add(_crossLog, 0, 0);
        logsTable.Controls.Add(_crossLog2, 1, 0);
        logRow.Controls.Add(logsTable);
        logRow.Controls.Add(ChartTextTextBox);

        var bottomSection = new Panel { Dock = DockStyle.Bottom, Height = tradesGridHost.Height + 90 };
        bottomSection.Controls.Add(logRow);
        bottomSection.Controls.Add(tradesGridHost);

        // optionsGridHost (Dock=Right) added BEFORE bottomSection — WinForms docks same-generation
        // siblings in reverse Controls.Add order (the later-added control claims its edge first), so
        // bottomSection reserves a full-width strip across the BOTTOM first, and optionsGridHost's
        // Right-docked column only fills whatever's left above that — extending the trades grid
        // (and now the log/note row) under where the options panel used to just sit empty, per
        // explicit request ("ver el grid hasta donde cubre la parte roja").
        Controls.Add(layout);
        Controls.Add(topStrip);
        Controls.Add(optionsGridHost);
        Controls.Add(bottomSection);
    }

    // Kept so MultiChartForm's own OnTextPlacedEvent handler for panel 3 can also drive this
    // control's internal disarm-the-other-panel-1/2 logic — see DisarmTextModeExcept below.
    private readonly Action<ChartPanel?> _disarmTextModeInternal = null!;

    // Called by MultiChartForm when its OWN panel 3 places text — disarms whichever of panel 1/2
    // is still armed (neither equals panel 3, so both get disarmed) and resets TextButton's color,
    // mirroring exactly what happens when panel 1 or 2 itself places the text.
    public void DisarmTextModeExcept(ChartPanel placedOn) => _disarmTextModeInternal(placedOn);

    // Single choke point for every crossLog write — per explicit request, nothing gets logged
    // before 9:30 AM ET (premarket), regardless of event type. Public so MultiChartForm's own
    // panel-3/combined-screenshot event wiring can log into this SAME textbox instance.
    private static readonly TimeZoneInfo EasternZone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
    public void AppendLog(string text)
    {
        if (TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone).TimeOfDay < new TimeSpan(9, 30, 0)) return;
        _crossLog.AppendText(text);
    }

    // T-Lines drawn on a DailyChartForm's "Hora"/"15 Min" tabs replicate onto this control's
    // corresponding live panel (1h/RTH) and persist there too — per explicit request, one-way
    // only. Public so Form1's own "Daily" button (which opens a DailyChartForm with no live chart
    // involved at all) can wire the same mirroring onto an already-open (or later-opened) live
    // chart for the same symbol; see Form1.BtnDaily_Click/BtnLiveChart_Click, and
    // MultiChartForm.AttachDailyMirroring, which just delegates here.
    public void AttachDailyMirroring(DailyChartForm dailyForm)
    {
        // Backfill: T-Lines already drawn on the Daily form BEFORE this live chart existed (the
        // common case — Form1's own "Daily" button needs no live chart open at all) wouldn't
        // otherwise appear, since each panel's own LoadSavedTLinesAsync only reads its own "1h"/
        // "RTH" tag, never "DailyHora"/"Daily15Min". Skips anything already mirrored, so calling
        // this again later (e.g. the live chart gets closed and reopened) doesn't duplicate rows.
        BackfillMirroredTLines("DailyHora", "1h", _hourlyPanel);
        BackfillMirroredTLines("Daily15Min", "RTH", _rthPanel);

        // H-Line backfill — no live-side store to dedup against (the live chart's own H-Line was
        // never persisted, see HLineStore's own comment), so this can duplicate a line already
        // mirrored earlier if AttachDailyMirroring runs again for the same symbol (e.g. the Charts
        // tab disconnects/reconnects while the Daily popup stays open) — acceptable, rare edge case.
        foreach (var (time, price) in HLineStore.Load(_symbol))
        {
            _ = _hourlyPanel?.AddMirroredHLineAsync(time, price);
            _ = _rthPanel?.AddMirroredHLineAsync(time, price);
        }

        dailyForm.OnHLineDrawnEvent += (time, price) =>
        {
            _ = _hourlyPanel?.AddMirroredHLineAsync(time, price);
            _ = _rthPanel?.AddMirroredHLineAsync(time, price);
        };
        dailyForm.OnHLineDeletedEvent += price =>
        {
            _ = _hourlyPanel?.RemoveHLineAsync(price);
            _ = _rthPanel?.RemoveHLineAsync(price);
        };

        // Rect / Color Rect drawn or deleted on the Daily form's "Hora" tab -> panel 1 (1h) only.
        dailyForm.OnHoraRectChangedEvent += (color, added, t1, p1, t2, p2) =>
        {
            if (IsDisposed) return;
            BeginInvoke(() => { _ = _hourlyPanel?.MirrorRectAsync(color, added, t1, p1, t2, p2); });
        };

        dailyForm.OnHoraCircleChangedEvent += (added, t1, p1, t2, p2) =>
        {
            if (IsDisposed) return;
            BeginInvoke(() => { _ = _hourlyPanel?.MirrorCircleAsync(added, t1, p1, t2, p2); });
        };

        dailyForm.OnTLineDrawnEvent += (tag, t1, p1, t2, p2) =>
        {
            if (tag == "DailyHora") { if (_hourlyPanel != null) _ = _hourlyPanel.AddMirroredTLineAsync(t1, p1, t2, p2); }
            else if (tag == "Daily15Min") { if (_rthPanel != null) _ = _rthPanel.AddMirroredTLineAsync(t1, p1, t2, p2); }
        };
        dailyForm.OnTLineDeletedEvent += (tag, t1, p1, t2, p2) =>
        {
            if (tag == "DailyHora") { if (_hourlyPanel != null) _ = _hourlyPanel.RemoveMirroredTLineAsync(t1, p1, t2, p2); }
            else if (tag == "Daily15Min") { if (_rthPanel != null) _ = _rthPanel.RemoveMirroredTLineAsync(t1, p1, t2, p2); }
        };

        // SMA cross watch (Daily tab only — no toolbar buttons or marker on this control's own
        // panel 1 anymore, per explicit request) — the 1h panel already loads whatever's persisted
        // in SmaDailyWatchStore at its OWN init (see LoadHistoryAsync), independent of this control;
        // this just keeps its DETECTION in sync with LIVE toggles while both happen to be open
        // together (no marker to keep in sync here anymore, just the arm/disarm relay).
        dailyForm.OnSmaWatchChangedEvent += (period, armed) =>
        {
            if (IsDisposed) return;
            _ = _hourlyPanel?.SetSmaCrossWatchAsync(period, armed);
        };

        // "D.PM" toggle — apply immediately to whichever of panel 1/2 are open, rather than waiting
        // for the next hourly close to re-check the persisted flag.
        dailyForm.OnDailyPmLineToggledEvent += visible =>
        {
            if (IsDisposed) return;
            _ = _hourlyPanel?.SetDailyPmLineVisibleAsync(visible);
            _ = _rthPanel?.SetDailyPmLineVisibleAsync(visible);
        };

        // "D40"/"D100"/"D200" toggles — same immediate-apply idea, panel 1/2 only.
        dailyForm.OnDailySmaLineToggledEvent += (period, visible) =>
        {
            if (IsDisposed) return;
            _ = _hourlyPanel?.SetDailySmaLineVisibleAsync(period, visible);
            _ = _rthPanel?.SetDailySmaLineVisibleAsync(period, visible);
        };
    }

    private void BackfillMirroredTLines(string dailyTag, string liveTag, ChartPanel? panel)
    {
        if (panel == null) return;
        var dailyLines = TLineStore.LoadWithCreated(_symbol, dailyTag);
        if (dailyLines.Count == 0) return;
        var alreadyMirrored = new HashSet<(long T1, decimal P1, long T2, decimal P2)>(TLineStore.Load(_symbol, liveTag));
        var today = TLineStore.TodayEastern();
        foreach (var line in dailyLines)
        {
            if (alreadyMirrored.Contains((line.T1, line.P1, line.T2, line.P2))) continue;
            if (liveTag == "RTH" && TLineStore.IsExpired(line.Created, line.T2, today)) continue; // panel 2: expired lines are not copied back
            _ = panel.AddMirroredTLineAsync(line.T1, line.P1, line.T2, line.P2, line.Created);
        }
    }

    // Feeds a fresh spot price (from Form1's ~6s options-chain polling, not the streaming feed)
    // into panel 1/2's currently-forming candle — used while LEVEL_ONE_EQUITIES is disabled, so
    // the live chart still tracks something closer to real-time than waiting a full minute for
    // the next CHART_EQUITY bar. MultiChartForm's own FeedPollingPrice calls this AND feeds its
    // own panel 3.
    public void FeedPollingPrice(decimal price, DateTime utcTime)
    {
        _hourlyPanel?.FeedPollingPrice(price, utcTime);
        _rthPanel?.FeedPollingPrice(price, utcTime);
    }

    // Yesterday's last hourly candle (its close) — the Piso/Techo reference line's real anchor, same
    // as MultiChartForm's own copy of this helper (kept separate rather than shared, since this
    // control doesn't otherwise depend on MultiChartForm). Falls back to today 4:00 AM ET if no
    // prior-day history is on disk yet (shouldn't normally happen).
    private long GetTodaySessionStartFakeEpoch()
    {
        var hourly = HourlyCandleStore.Load(_symbol);
        var todayEastern = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone).Date;
        var prior = hourly
            .Select(c => (Candle: c, Date: TimeZoneInfo.ConvertTimeFromUtc(c.Time, EasternZone).Date))
            .Where(x => x.Date < todayEastern)
            .ToList();

        if (prior.Count > 0)
        {
            var prevDate = prior.Max(x => x.Date);
            var lastBar = prior.Where(x => x.Date == prevDate).OrderBy(x => x.Candle.Time).Last().Candle;
            return ChartPanel.FakeUtcEpochSeconds(lastBar.Time);
        }

        var fallbackEastern = todayEastern.AddHours(4);
        var fallbackUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(fallbackEastern, DateTimeKind.Unspecified), EasternZone);
        return ChartPanel.FakeUtcEpochSeconds(fallbackUtc);
    }

    // RTH session close (16:00 ET, today) — so the Piso/Techo reference line stops there instead of
    // running off to the chart's own right edge.
    private static long GetTodaySessionEndFakeEpoch()
    {
        var todayEastern = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone).Date;
        var sessionEndEastern = todayEastern.AddHours(16);
        var sessionEndUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(sessionEndEastern, DateTimeKind.Unspecified), EasternZone);
        return ChartPanel.FakeUtcEpochSeconds(sessionEndUtc);
    }

    // Pushes the combined (panel 1 + 2) snapshot for a Piso/Techo Cruce/Rebote resolution — same
    // best-effort pattern as every other Telegram push in this app (MultiChartForm's own copies).
    private async Task SendPisoTechoTelegramPushAsync(string caption)
    {
        if (!Form1.IsTelegramEnabledFor(_symbol)) return;
        try
        {
            var (botToken, chatId) = TelegramSettingsStore.Load();
            if (string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(chatId))
            {
                LogTelegramPushFailure("Bot Token o Chat ID vacío");
                return;
            }

            using var combined = await CaptureCombinedChartImageAsync();
            if (combined == null)
            {
                LogTelegramPushFailure("No se pudo capturar el snapshot combinado de los charts.");
                return;
            }

            var folder = @"C:\OptionsTraderPush";
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"{_symbol}_PisoTecho_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            combined.Save(path, System.Drawing.Imaging.ImageFormat.Png);

            var (ok, detail, messageId) = await TelegramNotifier.SendPhotoAsync(botToken, chatId, path, $"{_symbol} — {caption}");
            if (ok && messageId.HasValue)
                TelegramPushStore.Append(new TelegramPush(messageId.Value, chatId, _symbol, "PisoTechoCross", DateTime.Now));
            if (ok)
                EventLogMarkdownWriter.AppendEvent(_symbol, caption, path);
            else
                LogTelegramPushFailure(detail);
        }
        catch (Exception ex)
        {
            LogTelegramPushFailure(ex.Message);
        }
    }

    private void LogTelegramPushFailure(string detail)
    {
        if (IsDisposed) return;
        BeginInvoke(() => AppendLog($"{DateTime.Now:HH:mm:ss}  [Telegram] Push FAILED — {detail}{Environment.NewLine}"));
    }

    // Pushes the combined (panel 1 + 2) snapshot for a T-Line + SMA20 breakout signal — same
    // best-effort pattern as SendPisoTechoTelegramPushAsync above (MultiChartForm's own copy pushes
    // the full 3-panel image instead, when it hosts this control — see SuppressOwnTelegramPushes).
    private async Task SendTLineSignalTelegramPushAsync(string caption, string timeframe)
    {
        if (!Form1.IsTelegramEnabledFor(_symbol)) return;
        try
        {
            var (botToken, chatId) = TelegramSettingsStore.Load();
            if (string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(chatId))
            {
                LogTelegramPushFailure("Bot Token o Chat ID vacío");
                return;
            }

            using var combined = await CaptureCombinedChartImageAsync();
            if (combined == null)
            {
                LogTelegramPushFailure("No se pudo capturar el snapshot combinado de los charts.");
                return;
            }

            var folder = @"C:\OptionsTraderPush";
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"{_symbol}_TLineSignal_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            combined.Save(path, System.Drawing.Imaging.ImageFormat.Png);

            var (ok, detail, messageId) = await TelegramNotifier.SendPhotoAsync(botToken, chatId, path, $"{_symbol} — {caption}");
            if (ok && messageId.HasValue)
                TelegramPushStore.Append(new TelegramPush(messageId.Value, chatId, _symbol, "TLineSignal", DateTime.Now));
            if (ok)
            {
                EventLogMarkdownWriter.AppendEvent(_symbol, caption, path);
                // Attaches this screenshot to the CT record ChartPanel.EvaluateTLineSignal already
                // resolved (Alza/Baja) — CtRecordStore.OnChanged triggers CtLogWriter to regenerate
                // the global CT.md with the image now included.
                CtRecordStore.SetImagePathForMostRecentResolved(_symbol, timeframe, path);
            }
            else
                LogTelegramPushFailure(detail);
        }
        catch (Exception ex)
        {
            LogTelegramPushFailure(ex.Message);
        }
    }

    // Pushes the combined (panel 1 + 2) snapshot when a P-Line (panel 2 price alert) gets
    // crossed — same pattern as SendTLineSignalTelegramPushAsync above, minus the CT-record
    // attachment (P-Line isn't tied to a CT signal).
    private async Task SendPLineCrossedTelegramPushAsync(string caption, string kind = "PLineCrossed")
    {
        if (!Form1.IsTelegramEnabledFor(_symbol)) return;
        try
        {
            var (botToken, chatId) = TelegramSettingsStore.Load();
            if (string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(chatId))
            {
                LogTelegramPushFailure("Bot Token o Chat ID vacío");
                return;
            }

            using var combined = await CaptureCombinedChartImageAsync();
            if (combined == null)
            {
                LogTelegramPushFailure("No se pudo capturar el snapshot combinado de los charts.");
                return;
            }

            var folder = @"C:\OptionsTraderPush";
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"{_symbol}_{kind}_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            combined.Save(path, System.Drawing.Imaging.ImageFormat.Png);

            var (ok, detail, messageId) = await TelegramNotifier.SendPhotoAsync(botToken, chatId, path, $"{_symbol} — {caption}");
            if (ok && messageId.HasValue)
                TelegramPushStore.Append(new TelegramPush(messageId.Value, chatId, _symbol, kind, DateTime.Now));
            if (ok)
                EventLogMarkdownWriter.AppendEvent(_symbol, caption, path);
            else
                LogTelegramPushFailure(detail);
        }
        catch (Exception ex)
        {
            LogTelegramPushFailure(ex.Message);
        }
    }

    // Pushes the combined (panel 1 + 2) snapshot for a Daily SMA cross watch — same pattern as
    // SendTLineSignalTelegramPushAsync above.
    private async Task SendSmaCrossTelegramPushAsync(string caption)
    {
        if (!Form1.IsTelegramEnabledFor(_symbol)) return;
        try
        {
            var (botToken, chatId) = TelegramSettingsStore.Load();
            if (string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(chatId))
            {
                LogTelegramPushFailure("Bot Token o Chat ID vacío");
                return;
            }

            using var combined = await CaptureCombinedChartImageAsync();
            if (combined == null)
            {
                LogTelegramPushFailure("No se pudo capturar el snapshot combinado de los charts.");
                return;
            }

            var folder = @"C:\OptionsTraderPush";
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"{_symbol}_SmaCross_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            combined.Save(path, System.Drawing.Imaging.ImageFormat.Png);

            var (ok, detail, messageId) = await TelegramNotifier.SendPhotoAsync(botToken, chatId, path, $"{_symbol} — {caption}");
            if (ok && messageId.HasValue)
                TelegramPushStore.Append(new TelegramPush(messageId.Value, chatId, _symbol, "SmaCross", DateTime.Now));
            if (ok)
                EventLogMarkdownWriter.AppendEvent(_symbol, caption, path);
            else
                LogTelegramPushFailure(detail);
        }
        catch (Exception ex)
        {
            LogTelegramPushFailure(ex.Message);
        }
    }

    // Pushes the combined (panel 1 + 2) snapshot for a "Salto en Efecto" still valid at 3:45 PM.
    private async Task SendSaltoEnEfectoTelegramPushAsync(string caption)
    {
        if (!Form1.IsTelegramEnabledFor(_symbol)) return;
        try
        {
            var (botToken, chatId) = TelegramSettingsStore.Load();
            if (string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(chatId))
            {
                LogTelegramPushFailure("Bot Token o Chat ID vacío");
                return;
            }

            using var combined = await CaptureCombinedChartImageAsync();
            if (combined == null)
            {
                LogTelegramPushFailure("No se pudo capturar el snapshot combinado de los charts.");
                return;
            }

            var folder = @"C:\OptionsTraderPush";
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"{_symbol}_SaltoEnEfecto_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            combined.Save(path, System.Drawing.Imaging.ImageFormat.Png);

            var (ok, detail, messageId) = await TelegramNotifier.SendPhotoAsync(botToken, chatId, path, $"{_symbol} — {caption}");
            if (ok && messageId.HasValue)
                TelegramPushStore.Append(new TelegramPush(messageId.Value, chatId, _symbol, "SaltoEnEfecto", DateTime.Now));
            if (ok)
                EventLogMarkdownWriter.AppendEvent(_symbol, caption, path);
            else
                LogTelegramPushFailure(detail);
        }
        catch (Exception ex)
        {
            LogTelegramPushFailure(ex.Message);
        }
    }

    private const int PanelGap = 4;
    private static readonly Color PanelGapColor = Color.Black;

    // Same combined-image logic as MultiChartForm.CaptureCombinedChartImageAsync, but for just
    // this control's own 2 panels — used as the trade Entry/Close (and market Open/Close) chart
    // snapshot whenever no popup Live Chart window is open for this symbol, per explicit request.
    public async Task<Bitmap?> CaptureCombinedChartImageAsync()
    {
        if (_hourlyPanel == null || _rthPanel == null) return null;

        var panels = new[] { _hourlyPanel, _rthPanel };
        var images = new Bitmap?[panels.Length];
        try
        {
            for (int i = 0; i < panels.Length; i++)
                images[i] = await panels[i].CaptureImageAsync();

            if (images.Any(img => img == null)) return null;

            var width = images.Sum(img => img!.Width) + PanelGap * (images.Length - 1);
            var scale = CombinedChartHeader.ScaleFor(images[0]!, panels[0]);
            var stripH = CombinedChartHeader.StripHeight(scale);
            var height = images.Max(img => img!.Height) + stripH;
            var combined = new Bitmap(width, height);
            using (var g = Graphics.FromImage(combined))
            {
                g.Clear(PanelGapColor);
                var x = 0;
                for (int i = 0; i < images.Length; i++)
                {
                    var img = images[i]!;
                    CombinedChartHeader.Draw(g, x, img.Width, scale, panels[i].HeaderTitle, panels[i].TrendHeaderSegments());
                    g.DrawImage(img, x, stripH);
                    x += img.Width + PanelGap;
                }
            }
            return combined;
        }
        finally
        {
            foreach (var img in images) img?.Dispose();
        }
    }
}
