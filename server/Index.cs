using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CodeIntel;

enum EdgeKind : byte { Call, Read, Write, Create, Ref, Type, Inherit, Implement, Override }

/// <summary>What the code does with the value of a call or read: drops it, tests it, stores it, returns it, passes it on.</summary>
enum UseCtx : byte { None, Ignored, Discarded, Condition, Assigned, Returned, Argument }

[Flags]
enum Mod : ushort
{
    None = 0, Public = 1, Internal = 2, Protected = 4, Private = 8, Static = 16, Abstract = 32, Virtual = 64, Override = 128,
    Sealed = 256, ReadOnly = 512, Async = 1024, Extern = 2048, Const = 4096, Partial = 8192, Implements = 16384,
}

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
    public List<string> Attrs = new();  // attribute names without "Attribute" (SerializeField, Test, MenuItem, ...)
    public Mod Mods;
    public int Cx;                      // cyclomatic complexity of the body (members with code)
    public List<string> Bases = new();  // types: the base class chain, outside code included (UnityEngine.MonoBehaviour, ...)
    public bool Has(Mod m) => (Mods & m) != 0;
    public int Lines => Locs.Sum(l => Math.Max(1, l.End - l.Start + 1));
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
    public UseCtx Use;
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
        void AddEdge(string from, string? to, EdgeKind kind, int line, UseCtx use = UseCtx.None)
        {
            if (to == null) return;
            if (edges.Add((from, to, kind, line))) rec.Edges.Add(new Edge { From = from, To = to, Kind = kind, File = path, Line = line, Use = use });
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
                Attrs = s.GetAttributes().Select(a => a.AttributeClass?.Name).Where(n => n != null).Select(n => n!.EndsWith("Attribute") ? n[..^9] : n).Distinct().ToList(),
                Mods = ModsOf(s, node),
                Cx = Complexity(node),
            };
            if (s is INamedTypeSymbol nt)
                for (var b = nt.BaseType; b != null && b.SpecialType != SpecialType.System_Object; b = b.BaseType)
                    sym.Bases.Add(b.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat.WithGenericsOptions(SymbolDisplayGenericsOptions.None)));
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
                    var use = kind switch
                    {
                        EdgeKind.Call => UseOf((ExpressionSyntax)access.Parent!, s is IMethodSymbol cm && ProducesValue(cm.ReturnType)),
                        EdgeKind.Read => UseOf(access, true),
                        _ => UseCtx.None,
                    };
                    AddEdge(from, to, kind, LineOf(name.SpanStart), use);
                    break;
                }
                case BaseObjectCreationExpressionSyntax create:
                {
                    if (model.GetSymbolInfo(create, ct).Symbol is not IMethodSymbol ctor) continue;
                    var from = FromOf(create);
                    if (from == null) continue;
                    var line = LineOf(create.SpanStart);
                    var use = UseOf(create, true);
                    AddEdge(from, Target(ctor.OriginalDefinition), EdgeKind.Create, line, use);
                    AddEdge(from, Target(ctor.ContainingType.OriginalDefinition), EdgeKind.Create, line, use);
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

    /// <summary>A result worth checking: not void, not a bare Task / ValueTask (awaiting those yields nothing).</summary>
    static bool ProducesValue(ITypeSymbol? t) =>
        t != null && t.SpecialType != SpecialType.System_Void && !(t is INamedTypeSymbol { Arity: 0, Name: "Task" or "ValueTask" } nt && nt.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks");

    /// <summary>
    /// What happens to the value of an expression (a call, a read, a new): climbs through what passes the value on
    /// (parentheses, casts, !, operators, await, ?:) to where it ends: a statement that drops it, a condition, an
    /// assignment, a return, an argument. Used as a receiver (x.Foo().Bar) counts as used: None.
    /// </summary>
    public static UseCtx UseOf(ExpressionSyntax e, bool producesValue)
    {
        SyntaxNode n = e;
        for (var guard = 0; guard < 64; guard++)
        {
            var p = n.Parent;
            if (p == null) return UseCtx.None;
            switch (p)
            {
                case ParenthesizedExpressionSyntax:
                case CastExpressionSyntax:
                case AwaitExpressionSyntax:
                case BinaryExpressionSyntax:
                case IsPatternExpressionSyntax:
                case PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression }:
                case PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression }:
                    n = p;
                    continue;
                case ConditionalAccessExpressionSyntax ca when ca.WhenNotNull == n:
                    n = p;
                    continue;
                case ConditionalExpressionSyntax ce when ce.Condition != n:
                    n = p;
                    continue;
                case ExpressionStatementSyntax:
                    return producesValue && e is not AssignmentExpressionSyntax ? UseCtx.Ignored : UseCtx.None;
                case AssignmentExpressionSyntax a when a.Right == n:
                    return a.Left is IdentifierNameSyntax { Identifier.Text: "_" } ? UseCtx.Discarded : UseCtx.Assigned;
                case EqualsValueClauseSyntax:
                    return UseCtx.Assigned;
                case ReturnStatementSyntax:
                case ArrowExpressionClauseSyntax:
                case YieldStatementSyntax:
                    return UseCtx.Returned;
                case LambdaExpressionSyntax l when l.Body == n:
                    return UseCtx.Returned;
                case IfStatementSyntax i when i.Condition == n:
                case WhileStatementSyntax w when w.Condition == n:
                case DoStatementSyntax d when d.Condition == n:
                case ForStatementSyntax f when f.Condition == n:
                case ConditionalExpressionSyntax c when c.Condition == n:
                case WhenClauseSyntax:
                case CatchFilterClauseSyntax:
                case SwitchStatementSyntax ss when ss.Expression == n:
                case SwitchExpressionSyntax se when se.GoverningExpression == n:
                    return UseCtx.Condition;
                case ArgumentSyntax:
                    return UseCtx.Argument;
                default:
                    return UseCtx.None;
            }
        }
        return UseCtx.None;
    }

    public static string? UseLabel(UseCtx u) => u switch
    {
        UseCtx.Ignored => "result ignored",
        UseCtx.Discarded => "result discarded (_ =)",
        UseCtx.Condition => "in a condition",
        UseCtx.Assigned => "assigned",
        UseCtx.Returned => "returned",
        UseCtx.Argument => "passed on",
        _ => null,
    };

    static Mod ModsOf(ISymbol s, SyntaxNode node)
    {
        var m = s.DeclaredAccessibility switch
        {
            Accessibility.Public => Mod.Public, Accessibility.Internal => Mod.Internal, Accessibility.Private => Mod.Private,
            Accessibility.Protected or Accessibility.ProtectedOrInternal or Accessibility.ProtectedAndInternal => Mod.Protected, _ => Mod.None,
        };
        if (s.IsStatic) m |= Mod.Static;
        if (s.IsAbstract) m |= Mod.Abstract;
        if (s.IsVirtual) m |= Mod.Virtual;
        if (s.IsOverride) m |= Mod.Override;
        if (s.IsSealed) m |= Mod.Sealed;
        if (s.IsExtern) m |= Mod.Extern;
        if (s is IFieldSymbol { IsReadOnly: true }) m |= Mod.ReadOnly;
        if (s is IFieldSymbol { IsConst: true }) m |= Mod.Const;
        if (s is IMethodSymbol { IsAsync: true }) m |= Mod.Async;
        if (node is MemberDeclarationSyntax md && md.Modifiers.Any(SyntaxKind.PartialKeyword)) m |= Mod.Partial;
        if (ImplementsInterface(s)) m |= Mod.Implements;
        return m;
    }

    /// <summary>True when a member implements a member of any interface, in the code or outside it (IDisposable.Dispose, IComparable...).</summary>
    static bool ImplementsInterface(ISymbol s)
    {
        if (s is not (IMethodSymbol or IPropertySymbol or IEventSymbol)) return false;
        switch (s)
        {
            case IMethodSymbol { ExplicitInterfaceImplementations.Length: > 0 }:
            case IPropertySymbol { ExplicitInterfaceImplementations.Length: > 0 }:
            case IEventSymbol { ExplicitInterfaceImplementations.Length: > 0 }:
                return true;
        }
        var type = s.ContainingType;
        if (type == null || type.AllInterfaces.Length == 0) return false;
        foreach (var i in type.AllInterfaces)
            foreach (var m in i.GetMembers(s.Name))
                if (SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(m), s)) return true;
        return false;
    }

    /// <summary>McCabe: 1 + every place the code can branch. Types get 0 (their members count).</summary>
    static int Complexity(SyntaxNode node)
    {
        if (node is BaseTypeDeclarationSyntax or BaseFieldDeclarationSyntax or VariableDeclaratorSyntax or EnumMemberDeclarationSyntax or DelegateDeclarationSyntax) return 0;
        var cx = 1;
        foreach (var n in node.DescendantNodes(d => d is not (LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax)))
            switch (n.Kind())
            {
                case SyntaxKind.IfStatement:
                case SyntaxKind.WhileStatement:
                case SyntaxKind.DoStatement:
                case SyntaxKind.ForStatement:
                case SyntaxKind.ForEachStatement:
                case SyntaxKind.ForEachVariableStatement:
                case SyntaxKind.CaseSwitchLabel:
                case SyntaxKind.CasePatternSwitchLabel:
                case SyntaxKind.SwitchExpressionArm:
                case SyntaxKind.CatchClause:
                case SyntaxKind.ConditionalExpression:
                case SyntaxKind.LogicalAndExpression:
                case SyntaxKind.LogicalOrExpression:
                case SyntaxKind.CoalesceExpression:
                case SyntaxKind.CoalesceAssignmentExpression:
                    cx++;
                    break;
            }
        return cx;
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
                existing.Mods |= s.Mods;
                existing.Cx = Math.Max(existing.Cx, s.Cx);
                foreach (var a in s.Attrs) if (!existing.Attrs.Contains(a)) existing.Attrs.Add(a);
                if (existing.Bases.Count == 0) existing.Bases = s.Bases;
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
