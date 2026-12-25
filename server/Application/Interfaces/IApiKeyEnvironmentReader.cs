namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9: the rows <c>ApiKeyEnvResolver</c> reads: a board's project, a project's launch-environment and
/// provider-endpoint JSON, and the stored keys a launch references. All reads are untracked.
/// </summary>
public interface IApiKeyEnvironmentReader
{
    /// <summary>The project of board <paramref name="boardId"/>, or null when the board is missing.</summary>
    Task<Guid?> ProjectIdForBoardAsync(Guid boardId, CancellationToken ct);

    /// <summary>The project's <c>DefaultLaunchEnvJson</c>, or null when the project is missing.</summary>
    Task<string?> ProjectDefaultLaunchEnvJsonAsync(Guid projectId, CancellationToken ct);

    /// <summary>The project's <c>ProviderEndpointsJson</c>, or null when the project or the value is missing.</summary>
    Task<string?> ProjectProviderEndpointsJsonAsync(Guid projectId, CancellationToken ct);

    /// <summary>
    /// The global keys and the keys of <paramref name="projectId"/> whose name is one of <paramref name="names"/>
    /// (ordinal), in no particular order.
    /// </summary>
    Task<IReadOnlyList<StoredApiKey>> KeysAsync(Guid? projectId, IReadOnlyCollection<string> names, CancellationToken ct);
}

/// <summary>A stored API key: its name, its scope (null is global) and its protected value.</summary>
public sealed record StoredApiKey(Guid Id, string Name, Guid? ProjectId, string Ciphertext);
