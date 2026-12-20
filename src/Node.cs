using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;

namespace WareSync;

public record Heartbeat(int Term, bool Leader, int StateTerm, int Version, int Threads, bool Worker, bool Searching, bool Repairing, bool Comparing = false);
public record VoteReq(int Term, int StateTerm, int Version, bool Forced);
public record ZoneTask(long Id, int Round, int Term, int Version, int[] Pickers, int Threads, int Ms, double Until);
public record ZoneResult(long Id, int Round, SubResult[] Parts);
public record PriceReq(int Epoch, Delta Change);
public record OrderReq(string Req, int Origin, Order[] Orders, int Epoch);
public record OrderReply(int Accepted, int Rejected, string Note);
public record Command(string Name, int Arg, int[]? Machines = null);
public record Packed(int Term, int Version);

/// One laptop. It hosts whatever departments the cluster assigns to it, plus a zone worker.
public class Node(ClusterCfg cfg, int me, int threads, Dataset? data, bool goOn)
{
    readonly Store store = new(me);
    public Store Saved => store;
    readonly Mesh net = new(cfg, me);
    readonly object voteLock = new();
    readonly SemaphoreSlim commitLock = new(1), workLock = new(1);
    readonly ConcurrentDictionary<int, Heartbeat> beats = new();
    readonly ConcurrentDictionary<int, long> linkedAt = new(), benchedUntil = new();
    volatile State? state;
    volatile int term, votedTerm, leader;           // leader 0 = unknown
    long leaderSeen = Environment.TickCount64;
    volatile bool workerOn = true, searching, repairing, frozen, comparing, hadLeader;
    volatile int slowMs, compareSec, mismatches;
    int round, latestRound, latestTerm;
    long taskId = Random.Shared.NextInt64(1L << 40) << 12;

    bool IsLeader => leader == me;
    static long Now => Environment.TickCount64;
    NodeCfg Cfg(int id) => cfg.Nodes.First(n => n.Id == id);
    string Who(int id) => cfg.Nodes.FirstOrDefault(n => n.Id == id) is { } n ? $"laptop {id} ({n.Name})" : "nobody";
    int Home(Dept d) => cfg.Nodes.First(n => n.Departments.Contains(d)).Id;

    Story? teller;
    /// Plain sentences for the simple screen.
    Story Tell => teller ??= new(Who, net.Alive);

    // ---------------------------------------------------------------- start
    public void Start()
    {
        _ = Tell;
        Ui.Say("NODE", $"{Who(me)} listening on port {Cfg(me).Port} with {threads} search threads");
        Ui.Say("NODE", data != null ? $"data files found: {data.Orders.Length:N0} orders, {data.Items.Length:N0} items ({data.Source})"
                                    : "no data files on this laptop: if it starts the warehouse, orders are generated");
        var (plan, vote) = store.Load();
        state = goOn ? plan : null; term = Math.Max(vote.Term, plan?.Term ?? 0); votedTerm = vote.Voted;
        if (plan != null && !goOn) Ui.Say("NODE", "the plan of the last run is not loaded. A new run starts, or the running plan comes from the other laptops");
        else if (plan != null) Ui.Say("NODE", $"saved plan read: version {plan.Plan}, {plan.Orders.Length:N0} orders. The newest saved plan of the laptops is used", ConsoleColor.Green);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => store.SavePlan(state);
        net.OnLink = (id, up) =>
        {
            linkedAt[id] = Now;
            if (up || !net.Cut) Tell.Link(id, up);
            if (up)
            {
                Ui.Block("LAPTOPS CONNECTING");
                Ui.Say("NETWORK", $"connected to {Who(id)}", ConsoleColor.Green);
            }
            else
            {
                beats.TryRemove(id, out _);
                Ui.Block("LAPTOP LOST");
                Ui.Say("NETWORK", $"{Who(id)} is lost", ConsoleColor.Red);
            }
        };
        net.On<Heartbeat>("beat", OnBeat, true);
        net.On<VoteReq>("vote", OnVote, true);
        net.On<State>("full", OnFull, true);
        net.On<Delta>("commit", OnCommit, true);
        net.On<int>("needsync", (from, _) =>
        {
            if (IsLeader && state is { } s)
            {
                Ui.Say("PICKING", $"sending a full copy of the plan (version {s.Plan}) to {Who(from)}");
                net.Post(from, "full", s);
            }
            return Done(null);
        }, true);
        net.On<ZoneTask>("task", OnTask);
        net.On<ZoneResult>("result", OnResult, true);
        net.On<PriceReq>("packing", (_, q) => Done(Packing(q)));
        net.On<PriceReq>("routing", (_, q) => Done(Routing(q)));
        net.On<Packed>("dispatch", OnPacked);
        net.On<OrderReq>("order", OrderManagement);
        net.On<OrderReq>("reserve", (_, q) => Done(Inventory(q)));
        net.On<OrderReq>("plan", async (_, q) => await PlanOrders(q));
        net.On<Command>("cmd", async (from, c) => await LeaderCommand(from, c));
        net.On<int>("race", (from, item) =>
        {
            Ui.News($"Every laptop is ordering the last unit of {state?.Catalog.ElementAtOrDefault(item)?.Name ?? $"item {item}"}");
            _ = Submit([new Order(-1, [item], 0, 5)], $"last unit of item {item}");
            return Done(null);
        });
        net.On<int>("takeover", (_, _) => { _ = Elect(true); return Done(null); });
        net.Start();
        _ = Loop(300, SendBeat);
        _ = Loop(150, WatchLeader);
        _ = Loop(300, ManageDepartments);
        _ = Loop(100, Tick);
        _ = Task.Run(Planner);
        _ = Task.Run(() => Loop(1000, () =>
        {
            var s = state;
            store.SavePlan(s);
            if (net.Quorum && leader != 0 && !comparing) store.Export(s, searching || repairing || s?.Speed > 0);
            return Task.CompletedTask;
        }));
    }

    static Task<object?> Done(object? x) => Task.FromResult(x);

    static async Task Loop(int ms, Func<Task> body)
    {
        await Task.Yield();
        while (true)
        {
            try { await body(); } catch (Exception e) { Ui.Say("NODE", e.Message, ConsoleColor.DarkYellow); }
            await Task.Delay(ms);
        }
    }

    // ---------------------------------------------------------------- heartbeats and choosing the coordinator
    Task SendBeat()
    {
        var s = state;
        var hb = new Heartbeat(term, IsLeader, s?.Term ?? 0, s?.Version ?? 0, threads, workerOn, searching, repairing, comparing);
        beats[me] = hb;
        if (leader != 0 && (net.Quorum || state == null)) Tell.Search(searching, Comparing);
        foreach (var n in cfg.Nodes) if (n.Id != me) net.Post(n.Id, "beat", hb);
        return Task.CompletedTask;
    }

    Task<object?> OnBeat(int from, Heartbeat h)
    {
        if (beats.TryGetValue(from, out var before) && before.Worker != h.Worker) Tell.Worker(from, h.Worker);
        beats[from] = h;
        lock (voteLock)
        {
            if (h.Term > term)
            {
                if (IsLeader) StepDown($"{Who(from)} has the newer term {h.Term}");
                term = h.Term;
            }
            if (!h.Leader || h.Term < term) return Done(null);
            if (leader != from) Ui.Say("NODE", $"the coordinator is {Who(from)}, term {h.Term}", ConsoleColor.Cyan);
            leader = from; leaderSeen = Now; hadLeader = true; repairing = h.Repairing;
            searching = h.Searching;                                         // so a new coordinator carries on
        }
        var s = state;
        if (s == null || s.Term != h.StateTerm || s.Version != h.Version)
        {
            // Two wrong beats in a row: a commit was missed, ask for a full copy.
            if (++mismatches >= 2) { mismatches = -4; net.Post(from, "needsync", 0); }
        }
        else mismatches = 0;
        return Done(null);
    }

    void StepDown(string why)
    {
        leader = 0; leaderSeen = Now; frozen = false;
        Ui.Say("PICKING", $"stepping down as coordinator: {why}", ConsoleColor.Red);
    }

