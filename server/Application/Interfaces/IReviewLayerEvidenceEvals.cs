namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #165 follow-up: a layer bundle at a ref to compare with the current pin on an eval suite: the layer (<c>org</c>, <c>team</c> or
/// <c>facet</c>), its name (a team, a facet), the branch and/or commit of the bundle repo, the suite (the golden set) and the variant's
/// description.
/// </summary>
public sealed record ReviewLayerEvidenceRequest(string Layer, string? Name, string? Ref, string? Sha, string Suite, string Description,
    string Repo, string Path);

/// <summary>GitHub #165 follow-up: the two evals of a layer candidate comparison: the current pin (baseline) and the candidate variant.</summary>
public sealed record ReviewLayerEvidenceStarted(string Variant, string Suite, string BaselineEvalId, string CandidateEvalId);

/// <summary>
/// GitHub #165 follow-up: the comparison of a layer candidate with the current pin once scored: the case runs still pending (no decision
/// while any is), <c>no-regression</c> or <c>regressed</c> with the reasons, a one-line summary and the table as Markdown.
/// </summary>
public sealed record ReviewLayerEvidenceResult(int Pending, string? Decision, IReadOnlyList<string> Reasons, string? Summary, string? Markdown);

/// <summary>
/// GitHub #165 follow-up: runs a layer bundle at a ref against the current pin on an eval suite and reads the comparison back; the agent
/// re-merge (GitHub #68) attaches it to its pull request as evidence.
/// </summary>
public interface IReviewLayerEvidenceEvals
{
    Task<ReviewLayerEvidenceStarted> StartAsync(ReviewLayerEvidenceRequest request, CancellationToken ct);

    Task<ReviewLayerEvidenceResult> ResultAsync(string baselineEvalId, string candidateEvalId, string title,
        ReviewLayerEvidenceRequest expected, CancellationToken ct);
}
