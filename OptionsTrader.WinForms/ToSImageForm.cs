using System.Globalization;
using System.Text.Json;
using Microsoft.Web.WebView2.WinForms;
using OptionsTrader.Application.DTOs.Streaming;

namespace OptionsTrader.WinForms;

// "ToS Imagen": a ThinkOrSwim screenshot (copied by hand into C:\OptionsData\ToSImages\{SYMBOL}\, the newest one is shown) with today's 15m RTH
// candles drawn live at its right, on the same price scale, and the live price as a line across both — to see the price come near the zones drawn
// in the image. The image is calibrated with two clicks (a point and its price, twice), saved next to it as "{image}.calib.json".
// With the two vertical marks A and B (the gray stretch at the end of the screenshot): the live premarket candles go between them, and from B on
// the image is replaced by black with the RTH candles (the screenshot's zone lines carried on across it, found by the page). The candles are the Charts tab's own (no request to Schwab); the premarket ones only
// exist for the time the app has been running (PremarketCandles). In the Simulator they are the replayed day's, up to the replay clock. Display only.
internal sealed class ToSImageForm : Form
{
    private const string RootFolder = @"C:\OptionsData\ToSImages";
    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");

    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private readonly string _symbol;
    private readonly string _folder;
    private readonly string _positionKey;
    private readonly Func<DateTime, DateTime, List<CandleData>> _minutes;
    private readonly Func<Task<double?>> _barSpacing; // panel 2's candle width, followed as its zoom changes
    private double _spacing = 12;
    private readonly Func<DateTime, DateTime, List<CandleData>>? _csvMinutes; // the Simulator's other source: the polling CSV
    private readonly Func<Task<IReadOnlyList<StrikeLineMark>>>? _strikeLines;  // panel 2's Stk lines
    private readonly Func<IReadOnlyList<TradeSpotMark>>? _tradeMarks;         // panel 2's trade rayitas
    private bool _useCsv;             // websocket by default
    private readonly Func<(DateOnly Day, DateTime ClockUtc)>? _replay; // the Simulator's day and clock; null = live
    private bool _ready;
    private bool _busy;
    private string? _image;           // path of the image on screen
    private DateTime _imageWritten;
    private string _lastCandles = string.Empty;

    private sealed record Calibration(double Y1, double P1, double Y2, double P2, double? Ax = null, double? Bx = null, // image pixels
        List<ArrowMark>? Arrows = null, List<ZoneMark>? ZonesAdd = null, List<double>? ZonesDel = null);
    // A zone line the user added by hand (its exact price, red = supply line, else green); ZonesDel: prices of detected lines the user removed.
    private sealed record ZoneMark(double P, bool Red);
    // The user's arrow at a zone: x in image-pixel units, the ends as prices; drawn on Day while candle FromI was forming (the rule starts there).
    private sealed record ArrowMark(double X1, double P1, double X2, double P2, string Day, int FromI);
    private sealed record WindowSize(int Width, int Height);

    public string Symbol => _symbol;

    // As a cell of the ETFs window: no frame of its own, and it neither sizes, places nor raises itself.
    internal void Embed()
    {
        TopLevel = false;
        FormBorderStyle = FormBorderStyle.None;
        Dock = DockStyle.Fill;
        _embedded = true;
    }

    private bool _embedded;
    private readonly Guid _arrowId = Guid.NewGuid(); // to skip its own "Flecha" orders

    // The ETFs window's shared toolbar presses this cell's own button (by its id in the page).
    internal Task PressAsync(string buttonId) => RunAsync($"document.getElementById('{buttonId}')?.click();");

