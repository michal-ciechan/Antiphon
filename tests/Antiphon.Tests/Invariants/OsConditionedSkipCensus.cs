using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.Tests.Scripts;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-2766. One walk of the tests a checkpoint receipt can judge. A test that skips on Linux
/// must be a WindowsOnly row; a test that skips on Windows must be a Native, NativeSourceOnly,
/// Existing, or LinuxOnly row. The reason on a row this census adds is the skip text.
/// </summary>
internal static class OsConditionedSkipCensus
{
    internal sealed record Hit(string Namespace, string Class, string Method, string Direction, string? Reason, int? Results, bool Exact, string Origin)
    {
        internal string Identity => Namespace + "." + Class + "." + Method;
    }

    private sealed class TypeFacts
    {
        internal required string Identity { get; init; }
        internal required string Name { get; init; }
        internal List<string> Bases { get; } = [];
        internal List<AttributeSyntax> Attributes { get; } = [];
        internal List<MethodDeclarationSyntax> Methods { get; } = [];
        internal List<ConstructorDeclarationSyntax> Constructors { get; } = [];
        internal Dictionary<string, ExpressionSyntax> Members { get; } = new(StringComparer.Ordinal);
    }

    private readonly record struct Term(ExpressionSyntax Expression, bool Negate);

    // OnlyHost is "linux" or "windows" when the site itself is that host's skip (a gate or attribute).
    // Null means the When terms decide, including an unconditional skip, which fires on both hosts.
    // Reason is folded per host. FixedReason is host-independent text, including "" for a zero-argument gate.
    // SkipOnLinux leaves both empty: the roster owns that text.
    private sealed record Site(List<Term> When, ExpressionSyntax? Reason, string? FixedReason, TypeFacts? ReasonType, string Origin, string? OnlyHost);

    private static readonly CSharpParseOptions Options = new(LanguageVersion.Preview);
    [ThreadStatic] private static Dictionary<SyntaxNode, bool>? OsMemo;
    private static readonly HashSet<string> DataAttributes = new(StringComparer.Ordinal)
    {
        "MethodData", "ClassData", "DataSource", "MatrixData", "CombinatorialData", "Inject",
    };

