using System.Text.Encodings.Web;
using System.Text.Json;
using Antiphon.Nightly;
using Antiphon.Tests.TestHelpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-2740. A release reads only the windows rows of tests/expected-platform-skips.json: RcChunkOutcome.ExpectedSkip
/// accepts a NotExecuted row whose test matches a windows (or live-context) row and whose DebugTrace is exactly
/// "Skipped: " + reasonPrefix. So a test that skips on Windows and is not excluded on Windows by the rc profile of
/// tests/test-execution-policy.json needs such a row with that exact reason. Rows that exist, on either platform, must
/// still name a test and a reachable reason (the nightly SourceGaps and ReasonGaps reader). The read is the syntax of
/// tests/**/*.cs, so it gives the same answer on every host.
///
/// A Windows skip is the NativeLinuxOnly attribute on the method or class; Skip.Test or new SkipTestException under an
/// if whose condition is true on Windows, or in the else of one that is false there; Skip.Unless(false on Windows) or
/// Skip.When(true on Windows); or one of these in a method the test calls by simple name (its class, then its base
/// classes) or as Type.Method on a type of tests/, with a reason parameter bound to the call's argument. A condition is
/// OperatingSystem.IsX() and RuntimeInformation.IsOSPlatform(OSPlatform.X) under !, &amp;&amp; and ||. One that still depends
/// on anything else on Windows is a host or case skip and is not read. Awaited calls and calls inside declarations are
/// read like any other call.
///
/// Limits: a call on an instance or expression (x.M(), new X().M(), (await F()).M()) or to a simple name no class of the
/// chain declares is not followed; it is named uncertain when a method of that name holding a Windows skip belongs to a
/// type the calling class names. A Type.M whose simple name several types of tests/ share, none of them nested in the
/// caller or in its namespace, reads them all (a using directive is not read), so a red there can be a namesake. A skip
/// or call inside a lambda or inside a try that has a catch is not read, nor a
/// [Test] method a class inherits. A reason that is not a literal or a const is accepted when the test has any windows
/// row (ReasonGaps reads that text).
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class ExpectedPlatformSkipClosureTests
{
    [Test]
    public void Every_windows_skip_a_release_reads_has_its_roster_row()
    {
        var problems = WindowsSkipRoster.Problems(RepoRoot());
        problems.ShouldBeEmpty(string.Join(Environment.NewLine, problems));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Antiphon.sln was not found.");
    }
}

internal static class WindowsSkipRoster
{
    private const string RosterFile = "tests/expected-platform-skips.json";
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static List<string> Problems(string root)
    {
        var source = SkipSource.Read(Path.Combine(root, "tests"));
        var roster = NightlyChunkVerdict.SkipRoster(Path.Combine(root, "tests", "expected-platform-skips.json"));
        var rows = roster.Select(e => (Test: PsValue.Str(PsValue.Prop(e, "test")), Platform: PsValue.Str(PsValue.Prop(e, "platform")),
            Reason: PsValue.Str(PsValue.Prop(e, "reasonPrefix")), Class: NightlyChunkVerdict.ReasonClass(e))).ToArray();
        var excluded = NightlyPolicy.ProfileExclusions(NightlyPolicy.Read(root, "").Object, "rc", "", "windows");
        bool Scheduled(string test) => !NightlyPolicy.NodeExcluded(
            new PlainObject(("ClassName", test[..test.LastIndexOf('.')]), ("Method", test[(test.LastIndexOf('.') + 1)..])), excluded);

        var problems = new List<string>();
        foreach (var (test, reasons) in source.Skips.Where(pair => Scheduled(pair.Key)).OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var read = rows.Where(r => r.Test == test && (r.Platform == "windows" || r.Class == "live-context")).ToArray();
            foreach (var reason in reasons.Order(StringComparer.Ordinal))
            {
                if (reason is null ? read.Length > 0 : read.Any(r => r.Reason == reason))
                    continue;
                problems.Add("missing: " + test + " skips on Windows and no windows row of " + RosterFile
                    + " has its exact reason; add (rows are hand-edited):" + Environment.NewLine
                    + "    {" + Environment.NewLine
                    + "      \"platform\": \"windows\"," + Environment.NewLine
                    + "      \"test\": " + JsonSerializer.Serialize(test, Json) + "," + Environment.NewLine
                    + "      \"reasonPrefix\": " + JsonSerializer.Serialize(reason ?? "<the skip text>", Json) + Environment.NewLine
                    + "    },");
            }
        }

        foreach (var (test, call) in source.Uncertain.Where(u => Scheduled(u.Test)).Distinct().Order())
            problems.Add("uncertain: " + test + " calls " + call + ", which this read does not follow, and a method of that name holds a Windows skip");
        foreach (var platform in new[] { "windows", "linux" })
        {
            foreach (var test in NightlyExpectedSkips.SourceGaps(root, platform, roster, null))
                problems.Add("stale: the " + platform + " row of " + RosterFile + " for " + test + " names no test; remove it");
            foreach (var test in NightlyExpectedSkips.ReasonGaps(root, platform, roster, null))
                problems.Add("stale: the " + platform + " row of " + RosterFile + " for " + test + " has a reasonPrefix its test no longer throws");
        }

        return problems;
    }
}

