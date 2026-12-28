using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9, round (d): the stalled run-attempt read behind <c>RunAttemptStallDetector</c>.</summary>
public interface IRunAttemptStallStore
{
    /// <summary>
    /// Open attempts whose last event is before <paramref name="cutoff"/>, oldest event first, tracked and with their
    /// session loaded, so the detector's changes are saved through the unit of work: those in <c>StreamingTurn</c>, and
    /// those in <c>AwaitingInput</c> whose own prompt is still unsent in the queue, whatever was tried (CARD-2785), unless
    /// the transcript shows a prompt since the cutoff: a slash command, for one, does not move the attempt's last event.
    /// </summary>
    Task<List<RunAttempt>> LoadStalledAsync(DateTime cutoff, CancellationToken ct);

    /// <summary>Lock the sessions in id order and read their current start times outside the scan's tracker.</summary>
    Task<Dictionary<Guid, DateTime>> LockGenerationsAsync(Guid[] ids, CancellationToken ct);

    /// <summary>
    /// CARD-2785: running sessions of <c>AwaitingInput</c> attempts whose own prompt was never typed: still in the
    /// queue, without an attempt or a verdict.
    /// </summary>
    Task<List<Guid>> ListSessionsAwaitingOwnPromptAsync(CancellationToken ct);
}
