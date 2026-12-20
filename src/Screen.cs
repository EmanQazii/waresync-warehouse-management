using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace WareSync;

/// The full-screen view with the numbered menu. It runs on its own thread and only reads data.
public class Screen(Node node)
{
    /// Owner = the department that may do this. null = it concerns only this laptop.
    sealed record Item(Dept? Owner, string Key, string Label, string Command, string? Ask = null, int Default = 0);

    readonly StringBuilder input = new();
    Item? asking;                                   // a menu item that still needs a number
    /// An open result page. Pages lie on top of each other: Esc goes back to the one before.
    sealed class Open(Func<State?> plan, Func<State?, Page> build, Func<int, Open?>? pick, string ask)
    {
        State? shown; Page? page;
        public int Top;
        public readonly Func<int, Open?>? Pick = pick;
        public readonly string Ask = ask;
        public Page Now()
        {
            var s = plan();
            if (page == null || !ReferenceEquals(s, shown)) { page = build(s); shown = s; }   // built again only after a change
            return page;
        }
    }

    readonly Stack<Open> open = new();
    int room = 10;                                  // table rows that fit on the screen
    bool help;
    string? confirm;                                // a command that waits for y
    string hint = "";

    [DllImport("kernel32.dll")] static extern nint GetStdHandle(int n);
    [DllImport("kernel32.dll")] static extern bool GetConsoleMode(nint h, out uint mode);
    [DllImport("kernel32.dll")] static extern bool SetConsoleMode(nint h, uint mode);

    /// Every laptop has its own numbers from 1: first its home departments, then the laptop itself, then the
    /// departments that can move here. A number never changes, so nobody presses something else by mistake.
    static Item[] Items(View v)
    {
        Item[] all =
        [
            new(Dept.Orders, "", "Send rush orders", "rush", "How many rush orders", 20),
            new(Dept.Orders, "", "Race for last unit", "race"),
            new(Dept.Orders, "", "Show order status", "show 0"),
            new(Dept.Inventory, "", "Show stock", "show 1"),
            new(Dept.Picking, "", "Start search", "start"),
            new(Dept.Picking, "", "Stop search", "stop"),
            new(Dept.Picking, "", "Compare speed", "compare", "Seconds for each run", 10),
            new(Dept.Picking, "", "Start again", "reset"),
            v.Plan is { Speed: > 0 } ? new(Dept.Picking, "", "Pause the shift", "pause")
                : new(Dept.Picking, "", v.Plan is { Clock: > 0 } ? "Continue the shift" : "Start the shift", "shift", "Warehouse seconds in one real second", 30),
            new(Dept.Picking, "", "Pickers go absent", "absent", "How many pickers", 4),
            new(Dept.Picking, "", "Pickers come back", "present"),
            new(Dept.Picking, "", "Show picker trips", "show 2"),
            new(Dept.Picking, "", "Change coordinator", "handover", "Which laptop takes over", 2),
            new(Dept.Routing, "", "Show routes", "show 3"),
            new(Dept.Packing, "", "Break machines", "break", "How many packing machines break", 4),
            new(Dept.Packing, "", "Repair machines", "repair"),
            new(Dept.Packing, "", "Show machines", "show 4"),
            new(Dept.Dispatch, "", "Show trucks", "show 5"),
            v.WorkerOn ? new(null, "", "Stop the worker", "worker off") : new(null, "", "Start the worker", "worker on"),
            v.Slow ? new(null, "", "Normal speed", "slow 0") : new(null, "", "Make worker slow", "slow 3000"),
            v.Cut ? new(null, "", "Reconnect", "reconnect") : new(null, "", "Disconnect", "disconnect"),
            new(null, "", "Saved plans", "saved"),
            new(null, "", "Check the plan", "check"),
            new(null, "", "Help", "help")
        ];
        return [.. all.OrderBy(i => i.Owner == null ? 1 : v.Home.Contains(i.Owner.Value) ? 0 : 2).Select((i, n) => i with { Key = $"{n + 1}" }), new(null, "0", "Quit", "quit")];
    }

    static bool Mine(View v, Dept? d) => d == null || (!v.Alone && v.Coordinator != 0 && v.Plan != null && v.Plan.Hosts[(int)d] == v.Me);

