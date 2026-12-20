namespace WareSync;

/// Tells what happened in plain sentences, for the simple screen. Every laptop compares the plan before and
/// after a change, so all laptops tell the same story. The technical messages still go to Ui.Say and the log.
public class Story(Func<int, string> who, Func<int, bool> alive)
{
    readonly object gate = new();
    State? told; bool searched, compared;

    static string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
    static string Many(int n, string thing) => $"{n:N0} {thing}{(n == 1 ? "" : "s")}";
    static string Score(State s) => $"walking {s.Sched.Dist / 1000:F1} km, {Many(s.Sched.LateOrders, "late order")}";

    public void Plan(State s)
    {
        lock (gate)
        {
            var old = told;
            if (old != null && (s.Term < old.Term || (s.Term == old.Term && s.Version <= old.Version))) return;
            told = s;
            if (old == null) { Ui.News($"The plan is loaded: {s.Orders.Length:N0} orders, {s.Routes.Length} pickers"); return; }
            if (old.Run != s.Run)
            {
                searched = false;
                Ui.News("Started again with the original orders and the simple first plan");
                return;
            }
            Orders(old, s);
            if (!ReferenceEquals(old.Absent, s.Absent))
            {
                int gone = Enumerable.Range(0, s.Absent.Length).Count(p => s.Absent[p] && !old.Absent[p]), back = Enumerable.Range(0, s.Absent.Length).Count(p => !s.Absent[p] && old.Absent[p]);
                if (gone > 0) Ui.News($"{Many(gone, "picker")} went absent. Other pickers took the orders", ConsoleColor.Red);
                if (back > 0) Ui.News($"{Many(back, "picker")} came back to work", ConsoleColor.Green);
            }
            if (!ReferenceEquals(old.Down, s.Down))
            {
                int broke = Enumerable.Range(0, s.Machines).Count(m => s.IsDown(m) && !old.IsDown(m)), works = Enumerable.Range(0, s.Machines).Count(m => !s.IsDown(m) && old.IsDown(m));
                if (broke > 0) Ui.News($"{Many(broke, "packing machine")} broke. Other machines took the orders", ConsoleColor.Red);
                if (works > 0) Ui.News($"{Many(works, "packing machine")} repaired", ConsoleColor.Green);
            }
            Moves(old, s);
            if (old.Speed > 0 != s.Speed > 0)
            {
                if (s.Speed > 0) Ui.News(old.Clock == 0 ? "The shift started. Pickers are leaving with their first trips" : "The shift goes on", ConsoleColor.Green);
                else if (Records.Count(s).Shipped == s.Orders.Length) Ui.News($"The shift is finished. All {s.Orders.Length:N0} orders are shipped", ConsoleColor.Green);
                else Ui.News("The shift is paused");
            }
        }
    }

    void Orders(State old, State s)
    {
        if (s.Orders.Length <= old.Orders.Length) return;
        var added = s.Orders[old.Orders.Length..];
        int rush = added.Count(o => o.Items[0] >= Rules.RaceItems);
        if (rush > 0) Ui.News($"{Many(rush, "rush order")} added to the plan", ConsoleColor.Green);
        foreach (var o in added.Where(o => o.Items[0] < Rules.RaceItems))
        {
            // The request id starts with the number of the laptop that sent it.
            var asked = s.Done.Except(old.Done).ToArray();
            bool one = asked.Length == 1 && int.TryParse(asked[0].Split('-')[0], out _);
            Ui.News(one ? $"{Cap(who(int.Parse(asked[0].Split('-')[0])))} got the last unit. The other laptops were refused"
                        : "The last unit was sold once. The other laptops were refused", ConsoleColor.Green);
        }
    }

    /// Departments that moved, told once for each pair of laptops.
    void Moves(State old, State s)
    {
        foreach (var g in Enum.GetValues<Dept>().Where(d => old.Hosts[(int)d] != s.Hosts[(int)d]).GroupBy(d => (from: old.Hosts[(int)d], to: s.Hosts[(int)d])))
        {
            string what = string.Join(" and ", g);
            Ui.News(alive(g.Key.from) ? $"{what} moved to {who(g.Key.to)}" : $"{Cap(who(g.Key.to))} took over {what} from {who(g.Key.from)}", ConsoleColor.Green);
        }
    }

    public void Search(bool searching, bool comparing)
    {
        lock (gate)
        {
            if (told is not { } s) return;
            if (comparing != compared) Ui.News(comparing ? "Speed test: one laptop works alone, then all laptops work together" : "The speed test is finished");
            else if (searching != searched && !comparing)
                Ui.News(searching ? "The search for shorter walking routes started" : $"The search ended: {Score(s)}", ConsoleColor.Green);
            compared = comparing; searched = searching;
        }
    }

    public void Link(int id, bool up) => Ui.News(up ? $"{Cap(who(id))} is connected" : $"{Cap(who(id))} lost connection", up ? ConsoleColor.Green : ConsoleColor.Red);

    public void Worker(int id, bool on) => Ui.News(on ? $"{Cap(who(id))} helps with the search again" : $"{Cap(who(id))} stopped helping with the search", on ? ConsoleColor.Green : ConsoleColor.Red);

    public void ZoneMoved(int from, int? to, bool dead) => Ui.News($"{Cap(who(from))} {(dead ? "left its search work unfinished" : "answered too slowly")}."
        + (to is { } n ? $" {Cap(who(n))} did it" : ""), ConsoleColor.Red, true);

    public static void Compared(List<(string name, Sched s, long moves)> rows)
    {
        foreach (var (name, s, moves) in rows)
            Ui.News($"   {name}: {(double)moves / Math.Max(1, rows[0].moves):F1}x the work, walking {s.Dist / 1000:F1} km");
    }
}
