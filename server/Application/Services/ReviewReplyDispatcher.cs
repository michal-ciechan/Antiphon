using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>Review reply authority is the typed, durable producer queue correlation.</summary>
public sealed class ReviewReplyDispatcher(
    IServiceScopeFactory scopeFactory, TimeProvider timeProvider, ILogger<ReviewReplyDispatcher> logger)
{
    public int PendingCount(Guid sessionId)
    {
        using var scope = scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewReplyStore>();
        var cutoff = timeProvider.GetUtcNow().UtcDateTime.AddMinutes(-60);
        return store.CountPending(sessionId, cutoff);
    }

    public async Task OnTurnEndAsync(Guid sessionId, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewReplyStore>();
        var boundary = await store.FindLatestBoundaryAsync(sessionId, ct);
        if (boundary is not null) await DispatchAsync(sessionId, boundary.Value, ct);
    }

    internal async Task OnTranscriptActionAsync(Guid sessionId, long triggerSequence, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewReplyStore>();
        var boundary = await store.FindActionBoundaryAsync(sessionId, triggerSequence, ct);
        if (boundary is not null) await DispatchAsync(sessionId, boundary.Value, ct);
    }

    private async Task DispatchAsync(Guid sessionId, long boundary, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewReplyStore>();
        var prompt = await store.FindOwningPromptAsync(sessionId, boundary, ct);
        if (prompt?.Text is not { } promptText) return;
        var (body, apiError) = await ExtractTurnResponseAsync(store, sessionId, prompt.Sequence, ct);
        if (apiError || string.IsNullOrWhiteSpace(body)) return;
        var cutoff = timeProvider.GetUtcNow().UtcDateTime.AddMinutes(-60);
        var rows = await store.ReadCandidatesAsync(sessionId, cutoff, ct);
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var writer = scope.ServiceProvider.GetRequiredService<ISetBasedWriter>();
        foreach (var candidate in rows)
        {
            if (candidate.ReviewThreadId is not { } target)
            {
                logger.LogWarning("Legacy review correlation {QueueId} in session {SessionId} has no durable target; explicit redispatch required",
                    candidate.Id, sessionId);
                continue;
            }
            if (candidate.ConversationKey != $"review:{target}"
                || !PromptSubmissionMatch.IsConfirmedBy(candidate.Body, promptText)
                || !PromptSubmissionMatch.IsCompleteIn(candidate.Body, promptText)) continue;
            await using var tx = await unitOfWork.BeginAsync(ct, joinExisting: false);
            var now = timeProvider.GetUtcNow().UtcDateTime;
            // The conditional update serializes sweep/action races; rollback also rolls back
            // consumption if comment insertion or thread update fails.
            var consumed = await writer.UpdateAsync<SessionQueuedMessage>(m => m.Id == candidate.Id
                && m.ReviewReplyConsumedAt == null && m.ReviewThreadId == target
                && m.AgentSessionId == sessionId && m.Origin == QueuedMessageOrigin.Channel
                && m.ConversationKey == candidate.ConversationKey && m.Body == candidate.Body,
                [ColumnValue<SessionQueuedMessage>.Of(m => m.ReviewReplyConsumedAt, (DateTime?)now)], ct);
            if (consumed == 0) { await tx.RollbackAsync(ct); continue; }
            var thread = await store.FindThreadAsync(target, ct);
            if (thread is null) { await tx.RollbackAsync(ct); continue; }
            if (!ChannelContracts.IsNoReply(body))
                store.AddComment(new ReviewComment { Id = Guid.NewGuid(), ThreadId = target,
                    Author = ReviewCommentAuthor.Agent, Body = body, CreatedAt = now });
            thread.Status = ReviewThreadStatus.AwaitingHuman;
            thread.UpdatedAt = now;
            await unitOfWork.SaveAsync(ct);
            await tx.CommitAsync(ct);
            if (scope.ServiceProvider.GetService<IEventBus>() is { } bus)
                await bus.PublishToAllAsync("ReviewThreadChanged", new { threadId = target }, ct);
        }
    }
    // Turn response = assistant text from the prompt to the NEXT prompt (open upper bound — the
    // stop marker can precede the text; see ChannelReplyDispatcher for the live misses behind this).
    // Also returns whether the window contains an API-error stub (CARD-0071 S8), which the caller
    // withholds the whole turn on. Stub rows are additionally excluded from the join so no refactor
    // of the withhold can ever let the error string ride out inside a review comment.
    private static async Task<(string? Text, bool ContainsApiErrorStub)> ExtractTurnResponseAsync(
        IReviewReplyStore store, Guid sessionId, long promptSeq, CancellationToken ct)
    {
        var entries = await store.ReadAssistantTextAsync(sessionId, promptSeq, ct);
        var containsStub = entries.Any(t => TranscriptKinds.IsApiErrorStub(t.Kind, t.IsApiError));
        var joined = string.Join("\n\n", entries
            .Where(t => !TranscriptKinds.IsApiErrorStub(t.Kind, t.IsApiError))
            .Select(t => t.Text)
            .Where(t => !string.IsNullOrWhiteSpace(t)));
        return (string.IsNullOrWhiteSpace(joined) ? null : joined.Trim(), containsStub);
    }

}
