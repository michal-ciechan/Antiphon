using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #191: one learn proposal: the smallest check or prompt change a strong model proposed from a group of learn signals
/// (<see cref="ReviewLearnSignal"/>, #190), written as a file on the narrowest configuration layer that covers the signals' scope (an
/// anchored prompt patch, #176; a <c>checks.patch.yaml</c> change, #174; or a new candidate check), with its provenance.
/// <see cref="Status"/>:
/// <list type="bullet">
/// <item><c>proposed</c>: written and checked against the layers as if merged; not in a pull request yet (GitHub #204: the A/B may run in
/// place from here, and the pull request opens after it passes or a person approves).</item>
/// <item><c>awaiting-eval</c>: in an open pull request (one per layer), waiting for the A/B eval gate (#192) to fill <see cref="EvalResult"/>.</item>
/// <item><c>refused</c>: it would weaken a locked check, a <c>requiresHuman</c> check or a locked node (#179), or a guard refused the patch; the
/// signal went to a <c>LearnProposal</c> gate (<see cref="GateId"/>) instead.</item>
/// <item><c>failed</c>: no usable change (the model had none, the patch does not apply, the layer is not configured).</item>
/// <item><c>promoted</c>: the same normalised change was seen in enough repos (teams) and went into a team (org) proposal (<see cref="PromotedToId"/>).</item>
/// <item>GitHub #192: <c>evaluating</c> (the A/B runs), <c>passed</c> (it passed; its pull request waits for its other proposals),
/// <c>merged</c> (its pull request was merged), <c>gated</c> (the A/B, its budget or a low classifier confidence sent it to a
/// <c>LearnProposal</c> gate), <c>approved</c> or <c>rejected</c> (a person decided that gate).</item>
/// </list>
/// </summary>
public sealed class ReviewLearnProposal
{
    public Guid Id { get; set; }

    /// <summary>The learn pass that made it (one per scheduled or on-demand run of the learn workflow).</summary>
    public Guid LearnRunId { get; set; }

    /// <summary><c>scheduled</c> or <c>on-demand</c>.</summary>
    public string Trigger { get; set; } = "";

    public string Status { get; set; } = "";

    /// <summary><c>do-not-flag</c>, <c>example</c>, <c>context-note</c>, <c>severity</c> or <c>new-check</c>.</summary>
    public string Kind { get; set; } = "";

    public ReviewHost Host { get; set; }

    /// <summary>The repo the signals came from (for a promoted proposal, the first of <see cref="Repos"/>).</summary>
    public string Repo { get; set; } = "";

    /// <summary>Every repo whose signals the proposal covers.</summary>
    public List<string> Repos { get; set; } = [];

    /// <summary>The run whose configuration the proposal was checked against (the newest run of its signals); its gate holds a refusal.</summary>
    public Guid? RunId { get; set; }

    /// <summary>The repo's layer team, as that run resolved it; null when the repo has none.</summary>
    public string? Team { get; set; }

    public string? CheckId { get; set; }

    /// <summary>The path glob of a path-scoped signal group.</summary>
    public string? PathGlob { get; set; }

    /// <summary><c>repo</c>, <c>team</c> or <c>org</c> (the instance overlay).</summary>
    public string LayerKind { get; set; } = "";

    /// <summary>
    /// GitHub #204: the layer the file was written to when <c>Review:Learn:TargetLayer</c> or <c>TargetBundle</c> sends it above
    /// <see cref="LayerKind"/> (the signals' scope, recorded in the file's front matter); null: <see cref="LayerKind"/> (today's behaviour).
    /// </summary>
    public string? TargetLayer { get; set; }

    /// <summary>
    /// GitHub #204: why auto-merge never applies to this proposal (it touches a locked or <c>requiresHuman</c> check, directly or
    /// indirectly); null when it touches none. A person may still approve it at its gate.
    /// </summary>
    public string? AutoMergeBlock { get; set; }

    /// <summary>The layer's bundle label (<c>team acme/payments@sha12</c>, <c>repo@sha12</c>).</summary>
    public string? Layer { get; set; }

    /// <summary>The repo that holds the layer, where the pull request is opened.</summary>
    public string? LayerRepo { get; set; }

    /// <summary>The file written, from the root of <see cref="LayerRepo"/>.</summary>
    public string? FilePath { get; set; }

    /// <summary>What it changes: <c>check:&lt;id&gt;</c>, <c>reviewer-brief</c>, <c>checks.patch.yaml</c> or the new check's id.</summary>
    public string? Target { get; set; }

    public string? Anchor { get; set; }

    /// <summary>The normalised change: the same key in several repos (teams) is what promotion counts.</summary>
    public string NormalizedKey { get; set; } = "";

    public string? Summary { get; set; }
    public string? Why { get; set; }

    /// <summary>The text added (or the new severity).</summary>
    public string? Change { get; set; }

    /// <summary>The file as written (with its provenance).</summary>
    public string? PatchText { get; set; }

    public string? Guard { get; set; }
    public Guid? GateId { get; set; }
    public string? Problem { get; set; }

    public List<Guid> SignalIds { get; set; } = [];

    /// <summary>The evidence threads (the signals' code-host thread links).</summary>
    public List<string> SourceThreads { get; set; } = [];

    /// <summary>GitHub #177: the provenance written on the patch: source threads, classifier answers, model and prompt version, eval result.</summary>
    public string? ProvenanceJson { get; set; }

    public string? Chain { get; set; }
    public string? Model { get; set; }
    public string? PromptVersion { get; set; }
    public decimal CostUsd { get; set; }

    /// <summary>GitHub #192: the A/B eval gate's result; null while <c>awaiting-eval</c>.</summary>
    public string? EvalResult { get; set; }

    /// <summary>GitHub #192: the A/B suite (golden set plus the proposal's cases, <c>lab-&lt;id8&gt;</c>) under <c>Review:EvalSuitesPath</c>.</summary>
    public string? EvalSuite { get; set; }

    /// <summary>GitHub #192: the proposal's own cases in <see cref="EvalSuite"/>, built from its signals' PRs (the rest are the golden set).</summary>
    public List<string> EvalCases { get; set; } = [];

    /// <summary>GitHub #192: the A/B's evals: the current configuration, and the candidate variant <see cref="EvalVariant"/> with the patch.</summary>
    public string? EvalBaselineId { get; set; }

    public string? EvalCandidateId { get; set; }
    public string? EvalVariant { get; set; }

    /// <summary>GitHub #192: what the A/B was estimated to cost before it started, and what its runs spent.</summary>
    public decimal EvalEstimateUsd { get; set; }

    public decimal EvalCostUsd { get; set; }
    public DateTime? EvalStartedAt { get; set; }
    public DateTime? EvalCompletedAt { get; set; }

    /// <summary>GitHub #192: the A/B outcome table (per variant recall, must-not-post, noise, placement, cost; regressions; the new cases).</summary>
    public string? EvalJson { get; set; }

    public List<Guid> PromotedFrom { get; set; } = [];
    public Guid? PromotedToId { get; set; }

    public int? PullRequestNumber { get; set; }
    public string? PullRequestUrl { get; set; }
    public string? Branch { get; set; }

    /// <summary>When its pull request was merged (by the A/B gate, after a person approved, or on the code host itself); null until then.</summary>
    public DateTime? MergedAt { get; set; }

    /// <summary>The login of the person who approved or merged it; null when Antiphon merged it without a person.</summary>
    public string? MergedBy { get; set; }

    /// <summary>Who started the learn pass (the viewer, or the instance's identity for a scheduled one).</summary>
    public string RequestedBy { get; set; } = "";

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