    async Task WatchLeader()
    {
        if (IsLeader)
        {
            if (!net.Quorum && !frozen)
            {
                frozen = true;
                Ui.Say("PICKING", $"only {net.AliveCount} of {cfg.Nodes.Length} laptops here, no majority: plan frozen at version {state?.Plan}, nothing new is accepted", ConsoleColor.Red);
            }
            else if (net.Quorum && frozen)
            {
                frozen = false;
                Ui.Say("PICKING", "a majority of laptops is connected again", ConsoleColor.Green);
            }
            return;
        }
        // The laptop that is home to Picking goes first at startup; later the timeout decides.
        // Cut off from the others: do not start an election the moment the network returns.
        if (!net.Quorum) { leaderSeen = Now; return; }
        // After a restart the laptop with the newest saved plan has to win, so the others do not even try.
        var mine = state;
        if (!hadLeader && beats.Values.Any(b => b.StateTerm > (mine?.Term ?? 0) || (b.StateTerm == (mine?.Term ?? 0) && b.Version > (mine?.Version ?? 0)))) return;
        int wait = !hadLeader && Home(Dept.Picking) == me ? 800 : mine == null ? 5000 + me * 500 : 2500 + me * 400;
        if (Now - Interlocked.Read(ref leaderSeen) > wait) await Elect(false);
    }

    async Task Elect(bool forced)
    {
        int t; State? s = state; bool first = !hadLeader;
        lock (voteLock)
        {
            if (IsLeader) return;
            t = ++term; votedTerm = t; leader = 0; leaderSeen = Now;
            store.SaveVote(new Vote(term, votedTerm));
        }
        Ui.Block("CHOOSING A COORDINATOR");
        Ui.Say("NODE", $"{(forced ? "taking over" : "no coordinator")}: asking for votes, term {t}", ConsoleColor.Yellow);
        var req = new VoteReq(t, s?.Term ?? 0, s?.Version ?? 0, forced);
        var asks = cfg.Nodes.Where(n => n.Id != me && net.Alive(n.Id)).Select(async n =>
        {
            try { return await net.Call<bool>(n.Id, "vote", req, 1000); } catch { return false; }
        });
        int votes = 1 + (await Task.WhenAll(asks)).Count(v => v);
        // Take the write lock before announcing ourselves, so nothing is planned on an old term.
        await commitLock.WaitAsync();
        try
        {
            lock (voteLock)
            {
                if (term != t || votes <= cfg.Nodes.Length / 2)
                {
                    if (term == t) leaderSeen = Now - Random.Shared.Next(1500);
                    return;
                }
                leader = me; hadLeader = true; repairing = false;
            }
            Ui.Say("PICKING", $"this laptop is now the coordinator ({votes} of {cfg.Nodes.Length} votes, term {t})", ConsoleColor.Green);
            s = state;
            if (s == null)
            {
                s = Rules.NewWarehouse(cfg, data);
                s = s with { Hosts = Enum.GetValues<Dept>().Select(Home).ToArray() };
                Ui.Say("PICKING", $"new warehouse from {s.Source}: {s.Orders.Length} orders, {s.Routes.Length} pickers, {s.Machines} packing machines");
                Ui.Say("PICKING", $"simple starting plan: {Ui.Score(s.Sched)}");
            }
            var hosts = (int[])s.Hosts.Clone(); var epochs = (int[])s.Epochs.Clone();
            Place(hosts, epochs, false);
            // After a complete restart nobody expects the clock to run. After a lost coordinator it simply goes on.
            if (first && s.Speed > 0) s = s with { Speed = 0 };
            var mine = s with { Term = t, Version = s.Version + 1, Hosts = hosts, Epochs = epochs };
            state = mine;
            AnnounceDepartments(s, mine);
            await Replicate("full", mine);
            Ui.Departments(mine, Who);
            if (mine.Clock > 0) Ui.Say("PICKING", $"the warehouse clock {(mine.Speed > 0 ? "goes on" : "is paused")} at {Records.T(mine.Clock)}");
        }
        finally { commitLock.Release(); }
    }

    /// A vote goes only to a laptop whose plan is at least as new as ours, once per term,
    /// and never while we can still hear a working coordinator.
    Task<object?> OnVote(int from, VoteReq q)
    {
        lock (voteLock)
        {
            var s = state; int st = s?.Term ?? 0, sv = s?.Version ?? 0;
            bool coordinatorFine = !q.Forced && (IsLeader ? net.Quorum : leader != 0 && leader != from && Now - leaderSeen < 1500);
            bool fresh = q.StateTerm > st || (q.StateTerm == st && q.Version >= sv);
            if (q.Term < term || q.Term <= votedTerm || coordinatorFine || !fresh) return Done(false);
            if (IsLeader) StepDown($"handing over to {Who(from)}");
            term = q.Term; votedTerm = q.Term; leader = 0; leaderSeen = Now;
            store.SaveVote(new Vote(term, votedTerm));                       // on disk before the vote is given
            return Done(true);
        }
    }

    // ---------------------------------------------------------------- replicated state: one writer, a copy everywhere
    Task<object?> OnFull(int from, State s)
    {
        if (s.Term < term) throw new InvalidOperationException("old term");
        var old = state;
        state = s; mismatches = 0;
        ForgetReserved(s.Done);
        if (old == null) Ui.Say("NODE", $"received a copy of the warehouse data, plan version {s.Plan}");
        else if (old.Term < s.Term && old.Version >= s.Version) Ui.Say("NODE", $"dropped my unconfirmed changes, now at plan version {s.Plan} of term {s.Term}", ConsoleColor.Yellow);
        else if (old.Plan != s.Plan || old.Clock != s.Clock)
            Ui.Say("NODE", (old.Plan != s.Plan ? $"caught up from plan version {old.Plan} to {s.Plan}" : $"caught up, plan version {s.Plan} is unchanged")
                + (old.Clock != s.Clock ? $", clock from {Records.T(old.Clock)} to {Records.T(s.Clock)}" : ""));
        AnnounceDepartments(old, s);
        return Done(true);
    }

    Task<object?> OnCommit(int from, Delta d)
    {
        var old = state;
        if (d.Term < term) throw new InvalidOperationException("old term");
        if (old == null || old.Term != d.Term || old.Version != d.Prev) throw new InvalidOperationException("needs a full copy");
        Install(old, d);
        return Done(true);
    }

    void Install(State old, Delta d)
    {
        var s = Rules.Apply(old, d);
        state = s;
        if (d.Req != null) ForgetReserved([d.Req]);
        AnnounceDepartments(old, s);
        if (old.Speed != s.Speed)
        {
            Ui.Block("WAREHOUSE CLOCK");
            Ui.Say("CLOCK", s.Speed > 0 ? $"running from {Records.T(s.Clock)}, {s.Speed} warehouse seconds pass in one real second. Started trips are fixed" : $"stopped at {Records.T(s.Clock)}", ConsoleColor.Green);
        }
        if (d.Clock != null) ShowProgress(s);
        else if (d.Routes != null && s.Hosts[(int)Dept.Packing] == me)
            net.Post(s.Hosts[(int)Dept.Dispatch], "dispatch", new Packed(s.Term, s.Version));
    }

    (State s, Progress p)? counted;

    /// Where the orders are now. Counted once for each plan version.
    Progress Count(State s)
    {
        if (counted is { } c && ReferenceEquals(c.s, s)) return c.p;
        var p = Records.Count(s);
        counted = (s, p);
        return p;
    }

    void ShowProgress(State s)
    {
        var p = Count(s);
        if (s.Hosts[(int)Dept.Orders] == me) Ui.Live("ORDERS", $"{p.Waiting:N0} orders wait for a picker, {p.Picking + p.Packing + p.Packed:N0} in work, {p.Shipped:N0} shipped");
        if (s.Hosts[(int)Dept.Packing] == me) Ui.Live("PACKING", $"{p.Packing:N0} orders at the machines, {p.Packed + p.Shipped:N0} packed, {p.Waiting + p.Picking:N0} still to come");
        if (s.Hosts[(int)Dept.Dispatch] == me) Ui.Live("DISPATCH", $"{p.TrucksGone} of {p.Trucks} trucks have left with {p.Shipped:N0} orders, {p.Packed:N0} packed orders wait for their truck");
    }

