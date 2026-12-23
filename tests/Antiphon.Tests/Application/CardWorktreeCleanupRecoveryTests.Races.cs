using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public sealed partial class CardWorktreeCleanupRecoveryTests
{
    [Test]
    [Arguments("legacy")]
    [Arguments("publication")]
    [Arguments("card")]
    public async Task C1033_HistoricalPending(string shape)
    {
        await using var f = await CompletedCardCleanupFixture.CreateAsync();
        var h = f.Host;
        var s = new CompletedCardSchedulingFixture(f);
        var op = await s.PublishAsync();
        if (shape != "card")
        {
            await f.MoveAsync(f.ReviewColumnId);
            File.Move(f.Sentinel, Path.Combine(h.Fixture.Root, "saved.trx"));
        }
        h.Boundary = new LostWakeup();
        var run = await s.RunAsync();
        run.ActionsAccepted.ShouldBe(1);
        await using var db = h.CreateContext();
        var requests = db.AgentTaskLandRequests.AsNoTracking().Where(r => r.CleanupOnly);
        var request = await requests.SingleAsync(r => r.IsPending);
        var visit = await db.WorktreeResidueRunCandidates.SingleAsync(c => c.LandRequestId == request.Id);
        visit.RunId.ShouldBe(request.SweepRunId.ShouldNotBeNull());
        if (shape == "legacy")
        {
            // Before S3 the finished run charged the action and linked the request.
            visit.ActionKey = null;
            visit.AcceptedAt = null;
        }
        else
        {
            // S3 before atomic request linkage, cut after the request transaction.
            visit.LandRequestId = visit.OperationId = null;
            visit.RequestDigest = null;
            visit.Outcome = "Deferred";
            visit.ReasonCode = "admitted";
            if (shape == "card")
            {
                visit.LandingOperationId = null;
                visit.EndpointState = CardWorktreeCleanupEndpointState.Pending;
            }
            run.FinishedAt = null;
            run.Queued = run.Candidates = 0;
            db.Update(run);
        }
        await db.SaveChangesAsync();
        var before = DestructiveCalls(f);
        h.Boundary = null;
        async Task<LandRunResult> RestartAsync(bool execute)
        {
            f.Residue.Execute = execute;
            await h.RestartServicesAsync();
            await h.SweepAsync();
            return await h.RunQueuedAsync();
        }
        (await RestartAsync(false)).ShouldBe(LandRunResult.Held);
        (await requests.SingleAsync(r => r.IsPending)).Id.ShouldBe(request.Id);
        // The header and request survive even when the candidate identity is wrong.
        var task = visit.TaskId;
        visit.TaskId = Guid.NewGuid();
        await db.SaveChangesAsync();
        (await RestartAsync(true)).ShouldBe(LandRunResult.Held);
        (await requests.SingleAsync(r => r.IsPending)).HoldReasonCode.ShouldBe("admission_required");
        DestructiveCalls(f).ShouldBe(before);
        Directory.Exists(f.Tree).ShouldBeTrue();
        (await db.WorktreeCleanupAttempts.AnyAsync(a => a.RequestId == request.Id)).ShouldBeFalse();
        visit.TaskId = task;
        await db.SaveChangesAsync();
        (await RestartAsync(true)).ShouldBe(LandRunResult.Complete, shape);
        await h.SweepAsync();
        h.Queue.IsActive(f.TaskId).ShouldBeFalse();
        var linked = await db.WorktreeResidueRunCandidates.AsNoTracking().SingleAsync(c => c.Id == visit.Id);
        linked.LandRequestId.ShouldBe(request.Id);
        linked.LandingOperationId.ShouldBe(op);
        linked.AcceptedAt.ShouldBe(visit.AcceptedAt);
        (await db.WorktreeResidueRuns.AsNoTracking().SingleAsync(r => r.Id == run.Id)).ActionsAccepted.ShouldBe(1);
        var receipt = await TerminalReceiptAsync(h, request.Id, op);
        (receipt.DirectoryGone && receipt.Unregistered && receipt.BranchDeleted).ShouldBeTrue(receipt.Residue);
        Directory.Exists(f.Tree).ShouldBeFalse();
    }

    private static async Task<WorktreeCleanupAttempt> TerminalReceiptAsync(LandingSafetyHarness h, Guid id, Guid op)
    {
        await using var observer = h.CreateContext();
        var terminal = await observer.AgentTaskLandRequests.SingleAsync(r => r.CleanupOnly);
        terminal.Id.ShouldBe(id);
        terminal.IsPending.ShouldBeFalse();
        var receipt = await observer.WorktreeCleanupAttempts.SingleAsync(a => a.RequestId == id);
        receipt.OperationId.ShouldBe(op);
        receipt.TerminalEventId.ShouldBe(terminal.TerminalEventId.ShouldNotBeNull());
        receipt.FinalizedAt.ShouldNotBeNull();
        return receipt;
    }

    private sealed class BusyQueue : LandDeliveryBoundary
    {
        public List<Guid> Rejections { get; } = [];
        public override Task ReachedAsync(string boundary, Guid taskId, Guid identity, CancellationToken ct)
        {
            if (boundary == "land-request-busy") Rejections.Add(identity);
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task C1033_BusyPublicationAfterIntent()
    {
        await using var f = await CompletedCardCleanupFixture.CreateAsync();
        var s = new CompletedCardSchedulingFixture(f);
        var h = f.Host;
        var op = await s.PublishAsync();
        f.Residue.MaxCleanupRetries = 2;
        f.Residue.CleanupRetryCooldownDays = 0;
        await f.DiscoverAsync();
        var busy = new BusyQueue();
        h.Boundary = busy;
        h.Queue.TryEnqueue(f.TaskId, null, Guid.NewGuid()).ShouldBeTrue();
        h.Queue.TryDequeue(out var active).ShouldBeTrue();
        WorktreeResidueRun? winner = null;
        var loser = await new CompletedCardSchedulingFixture(f)
        {
            AfterIntent = async ct => winner = await s.RunAsync(ct)
        }.RunAsync();
        await using var db = h.CreateContext();
        var request = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.IsPending);
        request.SweepRunId.ShouldBe(winner.ShouldNotBeNull().Id);
        winner!.Queued.ShouldBe(1);
        await h.SweepAsync();
        h.Queue.IsExecuting(f.TaskId).ShouldBeTrue();
        h.Queue.TryDequeue(out _).ShouldBeFalse();
        h.Queue.Release(active);
        var protectedFile = Path.Combine(f.Tree, ".antiphon", "report.md");
        await File.WriteAllTextAsync(protectedFile, "preserve");
        await h.SweepAsync();
        (await h.RunQueuedAsync()).ShouldBe(LandRunResult.Complete);
        (await TerminalReceiptAsync(h, request.Id, op)).DirectoryGone.ShouldBeFalse();
        var held = await s.RunAsync();
        (await h.OperationAsync())!.Cleanup.ShouldBe(LandCleanupStatus.Refused, "one scheduled request cannot exhaust two retries");
        held.ActionsAccepted.ShouldBe(0);
        var deferred = (await s.RowsAsync(loser.Id)).Single(c => c.EndpointId == f.EndpointId);
        deferred.Outcome.ShouldBe("Deferred");
        deferred.ReasonCode.ShouldBe("land_request_pending");
        deferred.OperationId.ShouldBe(request.Id);
        loser.Queued.ShouldBe(0);
        busy.Rejections.ShouldBe(new[] { request.Id });
        (await db.WorktreeResidueRunCandidates.SingleAsync(c => c.Outcome == "Queued")).RunId.ShouldBe(winner.Id);
        f.Residue.MaxCleanupRetries = 1;
        (await s.RunAsync()).ActionsAccepted.ShouldBe(0);
        (await h.OperationAsync())!.Cleanup.ShouldBe(LandCleanupStatus.Abandoned);
        (await File.ReadAllTextAsync(protectedFile)).ShouldBe("preserve");
    }

    [Test]
    public async Task C1033_FastPartialPublication()
    {
        await using var f = await CompletedCardCleanupFixture.CreateAsync();
        var s = new CompletedCardSchedulingFixture(f);
        var h = f.Host;
        var op = await s.PublishAsync();
        f.Residue.MaxCleanupRetries = 1;
        h.Boundary = new QueueWitness(async () =>
        {
            // The durable reader can finish even before the volatile hint.
            h.Boundary = null;
            h.Fixture.Git.BeforeCommand = (_, args) => Task.FromResult(
                args[0] == "update-ref" && args.Contains("-d") && args.Any(a => a.Contains("feat/card-task"))
                    ? new LandingGitResult(128, "", "branch_cas_failed") : null);
            await h.SweepAsync();
            (await h.RunQueuedAsync()).ShouldBe(LandRunResult.Complete);
            h.Fixture.Git.BeforeCommand = null;
        });
        var run = await s.RunAsync();
        var visit = (await s.RowsAsync(run.Id)).Single(c => c.AcceptedAt != null);
        visit.EndpointState.ShouldBe(CardWorktreeCleanupEndpointState.Partial, visit.ReasonCode);
        visit.Outcome.ShouldBe("Queued");
        run.Queued.ShouldBe(1);
        var receipt = await TerminalReceiptAsync(h, visit.LandRequestId.ShouldNotBeNull(), op);
        receipt.DirectoryGone.ShouldBeTrue();
        receipt.BranchDeleted.ShouldBeFalse();
        (await h.OperationAsync())!.Cleanup.ShouldBe(LandCleanupStatus.Refused);
        await h.SweepAsync();
        h.Queue.IsActive(f.TaskId).ShouldBeFalse();
        var capped = await s.RunAsync();
        capped.ActionsAccepted.ShouldBe(0);
        (await h.OperationAsync())!.Cleanup.ShouldBe(LandCleanupStatus.Abandoned);
        (await s.RowsAsync(capped.Id)).Single(c => c.TaskId == f.TaskId).ReasonCode.ShouldBe("cleanup_abandoned");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C1033_MirrorAfterIntent(bool loseReply)
    {
        await using var m = await CompletedCardMirrorFixture.CreateAsync(MirrorPreparation.Direct, trackPublicationChildren: false);
        await m.DiscoverAsync();
        var s = new CompletedCardSchedulingFixture(m.Card, m);
        CardWorktreeCleanupEndpoint? winner = null;
        m.AfterIntent = async ct =>
        {
            m.AfterIntent = null;
            var issued = await m.EndpointAsync();
            if (loseReply)
                m.AfterRemoval = _ => new PhoneHomeTransportException(PhoneHomeProblemTypes.ConnectionClosedInFlight, "lost reply");
            var run = await s.RunAsync(ct);
            var visit = (await s.RowsAsync(run.Id)).Single(c => c.EndpointId == m.EndpointId);
            visit.Outcome.ShouldBe(loseReply ? "Refused" : "Removed", visit.ReasonCode);
            winner = await m.EndpointAsync();
            winner.OperationId.ShouldBe(issued.OperationId.ShouldNotBeNull());
            winner.RequestDigest.ShouldBe(issued.RequestDigest.ShouldNotBeNull());
            if (loseReply)
            {
                var now = m.Clock.GetUtcNow().UtcDateTime;
                winner.NextAttemptAt.ShouldBe(now.AddTicks(-(now.Ticks % 10)) + CardWorktreeMirrorCleanupService.RetryDelay);
            }
            else winner.ImportedReceipt.ShouldNotBeNull();
            m.AfterRemoval = null;
        };
        WorktreeResidueRun loser;
        try { loser = await s.RunAsync(); }
        catch (DbUpdateConcurrencyException)
        {
            m.RemovalRequests.ShouldBe(1, "stale issuer dispatched after replay");
            throw;
        }
        m.RemovalRequests.ShouldBe(1);
        var final = await m.EndpointAsync();
        m.EnteredRemovalOperationIds.ShouldBe(new[] { winner!.OperationId!.Value });
        final.ConcurrencyToken.ShouldBe(winner.ConcurrencyToken);
        final.State.ShouldBe(winner.State);
        final.RequestDigest.ShouldBe(winner.RequestDigest);
        final.ImportedReceipt.ShouldBe(winner.ImportedReceipt);
        final.NextAttemptAt.ShouldBe(winner.NextAttemptAt);
        var row = (await s.RowsAsync(loser.Id)).Single(c => c.EndpointId == m.EndpointId);
        row.Outcome.ShouldBe("Deferred");
        row.OperationId.ShouldBe(winner.OperationId);
        row.RequestDigest.ShouldBe(winner.RequestDigest);
        row.NextAttemptAt.ShouldBe(winner.NextAttemptAt);
    }

    [Test]
    public async Task C1033_MirrorDuringSend()
    {
        await using var m = await CompletedCardMirrorFixture.CreateAsync(MirrorPreparation.Direct, trackPublicationChildren: false);
        await m.DiscoverAsync();
        var s = new CompletedCardSchedulingFixture(m.Card, m);
        WorktreeResidueRunCandidate? other = null;
        m.BeforeRemoval = async (command, ct) =>
        {
            m.BeforeRemoval = null;
            var replay = await s.RunAsync(ct);
            other = (await s.RowsAsync(replay.Id)).Single(c => c.EndpointId == m.EndpointId);
            other.OperationId.ShouldBe(command.OperationId);
            other.Outcome.ShouldBe("Deferred", other.ReasonCode);
        };
        var run = await s.RunAsync();
        (await s.RowsAsync(run.Id)).Single(c => c.EndpointId == m.EndpointId).Outcome.ShouldBe("Removed");
        m.RemovalRequests.ShouldBe(1);
        m.EnteredRemovalOperationIds.ShouldBe(new[] { other!.OperationId!.Value });
        (await m.EndpointAsync()).ImportedReceipt.ShouldNotBeNull();
    }
}
