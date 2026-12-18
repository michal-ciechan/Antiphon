using Antiphon.Server.Application.Review;

namespace Antiphon.Tests.Review;

/// <summary>A repo-permission answer per login, for header-mode viewers (GitHub #96).</summary>
public sealed class ScriptedRepoAccess : IReviewRepoAccess
{
    public Dictionary<string, string> Permissions { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Func<string, Task<string?>>? LoginPermission { get; set; }

    public Task<ReviewRepositoryPermission?> GetPermissionAsync(string repo, GitHubSignInUser user, CancellationToken ct) =>
        Task.FromResult<ReviewRepositoryPermission?>(null);

    public Task<string?> GetLoginPermissionAsync(string repo, string login, CancellationToken ct) =>
        LoginPermission?.Invoke(login) ?? Task.FromResult(Permissions.TryGetValue(login, out var permission) ? permission : null);
}
