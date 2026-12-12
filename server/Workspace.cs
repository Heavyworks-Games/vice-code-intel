using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;

namespace CodeIntel;

static class Paths
{
    public static readonly StringComparer Cmp = StringComparer.OrdinalIgnoreCase;

    public static string Norm(string p) => Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public static bool Under(string path, string dir)
    {
        if (path.Length <= dir.Length) return false;
        return path.StartsWith(dir, StringComparison.OrdinalIgnoreCase) && (path[dir.Length] == '\\' || path[dir.Length] == '/');
    }

    /// <summary>Folders never worth reading: build output, caches, VCS, Unity's generated folders.</summary>
    public static readonly HashSet<string> SkipDirs = new(Cmp)
    {
        ".git", ".vs", ".idea", ".vscode", "node_modules", "Library", "Temp", "Logs", "obj", "bin", "artifacts", "Builds", "UserSettings", "PackageCache",
    };

    public static bool InSkippedDir(string path, string root)
    {
        if (!Under(path, root)) return false;
        foreach (var seg in path.Substring(root.Length + 1).Split('\\', '/').SkipLast(1))
            if (seg.StartsWith('.') || SkipDirs.Contains(seg)) return true;
        return false;
    }

    public static string Rel(string path, string root) => Under(path, root) ? path.Substring(root.Length + 1).Replace('\\', '/') : path.Replace('\\', '/');

    public static IEnumerable<string> CsFiles(string dir)
    {
        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            string[] files, dirs;
            try { files = Directory.GetFiles(d, "*.cs"); dirs = Directory.GetDirectories(d); } catch { continue; }
            foreach (var f in files) yield return f;
            foreach (var s in dirs)
            {
                var n = Path.GetFileName(s);
                if (n.StartsWith('.') || SkipDirs.Contains(n)) continue;
                stack.Push(s);
            }
        }
    }
}

static class SolutionFinder
{
    /// <summary>*.sln / *.slnx in the root and up to two folders below it (Unity keeps its own in unity/).</summary>
    public static List<string> Find(string root, int depth = 2)
    {
        var found = new List<string>();
        void Walk(string dir, int level)
        {
            string[] files;
            try { files = Directory.GetFiles(dir); } catch { return; }
            foreach (var f in files)
            {
                var ext = Path.GetExtension(f);
                if (ext.Equals(".sln", StringComparison.OrdinalIgnoreCase) || ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase)) found.Add(Paths.Norm(f));
            }
            if (level >= depth) return;
            string[] dirs;
            try { dirs = Directory.GetDirectories(dir); } catch { return; }
            foreach (var d in dirs)
            {
                var name = Path.GetFileName(d);
                if (name.StartsWith('.') || Paths.SkipDirs.Contains(name) || name.Equals("Assets", StringComparison.OrdinalIgnoreCase)) continue;
                Walk(d, level + 1);
            }
        }
        Walk(root, 0);
        return found.OrderBy(f => f.Count(c => c == '\\' || c == '/')).ThenBy(f => f, Paths.Cmp).ToList();
    }

    static readonly Regex SlnProject = new("^Project\\(\"\\{[^}]+\\}\"\\)\\s*=\\s*\"[^\"]*\",\\s*\"([^\"]+\\.csproj)\"", RegexOptions.Multiline | RegexOptions.IgnoreCase);

    public static List<string> Projects(string solution)
    {
        var dir = Path.GetDirectoryName(solution)!;
        var list = new List<string>();
        try
        {
            if (solution.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var e in XDocument.Load(solution).Descendants().Where(e => e.Name.LocalName == "Project"))
                {
                    var p = (string?)e.Attribute("Path");
                    if (p != null && p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) list.Add(p);
                }
            }
            else
            {
                foreach (Match m in SlnProject.Matches(File.ReadAllText(solution))) list.Add(m.Groups[1].Value);
            }
        }
        catch { /* unreadable solution: no projects */ }
        return list.Select(p => Paths.Norm(Path.Combine(dir, p.Replace('\\', Path.DirectorySeparatorChar)))).Where(File.Exists).Distinct(Paths.Cmp).ToList();
    }
}

