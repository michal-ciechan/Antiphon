using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #174: a three-way re-merge of one layer's overrides after its upstream (parent) bundle moved: <see cref="Base"/> is the
/// parent at the commit the layer was written against, <see cref="Theirs"/> the parent at the new upstream commit, and
/// <see cref="Ours"/> the layer's own files. Every map is keyed by the path inside its bundle.
/// </summary>
/// <remarks>
/// GitHub #68 (layer overrides): <see cref="Items"/> are the overrides that need a merge (<c>drifted-touched</c> or <c>conflict</c> against
/// the bundle lock), each with three versions per touched part (the upstream text at the locked hash, the new upstream text, the override);
/// their parts with locked and new hashes are the anchor map. <see cref="Guards"/> are the guards and locked anchors the layer is under,
/// and <see cref="Commits"/> the upstream commit messages of the range.
/// </remarks>
public sealed record ReviewLayerMergeRequest(
    string Layer,
    string Parent,
    string FromSha,
    string ToSha,
    IReadOnlyDictionary<string, string> Base,
    IReadOnlyDictionary<string, string> Theirs,
    IReadOnlyDictionary<string, string> Ours,
    string Chain)
{
    public IReadOnlyList<ReviewLayerMergeItem> Items { get; init; } = [];

    public IReadOnlyList<string> Guards { get; init; } = [];

    public IReadOnlyList<string> Commits { get; init; } = [];
}

/// <summary>
/// GitHub #68: one override of a layer against its upstream: the bundle file, its kind (<c>prompt</c>, <c>workflow</c>, <c>checks</c>, a whole
/// <c>copy</c> of a parent file, or a <c>keyed</c> file such as <c>policy.yaml</c>), its drift state, the prompt it patches, every part it
/// touches, and the override's own text.
/// </summary>
public sealed record ReviewLayerMergeItem(string File, string Kind, string State, string? Target, IReadOnlyList<ReviewLayerMergePart> Parts,
    string? Override);

/// <summary>
/// GitHub #68: one part an override touches (an anchor, a node, a check, a key): its state, its locked and new upstream hashes, and its upstream
/// text at the locked hash (<see cref="LockedText"/>, the lock's last merged text when it kept one) and now (<see cref="NewText"/>, null when gone).
/// </summary>
public sealed record ReviewLayerMergePart(string Name, string State, string? LockedHash, string? NewHash, string? LockedText, string? NewText);

/// <summary>
/// GitHub #174: the proposed change for the layer's bundle repo: the new text of every layer file that changes (by path), the
/// agent's confidence (0 to 1), the conflicts it could not resolve, a summary, and the model and cost of the call.
/// GitHub #68: <see cref="Items"/> is the agent's rationale (and confidence) per merged item.
/// </summary>
public sealed record ReviewLayerMergeProposal(
    IReadOnlyDictionary<string, string> Files,
    double Confidence,
    IReadOnlyList<string> Conflicts,
    string Summary,
    string? Model = null,
    decimal CostUsd = 0m)
{
    public IReadOnlyList<ReviewLayerMergeRationale> Items { get; init; } = [];

    /// <summary>GitHub #68 (justification): the version of the merge prompt the agent used (null: no model was called).</summary>
    public string? PromptVersion { get; init; }
}

/// <summary>GitHub #68: why the agent merged one item as it did, and how sure it is (null: the proposal's confidence).</summary>
public sealed record ReviewLayerMergeRationale(string File, string Rationale, double? Confidence = null);

/// <summary>GitHub #174: the agent that re-merges a layer's overrides when its upstream moves (default: the top-tier completion chain).</summary>
public interface IReviewLayerMergeAgent
{
    Task<ReviewLayerMergeProposal> MergeAsync(ReviewLayerMergeRequest request, CancellationToken ct);
}

/// <summary>
/// GitHub #68: a re-merge pull request to review: the bundle repo and the pull request, with the check set for prompt and policy changes
/// (<c>Review:Layers:MergeReviewChecksFolder</c>, <c>MergeReviewCheckIds</c>).
/// </summary>
public sealed record ReviewLayerMergeReviewRequest(ReviewHost Host, string Repo, int PrNumber, string? ChecksFolder, IReadOnlyList<string>? CheckIds);

/// <summary>GitHub #68: starts Antiphon's review of a re-merge pull request with its own check set; returns the run id.</summary>
public interface IReviewLayerMergeReviewer
{
    Task<Guid> ReviewAsync(ReviewLayerMergeReviewRequest request, CancellationToken ct);
}
