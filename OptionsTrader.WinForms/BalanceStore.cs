using System.Text.Json;

namespace OptionsTrader.WinForms;

public enum BalanceMode { Demo, Real }

// Account balance, one per trading mode: balance_demo.json and balance_real.json next to the other local
// settings. The balance sizes the positions (Position Size % of it). Demo and Real trades add their net PnL to
// their own balance when they close (Simulation trades touch nothing). Shared between app instances through
// the files themselves, so every read-modify-write is guarded by a per-mode mutex that works across
// processes.
//
// The old single balance.json is only a seed: the first time either file is missing it is copied into it.
public static class BalanceStore
{
    // Only a test harness sets this (the real folder comes from the user's AppData).
    internal static string? FolderOverrideForTests;
    private static string Folder => FolderOverrideForTests ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OptionsTrader");
    private static string LegacyPath => Path.Combine(Folder, "balance.json");

    public const string DemoFileName = "balance_demo.json";
    public const string RealFileName = "balance_real.json";
    public static string DirectoryPath => Folder;

    private static string PathFor(BalanceMode mode) => Path.Combine(Folder, mode == BalanceMode.Demo ? DemoFileName : RealFileName);

    public static decimal Load(BalanceMode mode)
    {
        EnsureSeeded(mode);
        return ReadFile(PathFor(mode));
    }

    public static void Save(BalanceMode mode, decimal balance)
    {
        Directory.CreateDirectory(Folder);
        WithLock(mode, () => File.WriteAllText(PathFor(mode), JsonSerializer.Serialize(balance)));
    }

    // Trade closed: the balance of its mode += net result (re-read under the lock, so two instances closing at
    // nearly the same time both land). Returns the new balance.
    public static decimal AddToBalance(BalanceMode mode, decimal net)
    {
        Directory.CreateDirectory(Folder);
        decimal result = 0m;
        WithLock(mode, () =>
        {
            EnsureSeeded(mode);
            result = ReadFile(PathFor(mode)) + net;
            File.WriteAllText(PathFor(mode), JsonSerializer.Serialize(result));
        });
        return result;
    }

    // ---- Reinvestment fund (Premium mode), one per mode: net results of trades that are NOT added to the balance but to the position amount ----
    public const string PremiumDemoFileName = "premium_demo.json";
    public const string PremiumRealFileName = "premium_real.json";
    private static string PremiumPath(BalanceMode mode) => Path.Combine(Folder, mode == BalanceMode.Demo ? PremiumDemoFileName : PremiumRealFileName);

    public static decimal LoadPremiumFund(BalanceMode mode) => ReadFile(PremiumPath(mode));

    // fund = max(0, fund + net): gains build it, losses and commissions eat it, never below zero (the balance is not touched).
    public static decimal AddToPremiumFund(BalanceMode mode, decimal net)
    {
        Directory.CreateDirectory(Folder);
        decimal result = 0m;
        WithLock(mode, () =>
        {
            result = Math.Max(0m, ReadFile(PremiumPath(mode)) + net);
            File.WriteAllText(PremiumPath(mode), JsonSerializer.Serialize(result));
        });
        return result;
    }

    public static void ResetPremiumFund(BalanceMode mode)
    {
        Directory.CreateDirectory(Folder);
        WithLock(mode, () => File.WriteAllText(PremiumPath(mode), JsonSerializer.Serialize(0m)));
    }

    // The fund goes into the balance of its mode and is emptied. Returns the new balance.
    public static decimal MovePremiumFundToBalance(BalanceMode mode)
    {
        Directory.CreateDirectory(Folder);
        decimal balance = 0m;
        WithLock(mode, () =>
        {
            EnsureSeeded(mode);
            balance = ReadFile(PathFor(mode)) + ReadFile(PremiumPath(mode));
            File.WriteAllText(PathFor(mode), JsonSerializer.Serialize(balance));
            File.WriteAllText(PremiumPath(mode), JsonSerializer.Serialize(0m));
        });
        return balance;
    }

    // Money a position may use: balance x Position Size %, plus the reinvestment fund of that mode in Premium mode.
    public static decimal PositionAmount(BalanceMode mode, decimal balance, decimal pct) =>
        balance * pct / 100m + (ReinvestModeStore.Load() == ReinvestMode.Premium ? LoadPremiumFund(mode) : 0m);

    private static void EnsureSeeded(BalanceMode mode)
    {
        var path = PathFor(mode);
        if (File.Exists(path) || !File.Exists(LegacyPath)) return;
        try { Directory.CreateDirectory(Folder); File.Copy(LegacyPath, path, overwrite: false); }
        catch { /* another instance seeded it first — fine */ }
    }

    // A reader can catch the file while another instance is writing it — retry a few times.
    private static decimal ReadFile(string path)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return 0m;
                return JsonSerializer.Deserialize<decimal>(File.ReadAllText(path));
            }
            catch (IOException) { Thread.Sleep(40); }
            catch (JsonException) { Thread.Sleep(40); }
        }
        return 0m;
    }

    private static void WithLock(BalanceMode mode, Action action)
    {
        using var mutex = new Mutex(false, $@"Local\OptionsTrader_Balance{mode}");
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
            catch (AbandonedMutexException) { acquired = true; } // a process died holding it — we own it now
            action();
        }
        finally
        {
            if (acquired) mutex.ReleaseMutex();
        }
    }
}
