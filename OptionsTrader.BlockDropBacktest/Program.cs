using System.Globalization;
using System.Text;
using OptionsTrader.Application.BlockDrop;

// Block-drop backtest: replays every stored day through the same BlockDropDetector the live feed will use.
//   dotnet run --project OptionsTrader.BlockDropBacktest [-- --data <TicksLevelOne> --out <folder> --validation 20]
// Writes signals_*.csv (one row per signal with what happened next) and sweep.csv (every parameter combination, train vs validation).

string Arg(string name, string fallback) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback; }
var dataRoot = Arg("--data", @"C:\OptionsData\MarketData\TicksLevelOne");
var outDir = Arg("--out", @"C:\OptionsData\BlockDrop");
var validationDays = int.Parse(Arg("--validation", "20"));
Directory.CreateDirectory(outDir);
string[] symbols = { "SPY", "QQQ", "DIA", "IWM" };
int[] sizes = { 1, 5, 15 };
var inv = CultureInfo.InvariantCulture;

// ---- load: per day, per symbol, per candle size ----
var dates = symbols
    .Select(s => Directory.GetFiles(Path.Combine(dataRoot, s), $"{s}_L1Ticks_*.csv").Select(f => Path.GetFileNameWithoutExtension(f)[^8..]).ToHashSet())
    .Aggregate((a, b) => { a.IntersectWith(b); return a; })
    .OrderBy(d => d).ToList();
var days = new List<Day>();
foreach (var d in dates)
{
    var date = DateTime.ParseExact(d, "yyyyMMdd", inv);
    var perSymbol = new Dictionary<string, Dictionary<int, List<Candle>>>();
    foreach (var s in symbols)
    {
        var ticks = ReadTicks(Path.Combine(dataRoot, s, $"{s}_L1Ticks_{d}.csv")).ToList();
        perSymbol[s] = sizes.ToDictionary(m => m, m => TickCandleBuilder.Build(ticks, date, m));
    }
    // a day needs (almost) every 5-minute slot for every symbol
    if (symbols.Any(s => perSymbol[s][5].Count < 70)) { Console.WriteLine($"{d}: incompleto, se descarta"); continue; }
    days.Add(new Day(date, perSymbol));
}
Console.WriteLine($"{days.Count} días usables ({days[0].Date:yyyy-MM-dd} .. {days[^1].Date:yyyy-MM-dd}); validación = los últimos {validationDays}");
var cutoff = days[^Math.Min(validationDays, days.Count - 1)].Date; // days from here on are the validation set

// ---- baseline: any 5-minute close between 10:00 and 14:30, on any day ----
var baseline = new List<Outcome>();
foreach (var day in days)
    foreach (var c in day.C["SPY"][5])
    {
        var end = c.Start.AddMinutes(5);
        if (end.TimeOfDay < new TimeSpan(10, 0, 0) || end.TimeOfDay > new TimeSpan(14, 30, 0)) continue;
        baseline.Add(Measure(day, end));
    }
Console.WriteLine($"línea base: {baseline.Count} velas  ret+30 {Pct(baseline.Average(o => o.Ret30))}  ret al cierre {Pct(baseline.Average(o => o.RetClose))}  % que cae a +30: {baseline.Count(o => o.Ret30 < 0) * 100.0 / baseline.Count:F0}%");

// ---- the default configurations: signal files ----
foreach (var (minutes, window, minWin) in new[] { (5, 12, 6), (15, 6, 4) })
{
    var s = new BlockDropSettings { CandleMinutes = minutes, CohesionWindow = window, MinWindow = minWin };
    var signals = Run(s);
    WriteSignals(Path.Combine(outDir, $"signals_{minutes}m.csv"), signals);
    Console.WriteLine($"\n== {minutes} min (W={window}) ==");
    Summarize(signals);
}

