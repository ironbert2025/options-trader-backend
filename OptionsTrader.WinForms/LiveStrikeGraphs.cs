using OptionsTrader.Application.DTOs.Options;

namespace OptionsTrader.WinForms;

// The live "Graph Call" / "Graph Put" of one symbol (Charts tab's 1-minute window; the same for demo and real trading — display only, it never
// touches trades or orders). The part already past comes from the saved chain (CSV, needs "Save to CSV" on); from then on every new chain that
// reaches the options grid adds one reading. One window per side; the 4 strikes are fixed for the life of a graph.
internal sealed class LiveStrikeGraphs : IDisposable
{
    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");

    private sealed class Graph
    {
        public required StrikeGraphForm Window;
        public required DateTime MinuteUtc;
        public required DateOnly Expiration;
        public required List<StrikeGraphSeries> Series;
        public List<OptionQuoteDto>? LastChain;   // the chain already added (a grid redraw of the same one is not a new reading)
        public decimal LastSeconds = -1;
        public int? EndSeconds;                   // a one-candle graph stops here
        public bool Frozen;                       // a candle of a past day: only the saved readings, nothing live
        public string MarksSignature = string.Empty;
    }

    private readonly Form1 _form1;
    private readonly string _symbol;
    private readonly Func<Form?> _owner;
    private readonly Func<List<GraphTradeMark>>? _marks;   // every trade of the symbol (any type), for the white circles
    private readonly Dictionary<bool, Graph> _graphs = new(); // key: calls
    private bool _disposed;

    public LiveStrikeGraphs(Form1 form1, string symbol, Func<Form?> owner, Func<List<GraphTradeMark>>? marks = null)
    {
        _form1 = form1;
        _symbol = symbol;
        _owner = owner;
        _marks = marks;
        _form1.OnQuotesUpdatedEvent += OnQuotes;
        _form1.OnTradesUpdatedEvent += OnTrades;
    }

    // A trade opened / closed / refreshed: the circles follow at once (only redrawn when they changed).
    private void OnTrades(string symbol) => RefreshMarks();

    public void RefreshMarks()
    {
        if (_disposed || _graphs.Count == 0) return;
        try
        {
            foreach (var (calls, graph) in _graphs.ToList())
                if (!graph.Window.IsDisposed && MarksFor(graph, calls).Signature != graph.MarksSignature) Show(graph, calls, null);
        }
        catch { /* display only */ }
    }

    // The trades on the strikes of this graph (same side, same expiration), and a signature to know whether they changed.
    private (List<GraphTradeMark> Marks, string Signature) MarksFor(Graph graph, bool calls)
    {
        var marks = (_marks?.Invoke() ?? new List<GraphTradeMark>())
            .Where(m => m.Calls == calls && graph.Series.Any(s => s.Strike == m.Strike) && (m.Expiration == null || m.Expiration == graph.Expiration))
            .ToList();
        return (marks, string.Join("|", marks.Select(m => $"{m.Strike}:{m.EntrySec}:{m.ExitSec}")));
    }

