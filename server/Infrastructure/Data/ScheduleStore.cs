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
            .Where(s => s.Enabled && s.NextFireAt != null && s.NextFireAt <= now
                && !s.Fires.Any(f => f.Outcome == ScheduleFireOutcome.DeferredForDisk
                    || (f.Outcome == ScheduleFireOutcome.Claimed && f.CompletedAt != null)))
            .OrderBy(s => s.NextFireAt)
            .ToListAsync(ct);

    public Task<List<ScheduleFire>> ListDiskRetriesAsync(DateTime deferredBefore, DateTime staleBefore, CancellationToken ct) =>
        db.ScheduleFires.AsNoTracking()
            .Where(f => f.Schedule.Enabled
                && ((f.Outcome == ScheduleFireOutcome.DeferredForDisk && f.CompletedAt <= deferredBefore)
                    || (f.Outcome == ScheduleFireOutcome.Claimed && f.CompletedAt <= staleBefore && f.ClaimedAt <= staleBefore)))
            .OrderBy(f => f.CompletedAt)
            .ToListAsync(ct);

    public async Task<bool> TryClaimDiskRetryAsync(ScheduleFire observed, DateTime leaseAt, CancellationToken ct)
    {
        var updated = await db.ScheduleFires.Where(f => f.Id == observed.Id && f.Outcome == observed.Outcome
                && f.CompletedAt == observed.CompletedAt && f.ClaimedAt == observed.ClaimedAt && f.Schedule.Enabled)
            .ExecuteUpdateAsync(update => update
                .SetProperty(f => f.Outcome, ScheduleFireOutcome.Claimed)
                .SetProperty(f => f.ClaimedAt, leaseAt), ct);
        if (updated == 0)
            return false;
        var tracked = db.ScheduleFires.Local.FirstOrDefault(f => f.Id == observed.Id);
        if (tracked is not null)
            db.Entry(tracked).State = EntityState.Detached;
        return true;
    }

    // The conditional update locks this lease until the outcome and schedule summary commit.
    public async Task<bool> LockDiskRetryAsync(Guid scheduleId, int number, DateTime leaseAt, CancellationToken ct) =>
        await db.ScheduleFires.Where(f => f.ScheduleId == scheduleId && f.FireNumber == number
                && f.Outcome == ScheduleFireOutcome.Claimed && f.ClaimedAt == leaseAt)
            .ExecuteUpdateAsync(update => update.SetProperty(f => f.ClaimedAt, leaseAt), ct) == 1;

    public Task<Schedule?> FindDetachedAsync(Guid id, CancellationToken ct) =>
        db.Schedules.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);

    public async Task<int> ClaimAsync(Guid id, int seenCount, DateTime? seenNext, int fireNumber, DateTime? next, DateTime now, bool manual, CancellationToken ct)
    {
        var update = db.Schedules.Where(s => s.Id == id && s.FireCount == seenCount);
        if (!manual)
            update = update.Where(s => s.NextFireAt == seenNext && s.Enabled
                && !s.Fires.Any(f => f.Outcome == ScheduleFireOutcome.DeferredForDisk
                    || (f.Outcome == ScheduleFireOutcome.Claimed && f.CompletedAt != null)));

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

    public Task<ScheduleFire?> FindFireAsync(Guid scheduleId, int fireNumber, CancellationToken ct) =>
        db.ScheduleFires
            .FirstOrDefaultAsync(f => f.ScheduleId == scheduleId && f.FireNumber == fireNumber, ct);

    public Task<List<Guid>> ListIdsAsync(CancellationToken ct) =>
        db.Schedules.AsNoTracking().Select(s => s.Id).ToListAsync(ct);

    public Task<List<Guid>> FindExtraFireIdsAsync(Guid id, int keep, CancellationToken ct) =>
        db.ScheduleFires
            .Where(f => f.ScheduleId == id && f.Outcome != ScheduleFireOutcome.DeferredForDisk
                && (f.Outcome != ScheduleFireOutcome.Claimed || f.CompletedAt == null))
            .OrderByDescending(f => f.FireNumber)
            .Skip(keep)
            .Select(f => f.Id)
            .ToListAsync(ct);

    public Task<int> DeleteFiresAsync(List<Guid> extra, CancellationToken ct) =>
        db.ScheduleFires.Where(f => extra.Contains(f.Id) && f.Outcome != ScheduleFireOutcome.DeferredForDisk
            && (f.Outcome != ScheduleFireOutcome.Claimed || f.CompletedAt == null)).ExecuteDeleteAsync(ct);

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
}