/// <summary>A project as plain data: what MSBuild said about it, so it can be cached and rebuilt without MSBuild.</summary>
sealed class ProjSnap
{
    public string Key { get; set; } = "";             // file path | name (multi-targeted projects share the file)
    public string Name { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string AssemblyName { get; set; } = "";
    public string? OutputPath { get; set; }
    public List<string> Docs { get; set; } = new();
    public List<string> Excluded { get; set; } = new(); // .cs files under the project folder MSBuild left out
    public List<string> Additional { get; set; } = new();
    public List<string> AnalyzerConfigs { get; set; } = new();
    public List<RefSnap> Refs { get; set; } = new();
    public List<RefSnap> ProjectRefs { get; set; } = new(); // Path = the other project's Key
    public List<string> Analyzers { get; set; } = new();
    public string LangVersion { get; set; } = "Default";
    public List<string> Defines { get; set; } = new();
    public string OutputKind { get; set; } = "DynamicallyLinkedLibrary";
    public string Nullable { get; set; } = "Disable";
    public bool Unsafe { get; set; }
    public bool WarnAsError { get; set; }
    public Dictionary<string, string> DiagOptions { get; set; } = new();
    public bool SdkStyle { get; set; }
    public string? UnityAsmdefDir { get; set; }      // set for Unity assemblies whose files come from an .asmdef folder

    public ProjSnap WithDocs(List<string> docs)
    {
        var c = (ProjSnap)MemberwiseClone();
        c.Docs = docs;
        return c;
    }
    public string? MirrorOf { get; set; }            // set while normalizing
    // A copy of another project (same files) kept only so its users compile against their own .NET library
    // (Unity's netstandard copy of a net10 library). Never indexed: its files are read from ShadowOf.
    public bool Shadow { get; set; }
    public string? ShadowOf { get; set; }

    /// <summary>The reference that defines System.Object for this project (System.Runtime, netstandard or mscorlib), or null.</summary>
    public string? CoreLib()
    {
        foreach (var name in new[] { "System.Runtime.dll", "netstandard.dll", "mscorlib.dll", "System.Private.CoreLib.dll" })
        {
            var r = Refs.FirstOrDefault(x => System.IO.Path.GetFileName(x.Path).Equals(name, StringComparison.OrdinalIgnoreCase));
            if (r != null) return r.Path;
        }
        return null;
    }

    /// <summary>Projects whose core library lives in the same folder compile against the same .NET; "" when unknown.</summary>
    public string CoreFamily() => CoreLib() is string c ? (System.IO.Path.GetDirectoryName(c) ?? "").ToLowerInvariant() : "";

    /// <summary>A short name for the .NET a project compiles against: "net10.0", "Unity netstandard 2.1", ...</summary>
    public string CoreLabel()
    {
        var c = CoreLib();
        if (c == null) return "?";
        var parts = c.Replace('\\', '/').Split('/');
        var dir = parts.Length >= 2 ? parts[^2] : "";
        var name = System.IO.Path.GetFileNameWithoutExtension(c);
        var unity = c.Contains("/Unity/", StringComparison.OrdinalIgnoreCase) || c.Contains("\\Unity\\", StringComparison.OrdinalIgnoreCase) || c.Contains("Editor\\Data", StringComparison.OrdinalIgnoreCase) || c.Contains("Editor/Data", StringComparison.OrdinalIgnoreCase);
        if (c.Contains("Microsoft.NETCore.App.Ref", StringComparison.OrdinalIgnoreCase)) return dir;   // ref/net10.0/System.Runtime.dll
        if (name.Equals("netstandard", StringComparison.OrdinalIgnoreCase)) return (unity ? "Unity " : "") + "netstandard " + dir;
        return (unity ? "Unity " : "") + name + " (" + dir + ")";
    }
}

sealed class RefSnap
{
    public string Path { get; set; } = "";
    public List<string> Aliases { get; set; } = new();
}

sealed class SnapCache
{
    public int Version { get; set; } = 4;
    public string Fingerprint { get; set; } = "";
    public List<string> Solutions { get; set; } = new();
    public List<ProjSnap> Projects { get; set; } = new();
    public List<string> Notes { get; set; } = new();
}

static class MsBuildLoad
{
    public static async Task<(List<ProjSnap> projects, List<string> notes)> LoadAsync(List<string> solutions, Func<string, Task> progress, CancellationToken ct)
    {
        using var ws = MSBuildWorkspace.Create(new Dictionary<string, string>
        {
            ["DesignTimeBuild"] = "true",
            ["BuildingInsideVisualStudio"] = "true",
            ["SkipCompilerExecution"] = "true",
            ["ProvideCommandLineArgs"] = "true",
        });
        ws.LoadMetadataForReferencedProjects = false;
        ws.SkipUnrecognizedProjects = true;
        var notes = new List<string>();
        ws.RegisterWorkspaceFailedHandler(e =>
        {
            if (e.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure && notes.Count < 30) notes.Add("MSBuild: " + e.Diagnostic.Message);
        });
        var files = solutions.SelectMany(SolutionFinder.Projects).Distinct(Paths.Cmp).ToList();
        var i = 0;
        foreach (var p in files)
        {
            ct.ThrowIfCancellationRequested();
            i++;
            if (ws.CurrentSolution.Projects.Any(x => x.FilePath != null && Paths.Cmp.Equals(Paths.Norm(x.FilePath), p))) continue;
            await progress($"Reading project {i}/{files.Count}: {Path.GetFileNameWithoutExtension(p)}");
            try { await ws.OpenProjectAsync(p, cancellationToken: ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { notes.Add($"Could not load {Path.GetFileName(p)}: {ex.Message}"); }
        }
        var sol = ws.CurrentSolution;
        var keyOf = sol.Projects.ToDictionary(p => p.Id, p => (p.FilePath != null ? Paths.Norm(p.FilePath) : p.Name) + "|" + p.Name);
        var list = new List<ProjSnap>();
        foreach (var p in sol.Projects)
        {
            if (p.Language != LanguageNames.CSharp || p.FilePath == null) continue;
            var po = p.ParseOptions as CSharpParseOptions;
            var co = p.CompilationOptions as CSharpCompilationOptions;
            var snap = new ProjSnap
            {
                Key = keyOf[p.Id],
                Name = p.Name,
                FilePath = Paths.Norm(p.FilePath),
                AssemblyName = p.AssemblyName,
                OutputPath = p.OutputFilePath,
                Docs = p.Documents.Where(d => d.FilePath != null).Select(d => Paths.Norm(d.FilePath!)).Distinct(Paths.Cmp).ToList(),
                Additional = p.AdditionalDocuments.Where(d => d.FilePath != null).Select(d => Paths.Norm(d.FilePath!)).Distinct(Paths.Cmp).ToList(),
                AnalyzerConfigs = p.AnalyzerConfigDocuments.Where(d => d.FilePath != null).Select(d => Paths.Norm(d.FilePath!)).Distinct(Paths.Cmp).ToList(),
                Refs = p.MetadataReferences.OfType<PortableExecutableReference>().Where(r => r.FilePath != null)
                    .Select(r => new RefSnap { Path = r.FilePath!, Aliases = r.Properties.Aliases.ToList() }).ToList(),
                ProjectRefs = p.ProjectReferences.Where(r => keyOf.ContainsKey(r.ProjectId))
                    .Select(r => new RefSnap { Path = keyOf[r.ProjectId], Aliases = r.Aliases.ToList() }).ToList(),
                Analyzers = p.AnalyzerReferences.Select(a => a.FullPath).Where(f => f != null).Select(f => f!).Distinct(Paths.Cmp).ToList(),
                LangVersion = (po?.SpecifiedLanguageVersion ?? LanguageVersion.Default).ToString(),
                Defines = po?.PreprocessorSymbolNames.ToList() ?? new(),
                OutputKind = (co?.OutputKind ?? OutputKind.DynamicallyLinkedLibrary).ToString(),
                Nullable = (co?.NullableContextOptions ?? NullableContextOptions.Disable).ToString(),
                Unsafe = co?.AllowUnsafe ?? false,
                WarnAsError = co?.GeneralDiagnosticOption == ReportDiagnostic.Error,
                DiagOptions = co?.SpecificDiagnosticOptions.ToDictionary(kv => kv.Key, kv => kv.Value.ToString()) ?? new(),
            };
            var text = "";
            try { text = File.ReadAllText(snap.FilePath); } catch { }
            snap.SdkStyle = text.Contains("Sdk=\"", StringComparison.OrdinalIgnoreCase);
            if (Unity.IsGeneratedCsproj(text)) Unity.OwnSettings(snap, text);
            if (snap.SdkStyle)
            {
                var dir = Path.GetDirectoryName(snap.FilePath)!;
                var docs = new HashSet<string>(snap.Docs, Paths.Cmp);
                snap.Excluded = Paths.CsFiles(dir).Select(Paths.Norm).Where(f => !docs.Contains(f)).ToList();
            }
            list.Add(snap);
        }
        return (list, notes);
    }
}

/// <summary>Turns MSBuild's view into one clean graph: one copy per project file, no source mirrors, fresh Unity file lists.</summary>
static class Normalizer
{
    public static List<ProjSnap> Normalize(List<ProjSnap> input, string root, List<string> notes)
    {
        var list = input.Select(Clone).ToList();
        var redirect = new Dictionary<string, string>(Paths.Cmp);

        // 1. multi-targeted projects: keep the target most other projects reference
        foreach (var g in list.GroupBy(p => p.FilePath, Paths.Cmp).Where(g => g.Count() > 1))
        {
            var refCount = g.ToDictionary(p => p.Key, p => list.Count(o => o.ProjectRefs.Any(r => r.Path == p.Key)));
            var keep = g.OrderByDescending(p => refCount[p.Key]).ThenByDescending(p => p.Name, StringComparer.Ordinal).First();
            foreach (var p in g) if (p != keep) redirect[p.Key] = keep.Key;
            notes.Add($"{Path.GetFileName(keep.FilePath)} targets {g.Count()} frameworks: using {keep.Name}.");
        }
        list = Apply(list, redirect, root, notes);
        redirect.Clear();

        // 2. Unity assemblies get their file list from the .asmdef folders on disk (Unity's csproj files go stale)
        Unity.Sync(list, root, notes);

        // 3. source mirrors: a project compiling (mostly) the same files as an earlier one, e.g. Unity's
        //    copy of a library that also has its own SDK project. The SDK project wins (its globs are fresh).
        var owner = new Dictionary<string, ProjSnap>(Paths.Cmp);
        foreach (var p in list.OrderByDescending(p => p.SdkStyle).ThenBy(p => list.IndexOf(p)))
        {
            if (p.Shadow) continue;
            var srcDocs = p.Docs.Where(d => !IsGenerated(d)).ToList();
            if (srcDocs.Count >= 5)
            {
                var hits = srcDocs.Where(owner.ContainsKey).GroupBy(d => owner[d]).OrderByDescending(x => x.Count()).FirstOrDefault();
                if (hits != null && hits.Count() >= srcDocs.Count * 0.6)
                {
                    redirect[p.Key] = hits.Key.Key;
                    notes.Add($"{Paths.Rel(p.FilePath, root)} compiles the same files as {Paths.Rel(hits.Key.FilePath, root)}: using the latter.");
                    continue;
                }
            }
            foreach (var d in srcDocs) owner.TryAdd(d, p);
        }
        return Apply(list, redirect, root, notes);
    }

    public static bool IsGenerated(string path) =>
        path.Contains("\\obj\\", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".AssemblyInfo.cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".GlobalUsings.g.cs", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Points references at the kept copy of each redirected project. A user that compiles against another .NET than
    /// the kept copy (a Unity assembly using the net10 library through Unity's netstandard copy) keeps its own copy as a
    /// shadow: binding it to the net10 copy would split BCL types (ReadOnlySpan from System.Runtime 10 is not Unity's)
    /// and show compile errors that do not exist. Shadow files are the same files, so symbol ids stay the same.
    /// </summary>
    static List<ProjSnap> Apply(List<ProjSnap> list, Dictionary<string, string> redirect, string root, List<string> notes)
    {
        string Final(string k) { var seen = 0; while (redirect.TryGetValue(k, out var n) && seen++ < 20) k = n; return k; }
        var byKey = list.GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.First());
        var shadows = new HashSet<string>();
        var work = new Queue<ProjSnap>(list.Where(p => !redirect.ContainsKey(p.Key)));
        var done = new HashSet<string>();
        while (work.Count > 0)
        {
            var p = work.Dequeue();
            if (!done.Add(p.Key)) continue;
            var fam = p.CoreFamily();
            p.ProjectRefs = p.ProjectRefs
                .Select(r =>
                {
                    var f = Final(r.Path);
                    if (f != r.Path && fam.Length > 0 && byKey.TryGetValue(r.Path, out var orig) && byKey.TryGetValue(f, out var canon)
                        && canon.CoreFamily() is { Length: > 0 } cf && cf != fam && orig.CoreFamily() is { Length: > 0 } of && of != cf)
                    {
                        if (shadows.Add(orig.Key))
                        {
                            orig.Shadow = true;
                            orig.ShadowOf = f;
                            // the same files as the kept copy, whose list is fresh: Unity's generated csproj lags behind
                            // new and deleted files until Unity runs again; only its references (its .NET) are its own
                            orig.Docs = canon.Docs.Where(d => !IsGenerated(d)).Concat(orig.Docs.Where(IsGenerated)).Distinct(Paths.Cmp).ToList();
                            work.Enqueue(orig);
                            notes.Add($"{Paths.Rel(orig.FilePath, root)} ({orig.CoreLabel()}) is kept for its users that do not compile against {canon.CoreLabel()}; its symbols are read from {Paths.Rel(canon.FilePath, root)} ({canon.CoreLabel()}).");
                        }
                        return new RefSnap { Path = r.Path, Aliases = r.Aliases };
                    }
                    return new RefSnap { Path = f, Aliases = r.Aliases };
                })
                .Where(r => r.Path != p.Key)
                .GroupBy(r => r.Path).Select(g => g.First()).ToList();
        }
        var kept = list.Where(p => !redirect.ContainsKey(p.Key) || shadows.Contains(p.Key)).ToList();
        foreach (var p in kept)
        {
            // a redirected reference may now also arrive as a DLL (Unity's ScriptAssemblies copy): drop that DLL
            var names = new HashSet<string>(p.ProjectRefs.Select(r => kept.FirstOrDefault(k => k.Key == r.Path)?.AssemblyName ?? ""), Paths.Cmp);
            p.Refs = p.Refs.Where(r => !names.Contains(Path.GetFileNameWithoutExtension(r.Path))).ToList();
        }
        return kept;
    }

    static ProjSnap Clone(ProjSnap p) => JsonSerializer.Deserialize<ProjSnap>(JsonSerializer.Serialize(p))!;
}

/// <summary>Unity: assemblies are defined by .asmdef files; the generated csproj files only mirror them, and only after Unity runs.</summary>
static class Unity
{
    public sealed class Layout
    {
        public string ProjectDir = "";
        public Dictionary<string, string> AsmdefDirs = new(Paths.Cmp);        // assembly name -> folder
        public List<(string dir, string assembly)> Roots = new();             // asmdef and asmref folders, deepest first
    }

    /// <summary>A csproj Unity (or its IDE package) wrote: legacy style, compiled by Unity from its own settings.</summary>
    public static bool IsGeneratedCsproj(string text) =>
        text.Contains("generated_by_unity", StringComparison.OrdinalIgnoreCase) || text.Contains("E097FAD1-6243-4DAD-9C02-E9B9EFC3FFC1", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// MSBuild imports Directory.Build.props late for these legacy projects, so a repository's props (often
    /// TreatWarningsAsErrors for its SDK projects) override the csproj's own values. Unity never reads that file:
    /// take warnings-as-errors, language version and nullable from the csproj, as Unity compiles it.
    /// </summary>
    public static void OwnSettings(ProjSnap snap, string text)
    {
        static string? Prop(string text, string name)
        {
            var m = System.Text.RegularExpressions.Regex.Match(text, $"<{name}>\\s*([^<]*?)\\s*</{name}>");
            return m.Success ? m.Groups[1].Value : null;
        }
        snap.WarnAsError = string.Equals(Prop(text, "TreatWarningsAsErrors"), "true", StringComparison.OrdinalIgnoreCase);
        if (Prop(text, "LangVersion") is string lv && Microsoft.CodeAnalysis.CSharp.LanguageVersionFacts.TryParse(lv, out var v)) snap.LangVersion = v.ToString();
        var n = Prop(text, "Nullable");
        snap.Nullable = n?.ToLowerInvariant() switch
        {
            "enable" => "Enable",
            "warnings" => "Warnings",
            "annotations" => "Annotations",
            _ => "Disable",
        };
    }

    public static Layout? Find(string projectDir)
    {
        if (!Directory.Exists(Path.Combine(projectDir, "Assets")) || !Directory.Exists(Path.Combine(projectDir, "ProjectSettings"))) return null;
        var layout = new Layout { ProjectDir = projectDir };
        var guidToName = new Dictionary<string, string>(Paths.Cmp);
        var asmrefs = new List<(string dir, string reference)>();
        foreach (var f in Walk(Path.Combine(projectDir, "Assets")))
        {
            try
            {
                if (f.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(f), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                    var name = doc.RootElement.TryGetProperty("name", out var n) ? n.GetString() : null;
                    name ??= Path.GetFileNameWithoutExtension(f);
                    layout.AsmdefDirs[name] = Paths.Norm(Path.GetDirectoryName(f)!);
                    var meta = f + ".meta";
                    if (File.Exists(meta))
                    {
                        var m = Regex.Match(File.ReadAllText(meta), "guid:\\s*([0-9a-fA-F]+)");
                        if (m.Success) guidToName[m.Groups[1].Value] = name;
                    }
                }
                else if (f.EndsWith(".asmref", StringComparison.OrdinalIgnoreCase))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(f), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                    var r = doc.RootElement.TryGetProperty("reference", out var x) ? x.GetString() : null;
                    if (r != null) asmrefs.Add((Paths.Norm(Path.GetDirectoryName(f)!), r));
                }
            }
            catch { /* broken asmdef: ignore */ }
        }
        foreach (var (name, dir) in layout.AsmdefDirs) layout.Roots.Add((dir, name));
        foreach (var (dir, r) in asmrefs)
        {
            var name = r.StartsWith("GUID:", StringComparison.OrdinalIgnoreCase) ? guidToName.GetValueOrDefault(r.Substring(5)) : r;
            if (name != null) layout.Roots.Add((dir, name));
        }
        layout.Roots.Sort((a, b) => b.dir.Length.CompareTo(a.dir.Length));
        return layout;
    }

    static IEnumerable<string> Walk(string dir)
    {
        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            string[] files, dirs;
            try { files = Directory.GetFiles(d); dirs = Directory.GetDirectories(d); } catch { continue; }
            foreach (var f in files) yield return f;
            foreach (var s in dirs) if (!Path.GetFileName(s).StartsWith('.') && !Path.GetFileName(s).EndsWith('~')) stack.Push(s);
        }
    }

    /// <summary>The Unity assembly a .cs file under Assets compiles into (null outside Assets).</summary>
    public static string? AssemblyOf(Layout l, string file)
    {
        var assets = Path.Combine(l.ProjectDir, "Assets");
        if (!Paths.Under(file, assets)) return null;
        foreach (var (dir, asm) in l.Roots) if (Paths.Under(file, dir)) return asm;
        var rel = file.Substring(assets.Length + 1).Split('\\', '/');
        var editor = rel.SkipLast(1).Any(s => s.Equals("Editor", StringComparison.OrdinalIgnoreCase));
        var plugins = rel.Length > 1 && rel[0].Equals("Plugins", StringComparison.OrdinalIgnoreCase);
        return (plugins ? "Assembly-CSharp-firstpass" : "Assembly-CSharp") + (editor ? "-Editor" : "");
    }

    public static void Sync(List<ProjSnap> list, string root, List<string> notes)
    {
        foreach (var g in list.GroupBy(p => Path.GetDirectoryName(p.FilePath)!, Paths.Cmp))
        {
            var layout = Find(g.Key);
            if (layout == null) continue;
            var byAsm = new Dictionary<string, List<string>>(Paths.Cmp);
            foreach (var f in Paths.CsFiles(Path.Combine(layout.ProjectDir, "Assets")))
            {
                var asm = AssemblyOf(layout, Paths.Norm(f));
                if (asm == null) continue;
                if (!byAsm.TryGetValue(asm, out var l)) byAsm[asm] = l = new();
                l.Add(Paths.Norm(f));
            }
            foreach (var p in g)
            {
                if (!byAsm.TryGetValue(p.AssemblyName, out var files)) files = new();
                var assets = Path.Combine(layout.ProjectDir, "Assets");
                // only replace what lives under Assets; files of local packages etc. stay as the csproj says
                var outside = p.Docs.Where(d => !Paths.Under(d, assets)).ToList();
                var inside = new HashSet<string>(p.Docs.Where(d => Paths.Under(d, assets)), Paths.Cmp);
                var fresh = new HashSet<string>(files, Paths.Cmp);
                var added = fresh.Count(f => !inside.Contains(f));
                var removed = inside.Count(f => !fresh.Contains(f));
                if (layout.AsmdefDirs.TryGetValue(p.AssemblyName, out var adir)) p.UnityAsmdefDir = adir;
                if (inside.Count == 0 && p.UnityAsmdefDir == null) continue; // not an Assets assembly (e.g. a package)
                p.Docs = outside.Concat(files).Distinct(Paths.Cmp).ToList();
                if (added + removed > 0) notes.Add($"Unity {p.AssemblyName}: csproj is stale ({added} new, {removed} deleted files): using the .asmdef folders.");
            }
            foreach (var p in g) SyncPackage(p, layout, notes);
        }
    }

    /// <summary>
    /// A local package (outside Assets and outside Unity's read-only package cache, e.g. "file:../Packages/X") goes stale
    /// the same way: its files are the .cs files of its .asmdef folder, minus subfolders with their own .asmdef.
    /// </summary>
    static void SyncPackage(ProjSnap p, Layout layout, List<string> notes)
    {
        var assets = Path.Combine(layout.ProjectDir, "Assets");
        var cache = Path.Combine(layout.ProjectDir, "Library");
        var pkg = p.Docs.Where(d => !Paths.Under(d, assets) && !Paths.Under(d, cache) && !Normalizer.IsGenerated(d)).ToList();
        if (pkg.Count == 0) return;
        var dir = AsmdefDirOf(Path.GetDirectoryName(pkg[0])!, p.AssemblyName);
        if (dir == null) return;
        var others = new List<string>();
        var fresh = new List<string>();
        foreach (var f in Walk(dir))
        {
            if (f.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase) && !Paths.Cmp.Equals(Paths.Norm(Path.GetDirectoryName(f)!), dir))
                others.Add(Paths.Norm(Path.GetDirectoryName(f)!));
            else if (f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) fresh.Add(Paths.Norm(f));
        }
        fresh = fresh.Where(f => !others.Any(o => Paths.Under(f, o))).ToList();
        var old = new HashSet<string>(p.Docs.Where(d => Paths.Under(d, dir)), Paths.Cmp);
        var set = new HashSet<string>(fresh, Paths.Cmp);
        var added = fresh.Count(f => !old.Contains(f));
        var removed = old.Count(f => !set.Contains(f));
        if (added + removed == 0) return;
        p.Docs = p.Docs.Where(d => !Paths.Under(d, dir)).Concat(fresh).Distinct(Paths.Cmp).ToList();
        notes.Add($"Unity {p.AssemblyName}: csproj is stale ({added} new, {removed} deleted files): using its package's .asmdef folder.");
    }

