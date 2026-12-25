using System.Globalization;
using System.Text;
using OptionsTrader.Application.DTOs.Options;

namespace OptionsTrader.WinForms;

// One pretend trade (memory only — never saved anywhere): the strikes between the ATM and the clicked one, plus the clicked one, that a practice or a
// demo / simulation trade carries along to be shown as a table in the markdown note. Its own entry Ask, the contracts of the settings, the live Bid
// and the Min / Max PnL% (same rule as the trades grid: Min only keeps negative values, Max only positive ones).
internal sealed class PretendTrade
{
    public required decimal Strike { get; init; }
    public required decimal EntryBid { get; init; } // the Bid of this strike at the moment of entry (the Spread column is Ask - EntryBid)
    public required decimal Ask { get; init; }
    public required int Contracts { get; init; }
    public required DateTime EntryTime { get; init; }
    public bool IsClicked { get; init; }
    public decimal? EntrySpot { get; init; } // spot of the chain at entry (dS column)
    public decimal? CurrentBid, CurrentSpot, MinPct, MaxPct; // CurrentSpot: the spot of the same reading as CurrentBid

    public void ApplyBid(decimal bid, decimal? spot = null) // without a spot the last one stays
    {
        CurrentBid = bid;
        if (spot is > 0m) CurrentSpot = spot;
        var pct = Ask > 0m ? Math.Round((bid - Ask) / Ask * 100m, 1) : 0m;
        if (pct < 0m && (MinPct == null || pct < MinPct)) MinPct = pct;
        if (pct > 0m && (MaxPct == null || pct > MaxPct)) MaxPct = pct;
    }
}

internal static class PretendTrades
{
    // Every same-side strike strictly between the ATM (the strike on the ITM side of the spot, excluded) and the clicked one, plus the clicked one;
    // each with its own Ask of this moment and its contracts. Highest strike first.
    public static List<PretendTrade> AtOpen(IReadOnlyCollection<OptionQuoteDto> all, decimal spot, string type, decimal clicked, decimal clickedAsk,
        decimal clickedBid, int clickedContracts, DateTime entryTime, Func<decimal, int> contractsFor)
    {
        var list = new List<PretendTrade>();
        // The spot of the chain itself (the same source as the later readings), the given one only if the chain has none
        decimal? entrySpot = all.FirstOrDefault(q => q.SpotPrice > 0m)?.SpotPrice ?? spot;
        try
        {
            var side = type == "CALL" ? OptionsTrader.Domain.Enums.OptionType.Call : OptionsTrader.Domain.Enums.OptionType.Put;
            var quotes = all.Where(q => q.OptionType == side).GroupBy(q => q.StrikePrice).Select(g => g.First()).OrderBy(q => q.StrikePrice).ToList();
            if (quotes.Count > 0)
            {
                var atm = Form1.AtmStrike(quotes.Select(q => q.StrikePrice), spot, isCall: type == "CALL");
                var lo = Math.Min(atm, clicked); var hi = Math.Max(atm, clicked);
                foreach (var q in quotes.Where(q => q.StrikePrice > lo && q.StrikePrice < hi))
                    list.Add(new PretendTrade { Strike = q.StrikePrice, EntryBid = q.Bid, Ask = q.Ask, Contracts = contractsFor(q.Ask), EntryTime = entryTime, EntrySpot = entrySpot });
            }
        }
        catch { /* only the clicked one then */ }
        list.Add(new PretendTrade { Strike = clicked, EntryBid = clickedBid, Ask = clickedAsk, Contracts = clickedContracts, EntryTime = entryTime, IsClicked = true, EntrySpot = entrySpot });
        return list.OrderByDescending(x => x.Strike).ToList();
    }

    // The live Bid of each pretend trade from a chain, and its Min / Max.
    public static void UpdateBids(IEnumerable<PretendTrade> trades, IEnumerable<OptionQuoteDto> all, string type)
    {
        var side = type == "CALL" ? OptionsTrader.Domain.Enums.OptionType.Call : OptionsTrader.Domain.Enums.OptionType.Put;
        var bySide = all.Where(q => q.OptionType == side).GroupBy(q => q.StrikePrice).ToDictionary(g => g.Key, g => g.First());
        foreach (var t in trades)
            if (bySide.TryGetValue(t.Strike, out var q)) t.ApplyBid(q.Bid, q.SpotPrice);
    }

    // The selected strike in both tables of a note: bold, in the color of its type (Call green, Put red).
    public static string ClickedStrike(decimal strike, string type) =>
        $"<b><span style=\"color:{(type == "CALL" ? "limegreen" : "red")}\">{strike.ToString("0.##", CultureInfo.InvariantCulture)}</span></b>";

