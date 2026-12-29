using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Application.Dtos;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Sends one loud ping when a card is parked for a human decision, then stamps the card. CARD-1729 Phase 9: the
/// channel and card reads go through <see cref="IDecisionCardNotifierStore"/> and the stamp is saved through the
/// scope's <see cref="IUnitOfWork"/>.
/// </summary>
public sealed class DecisionCardNotifier
{
    private readonly IDecisionCardNotifierStore _store;
    private readonly IUnitOfWork _work;
    private readonly AttentionService _attention;
    private readonly ChatChannelService _channels;
    private readonly DigestSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<DecisionCardNotifier> _logger;

    public DecisionCardNotifier(IDecisionCardNotifierStore store, IUnitOfWork work, AttentionService attention,
        ChatChannelService channels, IOptions<DigestSettings> settings, TimeProvider time, ILogger<DecisionCardNotifier> logger)
    { _store = store; _work = work; _attention = attention; _channels = channels; _settings = settings.Value; _time = time; _logger = logger; }

    public async Task SweepAsync(CancellationToken ct)
    {
        if (!_settings.WakeOnDecision) return;
        var channelIds = await _store.ListDigestChannelIdsAsync(ct);
        if (channelIds.Count == 0) return;

        var attention = await _attention.GetAsync(ct);
        var decisions = attention.Items
            .Where(item => item.Kind == AttentionKind.CardNeedsDecision && item.CardId is not null && item.SinceUtc is not null)
            .ToDictionary(item => item.CardId!.Value);
        if (decisions.Count == 0) return;

        var cards = await _store.ListDecisionCardsAsync(decisions.Keys, ct);
        var forgotten = false;
        foreach (var listed in cards)
        {
            // A failed card took the tracked state of the others with it: read this one again.
            var card = forgotten
                ? (await _store.ListDecisionCardsAsync([listed.Id], ct)).SingleOrDefault()
                : listed;
            if (card is null) continue;
            var item = decisions[card.Id];
            if (card.DecisionNotifiedAt is not null && card.DecisionNotifiedAt >= item.SinceUtc) continue;
            try
            {
                // Send all configured channels before the shared stamp. A failed send leaves the
                // stamp unset, so the next tick retries rather than losing the decision question.
                // Stamped with the time before the send: a question asked during it is newer and still gets its ping.
                var askedBefore = _time.GetUtcNow().UtcDateTime;
                foreach (var channelId in channelIds)
                    await _channels.SendAsync(channelId, AwayDigestFormatter.FormatDecisionPing(item, _settings), ct);
                forgotten |= await NotificationReceipt.SaveAsync(_work, async again =>
                {
                    var row = again ? (await _store.ListDecisionCardsAsync([card.Id], ct)).SingleOrDefault() : card;
                    if (row is not null)
                        row.DecisionNotifiedAt = askedBefore;
                }, _logger, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // CARD-2866: an unsaved stamp would fail the save of every later card, which is then pinged again.
                _work.Discard();
                forgotten = true;
                _logger.LogWarning(ex, "Decision card ping for {CardId} failed", card.Id);
            }
        }
    }
}
