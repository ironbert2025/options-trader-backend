using System.Text.Json;
using Microsoft.Web.WebView2.WinForms;
using OptionsTrader.Application.DTOs.Streaming;

namespace OptionsTrader.WinForms;

// Window that shows the 1-minute candles inside ONE 15-minute candle (opened by a double click on a
// candle of the 15m RTH chart, live Charts tab or Simulator). A candle already formed shows its 15
// minutes; the one still forming is followed live — the window redraws as the minutes move — and stops
// plotting once that 15-minute candle is over. One window per symbol: another double click re-targets it.
internal sealed class CandleDetailForm : Form
{
    private readonly string _symbol;
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly System.Windows.Forms.Timer _redrawTimer = new() { Interval = 300 };
    private TaskCompletionSource? _pageReady;

    private DateTime _bucketStartUtc;           // the 15-minute candle now being followed (the latest)
    private DateTime _firstBucketStartUtc;      // the first one this window was opened on — formed candles stay from here
    private Func<DateTime, DateTime, List<CandleData>>? _getMinutes;
    private Func<DateTime, MinuteBucketState>? _getState;
    private bool _freezeWhenClosed;
    // Double click on an already formed 15-minute candle: every candle from there up to "now" is shown (not only that one).
    private bool _extendedMode;
    private int _lastTotalCount;
    private Button? _btnNow;
    private bool _following;
    private volatile bool _dirty;
    private string _lastJson = string.Empty;
    private static readonly TimeZoneInfo EasternZone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");

    private bool _pendingViewReset = true;

    // ---- Click on a 1-minute candle: its 4 nearest OTM strikes (green candle -> calls, red -> puts) ----
    // The host sets StrikeProvider(minuteStartUtc, bullish, forming): the quotes as of the last second of that minute, or the
    // live ones for the minute still forming. Null (the Daily form) -> the click does nothing.
    // The 4th argument, when not null, asks for EXACTLY those strikes (ITM or not) instead of the 4 nearest OTM.
    public Func<DateTime, bool, bool, IReadOnlyList<decimal>?, StrikeQuoteResult?>? StrikeProvider { get; set; }

    // The price target (the Simulator's P-Line). With a target set, the leg (calls / puts) comes from it, not from the candle's color,
    // and each drawing gets an estimate of every strike if the spot reaches it. ContractsFor(ask): contracts the position budget buys.
    public Func<decimal, int>? ContractsFor { get; set; }
    private decimal? _targetPrice;
    private bool _targetBullish;
    // A fixed spot move in USD (the quick .50 / 1.00 buttons): used instead of the target price while set; the leg is then the candle's color.
    private decimal? _deltaSpot;
    // The P-Line the fixed move draws on its own (the price the spot must reach, from the clicked candle to the right) and the spot
    // each drawing was calculated at.
    private bool _moveLineActive;
    private decimal _moveLinePrice;        // the price that P-Line sits at = the target of BOTH estimate blocks while it is on
    private bool _moveLineFromRight;       // which drawing the 2nd click created (the reference)
    // Once the live spot reaches the target line (the move line or a hand-placed P-Line) the estimates stop being recalculated: the blocks
    // keep the values of that moment while the spot keeps moving. A new click / line / target starts over.
    private bool _targetCrossed;
    // The estimate box is calculated ONCE, at the 2nd click (the move line appears), and kept: it is what the PnL reached at the target is compared with.
    private bool _estFrozen;
    private DateTime _targetCrossedAtUtc;

    private bool SpotCrossedTarget(decimal spot)
    {
        if (spot <= 0) return false;
        if (_moveLineActive)
        {
            var bullish = (_moveLineFromRight ? _formingPick?.Bullish : _formedPick?.Bullish) ?? true;
            return bullish ? spot >= _moveLinePrice : spot <= _moveLinePrice;
        }
        return _targetPrice is { } target && (_targetBullish ? spot >= target : spot <= target);
    }
    private decimal _leftSpot, _rightSpot;

    // The PnL% path of the right drawing's strikes from the 2nd click (the moment the line appears) to the target: the entry is the ask
    // of the reference drawing at that moment; the exit is the live bid (real market, not the model), less the commission. Only the
    // worst and the best % reached are kept; they freeze when the spot crosses the target.
    private Dictionary<decimal, decimal>? _pnlEntry;
    private readonly Dictionary<decimal, (decimal Min, decimal Max)> _pnlRange = new();

    private void StartPnl(bool fromRight)
    {
        ResetP3(); // a new reference: any previous P3 is dropped
        _pnlRange.Clear();
        _pnlStart.Clear();
        _pnlEntry = null;
        if (!_estCache.TryGetValue(fromRight ? "forming" : "formed", out var c) || c.Quotes.Count == 0) return;
        _pnlEntry = c.Quotes.Where(q => q.Ask > 0).ToDictionary(q => q.Strike, q => q.Ask);
        // The path starts at the click itself: bought at the ask, the position is worth the bid (spread + commission = negative).
        foreach (var q in c.Quotes)
            if (_pnlEntry.TryGetValue(q.Strike, out var ea) && q.Bid > 0)
            {
                var p0 = PnlPercent(ea, q.Bid);
                _pnlRange[q.Strike] = (p0, p0);
                _pnlNow[q.Strike] = p0;
                _pnlStart[q.Strike] = p0;
            }
    }

    // The % under the right ask (vs the left drawing's ask of the same strike) is fixed the first time it is drawn after a click.
    private readonly Dictionary<decimal, decimal> _askPctFixed = new();
    private readonly Dictionary<decimal, decimal> _askAtClick = new();   // the right ask when that % was calculated = the price the position would be bought at
    private readonly Dictionary<decimal, decimal> _pnlNow = new();   // live PnL% of each strike (frozen when the target is crossed)
    private DateTime _formingClickMinute;                           // the candle of the 2nd click: where the '2' arrow stays

    private void StopPnl() { _pnlEntry = null; _pnlRange.Clear(); _pnlNow.Clear(); _pnlStart.Clear(); ResetP3(); }

    // ---- P3: the point the user picks as the END of the PnL path (instead of the target line being crossed) ----
    // A formed P3 candle: the path P2 -> P3 is calculated once from the saved data (the end of each minute) and kept.
    // The candle still forming: the path runs live up to the newest forming candle, whatever the price does, while candles arrive.
    private bool _p3Armed;
    private DateTime? _p3Minute;
    private bool _p3Live;
    private string? _p3Note;
    private readonly Dictionary<decimal, (decimal Min, decimal Max)> _p3Range = new();
    private readonly Dictionary<decimal, decimal> _p3Final = new();
    private readonly Dictionary<decimal, decimal> _pnlStart = new();   // PnL% at the very moment of the 2nd click
    private bool P3Fixed => _p3Minute != null && !_p3Live;

    // The symbol's shared P-Lines: all are drawn here, and the newest one is this window's price target.
    private PLineSet? _pLines;
    private decimal? _newestPLine;

    internal void AttachPLines(PLineSet lines)
    {
        _pLines = lines;
        lines.Changed += OnPLinesChanged;
        FormClosed += (s, e) => lines.Changed -= OnPLinesChanged;
    }

