namespace WareSync;

public enum Dept { Orders, Inventory, Picking, Routing, Packing, Dispatch }

public record NodeCfg(int Id, string Name, string Host, int Port, Dept[] Departments);
public record ClusterCfg(string Key, int Seed, int Orders, int Pickers, int RoundMs, NodeCfg[] Nodes, string? Data = null);

/// Ref = the number in the original dataset, 0 if there is none.
public record Order(int Id, int[] Items, int Due, int Weight, int Ref = 0);
public record Item(int Ref, string Name, string Group);
/// Leave = when the picker starts the trip with this order, Arrive = when it reaches Packing.
public record PackJob(int Order, int Machine, double Leave, double Arrive, double Start, double End);

/// Result of a full check of a plan. Wait and Load are the tables workers use to estimate packing.
public record Sched(double Dist, double Late, int LateOrders, int Conflicts, int Moved,
                    int[] Wait, int[][] Load, int[] MachFix)
{
    public double Score => Dist + Rules.LateCost * Late;
}

/// The whole replicated state. It is immutable: every change makes a new State, so any
/// thread can hold an old version safely while a new one is being created.
/// Routes[picker][trip] = [order, shelfMask, order, shelfMask, ...]
public record State(int Term, int Version, int Horizon, int Machines, int[] Map, Order[] Orders, int[] Stock,
                    int[][][] Routes, int[] Mach, int[] PickerVer, bool[] Absent,
                    int[] Hosts, int[] Epochs, Sched Sched, Sched Base, string[] Done)
{
    public Item[] Catalog { get; init; } = [];
    public string Source { get; init; } = "";
    public bool[] Down { get; init; } = [];        // broken packing machines, empty = none
    public bool IsDown(int machine) => machine < Down.Length && Down[machine];
    /// Version counts every commit and is used between the laptops. People see these two instead:
    /// Plan goes up only when the work changes (routes, orders, pickers, machines), Ticks counts the clock updates.
    public int Plan { get; init; } = 1;
    public int Ticks { get; init; }
    /// When this warehouse was started. A different value means a new run, and the old plan goes to the history.
    public string Run { get; init; } = "";
    /// The warehouse clock in seconds since the start of the shift, and how many of them pass in a real second (0 = paused).
    public int Clock { get; init; }
    public int Speed { get; init; }
    /// What has started can no longer be changed: start times of the trips each picker has begun,
    /// and for each order the time its packing started (-1 = not yet).
    public int[][] Begun { get; init; } = [];
    public int[] PackAt { get; init; } = [];
    public int First { get; init; }                // orders below this number came with the data, the rest are rush orders
}

/// One committed change. Only what changed travels over the network.
public record Delta(int Term, int Prev, string Why, Sched Sched)
{
    public Dictionary<int, int[][]>? Routes { get; init; }
    public int[]? Mach { get; init; }              // pairs: order, machine
    public Order[]? NewOrders { get; init; }
    public Dictionary<int, int>? Stock { get; init; }
    public bool[]? Absent { get; init; }
    public bool[]? Down { get; init; }
    public int? Clock { get; init; }
    public int? Speed { get; init; }
    public int[]? Hosts { get; init; }
    public int[]? Epochs { get; init; }
    public string? Req { get; init; }
}

/// Pure rules of the warehouse: walking distance, times, the packing schedule.
public static class Rules
{
    public const int CartSize = 5, Aisles = 12, AisleLen = 40, AisleGap = 4, RaceItems = 20, MaxLines = 12;
    public const int TruckSize = 40, TruckWindow = 900;
    public const int Setup = 60, PickTime = 8, PackTime = 20, Buckets = 48;
    public const double LateCost = 0.05;

