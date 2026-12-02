using System.Text.Json;
using Microsoft.Web.WebView2.WinForms;

namespace OptionsTrader.WinForms;

// A trade on a strike of the graph (any kind: Demo, Real, Simulation, a practice): entry and exit as seconds of the Eastern day; no exit = open.
internal sealed record GraphTradeMark(bool Calls, decimal Strike, int EntrySec, int? ExitSec, DateOnly? Expiration = null);

// One strike of the graph: its readings as [seconds of the day (Eastern), bid, ask].
internal sealed record StrikeGraphSeries(decimal Strike, List<decimal[]> Points);

// The "Graph Call" / "Graph Put" window: the Ask (and, through its "Bid" button, a twin window with the Bid) of a few strikes as dots on a black chart (ChartAssets/strikegraph.html), one gray vertical
// line per minute. It only draws what the host hands it (SetData) — display only, it never touches trades. Remembers where it was left.
internal sealed class StrikeGraphForm : Form
{
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly string _positionKey;
    private bool _ready;
    private string? _pending;
    private readonly bool _bid;                // this window draws the Bid (the twin of an Ask window)
    private StrikeGraphForm? _bidWindow;       // the Ask window's Bid twin, while open
    private int? _end;
    private IReadOnlyList<GraphTradeMark>? _trades;
    private int _openBoth;                     // bumped each time the host wants Ask+Bid switched on
    private (string Title, int Start, IReadOnlyList<StrikeGraphSeries> Series, string? Note)? _data;

    public StrikeGraphForm(string positionKey, bool bid = false)
    {
        _positionKey = positionKey;
        _bid = bid;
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
        FormClosed += (s, e) => _bidWindow?.Close(); // the Bid twin goes with its Ask window
        Load += async (s, e) => await InitAsync();
    }

    // The "Bid" button of the Ask window: opens the twin window with the same strikes and readings, drawn by their Bid; again closes it.
    private void ToggleBidWindow()
    {
        if (_bidWindow != null) { _bidWindow.Close(); return; }
        var window = new StrikeGraphForm(_positionKey + "_Bid", bid: true);
        window.FormClosed += (s, e) =>
        {
            _bidWindow = null;
            if (!IsDisposed) Push(); // the button goes off
        };
        _bidWindow = window;
        // first time: just below the Ask window
        if (WindowPositionStore.Load(_positionKey + "_Bid") == null) window.Location = new Point(Left + 40, Top + 80);
        window.Show(Owner ?? this);
        Push();
    }

    private async Task InitAsync()
    {
        try
        {
            await _web.EnsureCoreWebView2Async();
            _web.CoreWebView2.WebMessageReceived += (s, e) =>
            {
                // opening a window from inside the WebView2 event is deferred (re-entrancy)
                if (!_bid && e.WebMessageAsJson == "\"bid\"") BeginInvoke(ToggleBidWindow);
            };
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

    // Switches Ask+Bid on (the "Ask/Bid" button of the charts); it takes effect with the next data.
    public void ShowAskAndBid() => _openBoth++;

    // startSeconds: the second of the day where the chosen minute begins. note: shown while there is nothing to draw.
    // endSeconds: when given, the graph is of ONE candle: exactly from startSeconds to endSeconds.
    public void SetData(string title, int startSeconds, IReadOnlyList<StrikeGraphSeries> series, string? note = null, int? endSeconds = null,
        IReadOnlyList<GraphTradeMark>? trades = null)
    {
        _end = endSeconds;
        _trades = trades;
        _data = (title, startSeconds, series, note);
        Push();
    }

    // Draws the last data, here and in the Bid twin.
    private void Push()
    {
        if (_data is not var (title, startSeconds, series, note))
        {
            return;
        }
        if (_bid) title = title.Replace("Ask", "Bid");
        Text = title;
        _bidWindow?.SetData(title, startSeconds, series, note, _end, _trades);
        var json = JsonSerializer.Serialize(new
        {
            bid = _bid,
            bidButton = !_bid,
            bidOpen = _bidWindow != null,
            openBoth = _bid ? 0 : _openBoth,
            title,
            note,
            start = startSeconds,
            end = _end,
            trades = _trades?.Select(t => new { k = t.Strike.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture), e = t.EntrySec, x = t.ExitSec }),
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
