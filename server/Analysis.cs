using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Rename;
using Microsoft.CodeAnalysis.Text;

namespace CodeIntel;

/// <summary>Fences, impact / test selection, diagnostics, rename, hashes, status.</summary>
sealed partial class Host
{
    // ---------------------------------------------------------------- fence

    public sealed class FenceOptions
    {
        public List<string> Entries = new();
        public int Depth = 4;
        public int HubLimit = 30;
        public List<string> Scope = new();   // namespace or folder prefixes the fence may grow into
        public List<string> Stop = new();    // symbols / namespaces / folders never to enter
        public bool Tests;                   // let the fence grow into test code
        public int Limit = 25;
        public bool Full;                    // every row (for writing the whole fence to a file)
        public List<string> Check = new();   // symbol ids to hold against the fence (a memory node's symbols)
    }

    string ProjectOfFile(string file) => Index.Files.TryGetValue(file, out var f) ? f.Project : "?";

    bool PrefixMatch(Sym s, string p)
    {
        p = p.Trim();
        if (p.Length == 0) return false;
        if (s.Id == p) return true;
        if (p.Contains('/') || p.Contains('\\'))
        {
            var rel = Rel(s.Main.File);
            return rel.StartsWith(p.Replace('\\', '/').TrimStart('/'), StringComparison.OrdinalIgnoreCase);
        }
        var full = (s.Namespace.Length > 0 ? s.Namespace + "." : "") + s.Display.Split('(')[0];
        return full.Equals(p, StringComparison.Ordinal) || full.StartsWith(p + ".", StringComparison.Ordinal) || s.Display.Split('(')[0] == p || s.Display.StartsWith(p + ".", StringComparison.Ordinal);
    }

    static readonly EdgeKind[] FollowKinds = { EdgeKind.Call, EdgeKind.Create, EdgeKind.Read, EdgeKind.Write, EdgeKind.Ref };

    public object Fence(FenceOptions o)
    {
        if (o.Entries.Count == 0) throw new UserException("Give at least one entry point (a symbol id or name).");
        var entries = o.Entries.SelectMany(ResolveGroup).ToList();
        var inside = new Dictionary<string, int>();            // id -> depth reached
        var why = new Dictionary<string, string>();             // outside id -> why the fence stopped there
        var queue = new Queue<string>();
        void Enter(string id, int d)
        {
            if (inside.ContainsKey(id)) return;
            inside[id] = d;
            queue.Enqueue(id);
        }
        foreach (var e in entries)
        {
            Enter(e.Id, 0);
            if (e.IsType)
                foreach (var m in AllMembers(e.Id)) Enter(m.Id, 0);
        }
        var entryIds = new HashSet<string>(inside.Keys);
        int FanIn(string id) => Index.InOf(id).Where(e => FollowKinds.Contains(e.Kind)).Select(e => e.From).Distinct().Count();

        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            var d = inside[id];
            var next = Index.OutOf(id).Where(e => FollowKinds.Contains(e.Kind)).Select(e => e.To).ToList();
            // a call to an interface / virtual member may land in any implementation: follow them while they are few
            var impls = Index.InOf(id).Where(e => e.Kind is EdgeKind.Implement or EdgeKind.Override).Select(e => e.From).Distinct().ToList();
            if (impls.Count <= o.HubLimit) next.AddRange(impls);
            foreach (var t in next.Distinct())
            {
                if (inside.ContainsKey(t) || !Index.Symbols.TryGetValue(t, out var ts)) continue;
                if (ts.IsType) continue; // `new T()` also points at the type; its members are what count
                string? stop = null;
                if (o.Stop.Any(p => PrefixMatch(ts, p))) stop = "stop";
                else if (o.Scope.Count > 0 && !o.Scope.Any(p => PrefixMatch(ts, p))) stop = "scope";
                else if (!o.Tests && Index.TestProjects.Contains(ts.Project)) stop = "tests";
                else if (d + 1 > o.Depth) stop = "depth";
                else if (FanIn(t) > o.HubLimit) stop = "shared";
                if (stop != null) { why.TryAdd(t, stop); continue; }
                Enter(t, d + 1);
            }
        }

        var insideSyms = inside.Keys.Select(id => Index.Symbols[id]).ToList();
        var files = insideSyms.SelectMany(s => s.Locs.Select(l => (l.File, s))).GroupBy(x => x.File, StringComparer.OrdinalIgnoreCase)
            .Select(g => new { file = g.Key, n = g.Count(), types = g.Select(x => TypeName(x.s)).Distinct().Take(6).ToList() })
            .OrderByDescending(x => x.n).ToList();

