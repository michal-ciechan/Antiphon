using LibGit2Sharp;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class HostedPumpCancellationGuardTests
{
    [Test]
    public void Rejects_historical_telegram_receive_exit()
    {
        // ReceiveAsync excerpt from 31ce1ddb7f121e6d4f3546919f0c4567b549e9e5, the parent of the Telegram fix.
        const string source = """
            public sealed class TelegramChannelAdapter : IChannelAdapter
            {
                public async IAsyncEnumerable<ChannelMessage> ReceiveAsync([EnumeratorCancellation] CancellationToken cancellationToken)
                {
                    // getUpdates returns 409 if a webhook is set — clear it first (idempotent).
                    await TryDeleteWebhookAsync(cancellationToken);

                    long offset = 0;
                    while (!cancellationToken.IsCancellationRequested)
                    {
                        PollOutcome outcome;
                        try
                        {
                            outcome = await FetchBatchAsync(offset, cancellationToken);
                        }
                        catch (OperationCanceledException)
                        {
                            yield break;
                        }
                        catch (Exception ex)
                        {
                            // Network/transport failure — back off so we don't hammer Telegram or spin the CPU.
                            _logger.LogWarning(ex, "[telegram] getUpdates failed; backing off {Backoff}s", ErrorBackoff.TotalSeconds);
                            if (!await DelayQuietAsync(ErrorBackoff, cancellationToken))
                                yield break;
                            continue;
                        }

                        offset = outcome.NextOffset;
                        foreach (var message in outcome.Messages)
                            yield return message;

                        // ok:false (409/401/429/...) returns a backoff so the loop paces itself instead of tight-looping.
                        if (outcome.Backoff is { } delay && delay > TimeSpan.Zero && !await DelayQuietAsync(delay, cancellationToken))
                            yield break;
                    }
                }
            }
            """;
        const string path = "src/Antiphon.Messaging.Telegram/TelegramChannelAdapter.cs";
        var findings = Scan(source, path).Findings;
        findings.Count.ShouldBe(1, "the historic live-token timeout must be reported at the Telegram receive catch");
        var finding = findings.Single();
        (finding.Key.Path, finding.Line, finding.Key.Type, finding.Key.Method, finding.Exit)
            .ShouldBe((path, 16, "TelegramChannelAdapter", "ReceiveAsync", "yield break"));
    }

    private static readonly string[] HostedBases = ["BackgroundService", "IHostedService", "IHostedLifecycleService"];

    private sealed record EntryPoint(string Path, string Type, string Method);
    private sealed record CatchKey(string Path, string Type, string Method, string ProtectedRegion, string Handler);
    private sealed record Finding(CatchKey Key, int Line, string Exit)
    {
        public override string ToString() => $"{Key.Path}:{Line}: {Key.Type}.{Key.Method}: {Exit} with owning token live";
    }

    private sealed record ScanResult(List<EntryPoint> Entries, List<Finding> Findings);

    private static ScanResult Scan(string source, string path)
    {
        var result = new ScanResult([], []);
        if (!HostedBases.Any(name => source.Contains(name, StringComparison.Ordinal)))
            return result;

        var root = CSharpSyntaxTree.ParseText(source, path: path).GetRoot();
        foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            if (type.BaseList?.Types.Any(item => HostedBases.Contains(SimpleName(item.Type))) != true)
                continue;

            foreach (var method in type.Members.OfType<MethodDeclarationSyntax>().Where(method => method.Body is not null))
            {
                var nodes = BodyNodes(method).ToArray();
                if (!nodes.Any(IsLoop))
                    continue;

                var entry = new EntryPoint(path, type.Identifier.ValueText, method.Identifier.ValueText);
                result.Entries.Add(entry);
                foreach (var handler in nodes.OfType<CatchClauseSyntax>().Where(IsCancellationCatch))
                {
                    var exit = FindExit(method, handler);
                    if (exit is null)
                        continue;

                    var key = new CatchKey(entry.Path, entry.Type, entry.Method,
                        TokenText(((TryStatementSyntax)handler.Parent!).Block), TokenText(handler));
                    var line = handler.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    result.Findings.Add(new Finding(key, line, exit));
                }
            }
        }

        return result;
    }

    private static string? FindExit(MethodDeclarationSyntax method, CatchClauseSyntax handler)
    {
        var guarded = (TryStatementSyntax)handler.Parent!;
        var enclosingLoop = guarded.Ancestors().TakeWhile(node => node != method).LastOrDefault(IsLoop);
        // A catch outside the only pump loop also ends it if the handler falls through.
        if (enclosingLoop is null && !BodyNodes(guarded.Block).Any(IsLoop))
            return null;

        var owner = OwningToken(method, enclosingLoop, guarded.Block);
        bool IsOwner(ExpressionSyntax receiver) => owner is not null
            && TokenOrigin(receiver, method) == owner;

        if (handler.Filter is { } filter && WhenOwnerIsLive(filter.FilterExpression, IsOwner) == false)
            return null;
        if (WaitsOnlyOnOwner(guarded.Block, IsOwner))
            return null;

        // Visit both arms of unknown conditions, and only the reachable arm of an owning-token check.
        // A false result means no path through the statement reaches the next statement in this block.
        string? exit = null;
        var fallsThrough = Visit(handler.Block);
        return exit ?? (enclosingLoop is null && fallsThrough ? "fallthrough past pump loop" : null);

        bool Visit(StatementSyntax statement)
        {
            switch (statement)
            {
                case BlockSyntax block:
                    return VisitStatements(block.Statements);
                case IfStatementSyntax branch:
                    var condition = WhenOwnerIsLive(branch.Condition, IsOwner);
                    var thenFallsThrough = condition != false && Visit(branch.Statement);
                    var elseFallsThrough = condition != true && (branch.Else is null || Visit(branch.Else.Statement));
                    return thenFallsThrough || elseFallsThrough;
                case LocalFunctionStatementSyntax:
                    return true;
                case ReturnStatementSyntax:
                    exit ??= "return";
                    return false;
                case YieldStatementSyntax yield when yield.IsKind(SyntaxKind.YieldBreakStatement):
                    exit ??= "yield break";
                    return false;
                case ThrowStatementSyntax thrown:
                    if (!IsCaughtWithinLoop(thrown, handler, enclosingLoop, IsOwner))
                        exit ??= "throw";
                    return false;
                case BreakStatementSyntax:
                    if (statement.Ancestors().FirstOrDefault(node => IsLoop(node) || node is SwitchStatementSyntax)
                        == enclosingLoop && enclosingLoop is not null)
                        exit ??= "break";
                    return false;
                case ContinueStatementSyntax:
                    return false;
                case SwitchStatementSyntax selection:
                    foreach (var section in selection.Sections)
                        VisitStatements(section.Statements);
                    return true;
                default:
                    foreach (var child in statement.ChildNodes().OfType<StatementSyntax>())
                        Visit(child);
                    return true;
            }
        }

        bool VisitStatements(IEnumerable<StatementSyntax> statements)
        {
            foreach (var statement in statements)
                if (!Visit(statement))
                    return false;
            return true;
        }
    }

    private static bool IsCaughtWithinLoop(ThrowStatementSyntax thrown, CatchClauseSyntax source,
        SyntaxNode? loop, Func<ExpressionSyntax, bool> isOwner)
    {
        if (loop is null)
            return false;

        var thrownType = thrown.Expression switch
        {
            null => SimpleName(source.Declaration?.Type),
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

    private static string? OwningToken(MethodDeclarationSyntax method, SyntaxNode? enclosingLoop, BlockSyntax guarded)
    {
        var parameters = method.ParameterList.Parameters
            .Where(parameter => SimpleName(parameter.Type) == "CancellationToken")
            .Select(parameter => parameter.Identifier.ValueText)
            .ToArray();
        if (parameters.Length <= 1)
            return parameters.SingleOrDefault();

        var loop = enclosingLoop ?? BodyNodes(guarded).FirstOrDefault(IsLoop);
        var condition = loop switch
        {
            WhileStatementSyntax statement => statement.Condition,
            DoStatementSyntax statement => statement.Condition,
            ForStatementSyntax statement => statement.Condition,
            _ => null,
        };
        var loopTokens = condition?.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>()
            .Where(member => member.Name.Identifier.ValueText == "IsCancellationRequested")
            .Select(member => TokenOrigin(member.Expression, method))
            .Where(token => parameters.Contains(token))
            .Distinct().ToArray();
        return loopTokens is { Length: 1 } ? loopTokens[0] : null;
    }

    private static string? TokenOrigin(ExpressionSyntax expression, MethodDeclarationSyntax method)
    {
        expression = Unwrap(expression);
        if (expression is not IdentifierNameSyntax identifier)
            return null;

        var name = identifier.Identifier.ValueText;
        if (method.ParameterList.Parameters.Any(parameter => parameter.Identifier.ValueText == name))
            return name;

        // Follow a simple local copy in scope. A linked source's Token is a member access, not a copy.
        var local = identifier.Ancestors().OfType<BlockSyntax>()
            .SelectMany(block => block.Statements.OfType<LocalDeclarationStatementSyntax>())
            .SelectMany(statement => statement.Declaration.Variables)
            .FirstOrDefault(variable => variable.SpanStart < identifier.SpanStart
                && variable.Identifier.ValueText == name);
        if (local?.Initializer?.Value is not { } initializer
            || BodyNodes(method).Any(node => node switch
            {
                AssignmentExpressionSyntax assignment => assignment.Left.DescendantNodesAndSelf()
                    .OfType<IdentifierNameSyntax>().Any(left => left.Identifier.ValueText == name),
                ArgumentSyntax argument when !argument.RefKindKeyword.IsKind(SyntaxKind.None) =>
                    argument.Expression is IdentifierNameSyntax target && target.Identifier.ValueText == name,
                _ => false,
            }))
            return null;

        return TokenOrigin(initializer, method);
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
                ?? arguments[^1]).Expression);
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

    private static bool IsCancellationCatch(CatchClauseSyntax handler) =>
        SimpleName(handler.Declaration?.Type) is "OperationCanceledException" or "TaskCanceledException";

    private static string? SimpleName(TypeSyntax? type) => type switch
    {
        SimpleNameSyntax simple => simple.Identifier.ValueText,
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
        _ => null,
    };

    private static string TokenText(SyntaxNode node) =>
        string.Join(" ", node.DescendantTokens().Select(token => token.Text));
}
