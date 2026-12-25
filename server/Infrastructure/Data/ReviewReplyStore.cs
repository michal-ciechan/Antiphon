using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ReviewReplyStore(AppDbContext db) : IReviewReplyStore
{
    public int CountPending(Guid sessionId, DateTime cutoff) =>
        db.SessionQueuedMessages.Count(m => m.AgentSessionId == sessionId
            && m.Origin == QueuedMessageOrigin.Channel && m.ReviewThreadId != null
            && m.ReviewReplyConsumedAt == null && m.CreatedAt >= cutoff);

    public Task<long?> FindLatestBoundaryAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.TurnEnd)
            .MaxAsync(t => (long?)t.Sequence, ct);

    public Task<long?> FindActionBoundaryAsync(Guid sessionId, long triggerSequence, CancellationToken ct) =>
        TranscriptTurnWindow.FindActionBoundaryAsync(db, sessionId, triggerSequence, ct);

    public Task<TranscriptEntry?> FindOwningPromptAsync(Guid sessionId, long boundary, CancellationToken ct) =>
        TranscriptTurnWindow.FindOwningPromptAsync(db, sessionId, boundary, ct);

    public async Task<IReadOnlyList<ReviewReplyText>> ReadAssistantTextAsync(
        Guid sessionId, long promptSequence, CancellationToken ct)
    {
        var cap = await TranscriptTurnWindow.FindNextTurnOpeningPromptSeqAsync(db, sessionId, promptSequence, ct);
        var query = db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId
            && t.Kind == TranscriptKinds.AssistantText && t.Sequence > promptSequence);
        if (cap is long nextPrompt)
            query = query.Where(t => t.Sequence < nextPrompt);
        return await query.OrderBy(t => t.Sequence)
            .Select(t => new ReviewReplyText(t.Text, t.Kind, t.IsApiError)).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<SessionQueuedMessage>> ReadCandidatesAsync(
        Guid sessionId, DateTime cutoff, CancellationToken ct) =>
        await db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == sessionId
            && m.Origin == QueuedMessageOrigin.Channel && m.ReviewReplyConsumedAt == null
            && m.ConversationKey != null && m.ConversationKey.StartsWith("review:")
            && m.CreatedAt >= cutoff).OrderBy(m => m.Sequence).ToListAsync(ct);

    public Task<ReviewThread?> FindThreadAsync(Guid id, CancellationToken ct) =>
        db.ReviewThreads.SingleOrDefaultAsync(t => t.Id == id, ct);

    public void AddComment(ReviewComment comment) => db.ReviewComments.Add(comment);
}