    /// The menu shows the departments that run here, so it changes when a department moves.
    static List<(string title, Item[] items)> Menu(View v)
    {
        var mine = Items(v).Where(i => Mine(v, i.Owner)).ToArray();
        var menu = new List<(string, Item[])>();
        Departments(i => v.Home.Contains(i));
        var local = mine.Where(i => i.Owner == null).ToArray();
        menu.Add(("THIS LAPTOP", local[..3])); menu.Add(("OTHER", local[3..]));
        Departments(i => !v.Home.Contains(i));
        return menu;

        void Departments(Func<Dept, bool> side)
        {
            var here = mine.Where(i => i.Owner is { } d && side(d)).ToArray();
            var picking = here.Where(i => i.Owner == Dept.Picking).ToArray();
            if (picking.Length > 0)
            {
                menu.Add(("PICKING: SEARCH", picking[..4]));
                Item[] rest = [.. picking[4..], .. here.Where(i => i.Owner == Dept.Routing)];
                menu.Add((rest.Any(i => i.Owner == Dept.Routing) ? "PICKING, ROUTING" : "PICKING: PLAN", rest));
                here = here.Except(picking).Except(rest).ToArray();
            }
            if (here.Length > 0) menu.Add((string.Join(", ", here.Select(i => Ui.Name(i.Owner!.Value)).Distinct()), here));
        }
    }

