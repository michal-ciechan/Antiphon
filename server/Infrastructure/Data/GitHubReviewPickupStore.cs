using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class GitHubReviewPickupStore(AppDbContext db) : IGitHubReviewPickupStore
{
    public async Task<bool> InsertAsync(GitHubReviewPickup p, CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "GitHubReviewPickups"
                ("Repository", "IssueNumber", "EventId", "BoardId", "EnabledAtUtc", "EventAtUtc", "ActorId", "Disposition")
            VALUES ({p.Repository}, {p.IssueNumber}, {p.EventId}, {p.BoardId}, {p.EnabledAtUtc}, {p.EventAtUtc},
                    {p.ActorId}, {(int)p.Disposition})
            ON CONFLICT DO NOTHING
            """, ct) == 1;

    public Task<GitHubReviewPickup?> FindAsync(GitHubReviewPickup key, CancellationToken ct) =>
        db.GitHubReviewPickups.AsNoTracking().SingleOrDefaultAsync(p => p.Repository == key.Repository
            && p.IssueNumber == key.IssueNumber && p.EventId == key.EventId, ct);

    public Task<GitHubReviewPickup?> ForTaskAsync(Guid id, CancellationToken ct) =>
        db.GitHubReviewPickups.AsNoTracking().SingleOrDefaultAsync(p => p.TaskId == id, ct);

    public Task<List<Guid>> AdmittedAsync(CancellationToken ct) =>
        db.GitHubReviewPickups.AsNoTracking().Where(p => p.Disposition == ReviewPickupDisposition.Admitted)
            .Select(p => p.TaskId!.Value).ToListAsync(ct);

    public Task<GitHubReviewPickup?> ForDrainAsync(Guid id, CancellationToken ct) =>
        db.GitHubReviewPickups.SingleOrDefaultAsync(p => p.TaskId == id && p.Disposition == ReviewPickupDisposition.Admitted, ct);

    public Task<AgentTask?> SessionTaskAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.SingleOrDefaultAsync(t => t.AgentSessionId == sessionId, ct);

    public Task<SessionQueuedMessage?> BriefAsync(Guid taskId, Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages.SingleOrDefaultAsync(m => m.ExecutionTaskId == taskId
            && m.AgentSessionId == sessionId && m.Origin == QueuedMessageOrigin.Delegation, ct);

    public Task<AgentTask> TaskAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.SingleAsync(t => t.Id == id, ct);

    public async Task<(string Name, string Sha)?> ProductionReleaseAsync(string repository, CancellationToken ct)
    {
        var targets = await db.Set<DeployEnvironment>()
            .Where(e => e.Host == ReviewHost.GitHub && e.Repo.ToLower() == repository
                && e.Declared && e.Production && e.Kind == DeployEnvironment.KindDeploy)
            .Select(e => e.Id).Take(2).ToListAsync(ct);
        if (targets is not [var target])
            return null;

        // Never fall back to a past success across a failure, pending deployment or ordering tie.
        var recent = await db.Set<Deployment>().Where(d => d.EnvironmentId == target)
            .OrderByDescending(d => d.CreatedAt)
            .Select(d => new { d.CreatedAt, d.FinishedAt, d.Status, d.Release, d.Sha })
            .Take(2).ToListAsync(ct);
        if (recent is not [{ Status: Deployment.Succeeded, FinishedAt: not null, Release: { } name } latest, ..]
            || recent.Count == 2 && recent[1].CreatedAt == latest.CreatedAt)
            return null;
        return (name, latest.Sha);
    }

    public Task<Card?> LinkedAsync(GitHubReviewPickup key, CancellationToken ct)
    {
        var external = $"{key.Repository}#{key.IssueNumber}";
        return db.Cards.AsNoTracking().Include(c => c.BoardColumn).SingleOrDefaultAsync(
            c => c.ExternalIssueRef != null && c.ExternalIssueRef.TrackerKind == TrackerKind.GitHubIssues
                && c.ExternalIssueRef.ExternalId == external, ct);
    }

    public async Task<bool> StageAsync(GitHubReviewPickup key, Guid workflow, AgentTask task, DateTime now,
        GitHubReviewPickupSettings limits, CancellationToken ct)
    {
        var pending = await db.GitHubReviewPickups.SingleOrDefaultAsync(p => p.Repository == key.Repository
            && p.IssueNumber == key.IssueNumber && p.EventId == key.EventId && p.BoardId == key.BoardId
            && p.EnabledAtUtc == key.EnabledAtUtc && p.ActorId == key.ActorId && p.EventAtUtc == key.EventAtUtc
            && p.Disposition == ReviewPickupDisposition.Pending && p.TaskId == null, ct);
        if (pending == null || !await db.BoardWorkflowDefinitions.AnyAsync(w => w.Id == workflow && w.IsActive
                && w.BoardId == key.BoardId && w.Board.ArchivedAt == null && w.Board.ProjectId == task.ProjectId
                && w.Board.ReviewPickupEnabledAtUtc == key.EnabledAtUtc, ct))
            return false;
        var linked = await LinkedAsync(key, ct);
        if (linked == null || linked.Id != task.CardId || linked.BoardId != key.BoardId
            || linked.ArchivedAt != null || linked.BoardColumn.IsTerminal || linked.Status is CardStatus.Done or CardStatus.Canceled)
            return false;
        var active = from p in db.GitHubReviewPickups
                     join t in db.AgentTasks on p.TaskId equals t.Id
                     where t.Status == AgentTaskStatus.Queued || t.Status == AgentTaskStatus.Dispatched
                        || t.Status == AgentTaskStatus.Working || t.Status == AgentTaskStatus.Blocked
                     select p;
        var day = now.Date;
        var until = day.AddDays(1);
        if (await active.CountAsync(ct) >= limits.MaxInFlight
            || await db.GitHubReviewPickups.CountAsync(p => p.AdmittedAtUtc >= day && p.AdmittedAtUtc < until, ct)
                >= limits.MaxPerUtcDay)
            return false;
        pending.TaskId = task.Id;
        pending.CardId = task.CardId;
        pending.AdmittedAtUtc = now;
        pending.Disposition = ReviewPickupDisposition.Admitted;
        return true;
    }
}
