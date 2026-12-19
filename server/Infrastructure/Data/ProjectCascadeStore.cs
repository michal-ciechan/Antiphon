using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ProjectCascadeStore(AppDbContext db) : IProjectCascadeStore
{
    /// <summary>Card states that no longer represent outstanding work.</summary>
    private static readonly CardStatus[] SettledStatuses = [CardStatus.Done, CardStatus.Canceled];

    public async Task<ProjectImpactCounts> MeasureAsync(Guid projectId, CancellationToken ct)
    {
        var boardIds = await db.Boards
            .Where(b => b.ProjectId == projectId)
            .Select(b => b.Id)
            .ToListAsync(ct);

        var cards = db.Cards.Where(c => boardIds.Contains(c.BoardId));
        var cardCount = await cards.CountAsync(ct);
        var openCardCount = await cards.CountAsync(c => !SettledStatuses.Contains(c.Status), ct);

        var cardIds = await cards.Select(c => c.Id).ToListAsync(ct);
        var runningSessionCount = await db.AgentSessions
            .CountAsync(
                s => s.CardId != null
                    && cardIds.Contains(s.CardId.Value)
                    && (s.Status == SessionStatus.Running || s.Status == SessionStatus.Starting),
                ct);

        // Agents survive the delete — they are only unpinned from the board/card. Counted so the
        // dialog can say so rather than leaving the user to guess.
        var agentCount = await db.Agents
            .CountAsync(
                a => (a.BoardId != null && boardIds.Contains(a.BoardId.Value))
                    || (a.CurrentCardId != null && cardIds.Contains(a.CurrentCardId.Value)),
                ct);

        var workflowCount = await db.Workflows.CountAsync(w => w.ProjectId == projectId, ct);

        return new ProjectImpactCounts(
            boardIds.Count, cardCount, openCardCount, runningSessionCount, agentCount, workflowCount);
    }

    public Task<List<Guid>> ReadCardIdsAsync(IReadOnlyList<Guid> boardIds, CancellationToken ct) =>
        db.Cards
            .Where(c => boardIds.Contains(c.BoardId))
            .Select(c => c.Id)
            .ToListAsync(ct);

    // The audit can live here while its destination session survives elsewhere. Removing
    // a holding nudge would release that session's composer without an audited release.
    // Lock the existing rows, including None, against delivery claims. Concurrent inserts
    // are checked separately through DELETE RETURNING. The caller retains the locks.
    public Task<List<ExpectationNudge>> LockAuditNudgesAsync(List<Guid> cardIds, CancellationToken ct) =>
        db.ExpectationNudges.FromSql($"""
            SELECT n.* FROM "ExpectationNudges" AS n
            INNER JOIN "CardComments" AS c ON c."Id" = n."AuditCommentId"
            WHERE c."CardId" = ANY({cardIds.ToArray()})
            ORDER BY n."Id"
            FOR UPDATE OF n
            """).AsNoTracking().ToListAsync(ct);

    public Task<Dictionary<Guid, DateTime>> ReadSessionGenerationsAsync(Guid[] sessionIds, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => sessionIds.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, s => s.StartedAt, ct);

    public Task<List<Guid>> ReadRunIdsAsync(List<Guid> cardIds, CancellationToken ct) =>
        db.CardWorkflowRuns
            .Where(r => cardIds.Contains(r.CardId))
            .Select(r => r.Id)
            .ToListAsync(ct);

    public Task<List<Guid>> ReadAttemptIdsAsync(List<Guid> cardIds, CancellationToken ct) =>
        db.RunAttempts
            .Where(a => cardIds.Contains(a.CardId))
            .Select(a => a.Id)
            .ToListAsync(ct);

    public Task DetachCardsAsync(List<Guid> cardIds, CancellationToken ct) =>
        db.Cards
            .Where(c => cardIds.Contains(c.Id))
            .ExecuteUpdateAsync(u => u
                .SetProperty(c => c.OwnerSessionId, (Guid?)null)
                .SetProperty(c => c.CurrentWorktreeId, (Guid?)null)
                .SetProperty(c => c.AssignedAgentId, (Guid?)null)
                .SetProperty(c => c.AgentQueuePosition, (int?)null)
                .SetProperty(c => c.ActiveWorkflowRunId, (Guid?)null), ct);

    public Task ClearRunStagesAsync(List<Guid> runIds, CancellationToken ct) =>
        db.CardWorkflowRuns
            .Where(r => runIds.Contains(r.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.CurrentStageId, (Guid?)null), ct);

    public Task UnpinAgentsAsync(IReadOnlyList<Guid> boardIds, List<Guid> cardIds, CancellationToken ct) =>
        db.Agents
            .Where(a => (a.BoardId != null && boardIds.Contains(a.BoardId.Value))
                || (a.CurrentCardId != null && cardIds.Contains(a.CurrentCardId.Value)))
            .ExecuteUpdateAsync(u => u
                .SetProperty(a => a.BoardId, (Guid?)null)
                .SetProperty(a => a.CurrentCardId, (Guid?)null), ct);

    public Task DeleteBoardPipelineEvidenceAsync(IReadOnlyList<Guid> boardIds, List<Guid> cardIds, CancellationToken ct) =>
        DeletePipelineEvidenceAsync(
            db.PipelineHandoffActions.Where(a => a.CardId != null && cardIds.Contains(a.CardId.Value)),
            db.ReviewEvidenceCorrections.Where(c => (c.CardId != null && cardIds.Contains(c.CardId.Value))
                || (c.BoardId != null && boardIds.Contains(c.BoardId.Value))),
            db.CardCompletionAcceptances.Where(a => cardIds.Contains(a.CardId) || boardIds.Contains(a.BoardId)), ct);

    public async Task DeleteCardLeavesAsync(List<Guid> cardIds, List<Guid> runIds, List<Guid> attemptIds, CancellationToken ct)
    {
        await db.CardWorkflowStages.Where(s => runIds.Contains(s.CardWorkflowRunId)).ExecuteDeleteAsync(ct);
        await db.CardWorkflowRuns.Where(r => runIds.Contains(r.Id)).ExecuteDeleteAsync(ct);
        await db.TokenUsages.Where(t => attemptIds.Contains(t.RunAttemptId)).ExecuteDeleteAsync(ct);
        await db.RunAttempts.Where(a => attemptIds.Contains(a.Id)).ExecuteDeleteAsync(ct);
        await db.RetrySchedules.Where(r => cardIds.Contains(r.CardId)).ExecuteDeleteAsync(ct);
        await db.ExternalIssueRefs.Where(r => cardIds.Contains(r.CardId)).ExecuteDeleteAsync(ct);
        // A Done move leaves a worktree-cleanup generation (CARD-1017) whose FKs to the card
        // and its Done revision are Restrict, as are its targets' and endpoints' FKs up the
        // chain — so leaf-first, before the cards (and the revisions they cascade to) go.
        // The tasks the targets name survive: their card FK is SetNull.
        await db.CardWorktreeCleanupEndpoints
            .Where(e => cardIds.Contains(e.Target.Cleanup.CardId))
            .ExecuteDeleteAsync(ct);
        await db.CardWorktreeCleanupTargets
            .Where(t => cardIds.Contains(t.Cleanup.CardId))
            .ExecuteDeleteAsync(ct);
        await db.CardWorktreeCleanups.Where(c => cardIds.Contains(c.CardId)).ExecuteDeleteAsync(ct);
    }

    // Watchdog audits restrict comment deletion. Select through the actual comment FK:
    // the nudge's destination session can belong to another board or project.
    // READ COMMITTED admits nudges inserted after the first check. Inspect the rows
    // actually removed, under the DELETE's row locks, rather than another SELECT with
    // its own insertion window.
    public Task<List<ExpectationNudge>> DeleteAuditNudgesAsync(List<Guid> cardIds, CancellationToken ct) =>
        db.ExpectationNudges.FromSql($"""
            DELETE FROM "ExpectationNudges" AS n
            USING "CardComments" AS c
            WHERE c."Id" = n."AuditCommentId" AND c."CardId" = ANY({cardIds.ToArray()})
            RETURNING n.*
            """).AsNoTracking().ToListAsync(ct);

    public async Task DeleteCardSessionsAndCardsAsync(List<Guid> cardIds, CancellationToken ct)
    {
        // Decision answers restrict session deletion even when their task survives elsewhere.
        // Both leaf deletes share the caller's transaction with the parent deletes below.
        var sessionIds = db.AgentSessions
            .Where(s => s.CardId != null && cardIds.Contains(s.CardId.Value)).Select(s => s.Id);
        await db.AgentTaskDecisionQuestions
            .Where(q => sessionIds.Contains(q.AgentSessionId)).ExecuteDeleteAsync(ct);
        // Transcript entries and queued messages have a real ON DELETE CASCADE from the
        // session, so the database clears them as these rows go.
        await db.AgentSessions
            .Where(s => s.CardId != null && cardIds.Contains(s.CardId.Value))
            .ExecuteDeleteAsync(ct);
        await db.Worktrees.Where(w => cardIds.Contains(w.CardId)).ExecuteDeleteAsync(ct);
        await db.Cards.Where(c => cardIds.Contains(c.Id)).ExecuteDeleteAsync(ct);
    }

    public async Task DeleteBoardRowsAsync(IReadOnlyList<Guid> boardIds, CancellationToken ct)
    {
        await db.BoardWorkflowDefinitions.Where(d => boardIds.Contains(d.BoardId)).ExecuteDeleteAsync(ct);
        await db.BoardColumns.Where(c => boardIds.Contains(c.BoardId)).ExecuteDeleteAsync(ct);
        await db.Boards.Where(b => boardIds.Contains(b.Id)).ExecuteDeleteAsync(ct);
    }

    // CARD-2315: revoke, audit, then detach, as separate statements in that order. The detach touches only revoked
    // rows, so a grant issued for the board after the revoke keeps its scope and the Restrict FK refuses the delete.
    public async Task<int> RevokeBoardCapabilitiesAsync(IReadOnlyList<Guid> boardIds, DateTime now, CancellationToken ct)
    {
        var ids = boardIds.ToArray();
        var revoked = await db.DelegationCapabilities.FromSql($"""
            UPDATE "DelegationCapabilities" SET "RevokedAt" = {now}
            WHERE "RevokedAt" IS NULL AND "BoardId" = ANY({ids})
            RETURNING *
            """).AsNoTracking().ToListAsync(ct);
        await AddRevokedEventsAsync(revoked, now, "board-deleted", ct);
        await db.DelegationCapabilities
            .Where(c => c.BoardId != null && ids.Contains(c.BoardId.Value) && c.RevokedAt != null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.BoardId, (Guid?)null), ct);
        return revoked.Count;
    }

    public async Task<int> RevokeProjectCapabilitiesAsync(Guid projectId, DateTime now, CancellationToken ct)
    {
        var revoked = await db.DelegationCapabilities.FromSql($"""
            UPDATE "DelegationCapabilities" SET "RevokedAt" = {now}
            WHERE "RevokedAt" IS NULL AND "ProjectId" = {projectId}
            RETURNING *
            """).AsNoTracking().ToListAsync(ct);
        await AddRevokedEventsAsync(revoked, now, "project-deleted", ct);
        await db.DelegationCapabilities
            .Where(c => c.ProjectId == projectId && c.RevokedAt != null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ProjectId, (Guid?)null), ct);
        return revoked.Count;
    }

    // Plain INSERTs: the cascade saves no tracked changes. The detail keeps the scope the RETURNING row still carried.
    private async Task AddRevokedEventsAsync(List<DelegationCapability> revoked, DateTime now, string reason, CancellationToken ct)
    {
        foreach (var row in revoked)
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "DelegationCapabilityEvents" ("Id", "CapabilityId", "Type", "Detail", "At")
                VALUES ({Guid.NewGuid()}, {row.Id}, {(int)DelegationCapabilityEventType.Revoked},
                    {DelegationCapabilityEventDetail.For(row, reason)}, {now})
                """, ct);
        }
    }

    public Task DeleteProjectPipelineEvidenceAsync(Guid projectId, CancellationToken ct) =>
        DeletePipelineEvidenceAsync(
            db.PipelineHandoffActions.Where(a => a.ProjectId == projectId),
            db.ReviewEvidenceCorrections.Where(c => c.ProjectId == projectId),
            db.CardCompletionAcceptances.Where(a => a.ProjectId == projectId), ct);

    private async Task DeletePipelineEvidenceAsync(
        IQueryable<PipelineHandoffAction> actions, IQueryable<ReviewEvidenceCorrection> corrections,
        IQueryable<CardCompletionAcceptance> acceptances, CancellationToken ct)
    {
        // Scope IDs are logical references, so the database cannot cascade these rows.
        // The two internal Restrict FKs require leaf-first deletion. Task history survives.
        await db.PipelineHandoffObservations.Where(o => actions.Select(a => a.Id).Contains(o.ActionId))
            .ExecuteDeleteAsync(ct);
        await actions.ExecuteDeleteAsync(ct);
        await db.CardCompletionReceipts.Where(r => acceptances.Select(a => a.Id).Contains(r.AcceptanceId))
            .ExecuteDeleteAsync(ct);
        await acceptances.ExecuteDeleteAsync(ct);
        await corrections.ExecuteDeleteAsync(ct);
    }
}