    public void Run()
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (OperatingSystem.IsWindows())
        {
            var h = GetStdHandle(-11);
            if (GetConsoleMode(h, out uint m)) SetConsoleMode(h, m | 4);     // colours and cursor codes
            try
            {
                int w = Math.Min(120, Console.LargestWindowWidth), l = Math.Min(40, Console.LargestWindowHeight);
                if (Console.WindowWidth < w || Console.WindowHeight < l)
                    Console.SetWindowSize(Math.Max(w, Console.WindowWidth), Math.Max(l, Console.WindowHeight));
            }
            catch { }                                                        // not every terminal can be resized
        }
        Console.TreatControlCAsInput = true;                                 // Ctrl+C must not end the demo
        var outp = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false), 1 << 16);
        outp.Write("\x1b[?1049h"); outp.Flush();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { outp.Write("\x1b[0m\x1b[?1049l\x1b[?25h"); outp.Flush(); } catch { } };
        long drawn = 0; (int, int) size = default;
        while (true)
        {
            while (Console.KeyAvailable) { Key(Console.ReadKey(true)); Ui.Dirty = true; }
            long now = Environment.TickCount64;
            if ((Ui.Dirty && now - drawn > 60) || now - drawn > 400)
            {
                Ui.Dirty = false; drawn = now;
                var s = (Console.WindowWidth, Console.WindowHeight);
                if (s != size) { outp.Write("\x1b[2J"); size = s; }
                outp.Write(Frame(node.Look(), s.WindowWidth, s.WindowHeight)); outp.Flush();
            }
            Thread.Sleep(20);
        }
    }

    // ---------------------------------------------------------------- keyboard
    void Key(ConsoleKeyInfo k)
    {
        if (help) { help = false; return; }
        hint = "";
        if (open.Count > 0 && Browse(k)) return;
        if (k.Key == ConsoleKey.Escape) { input.Clear(); asking = null; confirm = null; }
        else if (k.Key == ConsoleKey.Backspace) { if (input.Length > 0) input.Length--; }
        else if (k.Key == ConsoleKey.Enter) { var t = input.ToString().Trim().ToLowerInvariant(); input.Clear(); Enter(t); }
        else if (!char.IsControl(k.KeyChar) && input.Length < 40) input.Append(k.KeyChar);
    }

    /// Keys on a result page.
    bool Browse(ConsoleKeyInfo k)
    {
        var p = open.Peek();
        switch (k.Key)
        {
            case ConsoleKey.UpArrow: p.Top--; break;
            case ConsoleKey.DownArrow: p.Top++; break;
            case ConsoleKey.PageUp: p.Top -= room; break;
            case ConsoleKey.PageDown: p.Top += room; break;
            case ConsoleKey.Home: p.Top = 0; break;
            case ConsoleKey.End: p.Top = int.MaxValue / 2; break;
            case ConsoleKey.Escape when input.Length == 0: open.Pop(); break;
            default: return false;
        }
        return true;
    }

    void Show(Dept d, Func<State?> plan, string of) => open.Push(new(plan, s =>
        {
            if (s == null) return new("NO PLAN YET", ["Wait until the laptops are connected."], "", []);
            var p = Pages.Of(d, s);
            return p with { Title = p.Title + of };
        }, null, d switch { Dept.Orders => "order", Dept.Inventory => "item", Dept.Packing => "machine", Dept.Dispatch => "truck", _ => "picker" }));

    void ShowCheck(Func<State?> plan) => open.Push(new(plan, s => s == null ? new("NO PLAN YET", ["Wait until the laptops are connected."], "", []) : Pages.Check(s), null, ""));

    void ShowSaved()
    {
        var saved = node.Saved.History();
        open.Push(new(() => null, _ => Pages.History(saved), n =>
        {
            if (n < 1 || n > saved.Count) return null;
            var (at, s) = saved[n - 1];
            return new(() => s, _ => Pages.SavedPlan(at, s), m =>
            {
                if (m is < 1 or > 7) return null;
                if (m == 7) ShowCheck(() => s); else Show(Pages.All[m - 1].dept, () => s, $", saved on {at:dd MMM HH:mm}");
                return open.Pop();
            }, "department");
        }, "plan"));
    }

    void Enter(string t)
    {
        if (open.Count > 0)
        {
            if (t.Length == 0) return;
            var p = open.Peek(); int at = -1;
            if (int.TryParse(t, out int n))
            {
                if (p.Pick != null) { if (p.Pick(n) is { } next) { open.Push(next); return; } }
                else if ((at = p.Now().Rows.FindIndex(r => r.Key == n)) >= 0) { p.Top = at; return; }
            }
            hint = $"There is no {(p.Ask == "" ? "entry" : p.Ask)} '{t}' here.";
            return;
        }
        if (confirm is { } c)
        {
            confirm = null;
            if (t is not ("y" or "yes")) return;
            if (c == "quit") Environment.Exit(0);
            _ = Task.Run(() => node.Run(c));
            return;
        }
        if (asking is { } a)
        {
            int n = a.Default;
            if (t.Length > 0 && (!int.TryParse(t, out n) || n < 1)) { hint = $"'{t}' is not a number. Type a number, or Esc to cancel."; return; }
            asking = null;
            Do($"{a.Command} {n}");
            return;
        }
        if (t.Length == 0) return;
        var v = node.Look();
        var item = Items(v).FirstOrDefault(i => i.Key == t);
        if (item != null && !Mine(v, item.Owner))
            hint = v.Alone || v.Plan == null || v.Coordinator == 0 ? "The departments are not working at the moment."
                : $"Only the {Ui.Name(item.Owner!.Value)} department can do this. It runs on laptop {v.Plan.Hosts[(int)item.Owner]}.";
        else if (item != null && item.Ask != null) asking = item;
        else if (item != null) Do(item.Command);
        else if (char.IsDigit(t[0])) hint = $"There is no menu number {t}.";
        else Do(t);                                                          // typed commands still work
    }

    void Do(string command)
    {
        if (command == "help") help = true;
        else if (command.StartsWith("show ")) Show(Pages.All[command[5] - '0'].dept, () => node.Look().Plan, "");
        else if (command == "check") ShowCheck(() => node.Look().Plan);
        else if (command == "saved") ShowSaved();
        else if (command is "quit" or "reset") confirm = command;
        else _ = Task.Run(() => node.Run(command));
    }

    // ---------------------------------------------------------------- drawing
    /// Green for good and red for problems. Everything else stays plain.
    static string C(ConsoleColor c, string s) => c switch
    {
        ConsoleColor.Green => $"\x1b[32m{s}\x1b[0m",
        ConsoleColor.Red => $"\x1b[91m{s}\x1b[0m",
        _ => s
    };
    /// Departments and laptops have their own colours. A laptop has the colour of its two home
    /// departments, so a department that has moved shows up in a different colour.
    static string Tint(ConsoleColor c, string s) => c switch
    {
        ConsoleColor.Cyan => $"\x1b[96m{s}\x1b[0m",
        ConsoleColor.Magenta => $"\x1b[38;5;213m{s}\x1b[0m",
        ConsoleColor.Yellow => $"\x1b[93m{s}\x1b[0m",
        _ => s
    };
    static ConsoleColor LaptopColour(int id) => ((id - 1) % 3) switch { 0 => ConsoleColor.Cyan, 1 => ConsoleColor.Magenta, _ => ConsoleColor.Yellow };

    static readonly Regex names = new(@"laptop (\d)( \(\w+\))|\b(ORDERS|INVENTORY|PICKING|ROUTING|PACKING|DISPATCH|Orders|Inventory|Picking|Routing|Packing|Dispatch)\b");

    /// Writes a text in one colour, with the laptops and departments in it in their own colours.
    static string Paint(ConsoleColor c, string s)
    {
        var b = new StringBuilder(); int at = 0;
        foreach (Match m in names.Matches(s))
        {
            b.Append(C(c, s[at..m.Index]));
            b.Append(Tint(m.Groups[1].Success ? LaptopColour(int.Parse(m.Groups[1].Value)) : Ui.Colour(m.Value.ToUpperInvariant()), m.Value));
            at = m.Index + m.Length;
        }
        return b.Append(C(c, s[at..])).ToString();
    }

    static string Fit(string s, int n) => n <= 0 ? "" : s.Length > n ? s[..Math.Max(0, n - 3)] + "..." : s.PadRight(n);
    static string Rule(string title, int w) => $"--- {title} " + new string('-', Math.Max(0, w - title.Length - 5));

    string Frame(View v, int w, int h)
    {
        w = Math.Max(40, w - 1);
        var (events, latest) = Ui.Snapshot();
        var top = new List<string>();
        var bottom = new List<string>();

        string left = $"WareSync - Laptop {v.Me} ({v.Name})" + (v.Alone ? " - CUT OFF" : v.Coordinator == v.Me ? " - COORDINATOR" : "");
        top.Add(Tint(LaptopColour(v.Me), Fit(left, w - 8)) + $"{DateTime.Now:HH:mm:ss}");

        if (open.Count > 0) return Draw(top, PageLines(open.Peek(), w, h), w, h);
        if (help) top.AddRange(HelpPage(v, w));
        else
        {
            top.Add(Rule(v.Alone ? "LAPTOPS (last known, this laptop is cut off)" : "LAPTOPS", w));
            top.Add(C(ConsoleColor.DarkGray, "   " + Fit("Laptop", 22) + Fit("Status", 12) + Fit("Zone worker", 18) + "Departments running there"));
            foreach (var l in v.Laptops)
                top.Add("   " + Tint(LaptopColour(l.Id), Fit($"{l.Id} {l.Name}{(l.Me ? " (this one)" : "")}", 22))
                    + C(l.Online ? ConsoleColor.Green : ConsoleColor.Red, Fit(l.Online ? "online" : "LOST", 12))
                    + C(l.Worker is "working" ? ConsoleColor.Green : ConsoleColor.Yellow, Fit(l.Worker, 18))
                    + Paint(ConsoleColor.Gray, Fit(l.Departments + (l.Coordinator ? "  [coordinator]" : ""), w - 55)));

            top.Add(Rule("PLAN", w));
            if (v.Plan is { } s)
            {
                top.Add("   " + C(v.StatusColour, Fit(v.Status, 34)) + C(ConsoleColor.DarkGray, "Plan version ") + Fit($"{s.Plan}", 9)
                    + C(ConsoleColor.DarkGray, "Orders ") + Fit($"{s.Orders.Length:N0}", 9) + C(ConsoleColor.DarkGray, "Pickers ")
                    + $"{s.Absent.Count(a => !a)}" + (s.Absent.Any(a => a) ? C(ConsoleColor.Yellow, $" ({s.Absent.Count(a => a)} absent)") : ""));
                top.Add($"   Walking:     {Fit($"{s.Sched.Dist / 1000:F1} km", 12)}(started at {s.Base.Dist / 1000:F1} km)");
                top.Add($"   Late orders: {Fit($"{s.Sched.LateOrders}", 12)}(started at {s.Base.LateOrders})"
                    + (s.Down.Any(d => d) ? C(ConsoleColor.Red, $"   {s.Down.Count(d => d)} of {s.Machines} packing machines broken") : ""));
                top.Add("   " + Fit($"Data:        {s.Source}", w - 3));
                top.Add("   " + Fit($"Saved here:  {v.Saved}", w - 3));
            }
            else top.Add("   " + C(v.StatusColour, v.Status));
            if (v.Plan is { } n && v.Progress is { } g)
            {
                top.Add("   " + Fit($"Shift clock: {Records.T(n.Clock)}", 27) + (n.Speed > 0 && !v.Alone ? C(ConsoleColor.Green, $"running, {n.Speed}x real time") : n.Clock == 0 ? "not started" : "stopped")
                    + $"     Clock updates: {n.Ticks:N0}     Trucks left: {g.TrucksGone} of {g.Trucks}");
                top.Add($"   Orders:      waiting {g.Waiting:N0} > picking {g.Picking:N0} > packing {g.Packing:N0} > packed {g.Packed:N0} > shipped " + C(ConsoleColor.Green, $"{g.Shipped:N0}"));
            }

            top.Add(Rule("WORKING ON THIS LAPTOP", w));
            foreach (var d in v.Here.Append("WORKER"))
            {
                var e = latest.GetValueOrDefault(d);
                bool fresh = e != null && DateTime.Now - e.At < TimeSpan.FromSeconds(3);
                top.Add("   " + Tint(Ui.Colour(d), Fit(d, 11)) + C(fresh ? ConsoleColor.White : ConsoleColor.DarkGray, Fit(e?.Text ?? "waiting for work", w - 14)));
            }
        }

        var menu = Menu(v); int col = w / Math.Max(4, menu.Count);
        bottom.Add(Rule("MENU", w));
        bottom.Add(string.Concat(menu.Select(m => Paint(ConsoleColor.Gray, Fit(" " + m.title, col)))));
        for (int r = 0; r < menu.Max(m => m.items.Length); r++)
            bottom.Add(string.Concat(menu.Select(m => r < m.items.Length
                ? C(ConsoleColor.Yellow, $" {m.items[r].Key,2}. ") + Fit(m.items[r].Label, col - 5) : new string(' ', col))));
        string prompt = confirm == "quit" ? "Close WareSync on this laptop? Type y and press Enter: "
            : confirm != null ? "Throw away the plan on all laptops and start again? Type y and press Enter: "
            : asking != null ? $"{asking.Ask}? Press Enter for {asking.Default}, or type a number: "
            : "Type a menu number and press Enter: ";
        bottom.Add(C(ConsoleColor.Red, Fit(" " + hint, w)));
        string last = " " + C(ConsoleColor.White, prompt) + input;

        int space = h - top.Count - bottom.Count - 1;
        if (!help && space > 1)
        {
            top.Add(Rule("EVENTS (newest at the bottom)", w));
            var lines = events.TakeLast(space).SelectMany(e => EventLines(e, w)).ToList();
            top.AddRange(lines.TakeLast(space - 1));
        }
        return Draw(top, (bottom, last), w, h);
    }

    (List<string> bottom, string last) PageLines(Open o, int w, int h)
    {
        var p = o.Now(); var lines = new List<string> { Rule(p.Title, w) };
        lines.AddRange(p.Summary.Select(x => "   " + Paint(ConsoleColor.Gray, Fit(x, w - 3))));
        lines.Add(""); lines.Add(C(ConsoleColor.White, Fit(p.Head, w))); lines.Add(new string('-', w));
        room = Math.Max(1, h - lines.Count - 5);
        o.Top = Math.Clamp(o.Top, 0, Math.Max(0, p.Rows.Count - room));
        lines.AddRange(p.Rows.Skip(o.Top).Take(room).Select(r => C(r.Colour, Fit(r.Text, w))));
        while (lines.Count < h - 4) lines.Add("");
        lines.Add(new string('-', w));
        lines.Add(hint.Length > 0 ? C(ConsoleColor.Red, Fit(" " + hint, w)) : Fit(p.Rows.Count > room ? $" Rows {o.Top + 1:N0} to {o.Top + Math.Min(room, p.Rows.Count):N0} of {p.Rows.Count:N0}. Arrow keys, PgUp and PgDn scroll" : "", w));
        string ask = o.Pick != null ? $"Type the number of a {o.Ask} and press Enter, or Esc to go back: " : o.Ask != "" ? $"Type a number to jump to that {o.Ask}, or Esc to go back: " : "Press Esc to go back ";
        return (lines, " " + ask + input);
    }

    static string Draw(List<string> top, (List<string> lines, string last) b, int w, int h)
    {
        var bottom = b.lines; string last = b.last;
        while (top.Count < h - bottom.Count - 1) top.Add("");
        if (top.Count > h - bottom.Count - 1) top.RemoveRange(Math.Max(1, h - bottom.Count - 1), top.Count - Math.Max(1, h - bottom.Count - 1));

        var f = new StringBuilder("\x1b[?25l\x1b[H");
        foreach (var l in top.Concat(bottom)) f.Append(l).Append("\x1b[0m\x1b[K\r\n");
        return f.Append(last).Append("\x1b[0m\x1b[K\x1b[?25h").ToString();
    }

    static IEnumerable<string> EventLines(Entry e, int w)
    {
        if (e.Title) { yield return Fit($" [{e.Text}]", w); yield break; }
        string t = e.Text; bool first = true; int room = Math.Max(20, w - 23);
        while (first || t.Length > 0)
        {
            int cut = t.Length <= room ? t.Length : t.LastIndexOf(' ', room);
            if (cut <= 0) cut = Math.Min(room, t.Length);
            yield return (first ? C(ConsoleColor.DarkGray, $"   {e.At:HH:mm:ss} ") + Tint(Ui.Colour(e.Who), $"{e.Who,-10} ") : new string(' ', 23)) + Paint(e.Colour, t[..cut]);
            t = t[cut..].TrimStart(); first = false;
        }
    }

    static IEnumerable<string> HelpPage(View v, int w)
    {
        (string, string)[] rows =
        [
            ("THE DEPARTMENTS", ""),
            ("Orders", "checks every new order"),
            ("Inventory", "reserves stock, so one unit is never sold twice"),
            ("Picking", "the coordinator: shares out the work and owns the plan"),
            ("Routing", "measures the walking distance"),
            ("Packing", "owns the packing machines and settles clashes"),
            ("Dispatch", "groups finished orders onto trucks"),
            ("Zone worker", "improves the routes of its own group of pickers"),
            ("THE MENU OF THIS LAPTOP", ""),
        ];
        static string About(string command) => command.Split(' ')[0] switch
        {
            "start" => "every laptop improves the routes of other pickers, the results are put together",
            "stop" => "the plan stays as it is now",
            "compare" => "1 thread, then 1 laptop, then all laptops, from the same starting plan",
            "reset" => "the original orders and the simple starting plan, on all laptops",
            "shift" or "pause" => "the clock runs and the orders move. Started trips can no longer be changed",
            "absent" => "their orders move to the other pickers",
            "present" => "they get work again",
            "handover" => "another laptop takes over planning, the search menu goes with it",
            "rush" => "urgent orders travel through all the departments",
            "race" => "every laptop orders the same last unit, only one can get it",
            "break" => "their orders move to the machines that still work",
            "repair" => "all machines work again",
            "show" => "a table with the results. It is updated while you look",
            "worker" => "its zone goes to another laptop, its departments stay",
            "slow" => "answers 3 seconds late, so its answer is refused",
            "disconnect" or "reconnect" => "the departments and the zone move to the other laptops",
            "saved" => "the plans of earlier runs, with the results of every department",
            "check" => "is every rule of the warehouse kept?",
            _ => ""
        };
        yield return Rule("HELP (press any key to go back)", w);
        foreach (var (a, b) in rows)
            yield return b == "" ? C(ConsoleColor.Cyan, " " + a) : "   " + Tint(Ui.Colour(a.ToUpperInvariant()), Fit(a, 20)) + Fit(b, w - 23);
        foreach (var i in Items(v).Where(i => Mine(v, i.Owner) && i.Command is not ("help" or "quit")))
            yield return $"   {i.Key,2}. " + Tint(i.Owner is { } d ? Ui.Colour(Ui.Name(d)) : ConsoleColor.Gray, Fit(i.Label, 20)) + Fit(About(i.Command), w - 27);
        yield return "   Every message is also saved in the logs folder.";
    }
}
