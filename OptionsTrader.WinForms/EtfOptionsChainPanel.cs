using System.Collections.Concurrent;
using System.Globalization;
using OptionsTrader.Application.DTOs.Options;
using OptionsTrader.Domain.Enums;
using OptionsTrader.Infrastructure.Schwab;

namespace OptionsTrader.WinForms;

// The live options chain under the Block Mov charts, with its practice trades beside it. While the window is open the four ETFs stay
// subscribed (the strikes around each price, plus the contracts of open trades): the first values come from the chain request, from then on the
// streamer pushes every change (LEVELONE_OPTIONS), and during the session a picture of all of them is saved every 4 s to the Block Mov CSVs.
// The tabs only choose which one is looked at ("Apagado" folds the area). Calls on the left, Puts on the right. A click on an Ask opens a
// practice (memory only, nothing is sent to the broker; each Close adds its line to the statistics CSV). Hub instance only.
internal sealed class EtfOptionsChainPanel : UserControl
{
    private static readonly string[] Etfs = { "SPY", "QQQ", "IWM", "DIA" };
    private const int StrikesPerSide = 5;
    private const int FetchStrikes = 40; // asked to the chain, so the window can follow the price without asking again
    private const int TabsHeight = 28, OpenHeight = 330;
    private const string CsvFolder = @"C:\OptionsData\Trades\BlockMov"; // apart from the polling's CSVs, same format
    private static readonly TimeSpan RecordEvery = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan RecordFrom = new(9, 30, 0), RecordTo = new(16, 15, 0); // Eastern

    private const int CallAskColumn = 2, PutAskColumn = 5;

    private sealed class Quote { public decimal? Bid, Ask, Iv, Delta, Gamma, Theta, Vega; public long? Volume; }

    private sealed class Chain
    {
        public required string Symbol { get; init; }
        public required DateOnly Expiration { get; init; }
        public required List<decimal> Strikes { get; init; } // every strike of the expiration, ascending
        public List<decimal> Shown { get; set; } = new();    // those subscribed, highest first
        public decimal Spot;
        public CsvLogger? Csv;
    }

    private sealed class Practice
    {
        public required string Symbol { get; init; }
        public required bool Call { get; init; }
        public required decimal Strike { get; init; }
        public required string Contract { get; init; }
        public required decimal Ask { get; init; }   // the Ask clicked
        public required int Contracts { get; init; }
        public required int Level { get; init; }     // from the ATM at the Open, as the statistics CSV counts it
        public required bool Itm { get; init; }
        public required decimal EntrySpot { get; init; }
        public required int Number { get; init; }
        public DateTime OpenedUtc { get; } = DateTime.UtcNow;
        public decimal? Bid, MinPct, MaxPct, StopLossPct;
        public bool Closed;
        public string Type => Call ? "CALL" : "PUT";
        public decimal? Pct => Bid is { } b && Ask > 0m ? (b - Ask) / Ask * 100m : null;
    }