    /// Shortest walk that visits the aisles in order, choosing for each aisle whether to walk
    /// through it or turn back. mask bit i = take item i from its second shelf.
    public static double TripDist(int[] map, Order[] orders, int[] trip)
    {
        Span<int> lo = stackalloc int[Aisles], hi = stackalloc int[Aisles];
        lo.Fill(int.MaxValue); hi.Fill(-1);
        for (int k = 0; k < trip.Length; k += 2)
        {
            var items = orders[trip[k]].Items; int mask = trip[k + 1];
            for (int i = 0; i < items.Length; i++)
            {
                int at = items[i] * 4 + ((mask >> i) & 1) * 2, a = map[at], p = map[at + 1];
                if (p < lo[a]) lo[a] = p;
                if (p > hi[a]) hi[a] = p;
            }
        }
        double front = 0, back = 1e9; int last = 0;
        for (int a = 0; a < Aisles; a++)
        {
            if (hi[a] < 0) continue;
            int step = (a - last) * AisleGap; last = a;
            double f = front + step, b = back + step;
            front = Math.Min(f + 2 * hi[a], b + AisleLen);
            back = Math.Min(f + AisleLen, b + 2 * (AisleLen - lo[a]));
        }
        return front + last * AisleGap;
    }

    public static int Picks(Order[] orders, int[] trip)
    {
        int n = 0;
        for (int k = 0; k < trip.Length; k += 2) n += orders[trip[k]].Items.Length;
        return n;
    }

    public static double TripTime(double dist, int picks) => Setup + dist + picks * PickTime;
    public static int BucketSize(int horizon) => Math.Max(1, horizon * 2 / Buckets);
    public static int Bucket(double t, int horizon) => Math.Min(Buckets - 1, (int)(t / BucketSize(horizon)));

    /// ROUTING department: total distance of all trips.
    public static double TotalDistance(State s, int[][][] routes)
    {
        double d = 0;
        foreach (var r in routes) foreach (var t in r) d += TripDist(s.Map, s.Orders, t);
        return d;
    }

    /// PACKING department: the one real machine schedule. Zones propose a machine for each order
    /// without seeing each other, so two zones can ask for the same machine at the same time.
    /// Here the clash is settled: priority first, and the loser moves to whichever machine is free sooner.
    /// A broken machine is never free, so its orders move in the same way. Orders whose packing has started stay.
    public static Sched Schedule(State s, int[][][] routes, int[] mach, Order[] orders, List<PackJob>? list = null)
    {
        var jobs = new List<(double arrive, int order, double leave)>(orders.Length);
        for (int p = 0; p < routes.Length; p++)
            foreach (var (_, trip, _, start, end) in Times(s, p, routes[p], orders))
                for (int k = 0; k < trip.Length; k += 2) jobs.Add((end, trip[k], start));
        jobs.Sort((a, b) =>
        {
            int c = a.arrive.CompareTo(b.arrive);
            if (c == 0) c = orders[b.order].Weight.CompareTo(orders[a.order].Weight);
            if (c == 0) c = orders[a.order].Due.CompareTo(orders[b.order].Due);
            return c != 0 ? c : a.order.CompareTo(b.order);
        });
        var free = new double[s.Machines];
        for (int m = 0; m < free.Length; m++) if (s.IsDown(m)) free[m] = double.PositiveInfinity;
        foreach (var (_, o, _) in jobs) if (s.PackAt[o] >= 0) free[mach[o]] = Math.Max(free[mach[o]], s.PackAt[o] + PackTime);
        var waitSum = new double[Buckets]; var waitN = new int[Buckets];
        var load = new int[s.Machines][];
        for (int m = 0; m < load.Length; m++)
        {
            load[m] = new int[Buckets];
            if (s.IsDown(m)) Array.Fill(load[m], 1_000_000);                 // zone workers avoid it
        }
        var fix = new List<int>();
        double late = 0; int lateN = 0, conflicts = 0;
        foreach (var (arrive, o, leave) in jobs)
        {
            int m = mach[o]; bool fixedNow = s.PackAt[o] >= 0;
            if (!fixedNow && free[m] > arrive)
            {
                conflicts++;
                int best = m;
                for (int k = 0; k < free.Length; k++) if (free[k] < free[best]) best = k;
                if (best != m) { m = best; fix.Add(o); fix.Add(m); }
            }
            double start = fixedNow ? s.PackAt[o] : Math.Max(Math.Max(arrive, free[m]), s.Clock), end = start + PackTime;
            if (!fixedNow) free[m] = end;
            list?.Add(new PackJob(o, m, leave, arrive, start, end));
            int b = Bucket(arrive, s.Horizon);
            waitSum[b] += start - arrive; waitN[b]++; load[m][b]++;
            if (end > orders[o].Due) { late += (end - orders[o].Due) * orders[o].Weight; lateN++; }
        }
        var wait = new int[Buckets];
        for (int b = 0; b < Buckets; b++) wait[b] = waitN[b] == 0 ? 0 : (int)(waitSum[b] / waitN[b]);
        return new Sched(0, late, lateN, conflicts, fix.Count / 2, wait, load, fix.ToArray());
    }