    void AnnounceDepartments(State? old, State s)
    {
        Tell.Plan(s);
        foreach (var d in Enum.GetValues<Dept>())
        {
            int was = old?.Hosts[(int)d] ?? 0, now = s.Hosts[(int)d];
            if (was == now || (now != me && was != me)) continue;
            Ui.Block(old == null ? "DEPARTMENTS STARTING" : "DEPARTMENTS MOVED");
            if (now == me) Ui.Say(Ui.Name(d), $"now runs on this laptop (ownership number {s.Epochs[(int)d]}), using its copy of the data", ConsoleColor.Green);
            else if (was == me) Ui.Say(Ui.Name(d), $"moved to {Who(now)}", ConsoleColor.Yellow);
        }
    }

    /// True once a majority of laptops hold the change, so losing any one laptop cannot lose it.
    async Task<bool> Replicate(string type, object body)
    {
        var left = cfg.Nodes.Where(n => n.Id != me && net.Alive(n.Id)).Select(async n =>
        {
            try { return await net.Call<bool>(n.Id, type, body, 2000); } catch { return false; }
        }).ToList();
        int copies = 1;
        while (copies <= cfg.Nodes.Length / 2 && left.Count > 0)
        {
            var t = await Task.WhenAny(left);
            left.Remove(t);
            if (await t) copies++;
        }
        return copies > cfg.Nodes.Length / 2;
    }

    /// The only place where a new plan version is created.
    async Task<State?> Commit(Func<State, Task<Delta?>> make)
    {
        await commitLock.WaitAsync();
        try
        {
            if (!IsLeader || state is not { } s || s.Term != term) throw new IOException("this laptop is not the coordinator");
            if (!net.Quorum) throw new IOException("no majority of laptops, the plan is frozen");
            var d = await make(s);
            if (d == null) return null;
            if ((Rules.CheckPast(s, d) ?? Rules.Check(Rules.Apply(s, d))) is { } bad) throw new InvalidOperationException("plan rejected: " + bad);
            lock (voteLock)
            {
                if (!IsLeader || s.Term != term) throw new IOException("the coordinator has changed");
                Install(s, d);
            }
            if (!await Replicate("commit", d)) throw new IOException("the change is not yet on a majority of laptops");
            return state;
        }
        finally { commitLock.Release(); }
    }

    // ---------------------------------------------------------------- the warehouse clock
    long lastTick;

    /// The coordinator moves the clock. Every step is a normal commit, so all laptops fix the same trips,
    /// and a new coordinator goes on from the last time that a majority knows.
    async Task Tick()
    {
        if (!IsLeader || !net.Quorum || state is not { Speed: > 0 } seen || seen.Term != term) { lastTick = Now; return; }
        if (Now - lastTick < 1000) return;
        State? after;
        try
        {
            after = await Commit(s =>
            {
                if (s.Speed == 0) return Task.FromResult<Delta?>(null);
                int step = (int)(s.Speed * Math.Min(Now - lastTick, 3000) / 1000);
                lastTick = Now;
                return Task.FromResult<Delta?>(new Delta(term, s.Version, "clock", s.Sched) { Clock = s.Clock + step });
            });
        }
        catch (IOException) { return; }                                      // a laptop was just lost: the clock waits
        if (after == null || Count(after).Shipped < after.Orders.Length) return;
        after = await Commit(s => Task.FromResult<Delta?>(s.Speed > 0 && Count(s).Shipped == s.Orders.Length ? new Delta(term, s.Version, "shift done", s.Sched) { Speed = 0 } : null));
        if (after == null) return;
        searching = false;
        Ui.Block("SHIFT FINISHED");
        Ui.Say("PICKING", $"all {after.Orders.Length:N0} orders are shipped: {Ui.Score(after.Sched)}", ConsoleColor.Green);
    }

    async Task<string> SetClock(int speed)
    {
        if (comparing || compareSec > 0) return "a comparison is running, try again when it is finished";
        if (speed > 0 && Count(state!).Shipped == state!.Orders.Length) return "every order is shipped already. Choose Start again for a new shift";
        var after = await Commit(s => Task.FromResult(s.Speed == speed ? null : new Delta(term, s.Version, "clock speed", s.Sched) { Speed = speed }));
        if (after == null) return "the clock is already in this state";
        if (speed > 0) { searching = true; await SendBeat(); }                                     // the plan is improved while the work goes on
        return speed > 0 ? "the shift is running, and the search improves the trips that have not started" : "the shift is paused";
    }

    // ---------------------------------------------------------------- departments move when their laptop is lost
    bool Place(int[] hosts, int[] epochs, bool goHome)
    {
        bool changed = false;
        foreach (var d in Enum.GetValues<Dept>())
        {
            int i = (int)d, to = hosts[i], home = Home(d);
            if (d == Dept.Picking) to = me;                                  // Picking is always the coordinator
            else if (!net.Alive(to))
                to = cfg.Nodes.Where(n => net.Alive(n.Id)).OrderBy(n => hosts.Count(h => h == n.Id)).ThenBy(n => n.Id).First().Id;
            else if (goHome && to != home && net.Alive(home) && Now - linkedAt.GetValueOrDefault(home) > 4000
                     && beats.TryGetValue(home, out var b) && b.Version > 0 && b.StateTerm == term) to = home;
            if (to == hosts[i]) continue;
            hosts[i] = to; epochs[i]++; changed = true;
        }
        return changed;
    }

    async Task ManageDepartments()
    {
        if (!IsLeader || !net.Quorum || state is not { } seen || seen.Term != term) return;
        if (!Place((int[])seen.Hosts.Clone(), (int[])seen.Epochs.Clone(), true)) return;
        var after = await Commit(s =>
        {
            var hosts = (int[])s.Hosts.Clone(); var epochs = (int[])s.Epochs.Clone();
            return Task.FromResult(Place(hosts, epochs, true)
                ? new Delta(term, s.Version, "departments moved", s.Sched) { Hosts = hosts, Epochs = epochs } : null);
        });
        if (after == null) return;
        Ui.Block("DEPARTMENTS MOVED");
        foreach (var d in Enum.GetValues<Dept>())
            if (after.Hosts[(int)d] != seen.Hosts[(int)d]) Ui.Say("PICKING", $"{Ui.Name(d)} moved from {Who(seen.Hosts[(int)d])} to {Who(after.Hosts[(int)d])}", ConsoleColor.Cyan);
        Ui.Departments(after, Who);
    }

    /// Every request to a department carries the ownership number, so a laptop that lost a
    /// department but does not know it yet can neither answer nor be asked for it.
    State Own(Dept d, int epoch)
    {
        if (state is not { } s || s.Hosts[(int)d] != me) throw new InvalidOperationException($"{Ui.Name(d)} is not on {Who(me)}");
        if (s.Epochs[(int)d] != epoch) throw new InvalidOperationException($"{Ui.Name(d)}: old ownership number {epoch} refused");
        return s;
    }

    // ---------------------------------------------------------------- Packing, Routing, Dispatch
    State Proposed(Dept d, PriceReq q)
    {
        var s = Own(d, q.Epoch);
        if (s.Term != q.Change.Term || s.Version != q.Change.Prev) throw new InvalidOperationException($"{Ui.Name(d)} has another plan version");
        return Rules.Apply(s, q.Change);
    }

    Sched Packing(PriceReq q)
    {
        var p = Proposed(Dept.Packing, q);
        var sc = Rules.Schedule(p, p.Routes, p.Mach, p.Orders);
        Ui.Live("PACKING", $"checked version {p.Plan}: {sc.Conflicts:N0} orders wanted a busy or broken machine, {sc.Moved:N0} moved to a free one, {sc.Conflicts - sc.Moved:N0} wait in line");
        return sc;
    }

