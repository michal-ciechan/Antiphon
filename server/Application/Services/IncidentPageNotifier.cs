using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0338 S3: pages every DigestEnabled channel once per Critical incident kind in
/// <see cref="DigestSettings.WakeOnIncidentKinds"/> on an AlwaysOn channel-bound agent.
/// Deduped by <c>AgentIncident.HumanNotifiedAt</c> (not an ack). ProviderCapacity is never
/// paged — CARD-0281 already sent the capacity notice.
/// CARD-1729 Phase 9: the reads go through <see cref="IIncidentPageStore"/> and each stamp is saved through <see cref="IUnitOfWork"/>.
/// </summary>
public sealed class IncidentPageNotifier
{
    internal const string ProviderCapacityReason = IIncidentPageStore.ProviderCapacityReason;

    private readonly IIncidentPageStore _store;
    private readonly IUnitOfWork _work;
    private readonly ChatChannelService _channels;
    private readonly DigestSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<IncidentPageNotifier> _logger;

    public IncidentPageNotifier(
        IIncidentPageStore store,
        IUnitOfWork work,
        ChatChannelService channels,
        IOptions<DigestSettings> settings,
        TimeProvider time,
        ILogger<IncidentPageNotifier> logger)
    {
        _store = store;
        _work = work;
        _channels = channels;
        _settings = settings.Value;
        _time = time;
        _logger = logger;
    }

    public async Task SweepAsync(CancellationToken ct)
    {
        var kinds = _settings.WakeOnIncidentKinds;
        if (kinds is null || kinds.Count == 0)
            return;

        var channelIds = await _store.ListDigestChannelIdsAsync(ct);
        if (channelIds.Count == 0)
            return;

        var cutoff = _time.GetUtcNow().UtcDateTime.AddHours(-24);
        var candidates = await _store.ListCandidatesAsync(kinds, cutoff, ct);
        if (candidates.Count == 0)
            return;

        var agentIds = candidates.Select(i => i.AgentId!.Value).Distinct().ToList();
        var alwaysOn = await _store.ListAlwaysOnAgentsAsync(agentIds, ct);
        if (alwaysOn.Count == 0)
            return;

        var alwaysOnIds = alwaysOn.Select(a => a.Id).ToList();
        var boundIds = await _store.ListBoundAgentIdsAsync(alwaysOnIds, ct);
        if (boundIds.Count == 0)
            return;

        var names = alwaysOn.ToDictionary(a => a.Id, a => a.Name);
        var now = _time.GetUtcNow().UtcDateTime;
        var forgotten = false;
        foreach (var listed in candidates.Where(i => boundIds.Contains(i.AgentId!.Value)))
        {
            // A failed incident took the tracked state of the others with it: read this one again.
            var incident = forgotten
                ? (await _store.ListCandidatesAsync(kinds, cutoff, ct)).SingleOrDefault(i => i.Id == listed.Id)
                : listed;
            if (incident is null)
                continue;
            var agentName = names.GetValueOrDefault(incident.AgentId!.Value, "agent");
            var ping = AwayDigestFormatter.FormatIncidentPing(
                agentName,
                incident.Kind,
                incident.Message,
                incident.FailureReason,
                incident.CreatedAt,
                _settings,
                incident.AgentId);
            try
            {
                foreach (var channelId in channelIds)
                    await _channels.SendAsync(channelId, ping, ct);
                forgotten |= await NotificationReceipt.SaveAsync(_work, async again =>
                {
                    var row = again
                        ? (await _store.ListCandidatesAsync(kinds, cutoff, ct)).SingleOrDefault(i => i.Id == incident.Id)
                        : incident;
                    if (row is not null)
                        row.HumanNotifiedAt = now;
                }, _logger, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // CARD-2866: an unsaved stamp would fail the save of every later incident, which is then paged again.
                _work.Discard();
                forgotten = true;
                _logger.LogWarning(ex,
                    "Incident ping for {IncidentId} ({Kind}) on agent {AgentId} failed",
                    incident.Id, incident.Kind, incident.AgentId);
            }
        }
    }
}
