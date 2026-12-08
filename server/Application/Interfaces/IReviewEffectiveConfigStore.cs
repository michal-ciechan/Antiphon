using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

// The rows below are projected by member initialisation under the anonymous types' member names, so the SQL is unchanged.

/// <summary>The workflow revision a run was stamped with.</summary>
public sealed record ReviewEffectiveRunRevisionRow
{
    public Guid Id { get; init; }
    public string Name { get; init; } = "";
    public ReviewWorkflowScope? Scope { get; init; }
    public string GraphJson { get; init; } = "{}";
}

/// <summary>A workflow revision a preview names.</summary>
public sealed record ReviewEffectiveNamedRevisionRow
{
    public Guid Id { get; init; }
    public string Name { get; init; } = "";
    public string Hash { get; init; } = "";
    public ReviewWorkflowScope? Scope { get; init; }
    public string? RepositoryKey { get; init; }
    public string GraphJson { get; init; } = "{}";
}

/// <summary>The saved instance or repository revision a preview would pick.</summary>
public sealed record ReviewEffectiveSavedRevisionRow
{
    public Guid Id { get; init; }
    public string Name { get; init; } = "";
    public string Hash { get; init; } = "";
    public ReviewWorkflowScope? Scope { get; init; }
    public string GraphJson { get; init; } = "{}";
}

/// <summary>The last good effective graph a run keeps when the instance overlay does not apply.</summary>
public sealed record ReviewEffectiveGraphRow
{
    public string Hash { get; init; } = "";
    public string GraphJson { get; init; } = "{}";
}

/// <summary>The preview's host, as the preview request captured it (<c>request.Host</c>).</summary>
public sealed record ReviewEffectiveSubjectRequest(ReviewHost Host);

/// <summary>
/// CARD-1729 Phase 9, round (d): what <c>ReviewEffectiveConfigService</c> reads (GitHub #178). Every read is untracked and takes
/// its values under the names the service captured (<c>revisionId</c>, <c>request</c>, <c>repo</c>, <c>id</c>,
/// <c>repositoryKey</c>, <c>prefix</c>, <c>hash</c>), so the SQL and its parameter names are unchanged.
/// </summary>
public interface IReviewEffectiveConfigStore
{
    /// <summary>The run's stamped workflow revision, or null.</summary>
    Task<ReviewEffectiveRunRevisionRow?> RunRevisionAsync(Guid revisionId, CancellationToken ct);

    /// <summary>The provider repository key of the newest subject of <paramref name="repo"/> on the request's host that has one.</summary>
    Task<string?> LatestRepositoryKeyAsync(ReviewEffectiveSubjectRequest request, string repo, CancellationToken ct);

    /// <summary>The workflow revision a preview names, or null.</summary>
    Task<ReviewEffectiveNamedRevisionRow?> NamedRevisionAsync(Guid id, CancellationToken ct);

    /// <summary>The repository's newest saved revision (when <paramref name="repositoryKey"/> is set), else the newest instance revision.</summary>
    Task<ReviewEffectiveSavedRevisionRow?> SavedRevisionAsync(string? repositoryKey, CancellationToken ct);

    /// <summary>The newest unscoped revision whose name starts with <paramref name="prefix"/> (the overlay's last good graph).</summary>
    Task<ReviewEffectiveGraphRow?> LastGoodOverlayAsync(string prefix, CancellationToken ct);

    /// <summary>The newest unscoped revision with <paramref name="hash"/>, or null.</summary>
    Task<Guid?> UnscopedRevisionIdAsync(string hash, CancellationToken ct);
}