    double Routing(PriceReq q)
    {
        var p = Proposed(Dept.Routing, q);
        double d = Rules.TotalDistance(p, p.Routes);
        Ui.Live("ROUTING", $"measured version {p.Plan}: {d / 1000:F1} km of walking");
        return d;
    }

    long dispatchShown;
    Task<object?> OnPacked(int from, Packed p)
    {
        if (state is { } s && s.Hosts[(int)Dept.Dispatch] == me && s.Term == p.Term && s.Speed == 0 && Now - dispatchShown > 1000)
        {
            dispatchShown = Now;
            var (trucks, n) = Rules.Shipments(s);
            Ui.Live("DISPATCH", $"{n:N0} orders on {trucks} trucks, {n - s.Sched.LateOrders:N0} on time, {s.Sched.LateOrders:N0} late");
        }
        return Done(null);
    }

    /// The coordinator asks Packing and Routing, wherever they run now, to check a change.
    async Task<Delta> Price(State s, Delta d)
    {
        var pack = net.Call<Sched>(s.Hosts[(int)Dept.Packing], "packing", new PriceReq(s.Epochs[(int)Dept.Packing], d));
        var dist = net.Call<double>(s.Hosts[(int)Dept.Routing], "routing", new PriceReq(s.Epochs[(int)Dept.Routing], d));
        await Task.WhenAll(pack, dist);
        var sc = pack.Result with { Dist = dist.Result };
        return d with { Sched = sc with { MachFix = [] }, Mach = [.. d.Mach ?? [], .. sc.MachFix] };
    }

    // ---------------------------------------------------------------- orders: Order Management -> Inventory -> Picking
    /// Runs on the laptop where the order was typed. The request id makes a retry safe: if a department
    /// moves in the middle, the same request is sent again and is never booked twice.
    async Task Submit(Order[] orders, string what)
    {
        Ui.Block(what.StartsWith("last unit") ? "RACE FOR THE LAST UNIT" : "NEW ORDERS");
        var req = new OrderReq($"{me}-{Guid.NewGuid():N}", me, orders, 0);
        for (int attempt = 1; attempt <= 25; attempt++)
        {
            try
            {
                var s = state ?? throw new IOException("no plan yet");
                var r = await net.Call<OrderReply>(s.Hosts[(int)Dept.Orders], "order", req with { Epoch = s.Epochs[(int)Dept.Orders] }, 12000);
                Ui.Say("CUSTOMER", $"{what}: {r.Accepted} accepted, {r.Rejected} refused. {r.Note}", r.Accepted > 0 ? ConsoleColor.Green : ConsoleColor.Red);
                if (r.Rejected > 0 && !what.StartsWith("last unit")) Ui.News($"{r.Rejected} of {orders.Length} rush orders refused: {r.Note.ToLowerInvariant()}", ConsoleColor.Red);
                return;
            }
            catch (Exception e) when (attempt > 1) { Ui.Live("CUSTOMER", $"attempt {attempt}: {e.Message}"); }
            catch (Exception e) { Ui.Say("CUSTOMER", $"{what}: {e.Message}. Trying again every second", ConsoleColor.DarkYellow); Ui.News("The order could not be sent yet. Trying again", ConsoleColor.Red); }
            await Task.Delay(1000);
        }
        Ui.Say("CUSTOMER", $"{what}: gave up, outcome unknown", ConsoleColor.Red);
        Ui.News("The order got no answer. Check the order status", ConsoleColor.Red);
    }

    async Task<object?> OrderManagement(int from, OrderReq q)
    {
        var s = Own(Dept.Orders, q.Epoch);
        if (q.Orders.Length is 0 or > 500 || q.Orders.Any(o => o.Items.Length is 0 or > Rules.MaxLines || o.Items.Any(i => i < 0 || i >= s.Stock.Length)))
            return new OrderReply(0, q.Orders.Length, "Not a valid order");
        Ui.Block(q.Orders.Any(o => o.Items[0] < Rules.RaceItems) ? "RACE FOR THE LAST UNIT" : "NEW ORDERS");
        Ui.Say("ORDERS", $"{q.Orders.Length} order(s) from {Who(q.Origin)} are valid, asking Inventory for stock");
        var ok = await net.Call<Order[]>(s.Hosts[(int)Dept.Inventory], "reserve", q with { Epoch = s.Epochs[(int)Dept.Inventory] });
        if (ok.Length == 0) return new OrderReply(0, q.Orders.Length, "Out of stock");
        int v = await net.Call<int>(leader, "plan", q with { Orders = ok }, 8000);
        return new OrderReply(ok.Length, q.Orders.Length - ok.Length, $"In plan version {v}");
    }

    readonly object stockLock = new();
    readonly Dictionary<string, (long at, Order[] orders)> reserved = [];

    void ForgetReserved(IEnumerable<string> done) { lock (stockLock) foreach (var r in done) reserved.Remove(r); }

    static Dictionary<int, int> Units(IEnumerable<Order> orders) =>
        orders.SelectMany(o => o.Items).GroupBy(i => i).ToDictionary(g => g.Key, g => g.Count());

    /// Only this laptop hands out stock, one request at a time, so two laptops cannot both get the last unit.
    Order[] Inventory(OrderReq q)
    {
        var ok = new List<Order>();
        lock (stockLock)
        {
            var s = Own(Dept.Inventory, q.Epoch);
            if (s.Done.Contains(q.Req)) return q.Orders;
            if (reserved.TryGetValue(q.Req, out var had)) return had.orders;
            foreach (var k in reserved.Where(r => Now - r.Value.at > 15000).Select(r => r.Key).ToList()) reserved.Remove(k);
            var held = Units(reserved.Values.SelectMany(r => r.orders));
            foreach (var o in q.Orders)
            {
                var need = Units([o]);
                if (need.Any(n => s.Stock[n.Key] - held.GetValueOrDefault(n.Key) < n.Value)) continue;
                foreach (var (i, n) in need) held[i] = held.GetValueOrDefault(i) + n;
                ok.Add(o);
            }
            if (ok.Count > 0) reserved[q.Req] = (Now, ok.ToArray());
        }
        Ui.Say("INVENTORY", $"{Who(q.Origin)}: stock reserved for {ok.Count} order(s), refused {q.Orders.Length - ok.Count}",
               ok.Count == q.Orders.Length ? null : ConsoleColor.Yellow);
        return ok.ToArray();
    }

    readonly object focusLock = new();
    readonly HashSet<int> focus = [];

    /// After a change the plan is valid but not yet good. A small change needs only a small search: the
    /// changed pickers and a few helpers. A change that touches many pickers starts the full search.
    void Improve(ICollection<int> changed)
    {
        lock (focusLock)
        {
            if (searching || comparing) return;                              // everything is being searched already
            focus.UnionWith(changed);
            if (focus.Count <= state!.Routes.Length / 4) return;
            focus.Clear();
            searching = true;
        }
        Ui.Say("PICKING", $"many pickers changed ({changed.Count}), so the whole plan is searched again");
    }

    async Task<object?> PlanOrders(OrderReq q)
    {
        var t = Stopwatch.StartNew(); ICollection<int> changed = [];
        var after = await Commit(async s =>
        {
            if (s.Done.Contains(q.Req))                                      // a retry of something already planned
                return await Replicate("full", s) ? null : throw new IOException("the order is not yet on a majority of laptops");
            var units = Units(q.Orders);
            if (units.Any(u => s.Stock[u.Key] < u.Value)) throw new InvalidOperationException("stock is no longer there");
            int n = s.Orders.Length;
            var add = q.Orders.Select((o, i) => o with { Id = n + i, Due = o.Due > s.Clock ? o.Due : s.Clock + s.Horizon / 4 }).ToArray();
            var view = s with { Orders = [.. s.Orders, .. add] };
            var routes = ZoneSearch.Insert(view, s.Routes, s.Absent, add.Select(o => o.Id));
            changed = routes.Keys;
            return await Price(s, new Delta(term, s.Version, "rush orders", s.Sched) { NewOrders = add, Routes = routes, Stock = units, Req = q.Req });
        });
        if (after != null)
        {
            Ui.Block(q.Orders.Any(o => o.Items[0] < Rules.RaceItems) ? "RACE FOR THE LAST UNIT" : "NEW ORDERS");
            Ui.Say("PICKING", $"{q.Orders.Length} order(s) placed with {changed.Count} of {after.Routes.Length} pickers in {t.ElapsedMilliseconds} ms, version {after.Plan}: {Ui.Score(after.Sched)}", ConsoleColor.Magenta);
            Improve(changed);
        }
        return state!.Plan;
    }

