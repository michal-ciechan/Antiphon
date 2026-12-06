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
        // Interpolate the declaration so the line-based lane census skips the fixture type.
        const string declaration = "public sealed class TelegramChannelAdapter : IChannelAdapter";
        const string source = $$"""
            {{declaration}}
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
        new(new("server/Application/Review/ReviewTaskTranscriptService.cs", "ReviewTaskTranscriptService", "ExecuteAsync",
            "216901A6D8F14DB9F50102C270044373FB875198B0C169079B863F961470495E"),
            "Review transcripts", "The five-second budget ends the final active-task sweep after the periodic loop has already exited."),
        new(new("server/Application/Review/ReviewTraceOtlpExport.cs", "ReviewTraceOtlpExporter", "SendAsync",
            "D6C4804464ED48EC43C1A41CB84C85E74EFD113B37F3D0040F4C181FF180FCF2"),
            "Review trace export", "A timed-out POST retries within the send budget or logs a drop on exhaustion. The scan continues with later batches and the exporter keeps polling."),
        new(new("server/Application/Review/ReviewPoller.TriggerEvents.cs", "ReviewPoller", "RunPendingRefreshAsync",
            "0AD1569734A27B06B77BA5673A2D3059951E04305D5B144633BF51D4DE7118ED"),
            "Review polling", "Each worker waits for one coalesced refresh. The filter checks the disposal-owned refresh token. Live-token refresh failures are logged for reconciliation."),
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
    private readonly record struct CatchPath(bool StopsAtCondition = false, SyntaxNode? Target = null, bool IsContinue = false);
    private sealed record Finding(CatchKey Key, int Line, string Exit)
    {
        public override string ToString() =>
            $"{Key.Path}:{Line}: {Key.Type}.{Key.Method}: {Exit} with owning token live ({Key.Fingerprint})";
    }

    private sealed record ScanResult(List<EntryPoint> Entries, List<Finding> Findings);

    private static ScanResult Scan(string source, string path) => Scan([(source, path)]);

    // This syntax scan sees direct hosted inheritance (including partial declarations) and typed
    // cancellation catches. It skips loops in local functions and lambdas, indirect inheritance,
    // and broader catches that recognize cancellation by pattern. It does not resolve aliases or
    // follow helper calls, goto, or repeated nested iterations. Back-edge flag tracking covers
    // literal assignments to a simple while/do condition identifier.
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
