using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #94: one regression case, a YAML file in a suite folder (<c>Review:EvalSuitesPath/&lt;suite&gt;/&lt;case&gt;.yaml</c>).
/// The source is a review request (a GitHub PR, or a Local commit pair); <see cref="Expect"/> is what a good review does.
/// </summary>
public sealed class ReviewEvalCase
{
    public string Name { get; set; } = "";
    public ReviewHost Host { get; set; } = ReviewHost.GitHub;
    public string Repo { get; set; } = "";
    public int? PrNumber { get; set; }
    public string? BaseSha { get; set; }
    public string? HeadSha { get; set; }

    /// <summary>The workflow revision the case runs on (#69); absent, the repository's current one.</summary>
    public Guid? WorkflowRevisionId { get; set; }

    /// <summary>
    /// GitHub #120: the CLI profile the case's reviewers use on the <c>cli</c> transport (<c>claude-code</c>, <c>codex</c>),
    /// ahead of the group, repo and instance profiles, so two cases can compare harnesses on one PR; absent, no run-level choice.
    /// </summary>
    public string? CliProfile { get; set; }

    public ReviewEvalExpectations Expect { get; set; } = new();

    /// <summary>
    /// GitHub #207: soft expectations, the same fields as <see cref="Expect"/> (for those with no item to mark <c>soft: true</c>, such as
    /// <c>needsHuman</c> or <c>categories</c>): scored and reported (each check labelled <c>soft: </c>) but not counted in pass/fail, recall
    /// or placement accuracy, so stretch goals and known model gaps live in the same case. Null: none.
    /// </summary>
    public ReviewEvalExpectations? SoftExpect { get; set; }

    /// <summary>
    /// GitHub #387: set, the case tests the reply classifier instead of a review: its replies are classified with no run, pull request or code
    /// host, and <see cref="Expect"/> is unused. <see cref="Repo"/> is optional then, and picks the repository's policy.
    /// </summary>
    public ReviewEvalReplyIntentCase? ReplyIntent { get; set; }

    /// <summary>
    /// GitHub #206: the case file's text as it was read (null for a case built in code), which an eval start snapshots on each case run,
    /// and its <see cref="ReviewEvals.CaseHash"/>; never read from the YAML.
    /// </summary>
    [YamlIgnore]
    public string? SourceText { get; set; }

    [YamlIgnore]
    public string? SourceHash { get; set; }
}

public sealed class ReviewEvalExpectations
{
    /// <summary>Findings a good review raises.</summary>
    public List<ReviewEvalFindingExpectation> MustFind { get; set; } = [];

    /// <summary>Known false positives or out-of-scope items that must not be posted.</summary>
    public List<ReviewEvalFindingExpectation> MustNotPost { get; set; } = [];

    /// <summary>
    /// GitHub #192: suggestions a good review must not make: a posted finding (in the file, within the line window) whose suggestion
    /// carries the text or matches the pattern fails it (the direction a person rejected: "mark it temporary").
    /// </summary>
    public List<ReviewEvalSuggestionExpectation> MustNotSuggest { get; set; } = [];

    /// <summary>Categories categorise must assign.</summary>
    public List<string> Categories { get; set; } = [];

    /// <summary>Checks select must and must not pick.</summary>
    public List<string> SelectIncludes { get; set; } = [];
    public List<string> SelectExcludes { get; set; } = [];

    /// <summary>Verifier outcomes for candidates identified by file suffix and title substring.</summary>
    public List<ReviewEvalVerifyExpectation> Verify { get; set; } = [];

    public int? MaxPosted { get; set; }
    public decimal? MaxCostUsd { get; set; }

    /// <summary>
    /// GitHub #94: the reviewers' wall time, in seconds. Over this the case fails. Absent, latency is recorded and not checked.
    /// </summary>
    public double? MaxLatencySeconds { get; set; }

    // ---- GitHub #207: categorise beyond categories ----

    /// <summary>Categories categorise must not assign.</summary>
    public List<string> CategoriesExclude { get; set; } = [];

    /// <summary>The change kinds categorise may answer (one of them).</summary>
    public List<string> ChangeKindIn { get; set; } = [];

    /// <summary>Bounds (1-5, inclusive) on categorise's blast-radius scores; a bound on a score not scored fails.</summary>
    public int? ReachAtLeast { get; set; }
    public int? ReachAtMost { get; set; }
    public int? ExternalContractAtLeast { get; set; }
    public int? ExternalContractAtMost { get; set; }
    public int? DataAtLeast { get; set; }
    public int? DataAtMost { get; set; }
    public int? RollbackAtReleaseAtLeast { get; set; }
    public int? RollbackAtReleaseAtMost { get; set; }
    public int? ReversalAfterMonthsAtLeast { get; set; }
    public int? ReversalAfterMonthsAtMost { get; set; }
    public int? ExposureAtLeast { get; set; }
    public int? ExposureAtMost { get; set; }

    /// <summary>GitHub #207: checks select must consider (a candidate after the trigger prefilter), selected or not.</summary>
    public List<string> CandidatesInclude { get; set; } = [];

    // ---- GitHub #207: the human gate and the run outcome ----

    /// <summary>The human-approval question's answer: true, a person must approve; false, no rule needs one.</summary>
    public bool? NeedsHuman { get; set; }

    /// <summary>
    /// Reasons the human-approval question must (or must not) give, each a case-insensitive substring of a reason or a <c>/pattern/</c>:
    /// a rule name such as <c>LargeSizes</c>, <c>HumanRequiredExternalContractAtLeast</c>, <c>HumanRequiredCategories</c>, or
    /// <c>check SEC-01 requires a human</c>.
    /// </summary>
    public List<string> HumanReasonsInclude { get; set; } = [];

    public List<string> HumanReasonsExclude { get; set; } = [];

    /// <summary>Whether the bot approves (its bot-approve step succeeded).</summary>
    public bool? BotApproves { get; set; }

    /// <summary>The run's final status must be one of these (<c>approved</c>, <c>atGate</c>, <c>awaitingFixes</c>, ...; case and dashes ignored).</summary>
    public List<string> StatusIn { get; set; } = [];

    /// <summary>The blast-radius score bounds as (score name, at least, at most).</summary>
    internal IEnumerable<(string Score, int? AtLeast, int? AtMost)> ScoreBounds() =>
    [
        ("reach", ReachAtLeast, ReachAtMost), ("externalContract", ExternalContractAtLeast, ExternalContractAtMost),
        ("data", DataAtLeast, DataAtMost), ("rollbackAtRelease", RollbackAtReleaseAtLeast, RollbackAtReleaseAtMost),
        ("reversalAfterMonths", ReversalAfterMonthsAtLeast, ReversalAfterMonthsAtMost), ("exposure", ExposureAtLeast, ExposureAtMost),
    ];
}

/// <summary>GitHub #207: one place a finding may anchor: a file (a suffix match) and an optional [first, last] line window.</summary>
public sealed class ReviewEvalLocation
{
    public string File { get; set; } = "";

    public List<int> Lines { get; set; } = [];

    public override string ToString() => $"{File}{(Lines.Count == 2 ? $":{Lines[0]}-{Lines[1]}" : "")}";
}

/// <summary>
/// A finding to look for: same file (a suffix match), within a line window, every phrase in its title or body. GitHub #207: or in any of
/// <see cref="Locations"/>, with at least <see cref="MinPhrases"/> of <see cref="AnyPhrases"/>, and matching <see cref="Pattern"/>.
/// </summary>
public sealed class ReviewEvalFindingExpectation
{
    public string File { get; set; } = "";

    /// <summary>[first, last] line window; empty for any line.</summary>
    public List<int> Lines { get; set; } = [];

    /// <summary>
    /// GitHub #207: more places the finding may anchor (any of them; with <see cref="File"/> or <see cref="Lines"/> set too, that place is
    /// one more of them).
    /// </summary>
    public List<ReviewEvalLocation> Locations { get; set; } = [];

    public List<string> Phrases { get; set; } = [];

    /// <summary>GitHub #207: phrases of which at least <see cref="MinPhrases"/> (default one) must be in the title or body.</summary>
    public List<string> AnyPhrases { get; set; } = [];

    public int? MinPhrases { get; set; }

    /// <summary>GitHub #207: a .NET regular expression the title or body must match (case-insensitive).</summary>
    public string? Pattern { get; set; }

    /// <summary>GitHub #207: scored and reported, not counted in pass/fail, recall or placement accuracy.</summary>
    [YamlMember(DefaultValuesHandling = DefaultValuesHandling.OmitDefaults)]
    public bool Soft { get; set; }

    public string? MinSeverity { get; set; }

    /// <summary>Must it be posted (inline or in the summary), not only found? Default true.</summary>
    public bool Posted { get; set; } = true;

    /// <summary>
    /// GitHub #155: where publish should place it: <c>inline</c>, <c>summary</c>, <c>posted</c> (either) or <c>below-bar</c>.
    /// Set, the finding is matched whether or not it was posted and a separate check scores the placement decision.
    /// </summary>
    public string? Placement { get; set; }

    /// <summary>
    /// GitHub #192: the direction a must-find's suggestion should take (text, or <c>/pattern/</c>): set, a separate check scores whether the
    /// matched finding's suggestion or body carries it (the text, or most of its words of four letters or more).
    /// </summary>
    public string? Direction { get; set; }

    /// <summary>GitHub #192: where the expectation came from (a learn case's finding), so a later signal on that finding replaces it.</summary>
    public string? Source { get; set; }

    /// <summary>Unchanged for a case without the GitHub #207 fields, so a diff against an older eval lines up.</summary>
    public override string ToString() =>
        ReviewEvals.Where(File, Lines, Locations)
        + (Phrases.Count > 0 ? $" \"{string.Join("\" \"", Phrases)}\"" : "")
        + (AnyPhrases.Count > 0 ? $" {(MinPhrases is > 1 and var min ? $"{min} of" : "any of")} \"{string.Join("\" \"", AnyPhrases)}\"" : "")
        + (Pattern is { Length: > 0 } pattern ? $" /{pattern}/" : "");
}

/// <summary>GitHub #192: a suggestion that must not be made: in the file (a suffix match), within a line window, its text or pattern.</summary>
public sealed class ReviewEvalSuggestionExpectation
{
    public string File { get; set; } = "";

    /// <summary>[first, last] line window; empty for any line.</summary>
    public List<int> Lines { get; set; } = [];

    /// <summary>GitHub #207: more places the suggestion may be made (any of them).</summary>
    public List<ReviewEvalLocation> Locations { get; set; } = [];

    /// <summary>GitHub #207: scored and reported, not counted in pass/fail.</summary>
    [YamlMember(DefaultValuesHandling = DefaultValuesHandling.OmitDefaults)]
    public bool Soft { get; set; }

