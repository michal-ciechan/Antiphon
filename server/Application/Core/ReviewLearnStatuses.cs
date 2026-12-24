namespace Antiphon.Server.Application.Review.Learn;

/// <summary>
/// GitHub #191: a learn proposal's states (<see cref="Antiphon.Server.Domain.Entities.ReviewLearnProposal.Status"/>). In Core (CARD-1729 Phase 9) so the
/// learn stores compose the same constants into their queries.
/// </summary>
public static class ReviewLearnStatuses
{
    public const string Proposed = "proposed";

    /// <summary>In an open pull request, waiting for the A/B eval gate (GitHub #192, <c>ReviewLearnEvalService</c>) to start.</summary>
    public const string AwaitingEval = "awaiting-eval";

    public const string Refused = "refused";
    public const string Failed = "failed";
    public const string Promoted = "promoted";

    /// <summary>GitHub #192: the A/B variants are running.</summary>
    public const string Evaluating = "evaluating";

    /// <summary>GitHub #192: the A/B passed; the pull request waits for its other proposals (or a person, without auto-merge).</summary>
    public const string Passed = "passed";

    /// <summary>GitHub #192: its pull request was merged (by the gate, or after a person approved).</summary>
    public const string Merged = "merged";

    /// <summary>GitHub #192: the A/B, its budget or a low classifier confidence routed it to a <c>LearnProposal</c> gate.</summary>
    public const string Gated = "gated";

    /// <summary>GitHub #192: a person approved (rejected) its <c>LearnProposal</c> gate.</summary>
    public const string Approved = "approved";

    public const string Rejected = "rejected";

    /// <summary>The states of a change that is on its way in or in (it counts for promotion on its layer); a gated one waits for a person.</summary>
    public static readonly IReadOnlyList<string> Open = [Proposed, AwaitingEval, Evaluating, Passed, Approved, Merged];

    /// <summary>The states of a proposal whose pull request, when it has one, may still be merged or closed.</summary>
    public static readonly IReadOnlyList<string> OnTheWay = [AwaitingEval, Evaluating, Passed, Approved, Gated];

    /// <summary>
    /// The states that keep the same change from being promoted to this layer again (a gated one waits for its person); <see cref="Open"/>
    /// ones also count for promotion from this layer.
    /// </summary>
    public static bool Live(string status) => Open.Contains(status) || status is Promoted or Gated;
}
