using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    private const string ReceiptCutMessage = "c2316 reviewer commit outcome unknown";

    private const string ReceiptUsageLine = """{"type":"assistant","message":{"id":"m1","model":"claude-opus-5-5","content":[{"type":"text","text":"Reading the diff."}],"usage":{"input_tokens":100,"cache_read_input_tokens":500,"output_tokens":20}}}""";

    /// <summary>
    /// CARD-2316 V-8 (D-10): the walk commits a reviewer's handle before the call starts, so when the launch's acknowledgement commit is
    /// lost (an uncertain commit that rolled back) the open item still holds the handle, its retirement stops that call, and what it
    /// spent goes on the retired item and into the run's total exactly once. The reviewer is a real CLI runner over an in-process fake CLI.
    /// The retirement is a close: it lists the open reviewer items under the run lock and stops them exactly as a push Refresh does
    /// (GitHub #279), but no later walk then rewrites the run's stored total, so that total can be compared exactly.
    /// </summary>
    [Test]
    public async Task C2316_R1_pg_a_lost_launch_acknowledgement_still_leaves_a_handle_its_retirement_can_stop()
    {
        const int number = 23161;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        var root = ReceiptRoot();
        var atLaunch = new TaskCompletionSource<(string? Reserved, string? Committed)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cli = new ReceiptCli(async request =>
        {
            var launched = factory.Reviewer.Requests.Last(r => r.PrNumber == number && r.Handle is null);
            atLaunch.TrySetResult((launched.ReservedHandle, await CommittedHandleAsync(launched.NodeExecutionId!.Value)));
            await request.CaptureEventLineAsync!(ReceiptUsageLine);
            return await HeldUntilStoppedAsync(request);
        });
        await using var inner = ReceiptRunner(cli, root, priced: true);
        factory.Reviewer.Inner = inner;
        factory.Reviewer.InnerFor = r => r.PrNumber == number && r.HeadSha == HeadSha;
        var armed = 0;
        factory.Reviewer.AfterRun = (request, result) =>
        {
            if (result.Status == ReviewAgentStatus.Pending && request.Handle is null && Interlocked.Exchange(ref armed, 1) == 0)
                factory.ReviewerCut.Arm(request.NodeExecutionId!.Value);
        };
        using var client = factory.CreateClient();
        try
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var runId = Guid.Parse(id);

            var launch = await atLaunch.Task.WaitAsync(StepTimeout);
            launch.Reserved.ShouldNotBeNull("the walk reserved the reviewer's handle before launching it");
            launch.Committed.ShouldBe(launch.Reserved, "the reserved handle was committed on the reviewer item before the call started");

            var failed = await WaitForFailedAsync(client, id);
            Failure(failed).ShouldContain(ReceiptCutMessage);
            factory.ReviewerCut.Fired.ShouldBe(1, "the launch acknowledgement's commit was lost");
            var gap = await RunCostGapAsync(runId);

            // The close returns once the open reviewers it retired are stopped and their usage is recorded.
            (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "c2316 retire" })).EnsureSuccessStatusCode();

            var retired = (await RecordedSupersededAsync(runId, 1)).Single();
            factory.Reviewer.Stopped.Count(h => h == launch.Reserved).ShouldBe(1, "the retirement stopped the call behind the committed handle once");
            var stopped = factory.Reviewer.StopResults.Single(s => s.Handle == launch.Reserved).Usage.ShouldNotBeNull();
            stopped.CostUsd.ShouldBeGreaterThan(0m);
            retired.CostUsd.ShouldBe(stopped.CostUsd, "the retired item carries what the stopped call spent");
            (await RunCostGapAsync(runId)).ShouldBe(gap, "the run's total took the stopped call's cost exactly once");
            cli.Calls.ShouldBe(1, "one paid launch");
        }
        finally
        {
            factory.ReviewerCut.Clear();
            factory.Reviewer.Inner = null;
            DeleteReceiptRoot(root);
        }
    }

    /// <summary>
    /// CARD-2316 V-9 (D-11): a reviewer call completed and its walk took the answer, but the receipt's commit was lost (an uncertain
    /// commit that rolled back), so the item is still open and unbilled. Its retirement (a close, as in V-8) stops it, the stop returns
    /// the completed call's usage, and the item and the run carry it exactly once, with no second paid call.
    /// </summary>
    [Test]
    public async Task C2316_R2_pg_a_paid_completion_whose_receipt_commit_is_lost_is_billed_at_retirement()
    {
        const int number = 23162;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        var root = ReceiptRoot();
        var cli = new ReceiptCli(_ =>
        {
            // Every check the run's reviewers were assigned passes (an unassigned one is only a warning), so each answer parses.
            var checks = factory.Reviewer.Requests.Where(r => r.PrNumber == number).SelectMany(r => r.AssignedChecks).Distinct().ToList();
            return Task.FromResult(new ClaudeCliResult(ScriptedReviewer.Document(checks, []), "claude-opus-5-5", 2_000, 300, 0.031m,
                "claude-code", "2.1.0"));
        });
        await using var inner = ReceiptRunner(cli, root, priced: false);
        factory.Reviewer.Inner = inner;
        factory.Reviewer.InnerFor = r => r.PrNumber == number && r.HeadSha == HeadSha;
        var cutChild = new TaskCompletionSource<(Guid Child, string Handle)>(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Reviewer.AfterRun = (request, result) =>
        {
            if (result.Status == ReviewAgentStatus.Completed && request.Handle is { } handle
                && cutChild.TrySetResult((request.NodeExecutionId!.Value, handle)))
                factory.ReviewerCut.Arm(request.NodeExecutionId!.Value);
        };
        using var client = factory.CreateClient();
        try
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var runId = Guid.Parse(id);

            var failed = await WaitForFailedAsync(client, id);
            Failure(failed).ShouldContain(ReceiptCutMessage);
            factory.ReviewerCut.Fired.ShouldBe(1, "the receipt's commit was lost");
            var (child, takenHandle) = await cutChild.Task.WaitAsync(StepTimeout);
            var launches = factory.Reviewer.Requests.Where(r => r.PrNumber == number && r.Handle is null).ToList();
            launches.GroupBy(r => r.GroupKey).ShouldAllBe(g => g.Count() == 1, "each group launched once");
            cli.Calls.ShouldBe(launches.Count, "one paid call per launch");
            var gap = await RunCostGapAsync(runId);

            // The close returns once the open reviewers it retired are stopped and their usage is recorded.
            (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "c2316 retire" })).EnsureSuccessStatusCode();

            // The stopped calls' usage commits in one transaction, so once one retired item is recorded all of them are.
            var recorded = await RecordedSupersededAsync(runId, 1);
            factory.Reviewer.Stopped.Count(h => h == takenHandle).ShouldBe(1, "the retirement stopped the taken call's handle once");
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var retired = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewNodeExecutions.AsNoTracking()
                    .SingleAsync(n => n.Id == child);
                retired.CostUsd.ShouldBe(0.031m, $"the taken call is billed at retirement; recorded: {recorded.Count} item(s)");
                retired.InputTokens.ShouldBe(2_000);
            }

            (await RunCostGapAsync(runId)).ShouldBe(gap, "the run's total took each stopped call's cost exactly once");
            cli.Calls.ShouldBe(launches.Count, "no reviewer ran again");
        }
        finally
        {
            factory.ReviewerCut.Clear();
            factory.Reviewer.Inner = null;
            DeleteReceiptRoot(root);
        }
    }

    /// <summary>The handle committed on reviewer item <paramref name="child"/>, read from a fresh scope; null when none.</summary>
    private async Task<string?> CommittedHandleAsync(Guid child)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var json = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewNodeExecutions.AsNoTracking()
            .Where(n => n.Id == child).Select(n => n.OutputJson).SingleOrDefaultAsync();
        return json is { Length: > 0 } ? JsonSerializer.Deserialize<ReviewerOutput>(json, ReviewWalk.Json)?.Handle : null;
    }

    /// <summary>The run's stored cost less the sum of its executions' costs, in one statement (GitHub #214: the run's cost is theirs).</summary>
    private async Task<decimal> RunCostGapAsync(Guid runId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.ReviewRuns.AsNoTracking().Where(r => r.Id == runId)
            .Select(r => new { r.CostUsd, Nodes = db.ReviewNodeExecutions.Where(n => n.RunId == runId).Sum(n => n.CostUsd) })
            .SingleAsync();
        return row.CostUsd - row.Nodes;
    }

    /// <summary>Polls the run until it is Failed (the other waits treat Failed as an error).</summary>
    private static async Task<JsonElement> WaitForFailedAsync(HttpClient client, string id)
    {
        var deadline = DateTime.UtcNow + StepTimeout;
        while (true)
        {
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            if (run.GetProperty("status").GetString() == "Failed")
                return run;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Run {id} did not fail within {StepTimeout}: {run}");
            await Task.Delay(100);
        }
    }

    private static async Task<ClaudeCliResult> HeldUntilStoppedAsync(ClaudeCliRequest request)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, request.Stop).WaitAsync(StepTimeout);
        }
        catch (OperationCanceledException)
        {
        }

        throw new ClaudeCliException("stopped", ClaudeCliFailureKind.Capped);
    }

    /// <summary>A real CLI runner over <paramref name="cli"/>; <paramref name="priced"/> adds a price table (else the CLI figure stands).</summary>
    private static CliReviewAgentRunner ReceiptRunner(IClaudeCli cli, string root, bool priced)
    {
        var review = new ReviewSettings();
        if (priced)
        {
            review.Providers["claude-cli"] = new ReviewProviderPriceSettings
            {
                Prices = { [ReviewProviderPriceSettings.AnyModel] = new() { Input = 5m, Output = 25m, CacheRead = 0.5m } },
            };
        }

        return new CliReviewAgentRunner(cli, new NoReceiptCheckout(), Options.Create(new ReviewAgentSettings { Cli = { CostBasis = "actual", MaxParallel = 4 } }),
            TimeProvider.System, NullLogger<CliReviewAgentRunner>.Instance, root, review: Options.Create(review),
            reviewers: Options.Create(new ReviewReviewerSettings { PrefixWarmup = ReviewReviewerSettings.PrefixWarmupOff }));
    }

    private static string ReceiptRoot() => Path.Combine(Path.GetTempPath(), "antiphon-review-receipt-tests", Guid.NewGuid().ToString("N"));

    private static void DeleteReceiptRoot(string root)
    {
        try
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The runner removes a call's work folder in the background; a leftover temp folder is harmless.
        }
    }

    /// <summary>An in-process CLI: every call is answered by <paramref name="answer"/> and counted. No process starts.</summary>
    private sealed class ReceiptCli(Func<ClaudeCliRequest, Task<ClaudeCliResult>> answer) : IClaudeCli
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public Task<ClaudeCliResult> RunAsync(ClaudeCliRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return answer(request);
        }
    }

    private sealed class NoReceiptCheckout : IReviewCheckout
    {
        public Task AddAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string headSha, string directory, CancellationToken ct) =>
            throw new InvalidOperationException("no repo row, no checkout");

        public Task RemoveAsync(string repoPath, string directory, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>
    /// CARD-2316: fails the commit of the next save that changes reviewer item <see cref="Arm"/> named, after SaveChanges accepted its
    /// changes: the commit throws and the transaction rolls back, so the caller sees an exception and nothing is durable (the shape of a
    /// commit whose outcome is unknown). It fires once.
    /// </summary>
    internal sealed class ReviewerCommitCut : SaveChangesInterceptor, IDbTransactionInterceptor
    {
        private sealed record Armed(Guid Child);
        private sealed record Pending(DbTransaction Transaction, Armed Armed);
        private Armed? _armed;
        private Pending? _pending;
        private int _fired;

        public int Fired => Volatile.Read(ref _fired);

        public void Arm(Guid child) => Volatile.Write(ref _armed, new Armed(child));

        public void Clear()
        {
            Volatile.Write(ref _armed, null);
            Volatile.Write(ref _pending, null);
            Volatile.Write(ref _fired, 0);
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data, InterceptionResult<int> result,
            CancellationToken ct = default)
        {
            if (Volatile.Read(ref _armed) is { } armed && data.Context is { } context
                && context.Database.CurrentTransaction?.GetDbTransaction() is { } transaction
                && context.ChangeTracker.Entries<ReviewNodeExecution>().Any(e => e.Entity.Id == armed.Child && e.State == EntityState.Modified))
                Volatile.Write(ref _pending, new Pending(transaction, armed));
            return ValueTask.FromResult(result);
        }

        public ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData,
            InterceptionResult result, CancellationToken ct = default)
        {
            if (Volatile.Read(ref _pending) is { } pending && ReferenceEquals(pending.Transaction, transaction)
                && ReferenceEquals(Interlocked.CompareExchange(ref _pending, null, pending), pending)
                && ReferenceEquals(Interlocked.CompareExchange(ref _armed, null, pending.Armed), pending.Armed))
            {
                Interlocked.Increment(ref _fired);
                throw new InvalidOperationException(ReceiptCutMessage);
            }

            return ValueTask.FromResult(result);
        }

        public Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken ct = default)
        {
            if (Volatile.Read(ref _pending) is { } pending && ReferenceEquals(pending.Transaction, transaction))
                Interlocked.CompareExchange(ref _pending, null, pending);
            return Task.CompletedTask;
        }
    }
}
