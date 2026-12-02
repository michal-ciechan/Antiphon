using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9: the runner profiles <c>AgentTuiLaunchResolver</c> launches from. A profile comes back untracked
/// with its active revision, secrets and models loaded, and nothing else.
/// </summary>
public interface IAgentTuiProfileReader
{
    /// <summary>The profile with <paramref name="profileId"/>, or null.</summary>
    Task<AgentTuiProfile?> FindAsync(Guid profileId, CancellationToken ct);

    /// <summary>The installation default profile, or null. More than one default throws, as a single-row read would.</summary>
    Task<AgentTuiProfile?> FindDefaultAsync(CancellationToken ct);
}
