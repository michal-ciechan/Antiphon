using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>A card's id and identifier.</summary>
public sealed record AgentTaskBoundCardRow(Guid Id, string Identifier);

/// <summary>
/// CARD-1729 Phase 9, round (d): the card reads behind <c>AgentTaskCardBinder</c>. Every read is untracked.
/// </summary>
public interface IAgentTaskCardBinderStore
{
    /// <summary>The inherited card, projected in SQL, or null.</summary>
    Task<AgentTaskBoundCardRow?> FindInheritedCardAsync(Guid inheritedId, CancellationToken ct);

    /// <summary>The card an explicit guid names, projected in SQL, or null.</summary>
    Task<AgentTaskBoundCardRow?> FindCardByIdAsync(Guid cardGuid, CancellationToken ct);

    /// <summary>The scoped identifier resolution the card API uses (<c>CardIdentifierScope</c>).</summary>
    Task<CardScopeResult> ResolveIdentifierAsync(string canonical, CardScopeContext context, CancellationToken ct);
}
