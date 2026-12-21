using OptionsTrader.Application.DTOs.Options;
using OptionsTrader.Application.DTOs.Streaming;

namespace OptionsTrader.WinForms;

// Standalone "replay" window: pick a Symbol + a day that was actually recorded while the app was
// running live, then step ◀/▶ through the options-chain snapshots from that day exactly as
// SimulationDataLoader read them. Completely independent of Form1's live polling and of
// MultiChartForm's live streaming — can be open at the same time as either without any
// interaction between them (separate controls, separate data, separate stores).
public class SimulatorForm : Form
{
    private readonly ComboBox _cmbSymbol = new() { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(8, 8), Size = new Size(100, 24) };
    private readonly ComboBox _cmbDate   = new() { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(116, 8), Size = new Size(120, 24) };
    // Expiration of the option-chain files to replay (a day can have 2+, e.g. 09-25 and 09-28) — defaults to the nearest.
    private readonly ComboBox _cmbExp    = new() { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(404, 8), Size = new Size(110, 24) };
    private DateOnly? _simExp;
    private readonly Button _btnCargar   = new() { Text = "Cargar", Location = new Point(244, 8), Size = new Size(70, 24) };
    private readonly Button _btnPlayPause = new() { Text = "Play", Location = new Point(324, 8), Size = new Size(70, 24), Enabled = false };
    private readonly Button _btnAtras    = new() { Text = "◀ Atrás", Location = new Point(8, 40), Size = new Size(90, 26), Enabled = false };
    private readonly Button _btnAdelante = new() { Text = "Adelante ▶", Location = new Point(102, 40), Size = new Size(90, 26), Enabled = false };

    // Second pair of ◀/▶, independent of the grid-driven ones above — per explicit request, these
    // step the candle-clock (see StepTick) one raw tick at a time, with the options grid following
    // along to whichever step is closest to that tick's own time.
    // Below the DZ/SZ button row.
    private readonly Button _btnTickAtras    = new() { Text = "◀ Vela", Location = new Point(590, 256), Size = new Size(70, 26), Enabled = false };
    private readonly Button _btnTickAdelante = new() { Text = "Vela ▶", Location = new Point(664, 256), Size = new Size(70, 26), Enabled = false };
    // "+1C" / "+1P": every click adds one more ITM strike of that side (see Form1.ItmStrikes) to the grid; "Reset" (right of them) removes all. The counts stay
    // across "Cargar" (a view preference), and the strikes are recomputed on every step.
    private int _itmCallCount, _itmPutCount;
    private readonly Button _btnResetItm = new() { Text = "Reset", Location = new Point(722, 74), Size = new Size(60, 24) }; // right of +1P (the space below belongs to the go-to-time panel)
    private readonly Button _btnFirstItmCall = new() { Text = "+1C", Location = new Point(590, 74), Size = new Size(60, 24) };
    private readonly Button _btnFirstItmPut  = new() { Text = "+1P", Location = new Point(656, 74), Size = new Size(60, 24) };
    // Window with the 1-minute candles of a 15-minute candle (double click on panel 2) — see OpenCandleDetail.
    private CandleDetailForm? _candleDetail;
    private readonly Button _btnPlus1Min = new() { Text = "+1 Min", Location = new Point(470, 40), Size = new Size(70, 26), Enabled = false };
    private readonly Label _lblStep      = new() { Location = new Point(200, 46), Size = new Size(260, 20), Text = "Sin datos cargados" };

    // "Play" auto-advances through _steps at the selected cadence, same effect as clicking ▶
    // repeatedly (each tick goes through RenderCurrentStep — PnL, Min/Max, auto-close, chart/grid
    // refresh — nothing skipped). Manual ◀/▶/"+1 Min" are disabled while playing to avoid racing
    // the timer; re-enabled on Pause so the user can navigate manually before resuming Play.
    private readonly System.Windows.Forms.Timer _playTimer = new();
    private bool _isPlaying;
    private int _ticksPerSecond = 10;
    // "Real Time" replays at the ACTUAL recorded pace (the real gap between consecutive _steps,
    // e.g. ~4-6s depending on the poll interval when this day was captured) instead of a fixed
    // ticks/sec rate — per explicit request, so both the options chain and the candle rendering
    // (already driven off the same step.Time) advance exactly as fast as the original recording
    // did, gaps and all, with no cap even for a large recording gap.
    private bool _realTimeMode = true; // default speed selection, per explicit request
    private readonly GroupBox _grpSpeed = new() { Text = "Speed", Location = new Point(1050, 4), Size = new Size(110, 114) };

    // Independent chart-only clock for Real Time Play — walks _intradayCandles (the raw, roughly
    // per-tick underlying prices, much finer-grained than _steps' options-chain snapshots) at the
    // real recorded gap between consecutive ticks, so the candles visibly form at the same pace
    // they were actually captured — separate from _playTimer, which keeps driving the options
    // grid at the options chain's own (coarser) recorded pace. Only active during Real Time Play.
    private readonly System.Windows.Forms.Timer _tickPlayTimer = new();
    private int _tickPlayIndex = -1;

    // True once the premarket line has been anchored/frozen at today's 9:30 open — most captured
    // days have no L1Ticks data before 9:30 at all (the line would otherwise never get a single
    // price and never appear, per explicit request), so this fallback fires the FIRST time today's
    // real first 15-min RTH candle exists, using its Open, then never fires again for this day.
    private bool _premarketLineFinalizedForDay;

    // Width matches Form1's real dgvQuotes (566) — see BuildChainColumns' per-column widths.
    private readonly DataGridView _dgvChain = new()
    {
        Location = new Point(8, 74), Size = new Size(566, 220),
        AllowUserToAddRows = false, AllowUserToDeleteRows = false, ReadOnly = true,
        RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.CellSelect
    };

    // 3-column TableLayoutPanel (same pattern as MultiChartForm's own chart row) — deterministic
    // left-to-right order, unlike stacking multiple Dock=Left panels. Height matches the candle
    // panel area MultiChartForm actually renders at (Form Height 530, minus its 88px toolbar and
    // title bar/padding) so the simulator's charts look the same size as the real form's. Width
    // is +150 over 3 equal columns so RTH+Overnight (2:2:3 ratio, same as MultiChartForm) is 50%
    // wider than the other two instead of shrinking them.
    private readonly TableLayoutPanel _chartsHost = new()
    {
        Location = new Point(8, 302), Size = new Size(1050, 400),
        ColumnCount = 3, RowCount = 1
    };
    private readonly SimulatedChartPanel _hourlyChart = new("1h", ChartPanelMode.Hourly15) { Dock = DockStyle.Fill };
    private readonly SimulatedChartPanel _rthChart    = new("15m RTH", ChartPanelMode.Fifteen_RTH) { Dock = DockStyle.Fill };
    private readonly SimulatedChartPanel _fullChart   = new("15m RTH+Overnight", ChartPanelMode.Fifteen_Full) { Dock = DockStyle.Fill };

    // Cross-SMA (20/40/100/200), T-Line toggle/Clear, and a log of everything they (and the
    // once-per-day Rebote Diario check) detect — log-only, no Telegram, no persistence, per
    // request ("es un simulador"). The toggle buttons stay up top; the log itself lives below the
    // trades grid at the bottom of the form.
    private readonly Panel _pnlSmaEvents = new() { Location = new Point(590, 168), Size = new Size(440, 30) };

    // DZ/SZ toggle lives on the RTH+Overnight chart, same as the live app — every line drawn
    // there also gets mirrored onto the 15m RTH chart at the same price (see the OnDzSzLineDrawn
    // subscription in the constructor and _rthChartMinFakeEpoch's use in RenderCurrentStep).
    private readonly Panel _pnlDzSz = new() { Location = new Point(590, 202), Size = new Size(440, 30) };
    private long? _rthChartMinFakeEpoch;

    // "Arrow" (diagonal, RTH chart only — arms the "Trigger Call/Put" wick analysis, see
    // SimulatedChartPanel.OnWickTriggerEvent) + "Stk Call"/"Stk Put" (short strike-marker lines,
    // captured once at click time from _dgvChain's current first 4 Call/Put strikes) — ported from
    // the live app's TwoPanelChartsControl, placed beside the tick clock label to avoid overlap.
    private readonly Panel _pnlArrowStk = new() { Location = new Point(780, 232), Size = new Size(340, 54) };

    // ΔSpot estimado — read at the moment the trigger fires (see ArmTriggerStkTracking), together
    // with each tracked strike's OWN Delta/Gamma at that same instant, to project a net-of-cost %
    // return BEFORE the real move happens. Pure estimate, log-only, per explicit request.
    private readonly Label _lblDeltaSpot = new() { Text = "ΔSpot:", AutoSize = true, Location = new Point(188, 4) };
    private readonly TextBox _txtDeltaSpot = new() { Location = new Point(228, 1), Size = new Size(50, 20) };
    private readonly RichTextBox _txtEventLog = new()
    {
        Location = new Point(8, 848), Size = new Size(1050, 90),
        Multiline = true, ReadOnly = true, ScrollBars = RichTextBoxScrollBars.Vertical,
        Font = new Font("Consolas", 8.5F), BackColor = Color.Black, ForeColor = Color.LightGreen
    };

    // Same column-sizing behavior as Form1's real dgvTrades: AutoSizeColumnsMode.Fill stretches
    // the 16 columns proportionally across whatever width the grid has, instead of a fixed pixel
    // width per column (dgvTrades never sets one either).
    private readonly DataGridView _dgvTrades = new()
    {
        Location = new Point(8, 710), Size = new Size(1050, 130),
        AllowUserToAddRows = false, AllowUserToDeleteRows = false, ReadOnly = true,
        RowHeadersVisible = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
        RowTemplate = { Height = 22 }
    };

    // Counts and Contracts, same options/behavior as Form1's grpCounts/grpContracts, but session-
    // only local fields (never written to CountsSettingsStore-equivalent or
    // ContractsSettingsStore) — this is a simulator, it must never touch the real app's settings.
    private readonly GroupBox _grpCounts    = new() { Text = "Counts", Location = new Point(590, 4), Size = new Size(140, 64) };
    private readonly GroupBox _grpContracts = new() { Text = "Contracts", Location = new Point(815, 4), Size = new Size(105, 96) };

    // "No Trade" (default) = manual close only, no auto-close-at-target — mirrors Form1's real
    // rbNoTrade/rbNoTradeTarget pair (the only 2 relevant here; the simulator has no real-broker
    // "Trade"/"Trade-Target" options). Read at open time by DgvChain_CellClick and stored per
    // OpenSimTrade so changing the radio later doesn't retroactively affect already-open trades.
    private readonly GroupBox _grpTrade = new() { Text = "Trade", Location = new Point(926, 4), Size = new Size(120, 64) };
    private readonly RadioButton _rbNoTrade = new() { Text = "No Trade", Checked = true, AutoSize = true, Location = new Point(6, 20) };
    private readonly RadioButton _rbNoTradeTarget = new() { Text = "No Trade-Target", AutoSize = true, Location = new Point(6, 40) };
    private string _selectedCounts    = "6"; // same default as Form1's _selectedCounts

    // Latest OtmCalls/OtmPuts lists PopulateQuotesGrid computed for _dgvChain — captured for the
    // "Stk Call"/"Stk Put" buttons (BuildArrowStkControls), same source the live app's own
    // GetQuoteSnapshot uses.
    private List<OptionQuoteDto> _lastOtmCalls = new();
    private List<OptionQuoteDto> _lastOtmPuts  = new();

    // Strikes force-shown in _dgvChain regardless of the OTM-only filter — same idea as Form1's
    // identical field, set by clicking a trade's Strike button in _dgvTrades. Cleared on day load.
    private readonly HashSet<(string Type, decimal Strike)> _forcedStrikes = new();
    private string _selectedContracts = "PositionSize"; // the simulator starts sizing from the Demo balance x Position Size %

    // "Go to time" — two rows of plain buttons (no typing): pick an RTH hour, then which 15-min
    // candle within it, and jump straight to the step nearest that time. Whichever is clicked
    // second (hour or minute — either order works) triggers the jump once both are set.
    private readonly Panel _pnlGoToTime = new() { Location = new Point(590, 104), Size = new Size(440, 60) };
    private int? _goToHour;
    private int? _goToMinute;

    private List<DateOnly> _availableDates = new();
    private List<SimulationStep> _steps = new();
    private List<CandleData> _hourlyCandles = new();
    private List<CandleData> _intradayCandles = new(); // shared by the 15m RTH and RTH+Overnight panels
    private int _currentIndex = -1;
    private string _symbol = string.Empty;
    private DateOnly _simDate;
    private TickerEntry? _ticker;
    private readonly string? _ownSymbol;

