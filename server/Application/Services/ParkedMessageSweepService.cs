using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0091: discards machine-origin parked messages once their session has no open task. This
/// deliberately reads durable queue/task rows only; session state and transcript liveness are not
/// evidence that a message is stale.
///
/// <para>CARD-1729 Phase 9: the candidate and owner reads go through <see cref="IParkedMessageSweepStore"/> (both
/// untracked, as before); the cancel stays <see cref="SessionMessageQueueService.CancelParkedIfStaleAsync"/>.</para>
/// </summary>
public sealed class ParkedMessageSweepService
{
    private readonly IParkedMessageSweepStore _store;
    private readonly SessionMessageQueueService _queue;
    private readonly ParkedMessageSweepSettings _settings;
    private readonly SupervisionSettings _supervision;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ParkedMessageSweepService> _logger;

    public ParkedMessageSweepService(
        IParkedMessageSweepStore store,
        SessionMessageQueueService queue,
        IOptions<ParkedMessageSweepSettings> settings,
        IOptions<SupervisionSettings> supervision,
        TimeProvider timeProvider,
        ILogger<ParkedMessageSweepService> logger)
    {
        _store = store;
        _queue = queue;
        _settings = settings.Value;
        _supervision = supervision.Value;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>Runs one pass and returns the count of rows actually canceled.</summary>
    public async Task<int> ScanAsync(CancellationToken ct)
    {
        if (!_settings.Enabled)
            return 0;

        var maxAttempts = Math.Max(1, _supervision.DeliveryVerification.MaxDeliveryAttempts);
        var floor = _timeProvider.GetUtcNow().UtcDateTime
            - TimeSpan.FromMinutes(Math.Max(0, _settings.MinParkedMinutes));
        var candidates = await _store.ListCandidatesAsync(maxAttempts, floor, ct);

        // A task-input key is a delivery identity, not a live conversation. Accept only keys
        // produced by the input service; other keyed correlations still require human handling.
        candidates = candidates.Where(candidate => candidate.ConversationKey is null
            || AgentTaskInputService.TryParseConversationKey(candidate.ConversationKey, out _, out _))
            .ToList();

        var discarded = 0;
        foreach (var candidate in candidates)
        {
            try
            {
                var owner = await _store.ReadOwnerAsync(candidate.SessionId, candidate.CreatedAt, ct);

                if (_settings.DryRun)
                {
                    LogDiscard("Would discard", candidate, owner?.Id, owner?.Status);
                    continue;
                }

                if (await _queue.CancelParkedIfStaleAsync(candidate.SessionId, candidate.Id, ct))
                {
                    discarded++;
                    LogDiscard("Discarded", candidate, owner?.Id, owner?.Status);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Parked-message sweep failed for message {MessageId} on session {SessionId}",
                    candidate.Id,
                    candidate.SessionId);
            }
        }

        if (discarded > 0)
            _logger.LogInformation("Parked-message sweep discarded {Count} stale message(s)", discarded);

        return discarded;
    }

    private void LogDiscard(
        string action,
        ParkedMessageCandidate candidate,
        Guid? owningTaskId,
        AgentTaskStatus? owningTaskStatus)
    {
        _logger.LogInformation(
            "{Action} parked message {MessageId} on session {SessionId}: Origin={Origin}, "
            + "DeliveryAttempts={DeliveryAttempts}, ParkedSinceUtc={ParkedSinceUtc:o}, "
            + "OwningTaskId={OwningTaskId}, OwningTaskStatus={OwningTaskStatus}, BodyHead={BodyHead}",
            action,
            candidate.Id,
            candidate.SessionId,
            candidate.Origin,
            candidate.DeliveryAttempts,
            candidate.LastDeliveryStartedAt ?? candidate.CreatedAt,
            owningTaskId,
            owningTaskStatus,
            candidate.Head);
    }
}
