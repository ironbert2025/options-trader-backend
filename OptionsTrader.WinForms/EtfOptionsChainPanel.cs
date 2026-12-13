using System.Collections.Concurrent;
using System.Globalization;
using OptionsTrader.Application.DTOs.Options;
using OptionsTrader.Domain.Enums;
using OptionsTrader.Infrastructure.Schwab;

namespace OptionsTrader.WinForms;

// The live options chain under the Block Mov charts, with its practice trades beside it. While the window is open the four ETFs stay
// subscribed (the strikes around each price, plus the contracts of open trades): the first values come from the chain request, from then on the
// streamer pushes every change (LEVELONE_OPTIONS), and during the session a picture of all of them is saved every 4 s to the Block Mov CSVs.
// The tabs only choose which one is looked at ("Apagado" folds the area). The grid is that of the Charts tab (same columns and colors: Calls
// above, Puts below, the Strike button on the left). A click on a Strike button or on an Ask opens a
// practice (memory only, nothing is sent to the broker; each Close adds its line to the statistics CSV). Hub instance only.
internal sealed class EtfOptionsChainPanel : UserControl
{
    private static readonly string[] Etfs = { "SPY", "QQQ", "IWM", "DIA" };
    private const int OtmRows = 6;       // OTM strikes of each side in the grid
    private const int SpareStrikes = 2;  // subscribed beyond them, so the window can follow the price without subscribing on every move
    private const int FetchStrikes = 40; // asked to the chain, so the window can follow the price without asking again
    private const int TabsHeight = 28, OpenHeight = 420;
    private const string CsvFolder = @"C:\OptionsData\Trades\BlockMov"; // apart from the polling's CSVs, same format
    private static readonly TimeSpan RecordEvery = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan RecordFrom = new(9, 30, 0), RecordTo = new(16, 15, 0); // Eastern

