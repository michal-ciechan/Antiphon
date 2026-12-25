using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9: the rows the provider-sign-in incident helpers (<c>ProviderSignInIncident</c>,
/// <c>GrokSignInIncident</c>) read and stage. The store shares its caller's unit of work: <see cref="AddPending"/>
/// is committed by the caller's own save, as the helpers' direct context writes were.
/// </summary>
public interface IProviderSignInIncidentStore
{
    /// <summary>When the newest ProviderSignInRequired incident whose failure reason is exactly <paramref name="episodeKey"/> was created, or null.</summary>
    Task<DateTime?> LatestEpisodeIncidentAtAsync(string episodeKey, CancellationToken ct);

    /// <summary>
    /// Whether a registry-path Grok session (no TUI profile revision) created after <paramref name="after"/> is
    /// Running: the event that closes a Grok sign-in episode.
    /// </summary>
    Task<bool> RegistryGrokRunningSinceAsync(DateTime after, CancellationToken ct);

    /// <summary>Stages an incident for the caller's next save.</summary>
    void AddPending(AgentIncident incident);
}
