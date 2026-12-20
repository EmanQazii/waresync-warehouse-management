using System.Globalization;
using System.Text;
using System.Text.Json;

namespace WareSync;

/// The warehouse data read from CSV files (made by import_instacart.py, or by hand).
public record Dataset(int[] Map, int[] Stock, Item[] Items, Order[] Orders, string Source)
{
    /// null = the folder does not exist. A folder with mistakes in it is an error, never silently replaced.
    public static Dataset? Load(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return null;
        var items = Table(folder, "items.csv", "item", "product_id", "name", "category", "aisle_1", "metre_1", "aisle_2", "metre_2", "stock");
        var map = new int[items.Count * 4]; var stock = new int[items.Count]; var catalog = new Item[items.Count];
        if (items.Count <= Rules.RaceItems * 2) throw new InvalidDataException("items.csv needs more items");
        for (int i = 0; i < items.Count; i++)
        {
            var (f, at) = items[i];
            if (Int(f[0], at) != i) throw new InvalidDataException($"{at}: item numbers must be 0, 1, 2, ...");
            catalog[i] = new Item(Int(f[1], at), f[2], f[3]);
            for (int k = 0; k < 4; k += 2)
            {
                map[i * 4 + k] = Int(f[4 + k], at, 1, Rules.Aisles) - 1;
                map[i * 4 + k + 1] = Int(f[5 + k], at, 1, Rules.AisleLen - 1);
            }
            stock[i] = Int(f[8], at);
        }
        var heads = Table(folder, "orders.csv", "order", "source_order_id", "due_s", "priority");
        if (heads.Count == 0) throw new InvalidDataException("orders.csv is empty");
        var lines = heads.Select(_ => new List<int>()).ToArray();
        foreach (var (f, at) in Table(folder, "order_items.csv", "order", "item"))
            lines[Int(f[0], at, 0, heads.Count - 1)].Add(Int(f[1], at, 0, items.Count - 1));
        var orders = heads.Select((h, i) =>
        {
            var (f, at) = h;
            if (Int(f[0], at) != i) throw new InvalidDataException($"{at}: order numbers must be 0, 1, 2, ...");
            if (lines[i].Count is 0 or > Rules.MaxLines) throw new InvalidDataException($"order {i} has {lines[i].Count} items, allowed are 1 to {Rules.MaxLines}");
            return new Order(i, lines[i].ToArray(), Int(f[2], at, 1), Int(f[3], at, 1, 5), Int(f[1], at));
        }).ToArray();
        var about = Path.Combine(folder, "source.txt");
        return new Dataset(map, stock, catalog, orders, File.Exists(about) ? File.ReadAllText(about).Trim() : "CSV files");
    }

    static int Int(string s, string at, int min = 0, int max = int.MaxValue) =>
        int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= min && n <= max ? n
        : throw new InvalidDataException($"{at}: '{s}' is not a number in the allowed range");

    static List<(string[] f, string at)> Table(string folder, string name, params string[] columns)
    {
        var rows = new List<(string[], string)>(); int n = 0;
        foreach (var line in File.ReadLines(Path.Combine(folder, name)))
        {
            n++;
            if (line.Length == 0) continue;
            var f = Split(line);
            if (n == 1)
            {
                if (!f.SequenceEqual(columns)) throw new InvalidDataException($"{name} must start with: {string.Join(",", columns)}");
                continue;
            }
            if (f.Length != columns.Length) throw new InvalidDataException($"{name} line {n}: {f.Length} columns instead of {columns.Length}");
            rows.Add((f, $"{name} line {n}"));
        }
        return rows;
    }

    static string[] Split(string line)
    {
        var f = new List<string>(); var b = new StringBuilder(); bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"') { b.Append('"'); i++; }
                else quoted = !quoted;
            }
            else if (c == ',' && !quoted) { f.Add(b.ToString()); b.Clear(); }
            else b.Append(c);
        }
        f.Add(b.ToString());
        return f.ToArray();
    }
}

public record Vote(int Term, int Voted);

/// Files of one laptop in saved\laptopN: plan.json (the whole plan of this run), history (earlier runs),
/// vote.json (so a restarted laptop cannot vote twice) and one CSV for each department running here.
public class Store(int me)
{
    public readonly string Folder = Path.Combine("saved", $"laptop{me}");
    readonly object gate = new();
    State? saved, exported;
    long exportedAt;
    string? trouble, openFile;
    int failed;
    public string Note { get; private set; } = "nothing yet";

    string At(string name) => Path.Combine(Folder, name);