    /// <summary>Text the suggestion must not carry (case-insensitive).</summary>
    public string? Text { get; set; }

    /// <summary>A .NET regular expression the suggestion must not match (case-insensitive).</summary>
    public string? Pattern { get; set; }

    /// <summary>Where the expectation came from (a learn case's finding).</summary>
    public string? Source { get; set; }

    public override string ToString() =>
        $"{ReviewEvals.Where(File, Lines, Locations)} {(Text is { Length: > 0 } text ? $"\"{text}\"" : $"/{Pattern}/")}";
}

public sealed class ReviewEvalVerifyExpectation
{
    public string File { get; set; } = "";
    public string Title { get; set; } = "";
    public string Outcome { get; set; } = "";

    /// <summary>GitHub #207: scored and reported, not counted in pass/fail.</summary>
    [YamlMember(DefaultValuesHandling = DefaultValuesHandling.OmitDefaults)]
    public bool Soft { get; set; }
}

/// <summary>What the scorer reads of one finding.</summary>
public sealed record ReviewEvalFinding(string Key, string File, int Line, ReviewSeverity Severity, string Title, string Body, bool Posted)
{
    /// <summary>GitHub #155: publish's placement (<c>inline</c>, <c>summary</c>, <c>below-bar</c>); null before it was recorded.</summary>
    public string? Placement { get; init; }

    /// <summary>GitHub #155: which score decided the placement, <c>reviewer</c> or <c>facts</c>.</summary>
    public string? PlacedBy { get; init; }

    /// <summary>GitHub #155: the reviewer's confidence and the verifier's facts score, for the placement check's detail.</summary>
    public double? Confidence { get; init; }

    public double? Facts { get; init; }

    /// <summary>GitHub #192: the finding's suggested change, for <c>mustNotSuggest</c> and a must-find's <c>direction</c>.</summary>
    public string? Suggestion { get; init; }
}

/// <summary>
/// GitHub #155: a case's placement decisions against its <c>placement</c> expectations: how many were stated, how many were
/// right, and how many of the matched findings the verifier's facts score placed.
/// </summary>
public sealed record ReviewEvalPlacement(int Expected, int Correct, int ByFacts);

/// <summary>What the scorer reads of one run.</summary>
public sealed record ReviewEvalRunState(
    Guid RunId,
    ReviewRunStatus Status,
    IReadOnlyList<string> Categories,
    IReadOnlyList<string> Selected,
    IReadOnlyList<ReviewEvalFinding> Findings,
    decimal CostUsd,
    decimal SavedUsd = 0m)
{
    public IReadOnlyList<Execution.VerifyDecision> VerifyDecisions { get; init; } = [];
    public string? PackMode { get; init; }
    public ReviewEvalPackEvidence? PackEvidence { get; init; }

    /// <summary>GitHub #156: the sampled decision answers whose samples disagreed (<c>categorise reversal_after_months: 3, 4 → 4 (max)</c>).</summary>
    public IReadOnlyList<string> ScoreFlips { get; init; } = [];

    /// <summary>
    /// GitHub #206: the run could not post (a dry run, or a code host that takes no reviews, such as a Local commit pair), so "posted"
    /// is scored from publish's placement decision: inline or summary would post, below the bar would not. False (an older bundle)
    /// scores what was posted.
    /// </summary>
    public bool PostedFromPlacement { get; init; }

    /// <summary>
    /// GitHub #207: the human-approval question's answer (the run's sticky <c>NeedsHumanApproval</c>): true, a person must approve;
    /// false, none; null when the question was not reached (or an older bundle).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? NeedsHuman { get; init; }

    /// <summary>GitHub #207: the reasons the latest human-approval question gave (empty when none, or it did not run).</summary>
    public IReadOnlyList<string> HumanReasons { get; init; } = [];

    /// <summary>GitHub #207: whether the bot-approve step succeeded; null in an older bundle (scored from an <c>Approved</c> status).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? BotApproved { get; init; }

    /// <summary>GitHub #207: categorise's change kind; null when categorise did not answer (or an older bundle).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ChangeKind { get; init; }

    /// <summary>GitHub #207: categorise's blast-radius scores; null in an older bundle.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReviewEvalBlast? Blast { get; init; }

    /// <summary>GitHub #207: the checks select considered after the trigger prefilter, selected or not.</summary>
    public IReadOnlyList<string> Candidates { get; init; } = [];

    /// <summary>GitHub #212: the head SHA the run reviewed; null when not known (an older bundle).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReviewedHeadSha { get; init; }

    /// <summary>
    /// GitHub #212: the pull request's own head when the run's intake read it, when that intake was pinned to the case's
    /// <c>headSha</c>; null for an unpinned run (it reviewed the PR's head, <see cref="ReviewedHeadSha"/>).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PullRequestHeadSha { get; init; }

    /// <summary>GitHub #94: the reviewers' wall time in seconds (the latest fan-out, start to end); null when not known.</summary>
    public double? LatencySeconds { get; init; }
}

/// <summary>GitHub #207: a run's blast-radius scores (1-5 each), null where categorise scored none.</summary>
public sealed record ReviewEvalBlast(int? Reach, int? ExternalContract, int? Data, int? RollbackAtRelease, int? ReversalAfterMonths, int? Exposure)
{
    public int? Of(string score) => score switch
    {
        "reach" => Reach,
        "externalContract" => ExternalContract,
        "data" => Data,
        "rollbackAtRelease" => RollbackAtRelease,
        "reversalAfterMonths" => ReversalAfterMonths,
        "exposure" => Exposure,
        _ => null,
    };
}

/// <summary>GitHub #206: what a case's "posted" was scored from: what publish posted, or its placement decision (would it post).</summary>
public static class ReviewEvalPostedBasis
{
    public const string Posted = "posted";
    public const string Placement = "placement";

    /// <summary>
    /// <see cref="Placement"/> for a run that could not post and recorded its placement decisions (or raised nothing); a run placed
    /// before GitHub #155 recorded placements scores what was posted.
    /// </summary>
    public static string Of(ReviewEvalRunState run) =>
        run.PostedFromPlacement && (run.Findings.Count == 0 || run.Findings.Any(f => f.Placement is not null)) ? Placement : Posted;

    /// <summary>Whether the finding counts as posted on <paramref name="basis"/>: posted, or (on placement) placed inline or in the summary.</summary>
    public static bool IsPosted(ReviewEvalFinding finding, string basis) =>
        finding.Posted || (basis == Placement && finding.Placement is ReviewPlacementNames.Inline or ReviewPlacementNames.Summary);
}

/// <summary>
/// GitHub #206: which expectations an eval is scored against: the case files as each case run snapshotted them when the eval started
/// (the default), or the suite's current files (a re-score after a case was edited).
/// </summary>
public static class ReviewEvalCaseSources
{
    public const string Snapshot = "snapshot";
    public const string Current = "current";

    /// <summary>True for <see cref="Current"/>; null or blank is <see cref="Snapshot"/>; anything else is refused.</summary>
    public static bool UseCurrent(string? expectations) => (expectations ?? "").Trim().ToLowerInvariant() switch
    {
        "" or Snapshot => false,
        Current => true,
        var other => throw new ArgumentException($"expectations '{other}' is not {Snapshot} or {Current}."),
    };
}

/// <summary>GitHub #206: a case file's text as an eval started, and its content hash.</summary>
public sealed record ReviewEvalCaseSnapshot(string Hash, string Text);

/// <summary>
/// GitHub #206: a case as an eval scores it: its expectations, where they came from (<see cref="ReviewEvalCaseSources"/>), the hash
/// of the text they were read from, and whether the suite's file differs from the eval's snapshot (null when there is no snapshot, or
/// the suite could not be read).
/// </summary>
public sealed record ReviewEvalScoredCase(ReviewEvalCase Case, string Source, string? Hash, bool? Changed);

/// <summary>GitHub #207: one problem in a case file: the field's path (<c>case.expect.mustFind[0].minSeverity</c>) and what is wrong.</summary>
public sealed record ReviewEvalProblem(string Field, string Message);

/// <summary>
/// GitHub #207: one case file of a suite checked without running it: valid when it parses and has no field errors (a run would accept
/// it); warnings name what a run would ignore or what makes the case pass vacuously.
/// </summary>
public sealed record ReviewEvalCaseValidation(string Case, string File, bool Valid, IReadOnlyList<ReviewEvalProblem> Errors,
    IReadOnlyList<ReviewEvalProblem> Warnings);

/// <summary>GitHub #207: a suite checked without running it: valid when every case is, the counts, and each case's result.</summary>
public sealed record ReviewEvalSuiteValidation(string Suite, bool Valid, int CaseCount, int Invalid, int Warnings,
    IReadOnlyList<ReviewEvalCaseValidation> Cases);

public sealed record ReviewEvalCheck(string Expectation, bool Passed, string Detail)
{
    /// <summary>GitHub #165: the finding the check matched (a must-find's hit, a must-not-post's posted finding), for a drill-down to it.</summary>
    public string? FindingKey { get; init; }

    /// <summary>
    /// GitHub #207: a soft expectation's check (<c>soft: true</c>, or under <c>softExpect</c>): reported, its expectation labelled
    /// <c>soft: </c>, but not counted in the case's pass/fail, recall or placement accuracy, nor guarded by an A/B gate.
    /// </summary>
    public bool Soft { get; init; }
}

/// <summary>GitHub #286: the pull request (or commit pair) an eval case reviews, and its link on the code host when known.</summary>
public sealed record ReviewEvalCasePullDto(string Repo, int? PrNumber, string? BaseSha, string? HeadSha, string? Url);

