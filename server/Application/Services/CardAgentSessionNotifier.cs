using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #182: <see cref="ICardAgentNotifier"/> through Antiphon's existing delivery. The card's agent is its running session
/// (the owner session first, else the newest), and a message is queued on it to be typed when it is idle
/// (<see cref="SessionMessageQueueService"/>, wait-until-idle), as a person's message from the web UI would be.
/// </summary>
public sealed class CardAgentSessionNotifier(CardService cards, SessionMessageQueueService queue, ILogger<CardAgentSessionNotifier> logger)
    : ICardAgentNotifier
{
    public async Task<Guid?> AttachedSessionAsync(Guid cardId, CancellationToken ct)
    {
        var card = await cards.GetByIdAsync(cardId, ct);
        return card.Sessions
            .Where(s => s.Status == SessionStatus.Running)
            .OrderByDescending(s => s.Id == card.OwnerSessionId)
            .ThenByDescending(s => s.StartedAt)
            .Select(s => (Guid?)s.Id)
            .FirstOrDefault();
    }

    public async Task<Guid?> TryNotifyAsync(Guid cardId, string message, CancellationToken ct)
    {
        if (await AttachedSessionAsync(cardId, ct) is not { } target)
            return null;
        try
        {
            await queue.EnqueueAsync(target, message, MessageSendMode.WhenIdle, ct, origin: QueuedMessageOrigin.Ui);
            return target;
        }
        catch (Exception ex) when (ex is HttpException or InvalidOperationException)
        {
            logger.LogWarning("Could not deliver a card message to agent session {Session} of card {Card}: {Message}", target, cardId, ex.Message);
            return null;
        }
    }
}
