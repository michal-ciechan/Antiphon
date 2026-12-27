using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9, round (d): the stalled run-attempt read behind <c>RunAttemptStallDetector</c>.</summary>
public interface IRunAttemptStallStore
{
    /// <summary>
    /// Open attempts whose last event is before <paramref name="cutoff"/>, oldest event first, tracked and with their
    /// session loaded, so the detector's changes are saved through the unit of work: those in <c>StreamingTurn</c>, and
    /// those in <c>AwaitingInput</c> whose own prompt was never typed (CARD-2785).
    /// </summary>
    Task<List<RunAttempt>> LoadStalledAsync(DateTime cutoff, CancellationToken ct);

    /// <summary>
    /// CARD-2785: running sessions of <c>AwaitingInput</c> attempts whose own prompt still waits in the queue, or was
    /// typed at or after <paramref name="typedSince"/> with an unknown result.
    /// </summary>
    Task<List<Guid>> ListSessionsAwaitingOwnPromptAsync(DateTime typedSince, CancellationToken ct);
}
