namespace WareSync;

/// One result page: a summary, then a table that can be scrolled. Key = the number that jumps to a row.
public record Row(int Key, string Text, ConsoleColor Colour = ConsoleColor.Gray);
public record Page(string Title, string[] Summary, string Head, List<Row> Rows);

/// Builds the result page of each department from a plan. The same pages serve the running plan and the saved ones.
public static class Pages
{
    public static readonly (Dept dept, string label)[] All =
    [
        (Dept.Orders, "Order status"), (Dept.Inventory, "Stock"), (Dept.Picking, "Picker trips"),
        (Dept.Routing, "Routes"), (Dept.Packing, "Packing machines"), (Dept.Dispatch, "Trucks")
    ];

    public static Page Of(Dept d, State s) => d switch
    {
        Dept.Orders => Orders(s), Dept.Inventory => Stock(s), Dept.Picking => Pickers(s),
        Dept.Routing => Routes(s), Dept.Packing => Machines(s), _ => Trucks(s)
    };

    static string T(double s) => Records.T(s);
    static string Cut(string s, int n) => s.Length > n ? s[..(n - 3)] + "..." : s;
    static string Clock(State s) => s.Clock == 0 ? "The shift has not started, so these are planned times." : $"At {T(s.Clock)} on the shift clock{(s.Speed > 0 ? "" : ", which is stopped")}.";

    static Page Orders(State s)
    {
        var status = Records.Status(s); var p = Records.Count(s);
        var jobs = Records.Jobs(s).ToDictionary(j => j.Order);
        var who = new (int picker, int trip)[s.Orders.Length];
        foreach (var t in Records.Trips(s)) for (int k = 0; k < t.trip.Length; k += 2) who[t.trip[k]] = (t.picker, t.number);
        return new("ORDERS: where every order is",
        [
            Clock(s),
            $"Waiting {p.Waiting:N0} > picking {p.Picking:N0} > packing {p.Packing:N0} > packed {p.Packed:N0} > shipped {p.Shipped:N0}",
            $"{s.Orders.Length:N0} orders, {s.Orders.Length - s.First:N0} of them rush or race orders. {s.Sched.LateOrders:N0} late"
        ],
        $"{"Order",6}  {"Type",-7}{"Status",-9}{"Picker",6}{"Trip",6}  {"Due",-10}{"Packed at",-11}{"Result",-9}Items",
        s.Orders.Select(o =>
        {
            var j = jobs[o.Id]; bool late = j.End > o.Due;
            return new Row(o.Id, $"{o.Id,6}  {(o.Id < s.First ? "normal" : "rush"),-7}{status[o.Id],-9}{who[o.Id].picker,6}{who[o.Id].trip,6}  {T(o.Due),-10}{T(j.End),-11}{(late ? "late" : "on time"),-9}"
                + $"{o.Items.Length}: {string.Join(", ", o.Items.Select(i => s.Catalog[i].Name))}", late ? ConsoleColor.Red : ConsoleColor.Gray);
        }).ToList());
    }

    static Page Stock(State s)
    {
        var used = new int[s.Stock.Length];
        foreach (var o in s.Orders) foreach (int i in o.Items) used[i]++;
        return new("INVENTORY: stock of every product",
        [
            $"{s.Stock.Length:N0} products. {used.Sum():N0} units are reserved for orders, {s.Stock.Sum():N0} units are left",
            $"{s.Stock.Count(x => x == 0):N0} products are sold out, {s.Stock.Count(x => x == 1):N0} have only 1 unit left",
            "A shelf is written as aisle and metre: A05-23 is 23 metres into aisle 5"
        ],
        $"{"Item",6}  {"Name",-44}{"Category",-28}{"Shelf 1",-9}{"Shelf 2",-9}{"Reserved",8}{"Left",6}",
        s.Stock.Select((left, i) => new Row(i, $"{i,6}  {Cut(s.Catalog[i].Name, 42),-44}{Cut(s.Catalog[i].Group, 26),-28}{Records.Shelf(s, i, 0),-9}{Records.Shelf(s, i, 1),-9}{used[i],8}{left,6}",
            left == 0 ? ConsoleColor.Red : ConsoleColor.Gray)).ToList());
    }

