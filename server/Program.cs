using System.Diagnostics;
using System.Text.Json;

namespace CodeIntel;

static class Program
{
    // MSBuildWorkspace evaluates projects in its own build-host process (it finds the installed .NET SDK
    // itself), so this process never loads MSBuild.
    static async Task<int> Main(string[] args)
    {
        string? Arg(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; } catch { /* not allowed: fine */ }
        var root = Arg("--root");
        var cache = Arg("--cache") ?? Path.Combine(Path.GetTempPath(), "vice-code-intel");
        if (root == null)
        {
            Console.Error.WriteLine("usage: CodeIntel.Server --root <folder> [--cache <folder>] [--probe <method> <json params>]");
            return 2;
        }
        if (Arg("--probe") is string method) { var pi = Array.IndexOf(args, "--probe") + 2; return await Probe(root, cache, method, pi < args.Length ? args[pi] : "{}"); }
        return await Rpc.RunAsync(root, cache);
    }

    /// <summary>Loads, runs one query, prints it, exits: for trying things out from a shell.</summary>
    static async Task<int> Probe(string root, string cache, string method, string json)
    {
        var sw = Stopwatch.StartNew();
        var host = new Host(root, cache, e => Console.Error.WriteLine($"[{sw.Elapsed.TotalSeconds:F1}s] {JsonSerializer.Serialize(e)}"));
        host.Start();
        await host.EnsureReady(600_000);
        var input = $"{{\"id\":1,\"method\":\"{method}\",\"params\":{json}}}";
        Console.Error.WriteLine($"ready after {sw.Elapsed.TotalSeconds:F1}s; {input}");
        await Rpc.ProbeAsync(host, input);
        return 0;
    }
}
