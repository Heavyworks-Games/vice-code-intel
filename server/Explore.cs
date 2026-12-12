namespace CodeIntel;

/// <summary>Navigation and code health over the index: outline, hierarchy, unused code, hotspots, map, neighborhood.</summary>
sealed partial class Host
{
    static readonly EdgeKind[] Uses = { EdgeKind.Call, EdgeKind.Read, EdgeKind.Write, EdgeKind.Create, EdgeKind.Ref, EdgeKind.Type };

    Dictionary<string, List<Sym>> MembersByContainer() =>
        Index.Symbols.Values.Where(s => s.ContainerId != null).GroupBy(s => s.ContainerId!).ToDictionary(g => g.Key, g => g.ToList());

    /// <summary>The outermost type a symbol belongs to (nested types fold into their outer type).</summary>
    string TopType(string id)
    {
        var cur = id;
        for (var i = 0; i < 12 && Index.Symbols.TryGetValue(cur, out var s) && s.ContainerId != null; i++) cur = s.ContainerId;
        return cur;
    }

    bool InScope(Sym s, string? project, string? path) =>
        (project == null || s.Project.Contains(project, StringComparison.OrdinalIgnoreCase)) &&
        (path == null || s.Locs.Any(l => Rel(l.File).StartsWith(path.Replace('\\', '/').TrimStart('/'), StringComparison.OrdinalIgnoreCase)));

    object Item(Sym s) => new { id = s.Id, kind = s.Kind, display = s.Display, file = Rel(s.Main.File), line = s.Main.Line, lines = s.Lines };

    // ---------------------------------------------------------------- outline

    public object Outline(string? file, string? symbol)
    {
        if (!string.IsNullOrWhiteSpace(symbol))
        {
            var t = Resolve(symbol);
            if (!t.IsType) t = t.ContainerId != null && Index.Symbols.TryGetValue(t.ContainerId, out var c) ? c : throw new UserException($"{t.Display} is not in a type.");
            var members = Index.MembersOf(t.Id).ToList();
            return new
            {
                type = Item(t), bases = t.Bases,
                files = members.GroupBy(m => m.Main.File, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new { file = Rel(g.Key), members = g.OrderBy(m => m.Main.Line).Select(OutlineMember).ToList() }).ToList(),
            };
        }
        if (string.IsNullOrWhiteSpace(file)) throw new UserException("Give file (path from the code base root) or symbol (a type).");
        var path = ResolveFile(file);
        if (!Index.Files.TryGetValue(path, out var rec)) throw new UserException($"{Rel(path)} is not part of the loaded projects.");
        var declared = rec.Declared.Where(Index.Symbols.ContainsKey).Select(id => Index.Symbols[id]).ToList();
        var types = declared.Where(s => s.IsType).OrderBy(s => s.Locs.First(l => SameFile(l.File, path)).Line).ToList();
        var typeIds = new HashSet<string>(types.Select(t => t.Id));
        return new
        {
            file = Rel(path), project = rec.Project, lines = types.Count > 0 ? types.Max(t => t.Locs.Where(l => SameFile(l.File, path)).Max(l => l.End)) : 0,
            types = types.Select(t => new
            {
                id = t.Id, kind = t.Kind, display = t.Display, line = t.Locs.First(l => SameFile(l.File, path)).Line, bases = t.Bases,
                partial = t.Locs.Count > 1 ? t.Locs.Where(l => !SameFile(l.File, path)).Select(l => Rel(l.File)).ToList() : null,
                members = declared.Where(m => m.ContainerId == t.Id && !m.IsType).OrderBy(m => m.Main.Line).Select(OutlineMember).ToList(),
            }).ToList(),
            loose = declared.Where(m => !m.IsType && (m.ContainerId == null || !typeIds.Contains(m.ContainerId))).Select(OutlineMember).ToList(),
        };
    }

