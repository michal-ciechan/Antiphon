using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IAgentSessionStore"/> over one context. Each query is the one
/// <c>AgentSessionService</c> ran, including the launch-failure locks, the direct-resume running stamp and the
/// terminal-card generation update.
/// </summary>
public sealed class AgentSessionStore : IAgentSessionStore, IDisposable
{
    private readonly AppDbContext db;
    private readonly bool ownsContext;

    public AgentSessionStore(AppDbContext db) : this(db, ownsContext: false) { }

    private AgentSessionStore(AppDbContext db, bool ownsContext)
    {
        this.db = db;
        this.ownsContext = ownsContext;
    }

    public bool InTransaction => db.Database.CurrentTransaction is not null;

    public bool HasAmbientOrContextTransaction =>
        db.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null;

    public IHerdrLaneStore Herdr => new HerdrLaneStore(db);

    public IGrokRulesStore GrokRules => new GrokRulesStore(db);

    public IUnitOfWork UnitOfWork => new EfUnitOfWork(db);

    public IRunnerSlotStore RunnerSlots => new RunnerSlotStore(db);

    public IStandingSpecialistSeatPolicyStore SpecialistSeatPolicy => new StandingSpecialistSeatPolicyStore(db);

    public IStandingContinuityStore StandingContinuity => new StandingContinuityStore(db);

    public IProviderSignInIncidentStore ProviderSignInIncidents => new ProviderSignInIncidentStore(db);

    public ISessionContextUsageStore SessionContextUsage => new SessionContextUsageStore(db);

    public ITaskWorkspaceContextStore TaskWorkspaceContexts => new TaskWorkspaceContextStore(db);

    public IRowLocks RowLocks => new EfRowLocks(db);

    public IAgentSessionStore CreateIsolated()
    {
        var options = db.GetService<IDbContextOptions>() as DbContextOptions<AppDbContext>
            ?? throw new InvalidOperationException(
                "AppDbContext is not configured with DbContextOptions<AppDbContext>.");
        return new AgentSessionStore(new AppDbContext(options), ownsContext: true);
    }

