"""Graph of the last 'compare' run. Usage: python plot.py [runs/rounds-laptop2.csv]"""
import sys
from pathlib import Path
import matplotlib
matplotlib.use("Agg")
import matplotlib.pyplot as plt
import pandas as pd

files = sorted(Path("runs").glob("rounds-*.csv"), key=lambda f: f.stat().st_mtime)
path = Path(sys.argv[1]) if len(sys.argv) > 1 else (files[-1] if files else None)
if path is None:
    sys.exit("No runs found. Use the 'compare' command first.")
d = pd.read_csv(path)
d = d[d.run != "live"]
if d.empty:
    sys.exit("No 'compare' run in this file.")
last = d.run.iloc[-1].split(" ")[0]
d = d[d.run.str.startswith(last + " ")]

fig, (a, b) = plt.subplots(1, 2, figsize=(12, 4.5))
for name, g in d.groupby("run", sort=False):
    label = name.split(" ", 1)[1]
    a.plot(g.seconds, g.score / 1000, marker="o", ms=3, label=label)
    b.bar(label, g.moves.sum() / g.seconds.iloc[-1])
a.set(title="Plan cost against time (lower is better)", xlabel="seconds", ylabel="cost (thousands)")
a.legend()
b.set(title="Moves tried per second", ylabel="moves/s")
b.tick_params(axis="x", labelsize=8)
fig.tight_layout()
out = path.with_suffix(".png")
fig.savefig(out, dpi=150)
print("saved", out)
