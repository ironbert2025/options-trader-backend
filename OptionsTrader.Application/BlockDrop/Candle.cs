namespace OptionsTrader.Application.BlockDrop;

// One OHLC candle; Start is the Eastern wall-clock start of the candle.
public readonly record struct Candle(DateTime Start, double Open, double High, double Low, double Close);
