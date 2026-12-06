using OptionsTrader.Application.DTOs.Streaming;

namespace OptionsTrader.WinForms;

// Today's premarket (before 9:30 ET) as 1-minute candles, built only from what the live feed delivers while the app is running (no history
// request): panel 2 drops those ticks, so it hands them over here. For the "ToS Imagen" window. Kept per symbol for the life of the process.
internal static class PremarketCandles
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, MinuteCandleStore> Stores = new();

    private static MinuteCandleStore Of(string symbol) => Stores.GetOrAdd(symbol, _ => new MinuteCandleStore());

    public static void OnTick(string symbol, DateTime utc, decimal price)
    {
        if (price > 0) Of(symbol).OnTick(utc, price);
    }

    public static void OnBar(string symbol, CandleData bar)
    {
        if (bar.Close > 0) Of(symbol).OnBar(bar);
    }

    public static List<CandleData> Get(string symbol, DateTime startUtc, DateTime endUtc) => Of(symbol).GetRange(startUtc, endUtc, null);
}