    private async void OnPLinesChanged()
    {
        try
        {
            if (_pLines == null || IsDisposed || _web.CoreWebView2 == null || _pageReady?.Task.IsCompletedSuccessfully != true) return;
            await _web.CoreWebView2.ExecuteScriptAsync($"syncPLines({_pLines.Json()});");
            (decimal Price, string Direction)? newest = _pLines.All.Count > 0 ? _pLines.All[^1] : null;
            if (newest?.Price == _newestPLine) return;
            _newestPLine = newest?.Price;
            if (newest is { } line)
            {
                // A price target replaces a fixed move: above the price a CALL, below a PUT.
                if (_deltaSpot != null) { _deltaSpot = null; SetMoveButtons(null); }
                await ClearMoveLineAsync();
                await ApplyTargetAsync(line.Price, line.Direction != "below");
            }
            else if (_targetPrice != null) await ApplyTargetAsync(null, false);
        }
        catch { /* diagnostics window */ }
    }

    // The panel of the open practice drawn on this chart (null removes it).
    public async void SetPracticePanel(List<List<(string Text, Color Color)>>? lines)
    {
        try
        {
            if (IsDisposed || _web.CoreWebView2 == null || _pageReady?.Task.IsCompletedSuccessfully != true) return;
            var json = System.Text.Json.JsonSerializer.Serialize(
                lines?.Select(l => l.Select(s => new { t = s.Text, c = $"#{s.Color.R:x2}{s.Color.G:x2}{s.Color.B:x2}" })));
            await _web.CoreWebView2.ExecuteScriptAsync($"detailSetPractice({json});");
        }
        catch { /* the window is closing */ }
    }

