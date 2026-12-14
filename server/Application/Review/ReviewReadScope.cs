using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>Repository grants for review queries and mutations.</summary>
public sealed class ReviewReadScope(IReviewStore store, IOptions<ReviewSettings> settings, CodeHostRouter router)
{
    public bool HasInstanceScope(ReviewViewer viewer) => !settings.Value.Auth.SignInRequired || viewer.RepositoryKeys is null;

    /// <summary>GH-62 D-5: on the <c>Review:WorkflowEditors</c> allow-list, or the list is empty.</summary>
    public bool IsWorkflowEditor(ReviewViewer viewer) => settings.Value.WorkflowEditors is not { Count: > 0 } editors
        || editors.Any(login => string.Equals(login?.Trim(), viewer.Login, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// An operator of this instance: instance scope, a workflow editor, and no repository-scoped BYOA key. Instance and org
    /// trigger rules and the server's settings (GitHub #264) need one.
    /// </summary>
    public bool IsOperator(ReviewViewer viewer) =>
        HasInstanceScope(viewer) && IsWorkflowEditor(viewer) && (viewer.ByoaKeyId is null || viewer.RepositoryKeys is null);

    public async Task<string?> GrantedRepositoryKeyAsync(ReviewViewer viewer, ReviewHost host, string repo, CancellationToken ct)
    {
        if (host != ReviewHost.GitHub || viewer.RepositoryKeys is not { Count: > 0 } grants)
            return null;

        try
        {
            var binding = router.Resolve(host, repo, null, null, null);
            var identity = await binding.Host.GetRepositoryIdentityAsync(binding.Target, ct);
            return identity is not null && grants.Contains(identity.Key) ? identity.Key : null;
        }
        catch (CodeHostException)
        {
            return null;
        }
    }

    /// <summary>The runs <paramref name="viewer"/> may read, for <see cref="IReviewStore"/> reads.</summary>
    public ReviewRunScope ScopeFor(ReviewViewer viewer) =>
        HasInstanceScope(viewer) ? ReviewRunScope.Instance : new ReviewRunScope(viewer.RepositoryKeys!.ToArray());

    public async Task RequireRunAsync(Guid id, ReviewViewer viewer, CancellationToken ct)
    {
        if (!await store.RunVisibleAsync(ScopeFor(viewer), id, ct))
            throw RunNotFound(id);
    }

    public async Task<Guid> ResolveReviewerTaskIdAsync(string id, ReviewViewer viewer, CancellationToken ct)
    {
        Guid? full = null;
        string? prefix = null;
        if (Guid.TryParse(id, out var parsed))
            full = parsed;
        else if (id.Length == 8 && id.All(Uri.IsHexDigit))
            prefix = id.ToLowerInvariant();
        else
            throw NotFound(nameof(AgentTask), id);

        var visibleIds = await store.ReviewerTaskIdsAsync(ScopeFor(viewer), full, prefix, 2, ct);
        return visibleIds.Count == 1 ? visibleIds[0] : throw NotFound(nameof(AgentTask), id);
    }

    public async Task<string?> GetContextPackAsync(ReviewViewer viewer, Guid runId, int iteration, string group,
        string? taskToken, CancellationToken ct)
    {
        // CARD-2188 S3: with sign-in on (GitHub or OIDC) a task token is the only credential; a forged one reads nothing.
        if (settings.Value.Auth.SignInRequired && taskToken is not null)
            return await store.TaskContextPackAsync(AgentTaskService.HashToken(taskToken), runId, iteration, group,
                ReviewReviewSteps.MaxReviewerAttempts, ct);
        return await store.ContextPackAsync(ScopeFor(viewer), runId, iteration, group, ct);
    }

    public async Task<ReviewWorkflowRevision> GetRevisionAsync(Guid id, ReviewViewer viewer, CancellationToken ct) =>
        await store.FindRevisionAsync(ScopeFor(viewer), id, ct) ?? throw NotFound("Review workflow revision", id);

    public NotFoundException RunNotFound(Guid id) => NotFound("Review run", id);

    public NotFoundException NotFound(string entity, object id, string? detail = null) => settings.Value.Auth.SignInRequired
        ? new MaskedNotFoundException(entity, id)
        : detail is null ? new NotFoundException(entity, id) : new NotFoundException(entity, id, detail);
}