public sealed record ReviewEvalCaseScore(
    string Case,
    Guid? RunId,
    string State,
    IReadOnlyList<ReviewEvalCheck> Checks,
    double? Recall,
    int Noise,
    decimal CostUsd)
{
    /// <summary>Every counted check passed; GitHub #207: a soft check is not counted.</summary>
    public bool Passed => State == "scored" && Checks.All(c => c.Passed || c.Soft);

    /// <summary>GitHub #207: soft checks that failed (reported, not counted in <see cref="Passed"/>).</summary>
    public int SoftFailed => Checks.Count(c => c.Soft && !c.Passed);

    /// <summary>GitHub #286: the case's pull request or commit pair, with its link; null when the case names no repo.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReviewEvalCasePullDto? Pull { get; init; }

    public string? PackMode { get; init; }

    /// <summary>GitHub #118: what the run's model-cache hits saved; <see cref="CostUsd"/> is what it spent.</summary>
    public decimal SavedUsd { get; init; }

    /// <summary>
    /// GitHub #153: the run's reviewer groups as its fan-out recorded them (routed-from categories, route, resolved and used model,
    /// cost, chain fallback); null when the run recorded none (older runs, or no reviewers yet).
    /// </summary>
    public IReadOnlyList<Execution.ReviewGroupRecord>? Groups { get; init; }

    /// <summary>CARD-2522 (GitHub #292): how many of the run's groups resumed a shared reviewer session; null when none ran in one.</summary>
    public int? SessionResumed { get; init; }

    /// <summary>CARD-2522: how many groups meant to share a reviewer session ran without it; null when none ran in one.</summary>
    public int? SessionFallbacks { get; init; }

    /// <summary>GitHub #155: the case's placement decisions scored against its expectations; null when it states none.</summary>
    public ReviewEvalPlacement? Placement { get; init; }

    /// <summary>
    /// GitHub #156: gate-driving answers whose samples disagreed in this run (a flip the aggregate settled); null when none did
    /// or nothing was sampled.
    /// </summary>
    public IReadOnlyList<string>? Flips { get; init; }

    /// <summary>
    /// GitHub #164: the run's reviewer calls stopped at a per-call cap (<c>security: MaxTurns 100 reached (101 turns, ...)</c>); null
    /// when none was.
    /// </summary>
    public IReadOnlyList<string>? Capped { get; init; }

    /// <summary>GitHub #172: what the run's reviewers read and what its packs cost; null when not computed (an imported run).</summary>
    public ReviewEvalContextUse? Context { get; init; }

    /// <summary>
    /// GitHub #173 follow-up: the run's reviewer calls for the CLI-vs-API A/B: calls, turns, tool calls, how many ran the api tool loop,
    /// and their tokens split into uncached input, cache write, cache read and output, and cost; null when not computed (an imported run).
    /// </summary>
    public ReviewEvalReviewerUsage? Reviewers { get; init; }

    /// <summary>GitHub #173: the findings the run raised (posted or not), for the A/B comparison.</summary>
    public int Findings { get; init; }

    /// <summary>GitHub #173: the reviewers' wall time in seconds (the latest reviewer fan-out, start to end); null when not known.</summary>
    public double? LatencySeconds { get; init; }

    /// <summary>
    /// GitHub #197: the named policyPaths entries that applied to the run (<c>Path policy 'name' applied: reason (ref)</c>), from its
    /// policy stamp; null when none did.
    /// </summary>
    public IReadOnlyList<string>? PathPolicies { get; init; }

    /// <summary>
    /// GitHub #152 follow-up: the run's model calls by cost source and the table that priced them (a <c>Review:Providers</c> table's
    /// name, the CLI and version whose built-in table did), with their count and cost; null when no call recorded a source.
    /// </summary>
    public IReadOnlyList<ReviewPricedCalls>? Pricing { get; init; }

    /// <summary>GitHub #152 follow-up: <see cref="Pricing"/> as one line (<c>3 price table (gateway), 1 CLI (claude-code 2.1.261)</c>).</summary>
    public string? PricedBy => Pricing is null ? null : ReviewModelPricing.Describe(Pricing, ReviewEvals.CallCount);

    /// <summary>
    /// GitHub #392: models the configured price table had no row for, so the CLI's own figure priced them; null when every model
    /// resolved. The CLI's figure agreed with the gateway here, but agreeing by luck is not the same as being priced.
    /// </summary>
    public IReadOnlyList<string>? UnpricedModels { get; init; }

    /// <summary>
    /// GitHub #206: what "posted" was scored from (<see cref="ReviewEvalPostedBasis"/>): <c>posted</c> (what publish posted) or
    /// <c>placement</c> (a dry run or a host that takes no reviews: publish's placement decision); null when the run was not scored.
    /// </summary>
    public string? PostedBasis { get; init; }

    /// <summary>
    /// GitHub #206: the expectations scored (<see cref="ReviewEvalCaseSources"/>): <c>snapshot</c> (the case file as the eval started) or
    /// <c>current</c> (the suite's file now); null for a score built outside an eval.
    /// </summary>
    public string? Expectations { get; init; }

    /// <summary>GitHub #206: the content hash of the case text the expectations were read from.</summary>
    public string? CaseHash { get; init; }

    /// <summary>
    /// GitHub #206: the case file changed (or was removed) since this eval ran; null when the eval kept no snapshot of it or the suite
    /// could not be read.
    /// </summary>
    public bool? CaseChanged { get; init; }

    /// <summary>GitHub #387: how a <c>replyIntent</c> case's replies were read; null for a case that reviews.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReviewReplyIntentCaseScore? ReplyIntent { get; init; }

    /// <summary>GitHub #212: the head SHA the case's run reviewed; null when not known.</summary>
    public string? ReviewedHeadSha { get; init; }

    /// <summary>
    /// GitHub #212: the pull request's head when the case's run started (the head it reviewed, unless the run was pinned to the case's
    /// <c>headSha</c>); null when not known.
    /// </summary>
    public string? PullRequestHeadSha { get; init; }

    /// <summary>
    /// GitHub #212: a GitHub case that pins <c>headSha</c>: true when the pull request's head had moved from it when the run started (the
    /// author pushed since the case was written), false when it had not; null for a case that pins no head or a run that recorded none.
    /// </summary>
    public bool? HeadMoved { get; init; }
}

/// <summary>
/// GitHub #172: one run's (or a sum of runs') context columns. Reads: reviewer <c>Read</c> / <c>Grep</c> calls on files, from the
/// retained transcripts; <see cref="HeldReads"/> on files the pack already held (reads the plan could have saved),
/// <see cref="MissedReads"/> on files it did not (files it should have held). Plan quality: <see cref="OpenedSkipped"/> of the
/// <see cref="OpenedFiles"/> reviewers opened were marked skip by the context plan. Cost: the packs' tokens (each reviewer's first
/// request), the prompt cache's reads and writes, and every node's input and output tokens.
/// </summary>
public sealed record ReviewEvalContextUse(int Reads, int HeldReads, int MissedReads, int OpenedFiles, int OpenedSkipped,
    long FirstRequestTokens, long CacheReadTokens, long CacheWriteTokens, long TotalTokens)
{
    /// <summary>Whether any transcript reads were recorded (without retained transcripts the read columns are zero, not measured).</summary>
    public bool ReadsRecorded { get; init; }

    /// <summary>The share of files reviewers opened that the plan had marked skip; null when none was opened.</summary>
    public double? PlanSkipShare => OpenedFiles == 0 ? null : Math.Round((double)OpenedSkipped / OpenedFiles, 4);

    /// <summary>The columns of one run from its read rows and its token figures.</summary>
    public static ReviewEvalContextUse From(IReadOnlyCollection<ReviewContextRead> reads, long firstRequestTokens, long cacheRead, long cacheWrite,
        long totalTokens)
    {
        var files = reads.GroupBy(r => r.Path, StringComparer.Ordinal).ToList();
        return new ReviewEvalContextUse(reads.Sum(r => r.Reads + r.Greps), reads.Where(r => r.InPack).Sum(r => r.Reads + r.Greps),
            reads.Where(r => !r.InPack).Sum(r => r.Reads + r.Greps), files.Count, files.Count(f => f.Any(r => r.PlanDecision == "skip")),
            firstRequestTokens, cacheRead, cacheWrite, totalTokens)
        {
            ReadsRecorded = reads.Count > 0,
        };
    }

    /// <summary>The sum over several runs; null when none has columns.</summary>
    public static ReviewEvalContextUse? Sum(IEnumerable<ReviewEvalContextUse?> uses)
    {
        var list = uses.OfType<ReviewEvalContextUse>().ToList();
        return list.Count == 0
            ? null
            : new ReviewEvalContextUse(list.Sum(u => u.Reads), list.Sum(u => u.HeldReads), list.Sum(u => u.MissedReads), list.Sum(u => u.OpenedFiles),
                list.Sum(u => u.OpenedSkipped), list.Sum(u => u.FirstRequestTokens), list.Sum(u => u.CacheReadTokens), list.Sum(u => u.CacheWriteTokens),
                list.Sum(u => u.TotalTokens))
            {
                ReadsRecorded = list.Any(u => u.ReadsRecorded),
            };
    }
}

/// <summary>
/// GitHub #173 follow-up: one run's (or a sum of runs') reviewer calls, so the CLI-vs-API A/B (CLI, API single shot, API with the tool
/// loop) repeats in an eval: the reviewer executions, their tokens split into uncached input, cache write, cache read and output (the
/// node columns, summed over every attempt and iteration), and cost; the turns and tool calls and the calls that ran the <c>api</c> tool
/// loop come from the latest fan-out's group records.
/// </summary>
public sealed record ReviewEvalReviewerUsage(int Calls, int Turns, int ToolCalls, int ToolLoopCalls, long UncachedInputTokens, long CacheWriteTokens,
    long CacheReadTokens, long OutputTokens, decimal CostUsd)
{
    /// <summary>The run's reviewer usage from its node token sums and its latest fan-out's group records (null when none).</summary>
    public static ReviewEvalReviewerUsage From(Interfaces.ReviewEvalNodeTokensRow? tokens, IReadOnlyList<Execution.ReviewGroupRecord>? groups) =>
        new(tokens?.ReviewerCalls ?? 0, groups?.Sum(g => g.Activity?.Turns ?? 0) ?? 0, groups?.Sum(g => g.Activity?.ToolCalls ?? 0) ?? 0,
            groups?.Count(g => g.ToolLoop is { On: true }) ?? 0, tokens?.ReviewerUncached ?? 0, tokens?.ReviewerCacheWrite ?? 0,
            tokens?.ReviewerCacheRead ?? 0, tokens?.ReviewerOutput ?? 0, tokens?.ReviewerCost ?? 0m);

    /// <summary>The sum over several runs; null when none has a value.</summary>
    public static ReviewEvalReviewerUsage? Sum(IEnumerable<ReviewEvalReviewerUsage?> uses)
    {
        var list = uses.OfType<ReviewEvalReviewerUsage>().ToList();
        return list.Count == 0
            ? null
            : new ReviewEvalReviewerUsage(list.Sum(u => u.Calls), list.Sum(u => u.Turns), list.Sum(u => u.ToolCalls), list.Sum(u => u.ToolLoopCalls),
                list.Sum(u => u.UncachedInputTokens), list.Sum(u => u.CacheWriteTokens), list.Sum(u => u.CacheReadTokens), list.Sum(u => u.OutputTokens),
                list.Sum(u => u.CostUsd));
    }
}

public sealed record ReviewEvalCaseDiff(string Case, IReadOnlyList<string> Regressions, IReadOnlyList<string> Improvements);

