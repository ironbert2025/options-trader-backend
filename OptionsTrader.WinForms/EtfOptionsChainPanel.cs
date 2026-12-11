using System.Collections.Concurrent;
using System.Globalization;
using OptionsTrader.Application.DTOs.Options;
using OptionsTrader.Domain.Enums;
using OptionsTrader.Infrastructure.Schwab;

namespace OptionsTrader.WinForms;

// The live options chain under the Block Mov charts (view only for now): one tab per ETF, "Apagado" first so nothing is subscribed until
// asked. Calls on the left, Puts on the right, the strikes around the price. The first values come from the chain request; from then on the
// streamer pushes every change (LEVELONE_OPTIONS). Only one chain at a time: leaving a tab drops its contracts. Hub instance only.
internal sealed class EtfOptionsChainPanel : UserControl
{
    private static readonly string[] Etfs = { "SPY", "QQQ", "IWM", "DIA" };
    private const int StrikesPerSide = 5;
    private const int FetchStrikes = 40; // asked to the chain, so the window can follow the price without asking again
    private const int TabsHeight = 28, OpenHeight = 330;

    private sealed class Quote { public decimal? Bid, Ask; public long? Volume; }

    private readonly SchwabStreamerClient? _streamer;
    private readonly Func<string, Task<IEnumerable<OptionQuoteDto>>> _chain;
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    private readonly Panel _body = new() { Dock = DockStyle.Fill };
    private readonly Label _status = new() { Dock = DockStyle.Top, Height = 22, TextAlign = ContentAlignment.MiddleCenter };
    private readonly DataGridView _grid = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };
    private readonly ConcurrentDictionary<string, Quote> _quotes = new(); // by contract symbol; written by the streamer's thread
    private readonly SemaphoreSlim _subscribing = new(1, 1);              // one subscribe / unsubscribe at a time

    private string? _symbol;                       // the ETF on screen; null = off
    private List<decimal> _strikes = new();        // every strike of the expiration, ascending
    private List<decimal> _shown = new();          // those in the grid, highest first
    private HashSet<string> _subscribed = new();
    private DateOnly _expiration;
    private volatile string _priceSymbol = string.Empty;
    private decimal _spot;
    private DateTime _lastData;

    public EtfOptionsChainPanel(SchwabStreamerClient? streamer, Func<string, Task<IEnumerable<OptionQuoteDto>>> chain)
    {
        _streamer = streamer;
        _chain = chain;
        Dock = DockStyle.Bottom;
        Height = TabsHeight;

        _tabs.TabPages.Add(new TabPage("Apagado"));
        foreach (var etf in Etfs) _tabs.TabPages.Add(new TabPage(etf) { Tag = etf });
        BuildGrid();
        _body.Controls.Add(_grid);
        _body.Controls.Add(_status);
        _tabs.SelectedIndexChanged += async (s, e) => await ShowAsync(_tabs.SelectedTab?.Tag as string);
        _timer.Tick += async (s, e) => await RefreshAsync();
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
        }
        base.Dispose(disposing);
    }

    private async Task DropAsync(List<string> contracts)
    {
        try { await _streamer!.UnsubscribeLevelOneOptions(contracts); } catch { /* the connection is gone, nothing to drop */ }
    }

    private void OnOptionQuote(string contract, decimal? bid, decimal? ask, long? volume)
    {
        var quote = _quotes.GetOrAdd(contract, _ => new Quote());
        lock (quote) // updates are deltas: only what came is replaced
        {
            if (bid != null) quote.Bid = bid;
            if (ask != null) quote.Ask = ask;
            if (volume != null) quote.Volume = volume;
        }
        _lastData = DateTime.Now;
    }

    private void OnTick(string symbol, decimal price, DateTime time)
    {
        if (symbol == _priceSymbol && price > 0) _spot = price;
    }

    private async Task ShowAsync(string? symbol)
    {
        // the area opens under the tab strip (and the window grows) only while an ETF is selected
        var height = symbol == null ? TabsHeight : OpenHeight;
        if (Height != height && FindForm() is { } form)
        {
            var grow = height - Height;
            Height = height;
            if (form.WindowState == FormWindowState.Normal) form.Height += grow;
        }
        if (symbol != null) _tabs.SelectedTab!.Controls.Add(_body);

        await _subscribing.WaitAsync();
        try
        {
            if (IsDisposed || (_tabs.SelectedTab?.Tag as string) != symbol) return; // another tab was clicked meanwhile
            _timer.Stop();
            _symbol = null;
            _priceSymbol = string.Empty;
            _grid.Rows.Clear();
            _shown = new List<decimal>();
            if (_subscribed.Count > 0)
            {
                var old = _subscribed.ToList();
                _subscribed = new HashSet<string>();
                await _streamer!.UnsubscribeLevelOneOptions(old);
            }
            _quotes.Clear();
            if (symbol == null) return;
            if (_streamer == null) { _status.Text = "La cadena en vivo solo corre en la instancia que tiene la conexión con Schwab (hub)."; return; }

            _status.Text = $"Pidiendo la cadena de {symbol}…";
            var all = (await _chain(symbol)).ToList();
            if (IsDisposed) return;
            if (all.Count == 0) { _status.Text = $"La cadena de {symbol} llegó vacía."; return; }
            _expiration = all.Min(q => q.ExpirationDate); // today's when there is one, else the next
            var nearest = all.Where(q => q.ExpirationDate == _expiration).ToList();
            _strikes = nearest.Select(q => q.StrikePrice).Distinct().OrderBy(k => k).ToList();
            _symbol = symbol;
            _spot = nearest[0].SpotPrice;
            _priceSymbol = symbol;
            foreach (var q in nearest)
                _quotes[Contract(symbol, q.OptionType == OptionType.Call, q.StrikePrice)] = new Quote { Bid = q.Bid, Ask = q.Ask };
            await FollowPriceAsync();
            Paint();
            _timer.Start();
        }
        catch (Exception ex) { if (!IsDisposed) _status.Text = $"Error: {ex.Message}"; }
        finally { _subscribing.Release(); }
    }

    private async Task RefreshAsync()
    {
        if (_symbol == null || !_subscribing.Wait(0)) return;
        try
        {
            await FollowPriceAsync();
            Paint();
        }
        catch (Exception ex) { _status.Text = $"Error: {ex.Message}"; }
        finally { _subscribing.Release(); }
    }

    // The strikes around the price: when it moves, the new ones are subscribed and those left behind are dropped. It waits until the price is
    // more than one strike from the middle, so a price sitting between two does not subscribe back and forth.
    private async Task FollowPriceAsync()
    {
        var above = _strikes.FindIndex(k => k >= _spot);
        if (above < 0) above = _strikes.Count;
        if (_shown.Count > 0 && _shown.Count(k => k >= _spot) is var up && Math.Abs(up - (_shown.Count - up)) <= 2) return;
        var from = Math.Max(0, above - StrikesPerSide);
        var shown = _strikes.Skip(from).Take(above + StrikesPerSide - from).OrderByDescending(k => k).ToList();
        if (shown.SequenceEqual(_shown)) return;

        var wanted = shown.SelectMany(k => new[] { Contract(_symbol!, true, k), Contract(_symbol!, false, k) }).ToHashSet();
        var drop = _subscribed.Except(wanted).ToList();
        var add = wanted.Except(_subscribed).ToList();
        if (drop.Count > 0) await _streamer!.UnsubscribeLevelOneOptions(drop);
        if (add.Count > 0) await _streamer!.SubscribeLevelOneOptions(add);
        _subscribed = wanted;
        _shown = shown;
        _grid.Rows.Clear();
        foreach (var _ in shown) _grid.Rows.Add();
        _grid.ClearSelection();
    }

    private void Paint()
    {
        if (_symbol == null || _grid.Rows.Count != _shown.Count) return;
        var inv = CultureInfo.InvariantCulture;
        var atm = _shown.OrderBy(k => Math.Abs(k - _spot)).FirstOrDefault();
        for (var i = 0; i < _shown.Count; i++)
        {
            var strike = _shown[i];
            var row = _grid.Rows[i];
            Fill(row, 0, Contract(_symbol, true, strike), volumeFirst: true);
            Fill(row, 4, Contract(_symbol, false, strike), volumeFirst: false);
            row.Cells[3].Value = strike.ToString("0.##", inv);
            row.Cells[3].Style.BackColor = strike == atm ? Color.Gold : Color.Gainsboro;
            var callItm = strike < _spot;
            for (var c = 0; c < 3; c++) row.Cells[c].Style.BackColor = callItm ? Color.FromArgb(232, 245, 233) : Color.White;
            for (var c = 4; c < 7; c++) row.Cells[c].Style.BackColor = callItm ? Color.White : Color.FromArgb(253, 236, 234);
        }
        _status.Text = $"{_symbol}  {_spot.ToString("0.00", inv)}   ·   vence {_expiration:MM/dd}   ·   " +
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
    private string Contract(string symbol, bool call, decimal strike) =>
        $"{symbol,-6}{_expiration:yyMMdd}{(call ? 'C' : 'P')}{(long)(strike * 1000):00000000}";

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
    }
}