    /// The trips of one picker with their times. A trip that has started keeps its time, the next ones
    /// follow without a break, and nothing can start in the past.
    public static IEnumerable<(int number, int[] trip, double dist, double start, double end)> Times(State s, int picker, int[][] trips, Order[] orders)
    {
        double t = 0; var begun = s.Begun[picker];
        for (int i = 0; i < trips.Length; i++)
        {
            double d = TripDist(s.Map, orders, trips[i]), start = i < begun.Length ? begun[i] : Math.Max(t, s.Clock);
            t = start + TripTime(d, Picks(orders, trips[i]));
            yield return (i, trips[i], d, start, t);
        }
    }

    /// How many trips of a picker start before the given time, and when the picker is free after them.
    public static (int trips, double free) Fixed(State s, int picker, double until)
    {
        int n = 0; double free = Math.Max(s.Clock, until);
        foreach (var (i, _, _, start, end) in Times(s, picker, s.Routes[picker], s.Orders))
        {
            if (i >= s.Begun[picker].Length && start >= until) break;
            n++; free = Math.Max(end, Math.Max(s.Clock, until));
        }
        return (n, free);
    }

    /// Do the new trips of a picker still begin with the trips that have already started?
    public static bool KeepsStarted(State s, int picker, int[][] trips)
    {
        int n = s.Begun[picker].Length;
        if (trips.Length < n) return false;
        for (int i = 0; i < n; i++) if (!trips[i].AsSpan().SequenceEqual(s.Routes[picker][i])) return false;
        return true;
    }

    /// A change may touch only the future.
    public static string? CheckPast(State s, Delta d)
    {
        if (d.Clock < s.Clock) return "the clock cannot go back";
        foreach (var (p, r) in d.Routes ?? []) if (!KeepsStarted(s, p, r)) return $"picker {p + 1} has already started a trip that would change";
        for (int i = 0; i < (d.Mach?.Length ?? 0); i += 2)
            if (d.Mach![i] < s.PackAt.Length && s.PackAt[d.Mach[i]] >= 0 && s.Mach[d.Mach[i]] != d.Mach[i + 1]) return $"order {d.Mach[i]} is already being packed";
        return null;
    }

    /// DISPATCH department: orders due in the same 15 minutes leave together, 40 to a truck.
    public static (int trucks, int orders) Shipments(State s)
    {
        var n = new Dictionary<int, int>();
        foreach (var r in s.Routes) foreach (var t in r) for (int k = 0; k < t.Length; k += 2)
                    n[s.Orders[t[k]].Due / TruckWindow] = n.GetValueOrDefault(s.Orders[t[k]].Due / TruckWindow) + 1;
        return (n.Values.Sum(v => (v + TruckSize - 1) / TruckSize), n.Values.Sum());
    }

