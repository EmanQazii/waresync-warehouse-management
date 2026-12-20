namespace WareSync;

public record Entry(DateTime At, string Who, string Text, ConsoleColor Colour, bool Title);
public record LaptopRow(int Id, string Name, bool Me, bool Online, bool Coordinator, string Worker, string Departments);
public record View(int Me, string Name, int Coordinator, int Term, bool Alone, string Status, ConsoleColor StatusColour,
                   LaptopRow[] Laptops, string[] Here, State? Plan, bool WorkerOn, bool Slow, bool Cut, string Saved, Progress? Progress, Dept[] Home,
                   bool Searching, bool Repairing, bool Comparing);

/// Collects what the program has to say. Say = an event worth keeping. Live = routine progress,
/// shown only as the latest line of its department. Everything also goes to a log file.
/// Nothing here waits for the console, so selecting text in the window cannot stall the laptop.
public static class Ui
{
    static readonly object gate = new();
    static readonly List<Entry> events = [], news = [];
    static readonly Dictionary<string, Entry> latest = [];
    static StreamWriter? log;
    static string block = "";
    public static bool Screen;
    public static volatile bool Dirty = true;

    public static ConsoleColor Colour(string who) => who switch
    {
        "ORDERS" or "INVENTORY" => ConsoleColor.Cyan,
        "PICKING" or "ROUTING" => ConsoleColor.Magenta,
        "PACKING" or "DISPATCH" => ConsoleColor.Yellow,
        _ => ConsoleColor.Gray
    };

    public static string Name(Dept d) => d.ToString().ToUpperInvariant();

    public static void OpenLog(int me)
    {
        try
        {
            Directory.CreateDirectory("logs");
            log = new StreamWriter(new FileStream(Path.Combine("logs", $"laptop{me}.log"), FileMode.Create, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        }
        catch (IOException) { }                                              // no log is better than no demo
    }

    static void Write(string who, string text, ConsoleColor c)
    {
        try { log?.WriteLine($"{DateTime.Now:HH:mm:ss.f} {who,-10}{text}"); } catch (IOException) { log = null; }
        if (Screen) return;
        Console.ForegroundColor = ConsoleColor.DarkGray; Console.Write($"{DateTime.Now:HH:mm:ss.f} ");
        Console.ForegroundColor = Colour(who); Console.Write($"{who,-10}");
        Console.ForegroundColor = c; Console.WriteLine(text);
        Console.ResetColor();
    }

    public static void Say(string who, string text, ConsoleColor? c = null)
    {
        lock (gate)
        {
            var e = new Entry(DateTime.Now, who, text, c ?? ConsoleColor.Gray, false);
            events.Add(e); latest[who] = e;
            if (events.Count > 400) events.RemoveRange(0, 100);
            Write(who, text, e.Colour);
        }
        Dirty = true;
    }

    public static void Live(string who, string text)
    {
        lock (gate)
        {
            latest[who] = new Entry(DateTime.Now, who, text, ConsoleColor.Gray, false);
            Write(who, text, ConsoleColor.Gray);
        }
        Dirty = true;
    }

    /// Starts a titled group in the event list, unless the same group is still going on.
    public static void Block(string title)
    {
        lock (gate)
        {
            if (block == title && events.Count > 0 && DateTime.Now - events[^1].At < TimeSpan.FromSeconds(4)) return;
            block = title;
            events.Add(new Entry(DateTime.Now, "", title, ConsoleColor.White, true));
            Write("", $"---- {title} ----", ConsoleColor.White);
        }
        Dirty = true;
    }

    /// One plain sentence for the simple screen. With once = true it is not repeated within 20 seconds.
    public static void News(string text, ConsoleColor c = ConsoleColor.Gray, bool once = false)
    {
        lock (gate)
        {
            if (once && news.Any(e => e.Text == text && DateTime.Now - e.At < TimeSpan.FromSeconds(20))) return;
            news.Add(new Entry(DateTime.Now, "", text, c, false));
            if (news.Count > 200) news.RemoveRange(0, 100);
        }
        Dirty = true;
    }

    public static Entry[] LatestNews(int count)
    {
        lock (gate) return news.TakeLast(count).ToArray();
    }

    public static (Entry[] events, Dictionary<string, Entry> latest) Snapshot()
    {
        lock (gate) return (events.ToArray(), new(latest));
    }

    public static string Score(Sched s) => $"walking {s.Dist / 1000:F1} km, {s.LateOrders} late orders";

    /// The screen always shows who runs what, so this is only for the log and the plain mode.
    public static void Departments(State s, Func<int, string> who)
    {
        lock (gate)
            foreach (var g in Enum.GetValues<Dept>().GroupBy(d => s.Hosts[(int)d]).OrderBy(g => g.Key))
                Write("NODE", $"  {who(g.Key)} runs {string.Join(", ", g)}", ConsoleColor.Cyan);
    }

    public static void Table(int sec, Sched first, List<(string name, Sched s, long moves)> rows)
    {
        Block($"COMPARISON RESULT: {sec} seconds each, same starting plan");
        Say("", $"{"",-24}{"Walking",10}{"Late orders",14}{"Moves per second",20}{"Work done",12}", ConsoleColor.Cyan);
        Say("", $"{"Starting plan",-24}{first.Dist / 1000,7:F1} km{first.LateOrders,14}");
        foreach (var (n, s, m) in rows)
            Say("", $"{n,-24}{s.Dist / 1000,7:F1} km{s.LateOrders,14}{m,20:N0}{(double)m / Math.Max(1, rows[0].moves),11:F1}x", ConsoleColor.White);
    }
}
