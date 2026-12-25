using System.Text.Json;

namespace OptionsTrader.WinForms;

// Settings > "Enviar PDF de 1 min a Telegram": today's 1-minute PDFs go to Telegram once made (OneMinutePdfExporter). On by default (no file yet = on).
internal static class PdfTelegramSettingsStore
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OptionsTrader", "pdftelegram.json");

    public static bool Enabled => Load(); // read each time: several instances share the file

    private static bool Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return true;
            using var doc = JsonDocument.Parse(File.ReadAllText(SettingsPath));
            return !doc.RootElement.TryGetProperty("SendPdf", out var val) || val.GetBoolean();
        }
        catch { return true; }
    }

    public static void Save(bool value)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new { SendPdf = value }));
        }
        catch { /* best-effort */ }
    }
}
