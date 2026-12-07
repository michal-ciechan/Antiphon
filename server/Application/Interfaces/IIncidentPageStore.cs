using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads behind <c>IncidentPageNotifier</c>. The candidates are tracked, so the stamp
/// the notifier sets is saved through the scope's <see cref="IUnitOfWork"/>.
/// </summary>
public interface IIncidentPageStore
{
    /// <summary>The failure reason that is never paged (CARD-0281 sent the capacity notice); a constant, so a SQL literal.</summary>
    const string ProviderCapacityReason = "ProviderCapacity";

    /// <summary>The ids of the DigestEnabled channels.</summary>
    Task<List<Guid>> ListDigestChannelIdsAsync(CancellationToken ct);

    /// <summary>
    /// Unpaged Critical incidents of <paramref name="kinds"/> created at or after <paramref name="cutoff"/> with an agent
    /// and not a provider-capacity reason, oldest first, tracked.
    /// </summary>
    Task<List<AgentIncident>> ListCandidatesAsync(List<AgentIncidentKind> kinds, DateTime cutoff, CancellationToken ct);

    /// <summary>The AlwaysOn agents among <paramref name="agentIds"/>.</summary>
    Task<List<IncidentPageAgent>> ListAlwaysOnAgentsAsync(List<Guid> agentIds, CancellationToken ct);

    /// <summary>The distinct agents among <paramref name="agentIds"/> that an enabled channel is bound to.</summary>
    Task<List<Guid>> ListBoundAgentIdsAsync(List<Guid> agentIds, CancellationToken ct);
}

public sealed record IncidentPageAgent(Guid Id, string Name);
