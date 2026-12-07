using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the routing-pin, agent and card reads and writes behind <c>RoutingPinService</c>.
/// Tracked pins are saved through the scope's <see cref="IUnitOfWork"/>.
/// </summary>
public interface IRoutingPinStore
{
    /// <summary>Uncleared pins of the role for this card (or the stage-wide grain when null), tracked.</summary>
    Task<List<RoutingPin>> ListActiveForGrainAsync(Guid? cardId, AgentTaskRole role, CancellationToken ct);

    /// <summary>The live stage or bound-card pin for scheduled admission, preferring the stage for diagnostics.</summary>
    Task<RoutingPin?> FindForScheduledAdmissionAsync(Guid? cardId, AgentTaskRole role, DateTime now, CancellationToken ct);

    /// <summary>
    /// Uncleared pins, untracked, ordered by role then card: all of them, or (with a card) that card's and the
    /// stage-wide rows, optionally one role's.
    /// </summary>
    Task<List<RoutingPin>> ListActiveAsync(Guid? cardId, AgentTaskRole? role, CancellationToken ct);

    /// <summary>Uncleared pins whose NotAfter is at or before <paramref name="now"/>, tracked.</summary>
    Task<List<RoutingPin>> ListExpiredAsync(DateTime now, CancellationToken ct);

    /// <summary>The pin, tracked; null when it is gone.</summary>
    Task<RoutingPin?> FindAsync(Guid id, CancellationToken ct);

    /// <summary>Stages a new pin for the next save.</summary>
    void Add(RoutingPin pin);

    /// <summary>The agent's id, name and pool flag (untracked); null when it is gone.</summary>
    Task<RoutingPinAgent?> ReadAgentAsync(Guid agentId, CancellationToken ct);

    /// <summary>Whether a card with this id exists.</summary>
    Task<bool> CardExistsAsync(Guid cardId, CancellationToken ct);

    /// <summary>The CARD-0218 identifier walk over every board (no scope context).</summary>
    Task<CardScopeResult> ResolveCardIdentifierAsync(string canonical, CancellationToken ct);

    /// <summary>The cards' identifiers by id.</summary>
    Task<Dictionary<Guid, string>> ReadIdentifiersAsync(List<Guid> cardIds, CancellationToken ct);

    /// <summary>One card's identifier; null when it is gone.</summary>
    Task<string?> ReadIdentifierAsync(Guid cardId, CancellationToken ct);
}

public sealed record RoutingPinAgent(Guid Id, string Name, bool IsPoolDelegate);
