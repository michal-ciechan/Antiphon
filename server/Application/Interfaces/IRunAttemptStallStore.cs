using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9, round (d): the stalled run-attempt read behind <c>RunAttemptStallDetector</c>.</summary>
public interface IRunAttemptStallStore
{
    /// <summary>
    /// Open <c>StreamingTurn</c> attempts whose last event is before <paramref name="cutoff"/>, oldest event first,
    /// tracked and with their session loaded, so the detector's changes are saved through the unit of work.
    /// </summary>
    Task<List<RunAttempt>> LoadStalledAsync(DateTime cutoff, CancellationToken ct);
}