    // DZ/SZ drawn with two clicks (not in the Simulator): armed by the page's button, or by the ETFs window's shared one for its cells; the page reports each click and the
    // zones to keep (today's, per symbol, apart from the calibration so a new screenshot does not lose them).
    internal Task ArmZonesAsync(bool on) => RunAsync($"armDrawn({(on ? "true" : "false")});");
    internal event Action? ZoneClicked;
    private sealed record DrawnZone(string Day, double G, double R, double X);
    private string DrawnPath => Path.Combine(_folder, "drawn_zones.json");
    private DateTime _drawnStamp; // the file as last pushed or written here: another window of the symbol (ETFs cell / own) may change it

    private async Task PushDrawnIfChangedAsync()
    {
        if (_replay != null) return;
        var stamp = File.GetLastWriteTimeUtc(DrawnPath);
        if (stamp == _drawnStamp) return;
        _drawnStamp = stamp;
        await RunAsync($"setDrawnZones({DrawnJson()});");
    }

    private string DrawnJson()
    {
        List<DrawnZone>? zones = null;
        try { if (File.Exists(DrawnPath)) zones = Read<List<DrawnZone>>(DrawnPath); } catch { /* starts empty */ }
        return JsonSerializer.Serialize((zones ?? new()).Select(z => new { day = z.Day, g = z.G, r = z.R, x = z.X }));
    }

    // The toolbar's "ETFs" button: only where someone listens (set before the window is shown).
    internal event Action? EtfsRequested;

    // The live windows (not the Simulator's), for the external images (ExternalScreenCapture).
    private static readonly List<ToSImageForm> Live = new();
    internal static ToSImageForm? LiveFor(string symbol) =>
        Live.LastOrDefault(w => !w.IsDisposed && string.Equals(w._symbol, symbol, StringComparison.OrdinalIgnoreCase));

    // The chart as drawn (the page's canvas: no buttons, no hints), as PNG. Null while minimized or not loaded yet.
    internal async Task<byte[]?> CaptureChartPngAsync()
    {
        if (InvokeRequired) return await (Task<byte[]?>)Invoke(CaptureChartPngAsync);
        if (IsDisposed || !_ready || WindowState == FormWindowState.Minimized || _web.CoreWebView2 == null) return null;
        _lastCandles = string.Empty; await RefreshAsync(); await Task.Delay(120); // the lines / marks of this very moment are on the picture
        var json = await _web.CoreWebView2.ExecuteScriptAsync("document.getElementById('c').toDataURL('image/png')");
        var url = JsonSerializer.Deserialize<string>(json);
        var comma = url?.IndexOf(',') ?? -1;
        return comma < 0 ? null : Convert.FromBase64String(url![(comma + 1)..]);
    }

    public ToSImageForm(string symbol, Func<DateTime, DateTime, List<CandleData>> minuteCandles,
        Func<Task<double?>> barSpacing, Func<(DateOnly Day, DateTime ClockUtc)>? replay = null,
        Func<DateTime, DateTime, List<CandleData>>? csvMinutes = null, Func<IReadOnlyList<TradeSpotMark>>? tradeMarks = null,
        Func<Task<IReadOnlyList<StrikeLineMark>>>? strikeLines = null)
    {
        _tradeMarks = tradeMarks;
        _strikeLines = strikeLines;
        _csvMinutes = csvMinutes;
        _symbol = symbol;
        _minutes = minuteCandles;
        _barSpacing = barSpacing;
        _replay = replay;
        if (replay != null) _timer.Interval = 250; // follow the replay closely
        else
        {
            Live.Add(this);
            FormClosed += (s, e) => Live.Remove(this);
            var arrowWatch = ArrowModeSync.Watch(_arrowId, on =>
            {
                if (IsDisposed || !IsHandleCreated) return;
                try { BeginInvoke(() => _ = RunAsync($"setArrowMode({(on ? "true" : "false")});")); }
                catch (InvalidOperationException) { /* closing */ }
            });
            FormClosed += (s, e) => arrowWatch?.Dispose();
        }
        _folder = Path.Combine(RootFolder, symbol.TrimStart('$').ToUpperInvariant()); // $SPX -> SPX
        _positionKey = $"tosimage_{symbol.TrimStart('$')}";
        Text = $"{symbol} — ToS Imagen";
        BackColor = Color.Black;
        ClientSize = new Size(1000, 520);
        try { Directory.CreateDirectory(_folder); } catch { /* the page says there is no image */ }
        if (Read<WindowSize>(SizePath) is { Width: > 300, Height: > 200 } size) ClientSize = new Size(size.Width, size.Height);
        var saved = WindowPositionStore.Load(_positionKey);
        if (saved is { } p && Screen.AllScreens.Any(s => s.WorkingArea.Contains(p)))
        {
            StartPosition = FormStartPosition.Manual;
            Location = p;
        }
        else StartPosition = FormStartPosition.CenterScreen;
        Controls.Add(_web);
        FormClosing += (s, e) =>
        {
            _timer.Stop();
            if (!TopLevel || WindowState != FormWindowState.Normal) return;
            try { WindowPositionStore.Save(_positionKey, Location); Write(SizePath, new WindowSize(ClientSize.Width, ClientSize.Height)); }
            catch { /* only a convenience */ }
        };
        FormClosed += (s, e) => _timer.Dispose();
        Load += async (s, e) => await InitAsync();
        _timer.Tick += async (s, e) => await RefreshAsync();
    }

