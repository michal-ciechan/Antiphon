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
}

/// <summary>A finding to look for: same file (a suffix match), within a line window, every phrase in its title or body.</summary>
public sealed class ReviewEvalFindingExpectation
{
    public string File { get; set; } = "";

    /// <summary>[first, last] line window; empty for any line.</summary>
    public List<int> Lines { get; set; } = [];

    public List<string> Phrases { get; set; } = [];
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

    public override string ToString() =>
        $"{File}{(Lines.Count == 2 ? $":{Lines[0]}-{Lines[1]}" : "")}{(Phrases.Count > 0 ? $" \"{string.Join("\" \"", Phrases)}\"" : "")}";
}

/// <summary>GitHub #192: a suggestion that must not be made: in the file (a suffix match), within a line window, its text or pattern.</summary>
public sealed class ReviewEvalSuggestionExpectation
{
    public string File { get; set; } = "";

    /// <summary>[first, last] line window; empty for any line.</summary>
    public List<int> Lines { get; set; } = [];

    /// <summary>Text the suggestion must not carry (case-insensitive).</summary>
    public string? Text { get; set; }

    /// <summary>A .NET regular expression the suggestion must not match (case-insensitive).</summary>
    public string? Pattern { get; set; }

    /// <summary>Where the expectation came from (a learn case's finding).</summary>
    public string? Source { get; set; }

    public override string ToString() =>
        $"{File}{(Lines.Count == 2 ? $":{Lines[0]}-{Lines[1]}" : "")} {(Text is { Length: > 0 } text ? $"\"{text}\"" : $"/{Pattern}/")}";
}

public sealed class ReviewEvalVerifyExpectation
{
    public string File { get; set; } = "";
    public string Title { get; set; } = "";
    public string Outcome { get; set; } = "";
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

public sealed record ReviewEvalCheck(string Expectation, bool Passed, string Detail)
{
    /// <summary>GitHub #165: the finding the check matched (a must-find's hit, a must-not-post's posted finding), for a drill-down to it.</summary>
    public string? FindingKey { get; init; }
}

public sealed record ReviewEvalCaseScore(
    string Case,
    Guid? RunId,
    string State,
    IReadOnlyList<ReviewEvalCheck> Checks,
    double? Recall,
    int Noise,
    decimal CostUsd)
{
    public bool Passed => State == "scored" && Checks.All(c => c.Passed);
    public string? PackMode { get; init; }

    /// <summary>GitHub #118: what the run's model-cache hits saved; <see cref="CostUsd"/> is what it spent.</summary>
    public decimal SavedUsd { get; init; }

    /// <summary>
    /// GitHub #153: the run's reviewer groups as its fan-out recorded them (routed-from categories, route, resolved and used model,
    /// cost, chain fallback); null when the run recorded none (older runs, or no reviewers yet).
    /// </summary>
    public IReadOnlyList<Execution.ReviewGroupRecord>? Groups { get; init; }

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
    /// GitHub #206: what the cases were scored against: <c>snapshot</c> (each case as the eval started; a case the eval kept no snapshot
    /// of reads its current file) or <c>current</c> (the suite's files now); null for a score built outside an eval.
    /// </summary>
    public string? Expectations { get; init; }

    /// <summary>GitHub #206: cases whose file changed (or was removed) since the eval ran.</summary>
    public int CasesChanged { get; init; }
}

/// <summary>GitHub #94: loads suites and scores a run against its case. Pure apart from reading the suite folder.</summary>
public static partial class ReviewEvals
{
    public const string TriggerPrefix = "eval:";

