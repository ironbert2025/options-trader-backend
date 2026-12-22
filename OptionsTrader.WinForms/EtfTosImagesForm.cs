using OptionsTrader.Application.DTOs.Streaming;
using OptionsTrader.Application.Interfaces;
using OptionsTrader.Infrastructure.Schwab;

namespace OptionsTrader.WinForms;

// SPY / QQQ / IWM / DIA "ToS Imagen" together, 2 x 2: each cell is the same ToSImageForm as for the other symbols (its own folder,
// calibration, zones, arrows and zone journal), embedded. The candles are kept here (history + the shared live feed), so no tab of those
// symbols has to be open. The P-Lines drawn here belong to this window. A rebound signal sends that ETF's image to Telegram.
internal sealed class EtfTosImagesForm : Form
{
    private static readonly string[] Symbols = { "SPY", "QQQ", "IWM", "DIA" };
    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");

    private readonly Dictionary<string, MinuteCandleStore> _stores = Symbols.ToDictionary(s => s, _ => new MinuteCandleStore());
    private readonly Dictionary<string, List<CandleData>> _history = new();

    private Control? _toolbar;

    // Panel 2's candle width (CSS px per candle) of the Charts tab that opened this window: every cell draws its candles that wide.
    public Func<Task<double?>>? BarSpacing { get; set; }

    public EtfTosImagesForm(SchwabStreamerClient historyClient, ICandleFeed liveFeed)
    {
        Text = "ToS Imagen — SPY / QQQ / IWM / DIA";
        BackColor = Color.Black;
        // a normal window just big enough for the four charts (inside the screen); WindowPlacement then keeps what the user chooses
        var screen = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        ClientSize = new Size(Math.Min(1120, screen.Width - 20), Math.Min(830, screen.Height - 40));
        StartPosition = FormStartPosition.CenterScreen;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2 };
        for (var i = 0; i < 2; i++)
        {
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
        }
        Controls.Add(layout);

        var cells = new List<ToSImageForm>();
        for (var i = 0; i < Symbols.Length; i++)
        {
            var symbol = Symbols[i];
            var cell = new ToSImageForm(symbol, (start, end) => Minutes(symbol, start, end), async () => BarSpacing is { } spacing ? await spacing() : null);
            cell.Embed();
            cell.AttachPLines(new PLineSet());
            cell.ZoneFired += row => _ = SendZoneSignalAsync(cell, symbol, row);
            cell.ZoneClicked += () => _zoneClicked?.Invoke();
            var title = new Label { Dock = DockStyle.Top, Height = 18, ForeColor = Color.Gold, Text = cell.Text, TextAlign = ContentAlignment.MiddleLeft };
            cell.TextChanged += (s, e) => title.Text = cell.Text;
            var host = new Panel { Dock = DockStyle.Fill, Margin = new Padding(2) };
            host.Controls.Add(cell);
            host.Controls.Add(title);
            if (i == 0) host.Controls.Add(_toolbar = BuildToolbar(host, () => cells)); // over SPY's (hidden) own bar: the WebView2s do not move
            layout.Controls.Add(host, i % 2, i / 2);
            cells.Add(cell);
        }

        void OnBar(string symbol, CandleData bar)
        {
            if (!_stores.TryGetValue(symbol, out var store)) return;
            store.OnBar(bar);
            if (IsPremarket(bar.Time)) PremarketCandles.OnBar(symbol, bar);
        }
        void OnTick(string symbol, decimal price, DateTime utc)
        {
            if (price <= 0 || !_stores.TryGetValue(symbol, out var store)) return;
            store.OnTick(utc, price);
            if (IsPremarket(utc)) PremarketCandles.OnTick(symbol, utc, price);
        }
        liveFeed.OnNewCandle += OnBar;
        liveFeed.OnLevelOneTick += OnTick;