// ---- parameter sweep ----
var rows = new List<string[]>();
var header = new[] { "velaMin", "W", "umbralCohesion", "NatrasMax", "K", "señalesTrain", "diasConSeñalTrain", "aciertos30Train%", "ret30Train%", "retCierreTrain%", "señalesVal", "aciertos30Val%", "ret30Val%", "retCierreVal%" };
foreach (var (minutes, ws) in new[] { (5, new[] { 6, 12, 18 }), (15, new[] { 4, 6, 8 }) })
    foreach (var w in ws) foreach (var thr in new[] { 0.80, 0.85, 0.90 }) foreach (var nb in new[] { 2, 3 }) foreach (var k in new[] { 2, 3 })
    {
        var s = new BlockDropSettings { CandleMinutes = minutes, CohesionWindow = w, MinWindow = Math.Min(6, w), CohesionThreshold = thr, BarsSinceHigh = nb, LookbackBars = k };
        var sig = Run(s);
        var train = sig.Where(x => x.Day.Date < cutoff).ToList(); var val = sig.Where(x => x.Day.Date >= cutoff).ToList();
        rows.Add(new[] { minutes.ToString(), w.ToString(), thr.ToString("F2", inv), nb.ToString(), k.ToString(),
            train.Count.ToString(), train.Select(x => x.Day.Date).Distinct().Count().ToString(), Hit(train), Mean(train, o => o.Ret30), Mean(train, o => o.RetClose),
            val.Count.ToString(), Hit(val), Mean(val, o => o.Ret30), Mean(val, o => o.RetClose) });
    }
File.WriteAllLines(Path.Combine(outDir, "sweep.csv"), new[] { string.Join(",", header) }.Concat(rows.Select(r => string.Join(",", r))));
Console.WriteLine($"\nbarrido: {rows.Count} combinaciones -> {Path.Combine(outDir, "sweep.csv")}");
Console.WriteLine("\nmejores en TRAIN (ret+30 más negativo, al menos 8 señales) y cómo les fue en VALIDACIÓN:");
Console.WriteLine(string.Join(" | ", header.Select(h => h.PadRight(8))));
foreach (var r in rows.Where(r => int.Parse(r[5]) >= 8).OrderBy(r => double.Parse(r[8], inv)).Take(12)) Console.WriteLine(string.Join(" | ", r.Select(c => c.PadRight(8))));

// ================= functions =================
List<Signal> Run(BlockDropSettings s)
{
    var result = new List<Signal>();
    foreach (var day in days)
    {
        var det = new BlockDropDetector(s, symbols);
        var bySymbol = symbols.ToDictionary(x => x, x => day.C[x][s.CandleMinutes].ToDictionary(c => c.Start));
        var slots = bySymbol.Values.SelectMany(d => d.Keys).Distinct().OrderBy(t => t).ToList();
        foreach (var start in slots)
        {
            var bars = new Dictionary<string, Candle>();
            foreach (var sym in symbols) if (bySymbol[sym].TryGetValue(start, out var c)) bars[sym] = c;
            var r = det.OnBars(start, bars);
            if (!r.Fired) continue;
            var end = start.AddMinutes(s.CandleMinutes);
            result.Add(new Signal(day, end, r, Measure(day, end)));
        }
    }
    return result;
}

Outcome Measure(Day day, DateTime t)
{
    double Ret(string sym, int minutes)
    {
        var m = day.C[sym][1]; var p0 = PriceAt(m, t); var p1 = PriceAt(m, t.AddMinutes(minutes));
        return p1 / p0 - 1;
    }
    double Close(string sym) { var m = day.C[sym][1]; return m[^1].Close / PriceAt(m, t) - 1; }
    double Adverse(string sym) { var m = day.C[sym][1]; var p0 = PriceAt(m, t); return m.Where(c => c.Start >= t).Select(c => c.Low / p0 - 1).DefaultIfEmpty(0).Min(); }
    double Rebound(string sym) { var m = day.C[sym][1]; var p0 = PriceAt(m, t); return m.Where(c => c.Start >= t).Select(c => c.High / p0 - 1).DefaultIfEmpty(0).Max(); }
    double Avg(Func<string, double> f) => (f("SPY") + f("QQQ")) / 2;
    return new Outcome(Avg(s => Ret(s, 15)), Avg(s => Ret(s, 30)), Avg(s => Ret(s, 60)), Avg(Close), Avg(Adverse), Avg(Rebound));
}

