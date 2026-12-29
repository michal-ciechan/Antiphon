using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Durable idle and operator retirement of a drained phone-home runner. CARD-1729 Phase 9: rows are read through
/// <see cref="IRunnerRetireStore"/> and saved through <see cref="IUnitOfWork"/>, both on the caller's scope.
/// </summary>
public sealed class RunnerRetireService(
    IRunnerRetireStore store,
    IUnitOfWork unitOfWork,
    ISessionRunnerDirectory directory,
    PhoneHomeRunnerSettings settings,
    TimeProvider clock,
    ILogger logger,
    IServiceProvider? services = null,
    RunnerResetPreviewStore? previews = null)
{
    /// <summary>CARD-2436 D-2: the one age floor. There is no caller-supplied floor; only a previewed allowYounger goes under it.</summary>
    public static readonly TimeSpan MinimumSessionAge = TimeSpan.FromHours(24);

    public const string PreviewRequired = "runner_reset_preview_required";
    public const string OperationUnknown = "runner_reset_operation_unknown";
    public const string OperationForeign = "runner_reset_operation_foreign";
    public const string OperationExpired = "runner_reset_operation_expired";
    public const string CensusChanged = "runner_reset_census_changed";
    public const string NotAdmitted = "runner_reset_not_admitted";
    public const string AllowYoungerNotPreviewed = "runner_reset_allow_younger_not_previewed";
    public const string QueuedTask = "runner_reset_queued_task";
    public const string LandInFlight = "runner_reset_land_in_flight";
    public const string AlwaysOnRefused = "runner_reset_always_on";
    public const string InventoryUnavailable = "runner_reset_inventory_unavailable";
    public const string RetireNotSent = "runner_reset_retire_not_sent";
    public const string ResetSaveFailed = "runner_reset_save_failed";

    /// <summary>The <c>RetireReason</c> of a runner that was retired only because it stayed disconnected.</summary>
    public const string IdleDisconnected = "idle_disconnected";

    /// <summary>How the failure reason of a session starts that an operator's forced retirement closed.</summary>
    internal static string RetiredByOperator(string runnerId) => $"runner {runnerId} retired by operator:";

    public async Task<int> RunAsync(CancellationToken ct)
    {
        var rows = await store.ListRetiringAsync(ct);
        var retired = 0;
        foreach (var row in rows)
            if (await TryRetireIdleAsync(row, ct))
                retired++;
        return retired;
    }

    private async Task<bool> TryRetireIdleAsync(SessionRunnerState row, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (row.DrainedAt is null || now < row.DrainedAt.Value.AddSeconds(settings.RetireMinDrainSeconds))
            return false;

        var bound = await store.HasBoundSessionAsync(row.RunnerId, ct);
        var queuedIds = await store.ListQueuedUnboundTaskIdsAsync(row.RunnerId, ct);
        if (queuedIds.Count > 0)
            logger.LogWarning("Runner {RunnerId} remains draining with queued tasks {TaskIds}",
                row.RunnerId, string.Join(',', queuedIds));
        if (bound || queuedIds.Count > 0)
            return await ClearIdleAsync(row, now, ct);

        var phoneHome = directory as IPhoneHomeRunnerDirectory;
        var status = phoneHome?.Status(row.RunnerId);
        if (status is { Available: false })
        {
            // A transport loss alone is not final: the runner may reconnect during its lease.
            var disconnectedAt = status.LastDisconnectAtUtc ?? status.LastHeartbeatUtc ?? row.DrainedAt;
            if (disconnectedAt is not null && now >= disconnectedAt.Value.AddSeconds(settings.LeaseSeconds))
            {
                await StampAsync(row, now, IdleDisconnected, ct);
                return true;
            }
            return false;
        }

        var inventory = await directory.GetInventoryAsync(row.RunnerId, ct);
        if (inventory is not RunnerInventory.Available available
            || available.Sessions.Any(session => session.Status != "Exited"))
            return await ClearIdleAsync(row, now, ct);

        if (row.IdleObservedAt is null)
        {
            row.IdleObservedAt = now;
            row.UpdatedAt = now;
            await SaveAndMirrorAsync(row, ct);
            return false;
        }
        if (now < row.IdleObservedAt.Value.AddSeconds(settings.RetireIdleSeconds))
            return false;

        var client = phoneHome?.TryGetLiveClient(row.RunnerId);
        if (client is null)
            return false;
        try
        {
            var result = await client.RetireAsync(false, "idle", ct);
            logger.LogInformation("Runner {RunnerId} accepted idle retirement, boot {ProcessBootId}",
                row.RunnerId, result.ProcessBootId);
        }
        catch (Exception ex) when (RunnerDeadline.Expired(ex, ct))
        {
            logger.LogWarning("Runner {RunnerId} unavailable, idle retirement unconfirmed", row.RunnerId);
            return false;
        }
        catch (ConflictException ex) when (ex.Code == PhoneHomeProblemTypes.RunnerBusy)
        {
            await ClearIdleAsync(row, now, ct);
            return false;
        }
        await StampAsync(row, clock.GetUtcNow(), "idle", ct);
        return true;
    }

    /// <summary>
    /// CARD-2436 D-3: the census and a one-time operation id. Nothing is killed, no retire is sent, the drain row is not
    /// stamped and no volume journal is written. An in-flight land, a queued unbound task (expendable admissions), or an
    /// AlwaysOn seat on the orchestrator expendable admission refuses the preview, and no ticket is issued.
    /// </summary>
    public async Task<RunnerResetPreview> PreviewAsync(string runnerId, RunnerResetAdmission admission, bool allowYounger,
        string reason, string requester, CancellationToken ct)
    {
        var tickets = Previews();
        var census = await CensusAsync(runnerId, admission, allowYounger, ct);
        if (!census.InventoryAvailable)
            throw new ConflictException(
                $"Runner {runnerId} inventory could not be read; reset refused.", InventoryUnavailable);
        var landing = census.Sessions.SelectMany(session => session.Tasks)
            .Where(task => task.LandInFlight).Select(task => task.TaskId).ToList();
        if (landing.Count > 0)
            throw new ConflictException(
                $"Runner {runnerId} has an in-flight land on task {string.Join(",", landing)}; reset refused.", LandInFlight);
        if (admission != RunnerResetAdmission.Stale && census.QueuedTaskIds.Count > 0)
            throw new ConflictException(
                $"Runner {runnerId} has queued task {string.Join(",", census.QueuedTaskIds)} with no session; reset refused. "
                + "Queued work is not canceled.", QueuedTask);
        var alwaysOn = census.Sessions.Where(session => session.AlwaysOn).Select(session => session.SessionId).ToList();
        if (admission == RunnerResetAdmission.Expendable && alwaysOn.Count > 0)
            throw new ConflictException(
                $"Runner {runnerId} hosts AlwaysOn session {string.Join(",", alwaysOn)}; the orchestrator expendable reset "
                + "refuses it. The operator may preview it.", AlwaysOnRefused);
        var ticket = tickets.Issue(runnerId, census.Digest, admission, allowYounger, clock.GetUtcNow(), reason, requester);
        return census.ToPreview(ticket);
    }

    /// <summary>
    /// CARD-2436 D-3: applies a preview. The id must be known, this runner's, unexpired and unconsumed; apply cannot add
    /// allowYounger; the recomputed census must match the previewed digest and be admitted. Then the existing forced retire
    /// runs and fails the open tasks of the census's server sessions in the same save.
    /// </summary>
    public async Task<RunnerResetApplyResult> ApplyAsync(string runnerId, string? operationId, bool allowYounger,
        CancellationToken ct)
    {
        var tickets = Previews();
        if (string.IsNullOrWhiteSpace(operationId))
            throw new ConflictException(
                "A runner reset needs a preview first: send dryRun, then apply its operationId.", PreviewRequired);
        var ticket = tickets.Find(operationId.Trim())
            ?? throw new ConflictException($"Reset operation {operationId} is not known; preview again.", OperationUnknown);
        if (!string.Equals(ticket.RunnerId, runnerId, StringComparison.Ordinal))
            throw new ConflictException($"Reset operation {operationId} belongs to another runner.", OperationForeign);
        if (clock.GetUtcNow() >= ticket.ExpiresAtUtc)
            throw new ConflictException($"Reset operation {operationId} expired; preview again.", OperationExpired);
        if (allowYounger && !ticket.AllowYounger)
            throw new ConflictException(
                "allowYounger is a preview choice; this preview did not make it.", AllowYoungerNotPreviewed);

        var census = ticket.Acknowledged;
        if (census is null)
        {
            census = await CensusAsync(runnerId, ticket.Admission, ticket.AllowYounger, ct);
            if (!census.InventoryAvailable)
                throw new ConflictException(
                    $"Runner {runnerId} inventory could not be read; reset refused.", InventoryUnavailable);
            if (!string.Equals(census.Digest, ticket.CensusDigest, StringComparison.Ordinal))
                throw new ConflictException($"Runner {runnerId} census changed since the preview; preview again.", CensusChanged);
            if (!census.Admitted)
                throw new ConflictException(
                    $"Runner {runnerId} reset is not admitted: {string.Join("; ", census.Refusals)}", NotAdmitted);
        }

        var row = await RequireDrainingAsync(runnerId, ct);
        if (row.RetiredAt is not null)
            throw new ConflictException(
                $"Runner {runnerId} is already retired; the forced retire was not sent.", RetireNotSent);
        // A failed census or drain read must leave the original ticket available, including on a save retry.
        if (!tickets.Consume(ticket))
            throw new ConflictException($"Reset operation {operationId} is not known; preview again.", OperationUnknown);
        var drainedAt = row.DrainedAt;
        if (ticket.Acknowledged is null)
            await SendResetRetireAsync(runnerId, ticket.Reason, ct);
        else if (ticket.DrainedAt != drainedAt)
            throw new ConflictException($"Runner {runnerId} drain changed since retirement.", CensusChanged);

        var failed = new List<Guid>();
        try
        {
            await using var tx = await unitOfWork.BeginAsync(ct, joinExisting: false);
            var known = census.Sessions.Select(s => s.ServerRow).OfType<RunnerResetSessionRow>()
                .ToDictionary(s => s.SessionId);
            var taskIds = known.Values.SelectMany(s => s.Tasks).Where(t => t.Status != AgentTaskStatus.Queued)
                .Select(t => t.TaskId).ToArray();
            var (tasks, sessions) = await store.LockResetRowsAsync(row, taskIds, known.Keys.ToArray(), ct);
            if (!row.Draining || row.DrainedAt != drainedAt || row.RetiredAt is not null)
                throw new ConflictException($"Runner {runnerId} drain changed during retirement.", CensusChanged);

            var now = clock.GetUtcNow();
            var bound = sessions.Where(s => s.RunnerId == runnerId
                && (s.StartedAt == default ? s.CreatedAt : s.StartedAt) == known[s.Id].StartedAt).ToList();
            var boundIds = bound.Select(s => s.Id).ToHashSet();
            foreach (var task in tasks)
            {
                if (task.Status is not (AgentTaskStatus.Dispatched or AgentTaskStatus.Working or AgentTaskStatus.Blocked)
                    || task.AgentSessionId is not { } id || !boundIds.Contains(id)
                    || known[id].Attempts.GetValueOrDefault(task.Id) != task.Attempt
                    || task.LandRequestedAt is not null || task.LandStartedAt is not null)
                    continue;
                task.Status = AgentTaskStatus.Failed;
                task.FailureReason = $"runner {runnerId} reset by operator: {ticket.Reason}";
                task.CompletedAt = now.UtcDateTime;
                failed.Add(task.Id);
            }
            bound.RemoveAll(s => s.Status is SessionStatus.Failed or SessionStatus.Stopped);
            FailBoundSessions(runnerId, ticket.Reason, bound, now,
                ResetAuditMessage(runnerId, ticket.Reason, ticket.Requester, census));
            Stamp(row, now, $"forced:{ticket.Reason}");
            await unitOfWork.SaveAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (Exception ex)
        {
            tickets.RetrySave(ticket, census, drainedAt);
            unitOfWork.Discard();
            if (ex is HttpException or OperationCanceledException) throw;
            throw new ServiceUnavailableException(
                "The runner accepted the retirement, but the server could not confirm the reset was saved. "
                + $"Repeat apply with the same operation ID {ticket.OperationId} on this server until {ticket.ExpiresAtUtc:O}. "
                + "This retries only the database work.",
                ResetSaveFailed, ex);
        }
        Mirror(row);
        var killed = census.Sessions.Where(session => session.RunnerStatus is not null).Select(session => session.SessionId).ToList();
        return new RunnerResetApplyResult(ticket.OperationId, runnerId, killed, failed);
    }

    private async Task<SessionRunnerState> RequireDrainingAsync(string runnerId, CancellationToken ct)
    {
        var row = await store.FindStateAsync(runnerId, ct);
        if (row is not { Draining: true })
            throw new ConflictException($"Runner '{runnerId}' is not draining.",
                PhoneHomeProblemTypes.RunnerNotDraining);
        return row;
    }

    public async Task ForceAsync(string runnerId, string reason, CancellationToken ct)
    {
        var row = await RequireDrainingAsync(runnerId, ct);
        var sessions = await store.ListBoundSessionsAsync(runnerId, ct);
        // CARD-2438: a retired runner cannot confirm a late kill. Close any leftover
        // Stopping rows but preserve the original retirement stamp.
        if (row.RetiredAt is null || sessions.Count > 0)
        {
            FailBoundSessions(runnerId, reason, sessions, clock.GetUtcNow());
            await unitOfWork.SaveAsync(ct);
        }
        if (row.RetiredAt is not null) return;
        await TrySendLegacyRetireAsync(runnerId, reason, ct);
        await StampAsync(row, clock.GetUtcNow(), $"forced:{reason}", ct);
    }

    private void FailBoundSessions(
        string runnerId, string reason, List<AgentSession> sessions, DateTimeOffset now,
        string? incidentMessage = null)
    {
        foreach (var session in sessions)
        {
            session.Status = SessionStatus.Failed;
            session.FailureReason = $"{RetiredByOperator(runnerId)} {reason}";
            session.TerminationSource = SessionTerminationSource.SystemRequest;
            session.EndedAt = now.UtcDateTime;
        }
        store.AddIncident(new AgentIncident
        {
            Id = Guid.NewGuid(),
            SessionId = sessions.FirstOrDefault()?.Id,
            Kind = AgentIncidentKind.RunnerForceRetired,
            Severity = AlertSeverity.Warning,
            Message = incidentMessage ?? $"Runner {runnerId} retired by operator: {reason}",
            CreatedAt = now.UtcDateTime,
        });
    }

    // Sends the reset's forced retire before any save. Already retired, phone-home unavailable, no live client, or
    // ServiceUnavailable conflicts and leaves the row unstamped.
    private async Task SendResetRetireAsync(string runnerId, string reason, CancellationToken ct)
    {
        if (directory is not IPhoneHomeRunnerDirectory phoneHome
            || !phoneHome.Status(runnerId).Available
            || phoneHome.TryGetLiveClient(runnerId) is not { } client)
            throw new ConflictException(
                $"Runner {runnerId} forced retire was not sent; reset refused.", RetireNotSent);
        try
        {
            await client.RetireAsync(true, reason, ct);
        }
        catch (ServiceUnavailableException ex)
        {
            logger.LogWarning(ex, "Runner {RunnerId} disconnected during forced retirement", runnerId);
            throw new ConflictException(
                $"Runner {runnerId} forced retire was not sent; reset refused.", ex, RetireNotSent);
        }
    }

    private async Task TrySendLegacyRetireAsync(string runnerId, string reason, CancellationToken ct)
    {
        if (directory is IPhoneHomeRunnerDirectory phoneHome
            && phoneHome.Status(runnerId).Available
            && phoneHome.TryGetLiveClient(runnerId) is { } client)
        {
            try
            {
                await client.RetireAsync(true, reason, ct);
            }
            catch (ServiceUnavailableException ex)
            {
                logger.LogWarning(ex, "Runner {RunnerId} disconnected during forced retirement", runnerId);
            }
        }
    }

    /// <summary>The durable audit of an applied reset: requester, reason, and each session with its age and server side.</summary>
    internal static string ResetAuditMessage(string runnerId, string reason, string requester, RunnerResetCensus census) =>
        $"Runner {runnerId} reset by operator {requester}: {reason}. Sessions: "
        + (census.Sessions.Count == 0
            ? "none"
            : string.Join(", ", census.Sessions.Select(session => FormattableString.Invariant(
                $"{session.SessionId:D} age={session.AgeHours:F1}h server={session.Server}"))))
        + (census.AllowYounger ? ". allowYounger previewed." : ".");

    /// <summary>
    /// CARD-2436 D-3: one <see cref="AttentionKind.OperatorRunnerReset"/> row per
    /// <see cref="AgentIncidentKind.RunnerForceRetired"/> incident since <paramref name="since"/>. The incident is Warning, so
    /// the recent-incident projection (Error and above) never shows it.
    /// </summary>
    public static IEnumerable<AttentionItemDto> ResetAttention(IEnumerable<AgentIncident> incidents, DateTime since) =>
        incidents
            .Where(incident => incident.Kind == AgentIncidentKind.RunnerForceRetired && incident.CreatedAt >= since)
            .OrderByDescending(incident => incident.CreatedAt)
            .Select(incident => new AttentionItemDto(
                AttentionKind.OperatorRunnerReset, incident.Severity, null, incident.SessionId, incident.AgentId, null,
                "Operator runner reset",
                "A runner was force-retired in the last 24h; its live sessions were killed.",
                incident.Message ?? "",
                incident.CreatedAt, null, [],
                ConditionKey: $"operator-runner-reset:{incident.Id:N}"));

    private RunnerResetPreviewStore Previews() =>
        previews ?? throw new InvalidOperationException("The runner reset preview store is not registered.");

    private async Task<RunnerResetCensus> CensusAsync(string runnerId, RunnerResetAdmission admission, bool allowYounger,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var inventory = await directory.GetInventoryAsync(runnerId, ct);
        var listed = inventory is RunnerInventory.Available available
            ? available.Sessions.Where(session => session.Status != "Exited").ToList()
            : [];
        var rows = (await store.ListResetSessionsAsync(runnerId, listed.Select(session => session.SessionId).ToList(), ct))
            .ToDictionary(row => row.SessionId);
        var queued = await store.ListQueuedUnboundTaskIdsAsync(runnerId, ct);

        var sessions = new List<RunnerResetSession>();
        foreach (var live in listed)
        {
            rows.Remove(live.SessionId, out var row);
            sessions.Add(Judge(live.SessionId, row, Utc(live.StartedAt), live.Status, live.AgentStatus, now, admission, allowYounger));
        }
        // A server row the runner does not list (or every row, when the inventory is unavailable) keeps the server's clock.
        foreach (var row in rows.Values)
            sessions.Add(Judge(row.SessionId, row, Utc(row.StartedAt), null, null, now, admission, allowYounger));
        sessions.Sort((a, b) => a.SessionId.CompareTo(b.SessionId));
        queued.Sort();
        return new RunnerResetCensus(runnerId, admission, allowYounger, inventory is RunnerInventory.Available, sessions, queued);
    }

    private static RunnerResetSession Judge(Guid sessionId, RunnerResetSessionRow? row, DateTime startedAt, string? runnerStatus,
        string? agentStatus, DateTime now, RunnerResetAdmission admission, bool allowYounger)
    {
        var age = now - startedAt;
        var young = age < MinimumSessionAge;
        var tasks = row?.Tasks ?? [];
        var alwaysOn = row?.AlwaysOn ?? false;
        string? refusal = null;
        if (young && !allowYounger)
            refusal = FormattableString.Invariant($"session {sessionId:D} is {age.TotalHours:F1}h old, under 24h");
        else if (admission == RunnerResetAdmission.Stale)
        {
            var busy = tasks.FirstOrDefault(task => task.Status is AgentTaskStatus.Working or AgentTaskStatus.Blocked);
            if (busy is not null)
                refusal = $"session {sessionId:D} task {busy.TaskId:D} is {busy.Status}";
            else if (alwaysOn)
                refusal = $"session {sessionId:D} is an AlwaysOn seat";
            else if (row is null && string.Equals(agentStatus, "blocked", StringComparison.OrdinalIgnoreCase))
                refusal = $"session {sessionId:D} is blocked on the runner";
        }
        return new RunnerResetSession(sessionId, row is not null, startedAt, Math.Round(age.TotalHours, 2), runnerStatus,
            agentStatus, row?.Status, tasks, alwaysOn, young, refusal) { ServerRow = row };
    }

    private static DateTime Utc(DateTime value) =>
        value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private async Task<bool> ClearIdleAsync(SessionRunnerState row, DateTimeOffset now, CancellationToken ct)
    {
        if (row.IdleObservedAt is null)
            return false;
        row.IdleObservedAt = null;
        row.UpdatedAt = now;
        await SaveAndMirrorAsync(row, ct);
        return false;
    }

    private async Task StampAsync(SessionRunnerState row, DateTimeOffset now, string reason, CancellationToken ct)
    {
        Stamp(row, now, reason);
        await SaveAndMirrorAsync(row, ct);
    }

    private static void Stamp(SessionRunnerState row, DateTimeOffset now, string reason)
    {
        row.RetiredAt = now;
        row.RetireReason = reason;
        row.UpdatedAt = now;
    }

    private void Mirror(SessionRunnerState row)
    {
        if (directory is IPhoneHomeRunnerDirectory phoneHome)
            phoneHome.ApplyState(row.RunnerId, RunnerStateService.ToState(row));
        if (row.RetiredAt is not null)
            OrchestratorInstructionsSignal.Fire(services, $"runner-retire {row.RunnerId}");
    }

    private async Task SaveAndMirrorAsync(SessionRunnerState row, CancellationToken ct)
    {
        await unitOfWork.SaveAsync(ct);
        Mirror(row);
    }
}
