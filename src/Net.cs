using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;

namespace WareSync;

public record Env(string T, int From, long Id, bool Reply, string? Err, JsonElement B);
public record Hello(int Id, string Key);

/// Full mesh of TCP connections, one per pair of laptops (the higher id dials the lower id).
/// Every message is a 4-byte length followed by JSON. Call = request and reply, Post = one way.
public class Mesh(ClusterCfg cfg, int me)
{
    sealed class Conn(TcpClient c)
    {
        public readonly TcpClient Client = c;
        public readonly Channel<byte[]> Out = Channel.CreateUnbounded<byte[]>();
        public long LastSeen = Environment.TickCount64;
        public void Close() { Out.Writer.TryComplete(); Client.Close(); }
    }

    public const int DeadAfterMs = 2500;
    readonly ConcurrentDictionary<int, Conn> conns = new();
    readonly ConcurrentDictionary<long, (int peer, TaskCompletionSource<JsonElement> tcs)> waiting = new();
    readonly Dictionary<string, (bool inline, Func<int, JsonElement, Task<object?>> run)> handlers = [];
    long nextId;
    public long BytesOut, MsgsOut;
    public volatile bool Cut;                       // simulates pulling the network cable
    public Action<int, bool> OnLink = (_, _) => { };

    /// inline handlers run in arrival order on the connection; others run in parallel.
    public void On<TReq>(string type, Func<int, TReq, Task<object?>> h, bool inline = false) =>
        handlers[type] = (inline, (from, b) => h(from, b.Deserialize<TReq>()!));

    public bool Alive(int id) => id == me ||
        (conns.TryGetValue(id, out var c) && Environment.TickCount64 - Interlocked.Read(ref c.LastSeen) < DeadAfterMs);
    public int AliveCount => cfg.Nodes.Count(n => Alive(n.Id));
    public bool Quorum => AliveCount > cfg.Nodes.Length / 2;