/// <summary>The syntax read: each test's Windows skip reasons (null: not a literal or const) and the calls it does not follow.</summary>
internal sealed class SkipSource
{
    private const string MarkerAttribute = "Native" + "LinuxOnly"; // the Linux-only skip attribute, named so LinuxOnlyCensus reads no marker here
    private sealed record TypeFacts(string Identity, string Name, List<string> Bases, List<MethodDeclarationSyntax> Methods, List<AttributeSyntax> Attributes,
        Dictionary<string, ExpressionSyntax> Constants, List<TypeDeclarationSyntax> Parts)
    {
        // Only an unresolved call with a known skip holder needs this second syntax walk.
        private HashSet<string>? _mentions;
        public HashSet<string> Mentions => _mentions ??= Parts.SelectMany(part => part.DescendantNodes())
            .OfType<SimpleNameSyntax>().Select(n => n.Identifier.Text).ToHashSet(StringComparer.Ordinal);
    }
    // A reason is a text, a parameter of the method that holds it (Parameter >= 0), or unknown (neither).
    private readonly record struct Reason(string? Text, int Parameter = -1);
    private sealed record Summary(List<Reason> Skips, List<(string Call, TypeFacts In)> Unfollowed);

    private readonly Dictionary<string, TypeFacts> _types = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<TypeFacts>> _bySimpleName = new(StringComparer.Ordinal);
    private readonly Dictionary<MethodDeclarationSyntax, Summary?> _summaries = [];
    private readonly Dictionary<MethodDeclarationSyntax, TypeFacts> _owner = [];
    private readonly Dictionary<string, List<MethodDeclarationSyntax>> _byMethodName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _holders = new(StringComparer.Ordinal);
    public Dictionary<string, HashSet<string?>> Skips { get; } = new(StringComparer.Ordinal);
    public List<(string Test, string Call)> Uncertain { get; } = [];