    /// <summary>The iteration trigger holds 64 characters: <c>eval:</c>, a 12-character eval id, <c>:</c>, then suite/case.</summary>
    public const int MaxSuiteCaseLength = 64 - 5 - 12 - 1;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex Slug();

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
        foreach (var file in Directory.GetFiles(folder).Where(f => f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
                     .Order(StringComparer.Ordinal))
        {
            var text = File.ReadAllText(file);
            var parsed = Parse(text);
            parsed.Name = Path.GetFileNameWithoutExtension(file);
            // GitHub #206: the text an eval start snapshots, and its hash for "case changed since this eval ran".
            (parsed.SourceText, parsed.SourceHash) = (text, CaseHash(text));
            cases.Add(parsed);
        }

        foreach (var c in cases.Where(c => !Slug().IsMatch(c.Name) || suite.Length + 1 + c.Name.Length > MaxSuiteCaseLength))
            throw new ArgumentException($"Case '{suite}/{c.Name}' needs a short slug name (suite/case at most {MaxSuiteCaseLength} characters).");
        foreach (var c in cases)
            RefuseUnknownSeverity(suite, c);
        return cases;
    }

    /// <summary>
    /// CARD-2214: a <c>minSeverity</c> that names no severity (a typo such as <c>majr</c>, or a number) would be ignored and the
    /// expectation pass vacuously, so the case is refused; <see cref="ArgumentException.ParamName"/> is the field's path.
    /// </summary>
    private static void RefuseUnknownSeverity(string suite, ReviewEvalCase c)
    {
        foreach (var (list, name) in new[] { (c.Expect.MustFind, "mustFind"), (c.Expect.MustNotPost, "mustNotPost") })
        {
            for (var i = 0; i < list.Count; i++)
            {
                // GitHub #155: an unknown placement would never match, and mustNotPost scores no placement, so either is refused.
                if (list[i].Placement is { } placement && (name != "mustFind" || !ReviewPlacementNames.Expectable.Contains(placement, StringComparer.Ordinal)))
                    throw new ArgumentException(name != "mustFind"
                            ? $"Case '{suite}/{c.Name}': placement is a mustFind expectation; mustNotPost already means not posted."
                            : $"Case '{suite}/{c.Name}': placement '{placement}' is not one of {string.Join(", ", ReviewPlacementNames.Expectable)}.",
                        $"{c.Name}.expect.{name}[{i}].placement");
                if (list[i].MinSeverity is not { } raw || IsSeverity(raw))
                    continue;
                throw new ArgumentException(
                    $"Case '{suite}/{c.Name}': minSeverity '{raw}' is not one of {string.Join(", ", Enum.GetNames<ReviewSeverity>().Select(n => n.ToLowerInvariant()))}.",
                    $"{c.Name}.expect.{name}[{i}].minSeverity");
            }
        }

        // GitHub #192: a must-not-suggest with neither text nor pattern would pass vacuously, and a pattern that does not compile never matches.
        for (var i = 0; i < c.Expect.MustNotSuggest.Count; i++)
        {
            var expectation = c.Expect.MustNotSuggest[i];
            if (string.IsNullOrWhiteSpace(expectation.Text) && string.IsNullOrWhiteSpace(expectation.Pattern))
                throw new ArgumentException($"Case '{suite}/{c.Name}': a mustNotSuggest needs text or a pattern.", $"{c.Name}.expect.mustNotSuggest[{i}]");
            if (expectation.Pattern is { Length: > 0 } pattern && TryRegex(pattern) is null)
                throw new ArgumentException($"Case '{suite}/{c.Name}': pattern '{pattern}' is not a regular expression.",
                    $"{c.Name}.expect.mustNotSuggest[{i}].pattern");
        }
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
    /// to the suite later is not part of an eval that kept snapshots. With <paramref name="useCurrent"/> (or an eval that kept no snapshot
    /// at all) every case of the current suite is scored, as before GitHub #206. <see cref="ReviewEvalScoredCase.Changed"/> compares the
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
            return current.Select(c => new ReviewEvalScoredCase(c, ReviewEvalCaseSources.Current, c.SourceHash, Changed(c.Name))).ToList();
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
    public static ReviewEvalCaseScore Labelled(ReviewEvalCaseScore score, ReviewEvalScoredCase scored) =>
        score with { Expectations = scored.Source, CaseHash = scored.Hash, CaseChanged = scored.Changed };

    private static readonly ISerializer YamlOut = new SerializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitEmptyCollections | DefaultValuesHandling.OmitNull)
        .Build();

