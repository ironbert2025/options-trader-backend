using System.Globalization;

namespace OptionsTrader.WinForms;

// "Balance" tab: an account-balance summary of the closed trades, one page for Demo and one for Real. Built entirely in code (no designer),
// like HistoryTabPanel. Everything is read from TradeHistoryStore (trades) and BalanceEventsStore (the hand-set balances) — it never writes
// to BalanceStore nor changes how the balance moves; see BalanceLedger for the rules.
internal sealed class BalanceTabPanel : Panel
{
    public BalanceTabPanel()
    {
        Dock = DockStyle.Fill;
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var demo = new TabPage("Demo") { Padding = new Padding(6) };
        demo.Controls.Add(new BalanceModePanel(isDemo: true));
        var real = new TabPage("Real") { Padding = new Padding(6) };
        real.Controls.Add(new BalanceModePanel(isDemo: false));
        tabs.TabPages.Add(demo);
        tabs.TabPages.Add(real);
        Controls.Add(tabs);
    }
}

internal sealed class BalanceModePanel : Panel
{
    private readonly bool _isDemo;
    private readonly ComboBox _cmbYear = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 70 };
    private readonly ComboBox _cmbMonth = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 70 };
    private readonly TextBox _txtAmount = new() { Width = 90 };
    private readonly DateTimePicker _dtpDate = new() { Format = DateTimePickerFormat.Short, Width = 100 };
    private readonly Label _lblInfo = new() { Dock = DockStyle.Top, Height = 20, ForeColor = Color.DimGray, TextAlign = ContentAlignment.MiddleLeft };
    private readonly DataGridView _grid = new();
    private List<BalanceRow> _all = new();
    private bool _filling;

    public BalanceModePanel(bool isDemo)
    {
        _isDemo = isDemo;
        Dock = DockStyle.Fill;

        // Row 1: Year / Month / Refresh. Row 2: Add balance (amount + date + button).
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 66, WrapContents = true, Padding = new Padding(0, 4, 0, 0) };
        bar.Controls.Add(new Label { Text = "Year", AutoSize = true, Margin = new Padding(3, 6, 2, 3) });
        bar.Controls.Add(_cmbYear);
        bar.Controls.Add(new Label { Text = "Month", AutoSize = true, Margin = new Padding(12, 6, 2, 3) });
        bar.Controls.Add(_cmbMonth);
        var btnRefresh = new Button { Text = "Refresh", Size = new Size(70, 24), Margin = new Padding(12, 3, 3, 3) };
        bar.Controls.Add(btnRefresh);
        bar.SetFlowBreak(btnRefresh, true);
        bar.Controls.Add(new Label { Text = "Add balance", AutoSize = true, Margin = new Padding(3, 8, 2, 3) });
        bar.Controls.Add(_txtAmount);
        bar.Controls.Add(_dtpDate);
        var btnAdd = new Button { Text = "Add balance", Size = new Size(90, 24), Margin = new Padding(6, 3, 3, 3) };
        bar.Controls.Add(btnAdd);

        _cmbMonth.Items.Add("All");
        for (var m = 1; m <= 12; m++) _cmbMonth.Items.Add(CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(m));
        _cmbMonth.SelectedIndex = 0;

        _grid.Dock = DockStyle.Fill;
        _grid.ReadOnly = true;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.AllowUserToResizeRows = false;
        _grid.RowHeadersVisible = false;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.BackgroundColor = SystemColors.Window;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _grid.Columns.Add("colDate", "Date");
        _grid.Columns.Add("colDesc", "Description");
        _grid.Columns.Add("colInitial", "Balance Inicial");
        _grid.Columns.Add("colPnl", "PnL");
        _grid.Columns.Add("colPnlPct", "PnL_%");
        _grid.Columns.Add("colFinal", "Balance Final");
        _grid.Columns["colDate"]!.FillWeight = 14;
        _grid.Columns["colDesc"]!.FillWeight = 26;
        foreach (var name in new[] { "colInitial", "colPnl", "colPnlPct", "colFinal" })
        {
            _grid.Columns[name]!.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
            _grid.Columns[name]!.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleRight;
            _grid.Columns[name]!.FillWeight = 15;
        }

        Controls.Add(_grid);
        Controls.Add(_lblInfo);
        Controls.Add(bar);

        btnRefresh.Click += (s, e) => Reload();
        btnAdd.Click += (s, e) => AddBalanceLine();
        _cmbYear.SelectedIndexChanged += (s, e) => { if (!_filling) Render(); };
        _cmbMonth.SelectedIndexChanged += (s, e) => { if (!_filling) Render(); };
        VisibleChanged += (s, e) => { if (Visible) Reload(); };
        StartWatching();
    }

    // Live update across app instances (one process per ticker, all writing the same two files): a change to the trade history or to the
    // balance lines reloads the grid, after a short pause to gather the burst of writes of one save — and only while this page is on
    // screen (when it is not, VisibleChanged reloads it the next time it is shown).
    private FileSystemWatcher? _watcher;
    private System.Windows.Forms.Timer? _reloadTimer;

    private void StartWatching()
    {
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OptionsTrader");
            Directory.CreateDirectory(folder);
            _reloadTimer = new System.Windows.Forms.Timer { Interval = 600 };
            _reloadTimer.Tick += (s, e) =>
            {
                _reloadTimer!.Stop();
                if (Visible && IsHandleCreated && !IsDisposed) Reload();
            };
            _watcher = new FileSystemWatcher(folder, "*.json") { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName };
            FileSystemEventHandler onChange = (s, e) =>
            {
                if (!string.Equals(e.Name, "trade_history.json", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(e.Name, "balance_events.json", StringComparison.OrdinalIgnoreCase)) return;
                if (IsDisposed || !IsHandleCreated) return;
                try { BeginInvoke(() => { _reloadTimer?.Stop(); _reloadTimer?.Start(); }); } catch { /* closing */ }
            };
            _watcher.Changed += onChange;
            _watcher.Created += onChange;
            _watcher.Renamed += (s, e) => onChange(s, e);
            _watcher.EnableRaisingEvents = true;
        }
        catch
        {
            // No live refresh if the watcher cannot start — Refresh and showing the page still reload it.
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _watcher?.Dispose();
            _reloadTimer?.Dispose();
        }
        base.Dispose(disposing);
    }

    // The amount + date of "Add balance": a back-dated line (e.g. the starting balance on the first day of the data) or one for today.
    private void AddBalanceLine()
    {
        var text = _txtAmount.Text.Trim();
        if (!decimal.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out var amount) &&
            !decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out amount))
        {
            MessageBox.Show(this, "Type the balance amount first.", "Balance", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var date = _dtpDate.Value.Date;
        var time = date == DateTime.Today ? DateTime.Now : date; // today: right now; a past day: its start, before that day's trades
        BalanceEventsStore.Add(_isDemo ? "Demo" : "Real", time, amount);
        _txtAmount.Clear();
        Reload();
    }

    private void Reload()
    {
        var history = TradeHistoryStore.Load();
        var events = BalanceEventsStore.Load();
        _all = BalanceLedger.Build(_isDemo, history, events);

        var years = _all.Select(r => r.Date.Year).Append(DateTime.Today.Year).Distinct().OrderByDescending(y => y).ToList();
        _filling = true;
        try
        {
            var keep = _cmbYear.SelectedItem as int?;
            _cmbYear.Items.Clear();
            foreach (var y in years) _cmbYear.Items.Add(y);
            _cmbYear.SelectedItem = keep != null && years.Contains(keep.Value) ? keep.Value : years[0];
        }
        finally { _filling = false; }
        Render();
    }

    private void Render()
    {
        _grid.Rows.Clear();
        if (_cmbYear.SelectedItem is not int year) return;
        int? month = _cmbMonth.SelectedIndex > 0 ? _cmbMonth.SelectedIndex : null;

        if (_all.Count == 0)
        {
            _lblInfo.Text = "Add your starting balance (amount + date) to begin. Nothing is counted before the first balance line.";
            return;
        }
        var rows = BalanceLedger.WithTotals(_all, year, month);
        _lblInfo.Text = rows.Count == 0 ? "No rows for that period." : $"{(_isDemo ? "Demo" : "Real")} — net PnL (commission {Form1.BrokerCommissionPerContract:0.00} per contract included).";

        foreach (var r in rows)
        {
            var idx = _grid.Rows.Add(r.DateText, r.Description,
                r.Initial?.ToString("N2") ?? string.Empty,
                r.Pnl == null || r.Kind == BalanceRowKind.Balance ? string.Empty : r.Pnl.Value.ToString("N2"),
                r.PnlPct?.ToString("F1") ?? string.Empty,
                r.Final.ToString("N2"));
            var row = _grid.Rows[idx];
            if (r.Kind == BalanceRowKind.Trade || r.Kind is BalanceRowKind.MonthTotal or BalanceRowKind.YearTotal)
            {
                var color = r.Pnl > 0 ? Color.Green : r.Pnl < 0 ? Color.Red : SystemColors.ControlText;
                row.Cells["colPnl"].Style.ForeColor = color;
                row.Cells["colPnlPct"].Style.ForeColor = color;
            }
            switch (r.Kind)
            {
                case BalanceRowKind.Balance:
                    row.DefaultCellStyle.BackColor = Color.LightYellow;
                    break;
                case BalanceRowKind.MonthTotal:
                    row.DefaultCellStyle.BackColor = Color.Gainsboro;
                    row.DefaultCellStyle.Font = new Font(_grid.Font, FontStyle.Bold);
                    break;
                case BalanceRowKind.YearTotal:
                    row.DefaultCellStyle.BackColor = Color.LightSteelBlue;
                    row.DefaultCellStyle.Font = new Font(_grid.Font, FontStyle.Bold);
                    break;
            }
        }
    }
}
