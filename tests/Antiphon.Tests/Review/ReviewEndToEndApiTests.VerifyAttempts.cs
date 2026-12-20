using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2309 group B: every paid verifier attempt is saved under its own identity before the chain moves past it. A second
/// executor that takes the run over resumes from that ledger: it never asks an entry that already answered again, records the
/// attempt cut off in flight as interrupted (cost unknown), and books each charge once. A late answer the stale executor could not
/// commit still reaches the run total (D-4).
/// </summary>
public partial class ReviewEndToEndApiTests
{
    internal const string VerifyPrimary = "c2309-primary";
    internal const string VerifySecondary = "c2309-secondary";
    internal const string TwoEntryVerifyChain = "c2309-two";

    /// <summary>
    /// V-3 (D-5, D-6, D-7): primary answers C1 only ($0.0042); the first executor is held in secondary's call for C2. While it is
    /// held the ledger is committed (primary finished and booked, secondary started). The clock passes the lease and a second
    /// executor takes over: it asks only secondary, for C2 only ($0.0017), records the first's secondary call as interrupted, and
    /// books each charge once.
    /// </summary>
    [Test]
    public async Task C2309_V1_pg_a_paid_partial_answer_survives_a_takeover_and_is_never_asked_again()
    {
        // Every assertion is made before the first executor is released; it is then cancelled, so V-3 holds without group A.
        await using var world = await TakeoverWorldAsync(23093);
    }

    /// <summary>
    /// V-11 (D-4, group A landed): the V-3 recipe, then the first executor's held secondary call answers after the second executor
    /// parked the run ($0.0099). Its save is refused by the claim fence, so the node keeps the second executor's result, but the
    /// paid charge is added to the run total and a warning names the run and the late attempt.
    /// </summary>
    [Test]
    public async Task C2309_V3_pg_a_fenced_late_attempt_still_adds_its_charge_to_the_run_total()
    {
        await using var world = await TakeoverWorldAsync(23094);
        world.Gate.TrySetResult();
        (await world.First!.WaitAsync(world.Ct)).ShouldBe(1, "the stale executor's pass ends normally");

        var run = await ReadRecoveryRunAsync(world.Fixture.Run.Id, world.Ct);
        var verify = run.Nodes.Single(n => n.Id == world.Fixture.VerifyId);
        verify.CostUsd.ShouldBe(0.0059m, "the node row stays the second executor's");
        verify.OutputJson.ShouldBe(world.ParkedVerifyOutput);
        run.CostUsd.ShouldBe(0.0158m, "the late paid attempt is added to the run total (0.0042 + 0.0017 + 0.0099)");
        world.FirstLog.Entries.ShouldContain(e => e.Level == LogLevel.Warning && e.Message.Contains(world.Fixture.Run.Id.ToString())
            && e.Message.Contains(world.LateAttemptId), "a warning names the run and the late attempt");
        world.FirstLog.Entries.Where(e => e.Level >= LogLevel.Error).ShouldBeEmpty();
    }

    /// <summary>
    /// V-11b: the stale answer is paid while the new owner is still waiting on secondary. Its next save must keep both charges.
    /// </summary>
    [Test]
    public async Task C2309_V11b_pg_the_new_owner_keeps_fenced_spend_when_it_books_its_own_answer()
    {
        await using var world = await TakeoverWorldAsync(23095, lateBeforePark: true);
    }

