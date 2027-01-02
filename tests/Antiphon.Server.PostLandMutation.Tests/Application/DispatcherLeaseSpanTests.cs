using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-1430 V-5 (CARD-1462 option A plan, D-4). The dispatcher holds the repository mutation lease
/// R only for the crossings that mutate the repository: the worktree cut, a repair source, a
/// SourceLanding snapshot and its validation. It releases R before the progress-baseline capture,
/// whose git work is read-only plus a journaled pin that takes its own short lease. A Code claim
/// whose capture fails after the release is still failed, exactly as before.
/// </summary>
[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class DispatcherLeaseSpanTests
{
    /// <summary>
    /// Red witness: before D-4 the dispatch lease was disposed after the claim committed, so every
    /// baseline pin was recorded while R was held.
    /// </summary>
    [Test]
    [Timeout(180_000)]
    public async Task C1430_lease_is_released_before_the_baseline_capture()
    {
        var log = new LeaseSpanLog();
        await using var f = await SiblingInspectionFixture.CreateAsync(
            configure: services => LeaseSpanLog.Install(services, log));

        await f.ObserveAsync();
        var cut = await f.TickAsync();

        cut.Dispatched.ShouldBe(1, log.Trace);
        await using (var read = f.Read())
        {
            var task = await read.AgentTasks.SingleAsync(t => t.Id == f.Task.Id);
            task.Status.ShouldBe(AgentTaskStatus.Dispatched, task.FailureReason);
            task.WorktreePath.ShouldNotBeNull();
            task.ProgressBaselineJson.ShouldNotBeNullOrEmpty("the Code claim still captures its source identity");
        }

        var released = log.IndexOf(LeaseSpanLog.DispatchReleased);
        var firstPin = log.IndexOf(LeaseSpanLog.Pin);
        var headRead = log.IndexOf(LeaseSpanLog.CaptureHeadRead);
        log.IndexOf(LeaseSpanLog.DispatchAcquired).ShouldBeGreaterThanOrEqualTo(0, "the cut took the dispatch lease: " + log.Trace);
        released.ShouldBeGreaterThanOrEqualTo(0, "the dispatch lease was released: " + log.Trace);
        firstPin.ShouldBeGreaterThanOrEqualTo(0, "the baseline was pinned: " + log.Trace);
        headRead.ShouldBeGreaterThanOrEqualTo(0, "the capture read the worktree HEAD: " + log.Trace);
        released.ShouldBeLessThan(firstPin, "baseline pin recorded before the lease dispose: " + log.Trace);
        released.ShouldBeLessThan(headRead, "the capture's first read ran under the dispatch lease: " + log.Trace);
        log.Count(LeaseSpanLog.DispatchReleased).ShouldBe(1, "the later disposals are idempotent: " + log.Trace);
    }

    /// <summary>
    /// The release sits after the dispatcher's own <c>ValidateVerificationAsync</c>: a SourceLanding
    /// snapshot's creation and validation both see a live dispatch lease and the task launches. A
    /// release placed one statement earlier would make the validation refuse
    /// <c>repository_lease_required</c>.
    /// </summary>
    [Test]
    [Timeout(180_000)]
    public async Task C1430_source_landing_validation_runs_under_the_lease()
    {
        var log = new LeaseSpanLog();
        await using var world = await PostLandMutationWorld.CreateAsync(provision: false);
        Guid taskId;
        await using (var scope = world.Host.Services.CreateAsyncScope())
        {
            taskId = (await world.TaskService(scope.ServiceProvider)
                .CreateAsync(world.Request(world.Companion), world.Caller, default)).Id;
        }

        await using var provider = DispatchBaseGuardFixture.CreateProvider(
            world.Host.Schema.ConnectionString, Path.Combine(world.Host.Fixture.Root, "trees"),
            git: world.Host.Fixture.Git, runners: new SingleRunnerDirectory(world.Runner),
            configure: services =>
            {
                // The SourceLanding claim reserves a verification execution before it launches
                // (CARD-0604); the world dispatches with the same two registrations.
                services.AddSingleton(world.Runner);
                services.AddScoped<VerificationExecutionService>();
                services.AddScoped<IVerificationExecutionStore, VerificationExecutionStore>();
                services.AddScoped<IUnitOfWork, EfUnitOfWork>();
                services.AddScoped<ISetBasedWriter, EfSetBasedWriter>();
                LeaseSpanLog.Install(services, log);
            });
        AgentTaskDispatcher.TickResult tick;
        await using (var scope = provider.CreateAsyncScope())
            tick = await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().TickAsync(default);

        tick.Dispatched.ShouldBe(1, log.Trace);
        await using (var db = world.Host.CreateContext())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
            task.Status.ShouldBe(AgentTaskStatus.Dispatched, task.FailureReason);
            task.WorktreePath.ShouldNotBeNull();
            task.WorktreeBaseSha.ShouldBe(task.SourceLandingSha, "the snapshot sits at the published source");
        }

        var released = log.IndexOf(LeaseSpanLog.DispatchReleased);
        released.ShouldBeGreaterThanOrEqualTo(0, "the dispatch lease was released: " + log.Trace);
        var checks = log.Events.Select((e, i) => (Event: e, Index: i))
            .Where(x => x.Event.StartsWith(LeaseSpanLog.DispatchOwns, StringComparison.Ordinal)).ToList();
        checks.Count.ShouldBeGreaterThanOrEqualTo(2,
            "creation and the dispatcher's own validation both check ownership: " + log.Trace);
        checks.ShouldAllBe(x => x.Event == LeaseSpanLog.DispatchOwns + "true" && x.Index < released,
            "every ownership check saw a live dispatch lease before the release: " + log.Trace);
        log.Count(LeaseSpanLog.DispatchReleased).ShouldBe(1, log.Trace);
    }

    /// <summary>
    /// A Code claim's capture failure after the release still fails the claim with
    /// <c>repair_source_identity_unavailable</c>, launches nothing and leaves R free.
    /// </summary>
    [Test]
    [Timeout(180_000)]
    public async Task C1430_baseline_failure_after_release_still_fails_a_code_claim()
    {
        var log = new LeaseSpanLog();
        await using var f = await SiblingInspectionFixture.CreateAsync(
            configure: services => LeaseSpanLog.Install(services, log,
                git => git.FailRevParse = (_, revision) => revision == "HEAD"));

        await f.ObserveAsync();
        var tick = await f.TickAsync();

        tick.Dispatched.ShouldBe(0, "a Code claim whose source identity cannot be captured never launches: " + log.Trace);
        await using (var read = f.Read())
        {
            var task = await read.AgentTasks.SingleAsync(t => t.Id == f.Task.Id);
            task.Status.ShouldBe(AgentTaskStatus.Failed, log.Trace);
            task.FailureReason.ShouldBe("repair_source_identity_unavailable");
            task.AgentSessionId.ShouldBeNull();
            task.ProgressBaselineJson.ShouldBeNullOrEmpty();
        }

        var released = log.IndexOf(LeaseSpanLog.DispatchReleased);
        var headRead = log.IndexOf(LeaseSpanLog.CaptureHeadRead);
        released.ShouldBeGreaterThanOrEqualTo(0, "the dispatch lease was released: " + log.Trace);
        headRead.ShouldBeGreaterThanOrEqualTo(0, "the capture read the worktree HEAD: " + log.Trace);
        released.ShouldBeLessThan(headRead, "the failing capture ran under the dispatch lease: " + log.Trace);
        log.Count(LeaseSpanLog.Pin).ShouldBe(0, "nothing is pinned for an unreadable HEAD: " + log.Trace);
        log.Count(LeaseSpanLog.DispatchReleased).ShouldBe(1, "the failure path's later disposal is idempotent: " + log.Trace);

        // R is free again: the failed claim leaked nothing.
        var leases = f.Provider.GetRequiredService<IRepositoryMutationLease>();
        await using var probe = await leases.TryAcquireAsync(f.Repo.Path, default);
        probe.ShouldNotBeNull("R is free after the failed claim: " + log.Trace);
    }

    /// <summary>
    /// CARD-1476. A Shared claim has no cut and no baseline capture, so the Worktree-only
    /// release must not run. R stays held through <c>dispatch-warning-claim-before-commit</c>
    /// and is released once, before <c>dispatch-warning-claim-committed</c>. Dropping the
    /// Worktree guard releases R before the before-commit boundary.
    /// </summary>
    [Test]
    [Timeout(180_000)]
    public async Task C1476_shared_claim_keeps_the_lease_through_commit()
    {
        var log = new LeaseSpanLog();
        await using var f = await SiblingInspectionFixture.CreateAsync(
            configure: services =>
            {
                LeaseSpanLog.Install(services, log);
                services.RemoveAll<LandDeliveryBoundary>();
                services.AddSingleton<LandDeliveryBoundary>(new SpanBoundary(log));
            });
        await using (var write = f.Read())
        {
            var row = await write.AgentTasks.SingleAsync(t => t.Id == f.Task.Id);
            row.Workspace = WorkspaceMode.Shared;
            await write.SaveChangesAsync();
        }

        var tick = await f.TickAsync();

        tick.Dispatched.ShouldBe(1, log.Trace);
        await using (var read = f.Read())
        {
            var task = await read.AgentTasks.SingleAsync(t => t.Id == f.Task.Id);
            task.Status.ShouldBe(AgentTaskStatus.Dispatched, task.FailureReason);
            task.Workspace.ShouldBe(WorkspaceMode.Shared);
            task.AgentSessionId.ShouldNotBeNull();
            task.ProgressBaselineJson.ShouldBeNullOrEmpty("a Shared claim has no baseline capture");
        }

        var before = log.IndexOf("boundary:dispatch-warning-claim-before-commit");
        var released = log.IndexOf(LeaseSpanLog.DispatchReleased);
        var committed = log.IndexOf("boundary:dispatch-warning-claim-committed");
        log.IndexOf(LeaseSpanLog.DispatchAcquired).ShouldBeGreaterThanOrEqualTo(0, "the Shared claim took R: " + log.Trace);
        before.ShouldBeGreaterThanOrEqualTo(0, "the claim reached the pre-commit boundary: " + log.Trace);
        released.ShouldBeGreaterThan(before, "R was released before the claim commit: " + log.Trace);
        committed.ShouldBeGreaterThan(released, "the post-commit boundary did not follow the release: " + log.Trace);
        log.Count(LeaseSpanLog.DispatchReleased).ShouldBe(1, "the later disposal is idempotent: " + log.Trace);
        log.Count(LeaseSpanLog.Pin).ShouldBe(0, "a Shared claim does not pin a baseline: " + log.Trace);
    }

    /// <summary>
    /// CARD-1476. <c>CaptureProgressBaselineAsync</c> used to ignore <c>PinBaselineAsync</c>.
    /// A failed pin is a warning on the claim. The claim still captures its source identity
    /// and launches: the branch tip keeps the object reachable.
    /// </summary>
    [Test]
    [Timeout(180_000)]
    public async Task C1476_failed_baseline_pin_is_reported()
    {
        var log = new LeaseSpanLog();
        await using var f = await SiblingInspectionFixture.CreateAsync(
            configure: services => LeaseSpanLog.Install(services, log,
                git => git.FailPin = name => name == "primary-local"));

        await f.ObserveAsync();
        var tick = await f.TickAsync();

        tick.Dispatched.ShouldBe(1, log.Trace);
        await using (var read = f.Read())
        {
            var task = await read.AgentTasks.SingleAsync(t => t.Id == f.Task.Id);
            task.Status.ShouldBe(AgentTaskStatus.Dispatched, task.FailureReason);
            task.ProgressBaselineJson.ShouldNotBeNullOrEmpty("a failed pin does not drop the captured identity");
            var warnings = await read.AgentTaskEvents.AsNoTracking()
                .Where(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Warning)
                .Select(e => e.Detail)
                .ToListAsync();
            warnings.ShouldContain(d => d.Contains(
                "baseline pin failed: primary-local reason=pin_failed", StringComparison.Ordinal),
                log.Trace + " warnings=[" + string.Join(" | ", warnings) + "]");
        }

        log.Count(LeaseSpanLog.Pin + "primary-local").ShouldBeGreaterThan(0, log.Trace);
    }

    private sealed class SpanBoundary(LeaseSpanLog log) : LandDeliveryBoundary
    {
        public override Task ReachedAsync(string boundary, Guid taskId, Guid identity, CancellationToken ct)
        {
            log.Add("boundary:" + boundary);
            return Task.CompletedTask;
        }
    }
}