    /// Feasibility: every order in exactly one cart, no cart over the limit, absent pickers without future trips.
    public static string? Check(State s)
    {
        var seen = new bool[s.Orders.Length]; int n = 0;
        for (int p = 0; p < s.Routes.Length; p++)
        {
            if (s.Absent[p] && s.Routes[p].Length > s.Begun[p].Length) return $"absent picker {p} has work";
            foreach (var t in s.Routes[p])
            {
                if (t.Length is 0 or > CartSize * 2) return $"picker {p} has a cart of {t.Length / 2}";
                for (int k = 0; k < t.Length; k += 2)
                {
                    if (seen[t[k]]) return $"order {t[k]} is planned twice";
                    seen[t[k]] = true; n++;
                }
            }
        }
        if (n != s.Orders.Length) return $"{s.Orders.Length - n} orders are missing";
        if (s.Orders.Any(o => s.PackAt[o.Id] < 0 && s.IsDown(s.Mach[o.Id]))) return "an order is on a broken packing machine";
        return s.Stock.Any(x => x < 0) ? "negative stock" : null;
    }

    public static State Apply(State s, Delta d)
    {
        int v = d.Prev + 1;
        var routes = s.Routes; var pv = s.PickerVer; var mach = s.Mach; var orders = s.Orders; var stock = s.Stock;
        var begun = s.Begun; var packAt = s.PackAt;
        if (d.NewOrders is { Length: > 0 })
        {
            orders = [.. orders, .. d.NewOrders];
            mach = [.. mach, .. new int[d.NewOrders.Length]];
            packAt = [.. packAt, .. d.NewOrders.Select(_ => -1)];
        }
        if (d.Routes != null)
        {
            routes = (int[][][])routes.Clone(); pv = (int[])pv.Clone();
            foreach (var (p, r) in d.Routes) { routes[p] = r; pv[p] = v; }
        }
        if (d.Mach is { Length: > 0 })
        {
            mach = (int[])mach.Clone();
            for (int i = 0; i < d.Mach.Length; i += 2) mach[d.Mach[i]] = d.Mach[i + 1];
        }
        if (d.Stock != null)
        {
            stock = (int[])stock.Clone();
            foreach (var (i, q) in d.Stock) stock[i] -= q;
        }
        if (d.Clock is { } now)                                              // everything that starts before the new time is fixed
        {
            var list = new List<PackJob>(orders.Length);
            Schedule(s, s.Routes, s.Mach, s.Orders, list);
            packAt = (int[])packAt.Clone();
            foreach (var j in list) if (packAt[j.Order] < 0 && j.Start < now) packAt[j.Order] = (int)j.Start;
            begun = begun.Select((b, p) => (int[])[.. b, .. Times(s, p, s.Routes[p], s.Orders).Skip(b.Length).TakeWhile(t => t.start < now).Select(t => (int)t.start)]).ToArray();
        }
        return s with
        {
            Plan = s.Plan + (d.Routes != null || d.Mach != null || d.NewOrders != null || d.Absent != null || d.Down != null ? 1 : 0),
            Ticks = s.Ticks + (d.Clock != null ? 1 : 0),
            Clock = d.Clock ?? s.Clock, Speed = d.Speed ?? s.Speed, Begun = begun, PackAt = packAt,
            Term = d.Term, Version = v, Orders = orders, Mach = mach, Routes = routes, PickerVer = pv, Stock = stock,
            Absent = d.Absent ?? s.Absent, Down = d.Down ?? s.Down, Hosts = d.Hosts ?? s.Hosts, Epochs = d.Epochs ?? s.Epochs, Sched = d.Sched,
            Done = d.Req == null ? s.Done : [.. s.Done, d.Req]
        };
    }

    public static Order RandomOrder(Random r, int itemCount, int id, int due, int weight)
    {
        var items = new int[r.Next(2, 7)];
        for (int i = 0; i < items.Length; i++) items[i] = r.Next(RaceItems, itemCount);
        return new Order(id, items, due, weight);
    }

