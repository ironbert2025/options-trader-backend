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

    private const string TestSymbol = "IWM";
    private const string TestLogPath = @"C:\OptionsTraderPush\ws_options_test.log";
    private const int TestStrikes = 3; // the 3 strikes nearest the price, Call and Put of each = 6 contracts

    // Part 1 of the options chain in this window: only proves that the streamer delivers option quotes (they go to a log, nowhere else).
    private readonly Button _testButton = new() { Text = $"Probar opciones {TestSymbol}", AutoSize = true };
    private readonly Label _testStatus = new() { AutoSize = true, Margin = new Padding(10, 8, 0, 0) };
    private readonly System.Windows.Forms.Timer _testTimer = new() { Interval = 1000 };
    private readonly object _testLogLock = new();
    private readonly Func<Task<IEnumerable<OptionQuoteDto>>> _testChain;
    private readonly SchwabStreamerClient? _streamer; // only the hub instance owns the Schwab connection; null in the others
    private List<string> _testContracts = new();
    private int _testMessages;
    private string _testLast = string.Empty;

    public FourEtfChartsForm(SchwabStreamerClient historyClient, ICandleFeed liveFeed, Func<Task<IEnumerable<OptionQuoteDto>>> testChain)
    {
        _testChain = testChain;
        _streamer = liveFeed as SchwabStreamerClient;
        Text          = "15m Charts — SPX / SPY / QQQ / IWM / DIA";
        Width         = 1300; // the same room per chart as when there were four
        Height        = 400;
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

        for (int i = 0; i < Symbols.Length; i++)
        {
            var panel = new ChartPanel(Symbols[i], historyClient, liveFeed, ChartPanelMode.Fifteen_RTH, quiet: true)
            {
                Dock   = DockStyle.Fill,
                Margin = new Padding(6)
            };
            layout.Controls.Add(panel, i, 0);
        }

        var testBar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 36, Padding = new Padding(10, 2, 0, 0), WrapContents = false };
        testBar.Controls.Add(_testButton);
        testBar.Controls.Add(_testStatus);
        _testButton.Enabled = _streamer != null;
        if (_streamer == null) _testStatus.Text = "La prueba solo corre en la instancia que tiene la conexión con Schwab (hub).";
        _testButton.Click += async (s, e) => await ToggleOptionsTestAsync();
        _testTimer.Tick += (s, e) => _testStatus.Text = $"{_testContracts.Count} contratos · {_testMessages} mensajes · {_testLast}";
        FormClosed += async (s, e) => { _testTimer.Dispose(); await StopOptionsTestAsync(); };

        Controls.Add(layout);
        Controls.Add(testBar);
    }

    private async Task ToggleOptionsTestAsync()
    {
        _testButton.Enabled = false;
        try
        {
            if (_testContracts.Count > 0)
            {
                await StopOptionsTestAsync();
                _testTimer.Stop();
                _testButton.Text = $"Probar opciones {TestSymbol}";
                _testStatus.Text = $"Detenida · {_testMessages} mensajes · {TestLogPath}";
                return;
            }

            _testStatus.Text = "Pidiendo la cadena…";
            var chain = (await _testChain()).ToList();
            if (chain.Count == 0) { _testStatus.Text = $"La cadena de {TestSymbol} llegó vacía."; return; }
            var expiration = chain.Min(q => q.ExpirationDate);
            var nearest = chain.Where(q => q.ExpirationDate == expiration).ToList();
            var spot = nearest[0].SpotPrice;
            var strikes = nearest.Select(q => q.StrikePrice).Distinct().OrderBy(k => Math.Abs(k - spot)).Take(TestStrikes).ToHashSet();
            // Schwab's option symbol: root padded to 6, expiration yyMMdd, C / P, strike x 1000 in 8 digits
            var contracts = nearest.Where(q => strikes.Contains(q.StrikePrice))
                .Select(q => $"{TestSymbol,-6}{q.ExpirationDate:yyMMdd}{(q.OptionType.ToString().StartsWith('C') ? 'C' : 'P')}{(long)(q.StrikePrice * 1000):00000000}")
                .Distinct().OrderBy(c => c).ToList();

            _testMessages = 0;
            _testLast = "esperando datos…";
            WriteTestLog($"INICIO {TestSymbol} spot {spot} · {string.Join(",", contracts)}");
            _streamer!.OnOptionsMessage += OnOptionsMessage;
            try { await _streamer.SubscribeLevelOneOptions(contracts); }
            catch { _streamer.OnOptionsMessage -= OnOptionsMessage; throw; }
            _testContracts = contracts;
            _testButton.Text = "Detener prueba";
            _testTimer.Start();
        }
        catch (Exception ex)
        {
            _testStatus.Text = $"Error: {ex.Message}";
            WriteTestLog($"ERROR {ex.Message}");
        }
        finally { if (!IsDisposed) _testButton.Enabled = true; }
    }

    private async Task StopOptionsTestAsync()
    {
        if (_streamer == null || _testContracts.Count == 0) return;
        var contracts = _testContracts;
        _testContracts = new List<string>();
        try { await _streamer.UnsubscribeLevelOneOptions(contracts); }
        catch (Exception ex) { WriteTestLog($"ERROR al quitar la suscripción: {ex.Message}"); }
        _streamer.OnOptionsMessage -= OnOptionsMessage;
        WriteTestLog($"FIN · {_testMessages} mensajes");
    }

    // Raised on the streamer's receive thread: only the log and two fields, the label is refreshed by the timer.
    private void OnOptionsMessage(string message)
    {
        if (message.StartsWith("DATO ")) _testMessages++;
        _testLast = $"último {DateTime.Now:HH:mm:ss}";
        WriteTestLog(message);
    }

    private void WriteTestLog(string line)
    {
        try
        {
            lock (_testLogLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(TestLogPath)!);
                File.AppendAllText(TestLogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {line}{Environment.NewLine}");
            }
        }
        catch { /* the test must never disturb the streamer */ }
    }
}