    /// Writes a new file first and then swaps it in, so a crash in the middle never leaves half a file.
    void Write(string name, Action<Stream> body)
    {
        Directory.CreateDirectory(Folder);
        using (var f = File.Create(At(name + ".tmp"))) { body(f); f.Flush(true); }
        for (int attempt = 1; ; attempt++)                                   // a virus scanner may hold the old file for a moment
            try { File.Move(At(name + ".tmp"), At(name), true); return; }
            catch (Exception e) when (attempt < 5 && (e is IOException or UnauthorizedAccessException)) { Thread.Sleep(40); }
    }

    static bool WorthKeeping(State s) => s.Clock > 0 || s.Orders.Length > s.First || s.Sched.Score != s.Base.Score || s.Absent.Contains(true) || s.Down.Contains(true);
    const string FolderFormat = "yyyy-MM-dd_HH-mm-ss";

    /// Keeps the plan of the run before, with the files of all departments, in history\<date and time>.
    void Archive(State old)
    {
        var last = File.Exists(At("plan.json")) ? File.GetLastWriteTime(At("plan.json")) : DateTime.Now;
        while (Directory.Exists(At($"history/{last.ToString(FolderFormat, CultureInfo.InvariantCulture)}"))) last = last.AddSeconds(1);
        string folder = $"history/{last.ToString(FolderFormat, CultureInfo.InvariantCulture)}", part = "history/unfinished";
        if (Directory.Exists(At(part))) Directory.Delete(At(part), true);
        Directory.CreateDirectory(At(part));
        using (var f = File.Create(At(part + "/plan.json"))) JsonSerializer.Serialize(f, old);
        foreach (var d in Enum.GetValues<Dept>())
            using (var w = new StreamWriter(At($"{part}/{d.ToString().ToLowerInvariant()}.csv"), false, new UTF8Encoding(true))) Records.Write(d, old, w);
        Directory.Move(At(part), At(folder));
        Ui.Say("NODE", $"the plan of the run before is kept under Saved plans ({last:dd MMM HH:mm})");
    }

