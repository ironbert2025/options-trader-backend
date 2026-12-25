using System.Text.Json;

namespace OptionsTrader.WinForms;

// One line per time the balance of a mode (Demo / Real) was set by hand — "Balance = 4000 added" in the Balance tab. Written when the user
// finishes editing the Balance box on the Options Quotes tab (Form1) and by the tab's own "Add balance" control (which can be back-dated).
// Shared by every app instance (one process per ticker), so the same exclusive-lock-with-retry pattern as TradeHistoryStore.
internal record BalanceEvent(string Mode, DateTime Time, decimal Balance);

internal static class BalanceEventsStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OptionsTrader", "balance_events.json");

    public static List<BalanceEvent> Load()
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                if (!File.Exists(FilePath)) return new List<BalanceEvent>();
                using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                var json = reader.ReadToEnd();
                return string.IsNullOrWhiteSpace(json)
                    ? new List<BalanceEvent>()
                    : (JsonSerializer.Deserialize<List<BalanceEvent>>(json) ?? new List<BalanceEvent>());
            }
            catch (IOException) { Thread.Sleep(50); }
            catch { return new List<BalanceEvent>(); }
        }
        return new List<BalanceEvent>();
    }

    public static void Add(string mode, DateTime time, decimal balance)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                using var stream = new FileStream(FilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                List<BalanceEvent> events;
                using (var reader = new StreamReader(stream, leaveOpen: true))
                {
                    var json = reader.ReadToEnd();
                    events = string.IsNullOrWhiteSpace(json)
                        ? new List<BalanceEvent>()
                        : (JsonSerializer.Deserialize<List<BalanceEvent>>(json) ?? new List<BalanceEvent>());
                }
                events.Add(new BalanceEvent(mode, time, balance));
                stream.SetLength(0);
                stream.Position = 0;
                using (var writer = new StreamWriter(stream, leaveOpen: true))
                    writer.Write(JsonSerializer.Serialize(events));
                return;
            }
            catch (IOException) { Thread.Sleep(50); }
            catch { return; } // corrupt file or similar — not a locking issue
        }
    }
}
