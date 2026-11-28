using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>Fences one observed seat against reassignment and confirms its generation's exit.</summary>
public sealed class VerifiedSessionStopService(
    AppDbContext db, AgentSessionRuntime runtime, SessionMessageQueueService messages,
    SessionTerminalAttachments attachments, IOptions<AgentSessionSettings> settings,
    TimeProvider clock, ILogger<VerifiedSessionStopService> logger)
{
    private const string Unattached = "Unattached";
    private const string Attached = "Attached";
    private const string Unknown = "Unknown";

    public async Task<VerifiedSessionStopPreconditions> InspectAsync(Guid id, CancellationToken ct)
    {
        var session = await db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, ct)
            ?? throw new NotFoundException(nameof(AgentSession), id);
        var key = id.ToString("D");
        var owners = await db.Agents.AsNoTracking()
            .Where(a => a.PersistentSessionId != null && a.PersistentSessionId.ToLower() == key).ToListAsync(ct);
        var task = await LatestTaskAsync(id, ct);
        var runner = await ReadRunnerAsync(id, ct);
        return new(session.StartedAt, owners.Count == 1 ? owners[0].Id : null, task?.Id, task?.ConcurrencyToken,
            await OpenTaskAsync(id, ct), await TurnEndAsync(id, ct),
            attachments.IsAttached(id) ? Attached : RunnerAttachment(session, owners, runner),
            IsProtected(session, owners, task), runner?.Status);
    }

    internal sealed record Authority(Guid SessionId, DateTime Generation, Guid AgentId, string TokenHash,
        Guid? ProjectId, Guid? BoardId, string Root)
    {
        internal string Actor => $"session:{SessionId:D}";
    }

    internal async Task<Authority> ResolveAuthorityAsync(string? token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token)) throw PrincipalDenied();
        return await ReadAuthorityAsync(AgentTaskService.HashToken(token), null, ct);
    }

    private async Task<Authority> ReadAuthorityAsync(string hash, Guid? sessionId, CancellationToken ct)
    {
        var sessions = db.AgentSessions.AsNoTracking().Where(s => s.DelegationTokenHash == hash);
        if (sessionId is Guid id) sessions = sessions.Where(s => s.Id == id);
        var source = await (from session in sessions
            join agent in KeepSixService.StandingOrchestrators(db) on session.StandingAgentId equals (Guid?)agent.Id
            where session.Status == SessionStatus.Running
                && session.CardId == null && session.WorktreeId == null && session.EndedAt == null
                && agent.Status == AgentStatus.Running
                && agent.PersistentSessionId != null && agent.PersistentSessionId.ToLower() == session.Id.ToString()
            select new { session.Id, session.StartedAt, AgentId = agent.Id, session.Cwd,
                agent.BoardId, ProjectId = (Guid?)agent.Board!.ProjectId })
            .SingleOrDefaultAsync(ct) ?? throw PrincipalDenied();
        var root = OrchestratorWorkspaceFactGatherer.FollowMarkerOrSelf(source.Cwd);
        if (!Path.IsPathFullyQualified(root) && !WorkingDirectoryIdentity.IsWindowsPath(root)) throw ScopeDenied();
        return new Authority(source.Id, source.StartedAt, source.AgentId, hash, source.ProjectId, source.BoardId, root);
    }

    private async Task RequireCurrentAuthorityAsync(Authority authority, CancellationToken ct)
    {
        var current = await ReadAuthorityAsync(authority.TokenHash, authority.SessionId, ct);
        if (current.AgentId != authority.AgentId || !SessionGeneration.Equal(current.Generation, authority.Generation))
            throw PrincipalDenied();
        if (current.ProjectId != authority.ProjectId || current.BoardId != authority.BoardId
            || !WorkingDirectoryIdentity.Same(current.Root, authority.Root))
            throw ScopeDenied();
    }

    internal async Task<VerifiedSessionStopReceipt> StopAsync(
        Guid id, VerifiedSessionStopRequest expected, Authority authority, string reason, CancellationToken ct)
    {
        var target = await db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, ct)
            ?? throw ScopeDenied();
        var targetKey = id.ToString("D");
        var targetOwners = await db.Agents.AsNoTracking()
            .Where(a => a.PersistentSessionId != null && a.PersistentSessionId.ToLower() == targetKey).Take(2).ToListAsync(ct);
        await RequireScopeAsync(authority, target, await LatestTaskAsync(id, ct),
            targetOwners.Count == 1 ? targetOwners[0] : null, ct);

        // Queue operations hold this lock across the body, Enter, and delivery receipt.
        // Reserving the runner write fence first could veto Enter in the middle of a queued prompt.
        var gate = messages.GetLock(id);
        await gate.WaitAsync(ct);
        try
        {
            if (!attachments.TryBeginStop(id))
                throw new ConflictException("The seat has a browser attachment, terminal input or a stop in flight.",
                    "session_stop_attached");
            try
            {
                return await StopUnderFenceAsync(id, expected, authority, reason, ct);
            }
            finally { attachments.EndStop(id); }
        }
        finally { gate.Release(); }
    }

    private async Task<VerifiedSessionStopReceipt> StopUnderFenceAsync(
        Guid id, VerifiedSessionStopRequest expected, Authority authority, string reason, CancellationToken ct)
    {
        var requestKey = SessionStopAudit.RequestKey(expected, authority.Actor, reason);
        AuditRecord audit;
        bool retry;
        // The prepared hold excludes new work before the command is eligible to be sent.
        await using (var prepare = await db.Database.BeginTransactionAsync(ct))
        {
            var session = await LockSessionAsync(id, expected, ct);
            if (!SessionGeneration.Equal(session.StartedAt, expected.ExpectedGeneration)) throw Changed();
            var pending = await SessionStopAudit.Pending(db, id, session.StartedAt).SingleOrDefaultAsync(ct);
            retry = pending is not null;
            if (pending is not null)
            {
                if (!SessionStopAudit.MatchesRequest(pending, requestKey)) throw StopInFlight();
                audit = pending;
            }
            else
            {
                if (await SessionStopAudit.HasCompletedRequestAsync(db, id, session.StartedAt, requestKey, ct))
                    return Receipt(id, session.StartedAt);

                await VerifyAsync(session, expected, authority, checkRunner: true, ct);
                audit = SessionStopAudit.Begin(db, id, session.StartedAt, authority.Actor, reason, clock.GetUtcNow().UtcDateTime);
                SessionStopAudit.BeginIntent(audit, id, session.StartedAt, requestKey);
                await db.SaveChangesAsync(ct);
            }
            await prepare.CommitAsync(ct);
        }

        bool sendCommand;
        await using (var mark = await db.Database.BeginTransactionAsync(ct))
        {
            var current = await LockSessionAsync(id, expected, ct);
            await db.Entry(audit).ReloadAsync(ct);
            if (!SessionGeneration.Equal(current.StartedAt, expected.ExpectedGeneration)
                || db.Entry(audit).State == EntityState.Detached)
                throw Changed();
            if (SessionStopAudit.IsConfirmed(audit)) return Receipt(id, current.StartedAt);
            if (!await SessionStopAudit.Pending(db, id, current.StartedAt).AnyAsync(a => a.Id == audit.Id, ct))
                throw Changed();

            sendCommand = SessionStopAudit.IsPrepared(audit);
            if (sendCommand)
            {
                if (clock.GetUtcNow().UtcDateTime - audit.CreatedAt >= SessionStopAudit.PreparationLifetime)
                    throw Changed();
                try
                {
                    // Task and transcript changes since preparation can still veto the command.
                    await VerifyAsync(current, expected, authority, checkRunner: retry, ct);
                    // The marker becomes visible only after commit. Re-read the caller after
                    // staging the write and immediately before making it durable.
                    SessionStopAudit.MarkCommandPossiblySent(audit);
                    await db.SaveChangesAsync(ct);
                    await RequireCurrentAuthorityAsync(authority, ct);
                }
                catch (Exception ex) when (ex is ConflictException or ForbiddenException)
                {
                    await SessionStopAudit.ReleaseUnsentAsync(db, audit, current, expected.ExpectedGeneration,
                        "Preconditions changed before command", clock.GetUtcNow().UtcDateTime, ct);
                    await db.SaveChangesAsync(ct);
                    await mark.CommitAsync(ct);
                    throw;
                }
            }
            // After this commit a crash can no longer prove the command was never sent.
            await mark.CommitAsync(ct);
        }

        // A retry can observe the original command's outcome. It never issues a second command.
        if (sendCommand)
        {
            try { await RequireCurrentAuthorityAsync(authority, ct); }
            catch (ForbiddenException)
            {
                // This request still owns the only send. Its refusal proves nothing was sent.
                await using var release = await db.Database.BeginTransactionAsync(ct);
                var current = await LockSessionAsync(id, expected, ct);
                await db.Entry(audit).ReloadAsync(ct);
                if (await SessionStopAudit.Pending(db, id, current.StartedAt).AnyAsync(a => a.Id == audit.Id, ct))
                {
                    await SessionStopAudit.ReleaseUnsentAsync(db, audit, current, expected.ExpectedGeneration,
                        "Caller binding changed before command", clock.GetUtcNow().UtcDateTime, ct);
                    await db.SaveChangesAsync(ct);
                }
                await release.CommitAsync(ct);
                throw;
            }
        }
        SessionRunnerSessionDto? exited = null;
        try
        {
            if (sendCommand)
                await runtime.KillGenerationAsync(id, expected.ExpectedGeneration,
                    TimeSpan.FromMilliseconds(Math.Max(100, settings.Value.KillGraceMs)), ct);
            exited = await ReadRunnerAsync(id, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The verified stop command for session {SessionId} was not confirmed", id);
        }

        await using (var settle = await db.Database.BeginTransactionAsync(ct))
        {
            var current = await LockSessionAsync(id, expected, ct);
            await db.Entry(audit).ReloadAsync(ct);
            if (!SessionGeneration.Equal(current.StartedAt, expected.ExpectedGeneration)
                || db.Entry(audit).State == EntityState.Detached)
                throw Changed();
            if (SessionStopAudit.IsConfirmed(audit)) return Receipt(id, current.StartedAt);

            if (!SessionStopAudit.IsMatchingExit(current, exited) || await OpenTaskAsync(id, ct) is not null)
            {
                SessionStopAudit.SetOutcome(audit, "Exit unconfirmed", settleIntent: false);
                await db.SaveChangesAsync(ct);
                await settle.CommitAsync(ct);
                throw new ConflictException("The runner did not confirm exit for the verified unowned generation.",
                    "session_stop_exit_unconfirmed");
            }

            SessionStopAudit.RecordExit(current, exited!, audit, clock.GetUtcNow().UtcDateTime);
            await db.SaveChangesAsync(ct);
            await settle.CommitAsync(ct);
        }
        await runtime.DisposeSessionAsync(id);
        return Receipt(id, exited!.AcceptedStartedAt!.Value);
    }

    private static VerifiedSessionStopReceipt Receipt(Guid id, DateTime generation) => new(id, generation, "Exited", null);

    private static ConflictException StopInFlight() =>
        new("A different verified stop is awaiting settlement for this generation.", "session_stop_in_flight");

    private async Task<AgentSession> LockSessionAsync(Guid id, VerifiedSessionStopRequest expected, CancellationToken ct)
    {
        // Warm dispatch locks the previous task, then takes KEY SHARE on the session.
        if (expected.ExpectedLastTaskId is Guid taskId)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT "Id" FROM "AgentTasks" WHERE "Id" = {taskId} AND "AgentSessionId" = {id} FOR UPDATE
                """, ct);
        var session = await db.AgentSessions.FromSqlInterpolated($"""
            SELECT * FROM "AgentSessions" WHERE "Id" = {id} FOR UPDATE
            """).SingleOrDefaultAsync(ct) ?? throw new NotFoundException(nameof(AgentSession), id);
        await db.Entry(session).ReloadAsync(ct);
        return session;
    }

    private async Task VerifyAsync(AgentSession session, VerifiedSessionStopRequest expected,
        Authority authority, bool checkRunner, CancellationToken ct)
    {
        var id = session.Id;
        var task = await LatestTaskAsync(id, ct);
        var key = id.ToString("D");
        var owners = await db.Agents.FromSqlInterpolated($"""
            SELECT * FROM "Agents" WHERE lower("PersistentSessionId") = {key} FOR UPDATE
            """).AsNoTracking().ToListAsync(ct);
        var owner = owners.Count == 1 ? owners[0] : null;
        await RequireScopeAsync(authority, session, task, owner, ct);
        if (!SessionGeneration.Equal(session.StartedAt, expected.ExpectedGeneration)
            || session.Status != SessionStatus.Running || await OpenTaskAsync(id, ct) is not null
            || task?.Id != expected.ExpectedLastTaskId || task?.ConcurrencyToken != expected.ExpectedLastTaskRevision
            || task is not null && (task.CompletedAt is null || !AgentTaskService.IsSettled(task.Status))
            || IsProtected(session, owners, task) || owner?.Id != expected.ExpectedOwnerId
            || owner is { Status: not AgentStatus.Idle })
            throw Changed();

        if (checkRunner)
        {
            var runner = await ReadRunnerAsync(id, ct);
            if (RunnerAttachment(session, owners, runner) != Unattached)
                throw new ConflictException("An unattached terminal could not be verified.", "session_stop_attachment_unverified");
            if (runner is not { Status: "Running", TranscriptBound: true, Pending: null, Adopted: false })
                throw Changed();
        }

        if (await TurnEndAsync(id, ct) != expected.ExpectedTurnEndSequence
            || runtime.HasPendingTerminalInput(id) || runtime.HasManualTerminalTurn(id)
            || await db.SessionQueuedMessages.AnyAsync(m => m.AgentSessionId == id
                && (m.Status == QueuedMessageStatus.Pending
                    || m.Status == QueuedMessageStatus.Sent && m.DeliveryAttempts > 0 && m.DeliveryVerdict == null), ct))
            throw Changed();
    }

    private async Task RequireScopeAsync(
        Authority authority, AgentSession session, AgentTask? task, Agent? owner, CancellationToken ct)
    {
        var cardId = session.CardId ?? task?.CardId;
        var card = cardId is Guid id
            ? await db.Cards.AsNoTracking().Where(c => c.Id == id)
                .Select(c => new { c.BoardId, c.Board.ProjectId }).SingleOrDefaultAsync(ct)
            : null;
        var projectId = card?.ProjectId ?? task?.ProjectId ?? owner?.PoolProjectId;
        var boardId = card?.BoardId ?? owner?.BoardId;
        if (authority.BoardId is Guid boardScope && boardScope != boardId
            || projectId is not null && projectId != authority.ProjectId
            || projectId is null && authority.ProjectId is not null && (task is not null || owner is not null)
            || !WithinWorkspace(task?.RepoPath ?? session.Cwd, authority.Root))
            throw ScopeDenied();
    }

    private static bool WithinWorkspace(string path, string root) =>
        WorkingDirectoryIdentity.Same(path, root)
        || Path.IsPathFullyQualified(path) && Path.IsPathFullyQualified(root)
            && DelegationWorkspaceResolver.IsWithinRoot(path, root);

    private static ForbiddenException ScopeDenied() =>
        new("Stopping this session requires an orchestrator credential scoped to its workspace and project.", "session_stop_scope_denied");

    private static ForbiddenException PrincipalDenied() =>
        new("A verified stop requires a live standing orchestrator session credential.", "session_stop_principal_denied");

    private Task<AgentTask?> LatestTaskAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.AgentSessionId == id)
            .OrderByDescending(t => t.CreatedAt).ThenByDescending(t => t.Id).FirstOrDefaultAsync(ct);

    private Task<Guid?> OpenTaskAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.AgentSessionId == id
            && (t.Status == AgentTaskStatus.Queued || t.Status == AgentTaskStatus.Dispatched
                || t.Status == AgentTaskStatus.Working || t.Status == AgentTaskStatus.Blocked))
            .OrderByDescending(t => t.CreatedAt).ThenByDescending(t => t.Id)
            .Select(t => (Guid?)t.Id).FirstOrDefaultAsync(ct);

    private async Task<long?> TurnEndAsync(Guid id, CancellationToken ct)
    {
        var tail = await db.TranscriptEntries.AsNoTracking().Where(t => t.AgentSessionId == id)
            .OrderByDescending(t => t.Sequence).Select(t => new { t.Kind, t.Sequence }).FirstOrDefaultAsync(ct);
        return tail is { Kind: TranscriptKinds.TurnEnd } ? tail.Sequence : null;
    }

    private static string RunnerAttachment(AgentSession session, List<Agent> owners, SessionRunnerSessionDto? runner)
    {
        if (runner?.HerdrOrigin == HerdrPaneOrigins.Attached) return Attached;
        // A native pane can be viewed without a SignalR connection, and a Claude remote-control
        // client cannot be excluded by the browser registry. Require positive runner evidence
        // from a pty-host seat for which this application owns the attachment surface.
        if (session.SessionBackend != SessionBackend.PtyHost
            || runner is not { Backend: SessionBackends.PtyHost, AcceptedStartedAt: { } generation }
            || runner.SessionId != session.Id || !SessionGeneration.Equal(generation, session.StartedAt)
            || session.AgentKind is not (AgentKind.Codex or AgentKind.Grok)
            || owners.Any(a => a.RemoteControlEnabled))
            return Unknown;
        return Unattached;
    }

    private static bool IsProtected(AgentSession session, List<Agent> owners, AgentTask? task) =>
        session.StandingAgentId is not null || session.CardId is not null
        || owners.Count > 1 || owners.Any(a => !a.IsPoolDelegate || a.AlwaysOn || a.BoardId is not null
            || a.CurrentCardId is not null || a.StandingSpecialistOwnerId is not null || a.StandingSpecialistRole is not null)
        || task is not null && (task.SourceLandingOperationId is not null || task.VerificationCustodyContractVersion is not null
            || AgentTaskRoles.IsSpecialist(task.Role));

    private async Task<SessionRunnerSessionDto?> ReadRunnerAsync(Guid id, CancellationToken ct)
    {
        using var budget = new ExecutionBudget(clock.GetUtcNow().AddSeconds(5), clock, ct);
        try { return await runtime.GetSessionAsync(id, budget.Token); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Runner evidence for verified stop of session {SessionId} is unavailable", id);
            return null;
        }
    }

    private static ConflictException Changed() =>
        new("The verified session generation, task, owner or idle state changed.", "session_stop_precondition_changed");
}