public sealed record ReviewEvalScore(
    string EvalId,
    string Suite,
    IReadOnlyList<ReviewEvalCaseScore> Cases,
    int Passed,
    int Failed,
    int Pending,
    double? Recall,
    int Noise,
    decimal CostUsd,
    string? BaselineEvalId = null,
    IReadOnlyList<ReviewEvalCaseDiff>? Diff = null)
{
    /// <summary>GitHub #118: what the eval's model-cache hits saved across its cases; <see cref="CostUsd"/> is what it spent.</summary>
    public decimal SavedUsd { get; init; }

    /// <summary>GitHub #94: cases the spend ceiling left unclaimed (<c>skipped-budget</c>). Not passed, failed, or pending.</summary>
    public int Skipped { get; init; }

    /// <summary>GitHub #136: the eval's model-cache misses by reason (<c>38 misses: 30 pack.suffix, 8 cli.version</c>).</summary>
    public Cache.ReviewEvalCacheMisses? CacheMisses { get; init; }

    /// <summary>
    /// GitHub #153: reviewer groups per case with a recorded fan-out (the A/B figure for a routing change: 2.0 vs 3.0 per PR);
    /// null when no case recorded its groups.
    /// </summary>
    public double? ReviewersPerCase { get; init; }

    /// <summary>GitHub #155: placement decisions across the cases that state any; null when none does.</summary>
    public ReviewEvalPlacement? Placement { get; init; }

    /// <summary>GitHub #155: the share of stated placements the run got right; null when no case states one.</summary>
    public double? PlacementAccuracy => Placement is { Expected: > 0 } p ? Math.Round((double)p.Correct / p.Expected, 4) : null;

    /// <summary>GitHub #156: sampled answers whose samples disagreed, across the cases (each case lists its own in <c>flips</c>).</summary>
    public int Flips { get; init; }

    /// <summary>GitHub #164: reviewer calls stopped at a per-call cap, across the cases (each case lists its own in <c>capped</c>).</summary>
    public int CappedCalls { get; init; }

    /// <summary>GitHub #172: the cases' context columns summed (reads, plan quality, pack and cache tokens); null when no case has them.</summary>
    public ReviewEvalContextUse? Context { get; init; }

    /// <summary>
    /// GitHub #152 follow-up: the cases' model calls by cost source and the table that priced them, summed; null when no case
    /// recorded any.
    /// </summary>
    public IReadOnlyList<ReviewPricedCalls>? Pricing { get; init; }

    /// <summary>GitHub #152 follow-up: <see cref="Pricing"/> as one line (<c>40 price table (gateway), 2 CLI (claude-code 2.1.261)</c>).</summary>
    public string? PricedBy => Pricing is null ? null : ReviewModelPricing.Describe(Pricing, ReviewEvals.CallCount);

    /// <summary>
    /// GitHub #392: models the configured price table had no row for across the cases, so the CLI's own figure priced them; null when
    /// every model resolved. The CLI's figure agreed with the gateway here, but agreeing by luck is not the same as being priced.
    /// </summary>
    public IReadOnlyList<string>? UnpricedModels { get; init; }

    /// <summary>
    /// GitHub #206: what the cases were scored against: <c>snapshot</c> (each case as the eval started; a case the eval kept no snapshot
    /// of reads its current file) or <c>current</c> (the suite's files now); null for a score built outside an eval.
    /// </summary>
    public string? Expectations { get; init; }

    /// <summary>GitHub #387: the reply classifier's figures over the suite's <c>replyIntent</c> cases; null when it has none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReviewReplyIntentFigures? ReplyIntent { get; init; }

    /// <summary>GitHub #206: cases whose file changed (or was removed) since the eval ran.</summary>
    public int CasesChanged { get; init; }

    /// <summary>GitHub #212: GitHub cases whose pull request's head had moved from the case's pinned <c>headSha</c> when their run started.</summary>
    public int HeadsMoved { get; init; }
}

/// <summary>GitHub #94: loads suites and scores a run against its case. Pure apart from reading the suite folder.</summary>
public static partial class ReviewEvals
{
    public const string TriggerPrefix = "eval:";

    /// <summary>GitHub #207: the label prefix of a soft expectation's check (so the A/B gates' must-find and must-not-post prefixes skip it).</summary>
    public const string SoftPrefix = "soft: ";

    /// <summary>The iteration trigger holds 64 characters: <c>eval:</c>, a 12-character eval id, <c>:</c>, then suite/case.</summary>
    public const int MaxSuiteCaseLength = 64 - 5 - 12 - 1;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex Slug();

    /// <summary>GitHub #212: a commit SHA, full or abbreviated (SHA-1 or SHA-256).</summary>
    [GeneratedRegex(@"^[0-9A-Fa-f]{7,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex CommitSha();

    private static readonly IDeserializer Yaml = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    public static IReadOnlyList<string> Suites(string root) =>
        Directory.Exists(root)
            ? Directory.GetDirectories(root).Select(Path.GetFileName).OfType<string>().Where(s => Slug().IsMatch(s)).Order(StringComparer.Ordinal).ToList()
            : [];

    public static IReadOnlyList<ReviewEvalCase> Load(string root, string suite)
    {
        if (!Slug().IsMatch(suite))
            throw new ArgumentException($"Suite '{suite}' is not a folder name.", nameof(suite));
        var folder = Path.Combine(root, suite);
        if (!Directory.Exists(folder))
            throw new DirectoryNotFoundException($"Suite '{suite}' has no folder under Review:EvalSuitesPath.");
        var cases = new List<ReviewEvalCase>();
        foreach (var file in CaseFiles(folder))
        {
            var text = File.ReadAllText(file);
            var parsed = Parse(text);
            parsed.Name = Path.GetFileNameWithoutExtension(file);
            // GitHub #206: the text an eval start snapshots, and its hash for "case changed since this eval ran".
            (parsed.SourceText, parsed.SourceHash) = (text, CaseHash(text));
            cases.Add(parsed);
        }

        foreach (var c in cases.Where(c => NameProblem(suite, c.Name) is not null))
            throw new ArgumentException(NameProblem(suite, c.Name));
        foreach (var c in cases)
        {
            if (Problems(suite, c).FirstOrDefault() is { } problem)
                throw new ArgumentException(problem.Message, problem.Field);
        }

        return cases;
    }

    private static string? NameProblem(string suite, string name) =>
        Slug().IsMatch(name) && suite.Length + 1 + name.Length <= MaxSuiteCaseLength
            ? null
            : $"Case '{suite}/{name}' needs a short slug name (suite/case at most {MaxSuiteCaseLength} characters).";

    private static IEnumerable<string> CaseFiles(string folder) =>
        Directory.GetFiles(folder).Where(f => f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal);

    /// <summary>
    /// The case's field errors, each with the field's path (<c>case.expect.mustFind[0].minSeverity</c>); <see cref="Load"/> refuses the
    /// suite on the first, <see cref="Validate"/> reports them all. CARD-2214: a <c>minSeverity</c> that names no severity (a typo such as
    /// <c>majr</c>, or a number) would be ignored and the expectation pass vacuously, so the case is refused.
    /// </summary>
    public static IEnumerable<ReviewEvalProblem> Problems(string suite, ReviewEvalCase c)
    {
        if (c.ReplyIntent is { } replies)
        {
            foreach (var problem in ReviewReplyIntentEvals.Problems($"Case '{suite}/{c.Name}':", $"{c.Name}.replyIntent", replies))
                yield return problem;
            if (StatesReview(c))
                yield return new($"{c.Name}.expect", $"Case '{suite}/{c.Name}': a replyIntent case runs no review, so expect and softExpect do not apply; put them in a case of their own.");
            yield break;
        }

        // GitHub #212: a GitHub case's baseSha/headSha pin the range its runs review in place of the pull request's current one, so each
        // is a commit SHA, and a pinned base needs a pinned head.
        if (c.Host == ReviewHost.GitHub)
        {
            foreach (var (value, field) in new[] { (c.BaseSha, "baseSha"), (c.HeadSha, "headSha") })
            {
                if (!string.IsNullOrWhiteSpace(value) && !CommitSha().IsMatch(value.Trim()))
                    yield return new($"{c.Name}.{field}", $"Case '{suite}/{c.Name}': {field} '{value.Trim()}' is not a commit SHA (7 to 64 hex digits).");
            }
            if (!string.IsNullOrWhiteSpace(c.BaseSha) && string.IsNullOrWhiteSpace(c.HeadSha))
                yield return new($"{c.Name}.baseSha", $"Case '{suite}/{c.Name}': baseSha pins the base only with headSha beside it.");
        }

        foreach (var problem in Problems(suite, c, c.Expect, "expect"))
            yield return problem;
        if (c.SoftExpect is { } soft)
        {
            foreach (var problem in Problems(suite, c, soft, "softExpect"))
                yield return problem;
        }
    }

    private static IEnumerable<ReviewEvalProblem> Problems(string suite, ReviewEvalCase c, ReviewEvalExpectations expect, string block)
    {
        var at = $"Case '{suite}/{c.Name}':";
        foreach (var (list, name) in new[] { (expect.MustFind, "mustFind"), (expect.MustNotPost, "mustNotPost") })
        {
            for (var i = 0; i < list.Count; i++)
            {
                var field = $"{c.Name}.{block}.{name}[{i}]";
                // GitHub #155: an unknown placement would never match, and mustNotPost scores no placement, so either is refused.
                if (list[i].Placement is { } placement && (name != "mustFind" || !ReviewPlacementNames.Expectable.Contains(placement, StringComparer.Ordinal)))
                    yield return new($"{field}.placement", name != "mustFind"
                        ? $"{at} placement is a mustFind expectation; mustNotPost already means not posted."
                        : $"{at} placement '{placement}' is not one of {string.Join(", ", ReviewPlacementNames.Expectable)}.");
                if (list[i].MinSeverity is { } raw && !IsSeverity(raw))
                    yield return new($"{field}.minSeverity",
                        $"{at} minSeverity '{raw}' is not one of {string.Join(", ", Enum.GetNames<ReviewSeverity>().Select(n => n.ToLowerInvariant()))}.");
                // GitHub #207: minPhrases counts anyPhrases, and a pattern that does not compile never matches.
                if (list[i].MinPhrases is { } min && (list[i].AnyPhrases.Count == 0 || min < 1 || min > list[i].AnyPhrases.Count))
                    yield return new($"{field}.minPhrases", list[i].AnyPhrases.Count == 0
                        ? $"{at} minPhrases needs anyPhrases."
                        : $"{at} minPhrases {min} is not 1 to the {list[i].AnyPhrases.Count} anyPhrases.");
                if (list[i].Pattern is { Length: > 0 } findPattern && TryRegex(findPattern) is null)
                    yield return new($"{field}.pattern", $"{at} pattern '{findPattern}' is not a regular expression.");
                foreach (var problem in LocationProblems(at, field, list[i].Locations))
                    yield return problem;
            }
        }

        // GitHub #192: a must-not-suggest with neither text nor pattern would pass vacuously, and a pattern that does not compile never matches.
        for (var i = 0; i < expect.MustNotSuggest.Count; i++)
        {
            var expectation = expect.MustNotSuggest[i];
            var field = $"{c.Name}.{block}.mustNotSuggest[{i}]";
            if (string.IsNullOrWhiteSpace(expectation.Text) && string.IsNullOrWhiteSpace(expectation.Pattern))
                yield return new(field, $"{at} a mustNotSuggest needs text or a pattern.");
            if (expectation.Pattern is { Length: > 0 } pattern && TryRegex(pattern) is null)
                yield return new($"{field}.pattern", $"{at} pattern '{pattern}' is not a regular expression.");
            foreach (var problem in LocationProblems(at, field, expectation.Locations))
                yield return problem;
        }

        // GitHub #207: an unknown status never matches; a bound outside the 1-5 scale, or a range with nothing in it, never holds.
        foreach (var status in expect.StatusIn.Where(s => StatusOf(s) is null))
            yield return new($"{c.Name}.{block}.statusIn",
                $"{at} status '{status}' is not one of {string.Join(", ", Enum.GetNames<ReviewRunStatus>().Select(Camel))}.");
        foreach (var (score, least, most) in expect.ScoreBounds())
        {
            if (least is < 1 or > 5)
                yield return new($"{c.Name}.{block}.{score}AtLeast", $"{at} {score}AtLeast {least} is not 1 to 5.");
            if (most is < 1 or > 5)
                yield return new($"{c.Name}.{block}.{score}AtMost", $"{at} {score}AtMost {most} is not 1 to 5.");
            if (least is { } low && most is { } high && low > high)
                yield return new($"{c.Name}.{block}.{score}AtLeast", $"{at} {score}AtLeast {low} is above {score}AtMost {high}.");
        }

        foreach (var (reason, name) in expect.HumanReasonsInclude.Select(r => (r, "humanReasonsInclude"))
                     .Concat(expect.HumanReasonsExclude.Select(r => (r, "humanReasonsExclude"))))
        {
            var trimmed = reason.Trim();
            if (trimmed.Length == 0)
                yield return new($"{c.Name}.{block}.{name}", $"{at} a {name} entry is blank.");
            else if (trimmed.Length > 2 && trimmed.StartsWith('/') && trimmed.EndsWith('/') && TryRegex(trimmed[1..^1]) is null)
                yield return new($"{c.Name}.{block}.{name}", $"{at} '{trimmed}' is not a regular expression.");
        }

        // GitHub #94: a non-positive or non-finite latency bound would never fail a slow run, so the suite is refused.
        if (expect.MaxLatencySeconds is { } latency && (latency <= 0 || !double.IsFinite(latency)))
            yield return new($"{c.Name}.{block}.maxLatencySeconds", $"{at} maxLatencySeconds must be a finite number above zero.");
    }

    /// <summary>GitHub #207: a location with neither a file nor lines would match anywhere, and a line window is [first, last].</summary>
    private static IEnumerable<ReviewEvalProblem> LocationProblems(string at, string field, List<ReviewEvalLocation> locations)
    {
        for (var i = 0; i < locations.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(locations[i].File) && locations[i].Lines.Count == 0)
                yield return new($"{field}.locations[{i}]", $"{at} a location needs a file or a line window.");
            else if (locations[i].Lines.Count is not (0 or 2) || (locations[i].Lines.Count == 2 && locations[i].Lines[0] > locations[i].Lines[1]))
                yield return new($"{field}.locations[{i}].lines", $"{at} a location's lines are [first, last].");
        }
    }

    /// <summary>GitHub #207: a run status by name, ignoring case, dashes and underscores (<c>at-gate</c>, <c>AtGate</c>); null when none.</summary>
    internal static ReviewRunStatus? StatusOf(string name) =>
        Enum.TryParse<ReviewRunStatus>(name.Replace("-", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal).Trim(), ignoreCase: true,
            out var status) && Enum.IsDefined(status) && !int.TryParse(name, out _)
            ? status
            : null;

    private static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    /// <summary>
    /// GitHub #207: checks a suite without running it: every case file is read, and each reports its parse error or its field errors
    /// (what <see cref="Load"/> would refuse the suite on), and as warnings its fields the case format does not know (ignored when it runs)
    /// and an empty expectation set (it would always pass).
    /// </summary>
    public static ReviewEvalSuiteValidation Validate(string root, string suite, Func<ReviewEvalCase, IEnumerable<ReviewEvalProblem>>? more = null)
    {
        if (!Slug().IsMatch(suite))
            throw new ArgumentException($"Suite '{suite}' is not a folder name.", nameof(suite));
        var folder = Path.Combine(root, suite);
        if (!Directory.Exists(folder))
            throw new DirectoryNotFoundException($"Suite '{suite}' has no folder under Review:EvalSuitesPath.");
        var results = new List<ReviewEvalCaseValidation>();
        foreach (var file in CaseFiles(folder))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var errors = new List<ReviewEvalProblem>();
            var warnings = new List<ReviewEvalProblem>();
            if (NameProblem(suite, name) is { } nameProblem)
                errors.Add(new(name, nameProblem));
            var text = File.ReadAllText(file);
            ReviewEvalCase? parsed = null;
            try
            {
                parsed = Parse(text);
                parsed.Name = name;
                UnknownFields(text, name, warnings);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or YamlDotNet.Core.YamlException)
            {
                errors.Add(new(name, $"Case '{suite}/{name}' does not parse: {ex.Message}"));
            }

            if (parsed is not null)
            {
                errors.AddRange(Problems(suite, parsed));
                if (more is not null)
                    errors.AddRange(more(parsed));
                if (parsed.ReplyIntent is { } replies ? replies.Replies.All(r => !r.TextJudgeable) : !StatesReview(parsed))
                    warnings.Add(new($"{name}.expect", $"Case '{suite}/{name}' states no expectations, so it always passes."));
            }

            results.Add(new(name, Path.GetFileName(file), errors.Count == 0, errors, warnings));
        }

        return new(suite, results.All(r => r.Valid), results.Count, results.Count(r => !r.Valid), results.Sum(r => r.Warnings.Count), results);
    }

