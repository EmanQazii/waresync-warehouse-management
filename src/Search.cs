namespace WareSync;

/// Result of one thread: the routes it changed inside its own small zone, nothing else.
public record SubResult(int[] Pickers, Dictionary<int, int[][]> Routes, int[] Mach, long Tried, long Kept);

/// Local search over one group of pickers. It only reads the shared snapshot and only writes
/// its own copy, so threads (and laptops) need no locks while they search.
/// Trips that start before 'until' are left alone: they may have begun when the answer arrives.
public class ZoneSearch(State s, int[] pickers, int seed, double until)
{
    sealed class Trip(int[] o, double dist, double time) { public int[] O = o; public double Dist = dist, Time = time; }

    readonly Random rnd = new(seed);
    readonly Trip[][] plan = new Trip[pickers.Length][];
    readonly double[] cost = new double[pickers.Length];
    readonly (int trips, double free)[] done = pickers.Select(p => Rules.Fixed(s, p, until)).ToArray();

    Trip Make(int[] o)
    {
        double d = Rules.TripDist(s.Map, s.Orders, o);
        return new Trip(o, d, Rules.TripTime(d, Rules.Picks(s.Orders, o)));
    }

    double Cost(Trip[] trips, double t)
    {
        double c = 0, late = 0;
        foreach (var x in trips)
        {
            t += x.Time; c += x.Dist;
            double end = t + s.Sched.Wait[Rules.Bucket(t, s.Horizon)] + Rules.PackTime;
            for (int k = 0; k < x.O.Length; k += 2)
            {
                var o = s.Orders[x.O[k]];
                if (end > o.Due) late += (end - o.Due) * o.Weight;
            }
        }
        return c + late * Rules.LateCost;
    }

