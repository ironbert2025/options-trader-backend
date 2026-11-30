using System.Text.Json;
using Microsoft.Web.WebView2.WinForms;

namespace OptionsTrader.WinForms;

// One strike of the graph: its readings as [seconds of the day (Eastern), bid, ask].
internal sealed record StrikeGraphSeries(decimal Strike, List<decimal[]> Points);

// The "Graph Call" / "Graph Put" window: the Ask of a few strikes as dots on a black chart (ChartAssets/strikegraph.html), one gray vertical
// line per minute. It only draws what the host hands it (SetData) — display only, it never touches trades. Remembers where it was left.
internal sealed class StrikeGraphForm : Form
{
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly string _positionKey;
    private bool _ready;
    private string? _pending;

    public StrikeGraphForm(string positionKey)
    {
        _positionKey = positionKey;
        ClientSize = new Size(760, 420);
        BackColor = Color.Black;
        StartPosition = FormStartPosition.Manual;
        var saved = WindowPositionStore.Load(positionKey);
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        Location = saved is { } p && Screen.AllScreens.Any(s => s.WorkingArea.Contains(p))
            ? p
            : new Point(area.Left + 60, area.Top + (positionKey.EndsWith("Put") ? 520 : 60));
        Controls.Add(_web);
        FormClosing += (s, e) =>
        {
            if (WindowState == FormWindowState.Normal)
                try { WindowPositionStore.Save(_positionKey, Location); } catch { /* the position is only a convenience */ }
        };
        Load += async (s, e) => await InitAsync();
    }

    private async Task InitAsync()
    {
        try
        {
            await _web.EnsureCoreWebView2Async();
            _web.CoreWebView2.NavigationCompleted += async (s, e) =>
            {
                if (!e.IsSuccess) return;
                _ready = true;
                if (_pending != null) await PushAsync(_pending);
            };
            var path = Path.Combine(AppContext.BaseDirectory, "ChartAssets", "strikegraph.html");
            _web.CoreWebView2.Navigate(new Uri(path).AbsoluteUri + $"?v={File.GetLastWriteTimeUtc(path).Ticks}");
        }
        catch (Exception ex)
        {
            if (!IsDisposed) Text = $"{Text} — no se pudo abrir el gráfico: {ex.Message}";
        }
    }

    // startSeconds: the second of the day where the chosen minute begins. note: shown while there is nothing to draw.
    public void SetData(string title, int startSeconds, IReadOnlyList<StrikeGraphSeries> series, string? note = null)
    {
        Text = title;
        var json = JsonSerializer.Serialize(new
        {
            title,
            note,
            start = startSeconds,
            series = series.Select(s => new { k = s.Strike.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture), p = s.Points })
        });
        _pending = json;
        if (_ready) _ = PushAsync(json);
    }

    private async Task PushAsync(string json)
    {
        try
        {
            if (!IsDisposed && _web.CoreWebView2 != null) await _web.CoreWebView2.ExecuteScriptAsync($"setData({json});");
        }
        catch { /* display only — never disturb the host */ }
    }
}
