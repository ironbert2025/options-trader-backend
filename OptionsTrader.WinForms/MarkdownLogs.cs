namespace OptionsTrader.WinForms;

// Master switches for the Obsidian ".md" logs that cost disk writes and chart screenshots while the app runs.
// Switched off for performance; set a flag back to true to get that log again (no code was deleted).
internal static class MarkdownLogs
{
    public const bool EventLogs = false;          // "..._<SYMBOL>_EventLogs.md" (EventLogMarkdownWriter, all charts)
    public const bool SimulatorLogs = false;      // the simulator's event log and its price-action .md + screenshots
}