    async Task<string> SetAbsent(int count, bool back)
    {
        var t = Stopwatch.StartNew(); int[] who = []; ICollection<int> moved = [];
        var after = await Commit(async s =>
        {
            var absent = (bool[])s.Absent.Clone(); var routes = (int[][][])s.Routes.Clone();
            if (back)
            {
                who = Enumerable.Range(0, absent.Length).Where(p => absent[p]).ToArray();
                if (who.Length == 0) return null;
            }
            else
            {
                var present = Enumerable.Range(0, absent.Length).Where(p => !absent[p]).ToArray();
                Random.Shared.Shuffle(present);
                who = present.Take(Math.Clamp(count, 1, Math.Max(1, present.Length / 2))).ToArray();
                if (who.Length == present.Length) return null;               // somebody has to stay
            }
            var loose = new List<int>();
            foreach (int p in who)
            {
                absent[p] = !back;
                int kept = s.Begun[p].Length;                                // a started trip is finished first
                foreach (var trip in routes[p].Skip(kept)) for (int k = 0; k < trip.Length; k += 2) loose.Add(trip[k]);
                routes[p] = routes[p][..kept];
            }
            var changed = ZoneSearch.Insert(s, routes, absent, loose);
            foreach (int p in who) changed.TryAdd(p, routes[p]);
            moved = changed.Keys;
            return await Price(s, new Delta(term, s.Version, "pickers changed", s.Sched) { Absent = absent, Routes = changed });
        });
        if (after == null) return "no picker changed";
        if (back) searching = true;                                          // they have no work yet: share it out again
        var msg = $"{who.Length} picker(s) {(back ? "came back" : "absent")}, plan repaired in {t.ElapsedMilliseconds} ms, version {after.Plan}: {Ui.Score(after.Sched)}";
        Ui.Block(back ? "PICKERS CAME BACK" : "PICKERS ABSENT");
        Ui.Say("PICKING", msg, ConsoleColor.Magenta);
        Improve(moved);
        return msg;
    }

    // ---------------------------------------------------------------- zone worker
    async Task<object?> OnTask(int from, ZoneTask t)
    {
        if (!workerOn) return null;                                          // a stopped worker stays silent
        await workLock.WaitAsync();
        try
        {
            if (t.Term < latestTerm || (t.Term == latestTerm && t.Round < latestRound)) return null;
            latestTerm = t.Term; latestRound = t.Round;
            for (int i = 0; i < 20 && !(state is { } x && x.Term == t.Term && x.Version >= t.Version); i++) await Task.Delay(10);
            if (state is not { } s || s.Term != t.Term || s.Version < t.Version) return null;
            var w = Stopwatch.StartNew();
            // If the plan moved on by a version already, the coordinator would drop changed pickers anyway.
            if (s.Version != t.Version && t.Pickers.Any(p => s.PickerVer[p] > t.Version))
            {
                net.Post(from, "result", new ZoneResult(t.Id, t.Round, []));
                return null;
            }
            var parts = await Task.Factory.StartNew(() => ZoneSearch.RunParallel(s, t.Pickers, t.Threads, t.Ms, (int)t.Id, t.Until), TaskCreationOptions.LongRunning);
            if (slowMs > 0) await Task.Delay(slowMs);
            if (!workerOn) return null;
            Ui.Live("WORKER", $"round {t.Round}: {t.Pickers.Length} pickers on {parts.Length} thread(s), tried {parts.Sum(p => p.Tried):N0} moves, kept {parts.Sum(p => p.Kept):N0}");
            net.Post(from, "result", new ZoneResult(t.Id, t.Round, parts));
        }
        finally { workLock.Release(); }
        return null;
    }

    // ---------------------------------------------------------------- coordinator: planning rounds
    readonly Channel<(int from, ZoneResult r)> inbox = Channel.CreateUnbounded<(int, ZoneResult)>();
    readonly ConcurrentDictionary<long, byte> open = new();

    Task<object?> OnResult(int from, ZoneResult r)
    {
        if (open.ContainsKey(r.Id)) inbox.Writer.TryWrite((from, r));
        else
        {
            Ui.Block("LATE ANSWER");
            Ui.Say("PICKING", $"round {r.Round}: the answer of {Who(from)} came too late and was refused", ConsoleColor.Yellow);
            Ui.News($"A late answer from {Who(from)} was refused. The plan is safe", once: true);
        }
        return Done(null);
    }

    async Task Planner()
    {
        int quiet = 0;
        while (true)
        {
            if (!IsLeader || !net.Quorum || state is not { } s || s.Term != term) { await Task.Delay(100); continue; }
            try
            {
                if (compareSec > 0) { int sec = compareSec; compareSec = 0; comparing = true; try { await Compare(sec); } finally { comparing = false; } continue; }
                if (!searching)
                {
                    quiet = 0; bool small;
                    lock (focusLock) small = focus.Count > 0;
                    if (small) await SearchNearby(); else await Task.Delay(100);
                    continue;
                }
                if (s.Clock > 0 && Enumerable.Range(0, s.Routes.Length).All(p => s.Begun[p].Length == s.Routes[p].Length))
                {
                    searching = false;
                    Ui.Block("SEARCH FINISHED");
                    Ui.Say("PICKING", $"every trip has started, nothing is left to improve: {Ui.Score(s.Sched)}", ConsoleColor.Green);
                    continue;
                }
                double before = s.Sched.Score;
                await Round(null, 0, cfg.RoundMs);
                quiet = state!.Sched.Score > before * 0.9995 ? quiet + 1 : 0;
                if (quiet >= 15)
                {
                    searching = false;
                    Ui.Block("SEARCH FINISHED");
                    Ui.Say("PICKING", $"the plan has settled: {Ui.Score(state.Sched)}", ConsoleColor.Green);
                }
            }
            catch (Exception e)
            {
                runName = "live";
                Ui.Say("PICKING", $"round {round} dropped: {e.Message}. Plan version {state?.Plan} stays valid", ConsoleColor.Yellow);
                await Task.Delay(300);
            }
        }
    }

    /// The small search: only the changed pickers and the helpers who finish earliest, for a few short rounds.
    async Task SearchNearby()
    {
        var clock = Stopwatch.StartNew(); var all = new HashSet<int>(); int rounds = 0, quiet = 0, size = 0;
        double first = state!.Sched.Score;
        repairing = true;
        try
        {
            while (rounds < 10 && quiet < 3 && !searching && compareSec == 0 && IsLeader)
            {
                lock (focusLock) { if (focus.Count > 0) quiet = 0; all.UnionWith(focus); focus.Clear(); }
                var s = state!;
                var changed = all.Where(p => !s.Absent[p]).ToArray();
                if (changed.Length == 0) return;
                var helpers = Enumerable.Range(0, s.Routes.Length).Where(p => !s.Absent[p] && !all.Contains(p))
                    .OrderBy(p => Rules.Finish(s, p)).Take(Math.Max(12, changed.Length * 2) - changed.Length);
                int[] group = [.. changed, .. helpers];
                size = group.Length; rounds++;
                double before = s.Sched.Score;
                await Round(null, 0, 300, group);
                quiet = state!.Sched.Score > before * 0.9999 ? quiet + 1 : 0;
            }
        }
        finally { repairing = false; }
        if (searching || !IsLeader) return;
        Ui.Say("PICKING", $"small search done: {size} of {state!.Routes.Length} pickers, {rounds} short rounds, {clock.Elapsed.TotalSeconds:F1} s: {Ui.Score(state.Sched)}", ConsoleColor.Green);
    }

