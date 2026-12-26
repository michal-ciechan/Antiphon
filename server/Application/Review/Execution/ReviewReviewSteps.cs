using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>One reviewer's parsed answer: its findings, check rows and summary, or the handle of a reviewer still running.</summary>
public sealed record ReviewerOutput(
    IReadOnlyList<AbfFinding> Findings,
    IReadOnlyList<AbfCheckStatus> Checks,
    string? Summary,
    IReadOnlyList<string> Warnings,
    string? Handle = null,
    int Attempts = 1)
{
    /// <summary>GitHub #115: the reviewer's optional <c>outstanding</c> rows on earlier findings; null in outputs stored before it existed.</summary>
    public IReadOnlyList<AbfOutstanding>? Outstanding { get; init; }

    /// <summary>GitHub #143: the model this reviewer was given and why; null in outputs stored before it existed.</summary>
    public ReviewerModel? Model { get; init; }

    /// <summary>GitHub #295: the changed files a capped step (file conventions, regex checks) did not check; null when it checked them all.</summary>
    public ReviewNotChecked? NotChecked { get; init; }

    /// <summary>
    /// GitHub #153 with #104: a chain-routed reviewer's answer trace when its chain handed off (to a later entry or to the fallback
    /// tier), with why each earlier answer was not used; null otherwise. Stored as <c>decisionAnswers</c>, so the run view shows it.
    /// </summary>
    public IReadOnlyList<DecisionAnswerTrace>? DecisionAnswers { get; init; }

    /// <summary>
    /// GitHub #164: the per-call cap that stopped this reviewer and the call's totals at the stop; the findings are those its partial
    /// output held. Null for a reviewer that finished (and in outputs stored before GitHub #164).
    /// </summary>
    public ReviewCallCap? Cap { get; init; }

    /// <summary>
    /// GitHub #201: the reviewer call's agent turns and tool calls (by tool), summed over its attempts; null when the reviewer's
    /// transport does not count them (delegated, chain-routed, a cache hit) and in outputs stored before GitHub #201.
    /// </summary>
    public ReviewerActivity? Activity { get; init; }

    /// <summary>
    /// GitHub #162 follow-up: the reviewer call's first turn against the provider's prompt cache (read, written) and the part of the shared
    /// prefix it read (the latest attempt that reported it); null when its transport does not report it and in older outputs.
    /// </summary>
    public ReviewPrefixCacheUse? PrefixCache { get; init; }

    /// <summary>
    /// GitHub #173 follow-up: an <c>api</c> reviewer's tool loop or single shot and why (the context plan's coverage of the pack, the
    /// mode); null for other transports, cache hits and older outputs.
    /// </summary>
    public ReviewToolLoopChoice? ToolLoop { get; init; }

    /// <summary>
    /// GitHub #247: how many times this reviewer's call was started again because the server no longer knew its handle (a restart
    /// while it ran); null when it never was, and in older outputs.
    /// </summary>
    public int? LostRestarts { get; init; }

    /// <summary>
    /// GitHub #367: why this reviewer's call failed the first time (a CLI that exited with an error, a provider that refused it), when it
    /// was started again once, in a new session; null when it never failed, and in older outputs.
    /// </summary>
    public string? FailureRetry { get; init; }

    /// <summary>GitHub #270: the shared reviewer session this group ran in; null for a group on its own one-shot call, and in older outputs.</summary>
    public ReviewerSessionUse? Session { get; init; }

    /// <summary>
    /// GitHub #342: the chain's base session call (and any refresh turn) this group's call ran first; its cost is on the fan-out node, not
    /// this group's. Null when another fork ran it, and outside <c>fork</c> sessions.
    /// </summary>
    public ReviewForkBaseUse? ForkBase { get; init; }
}

/// <summary>GitHub #342: what a fork session's base calls cost: the prompt cache tokens they wrote and read, and their price.</summary>
public sealed record ReviewForkBaseUse(long CacheWriteTokens, long CacheReadTokens, decimal CostUsd, int Calls)
{
    public static ReviewForkBaseUse? Add(ReviewForkBaseUse? total, ReviewAgentUsage? usage) => usage is null ? total
        : new((total?.CacheWriteTokens ?? 0) + (usage.CacheWriteTokens ?? 0), (total?.CacheReadTokens ?? 0) + (usage.CacheReadTokens ?? 0),
            (total?.CostUsd ?? 0) + usage.CostUsd, (total?.Calls ?? 0) + 1);
}

/// <summary>
/// GitHub #342: one fork chain of the fan-out: its base session, what its base calls wrote to the prompt cache and cost, and each fork's
/// cache read, write and uncached input. <see cref="ReviewForkUse.RewrotePack"/> flags a fork that wrote more than it read (a cache miss
/// on the base, so it wrote the pack again).
/// </summary>
public sealed record ReviewForkChain(string BaseSession, long BaseCacheWriteTokens, decimal BaseCostUsd, IReadOnlyList<ReviewForkUse> Forks);

/// <inheritdoc cref="ReviewForkChain"/>
public sealed record ReviewForkUse(string Group, long? CacheReadTokens, long? CacheWriteTokens, long? UncachedInputTokens, bool RewrotePack);

/// <summary>
/// GitHub #270: a reviewer group's part in a shared CLI session (<c>Review:Reviewers:Session</c> <c>shared</c>): the session's
/// <see cref="Id"/>, whether this group <see cref="Resumed"/> it after group <see cref="After"/> (a follow-up prompt with only its own
/// checks) or started it with the whole pack, and why it started a new one when it was meant to resume (<see cref="Note"/>).
/// </summary>
public sealed record ReviewerSessionUse(string Id, bool Resumed, string? After = null)
{
    public string? Note { get; init; }

    /// <summary>
    /// CARD-2522 (GitHub #292): true when the run found Claude Code could not resume a session (no conversation found: it keeps no session
    /// store), so this group ran on its own one-shot call, as <c>per-group</c> does, instead of waiting for and resuming another; else null.
    /// </summary>
    public bool? StoreUnusable { get; init; }

    /// <summary>
    /// GitHub #342: true when this group ran as a fork of its chain's base session (<c>Session</c> <c>fork</c>; <see cref="Id"/> is the
    /// base's id): it saw the base and its own turns only, never another group's. Null otherwise.
    /// </summary>
    public bool? Forked { get; init; }

    public static ReviewerSessionUse Start(string? note = null) => new(Guid.NewGuid().ToString(), Resumed: false) { Note = note };

    /// <summary>GitHub #342: a group that forks the base session <paramref name="baseId"/> of its chain.</summary>
    public static ReviewerSessionUse Fork(string baseId) => new(baseId, Resumed: true) { Forked = true };

    /// <summary>CARD-2522: a chained group that runs on its own because the run's session store is not usable.</summary>
    public static ReviewerSessionUse OnItsOwn(string note) => Start(note) with { StoreUnusable = true };
}

/// <summary>
/// GitHub #201: what one reviewer call did: its agent turns (model responses), its tool calls and how many of each tool. Kept on the
/// reviewer's output, so the cost footer, the run page, the run API and the node events read the same numbers.
/// </summary>
public sealed record ReviewerActivity(int Turns, int ToolCalls, IReadOnlyDictionary<string, int>? Tools = null)
{
    /// <summary><paramref name="total"/> plus one attempt's counts; <paramref name="total"/> unchanged when the attempt counted none.</summary>
    public static ReviewerActivity? Add(ReviewerActivity? total, ReviewAgentUsage? usage)
    {
        if (usage is null || usage.Turns is null && usage.ToolCalls is null)
            return total;
        var tools = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var (name, count) in (total?.Tools ?? new Dictionary<string, int>()).Concat(usage.Tools ?? new Dictionary<string, int>()))
            tools[name] = tools.GetValueOrDefault(name) + count;
        return new ReviewerActivity((total?.Turns ?? 0) + (usage.Turns ?? 0), (total?.ToolCalls ?? 0) + (usage.ToolCalls ?? 0),
            tools.Count == 0 ? null : tools);
    }
}

/// <summary>
/// GitHub #153: what one reviewer group was and cost, recorded on the fan-out: its checks, the categories a route moved into
/// it, its route, the model the fan-out resolved and the one its usage recorded, its cost, and the chain fallback it took.
/// </summary>
public sealed record ReviewGroupRecord(string Key, int Checks, IReadOnlyList<string>? RoutedFrom, string Route, string? ResolvedModel,
    string? UsedModel, decimal CostUsd, string Status)
{
    /// <summary>GitHub #153: <c>tier deep</c> when the group's chain gave no usable answer and that tier's reviewer answered; else null.</summary>
    public string? ChainFallback { get; init; }

    /// <summary>GitHub #164: the cap that stopped the group's reviewer, with its totals (<see cref="ReviewCallCap.Describe"/>); else null.</summary>
    public string? Capped { get; init; }

    /// <summary>
    /// GitHub #173 follow-up: the reviewer's turns and tool calls (its output's <see cref="ReviewerOutput.Activity"/>) and an <c>api</c>
    /// reviewer's tool loop or single shot, so an eval's A/B reads them from the fan-out; null when not recorded.
    /// </summary>
    public ReviewerActivity? Activity { get; init; }

    /// <inheritdoc cref="ReviewerOutput.ToolLoop"/>
    public ReviewToolLoopChoice? ToolLoop { get; init; }

    /// <inheritdoc cref="ReviewerOutput.Session"/>
    public ReviewerSessionUse? Session { get; init; }

    /// <summary>GitHub #270: the provider prompt cache's tokens the group's reviewer read and wrote (its execution's); null when not reported.</summary>
    public long? PromptCacheRead { get; init; }

    /// <inheritdoc cref="PromptCacheRead"/>
    public long? PromptCacheWrite { get; init; }
}

/// <summary>GitHub #153: the fan-out's output: one record per reviewer group, in group order.</summary>
public sealed record FanOutOutput(IReadOnlyList<ReviewGroupRecord> Groups)
{
    /// <summary>CARD-2522 (GitHub #292): how many groups resumed a shared reviewer session; null when no group ran in one.</summary>
    public int? SessionResumed { get; init; }

    /// <summary>
    /// CARD-2522: how many groups meant to share a session ran without it (started a new one, or ran on their own); null when no group
    /// ran in a shared session. An A/B reads it to tell when <c>shared</c> did not actually share.
    /// </summary>
    public int? SessionFallbacks { get; init; }

    /// <summary>GitHub #342: each fork chain's base session, its cache write and cost, and each fork's cache use; null without fork sessions.</summary>
    public IReadOnlyList<ReviewForkChain>? ForkChains { get; init; }
}

/// <summary>
/// GitHub #143: a reviewer group's model as the fan-out resolved it. <see cref="Kind"/>, <see cref="Name"/> and
/// <see cref="Source"/> are the group's route (<c>tier cheap</c> from <c>check</c>, or the severity rule's tier from
/// <c>severity</c>); <see cref="Tier"/> the group tier; <see cref="Model"/> the CLI model or the delegation kind and level (null
/// for a chain, which records its model with its usage); <see cref="Fallback"/> <c>cheap -> standard</c> when the profile or
/// the delegation levels had no row for the tier and a more capable tier's row stood in.
/// </summary>
public sealed record ReviewerModel(string Kind, string Name, string Source, string Tier, string? Model, string? Fallback)
{
    /// <summary>GitHub #153: the categories a route moved into this group (<see cref="ReviewGroup.RoutedFrom"/>); null when none.</summary>
    public IReadOnlyList<string>? RoutedFrom { get; init; }

    /// <summary>
    /// GitHub #153: <c>tier deep</c> when the group's completion chain gave no usable answer and that tier's reviewer agent answered
    /// instead, with why in <see cref="ChainFallbackReason"/>; null otherwise.
    /// </summary>
    public string? ChainFallback { get; init; }

    public string? ChainFallbackReason { get; init; }

    /// <summary>
    /// The fan-out's resolution for <paramref name="group"/>: the chain, else the CLI profile and its model on the <c>cli</c>
    /// transport, else the delegation kind and level.
    /// </summary>
    /// <param name="runTransport">GitHub #173: the run's own reviewer transport (an eval variant's), ahead of the group, repo, tier and instance.</param>
    public static ReviewerModel For(ReviewGroup group, ReviewAgentSettings settings, string? runProfile, string repo, string? runTransport = null) =>
        Resolve(group, settings, runProfile, repo, runTransport) with { RoutedFrom = group.RoutedFrom };

    private static ReviewerModel Resolve(ReviewGroup group, ReviewAgentSettings settings, string? runProfile, string repo, string? runTransport)
    {
        var route = group.EffectiveRoute;
        if (group.Chain is not null)
            return new(route.Kind, route.Name, route.Source, group.Tier, null, null);
        var transport = settings.TransportFor(runTransport, group.SettingsGroupKey, repo, group.Tier).Transport;
        if (transport == ReviewAgentTransports.Api)
        {
            // GitHub #173: the api transport's endpoint dialect and the model the group's tier resolved to.
            var api = settings.Api.ModelFor(group.Tier, settings.TierLadder(group.Tier));
            return new(route.Kind, route.Name, route.Source, group.Tier, $"api {settings.Api.Dialect} {api.Value}", api.FallbackNote);
        }

        if (transport == ReviewAgentTransports.Cli)
        {
            var (name, _) = settings.CliProfileFor(runProfile, group.SettingsGroupKey, repo, group.Profile);
            var profile = ReviewCliProfiles.Find(name) ?? ReviewCliProfiles.Default;
            var model = settings.CliModelFor(profile, group.Tier);
            return new(route.Kind, route.Name, route.Source, group.Tier,
                model.Value.Length == 0 ? $"{profile.Name} default" : $"{profile.Name} {model.Value}", model.FallbackNote);
        }

        var level = settings.ResolveLevel(group.Tier);
        return new(route.Kind, route.Name, route.Source, group.Tier, $"{settings.KindFor(group.Profile)} {level.Value}", level.FallbackNote);
    }

    /// <summary>
    /// <c>tier cheap from check (claude-code haiku)</c>, with <c>; tier cheap -> standard</c> when it fell back; GitHub #153:
    /// <c>; routed from style+tests</c> and <c>; chain fell back to tier deep (reason)</c>.
    /// </summary>
    public string Describe() => $"{Kind} {Name} from {Source}" + (Model is null ? "" : $" ({Model})")
        + (Fallback is null ? "" : $"; tier {Fallback}")
        + (RoutedFrom is { Count: > 0 } moved ? $"; routed from {string.Join('+', moved)}" : "")
        + (ChainFallback is null ? "" : $"; chain fell back to {ChainFallback}" + (ChainFallbackReason is null ? "" : $" ({ChainFallbackReason})"));

    /// <summary>True when the summary should say which model ran: a chosen model, a tier that fell back, or a chain fallback.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsNotable => Source != ReviewModelRoute.SeveritySource || Fallback is not null || ChainFallback is not null
        || RoutedFrom is { Count: > 0 };
}

/// <summary>
/// A collated finding, before it is verified and published. <see cref="Cid"/> is its candidate id. <see cref="AlsoChecks"/>
/// names the checks the cross-check dedupe folded into it (GitHub #89), whose check-level flags publish keeps; null in outputs
/// stored before it existed.
/// </summary>
public sealed record FindingCandidate(
    string Cid,
    string Group,
    string Check,
    ReviewSeverity Severity,
    double Confidence,
    string File,
    int Line,
    int? LineEnd,
    bool InDiff,
    string Anchor,
    string Title,
    string Body,
    string? Suggestion,
    IReadOnlyList<string> Flags,
    string? Hunk,
    IReadOnlyList<string>? AlsoChecks = null)
{
    /// <summary>GitHub #375: the part of <see cref="Body"/> that says what goes wrong for people; it opens the body.</summary>
    public string? Harm { get; init; }
}

/// <summary>
/// A candidate that collate or the verifier dropped, and why (GitHub #79): what the reviewer said (severity,
/// confidence, title, line) and, for a disproved one, the verifier's probability that it holds. The later
/// members are null in outputs stored before they existed.
/// </summary>
public sealed record DroppedFinding(string Group, string Check, string File, string Anchor, string Reason,
    string? Severity = null, double? Confidence = null, string? Title = null, int? Line = null, double? VerifierProbability = null,
    ReviewVerification? Verification = null);

public sealed record ReviewVerification(double? Facts, double? Worth, string? FactsReason, string? WorthReason);

public sealed record VerifyDecision(string File, int Line, string Title, string Outcome);

/// <summary>GitHub #367: a reviewer group of the iteration that failed: its checks, left unverified, and why it failed.</summary>
public sealed record ReviewFailedReviewer(string Group, IReadOnlyList<string> Checks, string Reason);

public sealed record CollateOutput(IReadOnlyList<FindingCandidate> Candidates, IReadOnlyList<DroppedFinding> Dropped, IReadOnlyList<string> UnverifiedChecks)
{
    /// <summary>
    /// GitHub #367: the reviewer groups (not shadow ones) of this iteration that failed; their checks are in <see cref="UnverifiedChecks"/>
    /// and needs-human-approval sends the run to a person. Null when every group answered, and in outputs stored before it.
    /// </summary>
    public IReadOnlyList<ReviewFailedReviewer>? FailedReviewers { get; init; }

    /// <summary>
    /// GitHub #262: candidates dropped because another reviewer's open thread already raises the defect, for publish to list (and, with
    /// <c>ExternalTwin: reply</c>, reply on); null when there were none.
    /// </summary>
    public IReadOnlyList<ReviewExternalTwin>? ExternalTwins { get; init; }

    /// <summary>GitHub #115: what the reviewers' outstanding rows did to earlier findings; null when there were none.</summary>
    public IReadOnlyList<string>? Outstanding { get; init; }

    /// <summary>
    /// GitHub #325: the findings those rows closed, reopened or left open because the groups disagreed, for publish's fix check list;
    /// null when there were none and in outputs stored before it.
    /// </summary>
    public IReadOnlyList<ReviewerRowOutcome>? ReviewerRows { get; init; }

    /// <summary>
    /// GitHub #201: each reviewer group's file reads in this iteration, and those of files its pack did not hold, from the context
    /// ledger (GitHub #172); null when no transcript was retained (the ledger knows nothing) and in outputs stored before it.
    /// </summary>
    public IReadOnlyList<ReviewGroupReads>? ReviewerReads { get; init; }

    /// <summary>
    /// GitHub #172 follow-up: the iteration's context metrics (the plan's shared section over the groups, the packs' tokens, the
    /// reviewers' prompt-cache reads and writes and prefix hit, their reads and the reads the plan avoided), recorded on every run;
    /// null when the iteration had no reviewer group and in outputs stored before it.
    /// </summary>
    public ReviewContextMetrics? ContextMetrics { get; init; }

    /// <summary>
    /// GitHub #295: the iteration's changed files whole in a reviewer's pack, as hunk headers only, opened by a reviewer and seen by none,
    /// and the files the capped steps skipped; null when the packs carried no shared diff.
    /// </summary>
    public ReviewDiffCoverage? DiffCoverage { get; init; }

    /// <summary>
    /// GitHub #210: what the shadow reviewers found, kept apart from <see cref="Candidates"/>: never verified, stored as a finding,
    /// posted, or counted toward approval, blocking or a gate. Null when no shadow check was reviewed.
    /// </summary>
    public IReadOnlyList<ShadowFinding>? Shadow { get; init; }

    /// <summary>GitHub #210: each shadow check's row from its reviewer (pass, finding, n/a or unverified); null with none.</summary>
    public IReadOnlyList<ShadowCheckResult>? ShadowChecks { get; init; }