    public static SkipSource Read(string testsDir)
    {
        var read = new SkipSource();
        var sep = Path.DirectorySeparatorChar;
        // The NativeLinuxPolicy probe project is a fixture whose markers are not suite tests (as in LinuxOnlyCensus).
        var paths = Directory.EnumerateFiles(testsDir, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{sep}bin{sep}") && !path.Contains($"{sep}obj{sep}")
                && !path.Contains($"Antiphon.NativeLinuxPolicy.Probe{sep}"));
        // Share the nightly readers' checkout text. Parse independent files concurrently, then
        // merge partial types and walk calls on one thread in the original source order.
        var options = new CSharpParseOptions(LanguageVersion.Preview);
        var declarations = CheckoutText.ReadAll(paths).AsParallel().AsOrdered()
            .WithDegreeOfParallelism(Math.Min(4, Environment.ProcessorCount))
            .Select(text => CSharpSyntaxTree.ParseText(text, options).GetCompilationUnitRoot()
                .DescendantNodes().OfType<TypeDeclarationSyntax>().Where(t => t is not InterfaceDeclarationSyntax).ToArray());
        foreach (var file in declarations)
            foreach (var type in file)
                read.Add(type);

        foreach (var type in read._types.Values)
        {
            var attributed = type.Attributes.Select(a => read.MarkerReason(a, type)).OfType<Reason>().ToList();
            foreach (var method in type.Methods.Where(m => m.AttributeLists.SelectMany(l => l.Attributes).Any(a => Named(a, "Test"))))
            {
                var test = type.Identity + "." + method.Identifier.Text;
                var own = method.AttributeLists.SelectMany(l => l.Attributes).Select(a => read.MarkerReason(a, type)).OfType<Reason>();
                // A test the attribute skips never runs its body on Windows, so its body is not read.
                var reasons = attributed.Concat(own).ToList();
                if (reasons.Count == 0)
                {
                    var summary = read.Summarize(method)!;
                    reasons = summary.Skips;
                    read.Uncertain.AddRange(summary.Unfollowed.Where(u => read.HoldsSkip(u.Call, u.In)).Select(u => (test, u.Call)));
                }

                if (reasons.Count > 0)
                    read.Skips[test] = reasons.Select(r => r.Text).ToHashSet(StringComparer.Ordinal);
            }
        }

        return read;
    }

    private void Add(TypeDeclarationSyntax type)
    {
        var names = type.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().Reverse().Select(t => t.Identifier.Text);
        var ns = string.Join(".", type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => n.Name.ToString()));
        var identity = (ns.Length > 0 ? ns + "." : "") + string.Join("+", names);
        if (!_types.TryGetValue(identity, out var facts))
        {
            _types[identity] = facts = new TypeFacts(identity, type.Identifier.Text, [], [], [], new(StringComparer.Ordinal), []);
            if (!_bySimpleName.TryGetValue(type.Identifier.Text, out var same))
                _bySimpleName[type.Identifier.Text] = same = [];
            same.Add(facts);
        }

        facts.Bases.AddRange(type.BaseList?.Types.Select(b => b.Type is GenericNameSyntax g ? g.Identifier.Text : b.Type.ToString().Split('.')[^1]) ?? []);
        facts.Attributes.AddRange(type.AttributeLists.SelectMany(l => l.Attributes));
        facts.Parts.Add(type);
        foreach (var method in type.Members.OfType<MethodDeclarationSyntax>())
        {
            facts.Methods.Add(method);
            _owner[method] = facts;
            if (!_byMethodName.TryGetValue(method.Identifier.Text, out var named))
                _byMethodName[method.Identifier.Text] = named = [];
            named.Add(method);
        }

