namespace OptionsTrader.WinForms;

// A trade's open or close "rayita" as a chart marked it (price, the chart's own seconds = Eastern wall clock as if UTC), kept on the
// panel so the ToS Imagen window can draw the same ones.
internal sealed record TradeSpotMark(decimal Price, long ChartSeconds, string Color, bool IsClose, bool IsCall, string? PairId);
