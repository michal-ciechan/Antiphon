using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Application.Services;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ScheduleStore(AppDbContext db) : IScheduleStore
{
    public Task<List<Schedule>> ListDueAsync(DateTime now, CancellationToken ct) =>
        db.Schedules.AsNoTracking()
            .Where(s => s.Enabled && s.NextFireAt != null && s.NextFireAt <= now)
            .OrderBy(s => s.NextFireAt)
            .ToListAsync(ct);

    public Task<Schedule?> FindDetachedAsync(Guid id, CancellationToken ct) =>
        db.Schedules.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);

    public async Task<int> ClaimAsync(Guid id, int seenCount, DateTime? seenNext, int fireNumber, DateTime? next, DateTime now, bool manual, CancellationToken ct)
    {
        var update = db.Schedules.Where(s => s.Id == id && s.FireCount == seenCount);
        if (!manual)
            update = update.Where(s => s.NextFireAt == seenNext && s.Enabled);

        return manual
            ? await update.ExecuteUpdateAsync(
                s => s.SetProperty(t => t.FireCount, fireNumber)
                      .SetProperty(t => t.LastFiredAt, now)
                      .SetProperty(t => t.UpdatedAt, now)
                      .SetProperty(t => t.ConcurrencyToken, Guid.NewGuid()),
                ct)
            : await update.ExecuteUpdateAsync(
                s => s.SetProperty(t => t.NextFireAt, next)
                      .SetProperty(t => t.FireCount, fireNumber)
                      .SetProperty(t => t.LastFiredAt, now)
                      .SetProperty(t => t.UpdatedAt, now)
                      .SetProperty(t => t.ConcurrencyToken, Guid.NewGuid()),
                ct);
    }

    public void Add(Schedule row) =>
        db.Schedules.Add(row);

    public void Add(ScheduleFire row) =>
        db.ScheduleFires.Add(row);

    public Task<Schedule?> FindTrackedAsync(Guid id, CancellationToken ct) =>
        db.Schedules.FirstOrDefaultAsync(s => s.Id == id, ct);

    public Task<Agent?> FindAgentAsync(Guid id, CancellationToken ct) =>
        db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct);

    public Task<AgentSession?> FindSessionAsync(Guid id, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);

    public Task<SessionQueuedMessage?> FindMessageAsync(Guid qid, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == qid, ct);

    public Task<Card?> FindFireCardAsync(Guid cardId, CancellationToken ct) =>
        db.Cards
            .AsNoTracking()
            .Include(c => c.BoardColumn)
            .FirstOrDefaultAsync(c => c.Id == cardId, ct);

    public Task<Card?> FindCardActionTargetAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.AsNoTracking()
            .Include(c => c.Board).ThenInclude(b => b.Columns)
            .Include(c => c.Board).ThenInclude(b => b.WorkflowDefinitions)
            .Include(c => c.BoardColumn)
            .Include(c => c.AssignedAgent)
            .FirstOrDefaultAsync(c => c.Id == cardId, ct);

    public Task<Card?> FindPreviewCardAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.AsNoTracking()
            .Include(c => c.Board).ThenInclude(b => b.WorkflowDefinitions)
            .Include(c => c.BoardColumn)
            .Include(c => c.AssignedAgent)
            .FirstOrDefaultAsync(c => c.Id == cardId, ct);

    public Task<SchedulePreviousFire?> FindPreviousTaskAsync(Guid id, int fireNumber, CancellationToken ct) =>
        db.ScheduleFires.AsNoTracking()
            .Where(f => f.ScheduleId == id && f.FireNumber < fireNumber && f.CreatedTaskId != null)
            .OrderByDescending(f => f.FireNumber)
            .Select(f => new SchedulePreviousFire(f.FireNumber, f.CreatedTaskId))
            .FirstOrDefaultAsync(ct);

    public Task<SchedulePreviousFire?> FindPreviousReviewRunAsync(Guid id, int fireNumber, CancellationToken ct) =>
        db.ScheduleFires.AsNoTracking()
            .Where(f => f.ScheduleId == id && f.FireNumber < fireNumber && f.CreatedReviewRunId != null)
            .OrderByDescending(f => f.FireNumber)
            .Select(f => new SchedulePreviousFire(f.FireNumber, f.CreatedReviewRunId))
            .FirstOrDefaultAsync(ct);

    public Task<ScheduleFire?> FindPreviousFireAsync(Guid id, int fireNumber, CancellationToken ct) =>
        db.ScheduleFires.AsNoTracking()
            .Where(f => f.ScheduleId == id && f.FireNumber < fireNumber)
            .OrderByDescending(f => f.FireNumber)
            .FirstOrDefaultAsync(ct);

    public Task<List<ScheduleCommandNotice>> ListCommandNoticesAsync(DateTime since, CancellationToken ct) =>
        db.ScheduleFires.AsNoTracking()
            .Where(f => (f.Outcome == ScheduleFireOutcome.CommandChanged || f.Outcome == ScheduleFireOutcome.CommandFailed)
                && f.SeenAt == null && f.CompletedAt != null && f.CompletedAt >= since)
            .OrderByDescending(f => f.CompletedAt)
            .Take(200)
            .Select(f => new ScheduleCommandNotice(f.ScheduleId, f.Schedule.Name, f.Schedule.CreatorLogin, f.Schedule.CommandRequestJson, f.FireNumber,
                f.Outcome, f.Detail, f.CommandRunJson, f.CompletedAt!.Value))
            .ToListAsync(ct);

    public async Task<int> FailRunningCommandsAsync(DateTime now, string detail, CancellationToken ct)
    {
        var fires = await db.ScheduleFires
            .Where(f => f.Outcome == ScheduleFireOutcome.CommandRunning)
            .ExecuteUpdateAsync(f => f.SetProperty(x => x.Outcome, ScheduleFireOutcome.CommandFailed)
                .SetProperty(x => x.Detail, detail)
                .SetProperty(x => x.CompletedAt, now), ct);
        if (fires > 0)
        {
            await db.Schedules
                .Where(s => s.LastOutcome == ScheduleFireOutcome.CommandRunning)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastOutcome, ScheduleFireOutcome.CommandFailed)
                    .SetProperty(x => x.LastOutcomeDetail, detail)
                    .SetProperty(x => x.UpdatedAt, now), ct);
        }

        return fires;
    }

    public Task<ScheduleFire?> FindFireAsync(Guid scheduleId, int fireNumber, CancellationToken ct) =>
        db.ScheduleFires
            .FirstOrDefaultAsync(f => f.ScheduleId == scheduleId && f.FireNumber == fireNumber, ct);

    public Task<List<Guid>> ListIdsAsync(CancellationToken ct) =>
        db.Schedules.AsNoTracking().Select(s => s.Id).ToListAsync(ct);

    public Task<List<Guid>> FindExtraFireIdsAsync(Guid id, int keep, CancellationToken ct) =>
        db.ScheduleFires
            .Where(f => f.ScheduleId == id)
            .OrderByDescending(f => f.FireNumber)
            .Skip(keep)
            .Select(f => f.Id)
            .ToListAsync(ct);

    public Task<int> DeleteFiresAsync(List<Guid> extra, CancellationToken ct) =>
        db.ScheduleFires.Where(f => extra.Contains(f.Id)).ExecuteDeleteAsync(ct);

    public Task<List<Schedule>> ListAsync(Guid? agentId, Guid? cardId, Guid? boardId, bool? enabled, CancellationToken ct)
    {
        var query = db.Schedules.AsNoTracking()
            .Include(s => s.Agent)
            .Include(s => s.Card)
            .AsQueryable();
        if (agentId is Guid a)
            query = query.Where(s => s.AgentId == a);
        if (cardId is Guid c)
            query = query.Where(s => s.CardId == c);
        if (boardId is Guid b)
            query = query.Where(s => s.Card != null && s.Card.BoardId == b);
        if (enabled is bool e)
            query = query.Where(s => s.Enabled == e);

        return query.OrderBy(s => s.NextFireAt).ThenBy(s => s.Name).ToListAsync(ct);
    }

    public Task<Schedule?> FindWithTargetsAsync(Guid id, CancellationToken ct) =>
        db.Schedules.AsNoTracking()
            .Include(s => s.Agent)
            .Include(s => s.Card)
            .FirstOrDefaultAsync(s => s.Id == id, ct);

    public Task<List<ScheduleFire>> ListRecentFiresAsync(Guid id, CancellationToken ct) =>
        db.ScheduleFires.AsNoTracking()
            .Where(f => f.ScheduleId == id)
            .OrderByDescending(f => f.FireNumber)
            .Take(10)
            .ToListAsync(ct);

    public Task<ScheduleTargets?> FindTargetsAsync(Guid id, CancellationToken ct) =>
        db.Schedules.AsNoTracking()
            .Where(s => s.Id == id)
            .Select(s => new ScheduleTargets(s.Id, s.AgentId, s.CardId))
            .FirstOrDefaultAsync(ct);

    public Task<int> DeleteAsync(Guid id, CancellationToken ct) =>
        db.Schedules.Where(s => s.Id == id).ExecuteDeleteAsync(ct);

    public Task ReloadAsync(Schedule row, CancellationToken ct) =>
        db.Entry(row).ReloadAsync(ct);

    public Task<AgentKind?> FindAgentKindAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.Id == agentId)
            .Select(a => (AgentKind?)a.Kind)
            .FirstOrDefaultAsync(ct);

    public Task<bool> IsKeepSixAsync(Guid id, CancellationToken ct) =>
        db.KeepSixOrchestrators.AsNoTracking().AnyAsync(o => o.AgentId == id, ct);

    public Task<int> CountActiveBoardSessionsAsync(Guid boardId, SessionStatus[] activeStatuses, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .CountAsync(
                    s => s.CardId != null
                        && activeStatuses.Contains(s.Status)
                        && db.Cards.Any(c => c.Id == s.CardId && c.BoardId == boardId),
                    ct);

    public Task<ModelAvailabilityHold?> FindActiveHoldAsync(AgentKind k, DateTime now, CancellationToken ct) =>
        db.ModelAvailabilityHolds.AsNoTracking()
            .Where(h => h.Kind == k && h.ClearedAt == null
                        && (h.DisabledUntil == null || h.DisabledUntil > now))
            .OrderByDescending(h => h.HitAt)
            .FirstOrDefaultAsync(ct);

    // Preserve the existing fallback diagnostics label for the schedule fire call site.
    public async Task<bool> IsSessionWorkingAsync(Guid id, CancellationToken ct) =>
        (await TranscriptWorkingStateQuery.ReadAsync(db, [id], ct, "scheduleservice.firecoreasync"))[id];

    public Task<Agent> ResolveStandingAgentAsync(string reference, string field, CancellationToken ct) =>
        StandingAgentResolver.ResolveAsync(db, reference, field, ct);

    // ---- GitHub #185 ----

    // Transcript kinds that are queue and turn bookkeeping, not work (TranscriptWorkingStateQuery.ActivityPredicate's list).
    private static readonly string[] Bookkeeping =
        ["TurnEnd", "TurnTitle", "SessionRestartBoundary", "QueuedUserPrompt", "QueueEnqueue", "QueueDequeue", "QueueRemove", "CompactBoundary"];

    private static readonly AgentTaskStatus[] TerminalTask = [AgentTaskStatus.Succeeded, AgentTaskStatus.Failed, AgentTaskStatus.Canceled];

    public Task<List<Schedule>> ListEventSchedulesAsync(IReadOnlyCollection<ScheduleTriggerEvent> kinds, CancellationToken ct)
    {
        var wanted = kinds.Select(k => (ScheduleTriggerEvent?)k).ToList();
        return db.Schedules.AsNoTracking()
            .Where(s => s.Enabled && s.Repeat == ScheduleRepeat.Event && wanted.Contains(s.TriggerEvent))
            .ToListAsync(ct);
    }

    public Task<int> ArmAsync(Guid id, DateTime now, string eventJson, CancellationToken ct) =>
        db.Schedules.Where(s => s.Id == id && s.Enabled && s.Repeat == ScheduleRepeat.Event)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.NextFireAt, now)
                .SetProperty(t => t.PendingEventJson, eventJson)
                .SetProperty(t => t.UpdatedAt, now), ct);

    public Task<bool> HadActivitySinceAsync(Guid sessionId, DateTime since, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .AnyAsync(e => e.AgentSessionId == sessionId && (e.Timestamp ?? e.CreatedAt) > since && !Bookkeeping.Contains(e.Kind), ct);

    public Task<DateTime?> FindPreviousClaimedAtAsync(Guid id, int fireNumber, CancellationToken ct) =>
        db.ScheduleFires.AsNoTracking()
            .Where(f => f.ScheduleId == id && f.FireNumber < fireNumber)
            .OrderByDescending(f => f.FireNumber)
            .Select(f => (DateTime?)f.ClaimedAt)
            .FirstOrDefaultAsync(ct);

    public Task<SchedulePreviousFire?> FindPreviousMessageAsync(Guid id, int fireNumber, CancellationToken ct) =>
        db.ScheduleFires.AsNoTracking()
            .Where(f => f.ScheduleId == id && f.FireNumber < fireNumber && f.QueuedMessageId != null)
            .OrderByDescending(f => f.FireNumber)
            .Select(f => new SchedulePreviousFire(f.FireNumber, f.QueuedMessageId))
            .FirstOrDefaultAsync(ct);

    public Task<bool> IsMessagePendingAsync(Guid messageId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking().AnyAsync(m => m.Id == messageId && m.Status == QueuedMessageStatus.Pending, ct);

    public async Task<List<ScheduleCreatorEnd>> ListEndedCreatorsAsync(DateTime now, CancellationToken ct)
    {
        var tasks = await (
                from s in db.Schedules.AsNoTracking()
                where s.Enabled && s.CreatorEndedAt == null && s.CreatorTaskId != null
                join t in db.AgentTasks.AsNoTracking() on s.CreatorTaskId equals t.Id
                where TerminalTask.Contains(t.Status)
                select new { s.Id, s.OnCreatorEnd, TaskId = t.Id, t.Status, t.ParentTaskId, t.ParentSessionId })
            .ToListAsync(ct);
        var keys = await (
                from s in db.Schedules.AsNoTracking()
                where s.Enabled && s.CreatorEndedAt == null && s.CreatorByoaKeyId != null
                join k in db.ByoaKeys.AsNoTracking() on s.CreatorByoaKeyId equals k.Id
                where k.RevokedAt != null || (k.ExpiresAt != null && k.ExpiresAt <= now)
                select new { s.Id, s.OnCreatorEnd, k.Name, k.OwnerLogin, Revoked = k.RevokedAt != null })
            .ToListAsync(ct);
        return tasks.Select(t => new ScheduleCreatorEnd(t.Id, ScheduleCreatorKind.Task, t.OnCreatorEnd,
                $"creating task {t.TaskId:D} finished ({t.Status})", t.ParentTaskId, t.ParentSessionId, null))
            .Concat(keys.Select(k => new ScheduleCreatorEnd(k.Id, ScheduleCreatorKind.ByoaKey, k.OnCreatorEnd,
                $"creating BYOA key '{k.Name}' {(k.Revoked ? "was revoked" : "expired")}", null, null, k.OwnerLogin)))
            .ToList();
    }

    public async Task<Agent?> FindAgentBySessionAsync(Guid sessionId, CancellationToken ct)
    {
        var text = sessionId.ToString("D");
        var agent = await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.PersistentSessionId == text, ct);
        if (agent is not null)
            return agent;
        var standing = await db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => s.StandingAgentId).FirstOrDefaultAsync(ct);
        return standing is Guid id ? await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct) : null;
    }

    public async Task<HashSet<Guid>> ListDelegateAgentIdsAsync(Guid? taskId, Guid? sessionId, CancellationToken ct)
    {
        if (taskId is null && sessionId is null)
            return [];
        var sessions = await db.AgentTasks.AsNoTracking()
            .Where(t => (taskId != null && t.ParentTaskId == taskId) || (sessionId != null && t.ParentSessionId == sessionId))
            .Where(t => !TerminalTask.Contains(t.Status) && t.AgentSessionId != null)
            .Select(t => t.AgentSessionId!.Value)
            .ToListAsync(ct);
        if (sessions.Count == 0)
            return [];
        var texts = sessions.Select(s => s.ToString("D")).ToList();
        var agents = await db.Agents.AsNoTracking()
            .Where(a => a.PersistentSessionId != null && texts.Contains(a.PersistentSessionId))
            .Select(a => a.Id)
            .ToListAsync(ct);
        var standing = await db.AgentSessions.AsNoTracking()
            .Where(s => sessions.Contains(s.Id) && s.StandingAgentId != null)
            .Select(s => s.StandingAgentId!.Value)
            .ToListAsync(ct);
        return agents.Concat(standing).ToHashSet();
    }
}
