using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IReviewReplyStore
{
    int CountPending(Guid sessionId, DateTime cutoff);
    Task<long?> FindLatestBoundaryAsync(Guid sessionId, CancellationToken ct);
    Task<long?> FindActionBoundaryAsync(Guid sessionId, long triggerSequence, CancellationToken ct);
    Task<TranscriptEntry?> FindOwningPromptAsync(Guid sessionId, long boundary, CancellationToken ct);
    Task<IReadOnlyList<ReviewReplyText>> ReadAssistantTextAsync(Guid sessionId, long promptSequence, CancellationToken ct);
    Task<IReadOnlyList<SessionQueuedMessage>> ReadCandidatesAsync(Guid sessionId, DateTime cutoff, CancellationToken ct);
    Task<ReviewThread?> FindThreadAsync(Guid id, CancellationToken ct);
    void AddComment(ReviewComment comment);
}

public sealed record ReviewReplyText(string? Text, string Kind, bool? IsApiError);
