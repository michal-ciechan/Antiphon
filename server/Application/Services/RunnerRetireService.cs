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
    // CARD-2436 S1 red scaffold: the reset API surface without its behaviour.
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

    public Task<RunnerResetPreview> PreviewAsync(string runnerId, RunnerResetAdmission admission, bool allowYounger,
        string reason, string requester, CancellationToken ct) => throw new NotImplementedException(previews?.ToString());

    public Task<RunnerResetApplyResult> ApplyAsync(string runnerId, string? operationId, bool allowYounger, CancellationToken ct) =>
        throw new NotImplementedException();

    public static IEnumerable<Dtos.AttentionItemDto> ResetAttention(IEnumerable<AgentIncident> incidents, DateTime since) => [];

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
                await StampAsync(row, now, "idle_disconnected", ct);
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
        catch (ConflictException ex) when (ex.Code == PhoneHomeProblemTypes.RunnerBusy)
        {
            await ClearIdleAsync(row, now, ct);
            return false;
        }
        await StampAsync(row, clock.GetUtcNow(), "idle", ct);
        return true;
    }

    public async Task ForceAsync(string runnerId, string reason, CancellationToken ct)
    {
        var row = await store.FindStateAsync(runnerId, ct);
        if (row is not { Draining: true })
            throw new ConflictException($"Runner '{runnerId}' is not draining.",
                PhoneHomeProblemTypes.RunnerNotDraining);
        if (row.RetiredAt is not null)
            return;

        var now = clock.GetUtcNow();
        var sessions = await store.ListBoundSessionsAsync(runnerId, ct);
        foreach (var session in sessions)
        {
            session.Status = SessionStatus.Failed;
            session.FailureReason = $"runner {runnerId} retired by operator: {reason}";
            session.TerminationSource = SessionTerminationSource.SystemRequest;
            session.EndedAt = now.UtcDateTime;
        }
        store.AddIncident(new AgentIncident
        {
            Id = Guid.NewGuid(),
            SessionId = sessions.FirstOrDefault()?.Id,
            Kind = AgentIncidentKind.RunnerForceRetired,
            Severity = AlertSeverity.Warning,
            Message = $"Runner {runnerId} retired by operator: {reason}",
            CreatedAt = now.UtcDateTime,
        });
        await unitOfWork.SaveAsync(ct);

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
        await StampAsync(row, clock.GetUtcNow(), $"forced:{reason}", ct);
    }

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
        row.RetiredAt = now;
        row.RetireReason = reason;
        row.UpdatedAt = now;
        await SaveAndMirrorAsync(row, ct);
        OrchestratorInstructionsSignal.Fire(services, $"runner-retire {row.RunnerId}");
    }

    private async Task SaveAndMirrorAsync(SessionRunnerState row, CancellationToken ct)
    {
        await unitOfWork.SaveAsync(ct);
        if (directory is IPhoneHomeRunnerDirectory phoneHome)
            phoneHome.ApplyState(row.RunnerId, RunnerStateService.ToState(row));
    }
}
