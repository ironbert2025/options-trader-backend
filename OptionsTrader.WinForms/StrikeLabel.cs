namespace OptionsTrader.WinForms;

// A Label that can show a WHITE line through its text (the "tachada" state of the header trend words). The built-in
// FontStyle.Strikeout would take the text color (red / green), so the line is drawn by hand.
internal sealed class StrikeLabel : Label
{
    private bool _struck;

    public bool Struck
    {
        get => _struck;
        set { if (_struck == value) return; _struck = value; Invalidate(); }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (!_struck || string.IsNullOrEmpty(Text)) return;
        var textWidth = TextRenderer.MeasureText(e.Graphics, Text, Font, Size.Empty, TextFormatFlags.NoPadding).Width;
        var y = Height / 2f + 1f;
        using var pen = new Pen(Color.White, Math.Max(1.5f, Height / 12f));
        e.Graphics.DrawLine(pen, 0, y, Math.Min(Width, textWidth + 2), y);
    }
}

// The day's choice for the two trend words of a chart header (0 = automatic, 1 = struck out, 2 = "Lateral"), one small file per symbol
// and panel mode in %AppData%\OptionsTrader. It only counts on the day it was saved (Eastern date): the next day it reads as automatic.
internal static class TrendLabelOverrideStore
{
    private static string PathFor(string symbol, string mode) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OptionsTrader", $"trend_override_{symbol}_{mode}.txt");

    public static (int Long, int Short) Load(string symbol, string mode)
    {
        try
        {
            var path = PathFor(symbol, mode);
            if (!File.Exists(path)) return (0, 0);
            var lines = File.ReadAllLines(path);
            if (lines.Length >= 3 && lines[0].Trim() == TLineStore.TodayEastern().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) &&
                int.TryParse(lines[1], out var l) && int.TryParse(lines[2], out var s) && l is >= 0 and <= 2 && s is >= 0 and <= 2)
                return (l, s);
        }
        catch { /* unreadable = automatic */ }
        return (0, 0);
    }

    public static void Save(string symbol, string mode, int longMode, int shortMode)
    {
        try
        {
            var path = PathFor(symbol, mode);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllLines(path, new[]
            {
                TLineStore.TodayEastern().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                longMode.ToString(), shortMode.ToString()
            });
        }
        catch { /* best effort */ }
    }
}
