using System.Text.Json;
using Antiphon.Nightly;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-2740. A test that skips on windows or linux has to be named in
/// tests/expected-platform-skips.json for that platform, and each row has to name a test
/// that still exists and still skips with a reason that begins with its reasonPrefix.
/// The read is the source, on either host. A form that is not a plain platform skip is
/// named and is not treated as one.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class ExpectedPlatformSkipClosureTests
{
    [Test]
    public void Source_platform_skips_match_the_roster()
    {
        var diff = PlatformSkipRoster.Compare(RepoRoot());
        diff.Clean.ShouldBeTrue(diff.Describe());
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Antiphon.sln was not found.");
    }
}

/// <summary>The source read of tests/expected-platform-skips.json. One pass, both directions.</summary>
internal static class PlatformSkipRoster
{
    private const string Windows = "windows";
    private const string Linux = "linux";

    internal readonly record struct Found(string Identity, string Platform, string Reason);

    internal sealed record Diff(IReadOnlyList<string> Missing, IReadOnlyList<string> Stale, IReadOnlyList<string> Uncertain)
    {
        public bool Clean => Missing.Count == 0 && Stale.Count == 0 && Uncertain.Count == 0;

        public string Describe() =>
            "missing=[" + string.Join(", ", Missing) + "] stale=[" + string.Join(", ", Stale)
            + "] uncertain=[" + string.Join(", ", Uncertain) + "]";
    }

    public static Diff Compare(string root)
    {
        var testsDir = Path.Combine(root, "tests");
        var model = SourceModel.Read(testsDir);
        var rosterPath = Path.Combine(testsDir, "expected-platform-skips.json");
        var roster = ReadRoster(rosterPath);
        // The same walk the roster exporter already uses for "the reason is still in the source".
        var index = new NightlyCsMethodIndex(testsDir);
        index.MapClassFiles();
        var missing = new List<string>();
        var stale = new List<string>();
        var uncertain = new List<string>(model.Uncertain);

        foreach (var skip in model.Skips.OrderBy(s => s.Identity, StringComparer.Ordinal).ThenBy(s => s.Platform, StringComparer.Ordinal))
        {
            var covered = roster.Any(row => row.Platform == skip.Platform && row.Test == skip.Identity
                && skip.Reason.StartsWith(row.ReasonPrefix, StringComparison.Ordinal));
            if (!covered)
                missing.Add(skip.Platform + " " + skip.Identity + " | " + skip.Reason);
        }

        missing = missing.Distinct(StringComparer.Ordinal).ToList();
        uncertain = uncertain.Distinct(StringComparer.Ordinal).ToList();

        foreach (var row in roster)
        {
            if (!model.Tests.Contains(row.Test))
            {
                stale.Add("absent " + row.Platform + " " + row.Test);
                continue;
            }

            if (!ReasonSeen(model, index, row))
                stale.Add("reason " + row.Platform + " " + row.Test);
        }

        return new Diff(missing, stale, uncertain);
    }