        Shown += async (s, e) =>
        {
            foreach (var cell in cells) cell.Show();
            _toolbar?.BringToFront(); // only now: showing a cell puts it on top of its siblings
            foreach (var symbol in Symbols) await LoadHistoryAsync(historyClient, symbol);
            _noteTimer.Tick += async (_, _) => await SaveNoteEntryAsync(cells);
            _noteTimer.Start();
        };
        // embedded forms get no closing events of their own
        FormClosing += (s, e) =>
        {
            _noteTimer.Dispose();
            liveFeed.OnNewCandle -= OnBar;
            liveFeed.OnLevelOneTick -= OnTick;
            foreach (var cell in cells) cell.Close();
        };
    }

    private readonly System.Windows.Forms.Timer _noteTimer = new() { Interval = 2_000 };
    private bool _savingNote;

    // The five charts of Block Mov as one picture (null when that window is closed or minimized), for the price action note.
    public Func<Task<byte[]?>>? BlockImage { get; set; }

    // Every 15-minute candle of the session (9:30, 9:45 … 16:00), a few seconds after its close: one entry in the day's price action
    // note. A candle that passed with this window closed cannot be rebuilt, so it is just not there.
    private async Task SaveNoteEntryAsync(IReadOnlyList<ToSImageForm> cells)
    {
        var now = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Eastern);
        if (_savingNote || now.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return;
        var sinceOpen = now.TimeOfDay - new TimeSpan(9, 30, 0);
        if (sinceOpen < TimeSpan.Zero) return;
        var slot = (int)(sinceOpen.TotalMinutes / 15);
        var late = sinceOpen - TimeSpan.FromMinutes(15 * slot);
        if (slot > 26 || late < TimeSpan.FromSeconds(3) || late > TimeSpan.FromSeconds(90)) return;
        var boundary = now.Date + new TimeSpan(9, 30, 0) + TimeSpan.FromMinutes(15 * slot);
        _savingNote = true;
        try
        {
            var dayStart = TimeZoneInfo.ConvertTimeToUtc(now.Date + new TimeSpan(4, 0, 0), Eastern);
            if (!Minutes(Symbols[0], dayStart, DateTime.UtcNow).Any(b => b.Time >= dayStart)) return; // holiday, or no data yet
            if (!EtfPriceActionNote.TryClaim(boundary)) return;
            var entries = new List<EtfPriceActionNote.Entry>();
            for (var i = 0; i < Symbols.Length; i++) entries.Add(new(Symbols[i], await cells[i].CaptureChartPngAsync()));
            var block = BlockImage is { } capture ? await capture() : null;
            EtfPriceActionNote.Append(boundary, entries, block);
        }
        catch (Exception ex) { if (!IsDisposed) Text = $"ToS Imagen ETFs — no se guardó la nota de las {boundary:HH:mm}: {ex.Message}"; }
        finally { _savingNote = false; }
    }

    private Action? _zoneClicked;
    private Func<Task>? _disarmZones;

    // One bar for the four charts: each button presses the same button of every cell. The page's own bars are hidden (space kept).
    private Control BuildToolbar(Control host, Func<List<ToSImageForm>> cells)
    {
        var bar = new FlowLayoutPanel
        {
            Location = new Point(0, 18), Size = new Size(host.Width, 30), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            BackColor = Color.FromArgb(11, 13, 18), WrapContents = false, Padding = new Padding(4, 2, 0, 0)
        };
        void Add(string text, string id, bool confirm = false, string? tip = null)
        {
            var b = new Button { Text = text, AutoSize = true, FlatStyle = FlatStyle.Flat, ForeColor = Color.Gainsboro, BackColor = Color.FromArgb(30, 34, 45), Margin = new Padding(0, 0, 6, 0) };
            b.FlatAppearance.BorderColor = Color.FromArgb(60, 66, 82);
            if (tip != null) new ToolTip().SetToolTip(b, tip);
            b.Click += async (s, e) =>
            {
                if (confirm && MessageBox.Show(this, $"{text}: se aplica a los 4 charts (SPY, QQQ, IWM, DIA). ¿Continuar?", "ETFs", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                if (id is "arrow" or "pline" && _disarmZones is { } off) await off(); // one drawing tool at a time
                // "Flecha" reaches the other charts by itself (ArrowModeSync): pressing it on each would toggle them back
                foreach (var cell in id == "arrow" ? cells().Take(1) : cells()) await cell.PressAsync(id);
            };
            bar.Controls.Add(b);
        }
        // DZ/SZ: arms the two-click drawing on the four charts at once; it goes off by itself 15 s after the last click, as on the main form
        var zonesButton = new Button { Text = "DZ/SZ", AutoSize = true, FlatStyle = FlatStyle.Flat, ForeColor = Color.Gainsboro, BackColor = Color.FromArgb(30, 34, 45), Margin = new Padding(0, 0, 6, 0) };
        zonesButton.FlatAppearance.BorderColor = Color.FromArgb(60, 66, 82);
        new ToolTip().SetToolTip(zonesButton, "Dos clicks: línea verde (proximal) y roja (distal). Click en una línea y Supr borra la zona. Valen solo hoy");
        var armed = false;
        var disarm = new System.Windows.Forms.Timer { Interval = 15_000 };
        async Task ArmAsync(bool on)
        {
            armed = on;
            disarm.Stop();
            if (on) disarm.Start();
            zonesButton.BackColor = on ? Color.MediumPurple : Color.FromArgb(30, 34, 45);
            foreach (var cell in cells()) await cell.ArmZonesAsync(on);
        }
        disarm.Tick += async (s, e) => await ArmAsync(false);
        zonesButton.Click += async (s, e) => await ArmAsync(!armed);
        Disposed += (s, e) => disarm.Dispose();
        _zoneClicked = () => { if (armed) { disarm.Stop(); disarm.Start(); } };
        _disarmZones = () => armed ? ArmAsync(false) : Task.CompletedTask;
        bar.Controls.Add(zonesButton);
        Add("Zonas", "zones", tip: "Muestra / oculta las zonas en los 4 charts");
        Add("Reset zonas", "zonesReset", confirm: true);
        Add("P-Line", "pline", tip: "Arma la P-Line en los 4 charts; click donde va la línea");
        Add("Flecha", "arrow", tip: "Arma la flecha en los 4 charts; click en el que la quieres");
        return bar;
    }

    private static bool IsPremarket(DateTime utc)
    {
        var time = TimeZoneInfo.ConvertTimeFromUtc(utc, Eastern).TimeOfDay;
        return time >= new TimeSpan(4, 0, 0) && time < new TimeSpan(9, 30, 0);
    }

    // The last sessions' 1-minute candles; today's premarket ones also go to the premarket store, so a window opened late still has them.
    private async Task LoadHistoryAsync(SchwabStreamerClient client, string symbol)
    {
        try
        {
            var history = await client.GetHistoricalCandlesAsync(symbol, 3);
            lock (_history) _history[symbol] = history;
            var today = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Eastern).Date;
            foreach (var bar in history)
                if (IsPremarket(bar.Time) && TimeZoneInfo.ConvertTimeFromUtc(bar.Time, Eastern).Date == today)
                    PremarketCandles.OnBar(symbol, bar);
        }
        catch (Exception ex) { if (!IsDisposed) Text = $"ToS Imagen ETFs — sin historia de {symbol}: {ex.Message}"; }
    }

    private List<CandleData> Minutes(string symbol, DateTime start, DateTime end)
    {
        List<CandleData>? history;
        lock (_history) _history.TryGetValue(symbol, out history);
        return _stores[symbol].GetRange(start, end, history);
    }

    private static async Task SendZoneSignalAsync(ToSImageForm cell, string symbol, ZoneJournal.Row row)
    {
        try
        {
            await Task.Delay(800); // the signal arrow is on screen by now
            var (botToken, chatId) = TelegramSettingsStore.Load();
            if (cell.IsDisposed || string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(chatId)) return;
            if (await cell.CaptureChartPngAsync() is not { } png) return;
            const string folder = @"C:\OptionsTraderPush";
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"{symbol}_Zona_{DateTime.Now:yyyyMMdd_HHmmss}_tos.png");
            await File.WriteAllBytesAsync(path, png);
            var caption = $"{symbol} — Rebote en {(row.Kind == "SZ" ? "Supply" : "Demand")} {row.Proximal:F2} / {row.Distal:F2} · vela {row.FiredBar}";
            var (ok, _, messageId) = await TelegramNotifier.SendPhotoAsync(botToken, chatId, path, caption);
            if (ok && messageId.HasValue)
                TelegramPushStore.Append(new TelegramPush(messageId.Value, chatId, symbol, "ZoneSignal", DateTime.Now));
        }
        catch { /* a signal message must never disturb the window */ }
    }
}