    private string SizePath => Path.Combine(_folder, "window.json");
    private static string CalibrationPath(string image) => image + ".calib.json";

    private async Task InitAsync()
    {
        try
        {
            await _web.EnsureCoreWebView2Async();
            _web.CoreWebView2.WebMessageReceived += (s, e) => OnPageMessage(e.WebMessageAsJson);
            _web.CoreWebView2.NavigationCompleted += async (s, e) =>
            {
                if (!e.IsSuccess) return;
                _ready = true;
                _image = null;
                _lastCandles = string.Empty;
                PushPLines();
                if (_replay == null) // a reload of the page starts empty: push them again
                {
                    _drawnStamp = default;
                    await PushDrawnIfChangedAsync();
                    if (!_embedded) await RunAsync("showDrawnButton();");
                }
                if (EtfsRequested != null) await RunAsync("showEtfsButton();");
                if (_embedded) await RunAsync("document.getElementById('bar').style.visibility = 'hidden';"); // the space stays; the ETFs window has one bar for all
                await RefreshAsync();
                _timer.Start();
            };
            var path = Path.Combine(AppContext.BaseDirectory, "ChartAssets", "tosimage.html");
            _web.CoreWebView2.Navigate(new Uri(path).AbsoluteUri + $"?v={File.GetLastWriteTimeUtc(path).Ticks}");
        }
        catch (Exception ex)
        {
            if (!IsDisposed) Text = $"{_symbol} — no se pudo abrir: {ex.Message}";
        }
    }

    // The symbol's shared P-Lines (see PLineSet): drawn here, and drawn or deleted from here.
    private PLineSet? _pLines;

    internal void AttachPLines(PLineSet lines)
    {
        _pLines = lines;
        lines.Changed += PushPLines;
        FormClosed += (s, e) => lines.Changed -= PushPLines;
        PushPLines();
    }

    private async void PushPLines()
    {
        try
        {
            if (_pLines == null || !_ready || IsDisposed || _web.CoreWebView2 == null) return;
            await _web.CoreWebView2.ExecuteScriptAsync($"setPLines({_pLines.Json()});");
        }
        catch { /* the window is closing */ }
    }

