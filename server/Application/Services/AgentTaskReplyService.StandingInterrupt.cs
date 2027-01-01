using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Services;

public sealed partial class AgentTaskReplyService
{
    // A standing session has no task event. RuntimeActionKey uniquely identifies the request on
    // this session. The refine: marker keeps the same transcript-only delivery rules as tasks.
    private sealed record StandingInterrupt(AgentSession Session, SessionQueuedMessage Row, string Prefix)
    {
        public long? Prompt { get; set; }
    }

    public async Task<SessionQueueDto> InterruptStandingAsync(
        Guid sessionId, EnqueueMessageRequest request, CancellationToken ct)
    {
        if (!request.InterruptCurrentTurn || request.Mode != MessageSendMode.WhenIdle)
            throw new ValidationException("mode", "An explicit interrupt requires WhenIdle delivery.");
        if (request.RequestId == Guid.Empty)
            throw new ValidationException("requestId", "Use a nonempty request id.");

        await using var scope = _scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<IAgentTaskReplyStore>();
        var queue = services.GetRequiredService<SessionMessageQueueService>();
        var requestId = request.RequestId ?? Guid.NewGuid();
        var key = $"standing-interrupt:{requestId:N}";
        // Serialize replay, enqueue and evaluation with one another and with task settlement.
        var gate = await EnterSettleAsync(sessionId, "standing-interrupt", ct);
        try
        {
            var row = await db.FindStandingInterruptTrackedAsync(sessionId, key, ct);
            if (row is null)
            {
                var session = await db.FindStandingGrokAsync(sessionId, ct)
                    ?? throw new ConflictException("Choose the current running session of a standing Grok agent without a task.",
                        "standing_interrupt_ineligible");
                var prefix = $"{MidTurnInterruptPolicy.ConversationKeyPrefix}standing:{sessionId:N}:{session.StartedAt.Ticks}:";
                var prompt = await db.CurrentPromptSequenceAsync(sessionId, ct);
                await queue.EnqueueAsync(sessionId, request.Body, MessageSendMode.WhenIdle, ct,
                    conversationKey: prefix, runtimeActionKey: key);
                row = await db.FindStandingInterruptTrackedAsync(sessionId, key, ct)
                    ?? throw new ConflictException("The session changed before the interrupt. No key was sent.");
                var standing = new StandingInterrupt(session, row, prefix) { Prompt = prompt };
                await EvaluateInterruptAsync(services, db, queue, null, standing, sessionId, requestId, ct);
            }

            // Losing the caller between enqueue and evaluation leaves an unstamped row. Never
            // turn a replay of that request into a fresh attempt against a later turn.
            var detail = row.ConversationKey ?? "";
            var start = detail.IndexOf(MidTurnInterruptStamp.Prefix, StringComparison.Ordinal);
            var written = "refused:not-attempted";
            long? interrupted = null;
            if (start >= 0 && MidTurnInterruptStamp.TryRead(detail[start..], out _, out var result, out _, out _, out var promptId))
            {
                written = result;
                if (result is ConditionalInputOutcomes.Written or MidTurnInterruptStamp.KeyUnknown)
                    interrupted = promptId;
            }
            return (await queue.GetQueueAsync(sessionId, ct)) with
            {
                InterruptWritten = written,
                InterruptedPromptSequence = interrupted,
                RefinementDelivered = MidTurnInterruptPolicy.ReadRefinementDelivered(row.DeliveryVerdict),
            };
        }
        finally
        {
            ExitSettle(sessionId, gate);
        }
    }
}