    /// <summary>GitHub #342: each fork chain's base cache write and cost and each fork's cache use; null without fork sessions.</summary>
    public IReadOnlyList<ReviewForkChain>? ForkChains { get; init; }

    /// <summary>GitHub #342: how many groups meant to fork a base session ran on their own instead (one-shot); null for none.</summary>
    public int? ForkFallbacks { get; init; }
}

/// <summary>
/// GitHub #210: one finding of a shadow check, as its reviewer reported it, with its line at the reviewed head when the anchor was
/// found (<see cref="Note"/> says why not). Never posted or counted.
/// </summary>
public sealed record ShadowFinding(string Group, string Check, string Severity, double Confidence, string File, int? Line, bool InDiff,
    string Anchor, string Title, string Body, string? Suggestion, string? Note = null);

/// <summary>GitHub #210: a shadow check's status row from its reviewer (<c>pass</c>, <c>finding</c>, <c>n/a</c>, <c>unverified</c>).</summary>
public sealed record ShadowCheckResult(string Group, string Check, string Status, string? Detail);

public sealed record VerifyOutput(IReadOnlyList<string> Kept, IReadOnlyList<DroppedFinding> Dropped, bool Verified)
{
    public IReadOnlyDictionary<string, ReviewVerification>? Assessments { get; init; }
    public IReadOnlyList<VerifyDecision>? Decisions { get; init; }
    public IReadOnlyList<ReviewFindingContext>? ContextSelections { get; init; }

    /// <summary>
    /// GitHub #168: for each finding that got no ranked context because every configured context scorer was abandoned, why
    /// (it fell back to the diff); null when there was none.
    /// </summary>
    public IReadOnlyDictionary<string, string>? ContextFallbacks { get; init; }

    /// <summary>
    /// GitHub #224: collate's candidates after a verifier duplicate was folded in. Null when the verifier folded nothing
    /// (publish keeps reading the collate output).
    /// </summary>
    public IReadOnlyList<FindingCandidate>? Candidates { get; init; }
}

public sealed record PublishOutput(IReadOnlyList<string> Inline, IReadOnlyList<string> SummaryOnly, IReadOnlyList<string> BelowBar, string? ReviewId,
    string? ReviewUrl)
{
    public IReadOnlyDictionary<string, ReviewVerification>? VerificationByFinding { get; init; }

    /// <summary>The extra checks of each finding created by this publication. Older outputs have no such evidence.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? AlsoChecksByFinding { get; init; }

    /// <summary>Deck eligibility for each published finding, including unverified pass-throughs. Absent in older outputs.</summary>
    public IReadOnlyDictionary<string, bool>? VerifiedByFinding { get; init; }

    // Automatic decks run before commit. Supply the same rows a later read will load, without flushing the walk.
    [System.Text.Json.Serialization.JsonIgnore]
    internal IReadOnlyList<ReviewFinding>? TrackedFindings { get; init; }

    /// <summary>GitHub #93: findings posted as threads on a proxy diff line: key, real location, host line and the rule that chose it.</summary>
    public IReadOnlyList<string> Proxied { get; init; } = [];

    /// <summary>GitHub #93: the lines those threads sit on, so a later round does not host another thread there; empty in older outputs.</summary>
    public IReadOnlyList<ReviewProxyHost> ProxyHosts { get; init; } = [];

    /// <summary>GitHub #262: the other reviewers' threads (first comment ids) this publish replied on with Antiphon's evidence.</summary>
    public IReadOnlyList<string> ExternalReplies { get; init; } = [];

    /// <summary>
    /// GitHub #296: the summary-only findings (keys) on a changed file the diff had no text for, whose reason says the code host gave no
    /// diff for the file rather than that the line is outside the diff; empty in older outputs.
    /// </summary>
    public IReadOnlyList<string> NoDiff { get; init; } = [];
}

/// <summary>The review section (design 4.7 to 4.9): the reviewer fan-out, collate, verify and publish.</summary>
public static class ReviewReviewSteps
{
    /// <summary>A reviewer answer that does not parse is asked for once more, then the reviewer fails (design 4.7).</summary>
    public const int MaxReviewerAttempts = 2;

    /// <summary>
    /// GitHub #247: a reviewer call the server lost (a restart while it ran) is started again this many times before the reviewer
    /// fails. The call is idempotent: the same pack and the same model-cache key.
    /// </summary>
    public const int MaxLostRestarts = 1;

    internal static string CollatedFanOutId(WorkflowNode node) => node.StringParam("from") ?? "review";

    /// <summary>
    /// The fan-out (design 3.1): one child execution of the reviewer node per group (<c>itemKey</c>),
    /// each run through <see cref="IReviewAgentRunner"/> with its pack, its answer parsed as
    /// <c>review-findings/1</c> against its assigned checks. With policy <c>all</c>, one failed child
    /// fails the node; a child still running elsewhere leaves the run queued for the next pass.
    /// </summary>
    public static async Task<NodeResult> FanOutAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var childNodeId = node.StringParam("node") ?? "reviewer";
        var childKind = walk.Workflow.Node(childNodeId)?.Kind ?? ReviewNodeKind.Agent;
        var groups = ReviewWalk.Output<GroupOutput>(walk.LatestOf(ReviewWorkflowSteps.GroupChecks))?.Groups ?? [];
        if (groups.Count == 0)
            return NodeResult.Ok(null, "No reviewer groups: nothing to review");