    private static bool ReasonSeen(SourceModel model, NightlyCsMethodIndex index, Row row)
    {
        if (model.Reasons(row.Test).Any(reason => reason.StartsWith(row.ReasonPrefix, StringComparison.Ordinal)))
            return true;
        var methodDot = row.Test.LastIndexOf('.');
        if (methodDot < 1)
            return false;
        var method = row.Test[(methodDot + 1)..];
        var head = row.Test[..methodDot];
        var classDot = head.LastIndexOf('.');
        if (classDot < 1)
            return false;
        foreach (var text in index.ReachableSkipTexts(head[(classDot + 1)..], method, head[..classDot], fold: false))
        {
            if (text.StartsWith(row.ReasonPrefix, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private readonly record struct Row(string Platform, string Test, string ReasonPrefix);

    private static Row[] ReadRoster(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var rows = new List<Row>();
        foreach (var entry in doc.RootElement.GetProperty("entries").EnumerateArray())
        {
            var platform = entry.GetProperty("platform").GetString() ?? "";
            var test = entry.GetProperty("test").GetString() ?? "";
            var prefix = entry.GetProperty("reasonPrefix").GetString() ?? "";
            rows.Add(new Row(platform, test, prefix));
        }

        return rows.ToArray();
    }

    private sealed class SourceModel
    {
        public List<Found> Skips { get; } = [];
        public HashSet<string> Tests { get; } = new(StringComparer.Ordinal);
        public List<string> Uncertain { get; } = [];
        private readonly Dictionary<string, List<string>> _reasons = new(StringComparer.Ordinal);

        public IEnumerable<string> Reasons(string identity) =>
            _reasons.TryGetValue(identity, out var reasons) ? reasons : [];

        public static SourceModel Read(string testsDir)
        {
            var probe = "Antiphon.NativeLinuxPolicy.Probe" + Path.DirectorySeparatorChar;
            var files = Directory.EnumerateFiles(testsDir, "*.cs", SearchOption.AllDirectories)
                .Where(path =>
                {
                    if (path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        || path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                        return false;
                    // The same fixture project LinuxOnlyCensus leaves out. Its markers are not suite tests.
                    var relative = Path.GetRelativePath(testsDir, path);
                    return !relative.StartsWith(probe, StringComparison.Ordinal);
                })
                .ToArray();
            var trees = new List<(string Path, CompilationUnitSyntax Root)>();
            foreach (var path in files)
            {
                var text = File.ReadAllText(path);
                var tree = CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.Preview), path);
                var errors = tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Take(1).ToArray();
                if (errors.Length > 0)
                {
                    trees.Add((path, null!));
                    continue;
                }

                trees.Add((path, tree.GetCompilationUnitRoot()));
            }

            var classes = new Dictionary<string, ClassFacts>(StringComparer.Ordinal);
            var model2 = new SourceModel();
            foreach (var (path, root) in trees)
            {
                if (root is null)
                {
                    model2.Uncertain.Add("parse " + Path.GetRelativePath(testsDir, path));
                    continue;
                }

                foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
                {
                    if (type is not ClassDeclarationSyntax and not RecordDeclarationSyntax and not StructDeclarationSyntax)
                        continue;
                    if (type.Parent is TypeDeclarationSyntax)
                        continue;
                    AddType(classes, type, "");
                }
            }

            var globals = ResolveConstants(classes);
            var windowsOnly = WindowsOnlyReasons(classes, globals);
            foreach (var facts in classes.Values)
                model2.ReadClass(facts, windowsOnly, globals);
            return model2;
        }

        private static Dictionary<string, string> ResolveConstants(Dictionary<string, ClassFacts> classes)
        {
            var global = new Dictionary<string, string>(StringComparer.Ordinal);
            var pending = new List<(string Key, string Local, ExpressionSyntax Expr, ClassFacts Facts)>();
            foreach (var facts in classes.Values)
            {
                var plus = facts.Name.LastIndexOf('+');
                var simple = plus >= 0 ? facts.Name[(plus + 1)..] : facts.Name;
                foreach (var part in facts.Parts)
                {
                    foreach (var field in part.Members.OfType<FieldDeclarationSyntax>())
                    {
                        if (!field.Modifiers.Any(m => m.IsKind(SyntaxKind.ConstKeyword)))
                            continue;
                        foreach (var variable in field.Declaration.Variables)
                        {
                            if (variable.Initializer?.Value is not { } expr)
                                continue;
                            var local = variable.Identifier.Text;
                            var key = simple + "." + local;
                            var full = facts.Namespace + "." + facts.Name + "." + local;
                            if (expr is LiteralExpressionSyntax { Token.Value: string text })
                            {
                                facts.Constants[local] = text;
                                global[key] = text;
                                global[full] = text;
                            }
                            else
                            {
                                pending.Add((key, local, expr, facts));
                            }
                        }
                    }
                }
            }

            for (var guard = 0; pending.Count > 0 && guard < 8; guard++)
            {
                var next = new List<(string Key, string Local, ExpressionSyntax Expr, ClassFacts Facts)>();
                foreach (var item in pending)
                {
                    var merged = new Dictionary<string, string>(global, StringComparer.Ordinal);
                    foreach (var pair in item.Facts.Constants)
                        merged[pair.Key] = pair.Value;
                    var resolved = StringOf(item.Expr, merged);
                    if (resolved is null)
                    {
                        next.Add(item);
                        continue;
                    }

                    item.Facts.Constants[item.Local] = resolved;
                    global[item.Key] = resolved;
                    global[item.Facts.Namespace + "." + item.Facts.Name + "." + item.Local] = resolved;
                }

                if (next.Count == pending.Count)
                    break;
                pending = next;
            }

            return global;
        }

        private static void AddType(Dictionary<string, ClassFacts> classes, TypeDeclarationSyntax type, string outer)
        {
            var ns = NamespaceOf(type);
            var name = outer.Length == 0 ? type.Identifier.Text : outer + "+" + type.Identifier.Text;
            var key = ns + "." + name;
            if (!classes.TryGetValue(key, out var facts))
            {
                facts = new ClassFacts(ns, name);
                classes[key] = facts;
            }

            facts.Parts.Add(type);
            foreach (var nested in type.Members.OfType<TypeDeclarationSyntax>())
            {
                if (nested is ClassDeclarationSyntax or RecordDeclarationSyntax or StructDeclarationSyntax)
                    AddType(classes, nested, name);
            }
        }

        private static string NamespaceOf(SyntaxNode node)
        {
            var names = new List<string>();
            for (var current = node.Parent; current is not null; current = current.Parent)
            {
                if (current is BaseNamespaceDeclarationSyntax ns)
                    names.Insert(0, ns.Name.ToString());
            }

            return string.Join(".", names);
        }

        private static Dictionary<string, string> WindowsOnlyReasons(Dictionary<string, ClassFacts> classes, Dictionary<string, string> globals)
        {
            var reasons = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!classes.TryGetValue("Antiphon.Tests.Scripts.WindowsUnitSkipRoster", out var roster))
                return reasons;
            var constants = new Dictionary<string, string>(globals, StringComparer.Ordinal);
            foreach (var pair in roster.Constants)
                constants[pair.Key] = pair.Value;
            foreach (var part in roster.Parts)
            {
                foreach (var field in part.Members.OfType<FieldDeclarationSyntax>())
                {
                    var named = field.Declaration.Variables.FirstOrDefault(v => v.Identifier.Text == "WindowsOnly");
                    if (named?.Initializer?.Value is not ExpressionSyntax initializer)
                        continue;
                    var expressions = initializer switch
                    {
                        CollectionExpressionSyntax cols => cols.Elements.OfType<ExpressionElementSyntax>().Select(e => e.Expression),
                        ImplicitArrayCreationExpressionSyntax array => array.Initializer.Expressions,
                        ArrayCreationExpressionSyntax array => array.Initializer?.Expressions ?? [],
                        _ => [],
                    };
                    foreach (var expression in expressions)
                    {
                        var args = CreationArguments(expression);
                        if (args is not { Count: >= 5 })
                            continue;
                        var list = args.Value;
                        var cls = StringOf(list[1].Expression, constants);
                        var method = StringOf(list[2].Expression, constants);
                        var reason = StringOf(list[4].Expression, constants);
                        if (cls is null || method is null || reason is null)
                            continue;
                        reasons[cls + "." + method] = reason;
                    }
                }
            }

            return reasons;
        }

        private void ReadClass(ClassFacts facts, Dictionary<string, string> windowsOnly, Dictionary<string, string> globals)
        {
            var constants = new Dictionary<string, string>(globals, StringComparer.Ordinal);
            foreach (var pair in facts.Constants)
                constants[pair.Key] = pair.Value;
            var osNames = OsFacts(facts.Parts);
            var methods = new List<MethodFacts>();
            foreach (var part in facts.Parts)
            {
                foreach (var method in part.Members.OfType<MethodDeclarationSyntax>())
                    methods.Add(new MethodFacts(method, IsTest(method)));
            }

            var classAttributesRead = TryAttributeSkip(facts.Parts.SelectMany(part => part.AttributeLists), constants, out var classSkip, out var classUnreadable);
            foreach (var method in methods)
            {
                if (!method.IsTest)
                    continue;
                var identity = facts.Namespace + "." + facts.Name + "." + method.Declaration.Identifier.Text;
                if (facts.Parts.Any(part => part.TypeParameterList is not null))
                {
                    Uncertain.Add("generic " + identity);
                    continue;
                }

                Tests.Add(identity);
                var reasons = new List<string>();
                var skips = new List<Found>();
                // NativeLinuxOnly is a real Windows skip, and the rc exclusion census already
                // accounts for it. The roster explains a skip that still runs. A body skip on
                // the same platform never runs, so it is not a second roster row.
                var attributed = new HashSet<string>(StringComparer.Ordinal);
                if (!classAttributesRead)
                {
                    if (classUnreadable)
                        Uncertain.Add("attribute " + identity);
                }
                else if (classSkip is { } fromClass)
                {
                    attributed.Add(fromClass.Platform);
                    reasons.Add(fromClass.Reason);
                }

                if (!TryAttributeSkip(method.Declaration.AttributeLists, constants, out var fromMethod, out var methodUnreadable))
                {
                    if (methodUnreadable)
                        Uncertain.Add("attribute " + identity);
                }
                else if (fromMethod is { } methodSkip)
                {
                    attributed.Add(methodSkip.Platform);
                    reasons.Add(methodSkip.Reason);
                }

                ReadBody(identity, method.Declaration, methods, constants, osNames, windowsOnly, skips, reasons, Uncertain);
                foreach (var skip in skips)
                {
                    if (!attributed.Contains(skip.Platform))
                        Skips.Add(skip);
                }
                _reasons[identity] = reasons.Distinct(StringComparer.Ordinal).ToList();
            }
        }

        private static void ReadBody(
            string identity, MethodDeclarationSyntax method, List<MethodFacts> methods,
            Dictionary<string, string> constants, Dictionary<string, OsFact> osNames,
            Dictionary<string, string> windowsOnly, List<Found> skips, List<string> reasons, List<string> uncertain)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { method.Identifier.Text };
            Walk(method, identity, methods, constants, osNames, windowsOnly, skips, reasons, uncertain, seen);
        }

        private static void Walk(
            MethodDeclarationSyntax method, string identity, List<MethodFacts> methods,
            Dictionary<string, string> constants, Dictionary<string, OsFact> osNames,
            Dictionary<string, string> windowsOnly, List<Found> skips, List<string> reasons,
            List<string> uncertain, HashSet<string> seen)
        {
            var body = method.Body ?? (SyntaxNode?)method.ExpressionBody;
            if (body is null)
                return;
            var statements = method.Body is { } block
                ? block.Statements.ToArray()
                : method.ExpressionBody is { } arrow
                    ? new StatementSyntax[] { SyntaxFactory.ExpressionStatement(arrow.Expression) }
                    : [];
            foreach (var statement in statements)
            {
                if (!ReadStatement(statement, identity, methods, constants, osNames, windowsOnly, skips, reasons, uncertain, seen))
                    break;
            }

            foreach (var literal in SkipLiterals(body, constants))
                reasons.Add(literal);
        }

        /// <returns>false when a later statement is not reached.</returns>
        private static bool ReadStatement(
            StatementSyntax statement, string identity, List<MethodFacts> methods,
            Dictionary<string, string> constants, Dictionary<string, OsFact> osNames,
            Dictionary<string, string> windowsOnly, List<Found> skips, List<string> reasons,
            List<string> uncertain, HashSet<string> seen)
        {
            statement = Unwrap(statement);
            if (statement is BlockSyntax block)
            {
                foreach (var child in block.Statements)
                {
                    if (!ReadStatement(child, identity, methods, constants, osNames, windowsOnly, skips, reasons, uncertain, seen))
                        return false;
                }

                return true;
            }

            if (statement is IfStatementSyntax ifStatement)
                return ReadIf(ifStatement, identity, methods, constants, osNames, windowsOnly, skips, reasons, uncertain, seen);

            if (statement is ExpressionStatementSyntax expression)
            {
                ReadExpression(expression.Expression, identity, methods, constants, osNames, windowsOnly, skips, reasons, uncertain, seen);
                return true;
            }

            if (statement is LocalDeclarationStatementSyntax or EmptyStatementSyntax)
                return true;

            if (statement is ReturnStatementSyntax or ThrowStatementSyntax)
                return false;

            if (statement is UsingStatementSyntax usingStatement)
                return ReadStatement(usingStatement.Statement, identity, methods, constants, osNames, windowsOnly, skips, reasons, uncertain, seen);
            if (statement is LockStatementSyntax lockStatement)
                return ReadStatement(lockStatement.Statement, identity, methods, constants, osNames, windowsOnly, skips, reasons, uncertain, seen);
            if (statement is CheckedStatementSyntax checkedStatement)
                return ReadStatement(checkedStatement.Block, identity, methods, constants, osNames, windowsOnly, skips, reasons, uncertain, seen);
            if (statement is UnsafeStatementSyntax unsafeStatement)
                return ReadStatement(unsafeStatement.Block, identity, methods, constants, osNames, windowsOnly, skips, reasons, uncertain, seen);
            if (statement is TryStatementSyntax tryStatement)
            {
                var reached = ReadStatement(tryStatement.Block, identity, methods, constants, osNames, windowsOnly, skips, reasons, uncertain, seen);
                foreach (var catchClause in tryStatement.Catches)
                {
                    if (catchClause.Block is { } catchBlock && ContainsPlatformSkip(catchBlock) && MaybeOs(catchBlock, osNames))
                        uncertain.Add("catch " + identity + " " + Line(catchClause));
                }

                if (tryStatement.Finally is { } finalizer)
                {
                    var after = ReadStatement(finalizer.Block, identity, methods, constants, osNames, windowsOnly, skips, reasons, uncertain, seen);
                    return reached && after;
                }

                return reached;
            }

            // A skip inside a loop, switch or local function is a platform skip only when its
            // condition is an OS fact this read did not already fold. A caught gate is an observation.
            if (ContainsPlatformSkip(statement) && MaybeOs(statement, osNames) && !ObservedOnly(statement))
                uncertain.Add("nested " + identity + " " + Line(statement));
            return statement is not BreakStatementSyntax and not ContinueStatementSyntax and not GotoStatementSyntax;
        }

        private static bool ReadIf(
            IfStatementSyntax ifStatement, string identity, List<MethodFacts> methods,
            Dictionary<string, string> constants, Dictionary<string, OsFact> osNames,
            Dictionary<string, string> windowsOnly, List<Found> skips, List<string> reasons,
            List<string> uncertain, HashSet<string> seen)
        {
            var condition = OsOf(ifStatement.Condition, osNames);
            if (condition is not null)
            {
                // A lane counts only where the OS fact forces the branch. A parameter beside the
                // fact forces nothing, so that skip is not a platform-skip obligation.
                NoteBranch(identity, condition.Value, ifStatement.Statement, whenTrue: true, constants, osNames, windowsOnly, skips, reasons, uncertain);
                if (ifStatement.Else is null)
                    return true;
                if (ifStatement.Else.Statement is IfStatementSyntax elseIf)
                    return ReadIf(elseIf, identity, methods, constants, osNames, windowsOnly, skips, reasons, uncertain, seen);
                NoteBranch(identity, condition.Value, ifStatement.Else.Statement, whenTrue: false, constants, osNames, windowsOnly, skips, reasons, uncertain);
                return true;
            }

            // The condition names an OS fact in a shape this read cannot fold.
            if (ContainsPlatformSkip(ifStatement) && MaybeOs(ifStatement.Condition, osNames) && !ObservedOnly(ifStatement))
                uncertain.Add("if " + identity + " " + Line(ifStatement));
            return true;
        }

        private static void NoteBranch(
            string identity, OsFact condition, StatementSyntax statement, bool whenTrue,
            Dictionary<string, string> constants, Dictionary<string, OsFact> osNames,
            Dictionary<string, string> windowsOnly, List<Found> skips, List<string> reasons, List<string> uncertain)
        {
            foreach (var platform in new[] { Windows, Linux })
            {
                var lane = platform == Windows ? condition.OnWindows : condition.OnLinux;
                var runs = whenTrue ? lane == true : lane == false;
                if (!runs)
                    continue;
                if (PureSkipReason(statement, constants, platform, osNames) is { } reason)
                {
                    skips.Add(new Found(identity, platform, reason));
                    reasons.Add(reason);
                    continue;
                }

                if (platform == Linux && LinuxSkipOnLinuxReason(statement, windowsOnly) is { } linuxReason)
                {
                    skips.Add(new Found(identity, Linux, linuxReason));
                    reasons.Add(linuxReason);
                    continue;
                }

                if (HasUnreadStatementSkip(statement))
                    uncertain.Add("if " + identity + " " + Line(statement));
            }
        }

        private static void ReadExpression(
            ExpressionSyntax expression, string identity, List<MethodFacts> methods,
            Dictionary<string, string> constants, Dictionary<string, OsFact> osNames,
            Dictionary<string, string> windowsOnly, List<Found> skips, List<string> reasons,
            List<string> uncertain, HashSet<string> seen)
        {
            if (expression is not InvocationExpressionSyntax invocation)
                return;
            var (qualifier, name) = CallName(invocation);
            if (name is "Unless" or "When" && qualifier is "Skip")
            {
                var args = invocation.ArgumentList.Arguments;
                if (args.Count < 2 || OsOf(args[0].Expression, osNames) is not { } condition || StringOf(args[1].Expression, constants) is not { } reason)
                {
                    uncertain.Add("skip-call " + identity + " " + Line(invocation));
                    return;
                }

                if (name == "Unless")
                    AddWhereFalse(identity, condition, reason, skips, reasons);
                else
                    AddWhereTrue(identity, condition, reason, skips, reasons);
                return;
            }

            if (name == "Require" && qualifier is "NativeLinuxGate")
            {
                TakeGate(identity, Windows, invocation, constants, skips, reasons, uncertain);
                return;
            }

            if (name == "Require" && qualifier is "NativeWindowsGate")
            {
                TakeGate(identity, Linux, invocation, constants, skips, reasons, uncertain);
                return;
            }

            if (name == "SkipOnLinux")
            {
                var args = invocation.ArgumentList.Arguments;
                if (args.Count < 2 || NameOf(args[0].Expression) is not { } cls || NameOf(args[1].Expression) is not { } method
                    || !windowsOnly.TryGetValue(cls + "." + method, out var reason))
                {
                    uncertain.Add("SkipOnLinux " + identity + " " + Line(invocation));
                    return;
                }

                skips.Add(new Found(identity, Linux, reason));
                reasons.Add(reason);
                return;
            }

            if (qualifier is not null)
                return;
            var helper = methods.FirstOrDefault(candidate => candidate.Declaration.Identifier.Text == name);
            if (helper is null)
                return;
            var helperBody = helper.Declaration.Body ?? (SyntaxNode?)helper.Declaration.ExpressionBody;
            if (helperBody is null || !ContainsPlatformSkip(helperBody))
                return;
            // Another test's skip belongs to that test. A helper's own platform skip does not
            // depend on its arguments when the condition is an OS fact, so the arguments are read.
            if (helper.IsTest)
                return;
            if (seen.Add(name))
                Walk(helper.Declaration, identity, methods, constants, osNames, windowsOnly, skips, reasons, uncertain, seen);
        }

        private static void TakeGate(
            string identity, string platform, InvocationExpressionSyntax invocation,
            Dictionary<string, string> constants, List<Found> skips, List<string> reasons, List<string> uncertain)
        {
            var args = invocation.ArgumentList.Arguments;
            if (args.Count < 1 || StringOf(args[0].Expression, constants) is not { } reason)
            {
                uncertain.Add("gate " + identity + " " + Line(invocation));
                return;
            }

            skips.Add(new Found(identity, platform, reason));
            reasons.Add(reason);
        }

        private static void AddWhereFalse(string identity, OsFact condition, string reason, List<Found> skips, List<string> reasons)
        {
            if (condition.OnWindows == false)
                skips.Add(new Found(identity, Windows, reason));
            if (condition.OnLinux == false)
                skips.Add(new Found(identity, Linux, reason));
            reasons.Add(reason);
        }

        private static void AddWhereTrue(string identity, OsFact condition, string reason, List<Found> skips, List<string> reasons)
        {
            if (condition.OnWindows == true)
                skips.Add(new Found(identity, Windows, reason));
            if (condition.OnLinux == true)
                skips.Add(new Found(identity, Linux, reason));
            reasons.Add(reason);
        }

        private readonly record struct OsFact(bool? OnWindows, bool? OnLinux);

        private readonly record struct PlatformReason(string Platform, string Reason);

        private static bool TryAttributeSkip(
            IEnumerable<AttributeListSyntax> lists, Dictionary<string, string> constants,
            out PlatformReason? found, out bool unreadable)
        {
            found = null;
            unreadable = false;
            foreach (var attribute in lists.SelectMany(list => list.Attributes))
            {
                var name = SimpleName(attribute.Name);
                if (name is not ("NativeLinuxOnly" or "NativeLinuxOnlyAttribute"))
                    continue;
                var args = attribute.ArgumentList?.Arguments;
                if (args is null || args.Value.Count != 1 || StringOf(args.Value[0].Expression, constants) is not { } reason)
                {
                    unreadable = true;
                    return false;
                }

                found = new PlatformReason(Windows, reason);
            }

            return true;
        }

        private static string? PureSkipReason(
            StatementSyntax statement, Dictionary<string, string> constants, string platform, Dictionary<string, OsFact> osNames)
        {
            statement = Unwrap(statement);
            if (statement is BlockSyntax block)
            {
                string? reason = null;
                foreach (var child in block.Statements)
                {
                    if (child is ReturnStatementSyntax)
                        continue;
                    var part = SkipReason(child, constants, platform, osNames);
                    if (part is null)
                        return null;
                    reason ??= part;
                    if (reason != part)
                        return null;
                }

                return reason;
            }

            return SkipReason(statement, constants, platform, osNames);
        }

        private static string? SkipReason(
            SyntaxNode node, Dictionary<string, string> constants, string platform, Dictionary<string, OsFact> osNames)
        {
            if (node is ExpressionStatementSyntax expression)
                node = expression.Expression;
            if (node is ThrowStatementSyntax thrown && thrown.Expression is not null)
                node = thrown.Expression;
            if (node is InvocationExpressionSyntax invocation)
            {
                var (qualifier, name) = CallName(invocation);
                if (qualifier == "Skip" && name == "Test")
                {
                    var args = invocation.ArgumentList.Arguments;
                    return args.Count == 1 ? StringOf(args[0].Expression, constants, platform, osNames) : null;
                }
            }

            if (node is ObjectCreationExpressionSyntax created && IsSkipException(created.Type) && created.ArgumentList is { } args2)
                return args2.Arguments.Count == 1 ? StringOf(args2.Arguments[0].Expression, constants, platform, osNames) : null;
            return null;
        }

        private static string? LinuxSkipOnLinuxReason(StatementSyntax statement, Dictionary<string, string> windowsOnly)
        {
            statement = Unwrap(statement);
            if (statement is BlockSyntax block)
            {
                string? reason = null;
                foreach (var child in block.Statements)
                {
                    if (child is ReturnStatementSyntax)
                        continue;
                    var part = SkipOnLinuxReason(child, windowsOnly);
                    if (part is null)
                        return null;
                    reason ??= part;
                    if (reason != part)
                        return null;
                }

                return reason;
            }

            return SkipOnLinuxReason(statement, windowsOnly);
        }

        private static string? SkipOnLinuxReason(SyntaxNode node, Dictionary<string, string> windowsOnly)
        {
            if (node is ExpressionStatementSyntax expression)
                node = expression.Expression;
            if (node is not InvocationExpressionSyntax invocation)
                return null;
            var (_, name) = CallName(invocation);
            if (name != "SkipOnLinux")
                return null;
            var args = invocation.ArgumentList.Arguments;
            if (args.Count < 2 || NameOf(args[0].Expression) is not { } cls || NameOf(args[1].Expression) is not { } method)
                return null;
            return windowsOnly.TryGetValue(cls + "." + method, out var reason) ? reason : null;
        }

        private static bool HasUnreadStatementSkip(StatementSyntax statement)
        {
            statement = Unwrap(statement);
            if (statement is BlockSyntax block)
                return block.Statements.Any(child => child is not ReturnStatementSyntax && IsDirectSkip(child));
            return IsDirectSkip(statement);
        }

        private static bool IsDirectSkip(SyntaxNode node)
        {
            if (node is ExpressionStatementSyntax expression)
                node = expression.Expression;
            if (node is ThrowStatementSyntax thrown && thrown.Expression is not null)
                node = thrown.Expression;
            if (node is InvocationExpressionSyntax invocation)
            {
                var (qualifier, name) = CallName(invocation);
                if (qualifier == "Skip" && name is "Test" or "Unless" or "When")
                    return true;
                if (name == "Require" && qualifier is "NativeLinuxGate" or "NativeWindowsGate")
                    return true;
                if (name == "SkipOnLinux")
                    return true;
            }

            return node is ObjectCreationExpressionSyntax created && IsSkipException(created.Type);
        }

        /// <summary>A gate or skip that a test catches and does not rethrow is the test observing it.</summary>
        private static bool ObservedOnly(SyntaxNode statement)
        {
            var found = false;
            foreach (var node in statement.DescendantNodesAndSelf())
            {
                if (!IsDirectSkip(node))
                    continue;
                found = true;
                var tried = node.Ancestors().OfType<TryStatementSyntax>().FirstOrDefault();
                if (tried is null || !Swallows(tried))
                    return false;
            }

            return found;
        }

        private static bool Swallows(TryStatementSyntax tried)
        {
            if (tried.Catches.Count == 0)
                return false;
            foreach (var catchClause in tried.Catches)
            {
                if (catchClause.Filter is not null)
                    return false;
                if (catchClause.Declaration is { } declaration
                    && declaration.Type.ToString() is not ("Exception" or "System.Exception"))
                    return false;
                if (catchClause.Block.DescendantNodes().Any(node => node is ThrowStatementSyntax or ThrowExpressionSyntax))
                    return false;
            }

            return true;
        }

        private static IEnumerable<string> SkipLiterals(SyntaxNode body, Dictionary<string, string> constants)
        {
            foreach (var invocation in body.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var (qualifier, name) = CallName(invocation);
                if (qualifier == "Skip" && name is "Test" or "Unless" or "When")
                {
                    var args = invocation.ArgumentList.Arguments;
                    var index = name == "Test" ? 0 : 1;
                    if (args.Count > index && StringOf(args[index].Expression, constants) is { } reason)
                        yield return reason;
                }
            }

            foreach (var created in body.DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
            {
                if (!IsSkipException(created.Type) || created.ArgumentList is not { } args || args.Arguments.Count != 1)
                    continue;
                if (StringOf(args.Arguments[0].Expression, constants) is { } reason)
                    yield return reason;
            }
        }

        private static bool ContainsPlatformSkip(SyntaxNode node)
        {
            foreach (var invocation in node.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                var (qualifier, name) = CallName(invocation);
                if (qualifier == "Skip" && name is "Test" or "Unless" or "When")
                    return true;
                if (name is "Require" && qualifier is "NativeLinuxGate" or "NativeWindowsGate")
                    return true;
                if (name == "SkipOnLinux")
                    return true;
            }

            return node.DescendantNodesAndSelf().OfType<ObjectCreationExpressionSyntax>().Any(created => IsSkipException(created.Type));
        }

        private static OsFact? OsOf(ExpressionSyntax expression, Dictionary<string, OsFact> osNames)
        {
            expression = Strip(expression);
            if (expression is PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression } not)
            {
                var inner = OsOf(not.Operand, osNames);
                return inner is null ? null : new OsFact(Negate(inner.Value.OnWindows), Negate(inner.Value.OnLinux));
            }

            if (expression is BinaryExpressionSyntax binary
                && (binary.IsKind(SyntaxKind.LogicalAndExpression) || binary.IsKind(SyntaxKind.LogicalOrExpression)))
            {
                var left = OsOf(binary.Left, osNames);
                var right = OsOf(binary.Right, osNames);
                // Neither side is an OS fact. File.Exists && something stays a non-platform condition.
                if (left is null && right is null)
                    return null;
                var knownLeft = left ?? new OsFact(null, null);
                var knownRight = right ?? new OsFact(null, null);
                return binary.IsKind(SyntaxKind.LogicalAndExpression)
                    ? new OsFact(And(knownLeft.OnWindows, knownRight.OnWindows), And(knownLeft.OnLinux, knownRight.OnLinux))
                    : new OsFact(Or(knownLeft.OnWindows, knownRight.OnWindows), Or(knownLeft.OnLinux, knownRight.OnLinux));
            }

            if (expression is InvocationExpressionSyntax or MemberAccessExpressionSyntax)
            {
                var (qualifier, name) = expression is InvocationExpressionSyntax invocation
                    ? CallName(invocation)
                    : CallNameMember((MemberAccessExpressionSyntax)expression);
                if (qualifier == "OperatingSystem" && name == "IsWindows")
                    return new OsFact(true, false);
                if (qualifier == "OperatingSystem" && name == "IsLinux")
                    return new OsFact(false, true);
                // macOS is not a roster lane. It is neither windows nor linux.
                if (qualifier == "OperatingSystem" && name == "IsMacOS")
                    return new OsFact(false, false);
                if (qualifier == "RuntimeInformation" && name == "IsOSPlatform" && expression is InvocationExpressionSyntax os
                    && os.ArgumentList.Arguments.Count == 1)
                {
                    var argument = os.ArgumentList.Arguments[0].Expression.ToString();
                    if (argument is "OSPlatform.Windows")
                        return new OsFact(true, false);
                    if (argument is "OSPlatform.Linux")
                        return new OsFact(false, true);
                    return null;
                }
            }

            if (expression is IdentifierNameSyntax id && osNames.TryGetValue(id.Identifier.Text, out var named))
                return named;
            if (expression is InvocationExpressionSyntax call && call.Expression is IdentifierNameSyntax called
                && call.ArgumentList.Arguments.Count == 0 && osNames.TryGetValue(called.Identifier.Text, out var calledFact))
                return calledFact;
            return null;
        }

        private static bool? Negate(bool? value) => value is null ? null : !value;

        private static bool? And(bool? left, bool? right) =>
            left == false || right == false ? false : left == true && right == true ? true : null;

        private static bool? Or(bool? left, bool? right) =>
            left == true || right == true ? true : left == false && right == false ? false : null;

        private static Dictionary<string, OsFact> OsFacts(IEnumerable<TypeDeclarationSyntax> parts)
        {
            var facts = new Dictionary<string, OsFact>(StringComparer.Ordinal);
            var properties = parts.SelectMany(part => part.Members.OfType<PropertyDeclarationSyntax>()).ToArray();
            var methods = parts.SelectMany(part => part.Members.OfType<MethodDeclarationSyntax>()).ToArray();
            for (var guard = 0; guard < 8; guard++)
            {
                var added = false;
                foreach (var property in properties)
                {
                    if (facts.ContainsKey(property.Identifier.Text))
                        continue;
                    if (BodyOf(property.ExpressionBody, property.AccessorList) is { } body && OsOf(body, facts) is { } fact)
                    {
                        facts[property.Identifier.Text] = fact;
                        added = true;
                    }
                }

                foreach (var method in methods)
                {
                    if (method.ParameterList.Parameters.Count != 0 || facts.ContainsKey(method.Identifier.Text))
                        continue;
                    if (BodyOf(method.ExpressionBody, method.Body) is { } body && OsOf(body, facts) is { } fact)
                    {
                        facts[method.Identifier.Text] = fact;
                        added = true;
                    }
                }

                if (!added)
                    break;
            }

            return facts;
        }

        private static ExpressionSyntax? BodyOf(ArrowExpressionClauseSyntax? arrow, BlockSyntax? block)
        {
            if (arrow is not null)
                return arrow.Expression;
            if (block is { Statements.Count: 1 } && block.Statements[0] is ReturnStatementSyntax { Expression: { } returned })
                return returned;
            return null;
        }

        private static ExpressionSyntax? BodyOf(ArrowExpressionClauseSyntax? arrow, AccessorListSyntax? accessors)
        {
            if (arrow is not null)
                return arrow.Expression;
            var getter = accessors?.Accessors.FirstOrDefault(accessor => accessor.IsKind(SyntaxKind.GetAccessorDeclaration));
            return BodyOf(getter?.ExpressionBody, getter?.Body);
        }

        private static bool MaybeOs(SyntaxNode node, Dictionary<string, OsFact> osNames)
        {
            foreach (var id in node.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
            {
                var name = id.Identifier.Text;
                if (osNames.ContainsKey(name))
                    return true;
                if (name is "OperatingSystem" or "RuntimeInformation" or "OSPlatform" or "IsLinux" or "IsWindows")
                    return true;
            }

            return false;
        }

        private static SeparatedSyntaxList<ArgumentSyntax>? CreationArguments(ExpressionSyntax expression) =>
            expression switch
            {
                ObjectCreationExpressionSyntax created => created.ArgumentList?.Arguments,
                ImplicitObjectCreationExpressionSyntax created => created.ArgumentList.Arguments,
                InvocationExpressionSyntax call => call.ArgumentList.Arguments,
                _ => null,
            };

        private static string? StringOf(ExpressionSyntax expression, Dictionary<string, string> constants) =>
            StringOf(expression, constants, null, null);

        private static string? StringOf(
            ExpressionSyntax expression, Dictionary<string, string> constants, string? platform, Dictionary<string, OsFact>? osNames)
        {
            expression = Strip(expression);
            if (expression is LiteralExpressionSyntax { Token.Value: string text })
                return text;
            if (expression is ConditionalExpressionSyntax conditional && platform is not null && osNames is not null
                && OsOf(conditional.Condition, osNames) is { } fact)
            {
                var lane = platform == Windows ? fact.OnWindows : fact.OnLinux;
                if (lane is bool taken)
                    return StringOf(taken ? conditional.WhenTrue : conditional.WhenFalse, constants, platform, osNames);
            }

            if (expression is InterpolatedStringExpressionSyntax interpolated)
            {
                var built = new System.Text.StringBuilder();
                foreach (var content in interpolated.Contents)
                {
                    if (content is InterpolatedStringTextSyntax literal)
                        built.Append(literal.TextToken.ValueText);
                    else if (content is InterpolationSyntax hole && StringOf(hole.Expression, constants, platform, osNames) is { } part)
                        built.Append(part);
                    else
                        return null;
                }

                return built.ToString();
            }

            if (expression is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression } added)
            {
                var left = StringOf(added.Left, constants, platform, osNames);
                var right = StringOf(added.Right, constants, platform, osNames);
                return left is null || right is null ? null : left + right;
            }

            if (expression is IdentifierNameSyntax id && constants.TryGetValue(id.Identifier.Text, out var named))
                return named;
            if (expression is MemberAccessExpressionSyntax member)
            {
                var compact = member.ToString().Replace(" ", "", StringComparison.Ordinal);
                if (constants.TryGetValue(compact, out var qualified))
                    return qualified;
                if (member.Expression is IdentifierNameSyntax owner
                    && constants.TryGetValue(owner.Identifier.Text + "." + member.Name.Identifier.Text, out qualified))
                    return qualified;
            }

            return null;
        }

        private static string? NameOf(ExpressionSyntax expression)
        {
            expression = Strip(expression);
            if (expression is InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "nameof" } } invocation
                && invocation.ArgumentList.Arguments.Count == 1)
            {
                var argument = Strip(invocation.ArgumentList.Arguments[0].Expression);
                return argument switch
                {
                    IdentifierNameSyntax id => id.Identifier.Text,
                    MemberAccessExpressionSyntax member => member.Name.Identifier.Text,
                    _ => null,
                };
            }

            return StringOf(expression, new Dictionary<string, string>());
        }

