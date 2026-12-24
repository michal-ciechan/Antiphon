using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

/// <summary>Records current-attempt readiness without discarding late resource evidence.</summary>
public sealed class RemoteWorkspaceReadiness(IRemoteWorkspaceReadinessStore store, IUnitOfWork unitOfWork)
{
    public const string ReadyHold = "Held: prepared workspace is ready; awaiting dispatch admission.";

    public static bool IsInFlight(string? detail) =>
        detail?.StartsWith(DispatchHoldDetails.RemoteMirrorRequestedPrefix, StringComparison.Ordinal) == true;

    public static string CurrentDetail(AgentTaskStatus status, string? remotePath, string detail) =>
        status == AgentTaskStatus.Queued && !string.IsNullOrWhiteSpace(remotePath) && IsInFlight(detail)
            ? ReadyHold : detail;

    public async Task<bool> RecordPathAsync(Guid taskId, int attempt,
        string? runnerId, string? path, CancellationToken ct, string? slotId = null, int? slotGeneration = null,
        Guid? preparationId = null)
    {
        if (string.IsNullOrWhiteSpace(runnerId) || string.IsNullOrWhiteSpace(path)) return false;
        await using var transaction = await unitOfWork.BeginAsync(ct);
        var task = await store.ReadLockedTaskAsync(taskId, ct);
        // CARD-2140 S2: a direct slot lease (runner "desktop") belongs to a null-runner task only while that task
        // holds the slot sentinel, or replays the path it already recorded. An ordinary direct task never matches.
        var direct = task is not null && string.IsNullOrEmpty(task.RunnerId) && slotId is not null
            && runnerId == Antiphon.SessionRunner.Contracts.RunnerPlatformWire.DesktopId
            && (WindowsSlotCheckout.IsPending(task.WorktreePath) || task.RemoteWorktreePath == path);
        if (task is null || task.Attempt != attempt || task.RunnerId != runnerId && !direct
            || !string.IsNullOrWhiteSpace(task.RemoteWorktreePath) && task.RemoteWorktreePath != path)
            return false;
        if (task.Status is not (AgentTaskStatus.Queued or AgentTaskStatus.Canceled)) return false;
        if (slotId is not null)
        {
            if (preparationId is not Guid preparation || preparation == Guid.Empty || slotGeneration is null or <= 0)
                return false;
            // Only a successful reply owns a lease. Order successes under the task lock,
            // even with a frozen clock (Postgres stores microseconds). A replay keeps its history.
            var previous = await store.ReadLatestSlotLeaseAsync(taskId, ct);
            var detail = $"slot {slotId} generation {slotGeneration} task attempt {attempt} on runner '{runnerId}' preparation {preparation:D}";
            if (task.RemoteWorkspaceSlotId is not null && task.RemoteWorkspaceSlotReleasedAt is null)
                return task.RemoteWorktreePath == path && task.RemoteWorkspaceSlotId == slotId
                    && task.RemoteWorkspaceSlotGeneration == slotGeneration && previous?.Detail == detail;
            var now = DateTime.UtcNow;
            store.AddEvent(new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = taskId, Type = AgentTaskEventType.WorkspaceSlotLeased,
                Detail = detail, At = previous is null || now >= previous.At.AddTicks(10) ? now : previous.At.AddTicks(10),
            });
        }
        // A late canceled attempt may still own the path; it gains no ready transition.
        // D-4: the reported path replaces the pending sentinel in this same update. That is the slot
        // path, or the legacy mirror when the preparation decided legacy after the checkout decided
        // slot (A-1: the allow-list changed in between). A real card-task checkout (server2) is left as it is.
        await store.RecordPathAsync(taskId, attempt, direct ? null : runnerId, path, WindowsSlotCheckout.IsPending(task.WorktreePath),
            slotId, slotGeneration, ct);
        var latest = await store.ReadLatestDispatchEventAsync(taskId, ct);
        var ready = task.Status == AgentTaskStatus.Queued && latest?.Type == AgentTaskEventType.Held && IsInFlight(latest.Detail);
        if (ready)
        {
            var now = DateTime.UtcNow;
            store.AddEvent(new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = taskId, Type = AgentTaskEventType.Held, Detail = ReadyHold,
                At = now > latest!.At ? now : latest.At.AddTicks(10),
            });
        }
        if (ready || slotId is not null)
            await unitOfWork.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    /// <summary>The hint has its own failure boundary, after the capturing transaction commits.</summary>
    public async Task PublishAsync(Guid taskId, int attempt, string? runnerId,
        IEventBus events, ILogger logger, CancellationToken ct)
    {
        if (unitOfWork.InTransaction) return;
        try
        {
            var ready = await store.ReadReadyTaskAsync(taskId, attempt, runnerId, ct);
            if (ready is not null)
                await events.PublishToAllAsync("AgentTaskChanged", new { taskId = ready.Id, rootId = ready.RootTaskId }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Prepared workspace notification failed for task {TaskId} attempt {Attempt}", taskId, attempt);
        }
    }
}