    /// <summary>V-3/V-11/V-11b share the takeover. Only V-11b releases the first executor before the second parks.</summary>
    private async Task<TakeoverWorld> TakeoverWorldAsync(int number, bool lateBeforePark = false)
    {
        var deadline = new CancellationTokenSource(StepTimeout * 2);
        var ct = deadline.Token;
        var firstToken = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var fixture = await SeedRunningVerifyAsync(number, ct, verifyChain: TwoEntryVerifyChain, secondFinding: true);
        var correlation = $"verify-{fixture.Run.Id:N}-1";
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primary = 0;
        var secondary = 0;
        factory.Completions.Prompted = async (request, options, token) =>
        {
            if (request.CorrelationId != correlation)
                return null;
            if (options.ProviderId == VerifyPrimary)
            {
                Interlocked.Increment(ref primary);
                return ScriptedCompletions.VerifyAnswer(request, options, _ => 0.9, name => name.EndsWith("_c1", StringComparison.Ordinal), 0.0042m);
            }

            if (options.ProviderId != VerifySecondary)
                return null;
            if (Interlocked.Increment(ref secondary) == 1)
            {
                held.TrySetResult();
                await gate.Task.WaitAsync(token);
                return ScriptedCompletions.VerifyAnswer(request, options, _ => 0.9, costUsd: 0.0099m);
            }

            if (lateBeforePark)
            {
                secondHeld.TrySetResult();
                await secondGate.Task.WaitAsync(token);
            }
            return ScriptedCompletions.VerifyAnswer(request, options, _ => 0.9, costUsd: 0.0017m);
        };
        var firstLog = new RecordingExecutorLog();
        var first = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(factory.Services, fixture.Clock, OnlyFixtureRun(fixture),
            (ILogger<ReviewWorkflowExecutor>)firstLog);
        var second = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(factory.Services, fixture.Clock, OnlyFixtureRun(fixture));
        var world = new TakeoverWorld(fixture, gate, firstLog, ct, async pass =>
        {
            firstToken.Cancel();
            if (pass is not null)
                await Task.WhenAny(pass);
            factory.Completions.Prompted = null;
            first.Dispose();
            second.Dispose();
            firstToken.Dispose();
            deadline.Dispose();
        });
        try
        {
            world.First = first.RunPendingAsync(firstToken.Token);
            await held.Task.WaitAsync(ct);

            // Busy read: the first executor is held in secondary's call. Primary's paid answer is already committed and booked, and
            // the run keeps the step's own state (R-2): Running, waiting on the bot.
            var busy = await ReadRecoveryRunAsync(fixture.Run.Id, ct);
            busy.Status.ShouldBe(ReviewRunStatus.Running);
            busy.WaitingOn.ShouldBe(ReviewWaitingOn.Bot);
            var busyVerify = busy.Nodes.Single(n => n.Id == fixture.VerifyId);
            busyVerify.Status.ShouldBe(ReviewNodeStatus.Running);
            var attempts = Attempts(busyVerify);
            attempts.Select(a => ((string?)a["provider"], (string?)a["state"])).ShouldBe(
                [(VerifyPrimary, "finished"), (VerifySecondary, "started")], "each attempt is saved before the chain moves past it");
            ((string?)attempts[0]["calls"]![0]!["outcome"]).ShouldBe("ok");
            ((decimal?)attempts[0]["costUsd"]).ShouldBe(0.0042m);
            busyVerify.CostUsd.ShouldBe(0.0042m, "primary's charge is booked in its own save");
            busy.CostUsd.ShouldBe(0.0042m);
            world.LateAttemptId = ((string?)attempts[1]["id"]).ShouldNotBeNull();

            fixture.Clock.Advance(fixture.Lease + TimeSpan.FromSeconds(1));
            var secondPass = second.RunPendingAsync(ct);
            try
            {
                if (lateBeforePark)
                {
                    await secondHeld.Task.WaitAsync(ct);
                    gate.TrySetResult();
                    (await world.First.WaitAsync(ct)).ShouldBe(1);
                    var charged = await ReadRecoveryRunAsync(fixture.Run.Id, ct);
                    charged.Status.ShouldBe(ReviewRunStatus.Running);
                    charged.CostUsd.ShouldBe(0.0141m, "the stale answer was added before the new owner booked its own answer");
                }
            }
            finally
            {
                secondGate.TrySetResult();
                (await secondPass).ShouldBe(1);
            }

            var run = await ReadRecoveryRunAsync(fixture.Run.Id, ct);
            run.Status.ShouldBe(ReviewRunStatus.AwaitingFixes);
            (Volatile.Read(ref primary), Volatile.Read(ref secondary)).ShouldBe((1, 2), "primary answered once and is never asked again");
            var verify = run.Nodes.Single(n => n.Id == fixture.VerifyId);
            verify.Status.ShouldBe(ReviewNodeStatus.Succeeded, verify.Summary);
            var (calls, _) = NodeDecisionFields.ReadCalls(verify);
            calls.Select(c => (c.Provider, c.Outcome, c.CostUsd)).ShouldBe(
                [(VerifyPrimary, "ok", 0.0042m), (VerifySecondary, "Interrupted", 0m), (VerifySecondary, "ok", 0.0017m)]);
            calls[1].Reason.ShouldBe("interrupted before its answer was recorded; the provider may have charged it");
            verify.CostSource.ShouldBe("unpriced", "the interrupted call's cost is unknown, not zero");
            ReviewWalk.Output<VerifyOutput>(verify).ShouldNotBeNull().Kept.ShouldBe(["C1", "C2"]);
            verify.CostUsd.ShouldBe(0.0059m);
            run.CostUsd.ShouldBe(lateBeforePark ? 0.0158m : 0.0059m, "each charge including any fenced spend is booked once");
            verify.Summary.ShouldNotBeNull().ShouldContain("1 attempts interrupted, cost unknown");
            world.ParkedVerifyOutput = verify.OutputJson;
            return world;
        }
        catch
        {
            await world.DisposeAsync();
            throw;
        }
    }

    private static List<JsonNode> Attempts(ReviewNodeExecution execution)
    {
        var root = JsonNode.Parse(execution.OutputJson.ShouldNotBeNull("the verify ledger is saved"))!.AsObject();
        return root["verifyAttempts"].ShouldNotBeNull("the verify ledger is saved").AsArray().Select(a => a!).ToList();
    }

    private sealed class TakeoverWorld(VerifyRecoveryFixture fixture, TaskCompletionSource gate, RecordingExecutorLog firstLog,
        CancellationToken ct, Func<Task<int>?, Task> dispose) : IAsyncDisposable
    {
        public VerifyRecoveryFixture Fixture { get; } = fixture;
        public TaskCompletionSource Gate { get; } = gate;
        public RecordingExecutorLog FirstLog { get; } = firstLog;
        public CancellationToken Ct { get; } = ct;
        public Task<int>? First { get; set; }
        public string LateAttemptId { get; set; } = "";
        public string? ParkedVerifyOutput { get; set; }

        /// <summary>Cancels the first executor (its held call ends with it) and waits for its pass before disposing both.</summary>
        public async ValueTask DisposeAsync() => await dispose(First);
    }
}