    // The pretend trades as a Markdown table, highest strike on top. PnL $ = (Bid - Ask) x contracts x 100 - commission; the clicked strike is in bold. Empty when there is nothing to show.
    // sideImagePath: a picture to the RIGHT of the table (the 1-minute chart of a close). Markdown cannot nest a table beside an image, so then
    // the whole block is written as HTML (same cells, same colors).
    public static string Table(string type, IReadOnlyCollection<PretendTrade> trades, string? sideImagePath = null)
    {
        if (trades.Count == 0) return sideImagePath == null ? string.Empty : $"\n\n![]({new Uri(sideImagePath).AbsoluteUri})";
        var inv = CultureInfo.InvariantCulture;
        string Pct(decimal? v) => v is { } x ? (x > 0m ? "+" : string.Empty) + x.ToString("0.0", inv) + "%" : string.Empty;
        // Colors as inline HTML (Markdown has none; Obsidian renders it). An empty value stays empty, a "—" is never painted.
        const string Green = "limegreen", Red = "red";
        string Paint(string text, string color) => text.Length == 0 ? text : $"<span style=\"color:{color}\">{text}</span>";
        string Signed(string text, decimal value) => Paint(text, value >= 0m ? Green : Red);
        var typeCell = Paint(type, type == "CALL" ? Green : Red);
        var rows = new List<string[]>();
        foreach (var t in trades.OrderByDescending(x => x.Strike))
        {
            var strike = t.IsClicked ? ClickedStrike(t.Strike, type) : t.Strike.ToString("0.##", inv);
            var entryBid = t.EntryBid > 0m ? t.EntryBid.ToString("0.00", inv) : "—";
            var spread = t.EntryBid > 0m ? (t.Ask - t.EntryBid).ToString("0.00", inv) : "—";
            var commission = Math.Round(Form1.BrokerCommissionPerContract * t.Contracts, 2);
            var commissionText = commission.ToString("0.00", inv);
            var head = new[] { t.EntryTime.ToString("HH:mm:ss", inv), typeCell, strike, entryBid, t.Ask.ToString("0.00", inv), spread };
            var min = Paint(Pct(t.MinPct), Red);
            var max = Paint(Pct(t.MaxPct), Green);
            if (t.CurrentBid is not { } bid || t.Ask <= 0m)
            {
                rows.Add(head.Concat(new[] { "—", "—", t.Contracts.ToString(inv), commissionText, "—", "—", "—", min, max }).ToArray());
                continue;
            }
            // dS: spot movement in favor of the option since the entry (Call: up is positive; Put: down is positive)
            var ds = t.EntrySpot is { } from && t.CurrentSpot is { } to ? (type == "CALL" ? to - from : from - to).ToString("+0.00;-0.00;0.00", inv) : "—";
            // PnL $ and PnL % are NET of the broker commission; PnL % (Bruto), Min and Max are before it
            var pnl = (bid - t.Ask) * t.Contracts * 100m - commission;
            var pct = Math.Round((bid - t.Ask) / t.Ask * 100m, 1);
            var paid = t.Ask * t.Contracts * 100m;
            var netPct = paid > 0m ? Math.Round(pnl / paid * 100m, 1) : 0m;
            rows.Add(head.Concat(new[]
            {
                bid.ToString("0.00", inv), ds, t.Contracts.ToString(inv), commissionText, Signed(pnl.ToString("+0.00;-0.00;0.00", inv), pnl),
                Signed(Pct(pct), pct), $"<b>{Signed(Pct(netPct), netPct)}</b>", min, max
            }).ToArray());
        }

        var columns = new[] { "Hora", "Tipo", "Strike", "Bid", "Ask", "Spread", "C_Bid", "dS", "Contratos", "Commission", "PnL $", "PnL % (Bruto)", "PnL %", "Min %", "Max %" };
        var sb = new StringBuilder("\n\n**Trades simulados (strikes entre el ATM y el seleccionado, incluido)**\n\n");
        if (sideImagePath == null)
        {
            sb.Append("| ").Append(string.Join(" | ", columns)).Append(" |\n|").Append(string.Concat(columns.Select(_ => "---|"))).Append('\n');
            foreach (var row in rows) sb.Append("| ").Append(string.Join(" | ", row)).Append(" |\n");
        }
        else
        {
            // one HTML block, no blank lines inside it
            sb.Append("<table><tr><td valign=\"top\"><table><tr>").Append(string.Concat(columns.Select(c => $"<th>{c}</th>"))).Append("</tr>");
            foreach (var row in rows) sb.Append("<tr>").Append(string.Concat(row.Select(c => $"<td>{c}</td>"))).Append("</tr>");
            sb.Append("</table></td><td valign=\"top\"><img src=\"").Append(new Uri(sideImagePath).AbsoluteUri).Append("\"></td></tr></table>\n");
        }
        return sb.ToString();
    }
}
