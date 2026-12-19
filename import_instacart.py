"""Makes the data folder of WareSync from the Instacart dataset.

Usage: python import_instacart.py data/instacart   (the folder with the Kaggle files, or the zip itself)

Real (from Instacart): which products are in each order, product names, categories, order numbers
                       and the hour of the day at which the order was placed.
Made up here (Instacart does not publish it): shelves, stock, deadlines and priorities.

The Instacart terms do not allow passing the data on: never put the data folder on GitHub.
"""
import argparse
import io
import sys
import zipfile
from pathlib import Path

import numpy as np
import pandas as pd

AISLES, AISLE_LENGTH, CART, RACE_ITEMS = 12, 40, 5, 20      # the same as in src/Model.cs
NEEDED = ["order_products__train.csv", "orders.csv", "products.csv", "aisles.csv", "departments.csv"]


def open_tables(source: Path) -> dict:
    """Finds the needed CSV files in a folder or a zip. Kaggle puts zips inside the zip."""
    found = {}

    def look(name, read):
        base = Path(name).name
        if base in NEEDED:
            found.setdefault(base, read)
        elif base.endswith(".csv.zip") and base[:-4] in NEEDED:
            def inner(read=read, base=base):
                z = zipfile.ZipFile(io.BytesIO(read()))
                return z.read(next(n for n in z.namelist() if Path(n).name == base[:-4]))
            found.setdefault(base[:-4], inner)

    if source.is_dir():
        for f in sorted(source.rglob("*")):
            if f.is_file():
                look(f.name, f.read_bytes)
    elif zipfile.is_zipfile(source):
        z = zipfile.ZipFile(source)
        for n in z.namelist():
            look(n, lambda n=n: z.read(n))
    else:
        sys.exit(f"{source} is not a folder or a zip file")
    missing = [n for n in NEEDED if n not in found]
    if missing:
        sys.exit("Not found: " + ", ".join(missing))
    return {n: pd.read_csv(io.BytesIO(read())) for n, read in found.items()}


def main():
    a = argparse.ArgumentParser()
    a.add_argument("source", type=Path)
    a.add_argument("--orders", type=int, default=3000)
    a.add_argument("--products", type=int, default=2000, help="use only orders made of this many best sellers")
    a.add_argument("--pickers", type=int, default=60, help="as in cluster.json, used for the deadlines")
    a.add_argument("--seed", type=int, default=7)
    a.add_argument("--out", type=Path, default=Path("data"))
    a = a.parse_args()
    if a.source.resolve() == a.out.resolve():
        sys.exit(f"Put the Instacart files in {a.out / 'instacart'} first: both sets have an orders.csv")
    rnd = np.random.default_rng(a.seed)
    t = open_tables(a.source)

    # Whole orders only: 2 to 10 products, all of them best sellers. Nothing is cut out of an order.
    lines = t["order_products__train.csv"][["order_id", "product_id"]].drop_duplicates()
    best = set(lines.product_id.value_counts().index[:a.products])
    g = lines.assign(ok=lines.product_id.isin(best)).groupby("order_id").ok.agg(["all", "size"])
    usable = g.index[g["all"] & g["size"].between(2, 10)].to_numpy()
    if len(usable) < a.orders:
        sys.exit(f"Only {len(usable)} orders fit. Use a larger --products or a smaller --orders")
    chosen = rnd.choice(usable, a.orders, replace=False)

    # Orders are numbered in the sequence in which they were placed during the day.
    orders = t["orders.csv"].set_index("order_id").loc[chosen, ["order_hour_of_day"]]
    orders = orders.assign(r=rnd.random(len(orders))).sort_values(["order_hour_of_day", "r"])
    orders["order"] = range(len(orders))
    lines = lines[lines.order_id.isin(orders.index)].copy()

    # Items: the first 20 are the ones with a single unit left, for the race in the demonstration.
    p = t["products.csv"].merge(t["aisles.csv"], on="aisle_id").merge(t["departments.csv"], on="department_id")
    p = p[p.product_id.isin(set(lines.product_id))].sample(frac=1, random_state=a.seed).reset_index(drop=True)
    p["item"] = p.index

    # Shelf 1: products of one category stand together. Shelf 2: a reserve shelf anywhere.
    place = p.sort_values(["department_id", "aisle_id", "product_id"]).index
    spot = pd.Series(np.arange(len(p)) * AISLES * (AISLE_LENGTH - 1) // len(p), index=place)
    p["aisle_1"] = spot // (AISLE_LENGTH - 1) + 1
    p["metre_1"] = spot % (AISLE_LENGTH - 1) + 1
    p["aisle_2"] = rnd.integers(1, AISLES + 1, len(p))
    p["metre_2"] = rnd.integers(1, AISLE_LENGTH, len(p))
    p["stock"] = np.where(p.item < RACE_ITEMS, 1, rnd.integers(5, 30, len(p)))

    # Deadlines: an order placed earlier is usually due earlier. The shift is about as long as the work.
    trip = 60 + 8 * CART * len(lines) / a.orders + 400
    shift = trip * 1.2 * a.orders / a.pickers / CART
    n = len(orders)
    orders["due_s"] = (shift * (0.2 + 0.9 * (0.6 * orders.order / n + 0.4 * rnd.random(n)))).astype(int)
    orders["priority"] = np.where(rnd.random(n) < 0.2, 3, 1)

    a.out.mkdir(exist_ok=True)
    p.rename(columns={"product_name": "name", "aisle": "category"})[
        ["item", "product_id", "name", "category", "aisle_1", "metre_1", "aisle_2", "metre_2", "stock"]
    ].to_csv(a.out / "items.csv", index=False)
    orders.rename_axis("source_order_id").reset_index()[["order", "source_order_id", "due_s", "priority"]].to_csv(a.out / "orders.csv", index=False)
    lines["order"] = lines.order_id.map(orders.order)
    lines["item"] = lines.product_id.map(p.set_index("product_id")["item"])
    lines.sort_values(["order", "item"])[["order", "item"]].to_csv(a.out / "order_items.csv", index=False)
    (a.out / "source.txt").write_text("Instacart orders 2017", encoding="utf-8")
    print(f"{n} orders, {len(lines)} order lines, {len(p)} products written to {a.out}")


if __name__ == "__main__":
    main()
