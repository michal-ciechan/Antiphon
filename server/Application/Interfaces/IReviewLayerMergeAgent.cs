namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #174: a three-way re-merge of one layer's overrides after its upstream (parent) bundle moved: <see cref="Base"/> is the
/// parent at the commit the layer was written against, <see cref="Theirs"/> the parent at the new upstream commit, and
/// <see cref="Ours"/> the layer's own files. Every map is keyed by the path inside its bundle.
/// </summary>
public sealed record ReviewLayerMergeRequest(
    string Layer,
    string Parent,
    string FromSha,
    string ToSha,
    IReadOnlyDictionary<string, string> Base,
    IReadOnlyDictionary<string, string> Theirs,
    IReadOnlyDictionary<string, string> Ours,
    string Chain);

/// <summary>
/// GitHub #174: the proposed change for the layer's bundle repo: the new text of every layer file that changes (by path), the
/// agent's confidence (0 to 1), the conflicts it could not resolve, a summary, and the model and cost of the call.
/// </summary>
public sealed record ReviewLayerMergeProposal(
    IReadOnlyDictionary<string, string> Files,
    double Confidence,
    IReadOnlyList<string> Conflicts,
    string Summary,
    string? Model = null,
    decimal CostUsd = 0m);

/// <summary>GitHub #174: the agent that re-merges a layer's overrides when its upstream moves (default: the top-tier completion chain).</summary>
public interface IReviewLayerMergeAgent
{
    Task<ReviewLayerMergeProposal> MergeAsync(ReviewLayerMergeRequest request, CancellationToken ct);
}
