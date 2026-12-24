using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2712: a land resolver child's settlement loads its owner's pending NeedsResolution land request, reads
/// containment from git for many seconds, then supersedes the request. The land age monitor stamps every pending
/// request with a new concurrency token every <c>LandSweepSeconds</c> (5 s), so every settlement attempt of task
/// 20568cc0 lost its save with DbUpdateConcurrencyException and the task never settled. The writer here is the
/// monitor's own per-row write (LastEvaluatedAt plus the monitor-sweep stamp) on just this request, between the
/// settlement's load and its save; a real sweep would also stamp other tests' pending rows in the shared database.
/// </summary>
public partial class AgentTaskReplyIntegrationTests
{
    [Test]
    [Timeout(120_000)]
    public async Task C2712_land_child_settles_once_when_the_monitor_restamps_the_request_before_the_save()
    {
        var arranged = await ArrangeHeartbeatRaceAsync("sweep");

        // The dispatcher sweep's entry point ("re-invoking settlement").
        await CreateService(arranged.Factory).OnTurnEndAsync(arranged.Child.SessionId, CancellationToken.None);

        arranged.Monitor.Writes.ShouldBeGreaterThanOrEqualTo(1, "the monitor write must land between load and save");
        await AssertSettledOnceAsync(arranged, "sweep");
    }

    [Test]
    [Timeout(120_000)]
    public async Task C2712_watchdog_recheck_settles_once_when_the_monitor_restamps_the_request_before_the_save()
    {
        var arranged = await ArrangeHeartbeatRaceAsync("recheck");
        var service = CreateService(arranged.Factory);

        var verdict = await service.RecheckForDeliveryWatchdogAsync(
            arranged.Child.SessionId, arranged.Child.Task.Id, onStillUncorrelated: null, CancellationToken.None);
        // The sweep re-enters after the recheck; it must find nothing left to settle.
        await service.OnTurnEndAsync(arranged.Child.SessionId, CancellationToken.None);

        verdict.ShouldBe(DeliveryWatchdogAttribution.Settled, "a heartbeat-only conflict is not a failed recheck");
        await AssertSettledOnceAsync(arranged, "recheck");
    }

