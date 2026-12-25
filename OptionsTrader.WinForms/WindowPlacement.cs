using System.Text.Json;

namespace OptionsTrader.WinForms;

// A window that comes back where it was left: position, size and maximized, in %AppData%\OptionsTrader\placement_{key}.json.
// Saved as it moves (not only on closing: closing the main form ends the program without closing the others).
internal static class WindowPlacement
{
    private sealed record Saved(int X, int Y, int Width, int Height, bool Maximized);

    public static void Remember(Form form, string key)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OptionsTrader", $"placement_{key}.json");
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(path)) is { Width: > 300, Height: > 200 } s)
            {
                var bounds = new Rectangle(s.X, s.Y, s.Width, s.Height);
                if (Screen.AllScreens.Any(screen => screen.WorkingArea.IntersectsWith(bounds))) // that monitor is still there
                {
                    form.StartPosition = FormStartPosition.Manual;
                    form.WindowState = FormWindowState.Normal;
                    form.Bounds = bounds;
                    if (s.Maximized) form.WindowState = FormWindowState.Maximized;
                }
            }
        }
        catch { /* unreadable: the window's own default */ }

        void Save(object? sender, EventArgs e)
        {
            try
            {
                if (!form.Visible || form.WindowState == FormWindowState.Minimized) return;
                var b = form.WindowState == FormWindowState.Normal ? form.Bounds : form.RestoreBounds;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(new Saved(b.X, b.Y, b.Width, b.Height, form.WindowState == FormWindowState.Maximized)));
            }
            catch { /* best-effort */ }
        }
        form.ResizeEnd += Save;   // moved or resized by hand
        form.SizeChanged += Save; // maximized / restored
        form.FormClosing += (s, e) => Save(s, e);
    }
}