    /// Back to the plan of the first start, for a new demonstration. It is a new version like any other change.
    async Task<string> StartAgain()
    {
        if (comparing || compareSec > 0) return "a comparison is running, try again when it is finished";
        await commitLock.WaitAsync();
        try
        {
            if (!IsLeader || state is not { } s || s.Term != term) throw new IOException("this laptop is not the coordinator");
            if (!net.Quorum) throw new IOException("no majority of laptops, the plan is frozen");
            searching = false;
            lock (focusLock) focus.Clear();
            // Without data files on this laptop, the original orders are taken from the plan itself.
            var n = data != null || s.Source == Rules.Generated ? Rules.NewWarehouse(cfg, data) : Rules.StartAgain(s);
            int v = s.Version + 1;
            n = n with { Term = s.Term, Version = v, Plan = s.Plan + 1, Hosts = s.Hosts, Epochs = s.Epochs, Done = s.Done, PickerVer = n.PickerVer.Select(_ => v).ToArray() };
            lock (voteLock)
            {
                if (!IsLeader || s.Term != term) throw new IOException("the coordinator has changed");
                state = n;
            }
            Tell.Plan(n);
            Ui.Block("STARTED AGAIN");
            Ui.Say("PICKING", $"plan version {n.Plan} from {n.Source}, {n.Orders.Length:N0} orders: {Ui.Score(n.Sched)}", ConsoleColor.Cyan);
            if (!await Replicate("full", n)) throw new IOException("the change is not yet on a majority of laptops");
            return "the original orders and the simple starting plan are back";
        }
        finally { commitLock.Release(); }
    }

    bool CanWork(int id) => net.Alive(id) && beats.TryGetValue(id, out var b) && b.Worker && benchedUntil.GetValueOrDefault(id) < Now;

    async Task Round(int[]? only, int threadsEach, int ms, int[]? group = null)
    {
        var s = state!;
        var workers = cfg.Nodes.Select(n => n.Id).Where(id => (only == null || only.Contains(id)) && CanWork(id)).ToArray();
        if (workers.Length == 0) { await Task.Delay(300); return; }
        int r = Interlocked.Increment(ref round);
        var sw = Stopwatch.StartNew(); long bytes = Interlocked.Read(ref net.BytesOut);
        var threadsOf = workers.ToDictionary(id => id, id => threadsEach > 0 ? threadsEach : beats.TryGetValue(id, out var b) ? b.Threads : 1);

        // Shuffle every round so that zone borders move, and give bigger zones to laptops with more threads.
        var pickers = (group ?? Enumerable.Range(0, s.Routes.Length)).Where(p => !s.Absent[p]).ToArray();
        Random.Shared.Shuffle(pickers);
        var tasks = new Dictionary<long, (int node, ZoneTask t, long deadline)>();
        var results = new List<(int node, ZoneResult r)>();
        int total = threadsOf.Values.Sum(), given = 0, used = 0;
        void Give(int node, int[] zone, int time)
        {
            // While the clock runs, trips that could start before the answer is merged are not given away.
            var c = state!; double until = c.Clock + (c.Speed > 0 ? c.Speed * (time + 1200) / 1000.0 : 0);
            var t = new ZoneTask(Interlocked.Increment(ref taskId), r, s.Term, s.Version, zone, threadsOf[node], time, until);
            tasks[t.Id] = (node, t, Now + time + 900); open[t.Id] = 0;
            net.Post(node, "task", t);
        }
        foreach (int w in workers)
        {
            used += threadsOf[w];
            int end = (int)((long)pickers.Length * used / total);
            if (end > given) Give(w, pickers[given..end], ms);
            given = end;
        }
        while (tasks.Count > 0)
        {
            using (var tick = new CancellationTokenSource(50))
                try { await inbox.Reader.WaitToReadAsync(tick.Token); } catch (OperationCanceledException) { }
            while (inbox.Reader.TryRead(out var m))
                if (tasks.Remove(m.r.Id)) { open.TryRemove(m.r.Id, out _); results.Add(m); }
            foreach (var (id, x) in tasks.ToArray())
            {
                bool dead = !net.Alive(x.node) || !(beats.TryGetValue(x.node, out var b) && b.Worker);
                if (!dead && Now < x.deadline) continue;
                tasks.Remove(id); open.TryRemove(id, out _);
                benchedUntil[x.node] = Now + 4000;
                var next = workers.Where(CanWork).OrderBy(n => tasks.Values.Count(v => v.node == n)).ToArray();
                Ui.Block("ZONE MOVED");
                Ui.Say("PICKING", $"round {r}: the zone of {Who(x.node)} is unfinished ({(dead ? "worker lost" : "no answer in time")}), " +
                    (next.Length > 0 ? $"given to {Who(next[0])}" : "nobody left to take it"), ConsoleColor.Red);
                Tell.ZoneMoved(x.node, next.Length > 0 ? next[0] : null, dead);
                if (next.Length > 0) Give(next[0], x.t.Pickers, ms / 2);
            }
            if (!IsLeader)
            {
                foreach (var id in tasks.Keys) open.TryRemove(id, out _);
                throw new IOException("no longer the coordinator");
            }
        }
        long searchMs = sw.ElapsedMilliseconds;
        int clashes = 0; string verdict = "unchanged";
        var after = await Commit(async cur =>
        {
            // Optimistic check: if rush orders or absences changed a picker after the snapshot,
            // the part of the result that used the old routes is dropped, the rest is still good.
            var good = new List<(int node, SubResult p)>();
            foreach (var (node, res) in results) foreach (var p in res.Parts)
                {
                    if (p.Routes.Count == 0) continue;
                    if (p.Pickers.Any(k => cur.PickerVer[k] > s.Version || cur.Absent[k]) || p.Routes.Any(x => !Rules.KeepsStarted(cur, x.Key, x.Value))) { clashes++; continue; }
                    good.Add((node, p));
                }
            if (good.Count == 0) return null;
            Delta Merge(IEnumerable<SubResult> ps) => new(term, cur.Version, "round", cur.Sched)
            {
                Routes = ps.SelectMany(p => p.Routes).ToDictionary(k => k.Key, k => k.Value),
                Mach = ps.SelectMany(p => p.Mach).ToArray()
            };
            var all = await Price(cur, Merge(good.Select(g => g.p)));
            if (all.Sched.Score < cur.Sched.Score) { verdict = "improved"; return all; }
            foreach (var g in good.GroupBy(g => g.node))                     // together they clash at packing: try one laptop's part
            {
                var one = await Price(cur, Merge(g.Select(x => x.p)));
                if (one.Sched.Score < cur.Sched.Score) { verdict = $"improved by laptop {g.Key} only"; return one; }
            }
            verdict = "refused, not better after the packing check";
            return null;
        });
        var now = (after ?? state)!;
        Ui.Live("PICKING", $"round {r}: merged zones from laptops {string.Join(", ", results.Select(x => x.node).Distinct().Order())}, plan {verdict}" +
            $" (search {searchMs} ms, merge {sw.ElapsedMilliseconds - searchMs} ms, sent {(Interlocked.Read(ref net.BytesOut) - bytes) / 1024} KB)");
        if (clashes > 0)
        {
            Ui.Block("CONFLICT HANDLED");
            Ui.Say("PICKING", $"round {r}: the plan changed while workers were searching, {clashes} outdated result(s) dropped", ConsoleColor.Yellow);
            Ui.News("Conflict solved: search results made with the old plan were thrown away", once: true);
        }
        Record(r, results.Count, searchMs, sw.ElapsedMilliseconds - searchMs, results.Sum(x => x.r.Parts.Sum(p => p.Tried)), now.Sched);
    }

    // ---------------------------------------------------------------- comparison: same start, same time, more workers
    string runName = "live"; readonly Stopwatch runClock = Stopwatch.StartNew(); long runMoves;

