using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #160: the stored review policy layers (org, team, graph) and their revisions. A write is a new revision with who,
/// when and why; a delete is a tombstone revision, so the history stays diffable.
/// </summary>
public interface IReviewPolicyStore
{
    /// <summary>Every layer that is not deleted, untracked.</summary>
    Task<IReadOnlyList<ReviewPolicyLayer>> ListAsync(CancellationToken ct);

    /// <summary>One layer (deleted ones too), untracked; null when it was never written.</summary>
    Task<ReviewPolicyLayer?> FindAsync(string scope, string key, CancellationToken ct);

    /// <summary>
    /// Writes <paramref name="policyJson"/> as the layer's next revision, or deletes it when null. Returns the layer as written;
    /// null for a delete of a layer that does not exist.
    /// </summary>
    Task<ReviewPolicyLayer?> WriteAsync(string scope, string key, string? policyJson, string actor, string? reason, DateTime now, CancellationToken ct);

    /// <summary>Every revision of a layer, newest first.</summary>
    Task<IReadOnlyList<ReviewPolicyLayerRevision>> RevisionsAsync(string scope, string key, CancellationToken ct);
}