    private static double? Optional(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number ? el.GetDouble() : null;

    // {type:"calib", y1, p1, y2, p2, ax?, bx?} to keep the calibration of the image on screen; {type:"clear"} to drop it.
    private void OnPageMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var type = root.GetProperty("type").GetString();
            if (type == "source")
            {
                _useCsv = _csvMinutes != null && root.GetProperty("csv").GetBoolean();
                _ = RefreshAsync(); // now, not at the next tick
                return;
            }
            if (type == "fit") // the page's content width: the window as wide as the image and the session need
            {
                if (TopLevel && WindowState == FormWindowState.Normal) ClientSize = new Size(Math.Max(280, root.GetProperty("width").GetInt32()), ClientSize.Height);
                return;
            }
            if (type == "arrowmode") { if (_replay == null) ArrowModeSync.Send(_arrowId, root.GetProperty("on").GetBoolean()); return; }
            if (type == "etfs") { BeginInvoke(() => EtfsRequested?.Invoke()); return; } // not inside the WebView2 event
            if (type == "zones") { JournalZones(root); return; }
            if (type == "drawn_activity") { ZoneClicked?.Invoke(); return; }
            if (type == "drawn_save")
            {
                Write(DrawnPath, root.GetProperty("zones").EnumerateArray().Select(z => new DrawnZone(z.GetProperty("day").GetString() ?? "",
                    z.GetProperty("g").GetDouble(), z.GetProperty("r").GetDouble(), z.GetProperty("x").GetDouble())).ToList());
                _drawnStamp = File.GetLastWriteTimeUtc(DrawnPath);
                return;
            }
            if (type == "pline_add") { _pLines?.Add(Math.Round(root.GetProperty("price").GetDecimal(), 2), root.GetProperty("direction").GetString() ?? "above"); return; }
            if (type == "pline_delete") { _pLines?.Remove(root.GetProperty("price").GetDecimal()); return; }
            if (_image == null) return;
            if (type == "clear") File.Delete(CalibrationPath(_image));
            else if (type == "calib")
                Write(CalibrationPath(_image), new Calibration(root.GetProperty("y1").GetDouble(), root.GetProperty("p1").GetDouble(),
                    root.GetProperty("y2").GetDouble(), root.GetProperty("p2").GetDouble(), Optional(root, "ax"), Optional(root, "bx"),
                    root.TryGetProperty("arrows", out var arrows) && arrows.ValueKind == JsonValueKind.Array
                        ? arrows.EnumerateArray().Select(a => new ArrowMark(a.GetProperty("x1").GetDouble(), a.GetProperty("p1").GetDouble(),
                            a.GetProperty("x2").GetDouble(), a.GetProperty("p2").GetDouble(), a.GetProperty("day").GetString() ?? "",
                            a.GetProperty("fromI").GetInt32())).ToList()
                        : null,
                    root.TryGetProperty("zonesAdd", out var za) && za.ValueKind == JsonValueKind.Array
                        ? za.EnumerateArray().Select(z => new ZoneMark(z.GetProperty("p").GetDouble(), z.GetProperty("red").GetBoolean())).ToList() : null,
                    root.TryGetProperty("zonesDel", out var zd) && zd.ValueKind == JsonValueKind.Array
                        ? zd.EnumerateArray().Select(z => z.GetDouble()).ToList() : null));
        }
        catch (Exception ex) { Text = $"{_symbol} — no se guardó la calibración: {ex.Message}"; }
    }

    // {type:"zones", symbol, day, events:[...]}: what the page worked out for each arrow of that session -> the zone journal (live window only;
    // the Simulator's replay never writes to it). The chart as it is then is kept as an image when an arrow is new and when its signal fires.
    private void JournalZones(JsonElement root)
    {
        if (_replay != null) return;
        var day = root.GetProperty("day").GetString() ?? "";
        var evaluations = root.GetProperty("events").EnumerateArray().Select(e => new ZoneJournal.Evaluation(
            e.GetProperty("key").GetString() ?? "", day, e.GetProperty("p1").GetDouble(), e.GetProperty("p2").GetDouble(), e.GetProperty("fromI").GetInt32(),
            e.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null,
            Optional(e, "proximal"), Optional(e, "distal"),
            e.TryGetProperty("error", out var er) && er.ValueKind == JsonValueKind.String ? er.GetString() : null,
            e.GetProperty("touchedI").GetInt32(), e.GetProperty("signalI").GetInt32(), e.GetProperty("through").GetBoolean())).ToList();
        var (fresh, fired) = ZoneJournal.Upsert(_symbol, day, evaluations);
        foreach (var row in fresh) _ = KeepZoneImageAsync(row, "drawn");
        foreach (var row in fired) _ = KeepZoneImageAsync(row, "fired");
        foreach (var row in fired.Where(IsHappeningNow)) ZoneFired?.Invoke(row);
    }

    // The rebound signal of an arrow has just happened (once per arrow: the journal remembers it).
    internal event Action<ZoneJournal.Row>? ZoneFired;

    // Today's, during the session, its candle closed within the last 20 minutes: a window opened later in the day does not announce old signals.
    private static bool IsHappeningNow(ZoneJournal.Row row)
    {
        var now = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Eastern);
        if (!TimeSpan.TryParse(row.FiredBar, CultureInfo.InvariantCulture, out var bar)) return false;
        if (row.Day != now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) return false;
        var since = now.TimeOfDay - bar.Add(TimeSpan.FromMinutes(15));
        return since >= TimeSpan.FromMinutes(-1) && since <= TimeSpan.FromMinutes(20);
    }

    private async Task KeepZoneImageAsync(ZoneJournal.Row row, string kind)
    {
        try
        {
            await Task.Delay(400); // the page has drawn the new state by now
            var png = await CaptureChartPngAsync();
            if (png == null) return;
            var path = ZoneJournal.ImagePath(row.Symbol + "|" + row.Key, kind);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, png);
            ZoneJournal.SetImage(row.Symbol, row.Day, row.Key, kind, path);
        }
        catch { /* the journal row stays without its image */ }
    }

    private async Task RefreshAsync()
    {
        if (!_ready || _busy || IsDisposed) return;
        _busy = true;
        try
        {
            await PushDrawnIfChangedAsync();
            await ShowNewestImageAsync();
            await ShowCandlesAsync();
        }
        catch { /* display only: tried again in a second */ }
        finally { _busy = false; }
    }

    private async Task ShowNewestImageAsync()
    {
        var newest = Directory.Exists(_folder)
            ? new DirectoryInfo(_folder).GetFiles()
                .Where(f => f.Extension.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp")
                .OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()
            : null;
        if (newest == null)
        {
            if (_image != null || Text.EndsWith("ToS Imagen", StringComparison.Ordinal))
            {
                _image = null;
                await RunAsync($"setImage(null, null, {JsonSerializer.Serialize($"Copia una imagen del ToS en {_folder}")});");
                Text = $"{_symbol} — ToS Imagen (sin imagen)";
            }
            return;
        }
        if (newest.FullName == _image && newest.LastWriteTimeUtc == _imageWritten) return;
        if (DateTime.UtcNow - newest.LastWriteTimeUtc < TimeSpan.FromSeconds(1)) return; // still being written: once it has settled
        var replaced = _image != null; // a new or overwritten image while the window is open

        byte[] bytes;
        try { bytes = await File.ReadAllBytesAsync(newest.FullName); }
        catch (IOException) { return; } // still being copied
        var mime = newest.Extension.ToLowerInvariant() switch { ".png" => "image/png", ".bmp" => "image/bmp", _ => "image/jpeg" };
        // a calibration older than the image belongs to the screenshot it replaced (prices and the 9:30 band have moved): dropped
        var calibrationPath = CalibrationPath(newest.FullName);
        if (File.Exists(calibrationPath) && File.GetLastWriteTimeUtc(calibrationPath) < newest.LastWriteTimeUtc)
            try { File.Delete(calibrationPath); } catch { /* read as none below anyway */ }
        var calibration = File.Exists(calibrationPath) && File.GetLastWriteTimeUtc(calibrationPath) >= newest.LastWriteTimeUtc
            ? Read<Calibration>(calibrationPath) : null;
        _image = newest.FullName;
        _imageWritten = newest.LastWriteTimeUtc;
        Text = $"{_symbol} — {newest.Name} ({newest.LastWriteTime:MM-dd HH:mm})";
        await RunAsync($"setImage({JsonSerializer.Serialize($"data:{mime};base64,{Convert.ToBase64String(bytes)}")}, " +
                       $"{(calibration == null ? "null" : JsonSerializer.Serialize(new { y1 = calibration.Y1, p1 = calibration.P1, y2 = calibration.Y2, p2 = calibration.P2, ax = calibration.Ax, bx = calibration.Bx,
                           arrows = calibration.Arrows?.Select(a => new { x1 = a.X1, p1 = a.P1, x2 = a.X2, p2 = a.P2, day = a.Day, fromI = a.FromI }),
                           zonesAdd = calibration.ZonesAdd?.Select(z => new { p = z.P, red = z.Red }), zonesDel = calibration.ZonesDel }))}, null, true);");
        if (replaced && calibration == null) AskForCalibration();
    }

    // Today's 15m RTH candles out of the 1-minute ones; before today has any, those of the last session (said so on screen).
    private async Task ShowCandlesAsync()
    {
        var replay = _replay?.Invoke();
        var today = replay?.Day ?? DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Eastern));
        var day = today;
        var candles = Candles(today);
        // SPX has no overnight: no premarket, and before 9:30 nothing at all (not yesterday's session)
        var spx = _symbol.TrimStart('$').Equals("SPX", StringComparison.OrdinalIgnoreCase);
        var premarket = replay == null && !spx ? Premarket(today) : new List<Bar>(); // the Simulator shows the session only
        if (candles.Count == 0 && premarket.Count == 0 && replay == null && !spx) // the Simulator shows only its own day
        {
            // the nearest session back, looked for each time: a remembered one went stale once a newer session had passed (12/10 showed 12/08)
            for (var back = 1; back <= 5 && candles.Count == 0; back++)
            {
                day = today.AddDays(-back);
                candles = Candles(day);
            }
        }
        try { _spacing = await _barSpacing() ?? _spacing; }
        catch { /* the chart is going away: keep the last width */ }
        var json = JsonSerializer.Serialize(new
        {
            spacing = _spacing,
            symbol = _symbol,
            day = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            today = day == today,
            replay = replay != null,
            candles,
            premarket,
            marks = TradeMarks(day),
            strikes = await StrikeLines(day),
            source = _csvMinutes == null ? null : _useCsv ? "csv" : "websocket" // null: no choice (live)
        });
        if (json == _lastCandles) return;
        _lastCandles = json;
        await RunAsync($"setCandles({json});");
    }

    private sealed record Bar(int i, decimal o, decimal h, decimal l, decimal c); // i: 0 = 9:30 ... 25 = 15:45

    private List<Bar> Candles(DateOnly day)
    {
        var open = TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(new TimeOnly(9, 30)), Eastern);
        var close = open.AddMinutes(390);
        return (_useCsv ? _csvMinutes! : _minutes)(open, close)
            .Where(m => m.Time >= open && m.Time < close && m.Close > 0)
            .OrderBy(m => m.Time)
            .GroupBy(m => (int)(m.Time - open).TotalMinutes / 15)
            .Select(g => new Bar(g.Key, g.First().Open, g.Max(m => m.High), g.Min(m => m.Low), g.Last().Close))
            .ToList();
    }

    // Panel 2's trade rayitas of that day's session, by 15m candle (i: 0 = 9:30). A chart's seconds are the Eastern wall clock as if UTC.
    private object[] TradeMarks(DateOnly day)
    {
        if (_tradeMarks == null) return Array.Empty<object>();
        var result = new List<object>();
        foreach (var m in _tradeMarks())
        {
            var wall = DateTimeOffset.FromUnixTimeSeconds(m.ChartSeconds).UtcDateTime;
            var minutes = (wall.TimeOfDay - new TimeSpan(9, 30, 0)).TotalMinutes;
            if (DateOnly.FromDateTime(wall) != day || minutes < 0 || minutes >= 390) continue;
            result.Add(new { i = (int)(minutes / 15), p = m.Price, color = m.Color, close = m.IsClose, call = m.IsCall });
        }
        return result.ToArray();
    }

    // Panel 2's Stk lines (solid = the clicked strike, dashed = the others of its range) that were opened on that day's session, by 15m candle.
    private async Task<object[]> StrikeLines(DateOnly day)
    {
        if (_strikeLines == null) return Array.Empty<object>();
        var result = new List<object>();
        foreach (var l in await _strikeLines())
        {
            var wall = DateTimeOffset.FromUnixTimeSeconds(l.Time).UtcDateTime;
            var minutes = (wall.TimeOfDay - new TimeSpan(9, 30, 0)).TotalMinutes;
            if (DateOnly.FromDateTime(wall) != day) continue;
            result.Add(new { i = (int)Math.Clamp(Math.Floor(minutes / 15), 0, 25), p = l.Price, label = l.Label, dashed = l.Dashed, color = l.Color, r = l.Reinforced, result = l.Result == null ? null : new { ask = l.Result.Ask, pct = l.Result.Pct } });
        }
        return result.ToArray();
    }

    // The premarket captured today, as 15m candles; i: 0 = 4:00 ... 21 = 9:15.
    private List<Bar> Premarket(DateOnly day)
    {
        var start = TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(new TimeOnly(4, 0)), Eastern);
        var open = start.AddMinutes(330);
        return PremarketCandles.Get(_symbol, start, open)
            .OrderBy(m => m.Time)
            .GroupBy(m => (int)(m.Time - start).TotalMinutes / 15)
            .Select(g => new Bar(g.Key, g.First().Open, g.Max(m => m.High), g.Min(m => m.Low), g.Last().Close))
            .ToList();
    }

    // The image changed and waits for its calibration: this window to the front, its taskbar button flashing until it is used.
    private void AskForCalibration()
    {
        if (!TopLevel) return;
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        var info = new FlashInfo { Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<FlashInfo>(), Window = Handle, Flags = 0x2 | 0xC }; // tray, until foreground
        FlashWindowEx(ref info);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct FlashInfo { public uint Size; public IntPtr Window; public uint Flags; public uint Count; public uint Timeout; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FlashInfo info);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int cmd);

    // The main window came to the front: the open ToS Imagen windows come with it, just behind it (restored if minimized), without taking the focus.
    internal static void ComeAlongWith(Form main)
    {
        const uint NoSize = 0x1, NoMove = 0x2, NoActivate = 0x10;
        // an embedded one stands for the window that holds it
        foreach (var w in Live.Where(w => !w.IsDisposed && w.IsHandleCreated && w.Visible).Select(w => w.TopLevel ? w : w.TopLevelControl as Form).OfType<Form>().Distinct().ToList())
        {
            if (w.WindowState == FormWindowState.Minimized)
            {
                if (w is not ToSImageForm) continue; // the ETFs window stays minimized if the user left it so
                ShowWindow(w.Handle, 4); // SW_SHOWNOACTIVATE: restored, not focused
            }
            SetWindowPos(w.Handle, main.Handle, 0, 0, 0, 0, NoSize | NoMove | NoActivate);
        }
    }

    private async Task RunAsync(string script)
    {
        if (!IsDisposed && _web.CoreWebView2 != null) await _web.CoreWebView2.ExecuteScriptAsync(script);
    }

    private static T? Read<T>(string path) where T : class
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null; }
        catch { return null; }
    }

    private static void Write<T>(string path, T value) => File.WriteAllText(path, JsonSerializer.Serialize(value));
}
