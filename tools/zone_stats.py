"""Statistics of the zone journal (C:\\OptionsData\\ZoneJournal\\zones_*.jsonl, written by ToS Imagen).

One row per arrow the user drew at a zone: drawn -> touched (price reached the proximal) -> fired (the rebound signal).
Output: a markdown table, tickers in the rows, days in the columns, the cell being the chosen metric.

  python tools/zone_stats.py --metric fired --from 2026-12-08 --to 2026-12-12
  python tools/zone_stats.py --metric summary --by weekday          # Mon..Fri accumulated over all weeks
  python tools/zone_stats.py --metric rate --by date --kind SZ

--metric: drawn | touched | fired | rate (fired/drawn) | touch-rate (touched/drawn) | summary ("2 dibujadas · 1 tocó · 1 disparó") | times (hours of the signal)
--by:     date (one column per session day) | weekday (Mon..Fri, all weeks added)
--kind:   SZ | DZ (default both)
--dirs:   journal folders, comma separated (default: the desktop's and, if reachable, the laptop's share X:)
"""
import argparse, glob, json, os, sys
from collections import defaultdict
from datetime import date

DEFAULT_DIRS = [r"C:\OptionsData\ZoneJournal", r"X:\ZoneJournal"]
WEEKDAYS = ["Mon", "Tue", "Wed", "Thu", "Fri"]


def load(dirs):
    rows, seen = [], set()
    for d in dirs:
        for path in sorted(glob.glob(os.path.join(d, "zones_*.jsonl"))):
            with open(path, encoding="utf-8") as f:
                for line in f:
                    line = line.strip()
                    if not line:
                        continue
                    try:
                        r = json.loads(line)
                    except ValueError:
                        continue
                    ident = (r["Symbol"], r["Key"])  # the same arrow seen from both machines counts once
                    if ident in seen:
                        continue
                    seen.add(ident)
                    rows.append(r)
    return rows


def cell(rows, metric):
    drawn = len(rows)
    touched = sum(1 for r in rows if r.get("Touched"))
    fired = sum(1 for r in rows if r.get("Fired"))
    if drawn == 0:
        return "–"
    if metric == "drawn":
        return str(drawn)
    if metric == "touched":
        return str(touched)
    if metric == "fired":
        return str(fired)
    if metric == "rate":
        return f"{fired}/{drawn}"
    if metric == "touch-rate":
        return f"{touched}/{drawn}"
    if metric == "times":
        t = sorted(r["FiredBar"] for r in rows if r.get("Fired") and r.get("FiredBar"))
        return ", ".join(t) if t else "0"
    return f"{drawn} dib · {touched} tocó · {fired} disp"


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--metric", default="summary")
    ap.add_argument("--by", default="date", choices=["date", "weekday"])
    ap.add_argument("--from", dest="start")
    ap.add_argument("--to", dest="end")
    ap.add_argument("--kind", choices=["SZ", "DZ"])
    ap.add_argument("--symbols")
    ap.add_argument("--dirs")
    a = ap.parse_args()

    dirs = a.dirs.split(",") if a.dirs else [d for d in DEFAULT_DIRS if os.path.isdir(d)]
    rows = load(dirs)
    if a.start:
        rows = [r for r in rows if r["Day"] >= a.start]
    if a.end:
        rows = [r for r in rows if r["Day"] <= a.end]
    if a.kind:
        rows = [r for r in rows if r.get("Kind") == a.kind]
    if a.symbols:
        keep = {s.strip().upper() for s in a.symbols.split(",")}
        rows = [r for r in rows if r["Symbol"].lstrip("$").upper() in keep]
    if not rows:
        print("No hay flechas en el diario para ese filtro.")
        return

    if a.by == "weekday":
        columns = WEEKDAYS
        colof = lambda r: WEEKDAYS[r["Weekday"] - 1] if 1 <= r["Weekday"] <= 5 else None
    else:
        columns = sorted({r["Day"] for r in rows})
        colof = lambda r: r["Day"]

    grid = defaultdict(list)
    for r in rows:
        c = colof(r)
        if c:
            grid[(r["Symbol"].lstrip("$"), c)].append(r)
    symbols = sorted({s for s, _ in grid})

    def head(c):
        return f"{c[5:]} {WEEKDAYS[date.fromisoformat(c).weekday()]}" if a.by == "date" and date.fromisoformat(c).weekday() < 5 else c

    print("| | " + " | ".join(head(c) for c in columns) + " | Total |")
    print("|---|" + "---|" * (len(columns) + 1))
    for s in symbols:
        total = [r for c in columns for r in grid.get((s, c), [])]
        print(f"| **{s}** | " + " | ".join(cell(grid.get((s, c), []), a.metric) for c in columns) + f" | {cell(total, a.metric)} |")
    allrows = [r for rs in grid.values() for r in rs]
    print("| **Total** | " + " | ".join(cell([r for s in symbols for r in grid.get((s, c), [])], a.metric) for c in columns) + f" | {cell(allrows, a.metric)} |")


if __name__ == "__main__":
    sys.exit(main())
