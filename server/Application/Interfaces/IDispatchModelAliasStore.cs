namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the one read behind <c>DispatchModelAlias</c>, on the caller's context.
/// </summary>
public interface IDispatchModelAliasStore
{
    /// <summary>The agent's <c>ModelId</c>, untracked, or null when it has none or there is no such agent.</summary>
    Task<string?> FindAgentModelIdAsync(Guid agentId, CancellationToken ct);
}
