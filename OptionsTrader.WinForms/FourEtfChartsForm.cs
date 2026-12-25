using OptionsTrader.Application.DTOs.Options;
using OptionsTrader.Application.Interfaces;
using OptionsTrader.Infrastructure.Schwab;

namespace OptionsTrader.WinForms;

// Single window showing the 15m RTH chart (last 2 days, Bollinger only, display only) for SPX and the 4 major index ETFs side by side, fed by the same
// shared streamer as the per-ticker Live Chart windows (MultiChartForm) — no separate connection.
public class FourEtfChartsForm : Form
{
    // Hardcoded for now per explicit request ("por ahora a mano") — SPY/QQQ already come from
    // TickerSettingsStore, but DIA/IWM don't yet. Later this should come from the tickers table
    // instead of being fixed here.
    public static readonly string[] Symbols = { "$SPX", "SPY", "QQQ", "IWM", "DIA" };

    private readonly List<ChartPanel> _charts = new();

    // The five charts side by side as one PNG (the ETFs price action note); null when the window is minimized or nothing can be captured.
    public async Task<byte[]?> CaptureChartsPngAsync()
    {
        if (IsDisposed || !Visible || WindowState == FormWindowState.Minimized) return null;
        var images = new List<Bitmap>();
        try
        {
            foreach (var chart in _charts)
                if (await chart.CaptureImageAsync() is { } image) images.Add(image);
            if (images.Count == 0) return null;
            const int gap = 4;
            using var all = new Bitmap(images.Sum(i => i.Width) + gap * (images.Count - 1), images.Max(i => i.Height));
            using (var g = Graphics.FromImage(all))
            {
                g.Clear(Color.Black);
                var x = 0;
                foreach (var image in images) { g.DrawImage(image, x, 0, image.Width, image.Height); x += image.Width + gap; }
            }
            using var stream = new MemoryStream();
            all.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
            return stream.ToArray();
        }
        catch { return null; }
        finally { foreach (var image in images) image.Dispose(); }
    }

    public FourEtfChartsForm(SchwabStreamerClient historyClient, ICandleFeed liveFeed, Func<string, Task<IEnumerable<OptionQuoteDto>>> chain)
    {
        Text          = "15m Charts — SPX / SPY / QQQ / IWM / DIA";
        Width         = Math.Min(1460, Screen.PrimaryScreen?.WorkingArea.Width ?? 1460); // room for the chain grid plus the whole trades grid
        Height        = 390;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor     = SystemColors.Control;

        var layout = new TableLayoutPanel
        {
            Dock        = DockStyle.Fill,
            ColumnCount = Symbols.Length,
            RowCount    = 1,
            Padding     = new Padding(6)
        };
        foreach (var _ in Symbols)
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / Symbols.Length));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        var charts = new Dictionary<string, ChartPanel>();
        for (int i = 0; i < Symbols.Length; i++)
        {
            var panel = new ChartPanel(Symbols[i], historyClient, liveFeed, ChartPanelMode.Fifteen_RTH, quiet: true)
            {
                Dock   = DockStyle.Fill,
                Margin = new Padding(6)
            };
            layout.Controls.Add(panel, i, 0);
            charts[Symbols[i]] = panel;
        }

        Controls.Add(layout);
        _charts.AddRange(Symbols.Select(s => charts[s]));
        // the live options chain, under the charts (only the instance that owns the Schwab connection can subscribe)
        var options = new EtfOptionsChainPanel(liveFeed as SchwabStreamerClient, chain, (symbol, spot, isClose, isCall, pairId) =>
            charts.TryGetValue(symbol, out var chart)
                ? chart.MarkEntrySpotAsync(spot, null, "#ffffff", isClose, isCall, pairId)
                : Task.CompletedTask);
        Controls.Add(options);
        // practices live only in this window: closing it by hand with one open asks first
        FormClosing += (s, e) =>
        {
            if (e.CloseReason == CloseReason.UserClosing && options.OpenTrades > 0 &&
                MessageBox.Show(this, $"Hay {options.OpenTrades} práctica(s) abierta(s). Si cierras la ventana se pierden. ¿Cerrar?",
                    "Block Mov", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                e.Cancel = true;
        };
    }
}