    /// <summary>The folder of the .asmdef named <paramref name="assembly"/> at or above <paramref name="dir"/>, or null.</summary>
    static string? AsmdefDirOf(string dir, string assembly)
    {
        for (var d = dir; d != null; d = Path.GetDirectoryName(d))
        {
            string[] defs;
            try { defs = Directory.GetFiles(d, "*.asmdef"); } catch { return null; }
            if (defs.Length == 0) continue;
            foreach (var f in defs)
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(f), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                    var name = doc.RootElement.TryGetProperty("name", out var n) ? n.GetString() : null;
                    if (string.Equals(name ?? Path.GetFileNameWithoutExtension(f), assembly, StringComparison.OrdinalIgnoreCase)) return Paths.Norm(d);
                }
                catch { }
            }
            return null; // the nearest .asmdef is another assembly's
        }
        return null;
    }
}

/// <summary>Keeps cached file lists honest: drops deleted files, picks up new ones.</summary>
static class Reconciler
{
    public static void Reconcile(List<ProjSnap> list, List<string> notes)
    {
        var known = new HashSet<string>(list.SelectMany(p => p.Docs.Concat(p.Excluded)), Paths.Cmp);
        foreach (var p in list)
        {
            var before = p.Docs.Count;
            p.Docs = p.Docs.Where(File.Exists).ToList();
            var gone = before - p.Docs.Count;
            var added = 0;
            if (p.SdkStyle && p.UnityAsmdefDir == null)
            {
                var dir = Path.GetDirectoryName(p.FilePath)!;
                var nested = list.Where(o => o != p && Paths.Under(Path.GetDirectoryName(o.FilePath)!, dir)).Select(o => Path.GetDirectoryName(o.FilePath)!).ToList();
                foreach (var f in Paths.CsFiles(dir).Select(Paths.Norm))
                {
                    if (known.Contains(f) || nested.Any(n => Paths.Under(f, n))) continue;
                    p.Docs.Add(f);
                    known.Add(f);
                    added++;
                }
            }
            if (gone + added > 0) notes.Add($"{p.Name}: {added} new, {gone} deleted files since the project was read.");
        }
    }