double PriceAt(List<Candle> minute, DateTime t) // close of the last 1-minute candle that started before t
{
    var lo = 0; var hi = minute.Count - 1; var best = -1;
    while (lo <= hi) { var mid = (lo + hi) / 2; if (minute[mid].Start < t) { best = mid; lo = mid + 1; } else hi = mid - 1; }
    return best < 0 ? minute[0].Open : minute[best].Close;
}

void WriteSignals(string path, List<Signal> signals)
{
    var sb = new StringBuilder("fecha,hora,cohesion,velasDesdeMaximo,caidaDelRango,SPY,QQQ,DIA,IWM,ret15,ret30,ret60,retCierre,caidaMaxAdicional,reboteMax,validacion\n");
    foreach (var s in signals)
        sb.AppendLine(string.Join(",", s.Day.Date.ToString("yyyy-MM-dd"), s.Time.ToString("HH:mm"), s.R.Cohesion?.ToString("F2", inv), s.R.BarsSinceHigh, s.R.DropFractionOfRange.ToString("F2", inv),
            s.R.Closes["SPY"].ToString("F2", inv), s.R.Closes["QQQ"].ToString("F2", inv), s.R.Closes["DIA"].ToString("F2", inv), s.R.Closes["IWM"].ToString("F2", inv),
            Pct(s.O.Ret15), Pct(s.O.Ret30), Pct(s.O.Ret60), Pct(s.O.RetClose), Pct(s.O.Adverse), Pct(s.O.Rebound), s.Day.Date >= cutoff ? "si" : "no"));
    File.WriteAllText(path, sb.ToString());
}

void Summarize(List<Signal> signals)
{
    var n = days.Count;
    Console.WriteLine($"señales: {signals.Count} en {signals.Select(x => x.Day.Date).Distinct().Count()} de {n} días");
    if (signals.Count == 0) return;
    Console.WriteLine($"promedio SPY/QQQ tras la señal: +15 {Mean(signals, o => o.Ret15)}%  +30 {Mean(signals, o => o.Ret30)}%  +60 {Mean(signals, o => o.Ret60)}%  cierre {Mean(signals, o => o.RetClose)}%");
    Console.WriteLine($"cae a +30 en {Hit(signals)}% de las señales (línea base {baseline.Count(o => o.Ret30 < 0) * 100.0 / baseline.Count:F0}%); caída adicional máx. prom. {Mean(signals, o => o.Adverse)}%, rebote máx. prom. {Mean(signals, o => o.Rebound)}%");
    foreach (var s in signals) Console.WriteLine($"  {s.Day.Date:yyyy-MM-dd} {s.Time:HH:mm} coh {s.R.Cohesion:F2}  ret+30 {Pct(s.O.Ret30)}%  cierre {Pct(s.O.RetClose)}%");
}

string Pct(double v) { var r = Math.Round(v * 100, 2); return r == 0 ? "0.00" : r.ToString("+0.00;-0.00", inv); }
string Mean(List<Signal> s, Func<Outcome, double> f) => s.Count == 0 ? "-" : Pct(s.Average(x => f(x.O)));
string Hit(List<Signal> s) => s.Count == 0 ? "-" : (s.Count(x => x.O.Ret30 < 0) * 100.0 / s.Count).ToString("F0", inv);

static IEnumerable<(TimeSpan, double)> ReadTicks(string path)
{
    foreach (var line in File.ReadLines(path).Skip(1))
    {
        var comma = line.IndexOf(',');
        if (comma < 8) continue;
        var t = line.AsSpan(0, comma);
        if (!int.TryParse(t[..2], out var h) || !int.TryParse(t[3..5], out var m) || !double.TryParse(t[6..], NumberStyles.Float, CultureInfo.InvariantCulture, out var s)) continue;
        if (!double.TryParse(line.AsSpan(comma + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var price)) continue;
        yield return (new TimeSpan(0, h, m, 0) + TimeSpan.FromSeconds(s), price);
    }
}

sealed record Day(DateTime Date, Dictionary<string, Dictionary<int, List<Candle>>> C);
sealed record Outcome(double Ret15, double Ret30, double Ret60, double RetClose, double Adverse, double Rebound);
sealed record Signal(Day Day, DateTime Time, BlockDropResult R, Outcome O);