    private static bool StatesReview(ReviewEvalCase c) =>
        Score(c, new ReviewEvalRunState(Guid.Empty, ReviewRunStatus.Closed, [], [], [], 0m)).Checks.Count > 0;

    /// <summary>GitHub #207: the case's fields the format does not know (a misspelt <c>anyPhrase</c>), which a run ignores.</summary>
    private static void UnknownFields(string text, string name, List<ReviewEvalProblem> warnings)
    {
        var stream = new YamlDotNet.RepresentationModel.YamlStream();
        stream.Load(new StringReader(text));
        if (stream.Documents.Count > 0)
            UnknownFields(stream.Documents[0].RootNode, typeof(ReviewEvalCase), name, warnings);
    }

    private static void UnknownFields(YamlDotNet.RepresentationModel.YamlNode node, Type type, string path, List<ReviewEvalProblem> warnings)
    {
        if (node is not YamlDotNet.RepresentationModel.YamlMappingNode map)
            return;
        var fields = type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Where(p => p.CanWrite && !p.IsDefined(typeof(YamlIgnoreAttribute), inherit: true))
            .ToDictionary(p => CamelCaseNamingConvention.Instance.Apply(p.Name), p => p.PropertyType, StringComparer.Ordinal);
        foreach (var (keyNode, value) in map.Children)
        {
            var key = (keyNode as YamlDotNet.RepresentationModel.YamlScalarNode)?.Value ?? "";
            if (!fields.TryGetValue(key, out var fieldType))
            {
                warnings.Add(new($"{path}.{key}", $"'{key}' is not a field of the case format here; a run ignores it."));
                continue;
            }

            if (fieldType.IsGenericType && fieldType.GetGenericTypeDefinition() == typeof(List<>)
                && fieldType.GetGenericArguments()[0] is { IsClass: true } item && item != typeof(string)
                && value is YamlDotNet.RepresentationModel.YamlSequenceNode items)
            {
                for (var i = 0; i < items.Children.Count; i++)
                    UnknownFields(items.Children[i], item, $"{path}.{key}[{i}]", warnings);
            }
            else if (fieldType.IsClass && fieldType != typeof(string) && !fieldType.IsGenericType)
                UnknownFields(value, fieldType, $"{path}.{key}", warnings);
        }
    }

    /// <summary>
    /// GitHub #207 item 7: the cases an eval start runs and how many times each: <paramref name="names"/> (null or empty: the whole suite,
    /// in the suite's order), each <paramref name="repeats"/> times unless <paramref name="caseRepeats"/> names it. An unknown case, a
    /// <paramref name="caseRepeats"/> entry for a case not run, or a count outside 1 to <paramref name="maxRepeats"/> is refused
    /// (<see cref="ArgumentException.ParamName"/> is the request field).
    /// </summary>
    public static IReadOnlyList<(ReviewEvalCase Case, int Repeats)> Plan(IReadOnlyList<ReviewEvalCase> suite, IReadOnlyCollection<string>? names, int repeats,
        IReadOnlyDictionary<string, int>? caseRepeats, int maxRepeats)
    {
        var chosen = names is { Count: > 0 }
            ? names.Select(n => (n ?? "").Trim()).ToHashSet(StringComparer.Ordinal)
            : suite.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        if (chosen.Where(n => suite.All(c => c.Name != n)).Order(StringComparer.Ordinal).ToList() is { Count: > 0 } unknown)
            throw new ArgumentException($"The suite has no case {string.Join(", ", unknown.Select(n => $"'{n}'"))}.", "cases");
        foreach (var (name, count) in caseRepeats ?? new Dictionary<string, int>())
        {
            if (!chosen.Contains(name))
                throw new ArgumentException($"caseRepeats names '{name}', which this eval does not run.", "caseRepeats");
            if (count < 1 || count > maxRepeats)
                throw new ArgumentException($"caseRepeats '{name}' is 1 to {maxRepeats}.", "caseRepeats");
        }

        return suite.Where(c => chosen.Contains(c.Name))
            .Select(c => (c, caseRepeats is not null && caseRepeats.TryGetValue(c.Name, out var n) ? n : repeats)).ToList();
    }