    static Page Pickers(State s)
    {
        var rows = new List<Row>(); int walking = 0;
        for (int p = 0; p < s.Routes.Length; p++)
        {
            var trips = Rules.Times(s, p, s.Routes[p], s.Orders).ToList(); int begun = s.Begun[p].Length;
            var now = begun > 0 && trips[begun - 1].end > s.Clock ? trips[begun - 1] : default;
            if (now.trip != null) walking++;
            string doing = now.trip != null ? $"on trip {begun}, back at {T(now.end)}" : s.Absent[p] ? "absent" : s.Clock == 0 ? "not started" : begun == trips.Count ? "finished" : "ready";
            rows.Add(new(p + 1, $"{p + 1,6}  {doing + (s.Absent[p] && now.trip != null ? ", then absent" : ""),-42}{begun - (now.trip != null ? 1 : 0),6} of {trips.Count,-4}"
                + $"{trips.Sum(t => t.trip.Length / 2),8}{trips.Sum(t => Rules.Picks(s.Orders, t.trip)),8}{trips.Sum(t => t.dist),11:N0} m   {(trips.Count > 0 ? T(trips[^1].end) : "-")}",
                s.Absent[p] ? ConsoleColor.Red : ConsoleColor.Gray));
        }
        return new("PICKING: what every picker does",
        [
            Clock(s), $"{s.Routes.Length} pickers: {walking} on a trip now, {s.Absent.Count(a => a)} absent",
            $"{s.Begun.Sum(b => b.Length):N0} of {s.Routes.Sum(r => r.Length):N0} trips have started and can no longer change"
        ],
        $"{"Picker",6}  {"Now",-42}{"Trips done",-14}{"Orders",8}{"Items",8}{"Walking",13}   Finishes", rows);
    }

    static Page Routes(State s)
    {
        var trips = Records.Trips(s).ToList();
        return new("ROUTING: every trip and its route",
        [
            Clock(s),
            $"Walking {s.Sched.Dist / 1000:F1} km in total. The simple starting plan needed {s.Base.Dist / 1000:F1} km, so this is {(1 - s.Sched.Dist / s.Base.Dist) * 100:F0}% less",
            $"{trips.Count:N0} trips, {(trips.Count > 0 ? trips.Average(t => t.dist) : 0):F0} m on average, the longest {(trips.Count > 0 ? trips.Max(t => t.dist) : 0):F0} m"
        ],
        $"{"Picker",6}{"Trip",6}  {"Status",-10}{"Leaves",-10}{"Returns",-10}{"Walking",9}{"Orders",8}{"Items",7}   Aisles in order",
        trips.Select(t => new Row(t.picker, $"{t.picker,6}{t.number,6}  {(t.number > s.Begun[t.picker - 1].Length ? "planned" : t.end <= s.Clock ? "finished" : "walking"),-10}{T(t.start),-10}{T(t.end),-10}"
            + $"{t.dist,7:N0} m{t.trip.Length / 2,8}{Rules.Picks(s.Orders, t.trip),7}   {string.Join(" > ", Records.AislesOf(s, t.trip))}")).ToList());
    }

    static Page Machines(State s)
    {
        var jobs = Records.Jobs(s).ToLookup(j => j.Machine); var rows = new List<Row>();
        for (int m = 0; m < s.Machines; m++)
        {
            var all = jobs[m].OrderBy(j => j.Start).ToList();
            var now = all.FirstOrDefault(j => s.PackAt[j.Order] >= 0 && j.End > s.Clock);
            string doing = now != null ? $"packing order {now.Order}" : s.IsDown(m) ? "BROKEN" : s.Clock == 0 ? "not started" : "free";
            rows.Add(new(m + 1, $"{m + 1,7}  {doing,-24}{all.Count(j => j.End <= s.Clock),8}{all.Count(j => s.PackAt[j.Order] < 0 && j.Arrive <= s.Clock && s.Clock > 0),10}"
                + $"{all.Count(j => s.PackAt[j.Order] < 0 && (j.Arrive > s.Clock || s.Clock == 0)),10}{all.Count(j => j.End > s.Orders[j.Order].Due),7}   {(all.Count > 0 ? T(all[^1].End) : "-")}",
                s.IsDown(m) ? ConsoleColor.Red : ConsoleColor.Gray));
        }
        return new("PACKING: every machine",
        [
            Clock(s), $"{s.Machines} machines, {s.Down.Count(d => d)} broken. Packing one order takes {Rules.PackTime} seconds",
            $"{s.PackAt.Count(t => t >= 0):N0} of {s.Orders.Length:N0} orders are packed or being packed"
        ],
        $"{"Machine",7}  {"Now",-24}{"Packed",8}{"In line",10}{"To come",10}{"Late",7}   Last order ready", rows);
    }

