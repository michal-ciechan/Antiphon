using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class OrchestratorStore(AppDbContext db, IOptions<OrchestratorSettings> settings) : IOrchestratorStore
{
    private readonly OrchestratorSettings _settings = settings.Value;
    private string? RepositoryPathPrefix => _settings.InternalTrackerRepositoryPathPrefix;

    public Task<List<OpenRunningTask>> ReadOpenTasksAsync(CancellationToken ct) =>
        db.AgentTasks
            .AsNoTracking()
            .Where(t => t.AgentSessionId != null
                && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working))
            .Where(AgentTaskRoles.NotSpecialist)
            .Select(t => new OpenRunningTask(
                t.Id,
                t.Title,
                t.Role,
                t.Status,
                t.Kind,
                t.RootTaskId,
                t.ParentTaskId,
                t.AgentName,
                t.CardId,
                t.TokensIn,
                t.TokensOut,
                t.CostUsd,
                t.AgentSessionId!.Value))
            .ToListAsync(ct);

    public Task<Dictionary<Guid, RunningTaskCard>> ReadTaskCardsAsync(List<Guid> cardIds, CancellationToken ct) =>
        db.Cards
                .AsNoTracking()
                .Where(c => cardIds.Contains(c.Id))
                .Select(c => new RunningTaskCard(
                    c.Id,
                    c.Identifier,
                    c.Title,
                    c.BoardId,
                    c.Board.Name,
                    c.Board.TrackerKind,
                    c.Board.Project.LocalRepositoryPath))
                .ToDictionaryAsync(c => c.Id, ct);

    public Task<List<OrchestratorTaskLink>> ReadTaskLinksAsync(List<Guid> rootIds, CancellationToken ct) =>
        db.AgentTasks
                .AsNoTracking()
                .Where(t => rootIds.Contains(t.RootTaskId))
                .Select(t => new OrchestratorTaskLink(t.Id, t.ParentTaskId))
                .ToListAsync(ct);

    public Task<List<AgentSession>> ReadActiveSessionsAsync(List<Guid> sessionIds, SessionStatus[] activeStatuses, CancellationToken ct)
    {
        var scopedSessions = ApplyScope(db.AgentSessions
            .AsNoTracking()
            .Include(s => s.Card).ThenInclude(c => c.Board).ThenInclude(b => b.Project)
            .Include(s => s.RunAttempts).ThenInclude(a => a.TokenUsage)
            .AsSplitQuery());
        // Card-spawn sessions (CardId set) plus the current session of every open non-Check
        // task. A cardless interactive terminal with no such task stays out.
        return scopedSessions
            .Where(s => activeStatuses.Contains(s.Status)
                && (s.CardId != null || sessionIds.Contains(s.Id)))
            .ToListAsync(ct);
    }

    public Task<List<RetrySchedule>> ReadRetryQueueAsync(DateTime now, CancellationToken ct) =>
        ApplyScope(db.RetrySchedules
                .AsNoTracking()
                .Include(r => r.Card).ThenInclude(c => c.Board).ThenInclude(b => b.Project)
                .AsSplitQuery())
            .Where(r => r.AttemptCount < r.MaxAttempts
                && r.NextRetryAt != null
                && r.NextRetryAt <= now)
            .OrderBy(r => r.NextRetryAt)
            .ThenBy(r => r.Card.Identifier)
            .ToListAsync(ct);

    public Task<List<OrchestratorRetryTask>> ReadRetryTasksAsync(CancellationToken ct) =>
        ApplyScope(db.AgentTasks
                .AsNoTracking())
            .Where(t => t.Status == AgentTaskStatus.Queued && t.Attempt > 1)
            .Where(AgentTaskRoles.NotSpecialist)
            .OrderBy(t => t.CreatedAt)
            .ThenBy(t => t.Id)
            .Select(t => new OrchestratorRetryTask(
                t.Id,
                t.Title,
                t.Attempt,
                t.MaxAttempts,
                t.FailureReason,
                t.CardId,
                t.Card != null ? t.Card.Identifier : null,
                t.Card != null ? t.Card.Title : null,
                t.Card != null ? (Guid?)t.Card.BoardId : null,
                t.Card != null ? t.Card.Board.Name : null))
            .ToListAsync(ct);

    /// <summary>
    /// Historical spend inside the current tracker scope: card-spawn <c>RunAttempt.TokenUsage</c>
    /// plus every <c>AgentTask</c> row. Task rows are summed directly — not via
    /// <c>AgentTaskCostWalk</c>, which would double-count a parent/child family.
    /// </summary>
    public async Task<OrchestratorUsageSum> GetCombinedUsageAsync(CancellationToken ct)
    {
        var run = await ApplyScope(db.RunAttempts.AsNoTracking())
            .Where(a => a.TokenUsage != null)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                TokensIn = g.Sum(a => (long?)a.TokenUsage!.TokensIn) ?? 0,
                TokensOut = g.Sum(a => (long?)a.TokenUsage!.TokensOut) ?? 0,
                CostUsd = g.Sum(a => (decimal?)a.TokenUsage!.CostUsd) ?? 0
            })
            .FirstOrDefaultAsync(ct);

        var tasks = await ApplyScope(db.AgentTasks.AsNoTracking())
            .GroupBy(_ => 1)
            .Select(g => new
            {
                TokensIn = g.Sum(t => (long?)t.TokensIn) ?? 0,
                TokensOut = g.Sum(t => (long?)t.TokensOut) ?? 0,
                CostUsd = g.Sum(t => (decimal?)t.CostUsd) ?? 0
            })
            .FirstOrDefaultAsync(ct);

        var runSum = run is null ? OrchestratorUsageSum.Zero : new OrchestratorUsageSum(run.TokensIn, run.TokensOut, run.CostUsd);
        var taskSum = tasks is null ? OrchestratorUsageSum.Zero : new OrchestratorUsageSum(tasks.TokensIn, tasks.TokensOut, tasks.CostUsd);
        return runSum.Add(taskSum);
    }

    public Task<Card?> FindUnclaimedCardAsync(Guid cardId, CancellationToken ct) =>
        db.Cards
            .FirstOrDefaultAsync(c => c.Id == cardId && c.OwnerSessionId == null, ct);

    public Task<List<Card>> ReadClaimedCardsAsync(CancellationToken ct) =>
        db.Cards
            .Include(c => c.BoardColumn)
            .Include(c => c.Board).ThenInclude(b => b.Columns)
            .Include(c => c.OwnerSession)
            .Include(c => c.RunAttempts)
            .Where(c => string.IsNullOrWhiteSpace(RepositoryPathPrefix)
                || c.Board.TrackerKind != TrackerKind.Internal
                || (c.Board.Project.LocalRepositoryPath != null
                    && c.Board.Project.LocalRepositoryPath.StartsWith(RepositoryPathPrefix)))
            .Where(c => c.OwnerSessionId != null)
            .ToListAsync(ct);

    public Task<List<DispatchCandidate>> ReadEligibleCandidatesAsync(DateTime utcNow, SessionStatus[] activeStatuses, CancellationToken ct) =>
        db.Cards
            .AsNoTracking()
            .Where(c => string.IsNullOrWhiteSpace(RepositoryPathPrefix)
                || c.Board.TrackerKind != TrackerKind.Internal
                || (c.Board.Project.LocalRepositoryPath != null
                    && c.Board.Project.LocalRepositoryPath.StartsWith(RepositoryPathPrefix)))
            .Where(c => c.BoardColumn.IsActive && !c.BoardColumn.IsTerminal)
            // An archived card is off the board; auto-dispatch must not pick it back up.
            .Where(c => c.ArchivedAt == null)
            // A declined spawn is a hold, not a race against the next tick (CARD-0087).
            .Where(c => c.AutoDispatchHeldAt == null)
            // A card with an open BlockedBy row waits for its blocker (CARD-0100).
            .Where(CardBlockers.NotBlocked)
            .Where(c => c.OwnerSessionId == null)
            .Where(c => !c.AgentSessions.Any(s => activeStatuses.Contains(s.Status)))
            .Where(c => c.RetrySchedule == null
                || (c.RetrySchedule.AttemptCount < c.RetrySchedule.MaxAttempts
                    && (c.RetrySchedule.NextRetryAt == null || c.RetrySchedule.NextRetryAt <= utcNow)))
            .Select(c => new DispatchCandidate(
                c.Id,
                c.Identifier,
                c.Title,
                c.Description,
                c.Importance,
                c.Urgency,
                c.DueAt,
                c.Position,
                c.CreatedAt,
                c.BoardId,
                c.Board.MaxConcurrentSessions,
                c.BoardColumnId,
                c.BoardColumn.MaxConcurrentSessions,
                c.ConcurrencyToken,
                c.AssignedAgentId,
                c.Board.WorkflowDefinitions
                    .Where(d => d.IsActive)
                    .OrderByDescending(d => d.Version)
                    .Select(d => (Guid?)d.Id)
                    .FirstOrDefault(),
                c.Board.WorkflowDefinitions
                    .Where(d => d.IsActive)
                    .OrderByDescending(d => d.Version)
                    .Select(d => d.Content)
                    .FirstOrDefault()))
            .ToListAsync(ct);

    public Task<Dictionary<Guid, int>> CountActiveSessionsByBoardAsync(SessionStatus[] activeStatuses, CancellationToken ct) =>
        db.AgentSessions
            .Where(s => activeStatuses.Contains(s.Status))
            .Join(
                db.Cards,
                session => session.CardId,
                card => card.Id,
                (session, card) => card.BoardId)
            .GroupBy(boardId => boardId)
            .Select(g => new { BoardId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.BoardId, x => x.Count, ct);

    public Task<Dictionary<Guid, int>> CountActiveSessionsByColumnAsync(SessionStatus[] activeStatuses, CancellationToken ct) =>
        db.AgentSessions
            .Where(s => activeStatuses.Contains(s.Status))
            .Join(
                db.Cards,
                session => session.CardId,
                card => card.Id,
                (session, card) => card.BoardColumnId)
            .GroupBy(columnId => columnId)
            .Select(g => new { ColumnId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.ColumnId, x => x.Count, ct);

    public Task<Agent?> FindAgentAsync(Guid assignedAgentId, CancellationToken ct) =>
        db.Agents.AsNoTracking()
                .SingleOrDefaultAsync(a => a.Id == assignedAgentId, ct);

    public Task<int> ReconcileRuntimeAsync(Guid ownerId, DateTime startedAt, SessionStatus expectedStatus, SessionStatus outcome, DateTime endedAt, DateTime utcNow, string? failureReason, CancellationToken ct) =>
        db.AgentSessions
            .Where(s => s.Id == ownerId && s.StartedAt == startedAt && s.Status == expectedStatus
                && s.FailureReason != DirectResumeCancellation.PendingReason && s.FailureReason != DirectResumeCancellation.DeferredReason)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, outcome)
                .SetProperty(s => s.EndedAt, endedAt)
                .SetProperty(s => s.LastSeenAt, utcNow)
                .SetProperty(s => s.FailureReason, failureReason)
                .SetProperty(s => s.TerminationSource, s => s.TerminationSource == SessionTerminationSource.Unknown
                    ? SessionTerminationSource.SystemRequest : s.TerminationSource), ct);

    public Task<RunAttempt?> FindActiveAttemptAsync(Guid ownerId, CancellationToken ct) =>
        db.RunAttempts.Where(a => a.AgentSessionId == ownerId && a.CompletedAt == null)
                .OrderByDescending(a => a.AttemptNumber)
                .FirstOrDefaultAsync(ct);

    public void AddSession(AgentSession session) => db.AgentSessions.Add(session);

    public async Task<bool> SaveClaimAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }

    public Task<List<Card>> ReadOtherQueuedCardsAsync(Guid agentId, Guid cardId, CancellationToken ct) =>
        ReadOtherQueuedCardsAsync(db, agentId, cardId, ct);

    public static Task<List<Card>> ReadOtherQueuedCardsAsync(
        AppDbContext db, Guid agentId, Guid cardId, CancellationToken ct) =>
        db.Cards
            .Where(c => c.AssignedAgentId == agentId && c.Id != cardId)
            .OrderBy(c => c.AgentQueuePosition)
            .ThenBy(c => c.CreatedAt)
            .ToListAsync(ct);

    public Task<RetrySchedule> GetOrCreateRetryScheduleAsync(Guid cardId, CancellationToken ct) => GetOrCreateRetryScheduleAsync(db, cardId, ct);

    public static async Task<RetrySchedule> GetOrCreateRetryScheduleAsync(
        AppDbContext db,
        Guid cardId,
        CancellationToken ct)
    {
        var schedule = await db.RetrySchedules
            .FirstOrDefaultAsync(r => r.CardId == cardId, ct);
        if (schedule is not null)
            return schedule;

        schedule = new RetrySchedule
        {
            Id = Guid.NewGuid(),
            CardId = cardId
        };
        db.RetrySchedules.Add(schedule);
        try
        {
            await db.SaveChangesAsync(ct);
            return schedule;
        }
        catch (DbUpdateException)
        {
            db.Entry(schedule).State = EntityState.Detached;
            return await db.RetrySchedules.SingleAsync(r => r.CardId == cardId, ct);
        }
    }

    private IQueryable<AgentSession> ApplyScope(IQueryable<AgentSession> query)
    {
        return string.IsNullOrWhiteSpace(RepositoryPathPrefix)
            ? query
            : query.Where(s => s.CardId == null
                || s.Card.Board.TrackerKind != TrackerKind.Internal
                || (s.Card.Board.Project.LocalRepositoryPath != null
                    && s.Card.Board.Project.LocalRepositoryPath.StartsWith(RepositoryPathPrefix)));
    }

    private IQueryable<RetrySchedule> ApplyScope(IQueryable<RetrySchedule> query)
    {
        return string.IsNullOrWhiteSpace(RepositoryPathPrefix)
            ? query
            : query.Where(r => r.Card.Board.TrackerKind != TrackerKind.Internal
                || (r.Card.Board.Project.LocalRepositoryPath != null
                    && r.Card.Board.Project.LocalRepositoryPath.StartsWith(RepositoryPathPrefix)));
    }

    private IQueryable<RunAttempt> ApplyScope(IQueryable<RunAttempt> query)
    {
        return string.IsNullOrWhiteSpace(RepositoryPathPrefix)
            ? query
            : query.Where(a => a.Card.Board.TrackerKind != TrackerKind.Internal
                || (a.Card.Board.Project.LocalRepositoryPath != null
                    && a.Card.Board.Project.LocalRepositoryPath.StartsWith(RepositoryPathPrefix)));
    }

    private IQueryable<AgentTask> ApplyScope(IQueryable<AgentTask> query)
    {
        return string.IsNullOrWhiteSpace(RepositoryPathPrefix)
            ? query
            : query.Where(t => t.CardId == null
                || t.Card!.Board.TrackerKind != TrackerKind.Internal
                || (t.Card.Board.Project.LocalRepositoryPath != null
                    && t.Card.Board.Project.LocalRepositoryPath.StartsWith(RepositoryPathPrefix)));
    }
}