    static bool SameFile(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    object OutlineMember(Sym m) => new
    {
        id = m.Id, kind = m.Kind, name = ShortMember(m.Id), line = m.Main.Line, lines = m.Lines, cx = m.Cx,
        mods = ModText(m.Mods), attrs = m.Attrs.Count > 0 ? m.Attrs : null,
        uses = Index.InOf(m.Id).Count(e => Uses.Contains(e.Kind)),
    };

    static string ModText(Mod m)
    {
        var parts = new List<string>();
        if ((m & Mod.Public) != 0) parts.Add("public");
        else if ((m & Mod.Protected) != 0) parts.Add("protected");
        else if ((m & Mod.Internal) != 0) parts.Add("internal");
        else if ((m & Mod.Private) != 0) parts.Add("private");
        if ((m & Mod.Static) != 0) parts.Add("static");
        if ((m & Mod.Abstract) != 0) parts.Add("abstract");
        if ((m & Mod.Virtual) != 0) parts.Add("virtual");
        if ((m & Mod.Override) != 0) parts.Add("override");
        if ((m & Mod.Async) != 0) parts.Add("async");
        if ((m & Mod.Const) != 0) parts.Add("const");
        else if ((m & Mod.ReadOnly) != 0) parts.Add("readonly");
        return string.Join(" ", parts);
    }

    // ---------------------------------------------------------------- hierarchy

    static readonly EdgeKind[] HierKinds = { EdgeKind.Inherit, EdgeKind.Implement, EdgeKind.Override };

    public object Hierarchy(string symbol, int limit)
    {
        var s = Resolve(symbol);
        limit = Math.Clamp(limit, 5, 300);
        // up: what it derives from / overrides / implements, in the code base, then the outside base chain
        var up = new List<object>();
        var upSyms = new List<Sym>();
        var seenUp = new HashSet<string> { s.Id };
        var frontier = new List<string> { s.Id };
        for (var d = 1; d <= 12 && frontier.Count > 0; d++)
        {
            var next = new List<string>();
            foreach (var id in frontier)
                foreach (var e in Index.OutOf(id).Where(e => HierKinds.Contains(e.Kind)))
                    if (seenUp.Add(e.To) && Index.Symbols.TryGetValue(e.To, out var b))
                    {
                        upSyms.Add(b);
                        up.Add(new { depth = d, id = b.Id, kind = b.Kind, display = b.Display, file = Rel(b.Main.File), line = b.Main.Line, how = Kind(e.Kind), childId = id });
                        next.Add(e.To);
                    }
            frontier = next;
        }
        // the part of the base class chain that is outside the code base (UnityEngine.MonoBehaviour, ...)
        var insideNames = new HashSet<string>(upSyms.Where(u => u.IsType).Select(u => u.Display.Split('<')[0]));
        var outside = s.IsType ? s.Bases.Where(b => !insideNames.Contains(b.Split('.').Last().Split('<')[0])).ToList() : new List<string>();

        // down: what derives from / overrides / implements it, as a tree
        var down = new List<object>();
        var total = 0;
        var seen = new HashSet<string> { s.Id };
        frontier = new List<string> { s.Id };
        for (var d = 1; d <= 12 && frontier.Count > 0; d++)
        {
            var next = new List<string>();
            foreach (var id in frontier)
                foreach (var e in Index.InOf(id).Where(e => HierKinds.Contains(e.Kind)).OrderBy(e => Disp(e.From), StringComparer.Ordinal))
                {
                    if (!seen.Add(e.From) || !Index.Symbols.TryGetValue(e.From, out var x)) continue;
                    total++;
                    next.Add(e.From);
                    if (down.Count < limit)
                        down.Add(new { depth = d, id = x.Id, kind = x.Kind, display = x.Display, file = Rel(x.Main.File), line = x.Main.Line, how = Kind(e.Kind), parentId = id, isAbstract = x.Has(Mod.Abstract) });
                }
            frontier = next;
        }
        return new { id = s.Id, kind = s.Kind, display = s.Display, file = Rel(s.Main.File), line = s.Main.Line, up, outside, down, total, truncated = total > down.Count };
    }

    // ---------------------------------------------------------------- unused

    static readonly HashSet<string> UnityMessages = new(StringComparer.Ordinal)
    {
        "Awake", "Start", "Update", "FixedUpdate", "LateUpdate", "OnEnable", "OnDisable", "OnDestroy", "OnValidate", "Reset", "OnGUI",
        "OnApplicationQuit", "OnApplicationPause", "OnApplicationFocus", "OnBecameVisible", "OnBecameInvisible", "OnDrawGizmos", "OnDrawGizmosSelected",
        "OnTriggerEnter", "OnTriggerExit", "OnTriggerStay", "OnTriggerEnter2D", "OnTriggerExit2D", "OnTriggerStay2D",
        "OnCollisionEnter", "OnCollisionExit", "OnCollisionStay", "OnCollisionEnter2D", "OnCollisionExit2D", "OnCollisionStay2D",
        "OnMouseDown", "OnMouseUp", "OnMouseEnter", "OnMouseExit", "OnMouseOver", "OnMouseDrag", "OnMouseUpAsButton",
        "OnRenderObject", "OnWillRenderObject", "OnPreRender", "OnPostRender", "OnPreCull", "OnRenderImage", "OnAnimatorMove", "OnAnimatorIK",
        "OnParticleCollision", "OnParticleTrigger", "OnTransformParentChanged", "OnTransformChildrenChanged", "OnRectTransformDimensionsChange",
        "OnControllerColliderHit", "OnJointBreak", "OnJointBreak2D", "OnInspectorGUI", "OnSceneGUI", "OnEnable", "CreateInspectorGUI",
        "OnBeforeSerialize", "OnAfterDeserialize", "OnStateEnter", "OnStateExit", "OnStateUpdate", "OnStateMove", "OnStateIK",
    };

    static bool IsUnityType(Sym t) => t.Bases.Any(b => b.StartsWith("UnityEngine.", StringComparison.Ordinal) || b.StartsWith("UnityEditor.", StringComparison.Ordinal));

    public object Unused(string? project, string? path, bool tests, int limit)
    {
        limit = Math.Clamp(limit, 5, 300);
        var members = MembersByContainer();
        Sym? Container(Sym s) => s.ContainerId != null && Index.Symbols.TryGetValue(s.ContainerId, out var c) ? c : null;
        bool TypeUsedFromOutside(Sym t)
        {
            var top = TopType(t.Id);
            if (Index.InOf(t.Id).Any(e => e.Kind is EdgeKind.Inherit or EdgeKind.Implement || (Uses.Contains(e.Kind) && TopType(e.From) != top))) return true;
            return Descendants(t.Id).Any(m => Index.InOf(m.Id).Any(e => (Uses.Contains(e.Kind) || e.Kind is EdgeKind.Override or EdgeKind.Implement) && TopType(e.From) != top));
        }
        IEnumerable<Sym> Descendants(string id)
        {
            if (!members.TryGetValue(id, out var list)) yield break;
            foreach (var m in list)
            {
                yield return m;
                if (m.IsType) foreach (var n in Descendants(m.Id)) yield return n;
            }
        }

        var unused = new List<(Sym s, string? why)>();
        var maybe = new List<(Sym s, string why)>();
        var writeOnly = new List<Sym>();
        var deadTypes = new HashSet<string>();

        var scope = Index.Symbols.Values.Where(s => InScope(s, project, path) && (tests || !Index.TestProjects.Contains(s.Project)) && !s.IsTest).ToList();

        // whole types nobody outside uses
        foreach (var t in scope.Where(s => s.IsType && s.ContainerId == null))
        {
            if (TypeUsedFromOutside(t)) continue;
            if (Descendants(t.Id).Any(m => m.IsTest)) continue;
            // a component or asset type is used from scenes and assets: not dead, but its members are still checked
            if (IsUnityType(t)) continue;
            var memberAttrs = Descendants(t.Id).SelectMany(m => m.Attrs).Distinct().Take(3).ToList();
            if (t.Attrs.Count > 0) maybe.Add((t, $"has [{string.Join(", ", t.Attrs)}]"));
            else if (memberAttrs.Count > 0) maybe.Add((t, $"members have [{string.Join(", ", memberAttrs)}]: may be called by a framework or the editor"));
            else if (Descendants(t.Id).Any(m => m.Name == "Main" && m.Has(Mod.Static))) continue;
            else unused.Add((t, null));
            deadTypes.Add(t.Id);
        }

        foreach (var s in scope.Where(s => !s.IsType))
        {
            if (deadTypes.Contains(TopType(s.Id))) continue;
            if (s.Kind is "ctor" or "static ctor" or "finalizer" or "operator") continue;
            if (s.Has(Mod.Override) || s.Has(Mod.Implements) || Index.OutOf(s.Id).Any(e => e.Kind is EdgeKind.Implement or EdgeKind.Override)) continue;
            if (Index.InOf(s.Id).Any(e => e.Kind is EdgeKind.Override or EdgeKind.Implement)) continue;
            var c = Container(s);
            var refs = Index.InOf(s.Id).Where(e => Uses.Contains(e.Kind) && e.From != s.Id).ToList();
            if (s.Kind == "field" && refs.Count > 0 && refs.All(e => e.Kind == EdgeKind.Write))
            {
                if (c != null && IsUnityType(c) && (s.Has(Mod.Public) || s.Attrs.Contains("SerializeField"))) continue;
                writeOnly.Add(s);
                continue;
            }
            if (refs.Count > 0) continue;
            if (c != null && IsUnityType(c))
            {
                if (s.Kind == "method" && UnityMessages.Contains(s.Name)) continue;
                if (s.Kind == "field" && (s.Has(Mod.Public) || s.Attrs.Contains("SerializeField"))) { maybe.Add((s, "serialized field: set in the Inspector")); continue; }
                if (s.Kind == "method" && s.Has(Mod.Public)) { maybe.Add((s, "public method of a Unity type: may be wired in the Inspector (UnityEvent) or SendMessage")); continue; }
            }
            if (s.Attrs.Count > 0) { maybe.Add((s, $"has [{string.Join(", ", s.Attrs)}]: may be called by a framework")); continue; }
            if (s.Kind == "enum member") { maybe.Add((s, "enum member: may be used through casts or saved data")); continue; }
            if (s.Kind == "method" && s.Name == "Main" && s.Has(Mod.Static)) continue;
            unused.Add((s, null));
        }

        object Row(Sym s, string? why) => new { id = s.Id, kind = s.Kind, display = s.Display, file = Rel(s.Main.File), line = s.Main.Line, lines = s.Lines, project = s.Project, why };
        var ordered = unused.OrderByDescending(u => u.s.IsType).ThenByDescending(u => u.s.Lines).ToList();
        return new
        {
            total = unused.Count,
            lines = unused.Sum(u => u.s.Lines),
            byProject = unused.GroupBy(u => u.s.Project).ToDictionary(g => g.Key, g => g.Count()),
            unused = ordered.Take(limit).Select(u => Row(u.s, u.why)).ToList(),
            truncated = unused.Count > limit,
            maybe = maybe.OrderByDescending(m => m.s.Lines).Take(Math.Min(limit, 40)).Select(m => Row(m.s, m.why)).ToList(),
            maybeTotal = maybe.Count,
            writeOnly = writeOnly.Take(Math.Min(limit, 40)).Select(w => Row(w, "written, never read")).ToList(),
            writeOnlyTotal = writeOnly.Count,
        };
    }

    // ---------------------------------------------------------------- hotspots

    public object Hotspots(string? project, string? path, Dictionary<string, int>? churn, int limit)
    {
        limit = Math.Clamp(limit, 3, 50);
        var code = Index.Symbols.Values.Where(s => !s.IsType && s.Cx > 0 && InScope(s, project, path) && !Index.TestProjects.Contains(s.Project)).ToList();
        int FanIn(Sym s) => Index.InOf(s.Id).Where(e => Uses.Contains(e.Kind)).Select(e => TopType(e.From)).Where(t => t != TopType(s.Id)).Distinct().Count();
        int FanOut(Sym s) => Index.OutOf(s.Id).Where(e => Uses.Contains(e.Kind)).Select(e => TopType(e.To)).Where(t => t != TopType(s.Id)).Distinct().Count();
        object Row(Sym s) => new { id = s.Id, kind = s.Kind, display = s.Display, file = Rel(s.Main.File), line = s.Main.Line, lines = s.Lines, cx = s.Cx };

        var types = Index.Symbols.Values.Where(s => s.IsType && s.ContainerId == null && InScope(s, project, path) && !Index.TestProjects.Contains(s.Project)).ToList();
        var members = MembersByContainer();
        int TypeLines(Sym t) => t.Lines;
        int TypeMembers(Sym t) => members.TryGetValue(t.Id, out var l) ? l.Count : 0;

        var files = Index.Files.Values.Where(f => (project == null || f.Project.Contains(project, StringComparison.OrdinalIgnoreCase)) &&
                                                  (path == null || Rel(f.Path).StartsWith(path.Replace('\\', '/').TrimStart('/'), StringComparison.OrdinalIgnoreCase)) &&
                                                  !Index.TestProjects.Contains(f.Project))
            .Select(f =>
            {
                var cx = f.Declared.Where(Index.Symbols.ContainsKey).Select(id => Index.Symbols[id]).Where(s => !s.IsType).Sum(s => s.Cx);
                var commits = churn != null && churn.TryGetValue(Rel(f.Path), out var n) ? n : 0;
                return new { file = Rel(f.Path), cx, commits, score = cx * (commits + 1) };
            }).ToList();

        return new
        {
            complex = code.OrderByDescending(s => s.Cx).Take(limit).Select(Row).ToList(),
            longest = code.OrderByDescending(s => s.Lines).Take(limit).Select(Row).ToList(),
            mostDepended = code.Select(s => (s, n: FanIn(s))).OrderByDescending(x => x.n).Take(limit)
                .Select(x => new { x.s.Id, kind = x.s.Kind, display = x.s.Display, file = Rel(x.s.Main.File), line = x.s.Main.Line, types = x.n }).ToList(),
            mostDependencies = code.Select(s => (s, n: FanOut(s))).OrderByDescending(x => x.n).Take(limit)
                .Select(x => new { x.s.Id, kind = x.s.Kind, display = x.s.Display, file = Rel(x.s.Main.File), line = x.s.Main.Line, types = x.n }).ToList(),
            biggestTypes = types.OrderByDescending(TypeLines).Take(limit)
                .Select(t => new { id = t.Id, kind = t.Kind, display = t.Display, file = Rel(t.Main.File), line = t.Main.Line, lines = TypeLines(t), members = TypeMembers(t), files = t.Locs.Count }).ToList(),
            churnUsed = churn != null && churn.Count > 0,
            hotFiles = files.OrderByDescending(f => f.score).Take(limit).ToList(),
            totals = new { members = code.Count, avgCx = code.Count > 0 ? Math.Round(code.Average(s => s.Cx), 1) : 0, over10 = code.Count(s => s.Cx > 10), over25 = code.Count(s => s.Cx > 25) },
        };
    }

    // ---------------------------------------------------------------- map (for the tab)

    /// <summary>
    /// The code as a graph at one level: projects, the folders of a project, or the types of a folder / namespace.
    /// Edges are the uses between them, summed.
    /// </summary>
    public object Map(string level, string? project, string? folder, int limit)
    {
        limit = Math.Clamp(limit, 10, 600);
        string FolderOf(string file)
        {
            var rel = Rel(file);
            var i = rel.LastIndexOf('/');
            return i < 0 ? "." : rel[..i];
        }
        var fileProject = Index.Files.ToDictionary(kv => kv.Key, kv => kv.Value.Project, StringComparer.OrdinalIgnoreCase);
        Func<Edge, string?> fromKey, toKey;
        List<(string key, string label, string group, int files, int symbols, int lines, string? id, string? kind)> nodes;

        if (level == "projects")
        {
            nodes = Index.Files.Values.GroupBy(f => f.Project).Select(g =>
            {
                var syms = g.SelectMany(f => f.Declared).Distinct().Count();
                return (g.Key, g.Key, Index.TestProjects.Contains(g.Key) ? "tests" : "code", g.Count(), syms, 0, (string?)null, (string?)"project");
            }).ToList();
            fromKey = e => fileProject.TryGetValue(e.File, out var p) ? p : null;
            toKey = e => Index.Symbols.TryGetValue(e.To, out var s) ? s.Project : null;
        }
        else if (level == "folders")
        {
            var files = Index.Files.Values.Where(f => project == null || f.Project == project).ToList();
            nodes = files.GroupBy(f => FolderOf(f.Path)).Select(g =>
                (g.Key, g.Key.Contains('/') ? g.Key[(g.Key.LastIndexOf('/') + 1)..] : g.Key, g.First().Project, g.Count(), g.SelectMany(f => f.Declared).Distinct().Count(), 0, (string?)null, (string?)"folder")).ToList();
            var keys = new HashSet<string>(nodes.Select(n => n.key));
            fromKey = e => keys.Contains(FolderOf(e.File)) ? FolderOf(e.File) : null;
            toKey = e => Index.Symbols.TryGetValue(e.To, out var s) && keys.Contains(FolderOf(s.Main.File)) ? FolderOf(s.Main.File) : null;
        }
        else
        {
            var types = Index.Symbols.Values.Where(s => s.IsType && s.ContainerId == null &&
                                                        (project == null || s.Project == project) &&
                                                        (folder == null || s.Locs.Any(l => FolderOf(l.File).Equals(folder, StringComparison.OrdinalIgnoreCase))))
                .ToList();
            nodes = types.Select(t => (t.Id, t.Display, FolderOf(t.Main.File), t.Locs.Count, 0, t.Lines, (string?)t.Id, (string?)t.Kind)).ToList();
            var keys = new HashSet<string>(nodes.Select(n => n.key));
            fromKey = e => { var t = TopType(e.From); return keys.Contains(t) ? t : null; };
            toKey = e => { var t = TopType(e.To); return keys.Contains(t) ? t : null; };
        }

        var nodeKeys = new HashSet<string>(nodes.Select(n => n.key));
        var edgeCounts = new Dictionary<(string, string), int[]>();
        foreach (var rec in Index.Files.Values)
            foreach (var e in rec.Edges)
            {
                if (!Uses.Contains(e.Kind) && e.Kind is not (EdgeKind.Inherit or EdgeKind.Implement)) continue;
                var a = fromKey(e);
                var b = toKey(e);
                if (a == null || b == null || a == b) continue;
                if (!edgeCounts.TryGetValue((a, b), out var c)) edgeCounts[(a, b)] = c = new int[3];
                c[0]++;
                if (e.Kind is EdgeKind.Inherit or EdgeKind.Implement) c[1]++;
                if (e.Kind == EdgeKind.Write) c[2]++;
            }

        // keep the most connected nodes when there are too many
        var degree = new Dictionary<string, int>();
        foreach (var ((a, b), c) in edgeCounts) { degree[a] = degree.GetValueOrDefault(a) + c[0]; degree[b] = degree.GetValueOrDefault(b) + c[0]; }
        var kept = nodes.OrderByDescending(n => degree.GetValueOrDefault(n.key)).ThenByDescending(n => n.lines + n.symbols).Take(limit).ToList();
        var keptKeys = new HashSet<string>(kept.Select(n => n.key));
        var keptEdges = edgeCounts.Where(kv => keptKeys.Contains(kv.Key.Item1) && keptKeys.Contains(kv.Key.Item2)).OrderByDescending(kv => kv.Value[0]).ToList();
        var edgeCap = Math.Max(40, kept.Count * (level == "types" ? 2 : 3));
        var usesIn = new Dictionary<string, int>();
        var usesOut = new Dictionary<string, int>();
        foreach (var ((a, b), c) in edgeCounts) { usesOut[a] = usesOut.GetValueOrDefault(a) + c[0]; usesIn[b] = usesIn.GetValueOrDefault(b) + c[0]; }
        return new
        {
            level, project, folder,
            total = nodes.Count,
            truncated = nodes.Count > kept.Count,
            nodes = kept.Select(n => new
            {
                n.key, n.label, n.group, n.files, n.symbols, n.lines, n.id, n.kind,
                usedBy = usesIn.GetValueOrDefault(n.key), uses = usesOut.GetValueOrDefault(n.key),
            }).ToList(),
            edgesTotal = keptEdges.Count,
            edges = keptEdges.Take(edgeCap).Select(kv => new { from = kv.Key.Item1, to = kv.Key.Item2, n = kv.Value[0], inherit = kv.Value[1] > 0 ? kv.Value[1] : (int?)null }).ToList(),
        };
    }

    // ---------------------------------------------------------------- neighborhood (for the tab)

    /// <summary>What is around a symbol: for a type, the types it uses and that use it; for a member, its callers, callees and fields.</summary>
    public object Neighborhood(string symbol, int limit)
    {
        var s = Resolve(symbol);
        limit = Math.Clamp(limit, 5, 120);
        var nodes = new Dictionary<string, (Sym sym, string role, int n)>();
        var edges = new Dictionary<(string, string), Dictionary<string, int>>();
        void AddEdge(string a, string b, EdgeKind k)
        {
            if (!edges.TryGetValue((a, b), out var d)) edges[(a, b)] = d = new();
            d[Kind(k)] = d.GetValueOrDefault(Kind(k)) + 1;
        }
        void AddNode(string id, string role, int n)
        {
            if (!Index.Symbols.TryGetValue(id, out var x)) return;
            if (nodes.TryGetValue(id, out var cur)) nodes[id] = (x, cur.role == role ? role : cur.role == "center" ? "center" : "both", cur.n + n);
            else nodes[id] = (x, role, n);
        }
        AddNode(s.Id, "center", 0);
        if (s.IsType)
        {
            var top = TopType(s.Id);
            var own = AllMembers(s.Id).Select(m => m.Id).Prepend(s.Id).ToList();
            var ins = own.SelectMany(Index.InOf).Where(e => Uses.Contains(e.Kind) || e.Kind is EdgeKind.Inherit or EdgeKind.Implement).Where(e => TopType(e.From) != top)
                .GroupBy(e => TopType(e.From)).OrderByDescending(g => g.Count()).Take(limit).ToList();
            foreach (var g in ins) { AddNode(g.Key, g.Any(e => e.Kind is EdgeKind.Inherit or EdgeKind.Implement) ? "derived" : "in", g.Count()); foreach (var e in g) AddEdge(g.Key, s.Id, e.Kind); }
            var outs = own.SelectMany(Index.OutOf).Where(e => Uses.Contains(e.Kind) || e.Kind is EdgeKind.Inherit or EdgeKind.Implement).Where(e => TopType(e.To) != top)
                .GroupBy(e => TopType(e.To)).OrderByDescending(g => g.Count()).Take(limit).ToList();
            foreach (var g in outs) { AddNode(g.Key, g.Any(e => e.Kind is EdgeKind.Inherit or EdgeKind.Implement) ? "base" : "out", g.Count()); foreach (var e in g) AddEdge(s.Id, g.Key, e.Kind); }
        }
        else
        {
            var targets = WithBases(s);
            var ins = targets.SelectMany(Index.InOf).Where(e => Uses.Contains(e.Kind)).GroupBy(e => e.From).OrderByDescending(g => g.Count()).Take(limit).ToList();
            foreach (var g in ins) { AddNode(g.Key, "in", g.Count()); foreach (var e in g) AddEdge(g.Key, s.Id, e.Kind); }
            var outs = Index.OutOf(s.Id).Where(e => Uses.Contains(e.Kind) && !(Index.Symbols.TryGetValue(e.To, out var t) && t.IsType && e.Kind == EdgeKind.Create))
                .GroupBy(e => e.To).OrderByDescending(g => g.Count()).Take(limit).ToList();
            foreach (var g in outs) { AddNode(g.Key, "out", g.Count()); foreach (var e in g) AddEdge(s.Id, g.Key, e.Kind); }
            foreach (var e in Index.OutOf(s.Id).Where(e => e.Kind is EdgeKind.Override or EdgeKind.Implement)) { AddNode(e.To, "base", 1); AddEdge(s.Id, e.To, e.Kind); }
            foreach (var e in Index.InOf(s.Id).Where(e => e.Kind is EdgeKind.Override or EdgeKind.Implement).Take(limit)) { AddNode(e.From, "derived", 1); AddEdge(e.From, s.Id, e.Kind); }
        }
        return new
        {
            center = s.Id,
            nodes = nodes.Values.Select(n => new
            {
                id = n.sym.Id, kind = n.sym.Kind, display = n.sym.Display, label = n.sym.IsType ? n.sym.Display : ShortMember(n.sym.Id),
                owner = n.sym.IsType ? null : n.sym.ContainerId != null ? Disp(n.sym.ContainerId) : null,
                file = Rel(n.sym.Main.File), line = n.sym.Main.Line, role = n.role, n = n.n, project = n.sym.Project, isTest = n.sym.IsTest || Index.TestProjects.Contains(n.sym.Project),
            }).ToList(),
            edges = edges.Where(kv => nodes.ContainsKey(kv.Key.Item1) && nodes.ContainsKey(kv.Key.Item2))
                .Select(kv => new { from = kv.Key.Item1, to = kv.Key.Item2, kinds = kv.Value, n = kv.Value.Values.Sum() }).ToList(),
        };
    }
}
