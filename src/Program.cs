using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using WareSync;

// WareSync <laptop id> [--config cluster.json] [--threads n] [--plain] [--continue] [--script "5:start;12:rush 20"]
string? Opt(string n) { int i = Array.IndexOf(args, n); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }

ThreadPool.SetMinThreads(32, 32);
var file = Opt("--config") ?? "cluster.json";
if (args.Length == 0 || !int.TryParse(args[0], out int me) || !File.Exists(file))
{
    Console.WriteLine("Usage: WareSync <laptop id> [--config cluster.json] [--threads n] [--continue]");
    Console.WriteLine($"Config file '{file}' {(File.Exists(file) ? "found" : "NOT found")}. Addresses of this laptop:");
    foreach (var a in Dns.GetHostAddresses(Dns.GetHostName()).Where(a => a.AddressFamily == AddressFamily.InterNetwork))
        Console.WriteLine("  " + a);
    return;
}
var json = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
json.Converters.Add(new JsonStringEnumConverter());
var cfg = JsonSerializer.Deserialize<ClusterCfg>(File.ReadAllText(file), json)!;
if (cfg.Nodes.All(n => n.Id != me)) { Console.WriteLine($"Laptop {me} is not in {file}"); return; }
Dataset? data;
try { data = Dataset.Load(cfg.Data); }
catch (Exception e) { Console.WriteLine($"The files in '{cfg.Data}' cannot be used. {e.Message}"); return; }
int threads = int.TryParse(Opt("--threads"), out int t) ? Math.Max(1, t) : Math.Max(1, Environment.ProcessorCount - 1);

Ui.Screen = !args.Contains("--plain") && !Console.IsOutputRedirected && !Console.IsInputRedirected;
Ui.OpenLog(me);
var node = new Node(cfg, me, threads, data, args.Contains("--continue"));
node.Start();
if (Opt("--script") is { } script)
    foreach (var step in script.Split(';'))
    {
        var p = step.Split(':', 2);
        _ = Task.Run(async () =>
        {
            await Task.Delay((int)(double.Parse(p[0], CultureInfo.InvariantCulture) * 1000));
            Ui.Say("SCRIPT", p[1], ConsoleColor.Cyan);
            await node.Run(p[1]);
        });
    }
if (Ui.Screen) new Screen(node).Run();                                   // never returns
while (Console.ReadLine() is { } line) _ = node.Run(line);
await Task.Delay(-1);
