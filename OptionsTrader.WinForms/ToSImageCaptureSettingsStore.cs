using System.Text.Json;

namespace OptionsTrader.WinForms;

// Settings > "Capturar desde ToS Imagen": the external images (_ext.png, OpenExt/CloseExt) come from this app's ToS Imagen window of the
// symbol instead of the screen coordinates. On by default (no file yet = on).
internal static class ToSImageCaptureSettingsStore
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OptionsTrader", "tosimagecapture.json");

    private static bool? _enabled;

    public static bool Enabled => _enabled ??= Load();

    private static bool Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return true;
            using var doc = JsonDocument.Parse(File.ReadAllText(SettingsPath));
            return !doc.RootElement.TryGetProperty("UseToSImage", out var val) || val.GetBoolean();
        }
        catch { return true; }
    }

    public static void Save(bool value)
    {
        _enabled = value;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new { UseToSImage = value }));
        }
        catch { /* kept for this session anyway */ }
    }
}
