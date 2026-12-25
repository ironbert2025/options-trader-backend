namespace OptionsTrader.WinForms;

// The "PC" part of the vault note names, {date}_{PC}_{SYMBOL}_{kind}.md: DESKTOP (the AR_DESKTOP machine) or the machine's own name,
// followed by the symbol's place in this PC's ticker list — DESKTOP_1_AAPL, DESKTOP_2_TSLA, AALP_2_GOOG. Notes that are not about one
// symbol carry no number.
internal static class NoteNames
{
    public static string Pc { get; } =
        string.Equals(Environment.MachineName, "AR_Desktop", StringComparison.OrdinalIgnoreCase) ? "DESKTOP" : Environment.MachineName;

    public static string PcFor(string symbol)
    {
        try
        {
            var index = TickerSettingsStore.Load().FindIndex(t => string.Equals(t.Symbol, symbol, StringComparison.OrdinalIgnoreCase));
            return index < 0 ? Pc : $"{Pc}_{index + 1}";
        }
        catch { return Pc; }
    }
}
