namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the two untracked reads behind <c>AppHostWatchdogStateAttentionService</c>; the
/// incidents go through <see cref="IAgentIncidentRecorder"/> and the caller's unit of work saves them.
/// </summary>
public interface IAppHostWatchdogStateAttentionStore
{
    /// <summary>The AlwaysOn agents with at least one enabled chat channel bound to them.</summary>
    Task<List<AppHostWatchdogEligibleAgent>> ListEligibleAgentsAsync(CancellationToken ct);

    /// <summary>
    /// The agent ids of the AppHostWatchdogDisabled incidents whose failure reason starts with
    /// <paramref name="episodeKey"/>.
    /// </summary>
    Task<List<Guid?>> ListEpisodeIncidentAgentIdsAsync(string episodeKey, CancellationToken ct);
}

public sealed record AppHostWatchdogEligibleAgent(Guid Id, string Name);
