using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CodeIntel;

enum EdgeKind : byte { Call, Read, Write, Create, Ref, Type, Inherit, Implement, Override }

sealed class Loc
{
    public required string File;
    public int Line;      // the line of the name, 1-based
    public int Start;     // first line of the declaration
    public int End;       // last line of the declaration
    public string Hash = "";
}

sealed class Sym
{
    public required string Id;
    public required string Kind;
    public required string Name;
    public required string Display;     // Type.Member(params)
    public string? ContainerId;
    public string Namespace = "";
    public required string Project;
    public ProjectId? ProjectId;
    public bool IsType;
    public bool IsTest;
    public List<Loc> Locs = new();
    public Loc Main => Locs.OrderBy(l => l.File, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.Line).First();
    public string Hash => Locs.Count == 1 ? Locs[0].Hash : CodeIndex.Sha(string.Join("|", Locs.Select(l => l.Hash).OrderBy(h => h, StringComparer.Ordinal)));
}

sealed class Edge
{
    public required string From;
    public required string To;
    public EdgeKind Kind;
    public required string File;
    public int Line;
}

sealed class FileRec
{
    public required string Path;
    public required string Project;
    public string Hash = "";
    public List<string> Declared = new();
    public List<Edge> Edges = new();
}

/// <summary>The symbol graph of the loaded code: declarations, and who calls / reads / writes / creates / uses what.</summary>
sealed class CodeIndex
{
    public readonly Dictionary<string, Sym> Symbols = new(StringComparer.Ordinal);
    public readonly Dictionary<string, List<Edge>> Out = new(StringComparer.Ordinal);
    public readonly Dictionary<string, List<Edge>> In = new(StringComparer.Ordinal);
    public readonly Dictionary<string, FileRec> Files = new(StringComparer.OrdinalIgnoreCase);
    public readonly HashSet<string> TestProjects = new(StringComparer.OrdinalIgnoreCase);
    public int EdgeCount;

