using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2720: a land resolver child's settlement supersedes its owner's NeedsResolution request in the settlement's
/// own save, and only then releases the owner's delegate and publishes the owner (CARD-0319 "persist before
/// release"). A failed save must leave the owner Blocked with its session alive; a later pass settles once.
/// </summary>
public partial class AgentTaskReplyIntegrationTests
{
    [Test]
    [Timeout(120_000)]
    public async Task C2720_failed_settlement_save_keeps_the_owner_session_alive_and_the_owner_blocked()
    {
        using var repo = new ScratchGitRepo("antiphon-c2720-failed-save");
        await repo.CommitFileAsync("shared.md", "base\n");
        await repo.AddBareOriginAsync();
        var reviewed = await CommitReviewedOwnerBranchAsync(repo, "work.md", "reviewed work\n");
        var (ownerId, requestId) = await SeedLandChildOwnerAsync(repo, reviewed, "c2720-failed-save");
        var ownerAgent = await SeedAgentAsync(repo.Path, "c2720-owner-" + ownerId.ToString("N")[..8]);
        var ownerSession = await SeedSessionAsync(repo.Path);
        await using (var db = CreateContext())
        {
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == ownerId);
            owner.AgentId = ownerAgent;
            owner.AgentSessionId = ownerSession;
            await db.SaveChangesAsync();
        }
        var failSave = new FailOwnerSupersessionSaveOnce(ownerId);
        // Each pass in its own scope: the refused save's tracker must not be replayed.
        var factory = new TestScopeFactory(repo.WorktreeRoot, saveInterceptor: failSave, freshScopes: true);
        var parentSession = await SeedSessionAsync(repo.Path);
        var child = await SeedLandChildAsync(factory, repo, ownerId, reviewed, parentSession);
        (await ScratchGitRepo.GitInAsync(child.Task.WorktreePath!, "push", "origin", $"{reviewed}:refs/heads/master")).Ok
            .ShouldBeTrue();
        await SeedTurnAsync(child.SessionId, DelegationReportFormatter.TaskMarker(child.Task.Id),
            "Merged the reviewed tip and pushed master.");
        var service = CreateService(factory);

        await service.OnTurnEndAsync(child.SessionId, CancellationToken.None);

        failSave.Failures.ShouldBe(1, "the settlement save carrying the supersession must have failed once");
        factory.Stopper.Killed.ShouldNotContain(ownerSession, "a failed save must not end the owner's session");
        await using (var db = CreateContext())
        {
            (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == ownerSession)).Status
                .ShouldBe(SessionStatus.Running, "the owner's session stays alive");
            (await db.Agents.AsNoTracking().AnyAsync(a => a.Id == ownerAgent)).ShouldBeTrue("the owner's delegate stays");
            (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == ownerId)).Status
                .ShouldBe(AgentTaskStatus.Blocked, "the owner stays Blocked");
            var request = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == requestId);
            request.State.ShouldBe(LandRequestState.NeedsResolution);
            request.IsPending.ShouldBeTrue();
        }

        // A later pass saves first, then releases the owner's delegate.
        await service.OnTurnEndAsync(child.SessionId, CancellationToken.None);

        failSave.Failures.ShouldBe(1);
        await AssertSupersededAsync(new ContainmentArrangement(ownerId, requestId, child.Task.Id, reviewed), "later pass");
        factory.Stopper.Killed.Count(s => s == ownerSession).ShouldBe(1, "the owner's delegate is released once, after the save");
        await using (var db = CreateContext())
        {
            (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == child.Task.Id)).Status
                .ShouldBe(AgentTaskStatus.Succeeded);
            (await db.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == parentSession))
                .ShouldBe(1, "one note to the caller");
        }
    }

    /// <summary>CARD-2720 (small): a ceiling decision holds the settle lock, so the in-flight skip names it.</summary>
    [Test]
    public async Task C2720_ceiling_settlement_records_its_settle_lock_holder()
    {
        var service = CreateService();
        var sessionId = Guid.NewGuid();

        var holder = await service.WithSessionSettlementAsync(sessionId,
            () => Task.FromResult(service.DescribeSettleHolder(sessionId)), CancellationToken.None);

        holder.ShouldNotBeNull("a ceiling decision is a live settle-lock holder");
        holder.ShouldStartWith("ceiling");
        service.DescribeSettleHolder(sessionId).ShouldBeNull("the holder is cleared with the lock");
    }

    /// <summary>Fails the first save that adds the owner's Merged event, like a lost connection at commit.</summary>
    private sealed class FailOwnerSupersessionSaveOnce(Guid ownerId) : SaveChangesInterceptor
    {
        public int Failures;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (Failures == 0 && eventData.Context!.ChangeTracker.Entries<AgentTaskEvent>().Any(e =>
                    e.State == EntityState.Added && e.Entity.AgentTaskId == ownerId
                    && e.Entity.Type == AgentTaskEventType.Merged))
            {
                Failures++;
                throw new InvalidOperationException("CARD-2720 fixture: the settlement save failed");
            }
            return base.SavingChangesAsync(eventData, result, ct);
        }
    }
}