    // Picture of the window as it is (its controls plus the chart); null when it is hidden, minimized, not ready or the capture does not answer.
    public async Task<Bitmap?> CaptureImageAsync()
    {
        try
        {
            if (IsDisposed || !Visible || WindowState == FormWindowState.Minimized || _web.CoreWebView2 == null) return null;
            if (_pageReady?.Task.IsCompletedSuccessfully != true || ClientSize.Width <= 0 || ClientSize.Height <= 0) return null;
            using var stream = new MemoryStream();
            var capture = _web.CoreWebView2.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, stream);
            if (await Task.WhenAny(capture, Task.Delay(TimeSpan.FromSeconds(15))) != capture) return null;
            await capture;
            stream.Position = 0;
            using var chart = new Bitmap(stream);
            var image = new Bitmap(ClientSize.Width, ClientSize.Height);
            using var g = Graphics.FromImage(image);
            g.Clear(BackColor);
            foreach (Control c in Controls)
                if (c != _web && c.Visible && c.Width > 0 && c.Height > 0) c.DrawToBitmap(image, c.Bounds);
            g.DrawImage(chart, _web.Bounds); // the WebView2 does not paint through DrawToBitmap
            return image;
        }
        catch { return null; }
    }

    private void ResetP3()
    {
        _p3Armed = false; _p3Minute = null; _p3Live = false; _p3Note = null;
        _p3Range.Clear(); _p3Final.Clear();
        SetButtonLit(_btnP3, false);
        if (_web.CoreWebView2 != null && _pageReady?.Task.IsCompletedSuccessfully == true)
            _ = _web.CoreWebView2.ExecuteScriptAsync("detailSetP3(null);");
    }

    private async Task HandleP3ClickAsync(DateTime minute, bool forming, long seconds)
    {
        _p3Armed = false;
        SetButtonLit(_btnP3, false);
        if (_formingPick == null || _pnlEntry == null || _formingClickMinute == default || StrikeProvider == null)
        { _p3Note = "P3: primero el 2.º click"; UpdateAnalysisStatus(); return; }
        if (minute <= _formingClickMinute)
        { _p3Note = "P3 debe ser posterior al 2.º click"; UpdateAnalysisStatus(); return; }
        var bullish = _formedPick?.Bullish ?? _formingPick.Value.Bullish;
        _p3Range.Clear(); _p3Final.Clear();
        foreach (var (k, v) in _pnlStart) _p3Range[k] = (v, v); // the path begins at the click
        _p3Minute = minute;
        _p3Live = forming;
        _p3Note = null;
        if (!forming)
        {
            var strikes = _pnlEntry.Keys.ToList();
            var samples = 0;
            for (var m = _formingClickMinute; m <= minute; m = m.AddMinutes(1))
            {
                var r = StrikeProvider(m, bullish, false, strikes);
                if (r == null) continue;
                foreach (var q in r.Quotes)
                    if (_pnlEntry.TryGetValue(q.Strike, out var entryAsk) && q.Bid > 0)
                    {
                        var p = PnlPercent(entryAsk, q.Bid);
                        _p3Range[q.Strike] = _p3Range.TryGetValue(q.Strike, out var cur) ? (Math.Min(cur.Min, p), Math.Max(cur.Max, p)) : (p, p);
                        _p3Final[q.Strike] = p;
                        samples++;
                    }
            }
            if (samples == 0) { _p3Minute = null; _p3Note = "P3: sin datos entre el 2.º click y P3"; UpdateAnalysisStatus(); return; }
        }
        if (_web.CoreWebView2 != null && _pageReady?.Task.IsCompletedSuccessfully == true)
            await _web.CoreWebView2.ExecuteScriptAsync($"detailSetP3({seconds}, {(bullish ? "true" : "false")});");
        UpdateAnalysisStatus();
        await RefreshPickAsync(right: true);
    }

    private static decimal PnlPercent(decimal entryAsk, decimal bid) =>
        (100m * (bid - entryAsk) - TargetEstimator.CommissionPerContract) / (100m * entryAsk) * 100m;
    // The last quotes of each drawing, so the estimate blocks can be rebuilt without asking the provider again.
    private readonly Dictionary<string, (IReadOnlyList<StrikeQuote> Quotes, decimal Spot, string Label, bool Bullish)> _estCache = new();

    // With a fixed move on and both drawings present: a P-Line at spot ± ΔS (above for a CALL, below for a PUT) from the candle just
    // clicked. It replaces a hand-placed P-Line (only one exists) and is only a marker: the estimate keeps using the fixed move.
    private async Task DrawMoveLineAsync(bool right)
    {
        if (_deltaSpot is not { } dS || _formedPick == null || _formingPick == null || _web.CoreWebView2 == null) return;
        var spot = right ? _rightSpot : _leftSpot;
        if (spot <= 0) return;
        var bullish = right ? _formingPick.Value.Bullish : _formedPick.Value.Bullish;
        var minute = right ? _formingPick.Value.Minute : _formedPick.Value.Minute;
        var price = spot + (bullish ? dS : -dS);
        _targetPrice = null;
        _moveLineActive = true;
        _moveLinePrice = price;
        _moveLineFromRight = right;
        _targetCrossed = _estFrozen = false; // a new line: the calculation starts again
        StartPnl(right);
        RebuildEstimateBlocks();
        _estFrozen = true; // from now on the numbers do not change // the calculations now reference the 2nd click: the target is this line's price for BOTH drawings
        await PushEstimatesAsync();
        await _web.CoreWebView2.ExecuteScriptAsync(
            $"detailDrawMovePLine({ChartPanel.FakeUtcEpochSeconds(minute)}, {price.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {(bullish ? "true" : "false")});");
        UpdateAnalysisStatus();
    }

    private async Task ClearMoveLineAsync()
    {
        if (!_moveLineActive) return;
        _moveLineActive = false;
        _targetCrossed = _estFrozen = false;
        StopPnl();
        if (_web.CoreWebView2 != null && _pageReady?.Task.IsCompletedSuccessfully == true)
        {
            await _web.CoreWebView2.ExecuteScriptAsync("detailClearMovePLine();");
            RebuildEstimateBlocks(); // back to each drawing's own ΔS
            await PushEstimatesAsync();
        }
    }

    // The quick buttons: set (or clear with null) the fixed move and recalculate. With no drawing yet, the candle forming gets one
    // right away (its leg from its color), so pressing the button already shows the numbers.
    public async void SetDeltaSpot(decimal? move)
    {
        _deltaSpot = move;
        _estFrozen = false; // another move: the 2nd click numbers are recalculated
        try
        {
            if (!move.HasValue) await ClearMoveLineAsync();
            await RefreshPickAsync(right: false);
            await RefreshPickAsync(right: true);
            if (move.HasValue && _moveLineActive) await DrawMoveLineAsync(_moveLineFromRight); // .50 <-> 1.00: the line moves to the new distance
            else if (move.HasValue && _formedPick != null && _formingPick != null) await DrawMoveLineAsync(right: true); // armed again with both drawings on
            await PushEstimatesAsync();
        }
        catch { /* diagnostics window */ }
        UpdateAnalysisStatus();
    }
    private readonly Dictionary<string, object> _estimateBlocks = new(); // page slot -> block of the estimate box

    // The target changed (a P-Line placed or deleted in this window): the picks follow its leg and get re-estimated.
    private async Task ApplyTargetAsync(decimal? price, bool bullish)
    {
        _targetCrossed = _estFrozen = false; // another target: the calculation starts again
        StopPnl();
        _targetPrice = price;
        _targetBullish = bullish;
        try
        {
            if (price.HasValue && _deltaSpot == null)
            {
                if (_formedPick is { } l) _formedPick = (l.Minute, bullish);
                if (_formingPick is { } r) _formingPick = (r.Minute, bullish, r.Live);
            }
            await RefreshPickAsync(right: false);
            await RefreshPickAsync(right: true);
            if (price.HasValue && _formingPick != null) StartPnl(fromRight: true); // hand-placed P-Line: the path starts from the right drawing
            await PushEstimatesAsync();
        }
        catch { /* diagnostics window */ }
        UpdateAnalysisStatus();
    }

    // ---- The analysis bar (Simulator only): P-Line + the quick .50 / 1.00 moves, in a strip above the chart ----
    private Panel? _analysisBar;
    private Button? _btnPLine, _btnMove05, _btnMove10, _btnCls, _btnP3;
    private Label? _lblAnalysis;
    private const int AnalysisBarHeight = 30;

    private void BuildAnalysisBar()
    {
        _analysisBar = new Panel { Dock = DockStyle.Top, Height = AnalysisBarHeight, BackColor = Color.FromArgb(19, 23, 34), Visible = false };
        Button MakeButton(string text, int x, int w)
        {
            var b = new Button { Text = text, Location = new Point(x, 3), Size = new Size(w, 24), FlatStyle = FlatStyle.Flat,
                ForeColor = Color.White, BackColor = Color.FromArgb(40, 46, 62), UseVisualStyleBackColor = false };
            b.FlatAppearance.BorderColor = Color.DimGray;
            _analysisBar.Controls.Add(b);
            return b;
        }
        _btnPLine = MakeButton("P-Line", 4, 62);
        _btnMove05 = MakeButton(".50", 70, 46);
        _btnMove10 = MakeButton("1.00", 120, 46);
        _btnCls = MakeButton("Cls", 170, 38);
        _btnP3 = MakeButton("P3", 212, 38);
        _lblAnalysis = new Label { AutoSize = true, Location = new Point(256, 8), ForeColor = Color.Silver, Font = new Font("Segoe UI", 8F), Text = "Sin objetivo" };
        _analysisBar.Controls.Add(_lblAnalysis);

        // P-Line: one price line on THIS chart = the price target. Above the last price -> CALL, below -> PUT.
        _btnPLine.Click += async (s, e) =>
        {
            if (_web.CoreWebView2 == null || _pageReady?.Task.IsCompletedSuccessfully != true) return;
            var on = await _web.CoreWebView2.ExecuteScriptAsync("togglePLine();") == "true";
            SetButtonLit(_btnPLine, on);
        };
        // .50 / 1.00: a fixed spot move; they toggle and replace each other; the calculation is immediate.
        _btnMove05.Click += (s, e) => PressMove(0.50m);
        _btnMove10.Click += (s, e) => PressMove(1.00m);
        _btnCls.Click += async (s, e) => await ClearAllAsync();
        // P3: the next click on a candle is the END of the PnL path that started at the 2nd click.
        _btnP3.Click += (s, e) =>
        {
            if (_p3Armed) { _p3Armed = false; SetButtonLit(_btnP3, false); _p3Note = null; UpdateAnalysisStatus(); return; }
            if (_pnlEntry == null) { _p3Note = "P3: primero el 2.º click"; UpdateAnalysisStatus(); return; }
            _p3Armed = true; SetButtonLit(_btnP3, true);
            _p3Note = "P3: click en la vela final";
            UpdateAnalysisStatus();
        };
    }

    private void SetButtonLit(Button? b, bool on)
    {
        if (b == null) return;
        b.BackColor = on ? Color.MediumPurple : Color.FromArgb(40, 46, 62);
    }

    private void SetMoveButtons(decimal? move)
    {
        SetButtonLit(_btnMove05, move == 0.50m);
        SetButtonLit(_btnMove10, move == 1.00m);
    }

    private void PressMove(decimal value)
    {
        var next = _deltaSpot == value ? (decimal?)null : value;
        SetMoveButtons(next);
        SetDeltaSpot(next);
        UpdateAnalysisStatus();
    }

    private void UpdateAnalysisStatus()
    {
        if (_lblAnalysis == null || IsDisposed) return;
        _lblAnalysis.Text = (_deltaSpot is { } move ? $"ΔS fijo +{move:0.00}"
            : _targetPrice is { } target ? $"Objetivo {target:F2} · {(_targetBullish ? "CALL" : "PUT")}"
            : "Sin objetivo")
            + (_p3Note != null ? " · " + _p3Note
               : _p3Minute is { } p3 ? $" · P3 {TimeZoneInfo.ConvertTimeFromUtc(p3, EasternZone).ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture)}{(_p3Live ? " (en vivo)" : string.Empty)}" : string.Empty);
    }

    // Called by the Simulator when it opens this window: shows the bar (the window grows to hold it) and gives the position sizing
    // the estimate needs (contracts the budget buys at a given ask).
    public void EnableAnalysisBar(Func<decimal, int> contractsFor)
    {
        ContractsFor = contractsFor;
        if (_analysisBar == null || _analysisBar.Visible) return;
        _analysisBar.Visible = true;
        ClientSize = new Size(ClientSize.Width, ClientSize.Height + AnalysisBarHeight);
        _deltaSpot = DefaultMove; // .50 is armed from the start: nothing is calculated until the 2nd click
        SetMoveButtons(DefaultMove);
        UpdateAnalysisStatus();
    }

    private const decimal DefaultMove = 0.50m;

    private Button _btnGraphCall = null!, _btnGraphPut = null!;
    private bool? _graphArmed; // true = Call, false = Put: the next candle click is the start of that graph
    private Action<DateTime, bool>? _graphRequested; // (minute start UTC, calls)

    private Button MakeGraphButton(string text, Color color, bool calls)
    {
        var b = new Button { Text = text, Dock = DockStyle.Left, Width = 80, FlatStyle = FlatStyle.Flat, Visible = false,
            ForeColor = Color.White, BackColor = color, UseVisualStyleBackColor = false, Font = new Font("Segoe UI", 8F, FontStyle.Bold) };
        b.FlatAppearance.BorderColor = Color.DimGray;
        b.Click += (s, e) => ArmGraph(_graphArmed == calls ? null : calls);
        return b;
    }

    // The armed button gets a thick gold border; pressing it again disarms.
    private void ArmGraph(bool? calls)
    {
        _graphArmed = calls;
        foreach (var (button, side) in new[] { (_btnGraphCall, true), (_btnGraphPut, false) })
        {
            button.FlatAppearance.BorderColor = calls == side ? Color.Gold : Color.DimGray;
            button.FlatAppearance.BorderSize = calls == side ? 3 : 1;
        }
    }

    public void EnableStrikeGraphs(Action<DateTime, bool> onRequested)
    {
        _graphRequested = onRequested;
        _btnGraphCall.Visible = _btnGraphPut.Visible = true;
    }

    // A new day was loaded: forget the target, the fixed move and what was drawn from them.
    public async void ResetAnalysis()
    {
        _targetPrice = null;
        _targetCrossed = _estFrozen = false;
        StopPnl();
        _deltaSpot = _analysisBar?.Visible == true ? DefaultMove : (decimal?)null; // a new day: back to the default, .50 armed
        SetMoveButtons(_deltaSpot);
        SetButtonLit(_btnPLine, false);
        try
        {
            if (_web.CoreWebView2 != null && _pageReady?.Task.IsCompletedSuccessfully == true)
                await _web.CoreWebView2.ExecuteScriptAsync("clearPLines();");
            _moveLineActive = false;
            await ClearPickAsync();
        }
        catch { /* diagnostics window */ }
        UpdateAnalysisStatus();
    }

    // The strikes the LEFT drawing shows: the RIGHT one repeats them (same side, same strikes) so the same options can be compared.
    private IReadOnlyList<decimal>? _leftStrikes;
    // Two independent drawings that coexist, at the LEFT and RIGHT edge: the first formed candle clicked goes LEFT; the RIGHT one is the
    // live drawing of the candle still forming (follows the newest forming minute) or, when a second formed candle is clicked, that
    // candle (it takes the place of the live one). With both holding formed candles, a new click replaces the older. Neither goes away
    // by itself: a click on the same candle toggles it off. (Page slots: "formed" = left, "forming" = right.)
    private (DateTime Minute, bool Bullish)? _formedPick;                  // LEFT
    private (DateTime Minute, bool Bullish, bool Live)? _formingPick;      // RIGHT (Live = follows the forming candle)
    private DateTime _formedSetAt = DateTime.MinValue, _formingSetAt = DateTime.MinValue;
    private DateTime _lastPickRefreshUtc = DateTime.MinValue;
    private bool _pickBusy;
    private bool _sawForming;                   // the candle on screen was seen forming: when it ends, follow the next one
    private double? _parentBarSpacing;
    private Func<DateTime>? _getClockUtc;       // "now" of the data (last tick / replay clock), for the seconds of the forming minute
    private MinuteBucketState _lastState = MinuteBucketState.Closed;
    private int _lastMinuteCount;
    private string _lastOverlay = string.Empty; // last header text sent into the chart
    private const double CandlesShareOfWidth = 0.8; // fallback only: 15 candles take this share of the plot width
    private const double PriceAxisWidthPx = 60;
    // The window is half as wide as it used to be (760 px), but the first candle stays where it was: 20 % of
    // the OLD plot width from the left edge, in pixels — now about 44 % of the narrower plot.
    private const int OldClientWidth = 760;
    private const int ClientWidth = 380;
    private const double FirstCandleXPx = 0.2 * (OldClientWidth - PriceAxisWidthPx);

    // The title bar is turquoise (white text) so this window is told apart at a glance on the monitors. Windows 11 paints it whether
    // the window is active or not; on an older Windows the call is ignored and the bar stays as it is.
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            var caption = 0x00A9B800; // COLORREF 0x00BBGGRR of #00B8A9
            var text = 0x00FFFFFF;
            DwmSetWindowAttribute(Handle, 35, ref caption, sizeof(int)); // DWMWA_CAPTION_COLOR
            DwmSetWindowAttribute(Handle, 36, ref text, sizeof(int));    // DWMWA_TEXT_COLOR
        }
        catch { /* no dwmapi: keep the normal title bar */ }
    }

    // panelHeight: the height of the 15m panel it came from, so both charts have the same vertical size.
    public CandleDetailForm(string symbol, int panelHeight)
    {
        _symbol = symbol;
        Text = $"{symbol} — velas de 1 min";
        ClientSize = new Size(ClientWidth, Math.Max(280, panelHeight + 30));
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(19, 23, 34);

        var resetButton = new Button
        {
            Text = "Restablecer vista", Dock = DockStyle.Left, Width = 130, FlatStyle = FlatStyle.Flat,
            ForeColor = Color.White, BackColor = Color.FromArgb(40, 46, 62), UseVisualStyleBackColor = false
        };
        resetButton.FlatAppearance.BorderColor = Color.DimGray;
        resetButton.Click += async (s, e) =>
        {
            if (_web.CoreWebView2 != null) await _web.CoreWebView2.ExecuteScriptAsync("detailResetView();");
        };
        // "Ahora": jump to the newest candle (only when the window shows every candle from a formed one on).
        _btnNow = new Button
        {
            Text = "Ahora", Dock = DockStyle.Left, Width = 60, FlatStyle = FlatStyle.Flat, Visible = false,
            ForeColor = Color.White, BackColor = Color.FromArgb(40, 46, 62), UseVisualStyleBackColor = false
        };
        _btnNow.FlatAppearance.BorderColor = Color.DimGray;
        _btnNow.Click += async (s, e) =>
        {
            if (_web.CoreWebView2 != null) await _web.CoreWebView2.ExecuteScriptAsync("detailGoLatest();");
        };
        var topBar = new Panel { Dock = DockStyle.Top, Height = 26, BackColor = Color.FromArgb(19, 23, 34) };
        topBar.Controls.Add(_btnNow);   // added first: docks after the reset button (the last one added docks first)
        topBar.Controls.Add(resetButton);
        // "Graph Call" / "Graph Put" (hidden until a host enables them): arm the button, then click the 1-minute candle the graph starts at.
        _btnGraphCall = MakeGraphButton("Graph Call", Color.DarkGreen, calls: true);
        _btnGraphPut = MakeGraphButton("Graph Put", Color.Firebrick, calls: false);
        topBar.Controls.Add(_btnGraphPut); // the last one added docks first: reset, Ahora, Graph Call, Graph Put
        topBar.Controls.Add(_btnGraphCall);
        topBar.Controls.SetChildIndex(_btnGraphPut, 0);
        topBar.Controls.SetChildIndex(_btnGraphCall, 1);
        BuildAnalysisBar();
        Controls.Add(_web);
        Controls.Add(_analysisBar!);   // below the top bar, above the chart (hidden until the Simulator enables it)
        Controls.Add(topBar);

        _redrawTimer.Tick += async (s, e) =>
        {
            if (_dirty && _following) await RedrawAsync();
            else UpdateTitle(); // the seconds of the forming minute move even when no data changed
            // the strikes of the minute still forming follow the live quotes (about once a second); once that minute is over they stay as they were
            // The forming drawing FOLLOWS the newest forming candle: every second it takes the live chain and the minute now forming,
            // minute after minute (and into the next 15-minute candle), until it is deleted or toggled off. It only stops while nothing is forming.
            if (_formingPick is { Live: true } && _lastState == MinuteBucketState.Forming && (DateTime.UtcNow - _lastPickRefreshUtc).TotalSeconds >= 1)
                await RefreshPickAsync(right: true);
        };
        FormClosed += (s, e) => { _redrawTimer.Stop(); _redrawTimer.Dispose(); };
    }

    // Targets a 15-minute bucket. getMinutes(startUtc, endUtc) returns the 1-minute candles of the range;
    // getState says whether the bucket is still forming. freezeWhenClosed: stop following once it is over
    // (the live case); the Simulator keeps following because its clock can be rewound.
    // ---- Docking: the window sits against the right edge of its parent (see WindowDocking) ----
    private Form? _dockParent;
    private Func<int>? _dockTopAlign;
    private Point? _lastDocked;
    private Func<Point>? _dockOver; // screen point of the window's top-left when it goes OVER the parent instead of beside it

    // The window goes on top of the parent, its top-left at overScreenPoint() (the Charts tab: panel 1, just below its trend words);
    // as with DockToRightOf it follows the parent while it stays where it was put.
    public void DockOver(Form parent, Func<Point> overScreenPoint)
    {
        _dockOver = overScreenPoint;
        DockToRightOf(parent, () => overScreenPoint().Y);
    }

    // First docking, before the window is shown: top aligned with topAlignScreenY() (the chart panel on screen),
    // and from then on it follows the parent while it stays where it was put.
    public void DockToRightOf(Form parent, Func<int> topAlignScreenY)
    {
        _dockParent = parent;
        _dockTopAlign = topAlignScreenY;
        parent.LocationChanged += OnParentMoved;
        parent.SizeChanged += OnParentMoved;
        FormClosed += (s, e) => { parent.LocationChanged -= OnParentMoved; parent.SizeChanged -= OnParentMoved; };
        Redock();
    }

    // Another double click: re-dock only if the user has not dragged the window somewhere else.
    public void DockIfStillDocked()
    {
        if (_dockParent != null && (_lastDocked == null || Location == _lastDocked)) Redock();
    }

    private void OnParentMoved(object? sender, EventArgs e) => DockIfStillDocked();

    private void Redock()
    {
        if (_dockParent == null || _dockParent.IsDisposed || _dockParent.WindowState == FormWindowState.Minimized) return;
        var area = Screen.FromControl(_dockParent).WorkingArea;
        var topY = _dockTopAlign?.Invoke() ?? _dockParent.Top;
        var target = _dockOver is { } over
            ? new Point(Math.Max(area.Left, over().X), Math.Max(area.Top, over().Y))
            : WindowDocking.ComputeDockedLocation(_dockParent.Bounds, Size, area, topY);
        Location = target;
        _lastDocked = target;
    }

    public async Task ShowBucketAsync(DateTime bucketStartUtc, Func<DateTime, DateTime, List<CandleData>> getMinutes,
        Func<DateTime, MinuteBucketState> getState, bool freezeWhenClosed, double? priceMin, double? priceMax, double? parentBarSpacing, Func<DateTime> getClockUtc, string? linesJson)
    {
        _getClockUtc = getClockUtc;
        _bucketStartUtc = bucketStartUtc;
        _firstBucketStartUtc = bucketStartUtc;
        _getMinutes = getMinutes;
        _getState = getState;
        _freezeWhenClosed = freezeWhenClosed;
        _following = true;
        _sawForming = false;
        _parentBarSpacing = parentBarSpacing;
        _lastJson = string.Empty;

        // A formed candle: from it on, up to the 15-minute candle that holds "now" (never past the end of that session day).
        var latest = bucketStartUtc;
        if (getState(bucketStartUtc) == MinuteBucketState.Closed)
        {
            var et = TimeZoneInfo.ConvertTimeFromUtc(bucketStartUtc, EasternZone);
            var lastOfDay = TimeZoneInfo.ConvertTimeToUtc(et.Date.AddHours(16), EasternZone).AddMinutes(-15);
            var steps = (int)Math.Floor((getClockUtc() - bucketStartUtc).TotalMinutes / 15);
            latest = bucketStartUtc.AddMinutes(15 * Math.Max(steps, 0));
            if (latest > lastOfDay) latest = lastOfDay;
            if (latest < bucketStartUtc) latest = bucketStartUtc;
        }
        var extend = latest > bucketStartUtc;

        await EnsurePageAsync();
        await ClearPickAsync(); // a new target: the strikes picked on the previous one go away

        // New target: lay the view out once — a fixed bar width (15 candles take ~80 % of the plot), the
        // price axis over the same span the 15m chart shows. Redraws then leave the view alone.
        // Each 1-minute candle gets the SAME width in pixels as the 15-minute candle it belongs to (the
        // parent chart's bar width at its current zoom). Only without it (unknown) is a width derived from
        // this window's size.
        // Extended: the price axis follows what is on screen (the clicked candle's range would clip the later ones).
        await ConfigureViewAsync(extend ? null : priceMin, extend ? null : priceMax);
        _extendedMode = extend;
        if (_btnNow != null) _btnNow.Visible = extend;
        if (extend)
        {
            var starts = new List<long>();
            for (var s = bucketStartUtc.AddMinutes(15); s <= latest; s = s.AddMinutes(15)) starts.Add(ChartPanel.FakeUtcEpochSeconds(s));
            await _web.CoreWebView2.ExecuteScriptAsync($"detailExtendStarts({JsonSerializer.Serialize(starts)});");
            _bucketStartUtc = latest; // followed like any candle that is now forming (or closed): the view stays on the clicked one
        }
        await _web.CoreWebView2.ExecuteScriptAsync($"detailSetLines({(string.IsNullOrWhiteSpace(linesJson) ? "[]" : linesJson)});");
        _pendingViewReset = true;

        await RedrawAsync();
        _redrawTimer.Start();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    private async Task ConfigureViewAsync(double? priceMin, double? priceMax)
    {
        var plotWidth = Math.Max(200, _web.Width - PriceAxisWidthPx);
        var barSpacing = _parentBarSpacing is > 0 ? _parentBarSpacing.Value : plotWidth * CandlesShareOfWidth / 15.0;
        var viewJson = JsonSerializer.Serialize(new { barSpacing, priceMin, priceMax, bucketStart = ChartPanel.FakeUtcEpochSeconds(_bucketStartUtc), firstCandlePx = FirstCandleXPx });
        await _web.CoreWebView2.ExecuteScriptAsync($"configureDetailView({viewJson});");
    }

    // The candle being followed has just ended: the window moves on to the next 15-minute candle (now forming);
    // the one it showed stays behind as a formed candle. Only inside the regular session (last candle 15:45).
    private async Task<bool> AdvanceToNextBucketAsync()
    {
        var next = _bucketStartUtc.AddMinutes(15);
        if (TimeZoneInfo.ConvertTimeFromUtc(next, EasternZone).TimeOfDay >= new TimeSpan(16, 0, 0)) return false;
        _bucketStartUtc = next;
        _sawForming = false;
        _lastJson = string.Empty;
        _lastOverlay = string.Empty;
        _following = true;
        // The candles already drawn stay (formed, to the left, a gray line marks the boundary); the view scrolls to the new one.
        await _web.CoreWebView2.ExecuteScriptAsync($"detailAdvanceBucket({ChartPanel.FakeUtcEpochSeconds(next)});");
        _pendingViewReset = false;
        return true;
    }

    private async void OnPageMessage(object? sender, Microsoft.Web.WebView2.Core.CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            var msgType = root.TryGetProperty("type", out var msgTypeEl) ? msgTypeEl.GetString() : null;
            if (msgType == "pline_add")
            {
                if (root.TryGetProperty("price", out var plPrice) && plPrice.TryGetDecimal(out var linePrice))
                    _pLines?.Add(linePrice, root.TryGetProperty("direction", out var plDir) ? plDir.GetString() ?? "above" : "above");
                return;
            }
            if (msgType == "pline_delete")
            {
                if (!root.TryGetProperty("price", out var delPrice) || !delPrice.TryGetDecimal(out var gone)) return;
                if (_moveLineActive && Math.Abs(gone - _moveLinePrice) < 0.005m) { _moveLineActive = false; await ApplyTargetAsync(null, false); }
                else _pLines?.Remove(gone);
                return;
            }
            if (msgType == "pline_placed") { SetButtonLit(_btnPLine, false); return; }
            if (root.TryGetProperty("type", out var p3Type) && p3Type.GetString() == "detail_p3_deleted")
            {
                // P3 deleted (the page already removed its arrow and line): the path goes back to run live from the 2nd click.
                _p3Minute = null; _p3Live = false; _p3Note = null;
                _p3Range.Clear(); _p3Final.Clear();
                foreach (var (k, v) in _pnlStart) { _pnlRange[k] = (v, v); _pnlNow[k] = v; }
                UpdateAnalysisStatus();
                await RefreshPickAsync(right: true);
                return;
            }
            if (root.TryGetProperty("type", out var delType) && delType.GetString() == "detail_strikes_deleted")
            {
                // Delete on a selected drawing: the page already removed it — forget its pick so a new double click starts fresh.
                var slot = root.TryGetProperty("slot", out var slotEl) ? slotEl.GetString() : null;
                if (slot == "forming") { _formingPick = null; _estimateBlocks.Remove("forming"); _estCache.Remove("forming"); }
                else if (slot == "formed") { _formedPick = null; _leftStrikes = null; _estimateBlocks.Remove("formed"); _estCache.Remove("formed"); }
                await ClearMoveLineAsync(); // the line needs both drawings
                await PushEstimatesAsync();
                return;
            }
            if (!root.TryGetProperty("type", out var type) || type.GetString() != "detail_minute_click") return;
            if (StrikeProvider == null || !root.TryGetProperty("time", out var tEl) || !tEl.TryGetInt64(out var seconds)) return;
            var minute = ChartPanel.UtcFromFakeEpochSeconds(seconds);
            var forming = IsMinuteForming(minute);
            if (_graphArmed is { } graphCalls)
            {
                // this click only picks the start of the graph: the strike drawings are left as they are
                ArmGraph(null);
                _graphRequested?.Invoke(minute, graphCalls);
                return;
            }
            if (_p3Armed) { await HandleP3ClickAsync(minute, forming, seconds); return; }
            _targetCrossed = _estFrozen = false; // a new selection: the calculation starts again
            StopPnl();
            _askPctFixed.Clear();
            _askAtClick.Clear();
            bool? up = root.TryGetProperty("up", out var upEl) && (upEl.ValueKind == JsonValueKind.True || upEl.ValueKind == JsonValueKind.False)
                ? upEl.GetBoolean() : (bool?)null; // null = doji
            if (_targetPrice.HasValue && _deltaSpot == null) up = _targetBullish; // with a price target the leg is the target's, whatever the candle's color

            if (forming)
            {
                // The candle still forming: its live drawing takes the RIGHT edge (replacing a second formed candle that was there);
                // a click on it while it is live turns it off.
                if (_formingPick is { Live: true }) { await ClearPickAsync("forming"); return; }
                if (up == null) return;
                _formingPick = (minute, up.Value, true);
                _formingClickMinute = minute;
                _formingSetAt = DateTime.UtcNow;
                await RefreshPickAsync(right: true);
                await DrawMoveLineAsync(right: true);
                return;
            }

            // A candle that had already closed: the same candle again turns its drawing off.
            if (_formedPick is { } left && left.Minute == minute) { await ClearPickAsync("formed"); return; }
            if (_formingPick is { Live: false } right && right.Minute == minute) { await ClearPickAsync("forming"); return; }
            if (up == null) return; // a doji has no direction: nothing to draw

            // Where it goes: LEFT if free; otherwise RIGHT (over the live drawing or when free); with both holding formed candles, over the older.
            bool toLeft;
            if (_formedPick == null) toLeft = true;
            else if (_formingPick == null || _formingPick.Value.Live) toLeft = false;
            else toLeft = _formedSetAt <= _formingSetAt;
            if (toLeft)
            {
                _formedPick = (minute, up.Value);
                _formedSetAt = DateTime.UtcNow;
                await RefreshPickAsync(right: false);
                if (_formingPick != null) await RefreshPickAsync(right: true); // the right drawing repeats the strikes of this new left one
                await DrawMoveLineAsync(right: false);
            }
            else
            {
                _formingPick = (minute, up.Value, false);
                _formingClickMinute = minute;
                _formingSetAt = DateTime.UtcNow;
                await RefreshPickAsync(right: true);
                await DrawMoveLineAsync(right: true);
            }
        }
        catch { /* diagnostics window */ }
    }

    // Is this minute the one still being formed (the last candle of a candle that is still forming)?
    private bool IsMinuteForming(DateTime minute) =>
        _lastState == MinuteBucketState.Forming && _getClockUtc != null && MinuteCandleStore.MinuteStart(_getClockUtc()) == minute;

    // right: the drawing at the RIGHT edge (page slot "forming"); otherwise the LEFT one (page slot "formed").
    private async Task RefreshPickAsync(bool right)
    {
        (DateTime Minute, bool Bullish, bool Live)? pickOrNull = right
            ? _formingPick
            : (_formedPick is { } l ? (l.Minute, l.Bullish, false) : null);
        if (pickOrNull is not { } pick || StrikeProvider == null || _pickBusy || _web.CoreWebView2 == null) return;
        _pickBusy = true;
        try
        {
            if (right) _lastPickRefreshUtc = DateTime.UtcNow;
            // The live drawing asks for the live chain and always targets the minute now forming (the side — calls or puts — stays the
            // one chosen at the click); with nothing forming it keeps its last values. A formed candle's drawing asks for its last second.
            var live = right && pick.Live && _lastState == MinuteBucketState.Forming && _getClockUtc != null;
            if (live)
            {
                pick = (MinuteCandleStore.MinuteStart(_getClockUtc!()), pick.Bullish, true);
                _formingPick = pick;
            }
            // With a LEFT drawing on, the RIGHT one shows the same strikes and the same side as the LEFT one.
            IReadOnlyList<decimal>? anchor = right && _formedPick != null && _leftStrikes is { Count: > 0 } ? _leftStrikes : null;
            if (anchor != null) pick = (pick.Minute, _formedPick!.Value.Bullish, pick.Live);
            var result = StrikeProvider(pick.Minute, pick.Bullish, live, anchor);
            var quotes = result?.Quotes ?? Array.Empty<StrikeQuote>();
            if (result != null) { if (right) _rightSpot = result.Spot; else _leftSpot = result.Spot; }
            if (!right) _leftStrikes = quotes.Count > 0 ? quotes.Select(q => q.Strike).ToList() : null;
            if (right && _estCache.TryGetValue("formed", out var leftC) && _formedPick != null)
                foreach (var q in quotes)
                    if (!_askPctFixed.ContainsKey(q.Strike) && q.Ask > 0 && leftC.Quotes.FirstOrDefault(x => x.Strike == q.Strike) is { Ask: > 0 } lq)
                    {
                        _askPctFixed[q.Strike] = (q.Ask - lq.Ask) / lq.Ask * 100m;
                        _askAtClick[q.Strike] = q.Ask;
                    }
            // PnL% path (right drawing only, while a target line exists): worst / best % reached so far; frozen once the target is crossed.
            if (right && _pnlEntry != null && !P3Fixed && (!_targetCrossed || _p3Live))
                foreach (var q in quotes)
                    if (_pnlEntry.TryGetValue(q.Strike, out var entryAsk) && q.Bid > 0)
                    {
                        var p = PnlPercent(entryAsk, q.Bid);
                        _pnlNow[q.Strike] = p;
                        _pnlRange[q.Strike] = _pnlRange.TryGetValue(q.Strike, out var r) ? (Math.Min(r.Min, p), Math.Max(r.Max, p)) : (p, p);
                    }
            var shownRange = P3Fixed ? _p3Range : _pnlRange;
            var shownNow = P3Fixed ? _p3Final : _pnlNow;
            var payload = new
            {
                slot = right ? "forming" : "formed",
                minute = ChartPanel.FakeUtcEpochSeconds(pick.Minute),
                markerMinute = ChartPanel.FakeUtcEpochSeconds(right && _formingClickMinute != default ? _formingClickMinute : pick.Minute),
                bullish = pick.Bullish,
                label = TimeZoneInfo.ConvertTimeFromUtc(pick.Minute, EasternZone).ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture),
                note = quotes.Count == 0 ? (result?.Note ?? "sin datos de opciones") : null,
                lines = quotes.Select(q => new
                {
                    strike = q.Strike, bid = q.Bid, ask = q.Ask,
                    askAtClick = right && _askAtClick.TryGetValue(q.Strike, out var aa) ? (decimal?)aa : null,
                    askPct = right && _askPctFixed.TryGetValue(q.Strike, out var ap) ? (decimal?)ap : null,
                    pnlMin = right && _pnlEntry != null && shownRange.TryGetValue(q.Strike, out var pr) ? (decimal?)pr.Min : null,
                    pnlNow = right && _pnlEntry != null && shownNow.TryGetValue(q.Strike, out var pn) ? (decimal?)pn : null,
                    pnlMax = right && _pnlEntry != null && shownRange.TryGetValue(q.Strike, out var pr2) ? (decimal?)pr2.Max : null
                })
            };
            await _web.CoreWebView2.ExecuteScriptAsync($"detailSetStrikes({JsonSerializer.Serialize(payload)});");

            // The estimate box is rebuilt from what each drawing last showed.
            var slotKey = right ? "forming" : "formed";
            if (!_targetCrossed && !_estFrozen) _estCache[slotKey] = (quotes, result?.Spot ?? 0m, (string)payload.label, pick.Bullish);
            if (live && !_targetCrossed && SpotCrossedTarget(result?.Spot ?? 0m))
            {
                _targetCrossed = true; // this refresh is the last one that calculates
                _targetCrossedAtUtc = _getClockUtc?.Invoke() ?? DateTime.UtcNow;
            }
            RebuildEstimateBlocks();
            await PushEstimatesAsync();
        }
        catch { /* diagnostics window */ }
        finally { _pickBusy = false; }
    }

    // One block per drawing. The move each is calculated with:
    //  - fixed move (.50 / 1.00): ONLY the drawing of the 2nd click (when the move line is shown) is calculated, with ΔS from its own
    //    spot; the 1st click calculates nothing;
    //  - a hand-placed P-Line: distance from each drawing's spot to its price.
    private void RebuildEstimateBlocks()
    {
        _estimateBlocks.Clear();
        if (ContractsFor == null) return;
        foreach (var (slotKey, c) in _estCache)
        {
            if (c.Quotes.Count == 0 || c.Spot <= 0) continue;
            if (slotKey == "formed" ? _formedPick == null : _formingPick == null) continue;
            decimal? move = _deltaSpot is { } fixedMove
                ? (_moveLineActive && slotKey == (_moveLineFromRight ? "forming" : "formed") ? fixedMove : (decimal?)null)
                : (_targetPrice is { } tp ? TargetEstimator.MoveToTarget(c.Spot, tp, c.Bullish) : null);
            if (move is not { } dS) continue;
            var estimates = TargetEstimator.Compute(c.Quotes, dS, ContractsFor);
            _estimateBlocks[slotKey] = new
            {
                label = $"{c.Label} · {(c.Bullish ? "CALL" : "PUT")} · spot {c.Spot:F2} · ΔS {dS:+0.00;-0.00}" +
                        (_estFrozen && !_targetCrossed ? " · fijo (2.º click)" : string.Empty) +
                        (_targetCrossed ? $" · ✔ objetivo alcanzado {TimeZoneInfo.ConvertTimeFromUtc(_targetCrossedAtUtc, EasternZone).ToString("h:mm:ss tt", System.Globalization.CultureInfo.InvariantCulture)}" : string.Empty),
                rows = estimates.Select(e => new
                {
                    strike = e.Strike.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
                    exitText = e.ExitBid.ToString("F2", System.Globalization.CultureInfo.InvariantCulture),
                    contracts = e.Contracts,
                    netText = (e.Net >= 0 ? "+$" : "-$") + Math.Abs(e.Net).ToString("N0", System.Globalization.CultureInfo.InvariantCulture),
                    beText = "+" + e.BreakEvenMove.ToString("F2", System.Globalization.CultureInfo.InvariantCulture),
                    best = e.Best,
                    ok = e.Reaches2xBreakEven
                }).ToList()
            };
        }
    }

    // The estimate box: header with the target and the budget, then the left drawing's block and the right one's.
    private async Task PushEstimatesAsync()
    {
        if (_web.CoreWebView2 == null || _pageReady?.Task.IsCompletedSuccessfully != true) return;
        if ((_targetPrice == null && _deltaSpot == null) || _estimateBlocks.Count == 0)
        {
            await _web.CoreWebView2.ExecuteScriptAsync("detailSetEstimates(null);");
            return;
        }
        var blocks = new List<object>();
        if (_estimateBlocks.TryGetValue("formed", out var left) && _formedPick != null) blocks.Add(left);
        if (_estimateBlocks.TryGetValue("forming", out var right) && _formingPick != null) blocks.Add(right);
        var headerLead = _deltaSpot is { } fixedMove
            ? $"ΔS fijo +{fixedMove:0.00} · objetivo {_moveLinePrice:F2} (2.º click)"
            : $"Objetivo {_targetPrice!.Value:F2} · {(_targetBullish ? "CALL" : "PUT")}";
        var bullishLeg = _formedPick?.Bullish ?? _formingPick?.Bullish ?? true; // both drawings share the side: a CALL box goes to the bottom, a PUT one to the top
        var payload = new { header = $"{headerLead} · neto tras comisión 1.30/contr.", leg = bullishLeg ? "call" : "put", blocks };
        await _web.CoreWebView2.ExecuteScriptAsync($"detailSetEstimates({JsonSerializer.Serialize(payload)});");
    }

    // slot: "formed" | "forming" | null (both).
    // Cls: wipes everything drawn on this chart (P-Lines, strike drawings, arrows, estimates, PnL path) and leaves only the candles.
    // The fixed move chosen (.50 / 1.00) stays armed.
    private async Task ClearAllAsync()
    {
        try
        {
            _targetPrice = null;
            _targetCrossed = _estFrozen = false;
            StopPnl();
            _askPctFixed.Clear();
            _askAtClick.Clear();
            SetButtonLit(_btnPLine, false);
            _moveLineActive = false;
            _newestPLine = null;
            _pLines?.Clear(); // deleted here = deleted on every chart
            if (_web.CoreWebView2 != null && _pageReady?.Task.IsCompletedSuccessfully == true)
                await _web.CoreWebView2.ExecuteScriptAsync("clearPLines();");
            await ClearPickAsync();
        }
        catch { /* diagnostics window */ }
        UpdateAnalysisStatus();
    }

    private async Task ClearPickAsync(string? slot = null)
    {
        if (slot != "forming") { _formedPick = null; _leftStrikes = null; _estimateBlocks.Remove("formed"); _estCache.Remove("formed"); }
        if (slot != "formed") { _formingPick = null; _estimateBlocks.Remove("forming"); _estCache.Remove("forming"); }
        await ClearMoveLineAsync(); // the line needs both drawings
        if (_web.CoreWebView2 != null && _pageReady?.Task.IsCompletedSuccessfully == true)
            await _web.CoreWebView2.ExecuteScriptAsync(slot == null ? "detailClearStrikes();" : $"detailClearStrikes('{slot}');");
        await PushEstimatesAsync();
    }

    // A trade opened or closed: its white rayita goes on the 1-minute candle of that moment (only drawn if
    // the moment falls inside the 15-minute candle this window shows).
    public async void AddTrade(decimal price, long eventSeconds, bool isClose)
    {
        if (IsDisposed || _web.CoreWebView2 == null || _pageReady == null || !_pageReady.Task.IsCompletedSuccessfully) return;
        try
        {
            var priceArg = price.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await _web.CoreWebView2.ExecuteScriptAsync($"detailAddTrade({priceArg}, {eventSeconds}, {(isClose ? "true" : "false")});");
        }
        catch { /* diagnostics window */ }
    }

    // The data behind the target changed (a tick, a bar, the Simulator clock) — redrawn on the next timer tick.
    public void MarkDirty() => _dirty = true;

    private async Task EnsurePageAsync()
    {
        if (_pageReady != null) { await _pageReady.Task; return; }
        _pageReady = new TaskCompletionSource();
        try
        {
            await _web.EnsureCoreWebView2Async();
            var chartPath = Path.Combine(AppContext.BaseDirectory, "ChartAssets", "chart.html");
            _web.CoreWebView2.WebMessageReceived += OnPageMessage;
            _web.CoreWebView2.NavigationCompleted += (s, args) => { if (args.IsSuccess) _pageReady.TrySetResult(); };
            _web.CoreWebView2.Navigate(new Uri(chartPath).AbsoluteUri + $"?v={File.GetLastWriteTimeUtc(chartPath).Ticks}");
            await _pageReady.Task;
            BeginInvoke(OnPLinesChanged); // the lines already drawn on the other charts
        }
        catch (Exception ex)
        {
            _pageReady.TrySetException(ex);
            throw;
        }
    }

    // Title: window, symbol, status — and, while the 15-minute candle is forming, which minute of the 15 is
    // being drawn and how many seconds of it have gone by (from the data's own clock, so in the Simulator it
    // follows the replay).
    private void UpdateTitle()
    {
        if (_getClockUtc == null || IsDisposed) return;
        var startEt = TimeZoneInfo.ConvertTimeFromUtc(_bucketStartUtc, EasternZone);
        var statusText = _lastState switch
        {
            MinuteBucketState.Forming => "en formación",
            MinuteBucketState.Settling => "cerrando…",
            _ => "cerrada"
        };
        var firstEt = TimeZoneInfo.ConvertTimeFromUtc(_firstBucketStartUtc, EasternZone);
        var rangeText = _extendedMode
            ? $"{firstEt:HH:mm} → {(_lastState == MinuteBucketState.Forming ? TimeZoneInfo.ConvertTimeFromUtc(_getClockUtc(), EasternZone) : startEt.AddMinutes(15)):HH:mm}"
            : $"{startEt:HH:mm}–{startEt.AddMinutes(15):HH:mm}";
        var countText = _extendedMode ? _lastTotalCount.ToString() : $"{_lastMinuteCount}/15";
        var title = $"{_symbol} — {rangeText} · velas de 1 min · {countText} · {statusText}";
        if (_lastState == MinuteBucketState.Forming)
        {
            var clock = _getClockUtc();
            var minuteIndex = Math.Clamp((int)(clock - _bucketStartUtc).TotalMinutes + 1, 1, 15);
            title += $" · vela {minuteIndex} · {clock.Second:00} s";
        }
        if (Text != title) Text = title;

        // The same data inside the chart (bottom left, yellow), over two lines so it fits the narrow window.
        var overlay = $"{_symbol} — {rangeText} · velas de 1 min · {countText}\n{statusText}";
        if (_lastState == MinuteBucketState.Forming)
        {
            var clock = _getClockUtc();
            var minuteIndex = Math.Clamp((int)(clock - _bucketStartUtc).TotalMinutes + 1, 1, 15);
            overlay += $" · vela {minuteIndex} · {clock.Second:00} s";
        }
        if (overlay != _lastOverlay && _web.CoreWebView2 != null && _pageReady?.Task.IsCompletedSuccessfully == true)
        {
            _lastOverlay = overlay;
            _ = _web.CoreWebView2.ExecuteScriptAsync($"detailSetHeaderText({JsonSerializer.Serialize(overlay)});");
        }
    }

    private async Task RedrawAsync()
    {
        if (_getMinutes == null || _getState == null || _web.CoreWebView2 == null || IsDisposed) return;
        _dirty = false;

        var endUtc = _bucketStartUtc.AddMinutes(15);
        var state = _getState(_bucketStartUtc);
        var minutes = _getMinutes(_firstBucketStartUtc, endUtc); // every candle followed so far, formed ones included

        var json = ChartPanel.ToChartJsonPublic(minutes);
        if (json != _lastJson)
        {
            _lastJson = json;
            await _web.CoreWebView2.ExecuteScriptAsync($"detailSetCandles({json}, {(_pendingViewReset ? "true" : "false")});");
            _pendingViewReset = false;
        }

        _lastState = state;
        _lastMinuteCount = minutes.Count(m => m.Time >= _bucketStartUtc); // minutes of the candle being followed
        _lastTotalCount = minutes.Count;
        UpdateTitle();

        if (state == MinuteBucketState.Forming) _sawForming = true;
        else if (state == MinuteBucketState.Closed && _sawForming)
        {
            if (await AdvanceToNextBucketAsync()) { await RedrawAsync(); return; }
        }

        // Over: one last draw above included the final data; stop following (the live case).
        if (_freezeWhenClosed && state == MinuteBucketState.Closed) _following = false;
    }
}
