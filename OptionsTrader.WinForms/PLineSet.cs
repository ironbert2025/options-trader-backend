using System.Text.Json;

namespace OptionsTrader.WinForms;

// The P-Lines of one symbol, owned by panel 2 and shown by every chart of it: panel 2, the 1-minute window and ToS Imagen (live and
// Simulator). A line drawn or deleted on any of them changes this set, and each chart redraws from it. Session only.
// A line is "pending" until the price reaches it from the side it was placed on; crossed, it stays drawn but no longer fires.
internal sealed class PLineSet
{
    private readonly List<(decimal Price, string Direction)> _drawn = new();
    private readonly List<(decimal Price, string Direction)> _pending = new();

    public event Action? Changed;

    // In the order they were placed (the last one is the newest).
    public IReadOnlyList<(decimal Price, string Direction)> All => _drawn;
    public List<decimal> PendingPrices() => _pending.Select(l => l.Price).ToList();

    private static bool Same(decimal a, decimal b) => Math.Abs(a - b) < 0.005m;

    // direction: "above" fires when the price rises to the line, "below" when it falls to it.
    public void Add(decimal price, string direction)
    {
        if (_drawn.Any(l => Same(l.Price, price))) return;
        _drawn.Add((price, direction));
        _pending.Add((price, direction));
        Changed?.Invoke();
    }

    public void Remove(decimal price)
    {
        _pending.RemoveAll(l => Same(l.Price, price));
        if (_drawn.RemoveAll(l => Same(l.Price, price)) > 0) Changed?.Invoke();
    }

    public void Clear()
    {
        _pending.Clear();
        if (_drawn.Count == 0) return;
        _drawn.Clear();
        Changed?.Invoke();
    }

    // Each pending line the price has reached fires once.
    public void Cross(decimal price, Action<decimal, string> crossed)
    {
        for (var i = _pending.Count - 1; i >= 0; i--)
        {
            var (line, direction) = _pending[i];
            if (!(direction == "above" ? price >= line : price <= line)) continue;
            _pending.RemoveAt(i);
            crossed(line, direction);
        }
    }

    // The list as the pages take it: [{ price, direction }].
    public string Json() => JsonSerializer.Serialize(_drawn.Select(l => new { price = l.Price, direction = l.Direction }));
}
