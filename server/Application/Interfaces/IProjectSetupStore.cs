using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IProjectSetupStore
{
    Task<Project?> ReadProjectAsync(Guid projectId, CancellationToken ct);

    Task<List<Board>> ReadBoardsAsync(Guid projectId, CancellationToken ct);

    Task<List<Agent>> ReadBoardAgentsAsync(List<Guid> boardIds, CancellationToken ct);

    Task<List<Agent>> ReadPathCandidatesAsync(string pattern, CancellationToken ct);

    Task<List<AgentBundleKey>> ReadAttachmentsAsync(List<Guid> agentIds, CancellationToken ct);

    Task<AgentTuiProfile?> ReadDefaultProfileAsync(CancellationToken ct);

    Task<bool> HasTemplateAsync(CancellationToken ct);

    Task<bool> HasBoundChannelAsync(List<Guid> agentIds, CancellationToken ct);

    Task<List<AgentTuiProfileSummaryDto>> ReadCatalogProfilesAsync(CancellationToken ct);

    Task<Project?> FindProjectForUpdateAsync(Guid projectId, CancellationToken ct);
}

public sealed record AgentBundleKey(Guid AgentId, string BundleKey);