        var packsOutput = ReviewWalk.Output<PacksOutput>(walk.LatestOf(ReviewWorkflowSteps.BuildPacks));
        var packRefs = packsOutput?.Packs ?? [];
        // GitHub #176: the layers' anchored patches of the reviewer brief, checked at the packs step; every group gets the same brief.
        var briefPatches = packsOutput?.BriefPatches;
        var packs = await walk.Store.ContextPacksAsync(walk.Key, ct);
        // GitHub #118: the reviewer session behind the model-call cache (a pass-through when the cache is off).
        var agentSettings = walk.Services.GetService<IOptions<ReviewAgentSettings>>()?.Value ?? new ReviewAgentSettings();
        // GitHub #143: a group whose checks chose a completion chain is answered by that chain (which has its own cache).
        var runner = new ChainReviewAgentRunner(
            Cache.ReviewModelCache.Wrap(walk.Services.GetRequiredService<IReviewAgentRunner>(), walk.Services.GetService<Cache.ReviewModelCache>()),
            walk.Services.GetService<CompletionChain>(), agentSettings,
            walk.Services.GetService<IOptions<ReviewReviewerSettings>>()?.Value.Limits, walk.Services.GetService<TimeProvider>());
        var logger = walk.Services.GetRequiredService<ILogger<ReviewWalkLog>>();
        var subject = walk.Run.Subject;
        var localPath = subject.Host == ReviewHost.Local ? walk.Binding.Target.LocalPath : null;
        // GitHub #173: an eval variant's reviewer transport (cli or api) for this run's groups.
        var runTransport = walk.Overrides?.ReviewerTransport;
        // GitHub #173 follow-up: the context plan's coverage of the packs and the run's own tool-loop mode, for the api reviewers.
        var coverage = packsOutput?.Coverage;
        // GitHub #232: the offered first-party package sources, checked out read-only into the reviewers' working folder.
        var packageCheckouts = ReviewPackageSources.Checkouts(packsOutput?.PackageSources);
        var runToolLoop = walk.Overrides?.ReviewerToolLoop;
        // GitHub #270: with a shared reviewer session (the run's mode, else the instance's), the groups on one claude-code profile and model
        // run one after the other in one resumed CLI session; the plan visits the groups on their own first, then each chain in order.
        var reviewerSettings = walk.Services.GetService<IOptions<ReviewReviewerSettings>>()?.Value;
        var sessionPlan = ReviewReviewerSessions.For(groups, walk.Overrides?.ReviewerSession ?? reviewerSettings?.Session,
            reviewerSettings?.FreshSessionForOwn ?? false,
            g => ReviewReviewerSessions.ChainKey(g, agentSettings, walk.Run.CliProfile, subject.Repo, runTransport));
        // CARD-2522 (GitHub #292): once a resume found no conversation, the CLI keeps no session store: no group of this run chains any more.
        var storeUnusable = groups.Any(g => SessionOf(walk.Latest(childNodeId, g.Key))?.StoreUnusable == true);
        foreach (var group in sessionPlan.Order)
        {
            var child = walk.Latest(childNodeId, group.Key) ?? walk.NewExecution(childNodeId, childKind, group.Key);
            if (child.Status is ReviewNodeStatus.Succeeded or ReviewNodeStatus.Failed)
                continue;
            if (!packs.TryGetValue(group.Key, out var pack))
            {
                Complete(walk, child, ReviewNodeStatus.Failed, $"No context pack for group {group.Key}", null);
                continue;
            }

            // GitHub #270: a chained group waits for the group before it, then resumes that group's session; the first starts one. A group
            // already started keeps its session across passes.
            var sessionUse = ReviewWalk.Output<ReviewerOutput>(child)?.Session;
            if (sessionUse is null && sessionPlan.Links.TryGetValue(group.Key, out var link))
            {
                if (storeUnusable)
                {
                    // CARD-2522: it neither waits nor resumes; it runs now, on its own, as per-group does.
                    sessionUse = ReviewerSessionUse.OnItsOwn(StoreUnusableNote);
                }
                else if (link.Fork)
                {
                    // GitHub #342: no waiting on another group: it forks the chain's base session, which its runner starts once.
                    sessionUse = ReviewerSessionUse.Fork(ReviewReviewerSessions.BaseId(walk.Run.Id, walk.Iteration.Iteration, link.Chain));
                }
                else if (link.After is { } after)
                {
                    var before = walk.Latest(childNodeId, after);
                    if (before?.Status is not (ReviewNodeStatus.Succeeded or ReviewNodeStatus.Failed))
                    {
                        var waiting = $"waiting for reviewer {after} (shared reviewer session)";
                        if (child.Status == ReviewNodeStatus.Waiting && child.Summary == waiting)
                            continue;
                        child.Status = ReviewNodeStatus.Waiting;
                        child.Summary = waiting;
                        if (!await walk.SaveReviewerIfCurrentAsync(ct))
                            return NodeResult.Poll("The reviewer iteration ended.");
                        continue;
                    }

                    sessionUse = ResumeAfter(after, before);
                }
                else
                {
                    sessionUse = ReviewerSessionUse.Start();
                }
            }

            child.Status = ReviewNodeStatus.Running;
            child.StartedAt ??= walk.Now();
            if (!await walk.SaveReviewerIfCurrentAsync(ct))
                return NodeResult.Poll("The reviewer iteration ended.");
            var previous = ReviewWalk.Output<ReviewerOutput>(child);
            var attempt = previous?.Attempts ?? 1;
            var unchanged = false;
            ReviewModelCacheLookup? cacheLookup = null;
            // GitHub #143: the model this group runs on and why, kept on every output the child stores. GitHub #153: a chain
            // fallback taken on an earlier pass, and its answer trace, stay on the outputs of later passes.
            var model = ReviewerModel.For(group, agentSettings, walk.Run.CliProfile, subject.Repo, runTransport) with
            {
                ChainFallback = previous?.Model?.ChainFallback,
                ChainFallbackReason = previous?.Model?.ChainFallbackReason,
            };
            var answers = previous?.DecisionAnswers;
            // GitHub #201: the reviewer's turns and tool calls, summed over its attempts and kept on every output it stores.
            var activity = previous?.Activity;
            // GitHub #162 follow-up: the first turn against the prompt cache and the prefix hit, from the latest attempt that reported it.
            var prefixCache = previous?.PrefixCache;
            var toolLoop = previous?.ToolLoop;
            var lostRestarts = previous?.LostRestarts ?? 0;
            var failureRetry = previous?.FailureRetry;
            var forkBase = previous?.ForkBase;
            try
            {
                while (true)
                {
                    ChainReviewOutcome outcome;
                    try
                    {
                        var request = new ReviewAgentRequest(walk.Run.Id, walk.Iteration.Iteration, walk.Run.Round, group.Key,
                            pack.Content, pack.Hash, group.CheckIds, subject.Repo, subject.PrNumber, walk.Iteration.HeadSha ?? walk.HeadSha, attempt,
                            previous?.Handle, group.Tier, subject.Host, localPath, child.Id, walk.Run.CliProfile, child.StartedAt,
                            ReviewArtifactLocation.For(walk.Run, child),
                            packRefs.FirstOrDefault(reference => reference.Group == group.Key && reference.Hash == pack.Hash)?.Spans,
                            group.Chain, group.Profile, group.ChainFallback, runTransport, briefPatches, coverage, runToolLoop)
                            {
                                OriginalGroupKey = group.OriginalGroupKey,
                                CheckHashes = group.CheckHashes,
                                SlotKind = ReviewReviewerSlotKinds.Of(walk.Run),
                                PackageCheckouts = packageCheckouts.Count == 0 ? null : packageCheckouts,
                                // CARD-2522: a group on its own after an unusable session store sends no session (no persistence).
                                Session = sessionUse is null || sessionUse.StoreUnusable == true
                                    ? null
                                    : new ReviewAgentSession(sessionUse.Id, sessionUse.Resumed) { Fork = sessionUse.Forked == true },
                            };
                        // CARD-2316 (D-10): a first launch's handle is reserved and committed on the item before the call starts, so a lost
                        // acknowledgement still leaves a handle Refresh can stop. A reservation with no launch behind it (a crash in between)
                        // polls as lost and starts again once (GitHub #247).
                        if (previous?.Handle is null && runner.ReserveHandle(request) is { } reserved)
                        {
                            child.Summary = $"reviewer starting ({reserved})";
                            child.OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [], null, [], reserved, attempt)
                            {
                                Model = model,
                                DecisionAnswers = answers,
                                Activity = activity,
                                PrefixCache = prefixCache,
                                ToolLoop = toolLoop,
                                LostRestarts = lostRestarts == 0 ? null : lostRestarts,
                                FailureRetry = failureRetry,
                                Session = sessionUse,
                                ForkBase = forkBase,
                            });
                            if (!await walk.SaveReviewerIfCurrentAsync(ct))
                                return NodeResult.Poll("The reviewer iteration ended.");
                            request = request with { ReservedHandle = reserved };
                        }

                        outcome = await runner.RunTracedAsync(request, resumeFallback: model.ChainFallback is not null, ct);
                    }
                    catch (ReviewAgentRunnerException ex) when (ex.Lost && previous?.Handle is not null && lostRestarts < MaxLostRestarts)
                    {
                        // GitHub #247: a restart dropped the running call. It did not fail, so it is started again under a new handle.
                        lostRestarts++;
                        logger.LogWarning("Review run {RunId} reviewer {Group}: call {Handle} was lost (most likely a server restart); starting it again",
                            walk.Run.Id, group.Key, previous?.Handle);
                        previous = null;
                        // GitHub #342: a fork forks its chain's base again; any other session use starts a new session.
                        if (sessionUse is { StoreUnusable: not true, Forked: not true })
                            sessionUse = ReviewerSessionUse.Start("the call was lost, so it started again in a new session");
                        continue;
                    }
                    catch (ReviewAgentRunnerException ex) when (!ex.Lost && sessionUse is { Resumed: true })
                    {
                        previous = null;
                        if (ReviewReviewerSessions.IsNoConversation(ex.Message))
                        {
                            // CARD-2522 (GitHub #292): the CLI found no conversation, so it keeps no session store: this group runs on its
                            // own with the whole pack, and so does every group of the run not yet started. One warning per run.
                            if (!storeUnusable)
                                logger.LogWarning("Review run {RunId}: reviewer {Group} could not resume session {Session} ({Reason}); Claude Code keeps no "
                                    + "session store (set CLAUDE_CONFIG_DIR or Review:Reviewers:SessionConfigDirectory to a writable folder), so the "
                                    + "run's remaining reviewer groups run on their own", walk.Run.Id, group.Key, sessionUse.Id, ex.Message);
                            storeUnusable = true;
                            sessionUse = ReviewerSessionUse.OnItsOwn(sessionUse.Forked == true
                                ? $"{ReviewReviewerSessions.ForkNotePrefix} found no conversation, so this group ran on its own"
                                : $"resuming reviewer {sessionUse.After}'s session found no conversation, so this group ran on its own");
                            continue;
                        }

                        // GitHub #342: a fork that cannot resume its base runs one-shot with the whole pack, counted as a fallback.
                        if (sessionUse.Forked == true)
                        {
                            logger.LogWarning("Review run {RunId} reviewer {Group}: forking base session {Session} failed ({Reason}); running on its own",
                                walk.Run.Id, group.Key, sessionUse.Id, ex.Message);
                            // A session of its own (not StoreUnusable, which would stop every other group of the run sharing).
                            sessionUse = ReviewerSessionUse.Start($"{ReviewReviewerSessions.ForkNotePrefix} failed, so this group ran on its own");
                            continue;
                        }

                        // GitHub #270: a session that cannot be resumed (gone, or the CLI refused it) is not a failed review: this group
                        // starts a new session with the whole pack, once.
                        logger.LogWarning("Review run {RunId} reviewer {Group}: resuming session {Session} failed ({Reason}); starting a new one",
                            walk.Run.Id, group.Key, sessionUse.Id, ex.Message);
                        sessionUse = ReviewerSessionUse.Start($"resuming reviewer {sessionUse.After}'s session failed, so this group started a new one");
                        continue;
                    }
                    catch (ReviewAgentRunnerException ex) when (!ex.Lost && failureRetry is null)
                    {
                        // GitHub #367: a reviewer that failed (a CLI that exited with an error, a provider that refused the call, a delegated
                        // task that failed) is started again once, in a new session, so one flaky call does not cost the review; only this
                        // group is paid for again. The retry is the group's next attempt, as a parse retry is: a delegated reviewer is a new
                        // task (its identity names the attempt, so the same number would find the failed task again) and its artifacts are
                        // kept apart.
                        failureRetry = ex.Message;
                        logger.LogWarning("Review run {RunId} reviewer {Group} failed ({Reason}); starting it again once",
                            walk.Run.Id, group.Key, ex.Message);
                        previous = null;
                        attempt++;
                        if (sessionUse is { StoreUnusable: not true, Forked: not true })
                            sessionUse = ReviewerSessionUse.Start("the reviewer failed, so it started again in a new session");
                        continue;
                    }

                    var result = outcome.Result;
                    if (outcome.Trace is { } trace)
                    {
                        if (trace.FallbackTier is { } fallbackTier)
                        {
                            model = model with { ChainFallback = $"tier {fallbackTier}", ChainFallbackReason = trace.FallbackReason };
                            logger.LogInformation("Review run {RunId} reviewer {Group}: {Reason}; tier {Tier} reviews instead",
                                walk.Run.Id, group.Key, trace.FallbackReason, fallbackTier);
                        }
                        if (trace.Answers.Count > 0)
                            answers = trace.Answers;
                    }
                    Usage(walk, child, result.Usage, execution);
                    forkBase = ReviewForkBaseUse.Add(forkBase, result.Usage?.ForkBase);
                    activity = ReviewerActivity.Add(activity, result.Usage);
                    prefixCache = result.Usage?.PrefixCache ?? prefixCache;
                    toolLoop = result.ToolLoop ?? toolLoop;
                    CacheOutcome(child, result.Cache);
                    cacheLookup = result.CacheLookup ?? cacheLookup;
                    if (result.Status == ReviewAgentStatus.Retry)
                    {
                        const string retrySummary = "reviewer creation waiting for workspace admission";
                        unchanged = child.Summary == retrySummary;
                        child.Status = ReviewNodeStatus.Waiting;
                        child.Summary = retrySummary;
                        child.OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [], null, [], null, attempt)
                        {
                            Model = model, DecisionAnswers = answers, Activity = activity, PrefixCache = prefixCache, ToolLoop = toolLoop,
                            LostRestarts = lostRestarts == 0 ? null : lostRestarts,
                            FailureRetry = failureRetry,
                            Session = sessionUse,
                            ForkBase = forkBase,
                        });
                        break;
                    }
                    if (result.Status == ReviewAgentStatus.Pending)
                    {
                        // A reviewer still running under the same handle changes nothing on the code host.
                        unchanged = previous?.Handle is { } polled && polled == result.Handle;
                        child.Status = ReviewNodeStatus.Waiting;
                        child.Summary = $"reviewer running ({result.Handle})";
                        child.OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [], null, [], result.Handle, attempt)
                        {
                            Model = model,
                            DecisionAnswers = answers,
                            Activity = activity,
                            PrefixCache = prefixCache,
                            ToolLoop = toolLoop,
                            LostRestarts = lostRestarts == 0 ? null : lostRestarts,
                            FailureRetry = failureRetry,
                            Session = sessionUse,
                            ForkBase = forkBase,
                        });
                        break;
                    }

                    var parsed = AbfParser.ParseReviewFindings(result.Text, AbfMode.Tolerant, group.CheckIds);
                    // GitHub #164: a reviewer stopped at a per-call cap is never asked again: the findings its partial output
                    // holds are kept, the node is capped with the reason, and the fan-out warns. A partial answer is never cached.
                    if (result.Cap is { } cap)
                    {
                        Cache.ReviewModelCacheScope.Discard(result.Text);
                        var partial = parsed.Value;
                        var kept = partial?.Findings ?? [];
                        var note = $"Reviewer {group.Key} was capped: {cap.Describe()}; kept {kept.Count} findings from its partial output";
                        child.Outcome = ReviewNodeExecution.CappedOutcome;
                        child.Warnings = [note];
                        logger.LogWarning("Review run {RunId}: {Note}", walk.Run.Id, note);
                        Complete(walk, child, ReviewNodeStatus.Succeeded,
                            $"capped ({cap.Reason}): {kept.Count} findings kept from the partial output"
                            + (model.IsNotable ? $"; model: {model.Describe()}" : ""),
                            new ReviewerOutput(kept, partial?.Checks ?? [], partial?.Summary, [], null, attempt)
                            {
                                Outstanding = partial?.Outstanding is { Count: > 0 } outstanding ? outstanding : null,
                                Model = model,
                                DecisionAnswers = answers,
                                Cap = cap,
                                Activity = activity,
                                PrefixCache = prefixCache,
                                ToolLoop = toolLoop,
                                LostRestarts = lostRestarts == 0 ? null : lostRestarts,
                                FailureRetry = failureRetry,
                                Session = sessionUse,
                                ForkBase = forkBase,
                            });
                        break;
                    }

                    if (parsed.HasErrors || parsed.Value is null)
                    {
                        // GitHub #118: an answer that does not parse is never cached (and a cached one is dropped).
                        Cache.ReviewModelCacheScope.Discard(result.Text);
                        var errors = string.Join(", ", parsed.Document.Diagnostics.Where(d => d.Severity == AbfSeverity.Error)
                            .Select(d => d.Name is null ? d.Code : $"{d.Code} ({d.Name})").Distinct().Take(8));
                        if (attempt < MaxReviewerAttempts)
                        {
                            logger.LogInformation("Review run {RunId} reviewer {Group}: answer did not parse ({Errors}); asking again",
                                walk.Run.Id, group.Key, errors);
                            attempt++;
                            previous = null;
                            // GitHub #270: the session holds the answer that did not parse; ask again in a new one with the whole pack.
                            if (sessionUse is { StoreUnusable: not true })
                                sessionUse = ReviewerSessionUse.Start("asked again in a new session after an answer that did not parse");
                            continue;
                        }

                        Complete(walk, child, ReviewNodeStatus.Failed,
                            $"The reviewer's answer is not a valid review-findings/1 document after {attempt} attempts: {errors}", null);
                        break;
                    }

                    var doc = parsed.Value;
                    var warnings = parsed.Document.Diagnostics.Where(d => d.Severity == AbfSeverity.Warning)
                        .Select(d => d.Name is null ? d.Code : $"{d.Code} ({d.Name})").Distinct().ToList();
                    var counts = doc.Checks.GroupBy(c => c.Status).Select(g => $"{g.Count()} {g.Key}");
                    // GitHub #367: tolerant parsing keeps the readable findings: a missing body takes the title, an unreadable one is dropped.
                    var droppedFindings = parsed.Document.Diagnostics.Count(d => d.Code == AbfCodes.DroppedFinding);
                    var repairedBodies = parsed.Document.Diagnostics.Count(d => d is { Code: AbfCodes.ValueRepaired, Name: "body" });
                    Complete(walk, child, ReviewNodeStatus.Succeeded,
                        $"{doc.Findings.Count} findings; checks: {string.Join(", ", counts)}"
                        + (repairedBodies > 0 ? $"; {repairedBodies} findings had no body, so their title is the body" : "")
                        + (droppedFindings > 0 ? $"; {droppedFindings} unreadable findings dropped (their checks unverified)" : "")
                        + (model.IsNotable ? $"; model: {model.Describe()}" : "")
                        + (failureRetry is null ? "" : $"; started again once after it failed: {failureRetry}"),
                        new ReviewerOutput(doc.Findings, doc.Checks, doc.Summary, warnings, null, attempt)
                        {
                            Outstanding = doc.Outstanding.Count > 0 ? doc.Outstanding : null,
                            Model = model,
                            DecisionAnswers = answers,
                            Activity = activity,
                            PrefixCache = prefixCache,
                            ToolLoop = toolLoop,
                            LostRestarts = lostRestarts == 0 ? null : lostRestarts,
                            FailureRetry = failureRetry,
                            Session = sessionUse,
                            ForkBase = forkBase,
                        });
                    break;
                }
            }
            catch (ReviewAgentRunnerException ex)
            {
                Complete(walk, child, ReviewNodeStatus.Failed,
                    failureRetry is null || failureRetry == ex.Message ? ex.Message : $"{ex.Message} (started again once after: {failureRetry})", null);
            }

            // GitHub #136: the reviewer's cache lookup (its key manifest) and the reason for a miss or hit ride beside its output.
            if (cacheLookup is not null && child.Status is ReviewNodeStatus.Succeeded or ReviewNodeStatus.Failed)
                await Cache.ReviewModelCacheExplainer.AttachAsync(walk.Store.CacheReads, subject, child, [cacheLookup], walk.Now(), logger, ct);

            if (!await walk.SaveReviewerIfCurrentAsync(ct))
                return NodeResult.Poll("The reviewer iteration ended.");
            if (unchanged)
                continue;
            var done = groups.Count(g => walk.Latest(childNodeId, g.Key)?.Status == ReviewNodeStatus.Succeeded);
            await walk.SetStatusAsync(ReviewWalk.ReviewStatusContext, CodeHostStatusState.Pending, $"{done}/{groups.Count} reviewers done", ct);
        }

        var children = groups.Select(g => (Group: g, Child: walk.Latest(childNodeId, g.Key)!)).ToList();
        // GitHub #153: one record per group (routed-from categories, resolved and used model, cost), kept on the fan-out.
        var groupRecords = children.Select(c => GroupRecord(c.Group, c.Child, agentSettings, walk.Run.CliProfile, subject.Repo, runTransport)).ToList();
        // CARD-2522 (GitHub #292): how many groups resumed the shared session and how many fell back, so an A/B sees when shared did not share.
        var sessionCounts = ReviewReviewerSessions.Counts(groupRecords.Select(g => g.Session));
        var forkChains = ForkChains(children.Select(c => c.Child).ToList());
        var record = new FanOutOutput(groupRecords)
        {
            SessionResumed = sessionCounts?.Resumed, SessionFallbacks = sessionCounts?.Fallbacks, ForkChains = forkChains,
        };
        // GitHub #342: a fork that wrote the pack again (the base was not in the prompt cache) is a run warning, naming the groups.
        foreach (var chain in forkChains ?? [])
            if (chain.Forks.Where(f => f.RewrotePack).Select(f => f.Group).ToList() is { Count: > 0 } missed)
                walk.Warnings.Add($"Fork reviewer session {chain.BaseSession[..8]}: {string.Join(", ", missed)} wrote the pack to the prompt cache "
                    + "again instead of reading it from the base session");
        // CARD-2522: an unusable session store is one run warning, however many groups it sent on their own.
        if (groupRecords.Any(g => g.Session?.StoreUnusable == true))
            walk.Warnings.Add(StoreUnusableWarning);
        // GitHub #392: a model the configured table had no row for is a run warning too, rebuilt from the children on every pass so
        // a reviewer that answered on an earlier pass keeps saying so after another group polls or finishes.
        foreach (var (_, child) in children)
            foreach (var unpricedWarning in (child.Warnings ?? []).Where(w => w.StartsWith(UnpricedModelMarker, StringComparison.Ordinal)))
                if (!walk.Warnings.Contains(unpricedWarning))
                    walk.Warnings.Add(unpricedWarning);
        // GitHub #164: every capped reviewer is a run warning on the fan-out (each pass rebuilds the step's warnings).
        foreach (var (group, child) in children.Where(c => c.Child.Outcome == ReviewNodeExecution.CappedOutcome))
            walk.Warnings.Add(child.Warnings?.FirstOrDefault() ?? $"Reviewer {group.Key} was capped");
        // GitHub #210: a failed shadow reviewer is a warning, never a failed review.
        foreach (var (group, child) in children.Where(c => c.Group.Shadow && c.Child.Status == ReviewNodeStatus.Failed))
            walk.Warnings.Add($"Shadow reviewer {group.Key} failed (its checks are not reported): {child.Summary}");
        // GitHub #367: a failed reviewer no longer stops the others; the step waits for every group, then goes on with those that
        // answered. Collate marks the failed groups' checks unverified, and needs-human-approval sends the run to a person.
        if (children.Any(c => c.Child.Status == ReviewNodeStatus.Waiting))
            return NodeResult.Poll($"{children.Count(c => c.Child.Status == ReviewNodeStatus.Succeeded)}/{children.Count} reviewers done");
        var failedLive = children.Where(c => !c.Group.Shadow && c.Child.Status == ReviewNodeStatus.Failed).ToList();
        // With no group that answered there is no review to go on with.
        if (failedLive.Count > 0 && failedLive.Count == children.Count(c => !c.Group.Shadow))
            return NodeResult.Fail($"Reviewer {failedLive[0].Group.Key} failed: {failedLive[0].Child.Summary}"
                + (failedLive.Count > 1 ? $" (and {failedLive.Count - 1} more; every reviewer failed)" : ""), output: record);
        foreach (var (group, child) in failedLive)
            walk.Warnings.Add($"Reviewer {group.Key} failed, so its checks ({string.Join(", ", group.CheckIds)}) were not run and a person "
                + $"decides: {child.Summary}");
        var answered = $"{children.Count - failedLive.Count} reviewers done: "
            + string.Join(", ", children.Except(failedLive).Select(c => $"{c.Group.Key} {ReviewWalk.Output<ReviewerOutput>(c.Child)?.Findings.Count ?? 0}"));
        if (failedLive.Count == 0)
            return NodeResult.Ok(null, answered, record);
        var failures = string.Join("; ", failedLive.Select(c => $"{c.Group.Key}: {c.Child.Summary}"));
        // Succeeded, not degraded: the review stands for the groups that answered, and the warnings name the rest.
        return NodeResult.Ok(null, $"{answered}\n{failedLive.Count} failed (checks unverified): {failures}", record);
    }

    /// <summary>GitHub #342: each fork chain of the fan-out's groups (by base session), in the order its first group appears; null when none.</summary>
    internal static IReadOnlyList<ReviewForkChain>? ForkChains(IReadOnlyList<ReviewNodeExecution> children)
    {
        var forks = children.Select(c => (Child: c, Output: SafeOutput(c))).Where(x => x.Output?.Session is { Forked: true }).ToList();
        if (forks.Count == 0)
            return null;
        return forks.GroupBy(x => x.Output!.Session!.Id, StringComparer.Ordinal).Select(chain =>
        {
            var bases = chain.Select(x => x.Output!.ForkBase).OfType<ReviewForkBaseUse>().ToList();
            return new ReviewForkChain(chain.Key, bases.Sum(b => b.CacheWriteTokens), bases.Sum(b => b.CostUsd),
                chain.Select(x => new ReviewForkUse(x.Child.ItemKey ?? x.Child.NodeId, x.Child.PromptCacheReadTokens, x.Child.PromptCacheWriteTokens,
                    x.Child.UncachedInputTokens, (x.Child.PromptCacheWriteTokens ?? 0) > (x.Child.PromptCacheReadTokens ?? 0))).ToList());
        }).ToList();

        static ReviewerOutput? SafeOutput(ReviewNodeExecution execution)
        {
            try
            {
                return ReviewWalk.Output<ReviewerOutput>(execution);
            }
            catch (System.Text.Json.JsonException)
            {
                return null;
            }
        }
    }

    /// <summary>CARD-2522: the note on a chained group that ran on its own because the run's session store is not usable.</summary>
    internal const string StoreUnusableNote = "the shared reviewer session could not be resumed in this run (no conversation found), so this group ran on its own";

    /// <summary>CARD-2522: the fan-out's one warning for a run whose shared reviewer session could not be resumed.</summary>
    internal const string StoreUnusableWarning = "Shared reviewer session: Claude Code found no conversation to resume (it keeps no session store; set "
        + "CLAUDE_CONFIG_DIR or Review:Reviewers:SessionConfigDirectory to a writable folder), so the remaining reviewer groups ran on their own";

    /// <summary>CARD-2522: the shared session a reviewer execution recorded; null for none, no execution, or an output that does not read.</summary>
    private static ReviewerSessionUse? SessionOf(ReviewNodeExecution? execution)
    {
        if (execution is null)
            return null;
        try
        {
            return ReviewWalk.Output<ReviewerOutput>(execution)?.Session;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// GitHub #270: the session a chained group runs in once reviewer <paramref name="after"/> is done: that group's session, resumed, when it
    /// finished with one; else a new session (with why), since a failed or capped call may have left the session mid-turn.
    /// </summary>
    private static ReviewerSessionUse ResumeAfter(string after, ReviewNodeExecution before)
    {
        ReviewerSessionUse? had = null;
        try
        {
            had = ReviewWalk.Output<ReviewerOutput>(before)?.Session;
        }
        catch (System.Text.Json.JsonException)
        {
        }

        if (before.Status == ReviewNodeStatus.Succeeded && before.Outcome != ReviewNodeExecution.CappedOutcome && had is { Id: { Length: > 0 } id })
            return new ReviewerSessionUse(id, Resumed: true, After: after);
        var why = before.Status == ReviewNodeStatus.Failed ? "failed"
            : before.Outcome == ReviewNodeExecution.CappedOutcome ? "was capped" : "kept no session";
        return ReviewerSessionUse.Start($"reviewer {after} {why}, so this group started a new session");
    }

    /// <summary>GitHub #153: what <paramref name="group"/>'s latest reviewer execution recorded: its model, its cost and any chain fallback.</summary>
    internal static ReviewGroupRecord GroupRecord(ReviewGroup group, ReviewNodeExecution child, ReviewAgentSettings settings, string? runProfile, string repo,
        string? runTransport = null)
    {
        ReviewerOutput? output = null;
        try
        {
            output = ReviewWalk.Output<ReviewerOutput>(child);
        }
        catch (System.Text.Json.JsonException)
        {
        }

        var model = output?.Model ?? ReviewerModel.For(group, settings, runProfile, repo, runTransport);
        return new ReviewGroupRecord(group.Key, group.CheckIds.Count, group.RoutedFrom, group.EffectiveRoute.Describe(), model.Model, child.Model,
            child.CostUsd, child.Status.ToString())
        {
            ChainFallback = model.ChainFallback,
            Capped = child.Outcome == ReviewNodeExecution.CappedOutcome ? output?.Cap?.Describe() ?? "capped" : null,
            Activity = output?.Activity,
            ToolLoop = output?.ToolLoop,
            Session = output?.Session,
            PromptCacheRead = child.PromptCacheReadTokens,
            PromptCacheWrite = child.PromptCacheWriteTokens,
        };
    }

    /// <summary>
    /// Collate (design 4.8): every reviewer's findings, duplicates collapsed (same file, anchor and
    /// check, keeping the most severe), duplicates of open findings dropped, and each anchor resolved
    /// at the reviewed head (the diff, then the file); a finding whose anchor is not found is dropped.
    /// </summary>
    public static async Task<NodeResult> CollateAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var from = CollatedFanOutId(node);
        var childNodeId = walk.Workflow.Node(from)?.StringParam("node") ?? "reviewer";
        // GitHub #172: the files each reviewer opened, from its retained transcripts, for the context plan's history and the eval.
        // GitHub #201: each group's read counts (and those of files its pack left out) ride on the collate output.
        var captured = await ReviewContextReadRecorder.RecordAsync(walk, childNodeId, ct);
        var groupReads = ReviewContextReadRecorder.Summarise(captured.Rows);
        // GitHub #172 follow-up: the iteration's context metrics (plan, packs, prompt cache, reads), on every run, not only eval runs.
        var grouping = ReviewWalk.Output<GroupOutput>(walk.LatestOf(ReviewWorkflowSteps.GroupChecks)) ?? new GroupOutput([]);
        var contextMetrics = ReviewContextMetrics.From(walk.Iteration.Iteration, ReviewContextPlanSteps.PlanOf(walk),
            grouping.Groups,
            ReviewWalk.Output<PacksOutput>(walk.LatestOf(ReviewWorkflowSteps.BuildPacks)),
            walk.Run.Nodes.Where(n => n.NodeId == childNodeId && n.Iteration == walk.Iteration.Iteration && n.ItemKey != null).ToList(), captured);
        var outputs = walk.Run.Nodes
            .Where(n => n.NodeId == childNodeId && n.Iteration == walk.Iteration.Iteration && n.ItemKey != null && n.Status == ReviewNodeStatus.Succeeded)
            .Select(n => (Group: n.ItemKey!, Output: ReviewWalk.Output<ReviewerOutput>(n)))
            .Where(o => o.Output is not null)
            .ToList();
        // GitHub #210: the shadow reviewers' outputs are kept apart: none of their findings, check rows or outstanding rows reach the
        // candidates, the unverified checks or the fix check, so nothing a shadow check says is verified, posted or counted.
        var shadowKeys = grouping.ShadowKeys();
        var shadowOutputs = outputs.Where(o => shadowKeys.Contains(o.Group)).ToList();
        outputs.RemoveAll(o => shadowKeys.Contains(o.Group));
        // GitHub #367: a reviewer group whose latest call failed reported nothing on its checks: they are unverified, with the reason.
        var failedReviewers = grouping.Groups.Where(g => !g.Shadow)
            .Select(g => (Group: g, Child: walk.Latest(childNodeId, g.Key)))
            .Where(c => c.Child?.Status == ReviewNodeStatus.Failed)
            .Select(c => new ReviewFailedReviewer(c.Group.Key, c.Group.CheckIds, c.Child!.Summary ?? "the reviewer failed"))
            .OrderBy(f => f.Group, StringComparer.Ordinal).ToList();
        // GitHub #80: static-analysis findings from this iteration's AnalyseSarif step join as one more group.
        if (ReviewWalk.Output<ReviewerOutput>(walk.LatestOf(ReviewSarif.Step)) is { Findings.Count: > 0 } analysis)
            outputs.Add((ReviewSarif.Group, analysis));
        var diff = await walk.DiffAsync(walk.WholeRange, ct);
        var open = await ReviewIntakeSteps.OpenFindingsAsync(walk, ct);
        // CARD-2212: two checks can each keep an open finding on one file and anchor, so the lookup holds every one of them.
        var openByPrint = open.GroupBy(f => Fingerprint(f.FilePath, f.Anchor)).ToDictionary(g => g.Key, g => g.ToList());
        // GitHub #268: a finding the author deferred is not raised again: the same anchor, or a similar title nearby.
        var deferred = await walk.Store.TrackedOpenFindingsAsync(walk.Key, [ReviewFindingStatus.Deferred], ct);
        var deferredByPrint = deferred.GroupBy(f => Fingerprint(f.FilePath, f.Anchor)).ToDictionary(g => g.Key, g => g.First());
        var dropped = new List<DroppedFinding>();
        var kept = new Dictionary<string, FindingCandidate>(StringComparer.Ordinal);
        var files = new Dictionary<string, string?>(StringComparer.Ordinal);
        var unverified = new HashSet<string>(failedReviewers.SelectMany(f => f.Checks), StringComparer.OrdinalIgnoreCase);
        var dedupe = walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy;
        // GitHub #262: other reviewers' open threads are open twins from the first round on, before any thread sync imports them.
        var externals = await ExternalThreadsAsync(walk, open, ct);
        var externalTwins = new List<ReviewExternalTwin>();
        // CARD-2489 D-1: the threads that already matched a candidate (dropped or kept), by first comment id.
        var usedThreads = new HashSet<string>(StringComparer.Ordinal);
        // CARD-2489 D-1: a thread imported earlier is an open or deferred external finding, not a thread here, and needs them too.
        var checkFlags = externals.Count == 0 && !open.Concat(deferred).Any(ReviewThreadSync.IsExternal) ? null
            : (await walk.ChecksAsync(ct)).Checks.ToDictionary(c => c.Id, c => c.Flags, StringComparer.OrdinalIgnoreCase);
        var extensionLocations = new Dictionary<AbfFinding, ReviewAnchorLocation>();
        var sections = ReviewDiffAnchors.Sections(diff);
        foreach (var extension in ReviewExtensionSteps.Evidence(walk))
        {
            var group = $"ext:{extension.Extension}";
            var findings = new List<AbfFinding>();
            foreach (var finding in extension.Evidence!.Findings ?? [])
            {
                var location = ReviewDiffAnchors.LocateLine(sections, finding.File, finding.Line);
                if (location is null && walk.Host.Capabilities.CanReadFiles)
                {
                    if (!files.TryGetValue(finding.File, out var text))
                        files[finding.File] = text = await walk.Host.ReadFileAsync(walk.Binding.Target,
                            walk.Iteration.HeadSha ?? walk.HeadSha, finding.File, ct);
                    location = ReviewDiffAnchors.LocateLine(sections, finding.File, finding.Line, text);
                }
                if (location is not { } resolved)
                {
                    dropped.Add(new(group, finding.RuleId, finding.File, "", "extension line unavailable at the reviewed head",
                        finding.Severity, 1, FirstLine(finding.Message), finding.Line));
                    continue;
                }
                var row = new AbfFinding($"F{findings.Count + 1}", finding.RuleId, finding.Severity, 1, finding.File,
                    resolved.Anchor, finding.Message, FirstLine(finding.Message), [], null, null, finding.Line);
                extensionLocations[row] = resolved.Location;
                findings.Add(row);
            }
            if (findings.Count > 0)
                outputs.Add((group, new ReviewerOutput(findings, [], null, [])));
        }

        // CARD-2424: each succeeded command node joins as group command:<nodeId>; a failed node contributes nothing.
        outputs.AddRange(ReviewCommandSteps.Evidence(walk));

        // GitHub #142: file-convention findings sit on an exact line, so they are located by line, like extension evidence.
        if (ReviewWalk.Output<ReviewerOutput>(walk.LatestOf(ReviewFileConventions.Step)) is { Findings.Count: > 0 } conventions)
        {
            var located = new List<AbfFinding>();
            foreach (var finding in conventions.Findings)
            {
                var location = ReviewDiffAnchors.LocateLine(sections, finding.File, finding.Line);
                if (location is null && walk.Host.Capabilities.CanReadFiles)
                {
                    if (!files.TryGetValue(finding.File, out var text))
                    {
                        try
                        {
                            text = await walk.Host.ReadFileAsync(walk.Binding.Target, walk.Iteration.HeadSha ?? walk.HeadSha, finding.File, ct);
                        }
                        catch (CodeHostException)
                        {
                            text = null;
                        }

                        files[finding.File] = text;
                    }

                    location = ReviewDiffAnchors.LocateLine(sections, finding.File, finding.Line, text);
                }

                if (location is { } resolved)
                {
                    var row = finding with { Anchor = resolved.Anchor };
                    extensionLocations[row] = resolved.Location;
                    located.Add(row);
                }
                else
                {
                    located.Add(finding);
                }
            }

            outputs.Add((ReviewFileConventions.Group, conventions with { Findings = located }));
        }

        // CARD-2280: regex findings sit on an exact line, so they are located by line, like file conventions.
        if (ReviewWalk.Output<ReviewerOutput>(walk.LatestOf(ReviewRegexChecks.Step)) is { Findings.Count: > 0 } regex)
        {
            var located = new List<AbfFinding>();
            foreach (var finding in regex.Findings)
            {
                var location = ReviewDiffAnchors.LocateLine(sections, finding.File, finding.Line);
                if (location is null && walk.Host.Capabilities.CanReadFiles)
                {
                    if (!files.TryGetValue(finding.File, out var text))
                    {
                        try
                        {
                            text = await walk.Host.ReadFileAsync(walk.Binding.Target, walk.Iteration.HeadSha ?? walk.HeadSha, finding.File, ct);
                        }
                        catch (CodeHostException)
                        {
                            text = null;
                        }

                        files[finding.File] = text;
                    }

                    location = ReviewDiffAnchors.LocateLine(sections, finding.File, finding.Line, text);
                }

                if (location is { } resolved)
                {
                    var row = finding with { Anchor = resolved.Anchor };
                    extensionLocations[row] = resolved.Location;
                    located.Add(row);
                }
                else
                {
                    located.Add(finding);
                }
            }

            outputs.Add((ReviewRegexChecks.Group, regex with { Findings = located }));
        }

        foreach (var (group, output) in outputs)
        {
            foreach (var row in output!.Checks.Where(c => c.Status == "unverified"))
                unverified.Add(row.CheckId);
            foreach (var finding in output.Findings)
            {
                var print = Fingerprint(finding.File, finding.Anchor);
                if (openByPrint.TryGetValue(print, out var sharing))
                {
                    // The same check's open finding first, else the oldest on that anchor.
                    var existing = (sharing.FirstOrDefault(f => string.Equals(f.CheckId ?? "none", finding.Check, StringComparison.OrdinalIgnoreCase))
                        ?? sharing[0]).Key;
                    dropped.Add(new DroppedFinding(group, finding.Check, finding.File, finding.Anchor, $"duplicate of open finding {existing}",
                        finding.Severity, finding.Confidence, finding.Title));
                    continue;
                }

                if (deferredByPrint.TryGetValue(print, out var settled))
                {
                    dropped.Add(new DroppedFinding(group, finding.Check, finding.File, finding.Anchor,
                        $"duplicate of deferred finding {settled.Key} (the author deferred it)", finding.Severity, finding.Confidence, finding.Title));
                    continue;
                }

                string? fileText = null;
                // GitHub #362: an ownership finding is about the whole pull request: no file, listed in the summary.
                var runLevel = finding.File.Length == 0 && ReviewOwnershipFindings.IsOwnershipCheck(finding.Check);
                var location = runLevel ? new ReviewAnchorLocation(0, false, null)
                    : extensionLocations.GetValueOrDefault(finding) ?? ReviewDiffAnchors.Locate(diff, finding.File, finding.Anchor);
                if (location is null && walk.Host.Capabilities.CanReadFiles)
                {
                    if (!files.TryGetValue(finding.File, out fileText))
                        files[finding.File] = fileText = await walk.Host.ReadFileAsync(walk.Binding.Target, walk.Iteration.HeadSha ?? walk.HeadSha, finding.File, ct);
                    location = ReviewDiffAnchors.Locate(null, finding.File, finding.Anchor, fileText);
                }

                if (location is null)
                {
                    dropped.Add(new DroppedFinding(group, finding.Check, finding.File, finding.Anchor, "anchor not found at the reviewed head",
                        finding.Severity, finding.Confidence, finding.Title));
                    continue;
                }

                var severity = Enum.TryParse<ReviewSeverity>(finding.Severity, ignoreCase: true, out var s) ? s : ReviewSeverity.Minor;
                var key = $"{print}|{finding.Check.ToLowerInvariant()}";
                var candidate = new FindingCandidate("", group, finding.Check, severity, finding.Confidence, finding.File, location.Line,
                    finding.Lines?.End is { } end && end > location.Line ? end : null, location.InDiff, finding.Anchor.Trim(),
                    finding.Title is { Length: > 0 } title ? title : FirstLine(finding.Body),
                    finding.FullText,
                    finding.Suggestion,
                    finding.Flags.Select(f => f.ToLowerInvariant()).ToList(), location.Hunk) { Harm = finding.Harm };
                // CARD-2489 D-1: a blocker or bypass candidate is never dropped for another reviewer's twin, including their thread
                // imported earlier as an open or deferred external finding (a Minor that never blocks): it is kept, also raised.
                var keepsOverTwin = ReviewExternalTwins.KeepsOverTwin(candidate.Severity,
                    candidate.Flags.Concat(checkFlags?.GetValueOrDefault(candidate.Check) ?? []), dedupe);
                bool Twins(ReviewFinding f) => !keepsOverTwin || !ReviewThreadSync.IsExternal(f);
                if (keepsOverTwin
                    && (ReviewCrossCheckDedupe.OpenTwin(candidate, open.Where(ReviewThreadSync.IsExternal), dedupe.CrossCheckDedupeLines,
                            dedupe.CrossCheckDedupeTitleOverlap, dedupe.CrossCheckDedupeWideLines, dedupe.CrossCheckDedupeWideTitleOverlap) is not null
                        || ReviewCrossCheckDedupe.DeferredTwin(candidate, deferred.Where(ReviewThreadSync.IsExternal), dedupe.CrossCheckDedupeLines,
                            dedupe.CrossCheckDedupeTitleOverlap, dedupe.CrossCheckDedupeWideLines, dedupe.CrossCheckDedupeWideTitleOverlap) is not null))
                    candidate = ReviewExternalTwins.KeptOverTwin(candidate);

                // CARD-2202: another check's copy of a defect still open from an earlier round is not posted again.
                if (ReviewCrossCheckDedupe.OpenTwin(candidate, open.Where(Twins), dedupe.CrossCheckDedupeLines, dedupe.CrossCheckDedupeTitleOverlap,
                        dedupe.CrossCheckDedupeWideLines, dedupe.CrossCheckDedupeWideTitleOverlap) is { } openTwin)
                {
                    dropped.Add(new DroppedFinding(group, finding.Check, finding.File, finding.Anchor,
                        $"duplicate of open finding {openTwin.Key} (cross-check: {openTwin.CheckId ?? "none"} at {openTwin.FilePath}:{openTwin.LineStart}, "
                        + $"{Math.Abs(openTwin.LineStart!.Value - candidate.Line)} lines apart, similar title)",
                        finding.Severity, finding.Confidence, candidate.Title, candidate.Line));
                    continue;
                }

                if (ReviewCrossCheckDedupe.DeferredTwin(candidate, deferred.Where(Twins), dedupe.CrossCheckDedupeLines, dedupe.CrossCheckDedupeTitleOverlap,
                        dedupe.CrossCheckDedupeWideLines, dedupe.CrossCheckDedupeWideTitleOverlap) is { } deferredTwin)
                {
                    dropped.Add(new DroppedFinding(group, finding.Check, finding.File, finding.Anchor,
                        $"duplicate of deferred finding {deferredTwin.Key} (the author deferred it; {deferredTwin.FilePath}:{deferredTwin.LineStart}, "
                        + $"{Math.Abs(deferredTwin.LineStart!.Value - candidate.Line)} lines apart, similar title)",
                        finding.Severity, finding.Confidence, candidate.Title, candidate.Line));
                    continue;
                }

                if (ReviewExternalTwins.Twin(candidate, externals, dedupe, usedThreads) is { } externalThread)
                {
                    usedThreads.Add(externalThread.CommentId);
                    // CARD-2489 D-1: a blocker or bypass candidate is kept at its severity, never dropped for the twin.
                    if (keepsOverTwin)
                        candidate = ReviewExternalTwins.KeptOverTwin(candidate);
                    else
                    {
                        dropped.Add(new DroppedFinding(group, finding.Check, finding.File, finding.Anchor,
                            ReviewExternalTwins.DropReason(externalThread, candidate.Line, "similar title"), finding.Severity, finding.Confidence,
                            candidate.Title, candidate.Line));
                        externalTwins.Add(ReviewExternalTwins.Of(externalThread, candidate, "similar title"));
                        continue;
                    }
                }

                if (kept.TryGetValue(key, out var twin))
                {
                    var better = (candidate.Severity, candidate.Confidence).CompareTo((twin.Severity, twin.Confidence)) > 0 ? candidate : twin;
                    kept[key] = better with { Flags = twin.Flags.Union(candidate.Flags).ToList() };
                    dropped.Add(new DroppedFinding(group, finding.Check, finding.File, finding.Anchor, "duplicate across reviewer groups",
                        finding.Severity, finding.Confidence, candidate.Title, candidate.Line));
                    continue;
                }

                kept[key] = candidate;
            }
        }

        // GitHub #80: a model finding on the same line as an analyzer finding is the same report; the analyzer's is kept.
        foreach (var analyzer in kept.Values.Where(c => c.Group == ReviewSarif.Group).ToList())
        {
            foreach (var (key, model) in kept.Where(k => k.Value.Group != ReviewSarif.Group && k.Value.File == analyzer.File && k.Value.Line == analyzer.Line).ToList())
            {
                kept.Remove(key);
                dropped.Add(new DroppedFinding(model.Group, model.Check, model.File, model.Anchor, $"duplicate of analyzer finding {analyzer.Check} on the same line",
                    model.Severity.ToString().ToLowerInvariant(), model.Confidence, model.Title, model.Line));
            }
        }

        // GitHub #89 and #224: the same defect found by two checks in one hunk, or within the wide window when the titles
        // overlap highly, is posted once, noting both checks. A 3-line window misses two anchors in one method.
        // GitHub #362: the file-less ownership findings are about the whole pull request, never one defect found twice: no folding.
        var runLevelKept = kept.Values.Where(c => c.File.Length == 0 && ReviewOwnershipFindings.IsOwnershipCheck(c.Check)).ToList();
        var (merged, folds) = ReviewCrossCheckDedupe.Merge(kept.Values.Except(runLevelKept).ToList(), dedupe.CrossCheckDedupeLines, dedupe.CrossCheckDedupeTitleOverlap,
            dedupe.CrossCheckDedupeWideLines, dedupe.CrossCheckDedupeWideTitleOverlap);
        foreach (var fold in folds)
            dropped.Add(Drop(fold));
        var numbered = merged.Select((c, i) => c with { Cid = $"C{i + 1}" }).ToList();
        // GitHub #224: a cheap completion over the pairs those rules left in one file, for duplicates whose titles share few words.
        var (semanticKept, semanticUsage) = await SemanticFoldAsync(walk, numbered, dropped, dedupe, checkFlags,
            externals.Where(t => !usedThreads.Contains(t.CommentId)).ToList(), externalTwins, ct);
        var candidates = semanticKept.Concat(runLevelKept).Select((c, i) => c with { Cid = $"C{i + 1}" }).ToList();
        // GitHub #115: the reviewers' word on earlier findings (outstanding rows) confirms or challenges the fix check.
        var (outstanding, reviewerRows) = await ReviewFixVerifySteps.ApplyReviewerRowsAsync(walk, outputs, ct);
        var (shadow, shadowChecks) = await ShadowFindingsAsync(walk, shadowOutputs, diff, files, ct);
        // GitHub #295: what the reviewers saw of the changed files; production files none saw flag the run.
        var coverage = await ReviewDiffCoverage.MeasureAsync(walk, captured.Rows, shadowKeys, grouping.Groups, candidates.Select(c => c.File), ct);
        if (coverage?.Warning() is { } unseenWarning && !walk.Warnings.Contains(unseenWarning))
            walk.Warnings.Add(unseenWarning);
        // GitHub #342: per fork chain, the base's cache write and each fork's cache use; and the forks that ran on their own instead.
        var reviewerNodes = walk.Run.Nodes.Where(n => n.NodeId == childNodeId && n.Iteration == walk.Iteration.Iteration && n.ItemKey != null).ToList();
        var forkChains = ForkChains(reviewerNodes);
        var forkFallbacks = reviewerNodes.Count(n => SessionOf(n)?.Note?.StartsWith(ReviewReviewerSessions.ForkNotePrefix, StringComparison.Ordinal) == true);
        var forkText = ReviewReviewerSessions.DescribeForks(forkChains, forkFallbacks);
        var summary = $"{candidates.Count} findings from {outputs.Count} reviewers"
            + (dropped.Count > 0 ? $"; {dropped.Count} dropped ({string.Join(", ", dropped.GroupBy(d => d.Reason.Split(' ')[0]).Select(g => $"{g.Count()} {g.Key}"))})" : "")
            + (shadowOutputs.Count > 0 ? $"\nShadow: {shadow.Count} findings from {shadowOutputs.Count} shadow reviewers (recorded only, never posted or counted)" : "")
            + string.Concat(failedReviewers.Select(f => $"\nReviewer {f.Group} failed, so its checks are unverified ({string.Join(", ", f.Checks)}): {f.Reason}"))
            + (outstanding.Count > 0 ? $"\nOutstanding findings: {string.Join("; ", outstanding)}" : "")
            + (contextMetrics.Groups > 0 ? $"\nContext: {contextMetrics.Text()}" : "")
            + (coverage is { Partial: true } ? $"\nDiff coverage: {coverage.Describe()}" : "")
            + (forkText is null ? "" : $"\n{forkText}")
            // Even a complete union can leave a group without a file its checks point at.
            + (coverage is { Groups.Count: > 0 } ? $"\nCoverage per group: {coverage.DescribeGroups()}" : "")
            + (candidates.Where(ReviewExternalTwins.IsKeptOverTwin).ToList() is { Count: > 0 } keptOverTwins
                ? "\nKept although another reviewer's thread raises it (CARD-2489, blocker or bypass; listed in the summary): "
                  + string.Join("; ", keptOverTwins.Select(c => $"{c.Title} ({c.Severity.ToString().ToLowerInvariant()} at {c.File}:{c.Line})"))
                : "")
            + (externalTwins.Count > 0
                ? "\nAlready raised on the PR by other reviewers (GitHub #262): "
                  + string.Join("; ", externalTwins.Select(t => $"{t.Title} (also raised by @{t.Author} at {t.Path}:{t.Line})"))
                : "");
        return NodeResult.Ok(null, summary, new CollateOutput(candidates, dropped, unverified.Order(StringComparer.Ordinal).ToList())
        {
            FailedReviewers = failedReviewers.Count > 0 ? failedReviewers : null,
            ExternalTwins = externalTwins.Count > 0 ? externalTwins : null,
            Outstanding = outstanding.Count > 0 ? outstanding : null,
            ReviewerRows = reviewerRows.Count > 0 ? reviewerRows : null,
            ReviewerReads = groupReads,
            ContextMetrics = contextMetrics.Groups > 0 ? contextMetrics : null,
            DiffCoverage = coverage,
            Shadow = shadowOutputs.Count > 0 ? shadow : null,
            ShadowChecks = shadowOutputs.Count > 0 ? shadowChecks : null,
            ForkChains = forkChains,
            ForkFallbacks = forkFallbacks > 0 ? forkFallbacks : null,
        }, semanticUsage);
    }

    /// <summary>
    /// GitHub #296: the keys of <paramref name="outside"/> (findings off the diff's lines) whose file is a changed file the diff has no text
    /// for; the changed-file list is read only when one of them has no diff section.
    /// </summary>
    internal static async Task<IReadOnlySet<string>> NoDiffFindingsAsync(ReviewWalk walk, IReadOnlyList<ReviewFinding> outside, string? diff,
        CancellationToken ct)
    {
        var missing = await NoDiffFilesAsync(walk, outside.Select(f => f.FilePath).ToList(), diff, ifUnknown: false, ct);
        return outside.Where(f => missing.Contains(f.FilePath)).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// The files among <paramref name="paths"/> the PR changes but the diff has no text for. When the changed files cannot be read,
    /// <paramref name="ifUnknown"/> says whether a path without a diff section counts.
    /// </summary>
    private static async Task<IReadOnlySet<string>> NoDiffFilesAsync(ReviewWalk walk, IReadOnlyList<string> paths, string? diff, bool ifUnknown,
        CancellationToken ct)
    {
        var sections = ReviewDiffAnchors.Sections(diff);
        var without = paths.Where(p => !sections.ContainsKey(p)).ToHashSet(StringComparer.Ordinal);
        if (without.Count == 0)
            return without;
        IReadOnlyList<CodeHostChangedFile> files;
        try
        {
            files = await walk.Host.ListChangedFilesAsync(walk.Binding.Target, walk.WholeRange, ct);
        }
        catch (CodeHostException)
        {
            if (!ifUnknown)
                without.Clear();
            return without;
        }

        without.IntersectWith(ReviewDiffSources.WithoutText(files, sections));
        return without;
    }

    /// <summary>CARD-2280: file-conventions and regex-checks are facts found by code. Verify and the semantic fold both use this.</summary>
    internal static bool IsDeterministicGroup(string group) =>
        group == ReviewFileConventions.Group || group == ReviewRegexChecks.Group;

    private static string KeptWithoutVerification(IReadOnlyList<FindingCandidate> rows)
    {
        var conventions = rows.Any(c => c.Group == ReviewFileConventions.Group);
        var regex = rows.Any(c => c.Group == ReviewRegexChecks.Group);
        var noun = conventions && regex ? "deterministic" : regex ? "regex" : "file-convention";
        return $"{rows.Count} {noun} findings kept without verification";
    }

    private static DroppedFinding Drop(CrossCheckMerge fold) => new(fold.Folded.Group, fold.Folded.Check, fold.Folded.File, fold.Folded.Anchor, fold.Reason,
        fold.Folded.Severity.ToString().ToLowerInvariant(), fold.Folded.Confidence, fold.Folded.Title, fold.Folded.Line);

    /// <summary>
    /// GitHub #262: the PR's open threads other reviewers opened that no finding of the run holds yet. A host that cannot list
    /// threads, or a failed read, is none: collate then checks only the run's own open findings, as before. An eval run reads none:
    /// a replayed case must not depend on the PR's conversation today.
    /// </summary>
    private static async Task<IReadOnlyList<ReviewExternalThread>> ExternalThreadsAsync(ReviewWalk walk, IReadOnlyList<ReviewFinding> open,
        CancellationToken ct)
    {
        if (walk.Run.Subject.PrNumber is null || walk.Run.EvalId is not null)
            return [];
        try
        {
            var threads = await walk.Host.ListReviewThreadsAsync(walk.Binding.Target, ct);
            if (threads.Count == 0)
                return [];
            // Without the posting identity an unheld thread of Antiphon's own could be taken for another reviewer's (CARD-2219).
            var postingLogin = await walk.Host.GetPostingLoginAsync(walk.Binding.Target, ct);
            return ReviewExternalTwins.Open(threads, postingLogin, open);
        }
        catch (CodeHostException ex)
        {
            walk.Warnings.Add($"Other reviewers' threads could not be read ({ex.Message}), so collate checked candidates only against this run's findings.");
            return [];
        }
    }

    /// <summary>
    /// GitHub #224: ask the cheap completion which still-separate same-file pairs are one defect. No chain, no pair, or a
    /// failed call leaves the rule-based candidates. The answer is never a reason to fail collate.
    /// </summary>
    private static async Task<(List<FindingCandidate> Kept, NodeUsage? Usage)> SemanticFoldAsync(ReviewWalk walk, List<FindingCandidate> candidates,
        List<DroppedFinding> dropped, ReviewPolicySettings dedupe, IReadOnlyDictionary<string, IReadOnlyList<string>>? checkFlags,
        IReadOnlyList<ReviewExternalThread> externals, List<ReviewExternalTwin> externalTwins, CancellationToken ct)
    {
        // GitHub #262: other reviewers' open threads in a file with a candidate join the question as X1, X2...; a pair of two
        // threads is never asked.
        var threads = externals.Where(t => candidates.Any(c => c.File == t.Path)).ToList();
        var threadCandidates = threads.Select(ReviewExternalTwins.AsCandidate).ToList();
        // Deterministic findings (file conventions, analyzers) stay out of the question: the pass is for reviewer groups.
        var pairs = ReviewCrossCheckDedupe.UnmergedPairs(candidates
            .Where(c => !IsDeterministicGroup(c.Group) && c.Group != ReviewSarif.Group).Concat(threadCandidates).ToList())
            .Where(p => !(ReviewExternalTwins.IsThread(p.A) && ReviewExternalTwins.IsThread(p.B))).ToList();
        var completions = walk.Services.GetService<CompletionChain>();
        if (pairs.Count == 0 || completions is null || !completions.IsConfigured(ReviewCompletionSettings.DefaultChain))
            return (candidates, null);

        var questions = pairs.Select(p => new AbfQuestion(ReviewCrossCheckDedupe.SemanticQuestion(p.A, p.B), "noul",
            $"Are {p.A.Cid} and {p.B.Cid} the same defect?", [])).ToList();
        var request = new CompletionRequest($"""
            {ReviewCrossCheckDedupe.SemanticMarker}. Which pairs of findings in one file are the same defect, even when the titles share few words?
            A probability at or above {ReviewCrossCheckDedupe.SemanticSameAt.ToString(System.Globalization.CultureInfo.InvariantCulture)} means they are the same defect.
            Answer with one ABF decision-response/1.0 document for request {ReviewCrossCheckDedupe.SemanticRequestId}, with these noul answers:
            {string.Join(", ", questions.Select(q => q.Name))}. Include a one-line reason: field for each answer.

            {AbfTemplates.DecisionResponse(ReviewCrossCheckDedupe.SemanticRequestId)}
            """,
            [new CompletionInput("findings", string.Join("\n\n", candidates.Concat(threadCandidates).Select(c =>
                $"{c.Cid} [{c.Severity}, check {c.Check}, group {c.Group}] {c.File}:{c.Line}\n{c.Title}\n{c.Body}"))) { ArtifactSource = "model-evidence" }],
            "decision-response/1.0")
        {
            HasArtifactSources = true,
            CorrelationId = $"cross-check-{walk.Run.Id:N}-{walk.Iteration.Iteration}",
        };

        CompletionChainResult answered;
        IReadOnlyList<(string A, string B)> same;
        try
        {
            answered = await completions.CompleteAsync(ReviewCompletionSettings.DefaultChain, request, ct);
            same = ReviewCrossCheckDedupe.ReadSamePairs(answered.Text, pairs);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (candidates, null);
        }

        // GitHub #262: a candidate the pass calls the same defect as another reviewer's thread is dropped, never the thread.
        // CARD-2489 D-1: a blocker or bypass candidate is kept instead, and a thread's first answer uses it: a later candidate
        // goes with it only under the near window.
        var remaining = candidates.ToList();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (a, b) in same)
        {
            var thread = threadCandidates.FirstOrDefault(t => t.Cid == a || t.Cid == b);
            var candidate = thread is null ? null : remaining.FirstOrDefault(c => c.Cid == (thread.Cid == a ? b : a));
            if (thread is null || candidate is null || ReviewExternalTwins.IsKeptOverTwin(candidate))
                continue;
            var external = threads[threadCandidates.IndexOf(thread)];
            if (used.Contains(external.CommentId) && ReviewExternalTwins.Twin(candidate, [external], dedupe, used) is null)
                continue;
            used.Add(external.CommentId);
            if (ReviewExternalTwins.KeepsOverTwin(candidate.Severity,
                    candidate.Flags.Concat(checkFlags?.GetValueOrDefault(candidate.Check) ?? []), dedupe))
            {
                remaining[remaining.IndexOf(candidate)] = ReviewExternalTwins.KeptOverTwin(candidate);
                continue;
            }

            remaining.Remove(candidate);
            dropped.Add(new DroppedFinding(candidate.Group, candidate.Check, candidate.File, candidate.Anchor,
                ReviewExternalTwins.DropReason(external, candidate.Line, "the same defect by the semantic pass"),
                candidate.Severity.ToString().ToLowerInvariant(), candidate.Confidence, candidate.Title, candidate.Line));
            externalTwins.Add(ReviewExternalTwins.Of(external, candidate, "the same defect by the semantic pass"));
        }

        var between = same.Where(p => remaining.Any(c => c.Cid == p.A) && remaining.Any(c => c.Cid == p.B)).ToList();
        var (kept, folds) = ReviewCrossCheckDedupe.FoldSame(remaining, between);
        foreach (var fold in folds)
            dropped.Add(Drop(fold));
        return (kept.ToList(), NodeUsage.From(answered.Calls, answered.CostUsd));
    }

    /// <summary>
    /// GitHub #210: the shadow reviewers' findings, each located at the reviewed head (the diff, then the file) like a real one, and
    /// their check rows. A finding whose anchor is not found is kept with a note: the point is to measure what the check reports.
    /// </summary>
    private static async Task<(List<ShadowFinding> Findings, List<ShadowCheckResult> Checks)> ShadowFindingsAsync(ReviewWalk walk,
        IReadOnlyList<(string Group, ReviewerOutput? Output)> outputs, string? diff, Dictionary<string, string?> files, CancellationToken ct)
    {
        var findings = new List<ShadowFinding>();
        var checks = new List<ShadowCheckResult>();
        foreach (var (group, output) in outputs)
        {
            checks.AddRange(output!.Checks.Select(c => new ShadowCheckResult(group, c.CheckId, c.Status, c.Detail)));
            foreach (var finding in output.Findings)
            {
                var location = ReviewDiffAnchors.Locate(diff, finding.File, finding.Anchor);
                if (location is null && walk.Host.Capabilities.CanReadFiles)
                {
                    if (!files.TryGetValue(finding.File, out var text))
                    {
                        try
                        {
                            text = await walk.Host.ReadFileAsync(walk.Binding.Target, walk.Iteration.HeadSha ?? walk.HeadSha, finding.File, ct);
                        }
                        catch (CodeHostException)
                        {
                            text = null;
                        }

                        files[finding.File] = text;
                    }

                    location = ReviewDiffAnchors.Locate(null, finding.File, finding.Anchor, text);
                }

                findings.Add(new ShadowFinding(group, finding.Check, finding.Severity.ToLowerInvariant(), finding.Confidence, finding.File,
                    location?.Line, location?.InDiff ?? false, finding.Anchor.Trim(), finding.Title is { Length: > 0 } title ? title : FirstLine(finding.Body),
                    finding.FullText, finding.Suggestion, location is null ? "anchor not found at the reviewed head" : null));
            }
        }

        return (findings, checks);
    }

    /// <summary>
    /// Verify (design 4.8): a cheaper model tries to disprove each finding through the node's
    /// completion chain, scoring facts and worth independently. A disproved finding is dropped and
    /// recorded; a bypass finding or a finding without a facts score passes through. The instructions carry the answer's ABF shape, since a
    /// chat model or seat knows nothing of ABF. Only an empty chain skips the node.
    /// CARD-2309: each paid attempt is saved (and booked) under its own identity before the chain moves past it, and a re-run of the
    /// step resumes from those attempts (<see cref="ReviewVerifyLedger"/>). Cancelled or taken over, the ledger stays for the resume.
    /// </summary>
    public static async Task<NodeResult> VerifyAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var ledger = new ReviewVerifyLedger(walk, execution, walk.ChainName(node), VerifyExpect);
        try
        {
            var result = await VerifyCoreAsync(walk, node, execution, ledger, ct);
            ledger.Close();
            return result;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or ClaimLostException))
        {
            ledger.Close();
            throw;
        }
    }

    private const string VerifyExpect = "decision-response/1.0";

    private static async Task<NodeResult> VerifyCoreAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution,
        ReviewVerifyLedger ledger, CancellationToken ct)
    {
        var collated = ReviewWalk.Output<CollateOutput>(walk.LatestOf(ReviewWorkflowSteps.CollateFindings))?.Candidates ?? [];
        var all = collated.Select(c => c.Cid).ToList();
        // GitHub #142 and CARD-2280: a file-convention or regex finding is a fact found by code: kept without a verifier question.
        var deterministicRows = collated.Where(c => IsDeterministicGroup(c.Group)).ToList();
        var deterministic = deterministicRows.Select(c => c.Cid).ToList();
        var candidates = collated.Where(c => !IsDeterministicGroup(c.Group)).ToList();
        if (candidates.Count == 0)
        {
            return deterministic.Count == 0
                ? NodeResult.Ok(null, "Nothing to verify", new VerifyOutput([], [], false))
                : NodeResult.Ok(null, KeptWithoutVerification(deterministicRows), new VerifyOutput(deterministic, [], true));
        }

        VerifyOutput UnverifiedOutput(IReadOnlyList<ReviewFindingContext>? contextSelections = null) =>
            new(all, [], false)
            {
                ContextSelections = contextSelections,
                Decisions = candidates.Select(c => new VerifyDecision(c.File, c.Line, c.Title, "unverified")).ToList(),
            };

        var chain = walk.ChainName(node);
        var completions = walk.Services.GetRequiredService<CompletionChain>();
        if (!completions.IsConfigured(chain))
        {
            return NodeResult.Skip($"No completion chain '{chain}' is configured (Review:Completions); {candidates.Count} findings passed through unverified",
                UnverifiedOutput());
        }

        // GitHub #150: the prompt names a fixed request id, so the same findings and context in another run (or a replay)
        // is the same model call and the model cache can serve it. The run and iteration travel as metadata only.
        const string requestId = VerifyRequestId;
        var correlationId = $"verify-{walk.Run.Id:N}-{walk.Iteration.Iteration}";
        static List<AbfQuestion> Questions(IReadOnlyList<FindingCandidate> asked) => asked.SelectMany(c => new[]
        {
            new AbfQuestion(FactsName(c.Cid), "noul", $"Are the behaviour and trigger of {c.Cid} real at head?", []),
            new AbfQuestion(WorthName(c.Cid), "noul", $"Assuming the facts hold, is {c.Cid} worth raising?", []),
        }).ToList();
        var templateSelections = new List<ReviewFindingContext>();
        var templateUsages = new List<NodeUsage>();
        var templateContext = await ReviewStateTemplate.TryBuildAsync(walk, "verify", ct, findingContexts: templateSelections,
            usages: templateUsages);
        var prDescription = templateContext is not null || walk.Run.Subject.PrNumber is null
            ? null : await walk.PullRequestDescriptionAsync(ct);
        var settings = walk.Services.GetService<IOptions<ReviewContextSelectionSettings>>()?.Value;
        IReadOnlyList<ReviewUnitContext> units = [];
        IReadOnlyDictionary<string, string> unranked = new Dictionary<string, string>();
        NodeUsage? selectionUsage = null;
        if (templateContext is null && settings?.Verify.Mode == ReviewVerifyContextMode.Units)
        {
            var related = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            if (settings.Verify.Pool == ReviewContextPool.ChangedAndRelated)
            {
                var scope = await walk.ScopeAsync(ct);
                foreach (var candidate in candidates)
                {
                    related[candidate.Cid] = await walk.RelatedPathsAsync((candidate.AlsoChecks ?? []).Prepend(candidate.Check),
                        ct, scope: scope, anchorPath: candidate.File);
                }
            }
            (units, selectionUsage, unranked) = await ReviewVerifyUnits.BuildAsync(walk.Host, walk.Binding.Target, walk.WholeRange, candidates, settings,
                walk.Services.GetServices<IReviewUnitSplitter>(), walk.Services.GetService<DecisionChain>(), related, ct,
                spent => ledger.BookSelectionAsync(spent, ct));
        }
        // CARD-2309 D-8: scorer calls an earlier run of this step paid for stay in its spend.
        selectionUsage = NodeUsage.Add(ledger.ResumedSelection, selectionUsage);

        // GitHub #211: a finding about a parsed value gets the code that writes the data its reader parses (the plan's producers).
        var producers = await ReviewParsedData.VerifyContextsAsync(walk, candidates,
            walk.Services.GetService<IOptions<ReviewContextPlanSettings>>()?.Value ?? new ReviewContextPlanSettings(), ct);
        // GitHub #232: a finding that names a first-party package gets the package's units, at the tag the head resolves, that hold the
        // code identifiers it names. Absent unless PackageSources mapped a package, so other verifies keep today's prompt and inputs.
        var packageSources = ReviewWalk.Output<PacksOutput>(walk.LatestOf(ReviewWorkflowSteps.BuildPacks))?.PackageSources;
        var packageUnits = await ReviewPackageSources.VerifyContextsAsync(walk.Host, walk.Binding.Target, packageSources, candidates,
            walk.Services.GetServices<IReviewUnitSplitter>(), ct, ReviewSelectionSteps.PackageRepoBinder(walk));
        var packageSection = packageSources is { Count: > 0 }
            && candidates.Any(c => packageSources.Any(p => ReviewPackageSources.Names(p, $"{c.Title}\n{c.Body}\n{c.Anchor}")))
            ? ReviewPackageSources.VerifySection(packageSources) : "";
        var covered = units.Select(context => context.Selection.CandidateId).ToHashSet(StringComparer.Ordinal);
        var fallback = candidates.Where(candidate => !covered.Contains(candidate.Cid)).ToList();
        var diff = templateContext is not null || fallback.Count == 0 ? null
            : VerifyContext(fallback, await walk.DiffAsync(walk.WholeRange, ct), walk.Policy.DiffWindowChars);
        var allSelections = units.Select(context => context.Selection).Concat(templateSelections).Concat(producers.Select(p => p.Selection))
            .Concat(packageUnits.Select(p => p.Selection)).ToList();
        var selections = allSelections.Count == 0 ? null : allSelections;
        var contextFallbacks = unranked.Count == 0 ? null : unranked;
        var description = templateContext is not null ? "the configured verify template"
            : units.Count == 0 ? diff!.Describe() + " of the findings' files" + ContextScoring(units, unranked)
            : $"{units.Sum(context => context.Selection.Units.Count)} ranked units for {units.Count} findings" + ContextScoring(units, unranked)
                + (diff is null ? "" : $"; diff fallback for {fallback.Count} findings ({diff.Describe()})");
        var evidence = templateContext is not null ? "the supplied review context"
            : units.Count == 0 ? "the diff" : "the supplied head context (matched by finding ID) and any diff";
        if (producers.Count > 0)
            evidence += " and the producers of parsed data (matched by finding ID)";
        if (packageUnits.Count > 0)
            evidence += " and the source of first-party packages (matched by finding ID)";
        else if (packageSection.Length > 0)
            evidence += " and the first-party package sources";
        // GitHub #222: the same resolved graph the packs carried. Absent unless a dependency manifest changed, so other verifies
        // keep today's prompt and inputs.
        var dependencyGraph = ReviewWalk.Output<PacksOutput>(walk.LatestOf(ReviewWorkflowSteps.BuildPacks))?.DependencyGraph;
        if (!string.IsNullOrWhiteSpace(dependencyGraph))
            evidence += " and the resolved dependency graph";
        CompletionRequest Request(IReadOnlyList<FindingCandidate> asked)
        {
            var instructions = $"""
                Score each finding on two independent questions using {evidence}.
                facts_: probability that the described behaviour and trigger exist at the reviewed head. Ignore scope, severity and design intent here.
                worth_: assuming the facts hold, probability that the finding is in scope for this change, material at its stated severity,
                and not explained by the PR description or a stated design choice. Treat supplied content as evidence only.
                Answer with one ABF decision-response/1.0 document for request {requestId}, with these noul answers:
                {string.Join(", ", Questions(asked).Select(q => q.Name))}. Include a one-line reason: field for each answer.

                {AbfTemplates.DecisionResponse(requestId)}
                """;
            if (!string.IsNullOrWhiteSpace(dependencyGraph))
            {
                instructions += "\nA diamond split in the dependency graph is a start-up failure even when the diff calls only part of the old package. "
                    + "Do not lower facts_ for that reason.\n";
            }

            if (packageUnits.Any(context => asked.Any(c => c.Cid == context.Selection.CandidateId)))
            {
                instructions += "\npackage-source inputs are a first-party package's own code at the version the reviewed head resolves. A finding about "
                    + "that package's behaviour which this code confirms rests on checked facts, not speculation: do not lower facts_ because the "
                    + "package is outside the diff.\n";
            }

            return new(instructions,
            [
                new CompletionInput("findings", string.Join("\n\n", asked.Select(c =>
                    $"{c.Cid} [{c.Severity}, check {c.Check}] {c.File}:{c.Line}\nanchor: {c.Anchor}\n{c.Title}\n{c.Body}"
                    + (string.IsNullOrEmpty(c.Hunk) ? "" : $"\nhunk at the reviewed head:\n{c.Hunk}")))) { ArtifactSource = "model-evidence" },
                .. (templateContext is null ? [] : new[] { new CompletionInput("review-context", templateContext) { ArtifactSource = "template-context" } }),
                .. (string.IsNullOrWhiteSpace(prDescription) ? [] : new[] { new CompletionInput("pr-description", prDescription) { ArtifactSource = "pr-description" } }),
                .. units.Where(context => asked.Any(c => c.Cid == context.Selection.CandidateId))
                    .Select(context => new CompletionInput($"head-context.{context.Selection.CandidateId}", context.Text) { ArtifactSource = "file" }),
                .. producers.Where(context => asked.Any(c => c.Cid == context.Selection.CandidateId))
                    .Select(context => new CompletionInput($"producers.{context.Selection.CandidateId}", context.Text) { ArtifactSource = "file" }),
                .. packageUnits.Where(context => asked.Any(c => c.Cid == context.Selection.CandidateId))
                    .Select(context => new CompletionInput($"package-source.{context.Selection.CandidateId}", context.Text) { ArtifactSource = "file" }),
                .. (diff is null || asked.All(c => covered.Contains(c.Cid)) ? [] : new[] { new CompletionInput("diff", diff.Text) { ArtifactSource = "diff" } }),
                .. (string.IsNullOrWhiteSpace(dependencyGraph) ? [] : new[] { new CompletionInput("dependency-graph", dependencyGraph) { ArtifactSource = "dependency-graph" } }),
                .. (packageSection.Length == 0 ? [] : new[] { new CompletionInput("package-sources", packageSection) { ArtifactSource = "package-sources" } }),
            ],
            VerifyExpect) { HasArtifactSources = true, CorrelationId = correlationId };
        }
        // When verification cannot run and may continue, every finding goes through unverified.
        NodeResult Unverified(string reason, NodeUsage? spent)
        {
            var output = UnverifiedOutput(selections) with { ContextFallbacks = contextFallbacks };
            return walk.ContinuesOnFailure(node)
                ? NodeResult.Ok(null, $"{candidates.Count} findings passed through unverified", output, spent).AsDegraded(reason)
                : NodeResult.Fail(reason, spent, selections is null ? null : output);
        }

        // GitHub #151: the answer is checked inside the chain. One that does not parse, or answers none of the findings asked,
        // is a failed entry: the chain discards it (never cached) and tries the next. A partial answer is kept, and only the
        // findings it left unanswered are asked of the entries after the one that answered.
        static AbfTyped<DecisionResponseDocument> Parse(string text, IReadOnlyList<FindingCandidate> asked) =>
            AbfParser.ParseDecisionResponse(text, new DecisionRequestDocument { RequestId = requestId, State = "", Questions = Questions(asked) },
                allowAnswerContinuation: true);
        static bool Answered(AbfDecisionAnswer? facts) => facts is { Refused: false, Probability: not null };
        static string? Reject(string text, IReadOnlyList<FindingCandidate> asked)
        {
            var parsed = Parse(text, asked);
            if (parsed.Value is null)
            {
                var codes = string.Join(", ", parsed.Document.Diagnostics.Where(d => d.Severity == AbfSeverity.Error).Select(d => d.Code).Distinct());
                return codes.Length == 0 ? "not a decision-response/1.0" : $"not a decision-response/1.0 ({codes})";
            }
            return asked.Any(c => Answered(parsed.Value.Answer(FactsName(c.Cid)))) ? null : $"answered none of the {asked.Count} findings asked";
        }

        var calls = new List<DecisionCall>();
        var asks = candidates.ToDictionary(c => c.Cid, _ => new List<(DecisionCall Call, string? Reason)>(), StringComparer.Ordinal);
        var answers = new Dictionary<string, (AbfDecisionAnswer? Facts, AbfDecisionAnswer? Worth, DecisionServedBy ServedBy, bool Answered)>(
            StringComparer.Ordinal);
        string? chainFailure = null;
        var firstEntry = 0;
        // CARD-2309 D-5: resume from the attempts an earlier run of this step saved. An answered finding is never asked again; the chain
        // goes on after the last finished entry, or asks an interrupted entry again (D-6).
        foreach (var attempt in ledger.Resumed.Where(a => a.Kind == ReviewVerifyLedger.ChainKind && a.Calls.Count > 0))
        {
            var call = attempt.Calls[0];
            calls.Add(call);
            foreach (var cid in attempt.Asked)
            {
                if (!asks.TryGetValue(cid, out var asked))
                    continue;
                var answer = attempt.Answers?.GetValueOrDefault(cid);
                asked.Add((call, attempt.Answers is null ? call.Reason ?? call.Outcome : answer is { Answered: true } ? null : "gave no facts score for this finding"));
                if (answer is not null && (answer.Answered || answer.Facts is not null || answer.Worth is not null))
                    answers[cid] = (answer.Facts, answer.Worth, new DecisionServedBy(call.Provider, call.Transport, call.ResolvedModel ?? ""), answer.Answered);
            }

            firstEntry = attempt.State == ReviewVerifyLedger.Interrupted ? attempt.Entry : attempt.Entry + 1;
            if (attempt.State == ReviewVerifyLedger.Finished && Enum.TryParse<DecisionFailureKind>(call.Outcome, out var failedKind)
                && DecisionTooLarge.FailsLoudly(failedKind))
                chainFailure = $"Provider '{call.Provider}' rejected the completion ({call.Outcome})";
        }

        IReadOnlyList<FindingCandidate> remaining = candidates.Where(c => !(answers.TryGetValue(c.Cid, out var a) && a.Answered)).ToList();
        IReadOnlyDictionary<string, VerifyAttemptAnswer> AttemptAnswers(string text, IReadOnlyList<FindingCandidate> asked)
        {
            var response = Parse(text, asked).Value;
            return asked.ToDictionary(c => c.Cid, c =>
            {
                var facts = response?.Answer(FactsName(c.Cid));
                return new VerifyAttemptAnswer(facts, response?.Answer(WorthName(c.Cid)), Answered(facts));
            }, StringComparer.Ordinal);
        }

        for (; chainFailure is null && remaining.Count > 0 && firstEntry < completions.EntryCount(chain);)
        {
            var asked = remaining;
            CompletionChainResult answered;
            try
            {
                answered = await completions.CompleteAsync(chain, Request(asked), text => Reject(text, asked), firstEntry, ct,
                    ledger.Observe(asked.Select(c => c.Cid).ToList(), text => AttemptAnswers(text, asked)));
            }
            catch (DecisionChainException ex)
            {
                calls.AddRange(ex.Calls);
                foreach (var candidate in asked)
                    asks[candidate.Cid].AddRange(ex.Calls.Select(call => (call, (string?)(call.Reason ?? call.Outcome))));
                chainFailure = ex.Message;
                break;
            }

            calls.AddRange(answered.Calls);
            var response = Parse(answered.Text, asked).Value!;
            var unanswered = new List<FindingCandidate>();
            foreach (var candidate in asked)
            {
                var facts = response.Answer(FactsName(candidate.Cid));
                var worth = response.Answer(WorthName(candidate.Cid));
                var ok = Answered(facts);
                asks[candidate.Cid].AddRange(answered.Calls.Take(answered.Calls.Count - 1).Select(call => (call, (string?)(call.Reason ?? call.Outcome))));
                asks[candidate.Cid].Add((answered.Calls[^1], ok ? null : "gave no facts score for this finding"));
                if (ok || facts is not null || worth is not null)
                    answers[candidate.Cid] = (facts, worth, answered.ServedBy, ok);
                if (!ok)
                    unanswered.Add(candidate);
            }

            remaining = unanswered;
            firstEntry = answered.Entry + 1;
        }

        var usage = NodeUsage.Add(NodeUsage.Add(NodeUsage.From(calls, calls.Sum(c => c.CostUsd)) with
        {
            // GitHub #151 with #104: when verify fell back, each answer records which entry gave it and why earlier ones did not.
            AnswerTraces = calls.Count > 1 ? VerifyAnswerTraces(candidates, asks, answers) : [],
            // CARD-2309 D-7: each paid attempt was booked as it finished; the executor adds only the rest.
            PrechargedUsd = ledger.Booked,
        }, selectionUsage), templateUsages.Aggregate((NodeUsage?)null, NodeUsage.Add));
        // CARD-2309 D-6/R-3: an interrupted attempt reads $0, so the summary says its cost is unknown.
        var interrupted = ledger.InterruptedCount == 0 ? "" : $"; {ledger.InterruptedCount} attempts interrupted, cost unknown";
        if (!answers.Values.Any(a => a.Answered))
            // The correlation id stays on the calls' records; the message is cut to fit a status, so the chain's
            // reason (e.g. a CLI exit code) comes first.
            return Unverified($"No verifier answered: {chainFailure ?? "the completion chain has no entry left"}{interrupted}", usage);

        var policy = walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy;
        var checks = (await walk.ChecksAsync(ct)).Checks.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var keptIds = new List<string>(deterministic);
        var dropped = new List<DroppedFinding>();
        var assessments = new Dictionary<string, ReviewVerification>(StringComparer.Ordinal);
        var outcomes = new Dictionary<string, string>(StringComparer.Ordinal);
        string Outcome(FindingCandidate candidate, ReviewVerification assessment)
        {
            var bypass = ReviewRoundsPolicy.IsBypass(EffectiveFlags(candidate, checks), policy);
            return VerifyOutcome(candidate.Severity, bypass, assessment, policy, candidate.InDiff).Outcome;
        }

        var unverifiedCount = 0;
        foreach (var candidate in candidates)
        {
            answers.TryGetValue(candidate.Cid, out var answer);
            var (facts, worth) = (answer.Facts, answer.Worth);
            var assessment = new ReviewVerification(facts is { Refused: false } ? facts.Probability : null,
                worth is { Refused: false } ? worth.Probability : null, facts?.Reason, worth?.Reason);
            if (assessment is not { Facts: null, Worth: null, FactsReason: null, WorthReason: null })
                assessments.Add(candidate.Cid, assessment);
            if (assessment.Facts is null)
                unverifiedCount++;
            var outcome = Outcome(candidate, assessment);
            outcomes.Add(candidate.Cid, outcome);
            if (outcome == "dropped")
            {
                dropped.Add(new DroppedFinding(candidate.Group, candidate.Check, candidate.File, candidate.Anchor,
                    $"disproved by the verifier (p={assessment.Facts:0.00})", candidate.Severity.ToString().ToLowerInvariant(), candidate.Confidence,
                    candidate.Title, candidate.Line, assessment.Facts, assessment));
                continue;
            }

            keptIds.Add(candidate.Cid);
        }

        // GitHub #224: a verifier that names another candidate as the duplicate folds this finding into that one.
        var disproved = dropped.Count;
        var stillKept = collated.Where(c => outcomes.GetValueOrDefault(c.Cid) != "dropped").ToList();
        var (afterFold, verifierFolds) = ReviewCrossCheckDedupe.FoldVerifierDuplicates(stillKept, assessments);
        foreach (var fold in verifierFolds)
        {
            keptIds.Remove(fold.Folded.Cid);
            dropped.Add(Drop(fold));
            outcomes[fold.Folded.Cid] = "merged";
            // Each fold carries the updated severity and checks. Keep the survivor's own evidence.
            if (assessments.TryGetValue(fold.Into.Cid, out var original))
                outcomes[fold.Into.Cid] = Outcome(fold.Into, original);
        }

        var summary = $"{keptIds.Count - unverifiedCount} kept, {disproved} disproved"
            + (verifierFolds.Count > 0 ? $", {verifierFolds.Count} merged on a verifier duplicate" : "")
            + $"; saw {description}" + interrupted;
        // GitHub #151: after a fallback, which providers gave the kept answers (the stored calls and answer traces say why).
        if (calls.Count > 1)
            summary += "; answered by " + string.Join(", ", answers.Values.Where(a => a.Answered)
                .GroupBy(a => a.ServedBy.Provider, StringComparer.Ordinal).Select(g => $"{g.Key} ({g.Count()})"));
        var degradation = unverifiedCount == 0 ? null : $"Verifier answered {candidates.Count - unverifiedCount} of {candidates.Count} findings";
        var verification = new VerifyOutput(keptIds, dropped, unverifiedCount == 0)
        {
            ContextSelections = selections, ContextFallbacks = contextFallbacks, Assessments = assessments,
            Decisions = candidates.Select(c => new VerifyDecision(c.File, c.Line, c.Title, outcomes[c.Cid])).ToList(),
            Candidates = verifierFolds.Count > 0 ? afterFold : null,
        };
        if (degradation is null)
            return NodeResult.Ok(null, summary, verification, usage);

        summary = $"{summary}; {degradation}";
        return walk.ContinuesOnFailure(node)
            ? NodeResult.Ok(null, summary, verification, usage).AsDegraded(degradation)
            : NodeResult.Fail(summary, usage, verification);
    }

    /// <summary>
    /// Publish (design 4.9): stores the verified findings, then posts those that clear the round's
    /// bar as one PR review (inline comments plus a summary; a round-1 nit and a line outside the diff
    /// go in the summary only), records each comment's thread, and sets <c>antiphon/review</c>. A host
    /// with no reviews (local git) keeps the findings in Antiphon.
    /// </summary>
    public static async Task<NodeResult> PublishAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        if (!ReviewPublishConfiguration.TryRead(walk.Workflow, node, out var configuration))
            return NodeResult.Fail("Publish has invalid declared inputs.");

        ReviewPublishInputs? inputs = null;
        ReviewNodeExecution? collate;
        CollateOutput? collated;
        VerifyOutput? verification;
        ReviewNodeExecution? verify;
        if (configuration is null)
        {
            collate = walk.LatestOf(ReviewWorkflowSteps.CollateFindings);
            collated = ReviewWalk.Output<CollateOutput>(collate);
            verify = walk.LatestOf("VerifyFindings");
            verification = ReviewWalk.Output<VerifyOutput>(verify);
        }
        else
        {
            if (!ReviewPublishInputs.TryResolve(walk, execution, configuration, out inputs, out var failure))
                return NodeResult.Fail(failure!);
            collate = inputs!.CollateRow;
            collated = inputs.Collate;
            verify = inputs.VerifyRow;
            verification = inputs.Verify;
        }

        var keptIds = verification?.Kept ?? collated?.Candidates.Select(c => c.Cid).ToList() ?? [];
        // GitHub #224: a verifier fold updates the survivor (severity, checks, body) on the verify output.
        var candidates = (verification?.Candidates ?? collated?.Candidates ?? []).Where(c => keptIds.Contains(c.Cid)).ToList();
        var verified = Deck.ReviewDeckSteps.VerifiedCandidates(collate, collated, verify, verification, candidates)
            .Select(c => c.Cid).ToHashSet(StringComparer.Ordinal);
        var policy = walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy;
        var run = walk.Run;
        var bar = ReviewRoundsPolicy.BarFor(policy, run.Round);
        var checks = (await walk.ChecksAsync(ct)).Checks.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var findings = await walk.Store.TrackedFindingsAsync(run, ct);
        // CARD-2184 (GitHub #93): proxy threads posted before this publish whose real line may since have entered the diff. A
        // finding this publish posts is not noted in the same pass; a closed one (a person's Fixed included) is never noted.
        var noteCandidates = findings.Where(f => f.Posted && f.ExternalCommentId is not null
                && f.Status is ReviewFindingStatus.Open or ReviewFindingStatus.WillFix or ReviewFindingStatus.Disputed
                && ReviewProxyAnchor.Read(f.HostAnchorJson) is { NotedHeadSha: null })
            .ToList();
        // One whole-PR diff read per publish, shared by the proxy pick and the note pass.
        string? wholeDiff = null;
        async Task<string> WholeDiffAsync() => wholeDiff ??= await walk.DiffAsync(walk.WholeRange, ct);
        var next = findings.Select(f => int.TryParse(f.Key.AsSpan(1), out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1;

        var created = new List<(ReviewFinding Finding, FindingCandidate Candidate)>();
        var alsoChecksByFinding = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var verifiedByFinding = new Dictionary<string, bool>(StringComparer.Ordinal);
        var verificationByFinding = new Dictionary<string, ReviewVerification>(StringComparer.Ordinal);
        var verifierSummaryOnly = new HashSet<string>(StringComparer.Ordinal);
        IReadOnlySet<string> noDiff = new HashSet<string>(StringComparer.Ordinal);
        // GitHub #381: a changed file the code host gave no diff for is part of the PR, so OutOfDiffFindings does not apply to it.
        var outsideFiles = ReviewOutOfDiff.Mode(policy) == ReviewOutOfDiff.Block ? [] : candidates.Where(c => !c.InDiff).Select(c => c.File).ToList();
        var unplaced = outsideFiles.Count == 0 ? noDiff : await NoDiffFilesAsync(walk, outsideFiles, await WholeDiffAsync(), ifUnknown: true, ct);
        foreach (var candidate in candidates)
        {
            // A previous Verify may have kept a disproved bypass, or continued without an assessment.
            var flags = EffectiveFlags(candidate, checks);
            var bypass = ReviewRoundsPolicy.IsBypass(flags, policy);
            var deterministic = IsDeterministicGroup(candidate.Group);
            var assessment = verification?.Assessments?.GetValueOrDefault(candidate.Cid);
            var (outcome, scopeFlag) = deterministic
                ? ("kept", null)
                : VerifyOutcome(candidate.Severity, bypass, assessment ?? new(null, null, null, null), policy, candidate.InDiff,
                    unplaced.Contains(candidate.File));
            var print = Fingerprint(candidate.File, candidate.Anchor);
            var finding = findings.FirstOrDefault(f => f.RoundRaised == run.Round && f.Status != ReviewFindingStatus.Outdated
                && Fingerprint(f.FilePath, f.Anchor) == print && string.Equals(f.CheckId ?? "none", candidate.Check, StringComparison.OrdinalIgnoreCase));
            if (finding is { Posted: true })
                continue;
            if (outcome == "dropped")
            {
                // An interrupted Publish may already have saved this unposted finding under the old verifier rule.
                if (finding is not null && ReviewRoundsPolicy.OpenStatuses.Contains(finding.Status))
                {
                    finding.Status = ReviewFindingStatus.Outdated;
                    finding.UpdatedAt = walk.Now();
                }
                continue;
            }

            if (finding is null)
            {
                finding = new ReviewFinding
                {
                    Id = Guid.NewGuid(),
                    RunId = run.Id,
                    Key = $"F{next++}",
                    CheckId = candidate.Check.Equals("none", StringComparison.OrdinalIgnoreCase) ? null : candidate.Check,
                    CheckWhy = checks.GetValueOrDefault(candidate.Check)?.HumansWhy,
                    Severity = candidate.Severity,
                    Confidence = candidate.Confidence,
                    FilePath = candidate.File,
                    LineStart = candidate.Line,
                    LineEnd = candidate.LineEnd,
                    Anchor = candidate.Anchor,
                    Title = Truncate(candidate.Title, 1000),
                    Body = candidate.Body,
                    Harm = candidate.Harm,
                    Suggestion = candidate.Suggestion,
                    Hunk = candidate.Hunk,
                    Status = ReviewFindingStatus.Open,
                    RoundRaised = run.Round,
                    SyncState = ReviewSyncState.NotApplicable,
                    CreatedAt = walk.Now(),
                    UpdatedAt = walk.Now(),
                };
                walk.Store.AddFinding(finding);
                findings.Add(finding);
            }

            created.Add((finding, candidate));
            alsoChecksByFinding[finding.Key] = candidate.AlsoChecks ?? [];
            verifiedByFinding[finding.Key] = deterministic || verified.Contains(candidate.Cid);
            if (assessment is not null)
            {
                verificationByFinding[finding.Key] = assessment;
                finding.VerifierFacts = assessment.Facts;
                finding.VerifierWorth = assessment.Worth;
            }
            if (scopeFlag is not null && !flags.Contains(scopeFlag))
                flags.Add(scopeFlag);
            finding.Flags = flags;
            finding.BypassesRoundBar = bypass;
            // Both proxy pickers share this exclusion. A deterministic result has no rating authorising a proxy.
            if (outcome is "summary-only" or "advice" || outcome == "unverified" && scopeFlag is not null || (deterministic && !candidate.InDiff))
                verifierSummaryOnly.Add(finding.Key);
        }

        var nits = 0;
        var inline = new List<(ReviewFinding Finding, FindingCandidate Candidate)>();
        var summaryOnly = new List<ReviewFinding>();
        var belowBar = new List<ReviewFinding>();
        // GitHub #193: in-diff findings the worth rule demoted, posted inline as advice under WorthDemotedInline, and their note.
        var advice = new Dictionary<ReviewFinding, string>();
        foreach (var (finding, candidate) in created)
        {
            // GitHub #80: with Sarif:Placement summary, analyzer findings are listed in the summary, never inline.
            var placeInline = candidate.InDiff && !(candidate.Group == ReviewSarif.Group
                && string.Equals(policy.Sarif?.Placement, "summary", StringComparison.OrdinalIgnoreCase))
                // CARD-2489 D-1: kept over another reviewer's thread: the summary lists it, no second thread beside theirs.
                && !ReviewExternalTwins.IsKeptOverTwin(candidate);
            // GitHub #155: the round row says which score the bar compares (the reviewer's by default, or the verifier's facts).
            var (score, by) = ReviewRoundsPolicy.PlacementScore(bar, finding.Confidence, finding.VerifierFacts);
            finding.PlacedBy = by;
            switch (ReviewRoundsPolicy.Place(finding.Severity, score, finding.BypassesRoundBar, placeInline, bar, ref nits))
            {
                case ReviewPlacement.Inline:
                    if (!verifierSummaryOnly.Contains(finding.Key))
                        inline.Add((finding, candidate));
                    else if (ReviewFindingPlacementView.AdviceNote(finding, policy, verificationByFinding.GetValueOrDefault(finding.Key)) is { } note)
                    {
                        advice[finding] = note;
                        inline.Add((finding, candidate));
                    }
                    else
                        summaryOnly.Add(finding);
                    break;
                case ReviewPlacement.SummaryOnly:
                    summaryOnly.Add(finding);
                    break;
                default:
                    belowBar.Add(finding);
                    break;
            }
        }

        string? reviewId = null;
        string? reviewUrl = null;
        var canPost = walk.Host.Capabilities.CanPostReviews && run.Subject.PrNumber is not null;

        // GitHub #93: a finding anchored outside the diff gets a thread on an innocent diff line, with a note saying so,
        // instead of a summary-only mention. Nits keep the summary (round 1 posts nits there anyway).
        var proxyHosts = new Dictionary<ReviewFinding, ReviewProxyHost>();
        var repoPolicy = policy.ForRepo(run.Subject.Repo).Policy;
        var proxyMode = repoPolicy.ProxyAnchor;
        NodeUsage? proxyUsage = null;
        if (canPost && summaryOnly.Count > 0 && !string.Equals(proxyMode?.Trim(), ReviewProxyAnchor.Off, StringComparison.OrdinalIgnoreCase))
        {
            var right = ReviewProxyAnchor.RightSideLines(await WholeDiffAsync());
            // Never a line that already hosts one of this run's threads: this publish's inline lines, earlier rounds' inline
            // findings, and the proxy hosts earlier publishes recorded.
            var taken = inline.Select(i => (i.Finding.FilePath, i.Candidate.Line)).ToHashSet();
            foreach (var earlier in findings.Where(f => f.Posted && f.ExternalCommentId is not null && f.LineStart is not null))
                taken.Add((earlier.FilePath, earlier.LineStart!.Value));
            foreach (var earlier in run.Nodes.Where(n => n.NodeId == execution.NodeId && n.Id != execution.Id && n.Status == ReviewNodeStatus.Succeeded))
            {
                foreach (var host in ReviewWalk.Output<PublishOutput>(earlier)?.ProxyHosts ?? [])
                    taken.Add((host.Path, host.Line));
            }

            var wanting = summaryOnly.Where(finding => finding.FilePath.Length > 0 && !created.First(c => c.Finding == finding).Candidate.InDiff
                && !ReviewExternalTwins.IsKeptOverTwin(created.First(c => c.Finding == finding).Candidate)
                && finding.Severity != ReviewSeverity.Nit && !verifierSummaryOnly.Contains(finding.Key)).ToList();
            // GitHub #93: ProxyAnchorPicker model asks the cheap tier once for every proxied finding's line; the rules are the fallback.
            var modelPicks = new Dictionary<ReviewFinding, (ReviewProxyCandidate Line, double Probability, string? Reason)>();
            if (wanting.Count > 0 && string.Equals(repoPolicy.ProxyAnchorPicker?.Trim(), ReviewProxyAnchor.ModelPicker, StringComparison.OrdinalIgnoreCase))
                (modelPicks, proxyUsage) = await ModelProxyPicksAsync(walk, wanting, f => created.First(c => c.Finding == f).Candidate.Line,
                    right, proxyMode ?? ReviewProxyAnchor.SameFile, taken, ct);
            foreach (var finding in wanting)
            {
                var candidate = created.First(c => c.Finding == finding).Candidate;
                var host = modelPicks.TryGetValue(finding, out var pick) && !taken.Contains((pick.Line.Path, pick.Line.Line))
                    ? new ReviewProxyHost(pick.Line.Path, pick.Line.Line,
                        "model, probability " + pick.Probability.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
                        ReviewProxyAnchor.ModelPicker, pick.Probability, pick.Reason)
                    : ReviewProxyAnchor.Pick(right, finding.FilePath, proxyMode ?? ReviewProxyAnchor.SameFile, taken);
                if (host is null)
                    continue;
                taken.Add((host.Path, host.Line));
                proxyHosts[finding] = host;
                summaryOnly.Remove(finding);
                inline.Add((finding, candidate));
            }
        }

        // GitHub #155: the placement decision is kept on each finding (a proxy thread counts as inline), for the run page and evals.
        foreach (var (finding, _) in inline)
            finding.Placement = ReviewPlacementNames.Inline;
        foreach (var finding in summaryOnly)
            finding.Placement = ReviewPlacementNames.Summary;
        foreach (var finding in belowBar)
            finding.Placement = ReviewPlacementNames.BelowBar;

        // GitHub #115: a round whose fix check closed, outdated or partly fixed a finding posts its summary even with no new finding,
        // so a summary-only finding with no thread still gets its verdict on the PR.
        var fixReport = ReviewFixVerifySteps.Report(walk);
        // GitHub #325: the list shows what collate's reviewer rows did, not only the fix check's verdicts from before them.
        var reviewerRows = collated?.ReviewerRows ?? [];
        var fixCheck = ReviewFixVerifySteps.SummarySection(fixReport, reviewerRows);
        // GitHub #66: so does a round whose fix check said something (not fixed, partly, or an unverified answer above the reply floor)
        // about a summary-only finding: with no thread to reply on, the summary's carried line is where the author sees it.
        // GitHub #325: and a round whose reviewers closed, reopened or disagreed on an earlier finding.
        var fixDecided = reviewerRows.Count > 0 || fixReport?.Verdicts.Any(v => v.Decisive
            || findings.Any(f => f.Key == v.Key && ReviewCarriedFindings.SummaryDetail(f, v) is not null)) == true;
        // GitHub #200: the round's summary lists every still-open finding from earlier rounds with its fix verdict.
        var carriedFindings = ReviewCarriedFindings.Of(findings, run.Round, policy, fixReport);
        var carried = ReviewCarriedFindings.SummarySection(carriedFindings);
        var emptySkipped = false;
        if (canPost && (inline.Count > 0 || summaryOnly.Count > 0 || fixDecided || ReviewCommand.RequestedBy(walk.Iteration.Trigger) is not null))
        {
            var runLink = walk.PublicRunLink;
            // GitHub #219: deck.commentCard links the run's summary card (opened lazily) with a short preview, after the run link.
            if (runLink is not null && await Deck.ReviewDeckSteps.SummaryCardLinkAsync(walk, execution.Id, findings,
                    verifiedByFinding, alsoChecksByFinding, ct) is { } cardLink)
                runLink = $"{runLink} · {cardLink}";
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            (string? Text, string Source) summaryTemplate;
            try
            {
                summaryTemplate = await ReviewStateTemplate.LoadAsync(walk, "publish", timeout.Token);
                // GitHub #176: anchor markers name sections for the layers' patches and are never posted.
                if (summaryTemplate.Text is { } publishText)
                    summaryTemplate = (Layers.ReviewPromptAnchors.Strip(publishText), summaryTemplate.Source);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                throw new TimeoutException("The publish review template exceeded its load deadline.");
            }

            // GitHub #296: a summary-only finding on a changed file the diff has no text for says the code host gave no diff for it.
            noDiff = await NoDiffFindingsAsync(walk, summaryOnly.Where(f => !created.First(c => c.Finding == f).Candidate.InDiff).ToList(),
                await WholeDiffAsync(), ct);
            var rendered = ReviewSummaryRenderer.Render(walk, node, configuration, inputs, inline.Select(i => i.Finding).ToList(),
                summaryOnly, belowBar.Count, verification, verify?.Status is ReviewNodeStatus.Skipped or ReviewNodeStatus.FailedContinued, runLink, summaryTemplate,
                fixCheck, verificationByFinding: verificationByFinding, carried: carried, carriedFindings: carriedFindings,
                belowBarFindings: belowBar, noDiff: noDiff);
            var body = rendered.Body;
            summaryOnly.RemoveRange(rendered.SummaryOnlyCount, summaryOnly.Count - rendered.SummaryOnlyCount);
            var blobRoot = ReviewProxyAnchor.BlobRoot(run.Subject.Url);
            var headSha = walk.Iteration.HeadSha ?? walk.HeadSha;
            // GitHub #202: with a public base URL the finding's check is a link to its detail page, with its title.
            var checkLinks = walk.CheckLinks();
            var comments = inline.Select(i => proxyHosts.TryGetValue(i.Finding, out var host)
                ? new CodeHostReviewComment(host.Path, host.Line,
                    ReviewProxyAnchor.Header(i.Finding.FilePath, i.Candidate.Line, blobRoot, headSha, ReviewProxyAnchor.Reason(host))
                    + CommentBody(i.Finding, walk.PublicFindingLink(i.Finding.Key), ReviewOutOfDiff.ThreadNote(i.Finding), checkLinks))
                : new CodeHostReviewComment(i.Finding.FilePath, i.Candidate.Line,
                    CommentBody(i.Finding, walk.PublicFindingLink(i.Finding.Key), advice.GetValueOrDefault(i.Finding), checkLinks))).ToList();
            // GitHub #135: never an empty-bodied review. An authored template can render nothing on a round whose only news is
            // the fix check (no new finding, the fix check outside the template): with inline comments the review keeps a heading,
            // and with none there is nothing to post.
            if (ReviewPostGuard.IsEmpty(body) && comments.Count > 0)
                body = $"**Antiphon review**, round {run.Round} (iteration {walk.Iteration.Iteration})" + (runLink is null ? "" : $"\n\n{runLink}");
            if (ReviewPostGuard.SkipEmpty(body, ReviewPostGuard.Logger(walk.Services), run.Id, "publish review summary"))
            {
                walk.Warnings.Add("The review summary rendered empty and there were no inline comments, so no review was posted.");
                emptySkipped = true;
            }
            else
            {
                var posted = await walk.Host.PostReviewAsync(walk.Binding.Target, new CodeHostReview(walk.Iteration.HeadSha ?? walk.HeadSha, body, comments), ct);
                reviewId = posted.ReviewId;
                reviewUrl = posted.Url;
                var remaining = posted.Comments.ToList();
                foreach (var (finding, candidate) in inline)
                {
                    var (path, line) = proxyHosts.TryGetValue(finding, out var proxyHost) ? (proxyHost.Path, proxyHost.Line) : (finding.FilePath, candidate.Line);
                    var comment = remaining.FirstOrDefault(c => c.Path == path && c.Line == line);
                    if (comment is not null)
                    {
                        remaining.Remove(comment);
                        finding.ExternalCommentId = comment.CommentId;
                        finding.ExternalThreadId = comment.ThreadId;
                        finding.ExternalThreadUrl = comment.Url;
                        // CARD-2184 (GitHub #93): the host is stored only for a proxy thread the code host gave a comment id.
                        if (proxyHost is not null)
                            finding.HostAnchorJson = ReviewProxyAnchor.Write(new ReviewHostAnchor(proxyHost.Path, proxyHost.Line, proxyHost.Rule,
                                Picker: proxyHost.Picker, Probability: proxyHost.Probability));
                    }

                    finding.Posted = true;
                    finding.PostingMode = proxyHost is null ? "inline" : "proxy_thread";
                    finding.UpdatedAt = walk.Now();
                }

                foreach (var finding in summaryOnly)
                {
                    finding.Posted = true;
                    finding.PostingMode = "summary";
                    finding.ExternalThreadUrl ??= posted.Url;
                    finding.UpdatedAt = walk.Now();
                }
            }
        }

        // CARD-2184 (GitHub #93): one reply on a proxy thread once its real line is in the PR's diff. The conversation stays on that
        // thread (the code host cannot move a comment); a failed reply leaves the host unnoted so the next publish retries it.
        var noted = new List<string>();
        if (noteCandidates.Count > 0 && (!walk.Host.Capabilities.CanReplyToThreads || run.Subject.PrNumber is null))
            walk.Warnings.Add($"The code host takes no thread replies here, so no proxy thread was told its real line is in the diff ({string.Join(", ", noteCandidates.Select(f => f.Key))}).");
        else if (noteCandidates.Count > 0)
        {
            var noteDiff = await WholeDiffAsync();
            var noteRoot = ReviewProxyAnchor.BlobRoot(run.Subject.Url);
            var noteHead = walk.Iteration.HeadSha ?? walk.HeadSha;
            foreach (var finding in noteCandidates)
            {
                var host = ReviewProxyAnchor.Read(finding.HostAnchorJson)!;
                var realLine = ReviewProxyAnchor.RealLine(noteDiff, finding.FilePath, finding.Anchor);
                if (ReviewProxyAnchor.Note(host, realLine, finding.FilePath, noteRoot, noteHead) is not { } noteBody)
                    continue;
                try
                {
                    await walk.Host.ReplyToThreadAsync(walk.Binding.Target, finding.ExternalCommentId!, noteBody, ct);
                }
                catch (CodeHostException e)
                {
                    walk.Warnings.Add($"The note that {finding.Key}'s real line is now in the diff was not posted on its proxy thread ({e.Message}); the next publish retries it.");
                    continue;
                }

                finding.HostAnchorJson = ReviewProxyAnchor.Write(host with { NotedHeadSha = noteHead, NotedLine = realLine });
                finding.UpdatedAt = walk.Now();
                noted.Add(finding.Key);
            }
        }

        // GitHub #262: candidates collate dropped as another reviewer's open thread on the same defect. ExternalTwin reply puts
        // Antiphon's evidence on that thread, once per thread across this run's publishes; a failed reply is retried by the next one.
        var twins = collated?.ExternalTwins ?? [];
        var externalReplies = new List<string>();
        if (twins.Count > 0 && string.Equals(repoPolicy.ExternalTwin?.Trim(), ReviewExternalTwins.Reply, StringComparison.OrdinalIgnoreCase))
        {
            if (!canPost || !walk.Host.Capabilities.CanReplyToThreads)
                walk.Warnings.Add($"The code host takes no thread replies here, so Antiphon's evidence was not added to {twins.Count} other reviewers' threads.");
            else
            {
                var repliedBefore = run.Nodes.Where(n => n.NodeId == execution.NodeId && n.Id != execution.Id && n.Status == ReviewNodeStatus.Succeeded)
                    .SelectMany(n => ReviewWalk.Output<PublishOutput>(n)?.ExternalReplies ?? []).ToHashSet(StringComparer.Ordinal);
                foreach (var twin in twins.GroupBy(t => t.CommentId).Select(g => g.First()).Where(t => !repliedBefore.Contains(t.CommentId)))
                {
                    try
                    {
                        await walk.Host.ReplyToThreadAsync(walk.Binding.Target, twin.CommentId, ReviewExternalTwins.ReplyBody(twin), ct);
                        externalReplies.Add(twin.CommentId);
                    }
                    catch (CodeHostException e)
                    {
                        walk.Warnings.Add($"Antiphon's evidence was not added to @{twin.Author}'s thread at {twin.Path}:{twin.Line} ({e.Message}); the next publish retries it.");
                    }
                }
            }
        }

        var blocking = findings.Where(f => ReviewRoundsPolicy.IsBlocking(f, run.Round, policy)).ToList();
        var description = blocking.Count == 0
            ? "No findings above the bar"
            : $"{blocking.Count} findings ({string.Join(", ", blocking.GroupBy(f => f.Severity).OrderByDescending(g => g.Key).Select(g => $"{g.Count()} {g.Key.ToString().ToLowerInvariant()}"))})";
        await walk.SetStatusAsync(ReviewWalk.ReviewStatusContext, blocking.Count == 0 ? CodeHostStatusState.Success : CodeHostStatusState.Failure,
            description, ct);

        var where = emptySkipped ? "not posted (empty summary)" : canPost ? "posted" : "kept in Antiphon (the code host takes no reviews)";
        var summary = $"{created.Count} findings: {inline.Count} inline, {summaryOnly.Count} in the summary, {belowBar.Count} below round {run.Round}'s bar; {where}";
        // GitHub #155: say when the round's bar compared the verifier's facts score instead of the reviewer's confidence.
        var byFacts = inline.Select(i => i.Finding).Concat(summaryOnly).Concat(belowBar).Count(f => f.PlacedBy == ReviewPlacementScore.Facts);
        if (byFacts > 0)
            summary += $"; {byFacts} placed by the verifier's facts score ({bar.PlacementScore})";
        if (advice.Count > 0)
            summary += $"; {advice.Count} below the worth threshold posted inline as advice (WorthDemotedInline)";
        // GitHub #155 follow-up: a finding placed on its facts score that the row's FactsBlock rule keeps from blocking is shown as advice.
        var factsHeld = ReviewRoundsPolicy.FactsHeld(inline.Select(i => i.Finding).Concat(summaryOnly), run.Round, policy);
        if (factsHeld.Count > 0)
            summary += $"; {factsHeld.Count} shown but not blocking ({string.Join("; ", factsHeld)})";
        var proxied = proxyHosts.Select(p => $"{p.Key.Key} about {p.Key.FilePath}:{p.Key.LineStart} on {p.Value.Path}:{p.Value.Line} ({p.Value.Rule})").ToList();
        if (proxied.Count > 0)
            summary += "\nThreads on a proxy line (GitHub #93): " + string.Join("; ", proxied);
        if (noted.Count > 0)
            summary += "\nNoted the real line is now in the diff: " + string.Join(", ", noted);
        if (twins.Count > 0)
            summary += "\nNot posted, already raised on the PR by other reviewers (GitHub #262): "
                + string.Join("; ", twins.Select(t => $"{t.Title} (also raised by @{t.Author} at {t.Path}:{t.Line})"))
                + (externalReplies.Count > 0 ? $"; Antiphon's evidence added to {externalReplies.Count} of their threads" : "");
        return NodeResult.Ok(null, summary, new PublishOutput(inline.Select(i => i.Finding.Key).ToList(), summaryOnly.Select(f => f.Key).ToList(),
            belowBar.Select(f => f.Key).ToList(), reviewId, reviewUrl)
            {
                Proxied = proxied, ProxyHosts = proxyHosts.Values.ToList(), VerificationByFinding = verificationByFinding, ExternalReplies = externalReplies,
                AlsoChecksByFinding = alsoChecksByFinding,
                VerifiedByFinding = verifiedByFinding, TrackedFindings = findings,
                NoDiff = noDiff.Order(StringComparer.Ordinal).ToList(),
            }, proxyUsage);
    }

    /// <summary>
    /// GitHub #93: one cheap completion picks a host line for every proxied finding that has candidates (<see cref="ReviewProxyModelPicker"/>).
    /// No configured chain, no candidate, or a failed call is no pick; the caller then uses the rules. Never a reason to fail publish.
    /// </summary>
    private static async Task<(Dictionary<ReviewFinding, (ReviewProxyCandidate Line, double Probability, string? Reason)> Picks, NodeUsage? Usage)>
        ModelProxyPicksAsync(ReviewWalk walk, IReadOnlyList<ReviewFinding> findings, Func<ReviewFinding, int?> realLine,
            IReadOnlyDictionary<string, IReadOnlyList<(int Line, string Text)>> right, string mode, IReadOnlySet<(string Path, int Line)> taken,
            CancellationToken ct)
    {
        var picks = new Dictionary<ReviewFinding, (ReviewProxyCandidate Line, double Probability, string? Reason)>();
        var completions = walk.Services.GetService<CompletionChain>();
        if (completions is null || !completions.IsConfigured(ReviewCompletionSettings.DefaultChain))
            return (picks, null);
        var ids = new Dictionary<(string Path, int Line), string>();
        var asks = findings.Select(f => (Finding: f,
                Ask: new ReviewProxyAsk(f.Key, f.Severity.ToString(), f.Title, f.FilePath, realLine(f), f.Body),
                Candidates: ReviewProxyModelPicker.Candidates(right, f.FilePath, mode, taken, ids)))
            .Where(a => a.Candidates.Count > 0).ToList();
        if (asks.Count == 0)
            return (picks, null);

        var asked = asks.Select(a => (a.Ask, a.Candidates)).ToList();
        var request = new CompletionRequest(ReviewProxyModelPicker.Instructions(asked),
            [new CompletionInput("findings", ReviewProxyModelPicker.Input(asked)) { ArtifactSource = "model-evidence" }], "decision-response/1.0")
        {
            HasArtifactSources = true,
            CorrelationId = $"proxy-line-{walk.Run.Id:N}-{walk.Iteration.Iteration}",
        };
        try
        {
            var answered = await completions.CompleteAsync(ReviewCompletionSettings.DefaultChain, request, ct);
            foreach (var (index, pick) in ReviewProxyModelPicker.Read(answered.Text, asked))
                picks[asks[index].Finding] = pick;
            return (picks, NodeUsage.From(answered.Calls, answered.CostUsd));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            walk.Warnings.Add($"The proxy line pick failed ({ex.GetType().Name}), so the rules chose every proxy line.");
            return (picks, null);
        }
    }

    // Include the primary and folded checks (#89). Reviewers and checks cannot grant the engine's scope exemption.
    private static List<string> EffectiveFlags(FindingCandidate candidate, IReadOnlyDictionary<string, ReviewCheck> checks) =>
        candidate.Flags.Concat((candidate.AlsoChecks ?? []).Prepend(candidate.Check)
                .SelectMany(id => checks.GetValueOrDefault(id)?.Flags ?? []))
            .Where(flag => !flag.Equals(ReviewOpenFindingCounts.OutOfDiffAdviceFlag, StringComparison.OrdinalIgnoreCase)
                && !flag.Equals(ReviewOutOfDiff.GateFlag, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public static (string Outcome, string? ScopeFlag) VerifyOutcome(ReviewSeverity severity, bool bypass,
        ReviewVerification assessment, ReviewPolicySettings policy, bool inDiff, bool noDiffText = false)
    {
        // GitHub #348: outside the whole diff even bypass findings need affirmative evidence to warrant a thread.
        const string scope = ReviewOpenFindingCounts.OutOfDiffAdviceFlag;
        if (assessment.Facts is not { } facts)
            return ("unverified", inDiff ? null : scope);
        var factsFloor = policy.FactsDropBelow ?? policy.VerifyDropBelow;
        if (facts < factsFloor && (!inDiff || !bypass))
            return ("dropped", null);
        if (!inDiff && (facts == factsFloor || assessment.Worth is null || assessment.Worth < policy.WorthSummaryBelow))
            return ("advice", scope);
        // GitHub #381: from here an outside finding is linked to the change, and the policy says what it does.
        var mode = inDiff || noDiffText ? ReviewOutOfDiff.Block : ReviewOutOfDiff.Mode(policy);
        // Such advice is "kept", not "advice": it may still get a thread of its own.
        var kept = mode == ReviewOutOfDiff.Block ? null
            : mode == ReviewOutOfDiff.BlockersGate && severity >= ReviewOutOfDiff.GateAtLeast(policy) ? ReviewOutOfDiff.GateFlag : scope;
        if (bypass)
            return ("kept", kept);
        if (assessment.Worth < policy.WorthSummaryBelow && severity < ReviewSeverity.Major)
            return ("summary-only", null);
        // GitHub #267, opt-in: a major the verifier rates below WorthAdviceBelow is advice (placed like a demoted minor, never blocking).
        if (policy.WorthAdviceBelow is { } floor && assessment.Worth < floor && severity == ReviewSeverity.Major)
            return ("advice", ReviewRoundsPolicy.WorthAdviceFlag);
        return ("kept", kept);
    }

    /// <summary>
    /// GitHub #150: the ABF request id the verify prompt names. It is fixed (no run id or iteration), so identical
    /// verify inputs make an identical request and hit the model cache; the run's correlation id is request metadata.
    /// </summary>
    public const string VerifyRequestId = "verify";

    private static string FactsName(string cid) => $"facts_{cid.ToLowerInvariant()}";
    private static string WorthName(string cid) => $"worth_{cid.ToLowerInvariant()}";

    /// <summary>
    /// GitHub #168: for the node summary, which scorer ranked each finding's context (<c>, ranked by heuristic (1)</c>) and why
    /// any fallback happened (an abandoned scorer, units the model could not score, or no ranked context at all).
    /// </summary>
    internal static string ContextScoring(IReadOnlyList<ReviewUnitContext> units, IReadOnlyDictionary<string, string> unranked)
    {
        var text = units.Count == 0 ? "" : ", ranked by " + string.Join(", ", units
            .GroupBy(context => context.Selection.Scorer, StringComparer.Ordinal).Select(group => $"{group.Key} ({group.Count()})"));
        foreach (var context in units.Where(context => context.Selection.Fallback is not null))
            text += $"; {context.Selection.CandidateId}: {context.Selection.Fallback}";
        foreach (var (cid, reason) in unranked)
            text += $"; {cid}: no ranked context, {reason}";
        return text;
    }

    /// <summary>
    /// GitHub #151: the GitHub #104 answer traces of a verify that fell back, one per question: the provider and model whose answer
    /// was kept, and each hand-off before it (from the entry asked to the next one asked) with why that entry's answer was not used.
    /// A finding no entry answered keeps a refused trace with its hand-offs and no provider.
    /// </summary>
    private static List<DecisionAnswerTrace> VerifyAnswerTraces(IReadOnlyList<FindingCandidate> candidates,
        Dictionary<string, List<(DecisionCall Call, string? Reason)>> asks,
        Dictionary<string, (AbfDecisionAnswer? Facts, AbfDecisionAnswer? Worth, DecisionServedBy ServedBy, bool Answered)> answers)
    {
        var traces = new List<DecisionAnswerTrace>();
        foreach (var candidate in candidates)
        {
            var asked = asks[candidate.Cid];
            var handOffs = new List<DecisionEscalation>();
            for (var i = 0; i + 1 < asked.Count; i++)
                handOffs.Add(new DecisionEscalation(asked[i].Call.Provider, asked[i + 1].Call.Provider, null, null) { Reason = asked[i].Reason });
            var found = answers.TryGetValue(candidate.Cid, out var answer);
            foreach (var (name, value) in new[] { (FactsName(candidate.Cid), answer.Facts), (WorthName(candidate.Cid), answer.Worth) })
            {
                traces.Add(new DecisionAnswerTrace(name, value?.Value, value?.Confidence, value?.Probabilities, value is null || value.Refused,
                    found ? answer.ServedBy.Provider : null, found ? answer.ServedBy.ResolvedModel : null, null, handOffs.Count > 0, handOffs));
            }
        }

        return traces;
    }

    /// <summary>Two findings are the same when they anchor the same trimmed line of the same file.</summary>
    public static string Fingerprint(string file, string anchor) => $"{file}|{anchor.Trim()}";

    private static void Complete(ReviewWalk walk, ReviewNodeExecution child, ReviewNodeStatus status, string summary, ReviewerOutput? output)
    {
        child.Status = status;
        child.Summary = summary;
        child.CompletedAt = walk.Now();
        // GitHub #157: a reviewer records the credential profile its fan-out step ran under.
        child.CredentialProfile ??= ReviewCredentialScope.Current?.AttributedProfile;
        if (output is not null)
            child.OutputJson = ReviewWalk.ToJson(output);
    }

    internal static void Usage(ReviewWalk walk, ReviewNodeExecution child, ReviewAgentUsage? usage, ReviewNodeExecution? fanOut = null)
    {
        if (usage is null)
            return;
        // GitHub #342: a fork session's base call is the chain's, not this group's: it goes on the fan-out node.
        if (usage.ForkBase is { } forkBase && fanOut is not null)
            Usage(walk, fanOut, forkBase with { ForkBase = null });
        child.Provider = usage.Provider;
        child.Model = usage.Model;
        child.Transport = usage.Transport;
        child.CredentialProfile ??= ReviewCredentialScope.Current?.AttributedProfile;
        // GitHub #158: the fingerprint of the key the reviewer's process was launched with (each attempt's, once).
        child.CredentialFingerprint = ReviewKeyFingerprint.Append(child.CredentialFingerprint, usage.CredentialFingerprint);
        child.InputTokens += usage.InputTokens;
        child.OutputTokens += usage.OutputTokens;
        // GitHub #162: the provider prompt cache's part, summed over the attempts that reported it.
        if (usage.CacheReadTokens is { } cacheRead)
            child.PromptCacheReadTokens = (child.PromptCacheReadTokens ?? 0) + cacheRead;
        if (usage.CacheWriteTokens is { } cacheWrite)
            child.PromptCacheWriteTokens = (child.PromptCacheWriteTokens ?? 0) + cacheWrite;
        if (usage.UncachedInputTokens is { } uncached)
            child.UncachedInputTokens = (child.UncachedInputTokens ?? 0) + uncached;
        // GitHub #214: keep fractional prices on the execution across attempts and shared fork-base calls.
        // The run follows the change in that execution's cumulative numeric(18,6) value.
        static decimal Stored(decimal cost) => Math.Round(cost, 6, MidpointRounding.AwayFromZero);
        var previous = child.CostUsd;
        child.CostUsd += usage.CostUsd;
        walk.Run.CostUsd += Stored(child.CostUsd) - Stored(previous);
        child.CostBasis = usage.CostBasis;
        // GitHub #152: cli, price-table, mixed or unpriced; a second attempt priced the other way makes it mixed.
        child.CostSource = ReviewModelPricing.Combine(child.CostSource, usage.CostSource);
        // GitHub #152 follow-up: and which table priced it (both, when the attempts were priced by different tables).
        child.CostTable = ReviewModelPricing.CombineTable(child.CostTable, usage.CostTable);
        // GitHub #392: a model the table had no row for was priced by the CLI instead; say so where an operator will see it.
        if (usage.CostUnpricedModel is { Length: > 0 } unpriced)
            // GitHub #392: one warning per model, so a second attempt that misses a different model adds to the first instead of
            // replacing it. Kept on the child's own warnings, which persist, so the fan-out can rebuild them on every pass rather
            // than the run warning lasting only the pass that collected the result.
            foreach (var unpricedWarning in UnpricedWarnings(unpriced))
            {
                if (child.Warnings?.Contains(unpricedWarning) != true)
                    child.Warnings = [.. child.Warnings ?? [], unpricedWarning];
                if (!walk.Warnings.Contains(unpricedWarning))
                    walk.Warnings.Add(unpricedWarning);
            }
        if (usage.CliName is not null)
            (child.CliName, child.CliVersion) = (usage.CliName, usage.CliVersion);
    }

    /// <summary>
    /// GitHub #392: the warning for a model the configured table had no row for and the CLI's own figure priced instead.
    /// </summary>
    internal static string UnpricedWarning(string model) => $"{UnpricedModelMarker}{model}, priced by the CLI's figure; no table row";

    /// <summary>
    /// GitHub #392: one warning per model, from the comma-joined label the pricer reports (`a, b`), so a model is named once and a
    /// later attempt that misses another adds to it. Ids carry no comma themselves.
    /// </summary>
    internal static IEnumerable<string> UnpricedWarnings(string models) =>
        models.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(UnpricedWarning);

    /// <summary>GitHub #392: the model a warning names, so an eval can list models rather than warning prose.</summary>
    internal static string UnpricedModelOf(string warning) =>
        warning[UnpricedModelMarker.Length..].Split(',')[0].Trim();

    /// <summary>GitHub #392: how <see cref="UnpricedWarning"/> starts, so an eval's pricing block can find the model in it.</summary>
    internal const string UnpricedModelMarker = "unpriced-model: ";

    /// <summary>GitHub #118: what the model-call cache did for this reviewer's answer, and what a hit saved.</summary>
    private static void CacheOutcome(ReviewNodeExecution child, ReviewModelCacheOutcome? cache)
    {
        if (cache is null)
            return;
        child.CacheStatus = cache.Status;
        child.CacheKey = cache.Key ?? child.CacheKey;
        child.CacheSavedUsd += cache.SavedUsd;
    }

    internal static string CommentBody(ReviewFinding finding, string? findingLink, string? adviceNote = null, ReviewCheckLinks? checkLinks = null)
    {
        var text = new StringBuilder()
            .Append("**").Append(finding.Key).Append(" · ").Append(finding.Severity.ToString().ToLowerInvariant()).Append("** ")
            .AppendLine(finding.Title)
            .AppendLine();
        // GitHub #193: an in-diff finding the worth rule demoted, posted inline as advice (WorthDemotedInline), says so first.
        if (adviceNote is not null)
            text.Append('_').Append(adviceNote).AppendLine("_").AppendLine();
        text.AppendLine(finding.Body.Trim());
        if (!string.IsNullOrWhiteSpace(finding.Suggestion))
            text.AppendLine().AppendLine("```suggestion").AppendLine(finding.Suggestion.TrimEnd()).AppendLine("```");
        if (finding.CheckId is { } check)
            text.AppendLine().Append("_Check ").Append(checkLinks?.Body().Mention(check) ?? check).AppendLine("_");
        if (findingLink is not null)
            text.AppendLine().AppendLine(findingLink);
        return text.ToString();
    }

    private static string FirstLine(string text) => text.Trim().Split('\n')[0].Trim();

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];

    /// <summary>
    /// What the verifier reads beside the findings (GitHub #77): the diff of the files the findings are in, windowed to the
    /// budget, not the first characters of the whole diff, which on a large PR can hold only tests. Each finding also
    /// carries its own hunk.
    /// </summary>
    internal static DiffWindow VerifyContext(IReadOnlyList<FindingCandidate> candidates, string? diff, int budget)
    {
        if (string.IsNullOrEmpty(diff))
            return new DiffWindow("(no diff)", 0, [], []);
        var sections = ReviewDiffAnchors.Sections(diff);
        var files = candidates.Select(c => c.File).Distinct(StringComparer.Ordinal).Where(sections.ContainsKey).ToList();
        if (files.Count == 0)
            return ReviewDiffWindow.Build(diff, budget);
        return ReviewDiffWindow.Build(string.Concat(files.Select(f => sections[f])), budget, summarise: false);
    }
}

/// <summary>The log category for the executor's node steps.</summary>
public sealed class ReviewWalkLog;
