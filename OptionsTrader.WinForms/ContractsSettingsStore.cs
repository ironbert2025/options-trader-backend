using System.Text.Json;

namespace OptionsTrader.WinForms;

// The Contracts selection ("1".."6" or "PositionSize"), one per kind of trade: Demo (also Simulation and Practice) and Real.
// Named like the balance files: contracts_demo.json / contracts_real.json.
public static class ContractsSettingsStore
{
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OptionsTrader");

    // The single selection of earlier versions: the Demo one starts from it. Never rewritten, so an older copy of the app keeps working.
    private static readonly string OldFilePath = Path.Combine(Folder, "contracts_settings.json");

    private static string PathOf(BalanceMode mode) => Path.Combine(Folder, mode == BalanceMode.Real ? "contracts_real.json" : "contracts_demo.json");

    // A missing Real file, or any unreadable one, is 1 contract: Real never inherits a bigger size by itself.
    public static string Load(BalanceMode mode)
    {
        try
        {
            var path = PathOf(mode);
            if (!File.Exists(path))
            {
                if (mode == BalanceMode.Real || !File.Exists(OldFilePath)) return "1";
                path = OldFilePath;
            }
            return JsonSerializer.Deserialize<string>(File.ReadAllText(path)) ?? "1";
        }
        catch { return "1"; }
    }

    public static void Save(BalanceMode mode, string value)
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(PathOf(mode), JsonSerializer.Serialize(value));
    }
}