    private readonly SchwabStreamerClient? _streamer;
    private readonly Func<string, Task<IEnumerable<OptionQuoteDto>>> _chain;
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    private readonly Panel _body = new() { Dock = DockStyle.Fill };
    private readonly Label _status = new() { Dock = DockStyle.Top, Height = 22, TextAlign = ContentAlignment.MiddleCenter };
    private readonly DataGridView _grid = new();
    private readonly DataGridView _trades = new();
    private readonly Func<string, decimal, bool, bool, string, Task> _markChart; // (symbol, spot, isClose, isCall, pairId): the rayita on that ETF's chart
    private readonly ConcurrentDictionary<string, decimal> _prices = new();      // last price of each underlying, from the stream
    private readonly List<Practice> _practices = new();
    private int _practiceNumber;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };
    private readonly ConcurrentDictionary<string, Quote> _quotes = new(); // by contract symbol; written by the streamer's thread
    private readonly SemaphoreSlim _subscribing = new(1, 1);              // one subscribe / unsubscribe at a time

    private readonly Dictionary<string, Chain> _chains = new();
    private string? _symbol;                       // the ETF on screen; null = off
    private List<decimal> _painted = new();        // the strikes of the grid's rows
    private HashSet<string> _subscribed = new();
    private DateTime _lastData, _lastRecord, _lastLoadTry;
    private string _loadError = string.Empty;

    public int OpenTrades => _practices.Count(p => !p.Closed);

    public EtfOptionsChainPanel(SchwabStreamerClient? streamer, Func<string, Task<IEnumerable<OptionQuoteDto>>> chain,
        Func<string, decimal, bool, bool, string, Task> markChart)
    {
        _streamer = streamer;
        _chain = chain;
        _markChart = markChart;
        Dock = DockStyle.Bottom;
        Height = TabsHeight;

        _tabs.TabPages.Add(new TabPage("Apagado"));
        foreach (var etf in Etfs) _tabs.TabPages.Add(new TabPage(etf) { Tag = etf });
        BuildGrid();
        BuildTradesGrid();
        var split = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 44f));
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 56f));
        split.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        split.Controls.Add(_grid, 0, 0);
        split.Controls.Add(_trades, 1, 0);
        _body.Controls.Add(split);
        _body.Controls.Add(_status);
        _tabs.SelectedIndexChanged += (s, e) => Show(_tabs.SelectedTab?.Tag as string);
        _timer.Tick += async (s, e) => await RefreshAsync();
        _timer.Start();
        Controls.Add(_tabs);

        if (_streamer != null)
        {
            _streamer.OnOptionQuote += OnOptionQuote;
            _streamer.OnLevelOneTick += OnTick;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && _streamer != null)
        {
            _streamer.OnOptionQuote -= OnOptionQuote;
            _streamer.OnLevelOneTick -= OnTick;
            var left = _subscribed.ToList();
            _subscribed = new HashSet<string>();
            if (left.Count > 0) _ = DropAsync(left);
            _timer.Dispose();
            foreach (var chain in _chains.Values) chain.Csv?.Dispose();
        }
        base.Dispose(disposing);
    }

    private async Task DropAsync(List<string> contracts)
    {
        try { await _streamer!.UnsubscribeLevelOneOptions(contracts); } catch { /* the connection is gone, nothing to drop */ }
    }

    private void OnOptionQuote(string contract, OptionStreamUpdate u)
    {
        var quote = _quotes.GetOrAdd(contract, _ => new Quote());
        lock (quote) // updates are deltas: only what came is replaced
        {
            quote.Bid = u.Bid ?? quote.Bid;
            quote.Ask = u.Ask ?? quote.Ask;
            quote.Volume = u.Volume ?? quote.Volume;
            quote.Iv = u.Iv ?? quote.Iv;
            quote.Delta = u.Delta ?? quote.Delta;
            quote.Gamma = u.Gamma ?? quote.Gamma;
            quote.Theta = u.Theta ?? quote.Theta;
            quote.Vega = u.Vega ?? quote.Vega;
        }
        _lastData = DateTime.Now;
    }

    private void OnTick(string symbol, decimal price, DateTime time)
    {
        if (price > 0) _prices[symbol] = price;
    }

    private void Show(string? symbol)
    {
        // the area opens under the tab strip (and the window grows) while an ETF is selected or there are trades to look at
        var open = symbol != null || _practices.Count > 0;
        var height = open ? OpenHeight : TabsHeight;
        if (Height != height && FindForm() is { } form)
        {
            var grow = height - Height;
            Height = height;
            if (form.WindowState == FormWindowState.Normal) form.Height += grow;
        }
        if (open) _tabs.SelectedTab!.Controls.Add(_body);
        _symbol = symbol;
        _grid.Rows.Clear();
        _painted = new List<decimal>();
        Paint();
    }

    private async Task RefreshAsync()
    {
        UpdatePractices();
        if (_streamer == null) { if (_symbol != null) _status.Text = "La cadena en vivo solo corre en la instancia que tiene la conexión con Schwab (hub)."; return; }
        if (!_subscribing.Wait(0)) return;
        try
        {
            if (_chains.Count < Etfs.Length && DateTime.UtcNow - _lastLoadTry > TimeSpan.FromSeconds(30)) await LoadChainsAsync();
            if (IsDisposed) return;
            foreach (var chain in _chains.Values)
            {
                if (_prices.TryGetValue(chain.Symbol, out var price)) chain.Spot = price;
                FollowPrice(chain);
            }
            await SubscribeAsync();
            Paint();
            Record();
        }
        catch (Exception ex) { if (!IsDisposed) _status.Text = $"Error: {ex.Message}"; }
        finally { _subscribing.Release(); }
    }

    // The chain of each ETF not loaded yet; one that fails is tried again later without holding back the others.
    private async Task LoadChainsAsync()
    {
        _lastLoadTry = DateTime.UtcNow;
        foreach (var symbol in Etfs.Where(s => !_chains.ContainsKey(s)))
        {
            try
            {
                var all = (await _chain(symbol)).ToList();
                if (IsDisposed) return;
                if (all.Count == 0) { _loadError = $"La cadena de {symbol} llegó vacía."; continue; }
                var expiration = all.Min(q => q.ExpirationDate); // today's when there is one, else the next
                var nearest = all.Where(q => q.ExpirationDate == expiration).ToList();
                var chain = new Chain
                {
                    Symbol = symbol, Expiration = expiration, Spot = nearest[0].SpotPrice,
                    Strikes = nearest.Select(q => q.StrikePrice).Distinct().OrderBy(k => k).ToList()
                };
                foreach (var q in nearest)
                    _quotes[Contract(chain, q.OptionType == OptionType.Call, q.StrikePrice)] = new Quote
                    {
                        Bid = q.Bid, Ask = q.Ask, Iv = q.ImpliedVolatility, Delta = q.Delta, Gamma = q.Gamma, Theta = q.Theta, Vega = q.Vega
                    };
                _chains[symbol] = chain;
            }
            catch (Exception ex) { _loadError = $"{symbol}: {ex.Message}"; }
        }
    }

    // Brings the subscription to what is needed now: the strikes around each price plus the contracts of the open trades.
    private async Task SubscribeAsync()
    {
        if (_streamer == null) return;
        var wanted = _practices.Where(p => !p.Closed).Select(p => p.Contract).ToHashSet();
        foreach (var chain in _chains.Values)
            foreach (var k in chain.Shown) { wanted.Add(Contract(chain, true, k)); wanted.Add(Contract(chain, false, k)); }
        var drop = _subscribed.Except(wanted).ToList();
        var add = wanted.Except(_subscribed).ToList();
        if (drop.Count > 0) await _streamer.UnsubscribeLevelOneOptions(drop);
        if (add.Count > 0) await _streamer.SubscribeLevelOneOptions(add);
        _subscribed = wanted;
    }

    // The strikes around the price: when it moves, the new ones are subscribed and those left behind are dropped. It waits until the price is
    // more than one strike from the middle, so a price sitting between two does not subscribe back and forth.
    private static void FollowPrice(Chain chain)
    {
        var shown = chain.Shown;
        if (shown.Count > 0 && shown.Count(k => k >= chain.Spot) is var up && Math.Abs(up - (shown.Count - up)) <= 2) return;
        var above = chain.Strikes.FindIndex(k => k >= chain.Spot);
        if (above < 0) above = chain.Strikes.Count;
        var from = Math.Max(0, above - StrikesPerSide);
        chain.Shown = chain.Strikes.Skip(from).Take(above + StrikesPerSide - from).OrderByDescending(k => k).ToList();
    }

    // A row per contract on the strikes of each ETF, every few seconds of the session, in the polling's CSV format.
    private void Record()
    {
        if (DateTime.UtcNow - _lastRecord < RecordEvery) return;
        var eastern = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow, "Eastern Standard Time");
        if (eastern.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || eastern.TimeOfDay < RecordFrom || eastern.TimeOfDay > RecordTo) return;
        if (DateTime.Now - _lastData > TimeSpan.FromMinutes(2)) return; // nothing coming from the stream (holiday, disconnected): no stale rows
        _lastRecord = DateTime.UtcNow;
        var today = DateOnly.FromDateTime(DateTime.Now);
        foreach (var chain in _chains.Values)
        {
            var rows = new List<OptionQuoteDto>();
            foreach (var strike in chain.Shown)
                foreach (var call in new[] { true, false })
                {
                    if (!_quotes.TryGetValue(Contract(chain, call, strike), out var q)) continue;
                    lock (q)
                    {
                        if (q.Bid is not { } bid || q.Ask is not { } ask) continue;
                        var intrinsic = call ? chain.Spot - strike : strike - chain.Spot; // signed, as Schwab sends it
                        rows.Add(new OptionQuoteDto
                        {
                            Symbol = chain.Symbol, OptionType = call ? OptionType.Call : OptionType.Put, SpotPrice = chain.Spot, StrikePrice = strike,
                            Bid = bid, Ask = ask, ExpirationDate = chain.Expiration,
                            IntrinsicValue = Math.Round(intrinsic, 2), ExtrinsicValue = Math.Round((bid + ask) / 2m - intrinsic, 2),
                            Delta = q.Delta ?? 0m, Gamma = q.Gamma ?? 0m, Theta = q.Theta ?? 0m, Vega = q.Vega ?? 0m, ImpliedVolatility = q.Iv ?? 0m
                        });
                    }
                }
            try
            {
                if (chain.Csv == null)
                {
                    var logger = new CsvLogger(CsvFolder);
                    logger.Open(chain.Symbol, today, chain.Expiration);
                    chain.Csv = logger;
                }
                chain.Csv.AppendRows(rows);
            }
            catch (IOException) { /* the file is held by someone else: this picture is skipped */ }
        }
    }

    private void Paint()
    {
        if (_symbol == null) return;
        if (!_chains.TryGetValue(_symbol, out var chain))
        {
            _status.Text = _loadError.Length > 0 ? _loadError : $"Pidiendo la cadena de {_symbol}…";
            return;
        }
        if (!chain.Shown.SequenceEqual(_painted))
        {
            _painted = chain.Shown;
            _grid.Rows.Clear();
            foreach (var _ in _painted) _grid.Rows.Add();
            _grid.ClearSelection();
        }
        var inv = CultureInfo.InvariantCulture;
        var spot = chain.Spot;
        var atm = _painted.OrderBy(k => Math.Abs(k - spot)).FirstOrDefault();
        for (var i = 0; i < _painted.Count; i++)
        {
            var strike = _painted[i];
            var row = _grid.Rows[i];
            Fill(row, 0, Contract(chain, true, strike), volumeFirst: true);
            Fill(row, 4, Contract(chain, false, strike), volumeFirst: false);
            row.Cells[3].Value = strike.ToString("0.##", inv);
            row.Cells[3].Style.BackColor = strike == atm ? Color.Gold : Color.Gainsboro;
            var callItm = strike < spot;
            for (var col = 0; col < 3; col++) row.Cells[col].Style.BackColor = callItm ? Color.FromArgb(232, 245, 233) : Color.White;
            for (var col = 4; col < 7; col++) row.Cells[col].Style.BackColor = callItm ? Color.White : Color.FromArgb(253, 236, 234);
        }
        _status.Text = $"{_symbol}  {spot.ToString("0.00", inv)}   ·   vence {chain.Expiration:MM/dd}   ·   " +
                       (_lastData == default ? "esperando el stream…" : $"último dato {_lastData:HH:mm:ss}");
    }

    // Calls read Volume, Bid, Ask toward the strike; Puts Bid, Ask, Volume away from it.
    private void Fill(DataGridViewRow row, int first, string contract, bool volumeFirst)
    {
        var inv = CultureInfo.InvariantCulture;
        string bid = "", ask = "", volume = "";
        if (_quotes.TryGetValue(contract, out var q))
            lock (q)
            {
                bid = q.Bid?.ToString("0.00", inv) ?? "";
                ask = q.Ask?.ToString("0.00", inv) ?? "";
                volume = q.Volume?.ToString("N0", inv) ?? "";
            }
        var values = volumeFirst ? new[] { volume, bid, ask } : new[] { bid, ask, volume };
        for (var i = 0; i < 3; i++) row.Cells[first + i].Value = values[i];
    }

    // Schwab's option symbol: root padded to 6, expiration yyMMdd, C / P, strike x 1000 in 8 digits ("IWM   261211C00268000").
    private static string Contract(Chain chain, bool call, decimal strike) =>
        $"{chain.Symbol,-6}{chain.Expiration:yyMMdd}{(call ? 'C' : 'P')}{(long)(strike * 1000):00000000}";

    private void BuildGrid()
    {
        _grid.Dock = DockStyle.Fill;
        _grid.ReadOnly = true;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToResizeRows = false;
        _grid.RowHeadersVisible = false;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        _grid.ColumnHeadersHeight = 24;
        _grid.RowTemplate.Height = 23;
        _grid.BackgroundColor = SystemColors.Control;
        _grid.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
        _grid.ColumnHeadersDefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
        foreach (var header in new[] { "Call Vol", "Call Bid", "Call Ask", "Strike", "Put Bid", "Put Ask", "Put Vol" })
            _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = header, SortMode = DataGridViewColumnSortMode.NotSortable });
        _grid.Columns[3].DefaultCellStyle.Font = new Font(Font, FontStyle.Bold);
        _grid.SelectionChanged += (s, e) => { if (_grid.SelectedCells.Count > 0) _grid.ClearSelection(); };
        foreach (var ask in new[] { CallAskColumn, PutAskColumn })
        {
            _grid.Columns[ask].HeaderText += " ▶";
            _grid.Columns[ask].DefaultCellStyle.Font = new Font(Font, FontStyle.Underline);
        }
        _grid.CellClick += async (s, e) =>
        {
            if (e.RowIndex >= 0 && e.ColumnIndex is CallAskColumn or PutAskColumn)
                await OpenPracticeAsync(e.RowIndex, call: e.ColumnIndex == CallAskColumn);
        };
        _grid.CellMouseEnter += (s, e) => _grid.Cursor = e.RowIndex >= 0 && e.ColumnIndex is CallAskColumn or PutAskColumn ? Cursors.Hand : Cursors.Default;
    }

    // ---- practice trades ----

    private async Task OpenPracticeAsync(int rowIndex, bool call)
    {
        if (_symbol == null || !_chains.TryGetValue(_symbol, out var chain) || rowIndex >= _painted.Count) return;
        var strike = _painted[rowIndex];
        var contract = Contract(chain, call, strike);
        decimal ask = 0m, bid = 0m;
        if (_quotes.TryGetValue(contract, out var q)) lock (q) { ask = q.Ask ?? 0m; bid = q.Bid ?? 0m; }
        if (ask <= 0m) { _status.Text = "Ese contrato no tiene Ask ahora."; return; }

        var spot = chain.Spot;
        var itm = call ? strike < spot : strike > spot;
        var level = chain.Strikes.Count(k => (call ? k < spot : k > spot) == itm && Math.Abs(k - spot) <= Math.Abs(strike - spot));
        var practice = new Practice
        {
            Symbol = _symbol, Call = call, Strike = strike, Contract = contract, Ask = ask, Bid = bid,
            Contracts = int.TryParse(Form1.GetContractsValue(ask), out var n) ? n : 0,
            Level = level, Itm = itm, EntrySpot = spot, Number = ++_practiceNumber
        };
        _practices.Add(practice);

        _trades.Rows.Insert(0, 1); // newest on top
        var row = _trades.Rows[0];
        row.Tag = practice;
        row.Cells["time"].Value = DateTime.Now.ToString("HH:mm:ss");
        row.Cells["symbol"].Value = practice.Symbol;
        row.Cells["type"].Value = practice.Type;
        row.Cells["type"].Style.ForeColor = call ? Color.Green : Color.Red;
        row.Cells["strike"].Value = strike.ToString("0.##", CultureInfo.InvariantCulture);
        row.Cells["ask"].Value = ask.ToString("0.00", CultureInfo.InvariantCulture);
        row.Cells["conts"].Value = practice.Contracts;
        row.Cells["close"].Value = "Close";
        PaintPractice(row, practice);
        await MarkAsync(practice, spot, isClose: false);
    }

    private void UpdatePractices()
    {
        foreach (DataGridViewRow row in _trades.Rows)
        {
            if (row.Tag is not Practice { Closed: false } p) continue;
            if (_quotes.TryGetValue(p.Contract, out var q)) lock (q) { if (q.Bid is { } b) p.Bid = b; }
            if (p.Pct is not { } pct) continue;
            if (pct < 0m && (p.MinPct == null || pct < p.MinPct)) p.MinPct = pct;
            if (pct > 0m && (p.MaxPct == null || pct > p.MaxPct)) p.MaxPct = pct;
            PaintPractice(row, p);
            if (p.StopLossPct is { } stop && pct <= -stop) _ = ClosePracticeAsync(row, p, stopped: true);
        }
    }

    private static void PaintPractice(DataGridViewRow row, Practice p)
    {
        var inv = CultureInfo.InvariantCulture;
        string Percent(decimal? v) => v?.ToString("+0.0;-0.0;0.0", inv) ?? "";
        row.Cells["bid"].Value = p.Bid?.ToString("0.00", inv) ?? "";
        if (p.Bid is { } bid)
        {
            // same as the other pretend trades: (Bid - Ask) x contracts x 100 - commission
            var money = (bid - p.Ask) * p.Contracts * 100m - Math.Round(Form1.BrokerCommissionPerContract * p.Contracts, 2);
            row.Cells["pnl"].Value = money.ToString("+0.00;-0.00;0.00", inv);
            row.Cells["pnl"].Style.ForeColor = money >= 0m ? Color.Green : Color.Red;
        }
        row.Cells["pct"].Value = Percent(p.Pct);
        row.Cells["pct"].Style.ForeColor = p.Pct >= 0m ? Color.DarkGreen : Color.Red;
        row.Cells["pct"].Style.Font = new Font(row.DataGridView!.Font, FontStyle.Bold);
        row.Cells["min"].Value = Percent(p.MinPct);
        row.Cells["max"].Value = Percent(p.MaxPct);
        // the same colors as the values of a Demo trade
        row.Cells["ask"].Style.ForeColor = Color.DodgerBlue; // the entry price
        row.Cells["bid"].Style.ForeColor = Color.Orange;     // the current Bid
        row.Cells["bid"].Style.Font = row.Cells["pct"].Style.Font;
        row.Cells["min"].Style.ForeColor = Color.Red;
        row.Cells["max"].Style.ForeColor = Color.Green;
    }

    private async Task ClosePracticeAsync(DataGridViewRow row, Practice p, bool stopped = false)
    {
        if (p.Closed || p.Pct is not { } pct) return;
        p.Closed = true;
        var spot = _prices.TryGetValue(p.Symbol, out var price) ? price : p.EntrySpot;
        var eastern = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(p.OpenedUtc, "Eastern Standard Time");
        TradeStatsCsv.Append("Practice", p.Symbol, p.Type, p.Level, p.Itm, pct, p.EntrySpot, spot, eastern, DateTime.UtcNow - p.OpenedUtc);
        PaintPractice(row, p);
        row.Cells["close"].Value = stopped ? "Stop" : "Closed";
        row.Cells["stop"].ReadOnly = true;
        row.DefaultCellStyle.BackColor = Color.Gainsboro;
        await MarkAsync(p, spot, isClose: true);
        if (!_subscribing.Wait(0)) return; // someone else is subscribing: the contract is dropped on its next pass
        try { await SubscribeAsync(); }
        catch (Exception ex) { _status.Text = $"Error: {ex.Message}"; }
        finally { _subscribing.Release(); }
    }

    private async Task MarkAsync(Practice p, decimal spot, bool isClose)
    {
        try { await _markChart(p.Symbol, spot, isClose, p.Call, $"blockmov-{p.Number}"); }
        catch { /* the trade goes on without the rayita */ }
    }

    private void BuildTradesGrid()
    {
        _trades.Dock = DockStyle.Fill;
        _trades.AllowUserToAddRows = false;
        _trades.AllowUserToResizeRows = false;
        _trades.RowHeadersVisible = false;
        _trades.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _trades.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        _trades.ColumnHeadersHeight = 24;
        _trades.RowTemplate.Height = 23;
        _trades.BackgroundColor = SystemColors.Control;
        _trades.EditMode = DataGridViewEditMode.EditOnEnter;
        _trades.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
        _trades.ColumnHeadersDefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
        void Column(string name, string header, float weight, DataGridViewColumn? column = null)
        {
            column ??= new DataGridViewTextBoxColumn { ReadOnly = true };
            column.Name = name;
            column.HeaderText = header;
            column.FillWeight = weight;
            column.SortMode = DataGridViewColumnSortMode.NotSortable;
            _trades.Columns.Add(column);
        }
        Column("time", "Time", 62);
        Column("symbol", "Sym", 40);
        Column("type", "Type", 40);
        Column("strike", "Strike", 48);
        Column("ask", "Ask", 40);
        Column("bid", "Bid", 40);
        Column("conts", "Conts", 40);
        Column("pnl", "PnL $", 58);
        Column("pct", "PnL%", 46);
        Column("min", "Min", 42);
        Column("max", "Max", 42);
        Column("stop", "Stop%", 46, new DataGridViewTextBoxColumn());
        Column("close", "", 52, new DataGridViewButtonColumn());
        _trades.Columns["stop"]!.DefaultCellStyle.BackColor = Color.LightYellow;

        _trades.CellContentClick += async (s, e) =>
        {
            if (e.RowIndex < 0 || _trades.Columns[e.ColumnIndex].Name != "close") return;
            var row = _trades.Rows[e.RowIndex];
            if (row.Tag is Practice p) await ClosePracticeAsync(row, p);
        };
        // the stop is typed as a positive percentage (35 = close at -35%); empty = none
        _trades.CellEndEdit += (s, e) =>
        {
            var row = _trades.Rows[e.RowIndex];
            if (row.Tag is not Practice p || _trades.Columns[e.ColumnIndex].Name != "stop") return;
            var text = row.Cells["stop"].Value?.ToString()?.Trim().TrimEnd('%').TrimStart('-').Replace(',', '.') ?? "";
            decimal? stop = decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) && v > 0m ? v : null;
            if (stop is { } x && p.Pct is { } pct && pct <= -x)
            {
                stop = null;
                _status.Text = $"Stop -{x:0.##}% ya cruzado (va en {pct:0.0}%): no se puso.";
            }
            p.StopLossPct = stop;
            row.Cells["stop"].Value = stop?.ToString("0.##", CultureInfo.InvariantCulture) ?? "";
        };
    }
}