    public static string Write(ReviewEvalCase c, string? header = null) =>
        (header ?? "# Imported from a review run (GitHub #94). Review the expectations before relying on them.\n") + YamlOut.Serialize(new
        {
            c.Host, c.Repo, c.PrNumber, c.BaseSha, c.HeadSha, c.WorkflowRevisionId, c.CliProfile, c.Expect,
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
        var c = new ReviewEvalCase { Host = host, Repo = repo, PrNumber = prNumber, BaseSha = prNumber is null ? baseSha : null,
            HeadSha = prNumber is null ? headSha : null };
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
        var found = 0;
        var (placementExpected, placementCorrect, placementByFacts) = (0, 0, 0);
        foreach (var expected in @case.Expect.MustFind)
        {
            var hit = FindExpected(expected, run, basis);
            if (hit is not null)
            {
                matched.Add(hit.Key);
                found++;
            }

            checks.Add(new($"must find {expected}", hit is not null,
                hit is null ? Near(expected, run.Findings, basis) : $"{hit.Key} {hit.Severity.ToString().ToLowerInvariant()} at {hit.File}:{hit.Line}") { FindingKey = hit?.Key });
            // GitHub #192: the direction the finding's suggestion should take.
            if (expected.Direction is { Length: > 0 } direction)
            {
                var taken = hit is not null && Carries(SuggestionText(hit) + "\n" + hit.Title, direction, byWords: true);
                checks.Add(new($"direction of {expected}: {direction}", taken,
                    hit is null ? "not found" : taken ? $"{hit.Key} suggests it" : $"{hit.Key} suggests: {Short(SuggestionText(hit))}") { FindingKey = hit?.Key });
            }

            if (expected.Placement is not { } placement)
                continue;

            // GitHub #155: the placement decision, with the scores that made it.
            var placed = hit is not null && ReviewPlacementNames.Satisfies(hit.Placement, placement);
            placementExpected++;
            placementCorrect += placed ? 1 : 0;
            placementByFacts += hit?.PlacedBy == ReviewPlacementScore.Facts ? 1 : 0;
            checks.Add(new($"place {expected} {placement}", placed, hit is null ? "not found" : PlacementDetail(hit)) { FindingKey = hit?.Key });
        }

        foreach (var forbidden in @case.Expect.MustNotPost)
        {
            var hit = run.Findings.FirstOrDefault(f => IsPosted(f) && Matches(forbidden, f));
            checks.Add(new($"must not post {forbidden}", hit is null, hit is null ? "not posted" : PostedAt(hit)) { FindingKey = hit?.Key });
        }

        // GitHub #192: suggestions a person rejected must not be made again.
        foreach (var forbidden in @case.Expect.MustNotSuggest)
        {
            var wanted = forbidden.Text is { Length: > 0 } text ? text : $"/{forbidden.Pattern}/";
            var hit = run.Findings.FirstOrDefault(f => IsPosted(f) && InWindow(forbidden.File, forbidden.Lines, f) && Carries(SuggestionText(f), wanted, byWords: false));
            checks.Add(new($"must not suggest {forbidden}", hit is null, hit is null ? "not suggested" : $"{hit.Key} suggests it at {hit.File}:{hit.Line}")
                { FindingKey = hit?.Key });
        }

        foreach (var category in @case.Expect.Categories)
            checks.Add(new($"category {category}", run.Categories.Contains(category, StringComparer.OrdinalIgnoreCase),
                $"categories: {string.Join(", ", run.Categories)}"));
        foreach (var check in @case.Expect.SelectIncludes)
            checks.Add(new($"select includes {check}", run.Selected.Contains(check, StringComparer.OrdinalIgnoreCase), $"selected: {string.Join(", ", run.Selected)}"));
        foreach (var check in @case.Expect.SelectExcludes)
            checks.Add(new($"select excludes {check}", !run.Selected.Contains(check, StringComparer.OrdinalIgnoreCase), $"selected: {string.Join(", ", run.Selected)}"));

        foreach (var expected in @case.Expect.Verify)
        {
            var outcomes = run.VerifyDecisions.Where(d =>
                    !string.IsNullOrWhiteSpace(expected.File) && d.File.EndsWith(expected.File, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(expected.Title) && d.Title.Contains(expected.Title, StringComparison.OrdinalIgnoreCase))
                .Select(d => d.Outcome).Distinct(StringComparer.Ordinal).ToList();
            checks.Add(new($"verify {expected.File} \"{expected.Title}\" as {expected.Outcome}",
                outcomes.Count == 1 && outcomes[0] == expected.Outcome,
                outcomes.Count == 0 ? "no matching verifier decision" : string.Join(", ", outcomes)));
        }

        var posted = run.Findings.Where(IsPosted).ToList();
        if (@case.Expect.MaxPosted is { } maxPosted)
            checks.Add(new($"at most {maxPosted} posted", posted.Count <= maxPosted,
                basis == ReviewEvalPostedBasis.Placement ? $"{posted.Count} posted (by placement)" : $"{posted.Count} posted"));
        if (@case.Expect.MaxCostUsd is { } maxCost)
            checks.Add(new($"cost at most ${maxCost}", run.CostUsd <= maxCost, $"${run.CostUsd:0.####}"));

        var recall = @case.Expect.MustFind.Count == 0 ? (double?)null : (double)found / @case.Expect.MustFind.Count;
        var noise = posted.Count(f => !matched.Contains(f.Key));
        return new(@case.Name, run.RunId, "scored", checks, recall, noise, run.CostUsd)
        {
            SavedUsd = run.SavedUsd, PackMode = run.PackMode, Findings = run.Findings.Count,
            Placement = placementExpected == 0 ? null : new(placementExpected, placementCorrect, placementByFacts),
            Flips = run.ScoreFlips.Count == 0 ? null : run.ScoreFlips,
            PostedBasis = basis,
        };
    }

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
            CasesChanged = cases.Count(c => c.CaseChanged == true),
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

    private static string Short(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= 120 ? line : line[..119] + "…";
    }

    private static bool Matches(ReviewEvalFindingExpectation expected, ReviewEvalFinding finding)
    {
        if (!InWindow(expected.File, expected.Lines, finding))
            return false;
        if (expected.MinSeverity is { } raw && Enum.TryParse<ReviewSeverity>(raw, ignoreCase: true, out var least) && finding.Severity < least)
            return false;
        var text = finding.Title + "\n" + finding.Body;
        return expected.Phrases.All(p => text.Contains(p, StringComparison.OrdinalIgnoreCase));
    }

    private static string Near(ReviewEvalFindingExpectation expected, IReadOnlyList<ReviewEvalFinding> findings, string basis)
    {
        var sameFile = findings.Where(f => expected.File.Length == 0
            || f.File.Replace('\\', '/').EndsWith(expected.File.Replace('\\', '/').TrimStart('/'), StringComparison.OrdinalIgnoreCase)).ToList();
        // GitHub #206: on the placement basis a finding that would not post says where publish placed it.
        string NotPosted(ReviewEvalFinding f) => ReviewEvalPostedBasis.IsPosted(f, basis) ? ""
            : basis == ReviewEvalPostedBasis.Placement ? $" (not posted: {f.Placement ?? "not placed"})" : " (not posted)";
        return sameFile.Count == 0
            ? "no finding in that file"
            : "in that file: " + string.Join("; ", sameFile.Take(3).Select(f => $"{f.Key} {f.Severity.ToString().ToLowerInvariant()} :{f.Line} {f.Title}{NotPosted(f)}"));
    }
}