    public SimulatorForm(string? ownSymbol = null)
    {
        _ownSymbol = ownSymbol;
        Text          = "Simulador";
        Width         = 1190;
        Height        = 1000;
        StartPosition = FormStartPosition.CenterScreen;

        BuildChainColumns();
        BuildTradesColumns();
        BuildCountsAndContractsGroups();
        BuildGoToTimeButtons();
        BuildSmaEventControls();
        BuildDzSzControls();
        BuildArrowStkControls();
        BuildBbControls();

        // Panels 1 and 2 are 40% wider than the original 200/7 each (280/7); panel 3 stays right-
        // justified at what's left (140/7, half its former 300/7 minus the 10/7 the widening cost).
        _chartsHost.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 280f / 7));
        _chartsHost.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 280f / 7));
        _chartsHost.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 140f / 7));
        _chartsHost.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        _chartsHost.Controls.Add(_hourlyChart, 0, 0);
        _chartsHost.Controls.Add(_rthChart, 1, 0);
        _chartsHost.Controls.Add(_fullChart, 2, 0);

        Controls.Add(_cmbSymbol);
        Controls.Add(_cmbDate);
        Controls.Add(_cmbExp);
        new ToolTip().SetToolTip(_cmbExp, "Expiración del archivo de opciones a simular (por defecto la más cercana). Presiona Cargar para aplicarla.");
        Controls.Add(_btnCargar);
        Controls.Add(_btnPlayPause);
        Controls.Add(_btnAtras);
        Controls.Add(_btnAdelante);
        Controls.Add(_btnTickAtras);
        Controls.Add(_btnTickAdelante);
        Controls.Add(_btnPlus1Min);
        Controls.Add(_btnFirstItmCall);
        Controls.Add(_btnFirstItmPut);
        Controls.Add(_btnResetItm);
        Controls.Add(_lblStep);
        Controls.Add(_dgvChain);
        Controls.Add(_grpCounts);
        Controls.Add(_grpContracts);
        Controls.Add(_grpTrade);
        _grpTrade.Controls.Add(_rbNoTrade);
        _grpTrade.Controls.Add(_rbNoTradeTarget);
        Controls.Add(_grpSpeed);
        BuildSpeedControls();
        Controls.Add(_pnlGoToTime);
        Controls.Add(_pnlSmaEvents);
        Controls.Add(_pnlDzSz);
        Controls.Add(_pnlArrowStk);
        Controls.Add(_pnlBb);
        Controls.Add(_txtEventLog);
        Controls.Add(_chartsHost);
        Controls.Add(_dgvTrades);

        _cmbSymbol.SelectedIndexChanged += (s, e) => RefreshAvailableDates();
        _cmbDate.SelectedIndexChanged += (s, e) => RefreshExpirations();
        _btnCargar.Click    += (s, e) => LoadSelectedDay();
        _btnPlayPause.Click += (s, e) => TogglePlay();
        _btnAtras.Click     += (s, e) => Step(-1);
        _btnAdelante.Click  += (s, e) => Step(1);
        _btnTickAtras.Click    += (s, e) => StepTick(-1);
        _btnTickAdelante.Click += (s, e) => StepTick(1);
        _btnPlus1Min.Click  += (s, e) => StepOneMinute();
        _rthChart.OnOpenRevisitDeleted += () => _openRevisit?.AllowOppositeAfterDelete();
        _rthChart.OnCandleDetailRequested += (bucketStartUtc, priceMin, priceMax, barSpacing, linesJson) =>
        {
            if (!IsDisposed) BeginInvoke(() => _ = OpenCandleDetailAsync(bucketStartUtc, priceMin, priceMax, barSpacing, linesJson));
        };
        Form1.StyleFirstItmToggle(_btnFirstItmCall, isCall: true, armed: false);
        Form1.StyleFirstItmToggle(_btnFirstItmPut, isCall: false, armed: false);
        _btnFirstItmCall.Click += (s, e) =>
        {
            _itmCallCount++;
            Form1.StyleFirstItmToggle(_btnFirstItmCall, isCall: true, armed: true);
            if (_currentIndex >= 0) RenderGridForStep();
        };
        _btnFirstItmPut.Click += (s, e) =>
        {
            _itmPutCount++;
            Form1.StyleFirstItmToggle(_btnFirstItmPut, isCall: false, armed: true);
            if (_currentIndex >= 0) RenderGridForStep();
        };
        _btnResetItm.Click += (s, e) =>
        {
            _itmCallCount = 0;
            _itmPutCount = 0;
            Form1.StyleFirstItmToggle(_btnFirstItmCall, isCall: true, armed: false);
            Form1.StyleFirstItmToggle(_btnFirstItmPut, isCall: false, armed: false);
            if (_currentIndex >= 0) RenderGridForStep();
        };
        _playTimer.Tick     += PlayTimer_Tick;
        _tickPlayTimer.Tick += TickPlayTimer_Tick;
        _dgvChain.CellClick     += DgvChain_CellClick;
        _dgvChain.CellPainting  += DgvChain_CellPainting;
        _dgvChain.CellFormatting += DgvChain_CellFormatting;

        // Mirror each DZ/SZ line drawn on the RTH+Overnight chart onto the 15m RTH chart at the
        // same price. A pre-market/after-hours click has no equivalent time on the RTH-only
        // chart, so clamp to that chart's leftmost currently-loaded candle instead of drawing
        // nothing there.
        _fullChart.OnDzSzLineDrawn += (time, price, color) =>
        {
            var mirroredTime = _rthChartMinFakeEpoch is { } minEpoch && time < minEpoch ? minEpoch : time;
            _ = _rthChart.AddMirroredZoneLineAsync(mirroredTime, price, color);
        };

        // Deleting a zone (select + Delete) on EITHER chart removes it from both — the RTH chart
        // never arms new zones itself, but its mirrored copy is independently selectable there.
        _fullChart.OnDzSzPairDeletedEvent += (p1, p2) => _ = _rthChart.RemoveMirroredZonePairAsync(p1, p2);
        _rthChart.OnDzSzPairDeletedEvent  += (p1, p2) => _ = _fullChart.RemoveMirroredZonePairAsync(p1, p2);

        Load += (s, e) => LoadSymbols();
    }

    // "DZ/SZ" arms drawing mode on the RTH+Overnight chart only (same as the live app's toolbar).
    // Zones are deleted individually (click + Delete), same as every other drawing tool.
    private void BuildDzSzControls()
    {
        var btnDzSz = new Button { Text = "DZ/SZ", Location = new Point(0, 0), Size = new Size(80, 26) };

        btnDzSz.Click += async (s, e) =>
        {
            var on = await _fullChart.ToggleDzSzModeAsync();
            btnDzSz.BackColor = on ? Color.LightGreen : SystemColors.Control;
        };

        _pnlDzSz.Controls.Add(btnDzSz);

        // "Ask/Bid": the next click on a 15m candle of panel 2 opens the Ask+Bid strike graph from that candle's start (green = calls, red = puts).
        var btnAskBid = new Button { Text = "Ask/Bid", Location = new Point(84, 0), Size = new Size(66, 26) };
        var askBidArmed = false;
        btnAskBid.Click += async (s, e) =>
        {
            askBidArmed = await _rthChart.SetAskBidPickAsync(!askBidArmed);
            btnAskBid.BackColor = askBidArmed ? Color.Gold : SystemColors.Control;
        };
        _rthChart.OnAskBidCandlePicked += (bucketUtc, calls) => BeginInvoke(new Action(() =>
        {
            askBidArmed = false;
            btnAskBid.BackColor = SystemColors.Control;
            OpenStrikeGraph(bucketUtc, calls, askAndBid: true, spanMinutes: 15);
        }));
        _pnlDzSz.Controls.Add(btnAskBid);

        // "1 Min Chart": the 1-minute candles window of the candle forming at the replay clock (a double click
        // on any candle of panel 2 opens it too).
        var btnOneMinChart = new Button { Text = "1 Min Chart", Location = new Point(154, 0), Size = new Size(100, 26) };
        btnOneMinChart.Click += (s, e) => { _ = _rthChart.RequestLastCandleDetailAsync(); };
        _pnlDzSz.Controls.Add(btnOneMinChart);

        // "P-Line": price-alert line on the 15m RTH chart (panel 2), same tool as the live app's P-Line button. Single-shot: the button lights up while
        // armed and resets when the line is placed. When the simulated spot reaches the line, the event log says so (once per line).
        var btnPLine = new Button { Text = "P-Line", Location = new Point(258, 0), Size = new Size(60, 26) };
        btnPLine.Click += async (s, e) =>
        {
            var on = await _rthChart.TogglePLineModeAsync();
            btnPLine.BackColor = on ? Color.MediumPurple : SystemColors.Control;
        };
        _rthChart.OnPLinePlacedEvent += () => btnPLine.BackColor = SystemColors.Control;
        _rthChart.OnPLineCrossedEvent += (price, direction) =>
        {
            LogSimEvent($"[P-Line] {_symbol}: precio cruzó {price:F2} {(direction == "above" ? "▲" : "▼")}");
            // The charts render BEFORE the options grid of the step: closed after this render pass finishes, so the exit Bids, the grid picture
            // and the table belong to the same step.
            BeginInvoke(new Action(() =>
            {
                if (!IsDisposed && _currentIndex >= 0 && _currentIndex < _steps.Count) CloseAllSimTradesByPLine(price, _steps[_currentIndex]);
            }));
            // With trades open the replay PAUSES when the spot reaches the P-Line (not a stop: Play continues from here).
            if (_openSimTrades.Count > 0 && _isPlaying)
            {
                PausePlay();
                LogSimEvent($"[P-Line] Simulación pausada: el spot llegó a {price:F2} con trades abiertos. Dale Play para continuar.");
            }
        };
        _pnlDzSz.Controls.Add(btnPLine);

        // "ToS": the same ToS screenshot window as the live Charts tab, fed with the replayed day up to the replay clock.
        var btnTos = new Button { Text = "ToS Imagen", Location = new Point(322, 0), Size = new Size(86, 26) };
        btnTos.Click += (s, e) => ShowTosImage();
        _pnlDzSz.Controls.Add(btnTos);
    }

    private ToSImageForm? _tosImage;

    // One window; a second click brings it to the front. After loading another symbol the click opens that symbol's window instead.
    private void ShowTosImage()
    {
        if (string.IsNullOrEmpty(_symbol)) return;
        if (_tosImage is { IsDisposed: false } open)
        {
            if (open.Symbol == _symbol)
            {
                if (open.WindowState == FormWindowState.Minimized) open.WindowState = FormWindowState.Normal;
                open.Activate();
                return;
            }
            open.Close();
        }
        var symbol = _symbol;
        List<OptionsTrader.Application.DTOs.Streaming.CandleData> Replayed(
            IReadOnlyList<OptionsTrader.Application.DTOs.Streaming.CandleData> ticks, DateTime start, DateTime end) =>
            _symbol == symbol && _lastChartClockUtc != DateTime.MinValue
                ? MinuteCandleStore.FromTicks(ticks, start, end, _lastChartClockUtc)
                : new();
        // the polling CSV of the replayed day, read once
        DateOnly csvDay = default;
        List<OptionsTrader.Application.DTOs.Streaming.CandleData> csv = new();
        _tosImage = new ToSImageForm(symbol, (start, end) => Replayed(_intradayCandles, start, end),
            _rthChart.GetBarSpacingAsync, () => (_simDate, _lastChartClockUtc),
            (start, end) =>
            {
                if (csvDay != _simDate && _symbol == symbol) { csvDay = _simDate; csv = SimulationDataLoader.LoadPollingSpotCandles(symbol, csvDay); }
                return Replayed(csv, start, end);
            },
            () => _rthChart.TradeSpotMarks, _rthChart.GetStrikeLinesAsync);
        _tosImage.AttachPLines(_rthChart.PLines);
        _tosImage.Show(this); // owned: it stays with the Simulator and closes with it
    }

    // "Arrow" (diagonal, RTH chart only) + "Stk Call"/"Stk Put" — ported from the live app's
    // TwoPanelChartsControl. Arrow stays armed across multiple draws with the same 15s
    // auto-disarm-after-last-arrow behavior as the live app; Stk Call/Put are plain toggles that
    // capture the grid's current first 4 Call/Put strikes once at click time.
    private void BuildArrowStkControls()
    {
        var btnArrow = new Button { Text = "Arrow", Location = new Point(0, 0), Size = new Size(60, 24) };
        var btnResetStk = new Button { Text = "Reset Stk", Location = new Point(0, 28), Size = new Size(78, 22) };
        btnResetStk.Click += (s, e) =>
        {
            ToggleResetStk();
            btnResetStk.BackColor = _resetStkOn ? Color.LightYellow : SystemColors.Control;
        };
        var arrowAutoDisarmTimer = new System.Windows.Forms.Timer { Interval = 15000 };
        arrowAutoDisarmTimer.Tick += async (s, e) =>
        {
            arrowAutoDisarmTimer.Stop();
            await _rthChart.ToggleArrowModeAsync();
            btnArrow.BackColor = SystemColors.Control;
        };
        Disposed += (s, e) => arrowAutoDisarmTimer.Dispose();
        _rthChart.OnDiagonalArrowPlacedEvent += () =>
        {
            arrowAutoDisarmTimer.Stop();
            arrowAutoDisarmTimer.Start();
        };
        btnArrow.Click += async (s, e) =>
        {
            var on = await _rthChart.ToggleArrowModeAsync();
            btnArrow.BackColor = on ? Color.LightYellow : SystemColors.Control;
            if (!on) arrowAutoDisarmTimer.Stop();
        };

        // Trend text (SMA20/40 short-term, SMA100/200 long-term + reminder dashes) on the 1h chart,
        // logged whenever the trend pair changes — see ChartPanel.TrendLogText.
        // Deleting a trade's rayitas on one 15m chart takes its Stk line / ΔS / rayitas off the other too.
        _rthChart.OnTradeMarksDeletedEvent  += (pairId, strike) => _ = _fullChart.RemoveTradeMarksAsync(pairId, strike);
        _fullChart.OnTradeMarksDeletedEvent += (pairId, strike) => _ = _rthChart.RemoveTradeMarksAsync(pairId, strike);

        // 1er Salto decided on the 1h chart -> "Salto en Efecto" on the 15m chart.
        _hourlyChart.OnSaltoSetupChanged += (crossUp, saltoDays) =>
        {
            if (IsDisposed) return;
            BeginInvoke(() => { _ = _rthChart.SetSaltoSetupAsync(crossUp, saltoDays); });
        };

        _hourlyChart.OnTrendStateChanged += (shortDir, longDir) =>
        {
            if (IsDisposed) return;
            // Same as the Charts tab's log 1: "Largo - Corto" now lives in the header strip instead
            // (see ChartPanel's _trendHost), so only the dash-reminder lines (present only when
            // shortDir == longDir) still go to this log, per explicit request.
            var segs = ChartPanel.TrendLogSegments(shortDir, longDir)?.Skip(4).ToList();
            if (segs != null && segs.Count > 0) LogSimEvent(ChartPanel.SegmentsToPlainText(segs), segs);
        };

        // Arrow pair armed the Trigger -> default ΔSpot to 1 (only if still empty), same as the Charts tab.
        _rthChart.OnWickAnalysisArmedEvent += () =>
        {
            if (string.IsNullOrWhiteSpace(_txtDeltaSpot.Text)) _txtDeltaSpot.Text = "1";
        };
        _rthChart.OnWickTriggerEvent += label =>
        {
            if (IsDisposed) return;
            // Called synchronously (EvaluateWickTrigger is invoked directly from RenderChartsUpToTime
            // on the UI thread now, not from an async WebView2 continuation) — BeginInvoke would
            // defer this past the current RenderCurrentStep call, reintroducing the same 1-step lag
            // this whole change exists to fix. Arm the tracking state immediately, in order.
            LogSimEvent(label);
            ArmTriggerStkTracking(label);
        };

        var btnStkCall = new Button { Text = "Stk Call", Location = new Point(66, 0), Size = new Size(56, 24), ForeColor = Color.DarkGreen };
        btnStkCall.Click += async (s, e) =>
        {
            _stkCallOn = !_stkCallOn;
            btnStkCall.BackColor = _stkCallOn ? Color.LightGreen : SystemColors.Control;
            _callTrack.Entries.Clear(); // toggling either button off/on cancels any in-progress tracking
            _callMinMax.Clear();
            if (!_stkCallOn) { _stkCallStrikes.Clear(); await _rthChart.SetStkCallLinesAsync(Array.Empty<decimal>()); return; }
            // OtmCalls is ordered farthest-OTM-first (closest/Level-1 last) — TakeLast, not Take,
            // same fix applied to the live app's own Stk Call button.
            _stkCallStrikes = _lastOtmCalls.TakeLast(4).Select(q => q.StrikePrice).ToList();
            await _rthChart.SetStkCallLinesAsync(_stkCallStrikes);
            CaptureStkMinMax(isCall: true);
        };

        var btnStkPut = new Button { Text = "Stk Put", Location = new Point(126, 0), Size = new Size(56, 24), ForeColor = Color.Red };
        btnStkPut.Click += async (s, e) =>
        {
            _stkPutOn = !_stkPutOn;
            btnStkPut.BackColor = _stkPutOn ? Color.LightSalmon : SystemColors.Control;
            _putTrack.Entries.Clear();
            _putMinMax.Clear();
            if (!_stkPutOn) { _stkPutStrikes.Clear(); await _rthChart.SetStkPutLinesAsync(Array.Empty<decimal>()); return; }
            _stkPutStrikes = _lastOtmPuts.Take(4).Select(q => q.StrikePrice).ToList();
            await _rthChart.SetStkPutLinesAsync(_stkPutStrikes);
            CaptureStkMinMax(isCall: false);
        };

        _pnlArrowStk.Controls.Add(btnArrow);
        _pnlArrowStk.Controls.Add(btnResetStk);
        _pnlArrowStk.Controls.Add(btnStkCall);
        _pnlArrowStk.Controls.Add(btnStkPut);
        _pnlArrowStk.Controls.Add(_lblDeltaSpot);
        _pnlArrowStk.Controls.Add(_txtDeltaSpot);
    }

    // "Stk Call"/"Stk Put" toggle state + the strikes captured when each was last turned on —
    // needed so the "Trigger Call/Put" Ask/Bid/PnL tracking below knows whether there's anything
    // to attach to, and which exact strikes.
    private bool _stkCallOn;
    private bool _stkPutOn;
    private List<decimal> _stkCallStrikes = new();
    private List<decimal> _stkPutStrikes = new();

    // "Trigger Call/Put" Ask(frozen)/Bid(live)/PnL% tracking — only starts if the matching Stk
    // Call/Put button is ON at the moment the trigger fires (per explicit request); does nothing
    // otherwise. Two independent tracks (not one shared "which side" flag) so Call and Put can each
    // be armed/reset on their own without clobbering the other — e.g. the "Reset Stk" button below
    // can restart both at once if both Stk buttons are on.
    private sealed class StkTrackState
    {
        public List<(decimal Strike, decimal FrozenAsk)> Entries = new();
        // false = armed by the wick trigger (only updates live during the session's 1st 15m candle,
        // same as before). true = armed/reset by the manual "Reset Stk" button (updates live
        // indefinitely until that button is pressed again).
        public bool Manual;
    }
    private readonly StkTrackState _callTrack = new();
    private readonly StkTrackState _putTrack = new();

    // Round-trip broker commission per contract, in premium units (1.30 USD / 100 shares) — fixed,
    // per explicit request (no UI to change it).
    private const decimal FixedCostPerContract = 0.013m;

    // Running Min/Max PnL% shown next to the strike label (right-justified) — UNLIKE the
    // trigger-fed Ask/Bid/PnL% above, this runs continuously for as long as Stk Call/Put stays ON,
    // no 1st-15m-candle window, per explicit request. Ported from the live app's identical fields.
    private sealed class StkMinMaxEntry
    {
        public decimal Strike;
        public decimal EntryAsk;
        public decimal? MinPct;
        public decimal? MaxPct;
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

    private async Task UpdateStkMinMaxAsync()
    {
        await UpdateOneStkMinMaxSideAsync(_callMinMax, _lastOtmCalls, isCall: true);
        await UpdateOneStkMinMaxSideAsync(_putMinMax, _lastOtmPuts, isCall: false);
    }

    private async Task UpdateOneStkMinMaxSideAsync(List<StkMinMaxEntry> list, List<OptionQuoteDto> quotes, bool isCall)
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

        if (isCall) await _rthChart.SetStkCallMinMaxAsync(payload);
        else await _rthChart.SetStkPutMinMaxAsync(payload);
    }

    // Captures the CURRENT Ask for the given side's already-chosen strikes (_stkCallStrikes/
    // _stkPutStrikes — which strikes never changes here, only their value) — shared by the
    // automatic wick-trigger arm and the manual "Reset Stk" button.
    private List<(decimal Strike, decimal FrozenAsk)> CaptureStkEntries(bool isCall)
    {
        var strikes = isCall ? _stkCallStrikes : _stkPutStrikes;
        var quotes = isCall ? _lastOtmCalls : _lastOtmPuts;
        return strikes
            .Select(strike => (Strike: strike, Ask: quotes.FirstOrDefault(q => q.StrikePrice == strike)?.Ask))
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

        LogProjectedStkEstimate(isCall, isCall ? _lastOtmCalls : _lastOtmPuts);
    }

    // "Reset Stk" toggle — ON: for each side currently shown (Stk Call/Put on), clears the label,
    // re-captures a fresh Ask for those same 4 strikes right now, re-logs the ΔSpot estimate, and
    // switches that side to Manual (updates live with no 1st-15m-candle limit). OFF: switches
    // whichever sides were Manual back to non-manual — since real time is almost certainly past
    // that window by then, UpdateTriggerStkLabelsAsync's own window check naturally stops updating
    // it from here on, leaving whatever was last shown in place (no explicit "frozen" flag needed).
    private bool _resetStkOn;
    private async void ToggleResetStk()
    {
        _resetStkOn = !_resetStkOn;
        if (!_resetStkOn)
        {
            _callTrack.Manual = false;
            _putTrack.Manual = false;
            return;
        }

        if (_stkCallOn)
        {
            await _rthChart.ClearStkCallLabelsAsync();
            CaptureStkMinMax(isCall: true); // "start fresh from this moment" also resets Min/Max
            var entries = CaptureStkEntries(isCall: true);
            if (entries.Count > 0)
            {
                _callTrack.Entries = entries;
                _callTrack.Manual = true;
                LogProjectedStkEstimate(isCall: true, _lastOtmCalls);
            }
        }
        if (_stkPutOn)
        {
            await _rthChart.ClearStkPutLabelsAsync();
            CaptureStkMinMax(isCall: false);
            var entries = CaptureStkEntries(isCall: false);
            if (entries.Count > 0)
            {
                _putTrack.Entries = entries;
                _putTrack.Manual = true;
                LogProjectedStkEstimate(isCall: false, _lastOtmPuts);
            }
        }
    }

    // ΔSpot-based projection — Delta + 0.5*Gamma*ΔSpot^2 (2nd-order Taylor estimate of the premium
    // move), minus the fixed cost, over the frozen Ask — computed ONCE at trigger time using each
    // strike's OWN Delta/Gamma at that same instant, ranked best-to-worst. Purely informational,
    // log-only — does not affect the live Ask/Bid/PnL% tracking above. Skipped entirely if the
    // ΔSpot textbox is empty or not a valid number, per explicit request (no calc, not a 0% calc).
    private void LogProjectedStkEstimate(bool isCall, List<OptionQuoteDto> quotes)
    {
        if (!decimal.TryParse(_txtDeltaSpot.Text, out var deltaSpot)) return;

        var estimates = new List<(decimal Strike, decimal NetPct)>();
        foreach (var (strike, frozenAsk) in (isCall ? _callTrack : _putTrack).Entries)
        {
            var quote = quotes.FirstOrDefault(q => q.StrikePrice == strike);
            if (quote == null || frozenAsk <= 0) continue;
            var projectedMove = quote.Delta * deltaSpot + 0.5m * quote.Gamma * deltaSpot * deltaSpot;
            var netPct = (projectedMove - FixedCostPerContract) / frozenAsk * 100m;
            estimates.Add((strike, netPct));
        }
        if (estimates.Count == 0) return;

        // Strikes listed highest-to-lowest, top to bottom (per explicit request), NOT sorted by
        // the projected %; the best one is called out separately with a "<-- mejor" arrow at the
        // end of its own line instead of reordering the list.
        var bestPct = estimates.Max(e => e.NetPct);
        var side = isCall ? "Call" : "Put";
        var lines = estimates
            .OrderByDescending(e => e.Strike)
            .Select(e =>
            {
                var pctStr = $"{(e.NetPct >= 0 ? "+" : string.Empty)}{e.NetPct:F1}%";
                var line = $"    {e.Strike,7:F2}  {pctStr,8}";
                return e.NetPct == bestPct ? $"{line}  ← mejor" : line;
            });
        LogSimEvent($"[Estimación {side}] ΔSpot={deltaSpot:F2}{Environment.NewLine}{string.Join(Environment.NewLine, lines)}");
    }

    // Called every step (right after _lastOtmCalls/_lastOtmPuts refresh) — updates the live
    // Bid/PnL% label on the tracked Stk lines. A track armed by the wick trigger (Manual=false)
    // only updates while still inside the session's first 15m RTH candle; one armed/reset by the
    // "Reset Stk" button (Manual=true) updates indefinitely, until that button is pressed again.
    private async Task UpdateTriggerStkLabelsAsync()
    {
        if (_currentIndex < 0 || _currentIndex >= _steps.Count) return;
        var stepEastern = EasternTime(_steps[_currentIndex].Time);
        var inFirstCandleWindow = DateOnly.FromDateTime(stepEastern) == _simDate
            && stepEastern.TimeOfDay >= new TimeSpan(9, 30, 0) && stepEastern.TimeOfDay < new TimeSpan(9, 45, 0);

        await UpdateOneSideAsync(_callTrack, isCall: true, inFirstCandleWindow);
        await UpdateOneSideAsync(_putTrack, isCall: false, inFirstCandleWindow);
    }

    private async Task UpdateOneSideAsync(StkTrackState track, bool isCall, bool inFirstCandleWindow)
    {
        if (track.Entries.Count == 0) return;
        if (!track.Manual && !inFirstCandleWindow) return;

        var quotes = isCall ? _lastOtmCalls : _lastOtmPuts;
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

        if (isCall) await _rthChart.SetStkCallLabelsAsync(entries);
        else await _rthChart.SetStkPutLabelsAsync(entries);
    }

    // "Real Time" (real recorded pace, per-step gap) plus 4 fixed speeds for "Play" (ticks/sec) —
    // 10 is the default fixed speed (fastest/most steps per real second). Changing this while
    // playing updates _playTimer's interval immediately, no need to pause first. TicksPerSecond is
    // null for the Real Time entry (handled separately — see ApplyPlayTimerInterval).
    private void BuildSpeedControls()
    {
        var speeds = new (string Label, int? TicksPerSecond)[]
        {
            ("Real Time", null), ("1 tick/seg", 1), ("3 tick/seg", 3), ("5 tick/seg", 5), ("10 tick/seg", 10)
        };
        for (int i = 0; i < speeds.Length; i++)
        {
            var (label, ticksPerSecond) = speeds[i];
            var rb = new RadioButton
            {
                Text     = label,
                Checked  = ticksPerSecond == null ? _realTimeMode : (!_realTimeMode && ticksPerSecond == _ticksPerSecond),
                AutoSize = true,
                Location = new Point(6, 18 + i * 18)
            };
            rb.CheckedChanged += (s, e) =>
            {
                if (!rb.Checked) return;
                var wasRealTime = _realTimeMode;
                _realTimeMode = ticksPerSecond == null;
                if (ticksPerSecond != null) _ticksPerSecond = ticksPerSecond.Value;
                if (_isPlaying)
                {
                    if (_realTimeMode && !wasRealTime && _intradayCandles.Count > 0)
                    {
                        _playTimer.Stop(); // Real Time has ONE clock (the tick clock): it drives the candles and the chain together
                        StartTickPlayClock();
                    }
                    else if (!_realTimeMode && wasRealTime)
                    {
                        _tickPlayTimer.Stop();
                        ApplyPlayTimerInterval();
                        _playTimer.Start();
                        if (_lastChartClockUtc != DateTime.MinValue) SyncTo(_lastChartClockUtc, forceGrid: true); // chain and candles on the same hour
                    }
                    else ApplyPlayTimerInterval();
                }
            };
            _grpSpeed.Controls.Add(rb);
        }
    }

    // Real Time: the actual gap (ms) between the CURRENT step and the next one, exactly as
    // recorded — no cap, per explicit request, so a genuine recording gap (e.g. the app was closed
    // for a stretch) plays back as that same real pause instead of being smoothed over. Timer.
    // Interval must be a positive int; a zero/negative gap (two steps sharing the same timestamp,
    // or the ordering having any float slop) floors to 1ms rather than throwing.
    private void ApplyPlayTimerInterval()
    {
        if (!_realTimeMode) { _playTimer.Interval = 1000 / _ticksPerSecond; return; }
        if (_currentIndex < 0 || _currentIndex >= _steps.Count - 1) { _playTimer.Interval = 1000 / _ticksPerSecond; return; }
        var gapMs = (int)(_steps[_currentIndex + 1].Time - _steps[_currentIndex].Time).TotalMilliseconds;
        _playTimer.Interval = Math.Max(1, gapMs);
    }

    private void TogglePlay()
    {
        if (_isPlaying) PausePlay();
        else StartPlay();
    }

    private void StartPlay()
    {
        if (_currentIndex < 0 || _currentIndex >= _steps.Count - 1) return; // nothing left to play
        _isPlaying = true;
        _btnPlayPause.Text = "Pause";
        if (_realTimeMode && _intradayCandles.Count > 0) StartTickPlayClock(); // one clock: candles and chain move together
        else { ApplyPlayTimerInterval(); _playTimer.Start(); }
        UpdateStepButtons();
    }

    private void PausePlay()
    {
        if (!_isPlaying) return;
        _isPlaying = false;
        _btnPlayPause.Text = "Play";
        _playTimer.Stop();
        _tickPlayTimer.Stop();
        UpdateStepButtons();
    }

    // Wall-clock anchor for Real Time drift correction — see TickPlayTimer_Tick's own comment.
    // Reset every time the tick clock (re)starts, so "elapsed" always means "since THIS Play/
    // resume", not across a Pause.
    private DateTime _realTimeWallClockStart;
    private DateTime _realTimeDataStart;

    // Seeds _tickPlayIndex at (or just after) the current step's own time, so Real Time Play
    // resumes the candle clock from wherever the options-step clock currently is instead of
    // jumping back to the start of the day, then arms the first tick-to-tick interval.
    private void StartTickPlayClock()
    {
        if (_currentIndex < 0) return;
        // Resumes from the master clock (where the last stop / +1 Min / candle step / go-to-time left it).
        var clock = _lastChartClockUtc != DateTime.MinValue ? _lastChartClockUtc : _steps[_currentIndex].Time;
        _tickPlayIndex = Math.Max(0, LastIntradayIndexAtOrBefore(clock));
        _realTimeWallClockStart = DateTime.UtcNow;
        _realTimeDataStart = clock;
        ApplyTickPlayTimerInterval();
        _tickPlayTimer.Start();
    }

    // Shared by StartTickPlayClock and StepTick's own seeding. FindLastIndex(<=) alone can badly
    // misfire here: _steps' times are truncated to the second (no milliseconds), while
    // _intradayCandles' raw ticks carry real sub-second timestamps (e.g. "09:30:00.166") — the
    // exact instant uptoUtc lands on (say 13:30:00.000) is almost never an exact tick, and if
    // today's first tick is a moment AFTER it (166ms later), <= excludes it entirely, silently
    // falling back to the last context day's closing tick — hours or days earlier — which then
    // made the "gap to the next tick" span the whole overnight/multi-day hole instead of a normal
    // few seconds. Confirmed live: seeded index landed on stale context data, Interval computed as
    // 62,981,282ms (~17.5 hours). Picking whichever neighbor (floor or ceiling) is actually closer
    // to uptoUtc fixes this regardless of which side of a tick uptoUtc falls on.
    private int FindClosestIntradayCandleIndex(DateTime uptoUtc)
    {
        var floorIdx = _intradayCandles.FindLastIndex(c => c.Time <= uptoUtc);
        var ceilIdx  = _intradayCandles.FindIndex(c => c.Time >= uptoUtc);
        if (floorIdx < 0) return ceilIdx;
        if (ceilIdx < 0) return floorIdx;
        var floorDiff = (uptoUtc - _intradayCandles[floorIdx].Time).Duration();
        var ceilDiff  = (_intradayCandles[ceilIdx].Time - uptoUtc).Duration();
        return ceilDiff < floorDiff ? ceilIdx : floorIdx;
    }

    // Same "real recorded gap, no cap" idea as ApplyPlayTimerInterval, but walking
    // _intradayCandles (the raw underlying ticks) instead of _steps.
    private void ApplyTickPlayTimerInterval()
    {
        // The wait is until whichever comes first, the next tick or the next options step — never the raw gap, because the recorded
        // underlying ticks can have a hole of many minutes (app closed) while the options steps keep going. Clamped so the clock keeps
        // being checked; TickPlayTimer_Tick catches up against the wall clock anyway.
        var target = _realTimeDataStart + (DateTime.UtcNow - _realTimeWallClockStart);
        var nextTick = _tickPlayIndex >= 0 && _tickPlayIndex + 1 < _intradayCandles.Count ? _intradayCandles[_tickPlayIndex + 1].Time : DateTime.MaxValue;
        var nextStep = _currentIndex >= 0 && _currentIndex + 1 < _steps.Count ? _steps[_currentIndex + 1].Time : DateTime.MaxValue;
        var next = nextTick < nextStep ? nextTick : nextStep;
        var ms = next == DateTime.MaxValue ? 500 : (int)Math.Clamp((next - target).TotalMilliseconds, 20, 500);
        _tickPlayTimer.Interval = ms;
    }

    // A WinForms Timer's own imprecision plus any UI-thread work between ticks (repainting the
    // options grid, WebView2 IPC round-trips, etc.) both delay when this callback actually fires —
    // blindly advancing by exactly 1 index per fire lets that delay accumulate into a growing,
    // permanent lag with no correlation to the real wall clock (confirmed live: "se ve en cámara
    // lenta"). Instead, resync against ACTUAL elapsed wall-clock time every tick — jump forward
    // however many ticks SHOULD have elapsed by now, not just 1, so a late-firing timer catches
    // back up instead of compounding drift.
    private void TickPlayTimer_Tick(object? sender, EventArgs e)
    {
        var target = _realTimeDataStart + (DateTime.UtcNow - _realTimeWallClockStart);
        var endOfData = DateTime.MinValue;
        if (_intradayCandles.Count > 0) endOfData = _intradayCandles[^1].Time;
        if (_steps.Count > 0 && _steps[^1].Time > endOfData) endOfData = _steps[^1].Time;
        if (target > endOfData) { PausePlay(); return; }

        var newTick = Math.Max(0, LastIntradayIndexAtOrBefore(target));
        var newStep = Math.Max(0, _steps.FindLastIndex(s => s.Time <= target));
        if (newTick != _tickPlayIndex || newStep != _currentIndex)
            SyncTo(target); // candles up to the real clock; the chain moves when a new step is reached
        ApplyTickPlayTimerInterval();
    }

    // THE master clock: every control (Play, +1 Min, ◀/▶, ◀/▶ Vela, hour/minute buttons) ends here, so the candles
    // and the options chain are always on the same hour. Candles are drawn up to clockUtc; the chain is the last
    // step at or before it (or stepIdx when the caller already knows it). Steps jumped over going forward still go
    // through RefreshOpenSimTradesPnL (PnL, Min/Max, auto-close at target), exactly as if each had been clicked.
    // forceGrid: redraw the chain even if the step did not change (manual moves); Play ticks only redraw it on a new step.
    private void SyncTo(DateTime clockUtc, int? stepIdx = null, bool forceGrid = false)
    {
        if (_steps.Count == 0) return;
        var idx = stepIdx ?? _steps.FindLastIndex(s => s.Time <= clockUtc);
        if (idx < 0) { idx = 0; if (_steps[0].Time > clockUtc) clockUtc = _steps[0].Time; }
        _tickPlayIndex = _intradayCandles.Count > 0 ? Math.Max(0, LastIntradayIndexAtOrBefore(clockUtc)) : -1;
        var prev = _currentIndex;
        if (prev >= 0)
            for (int i = prev + 1; i < idx; i++) RefreshOpenSimTradesPnL(_steps[i]);
        _currentIndex = idx;
        RenderChartsUpToTime(clockUtc); // before the grid: it arms the wick-trigger state the grid reads
        if (idx != prev || forceGrid) RenderGridForStep();
    }

    private void PlayTimer_Tick(object? sender, EventArgs e)
    {
        if (_currentIndex >= _steps.Count - 1) { PausePlay(); return; }
        Step(1);
        if (_currentIndex >= _steps.Count - 1) { PausePlay(); return; } // reached the last available step
        // Real Time: re-time for the NEXT gap now that we just advanced — each step can be a
        // different real duration away from the one after it.
        if (_realTimeMode) ApplyPlayTimerInterval();
    }

    // Same options as Form1's grpCounts (3-10, In Range) and grpContracts (1-6, PositionSize),
    // built programmatically instead of via the designer since this form has none. Selecting one
    // just updates the local field and re-renders the current step — no settings file touched.
    private void BuildCountsAndContractsGroups()
    {
        // Numeric options (3/4/5/6) tight in one row — only "In Range" needs real width, so it
        // gets its own row instead of forcing all 5 into an evenly-spaced 3-column grid.
        var counts = new[] { "3", "4", "5", "6" };
        for (int i = 0; i < counts.Length; i++)
        {
            var rb = new RadioButton
            {
                Text     = counts[i],
                Checked  = counts[i] == _selectedCounts,
                AutoSize = true,
                Location = new Point(6 + i * 32, 20)
            };
            rb.CheckedChanged += (s, e) =>
            {
                if (rb.Checked) { _selectedCounts = rb.Text; ApplyRadioStyle(_grpCounts); RenderGridForStep(); }
            };
            _grpCounts.Controls.Add(rb);
        }

        var rbInRange = new RadioButton
        {
            Text     = "In Range",
            Checked  = _selectedCounts == "In Range",
            AutoSize = true,
            Location = new Point(6, 40)
        };
        rbInRange.CheckedChanged += (s, e) =>
        {
            if (rbInRange.Checked) { _selectedCounts = rbInRange.Text; ApplyRadioStyle(_grpCounts); RenderGridForStep(); }
        };
        _grpCounts.Controls.Add(rbInRange);
        ApplyRadioStyle(_grpCounts);

        var contracts = new[] { "1", "2", "3", "4", "5", "6", "PositionSize" };
        for (int i = 0; i < contracts.Length; i++)
        {
            var rb = new RadioButton
            {
                Text     = contracts[i],
                Checked  = contracts[i] == _selectedContracts,
                Location = contracts[i] == "PositionSize" ? new Point(6, 64) : new Point(6 + (i % 3) * 32, 20 + (i / 3) * 20),
                Size     = contracts[i] == "PositionSize" ? new Size(93, 18) : new Size(28, 18)
            };
            rb.CheckedChanged += (s, e) =>
            {
                if (rb.Checked) { _selectedContracts = rb.Text; ApplyRadioStyle(_grpContracts); RenderGridForStep(); }
            };
            _grpContracts.Controls.Add(rb);
        }
        ApplyRadioStyle(_grpContracts);
    }

    private static void ApplyRadioStyle(GroupBox group)
    {
        foreach (var rb in group.Controls.OfType<RadioButton>())
        {
            rb.ForeColor = rb.Checked ? Color.Green : SystemColors.ControlText;
            rb.Font = new Font(rb.Font, rb.Checked ? FontStyle.Bold : FontStyle.Regular);
        }
    }

    // Same formula as Form1's private CalcContracts/GetPositionSize — position size % and
    // account balance are read (not written) from the real stores, since those aren't part of
    // what this feature asked to keep simulator-local; only Counts/Contracts stay local.
    private static string CalcSimContracts(decimal positionSize, decimal ask)
    {
        if (ask <= 0 || positionSize <= 0) return string.Empty;
        var contracts = Math.Floor(positionSize / (ask * 100));
        return contracts > 0 ? contracts.ToString("F0") : string.Empty;
    }

    private string GetSimContractsValue(decimal ask)
    {
        if (_selectedContracts != "PositionSize" && int.TryParse(_selectedContracts, out var fixedCount))
            return fixedCount.ToString();

        var balance = BalanceStore.Load(BalanceMode.Demo); // the replay practices with the demo balance and never changes it
        decimal.TryParse(PositionSizeSettingsStore.Load(), out var pct);
        return CalcSimContracts(BalanceStore.PositionAmount(BalanceMode.Demo, balance, pct), ask);
    }

    // Cross-SMA (20/40/100/200) + T-Line/Clear on the 1h simulated chart — same toggle mechanics
    // as MultiChartForm's buttons, wired to SimulatedChartPanel's ported copies of the live
    // detection logic. Everything they detect (plus the once-per-load Rebote Diario check) goes
    // to _txtEventLog only.
    private void BuildSmaEventControls()
    {
        var periods = new[] { 20, 40, 100, 200 };
        var smaButtons = new List<Button>();
        for (int i = 0; i < periods.Length; i++)
        {
            var period = periods[i];
            var btn = new Button { Text = period.ToString(), Location = new Point(i * 46, 0), Size = new Size(42, 24) };
            btn.Click += (s, e) =>
            {
                var (armed, up) = _hourlyChart.ToggleCrossMonitor(period);
                btn.Text = armed ? $"{(up ? "↑" : "↓")}{period}" : period.ToString();
                btn.BackColor = armed ? (up ? Color.LightGreen : Color.LightSalmon) : SystemColors.Control;
            };
            smaButtons.Add(btn);
            _pnlSmaEvents.Controls.Add(btn);
        }

        var btnTLine = new Button { Text = "T-Line", Location = new Point(190, 0), Size = new Size(60, 24) };
        btnTLine.Click += async (s, e) =>
        {
            var on = await _hourlyChart.ToggleTLineModeAsync();
            btnTLine.BackColor = on ? Color.Orange : SystemColors.Control;
        };
        var btnClear = new Button { Text = "Clear", Location = new Point(254, 0), Size = new Size(60, 24) };
        btnClear.Click += async (s, e) =>
        {
            await _hourlyChart.ClearTLineAsync();
            btnTLine.BackColor = SystemColors.Control;
        };
        _pnlSmaEvents.Controls.Add(btnTLine);
        _pnlSmaEvents.Controls.Add(btnClear);

        // Shows/hides the white Bollinger-band edge markers on the 15m RTH panel — checked by
        // default (matches the always-on behavior before this toggle existed).
        var chkBollingerEdges = new CheckBox { Text = "BB edges", Location = new Point(320, 4), AutoSize = true, Checked = false };
        chkBollingerEdges.CheckedChanged += async (s, e) =>
            await _rthChart.SetBollingerEdgeMarkersVisibleAsync(chkBollingerEdges.Checked);
        _pnlSmaEvents.Controls.Add(chkBollingerEdges);

        // 15m RTH's own T-Line — independent from the 1h one above (own toggle, own Clear, own
        // signal), same multi-line-per-panel model the live app now uses.
        var btnRthTLine = new Button { Text = "T-Line RTH", Location = new Point(420, 0), Size = new Size(80, 24) };
        btnRthTLine.Click += async (s, e) =>
        {
            var on = await _rthChart.ToggleTLineModeAsync();
            btnRthTLine.BackColor = on ? Color.Orange : SystemColors.Control;
        };
        var btnRthClear = new Button { Text = "Clear", Location = new Point(504, 0), Size = new Size(60, 24) };
        btnRthClear.Click += async (s, e) =>
        {
            await _rthChart.ClearTLineAsync();
            btnRthTLine.BackColor = SystemColors.Control;
        };
        _pnlSmaEvents.Controls.Add(btnRthTLine);
        _pnlSmaEvents.Controls.Add(btnRthClear);

        _hourlyChart.OnCrossSequenceEvent += msg => LogSimEvent(msg);
        _hourlyChart.OnTLineSignalEvent   += msg => LogSimEvent(msg);
        _rthChart.OnTLineSignalEvent      += msg => LogSimEvent(msg);

        // Demand Zone rebote (RTH+Overnight chart) — logged to the on-screen text log AND to the
        // same persisted events_log.csv the live app's Cross-SMA/T-Line/Daily-bounce events use,
        // per explicit request ("logue el evento en el file donde se almacenan los eventos de
        // cruce/rebote") — unlike every other simulator event, which is log-only/not persisted.
        _fullChart.OnDemandZoneReboundEvent += (caption, price, proximal, distal) =>
        {
            LogSimEvent(caption);
            EventLogStore.Append(_symbol, "15Min", "DemandZoneRebound", "Alza", caption, price,
                $"Proximal={proximal:F2};Distal={distal:F2}");
        };

        // Supply Zone rebote — symmetric counterpart, same treatment (logged + persisted).
        _fullChart.OnSupplyZoneReboundEvent += (caption, price, proximal, distal) =>
        {
            LogSimEvent(caption);
            EventLogStore.Append(_symbol, "15Min", "SupplyZoneRebound", "Baja", caption, price,
                $"Proximal={proximal:F2};Distal={distal:F2}");
        };

        // Piso/Techo auto-armed Cruce/Rebote (1h chart) — log-only, no events_log.csv (unlike
        // Demand Zone above), per explicit request.
        _hourlyChart.OnPisoTechoOutcomeEvent += (caption, price, eventType, direction, reference) =>
        {
            LogSimEvent(caption);
            // Cruce en Techo / Rebote en Piso -> bullish (CALL, upper band). Cruce en Piso /
            // Rebote en Techo -> bearish (PUT, lower band) — see MultiChartForm's identical
            // mapping for the live app.
            var bullish = direction == "Techo" ? eventType == "PisoTechoCruce" : eventType == "PisoTechoRebote";
            _rthChart.ArmVolatilityOpeningWatch(bullish);
        };

        // Piso/Techo reference line: keeps tracking the LIVE SMA through the session (not just its
        // pre-market snapshot) — same as the live app's identical ChartPanel wiring.
        _hourlyChart.OnPisoTechoLevelUpdatedEvent += (period, price) =>
        {
            var sessionStart = GetSessionStartFakeEpoch();
            var sessionEnd   = GetSessionEndFakeEpoch();
            _ = _rthChart.MarkPisoTechoRefLineAsync(period, price, sessionStart, sessionEnd);
            _ = _fullChart.MarkPisoTechoRefLineAsync(period, price, sessionStart, sessionEnd);
        };

        // "Abriendo la Volatilidad" (15m RTH chart) — armed above when the 1h chart resolves a
        // Piso/Techo watch; log-only, no events_log.csv, same as Piso/Techo above.
        _rthChart.OnVolatilityOpeningEvent += msg => LogSimEvent(msg);

        // "Ya abiertas al armar" — informational heads-up, doesn't wait for the spot to touch a
        // band (see SimulatedChartPanel.OnVolatilityAlreadyOpenEvent).
        _rthChart.OnVolatilityAlreadyOpenEvent += msg => LogSimEvent(msg);

        // "PM" (Punto Medio) cross-panel coordination — same pattern as MultiChartForm's
        // RedrawPuntoMedio for the live app: bigger text when both the 1h and 15m RTH panels'
        // SMA20 tilt currently agree, normal size otherwise.
        bool? hourlyPmBullish = null;
        bool? rthPmBullish = null;

        void RedrawPuntoMedio()
        {
            if (hourlyPmBullish == null || rthPmBullish == null) return;
            var large = hourlyPmBullish == rthPmBullish;
            _ = _hourlyChart.MarkPuntoMedioAsync(hourlyPmBullish.Value, large);
            _ = _rthChart.MarkPuntoMedioAsync(rthPmBullish.Value, large);
        }

        _hourlyChart.OnPuntoMedioLevelEvent += bullish => { hourlyPmBullish = bullish; RedrawPuntoMedio(); };
        _rthChart.OnPuntoMedioLevelEvent += bullish => { rthPmBullish = bullish; RedrawPuntoMedio(); };

        _hourlyChart.OnCrossSequenceFinished += () =>
        {
            if (IsDisposed) return;
            BeginInvoke(() =>
            {
                foreach (var (btn, period) in smaButtons.Zip(periods))
                {
                    btn.Text = period.ToString();
                    btn.BackColor = SystemColors.Control;
                }
            });
        };
    }

    // segments (optional): same text as message but colored per piece — written to the on-screen log
    // with those colors; the markdown record just gets the plain message.
    // eventTimeUtc: the TICK's own time for tick-driven detections (Bollinger momentum) — shown with
    // milliseconds, instead of the options-grid step's time (which only advances every ~6 s).
    private void LogSimEvent(string message, IReadOnlyList<(string Text, Color? Color)>? segments = null, DateTime? eventTimeUtc = null)
    {
        if (IsDisposed) return;

        // The simulated tick's own time, not the real wall-clock time — this is a replay, so the
        // log should read like it happened during that historical session, same convention the
        // grids already use (EasternTime(step.Time)). Falls back to DateTime.Now only if nothing's
        // loaded yet (shouldn't normally happen — every event source fires from step processing).
        var timestamp = eventTimeUtc.HasValue
            ? EasternTime(eventTimeUtc.Value)
            : _currentIndex >= 0 && _currentIndex < _steps.Count
                ? EasternTime(_steps[_currentIndex].Time)
                : DateTime.Now;
        var timeFormat = eventTimeUtc.HasValue ? "HH:mm:ss.fff" : "HH:mm:ss";

        void Append()
        {
            if (segments == null)
            {
                _txtEventLog.AppendText($"{timestamp.ToString(timeFormat)}  {message}{Environment.NewLine}");
                return;
            }
            _txtEventLog.AppendText($"{timestamp.ToString(timeFormat)}  ");
            ChartPanel.AppendColored(_txtEventLog, segments);
        }
        if (InvokeRequired) BeginInvoke(Append); else Append();

        // Permanent record of this replay — see SimEventLogMarkdownWriter for the rundate vs
        // datadate distinction. runDate is "today" regardless of what step is currently loaded;
        // dataDate is _simDate, the historical day whose ticks were loaded for this replay.
        SimEventLogMarkdownWriter.AppendEvent(_symbol, DateOnly.FromDateTime(DateTime.Now), _simDate, timestamp, message, _simExp);
    }

    // ===== Bollinger momentum detection (15m RTH, tick by tick over the Level 1 replay) =====
    // See BollingerMomentumDetector for the rule. The detector is fed every tick of today's RTH session
    // in order as the chart clock advances (Real Time Play, the fixed speeds, ◀/▶ Vela, jumps): the
    // cursor walks ONLY the new ticks, so a late-firing timer that skips ahead never skips detection.
    // Rewinding rebuilds the state silently; the high-water mark keeps every event logged at most once.
    private static readonly TimeSpan BbMovingWindow = BollingerMomentumDetector.DefaultMovingWindow; // "moving up/down" = vs 5 s ago; calibrate if needed
    private BollingerMomentumDetector? _bbDetector;
    private BbRearmPolicy _bbRearm = BbRearmPolicy.NextCandle; // default: one cycle per 15m candle per direction (calibrated: Immediate chatters at the band edge)
    private bool _bbAvailable;               // false when the loaded day has no Level 1 file / no RTH ticks
    private int _bbFirstIdx = -1;            // index in _intradayCandles of today's first RTH tick
    private int _bbCursor = -1;              // last tick index fed to _bbDetector
    private int _bbLoggedHighWater = -1;     // highest tick index whose events were already logged
    private readonly Panel _pnlBb = new() { Location = new Point(1040, 126), Size = new Size(130, 94) }; // up from y=160: the arrow/Stk panel (y>=232) covers whatever sits lower
    private readonly CheckBox _chkSetup = new() { Text = "Señal PUT/CALL", Checked = false, AutoSize = true, Location = new Point(0, 72), Font = new Font("Segoe UI", 8F) };
    private readonly Label _lblBbRearm = new() { Text = "BB re-armado:", AutoSize = true, Location = new Point(0, 0), Font = new Font("Segoe UI", 8F) };
    private readonly ComboBox _cmbBbRearm = new() { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(0, 15), Size = new Size(128, 24) };
    private readonly Button _btnBbScan = new() { Text = "Escaneo rápido BB", Location = new Point(0, 42), Size = new Size(128, 26), Enabled = false };

    private void BuildBbControls()
    {
        _cmbBbRearm.Items.AddRange(new object[] { "Inmediato", "A los 60 s", "Siguiente vela", "Vuelta al medio" });
        _cmbBbRearm.SelectedIndex = (int)_bbRearm; // item order matches BbRearmPolicy
        new ToolTip().SetToolTip(_cmbBbRearm, "Cuándo puede validar de nuevo la misma dirección después de un toque a la banda.");
        new ToolTip().SetToolTip(_btnBbScan, "Recorre todo el día al instante y lista en el log cada validación/toque Bollinger con su hora exacta.");
        _cmbBbRearm.SelectedIndexChanged += (s, e) =>
        {
            _bbRearm = (BbRearmPolicy)Math.Max(0, _cmbBbRearm.SelectedIndex);
            if (!_bbAvailable) return;
            var keep = _bbCursor;       // resync silently under the new policy; already-logged events stay as they were
            ResetBbDetector();
            AdvanceBbDetector(keep);
        };
        _btnBbScan.Click += (s, e) => RunBbQuickScan();
        _pnlBb.Controls.Add(_lblBbRearm);
        _pnlBb.Controls.Add(_cmbBbRearm);
        _pnlBb.Controls.Add(_btnBbScan);
        _pnlBb.Controls.Add(_chkSetup);
        new ToolTip().SetToolTip(_chkSetup, "PUT/CALL: spot dentro de las bandas, moviéndose en esa dirección, punto medio inclinado en esa dirección y al menos una banda abriéndose.");
        _chkSetup.CheckedChanged += (s, e) =>
        {
            if (!_chkSetup.Checked) { _rthChart.ClearBbSetupMarkers(); return; }
            if (!_bbAvailable) return;
            var keep = _bbCursor;       // resync silently; already-logged signals stay as they were
            ResetBbDetector();
            AdvanceBbDetector(keep);
        };
    }

    // Completed closes of the prior days' RTH 15m candles (the "previous candle" for the first bucket
    // of today is yesterday's last one), aggregated exactly like the chart does.
    private List<decimal> BuildBbContextCloses()
    {
        var prior = _intradayCandles.Where(c => DateOnly.FromDateTime(EasternTime(c.Time)) < _simDate).ToList();
        var rth = CandleAggregation.AggregateToInterval(CandleAggregation.FilterSession(prior, rthOnly: true), 15, rthOnly: true);
        return rth.Select(c => c.Close).ToList();
    }

    private void ResetBbDetector()
    {
        _bbDetector = new BollingerMomentumDetector(BuildBbContextCloses(), _bbRearm, BbMovingWindow);
        _bbCursor = _bbFirstIdx - 1;
        _setupDetector = new BbDirectionalSetupDetector(BuildBbContextCloses(), BbMovingWindow);
        _rthChart.ClearBbSetupMarkers();
        ResetOpenRevisit();
    }

    // ===== PUT / CALL setup (BbDirectionalSetupDetector), fed by the same tick walk as the BB momentum detector =====
    private BbDirectionalSetupDetector? _setupDetector;
    private int _setupLoggedHighWater = -1;

    // The bands that are opening, as text: "banda inferior abriéndose (216.60 → 216.30)" / both bands.
    private static string BandsOpeningText(BbSetupEvent ev)
    {
        var upper = $"superior {ev.UpPrev:F2} → {ev.Up:F2}";
        var lower = $"inferior {ev.LoPrev:F2} → {ev.Lo:F2}";
        if (ev.UpperOpening && ev.LowerOpening) return $"ambas bandas abriéndose ({upper}; {lower})";
        return ev.UpperOpening ? $"banda {upper} abriéndose" : $"banda {lower} abriéndose";
    }

    // One line for the log: what held, with the numbers.
    private static string SetupText(BbSetupEvent ev, DateTime easternTime) =>
        $"[Señal {(ev.Bullish ? "CALL" : "PUT")}] {easternTime:HH:mm:ss.fff} — spot {ev.Spot:F2} dentro de las bandas, " +
        $"{(ev.Bullish ? "subiendo" : "bajando")} ({ev.SpotAgo:F2} → {ev.Spot:F2}); medio {ev.Mid:F2} {(ev.Bullish ? "↑" : "↓")} ({ev.MidPrev:F2} en la vela anterior); {BandsOpeningText(ev)}";

    // The note entry: the four conditions as a checked list.
    private string SetupDetails(BbSetupEvent ev)
    {
        var dir = ev.Bullish ? "arriba" : "abajo";
        var midDelta = ev.Mid - ev.MidPrev;
        var sb = new System.Text.StringBuilder();
        sb.Append($"Spot {ev.Spot:F2}, dentro de las bandas ({ev.Lo:F2} – {ev.Up:F2}), {(ev.SpotAboveMid ? "por encima" : "por debajo")} del punto medio.\n");
        sb.Append($"- ✔ Dentro de las bandas: {ev.Lo:F2} < {ev.Spot:F2} < {ev.Up:F2}\n");
        sb.Append($"- ✔ Moviéndose {dir}: {ev.SpotAgo:F2} hace 5 s → {ev.Spot:F2} ahora\n");
        sb.Append($"- ✔ Punto medio hacia {dir}: {ev.Mid:F2} (vela anterior {ev.MidPrev:F2}, {midDelta:+0.00;-0.00})\n");
        sb.Append($"- ✔ {char.ToUpper(BandsOpeningText(ev)[0])}{BandsOpeningText(ev)[1..]}");
        if (!(ev.UpperOpening && ev.LowerOpening))
            sb.Append(ev.UpperOpening ? $" (la inferior {ev.LoPrev:F2} → {ev.Lo:F2} no)" : $" (la superior {ev.UpPrev:F2} → {ev.Up:F2} no)");
        return sb.ToString();
    }

    private void HandleSetup(BbSetupEvent ev, int tickIndex)
    {
        _rthChart.MarkBbSetup(CandleAggregation.FifteenMinRthBucketStartUtc(ev.TimeUtc), ev.Bullish);
        if (tickIndex <= _setupLoggedHighWater) return;
        _setupLoggedHighWater = tickIndex;
        var message = SetupText(ev, EasternTime(ev.TimeUtc));
        var color = ev.Bullish ? Color.LimeGreen : Color.Tomato;
        LogSimEvent(message, new List<(string Text, Color? Color)> { (message, color), (Environment.NewLine, null) }, ev.TimeUtc);
        RecordSetupNote(ev);
    }

    // BBSetup note: one entry per signal (candle + direction) with its description and the combined panel 1 + 2 image.
    private SimPriceActionRun? _setupRun;
    private readonly HashSet<(int Bucket, bool Bullish)> _setupNoted = new();

    private void RecordSetupNote(BbSetupEvent ev)
    {
        if (_setupRun == null) return;
        var bucket = PrBucketOf(ev.TimeUtc);
        if (bucket < 0 || bucket > 25 || !_setupNoted.Add((bucket, ev.Bullish))) return; // once per candle and direction
        var eastern = EasternTime(ev.TimeUtc);
        var startOfCandle = PrRthStart + TimeSpan.FromMinutes(15 * bucket);
        var heading = $"{eastern:HH:mm:ss.fff} — Señal {(ev.Bullish ? "CALL" : "PUT")} · vela {startOfCandle:hh\\:mm}–{startOfCandle + TimeSpan.FromMinutes(15):hh\\:mm} ({bucket + 1} de 26)";
        var details = SetupDetails(ev);
        if (!_prContinuous)
        {
            SimPriceActionMarkdownWriter.AppendSetup(_setupRun, heading, details, null, "sin imagen: salto de reproducción");
            LogSimEvent("[Señales PUT/CALL] Sin imagen: salto de reproducción (entrada de texto en la nota)");
            return;
        }
        var fileName = $"{eastern:HHmmssfff}_{(ev.Bullish ? "call" : "put")}.png";
        EnqueuePrCapture(new PrCaptureRequest(_setupRun, heading, fileName, IsEvent: false, details));
    }

    // ===== Open revisit (first 15m candle) — same detector as the live panel 2, fed by the same tick walk =====
    // Floor from the first 15m candle of the previous days; the line on the chart is redrawn whenever the replay
    // re-reaches the event (a rewind clears it), the log line only once (its own high-water mark).
    private OpenRevisitDetector? _openRevisit;
    private int _openRevisitLoggedHighWater = -1;

    private void ResetOpenRevisit()
    {
        _rthChart.ClearOpenRevisit();
        // the Simulator only loads 3 context days, so the floor comes from the saved tick files (up to 20 days)
        // DISABLED: the Open revisit analysis is switched off (this read up to 20 days of tick files on every load).
        // var median = TickFileMinuteCandles.MedianFirstCandleRange(_symbol, _simDate);
        // _openRevisit = median == null ? null : new OpenRevisitDetector(median.Value);
        _openRevisit = null;
    }

    private void FeedOpenRevisit(int tickIndex, CandleData tick)
    {
        var ev = _openRevisit?.OnTick(tick.Time, tick.Close);
        if (ev == null) return;
        var arrow = ev.BodyUp ? "▲" : "▼";
        _rthChart.MarkOpenRevisit(ev.Open, $"OPEN {arrow} {EasternTime(ev.TimeUtc):HH:mm:ss}");
        if (tickIndex <= _openRevisitLoggedHighWater) return;
        _openRevisitLoggedHighWater = tickIndex;
        var message = $"[Open] Open revisitado {arrow} — wick {ev.Wick:F2}, body {ev.Body:F2} ({ev.Body / ev.Wick:P0}), precio {ev.Price:F2}, open {ev.Open:F2}";
        LogSimEvent(message, null, ev.TimeUtc);
    }

    // Called from LoadSelectedDay once _intradayCandles for the new day is in memory.
    private void InitBbForLoadedDay()
    {
        _bbLoggedHighWater = -1;
        _candleDetail?.ResetAnalysis(); // a new day: the 1-minute window forgets its target / fixed move
        CloseStrikeGraphs();
        _setupLoggedHighWater = -1;
        _openRevisitLoggedHighWater = -1;
        _bbFirstIdx = _intradayCandles.FindIndex(c =>
        {
            var e = EasternTime(c.Time);
            return DateOnly.FromDateTime(e) == _simDate && e.TimeOfDay >= new TimeSpan(9, 30, 0) && e.TimeOfDay < new TimeSpan(16, 0, 0);
        });
        _bbAvailable = _bbFirstIdx >= 0 && SimulationDataLoader.HasLevelOneTicks(_symbol, _simDate);
        _btnBbScan.Enabled = _bbAvailable;
        if (_bbAvailable)
            ResetBbDetector();
        else
        {
            _bbDetector = null;
            LogSimEvent("[Bollinger] Sin datos Level 1 para este día — la detección de momentum no se procesa " +
                        "(hace falta el tick a tick para formar la vela de 15 min).");
        }
    }

    // Last index in _intradayCandles (sorted by time) at or before uptoUtc, or -1.
    // Where the charts' clock last rendered (RenderChartsUpToTime) — the tick the user is looking at.
    private DateTime _lastChartClockUtc = DateTime.MinValue;

    // Spot for an open/close mark and its log line: the price of the tick the chart clock is showing
    // right now, not the (~6 s coarser) options-grid step's. Falls back to the step's price before
    // the first tick.
    private decimal CurrentTickSpot(SimulationStep step)
    {
        var idx = LastIntradayIndexAtOrBefore(_lastChartClockUtc);
        return idx >= 0 ? _intradayCandles[idx].Close : step.UnderlyingPrice;
    }

    private int LastIntradayIndexAtOrBefore(DateTime uptoUtc)
    {
        int lo = 0, hi = _intradayCandles.Count - 1, ans = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (_intradayCandles[mid].Time <= uptoUtc) { ans = mid; lo = mid + 1; } else hi = mid - 1;
        }
        return ans;
    }

    private void AdvanceBbDetector(int targetIdx)
    {
        if (!_bbAvailable || _bbDetector == null || _bbFirstIdx < 0) return;
        if (targetIdx < _bbCursor) ResetBbDetector();   // rewound — rebuild state; the high-water mark suppresses re-logging
        var last = Math.Min(targetIdx, _intradayCandles.Count - 1);
        for (var i = Math.Max(_bbCursor + 1, _bbFirstIdx); i <= last; i++)
        {
            var tick = _intradayCandles[i];
            // FeedOpenRevisit(i, tick); // DISABLED: the Open revisit analysis is switched off
            if (_chkSetup.Checked && _setupDetector?.OnTick(tick.Time, tick.Close) is { } setupEvent) HandleSetup(setupEvent, i);
            // DISABLED: the Bollinger momentum events (Validación / Toque) are switched off — not detected, not logged. The PUT / CALL
            // signals above keep working; _bbDetector is still created (it gates this walk) but never fed.
            // var events = _bbDetector.OnTick(tick.Time, tick.Close);
            // if (i > _bbLoggedHighWater)
            // {
            //     foreach (var ev in events) LogBbEvent(ev, prefix: string.Empty, recordPriceAction: true);
            //     _bbLoggedHighWater = i;
            // }
            _bbCursor = i;
        }
    }

    private void LogBbEvent(BbMomentumEvent ev, string prefix, bool recordPriceAction = false)
    {
        var (text, color) = BbMomentumText.For(ev);
        var message = prefix + text;
        LogSimEvent(message, new List<(string Text, Color? Color)> { (message, color), (Environment.NewLine, null) }, ev.TimeUtc);
        // WORKAROUND (disabled on purpose): the Bollinger momentum events (Validación / Toque) used to be
        // recorded in the RTH_PriceAction note as indented entries with their own screenshot. Only the
        // 15-minute candle-close images are kept for now. To bring the indented entries back, uncomment the
        // line below (the Simulator has its twin in SimulatorForm.LogBbEvent); the writer, the queue and
        // RecordPriceActionEvent are untouched.
        // if (recordPriceAction) RecordPriceActionEvent(ev, text); // never from the quick scan: no chart playing there
    }

    // Walks the WHOLE day's RTH ticks instantly with a fresh detector (independent of the play clock,
    // the cursor and the high-water mark) and lists every event with its exact tick time.
    private void RunBbQuickScan()
    {
        if (!_bbAvailable || _bbFirstIdx < 0) return;
        PausePlay();
        // DISABLED: the Bollinger momentum part of the quick scan (validaciones / toques / perdidas and their lines) is switched off;
        // the PUT / CALL signals below still run.
        // var det = new BollingerMomentumDetector(BuildBbContextCloses(), _bbRearm, BbMovingWindow);
        // var all = new List<BbMomentumEvent>();
        // for (var i = _bbFirstIdx; i < _intradayCandles.Count; i++)
        // {
        // var tick = _intradayCandles[i];
        // if (DateOnly.FromDateTime(EasternTime(tick.Time)) != _simDate) break;
        // all.AddRange(det.OnTick(tick.Time, tick.Close));
        // }

        // int Count(BbMomentumEventKind k, bool bull) => all.Count(e => e.Kind == k && e.Bullish == bull);
        // LogSimEvent($"[Escaneo rápido BB] re-armado {_cmbBbRearm.SelectedItem} — " +
        // $"Alcista: {Count(BbMomentumEventKind.Validation, true)} validaciones / {Count(BbMomentumEventKind.Touch, true)} toques / {Count(BbMomentumEventKind.Lost, true)} perdidas · " +
        // $"Bajista: {Count(BbMomentumEventKind.Validation, false)} validaciones / {Count(BbMomentumEventKind.Touch, false)} toques / {Count(BbMomentumEventKind.Lost, false)} perdidas");
        // foreach (var ev in all) LogBbEvent(ev, prefix: "[Escaneo] ");

        // The PUT / CALL setup over the same day, with a fresh detector.
        var setupDet = new BbDirectionalSetupDetector(BuildBbContextCloses(), BbMovingWindow);
        var setups = new List<BbSetupEvent>();
        for (var i = _bbFirstIdx; i < _intradayCandles.Count; i++)
        {
            var tick = _intradayCandles[i];
            if (DateOnly.FromDateTime(EasternTime(tick.Time)) != _simDate) break;
            if (setupDet.OnTick(tick.Time, tick.Close) is { } se) setups.Add(se);
        }
        LogSimEvent($"[Escaneo rápido BB] Señales PUT/CALL: {setups.Count(s => !s.Bullish)} PUT / {setups.Count(s => s.Bullish)} CALL");
        foreach (var se in setups)
        {
            var text = "[Escaneo] " + SetupText(se, EasternTime(se.TimeUtc));
            LogSimEvent(text, new List<(string Text, Color? Color)> { (text, se.Bullish ? Color.LimeGreen : Color.Tomato), (Environment.NewLine, null) }, se.TimeUtc);
        }
    }

    // ===== RTH Price Action note (Simulator) =====
    // A combined panel 1 + panel 2 screenshot at the close of every 15m candle, plus one at each
    // Bollinger-momentum Validación / Toque, written to the run's "..._RTH_PriceAction.md" (see
    // SimPriceActionMarkdownWriter). The trigger is the chart clock (RenderChartsUpToTime): a candle
    // closes when the clock crosses a :00/:15/:30/:45 boundary. Only CONTINUOUS playback is imaged — a
    // jump bigger than PriceActionMaxContinuousAdvance (Ir a hora, +1 Min, a late timer catching up
    // far ahead) can't reproduce how the charts looked at each skipped point, so those get a text
    // note instead. Captures are queued and taken one at a time, ~150 ms after the trigger so the
    // charts have painted the tick that caused it. The Simulator window must stay visible (not
    // minimized) for CapturePreview to work; a failed capture is noted in the md and playback goes on.
    private static readonly TimeSpan PriceActionMaxContinuousAdvance = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PriceActionPaintDelay = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan PrRthStart = new(9, 30, 0);
    private static readonly TimeSpan PrRthEnd = new(16, 0, 0);
    private SimPriceActionRun? _prRun;            // null when the loaded day has no RTH ticks
    private DateTime? _prPrevClockUtc;
    private bool _prContinuous;                   // was the latest clock move small enough to image?
    private int _prLastRthIdx = -1;               // last RTH tick of the day (fallback trigger for the 16:00 candle)
    private readonly HashSet<int> _prCapturedBuckets = new();
    private readonly Queue<PrCaptureRequest> _prQueue = new();
    private bool _prWorking;

    private sealed record PrCaptureRequest(SimPriceActionRun Run, string Label, string FileName, bool IsEvent, string? SetupDetails = null);

    // Called from LoadSelectedDay once _intradayCandles / _bbFirstIdx for the new day are set.
    private void InitPriceActionForLoadedDay()
    {
        _prPrevClockUtc = null;
        _prContinuous = false;
        _prCapturedBuckets.Clear();
        _prQueue.Clear();
        _prLastRthIdx = _intradayCandles.FindLastIndex(c =>
        {
            var e = EasternTime(c.Time);
            return DateOnly.FromDateTime(e) == _simDate && e.TimeOfDay >= PrRthStart && e.TimeOfDay < PrRthEnd;
        });
        // With the simulator logs off there is no run: every price-action hook below returns on "_prRun == null" /
        // "_setupRun == null", so no .md is written and no screenshot is taken.
        _prRun = MarkdownLogs.SimulatorLogs && _bbFirstIdx >= 0 ? SimPriceActionMarkdownWriter.CreateRun(_symbol, _simDate, _simExp) : null;
        _setupRun = MarkdownLogs.SimulatorLogs && _bbFirstIdx >= 0 ? SimPriceActionMarkdownWriter.CreateSetupRun(_symbol, _simDate, _simExp) : null;
        _setupNoted.Clear();
    }

    // -1 before 9:30, 0..25 for the 26 RTH candles, 26 from 16:00 on.
    private int PrBucketOf(DateTime utc)
    {
        var tod = EasternTime(utc).TimeOfDay;
        if (tod < PrRthStart) return -1;
        if (tod >= PrRthEnd) return 26;
        return (int)Math.Floor((tod - PrRthStart).TotalMinutes / 15.0);
    }

    private void TrackPriceActionClock(DateTime uptoUtc, int targetIdx)
    {
        if (_prRun == null) return;
        var prev = _prPrevClockUtc;
        _prPrevClockUtc = uptoUtc;
        if (prev == null || uptoUtc < prev.Value) { _prContinuous = false; return; } // first render after Cargar, or a rewind
        _prContinuous = uptoUtc - prev.Value <= PriceActionMaxContinuousAdvance;

        var prevBucket = PrBucketOf(prev.Value);
        var newBucket = PrBucketOf(uptoUtc);
        if (newBucket > prevBucket)
        {
            // Candle k closes when the clock leaves bucket k (premarket closes nothing).
            var first = Math.Max(prevBucket, 0);
            var last = Math.Min(newBucket - 1, 25);
            if (_prContinuous)
            {
                for (var k = first; k <= last; k++) QueueCandleClose(k);
            }
            else if (first <= last && Enumerable.Range(first, last - first + 1).Any(k => !_prCapturedBuckets.Contains(k)))
            {
                SimPriceActionMarkdownWriter.AppendNote(_prRun,
                    $"Salto de reproducción {EasternTime(prev.Value):HH:mm:ss} → {EasternTime(uptoUtc):HH:mm:ss}: sin imágenes de cierre de vela");
            }
        }

        // The 16:00 candle closes when the clock crosses 16:00 — which only happens if the data has a
        // tick at/after 16:00. Otherwise close it on the last RTH tick.
        if (_prContinuous && _prLastRthIdx >= 0 && targetIdx >= _prLastRthIdx) QueueCandleClose(25);
    }

    private void QueueCandleClose(int k)
    {
        if (_prRun == null || !_prCapturedBuckets.Add(k)) return; // each candle is imaged once per loaded day
        var label = (PrRthStart + TimeSpan.FromMinutes(15 * (k + 1))).ToString(@"hh\:mm\:ss");
        EnqueuePrCapture(new PrCaptureRequest(_prRun, label, label.Replace(":", "") + ".png", IsEvent: false));
    }

    private void RecordPriceActionEvent(BbMomentumEvent ev, string description)
    {
        if (_prRun == null || (ev.Kind != BbMomentumEventKind.Validation && ev.Kind != BbMomentumEventKind.Touch)) return;
        var timeLabel = EasternTime(ev.TimeUtc).ToString("HH:mm:ss.fff");
        var label = $"{timeLabel} — {description}";
        if (!_prContinuous)
        {
            SimPriceActionMarkdownWriter.AppendEvent(_prRun, label, null, "sin imagen: salto de reproducción");
            return;
        }
        var fileName = $"{timeLabel.Replace(":", "").Replace(".", "")}_{(ev.Kind == BbMomentumEventKind.Validation ? "val" : "touch")}_{(ev.Bullish ? "bull" : "bear")}.png";
        EnqueuePrCapture(new PrCaptureRequest(_prRun, label, fileName, IsEvent: true));
    }

    private void EnqueuePrCapture(PrCaptureRequest req)
    {
        _prQueue.Enqueue(req);
        if (!_prWorking) _ = DrainPrQueueAsync();
    }

    private async Task DrainPrQueueAsync()
    {
        _prWorking = true;
        try
        {
            while (_prQueue.Count > 0 && !IsDisposed)
            {
                var req = _prQueue.Dequeue();
                try
                {
                    await Task.Delay(PriceActionPaintDelay); // let the charts paint the tick that triggered this
                    if (IsDisposed) break;
                    string? imagePath = null;
                    using (var img = await CaptureCombinedPanels12Async())
                    {
                        if (img != null)
                        {
                            Directory.CreateDirectory(req.Run.ImageFolder);
                            imagePath = Path.Combine(req.Run.ImageFolder, req.FileName);
                            img.Save(imagePath, System.Drawing.Imaging.ImageFormat.Png);
                        }
                    }
                    if (req.SetupDetails != null)
                    {
                        SimPriceActionMarkdownWriter.AppendSetup(req.Run, req.Label, req.SetupDetails, imagePath, "sin imagen: captura no disponible");
                        LogSimEvent(imagePath != null ? $"[Señales PUT/CALL] Imagen guardada: {Path.GetFileName(imagePath)}" : "[Señales PUT/CALL] Sin imagen: captura no disponible");
                    }
                    else if (req.IsEvent) SimPriceActionMarkdownWriter.AppendEvent(req.Run, req.Label, imagePath, "sin imagen: captura no disponible");
                    else SimPriceActionMarkdownWriter.AppendCandleClose(req.Run, req.Label, imagePath);
                }
                catch
                {
                    // A failed screenshot must never break playback — note it and move on.
                    if (req.SetupDetails != null) SimPriceActionMarkdownWriter.AppendSetup(req.Run, req.Label, req.SetupDetails, null, "sin imagen: captura no disponible");
                    else if (req.IsEvent) SimPriceActionMarkdownWriter.AppendEvent(req.Run, req.Label, null, "sin imagen: captura no disponible");
                    else SimPriceActionMarkdownWriter.AppendCandleClose(req.Run, req.Label, null);
                }
            }
        }
        finally { _prWorking = false; }
    }

    // The combined panels with the 1-minute candle window to their right, when that window is open (otherwise the same picture). Takes
    // ownership of the combined image.
    private async Task<Bitmap?> WithOneMinuteImageAsync(Bitmap? combined)
    {
        if (combined == null || _candleDetail == null || _candleDetail.IsDisposed) return combined;
        using var oneMinute = await _candleDetail.CaptureImageAsync();
        if (oneMinute == null) return combined;
        try
        {
            const int gap = 4;
            var wide = new Bitmap(combined.Width + gap + oneMinute.Width, Math.Max(combined.Height, oneMinute.Height));
            using (var g = Graphics.FromImage(wide))
            {
                g.Clear(Color.Black);
                g.DrawImage(combined, 0, 0, combined.Width, combined.Height);
                g.DrawImage(oneMinute, combined.Width + gap, 0, oneMinute.Width, oneMinute.Height);
            }
            combined.Dispose();
            return wide;
        }
        catch { return combined; }
    }

    // Panel 1 (1h) + panel 2 (15m RTH) side by side, same layout and header strips as the live app's combined image.
    private async Task<Bitmap?> CaptureCombinedPanels12Async()
    {
        Bitmap? hourly = null, rth = null;
        try
        {
            hourly = await _hourlyChart.CaptureImageAsync();
            rth = await _rthChart.CaptureImageAsync();
            if (hourly == null || rth == null) return null;

            const int gap = 4;
            var scale = CombinedChartHeader.ScaleFor(hourly, _hourlyChart);
            var stripH = CombinedChartHeader.StripHeight(scale);
            var combined = new Bitmap(hourly.Width + gap + rth.Width, Math.Max(hourly.Height, rth.Height) + stripH);
            using var g = Graphics.FromImage(combined);
            g.Clear(Color.Black);
            CombinedChartHeader.Draw(g, 0, hourly.Width, scale, _hourlyChart.HeaderTitle, _hourlyChart.TrendHeaderSegments());
            g.DrawImage(hourly, 0, stripH);
            var rthX = hourly.Width + gap;
            CombinedChartHeader.Draw(g, rthX, rth.Width, scale, _rthChart.HeaderTitle, _rthChart.TrendHeaderSegments());
            g.DrawImage(rth, rthX, stripH);
            return combined;
        }
        catch
        {
            return null;
        }
        finally
        {
            hourly?.Dispose();
            rth?.Dispose();
        }
    }

    private void BuildGoToTimeButtons()
    {
        var hourButtons = new List<Button>();
        var hours = new[] { 9, 10, 11, 12, 13, 14, 15 }; // RTH: 9:30-16:00 ET
        for (int i = 0; i < hours.Length; i++)
        {
            var hour = hours[i];
            var btn = new Button { Text = hour.ToString(), Location = new Point(i * 40, 0), Size = new Size(36, 24) };
            btn.Click += (s, e) =>
            {
                _goToHour = hour;
                foreach (var b in hourButtons) b.BackColor = SystemColors.Control;
                btn.BackColor = Color.LightGreen;
                TryJumpToSelectedTime();
            };
            hourButtons.Add(btn);
            _pnlGoToTime.Controls.Add(btn);
        }

        var minuteButtons = new List<Button>();
        var minutes = new[] { 0, 15, 30, 45 };
        for (int i = 0; i < minutes.Length; i++)
        {
            var minute = minutes[i];
            var btn = new Button { Text = minute.ToString("D2"), Location = new Point(i * 40, 30), Size = new Size(36, 24) };
            btn.Click += (s, e) =>
            {
                _goToMinute = minute;
                foreach (var b in minuteButtons) b.BackColor = SystemColors.Control;
                btn.BackColor = Color.LightGreen;
                TryJumpToSelectedTime();
            };
            minuteButtons.Add(btn);
            _pnlGoToTime.Controls.Add(btn);
        }
    }

    // Shared by TryJumpToSelectedTime ("Ir a hora") and LoadSelectedDay (lands on 9:30 ET on load,
    // per explicit request) — _steps are ~6s poll snapshots, not exactly on the minute, so
    // "closest" (not "exact match") is what actually lands on the requested time.
    private int FindClosestStepIndex(DateTime targetUtc, out TimeSpan closestDiff)
    {
        var closestIndex = 0;
        closestDiff = TimeSpan.MaxValue;
        for (int i = 0; i < _steps.Count; i++)
        {
            var diff = (_steps[i].Time - targetUtc).Duration();
            if (diff < closestDiff) { closestDiff = diff; closestIndex = i; }
        }
        return closestIndex;
    }

    // Jumps to whichever loaded step is closest to hour:minute on the currently loaded
    // _simDate — steps are ~6s poll snapshots, not exactly on the minute, so "closest" (not
    // "exact match") is what actually lands on the requested 15-min candle.
    private void TryJumpToSelectedTime()
    {
        if (_goToHour is not { } hour || _goToMinute is not { } minute) return;
        if (_steps.Count == 0) return;

        var targetEastern = _simDate.ToDateTime(new TimeOnly(hour, minute));
        var targetUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(targetEastern, DateTimeKind.Unspecified), EasternZone);

        var closestIndex = FindClosestStepIndex(targetUtc, out var closestDiff);

        // Same "recording gap" case StepOneMinute logs — if the closest available step is far from
        // the requested hour:minute (a real hole in the recorded data, not just polling
        // granularity), say so instead of silently landing somewhere unexpected.
        if (closestDiff > TimeSpan.FromMinutes(10))
        {
            LogSimEvent(
                $"[Hueco de datos] No hay registros cerca de {hour:D2}:{minute:D2} — el paso disponible más cercano es " +
                $"{EasternTime(_steps[closestIndex].Time):HH:mm:ss} ({closestDiff.TotalMinutes:F0} min de diferencia).");
        }

        SyncTo(targetUtc, forceGrid: true); // candles at the requested hour; the chain at the last step at or before it
    }

    private void LoadSymbols()
    {
        var symbols = TickerSettingsStore.Load().Select(t => t.Symbol).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        _cmbSymbol.Items.Clear();
        foreach (var s in symbols) _cmbSymbol.Items.Add(s);
        if (_cmbSymbol.Items.Count == 0) return;

        // Defaults to Form1's OWN ticker when available — same idea as TimeframeViewerForm.LoadSymbols
        // — falls back to the first symbol in the list otherwise.
        var ownSymbolIndex = _ownSymbol is { } ownSymbol ? symbols.IndexOf(ownSymbol) : -1;
        _cmbSymbol.SelectedIndex = ownSymbolIndex >= 0 ? ownSymbolIndex : 0;
    }

    private void RefreshAvailableDates()
    {
        _cmbDate.Items.Clear();
        if (_cmbSymbol.SelectedItem is not string symbol) return;

        _availableDates = SimulationDataLoader.GetAvailableDates(symbol);
        foreach (var d in _availableDates) _cmbDate.Items.Add(d.ToString("yyyy-MM-dd"));
        if (_cmbDate.Items.Count > 0) _cmbDate.SelectedIndex = 0;
        RefreshExpirations();
    }

    // Lists the expirations available for the selected symbol/day, nearest selected by default;
    // disabled when there's only one (nothing to choose).
    private void RefreshExpirations()
    {
        _cmbExp.Items.Clear();
        if (_cmbSymbol.SelectedItem is string symbol && _cmbDate.SelectedItem is string dateStr && DateOnly.TryParse(dateStr, out var date))
            foreach (var e in SimulationDataLoader.GetAvailableExpirations(symbol, date)) _cmbExp.Items.Add(e.ToString("yyyy-MM-dd"));
        if (_cmbExp.Items.Count > 0) _cmbExp.SelectedIndex = 0;
        _cmbExp.Enabled = _cmbExp.Items.Count > 1;
    }

    private async void LoadSelectedDay()
    {
        if (_cmbSymbol.SelectedItem is not string symbol) return;
        if (_cmbDate.SelectedItem is not string dateStr || !DateOnly.TryParse(dateStr, out var date)) return;

        PausePlay();
        _forcedStrikes.Clear();

        // New day — the "Trigger Call/Put" wick-armed state itself resets inside SimulatedChartPanel
        // (keyed off simDate), but the Ask/Bid/PnL tracking here (and the Stk Call/Put toggles
        // driving it) live in THIS form, so they need their own reset.
        _callTrack.Entries.Clear();
        _callTrack.Manual = false;
        _putTrack.Entries.Clear();
        _putTrack.Manual = false;
        _callMinMax.Clear();
        _putMinMax.Clear();
        _resetStkOn = false;

        var tickers = TickerSettingsStore.Load();
        _ticker = tickers.FirstOrDefault(t => t.Symbol == symbol);
        if (_ticker == null)
        {
            MessageBox.Show($"No hay configuración de rango para {symbol} en la tabla de Tickers.",
                "Simulador", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _symbol  = symbol;
        _simDate = date;
        _rthChart.ResetWickStateForDay(date); // see its own comment — must happen before any arrow gets drawn
        _hourlyChart.WatchStartDate = date; // Piso/Techo Cruce/Rebote must not fire against backfilled prior-context candles
        _simExp  = _cmbExp.SelectedItem is string expStr && DateOnly.TryParse(expStr, out var expDate) ? expDate : null;
        _steps   = SimulationDataLoader.LoadDay(symbol, date, _simExp, extendToClose: true);
        // Same amount of surrounding context the live charts default to (7 days for 1h, 3 for the
        // two 15m panels) — see ChartPanel.LoadHistoryAsync's visibleDays.
        _hourlyCandles   = SimulationDataLoader.LoadHourlyCandlesWithContext(symbol, date);
        _intradayCandles = SimulationDataLoader.LoadUnderlyingCandlesWithContext(symbol, date, contextDays: 3);
        _tickPlayIndex   = -1; // stale index into the OLD day's _intradayCandles — reseed lazily (StepTick/StartTickPlayClock) against the new one
        _premarketLineFinalizedForDay = false;

        // Lands on the RTH open (9:30:00 ET) instead of index 0 (the day's first recorded step,
        // which is often well before 9:30 — premarket ticks) per explicit request. Same
        // closest-step search TryJumpToSelectedTime uses for "Ir a hora".
        int? openGapWarningIndex = null;
        TimeSpan openGapWarningDiff = default;
        if (_steps.Count > 0)
        {
            var marketOpenEastern = date.ToDateTime(new TimeOnly(9, 30));
            var marketOpenUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(marketOpenEastern, DateTimeKind.Unspecified), EasternZone);
            var closestIndex = FindClosestStepIndex(marketOpenUtc, out var closestDiff);
            _currentIndex = closestIndex;
            if (closestDiff > TimeSpan.FromMinutes(10))
            {
                openGapWarningIndex = closestIndex;
                openGapWarningDiff = closestDiff;
            }
        }
        else
        {
            _currentIndex = -1;
        }

        _dgvTrades.Rows.Clear();
        _openSimTrades.Clear();

        _txtEventLog.Clear();
        if (openGapWarningIndex is { } gapIdx)
        {
            LogSimEvent(
                $"[Hueco de datos] No hay registros cerca de 09:30 — el paso disponible más cercano es " +
                $"{EasternTime(_steps[gapIdx].Time):HH:mm:ss} ({openGapWarningDiff.TotalMinutes:F0} min de diferencia).");
        }
        InitBbForLoadedDay();
        InitPriceActionForLoadedDay();
        _simSmaWatchHasBaseline.Clear();
        _simSmaWatchLastSide.Clear();
        _simSmaWatchFiredFor.Clear();
        // EvaluateDailyBounce(); // disabled on request, like the live chart's (nothing deleted): uncomment to bring it back
        EvaluatePisoTecho();

        // A new day's candles are about to load — clear each chart's stuck pan/zoom from
        // whatever day was showing before, so this day's 9:30 candle lands at the real open
        // instead of wherever the previous day's view happened to be scrolled/zoomed to.
        await Task.WhenAll(
            _hourlyChart.ResetViewForNewDayAsync(),
            _rthChart.ResetViewForNewDayAsync(),
            _fullChart.ResetViewForNewDayAsync());

        // Blue premarket line — panels 1/2 only, per explicit request, same primitive the live
        // chart's own Charts tab uses. Pinned at this simulated day's 9:30 ET open; fed per-tick by
        // RenderChartsUpToTime below while the replay is still before that time.
        var sessionOpenEastern = date.ToDateTime(new TimeOnly(9, 30));
        var sessionOpenUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(sessionOpenEastern, DateTimeKind.Unspecified), EasternZone);
        var sessionOpenFakeEpoch = SimulatedChartPanel.ToFakeUtcEpochSeconds(sessionOpenUtc);
        // Awaited (not fire-and-forget) — RenderCurrentStep below immediately fires its own
        // UpdatePreMarketLineAsync call, which is a silent no-op until the primitive is actually
        // armed (_armed=true, set by startPreMarketLine's own JS). Without waiting here first, that
        // very first update could race ahead of the arm call and get dropped, delaying the line's
        // first appearance until the next step/tick instead of the moment the day's data loads.
        await Task.WhenAll(
            _hourlyChart.StartPreMarketLineAsync(sessionOpenFakeEpoch),
            _rthChart.StartPreMarketLineAsync(sessionOpenFakeEpoch));

        UpdateStepButtons();
        RenderCurrentStep();
    }

    // Ported from ChartPanel.EvaluateSmaCrossWatches — reads the SAME real SmaDailyWatchStore the
    // Live Chart's Daily popup arms (not a Simulator-specific store), so watches armed for real
    // trading also fire while replaying any day. Per-day state, reset in LoadSelectedDay so each
    // simulated day starts unbiased. Log-only (LogSimEvent), no Telegram/EventLogStore — same
    // convention as every other Simulator signal except Demand/Supply Zone rebound.
    private readonly HashSet<int> _simSmaWatchHasBaseline = new();
    private readonly Dictionary<int, bool> _simSmaWatchLastSide = new();
    private readonly HashSet<int> _simSmaWatchFiredFor = new();

    private void EvaluateSmaCrossWatches(decimal livePrice)
    {
        var periods = SmaDailyWatchStore.Load(_symbol);
        if (periods.Count == 0) return;

        var daily = CandleAggregation.AggregateToDaily(_hourlyCandles).Where(d => d.Date < _simDate).ToList();
        var closes = daily.Select(d => d.Candle.Close).ToList();
        closes.Add(livePrice);
        var lastIdx = closes.Count - 1;

        foreach (var period in periods)
        {
            if (_simSmaWatchFiredFor.Contains(period)) continue;

            var sma = DailySma(closes, period, lastIdx);
            if (sma == null) continue;

            var above = livePrice > sma.Value;
            if (!_simSmaWatchHasBaseline.Contains(period))
            {
                _simSmaWatchHasBaseline.Add(period);
                _simSmaWatchLastSide[period] = above;
                continue;
            }

            if (_simSmaWatchLastSide[period] == above) continue;
            _simSmaWatchLastSide[period] = above;

            _simSmaWatchFiredFor.Add(period);
            var direction = above ? "al alza" : "a la baja";
            var pisoTechoLabel = above ? "Techo" : "Piso";
            LogSimEvent($"{_symbol} rompió el {pisoTechoLabel} {period} (Diario) {direction}");
        }
    }

    // Ported from ChartPanel.EvaluateDailyBounce, once per load (not per step) — checks the last
    // daily candle BEFORE _simDate (i.e. "yesterday" relative to the replayed day) against the
    // daily SMA20, same case-1/case-2 bounce formula as Cross-SMA. Log-only, no Telegram.
    private void EvaluateDailyBounce()
    {
        var daily = CandleAggregation.AggregateToDaily(_hourlyCandles).Where(d => d.Date < _simDate).ToList();
        const int period = 20;
        if (daily.Count < period + 1) return;

        var bars = daily.Select(d => d.Candle).ToList();
        var justClosed = bars[^1];

        decimal sum = 0;
        for (int i = bars.Count - period; i < bars.Count; i++) sum += bars[i].Close;
        var sma20 = sum / period;

        var isGreen = justClosed.Close > justClosed.Open;
        var isRed   = justClosed.Close < justClosed.Open;
        const decimal proximityRatio = 0.30m;

        var bouncedDown = justClosed.Open < sma20 && isRed &&
            (justClosed.High > sma20
                ? justClosed.Close < sma20
                : (sma20 - justClosed.High) < proximityRatio * (justClosed.High - justClosed.Close));

        var bouncedUp = justClosed.Open > sma20 && isGreen &&
            (justClosed.Low < sma20
                ? justClosed.Close > sma20
                : (justClosed.Low - sma20) < proximityRatio * (justClosed.Close - justClosed.Low));

        if (!bouncedDown && !bouncedUp) return;

        var direction = bouncedUp ? "al alza" : "a la baja";
        LogSimEvent($"Rebote {direction} en Diario");
    }

    // Ported from ChartPanel.EvaluateDailyPmAndBb — "D.PM"/"BB" (Daily) labels + solid yellow
    // reference line on the 1h panel, relayed to the RTH/RTH+Overnight panels same as the
    // Piso/Techo line, so the simulator replicates exactly what the live app would be showing at
    // this point in the replayed session. Recomputed every step (cheap in-memory math over
    // _hourlyCandles, already fully loaded — no disk I/O concern the live version has to throttle
    // for), using the step's own spot price as "today"'s (i.e. _simDate's) still-forming close.
    private void EvaluateDailyPmAndBb(decimal livePrice)
    {
        var daily = CandleAggregation.AggregateToDaily(_hourlyCandles).Where(d => d.Date < _simDate).ToList();
        var closes = daily.Select(d => d.Candle.Close).ToList();
        closes.Add(livePrice);

        var lastIdx = closes.Count - 1;
        const int period = 20;
        const decimal mult = 2m;

        var smaToday = DailySma(closes, period, lastIdx);
        var smaTwoDaysAgo = DailySma(closes, period, lastIdx - 2);
        if (smaToday != null && smaTwoDaysAgo != null && smaToday != smaTwoDaysAgo)
        {
            var pmBullish = smaToday > smaTwoDaysAgo;
            _ = _hourlyChart.MarkDailyPuntoMedioAsync(pmBullish);
        }

        var bandsToday = DailyBollingerBandsAt(closes, period, lastIdx, mult);
        var bandsYesterday = DailyBollingerBandsAt(closes, period, lastIdx - 1, mult);
        if (bandsToday != null && bandsYesterday != null)
        {
            var widthToday = bandsToday.Value.Upper - bandsToday.Value.Lower;
            var widthYesterday = bandsYesterday.Value.Upper - bandsYesterday.Value.Lower;
            var open = widthToday > widthYesterday;
            _ = _hourlyChart.MarkDailyBbAsync(open);

            // Bollinger Band lines themselves (white, 1h panel only) — same as ChartPanel's live
            // version, per explicit request.
            var sessionStartForBands = GetSessionStartFakeEpoch();
            _ = _hourlyChart.MarkDailyBollingerBandsAsync(bandsToday.Value.Upper, bandsToday.Value.Lower, sessionStartForBands);
        }

        if (smaToday != null)
        {
            var sessionStart = GetSessionStartFakeEpoch();
            _ = _hourlyChart.MarkDailyPmLineAsync(smaToday.Value, sessionStart);
            _ = _rthChart.MarkDailyPmLineAsync(smaToday.Value, sessionStart);
            _ = _fullChart.MarkDailyPmLineAsync(smaToday.Value, sessionStart);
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

    private static (decimal Upper, decimal Lower)? DailyBollingerBandsAt(List<decimal> closes, int period, int endIndex, decimal mult)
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

        return (mean + mult * stdDev, mean - mult * stdDev);
    }

    // Ported from ChartPanel.EvaluatePisoTechoPair, once per day load (not per step) — evaluates
    // the (20,40) and (100,200) SMA pairs against the hourly candles BEFORE _simDate (the
    // simulator's equivalent of "pre-market", since there's no real wall-clock here), then hands
    // both results to _hourlyChart to draw the labels and arm the Cruce/Rebote watches.
    private async void EvaluatePisoTecho()
    {
        var bars = _hourlyCandles
            .Where(c => TimeZoneInfo.ConvertTimeFromUtc(c.Time, EasternZone).Date < _simDate.ToDateTime(TimeOnly.MinValue))
            .OrderBy(c => c.Time)
            .ToList();

        var (result20, result40)   = EvaluatePisoTechoPair(bars, 20, 40);
        var (result100, result200) = EvaluatePisoTechoPair(bars, 100, 200);

        // If the replayed day's own opening price already broke a Piso (opened below it) or a
        // Techo (opened above it) before the SMA watch could ever fire, that label is stale —
        // drop it instead of arming a watch for something already invalidated. Mirrors
        // ChartPanel.ValidatePisoTechoAgainstOpen for the live app.
        var todaysFirstBar = _hourlyCandles
            .Where(c => TimeZoneInfo.ConvertTimeFromUtc(c.Time, EasternZone).Date == _simDate.ToDateTime(TimeOnly.MinValue))
            .OrderBy(c => c.Time)
            .FirstOrDefault();
        if (todaysFirstBar != null)
        {
            var openPrice = todaysFirstBar.Open;
            result20  = InvalidateIfBrokenByOpen(bars, 20, result20, openPrice);
            result40  = InvalidateIfBrokenByOpen(bars, 40, result40, openPrice);
            result100 = InvalidateIfBrokenByOpen(bars, 100, result100, openPrice);
            result200 = InvalidateIfBrokenByOpen(bars, 200, result200, openPrice);
        }

        await _hourlyChart.SetPisoTechoResultsAsync(result20, result40, result100, result200);

        // Piso/Techo reference line — mirrors each surviving SMA level onto the RTH and
        // RTH+Overnight charts (dashed, same color as that SMA on the 1h chart), same as the live
        // app (MultiChartForm's OnPisoTechoLevelReadyEvent forwarding). Also removes any leftover
        // line from a previous day load whose SMA no longer has a result this time.
        await ApplyPisoTechoRefLine(bars, 20, result20);
        await ApplyPisoTechoRefLine(bars, 40, result40);
        await ApplyPisoTechoRefLine(bars, 100, result100);
        await ApplyPisoTechoRefLine(bars, 200, result200);
    }

    // The day BEFORE _simDate's last hourly candle (its close) — the Piso/Techo reference line's
    // real anchor, per explicit request ("así estaba implementado"): born at the prior day's close,
    // running through the whole of the replayed day's RTH session — same as the live app's
    // identical GetTodaySessionStartFakeEpoch. _hourlyCandles already carries prior-day context
    // (SimulationDataLoader.LoadHourlyCandlesWithContext), so no extra fetch needed. Falls back to
    // 4:00 AM ET of the replayed day if no prior-day context is loaded (shouldn't normally happen).
    private long GetSessionStartFakeEpoch()
    {
        var prior = _hourlyCandles
            .Select(c => (Candle: c, Date: TimeZoneInfo.ConvertTimeFromUtc(c.Time, EasternZone).Date))
            .Where(x => x.Date < _simDate.ToDateTime(TimeOnly.MinValue))
            .ToList();

        if (prior.Count > 0)
        {
            var prevDate = prior.Max(x => x.Date);
            var lastBar = prior.Where(x => x.Date == prevDate).OrderBy(x => x.Candle.Time).Last().Candle;
            return SimulatedChartPanel.ToFakeUtcEpochSeconds(lastBar.Time);
        }

        var fallbackEastern = _simDate.ToDateTime(new TimeOnly(4, 0));
        var fallbackUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(fallbackEastern, DateTimeKind.Unspecified), EasternZone);
        return SimulatedChartPanel.ToFakeUtcEpochSeconds(fallbackUtc);
    }

    // The replayed day's 16:00 ET close — so the Piso/Techo reference line stops there instead of
    // running off to the chart's own right edge.
    private long GetSessionEndFakeEpoch()
    {
        var sessionEndEastern = _simDate.ToDateTime(new TimeOnly(16, 0));
        var sessionEndUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(sessionEndEastern, DateTimeKind.Unspecified), EasternZone);
        return SimulatedChartPanel.ToFakeUtcEpochSeconds(sessionEndUtc);
    }

    private async Task ApplyPisoTechoRefLine(List<CandleData> bars, int period, string? result)
    {
        if (result != null && bars.Count >= period)
        {
            decimal sum = 0;
            for (int i = bars.Count - period; i < bars.Count; i++) sum += bars[i].Close;
            var sma = sum / period;
            var sessionStart = GetSessionStartFakeEpoch();
            var sessionEnd   = GetSessionEndFakeEpoch();
            await _rthChart.MarkPisoTechoRefLineAsync(period, sma, sessionStart, sessionEnd);
            await _fullChart.MarkPisoTechoRefLineAsync(period, sma, sessionStart, sessionEnd);
        }
        else
        {
            await _rthChart.RemovePisoTechoRefLineAsync(period);
            await _fullChart.RemovePisoTechoRefLineAsync(period);
        }
    }

    private static string? InvalidateIfBrokenByOpen(List<CandleData> bars, int period, string? result, decimal openPrice)
    {
        if (result == null || bars.Count < period) return result;

        decimal sum = 0;
        for (int i = bars.Count - period; i < bars.Count; i++) sum += bars[i].Close;
        var sma = sum / period;

        var broken = result == "Piso" ? openPrice < sma : openPrice > sma;
        return broken ? null : result;
    }

    // Returns (fastResult, slowResult) — each independently "Piso", "Techo", or null. Alignment
    // comes from the pair (fast vs slow), but whether each SMA individually still counts as
    // Piso/Techo depends on price vs THAT SMA specifically, since price can open between the two
    // (e.g. bearish alignment with price between them: the slow SMA is still Techo, the fast one
    // isn't — see ChartPanel.EvaluatePisoTechoPair for the full rationale).
    private static (string? FastResult, string? SlowResult) EvaluatePisoTechoPair(List<CandleData> bars, int fastPeriod, int slowPeriod)
    {
        if (bars.Count < slowPeriod) return (null, null);

        decimal SmaOf(int period)
        {
            decimal sum = 0;
            for (int i = bars.Count - period; i < bars.Count; i++) sum += bars[i].Close;
            return sum / period;
        }

        var fast  = SmaOf(fastPeriod);
        var slow  = SmaOf(slowPeriod);
        if (fast == slow) return (null, null);
        var price = bars[^1].Close;
        var bearish = fast < slow;

        string? EvalSingle(decimal sma) => bearish ? (price < sma ? "Techo" : null) : (price > sma ? "Piso" : null);
        return (EvalSingle(fast), EvalSingle(slow));
    }

    private void Step(int direction)
    {
        if (_steps.Count == 0) return;
        var next = _currentIndex + direction;
        if (next < 0 || next >= _steps.Count) return;
        SyncTo(_steps[next].Time, next, forceGrid: true);
    }

    // Advances roughly 1 real minute of steps in one click — before ~11am the poll cycle is every
    // ~6s, so reaching a trade's outcome a few minutes out means many individual ▶ clicks;
    // pressing this once does the same walk automatically. Every step strictly between the
    // current one and the target gets processed through RefreshOpenSimTradesPnL (PnL, Min/Max,
    // auto-close-at-target) exactly as if ▶ had been clicked that many times — not skipped over —
    // so an open trade's Min/Max PnL% and any auto-close in between are captured correctly, not
    // just the state at the final minute mark.
    private void StepOneMinute()
    {
        if (_steps.Count == 0 || _currentIndex < 0) return;

        var clock = _lastChartClockUtc != DateTime.MinValue && _lastChartClockUtc >= _steps[_currentIndex].Time ? _lastChartClockUtc : _steps[_currentIndex].Time;
        var targetTime = clock.AddMinutes(1);
        var targetIndex = _steps.FindLastIndex(s => s.Time <= targetTime);

        // Granularity dropped below 1/min at this point in the day (e.g. after ~11am) — the very
        // next step is already more than a minute out. Still advance one step, same as ▶, instead
        // of doing nothing.
        if (targetIndex <= _currentIndex)
        {
            if (_currentIndex + 1 >= _steps.Count) return;
            targetIndex = _currentIndex + 1;
            targetTime = _steps[targetIndex].Time;

            // This isn't just "granularity below 1/min" — it's a genuine RECORDING GAP (the app
            // wasn't polling/running for a real stretch of the session), so the next available step can be hours later.
            // Log it so it reads as a known data limitation instead of a bug.
            var gap = _steps[targetIndex].Time - _steps[_currentIndex].Time;
            if (gap > TimeSpan.FromMinutes(5))
            {
                LogSimEvent(
                    $"[Hueco de datos] Sin registros entre {EasternTime(_steps[_currentIndex].Time):HH:mm:ss} y " +
                    $"{EasternTime(_steps[targetIndex].Time):HH:mm:ss} ({gap.TotalMinutes:F0} min) — avanzando al siguiente paso disponible.");
            }
        }

        SyncTo(targetTime, targetIndex, forceGrid: true); // skipped steps still run through RefreshOpenSimTradesPnL
    }

    private void UpdateStepButtons()
    {
        // Manual navigation disabled while playing — re-enabled the moment Pause is clicked (or
        // Play auto-pauses at the end of the data) so the user can step manually before resuming.
        _btnAtras.Enabled     = !_isPlaying && _currentIndex > 0;
        _btnAdelante.Enabled  = !_isPlaying && _currentIndex >= 0 && _currentIndex < _steps.Count - 1;
        _btnPlus1Min.Enabled  = _btnAdelante.Enabled;
        _btnPlayPause.Enabled = _isPlaying || (_currentIndex >= 0 && _currentIndex < _steps.Count - 1);

        // Same "disabled while Play is running" rule as the grid-driven pair — Real Time Play
        // already owns _tickPlayIndex via its own timer; a manual click mid-Play would race it.
        _btnTickAtras.Enabled    = !_isPlaying && _intradayCandles.Count > 0 && _tickPlayIndex != 0;
        _btnTickAdelante.Enabled = !_isPlaying && _intradayCandles.Count > 0 && _tickPlayIndex != _intradayCandles.Count - 1;
    }

    private void RenderCurrentStep()
    {
        // Charts render FIRST, not after — RenderChartsUpToTime is what actually evaluates the
        // "Trigger Call/Put" wick analysis and arms _callTrack/_putTrack (via
        // SimulatedChartPanel.OnWickTriggerEvent). RenderGridForStep below reads that same-step
        // state for its Ask/Bid/PnL% label update; the old order (grid first) made it always read
        // LAST step's state, so the label almost never caught the trigger before its 1st-15m-candle
        // window closed when stepping forward with ▶/"+1 Min".
        if (_currentIndex >= 0 && (!_realTimeMode || !_isPlaying))
            RenderChartsUpToTime(_steps[_currentIndex].Time);

        RenderGridForStep();
    }

    // Grid/PnL half of RenderCurrentStep — extracted so StepTick (the independent candle-clock
    // ◀/▶ buttons) can drive the grid off the tick clock's OWN position without also re-rendering
    // the charts off _currentIndex's (coarser) step time, which would immediately undo whatever
    // candle position StepTick just moved to.
    // ---- "Graph Call" / "Graph Put" (1-minute window): the Ask of the 4 OTM strikes nearest to the spot at the chosen minute, fed with every
    // step that reaches the options grid (and trimmed when the replay goes back). One window per side.
    private sealed class StrikeGraph
    {
        public required StrikeGraphForm Window;
        public required int FromStep;                 // the last chain reading at / before the end of the chosen minute
        public required DateTime MinuteUtc;
        public required List<decimal> Strikes;        // fixed for the life of the graph
        public int ShownStep = -2;
        public string MarksSignature = string.Empty;
        public int? SpanMinutes;                      // a one-candle graph (the "Ask/Bid" button)
    }
    private readonly Dictionary<bool, StrikeGraph> _strikeGraphs = new(); // key: calls

    private void OpenStrikeGraph(DateTime minuteUtc, bool calls) => OpenStrikeGraph(minuteUtc, calls, askAndBid: false);

    private void OpenStrikeGraph(DateTime minuteUtc, bool calls, bool askAndBid, int? spanMinutes = null, IReadOnlyList<decimal>? explicitStrikes = null)
    {
        try
        {
            var from = _steps.FindLastIndex(s => s.Time <= minuteUtc.AddSeconds(59));
            if (from > _currentIndex) from = _currentIndex;
            if (from < 0) { LogSimEvent("[Graph] No hay cadena de opciones para ese minuto."); return; }
            var strikes = explicitStrikes != null ? explicitStrikes.OrderBy(k => k).ToList()
                : StrikeQuotePicker.Nearest(_steps[from].Quotes, calls, _steps[from].UnderlyingPrice).Select(q => q.Strike).OrderBy(k => k).ToList();
            if (strikes.Count == 0) { LogSimEvent("[Graph] No hay strikes con Bid y Ask en ese minuto."); return; }
            var window = _strikeGraphs.TryGetValue(calls, out var old) && !old.Window.IsDisposed ? old.Window : null;
            if (window == null)
            {
                window = new StrikeGraphForm($"strikegraph_sim_{(calls ? "Call" : "Put")}");
                var opened = window;
                opened.FormClosed += (s, e) =>
                {
                    if (_strikeGraphs.TryGetValue(calls, out var g) && g.Window == opened) _strikeGraphs.Remove(calls);
                };
                opened.Show(this);
            }
            _strikeGraphs[calls] = new StrikeGraph { Window = window, FromStep = from, MinuteUtc = minuteUtc, Strikes = strikes, SpanMinutes = spanMinutes };
            if (askAndBid) window.ShowAskAndBid();
            window.Activate();
            UpdateStrikeGraphs();
        }
        catch (Exception ex) { LogSimEvent($"[Graph] No se pudo abrir el gráfico: {ex.Message}"); }
    }

    // The trades of the simulator's grid (open or closed), as seconds of the Eastern day, for the white circles.
    private List<GraphTradeMark> SimTradeMarks()
    {
        var marks = new List<GraphTradeMark>();
        foreach (DataGridViewRow row in _dgvTrades.Rows)
        {
            try
            {
                var type = row.Cells["colSimType"].Value?.ToString();
                if (type == null || !TimeSpan.TryParse(row.Cells["colSimTime"].Value?.ToString(), out var entry)
                    || !decimal.TryParse(row.Cells["colSimStrike"].Value?.ToString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var strike)) continue;
                int? exitSec = TimeSpan.TryParse(row.Cells["colSimExitTime"].Value?.ToString(), out var exit) && exit >= entry ? (int)exit.TotalSeconds : null;
                marks.Add(new GraphTradeMark(string.Equals(type, "CALL", StringComparison.OrdinalIgnoreCase), strike, (int)entry.TotalSeconds, exitSec));
            }
            catch { /* a row that cannot be read is left out */ }
        }
        return marks;
    }

    private void UpdateStrikeGraphs()
    {
        var allMarks = _strikeGraphs.Count > 0 ? SimTradeMarks() : new List<GraphTradeMark>();
        foreach (var (calls, graph) in _strikeGraphs.ToList())
        {
            try
            {
                var marks = allMarks.Where(m => m.Calls == calls && graph.Strikes.Contains(m.Strike)).ToList();
                var signature = string.Join("|", marks.Select(m => $"{m.Strike}:{m.EntrySec}:{m.ExitSec}"));
                if (graph.Window.IsDisposed || (graph.ShownStep == _currentIndex && graph.MarksSignature == signature)) continue;
                graph.ShownStep = _currentIndex;
                graph.MarksSignature = signature;
                var side = calls ? OptionsTrader.Domain.Enums.OptionType.Call : OptionsTrader.Domain.Enums.OptionType.Put;
                var series = graph.Strikes.Select(k => new StrikeGraphSeries(k, new List<decimal[]>())).ToList();
                List<OptionQuoteDto>? previous = null;
                for (var i = graph.FromStep; i <= _currentIndex && i < _steps.Count; i++)
                {
                    var step = _steps[i];
                    if (graph.SpanMinutes is { } span && step.Time > graph.MinuteUtc.AddMinutes(span)) break; // a one-candle graph ends with its candle
                    // a step that only repeats the previous reading (a recording gap filled by the loader) is not a new point
                    if (ReferenceEquals(step.Quotes, previous)) continue;
                    previous = step.Quotes;
                    var seconds = (decimal)(int)EasternTime(step.Time).TimeOfDay.TotalSeconds;
                    foreach (var s in series)
                    {
                        var q = step.Quotes.FirstOrDefault(x => x.OptionType == side && x.StrikePrice == s.Strike);
                        if (q != null && q.Ask > 0m) s.Points.Add(new[] { seconds, q.Bid, q.Ask, step.UnderlyingPrice > 0m ? step.UnderlyingPrice : q.SpotPrice });
                    }
                }
                var start = EasternTime(graph.MinuteUtc);
                var title = $"{_symbol} {(calls ? "CALL" : "PUT")} — Ask desde {start:HH:mm} · {_simDate:yyyy-MM-dd} (Simulator)";
                graph.Window.SetData(title, (int)start.TimeOfDay.TotalSeconds, series,
                    _currentIndex < graph.FromStep ? "El replay está antes del minuto elegido" : null,
                    graph.SpanMinutes is { } spanMin ? (int)start.TimeOfDay.TotalSeconds + spanMin * 60 : null, marks);
            }
            catch { /* display only — never disturb the playback */ }
        }
    }

    // Another day was loaded: its graphs are gone with it.
    private void CloseStrikeGraphs()
    {
        foreach (var graph in _strikeGraphs.Values.ToList())
            if (!graph.Window.IsDisposed) graph.Window.Close();
        _strikeGraphs.Clear();
    }

    private void RenderGridForStep()
    {
        UpdateStrikeGraphs();
        UpdateStepButtons();
        if (_currentIndex < 0 || _ticker == null)
        {
            _lblStep.Text = "Sin datos cargados";
            return;
        }

        var step = _steps[_currentIndex];
        _lblStep.Text = $"Paso {_currentIndex + 1}/{_steps.Count} — {EasternTime(step.Time):HH:mm:ss} — Spot {step.UnderlyingPrice:F2}";
        // orange: past the last recorded options poll, the premiums on screen are that poll's (step.QuotesFrozenAt)
        _lblStep.ForeColor = step.QuotesFrozenAt != null ? Color.DarkOrange : SystemColors.ControlText;

        (_lastOtmCalls, _lastOtmPuts) = Form1.PopulateQuotesGrid(_dgvChain, step.Quotes, _ticker, applyCountsFilter: true, selectedCounts: _selectedCounts,
            forcedStrikes: ShownStrikes(step.Quotes), highlightedStrikes: ShownStrikes(step.Quotes));
        _ = UpdateTriggerStkLabelsAsync();
        _ = UpdateStkMinMaxAsync();

        // PopulateQuotesGrid computes its own Conts column from the REAL (persisted)
        // ContractsSettingsStore — override it here with the simulator's own local Contracts
        // selection instead, against the same Ask shown in this grid.
        foreach (DataGridViewRow row in _dgvChain.Rows)
        {
            var askCol = row.Tag?.ToString() == "PUT" ? "colPutAsk" : "colCallAsk";
            decimal.TryParse(row.Cells[askCol].Value?.ToString(), out var ask);
            row.Cells["colContracts"].Value = GetSimContractsValue(ask);
        }

        try { EvaluateDailyPmAndBb(step.UnderlyingPrice); } catch (Exception ex) { LogSimEvent($"[Diag] EvaluateDailyPmAndBb threw: {ex}"); }
        try { EvaluateSmaCrossWatches(step.UnderlyingPrice); } catch (Exception ex) { LogSimEvent($"[Diag] EvaluateSmaCrossWatches threw: {ex}"); }

        RefreshOpenSimTradesPnL(step);
    }

    // ◀/▶ for the independent candle clock (same _tickPlayIndex/_intradayCandles Real Time Play
    // already uses) — per explicit request, a separate pair of buttons that step the CHART one
    // tick at a time, with the options grid following along to whichever step is closest to (at or
    // before) that tick's own time, instead of the grid driving everything like the normal ◀/▶.
    private void StepTick(int direction)
    {
        if (_intradayCandles.Count == 0) return;
        if (_tickPlayIndex < 0)
        {
            // Not seeded yet (e.g. right after Cargar, before any Real Time Play) — start from
            // wherever the options-step clock currently is, same seeding StartTickPlayClock uses.
            var uptoUtc = _lastChartClockUtc != DateTime.MinValue ? _lastChartClockUtc : (_currentIndex >= 0 ? _steps[_currentIndex].Time : _intradayCandles[0].Time);
            _tickPlayIndex = FindClosestIntradayCandleIndex(uptoUtc);
            if (_tickPlayIndex < 0) _tickPlayIndex = 0;
        }

        var next = _tickPlayIndex + direction;
        if (next < 0 || next >= _intradayCandles.Count) return;
        _tickPlayIndex = next;

        SyncTo(_intradayCandles[next].Time, forceGrid: true);
        _tickPlayIndex = next; // SyncTo looks the index up by time; keep the exact tick even with repeated timestamps
    }

    // Double click on a panel-2 candle: the window shows that candle's 1-minute candles up to the replay
    // clock (_lastChartClockUtc). It follows the clock — redrawn from RenderChartsUpToTime — so a candle in
    // formation fills in minute by minute and stops changing once the clock passes its end.
    private async Task OpenCandleDetailAsync(DateTime bucketStartUtc, double? priceMin, double? priceMax, double? barSpacing, string? linesJson)
    {
        if (_candleDetail == null || _candleDetail.IsDisposed)
        {
            var window = new CandleDetailForm(_symbol, _rthChart.Height);
            // Double click on a 1-minute candle: the 4 nearest OTM strikes of its side, from the replayed chain — the step at/before
            // the last second of that minute (or the one the clock is on, for the minute still forming).
            window.StrikeProvider = (minuteUtc, bullish, forming, fixedStrikes) =>
            {
                var cutoff = forming ? _lastChartClockUtc : minuteUtc.AddSeconds(59);
                SimulationStep? step = null;
                for (var i = _steps.Count - 1; i >= 0; i--)
                    if (_steps[i].Time <= cutoff) { step = _steps[i]; break; }
                if (step == null || step.Quotes.Count == 0)
                    return new StrikeQuoteResult(Array.Empty<StrikeQuote>(), "sin datos de opciones en ese minuto");
                var picked = fixedStrikes != null
                    ? StrikeQuotePicker.ForStrikes(step.Quotes, bullish, fixedStrikes)
                    : StrikeQuotePicker.Nearest(step.Quotes, bullish, step.UnderlyingPrice);
                return new StrikeQuoteResult(picked, picked.Count == 0 ? "sin datos de opciones en ese minuto" : null, step.UnderlyingPrice);
            };
            // P-Line / .50 / 1.00 live in the 1-minute window itself; they need the contracts the position budget buys.
            window.EnableAnalysisBar(ask => int.TryParse(GetSimContractsValue(ask), out var n) ? n : 0);
            window.EnableStrikeGraphs((minuteUtc, calls) => OpenStrikeGraph(minuteUtc, calls));
            window.AttachPLines(_rthChart.PLines);
            _candleDetail = window;
            // a trade opened/closed while the window is open gets its rayita too
            Action<decimal, long, bool> onMark = (price, seconds, isClose) => window.AddTrade(price, seconds, isClose);
            _rthChart.OnEntrySpotMarked += onMark;
            window.FormClosed += (s2, e2) => _rthChart.OnEntrySpotMarked -= onMark;
            window.DockToRightOf(this, () => _rthChart.PointToScreen(Point.Empty).Y); // to the right of this window, level with panel 2
            _candleDetail.Show(this);
        }
        _candleDetail.DockIfStillDocked();
        try
        {
            await _candleDetail.ShowBucketAsync(bucketStartUtc,
                (start, end) => MinuteCandleStore.FromTicks(_intradayCandles, start, end, _lastChartClockUtc),
                start => _lastChartClockUtc < start.AddMinutes(15) ? MinuteBucketState.Forming : MinuteBucketState.Closed,
                freezeWhenClosed: false, priceMin, priceMax, barSpacing, () => _lastChartClockUtc, linesJson);
        }
        catch { /* diagnostics window — never disturb the playback */ }
    }

    // Extracted from RenderCurrentStep so the independent tick-driven Real Time chart clock
    // (_tickPlayTimer) can push chart updates without touching the options grid/PnL at all.
    private void RenderChartsUpToTime(DateTime uptoUtc)
    {
        _lastChartClockUtc = uptoUtc;
        _candleDetail?.MarkDirty(); // the candle-detail window follows the replay clock
        var targetIdx = LastIntradayIndexAtOrBefore(uptoUtc);

        // Time of the tick clock and the price of the last tick, bottom-right of panel 2 — same overlay
        // and format as the live Charts tab. Replaces the "Vela: HH:mm:ss" label that sat above the ◀/▶ Vela buttons.
        if (targetIdx >= 0)
            _rthChart.SetLastTickTime($"{EasternTime(uptoUtc):HH:mm:ss}    {_intradayCandles[targetIdx].Close:F2}");
        TrackPriceActionClock(uptoUtc, targetIdx);
        AdvanceBbDetector(targetIdx);

        var hourlyUpToNow   = _hourlyCandles.Where(c => c.Time <= uptoUtc).ToList();
        var intradayUpToNow = _intradayCandles.Where(c => c.Time <= uptoUtc).ToList();

        var rthCandles = CandleAggregation.AggregateToInterval(
            CandleAggregation.FilterSession(intradayUpToNow, rthOnly: true), 15, rthOnly: true);

        // Earliest candle currently on the RTH chart, in the same fake-epoch units DZ/SZ line
        // times use — lets the DZ/SZ mirror handler clamp a pre-market/after-hours click (which
        // has no equivalent candle on this RTH-only chart) to the RTH chart's left edge instead
        // of silently failing to draw.
        _rthChartMinFakeEpoch = rthCandles.Count > 0
            ? SimulatedChartPanel.ToFakeUtcEpochSeconds(rthCandles[0].Time)
            : (long?)null;

        // Synchronous, BEFORE the async CargarHastaPasoAsync calls below — see EvaluateWickTrigger's
        // own comment for why this can't just live inside that async chain.
        _rthChart.EvaluateWickTrigger(rthCandles, _simDate);

        _ = _hourlyChart.CargarHastaPasoAsync(
            CandleAggregation.AggregateToHourlyRthBuckets(hourlyUpToNow), visibleDays: 7, _simDate);
        _ = _rthChart.CargarHastaPasoAsync(rthCandles, visibleDays: 3, _simDate);
        _ = _rthChart.FeedBbVolAsync(_intradayCandles, _simDate, uptoUtc); // "Saliendo de Bollinger con Volatilidad", on the simulated clock
        _ = _fullChart.CargarHastaPasoAsync(CandleAggregation.AggregateToInterval(
            intradayUpToNow, 15, rthOnly: false), visibleDays: 3, _simDate);

        // Blue premarket line — panels 1/2 only. Per explicit request: this is a SIMULATION replaying
        // already-known history, not a live feed — instead of incrementally following whatever tick
        // is "current" as the user steps forward, read ahead and draw+freeze the line immediately at
        // "Cargar", anchored at today's first 15-min RTH candle's own Open — NOT the day's raw first
        // tick, which can be a premarket price that doesn't match where that candle (the only one
        // panel 2 ever actually shows, since it's RTH-only) visually opens — confirmed live as the
        // line landing off to the left of the real open. Fires exactly once per day (guarded by
        // _premarketLineFinalizedForDay); that candle doesn't exist until intradayUpToNow/rthCandles
        // has actually reached 9:30, so this naturally (and harmlessly) retries on the next render
        // until it does, rather than ever drawing a stale/wrong value in the meantime.
        if (!_premarketLineFinalizedForDay)
        {
            var todaysFirstRthCandle = rthCandles.FirstOrDefault(c => DateOnly.FromDateTime(EasternTime(c.Time)) == _simDate);
            if (todaysFirstRthCandle != null)
            {
                _premarketLineFinalizedForDay = true;
                _ = _hourlyChart.UpdatePreMarketLineAsync(todaysFirstRthCandle.Open);
                _ = _rthChart.UpdatePreMarketLineAsync(todaysFirstRthCandle.Open);
            }
        }

        // "Spot fuera de BB" red label — panel 2 (15m RTH) only, RTH hours only, per explicit
        // request ("igual que en tab charts panel 2"). intradayUpToNow's own last tick is the
        // current simulated spot; no context-day contamination risk here (unlike the premarket
        // case above) since today's RTH ticks are always the most recent chronologically once RTH
        // has started.
        // Any hour (premarket and after-hours too), like the live chart: no session filter.
        if (intradayUpToNow.Count > 0)
            _ = _rthChart.UpdateSpotOutsideBBAsync(intradayUpToNow[^1].Close);

        // P-Line alerts (panel 2): the spot at the chart clock against every armed line.
        if (intradayUpToNow.Count > 0) _rthChart.EvaluatePLineCross(intradayUpToNow[^1].Close);
    }

    // ----- Demo trades (practice only — separate from real/demo trades in Form1) -----

    private sealed record OpenSimTrade(DataGridViewRow Row, string OptionType, decimal StrikePrice, int Contracts, DateTime EntryTime, decimal EntryPrice, decimal TBid, bool SuppressAutoClose, string SpotColor, string PairId, bool Extra = false); // Extra: opened by an Ask click as one of the strikes between the ATM and the clicked one — no chart marks

    // Same alternating white/yellow-per-trade convention as Form1.NextEntrySpotColor — total
    // count across the session, not "how many currently open".
    private int _entrySpotColorCounter;
    private string NextEntrySpotColor() => (++_entrySpotColorCounter % 2 == 1) ? "#ffffff" : "#ffeb3b";
    private readonly List<OpenSimTrade> _openSimTrades = new();

    // step.Time / trade.EntryTime are real UTC (same convention as CandleData.Time, needed so the
    // chart's candlesUpToNow filter compares apples to apples) — converted to Eastern only at the
    // point of display/logging, same "disguise" pattern used elsewhere in this codebase.
    private static readonly TimeZoneInfo EasternZone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
    private static DateTime EasternTime(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, EasternZone);

    private void BuildChainColumns()
    {
        _dgvChain.Columns.Add("colSymbol", "Symbol");
        _dgvChain.Columns.Add("colRange", "Range");
        _dgvChain.Columns.Add("colCallSprd", "Sprd");
        _dgvChain.Columns.Add("colCallBid", "Bid");
        _dgvChain.Columns.Add("colCallAsk", "Ask");
        _dgvChain.Columns.Add("colSpot", "Spot");
        _dgvChain.Columns.Add("colStrikePrice", "Strike");
        _dgvChain.Columns.Add("colPutBid", "Bid");
        _dgvChain.Columns.Add("colPutAsk", "Ask");
        _dgvChain.Columns.Add("colPutSprd", "Sprd");
        _dgvChain.Columns.Add("colContracts", "Conts");
        _dgvChain.Columns.Add("colLevel", "Level");

        // Same per-column widths as Form1's real dgvQuotes (same column order too), instead of a
        // uniform halved width — so the chain grid reads exactly like the live one.
        int[] widths = { 80, 62, 33, 33, 33, 50, 60, 33, 33, 33, 48, 45 };
        for (int i = 0; i < _dgvChain.Columns.Count; i++) _dgvChain.Columns[i].Width = widths[i];
    }

    // Same column set (names/order) as Form1's real dgvTrades, so the simulator's practice trades
    // read exactly like the live grid. StrikePrice is a button column (not plain text) per request
    // — purely visual here, nothing depends on clicking it (unlike dgvQuotes' strike buttons,
    // which actually open a trade).
    private void BuildTradesColumns()
    {
        _dgvTrades.Columns.Add("colSimTime", "Time");
        _dgvTrades.Columns.Add("colSimType", "Type");
        _dgvTrades.Columns.Add(new DataGridViewButtonColumn { Name = "colSimStrike", HeaderText = "StrikePrice" });
        _dgvTrades.Columns.Add("colSimBid", "Bid");
        _dgvTrades.Columns.Add("colSimAsk", "Ask");
        _dgvTrades.Columns.Add("colSimContracts", "Conts");
        _dgvTrades.Columns.Add("colSimEntryPrice", "Entry");
        _dgvTrades.Columns.Add("colSimCBid", "C_Bid");
        _dgvTrades.Columns.Add("colSimTBid", "T_Bid");
        _dgvTrades.Columns.Add("colSimPnl", "PnL");
        _dgvTrades.Columns.Add("colSimPnlPct", "PnL_%");
        _dgvTrades.Columns["colSimPnlPct"].DefaultCellStyle.Font = new Font(_dgvTrades.Font, FontStyle.Bold);
        _dgvTrades.Columns.Add("colSimPnlTarget", "PnL_Tgt");
        _dgvTrades.Columns.Add("colSimExitTime", "ExitTime");
        var closeCol = new DataGridViewButtonColumn { Name = "colSimClose", HeaderText = "", Text = "Close", UseColumnTextForButtonValue = true };
        _dgvTrades.Columns.Add(closeCol);
        _dgvTrades.Columns.Add("colSimPnlMin", "Min PnL%");
        _dgvTrades.Columns.Add("colSimPnlMax", "Max PnL%");
        // Same fixed widths as the Charts tab trades grid; the other columns share the rest
        foreach (var (name, width) in new[] { ("colSimType", 36), ("colSimBid", 46), ("colSimAsk", 46), ("colSimCBid", 40), ("colSimTBid", 40), ("colSimPnlMin", 36), ("colSimPnlMax", 36) })
        {
            _dgvTrades.Columns[name].AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
            _dgvTrades.Columns[name].Width = width;
        }
        _dgvTrades.Columns.Add("colSimMoneyness", "OTM/ITM");
        _dgvTrades.Columns.Add("colSimComm", "Comm");
        _dgvTrades.CellContentClick += DgvTrades_CellContentClick;
    }

    // Comm: the trade's broker cost, contracts x 1.30 rounded to 2 decimals, in red; informative only (PnL is not reduced by it).
    private static void SetSimCommission(DataGridViewRow row, int contracts)
    {
        var cell = row.Cells["colSimComm"];
        cell.Value = Math.Round(contracts * Form1.BrokerCommissionPerContract, 2).ToString("F2");
        cell.Style.ForeColor = Color.Red;
    }

    // Same rule as Form1's private static IsRowTradeBlocked: bid == 0, OR 0 contracts — the
    // spread-too-wide (Sprd >= 6) check was removed per explicit request.
    private static bool IsChainRowTradeBlocked(DataGridViewRow row, string? rowType)
    {
        var bidCol  = rowType == "PUT" ? "colPutBid"  : "colCallBid";
        if (!decimal.TryParse(row.Cells[bidCol].Value?.ToString(), out var bid) || bid == 0m) return true;
        if (!decimal.TryParse(row.Cells["colContracts"].Value?.ToString(), out var contracts) || contracts == 0) return true;
        return false;
    }

    // Same rendering as Form1.DgvQuotes_CellPainting — a colored button (green CALL / red PUT /
    // gray if illiquid) instead of plain text, since the Strike cell is clickable here too
    // (DgvChain_CellClick below).
    // Same rules as Form1.DgvQuotes_CellFormatting: Sprd bold red, Ask bold dark green, and Bid
    // background light green when that side's Sprd <= 2 (FormatSprd strips the decimal point, so
    // "2" == a real spread of $0.02 — this is the "bid/ask difference < 0.02" rule).
    private void DgvChain_CellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.RowIndex < 0) return;
        var row = _dgvChain.Rows[e.RowIndex];

        var callSprdCol = _dgvChain.Columns["colCallSprd"].Index;
        var putSprdCol  = _dgvChain.Columns["colPutSprd"].Index;
        var callBidCol  = _dgvChain.Columns["colCallBid"].Index;
        var putBidCol   = _dgvChain.Columns["colPutBid"].Index;
        var callAskCol  = _dgvChain.Columns["colCallAsk"].Index;
        var putAskCol   = _dgvChain.Columns["colPutAsk"].Index;

        if (e.ColumnIndex == callSprdCol || e.ColumnIndex == putSprdCol)
        {
            e.CellStyle.ForeColor = Color.Red;
            e.CellStyle.Font = new Font(_dgvChain.Font, FontStyle.Bold);
            // Value above 5 (a real spread above $0.05, see FormatSprd) → light-red background too.
            if (decimal.TryParse(e.Value?.ToString(), out var sprdValue) && sprdValue > 5m)
                e.CellStyle.BackColor = Color.FromArgb(255, 200, 200);
        }

        if (e.ColumnIndex == callAskCol || e.ColumnIndex == putAskCol)
        {
            e.CellStyle.ForeColor = Color.DarkGreen;
            e.CellStyle.Font = new Font(_dgvChain.Font, FontStyle.Bold);
        }

        if (e.ColumnIndex == callBidCol)
        {
            e.CellStyle.BackColor = decimal.TryParse(row.Cells["colCallSprd"].Value?.ToString(), out var callSprd) && callSprd <= 2
                ? Color.LightGreen : _dgvChain.DefaultCellStyle.BackColor;
        }

        if (e.ColumnIndex == putBidCol)
        {
            e.CellStyle.BackColor = decimal.TryParse(row.Cells["colPutSprd"].Value?.ToString(), out var putSprd) && putSprd <= 2
                ? Color.LightGreen : _dgvChain.DefaultCellStyle.BackColor;
        }

        // Range: same rule as Form1.DgvQuotes_CellFormatting's identical colRange handling — the
        // Strike button active (not blocked) AND this row's own Ask actually falls within the
        // ticker's Low-High → green, same as the Bid columns above.
        var rangeCol = _dgvChain.Columns["colRange"].Index;
        if (e.ColumnIndex == rangeCol)
        {
            var rowType = row.Tag?.ToString();
            var active  = !IsChainRowTradeBlocked(row, rowType);
            var askCol  = rowType == "PUT" ? "colPutAsk" : "colCallAsk";
            var inRange = active
                && Form1.TryParseRange(row.Cells["colRange"].Value?.ToString(), out var low, out var high)
                && decimal.TryParse(row.Cells[askCol].Value?.ToString(), out var ask)
                && ask >= low && ask <= high;

            e.CellStyle.BackColor = inRange ? Color.LightGreen : _dgvChain.DefaultCellStyle.BackColor;
        }
    }

    private void DgvChain_CellPainting(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0) return;
        if (e.ColumnIndex != _dgvChain.Columns["colStrikePrice"].Index) return;

        var val      = e.Value?.ToString();
        var row      = _dgvChain.Rows[e.RowIndex];
        var rowType  = row.Tag?.ToString();
        var disabled = IsChainRowTradeBlocked(row, rowType);

        e.PaintBackground(e.ClipBounds, true);

        if (!string.IsNullOrEmpty(val))
        {
            var btnColor  = disabled ? Color.LightGray : (rowType == "PUT" ? Color.Red : Color.DarkGreen);
            var textColor = disabled ? Color.Gray : Color.White;
            var btnRect   = Rectangle.Inflate(e.CellBounds, -3, -3);

            using var fillBrush = new SolidBrush(btnColor);
            using var borderPen = new Pen(ControlPaint.Dark(btnColor, 0.2f));
            using var textFont  = new Font(_dgvChain.Font, FontStyle.Bold);

            e.Graphics!.FillRectangle(fillBrush, btnRect);
            e.Graphics.DrawRectangle(borderPen, btnRect);

            TextRenderer.DrawText(
                e.Graphics, val, textFont, btnRect, textColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }

        e.Handled = true;
    }

    // Clicking the Strike cell opens a demo trade at the current step's Bid/Ask for that row's
    // option type — same interaction the real grid uses (Form1.DgvQuotes_CellClick), just against
    // simulated data and writing to SimTradesStore instead of the real trade flow.
    // A click on the Range cell of a row: the Ask/Bid graph of that row's side, for the 15m candle forming at the replay clock, with the strikes from the
    // clicked one down to the first one before the ATM.
    private void OpenRangeGraph(int rowIndex)
    {
        try
        {
            var row = _dgvChain.Rows[rowIndex];
            if (row.Tag is not string rowType || (rowType != "CALL" && rowType != "PUT")
                || !decimal.TryParse(row.Cells["colStrikePrice"].Value?.ToString(), out var clicked)) return;
            var step = _steps[_currentIndex];
            var side = rowType == "CALL" ? OptionsTrader.Domain.Enums.OptionType.Call : OptionsTrader.Domain.Enums.OptionType.Put;
            var strikes = Form1.RangeStrikes(step.Quotes.Where(q => q.OptionType == side).Select(q => q.StrikePrice), CurrentTickSpot(step), rowType == "CALL", clicked);
            OpenStrikeGraph(CandleAggregation.FifteenMinRthBucketStartUtc(_lastChartClockUtc), rowType == "CALL", askAndBid: true, spanMinutes: 15, explicitStrikes: strikes);
        }
        catch { /* display only */ }
    }

    private void DgvChain_CellClick(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0 || _currentIndex < 0) return;
        if (e.ColumnIndex == _dgvChain.Columns["colRange"].Index) { OpenRangeGraph(e.RowIndex); return; }
        var isStrikeClick = e.ColumnIndex == _dgvChain.Columns["colStrikePrice"].Index;
        var isAskClick = e.ColumnIndex == _dgvChain.Columns["colCallAsk"].Index || e.ColumnIndex == _dgvChain.Columns["colPutAsk"].Index;
        if (!isStrikeClick && !isAskClick) return;

        var row      = _dgvChain.Rows[e.RowIndex];
        var rowType  = row.Tag?.ToString() ?? "CALL";
        // An Ask click only counts on the Ask of the row's own side (calls rows: Call Ask; puts rows: Put Ask).
        if (isAskClick && e.ColumnIndex != _dgvChain.Columns[rowType == "CALL" ? "colCallAsk" : "colPutAsk"].Index) return;
        var strikeOk = decimal.TryParse(row.Cells["colStrikePrice"].Value?.ToString(), out var strike);
        if (!strikeOk) return;

        if (IsChainRowTradeBlocked(row, rowType)) return; // same guard as the real grid

        var bidCol = rowType == "CALL" ? "colCallBid" : "colPutBid";
        var askCol = rowType == "CALL" ? "colCallAsk" : "colPutAsk";
        decimal.TryParse(row.Cells[bidCol].Value?.ToString(), out var bid);
        decimal.TryParse(row.Cells[askCol].Value?.ToString(), out var ask);

        int.TryParse(row.Cells["colContracts"].Value?.ToString(), out var contracts);
        if (contracts <= 0) contracts = 1;

        // Same target% source and formula Form1.RecordEntryAsync uses. Once opened, T_Bid also
        // drives auto-close now (see RefreshOpenSimTradesPnL) — C_Bid reaching it closes the trade
        // automatically on the next step, same as a real Trade-Target position at the broker —
        // UNLESS "No Trade" is selected (suppressAutoClose), matching Form1's identical rule: that
        // trade only ever closes manually, and PnL_Target is left blank instead of showing a
        // number that isn't actually driving anything.
        var suppressAutoClose = _rbNoTrade.Checked;
        decimal.TryParse(TargetSettingsStore.Load(), out var targetPct);
        var tBid = Math.Round(ask * (1 + targetPct / 100m) + Form1.TargetCommissionPerContract, 2);
        var pnlTargetCell = suppressAutoClose ? string.Empty : targetPct.ToString("F0");

        var step = _steps[_currentIndex];
        var gridRow = _dgvTrades.Rows[_dgvTrades.Rows.Add(
            EasternTime(step.Time).ToString("HH:mm:ss"), rowType, strike.ToString("F2"),
            bid.ToString("F2"), ask.ToString("F2"), contracts, ask.ToString("F2"),
            ask.ToString("F2"), tBid.ToString("F2"), "0.00", "0.0", pnlTargetCell)];

        gridRow.Cells["colSimCBid"].Style.ForeColor = Color.Orange;
        SetSimCommission(gridRow, contracts);
        ApplySimEntryPnl(gridRow, bid, ask, contracts, EasternTime(step.Time).ToString("HH:mm:ss"));

        var entrySpotColor = NextEntrySpotColor();
        _openSimTrades.Add(new OpenSimTrade(gridRow, rowType, strike, contracts, step.Time, ask, tBid, suppressAutoClose, entrySpotColor, _entrySpotColorCounter.ToString()));
        SetSimMoneyness(gridRow, rowType, strike, step.UnderlyingPrice);

        // Pin AND highlight this strike in _dgvChain for the rest of the loaded day, same as the
        // Charts tab's own quotes grid (Form1._chartsTabHighlightedStrikes) — per explicit request,
        // same gray/light-green-per-cell convention, reusing _forcedStrikes since its "never
        // removed, cleared only on day load" lifecycle already matches what's needed here. Auto-
        // added right at open instead of requiring the extra click ForceStrikeInChainGrid needs.
        _forcedStrikes.Add((rowType, strike));

        // Green "Stk=xxx" line — panel 2 (15m RTH) only, per explicit request (moved off panel 3).
        _ = _rthChart.MarkStrikeAsync(strike, color: isAskClick ? "#ffa500" : null); // Ask click (simulation): orange like its Ask cell; Strike click (demo): green

        // White (or yellow, per that trade's assigned color) spot-price line at the moment of
        // entry — panels 2 and 3, bounded to that one candle, mirroring the live app
        // (MultiChartForm.MarkEntrySpotOnOvernightChartAsync — originally panel 3 only, panel 2
        // added later; the simulator hadn't been kept in sync).
        var entrySpot = CurrentTickSpot(step);
        var openIsCall = rowType.Equals("CALL", StringComparison.OrdinalIgnoreCase);
        _ = _rthChart.MarkEntrySpotAsync(entrySpot, entrySpotColor, isCall: openIsCall, pairId: _entrySpotColorCounter.ToString(), strike: strike, eventTimeUtc: _lastChartClockUtc);
        _ = _fullChart.MarkEntrySpotAsync(entrySpot, entrySpotColor, isCall: openIsCall, pairId: _entrySpotColorCounter.ToString(), strike: strike, eventTimeUtc: _lastChartClockUtc);

        // Same log message shape as Form1.RecordEntryAsync's live log lines.
        var nowStr = EasternTime(step.Time).ToString("HH:mm:ss");
        LogSimEvent($"{nowStr} Trade Manual ({rowType})  SpotPrice: {entrySpot:F2}  StrikePrice: {strike:F2}  Ask: {ask:F2}  Contracts: {contracts}");
        LogSimEvent($"{nowStr} EntryPrice: {ask:F2}");
        LogSimEvent($"{nowStr} Set Target: {tBid:F2}");

        if (isAskClick)
        {
            var range = OpenSimRangeTrades(step, rowType, strike);
            // the other simulated strikes: half-length dashed green lines on panel 2 (the clicked one keeps its solid line)
            foreach (var extra in range) _ = _rthChart.MarkStrikeAsync(extra.StrikePrice, dashed: true, color: "#ffa500");
            var mainTrade = _openSimTrades.Last(t => t.Row == gridRow);
            _ = StartSimPracticeNoteAsync(step, mainTrade, range, ask);
        }
        UpdateStrikeGraphs(); // the new trade's white circle
    }

    // ---- The Ask click's practice note (same note as the live Charts tab, in its own "_Sim_Practice.md"): at the click the heading, the Open
    // projection table (strikes between the ATM and the clicked one, dS 0.5 / 1.0 / 1.5 / 2.0) and ONE image — the charts, with the clicked
    // strike's white mark; when the clicked trade is closed, its result and the result of the range trades at that moment.
    private sealed class SimPractice
    {
        public required SimPriceActionRun Run;
        public required int Number;
        public required List<OpenSimTrade> Range;
        public required OpenSimTrade Main;
        public required decimal EntrySpot; // tick spot at the Ask click (dS column)
        // Trades of the group already closed: the real exit of each one, for the table of the group's close
        public readonly Dictionary<DataGridViewRow, (decimal Bid, decimal Spot, DateTime Time, string CloseType)> Exits = new();
        public IEnumerable<OpenSimTrade> Members => Range.Append(Main);
    }
    private readonly Dictionary<DataGridViewRow, SimPractice> _simPractices = new();

    private async Task StartSimPracticeNoteAsync(SimulationStep step, OpenSimTrade main, List<OpenSimTrade> range, decimal ask)
    {
        try
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var et = EasternTime(step.Time);
            var run = SimPriceActionMarkdownWriter.CreatePracticeRun(_symbol, _simDate, simulation: true);
            var number = SimPriceActionMarkdownWriter.NextPracticeNumber(run);
            _simPractices[main.Row] = new SimPractice { Run = run, Number = number, Range = range, Main = main, EntrySpot = CurrentTickSpot(step) };

            var table = TwoPanelChartsControl.BuildPracticeProjectionTable(step.Quotes, CurrentTickSpot(step), main.OptionType, main.StrikePrice,
                TwoPanelChartsControl.NearestPLine(_rthChart.PendingPLinePrices(), CurrentTickSpot(step)));
            await Task.Delay(PriceActionPaintDelay); // let the charts paint the white mark of this click
            string? imagePath = null;
            try
            {
                using var img = await CaptureCombinedPanels12Async();
                if (img != null)
                {
                    Directory.CreateDirectory(run.ImageFolder);
                    imagePath = Path.Combine(run.ImageFolder, $"{et:HHmmss}_open{number}.png");
                    img.Save(imagePath, System.Drawing.Imaging.ImageFormat.Png);
                }
            }
            catch { imagePath = null; }
            var tosPath = await CaptureSimTosImageAsync(run, $"{et:HHmmss}_open{number}_tos"); // the ToS Imagen window, when it is open
            var exp = _simExp is { } expDate ? $" · Exp {expDate:yyyy-MM-dd}" : string.Empty;
            SimPriceActionMarkdownWriter.AppendPractice(run,
                string.Create(inv, $"### {_symbol} ({main.OptionType} {main.StrikePrice:0.##}, {et:HH:mm:ss}) — Práctica #{number}{exp}"),
                string.Create(inv, $"**Open {et:HH:mm:ss} ET** · Ask {ask:0.00} · Spot {CurrentTickSpot(step):0.00}"),
                closes: false, imagePath, null, tosPath, table);
        }
        catch { /* the note must never disturb the simulation */ }
    }

    // The Simulator's own ToS Imagen window as a picture in the note's image folder (right column, like the external screen of a Demo / Real note).
    // Null when that window is closed, minimized or not loaded; never throws.
    private async Task<string?> CaptureSimTosImageAsync(SimPriceActionRun run, string baseName)
    {
        try
        {
            if (_tosImage is not { IsDisposed: false } window || await window.CaptureChartPngAsync() is not { } png) return null;
            Directory.CreateDirectory(run.ImageFolder);
            var path = Path.Combine(run.ImageFolder, baseName + ".png");
            await File.WriteAllBytesAsync(path, png);
            return path;
        }
        catch { return null; }
    }

    private SimPractice? SimPracticeOf(DataGridViewRow row) => _simPractices.Values.FirstOrDefault(p => p.Members.Any(m => m.Row == row));

    // The whole group of an Ask click closes together (a Close button of any of its trades, the clicked strike's target, or the P-Line): every
    // trade still open closes at this step's Bid, and the note gets ONE close block.
    private void CloseSimGroup(SimPractice p, SimulationStep step, string closeType, string head)
    {
        foreach (var member in p.Members.ToList())
        {
            var open = _openSimTrades.FirstOrDefault(t => t.Row == member.Row);
            if (open != null) CloseSimTrade(open, step, closeType);
        }
        _simPractices.Remove(p.Main.Row);
        AppendSimPracticeClose(p, step, head);
    }

    // The spot reached a P-Line: every open trade of the replay closes at this step's Bid (the groups with their note, the others on their own).
    private void CloseAllSimTradesByPLine(decimal price, SimulationStep step)
    {
        if (_openSimTrades.Count == 0) return;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var head = string.Create(inv, $"P-Line {price:0.##} alcanzada — Close");
        var closeType = string.Create(inv, $"P-LINE {price:0.##}");
        foreach (var p in _simPractices.Values.ToList()) CloseSimGroup(p, step, closeType, head);
        foreach (var trade in _openSimTrades.ToList()) CloseSimTrade(trade, step, closeType);
    }

    // The close block of a group: the clicked trade's result, how every strike of the group closed, and the images.
    private void AppendSimPracticeClose(SimPractice p, SimulationStep step, string head)
    {
        try
        {
            if (!p.Exits.TryGetValue(p.Main.Row, out var exit)) return;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var diff = exit.Bid - p.Main.EntryPrice;
            var pct = p.Main.EntryPrice > 0m ? diff / p.Main.EntryPrice * 100m : 0m;
            var caption = string.Create(inv, $"**{head} {EasternTime(exit.Time):HH:mm:ss} ET** · Bid {exit.Bid:0.00} · Resultado {diff:+0.00;-0.00;0.00} ({pct:+0.0;-0.0;0.0}%) · {diff * 100m:+0.00;-0.00;0.00} $ por contrato") +
                                  $"\n\nDuration: {(exit.Time - p.Main.EntryTime):hh\\:mm\\:ss}";
            caption += SimRangeTable(p, step);
            var early = p.Range.Where(r => p.Exits.TryGetValue(r.Row, out var x) && x.Time < exit.Time)
                .Select(r => { var x = p.Exits[r.Row]; return string.Create(inv, $"{r.StrikePrice:0.##} a las {EasternTime(x.Time):HH:mm:ss} ({x.CloseType}, Bid {x.Bid:0.00})"); })
                .ToList();
            if (early.Count > 0) caption += "\nCerrados antes: " + string.Join(" · ", early) + "\n";
            // The trades grid (all the trades with their PnL) as it is at the close, at the end of the entry, to compare with the projection of the Open.
            var gridPath = CaptureSimGridImage(p.Run, $"{EasternTime(step.Time):HHmmss}_close{p.Number}_trades", _dgvTrades);
            _ = FinishSimPracticeCloseAsync(p, step, caption, gridPath);
        }
        catch { /* best effort */ }
    }

    // The exit images go BEFORE the last one (the trades grid, taken right at the close): the charts at the close, painted with the close mark.
    private async Task FinishSimPracticeCloseAsync(SimPractice p, SimulationStep step, string caption, string? gridPath)
    {
        string? chartPath = null;
        try
        {
            await Task.Delay(PriceActionPaintDelay); // let the charts paint the white mark of the close
            using var img = await CaptureCombinedPanels12Async();
            if (img != null)
            {
                Directory.CreateDirectory(p.Run.ImageFolder);
                chartPath = Path.Combine(p.Run.ImageFolder, $"{EasternTime(step.Time):HHmmss}_close{p.Number}.png");
                img.Save(chartPath, System.Drawing.Imaging.ImageFormat.Png);
            }
        }
        catch { chartPath = null; }
        var tosPath = await CaptureSimTosImageAsync(p.Run, $"{EasternTime(step.Time):HHmmss}_close{p.Number}_tos"); // with the Ask / PnL% written over its lines
        // The 1-minute candle window: its own picture in the RIGHT column, under the ToS Imagen (same as a Charts-tab practice close).
        string? oneMinutePath = null;
        try
        {
            if (_candleDetail != null && !_candleDetail.IsDisposed)
            {
                using var oneMin = await _candleDetail.CaptureImageAsync();
                if (oneMin != null)
                {
                    Directory.CreateDirectory(p.Run.ImageFolder);
                    oneMinutePath = Path.Combine(p.Run.ImageFolder, $"{EasternTime(step.Time):HHmmss}_close{p.Number}_1min.png");
                    oneMin.Save(oneMinutePath, System.Drawing.Imaging.ImageFormat.Png);
                }
            }
        }
        catch { oneMinutePath = null; }
        try { SimPriceActionMarkdownWriter.AppendPractice(p.Run, null, caption, closes: true, chartPath, gridPath, tosPath, belowExternalPath: oneMinutePath); }
        catch { /* best effort */ }
    }

    // The practice's trades as the same Markdown table the other notes use (PretendTrades.Table): the clicked trade and the range ones, highest strike on
    // top, with the entry Bid / Ask / Spread, the C_Bid of this step and the PnL and Min / Max of the trades grid.
    private string SimRangeTable(SimPractice p, SimulationStep step)
    {
        PretendTrade ToPretend(OpenSimTrade r, bool clicked)
        {
            var q = step.Quotes.FirstOrDefault(x => x.StrikePrice == r.StrikePrice && x.OptionType.ToString().ToUpperInvariant() == r.OptionType);
            var closed = p.Exits.TryGetValue(r.Row, out var exit);
            decimal.TryParse(r.Row.Cells["colSimBid"].Value?.ToString(), out var entryBid); // the Bid of the grid row is the one of the entry
            decimal? min = decimal.TryParse(r.Row.Cells["colSimPnlMin"].Value?.ToString(), out var mn) ? mn : null;
            decimal? max = decimal.TryParse(r.Row.Cells["colSimPnlMax"].Value?.ToString(), out var mx) ? mx : null;
            return new PretendTrade
            {
                Strike = r.StrikePrice, EntryBid = entryBid, Ask = r.EntryPrice, Contracts = r.Contracts, EntryTime = EasternTime(r.EntryTime),
                IsClicked = clicked, CurrentBid = closed ? exit.Bid : q?.Bid, EntrySpot = p.EntrySpot, CurrentSpot = closed ? exit.Spot : CurrentTickSpot(step), MinPct = min, MaxPct = max
            };
        }
        var trades = p.Range.Select(r => ToPretend(r, false)).Append(ToPretend(p.Main, true)).ToList();
        return PretendTrades.Table(p.Main.OptionType, trades);
    }

    // A grid of the simulator exactly as it is on screen now; null when it cannot be saved.
    private string? CaptureSimGridImage(SimPriceActionRun run, string baseName, DataGridView grid)
    {
        try
        {
            if (!grid.IsHandleCreated || grid.Width <= 0 || grid.Height <= 0) return null;
            Directory.CreateDirectory(run.ImageFolder);
            using var bmp = new Bitmap(grid.Width, grid.Height);
            grid.DrawToBitmap(bmp, new Rectangle(Point.Empty, grid.Size));
            var path = Path.Combine(run.ImageFolder, baseName + ".png");
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            return path;
        }
        catch { return null; }
    }

    // Ask click: besides the clicked strike's trade, one trade for every OTHER strike of the same side between the ATM (excluded, the strike nearest
    // to the spot) and the clicked strike — each at its own Ask of this step, its own contracts, same Trade / No Trade mode. They run in the trades
    // grid like any trade (live PnL, Min / Max) until the simulation is stopped or each one's Close is pressed. No chart marks for them.
    private List<OpenSimTrade> OpenSimRangeTrades(SimulationStep step, string rowType, decimal clicked)
    {
        var openedTrades = new List<OpenSimTrade>();
        var side = rowType == "CALL" ? OptionsTrader.Domain.Enums.OptionType.Call : OptionsTrader.Domain.Enums.OptionType.Put;
        var quotes = step.Quotes.Where(q => q.OptionType == side).GroupBy(q => q.StrikePrice).Select(g => g.First()).OrderBy(q => q.StrikePrice).ToList();
        if (quotes.Count == 0) return openedTrades;
        var spot = CurrentTickSpot(step);
        var atm = Form1.AtmStrike(quotes.Select(q => q.StrikePrice), spot, isCall: rowType == "CALL");
        if (clicked == atm) return openedTrades;
        var between = clicked > atm
            ? quotes.Where(q => q.StrikePrice > atm && q.StrikePrice < clicked).OrderByDescending(q => q.StrikePrice)
            : quotes.Where(q => q.StrikePrice < atm && q.StrikePrice > clicked).OrderByDescending(q => q.StrikePrice); // highest strike first, like the chart

        var main = _openSimTrades.LastOrDefault(t => t.OptionType == rowType && t.StrikePrice == clicked);
        var suppressAutoClose = _rbNoTrade.Checked;
        decimal.TryParse(TargetSettingsStore.Load(), out var targetPct);
        var opened = new List<decimal>();
        foreach (var q in between.ToList())
        {
            if (q.Bid <= 0m || q.Ask <= 0m) continue; // same "blocked" rule as the grid: no Bid, no trade
            if (_openSimTrades.Any(t => t.OptionType == rowType && t.StrikePrice == q.StrikePrice)) continue; // already open
            if (!int.TryParse(GetSimContractsValue(q.Ask), out var contracts) || contracts <= 0) continue;
            var tBid = Math.Round(q.Ask * (1 + targetPct / 100m) + Form1.TargetCommissionPerContract, 2);
            // Highest strike on top, like the chart: a strike above the clicked one goes just above the clicked trade's row, a lower one is appended
            // below (the extras are visited from the highest strike down). Nothing already in the grid moves.
            var values = new object[]
            {
                EasternTime(step.Time).ToString("HH:mm:ss"), rowType, q.StrikePrice.ToString("F2"),
                q.Bid.ToString("F2"), q.Ask.ToString("F2"), contracts, q.Ask.ToString("F2"),
                q.Ask.ToString("F2"), tBid.ToString("F2"), "0.00", "0.0", suppressAutoClose ? string.Empty : targetPct.ToString("F0")
            };
            var mainIndex = main?.Row.Index ?? -1;
            int at;
            if (q.StrikePrice > clicked && mainIndex >= 0) { at = mainIndex; _dgvTrades.Rows.Insert(at, values); } // right above the clicked trade (it moves down)
            else at = _dgvTrades.Rows.Add(values);
            var gridRow = _dgvTrades.Rows[at];
            gridRow.Cells["colSimCBid"].Style.ForeColor = Color.Orange;
            SetSimCommission(gridRow, contracts);
            ApplySimEntryPnl(gridRow, q.Bid, q.Ask, contracts, EasternTime(step.Time).ToString("HH:mm:ss"));
            var extraTrade = new OpenSimTrade(gridRow, rowType, q.StrikePrice, contracts, step.Time, q.Ask, tBid, suppressAutoClose,
                main?.SpotColor ?? "#ffffff", main?.PairId ?? string.Empty, Extra: true);
            _openSimTrades.Add(extraTrade);
            openedTrades.Add(extraTrade);
            SetSimMoneyness(gridRow, rowType, q.StrikePrice, step.UnderlyingPrice);
            opened.Add(q.StrikePrice);
        }
        if (opened.Count > 0)
            LogSimEvent($"{EasternTime(step.Time):HH:mm:ss} Trades de rango ({rowType}) entre ATM {atm:F2} y {clicked:F2}: {string.Join(", ", opened.Select(k => k.ToString("F2")))}");
        return openedTrades;
    }

    // Recomputes PnL for every open demo trade against the current step's chain — same formula
    // Form1 uses for real/demo trades (currentBid - entryPrice) * contracts * 100 — and the same
    // Min/Max PnL% tracking (UpdatePnLMinMax below, copied from Form1's private static method).
    // Also checks each trade's target (C_Bid >= T_Bid) and auto-closes it right here — this runs
    // on every step/click that feeds the grid, same as the real Trade-Target auto-close reacting
    // to every live tick, just driven by the simulator's step advance instead.
    private void RefreshOpenSimTradesPnL(SimulationStep step)
    {
        List<OpenSimTrade>? toAutoClose = null;

        foreach (var trade in _openSimTrades)
        {
            var quote = step.Quotes.FirstOrDefault(q =>
                q.StrikePrice == trade.StrikePrice &&
                q.OptionType.ToString().ToUpperInvariant() == trade.OptionType);
            if (quote == null) continue;

            var pnl    = Math.Round((quote.Bid - trade.EntryPrice) * trade.Contracts * 100, 2);
            var pnlPct = trade.EntryPrice > 0 ? Math.Round((quote.Bid - trade.EntryPrice) / trade.EntryPrice * 100, 1) : 0m;

            trade.Row.Cells["colSimCBid"].Value    = quote.Bid.ToString("F2");
            trade.Row.Cells["colSimPnl"].Value     = pnl.ToString("F2");
            trade.Row.Cells["colSimPnlPct"].Value  = pnlPct.ToString("F1");
            trade.Row.Cells["colSimCBid"].Style.ForeColor    = Color.Orange;
            trade.Row.Cells["colSimPnl"].Style.ForeColor     = pnl >= 0 ? Color.LimeGreen : Color.OrangeRed;
            trade.Row.Cells["colSimPnlPct"].Style.ForeColor  = pnlPct >= 0 ? Color.DarkGreen : Color.OrangeRed; // same green as the Strike button
            UpdatePnLMinMax(trade.Row, pnlPct, EasternTime(step.Time).ToString("HH:mm:ss"));
            SetSimMoneyness(trade.Row, trade.OptionType, trade.StrikePrice, step.UnderlyingPrice);

            if (!trade.SuppressAutoClose && quote.Bid >= trade.TBid)
                (toAutoClose ??= new List<OpenSimTrade>()).Add(trade);
        }

        // Closed AFTER the loop, not during — CloseSimTrade removes from _openSimTrades, which
        // would otherwise mutate the collection the foreach above is iterating.
        // The target of a group's clicked strike closes the whole group (first event wins); any other trade closes on its own. The others go first,
        // so one that reached its target on this same step is recorded as such.
        if (toAutoClose != null)
            foreach (var trade in toAutoClose.OrderBy(t => _simPractices.ContainsKey(t.Row) ? 1 : 0).ToList())
            {
                if (!_openSimTrades.Contains(trade)) continue; // closed with its group meanwhile
                if (_simPractices.TryGetValue(trade.Row, out var p)) CloseSimGroup(p, step, "TARGET (auto)", "Target (auto) — Close");
                else CloseSimTrade(trade, step, "TARGET (auto)");
            }
    }

    // Shared by the manual Close button and the auto-close-at-target check above — same PnL math,
    // SimTradesStore.Append, and grid/log updates either way; only the log message says whether it
    // was manual or automatic (simulating a real Trade-Target's LIMIT exit at the broker).
    private void CloseSimTrade(OpenSimTrade trade, SimulationStep step, string closeType)
    {
        var quote = step.Quotes.FirstOrDefault(q =>
            q.StrikePrice == trade.StrikePrice &&
            q.OptionType.ToString().ToUpperInvariant() == trade.OptionType);
        var exitPrice = quote?.Bid ?? decimal.Parse(trade.Row.Cells["colSimCBid"].Value?.ToString() ?? "0");

        var pnl    = Math.Round((exitPrice - trade.EntryPrice) * trade.Contracts * 100, 2);
        var pnlPct = trade.EntryPrice > 0 ? Math.Round((exitPrice - trade.EntryPrice) / trade.EntryPrice * 100, 1) : 0m;

        SimTradesStore.Append(_symbol, _simDate, trade.OptionType, trade.StrikePrice, trade.Contracts,
            EasternTime(trade.EntryTime), trade.EntryPrice, EasternTime(step.Time), exitPrice, pnl, pnlPct, _simExp);

        var row = trade.Row;
        row.Cells["colSimExitTime"].Value = EasternTime(step.Time).ToString("HH:mm:ss");
        UpdatePnLMinMax(row, pnlPct, EasternTime(step.Time).ToString("HH:mm:ss"));

        // DataGridViewButtonColumn with UseColumnTextForButtonValue=true always shows the
        // column's own Text ("Close") regardless of the cell's Value, so gray out the row instead
        // to signal visually that it's closed (row.ReadOnly already blocks re-clicking it).
        foreach (DataGridViewCell cell in row.Cells) cell.Style.BackColor = Color.Gainsboro;
        row.ReadOnly = true;
        _openSimTrades.Remove(trade);
        _ = _rthChart.SetStrikeResultAsync(trade.StrikePrice, trade.EntryPrice, pnlPct); // entry Ask and PnL% over its Stk line

        // Spot-price line at the moment of close — same color assigned to this trade at open,
        // same marker as the entry one, panels 2 and 3. isClose: true adds the "C" label (above
        // for a Call, below for a Put), per explicit request.
        var closeIsCall = trade.OptionType.Equals("CALL", StringComparison.OrdinalIgnoreCase);
        var closeSpot = CurrentTickSpot(step);
        if (!trade.Extra) // the range trades of an Ask click have no open mark, so no close mark either
        {
            _ = _rthChart.MarkEntrySpotAsync(closeSpot, trade.SpotColor, isClose: true, isCall: closeIsCall, pairId: trade.PairId, strike: trade.StrikePrice, eventTimeUtc: _lastChartClockUtc);
            _ = _fullChart.MarkEntrySpotAsync(closeSpot, trade.SpotColor, isClose: true, isCall: closeIsCall, pairId: trade.PairId, strike: trade.StrikePrice, eventTimeUtc: _lastChartClockUtc);
        }

        // Same log message shape as Form1.CloseTradeRowAsync's live log lines.
        var nowStr      = EasternTime(step.Time).ToString("HH:mm:ss");
        var duration    = step.Time - trade.EntryTime;
        LogSimEvent($"{nowStr} Close {closeType} ({trade.OptionType})  SpotPrice: {closeSpot:F2}  Strike: {trade.StrikePrice:F2}  C_Bid: {exitPrice:F2}");
        LogSimEvent($"{nowStr} PnL: {pnl:F2}  PnL_Percent: {pnlPct:F1}");
        LogSimEvent($"{nowStr} Duration: {duration:hh\\:mm\\:ss}");
        if (SimPracticeOf(row) is { } practice) practice.Exits[row] = (exitPrice, closeSpot, step.Time, closeType);
        UpdateStrikeGraphs(); // its exit circle
    }

    // Same rule as Form1's SetMoneyness: CALL is ITM once spot > strike, PUT once spot < strike.
    private static void SetSimMoneyness(DataGridViewRow row, string optionType, decimal strike, decimal spot)
    {
        var cell  = row.Cells["colSimMoneyness"];
        var isItm = optionType == "CALL" ? spot > strike : spot < strike;
        cell.Value           = isItm ? "ITM" : "OTM";
        cell.Style.ForeColor = isItm ? Color.Green : Color.Red;
    }

    // PnL from the very first moment (as the live grid): bought at the Ask, worth the Bid, so a new trade starts at the spread (negative) and
    // Min starts there too; C_Bid shows that Bid. Closing is still decided only by the steps.
    private void ApplySimEntryPnl(DataGridViewRow row, decimal bid, decimal ask, int contracts, string whenText)
    {
        if (ask <= 0m || bid <= 0m) return;
        var pnl = Math.Round((bid - ask) * contracts * 100, 2);
        var pct = Math.Round((bid - ask) / ask * 100, 1);
        row.Cells["colSimCBid"].Value = bid.ToString("F2");
        row.Cells["colSimPnl"].Value = pnl.ToString("F2");
        row.Cells["colSimPnlPct"].Value = pct.ToString("F1");
        row.Cells["colSimPnl"].Style.ForeColor = pnl >= 0 ? Color.LimeGreen : Color.OrangeRed;
        row.Cells["colSimPnlPct"].Style.ForeColor = pct >= 0 ? Color.DarkGreen : Color.OrangeRed;
        UpdatePnLMinMax(row, pct, whenText);
    }

    // Same logic as Form1's private static UpdatePnLMinMax — kept as its own copy since that one
    // isn't accessible from here (private to Form1) and this simulator is deliberately isolated
    // from the live trade flow.
    // Min only ever tracks NEGATIVE values, Max only ever tracks POSITIVE ones — a trade that's
    // never been profitable leaves Max blank instead of showing "the least negative point
    // reached" (same idea mirrored for Min if it's never gone negative). See Form1's identical copy.
    // whenText (HH:mm:ss, simulated ET clock) is stored as the cell's tooltip — hover shows the
    // exact time the Min/Max record was reached.
    private static void UpdatePnLMinMax(DataGridViewRow row, decimal pnlPct, string whenText)
    {
        var minCell = row.Cells["colSimPnlMin"];
        var maxCell = row.Cells["colSimPnlMax"];

        if (pnlPct < 0 && (!decimal.TryParse(minCell.Value?.ToString(), out var min) || pnlPct < min))
        {
            minCell.Value           = pnlPct.ToString("F1");
            minCell.Style.ForeColor = Color.Red;
            minCell.ToolTipText     = $"Min {pnlPct:F1}% a las {whenText}";
        }

        if (pnlPct > 0 && (!decimal.TryParse(maxCell.Value?.ToString(), out var max) || pnlPct > max))
        {
            maxCell.Value           = pnlPct.ToString("F1");
            maxCell.Style.ForeColor = Color.Green;
            maxCell.ToolTipText     = $"Max {pnlPct:F1}% a las {whenText}";
        }
    }

    private void DgvTrades_CellContentClick(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0 || _currentIndex < 0) return;

        var columnName = _dgvTrades.Columns[e.ColumnIndex].Name;
        var row = _dgvTrades.Rows[e.RowIndex];

        if (columnName == "colSimStrike")
        {
            ForceStrikeInChainGrid(row);
            return;
        }

        if (columnName != "colSimClose") return;

        var trade = _openSimTrades.FirstOrDefault(t => t.Row == row);
        if (trade == null) return; // already closed

        // A Close of any trade of an Ask-click group closes the whole group
        if (SimPracticeOf(row) is { } practice) CloseSimGroup(practice, _steps[_currentIndex], "MANUAL", "Close (manual)");
        else CloseSimTrade(trade, _steps[_currentIndex], "MANUAL");
    }

    // Same idea as Form1.ForceStrikeInQuotesGrid — pin a trade's (type, strike) so it keeps
    // showing in _dgvChain even after it goes ITM, for the rest of the loaded day.
    private void ForceStrikeInChainGrid(DataGridViewRow row)
    {
        var type = row.Cells["colSimType"].Value?.ToString();
        if (string.IsNullOrEmpty(type) || !decimal.TryParse(row.Cells["colSimStrike"].Value?.ToString(), out var strike))
            return;

        _forcedStrikes.Add((type, strike));

        if (_currentIndex >= 0)
            (_lastOtmCalls, _lastOtmPuts) = Form1.PopulateQuotesGrid(_dgvChain, _steps[_currentIndex].Quotes, _ticker!, applyCountsFilter: true,
                selectedCounts: _selectedCounts, forcedStrikes: ShownStrikes(_steps[_currentIndex].Quotes), highlightedStrikes: ShownStrikes(_steps[_currentIndex].Quotes));
    }

    // The pinned (trade) strikes plus the ITM strikes added with +1C/+1P (the nearest ones to the spot, as many as clicks). A fresh
    // set each time — _forcedStrikes itself is never touched, other code depends on its lifetime.
    private HashSet<(string Type, decimal Strike)> ShownStrikes(List<OptionQuoteDto> quotes)
    {
        var shown = new HashSet<(string Type, decimal Strike)>(_forcedStrikes);
        foreach (var k in Form1.ItmStrikes(quotes, isCall: true, _itmCallCount)) shown.Add(("CALL", k));
        foreach (var k in Form1.ItmStrikes(quotes, isCall: false, _itmPutCount)) shown.Add(("PUT", k));
        return shown;
    }
}
