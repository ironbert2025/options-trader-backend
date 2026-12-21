namespace OptionsTrader.WinForms;

// A trade's open or close "rayita" as a chart marked it (price, the chart's own seconds = Eastern wall clock as if UTC), kept on the
// panel so the ToS Imagen window can draw the same ones.
// A Stk line of panel 2 as the page holds it: Time = chart seconds of its anchor candle.
internal sealed record StrikeLineMark(long Time, decimal Price, string? Label, bool Dashed, string? Color, bool Reinforced, StrikeResultMark? Result = null);
internal sealed record StrikeResultMark(decimal Ask, decimal Pct);

internal sealed record TradeSpotMark(decimal Price, long ChartSeconds, string Color, bool IsClose, bool IsCall, string? PairId);
