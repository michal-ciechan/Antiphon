namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9, round (d): the open-task read behind <c>ScheduledDelegates.IsOpenAsync</c>.</summary>
public interface IScheduledDelegatesStore
{
    /// <summary>Whether the task exists and is neither Succeeded, Failed nor Canceled.</summary>
    Task<bool> IsTaskOpenAsync(Guid taskId, CancellationToken ct);
}
