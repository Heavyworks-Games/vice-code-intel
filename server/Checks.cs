using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CodeIntel;

/// <summary>Checks that read the code itself: per-frame costs (hotpaths), project rules, and what changed since a commit (diff).</summary>
sealed partial class Host
{
    // ---------------------------------------------------------------- shared

    async Task<(SemanticModel model, SyntaxNode root, Document doc)?> ModelOf(string file)
    {
        var doc = DocOf(file);
        if (doc == null) return null;
        var comp = await doc.Project.GetCompilationAsync();
        var tree = await doc.GetSyntaxTreeAsync();
        if (comp == null || tree == null) return null;
        return (comp.GetSemanticModel(tree), await tree.GetRootAsync(), doc);
    }

    static string Snip(SyntaxNode n)
    {
        var t = Regex.Replace(n.ToString(), "\\s+", " ").Trim();
        return t.Length > 90 ? t[..89] + "…" : t;
    }

    static int LineOf(SyntaxNode n) => n.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    /// <summary>Namespace.Type.Member of a symbol, the way rules name things.</summary>
    static string FullName(ISymbol s)
    {
        s = s.OriginalDefinition;
        if (s is INamespaceSymbol ns) return ns.IsGlobalNamespace ? "" : ns.ToDisplayString();
        if (s is IArrayTypeSymbol at) return FullName(at.ElementType);
        if (s is ITypeSymbol t)
        {
            var name = t.Name;
            var parts = new List<string> { name };
            for (var c = t.ContainingType; c != null; c = c.ContainingType) parts.Insert(0, c.Name);
            var nsName = t.ContainingNamespace is { IsGlobalNamespace: false } n2 ? n2.ToDisplayString() + "." : "";
            return nsName + string.Join(".", parts);
        }
        return s.ContainingType != null ? FullName(s.ContainingType) + "." + s.Name : s.Name;
    }

    static bool NameMatches(string full, string pattern) =>
        full.Equals(pattern, StringComparison.Ordinal) || full.StartsWith(pattern + ".", StringComparison.Ordinal);

    /// <summary>The member a node is in, as an index id (for "in X" and the call chain).</summary>
    static string? EnclosingId(SemanticModel model, SyntaxNode n)
    {
        for (var a = n.Parent; a != null; a = a.Parent)
            if (a is BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax or BaseTypeDeclarationSyntax or BaseFieldDeclarationSyntax)
            {
                var s = a is BaseFieldDeclarationSyntax bf ? model.GetDeclaredSymbol(bf.Declaration.Variables[0]) : model.GetDeclaredSymbol(a);
                return s != null ? CodeIndex.IdOf(s) : null;
            }
        return null;
    }

    // ---------------------------------------------------------------- hotpaths

    static readonly HashSet<string> FrameMethods = new(StringComparer.Ordinal)
    {
        "Update", "LateUpdate", "FixedUpdate", "OnGUI", "OnRenderObject", "OnWillRenderObject", "OnAnimatorMove", "OnAnimatorIK",
        "OnTriggerStay", "OnTriggerStay2D", "OnCollisionStay", "OnCollisionStay2D", "OnPreRender", "OnPostRender", "OnRenderImage",
    };

    static readonly HashSet<string> SlowUnityCalls = new(StringComparer.Ordinal)
    {
        "GetComponent", "GetComponents", "GetComponentInChildren", "GetComponentsInChildren", "GetComponentInParent", "GetComponentsInParent",
        "FindObjectOfType", "FindObjectsOfType", "FindFirstObjectByType", "FindAnyObjectByType", "FindObjectsByType", "Find", "FindWithTag",
        "FindGameObjectWithTag", "FindGameObjectsWithTag", "SendMessage", "BroadcastMessage", "SendMessageUpwards", "AddComponent",
        "Instantiate", "Destroy", "Load", "LoadAll",
    };