    private const int StrikeColumn = 0, BidColumn = 1, AskColumn = 2, SprdColumn = 3, ContsColumn = 4, LevelColumn = 5, RangeColumn = 6;
    // the Ask range of the ETFs that are not in this PC's ticker list
    private static readonly Dictionary<string, (string Low, string High)> DefaultRanges = new() { ["IWM"] = ("0.40", "0.70"), ["DIA"] = ("0.50", "1.00") };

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
        public decimal EntryBid;          // the Bid at the Open
        public decimal? TargetPct, TBid;  // Target % of Settings and the Bid that closes it; null once deleted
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
    private Font _boldFont = null!, _wideFont = null!;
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
    private List<(bool Call, decimal Strike)?> _painted = new(); // the grid's rows; null = the Calls / Puts divider
    private int _itmCalls, _itmPuts;               // ITM strikes asked with the 1st ITM buttons
    private readonly Button _btnItmCall = new() { Text = "1st ITM Call", AutoSize = true };
    private readonly Button _btnItmPut = new() { Text = "1st ITM Put", AutoSize = true };
    private readonly Button _btnItmReset = new() { Text = "Reset", AutoSize = true };
    private Dictionary<string, (string Low, string High)> _ranges = new();
    private readonly AutoItmStrikes _autoItm = new(); // ITM strikes shown by themselves when no OTM Ask is in range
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
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 326f));
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        split.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        split.Controls.Add(_grid, 0, 0);
        split.Controls.Add(_trades, 1, 0);
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 30, Padding = new Padding(2, 0, 0, 0), WrapContents = false };
        bar.Controls.AddRange(new Control[] { _btnItmCall, _btnItmPut, _btnItmReset });
        _btnItmCall.Click += (s, e) => { _itmCalls++; Form1.StyleFirstItmToggle(_btnItmCall, isCall: true, armed: true); Paint(); };
        _btnItmPut.Click += (s, e) => { _itmPuts++; Form1.StyleFirstItmToggle(_btnItmPut, isCall: false, armed: true); Paint(); };
        _btnItmReset.Click += (s, e) =>
        {
            _itmCalls = _itmPuts = 0;
            Form1.StyleFirstItmToggle(_btnItmCall, isCall: true, armed: false);
            Form1.StyleFirstItmToggle(_btnItmPut, isCall: false, armed: false);
            Paint();
        };
        _ranges = TickerSettingsStore.Load().Where(x => x.Low.Length > 0 && x.High.Length > 0)
            .GroupBy(x => x.Symbol).ToDictionary(g => g.Key, g => (g.First().Low, g.First().High));
        foreach (var (symbol, range) in DefaultRanges) _ranges.TryAdd(symbol, range);
        _body.Controls.Add(split);
        _body.Controls.Add(bar);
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
        _painted = new List<(bool Call, decimal Strike)?>();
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

    // The strikes around the price: when it moves, the new ones are subscribed and those left behind are dropped. There are a couple spare on
    // each side, so a price moving back and forth does not subscribe again and again.
    private void FollowPrice(Chain chain)
    {
        var need = Math.Max(OtmRows, Math.Max(_itmCalls, _itmPuts));
        var above = chain.Strikes.FindIndex(k => k >= chain.Spot);
        if (above < 0) above = chain.Strikes.Count;
        var shown = chain.Shown;
        if (shown.Count > 0 && shown.Count(k => k >= chain.Spot) >= Math.Min(need, chain.Strikes.Count - above)
            && shown.Count(k => k < chain.Spot) >= Math.Min(need, above)) return;
        var from = Math.Max(0, above - need - SpareStrikes);
        chain.Shown = chain.Strikes.Skip(from).Take(above + need + SpareStrikes - from).OrderByDescending(k => k).ToList();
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

    // The rows of the grid, as the Charts tab lists them: the OTM Calls (and the ITM ones asked for), highest strike first, a divider, the Puts.
    // A strike with an open trade stays however the price moves.
    private List<(bool Call, decimal Strike)?> Rows(Chain chain)
    {
        var spot = chain.Spot;
        var rows = new List<(bool Call, decimal Strike)?>();
        foreach (var call in new[] { true, false })
        {
            var otm = chain.Shown.Where(k => call ? k > spot : k < spot).OrderBy(k => Math.Abs(k - spot)).Take(OtmRows);
            var allItm = chain.Shown.Where(k => call ? k < spot : k > spot).OrderBy(k => Math.Abs(k - spot)).ToList();
            var range = _ranges.TryGetValue(chain.Symbol, out var r) ? r : default;
            decimal? AskOf(decimal k) { if (!_quotes.TryGetValue(Contract(chain, call, k), out var q)) return null; lock (q) return q.Ask; }
            var itm = allItm.Take(call ? _itmCalls : _itmPuts).Concat(_autoItm.Pick($"{chain.Symbol}|{chain.Expiration:yyyyMMdd}|{call}",
                allItm.Take(2).ToList(), otm.Select(AskOf).OfType<decimal>().ToList(), AskOf, range.Low, range.High));
            var open = _practices.Where(p => !p.Closed && p.Symbol == chain.Symbol && p.Call == call).Select(p => p.Strike);
            if (!call) rows.Add(null);
            rows.AddRange(otm.Concat(itm).Concat(open).Distinct().OrderByDescending(k => k).Select(k => ((bool Call, decimal Strike)?)(call, k)));
        }
        return rows;
    }

    private void Paint()
    {
        if (_symbol == null) return;
        if (!_chains.TryGetValue(_symbol, out var chain))
        {
            _status.Text = _loadError.Length > 0 ? _loadError : $"Pidiendo la cadena de {_symbol}…";
            return;
        }
        var rows = Rows(chain);
        if (!rows.SequenceEqual(_painted))
        {
            _painted = rows;
            _grid.Rows.Clear();
            foreach (var key in rows)
            {
                var added = _grid.Rows[_grid.Rows.Add()];
                if (key != null) continue;
                added.Height = 6; // the line that tells Calls from Puts
                added.DefaultCellStyle.BackColor = added.DefaultCellStyle.SelectionBackColor = Color.LightGray;
            }
            _grid.ClearSelection();
        }
        for (var i = 0; i < rows.Count; i++)
            if (rows[i] is { } key) PaintRow(_grid.Rows[i], chain, key.Call, key.Strike);
        _grid.Invalidate();
        _status.Text = $"{_symbol}  {chain.Spot.ToString("0.00", CultureInfo.InvariantCulture)}   ·   vence {chain.Expiration:MM/dd}   ·   " +
                       (_lastData == default ? "esperando el stream…" : $"último dato {_lastData:HH:mm:ss}");
    }

    // One option row, with the values and colors of the Charts tab's options grid.
    private void PaintRow(DataGridViewRow row, Chain chain, bool call, decimal strike)
    {
        var inv = CultureInfo.InvariantCulture;
        decimal? bid = null, ask = null;
        if (_quotes.TryGetValue(Contract(chain, call, strike), out var q)) lock (q) { bid = q.Bid; ask = q.Ask; }
        var itm = call ? strike < chain.Spot : strike > chain.Spot;
        var level = chain.Strikes.Count(k => (call ? k < chain.Spot : k > chain.Spot) == itm && Math.Abs(k - chain.Spot) <= Math.Abs(strike - chain.Spot));
        var sprd = bid is { } b && ask is { } a ? Form1.FormatSprd(a - b) : "";
        var range = _ranges.TryGetValue(chain.Symbol, out var r) ? r : default;

        row.Tag = call ? "CALL" : "PUT";
        row.Cells[StrikeColumn].Value = strike.ToString("0.##", inv);
        row.Cells[BidColumn].Value = bid?.ToString("F2", inv) ?? "";
        row.Cells[AskColumn].Value = ask?.ToString("F2", inv) ?? "";
        row.Cells[SprdColumn].Value = sprd;
        row.Cells[ContsColumn].Value = ask is { } x ? Form1.GetContractsValue(x, BalanceMode.Demo) : ""; // only practices here: sized as Demo
        row.Cells[LevelColumn].Value = level.ToString(inv);
        row.Cells[RangeColumn].Value = range.Low == null ? "" : $"{range.Low} - {range.High}";

        void Style(int column, Color back, Color? fore = null, bool bold = false, float grow = 0)
        {
            var style = row.Cells[column].Style;
            style.BackColor = style.SelectionBackColor = back;
            style.ForeColor = style.SelectionForeColor = fore ?? Color.Black;
            style.Font = bold ? (grow > 0 ? _wideFont : _boldFont) : null;
        }
        var traded = _practices.Any(p => p.Symbol == chain.Symbol && p.Call == call && p.Strike == strike);
        var live = _practices.Any(p => !p.Closed && p.Symbol == chain.Symbol && p.Call == call && p.Strike == strike);
        var shade = traded ? (itm ? Color.LightGreen : Color.LightGray) : (Color?)null;
        var wide = decimal.TryParse(sprd, out var sprdValue) && sprdValue >= 5;
        var inRange = range.Low != null && decimal.TryParse(range.Low, NumberStyles.Number, inv, out var low)
            && decimal.TryParse(range.High, NumberStyles.Number, inv, out var high) && ask >= low && ask <= high;

        Style(BidColumn, shade ?? (sprd.Length > 0 && sprdValue <= 2 ? Color.LightGreen : Color.White));
        if (live) Style(AskColumn, Color.Orange, Color.Black, bold: true);
        else Style(AskColumn, shade ?? Color.White, Color.DarkGreen, bold: true);
        Style(SprdColumn, shade ?? (sprdValue > 5 ? Color.FromArgb(255, 200, 200) : Color.White), Color.Red, bold: true, grow: wide ? 2 : 0);
        Style(ContsColumn, shade ?? Color.White);
        Style(LevelColumn, shade ?? Color.White, itm ? Color.Green : null, bold: itm);
        Style(RangeColumn, shade ?? (inRange ? Color.LightGreen : Color.White));
    }

    // The Strike button: dark green for a Call, red for a Put, light gray when it cannot be traded (no Bid or 0 contracts).
    private void PaintStrikeButton(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.ColumnIndex != StrikeColumn) return;
        var row = _grid.Rows[e.RowIndex];
        var value = e.Value?.ToString();
        e.PaintBackground(e.ClipBounds, true);
        if (string.IsNullOrEmpty(value)) { e.Handled = true; return; }
        var disabled = CannotTrade(row);
        var color = disabled ? Color.LightGray : (row.Tag as string == "PUT" ? Color.Red : Color.DarkGreen);
        var button = Rectangle.Inflate(e.CellBounds, -3, -3);
        using var fill = new SolidBrush(color);
        using var border = new Pen(ControlPaint.Dark(color, 0.2f));
        e.Graphics!.FillRectangle(fill, button);
        e.Graphics.DrawRectangle(border, button);
        TextRenderer.DrawText(e.Graphics, value, _boldFont, button, disabled ? Color.Gray : Color.White,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        e.Handled = true;
    }

    private static bool CannotTrade(DataGridViewRow row) =>
        !decimal.TryParse(row.Cells[BidColumn].Value?.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var bid) || bid == 0m
        || !int.TryParse(row.Cells[ContsColumn].Value?.ToString(), out var contracts) || contracts == 0;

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
        _grid.Font = new Font("Segoe UI", 8F);
        _boldFont = new Font(_grid.Font, FontStyle.Bold);
        _wideFont = new Font(_grid.Font.FontFamily, _grid.Font.Size + 2, FontStyle.Bold);
        _grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        _grid.ColumnHeadersHeight = 24;
        _grid.RowTemplate.Height = 22;
        _grid.RowTemplate.MinimumHeight = 4;
        _grid.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
        _grid.ColumnHeadersDefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
        _grid.Columns.Add(new DataGridViewButtonColumn { HeaderText = "Strike", Width = 46, SortMode = DataGridViewColumnSortMode.NotSortable });
        foreach (var (header, width) in new[] { ("Bid", 38), ("Ask", 38), ("Sprd", 34), ("Conts", 40), ("Level", 38), ("Range", 70) }) // the widths of the Charts tab's grid
            _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = header, Width = width, SortMode = DataGridViewColumnSortMode.NotSortable });
        _grid.SelectionChanged += (s, e) => { if (_grid.SelectedCells.Count > 0) _grid.ClearSelection(); };
        _grid.CellPainting += PaintStrikeButton;
        _grid.CellClick += async (s, e) =>
        {
            if (e.RowIndex < 0 || e.RowIndex >= _painted.Count || _painted[e.RowIndex] is not { } key) return;
            if (e.ColumnIndex == AskColumn || (e.ColumnIndex == StrikeColumn && !CannotTrade(_grid.Rows[e.RowIndex])))
                await OpenPracticeAsync(key.Strike, key.Call);
        };
        _grid.CellMouseEnter += (s, e) => _grid.Cursor = e.RowIndex >= 0 && e.ColumnIndex is AskColumn or StrikeColumn ? Cursors.Hand : Cursors.Default;
    }

    // ---- practice trades ----

    private async Task OpenPracticeAsync(decimal strike, bool call)
    {
        if (_symbol == null || !_chains.TryGetValue(_symbol, out var chain)) return;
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
            Contracts = int.TryParse(Form1.GetContractsValue(ask, BalanceMode.Demo), out var n) && n > 0 ? n : 1, // a practice is at least 1 contract
            Level = level, Itm = itm, EntrySpot = spot, Number = ++_practiceNumber, EntryBid = bid
        };
        if (decimal.TryParse(TargetSettingsStore.Load(), out var targetPct) && targetPct > 0m)
        {
            practice.TargetPct = targetPct;
            practice.TBid = Math.Round(ask * (1 + targetPct / 100m) + Form1.TargetCommissionPerContract, 2); // as a Demo trade's T_Bid
        }
        _practices.Add(practice);

        var slot = 0;
        while (slot < _trades.Rows.Count && _trades.Rows[slot].Tag != null) slot++;
        if (slot == _trades.Rows.Count) _trades.Rows.Add();
        var row = _trades.Rows[slot];
        row.Tag = practice;
        var inv = CultureInfo.InvariantCulture;
        row.Cells["time"].Value = DateTime.Now.ToString("HH:mm:ss");
        row.Cells["symbol"].Value = practice.Symbol;
        row.Cells["type"].Value = practice.Type;
        row.Cells["strike"].Value = strike.ToString("0.##", inv);
        row.Cells["bid"].Value = practice.EntryBid.ToString("F2", inv);
        row.Cells["ask"].Value = ask.ToString("F2", inv);
        row.Cells["conts"].Value = practice.Contracts;
        row.Cells["entry"].Value = ask.ToString("F2", inv);
        row.Cells["tbid"].Value = practice.TBid?.ToString("F2", inv) ?? "";
        row.Cells["target"].Value = practice.TargetPct?.ToString("F0", inv) ?? "";
        row.Cells["otm"].Value = itm ? "ITM" : "OTM";
        row.Cells["mode"].Value = "Practice";
        row.Cells["close"].Value = "Close";
        row.Cells["stop"].ReadOnly = false;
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
            if (p.StopLossPct is { } stop && pct <= -stop) _ = ClosePracticeAsync(row, p);
            else if (p.TBid is { } target && p.Bid >= target)
            {
                p.Bid = target; // the target is a limit: it closes at T_Bid, as a Demo trade
                _ = ClosePracticeAsync(row, p);
            }
        }
    }

    // Same values, formats and colors as the practice rows of the Charts tab's trades grid.
    private static void PaintPractice(DataGridViewRow row, Practice p)
    {
        var inv = CultureInfo.InvariantCulture;
        var bid = p.Bid ?? p.EntryBid;
        row.Cells["cbid"].Value = bid.ToString("F2", inv);
        row.Cells["pnl"].Value = ((bid - p.Ask) * p.Contracts * 100m).ToString("F2", inv);
        row.Cells["pct"].Value = p.Pct?.ToString("F1", inv) ?? "";
        row.Cells["min"].Value = p.MinPct?.ToString("F1", inv) ?? "";
        row.Cells["max"].Value = p.MaxPct?.ToString("F1", inv) ?? "";

        var bold = new Font(row.DataGridView!.Font, FontStyle.Bold);
        void Color_(string column, Color color, bool strong = false)
        {
            row.Cells[column].Style.ForeColor = color;
            if (strong) row.Cells[column].Style.Font = bold;
        }
        bool Negative(string column) => row.Cells[column].Value?.ToString()?.StartsWith('-') == true;
        Color_("type", p.Call ? Color.Green : Color.Red);
        Color_("entry", Color.DodgerBlue);
        Color_("cbid", Color.Orange, strong: true);
        Color_("pnl", Negative("pnl") ? Color.Red : Color.Green);
        Color_("pct", Negative("pct") ? Color.Red : Color.DarkGreen, strong: true);
        Color_("min", Color.Red);
        Color_("max", Color.Green);
        Color_("mode", Color.DodgerBlue);
    }

    private async Task ClosePracticeAsync(DataGridViewRow row, Practice p)
    {
        if (p.Closed || p.Pct is not { } pct) return;
        p.Closed = true;
        var spot = _prices.TryGetValue(p.Symbol, out var price) ? price : p.EntrySpot;
        var eastern = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(p.OpenedUtc, "Eastern Standard Time");
        TradeStatsCsv.Append("Practice", p.Symbol, p.Type, p.Level, p.Itm, pct, p.EntrySpot, spot, eastern, DateTime.UtcNow - p.OpenedUtc);
        PaintPractice(row, p);
        row.Cells["close"].Value = "Closed";
        row.Cells["exit"].Value = DateTime.Now.ToString("HH:mm:ss");
        row.Cells["stop"].ReadOnly = true;
        row.DefaultCellStyle.ForeColor = Color.Gray;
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

    // The columns of the Charts tab's trades grid (same order, headers and widths), plus Sym: here the trades of the four ETFs mix.
    private void BuildTradesGrid()
    {
        _trades.Dock = DockStyle.Fill;
        _trades.AllowUserToAddRows = false;
        _trades.AllowUserToDeleteRows = false;
        _trades.AllowUserToResizeRows = false;
        _trades.RowHeadersVisible = false;
        _trades.Font = new Font("Segoe UI", 8F);
        _trades.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        _trades.ColumnHeadersHeight = 24;
        _trades.RowTemplate.Height = 22;
        _trades.EditMode = DataGridViewEditMode.EditOnEnter;
        void Column(string name, string header, int width, DataGridViewColumn? column = null)
        {
            column ??= new DataGridViewTextBoxColumn { ReadOnly = true };
            column.Name = name;
            column.HeaderText = header;
            column.Width = width;
            column.SortMode = DataGridViewColumnSortMode.NotSortable;
            _trades.Columns.Add(column);
        }
        Column("symbol", "Sym", 40);
        Column("time", "Time", 60);
        Column("type", "Type", 36);
        Column("strike", "Strike", 65);
        Column("bid", "Bid", 46);
        Column("ask", "Ask", 46);
        Column("conts", "Conts", 36);
        Column("entry", "Entry", 65);
        Column("cbid", "C_Bid", 40);
        Column("tbid", "T_Bid", 40);
        Column("pnl", "PnL", 55);
        Column("pct", "PnL_Percent", 70);
        Column("target", "PnL_Target", 65);
        Column("exit", "ExitTime", 60);
        Column("close", "Close", 55, new DataGridViewButtonColumn());
        Column("min", "Min PnL%", 36);
        Column("max", "Max PnL%", 36);
        Column("otm", "OTM/ITM", 55);
        Column("mode", "Demo/Real", 78);
        Column("stop", "StopLoss%", 68, new DataGridViewTextBoxColumn());
        for (var i = 0; i < 8; i++) _trades.Rows[_trades.Rows.Add()].Cells["stop"].ReadOnly = true; // blank rows, as the Charts tab's grid

        _trades.CellContentClick += async (s, e) =>
        {
            if (e.RowIndex < 0 || _trades.Columns[e.ColumnIndex].Name != "close") return;
            var row = _trades.Rows[e.RowIndex];
            if (row.Tag is Practice p) await ClosePracticeAsync(row, p);
        };
        // Delete on the T_Bid / PnL_Target cell of an open trade removes its target.
        _trades.KeyDown += (s, e) =>
        {
            if (e.KeyCode != Keys.Delete || _trades.CurrentCell is not { } cell) return;
            var name = _trades.Columns[cell.ColumnIndex].Name;
            var row = _trades.Rows[cell.RowIndex];
            if (name is not ("tbid" or "target") || row.Tag is not Practice { Closed: false } p) return;
            p.TBid = p.TargetPct = null;
            row.Cells["tbid"].Value = row.Cells["target"].Value = "";
            e.Handled = true;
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