    /// <summary>
    /// D-1 (Review 908c0aba): a real change to the request between the settlement's load and its save, here an
    /// admission cancel or a new land attempt, is never overwritten by the supersession. The settlement gives way,
    /// the child stays open, and a later pass settles against the request as it now stands.
    /// </summary>
    [Test]
    [Arguments("cancel")]
    [Arguments("attempt")]
    [Timeout(120_000)]
    public async Task C2712_land_child_settlement_never_overwrites_a_real_request_change_before_the_save(string kind)
    {
        var cancel = kind == "cancel";
        var operation = cancel ? "admission-cancel" : "target-race-retry";
        using var race = await ArrangeHeartbeatRaceAsync("real-" + kind, id => new MonitorWriteBeforeSettlementSave(id,
            operation, cancel
                ? r => { r.State = LandRequestState.Canceled; r.IsPending = false; }
                : r => { r.Attempt += 1; r.LastAttemptAt = DateTime.UtcNow; }));
        var openStatus = race.Child.Task.Status;
        var service = CreateService(race.Factory);

        await service.OnTurnEndAsync(race.Child.SessionId, CancellationToken.None);

        race.Monitor.Writes.ShouldBe(1, kind + ": the real write lands between load and save");
        await using (var db = CreateContext())
        {
            var request = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == race.Arranged.RequestId);
            request.LastWriterOperation.ShouldBe(operation, kind + ": the real writer stays the last writer");
            request.State.ShouldBe(cancel ? LandRequestState.Canceled : LandRequestState.NeedsResolution, kind);
            request.IsPending.ShouldBe(!cancel, kind);
            request.Attempt.ShouldBe(cancel ? 0 : 1, kind);
            (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == race.Child.Task.Id)).Status
                .ShouldBe(openStatus, kind + ": the child stays open");
            (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == race.Child.Task.Id
                && e.Type == AgentTaskEventType.Completed)).ShouldBe(0, kind + ": no status change");
            (await db.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == race.ParentSessionId))
                .ShouldBe(0, kind + ": no note to the caller");
        }

        // A later pass reads the request afresh and settles the child once.
        await service.OnTurnEndAsync(race.Child.SessionId, CancellationToken.None);

        race.Monitor.Writes.ShouldBe(1, kind + ": the real writer wrote once");
        await using (var db = CreateContext())
        {
            (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == race.Child.Task.Id)).Status
                .ShouldBe(AgentTaskStatus.Succeeded, kind);
            (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == race.Child.Task.Id
                && e.Type == AgentTaskEventType.Completed && e.Detail.StartsWith("Delegate reported")))
                .ShouldBe(1, kind + ": one status change");
            (await db.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == race.ParentSessionId))
                .ShouldBe(1, kind + ": one note to the caller");
            var request = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == race.Arranged.RequestId);
            request.LastWriterOperation.ShouldBe(cancel ? operation : "merge-supersession", kind);
            request.Attempt.ShouldBe(cancel ? 0 : 1, kind + ": the new attempt survives the later supersession");
        }
        if (cancel)
            (await LoadRequestStateAsync(race.Arranged.RequestId)).ShouldBe(LandRequestState.Canceled, "cancel stays");
        else
            await AssertSupersededAsync(race.Arranged, kind);
    }

    /// <summary>D-1: the merge retries a monitor-only conflict twice; the third conflict throws the save's own exception.</summary>
    [Test]
    [Timeout(60_000)]
    public async Task C2712_third_monitor_conflict_in_one_save_throws_the_concurrency_exception()
    {
        using var repo = new ScratchGitRepo("antiphon-c2712-third");
        var (_, requestId) = await SeedLandChildOwnerAsync(repo, new string('a', 40), "c2712-third");
        var monitor = new MonitorStampOnEverySave(requestId);
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(
            TestDbFixture.CreateDbContextOptions()).AddInterceptors(monitor).Options);
        var request = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == requestId);
        request.HoldDetail = "settlement write";

        var thrown = await Should.ThrowAsync<DbUpdateConcurrencyException>(
            () => new AgentTaskReplyStore(db).SaveAsync(CancellationToken.None));

        monitor.Writes.ShouldBe(3, "two merged retries, then the third conflict gives way");
        thrown.Entries.Single().Entity.ShouldBeSameAs(request);
    }

    private static async Task<LandRequestState> LoadRequestStateAsync(Guid requestId)
    {
        await using var db = CreateContext();
        return (await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == requestId)).State;
    }

    /// <summary>The land age monitor stamping the request before every save of the observed context.</summary>
    private sealed class MonitorStampOnEverySave(Guid requestId) : SaveChangesInterceptor
    {
        public int Writes;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            await using var db = CreateContext();
            var request = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == requestId, ct);
            request.LastEvaluatedAt = DateTime.UtcNow;
            LandRequestWriteProvenance.Stamp(request, "monitor-sweep", TimeProvider.System);
            await db.SaveChangesAsync(ct);
            Writes++;
            return result;
        }
    }

    private sealed record HeartbeatRace(TestScopeFactory Factory, LandChild Child, ContainmentArrangement Arranged,
        Guid ParentSessionId, MonitorWriteBeforeSettlementSave Monitor, ScratchGitRepo Repo) : IDisposable
    {
        public void Dispose() => Repo.Dispose();
    }

    private static async Task<HeartbeatRace> ArrangeHeartbeatRaceAsync(string name,
        Func<Guid, MonitorWriteBeforeSettlementSave>? writer = null)
    {
        var repo = new ScratchGitRepo("antiphon-c2712-" + name);
        await repo.CommitFileAsync("shared.md", "base\n");
        await repo.AddBareOriginAsync();
        var reviewed = await CommitReviewedOwnerBranchAsync(repo, "work.md", "reviewed work\n");
        var (ownerId, requestId) = await SeedLandChildOwnerAsync(repo, reviewed, "c2712-" + name);
        var monitor = writer?.Invoke(requestId) ?? new MonitorWriteBeforeSettlementSave(requestId);
        // A later pass needs its own scope: a shared one would replay the refused save from the same tracker.
        var factory = new TestScopeFactory(repo.WorktreeRoot, boundary: monitor, freshScopes: writer is not null);
        var parentSession = await SeedSessionAsync(repo.Path);
        var child = await SeedLandChildAsync(factory, repo, ownerId, reviewed, parentSession);
        // The helper published R on the target itself (task 20568cc0 pushed ac4067c49b): containment supersedes.
        (await ScratchGitRepo.GitInAsync(child.Task.WorktreePath!, "push", "origin", $"{reviewed}:refs/heads/master")).Ok
            .ShouldBeTrue();
        await SeedTurnAsync(child.SessionId, DelegationReportFormatter.TaskMarker(child.Task.Id),
            "Merged the reviewed tip and pushed master.");
        return new HeartbeatRace(factory, child, new ContainmentArrangement(ownerId, requestId, child.Task.Id, reviewed),
            parentSession, monitor, repo);
    }

    private static async Task AssertSettledOnceAsync(HeartbeatRace race, string name)
    {
        using var _ = race;
        await using (var db = CreateContext())
        {
            var settled = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == race.Child.Task.Id);
            settled.Status.ShouldBe(AgentTaskStatus.Succeeded, name + ": " + settled.FailureReason);
            (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == race.Child.Task.Id
                && e.Type == AgentTaskEventType.Completed && e.Detail.StartsWith("Delegate reported")))
                .ShouldBe(1, name + ": one status change");
            (await db.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == race.ParentSessionId))
                .ShouldBe(1, name + ": one note to the caller");
            var request = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == race.Arranged.RequestId);
            request.LastWriterOperation.ShouldBe("merge-supersession", name + ": the settlement's write is the last");
            request.LastEvaluatedAt.ShouldBe(race.Monitor.LastEvaluatedAt!.Value, TimeSpan.FromMilliseconds(1),
                name + ": the monitor's heartbeat survives the settlement's write");
        }
        await AssertSupersededAsync(race.Arranged, name);
    }

    /// <summary>
    /// The land age monitor's per-row write, at the settlement's last boundary before it saves; or, given a
    /// <paramref name="change"/>, one real writer's change under its own stamp, written once.
    /// </summary>
    private sealed class MonitorWriteBeforeSettlementSave(Guid requestId, string operation = "monitor-sweep",
        Action<AgentTaskLandRequest>? change = null) : LandDeliveryBoundary
    {
        public int Writes;
        public DateTime? LastEvaluatedAt;

        public override async Task ReachedAsync(string boundary, Guid taskId, Guid identity, CancellationToken ct)
        {
            if (boundary != "settlement-before-save" || change is not null && Writes > 0)
                return;
            await using var db = CreateContext();
            var request = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == requestId, ct);
            if (!request.IsPending)
                return;
            (change ?? (r => r.LastEvaluatedAt = DateTime.UtcNow))(request);
            LandRequestWriteProvenance.Stamp(request, operation, TimeProvider.System);
            await db.SaveChangesAsync(ct);
            LastEvaluatedAt = request.LastEvaluatedAt;
            Writes++;
        }
    }
}
