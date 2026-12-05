using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

// All callers hold the run row lock, either from the claim UPDATE or FOR NO KEY UPDATE.
// xmin is opaque and only meaningful for equality with a version of the same iteration.
internal static class ReviewIterationClaimQuery
{
    internal sealed record IterationVersion(Guid Id, int Iteration, string Version)
    {
        internal ReviewIterationClaim Claim(Guid runId) => new(runId, Id, Iteration, Version);
    }

    internal sealed record CurrentIteration(Guid Id, int Iteration, string Version, string Status, Guid? WorkflowRevisionId)
    {
        internal ReviewIterationClaim Claim(Guid runId) => new(runId, Id, Iteration, Version);

        internal bool Owns(ReviewIterationClaim claim) =>
            Id == claim.IterationId && Iteration == claim.Iteration && Version == claim.Version;
    }

    internal static IQueryable<CurrentIteration> Current(AppDbContext db, Guid runId) =>
        db.Database.SqlQuery<CurrentIteration>($"""
            SELECT i."Id", i."Iteration", i.xmin::text AS "Version", r."Status", r."WorkflowRevisionId"
            FROM "ReviewRuns" r
            JOIN "ReviewIterations" i ON i."RunId" = r."Id"
            WHERE r."Id" = {runId}
            ORDER BY i."Iteration" DESC LIMIT 1
            """);

    internal static async Task<ReviewIterationClaim> AdvanceAsync(AppDbContext db, Guid runId, CancellationToken ct)
    {
        var versions = await db.Database.SqlQuery<IterationVersion>($"""
            UPDATE "ReviewIterations" SET "StartedAt" = "StartedAt"
            WHERE "Id" = (
                SELECT "Id" FROM "ReviewIterations" WHERE "RunId" = {runId}
                ORDER BY "Iteration" DESC LIMIT 1
            )
            RETURNING "Id", "Iteration", xmin::text AS "Version"
            """).ToListAsync(ct);
        return versions.Single().Claim(runId);
    }

    internal static Task<CurrentIteration?> ReadOwnedAsync(AppDbContext db, ReviewIterationClaim claim, bool allowApproved,
        CancellationToken ct) =>
        Owned(db, claim, allowApproved).SingleOrDefaultAsync(ct);

    private static IQueryable<CurrentIteration> Owned(AppDbContext db, ReviewIterationClaim claim, bool allowApproved) =>
        Current(db, claim.RunId)
            .Where(row => row.Id == claim.IterationId && row.Iteration == claim.Iteration && row.Version == claim.Version
                && (row.Status == nameof(ReviewRunStatus.Running) || allowApproved && row.Status == nameof(ReviewRunStatus.Approved)));

    internal sealed record ReviewerDecision(Guid? WorkflowRevisionId, Guid ParentId, string ParentKey,
        string ChildKey, string? OutputJson, AgentTask? ExistingTask);

    internal static Task<ReviewerDecision?> ReadReviewerAsync(AppDbContext db, ReviewIterationClaim claim, Guid childId,
        string groupKey, int attempt, Guid taskId, bool parking, CancellationToken ct)
    {
        var frontier = db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => n.RunId == claim.RunId && n.Iteration == claim.Iteration && n.ItemKey == null)
            .OrderByDescending(n => n.Sequence).ThenByDescending(n => n.StartedAt ?? DateTime.MaxValue).Take(1);
        return (from row in Owned(db, claim, allowApproved: false)
                from parent in frontier
                where parent.Kind == ReviewNodeKind.FanOut
                    && (parent.Status == ReviewNodeStatus.Running || !parking && parent.Status == ReviewNodeStatus.Waiting)
                from child in db.ReviewNodeExecutions.AsNoTracking()
                where child.Id == childId && child.RunId == claim.RunId && child.Iteration == claim.Iteration
                    && child.ItemKey == groupKey && child.Kind == ReviewNodeKind.Agent
                    && (child.Status == ReviewNodeStatus.Running || !parking && child.Status == ReviewNodeStatus.Waiting)
                select new ReviewerDecision(row.WorkflowRevisionId, parent.Id, parent.NodeId, child.NodeId, child.OutputJson,
                    db.AgentTasks.AsNoTracking().FirstOrDefault(t => t.Id == taskId && t.ReviewerRunId == claim.RunId
                        && t.ReviewerNodeId == childId && t.ReviewerAttempt == attempt))).SingleOrDefaultAsync(ct);
    }
}
