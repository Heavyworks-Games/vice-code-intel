using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace CodeIntel;

/// <summary>Line-delimited JSON over stdin / stdout: {"id","method","params"} in, {"id","result"|"error"} and {"event"} out.</summary>
static class Rpc
{
    static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        IncludeFields = true,
    };

    static Stream stdout = null!;
    static readonly object WriteLock = new();

    static void Send(object message)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        lock (WriteLock)
        {
            stdout.Write(bytes);
            stdout.WriteByte((byte)'\n');
            stdout.Flush();
        }
    }

    public static async Task<int> RunAsync(string root, string cacheDir)
    {
        stdout = Console.OpenStandardOutput();
        Console.SetOut(Console.Error); // nothing else may write to the protocol stream
        var host = new Host(root, cacheDir, Send);
        host.Start();
        using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        while (true)
        {
            var line = await stdin.ReadLineAsync();
            if (line == null) break; // the module went away: so do we
            if (line.Length == 0) continue;
            JsonNode? msg;
            try { msg = JsonNode.Parse(line); } catch { continue; }
            if (msg == null) continue;
            _ = HandleAsync(host, msg);
        }
        host.Dispose();
        return 0;
    }

    public static async Task ProbeAsync(Host host, string line)
    {
        stdout = Console.OpenStandardOutput();
        await HandleAsync(host, JsonNode.Parse(line)!);
    }

    static async Task HandleAsync(Host host, JsonNode msg)
    {
        var id = msg["id"]?.GetValue<int>() ?? 0;
        var method = msg["method"]?.GetValue<string>() ?? "";
        var p = msg["params"] as JsonObject ?? new JsonObject();
        try
        {
            var result = await Dispatch(host, method, p);
            Send(new { id, result });
        }
        catch (Host.AmbiguousException ex)
        {
            Send(new
            {
                id,
                error = new
                {
                    code = "ambiguous",
                    message = ex.Message,
                    candidates = ex.Candidates.Select(s => new { id = s.Id, kind = s.Kind, display = s.Display, file = Paths.Rel(s.Main.File, host.Root), line = s.Main.Line }).ToList(),
                },
            });
        }
        catch (NotReadyException ex) { Send(new { id, error = new { code = "loading", message = ex.Message } }); }
        catch (UserException ex) { Send(new { id, error = new { code = "user", message = ex.Message } }); }
        catch (Exception ex) { Send(new { id, error = new { code = "internal", message = ex.GetType().Name + ": " + ex.Message } }); }
    }

    static string? Str(JsonObject p, string k) => p[k] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
    static int Int(JsonObject p, string k, int def) => p[k] is JsonValue v ? (v.TryGetValue<int>(out var i) ? i : v.TryGetValue<double>(out var d) ? (int)d : def) : def;
    static bool Bool(JsonObject p, string k, bool def) => p[k] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : def;
    static List<string> List(JsonObject p, string k) => p[k] switch
    {
        JsonArray a => a.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList(),
        JsonValue v when v.TryGetValue<string>(out var s) => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
        _ => new List<string>(),
    };

    static async Task<object?> Dispatch(Host h, string method, JsonObject p)
    {
        var wait = Int(p, "wait", 0);
        switch (method)
        {
            case "status": return h.Status();
            case "reload": _ = h.ReloadAsync(Bool(p, "force", false)); return new { started = true };
            case "ping": return "pong";
        }
        h.Touch();
        await h.EnsureReady(wait);
        if (method != "update") await h.CatchUpAsync();
        switch (method)
        {
            case "find": return await h.Locked(() => Task.FromResult(h.Find(Str(p, "query") ?? "", Str(p, "kind"), Str(p, "project"), Int(p, "limit", 20))));
            case "info": return await h.Locked(() => h.Info(Str(p, "symbol") ?? "", Int(p, "members", 60)));
            case "body": return await h.Locked(() => h.Body(Str(p, "symbol") ?? "", Int(p, "maxLines", 150), Int(p, "from", 0)));
            case "refs": return await h.Locked(() => Task.FromResult(h.Refs(Str(p, "symbol") ?? "", Str(p, "kind"), Str(p, "file"), Str(p, "project"), Bool(p, "related", true), Int(p, "limit", 40), Str(p, "use"))));
            case "calls": return await h.Locked(() => Task.FromResult(h.Calls(Str(p, "symbol") ?? "", Str(p, "direction") ?? "in", Int(p, "depth", 1), Int(p, "limit", 60))));
            case "fence":
                return await h.Locked(() => Task.FromResult(h.Fence(new Host.FenceOptions
                {
                    Entries = List(p, "entries"), Depth = Int(p, "depth", 4), HubLimit = Int(p, "hubLimit", 30),
                    Scope = List(p, "scope"), Stop = List(p, "stop"), Tests = Bool(p, "tests", false), Limit = Int(p, "limit", 25),
                    Full = Bool(p, "full", false), Check = List(p, "check"),
                })));
            case "impact": return await h.Locked(() => h.Impact(List(p, "symbols"), Int(p, "depth", 4), Int(p, "limit", 40)));
            case "diagnostics": return await h.Locked(() => h.Diagnostics(Str(p, "file"), Str(p, "project"), Str(p, "severity") ?? "warning", Bool(p, "analyzers", true), Int(p, "limit", 50)));
            case "rename": return await h.Locked(() => h.Rename(Str(p, "symbol") ?? "", Str(p, "newName") ?? "", Bool(p, "apply", false), Bool(p, "force", false)));
            case "hashes": return await h.Locked(() => Task.FromResult(h.Hashes(List(p, "ids"))));
            case "mentions": return await h.Locked(() => Task.FromResult(h.Mentions(List(p, "names"))));
            case "resolve": return await h.Locked(() => Task.FromResult(h.ResolveMany(List(p, "symbols"))));
            case "update": return await h.UpdateFilesAsync(List(p, "files").Select(Paths.Norm));
            case "outline": return await h.Locked(() => Task.FromResult(h.Outline(Str(p, "file"), Str(p, "symbol"))));
            case "hierarchy": return await h.Locked(() => Task.FromResult(h.Hierarchy(Str(p, "symbol") ?? "", Int(p, "limit", 60))));
            case "unused": return await h.Locked(() => Task.FromResult(h.Unused(Str(p, "project"), Str(p, "path"), Bool(p, "tests", false), Int(p, "limit", 40))));
            case "hotspots": return await h.Locked(() => Task.FromResult(h.Hotspots(Str(p, "project"), Str(p, "path"), p["churn"]?.Deserialize<Dictionary<string, int>>(Json), Int(p, "limit", 10))));
            case "hotpaths": return await h.Locked(() => h.Hotpaths(List(p, "from"), Int(p, "depth", 6), Int(p, "limit", 30)));
            case "rules": return await h.Locked(() => h.CheckRules(p["rules"]?.Deserialize<List<Host.Rule>>(Json) ?? new(), Int(p, "limit", 30)));
            case "deps": return await h.Locked(() => Task.FromResult(h.Deps(List(p, "from"), List(p, "to"), Str(p, "by") ?? "namespace", Bool(p, "incoming", false), Bool(p, "tests", false), Int(p, "limit", 15))));
            case "diff": return await h.Locked(() => h.Diff(Str(p, "base") ?? "", p["files"]?.Deserialize<List<Host.DiffFile>>(Json) ?? new(), Int(p, "limit", 40)));
            case "map": return await h.Locked(() => Task.FromResult(h.Map(Str(p, "level") ?? "projects", Str(p, "project"), Str(p, "folder"), Int(p, "limit", 250))));
            case "neighborhood": return await h.Locked(() => Task.FromResult(h.Neighborhood(Str(p, "symbol") ?? "", Int(p, "limit", 30))));
            default: throw new UserException($"Unknown method {method}.");
        }
    }
}
