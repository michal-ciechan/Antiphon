using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public sealed partial class CardWorktreeCleanupRecoveryTests
{
    private sealed class LostWakeup(bool interrupt = false) : LandDeliveryBoundary
    {
        public Guid? Dropped { get; private set; }
        public override bool DropWakeup(string boundary, Guid identity)
        {
            if (boundary != "land-request") return false;
            Dropped = identity;
            if (interrupt) throw new OperationCanceledException("interrupted after request commit");
            return true;
        }
    }

    [Test]
    public async Task C1033_UnadmittedPublicationCannotStrandTask()
    {
        await using var f = await CompletedCardCleanupFixture.CreateAsync();
        var scheduler = new CompletedCardSchedulingFixture(f);
        var op = await scheduler.PublishAsync();
        await f.MoveAsync(f.ReviewColumnId);
        await using var db = f.Host.CreateContext();
        var published = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.TaskId == f.TaskId
            && r.LandingOperationId == op && !r.IsPending && r.TerminalEventId != null);
        var run = new WorktreeResidueRun { Id = Guid.NewGuid(), Execute = true, StartedAt = DateTime.UtcNow, ActionBudget = 1 };
        db.WorktreeResidueRuns.Add(run);
        await db.SaveChangesAsync();
        await using var scope = f.Host.Services.CreateAsyncScope();
        var lands = scope.ServiceProvider.GetRequiredService<AgentTaskLandService>();
        var refusal = await Should.ThrowAsync<ConflictException>(() => lands.RequestCleanupRetryAsync(f.TaskId, op, run.Id, default));
        refusal.Code.ShouldBe("admission_required");
        (await db.AgentTaskLandRequests.AnyAsync(r => r.IsPending)).ShouldBeFalse();
        var owner = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == f.TaskId);
        owner.CurrentLandRequestId.ShouldBe(published.Id);
        owner.LandRequestedAt.ShouldBeNull();
        owner.LandStartedAt.ShouldBeNull();
        (await db.AgentTaskLandRequests.CountAsync()).ShouldBe(1);
        f.Host.Queue.IsActive(f.TaskId).ShouldBeFalse();
        (await scheduler.RunAsync()).Queued.ShouldBe(1);
    }

    [Test]
    public async Task C1033_RepairLegacyRecipient()
    {
        await using var f = await CompletedCardCleanupFixture.CreateAsync();
        var s = new CompletedCardSchedulingFixture(f);
        var h = f.Host;
        var op = await s.PublishAsync();
        await f.MoveAsync(f.ReviewColumnId);
        File.Move(f.Sentinel, Path.Combine(h.Fixture.Root, "saved.trx"));
        var drop = new LostWakeup();
        h.Boundary = drop;
        var run = await s.RunAsync();
        run.Queued.ShouldBe(1);
        await using var db = h.CreateContext();
        var requests = db.AgentTaskLandRequests.AsNoTracking().Where(r => r.CleanupOnly);
        var queued = await requests.SingleAsync();
        queued.RequiredLandingOperationId.ShouldBe(op);
        queued.SweepRunId.ShouldBe(run.Id);
        queued.Id.ShouldBe(drop.Dropped.ShouldNotBeNull());
        h.Queue.IsActive(f.TaskId).ShouldBeFalse();
        var published = (await h.OperationAsync()).ShouldNotBeNull();
        var before = DestructiveCalls(f);
        h.Boundary = null;
        f.Residue.Execute = false;
        f.SetCutoff(null);
        await h.RestartServicesAsync();
        foreach (var reason in new[] { "execute_disabled", "preview", "run_inactive" })
        {
            if (reason != "execute_disabled")
            {
                f.Residue.Execute = true;
                await db.WorktreeResidueRuns.Where(r => r.Id == run.Id).ExecuteUpdateAsync(x =>
                    x.SetProperty(r => r.Preview, reason == "preview").SetProperty(r => r.Execute, false));
            }
            await h.SweepAsync();
            (await h.RunQueuedAsync()).ShouldBe(LandRunResult.Held);
            var pending = await requests.SingleAsync(r => r.IsPending);
            pending.Id.ShouldBe(queued.Id);
            pending.HoldReasonCode.ShouldBe(reason);
            DestructiveCalls(f).ShouldBe(before);
            (await File.ReadAllTextAsync(Path.Combine(f.Tree, "keep.txt"))).Trim().ShouldBe("seed");
            (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", published.SourceFullRef)).Trim()
                .ShouldBe(published.ExpectedDeletionSha);
            (await db.WorktreeCleanupAttempts.AnyAsync(a => a.RequestId == queued.Id)).ShouldBeFalse();
        }
        await db.WorktreeResidueRuns.Where(r => r.Id == run.Id).ExecuteUpdateAsync(x =>
            x.SetProperty(r => r.Preview, false).SetProperty(r => r.Execute, true));
        await h.SweepAsync();
        (await h.RunQueuedAsync()).ShouldBe(LandRunResult.Complete);
        var terminal = await requests.SingleAsync();
        terminal.Id.ShouldBe(queued.Id);
        terminal.IsPending.ShouldBeFalse();
        var receipt = await db.WorktreeCleanupAttempts.SingleAsync(a => a.RequestId == queued.Id);
        receipt.OperationId.ShouldBe(op);
        receipt.TerminalEventId.ShouldBe(terminal.TerminalEventId.ShouldNotBeNull());
        receipt.FinalizedAt.ShouldNotBeNull();
        (receipt.DirectoryGone && receipt.Unregistered && receipt.BranchDeleted).ShouldBeTrue(receipt.Residue);
        Directory.Exists(f.Tree).ShouldBeFalse();
        (await h.Fixture.Git.RunAsync(h.Fixture.Repository, ["show-ref", "--verify", "--quiet", published.SourceFullRef], default))
            .ExitCode.ShouldBe(1);
    }

    [Test]
    [Arguments("cooldown")]
    [Arguments("cleanup_abandoned")]
    public async Task C1033_RepairPublicationAlias(string reason)
    {
        await using var f = await CompletedCardCleanupFixture.CreateAsync();
        var s = new CompletedCardSchedulingFixture(f);
        var op = await s.PublishAsync();
        await f.DiscoverAsync();
        await using var db = f.Host.CreateContext();
        if (reason == "cooldown")
        {
            db.WorktreeResidueCandidateCursors.Add(new() { Id = Guid.NewGuid(), CandidateKey = $"landing:{op:N}",
                LastEvaluatedAt = DateTime.UtcNow, NotBefore = DateTime.UtcNow.AddDays(1) });
            await db.SaveChangesAsync();
        }
        else
            await db.AgentTaskLandings.Where(o => o.Id == op).ExecuteUpdateAsync(x =>
                x.SetProperty(o => o.Cleanup, LandCleanupStatus.Abandoned));
        var run = await s.RunAsync();
        run.ActionsAccepted.ShouldBe(0);
        var held = (await s.RowsAsync(run.Id)).Single(r => r.TaskId == f.TaskId);
        held.ReasonCode.ShouldBe(reason);
        held.AcceptedAt.ShouldBeNull();
        (await db.AgentTaskLandRequests.AnyAsync(r => r.CleanupOnly)).ShouldBeFalse();
        (await f.IntentsAsync()).ShouldBe(0);
        (await f.SentinelAsync()).ShouldBe(f.OriginalBytes);
        if (reason == "cleanup_abandoned")
        {
            f.Residue.Execute = false;
            File.Move(f.Sentinel, Path.Combine(f.Host.Fixture.Root, "saved.trx"));
            await f.Host.RequestCleanupRetryAsync(op);
            (await f.Host.RunQueuedAsync()).ShouldBe(LandRunResult.Complete);
            (await f.Host.OperationAsync())!.Cleanup.ShouldBe(LandCleanupStatus.Complete);
        }
    }

    [Test]
    public async Task C1033_RepairIssuedRetirement()
    {
        await using var f = await CompletedCardCleanupFixture.CreateAsync();
        var s = new CompletedCardSchedulingFixture(f);
        var id = await s.AddLegacyAsync(false);
        await using var db = f.Host.CreateContext();
        var release = await db.TaskWorktreeRetirements.AsNoTracking().SingleAsync(r => r.TaskId == id);
        f.Host.RetirementCut.Cut = "terminal-before";
        f.Host.RetirementCut.Pause = () => throw new IntentCut();
        await using (var scope = f.Host.Services.CreateAsyncScope())
            await Should.ThrowAsync<IntentCut>(() => scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>()
                .TryRetireAsync(release, null, default));
        f.Host.RetirementCut.Pause = null;
        var attempt = await db.TaskWorktreeRetirementAttempts.SingleAsync(a => a.RetirementId == release.Id);
        var intent = attempt.CommandIntentId.ShouldNotBeNull();
        attempt.DirectoryRemoved.ShouldBe(true);
        await db.AgentTasks.Where(t => t.Id == id).ExecuteUpdateAsync(x => x.SetProperty(t => t.CardId, f.CardId));
        await f.Host.RestartServicesAsync();
        var run = await s.RunAsync();
        var visit = (await s.RowsAsync(run.Id)).Single(r => r.TaskId == id);
        visit.RetirementId.ShouldBe(release.Id);
        visit.Outcome.ShouldBe("Removed", visit.ReasonCode);
        visit.AcceptedAt.ShouldNotBeNull();
        var completed = await db.TaskWorktreeRetirements.SingleAsync(r => r.TaskId == id);
        completed.State.ShouldBe(WorktreeRetirementState.Complete);
        completed.CommandIntentId.ShouldBe(intent);
        (await db.TaskWorktreeRetirementAttempts.CountAsync(a => a.RetirementId == release.Id)).ShouldBe(1);
        (await db.CardWorktreeCleanupEndpoints.SingleAsync(e => e.Target.TaskId == id)).OperationId.ShouldBeNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C1033_RepairRequestCommit(bool cardDone)
    {
        await using var f = await CompletedCardCleanupFixture.CreateAsync();
        var s = new CompletedCardSchedulingFixture(f);
        var op = await s.PublishAsync();
        if (!cardDone) await f.MoveAsync(f.ReviewColumnId);
        var cut = new LostWakeup(interrupt: true);
        f.Host.Boundary = cut;
        await Should.ThrowAsync<OperationCanceledException>(() => s.RunAsync());
        await using var db = f.Host.CreateContext();
        var request = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.IsPending);
        request.Id.ShouldBe(cut.Dropped.ShouldNotBeNull());
        var run = await db.WorktreeResidueRuns.AsNoTracking().SingleAsync(r => r.Id == request.SweepRunId);
        run.FinishedAt.ShouldBeNull();
        run.ActionsAccepted.ShouldBe(1);
        var visit = (await s.RowsAsync(run.Id)).Single(r => r.AcceptedAt != null);
        visit.LandRequestId.ShouldBe(request.Id);
        visit.LandingOperationId.ShouldBe(op);
        visit.Outcome.ShouldBe("Queued");
        if (cardDone) visit.OperationId.ShouldBe(request.Id);
        var cursor = await db.WorktreeResidueCandidateCursors.SingleAsync(c => c.CandidateKey == $"landing:{op:N}");
        cursor.NotBefore.ShouldBe(request.RequestedAt.AddDays(f.Residue.CleanupRetryCooldownDays));
        f.Host.Boundary = null;
        await f.Host.RestartServicesAsync();
        await f.Host.SweepAsync();
        (await f.Host.RunQueuedAsync()).ShouldBe(LandRunResult.Complete);
        (await db.AgentTaskLandRequests.SingleAsync(r => r.Id == request.Id)).TerminalEventId.ShouldNotBeNull();
        if (!cardDone)
        {
            (await f.Host.OperationAsync())!.Cleanup.ShouldBe(LandCleanupStatus.Refused);
            (await s.RunAsync()).ActionsAccepted.ShouldBe(0);
            await f.MoveAsync(f.DoneColumnId);
            f.Residue.MaxCleanupRetries = 1;
            var capped = await s.RunAsync();
            capped.ActionsAccepted.ShouldBe(0);
            (await s.RowsAsync(capped.Id)).Single(r => r.TaskId == f.TaskId).ReasonCode.ShouldBe("cleanup_abandoned");
            (await f.Host.OperationAsync())!.Cleanup.ShouldBe(LandCleanupStatus.Abandoned);
            (await db.AgentTaskEvents.CountAsync(e => e.LandingOperationId == op && e.LandingCleanup == LandCleanupStatus.Abandoned))
                .ShouldBe(1);
        }
        else await f.AssertRemovedAsync();
        (await db.AgentTaskLandRequests.CountAsync(r => r.CleanupOnly)).ShouldBe(1);
        (await db.WorktreeResidueRuns.AsNoTracking().SingleAsync(r => r.Id == run.Id)).ActionsAccepted.ShouldBe(1);
    }

    [Test]
    public async Task C1033_RepairTerminalRequest()
    {
        await using var f = await CompletedCardCleanupFixture.CreateAsync();
        var s = new CompletedCardSchedulingFixture(f);
        var op = await s.PublishAsync();
        f.Residue.CleanupRetryCooldownDays = 0;
        f.Residue.MaxActionsPerRun = 1;
        await f.DiscoverAsync();
        (await s.RunAsync()).Queued.ShouldBe(1);
        var protectedFile = Path.Combine(f.Tree, ".antiphon", "report.md");
        await File.WriteAllTextAsync(protectedFile, "preserve");
        (await f.Host.RunQueuedAsync()).ShouldBe(LandRunResult.Complete);
        await using var db = f.Host.CreateContext();
        var request = await db.AgentTaskLandRequests.SingleAsync(r => r.CleanupOnly && !r.IsPending);
        var endpoint = await db.CardWorktreeCleanupEndpoints.AsNoTracking().SingleAsync();
        endpoint.OperationId.ShouldBe(request.Id);
        endpoint.State.ShouldBe(CardWorktreeCleanupEndpointState.Refused, endpoint.Reason);
        for (var i = 0; i < 2; i++)
        {
            var other = await s.AddLegacyAsync(false);
            db.WorktreeResidueCandidateCursors.Add(new() { Id = Guid.NewGuid(), CandidateKey = $"task:{other:N}",
                LastEvaluatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
            await f.Host.RestartServicesAsync();
            var next = await s.RunAsync();
            var rows = await s.RowsAsync(next.Id);
            rows.Single(r => r.AcceptedAt != null).TaskId.ShouldBe(other);
            next.Removed.ShouldBeGreaterThanOrEqualTo(1);
            next.Queued.ShouldBe(0);
            next.Held.ShouldBeGreaterThanOrEqualTo(1);
            if (i == 0)
            {
                var held = rows.Single(r => r.EndpointId == f.EndpointId);
                held.ReasonCode.ShouldBe("land_request_terminal");
                held.LandRequestId.ShouldBe(request.Id);
                held.LandingOperationId.ShouldBe(op);
            }
            f.Host.Queue.IsActive(f.TaskId).ShouldBeFalse();
        }
        (await db.AgentTaskLandRequests.CountAsync(r => r.CleanupOnly)).ShouldBe(1);
        (await File.ReadAllTextAsync(protectedFile)).ShouldBe("preserve");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C1033_RepairMirrorLoser(bool loseReply)
    {
        await using var m = await CompletedCardMirrorFixture.CreateAsync(MirrorPreparation.Direct, trackPublicationChildren: false);
        await m.DiscoverAsync();
        var s = new CompletedCardSchedulingFixture(m.Card, m);
        CardWorktreeCleanupEndpoint? winner = null;
        m.BeforeIntent = async ct =>
        {
            m.BeforeIntent = null;
            // Bound the competing writer probe. Observe the real recipient reply and
            // the committed winner before letting the original inspector continue.
            await using (var writer = m.Card.Host.CreateContext())
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(10));
                await using var tx = await writer.Database.BeginTransactionAsync(limit.Token);
                (await new EfRowLocks(writer).LockAsync<CardWorktreeCleanupEndpoint>(m.EndpointId, limit.Token)).ShouldBeTrue();
                await tx.CommitAsync(limit.Token);
            }
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            m.BeforeRemoval = (_, _) =>
            {
                Console.WriteLine($"mirror sweep to removal ms={elapsed.ElapsedMilliseconds}");
                elapsed.Restart();
                return Task.CompletedTask;
            };
            m.AfterRemoval = reply =>
            {
                Console.WriteLine($"mirror recipient reply ms={elapsed.ElapsedMilliseconds}");
                reply.Complete.ShouldBeTrue(reply.Reason);
                return loseReply ? new PhoneHomeTransportException(PhoneHomeProblemTypes.ConnectionClosedInFlight, "lost reply") : null;
            };
            var run = await s.RunAsync(ct);
            var visit = (await s.RowsAsync(run.Id)).Single(r => r.EndpointId == m.EndpointId);
            visit.Outcome.ShouldBe(loseReply ? "Refused" : "Removed", visit.ReasonCode);
            winner = await m.EndpointAsync();
            winner.OperationId.ShouldBe(visit.OperationId.ShouldNotBeNull());
            if (loseReply) winner.NextAttemptAt.ShouldNotBeNull().ShouldBeGreaterThan(m.Clock.GetUtcNow().UtcDateTime);
            else winner.ImportedReceipt.ShouldNotBeNull();
            m.AfterRemoval = null;
        };
        var loser = await s.RunAsync();
        var final = await m.EndpointAsync();
        m.InspectionRequests.ShouldBe(2);
        m.RemovalRequests.ShouldBe(1);
        m.EnteredRemovalOperationIds.ShouldBe(new[] { winner!.OperationId!.Value });
        final.ConcurrencyToken.ShouldBe(winner.ConcurrencyToken);
        final.State.ShouldBe(winner.State);
        final.ImportedReceipt.ShouldBe(winner.ImportedReceipt);
        final.NextAttemptAt.ShouldBe(winner.NextAttemptAt);
        var lost = (await s.RowsAsync(loser.Id)).Single(r => r.EndpointId == m.EndpointId);
        lost.Outcome.ShouldBe("Deferred");
        lost.ReasonCode.ShouldBe("endpoint_already_claimed");
        lost.OperationId.ShouldBe(winner.OperationId);
        lost.AcceptedAt.ShouldNotBeNull();
    }

    [Test]
    public async Task C1033_RepairRunBoundEntry()
    {
        await using var m = await CompletedCardMirrorFixture.CreateAsync(MirrorPreparation.Direct, trackPublicationChildren: false);
        var f = m.Card;
        await f.DiscoverAsync();
        await m.DiscoverAsync();
        await using var db = f.Host.CreateContext();
        var now = m.Clock.GetUtcNow().UtcDateTime;
        var runs = new[] { "exhausted", "disabled", "finished", "active", "missing" }.Select(kind =>
            new WorktreeResidueRun { Id = Guid.NewGuid(), StartedAt = now, Execute = kind != "disabled",
                FinishedAt = kind == "finished" ? now : null, ActionBudget = 1, ActionsAccepted = kind == "exhausted" ? 1 : 0 }).ToList();
        db.WorktreeResidueRuns.AddRange(runs.SkipLast(1));
        await db.SaveChangesAsync();
        foreach (var run in runs)
        {
            var local = await f.CleanupDirectAsync(run.Id);
            var mirror = await m.TryInRunAsync(run.Id, default);
            new[] { local.Residue, mirror.Reason }.ShouldBe(new[] { "admission_required", "admission_required" });
        }
        m.InspectionRequests.ShouldBe(0);
        m.RemovalRequests.ShouldBe(0);
        DestructiveCalls(f).ShouldBe(0);
        (await f.IntentsAsync()).ShouldBe(0);
        (await f.SentinelAsync()).ShouldBe(f.OriginalBytes);
        (await File.ReadAllTextAsync(m.Sentinel)).ShouldBe("mirror evidence\n");
        (await db.WorktreeResidueRunCandidates.CountAsync()).ShouldBe(0);
    }
}