    public static string Sha(string s) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s)), 0, 8).ToLowerInvariant();

    public static readonly SymbolDisplayFormat ShortFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypes,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeExplicitInterface,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeParamsRefOut,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.UseAsterisksInMultiDimensionalArrays);

    public static readonly SymbolDisplayFormat SignatureFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypes,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters | SymbolDisplayGenericsOptions.IncludeTypeConstraints | SymbolDisplayGenericsOptions.IncludeVariance,
        memberOptions: SymbolDisplayMemberOptions.IncludeAccessibility | SymbolDisplayMemberOptions.IncludeModifiers | SymbolDisplayMemberOptions.IncludeType |
                       SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeConstantValue | SymbolDisplayMemberOptions.IncludeRef | SymbolDisplayMemberOptions.IncludeExplicitInterface,
        kindOptions: SymbolDisplayKindOptions.IncludeTypeKeyword,
        propertyStyle: SymbolDisplayPropertyStyle.ShowReadWriteDescriptor,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeParamsRefOut | SymbolDisplayParameterOptions.IncludeDefaultValue,
        delegateStyle: SymbolDisplayDelegateStyle.NameAndSignature,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    public static string? IdOf(ISymbol s)
    {
        try { return DocumentationCommentId.CreateDeclarationId(s); } catch { return null; }
    }

    public static string KindOf(ISymbol s) => s switch
    {
        INamedTypeSymbol t when t.IsRecord => t.TypeKind == TypeKind.Struct ? "record struct" : "record",
        INamedTypeSymbol t => t.TypeKind switch
        {
            TypeKind.Class => "class", TypeKind.Struct => "struct", TypeKind.Interface => "interface", TypeKind.Enum => "enum", TypeKind.Delegate => "delegate", _ => "type",
        },
        IMethodSymbol m => m.MethodKind switch
        {
            MethodKind.Constructor => "ctor", MethodKind.StaticConstructor => "static ctor", MethodKind.Destructor => "finalizer",
            MethodKind.UserDefinedOperator or MethodKind.Conversion => "operator", _ => "method",
        },
        IPropertySymbol p => p.IsIndexer ? "indexer" : "property",
        IFieldSymbol f => f.ContainingType?.TypeKind == TypeKind.Enum ? "enum member" : f.IsConst ? "const" : "field",
        IEventSymbol => "event",
        _ => s.Kind.ToString().ToLowerInvariant(),
    };

    static readonly HashSet<string> TestAttributes = new(StringComparer.Ordinal)
    {
        "Test", "TestAttribute", "Fact", "FactAttribute", "Theory", "TheoryAttribute", "TestMethod", "TestMethodAttribute",
        "TestCase", "TestCaseAttribute", "TestCaseSource", "TestCaseSourceAttribute", "UnityTest", "UnityTestAttribute",
    };

    // ---------------------------------------------------------------- building

    public sealed class FileResult
    {
        public required FileRec Rec;
        public List<Sym> Syms = new();
    }

    /// <summary>Reads one file: what it declares and every edge from its code. Thread-safe (touches no shared state).</summary>
    public static FileResult IndexFile(SyntaxTree tree, SemanticModel model, Project project, string root, CancellationToken ct)
    {
        var path = Paths.Norm(tree.FilePath);
        var rec = new FileRec { Path = path, Project = project.Name };
        var result = new FileResult { Rec = rec };
        var text = tree.GetText(ct);
        rec.Hash = Sha(text.ToString());
        int LineOf(int pos) => text.Lines.GetLineFromPosition(pos).LineNumber + 1;
        var rootNode = tree.GetRoot(ct);

        // the source symbols of this root, by symbol, so each is checked once
        var known = new Dictionary<ISymbol, string?>(SymbolEqualityComparer.Default);
        string? Target(ISymbol? s)
        {
            if (s == null) return null;
            if (known.TryGetValue(s, out var id)) return id;
            id = null;
            if (s.Locations.Any(l => l.IsInSource && l.SourceTree?.FilePath is string f && (Paths.Under(Paths.Norm(f), root))))
                id = IdOf(s);
            known[s] = id;
            return id;
        }

        var edges = new HashSet<(string, string, EdgeKind, int)>();
        void AddEdge(string from, string? to, EdgeKind kind, int line)
        {
            if (to == null) return;
            if (edges.Add((from, to, kind, line))) rec.Edges.Add(new Edge { From = from, To = to, Kind = kind, File = path, Line = line });
        }

        // ---- declarations
        void Declare(ISymbol? s, SyntaxNode node, SyntaxToken name)
        {
            if (s == null) return;
            var id = IdOf(s);
            if (id == null) return;
            var hashNode = node;
            string hash;
            if (node is BaseTypeDeclarationSyntax td)
            {
                // a type's identity: its header and the names of its members, not their bodies
                var sb = new StringBuilder();
                foreach (var t in td.ChildTokens()) sb.Append(t.Text).Append(' ');
                if (td.BaseList != null) sb.Append(td.BaseList.ToString());
                if (td is TypeDeclarationSyntax tds)
                {
                    sb.Append(tds.TypeParameterList?.ToString()).Append(tds.ParameterList?.ToString());
                    foreach (var m in tds.Members) sb.Append('|').Append(MemberKey(m));
                }
                else if (td is EnumDeclarationSyntax ed) foreach (var m in ed.Members) sb.Append('|').Append(m.Identifier.Text);
                hash = Sha(sb.ToString());
            }
            else hash = Sha(string.Join(" ", hashNode.DescendantTokens().Select(t => t.Text)));
            var span = text.Lines.GetLinePositionSpan(node.Span);
            var loc = new Loc { File = path, Line = LineOf(name.SpanStart), Start = span.Start.Line + 1, End = span.End.Line + 1, Hash = hash };
            var sym = new Sym
            {
                Id = id,
                Kind = KindOf(s),
                Name = s is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } ? s.ContainingType.Name : s.Name,
                Display = s.ToDisplayString(ShortFormat),
                ContainerId = s.ContainingType != null ? IdOf(s.ContainingType) : null,
                Namespace = s.ContainingNamespace?.IsGlobalNamespace == false ? s.ContainingNamespace.ToDisplayString() : "",
                Project = project.Name,
                ProjectId = project.Id,
                IsType = s is INamedTypeSymbol,
                IsTest = s is IMethodSymbol && s.GetAttributes().Any(a => a.AttributeClass != null && TestAttributes.Contains(a.AttributeClass.Name)),
            };
            sym.Locs.Add(loc);
            result.Syms.Add(sym);
            rec.Declared.Add(id);

            // inheritance and implementation edges live with the declaration
            if (s is INamedTypeSymbol type)
            {
                if (type.BaseType != null && type.BaseType.SpecialType == SpecialType.None) AddEdge(id, Target(type.BaseType.OriginalDefinition), EdgeKind.Inherit, loc.Line);
                foreach (var i in type.Interfaces) AddEdge(id, Target(i.OriginalDefinition), EdgeKind.Implement, loc.Line);
            }
            else
            {
                ISymbol? overridden = s switch
                {
                    IMethodSymbol m => m.OverriddenMethod, IPropertySymbol p => p.OverriddenProperty, IEventSymbol e => e.OverriddenEvent, _ => null,
                };
                if (overridden != null) AddEdge(id, Target(overridden.OriginalDefinition), EdgeKind.Override, loc.Line);
                var t = s.ContainingType;
                if (t != null && t.TypeKind != TypeKind.Interface && s is IMethodSymbol or IPropertySymbol or IEventSymbol)
                {
                    foreach (var iface in t.AllInterfaces)
                        foreach (var im in iface.GetMembers())
                        {
                            if (im.Kind != s.Kind) continue;
                            var impl = t.FindImplementationForInterfaceMember(im);
                            if (impl != null && SymbolEqualityComparer.Default.Equals(impl, s)) AddEdge(id, Target(im.OriginalDefinition), EdgeKind.Implement, loc.Line);
                        }
                }
            }
        }

        void Walk(SyntaxNode node)
        {
            switch (node)
            {
                case BaseNamespaceDeclarationSyntax ns:
                    foreach (var m in ns.Members) Walk(m);
                    break;
                case CompilationUnitSyntax cu:
                    foreach (var m in cu.Members) Walk(m);
                    break;
                case BaseTypeDeclarationSyntax t:
                    Declare(model.GetDeclaredSymbol(t, ct), t, t.Identifier);
                    if (t is TypeDeclarationSyntax tt) foreach (var m in tt.Members) Walk(m);
                    if (t is EnumDeclarationSyntax et) foreach (var m in et.Members) Declare(model.GetDeclaredSymbol(m, ct), m, m.Identifier);
                    break;
                case DelegateDeclarationSyntax d:
                    Declare(model.GetDeclaredSymbol(d, ct), d, d.Identifier);
                    break;
                case MethodDeclarationSyntax m: Declare(model.GetDeclaredSymbol(m, ct), m, m.Identifier); break;
                case ConstructorDeclarationSyntax c: Declare(model.GetDeclaredSymbol(c, ct), c, c.Identifier); break;
                case DestructorDeclarationSyntax dd: Declare(model.GetDeclaredSymbol(dd, ct), dd, dd.Identifier); break;
                case OperatorDeclarationSyntax o: Declare(model.GetDeclaredSymbol(o, ct), o, o.OperatorToken); break;
                case ConversionOperatorDeclarationSyntax co: Declare(model.GetDeclaredSymbol(co, ct), co, co.Type.GetFirstToken()); break;
                case PropertyDeclarationSyntax p: Declare(model.GetDeclaredSymbol(p, ct), p, p.Identifier); break;
                case IndexerDeclarationSyntax ix: Declare(model.GetDeclaredSymbol(ix, ct), ix, ix.ThisKeyword); break;
                case EventDeclarationSyntax ev: Declare(model.GetDeclaredSymbol(ev, ct), ev, ev.Identifier); break;
                case BaseFieldDeclarationSyntax f:
                    foreach (var v in f.Declaration.Variables) Declare(model.GetDeclaredSymbol(v, ct), f.Declaration.Variables.Count == 1 ? f : v, v.Identifier);
                    break;
            }
        }
        Walk(rootNode);

        // ---- uses
        var fromCache = new Dictionary<SyntaxNode, string?>();
        string? FromOf(SyntaxNode n)
        {
            for (var a = n.Parent; a != null; a = a.Parent)
            {
                switch (a)
                {
                    case VariableDeclaratorSyntax v when v.Parent?.Parent is BaseFieldDeclarationSyntax:
                    case BaseMethodDeclarationSyntax:
                    case BasePropertyDeclarationSyntax:
                    case BaseTypeDeclarationSyntax:
                    case DelegateDeclarationSyntax:
                    case EnumMemberDeclarationSyntax:
                        if (!fromCache.TryGetValue(a, out var id))
                        {
                            var s = model.GetDeclaredSymbol(a, ct);
                            fromCache[a] = id = s != null ? IdOf(s) : null;
                        }
                        return id;
                    case BaseFieldDeclarationSyntax bf:
                        if (!fromCache.TryGetValue(a, out var fid))
                        {
                            var s = model.GetDeclaredSymbol(bf.Declaration.Variables[0], ct);
                            fromCache[a] = fid = s != null ? IdOf(s) : null;
                        }
                        return fid;
                    case GlobalStatementSyntax:
                        var g = model.GetEnclosingSymbol(n.SpanStart, ct);
                        return g != null ? IdOf(g) : null;
                    case UsingDirectiveSyntax:
                    case BaseNamespaceDeclarationSyntax:
                        return null;
                }
            }
            return null;
        }

        foreach (var node in rootNode.DescendantNodes())
        {
            ct.ThrowIfCancellationRequested();
            switch (node)
            {
                case SimpleNameSyntax name:
                {
                    if (name is IdentifierNameSyntax { IsVar: true }) continue;
                    if (name.Parent is QualifiedNameSyntax q && q.Left == name && name.Parent.Parent is UsingDirectiveSyntax or BaseNamespaceDeclarationSyntax) continue;
                    var info = model.GetSymbolInfo(name, ct);
                    var s = info.Symbol ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null);
                    if (s == null) continue;
                    EdgeKind kind;
                    ISymbol target;
                    var access = AccessOf(name);
                    switch (s)
                    {
                        case IMethodSymbol m:
                            if (m.MethodKind is MethodKind.LocalFunction or MethodKind.AnonymousFunction) continue;
                            target = (m.ReducedFrom ?? m).OriginalDefinition;
                            if (m.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet && m.AssociatedSymbol != null) target = m.AssociatedSymbol.OriginalDefinition;
                            kind = access.Parent is InvocationExpressionSyntax inv && inv.Expression == access ? EdgeKind.Call : EdgeKind.Ref;
                            break;
                        case IFieldSymbol or IPropertySymbol or IEventSymbol:
                            target = s.OriginalDefinition;
                            kind = IsWrite(access) ? EdgeKind.Write : EdgeKind.Read;
                            break;
                        case INamedTypeSymbol t:
                            if (name.Parent is ObjectCreationExpressionSyntax || (name.Parent is QualifiedNameSyntax qn && qn.Right == name && qn.Parent is ObjectCreationExpressionSyntax)) continue; // counted as Create
                            if (name.Parent is AttributeSyntax || (name.Parent is QualifiedNameSyntax qa && qa.Parent is AttributeSyntax)) { target = t.OriginalDefinition; kind = EdgeKind.Type; break; }
                            target = t.OriginalDefinition;
                            kind = EdgeKind.Type;
                            break;
                        default:
                            continue;
                    }
                    var to = Target(target);
                    if (to == null) continue;
                    var from = FromOf(name);
                    if (from == null) continue;
                    AddEdge(from, to, kind, LineOf(name.SpanStart));
                    break;
                }
                case BaseObjectCreationExpressionSyntax create:
                {
                    if (model.GetSymbolInfo(create, ct).Symbol is not IMethodSymbol ctor) continue;
                    var from = FromOf(create);
                    if (from == null) continue;
                    var line = LineOf(create.SpanStart);
                    AddEdge(from, Target(ctor.OriginalDefinition), EdgeKind.Create, line);
                    AddEdge(from, Target(ctor.ContainingType.OriginalDefinition), EdgeKind.Create, line);
                    break;
                }
                case ConstructorInitializerSyntax init:
                {
                    if (model.GetSymbolInfo(init, ct).Symbol is not IMethodSymbol ctor) continue;
                    var from = FromOf(init);
                    if (from != null) AddEdge(from, Target(ctor.OriginalDefinition), EdgeKind.Call, LineOf(init.SpanStart));
                    break;
                }
            }
        }
        return result;
    }

    static string MemberKey(MemberDeclarationSyntax m) => m switch
    {
        MethodDeclarationSyntax x => x.Identifier.Text + x.ParameterList,
        PropertyDeclarationSyntax x => x.Identifier.Text,
        BaseFieldDeclarationSyntax x => string.Join(",", x.Declaration.Variables.Select(v => v.Identifier.Text)),
        BaseTypeDeclarationSyntax x => x.Identifier.Text,
        ConstructorDeclarationSyntax x => ".ctor" + x.ParameterList,
        EventDeclarationSyntax x => x.Identifier.Text,
        _ => m.Kind().ToString(),
    };

    /// <summary>The expression that a name is read or written through: the name, or the member access / binding around it.</summary>
    static ExpressionSyntax AccessOf(SimpleNameSyntax name)
    {
        ExpressionSyntax e = name;
        if (name.Parent is MemberAccessExpressionSyntax ma && ma.Name == name) e = ma;
        else if (name.Parent is MemberBindingExpressionSyntax mb && mb.Name == name) e = mb;
        else if (name.Parent is QualifiedNameSyntax qn && qn.Right == name) e = qn;
        return e;
    }

    static bool IsWrite(ExpressionSyntax e)
    {
        var p = e.Parent;
        // a?.b = x : the binding sits in a ConditionalAccess, which is the assignment's left side
        while (p is ConditionalAccessExpressionSyntax ca && ca.WhenNotNull.Span.Contains(e.Span)) { e = ca; p = ca.Parent; }
        while (p is ParenthesizedExpressionSyntax) { e = (ExpressionSyntax)p; p = p.Parent; }
        switch (p)
        {
            case AssignmentExpressionSyntax a when a.Left == e: return true;
            case PrefixUnaryExpressionSyntax u when u.IsKind(SyntaxKind.PreIncrementExpression) || u.IsKind(SyntaxKind.PreDecrementExpression): return true;
            case PostfixUnaryExpressionSyntax u2 when u2.IsKind(SyntaxKind.PostIncrementExpression) || u2.IsKind(SyntaxKind.PostDecrementExpression): return true;
            case ArgumentSyntax arg when arg.RefKindKeyword.IsKind(SyntaxKind.RefKeyword) || arg.RefKindKeyword.IsKind(SyntaxKind.OutKeyword): return true;
            case RefExpressionSyntax: return true;
            case ArgumentSyntax targ when targ.Parent is TupleExpressionSyntax tuple:
                for (SyntaxNode? t = tuple; t != null; t = t.Parent)
                {
                    if (t.Parent is AssignmentExpressionSyntax ta) return ta.Left == t;
                    if (t.Parent is not (ArgumentSyntax or TupleExpressionSyntax)) return false;
                }
                return false;
        }
        return false;
    }

    // ---------------------------------------------------------------- applying results

    public void RemoveFile(string path)
    {
        if (!Files.Remove(path, out var rec)) return;
        foreach (var id in rec.Declared)
        {
            if (!Symbols.TryGetValue(id, out var s)) continue;
            s.Locs.RemoveAll(l => string.Equals(l.File, path, StringComparison.OrdinalIgnoreCase));
            if (s.Locs.Count == 0) Symbols.Remove(id);
        }
        foreach (var e in rec.Edges)
        {
            if (Out.TryGetValue(e.From, out var o)) { o.Remove(e); if (o.Count == 0) Out.Remove(e.From); }
            if (In.TryGetValue(e.To, out var i)) { i.Remove(e); if (i.Count == 0) In.Remove(e.To); }
        }
        EdgeCount -= rec.Edges.Count;
    }

    public void AddFile(FileResult r)
    {
        RemoveFile(r.Rec.Path);
        Files[r.Rec.Path] = r.Rec;
        foreach (var s in r.Syms)
        {
            if (Symbols.TryGetValue(s.Id, out var existing))
            {
                existing.Locs.RemoveAll(l => string.Equals(l.File, r.Rec.Path, StringComparison.OrdinalIgnoreCase));
                existing.Locs.AddRange(s.Locs);
                existing.IsTest |= s.IsTest;
            }
            else Symbols[s.Id] = s;
        }
        foreach (var e in r.Rec.Edges)
        {
            if (!Out.TryGetValue(e.From, out var o)) Out[e.From] = o = new();
            o.Add(e);
            if (!In.TryGetValue(e.To, out var i)) In[e.To] = i = new();
            i.Add(e);
        }
        EdgeCount += r.Rec.Edges.Count;
    }

    public IEnumerable<Edge> InOf(string id) => In.TryGetValue(id, out var l) ? l : Enumerable.Empty<Edge>();
    public IEnumerable<Edge> OutOf(string id) => Out.TryGetValue(id, out var l) ? l : Enumerable.Empty<Edge>();

    public IEnumerable<Sym> MembersOf(string typeId) => Symbols.Values.Where(s => s.ContainerId == typeId);
}