    public SubResult Run(int ms)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < pickers.Length; i++)
        {
            plan[i] = s.Routes[pickers[i]].Skip(done[i].trips).Select(Make).ToArray();
            cost[i] = Cost(plan[i], done[i].free);
        }
        var touched = new bool[pickers.Length];
        long tried = 0, kept = 0;
        while ((tried & 63) != 0 || clock.ElapsedMilliseconds < ms)
        {
            tried++;
            int a = rnd.Next(plan.Length), b = rnd.Next(plan.Length);
            if (plan[a].Length == 0) continue;
            int ta = rnd.Next(plan[a].Length), kind = rnd.Next(100);
            var A = (Trip[])plan[a].Clone();
            var B = a == b ? A : (Trip[])plan[b].Clone();
            var from = A[ta].O; int i = rnd.Next(from.Length / 2) * 2;

            if (kind < 45)                                   // swap two orders between carts
            {
                if (B.Length == 0) continue;
                int tb = rnd.Next(B.Length);
                if (a == b && ta == tb) continue;
                var to = B[tb].O; int j = rnd.Next(to.Length / 2) * 2;
                var x = (int[])from.Clone(); var y = (int[])to.Clone();
                (x[i], y[j]) = (y[j], x[i]); (x[i + 1], y[j + 1]) = (y[j + 1], x[i + 1]);
                A[ta] = Make(x); B[tb] = Make(y);
            }
            else if (kind < 65)                              // move one order to another cart
            {
                if (B.Length == 0) continue;
                int tb = rnd.Next(B.Length);
                var to = B[tb].O;
                if ((a == b && ta == tb) || to.Length >= Rules.CartSize * 2) continue;
                B[tb] = Make([.. to, from[i], from[i + 1]]);
                if (from.Length > 2) A[ta] = Make([.. from[..i], .. from[(i + 2)..]]);
                else { A = [.. A[..ta], .. A[(ta + 1)..]]; if (a == b) B = A; }
            }
            else if (kind < 85)                              // take the other shelf for one item
            {
                var x = (int[])from.Clone();
                x[i + 1] ^= 1 << rnd.Next(s.Orders[x[i]].Items.Length);
                A[ta] = Make(x); b = a; B = A;
            }
            else if (kind < 95)                              // swap two whole trips
            {
                if (B.Length == 0) continue;
                int tb = rnd.Next(B.Length);
                (A[ta], B[tb]) = (B[tb], A[ta]);
            }
            else                                             // give a whole trip to another picker
            {
                if (a == b) continue;
                int at = rnd.Next(B.Length + 1);
                B = [.. B[..at], A[ta], .. B[at..]];
                A = [.. A[..ta], .. A[(ta + 1)..]];
            }
            double ca = Cost(A, done[a].free), cb = a == b ? 0 : Cost(B, done[b].free);
            double old = cost[a] + (a == b ? 0 : cost[b]);
            if (ca + cb >= old - 1e-9) continue;
            plan[a] = A; cost[a] = ca; touched[a] = true;
            if (a != b) { plan[b] = B; cost[b] = cb; touched[b] = true; }
            kept++;
        }
        return Export(touched, tried, kept);
    }

    /// Propose the machine that looked least busy in the snapshot. Other zones see the same
    /// snapshot, so clashes are expected; the Packing department settles them.
    SubResult Export(bool[] touched, long tried, long kept)
    {
        var load = s.Sched.Load.Select(l => (int[])l.Clone()).ToArray();
        var routes = new Dictionary<int, int[][]>(); var mach = new List<int>();
        for (int p = 0; p < plan.Length; p++)
        {
            if (!touched[p]) continue;
            routes[pickers[p]] = [.. s.Routes[pickers[p]].Take(done[p].trips), .. plan[p].Select(t => t.O)];
            double t = done[p].free;
            foreach (var trip in plan[p])
            {
                t += trip.Time; int b = Rules.Bucket(t, s.Horizon);
                for (int k = 0; k < trip.O.Length; k += 2)
                {
                    int m = 0;
                    for (int q = 1; q < load.Length; q++) if (load[q][b] < load[m][b]) m = q;
                    load[m][b]++; mach.Add(trip.O[k]); mach.Add(m);
                }
            }
        }
        return new SubResult(pickers, routes, mach.ToArray(), tried, kept);
    }

    /// Shared-memory level: split a laptop's zone between its threads.
    public static SubResult[] RunParallel(State s, int[] zone, int threads, int ms, int seed, double until)
    {
        threads = Math.Max(1, Math.Min(threads, Math.Max(1, zone.Length / 2)));
        var parts = Enumerable.Range(0, threads).Select(i => zone.Where((_, k) => k % threads == i).ToArray()).ToArray();
        var results = new SubResult[threads];
        var pool = parts.Select((part, i) => new Thread(() => results[i] = new ZoneSearch(s, part, seed + i * 7919, until).Run(ms))
        { IsBackground = true, Priority = ThreadPriority.BelowNormal }).ToArray();
        foreach (var t in pool) t.Start();
        foreach (var t in pool) t.Join();
        return results;
    }

    /// Quick repair: put each order where it costs least, in a cart with room or a new trip.
    /// Only trips that have not started can take an order.
    public static Dictionary<int, int[][]> Insert(State s, int[][][] routes, bool[] absent, IEnumerable<int> orders)
    {
        var z = new ZoneSearch(s, [0], 1, s.Clock);
        var begun = routes.Select((_, p) => Rules.Fixed(s, p, s.Clock)).ToArray();
        var plan = routes.Select((r, p) => r.Skip(begun[p].trips).Select(z.Make).ToArray()).ToArray();
        var cost = plan.Select((t, p) => z.Cost(t, begun[p].free)).ToArray();
        var changed = new HashSet<int>();
        foreach (int o in orders.OrderByDescending(o => s.Orders[o].Weight).ThenBy(o => s.Orders[o].Due))
        {
            double best = double.MaxValue; int bp = -1; Trip[] bt = [];
            for (int p = 0; p < plan.Length; p++)
            {
                if (absent[p]) continue;
                for (int t = 0; t <= plan[p].Length; t++)
                {
                    if (t < plan[p].Length && plan[p][t].O.Length < Rules.CartSize * 2)
                    {
                        var x = (Trip[])plan[p].Clone();
                        x[t] = z.Make([.. x[t].O, o, 0]);
                        Try(x, p);
                    }
                    Try([.. plan[p][..t], z.Make([o, 0]), .. plan[p][t..]], p);
                }
            }
            plan[bp] = bt; cost[bp] = z.Cost(bt, begun[bp].free); changed.Add(bp);
            void Try(Trip[] x, int p)
            {
                double d = z.Cost(x, begun[p].free) - cost[p];
                if (d < best) { best = d; bp = p; bt = x; }
            }
        }
        return changed.ToDictionary(p => p, p => (int[][])[.. routes[p].Take(begun[p].trips), .. plan[p].Select(t => t.O)]);
    }
}