    void Record(int r, int zones, long search, long merge, long moves, Sched sc)
    {
        runMoves += moves;
        try
        {
            Directory.CreateDirectory("runs");
            var f = Path.Combine("runs", $"rounds-laptop{me}.csv");
            if (!File.Exists(f)) File.AppendAllText(f, "run,seconds,round,zones,search_ms,merge_ms,moves,distance,lateness,score\n");
            File.AppendAllText(f, FormattableString.Invariant($"{runName},{runClock.Elapsed.TotalSeconds:F2},{r},{zones},{search},{merge},{moves},{sc.Dist:F0},{sc.Late:F0},{sc.Score:F0}\n"));
        }
        catch (IOException) { }                                              // the file is open in Excel: skip the line
    }

    bool warm;

    async Task Compare(int sec)
    {
        var all = cfg.Nodes.Select(n => n.Id).Where(CanWork).ToArray();
        if (!warm)                                                           // .NET code is slow at first, which would make the first run look bad
        {
            Ui.Block("COMPARING SPEED");
            Ui.Say("PICKING", "warming up for 5 s, this does not count");
            var w = Stopwatch.StartNew();
            while (w.ElapsedMilliseconds < 5000) await Round(all, 0, cfg.RoundMs);
            warm = true;
        }
        var runs = new List<(string name, int[] nodes, int thr)> { ("1 laptop 1 thread", [me], 1) };
        if (threads > 1) runs.Add(($"1 laptop {threads} threads", [me], threads));
        if (all.Length > 1) runs.Add(($"{all.Length} laptops {all.Sum(i => beats[i].Threads)} threads", all, 0));
        var rows = new List<(string, Sched, long)>();
        Sched first = null!; string stamp = DateTime.Now.ToString("HHmmss");
        foreach (var (name, nodes, thr) in runs)
        {
            var start = await Commit(async s =>
            {
                var g = Rules.Greedy(s.Orders.Length, s.Absent);
                return await Price(s, new Delta(term, s.Version, "reset", s.Sched)
                {
                    Routes = Enumerable.Range(0, g.Length).ToDictionary(p => p, p => g[p]),
                    Mach = s.Orders.SelectMany(o => new[] { o.Id, o.Id % s.Machines }).ToArray()
                });
            });
            first = start!.Sched;
            Ui.Block("COMPARING SPEED");
            Ui.Say("PICKING", $"{name}: searching for {sec} s from the starting plan ({Ui.Score(first)})", ConsoleColor.Cyan);
            runName = $"{stamp} {name}"; runMoves = 0; runClock.Restart();
            while (runClock.Elapsed.TotalSeconds < sec) await Round(nodes, thr, cfg.RoundMs);
            rows.Add((name, state!.Sched, (long)(runMoves / runClock.Elapsed.TotalSeconds)));
        }
        runName = "live"; runClock.Restart();
        Ui.Table(sec, first, rows);
        Story.Compared(rows);
    }

    // ---------------------------------------------------------------- commands
    /// Each command belongs to one department, and only the laptop that runs this department may give it.
    /// Commands that are not listed concern only the laptop itself.
    static readonly Dictionary<string, Dept> owners = new()
    {
        ["start"] = Dept.Picking, ["stop"] = Dept.Picking, ["compare"] = Dept.Picking, ["reset"] = Dept.Picking,
        ["absent"] = Dept.Picking, ["present"] = Dept.Picking, ["handover"] = Dept.Picking,
        ["shift"] = Dept.Picking, ["pause"] = Dept.Picking,
        ["rush"] = Dept.Orders, ["race"] = Dept.Orders,
        ["break"] = Dept.Packing, ["repair"] = Dept.Packing,
        ["trucks"] = Dept.Dispatch
    };

    static string NotYours(Dept d, string who) => $"only the {Ui.Name(d)} department can do this, and it runs on {who}";

    /// The packing department reports broken or repaired machines. The orders on them move at once.
    async Task<string> SetMachines(int[] broken, bool repair)
    {
        var t = Stopwatch.StartNew(); int[] who = []; int late = 0, orders = 0;
        var after = await Commit(async s =>
        {
            var down = Enumerable.Range(0, s.Machines).Select(s.IsDown).ToArray();
            who = repair ? Enumerable.Range(0, down.Length).Where(m => down[m]).ToArray()
                         : broken.Where(m => m >= 0 && m < down.Length && !down[m]).Distinct().Take(Math.Max(0, down.Count(d => !d) - 2)).ToArray();
            if (who.Length == 0) return null;                                // two machines always keep working
            foreach (int m in who) down[m] = !repair;
            late = s.Sched.LateOrders; orders = repair ? 0 : s.Orders.Count(o => s.PackAt[o.Id] < 0 && who.Contains(s.Mach[o.Id]));
            return await Price(s, new Delta(term, s.Version, "machines changed", s.Sched) { Down = down });
        });
        if (after == null) return "no machine changed";
        string list = string.Join(", ", who.Select(m => m + 1));
        var msg = $"machine(s) {list} {(repair ? "repaired" : $"broken, {orders:N0} orders moved to other machines")} in {t.ElapsedMilliseconds} ms, version {after.Plan}: {Ui.Score(after.Sched)}";
        Ui.Block(repair ? "MACHINES REPAIRED" : "MACHINES BROKEN");
        Ui.Say("PICKING", msg, ConsoleColor.Magenta);
        if (after.Sched.LateOrders > (repair ? 0 : late) && !searching)
        {
            searching = true;
            Ui.Say("PICKING", "there are late orders, so the whole plan is searched again");
        }
        return msg;
    }

    async Task<object?> LeaderCommand(int from, Command c)
    {
        if (!IsLeader || state is not { } now) throw new InvalidOperationException("the coordinator has just changed, try again");
        if (owners.TryGetValue(c.Name, out var dept) && now.Hosts[(int)dept] != from)
            throw new InvalidOperationException(NotYours(dept, Who(now.Hosts[(int)dept])));
        switch (c.Name)
        {
            // Tell the others at once: if this laptop is lost in the next moment, the new coordinator has to go on.
            case "start": searching = true; await SendBeat(); return "search started";
            case "stop": searching = false; lock (focusLock) focus.Clear(); await SendBeat(); return "search stopped";
            case "reset": return await StartAgain();
            case "absent": return await SetAbsent(c.Arg, false);
            case "present": return await SetAbsent(0, true);
            case "break": return await SetMachines(c.Machines ?? [], false);
            case "repair": return await SetMachines([], true);
            case "shift": return await SetClock(Math.Clamp(c.Arg, 1, 120));
            case "pause": return await SetClock(0);
            case "compare" when now.Clock > 0 || now.Speed > 0: return "the shift has started, and started trips cannot be taken back. Choose Start again first";
            case "compare": compareSec = Math.Clamp(c.Arg, 3, 120); return "comparison started, the result appears on the coordinator's screen";
            case "race":
                int item = Array.FindIndex(state!.Stock, 0, Rules.RaceItems, q => q == 1);
                if (item < 0) return "all single-unit items are sold";
                Ui.Block("RACE FOR THE LAST UNIT");
                Ui.Say("PICKING", $"every laptop now orders item {item} ({state.Catalog[item].Name}), and only 1 unit exists", ConsoleColor.Cyan);
                foreach (var n in cfg.Nodes) if (net.Alive(n.Id)) net.Post(n.Id, "race", item);
                return $"race for item {item} started";
            case "handover":
                if (c.Arg == me || cfg.Nodes.All(n => n.Id != c.Arg) || !net.Alive(c.Arg)) return "that laptop cannot take over";
                // Nothing new is saved while the other laptop takes over. Otherwise it could be one change behind and lose the vote.
                await commitLock.WaitAsync();
                try
                {
                    if (!IsLeader) return "that laptop cannot take over, the coordinator has just changed";
                    await net.Call<bool>(c.Arg, "full", state!, 3000);
                    net.Post(c.Arg, "takeover", 0);
                    for (int i = 0; i < 100 && IsLeader; i++) await Task.Delay(20);
                }
                finally { commitLock.Release(); }
                return $"asked {Who(c.Arg)} to take over";
            default: return "unknown command";
        }
    }

    /// The coordinator may compare while this laptop only sees it in the heartbeat.
    bool Comparing => comparing || (leader is var l && l != me && beats.TryGetValue(l, out var b) && b.Comparing);

