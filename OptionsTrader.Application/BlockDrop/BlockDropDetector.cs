namespace OptionsTrader.Application.BlockDrop;

// What one candle's evaluation found: every condition apart, not only the verdict (for debugging and the backtest).
public sealed record BlockDropResult(
    DateTime Start, int BarIndex, bool Evaluated, bool Fired, bool CondA, bool CondB, bool CondC,
    double? Cohesion, int BarsSinceHigh, double DropFractionOfRange, int Falling, int BelowOpen,
    int FilledSymbols, IReadOnlyDictionary<string, double> Closes, string Reason);

// One session's state; a new instance per day. The same class runs the backtest and the live feed: in candle t it only uses data up to t.
public sealed class BlockDropDetector
{
    private readonly BlockDropSettings _s;
    private readonly string[] _symbols;
    private readonly Dictionary<string, List<double>> _closes = new();
    private readonly Dictionary<string, List<double>> _returns = new();
    private readonly Dictionary<string, double> _open = new();
    private readonly List<double> _compHigh = new(), _compLow = new(), _compClose = new();
    private int _bars;
    private int _lastSignalBar = int.MinValue;

    public BlockDropDetector(BlockDropSettings settings, IEnumerable<string> symbols)
    {
        _s = settings;
        _symbols = symbols.ToArray();
        foreach (var sym in _symbols) { _closes[sym] = new(); _returns[sym] = new(); }
    }

    // The candles of one time slot, by symbol. A symbol without its candle is filled with a flat one at its previous close
    // (counted in FilledSymbols); if the first candle of the day is missing for some symbol the slot is skipped.
    public BlockDropResult OnBars(DateTime start, IReadOnlyDictionary<string, Candle> bars)
    {
        var filled = 0;
        var used = new Dictionary<string, Candle>();
        foreach (var sym in _symbols)
        {
            if (bars.TryGetValue(sym, out var c)) used[sym] = c;
            else if (_closes[sym].Count > 0) { var p = _closes[sym][^1]; used[sym] = new Candle(start, p, p, p, p); filled++; }
            else return Empty(start, filled, "falta la primera vela de " + sym);
        }

        foreach (var sym in _symbols)
        {
            var c = used[sym];
            if (_closes[sym].Count == 0) _open[sym] = c.Open;
            else _returns[sym].Add(CohesionCalculator.LogReturn(_closes[sym][^1], c.Close));
            _closes[sym].Add(c.Close);
        }
        // composite: the mean of each symbol over its own day's open
        _compHigh.Add(_symbols.Average(s => used[s].High / _open[s]));
        _compLow.Add(_symbols.Average(s => used[s].Low / _open[s]));
        _compClose.Add(_symbols.Average(s => used[s].Close / _open[s]));
        var i = _bars++;
        var closes = _symbols.ToDictionary(s => s, s => used[s].Close);

        // A: the high is behind and the price is well under it
        var highIdx = 0;
        for (var k = 1; k <= i; k++) if (_compHigh[k] > _compHigh[highIdx]) highIdx = k;
        var high = _compHigh[highIdx]; var low = _compLow.Min(); var range = high - low;
        var since = i - highIdx;
        var drop = range > 1e-12 ? (high - _compClose[i]) / range : 0;
        var a = since >= _s.BarsSinceHigh && range > 1e-12 && drop >= _s.DropFractionOfRange;

        // B: they are all falling
        var falling = 0;
        if (i >= _s.LookbackBars)
            falling = _symbols.Count(s => _closes[s][i] / _closes[s][i - _s.LookbackBars] - 1 < 0);
        var b = i >= _s.LookbackBars && falling >= _s.MinFalling;

        // C: they move as one block
        var window = Math.Min(_s.CohesionWindow, _returns[_symbols[0]].Count);
        double? cohesion = window >= _s.MinWindow ? CohesionCalculator.Cohesion(_symbols.Select(s => (IReadOnlyList<double>)_returns[s]).ToList(), window) : null;
        var belowOpen = _symbols.Count(s => _closes[s][i] < _open[s]);
        var cc = cohesion is { } coh && coh >= _s.CohesionThreshold && (!_s.RequireBelowOpen || belowOpen >= _s.MinBelowOpen);

        var timeOk = start.TimeOfDay < _s.LastSignalStart;
        var cooldownOk = _s.CooldownBars is { } cd ? i - _lastSignalBar > cd : _lastSignalBar == int.MinValue;
        var fired = a && b && cc && timeOk && cooldownOk;
        if (fired) _lastSignalBar = i;
        var reason = fired ? "SEÑAL" : cohesion is null ? "sin dato de cohesión" : !timeOk ? "fuera de hora" : !cooldownOk ? "ya hubo señal" : $"A={a} B={b} C={cc}";
        return new BlockDropResult(start, i, true, fired, a, b, cc, cohesion, since, drop, falling, belowOpen, filled, closes, reason);
    }

    private BlockDropResult Empty(DateTime start, int filled, string reason) =>
        new(start, _bars, false, false, false, false, false, null, 0, 0, 0, 0, filled, new Dictionary<string, double>(), reason);
}