    private static Regex? TryRegex(string pattern)
    {
        try
        {
            return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// GitHub #192: whether <paramref name="text"/> carries <paramref name="wanted"/>: a <c>/pattern/</c> matches it, or the text contains it,
    /// or (<paramref name="byWords"/>) it holds at least two thirds of the wanted text's words of four letters or more.
    /// </summary>
    internal static bool Carries(string text, string wanted, bool byWords)
    {
        wanted = wanted.Trim();
        if (wanted.Length > 2 && wanted.StartsWith('/') && wanted.EndsWith('/'))
            return TryRegex(wanted[1..^1]) is { } regex && SafeMatch(regex, text);
        if (text.Contains(wanted, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!byWords)
            return false;
        var words = Regex.Matches(wanted.ToLowerInvariant(), @"[a-z0-9]{4,}").Select(m => m.Value).Distinct().ToList();
        var lower = text.ToLowerInvariant();
        return words.Count > 0 && words.Count(w => lower.Contains(w, StringComparison.Ordinal)) * 3 >= words.Count * 2;
    }

    private static bool SafeMatch(Regex regex, string text)
    {
        try
        {
            return regex.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>GitHub #192: the text a suggestion expectation reads of a finding: its suggestion, else its body.</summary>
    private static string SuggestionText(ReviewEvalFinding f) => string.IsNullOrWhiteSpace(f.Suggestion) ? f.Body : f.Suggestion + "\n" + f.Body;

    private static bool IsSeverity(string raw) =>
        Enum.GetNames<ReviewSeverity>().Any(n => string.Equals(n, raw.Trim(), StringComparison.OrdinalIgnoreCase));

    public static bool IsSlug(string name) => Slug().IsMatch(name);

    public static ReviewEvalCase Parse(string yaml)
    {
        SafeYaml.Check(yaml);
        return Yaml.Deserialize<ReviewEvalCase>(yaml) ?? new ReviewEvalCase();
    }

    /// <summary>GitHub #206: a case file's content hash: SHA-256 (lower-case hex) of its text with line endings as <c>\n</c>.</summary>
    public static string CaseHash(string text) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n"))));

    /// <summary>
    /// GitHub #206: the cases an eval is scored against. On a snapshot (the default) each of <paramref name="evalCases"/> (the cases the
    /// eval ran) reads its snapshot, and its current file only when the eval kept none (an eval started before GitHub #206); a case added
    /// to the suite later is not part of an eval that kept snapshots. With <paramref name="useCurrent"/> the eval's cases are scored against
    /// their current files (GitHub #207: only the cases it ran, so an eval of selected cases stays those); an eval that kept no snapshot
    /// at all scores every case of the current suite, as before GitHub #206. <see cref="ReviewEvalScoredCase.Changed"/> compares the
    /// snapshot's hash with the current file's (a removed file has changed); <paramref name="current"/> is null when the suite could not
    /// be read, and is then needed only for a case without a snapshot.
    /// </summary>
    public static IReadOnlyList<ReviewEvalScoredCase> CasesToScore(IReadOnlyList<ReviewEvalCase>? current,
        IReadOnlyDictionary<string, ReviewEvalCaseSnapshot> snapshots, IReadOnlyCollection<string> evalCases, bool useCurrent)
    {
        var byName = current?.ToDictionary(c => c.Name, StringComparer.Ordinal);
        bool? Changed(string name) => !snapshots.TryGetValue(name, out var snap) || byName is null
            ? null
            : !byName.TryGetValue(name, out var now) || now.SourceHash != snap.Hash;

        if (useCurrent || snapshots.Count == 0)
        {
            if (current is null)
                throw new InvalidOperationException("The suite's current case files are needed and could not be read.");
            // GitHub #207: an eval that kept snapshots is the cases it ran (the suite as it started, or the cases a start selected), so a
            // re-score against the current files scores those; a case added since, or one it did not select, is not part of it.
            var ran = snapshots.Count == 0 ? null : evalCases.ToHashSet(StringComparer.Ordinal);
            return current.Where(c => ran is null || ran.Contains(c.Name))
                .Select(c => new ReviewEvalScoredCase(c, ReviewEvalCaseSources.Current, c.SourceHash, Changed(c.Name))).ToList();
        }

        var cases = new List<ReviewEvalScoredCase>();
        foreach (var name in evalCases.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (snapshots.TryGetValue(name, out var snap) && TryParseSnapshot(name, snap) is { } kept)
                cases.Add(new(kept, ReviewEvalCaseSources.Snapshot, snap.Hash, Changed(name)));
            else if (byName is null)
                throw new InvalidOperationException($"Case '{name}' kept no snapshot and the suite's current case files could not be read.");
            else if (byName.TryGetValue(name, out var now))
                cases.Add(new(now, ReviewEvalCaseSources.Current, now.SourceHash, null));
        }

        return cases;
    }

    private static ReviewEvalCase? TryParseSnapshot(string name, ReviewEvalCaseSnapshot snapshot)
    {
        try
        {
            var parsed = Parse(snapshot.Text);
            (parsed.Name, parsed.SourceText, parsed.SourceHash) = (name, snapshot.Text, snapshot.Hash);
            return parsed;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or YamlDotNet.Core.YamlException)
        {
            // A snapshot that no longer reads (a stricter parser) falls back to the current file.
            return null;
        }
    }

    /// <summary>GitHub #206: a case's score labelled with the expectations it was scored against.</summary>
    public static ReviewEvalCaseScore Labelled(ReviewEvalCaseScore score, ReviewEvalScoredCase scored, Func<string, string?>? repoWeb = null) =>
        score with { Expectations = scored.Source, CaseHash = scored.Hash, CaseChanged = scored.Changed, Pull = PullOf(scored.Case, repoWeb) };

    /// <summary>
    /// GitHub #286: what the case reviews, for its row's link: the pull request's page, or for a commit pair with no pull request the
    /// compare view; no link on a local host or when the repo's web page is not known.
    /// </summary>
    public static ReviewEvalCasePullDto? PullOf(ReviewEvalCase c, Func<string, string?>? repoWeb)
    {
        if (string.IsNullOrWhiteSpace(c.Repo))
            return null;
        var web = c.Host == ReviewHost.GitHub ? repoWeb?.Invoke(c.Repo) : null;
        var (baseSha, headSha) = (Blank(c.BaseSha), Blank(c.HeadSha));
        var url = web is null ? null
            : c.PrNumber is { } number ? $"{web}/pull/{number}"
            : baseSha is not null && headSha is not null ? $"{web}/compare/{baseSha}...{headSha}"
            : null;
        return new(c.Repo.Trim(), c.PrNumber, baseSha, headSha, url);

        static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static readonly ISerializer YamlOut = new SerializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitEmptyCollections | DefaultValuesHandling.OmitNull)
        .Build();

    public static string Write(ReviewEvalCase c, string? header = null) =>
        (header ?? "# Imported from a review run (GitHub #94). Review the expectations before relying on them.\n") + YamlOut.Serialize(new
        {
            c.Host, c.Repo, c.PrNumber, c.BaseSha, c.HeadSha, c.WorkflowRevisionId, c.CliProfile, c.Expect, c.SoftExpect, c.ReplyIntent,
        });

    /// <summary>The window either side of a finding's line that an imported expectation accepts.</summary>
    public const int ImportLineWindow = 5;

    /// <summary>
    /// GitHub #94 item 5: a case from a past run's labelled outcomes. A finding the author fixed, will fix or accepted, and
    /// one another reviewer raised (#64), is a <c>mustFind</c> (file, a line window, its severity); a dismissed finding is a
    /// <c>mustNotPost</c> (file and a narrow window). Disputed and still-open findings carry no label and are left out.
    /// </summary>
    public static ReviewEvalCase FromRun(ReviewHost host, string repo, int? prNumber, string? baseSha, string? headSha,
        IReadOnlyList<(string File, int? Line, ReviewSeverity Severity, ReviewFindingStatus Status, bool External)> findings)
    {
        // GitHub #212: a PR case is pinned at the base and head the run reviewed too, so it keeps its meaning after the author pushes.
        var c = new ReviewEvalCase { Host = host, Repo = repo, PrNumber = prNumber, BaseSha = Blank(baseSha), HeadSha = Blank(headSha) };
        foreach (var f in findings.Where(f => f.File.Length > 0))
        {
            List<int> Window(int width) => f.Line is { } line ? [Math.Max(1, line - width), line + width] : [];
            var accepted = f.Status is ReviewFindingStatus.Fixed or ReviewFindingStatus.WillFix or ReviewFindingStatus.Accepted;
            if (accepted || (f.External && f.Status is ReviewFindingStatus.Open))
                c.Expect.MustFind.Add(new ReviewEvalFindingExpectation
                {
                    File = f.File, Lines = Window(ImportLineWindow),
                    MinSeverity = (f.External ? ReviewSeverity.Minor : f.Severity).ToString().ToLowerInvariant(), Posted = true,
                });
            else if (f.Status is ReviewFindingStatus.Dismissed)
                c.Expect.MustNotPost.Add(new ReviewEvalFindingExpectation { File = f.File, Lines = Window(1), Posted = true });
        }

        return c;
    }

    public static string Trigger(string evalId, string suite, string caseName) => $"{TriggerPrefix}{evalId}:{suite}/{caseName}";

    /// <summary>
    /// GitHub #294 (CARD-2525): the trigger as a reviewer pack shows it. An eval trigger drops its eval id
    /// (<c>eval:&lt;suite&gt;/&lt;case&gt;</c>): every run of an eval has a new id, which would make the pack, and with it the
    /// reviewer's model-call cache key, differ in each run, so a later run of the eval could never replay its reviewer calls.
    /// Any other trigger is shown as it is.
    /// </summary>
    public static string? PackTrigger(string? trigger) =>
        ParseTrigger(trigger) is { } eval ? $"{TriggerPrefix}{eval.Suite}/{eval.Case}" : trigger;

    /// <summary>The eval id, suite and case of an eval trigger, or null.</summary>
    public static (string EvalId, string Suite, string Case)? ParseTrigger(string? trigger)
    {
        if (trigger is null || !trigger.StartsWith(TriggerPrefix, StringComparison.Ordinal))
            return null;
        var rest = trigger[TriggerPrefix.Length..];
        var colon = rest.IndexOf(':');
        var slash = rest.IndexOf('/', Math.Max(colon, 0));
        if (colon <= 0 || slash < 0)
            return null;
        return (rest[..colon], rest[(colon + 1)..slash], rest[(slash + 1)..]);
    }

    public static ReviewEvalCaseScore Score(ReviewEvalCase @case, ReviewEvalRunState? run)
    {
        if (run is null)
            return new(@case.Name, null, "missing", [], null, 0, 0);
        if (run.Status is ReviewRunStatus.Queued or ReviewRunStatus.Running)
            return new(@case.Name, run.RunId, "pending", [], null, 0, run.CostUsd) { SavedUsd = run.SavedUsd, PackMode = run.PackMode };
        // GitHub #94: the suite was already at its spend ceiling, so this case was not claimed and is not scored.
        if (run.Status == ReviewRunStatus.SkippedBudget)
            return new(@case.Name, run.RunId, "skipped-budget", [], null, 0, 0m);

        var checks = new List<ReviewEvalCheck>();
        if (run.Status == ReviewRunStatus.Failed)
            checks.Add(new("run completes", false, "the run failed"));

        // GitHub #206: a run that could not post (a dry run, a host that takes no reviews) scores "posted" from publish's placement.
        var basis = ReviewEvalPostedBasis.Of(run);
        bool IsPosted(ReviewEvalFinding f) => ReviewEvalPostedBasis.IsPosted(f, basis);
        string PostedAt(ReviewEvalFinding f) => basis == ReviewEvalPostedBasis.Placement && !f.Posted
            ? $"{f.Key} placed {f.Placement} at {f.File}:{f.Line}"
            : $"{f.Key} posted at {f.File}:{f.Line}";

        var matched = new HashSet<string>(StringComparer.Ordinal);
        var (found, counted) = (0, 0);
        var (placementExpected, placementCorrect, placementByFacts) = (0, 0, 0);
        var posted = run.Findings.Where(IsPosted).ToList();

        // GitHub #207: a soft check is labelled and flagged, and counts in neither pass/fail, recall nor placement accuracy.
        void Add(string expectation, bool passed, string detail, string? findingKey, bool soft) =>
            checks.Add(new(soft ? SoftPrefix + expectation : expectation, passed, detail) { FindingKey = findingKey, Soft = soft });

        void Expect(ReviewEvalExpectations expect, bool allSoft)
        {
            foreach (var expected in expect.MustFind)
            {
                var soft = allSoft || expected.Soft;
                var hit = FindExpected(expected, run, basis);
                if (hit is not null)
                    matched.Add(hit.Key);
                if (!soft)
                {
                    counted++;
                    found += hit is null ? 0 : 1;
                }

                Add($"must find {expected}", hit is not null,
                    hit is null ? Near(expected, run.Findings, basis) : $"{hit.Key} {hit.Severity.ToString().ToLowerInvariant()} at {hit.File}:{hit.Line}", hit?.Key, soft);
                // GitHub #192: the direction the finding's suggestion should take.
                if (expected.Direction is { Length: > 0 } direction)
                {
                    var taken = hit is not null && Carries(SuggestionText(hit) + "\n" + hit.Title, direction, byWords: true);
                    Add($"direction of {expected}: {direction}", taken,
                        hit is null ? "not found" : taken ? $"{hit.Key} suggests it" : $"{hit.Key} suggests: {Short(SuggestionText(hit))}", hit?.Key, soft);
                }

                if (expected.Placement is not { } placement)
                    continue;

                // GitHub #155: the placement decision, with the scores that made it.
                var placed = hit is not null && ReviewPlacementNames.Satisfies(hit.Placement, placement);
                if (!soft)
                {
                    placementExpected++;
                    placementCorrect += placed ? 1 : 0;
                    placementByFacts += hit?.PlacedBy == ReviewPlacementScore.Facts ? 1 : 0;
                }

                Add($"place {expected} {placement}", placed, hit is null ? "not found" : PlacementDetail(hit), hit?.Key, soft);
            }

            foreach (var forbidden in expect.MustNotPost)
            {
                var hit = run.Findings.FirstOrDefault(f => IsPosted(f) && Matches(forbidden, f));
                Add($"must not post {forbidden}", hit is null, hit is null ? "not posted" : PostedAt(hit), hit?.Key, allSoft || forbidden.Soft);
            }

            // GitHub #192: suggestions a person rejected must not be made again.
            foreach (var forbidden in expect.MustNotSuggest)
            {
                var wanted = forbidden.Text is { Length: > 0 } text ? text : $"/{forbidden.Pattern}/";
                var hit = run.Findings.FirstOrDefault(f => IsPosted(f) && InAnyWindow(forbidden.File, forbidden.Lines, forbidden.Locations, f)
                    && Carries(SuggestionText(f), wanted, byWords: false));
                Add($"must not suggest {forbidden}", hit is null, hit is null ? "not suggested" : $"{hit.Key} suggests it at {hit.File}:{hit.Line}", hit?.Key,
                    allSoft || forbidden.Soft);
            }

            var categories = $"categories: {string.Join(", ", run.Categories)}";
            foreach (var category in expect.Categories)
                Add($"category {category}", run.Categories.Contains(category, StringComparer.OrdinalIgnoreCase), categories, null, allSoft);
            // GitHub #207: categories categorise must not assign, its change kind, and bounds on its blast-radius scores.
            foreach (var category in expect.CategoriesExclude)
                Add($"category excludes {category}", !run.Categories.Contains(category, StringComparer.OrdinalIgnoreCase), categories, null, allSoft);
            if (expect.ChangeKindIn.Count > 0)
                Add($"change kind in {string.Join(", ", expect.ChangeKindIn)}",
                    run.ChangeKind is { } kind && expect.ChangeKindIn.Contains(kind, StringComparer.OrdinalIgnoreCase),
                    run.ChangeKind is null ? "categorise gave no change kind" : $"change kind {run.ChangeKind}", null, allSoft);
            foreach (var (score, least, most) in expect.ScoreBounds())
            {
                var value = run.Blast?.Of(score);
                var detail = value is null ? $"{score} not scored" : $"{score} {value}";
                if (least is { } low)
                    Add($"{score} at least {low}", value >= low, detail, null, allSoft);
                if (most is { } high)
                    Add($"{score} at most {high}", value <= high, detail, null, allSoft);
            }

            foreach (var check in expect.SelectIncludes)
                Add($"select includes {check}", run.Selected.Contains(check, StringComparer.OrdinalIgnoreCase), $"selected: {string.Join(", ", run.Selected)}", null, allSoft);
            foreach (var check in expect.SelectExcludes)
                Add($"select excludes {check}", !run.Selected.Contains(check, StringComparer.OrdinalIgnoreCase), $"selected: {string.Join(", ", run.Selected)}", null, allSoft);
            // GitHub #207: a check select considered (after the trigger prefilter), whether or not it picked it.
            foreach (var check in expect.CandidatesInclude)
                Add($"candidates include {check}", run.Candidates.Contains(check, StringComparer.OrdinalIgnoreCase),
                    run.Candidates.Count == 0 ? "no candidates recorded" : $"candidates: {string.Join(", ", run.Candidates)}", null, allSoft);

            foreach (var expected in expect.Verify)
            {
                var outcomes = run.VerifyDecisions.Where(d =>
                        !string.IsNullOrWhiteSpace(expected.File) && d.File.EndsWith(expected.File, StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(expected.Title) && d.Title.Contains(expected.Title, StringComparison.OrdinalIgnoreCase))
                    .Select(d => d.Outcome).Distinct(StringComparer.Ordinal).ToList();
                Add($"verify {expected.File} \"{expected.Title}\" as {expected.Outcome}", outcomes.Count == 1 && outcomes[0] == expected.Outcome,
                    outcomes.Count == 0 ? "no matching verifier decision" : string.Join(", ", outcomes), null, allSoft || expected.Soft);
            }

            // GitHub #207: the human gate and the run's outcome.
            var reasons = run.HumanReasons.Count == 0 ? "no reasons" : string.Join("; ", run.HumanReasons);
            if (expect.NeedsHuman is { } needsHuman)
                Add(needsHuman ? "needs human" : "needs no human", run.NeedsHuman == needsHuman,
                    run.NeedsHuman is null ? "the human-approval question did not run" : run.NeedsHuman == true ? $"needs human: {reasons}" : "no rule needs a human",
                    null, allSoft);
            foreach (var reason in expect.HumanReasonsInclude)
                Add($"human reasons include {reason}", run.HumanReasons.Any(r => Carries(r, reason, byWords: false)), reasons, null, allSoft);
            foreach (var reason in expect.HumanReasonsExclude)
                Add($"human reasons exclude {reason}", !run.HumanReasons.Any(r => Carries(r, reason, byWords: false)), reasons, null, allSoft);
            if (expect.BotApproves is { } botApproves)
            {
                var approved = run.BotApproved ?? run.Status == ReviewRunStatus.Approved;
                Add(botApproves ? "bot approves" : "bot does not approve", approved == botApproves,
                    approved ? "the bot approved" : $"the bot did not approve (status {Camel(run.Status.ToString())})", null, allSoft);
            }

            if (expect.StatusIn.Count > 0)
                Add($"status in {string.Join(", ", expect.StatusIn)}", expect.StatusIn.Any(s => StatusOf(s) == run.Status),
                    $"status {Camel(run.Status.ToString())}", null, allSoft);

            if (expect.MaxPosted is { } maxPosted)
                Add($"at most {maxPosted} posted", posted.Count <= maxPosted,
                    basis == ReviewEvalPostedBasis.Placement ? $"{posted.Count} posted (by placement)" : $"{posted.Count} posted", null, allSoft);
            if (expect.MaxCostUsd is { } maxCost)
                Add($"cost at most ${maxCost}", run.CostUsd <= maxCost, $"${run.CostUsd:0.####}", null, allSoft);
            if (expect.MaxLatencySeconds is { } maxLatency)
            {
                var recorded = run.LatencySeconds;
                var within = recorded is { } seconds && double.IsFinite(seconds) && seconds <= maxLatency;
                Add($"latency at most {Seconds(maxLatency)}", within,
                    recorded is { } got && double.IsFinite(got) ? Seconds(got) : "latency not recorded", null, allSoft);
            }
        }

        Expect(@case.Expect, allSoft: false);
        if (@case.SoftExpect is { } softExpect)
            Expect(softExpect, allSoft: true);

        // GitHub #212: a GitHub case that pins its head is scored only on a run that reviewed that head; a run that reviewed the pull
        // request's moved head (one made before runs honoured the pin) fails the case, and the score shows both heads.
        var pinnedHead = @case.PrNumber is not null && !string.IsNullOrWhiteSpace(@case.HeadSha) ? @case.HeadSha.Trim() : null;
        var reviewed = run.ReviewedHeadSha is { Length: > 0 } r ? r : null;
        var prHead = run.PullRequestHeadSha ?? reviewed;
        if (pinnedHead is not null && reviewed is not null)
        {
            var onPin = SameSha(reviewed, pinnedHead);
            checks.Add(new($"reviews the pinned head {ReviewIntake.Short(pinnedHead)}", onPin, onPin
                ? prHead is not null && !SameSha(prHead, pinnedHead)
                    ? $"reviewed {ReviewIntake.Short(reviewed)}; the pull request's head is now {ReviewIntake.Short(prHead)}"
                    : $"reviewed {ReviewIntake.Short(reviewed)}, the pull request's head"
                : $"head moved since the case was written: the run reviewed {ReviewIntake.Short(reviewed)}, the case pins {ReviewIntake.Short(pinnedHead)}"));
        }

        var recall = counted == 0 ? (double?)null : (double)found / counted;
        var noise = posted.Count(f => !matched.Contains(f.Key));
        return new(@case.Name, run.RunId, "scored", checks, recall, noise, run.CostUsd)
        {
            SavedUsd = run.SavedUsd, PackMode = run.PackMode, Findings = run.Findings.Count,
            Placement = placementExpected == 0 ? null : new(placementExpected, placementCorrect, placementByFacts),
            Flips = run.ScoreFlips.Count == 0 ? null : run.ScoreFlips,
            PostedBasis = basis,
            ReviewedHeadSha = reviewed,
            PullRequestHeadSha = prHead,
            HeadMoved = pinnedHead is null || prHead is null ? null : !SameSha(prHead, pinnedHead),
            LatencySeconds = run.LatencySeconds,
        };
    }

    /// <summary>GitHub #94: integral seconds as <c>30s</c>; a fractional value keeps significant digits.</summary>
    private static string Seconds(double seconds) =>
        (seconds == Math.Truncate(seconds)
            ? seconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture)
            : seconds.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)) + "s";

    /// <summary>GitHub #212: two commit SHAs name the same commit (case-insensitive; an abbreviated one matches as a prefix).</summary>
    internal static bool SameSha(string a, string b)
    {
        var (x, y) = (a.Trim(), b.Trim());
        return x.Length >= 7 && y.Length >= 7 && (x.Length <= y.Length
            ? y.StartsWith(x, StringComparison.OrdinalIgnoreCase)
            : x.StartsWith(y, StringComparison.OrdinalIgnoreCase));
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>GitHub #155: <c>F3 inline by facts (facts 0.86, reviewer 0.40)</c>; a finding placed before it was recorded says so.</summary>
    private static string PlacementDetail(ReviewEvalFinding hit)
    {
        var scores = string.Join(", ", new[]
        {
            hit.Facts is { } facts ? $"facts {facts:0.00}" : null,
            hit.Confidence is { } reviewer ? $"reviewer {reviewer:0.00}" : null,
        }.OfType<string>());
        return $"{hit.Key} {hit.Placement ?? "placement not recorded"}" + (hit.PlacedBy is { } by ? $" by {by}" : "")
            + (scores.Length > 0 ? $" ({scores})" : "");
    }

    public static ReviewEvalScore Summarise(string evalId, string suite, IReadOnlyList<ReviewEvalCaseScore> cases)
    {
        var recalls = cases.Where(c => c.Recall is not null).Select(c => c.Recall!.Value).ToList();
        var placements = cases.Select(c => c.Placement).OfType<ReviewEvalPlacement>().ToList();
        return new(evalId, suite, cases,
            cases.Count(c => c.Passed),
            cases.Count(c => c.State is "scored" or "missing" && !c.Passed),
            cases.Count(c => c.State == "pending"),
            recalls.Count == 0 ? null : Math.Round(recalls.Average(), 4),
            cases.Sum(c => c.Noise),
            cases.Sum(c => c.CostUsd))
        {
            SavedUsd = cases.Sum(c => c.SavedUsd),
            Placement = placements.Count == 0 ? null
                : new(placements.Sum(p => p.Expected), placements.Sum(p => p.Correct), placements.Sum(p => p.ByFacts)),
            Flips = cases.Sum(c => c.Flips?.Count ?? 0),
            CappedCalls = cases.Sum(c => c.Capped?.Count ?? 0),
            Context = ReviewEvalContextUse.Sum(cases.Select(c => c.Context)),
            Pricing = SumPricing(cases.Select(c => c.Pricing)),
            UnpricedModels = cases.SelectMany(c => c.UnpricedModels ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToList() is { Count: > 0 } models
                ? models
                : null,
            CasesChanged = cases.Count(c => c.CaseChanged == true),
            HeadsMoved = cases.Count(c => c.HeadMoved == true),
            ReplyIntent = ReviewReplyIntentEvals.Figures(cases.Select(c => c.ReplyIntent)),
            Skipped = cases.Count(c => c.State == "skipped-budget"),
        };
    }

    /// <summary>GitHub #152 follow-up: a call count as the eval report writes it (<c>1,204</c>).</summary>
    internal static string CallCount(int calls) => calls.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>GitHub #152 follow-up: priced calls summed by source and table; null when none has any.</summary>
    public static IReadOnlyList<ReviewPricedCalls>? SumPricing(IEnumerable<IReadOnlyList<ReviewPricedCalls>?> pricings)
    {
        var rows = pricings.OfType<IReadOnlyList<ReviewPricedCalls>>().SelectMany(p => p).ToList();
        return rows.Count == 0
            ? null
            : rows.GroupBy(r => (r.Source, r.Table))
                .Select(g => new ReviewPricedCalls(g.Key.Source, g.Key.Table, g.Sum(r => r.Calls), g.Sum(r => r.CostUsd)))
                .OrderBy(r => r.Source, StringComparer.Ordinal).ThenBy(r => r.Table ?? "", StringComparer.Ordinal)
                .ToList();
    }

    /// <summary>Per case: expectations that passed in the baseline and fail now (regressions), and the reverse.</summary>
    public static IReadOnlyList<ReviewEvalCaseDiff> Diff(ReviewEvalScore current, ReviewEvalScore baseline)
    {
        var diffs = new List<ReviewEvalCaseDiff>();
        foreach (var now in current.Cases.Where(c => c.State == "scored"))
        {
            if (baseline.Cases.FirstOrDefault(b => b.Case == now.Case && b.State == "scored") is not { } before)
                continue;
            var was = before.Checks.ToDictionary(c => c.Expectation, c => c.Passed);
            var regressions = now.Checks.Where(c => !c.Passed && was.GetValueOrDefault(c.Expectation, false)).Select(c => c.Expectation).ToList();
            var improvements = now.Checks.Where(c => c.Passed && was.TryGetValue(c.Expectation, out var p) && !p).Select(c => c.Expectation).ToList();
            if (regressions.Count > 0 || improvements.Count > 0)
                diffs.Add(new(now.Case, regressions, improvements));
        }

        return diffs;
    }

    /// <summary>The finding an expectation finds; with a <c>placement</c> (GitHub #155) a finding left below the bar counts, and the placement check scores it.</summary>
    internal static ReviewEvalFinding? FindExpected(ReviewEvalFindingExpectation expected, ReviewEvalRunState run) =>
        FindExpected(expected, run, ReviewEvalPostedBasis.Of(run));

    /// <summary>GitHub #206: "posted" on <paramref name="basis"/> (placement for a run that could not post).</summary>
    private static ReviewEvalFinding? FindExpected(ReviewEvalFindingExpectation expected, ReviewEvalRunState run, string basis) =>
        run.Findings.FirstOrDefault(f => Matches(expected, f)
            && (!expected.Posted || expected.Placement is not null || ReviewEvalPostedBasis.IsPosted(f, basis)));

    private static bool InWindow(string file, List<int> lines, ReviewEvalFinding finding) =>
        (file.Length == 0 || finding.File.Replace('\\', '/').EndsWith(file.Replace('\\', '/').TrimStart('/'), StringComparison.OrdinalIgnoreCase))
        && (lines.Count != 2 || (finding.Line >= lines[0] && finding.Line <= lines[1]));

    /// <summary>
    /// GitHub #207: the places an expectation accepts: its <paramref name="file"/> and <paramref name="lines"/> alone (as before), or with
    /// <paramref name="locations"/> each of those, plus the file and lines when either is set.
    /// </summary>
    private static IReadOnlyList<(string File, List<int> Lines)> Places(string file, List<int> lines, List<ReviewEvalLocation> locations)
    {
        if (locations.Count == 0)
            return [(file, lines)];
        var places = new List<(string File, List<int> Lines)>();
        if (file.Length > 0 || lines.Count > 0)
            places.Add((file, lines));
        places.AddRange(locations.Select(l => (l.File ?? "", l.Lines ?? [])));
        return places;
    }

    private static bool InAnyWindow(string file, List<int> lines, List<ReviewEvalLocation> locations, ReviewEvalFinding finding) =>
        Places(file, lines, locations).Any(p => InWindow(p.File, p.Lines, finding));

    /// <summary>GitHub #207: an expectation's places as its label writes them (<c>a.cs:1-5 or b.cs:9-12</c>); one place reads as before.</summary>
    internal static string Where(string file, List<int> lines, List<ReviewEvalLocation> locations) =>
        string.Join(" or ", Places(file, lines, locations).Select(p => new ReviewEvalLocation { File = p.File, Lines = p.Lines }.ToString()));

    private static string Short(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= 120 ? line : line[..119] + "…";
    }

    private static bool Matches(ReviewEvalFindingExpectation expected, ReviewEvalFinding finding)
    {
        if (!InAnyWindow(expected.File, expected.Lines, expected.Locations, finding))
            return false;
        if (expected.MinSeverity is { } raw && Enum.TryParse<ReviewSeverity>(raw, ignoreCase: true, out var least) && finding.Severity < least)
            return false;
        var text = finding.Title + "\n" + finding.Body;
        if (!expected.Phrases.All(p => text.Contains(p, StringComparison.OrdinalIgnoreCase)))
            return false;
        // GitHub #207: at least minPhrases (default one) of the any-of phrases, and the pattern.
        if (expected.AnyPhrases.Count > 0
            && expected.AnyPhrases.Count(p => text.Contains(p, StringComparison.OrdinalIgnoreCase)) < Math.Max(1, expected.MinPhrases ?? 1))
            return false;
        return expected.Pattern is not { Length: > 0 } pattern || (TryRegex(pattern) is { } regex && SafeMatch(regex, text));
    }

    private static string Near(ReviewEvalFindingExpectation expected, IReadOnlyList<ReviewEvalFinding> findings, string basis)
    {
        var files = Places(expected.File, expected.Lines, expected.Locations).Select(p => p.File).Distinct(StringComparer.Ordinal).ToList();
        var sameFile = findings.Where(f => files.Any(file => file.Length == 0
            || f.File.Replace('\\', '/').EndsWith(file.Replace('\\', '/').TrimStart('/'), StringComparison.OrdinalIgnoreCase))).ToList();
        // GitHub #206: on the placement basis a finding that would not post says where publish placed it.
        string NotPosted(ReviewEvalFinding f) => ReviewEvalPostedBasis.IsPosted(f, basis) ? ""
            : basis == ReviewEvalPostedBasis.Placement ? $" (not posted: {f.Placement ?? "not placed"})" : " (not posted)";
        return sameFile.Count == 0
            ? "no finding in that file"
            : "in that file: " + string.Join("; ", sameFile.Take(3).Select(f => $"{f.Key} {f.Severity.ToString().ToLowerInvariant()} :{f.Line} {f.Title}{NotPosted(f)}"));
    }
}
