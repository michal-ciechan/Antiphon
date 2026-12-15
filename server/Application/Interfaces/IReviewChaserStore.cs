using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>GitHub #284: where each review chaser stands, and the <c>review.digest.ready</c> event of a digest.</summary>
public interface IReviewChaserStore
{
    Task<ReviewChaserState?> FindAsync(string kind, string target, CancellationToken ct);

    /// <summary>
    /// Saves the state; a digest event goes on the review outbox in the same save (when review events are on), as
    /// <paramref name="eventType"/> (default <c>review.digest.ready</c>; GitHub #288 nudges are <c>review.nudge.sent</c>).
    /// </summary>
    Task SaveAsync(ReviewChaserState state, object? digestEvent, CancellationToken ct, string? eventType = null);
}
