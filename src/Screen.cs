using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace WareSync;

/// The full-screen view with the numbered menu. It runs on its own thread and only reads data.
public class Screen(Node node)
{
    /// Owner = the department that may do this. null = it concerns only this laptop.
    sealed record Item(Dept? Owner, string Key, string Label, string Command, string? Ask = null, int Default = 0, bool More = false);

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
    enum Mode { Simple, More, Help, Technical }
    Mode mode;
    string? confirm;                                // a command that waits for y
    string hint = "";

    [DllImport("kernel32.dll")] static extern nint GetStdHandle(int n);
    [DllImport("kernel32.dll")] static extern bool GetConsoleMode(nint h, out uint mode);
    [DllImport("kernel32.dll")] static extern bool SetConsoleMode(nint h, uint mode);

    /// Every laptop has its own numbers from 1: the main actions of its home departments, More, the actions on the
    /// More page, and last the departments that can move here. A number never changes, so nobody presses something else by mistake.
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
            v.Plan is { Speed: > 0 } ? new(Dept.Picking, "", "Pause the shift", "pause")
                : new(Dept.Picking, "", v.Plan is { Clock: > 0 } ? "Continue the shift" : "Start the shift", "shift", "Warehouse seconds in one real second", 30),
            new(Dept.Picking, "", "Pickers go absent", "absent", "How many pickers", 4),
            new(Dept.Picking, "", "Pickers come back", "present"),
            new(Dept.Picking, "", "Compare speed", "compare", "Seconds for each run", 10),
            new(Dept.Packing, "", "Break machines", "break", "How many packing machines break", 4),
            new(Dept.Packing, "", "Repair machines", "repair"),
            new(Dept.Packing, "", "Show machines", "show 4"),
            new(Dept.Dispatch, "", "Show trucks", "show 5"),
            new(Dept.Picking, "", "Start again", "reset", More: true),
            new(Dept.Picking, "", "Show picker trips", "show 2", More: true),
            new(Dept.Routing, "", "Show routes", "show 3", More: true),
            new(Dept.Picking, "", "Change coordinator", "handover", "Which laptop takes over", 2, true),
            v.Cut ? new(null, "", "Reconnect", "reconnect", More: true) : new(null, "", "Disconnect", "disconnect", More: true),
            v.WorkerOn ? new(null, "", "Stop the worker", "worker off", More: true) : new(null, "", "Start the worker", "worker on", More: true),
            v.Slow ? new(null, "", "Normal speed", "slow 0", More: true) : new(null, "", "Make worker slow", "slow 3000", More: true),
            new(null, "", "Technical details", "technical", More: true),
            new(null, "", "Saved plans", "saved", More: true),
            new(null, "", "Check the plan", "check", More: true),
            new(null, "", "Help", "help", More: true)
        ];
        bool Home(Item i) => i.Owner == null || v.Home.Contains(i.Owner.Value);
        Item[] order = [.. all.Where(i => Home(i) && !i.More), new(null, "", "More...", "more"), .. all.Where(i => Home(i) && i.More), .. all.Where(i => !Home(i))];
        return [.. order.Select((i, n) => i with { Key = $"{n + 1}" }), new(null, "0", "Quit", "quit")];
    }

    static bool Mine(View v, Dept? d) => d == null || (!v.Alone && v.Coordinator != 0 && v.Plan != null && v.Plan.Hosts[(int)d] == v.Me);

    /// The main actions in four columns. Departments that were taken over get their own rows.
    static List<string> Menu(View v, int w)
    {
        int col = Math.Max(20, (w - 1) / 4), across = Math.Max(1, (w - 1) / col);
        var mine = Items(v).Where(i => (!i.More || i.Command == "reconnect") && Mine(v, i.Owner)).ToArray();
        var lines = new List<string>();
        Rows(mine.Where(i => i.Owner == null || v.Home.Contains(i.Owner.Value)));
        var moved = mine.Where(i => i.Owner is { } d && !v.Home.Contains(d)).ToArray();
        if (moved.Length > 0) lines.Add(" Taken over:");
        Rows(moved);
        return lines;

        void Rows(IEnumerable<Item> items)
        {
            foreach (var row in items.Chunk(across))
                lines.Add(" " + string.Concat(row.Select(i => Tint(i.Owner is { } d ? Ui.Colour(Ui.Name(d)) : ConsoleColor.Gray, $"{i.Key,2}") + " " + Fit(i.Label, col - 3))));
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
        if (mode == Mode.Help) { mode = Mode.Simple; return; }
        hint = "";
        if (open.Count > 0 && Browse(k)) return;
        if (k.Key == ConsoleKey.Escape && input.Length == 0 && asking == null && confirm == null) mode = Mode.Simple;
        else if (k.Key == ConsoleKey.Escape) { input.Clear(); asking = null; confirm = null; }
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
        if (mode == Mode.More) mode = Mode.Simple;                           // the choice is made, show what happens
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
        if (command == "help") mode = Mode.Help;
        else if (command == "more") mode = Mode.More;
        else if (command == "technical") mode = Mode.Technical;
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

    static readonly Regex names = new(@"[Ll]aptop (\d)( \(\w+\))|\b(ORDERS|INVENTORY|PICKING|ROUTING|PACKING|DISPATCH|Orders|Inventory|Picking|Routing|Packing|Dispatch)\b");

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
        if (mode == Mode.Simple) { top.Clear(); Simple(v, w, top); }
        else if (mode == Mode.Help) top.AddRange(HelpPage(v, w));
        else if (mode == Mode.More) top.AddRange(MorePage(v, w));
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

        bottom.Add(new string('-', w));
        if (mode is Mode.Simple or Mode.Technical) bottom.AddRange(Menu(v, w));
        string prompt = confirm == "quit" ? "Close WareSync on this laptop? Type y and press Enter: "
            : confirm != null ? "Throw away the plan on all laptops and start again? Type y and press Enter: "
            : asking != null ? $"{asking.Ask}? Press Enter for {asking.Default}, or type a number: "
            : mode == Mode.Help ? "Press any key to go back "
            : mode == Mode.Simple ? "Type a number and press Enter: " : "Type a number and press Enter, or Esc to go back: ";
        bottom.Add(C(ConsoleColor.Red, Fit(" " + hint, w)));
        string last = " " + C(ConsoleColor.White, prompt) + input;

        int space = h - top.Count - bottom.Count - 1;
        if (mode == Mode.Simple && space > 1)
        {
            top.Add(" WHAT HAPPENED" + (space > 8 ? "                     (newest at the bottom)" : ""));
            top.AddRange(Ui.LatestNews(Math.Min(space - 1, 12)).Select(e => $" {e.At:HH:mm:ss}  " + Paint(e.Colour, Fit(e.Text, w - 11))));
        }
        else if (mode == Mode.Technical && space > 1)
        {
            top.Add(Rule("EVENTS (newest at the bottom)", w));
            var lines = events.TakeLast(space).SelectMany(e => EventLines(e, w)).ToList();
            top.AddRange(lines.TakeLast(space - 1));
        }
        return Draw(top, (bottom, last), w, h);
    }

    /// What is happening now, in one sentence, and what can be done next.
    static (string text, ConsoleColor colour) Now(View v)
    {
        int busy = v.Laptops.Count(l => l.Worker is "working" or "slow");
        string team = busy == 1 ? "1 laptop is" : $"{busy} laptops are";
        if (v.Cut) return ("This laptop is disconnected. The other two go on without it.", ConsoleColor.Red);
        if (v.Alone) return ("The other laptops cannot be reached. The plan is kept safe and cannot change.", ConsoleColor.Red);
        if (v.Plan is not { } s) return ("Waiting for the other laptops.", ConsoleColor.Yellow);
        if (v.Coordinator == 0) return ("The coordinator is lost. The laptops are choosing a new one.", ConsoleColor.Yellow);
        if (v.Comparing) return ("Speed test: the same work with one laptop, then with all laptops.", ConsoleColor.Green);
        if (v.Searching) return (s.Speed > 0 ? $"The shift is running, and {team} improving the trips that have not left."
            : $"{team} searching for shorter walking routes{(busy > 1 ? " together" : "")}.", ConsoleColor.Green);
        if (v.Repairing) return ("Fitting the last change into the plan.", ConsoleColor.Green);
        if (s.Speed > 0) return ("The shift is running. Orders are picked, packed and shipped.", ConsoleColor.Green);
        if (v.Progress is { } g && g.Shipped == s.Orders.Length) return ("The shift is finished. Every order is shipped.", ConsoleColor.Green);
        if (s.Clock > 0) return ("The shift is paused.", ConsoleColor.Yellow);
        string where = $" on laptop {v.Coordinator}.";
        return (s.Sched.Dist < s.Base.Dist * 0.95 ? "The plan is ready. Next: Start the shift" + where : "The orders are loaded. Next: Start search" + where, ConsoleColor.Gray);
    }

    static void Simple(View v, int w, List<string> top)
    {
        string mine = v.Alone ? "" : string.Join(", ", v.Here.Select(d => d[..1] + d[1..].ToLowerInvariant()));
        top.Add(Tint(LaptopColour(v.Me), $" WareSync     Laptop {v.Me} ({v.Name})") + "     " + Paint(ConsoleColor.Gray, Fit(mine, w - 37 - v.Name.Length)) + $"{DateTime.Now:HH:mm}");
        top.Add(new string('-', w));
        var (text, colour) = Now(v);
        top.Add(" NOW:  " + C(colour, Fit(text, w - 7)));
        top.Add("");

        int col = (w - 11) / v.Laptops.Length;
        top.Add(" LAPTOPS   " + string.Concat(v.Laptops.Select(l =>
        {
            string name = $"{l.Id} {l.Name}  ", state = v.Alone ? (l.Me ? "CUT OFF" : "NO CONTACT") : !l.Online ? "LOST" : l.Worker == "-" ? "ONLINE" : l.Worker.ToUpperInvariant();
            return Tint(LaptopColour(l.Id), name) + C(state is "LOST" or "CUT OFF" or "STOPPED" or "SLOW" ? ConsoleColor.Red : state == "WORKING" ? ConsoleColor.Green : ConsoleColor.Gray, Fit(state, col - name.Length));
        })));
        if (!v.Alone) top.Add(new string(' ', 11) + string.Concat(v.Laptops.Select(l => Paint(ConsoleColor.Gray, Fit(l.Online ? l.Departments : "", col)))));
        top.Add("");
        if (v.Plan is not { } s) return;

        double was = s.Base.Dist / 1000, now = s.Sched.Dist / 1000; int less = was > 0 ? (int)Math.Round(100 - now / was * 100) : 0;
        string before = $"{was:F1} km", late = $"{s.Base.LateOrders:N0} orders";
        bool same = before == $"{now:F1} km";
        top.Add($" WALKING   {Fit(before, 12)}" + (same ? "" : $"->  {Fit($"{now:F1} km", 12)}" + (less > 0 ? C(ConsoleColor.Green, $"{less}% shorter") : "")));
        top.Add($" LATE      {Fit(late, 12)}" + (s.Base.LateOrders == s.Sched.LateOrders ? "" : "->  " + C(s.Sched.LateOrders == 0 ? ConsoleColor.Green : ConsoleColor.Red, $"{s.Sched.LateOrders:N0} orders")));
        if (v.Progress is { } g)
        {
            top.Add(" SHIFT     " + (s.Clock == 0 && s.Speed == 0 ? "Not started" : $"{Fit(Records.T(s.Clock), 12)}{(s.Speed > 0 && !v.Alone ? "running" : g.Shipped == s.Orders.Length ? "finished" : "stopped")}"));
            if (s.Clock > 0 || s.Speed > 0)
            {
                int done = (int)(20L * g.Shipped / Math.Max(1, s.Orders.Length));
                top.Add($" ORDERS    waiting {g.Waiting:N0} > picking {g.Picking:N0} > packing {g.Packing:N0} > packed {g.Packed:N0} > shipped {g.Shipped:N0}   [" + C(ConsoleColor.Green, new string('#', done)) + new string('.', 20 - done) + "]");
            }
        }
        int absent = s.Absent.Count(a => a), down = s.Down.Count(d => d);
        if (absent + down > 0) top.Add(" PROBLEMS  " + C(ConsoleColor.Red, string.Join(", ", new[] { absent > 0 ? $"{absent} of {s.Absent.Length} pickers absent" : "", down > 0 ? $"{down} of {s.Machines} packing machines broken" : "" }.Where(x => x != ""))));
        top.Add("");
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

    static IEnumerable<string> MorePage(View v, int w)
    {
        yield return Rule("MORE", w);
        foreach (var i in Items(v).Where(i => i.More && Mine(v, i.Owner))) yield return Line(i, w);
    }

    static string Line(Item i, int w) => $"   {i.Key,2}  " + Tint(i.Owner is { } d ? Ui.Colour(Ui.Name(d)) : ConsoleColor.Gray, Fit(i.Label, 20)) + Fit(About(i.Command), w - 27);

    static string About(string command) => command.Split(' ')[0] switch
    {
        "start" => "every laptop improves the routes of other pickers, the results are put together",
        "stop" => "the plan stays as it is now",
        "compare" => "1 thread, then 1 laptop, then all laptops, from the same starting plan",
        "reset" => "the original orders and the simple starting plan, on all laptops",
        "shift" or "pause" => "the clock runs and the orders move. Started trips can no longer be changed",
        "absent" => "their orders move to the other pickers",
        "present" => "they get work again",
        "handover" => "another laptop takes over planning and gets the search menu",
        "rush" => "urgent orders travel through all the departments",
        "race" => "every laptop orders the same last unit, only one can get it",
        "break" => "their orders move to the machines that still work",
        "repair" => "all machines work again",
        "show" => "a table with the results. It is updated while you look",
        "worker" => "this laptop stops searching and another one does its part. Its departments stay",
        "slow" => "answers 3 seconds late, so its answer is refused",
        "disconnect" or "reconnect" => "tries a lost connection: the departments of this laptop move to the other two",
        "saved" => "the plans of earlier runs, with the results of every department",
        "more" => "disconnect, stop the worker, technical details, saved plans and so on",
        "technical" => "rounds, zones, threads, votes, plan versions and data sent",
        "check" => "is every rule of the warehouse kept?",
        _ => ""
    };

    static IEnumerable<string> HelpPage(View v, int w)
    {
        (string, string)[] rows =
        [
            ("THE SCREEN", ""),
            ("NOW", "what the system is doing at this moment, or what to press next"),
            ("LAPTOPS", "WORKING = searching, READY = nothing to do, LOST = no connection. Below: its departments"),
            ("WALKING", "the walking distance of all pickers: first plan -> plan now"),
            ("LATE", "orders that miss their deadline: first plan -> plan now"),
            ("SHIFT", "the warehouse clock. It runs faster than real time"),
            ("WHAT HAPPENED", "one sentence for each event"),
            ("THE DEPARTMENTS", ""),
            ("Orders", "checks every new order"),
            ("Inventory", "reserves stock, so one unit is never sold twice"),
            ("Picking", "the coordinator: shares out the work and owns the plan"),
            ("Routing", "measures the walking distance"),
            ("Packing", "owns the packing machines and settles clashes"),
            ("Dispatch", "groups finished orders onto trucks"),
            ("THE MENU OF THIS LAPTOP", ""),
        ];
        yield return Rule("HELP", w);
        foreach (var (a, b) in rows)
            yield return b == "" ? C(ConsoleColor.Cyan, " " + a) : "   " + Tint(Ui.Colour(a.ToUpperInvariant()), Fit(a, 20)) + Fit(b, w - 23);
        foreach (var i in Items(v).Where(i => !i.More && Mine(v, i.Owner) && i.Command != "quit")) yield return Line(i, w);
        yield return "   Every message is also saved in the logs folder.";
    }
}