    internal static IReadOnlyList<Hit> Read(string root)
    {
        var paths = JudgedSources(root);
        var trees = paths.AsParallel().AsOrdered().Select(path =>
            CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root, path)), Options, path)).ToArray();
        var types = new Dictionary<string, TypeFacts>(StringComparer.Ordinal);
        var byName = new Dictionary<string, List<TypeFacts>>(StringComparer.Ordinal);
        foreach (var tree in trees)
        {
            foreach (var type in tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                if (type is InterfaceDeclarationSyntax) continue;
                Add(types, byName, type);
            }
        }

        OsMemo = new Dictionary<SyntaxNode, bool>(ReferenceEqualityComparer.Instance);
        var summaries = new Dictionary<SyntaxNode, List<Site>?>();
        var hits = new List<Hit>();
        var problems = new List<string>();
        foreach (var type in types.Values)
        {
            var classMarker = Marker(type.Attributes, type, types, byName);
            foreach (var method in type.Methods)
            {
                if (!method.AttributeLists.SelectMany(list => list.Attributes).Any(attribute => Named(attribute, "Test")))
                    continue;
                var methodMarker = Marker(method.AttributeLists.SelectMany(list => list.Attributes), type, types, byName);
                var marker = methodMarker ?? classMarker;
                List<Site> sites;
                if (marker is not null)
                    sites = [marker];
                else
                    sites = Summarize(method, type, types, byName, summaries, []) ?? [];
                if (sites.Count == 0) continue;
                hits.AddRange(HitsFor(type, method, sites, types, byName, problems));
            }
        }

        foreach (var problem in problems.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            hits.Add(new Hit("", "", "", "uncertain", problem, null, false, "uncertain"));
        OsMemo = null;
        return hits;
    }

    internal static IReadOnlyList<string> Compare(string root, IReadOnlyList<Hit> found)
    {
        var uncertain = found.Where(hit => hit.Direction == "uncertain").Select(hit => hit.Reason!).ToList();
        var skips = found.Where(hit => hit.Direction is "linux" or "windows").ToList();
        var problems = new List<string>(uncertain);
        var linuxRoster = Index(Field("WindowsOnly"));
        var gateRoster = Index(Field("Native").Concat(Field("NativeSourceOnly")).Concat(Field("Existing")));
        var linuxOnly = Index(Field("LinuxOnly"));
        var windowsRoster = Index(gateRoster.Values.Concat(linuxOnly.Values));
        var json = JsonReasons(root);
        var seenLinux = new HashSet<string>(StringComparer.Ordinal);
        var seenWindows = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in skips.GroupBy(hit => hit.Identity + "\n" + hit.Direction, StringComparer.Ordinal))
        {
            var items = group.ToArray();
            var hit = items[0];
            if (items.Any(item => item.Reason != hit.Reason || item.Results != hit.Results || item.Exact != hit.Exact))
            {
                problems.Add("uncertain os-skip: " + hit.Identity + " has more than one " + hit.Direction + " skip");
                continue;
            }
            var roster = hit.Direction == "linux" ? linuxRoster : windowsRoster;
            var label = hit.Direction == "linux" ? "linux-skip" : "windows-skip";
            if (!roster.TryGetValue(hit.Identity, out var entry))
            {
                problems.Add("missing " + label + ": " + hit.Identity + " results=" + (hit.Results?.ToString() ?? "?")
                    + " exact=" + (hit.Exact ? "true" : "false") + " reason=" + (hit.Reason ?? "?"));
                continue;
            }
            (hit.Direction == "linux" ? seenLinux : seenWindows).Add(hit.Identity);
            // C1210 owns the gate arrays. Reason and result text are checked for the receipt arrays only.
            if (hit.Direction == "windows" && gateRoster.ContainsKey(hit.Identity) && !linuxOnly.ContainsKey(hit.Identity))
                continue;
            if (hit.Exact && hit.Results is { } results && entry.Results != results)
                problems.Add("results " + label + ": " + hit.Identity + " roster=" + entry.Results + " source=" + results);
            else if (!hit.Exact && entry.Results < 1)
                problems.Add("results " + label + ": " + hit.Identity + " roster=" + entry.Results + " source>=1");
            if (hit.Origin == "SkipOnLinux")
                continue;
            if (hit.Reason is null)
                problems.Add("unreadable reason: " + hit.Identity);
            else if (entry.Reason != hit.Reason && json.GetValueOrDefault(hit.Identity) != entry.Reason)
                problems.Add("reason " + label + ": " + hit.Identity + " roster=" + entry.Reason + " source=" + hit.Reason);
        }

        foreach (var entry in linuxRoster.Values)
            if (!seenLinux.Contains(entry.Identity))
                problems.Add("stale linux-skip: " + entry.Identity);
        foreach (var entry in Field("LinuxOnly"))
            if (!seenWindows.Contains(entry.Identity))
                problems.Add("stale windows-skip: " + entry.Identity);
        return problems.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    private static Dictionary<string, WindowsUnitSkipRoster.Entry> Index(IEnumerable<WindowsUnitSkipRoster.Entry> entries)
    {
        var map = new Dictionary<string, WindowsUnitSkipRoster.Entry>(StringComparer.Ordinal);
        foreach (var entry in entries)
            map[entry.Identity] = entry;
        return map;
    }

    private static WindowsUnitSkipRoster.Entry[] Field(string name) =>
        typeof(WindowsUnitSkipRoster).GetField(name, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
            ?.GetValue(null) as WindowsUnitSkipRoster.Entry[] ?? [];

    private static Dictionary<string, string> JsonReasons(string root)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var path = Path.Combine(root, "tests", "expected-platform-skips.json");
        if (!File.Exists(path)) return map;
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var rows = document.RootElement.ValueKind == JsonValueKind.Array
            ? document.RootElement
            : document.RootElement.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array
                ? entries
                : default;
        if (rows.ValueKind != JsonValueKind.Array) return map;
        foreach (var row in rows.EnumerateArray())
        {
            if (!row.TryGetProperty("test", out var test) || test.GetString() is not { } identity) continue;
            if (!row.TryGetProperty("reasonPrefix", out var prefix) || prefix.GetString() is not { } reason) continue;
            map.TryAdd(identity, reason);
        }
        return map;
    }

    private static IEnumerable<Hit> HitsFor(TypeFacts type, MethodDeclarationSyntax method, List<Site> sites,
        Dictionary<string, TypeFacts> types, Dictionary<string, List<TypeFacts>> byName, List<string> problems)
    {
        var (ns, className) = Split(type.Identity);
        var rows = ArgumentRows(method);
        var exact = rows is not null;
        var table = rows ?? [[]];
        if (rows is null && method.ParameterList.Parameters.All(parameter => IsToken(parameter)))
        {
            exact = true;
            table = [[]];
        }
        // MethodData and other unbound rows cannot say which arguments skip. Fail closed
        // only when a skip condition actually mentions the OS.
        if (!exact && method.ParameterList.Parameters.Any(parameter => !IsToken(parameter))
            && sites.Any(site => site.When.Any(term => DependsOnOs(term.Expression, type, types, byName, 0))))
        {
            problems.Add("uncertain os-skip: " + ns + "." + className + "." + method.Identifier.ValueText);
            yield break;
        }
        var produced = new List<Hit>();
        foreach (var direction in new[] { "linux", "windows" })
        {
            var onLinux = direction == "linux";
            string? reason = null;
            var origin = "";
            var count = 0;
            var fired = false;
            var uncertain = false;
            foreach (var row in table)
            {
                string? rowReason = null;
                var rowOrigin = "";
                var rowFired = false;
                var rowUndecided = false;
                var unnamed = false;
                foreach (var site in sites)
                {
                    if (site.OnlyHost is not null && site.OnlyHost != direction) continue;
                    if (site.Origin != "uncertain")
                    {
                        var value = EvalAll(site.When, onLinux, row, type, types, byName);
                        if (value is null) rowUndecided = true;
                        if (value != true) continue;
                    }
                    else rowUndecided = true;
                    if (site.Origin == "uncertain") continue;
                    // The first throw runs. A later skip in the same method does not.
                    // A throw whose text cannot be named is not a rostered platform skip.
                    rowFired = true;
                    rowOrigin = site.Origin;
                    rowReason = site.FixedReason ?? Resolve(site.Reason, onLinux, row, site.ReasonType ?? type, type, types, byName);
                    unnamed = rowReason is null && site.Origin != "SkipOnLinux";
                    break;
                }
                if (!rowFired)
                {
                    if (rowUndecided) uncertain = true;
                    continue;
                }
                if (unnamed) continue;
                if (reason is not null && rowReason is not null && reason != rowReason) { uncertain = true; break; }
                if (rowReason is not null) reason = rowReason;
                origin = rowOrigin;
                fired = true;
                count++;
            }
            if (uncertain)
            {
                problems.Add("uncertain os-skip: " + ns + "." + className + "." + method.Identifier.ValueText);
                yield break;
            }
            if (!fired) continue;
            produced.Add(exact
                ? new Hit(ns, className, method.Identifier.ValueText, direction, reason, count, true, origin)
                : new Hit(ns, className, method.Identifier.ValueText, direction, reason, null, false, origin));
        }
        foreach (var hit in produced) yield return hit;
    }

    private static List<Site>? Summarize(SyntaxNode member, TypeFacts type, Dictionary<string, TypeFacts> types,
        Dictionary<string, List<TypeFacts>> byName, Dictionary<SyntaxNode, List<Site>?> cache, HashSet<SyntaxNode> stack)
    {
        if (cache.TryGetValue(member, out var known)) return known;
        if (!stack.Add(member)) return [];
        cache[member] = null;
        var sites = new List<Site>();
        var body = member switch
        {
            MethodDeclarationSyntax method => (SyntaxNode?)method.Body ?? method.ExpressionBody,
            ConstructorDeclarationSyntax constructor => (SyntaxNode?)constructor.Body ?? constructor.ExpressionBody,
            _ => null,
        };
        if (body is null) { cache[member] = sites; stack.Remove(member); return sites; }
        foreach (var node in body.DescendantNodes())
        {
            if (node.Ancestors().Any(ancestor => ancestor is AnonymousFunctionExpressionSyntax or SwitchStatementSyntax or CatchClauseSyntax)) continue;
            if (InsideAssertion(node)) continue;
            if (CaughtByBroadHandler(node)) continue;
            if (CoalesceThrow(node)) continue;
            if (node is AnonymousFunctionExpressionSyntax or SwitchStatementSyntax)
            {
                if (OsSkipInside(node, type, types, byName))
                    sites.Add(new Site([], null, null, null, "uncertain", null));
                continue;
            }
            if (SkipSite(node, type, types, byName) is { } direct)
            {
                direct.When.AddRange(Reach(node, body));
                sites.Add(direct);
                continue;
            }
            if (node is ObjectCreationExpressionSyntax created)
            {
                var ctor = ResolveConstructor(created, type, byName);
                if (ctor is null) continue;
                var innerCtor = Summarize(ctor, Owner(ctor, types) ?? type, types, byName, cache, stack);
                if (innerCtor is null) continue;
                Adopt(sites, innerCtor, Reach(created, body), Redirect(ctor.ParameterList.Parameters, created.ArgumentList));
                continue;
            }
            if (node is not InvocationExpressionSyntax call) continue;
            if (call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Require" or "RequireNativeLinux" or "Test" or "Unless" or "When" })
                continue;
            var target = ResolveCall(call, type, types, byName);
            if (target is null) continue;
            var inner = Summarize(target, Owner(target, types) ?? type, types, byName, cache, stack);
            if (inner is null) continue;
            Adopt(sites, inner, Reach(call, body), Redirect(target.ParameterList.Parameters, call.ArgumentList));
        }
        cache[member] = sites;
        stack.Remove(member);
        return sites;
    }

    private static void Adopt(List<Site> sites, List<Site> inner, List<Term> reach, Dictionary<string, ExpressionSyntax> redirect)
    {
        foreach (var site in inner)
        {
            var when = new List<Term>(reach);
            foreach (var term in site.When)
                when.Add(term with { Expression = Substitute(term.Expression, redirect) });
            var reason = site.Reason is null ? null : Substitute(site.Reason, redirect);
            sites.Add(new Site(when, reason, site.FixedReason, site.ReasonType, site.Origin, site.OnlyHost));
        }
    }

    private static bool OsSkipInside(SyntaxNode node, TypeFacts type, Dictionary<string, TypeFacts> types, Dictionary<string, List<TypeFacts>> byName)
    {
        foreach (var inner in node.DescendantNodes())
        {
            if (CaughtByBroadHandler(inner) || CoalesceThrow(inner)) continue;
            if (SkipSite(inner, type, types, byName) is not { } site) continue;
            if (site.OnlyHost is not null || site.When.Any(term => DependsOnOs(term.Expression, type, types, byName, 0))) return true;
            if (Reach(inner, node).Any(term => DependsOnOs(term.Expression, type, types, byName, 0))) return true;
        }
        return false;
    }

    private static Site? SkipSite(SyntaxNode node, TypeFacts type, Dictionary<string, TypeFacts> types, Dictionary<string, List<TypeFacts>> byName)
    {
        if (node is InvocationExpressionSyntax invocation)
        {
            var name = SimpleName(invocation.Expression);
            var receiver = invocation.Expression is MemberAccessExpressionSyntax access ? access.Expression.ToString() : "";
            if (name == "Require" && receiver.EndsWith("NativeWindowsGate", StringComparison.Ordinal) && invocation.ArgumentList.Arguments.Count == 1)
                return new Site([], invocation.ArgumentList.Arguments[0].Expression, null, type, "NativeWindowsGate", "linux");
            if (name is "Require" or "RequireNativeLinux" && (receiver.EndsWith("NativeLinuxGate", StringComparison.Ordinal) || receiver.EndsWith("C1008HostFixture", StringComparison.Ordinal))
                && invocation.ArgumentList.Arguments.Count <= 1)
                return invocation.ArgumentList.Arguments.Count == 0
                    ? new Site([], null, "", type, "NativeLinuxGate", "windows")
                    : new Site([], invocation.ArgumentList.Arguments[0].Expression, null, type, "NativeLinuxGate", "windows");
            if (name == "SkipOnLinux" && receiver.EndsWith("WindowsUnitSkipRoster", StringComparison.Ordinal))
                return new Site([], null, null, null, "SkipOnLinux", "linux");
            if (name is "Test" && receiver.EndsWith("Skip", StringComparison.Ordinal))
                return new Site([], invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression, null, type, "Skip.Test", null);
            if (name is "Unless" or "When" && receiver.EndsWith("Skip", StringComparison.Ordinal) && invocation.ArgumentList.Arguments.Count >= 2)
            {
                var condition = invocation.ArgumentList.Arguments[0].Expression;
                var when = name == "When" ? new List<Term> { new(condition, false) } : new List<Term> { new(condition, true) };
                return new Site(when, invocation.ArgumentList.Arguments[1].Expression, null, type, "Skip." + name, null);
            }
        }
        if (node is ObjectCreationExpressionSyntax creation && creation.Type.ToString().EndsWith("SkipTestException", StringComparison.Ordinal))
            return new Site([], creation.ArgumentList?.Arguments.FirstOrDefault()?.Expression, null, type, "SkipTestException", null);
        return null;
    }

    private static List<Term> Reach(SyntaxNode node, SyntaxNode body)
    {
        var terms = new List<Term>();
        for (var (child, current) = (node, node.Parent); current is not null && child != body; (child, current) = (current, current.Parent))
        {
            if (current is IfStatementSyntax branch && branch.Condition != child)
                terms.Add(new Term(branch.Condition, branch.Else == child || branch.Else?.DescendantNodesAndSelf().Contains(child) == true));
        }
        return terms;
    }

    private enum Kind { Bool, Text, Other, Os }

    private readonly record struct Value(Kind Kind, bool Bool, string? Text)
    {
        internal static Value Boolean(bool bit) => new(Kind.Bool, bit, bit ? "true" : "false");
        internal static readonly Value Other = new(Kind.Other, false, null);
        internal static readonly Value Os = new(Kind.Os, false, null);
    }

    private static bool? EvalAll(List<Term> terms, bool onLinux, Dictionary<string, ExpressionSyntax> row,
        TypeFacts type, Dictionary<string, TypeFacts> types, Dictionary<string, List<TypeFacts>> byName)
    {
        foreach (var term in terms)
        {
            var value = Eval(term.Expression, onLinux, row, type, types, byName, 0);
            if (value.Kind == Kind.Bool)
            {
                var bit = term.Negate ? !value.Bool : value.Bool;
                if (!bit) return false;
                continue;
            }
            // Only an OS predicate we cannot decide fails closed. A string or other non-bool
            // (probe.Ok, a process exit flag) is not a platform skip.
            if (value.Kind != Kind.Os) return false;
            return null;
        }
        return true;
    }

    private static Value Eval(ExpressionSyntax? expression, bool onLinux, Dictionary<string, ExpressionSyntax> row,
        TypeFacts type, Dictionary<string, TypeFacts> types, Dictionary<string, List<TypeFacts>> byName, int depth)
    {
        if (expression is null) return Value.Other;
        if (depth > 8) return Value.Os;
        switch (expression)
        {
            case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.TrueLiteralExpression):
                return Value.Boolean(true);
            case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.FalseLiteralExpression):
                return Value.Boolean(false);
            case LiteralExpressionSyntax literal when literal.Token.Value is not null:
                return new Value(Kind.Text, false, literal.Token.Value.ToString());
            case PrefixUnaryExpressionSyntax prefix when prefix.IsKind(SyntaxKind.LogicalNotExpression):
                var negated = Eval(prefix.Operand, onLinux, row, type, types, byName, depth + 1);
                return negated.Kind == Kind.Bool ? Value.Boolean(!negated.Bool) : negated;
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.LogicalAndExpression):
                return And(binary, onLinux, row, type, types, byName, depth);
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.LogicalOrExpression):
                return Or(Eval(binary.Left, onLinux, row, type, types, byName, depth + 1), Eval(binary.Right, onLinux, row, type, types, byName, depth + 1));
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.EqualsExpression) || binary.IsKind(SyntaxKind.NotEqualsExpression):
                var left = Eval(binary.Left, onLinux, row, type, types, byName, depth + 1);
                var right = Eval(binary.Right, onLinux, row, type, types, byName, depth + 1);
                if (left.Kind == Kind.Os || right.Kind == Kind.Os) return Value.Os;
                if (left.Text is not { } leftText || right.Text is not { } rightText) return Value.Other;
                var same = string.Equals(leftText, rightText, StringComparison.Ordinal);
                var equal = binary.IsKind(SyntaxKind.EqualsExpression) ? same : !same;
                return Value.Boolean(equal);
            case ParenthesizedExpressionSyntax parenthesized:
                return Eval(parenthesized.Expression, onLinux, row, type, types, byName, depth + 1);
            case IdentifierNameSyntax identifier when row.TryGetValue(identifier.Identifier.ValueText, out var bound):
                return Eval(bound, onLinux, [], type, types, byName, depth + 1);
            case IdentifierNameSyntax identifier when MemberOf(type, identifier.Identifier.ValueText, types, byName) is { } member:
                return Eval(member, onLinux, row, type, types, byName, depth + 1);
            case MemberAccessExpressionSyntax member when member.Name.Identifier.ValueText is var memberName
                && TypesNamed(member.Expression.ToString().Split('.')[^1], type, byName).FirstOrDefault(candidate => candidate.Members.ContainsKey(memberName)) is { } holder:
                return Eval(holder.Members[memberName], onLinux, [], holder, types, byName, depth + 1);
            // AgentKind.Grok is comparable text. probe.Backend and call().Backend are not:
            // treating every member as its source spelling made every inequality true.
            case MemberAccessExpressionSyntax member when StaticMember(member):
                return new Value(Kind.Text, false, expression.ToString());
            case MemberAccessExpressionSyntax:
                return Value.Other;
            case InvocationExpressionSyntax invocation:
                if (OsCall(invocation, onLinux) is { } os) return os;
                if (ResolveCall(invocation, type, types, byName) is MethodDeclarationSyntax { ExpressionBody: { } body } target)
                    return Eval(Substitute(body.Expression, Redirect(target.ParameterList.Parameters, invocation.ArgumentList)),
                        onLinux, [], Owner(target, types) ?? type, types, byName, depth + 1);
                // A block helper that mentions the OS (PATH extensions, a catch filter) is not
                // itself an OS predicate. Expression-bodied OS checks are inlined above.
                return Value.Other;
            default:
                return Value.Other;
        }
    }

    private static Value And(BinaryExpressionSyntax binary, bool onLinux, Dictionary<string, ExpressionSyntax> row,
        TypeFacts type, Dictionary<string, TypeFacts> types, Dictionary<string, List<TypeFacts>> byName, int depth)
    {
        var left = Eval(binary.Left, onLinux, row, type, types, byName, depth + 1);
        var right = Eval(binary.Right, onLinux, row, type, types, byName, depth + 1);
        if (left.Kind == Kind.Bool && !left.Bool || right.Kind == Kind.Bool && !right.Bool) return Value.Boolean(false);
        if (left.Kind == Kind.Bool && left.Bool && right.Kind == Kind.Bool && right.Bool) return Value.Boolean(true);
        if (left.Kind == Kind.Os || right.Kind == Kind.Os) return Value.Os;
        // IsWindows() && !File.Exists(...) needs a fact that is not the OS, so it is not a
        // platform skip. A true OS term joined to something that still mentions the OS stays closed.
        if (left.Kind == Kind.Bool && left.Bool && right.Kind != Kind.Bool)
            return DependsOnOs(binary.Right, type, types, byName, 0) ? Value.Os : Value.Other;
        if (right.Kind == Kind.Bool && right.Bool && left.Kind != Kind.Bool)
            return DependsOnOs(binary.Left, type, types, byName, 0) ? Value.Os : Value.Other;
        return Value.Other;
    }

    private static Value Or(Value left, Value right)
    {
        if (left.Kind == Kind.Bool && left.Bool || right.Kind == Kind.Bool && right.Bool) return Value.Boolean(true);
        if (left.Kind == Kind.Bool && !left.Bool && right.Kind == Kind.Bool && !right.Bool) return Value.Boolean(false);
        if (left.Kind == Kind.Os || right.Kind == Kind.Os) return Value.Os;
        return Value.Other;
    }

    private static Value? OsCall(InvocationExpressionSyntax invocation, bool onLinux)
    {
        if (invocation.Expression is not MemberAccessExpressionSyntax access) return null;
        var method = access.Name.Identifier.ValueText;
        if (access.Expression.ToString() == "OperatingSystem" && method.StartsWith("Is", StringComparison.Ordinal))
        {
            var bit = method == "IsLinux" ? onLinux : method == "IsWindows" ? !onLinux : false;
            return Value.Boolean(bit);
        }
        if (method == "IsOSPlatform")
        {
            var platform = invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression.ToString() ?? "";
            var bit = platform.EndsWith("Linux", StringComparison.Ordinal) ? onLinux
                : platform.EndsWith("Windows", StringComparison.Ordinal) ? !onLinux : false;
            return Value.Boolean(bit);
        }
        return null;
    }

    private static bool DependsOnOs(SyntaxNode? node, TypeFacts type, Dictionary<string, TypeFacts> types,
        Dictionary<string, List<TypeFacts>> byName, int depth, HashSet<SyntaxNode>? stack = null)
    {
        if (node is null || depth > 8) return depth > 8;
        if (OsMemo!.TryGetValue(node, out var known)) return known;
        stack ??= new HashSet<SyntaxNode>(ReferenceEqualityComparer.Instance);
        if (!stack.Add(node)) return false;
        var seen = false;
        foreach (var current in node.DescendantNodesAndSelf())
        {
            if (current is not InvocationExpressionSyntax invocation) continue;
            if (OsCall(invocation, true) is not null) { seen = true; break; }
            if (ResolveCall(invocation, type, types, byName) is { } target
                && DependsOnOs(target, Owner(target, types) ?? type, types, byName, depth + 1, stack))
            { seen = true; break; }
        }
        if (!seen)
        {
            foreach (var name in node.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
            {
                if (MemberOf(type, name.Identifier.ValueText, types, byName) is { } member
                    && DependsOnOs(member, type, types, byName, depth + 1, stack))
                { seen = true; break; }
            }
        }
        OsMemo[node] = seen;
        return seen;
    }

    private static string? Resolve(ExpressionSyntax? expression, bool onLinux, Dictionary<string, ExpressionSyntax> row,
        TypeFacts type, TypeFacts also, Dictionary<string, TypeFacts> types, Dictionary<string, List<TypeFacts>> byName, int depth = 0)
    {
        if (expression is null || depth > 8) return null;
        switch (expression)
        {
            case LiteralExpressionSyntax { Token.Value: string text }: return text;
            case LiteralExpressionSyntax literal when literal.Token.Value is not null:
                return literal.Token.Value.ToString();
            case ParenthesizedExpressionSyntax parenthesized:
                return Resolve(parenthesized.Expression, onLinux, row, type, also, types, byName, depth + 1);
            case InterpolatedStringExpressionSyntax interpolated:
                var built = "";
                foreach (var part in interpolated.Contents)
                {
                    if (part is InterpolatedStringTextSyntax text)
                        built += text.TextToken.ValueText;
                    else if (part is InterpolationSyntax hole)
                    {
                        var folded = Resolve(hole.Expression, onLinux, row, type, also, types, byName, depth + 1);
                        if (folded is null) return null;
                        built += folded;
                    }
                    else return null;
                }
                return built;
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression):
                var left = Resolve(binary.Left, onLinux, row, type, also, types, byName, depth + 1);
                var right = Resolve(binary.Right, onLinux, row, type, also, types, byName, depth + 1);
                return left is null || right is null ? null : left + right;
            case ConditionalExpressionSyntax conditional:
                var condition = Eval(conditional.Condition, onLinux, row, type, types, byName, depth + 1);
                if (condition.Kind != Kind.Bool) return null;
                return Resolve(condition.Bool ? conditional.WhenTrue : conditional.WhenFalse, onLinux, row, type, also, types, byName, depth + 1);
            case IdentifierNameSyntax identifier when row.TryGetValue(identifier.Identifier.ValueText, out var bound):
                return Resolve(bound, onLinux, [], type, also, types, byName, depth + 1);
            case IdentifierNameSyntax identifier when MemberOf(type, identifier.Identifier.ValueText, types, byName) is { } member:
                return Resolve(member, onLinux, row, type, also, types, byName, depth + 1);
            case IdentifierNameSyntax identifier when !ReferenceEquals(type, also)
                && MemberOf(also, identifier.Identifier.ValueText, types, byName) is { } other:
                return Resolve(other, onLinux, row, also, also, types, byName, depth + 1);
            case MemberAccessExpressionSyntax member when TypesNamed(member.Expression.ToString().Split('.')[^1], type, byName)
                .FirstOrDefault(candidate => candidate.Members.ContainsKey(member.Name.Identifier.ValueText)) is { } holder:
                return Resolve(holder.Members[member.Name.Identifier.ValueText], onLinux, [], holder, also, types, byName, depth + 1);
            default: return null;
        }
    }

    private static Site? Marker(IEnumerable<AttributeSyntax> attributes, TypeFacts type, Dictionary<string, TypeFacts> types, Dictionary<string, List<TypeFacts>> byName)
    {
        var marker = attributes.FirstOrDefault(attribute => Named(attribute, "NativeLinuxOnly"));
        if (marker is null) return null;
        return new Site([], marker.ArgumentList?.Arguments.FirstOrDefault()?.Expression, null, type, "NativeLinuxOnly", "windows");
    }

    private static List<Dictionary<string, ExpressionSyntax>>? ArgumentRows(MethodDeclarationSyntax method)
    {
        var slots = method.ParameterList.Parameters.Where(parameter => !IsToken(parameter)).ToArray();
        var attributes = method.AttributeLists.SelectMany(list => list.Attributes).ToArray();
        if (attributes.Any(attribute => DataAttributes.Contains(SimpleAttribute(attribute)))) return null;
        var rows = attributes.Where(attribute => Named(attribute, "Arguments")).ToArray();
        if (slots.Length == 0) return [[]];
        if (rows.Length == 0) return null;
        var result = new List<Dictionary<string, ExpressionSyntax>>();
        foreach (var row in rows)
        {
            var arguments = row.ArgumentList?.Arguments ?? default;
            if (arguments.Count != slots.Length || arguments.Any(argument => argument.NameColon is not null)) return null;
            var map = new Dictionary<string, ExpressionSyntax>(StringComparer.Ordinal);
            for (var i = 0; i < slots.Length; i++)
                map[slots[i].Identifier.ValueText] = arguments[i].Expression;
            result.Add(map);
        }
        return result;
    }

    private static bool IsToken(ParameterSyntax parameter) =>
        parameter.Type?.ToString() is "CancellationToken" or "System.Threading.CancellationToken";

    private static MethodDeclarationSyntax? ResolveCall(InvocationExpressionSyntax call, TypeFacts type,
        Dictionary<string, TypeFacts> types, Dictionary<string, List<TypeFacts>> byName)
    {
        var name = SimpleName(call.Expression);
        if (name is null) return null;
        IEnumerable<TypeFacts> owners = call.Expression is MemberAccessExpressionSyntax access
            && access.Expression is not ThisExpressionSyntax and not BaseExpressionSyntax
            ? TypesNamed(access.Expression.ToString().Split('.')[^1], type, byName)
            : Chain(type, types, byName);
        var targets = owners.SelectMany(owner => owner.Methods).Where(method => method.Identifier.ValueText == name).Take(2).ToArray();
        return targets.Length == 1 ? targets[0] : null;
    }

    private static TypeFacts? Owner(SyntaxNode member, Dictionary<string, TypeFacts> types)
    {
        var declared = member.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();
        if (declared is null) return null;
        var names = declared.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().Reverse().Select(type => type.Identifier.ValueText);
        var ns = string.Join(".", declared.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(space => space.Name.ToString()));
        var identity = (ns.Length > 0 ? ns + "." : "") + string.Join("+", names);
        return types.GetValueOrDefault(identity);
    }

    private static ExpressionSyntax Substitute(ExpressionSyntax expression, Dictionary<string, ExpressionSyntax> redirect)
    {
        if (redirect.Count == 0) return expression;
        return expression.ReplaceNodes(expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Where(name => redirect.ContainsKey(name.Identifier.ValueText)),
            (original, _) => redirect[original.Identifier.ValueText]);
    }

    private static Dictionary<string, ExpressionSyntax> Redirect(SeparatedSyntaxList<ParameterSyntax> parameters, ArgumentListSyntax? arguments)
    {
        var map = new Dictionary<string, ExpressionSyntax>(StringComparer.Ordinal);
        var args = arguments?.Arguments ?? default;
        if (args.Count != parameters.Count || args.Any(argument => argument.NameColon is not null)) return map;
        for (var i = 0; i < parameters.Count; i++)
            map[parameters[i].Identifier.ValueText] = args[i].Expression;
        return map;
    }

    private static ConstructorDeclarationSyntax? ResolveConstructor(ObjectCreationExpressionSyntax created, TypeFacts type, Dictionary<string, List<TypeFacts>> byName)
    {
        var name = created.Type switch
        {
            GenericNameSyntax generic => generic.Identifier.ValueText,
            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
            _ => created.Type.ToString().Split('.')[^1],
        };
        var argc = created.ArgumentList?.Arguments.Count ?? 0;
        var owners = TypesNamed(name, type, byName).ToArray();
        var nested = owners.Where(candidate => candidate.Identity.StartsWith(type.Identity + "+", StringComparison.Ordinal)).ToArray();
        if (nested.Length > 0) owners = nested;
        var matched = owners.SelectMany(candidate => candidate.Constructors)
            .Where(constructor => constructor.ParameterList.Parameters.Count == argc).Take(2).ToArray();
        return matched.Length == 1 ? matched[0] : null;
    }

    private static ExpressionSyntax? MemberOf(TypeFacts type, string name, Dictionary<string, TypeFacts> types, Dictionary<string, List<TypeFacts>> byName)
    {
        foreach (var candidate in Chain(type, types, byName))
            if (candidate.Members.TryGetValue(name, out var body)) return body;
        return null;
    }

    private static IEnumerable<TypeFacts> Chain(TypeFacts type, Dictionary<string, TypeFacts> types, Dictionary<string, List<TypeFacts>> byName)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<TypeFacts>();
        queue.Enqueue(type);
        while (queue.TryDequeue(out var current))
        {
            if (!seen.Add(current.Identity)) continue;
            yield return current;
            foreach (var name in current.Bases)
                foreach (var next in TypesNamed(name, current, byName))
                    queue.Enqueue(next);
        }
    }

    private static IEnumerable<TypeFacts> TypesNamed(string name, TypeFacts from, Dictionary<string, List<TypeFacts>> byName) =>
        byName.GetValueOrDefault(name) ?? [];

    private static void Add(Dictionary<string, TypeFacts> types, Dictionary<string, List<TypeFacts>> byName, TypeDeclarationSyntax type)
    {
        var names = type.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().Reverse().Select(item => item.Identifier.ValueText);
        var ns = string.Join(".", type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(space => space.Name.ToString()));
        var identity = (ns.Length > 0 ? ns + "." : "") + string.Join("+", names);
        if (!types.TryGetValue(identity, out var facts))
        {
            facts = new TypeFacts { Identity = identity, Name = type.Identifier.ValueText };
            types[identity] = facts;
            if (!byName.TryGetValue(facts.Name, out var same))
                byName[facts.Name] = same = [];
            same.Add(facts);
        }
        facts.Bases.AddRange(type.BaseList?.Types.Select(baseType => baseType.Type is GenericNameSyntax generic
            ? generic.Identifier.ValueText : baseType.Type.ToString().Split('.')[^1]) ?? []);
        facts.Attributes.AddRange(type.AttributeLists.SelectMany(list => list.Attributes));
        foreach (var method in type.Members.OfType<MethodDeclarationSyntax>())
            facts.Methods.Add(method);
        foreach (var constructor in type.Members.OfType<ConstructorDeclarationSyntax>())
            facts.Constructors.Add(constructor);
        foreach (var field in type.Members.OfType<FieldDeclarationSyntax>())
            foreach (var variable in field.Declaration.Variables)
                if (variable.Initializer is not null)
                    facts.Members[variable.Identifier.ValueText] = variable.Initializer.Value;
        foreach (var property in type.Members.OfType<PropertyDeclarationSyntax>())
            if (property.ExpressionBody is not null)
                facts.Members[property.Identifier.ValueText] = property.ExpressionBody.Expression;
    }

    private static bool StaticMember(MemberAccessExpressionSyntax member)
    {
        var owner = member.Expression switch
        {
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            MemberAccessExpressionSyntax nested when StaticMember(nested) => nested.Name.Identifier.ValueText,
            _ => null,
        };
        return owner is { Length: > 0 } && char.IsUpper(owner[0]);
    }

    // expr ?? throw is a skip only when expr is null. File.Exists is not an OS fact.
    private static bool CoalesceThrow(SyntaxNode node)
    {
        for (var current = node.Parent; current is not null && current is not StatementSyntax; current = current.Parent)
            if (current is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.CoalesceExpression) && binary.Right.Contains(node))
                return true;
        return false;
    }

    // A skip whose exception is caught and asserted is not a skip of this test.
    // A when-filter is not assumed to catch.
    private static bool CaughtByBroadHandler(SyntaxNode node)
    {
        for (SyntaxNode? current = node.Parent; current is not null; current = current.Parent)
        {
            if (current is not TryStatementSyntax attempt || !attempt.Block.Contains(node)) continue;
            foreach (var clause in attempt.Catches)
            {
                if (clause.Filter is not null) continue;
                var caught = clause.Declaration?.Type.ToString();
                if (caught is null || caught is "Exception" or "System.Exception" || caught.EndsWith("SkipTestException", StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    private static bool InsideAssertion(SyntaxNode node)
    {
        for (var current = node; current is not null; current = current.Parent)
        {
            if (current is not AnonymousFunctionExpressionSyntax lambda || lambda.Parent is not ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax invocation } })
                continue;
            var name = SimpleName(invocation.Expression);
            if (name is "Throw" or "ThrowAsync" or "NotThrow" or "NotThrowAsync" or "Throws" or "ThrowsAsync") return true;
        }
        return false;
    }

    private static string? SimpleName(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
        MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
        _ => null,
    };

    private static bool Named(AttributeSyntax attribute, string name)
    {
        var simple = SimpleAttribute(attribute);
        return simple == name || simple == name + "Attribute";
    }

    private static string SimpleAttribute(AttributeSyntax attribute) => attribute.Name.ToString().Split('.')[^1];

    private static (string Namespace, string Class) Split(string identity)
    {
        var dot = identity.LastIndexOf('.');
        return dot < 0 ? ("", identity) : (identity[..dot], identity[(dot + 1)..]);
    }

    private static string[] JudgedSources(string root)
    {
        var owners = TestProjectOwners.Read(root);
        var judged = new HashSet<string>(StringComparer.Ordinal);
        foreach (var directory in Directory.EnumerateDirectories(Path.Combine(root, "tests")))
        {
            var project = "tests/" + Path.GetFileName(directory);
            if (!owners.Has(project) || project.Contains("Probe", StringComparison.Ordinal)) continue;
            var projectFile = Directory.EnumerateFiles(directory, "*.csproj").FirstOrDefault();
            if (projectFile is null || !File.ReadAllText(projectFile).Contains("TUnit", StringComparison.Ordinal)) continue;
            judged.Add(project);
        }
        var paths = new List<string>();
        var pending = new Stack<string>();
        pending.Push(Path.Combine(root, "tests"));
        while (pending.TryPop(out var current))
        {
            foreach (var child in Directory.EnumerateDirectories(current))
            {
                var name = Path.GetFileName(child);
                if (name is "bin" or "obj" || name.StartsWith("bin-", StringComparison.Ordinal)) continue;
                pending.Push(child);
            }
            foreach (var file in Directory.EnumerateFiles(current, "*.cs"))
            {
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                var compiled = owners.Of(relative);
                if (compiled is { Count: 0 }) continue;
                if (compiled is not null && !compiled.Any(judged.Contains)) continue;
                if (compiled is null && !judged.Any(project => relative.StartsWith(project + "/", StringComparison.Ordinal))) continue;
                paths.Add(relative);
            }
        }
        return paths.ToArray();
    }
}
