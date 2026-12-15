namespace OptionsTrader.Application.BlockDrop;

// Builds OHLC candles (any size in minutes) from the ticks of one regular session (9:30-16:00 Eastern).
public static class TickCandleBuilder
{
    public static readonly TimeSpan SessionOpen = new(9, 30, 0);
    public static readonly TimeSpan SessionClose = new(16, 0, 0);

    // Ticks come in time order; prices <= 0 (the feed's empty ticks) are ignored. A slot without ticks gives no candle.
    public static List<Candle> Build(IEnumerable<(TimeSpan Time, double Price)> ticks, DateTime date, int minutes)
    {
        var slots = new SortedDictionary<int, double[]>(); // slot -> O,H,L,C
        foreach (var (time, price) in ticks)
        {
            if (price <= 0 || time < SessionOpen || time >= SessionClose) continue;
            var slot = (int)((time - SessionOpen).TotalMinutes / minutes);
            if (!slots.TryGetValue(slot, out var c)) slots[slot] = new[] { price, price, price, price };
            else { c[1] = Math.Max(c[1], price); c[2] = Math.Min(c[2], price); c[3] = price; }
        }
        return slots.Select(kv => new Candle(date.Date + SessionOpen + TimeSpan.FromMinutes(kv.Key * minutes), kv.Value[0], kv.Value[1], kv.Value[2], kv.Value[3])).ToList();
    }
}