    /// <summary>
    /// The code that runs every frame (Unity Update and friends, or the roots you give), followed through calls, and what in it
    /// costs: allocations, LINQ, string building, closures, enumerators, slow Unity lookups, logging.
    /// </summary>
    public async Task<object> Hotpaths(List<string> from, int depth, int limit)
    {
        depth = Math.Clamp(depth, 1, 10);
        limit = Math.Clamp(limit, 5, 200);
        List<Sym> roots;
        if (from.Count > 0) roots = from.SelectMany(ResolveGroup).SelectMany(r => r.IsType ? AllMembers(r.Id).Where(m => m.Cx > 0) : new[] { r }).ToList();
        else
        {
            roots = Index.Symbols.Values.Where(s => s.Kind == "method" && FrameMethods.Contains(s.Name) && s.ContainerId != null &&
                                                    Index.Symbols.TryGetValue(s.ContainerId, out var c) && IsUnityType(c)).ToList();
            if (roots.Count == 0) throw new UserException("No Unity per-frame methods (Update, LateUpdate, FixedUpdate, ...) in MonoBehaviours were found. Pass from: the methods that run every tick (e.g. your simulation step).");
        }

        // follow calls (and property getters, and dispatch to a few implementations) from the roots
        var parent = new Dictionary<string, string?>();
        var dist = new Dictionary<string, int>();
        var queue = new Queue<string>();
        foreach (var r in roots) if (dist.TryAdd(r.Id, 0)) { parent[r.Id] = null; queue.Enqueue(r.Id); }
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            var d = dist[id];
            if (d >= depth) continue;
            var next = Index.OutOf(id).Where(e => e.Kind is EdgeKind.Call or EdgeKind.Create || (e.Kind == EdgeKind.Read && Index.Symbols.TryGetValue(e.To, out var p) && p.Kind is "property" or "indexer"))
                .Select(e => e.To).Distinct().ToList();
            foreach (var to in next.ToList())
            {
                if (!Index.Symbols.TryGetValue(to, out var t) || t.IsType) continue;
                var impls = Index.InOf(to).Where(e => e.Kind is EdgeKind.Implement or EdgeKind.Override).Select(e => e.From).Distinct().ToList();
                if (impls.Count is > 0 and <= 8) next.AddRange(impls);
            }
            foreach (var to in next)
            {
                if (!Index.Symbols.TryGetValue(to, out var t) || t.IsType || Index.TestProjects.Contains(t.Project)) continue;
                if (dist.TryAdd(to, d + 1)) { parent[to] = id; queue.Enqueue(to); }
            }
        }

        // read the bodies of what runs, file by file
        var issues = new Dictionary<string, List<(int line, string what, string text)>>();
        foreach (var byFile in dist.Keys.Select(id => Index.Symbols[id]).SelectMany(s => s.Locs.Select(l => (s, l))).GroupBy(x => x.l.File, StringComparer.OrdinalIgnoreCase))
        {
            var m = await ModelOf(byFile.Key);
            if (m == null) continue;
            var (model, root, _) = m.Value;
            var want = byFile.ToDictionary(x => x.s.Id, x => x.s);
            foreach (var decl in root.DescendantNodes().Where(n => n is BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax))
            {
                var ds = model.GetDeclaredSymbol(decl);
                var did = ds != null ? CodeIndex.IdOf(ds) : null;
                if (did == null || !want.ContainsKey(did)) continue;
                var found = ScanFrameCosts(model, decl);
                if (found.Count > 0) issues[did] = found;
            }
        }

