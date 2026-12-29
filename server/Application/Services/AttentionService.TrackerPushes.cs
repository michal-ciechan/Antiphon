using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

public sealed partial class AttentionService
{
    /// <summary>
    /// CARD-2879: GitHub would not close the issue of a finished card, or open that of a reopened one. A full sync writes
    /// the refusal down; the row stands while card and issue differ. The client reads the issue's number out of the headline.
    /// </summary>
    private async Task<List<AttentionItemDto>> BuildTrackerPushRefusedAsync(CancellationToken ct) =>
        (await _store.ListRefusedPushesAsync(ct)).Select(r =>
        {
            var headline = !TrackerCardStatePushService.IsTerminal(r.Card)
                ? $"Open here, but issue {r.ExternalKey} is still closed on GitHub."
                : $"{(r.Card.Status == CardStatus.Canceled ? "Canceled" : "Done")} here, but issue {r.ExternalKey} is still open on GitHub.";
            return new AttentionItemDto(
                AttentionKind.TrackerPushRefused, AlertSeverity.Warning, null, null, null, null,
                $"{r.Card.Identifier} — {r.Card.Title}", headline,
                $"GitHub refused the change ({r.PushRefusal}). Every sync tries again.",
                r.PushRefusedAt, null, [AttentionAction.PushAgain, AttentionAction.OpenCard],
                CardId: r.CardId, BoardId: r.Card.BoardId, ConditionKey: $"tracker-push-refused:{r.CardId:D}");
        }).ToList();
}
