using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2309 group A: the executor commits a failed node before it posts the failure status, and an executor whose lease another
/// executor took over commits nothing (the claim fence). Both use the shared host's PostgreSQL and test executors on a controlled clock.
/// </summary>
public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// V-1 (D-3): a stop-policy node failure is committed (run Failed, node Failed with the reason) before the Error status write
    /// starts, so a status write that outlives the lease can never leave a failed node uncommitted. The status write is held on a gate
    /// and the run is read from a fresh scope while it is held. The verifier crashes; verify is <c>onFailure: continue</c> in the default
    /// graph, so it degrades (FailedContinued) and publish, a stop-policy node, then fails for want of a usable verify result.
    /// </summary>
    [Test]
    public async Task C2309_L1_pg_a_failed_node_commits_before_its_failure_status_is_posted()
    {
        using var deadline = new CancellationTokenSource(StepTimeout);
        var ct = deadline.Token;
        var fixture = await SeedRunningVerifyAsync(23091, ct);
        var correlation = $"verify-{fixture.Run.Id:N}-1";
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Completions.Prompted = (request, _, _) => request.CorrelationId == correlation
            ? throw new InvalidOperationException("c2309 verifier crash")
            : Task.FromResult<CompletionResult?>(null);
        factory.Host.BeforeStatus = async (target, status, token) =>
        {
            if (target.PrNumber != 23091 || status.State != CodeHostStatusState.Error)
                return;
            held.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        using var executor = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(factory.Services, fixture.Clock, OnlyFixtureRun(fixture));
        var pass = executor.RunPendingAsync(ct);
        try
        {
            await held.Task.WaitAsync(ct);
            var busy = await ReadRecoveryRunAsync(fixture.Run.Id, ct);
            busy.Status.ShouldBe(ReviewRunStatus.Failed, "the failure is committed before its status is posted");
            busy.WaitingOn.ShouldBeNull();
            var verify = busy.Nodes.Single(n => n.Id == fixture.VerifyId);
            verify.Status.ShouldBe(ReviewNodeStatus.FailedContinued);
            verify.Summary.ShouldNotBeNull().ShouldContain("c2309 verifier crash");
            var publish = busy.Nodes.Where(n => n.NodeId == "publish").ShouldHaveSingleItem();
            publish.Status.ShouldBe(ReviewNodeStatus.Failed);
            publish.Summary.ShouldNotBeNull().ShouldContain("Publish requires a usable declared verify result");
        }
        finally
        {
            release.TrySetResult();
            await pass;
            factory.Completions.Prompted = null;
            factory.Host.BeforeStatus = null;
        }

        var errors = fixture.Pr.Read(p => p.Statuses.Where(s => s.Sha == HeadSha && s.Status.State == CodeHostStatusState.Error).ToList());
        errors.ShouldHaveSingleItem().Status.Description.ShouldStartWith("Failed at publish:");
    }

    /// <summary>
    /// V-2 (D-2): the first executor is held mid-verify; the clock passes the lease (a forward wall-clock jump and the expiry at once);
    /// the second executor takes the run over and is held in its own verify. The first is then released while the new owner is still
    /// Running: its verify result, its publish and its failure write are all refused, and it ends quietly. The second's answer (the
    /// finding dropped) is what the run keeps.
    /// </summary>
    [Test]
    public async Task C2309_L2_pg_a_stale_executor_released_after_a_takeover_commits_nothing()
    {
        using var deadline = new CancellationTokenSource(StepTimeout);
        var ct = deadline.Token;
        var fixture = await SeedRunningVerifyAsync(23092, ct);
        var correlation = $"verify-{fixture.Run.Id:N}-1";
        var reachedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reachedB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = 0;
        factory.Completions.Prompted = async (request, options, token) =>
        {
            if (request.CorrelationId != correlation)
                return null;
            if (Interlocked.Increment(ref asked) == 1)
            {
                reachedA.TrySetResult();
                await gateA.Task.WaitAsync(token);
                return ScriptedCompletions.VerifyAnswer(request, options, _ => 0.9);
            }

            reachedB.TrySetResult();
            await gateB.Task.WaitAsync(token);
            return ScriptedCompletions.VerifyAnswer(request, options, _ => 0.1);
        };
        var firstLog = new RecordingExecutorLog();
        var secondLog = new RecordingExecutorLog();
        using var first = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(factory.Services, fixture.Clock, OnlyFixtureRun(fixture),
            (ILogger<ReviewWorkflowExecutor>)firstLog);
        using var second = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(factory.Services, fixture.Clock, OnlyFixtureRun(fixture),
            (ILogger<ReviewWorkflowExecutor>)secondLog);
        Task<int>? firstPass = null;
        Task<int>? secondPass = null;
        try
        {
            firstPass = first.RunPendingAsync(ct);
            await reachedA.Task.WaitAsync(ct);
            fixture.Clock.Advance(fixture.Lease + TimeSpan.FromSeconds(1));
            secondPass = second.RunPendingAsync(ct);
            await reachedB.Task.WaitAsync(ct);

            gateA.TrySetResult();
            await firstPass;
            gateB.TrySetResult();
            await secondPass;
        }
        finally
        {
            gateA.TrySetResult();
            gateB.TrySetResult();
            if (firstPass is not null)
                await Task.WhenAny(firstPass);
            if (secondPass is not null)
                await Task.WhenAny(secondPass);
            factory.Completions.Prompted = null;
        }

        var run = await ReadRecoveryRunAsync(fixture.Run.Id, ct);
        var verify = run.Nodes.Single(n => n.Id == fixture.VerifyId);
        ReviewWalk.Output<VerifyOutput>(verify).ShouldNotBeNull().Kept.ShouldBeEmpty("the stale executor's answer (C1 kept) must not commit");
        run.Status.ShouldBe(ReviewRunStatus.AwaitingFixes);
        run.Nodes.Where(n => n.NodeId == "publish").ShouldHaveSingleItem().Status.ShouldBe(ReviewNodeStatus.Succeeded);
        // The new owner kept nothing, so its publish posts no review (only a Success status); the stale executor's C1 review never posts.
        fixture.Pr.Read(p => p.AcceptedReviews.Values.ToList()).ShouldBeEmpty();
        fixture.Pr.Read(p => p.Statuses.Where(s => s.Status.State == CodeHostStatusState.Error).ToList()).ShouldBeEmpty();
        firstLog.Entries.Where(e => e.Level >= LogLevel.Error).ShouldBeEmpty();
        firstLog.Entries.ShouldContain(e => e.Level == LogLevel.Information && e.Message.Contains(fixture.Run.Id.ToString())
            && e.Message.Contains("claim"));
        secondLog.Entries.Where(e => e.Level >= LogLevel.Error).ShouldBeEmpty();
    }

    private sealed class RecordingExecutorLog : ILogger<ReviewWorkflowExecutor>
    {
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public List<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (_entries)
                    return [.. _entries];
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_entries)
                _entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
