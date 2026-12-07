namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #191: the learn workflow (<c>Review:Learn</c>): learn signals (#190) grouped by check, path and repo, and a strong model asked
/// for the smallest check or prompt change that would have given the human's outcome, written on the narrowest layer and opened as one
/// pull request per layer. Off by default: <see cref="IntervalMinutes"/> 0 runs it only on request (<c>POST /api/review-learn/runs</c>).
/// </summary>
public sealed class ReviewLearnSettings
{
    public const string DefaultChain = "completions-deep";

    /// <summary>How often the scheduled pass runs; 0, the default, only on request.</summary>
    public int IntervalMinutes { get; set; }

    /// <summary>The completion chain asked for each change; null: <see cref="DefaultChain"/> (the top tier).</summary>
    public string? Chain { get; set; }

    public string EffectiveChain => string.IsNullOrWhiteSpace(Chain) ? DefaultChain : Chain.Trim();

    /// <summary>Signals older than this many days are not read.</summary>
    public int LookbackDays { get; set; } = 90;

    /// <summary>
    /// Dismissals (false positive, by design, wrong direction) on the same check, path and repo needed before a change is proposed; a
    /// standing instruction needs only itself.
    /// </summary>
    public int MinDismissals { get; set; } = 2;

    /// <summary>The same normalised change in this many repos of one team becomes a team-layer proposal.</summary>
    public int PromoteRepos { get; set; } = 2;

    /// <summary>The same normalised change in this many teams becomes an org (instance overlay) proposal.</summary>
    public int PromoteTeams { get; set; } = 2;

    /// <summary>At most this many signal groups are sent to the model per pass.</summary>
    public int MaxGroups { get; set; } = 20;

    /// <summary>Open one pull request per layer for the new proposals (the code host must be able to open pull requests).</summary>
    public bool OpenPullRequests { get; set; } = true;

    /// <summary>GitHub #192: the A/B eval gate on each proposal (<c>Review:Learn:Eval</c>); off by default.</summary>
    public ReviewLearnEvalSettings Eval { get; set; } = new();
}

/// <summary>
/// GitHub #192: the A/B eval gate (<c>Review:Learn:Eval</c>). With <see cref="Enabled"/>, each classified learn signal read by a learn pass
/// becomes (or updates) an eval case for its PR in <see cref="CaseSuite"/>, and each proposal in an open pull request is replayed as two
/// eval variants over the golden set (<see cref="GoldenSuite"/>) plus its own cases: the current configuration, and the configuration
/// with the proposal's file merged. The proposal's pull request is merged without a person when no existing must-find or must-not-post
/// regresses, its new cases pass and its classifier confidence is high; otherwise it goes to a <c>LearnProposal</c> gate. Off, proposals
/// stay <c>awaiting-eval</c> (today's behaviour).
/// </summary>
public sealed class ReviewLearnEvalSettings
{
    public bool Enabled { get; set; }

    /// <summary>The suite folder under <c>Review:EvalSuitesPath</c> that holds the learn cases, one per PR.</summary>
    public string CaseSuite { get; set; } = "learn";

    /// <summary>The suite folder of the golden set every A/B replays; a missing folder replays only the proposal's cases.</summary>
    public string GoldenSuite { get; set; } = "golden";

    /// <summary>Most an A/B of one proposal may cost (both variants, estimated before it starts); above it the A/B is refused and gated.</summary>
    public decimal MaxProposalUsd { get; set; } = 5m;

    /// <summary>Most the A/B runs started in one UTC day may cost (spent, or estimated while running); above it the A/B is refused and gated.</summary>
    public decimal MaxDailyUsd { get; set; } = 25m;

    /// <summary>The estimate for one case run whose case has no earlier run cost.</summary>
    public decimal CaseRunUsd { get; set; } = 0.5m;

    /// <summary>A proposal with a signal the classifier read below this confidence is gated, whatever the A/B says (a person's correction is sure).</summary>
    public double MinConfidence { get; set; } = 0.7;

    /// <summary>Merge a passing proposal's pull request (once every proposal in it passed or was approved); false leaves it for a person.</summary>
    public bool AutoMerge { get; set; } = true;

    /// <summary>The merge method: <c>squash</c>, <c>rebase</c> or <c>merge</c>.</summary>
    public string MergeMethod { get; set; } = "squash";
}