    public async Task<ITransactionScope?> BeginIfNoneAsync(CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null)
            return null;
        return await new EfUnitOfWork(db).BeginAsync(ct, joinExisting: false);
    }

    public Task<ITransactionScope> BeginAsync(CancellationToken ct) =>
        new EfUnitOfWork(db).BeginAsync(ct, joinExisting: false);

    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);

    public Task SaveAsync() => db.SaveChangesAsync();

    public void AddRunAttempt(RunAttempt attempt) => db.RunAttempts.Add(attempt);

    public void AddSession(AgentSession session) => db.AgentSessions.Add(session);

    public void AddWorktree(Worktree worktree) => db.Worktrees.Add(worktree);

    public void AddTaskEvent(AgentTaskEvent taskEvent) => db.AgentTaskEvents.Add(taskEvent);

    public void Detach(object entity) => db.Entry(entity).State = EntityState.Detached;

    public Task ReloadAsync(object entity, CancellationToken ct) => db.Entry(entity).ReloadAsync(ct);

    public async Task<bool> ReloadStillTrackedAsync(object entity, CancellationToken ct)
    {
        var entry = db.Entry(entity);
        await entry.ReloadAsync(ct);
        return entry.State != EntityState.Detached;
    }

    public void AdoptRunningStamp(AgentSession session, DateTime runningAt)
    {
        var entry = db.Entry(session);
        entry.Property(s => s.Status).OriginalValue = session.Status = SessionStatus.Running;
        entry.Property(s => s.LastSeenAt).OriginalValue = session.LastSeenAt = runningAt;
    }

    public async Task SyncTrackedAfterIsolatedKillAsync(Guid sessionId, Action<string, Exception> onDetach, CancellationToken ct)
    {
        var session = db.ChangeTracker.Entries<AgentSession>().FirstOrDefault(e => e.Entity.Id == sessionId);
        if (session is not null)
            await ReloadOrDetachAsync(session, "session", onDetach, ct);

        foreach (var attempt in db.ChangeTracker.Entries<RunAttempt>()
            .Where(e => e.Entity.AgentSessionId == sessionId)
            .ToList())
        {
            await ReloadOrDetachAsync(attempt, "run attempt", onDetach, ct);
        }
    }

    public Task<bool> HasOtherActiveCardSessionAsync(Guid cardId, Guid? exceptSessionId, CancellationToken ct) =>
        db.AgentSessions.AnyAsync(
            s => s.CardId == cardId
                && (s.Status == SessionStatus.Starting
                    || s.Status == SessionStatus.Running
                    || s.Status == SessionStatus.Stopping)
                && (exceptSessionId == null || s.Id != exceptSessionId),
            ct);

    public async Task<int> NextAttemptNumberAsync(Guid cardId, CancellationToken ct)
    {
        var last = await db.RunAttempts.Where(a => a.CardId == cardId).MaxAsync(a => (int?)a.AttemptNumber, ct);
        return (last ?? 0) + 1;
    }

    public Task<Card?> LoadCardAsync(Guid cardId, CancellationToken ct) =>
        db.Cards
            .Include(c => c.Board).ThenInclude(b => b.Project)
            .Include(c => c.Board).ThenInclude(b => b.WorkflowDefinitions)
            .Include(c => c.CurrentWorktree)
            .Include(c => c.ExternalIssueRef)
            .FirstOrDefaultAsync(c => c.Id == cardId, ct);

    public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<AgentSession> RequireSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.SingleAsync(s => s.Id == sessionId, ct);

    public Task<AgentSession> RequireSessionUntrackedAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId, ct);

    public Task<AgentSession?> FindSessionWithCardAndWorktreeAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions
            .Include(s => s.Card)
            .Include(s => s.Worktree)
            .FirstOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<AgentSession?> FindPreclaimedSessionAsync(Guid sessionId, Guid cardId, CancellationToken ct) =>
        db.AgentSessions.FirstOrDefaultAsync(s => s.Id == sessionId && s.CardId == cardId, ct);

    public Task<bool> SessionExistsAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AnyAsync(s => s.Id == sessionId, ct);

    public Task LockSessionForUpdateAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.FromSqlInterpolated(
            $"""SELECT * FROM "AgentSessions" WHERE "Id" = {sessionId} FOR UPDATE""").AsNoTracking().SingleAsync(ct);

    public Task<Agent?> LockAgentForNoKeyUpdateAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.FromSqlInterpolated($"SELECT * FROM \"Agents\" WHERE \"Id\" = {agentId} FOR NO KEY UPDATE")
            .AsNoTracking().SingleOrDefaultAsync(ct);

    public Task LockSessionRowAsync(Guid sessionId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"AgentSessions\" WHERE \"Id\" = {sessionId} FOR UPDATE", ct);

    public Task<Agent?> FindAgentTrackedAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.FirstOrDefaultAsync(a => a.Id == agentId, ct);

    public Task<Agent?> FindAgentUntrackedAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(a => a.Id == agentId).FirstOrDefaultAsync(ct);

    public Task<Agent?> FindAgentSingleUntrackedAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.Id == agentId, ct);

    public Agent? FindAgentUntracked(Guid agentId) =>
        db.Agents.AsNoTracking().FirstOrDefault(a => a.Id == agentId);

    public Agent? FindAgentByPersistentSessionUntracked(string persistentSessionId) =>
        db.Agents.AsNoTracking().FirstOrDefault(a => a.PersistentSessionId == persistentSessionId);

    public Task<Agent?> FindAgentByPersistentSessionTrackedAsync(string persistentSessionId, CancellationToken ct) =>
        db.Agents.FirstOrDefaultAsync(a => a.PersistentSessionId == persistentSessionId, ct);

    public Task<Agent?> FindAgentByPersistentSessionUntrackedAsync(string persistentSessionId, CancellationToken ct) =>
        db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.PersistentSessionId == persistentSessionId, ct);

    public Task<SessionBackend?> ReadAssignedBackendAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.Id == agentId)
            .Select(a => (SessionBackend?)a.SessionBackend)
            .FirstOrDefaultAsync(ct);

    public Task<bool> IsCheckSeatAsync(Guid agentId, string checkInterpreterSlug, CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(a => a.Id == agentId)
            .AnyAsync(a => a.StandingSpecialistRole == StandingSpecialistSeats.Role || a.Slug == checkInterpreterSlug, ct);

    public Task<Guid> AgentIdByPersistentSessionAsync(string persistentSessionId, CancellationToken ct) =>
        db.Agents.Where(a => a.PersistentSessionId == persistentSessionId).Select(a => a.Id).FirstOrDefaultAsync(ct);

    public Task<Guid?> LatestDispatchedAgentIdAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks
            .Where(t => t.AgentSessionId == sessionId && t.AgentId != null)
            .OrderByDescending(t => t.DispatchedAt)
            .Select(t => t.AgentId)
            .FirstOrDefaultAsync(ct);

    public Task<bool> IsStandingPersistentOwnerAsync(Guid agentId, string persistentSessionId, CancellationToken ct) =>
        db.Agents.AnyAsync(a => a.Id == agentId && a.PersistentSessionId == persistentSessionId && !a.IsPoolDelegate, ct);

    public Task<bool> AgentHasChatChannelAsync(Guid agentId, CancellationToken ct) =>
        db.ChatChannels.AsNoTracking().AnyAsync(c => c.AgentId == agentId, ct);

    public Task<Guid?> CardAssignedAgentIdAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.AsNoTracking().Where(c => c.Id == cardId).Select(c => c.AssignedAgentId).FirstOrDefaultAsync(ct);

    public Task<Guid?> AssignedAgentForCardSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId && s.CardId != null)
            .Join(db.Cards, s => s.CardId, c => c.Id, (_, c) => c.AssignedAgentId)
            .FirstOrDefaultAsync(ct);

    public Task<AgentSession?> FindSessionSingleUntrackedAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<bool> IsCurrentGenerationStatusAsync(Guid sessionId, DateTime generation, SessionStatus status, CancellationToken ct) =>
        db.AgentSessions.AnyAsync(s => s.Id == sessionId && s.StartedAt == generation && s.Status == status, ct);

    public Task<int> MarkStartingSessionRunningAsync(Guid sessionId, DateTime generation, DateTime runningAt, CancellationToken ct) =>
        db.AgentSessions
            .Where(s => s.Id == sessionId && s.StartedAt == generation && s.Status == SessionStatus.Starting)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, SessionStatus.Running)
                .SetProperty(s => s.LastSeenAt, runningAt), ct);

    public Task<int> RecordDirectResumeCancellationAsync(
        Guid sessionId, Guid cardId, DateTime generation, DateTime now, CancellationToken ct) =>
        DirectResumeCancellationWrites.RecordAsync(db, sessionId, cardId, generation, now, ct);

    public Task<bool> CompleteDirectResumeCancellationAsync(
        Guid sessionId, Guid? cardId, DateTime generation, DateTime now, CancellationToken ct) =>
        DirectResumeCancellationWrites.CompleteAsync(db, sessionId, cardId, generation, now, ct);

    public Task<ReviewerBriefRow?> LatestReviewerBriefAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(task => task.AgentSessionId == sessionId && task.ReviewerRunId != null
                && task.Status == AgentTaskStatus.Dispatched && task.DispatchedAt != null)
            .OrderByDescending(task => task.DispatchedAt)
            .Select(task => new ReviewerBriefRow(task.Id, task.Attempt, task.DispatchedAt!.Value))
            .FirstOrDefaultAsync(ct);

    public Task<AgentTask?> LatestDispatchedTaskAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks
            .Where(t => t.AgentSessionId == sessionId && t.Status == AgentTaskStatus.Dispatched)
            .OrderByDescending(t => t.DispatchedAt)
            .FirstOrDefaultAsync(ct);

    public Task<bool> HasDispatchedTaskAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AnyAsync(t => t.AgentSessionId == sessionId && t.Status == AgentTaskStatus.Dispatched, ct);

    public Task<List<SessionQueuedMessage>> RelatedDelegationMessagesAsync(
        Guid sessionId, Guid taskId, string marker, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == sessionId
            && m.Origin == QueuedMessageOrigin.Delegation
            && (m.ExecutionTaskId == taskId || (m.SourceTaskId == taskId && m.Body.Contains(marker)))).ToListAsync(ct);

    public Task<bool> TranscriptContainsUserPromptMarkerAsync(
        Guid sessionId, string marker, DateTime? dispatchedAt, CancellationToken ct) =>
        db.TranscriptEntries.AnyAsync(t => t.AgentSessionId == sessionId
            && t.Kind == TranscriptKinds.UserPrompt && t.Text != null && t.Text.Contains(marker)
            && (dispatchedAt == null || (t.Timestamp ?? t.CreatedAt) > dispatchedAt), ct);

    public Task<bool> HasDispatchPromptAsync(Guid sessionId, DateTime? since, CancellationToken ct) =>
        AgentTaskStore.HasDispatchPromptAsync(db, sessionId, since, ct);

    public ITranscriptPromptSpanStore PromptSpans => new TranscriptPromptSpanStore(db);

    public async Task<bool> HasSingleManualBoundaryAsync(Guid sessionId, DateTime since, long floor, CancellationToken ct)
    {
        var boundaries = await db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId
                && (t.Timestamp == null || t.Timestamp >= since) && t.Kind == TranscriptKinds.CompactBoundary)
            .Select(t => new { t.Sequence, t.Timestamp, t.Text }).Take(2).ToListAsync(ct);
        return boundaries is [{ Timestamp: not null } boundary] && boundary.Sequence > floor
            && TranscriptKinds.IsManualCompactBoundary(TranscriptKinds.CompactBoundary, boundary.Text);
    }

    public Task<List<SessionQueuedMessage>> DelegationRowsSinceAsync(
        Guid sessionId, Guid taskId, DateTime since, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId
                && m.Origin == QueuedMessageOrigin.Delegation
                && (m.ExecutionTaskId == taskId || m.SourceTaskId == taskId)
                && m.CreatedAt >= since)
            .ToListAsync(ct);

    public Task<List<RunAttempt>> OpenAttemptsAsync(Guid sessionId, CancellationToken ct) =>
        db.RunAttempts.Where(a => a.AgentSessionId == sessionId && a.CompletedAt == null).ToListAsync(ct);

    public Task<RunAttempt?> LatestOpenAttemptAsync(Guid sessionId, CancellationToken ct) =>
        db.RunAttempts
            .Where(a => a.AgentSessionId == sessionId && a.CompletedAt == null)
            .OrderByDescending(a => a.AttemptNumber)
            .FirstOrDefaultAsync(ct);

    public Task<bool> HasIncidentAsync(Guid sessionId, AgentIncidentKind kind, CancellationToken ct) =>
        db.AgentIncidents.AnyAsync(i => i.SessionId == sessionId && i.Kind == kind, ct);

    public Task<SessionCwdKind?> ReadSessionCwdKindAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new SessionCwdKind(s.Cwd, s.AgentKind))
            .FirstOrDefaultAsync(ct);

    public Task<long?> MaxTranscriptSequenceAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId)
            .MaxAsync(t => (long?)t.Sequence, ct);

    public Task<List<string?>> BootConfirmCandidatesAsync(Guid sessionId, long floor, DateTime confirmFrom, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && t.Kind == TranscriptKinds.UserPrompt
                && t.Sequence > floor
                && t.Timestamp != null
                && t.Timestamp >= confirmFrom)
            .OrderBy(t => t.Sequence)
            .Select(t => t.Text)
            .ToListAsync(ct);

    public async Task<long> ReadLaunchPromptCeilingAsync(Guid sessionId, CancellationToken ct)
    {
        var rows = db.TranscriptEntries.AsNoTracking().Where(t => t.AgentSessionId == sessionId);
        var cancelledEnd = await rows
            .Where(t => t.Kind == TranscriptKinds.TurnEnd && t.StopReason == TranscriptKinds.StopReasons.Cancelled)
            .MaxAsync(t => (long?)t.Sequence, ct);
        return cancelledEnd ?? await rows.MaxAsync(t => (long?)t.Sequence, ct) ?? 0L;
    }

    public async Task<long?> FindInterruptedPromptSequenceAsync(Guid sessionId, CancellationToken ct)
    {
        var boundary = await db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.SessionRestartBoundary)
            .MaxAsync(t => (long?)t.Sequence, ct);
        return boundary is long seq
            ? (await TranscriptTurnWindow.FindOwningPromptAsync(db, sessionId, seq, ct))?.Sequence
            : null;
    }

    public Task<CardBoardRef?> FindCardBoardAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.AsNoTracking()
            .Where(c => c.Id == cardId)
            .Select(c => new CardBoardRef(c.BoardId, c.Id))
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<TranscriptEntryDto>> TranscriptSinceAsync(Guid sessionId, long since, CancellationToken ct) =>
        await db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Sequence > since)
            .OrderBy(t => t.Sequence)
            .Select(TranscriptLine)
            .ToListAsync(ct);

    public async Task<(IReadOnlyList<TranscriptEntryDto> Entries, bool HasEarlier)> TranscriptPageAsync(
        Guid sessionId, long? before, int last, CancellationToken ct)
    {
        var lines = db.TranscriptEntries.AsNoTracking().Where(t => t.AgentSessionId == sessionId);
        if (before is { } end)
            lines = lines.Where(t => t.Sequence < end);
        // One more than asked for tells whether there are older ones.
        var page = await lines.OrderByDescending(t => t.Sequence).Take(last + 1).Select(TranscriptLine).ToListAsync(ct);
        page.Reverse();
        if (page.Count <= last)
            return (page, false);
        page.RemoveAt(0);
        var prompt = page.FindIndex(line => line.Kind == TranscriptKinds.UserPrompt);
        return (prompt > 0 ? page.GetRange(prompt, page.Count - prompt) : page, true);
    }

    private static readonly Expression<Func<TranscriptEntry, TranscriptEntryDto>> TranscriptLine = t => new TranscriptEntryDto(
        t.Sequence, t.Kind, t.Uuid, t.ParentUuid, t.Timestamp, t.Role, t.Text,
        t.ToolName, t.ToolInput, t.ToolUseId, t.ToolIsError, t.StopReason,
        t.ApiCallId, t.InputTokens, t.OutputTokens, t.CacheReadTokens, t.CacheCreationTokens,
        t.IsApiError, t.ApiErrorClass, t.ApiErrorStatus, t.Model, t.ApiErrorTimeZoneId);

    public Task<bool> HasLandingTaskAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().AnyAsync(t => t.AgentSessionId == sessionId && t.SourceLandingOperationId != null, ct);

    public Task<bool> HasVerificationExecutionAsync(Guid sessionId, CancellationToken ct) =>
        db.VerificationExecutions.AsNoTracking().AnyAsync(e => e.SessionId == sessionId, ct);

    public async Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct,
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "") =>
        (await TranscriptWorkingStateQuery.ReadAsync(db, [sessionId], ct, FallbackCaller(callerFile, callerMember)))[sessionId];

    public Task<bool> BlocksGenericLaunchResumeAsync(Guid sessionId, DateTime startedAt, CancellationToken ct) =>
        CheckCompactionAdmission.BlocksGenericLaunchResumeAsync(db, sessionId, startedAt, ct);

    public Task<SessionQueuedMessage?> FindQueuedMessageUntrackedAsync(Guid messageId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking().SingleOrDefaultAsync(m => m.Id == messageId, ct);

    public Task<SessionQueuedMessage> RequireDeferredMessageAsync(Guid attemptId, CancellationToken ct) =>
        db.SessionQueuedMessages.SingleAsync(m => m.DeferredFromRunAttemptId == attemptId, ct);

    public async Task TryReserveDeferredOriginalWorkAsync(
        Guid sessionId, Guid attemptId, string prompt, DateTime generation, TimeProvider clock, CancellationToken ct)
    {
        var existing = await db.SessionQueuedMessages.AnyAsync(m => m.DeferredFromRunAttemptId == attemptId, ct);
        if (existing)
            return;

        var nextSequence = await db.SessionQueuedMessages
            .Where(m => m.AgentSessionId == sessionId)
            .Select(m => (long?)m.Sequence)
            .MaxAsync(ct) ?? 0;
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = Guid.NewGuid(),
            AgentSessionId = sessionId,
            Body = prompt,
            Status = QueuedMessageStatus.Pending,
            Sequence = nextSequence + 1,
            Origin = QueuedMessageOrigin.System,
            CreatedAt = clock.GetUtcNow().UtcDateTime,
            DeferredFromRunAttemptId = attemptId,
            MaintenanceAcceptedStartedAt = generation,
        });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Unique deferred-work constraint: a competing worker already reserved W.
        }
    }

    public Task<bool> HasAnyQueuedMessageAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking().AnyAsync(m => m.AgentSessionId == sessionId, ct);

    public Task<bool> HasUnsettledChannelMessageAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages.AnyAsync(
            m => m.AgentSessionId == sessionId
                && m.Origin == QueuedMessageOrigin.Channel
                && m.ChannelReplySettledAt == null
                && (m.Status == QueuedMessageStatus.Pending
                    || m.Status == QueuedMessageStatus.Sent),
            ct);

    public Task<Worktree?> FindWorktreeUntrackedAsync(Guid worktreeId, CancellationToken ct) =>
        db.Worktrees.AsNoTracking().FirstOrDefaultAsync(w => w.Id == worktreeId, ct);

    public Task<AgentTask?> LatestAdmissionTaskAsync(Guid sessionId, Guid? cardId, string? fallbackPath, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                || (cardId != null && t.CardId == cardId)
                || (fallbackPath != null && (t.WorktreePath == fallbackPath || t.WorkingDirectory == fallbackPath)))
            .OrderByDescending(t => t.CreatedAt)
            .FirstOrDefaultAsync(ct);

    public Task<int> MarkTerminalGenerationStoppingAsync(
        Guid cardId, Guid sessionId, Guid claimToken, SessionStatus ownerStatus, DateTime generation, DateTime observedAt, CancellationToken ct)
    {
        var claim = db.Cards.Where(c => c.Id == cardId && c.OwnerSessionId == sessionId
            && c.ConcurrencyToken == claimToken && c.BoardColumn.IsTerminal);
        return db.AgentSessions.Where(s => s.Id == sessionId && s.StartedAt == generation && s.CardId == cardId)
            .Where(s => s.Status == ownerStatus && claim.Any()
                && s.FailureReason != DirectResumeCancellation.PendingReason && s.FailureReason != DirectResumeCancellation.DeferredReason)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, SessionStatus.Stopping)
                .SetProperty(s => s.LastSeenAt, observedAt)
                .SetProperty(s => s.TerminationSource, s => s.TerminationSource == SessionTerminationSource.Unknown
                    ? SessionTerminationSource.SystemRequest : s.TerminationSource), ct);
    }

    public async Task<AgentSession?> LockTerminalGenerationAsync(Guid sessionId, Guid cardId, DateTime generation, CancellationToken ct)
    {
        await LockSessionRowAsync(sessionId, ct);
        return await db.AgentSessions.Where(s => s.Id == sessionId && s.StartedAt == generation && s.CardId == cardId)
            .SingleOrDefaultAsync(ct);
    }

    public Task<int> ReleaseTerminalCardClaimAsync(
        Guid cardId, Guid sessionId, Guid claimToken, DateTime observedAt, CancellationToken ct) =>
        db.Cards.Where(c => c.Id == cardId && c.OwnerSessionId == sessionId
                && c.ConcurrencyToken == claimToken && c.BoardColumn.IsTerminal)
            .ExecuteUpdateAsync(u => u
                .SetProperty(c => c.OwnerSessionId, (Guid?)null)
                .SetProperty(c => c.ConcurrencyToken, Guid.NewGuid())
                .SetProperty(c => c.UpdatedAt, observedAt)
                .SetProperty(c => c.TerminalReason, c => c.TerminalReason
                    ?? "Card reached a terminal column while an agent session was active."), ct);

    public Task<ReadinessFailureSnapshot?> ReadNotReadyFailureAsync(
        Guid sessionId, DateTime generation, string failureReason, CancellationToken ct) =>
        NotReadyFailure(sessionId, generation, failureReason).AsNoTracking()
            .Select(s => new ReadinessFailureSnapshot(s.Id, s.EffectiveModelId, s.AgentKind))
            .FirstOrDefaultAsync(ct);

    public Task<int> ReplaceNotReadyReasonAsync(
        Guid sessionId, DateTime generation, string failureReason, string enrichedReason, CancellationToken ct) =>
        NotReadyFailure(sessionId, generation, failureReason)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.FailureReason, enrichedReason), ct);

    public ValueTask DisposeAsync() => ownsContext ? db.DisposeAsync() : ValueTask.CompletedTask;

    /// <summary>
    /// The DI container disposes a scoped store synchronously when its scope is disposed with <c>Dispose()</c>
    /// (GrokRulesRefreshService, AgentSessionService's own scopes); an async-only service makes that throw.
    /// </summary>
    public void Dispose()
    {
        if (ownsContext)
            db.Dispose();
    }

    private static string FallbackCaller(string file, string member)
    {
        var name = file[(file.LastIndexOfAny(['/', '\\']) + 1)..];
        if (name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) name = name[..^3];
        var source = DbCommandMetrics.TagSegment(name);
        var caller = DbCommandMetrics.TagSegment(member);
        return source[..Math.Min(source.Length, 20)] + "." + caller[..Math.Min(caller.Length, 20)];
    }

    private IQueryable<AgentSession> NotReadyFailure(Guid sessionId, DateTime generation, string failureReason) =>
        db.AgentSessions.Where(s => s.Id == sessionId && s.StartedAt == generation
            && s.Status == SessionStatus.Failed && s.FailureReason == failureReason);

    private static async Task ReloadOrDetachAsync<TEntity>(
        Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<TEntity> tracked,
        string what,
        Action<string, Exception> onDetach,
        CancellationToken ct)
        where TEntity : class
    {
        try
        {
            await tracked.ReloadAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            onDetach(what, ex);
            tracked.State = EntityState.Detached;
        }
    }
}