        foreach (var field in type.Members.OfType<FieldDeclarationSyntax>().Where(f => f.Modifiers.Any(SyntaxKind.ConstKeyword)))
            foreach (var variable in field.Declaration.Variables.Where(v => v.Initializer is not null))
                facts.Constants[variable.Identifier.Text] = variable.Initializer!.Value;
    }

    // The method's Windows skips, its own and those of the helpers it follows, and the call names it does not follow.
    private Summary? Summarize(MethodDeclarationSyntax method)
    {
        if (_summaries.TryGetValue(method, out var known))
            return known; // null while in progress: a recursive call adds nothing
        _summaries[method] = null;
        var type = _owner[method];
        var summary = new Summary([], []);
        var body = (SyntaxNode?)method.Body ?? method.ExpressionBody;
        var locals = body?.DescendantNodes().OfType<LocalFunctionStatementSyntax>().Select(l => l.Identifier.Text).ToHashSet() ?? [];
        foreach (var node in body?.DescendantNodes() ?? [])
        {
            if (node is not (InvocationExpressionSyntax or ObjectCreationExpressionSyntax) || Reached(node, body!) is not { } gated)
                continue;
            if (node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "Skip" }, Name.Identifier.Text: "Test" } }
                || node is ObjectCreationExpressionSyntax creation && creation.Type.ToString().EndsWith("SkipTestException", StringComparison.Ordinal))
            {
                if (gated)
                    summary.Skips.Add(Resolve(FirstArgument(node), method, type));
                continue;
            }

            if (node is not InvocationExpressionSyntax call)
                continue;
            var name = call.Expression switch
            {
                SimpleNameSyntax simple => simple.Identifier.Text,
                MemberAccessExpressionSyntax member => member.Name.Identifier.Text,
                _ => null,
            };
            var qualifier = call.Expression is MemberAccessExpressionSyntax { Expression: var on } ? on : null;
            if (name is null || locals.Contains(name))
                continue;
            if (qualifier is IdentifierNameSyntax { Identifier.Text: "Skip" })
            {
                var args = call.ArgumentList.Arguments;
                if (args.Count == 2 && OnWindows(args[0].Expression) == (name == "When"))
                    summary.Skips.Add(Resolve(args[1].Expression, method, type));
                continue;
            }

            // Type.M, Outer.Type.M and Namespace.Type.M name a type of tests/ by their last simple name.
            var typeName = qualifier switch
            {
                SimpleNameSyntax simple => simple.Identifier.Text,
                MemberAccessExpressionSyntax { Name: var last } => last.Identifier.Text,
                _ => null,
            };
            var knownType = typeName is not null && _bySimpleName.ContainsKey(typeName);
            var owners = qualifier is null or ThisExpressionSyntax ? Chain(type) : TypesNamed(typeName, type);
            var targets = owners.SelectMany(t => t.Methods).Where(m => m.Identifier.Text == name).ToArray();
            if (targets.Length == 0 && !knownType)
                summary.Unfollowed.Add(((qualifier is IdentifierNameSyntax q ? q.Identifier.Text + "." : qualifier is null ? "" : "(expression).") + name, type));
            foreach (var target in targets)
            {
                if (Summarize(target) is not { } inner)
                    continue;
                summary.Unfollowed.AddRange(inner.Unfollowed);
                foreach (var reason in inner.Skips)
                {
                    var args = call.ArgumentList.Arguments;
                    summary.Skips.Add(reason.Parameter < 0 ? reason
                        : reason.Parameter < args.Count && args[reason.Parameter].NameColon is null ? Resolve(args[reason.Parameter].Expression, method, type)
                        : new Reason(null));
                }
            }
        }

        _summaries[method] = summary;
        return summary;
    }

    // Whether Windows reaches the node: null when it does not or cannot be told (a lambda, a try with a catch, an if
    // that is not decided on Windows); else whether an operating-system if leads to it.
    private static bool? Reached(SyntaxNode node, SyntaxNode body)
    {
        var gated = false;
        for (var (child, current) = (node, node.Parent); current is not null && child != body; (child, current) = (current, current.Parent))
        {
            switch (current)
            {
                case AnonymousFunctionExpressionSyntax:
                case TryStatementSyntax tried when tried.Block == child && tried.Catches.Count > 0:
                    return null;
                case IfStatementSyntax branch when branch.Condition != child:
                    if (OnWindows(branch.Condition) != (branch.Statement == child))
                        return null;
                    gated = true;
                    break;
            }
        }

        return gated;
    }

    // The type and the base classes of tests/ it names, nearest first.
    private IEnumerable<TypeFacts> Chain(TypeFacts type)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<TypeFacts>([type]);
        while (queue.TryDequeue(out var current))
        {
            if (!seen.Add(current.Identity))
                continue;
            yield return current;
            foreach (var name in current.Bases)
                foreach (var next in TypesNamed(name, current))
                    queue.Enqueue(next);
        }
    }

    // The types of tests/ a simple name can mean from this type, nearest first as C# looks them up: a type nested in
    // the type or its outer types, then one of its namespace or an outer namespace, else every type of that name.
    private List<TypeFacts> TypesNamed(string? name, TypeFacts from)
    {
        var all = name is null ? null : _bySimpleName.GetValueOrDefault(name);
        if (all is not { Count: > 1 })
            return all ?? [];
        for (var scope = from.Identity + "+"; ; scope = scope[..(scope[..^1].LastIndexOfAny(['.', '+']) + 1)])
        {
            var near = all.Where(t => t.Identity == scope + name).ToList();
            if (near.Count > 0 || scope.Length == 0)
                return near.Count > 0 ? near : all;
        }
    }

    // An unfollowed call matters when a method of that name holding a Windows skip is declared by a type the calling
    // class names (an instance comes from somewhere its type is written).
    private bool HoldsSkip(string call, TypeFacts caller)
    {
        var name = call[(call.LastIndexOf('.') + 1)..];
        if (!_holders.TryGetValue(name, out var holders))
            _holders[name] = holders = (_byMethodName.GetValueOrDefault(name) ?? []).Where(m => Summarize(m) is { Skips.Count: > 0 }).Select(m => _owner[m].Name).ToHashSet();
        return holders.Count > 0 && holders.Overlaps(caller.Mentions);
    }

    private Reason Resolve(ExpressionSyntax? expression, MethodDeclarationSyntax? method, TypeFacts type)
    {
        switch (expression)
        {
            case LiteralExpressionSyntax { Token.Value: string text }:
                return new Reason(text);
            case ParenthesizedExpressionSyntax parenthesized:
                return Resolve(parenthesized.Expression, method, type);
            case InterpolatedStringExpressionSyntax interpolated when interpolated.Contents.All(c => c is InterpolatedStringTextSyntax):
                return new Reason(string.Concat(interpolated.Contents.Select(c => ((InterpolatedStringTextSyntax)c).TextToken.ValueText)));
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression):
                var (left, right) = (Resolve(binary.Left, method, type), Resolve(binary.Right, method, type));
                return new Reason(left.Text is null || right.Text is null ? null : left.Text + right.Text);
            case IdentifierNameSyntax id when method?.ParameterList.Parameters.IndexOf(p => p.Identifier.Text == id.Identifier.Text) is >= 0 and var index:
                return new Reason(null, index);
            case IdentifierNameSyntax id when Chain(type).FirstOrDefault(t => t.Constants.ContainsKey(id.Identifier.Text)) is { } holder:
                return Resolve(holder.Constants[id.Identifier.Text], null, holder);
            case MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax owner, Name.Identifier.Text: var constant }
                when TypesNamed(owner.Identifier.Text, type).FirstOrDefault(t => t.Constants.ContainsKey(constant)) is { } holder:
                return Resolve(holder.Constants[constant], null, holder);
            default:
                return new Reason(null);
        }
    }

    private Reason? MarkerReason(AttributeSyntax attribute, TypeFacts type) =>
        Named(attribute, MarkerAttribute) ? Resolve(attribute.ArgumentList?.Arguments.FirstOrDefault()?.Expression, null, type) : null;

    private static bool Named(AttributeSyntax attribute, string name)
    {
        var simple = attribute.Name.ToString().Split('.')[^1];
        return simple == name || simple == name + "Attribute";
    }

    private static ExpressionSyntax? FirstArgument(SyntaxNode site) => site switch
    {
        InvocationExpressionSyntax invocation => invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression,
        ObjectCreationExpressionSyntax creation => creation.ArgumentList?.Arguments.FirstOrDefault()?.Expression,
        _ => null,
    };

    // Whether the condition is true on Windows; null when it also depends on something else there.
    private static bool? OnWindows(ExpressionSyntax expression) => expression switch
    {
        ParenthesizedExpressionSyntax p => OnWindows(p.Expression),
        PrefixUnaryExpressionSyntax n when n.IsKind(SyntaxKind.LogicalNotExpression) => !OnWindows(n.Operand),
        BinaryExpressionSyntax b when b.IsKind(SyntaxKind.LogicalAndExpression) => OnWindows(b.Left) & OnWindows(b.Right),
        BinaryExpressionSyntax b when b.IsKind(SyntaxKind.LogicalOrExpression) => OnWindows(b.Left) | OnWindows(b.Right),
        InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "OperatingSystem" }, Name.Identifier.Text: var os } }
            => os == "IsWindows" ? true : os.StartsWith("IsWindows", StringComparison.Ordinal) ? null : os.StartsWith("Is", StringComparison.Ordinal) ? false : null,
        InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "IsOSPlatform" } } platform
            when platform.ArgumentList.Arguments.FirstOrDefault()?.Expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "OSPlatform" }, Name.Identifier.Text: var named }
            => named == "Windows",
        _ => null,
    };
}