    static Page Trucks(State s)
    {
        var all = Records.Trucks(s).ToList();
        return new("DISPATCH: every truck",
        [
            Clock(s), $"{all.Count(t => Records.Gone(s, t.leaves))} of {all.Count} trucks have left",
            $"{s.Sched.LateOrders:N0} of {s.Orders.Length:N0} orders are packed after their deadline"
        ],
        $"{"Truck",6}  {"Leaves",-10}{"Status",-18}{"Orders",8}{"Packed",8}{"Late",6}",
        all.Select(t =>
        {
            int late = t.load.Count(j => j.End > s.Orders[j.Order].Due), packed = s.Clock == 0 ? 0 : t.load.Count(j => j.End <= s.Clock);
            string at = Records.Gone(s, t.leaves) ? "has left" : s.Clock == 0 ? "planned" : packed == t.load.Length ? "ready, waits" : packed == 0 ? "empty" : "loading";
            return new Row(t.truck, $"{t.truck,6}  {T(t.leaves),-10}{at,-18}{t.load.Length,8}{packed,8}{late,6}", late > 0 ? ConsoleColor.Red : ConsoleColor.Gray);
        }).ToList());
    }

    public static Page Check(State s)
    {
        string? bad = Rules.Check(s); var p = Records.Count(s);
        return new("CHECK THE PLAN",
        [
            $"Plan version {s.Plan}, {s.Orders.Length:N0} orders, {s.Routes.Length} pickers, data: {s.Source}",
            $"Walking {s.Sched.Dist / 1000:F1} km (started at {s.Base.Dist / 1000:F1} km), {s.Sched.LateOrders:N0} late orders (started at {s.Base.LateOrders:N0})",
            $"Shift clock {T(s.Clock)}: {p.Shipped:N0} orders shipped, {p.TrucksGone} of {p.Trucks} trucks left"
        ], "Result",
        [
            bad == null ? new(0, "  VALID", ConsoleColor.Green) : new(0, "  NOT VALID: " + bad, ConsoleColor.Red),
            new(0, ""), new(0, "  These rules were checked:"),
            new(0, "  - every order is planned exactly once"), new(0, $"  - no cart holds more than {Rules.CartSize} orders"),
            new(0, "  - no absent picker has a trip that has not started"), new(0, "  - no order waits at a broken packing machine"),
            new(0, "  - no product has negative stock")
        ]);
    }

    public static Page History(List<(DateTime at, State plan)> saved) => new("SAVED PLANS of earlier runs",
        [saved.Count == 0 ? "There are no saved plans yet. A plan is saved here when a new run starts or after Start again." : $"{saved.Count} saved plan{(saved.Count == 1 ? "" : "s")}, the newest first. Type a number to open one."],
        $"{"No.",4}  {"Saved on",-20}{"Orders",8}{"Plan version",14}{"Shift clock",13}{"Shipped",9}{"Walking",12}{"Late",6}   Data",
        saved.Select((h, i) => new Row(i + 1, $"{i + 1,4}  {h.at,-20:dd MMM yyyy HH:mm}{h.plan.Orders.Length,8:N0}{h.plan.Plan,14}{T(h.plan.Clock),13}{Records.Count(h.plan).Shipped,9:N0}"
            + $"{h.plan.Sched.Dist / 1000,9:F1} km{h.plan.Sched.LateOrders,6:N0}   {h.plan.Source}")).ToList());

    public static Page SavedPlan(DateTime at, State s) => new($"SAVED PLAN of {at:dd MMM yyyy HH:mm}", Check(s).Summary, "Type a number to open the results of a department",
        [.. All.Select((a, i) => new Row(i + 1, $"{i + 1,4}. {Ui.Name(a.dept),-11}{a.label}")), new Row(7, "   7. Check the plan")]);
}
