using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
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

    private sealed record HeartbeatRace(TestScopeFactory Factory, LandChild Child, ContainmentArrangement Arranged,
        Guid ParentSessionId, MonitorWriteBeforeSettlementSave Monitor, ScratchGitRepo Repo) : IDisposable
    {
        public void Dispose() => Repo.Dispose();
    }

    private static async Task<HeartbeatRace> ArrangeHeartbeatRaceAsync(string name)
    {
        var repo = new ScratchGitRepo("antiphon-c2712-" + name);
        await repo.CommitFileAsync("shared.md", "base\n");
        await repo.AddBareOriginAsync();
        var reviewed = await CommitReviewedOwnerBranchAsync(repo, "work.md", "reviewed work\n");
        var (ownerId, requestId) = await SeedLandChildOwnerAsync(repo, reviewed, "c2712-" + name);
        var monitor = new MonitorWriteBeforeSettlementSave(requestId);
        var factory = new TestScopeFactory(repo.WorktreeRoot, boundary: monitor);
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

    /// <summary>The land age monitor's per-row write, at the settlement's last boundary before it saves.</summary>
    private sealed class MonitorWriteBeforeSettlementSave(Guid requestId) : LandDeliveryBoundary
    {
        public int Writes;
        public DateTime? LastEvaluatedAt;

        public override async Task ReachedAsync(string boundary, Guid taskId, Guid identity, CancellationToken ct)
        {
            if (boundary != "settlement-before-save")
                return;
            await using var db = CreateContext();
            var request = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == requestId, ct);
            if (!request.IsPending)
                return;
            request.LastEvaluatedAt = DateTime.UtcNow;
            LandRequestWriteProvenance.Stamp(request, "monitor-sweep", TimeProvider.System);
            await db.SaveChangesAsync(ct);
            LastEvaluatedAt = request.LastEvaluatedAt;
            Writes++;
        }
    }
}
