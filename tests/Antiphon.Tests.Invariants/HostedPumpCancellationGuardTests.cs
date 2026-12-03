using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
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

    [Test]
    public void Accepts_owned_cancellation_and_recovery()
    {
        const string source = """
            class Worker : Microsoft.Extensions.Hosting.BackgroundService
            {
                async Task Guarded(CancellationToken owner)
                {
                    var stop = owner;
                    while (!stop.IsCancellationRequested)
                    {
                        try { await ReadAsync(owner); }
                        catch (global::System.OperationCanceledException) when (stop.IsCancellationRequested && Enabled())
                        {
                            return;
                        }

                        try { await ReadAsync(owner); }
                        catch (OperationCanceledException)
                        {
                            if (!owner.IsCancellationRequested)
                                continue;
                            break;
                        }
                    }
                }

                async Task DelayOnly(CancellationToken owner)
                {
                    while (!owner.IsCancellationRequested)
                    {
                        await ReadAsync(owner);
                        try { await Task.Delay(TimeSpan.FromSeconds(1), owner); }
                        catch (OperationCanceledException) { return; }
                    }
                }

                async Task Recover(CancellationToken owner)
                {
                    while (!owner.IsCancellationRequested)
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(owner);
                        deadline.CancelAfter(TimeSpan.FromSeconds(1));
                        try { await ReadAsync(deadline.Token); }
                        catch (OperationCanceledException) when (owner.IsCancellationRequested) { throw; }
                        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                        {
                            Log();
                            continue;
                        }
                        catch (OperationCanceledException)
                        {
                            Action cleanup = () => { throw new Exception(); };
                            void IgnoreLocalReturn() { return; }
                            switch (GetKind()) { default: break; }
                            Log();
                        }

                        using var childSource = CancellationTokenSource.CreateLinkedTokenSource(owner);
                        var child = WatchAsync(childSource.Token);
                        childSource.Cancel();
                        try { await child; }
                        catch (OperationCanceledException) { }
                    }
                }

                async Task ChildOnly(CancellationToken owner)
                {
                    while (!owner.IsCancellationRequested)
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(owner);
                        try { await ReadAsync(deadline.Token); }
                        catch (OperationCanceledException)
                            when (owner.IsCancellationRequested || deadline.IsCancellationRequested)
                        {
                            return;
                        }
                    }
                }

                async Task MixedWork(CancellationToken owner)
                {
                    for (;;)
                    {
                        try
                        {
                            await ReadAsync(owner);
                            await Task.Delay(100, owner);
                        }
                        catch (OperationCanceledException) { break; }
                    }
                }

                async Task Rethrow(CancellationToken owner)
                {
                    await foreach (var value in ReadAllAsync(owner))
                    {
                        try { await ProcessAsync(value, owner); }
                        catch (System.Threading.Tasks.TaskCanceledException) { throw; }
                    }
                }

                async Task Fallthrough(CancellationToken owner)
                {
                    try
                    {
                        while (!owner.IsCancellationRequested)
                            await ReadAsync(owner);
                    }
                    catch (OperationCanceledException) { Log(); }
                }

                async Task FiniteBatch(CancellationToken owner, IReadOnlyList<int> batch)
                {
                    for (var index = 0; index < batch.Count; index++)
                    {
                        try { await ProcessAsync(batch[index], owner); }
                        catch (OperationCanceledException) { break; }
                    }

                    try
                    {
                        foreach (var value in batch)
                            await ProcessAsync(value, owner);
                    }
                    catch (OperationCanceledException) { throw; }
                }
            }
            """;
        var result = Scan(source, "worker.cs");
        result.Findings.Select(finding => (finding.Key.Method, finding.Exit)).ShouldBe(
        [
            ("ChildOnly", "return"),
            ("MixedWork", "break"),
            ("Rethrow", "throw"),
            ("Fallthrough", "fallthrough past pump loop"),
        ]);
    }

    [Test]
    public void Finds_hosted_pump_in_another_partial_file()
    {
        const string host = """
            namespace Example.Services;
            partial class Worker : BackgroundService { }
            """;
        const string pump = """
            namespace Example.Services
            {
                partial class Worker
                {
                    async Task PumpAsync(CancellationToken owner)
                    {
                        while (!owner.IsCancellationRequested)
                        {
                            try { await ReadAsync(owner); }
                            catch (OperationCanceledException) { return; }
                        }
                    }
                }
            }

            namespace Other.Services
            {
                partial class Worker
                {
                    async Task UnhostedAsync(CancellationToken owner)
                    {
                        while (!owner.IsCancellationRequested)
                        {
                            try { await ReadAsync(owner); }
                            catch (OperationCanceledException) { return; }
                        }
                    }
                }
            }
            """;
        var result = Scan([(host, "worker.cs"), (pump, "worker.pump.cs")]);
        result.Entries.ShouldBe([new EntryPoint("worker.pump.cs", "Worker", "PumpAsync")]);
        result.Findings.Select(finding => (finding.Key.Path, finding.Key.Method, finding.Exit))
            .ShouldBe([("worker.pump.cs", "PumpAsync", "return")]);
    }

    [Test]
    public void Rejects_terminal_helper_deadline_filter()
    {
        const string source = """
            class Worker : BackgroundService
            {
                async Task PumpAsync(CancellationToken deadline)
                {
                    while (!_lifetime.ApplicationStopping.IsCancellationRequested)
                    {
                        try { await ReadAsync(deadline); }
                        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { return; }

                        try { await ReadAsync(deadline); }
                        catch (OperationCanceledException) when (_lifetime.ApplicationStopping.IsCancellationRequested) { return; }
                    }
                }

                async Task UnresolvedAsync(CancellationToken deadline)
                {
                    for (;;)
                    {
                        try { await ReadAsync(deadline); }
                        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { return; }
                    }
                }

                protected override async Task ExecuteAsync(CancellationToken stoppingToken)
                {
                    for (;;)
                    {
                        try { await ReadAsync(stoppingToken); }
                        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                    }
                }
            }
            """;
        Scan(source, "worker.cs").Findings.Select(finding => (finding.Key.Method, finding.Line, finding.Exit))
            .ShouldBe([("PumpAsync", 8, "return"), ("UnresolvedAsync", 20, "return")]);
    }

    [Test]
    public void Rejects_catch_fallthrough_to_pump_exit()
    {
        const string source = """
            class Worker : BackgroundService
            {
                async Task InnerCatch(CancellationToken owner)
                {
                    while (!owner.IsCancellationRequested)
                    {
                        if (Enabled())
                        {
                            try { await ReadAsync(owner); continue; }
                            catch (OperationCanceledException) { Log(); }
                        }
                        break;
                    }
                }

                async Task OuterCatch(CancellationToken owner)
                {
                    try
                    {
                        while (!owner.IsCancellationRequested)
                            await ReadAsync(owner);
                    }
                    catch (OperationCanceledException) { Log(); }
                }
            }
            """;
        Scan(source, "worker.cs").Findings.Select(finding => (finding.Key.Method, finding.Exit))
            .ShouldBe([("InnerCatch", "break"), ("OuterCatch", "fallthrough past pump loop")]);
    }

    [Test]
    public void Follows_switch_break_to_return_or_retry()
    {
        const string source = """
            class Worker : BackgroundService
            {
                async Task Exits(CancellationToken owner)
                {
                    while (!owner.IsCancellationRequested)
                    {
                        switch (Kind())
                        {
                            default:
                                try { await ReadAsync(owner); continue; }
                                catch (OperationCanceledException) { Log(); }
                                break;
                        }
                        return;
                    }
                }

                async Task Retries(CancellationToken owner)
                {
                    while (!owner.IsCancellationRequested)
                    {
                        switch (Kind())
                        {
                            default:
                                try { await ReadAsync(owner); continue; }
                                catch (OperationCanceledException) { Log(); }
                                break;
                        }
                        Log();
                    }
                }
            }
            """;
        Scan(source, "worker.cs").Findings.Select(finding => (finding.Key.Method, finding.Exit))
            .ShouldBe([("Exits", "return")]);
    }

    [Test]
    public void Rejects_back_edge_when_cancellation_clears_loop_flag()
    {
        const string source = """
            class Worker : BackgroundService
            {
                async Task FallsThrough(CancellationToken owner)
                {
                    var running = true;
                    while (running)
                    {
                        try { await ReadAsync(owner); continue; }
                        catch (OperationCanceledException) { running = false; }
                    }
                }

                async Task Continues(CancellationToken owner)
                {
                    var running = true;
                    while (running)
                    {
                        try { await ReadAsync(owner); }
                        catch (OperationCanceledException)
                        {
                            if (Enabled())
                            {
                                running = false;
                                continue;
                            }
                            Log();
                        }
                    }
                }

                async Task RestoresFlag(CancellationToken owner)
                {
                    var running = true;
                    while (running)
                    {
                        try { await ReadAsync(owner); }
                        catch (OperationCanceledException) { running = false; }
                        running = true;
                    }
                }
            }
            """;
        Scan(source, "worker.cs").Findings.Select(finding => (finding.Key.Method, finding.Exit))
            .ShouldBe([("FallsThrough", "loop condition false"), ("Continues", "loop condition false")]);
    }

    [Test]
    public void Rejects_setup_deadline_as_enumerator_owner()
    {
        const string source = """
            class Worker : BackgroundService
            {
                async Task SetupDeadline(CancellationToken deadline)
                {
                    try
                    {
                        await foreach (var value in (await OpenReaderAsync(deadline)).ReadAllAsync(_worker.Token))
                            await ProcessAsync(value);
                    }
                    catch (OperationCanceledException) when (deadline.IsCancellationRequested) { return; }
                }

                async Task EnumerationToken(CancellationToken deadline, CancellationToken owner)
                {
                    var stop = owner;
                    try
                    {
                        await foreach (var value in (await OpenReaderAsync(deadline)).ReadAllAsync(stop))
                            await ProcessAsync(value);
                    }
                    catch (OperationCanceledException) when (owner.IsCancellationRequested) { return; }
                }
            }
            """;
        Scan(source, "worker.cs").Findings.Select(finding => (finding.Key.Method, finding.Exit))
            .ShouldBe([("SetupDeadline", "return")]);
    }

    [Test]
    public void Accepts_hosted_shutdown_with_an_unresolved_loop_token()
    {
        const string source = """
            class Worker : BackgroundService
            {
                protected override async Task ExecuteAsync(CancellationToken stoppingToken)
                {
                    while (!_worker.Token.IsCancellationRequested)
                    {
                        try { await ReadAsync(_worker.Token); }
                        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                    }
                }
            }
            """;
        Scan(source, "worker.cs").Findings.ShouldBeEmpty();
    }

    [Test]
    public void Repository_has_no_unexplained_pump_exit()
    {
        var root = Repository.Discover(AppContext.BaseDirectory)
            ?? throw new DirectoryNotFoundException("Could not locate the Antiphon Git checkout from the test output.");
        using var repository = new Repository(root);
        var workingDirectory = repository.Info.WorkingDirectory;
        var index = Stopwatch.StartNew();
        var paths = repository.Index.Select(entry => entry.Path.Replace('\\', '/')).Where(IsProductionSource).ToArray();
        index.Stop();

        var read = new Stopwatch();
        var scan = Stopwatch.StartNew();
        var result = Scan(paths.Select(path =>
        {
            read.Start();
            var source = File.ReadAllText(Path.Combine(workingDirectory, path));
            read.Stop();
            return (source, path);
        }));
        scan.Stop();

        var problems = new List<string>();
        var remaining = KnownSafeCatches.ToDictionary(allowance => allowance.Key);
        foreach (var finding in result.Findings)
            if (!remaining.Remove(finding.Key))
                problems.Add(finding.ToString());

        Console.WriteLine($"Hosted pump inventory files={paths.Length} methods={result.Entries.Count} "
            + $"allowed={KnownSafeCatches.Length - remaining.Count} indexMs={index.Elapsed.TotalMilliseconds:F0} "
            + $"readMs={read.Elapsed.TotalMilliseconds:F0} scanMs={(scan.Elapsed - read.Elapsed).TotalMilliseconds:F0}");

        result.Entries.ShouldContain(new EntryPoint("src/Antiphon.Messaging.Telegram/TelegramChannelAdapter.cs",
            "TelegramChannelAdapter", "ReceiveAsync"));
        result.Entries.ShouldContain(new EntryPoint("src/Antiphon.Messaging.Gateway/GatewayIngressService.cs",
            "GatewayIngressService", "PumpAsync"));
        result.Entries.ShouldContain(new EntryPoint("server/Application/Services/ChannelBridgeService.WithheldIncident.cs",
            "ChannelBridgeService", "RunWithheldIncidentLoopAsync"));
        problems.AddRange(remaining.Values.Select(allowance => $"Unused or changed cancellation allowance: "
            + $"{allowance.Key.Path}: {allowance.Key.Type}.{allowance.Key.Method} ({allowance.Owner}). {allowance.Proof}"));
        problems.ShouldBeEmpty(string.Join(Environment.NewLine, problems));
    }

    private static bool IsProductionSource(string path) =>
        (path.StartsWith("server/", StringComparison.Ordinal) || path.StartsWith("src/", StringComparison.Ordinal)
            || path.StartsWith("Antiphon.AppHost/", StringComparison.Ordinal))
        && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
        && !GeneratedSuffixes.Any(suffix => path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        && !path.Split('/').Any(part => part is "Migrations" or "bin" or "obj"
            || part.StartsWith("bin-", StringComparison.Ordinal));

    private static readonly string[] GeneratedSuffixes = [".Designer.cs", ".generated.cs", ".g.cs", ".g.i.cs"];

    // Fingerprint of the protected block and the handler's syntax tokens. A changed catch must be reviewed again.
    private static readonly CatchAllowance[] KnownSafeCatches =
    [
        new(new("Antiphon.AppHost/Supervisor/DaemonProcessService.cs", "DaemonProcessService", "TailLogAsync",
            "7162EDE5F6FBB0634761E62DEACC7D6E69B33FB437253A5D4673C714FC73D80F"),
            "AppHost supervision", "Both the plain file reader and idle delay take the tailer's token; neither has a deadline."),
        new(new("server/Application/Review/ReviewPoller.cs", "ReviewPoller", "ExecuteAsync",
            "CA36083DD403A24623BEAA61C0AD8BED923A276BEC71BEA7908438DC9F12523B"),
            "Review polling", "WaitForNextPassAsync only recomputes the interval and uses Task.Delay with the worker token."),
        new(new("server/Application/Review/ReviewWorkflowExecutor.cs", "ReviewWorkflowExecutor", "ExecuteAsync",
            "589A14928EC02B87C7A3BA866DC9A762CAB182D1DCFFE744DB4C63CAEB404EB3"),
            "Review workflows", "ReviewExecutorSignal wraps SemaphoreSlim.WaitAsync, which returns false for its timeout."),
        new(new("server/Infrastructure/Supervision/AgentSupervisorHostedService.cs", "AgentSupervisorHostedService", "ExecuteAsync",
            "92F5C869611103FED6F4502055D3B98EEDAC93CD90277D031E9F0A88B1D0A236"),
            "Agent supervision", "The tick catches live-token failures around all work; the outer timer uses the worker token."),
        new(new("server/Infrastructure/Supervision/AlertDigestFlushHostedService.cs", "AlertDigestFlushHostedService", "ExecuteAsync",
            "623935A6D8380F4A1F9679FED54FE1E5E42DE32604CD52EE1E40F6B5C01A3655"),
            "Alert digests", "The tick catches live-token flush and retention failures; the outer timer uses the worker token."),
        new(new("server/Infrastructure/Supervision/AwayDigestHostedService.cs", "AwayDigestHostedService", "ExecuteAsync",
            "88C5817027629FD6DDA3A0A46822DB85B6DEABF47649EBF2E541D23A706F4721"),
            "Away digests", "SweepOneAsync handles live-token failures for each notifier; the outer timer uses the worker token."),
        new(new("server/Infrastructure/Supervision/SessionHealthHostedService.cs", "SessionHealthHostedService", "ExecuteAsync",
            "21019098A7945337876DF99327DF0262D42EF959AF22A42C47D9F020A41C64E1"),
            "Session health", "Each watch and queue flush handles live-token faults locally; the outer timer uses the worker token."),
        new(new("src/Antiphon.SessionRunner/AuditCleanupService.cs", "AuditCleanupService", "ExecuteAsync",
            "092B4F0803641A980E15D93D8D8861D87EB352800A05C808972631524D3C76AE"),
            "Runner audit cleanup", "RunPass performs synchronous audit and pty-host cleanup; the cancellation wait is the worker timer."),
    ];

    private const string AdapterBase = "IChannelAdapter";
    private static readonly string[] HostedBases = ["BackgroundService", "IHostedService", "IHostedLifecycleService"];

    private sealed record EntryPoint(string Path, string Type, string Method);
    private sealed record CatchKey(string Path, string Type, string Method, string Fingerprint);
    private sealed record CatchAllowance(CatchKey Key, string Owner, string Proof);
    private sealed record Finding(CatchKey Key, int Line, string Exit)
    {
        public override string ToString() =>
            $"{Key.Path}:{Line}: {Key.Type}.{Key.Method}: {Exit} with owning token live ({Key.Fingerprint})";
    }

    private sealed record ScanResult(List<EntryPoint> Entries, List<Finding> Findings);

    private static ScanResult Scan(string source, string path) => Scan([(source, path)]);

    // Only direct hosted inheritance and typed cancellation catches are in scope. Loops inside
    // local functions or lambdas, indirect inheritance and broader exception-pattern catches are skipped.
    private static ScanResult Scan(IEnumerable<(string Source, string Path)> files)
    {
        var result = new ScanResult([], []);
        var declarations = files
            .Where(file => file.Source.Contains("partial", StringComparison.Ordinal)
                || file.Source.Contains(AdapterBase, StringComparison.Ordinal)
                || HostedBases.Any(name => file.Source.Contains(name, StringComparison.Ordinal)))
            .SelectMany(file => CSharpSyntaxTree.ParseText(file.Source, new CSharpParseOptions(LanguageVersion.Preview),
                file.Path).GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>())
            .ToArray();
        var hostedPartials = declarations.Where(type => type.Modifiers.Any(SyntaxKind.PartialKeyword)
                && HasHostedBase(type)).Select(PartialTypeKey).ToHashSet(StringComparer.Ordinal);

        foreach (var type in declarations)
        {
            var hosted = HasHostedBase(type) || (type.Modifiers.Any(SyntaxKind.PartialKeyword)
                && hostedPartials.Contains(PartialTypeKey(type)));
            var adapter = type.BaseList?.Types.Any(item => SimpleName(item.Type) == AdapterBase) == true;
            if (!hosted && !adapter)
                continue;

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

                var entry = new EntryPoint(type.SyntaxTree.FilePath, typeName, method.Identifier.ValueText);
                var hostedEntry = hosted && entry.Method == "ExecuteAsync" && method.Modifiers.Any(SyntaxKind.OverrideKeyword);
                result.Entries.Add(entry);
                foreach (var handler in nodes.OfType<CatchClauseSyntax>().Where(IsCancellationCatch))
                {
                    var exit = FindExit(method, handler, hostedEntry || adapterEntry);
                    if (exit is null)
                        continue;

                    var key = new CatchKey(entry.Path, entry.Type, entry.Method, Fingerprint(handler));
                    var line = handler.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    result.Findings.Add(new Finding(key, line, exit));
                }
            }
        }

        return result;
    }

    private static bool HasHostedBase(TypeDeclarationSyntax type) =>
        type.BaseList?.Types.Any(item => HostedBases.Contains(SimpleName(item.Type))) == true;

    private static string PartialTypeKey(TypeDeclarationSyntax type)
    {
        var namespaceName = string.Join(".", type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()
            .Reverse().Select(declaration => string.Concat(declaration.Name.DescendantTokens().Select(token => token.ValueText))));
        var containers = type.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().Reverse().ToArray();
        var typeName = string.Join(".", containers
            .Select(declaration => $"{declaration.Identifier.ValueText}`{declaration.TypeParameterList?.Parameters.Count ?? 0}"));
        var file = containers.Any(declaration => declaration.Modifiers.Any(SyntaxKind.FileKeyword)) ? type.SyntaxTree.FilePath : "";
        return $"{file}:{namespaceName}:{typeName}";
    }

    private static string? FindExit(MethodDeclarationSyntax method, CatchClauseSyntax handler, bool isEntryPoint)
    {
        var guarded = (TryStatementSyntax)handler.Parent!;
        var enclosingLoop = guarded.Ancestors().TakeWhile(node => node != method).LastOrDefault(IsPumpLoop);
        // A catch outside the only pump loop also ends it if the handler falls through.
        if (enclosingLoop is null && !BodyNodes(guarded.Block).Any(IsPumpLoop))
            return null;

        var owner = OwningToken(method, enclosingLoop, guarded.Block, isEntryPoint);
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
        if (exit is not null || !fallsThrough)
            return exit;
        if (enclosingLoop is null)
            return "fallthrough past pump loop";

        // Only the catch that reaches the end of its handler can reach these successors.
        // A continue in the protected block cannot establish that the handler retries.
        for (SyntaxNode current = guarded; exit is null && current.Parent is { } parent && !IsLoop(parent); current = parent)
        {
            var siblings = parent switch
            {
                BlockSyntax block => block.Statements,
                SwitchSectionSyntax section => section.Statements,
                _ => default,
            };
            var index = current is StatementSyntax statement ? siblings.IndexOf(statement) : -1;
            if (index >= 0 && !VisitStatements(siblings.Skip(index + 1)))
                break;
            if (parent is TryStatementSyntax { Finally: { } cleanup } && current != cleanup && !Visit(cleanup.Block))
                break;
        }
        return exit;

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
                    if (!IsCaughtWithinLoop(thrown, enclosingLoop, IsOwner))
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
                case TryStatementSyntax attempt:
                    var tryFallsThrough = Visit(attempt.Block);
                    foreach (var nestedCatch in attempt.Catches)
                        if (nestedCatch.Filter is null
                            || WhenOwnerIsLive(nestedCatch.Filter.FilterExpression, IsOwner) != false)
                            tryFallsThrough |= Visit(nestedCatch.Block);
                    return (attempt.Finally is null || Visit(attempt.Finally.Block)) && tryFallsThrough;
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

    private static string? OwningToken(MethodDeclarationSyntax method, SyntaxNode? enclosingLoop, BlockSyntax guarded,
        bool isEntryPoint)
    {
        var loop = enclosingLoop ?? BodyNodes(guarded).FirstOrDefault(IsPumpLoop);
        var condition = loop switch
        {
            WhileStatementSyntax statement => statement.Condition,
            DoStatementSyntax statement => statement.Condition,
            ForStatementSyntax statement => statement.Condition,
            CommonForEachStatementSyntax statement => statement.Expression,
            _ => null,
        };
        var nodes = condition?.DescendantNodesAndSelf(node => node is not AnonymousFunctionExpressionSyntax).ToArray() ?? [];
        var checks = nodes.OfType<MemberAccessExpressionSyntax>()
            .Where(member => member.Name.Identifier.ValueText == "IsCancellationRequested")
            .Select(member => TokenOrigin(member.Expression, method)).Distinct().ToArray();
        if (checks.Length > 0)
            return checks is [var checkedToken] ? checkedToken : null;

        var waitTokens = nodes.OfType<InvocationExpressionSyntax>()
            .Where(call => loop is CommonForEachStatementSyntax || call.Expression is MemberAccessExpressionSyntax member
                && member.Name.Identifier.ValueText is "WaitForNextTickAsync" or "WaitToReadAsync")
            .SelectMany(call => call.ArgumentList.Arguments)
            .Select(argument => TokenOrigin(argument.Expression, method)).OfType<string>().Distinct().ToArray();
        if (waitTokens.Length > 0)
            return waitTokens is [var waitToken] ? waitToken : null;

        var parameters = method.ParameterList.Parameters.Where(parameter => SimpleName(parameter.Type) == "CancellationToken").ToArray();
        return isEntryPoint && parameters is [var parameter] ? parameter.Identifier.ValueText : null;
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
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));

        static string TokenText(SyntaxNode node) => string.Join(" ", node.DescendantTokens().Select(token => token.Text));
    }
}