    /// <summary>The project a new .cs file belongs to (Unity: by .asmdef; SDK projects: the deepest project folder).</summary>
    public static ProjSnap? OwnerOf(List<ProjSnap> all, string file, Func<string, Unity.Layout?> layoutOf)
    {
        var list = all.Where(p => !p.Shadow).ToList();
        foreach (var g in list.GroupBy(p => Path.GetDirectoryName(p.FilePath)!, Paths.Cmp))
        {
            var layout = layoutOf(g.Key);
            if (layout == null) continue;
            var asm = Unity.AssemblyOf(layout, file);
            if (asm != null) return g.FirstOrDefault(p => Paths.Cmp.Equals(p.AssemblyName, asm));
        }
        return list.Where(p => p.SdkStyle && Paths.Under(file, Path.GetDirectoryName(p.FilePath)!) && !p.Excluded.Contains(file, Paths.Cmp))
            .OrderByDescending(p => p.FilePath.Length).FirstOrDefault();
    }
}

static class Fingerprint
{
    /// <summary>Changes when anything MSBuild reads changes: solutions, project files, props/targets, package manifests.</summary>
    public static string Of(string root, List<string> solutions)
    {
        var files = new List<string>(solutions);
        foreach (var s in solutions) files.AddRange(SolutionFinder.Projects(s));
        foreach (var dir in files.Select(f => Path.GetDirectoryName(f)!).Distinct(Paths.Cmp).ToList())
        {
            for (var d = dir; d != null && (Paths.Cmp.Equals(d, root) || Paths.Under(d, root)); d = Path.GetDirectoryName(d))
                foreach (var n in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "global.json", "NuGet.config", "Packages/manifest.json", "Packages/packages-lock.json" })
                {
                    var f = Path.Combine(d, n);
                    if (File.Exists(f)) files.Add(Paths.Norm(f));
                }
        }
        var sb = new StringBuilder();
        foreach (var f in files.Distinct(Paths.Cmp).OrderBy(f => f, Paths.Cmp))
        {
            try
            {
                // content, not time: Unity rewrites its csproj files with identical bytes on every refresh
                sb.Append(f).Append('|').Append(Convert.ToHexString(SHA1.HashData(File.ReadAllBytes(f)))).Append('\n');
            }
            catch { sb.Append(f).Append("|missing\n"); }
        }
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }
}

