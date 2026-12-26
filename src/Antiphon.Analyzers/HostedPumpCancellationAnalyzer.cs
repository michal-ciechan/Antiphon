using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Antiphon.Analyzers;

/// <summary>
/// CARD-0277: a hosted service's pump (or a channel adapter's ReceiveAsync) must not end on a cancellation catch while the
/// token that owns the loop is still live; a timeout on a helper's deadline would otherwise stop the pump for good.
/// ANT1021 reports a typed OperationCanceledException/TaskCanceledException catch in a pump method whose paths leave the
/// pump (return, yield break, throw, break, loop condition false, fallthrough past the loop) without the owning token being
/// cancelled, unless the catch is a reviewed row of <see cref="KnownSafeCatches"/>. ANT1022 reports a row that matches no
/// catch, so the list only shrinks. The engine is syntactic and unchanged from HostedPumpCancellationGuardTests: hosted
/// means a direct base named BackgroundService, IHostedService or IHostedLifecycleService on any partial declaration;
/// loops in local functions and lambdas, indirect inheritance, aliases and helper calls are not followed. Production
/// sources only (server/, src/, Antiphon.AppHost/, no migrations or generated files); a compilation with a tests/ source
/// is not checked. HostedPumpCancellationGuardTests now checks that each project with a hosted type runs the analyzers.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class HostedPumpCancellationAnalyzer : DiagnosticAnalyzer
{
    public const string UnownedExitId = "ANT1021";
    public const string UnusedAllowanceId = "ANT1022";

    private const string AdapterBase = "IChannelAdapter";
    private static readonly string[] HostedBases = ["BackgroundService", "IHostedService", "IHostedLifecycleService"];
    private static readonly string[] ProductionRoots = ["server/", "src/", "Antiphon.AppHost/"];
    private static readonly string[] GeneratedSuffixes = [".Designer.cs", ".generated.cs", ".g.cs", ".g.i.cs"];

    public sealed class CatchKey
    {
        public CatchKey(string path, string type, string method, string fingerprint)
        {
            Path = path;
            Type = type;
            Method = method;
            Fingerprint = fingerprint;
        }

        public string Path { get; }
        public string Type { get; }
        public string Method { get; }
        public string Fingerprint { get; }

        public override bool Equals(object? other) => other is CatchKey key && key.Path == Path && key.Type == Type
            && key.Method == Method && key.Fingerprint == Fingerprint;

        public override int GetHashCode() => (Path + "|" + Type + "|" + Method + "|" + Fingerprint).GetHashCode();
    }

    public sealed class CatchAllowance
    {
        public CatchAllowance(CatchKey key, string owner, string proof)
        {
            Key = key;
            Owner = owner;
            Proof = proof;
        }

        public CatchKey Key { get; }
        public string Owner { get; }
        public string Proof { get; }
    }

    private readonly record struct CatchPath(bool StopsAtCondition = false, SyntaxNode? Target = null, bool IsContinue = false);

    public static readonly ImmutableArray<CatchAllowance> KnownSafeCatches = ImmutableArray.Create<CatchAllowance>(
        new(new("Antiphon.AppHost/Supervisor/DaemonProcessService.cs", "DaemonProcessService", "TailLogAsync",
            "7162EDE5F6FBB0634761E62DEACC7D6E69B33FB437253A5D4673C714FC73D80F"),
            "AppHost supervision", "Both the plain file reader and idle delay take the tailer's token; neither has a deadline."),
        new(new("server/Application/Review/ReviewTaskTranscriptService.cs", "ReviewTaskTranscriptService", "ExecuteAsync",
            "216901A6D8F14DB9F50102C270044373FB875198B0C169079B863F961470495E"),
            "Review transcripts", "The five-second budget ends the final active-task sweep after the periodic loop has already exited."),
        new(new("server/Application/Review/ReviewTraceOtlpExport.cs", "ReviewTraceOtlpExporter", "SendAsync",
            "D6C4804464ED48EC43C1A41CB84C85E74EFD113B37F3D0040F4C181FF180FCF2"),
            "Review trace export", "A timed-out POST retries within the send budget or logs a drop on exhaustion. The scan continues with later batches and the exporter keeps polling."),
        new(new("server/Application/Review/ReviewWorkflowExecutor.cs", "ReviewWorkflowExecutor", "ExecuteAsync",
            "589A14928EC02B87C7A3BA866DC9A762CAB182D1DCFFE744DB4C63CAEB404EB3"),
            "Review workflows", "ReviewExecutorSignal wraps SemaphoreSlim.WaitAsync, which returns false for its timeout."),
        new(new("server/Infrastructure/Supervision/AgentSupervisorHostedService.cs", "AgentSupervisorHostedService", "ExecuteAsync",
            "92F5C869611103FED6F4502055D3B98EEDAC93CD90277D031E9F0A88B1D0A236"),
            "Agent supervision", "The tick catches live-token failures around all work; the outer timer uses the worker token."),
        new(new("server/Infrastructure/Supervision/AwayDigestHostedService.cs", "AwayDigestHostedService", "ExecuteAsync",
            "88C5817027629FD6DDA3A0A46822DB85B6DEABF47649EBF2E541D23A706F4721"),
            "Away digests", "SweepOneAsync handles live-token failures for each notifier; the outer timer uses the worker token."),
        new(new("server/Infrastructure/Supervision/SessionHealthHostedService.cs", "SessionHealthHostedService", "ExecuteAsync",
            "21019098A7945337876DF99327DF0262D42EF959AF22A42C47D9F020A41C64E1"),
            "Session health", "Each watch and queue flush handles live-token faults locally; the outer timer uses the worker token."),
        new(new("src/Antiphon.SessionRunner/AuditCleanupService.cs", "AuditCleanupService", "ExecuteAsync",
            "092B4F0803641A980E15D93D8D8861D87EB352800A05C808972631524D3C76AE"),
            "Runner audit cleanup", "RunPass performs synchronous audit and pty-host cleanup; the cancellation wait is the worker timer."));

    private static readonly DiagnosticDescriptor UnownedExit = new(
        UnownedExitId,
        "Hosted pump ends on a cancellation the owning token did not request",
        "{0}: {1}.{2}: {3} with owning token live ({4})",
        "Antiphon.Hosting",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Let a timeout or a helper's own deadline retry or recover; leave the pump only when the token that owns " +
            "the loop is cancelled. A catch that is safe for another reason is reviewed into KnownSafeCatches with its proof.");

    private static readonly DiagnosticDescriptor UnusedAllowance = new(
        UnusedAllowanceId,
        "Unused or changed cancellation allowance",
        "Unused or changed cancellation allowance: {0}: {1}.{2} ({3}); review the catch again and update or delete the row",
        "Antiphon.Hosting",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A row of KnownSafeCatches matches no catch in this compilation: the catch changed or is gone.",
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(UnownedExit, UnusedAllowance);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            // A test project links production files and may miss a partial declaration; production projects decide.
            if (start.Compilation.SyntaxTrees.Any(tree => RepositoryPath.UnderTests(tree.FilePath) is not null)) return;
            var used = new ConcurrentDictionary<CatchKey, bool>();
            start.RegisterSymbolAction(symbol => AnalyzeType(symbol, used), SymbolKind.NamedType);
            start.RegisterCompilationEndAction(end =>
            {
                var trees = end.Compilation.SyntaxTrees.GroupBy(tree => RepositoryPath.Relative(tree.FilePath), StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
                foreach (var allowance in KnownSafeCatches)
                {
                    if (used.ContainsKey(allowance.Key) || !trees.TryGetValue(allowance.Key.Path, out var tree)) continue;
                    end.ReportDiagnostic(Diagnostic.Create(UnusedAllowance, Location.Create(tree, new TextSpan(0, 0)),
                        allowance.Key.Path, allowance.Key.Type, allowance.Key.Method, allowance.Owner));
                }
            });
        });
    }

    internal static bool IsProductionSource(string path) =>
        ProductionRoots.Any(root => path.StartsWith(root, StringComparison.Ordinal))
        && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
        && !GeneratedSuffixes.Any(suffix => path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        && !path.Split('/').Any(part => part is "Migrations" or "bin" or "obj" || part.StartsWith("bin-", StringComparison.Ordinal));

    private static void AnalyzeType(SymbolAnalysisContext context, ConcurrentDictionary<CatchKey, bool> used)
    {
        var parts = ((INamedTypeSymbol)context.Symbol).DeclaringSyntaxReferences
            .Select(reference => reference.GetSyntax(context.CancellationToken)).OfType<TypeDeclarationSyntax>()
            .Where(part => IsProductionSource(RepositoryPath.Relative(part.SyntaxTree.FilePath))).ToArray();
        // Hosted on any partial declaration counts for every part, as the guard's partial-type key did.
        var hosted = parts.Any(HasHostedBase);
        foreach (var type in parts)
        {
            var adapter = type.BaseList?.Types.Any(item => SimpleName(item.Type) == AdapterBase) == true;
            if (!hosted && !adapter)
                continue;

            var path = RepositoryPath.Relative(type.SyntaxTree.FilePath);
            var typeName = string.Join(".", type.AncestorsAndSelf().OfType<TypeDeclarationSyntax>()
                .Reverse().Select(declaration => declaration.Identifier.ValueText));
            foreach (var method in type.Members.OfType<MethodDeclarationSyntax>())
            {
                var adapterEntry = adapter && method.Identifier.ValueText == "ReceiveAsync";
                if (method.Body is null || (!hosted && !adapterEntry))
                    continue;

                var nodes = BodyNodes(method).ToArray();
                if (!nodes.Any(IsPumpLoop))
                    continue;

                var name = method.Identifier.ValueText;
                var hostedEntry = hosted && name == "ExecuteAsync" && method.Modifiers.Any(SyntaxKind.OverrideKeyword);
                foreach (var handler in nodes.OfType<CatchClauseSyntax>().Where(IsCancellationCatch))
                {
                    var exit = FindExit(method, handler, hostedEntry || adapterEntry);
                    if (exit is null)
                        continue;

                    var key = new CatchKey(path, typeName, name, Fingerprint(handler));
                    if (KnownSafeCatches.Any(allowance => allowance.Key.Equals(key)))
                    {
                        used[key] = true;
                        continue;
                    }

                    var line = handler.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    var properties = ImmutableDictionary.CreateRange(new[]
                    {
                        new KeyValuePair<string, string?>("path", path), new KeyValuePair<string, string?>("type", typeName),
                        new KeyValuePair<string, string?>("method", name), new KeyValuePair<string, string?>("exit", exit),
                        new KeyValuePair<string, string?>("fingerprint", key.Fingerprint),
                        new KeyValuePair<string, string?>("line", line.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    });
                    context.ReportDiagnostic(Diagnostic.Create(UnownedExit, handler.CatchKeyword.GetLocation(), properties,
                        path + ":" + line, typeName, name, exit, key.Fingerprint));
                }
            }
        }
    }

    private static bool HasHostedBase(TypeDeclarationSyntax type) =>
        type.BaseList?.Types.Any(item => HostedBases.Contains(SimpleName(item.Type))) == true;

    private static string? FindExit(MethodDeclarationSyntax method, CatchClauseSyntax handler, bool isEntryPoint)
    {
        var guarded = (TryStatementSyntax)handler.Parent!;
        var enclosingLoop = guarded.Ancestors().TakeWhile(node => node != method).LastOrDefault(IsPumpLoop);
        // A catch outside the only pump loop also ends it if the handler falls through.
        var loop = enclosingLoop ?? BodyNodes(guarded.Block).FirstOrDefault(IsPumpLoop);
        if (loop is null)
            return null;

        var owner = OwningToken(method, loop);
        var entryToken = isEntryPoint ? EntryToken(method) : null;
        bool IsOwner(ExpressionSyntax receiver) => TokenOrigin(receiver, method) is { } origin
            && (origin == owner || origin == entryToken);

        if (handler.Filter is { } filter && WhenOwnerIsLive(filter.FilterExpression, IsOwner) == false)
            return null;
        if (WaitsOnlyOnOwner(guarded.Block, IsOwner))
            return null;

        var loopCondition = enclosingLoop is WhileStatementSyntax or DoStatementSyntax ? LoopCondition(enclosingLoop) : null;
        var (flag, stoppingValue) = (loopCondition is null ? null : Unwrap(loopCondition)) switch
        {
            IdentifierNameSyntax identifier => (identifier.Identifier.ValueText, SyntaxKind.FalseLiteralExpression),
            PrefixUnaryExpressionSyntax negation when negation.IsKind(SyntaxKind.LogicalNotExpression)
                && Unwrap(negation.Operand) is IdentifierNameSyntax identifier =>
                (identifier.Identifier.ValueText, SyntaxKind.TrueLiteralExpression),
            _ => (null, SyntaxKind.None),
        };

        // Start on the exceptional path. Each break or continue skips siblings until its target.
        // Track the flag on each path so a later assignment can restore it before the back edge.
        string? exit = null;
        var paths = Visit(handler.Block, new CatchPath()).Distinct().ToArray();
        if (enclosingLoop is null)
            return exit ?? (paths.Any(path => path.Target is null) ? "fallthrough past pump loop" : null);

        for (SyntaxNode current = handler; exit is null && paths.Length > 0 && current.Parent is { } parent; current = parent)
        {
            if (parent == enclosingLoop)
            {
                if (paths.Any(path => path.Target == enclosingLoop && !path.IsContinue))
                    return "break";
                if (paths.Any(path => path.StopsAtCondition && (path.Target is null || path.Target == enclosingLoop)))
                    return "loop condition false";
                break;
            }

            var siblings = parent switch
            {
                BlockSyntax block => block.Statements,
                SwitchSectionSyntax section => section.Statements,
                _ => default,
            };
            var index = current is StatementSyntax statement ? siblings.IndexOf(statement) : -1;
            if (index >= 0)
                paths = VisitStatements(siblings.Skip(index + 1), paths);
            if (parent is TryStatementSyntax { Finally: { } cleanup } && current != cleanup)
                paths = VisitFinally(cleanup.Block, paths).Distinct().ToArray();
            if (parent is SwitchStatementSyntax || IsLoop(parent))
                paths = CompleteTarget(parent, paths).Distinct().ToArray();
        }
        return exit;

        IEnumerable<CatchPath> Visit(StatementSyntax statement, CatchPath path)
        {
            switch (statement)
            {
                case BlockSyntax block:
                    return VisitStatements(block.Statements, [path]);
                case IfStatementSyntax branch:
                    var condition = WhenOwnerIsLive(branch.Condition, IsOwner);
                    IEnumerable<CatchPath> thenPaths = condition == false ? [] : Visit(branch.Statement, path);
                    IEnumerable<CatchPath> elsePaths = condition == true ? []
                        : branch.Else is null ? [path] : Visit(branch.Else.Statement, path);
                    return thenPaths.Concat(elsePaths);
                case LocalFunctionStatementSyntax:
                    return [path];
                case ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax assignment }
                    when assignment.Left is IdentifierNameSyntax changed && changed.Identifier.ValueText == flag:
                    return [path with
                    {
                        StopsAtCondition = assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                            && Unwrap(assignment.Right).IsKind(stoppingValue),
                    }];
                case ReturnStatementSyntax:
                    exit ??= "return";
                    return [];
                case YieldStatementSyntax yield when yield.IsKind(SyntaxKind.YieldBreakStatement):
                    exit ??= "yield break";
                    return [];
                case ThrowStatementSyntax thrown:
                    if (!IsCaughtWithinLoop(thrown, enclosingLoop, IsOwner))
                        exit ??= "throw";
                    return [];
                case BreakStatementSyntax or ContinueStatementSyntax:
                    var isContinue = statement is ContinueStatementSyntax;
                    var target = statement.Ancestors().FirstOrDefault(node => IsLoop(node)
                        || (!isContinue && node is SwitchStatementSyntax));
                    return target is null ? [] : [path with { Target = target, IsContinue = isContinue }];
                case SwitchStatementSyntax selection:
                    var sections = selection.Sections.SelectMany(section => VisitStatements(section.Statements, [path]));
                    if (!selection.Sections.SelectMany(section => section.Labels).Any(label => label is DefaultSwitchLabelSyntax))
                        sections = sections.Append(path);
                    return CompleteTarget(selection, sections);
                case TryStatementSyntax attempt:
                    var tryPaths = Visit(attempt.Block, path);
                    foreach (var nestedCatch in attempt.Catches)
                        if (nestedCatch.Filter is null
                            || WhenOwnerIsLive(nestedCatch.Filter.FilterExpression, IsOwner) != false)
                            tryPaths = tryPaths.Concat(Visit(nestedCatch.Block, path));
                    return attempt.Finally is null ? tryPaths : VisitFinally(attempt.Finally.Block, tryPaths);
                case var nestedLoop when IsLoop(nestedLoop):
                    // A nested loop may complete before the pump reaches its own back edge.
                    var iteration = VisitStatements(nestedLoop.ChildNodes().OfType<StatementSyntax>(), [path]);
                    return CompleteTarget(nestedLoop, iteration.Append(path));
                default:
                    return VisitStatements(statement.ChildNodes().OfType<StatementSyntax>(), [path]);
            }
        }

        CatchPath[] VisitStatements(IEnumerable<StatementSyntax> statements, IEnumerable<CatchPath> incoming)
        {
            var remaining = incoming.Distinct().ToArray();
            foreach (var statement in statements)
            {
                if (remaining.Length == 0 || exit is not null)
                    break;
                remaining = remaining.SelectMany(path => path.Target is null ? Visit(statement, path) : [path])
                    .Distinct().ToArray();
            }
            return remaining;
        }

        IEnumerable<CatchPath> VisitFinally(BlockSyntax cleanup, IEnumerable<CatchPath> incoming) =>
            incoming.SelectMany(path => Visit(cleanup, new CatchPath(path.StopsAtCondition))
                .Select(result => path with { StopsAtCondition = result.StopsAtCondition }));

        static IEnumerable<CatchPath> CompleteTarget(SyntaxNode target, IEnumerable<CatchPath> incoming) =>
            incoming.Select(path => path.Target == target ? new CatchPath(path.StopsAtCondition) : path);
    }

    private static bool IsCaughtWithinLoop(ThrowStatementSyntax thrown, SyntaxNode? loop,
        Func<ExpressionSyntax, bool> isOwner)
    {
        if (loop is null)
            return false;

        var thrownType = thrown.Expression switch
        {
            null => SimpleName(thrown.Ancestors().OfType<CatchClauseSyntax>().FirstOrDefault()?.Declaration?.Type),
            ObjectCreationExpressionSyntax creation => SimpleName(creation.Type),
            _ => null,
        };
        return thrown.Ancestors().TakeWhile(node => node != loop).OfType<TryStatementSyntax>()
            .Where(attempt => attempt.Block.Span.Contains(thrown.Span))
            .SelectMany(attempt => attempt.Catches)
            .Any(catchClause => (catchClause.Filter is null
                    || WhenOwnerIsLive(catchClause.Filter.FilterExpression, isOwner) == true)
                && SimpleName(catchClause.Declaration?.Type) switch
                {
                    null or "Exception" => true,
                    "OperationCanceledException" => thrownType is "OperationCanceledException" or "TaskCanceledException",
                    "TaskCanceledException" => thrownType == "TaskCanceledException",
                    _ => false,
                });
    }

    private static string? OwningToken(MethodDeclarationSyntax method, SyntaxNode loop)
    {
        // A call that constructs the enumerable or wait receiver can have a separate deadline.
        if (loop is CommonForEachStatementSyntax enumeration)
            return DirectInvocation(enumeration.Expression) is { } call ? DirectToken([call]) : null;

        var nodes = LoopCondition(loop)?.DescendantNodesAndSelf(node =>
            node is not (InvocationExpressionSyntax or AnonymousFunctionExpressionSyntax)).ToArray() ?? [];
        var checks = nodes.OfType<MemberAccessExpressionSyntax>()
            .Where(member => member.Name.Identifier.ValueText == "IsCancellationRequested")
            .Select(member => TokenOrigin(member.Expression, method)).Distinct().ToArray();
        if (checks.Length > 0)
            return checks is [var checkedToken] ? checkedToken : null;

        return DirectToken(nodes.OfType<InvocationExpressionSyntax>().Select(DirectInvocation).OfType<InvocationExpressionSyntax>()
            .Where(wait => wait.Expression is MemberAccessExpressionSyntax member
                && member.Name.Identifier.ValueText is "WaitForNextTickAsync" or "WaitToReadAsync"));

        string? DirectToken(IEnumerable<InvocationExpressionSyntax> calls) => calls
            .SelectMany(call => call.ArgumentList.Arguments)
            .Select(argument => TokenOrigin(argument.Expression, method)).OfType<string>().Distinct().ToArray()
            is [var token] ? token : null;
    }

    private static ExpressionSyntax? LoopCondition(SyntaxNode? loop) => loop switch
    {
        WhileStatementSyntax statement => statement.Condition,
        DoStatementSyntax statement => statement.Condition,
        ForStatementSyntax statement => statement.Condition,
        _ => null,
    };

    private static InvocationExpressionSyntax? DirectInvocation(ExpressionSyntax expression) => Unwrap(expression) switch
    {
        InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax member }
            when member.Name.Identifier.ValueText == "ConfigureAwait" => DirectInvocation(member.Expression),
        InvocationExpressionSyntax call => call,
        _ => null,
    };

    private static string? EntryToken(MethodDeclarationSyntax method)
    {
        var parameters = method.ParameterList.Parameters.Where(parameter => SimpleName(parameter.Type) == "CancellationToken").ToArray();
        return parameters is [var parameter] ? parameter.Identifier.ValueText : null;
    }

    private static string? TokenOrigin(ExpressionSyntax expression, MethodDeclarationSyntax method)
    {
        expression = Unwrap(expression);
        if (expression is MemberAccessExpressionSyntax member && member.Name.Identifier.ValueText == "ApplicationStopping")
            return string.Concat(member.DescendantTokens().Select(token => token.ValueText));
        if (expression is not IdentifierNameSyntax identifier)
            return null;

        var name = identifier.Identifier.ValueText;
        if (method.DescendantNodes().Any(node => node switch
            {
                AssignmentExpressionSyntax assignment => assignment.Left.DescendantNodesAndSelf()
                    .OfType<IdentifierNameSyntax>().Any(left => left.Identifier.ValueText == name),
                ArgumentSyntax argument when !argument.RefKindKeyword.IsKind(SyntaxKind.None) =>
                    argument.Expression is IdentifierNameSyntax target && target.Identifier.ValueText == name,
                _ => false,
            }))
            return null;

        if (method.ParameterList.Parameters.FirstOrDefault(parameter => parameter.Identifier.ValueText == name) is { } parameter)
            return SimpleName(parameter.Type) == "CancellationToken" ? name : null;

        // Follow a simple local copy in scope. A linked source's Token is a member access, not a copy.
        var local = identifier.Ancestors().OfType<BlockSyntax>()
            .SelectMany(block => block.Statements.OfType<LocalDeclarationStatementSyntax>())
            .Where(statement => statement.Span.End <= identifier.SpanStart)
            .SelectMany(statement => statement.Declaration.Variables)
            .FirstOrDefault(variable => variable.Identifier.ValueText == name);
        return local?.Initializer?.Value is { } initializer ? TokenOrigin(initializer, method) : null;
    }

    private static bool? WhenOwnerIsLive(ExpressionSyntax expression, Func<ExpressionSyntax, bool> isOwner)
    {
        switch (Unwrap(expression))
        {
            case MemberAccessExpressionSyntax member when member.Name.Identifier.ValueText == "IsCancellationRequested"
                && isOwner(member.Expression):
                return false;
            case PrefixUnaryExpressionSyntax negation when negation.IsKind(SyntaxKind.LogicalNotExpression):
                return !WhenOwnerIsLive(negation.Operand, isOwner);
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.LogicalAndExpression):
                return WhenOwnerIsLive(binary.Left, isOwner) & WhenOwnerIsLive(binary.Right, isOwner);
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.LogicalOrExpression):
                return WhenOwnerIsLive(binary.Left, isOwner) | WhenOwnerIsLive(binary.Right, isOwner);
            case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.TrueLiteralExpression):
                return true;
            case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.FalseLiteralExpression):
                return false;
            default:
                return null;
        }
    }

    private static bool WaitsOnlyOnOwner(BlockSyntax guarded, Func<ExpressionSyntax, bool> isOwner)
    {
        if (guarded.Statements is not [ExpressionStatementSyntax { Expression: AwaitExpressionSyntax
            { Expression: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax call } invocation } }])
            return false;
        if (call.Name.Identifier.ValueText != "Delay"
            || call.Expression.ToString() is not ("Task" or "System.Threading.Tasks.Task" or "global::System.Threading.Tasks.Task"))
            return false;

        var arguments = invocation.ArgumentList.Arguments;
        return arguments.Count is 2 or 3
            && arguments.Count(argument => isOwner(argument.Expression)) == 1
            && arguments.All(argument => isOwner(argument.Expression) || IsDelayInput(argument.Expression))
            && isOwner((arguments.FirstOrDefault(argument => argument.NameColon?.Name.Identifier.ValueText == "cancellationToken")
                ?? arguments[arguments.Count - 1]).Expression);
    }

    private static bool IsDelayInput(ExpressionSyntax expression) => Unwrap(expression) switch
    {
        IdentifierNameSyntax or LiteralExpressionSyntax => true,
        InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax call } invocation
            when call.Expression.ToString() == "TimeSpan"
            && call.Name.Identifier.ValueText is "FromMilliseconds" or "FromSeconds" or "FromMinutes"
                or "FromHours" or "FromDays" or "FromTicks" =>
            invocation.ArgumentList.Arguments.All(argument => IsDelayInput(argument.Expression)),
        _ => false,
    };

    private static ExpressionSyntax Unwrap(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
            expression = parenthesized.Expression;
        return expression;
    }

    private static IEnumerable<SyntaxNode> BodyNodes(SyntaxNode root) =>
        root.DescendantNodes(node => node is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax));

    private static bool IsLoop(SyntaxNode node) =>
        node is WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax or CommonForEachStatementSyntax;

    // A counted pass or a synchronous collection walk is work within a tick. An async stream
    // or a blocking consuming enumerable can itself be the pump.
    private static bool IsPumpLoop(SyntaxNode node) => node switch
    {
        WhileStatementSyntax or DoStatementSyntax => true,
        ForStatementSyntax loop => !IsCountedBatch(loop),
        CommonForEachStatementSyntax loop => loop.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword)
            || loop.Expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax member }
                && member.Name.Identifier.ValueText == "GetConsumingEnumerable",
        _ => false,
    };

    private static bool IsCountedBatch(ForStatementSyntax loop)
    {
        if (loop.Declaration?.Variables is not [var counter]
            || loop.Condition is not BinaryExpressionSyntax { Left: IdentifierNameSyntax index } bound
            || index.Identifier.ValueText != counter.Identifier.ValueText
            || Unwrap(bound.Right) is not (IdentifierNameSyntax or MemberAccessExpressionSyntax or LiteralExpressionSyntax)
            || loop.Incrementors is not [var step])
            return false;

        var updated = step switch
        {
            PrefixUnaryExpressionSyntax prefix => prefix.Operand,
            PostfixUnaryExpressionSyntax postfix => postfix.Operand,
            _ => null,
        };
        return updated is IdentifierNameSyntax identifier
            && identifier.Identifier.ValueText == counter.Identifier.ValueText
            && step.Kind() switch
            {
                SyntaxKind.PreIncrementExpression or SyntaxKind.PostIncrementExpression =>
                    bound.Kind() is SyntaxKind.LessThanExpression or SyntaxKind.LessThanOrEqualExpression,
                SyntaxKind.PreDecrementExpression or SyntaxKind.PostDecrementExpression =>
                    bound.Kind() is SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanOrEqualExpression,
                _ => false,
            };
    }

    private static bool IsCancellationCatch(CatchClauseSyntax handler) =>
        SimpleName(handler.Declaration?.Type) is "OperationCanceledException" or "TaskCanceledException";

    private static string? SimpleName(TypeSyntax? type) => type switch
    {
        SimpleNameSyntax simple => simple.Identifier.ValueText,
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
        _ => null,
    };

    private static string Fingerprint(CatchClauseSyntax handler)
    {
        var guarded = ((TryStatementSyntax)handler.Parent!).Block;
        var normalized = TokenText(guarded) + "\n" + TokenText(handler);
        using var sha = SHA256.Create();
        return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(normalized)).Select(b => b.ToString("X2")));

        static string TokenText(SyntaxNode node) => string.Join(" ", node.DescendantTokens().Select(token => token.Text));
    }
}