    public void Open(DateTime minuteUtc, bool calls, bool askAndBid = false, int? spanMinutes = null, IReadOnlyList<decimal>? explicitStrikes = null)
    {
        if (_disposed) return;
        try
        {
            var chain = _form1.GetQuoteSnapshot(_symbol)?.AllQuotes;
            var hasChain = chain != null && chain.Count > 0;
            // without a chain on screen (polling off) the expiration comes from the ticker's setting, so a past candle can still be drawn from the CSV
            var expiration = hasChain ? chain![0].ExpirationDate
                : ExpirationDateResolver.Resolve(TickerSettingsStore.Load().FirstOrDefault(t => t.Symbol == _symbol)?.ExpDate ?? string.Empty);
            var now = DateTime.UtcNow;
            Log($"graph {(calls ? "CALL" : "PUT")} minute {minuteUtc:HH:mm} UTC, chain {(hasChain ? chain!.Count + " quotes" : "none")}, expiration {expiration:yyyy-MM-dd}");
            // the minute still forming takes the live chain; a past one, the last poll saved at or before its last second
            var forming = minuteUtc.AddMinutes(1) > now;
            var picked = forming
                ? (hasChain ? StrikeQuotePicker.Nearest(chain!, calls, chain![0].SpotPrice) : Array.Empty<StrikeQuote>())
                : OptionChainHistory.GetAtEndOfMinute(_symbol, expiration, calls, minuteUtc).Quotes;
            var strikes = explicitStrikes != null ? explicitStrikes.OrderBy(k => k).ToList() : picked.Select(q => q.Strike).OrderBy(k => k).ToList();
            Log($"strikes: {string.Join(", ", strikes)}");

            var window = _graphs.TryGetValue(calls, out var old) && !old.Window.IsDisposed ? old.Window : null;
            if (window == null)
            {
                window = new StrikeGraphForm($"strikegraph_live_{_symbol}_{(calls ? "Call" : "Put")}");
                var opened = window;
                opened.FormClosed += (s, e) =>
                {
                    if (_graphs.TryGetValue(calls, out var g) && g.Window == opened) _graphs.Remove(calls);
                };
                if (_owner() is { } owner) opened.Show(owner);
                else opened.Show();
            }

            var graph = new Graph
            {
                Window = window, MinuteUtc = minuteUtc, Expiration = expiration,
                Series = strikes.Select(k => new StrikeGraphSeries(k, new List<decimal[]>())).ToList(),
                Frozen = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(minuteUtc, Eastern)) < DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, Eastern)),
                EndSeconds = spanMinutes is { } span ? (int)TimeZoneInfo.ConvertTimeFromUtc(minuteUtc, Eastern).TimeOfDay.TotalSeconds + span * 60 : null
            };
            foreach (var (time, strike, bid, ask, spot) in OptionChainHistory.GetSeries(_symbol, expiration, calls, minuteUtc, strikes))
            {
                var seconds = SecondsEastern(time);
                if (graph.EndSeconds is { } last && seconds > last) continue;
                graph.Series.First(s => s.Strike == strike).Points.Add(new[] { seconds, bid, ask, spot });
                graph.LastSeconds = Math.Max(graph.LastSeconds, seconds);
            }
            _graphs[calls] = graph;
            if (askAndBid) window.ShowAskAndBid();
            // nothing saved for it: the chain on screen is its first reading
            if (hasChain && graph.LastSeconds < 0) Append(graph, calls, chain!);
            else if (hasChain) graph.LastChain = chain;
            window.Activate();
            Show(graph, calls, strikes.Count > 0 ? null
                : !hasChain && forming ? "No hay cadena de opciones: enciende el polling (Start Polling) para ver esta vela"
                : "No hay strikes guardados para ese minuto (¿\"Save to CSV\" apagado?)");
        }
        catch (Exception ex) { Log($"ERROR {ex}"); /* display only — never disturb the charts */ }
    }

    // A line per step in C:\OptionsData\Logs\strikegraph.log, to know what happened when a click seems to do nothing.
    public static void Log(string text)
    {
        try
        {
            Directory.CreateDirectory(@"C:\OptionsData\Logs");
            File.AppendAllText(@"C:\OptionsData\Logs\strikegraph.log", $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {text}{Environment.NewLine}");
        }
        catch { /* best effort */ }
    }

    private void OnQuotes(string symbol)
    {
        if (_disposed || symbol != _symbol || _graphs.Count == 0) return;
        try
        {
            var chain = _form1.GetQuoteSnapshot(_symbol)?.AllQuotes;
            if (chain == null || chain.Count == 0) return;
            foreach (var (calls, graph) in _graphs.ToList())
                if (!graph.Window.IsDisposed && Append(graph, calls, chain)) Show(graph, calls, null);
        }
        catch { /* display only */ }
    }

    // One reading from a new chain of the graph's expiration; false when it is not new.
    private static bool Append(Graph graph, bool calls, List<OptionQuoteDto> chain)
    {
        if (graph.Frozen || ReferenceEquals(chain, graph.LastChain) || chain[0].ExpirationDate != graph.Expiration) return false;
        graph.LastChain = chain;
        var seconds = SecondsEastern(DateTime.UtcNow);
        if (seconds <= graph.LastSeconds || (graph.EndSeconds is { } end && seconds > end)) return false;
        var side = calls ? OptionsTrader.Domain.Enums.OptionType.Call : OptionsTrader.Domain.Enums.OptionType.Put;
        var added = false;
        foreach (var s in graph.Series)
        {
            var q = chain.FirstOrDefault(x => x.OptionType == side && x.StrikePrice == s.Strike);
            if (q == null || q.Ask <= 0m) continue;
            s.Points.Add(new[] { seconds, q.Bid, q.Ask, q.SpotPrice });
            added = true;
        }
        if (added) graph.LastSeconds = seconds;
        return added;
    }

    private void Show(Graph graph, bool calls, string? note)
    {
        var start = TimeZoneInfo.ConvertTimeFromUtc(graph.MinuteUtc, Eastern);
        var title = $"{_symbol} {(calls ? "CALL" : "PUT")} — Ask desde {start:HH:mm} · {start:yyyy-MM-dd}";
        var (marks, signature) = MarksFor(graph, calls);
        graph.MarksSignature = signature;
        graph.Window.SetData(title, (int)start.TimeOfDay.TotalSeconds, graph.Series, note, graph.EndSeconds, marks);
    }

    private static decimal SecondsEastern(DateTime utc) => (int)TimeZoneInfo.ConvertTimeFromUtc(utc, Eastern).TimeOfDay.TotalSeconds;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _form1.OnQuotesUpdatedEvent -= OnQuotes;
        _form1.OnTradesUpdatedEvent -= OnTrades;
        foreach (var graph in _graphs.Values.ToList())
            if (!graph.Window.IsDisposed) graph.Window.Close();
        _graphs.Clear();
    }
}