sealed class AnalyzerLoader : IAnalyzerAssemblyLoader
{
    public static readonly AnalyzerLoader Instance = new();
    readonly AssemblyLoadContext alc = new("analyzers", isCollectible: false);
    readonly Dictionary<string, Assembly> loaded = new(Paths.Cmp);
    public void AddDependencyLocation(string fullPath) { }
    public Assembly LoadFromPath(string fullPath)
    {
        lock (loaded)
        {
            if (!loaded.TryGetValue(fullPath, out var a)) loaded[fullPath] = a = alc.LoadFromAssemblyPath(fullPath);
            return a;
        }
    }
}

static class WorkspaceBuilder
{
    static readonly Dictionary<string, PortableExecutableReference> RefCache = new(Paths.Cmp);

    static MetadataReference Ref(RefSnap r)
    {
        var key = r.Path + "|" + string.Join(",", r.Aliases);
        lock (RefCache)
        {
            if (!RefCache.TryGetValue(key, out var m))
            {
                m = MetadataReference.CreateFromFile(r.Path, new MetadataReferenceProperties(aliases: r.Aliases.Count > 0 ? r.Aliases.ToImmutableArray() : default));
                RefCache[key] = m;
            }
            return m;
        }
    }

    public static (AdhocWorkspace ws, Dictionary<string, ProjectId> ids) Build(List<ProjSnap> list)
    {
        var ws = new AdhocWorkspace(MefHostServices.DefaultHost);
        var ids = list.ToDictionary(p => p.Key, _ => ProjectId.CreateNewId());
        var infos = new List<ProjectInfo>();
        foreach (var p in list)
        {
            var id = ids[p.Key];
            Enum.TryParse<LanguageVersion>(p.LangVersion, out var lv);
            Enum.TryParse<OutputKind>(p.OutputKind, out var ok);
            Enum.TryParse<NullableContextOptions>(p.Nullable, out var nc);
            var diag = p.DiagOptions.Where(kv => Enum.TryParse<ReportDiagnostic>(kv.Value, out _))
                .ToDictionary(kv => kv.Key, kv => Enum.Parse<ReportDiagnostic>(kv.Value));
            var co = new CSharpCompilationOptions(ok, nullableContextOptions: nc, allowUnsafe: p.Unsafe,
                generalDiagnosticOption: p.WarnAsError ? ReportDiagnostic.Error : ReportDiagnostic.Default, specificDiagnosticOptions: diag,
                concurrentBuild: false);
            var po = new CSharpParseOptions(lv, DocumentationMode.Parse, preprocessorSymbols: p.Defines);
            DocumentInfo Doc(string f) => DocumentInfo.Create(DocumentId.CreateNewId(id), Path.GetFileName(f), filePath: f,
                loader: new FileTextLoader(f, Encoding.UTF8));
            var info = ProjectInfo.Create(id, VersionStamp.Create(), p.Name, p.AssemblyName, LanguageNames.CSharp, p.FilePath, p.OutputPath,
                    co, po,
                    documents: p.Docs.Where(File.Exists).Select(Doc),
                    projectReferences: p.ProjectRefs.Where(r => ids.ContainsKey(r.Path)).Select(r => new ProjectReference(ids[r.Path], r.Aliases.ToImmutableArray())),
                    metadataReferences: p.Refs.Where(r => File.Exists(r.Path)).Select(Ref),
                    analyzerReferences: p.Analyzers.Where(File.Exists).Select(a => (AnalyzerReference)new AnalyzerFileReference(a, AnalyzerLoader.Instance)),
                    additionalDocuments: p.Additional.Where(File.Exists).Select(Doc))
                .WithAnalyzerConfigDocuments(p.AnalyzerConfigs.Where(File.Exists).Select(Doc));
            infos.Add(info);
        }
        ws.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(), projects: infos));
        return (ws, ids);
    }
}