        private static (string? Qualifier, string Name) CallName(InvocationExpressionSyntax invocation) =>
            invocation.Expression switch
            {
                IdentifierNameSyntax id => (null, id.Identifier.Text),
                MemberAccessExpressionSyntax member => CallNameMember(member),
                _ => ("", invocation.Expression.ToString()),
            };

        private static (string? Qualifier, string Name) CallNameMember(MemberAccessExpressionSyntax member)
        {
            var qualifier = member.Expression switch
            {
                IdentifierNameSyntax id => id.Identifier.Text,
                MemberAccessExpressionSyntax outer => outer.Name.Identifier.Text,
                _ => member.Expression.ToString(),
            };
            return (qualifier, member.Name.Identifier.Text);
        }

        private static StatementSyntax Unwrap(StatementSyntax statement)
        {
            while (statement is BlockSyntax { Statements.Count: 1 } block)
                statement = block.Statements[0];
            return statement;
        }

        private static ExpressionSyntax Strip(ExpressionSyntax expression)
        {
            while (expression is ParenthesizedExpressionSyntax parenthesized)
                expression = parenthesized.Expression;
            return expression;
        }

        private static bool IsTest(MethodDeclarationSyntax method) =>
            method.AttributeLists.SelectMany(list => list.Attributes).Any(attribute => SimpleName(attribute.Name) is "Test" or "TestAttribute");

        private static bool IsSkipException(TypeSyntax type)
        {
            var text = type.ToString();
            return text == "SkipTestException" || text.EndsWith(".SkipTestException", StringComparison.Ordinal);
        }

        private static string SimpleName(NameSyntax name) =>
            name switch
            {
                IdentifierNameSyntax id => id.Identifier.Text,
                QualifiedNameSyntax qualified => qualified.Right.Identifier.Text,
                AliasQualifiedNameSyntax alias => alias.Name.Identifier.Text,
                GenericNameSyntax generic => generic.Identifier.Text,
                _ => name.ToString(),
            };

        private static string Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1 + "";
    }

    private sealed class ClassFacts(string ns, string name)
    {
        public string Namespace { get; } = ns;
        public string Name { get; } = name;
        public List<TypeDeclarationSyntax> Parts { get; } = [];
        public Dictionary<string, string> Constants { get; } = new(StringComparer.Ordinal);
    }

    private sealed class MethodFacts(MethodDeclarationSyntax declaration, bool isTest)
    {
        public MethodDeclarationSyntax Declaration { get; } = declaration;
        public bool IsTest { get; } = isTest;
    }
}