    /// Greedy baseline: deal orders to present pickers in turn, five to a cart.
    public static int[][][] Greedy(int orderCount, bool[] absent)
    {
        var present = Enumerable.Range(0, absent.Length).Where(p => !absent[p]).ToArray();
        var lists = absent.Select(_ => new List<int[]>()).ToArray();
        for (int o = 0, turn = 0; o < orderCount; o += CartSize, turn++)
            lists[present[turn % present.Length]].Add(
                Enumerable.Range(o, Math.Min(CartSize, orderCount - o)).SelectMany(x => new[] { x, 0 }).ToArray());
        return lists.Select(l => l.ToArray()).ToArray();
    }

    /// When a picker comes back from the last trip.
    public static double Finish(State s, int picker) =>
        Times(s, picker, s.Routes[picker], s.Orders).Select(t => t.end).DefaultIfEmpty(s.Clock).Last();

    /// The starting warehouse: from the CSV files if there are any, otherwise made up from the seed.
    public static State NewWarehouse(ClusterCfg c, Dataset? data)
    {
        if (data != null)
            return Build(data.Map, data.Orders, data.Stock, data.Orders.Max(o => o.Due) * 10 / 11, c.Pickers, data.Items, data.Source);
        const int Items = 800;
        var r = new Random(c.Seed);
        var map = new int[Items * 4];
        for (int i = 0; i < map.Length; i += 2) { map[i] = r.Next(Aisles); map[i + 1] = r.Next(1, AisleLen); }
        int horizon = (int)((double)c.Orders / c.Pickers / CartSize * 750);
        var orders = new Order[c.Orders];
        for (int o = 0; o < orders.Length; o++)
            orders[o] = RandomOrder(r, Items, o, r.Next(horizon / 5, horizon * 11 / 10), r.Next(5) == 0 ? 3 : 1);
        var stock = new int[Items];
        for (int i = 0; i < Items; i++) stock[i] = i < RaceItems ? 1 : r.Next(5, 30);  // left after reserving the orders above
        return Build(map, orders, stock, horizon, c.Pickers,
                     Enumerable.Range(0, Items).Select(i => new Item(0, $"Item {i}", "")).ToArray(), Generated);
    }

    public const string Generated = "generated orders";

    /// The same warehouse as on the first start: rush orders gone, their stock back, everybody present.
    public static State StartAgain(State s)
    {
        var stock = (int[])s.Stock.Clone();
        foreach (var o in s.Orders.Skip(s.First)) foreach (int i in o.Items) stock[i]++;
        return Build(s.Map, s.Orders[..s.First], stock, s.Horizon, s.Absent.Length, s.Catalog, s.Source);
    }

    static State Build(int[] map, Order[] orders, int[] stock, int horizon, int pickers, Item[] catalog, string source)
    {
        int machines = Math.Max(2, (int)Math.Ceiling(orders.Length * (double)PackTime / (horizon * 0.6) * 1.2));
        var absent = new bool[pickers];
        var mach = orders.Select(o => o.Id % machines).ToArray();
        var s = new State(0, 0, horizon, machines, map, orders, stock, Greedy(orders.Length, absent), mach,
                          new int[pickers], absent, new int[6], new int[6], null!, null!, [])
        { Catalog = catalog, Source = source, First = orders.Length,
          Begun = absent.Select(_ => Array.Empty<int>()).ToArray(), PackAt = orders.Select(_ => -1).ToArray() };
        var sc = Schedule(s, s.Routes, mach, orders) with { Dist = TotalDistance(s, s.Routes) };
        for (int i = 0; i < sc.MachFix.Length; i += 2) mach[sc.MachFix[i]] = sc.MachFix[i + 1];
        return s with { Sched = sc, Base = sc, Run = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}" };
    }
}
