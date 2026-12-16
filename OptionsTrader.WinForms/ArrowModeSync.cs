namespace OptionsTrader.WinForms;

// "Flecha" in any ToS Imagen window arms (or disarms) it in every one of this PC: each symbol may run in its own instance of the
// program, so the order goes through a small local file the windows watch.
internal static class ArrowModeSync
{
    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OptionsTrader");
    private const string FileName = "tosarrow.json";

    public static void Send(Guid sender, bool on)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(Path.Combine(Folder, FileName), $"{sender:N} {(on ? 1 : 0)} {DateTime.UtcNow.Ticks}");
        }
        catch { /* another window is writing it: this click stays local */ }
    }

    // Calls back (on a worker thread) with the orders of the OTHER windows. Dispose to stop.
    public static IDisposable? Watch(Guid own, Action<bool> order)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var watcher = new FileSystemWatcher(Folder, FileName) { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName };
            void Read(object sender, FileSystemEventArgs e)
            {
                try
                {
                    var parts = File.ReadAllText(e.FullPath).Split(' ');
                    if (parts.Length == 3 && parts[0] != own.ToString("N")) order(parts[1] == "1");
                }
                catch { /* half-written: the next change event reads it */ }
            }
            watcher.Changed += Read;
            watcher.Created += Read;
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch { return null; }
    }
}
