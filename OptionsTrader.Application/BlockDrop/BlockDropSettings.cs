namespace OptionsTrader.Application.BlockDrop;

// Every threshold of the block-drop detector (nothing is a constant in the logic).
public sealed class BlockDropSettings
{
    public int CandleMinutes { get; set; } = 5;

    // Cohesion window: it grows from MinWindow returns up to CohesionWindow (no waiting for the first hour).
    public int CohesionWindow { get; set; } = 12;
    public int MinWindow { get; set; } = 6;

    // A: the day's high (of the composite, by candle high) is at least BarsSinceHigh candles back, and the price is at least
    // DropFractionOfRange of the day's composite range under that high.
    public int BarsSinceHigh { get; set; } = 3;
    public double DropFractionOfRange { get; set; } = 1.0 / 3.0;

    // B: the return of the last LookbackBars candles is negative in at least MinFalling of the symbols.
    public int LookbackBars { get; set; } = 3;
    public int MinFalling { get; set; } = 4;

    // C: cohesion at or over the threshold, and (optionally) the symbols closing under their own day's open.
    public double CohesionThreshold { get; set; } = 0.85;
    public bool RequireBelowOpen { get; set; } = true;
    public int MinBelowOpen { get; set; } = 4;

    // No signal for a candle that starts at or after this time (Eastern). One signal per session unless CooldownBars is set.
    public TimeSpan LastSignalStart { get; set; } = new(14, 30, 0);
    public int? CooldownBars { get; set; }

    public BlockDropSettings Clone() => (BlockDropSettings)MemberwiseClone();
}