        string Chain(string id)
        {
            var parts = new List<string>();
            for (string? c = id; c != null && parts.Count < 12; c = parent.GetValueOrDefault(c)) parts.Insert(0, Disp(c));
            return string.Join(" → ", parts);
        }
        var all = issues.SelectMany(kv => kv.Value.Select(i => (id: kv.Key, i))).ToList();
        var methods = issues.OrderBy(kv => dist[kv.Key]).ThenByDescending(kv => kv.Value.Count).ToList();
        return new
        {
            roots = roots.Select(r => r.Display).Distinct().Take(40).ToList(),
            rootsTotal = roots.Count,
            reached = dist.Count,
            total = all.Count,
            byWhat = all.GroupBy(x => x.i.what).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count()),
            truncated = methods.Count > limit,
            methods = methods.Take(limit).Select(kv =>
            {
                var s = Index.Symbols[kv.Key];
                return new
                {
                    id = s.Id, display = s.Display, file = Rel(s.Main.File), line = s.Main.Line, depth = dist[kv.Key], chain = Chain(kv.Key),
                    issues = kv.Value.OrderBy(i => i.line).Take(12).Select(i => new { i.line, i.what, i.text }).ToList(),
                    more = Math.Max(0, kv.Value.Count - 12),
                };
            }).ToList(),
        };
    }

    static List<(int line, string what, string text)> ScanFrameCosts(SemanticModel model, SyntaxNode decl)
    {
        var found = new List<(int, string, string)>();
        void Add(SyntaxNode n, string what)
        {
            if (!OnceOnly(n, decl)) found.Add((LineOf(n), what, Snip(n)));
        }
        foreach (var n in decl.DescendantNodes(d => d is not LocalFunctionStatementSyntax))
        {
            switch (n)
            {
                case BaseObjectCreationExpressionSyntax oc when !oc.Ancestors().Any(a => a is ThrowStatementSyntax or ThrowExpressionSyntax):
                    if (model.GetTypeInfo(oc).Type is { IsReferenceType: true } rt && rt.TypeKind != TypeKind.Delegate) Add(oc, $"new {rt.Name} (allocates)");
                    break;
                case ArrayCreationExpressionSyntax or ImplicitArrayCreationExpressionSyntax or CollectionExpressionSyntax:
                    Add(n, "new array (allocates)");
                    break;
                case InterpolatedStringExpressionSyntax istr when model.GetConstantValue(istr).HasValue == false:
                    Add(istr, "string building (allocates)");
                    break;
                case BinaryExpressionSyntax be when be.IsKind(SyntaxKind.AddExpression) && be.Parent is not BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression }:
                    if (model.GetTypeInfo(be).Type?.SpecialType == SpecialType.System_String && !model.GetConstantValue(be).HasValue) Add(be, "string concatenation (allocates)");
                    break;
                case AnonymousFunctionExpressionSyntax lambda:
                    try
                    {
                        var flow = model.AnalyzeDataFlow(lambda);
                        if (flow != null && flow.Succeeded && flow.Captured.Length > 0) Add(lambda, $"closure capturing {string.Join(", ", flow.Captured.Select(c => c.Name).Take(3))} (allocates)");
                    }
                    catch { }
                    break;
                case ForEachStatementSyntax fe:
                    var info = model.GetForEachStatementInfo(fe);
                    if (info.GetEnumeratorMethod?.ReturnType is { IsReferenceType: true }) Add(fe.Expression, "foreach over an interface (allocates an enumerator)");
                    break;
                case InvocationExpressionSyntax inv:
                    if (model.GetSymbolInfo(inv).Symbol is not IMethodSymbol m) break;
                    var type = m.ContainingType != null ? FullName(m.ContainingType) : "";
                    if (type == "System.Linq.Enumerable") Add(inv, $"LINQ {m.Name} (allocates, slow)");
                    else if (type is "UnityEngine.Debug" && m.Name.StartsWith("Log")) Add(inv, "logging every frame");
                    else if (type.StartsWith("UnityEngine.", StringComparison.Ordinal) && SlowUnityCalls.Contains(m.Name)) Add(inv, $"{m.ContainingType?.Name}.{m.Name} (slow lookup / heavy call)");
                    else if (m.Name == "ToString" && m.Parameters.Length == 0) Add(inv, "ToString (allocates)");
                    else if (type == "System.String" && m.Name is "Format" or "Concat" or "Join" or "Split" or "Substring" or "Replace") Add(inv, $"string.{m.Name} (allocates)");
                    break;
                case MemberAccessExpressionSyntax ma when ma.Name.Identifier.Text == "main":
                    if (model.GetSymbolInfo(ma).Symbol is IPropertySymbol p && FullName(p) == "UnityEngine.Camera.main") Add(ma, "Camera.main (lookup every call)");
                    break;
            }
        }
        return found;
    }

    /// <summary>Code that runs once, not every frame: lazy creation under "if (x == null)" / "is null", or "x ??= ...".</summary>
    static bool OnceOnly(SyntaxNode n, SyntaxNode decl)
    {
        for (var a = n.Parent; a != null && a != decl; a = a.Parent)
        {
            if (a is AssignmentExpressionSyntax asg && asg.IsKind(SyntaxKind.CoalesceAssignmentExpression)) return true;
            if (a is IfStatementSyntax ifs && ifs.Statement.Span.Contains(n.Span))
            {
                var cond = ifs.Condition;
                if (cond.DescendantNodesAndSelf().Any(c =>
                        c is BinaryExpressionSyntax be && be.IsKind(SyntaxKind.EqualsExpression) && (be.Right.IsKind(SyntaxKind.NullLiteralExpression) || be.Left.IsKind(SyntaxKind.NullLiteralExpression)) ||
                        c is IsPatternExpressionSyntax { Pattern: ConstantPatternSyntax { Expression: LiteralExpressionSyntax lit } } && lit.IsKind(SyntaxKind.NullLiteralExpression)))
                    return true;
            }
        }
        return false;
    }

    // ---------------------------------------------------------------- rules

    public sealed class Rule
    {
        public string Name { get; set; } = "";
        public List<string> In { get; set; } = new();
        public List<string> Forbid { get; set; } = new();
        public List<string> Except { get; set; } = new();
        public string? Why { get; set; }
    }

    static readonly Dictionary<string, string> TypeAliases = new(StringComparer.Ordinal)
    {
        ["float"] = "System.Single", ["double"] = "System.Double", ["decimal"] = "System.Decimal", ["object"] = "System.Object",
        ["string"] = "System.String", ["dynamic"] = "dynamic",
    };

    /// <summary>Checks the rules of the project: in these projects / folders / namespaces, these namespaces / types / members are not used.</summary>
    public async Task<object> CheckRules(List<Rule> rules, int limit)
    {
        if (rules.Count == 0) throw new UserException("No rules yet. Add one: name, in (projects, folders or namespaces), forbid (namespaces, types or members, e.g. UnityEngine, System.Random, float).");
        limit = Math.Clamp(limit, 1, 200);
        var results = new List<object>();
        foreach (var rule in rules)
        {
            var forbid = rule.Forbid.Select(f => TypeAliases.TryGetValue(f.Trim(), out var a) ? a : f.Trim()).Where(f => f.Length > 0).ToList();
            var files = Index.Files.Values.Where(f => RuleScope(rule.In, f)).Select(f => f.Path).ToList();
            var hits = new List<(string file, int line, string used, string? inId, string text)>();
            var seen = new HashSet<(string, int)>();
            foreach (var file in files)
            {
                if (rule.Except.Any(x => x.Contains('/') && Rel(file).StartsWith(x.TrimStart('/'), StringComparison.OrdinalIgnoreCase))) continue;
                var m = await ModelOf(file);
                if (m == null) continue;
                var (model, root, _) = m.Value;
                foreach (var n in root.DescendantNodes())
                {
                    if (n is not (SimpleNameSyntax or PredefinedTypeSyntax or LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NumericLiteralExpression })) continue;
                    if (n.Ancestors().Any(a => a is UsingDirectiveSyntax)) continue;
                    ISymbol? sym = n is LiteralExpressionSyntax ? model.GetTypeInfo(n).Type : model.GetSymbolInfo(n).Symbol ?? model.GetTypeInfo(n).Type;
                    if (sym == null) continue;
                    var full = FullName(sym);
                    var bad = forbid.FirstOrDefault(f => NameMatches(full, f) || (sym is not INamespaceSymbol && sym.ContainingNamespace != null && NameMatches(FullName(sym.ContainingNamespace), f)));
                    if (bad == null) continue;
                    if (rule.Except.Any(x => !x.Contains('/') && NameMatches(full, x.Trim()))) continue;
                    var line = LineOf(n);
                    if (!seen.Add((file, line))) continue;
                    hits.Add((file, line, full, EnclosingId(model, n), Snip(n.Parent is MemberAccessExpressionSyntax or InvocationExpressionSyntax ? n.Parent : n)));
                }
            }
            results.Add(new
            {
                name = rule.Name, why = rule.Why, @in = rule.In, forbid = rule.Forbid, files = files.Count,
                total = hits.Count,
                byUse = hits.GroupBy(h => h.used).OrderByDescending(g => g.Count()).Take(10).ToDictionary(g => g.Key, g => g.Count()),
                truncated = hits.Count > limit,
                items = hits.Take(limit).Select(h => new { file = Rel(h.file), h.line, h.used, @in = h.inId != null ? Disp(h.inId) : null, inId = h.inId, h.text }).ToList(),
            });
        }
        return new { rules = results };
    }

    bool RuleScope(List<string> scope, FileRec f)
    {
        if (scope.Count == 0) return true;
        foreach (var raw in scope)
        {
            var x = raw.Trim().Replace('\\', '/');
            if (f.Project.Equals(x, StringComparison.OrdinalIgnoreCase) || f.Project.StartsWith(x + "(", StringComparison.OrdinalIgnoreCase)) return true;
            if (x.Contains('/') && Rel(f.Path).StartsWith(x.TrimStart('/'), StringComparison.OrdinalIgnoreCase)) return true;
            if (!x.Contains('/') && f.Declared.Any(id => Index.Symbols.TryGetValue(id, out var s) && (s.Namespace == x || s.Namespace.StartsWith(x + ".", StringComparison.Ordinal)))) return true;
        }
        return false;
    }

    // ---------------------------------------------------------------- deps (read-only)

    /// <summary>A symbol in a part of the code given as project names, folders (with a /) or namespaces.</summary>
    bool SymIn(Sym s, List<string> scope)
    {
        foreach (var raw in scope)
        {
            var x = raw.Trim().Replace('\\', '/');
            if (x.Length == 0) continue;
            if (s.Project.Equals(x, StringComparison.OrdinalIgnoreCase) || s.Project.StartsWith(x + "(", StringComparison.OrdinalIgnoreCase)) return true;
            if (x.Contains('/')) { if (s.Locs.Any(l => Rel(l.File).StartsWith(x.TrimStart('/'), StringComparison.OrdinalIgnoreCase))) return true; }
            else if (s.Namespace == x || s.Namespace.StartsWith(x + ".", StringComparison.Ordinal)) return true;
            else if (s.IsType || s.ContainerId != null)
            {
                // a type (or Type.Member) by name
                var full = (s.Namespace.Length > 0 ? s.Namespace + "." : "") + TypeName(s);
                if (full == x || TypeName(s) == x || full.EndsWith("." + x, StringComparison.Ordinal)) return true;
            }
        }
        return false;
    }

    string GroupOf(Sym s, string by) => by switch
    {
        "project" => s.Project,
        "folder" => Path.GetDirectoryName(Rel(s.Main.File))?.Replace('\\', '/') is { Length: > 0 } d ? d + "/" : "/",
        "type" => (s.Namespace.Length > 0 ? s.Namespace + "." : "") + TypeName(s),
        _ => s.Namespace.Length > 0 ? s.Namespace : "(global)",
    };

    /// <summary>What a part of the code uses outside itself (or, incoming, who outside uses it), grouped, from the index.</summary>
    public object Deps(List<string> from, List<string> to, string by, bool incoming, bool tests, int limit)
    {
        if (from.Count == 0) throw new UserException("Give from: projects, folders (with a /), namespaces or types.");
        by = by.ToLowerInvariant() is "project" or "folder" or "type" ? by.ToLowerInvariant() : "namespace";
        limit = Math.Clamp(limit, 3, 200);
        var part = Index.Symbols.Values.Where(s => SymIn(s, from)).ToList();
        if (part.Count == 0) throw new UserException($"Nothing in the loaded code matches {string.Join(", ", from)}.");
        var inPart = new HashSet<string>(part.Select(s => s.Id));
        var kinds = new[] { EdgeKind.Call, EdgeKind.Read, EdgeKind.Write, EdgeKind.Create, EdgeKind.Ref, EdgeKind.Type, EdgeKind.Inherit, EdgeKind.Implement, EdgeKind.Override };
        var edges = (incoming ? part.SelectMany(s => Index.InOf(s.Id)).Where(e => !inPart.Contains(e.From))
                              : part.SelectMany(s => Index.OutOf(s.Id)).Where(e => !inPart.Contains(e.To)))
            .Where(e => kinds.Contains(e.Kind))
            .Select(e => (e, other: Index.Symbols.TryGetValue(incoming ? e.From : e.To, out var o) ? o : null))
            .Where(x => x.other != null && (tests || !Index.TestProjects.Contains(x.other.Project)) && (to.Count == 0 || SymIn(x.other, to)))
            .ToList();
        var groups = edges.GroupBy(x => GroupOf(x.other!, by)).OrderByDescending(g => g.Count()).ToList();
        return new
        {
            from, to, by, incoming,
            partSymbols = part.Count,
            partFiles = part.SelectMany(s => s.Locs.Select(l => l.File)).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            total = edges.Count,
            groupsTotal = groups.Count,
            groups = groups.Take(limit).Select(g => new
            {
                name = g.Key,
                n = g.Count(),
                kinds = g.GroupBy(x => Kind(x.e.Kind)).OrderByDescending(k => k.Count()).ToDictionary(k => k.Key, k => k.Count()),
                symbols = g.Select(x => x.other!.Id).Distinct().Count(),
                top = g.GroupBy(x => incoming ? x.e.To : x.e.To).OrderByDescending(x => x.Count()).Take(4).Select(x => new { symbol = Disp(x.Key), n = x.Count() }).ToList(),
                users = g.GroupBy(x => x.e.From).OrderByDescending(x => x.Count()).Take(3).Select(x => new { symbol = Disp(x.Key), n = x.Count(), file = Rel(x.First().e.File), line = x.First().e.Line }).ToList(),
            }).ToList(),
        };
    }

    // ---------------------------------------------------------------- diff

    public sealed class DiffFile
    {
        public string Path { get; set; } = "";     // relative to the root
        public string Status { get; set; } = "M";  // A, M, D
        public string? Old { get; set; }
        public string? New { get; set; }
    }

    sealed record Decl(string Key, string Name, string Display, string Sig, string Body, bool IsType, int Line);

    static List<Decl> Declarations(string text)
    {
        var list = new List<Decl>();
        var tree = CSharpSyntaxTree.ParseText(text);
        string Norm(string s) => Regex.Replace(s, "\\s+", " ").Trim();
        string Tokens(SyntaxNode? n) => n == null ? "" : CodeIndex.Sha(string.Join(" ", n.DescendantTokens().Select(t => t.Text)));
        void Walk(SyntaxNode node, string prefix)
        {
            foreach (var child in node.ChildNodes())
            {
                switch (child)
                {
                    case BaseNamespaceDeclarationSyntax ns:
                        Walk(ns, prefix + ns.Name + ".");
                        break;
                    case BaseTypeDeclarationSyntax t:
                    {
                        var name = prefix + t.Identifier.Text + (t is TypeDeclarationSyntax { TypeParameterList: { } tp } ? $"`{tp.Parameters.Count}" : "");
                        var keyword = t is TypeDeclarationSyntax td ? td.Keyword.Text : "enum";
                        var header = Norm($"{t.Modifiers} {keyword} {t.Identifier}{(t as TypeDeclarationSyntax)?.TypeParameterList} {t.BaseList}");
                        list.Add(new Decl("T:" + name, t.Identifier.Text, name, header, "", true, LineOf(t)));
                        Walk(t, name + ".");
                        if (t is EnumDeclarationSyntax en)
                            foreach (var m in en.Members) list.Add(new Decl($"F:{name}.{m.Identifier}", m.Identifier.Text, $"{name}.{m.Identifier}", Norm(m.ToString()), "", false, LineOf(m)));
                        break;
                    }
                    case MethodDeclarationSyntax m:
                        list.Add(new Decl($"M:{prefix}{m.Identifier}{Params(m.ParameterList)}", m.Identifier.Text, $"{prefix}{m.Identifier}{Params(m.ParameterList)}",
                            Norm($"{m.Modifiers} {m.ReturnType} {m.Identifier}{m.TypeParameterList}{m.ParameterList}"), Tokens((SyntaxNode?)m.Body ?? m.ExpressionBody), false, LineOf(m)));
                        break;
                    case ConstructorDeclarationSyntax c:
                        list.Add(new Decl($"M:{prefix}.ctor{Params(c.ParameterList)}", ".ctor", $"{prefix}ctor{Params(c.ParameterList)}",
                            Norm($"{c.Modifiers} {c.Identifier}{c.ParameterList}"), Tokens((SyntaxNode?)c.Body ?? c.ExpressionBody) + Tokens(c.Initializer), false, LineOf(c)));
                        break;
                    case PropertyDeclarationSyntax p:
                        list.Add(new Decl($"P:{prefix}{p.Identifier}", p.Identifier.Text, $"{prefix}{p.Identifier}",
                            Norm($"{p.Modifiers} {p.Type} {p.Identifier}"), Tokens((SyntaxNode?)p.AccessorList ?? p.ExpressionBody) + Tokens(p.Initializer), false, LineOf(p)));
                        break;
                    case IndexerDeclarationSyntax ix:
                        list.Add(new Decl($"P:{prefix}this{ix.ParameterList}", "this", $"{prefix}this{ix.ParameterList}",
                            Norm($"{ix.Modifiers} {ix.Type} this{ix.ParameterList}"), Tokens((SyntaxNode?)ix.AccessorList ?? ix.ExpressionBody), false, LineOf(ix)));
                        break;
                    case BaseFieldDeclarationSyntax f:
                        foreach (var v in f.Declaration.Variables)
                            list.Add(new Decl($"F:{prefix}{v.Identifier}", v.Identifier.Text, $"{prefix}{v.Identifier}",
                                Norm($"{f.Modifiers} {f.Declaration.Type} {v.Identifier}"), Tokens(v.Initializer), false, LineOf(v)));
                        break;
                    case EventDeclarationSyntax ev:
                        list.Add(new Decl($"E:{prefix}{ev.Identifier}", ev.Identifier.Text, $"{prefix}{ev.Identifier}", Norm($"{ev.Modifiers} event {ev.Type} {ev.Identifier}"), Tokens(ev.AccessorList), false, LineOf(ev)));
                        break;
                    case DelegateDeclarationSyntax dd:
                        list.Add(new Decl($"T:{prefix}{dd.Identifier}", dd.Identifier.Text, $"{prefix}{dd.Identifier}", Norm(dd.ToString()), "", true, LineOf(dd)));
                        break;
                    case OperatorDeclarationSyntax op:
                        list.Add(new Decl($"M:{prefix}op{op.OperatorToken}{Params(op.ParameterList)}", "operator", $"{prefix}operator {op.OperatorToken}{Params(op.ParameterList)}",
                            Norm($"{op.Modifiers} {op.ReturnType} operator {op.OperatorToken}{op.ParameterList}"), Tokens((SyntaxNode?)op.Body ?? op.ExpressionBody), false, LineOf(op)));
                        break;
                }
            }
        }
        Walk(tree.GetRoot(), "");
        return list;
    }

    static string Params(ParameterListSyntax p) => "(" + string.Join(",", p.Parameters.Select(x => Regex.Replace(x.Type?.ToString() ?? "", "\\s+", ""))) + ")";

    /// <summary>What changed between two versions of some files, member by member, and what those changes reach.</summary>
    public async Task<object> Diff(string baseRef, List<DiffFile> files, int limit)
    {
        limit = Math.Clamp(limit, 5, 300);
        var outFiles = new List<object>();
        var changedNames = new List<string>();
        int added = 0, removed = 0, sigs = 0, bodies = 0;
        foreach (var f in files.Where(f => f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
        {
            var before = f.Old != null ? Declarations(f.Old) : new List<Decl>();
            var after = f.New != null ? Declarations(f.New) : new List<Decl>();
            var oldByKey = before.GroupBy(d => d.Key).ToDictionary(g => g.Key, g => g.First());
            var newByKey = after.GroupBy(d => d.Key).ToDictionary(g => g.Key, g => g.First());
            var add = after.Where(d => !oldByKey.ContainsKey(d.Key)).ToList();
            var rem = before.Where(d => !newByKey.ContainsKey(d.Key)).ToList();
            // a member whose parameters changed: one removed + one added with the same container and name
            var sig = new List<(Decl o, Decl n)>();
            foreach (var r in rem.ToList())
            {
                var container = r.Display[..Math.Max(0, r.Display.LastIndexOf('.', r.Display.IndexOf('(') is var p && p > 0 ? p : r.Display.Length - 1))];
                var match = add.FirstOrDefault(a => a.Name == r.Name && a.IsType == r.IsType && a.Display.StartsWith(container, StringComparison.Ordinal));
                if (match == null) continue;
                sig.Add((r, match));
                rem.Remove(r);
                add.Remove(match);
            }
            foreach (var (k, n) in newByKey)
                if (oldByKey.TryGetValue(k, out var o) && o.Sig != n.Sig) sig.Add((o, n));
            var body = after.Where(d => oldByKey.TryGetValue(d.Key, out var o) && o.Sig == d.Sig && o.Body != d.Body && !d.IsType).ToList();
            if (add.Count + rem.Count + sig.Count + body.Count == 0) continue;
            added += add.Count; removed += rem.Count; sigs += sig.Count; bodies += body.Count;
            changedNames.AddRange(sig.Select(x => x.n.Display).Concat(body.Select(b => b.Display)));
            outFiles.Add(new
            {
                file = f.Path, status = f.Status,
                added = add.Select(d => new { display = d.Display, line = d.Line, isType = d.IsType }).ToList(),
                removed = rem.Select(d => new { display = d.Display, line = d.Line, isType = d.IsType }).ToList(),
                signature = sig.Select(x => new { display = x.n.Display, line = x.n.Line, before = x.o.Sig, after = x.n.Sig }).ToList(),
                body = body.Select(d => new { display = d.Display, line = d.Line }).ToList(),
            });
        }

        // what the changed members reach, from the current code
        var ids = new List<string>();
        foreach (var name in changedNames.Distinct())
        {
            var shortName = Regex.Replace(name, "\\(.*$", "");
            var parts = shortName.Split('.');
            var tail = parts.Length >= 2 ? parts[^2] + "." + parts[^1] : shortName;
            var hits = Index.Symbols.Values.Where(s => !s.IsType && (s.Namespace.Length > 0 ? s.Namespace + "." : "") + s.Display.Split('(')[0] == shortName.Replace(".ctor", "." + (parts.Length >= 2 ? parts[^2] : ""))).ToList();
            if (hits.Count == 0) hits = Index.Symbols.Values.Where(s => !s.IsType && s.Display.Split('(')[0] == tail).ToList();
            ids.AddRange(hits.Take(4).Select(h => h.Id));
        }
        object? impact = null;
        if (ids.Count > 0)
        {
            try { impact = await Impact(ids.Distinct().Take(60).ToList(), 4, 30); } catch (UserException) { }
        }
        return new
        {
            @base = baseRef,
            files = outFiles.Take(limit).ToList(),
            filesTotal = outFiles.Count,
            totals = new { added, removed, signature = sigs, body = bodies },
            impact,
        };
    }
}
