using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9: in-memory <see cref="IProviderSignInIncidentStore"/>. Queries see only committed rows, as EF
/// queries do not see an added, unsaved entity; <see cref="AddPending"/> lands in <see cref="Pending"/> until a test
/// calls <see cref="SaveChanges"/> (the caller's save).
/// </summary>
internal sealed class InMemoryProviderSignInIncidentStore : IProviderSignInIncidentStore
{
    public InMemoryRows<AgentIncident> Incidents { get; } = new(incident => incident.Id);
    public InMemoryRows<AgentSession> Sessions { get; } = new(session => session.Id);
    public List<AgentIncident> Pending { get; } = [];

    public Task<DateTime?> LatestEpisodeIncidentAtAsync(string episodeKey, CancellationToken ct) =>
        Task.FromResult(Incidents.Snapshot()
            .Where(i => i.Kind == AgentIncidentKind.ProviderSignInRequired
                && string.Equals(i.FailureReason, episodeKey, StringComparison.Ordinal))
            .OrderByDescending(i => i.CreatedAt)
            .Select(i => (DateTime?)i.CreatedAt)
            .FirstOrDefault());

    public Task<bool> RegistryGrokRunningSinceAsync(DateTime after, CancellationToken ct) =>
        Task.FromResult(Sessions.Any(s => s.AgentKind == AgentKind.Grok
            && s.TuiProfileRevisionId == null
            && s.Status == SessionStatus.Running
            && s.CreatedAt > after));

    public void AddPending(AgentIncident incident) => Pending.Add(incident);

    public void SaveChanges()
    {
        foreach (var incident in Pending)
            Incidents.Insert(incident);
        Pending.Clear();
    }
}
