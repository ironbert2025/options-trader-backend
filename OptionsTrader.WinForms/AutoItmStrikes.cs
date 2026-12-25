namespace OptionsTrader.WinForms;

// The ITM strikes an options grid shows by itself: when none of the OTM strikes on screen has its Ask inside the ticker's range, the 1st and
// 2nd ITM strikes are looked at, and each one whose Ask does not go over High is shown (inside the range, or still below it but already above
// the 1st OTM, which an ITM strike always is). Once shown it stays while it is still the 1st or 2nd ITM, so the rows do not jump.
internal sealed class AutoItmStrikes
{
    private readonly HashSet<(string Scope, decimal Strike)> _shown = new();

    // scope: one side of one chain (symbol, expiration, Call / Put). firstTwoItm: its 1st and 2nd ITM strikes. otmAsks: of the OTM rows on screen.
    public List<decimal> Pick(string scope, IReadOnlyCollection<decimal> firstTwoItm, IReadOnlyCollection<decimal> otmAsks,
        Func<decimal, decimal?> askOf, string? lowText, string? highText)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (!decimal.TryParse(lowText, System.Globalization.NumberStyles.Number, inv, out var low)
            || !decimal.TryParse(highText, System.Globalization.NumberStyles.Number, inv, out var high))
            return new List<decimal>();
        _shown.RemoveWhere(x => x.Scope == scope && !firstTwoItm.Contains(x.Strike));
        if (otmAsks.Count > 0 && !otmAsks.Any(a => a >= low && a <= high))
            foreach (var strike in firstTwoItm)
                if (askOf(strike) is { } ask && ask > 0m && ask <= high) _shown.Add((scope, strike));
        return firstTwoItm.Where(k => _shown.Contains((scope, k))).ToList();
    }
}
