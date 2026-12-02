using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>CARD-1729 Phase 9: in-memory <see cref="IApiKeyEnvironmentReader"/> over board, project and API key tables.</summary>
internal sealed class InMemoryApiKeyEnvironmentReader : IApiKeyEnvironmentReader
{
    public InMemoryRows<Board> Boards { get; } = new(board => board.Id);
    public InMemoryRows<Project> Projects { get; } = new(project => project.Id);
    public InMemoryRows<ApiKey> ApiKeys { get; } = new(key => key.Id);

    public Task<Guid?> ProjectIdForBoardAsync(Guid boardId, CancellationToken ct) =>
        Task.FromResult(Boards.FirstOrDefault(board => board.Id == boardId)?.ProjectId);

    public Task<string?> ProjectDefaultLaunchEnvJsonAsync(Guid projectId, CancellationToken ct) =>
        Task.FromResult(Projects.FirstOrDefault(project => project.Id == projectId)?.DefaultLaunchEnvJson);

    public Task<string?> ProjectProviderEndpointsJsonAsync(Guid projectId, CancellationToken ct) =>
        Task.FromResult(Projects.FirstOrDefault(project => project.Id == projectId)?.ProviderEndpointsJson);

    public Task<IReadOnlyList<StoredApiKey>> KeysAsync(
        Guid? projectId, IReadOnlyCollection<string> names, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<StoredApiKey>>(ApiKeys.Snapshot()
            .Where(key => (key.ProjectId == null || key.ProjectId == projectId)
                && names.Contains(key.Name, StringComparer.Ordinal))
            .Select(key => new StoredApiKey(key.Id, key.Name, key.ProjectId, key.Ciphertext))
            .ToList());
}
