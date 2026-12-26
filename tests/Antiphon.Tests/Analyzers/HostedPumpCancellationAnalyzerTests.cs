using System.Collections.Immutable;
using Antiphon.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Analyzers;

/// <summary>
/// ANT1021/ANT1022 (<see cref="HostedPumpCancellationAnalyzer"/>, CARD-0277). The vectors are HostedPumpCancellationGuardTests'
/// own, unchanged: the engine is syntactic, so the fixtures need not compile. A bare file name is placed under server/.
/// </summary>
[Category("Unit")]
public sealed class HostedPumpCancellationAnalyzerTests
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
        // Other.Services.Worker is a different type: its loop is not a hosted pump.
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
    public void A_row_that_matches_no_catch_is_reported_where_its_file_compiles()
    {
        var row = HostedPumpCancellationAnalyzer.KnownSafeCatches[0].Key;
        var diagnostics = Diagnostics([("class Unrelated { }", row.Path)]);
        diagnostics.Select(diagnostic => diagnostic.Id + " " + diagnostic.GetMessage().Split(';')[0]).ShouldBe(
            [$"{HostedPumpCancellationAnalyzer.UnusedAllowanceId} Unused or changed cancellation allowance: {row.Path}: {row.Type}.{row.Method} ({HostedPumpCancellationAnalyzer.KnownSafeCatches[0].Owner})"]);
        Diagnostics([("class Unrelated { }", "server/Other.cs")]).ShouldBeEmpty();
    }

    [Test]
    public void Test_projects_migrations_and_generated_files_are_not_checked()
    {
        const string pump = """
            class Worker : BackgroundService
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
            """;
        Scan(pump, "server/Worker.cs").Findings.Count.ShouldBe(1);
        Diagnostics([(pump, "server/Worker.cs"), ("class Probe { }", "tests/Antiphon.Tests/Probe.cs")]).ShouldBeEmpty();
        Scan(pump, "src/Antiphon.Server.Migrations/Migrations/Worker.cs").Findings.ShouldBeEmpty();
        Scan(pump, "server/Worker.g.cs").Findings.ShouldBeEmpty();
        Scan(pump, "tools/Antiphon.Tool/Worker.cs").Findings.ShouldBeEmpty();
    }

    private sealed record CatchKey(string Path, string Type, string Method, string Fingerprint);
    private sealed record Finding(CatchKey Key, int Line, string Exit);
    private sealed record ScanResult(List<Finding> Findings);

    private static readonly Lazy<MetadataReference[]> References = new(() =>
    {
        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        return [MetadataReference.CreateFromFile(platform.First(path => Path.GetFileNameWithoutExtension(path) == "System.Private.CoreLib"))];
    });

    private static string Placed(string path) => path.Contains('/') ? path : "server/" + path;

    private static ScanResult Scan(string source, string path) => Scan([(source, path)]);

    /// <summary>The ANT1021 findings in file then source order, with the paths as given.</summary>
    private static ScanResult Scan(IEnumerable<(string Source, string Path)> files)
    {
        var list = files.ToArray();
        var given = list.ToDictionary(file => Placed(file.Path), file => file.Path);
        var diagnostics = Diagnostics(list);
        diagnostics.ShouldAllBe(diagnostic => diagnostic.Id == HostedPumpCancellationAnalyzer.UnownedExitId);
        return new ScanResult(diagnostics.Select(diagnostic => new Finding(
                new CatchKey(given[diagnostic.Properties["path"]!], diagnostic.Properties["type"]!, diagnostic.Properties["method"]!,
                    diagnostic.Properties["fingerprint"]!),
                int.Parse(diagnostic.Properties["line"]!, System.Globalization.CultureInfo.InvariantCulture),
                diagnostic.Properties["exit"]!))
            .ToList());
    }

    private static Diagnostic[] Diagnostics(IEnumerable<(string Source, string Path)> files)
    {
        var trees = files.Select(file => CSharpSyntaxTree.ParseText(file.Source, new CSharpParseOptions(LanguageVersion.Preview),
            @"C:\repo\" + Placed(file.Path).Replace('/', '\\'))).ToArray();
        var compilation = CSharpCompilation.Create("Antiphon.Server", trees, References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var diagnostics = compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new HostedPumpCancellationAnalyzer()))
            .GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult();
        diagnostics.ShouldAllBe(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return diagnostics.OrderBy(diagnostic => Array.IndexOf(trees, diagnostic.Location.SourceTree))
            .ThenBy(diagnostic => diagnostic.Location.SourceSpan.Start).ToArray();
    }
}
