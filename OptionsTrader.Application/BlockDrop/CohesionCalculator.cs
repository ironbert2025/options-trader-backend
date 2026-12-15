namespace OptionsTrader.Application.BlockDrop;

// Pure maths: Pearson correlation and the block's cohesion (mean of the pairwise correlations).
public static class CohesionCalculator
{
    // null = no data (a flat series has no standard deviation; never a division by zero).
    public static double? Pearson(ReadOnlySpan<double> x, ReadOnlySpan<double> y)
    {
        var n = Math.Min(x.Length, y.Length);
        if (n < 2) return null;
        double mx = 0, my = 0;
        for (var i = 0; i < n; i++) { mx += x[i]; my += y[i]; }
        mx /= n; my /= n;
        double sxy = 0, sxx = 0, syy = 0;
        for (var i = 0; i < n; i++)
        {
            var dx = x[i] - mx; var dy = y[i] - my;
            sxy += dx * dy; sxx += dx * dx; syy += dy * dy;
        }
        if (sxx <= 1e-18 || syy <= 1e-18) return null;
        return sxy / Math.Sqrt(sxx * syy);
    }

    // The mean of every pair over the last `window` returns of each series; null if any pair has no data.
    public static double? Cohesion(IReadOnlyList<IReadOnlyList<double>> returns, int window)
    {
        if (returns.Count < 2) return null;
        double sum = 0; var pairs = 0;
        for (var a = 0; a < returns.Count; a++)
            for (var b = a + 1; b < returns.Count; b++)
            {
                var n = Math.Min(window, Math.Min(returns[a].Count, returns[b].Count));
                var x = Tail(returns[a], n); var y = Tail(returns[b], n);
                if (Pearson(x, y) is not { } r) return null;
                sum += r; pairs++;
            }
        return sum / pairs;
    }

    private static double[] Tail(IReadOnlyList<double> list, int n)
    {
        var t = new double[n];
        for (var i = 0; i < n; i++) t[i] = list[list.Count - n + i];
        return t;
    }

    public static double LogReturn(double previousClose, double close) => Math.Log(close / previousClose);
}
