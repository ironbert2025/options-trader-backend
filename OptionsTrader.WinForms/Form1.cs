using Amazon.S3;
using Amazon.S3.Model;
using OptionsTrader.Application.DTOs.Options;
using OptionsTrader.Application.DTOs.Trading;
using OptionsTrader.Application.Interfaces;
using OptionsTrader.Domain.Enums;
using OptionsTrader.Infrastructure.Schwab;
using System.Net.Http.Json;
using System.Text.Json;

namespace OptionsTrader.WinForms;

// AccountHash/OccSymbol/Quantity are only set for REAL broker trades — that's what tells
// CloseTradeRowAsync it needs to actually send a SELL_TO_CLOSE order, not just update the log.
// ExitOrderId is the pending Trade-Target LIMIT exit (if any), cancelled before a manual close.
// ReinforcementGroupId/IsReinforcementResult: "Refuerzo" feature (Demo and Simulation trades — see
// TryCreateReinforcementAsync) — a 2nd trade at the same (Type, Strike) as an already-open one
// creates a 3rd averaged row instead of a normal one. All 3 rows share the same
// ReinforcementGroupId (the reinforcement row's own TradeId); IsReinforcementResult is true only
// on that 3rd row. Closing ANY of the 3 (see
// CloseTradeRowAsync) closes the whole group together at the same C_Bid. The two source rows
// still receive normal live C_Bid/PnL updates from UpdateTradesPnL — only their color and
// close-button behavior differ, per explicit request.
file record TradeRowTag(int TradeId, DateTime EntryTime, bool SuppressAutoClose = false,
    string? AccountHash = null, string? OccSymbol = null, int Quantity = 0, long? ExitOrderId = null,
    DateOnly ExpirationDate = default, decimal EntrySpotPrice = 0m,
    int? ReinforcementGroupId = null, bool IsReinforcementResult = false,
    string EntrySpotColor = "#ffffff", Guid? LocalId = null, string? EntryImagePath = null,
    string? EntryExtImagePath = null, string? ProjectionMd = null, List<PretendTrade>? RangeTrades = null,
    bool FromChartsTab = false, decimal? StopLossPct = null, bool StopFired = false,
    string? NoteOpenChart = null, string? NoteOpenGrid = null);

public partial class Form1 : Form
{
    private readonly SchwabAuthService _schwabAuth = new(new HttpClient());
    private readonly HttpClient _marketHttpClient = new();
    private readonly HttpClient _apiHttpClient    = new();
    // API address and the anchored login come from environment variables (nothing deployed is hardcoded in the repo).
    private static readonly string ApiBaseUrl = Environment.GetEnvironmentVariable("OPTIONS_TRADER_API_URL") ?? "http://localhost:5000/api";
    private System.Windows.Forms.Timer? _pollingTimer;
    private System.Windows.Forms.Timer? _tokenKeepAliveTimer;
    private System.Windows.Forms.Timer? _marketOpenTimer;
    private System.Windows.Forms.Timer? _autoCaptureTimer;
    private System.Windows.Forms.Timer? _marketSnapshotTimer;
    private DateOnly? _openSnapshotDoneFor;
    private DateOnly? _closeSnapshotDoneFor;
    private DateOnly? _expiredTradesClosedFor;
    private DateOnly? _wsForcedDisconnectDoneFor;

    // True only for the one instance/process that actually won the hub race and owns the real
    // Schwab streaming connection (SetUpLiveFeedAsync) — every other instance relays through it
    // via CandleHubClient instead, so only the hub instance should ever force-disconnect it.
    private bool _isWebSocketHub;
    private System.Windows.Forms.Timer? _ivHistorialTimer;
    private bool _isPolling;
    private bool _autoCaptureSession; // true when polling was started by the 3:55 PM scheduler
    private bool _throttledAfter11;   // true while the poll sits at 1-minute: after 11 AM with no open trade (see UpdatePollingCadence)

    // Screen coordinates capture state
    private TextBox? _coordsTarget1;
    private TextBox? _coordsTarget2;
    private int      _coordsClickCount;
    private System.Windows.Forms.Timer? _coordsCaptureTimer;
    // One row per Tickers-table symbol, rebuilt by LoadCoordsButtons() whenever tickers change.
    private readonly Dictionary<string, (TextBox T1, TextBox T2)> _coordsTextboxes = new();
    private readonly List<Button> _coordsButtons = new();

    private TickerEntry? _selectedTicker;

    // Read-only peek at this instance's own ticker — used by TimeframeViewerForm to auto-select
    // the matching symbol when it opens, instead of defaulting to the first one in the list.
    public string? SelectedTickerSymbol => _selectedTicker?.Symbol;

    // Live-chart streaming: Schwab allows only ONE streaming connection per account, but running
    // one app instance per ticker means several PROCESSES need candle data at once. The first
    // instance to bind LiveHubPort becomes the "hub" — it owns the real SchwabStreamerClient
    // (WebSocket) and rebroadcasts every candle over that local port. Every other instance is a
    // "client" — it connects to the hub via CandleHubClient instead of touching Schwab's socket
    // itself. Either way, _historyClient still does its own REST history fetches directly (no
    // per-account limit on that), and _liveFeed is whichever of the two is actually feeding ticks.
    // No cross-instance failover: if the hub instance closes, clients just show "disconnected"
    // until that instance (or another) is reopened.
    private const int LiveHubPort = 51919;
    private CandleHubServer? _candleHubServer;
    private CandleHubClient? _candleHubClient;
    private SchwabStreamerClient? _historyClient;
    private List<FuturesCandleHubFeed> _futuresFeeds = new(); // 15m candles of each futures symbol, served to hub clients
    private ICandleFeed? _liveFeed;
    private readonly Dictionary<string, MultiChartForm> _liveChartForms = new();

    // DailyChartForm windows opened from THIS form's own "Daily" button (below "Simulador") —
    // unlike MultiChartForm's own "Daily" button, these have no live chart involved at all, so
    // T-Line mirroring (MultiChartForm.AttachDailyMirroring) has to be wired up manually here,
    // in whichever order the two windows happen to get opened (see BtnDaily_Click/
    // BtnLiveChart_Click below).
    private readonly Dictionary<string, List<DailyChartForm>> _openDailyChartsBySymbol = new();
    private FourEtfChartsForm? _fourEtfChartsForm;
    private EtfTosImagesForm? _etfTosImagesForm;
    private TimeframeViewerForm? _timeframeViewerForm;

    private decimal _lastSpotPrice;

    // Alternates white/yellow per TRADE opened this session (not per line) — both a trade's open
    // and close white/yellow spot-price line share the same color, so consecutive trades' pairs
    // are visually distinguishable on the chart. Per explicit request: total count across the
    // whole session, not "how many currently open" — 1st trade white, 2nd yellow, 3rd white, ...
    // In-memory only (not persisted across restarts — a trade still open across a restart keeps
    // whatever color OpenTradesStore already saved for it, see TradeRowTag.EntrySpotColor).
    private int _entrySpotColorCounter;
    // Trade commission per contract, in option-price units (shared by every T_Bid / target-order
    // price: T_Bid = Round(Ask * (1 + Target%/100) + this, 2)). Added ONCE per target, not per contract
    // count — T_Bid is a per-contract price. Also used by the Simulator.
    internal const decimal TargetCommissionPerContract = 0.02m;
    // Broker commission per contract of a Demo trade (whole trade, charged once at the close): always taken off the
    // demo balance, whether the trade won or lost.
    internal const decimal BrokerCommissionPerContract = 1.30m;

    private string NextEntrySpotColor() => (++_entrySpotColorCounter % 2 == 1) ? "#ffffff" : "#ffeb3b";
    private CsvLogger? _csvLogger;
    private CsvLogger? _csvLoggerNext;
    private List<BrokerAccountDto> _accounts = new();
    private string _selectedCounts = "6"; // session-only, always defaults to 6 on launch
    private List<OptionQuoteDto> _lastAllQuotes = new(); // current-expiration chain from the last fetch, for instant re-filtering

    // The exact OTM/range/Counts-filtered lists dgvQuotes itself is currently showing (return value
    // of the PopulateQuotesGrid call below) — kept so MultiChartForm's live options grid can mirror
    // the SAME rows/values, not re-derive its own filter and risk showing different strikes.
    private List<OptionQuoteDto> _lastOtmCalls = new();
    private List<OptionQuoteDto> _lastOtmPuts = new();

    // Same idea as the three fields above, but for the NEXT-expiration chain (dgvQuotesNext) — lets
    // MultiChartForm's tabbed options grid mirror the "next" tab too (Fase 2 of the tabbed-grid
    // feature), same identical-rows guarantee.
    private List<OptionQuoteDto> _lastAllQuotesNext = new();
    private List<OptionQuoteDto> _lastOtmCallsNext = new();
    private List<OptionQuoteDto> _lastOtmPutsNext = new();

    // Strikes force-shown in dgvQuotes regardless of the OTM-only filter — set by clicking a
    // trade's Strike cell in dgvTrades (DgvTrades_CellClick), so a trade that's gone ITM (and
    // would otherwise vanish from the grid) stays visible from then on. Cleared on ticker switch.
    private readonly HashSet<(string Type, decimal Strike)> _forcedStrikes = new();

    // Per explicit request, Charts-tab only: a strike opened from the Charts tab's own options
    // grid (_dgvOptions, via TriggerQuoteStrikeClick) stays force-shown AND highlighted there for
    // the rest of the session — gray while OTM, light green while ITM, on every cell except Strike
    // itself (which keeps its normal Call/Put color) — even after the trade closes. Separate from
    // _forcedStrikes above since that one only affects dgvQuotes (Options Quotes tab), and this
    // coloring must NOT appear there. Cleared on ticker switch, same lifecycle as _forcedStrikes.
    // Keyed by the trade's expiration too: the "Hoy" and "Próxima" grids are different products, so a strike
    // opened on one expiration is highlighted only in the grid of THAT expiration.
    private readonly HashSet<(string Type, decimal Strike, DateOnly Expiration)> _chartsTabHighlightedStrikes = new();

    // Read-and-reset by RecordEntryAsync (same pattern as _pendingTradeSendToApi/
    // _chartsTabTradeOverride) — set in DgvQuotes_CellClick right before calling into whichever
    // Charts-tab trade-open path (OpenSimulationTrade/PlaceRealTradeAsync/OpenSimulatedTrade) was
    // actually taken, so RecordEntryAsync knows whether THIS trade-open came from the Charts tab
    // specifically (vs. a real click on the Options Quotes tab's own grid).
    private bool _lastTradeOpenFromChartsTab;

    public Form1()
    {
        InitializeComponent();
        Activated += (s, e) => ToSImageForm.ComeAlongWith(this); // the ToS Imagen windows come to the screen with this one
        // Hidden carrier column — not shown on this grid, only exists so the Demo/Real flag rides
        // along the normal cell-values copy that TwoPanelChartsControl's mirror grid already does
        // (RefreshTradesGrid copies dgvTrades' cells positionally); the mirror is the only place
        // this is actually shown, per explicit request ("solo en este trade grid").
        dgvTrades.Columns.Add(new DataGridViewTextBoxColumn { Name = "colTradeDemoReal", HeaderText = "Demo/Real", Visible = false });
        SetupChartsTab();
        FormClosing += async (s, e) =>
        {
            // Closing before 11:01 ET: today's 1-minute note of this instance's symbol becomes a PDF with what it has. The close is held
            // until it is done (at most PdfOnCloseSeconds), then repeated. Not when Windows is shutting down.
            if (!_closePdfDone && e.CloseReason != CloseReason.WindowsShutDown && _selectedTicker != null
                && OneMinutePdfExporter.NoteToExportOnClose(_selectedTicker.Symbol) is { } note)
            {
                e.Cancel = true;
                if (_closePdfRunning) return; // a second click on the X while it is being made
                _closePdfRunning = true;
                Text = "Creando PDF…";
                try { await OneMinutePdfExporter.ExportOnCloseAsync(note).WaitAsync(TimeSpan.FromSeconds(PdfOnCloseSeconds)); }
                catch { /* too slow: close anyway, the note stays and the next pass converts it */ }
                _closePdfDone = true;
                BeginInvoke(Close);
                return;
            }

            _csvLogger?.Dispose(); _csvLoggerNext?.Dispose(); _autoCaptureTimer?.Dispose(); _ivHistorialTimer?.Dispose();
            _tokenKeepAliveTimer?.Dispose();
            _balanceWatcher?.Dispose(); _balanceReloadTimer?.Dispose();
            if (_historyClient != null) await _historyClient.DisposeAsync();
            if (_candleHubClient != null) await _candleHubClient.DisposeAsync();
            _candleHubServer?.Dispose();
        };

        // Start with blank placeholder rows (no data, just empty cells) so the grids look like
        // ready spreadsheets instead of a solid gray box before the user picks a ticker.
        PadWithBlankRows(dgvQuotes, 8);
        PadWithBlankRows(dgvQuotesNext, 8);
        PadWithBlankRows(dgvTrades, 4);
        LoadBrokerSelection();
        LoadTickers();
        LoadRadioSelection(grpPositionSize, PositionSizeSettingsStore.Load());
        LoadRadioSelection(grpTarget, TargetSettingsStore.Load());
        ShowContractsSelection();
        ApplyRadioStyle(grpCounts);
        chkSaveDumps.Checked = DumpSettingsStore.Load();
        chkShowOrderConfirmation.Checked = OrderConfirmationSettingsStore.Load();
        grpOptionsChainNext.Visible = !chkHideNextExpDate.Checked;
        // The Options Quotes tab no longer shows the option values (performance): the grids stay alive — the Charts tab opens its
        // trades by replaying a click on their rows, and the Counts / Call-Put filters still shape the lists — but hidden grids are
        // never painted or formatted. The Charts tab keeps showing the values as before.
        dgvQuotes.Visible = false;
        dgvQuotesNext.Visible = false;
        if (BrokerSettingsStore.Load() == BrokerName.Schwab)
            LoadSchwabCredentials();
        LoadAwsSettings();
        LoadCoordsButtons();
        BuildReinvestGroup();
        BuildOneMinuteGroup();
        BuildStopPollingAt11Checkbox();
        BuildAwsTelegramSettingsCheckboxes();
        BuildStkSettingsGroup();
        LoadBalance();
        StartBalanceWatcher();
        LoadTickerButtons();
        LoadCachedAccounts();
        Load += Form1_Load;
        // Disabled on request (nothing deleted): the 3:55 PM pre-close capture session restarted the polling after the 11:00 AM stop.
        // To bring it back, uncomment this call.
        // StartAutoCaptureScheduler();
        StartIvHistorialScheduler();
        StartMarketOpenCloseSnapshotScheduler();

        // Deletes every Telegram push this app has sent — across ALL ticker instances, since
        // they all share the same telegram_pushes.json file and the same channel. Added via code
        // (not the designer) so it doesn't require touching Form1.Designer.cs's layout. Lives on
        // the Settings tab (moved from Quotes), alongside the other action buttons relocated
        // there.
        var btnDeleteTelegramPushes = new Button
        {
            Location = new Point(422, 480),
            Size     = new Size(90, 25),
            Text     = "Del. Telegram"
        };
        btnDeleteTelegramPushes.Click += BtnDeleteTelegramPushes_Click;
        tabSettings.Controls.Add(btnDeleteTelegramPushes);

        // Saves THIS window's current screen position (WindowPositionStore), keyed by the
        // currently selected ticker — applied again on the next app launch, only for the instance
        // that auto-selects this same ticker at startup (see TickerButton_Click / Form1_Load).
        var btnSaveWindowPosition = new Button
        {
            Location = new Point(518, 480),
            Size     = new Size(100, 25),
            Text     = "Guardar Posición"
        };
        btnSaveWindowPosition.Click += (s, e) =>
        {
            if (_selectedTicker == null)
            {
                MessageBox.Show("Selecciona un ticker primero.", "Guardar Posición", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            WindowPositionStore.Save(_selectedTicker.Symbol, Location);
            MessageBox.Show($"Posición guardada para {_selectedTicker.Symbol}.", "Guardar Posición", MessageBoxButtons.OK, MessageBoxIcon.Information);
        };
        tabSettings.Controls.Add(btnSaveWindowPosition);

        // "TargetP= value" (Finviz analyst target) in the bottom status bar, right after "ATH:" —
        // same number the chart's own top-right TargetP label shows (that one stays where it is).
        // Added via code, not the designer, same convention as the buttons above.
        lblTargetPrice = new ToolStripStatusLabel
        {
            Name      = "lblTargetPrice",
            Margin    = new Padding(12, 3, 0, 2),
            ForeColor = Color.FromArgb(0x26, 0xa6, 0x9a), // same teal as the chart's TargetP label
            Font      = new Font(statusStrip1.Font, FontStyle.Bold)
        };
        statusStrip1.Items.Add(lblTargetPrice);
        Action<string, decimal?, DateTime> onTargetPriceUpdated = (symbol, price, fetchedAtUtc) =>
        {
            if (IsDisposed || !IsHandleCreated) return;
            BeginInvoke(() =>
            {
                if (price != null && string.Equals(_selectedTicker?.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                    lblTargetPrice.Text = FormatTargetPriceStatus(price.Value, fetchedAtUtc);
            });
        };
        FinvizTargetPriceService.TargetPriceUpdated += onTargetPriceUpdated;
        Disposed += (s, e) => FinvizTargetPriceService.TargetPriceUpdated -= onTargetPriceUpdated;

        // "History" tab — Calendar (trading journal) + Trade Log views over TradeHistoryStore.
        // Built entirely in HistoryTabPanel (no designer file), same convention as
        // MultiChartForm/ChartPanel.
        var tabHistory = new TabPage("History") { Padding = new Padding(8) };
        tabHistory.Controls.Add(new HistoryTabPanel());
        tabControl.TabPages.Add(tabHistory);

        // "Balance" tab — account-balance summary of the closed Demo / Real trades, with a line for every hand-set balance
        // (see BalanceTabPanel / BalanceLedger / BalanceEventsStore).
        var tabBalance = new TabPage("Balance") { Padding = new Padding(8) };
        tabBalance.Controls.Add(new BalanceTabPanel());
        tabControl.TabPages.Add(tabBalance);
        WireBalanceEditLog();
    }

    private async void BtnDeleteTelegramPushes_Click(object? sender, EventArgs e)
    {
        var pushes = TelegramPushStore.Load();
        if (pushes.Count == 0)
        {
            MessageBox.Show("No hay pushes de Telegram guardados para borrar.", "Eliminar pushes de Telegram",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var confirm = MessageBox.Show(
            $"Se van a borrar {pushes.Count} mensajes enviados a Telegram (de todas las instancias). Esta acción no se puede deshacer.\n\n¿Continuar?",
            "Eliminar pushes de Telegram", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
        if (confirm != DialogResult.Yes) return;

        var (botToken, chatId) = TelegramSettingsStore.Load();
        if (string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(chatId))
        {
            MessageBox.Show("Telegram no está configurado (falta Bot Token o Chat ID).", "Eliminar pushes de Telegram",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        int ok = 0, failed = 0;
        foreach (var push in pushes)
        {
            var (deleted, detail) = await TelegramNotifier.DeleteMessageAsync(botToken, push.ChatId, push.MessageId);
            if (deleted) ok++;
            else { failed++; LogLine($"{DateTime.Now:HH:mm:ss} [Telegram] No se pudo borrar mensaje {push.MessageId} ({push.Symbol}/{push.Kind}): {detail}", Color.Orange); }
        }

        // Best-effort sweep — clear regardless of individual failures (a message Telegram
        // rejected, e.g. older than ~48h, will never succeed on a later retry either).
        TelegramPushStore.Clear();

        LogLine($"{DateTime.Now:HH:mm:ss} [Telegram] Borrados {ok}/{pushes.Count} pushes ({failed} fallaron).", Color.Cyan);
        MessageBox.Show($"Borrados {ok} de {pushes.Count} mensajes.{(failed > 0 ? $"\n{failed} fallaron (ver log)." : string.Empty)}",
            "Eliminar pushes de Telegram", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    // Anchored user — logs straight in against the API on startup, no LoginForm prompt.
    // Change these two constants to switch which of the 5 fixed app users this instance runs as.
    private const string AnchoredUsername = "user1";
    private static readonly string AnchoredPassword = Environment.GetEnvironmentVariable("OPTIONS_TRADER_ANCHORED_PASSWORD") ?? string.Empty;

    private async void Form1_Load(object? sender, EventArgs e)
    {
        // API login bypassed, per explicit request — no POST /auth/login at startup, no Bearer
        // token set on _apiHttpClient, app no longer exits if that call would have failed. Left
        // commented (not deleted) so it can be re-enabled later. SaveTradeToApiAsync's own API
        // send is disabled the same way (see its own comment) — its apiTradeId simply stays 0,
        // which TradeHistoryStore.Add already treats as "assign a local negative id instead",
        // the exact same fallback path already used when the API is unreachable or "AWS" is off.
        lblStatusUser.Text = "User: (API bypass)";
        OneMinutePdfExporter.Start(); // one PDF per symbol and day out of the 1-minute note, made by itself after 11:01 ET (see the class)
        CtLogWriter.WireUp(); // regenerates the CT.md whenever CtRecordStore changes, any symbol/panel
        ClaimTickerSlotAndSelect();
        /*
        try
        {
            var response = await _apiHttpClient.PostAsJsonAsync($"{ApiBaseUrl}/auth/login",
                new { username = AnchoredUsername, password = AnchoredPassword });

            var result = response.IsSuccessStatusCode
                ? await response.Content.ReadFromJsonAsync<LoginResult>()
                : null;

            if (result?.AccessToken == null)
            {
                MessageBox.Show($"Login failed for anchored user '{AnchoredUsername}'.", "Login Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Environment.Exit(0);
                return;
            }

            _apiHttpClient.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", result.AccessToken);

            lblStatusUser.Text = $"User: {result.Name} {result.LastName}";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Login failed: {ex.Message}", "Login Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Environment.Exit(0);
        }
        */

        // Decide hub-vs-client (and become the token hub if we win the race) as soon as the app
        // opens, instead of waiting for the user to open a Live Chart window — token renewal
        // depends on _isWebSocketHub being settled early, not just streaming.
        try
        {
            await EnsureLiveFeedReadyAsync();
        }
        catch (Exception ex)
        {
            _liveFeedReadyTask = null;
            LogLine($"{DateTime.Now:HH:mm:ss} [Hub] No se pudo inicializar streaming al arrancar: {ex.Message}", Color.OrangeRed);
        }

        // Start the 30-min token keep-alive right away, not just once "Start Polling" is clicked
        // (StartTokenKeepAlive's OWN call site inside BeginPolling) — per explicit request: the
        // token needs to stay fresh through premarket even if polling never gets started that
        // early, since a manual "Fetch Quotes" or anything else querying options could still hit a
        // stale one in the meantime. Safe to call again later from BeginPolling too — it's a no-op
        // if the timer is already running (see its own guard).
        if (IsPrimaryTickerInstance()) StartTokenKeepAlive();

        if (_selectedTicker != null && MarketHours.IsWithinTwoHoursBeforeOpen)
            await AutoStartPollingAndOpenChartsAsync();

        await OpenTosImageOnStartupAsync();
        await OpenDesktopWindowsOnStartupAsync();
    }

    // On the desktop, the main instance (the first ticker of the list, AAPL) also opens Block Mov and the ETFs ToS Imagen.
    private const string DesktopMachineName = "AR_Desktop";

    private async Task OpenDesktopWindowsOnStartupAsync()
    {
        try
        {
            if (IsDisposed || !string.Equals(Environment.MachineName, DesktopMachineName, StringComparison.OrdinalIgnoreCase) || !IsPrimaryTickerInstance()) return;
            var creds = SchwabCredentialsStore.Load();
            if (string.IsNullOrEmpty(creds.ApiKey) || string.IsNullOrEmpty(creds.ApiSecret)) return;
            await EnsureLiveFeedReadyAsync(); // fails here (logged) rather than with a message box from the buttons below
            BtnFourEtfCharts_Click(this, EventArgs.Empty);
            ShowEtfTosImages(_chartsTabForm is TwoPanelChartsControl { RthPanel: { } rth } ? rth.GetBarSpacingAsync : null);
            Activate(); // the main form stays in front
        }
        catch (Exception ex)
        {
            _liveFeedReadyTask = null;
            LogLine($"{DateTime.Now:HH:mm:ss} [Startup] No se pudieron abrir Block Mov / ETFs: {ex.Message}", Color.Orange);
        }
    }

    // ToS Imagen opens along with the instance. It draws with the Charts tab's candles, so that tab is shown (which connects it) and the
    // window opens as soon as its panels exist. Without a ticker or Schwab credentials nothing happens.
    private async Task OpenTosImageOnStartupAsync()
    {
        try
        {
            var creds = SchwabCredentialsStore.Load();
            if (_selectedTicker == null || string.IsNullOrEmpty(creds.ApiKey) || string.IsNullOrEmpty(creds.ApiSecret)) return;

            tabControl.SelectedTab = tabCharts;
            for (var i = 0; i < 120 && !IsDisposed; i++) // up to a minute for the connection
            {
                if (_chartsTabForm is TwoPanelChartsControl { RthPanel: not null } charts)
                {
                    charts.ShowTosImage();
                    return;
                }
                await Task.Delay(500);
            }
            if (!IsDisposed) LogLine($"{DateTime.Now:HH:mm:ss} [Startup] ToS Imagen no se abrió: el tab Charts no conectó.", Color.Orange);
        }
        catch (Exception ex)
        {
            LogLine($"{DateTime.Now:HH:mm:ss} [Startup] ToS Imagen no se abrió: {ex.Message}", Color.Orange);
        }
    }

    // Kept alive for the whole process lifetime — the OS releases it if the process dies, freeing
    // the slot for the next launch.
    private Mutex? _tickerSlotMutex;

    // Each launched instance claims the first free slot i (0..tickers-1) and selects tickers[i] —
    // launch order = ticker order, per machine (TickerSettingsStore is local to each PC). Slot 0 is
    // therefore always tickers[0], i.e. the "primary" instance IsPrimaryTickerInstance() expects.
    // More instances than tickers: no free slot, nothing selected, stays manual as before.
    private void ClaimTickerSlotAndSelect()
    {
        var buttons = flpTickers.Controls.OfType<Button>().ToList();
        for (int i = 0; i < buttons.Count; i++)
        {
            var mutex = new Mutex(initiallyOwned: false, name: $@"Local\OptionsTrader.TickerSlot.{i}");
            bool acquired;
            try { acquired = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; } // previous owner crashed — slot is ours
            if (!acquired) { mutex.Dispose(); continue; }

            _tickerSlotMutex = mutex;
            buttons[i].PerformClick();
            LogLine($"{DateTime.Now:HH:mm:ss} [Startup] Instancia #{i + 1} → ticker {buttons[i].Text}", Color.Cyan);
            return;
        }
    }

    // Launched 7:30–9:30 AM ET on a weekday: Start Polling, wait for the first fetch to fill the
    // grid(s), then switch to the Charts tab (whose SelectedIndexChanged handler connects it).
    private async Task AutoStartPollingAndOpenChartsAsync()
    {
        try
        {
            if (!_isPolling) BeginPolling(showWarnings: false, isAutoCapture: false);
            if (!_isPolling) { LogLine($"{DateTime.Now:HH:mm:ss} [Startup] Auto Start Polling no pudo iniciar (¿credenciales Schwab?).", Color.Orange); return; }

            if (_lastPollingFetchTask != null) await _lastPollingFetchTask;
            tabControl.SelectedTab = tabCharts;
        }
        catch (Exception ex)
        {
            LogLine($"{DateTime.Now:HH:mm:ss} [Startup] Auto-arranque falló: {ex.Message}", Color.Orange);
        }
    }

    // Periodically (every 5 min) tries to append today's 9:30-9:35 AM ATM IV snapshot for this
    // instance's own selected ticker to C:\OptionsData\IV_Historial_Apertura.csv — e.g. the SPY
    // instance only ever writes the SPY row, the QQQ instance only the QQQ row.
    private void StartIvHistorialScheduler()
    {
        TryAppendIvHistorialSnapshot();

        _ivHistorialTimer = new System.Windows.Forms.Timer { Interval = 300000 }; // every 5 min
        _ivHistorialTimer.Tick += (s, e) => TryAppendIvHistorialSnapshot();
        _ivHistorialTimer.Start();
    }

    private void TryAppendIvHistorialSnapshot()
    {
        if (_selectedTicker == null) return;
        IvHistorialWriter.TryAppendTodaysSnapshot(_selectedTicker.Symbol, _selectedTicker.ExpDate);
    }

    // Runs all day and auto-starts a capture session at 3:55 PM EST (5 min before close)
    // so the final pre-close chain is saved for backtesting — even if polling was stopped earlier.
    private void StartAutoCaptureScheduler()
    {
        _autoCaptureTimer = new System.Windows.Forms.Timer { Interval = 30000 }; // check every 30s
        _autoCaptureTimer.Tick += (s, e) =>
        {
            if (_isPolling) return;                       // a session is already running
            if (!chkSaveToCsv.Checked) return;            // only when CSV logging is enabled
            if (_selectedTicker == null) return;          // need a ticker to capture
            if (!MarketHours.IsInAutoCaptureWindow) return;

            var creds = SchwabCredentialsStore.Load();
            if (string.IsNullOrEmpty(creds.ApiKey) || string.IsNullOrEmpty(creds.ApiSecret)) return;

            // LogLine($"{DateTime.Now:HH:mm:ss} [Auto] 3:55 PM — starting pre-close capture for {_selectedTicker.Symbol}", Color.Cyan);
            BeginPolling(showWarnings: false, isAutoCapture: true);
        };
        _autoCaptureTimer.Start();
    }

    // Saves a combined 3-chart snapshot for every symbol that currently has a Live Chart window
    // open (_liveChartForms), at market open (9:30 AM ET) and close (4:00 PM ET) — skips silently
    // for any symbol that isn't open, never opens one just to capture it. Runs independently in
    // every app instance (each only knows about its OWN _liveChartForms, unlike the shared hub).
    private void StartMarketOpenCloseSnapshotScheduler()
    {
        _marketSnapshotTimer = new System.Windows.Forms.Timer { Interval = 20000 }; // check every 20s
        _marketSnapshotTimer.Tick += (s, e) =>
        {
            var today = DateOnly.FromDateTime(MarketHours.NowEst);

            if (MarketHours.IsInMarketOpenSnapshotWindow && _openSnapshotDoneFor != today)
            {
                _openSnapshotDoneFor = today;
                _ = CaptureOpenCloseSnapshotsAsync("Open");
            }

            if (MarketHours.IsInMarketCloseSnapshotWindow && _closeSnapshotDoneFor != today)
            {
                _closeSnapshotDoneFor = today;
                _ = CaptureOpenCloseSnapshotsAsync("Close");

                // Only the primary (first) ticker instance builds the combined daily note — every
                // other ticker's own Open/Close PNGs already exist on disk (each process saves its
                // own via CaptureOpenCloseSnapshotsAsync above), this just gathers all of them into
                // one markdown file instead of each process writing a redundant copy.
                if (IsPrimaryTickerInstance())
                {
                    var symbols = TickerSettingsStore.Load().Select(t => t.Symbol).ToList();
                    _ = DailyChartSnapshotsMarkdownWriter.WriteAsync(symbols, MarketHours.NowEst);
                }
            }

            if (MarketHours.IsInMarketCloseSnapshotWindow && _expiredTradesClosedFor != today)
            {
                _expiredTradesClosedFor = today;
                _ = CloseExpiredTradesAsync();
            }

            if (_isWebSocketHub && MarketHours.IsInMarketCloseSnapshotWindow && _wsForcedDisconnectDoneFor != today)
            {
                _wsForcedDisconnectDoneFor = today;
                _ = ForceDisconnectWebSocketAsync();
            }
        };
        _marketSnapshotTimer.Start();
    }

    // Only this (the hub) instance's Schwab connection stays open past 4pm ET otherwise — force
    // it closed so the socket is only ever live from whenever this instance opened in the morning
    // until market close, instead of sitting connected all night for no reason.
    private async Task ForceDisconnectWebSocketAsync()
    {
        if (_historyClient == null) return;
        RaiseWsStatusEvent("Market closed — forcing disconnect from Schwab streamer");
        await _historyClient.StopAsync();
        RaiseWsStatusEvent("Disconnected");

        // Per explicit request: a later manual "Connect" (Charts tab) must actually re-establish
        // the Schwab stream, not just rebuild the chart UI. EnsureLiveFeedReadyAsync memoizes
        // _liveFeedReadyTask forever once it succeeds — without resetting it here, a later call
        // would just hand back this same already-completed task, leaving _historyClient/_liveFeed
        // pointed at the streamer that was just stopped above, so no ticks would ever arrive again
        // until the app itself restarts. SetUpLiveFeedAsync's hub branch reuses _candleHubServer
        // (still alive/listening the whole time — only the Schwab socket was stopped, never the
        // local port this instance's hub relays other instances through) instead of re-binding it.
        _liveFeedReadyTask = null;
    }

    // Only the hub instance ever calls this directly (ForceDisconnectWebSocketAsync, and the
    // OnWsStatusEvent hookup in SetUpLiveFeedAsync) — relays the WS connect/disconnect/reconnect
    // status to every other instance's process via the hub TCP socket. No longer surfaced in any
    // Live Chart window's own log (per explicit request — that log stays free of WS noise).
    private void RaiseWsStatusEvent(string text)
    {
        _candleHubServer?.BroadcastWsEvent(text);
    }

    // At 4pm ET, any still-open trade whose own expiration date is today is worthless — close it
    // (PnL/Telegram push flow exactly like any other close) and mark the 1h chart with a red
    // "Expired!!!" label. Trades expiring on a later date are left untouched; RestoreOpenTrades
    // already reopens/keeps showing them on the next app start if still valid.
    private async Task CloseExpiredTradesAsync()
    {
        var today = DateOnly.FromDateTime(MarketHours.NowEst);

        var expiredRows = dgvTrades.Rows.Cast<DataGridViewRow>()
            .Where(r => r.Tag is TradeRowTag { ExpirationDate: var exp } && exp == today)
            .Where(r => string.IsNullOrEmpty(r.Cells["colTradeExitTime"].Value?.ToString()))
            .ToList();

        foreach (var row in expiredRows)
            await CloseTradeRowAsync(row, "EXPIRED");
    }

    private async Task CaptureOpenCloseSnapshotsAsync(string tag)
    {
        // Popup Live Chart windows (3 panels) take priority; the Charts tab's own 2-panel combined
        // image (panel 1 + 2) is used only as a fallback for a symbol with no popup open, per
        // explicit request — same priority as SaveTradeChartSnapshotAsync's trade Entry/Close.
        var sources = _liveChartForms
            .Where(kv => !kv.Value.IsDisposed)
            .ToDictionary(kv => kv.Key, kv => (Func<Task<Bitmap?>>)(() => kv.Value.CaptureCombinedChartImageAsync()));

        if (_chartsTabForm != null && !sources.ContainsKey(_chartsTabForm.Symbol))
            sources[_chartsTabForm.Symbol] = () => _chartsTabForm.CaptureCombinedChartImageAsync();

        foreach (var (symbol, captureAsync) in sources)
        {
            // CaptureCombinedChartImageAsync has no catch of its own — a transient WebView2 issue
            // on any one of the panels (e.g. mid-recovery from a crash, see 4fdaa72) throws
            // straight through it. One retry after a short delay covers exactly that case (the
            // panel is usually back by then); if it still fails, log it instead of swallowing
            // silently — confirmed live: IWM/DIA's Close snapshot went missing one day with zero
            // trace of why, even though every Live Chart window was visibly open and healthy.
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    using var combined = await captureAsync();
                    if (combined == null) break;

                    var folder = Path.Combine(@"C:\OptionsData\ChartSnapshots", symbol);
                    Directory.CreateDirectory(folder);
                    var fileName = $"{symbol}_{MarketHours.NowEst:yyyyMMdd}_{tag}.png";
                    combined.Save(Path.Combine(folder, fileName), System.Drawing.Imaging.ImageFormat.Png);
                    break;
                }
                catch (Exception ex)
                {
                    if (attempt == 1) { await Task.Delay(2000); continue; }
                    LogSnapshotException(tag, symbol, ex);
                }
            }
        }
    }

    private const string SnapshotExceptionLogPath = @"C:\OptionsData\EventLog\handler_exceptions.log";
    private static readonly object SnapshotExceptionLogLock = new();

    private static void LogSnapshotException(string tag, string symbol, Exception ex)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SnapshotExceptionLogPath)!);
            lock (SnapshotExceptionLogLock)
            {
                File.AppendAllText(SnapshotExceptionLogPath,
                    $"[{DateTime.Now:O}] CaptureOpenCloseSnapshotsAsync tag={tag} symbol={symbol}{Environment.NewLine}{ex}{Environment.NewLine}{new string('-', 80)}{Environment.NewLine}");
            }
        }
        catch { /* best-effort diagnostic logging — never let this affect the snapshot flow */ }
    }

    // Maps each broker radio button to its BrokerName via its control Name (rbSchwab → Schwab,
    // rbIBKR → IBKR, rbETrade → ETrade) rather than its display Text, so relabeling the UI
    // doesn't silently break broker selection.
    private static BrokerName? BrokerNameForRadio(RadioButton rb) =>
        Enum.TryParse<BrokerName>(rb.Name.Replace("rb", string.Empty), out var broker) ? broker : null;

    private void LoadBrokerSelection()
    {
        var saved = BrokerSettingsStore.Load();
        var match = grpBroker.Controls
            .OfType<RadioButton>()
            .FirstOrDefault(rb => BrokerNameForRadio(rb) == saved);

        if (match != null)
        {
            match.Checked = true;
            match.ForeColor = Color.Green;
            match.Font = new Font(match.Font, FontStyle.Bold);
        }

        UpdateSchwabGroupsVisibility(saved);
    }

    // Schwab Credentials / Broker Accounts only make sense for the active broker — IBKR/ETrade
    // have no implementation yet, so there's nothing to configure for them.
    private void UpdateSchwabGroupsVisibility(BrokerName broker)
    {
        var isSchwab = broker == BrokerName.Schwab;
        grpSchwabCredentials.Visible = isSchwab;
        grpAccounts.Visible = isSchwab;
    }

    private static void LoadRadioSelection(GroupBox group, string saved)
    {
        var match = group.Controls
            .OfType<RadioButton>()
            .FirstOrDefault(rb => rb.Text == saved);

        if (match != null)
        {
            match.Checked = true;
            match.ForeColor = Color.Green;
            match.Font = new Font(match.Font, FontStyle.Bold);
        }
    }

    private void BrokerRadioButton_CheckedChanged(object? sender, EventArgs e)
    {
        ApplyRadioStyle(grpBroker);
        if (sender is RadioButton { Checked: true } selected && BrokerNameForRadio(selected) is { } broker)
        {
            BrokerSettingsStore.Save(broker);
            UpdateSchwabGroupsVisibility(broker);
        }
    }

    private void PositionSizeRadioButton_CheckedChanged(object? sender, EventArgs e)
    {
        ApplyRadioStyle(grpPositionSize);
        if (sender is RadioButton { Checked: true } selected)
            PositionSizeSettingsStore.Save(selected.Text);
        UpdatePositionAmount();
    }

    private void ChkSaveDumps_CheckedChanged(object? sender, EventArgs e)
    {
        DumpSettingsStore.Save(chkSaveDumps.Checked);
    }

    private void ChkShowOrderConfirmation_CheckedChanged(object? sender, EventArgs e)
    {
        OrderConfirmationSettingsStore.Save(chkShowOrderConfirmation.Checked);
    }

    private void ChkHideNextExpDate_CheckedChanged(object? sender, EventArgs e)
    {
        grpOptionsChainNext.Visible = !chkHideNextExpDate.Checked;
    }

    private void TargetRadioButton_CheckedChanged(object? sender, EventArgs e)
    {
        ApplyRadioStyle(grpTarget);
        if (sender is RadioButton { Checked: true } selected)
            TargetSettingsStore.Save(selected.Text);
    }

    private void ContractsRadioButton_CheckedChanged(object? sender, EventArgs e)
    {
        ApplyRadioStyle(grpContracts);
        if (_showingContracts || sender is not RadioButton { Checked: true } selected) return;
        ContractsSettingsStore.Save(ShownContractsMode, selected.Text);
        RefreshContractCells();
    }

    // The Contracts box holds two selections, Demo (also Simulation and Practice) and Real: it shows the one of the trade radios, and the
    // Demo one while a practice of the Charts tab is open (a practice is always sized as Demo, whatever the radio says).
    private bool _showingContracts; // the box is being filled: not a choice to save
    private BalanceMode ShownContractsMode => _openPractices.Count > 0 ? BalanceMode.Demo : CurrentBalanceMode;

    private void ShowContractsSelection()
    {
        if (grpContracts.IsDisposed) return;
        _showingContracts = true;
        try { LoadRadioSelection(grpContracts, ContractsSettingsStore.Load(ShownContractsMode)); }
        finally { _showingContracts = false; }
        ApplyRadioStyle(grpContracts);
        grpContracts.Text = _openPractices.Count > 0 ? "Conts Practice" : CurrentBalanceMode == BalanceMode.Real ? "Conts REAL" : "Conts Demo";
    }

    // The Conts column follows the trade radios at once, without waiting for the next poll (the Charts tab's grid rebuilds from the event).
    private void RefreshContractCells()
    {
        foreach (var (grid, cols) in new[] { (dgvQuotes, TodayGridColumns), (dgvQuotesNext, NextGridColumns) })
            foreach (DataGridViewRow row in grid.Rows)
            {
                if (row.Tag is not ("CALL" or "PUT")) continue;
                var (_, ask) = ReadRowBidAsk(row, (string)row.Tag, cols);
                if (ask > 0m) row.Cells[cols.Contracts].Value = GetContractsValue(ask);
            }
        if (_selectedTicker != null && _lastAllQuotes.Count > 0) RaiseQuotesUpdated(_selectedTicker.Symbol);
    }

    private void CountsRadioButton_CheckedChanged(object? sender, EventArgs e)
    {
        ApplyRadioStyle(grpCounts);
        if (sender is RadioButton { Checked: true } selected)
        {
            _selectedCounts = selected.Text;
            if (!_selectingDefaultCounts) _ = ApplyCountsChangeAsync();
        }
    }

    // Choosing a ticker sets its Counts: SPX starts on "In Range", every other one on 6. A choice made by hand holds until a ticker is chosen
    // again. No redraw or fetch here: the grids are reset by the ticker selection and fill with the next poll.
    private bool _selectingDefaultCounts;

    private void SelectDefaultCountsFor(string? symbol)
    {
        var spx = symbol?.TrimStart('$').Equals("SPX", StringComparison.OrdinalIgnoreCase) == true;
        _selectingDefaultCounts = true;
        try { (spx ? rbCountsInRange : rbCounts6).Checked = true; }
        finally { _selectingDefaultCounts = false; }
    }

    // Counts changed: redraw at once from the cached chain, then do a real fetch.
    private async Task ApplyCountsChangeAsync()
    {
        try
        {
            if (_selectedTicker == null) return;
            if (_lastAllQuotes.Count > 0)
                CallPutFilter_CheckedChanged(null, EventArgs.Empty);
            await FetchQuotesNowAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Counts change failed: {ex.Message}");
        }
    }

    private void CallPutFilter_CheckedChanged(object? sender, EventArgs e)
    {
        if (_selectedTicker == null || _lastAllQuotes.Count == 0) return;
        (_lastOtmCalls, _lastOtmPuts) = PopulateQuotesGrid(dgvQuotes, _lastAllQuotes, _selectedTicker, applyCountsFilter: true,
            selectedCounts: _selectedCounts, callOnly: chkCallFilter.Checked && !chkPutFilter.Checked, putOnly: chkPutFilter.Checked && !chkCallFilter.Checked,
            forcedStrikes: _forcedStrikes);
        OnQuotesUpdatedEvent?.Invoke(_selectedTicker.Symbol);
    }

    private static void ApplyRadioStyle(GroupBox group)
    {
        foreach (var rb in group.Controls.OfType<RadioButton>())
        {
            rb.ForeColor = rb.Checked ? Color.Green : SystemColors.ControlText;
            rb.Font = new Font(rb.Font, rb.Checked ? FontStyle.Bold : FontStyle.Regular);
        }
    }

    private void LoadTickers()
    {
        var tickers = TickerSettingsStore.Load();

        dgvTickers.Rows.Clear();
        // every ticker in the file (the grid scrolls), plus a free row for a new one; never fewer than the 6 it shows
        for (int i = 0; i < Math.Max(6, tickers.Count + 1); i++)
        {
            if (i < tickers.Count)
                dgvTickers.Rows.Add(tickers[i].Symbol, tickers[i].Low, tickers[i].High, tickers[i].ExpDate);
            else
                dgvTickers.Rows.Add(string.Empty, string.Empty, string.Empty, string.Empty);
        }
    }

    // Settings tab: "Stk Call" / "Stk Put" / "Reset Stk" and the ΔSpot textbox, moved here from the Charts tab (which no longer shows them), per explicit
    // request. They are still created and wired by the Charts tab's control (TwoPanelChartsControl); this group only hosts them while that control is
    // connected, and shows a hint otherwise.
    private GroupBox? _grpStk;
    private Label? _lblStkHint;
    private Label? _lblDeltaSpot;
    private TwoPanelChartsControl? _stkOwner;

    private void BuildStkSettingsGroup()
    {
        // To the right of the Target group, in the column nothing else uses (the spot at 525,345 belongs to the "Trade result" group).
        _grpStk = new GroupBox { Text = "Stk / ΔSpot", Location = new Point(1036, 8), Size = new Size(130, 150) };
        _lblStkHint = new Label { Text = "Available when the Charts tab is connected.", Location = new Point(10, 24), Size = new Size(112, 60), ForeColor = Color.DimGray };
        _lblDeltaSpot = new Label { Text = "ΔSpot", Location = new Point(10, 112), AutoSize = true, Visible = false };
        _grpStk.Controls.Add(_lblStkHint);
        _grpStk.Controls.Add(_lblDeltaSpot);
        tabSettings.Controls.Add(_grpStk);
    }

    private void AttachStkControls(TwoPanelChartsControl charts)
    {
        if (_grpStk == null) return;
        DetachStkControls();
        _stkOwner = charts;
        // Stacked (the group is a narrow column): Stk Call, Stk Put, Reset Stk, then the ΔSpot label + textbox.
        charts.StkCallButton.Location = new Point(10, 22);
        charts.StkCallButton.Size = new Size(108, 24);
        charts.StkPutButton.Location = new Point(10, 50);
        charts.StkPutButton.Size = new Size(108, 24);
        charts.ResetStkButton.AutoSize = false;
        charts.ResetStkButton.Location = new Point(10, 78);
        charts.ResetStkButton.Size = new Size(108, 24);
        charts.DeltaSpotTextBox.Location = new Point(58, 109);
        foreach (Control c in new Control[] { charts.StkCallButton, charts.StkPutButton, charts.ResetStkButton, charts.DeltaSpotTextBox })
        {
            c.Margin = Padding.Empty;
            _grpStk.Controls.Add(c);
        }
        _lblStkHint!.Visible = false;
        _lblDeltaSpot!.Visible = true;
    }

    // The Charts tab was disconnected: its four controls go away with it (they are not children of the disposed control).
    private void DetachStkControls()
    {
        if (_grpStk == null || _stkOwner == null) return;
        foreach (Control c in new Control[] { _stkOwner.StkCallButton, _stkOwner.StkPutButton, _stkOwner.ResetStkButton, _stkOwner.DeltaSpotTextBox })
        {
            _grpStk.Controls.Remove(c);
            c.Dispose();
        }
        _stkOwner = null;
        _lblStkHint!.Visible = true;
        _lblDeltaSpot!.Visible = false;
    }

    // Settings tab: the per-ticker "AWS" and "Telegram" toggles (moved here from the Charts tab), to the right of Save Dumps / Quotes to CSV.
    // They read / write the selected ticker's flags in tickers.json (IsAwsEnabledFor / SetAwsEnabledFor, IsTelegramEnabledFor / SetTelegramEnabledFor)
    // and are refreshed whenever the selected ticker changes.
    private CheckBox? _chkAwsSetting, _chkTelegramSetting;
    private bool _syncingAwsTelegram;

    private void BuildAwsTelegramSettingsCheckboxes()
    {
        _chkAwsSetting = new CheckBox { Text = "AWS", Location = new Point(920, 118), AutoSize = true, Enabled = false };
        _chkTelegramSetting = new CheckBox { Text = "Telegram", Location = new Point(920, 142), AutoSize = true, Enabled = false };
        _chkAwsSetting.CheckedChanged += (s, e) =>
        {
            if (!_syncingAwsTelegram && _selectedTicker != null) SetAwsEnabledFor(_selectedTicker.Symbol, _chkAwsSetting.Checked);
        };
        _chkTelegramSetting.CheckedChanged += (s, e) =>
        {
            if (!_syncingAwsTelegram && _selectedTicker != null) SetTelegramEnabledFor(_selectedTicker.Symbol, _chkTelegramSetting.Checked);
        };
        tabSettings.Controls.Add(_chkAwsSetting);
        tabSettings.Controls.Add(_chkTelegramSetting);
    }

    private void RefreshAwsTelegramSettingsCheckboxes()
    {
        if (_chkAwsSetting == null || _chkTelegramSetting == null) return;
        _syncingAwsTelegram = true;
        try
        {
            var symbol = _selectedTicker?.Symbol;
            _chkAwsSetting.Enabled = _chkTelegramSetting.Enabled = symbol != null;
            _chkAwsSetting.Checked = symbol != null && IsAwsEnabledFor(symbol);
            _chkTelegramSetting.Checked = symbol != null && IsTelegramEnabledFor(symbol);
        }
        finally { _syncingAwsTelegram = false; }
    }

    private void LoadTickerButtons()
    {
        flpTickers.Controls.Clear();
        _selectedTicker = null;
        RefreshAwsTelegramSettingsCheckboxes();

        var tickers = TickerSettingsStore.Load()
            .Where(t => !string.IsNullOrWhiteSpace(t.Symbol))
            .ToList();

        foreach (var ticker in tickers)
        {
            var btn = new Button
            {
                Text = ticker.Symbol,
                Size = new Size(60, 30),
                Tag = ticker,
                BackColor = SystemColors.Control
            };
            btn.Click += TickerButton_Click;
            flpTickers.Controls.Add(btn);
        }
    }

    // Per-ticker toggle: gates the "event" Telegram pushes (Piso/Techo, T-Line, Abriendo la
    // Volatilidad, Demand/Supply Zone, auto-push) AND the trade close / simulation-expired pushes.
    // The checkbox itself lives on MultiChartForm (the live chart window), not here — this is
    // just the shared persistence helper both Form1's ticker list and MultiChartForm read/write.
    internal static void SetTelegramEnabledFor(string symbol, bool enabled)
    {
        var tickers = TickerSettingsStore.Load();
        var idx = tickers.FindIndex(t => t.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return;

        tickers[idx] = tickers[idx] with { TelegramEnabled = enabled };
        TickerSettingsStore.Save(tickers);
    }

    // Reusable helper for ChartPanel/MultiChartForm to check before sending an "event" Telegram push.
    internal static bool IsTelegramEnabledFor(string symbol)
    {
        var tickers = TickerSettingsStore.Load();
        var entry = tickers.FirstOrDefault(t => t.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
        return entry?.TelegramEnabled ?? false;
    }

    // Per-ticker toggle: MultiChartForm's "AWS" checkbox — controls whether a trade opened from
    // that live-chart window's own options grid gets POSTed to the API / uploaded to S3 at all.
    // When off, SaveTradeToApiAsync skips the POST (id falls back negative, same mechanism as an
    // unreachable API), and everything downstream (UploadScreenshotAsync, the close Telegram push)
    // reuses that negative-id signal to stay fully local — see those methods for the actual gating.
    internal static void SetAwsEnabledFor(string symbol, bool enabled)
    {
        var tickers = TickerSettingsStore.Load();
        var idx = tickers.FindIndex(t => t.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return;

        tickers[idx] = tickers[idx] with { AwsEnabled = enabled };
        TickerSettingsStore.Save(tickers);
    }

    internal static bool IsAwsEnabledFor(string symbol)
    {
        var tickers = TickerSettingsStore.Load();
        var entry = tickers.FirstOrDefault(t => t.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
        return entry?.AwsEnabled ?? true;
    }

    // Used by TwoPanelChartsControl's _dgvOptions CellFormatting to know whether a row's strike
    // needs the gray/light-green highlight — see _chartsTabHighlightedStrikes' own comment.
    internal bool IsChartsTabStrikeHighlighted(string rowType, decimal strike, DateOnly expiration) =>
        _chartsTabHighlightedStrikes.Contains((rowType.ToUpperInvariant(), strike, expiration));

    // Used by TwoPanelChartsControl.RefreshOptionsGrid to force-include a highlighted strike's row
    // even once it's gone ITM (and would otherwise be filtered out of otmCalls/otmPuts) — see
    // PopulateSingleSideOptionsGrid's own comment.
    internal HashSet<(string Type, decimal Strike)> GetChartsTabHighlightedStrikes(DateOnly expiration) =>
        _chartsTabHighlightedStrikes.Where(h => h.Expiration == expiration).Select(h => (h.Type, h.Strike)).ToHashSet();

    // Per-ticker polling cadence (seconds), default 6 — per explicit request, so certain symbols
    // can be polled more/less often than others instead of the one-size-fits-all fixed interval.
    // Same persistence pattern as AWS/Telegram above (tickers.json).
    internal static void SetPollingIntervalFor(string symbol, int seconds)
    {
        var tickers = TickerSettingsStore.Load();
        var idx = tickers.FindIndex(t => t.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return;

        tickers[idx] = tickers[idx] with { PollingIntervalSeconds = seconds };
        TickerSettingsStore.Save(tickers);
    }

    internal static int GetPollingIntervalFor(string symbol)
    {
        var tickers = TickerSettingsStore.Load();
        var entry = tickers.FirstOrDefault(t => t.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
        return entry?.PollingIntervalSeconds ?? 6;
    }

    // Per-ticker toggle: DailyChartForm's "D.PM" checkbox — controls whether the solid yellow
    // Daily SMA20 reference line (ChartPanel.EvaluateDailyPmAndBb) gets drawn on panel 1/2 (tab
    // Charts) and panel 3 (popup). Same persistence pattern as AWS/Telegram/polling interval above.
    internal static void SetDailyPmLineEnabledFor(string symbol, bool enabled)
    {
        var tickers = TickerSettingsStore.Load();
        var idx = tickers.FindIndex(t => t.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return;

        tickers[idx] = tickers[idx] with { DailyPmLineEnabled = enabled };
        TickerSettingsStore.Save(tickers);
    }

    internal static bool IsDailyPmLineEnabledFor(string symbol)
    {
        var tickers = TickerSettingsStore.Load();
        var entry = tickers.FirstOrDefault(t => t.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
        return entry?.DailyPmLineEnabled ?? true;
    }

    // Per-ticker toggle: DailyChartForm's "D40"/"D100"/"D200" checkboxes — which Daily SMA periods
    // (besides 20/D.PM, which has its own separate flag above) get the solid tab-Charts-only
    // reference line. A list (not one bool per period) so it's easy to check/toggle a single period
    // without touching the others.
    internal static void SetDailySmaLineEnabledFor(string symbol, int period, bool enabled)
    {
        var tickers = TickerSettingsStore.Load();
        var idx = tickers.FindIndex(t => t.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return;

        var periods = new HashSet<int>(tickers[idx].DailySmaLinesEnabled ?? new List<int>());
        if (enabled) periods.Add(period); else periods.Remove(period);

        tickers[idx] = tickers[idx] with { DailySmaLinesEnabled = periods.ToList() };
        TickerSettingsStore.Save(tickers);
    }

    internal static HashSet<int> GetDailySmaLinesEnabledFor(string symbol)
    {
        var tickers = TickerSettingsStore.Load();
        var entry = tickers.FirstOrDefault(t => t.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
        return new HashSet<int>(entry?.DailySmaLinesEnabled ?? new List<int>());
    }

    // Per-ticker options-chain strike count (per side — see IMarketDataService.GetOptionsChainAsync
    // and TickerEntry.StrikeCount's own comment). Per explicit request, tuned per symbol against
    // its own average daily move instead of one fixed 40 for everyone.
    internal static void SetStrikeCountFor(string symbol, int strikeCount)
    {
        var tickers = TickerSettingsStore.Load();
        var idx = tickers.FindIndex(t => t.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return;

        tickers[idx] = tickers[idx] with { StrikeCount = strikeCount };
        TickerSettingsStore.Save(tickers);
    }

    // $SPX only (per explicit request): the grid always shows this many OTM strikes per side when Counts is a number.
    private const int SpxOtmStrikes = 15;
    private static bool IsSpx(string symbol) => string.Equals(symbol, "$SPX", StringComparison.OrdinalIgnoreCase);

    internal static int GetStrikeCountFor(string symbol)
    {
        var tickers = TickerSettingsStore.Load();
        var entry = tickers.FirstOrDefault(t => t.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
        var count = entry?.StrikeCount ?? 40;
        // $SPX always asks for enough strikes to have SpxOtmStrikes per side (Schwab splits the count around the money), plus one of margin per side.
        return IsSpx(symbol) ? Math.Max(count, (SpxOtmStrikes + 1) * 2) : count;
    }

    // Startup only (see _isInitialTickerSelection): the saved spot for this ticker if there is one
    // AND it still falls inside some currently-connected monitor — otherwise centers on whichever
    // screen the window is appearing on (e.g. the saved spot was on a 2nd monitor that's since
    // been disconnected).
    private void ApplySavedOrCenteredWindowPosition()
    {
        if (_selectedTicker == null) return;
        var saved = WindowPositionStore.Load(_selectedTicker.Symbol);
        StartPosition = FormStartPosition.Manual;
        if (saved.HasValue && Screen.AllScreens.Any(s => s.Bounds.Contains(saved.Value)))
            Location = saved.Value;
        else
            CenterWindowOnCurrentScreen();
    }

    // Centers this window on whichever monitor it's currently on — per explicit request, every
    // ticker switch DURING a session (not the initial startup one) lands here, never on a saved spot.
    private void CenterWindowOnCurrentScreen()
    {
        StartPosition = FormStartPosition.Manual;
        var area = Screen.FromControl(this).WorkingArea;
        Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
    }

    // Applies a just-changed polling interval to the LIVE timer immediately, if it's currently
    // running for this same symbol — no need to disconnect/reconnect. The value is persisted either way; while a trade of
    // the Charts tab is open, or in the 1/min mode after 11 AM, UpdatePollingCadence decides when it takes effect.
    internal void ApplyLivePollingInterval(string symbol, int seconds)
    {
        if (_pollingTimer == null || _selectedTicker?.Symbol != symbol) return;
        if (_autoCaptureSession) _pollingTimer.Interval = Math.Max(1, seconds) * 1000;
        else UpdatePollingCadence();
    }

    // While at least one trade opened from the Charts tab (Simulation, Demo or Real) is open, or being opened, the poll runs at
    // this rhythm (or at the "Poll(s)" value if that one is faster). Nothing is saved to tickers.json: closing the last one
    // goes back to the configured value by itself.
    private const int ChartsTradePollSeconds = 4;
    private int _chartsOpensPending;                        // clicks on the Charts tab whose trade is still being opened (a Real order, its confirmation)
    private readonly AsyncLocal<bool> _chartsOpenScope = new(); // true inside such an open: RecordEntryAsync marks the row (and its Refuerzo) with it
    private bool _chartsPollFast;                           // only to log the change once

    // Runs a trade open that came from a click on the Charts tab: fast poll from the click, and back if no trade came out of it
    // (blocked, cancelled or rejected order).
    private async Task OpenFromChartsTabAsync(Func<Task> open)
    {
        _chartsOpensPending++;
        _chartsOpenScope.Value = true;
        try
        {
            UpdatePollingCadence();
            await open();
        }
        catch (Exception ex) { LogLine($"{DateTime.Now:HH:mm:ss} [Trade] Error al abrir: {ex.Message}", Color.Red); }
        finally
        {
            _chartsOpensPending--;
            UpdatePollingCadence();
        }
    }

    // The Charts tab controls with a practice open: a practice counts like a trade of that tab for the poll's rhythm.
    private readonly HashSet<object> _openPractices = new();

    internal void SetPracticeOpen(object owner, bool open)
    {
        if (!(open ? _openPractices.Add(owner) : _openPractices.Remove(owner))) return;
        UpdatePollingCadence();
        ShowContractsSelection();
    }

    private bool HasOpenChartsTrade() => _chartsOpensPending > 0 || _openPractices.Count > 0 || dgvTrades.Rows.Cast<DataGridViewRow>().Any(r =>
        r.Tag is TradeRowTag { FromChartsTab: true } && string.IsNullOrEmpty(r.Cells["colTradeExitTime"].Value?.ToString()));

    // The live timer's interval; assigned only when it changes, so the countdown is not restarted on every call.
    private void SetPollTimerSeconds(int seconds)
    {
        if (_pollingTimer != null && _pollingTimer.Interval != seconds * 1000) _pollingTimer.Interval = seconds * 1000;
    }

    // Decides the poll's rhythm. A trade of the Charts tab open: ChartsTradePollSeconds. Otherwise the "Poll(s)" value; but
    // after 11 AM it depends on the trades: with at least one open trade (any kind) it runs at that value so its PnL keeps
    // refreshing, with none it sits at 1/min. The 3:55 PM auto-capture session is not touched. Called on every tick, when a
    // trade opens or closes and when "Poll(s)" changes.
    // allowStop (only from the poll's own tick, never from a trade open/close): with the Settings checkbox on and no open trade
    // it stops the poll. Returns true when it did, so the tick does not fetch once more.
    private bool UpdatePollingCadence(bool allowStop = false)
    {
        var stopped = ApplyPollingCadence(allowStop);
        NotifyFastPoll();
        return stopped;
    }

    // The Charts windows show the fast rhythm in their "Poll(s)" box while it is on: the seconds in effect for that symbol, or null.
    internal event Action? FastPollChanged;
    private string _fastPollShown = string.Empty;

    internal int? FastPollSecondsFor(string symbol) =>
        _pollingTimer != null && !_autoCaptureSession && _selectedTicker?.Symbol == symbol && HasOpenChartsTrade()
            ? Math.Min(Math.Max(1, GetPollingIntervalFor(symbol)), ChartsTradePollSeconds)
            : null;

    private void NotifyFastPoll()
    {
        var symbol = _selectedTicker?.Symbol ?? string.Empty;
        var state = FastPollSecondsFor(symbol) is { } s ? $"{symbol}:{s}" : string.Empty;
        if (state == _fastPollShown) return;
        _fastPollShown = state;
        FastPollChanged?.Invoke();
    }

    private bool ApplyPollingCadence(bool allowStop)
    {
        if (_pollingTimer == null || _autoCaptureSession) return false;
        var chartsTrade = HasOpenChartsTrade();
        var hasOpenTrade = chartsTrade || dgvTrades.Rows.Cast<DataGridViewRow>().Any(r =>
            r.Tag is TradeRowTag && string.IsNullOrEmpty(r.Cells["colTradeExitTime"].Value?.ToString()));
        var late = MarketHours.IsPastStopTime;
        if (late && allowStop && _chkStopPollingAt11?.Checked == true && !hasOpenTrade && !_stopAt11Suppressed)
        {
            LogLine($"{DateTime.Now:HH:mm:ss} [Polling] 11:00 AM sin trades abiertos: polling detenido", Color.Gray);
            StopPolling();
            return true;
        }
        if (_offlineSince != null) { SetPollTimerSeconds(OfflineRetrySeconds); return false; }
        var configured = Math.Max(1, _selectedTicker != null ? GetPollingIntervalFor(_selectedTicker.Symbol) : 6);
        var seconds = chartsTrade ? Math.Min(configured, ChartsTradePollSeconds) : configured;

        if (late && !hasOpenTrade)
        {
            _chartsPollFast = false;
            if (!_throttledAfter11)
            {
                _throttledAfter11 = true;
                SetPollTimerSeconds(60);
                LogLine($"{DateTime.Now:HH:mm:ss} [Polling] Sin trades abiertos: polling a 60 s", Color.Gray);
            }
            return false;
        }

        var wasThrottled = late && _throttledAfter11;
        _throttledAfter11 = false;
        SetPollTimerSeconds(seconds);
        if (chartsTrade != _chartsPollFast)
        {
            _chartsPollFast = chartsTrade;
            LogLine($"{DateTime.Now:HH:mm:ss} [Polling] {(chartsTrade ? "Trade abierto desde Charts" : "Trades de Charts cerrados")}: polling a {seconds} s", Color.Gray);
        }
        else if (wasThrottled)
            LogLine($"{DateTime.Now:HH:mm:ss} [Polling] Trade abierto: polling a {seconds} s", Color.Gray);
        return false;
    }

    // True only for the VERY FIRST ticker selection of this run — the auto-select
    // ClaimTickerSlotAndSelect does at startup (PerformClick routes through this same handler).
    // That one applies the ticker's saved window position (or centers if none/off-screen); any
    // LATER selection (the user manually clicking a different ticker button) always just centers,
    // per explicit request — never jumps to that other ticker's saved spot mid-session.
    private bool _isInitialTickerSelection = true;

    private void TickerButton_Click(object? sender, EventArgs e)
    {
        if (sender is not Button clicked) return;

        foreach (var btn in flpTickers.Controls.OfType<Button>())
        {
            btn.BackColor = SystemColors.Control;
            btn.ForeColor = SystemColors.ControlText;
            btn.Font = new Font(btn.Font, FontStyle.Regular);
        }

        clicked.BackColor = Color.SteelBlue;
        clicked.ForeColor = Color.White;
        clicked.Font = new Font(clicked.Font, FontStyle.Bold);

        _selectedTicker = clicked.Tag as TickerEntry;
        SelectDefaultCountsFor(_selectedTicker?.Symbol);
        RefreshAwsTelegramSettingsCheckboxes();
        if (_isInitialTickerSelection)
        {
            _isInitialTickerSelection = false;
            ApplySavedOrCenteredWindowPosition();
        }
        else
        {
            CenterWindowOnCurrentScreen();
        }
        UpdateEarningsStatusLabel();
        UpdateAllTimeHighStatusLabel();
        UpdateTargetPriceStatusLabel();
        _forcedStrikes.Clear();
        _chartsTabHighlightedStrikes.Clear();

        // Reset to blank placeholder rows — real quotes arrive once Start Polling/Fetch Quotes
        // is used, so keep the grids looking like ready tables in the meantime.
        dgvQuotes.Rows.Clear();
        dgvQuotesNext.Rows.Clear();
        dgvTrades.Rows.Clear();
        PadWithBlankRows(dgvQuotes, 8);
        PadWithBlankRows(dgvQuotesNext, 8);

        RestoreOpenTrades(_selectedTicker?.Symbol ?? string.Empty);
        PadWithBlankRows(dgvTrades, 4);
    }

    // Shows the next earnings date for the selected symbol next to "User: ..." in the status bar
    // (EarningsDateStore, filled in by hand for now — no UI to edit it yet). Split across 2
    // ToolStripStatusLabels (date + "(remaining N days)") since a single label can't mix 2 fonts/
    // colors — only the "remaining" part changes styling.
    private void UpdateEarningsStatusLabel()
    {
        var entry = _selectedTicker != null
            ? EarningsDateStore.Load().FirstOrDefault(e => e.Symbol.Equals(_selectedTicker.Symbol, StringComparison.OrdinalIgnoreCase))
            : null;

        if (entry == null)
        {
            lblEarningsDate.Text = string.Empty;
            lblEarningsRemaining.Text = string.Empty;
            return;
        }

        var remainingDays = entry.EarningDate.DayNumber - DateOnly.FromDateTime(DateTime.Today).DayNumber;

        lblEarningsDate.Text = $"Earning Date: {entry.EarningDate:yyyy-MM-dd}";
        lblEarningsRemaining.Text = $"( Remaining {remainingDays} days)";

        Color color;
        FontStyle style;
        if (remainingDays < 0)      { color = Color.Orange; style = FontStyle.Bold; }
        else if (remainingDays < 5) { color = Color.Red;     style = FontStyle.Bold; }
        else                        { color = Color.Green;   style = FontStyle.Regular; }

        lblEarningsRemaining.ForeColor = color;
        lblEarningsRemaining.Font = new Font(statusStrip1.Font, style);
    }

    // Shows the persisted All-Time High for the selected symbol (AllTimeHighStore, same value the
    // chart's own "ATH" checkbox draws) next to the earnings labels in the status bar — refreshed
    // only on ticker selection (same as UpdateEarningsStatusLabel; the ATH itself only ever changes
    // once/day at the 4pm close, so this doesn't need to be live). Blank if no ATH has been
    // persisted yet for this symbol.
    private ToolStripStatusLabel lblTargetPrice = null!;

    // "TargetP= 337.68  10.02 09:45" — the trailing "MM.dd HH:mm" (24h, this PC's local clock) is
    // when Finviz was actually scraped for this value, so a stale number is recognizable. Status
    // bar only — the chart's own TargetP label stays price-only, per explicit request.
    private static string FormatTargetPriceStatus(decimal price, DateTime fetchedAtUtc) =>
        $"TargetP= {price.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)}  " +
        $"{fetchedAtUtc.ToLocalTime().ToString("MM.dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)}";

    // Shows the cached Finviz target price for the selected symbol right away (blank if none yet
    // or the symbol isn't a supported stock), then asks the service for a fresh one — it caches
    // for 25 min and shares that cache with the Charts tab's own refresh, so this never adds
    // scraping beyond one fetch per symbol per window. TargetPriceUpdated fills the label in when
    // a fresh value lands.
    private void UpdateTargetPriceStatusLabel()
    {
        var symbol = _selectedTicker?.Symbol;
        if (symbol == null) { lblTargetPrice.Text = string.Empty; return; }
        var cached = FinvizTargetPriceService.GetCachedWithTime(symbol);
        lblTargetPrice.Text = cached != null ? FormatTargetPriceStatus(cached.Value.Price, cached.Value.FetchedAtUtc) : string.Empty;
        _ = FinvizTargetPriceService.GetTargetPriceAsync(symbol);
    }

    private void UpdateAllTimeHighStatusLabel()
    {
        var ath = _selectedTicker != null ? AllTimeHighStore.Load(_selectedTicker.Symbol) : null;
        lblAllTimeHigh.Text = ath != null ? $"ATH: {ath.Value.Value:F2}" : string.Empty;
        SetAllTimeHighLabelStyle();
    }

    // Own state, independent of the Charts tab/popup toolbar's "ATH" checkbox (which only shows
    // the line when the price is also near it — see chart.html's athNear). Three modes, one click each step:
    //   0 Auto     - gray, regular: the checkbox + proximity rule (the default; not remembered between runs),
    //   1 Armed    - green, bold: the line is always shown,
    //   2 Disarmed - gray, struck through: the line is always hidden, even close to the ATH.
    private int _athMode;

    private void SetAllTimeHighLabelStyle()
    {
        lblAllTimeHigh.ForeColor = _athMode == 1 ? Color.Green : SystemColors.GrayText;
        lblAllTimeHigh.Font = new Font(statusStrip1.Font, _athMode == 1 ? FontStyle.Bold : _athMode == 2 ? FontStyle.Strikeout : FontStyle.Regular);
    }

    // Clicking "ATH: xxx.xx" in the status bar steps Auto -> Armed -> Disarmed -> Auto on whichever of
    // panel 1/2 (Charts tab) and panel 3 (Live Chart popup) are currently open for this symbol —
    // independent of the "ATH" checkbox, which only matters in Auto. No-op (state still steps for
    // next time) if neither is open — nothing to actually push it to yet.
    private void LblAllTimeHigh_Click(object? sender, EventArgs e)
    {
        _athMode = (_athMode + 1) % 3;
        SetAllTimeHighLabelStyle();
        if (_chartsTabForm != null) _ = _chartsTabForm.SetAllTimeHighModeAsync(_athMode);
        if (_selectedTicker != null && _liveChartForms.TryGetValue(_selectedTicker.Symbol, out var liveChart) && !liveChart.IsDisposed)
            _ = liveChart.SetAllTimeHighModeAsync(_athMode);
    }

    private static void AppendTradeStats(bool isDemo, string symbol, string optionType, int level, decimal? strike, decimal pnlPercent,
        decimal entrySpot, decimal? exitSpot, DateTime entryTime, TimeSpan duration)
    {
        var call = optionType.Equals("CALL", StringComparison.OrdinalIgnoreCase);
        var itm = strike is { } k && entrySpot > 0m && (call ? k < entrySpot : k > entrySpot);
        var eastern = TimeZoneInfo.ConvertTime(entryTime, TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"));
        TradeStatsCsv.Append(isDemo ? "Demo" : "Real", symbol, optionType, level, itm, pnlPercent, entrySpot, exitSpot, eastern, duration);
    }

    private void RestoreOpenTrades(string symbol)
    {
        if (string.IsNullOrEmpty(symbol)) return;

        var saved = OpenTradesStore.Load()
            .Where(t => t.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var today = DateOnly.FromDateTime(DateTime.Today);

        foreach (var t in saved)
        {
            // Check if already visible in the Trades DGV (avoid duplicates)
            bool alreadyShown = dgvTrades.Rows
                .Cast<DataGridViewRow>()
                .Any(r => r.Tag is TradeRowTag tag && tag.TradeId == t.TradeId);
            if (alreadyShown) continue;

            if (t.ExpirationDate < today)
            {
                // Expired — close it out in the backend (PnL = 0, since it's worthless past
                // expiration) but don't add a row to the grid at all; the user only wants to see
                // trades that are still open/valid, not a "Closed" row for something that just
                // expired unattended.
                var entryTime = t.EntryTime;
                var now       = DateTime.Now;
                var duration  = now - entryTime;
                var pnl       = Math.Round((0m - t.EntryPrice) * decimal.Parse(t.Contracts) * 100, 2);
                var pnlPct    = t.EntryPrice > 0 ? Math.Round(pnl / (t.EntryPrice * decimal.Parse(t.Contracts) * 100) * 100, 1) : 0m;

                OpenTradesStore.Remove(t.TradeId);
                int.TryParse(t.Level, out var expiredLevel);
                AppendTradeStats(t.IsDemo, t.Symbol, t.OptionType, expiredLevel,
                    decimal.TryParse(t.StrikePrice.ToString(), out var expiredStrike) ? expiredStrike : null,
                    pnlPct, t.EntrySpotPrice, null, entryTime, duration); // closed unattended: no closing spot
                if (t.TradeId != 0) // 0 == entry never even got a local id (SaveTradeToApiAsync failed outright) — nothing to close
                    _ = CloseTradeInApiAsync(t.TradeId, 0m, pnl, pnlPct, duration);
            }
            else
            {
                // Still valid — restore as open trade
                decimal.TryParse(TargetSettingsStore.Load(), out var targetPct);
                // Empty PnlTarget = the user deleted this trade's target (RemoveTradeTarget): back without T_Bid / auto-close.
                var targetDeleted = string.IsNullOrEmpty(t.PnlTarget);
                var tBid = targetDeleted ? string.Empty : Math.Round(t.EntryPrice * (1 + targetPct / 100m) + TargetCommissionPerContract, 2).ToString("F2");

                dgvTrades.Rows.Add(
                    t.EntryTime.ToString("HH:mm:ss"), t.OptionType, t.StrikePrice,
                    string.Empty, t.EntryPrice.ToString("F2"), t.Contracts,
                    t.EntryPrice.ToString("F2"), t.EntryPrice.ToString("F2"), tBid,
                    "0.00", "0.00", t.PnlTarget,
                    string.Empty, "Close");

                var restoredRow = dgvTrades.Rows[dgvTrades.Rows.Count - 1];
                restoredRow.Tag = new TradeRowTag(t.TradeId, t.EntryTime, SuppressAutoClose: targetDeleted, ExpirationDate: t.ExpirationDate, EntrySpotPrice: t.EntrySpotPrice, EntrySpotColor: t.EntrySpotColor, EntryExtImagePath: t.EntryExtImagePath, FromChartsTab: t.FromChartsTab, StopLossPct: t.StopLossPct);
                restoredRow.Cells["colTradeEntryPrice"].Style.ForeColor = Color.DodgerBlue;
                restoredRow.Cells["colTradeCBid"].Style.ForeColor       = Color.Orange;
                restoredRow.Cells["colTradeCBid"].Style.Font            = new Font(dgvTrades.Font, FontStyle.Bold);
                restoredRow.Cells["colTradeTBid"].Style.ForeColor       = Color.LimeGreen;
                SetTradeTypeColor(restoredRow, t.OptionType);
                restoredRow.Cells["colTradeDemoReal"].Value = t.IsDemo ? "Demo" : "Real";

                // LogLine($"{DateTime.Now:HH:mm:ss} Restored open trade ({t.OptionType}) Strike: {t.StrikePrice}  Entry: {t.EntryPrice:F2}  Contracts: {t.Contracts}", Color.Cyan);
            }
        }

        RestoreOpenSimulationTrades(symbol, today);

        // RestoreOpenTrades/RestoreOpenSimulationTrades mutate dgvTrades directly, unlike
        // RecordEntryAsync/CloseTradeRowAsync — neither raises this on its own, so the Charts tab's
        // own mirrored _dgvTrades (TwoPanelChartsControl.RefreshTradesGrid, wired to this event)
        // never found out if it was already connected for this symbol before the restore ran.
        OnTradesUpdatedEvent?.Invoke(symbol);
    }

    // "Trade Simulation" trades (Charts tab) — same still-open/expired split as RestoreOpenTrades
    // above, just against SimulationTradesStore and matched by LocalId (their tradeId is always 0,
    // shared by every simulation trade, so it can't identify a row the way TradeId does above).
    private void RestoreOpenSimulationTrades(string symbol, DateOnly today)
    {
        var saved = SimulationTradesStore.Load()
            .Where(t => t.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (saved.Count == 0) return;

        foreach (var t in saved)
        {
            bool alreadyShown = dgvTrades.Rows
                .Cast<DataGridViewRow>()
                .Any(r => r.Tag is TradeRowTag tag && tag.LocalId == t.LocalId);
            if (alreadyShown) continue;

            if (t.ExpirationDate < today)
            {
                // Expired unattended — just drop it, no close-out needed (never reached the
                // API/TradeHistoryStore on entry either, see RecordEntryAsync's isSimulation skip).
                SimulationTradesStore.Remove(t.LocalId);
                continue;
            }

            decimal.TryParse(TargetSettingsStore.Load(), out var targetPct);
            var tBid = Math.Round(t.EntryPrice * (1 + targetPct / 100m) + TargetCommissionPerContract, 2);

            dgvTrades.Rows.Add(
                t.EntryTime.ToString("HH:mm:ss"), t.OptionType, t.StrikePrice,
                string.Empty, t.EntryPrice.ToString("F2"), t.Contracts,
                t.EntryPrice.ToString("F2"), t.EntryPrice.ToString("F2"), tBid.ToString("F2"),
                "0.00", "0.00", t.PnlTarget,
                string.Empty, "Close");

            var restoredRow = dgvTrades.Rows[dgvTrades.Rows.Count - 1];
            restoredRow.Tag = new TradeRowTag(0, t.EntryTime, ExpirationDate: t.ExpirationDate,
                EntrySpotPrice: t.EntrySpotPrice, EntrySpotColor: t.EntrySpotColor, LocalId: t.LocalId, FromChartsTab: true, StopLossPct: t.StopLossPct); // Simulation trades only come from the Charts tab
            restoredRow.Cells["colTradeEntryPrice"].Style.ForeColor = Color.DodgerBlue;
            restoredRow.Cells["colTradeCBid"].Style.ForeColor       = Color.Orange;
            restoredRow.Cells["colTradeCBid"].Style.Font            = new Font(dgvTrades.Font, FontStyle.Bold);
            restoredRow.Cells["colTradeTBid"].Style.ForeColor       = Color.LimeGreen;
            SetTradeTypeColor(restoredRow, t.OptionType);
            restoredRow.Cells["colTradeDemoReal"].Value = "Simulation";
        }
    }

    // Blank placeholder rows never get a Tag, unlike real trade rows (TradeRowTag) — use that
    // to strip them out right before a real row is added, so blanks never sit above real data.
    private static void RemoveBlankPlaceholderRows(DataGridView grid)
    {
        for (int i = grid.Rows.Count - 1; i >= 0; i--)
        {
            if (grid.Rows[i].Tag == null)
                grid.Rows.RemoveAt(i);
        }
    }

    private static void SetTradeTypeColor(DataGridViewRow row, string optionType)
    {
        row.Cells["colTradeType"].Style.ForeColor =
            optionType.Equals("CALL", StringComparison.OrdinalIgnoreCase) ? Color.Green : Color.Red;
    }

    private void TradeRadioButton_CheckedChanged(object? sender, EventArgs e)
    {
        rbNoTrade.ForeColor = rbNoTrade.Checked ? Color.DarkOrange : SystemColors.ControlText;
        rbNoTrade.Font = new Font(rbNoTrade.Font, rbNoTrade.Checked ? FontStyle.Bold : FontStyle.Regular);
        rbTrade.ForeColor = rbTrade.Checked ? Color.Green : SystemColors.ControlText;
        rbTrade.Font = new Font(rbTrade.Font, rbTrade.Checked ? FontStyle.Bold : FontStyle.Regular);
        rbTradeTarget.ForeColor = rbTradeTarget.Checked ? Color.Green : SystemColors.ControlText;
        rbTradeTarget.Font = new Font(rbTradeTarget.Font, rbTradeTarget.Checked ? FontStyle.Bold : FontStyle.Regular);
        rbNoTradeTarget.ForeColor = rbNoTradeTarget.Checked ? Color.DarkOrange : SystemColors.ControlText;
        rbNoTradeTarget.Font = new Font(rbNoTradeTarget.Font, rbNoTradeTarget.Checked ? FontStyle.Bold : FontStyle.Regular);
    }

    // Which balance this instance works with: Demo or Real, set by the Charts tab's trade radios (Demo-Target
    // and Simulation = Demo, Real-Target = Real). Per process, so static. Demo until a radio says otherwise.
    internal static BalanceMode CurrentBalanceMode { get; private set; } = BalanceMode.Demo;

    // True while the box is being filled from the file — the TextChanged that follows must not write it back.
    private bool _loadingBalance;
    private FileSystemWatcher? _balanceWatcher;
    private System.Windows.Forms.Timer? _balanceReloadTimer;

    private void LoadBalance()
    {
        var balance = BalanceStore.Load(CurrentBalanceMode);
        _loadingBalance = true;
        try { txtBalance.Text = balance > 0 ? balance.ToString("F0") : string.Empty; }
        finally { _loadingBalance = false; }
        UpdatePositionAmount();
    }

    // The trade radios picked Demo or Real: the balance box shows that mode's balance from now on.
    internal void SetBalanceMode(BalanceMode mode)
    {
        if (CurrentBalanceMode == mode) return;
        CurrentBalanceMode = mode;
        LoadBalance();
        ShowContractsSelection();
        RefreshContractCells();
    }

    // Other instances (and this one, when a demo trade closes) rewrite balance_demo.json: an instance that
    // works in Demo mode picks the new value up; one in Real mode ignores it.
    private void StartBalanceWatcher()
    {
        try
        {
            Directory.CreateDirectory(BalanceStore.DirectoryPath);
            _balanceReloadTimer = new System.Windows.Forms.Timer { Interval = 250 };
            _balanceReloadTimer.Tick += (s, e) =>
            {
                _balanceReloadTimer!.Stop();
                LoadBalance(); // the balance (and fund) of the mode this instance works in
            };

            _balanceWatcher = new FileSystemWatcher(BalanceStore.DirectoryPath, "*.json") // balance_*.json and premium_*.json (the handler below only reloads for this mode's files)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true
            };
            FileSystemEventHandler onChange = (s, e) =>
            {
                // Settings > BB Vol changed (also by another instance): panel 2's arrows show or hide.
                if (e.Name != null && e.Name.Equals("bbvol.json", StringComparison.OrdinalIgnoreCase))
                {
                    if (IsHandleCreated && !IsDisposed) BeginInvoke(() =>
                    {
                        var visible = BbVolSettingsStore.Visible;
                        if (_chkBbVol != null && _chkBbVol.Checked != visible) { _syncingBbVol = true; _chkBbVol.Checked = visible; _syncingBbVol = false; }
                        _chartsTabForm?.ApplyBbVolVisibility(visible);
                    });
                    return;
                }
                // The Contracts selection changed (also by another instance): the box and the Conts column must show what will be sent.
                if (e.Name != null && e.Name.StartsWith("contracts_", StringComparison.OrdinalIgnoreCase))
                {
                    if (IsHandleCreated && !IsDisposed) BeginInvoke(() => { ShowContractsSelection(); RefreshContractCells(); });
                    return;
                }
                // Only this mode's balance / fund files matter (balance_demo.json, premium_demo.json | ..._real.json).
                var suffix = CurrentBalanceMode == BalanceMode.Demo ? "_demo.json" : "_real.json";
                if (e.Name == null || !e.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                    || !(e.Name.StartsWith("balance_", StringComparison.OrdinalIgnoreCase) || e.Name.StartsWith("premium_", StringComparison.OrdinalIgnoreCase))) return;
                // Several events per write — debounce on the UI thread.
                if (IsHandleCreated && !IsDisposed) BeginInvoke(() => { _balanceReloadTimer?.Stop(); _balanceReloadTimer?.Start(); });
            };
            _balanceWatcher.Changed += onChange;
            _balanceWatcher.Created += onChange;
            _balanceWatcher.Renamed += (s, e) => onChange(s, e);
        }
        catch
        {
            // No live sync if the watcher cannot start — the balance still loads at startup and on mode change.
        }
    }

    // The Balance box writes the file on every keystroke, so a hand edit is logged for the Balance tab ONCE, when the user finishes
    // (leaves the box or presses Enter) and only if the value changed since they entered it. What the box loads from the file
    // (mode change, another instance) never counts: that fills it with _loadingBalance on.
    private decimal? _balanceAtEnter;

    private void WireBalanceEditLog()
    {
        txtBalance.Enter += (s, e) => _balanceAtEnter = decimal.TryParse(txtBalance.Text, out var v) ? v : null;
        txtBalance.Leave += (s, e) => CommitBalanceEdit();
        txtBalance.KeyDown += (s, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            CommitBalanceEdit();
            e.SuppressKeyPress = true;
        };
    }

    private void CommitBalanceEdit()
    {
        if (_loadingBalance || !decimal.TryParse(txtBalance.Text, out var value) || value == _balanceAtEnter) return;
        _balanceAtEnter = value;
        BalanceEventsStore.Add(CurrentBalanceMode == BalanceMode.Demo ? "Demo" : "Real", DateTime.Now, value);
    }

    private void TxtBalance_TextChanged(object? sender, EventArgs e)
    {
        UpdatePositionAmount();
        if (_loadingBalance) return; // filled from the file, not typed
        if (decimal.TryParse(txtBalance.Text, out var balance))
            BalanceStore.Save(CurrentBalanceMode, balance);
    }

    // ---- Settings: where the result of a closed Demo trade goes (balance or reinvestment fund) ----
    private RadioButton? _rbReinvestBalance, _rbReinvestPremium;
    private Label? _lblPremiumFund;
    private bool _loadingReinvest;

    private void BuildReinvestGroup()
    {
        var grp = new GroupBox { Text = "Trade result (Demo / Real)", Location = new Point(525, 345), Size = new Size(265, 125) };
        _rbReinvestBalance = new RadioButton { Text = "Add to balance", Location = new Point(10, 20), AutoSize = true };
        _rbReinvestPremium = new RadioButton { Text = "Add to premium (reinvest)", Location = new Point(10, 42), AutoSize = true };
        _lblPremiumFund = new Label { Location = new Point(10, 66), AutoSize = true };
        var btnReset = new Button { Text = "Reset fund", Location = new Point(10, 90), Size = new Size(110, 24) };
        var btnMove = new Button { Text = "Move to balance", Location = new Point(126, 90), Size = new Size(120, 24) };
        grp.Controls.AddRange(new Control[] { _rbReinvestBalance, _rbReinvestPremium, _lblPremiumFund, btnReset, btnMove });
        tabSettings.Controls.Add(grp);

        _loadingReinvest = true;
        _rbReinvestPremium.Checked = ReinvestModeStore.Load() == ReinvestMode.Premium;
        _rbReinvestBalance.Checked = !_rbReinvestPremium.Checked;
        _loadingReinvest = false;

        EventHandler onMode = (s, e) =>
        {
            if (_loadingReinvest || s is not RadioButton { Checked: true }) return;
            ReinvestModeStore.Save(_rbReinvestPremium!.Checked ? ReinvestMode.Premium : ReinvestMode.Balance);
            UpdatePositionAmount();
        };
        _rbReinvestBalance.CheckedChanged += onMode;
        _rbReinvestPremium.CheckedChanged += onMode;
        btnReset.Click += (s, e) => { BalanceStore.ResetPremiumFund(CurrentBalanceMode); UpdatePositionAmount(); };
        btnMove.Click += (s, e) => { BalanceStore.MovePremiumFundToBalance(CurrentBalanceMode); LoadBalance(); };
    }

    // Settings tab: stop the polling for good at 11:00 AM ET when no trade is open (instead of only slowing it to 1/min).
    // Checked by default (every run starts with it on) and not remembered between runs. It never stops a poll with an open trade, never the 3:55 PM
    // auto-capture session, and not a poll the user started by hand after 11:00 (that one runs until the market closes).
    private CheckBox? _chkStopPollingAt11;
    private CheckBox? _chkBbVol;
    private bool _syncingBbVol;
    private bool _stopAt11Suppressed;

    private void BuildStopPollingAt11Checkbox()
    {
        _chkStopPollingAt11 = new CheckBox { Text = "Stop polling at 11:00 AM (no open trades)", Location = new Point(800, 478), AutoSize = true, Checked = false }; // off by default: after 11:00 AM with no open trade the poll sits at 1/min (still saving the CSVs) until the close
        tabSettings.Controls.Add(_chkStopPollingAt11);

        // right under it: the external images from this app's ToS Imagen window instead of the screen coordinates (on by default)
        var chkToSImageCapture = new CheckBox
        {
            Text = "Captura de ToS Imagen (no coordenadas)", AutoSize = true, Location = new Point(800, 478 + 24),
            Checked = ToSImageCaptureSettingsStore.Enabled
        };
        new ToolTip().SetToolTip(chkToSImageCapture, "Las imágenes externas salen de la ventana ToS Imagen, no de las coordenadas de pantalla");
        chkToSImageCapture.CheckedChanged += (s, e) => ToSImageCaptureSettingsStore.Save(chkToSImageCapture.Checked);
        tabSettings.Controls.Add(chkToSImageCapture);

        // and under it: today's 1-minute PDF of each symbol of this PC sent to Telegram once it is made, after 11:00 ET (on by default)
        var chkPdfTelegram = new CheckBox
        {
            Text = "Enviar PDF de 1 min a Telegram (11 AM)", AutoSize = true, Location = new Point(800, 478 + 48),
            Checked = PdfTelegramSettingsStore.Enabled
        };
        new ToolTip().SetToolTip(chkPdfTelegram, "Después de las 11:00 ET envía el PDF de hoy de cada símbolo de esta PC, una sola vez");
        chkPdfTelegram.CheckedChanged += (s, e) => PdfTelegramSettingsStore.Save(chkPdfTelegram.Checked);
        tabSettings.Controls.Add(chkPdfTelegram);

        // "Saliendo de Bollinger con Volatilidad": shows the arrows of panel 2 of the Charts tab (on by default; the analysis and the saving go on either way)
        _chkBbVol = new CheckBox { Text = "BB Vol (flechas panel 2)", AutoSize = true, Location = new Point(800, 478 + 72), Checked = BbVolSettingsStore.Visible };
        new ToolTip().SetToolTip(_chkBbVol, "Saliendo de Bollinger con Volatilidad: flecha en la vela de 15 min cuando las 3 condiciones coinciden");
        _chkBbVol.CheckedChanged += (s, e) =>
        {
            if (_syncingBbVol) return;
            BbVolSettingsStore.Save(_chkBbVol.Checked);
            _chartsTabForm?.ApplyBbVolVisibility(_chkBbVol.Checked);
        };
        tabSettings.Controls.Add(_chkBbVol);
    }

    // Settings tab: the 1-minute price-action note of the Charts tab (9:30-11:00 ET) — on/off (global, starts on) and delete today's.
    private void BuildOneMinuteGroup()
    {
        var grp = new GroupBox { Text = "1-minute note (9:30-11:00 ET)", Location = new Point(800, 390), Size = new Size(310, 80) };
        var chk = new CheckBox { Text = "Create 1m MD", Location = new Point(10, 22), AutoSize = true, Checked = TwoPanelChartsControl.OneMinEnabled };
        chk.CheckedChanged += (s, e) => TwoPanelChartsControl.OneMinEnabled = chk.Checked;
        var btn = new Button { Text = "Delete today's 1m MD + images", Location = new Point(10, 46), Size = new Size(220, 26) };
        btn.Click += (s, e) =>
        {
            if (_selectedTicker != null) TwoPanelChartsControl.DeleteOneMinuteNoteToday(this, _selectedTicker.Symbol); // selected symbol only, no confirmation
        };
        grp.Controls.AddRange(new Control[] { chk, btn });
        tabSettings.Controls.Add(grp);
    }

    private void RefreshReinvestUi()
    {
        if (_lblPremiumFund == null) return;
        _lblPremiumFund.Text = $"Reinvested fund: {BalanceStore.LoadPremiumFund(CurrentBalanceMode):N2}";
    }

    private void UpdatePositionAmount()
    {
        var positionSizeStr = PositionSizeSettingsStore.Load();
        if (!decimal.TryParse(txtBalance.Text, out var balance) ||
            !decimal.TryParse(positionSizeStr, out var positionPct))
        {
            lblPositionAmount.Text = string.Empty;
            return;
        }

        var amount = BalanceStore.PositionAmount(CurrentBalanceMode, balance, positionPct);
        lblPositionAmount.Text = $"{positionPct}% : {amount:F0}";
        RefreshReinvestUi();
    }

    private void LoadSchwabCredentials()
    {
        var creds = SchwabCredentialsStore.Load();
        var hasCreds = !string.IsNullOrEmpty(creds.ApiKey) && !string.IsNullOrEmpty(creds.ApiSecret);
        lblCredentialsSaved.Visible = hasCreds;

        var tokens = SchwabTokenStore.Load();
        if (tokens != null && !string.IsNullOrEmpty(tokens.AccessToken))
        {
            lblTokenStatus.Text = $"Token OK — expires {tokens.AccessTokenExpiresAt.ToLocalTime():HH:mm:ss}";
            lblTokenStatus.ForeColor = Color.Green;

            // Only the first ticker instance checks refresh token expiry
            CheckRefreshTokenExpiry(tokens);
        }
        else
        {
            lblTokenStatus.Text = "No token — click Login";
            lblTokenStatus.ForeColor = Color.OrangeRed;
        }
    }

    private bool IsPrimaryTickerInstance()
    {
        var tickers = TickerSettingsStore.Load();
        if (tickers.Count == 0 || _selectedTicker == null) return false;
        return tickers[0].Symbol == _selectedTicker.Symbol;
    }

    private void CheckRefreshTokenExpiry(SchwabTokens tokens)
    {
        // Only the primary (first) ticker instance shows this warning
        if (!IsPrimaryTickerInstance()) return;

        var today    = DateTime.Today;
        var isMonday = today.DayOfWeek == DayOfWeek.Monday;
        var expiresLocal = tokens.RefreshTokenExpiresAt.ToLocalTime();
        var daysLeft = (expiresLocal.Date - today).TotalDays;

        if (daysLeft <= 1)
        {
            var msg = $"{DateTime.Now:HH:mm:ss} [Token] ⚠ REFRESH TOKEN expires {expiresLocal:yyyy-MM-dd} — click Login before 9:30 AM to renew!";
            // LogLine(msg, Color.OrangeRed);
            lblTokenStatus.Text = "Refresh token expiring — Login needed!";
            lblTokenStatus.ForeColor = Color.OrangeRed;
        }
        else if (isMonday && daysLeft <= 3)
        {
            var msg = $"{DateTime.Now:HH:mm:ss} [Token] Refresh token expires in {(int)daysLeft} days ({expiresLocal:yyyy-MM-dd})";
            // LogLine(msg, Color.Orange);
        }
    }

    private void BtnLogin_Click(object? sender, EventArgs e)
    {
        var creds = SchwabCredentialsStore.Load();
        if (string.IsNullOrEmpty(creds.ApiKey))
        {
            MessageBox.Show("Save your API Key first in Schwab Credentials.", "Missing API Key", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var authUrl = $"https://api.schwabapi.com/v1/oauth/authorize" +
                      $"?response_type=code" +
                      $"&client_id={Uri.EscapeDataString(creds.ApiKey)}" +
                      $"&redirect_uri={Uri.EscapeDataString("https://127.0.0.1")}";

        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(authUrl) { UseShellExecute = true });
        lblTokenStatus.Text = "Paste the full callback URL below and press Enter";
        lblTokenStatus.ForeColor = Color.DarkBlue;
        txtResponse.Text = string.Empty;
        txtResponse.Focus();
    }

    private async void TxtResponse_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode != Keys.Enter) return;
        e.SuppressKeyPress = true;

        var input = txtResponse.Text.Trim();
        if (string.IsNullOrEmpty(input)) return;

        // Extract the code from the callback URL: https://127.0.0.1?code=XXXX&session=...
        string code;
        try
        {
            var uri = new Uri(input.Contains("?") ? input : $"https://x.com?{input}");
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            code = query["code"] ?? string.Empty;
        }
        catch
        {
            code = input; // user pasted the code directly
        }

        if (string.IsNullOrEmpty(code))
        {
            lblTokenStatus.Text = "Could not extract code from URL";
            lblTokenStatus.ForeColor = Color.Red;
            return;
        }

        try
        {
            lblTokenStatus.Text = "Exchanging code...";
            lblTokenStatus.ForeColor = Color.DarkBlue;

            var creds = SchwabCredentialsStore.Load();
            var (accessToken, refreshToken, expiresIn) = await _schwabAuth.ExchangeCodeAsync(
                creds.ApiKey, creds.ApiSecret, code, "https://127.0.0.1");

            var tokens = new SchwabTokens(
                accessToken,
                refreshToken,
                DateTime.UtcNow.AddSeconds(expiresIn - 30),
                DateTime.UtcNow.AddDays(7));
            SchwabTokenStore.Save(tokens);

            txtResponse.Text = string.Empty;
            lblTokenStatus.Text = "Token saved successfully";
            lblTokenStatus.ForeColor = Color.Green;
        }
        catch (Exception ex)
        {
            lblTokenStatus.Text = $"Error: {ex.Message}";
            lblTokenStatus.ForeColor = Color.Red;
        }
    }

    private void BtnSaveCredentials_Click(object? sender, EventArgs e)
    {
        var key = txtApiKey.Text.Trim();
        var secret = txtApiSecret.Text.Trim();

        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(secret))
        {
            MessageBox.Show("Please enter both API Key and API Secret.", "Missing Fields", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        SchwabCredentialsStore.Save(new SchwabCredentials(key, secret));
        txtApiKey.Clear();
        txtApiSecret.Clear();
        lblCredentialsSaved.Visible = true;
    }

    private void LoadAwsSettings()
    {
        var aws = AwsSettingsStore.Load();
        var hasCreds = !string.IsNullOrEmpty(aws.AccessKey);
        lblAwsSaved.Visible = hasCreds;
        txtAwsBucket.Text = aws.BucketName;
        txtAwsRegion.Text = aws.Region;
    }

    private void BtnSaveAwsSettings_Click(object? sender, EventArgs e)
    {
        var accessKey = txtAwsAccessKey.Text.Trim();
        var secretKey = txtAwsSecretKey.Text.Trim();
        var bucket    = txtAwsBucket.Text.Trim();
        var region    = txtAwsRegion.Text.Trim();

        if (string.IsNullOrEmpty(accessKey) || string.IsNullOrEmpty(secretKey))
        {
            MessageBox.Show("Please enter Access Key and Secret Key.", "Missing Fields", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        AwsSettingsStore.Save(new AwsSettings(accessKey, secretKey, bucket, region));
        txtAwsAccessKey.Clear();
        txtAwsSecretKey.Clear();
        lblAwsSaved.Visible = true;
    }

    private void BtnStartPolling_Click(object? sender, EventArgs e)
    {
        if (_isPolling)
        {
            StopPolling();
            return;
        }

        BeginPolling(showWarnings: true, isAutoCapture: false);
    }

    private void BeginPolling(bool showWarnings, bool isAutoCapture)
    {
        if (_selectedTicker == null)
        {
            if (showWarnings)
                MessageBox.Show("Please select a ticker first.", "No Ticker Selected", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var creds = SchwabCredentialsStore.Load();
        if (string.IsNullOrEmpty(creds.ApiKey) || string.IsNullOrEmpty(creds.ApiSecret))
        {
            if (showWarnings)
                MessageBox.Show("Schwab API credentials are not configured.", "Missing Credentials", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _isPolling = true;
        _autoCaptureSession = isAutoCapture;
        _throttledAfter11 = false;
        btnStartPolling.Text = "Stop Polling";
        btnStartPolling.BackColor = Color.DarkRed;

        // Open CSV loggers if enabled (one for current ExpDate, one for the next)
        if (chkSaveToCsv.Checked && _selectedTicker != null)
        {
            var today       = DateOnly.FromDateTime(DateTime.Today);
            var expDate     = ExpirationDateResolver.Resolve(_selectedTicker.ExpDate);
            var nextExpDate = ExpirationDateResolver.ResolveNext(_selectedTicker.ExpDate);

            _csvLogger = new CsvLogger();
            _csvLogger.Open(_selectedTicker.Symbol, today, expDate);

            if (!chkHideNextExpDate.Checked)
            {
                _csvLoggerNext = new CsvLogger();
                _csvLoggerNext.Open(_selectedTicker.Symbol, today, nextExpDate);
            }
        }

        // Primary ticker only: keep the access token alive proactively (checked/renewed every 30
        // min, from right now through the RTH close) instead of only refreshing reactively whenever
        // some REST/WS call happens to need it — BeginPolling itself waits for market open before
        // making any real request when clicked in premarket (see the else branch below), so without
        // this the token would just sit unrefreshed the whole premarket window, and a manual
        // "Fetch Quotes" click (or anything else) during that window could hit a stale one.
        if (IsPrimaryTickerInstance()) StartTokenKeepAlive();

        if (MarketHours.IsOpen)
        {
            StartPollingTimer();
        }
        else
        {
            // Wait until market opens
            var msUntilOpen = MarketHours.MillisecondsUntilOpen;
            _marketOpenTimer = new System.Windows.Forms.Timer { Interval = (int)Math.Min(msUntilOpen, int.MaxValue) };
            _marketOpenTimer.Tick += (s, e) =>
            {
                _marketOpenTimer.Stop();
                _marketOpenTimer.Dispose();
                _marketOpenTimer = null;
                if (_isPolling) StartPollingTimer();
            };
            _marketOpenTimer.Start();
        }

        // Immediate fetch, same as clicking "Fetch Quotes" — per explicit request, every instance
        // (not just the primary) should show current option quotes in the grid(s) right away
        // instead of waiting for the first polling-timer tick (or, outside market hours, doing
        // nothing until the market actually opens). Fire-and-forget: FetchAndUpdateQuotesAsync
        // already has its own error handling (no blocking MessageBox), safe to not await here.
        _lastPollingFetchTask = FetchAndUpdateQuotesAsync();
    }

    // The immediate fetch BeginPolling fires last — kept so the startup auto-arranque can await it
    // (grids populated) before switching to the Charts tab.
    private Task? _lastPollingFetchTask;

    // Proactively renews the Schwab access token every 30 minutes, starting immediately and
    // running through the RTH close (16:00 ET) regardless of whether polling itself is later
    // stopped/restarted — the point is to guarantee a fresh token is available all session,
    // including premarket, for anything that needs to query options (not just this instance's
    // own polling loop). Only ever started on the primary ticker instance (see BeginPolling); the
    // actual Schwab call inside GetAccessTokenAsync still only fires for real if this PC is also
    // the token authority (IsTokenAuthority) — same gate every other caller already respects.
    private void StartTokenKeepAlive()
    {
        if (_tokenKeepAliveTimer != null) return; // already running — BeginPolling can be called more than once today

        _ = RenewAccessTokenIfNeededAsync();

        // every 5 min, renewing ahead of time (see RenewAccessTokenIfNeededAsync): a token checked only every 30 min — its own
        // lifetime — expired between two checks, and once this instance stopped polling (11:00) nothing renewed it right away, so
        // the other instances found an expired one on disk for a few seconds every half hour.
        _tokenKeepAliveTimer = new System.Windows.Forms.Timer { Interval = 5 * 60 * 1000 };
        _tokenKeepAliveTimer.Tick += async (s, e) =>
        {
            if (MarketHours.NowEst.TimeOfDay >= new TimeSpan(16, 0, 0))
            {
                _tokenKeepAliveTimer?.Stop();
                _tokenKeepAliveTimer?.Dispose();
                _tokenKeepAliveTimer = null;
                return;
            }
            await RenewAccessTokenIfNeededAsync();
        };
        _tokenKeepAliveTimer.Start();
    }

    private static readonly string TokenKeepAliveLogPath = @"C:\OptionsData\EventLog\token_keepalive.log";
    private static readonly object TokenKeepAliveLogLock = new();

    // Diagnostic-only, per explicit request: logs WHICH branch of IsTokenAuthority() this instance
    // is relying on at each keep-alive tick (and whether it actually came back true), since the
    // symptom reported ("primary instance not renewing") has 3 different possible root causes —
    // _isWebSocketHub never won the hub race, HubHostSettingsStore empty/unset, or this instance
    // not being IsPrimaryTickerInstance() — and there was previously no way to tell which one it
    // was without attaching a debugger.
    private void LogTokenAuthorityState(bool isAuthority, DateTime? expiresAt)
    {
        try
        {
            var hubHost = HubHostSettingsStore.Load();
            var isPrimaryTicker = IsPrimaryTickerInstance();
            LogLine($"{DateTime.Now:HH:mm:ss} [Token] symbol={_selectedTicker?.Symbol} isAuthority={isAuthority} " +
                     $"isWebSocketHub={_isWebSocketHub} hubHost='{hubHost}' isPrimaryTicker={isPrimaryTicker} " +
                     $"currentExpiresAt={expiresAt:O}", isAuthority ? Color.DimGray : Color.Orange);

            Directory.CreateDirectory(Path.GetDirectoryName(TokenKeepAliveLogPath)!);
            lock (TokenKeepAliveLogLock)
            {
                File.AppendAllText(TokenKeepAliveLogPath,
                    $"[{DateTime.Now:O}] symbol={_selectedTicker?.Symbol} isAuthority={isAuthority} " +
                    $"isWebSocketHub={_isWebSocketHub} hubHost='{hubHost}' isPrimaryTicker={isPrimaryTicker} " +
                    $"currentExpiresAt={expiresAt:O}{Environment.NewLine}");
            }
        }
        catch
        {
            // Best-effort logging — never let a logging failure cascade.
        }
    }

    private static readonly TimeSpan TokenRenewAhead = TimeSpan.FromMinutes(5);

    private async Task RenewAccessTokenIfNeededAsync()
    {
        try
        {
            var creds  = SchwabCredentialsStore.Load();
            var tokens = SchwabTokenStore.Load();
            if (string.IsNullOrEmpty(creds.ApiKey) || string.IsNullOrEmpty(creds.ApiSecret)) return;

            // renewed while it still has up to 5 min left, so the token on disk is never expired for the other instances
            var expiresAt = tokens?.AccessTokenExpiresAt ?? DateTime.MinValue;
            if (!string.IsNullOrEmpty(tokens?.AccessToken) && expiresAt - DateTime.UtcNow > TokenRenewAhead) return; // plenty left: nothing to do

            var isAuthority = IsTokenAuthority();
            LogTokenAuthorityState(isAuthority, tokens?.AccessTokenExpiresAt);

            await _schwabAuth.GetAccessTokenAsync(
                creds.ApiKey, creds.ApiSecret,
                tokens?.AccessToken ?? string.Empty,
                isAuthority ? DateTime.MinValue : expiresAt, // the authority renews now; any other just reloads from disk
                tokens?.RefreshToken ?? string.Empty,
                OnSchwabTokenRenewed,
                isAuthority, ReloadTokenFromDisk);
        }
        catch (Exception ex)
        {
            LogLine($"{DateTime.Now:HH:mm:ss} [Token] Keep-alive renewal failed: {ex.Message}", Color.Orange);
        }
    }

    private void StartPollingTimer()
    {
        // Fetch immediately then every N seconds — per-symbol, configurable (default 6), see
        // GetPollingIntervalFor/SetPollingIntervalFor. The 11 AM throttle below still always drops
        // to a fixed 60s regardless of this base interval.
        _stopAt11Suppressed = MarketHours.IsPastStopTime; // started by hand after 11:00: it runs until the market closes
        _ = FetchAndUpdateQuotesAsync();

        var intervalSeconds = _selectedTicker != null ? GetPollingIntervalFor(_selectedTicker.Symbol) : 6;
        if (HasOpenChartsTrade()) intervalSeconds = Math.Min(intervalSeconds, ChartsTradePollSeconds);
        _chartsPollFast = HasOpenChartsTrade();
        _pollingTimer = new System.Windows.Forms.Timer { Interval = Math.Max(1, intervalSeconds) * 1000 };
        _pollingTimer.Tick += async (s, e) =>
        {
            if (!MarketHours.IsOpen)
            {
                StopPolling();
                return;
            }

            // After 11 AM, downshift from 6s to 1-minute polling (still saving to CSV) — or, with the Settings
            // checkbox "Stop polling at 11:00 AM" on and no open trade, stop it altogether. The 3:55 PM
            // auto-capture session is exempt so it keeps running at full cadence to close.
            if (UpdatePollingCadence(allowStop: true)) return;

            await FetchAndUpdateQuotesAsync();
        };
        _pollingTimer.Start();
        NotifyFastPoll();
    }

    private void StopPolling()
    {
        _stopAt11Suppressed = false;
        _isPolling = false;
        _autoCaptureSession = false;
        _pollingTimer?.Stop();
        _pollingTimer?.Dispose();
        _pollingTimer = null;
        NotifyFastPoll();
        _marketOpenTimer?.Stop();
        _marketOpenTimer?.Dispose();
        _marketOpenTimer = null;
        btnStartPolling.Text = "Start Polling";
        btnStartPolling.BackColor = Color.DarkGreen;

        _csvLogger?.Close();
        _csvLogger = null;
        _csvLoggerNext?.Close();
        _csvLoggerNext = null;
        ClearOfflineState(); // nothing is retrying any more
    }

    // Trims a polling cycle's full chain down to what's actually ever read back from the CSV: the
    // live grid never shows more than a handful of OTM strikes (Counts filter caps at 14) and no
    // ITM strikes except a trade's own forced one, IvHistorialWriter only needs the single ATM
    // strike (always the closest strike overall, so always included here), and the Simulator
    // replays through the same grid filter — none of them need the full StrikeCount*2 chain that
    // used to get written every cycle. Per side (Call/Put) independently: the 6 closest ITM strikes
    // + 6 closest OTM strikes to spot. Does NOT affect allQuotes/allQuotesNext themselves — those
    // still feed the grid and UpdateTradesPnL's full-chain PnL lookup, unchanged.
    private static List<OptionQuoteDto> TrimQuotesForCsv(List<OptionQuoteDto> quotes, string? symbol = null)
    {
        // $SPX only (per explicit request): the whole fetched chain (StrikeCount per side) is saved, so the Simulator can replay any strike of the In Range filter.
        if (string.Equals(symbol, "$SPX", StringComparison.OrdinalIgnoreCase)) return quotes;
        var result = new List<OptionQuoteDto>();
        foreach (var optionType in new[] { OptionType.Call, OptionType.Put })
        {
            var sideQuotes = quotes.Where(q => q.OptionType == optionType).ToList();
            result.AddRange(sideQuotes.Where(q => q.InTheMoney).OrderBy(q => Math.Abs(q.StrikePrice - q.SpotPrice)).Take(6));
            result.AddRange(sideQuotes.Where(q => !q.InTheMoney).OrderBy(q => Math.Abs(q.StrikePrice - q.SpotPrice)).Take(6));
        }
        return result;
    }

    // One chain request at a time: a polling tick that finds a request in flight (or a manual fetch under way)
    // is skipped, so two responses never write the CSV / grids at the same instant.
    private readonly SemaphoreSlim _fetchGate = new(1, 1);

    private async Task FetchAndUpdateQuotesAsync()
    {
        if (!await _fetchGate.WaitAsync(0)) { LogPollingEvent(_selectedTicker?.Symbol, "tick skipped: a request is still in flight"); return; }
        try { await FetchAndUpdateQuotesCoreAsync(); }
        finally { _fetchGate.Release(); }
    }

    // "Fetch Quotes" button of the Charts tab: one extra chain request right now (outside the polling cadence),
    // so a trade is entered with a fresher ask. Same path as a polling cycle — CSV row (own timestamp), grids,
    // PnL, Charts grid, polling-time label — but the polling timer is left alone and the grids are not cleared.
    // Returns false when it did nothing (no ticker/credentials, or a request was already in flight).
    internal async Task<bool> FetchQuotesNowAsync()
    {
        if (_selectedTicker == null) return false;
        var creds = SchwabCredentialsStore.Load();
        if (string.IsNullOrEmpty(creds.ApiKey) || string.IsNullOrEmpty(creds.ApiSecret)) return false;
        if (!await _fetchGate.WaitAsync(0)) return false;
        try { await FetchAndUpdateQuotesCoreAsync(); return true; }
        finally { _fetchGate.Release(); }
    }

    // The spot reached a P-Line: every open Demo / Simulation trade of this symbol closes right there (Real ones never), whatever its target — the
    // first event wins, target or P-Line. A fresh chain request first (or waiting for the one in flight) so the exit Bids are current; the white
    // close mark takes the spot of the instant of the cross (spotAtCross), not the one after the request.
    internal async Task ClosePLineTradesAsync(string symbol, decimal pLine, decimal? spotAtCross)
    {
        if (_selectedTicker == null || _selectedTicker.Symbol != symbol) return;
        bool IsOpenPaperTrade(DataGridViewRow r) =>
            string.IsNullOrEmpty(r.Cells["colTradeExitTime"].Value?.ToString()) && r.Tag is TradeRowTag &&
            (string.Equals(r.Cells["colTradeDemoReal"].Value?.ToString(), "Demo", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(r.Cells["colTradeDemoReal"].Value?.ToString(), "Simulation", StringComparison.OrdinalIgnoreCase));
        if (!dgvTrades.Rows.Cast<DataGridViewRow>().Any(IsOpenPaperTrade)) return;

        try { await EnsureFreshQuotesAsync(); } catch { /* the last Bids stay */ }
        LogLine($"{DateTime.Now:HH:mm:ss} [P-Line] {symbol}: precio cruzó {pLine:F2} — se cierran los trades demo / simulación abiertos", Color.Orange);

        var groupsDone = new HashSet<int>();
        foreach (var row in dgvTrades.Rows.Cast<DataGridViewRow>().Where(IsOpenPaperTrade).ToList())
        {
            if (!string.IsNullOrEmpty(row.Cells["colTradeExitTime"].Value?.ToString())) continue; // closed meanwhile (e.g. by its target during the request)
            decimal? bid = decimal.TryParse(row.Cells["colTradeCBid"].Value?.ToString(), out var b) ? b : null;
            if (row.Tag is TradeRowTag { ReinforcementGroupId: { } groupId })
            {
                if (!groupsDone.Add(groupId)) continue;
                var groupRows = dgvTrades.Rows.Cast<DataGridViewRow>()
                    .Where(r => r.Tag is TradeRowTag t && t.ReinforcementGroupId == groupId && string.IsNullOrEmpty(r.Cells["colTradeExitTime"].Value?.ToString()))
                    .ToList();
                foreach (var groupRow in groupRows) await CloseTradeRowAsync(groupRow, "PLINE", bid, spotAtCross);
            }
            else await CloseTradeRowAsync(row, "PLINE", bid, spotAtCross);
        }
    }

    // Before a demo / simulated trade (or a practice) is opened from the Charts tab: make sure the grids hold a chain that is as fresh as
    // possible. Nothing in flight -> one request right now. A request ALREADY in flight (polling or manual) -> no new one: wait for that one to
    // finish, its answer refreshes the grids. Returns true when fresh data arrived; false when it could not (no ticker / credentials, or the
    // wait ran out) — the caller then goes on with the last data it has.
    internal async Task<bool> EnsureFreshQuotesAsync(int maxWaitMs = 4000)
    {
        if (_selectedTicker == null) return false;
        var creds = SchwabCredentialsStore.Load();
        if (string.IsNullOrEmpty(creds.ApiKey) || string.IsNullOrEmpty(creds.ApiSecret)) return false;
        if (await _fetchGate.WaitAsync(0))
        {
            try { await FetchAndUpdateQuotesCoreAsync(); return true; }
            catch { return false; }
            finally { _fetchGate.Release(); }
        }
        if (!await _fetchGate.WaitAsync(maxWaitMs)) return false;
        _fetchGate.Release(); // the one in flight has finished: its answer is already in the grids
        return true;
    }

    // Duration of every chain request, for the question "how long does a fetch to Schwab take": one line per request.
    private static void LogFetchDuration(string symbol, long ms)
    {
        try
        {
            Directory.CreateDirectory(@"C:\OptionsData\Logs");
            File.AppendAllText(@"C:\OptionsData\Logs\fetch_times.log", $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff},{symbol},{ms}{Environment.NewLine}");
        }
        catch { /* best effort */ }
    }

    // Persistent trace of everything that pauses / skips / stops the polling (429, token waits, skipped ticks, errors), so a gap in the grid can be explained afterwards.
    private static void LogPollingEvent(string? symbol, string text)
    {
        try
        {
            Directory.CreateDirectory(@"C:\OptionsData\Logs");
            File.AppendAllText(@"C:\OptionsData\Logs\polling_events.log", $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff},{symbol},{text}{Environment.NewLine}");
        }
        catch { /* best effort */ }
    }

    // ----- Internet connection lost -----
    // A network failure no longer stops the polling: it retries every OfflineRetrySeconds until a request goes through, the time label
    // turns into a red "SIN CONEXIÓN desde hh:mm:ss" (no sound) and polling_events.log keeps when it fell, when it came back and for how long.
    private const int ChainTimeoutSeconds = 15;  // a hung request is given up after this (HttpClient alone waits 100 s)
    private const int OfflineRetrySeconds = 5;
    private DateTime? _offlineSince;
    private int _offlineFailures;
    private Color _lblColorBeforeOffline;

    // Transport failures, timeouts and server errors (5xx / 408): worth retrying. Anything else (bad credentials, a bug) is not.
    private static bool IsConnectionError(Exception ex)
    {
        for (Exception? e = ex; e != null; e = e.InnerException)
        {
            if (e is TimeoutException || e is TaskCanceledException || e is System.Net.Sockets.SocketException) return true;
            if (e is HttpRequestException http)
                return http.StatusCode is null || (int)http.StatusCode >= 500 || http.StatusCode == System.Net.HttpStatusCode.RequestTimeout;
        }
        return false;
    }

    private void OnConnectionFailed(Exception ex, DateTime requestStarted)
    {
        _offlineFailures++;
        if (_liveFeedReadyTask is { IsFaulted: true }) _liveFeedReadyTask = null; // first connection of the day made while offline: try it again
        if (_offlineSince == null)
        {
            _offlineSince = requestStarted;
            _lblColorBeforeOffline = lblLastUpdate.ForeColor;
            LogPollingEvent(_selectedTicker?.Symbol, $"SIN CONEXION desde {requestStarted:HH:mm:ss}: {ex.GetType().Name}: {ex.Message}");
            LogLine($"{DateTime.Now:HH:mm:ss} [Red] SIN CONEXIÓN desde {requestStarted:HH:mm:ss}. Se reintenta cada {OfflineRetrySeconds} s ({ex.Message})", Color.Red);
        }
        if (!_autoCaptureSession) SetPollTimerSeconds(OfflineRetrySeconds);
        ShowOfflineState();
    }

    private void OnConnectionOk()
    {
        if (_offlineSince is not { } since) return;
        var lasted = DateTime.Now - since;
        var text = $"conexión recuperada: sin conexión desde {since:HH:mm:ss}, duración {(int)lasted.TotalMinutes:00}:{lasted.Seconds:00} ({_offlineFailures} intentos fallidos)";
        LogPollingEvent(_selectedTicker?.Symbol, text);
        LogLine($"{DateTime.Now:HH:mm:ss} [Red] {char.ToUpper(text[0])}{text[1..]}", Color.LimeGreen);
        ClearOfflineState();
        _throttledAfter11 = false; // let the cadence be decided again (after 11 AM with no trade it goes back to 1/min)
        UpdatePollingCadence();
    }

    private void ClearOfflineState()
    {
        if (_offlineSince == null) return;
        _offlineSince = null;
        _offlineFailures = 0;
        lblLastUpdate.ForeColor = _lblColorBeforeOffline;
        lblLastUpdate.Text = DateTime.Now.ToString("hh:mm:ss tt");
        if (_lblChartsPollingTime is { } label)
        {
            label.BackColor = Color.Transparent;
            label.ForeColor = Color.DarkGoldenrod;
            label.Padding = new Padding(14, 2, 0, 0);
            label.Text = lblLastUpdate.Text;
        }
    }

    private void ShowOfflineState()
    {
        if (_offlineSince is not { } since) return;
        lblLastUpdate.ForeColor = Color.Red;
        lblLastUpdate.Text = $"SIN CONEXIÓN desde {since:HH:mm:ss}";
        if (_lblChartsPollingTime is { } label)
        {
            label.BackColor = Color.Red;
            label.ForeColor = Color.White;
            label.Padding = new Padding(4, 0, 0, 0);
            label.Text = $"SIN CONEXIÓN\ndesde {since:HH:mm:ss}";
        }
    }

    private async Task FetchAndUpdateQuotesCoreAsync()
    {
        if (_selectedTicker == null) return;

        var expDate = ExpirationDateResolver.Resolve(_selectedTicker.ExpDate);
        lblExpDate.Text = $"ExpDate: {expDate:yyyy-MM-dd}";
        var requestStarted = DateTime.Now;
        if (_offlineSince == null) // while offline the label keeps saying so until a request goes through
        {
            lblLastUpdate.Text = requestStarted.ToString("hh:mm:ss tt");
            if (_lblChartsPollingTime != null) _lblChartsPollingTime.Text = lblLastUpdate.Text;
        }

        try
        {
            // Settles the hub-vs-client election (_isWebSocketHub) BEFORE creating the market-data
            // service below — without this, a user who goes straight to Fetch/Start Polling
            // without ever opening a Live Chart first never sets _isWebSocketHub, so
            // IsTokenAuthority() comes back false and an expired token can never renew itself
            // ("El hub no ha renovado el access token todavía..."). Cheap after the first call —
            // EnsureLiveFeedReadyAsync memoizes its own task.
            await EnsureLiveFeedReadyAsync();

            var service = CreateMarketDataService(chkSaveDumps.Checked);

            var nextExpDate = ExpirationDateResolver.ResolveNext(_selectedTicker.ExpDate);
            lblExpDateNext.Text = $"ExpDate: {nextExpDate:yyyy-MM-dd}";

            // Single call covering today → nextExpDate, so both grids share one underlying (spot) snapshot.
            var fromDate  = DateOnly.FromDateTime(MarketHours.NowEst);
            var strikeCount = GetStrikeCountFor(_selectedTicker.Symbol);
            var fetchWatch = System.Diagnostics.Stopwatch.StartNew();
            var fullChain = (await service.GetOptionsChainAsync(_selectedTicker.Symbol, fromDate, nextExpDate, strikeCount)
                .WaitAsync(TimeSpan.FromSeconds(ChainTimeoutSeconds))).ToList();
            OnConnectionOk();
            LogFetchDuration(_selectedTicker.Symbol, fetchWatch.ElapsedMilliseconds);
            _hubTokenWaitCycles = 0; // got data — any earlier wait for the hub's token is over
            // The time shown is the one of this response (the label was first set when the request left).
            lblLastUpdate.Text = DateTime.Now.ToString("hh:mm:ss tt");
            ObserveChainFreshness(fullChain);

            var allQuotes     = fullChain.Where(q => q.ExpirationDate == expDate).ToList();
            var allQuotesNext = fullChain.Where(q => q.ExpirationDate == nextExpDate).ToList();

            _lastAllQuotes = allQuotes;
            _lastSpotPrice = fullChain.FirstOrDefault()?.SpotPrice ?? _lastSpotPrice;

            // While LEVEL_ONE_EQUITIES stays disabled (see SchwabStreamerClient), feed this
            // polling cycle's spot price into the live chart's forming candle instead, if one
            // happens to be open for this symbol — every ~6s instead of waiting a full minute for
            // the next CHART_EQUITY bar.
            if (_lastSpotPrice > 0 && _liveChartForms.TryGetValue(_selectedTicker.Symbol, out var chartForOwnTicker) && !chartForOwnTicker.IsDisposed)
                chartForOwnTicker.FeedPollingPrice(_lastSpotPrice, DateTime.UtcNow);

            // Primary chain (current ExpDate)
            if (chkSaveToCsv.Checked)
            {
                _csvLogger?.AppendRows(TrimQuotesForCsv(allQuotes, _selectedTicker.Symbol));
                // Try right away (not just on the 5-min scheduler tick) so the IVR/IVP opening
                // snapshot is captured on the very poll where the 9:30-9:35 window fills in.
                TryAppendIvHistorialSnapshot();
            }

            (_lastOtmCalls, _lastOtmPuts) = PopulateQuotesGrid(dgvQuotes, allQuotes, _selectedTicker, applyCountsFilter: true,
                selectedCounts: _selectedCounts, callOnly: chkCallFilter.Checked && !chkPutFilter.Checked, putOnly: chkPutFilter.Checked && !chkCallFilter.Checked,
                forcedStrikes: _forcedStrikes);

            // Update PnL for open trades against the FULL chain (not the range-filtered grid), so a
            // trade's current bid keeps updating even after its strike leaves the display range.
            // Keyed by (type, strike, EXPIRATION) — not just (type, strike) — and built from BOTH
            // the current and next chain (allQuotes/allQuotesNext, same fullChain fetch, both
            // already resolved above). Tickers with dense/overlapping expirations (e.g. SPX's daily
            // 0DTE strikes) reuse the same strike across adjacent expirations with very different
            // premiums — the old (type, strike)-only key silently matched whichever expiration
            // happened to be in allQuotes, not the trade's OWN one, showing a bid that "difiere
            // totalmente" from the real current bid. Confirmed live (SPX, laptop).
            var callMapForTrades = allQuotes.Concat(allQuotesNext)
                .Where(q => q.OptionType == OptionsTrader.Domain.Enums.OptionType.Call)
                .GroupBy(q => (q.StrikePrice, q.ExpirationDate))
                .ToDictionary(g => ("CALL", g.Key.StrikePrice, g.Key.ExpirationDate), g => g.First());
            var putMapForTrades = allQuotes.Concat(allQuotesNext)
                .Where(q => q.OptionType == OptionsTrader.Domain.Enums.OptionType.Put)
                .GroupBy(q => (q.StrikePrice, q.ExpirationDate))
                .ToDictionary(g => ("PUT", g.Key.StrikePrice, g.Key.ExpirationDate), g => g.First());
            UpdateTradesPnL(callMapForTrades, putMapForTrades);
            OnTradesUpdatedEvent?.Invoke(_selectedTicker.Symbol);

            // Next chain (next ExpDate, e.g. tomorrow for daily) — skipped entirely while
            // "Hide Next ExpDate" is checked (no grid refresh, no CSV write).
            if (!chkHideNextExpDate.Checked)
            {
                if (chkSaveToCsv.Checked)
                    _csvLoggerNext?.AppendRows(TrimQuotesForCsv(allQuotesNext, _selectedTicker.Symbol));

                _lastAllQuotesNext = allQuotesNext;
                // Same filter as "Hoy" (applyCountsFilter/selectedCounts/Call-Put toggle) — per
                // explicit request; this used to fall through to the default (range-filtered by
                // Ask) instead, so "Próxima" showed a different set of strikes than "Hoy" for no
                // reason other than this call not passing the same params.
                (_lastOtmCallsNext, _lastOtmPutsNext) = PopulateQuotesGrid(dgvQuotesNext, allQuotesNext, _selectedTicker, applyCountsFilter: true,
                    selectedCounts: _selectedCounts, callOnly: chkCallFilter.Checked && !chkPutFilter.Checked, putOnly: chkPutFilter.Checked && !chkCallFilter.Checked);
            }

            // Live options grid mirrored on the Live Chart window (MultiChartForm) AND the Charts
            // tab (TwoPanelChartsControl) — fires every poll cycle so those grids stay in sync with
            // this one without polling on their own. Fired LAST (moved 2026-08-21 from right after
            // _lastAllQuotes/_lastSpotPrice above) so that by the time a handler reads
            // GetQuoteSnapshot/GetQuoteSnapshotNext, the "next" chain fields are already this same
            // cycle's fresh values instead of the previous cycle's — otherwise the "Próxima" tab
            // was always exactly one poll behind.
            //
            RaiseQuotesUpdated(_selectedTicker.Symbol);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
        {
            _pollingTimer?.Stop();
            LogPollingEvent(_selectedTicker?.Symbol, "429 TooManyRequests: polling paused 10s");
            lblLastUpdate.Text = "Rate limited — resuming in 10s...";
            await Task.Delay(10000); // short pause (was 60 s): a new 429 just pauses again
            if (_isPolling) _pollingTimer?.Start();
            LogPollingEvent(_selectedTicker?.Symbol, "polling resumed after 429");
        }
        catch (HubTokenNotRenewedException ex)
        {
            // The hub hasn't written a renewed token yet (it renews on its own schedule — a gap of a
            // minute or two happened live and used to kill the polling of every non-hub instance for
            // the rest of the day). Keep polling: pause the timer, show it, and try again shortly.
            // Gives up (the old behaviour: stop + log) only after ~15 minutes of continuous waiting.
            _hubTokenWaitCycles++;
            LogPollingEvent(_selectedTicker?.Symbol, $"waiting for the hub's token (cycle {_hubTokenWaitCycles})");
            if (_hubTokenWaitCycles == 1) LogPollingException(ex, stopped: false);
            if (_hubTokenWaitCycles > MaxHubTokenWaitCycles)
            {
                StopPolling();
                LogPollingException(ex);
                return;
            }
            _pollingTimer?.Stop();
            lblLastUpdate.Text = "Esperando el token del hub...";
            await Task.Delay(5000);
            if (_isPolling) _pollingTimer?.Start();
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            OnConnectionFailed(ex, requestStarted);
        }
        catch (Exception ex)
        {
            LogPollingEvent(_selectedTicker?.Symbol, $"polling STOPPED by error: {ex.GetType().Name}: {ex.Message}");
            StopPolling();
            // No popup, per explicit request — this used to block with a MessageBox, which just
            // sat there unattended if nobody was looking at the screen. Logged to disk instead
            // (with _isWebSocketHub/_isPolling state) so the exact time and surrounding state can
            // be compared against the WebSocket's own disconnect/reconnect logging afterward, to
            // see whether these two are actually correlated or just coincidental.
            LogPollingException(ex);
        }
    }

    // Consecutive polling cycles that ended waiting for the hub's token (each ~15 s: the 10 s wait in
    // GetAccessTokenAsync + the 5 s pause above); 60 of them is ~15 minutes.
    private int _hubTokenWaitCycles;
    private const int MaxHubTokenWaitCycles = 60;

    // ---- Frozen option chain (Schwab keeps serving stale quotes while the underlying moves) ----
    // See OptionChainFreshnessMonitor for how it is detected. While the alarm is on: red marker in the polling-time
    // labels, no new trades (IsRowTradeBlocked), no target auto-close, the raw response saved as evidence, a
    // Telegram note (first alarm of the day per ticker) and — from the token authority — a forced access-token
    // renewal every 5 minutes, to find out whether a fresh token brings live quotes back.
    internal static bool ChainStale { get; private set; }
    private readonly OptionChainFreshnessMonitor _chainFreshness = new();
    private DateTime _lastStaleRawSaveUtc = DateTime.MinValue;
    private DateTime _lastForcedRenewUtc = DateTime.MinValue;
    private (DateOnly Day, int Files) _staleRawFiles;
    private DateOnly _staleTelegramDay;
    private Color? _lastUpdateNormalColor;

    private void ObserveChainFreshness(List<OptionQuoteDto> chain)
    {
        var change = _chainFreshness.Observe(chain, MarketHours.NowEst);
        ChainStale = _chainFreshness.IsStale;
        var symbol = _selectedTicker?.Symbol ?? "UNK";

        if (change == OptionChainFreshnessMonitor.Change.Raised)
        {
            LogLine($"{DateTime.Now:HH:mm:ss} [Stale] CADENA DE OPCIONES CONGELADA ({symbol}): {_chainFreshness.Reason}. Trades nuevos y cierre por target en pausa.", Color.Red);
            NotifyStaleChainOnTelegram(symbol);
        }
        else if (change == OptionChainFreshnessMonitor.Change.Cleared)
        {
            LogLine($"{DateTime.Now:HH:mm:ss} [Stale] La cadena de opciones volvió a actualizarse ({symbol}). Trades y cierre por target reanudados.", Color.LimeGreen);
        }

        if (ChainStale)
        {
            SaveStaleChainEvidence(symbol);
            _ = ForceTokenRenewalAsync();
        }
        ApplyChainStaleVisual();
    }

    private void ApplyChainStaleVisual()
    {
        _lastUpdateNormalColor ??= lblLastUpdate.ForeColor;
        if (ChainStale)
        {
            lblLastUpdate.ForeColor = Color.Red;
            lblLastUpdate.Text += "  ⚠ CADENA CONGELADA";
        }
        else
        {
            lblLastUpdate.ForeColor = _lastUpdateNormalColor.Value;
        }
        if (_lblChartsPollingTime != null)
        {
            _lblChartsPollingTime.ForeColor = ChainStale ? Color.Red : Color.DarkGoldenrod;
            _lblChartsPollingTime.Text = lblLastUpdate.Text;
        }
    }

    // The raw JSON of the frozen response, at most one a minute and 30 per ticker per day.
    private void SaveStaleChainEvidence(string symbol)
    {
        try
        {
            if ((DateTime.UtcNow - _lastStaleRawSaveUtc) < TimeSpan.FromMinutes(1)) return;
            var day = DateOnly.FromDateTime(DateTime.Now);
            if (_staleRawFiles.Day != day) _staleRawFiles = (day, 0);
            if (_staleRawFiles.Files >= 30) return;

            var json = SchwabMarketDataService.GetLastRawResponse(symbol);
            if (string.IsNullOrEmpty(json)) return;

            var folder = @"C:\OptionsData\EventLog\stale_chain";
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, $"{symbol}_{DateTime.Now:yyyyMMdd_HHmmss}.json"), json);
            _lastStaleRawSaveUtc = DateTime.UtcNow;
            _staleRawFiles = (day, _staleRawFiles.Files + 1);
        }
        catch { /* evidence is best-effort */ }
    }

    private void NotifyStaleChainOnTelegram(string symbol)
    {
        try
        {
            var day = DateOnly.FromDateTime(DateTime.Now);
            if (_staleTelegramDay == day || !IsTelegramEnabledFor(symbol)) return;
            _staleTelegramDay = day;
            var (botToken, chatId) = TelegramSettingsStore.Load();
            if (string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(chatId)) return;
            var text = $"{symbol}: la cadena de opciones de Schwab está congelada ({_chainFreshness.Reason}). " +
                       $"Los trades nuevos y el cierre por target están en pausa hasta que se recupere.";
            _ = Task.Run(async () =>
            {
                var (ok, _, messageId) = await TelegramNotifier.SendAsync(botToken, chatId, text, symbol);
                if (ok && messageId.HasValue)
                    TelegramPushStore.Append(new TelegramPush(messageId.Value, chatId, symbol, "ChainStale", DateTime.Now));
            });
        }
        catch { /* a failed note must not matter */ }
    }

    // Experiment: does a brand-new access token make Schwab serve live quotes again? Only the token authority
    // (the hub) may renew; at most once every 5 minutes while the alarm lasts.
    private async Task ForceTokenRenewalAsync()
    {
        if (!IsTokenAuthority() || (DateTime.UtcNow - _lastForcedRenewUtc) < TimeSpan.FromMinutes(5)) return;
        _lastForcedRenewUtc = DateTime.UtcNow;
        try
        {
            var creds = SchwabCredentialsStore.Load();
            var tokens = SchwabTokenStore.Load();
            if (string.IsNullOrEmpty(creds.ApiKey) || string.IsNullOrEmpty(creds.ApiSecret)) return;
            await _schwabAuth.GetAccessTokenAsync(
                creds.ApiKey, creds.ApiSecret,
                tokens?.AccessToken ?? string.Empty, DateTime.MinValue, // MinValue = "expired": forces the refresh
                tokens?.RefreshToken ?? string.Empty,
                OnSchwabTokenRenewed, allowRefresh: true, ReloadTokenFromDisk);
            LogLine($"{DateTime.Now:HH:mm:ss} [Stale] Access token renovado a la fuerza (cadena congelada). Si la cadena se recupera ahora, el token era el motivo.", Color.Orange);
        }
        catch (Exception ex)
        {
            LogLine($"{DateTime.Now:HH:mm:ss} [Stale] No se pudo renovar el token a la fuerza: {ex.Message}", Color.Orange);
        }
    }

    private static readonly string PollingExceptionLogPath = @"C:\OptionsData\EventLog\polling_exceptions.log";
    private static readonly object PollingExceptionLogLock = new();

    private void LogPollingException(Exception ex, bool stopped = true)
    {
        try
        {
            LogLine(stopped
                ? $"{DateTime.Now:HH:mm:ss} [Polling] Stopped due to error: {ex.Message}"
                : $"{DateTime.Now:HH:mm:ss} [Polling] Waiting for the hub's token (will keep retrying): {ex.Message}",
                stopped ? Color.Red : Color.Orange);
            Directory.CreateDirectory(Path.GetDirectoryName(PollingExceptionLogPath)!);
            lock (PollingExceptionLogLock)
            {
                File.AppendAllText(PollingExceptionLogPath,
                    $"[{DateTime.Now:O}] symbol={_selectedTicker?.Symbol} isWebSocketHub={_isWebSocketHub} isPolling={_isPolling}{Environment.NewLine}{ex}{Environment.NewLine}{new string('-', 80)}{Environment.NewLine}");
            }
        }
        catch
        {
            // Best-effort logging — never let a logging failure cascade.
        }
    }

    private void DgvQuotes_CellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.RowIndex < 0) return;
        var row = dgvQuotes.Rows[e.RowIndex];

        // StrikePrice coloring is handled in DgvQuotes_CellPainting

        var callSprdCol = dgvQuotes.Columns["colCallSprd"].Index;
        var putSprdCol  = dgvQuotes.Columns["colPutSprd"].Index;
        var callBidCol  = dgvQuotes.Columns["colCallBid"].Index;
        var putBidCol   = dgvQuotes.Columns["colPutBid"].Index;
        var callAskCol  = dgvQuotes.Columns["colCallAsk"].Index;
        var putAskCol   = dgvQuotes.Columns["colPutAsk"].Index;

        // Sprd columns: bold + red
        if (e.ColumnIndex == callSprdCol || e.ColumnIndex == putSprdCol)
        {
            e.CellStyle.ForeColor = Color.Red;
            e.CellStyle.Font = new Font(dgvQuotes.Font, FontStyle.Bold);
            // Value above 5 (a real spread above $0.05, see FormatSprd) → light-red background too.
            if (decimal.TryParse(e.Value?.ToString(), out var sprdValue) && sprdValue > 5m)
                e.CellStyle.BackColor = Color.FromArgb(255, 200, 200);
        }

        // Ask columns: bold + dark green
        if (e.ColumnIndex == callAskCol || e.ColumnIndex == putAskCol)
        {
            e.CellStyle.ForeColor = Color.DarkGreen;
            e.CellStyle.Font = new Font(dgvQuotes.Font, FontStyle.Bold);
        }

        // Call Sprd <= 2 → Call Bid background green
        if (e.ColumnIndex == callBidCol)
        {
            if (decimal.TryParse(row.Cells["colCallSprd"].Value?.ToString(), out var callSprd) && callSprd <= 2)
                e.CellStyle.BackColor = Color.LightGreen;
            else
                e.CellStyle.BackColor = dgvQuotes.DefaultCellStyle.BackColor;
        }

        // Put Sprd <= 2 → Put Bid background green
        if (e.ColumnIndex == putBidCol)
        {
            if (decimal.TryParse(row.Cells["colPutSprd"].Value?.ToString(), out var putSprd) && putSprd <= 2)
                e.CellStyle.BackColor = Color.LightGreen;
            else
                e.CellStyle.BackColor = dgvQuotes.DefaultCellStyle.BackColor;
        }

        // Range: Strike button active (clickable — same gate as DgvQuotes_CellPainting) AND this
        // row's Ask actually falls within the ticker's Low-High → same green as Bid above. Matters
        // most under the "Counts" filter (PopulateQuotesGrid), which can show strikes whose Ask
        // falls outside the range — "In Range" mode makes this condition trivially true for
        // almost every visible row, since it already filters by Ask range.
        var rangeCol = dgvQuotes.Columns["colRange"].Index;
        if (e.ColumnIndex == rangeCol)
        {
            var active   = !IsRowTradeBlocked(row, "colCallBid", "colPutBid");
            var askCol   = row.Tag?.ToString() == "PUT" ? "colPutAsk" : "colCallAsk";
            var inRange  = active
                && TryParseRange(row.Cells["colRange"].Value?.ToString(), out var low, out var high)
                && decimal.TryParse(row.Cells[askCol].Value?.ToString(), out var ask)
                && ask >= low && ask <= high;

            e.CellStyle.BackColor = inRange ? Color.LightGreen : dgvQuotes.DefaultCellStyle.BackColor;
        }
    }

    // Parses the "Low - High" text PopulateQuotesGrid writes into colRange (e.g. "0.30 - 0.45").
    // internal (not private) so SimulatorForm's DgvChain_CellFormatting can reuse it for the same
    // Range-column green-fill rule, instead of duplicating this parsing.
    internal static bool TryParseRange(string? rangeText, out decimal low, out decimal high)
    {
        low = high = 0;
        var parts = rangeText?.Split(" - ", StringSplitOptions.TrimEntries);
        return parts?.Length == 2 && decimal.TryParse(parts[0], out low) && decimal.TryParse(parts[1], out high);
    }

    // Filters the chain to OTM strikes within the ticker's Ask range and (re)builds the given grid.
    // Used by TimeframeViewerForm's "8 OTM strikes on rebote" feature — returns the N nearest OTM
    // strikes (Strike, Ask) for the CURRENT chain fetch, closest-to-spot first. Independent of
    // whatever Counts/Range/Call-Put filter the main dgvQuotes grid happens to be showing right
    // now (those are display settings, not what "nearest OTM" means) — ranks _lastAllQuotes fresh
    // each call, same ranking rule PopulateQuotesGrid uses internally ("Level lookup").
    // Returns null if `symbol` isn't this instance's own ticker — this app runs one instance per
    // ticker, so any OTHER symbol simply has no options-chain data loaded here at all.
    public List<(decimal Strike, decimal Ask)>? GetNearestOtmStrikes(string symbol, bool calls, int count = 5)
    {
        if (_selectedTicker == null || _selectedTicker.Symbol != symbol || _lastAllQuotes.Count == 0)
            return null;

        var optionType = calls ? OptionsTrader.Domain.Enums.OptionType.Call : OptionsTrader.Domain.Enums.OptionType.Put;
        var ordered = calls
            ? _lastAllQuotes.Where(q => q.OptionType == optionType && !q.InTheMoney).OrderBy(q => q.StrikePrice)   // ascending = closest first
            : _lastAllQuotes.Where(q => q.OptionType == optionType && !q.InTheMoney).OrderByDescending(q => q.StrikePrice); // descending = closest first

        return ordered.Take(count).Select(q => (q.StrikePrice, q.Ask)).ToList();
    }

    // Used by TimeframeViewerForm's second push (once the SpotPrice cross confirms) — current Bid
    // for the SAME strikes picked at rebote time (not a fresh "nearest OTM" re-selection, since
    // price has moved by definition). Same one-instance-per-ticker restriction as above.
    public List<(decimal Strike, decimal Bid)>? GetBidForStrikes(string symbol, bool calls, IEnumerable<decimal> strikes)
    {
        if (_selectedTicker == null || _selectedTicker.Symbol != symbol || _lastAllQuotes.Count == 0)
            return null;

        var optionType = calls ? OptionsTrader.Domain.Enums.OptionType.Call : OptionsTrader.Domain.Enums.OptionType.Put;
        var byStrike = _lastAllQuotes
            .Where(q => q.OptionType == optionType)
            .GroupBy(q => q.StrikePrice)
            .ToDictionary(g => g.Key, g => g.First().Bid);

        return strikes
            .Select(s => (Strike: s, Bid: byStrike.TryGetValue(s, out var bid) ? bid : 0m))
            .ToList();
    }

    // Used by TimeframeViewerForm's "strike, spot" reply flow — current Bid/Ask for ONE specific
    // strike (may not be one of the 5 auto-picked OTM strikes). Same one-instance-per-ticker
    // restriction as above.
    public (decimal Bid, decimal Ask)? GetQuoteForStrike(string symbol, bool calls, decimal strike)
    {
        if (_selectedTicker == null || _selectedTicker.Symbol != symbol || _lastAllQuotes.Count == 0)
            return null;

        var optionType = calls ? OptionsTrader.Domain.Enums.OptionType.Call : OptionsTrader.Domain.Enums.OptionType.Put;
        var quote = _lastAllQuotes.FirstOrDefault(q => q.OptionType == optionType && q.StrikePrice == strike);
        return quote == null ? null : (quote.Bid, quote.Ask);
    }

    // Fires (symbol) every poll cycle right after _lastAllQuotes is refreshed — MultiChartForm's
    // live options grid subscribes to this instead of polling on its own.
    public event Action<string>? OnQuotesUpdatedEvent;

    // Used by MultiChartForm's live options grid — the SAME already-filtered Call/Put lists
    // dgvQuotes itself is currently showing (whatever Counts/Range/Call-Put filter is selected),
    // so the two grids always show identical strikes/values, never a separately-derived filter.
    // Same one-instance-per-ticker restriction as the methods above.
    internal (List<OptionQuoteDto> AllQuotes, List<OptionQuoteDto> OtmCalls, List<OptionQuoteDto> OtmPuts, TickerEntry Ticker)? GetQuoteSnapshot(string symbol)
    {
        if (_selectedTicker == null || _selectedTicker.Symbol != symbol) return null;
        return (_lastAllQuotes, _lastOtmCalls, _lastOtmPuts, _selectedTicker);
    }

    // Same as GetQuoteSnapshot but for the NEXT-expiration chain — only meaningful while
    // IsNextExpDateVisible is true (chkHideNextExpDate unchecked); the fields are simply stale/
    // empty otherwise since the poll loop skips refreshing them (see PollAsync).
    internal (List<OptionQuoteDto> AllQuotes, List<OptionQuoteDto> OtmCalls, List<OptionQuoteDto> OtmPuts, TickerEntry Ticker)? GetQuoteSnapshotNext(string symbol)
    {
        if (_selectedTicker == null || _selectedTicker.Symbol != symbol) return null;
        return (_lastAllQuotesNext, _lastOtmCallsNext, _lastOtmPutsNext, _selectedTicker);
    }

    // Whether Form1 itself currently shows the "next" expiration chain grid — MultiChartForm only
    // renders its second tab when this is true, per explicit request.
    internal bool IsNextExpDateVisible => !chkHideNextExpDate.Checked;

    // Forwards a Strike-button click from MultiChartForm's mirrored options grid into the EXACT
    // same handler a click on Form1's own dgvQuotes Strike button would run (DgvQuotes_CellClick —
    // blocked-row check, then whichever radio mode is currently selected: No Trade / No
    // Trade-Target / Trade / Trade-Target). Finds the matching row by (type, strike text) since
    // MultiChartForm doesn't have its own row indices into this grid. Same one-instance-per-ticker
    // restriction as the methods above.
    // sendToApi mirrors MultiChartForm's "AWS" checkbox — DgvQuotes_CellClick has no way to take
    // an extra parameter (it's a fixed-signature event handler, also wired to real user clicks),
    // so it's handed off through this field instead. Safe because DgvQuotes_CellClick reads (and
    // resets) it as the very FIRST statement in its body, before any await could let another click
    // interleave — see DgvQuotes_CellClick.
    private bool _pendingTradeSendToApi = true;

    // Set by TriggerQuoteStrikeClick right before replaying DgvQuotes_CellClick, read-and-reset as
    // the first thing that handler does (same pattern as _pendingTradeSendToApi) — lets a click
    // coming from the Charts tab's own 3 radio buttons (Simulation / Demo+Target / Real+Target,
    // always WITH target) override the 4-way Options-Quotes-tab radios for that one click, without
    // touching what a real click on Options Quotes itself does. null = no override (real click).
    private bool? _chartsTabTradeOverride;
    // Read-and-reset alongside _chartsTabTradeOverride — when true, takes priority over it: opens a
    // trade exactly like Demo+Target (grid row, target auto-close, white entry/close lines on the
    // charts) but never touches TradeHistoryStore/OpenTradesStore/screenshots — see
    // RecordEntryAsync/CloseTradeRowAsync's isSimulation handling.
    private bool _chartsTabTradeIsSimulation;

    internal void TriggerQuoteStrikeClick(string symbol, string rowType, string strikeText, bool sendToApi = true, bool useRealTrade = false, bool isSimulation = false)
    {
        if (_selectedTicker == null || _selectedTicker.Symbol != symbol) return;
        for (int i = 0; i < dgvQuotes.Rows.Count; i++)
        {
            var row = dgvQuotes.Rows[i];
            if (row.Tag?.ToString() != rowType) continue;
            if (row.Cells["colStrikePrice"].Value?.ToString() != strikeText) continue;
            _pendingTradeSendToApi = sendToApi;
            _chartsTabTradeOverride = useRealTrade;
            _chartsTabTradeIsSimulation = isSimulation;
            DgvQuotes_CellClick(this, new DataGridViewCellEventArgs(dgvQuotes.Columns["colStrikePrice"].Index, i));
            return;
        }
    }

    // Same as TriggerQuoteStrikeClick, but for a strike clicked on the Live Chart's "Próxima" tab
    // (dgvQuotesNext, next expiration — e.g. tomorrow for a daily ExpDate code). Unlike
    // TriggerQuoteStrikeClick, this doesn't replay Form1's own DgvQuotes_CellClick (dgvQuotesNext
    // has no click handler of its own on Form1 — its Strike column isn't even a button there) —
    // instead it dispatches directly, always WITH target (per the Charts tab's own 3-way
    // Simulation/Demo+Target/Real+Target radios — this is the only caller, dgvQuotesNext has no
    // other click path), using NextGridColumns and forcing expDateOverride to tomorrow's resolved
    // date so the trade is persisted (and, for a REAL order, the OCC symbol built) against the
    // correct expiration.
    internal void TriggerQuoteStrikeClickNext(string symbol, string rowType, string strikeText, bool sendToApi = true, bool useRealTrade = false, bool isSimulation = false)
    {
        if (_selectedTicker == null || _selectedTicker.Symbol != symbol) return;
        for (int i = 0; i < dgvQuotesNext.Rows.Count; i++)
        {
            var row = dgvQuotesNext.Rows[i];
            if (row.Tag?.ToString() != rowType) continue;
            if (row.Cells["colStrikePriceNext"].Value?.ToString() != strikeText) continue;
            if (IsRowTradeBlocked(row, "colCallBidNext", "colPutBidNext", "colContractsNext")) return;

            var nextExpDate = ExpirationDateResolver.ResolveNext(_selectedTicker.ExpDate);
            if (isSimulation)
                _ = OpenFromChartsTabAsync(() => OpenSimulationTradeFromRow(row, NextGridColumns, nextExpDate));
            else if (useRealTrade)
                _ = OpenFromChartsTabAsync(() => PlaceRealTradeFromRowAsync(row, NextGridColumns, withTarget: true, sendToApi, nextExpDate));
            else
                _ = OpenFromChartsTabAsync(() => OpenSimulatedTradeFromRow(row, NextGridColumns, sendToApi, nextExpDate));
            return;
        }
    }

    // Fires (symbol) every time dgvTrades changes — a trade opens, closes, or its PnL is refreshed
    // on the regular poll cycle — so MultiChartForm's mirrored trades grid can stay in sync.
    public event Action<string>? OnTradesUpdatedEvent;

    // Fires (symbol, PnL line, its color, Duration line) when a trade closes, with the two log lines exactly as
    // written to this window's log — the Charts tab repeats them, same colors, in the log of panel 2.
    public event Action<string, string, Color, string>? OnTradeCloseLogged;

    // Fires (symbol, commission text, net text, net color) after OnTradeCloseLogged for a closed DEMO trade: the broker
    // commission taken off the balance and the net PnL — shown on one line, the commission in orange, the net in its color.
    public event Action<string, string, string, Color>? OnTradeCommissionLogged;

    // Read-only access to dgvTrades for MultiChartForm's mirror grid to copy values/colors from.
    // Same one-instance-per-ticker restriction as the methods above.
    internal DataGridView? GetTradesGrid(string symbol) =>
        _selectedTicker != null && _selectedTicker.Symbol == symbol ? dgvTrades : null;

    // Forwards a Close-button click from MultiChartForm's mirrored trades grid into the EXACT same
    // handler a click on Form1's own dgvTrades Close button would run (DgvTrades_CellClick) — real
    // trades still place a real SELL_TO_CLOSE order, demo trades just close in the log, identical
    // either way to clicking Close on Form1 itself. rowIndex is positional — valid as long as the
    // mirror grid was last rebuilt in the same row order as dgvTrades (always true; see
    // MultiChartForm's RefreshTradesGrid, which fully rebuilds every time).
    internal void TriggerTradeCloseClick(string symbol, int rowIndex)
    {
        if (_selectedTicker == null || _selectedTicker.Symbol != symbol) return;
        if (rowIndex < 0 || rowIndex >= dgvTrades.Rows.Count) return;
        DgvTrades_CellClick(this, new DataGridViewCellEventArgs(dgvTrades.Columns["colTradeClose"].Index, rowIndex));
    }

    // Charts tab: Delete on the T_Bid or PnL_Target cell of an open Demo trade removes its target — both cells are
    // emptied and the trade no longer closes by target (it runs until closed by hand, like a trade opened without
    // target). Persisted, so the trade comes back the same after a restart. Real trades (their LIMIT order rests at
    // the broker), Simulation trades, closed ones and ones without target are left alone. Returns true if it applied.
    // ---- StopLoss% of a trade: when its PnL% falls to -StopLoss% or lower it closes by itself, with everything a normal close does. A real
    // trade sends a MARKET sell to Schwab. The app watches it: with the app closed or offline there is no stop.
    internal static string GetTradeStopLossText(DataGridViewRow row) =>
        row.Tag is TradeRowTag { StopLossPct: { } stop } ? stop.ToString("0.##") : string.Empty;

    // value null removes the stop. Returns why it was not accepted, or null.
    internal string? SetTradeStopLoss(string symbol, int rowIndex, decimal? value)
    {
        if (_selectedTicker == null || _selectedTicker.Symbol != symbol) return null;
        if (rowIndex < 0 || rowIndex >= dgvTrades.Rows.Count) return null;
        var row = dgvTrades.Rows[rowIndex];
        if (row.Tag is not TradeRowTag tag || !string.IsNullOrEmpty(row.Cells["colTradeExitTime"].Value?.ToString())) return null;
        if (tag.StopLossPct == value && !tag.StopFired) return null;

        var type = row.Cells["colTradeType"].Value?.ToString() ?? string.Empty;
        var strike = row.Cells["colTradeStrike"].Value?.ToString() ?? string.Empty;
        if (value is { } stop)
        {
            if (IsRealWithoutOrderData(row))
                return $"StopLoss rechazado: {type} {strike} es REAL y la app ya no tiene los datos de la orden (se reinició). Ponlo en Schwab.";
            if (decimal.TryParse(row.Cells["colTradePnLPercent"].Value?.ToString(), out var pnl) && pnl <= -stop)
                return $"StopLoss {stop:0.##}% rechazado: {type} {strike} ya va en {pnl:0.0}%.";
        }

        row.Tag = tag with { StopLossPct = value, StopFired = false };
        try
        {
            if (tag.TradeId != 0 && OpenTradesStore.Load().FirstOrDefault(t => t.TradeId == tag.TradeId) is { } saved)
                OpenTradesStore.Add(saved with { StopLossPct = value });
            else if (tag.LocalId is { } localId && SimulationTradesStore.Load().FirstOrDefault(t => t.LocalId == localId) is { } sim)
                SimulationTradesStore.Add(sim with { StopLossPct = value });
        }
        catch { /* the in-memory stop already applies; persistence is best-effort */ }

        LogLine($"{DateTime.Now:HH:mm:ss} [StopLoss] {type} {strike}: {(value is { } v ? $"-{v:0.##}%" : "eliminado")}", Color.Orange);
        OnTradesUpdatedEvent?.Invoke(symbol);
        return null;
    }

    private static bool IsRealWithoutOrderData(DataGridViewRow row) =>
        string.Equals(row.Cells["colTradeDemoReal"].Value?.ToString(), "Real", StringComparison.OrdinalIgnoreCase)
        && row.Tag is TradeRowTag { IsReinforcementResult: false } tag && (tag.AccountHash == null || tag.OccSymbol == null || tag.Quantity <= 0);

    // Fires once per stop: a sell that fails leaves the trade open with its error on screen, it is not retried on every poll.
    private void FireStopLoss(DataGridViewRow row)
    {
        if (row.Tag is not TradeRowTag { StopFired: false } tag || !string.IsNullOrEmpty(row.Cells["colTradeExitTime"].Value?.ToString())) return;
        var rows = tag.ReinforcementGroupId is { } groupId
            ? dgvTrades.Rows.Cast<DataGridViewRow>()
                .Where(r => r.Tag is TradeRowTag t && t.ReinforcementGroupId == groupId && string.IsNullOrEmpty(r.Cells["colTradeExitTime"].Value?.ToString()))
                .ToList()
            : new List<DataGridViewRow> { row };
        foreach (var r in rows)
            if (r.Tag is TradeRowTag t) r.Tag = t with { StopFired = true };

        foreach (var r in rows)
        {
            if (IsRealWithoutOrderData(r))
            {
                // Marking it closed here would leave the position alive at the broker.
                var text = $"StopLoss alcanzado en un trade REAL ({r.Cells["colTradeType"].Value} {r.Cells["colTradeStrike"].Value}) y la app no puede enviar la orden. Ciérralo en Schwab.";
                LogLine($"{DateTime.Now:HH:mm:ss} [StopLoss] {text}", Color.Red);
                BeginInvoke(() => MessageBox.Show(text, "StopLoss", MessageBoxButtons.OK, MessageBoxIcon.Error));
                continue;
            }
            _ = CloseTradeRowAsync(r, "STOPLOSS");
        }
    }

    internal bool RemoveTradeTarget(string symbol, int rowIndex)
    {
        if (_selectedTicker == null || _selectedTicker.Symbol != symbol) return false;
        if (rowIndex < 0 || rowIndex >= dgvTrades.Rows.Count) return false;
        var row = dgvTrades.Rows[rowIndex];
        if (row.Tag is not TradeRowTag tag || tag.SuppressAutoClose) return false;
        if (!string.IsNullOrEmpty(row.Cells["colTradeExitTime"].Value?.ToString())) return false;
        if (!string.Equals(row.Cells["colTradeDemoReal"].Value?.ToString(), "Demo", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrEmpty(row.Cells["colTradeTBid"].Value?.ToString())) return false;

        row.Tag = tag with { SuppressAutoClose = true };
        row.Cells["colTradeTBid"].Value = string.Empty;
        row.Cells["colTradePnLTarget"].Value = string.Empty;

        if (tag.TradeId != 0)
        {
            try
            {
                var saved = OpenTradesStore.Load().FirstOrDefault(t => t.TradeId == tag.TradeId);
                if (saved != null) OpenTradesStore.Add(saved with { PnlTarget = string.Empty });
            }
            catch { /* the in-memory change already applies; persistence is best-effort */ }
        }

        var type = row.Cells["colTradeType"].Value?.ToString() ?? string.Empty;
        var strike = row.Cells["colTradeStrike"].Value?.ToString() ?? string.Empty;
        LogLine($"{DateTime.Now:HH:mm:ss} [Target] Cierre por target eliminado: {type} {strike}", Color.Orange);
        OnTradesUpdatedEvent?.Invoke(symbol);
        return true;
    }

    // Same idea as TriggerTradeCloseClick — lets the Charts tab's own mirrored trades grid forward
    // a Strike-cell click into Form1's real ForceStrikeInQuotesGrid (pinning that Type/Strike so it
    // keeps showing in dgvQuotes even after it goes ITM), positional row lookup since the mirror is
    // always rebuilt in the same row order as dgvTrades.
    internal void TriggerForceStrikeInQuotesGrid(string symbol, int rowIndex)
    {
        if (_selectedTicker == null || _selectedTicker.Symbol != symbol) return;
        if (rowIndex < 0 || rowIndex >= dgvTrades.Rows.Count) return;
        ForceStrikeInQuotesGrid(dgvTrades.Rows[rowIndex]);
    }

    // Distinct background so an automatic (bot-driven) demo trade is visually different from a
    // manually-clicked one in the SAME grid — per explicit request ("solo mostrar que el trade es
    // automático"), nothing more elaborate than a color.
    private static readonly Color AutomaticTradeRowColor = Color.Lavender;

    // Distinct background for the 3 rows of a "Refuerzo" group (2 source Demo trades + the
    // averaged result) — see TryCreateReinforcementAsync/CloseTradeRowAsync's group-close handling.
    private static readonly Color ReinforcementRowColor = Color.Khaki;

    // Opens a demo trade in THIS Form1 instance's own Trades grid (dgvTrades) — used by
    // TimeframeViewerForm's "strike, spot" reply flow. Reuses the exact same RecordEntryAsync path
    // real/manual demo trades go through, so it gets live PnL updates from the normal polling loop
    // (UpdateTradesPnL) for free — including the existing target-based auto-close, just with a
    // 300% target instead of the user's global TargetSettingsStore percentage (see
    // overrideTargetPct). suppressAutoClose stays FALSE on purpose so that auto-close fires.
    // Returns null if the symbol doesn't match this instance's own ticker, or the strike has no
    // live quote right now.
    public async Task<DataGridViewRow?> OpenAutomaticDemoTrade(string symbol, bool calls, decimal strike)
    {
        var quote = GetQuoteForStrike(symbol, calls, strike);
        if (quote == null || quote.Value.Ask <= 0) return null;

        var rowType = calls ? "CALL" : "PUT";
        var (_, row) = await RecordEntryAsync(symbol, rowType, strike.ToString(System.Globalization.CultureInfo.InvariantCulture),
            level: string.Empty, quote.Value.Bid, quote.Value.Ask, contracts: "1", entryLabel: "Auto TF Rebote",
            isDemo: true, suppressAutoClose: false, overrideTargetPct: 300m);

        row.DefaultCellStyle.BackColor = AutomaticTradeRowColor;
        return row;
    }

    // Closes an automatic demo trade opened above — used when TimeframeViewerForm's SpotPrice
    // cross fires BEFORE the 300% target does (the target close, if it happens first, is already
    // handled automatically by UpdateTradesPnL — see OpenAutomaticDemoTrade). closeType "SPOT" is
    // deliberately neither "MANUAL" (would try to place a real broker order) nor "TARGET" (would
    // price the exit at T_Bid instead of the live Bid) — CloseTradeRowAsync falls back to the
    // current on-screen Bid for any other closeType, which is exactly what a spot-cross close
    // should use.
    public async Task CloseAutomaticDemoTradeAsync(DataGridViewRow row) => await CloseTradeRowAsync(row, "SPOT");

    // True once the row shows an exit time — used by TimeframeViewerForm to tell whether the 300%
    // target already auto-closed the trade before its own SpotPrice-cross check got to it.
    public static bool IsTradeRowClosed(DataGridViewRow row) =>
        !string.IsNullOrEmpty(row.Cells["colTradeExitTime"].Value?.ToString());

    // Returns the in-range OTM call/put lists so the caller can build trade-PnL maps if needed.
    // Static (no Form1 instance state) so it's reusable from SimulatorForm's own grid too —
    // selectedCounts/callOnly/putOnly used to live on Form1's fields/checkboxes, now explicit
    // parameters instead (same values, callers just pass them through).
    // highlightedStrikes: separate from forcedStrikes (which only force-includes a row past the
    // OTM filter) — per explicit request, colors that row gray (OTM) or light green (ITM) on every
    // cell except Strike. Optional and defaults to null so every EXISTING caller (Form1's own
    // dgvQuotes/dgvQuotesNext — the Options Quotes tab) is unaffected; only the Simulator's
    // _dgvChain passes it, reusing its own _forcedStrikes set for both purposes.
    // "+1C" / "+1P" buttons (Charts tab options column + Simulator): while armed, the FIRST in-the-money
    // strike of that side is shown in the grid with the usual ITM highlight, whichever strike that is
    // as the spot moves. First ITM Call = the highest strike below spot; first ITM Put = the lowest
    // strike above spot. Looked up in the FULL chain so it exists even when the OTM filter dropped it.
    internal static decimal? FirstItmStrike(IEnumerable<OptionQuoteDto> allQuotes, bool isCall)
    {
        var side = isCall ? OptionsTrader.Domain.Enums.OptionType.Call : OptionsTrader.Domain.Enums.OptionType.Put;
        var itm = allQuotes.Where(q => q.OptionType == side && q.InTheMoney).Select(q => (decimal?)q.StrikePrice);
        return isCall ? itm.Max() : itm.Min();
    }

    // "+1C" / "+1P" are now ADD buttons: every click adds one more in-the-money strike of that side to the grid. The ITM strikes of a side, nearest to the
    // spot first: Calls from the highest strike below spot downwards, Puts from the lowest strike above spot upwards. `count` of them are returned
    // (fewer when the chain has fewer). Looked up in the FULL chain, so they exist even when the OTM filter dropped them. A "Reset" button sets the counts to 0.
    internal static List<decimal> ItmStrikes(IEnumerable<OptionQuoteDto> allQuotes, bool isCall, int count)
    {
        if (count <= 0) return new List<decimal>();
        var side = isCall ? OptionsTrader.Domain.Enums.OptionType.Call : OptionsTrader.Domain.Enums.OptionType.Put;
        var itm = allQuotes.Where(q => q.OptionType == side && q.InTheMoney).Select(q => q.StrikePrice).Distinct();
        return (isCall ? itm.OrderByDescending(k => k) : itm.OrderBy(k => k)).Take(count).ToList();
    }

    // The "ATM" strike for the practice / simulator ranges: the strike on the in-the-money side of the spot, the one just next to it — for a Put the
    // lowest strike at or above the spot, for a Call the highest strike at or below it (a strike equal to the spot is both). The strikes between it
    // and the clicked one are then the "level 1, 2, ..." ones. When the spot is outside the chain, the nearest strike.
    // The strikes of a "Range" click: the clicked one and every strike of that side between it and the ATM (the ATM itself left out), highest first.
    internal static List<decimal> RangeStrikes(IEnumerable<decimal> sideStrikes, decimal spot, bool isCall, decimal clicked)
    {
        var all = sideStrikes.Distinct().OrderBy(k => k).ToList();
        if (all.Count == 0) return new List<decimal> { clicked };
        var atm = AtmStrike(all, spot, isCall);
        var lo = Math.Min(atm, clicked);
        var hi = Math.Max(atm, clicked);
        var list = all.Where(k => k > lo && k < hi).ToList();
        if (!list.Contains(clicked)) list.Add(clicked);
        return list.OrderByDescending(k => k).ToList();
    }

    internal static decimal AtmStrike(IEnumerable<decimal> strikes, decimal spot, bool isCall)
    {
        var list = strikes.Distinct().OrderBy(k => k).ToList();
        if (list.Count == 0) return spot;
        if (isCall) { var below = list.Where(k => k <= spot).ToList(); if (below.Count > 0) return below.Max(); }
        else { var above = list.Where(k => k >= spot).ToList(); if (above.Count > 0) return above.Min(); }
        return list.OrderBy(k => Math.Abs(k - spot)).First();
    }

    // Looks of the "+1C" / "+1P" buttons: green "+1C" / red "+1P" like the Strike buttons; "armed" (gold thick border) = at least one ITM strike added.
    internal static void StyleFirstItmToggle(Button button, bool isCall, bool armed)
    {
        button.FlatStyle = FlatStyle.Flat;
        button.BackColor = isCall ? Color.DarkGreen : Color.Red;
        button.ForeColor = Color.White;
        button.Font = new Font("Segoe UI", 8.5F, FontStyle.Bold);
        button.UseVisualStyleBackColor = false;
        button.FlatAppearance.BorderColor = armed ? Color.Gold : Color.DimGray;
        button.FlatAppearance.BorderSize = armed ? 3 : 1;
    }

    private static (List<decimal> calls, List<decimal> puts) ItmRanks(IEnumerable<OptionQuoteDto> allQuotes)
    {
        var list = allQuotes as IList<OptionQuoteDto> ?? allQuotes.ToList();
        var calls = list.Where(q => q.OptionType == OptionsTrader.Domain.Enums.OptionType.Call && q.InTheMoney)
            .Select(q => q.StrikePrice).Distinct().OrderByDescending(k => k).ToList();
        var puts = list.Where(q => q.OptionType == OptionsTrader.Domain.Enums.OptionType.Put && q.InTheMoney)
            .Select(q => q.StrikePrice).Distinct().OrderBy(k => k).ToList();
        return (calls, puts);
    }

    // Level text of a row: OTM rank for OTM rows; ITM rank (flagged, painted green) for ITM rows.
    private static (string text, bool itm) LevelText(OptionQuoteDto q, List<decimal> otmRank, List<decimal> itmRank)
    {
        if (q.InTheMoney)
        {
            var i = itmRank.IndexOf(q.StrikePrice);
            return ((i + 1).ToString(), i >= 0);
        }
        return ((otmRank.IndexOf(q.StrikePrice) + 1).ToString(), false);
    }

    private static void StyleItmLevel(DataGridViewCell cell)
    {
        cell.Style.ForeColor = Color.Green;
        cell.Style.Font = new Font(cell.DataGridView?.Font ?? SystemFonts.DefaultFont, FontStyle.Bold);
    }

    internal static (List<OptionQuoteDto> otmCalls, List<OptionQuoteDto> otmPuts) PopulateQuotesGrid(
        DataGridView grid, List<OptionQuoteDto> allQuotes, TickerEntry ticker, bool applyCountsFilter = false,
        string? selectedCounts = null, bool callOnly = false, bool putOnly = false,
        IEnumerable<(string Type, decimal Strike)>? forcedStrikes = null,
        HashSet<(string Type, decimal Strike)>? highlightedStrikes = null)
    {
        decimal.TryParse(ticker.Low,  out var rangeLow);
        decimal.TryParse(ticker.High, out var rangeHigh);
        var rangeText = $"{ticker.Low} - {ticker.High}";

        // Level lookup: rank among ALL OTM strikes (before range/count filter)
        var allOtmCallStrikes = allQuotes
            .Where(q => q.OptionType == OptionsTrader.Domain.Enums.OptionType.Call && !q.InTheMoney)
            .OrderBy(q => q.StrikePrice)   // ascending = closest first
            .Select(q => q.StrikePrice)
            .ToList();

        var allOtmPutStrikes = allQuotes
            .Where(q => q.OptionType == OptionsTrader.Domain.Enums.OptionType.Put && !q.InTheMoney)
            .OrderByDescending(q => q.StrikePrice)  // descending = closest first
            .Select(q => q.StrikePrice)
            .ToList();

        // ITM rank (1 = the ITM strike closest to the spot): Calls from the highest strike below spot down, Puts from the lowest strike above spot up
        var (allItmCallStrikes, allItmPutStrikes) = ItmRanks(allQuotes);

        List<OptionQuoteDto> otmCalls;
        List<OptionQuoteDto> otmPuts;

        if (applyCountsFilter && int.TryParse(selectedCounts, out var count))
        {
            // Show the N closest OTM strikes regardless of the Ask price range.
            if (IsSpx(ticker.Symbol)) count = SpxOtmStrikes;
            var callStrikeSet = allOtmCallStrikes.Take(count).ToHashSet();
            var putStrikeSet  = allOtmPutStrikes.Take(count).ToHashSet();

            otmCalls = allQuotes
                .Where(q => q.OptionType == OptionsTrader.Domain.Enums.OptionType.Call && callStrikeSet.Contains(q.StrikePrice))
                .OrderByDescending(q => q.StrikePrice)
                .ToList();

            otmPuts = allQuotes
                .Where(q => q.OptionType == OptionsTrader.Domain.Enums.OptionType.Put && putStrikeSet.Contains(q.StrikePrice))
                .OrderByDescending(q => q.StrikePrice)
                .ToList();
        }
        else
        {
            // Options (OTM or ITM) whose Ask is within the range Low-High
            otmCalls = allQuotes
                .Where(q => q.OptionType == OptionsTrader.Domain.Enums.OptionType.Call
                         && q.Ask >= rangeLow && q.Ask <= rangeHigh)
                .OrderByDescending(q => q.StrikePrice)
                .ToList();

            otmPuts = allQuotes
                .Where(q => q.OptionType == OptionsTrader.Domain.Enums.OptionType.Put
                         && q.Ask >= rangeLow && q.Ask <= rangeHigh)
                .OrderByDescending(q => q.StrikePrice)
                .ToList();
        }

        // Force-include specific strikes regardless of the OTM filter above (see
        // DgvTrades_CellClick — a trade whose strike went ITM would otherwise silently vanish from
        // the grid). Only added if a real quote for that (type, strike) actually exists and isn't
        // already in the list; re-sorted afterward to keep the usual descending-by-strike order.
        if (forcedStrikes != null)
        {
            var addedCall = false;
            var addedPut  = false;
            foreach (var (type, strike) in forcedStrikes)
            {
                if (type == "CALL" && !otmCalls.Any(q => q.StrikePrice == strike))
                {
                    var quote = allQuotes.FirstOrDefault(q => q.OptionType == OptionsTrader.Domain.Enums.OptionType.Call && q.StrikePrice == strike);
                    if (quote != null) { otmCalls.Add(quote); addedCall = true; }
                }
                else if (type == "PUT" && !otmPuts.Any(q => q.StrikePrice == strike))
                {
                    var quote = allQuotes.FirstOrDefault(q => q.OptionType == OptionsTrader.Domain.Enums.OptionType.Put && q.StrikePrice == strike);
                    if (quote != null) { otmPuts.Add(quote); addedPut = true; }
                }
            }
            if (addedCall) otmCalls = otmCalls.OrderByDescending(q => q.StrikePrice).ToList();
            if (addedPut)  otmPuts  = otmPuts.OrderByDescending(q => q.StrikePrice).ToList();
        }

        // CALL/PUT checkbox filter (current grid only): one checked shows only that side;
        // both checked or both unchecked shows both.
        if (applyCountsFilter)
        {
            if (callOnly) otmPuts  = new List<OptionQuoteDto>();
            if (putOnly)  otmCalls = new List<OptionQuoteDto>();
        }


        // Always rebuild rows so strikes that move ITM/OTM are reflected immediately — but
        // Rows.Clear() resets the grid's scroll position to the top, so every poll cycle (every
        // ~6s) was yanking the view back up if the user had scrolled down. Save it here and
        // restore it (clamped) once the rows are rebuilt below.
        var scrollRowToRestore = grid.Rows.Count > 0 ? grid.FirstDisplayedScrollingRowIndex : -1;
        grid.Rows.Clear();

        foreach (var call in otmCalls)
        {
            var sprd      = FormatSprd(call.Ask - call.Bid);
            var contracts = GetContractsValue(call.Ask);
            var (level, levelItm) = LevelText(call, allOtmCallStrikes, allItmCallStrikes);
            grid.Rows.Add(
                ticker.Symbol, rangeText,
                sprd, call.Bid.ToString("F2"), call.Ask.ToString("F2"),
                call.SpotPrice.ToString("F2"),
                FormatStrike(call.StrikePrice),
                string.Empty, string.Empty, string.Empty,
                contracts, level);
            var newCallRow = grid.Rows[grid.Rows.Count - 1];
            newCallRow.Tag = "CALL";
            if (levelItm) StyleItmLevel(newCallRow.Cells[grid.Columns.Count - 1]);
            if (highlightedStrikes != null && highlightedStrikes.Contains(("CALL", call.StrikePrice)))
                HighlightQuoteRow(newCallRow, call.InTheMoney);
        }

        foreach (var put in otmPuts)
        {
            var sprd      = FormatSprd(put.Ask - put.Bid);
            var contracts = GetContractsValue(put.Ask);
            var (level, levelItm) = LevelText(put, allOtmPutStrikes, allItmPutStrikes);
            grid.Rows.Add(
                ticker.Symbol, rangeText,
                string.Empty, string.Empty, string.Empty,
                put.SpotPrice.ToString("F2"),
                FormatStrike(put.StrikePrice),
                put.Bid.ToString("F2"), put.Ask.ToString("F2"), sprd,
                contracts, level);
            var newPutRow = grid.Rows[grid.Rows.Count - 1];
            newPutRow.Tag = "PUT";
            if (levelItm) StyleItmLevel(newPutRow.Cells[grid.Columns.Count - 1]);
            if (highlightedStrikes != null && highlightedStrikes.Contains(("PUT", put.StrikePrice)))
                HighlightQuoteRow(newPutRow, put.InTheMoney);
        }

        PadWithBlankRows(grid, 8);

        if (scrollRowToRestore >= 0 && grid.Rows.Count > 0)
            grid.FirstDisplayedScrollingRowIndex = Math.Min(scrollRowToRestore, grid.Rows.Count - 1);

        return (otmCalls, otmPuts);
    }

    // Single-column-set variant of PopulateQuotesGrid, used by MultiChartForm's live options grid
    // on the Live Chart window — Calls and Puts share the same Strike/Bid/Ask/Sprd/Conts/Level/Range
    // columns (one row per option, not one call+put column set per row), sorted by strike
    // descending so calls (above spot) sit above puts (below spot) in one continuous list.
    // otmCalls/otmPuts are the EXACT already-filtered lists dgvQuotes is currently showing (see
    // GetQuoteSnapshot) — same Counts/Range/Call-Put filter Form1 has selected, not a separately
    // derived one, so both grids always show identical strikes/values. allQuotes (the FULL,
    // unfiltered chain) is only used for Level's ranking, same as PopulateQuotesGrid's own
    // "rank among ALL OTM strikes before range/count filter" rule.
    internal static void PopulateSingleSideOptionsGrid(
        DataGridView grid, List<OptionQuoteDto> allQuotes, List<OptionQuoteDto> otmCalls, List<OptionQuoteDto> otmPuts, TickerEntry ticker,
        HashSet<(string Type, decimal Strike)>? highlightedStrikes = null)
    {
        var rangeText = $"{ticker.Low} - {ticker.High}";

        var allOtmCallStrikes = allQuotes
            .Where(q => q.OptionType == OptionsTrader.Domain.Enums.OptionType.Call && !q.InTheMoney)
            .OrderBy(q => q.StrikePrice)
            .Select(q => q.StrikePrice)
            .ToList();
        var allOtmPutStrikes = allQuotes
            .Where(q => q.OptionType == OptionsTrader.Domain.Enums.OptionType.Put && !q.InTheMoney)
            .OrderByDescending(q => q.StrikePrice)
            .Select(q => q.StrikePrice)
            .ToList();

        var (itmCallRank, itmPutRank) = ItmRanks(allQuotes);

        var scrollRowToRestore = grid.Rows.Count > 0 ? grid.FirstDisplayedScrollingRowIndex : -1;
        grid.Rows.Clear();

        var combined = otmCalls.Select(q => (Quote: q, IsCall: true))
            .Concat(otmPuts.Select(q => (Quote: q, IsCall: false)))
            .ToList();

        // Per explicit request: a highlighted strike (opened from this grid at some point this
        // session) stays visible even once it goes ITM and would otherwise be filtered out of
        // otmCalls/otmPuts entirely — same "force-show" idea as dgvQuotes' own _forcedStrikes, just
        // sourced from allQuotes (which still has the ITM quote) instead of re-deriving one.
        if (highlightedStrikes != null && highlightedStrikes.Count > 0)
        {
            var alreadyShown = combined.Select(x => (Type: x.IsCall ? "CALL" : "PUT", x.Quote.StrikePrice)).ToHashSet();
            foreach (var (type, strikeVal) in highlightedStrikes)
            {
                if (alreadyShown.Contains((type, strikeVal))) continue;
                var isCall = type == "CALL";
                var quote = allQuotes.FirstOrDefault(q =>
                    q.StrikePrice == strikeVal &&
                    q.OptionType == (isCall ? OptionsTrader.Domain.Enums.OptionType.Call : OptionsTrader.Domain.Enums.OptionType.Put));
                if (quote != null) combined.Add((quote, isCall));
            }
        }

        // Calls grouped first, then puts — sorting by strike price alone breaks this the moment a
        // highlighted (forced-visible) strike goes ITM, since an ITM call's strike can fall below
        // spot and interleave numerically with put strikes, splitting the list into multiple
        // Call/Put sections (the separator-row logic above fires every time the type flips).
        combined = combined.OrderByDescending(x => x.IsCall).ThenByDescending(x => x.Quote.StrikePrice).ToList();

        bool? previousWasCall = null;
        foreach (var (quote, isCall) in combined)
        {
            // Blank separator row right where the list crosses from Calls into Puts (combined is
            // sorted strike-descending, so OTM calls — above spot — always come first) — quarter
            // height of a normal row, just a visual gap, no data/click behavior of its own.
            if (previousWasCall == true && !isCall)
            {
                grid.Rows.Add();
                var separatorRow = grid.Rows[grid.Rows.Count - 1];
                separatorRow.Tag = "SEPARATOR";
                separatorRow.Height = Math.Max(1, grid.RowTemplate.Height / 4);
                separatorRow.DefaultCellStyle.BackColor = Color.LightGray; // the line that tells Calls from Puts
                separatorRow.DefaultCellStyle.SelectionBackColor = Color.LightGray;
            }
            previousWasCall = isCall;

            var sprd      = FormatSprd(quote.Ask - quote.Bid);
            var contracts = GetContractsValue(quote.Ask);
            var (level, levelItm) = LevelText(quote, isCall ? allOtmCallStrikes : allOtmPutStrikes, isCall ? itmCallRank : itmPutRank);
            grid.Rows.Add(
                FormatStrike(quote.StrikePrice),
                quote.Bid.ToString("F2"), quote.Ask.ToString("F2"), sprd,
                contracts, level, rangeText);
            var newLiveRow = grid.Rows[grid.Rows.Count - 1];
            newLiveRow.Tag = isCall ? "CALL" : "PUT";
            if (levelItm) StyleItmLevel(newLiveRow.Cells["colLevelLive"]);
            // Read by CellFormatting to color a highlighted strike's row gray (OTM) or light green
            // (ITM) — see _chartsTabHighlightedStrikes' own comment. Stashed on the Strike cell
            // (not row.Tag, which callers already read as the plain "CALL"/"PUT" type string).
            newLiveRow.Cells["colStrikeLive"].Tag = quote.InTheMoney;
        }

        PadWithBlankRows(grid, 8);
        if (scrollRowToRestore >= 0 && grid.Rows.Count > 0)
            grid.FirstDisplayedScrollingRowIndex = Math.Min(scrollRowToRestore, grid.Rows.Count - 1);
    }

    // Colors every cell in a quotes-grid row gray (OTM) or light green (ITM) except Strike (which
    // keeps its normal Call/Put color) — same convention as TwoPanelChartsControl's _dgvOptions
    // CellFormatting highlight, just applied directly at population time here since PopulateQuotesGrid
    // (unlike PopulateSingleSideOptionsGrid) has no separate CellFormatting handler to hook into.
    private static void HighlightQuoteRow(DataGridViewRow row, bool inTheMoney)
    {
        var color = inTheMoney ? Color.LightGreen : Color.LightGray;
        foreach (DataGridViewCell cell in row.Cells)
        {
            if (cell.OwningColumn?.Name == "colStrikePrice") continue;
            cell.Style.BackColor = color;
        }
    }

    // Fills the grid with empty rows up to targetTotal so it still looks like a full table
    // when there aren't enough real quotes to fill the visible area.
    private static void PadWithBlankRows(DataGridView grid, int targetTotal)
    {
        for (int i = grid.Rows.Count; i < targetTotal; i++)
            grid.Rows.Add();
    }

    private void DgvQuotesNext_CellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.RowIndex < 0) return;
        var row = dgvQuotesNext.Rows[e.RowIndex];

        var callSprdCol = dgvQuotesNext.Columns["colCallSprdNext"].Index;
        var putSprdCol  = dgvQuotesNext.Columns["colPutSprdNext"].Index;
        var callBidCol  = dgvQuotesNext.Columns["colCallBidNext"].Index;
        var putBidCol   = dgvQuotesNext.Columns["colPutBidNext"].Index;
        var callAskCol  = dgvQuotesNext.Columns["colCallAskNext"].Index;
        var putAskCol   = dgvQuotesNext.Columns["colPutAskNext"].Index;

        if (e.ColumnIndex == callSprdCol || e.ColumnIndex == putSprdCol)
        {
            e.CellStyle.ForeColor = Color.Red;
            e.CellStyle.Font = new Font(dgvQuotesNext.Font, FontStyle.Bold);
        }

        if (e.ColumnIndex == callAskCol || e.ColumnIndex == putAskCol)
        {
            e.CellStyle.ForeColor = Color.DarkGreen;
            e.CellStyle.Font = new Font(dgvQuotesNext.Font, FontStyle.Bold);
        }

        if (e.ColumnIndex == callBidCol)
        {
            if (decimal.TryParse(row.Cells["colCallSprdNext"].Value?.ToString(), out var callSprd) && callSprd <= 2)
                e.CellStyle.BackColor = Color.LightGreen;
            else
                e.CellStyle.BackColor = dgvQuotesNext.DefaultCellStyle.BackColor;
        }

        if (e.ColumnIndex == putBidCol)
        {
            if (decimal.TryParse(row.Cells["colPutSprdNext"].Value?.ToString(), out var putSprd) && putSprd <= 2)
                e.CellStyle.BackColor = Color.LightGreen;
            else
                e.CellStyle.BackColor = dgvQuotesNext.DefaultCellStyle.BackColor;
        }
    }

    private void DgvQuotesNext_CellPainting(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0) return;
        if (e.ColumnIndex != dgvQuotesNext.Columns["colStrikePriceNext"].Index) return;

        var val     = e.Value?.ToString();
        var row     = dgvQuotesNext.Rows[e.RowIndex];
        var rowType = row.Tag?.ToString();
        var disabled = IsRowBidZero(row, "colCallBidNext", "colPutBidNext");

        e.PaintBackground(e.ClipBounds, true);

        if (!string.IsNullOrEmpty(val))
        {
            var bgColor  = disabled ? Color.LightGray : (rowType == "PUT" ? Color.Red : Color.DarkGreen);
            var textColor = disabled ? Color.Gray : Color.White;
            var btnRect  = Rectangle.Inflate(e.CellBounds, -3, -3);

            using var fillBrush = new SolidBrush(bgColor);
            using var borderPen = new Pen(ControlPaint.Dark(bgColor, 0.2f));
            using var textFont  = new Font(dgvQuotesNext.Font, FontStyle.Bold);

            e.Graphics!.FillRectangle(fillBrush, btnRect);
            e.Graphics.DrawRectangle(borderPen, btnRect);

            TextRenderer.DrawText(
                e.Graphics, val, textFont, btnRect, textColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }

        e.Handled = true;
    }

    // Same RTH-open gate as SchwabStreamerClient.IsAtOrAfterMarketOpen, duplicated here since this
    // machine's mirror-to-disk path (SetUpLiveFeedAsync) runs independently of the hub's own save
    // calls. "Eastern Standard Time" is the Windows TZ id for the whole US Eastern zone
    // (DST-aware despite the name), same convention used elsewhere in this codebase.
    private static readonly TimeZoneInfo EasternZone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
    private static bool IsAtOrAfterMarketOpen(DateTime utcTime)
    {
        var eastern = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcTime, DateTimeKind.Utc), EasternZone);
        return eastern.TimeOfDay >= new TimeSpan(9, 30, 0);
    }

    // A row's tradable bid is the Call Bid for CALL rows and the Put Bid for PUT rows.
    // A zero (or missing) bid means the option is illiquid — its Strike button must be disabled.
    private static bool IsRowBidZero(DataGridViewRow row, string callBidColName, string putBidColName)
    {
        var bidColName = row.Tag?.ToString() == "PUT" ? putBidColName : callBidColName;
        var bidStr = row.Cells[bidColName].Value?.ToString();
        return !decimal.TryParse(bidStr, out var bid) || bid == 0m;
    }

    // Guards the Strike button on the tradable (current-expiration) grid: blocks the trade if
    // the option is illiquid (bid = 0), or there's no room for even 1 contract at the current
    // Position Size (Conts = 0) — either makes clicking Strike a guaranteed-bad trade. The
    // spread-too-wide (Sprd >= 6) check was removed per explicit request.
    private static bool IsRowTradeBlocked(DataGridViewRow row, string callBidColName, string putBidColName, string contractsColName = "colContracts")
    {
        // A frozen chain would price the trade with a stale ask — no new trades until it recovers.
        if (ChainStale) return true;

        if (IsRowBidZero(row, callBidColName, putBidColName)) return true;

        if (!decimal.TryParse(row.Cells[contractsColName].Value?.ToString(), out var contracts) || contracts == 0) return true;

        return false;
    }

    private void DgvQuotes_CellPainting(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0) return;
        if (e.ColumnIndex != dgvQuotes.Columns["colStrikePrice"].Index) return;

        var val     = e.Value?.ToString();
        var row     = dgvQuotes.Rows[e.RowIndex];
        var rowType = row.Tag?.ToString();
        var disabled = IsRowTradeBlocked(row, "colCallBid", "colPutBid");

        // Paint default background
        e.PaintBackground(e.ClipBounds, true);

        if (!string.IsNullOrEmpty(val))
        {
            var btnColor = disabled ? Color.LightGray : (rowType == "PUT" ? Color.Red : Color.DarkGreen);
            var textColor = disabled ? Color.Gray : Color.White;
            var btnRect  = Rectangle.Inflate(e.CellBounds, -3, -3);

            using var fillBrush = new SolidBrush(btnColor);
            using var borderPen = new Pen(ControlPaint.Dark(btnColor, 0.2f));
            using var textFont  = new Font(dgvQuotes.Font, FontStyle.Bold);

            e.Graphics!.FillRectangle(fillBrush, btnRect);
            e.Graphics.DrawRectangle(borderPen, btnRect);

            TextRenderer.DrawText(
                e.Graphics, val, textFont, btnRect, textColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }

        e.Handled = true;
    }

    private void DgvQuotes_CellClick(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0 || e.ColumnIndex != dgvQuotes.Columns["colStrikePrice"].Index) return;

        // Read-and-reset FIRST, before anything else — see _pendingTradeSendToApi's comment. A
        // real user click on this grid (not via TriggerQuoteStrikeClick) never touches the field,
        // so it's always still true here, same as before this feature existed.
        var sendToApi = _pendingTradeSendToApi;
        _pendingTradeSendToApi = true;
        var chartsOverride = _chartsTabTradeOverride;
        _chartsTabTradeOverride = null;
        var chartsIsSimulation = _chartsTabTradeIsSimulation;
        _chartsTabTradeIsSimulation = false;
        _lastTradeOpenFromChartsTab = chartsIsSimulation || chartsOverride.HasValue;

        // Block clicks on illiquid/unsafe options (bid = 0, spread too wide, or 0 contracts)
        if (ChainStale) LogLine($"{DateTime.Now:HH:mm:ss} [Stale] Trade bloqueado: la cadena de opciones está congelada.", Color.Red);
        if (IsRowTradeBlocked(dgvQuotes.Rows[e.RowIndex], "colCallBid", "colPutBid")) return;

        // A click coming from the Charts tab's own Simulation/Demo+Target/Real+Target radios always
        // carries target — bypasses the 4-way Options-Quotes radios below entirely for this one click.
        if (chartsIsSimulation)
        {
            _ = OpenFromChartsTabAsync(() => OpenSimulationTrade(e.RowIndex));
            return;
        }
        if (chartsOverride.HasValue)
        {
            if (chartsOverride.Value)
                _ = OpenFromChartsTabAsync(() => PlaceRealTradeAsync(e.RowIndex, withTarget: true, sendToApi));
            else
                _ = OpenFromChartsTabAsync(() => OpenSimulatedTradeFromRow(dgvQuotes.Rows[e.RowIndex], TodayGridColumns, sendToApi, expDateOverride: null));
            return;
        }

        // rbNoTrade ("No Trade") runs free, no target auto-close; rbNoTradeTarget
        // ("No Trade-Target") is the one that auto-closes at target — swapped 2026-08-03, the
        // wiring had these backwards since rbNoTradeTarget was added.
        if (rbNoTrade.Checked)
            OpenSimulatedTradeNoTarget(e.RowIndex, sendToApi);
        else if (rbTrade.Checked)
            _ = PlaceRealTradeAsync(e.RowIndex, withTarget: false, sendToApi);
        else if (rbTradeTarget.Checked)
            _ = PlaceRealTradeAsync(e.RowIndex, withTarget: true, sendToApi);
        else if (rbNoTradeTarget.Checked)
            OpenSimulatedTrade(e.RowIndex, sendToApi);
    }

    // Column names differ between dgvQuotes (today's chain) and dgvQuotesNext (next chain, e.g.
    // tomorrow for daily) — this lets the trade-open methods below work against either grid instead
    // of hardcoding dgvQuotes's own column names. See TriggerQuoteStrikeClickNext.
    private readonly record struct OptionsGridColumns(
        string Strike, string Contracts, string Level, string CallBid, string CallAsk, string PutBid, string PutAsk);
    private static readonly OptionsGridColumns TodayGridColumns = new(
        "colStrikePrice", "colContracts", "colLevel", "colCallBid", "colCallAsk", "colPutBid", "colPutAsk");
    private static readonly OptionsGridColumns NextGridColumns = new(
        "colStrikePriceNext", "colContractsNext", "colLevelNext", "colCallBidNext", "colCallAskNext", "colPutBidNext", "colPutAskNext");

    private async void OpenSimulatedTrade(int rowIndex, bool sendToApi = true) =>
        await OpenSimulatedTradeFromRow(dgvQuotes.Rows[rowIndex], TodayGridColumns, sendToApi, expDateOverride: null);

    // "Simulation" (Charts tab only) — same target/PnL behavior as a Demo trade (auto-closes at
    // target), but never touches TradeHistoryStore/OpenTradesStore/screenshots. Never sends to the
    // API (sendToApi: false) and passes isSimulation through to RecordEntryAsync so the trade id
    // stays 0 — that alone makes CloseTradeRowAsync's existing tradeId != 0 gates skip
    // OpenTradesStore/CloseTradeInApiAsync automatically. Refuerzo works the same as Demo, per
    // explicit request — see TryCreateReinforcementAsync's own same-kind matching.
    private async Task OpenSimulationTrade(int rowIndex) =>
        await OpenSimulationTradeFromRow(dgvQuotes.Rows[rowIndex], TodayGridColumns, expDateOverride: null);

    private async Task OpenSimulationTradeFromRow(DataGridViewRow row, OptionsGridColumns cols, DateOnly? expDateOverride)
    {
        var rowType   = row.Tag?.ToString() ?? "CALL";
        var strike    = row.Cells[cols.Strike].Value?.ToString() ?? string.Empty;
        var contracts = row.Cells[cols.Contracts].Value?.ToString() ?? "0";
        var level     = row.Cells[cols.Level].Value?.ToString() ?? string.Empty;
        var symbol    = _selectedTicker?.Symbol ?? "UNK";

        var (bid, ask) = ReadRowBidAsk(row, rowType, cols);
        if (ask <= 0) return;
        contracts = GetContractsValue(ask, BalanceMode.Demo);

        var (_, newRow) = await RecordEntryAsync(symbol, rowType, strike, level, bid, ask, contracts, "Trade Simulation", isDemo: true,
            suppressAutoClose: false, sendToApi: false, expDateOverride: expDateOverride, isSimulation: true);
        await TryCreateReinforcementAsync(newRow, symbol, rowType, strike, suppressAutoClose: false, sendToApi: false, expDateOverride, isSimulation: true);
    }

    private async Task OpenSimulatedTradeFromRow(DataGridViewRow row, OptionsGridColumns cols, bool sendToApi, DateOnly? expDateOverride)
    {
        var rowType   = row.Tag?.ToString() ?? "CALL";
        var strike    = row.Cells[cols.Strike].Value?.ToString() ?? string.Empty;
        var contracts = row.Cells[cols.Contracts].Value?.ToString() ?? "0";
        var level     = row.Cells[cols.Level].Value?.ToString() ?? string.Empty;
        var symbol    = _selectedTicker?.Symbol ?? "UNK";

        var (bid, ask) = ReadRowBidAsk(row, rowType, cols);
        if (ask <= 0) return;
        contracts = GetContractsValue(ask, BalanceMode.Demo);

        var (_, newRow) = await RecordEntryAsync(symbol, rowType, strike, level, bid, ask, contracts, "Trade Manual", isDemo: true, suppressAutoClose: false, sendToApi: sendToApi, expDateOverride: expDateOverride);
        await TryCreateReinforcementAsync(newRow, symbol, rowType, strike, suppressAutoClose: false, sendToApi, expDateOverride);
    }

    // Same as OpenSimulatedTrade, but with suppressAutoClose: true — no target% auto-close, the
    // demo trade just runs until closed manually or auto-closed at 4pm ET if it expires today.
    private async void OpenSimulatedTradeNoTarget(int rowIndex, bool sendToApi = true) =>
        await OpenSimulatedTradeNoTargetFromRow(dgvQuotes.Rows[rowIndex], TodayGridColumns, sendToApi, expDateOverride: null);

    private async Task OpenSimulatedTradeNoTargetFromRow(DataGridViewRow row, OptionsGridColumns cols, bool sendToApi, DateOnly? expDateOverride)
    {
        var rowType   = row.Tag?.ToString() ?? "CALL";
        var strike    = row.Cells[cols.Strike].Value?.ToString() ?? string.Empty;
        var contracts = row.Cells[cols.Contracts].Value?.ToString() ?? "0";
        var level     = row.Cells[cols.Level].Value?.ToString() ?? string.Empty;
        var symbol    = _selectedTicker?.Symbol ?? "UNK";

        var (bid, ask) = ReadRowBidAsk(row, rowType, cols);
        if (ask <= 0) return;
        contracts = GetContractsValue(ask, BalanceMode.Demo);

        var (_, newRow) = await RecordEntryAsync(symbol, rowType, strike, level, bid, ask, contracts, "Trade Manual", isDemo: true, suppressAutoClose: true, sendToApi: sendToApi, expDateOverride: expDateOverride);
        await TryCreateReinforcementAsync(newRow, symbol, rowType, strike, suppressAutoClose: true, sendToApi, expDateOverride);
    }

    // "Refuerzo": if another trade of the SAME kind (Demo or Simulation — see isSimulation) is
    // already open at the same (Type, Strike) and isn't already part of a reinforcement group,
    // average the two into a 3rd row (contracts sum, weighted-average entry price) instead of
    // leaving two independent positions — per explicit request (originally Demo-only, extended to
    // Simulation trades later, same logic). A 3rd trade arriving at a strike that's already part
    // of a group is left alone (no re-averaging), per explicit request ("se ignora por ahora").
    // The averaged row's target% is recalculated fresh from the averaged price (RecordEntryAsync
    // always derives T_Bid from whatever "ask" it's given), and it flows through the exact same
    // live-update/close machinery as any normal row — UpdateTradesPnL/CloseTradeRowAsync need no
    // changes for it to work.
    private async Task TryCreateReinforcementAsync(DataGridViewRow newRow, string symbol, string rowType,
        string strike, bool suppressAutoClose, bool sendToApi, DateOnly? expDateOverride, bool isSimulation = false)
    {
        // Only combine trades of the SAME kind — a Simulation trade reinforcing with a Real/Demo
        // one (or vice versa) would mix real money with a no-op paper position, which makes no
        // sense (and Simulation's tradeId=0/no-API-persistence assumptions don't carry over to a
        // real position anyway).
        var sourceRow = dgvTrades.Rows.Cast<DataGridViewRow>()
            .FirstOrDefault(r => r != newRow
                && r.Tag is TradeRowTag { ReinforcementGroupId: null }
                && string.IsNullOrEmpty(r.Cells["colTradeExitTime"].Value?.ToString())
                && r.Cells["colTradeType"].Value?.ToString() == rowType
                && r.Cells["colTradeStrike"].Value?.ToString() == strike
                && string.Equals(r.Cells["colTradeDemoReal"].Value?.ToString(), "Simulation", StringComparison.OrdinalIgnoreCase) == isSimulation);
        if (sourceRow == null) return;
        var sourceTradeId = (sourceRow.Tag as TradeRowTag)?.TradeId ?? 0;
        var newTradeId    = (newRow.Tag as TradeRowTag)?.TradeId ?? 0;

        int.TryParse(sourceRow.Cells["colTradeContracts"].Value?.ToString(), out var c1);
        decimal.TryParse(sourceRow.Cells["colTradeEntryPrice"].Value?.ToString(), out var p1);
        int.TryParse(newRow.Cells["colTradeContracts"].Value?.ToString(), out var c2);
        decimal.TryParse(newRow.Cells["colTradeEntryPrice"].Value?.ToString(), out var p2);
        if (c1 <= 0 || c2 <= 0) return;

        var combinedContracts = c1 + c2;
        var avgPrice = Math.Round((c1 * p1 + c2 * p2) / combinedContracts, 2);
        decimal.TryParse(sourceRow.Cells["colTradeBid"].Value?.ToString(), out var bid);

        var (reinforcementId, reinforcementRow) = await RecordEntryAsync(
            symbol, rowType, strike, "0", bid, avgPrice, combinedContracts.ToString(), "Trade Refuerzo",
            isDemo: true, suppressAutoClose: suppressAutoClose, sendToApi: isSimulation ? false : sendToApi,
            expDateOverride: expDateOverride, isSimulation: isSimulation);

        if (reinforcementRow.Tag is TradeRowTag rTag)
        {
            var srcTag = sourceRow.Tag as TradeRowTag; // the first leg's Open projection and pretend trades go to the combined row (the legs do not write them)
            reinforcementRow.Tag = rTag with { ReinforcementGroupId = reinforcementId, IsReinforcementResult = true, ProjectionMd = srcTag?.ProjectionMd, RangeTrades = srcTag?.RangeTrades };
        }
        // The 2 original legs stop auto-closing on their OWN (now-stale) target once they're part
        // of a group — per explicit request, only the combined reinforcement row's target drives
        // the auto-close from here on (UpdateTradesPnL already skips SuppressAutoClose rows). They
        // keep running (still get live C_Bid/PnL updates) and still close manually/together with
        // the group when the reinforcement row itself hits target — see UpdateTradesPnL's own
        // group-close comment. PnL_Target cleared to blank to match every other suppressed row.
        if (sourceRow.Tag is TradeRowTag sTag)
            sourceRow.Tag = sTag with { ReinforcementGroupId = reinforcementId, SuppressAutoClose = true };
        if (newRow.Tag is TradeRowTag nTag)
            newRow.Tag = nTag with { ReinforcementGroupId = reinforcementId, SuppressAutoClose = true };
        sourceRow.Cells["colTradePnLTarget"].Value = string.Empty;
        newRow.Cells["colTradePnLTarget"].Value     = string.Empty;

        // Note in trade_history.json (and, via CloseTradeRowAsync -> DailyTradeLogWriter, the
        // Obsidian .md log at close time) that this trade is a Refuerzo result, and which 2 trades
        // it combines — the API send is bypassed right now (see SaveTradeToApiAsync), so this only
        // ever reaches the local store, same as every other trade at the moment.
        if (reinforcementId != 0)
            TradeHistoryStore.MarkReinforcement(reinforcementId, $"{sourceTradeId},{newTradeId}");

        sourceRow.DefaultCellStyle.BackColor        = ReinforcementRowColor;
        newRow.DefaultCellStyle.BackColor           = ReinforcementRowColor;
        reinforcementRow.DefaultCellStyle.BackColor = ReinforcementRowColor;

        LogLine($"{DateTime.Now:HH:mm:ss} [Refuerzo] {symbol} {rowType} @ {strike}: {c1}@{p1:F2} + {c2}@{p2:F2} -> {combinedContracts}@{avgPrice:F2} (TradeId {reinforcementId})", Color.Khaki);

        // No 2nd green Stk line on top of the first (markStrike dedupes by strike) — an "R" on the
        // existing one marks that a Refuerzo happened there, per explicit request.
        if (decimal.TryParse(strike, out var reinforcedStrike))
        {
            if (_liveChartForms.TryGetValue(symbol, out var chartFormReinforced) && !chartFormReinforced.IsDisposed)
                await chartFormReinforced.MarkReinforcementOnOvernightChartAsync(reinforcedStrike);
            if (_chartsTabForm != null && _chartsTabForm.Symbol == symbol)
                await _chartsTabForm.MarkReinforcementOnRthChartAsync(reinforcedStrike);
        }
    }

    private static (decimal bid, decimal ask) ReadRowBidAsk(DataGridViewRow row, string rowType, OptionsGridColumns cols)
    {
        decimal bid, ask;
        if (rowType == "CALL")
        {
            decimal.TryParse(row.Cells[cols.CallBid].Value?.ToString(), out bid);
            decimal.TryParse(row.Cells[cols.CallAsk].Value?.ToString(), out ask);
        }
        else
        {
            decimal.TryParse(row.Cells[cols.PutBid].Value?.ToString(), out bid);
            decimal.TryParse(row.Cells[cols.PutAsk].Value?.ToString(), out ask);
        }
        return (bid, ask);
    }

    // Records an opened position in the Trades grid + backend API + local persistence + entry screenshot.
    // Shared by simulated trades and real (broker) trades. Returns the API trade id and the new grid row.
    // The trades of the grid (Demo, Real and Simulation; open or closed) of this symbol, for the strike graphs: entry and exit as seconds of the
    // Eastern day. A Refuerzo's combined result row is left out (its two legs are there).
    internal List<GraphTradeMark> GetTradeMarks(string symbol)
    {
        var marks = new List<GraphTradeMark>();
        if (_selectedTicker == null || _selectedTicker.Symbol != symbol) return marks;
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        foreach (DataGridViewRow row in dgvTrades.Rows)
        {
            try
            {
                if (row.Tag is not TradeRowTag tag || tag.IsReinforcementResult) continue;
                var type = row.Cells["colTradeType"].Value?.ToString();
                if (!decimal.TryParse(row.Cells["colTradeStrike"].Value?.ToString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var strike)) continue;
                var entryEt = TimeZoneInfo.ConvertTime(tag.EntryTime, eastern);
                int? exitSec = null;
                if (TimeSpan.TryParse(row.Cells["colTradeExitTime"].Value?.ToString(), out var exitClock))
                {
                    var exitLocal = tag.EntryTime.Date + exitClock;
                    if (exitLocal >= tag.EntryTime) exitSec = (int)TimeZoneInfo.ConvertTime(exitLocal, eastern).TimeOfDay.TotalSeconds;
                }
                marks.Add(new GraphTradeMark(string.Equals(type, "CALL", StringComparison.OrdinalIgnoreCase), strike, (int)entryEt.TimeOfDay.TotalSeconds, exitSec,
                    tag.ExpirationDate == default ? null : tag.ExpirationDate));
            }
            catch { /* a row that cannot be read is left out */ }
        }
        return marks;
    }

    // Open projection table and pretend trades of a trade's note; nothing when the Charts tab is not on this symbol. Never throws.
    private (string? ProjectionMd, List<PretendTrade>? Trades) BuildNoteOpenInfo(string symbol, string rowType, string strike, decimal bid, decimal ask,
        string contracts, DateTime entryTime)
    {
        if (_chartsTabForm == null || _chartsTabForm.Symbol != symbol
            || !decimal.TryParse(strike, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var infoStrike))
            return (null, null);
        int.TryParse(contracts, out var infoContracts);
        var (projection, trades) = _chartsTabForm.BuildDemoOpenInfo(rowType.ToUpperInvariant(), infoStrike, ask, bid, infoContracts, entryTime);
        return (projection, trades);
    }

    private async Task<(int TradeId, DataGridViewRow Row)> RecordEntryAsync(string symbol, string rowType, string strike, string level,
        decimal bid, decimal ask, string contracts, string entryLabel, bool isDemo, bool suppressAutoClose = false,
        string? accountHash = null, string? occSymbol = null, int quantity = 0, decimal? overrideTargetPct = null, bool sendToApi = true,
        DateOnly? expDateOverride = null, bool isSimulation = false, (string? ProjectionMd, List<PretendTrade>? Trades)? noteInfo = null)
    {
        decimal targetPct;
        if (overrideTargetPct.HasValue) targetPct = overrideTargetPct.Value;
        else decimal.TryParse(TargetSettingsStore.Load(), out targetPct);
        var tBid      = Math.Round(ask * (1 + targetPct / 100m) + TargetCommissionPerContract, 2);
        var entryStr  = ask.ToString("F2");
        var entryTime = DateTime.Now;
        var now       = entryTime.ToString("HH:mm:ss");

        // Any trade opened without a target (suppressAutoClose — demo "No Trade" or real "Trade")
        // runs free until manually closed; the target% never drives anything for it, so leave
        // PnL_Target blank instead of showing a number that looks like it's in effect. "No
        // Trade-Target" and "Trade-Target" (both suppressAutoClose: false) keep showing it.
        var pnlTargetCell = suppressAutoClose ? string.Empty : targetPct.ToString("F0");

        RemoveBlankPlaceholderRows(dgvTrades);

        dgvTrades.Rows.Add(
            now, rowType, strike,
            bid.ToString("F2"), ask.ToString("F2"), contracts,
            entryStr, bid.ToString("F2"), tBid.ToString("F2"),
            "0.00", "0.00", pnlTargetCell,
            string.Empty, "Close");

        var newRow = dgvTrades.Rows[dgvTrades.Rows.Count - 1];
        newRow.Cells["colTradeEntryPrice"].Style.ForeColor = Color.DodgerBlue;
        newRow.Cells["colTradeCBid"].Style.ForeColor       = Color.Orange;
        newRow.Cells["colTradeCBid"].Style.Font            = new Font(dgvTrades.Font, FontStyle.Bold);
        newRow.Cells["colTradeTBid"].Style.ForeColor       = Color.LimeGreen;
        SetTradeTypeColor(newRow, rowType);
        if (decimal.TryParse(strike, out var strikeForMoneyness))
            SetMoneyness(newRow, rowType, strikeForMoneyness, _lastSpotPrice);
        newRow.Cells["colTradeDemoReal"].Value = isSimulation ? "Simulation" : (isDemo ? "Demo" : "Real");

        // PnL from the very first moment: entry is the ask, the exit value is the bid, so a new trade starts at the spread (negative),
        // not at 0.00 until the next poll (UpdateTradesPnL, same formula). Min starts there too. Closing is still decided only by the polls.
        if (decimal.TryParse(contracts, out var initContracts) && ask > 0)
        {
            var initPnl = Math.Round((bid - ask) * initContracts * 100, 2);
            var initPct = Math.Round((bid - ask) / ask * 100, 1);
            newRow.Cells["colTradePnL"].Value        = initPnl.ToString("F2");
            newRow.Cells["colTradePnLPercent"].Value = initPct.ToString("F1");
            newRow.Cells["colTradePnL"].Style.ForeColor        = initPnl >= 0 ? Color.Green : Color.Red;
            newRow.Cells["colTradePnLPercent"].Style.ForeColor = initPct >= 0 ? Color.DarkGreen : Color.Red;
            newRow.Cells["colTradePnLPercent"].Style.Font      = new Font(dgvTrades.Font, FontStyle.Bold);
            UpdatePnLMinMax(newRow, initPct, now);
        }

        // Pin this strike so it keeps showing in dgvQuotes for the rest of the session, regardless
        // of the "Counts"/"In Range" filter or OTM/ITM — same mechanism DgvTrades_CellClick already
        // triggers manually on an existing trade's Strike cell, now applied automatically the
        // moment ANY trade opens (demo/real/simulation, from either options grid), per explicit
        // request ("no se queda el strike mostrado... cuando se crea un trade").
        ForceStrikeInQuotesGrid(newRow);

        // Per explicit request: a strike opened from the Charts tab's own options grid stays
        // highlighted there (gray/light-green row) for the rest of the session, even after this
        // trade closes — see _chartsTabHighlightedStrikes' own comment. Read-and-reset, same
        // pattern as the other Charts-tab-origin flags above.
        var openedFromChartsTab = _lastTradeOpenFromChartsTab; // read before the reset below: the Open projection / pretend trades are for trades opened from this tab
        if (_lastTradeOpenFromChartsTab && strikeForMoneyness > 0)
        {
            var highlightExpiration = expDateOverride ?? ExpirationDateResolver.Resolve(_selectedTicker?.ExpDate ?? string.Empty);
            _chartsTabHighlightedStrikes.Add((rowType.ToUpperInvariant(), strikeForMoneyness, highlightExpiration));
        }
        _lastTradeOpenFromChartsTab = false;

        // Premium = riesgo máximo de la posición = precio de entrada * 100 (por contrato) *
        // cantidad de contratos. "ask" ya es el valor usado como EntryPrice acá mismo (ver
        // entryStr abajo) tanto para demo como para real — el real recibe su propio log aparte
        // cuando se confirma el fill ("Real EntryPrice confirmed"), esto es solo el de apertura.
        decimal.TryParse(contracts, out var contractsForPremium);
        var premium = ask * 100 * contractsForPremium;
        // Live websocket price at click time (see WireLiveSpotTracking) — the real spot the trade
        // was opened against, not the last ~6s poll (_lastSpotPrice), per explicit request. Also
        // reused below for the white/yellow entry-spot marker line.
        var entrySpot = _lastLiveSpotPrice ?? _lastSpotPrice;
        decimal? tradeStrike = decimal.TryParse(strike, out var tradeStrikeParsed) ? tradeStrikeParsed : null;
        // Trades opened from the Charts tab, Demo / Simulation / Real (not a Refuerzo's combined row — that one takes them from its source leg):
        // the Open projection table (with the pending P-Line) and the pretend trades, both for the markdown note.
        // Built HERE, before DoEvents / any await: a poll landing meanwhile would give the other strikes newer quotes than the clicked one.
        // A Real trade brings them already built (noteInfo): taken before the order was sent, so they match the clicked Bid / Ask.
        var (projectionMd, rangeTrades) = noteInfo
            ?? (openedFromChartsTab && entryLabel != "Trade Refuerzo" ? BuildNoteOpenInfo(symbol, rowType, strike, bid, ask, contracts, entryTime) : (null, null));
        LogLine($"{now} {entryLabel} ({rowType})  SpotPrice: {entrySpot:F2}  StrikePrice: {strike}  Ask: {ask:F2}  Contracts: {contracts}  Level: {level}  Premium={premium:F2}", Color.White);
        LogLine($"{now} EntryPrice: {entryStr}", Color.LimeGreen);
        LogLine($"{now} Set Target: {tBid:F2}", Color.Orange);
        System.Windows.Forms.Application.DoEvents();

        int.TryParse(level, out var levelInt);
        int.TryParse(contracts, out var contractsInt);
        // Simulation trades never call SaveTradeToApiAsync at all — no TradeHistoryStore.Add, so
        // the trade never shows up in History. tradeId stays 0, which is the same sentinel the app
        // already uses for "never reached persistence" — CloseTradeRowAsync's existing tradeId != 0
        // gates then skip OpenTradesStore.Remove/CloseTradeInApiAsync automatically, no extra code
        // needed there.
        var tradeId = isSimulation ? 0
            : await SaveTradeToApiAsync(symbol, rowType, strike, ask, contractsInt, levelInt, targetPct, entryTime, isDemo, sendToApi);
        // expDateOverride carries the clicked-tab's own expiration (e.g. "Próxima" tab on the Live
        // Chart's tabbed options grid — see TriggerQuoteStrikeClickNext) instead of always the
        // ticker's default resolved date, so a trade opened for tomorrow's chain is persisted with
        // tomorrow's ExpirationDate, not today's.
        var expDate = expDateOverride ?? ExpirationDateResolver.Resolve(_selectedTicker?.ExpDate ?? string.Empty);
        var entrySpotColor = NextEntrySpotColor();
        // Simulation trades get their own LocalId (their tradeId stays 0, shared by every
        // simulation trade, so it can't identify one in SimulationTradesStore) — see that store's
        // own comment.
        var simulationLocalId = isSimulation ? Guid.NewGuid() : (Guid?)null;
        // Screenshot of the symbol's external screen region at the moment of the Open (null without saved coordinates).
        var openExtPath = await ExternalScreenCapture.CaptureForTradeAsync(symbol, rowType, "OpenExt");
        newRow.Tag = new TradeRowTag(tradeId, entryTime, suppressAutoClose, accountHash, occSymbol, quantity,
            ExpirationDate: expDate, EntrySpotPrice: entrySpot, EntrySpotColor: entrySpotColor,
            LocalId: simulationLocalId, EntryExtImagePath: openExtPath, ProjectionMd: projectionMd, RangeTrades: rangeTrades,
            FromChartsTab: _chartsOpenScope.Value);
        PadWithBlankRows(dgvTrades, 4);

        if (!isSimulation)
            OpenTradesStore.Add(new PersistedTrade(
                TradeId:        tradeId,
                Symbol:         symbol,
                OptionType:     rowType,
                StrikePrice:    strike,
                EntryPrice:     ask,
                Contracts:      contracts,
                EntryTime:      entryTime,
                ExpirationDate: expDate,
                Level:          level,
                PnlTarget:      targetPct.ToString("F0"),
                EntrySpotPrice: entrySpot,
                IsDemo:         isDemo,
                EntrySpotColor: entrySpotColor,
                EntryExtImagePath: openExtPath,
                FromChartsTab: _chartsOpenScope.Value));
        else
            // Per explicit request: unlike Real/Demo trades, "Trade Simulation" trades still
            // don't touch TradeHistoryStore/the API/screenshots — but DO persist locally now, so
            // one still open at end of day (not expired) reappears tomorrow when the symbol is
            // reselected, same as Real/Demo (see RestoreOpenTrades).
            SimulationTradesStore.Add(new PersistedSimulationTrade(
                LocalId:        simulationLocalId!.Value,
                Symbol:         symbol,
                OptionType:     rowType,
                StrikePrice:    strike,
                EntryPrice:     ask,
                Contracts:      contracts,
                EntryTime:      entryTime,
                ExpirationDate: expDate,
                Level:          level,
                PnlTarget:      targetPct.ToString("F0"),
                EntrySpotPrice: entrySpot,
                EntrySpotColor: entrySpotColor));

        // Green "Stk=xxx" line — panel 3 (15m RTH+Overnight) only — demo and real trades both flow
        // through here. Awaited (with a repaint delay) BEFORE the entry snapshot below, same
        // pattern as the close flow's ΔS marker — otherwise the snapshot capture/upload can win the
        // race against WebView2's JS round-trip and get uploaded to S3 (and from there into the
        // Obsidian daily note) without the line ever having been drawn on it.
        if (decimal.TryParse(strike, out var strikeVal) && _liveChartForms.TryGetValue(symbol, out var chartFormForStrike) && !chartFormForStrike.IsDisposed)
        {
            await chartFormForStrike.MarkStrikeOnOvernightChartAsync(strikeVal, isSimulation ? "#ffa500" : null); // simulation: orange; Demo / Real: green
            await chartFormForStrike.MarkEntrySpotOnOvernightChartAsync(entrySpot, entrySpotColor, isCall: rowType.Equals("CALL", StringComparison.OrdinalIgnoreCase), pairId: entryTime.Ticks.ToString(), strike: tradeStrike);
            await Task.Delay(100); // let the WebView2 repaint before capturing it
        }

        // Same white entry-spot line on the Charts tab's own panel 2 (15m RTH) — per explicit
        // request; this tab is a separate TwoPanelChartsControl Form1 never fed a live trade-open
        // marker into before (only the popup Live Chart window got one, above).
        if (_chartsTabForm != null && _chartsTabForm.Symbol == symbol)
        {
            await _chartsTabForm.ClearClosedTradeMarksOnRthChartAsync(); // before the new marks: panel 2 loses the closed trades' ones
            if (decimal.TryParse(strike, out var strikeValForChartsTab))
            {
                var lineColor = isSimulation ? "#ffa500" : null; // simulation: orange; Demo / Real: green
                await _chartsTabForm.MarkStrikeOnRthChartAsync(strikeValForChartsTab, color: lineColor);
                // the other strikes of its range (pretend trades): dashed, visual information that stays after the close; the real trade is the solid line
                if (entryLabel != "Trade Refuerzo" && rangeTrades != null)
                    foreach (var rt in rangeTrades.Where(x => !x.IsClicked))
                        await _chartsTabForm.MarkStrikeOnRthChartAsync(rt.Strike, dashed: true, color: lineColor);
            }
            await _chartsTabForm.MarkEntrySpotOnRthChartAsync(entrySpot, entrySpotColor, isCall: rowType.Equals("CALL", StringComparison.OrdinalIgnoreCase), pairId: entryTime.Ticks.ToString(), strike: tradeStrike);
            // RTH_PriceAction note: the Open of this trade (a Refuerzo's combined row is not a new open — its 2nd leg already was).
            if (entryLabel != "Trade Refuerzo")
            {
                _chartsTabForm.RecordTradeInPriceAction(isOpen: true, entryTime);
                if (!isSimulation) _chartsTabForm.NoteTradeForOneMinute(isOpen: true, entryTime, rowType, strike); // 1-minute note: Demo / Real only
                // The pictures of the trade's own Demo / Real note; kept on the row until the Close writes the entry.
                if (!isSimulation && newRow.Tag is TradeRowTag { FromChartsTab: true })
                {
                    var (noteChart, noteGrid) = await _chartsTabForm.CaptureTradeNoteImagesAsync(!isDemo, entryTime, "open");
                    if (newRow.Tag is TradeRowTag current) newRow.Tag = current with { NoteOpenChart = noteChart, NoteOpenGrid = noteGrid };
                }
            }
        }

        if (!isSimulation)
            _ = UploadEntryChartSnapshotAsync(symbol, rowType, tradeId, now);
        else
        {
            // Simulation trades still skip the S3 upload (see UploadEntryChartSnapshotAsync's own
            // comment), but the entry image is kept locally on the row's tag — per explicit
            // request, a same-day 0DTE simulation trade that expires unattended pushes BOTH the
            // entry and close snapshots to Telegram (see CloseTradeRowAsync), and needs this one.
            var entryImagePath = await SaveTradeChartSnapshotAsync(symbol, rowType, "Entry");
            if (newRow.Tag is TradeRowTag tagWithEntryImage)
                newRow.Tag = tagWithEntryImage with { EntryImagePath = entryImagePath };
        }

        OnTradesUpdatedEvent?.Invoke(symbol);
        UpdatePollingCadence(); // a trade opened after 11 AM: poll at the textbox rhythm again
        return (tradeId, newRow);
    }

    // ----- Real broker order execution (Schwab) -----

    private async Task OnSchwabTokenRenewed(string newAccess, DateTime newExpires)
    {
        var current = SchwabTokenStore.Load();
        if (current == null) return;
        var updated = current with { AccessToken = newAccess, AccessTokenExpiresAt = newExpires };
        SchwabTokenStore.Save(updated);
        if (IsHandleCreated)
            Invoke(() =>
            {
                lblTokenStatus.Text = $"Token renewed — expires {newExpires.ToLocalTime():HH:mm:ss}";
                lblTokenStatus.ForeColor = Color.Green;
            });
    }

    // Resolves the trading service for whichever broker is selected in Settings. IBKR/ETrade
    // are recognized brokers (BrokerName enum) but have no implementation yet — selecting them
    // throws a clear error instead of silently falling back to Schwab.
    private ITradingService CreateTradingService()
    {
        var broker = BrokerSettingsStore.Load();
        return broker switch
        {
            BrokerName.Schwab => CreateSchwabTradingService(),
            _ => throw new NotSupportedException($"Broker '{broker}' is not implemented yet. Select Charles Schwab in Settings.")
        };
    }

    // Which instance on THIS machine is allowed to actually call Schwab to renew the access
    // token — every other instance just re-reads whatever this one last wrote to
    // SchwabTokenStore (local %AppData% file, never shared over the network — each PC keeps and
    // renews its own copy of the same refresh token, which gets copied over manually about once
    // a week). Two cases:
    //   - This PC hosts the real streaming connection (_isWebSocketHub) — the hub instance is
    //     also the token authority, same as before.
    //   - This PC is a pure remote client of another PC's hub (Hub Host configured) — it never
    //     contends for the streaming port, so _isWebSocketHub is always false here. Falls back to
    //     IsPrimaryTickerInstance() (first ticker in this PC's own TickerSettingsStore) instead,
    //     so exactly one instance on this PC is still designated.
    // The Hub Host gate matters: without it, a PC that DOES host the hub could end up with two
    // simultaneous authorities (the hub winner AND whichever instance happens to be "primary
    // ticker") if they're different processes — racing each other to renew.
    private bool IsTokenAuthority() =>
        _isWebSocketHub || (!string.IsNullOrWhiteSpace(HubHostSettingsStore.Load()) && IsPrimaryTickerInstance());

    private static (string AccessToken, DateTime ExpiresAt) ReloadTokenFromDisk()
    {
        var t = SchwabTokenStore.Load();
        return (t?.AccessToken ?? string.Empty, t?.AccessTokenExpiresAt ?? DateTime.MinValue);
    }

    private SchwabTradingService CreateSchwabTradingService()
    {
        var creds  = SchwabCredentialsStore.Load();
        var tokens = SchwabTokenStore.Load();
        return new SchwabTradingService(
            _marketHttpClient, _schwabAuth,
            creds.ApiKey, creds.ApiSecret,
            tokens?.RefreshToken ?? string.Empty,
            tokens?.AccessToken ?? string.Empty,
            tokens?.AccessTokenExpiresAt ?? DateTime.MinValue,
            OnSchwabTokenRenewed,
            IsTokenAuthority(), ReloadTokenFromDisk);
    }

    // Same broker-dispatch pattern as CreateTradingService, for the market-data (quotes) side.
    private IMarketDataService CreateMarketDataService(bool enableDumps)
    {
        var broker = BrokerSettingsStore.Load();
        return broker switch
        {
            BrokerName.Schwab => CreateSchwabMarketDataService(enableDumps),
            _ => throw new NotSupportedException($"Broker '{broker}' is not implemented yet. Select Charles Schwab in Settings.")
        };
    }

    private SchwabMarketDataService CreateSchwabMarketDataService(bool enableDumps)
    {
        var creds  = SchwabCredentialsStore.Load();
        var tokens = SchwabTokenStore.Load();
        return new SchwabMarketDataService(
            _marketHttpClient, _schwabAuth,
            creds.ApiKey, creds.ApiSecret,
            tokens?.RefreshToken ?? string.Empty,
            tokens?.AccessToken ?? string.Empty,
            tokens?.AccessTokenExpiresAt ?? DateTime.MinValue,
            OnSchwabTokenRenewed, enableDumps,
            IsTokenAuthority(), ReloadTokenFromDisk);
    }

    // allowRefresh defaults to this instance's own IsTokenAuthority() — the one call site in
    // SetUpLiveFeedAsync that wins the streaming port race passes true explicitly (before
    // _isWebSocketHub itself is set, so IsTokenAuthority() can't see it yet); every other caller
    // (client instances that just need a SchwabStreamerClient for REST history fetches) leaves it
    // at the default so they never race the authority to renew the access token themselves.
    private SchwabStreamerClient CreateSchwabStreamerClient(bool? allowRefresh = null)
    {
        var creds  = SchwabCredentialsStore.Load();
        var tokens = SchwabTokenStore.Load();
        var effectiveAllowRefresh = allowRefresh ?? IsTokenAuthority();
        return new SchwabStreamerClient(
            _marketHttpClient, _schwabAuth,
            creds.ApiKey, creds.ApiSecret,
            tokens?.RefreshToken ?? string.Empty,
            tokens?.AccessToken ?? string.Empty,
            tokens?.AccessTokenExpiresAt ?? DateTime.MinValue,
            OnSchwabTokenRenewed,
            effectiveAllowRefresh, ReloadTokenFromDisk);
    }

    // Opens a live-chart window (candles only, streamed via WebSocket) for the currently
    // selected ticker. Fully separate from the existing polling-based Quotes tab — doesn't touch
    // any of that state. Reuses one shared streaming connection across all 4 tickers.
    private async void BtnLiveChart_Click(object? sender, EventArgs e)
    {
        if (_selectedTicker == null)
        {
            MessageBox.Show("Please select a ticker first.", "No Ticker Selected", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        // Already have a window open for this symbol — just bring it forward instead of
        // touching the streamer again.
        if (_liveChartForms.TryGetValue(_selectedTicker.Symbol, out var existing) && !existing.IsDisposed)
        {
            existing.Activate();
            return;
        }

        var creds = SchwabCredentialsStore.Load();
        if (string.IsNullOrEmpty(creds.ApiKey) || string.IsNullOrEmpty(creds.ApiSecret))
        {
            MessageBox.Show("Schwab API credentials are not configured.", "Missing Credentials", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        try
        {
            await EnsureLiveFeedReadyAsync();
        }
        catch (Exception ex)
        {
            _liveFeedReadyTask = null; // let the next click retry instead of staying stuck on a faulted attempt
            MessageBox.Show($"Could not start live streaming:\n\n{ex.Message}",
                "Live Chart Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        // One window, 3 chart panels side by side (1h / 15m RTH / 15m RTH+Overnight), all fed by
        // _historyClient (REST) + _liveFeed (hub or relay) set up in EnsureLiveFeedReadyAsync.
        var symbol = _selectedTicker.Symbol;
        var multiChartForm = new MultiChartForm(symbol, _historyClient!, _liveFeed!, this);
        multiChartForm.FormClosed += (s, e2) => _liveChartForms.Remove(symbol);
        _liveChartForms[symbol] = multiChartForm;

        // Wire T-Line mirroring onto any DailyChartForm(s) already open for this symbol (opened
        // via THIS form's own "Daily" button, before this live chart existed) — see BtnDaily_Click.
        if (_openDailyChartsBySymbol.TryGetValue(symbol, out var openDailyForms))
            foreach (var dailyForm in openDailyForms.Where(f => !f.IsDisposed))
                multiChartForm.AttachDailyMirroring(dailyForm);

        multiChartForm.Show();
    }

    // ==================================================================================
    // "Charts" tab — panel 1 (1h) + panel 2 (15m RTH) embedded directly in the main form,
    // instead of a separate Live Chart popup window, per explicit request ("estamos pasando la
    // funcionalidad de live chart para main form... por ahora si copias algo de alla para aca, no
    // importa, luego eliminaremos la logica de alla"). Constructs TwoPanelChartsControl directly —
    // a real UserControl, not a nested Form — so keyboard input (e.g. Delete on a selected T-Line)
    // reaches its WebView2 controls correctly, which the previous "embed a whole MultiChartForm
    // with TopLevel=false" hack could not do. No panel 3/side grids ever exist here at all, so
    // there's nothing to hide post-construction anymore.
    // ==================================================================================
    private const int PdfOnCloseSeconds = 15;
    private bool _closePdfRunning, _closePdfDone;

    private TwoPanelChartsControl? _chartsTabForm;
    private Button? _btnChartsConnect;
    private Panel? _chartsHost;
    private Label? _lblChartsPollingTime => _chartsTabForm?.PollingTimeLabel; // under the Charts tab's "Fetch Quotes" button

    // Top-docked strip for the Connect/Disconnect button (always visible, own row — never
    // overlapped by the charts) + a separate Fill-docked host panel dedicated to the embedded
    // MultiChartForm, added once here and left in place — toggling only shows/hides/creates-
    // disposes the chart form inside it, never touches the button's own row.
    //
    // Auto-connects (silently, no click needed) the moment the "Charts" tab is first selected
    // AND a ticker is already chosen — per explicit request ("quiero ver los controles... desde
    // el inicio"): the panels + their full toolbars should already be there, not gated behind a
    // manual click. The button stays as a manual Connect (if no ticker was selected yet when the
    // tab was first opened) / Disconnect (per explicit request, "necesito poder detenerlo").
    private void SetupChartsTab()
    {
        var host = new Panel { Dock = DockStyle.Fill };
        _chartsHost = host;
        tabCharts.Controls.Add(host);

        // No dedicated Top-docked strip for this button anymore — that reserved its own band above
        // the chart toolbar (Rect...BB edges), leaving a visible gap between the tab strip and the
        // charts' own controls. Floats instead (no Dock, Anchor Top|Right, added AFTER host so it
        // paints in front of it) directly over the top-right corner, letting the chart toolbar sit
        // flush against the tab strip with nothing reserved above it, per explicit request.
        var btn = new Button { Text = "Connect", Size = new Size(100, 28) };
        btn.Click += (s, e) => _ = ConnectChartsTabAsync();
        btn.Anchor = AnchorStyles.Top | AnchorStyles.Right;

        // "Start Polling" / "Stop Polling" lives here, under Connect / Disconnect (moved from the Options Quotes tab, per explicit
        // request). Same control, so its click, text and color keep working as before.
        var polling = btnStartPolling;
        polling.Parent?.Controls.Remove(polling);
        polling.Size = new Size(btn.Width, 22); // a bit lower than Connect, so it covers less of the chart area
        polling.Anchor = AnchorStyles.Top | AnchorStyles.Right;

        void RepositionChartsConnectButton()
        {
            btn.Location = new Point(tabCharts.ClientSize.Width - btn.Width - 8, 3);
            polling.Location = new Point(btn.Left, btn.Bottom + 3);
        }
        RepositionChartsConnectButton();
        tabCharts.Resize += (s, e) => RepositionChartsConnectButton();
        tabCharts.Controls.Add(btn);
        tabCharts.Controls.Add(polling);
        btn.BringToFront();
        polling.BringToFront();
        _btnChartsConnect = btn;

        tabControl.SelectedIndexChanged += (s, e) =>
        {
            if (tabControl.SelectedTab == tabCharts && _chartsTabForm == null && _selectedTicker != null)
                _ = ConnectChartsTabAsync();
        };
    }

    private async Task ConnectChartsTabAsync()
    {
        // Already connected — a manual click here means "Disconnect": tear down and go back to
        // the button (auto-connect above only fires while _chartsTabForm is still null).
        if (_chartsTabForm != null)
        {
            DetachStkControls();
            _chartsHost!.Controls.Remove(_chartsTabForm);
            _chartsTabForm.Dispose();
            _chartsTabForm = null;
            _btnChartsConnect!.Text = "Connect";
            return;
        }

        if (_selectedTicker == null)
        {
            MessageBox.Show("Please select a ticker first.", "No Ticker Selected", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var creds = SchwabCredentialsStore.Load();
        if (string.IsNullOrEmpty(creds.ApiKey) || string.IsNullOrEmpty(creds.ApiSecret))
        {
            MessageBox.Show("Schwab API credentials are not configured.", "Missing Credentials", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        try
        {
            await EnsureLiveFeedReadyAsync();
        }
        catch (Exception ex)
        {
            _liveFeedReadyTask = null;
            MessageBox.Show($"Could not start live streaming:\n\n{ex.Message}",
                "Live Chart Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        try
        {
            var symbol = _selectedTicker.Symbol;
            var chartsControl = new TwoPanelChartsControl(symbol, _historyClient!, _liveFeed!, this, stkControlsInToolbar: false)
            {
                Dock = DockStyle.Fill
            };
            _chartsTabForm = chartsControl;
            _chartsHost!.Controls.Add(chartsControl);
            chartsControl.PollingTimeLabel.Text = lblLastUpdate.Text; // the last fetch, without waiting for the next one
            if (ChainStale) chartsControl.PollingTimeLabel.ForeColor = Color.Red;
            ShowOfflineState(); // connected while the internet is down
            AttachStkControls(chartsControl); // Stk Call / Stk Put / Reset Stk / ΔSpot live in the Settings tab

            // Currently-open trades (Real/Demo/Simulation) for this symbol never got their
            // strike/entry-spot markers drawn on THIS control — RecordEntryAsync only draws them
            // if the Charts tab was already connected at the moment the trade opened, and
            // RestoreOpenTrades/RestoreOpenSimulationTrades don't touch any chart at all. Catch up
            // now that the panels actually exist, per explicit request ("que se vea en tab charts").
            _ = RemarkOpenTradesOnChartsTabAsync(chartsControl, symbol);

            _btnChartsConnect!.Text = "Disconnect";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not open the embedded charts:\n\n{ex}",
                "Charts Tab Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // See ConnectChartsTabAsync's call site above. Only rows still open (no ExitTime) for this
    // symbol — a closed trade's marker was already drawn (or missed) at the time it actually
    // closed, nothing to catch up there.
    private async Task RemarkOpenTradesOnChartsTabAsync(TwoPanelChartsControl chartsControl, string symbol)
    {
        var openRows = dgvTrades.Rows.Cast<DataGridViewRow>()
            .Where(r => r.Tag is TradeRowTag && string.IsNullOrEmpty(r.Cells["colTradeExitTime"].Value?.ToString()))
            .ToList();

        foreach (var row in openRows)
        {
            if (row.Tag is not TradeRowTag tag) continue;
            if (!decimal.TryParse(row.Cells["colTradeStrike"].Value?.ToString(), out var strike)) continue;

            await chartsControl.MarkStrikeOnRthChartAsync(strike, color: string.Equals(row.Cells["colTradeDemoReal"].Value?.ToString(), "Simulation", StringComparison.OrdinalIgnoreCase) ? "#ffa500" : null);
            if (tag.EntrySpotPrice > 0)
                await chartsControl.MarkEntrySpotOnRthChartAsync(tag.EntrySpotPrice, tag.EntrySpotColor,
                    isCall: string.Equals(row.Cells["colTradeType"].Value?.ToString(), "CALL", StringComparison.OrdinalIgnoreCase),
                    pairId: tag.EntryTime.Ticks.ToString(), strike: strike);
        }
    }

    // The "ETFs" button of a ToS Imagen window: the SPY / QQQ / IWM / DIA ToS Imagen window (one; a second click brings it up).
    internal async void ShowEtfTosImages(Func<Task<double?>>? barSpacing = null)
    {
        try
        {
            if (_etfTosImagesForm is not { IsDisposed: false })
            {
                await EnsureLiveFeedReadyAsync();
                if (_etfTosImagesForm is not { IsDisposed: false }) // a second click while the connection was awaited
                {
                    _etfTosImagesForm = new EtfTosImagesForm(_historyClient!, _liveFeed!);
                    _etfTosImagesForm.BarSpacing = barSpacing;
                    // the price action note adds the Block Mov charts under the four ETFs, when that window is open
                    _etfTosImagesForm.BlockImage = async () => _fourEtfChartsForm is { IsDisposed: false } block ? await block.CaptureChartsPngAsync() : null;
                    WindowPlacement.Remember(_etfTosImagesForm, "etf_tos_window"); // a new key: the maximized one saved before is not taken
                    _etfTosImagesForm.Show();
                    return;
                }
            }
            if (barSpacing != null) _etfTosImagesForm.BarSpacing = barSpacing; // the panel 2 that asked last
            if (_etfTosImagesForm.WindowState == FormWindowState.Minimized) _etfTosImagesForm.WindowState = FormWindowState.Normal;
            _etfTosImagesForm.Activate();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"No se pudo abrir ToS Imagen ETFs:\n\n{ex.Message}", "ToS Imagen", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // Opens the single "1h Charts — SPY/QQQ/DIA/IWM" window (no per-ticker selection needed —
    // always the same 4 symbols). Same shared-streamer setup as BtnLiveChart_Click.
    private async void BtnFourEtfCharts_Click(object? sender, EventArgs e)
    {
        if (_fourEtfChartsForm is { IsDisposed: false })
        {
            _fourEtfChartsForm.Activate();
            return;
        }

        var creds = SchwabCredentialsStore.Load();
        if (string.IsNullOrEmpty(creds.ApiKey) || string.IsNullOrEmpty(creds.ApiSecret))
        {
            MessageBox.Show("Schwab API credentials are not configured.", "Missing Credentials", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        try
        {
            await EnsureLiveFeedReadyAsync();
        }
        catch (Exception ex)
        {
            _liveFeedReadyTask = null;
            MessageBox.Show($"Could not start live streaming:\n\n{ex.Message}",
                "Live Chart Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        var form = new FourEtfChartsForm(_historyClient!, _liveFeed!, symbol =>
        {
            var today = DateOnly.FromDateTime(DateTime.Now);
            return CreateSchwabMarketDataService(enableDumps: false).GetOptionsChainAsync(symbol, today, today.AddDays(7), 40);
        });
        form.FormClosed += (s, e2) => _fourEtfChartsForm = null;
        _fourEtfChartsForm = form;
        WindowPlacement.Remember(form, "block_mov");
        form.Show();
    }

    // Opens the "Multi-Timeframe Viewer" window — one symbol, 4 charts (5m/15m/1h/4h
    // RTH+Overnight), read-only (no drawing tools/auto-detection). Same shared-streamer setup as
    // BtnLiveChart_Click/BtnFourEtfCharts_Click.
    private async void BtnTimeframeViewer_Click(object? sender, EventArgs e)
    {
        if (_timeframeViewerForm is { IsDisposed: false })
        {
            _timeframeViewerForm.Activate();
            return;
        }

        var creds = SchwabCredentialsStore.Load();
        if (string.IsNullOrEmpty(creds.ApiKey) || string.IsNullOrEmpty(creds.ApiSecret))
        {
            MessageBox.Show("Schwab API credentials are not configured.", "Missing Credentials", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        try
        {
            await EnsureLiveFeedReadyAsync();
        }
        catch (Exception ex)
        {
            _liveFeedReadyTask = null;
            MessageBox.Show($"Could not start live streaming:\n\n{ex.Message}",
                "Live Chart Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        var form = new TimeframeViewerForm(_historyClient!, _liveFeed!, this);
        form.FormClosed += (s, e2) => _timeframeViewerForm = null;
        _timeframeViewerForm = form;
        form.Show();
    }

    // Lets the user configure a REMOTE hub IP (another computer on the LAN running this same app
    // as the hub) so THIS instance connects to it instead of deciding locally. Only takes effect
    // on the next connect (EnsureLiveFeedReadyAsync hasn't run yet, or the app is restarted) —
    // if streaming already started this session under the old setting, it keeps running as-is.
    private void BtnHubHost_Click(object? sender, EventArgs e)
    {
        var current = HubHostSettingsStore.Load();

        using var dialog = new Form
        {
            Text = "Remote Hub Host",
            Width = 380,
            Height = 160,
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
        };
        var lbl = new Label
        {
            Text = "IP de la PC que hace de hub (vacío = esta PC decide sola):",
            Location = new Point(10, 12),
            Size = new Size(350, 32)
        };
        var txt = new TextBox { Text = current, Location = new Point(10, 48), Size = new Size(345, 24) };
        var btnOk = new Button { Text = "Guardar", Location = new Point(190, 82), Size = new Size(80, 28), DialogResult = DialogResult.OK };
        var btnCancel = new Button { Text = "Cancelar", Location = new Point(275, 82), Size = new Size(80, 28), DialogResult = DialogResult.Cancel };
        dialog.Controls.Add(lbl);
        dialog.Controls.Add(txt);
        dialog.Controls.Add(btnOk);
        dialog.Controls.Add(btnCancel);
        dialog.AcceptButton = btnOk;
        dialog.CancelButton = btnCancel;

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            HubHostSettingsStore.Save(txt.Text.Trim());
            MessageBox.Show(
                "Guardado. Se va a usar la próxima vez que esta instancia se conecte al streaming (cerrá y volvé a abrir la app si ya estaba conectada).",
                "Hub Host", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    // Opens the price/options replay simulator — reads previously-recorded data from disk only,
    // no live streaming/polling connection involved, so it can be open at the same time as
    // everything else in this form without any interaction between them.
    private void BtnSimulator_Click(object? sender, EventArgs e)
    {
        var simulatorForm = new SimulatorForm(_selectedTicker?.Symbol);
        simulatorForm.Show();
    }

    // Opens the standalone Daily/Hora/15 Min chart window (same DailyChartForm MultiChartForm's
    // own "Daily" button opens) for the currently selected ticker, without needing a live chart
    // window open first — per explicit request. Needs _historyClient for its REST history fetches
    // (the "15 Min" tab) and live streaming for the day's still-forming daily/hourly candles, so
    // it goes through the same EnsureLiveFeedReadyAsync gate as BtnLiveChart_Click.
    private async void BtnDaily_Click(object? sender, EventArgs e)
    {
        if (_selectedTicker == null)
        {
            MessageBox.Show("Please select a ticker first.", "No Ticker Selected", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var creds = SchwabCredentialsStore.Load();
        if (string.IsNullOrEmpty(creds.ApiKey) || string.IsNullOrEmpty(creds.ApiSecret))
        {
            MessageBox.Show("Schwab API credentials are not configured.", "Missing Credentials", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        try
        {
            await EnsureLiveFeedReadyAsync();
        }
        catch (Exception ex)
        {
            _liveFeedReadyTask = null;
            MessageBox.Show($"Could not start live streaming:\n\n{ex.Message}",
                "Live Chart Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        var symbol = _selectedTicker.Symbol;
        var dailyCandles = ChartPanel.GetLastDailyCandles(symbol, 250); // enough for SMA100/200 to have data
        var dailyForm = new DailyChartForm(symbol, dailyCandles, _historyClient!);

        if (!_openDailyChartsBySymbol.TryGetValue(symbol, out var list)) _openDailyChartsBySymbol[symbol] = list = new List<DailyChartForm>();
        list.Add(dailyForm);
        dailyForm.FormClosed += (s2, e2) => list.Remove(dailyForm);

        // A live chart for this symbol may already be open — wire T-Line mirroring onto it right
        // away. If one opens LATER instead, BtnLiveChart_Click wires it at that point.
        if (_liveChartForms.TryGetValue(symbol, out var liveChart) && !liveChart.IsDisposed)
            liveChart.AttachDailyMirroring(dailyForm);

        dailyForm.Show();
    }

    // Same disk-only pattern as BtnSimulator_Click — the 4-ETF (SPY/QQQ/IWM/DIA) replay window
    // needs no Schwab creds or live feed, so it can open independently of everything else.
    private void BtnFourEtfSimulator_Click(object? sender, EventArgs e)
    {
        var fourEtfSimulatorForm = new FourEtfSimulatorForm();
        fourEtfSimulatorForm.Show();
    }

    // Lazily decides whether this instance is the hub or a client, then sets up _historyClient +
    // _liveFeed accordingly — cheap to call repeatedly, does nothing once already set up.
    //
    // Caches the in-flight Task itself (not just checking "_liveFeed != null" after the fact) so
    // clicking "Live Chart" for two different tickers in quick succession can't race: without
    // this, both calls would see _liveFeed still null while the first attempt is awaiting, and
    // each would try to become the hub / connect independently (confirmed in ws_raw.log: two
    // interleaved requestid sequences fighting over the same Schwab login).
    private Task? _liveFeedReadyTask;

    private Task EnsureLiveFeedReadyAsync()
    {
        _liveFeedReadyTask ??= SetUpLiveFeedAsync();
        return _liveFeedReadyTask;
    }

    private async Task SetUpLiveFeedAsync()
    {
        var symbols = TickerSettingsStore.Load().Select(t => t.Symbol).ToList();
        if (symbols.Count == 0 && _selectedTicker != null) symbols.Add(_selectedTicker.Symbol);

        // DIA/IWM aren't in TickerSettingsStore yet — added by hand for the SPY/QQQ/DIA/IWM live
        // chart window (FourEtfChartsForm) until that comes from the tickers table instead.
        symbols.AddRange(FourEtfChartsForm.Symbols);
        symbols = symbols.Distinct().ToList();

        // If a REMOTE hub IP is configured (HubHostSettingsStore — set via "Hub Host" button,
        // meant for an instance running on a DIFFERENT computer that wants to read another
        // machine's hub instead of deciding locally), always connect there as a client. This
        // instance never tries to bind the port itself/become a hub in that case.
        var remoteHost = HubHostSettingsStore.Load();
        if (!string.IsNullOrWhiteSpace(remoteHost))
        {
            var remoteHubClient = new CandleHubClient();

            // This machine never touches Schwab or the hub machine's C:\OptionsData — without
            // this, it has no local tick history at all, so its own Simulator/4-ETF Simulator
            // windows have nothing to replay. Mirror every relayed candle/tick straight to this
            // machine's own disk, same folder structure the hub itself writes to — only from RTH
            // open (9:30 ET) onward, per explicit request, matching the same gate applied at the
            // hub's own SchwabStreamerClient.HandleMessage save calls.
            remoteHubClient.OnNewCandle    += (symbol, candle) => { if (IsAtOrAfterMarketOpen(candle.Time)) TickPriceStore.Append(symbol, candle.Time, candle.Close); };
            remoteHubClient.OnLevelOneTick += (symbol, price, time) => { if (SchwabFuturesSymbols.IsFutures(symbol) || IsAtOrAfterMarketOpen(time)) LevelOneTickStore.Append(symbol, time, price); };

            await remoteHubClient.ConnectAsync(LiveHubPort, remoteHost);

            _candleHubClient = remoteHubClient;
            _historyClient   = CreateSchwabStreamerClient();
            _liveFeed        = remoteHubClient;
            WireLiveSpotTracking(remoteHubClient);
            return;
        }

        // Reconnecting after ForceDisconnectWebSocketAsync's 4pm forced disconnect — this instance
        // was already the hub, and its local relay server (_candleHubServer) is still alive the
        // whole time; only the actual Schwab socket got stopped. Reuse it instead of trying
        // hubServer.TryStart below, which would just fail (the port's already bound by this same
        // process) — only the Schwab streamer itself needs recreating/reconnecting/resubscribing.
        if (_isWebSocketHub && _candleHubServer != null)
        {
            var reconnectedStreamer = CreateSchwabStreamerClient(allowRefresh: true);
            reconnectedStreamer.OnWsStatusEvent += RaiseWsStatusEvent;
            await reconnectedStreamer.ConnectAsync();
            await reconnectedStreamer.SubscribeChartEquity(symbols);
            await reconnectedStreamer.SubscribeLevelOneEquity(symbols);
            await reconnectedStreamer.SubscribeLevelOneFutures(SchwabFuturesSymbols.Symbols);
            _futuresFeeds = await FuturesCandleHubFeed.StartAllAsync(reconnectedStreamer, _candleHubServer);
            reconnectedStreamer.OnNewCandle    += (symbol, candle) => _candleHubServer.Broadcast(symbol, candle);
            reconnectedStreamer.OnLevelOneTick += (symbol, price, time) => _candleHubServer.BroadcastLevelOne(symbol, price, time);

            _historyClient = reconnectedStreamer;
            _liveFeed      = reconnectedStreamer;
            WireLiveSpotTracking(reconnectedStreamer);
            return;
        }

        // No remote hub configured — try to become the hub first — whichever app instance/
        // process ON THIS MACHINE gets there first binds the port and owns the real Schwab
        // connection for as long as it stays open.
        var hubServer = new CandleHubServer();
        if (hubServer.TryStart(LiveHubPort))
        {
            _candleHubServer = hubServer;

            var streamer = CreateSchwabStreamerClient(allowRefresh: true);
            _isWebSocketHub = true;
            // Relayed to every OTHER instance via the hub TCP socket (BroadcastWsEvent) — only
            // the hub instance owns the real Schwab connection.
            streamer.OnWsStatusEvent += RaiseWsStatusEvent;
            await streamer.ConnectAsync();
            await streamer.SubscribeChartEquity(symbols);
            // Re-enabled 2026-07-30 — root cause of the earlier "Bad command formatting"
            // rejection was the service name itself ("LEVEL_ONE_EQUITIES" instead of the correct
            // "LEVELONE_EQUITIES", confirmed against a working third-party SDK). Watch ws_raw.log
            // on first use after this change to confirm the ADD actually succeeds this time.
            await streamer.SubscribeLevelOneEquity(symbols);
            // Micro E-mini S&P futures (hardcoded, see SchwabFuturesSymbols) — only this instance,
            // the one that owns the Schwab connection, asks for them; the hub relays the ticks.
            await streamer.SubscribeLevelOneFutures(SchwabFuturesSymbols.Symbols);
            _futuresFeeds = await FuturesCandleHubFeed.StartAllAsync(streamer, hubServer);
            streamer.OnNewCandle += (symbol, candle) => hubServer.Broadcast(symbol, candle);
            streamer.OnLevelOneTick += (symbol, price, time) => hubServer.BroadcastLevelOne(symbol, price, time);

            _historyClient = streamer;
            _liveFeed      = streamer; // this instance's own connection IS the live feed
            WireLiveSpotTracking(streamer);
            return;
        }

        // Another instance on this machine already owns the port — connect to it as a client
        // instead. Still need our OWN SchwabStreamerClient for REST history fetches (no
        // per-account limit on that, unlike the streaming socket) — it's never connected/subscribed.
        var hubClient = new CandleHubClient();
        await hubClient.ConnectAsync(LiveHubPort);

        _candleHubClient = hubClient;
        _historyClient   = CreateSchwabStreamerClient();
        _liveFeed        = hubClient;
        WireLiveSpotTracking(hubClient);
    }

    // Tracks the latest LIVE spot price for the currently selected ticker, straight from the
    // streaming feed (CHART_EQUITY candle close / LEVEL_ONE_EQUITIES last price — whichever is
    // more recent), independent of any chart window being open. Used for EntrySpotPrice (the
    // white/yellow spot line drawn when a trade opens) instead of _lastSpotPrice, which only
    // reflects the last ~6s options-chain poll — confirmed live: could be stale by several
    // seconds relative to the actual spot at click time. Falls back to _lastSpotPrice if no live
    // tick has arrived yet for this symbol (e.g. right at startup, before the first one lands).
    private decimal? _lastLiveSpotPrice;

    private void WireLiveSpotTracking(ICandleFeed feed)
    {
        feed.OnNewCandle    += (symbol, candle) => { if (_selectedTicker != null && symbol == _selectedTicker.Symbol) _lastLiveSpotPrice = candle.Close; };
        feed.OnLevelOneTick += (symbol, price, time) => { if (_selectedTicker != null && symbol == _selectedTicker.Symbol) _lastLiveSpotPrice = price; };
    }

    private async Task PlaceRealTradeAsync(int rowIndex, bool withTarget, bool sendToApi = true) =>
        await PlaceRealTradeFromRowAsync(dgvQuotes.Rows[rowIndex], TodayGridColumns, withTarget, sendToApi, expDateOverride: null);

    private async Task PlaceRealTradeFromRowAsync(DataGridViewRow row, OptionsGridColumns cols, bool withTarget, bool sendToApi, DateOnly? expDateOverride)
    {
        var rowType      = row.Tag?.ToString() ?? "CALL";
        var strikeStr    = row.Cells[cols.Strike].Value?.ToString() ?? string.Empty;
        var level        = row.Cells[cols.Level].Value?.ToString() ?? string.Empty;

        var (bid, ask) = ReadRowBidAsk(row, rowType, cols);
        // A real order is always sized with the Real selection, whatever the box or the grid show at this moment.
        var contractsStr = GetContractsValue(ask, BalanceMode.Real);
        if (!decimal.TryParse(strikeStr, out var strike)) return;

        await PlaceRealTradeCoreAsync(rowType, strike, contractsStr, level, bid, ask, withTarget, sendToApi, expDateOverride);
    }

    // Places a REAL market BUY_TO_OPEN order for the given option (row click in the Quotes tab
    // grid; quantity/level already computed by PopulateQuotesGrid). expDateOverride carries the
    // clicked-tab's own expiration (see TriggerQuoteStrikeClickNext) — it drives BOTH the OCC
    // symbol sent to Schwab and the persisted trade's ExpirationDate, so a "Próxima" tab order
    // actually targets tomorrow's contract, not today's.
    private async Task PlaceRealTradeCoreAsync(string rowType, decimal strike, string contractsStr, string level, decimal bid, decimal ask, bool withTarget, bool sendToApi = true, DateOnly? expDateOverride = null)
    {
        var account = SelectedAccountStore.Load();
        if (account == null || string.IsNullOrEmpty(account.HashValue))
        {
            MessageBox.Show("No broker account selected. Go to Settings → Broker Accounts, click Refresh Accounts and pick a default.",
                "No Account Selected", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (_selectedTicker == null) return;

        var symbol    = _selectedTicker.Symbol;
        var strikeStr = FormatStrike(strike);

        if (ask <= 0) return;
        // The note's tables of a trade from the Charts tab: from the chain of the click, before the confirmation dialog and the order (informative only).
        var noteInfo = _lastTradeOpenFromChartsTab
            ? BuildNoteOpenInfo(symbol, rowType, strikeStr, bid, ask, contractsStr, DateTime.Now)
            : (null, null);
        if (!int.TryParse(contractsStr, out var qty) || qty <= 0)
        {
            MessageBox.Show("Invalid contract quantity.", "Order", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var expDate = expDateOverride ?? ExpirationDateResolver.Resolve(_selectedTicker.ExpDate);
        var occ     = OccOptionSymbol.Build(symbol, expDate, rowType, strike);
        var masked  = MaskAccount(account.AccountNumber);
        decimal.TryParse(TargetSettingsStore.Load(), out var targetPct);
        var targetLine = withTarget ? $"\nExit: SELL_TO_CLOSE LIMIT at +{targetPct:F0}% of fill" : string.Empty;

        // Show the confirmation dialog unless the user opted out in Settings — either way, this
        // is a REAL order (with or without a target), never a demo trade.
        if (chkShowOrderConfirmation.Checked)
        {
            var confirm = MessageBox.Show(
                $"Send a REAL market order to Schwab?\n\n" +
                $"Account: {masked}\n" +
                $"Symbol:  {symbol} {rowType}\n" +
                $"Strike:  {strikeStr}\n" +
                $"Expiry:  {expDate:yyyy-MM-dd}\n" +
                $"Qty:     {qty} contract(s)\n" +
                $"Entry:   MARKET BUY_TO_OPEN{targetLine}\n\n" +
                $"OCC: {occ}",
                "Confirm REAL Order", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (confirm != DialogResult.Yes) return;
        }

        try
        {
            var trading = CreateTradingService();
            var now = DateTime.Now.ToString("HH:mm:ss");
            LogLine($"{now} [Order] Sending MARKET BUY_TO_OPEN  {symbol} {rowType} {strikeStr} x{qty}  acct {masked}", Color.Cyan);

            var entryOrderId = await trading.PlaceOptionMarketOrderAsync(account.HashValue, occ, "BUY_TO_OPEN", qty);
            LogLine($"{now} [Order] Entry accepted — order id {entryOrderId}", Color.LimeGreen);

            // Record the real position in grid + backend + screenshot.
            // Trade-Target rows still auto-close in the log (mirrors the real LIMIT order closing
            // on the server); plain Trade rows are manual-close only.
            var (_, tradeRow) = await RecordEntryAsync(symbol, rowType, strikeStr, level, bid, ask, contractsStr, "Trade REAL (Schwab)", isDemo: false, suppressAutoClose: !withTarget,
                accountHash: account.HashValue, occSymbol: occ, quantity: qty, sendToApi: sendToApi, expDateOverride: expDateOverride, noteInfo: noteInfo);

            // Poll for the real fill, sync it into the log, then (if Trade-Target) send the LIMIT exit.
            _ = FinalizeRealEntryAsync(trading, account.HashValue, occ, qty, entryOrderId, targetPct, withTarget, tradeRow);
        }
        catch (Exception ex)
        {
            LogLine($"{DateTime.Now:HH:mm:ss} [Order] FAILED: {ex.Message}", Color.Red);
            MessageBox.Show($"Order failed: {ex.Message}", "Order Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // Waits for the entry order to fill, syncs the real EntryPrice/Target into the Trades grid, and —
    // for Trade-Target — sends the SELL_TO_CLOSE LIMIT order so the position closes itself on the server.
    // The Trades grid will auto-close the same row once PnL_Percent reaches PnL_Target (see UpdateTradesPnL).
    private async Task FinalizeRealEntryAsync(ITradingService trading, string accountHash, string occ,
        int qty, long entryOrderId, decimal targetPct, bool withTarget, DataGridViewRow row)
    {
        decimal? fill = null;
        for (int i = 0; i < 5 && fill == null; i++)
        {
            await Task.Delay(1500);
            var order = await trading.GetOrderAsync(accountHash, entryOrderId);
            if (order.Status.Equals("FILLED", StringComparison.OrdinalIgnoreCase) && order.FilledPrice.HasValue)
                fill = order.FilledPrice;
        }

        if (fill == null)
        {
            LogLine($"{DateTime.Now:HH:mm:ss} [Order] Entry fill not confirmed yet — keeping Ask as EntryPrice. Target exit NOT sent.", Color.Orange);
            return;
        }

        var targetPrice = Math.Round(fill.Value * (1 + targetPct / 100m) + TargetCommissionPerContract, 2);

        Invoke(() =>
        {
            if (!string.IsNullOrEmpty(row.Cells["colTradeExitTime"].Value?.ToString())) return; // already closed
            row.Cells["colTradeEntryPrice"].Value = fill.Value.ToString("F2");
            row.Cells["colTradeTBid"].Value        = targetPrice.ToString("F2");
            LogLine($"{DateTime.Now:HH:mm:ss} [Order] Real EntryPrice confirmed: {fill.Value:F2}  Target: {targetPrice:F2}", Color.LimeGreen);
        });

        if (withTarget)
        {
            var exitOrderId = await trading.PlaceOptionLimitOrderAsync(accountHash, occ, "SELL_TO_CLOSE", qty, targetPrice);
            LogLine($"{DateTime.Now:HH:mm:ss} [Order] Target exit LIMIT {targetPrice:F2} sent — order id {exitOrderId}", Color.LimeGreen);

            Invoke(() =>
            {
                if (row.Tag is TradeRowTag tag)
                    row.Tag = tag with { ExitOrderId = exitOrderId };
            });
        }
    }

    // ----- Broker accounts (Settings tab) -----

    private void LoadCachedAccounts()
    {
        var cached = AccountsCacheStore.Load();
        if (cached.Count > 0) PopulateAccountsGrid(cached, persist: false);
    }

    private async void BtnRefreshAccounts_Click(object? sender, EventArgs e)
    {
        var creds = SchwabCredentialsStore.Load();
        if (string.IsNullOrEmpty(creds.ApiKey) || string.IsNullOrEmpty(creds.ApiSecret))
        {
            MessageBox.Show("Schwab API credentials are not configured.", "Missing Credentials", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        btnRefreshAccounts.Enabled = false;
        try
        {
            var service  = CreateTradingService();
            var accounts = (await service.GetAccountNumbersAsync()).ToList();
            PopulateAccountsGrid(accounts);
            // LogLine($"{DateTime.Now:HH:mm:ss} [Accounts] Loaded {accounts.Count} account(s)", Color.Yellow);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not load accounts: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            btnRefreshAccounts.Enabled = true;
        }
    }

    private void PopulateAccountsGrid(List<BrokerAccountDto> accounts, bool persist = true)
    {
        _accounts = accounts;
        dgvAccounts.Rows.Clear();
        var selected = SelectedAccountStore.Load();

        if (persist) AccountsCacheStore.Save(accounts);

        foreach (var acct in accounts)
        {
            var isDefault = selected != null && selected.HashValue == acct.AccountId;
            dgvAccounts.Rows.Add(isDefault, MaskAccount(acct.AccountNumber), acct.AccountId);
        }

        // Default to the first account if none was persisted.
        if (selected == null && accounts.Count > 0)
        {
            dgvAccounts.Rows[0].Cells["colAccountDefault"].Value = true;
            SelectedAccountStore.Save(new SelectedAccount(accounts[0].AccountNumber, accounts[0].AccountId));
        }
    }

    private void DgvAccounts_CellContentClick(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0 || e.ColumnIndex != dgvAccounts.Columns["colAccountDefault"].Index) return;

        dgvAccounts.CommitEdit(DataGridViewDataErrorContexts.Commit);

        // Radio behaviour: the clicked row is the only one checked (and can't be unchecked).
        for (int i = 0; i < dgvAccounts.Rows.Count; i++)
            dgvAccounts.Rows[i].Cells["colAccountDefault"].Value = (i == e.RowIndex);

        var hash   = dgvAccounts.Rows[e.RowIndex].Cells["colAccountHash"].Value?.ToString() ?? string.Empty;
        var number = _accounts.FirstOrDefault(a => a.AccountId == hash)?.AccountNumber ?? string.Empty;
        SelectedAccountStore.Save(new SelectedAccount(number, hash));
        // LogLine($"{DateTime.Now:HH:mm:ss} [Accounts] Default account set to {MaskAccount(number)}", Color.Yellow);
    }

    private static string MaskAccount(string number) =>
        string.IsNullOrEmpty(number) || number.Length <= 4
            ? number
            : new string('•', number.Length - 4) + number[^4..];

    private async void DgvTrades_CellClick(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0) return;
        var row = dgvTrades.Rows[e.RowIndex];

        if (e.ColumnIndex == dgvTrades.Columns["colTradeStrike"].Index)
        {
            ForceStrikeInQuotesGrid(row);
            return;
        }

        if (e.ColumnIndex != dgvTrades.Columns["colTradeClose"].Index) return;
        if (!string.IsNullOrEmpty(row.Cells["colTradeExitTime"].Value?.ToString())) return;

        // Refuerzo group: clicking Close on ANY of the 3 linked rows (2 source + result) closes
        // all 3 together, each at its own current C_Bid — since all 3 share the same underlying
        // (Type, Strike) quote, that C_Bid is always the same value anyway. Per explicit request,
        // the 3 rows can't be closed independently of each other.
        if (row.Tag is TradeRowTag { ReinforcementGroupId: { } groupId })
        {
            var groupRows = dgvTrades.Rows.Cast<DataGridViewRow>()
                .Where(r => r.Tag is TradeRowTag t && t.ReinforcementGroupId == groupId
                    && string.IsNullOrEmpty(r.Cells["colTradeExitTime"].Value?.ToString()))
                .ToList();
            foreach (var groupRow in groupRows)
                await CloseTradeRowAsync(groupRow, "MANUAL");
            return;
        }

        await CloseTradeRowAsync(row, "MANUAL");
    }

    // Clicking a trade's Strike cell pins that (type, strike) so it keeps showing in dgvQuotes even
    // after it goes ITM (PopulateQuotesGrid's OTM-only filter would otherwise silently drop it the
    // moment spot crosses it) — stays pinned for the rest of the session on this ticker (cleared on
    // ticker switch, see the Tickers button handler).
    private void ForceStrikeInQuotesGrid(DataGridViewRow row)
    {
        var type = row.Cells["colTradeType"].Value?.ToString();
        if (string.IsNullOrEmpty(type) || !decimal.TryParse(row.Cells["colTradeStrike"].Value?.ToString(), out var strike))
            return;

        _forcedStrikes.Add((type, strike));

        if (_selectedTicker != null && _lastAllQuotes.Count > 0)
        {
            (_lastOtmCalls, _lastOtmPuts) = PopulateQuotesGrid(dgvQuotes, _lastAllQuotes, _selectedTicker, applyCountsFilter: true,
                selectedCounts: _selectedCounts, callOnly: chkCallFilter.Checked && !chkPutFilter.Checked, putOnly: chkPutFilter.Checked && !chkCallFilter.Checked,
                forcedStrikes: _forcedStrikes);

            // Refresh the Charts tab's own mirrored options grid immediately too (it reads the same
            // _lastOtmCalls/_lastOtmPuts via GetQuoteSnapshot) — without this it would only pick up
            // the forced strike on the next poll cycle, a few seconds later.
            RaiseQuotesUpdated(_selectedTicker.Symbol);
        }
    }

    // Fires OnQuotesUpdatedEvent (Live Chart popup + Charts tab mirrored options grids) with its
    // own try/catch per subscriber instead of a single direct ?.Invoke(...) — a plain multicast
    // invoke stops calling LATER subscribers the moment an EARLIER one throws (confirmed live:
    // NFLX's Charts-tab options grid silently never refreshed — a stale/disposed subscriber
    // elsewhere in the invocation list, registered before it, was throwing every single poll cycle
    // and killing the rest of that cycle's invocation, with no exception ever surfacing anywhere to
    // explain why).
    private void RaiseQuotesUpdated(string symbol)
    {
        foreach (var handler in (OnQuotesUpdatedEvent?.GetInvocationList() ?? Array.Empty<Delegate>()))
        {
            try { ((Action<string>)handler)(symbol); }
            catch (Exception ex) { LogLine($"{DateTime.Now:HH:mm:ss} [OnQuotesUpdatedEvent] Subscriber threw: {ex.Message}", Color.OrangeRed); }
        }
    }

    // exitPriceOverride: used ONLY when auto-closing a Refuerzo group by target (see UpdateTradesPnL) —
    // every row in the group shares the exact same live quote, but each has its OWN entry price and
    // therefore its own (usually different) T_Bid. When ONE row's C_Bid reaches ITS T_Bid, the whole
    // group closes together — the other rows almost certainly haven't reached THEIR OWN T_Bid yet, so
    // letting them close at closeType "TARGET" (which uses each row's own T_Bid) fabricates a price
    // they never actually hit. Passing the triggering row's real live C_Bid here for every row in the
    // group makes them all close at the price that's actually true for all of them (same underlying
    // quote), matching exactly what the MANUAL group-close path already does correctly (see
    // DgvTrades_CellClick's own comment: "each at its own current C_Bid").
    private readonly HashSet<DataGridViewRow> _sellingRows = new();

    private async Task CloseTradeRowAsync(DataGridViewRow row, string closeType, decimal? exitPriceOverride = null, decimal? closeSpotOverride = null)
    {
        var now       = DateTime.Now;
        var nowStr    = now.ToString("HH:mm:ss");
        var type      = row.Cells["colTradeType"].Value?.ToString() ?? string.Empty;
        var cBid      = row.Cells["colTradeCBid"].Value?.ToString() ?? string.Empty;
        // Simulation trades never got a screenshot/store record on entry (see RecordEntryAsync) —
        // skip the matching close-side snapshot/upload/Telegram work below for the same reason.
        var isSimulation = string.Equals(row.Cells["colTradeDemoReal"].Value?.ToString(), "Simulation", StringComparison.OrdinalIgnoreCase);

        // Confirmed fill price of the real SELL_TO_CLOSE order (MANUAL close only). Null means
        // either this isn't a real-broker MANUAL close, or the fill wasn't confirmed in time —
        // both cases fall back to cBid (the last polled bid shown on screen) for the PnL math.
        decimal? realClosePrice = null;

        // Real broker trades need an actual SELL_TO_CLOSE order sent to Schwab — updating the log
        // alone never touched the market (that was the bug: log said "Closed" but the position
        // stayed open at the broker). "TARGET" closes are exempt: that path only fires for
        // Trade-Target, where the LIMIT exit already resting at the broker is what's actually
        // closing the position, so sending another order here would just double-sell it.
        if (closeType is "MANUAL" or "STOPLOSS" && row.Tag is TradeRowTag { AccountHash: not null, OccSymbol: not null, Quantity: > 0 } realTag)
        {
            if (!_sellingRows.Add(row)) return; // a sell for this trade is already on its way (stop and click at once): never sell twice

            try
            {
                var trading = CreateTradingService();
                if (realTag.ExitOrderId is { } pendingExitId)
                {
                    await trading.CancelOrderAsync(realTag.AccountHash, pendingExitId);
                    LogLine($"{nowStr} [Order] Cancelled pending target exit — order id {pendingExitId}", Color.Orange);
                }

                LogLine($"{nowStr} [Order] Precio en pantalla al hacer click: {cBid}", Color.Cyan);

                var closeOrderId = await trading.PlaceOptionMarketOrderAsync(realTag.AccountHash, realTag.OccSymbol, "SELL_TO_CLOSE", realTag.Quantity);
                LogLine($"{nowStr} [Order] Sending MARKET SELL_TO_CLOSE x{realTag.Quantity} — order id {closeOrderId}", Color.Cyan);

                // Poll for the real fill price — same pattern as FinalizeRealEntryAsync uses for entries.
                for (int i = 0; i < 5 && realClosePrice == null; i++)
                {
                    await Task.Delay(1500);
                    var order = await trading.GetOrderAsync(realTag.AccountHash, closeOrderId);
                    if (order.Status.Equals("FILLED", StringComparison.OrdinalIgnoreCase) && order.FilledPrice.HasValue)
                        realClosePrice = order.FilledPrice;
                }

                if (realClosePrice.HasValue)
                    LogLine($"{DateTime.Now:HH:mm:ss} [Order] Precio real de cierre confirmado: {realClosePrice.Value:F2}", Color.LimeGreen);
                else
                    LogLine($"{DateTime.Now:HH:mm:ss} [Order] Cierre no confirmado a tiempo — usando último Bid visible como referencia.", Color.Orange);
            }
            catch (Exception ex)
            {
                LogLine($"{nowStr} [Order] FAILED to close at broker: {ex.Message}", Color.Red);
                MessageBox.Show(
                    $"The position could NOT be closed at the broker:\n\n{ex.Message}\n\nThe trade stays open here — close it manually in Schwab and try again, or retry Close.",
                    "Close Order Failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
                _sellingRows.Remove(row);
                return; // leave the row open — don't lie in the log about the position being closed
            }
        }

        var strike    = row.Cells["colTradeStrike"].Value?.ToString() ?? string.Empty;
        var pnl       = row.Cells["colTradePnL"].Value?.ToString() ?? string.Empty;
        var pnlPct    = row.Cells["colTradePnLPercent"].Value?.ToString() ?? string.Empty;
        // Live websocket price at close time (see WireLiveSpotTracking) — the real spot the trade
        // closed against, not the last ~6s poll (_lastSpotPrice), per explicit request. Also reused
        // below for the ΔS and white/yellow close-spot marker lines.
        var closeSpot = closeSpotOverride ?? _lastLiveSpotPrice ?? _lastSpotPrice; // closeSpotOverride: the P-Line close passes the spot of the instant of the cross
        decimal? closeTradeStrike = decimal.TryParse(strike, out var closeTradeStrikeParsed) ? closeTradeStrikeParsed : null;
        var spotPrice = closeSpot > 0 ? closeSpot.ToString("F2") : string.Empty;
        var symbol    = _selectedTicker?.Symbol ?? "UNK";

        var duration = TimeSpan.Zero;
        int tradeId  = 0;
        var tag = row.Tag as TradeRowTag;
        if (tag != null)
        {
            duration = now - tag.EntryTime;
            tradeId  = tag.TradeId;
        }

        // Recalculate PnL at close time. Priority: confirmed real fill price (real MANUAL close)
        // > T_Bid (TARGET close — the position closes AT the target price by definition, whether
        // that's the real LIMIT order resting at the broker or just the auto-close trigger for a
        // demo trade) > last polled bid shown on screen (plain manual close fallback).
        var entryPriceStr = row.Cells["colTradeEntryPrice"].Value?.ToString() ?? "0";
        var contractsStr  = row.Cells["colTradeContracts"].Value?.ToString() ?? "0";
        var tBidStr       = row.Cells["colTradeTBid"].Value?.ToString() ?? string.Empty;
        decimal.TryParse(cBid, out var cBidParsed);
        decimal? targetClosePrice = closeType == "TARGET" && decimal.TryParse(tBidStr, out var tBidParsed) ? tBidParsed : null;
        // Overnight trade whose target is already beaten by the gap at the next day's open: a resting
        // LIMIT sell fills at the book's bid, not at its own (lower) limit — so book the better of the
        // two. Only in the first minute of the session after the day the trade was opened; anywhere
        // else the target price stays the exit (the order fills as the bid first crosses it).
        // Seen live: AAPL CALL 345 held from 15-oct, target 1.30, bid 2.01 at the 16-oct 9:30 open.
        if (targetClosePrice.HasValue && tag != null && tag.EntryTime.Date < now.Date &&
            now.TimeOfDay >= new TimeSpan(9, 30, 0) && now.TimeOfDay < new TimeSpan(9, 31, 0))
            targetClosePrice = Math.Max(targetClosePrice.Value, cBidParsed);
        var exitBid =exitPriceOverride ?? realClosePrice ?? targetClosePrice ?? cBidParsed;
        decimal.TryParse(entryPriceStr, out var entryPrice);
        decimal.TryParse(contractsStr, out var contractsForPnl);
        var pnlVal    = Math.Round((exitBid - entryPrice) * contractsForPnl * 100, 2);
        var pnlPctVal = entryPrice > 0 ? Math.Round((exitBid - entryPrice) / entryPrice * 100, 1) : 0m;
        pnl    = pnlVal.ToString("F2");
        pnlPct = pnlPctVal.ToString("F1");

        row.Cells["colTradePnL"].Value        = pnl;
        row.Cells["colTradePnLPercent"].Value = pnlPct;
        // Closing PnL% (real fill price, or target price for TARGET closes) can be a new
        // low/high the live ticks never saw.
        UpdatePnLMinMax(row, pnlPctVal, nowStr);

        // A DEMO or REAL trade closing moves the balance of its own mode by its net PnL (or feeds that mode's reinvestment fund) —
        // every instance working in that mode picks the new value up through the file watcher. Both pay the broker commission
        // (1.30 x contracts, win or lose). Simulation trades leave every balance alone (a simulation affects nothing else).
        // A Refuerzo's combined result row is bookkeeping only — its two legs already moved the balance by the same PnL — so it moves nothing.
        var tradeKind = row.Cells["colTradeDemoReal"].Value?.ToString();
        decimal commission = 0m;
        int commissionContracts = 0;
        decimal? netPnl = null;
        var isDemoKind = string.Equals(tradeKind, "Demo", StringComparison.OrdinalIgnoreCase);
        if ((isDemoKind || string.Equals(tradeKind, "Real", StringComparison.OrdinalIgnoreCase))
            && !(row.Tag is TradeRowTag { IsReinforcementResult: true }))
        {
            var balanceMode = isDemoKind ? BalanceMode.Demo : BalanceMode.Real;
            if (int.TryParse(row.Cells["colTradeContracts"].Value?.ToString(), out commissionContracts))
            {
                commission = Math.Round(BrokerCommissionPerContract * commissionContracts, 2);
                netPnl = pnlVal - commission;
            }
            try
            {
                // Net result: into the balance, or (Premium mode) into the reinvestment fund that grows the position amount.
                // Demo trades of $SPX leave the demo balance and fund alone (per explicit request).
                if (isDemoKind && IsSpx(_selectedTicker?.Symbol ?? string.Empty)) { /* the note still shows commission and net */ }
                else if (ReinvestModeStore.Load() == ReinvestMode.Premium) BalanceStore.AddToPremiumFund(balanceMode, pnlVal - commission);
                else BalanceStore.AddToBalance(balanceMode, pnlVal - commission);
            }
            catch { /* balance bookkeeping must never get in the way of closing a trade */ }
        }
        // Statistics CSV: Demo and Real only (a Refuerzo's combined row is bookkeeping, its legs are the positions).
        if ((isDemoKind || string.Equals(tradeKind, "Real", StringComparison.OrdinalIgnoreCase))
            && tag is { IsReinforcementResult: false })
        {
            var record = tradeId != 0 ? TradeHistoryStore.Load().FirstOrDefault(r => r.Id == tradeId) : null;
            var entrySpotForStats = tag.EntrySpotPrice > 0 ? tag.EntrySpotPrice : record?.SpotPrice ?? 0m;
            AppendTradeStats(isDemoKind, symbol, type, record?.Level ?? 0, closeTradeStrike, pnlPctVal,
                entrySpotForStats, closeType == "EXPIRED" && closeSpot <= 0 ? null : closeSpot, tag.EntryTime, duration);
        }

        row.Cells["colTradeExitTime"].Value   = nowStr;
        row.Cells["colTradeClose"].Value      = "Closed";
        row.DefaultCellStyle.ForeColor        = Color.Gray;
        OnTradesUpdatedEvent?.Invoke(symbol);
        UpdatePollingCadence(); // the last open trade closed after 11 AM: back to 1/min

        var pnlColor = pnlVal >= 0 ? Color.LimeGreen : Color.Red;

        var realCloseLog = realClosePrice.HasValue ? $"  RealClose: {realClosePrice.Value:F2}"
            : targetClosePrice.HasValue ? $"  TargetClose: {targetClosePrice.Value:F2}"
            : string.Empty;
        LogLine(string.Empty, Color.White);
        LogLine($"{nowStr} Close {closeType} ({type})  SpotPrice: {spotPrice}  Strike: {strike}  C_Bid: {cBid}{realCloseLog}", Color.White);
        var pnlLine = $"{nowStr} PnL: {pnl}  PnL_Percent: {pnlPct}";
        var durationLine = $"{nowStr} Duration: {duration:hh\\:mm\\:ss}";
        LogLine(pnlLine, pnlColor);
        LogLine(durationLine, Color.White);
        OnTradeCloseLogged?.Invoke(symbol, pnlLine, pnlColor, durationLine); // the Charts tab shows the same two lines, same colors
        // Demo only: the breakdown (gross PnL is the line above) — commission and the net that reached the balance.
        if (netPnl is { } net)
            OnTradeCommissionLogged?.Invoke(symbol, $"{nowStr} Comisión: -{commission:F2} ({commissionContracts} × {BrokerCommissionPerContract:F2})  →  ",
                $"Neto: {net:F2}", net >= 0 ? Color.LimeGreen : Color.Red);
        System.Windows.Forms.Application.DoEvents();

        // Remove from local persistence
        if (tradeId != 0)
            OpenTradesStore.Remove(tradeId);
        if (isSimulation && tag?.LocalId is { } simulationLocalIdToRemove)
            SimulationTradesStore.Remove(simulationLocalIdToRemove);

        // Close trade (API PATCH if tradeId is a real API id, always updates TradeHistoryStore
        // locally regardless — see CloseTradeInApiAsync)
        if (tradeId != 0)
        {
            var exitPrice = exitBid;
            await CloseTradeInApiAsync(tradeId, exitPrice, pnlVal, pnlPctVal, duration);
        }

        // Red "Expired!!!" marker on the 15m RTH (middle) chart — only for the 4pm expiration
        // auto-close, and awaited BEFORE the snapshot below so it's actually drawn on the chart
        // in time to be captured, instead of racing the capture (it used to be fire-and-forget
        // AFTER the snapshot, so the marker never made it into the uploaded/pushed image).
        if (closeType == "EXPIRED" && _liveChartForms.TryGetValue(symbol, out var chartFormExpired) && !chartFormExpired.IsDisposed)
        {
            await chartFormExpired.MarkExpiredOnRthChartAsync();
            await Task.Delay(100); // let the WebView2 repaint before capturing it
        }
        // Same marker on the Charts tab's own panel 2 — was only ever drawn on the popup Live
        // Chart window above, so a symbol with no popup open (just the Charts tab connected)
        // never got it at all.
        if (closeType == "EXPIRED" && _chartsTabForm != null && _chartsTabForm.Symbol == symbol)
        {
            await _chartsTabForm.MarkExpiredOnRthChartAsync();
            await Task.Delay(100); // let the WebView2 repaint before capturing it
        }

        // "ΔS=value" marker on the 15m RTH+Overnight chart — |spot at close - spot at entry|,
        // anchored at the trade's strike (same price as its green "Stk=xxx" line). EntrySpotPrice
        // is 0 for trades opened before this feature shipped (no reliable value to show), so those
        // are skipped rather than drawing a misleading ΔS=<currentSpot>.
        if (tag is { EntrySpotPrice: > 0 } && closeSpot > 0 && decimal.TryParse(strike, out var strikeForDelta) &&
            _liveChartForms.TryGetValue(symbol, out var chartFormDelta) && !chartFormDelta.IsDisposed)
        {
            await chartFormDelta.MarkDeltaSOnOvernightChartAsync(tag.EntrySpotPrice, closeSpot, strikeForDelta);
            await Task.Delay(100); // let the WebView2 repaint before capturing it
        }

        // White (or yellow, per that trade's assigned color — see NextEntrySpotColor) spot-price
        // line at close — same marker drawn on entry, mirrors the Simulator.
        // Entry Ask and PnL% over the Stk line of the trade and of each strike of its range (a Refuerzo's two source legs do not write them)
        if (_chartsTabForm != null && _chartsTabForm.Symbol == symbol && tag != null && !(tag.ReinforcementGroupId != null && !tag.IsReinforcementResult)
            && decimal.TryParse(strike, out var resultStrike))
        {
            var results = new List<(decimal Strike, decimal Ask, decimal? Pct)>();
            foreach (var rt in (tag.RangeTrades ?? new List<PretendTrade>()).Where(x => !x.IsClicked && x.Ask > 0m && x.CurrentBid != null))
                results.Add((rt.Strike, rt.Ask, Math.Round((rt.CurrentBid!.Value - rt.Ask) / rt.Ask * 100m, 1)));
            results.Add((resultStrike, entryPrice, pnlPctVal));
            await _chartsTabForm.MarkStrikeResultsOnRthChartAsync(results);
        }

        var closeSpotColor = tag?.EntrySpotColor ?? "#ffffff";
        var closeIsCall = type.Equals("CALL", StringComparison.OrdinalIgnoreCase);
        if (closeSpot > 0 && _liveChartForms.TryGetValue(symbol, out var chartFormCloseSpot) && !chartFormCloseSpot.IsDisposed)
        {
            await chartFormCloseSpot.MarkEntrySpotOnOvernightChartAsync(closeSpot, closeSpotColor, isClose: true, isCall: closeIsCall, pairId: tag?.EntryTime.Ticks.ToString(), strike: closeTradeStrike);
            await Task.Delay(100); // let the WebView2 repaint before capturing it
        }

        // Same white spot-price line on the Charts tab's own panel 2 (15m RTH), per explicit
        // request — see the matching call in TriggerQuoteStrikeClick's entry-open flow.
        if (closeSpot > 0 && _chartsTabForm != null && _chartsTabForm.Symbol == symbol)
        {
            if (tag is { EntrySpotPrice: > 0 } && decimal.TryParse(strike, out var strikeForDeltaChartsTab))
                await _chartsTabForm.MarkDeltaSOnRthChartAsync(tag.EntrySpotPrice, closeSpot, strikeForDeltaChartsTab);
            await _chartsTabForm.MarkEntrySpotOnRthChartAsync(closeSpot, closeSpotColor, isClose: true, isCall: closeIsCall, pairId: tag?.EntryTime.Ticks.ToString(), strike: closeTradeStrike);
        }

        // 3-chart snapshot at close ("_Close") — captured once and reused both for the S3 upload
        // and the Telegram push below, instead of each capturing its own copy. Simulation trades
        // get this far too (per explicit request, they now DO push to Telegram on close) even
        // though they skip everything after the isSimulation gate further down.
        var closeChartPath = await SaveTradeChartSnapshotAsync(symbol, type, "Close");
        // Same moment, the symbol's external screen region (null without saved coordinates).
        var closeExtPath = await ExternalScreenCapture.CaptureForTradeAsync(symbol, type, "CloseExt");

        // Telegram push: the 3-chart snapshot + a caption describing the close (symbol, PnL%, etc).
        // Was gated on tradeId > 0 ("this trade reached the API") — but SendTradeCloseTelegramPushAsync
        // itself never actually uses tradeId (it only needs the image + bot token/chat id), and now
        // that the API send is bypassed (see SaveTradeToApiAsync), EVERY trade gets a local negative
        // id, so that gate was silently blocking this push for 100% of trades — an unintended side
        // effect of the bypass, not something anyone actually wanted disabled. Fixed by dropping the
        // gate entirely; the function's own checks (imagePath/bot token) still apply.
        // A same-day (0DTE) Simulation trade that expires unattended (never manually closed) gets
        // its own richer push instead of the normal single-image one — per explicit request, BOTH
        // the entry and close snapshots, captioned to make clear it's a Simulation-only expiration
        // (no real/demo money or API trade involved).
        var isSameDaySimulationExpiry = isSimulation && closeType == "EXPIRED"
            && tag != null && tag.ExpirationDate == DateOnly.FromDateTime(tag.EntryTime);
        // Refuerzo group: only the combined result row pushes to Telegram — the 2 source legs
        // close in the same instant with the same chart and would just triple the messages.
        var isReinforcementSourceLeg = tag is { ReinforcementGroupId: not null, IsReinforcementResult: false };
        var sendClosePush = false;
        if (isReinforcementSourceLeg)
        {
            // no push — covered by the group's result row
        }
        else if (isSameDaySimulationExpiry)
            _ = SendSimulationExpiredTelegramPushAsync(symbol, type, strike, entryPrice, exitBid, pnlVal, pnlPctVal,
                // Refuerzo result: close photo only — it already shows the result trade's open line.
                tag!.IsReinforcementResult ? null : tag.EntryImagePath, closeChartPath);
        else
            sendClosePush = true; // after the trades-grid picture below: it goes with the charts and the ToS Imagen

        // Screenshot TradeLog (Trades + Logger section of the form) — scroll the just-closed row
        // into view first, per explicit request, so it's actually visible in the capture even if
        // the grid was scrolled elsewhere when the trade closed (CaptureTradeLogScreenshot just
        // renders whatever's currently on screen). Captured for Simulation trades too now (per
        // explicit request) — CaptureTradeLogScreenshot itself is purely local (no S3 involved),
        // so it's safe to reuse as-is; only the upload below stays real/demo-only.
        if (dgvTrades.Rows.Contains(row))
        {
            dgvTrades.CurrentCell = row.Cells[0];
            row.Selected = false; // avoid the blue selection highlight masking the gray closed-row color
        }
        await Task.Delay(100); // let UI settle
        var tradeLogPath = CaptureTradeLogScreenshot(symbol, type);
        if (sendClosePush)
            _ = SendTradeCloseTelegramPushAsync(symbol, tradeId, type, strike, closeType, entryPrice, exitBid, pnlVal, pnlPctVal, duration, closeChartPath, tradeLogPath);

        // RTH_PriceAction note: the Close of this trade, labeled with the moment it closed, with the TradeLog screenshot
        // (taken just above) under the charts. A Refuerzo group closes 3 rows together — only the combined result row
        // writes the entry, not its 2 source legs.
        if (_chartsTabForm != null && _chartsTabForm.Symbol == symbol
            && !(tag is { ReinforcementGroupId: not null, IsReinforcementResult: false }))
        {
            _chartsTabForm.RecordTradeInPriceAction(isOpen: false, now, tradeLogPath);
            if (!string.Equals(row.Cells["colTradeDemoReal"].Value?.ToString(), "Simulation", StringComparison.OrdinalIgnoreCase))
                _chartsTabForm.NoteTradeForOneMinute(isOpen: false, now, type, strike); // 1-minute note: Demo / Real only
        }
        // LogLine($"{nowStr} Screenshot: {tradeLogPath}", Color.DimGray);

        // Simulation trades stop here for S3/TradeHistoryStore — the Telegram push above is one
        // exception (per explicit request); the daily-log entry below is another (also per
        // explicit request) — writes straight to its own "_Sim_Trades.md" using the LOCAL entry/
        // close/trade-log snapshot paths already captured, no S3 URL needed. The upload below
        // stays real/demo-only — see RecordEntryAsync's matching isSimulation skip on the entry side.
        // The note's extras: the Open projection (start of the entry) and the pretend trades table at this close. A Refuerzo's two source legs do not
        // write them — the combined row does.
        string? noteProjection = null, noteTable = null;
        if (tag != null && !tag.IsReinforcementResult && tag.ReinforcementGroupId != null) { /* a source leg */ }
        else if (tag != null)
        {
            noteProjection = tag.ProjectionMd;
            // The 1-minute chart, when its window is open, goes to the right of the trades table (alone when the trade has no table)
            var oneMinutePath = _chartsTabForm != null && _chartsTabForm.Symbol == symbol ? await _chartsTabForm.CaptureOneMinuteWindowAsync() : null;
            var closingTrades = tag.RangeTrades ?? new List<PretendTrade>();
            foreach (var ct in closingTrades.Where(x => x.IsClicked)) ct.ApplyBid(exitBid); // the clicked trade closes at this exit Bid
            var table = PretendTrades.Table(type.ToUpperInvariant(), closingTrades, oneMinutePath);
            if (table.Length > 0) noteTable = table;
        }
        // The trade's own Demo / Real note (same layout as the practice one), besides the diary below.
        if (!isSimulation && tag is { FromChartsTab: true } && _chartsTabForm != null && _chartsTabForm.Symbol == symbol
            && !(tag is { ReinforcementGroupId: not null, IsReinforcementResult: false }))
        {
            var real = string.Equals(row.Cells["colTradeDemoReal"].Value?.ToString(), "Real", StringComparison.OrdinalIgnoreCase);
            var closedLocal = DateTime.Now;
            var (noteChart, noteGrid) = await _chartsTabForm.CaptureTradeNoteImagesAsync(real, closedLocal, "close");
            decimal.TryParse(row.Cells["colTradeEntryPrice"].Value?.ToString(), out var noteAsk);
            _chartsTabForm.WriteTradeNote(real, type.ToUpperInvariant(), strike, tag.ExpirationDate, tag.EntryTime, noteAsk, tag.EntrySpotPrice,
                noteProjection, tag.NoteOpenChart, tag.NoteOpenGrid, tag.EntryExtImagePath, closedLocal, exitBid, closeType,
                noteTable, noteChart, noteGrid, closeExtPath);
        }
        if (isSimulation)
        {
            DailyTradeLogWriter.AppendSimTrade(symbol, type, tag?.EntryTime ?? now, tag?.EntryImagePath, closeChartPath, tradeLogPath,
                tag?.EntryExtImagePath, closeExtPath, noteProjection, noteTable);
            return;
        }

        // Uploads Close + TradeLog (fire-and-forget, doesn't block the row from showing "Closed"),
        // then appends today's Obsidian daily-trade-log entry once both S3 URLs are actually known
        // — EntryImageUrl is already set from when the trade opened.
        _ = UploadCloseTradeLogAndAppendDailyAsync(closeChartPath, tradeLogPath, symbol, type, tradeId, nowStr, tag?.EntryExtImagePath, closeExtPath, noteProjection, noteTable);
    }

    private async Task UploadCloseTradeLogAndAppendDailyAsync(string? closeChartPath, string tradeLogPath,
        string symbol, string type, int tradeId, string nowStr, string? openExtPath = null, string? closeExtPath = null, string? projectionMd = null, string? tradesTableMd = null)
    {
        if (closeChartPath != null)
            await UploadScreenshotAsync(closeChartPath, symbol, type, tradeId, nowStr, TradeImageKind.Close);
        await UploadScreenshotAsync(tradeLogPath, symbol, type, tradeId, nowStr, TradeImageKind.TradeLog);

        if (tradeId == 0) return;
        var trade = TradeHistoryStore.Load().FirstOrDefault(t => t.Id == tradeId);
        if (trade != null) DailyTradeLogWriter.AppendTrade(trade, openExtPath, closeExtPath, projectionMd, tradesTableMd);
    }

    // Combined snapshot of the 3 live charts (1h / 15m RTH / 15m RTH+Overnight) rendered via the
    // WebView2 form itself — not a screen capture — only if a MultiChartForm for this symbol
    // happens to be open. Best-effort: never blocks the trade flow. Filename matches
    // CaptureTradeLogScreenshot's format ({Symbol}_{OptionType}_{timestamp}_{Tag}.png) so all 3
    // screenshots a trade ever gets (Entry, Close, TradeLog) look consistent. Returns the saved
    // file path (or null if nothing was captured) so callers can upload/reuse it.
    private async Task<string?> SaveTradeChartSnapshotAsync(string symbol, string optionType, string tag)
    {
        try
        {
            Bitmap? combined;
            // Popup Live Chart window (3 panels) takes priority when open; the Charts tab's own
            // 2-panel combined image (panel 1 + 2) is only used as a fallback when no popup exists
            // for this symbol, per explicit request.
            if (_liveChartForms.TryGetValue(symbol, out var chartForm) && !chartForm.IsDisposed)
                combined = await chartForm.CaptureCombinedChartImageAsync();
            else if (_chartsTabForm != null && _chartsTabForm.Symbol == symbol)
                combined = await _chartsTabForm.CaptureCombinedChartImageAsync();
            else
                return null;

            using var _ = combined;
            if (combined == null) return null;

            var folder = Path.Combine(@"C:\OptionsData\ChartSnapshots", symbol);
            Directory.CreateDirectory(folder);
            var fileName = $"{symbol}_{optionType}_{DateTime.Now:yyyyMMdd_HHmmss}_{tag}.png";
            var filePath = Path.Combine(folder, fileName);

            // Per explicit request: stamp the close date onto the "Close" snapshot — the whole
            // trade entry now gets filed under the day it OPENED (see DailyTradeLogWriter), so a
            // trade that closed on a LATER day needs something visible in the image itself to
            // flag that, instead of only being inferable from the ExitTime cell in the grid.
            if (tag == "Close")
            {
                using var g = Graphics.FromImage(combined);
                var text = $"Cerrado: {DateTime.Now:yyyy-MM-dd}";
                using var font = new Font("Segoe UI", 11f, FontStyle.Bold);
                var size = g.MeasureString(text, font);
                var x = combined.Width - size.Width - 8f;
                var y = combined.Height - size.Height - 8f;
                using var backBrush = new SolidBrush(Color.FromArgb(160, 0, 0, 0));
                g.FillRectangle(backBrush, x - 4f, y - 2f, size.Width + 8f, size.Height + 4f);
                using var textBrush = new SolidBrush(Color.FromArgb(255, 255, 235, 59)); // yellow
                g.DrawString(text, font, textBrush, x, y);
            }

            combined.Save(filePath, System.Drawing.Imaging.ImageFormat.Png);
            return filePath;
        }
        catch
        {
            // Best-effort — a chart-snapshot failure (WebView2 not ready, form closing, etc.)
            // must never block or fail the trade flow.
            return null;
        }
    }

    // Captures the "_Entry" 3-chart snapshot and uploads it to S3 — mirrors the "_Close" path in
    // CloseTradeRowAsync. Fire-and-forget from RecordEntryAsync, same as every other upload here.
    private async Task UploadEntryChartSnapshotAsync(string symbol, string optionType, int tradeId, string timeStr)
    {
        var path = await SaveTradeChartSnapshotAsync(symbol, optionType, "Entry");
        if (path != null)
            await UploadScreenshotAsync(path, symbol, optionType, tradeId, timeStr, TradeImageKind.Entry);
    }

    // Pushes a Telegram photo (the "_Close" 3-chart snapshot CloseTradeRowAsync already captured
    // and uploaded — imagePath is null if no Live Chart was open, in which case there's nothing
    // to attach) with a caption describing the closed trade — symbol, side, strike, entry/exit,
    // PnL$ and PnL%, duration. Best-effort, fire-and-forget from the caller: a failed/misconfigured
    // push must never affect the trade-close flow itself (which has already committed by now).
    private async Task SendTradeCloseTelegramPushAsync(
        string symbol, int tradeId, string optionType, string strike, string closeType,
        decimal entryPrice, decimal exitPrice, decimal pnl, decimal pnlPercent, TimeSpan duration,
        string? imagePath, string? tradeLogPath)
    {
        try
        {
            if (!IsTelegramEnabledFor(symbol)) return; // the symbol's Telegram checkbox is off: no pushes at all

            var pnlSign = pnl >= 0 ? "+" : string.Empty;
            var caption =
                $"{symbol} {optionType} {strike} — Closed ({closeType})\n" +
                $"Entry: {entryPrice:F2}  Exit: {exitPrice:F2}\n" +
                $"PnL: {pnlSign}{pnl:F2} ({pnlSign}{pnlPercent:F1}%)\n" +
                $"Duration: {duration:hh\\:mm\\:ss}";

            // One message after the other: the charts (panels 1 + 2), the trades grid and the ToS Imagen of the symbol (when its window is open).
            var images = new List<(string Path, string Label)>();
            if (imagePath != null) images.Add((imagePath, "Charts 1h / 15m"));
            if (tradeLogPath != null) images.Add((tradeLogPath, "Grid de trades"));
            if (_chartsTabForm != null && _chartsTabForm.Symbol == symbol && await _chartsTabForm.CaptureTosImageFileAsync() is { } tosPath)
                images.Add((tosPath, "ToS Imagen"));
            await SendClosePhotosAsync(symbol, caption, images);
        }
        catch
        {
            // Best-effort — never let a Telegram/network failure affect the already-closed trade.
        }
    }

    // The photos of a closed trade or practice, one message after the other (the caption of the result, then the label of each picture).
    // The symbol's Telegram checkbox gates it. Never throws.
    internal static async Task SendClosePhotosAsync(string symbol, string caption, List<(string Path, string Label)> images)
    {
        try
        {
            if (images.Count == 0 || !IsTelegramEnabledFor(symbol)) return;
            var (botToken, chatId) = TelegramSettingsStore.Load();
            if (string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(chatId)) return;
            await SendDescriptionAndPhotosAsync(botToken, chatId, symbol, "TradeClose", caption, images.Select(i => i.Path));
        }
        catch { /* best-effort: a Telegram / network failure never touches the closed trade */ }
    }

    // The description once, as its own text message, and then each picture with no caption. Every message id is kept so
    // "Eliminar pushes de Telegram" removes them all.
    private static async Task SendDescriptionAndPhotosAsync(string botToken, string chatId, string symbol, string kind, string description, IEnumerable<string> paths)
    {
        void Keep(bool ok, long? messageId)
        {
            if (ok && messageId.HasValue) TelegramPushStore.Append(new TelegramPush(messageId.Value, chatId, symbol, kind, DateTime.Now));
        }
        var (sent, _, textId) = await TelegramNotifier.SendAsync(botToken, chatId, description, symbol);
        Keep(sent, textId);
        foreach (var path in paths)
        {
            var (ok, _, messageId) = await TelegramNotifier.SendPhotoAsync(botToken, chatId, path);
            Keep(ok, messageId);
        }
    }

    // Same-day (0DTE) Simulation trade that expired unattended (never manually closed) — per
    // explicit request, pushes BOTH the entry and close chart snapshots (Telegram has no
    // multi-photo caption API, so this sends the description and then two photo messages, entry first), with a
    // description that's explicit about this being a Simulation-only expiration, not a real/demo trade.
    private async Task SendSimulationExpiredTelegramPushAsync(
        string symbol, string optionType, string strike, decimal entryPrice, decimal exitPrice,
        decimal pnl, decimal pnlPercent, string? entryImagePath, string? closeImagePath)
    {
        try
        {
            if (entryImagePath == null && closeImagePath == null) return; // nothing to attach
            if (!IsTelegramEnabledFor(symbol)) return; // the symbol's Telegram checkbox is off: no pushes at all

            var (botToken, chatId) = TelegramSettingsStore.Load();
            if (string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(chatId)) return;

            var pnlSign = pnl >= 0 ? "+" : string.Empty;
            var caption =
                $"⚠️ {symbol} {optionType} {strike} — Trade Simulación EXPIRÓ sin cerrar (0DTE)\n" +
                $"Entry: {entryPrice:F2}  Exit: {exitPrice:F2}\n" +
                $"PnL: {pnlSign}{pnl:F2} ({pnlSign}{pnlPercent:F1}%)";

            await SendDescriptionAndPhotosAsync(botToken, chatId, symbol, "SimulationExpired", caption,
                new[] { entryImagePath, closeImagePath }.OfType<string>());
        }
        catch
        {
            // Best-effort — never let a Telegram/network failure affect the already-closed trade.
        }
    }

    private string CaptureTradeLogScreenshot(string symbol, string optionType)
    {
        var folder = Path.Combine(@"C:\Screenshots", DateTime.Now.ToString("yyyyMMdd"));
        Directory.CreateDirectory(folder);

        var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var fileName  = $"{symbol}_{optionType}_{timestamp}_TradeLog.png";
        var filePath  = Path.Combine(folder, fileName);

        // Renders grpTrades + grpLogger directly via the form's own drawing (Control.DrawToBitmap)
        // instead of CopyFromScreen — works even if the window is minimized, occluded, or off-screen.
        using var tradesBmp = new Bitmap(grpTrades.Width, grpTrades.Height);
        grpTrades.DrawToBitmap(tradesBmp, new Rectangle(Point.Empty, grpTrades.Size));

        using var loggerBmp = new Bitmap(grpLogger.Width, grpLogger.Height);
        grpLogger.DrawToBitmap(loggerBmp, new Rectangle(Point.Empty, grpLogger.Size));

        var width  = Math.Max(tradesBmp.Width, loggerBmp.Width);
        var height = tradesBmp.Height + loggerBmp.Height;
        using var combined = new Bitmap(width, height);
        using (var g = Graphics.FromImage(combined))
        {
            g.Clear(Color.White);
            g.DrawImage(tradesBmp, 0, 0);
            g.DrawImage(loggerBmp, 0, tradesBmp.Height);
        }
        combined.Save(filePath, System.Drawing.Imaging.ImageFormat.Png);

        return filePath;
    }

    // Manual "save the whole window" snapshot, triggered by clicking the clock label next to
    // Start Polling/Fetch Quotes. DrawToBitmap (not CopyFromScreen) so it still works if the
    // window is minimized/occluded — same technique CaptureTradeLogScreenshot above already uses.
    private void LblLastUpdate_Click(object? sender, EventArgs e)
    {
        var symbol = _selectedTicker.Symbol;
        var folder = Path.Combine(@"C:\OptionsData\ChartSnapshots", symbol);
        Directory.CreateDirectory(folder);

        var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var filePath  = Path.Combine(folder, $"{symbol}_{timestamp}_WholeUI.png");

        using var bmp = new Bitmap(Width, Height);
        DrawToBitmap(bmp, new Rectangle(Point.Empty, Size));
        bmp.Save(filePath, System.Drawing.Imaging.ImageFormat.Png);

        LogLine($"{DateTime.Now:HH:mm:ss} [Screenshot] Whole UI saved: {filePath}", Color.Cyan);
    }

    // (Re)builds one row (button + 2 coord textboxes) per symbol currently in the Tickers table,
    // preloading whatever coordinates were already saved for that symbol. Called at startup and
    // whenever the Tickers table is saved, so adding/removing a ticker keeps this in sync.
    private void LoadCoordsButtons()
    {
        pnlCoordsRows.Controls.Clear();
        _coordsTextboxes.Clear();
        _coordsButtons.Clear();

        var saved = ScreenCoordsStore.Load();
        var symbols = TickerSettingsStore.Load()
            .Select(t => t.Symbol.ToUpperInvariant())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct()
            .ToList();

        var y = 2;
        foreach (var symbol in symbols)
        {
            var btn = new Button
            {
                Text     = symbol,
                Location = new Point(5, y),
                Size     = new Size(60, 23),
                Tag      = symbol
            };
            btn.Click += BtnCoords_Click;

            var t1 = new TextBox { Location = new Point(73, y),  Size = new Size(80, 23), ReadOnly = true };
            var t2 = new TextBox { Location = new Point(161, y), Size = new Size(80, 23), ReadOnly = true };
            if (saved.TryGetValue(symbol, out var tc))
            {
                t1.Text = tc.Coords1;
                t2.Text = tc.Coords2;
            }

            pnlCoordsRows.Controls.Add(btn);
            pnlCoordsRows.Controls.Add(t1);
            pnlCoordsRows.Controls.Add(t2);

            _coordsTextboxes[symbol] = (t1, t2);
            _coordsButtons.Add(btn);

            y += 32;
        }
    }

    private void BtnSaveCoords_Click(object? sender, EventArgs e)
    {
        var coords = _coordsTextboxes.ToDictionary(
            kv => kv.Key,
            kv => new TickerCoords(kv.Value.T1.Text, kv.Value.T2.Text));
        ScreenCoordsStore.Save(coords);

        MessageBox.Show("Coordinates saved.", "Saved", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void BtnResetCoords_Click(object? sender, EventArgs e)
    {
        foreach (var (t1, t2) in _coordsTextboxes.Values)
            t1.Text = t2.Text = string.Empty;

        var current = ScreenCoordsStore.Load();
        foreach (var symbol in _coordsTextboxes.Keys)
            current[symbol] = new TickerCoords(string.Empty, string.Empty);
        ScreenCoordsStore.Save(current);
    }

    private void BtnCoords_Click(object? sender, EventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string symbol) return;
        if (!_coordsTextboxes.TryGetValue(symbol, out var targets)) return;

        _coordsTarget1    = targets.T1;
        _coordsTarget2    = targets.T2;
        _coordsClickCount = 0;
        _coordsLeftWasDown = IsPrimaryMouseButtonDown(); // a press already in progress is not a capture click

        // Change cursor to crosshair to indicate capture mode
        this.Cursor = Cursors.Cross;

        // Poll mouse clicks via timer every 50ms
        _coordsCaptureTimer?.Stop();
        _coordsCaptureTimer = new System.Windows.Forms.Timer { Interval = 50 };
        _coordsCaptureTimer.Tick += CoordsCaptureTick;
        _coordsCaptureTimer.Start();

        btn.BackColor = Color.Yellow;
        btn.Text = btn.Text + " ...";
    }

    // One click = one press EDGE (up -> down), read from the global async key state, so a click anywhere on the screen
    // counts (also on another program's window) and a press that is still held on the next 50 ms tick is not a second
    // click. The old version waited for the release with DoEvents inside the tick, which let the timer fire again
    // during the same press and filled BOTH textboxes with the first click.
    private bool _coordsLeftWasDown;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private static bool IsPrimaryMouseButtonDown() =>
        (GetAsyncKeyState(SystemInformation.MouseButtonsSwapped ? 0x02 : 0x01) & 0x8000) != 0; // VK_RBUTTON when buttons are swapped

    private void CoordsCaptureTick(object? sender, EventArgs e)
    {
        var down = IsPrimaryMouseButtonDown();
        var pressedNow = down && !_coordsLeftWasDown;
        _coordsLeftWasDown = down;
        if (!pressedNow) return;

        var pos = Control.MousePosition;

        if (_coordsClickCount == 0)
        {
            _coordsTarget1!.Text = $"{pos.X},{pos.Y}";
            _coordsClickCount = 1;
        }
        else
        {
            _coordsTarget2!.Text = $"{pos.X},{pos.Y}";
            StopCoordsCapture();
        }
    }

    private void StopCoordsCapture()
    {
        _coordsCaptureTimer?.Stop();
        _coordsCaptureTimer = null;
        this.Cursor = Cursors.Default;

        // Reset every dynamically-generated coords button's appearance.
        foreach (var b in _coordsButtons)
        {
            b.BackColor = SystemColors.Control;
            b.Text = b.Text.Replace(" ...", string.Empty);
        }
    }

    // Dual-writes every trade to TradeHistoryStore alongside the API call — first step toward
    // being able to run without the EC2 backend. The API stays the source of truth for the id
    // whenever it's reachable; if it isn't (apiTradeId stays 0), TradeHistoryStore.Add assigns a
    // local negative id instead of losing the trade, and THAT becomes the id used everywhere else
    // (OpenTradesStore, screenshots, close) for the rest of this trade's life.
    // sendToApi=false (MultiChartForm's "AWS" checkbox off) skips the POST entirely — same
    // negative-id fallback as an unreachable API, which UploadScreenshotAsync/the close Telegram
    // push already treat as "keep this trade fully local" (see those call sites).
    private async Task<int> SaveTradeToApiAsync(string symbol, string rowType, string strike, decimal ask,
        int contracts, int level, decimal targetPct, DateTime entryTime, bool isDemo = false, bool sendToApi = true)
    {
        var ticker = _selectedTicker!;
        var expDate = ExpirationDateResolver.Resolve(ticker.ExpDate);
        var apiTradeId = 0;

        // API send bypassed, per explicit request (same change as Form1_Load's login bypass — the
        // API login was disabled there too, so this POST would just fail auth anyway). Left
        // commented, not deleted. apiTradeId simply stays 0 below, which TradeHistoryStore.Add
        // already treats as "assign a local negative id instead" — the same fallback this trade
        // would take today if sendToApi were false (AWS checkbox off) or the API were unreachable,
        // so CloseTradeInApiAsync/UploadScreenshotAsync (both gated on tradeId > 0) automatically
        // stay local-only too, with zero changes needed there.
        /*
        if (sendToApi)
        try
        {
            var optionType = rowType == "CALL"
                ? OptionsTrader.Domain.Enums.OptionType.Call
                : OptionsTrader.Domain.Enums.OptionType.Put;

            var payload = new
            {
                Symbol         = symbol,
                OptionType     = (int)optionType,
                StrikePrice    = decimal.Parse(strike),
                SpotPrice      = _lastSpotPrice,
                ExpirationDate = expDate.ToString("yyyy-MM-dd"),
                EntryPrice     = ask,
                EntryTime      = entryTime,
                Contracts      = contracts,
                Level          = level,
                TargetPercent  = targetPct,
                IsDemo         = isDemo,
                Broker         = 0
            };

            var response = await _apiHttpClient.PostAsJsonAsync($"{ApiBaseUrl}/trades", payload);
            var json = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
                this.Invoke(() => LogLine($"API Error {(int)response.StatusCode}: {json}", Color.Red));
            else
            {
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                apiTradeId = doc.RootElement.GetProperty("id").GetInt32();
            }
        }
        catch (Exception ex)
        {
            this.Invoke(() => LogLine($"API Exception: {ex.Message}", Color.Red));
        }
        */

        return TradeHistoryStore.Add(new TradeRecord(
            Id: apiTradeId, Symbol: symbol, OptionType: rowType, StrikePrice: decimal.Parse(strike),
            SpotPrice: _lastSpotPrice, ExpirationDate: expDate, EntryPrice: ask, ExitPrice: null,
            EntryTime: entryTime, Contracts: contracts, Level: level, TargetPercent: targetPct,
            Duration: null, Pnl: null, PnlPercent: null, IsDemo: isDemo, Broker: "Schwab"));
    }

    private async Task CloseTradeInApiAsync(int tradeId, decimal exitPrice, decimal pnl, decimal pnlPercent, TimeSpan duration)
    {
        // tradeId can be a local-only negative id (see SaveTradeToApiAsync) if the API was
        // unreachable at open time — nothing to PATCH on the API for those, but still record the
        // close locally so the trade's full lifecycle isn't lost.
        if (tradeId > 0)
        {
            try
            {
                var payload = new
                {
                    ExitPrice  = exitPrice,
                    PnL        = pnl,
                    PnLPercent = pnlPercent,
                    Duration   = TimeSpan.FromSeconds(Math.Floor(duration.TotalSeconds))
                };
                await _apiHttpClient.PatchAsJsonAsync($"{ApiBaseUrl}/trades/{tradeId}/close", payload);
            }
            catch { }
        }

        TradeHistoryStore.Close(tradeId, exitPrice, pnl, pnlPercent, duration);
    }

    // kind, when given, also saves the resulting S3 URL onto the local TradeHistoryStore record
    // (EntryImageUrl/CloseImageUrl/TradeLogImageUrl) — this is what lets the trade-detail view
    // show all 3 images without needing the API, once a trade is uploaded through this path.
    // tradeId <= 0 (MultiChartForm's "AWS" checkbox off at open time, or a genuinely unreachable
    // API/SaveTradeToApiAsync fallback — same signal either way) means this trade never leaves the
    // machine: no S3 upload, no /screenshots POST. It still needs a viewable path though, so the
    // local file itself (as a file:// URI) is saved onto TradeHistoryStore instead of an S3 URL —
    // that's what lets TradeDetailForm and the DailyTradeLogWriter .md still show the images.
    private async Task UploadScreenshotAsync(string localPath, string symbol, string optionType, int tradeId, string timeStr, TradeImageKind? kind = null)
    {
        if (tradeId <= 0)
        {
            if (kind.HasValue)
                TradeHistoryStore.SetImageUrl(tradeId, kind.Value, new Uri(localPath).AbsoluteUri);
            return;
        }

        try
        {
            var aws = AwsSettingsStore.Load();
            if (string.IsNullOrEmpty(aws.AccessKey))
            {
                this.Invoke(() => LogLine($"{timeStr} Screenshot NOT uploaded — AWS credentials missing in Settings.", Color.Orange));
                return;
            }

            var s3Client = new AmazonS3Client(
                aws.AccessKey, aws.SecretKey,
                Amazon.RegionEndpoint.GetBySystemName(aws.Region));

            var folder    = DateTime.Now.ToString("yyyyMMdd");
            var fileName  = Path.GetFileName(localPath);
            var s3Key     = $"screenshots/{folder}/{fileName}";

            using var stream = File.OpenRead(localPath);
            await s3Client.PutObjectAsync(new PutObjectRequest
            {
                BucketName  = aws.BucketName,
                Key         = s3Key,
                InputStream = stream,
                ContentType = "image/png"
            });

            var s3Url = $"https://{aws.BucketName}.s3.amazonaws.com/{s3Key}";

            if (kind.HasValue && tradeId != 0)
                TradeHistoryStore.SetImageUrl(tradeId, kind.Value, s3Url);

            if (tradeId > 0)
            {
                var payload = new { TradeId = tradeId, Symbol = symbol, S3Url = s3Url };
                var response = await _apiHttpClient.PostAsJsonAsync($"{ApiBaseUrl}/screenshots", payload);
                if (!response.IsSuccessStatusCode)
                {
                    var err = await response.Content.ReadAsStringAsync();
                    this.Invoke(() => LogLine($"Screenshot API Error {(int)response.StatusCode}: {err}", Color.Red));
                }
            }

            // this.Invoke(() => LogLine($"{timeStr} Uploaded: {s3Url}", Color.DimGray));
        }
        catch (Exception ex)
        {
            // this.Invoke(() => LogLine($"{timeStr} S3 upload failed: {ex.Message}", Color.Red));
        }
    }

    private void LogLine(string text, Color color)
    {
        rtbLogger.SelectionStart  = rtbLogger.TextLength;
        rtbLogger.SelectionLength = 0;
        rtbLogger.SelectionColor  = color;
        rtbLogger.AppendText(text + Environment.NewLine);
        rtbLogger.ScrollToCaret();
    }


    // CALL is ITM once spot crosses above the strike; PUT is ITM once spot crosses below it.
    // Colored red (OTM) / green (ITM) — called both at entry (with that moment's spot) and on
    // every poll tick while the trade is open.
    private static void SetMoneyness(DataGridViewRow row, string rowType, decimal strike, decimal spot)
    {
        var cell = row.Cells["colTradeMoneyness"];
        var isItm = rowType == "CALL" ? spot > strike : spot < strike;
        cell.Value           = isItm ? "ITM" : "OTM";
        cell.Style.ForeColor = isItm ? Color.Green : Color.Red;
    }

    // Extends the row's Min/Max PnL% columns if the given value is a new low/high — but Min only
    // ever tracks NEGATIVE values and Max only ever tracks POSITIVE ones. A trade that's never
    // been profitable leaves Max blank (no positive value to show) rather than showing "the least
    // negative point reached"; same idea mirrored for Min if it's never gone negative.
    // Session-only — not persisted to OpenTradesStore, so it resets if the app restarts mid-trade.
    // whenText (HH:mm:ss) is when this new record happened — stored as the cell's tooltip, so
    // hovering Min/Max shows the exact time it was reached (TwoPanelChartsControl's mirror grid
    // copies ToolTipText too).
    private static void UpdatePnLMinMax(DataGridViewRow row, decimal pnlPct, string whenText)
    {
        var minCell = row.Cells["colTradePnLMin"];
        var maxCell = row.Cells["colTradePnLMax"];

        if (pnlPct < 0 && (!decimal.TryParse(minCell.Value?.ToString(), out var min) || pnlPct < min))
        {
            minCell.Value             = pnlPct.ToString("F1");
            minCell.Style.ForeColor   = Color.Red;
            minCell.ToolTipText       = whenText; // just the time — the cell itself already shows "Min"/the value
        }

        if (pnlPct > 0 && (!decimal.TryParse(maxCell.Value?.ToString(), out var max) || pnlPct > max))
        {
            maxCell.Value             = pnlPct.ToString("F1");
            maxCell.Style.ForeColor   = Color.Green;
            maxCell.ToolTipText       = whenText; // just the time — the cell itself already shows "Max"/the value
        }
    }

    private void UpdateTradesPnL(Dictionary<(string, decimal, DateOnly), OptionQuoteDto> callMap,
                                  Dictionary<(string, decimal, DateOnly), OptionQuoteDto> putMap)
    {
        var rowsToClose = new List<(DataGridViewRow Row, decimal CurrentBid)>();
        var stopRows = new List<DataGridViewRow>();

        foreach (DataGridViewRow row in dgvTrades.Rows)
        {
            // Skip closed trades
            if (!string.IsNullOrEmpty(row.Cells["colTradeExitTime"].Value?.ToString())) continue;

            var type = row.Cells["colTradeType"].Value?.ToString() ?? string.Empty;
            if (!decimal.TryParse(row.Cells["colTradeStrike"].Value?.ToString(), out var strike)) continue;
            if (!decimal.TryParse(row.Cells["colTradeEntryPrice"].Value?.ToString(), out var entryPrice)) continue;
            if (!decimal.TryParse(row.Cells["colTradeContracts"].Value?.ToString(), out var contracts)) continue;
            // The trade's OWN expiration (see TradeRowTag) — never fall back to "whatever expiration
            // happens to be in the map for this strike" (see this method's caller for why).
            if (row.Tag is not TradeRowTag tag || tag.ExpirationDate == default) continue;

            var key = (type, strike, tag.ExpirationDate);
            decimal currentBid = 0;

            if (type == "CALL" && callMap.TryGetValue(key, out var callQ))
                currentBid = callQ.Bid;
            else if (type == "PUT" && putMap.TryGetValue(key, out var putQ))
                currentBid = putQ.Bid;
            else continue;

            var pnl        = Math.Round((currentBid - entryPrice) * contracts * 100, 2);
            var pnlPct     = entryPrice > 0 ? Math.Round((currentBid - entryPrice) / entryPrice * 100, 1) : 0;

            if (tag.RangeTrades is { Count: > 0 } pretend)
            {
                var pretendMap = type == "CALL" ? callMap : putMap;
                foreach (var pt in pretend)
                    if (pretendMap.TryGetValue((type, pt.Strike, tag.ExpirationDate), out var pq)) pt.ApplyBid(pq.Bid, pq.SpotPrice);
            }

            row.Cells["colTradeCBid"].Value                  = currentBid.ToString("F2");
            row.Cells["colTradeCBid"].Style.ForeColor        = Color.Orange;
            row.Cells["colTradeCBid"].Style.Font             = new Font(dgvTrades.Font, FontStyle.Bold);
            row.Cells["colTradePnL"].Value        = pnl.ToString("F2");
            row.Cells["colTradePnLPercent"].Value = pnlPct.ToString("F1");

            // Color PnL
            row.Cells["colTradePnL"].Style.ForeColor        = pnl >= 0 ? Color.Green : Color.Red;
            row.Cells["colTradePnLPercent"].Style.ForeColor = pnlPct >= 0 ? Color.DarkGreen : Color.Red;
            row.Cells["colTradePnLPercent"].Style.Font      = new Font(dgvTrades.Font, FontStyle.Bold);

            UpdatePnLMinMax(row, pnlPct, DateTime.Now.ToString("HH:mm:ss"));
            SetMoneyness(row, type, strike, _lastSpotPrice);

            // Auto-close when the current bid reaches the target price (T_Bid).
            // Plain real trades (no target order) are manual-close only; Trade-Target rows still
            // auto-close here to mirror the real LIMIT order closing on the server.
            var suppressAutoClose = row.Tag is TradeRowTag { SuppressAutoClose: true };
            // StopLoss% (typed in the Charts tab) works for every trade, with or without a target.
            if (!ChainStale && row.Tag is TradeRowTag { StopLossPct: { } stop, StopFired: false } && currentBid > 0 && pnlPct <= -stop)
            {
                stopRows.Add(row);
            }
            else if (!suppressAutoClose
                && !ChainStale // a frozen chain must not close trades at the first fresh poll (seen 19-oct 10:18:19)
                && decimal.TryParse(row.Cells["colTradeTBid"].Value?.ToString(), out var targetBid)
                && targetBid > 0 && currentBid >= targetBid)
            {
                rowsToClose.Add((row, currentBid));
            }
        }

        foreach (var row in stopRows) FireStopLoss(row);

        // Fire target closes after iterating so the loop isn't re-entered mid-enumeration.
        // Refuerzo groups: all 3 linked rows share the same (Type, Strike) quote, so they can all
        // independently qualify for auto-close in the SAME pass — dedupe by group so the group only
        // gets closed once (closing every still-open row in it), instead of once per qualifying row.
        var closedReinforcementGroups = new HashSet<int>();
        foreach (var (row, currentBid) in rowsToClose)
        {
            if (row.Tag is TradeRowTag { ReinforcementGroupId: { } groupId })
            {
                if (!closedReinforcementGroups.Add(groupId)) continue;
                var groupRows = dgvTrades.Rows.Cast<DataGridViewRow>()
                    .Where(r => r.Tag is TradeRowTag t && t.ReinforcementGroupId == groupId
                        && string.IsNullOrEmpty(r.Cells["colTradeExitTime"].Value?.ToString()))
                    .ToList();
                // Only THIS row actually reached its own T_Bid — the other rows in the group almost
                // certainly haven't reached THEIRS yet (different entry price => different target).
                // Close every row in the group at the shared live currentBid instead of letting
                // CloseTradeRowAsync fall back to each row's own (unmet) T_Bid — see its own
                // exitPriceOverride comment for why that would otherwise fabricate PnL.
                foreach (var groupRow in groupRows)
                    _ = CloseTradeRowAsync(groupRow, "TARGET", exitPriceOverride: currentBid);
            }
            else
            {
                _ = CloseTradeRowAsync(row, "TARGET");
            }
        }
    }

    private async void BtnFetchQuotes_Click(object? sender, EventArgs e)
    {
        if (_selectedTicker == null)
        {
            MessageBox.Show("Please select a ticker first.", "No Ticker Selected", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var creds = SchwabCredentialsStore.Load();
        if (string.IsNullOrEmpty(creds.ApiKey) || string.IsNullOrEmpty(creds.ApiSecret))
        {
            MessageBox.Show("Schwab API credentials are not configured.", "Missing Credentials", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var expDate = ExpirationDateResolver.Resolve(_selectedTicker.ExpDate);
        lblExpDate.Text = $"ExpDate: {expDate:yyyy-MM-dd}";
        lblLastUpdate.Text = DateTime.Now.ToString("hh:mm:ss tt");
        if (_lblChartsPollingTime != null) _lblChartsPollingTime.Text = lblLastUpdate.Text;

        btnFetchQuotes.Enabled = false;
        dgvQuotes.Rows.Clear();

        try
        {
            await FetchAndUpdateQuotesAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Error fetching quotes: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            btnFetchQuotes.Enabled = true;
        }
    }

    private static decimal GetPositionSize(BalanceMode mode)
    {
        var balance = BalanceStore.Load(mode);
        if (!decimal.TryParse(PositionSizeSettingsStore.Load(), out var pct)) return 0;
        return BalanceStore.PositionAmount(mode, balance, pct);
    }

    /// Formats spread: removes "0." prefix and leading zeros.
    /// 0.01 → "1", 0.05 → "5", 0.10 → "10", 1.00 → "100"
    private static string FormatStrike(decimal value) =>
        value % 1 == 0 ? value.ToString("F0") : value.ToString("F2");

    internal static string FormatSprd(decimal value)
    {
        // Round to 2 decimals first to avoid floating point issues (e.g. 0.36-0.35 = 0.009999...)
        var rounded = Math.Round(value, 2);
        var digits  = rounded.ToString("F2").Replace(".", ""); // "001", "005", "010", "100"
        var trimmed = digits.TrimStart('0');
        return string.IsNullOrEmpty(trimmed) ? "0" : trimmed;
    }

    private static string CalcContracts(decimal positionSize, decimal ask)
    {
        if (ask <= 0 || positionSize <= 0) return "0";
        // Floor, not round — Position Size % is a risk cap, so rounding up could spend more
        // than the configured budget (e.g. $300 @ 1.18 = 2.54 contracts must stay at 2, not 3).
        var contracts = Math.Floor(positionSize / (ask * 100));
        return contracts.ToString("F0");
    }

    // Without a mode: the one of the trade radios (the Conts column).
    internal static string GetContractsValue(decimal ask) => GetContractsValue(ask, CurrentBalanceMode);

    internal static string GetContractsValue(decimal ask, BalanceMode mode)
    {
        var selected = ContractsSettingsStore.Load(mode);
        if (selected != "PositionSize" && int.TryParse(selected, out var fixedCount))
            return fixedCount.ToString();
        return CalcContracts(GetPositionSize(mode), ask);
    }

    private void BtnSaveTickers_Click(object? sender, EventArgs e)
    {
        dgvTickers.EndEdit();
        // the grid only shows 4 of a ticker's settings: the others (polling, strike count, AWS, Telegram, daily lines) are kept from the file
        var saved = TickerSettingsStore.Load();
        var tickers = new List<TickerEntry>();
        foreach (DataGridViewRow r in dgvTickers.Rows)
        {
            string Cell(string name) => r.Cells[name].Value?.ToString()?.Trim() ?? string.Empty;
            var symbol = Cell("colSymbol");
            if (symbol.Length == 0) continue; // an empty row (or a ticker being removed by clearing its symbol)
            var entry = saved.FirstOrDefault(t => t.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
                        ?? new TickerEntry(symbol, string.Empty, string.Empty, string.Empty);
            tickers.Add(entry with { Symbol = symbol, Low = Cell("colLow"), High = Cell("colHigh"), ExpDate = Cell("colExpDate") });
        }

        TickerSettingsStore.Save(tickers);
        LoadTickers();
        LoadTickerButtons();
        LoadCoordsButtons();
    }
}