    /// Everything the screen needs, read in one go.
    public View Look()
    {
        var s = state; int lead = leader; bool alone = !net.Quorum && s != null, compare = Comparing;
        string Runs(int id) => s == null ? "" : string.Join(", ", Enum.GetValues<Dept>().Where(d => s.Hosts[(int)d] == id));
        var rows = cfg.Nodes.Select(n =>
        {
            bool on = net.Alive(n.Id); beats.TryGetValue(n.Id, out var b);
            string worker = !on || b == null ? "-" : n.Id == me ? (!workerOn ? "stopped" : slowMs > 0 ? "slow" : "") : b.Worker ? "" : "stopped";
            if (worker == "") worker = alone ? "waiting" : searching || compare || repairing ? "working" : "ready";
            return new LaptopRow(n.Id, n.Name, n.Id == me, on, lead == n.Id, worker, Runs(n.Id));
        }).ToArray();
        var (text, colour) = alone ? ("FROZEN, no majority", ConsoleColor.Red)
            : s == null ? ("Waiting for the other laptops...", ConsoleColor.Yellow)
            : lead == 0 ? ("CHOOSING A COORDINATOR", ConsoleColor.Yellow)
            : compare ? ("COMPARING SPEED", ConsoleColor.Cyan)
            : searching ? ("SEARCHING for a better plan", ConsoleColor.Green) : repairing ? ("SMALL SEARCH, changed pickers", ConsoleColor.Green) : ("READY, search is not running", ConsoleColor.Gray);
        var here = s == null ? [] : Enum.GetValues<Dept>().Where(d => s.Hosts[(int)d] == me).Select(Ui.Name).ToArray();
        return new View(me, Cfg(me).Name, lead, term, alone, text, colour, rows, here, s, workerOn, slowMs > 0, net.Cut, store.Note, s == null ? null : Count(s), Cfg(me).Departments, searching, repairing, compare);
    }

    public async Task Run(string line)
    {
        var w = line.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (w.Length == 0) return;
        int arg = 0;
        // Typing over scrolling text can join two commands, such as "rush 10rush 10": refuse it, do not guess.
        if (w.Length > 2 || (w[0] is "rush" or "absent" or "compare" or "break" or "shift" or "slow" or "handover" && (w.Length != 2 || !int.TryParse(w[1], out arg) || arg < 0)))
        {
            Ui.Say("NODE", $"'{line.Trim()}' was not understood, nothing was done. Example: rush 10", ConsoleColor.Yellow);
            Ui.News($"'{line.Trim()}' was not understood. Nothing was done", ConsoleColor.Red);
            return;
        }
        try
        {
            if (owners.TryGetValue(w[0], out var dept))
            {
                if (leader == 0 || state is not { } cur) throw new IOException("no coordinator at the moment");
                if (!net.Quorum) throw new IOException("this laptop is cut off, so its departments do not work");
                if (cur.Hosts[(int)dept] != me) throw new InvalidOperationException(NotYours(dept, Who(cur.Hosts[(int)dept])));
            }
            switch (w[0])
            {
                case "quit": Environment.Exit(0); break;
                case "status":
                    Ui.Block("PLAN CHECK");
                    if (state is { } s)
                    {
                        Ui.Say("NODE", $"plan version {s.Plan}, {s.Orders.Length:N0} orders, {s.Absent.Count(a => a)} pickers absent: {Ui.Score(s.Sched)}");
                        var g = Count(s);
                        Ui.Say("NODE", $"clock {Records.T(s.Clock)} after {s.Ticks:N0} updates: {g.Waiting:N0} orders waiting, {g.Picking:N0} picking, {g.Packing:N0} packing, {g.Packed:N0} packed, {g.Shipped:N0} shipped");
                        bool ok = Rules.Check(s) is null;
                        Ui.Say("NODE", ok ? "VALID: every order planned once, no cart over 5 orders, no negative stock" : "NOT VALID: " + Rules.Check(s), ok ? ConsoleColor.Green : ConsoleColor.Red);
                        Ui.Departments(s, Who);
                    }
                    Ui.Say("NODE", $"term {term}, coordinator {Who(leader)}, {net.AliveCount} of {cfg.Nodes.Length} laptops online, this laptop sent {net.MsgsOut:N0} messages ({net.BytesOut / 1024:N0} KB)");
                    break;
                case "rush":
                    int h = state?.Horizon ?? 4000, count = Math.Clamp(arg, 1, 200); var r = Random.Shared;
                    await Submit(Enumerable.Range(0, count).Select(_ => Rules.RandomOrder(r, state?.Stock.Length ?? 800, -1, (state?.Clock ?? 0) + r.Next(h / 6, h / 3), 5)).ToArray(), $"{count} rush order(s)");
                    break;
                case "worker":
                    workerOn = !(w.Length > 1 && w[1] == "off");
                    Tell.Worker(me, workerOn);
                    Ui.Block("WORKER CHANGED");
                    Ui.Say("WORKER", workerOn ? "zone worker running" : "zone worker stopped, the departments here keep running", ConsoleColor.Yellow);
                    break;
                case "slow":
                    slowMs = Math.Clamp(arg, 0, 10000);
                    Ui.Block("WORKER CHANGED");
                    Ui.Say("WORKER", slowMs > 0 ? $"answers now come {slowMs / 1000.0:0.#} s late" : "normal speed again", ConsoleColor.Yellow);
                    Ui.News(slowMs > 0 ? $"This laptop now answers {slowMs / 1000.0:0.#} seconds late" : "This laptop works at normal speed again");
                    break;
                case "disconnect": net.Cut = true; Ui.Block("LAPTOP LOST"); Ui.Say("NETWORK", "this laptop is now cut off from the others", ConsoleColor.Red); Ui.News("This laptop is disconnected from the others", ConsoleColor.Red); break;
                case "reconnect": net.Cut = false; Ui.Block("LAPTOPS CONNECTING"); Ui.Say("NETWORK", "this laptop is joining again", ConsoleColor.Green); Ui.News("This laptop is connecting again"); break;
                case "trucks":
                    Ui.Block("TRUCKS");
                    foreach (var line2 in Records.TruckLines(state!)) Ui.Say("DISPATCH", line2);
                    break;
                case "break" or "repair":
                    int[] pick = [];
                    if (w[0] == "break")
                    {
                        var working = Enumerable.Range(0, state!.Machines).Where(m => !state.IsDown(m)).ToArray();
                        Random.Shared.Shuffle(working);
                        pick = working.Take(arg).Order().ToArray();
                    }
                    var told = await net.Call<string>(leader, "cmd", new Command(w[0], arg, pick), 10000);
                    Ui.Block(w[0] == "break" ? "MACHINES BROKEN" : "MACHINES REPAIRED");
                    Ui.Say("PACKING", told, ConsoleColor.Yellow);
                    Refused(told);
                    break;
                case "shift" or "pause" or "start" or "stop" or "absent" or "present" or "compare" or "race" or "handover" or "reset":
                    bool here = IsLeader;
                    var answer = await net.Call<string>(leader, "cmd", new Command(w[0], arg), 10000);
                    if (!here || w[0] is not ("absent" or "present")) Ui.Say("NODE", answer);   // the coordinator has already shown it
                    Refused(answer);
                    break;
                default: Ui.Say("NODE", $"'{line.Trim()}' is not a command", ConsoleColor.Yellow); Ui.News($"'{line.Trim()}' is not a command", ConsoleColor.Red); break;
            }
        }
        catch (Exception e) { Ui.Say("NODE", e.Message, ConsoleColor.Red); Ui.News("Not done: " + e.Message, ConsoleColor.Red); }
    }

    /// Answers that mean that nothing was done. What was done is told from the new plan.
    static readonly string[] refusals = ["a comparison is", "every order is shipped", "the clock is already", "no picker", "no machine", "the shift has started", "all single-unit", "that laptop cannot", "unknown"];
    static void Refused(string answer)
    {
        if (refusals.Any(answer.StartsWith)) Ui.News("Not done: " + answer, ConsoleColor.Red);
    }
}