    public void Start()
    {
        var self = cfg.Nodes.First(n => n.Id == me);
        var listener = new TcpListener(IPAddress.Any, self.Port);
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var c = await listener.AcceptTcpClientAsync();
                if (Cut) { c.Close(); continue; }
                _ = Task.Run(() => Handshake(c, null));
            }
        });
        foreach (var n in cfg.Nodes.Where(n => n.Id < me)) _ = Task.Run(() => Dial(n));
        _ = Task.Run(async () =>                    // a dead Wi-Fi link never reports an error, so close it ourselves
        {
            while (true)
            {
                await Task.Delay(200);
                foreach (var (id, c) in conns) if (Cut || !Alive(id)) Drop(id, c);
            }
        });
    }

    async Task Dial(NodeCfg n)
    {
        while (true)
        {
            if (!Cut && !conns.ContainsKey(n.Id))
            {
                var c = new TcpClient();
                try
                {
                    using var limit = new CancellationTokenSource(2000);
                    await c.ConnectAsync(n.Host, n.Port, limit.Token);
                    await Handshake(c, n.Id);
                }
                catch { c.Close(); }
            }
            await Task.Delay(700);
        }
    }

    /// Both sides prove they belong to this cluster before anything else is accepted.
    async Task Handshake(TcpClient c, int? expected)
    {
        try
        {
            c.NoDelay = true;
            var s = c.GetStream();
            using var limit = new CancellationTokenSource(3000);
            await s.WriteAsync(Frame(JsonSerializer.SerializeToUtf8Bytes(new Hello(me, cfg.Key))), limit.Token);
            var hi = JsonSerializer.Deserialize<Hello>(await ReadFrame(s, 4096, limit.Token))!;
            if (hi.Key != cfg.Key || hi.Id == me || cfg.Nodes.All(n => n.Id != hi.Id) || (expected ?? hi.Id) != hi.Id)
            { c.Close(); return; }
            var conn = new Conn(c);
            if (conns.TryGetValue(hi.Id, out var old)) Drop(hi.Id, old);
            conns[hi.Id] = conn;
            _ = Task.Run(() => WriteLoop(conn));
            _ = Task.Run(() => ReadLoop(hi.Id, conn));
            OnLink(hi.Id, true);
        }
        catch { c.Close(); }
    }

    void Drop(int id, Conn c)
    {
        c.Close();
        if (!conns.TryRemove(new KeyValuePair<int, Conn>(id, c))) return;
        foreach (var (k, w) in waiting)
            if (w.peer == id && waiting.TryRemove(k, out _)) w.tcs.TrySetException(new IOException($"laptop {id} disconnected"));
        OnLink(id, false);
    }

    async Task WriteLoop(Conn c)
    {
        try
        {
            var s = c.Client.GetStream();
            await foreach (var f in c.Out.Reader.ReadAllAsync())
            {
                await s.WriteAsync(f);
                Interlocked.Add(ref BytesOut, f.Length); Interlocked.Increment(ref MsgsOut);
            }
        }
        catch { c.Client.Close(); }
    }

    async Task ReadLoop(int peer, Conn c)
    {
        try
        {
            var s = c.Client.GetStream();
            while (true)
            {
                var e = JsonSerializer.Deserialize<Env>(await ReadFrame(s, 64 << 20, default))!;
                Interlocked.Exchange(ref c.LastSeen, Environment.TickCount64);
                if (e.Reply)
                {
                    if (!waiting.TryRemove(e.Id, out var w)) continue;
                    if (e.Err != null) w.tcs.TrySetException(new InvalidOperationException(e.Err)); else w.tcs.TrySetResult(e.B);
                }
                else if (handlers.TryGetValue(e.T, out var h))
                {
                    if (h.inline) await Serve(peer, e, h.run); else _ = Task.Run(() => Serve(peer, e, h.run));
                }
            }
        }
        catch { Drop(peer, c); }
    }

    async Task Serve(int peer, Env e, Func<int, JsonElement, Task<object?>> run)
    {
        object? r = null; string? err = null;
        try { r = await run(peer, e.B); } catch (Exception x) { err = x.Message; }
        if (e.Id != 0) Send(peer, new Env(e.T, me, e.Id, true, err, JsonSerializer.SerializeToElement(r)));
    }

    bool Send(int peer, Env e) =>
        conns.TryGetValue(peer, out var c) && c.Out.Writer.TryWrite(Frame(JsonSerializer.SerializeToUtf8Bytes(e)));

    public void Post(int peer, string type, object body)
    {
        var b = JsonSerializer.SerializeToElement(body);
        if (peer == me) _ = Task.Run(() => handlers[type].run(me, b));
        else Send(peer, new Env(type, me, 0, false, null, b));
    }

    public async Task<T> Call<T>(int peer, string type, object body, int timeoutMs = 2000)
    {
        var b = JsonSerializer.SerializeToElement(body);
        if (peer == me) return JsonSerializer.SerializeToElement(await handlers[type].run(me, b)).Deserialize<T>()!;
        long id = Interlocked.Increment(ref nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        waiting[id] = (peer, tcs);
        try
        {
            if (!Send(peer, new Env(type, me, id, false, null, b))) throw new IOException($"laptop {peer} is not connected");
            return (await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs))).Deserialize<T>()!;
        }
        catch (TimeoutException) { throw new IOException($"laptop {peer} did not answer '{type}' in time"); }
        finally { waiting.TryRemove(id, out _); }
    }

    static byte[] Frame(byte[] body)
    {
        var f = new byte[body.Length + 4];
        BinaryPrimitives.WriteInt32BigEndian(f, body.Length);
        body.CopyTo(f, 4);
        return f;
    }

    static async Task<byte[]> ReadFrame(NetworkStream s, int max, CancellationToken ct)
    {
        var h = new byte[4];
        await s.ReadExactlyAsync(h, ct);
        int n = BinaryPrimitives.ReadInt32BigEndian(h);
        if (n < 0 || n > max) throw new InvalidDataException("bad frame");
        var b = new byte[n];
        await s.ReadExactlyAsync(b, ct);
        return b;
    }
}
