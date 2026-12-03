using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

internal sealed class ReviewTaskTranscriptWorkStore(AppDbContext db) : IReviewTaskTranscriptWorkStore
{
    public async Task<IReadOnlyList<ReviewTaskTranscriptWork>> ReadAsync(Guid? after, int limit,
        DateTime cutoff, bool activeOnly, CancellationToken ct)
    {
        var query = from task in db.AgentTasks.AsNoTracking()
                    join node in db.ReviewNodeExecutions.AsNoTracking() on task.ReviewerNodeId equals (Guid?)node.Id
                    join run in db.ReviewRuns.AsNoTracking() on task.ReviewerRunId equals (Guid?)run.Id
                    where node.RunId == run.Id && task.ReviewerAttempt != null
                        && (task.CompletedAt == null || (!activeOnly && task.CompletedAt >= cutoff))
                    select new { task.Id, task.Status, task.AgentSessionId, Attempt = task.ReviewerAttempt!.Value,
                        Location = new ReviewArtifactLocation(run.Id, node.Id, node.Iteration, node.StartedAt,
                            run.StartedAt, run.Subject.Repo, run.Subject.PrNumber, node.NodeId, node.ItemKey) };
        if (after is { } cursor) query = query.Where(row => row.Id.CompareTo(cursor) > 0);
        var tasks = await query.OrderBy(row => row.Id).Take(limit).ToListAsync(ct);
        if (tasks.Count == 0) return [];

        var ids = tasks.Select(task => task.Id).ToArray();
        var dispatched = await db.AgentTaskEvents.AsNoTracking().Where(evt =>
            ids.Contains(evt.AgentTaskId) && evt.AgentSessionId != null)
            .Select(evt => new { evt.AgentTaskId, SessionId = evt.AgentSessionId!.Value }).Distinct().ToListAsync(ct);
        var history = dispatched.ToLookup(row => row.AgentTaskId, row => row.SessionId);
        return tasks.Select(task =>
        {
            var sessions = history[task.Id].ToList();
            if (task.AgentSessionId is { } current && !sessions.Contains(current)) sessions.Add(current);
            return new ReviewTaskTranscriptWork(task.Id, task.Status, task.Attempt, task.Location, sessions);
        }).ToArray();
    }

    public async Task NotifyPartialAsync(ReviewTaskTranscriptWork work, string part, CancellationToken ct)
    {
        var run = work.Location.RunId;
        var node = work.Location.ExecutionId;
        ReviewOutboxCapture.Enqueue(db, run, "review.node.transcript_partial", new
        {
            id = node, taskId = work.TaskId, attempt = work.Attempt, part,
            url = $"/api/review-runs/{run}/nodes/{node}/artifacts/{part}?attempt={work.Attempt}",
        });
        await db.SaveChangesAsync(ct);
    }
}
