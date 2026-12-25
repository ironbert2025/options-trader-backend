namespace OptionsTrader.WinForms;

internal enum BalanceRowKind { Trade, Balance, MonthTotal, YearTotal }

// One line of the Balance tab grid. Initial is null on the very first "Balance = X added" line (there was nothing before it).
internal sealed record BalanceRow(BalanceRowKind Kind, DateTime Date, string DateText, string Description, decimal? Initial, decimal? Pnl, decimal? PnlPct, decimal Final);

// Pure logic of the Balance tab: the closed trades of a mode (net of the broker commission) and the hand-set balances, walked in time order.
//   - A "Balance = X added" line SETS the running balance to X at its moment (its PnL is 0).
//   - Trades closed after that move it: ONE ROW PER TRADE, at the moment it closed (that is when it moves the balance).
//   - Nothing is computed before the first balance line. Each row's Initial is the previous row's Final; PnL_% = PnL / Initial * 100.
//   - Premium (reinvest) is ignored: every net result counts as a result of the account. A Refuerzo's combined row is skipped (its legs count).
internal static class BalanceLedger
{
    public static List<BalanceRow> Build(bool isDemo, IEnumerable<TradeRecord> history, IEnumerable<BalanceEvent> events)
    {
        var mode = isDemo ? "Demo" : "Real";
        var items = new List<(DateTime Time, bool IsEvent, decimal Value, string Description)>();
        foreach (var e in events.Where(e => string.Equals(e.Mode, mode, StringComparison.OrdinalIgnoreCase)))
            items.Add((e.Time, true, e.Balance, $"Balance = {e.Balance:0.##} added"));
        foreach (var t in history.Where(t => t.IsDemo == isDemo && !t.IsReinforcement && t.ExitPrice != null && t.Pnl != null
                     && !(isDemo && string.Equals(t.Symbol, "$SPX", StringComparison.OrdinalIgnoreCase)))) // Demo $SPX trades never move the demo balance
            items.Add((t.EntryTime + (t.Duration ?? TimeSpan.Zero), false,
                Math.Round(t.Pnl!.Value - Form1.BrokerCommissionPerContract * t.Contracts, 2),
                $"{t.Symbol} {t.OptionType} {t.StrikePrice:0.##} x{t.Contracts}"));
        items = items.OrderBy(i => i.Time).ThenByDescending(i => i.IsEvent).ToList(); // at the same instant the balance line goes first

        var rows = new List<BalanceRow>();
        decimal? running = null;
        foreach (var item in items)
        {
            if (item.IsEvent)
            {
                var text = item.Time.TimeOfDay == TimeSpan.Zero ? item.Time.ToString("yyyy-MM-dd") : item.Time.ToString("yyyy-MM-dd HH:mm");
                rows.Add(new BalanceRow(BalanceRowKind.Balance, item.Time, text, item.Description, running, 0m, null, item.Value));
                running = item.Value;
                continue;
            }
            if (running == null) continue; // before the first balance line nothing counts
            var initial = running.Value;
            decimal? pct = initial > 0 ? Math.Round(item.Value / initial * 100m, 1) : null; // blank when the balance is 0 or negative
            running = initial + item.Value;
            rows.Add(new BalanceRow(BalanceRowKind.Trade, item.Time, item.Time.ToString("yyyy-MM-dd HH:mm:ss"), item.Description, initial, item.Value, pct, running.Value));
        }
        return rows;
    }

    // The rows of a year (and month, or all its months) with a subtotal after each month and a total of the year; with one month chosen,
    // just that month and its total. A total uses the Initial of its first row and the Final of its last one.
    public static List<BalanceRow> WithTotals(IEnumerable<BalanceRow> all, int year, int? month)
    {
        var visible = all.Where(r => r.Date.Year == year && (month == null || r.Date.Month == month)).ToList();
        var result = new List<BalanceRow>();

        BalanceRow Total(BalanceRowKind kind, string label, List<BalanceRow> rows)
        {
            var initial = rows[0].Initial ?? rows[0].Final;
            var pnl = rows.Sum(r => r.Pnl ?? 0m);
            decimal? pct = initial > 0 ? Math.Round(pnl / initial * 100m, 1) : null;
            return new BalanceRow(kind, rows[0].Date, string.Empty, label, initial, pnl, pct, rows[^1].Final);
        }

        foreach (var g in visible.GroupBy(r => r.Date.Month).OrderBy(g => g.Key))
        {
            var rows = g.ToList();
            result.AddRange(rows);
            result.Add(Total(BalanceRowKind.MonthTotal, $"Total {year}-{g.Key:00}", rows));
        }
        if (month == null && visible.Count > 0) result.Add(Total(BalanceRowKind.YearTotal, $"Total {year}", visible));
        return result;
    }
}
