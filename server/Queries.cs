using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace CodeIntel;

/// <summary>Read-only questions about the code. Every answer is a summary with totals; bodies only from Body().</summary>
sealed partial class Host
{
    string Rel(string path) => Paths.Rel(path, Root);

    object Brief(Sym s) => new { id = s.Id, kind = s.Kind, display = s.Display, file = Rel(s.Main.File), line = s.Main.Line, project = s.Project };

    // ---------------------------------------------------------------- resolving

    static readonly Regex IdPattern = new("^[TMPFEN]:", RegexOptions.Compiled);

    /// <summary>A symbol from an id or a name. Never guesses: several matches is an error listing them.</summary>
    public Sym Resolve(string? text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) throw new UserException("Give a symbol: its id (e.g. M:Ns.Type.Method(System.Int32)) or its name (Type.Member).");
        if (Index.Symbols.TryGetValue(text, out var exact)) return exact;
        if (IdPattern.IsMatch(text))
        {
            // an id whose signature changed: offer the same name
            var name = Regex.Replace(text.Substring(2), "\\(.*$", "");
            var near = Index.Symbols.Values.Where(s => s.Id.Length > 2 && Regex.Replace(s.Id.Substring(2), "\\(.*$", "") == name).Take(8).ToList();
            if (near.Count == 1) return near[0];
            throw new UserException($"No symbol has the id {text}." + (near.Count > 0 ? " Did you mean:\n" + string.Join("\n", near.Select(s => $"  {s.Id}")) : " It may have been renamed or removed; use find."));
        }
        var hits = Match(text).ToList();
        var best = hits.Count > 0 ? hits.Max(h => h.score) : 0;
        var top = hits.Where(h => h.score == best).Select(h => h.sym).ToList();
        if (top.Count == 1 && best >= 80) return top[0];
        if (top.Count == 0) throw new UserException($"No symbol matches \"{text}\". Use find with part of the name.");
        throw new AmbiguousException(text, top.Take(12).ToList());
    }

    /// <summary>Like Resolve, but the overloads of one member count as one answer (refs, callers and impact of "the method").</summary>
    public List<Sym> ResolveGroup(string? text)
    {
        try { return new List<Sym> { Resolve(text) }; }
        catch (AmbiguousException ex) when (ex.Candidates.Count > 1 && ex.Candidates.All(c => !c.IsType && c.Name == ex.Candidates[0].Name && c.ContainerId == ex.Candidates[0].ContainerId))
        {
            return Index.Symbols.Values.Where(c => !c.IsType && c.Name == ex.Candidates[0].Name && c.ContainerId == ex.Candidates[0].ContainerId).ToList();
        }
    }

    static string GroupDisplay(List<Sym> g) => g.Count == 1 ? g[0].Display : $"{g[0].Display.Split('(')[0]} ({g.Count} overloads)";

    public sealed class AmbiguousException(string query, List<Sym> candidates) : Exception($"\"{query}\" matches {candidates.Count} symbols")
    {
        public readonly List<Sym> Candidates = candidates;
    }

    static readonly Regex Humps = new("[A-Z0-9]", RegexOptions.Compiled);

    IEnumerable<(Sym sym, int score)> Match(string q)
    {
        var dotted = q.Contains('.');
        var qn = q.TrimEnd(')').Split('(')[0];
        foreach (var s in Index.Symbols.Values)
        {
            var score = 0;
            if (dotted)
            {
                var d = s.Display.Split('(')[0];
                var full = s.Namespace.Length > 0 ? s.Namespace + "." + d : d;
                if (d == qn || full == qn) score = 100;
                else if (d.EndsWith("." + qn, StringComparison.Ordinal) || full.EndsWith("." + qn, StringComparison.Ordinal)) score = 95;
                else if (d.Equals(qn, StringComparison.OrdinalIgnoreCase) || d.EndsWith("." + qn, StringComparison.OrdinalIgnoreCase)) score = 85;
                else if (d.Contains(qn, StringComparison.OrdinalIgnoreCase)) score = 50;
            }
            else
            {
                if (s.Name == qn) score = 100;
                else if (s.Name.Equals(qn, StringComparison.OrdinalIgnoreCase)) score = 90;
                else if (s.Name.StartsWith(qn, StringComparison.OrdinalIgnoreCase)) score = 70;
                else if (qn.Length >= 2 && qn.All(char.IsUpper) && string.Concat(Humps.Matches(s.Name).Select(m => m.Value)).StartsWith(qn, StringComparison.Ordinal)) score = 65;
                else if (s.Name.Contains(qn, StringComparison.OrdinalIgnoreCase)) score = 50;
            }
            if (score > 0) yield return (s, score);
        }
    }

    // ---------------------------------------------------------------- find

    public object Find(string query, string? kind, string? project, int limit)
    {
        limit = Math.Clamp(limit, 1, 100);
        var hits = Match(query.Trim())
            .Where(h => kind == null || KindMatches(h.sym, kind))
            .Where(h => project == null || h.sym.Project.Contains(project, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(h => h.score).ThenByDescending(h => h.sym.IsType).ThenBy(h => h.sym.Name.Length).ThenBy(h => h.sym.Display, StringComparer.Ordinal)
            .ToList();
        return new
        {
            total = hits.Count,
            truncated = hits.Count > limit,
            items = hits.Take(limit).Select(h => Brief(h.sym)).ToList(),
        };
    }

    static bool KindMatches(Sym s, string kind) => kind.ToLowerInvariant() switch
    {
        "type" => s.IsType,
        "member" => !s.IsType,
        "method" => s.Kind is "method" or "ctor" or "operator",
        _ => s.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase),
    };

    // ---------------------------------------------------------------- info (definition + outline)

    async Task<ISymbol?> RoslynSymbol(Sym s)
    {
        var project = s.ProjectId != null ? Solution.GetProject(s.ProjectId) : null;
        if (project == null) return null;
        var comp = await project.GetCompilationAsync();
        return comp == null ? null : DocumentationCommentId.GetFirstSymbolForDeclarationId(s.Id, comp);
    }

    static string? Summary(ISymbol? s)
    {
        var xml = s?.GetDocumentationCommentXml();
        if (string.IsNullOrWhiteSpace(xml)) return null;
        try
        {
            var el = XElement.Parse(xml).Element("summary");
            if (el == null) return null;
            var text = string.Concat(el.Nodes().Select(n => n is XElement e ? (string?)e.Attribute("cref")?.Value.Split(':').Last() ?? e.Value : n.ToString()));
            text = Regex.Replace(text, "\\s+", " ").Trim();
            return text.Length > 400 ? text.Substring(0, 400) + "…" : text;
        }
        catch { return null; }
    }

    static readonly EdgeKind[] UseKinds = { EdgeKind.Call, EdgeKind.Read, EdgeKind.Write, EdgeKind.Create, EdgeKind.Ref, EdgeKind.Type };

    public async Task<object> Info(string symbol, int memberLimit)
    {
        Sym s;
        try { s = Resolve(symbol); }
        catch (UserException) when (MetadataInfo(symbol, memberLimit) is object outside) { return outside; }
        var rs = await RoslynSymbol(s);
        var incoming = Index.InOf(s.Id).ToList();
        var outgoing = Index.OutOf(s.Id).ToList();
        object? members = null;
        if (s.IsType)
        {
            var list = Index.MembersOf(s.Id).OrderBy(m => m.Main.File, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.Main.Line).ToList();
            var multiFile = s.Locs.Select(l => l.File).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
            members = new
            {
                total = list.Count,
                truncated = list.Count > memberLimit,
                byKind = list.GroupBy(m => m.Kind).ToDictionary(g => g.Key, g => g.Count()),
                items = list.Take(memberLimit).Select(m => new
                {
                    id = m.Id, kind = m.Kind, display = m.Display.StartsWith(s.Display + ".") ? m.Display.Substring(s.Display.Length + 1) : m.Display,
                    line = m.Main.Line, file = multiFile ? Rel(m.Main.File) : null,
                    uses = Index.InOf(m.Id).Count(e => UseKinds.Contains(e.Kind)),
                }).ToList(),
            };
        }
        return new
        {
            id = s.Id,
            kind = s.Kind,
            display = s.Display,
            signature = rs?.ToDisplayString(CodeIndex.SignatureFormat) ?? s.Display,
            summary = Summary(rs),
            ns = s.Namespace,
            project = s.Project,
            container = s.ContainerId != null && Index.Symbols.TryGetValue(s.ContainerId, out var c) ? c.Display : null,
            containerId = s.ContainerId,
            locations = s.Locs.Select(l => new { file = Rel(l.File), line = l.Line, start = l.Start, end = l.End }).ToList(),
            bases = outgoing.Where(e => e.Kind is EdgeKind.Inherit or EdgeKind.Implement or EdgeKind.Override).Select(e => e.To).Distinct().Select(Disp).ToList(),
            derived = incoming.Where(e => e.Kind is EdgeKind.Inherit or EdgeKind.Implement or EdgeKind.Override).Select(e => e.From).Distinct().Take(20).Select(Disp).ToList(),
            derivedTotal = incoming.Where(e => e.Kind is EdgeKind.Inherit or EdgeKind.Implement or EdgeKind.Override).Select(e => e.From).Distinct().Count(),
            usedBy = incoming.Where(e => UseKinds.Contains(e.Kind)).GroupBy(e => Kind(e.Kind)).ToDictionary(g => g.Key, g => g.Count()),
            usedByFiles = incoming.Where(e => UseKinds.Contains(e.Kind)).Select(e => e.File).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            uses = (s.IsType ? AllMembers(s.Id).Select(m => m.Id).Prepend(s.Id).SelectMany(Index.OutOf) : outgoing)
                .Where(e => UseKinds.Contains(e.Kind)).Select(e => e.To).Where(t => OwnerType(t) != s.Id && t != s.Id).Distinct().Count(),
            isTest = s.IsTest,
            hash = s.Hash,
            members,
        };
    }

    string Disp(string id) => Index.Symbols.TryGetValue(id, out var s) ? s.Display : id;

    // ---------------------------------------------------------------- info for outside code (BCL, packages, Unity)

    /// <summary>Compilations of only the references of a project (no source): cheap, shared by projects with the same references.</summary>
    readonly Dictionary<string, Compilation> probes = new();

    Compilation ProbeOf(Project p, out string key)
    {
        var refs = p.MetadataReferences.OfType<PortableExecutableReference>().Where(r => r.FilePath != null).ToList();
        key = CodeIndex.Sha(string.Join("|", refs.Select(r => r.FilePath).OrderBy(f => f, StringComparer.OrdinalIgnoreCase)));
        lock (probes)
        {
            if (!probes.TryGetValue(key, out var c)) probes[key] = c = CSharpCompilation.Create("probe", references: refs);
            return c;
        }
    }

    static IEnumerable<INamedTypeSymbol> TypesNamed(INamespaceSymbol root, string name, int max)
    {
        var found = 0;
        var stack = new Stack<INamespaceSymbol>();
        stack.Push(root);
        while (stack.Count > 0 && found < max)
        {
            var ns = stack.Pop();
            foreach (var t in ns.GetTypeMembers(name))
                if (t.DeclaredAccessibility == Accessibility.Public && found++ < max) yield return t;
            foreach (var child in ns.GetNamespaceMembers()) stack.Push(child);
        }
    }

    static List<ISymbol> FindOutside(Compilation c, string text)
    {
        var list = new List<ISymbol>();
        if (IdPattern.IsMatch(text)) { list.AddRange(DocumentationCommentId.GetSymbolsForDeclarationId(text, c)); return list; }
        var parts = Regex.Replace(text.Split('(')[0].Trim(), "<.*?>", "").Split('.', StringSplitOptions.RemoveEmptyEntries);
        for (var k = parts.Length; k >= 1 && list.Count == 0; k--)
        {
            var members = parts.Skip(k).ToArray();
            if (members.Length > 1) continue;                       // Type or Type.Member
            var typeName = string.Join(".", parts.Take(k));
            var types = new List<INamedTypeSymbol>();
            foreach (var n in Enumerable.Range(0, 5).Select(a => a == 0 ? typeName : typeName + "`" + a))
                types.AddRange(c.GetTypesByMetadataName(n).Where(t => t.DeclaredAccessibility == Accessibility.Public));
            if (types.Count == 0 && k == 1) types.AddRange(TypesNamed(c.GlobalNamespace, parts[0], 12));
            foreach (var t in types)
                if (members.Length == 0) list.Add(t);
                else list.AddRange(t.GetMembers(members[0]).Where(m => m.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected));
        }
        return list;
    }

    /// <summary>
    /// A type or member from outside the code (BCL, NuGet, Unity): its signature and, per project, which assembly
    /// (name, version, file) provides it. The same type from two assemblies is two different types to the compiler.
    /// </summary>
    object? MetadataInfo(string text, int memberLimit)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) return null;
        var hits = new Dictionary<string, (ISymbol sym, Dictionary<string, (string file, List<string> projects)> from)>();
        var probeHits = new Dictionary<string, List<ISymbol>>();
        foreach (var p in Solution.Projects.OrderBy(p => IsShadow(p)).ThenBy(p => p.Name))
        {
            var c = ProbeOf(p, out var key);
            if (!probeHits.TryGetValue(key, out var found)) probeHits[key] = found = FindOutside(c, text).Take(12).ToList();
            foreach (var s in found)
            {
                var id = CodeIndex.IdOf(s.OriginalDefinition) ?? s.ToDisplayString();
                var asm = s.ContainingAssembly;
                var ident = asm?.Identity.GetDisplayName() ?? "?";
                var file = asm != null && c.GetMetadataReference(asm) is PortableExecutableReference pe ? pe.FilePath ?? "" : "";
                if (!hits.TryGetValue(id, out var h)) hits[id] = h = (s, new());
                if (!h.from.TryGetValue(ident, out var f)) h.from[ident] = f = (file, new List<string>());
                f.projects.Add(p.Name + (IsShadow(p) ? " (copy)" : ""));
            }
        }
        if (hits.Count == 0) return null;
        return new
        {
            outside = true,
            query = text,
            items = hits.Values.Take(12).Select(h => new
            {
                id = CodeIndex.IdOf(h.sym.OriginalDefinition),
                kind = CodeIndex.KindOf(h.sym),
                display = h.sym.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
                signature = h.sym.ToDisplayString(CodeIndex.SignatureFormat),
                summary = Summary(h.sym),
                from = h.from.Select(kv => new { assembly = kv.Key, file = kv.Value.file, projects = kv.Value.projects }).ToList(),
                members = h.sym is INamedTypeSymbol t
                    ? t.GetMembers().Where(m => m.DeclaredAccessibility == Accessibility.Public && !m.IsImplicitlyDeclared && m is not IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove })
                        .Take(memberLimit).Select(m => m.ToDisplayString(CodeIndex.ShortFormat)).ToList()
                    : null,
            }).ToList(),
            splitTypes = hits.Values.Count(h => h.from.Count > 1),
        };
    }
    static string Kind(EdgeKind k) => k.ToString().ToLowerInvariant();

    // ---------------------------------------------------------------- body

    public async Task<object> Body(string symbol, int maxLines, int from)
    {
        var s = Resolve(symbol);
        maxLines = Math.Clamp(maxLines, 10, 600);
        var parts = new List<object>();
        var left = maxLines;
        var total = s.Locs.Sum(l => l.End - l.Start + 1);
        if (s.IsType && total > maxLines && from <= 0)
            throw new UserException($"{s.Display} spans {total} lines. Read its members one by one (info lists them), or pass from=<line> to page through it.");
        foreach (var l in s.Locs.OrderBy(l => l.File, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.Start))
        {
            var doc = DocOf(l.File);
            if (doc == null) continue;
            var text = await doc.GetTextAsync();
            var start = Math.Max(l.Start, from > 0 ? from : l.Start);
            // include the doc comment / attributes right above the declaration
            if (from <= 0)
                while (start > 1)
                {
                    var prev = text.Lines[start - 2].ToString().Trim();
                    if (prev.StartsWith("///") || prev.StartsWith("[")) start--;
                    else break;
                }
            var end = Math.Min(l.End, start + left - 1);
            if (start > l.End) continue;
            var lines = new List<string>();
            for (var i = start; i <= end && i <= text.Lines.Count; i++) lines.Add(text.Lines[i - 1].ToString());
            left -= lines.Count;
            parts.Add(new { file = Rel(l.File), start, end, more = end < l.End ? l.End - end : 0, text = string.Join("\n", lines) });
            if (left <= 0) break;
        }
        return new { id = s.Id, display = s.Display, parts };
    }

    // ---------------------------------------------------------------- references

    /// <summary>The symbol plus what it overrides or implements: a call through the interface reaches it too.</summary>
    List<string> WithBases(Sym s)
    {
        var list = new List<string> { s.Id };
        if (s.IsType) return list;
        var queue = new Queue<string>(list);
        while (queue.Count > 0 && list.Count < 20)
            foreach (var e in Index.OutOf(queue.Dequeue()))
                if (e.Kind is EdgeKind.Override or EdgeKind.Implement && !list.Contains(e.To)) { list.Add(e.To); queue.Enqueue(e.To); }
        return list;
    }

    static bool UseMatches(UseCtx u, string use) => use.ToLowerInvariant() switch
    {
        "ignored" => u is UseCtx.Ignored or UseCtx.Discarded,
        "discarded" => u == UseCtx.Discarded,
        "condition" => u == UseCtx.Condition,
        "assigned" => u == UseCtx.Assigned,
        "returned" => u == UseCtx.Returned,
        "argument" or "passed" => u == UseCtx.Argument,
        "used" => u is not (UseCtx.Ignored or UseCtx.Discarded),
        _ => throw new UserException($"Unknown use \"{use}\": ignored, discarded, condition, assigned, returned, argument or used."),
    };

    public object Refs(string symbol, string? kind, string? file, string? project, bool related, int limit, string? use = null)
    {
        var group = ResolveGroup(symbol);
        var s = group[0];
        var own = new HashSet<string>(group.Select(g => g.Id));
        limit = Math.Clamp(limit, 1, 200);
        var targets = (related ? group.SelectMany(WithBases) : group.Select(g => g.Id)).Distinct().ToList();
        var all = targets.SelectMany(t => Index.InOf(t))
            .Where(e => e.Kind is not (EdgeKind.Override or EdgeKind.Implement or EdgeKind.Inherit) || own.Contains(e.To))
            .Where(e => kind == null || Kind(e.Kind).Equals(kind, StringComparison.OrdinalIgnoreCase) || (kind == "access" && e.Kind is EdgeKind.Read or EdgeKind.Write))
            .Where(e => file == null || Rel(e.File).Contains(file.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
            .Where(e => project == null || (Index.Files.TryGetValue(e.File, out var f) && f.Project.Contains(project, StringComparison.OrdinalIgnoreCase)))
            .Where(e => use == null || (e.Kind is EdgeKind.Call or EdgeKind.Read or EdgeKind.Create && UseMatches(e.Use, use)))
            .OrderBy(e => e.File, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Line)
            .ToList();
        return new
        {
            id = group.Count == 1 ? s.Id : null,
            ids = group.Count > 1 ? group.Select(g => g.Id).ToList() : null,
            display = GroupDisplay(group),
            total = all.Count,
            truncated = all.Count > limit,
            byKind = all.GroupBy(e => Kind(e.Kind)).ToDictionary(g => g.Key, g => g.Count()),
            byProject = all.GroupBy(e => Index.Files.TryGetValue(e.File, out var f) ? f.Project : "?").ToDictionary(g => g.Key, g => g.Count()),
            byUse = all.Where(e => e.Use != UseCtx.None).GroupBy(e => CodeIndex.UseLabel(e.Use)!).ToDictionary(g => g.Key, g => g.Count()),
            files = all.Select(e => e.File).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            topFiles = all.GroupBy(e => e.File, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).Take(12).Select(g => new { file = Rel(g.Key), n = g.Count() }).ToList(),
            via = targets.Where(t => !own.Contains(t)).Select(Disp).ToList(),
            items = all.Take(limit).Select(e => new { file = Rel(e.File), line = e.Line, kind = Kind(e.Kind), use = CodeIndex.UseLabel(e.Use), from = Disp(e.From), fromId = e.From, via = !own.Contains(e.To) ? Disp(e.To) : null, to = group.Count > 1 ? Disp(e.To) : null }).ToList(),
        };
    }

    // ---------------------------------------------------------------- call hierarchy

    public object Calls(string symbol, string direction, int depth, int limit)
    {
        var group = ResolveGroup(symbol);
        var s = group[0];
        depth = Math.Clamp(depth, 1, 6);
        limit = Math.Clamp(limit, 1, 300);
        var up = !direction.StartsWith("o", StringComparison.OrdinalIgnoreCase); // in / callers (default) vs out / callees
        var start = s.IsType ? Index.MembersOf(s.Id).Select(m => m.Id).Prepend(s.Id).ToList() : group.Select(g => g.Id).ToList();
        var seen = new HashSet<string>(start);
        var items = new List<object>();
        var total = 0;
        var frontier = start;
        for (var d = 1; d <= depth && frontier.Count > 0; d++)
        {
            var next = new List<string>();
            foreach (var id in frontier)
            {
                IEnumerable<Edge> edges;
                if (up)
                {
                    var targets = Index.Symbols.TryGetValue(id, out var ss) ? WithBases(ss) : new List<string> { id };
                    edges = targets.SelectMany(t => Index.InOf(t)).Where(e => e.Kind is EdgeKind.Call or EdgeKind.Create or EdgeKind.Ref or EdgeKind.Read or EdgeKind.Write);
                }
                else edges = Index.OutOf(id).Where(e => e.Kind is EdgeKind.Call or EdgeKind.Create or EdgeKind.Ref);
                foreach (var g in edges.GroupBy(e => up ? e.From : e.To))
                {
                    if (!seen.Add(g.Key)) continue;
                    if (!up && Index.Symbols.TryGetValue(g.Key, out var t) && t.IsType) continue; // `new T()` also points at the ctor
                    total++;
                    next.Add(g.Key);
                    if (items.Count >= limit) continue;
                    var first = g.First();
                    var impls = up ? 0 : Index.InOf(g.Key).Count(e => e.Kind is EdgeKind.Implement or EdgeKind.Override);
                    items.Add(new
                    {
                        depth = d, id = g.Key, display = Disp(g.Key), parent = Disp(id), parentId = id, kind = Kind(first.Kind),
                        file = Rel(first.File), line = first.Line, sites = g.Count(),
                        use = up ? string.Join(", ", g.Select(e => CodeIndex.UseLabel(e.Use)).Where(x => x != null).Distinct()) is { Length: > 0 } u ? u : null : null,
                        implementations = impls > 0 ? impls : (int?)null,
                    });
                }
            }
            frontier = next;
        }
        var fields = up ? null : start.SelectMany(id => Index.OutOf(id)).Where(e => e.Kind is EdgeKind.Read or EdgeKind.Write)
            .GroupBy(e => e.To).Select(g => new { display = Disp(g.Key), access = string.Join("+", g.Select(e => Kind(e.Kind)).Distinct()) }).Take(40).ToList();
        return new { id = group.Count == 1 ? s.Id : null, display = GroupDisplay(group), direction = up ? "in" : "out", total, truncated = total > items.Count, items, touches = fields };
    }
}
