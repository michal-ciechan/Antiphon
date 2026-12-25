using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the two untracked reads behind <c>ParkedMessageSweepService</c>. The cancel itself
/// stays the queue's under-lock primitive.
/// </summary>
public interface IParkedMessageSweepStore
{
    /// <summary>
    /// Pending machine-origin rows at or past <paramref name="maxAttempts"/> delivery attempts, parked since at or
    /// before <paramref name="floor"/>, with no rules-refresh key, source task or non task-input conversation key, on a
    /// session whose Grok rules are neither Pending nor Failed and that has no Dispatched, Working or Blocked task.
    /// </summary>
    Task<List<ParkedMessageCandidate>> ListCandidatesAsync(int maxAttempts, DateTime floor, CancellationToken ct);

    /// <summary>
    /// The session's newest task dispatched no later than five seconds after <paramref name="messageCreatedAt"/>;
    /// null when none was.
    /// </summary>
    Task<ParkedMessageOwner?> ReadOwnerAsync(Guid sessionId, DateTime messageCreatedAt, CancellationToken ct);
}

public sealed record ParkedMessageCandidate(
    Guid Id,
    Guid SessionId,
    QueuedMessageOrigin Origin,
    int DeliveryAttempts,
    DateTime CreatedAt,
    DateTime? LastDeliveryStartedAt,
    string? ConversationKey,
    string Head);

public sealed record ParkedMessageOwner(Guid Id, AgentTaskStatus Status);
