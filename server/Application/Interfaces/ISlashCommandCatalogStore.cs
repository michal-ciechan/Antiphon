using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9, round (d): the session read behind <c>SlashCommandCatalogService.GetCommandsAsync</c>.</summary>
public interface ISlashCommandCatalogStore
{
    /// <summary>The session row, untracked; null when no such session exists.</summary>
    Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct);
}
