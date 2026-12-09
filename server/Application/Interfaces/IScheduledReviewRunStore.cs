namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9, round (d): the open-run read behind <c>ScheduledReviewRuns</c>.</summary>
public interface IScheduledReviewRunStore
{
    /// <summary>Whether the run exists and is Queued or Running.</summary>
    Task<bool> IsOpenAsync(Guid runId, CancellationToken ct);
}