        // border in: code outside that touches the inside
        var borderIn = insideSyms.SelectMany(s => Index.InOf(s.Id))
            .Where(e => FollowKinds.Contains(e.Kind) && !inside.ContainsKey(e.From))
            .ToList();
        var insideFileSet = new HashSet<string>(files.Select(f => f.file), StringComparer.OrdinalIgnoreCase);
        var borderInByFile = borderIn.GroupBy(e => e.File, StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                file = Rel(g.Key),
                project = ProjectOfFile(g.Key),
                n = g.Count(),
                // a file the fence is also in (another member of an inside type): not really outside
                alsoInside = insideFileSet.Contains(g.Key),
                test = Index.Files.TryGetValue(g.Key, out var f) && Index.TestProjects.Contains(f.Project),
                examples = g.GroupBy(e => (e.From, e.To)).Take(3).Select(x => new { from = Disp(x.Key.From), to = Disp(x.Key.To), line = x.First().Line, kind = Kind(x.First().Kind), sites = x.Count() }).ToList(),
            })
            .OrderBy(x => x.alsoInside).ThenBy(x => x.test).ThenByDescending(x => x.n).ToList();

        // border out: what the inside depends on but the fence did not take in
        var outEdges = insideSyms.SelectMany(s => Index.OutOf(s.Id))
            .Where(e => (FollowKinds.Contains(e.Kind) || e.Kind == EdgeKind.Type) && !inside.ContainsKey(e.To) && Index.Symbols.ContainsKey(e.To))
            .Where(e => !(Index.Symbols[e.To].IsType && e.Kind == EdgeKind.Create))
            .ToList();
        var outUses = outEdges.Select(e => e.To).ToList();
        // which inside files use each outside type (the fence graph draws these lines)
        var usersOf = outEdges.GroupBy(e => OwnerType(e.To))
            .ToDictionary(g => g.Key, g => g.GroupBy(e => Rel(e.File)).OrderByDescending(x => x.Count()).Take(4).Select(x => x.Key).ToList());
        // implementations the fence did not enter (a call through an inside interface may land there)
        var outSet = new HashSet<string>(outUses);
        outUses.AddRange(why.Keys.Where(id => !outSet.Contains(id)));
        var borderOut = outUses
            .GroupBy(OwnerType)
            .Select(g => new
            {
                type = Disp(g.Key),
                project = Index.Symbols.TryGetValue(g.Key, out var ts) ? ts.Project : "?",
                n = g.Count(),
                reason = string.Join(",", g.Select(t => why.TryGetValue(t, out var w) ? w : Index.Symbols[t].IsType ? "type" : "other").Distinct().OrderBy(x => x)),
                members = g.Where(t => t != g.Key).Distinct().Take(6).Select(ShortMember).ToList(),
                users = usersOf.TryGetValue(g.Key, out var u) ? u : new List<string>(),
            })
            .OrderByDescending(x => x.n).ToList();

        var limit = o.Full ? int.MaxValue : Math.Clamp(o.Limit, 5, 200);

        // shared state: static fields / properties the inside reads or writes. A fence that touches them is not
        // self-contained: other code sees (or changes) the same values. Mutable ones first.
        var state = insideSyms.SelectMany(s => Index.OutOf(s.Id)).Where(e => e.Kind is EdgeKind.Read or EdgeKind.Write)
            .GroupBy(e => e.To)
            .Select(g => (g, sym: Index.Symbols.TryGetValue(g.Key, out var x) ? x : null))
            .Where(x => x.sym != null && x.sym.Has(Mod.Static) && !x.sym.Has(Mod.Const) && x.sym.Kind is "field" or "property" or "event")
            .Select(x =>
            {
                var allWrites = Index.InOf(x.sym!.Id).Where(e => e.Kind == EdgeKind.Write).ToList();
                var mutable = x.sym.Kind == "property" ? allWrites.Count > 0 : !x.sym.Has(Mod.ReadOnly);
                return new
                {
                    symbol = Disp(x.sym.Id), id = x.sym.Id, kind = x.sym.Kind,
                    mutable,
                    owned = inside.ContainsKey(x.sym.Id),
                    reads = x.g.Count(e => e.Kind == EdgeKind.Read), writes = x.g.Count(e => e.Kind == EdgeKind.Write),
                    writtenOutside = allWrites.Count(e => !inside.ContainsKey(e.From)),
                    file = Rel(x.sym.Main.File), line = x.sym.Main.Line,
                };
            })
            .OrderByDescending(x => x.mutable).ThenByDescending(x => x.writtenOutside).ThenByDescending(x => x.writes + x.reads).ToList();

        // a memory node's symbols held against the fence: which it covers, and which inside files the node never names
        object? check = null;
        if (o.Check.Count > 0)
        {
            var ids = o.Check.Where(Index.Symbols.ContainsKey).Distinct().ToList();
            var nodeFiles = new HashSet<string>(ids.SelectMany(id => Index.Symbols[id].Locs.Select(l => l.File)), StringComparer.OrdinalIgnoreCase);
            // a type in the node counts for its members
            bool In(string id) => inside.ContainsKey(id) || (Index.Symbols[id].IsType && AllMembers(id).Any(m => inside.ContainsKey(m.Id)));
            check = new
            {
                total = o.Check.Count,
                unknown = o.Check.Where(id => !Index.Symbols.ContainsKey(id)).ToList(),
                inside = ids.Where(In).Select(Disp).ToList(),
                outside = ids.Where(id => !In(id)).Select(id => new { symbol = Disp(id), file = Rel(Index.Symbols[id].Main.File), project = Index.Symbols[id].Project }).ToList(),
                filesNotInNode = files.Where(f => !nodeFiles.Contains(f.file)).Select(f => new { file = Rel(f.file), f.n }).ToList(),
            };
        }
        // the fence's surface: inside symbols the outside touches most (what an interface would have to offer)
        var surface = borderIn.GroupBy(e => e.To).Select(g => new
            {
                symbol = Disp(g.Key), id = g.Key, n = g.Count(),
                files = g.Select(e => e.File).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                kinds = string.Join("+", g.Select(e => Kind(e.Kind)).Distinct()),
            })
            .OrderByDescending(x => x.files).ThenByDescending(x => x.n).Take(limit).ToList();
        return new
        {
            entries = entries.Select(e => e.Display).ToList(),
            metrics = new
            {
                insideSymbols = insideSyms.Count,
                insideTypes = insideSyms.Select(TypeName).Distinct().Count(),
                insideFiles = files.Count,
                borderInEdges = borderIn.Count,
                borderInFiles = borderInByFile.Count(b => !b.alsoInside),
                borderInMixedFiles = borderInByFile.Count(b => b.alsoInside),
                borderInSymbols = borderIn.Select(e => e.From).Distinct().Count(),
                borderOutTypes = borderOut.Count,
                sharedStops = why.Count(kv => kv.Value == "shared"),
                depthStops = why.Count(kv => kv.Value == "depth"),
                staticState = state.Count,
                mutableState = state.Count(x => x.mutable),
            },
            options = new { depth = o.Depth, hubLimit = o.HubLimit, scope = o.Scope, stop = o.Stop, tests = o.Tests },
            inside = files.Take(limit).Select(f => new { file = Rel(f.file), project = ProjectOfFile(f.file), f.n, f.types }).ToList(),
            insideFileList = files.Select(f => Rel(f.file)).ToList(),
            surface,
            borderIn = borderInByFile.Take(limit).ToList(),
            borderOut = borderOut.Take(limit).ToList(),
            state = state.Take(limit).ToList(),
            check,
            truncated = files.Count > limit || borderInByFile.Count > limit || borderOut.Count > limit || state.Count > limit,
        };
    }

    IEnumerable<Sym> AllMembers(string typeId)
    {
        foreach (var m in Index.MembersOf(typeId))
        {
            yield return m;
            if (m.IsType) foreach (var n in AllMembers(m.Id)) yield return n;
        }
    }

    string TypeName(Sym s) => s.IsType ? s.Display : s.ContainerId != null ? Disp(s.ContainerId) : s.Display;
    string OwnerType(string id) => Index.Symbols.TryGetValue(id, out var s) && !s.IsType && s.ContainerId != null ? s.ContainerId : id;
    string ShortMember(string id)
    {
        if (!Index.Symbols.TryGetValue(id, out var s)) return id;
        return s.ContainerId != null && Index.Symbols.TryGetValue(s.ContainerId, out var c) && s.Display.StartsWith(c.Display + ".") ? s.Display.Substring(c.Display.Length + 1) : s.Display;
    }

    // ---------------------------------------------------------------- impact + tests

    // ---------------------------------------------------------------- dispatch (commands, messages)

    /// <summary>
    /// The case a call sits under: "case CommandKind.Place:", "case PlaceCommand p:", "Kind.Place =>", "if (cmd.Kind == Kind.Place)".
    /// Those values (enum members, constants, pattern types) are what selects the handler at run time.
    /// </summary>
    static List<ISymbol> KeysAbove(SemanticModel model, SyntaxNode n)
    {
        for (var a = n.Parent; a != null && a is not MemberDeclarationSyntax; a = a.Parent)
        {
            IEnumerable<SyntaxNode> keyNodes = a switch
            {
                SwitchSectionSyntax s => s.Labels.Select(l => l switch { CaseSwitchLabelSyntax c => (SyntaxNode?)c.Value, CasePatternSwitchLabelSyntax p => p.Pattern, _ => null }).Where(x => x != null).Select(x => x!),
                SwitchExpressionArmSyntax arm => new SyntaxNode[] { arm.Pattern },
                IfStatementSyntax i when i.Statement.Span.Contains(n.Span) => new SyntaxNode[] { i.Condition },
                _ => Array.Empty<SyntaxNode>(),
            };
            var keys = new List<ISymbol>();
            foreach (var k in keyNodes.SelectMany(k => k.DescendantNodesAndSelf()).OfType<SimpleNameSyntax>())
            {
                var sym = model.GetSymbolInfo(k).Symbol;
                if (sym is IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum } or IFieldSymbol { IsConst: true }) keys.Add(sym);
                else if (sym is INamedTypeSymbol { TypeKind: not TypeKind.Enum } t && k.Ancestors().TakeWhile(x => x != a).Any(x => x is PatternSyntax)) keys.Add(t);
            }
            if (keys.Count > 0) return keys;
        }
        return new List<ISymbol>();
    }

    /// <summary>Handlers chosen by a switch on a command / message: the keys that select them and the members that switch.</summary>
    async Task<List<(string key, string dispatcher, string handler)>> DispatchOf(IEnumerable<string> handlers)
    {
        var found = new List<(string, string, string)>();
        var sites = 0;
        foreach (var h in handlers)
            foreach (var e in Index.InOf(h).Where(e => e.Kind == EdgeKind.Call).ToList())
            {
                if (sites++ >= 80) return found.Distinct().ToList();
                if (!Index.Symbols.TryGetValue(e.From, out var caller) || caller.Cx < 3) continue;   // no branches: not a dispatcher
                var m = await ModelOf(e.File);
                if (m == null) continue;
                var (model, root, _) = m.Value;
                var text = root.SyntaxTree.GetText();
                if (e.Line < 1 || e.Line > text.Lines.Count) continue;
                foreach (var inv in root.DescendantNodes(text.Lines[e.Line - 1].Span).OfType<InvocationExpressionSyntax>())
                {
                    if (model.GetSymbolInfo(inv).Symbol is not IMethodSymbol ms || CodeIndex.IdOf((ms.ReducedFrom ?? ms).OriginalDefinition) != h) continue;
                    foreach (var k in KeysAbove(model, inv))
                        if (CodeIndex.IdOf(k.OriginalDefinition) is string kid && Index.Symbols.ContainsKey(kid)) found.Add((kid, e.From, h));
                    break;
                }
            }
        return found.Distinct().ToList();
    }

    public async Task<object> Impact(List<string> symbols, int depth, int limit)
    {
        if (symbols.Count == 0) throw new UserException("Give the symbol(s) you are changing.");
        depth = Math.Clamp(depth, 1, 10);
        limit = Math.Clamp(limit, 5, 200);
        var roots = symbols.SelectMany(ResolveGroup).ToList();
        var reached = new Dictionary<string, int>();
        var queue = new Queue<string>();
        foreach (var r in roots)
        {
            reached[r.Id] = 0;
            queue.Enqueue(r.Id);
            if (r.IsType) foreach (var m in AllMembers(r.Id)) if (reached.TryAdd(m.Id, 0)) queue.Enqueue(m.Id);
        }
        const int Cap = 20000;
        while (queue.Count > 0 && reached.Count < Cap)
        {
            var id = queue.Dequeue();
            var d = reached[id];
            if (d >= depth) continue;
            var sources = new List<string>();
            var targets = Index.Symbols.TryGetValue(id, out var s) ? WithBases(s) : new List<string> { id };
            foreach (var t in targets)
                foreach (var e in Index.InOf(t))
                    if (e.Kind is not (EdgeKind.Implement or EdgeKind.Override) || e.To == id) sources.Add(e.From);
            foreach (var f in sources.Distinct())
                if (reached.TryAdd(f, d + 1)) queue.Enqueue(f);
        }
        var affected = reached.Where(kv => kv.Value > 0 && Index.Symbols.ContainsKey(kv.Key)).Select(kv => (sym: Index.Symbols[kv.Key], d: kv.Value)).ToList();
        var tests = affected.Where(a => a.sym.IsTest).Select(a => a.sym).ToList();

        // through dispatch: the change runs when a command / message of some kind arrives (a switch selects the handler).
        // The tests that build that kind of command exercise it, even when the call chain from the test is long.
        var handlers = reached.Where(kv => kv.Value <= 2 && Index.Symbols.TryGetValue(kv.Key, out var hs) && !hs.IsType && !hs.IsTest && hs.Kind == "method")
            .OrderBy(kv => kv.Value).Select(kv => kv.Key).Take(40).ToList();
        var dispatch = await DispatchOf(handlers);
        var dispatchers = new HashSet<string>(dispatch.Select(x => x.dispatcher));
        var viaDispatch = new List<object>();
        var known = new HashSet<string>(tests.Select(t => t.Id));
        foreach (var g in dispatch.GroupBy(x => x.key))
        {
            var seen = new HashSet<string>();
            var frontier = Index.InOf(g.Key).Where(e => e.Kind is EdgeKind.Read or EdgeKind.Type or EdgeKind.Create or EdgeKind.Ref or EdgeKind.Call)
                .Select(e => e.From).Where(f => !dispatchers.Contains(f)).Distinct().ToList();
            var found = new List<Sym>();
            for (var d = 0; d < 4 && frontier.Count > 0; d++)
            {
                var next = new List<string>();
                foreach (var f in frontier)
                {
                    if (!seen.Add(f) || !Index.Symbols.TryGetValue(f, out var fs)) continue;
                    if (fs.IsTest) { found.Add(fs); continue; }
                    next.AddRange(WithBases(fs).SelectMany(Index.InOf).Where(e => e.Kind is EdgeKind.Call or EdgeKind.Create or EdgeKind.Ref or EdgeKind.Read).Select(e => e.From).Where(x => !dispatchers.Contains(x)));
                }
                frontier = next.Distinct().ToList();
            }
            foreach (var t in found) if (known.Add(t.Id)) tests.Add(t);
            viaDispatch.Add(new
            {
                key = Disp(g.Key),
                switchIn = g.Select(x => Disp(x.dispatcher)).Distinct().Take(3).ToList(),
                handler = g.Select(x => Disp(x.handler)).Distinct().Take(3).ToList(),
                tests = found.Count,
                names = found.Take(8).Select(t => t.Display.Split('(')[0]).ToList(),
            });
        }
        // test classes whose fixtures reach the change (setup code) count as covering it too
        var testRuns = tests.GroupBy(t => t.Project).Select(g =>
        {
            var proj = Projects.FirstOrDefault(p => p.Name == g.Key && !p.Shadow);
            var byType = g.GroupBy(t => t.ContainerId ?? "").ToList();
            var names = byType.SelectMany(bt =>
            {
                var type = Index.Symbols.TryGetValue(bt.Key, out var ts) ? ts : null;
                var allTests = type == null ? 0 : Index.MembersOf(type.Id).Count(m => m.IsTest);
                var typeName = type == null ? "" : (type.Namespace.Length > 0 ? type.Namespace + "." : "") + type.Display;
                return type != null && bt.Count() == allTests && allTests > 1
                    ? new[] { typeName }
                    : bt.Select(t => (t.Namespace.Length > 0 ? t.Namespace + "." : "") + t.Display.Split('(')[0]);
            }).Distinct().ToList();
            var unity = proj != null && Unity.Find(Path.GetDirectoryName(proj.FilePath)!) != null;
            var filter = string.Join("|", names.Select(n => "FullyQualifiedName~" + n));
            return new
            {
                project = g.Key,
                tests = g.Count(),
                unity,
                command = unity
                    ? $"Unity Test Runner: -runTests -testFilter \"{string.Join(";", names)}\""
                    : $"dotnet test \"{(proj != null ? Rel(proj.FilePath) : g.Key)}\" --filter \"{filter}\"",
                names = names.Take(limit).ToList(),
            };
        }).ToList();
        return new
        {
            changed = roots.Select(r => r.Display).ToList(),
            depth,
            capped = reached.Count >= Cap,
            affectedSymbols = affected.Count,
            affectedFiles = affected.SelectMany(a => a.sym.Locs.Select(l => l.File)).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            byProject = affected.GroupBy(a => a.sym.Project).ToDictionary(g => g.Key, g => g.Count()),
            byDepth = affected.GroupBy(a => a.d).OrderBy(g => g.Key).ToDictionary(g => g.Key.ToString(), g => g.Count()),
            direct = affected.Where(a => a.d == 1 && !a.sym.IsTest).OrderBy(a => a.sym.Main.File, StringComparer.OrdinalIgnoreCase).Take(limit).Select(a => Brief(a.sym)).ToList(),
            tests = tests.Count,
            testRuns,
            dispatch = viaDispatch,
            noTests = tests.Count == 0,
        };
    }

    // ---------------------------------------------------------------- diagnostics

    public async Task<object> Diagnostics(string? file, string? project, string minSeverity, bool analyzers, int limit)
    {
        limit = Math.Clamp(limit, 1, 300);
        var min = minSeverity.ToLowerInvariant() switch { "error" => DiagnosticSeverity.Error, "info" => DiagnosticSeverity.Info, _ => DiagnosticSeverity.Warning };
        var list = new List<Diagnostic>();
        var sw = Stopwatch.StartNew();
        if (!string.IsNullOrWhiteSpace(file))
        {
            var path = ResolveFile(file);
            var doc = DocOf(path) ?? throw new UserException($"{file} is not part of any loaded project.");
            var comp = (await doc.Project.GetCompilationAsync())!;
            var tree = (await doc.GetSyntaxTreeAsync())!;
            var model = comp.GetSemanticModel(tree);
            list.AddRange(model.GetDiagnostics());
            if (analyzers)
            {
                var withA = WithAnalyzers(doc.Project, comp);
                if (withA != null)
                {
                    list.AddRange(await withA.GetAnalyzerSyntaxDiagnosticsAsync(tree, CancellationToken.None));
                    list.AddRange(await withA.GetAnalyzerSemanticDiagnosticsAsync(model, null, CancellationToken.None));
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(project))
        {
            var real = Solution.Projects.Where(x => !IsShadow(x)).ToList();
            var p = real.FirstOrDefault(x => x.Name.Equals(project, StringComparison.OrdinalIgnoreCase))
                    ?? real.FirstOrDefault(x => x.Name.Contains(project, StringComparison.OrdinalIgnoreCase))
                    ?? throw new UserException($"No project named {project}. Projects: {string.Join(", ", real.Select(x => x.Name))}");
            var comp = (await p.GetCompilationAsync())!;
            list.AddRange(comp.GetDiagnostics());
            if (analyzers)
            {
                var withA = WithAnalyzers(p, comp);
                if (withA != null) list.AddRange(await withA.GetAnalyzerDiagnosticsAsync());
            }
        }
        else throw new UserException("Give a file or a project.");
        var shown = list.Where(d => d.Severity >= min && !d.IsSuppressed && d.Location.IsInSource)
            .GroupBy(d => (d.Id, d.Location.SourceSpan.Start, d.Location.SourceTree?.FilePath)).Select(g => g.First())
            .OrderByDescending(d => d.Severity).ThenBy(d => d.Location.SourceTree?.FilePath).ThenBy(d => d.Location.SourceSpan.Start).ToList();
        return new
        {
            total = shown.Count,
            ms = sw.ElapsedMilliseconds,
            bySeverity = shown.GroupBy(d => d.Severity.ToString().ToLowerInvariant()).ToDictionary(g => g.Key, g => g.Count()),
            byCode = shown.GroupBy(d => d.Id).OrderByDescending(g => g.Count()).Take(15).ToDictionary(g => g.Key, g => g.Count()),
            truncated = shown.Count > limit,
            items = shown.Take(limit).Select(d =>
            {
                var span = d.Location.GetLineSpan();
                return new { file = Rel(Paths.Norm(span.Path)), line = span.StartLinePosition.Line + 1, col = span.StartLinePosition.Character + 1, severity = d.Severity.ToString().ToLowerInvariant(), code = d.Id, message = d.GetMessage() };
            }).ToList(),
        };
    }

    static CompilationWithAnalyzers? WithAnalyzers(Project p, Compilation comp)
    {
        var analyzers = p.AnalyzerReferences.SelectMany(r =>
        {
            try { return r.GetAnalyzers(LanguageNames.CSharp); } catch { return Enumerable.Empty<DiagnosticAnalyzer>(); }
        }).ToImmutableArray();
        if (analyzers.Length == 0) return null;
        return comp.WithAnalyzers(analyzers, new CompilationWithAnalyzersOptions(p.AnalyzerOptions, onAnalyzerException: null, concurrentAnalysis: false, logAnalyzerExecutionTime: false));
    }

    string ResolveFile(string file)
    {
        var f = file.Replace('/', Path.DirectorySeparatorChar);
        var full = Path.IsPathRooted(f) ? Paths.Norm(f) : Paths.Norm(Path.Combine(Root, f));
        if (File.Exists(full)) return full;
        var hits = Index.Files.Keys.Where(k => k.EndsWith(Path.DirectorySeparatorChar + f.TrimStart(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)).ToList();
        if (hits.Count == 1) return hits[0];
        if (hits.Count > 1) throw new UserException($"{file} matches {hits.Count} files: {string.Join(", ", hits.Take(5).Select(Rel))}");
        throw new UserException($"No file {file} in {Root}.");
    }

    // ---------------------------------------------------------------- rename (the only writer)

    public async Task<object> Rename(string symbol, string newName, bool apply, bool force)
    {
        var s = Resolve(symbol);
        if (!SyntaxFacts.IsValidIdentifier(newName)) throw new UserException($"\"{newName}\" is not a valid C# name.");
        if (s.Kind is "ctor" or "static ctor" or "finalizer" or "operator") throw new UserException($"A {s.Kind} cannot be renamed; rename its type.");
        var rs = await RoslynSymbol(s) ?? throw new UserException($"Roslyn cannot find {s.Display} right now.");
        var before = Solution;
        var after = await Renamer.RenameSymbolAsync(before, rs, new SymbolRenameOptions(RenameOverloads: false, RenameInStrings: false, RenameInComments: false, RenameFile: false), newName);
        var changes = new List<(string path, SourceText text, int edits)>();
        foreach (var pc in after.GetChanges(before).GetProjectChanges())
            foreach (var id in pc.GetChangedDocuments(onlyGetDocumentsWithTextChanges: true))
            {
                var nd = after.GetDocument(id)!;
                var od = before.GetDocument(id)!;
                var nt = await nd.GetTextAsync();
                var ot = await od.GetTextAsync();
                var edits = nt.GetTextChanges(ot).Count;
                if (nd.FilePath == null) continue;
                var path = Paths.Norm(nd.FilePath);
                if (!Paths.Under(path, Root)) throw new UserException($"The rename would change {path}, outside {Root}. Not doing it.");
                if (changes.Any(c => Paths.Cmp.Equals(c.path, path))) continue;
                changes.Add((path, nt, edits));
            }
        // new compile errors in the changed projects = the rename broke something (a clash, a hidden use)
        var newErrors = new List<string>();
        foreach (var pid in after.GetChanges(before).GetProjectChanges().Select(pc => pc.ProjectId).Distinct())
        {
            var oc = await before.GetProject(pid)!.GetCompilationAsync();
            var nc = await after.GetProject(pid)!.GetCompilationAsync();
            var oldKeys = new HashSet<string>(oc!.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id + d.GetMessage()));
            foreach (var d in nc!.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error))
                if (!oldKeys.Contains(d.Id + d.GetMessage()) && newErrors.Count < 10)
                {
                    var span = d.Location.GetLineSpan();
                    newErrors.Add($"{Rel(Paths.Norm(span.Path))}:{span.StartLinePosition.Line + 1} {d.Id} {d.GetMessage()}");
                }
        }
        var applied = false;
        if (apply)
        {
            if (newErrors.Count > 0 && !force) throw new UserException("The rename would add compile errors (not applied):\n" + string.Join("\n", newErrors));
            foreach (var (path, text, _) in changes)
            {
                var enc = text.Encoding ?? new UTF8Encoding(false);
                using (var w = new StreamWriter(path, false, enc)) text.Write(w);
            }
            Solution = after;
            foreach (var (path, _, _) in changes) await ReindexAsync(path);
            applied = true;
        }
        return new
        {
            symbol = s.Display,
            newName,
            applied,
            files = changes.Select(c => new { file = Rel(c.path), edits = c.edits }).ToList(),
            totalEdits = changes.Sum(c => c.edits),
            newErrors,
        };
    }

    // ---------------------------------------------------------------- for other modules

    public object Hashes(List<string> ids) => ids.Distinct().ToDictionary(id => id, id =>
        Index.Symbols.TryGetValue(id, out var s)
            ? (object)new { hash = s.Hash, display = s.Display, kind = s.Kind, file = Rel(s.Main.File), line = s.Main.Line }
            : null!);

    /// <summary>
    /// Names written in prose (a memory note): which are code, by exact name or Type.Member. Unknown words are just words;
    /// "Type.Member" whose type exists but member does not is reported (renamed, removed, or a typo).
    /// </summary>
    public object Mentions(List<string> names) => names.Distinct().Take(400).Select(n =>
    {
        var q = n.Trim().TrimEnd(')').Split('(')[0];
        var ids = Match(q).Where(h => h.score >= 95 && h.sym.Kind is not ("ctor" or "static ctor")).Select(h => h.sym).OrderBy(s => s.IsType ? 0 : 1).Select(s => s.Id).Take(4).ToList();
        var dot = q.LastIndexOf('.');
        var typeExists = ids.Count == 0 && dot > 0 && Match(q[..dot]).Any(h => h.score >= 95 && h.sym.IsType);
        return (object)new { name = n, ids, display = ids.Count > 0 ? Index.Symbols[ids[0]].Display : null, typeExists };
    }).ToList();

    /// <summary>Names or ids to symbols with their hashes; ambiguous / unknown ones come back with candidates.</summary>
    public object ResolveMany(List<string> refs) => refs.Select(r =>
    {
        try
        {
            // the overloads of one member come back together: "Economy.TrySpend" means all of them
            var g = ResolveGroup(r);
            var s = g[0];
            return (object)new
            {
                query = r, id = s.Id, kind = s.Kind, display = s.Display, file = Rel(s.Main.File), line = s.Main.Line, hash = s.Hash,
                symbols = g.Select(x => new { id = x.Id, kind = x.Kind, display = x.Display, file = Rel(x.Main.File), line = x.Main.Line, hash = x.Hash }).ToList(),
            };
        }
        catch (AmbiguousException ex)
        {
            return new { query = r, error = ex.Message, candidates = ex.Candidates.Select(c => new { id = c.Id, kind = c.Kind, display = c.Display, file = Rel(c.Main.File), line = c.Main.Line }).ToList() };
        }
        catch (UserException ex) { return new { query = r, error = ex.Message }; }
    }).ToList();

    public object Status()
    {
        var proc = Process.GetCurrentProcess();
        int pendingFiles;
        bool pendingReload;
        lock (pending) { pendingFiles = pending.Count; pendingReload = reloadPending; }
        var byKey = Projects.GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.First());
        return new
        {
            root = Root,
            state = State,
            progress = Progress,
            error = Error,
            solutions = Solutions.Select(Rel).ToList(),
            projects = Projects.Select(p => new
            {
                name = p.Name, file = Rel(p.FilePath), docs = p.Docs.Count, unity = p.UnityAsmdefDir != null, test = Index.TestProjects.Contains(p.Name),
                assembly = p.AssemblyName, net = p.CoreLabel(), lang = p.LangVersion, sdk = p.SdkStyle,
                shadowOf = p.Shadow && p.ShadowOf != null && byKey.TryGetValue(p.ShadowOf, out var c) ? c.Name : null,
                refs = p.ProjectRefs.Select(r => byKey.TryGetValue(r.Path, out var x) ? x.Name : r.Path).ToList(),
            }).ToList(),
            notes = Notes,
            indexVersion = IndexVersion,
            lastUpdateMs = LastUpdateMs,
            pendingFiles,
            reloading = Reloading || pendingReload,
            generation = Generation,
            files = Index.Files.Count,
            symbols = Index.Symbols.Count,
            edges = Index.EdgeCount,
            readMs = ReadMs,
            indexMs = IndexMs,
            fromCache = FromCache,
            readyAt = ReadyAt,
            lastUpdate = LastUpdate,
            memoryMB = proc.PrivateMemorySize64 / 1048576,
            compiledProjects = CompiledProjects,
            workingSetMB = proc.WorkingSet64 / 1048576,
            cpuSeconds = (int)proc.TotalProcessorTime.TotalSeconds,
        };
    }
}