    /// The saved plans, the newest first. One that cannot be read is left out.
    public List<(DateTime at, State plan)> History(int most = 30)
    {
        var list = new List<(DateTime, State)>();
        if (!Directory.Exists(At("history"))) return list;
        foreach (var dir in Directory.GetDirectories(At("history")).OrderDescending())
        {
            if (list.Count == most) break;
            if (!DateTime.TryParseExact(Path.GetFileName(dir), FolderFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) continue;
            try { if (Read(Path.Combine(dir, "plan.json")) is { } s) list.Add((at, s)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { }
        }
        return list;
    }

    static State? Read(string file)
    {
        if (!File.Exists(file)) return null;
        var s = JsonSerializer.Deserialize<State>(File.ReadAllBytes(file))!;
        if (s.Begun.Length == 0)                                             // saved before there was a clock
            s = s with { Begun = s.Routes.Select(_ => Array.Empty<int>()).ToArray(), PackAt = s.Orders.Select(_ => -1).ToArray() };
        if (s is { Ticks: 0, Plan: 1, Version: > 1 }) s = s with { Plan = s.Version };   // saved before the two were counted apart
        if (s.Catalog.Length != s.Stock.Length || Rules.Check(s) != null) throw new InvalidDataException("not a valid plan");
        return s;
    }

    public (State? plan, Vote vote) Load()
    {
        State? s = null; var v = new Vote(0, 0);
        try { if (File.Exists(At("vote.json"))) v = JsonSerializer.Deserialize<Vote>(File.ReadAllBytes(At("vote.json")))!; }
        catch (Exception e) { Ui.Say("NODE", $"vote.json could not be read: {e.Message}", ConsoleColor.Yellow); }
        try
        {
            s = Read(At("plan.json"));
        }
        catch (Exception e)
        {
            s = null;
            try { File.Copy(At("plan.json"), At("plan-unreadable.json"), true); } catch { }
            Ui.Say("NODE", $"the saved plan could not be used ({e.Message}), a copy is kept as plan-unreadable.json", ConsoleColor.Red);
        }
        saved = s;
        return (s, v);
    }

    public void SaveVote(Vote v)
    {
        try { Write("vote.json", f => JsonSerializer.Serialize(f, v)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Trouble(e); }
    }

    public void SavePlan(State? s)
    {
        lock (gate)
        {
            if (s == null || ReferenceEquals(s, saved)) return;
            try
            {
                if (saved != null && saved.Run != s.Run && WorthKeeping(saved)) Archive(saved);
                Write("plan.json", f => JsonSerializer.Serialize(f, s));
                saved = s; trouble = null; failed = 0;
                Note = $"plan version {s.Plan}, clock {Records.T(s.Clock)}, in {Folder}";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { if (++failed >= 3) Trouble(e); }   // tried every second
        }
    }

    void Trouble(Exception e)
    {
        if (trouble == e.Message) return;                                    // say it once, then keep trying
        trouble = e.Message;
        Ui.Say("NODE", $"could not save: {e.Message}", ConsoleColor.Red);
    }

    /// The records of the departments that run here. While the search is busy, at most every 5 seconds.
    public void Export(State? s, bool busy)
    {
        lock (gate)
        {
            if (s == null || ReferenceEquals(s, exported) || (busy && Environment.TickCount64 - exportedAt < 5000)) return;
            exportedAt = Environment.TickCount64;
            string? blocked = null;
            foreach (var d in Enum.GetValues<Dept>())
            {
                string name = d.ToString().ToLowerInvariant() + ".csv";
                try
                {
                    if (s.Hosts[(int)d] == me)
                        Write(name, f => { using var w = new StreamWriter(f, new UTF8Encoding(true), -1, true); Records.Write(d, s, w); });
                    else File.Delete(At(name));                              // the department's new laptop writes it now
                }
                catch (DirectoryNotFoundException) { }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { blocked = name; }
            }
            if (blocked == null) { exported = s; openFile = null; return; }
            if (openFile == blocked) return;                                 // usually open in Excel: keep trying
            openFile = blocked;
            Ui.Say("NODE", $"{blocked} is open in another program. Close it there, then it is updated", ConsoleColor.Yellow);
        }
    }
}

/// Where the orders are at the current time of the warehouse clock.
public record Progress(int Waiting, int Picking, int Packing, int Packed, int Shipped, int Trucks, int TrucksGone);

/// What each department keeps about the plan, as a table. Times count from the start of the shift.
public static class Records
{
    public static string T(double s) => TimeSpan.FromSeconds(Math.Round(s)).ToString(@"hh\:mm\:ss");
    static string Q(string s) => s.AsSpan().IndexOfAny(",\"\n") >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    static string Ref(int n) => n > 0 ? $"{n}" : "";
    public static string Shelf(State s, int item, int second) => $"A{s.Map[item * 4 + second * 2] + 1:00}-{s.Map[item * 4 + second * 2 + 1]:00}";

    public static void Write(Dept d, State s, TextWriter w)
    {
        string v = $"{s.Plan},{T(s.Clock)}";
        switch (d)
        {
            case Dept.Orders:
                var at = Status(s);
                w.WriteLine("plan_version,clock,order,source_order_id,type,status,number_of_items,due,priority,items");
                foreach (var o in s.Orders)
                    w.WriteLine($"{v},{o.Id},{Ref(o.Ref)},{(o.Id < s.First ? "normal" : "rush")},{at[o.Id]},{o.Items.Length},{T(o.Due)},{o.Weight},{Q(string.Join("; ", o.Items.Select(i => s.Catalog[i].Name)))}");
                break;

            case Dept.Inventory:
                var used = new int[s.Stock.Length];
                foreach (var o in s.Orders) foreach (int i in o.Items) used[i]++;
                w.WriteLine("plan_version,clock,item,product_id,name,category,shelf_1,shelf_2,reserved_for_orders,stock_left");
                for (int i = 0; i < used.Length; i++)
                    w.WriteLine($"{v},{i},{Ref(s.Catalog[i].Ref)},{Q(s.Catalog[i].Name)},{Q(s.Catalog[i].Group)},{Shelf(s, i, 0)},{Shelf(s, i, 1)},{used[i]},{s.Stock[i]}");
                break;

            case Dept.Picking:
                w.WriteLine("plan_version,clock,picker,trip,order,item,name,take_from_shelf");
                foreach (var (p, t, trip, _, _, _) in Trips(s))
                    for (int k = 0; k < trip.Length; k += 2)
                    {
                        var items = s.Orders[trip[k]].Items;
                        for (int i = 0; i < items.Length; i++)
                            w.WriteLine($"{v},{p},{t},{trip[k]},{items[i]},{Q(s.Catalog[items[i]].Name)},{Shelf(s, items[i], (trip[k + 1] >> i) & 1)}");
                    }
                break;

            case Dept.Routing:
                w.WriteLine("plan_version,clock,picker,trip,aisles_in_order,orders,items,walking_m,leaves,returns,status");
                foreach (var (p, t, trip, dist, start, end) in Trips(s))
                {
                    w.WriteLine($"{v},{p},{t},{string.Join(" ", AislesOf(s, trip))},{trip.Length / 2},{Rules.Picks(s.Orders, trip)},{dist:0},{T(start)},{T(end)},{(t > s.Begun[p - 1].Length ? "planned" : end <= s.Clock ? "finished" : "walking")}");
                }
                break;

            case Dept.Packing:
                w.WriteLine("plan_version,clock,machine,order,arrives,waits_s,start,end,due,result,status");
                foreach (var j in Jobs(s).OrderBy(j => j.Machine).ThenBy(j => j.Start))
                    w.WriteLine($"{v},{j.Machine + 1},{j.Order},{T(j.Arrive)},{j.Start - j.Arrive:0},{T(j.Start)},{T(j.End)},{T(s.Orders[j.Order].Due)},{Result(s, j)},{(s.PackAt[j.Order] < 0 ? "planned" : j.End <= s.Clock ? "packed" : "packing")}");
                break;

            case Dept.Dispatch:
                w.WriteLine("plan_version,clock,truck,leaves,order,packed,due,result,status");
                foreach (var (truck, leaves, load) in Trucks(s))
                    foreach (var j in load)
                        w.WriteLine($"{v},{truck},{T(leaves)},{j.Order},{T(j.End)},{T(s.Orders[j.Order].Due)},{Result(s, j)},{(Gone(s, leaves) ? "left" : "not yet")}");
                break;
        }
    }

    public static bool Gone(State s, double leaves) => s.Clock > 0 && leaves <= s.Clock;

    public static SortedSet<int> AislesOf(State s, int[] trip)
    {
        var aisles = new SortedSet<int>();
        for (int k = 0; k < trip.Length; k += 2)
        {
            var items = s.Orders[trip[k]].Items;
            for (int i = 0; i < items.Length; i++) aisles.Add(s.Map[items[i] * 4 + ((trip[k + 1] >> i) & 1) * 2] + 1);
        }
        return aisles;
    }

    /// waiting -> picking -> packing -> packed -> shipped
    public static string[] Status(State s)
    {
        var at = new string[s.Orders.Length];
        foreach (var (_, leaves, load) in Trucks(s))
            foreach (var j in load)
                at[j.Order] = Gone(s, leaves) ? "shipped" : s.Clock == 0 || j.Leave >= s.Clock ? "waiting" : j.Arrive > s.Clock ? "picking" : j.End > s.Clock ? "packing" : "packed";
        return at;
    }

    public static Progress Count(State s)
    {
        var n = Status(s).GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count()); var trucks = Trucks(s).ToList();
        return new(n.GetValueOrDefault("waiting"), n.GetValueOrDefault("picking"), n.GetValueOrDefault("packing"), n.GetValueOrDefault("packed"),
                   n.GetValueOrDefault("shipped"), trucks.Count, trucks.Count(t => Gone(s, t.leaves)));
    }

    /// Orders due in the same 15 minutes, 40 to a truck. A truck waits for its last order.
    public static IEnumerable<(int truck, double leaves, PackJob[] load)> Trucks(State s)
    {
        int truck = 0;
        foreach (var window in Jobs(s).GroupBy(j => s.Orders[j.Order].Due / Rules.TruckWindow).OrderBy(g => g.Key))
            foreach (var load in window.OrderBy(j => j.End).ThenBy(j => j.Order).Chunk(Rules.TruckSize))
                yield return (++truck, Math.Max((window.Key + 1) * Rules.TruckWindow, load[^1].End), load);
    }

    /// The trucks with late orders, or the first trucks if nothing is late.
    public static IEnumerable<string> TruckLines(State s)
    {
        var all = Trucks(s).Select(t => (t.truck, t.leaves, t.load, late: t.load.Count(j => j.End > s.Orders[j.Order].Due))).ToList();
        var late = all.Where(t => t.late > 0).OrderByDescending(t => t.late).ToList();
        yield return $"{all.Count} trucks, {s.Orders.Length:N0} orders, {late.Sum(t => t.late):N0} late" + (late.Count > 0 ? $" on {late.Count} trucks. The worst ones:" : ". The first ones:");
        foreach (var t in (late.Count > 0 ? late : all).Take(6))
            yield return $"  truck {t.truck,2} leaves at {T(t.leaves)} with {t.load.Length,2} orders, {t.late,2} late{(Gone(s, t.leaves) ? ", has left" : "")}";
        yield return "the full list is in dispatch.csv";
    }

    static string Result(State s, PackJob j) => j.End > s.Orders[j.Order].Due ? "late" : "on time";

    public static List<PackJob> Jobs(State s)
    {
        var jobs = new List<PackJob>(s.Orders.Length);
        Rules.Schedule(s, s.Routes, s.Mach, s.Orders, jobs);
        return jobs;
    }

    public static IEnumerable<(int picker, int number, int[] trip, double dist, double start, double end)> Trips(State s)
    {
        for (int p = 0; p < s.Routes.Length; p++)
            foreach (var (i, trip, d, start, end) in Rules.Times(s, p, s.Routes[p], s.Orders))
                yield return (p + 1, i + 1, trip, d, start, end);
    }
}
